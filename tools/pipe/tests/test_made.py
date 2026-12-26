# SPDX-License-Identifier: MIT
"""A run whose own steps make the folder that its checks read ([stage.NAME] steps): what starts when, and what must stop it."""
import glob
import json
import os
import signal
import subprocess
import sys
import time
import unittest

from tests.made_up import PIPE, MadeUp, events
import graph
from formats import PipeError

STEPS = '''
[input.release]
why = "the release's folder"
[stage.zip]
why = "a-….zip"
steps = ["make-zip"]
files = ["release/a-{version}.zip"]
[stage.setup]
why = "b-….exe"
steps = ["make-setup"]
files = ["release/win/b-{version}.exe"]
[stage.folder]
why = "everything else"
steps = ["make-rest"]

[target.checks]
why = "the checks of a finished folder"
steps = ["sums", "zip", "each"]
[target.release]
why = "the folder and its checks"
steps = ["make-zip", "make-setup", "make-rest", "checks"]

[step.make-zip]
run = "run/make.sh a-1.0.0-dev.2.zip zip"
why = "the zip"
kind = "pack"
out = ["release/a-*.zip", "notes/zip.txt"]

[step.make-setup]
like = "make-zip"
run = "run/make.sh win/b-1.0.0-dev.2.exe setup"
why = "the setup"
src = ["src/setup.txt"]
out = ["release/win/*.exe", "notes/setup.txt"]

[step.make-rest]
run = "run/rest.sh"
why = "a list of the others"
kind = "pack"
deps = ["make-zip", "make-setup"]
out = ["release/**"]

[step.sums]
run = "run/look.sh sums"
why = "the whole folder"
kind = "check"
src = ["release:**"]

[step.zip]
run = "run/look.sh zip"
why = "the zip of {release:a-*.zip}"
kind = "check"
src = ["release:a-*.zip"]
deps = ["stage:zip"]

[step.each]
discover = ["release:**/*.zip", "release:**/*.exe"]
name = "path"
run = "run/look.sh each {path}"
why = "each file"
kind = "check"
'''
NAMES = {"make-zip", "make-setup", "make-rest", "sums", "zip", "each/a-1.0.0-dev.2.zip", "each/win/b-1.0.0-dev.2.exe"}


