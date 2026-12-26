# SPDX-License-Identifier: MIT
"""The release's checks in the engine beside the ones of tools/release/checks.sh: the same lines, every file looked at, and release.sh's
switch between the two (KILN_PIPE_STAGES, tools/release/lib/pipe-checks.sh)."""
import glob
import importlib.util
import json
import os
import re
import shlex
import shutil
import subprocess
import time
import tomllib
import types
import unittest

from tests.made_up import PIPE, MadeUp, release_steps

import graph as graphs
import keys
import stages

KILN = os.path.dirname(os.path.dirname(PIPE))
RELEASE = f"{KILN}/tools/release"
V = "1.2.3-dev.4"
NEW = ["every Rust program is built with the Rust that its own part pins (Enshwick's DLL: Enshwick's own)",
       "ShroudForge's source is public: the fork's branch holds the pinned commit; version.json, source archive and notices name it"]
FILES = f"""README.txt THIRD-PARTY-NOTICES.txt linux/kiln-launcher_{V}_amd64.AppImage linux/kiln-launcher_{V}_amd64.AppImage.sig
 linux/kiln-launcher_{V}_amd64.deb windows/kiln-launcher_{V}_x64-setup.exe windows/kiln-launcher_{V}_x64-setup.exe.sig
 nexus/linux/kiln-launcher_{V}_amd64.AppImage nexus/linux/kiln-launcher_{V}_amd64.deb nexus/windows/kiln-launcher_{V}_x64-setup.exe
 nexus/README.txt runtime/kiln-runtime-{V}.zip runtime/kiln-server-{V}.zip runtime/kilnctl runtime/kilnctl.exe runtime/kiln@.service
 runtime/deeper/a.zip sdk/kiln sdk/kiln.exe sdk/Kiln.Sdk.{V}.nupkg sdk/kiln-library-check-{V}.zip sdk/library-check/a.dll sdk/api/index.html
 sdk/api/a/b.html sdk/feed/index.json sdk/x.vsix samples/a.zip samples/deep/b.zip source/kiln-{V}-src.tar.gz source/other-src.tar.gz
 updates/github/latest.json a-new-folder/a-new-file.bin a-new-folder/.hidden a-new-folder/kiln-launcher_9_amd64.deb a-new-program.exe""".split()


def bash(text, **env):
    return subprocess.run(["bash", "-c", "set -euo pipefail\n" + text], env={"PATH": os.environ["PATH"], "HOME": "/nowhere", **env}, text=True,
                          capture_output=True, timeout=60)


def writable(src, dst):
    """A copy that can be written over again: in a step the files are read only."""
    shutil.copy(src, dst)
    os.chmod(dst, os.stat(dst).st_mode | 0o200)


class Catalogue(MadeUp):
    """The real step files over a made-up repository and a made-up release folder."""
    TOML = ("pipeline/steps.toml", "pipeline/checks/release.toml")

    def setUp(self):
        super().setUp()
        for p in self.TOML:
            os.makedirs(os.path.dirname(f"{self.repo}/{p}"), exist_ok=True)
            if p == "pipeline/steps.toml":
                self.write(p, release_steps())
            else:
                shutil.copy(f"{KILN}/{p}", f"{self.repo}/{p}")
            with open(f"{self.repo}/{p}", "rb") as f:
                entries = tomllib.load(f)
            for e in (*entries.get("step", {}).values(), *entries.get("check", {}).values()):
                for x in (e["run"].split()[0], *e["src"]):  # a file for each pattern: what is in it does not matter here
                    if ":" not in x and not os.path.exists(f"{self.repo}/{x.replace('*', 'x')}"):
                        self.write(x.replace("*", "x"), "", 0o755)
        self.commit()
        self.rel = f"{self.home}/release"
        for f in FILES:
            os.makedirs(os.path.dirname(f"{self.rel}/{f}"), exist_ok=True)
            with open(f"{self.rel}/{f}", "wb"):
                pass
        with open(f"{self.rel}/SHA256SUMS", "w", encoding="ascii"):
            pass
        os.mkdir(f"{self.home}/scratch")
        self.tree = keys.Tree.of(self.repo, f"{self.home}/scratch")
        self.addCleanup(os.chdir, os.getcwd())
        self.graph = graphs.load(self.tree, {"release": keys.Folder("release", self.rel)})