class Made(MadeUp):
    def setUp(self):
        super().setUp()
        self.gate = f"{self.home}/gate"
        self.write("run/make.sh", '#!/bin/bash -e\nmkdir -p "$PIPE_OUT/notes" "$PIPE_OUT/release/$(dirname "$1")"\n'
                                  f'[ "$2" != setup ] || while [ -e {self.gate} ]; do sleep 0.05; done\n'
                                  'cat src/setup.txt 2>/dev/null >"$PIPE_OUT/release/$1" || echo "$2" >"$PIPE_OUT/release/$1"\n'
                                  'if grep -q red "$PIPE_OUT/release/$1"; then exit 1; fi\necho "about $2" >"$PIPE_OUT/notes/$2.txt"\n')
        self.write("run/rest.sh", '#!/bin/bash -e\nmkdir -p "$PIPE_OUT/release/deep"\ncat "$PIPE_DEP"/make-*/release/* "$PIPE_DEP"/make-*/release/win/* 2>/dev/null >"$PIPE_OUT/release/README" || :\n'
                                  'cp run/rest.sh "$PIPE_OUT/release/deep/run.sh"\n')
        self.write("run/look.sh", '#!/bin/bash -e\ncd "$PIPE_IN/release"\nfind . -type f | sort | xargs cat\n')
        self.write("src/setup.txt", "the setup\n")
        self.data()
        self.write("docs/kiln/release-notes/1.0.0-dev.2.md", "# Kiln 1.0.0-dev.2\n")
        for path, text in (("agent/skills/kiln-modding/references/versions.md", "**Current:** Kiln 1.0.0-dev.2, mod API 1.0.0, MDK packs 1.0.0-dev.2.\n| dev.2 | 1.0.0 |\n"),
                           ("agent/skills/kiln-modding/references/setup.md", 'full MDK pack version: `1.0.0-dev.2` for this release\n<Project Sdk="Kiln.Sdk/1.0.0-dev.2">\n(`1.0`)\n'),
                           ("agent/skills/kiln-modding/references/api-index/INDEX.md", "- This copy is the release form for mod API 1.0.0 (x)\n"),
                           ("managed/Kiln.Api/Mods.cs", 'const string ApiVersion = "1.0.0";\n'), ("managed/Kiln.Api/PublicAPI.Shipped.txt", 'const Kiln.Mods.ApiVersion = "1.0.0" -> string\n'),
                           ("managed/Kiln.Sdk/Sdk/Kiln.Version.props", "<KilnModApiVersion>1.0</KilnModApiVersion>\n"), ("crates/kiln-manage/src/profile.rs", 'KILN_API: &str = "1.0.0";\n'),
                           ("tools/release/roadmap/roadmap.json", '{"upcoming": [{"version": "1.0.0-dev.2"}], "released": []}\n')):
            self.write(path, text)
        self.steps(STEPS)
        self.commit()

    def data(self, hold="", more=""):
        self.write("docs/kiln/release-notes/1.0.0-dev.2.toml", 'schema = 1\nversion = "1.0.0-dev.2"\napi = "1.0.0"\nchannels = ["dev"]\nheadline = "One line"\n'
                   f'hold = "{hold}"\nsign_off = []\n[nexus]\nbanner = ""\nfiles = []\n[build]\nnexus = "off"\n{more}')

    def folder(self):
        """What the steps made, put into a folder by hand."""
        to = f"{self.home}/finished"
        for step in ("make-zip", "make-setup", "make-rest"):
            for o in self.result(step)["outputs"]:
                if o["path"].startswith("release/"):
                    path = f"{to}/{o['path'].removeprefix('release/')}"
                    os.makedirs(os.path.dirname(path), exist_ok=True)
                    with open(f"{self.store}/blob/{o['sha256'][:2]}/{o['sha256']}", "rb") as a, open(path, "wb") as b:
                        b.write(a.read())
                    os.chmod(path, int(o["mode"], 8))
        return to

    def begin(self, *more):
        p = subprocess.Popen([sys.executable, f"{PIPE}/pipe", "run", "release", "--cores", "4", *more], cwd=self.repo, env=self.env(), text=True,
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        self.addCleanup(lambda: (p.kill(), p.wait(), p.stdout.close()))
        return p

    def until(self, *steps):
        end = time.monotonic() + 40
        while True:
            ended = {e["step"] for e in events(self) if e["ev"] == "end"} if glob.glob(f"{self.runs}/*/plan.json") else set()
            if set(steps) <= ended:
                return ended
            self.assertLess(time.monotonic(), end, f"ended: {ended}")
            time.sleep(0.05)

    def plan_names(self):
        with open(f"{self.runs}/{self.newest_run()}/plan.json", encoding="utf-8") as f:
            return {s["step"] for s in json.load(f)["steps"]}

    def test_a_check_starts_with_its_stage_and_the_plan_never_changes(self):
        with open(self.gate, "w"):
            pass
        planned = json.loads(self.pipe("plan", "release", "--json", want=0).stdout)
        self.assertEqual(([], NAMES), (planned["missing"], {s["step"] for s in planned["steps"]}))
        self.assertEqual("reads what this run makes", next(s["because"] for s in planned["steps"] if s["step"] == "sums"))
        p = self.begin()
        early = self.until("make-zip", "zip", "each/a-1.0.0-dev.2.zip")
        self.assertEqual({"make-zip", "zip", "each/a-1.0.0-dev.2.zip"}, early)
        self.assertEqual(NAMES, self.plan_names())
        os.unlink(self.gate)
        out = p.communicate(timeout=60)[0]
        self.assertEqual((0, NAMES), (p.returncode, self.until(*NAMES)), out)
        self.assertEqual(NAMES, self.plan_names())
        self.assertIn("the build has finished zip:", out)
        self.assertIn("PASS  the zip of 1.0.0-dev.2", out)
        # a run on the finished folder asks the very same questions
        keys = {s: self.result(s)["key"] for s in NAMES if not s.startswith("make-")}
        self.pipe("run", "checks", "--input", f"release={self.folder()}", want=0)
        self.assertEqual(keys, {s: self.result(s)["key"] for s in keys})

    def test_failed_preflight_starts_no_maker_even_with_keep_going(self):
        self.write("run/guard.sh", "#!/bin/bash\nexit 1\n")
        self.steps(STEPS.replace('"make-rest", "checks"]', '"make-rest", "checks", "gate-api-record"]') + """
[step.gate-api-record]
kind = "check"
run = "run/guard.sh"
why = "the last release"
""")
        self.commit()
        self.pipe("run", "release", "--keep-going", want=1, timeout=60)
        self.assertEqual({"gate-api-record"}, self.until("gate-api-record"))
        self.pipe("run", "release", "--only", "make-zip", want=1, timeout=60)
        self.assertEqual({"gate-api-record"}, self.until("gate-api-record"))

    def test_a_red_maker_ends_the_run(self):
        self.write("src/setup.txt", "red\n")
        self.commit()
        out = self.pipe("run", "release", want=1, timeout=60).stdout
        self.assertIn("FAIL    make-setup", out)
        self.assertEqual({"make-zip", "make-setup", "zip", "each/a-1.0.0-dev.2.zip"}, self.until("make-setup"))

    def test_killed_and_started_again(self):
        with open(self.gate, "w"):
            pass
        p = self.begin()
        self.until("zip")
        p.send_signal(signal.SIGKILL)
        p.communicate()
        os.unlink(self.gate)
        self.pipe("run", "release", "--cores", "4", want=0)
        self.assertEqual(1, len([n for n in os.listdir(self.runs) if n.startswith("release-")]))
        self.assertEqual(1, len([e for e in events(self) if e["ev"] == "end" and e["step"] == "make-zip"]))   # it was not made a second time
        self.assertFalse(os.path.exists(f"{self.runs}/{self.newest_run()}/made"))

    def test_a_file_that_the_stage_does_not_name(self):
        self.steps(STEPS.replace('files = ["release/a-{version}.zip"]\n', ""))
        self.commit()
        out = self.pipe("run", "release", want=4).stdout
        self.assertIn("there is a step each/a-1.0.0-dev.2.zip, which was not in the plan that this run began with", out)
        self.assertIn("files of [stage.NAME] must name every file", out)

    def test_a_file_that_nobody_made(self):
        self.steps(STEPS.replace("release/win/b-{version}.exe", "release/win/c-{version}.exe"))
        self.commit()
        self.assertIn("[stage.setup] files names release/win/c-1.0.0-dev.2.exe, and make-setup did not make it", self.pipe("run", "release", want=4).stdout)

    def test_two_that_make_the_same_file(self):
        self.write("run/rest.sh", '#!/bin/bash -e\nmkdir "$PIPE_OUT/release"\necho >"$PIPE_OUT/release/a-1.0.0-dev.2.zip"\n')
        self.commit()
        self.assertIn("release/a-1.0.0-dev.2.zip is made by make-rest and by another step", self.pipe("run", "release", want=4).stdout)

    def test_a_hold_stops_it_before_the_next_step(self):
        self.data(hold="wait for the labs")
        self.commit()
        self.assertIn("on hold: wait for the labs: nothing was built", self.pipe("run", "release", want=5).stdout)
        self.data()
        self.commit()
        with open(self.gate, "w"):
            pass
        p = self.begin()
        self.until("zip")
        self.data(hold="stop now")   # in the checkout of the run, not committed
        os.unlink(self.gate)
        out = p.communicate(timeout=60)[0]
        self.assertEqual(5, p.returncode, out)
        self.assertIn("no new step is started: on hold: stop now", out)
        self.assertNotIn("make-rest", {e["step"] for e in events(self) if e["ev"] == "start"})
        self.data()
        self.pipe("run", "release", "--cores", "4", want=0)

    def test_a_build_with_keys_made_for_a_test(self):
        """`pipe run release` makes it; only `pipe run release:VERSION` does not take it (test_publish_rules)."""
        self.data(more='[test_keys]\nauthenticode = "-----BEGIN CERTIFICATE-----"\nupdater = "x"\n')
        self.commit()
        self.pipe("run", "release", "--cores", "4", want=0)

    def test_a_place_with_another_version_stops_it_at_once(self):
        self.write("agent/skills/kiln-modding/references/setup.md", "nothing\n")
        self.commit()
        out = self.pipe("run", "release", want=1).stdout
        self.assertIn("setup.md: the MDK pack version does not say 1.0.0-dev.2 (and 2 more, above): nothing was built", out)
        self.assertFalse(os.path.exists(self.runs))

    def test_an_accepted_finding_and_the_values_of_the_data_file(self):
        self.write("run/look.sh", """
            #!/bin/bash -e
            [ "$1" = zip ] || exit 0
            test -z "${KILN_LAUNCHER_RELEASED+x}" || exit 2
            echo "$KILN_RELEASE_NAME|$KILN_NEXUS_ENABLED|${KILN_SECRET_FILES-none}"
            echo '{"verdict": "FAIL", "message": "bad", "findings": [{"file": "a.zip", "message": "old  words"}]}' >"$PIPE_REPORT"
            exit 1
            """)
        self.steps(STEPS.replace('deps = ["stage:zip"]', 'deps = ["stage:zip"]\nenv = ["KILN_RELEASE_NAME", "KILN_NEXUS_ENABLED", "KILN_SECRET_FILES", "KILN_LAUNCHER_RELEASED"]'))
        self.commit()
        self.pipe("run", "release", want=1, KILN_NEXUS_ENABLED="1", KILN_SECRET_FILES="/x", KILN_LAUNCHER_RELEASED="1")
        self.assertIn("1.0.0-dev.2|0|none", self.pipe("log", "zip", want=0).stdout)
        self.data(more='[[accept]]\ncheck = "zip"\nfile = "a.zip"\nfinding = "old words"\nreason = "it is known"\n')
        self.commit()
        self.assertIn("accepted zip: it is known", self.pipe("run", "release", want=0).stdout)

    def test_nothing_is_signed_that_is_in_no_commit(self):
        self.write("run/sign.sh", '#!/bin/sh\n[ "$1" ] || echo x >"$PIPE_OUT/signed"\n')
        self.steps(STEPS.replace('"make-rest", "checks"]', '"make-rest", "checks", "sign"]') + """
[step.sign]
run = "run/sign.sh"
verify = "run/sign.sh look"
why = "signed"
kind = "effect"
deps = ["make-zip"]
out = ["signed"]
""")
        self.commit()
        self.write("src/setup.txt", "not committed\n")
        out = self.pipe("run", "release", want=4).stdout
        self.assertIn("the checkout has changes that are in no commit, and sign signs or delivers", out)
        self.assertFalse(os.path.exists(self.runs), "nothing was begun")
        self.pipe("run", "release", "--ahead", want=0)
        self.commit()
        self.pipe("run", "release", "--cores", "4", want=0)

    def test_the_plan_says_when_the_machine_is_not_fresh(self):
        self.assertIn("a fresh machine, as far as", self.pipe("plan", "release", want=0).stdout)
        self.git("checkout", "-q", "-b", "other")
        self.write("run/look.sh", "#!/bin/sh\nexit 0\n")
        self.commit()
        self.pipe("run", "make-zip", want=0)
        self.git("checkout", "-q", "main")
        self.assertIn("NOT A FRESH MACHINE: code that is not in this release ran here: make-zip @", self.pipe("plan", "release", want=0).stdout)

    def test_what_is_asked_wrongly(self):
        self.assertIn("release makes that folder itself", self.pipe("run", "release", "--input", f"release={self.home}", want=4).stdout)
        self.assertIn("--only zip: it reads the folder that all of release makes", self.pipe("run", "release", "--only", "zip", want=4).stdout)
        self.assertIn("needs the folder 'release'", self.pipe("run", "checks", want=4).stdout)
        self.pipe("run", "release", "--only", "make-setup", want=0)
        self.pipe("run", "release", "--ahead", want=0)
        self.assertEqual({"make-zip", "make-setup", "make-rest"}, self.until("make-rest"))


class Rules(unittest.TestCase):
    def refused(self, needle, change, target="release"):
        with self.assertRaises(PipeError) as e:
            graph.makes(graph.parse({"pipeline/steps.toml": "schema = 1\n" + change(STEPS)}), target)
        self.assertIn(needle, str(e.exception))

    def test_the_words(self):
        self.refused("[target.release] names 'chekcs', which is no step. Did you mean checks", lambda s: s.replace('"make-rest", "checks"]', '"make-rest", "chekcs"]'))
        self.refused("name each other: release -> checks -> release", lambda s: s.replace('steps = ["sums", ', 'steps = ["release", "sums", '))
        self.refused("like names 'make-zpi', which is no [step.…] of this file. Did you mean make-zip", lambda s: s.replace('like = "make-zip"', 'like = "make-zpi"'))
        self.refused("which is like another one itself", lambda s: s + '[step.third]\nlike = "make-setup"\n')
        self.refused("but not make-rest, which makes another part", lambda s: s.replace('"make-setup", "make-rest", "checks"', '"make-setup", "checks"'))
        self.refused("[stage.folder] names no steps, and other stages do", lambda s: s.replace('steps = ["make-rest"]\n', "", 1))
        self.refused("[stage.folder] names 'sums', whose out puts nothing below", lambda s: s.replace('steps = ["make-rest"]', 'steps = ["sums"]'))
        self.refused("is not the path of one file below an input folder", lambda s: s.replace("release/a-{version}.zip", "release/a-*.zip"))
        self.refused("[stage.zip]: steps names the steps that make it", lambda s: s.replace('steps = ["make-zip"]', "steps = []"))

    def test_like_takes_everything_but_what_is_said_anew(self):
        d = graph.parse({"pipeline/steps.toml": "schema = 1\n" + STEPS})
        self.assertEqual({"run": "run/make.sh win/b-1.0.0-dev.2.exe setup", "why": "the setup", "kind": "pack", "src": ["src/setup.txt"],
                          "out": ["release/win/*.exe", "notes/setup.txt"]}, d.entries["make-setup"][1])
        self.assertEqual(["make-zip", "make-setup", "make-rest", "sums", "zip", "each"], d.targets["release"][1])


if __name__ == "__main__":
    unittest.main()