class TheCatalogue(Catalogue):
    def old_lines(self):
        """The texts that run_checks of checks.sh gives a normal dev release, from running it with a check that only writes them down."""
        for d in ("work/stage/sfi", "src/tools/sfi", "src/launcher/src-tauri"):
            os.makedirs(f"{self.home}/{d}")
        for f, text in (("src/tools/sfi/sfi_stage.py", ""), ("src/launcher/src-tauri/tauri.conf.json", '{"plugins": {"updater": {"pubkey": "x"}}}')):
            with open(f"{self.home}/{f}", "w", encoding="ascii") as out:
                out.write(text)
        r = bash(f"""work={self.home}/work src={self.home}/src out={self.rel} lib=/nowhere key=/nowhere/key version={V} build_id={V} nexus_build=1
                     setup=x nexus_setup=x rpm="" signing=1 A=a D=d S=s updater_files=() feed_url=https://frostdev.io/kiln/downloads/{V}/sdk/feed/
                     source {RELEASE}/checks.sh
                     check() {{ printf '%s\\n' "$1"; }}
                     run_checks""")
        self.assertEqual(0, r.returncode, r.stderr)
        return r.stdout.splitlines()

    # What checks.sh looks at in 1.0's launchers, which download their runtime, and the line the steps say today (None: they have none).
    # While something is in here release.sh asks checks.sh (pipe_checks_refused).
    NOT_YET = {
        "the Nexus builds carry the runtime and hold none of the self-update or the runtime's download (update feeds, updater key, updater "
        "plugin; no .sig; no pin): AppImage, deb, setup, installed exe":
            "the Nexus builds hold none of the self-update (update feeds, updater key, updater plugin; no .sig): AppImage, deb, setup, installed exe",
        "the direct builds hold their self-update (feeds, updater key, plugin) and this release's runtime pin, and no runtime":
            "the direct builds still hold their self-update (feeds, updater key, plugin)",
        "the runtime's download (.tar.zst) is the pinned one and gives the runtime zip back, byte for byte": None,
    }

    def test_the_same_lines_in_the_same_order_as_checks_sh_and_two_new_ones(self):
        lines = []
        for s in self.graph._names("release-checks"):
            why = self.graph.steps[s].why
            if why not in lines:
                lines.append(why)
        old = self.old_lines()
        # Includes both the runtime download check and the .NET import table check.
        self.assertEqual(32, len(old))
        self.assertLessEqual(self.NOT_YET.keys(), set(old))
        self.assertEqual([x for x in (self.NOT_YET.get(x, x) for x in old) if x] + NEW, lines)

    def test_the_old_checks_run_while_the_steps_do_not_look_at_the_runtimes_download(self):
        with open(f"{KILN}/pipeline/checks/release.toml", encoding="utf-8") as f:
            self.assertEqual("runtimepack.py" in f.read(), not self.NOT_YET, "pipe_checks_refused goes by that name: empty NOT_YET with the new step")

    def test_the_scan_sees_every_file_once(self):
        seen = {}
        for s in self.graph.steps.values():
            if s.entry.startswith("check-scan"):
                for f in dict(s.inputs)["release"]:
                    seen.setdefault(f, []).append(s.name)
        self.assertEqual({*FILES, "SHA256SUMS"}, set(seen), "a file that no scan step names is never looked at")
        self.assertEqual({}, {f: s for f, s in seen.items() if len(s) > 1})

    def test_a_step_names_the_same_files_in_both_tries(self):
        """All of what its src names when it sees only that, and no other when it sees the whole release (a red step's second try)."""
        self.write("bin/python3", f'#!/bin/sh\nshift 3\nprintf "%s\\n" "$@" >{self.home}/asked\n', 0o755)
        steps = [s for s in self.graph.steps.values() if s.entry.startswith(("check-scan", "check-glibc"))]
        self.assertLess(12, len(steps))
        for s in steps:
            own = sorted({*dict(s.inputs)["release"]} - {"SHA256SUMS"})  # the list itself is not looked at
            for view, files in (("own", dict(s.inputs)["release"]), ("whole", [*FILES, "SHA256SUMS"])):
                with self.subTest(step=s.name, view=view):
                    root = f"{self.home}/views/{s.name}-{view}"
                    for f in files:
                        os.makedirs(os.path.dirname(f"{root}/release/{f}"), exist_ok=True)
                        open(f"{root}/release/{f}", "w").close()
                    r = bash(shlex.join([f"{KILN}/{s.run[0]}", *s.run[1:]]), PATH=f"{self.repo}/bin:{os.environ['PATH']}", PIPE_IN=root, TMPDIR=self.home,
                             KILN_BUILD_HOME="/home/somebody")
                    self.assertEqual(0, r.returncode, r.stdout + r.stderr)
                    with open(f"{self.home}/asked", encoding="utf-8") as f:
                        asked = f.read().splitlines()
                    asked = asked[:next(i for i, x in enumerate(asked) if x.startswith("--"))]
                    self.assertEqual([f"{root}/release", *own], [asked[0], *(x.removeprefix(f"{root}/release/") for x in asked[1:])])

    def test_every_program_that_lies_in_the_folder_has_its_signature_checked(self):
        self.assertEqual({f for f in FILES if f.endswith((".exe", ".dll"))},
                         {f for f in dict(self.graph.steps["check-authenticode-files"].inputs)["release"] if not f.startswith("runtime/kiln-runtime-")})

    def test_who_looks_at_signatures_has_the_root_they_end_at(self):
        """A step sees only the files it names. The signing steps look at what they signed too, and a build that tries the pipeline does not show it: it has a signer of its own."""
        for path in ("pipeline/steps.toml", "pipeline/checks/release.toml", "pipeline/checks/pc.toml"):
            with open(f"{KILN}/{path}", "rb") as f:
                doc = tomllib.load(f)
            asks = {n: s["src"] for kind in ("step", "check") for n, s in doc.get(kind, {}).items() if "tools/release/authenticode.sh" in s.get("src", ())}
            self.assertTrue(asks, path)
            self.assertEqual([], [n for n, src in asks.items() if "tools/release/authenticode-root.pem" not in src], path)

    def test_the_tag_of_enshwick_and_the_rust_it_pins_move_together(self):
        """Enshwick's own rust-toolchain.toml is not in this repository, and a release only sees at its end that the two don't fit."""
        with open(f"{KILN}/native/plugins/enshwick/tools/build-runtime.sh", encoding="utf-8") as f:
            tag = re.search(r'^TAG="(.+)"$', f.read(), re.M)[1]
        with open(f"{KILN}/pipeline/image/lock.toml", "rb") as f:
            rust = {p["name"]: p["version"] for p in tomllib.load(f)["rust"]["part"]}["enshwick"]
        self.assertEqual(("v1.0.0", "1.100.1"), (tag, rust), "read the channel in rust-toolchain.toml at Enshwick's new tag, and write it into "
                                                             "pipeline/image/lock.toml (its commit too) and here")

    def test_every_check_of_this_file_is_asked_for(self):
        """check-rpm is not: only a stable release has an rpm, and pipe-checks.sh asks for it then. The other two look at what release.sh sees to itself."""
        asked = {self.graph.steps[s].entry for s in self.graph._names("release-checks")}
        self.assertEqual({"check-rpm", "check-folder-names", "check-beta-folder"}, set(self.graph.entries) - asked)
        with open(f"{KILN}/pipeline/steps.toml", "rb") as f:   # the target that makes a release by itself asks for them
            self.assertLessEqual({"check-rpm", "check-folder-names", "check-beta-folder"}, set(tomllib.load(f)["target"]["release"]["steps"]))

    def test_the_start_test_wants_only_the_folder_that_its_step_gives_it(self):
        """The step of the Nexus build has no linux/. The made-up distro ends the script before it needs Docker."""
        started = "--distro ubuntu22|arch2024\n"
        for kind, has, says in (("nexus", "nexus/linux", started), ("nexus", "linux", "start-test: no Nexus Linux build\n"),
                                ("direct", "linux", started), ("direct", "nexus/linux", "usage: ")):
            with self.subTest(kind=kind, has=has):
                rel = f"{self.home}/start-{kind}-{has.replace('/', '-')}"
                os.makedirs(f"{rel}/{has}")
                r = bash(f"{RELEASE}/linux-build/start-test.sh {rel} --distribution {kind} --distro made-up --out {rel}-out")
                self.assertEqual(2, r.returncode)
                self.assertTrue(r.stderr.startswith(says), r.stderr)


class WhileItIsBuilt(Catalogue):
    """KILN_PIPE_STAGES with the word files: which check begins when, on the machine that builds and on the PC."""
    TOML = (*Catalogue.TOML, "pipeline/checks/pc.toml")
    STAGES = "export cli runtime launcher-linux launcher-linux-final launcher-windows sdk samples folder".split()
    MADE = (("export", "source/.*"), ("cli", r"(runtime/kilnctl|sdk/kiln)(\.exe)?"), ("runtime", "runtime/kiln-runtime-.*"),
            ("launcher-linux", r"linux/.*\.deb|THIRD-PARTY-NOTICES\.txt"), ("launcher-linux-final", r"linux/.*\.AppImage|nexus/linux/.*"),
            ("launcher-windows", "(nexus/)?windows/.*-setup.exe"), ("sdk", r"sdk/[^/]*\.(nupkg|vsix)"), ("samples", "samples/.*"), ("folder", ".*"))
    # what looks at the whole folder, at files that only the last stage makes, or needs a machine without a build beside it
    LATE = {"release-checks": "check-sums check-sig check-appimage-direct check-appimage-nexus check-nsis-direct check-nsis-nexus check-wine-cli "
                              "check-debug-inspect check-updater-absent-installed check-library-check check-mcp "
                              "check-server-pack check-glibc-rest check-ubuntu-direct check-ubuntu-nexus check-template-library check-docs check-feed "
                              "check-authenticode-files check-scan-api check-scan-rest check-third-party-compiler",
            "pc-checks": "check-sums pc-signed pc-updater pc-scan-api pc-scan-rest"}

    def made_by(self, path):
        return next(s for s, p in self.MADE if re.fullmatch(p, path))

    def lying_there(self, stages):
        """The folders when these stages are finished and nothing else is there."""
        folders = {"release": keys.Folder("release", self.rel, grows=True), "relay": keys.Folder("relay", f"{self.home}/relay", grows=True)}
        for f in (*FILES, "SHA256SUMS"):
            if self.made_by(f) in stages:
                folders["release"].add(f)
        for f in os.listdir(f"{self.home}/relay") if "folder" in stages else ():
            folders["relay"].add(f)
        return folders

    def of(self, stages):
        """The steps at that moment."""
        return graphs.load(self.tree, self.lying_there(stages))

    def setUp(self):
        super().setUp()
        os.mkdir(f"{self.home}/relay")
        for f in ("signed.jsonl", "updater.pub"):
            open(f"{self.home}/relay/{f}", "w").close()
        self.whole = self.of(self.STAGES)

    def test_a_check_that_begins_early_reads_what_it_reads_in_the_end(self):
        """The engine stops a run where that is not so, in the middle of a release. So it is seen here first."""
        known = {}
        for target, late in self.LATE.items():
            waits = set()
            for s in self.whole.wanted(target):
                need = stages.reads(s, self.STAGES) or {self.made_by(p) for _, paths in s.inputs for p in paths}
                if set(need) == {"folder"}:   # one file that nobody gives out before: the made-up new ones
                    continue
                if "folder" in need:
                    waits.add(s.name)
                    continue
                self.assertFalse(s.problem, s.name)
                then = known.setdefault(frozenset(need), self.of(need))
                self.assertIn(s.name, then.steps, f"{s.name} is not there yet when {', '.join(need)} are finished")
                t = then.steps[s.name]
                self.assertEqual((s.inputs, s.run, s.src, s.why, s.problem), (t.inputs, t.run, t.src, t.why, t.problem), s.name)
                open_ = types.SimpleNamespace(names=self.STAGES, open=[x for x in self.STAGES if x not in need], folders=self.lying_there(need))
                self.assertIn(s.name, [x.name for x in stages.startable(then.wanted(target), open_)])
            self.assertEqual(set(late.split()), waits, f"{target}: what waits for the whole folder")

    def test_the_pc_says_the_lines_that_remote_build_sh_says_without_the_word(self):
        with open(f"{RELEASE}/remote-build.sh", encoding="utf-8") as f:
            old = re.findall(r'^ *check "(.*?)" ', f.read(), re.M)
        self.assertEqual(5, len(old))
        lines = []
        for s in self.whole._names("pc-checks"):
            if self.whole.steps[s].why not in lines:
                lines.append(self.whole.steps[s].why)
        self.assertEqual(old, lines)

    def test_the_pc_looks_for_its_secrets_in_every_file_once(self):
        def scanned(prefix):
            return {s.name.removeprefix(prefix): dict(s.inputs)["release"] for s in self.whole.steps.values() if s.entry.startswith(prefix + "scan")}
        pc = scanned("pc-")
        self.assertEqual(sorted((*FILES, "SHA256SUMS")), sorted(f for files in pc.values() for f in files))
        self.assertEqual(scanned("check-"), pc, "the same parts as where it was built")

    def test_the_pc_leaves_out_one_check_with_keys_made_for_a_test(self):
        with open(f"{RELEASE}/lib/remote-early.sh", encoding="utf-8") as f:
            only = re.search(r'for s in (.*?); do only\+=', f.read())[1].split()
        self.assertEqual({"pc-authenticode"}, {self.whole.steps[s].entry for s in self.whole._names("pc-checks")} - set(only))

    def test_nothing_of_the_secrets_is_part_of_a_key(self):
        for s in self.whole.wanted("pc-checks"):
            if s.entry.startswith("pc-scan"):
                self.assertEqual({"KILN_BUILD_HOME", "KILN_SECRET_FILES", "KILN_SECRET_SET"}, set(s.env), "their names and a made-up word, never what is in them")


class TheSwitch(MadeUp):
    @staticmethod
    def stage_10():
        """Stage 10 as it stands in release.sh, and the script's last line."""
        with open(f"{RELEASE}/release.sh", encoding="utf-8") as f:
            text = f.read()
        last = text.rstrip().splitlines()[-1]
        assert "exit 1" in last, last
        return re.search(r"^# -+ 10\. checks\n(.*?)^# The API record:", text, re.S | re.M)[1] + "\n" + last

    AROUND = """checks=1 cur_stage=checks
                stage_run() { true; }; step() { :; }; stage_done() { echo "stamped $*"; }; resume_py() { echo "not stamped"; }
                note() { echo "$*" >>"$log"; }; end_tree() { [[ $# == 0 ]]; }
                """

    def stage(self, want=0, **env):
        """release.sh's stage 10 with stand-ins for the two ways."""
        os.makedirs(f"{self.home}/here/lib", exist_ok=True)
        for f, name in (("checks.sh", "run_checks"), ("lib/pipe-checks.sh", "pipe_checks")):
            with open(f"{self.home}/here/{f}", "w", encoding="ascii") as out:
                out.write(f'{name}() {{ [[ -n ${{NONE:-}} ]] || results+=("PASS  by {name}"); [[ -z ${{RED:-}} ]] || results+=("FAIL  x")\n'
                          'for ((i = 0; i < ${MANY:-0}; i++)); do results+=("PASS  check $i"); done; }\n')
        r = bash(f"here={self.home}/here lib={self.home}/here/lib log={self.home}/log work=/nowhere\n{self.AROUND}{self.stage_10()}", **env)
        self.assertEqual(want, r.returncode, r.stderr)
        return r.stdout

    def test_without_the_word_the_old_checks_run(self):
        for env in ({}, {"KILN_PIPE_STAGES": ""}, {"KILN_PIPE_STAGES": "launcher"}, {"KILN_PIPE_STAGES": "prechecks checks2"}):
            self.assertEqual("PASS  by run_checks\nstamped checks --data results=PASS  by run_checks\n", self.stage(**env), env)

    def test_with_the_word_the_engine_does_them(self):
        for v in ("checks", "launcher checks", "checks launcher"):
            self.assertEqual("PASS  by pipe_checks\nstamped checks --data results=PASS  by pipe_checks\n", self.stage(KILN_PIPE_STAGES=v), v)

    def test_a_red_line_leaves_the_stage_open(self):
        self.assertEqual("PASS  by pipe_checks\nFAIL  x\nnot stamped\n", self.stage(KILN_PIPE_STAGES="checks", RED="1", want=1))
        self.assertEqual("PASS  by run_checks\nFAIL  x\nnot stamped\n", self.stage(RED="1", want=1))

    def test_a_red_line_before_many_others_is_seen(self):
        """`printf … | grep -q FAIL` is not: grep leaves at the first one, printf dies of that, and with pipefail that reads as "no FAIL"."""
        self.assertTrue(self.stage(KILN_PIPE_STAGES="checks", RED="1", MANY="20000", want=1).endswith("PASS  check 19999\nnot stamped\n"))

    def test_checks_that_say_nothing_are_red(self):
        for env in ({}, {"KILN_PIPE_STAGES": "checks"}):
            self.assertEqual(f"FAIL  no check ran (see {self.home}/log)\nnot stamped\n", self.stage(NONE="1", want=1, **env))

    # ------------------------------------------------------------ pipe-checks.sh itself

    HERE = ("worktree=0 channel=dev name=1.0 launcher_only=0 skip_windows=0 signing=1 host_build=0 feed_url=https://frostdev.io/kiln/downloads/1.0/sdk/feed/ "
            "version=1.0 rpm= key=/nowhere/key results=()")

    def refused(self, change="", **env):
        r = bash(f"{self.HERE} repo={self.repo} full=$(git -C {self.repo} rev-parse HEAD~1)\n{change}\n"
                 f"source {RELEASE}/lib/pipe-checks.sh; pipe_checks_refused", **env)
        self.assertEqual("", r.stderr)
        return r.stdout.strip()

    def test_builds_that_the_steps_do_not_fit(self):
        self.write("a.txt", "a\n")
        self.commit()
        self.write("tools/release/x.sh", "newer release tools\n")
        self.write("pipeline/steps.toml", "newer steps\n")
        self.commit()
        self.assertEqual("", self.refused())
        for change, words in (("worktree=1", "the working tree"), ("channel=beta", "a test build"), ("launcher_only=1", "launcher alone"),
                              ("skip_windows=1", "without the Windows"), ("signing=0", "not signed"), ("host_build=1", "own glibc"),
                              ("feed_url=https://example.invalid/", "KILN_FEED_URL")):
            self.assertIn(words, self.refused(change), change)
        self.assertIn("KILN_RELEASE_OVERLAY", self.refused(KILN_RELEASE_OVERLAY="/x"))
        # the launchers' runtime download: the steps have to read it before they may answer for a release that has one
        self.write("tools/release/lib/runtimepack.py", "")
        self.write("pipeline/checks/release.toml", 'src = ["tools/release/lib/release.py"]\n')
        self.commit()
        self.assertIn("do not check that download and its pin yet", self.refused())
        self.write("pipeline/checks/release.toml", 'src = ["tools/release/lib/runtimepack.py"]\n')
        self.commit()
        self.assertEqual("", self.refused())
        self.write("b.txt", "nobody added it\n")
        self.assertIn("uncommitted files", self.refused())
        self.commit()
        self.assertIn("sources are not the ones of", self.refused(f"full=$(git -C {self.repo} rev-parse HEAD~2)"))

    def test_a_build_on_a_rented_machine_may_have_the_same_newer_files(self):
        """remote-build.sh refuses a checkout with anything else newer than the release: with a list that is shorter than the steps' own, a repaired lab
        could not be used for a --resume."""
        lists = []
        for name in ("lib/pipe-checks.sh", "remote-build.sh"):
            with open(f"{RELEASE}/{name}", encoding="utf-8") as f:
                lists.append(sorted(re.findall(r"':\(exclude\)([^']+)'", f.read())))
        self.assertEqual(lists[0], lists[1])
        self.assertIn("labs", lists[0])

    def go(self, steps, before="", words="checks", killed=False):
        """Stage 10 of release.sh with the word, the real pipe-checks.sh and the real engine, on made-up checks. -> (its lines, release.log)"""
        os.makedirs(f"{self.home}/here/linux-build", exist_ok=True)
        with open(f"{self.home}/here/linux-build/start-image.sh", "w", encoding="ascii") as f:
            f.write("#!/bin/sh\necho two images\n")
        os.chmod(f"{self.home}/here/linux-build/start-image.sh", 0o755)
        os.makedirs(f"{self.home}/out", exist_ok=True)
        with open(f"{self.home}/out/a.txt", "w", encoding="ascii") as f:
            f.write("a\n")
        shutil.copytree(PIPE, f"{self.repo}/tools/pipe", ignore=shutil.ignore_patterns("tests", "__pycache__"), dirs_exist_ok=True, copy_function=writable)
        self.write(".gitignore", "__pycache__/\n")
        self.steps(steps)
        self.commit()
        return self.go_on(before, words, killed)

    def go_on(self, before="", words="checks", killed=False):
        """The same again, as release.sh --resume does it. It must end like release.sh: 1 and no stamp with a red line, else 0 and a stamp.
        killed: `before` kills it, and that is all that is asked."""
        r = bash(f"""{self.HERE} repo={self.repo} full=$(git -C {self.repo} rev-parse HEAD) here={self.home}/here lib={RELEASE}/lib
                     out={self.home}/out work={self.home}/work log={self.home}/log; mkdir -p "$work"; : >"$log"
                     {self.AROUND}
                     stage_done() {{ echo stamped; }}
                     {before}
                     {self.stage_10()}
                     [[ ! -v PIPE_RUNS && ! -v KILN_SECRET_FILES ]] || echo "they stay set for the rest of release.sh" """,
                 KILN_PIPE_STAGES=words, **{k: v for k, v in self.env().items() if k not in ("PIPE_STORE", "PIPE_RUNS")})
        with open(f"{self.home}/log", encoding="utf-8") as f:
            log = f.read()
        if killed:
            return self.assertEqual(-9, r.returncode, r.stdout + r.stderr + log)
        lines = r.stdout.splitlines()
        results = [x for x in lines if x.startswith(("PASS  ", "FAIL  "))]
        red = any(x.startswith("FAIL") for x in results)
        self.assertTrue(results, r.stdout + r.stderr + log)
        self.assertEqual(1 if red else 0, r.returncode, r.stdout + r.stderr)
        self.assertEqual([*results, "not stamped" if red else "stamped"], lines, r.stdout)
        self.assertEqual(results, [x for x in log.splitlines() if re.match("(PASS|FAIL)  ", x)])  # remote-verify.sh counts the lines that begin so
        return results, log

    def short(self, lines):
        """Without what differs from run to run: which run a result is from, and when a check that is green now was red."""
        lines = [re.sub(r" \(as it was in \S+: pipe log \S+\)$", "", x) for x in lines]
        return [re.sub(r" \(red before with the same inputs: ([A-Z]+), \S+ on \S+: pipe log \S+\)$", r" (red before: \1)", x) for x in lines]

    def one(self, name, script, more=""):
        self.write(f"pipeline/run/{name}.sh", "#!/usr/bin/env bash\n" + script + "\n")
        return (f'[step.{name}]\nrun = "pipeline/run/{name}.sh"\nsrc = ["release:a.txt"]\nkind = "check"\ntier = "release"\nclass = "release"\n'
                f'why = "the text of {name}"\n{more}\n')

    HEAD = '[input.release]\nwhy = "x"\n[target.release-checks]\nwhy = "x"\nsteps = [%s]\n'

    def test_its_lines_and_its_log(self):
        text = self.HEAD % '"check-a", "check-ubuntu-direct", "check-c", "check-d"'
        text += self.one("check-a", "echo PASS  not a result; cat $PIPE_IN/release/a.txt")
        text += self.one("check-ubuntu-direct", "echo a picture >$PIPE_OUT/screen.png", 'out = ["screen.*"]')
        text += self.one("check-c", 'echo "FAIL  what is wrong"; exit 1')
        text += self.one("check-d", """echo '{"verdict": "UNSURE", "message": "x"}' >$PIPE_REPORT; exit 1""")
        lines, log = self.go(text)
        self.assertEqual(["PASS  the text of check-a", "PASS  the text of check-ubuntu-direct",
                          f"FAIL  the text of check-c (see pipe log check-c) (see {self.home}/log)",
                          f"FAIL  the text of check-d (see pipe log check-d) [UNSURE] (see {self.home}/log)"], lines)
        self.assertIn("  | FAIL  what is wrong", log)
        with open(f"{self.home}/work/checks/start-ubuntu22/screen.png", encoding="ascii") as f:
            self.assertEqual("a picture\n", f.read())

    def test_an_engine_that_cannot_start_is_a_fail(self):
        lines, log = self.go(self.HEAD % '"check-a"' + "[step.check-a]\nrun = 5\n")
        self.assertEqual([f"FAIL  release-checks gave no results: tools/pipe ended with 4 (see {self.home}/log)"], lines)
        self.assertIn("pipeline/steps.toml", log)

    def test_all_green(self):
        lines, _ = self.go(self.HEAD % '"check-a"' + self.one("check-a", "true"))
        self.assertEqual(["PASS  the text of check-a"], lines)

    def test_an_engine_that_cannot_start_does_not_show_the_run_before(self):
        text = self.HEAD % '"check-a"' + self.one("check-a", "true")
        self.assertEqual(["PASS  the text of check-a"], self.go(text)[0])
        self.assertEqual([f"FAIL  release-checks gave no results: tools/pipe ended with 4 (see {self.home}/log)"], self.go(text + "[step.check-b]\nrun = 5\n")[0])

    def test_an_engine_that_is_killed(self):
        kill = f"""kill -9 "$(sed -n 's/.*"ev": "begin".*"pid": \\([0-9]*\\).*/\\1/p' {self.home}/work/pipe/runs/*/journal.jsonl | tail -1)"; sleep 20"""
        text = self.HEAD % '"check-a", "check-b"' + self.one("check-a", "true") + self.one("check-b", kill, 'deps = ["check-a"]')
        lines, _ = self.go(text)
        self.assertEqual(["PASS  the text of check-a", f"FAIL  the text of check-b (see pipe log check-b) [NOT RUN] (see {self.home}/log)"], lines)

    def test_machine_trouble_is_a_fail_and_the_next_try_goes_on(self):
        trouble = f"""[[ ! -e {self.home}/mended ]] || exit 0; echo '{{"verdict": "INFRA", "message": "no network"}}' >$PIPE_REPORT; exit 1"""
        text = self.HEAD % '"check-a", "check-b"' + self.one("check-a", f"echo once >>{self.home}/count") + self.one("check-b", trouble)
        lines, _ = self.go(text)
        self.assertEqual(["PASS  the text of check-a", f"FAIL  the text of check-b (see pipe log check-b) [INFRA] (see {self.home}/log)"], lines)
        open(f"{self.home}/mended", "w").close()
        self.assertEqual(["PASS  the text of check-a", "PASS  the text of check-b"], self.go_on()[0])
        with open(f"{self.home}/count", encoding="ascii") as f:
            self.assertEqual("once\n", f.read())

    def test_somebody_accepts_what_a_check_could_not_decide(self):
        text = self.HEAD % '"check-a", "check-b"' + self.one("check-a", "true")
        text += self.one("check-b", """echo '{"verdict": "UNSURE", "message": "x"}' >$PIPE_REPORT; exit 1""")
        self.assertEqual(f"FAIL  the text of check-b (see pipe log check-b) [UNSURE] (see {self.home}/log)", self.go(text)[0][1])
        self.pipe("accept", "check-b", "--reason", "looked at by hand", "--by", "somebody", want=0, PIPE_RUNS=f"{self.home}/work/pipe/runs",
                  PIPE_STORE=f"{self.home}/work/pipe/store")
        self.assertEqual(["PASS  the text of check-a", "PASS  the text of check-b (accepted: check-b: looked at by hand, somebody)"], self.go_on()[0])
        with open(f"{self.home}/out/a.txt", "a", encoding="ascii") as f:  # other files: nobody has looked at those
            f.write("b\n")
        self.assertEqual(f"FAIL  the text of check-b (see pipe log check-b) [UNSURE] (see {self.home}/log)", self.go_on()[0][1])

    def test_half_a_file_of_results_is_a_fail(self):
        """As a full disk leaves it."""
        half = 'python3() { [[ $* != *pipe_checks.py* ]] || { echo "PASS  the text of check-a" >"$work/checks/release-checks.results"; return 1; }; }'
        text = self.HEAD % '"check-a", "check-b"' + self.one("check-a", "true") + self.one("check-b", "exit 1")
        self.assertEqual([f"FAIL  release-checks gave no results: tools/pipe ended with 1 (see {self.home}/log)"], self.go(text, before=half)[0])

    def test_all_green_but_an_engine_that_ended_badly_is_a_fail(self):
        spec = importlib.util.spec_from_file_location("pipe_checks", f"{RELEASE}/lib/pipe_checks.py")
        m = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(m)
        self.assertEqual(["PASS  a"], m.results(["PASS  a"], 0, "LOG"))
        self.assertEqual(["PASS  a", "FAIL  the checks in tools/pipe ended with exit code 3 (see LOG)"], m.results(["PASS  a"], 3, "LOG"))
        self.assertEqual(["FAIL  b [NOT RUN] (see LOG)"], m.results(["NOT RUN  b"], 1, "LOG"))
        self.assertEqual(["FAIL  the checks in tools/pipe ended with exit code 0 and looked at nothing (see LOG)"], m.results([], 0, "LOG"))

    def test_an_rpm_is_asked_for_when_there_is_one(self):
        text = self.HEAD % '"check-a"' + self.one("check-a", "true") + self.one("check-rpm", "echo no kiln-launcher in it; exit 1")
        lines, _ = self.go(text, before="rpm=x.rpm")
        self.assertEqual(["PASS  the text of check-a", f"FAIL  the text of check-rpm (see pipe log check-rpm) (see {self.home}/log)"], lines)

    # ------------------------------------------------------------ with the word files too

    def early(self, then="", first="", last=""):
        """release.sh between its plan and stage 10: its own lines, then a build of two stages. `then`: what happens before the last one;
        `first`: before the checks begin beside it; `last`: when all of it is listed."""
        with open(f"{RELEASE}/release.sh", encoding="utf-8") as f:
            text = f.read()
        ends = "\n".join(re.search(rf"^{name}\(\) \{{.*?^\}}|^{name}\(\) \{{.*\}}$", text, re.M | re.S)[0] for name in ("tree_of", "end_tree"))
        block = re.search(r"^# KILN_PIPE_STAGES with the word files.*?^fi$", text, re.S | re.M)[0]
        return f"""
            {ends}
            declare -A plan=([checks]=run)
            count={self.home}/count
            {first}
            {block}
            mkdir -p $work/samples $out/samples; echo "a sample" >$work/samples/a.zip; cp $work/samples/a.zip $out/samples/
            python3 -I $lib/release.py sums $out >/dev/null
            early_stage samples
            {then}
            early_stage folder
            {last}
            """

    # what happens until the check of the samples has ended; a red one is tried again when the build is over
    ENDED = """for ((i = 0; i < 300; i++)); do grep -qsE '"ev": "(end|again)".*check-samples' $work/pipe/runs/*/journal.jsonl && break; sleep 0.1; done"""

    def two(self, script="true"):
        stages_ = "".join(f"[stage.{s}]\nwhy = 'x'\n" for s in WhileItIsBuilt.STAGES)
        when = f"[[ -e {self.home}/work/early/lists/folder.json ]] && echo late >>{self.home}/count || echo early >>{self.home}/count\n"
        return (stages_ + self.HEAD % '"check-a", "check-samples"' + self.one("check-a", "cat $PIPE_IN/release/a.txt") +
                self.one("check-samples", when + script, 'deps = ["stage:samples"]').replace("release:a.txt", "release:samples/*"))

    def count(self):
        with open(f"{self.home}/count", encoding="ascii") as f:
            return f.read().split()

    BOTH = ["PASS  the text of check-a", "PASS  the text of check-samples"]

    def test_files_and_checks_the_checks_begin_beside_the_build(self):
        lines, log = self.go(self.two(), self.early(self.ENDED), "checks files")
        self.assertEqual((self.BOTH, ["early"]), (lines, self.count()))
        self.assertIn("checks: they begin when their files are finished", log)
        self.assertRegex(log, "the build has finished .*folder: 1 more steps can start, and that was all of it")

    def afresh(self):
        for f in ("count", "mended", "work", "out"):
            subprocess.run(["rm", "-rf", f"{self.home}/{f}"], check=True)

    def test_files_alone_starts_no_check_beside_the_build(self):
        os.makedirs(f"{self.home}/here")
        with open(f"{self.home}/here/checks.sh", "w", encoding="ascii") as f:
            f.write('run_checks() { results+=("PASS  by run_checks"); }\n')
        lines, _ = self.go(self.two(), self.early("[[ -z $early_pid && -e $work/early/lists/samples.json ]]"), "files")
        self.assertEqual((["PASS  by run_checks"], False), (lines, os.path.exists(f"{self.home}/count")))

    def test_without_the_word_files_nothing_is_given_out(self):
        self.assertEqual(self.BOTH, self.go(self.two(), self.early("[[ -z $early_pid && ! -e $work/early ]]"), "checks")[0])
        self.assertEqual(1, len(self.count()))

    def test_trouble_beside_the_build_leads_back_to_the_finished_folder(self):
        engine = "$(sed -n 's/.*\"ev\": \"begin\".*\"pid\": \\([0-9]*\\).*/\\1/p' $work/pipe/runs/*/journal.jsonl | tail -1)"
        for what, then, words in (("nothing is given out any more", "echo 'sdk: no space' >$early_dir/failed", ""),
                                  ("the engine is gone", f"kill -9 {engine}", "ended with 137"),
                                  ("a file changes that was given out", "echo x >>$early_dir/release/samples/a.zip", "gave no answer: pipe_checks.py: INFRA")):
            with self.subTest(what):
                self.afresh()
                lines, log = self.go(self.two(), self.early(self.ENDED + "\n" + then), "checks files")
                self.assertEqual((self.BOTH, 2), (lines, len(self.count())), log)
                self.assertIn(words, log)

    def test_no_answer_from_beside_the_build_is_asked_for_again(self):
        """None of these says anything about the release's files: the same checks run on the finished folder, and those count."""
        early = f"[[ ! -e {self.home}/work/early/lists/folder.json ]]"
        unsure = f"""{early} && echo '{{"verdict": "UNSURE", "message": "too slow to say"}}' >$PIPE_REPORT; true"""
        sums = "python3 -I $lib/release.py sums $out >/dev/null"
        for what, script, hooks, words, count in (
                ("the engine does not start", "true", {"first": 'nproc() { [[ ! -e $work/early/sh ]] && : >"$work/early/sh" && echo "1 1" || command nproc; }'},
                 "no run in ", ["late"]),
                ("a check cannot decide", unsure, {"then": self.ENDED}, "UNSURE: UNSURE  the text of check-samples", ["early", "late"]),
                ("a file of the folder is made again after the checks", "true",
                 {"then": self.ENDED, "last": f"echo newer >>$out/samples/a.zip; {sums}"}, "SHA256SUMS in the folder is another file", ["early", "late"]),
                ("one more file is in the folder after the checks", "true", {"then": self.ENDED, "last": "echo x >$out/samples/b.zip"}, "samples/b.zip",
                 ["early", "late"])):
            with self.subTest(what):
                self.afresh()
                lines, log = self.go(self.two(script), self.early(**hooks), "checks files")
                want = [f"{x} (red before: UNSURE)" if words.startswith("UNSURE") and x.endswith("check-samples") else x for x in self.BOTH]
                self.assertEqual((want, count), (self.short(lines), self.count()), log)
                self.assertRegex(log, r"the checks beside the build gave no answer: .*" + re.escape(words))
                self.assertIn("They run again, on the finished folder", log)

    def test_a_release_that_is_killed_leaves_no_engine(self):
        self.go(self.two(), "", "checks")
        self.afresh()
        r = bash(f"""{self.HERE} repo={self.repo} full=$(git -C {self.repo} rev-parse HEAD) here={self.home}/here lib={RELEASE}/lib out={self.home}/out
                     work={self.home}/work log={self.home}/log; mkdir -p $work $out; echo a >$out/a.txt; {self.AROUND}
                     {self.early(self.ENDED + "; exec >&-; kill -9 $$")}""",
                 KILN_PIPE_STAGES="checks files", **{k: v for k, v in self.env().items() if k not in ("PIPE_STORE", "PIPE_RUNS")})
        self.assertEqual(-9, r.returncode, r.stderr)
        with open(glob.glob(f"{self.home}/work/pipe/runs/*/journal.jsonl")[0], encoding="utf-8") as f:
            pid = next(json.loads(x) for x in f if '"ev": "begin"' in x)["pid"]
        end = time.monotonic() + 15
        while os.path.exists(f"/proc/{pid}"):
            self.assertLess(time.monotonic(), end, "the engine still waits for a build that nobody makes any more")
            time.sleep(0.1)

    def test_a_red_check_and_the_next_try_with_and_without_the_words(self):
        with_, without = (self.early(self.ENDED), "checks files"), ('mkdir -p $out/samples; echo "a sample" >$out/samples/a.zip', "checks")
        for first, second in ((with_, with_), (with_, without), (without, with_)):
            with self.subTest(first=first[1], second=second[1]):
                self.afresh()
                text = self.two(f"[[ -e {self.home}/mended ]] || {{ echo it is broken; exit 1; }}")
                lines, log = self.go(text, *first)
                self.assertEqual([self.BOTH[0], f"FAIL  the text of check-samples (see pipe log check-samples) (see {self.home}/log)"], lines)
                self.assertIn("  | it is broken", log)
                open(f"{self.home}/mended", "w").close()
                self.assertEqual([self.BOTH[0], f"{self.BOTH[1]} (red before: FAIL)"], self.short(self.go_on(*second)[0]))

    # ------------------------------------------------------------ the word gate: the labs on real servers, a run of their own

    def gate(self, script="true", more=""):
        """The same release with two labs behind the stage of the samples."""
        labs = "".join(f"""[check.gate-lab-{n}]\nrun = "pipeline/run/lab-{n}.sh"\nsrc = ["release:samples/*"]\ndeps = ["stage:samples"]\nkind = "lab"\n"""
                       f"""out = ["lab/**"]\ntier = "release"\nclass = "release"\nowner = "x"\nprotects = "x"\nwhy = "lab {n}"\n""" for n in "ab")
        when = f"[[ -e {self.home}/work/early/lists/folder.json ]] && echo late >>{self.home}/gate-count || echo early >>{self.home}/gate-count\n"
        self.write("pipeline/run/lab-a.sh", "#!/usr/bin/env bash\nmkdir $PIPE_OUT/lab; echo a server >$PIPE_OUT/lab/kiln.log\n" + when + script + "\n")
        self.write("pipeline/run/lab-b.sh", "#!/usr/bin/env bash\nmkdir $PIPE_OUT/lab; echo a server >$PIPE_OUT/lab/kiln.log; echo ${PIPE_FIRST:-} \n")
        self.write("pipeline/checks/gate.toml", 'schema = 1\n[target.release-gate]\nwhy = "x"\nsteps = ["gate-lab-a", "gate-lab-b"]\n' + labs + more)
        return self.two()

    LABS = ["PASS  lab a", "PASS  lab b"]
    LABS_ENDED = """for ((i = 0; i < 300; i++)); do [[ $(grep -shE '"ev": "(end|again)".*gate-lab-' $work/pipe/gate-runs/*/journal.jsonl | wc -l) -ge 2 ]] && break; sleep 0.1; done"""

    def gate_count(self):
        with open(f"{self.home}/gate-count", encoding="ascii") as f:
            return f.read().split()

    def test_the_labs_run_beside_the_build_and_their_lines_follow_the_checks(self):
        lines, log = self.go(self.gate(), self.early(self.ENDED + "\n" + self.LABS_ENDED), "checks files gate")
        self.assertEqual((self.BOTH + self.LABS, ["early"], ["early"]), (lines, self.count(), self.gate_count()), log)
        self.assertIn("gate: the labs begin when the runtime is finished", log)
        self.assertFalse(os.path.exists(f"{self.home}/work/checks/gate"), "only what is not green leaves its evidence")

    def test_the_labs_without_the_word_files_and_none_without_their_own(self):
        lines, _ = self.go(self.gate(), 'mkdir -p $out/samples; echo "a sample" >$out/samples/a.zip', "checks gate")
        self.assertEqual(self.BOTH + self.LABS, lines)
        self.afresh()
        self.assertEqual(self.BOTH, self.go_on('mkdir -p $out/samples; echo a >$out/a.txt; echo "a sample" >$out/samples/a.zip', "checks")[0])

    def test_a_red_lab_stops_the_release_and_the_others_are_played_all_the_same(self):
        lines, _ = self.go(self.gate("echo the dog did not come; exit 1"), self.early(self.ENDED + "\n" + self.LABS_ENDED), "checks files gate")
        self.assertEqual(self.BOTH + [f"FAIL  lab a (see pipe log gate-lab-a) (see {self.home}/log)", "PASS  lab b"], lines)
        with open(f"{self.home}/work/checks/gate/gate-lab-a/lab/kiln.log", encoding="ascii") as f:
            self.assertEqual("a server\n", f.read())

    def test_a_lab_that_cannot_say_needs_somebodys_word(self):
        said = """echo '{"verdict": "UNSURE", "message": "the server was slow"}' >$PIPE_REPORT; exit 1"""
        before = 'mkdir -p $out/samples; echo "a sample" >$out/samples/a.zip'
        lines, _ = self.go(self.gate(said), before, "checks gate")
        self.assertEqual(self.BOTH + [f"FAIL  lab a (see pipe log gate-lab-a) [UNSURE] (see {self.home}/log)", "PASS  lab b"], lines)
        self.pipe("accept", "gate-lab-a", "--reason", "looked at by hand", "--by", "somebody", want=0, PIPE_RUNS=f"{self.home}/work/pipe/gate-runs",
                  PIPE_STORE=f"{self.home}/work/pipe/store")
        self.assertEqual("PASS  lab a (accepted: gate-lab-a: looked at by hand, somebody)", self.go_on(before, "checks gate")[0][2])

    def test_no_answer_of_the_labs_beside_the_build_is_asked_for_again(self):
        """The build may have been what made the server slow, both times: the labs alone are played again, not the checks."""
        slow = f"""[[ -e {self.home}/work/early/lists/folder.json ]] || echo '{{"verdict": "UNSURE", "message": "slow"}}' >$PIPE_REPORT; true"""
        lines, log = self.go(self.gate(slow), self.early(self.ENDED + "\n" + self.LABS_ENDED), "checks files gate")
        self.assertEqual((self.BOTH + ["PASS  lab a (red before: UNSURE)", "PASS  lab b"], ["early"], ["early", "early", "late"]),
                         (self.short(lines), self.count(), self.gate_count()), log)
        with open(f"{self.home}/work/checks/gate/early/gate-lab-a/lab/kiln.log", encoding="ascii") as f:
            self.assertEqual("a server\n", f.read())
        self.assertEqual(["early"], os.listdir(f"{self.home}/work/checks/gate"), "the green ones leave nothing")

    def test_a_lab_that_is_red_once_leaves_what_it_was_red_with(self):
        """Red and then green beside the build, green on the finished folder: the fault that comes and goes can still be looked at."""
        once = f"""[[ -e {self.home}/was-red ]] || {{ touch {self.home}/was-red; echo the dog did not come >$PIPE_OUT/lab/kiln.log; exit 1; }}"""
        lines, log = self.go(self.gate(once), self.early(self.ENDED + "\n" + self.LABS_ENDED), "checks files gate")
        self.assertEqual((self.BOTH + ["PASS  lab a (red before: UNSURE)", "PASS  lab b"], "early"), (self.short(lines), self.gate_count()[0]), log)
        said = {}
        for f in ("lab", "red-1/lab"):
            with open(f"{self.home}/work/checks/gate/early/gate-lab-a/{f}/kiln.log", encoding="ascii") as text:
                said[f] = text.read()
        self.assertEqual({"lab": "a server\n", "red-1/lab": "the dog did not come\n"}, said)

    def killed_while_a_lab_plays(self, words, before, again, first):
        """release.sh is killed when lab a has begun for the first time (`first`: what the lab does then); --resume has to end with every line green."""
        self.go(self.gate(f"[[ -e {self.home}/lab ]] && exit 0; echo $$ >{self.home}/lab; {first}"), before, words, killed=True)
        with open(f"{self.home}/lab", encoding="ascii") as f:
            lab = f.read().strip()
        with open(glob.glob(f"{self.home}/work/pipe/gate-runs/*/journal.jsonl")[0], encoding="utf-8") as f:
            engine = next(json.loads(x) for x in f if '"ev": "begin"' in x)["pid"]
        end = time.monotonic() + 15
        while "files" in words and any(os.path.exists(f"/proc/{p}") for p in (lab, engine)):
            self.assertLess(time.monotonic(), end, "a lab of a build that is gone is still played")
            time.sleep(0.1)
        lines, log = self.go_on(again, words)
        self.assertEqual(self.BOTH + self.LABS, self.short(lines), log)
        return self.gate_count()

    PLAYS = "until [[ -s {0}/lab ]]; do sleep 0.1; done"

    def test_a_release_that_is_killed_while_the_labs_play_beside_the_build(self):
        kill = self.PLAYS.format(self.home) + "; exec >&-; kill -9 $$"
        self.assertEqual(2, len(self.killed_while_a_lab_plays("checks files gate", self.early(kill), self.early(self.ENDED + "\n" + self.LABS_ENDED), "sleep 50")))

    def test_a_release_that_is_killed_while_it_waits_for_the_labs(self):
        kill = f"({self.PLAYS.format(self.home)}; sleep 1; kill -9 $$) >&- 2>&- &"
        self.assertEqual(2, len(self.killed_while_a_lab_plays("checks files gate", self.early(self.ENDED, last=kill), self.early(self.ENDED + "\n" + self.LABS_ENDED), "sleep 50")))

    def test_a_release_that_is_killed_while_the_labs_play_on_the_finished_folder(self):
        """The engine plays on by itself, and the next command follows it: no lab is played twice."""
        before = f"""mkdir -p $out/samples; echo "a sample" >$out/samples/a.zip; ({self.PLAYS.format(self.home)}; kill -9 $$) >&- 2>&- &"""
        self.assertEqual(1, len(self.killed_while_a_lab_plays("checks gate", before, "", "sleep 4")))

    def test_a_build_that_is_no_release_does_not_pass_for_one_with_labs(self):
        os.makedirs(f"{self.home}/here")
        with open(f"{self.home}/here/checks.sh", "w", encoding="ascii") as f:
            f.write('run_checks() { results+=("PASS  by run_checks"); }\n')
        lines, _ = self.go(self.gate(), "launcher_only=1", "checks gate")
        self.assertEqual(["PASS  by run_checks", "FAIL  the labs of the release gate did not run: they are for a release, and this is a build of the launcher alone"], lines)

    def test_a_build_that_the_steps_do_not_fit_gets_its_files_early_and_no_check(self):
        self.go(self.two(), "", "checks")
        r = bash(f"""{self.HERE} repo={self.repo} full=$(git -C {self.repo} rev-parse HEAD) here={self.home}/here lib={RELEASE}/lib out={self.home}/out
                     work={self.home}/work log={self.home}/log; {self.AROUND} launcher_only=1
                     {self.early('echo "[$early_pid]"; ls $work/early/lists')}""", KILN_PIPE_STAGES="checks files")
        self.assertEqual((0, "[]\nexport.json\nsamples.json\n"), (r.returncode, r.stdout), r.stderr)


if __name__ == "__main__":
    unittest.main()
