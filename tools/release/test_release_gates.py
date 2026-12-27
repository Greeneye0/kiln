#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""release.sh's agent API index check and doc gate: one managed build for both, whose site the folder gets, beside the first
compiles, and what stops the run. The real lines of release.sh over a small git repository; dotnet, the index generator and the docs build are stand-ins.
Run: python3 -I tools/release/test_release_gates.py"""
import os, re, signal, subprocess, tempfile, time, unittest
from pathlib import Path
HERE = Path(__file__).resolve().parent
TEXT = (HERE / "release.sh").read_text(encoding="utf-8")
INDEX = "agent/skills/kiln-modding/references/api-index"
DOTNET = r"""echo "dotnet $*" >>"$T/calls"
if [[ -e $T/hold ]]; then for ((i = 0; i < 100; i++)); do [[ ! -e $T/go ]] || break; sleep 0.05; done; [[ -e $T/go ]] || exit 1; fi
if [[ -e $T/hang ]]; then python3 -I "$T/hang"; fi
while (($#)); do case $1 in *.slnx) sln=$2; sln=$1 ;; --artifacts-path) out=$2 ;; esac; shift; done
! grep -rq BROKEN "$(dirname "$sln")/src/managed" || { echo "x.cs(1,1): error CS1002"; exit 1; }
sed -n 's/.*Path="\(.*\)".*/\1/p' "$sln" | while read -r p; do
  n=$(basename "$p" .csproj); d=$out/bin/$n/release; mkdir -p "$d"
  cp "$(dirname "$sln")/$(dirname "$p")/docs.txt" "$d/$n.xml"; echo "$n" >"$d/$n.dll"; echo shared >"$d/Other.dll"
done
"""
INDEX_PY = r"""import os, pathlib, sys
a = sys.argv
open(os.environ["T"] + "/calls", "a").write("index " + " ".join(a[1:]) + "\n")
xml = pathlib.Path(a[a.index("--xml") + 1]) if "--xml" in a else None
if xml is None:
    b = pathlib.Path(a[a.index("--build-dir") + 1]); src = pathlib.Path(__file__).parents[2] / "managed"
    text = (src / "Kiln.Api/docs.txt").read_text()
else:
    text = (xml / "Kiln.Api/release/Kiln.Api.xml").read_text()
(pathlib.Path(__file__).parents[2] / "%s/INDEX.md").write_text(text)
""" % INDEX
BUILD_SH = r"""#!/usr/bin/env bash
set -eu
echo "docs $* release=${KILN_SDK_VERSION:-}" >>"$T/calls"
(cd "$KILN_DOCS_STAGE" && ls) >"$T/stage"
[[ $1 != --gate-only ]] || cp "$T/stage" "$T/stage-gate"
if [[ $KILN_DOCS_STRICT == 1 ]] && grep -l UNDOCUMENTED "$KILN_DOCS_STAGE"/*.xml; then
  printf 'undocumented: 1 public types and members have no XML summary:\n  Kiln.X\nKILN_DOCS_STRICT=1: failing on them\n' >&2; exit 1
fi
echo "undocumented: none beyond the baseline"
[[ $1 != --gate-only ]] || exit 0
[[ ! -e $T/nosite ]] || { echo "docfx: no" >&2; exit 1; }
mkdir -p "$1"; cat "$KILN_DOCS_STAGE"/*.xml >"$1/index.html"; tr '\0' '\n' <"$KILN_DOCS_TRACKED" | sort >"$1/files"
"""


def function(name):
    m = re.search(r"^%s\(\) \{(?:[^\n]*\}\n|.*?^\}\n)" % re.escape(name), TEXT, re.M | re.S)   # on one line, or to its closing line
    assert m, name
    return m.group(0)


class Gates(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="release-gates-")
        self.addCleanup(tmp.cleanup)
        self.d = Path(os.path.realpath(tmp.name))
        self.repo, self.work, self.out = self.d / "repo", self.d / "work", self.d / "out"
        for n in ("Kiln.Api", "Kiln.TestKit"):
            self.write(f"managed/{n}/{n}.csproj", "<Project/>")
            self.write(f"managed/{n}/PublicAPI.Shipped.txt", "")
            self.write(f"managed/{n}/docs.txt", f"docs of {n}\n")
        self.write(INDEX + "/INDEX.md", "docs of Kiln.Api\n")
        self.write("tools/docs-site/api_index.py", INDEX_PY)
        self.write("tools/docs-site/build.sh", BUILD_SH).chmod(0o755)
        self.write("docs/page.md", "page\n")
        self.git("init", "-q")
        self.commit()
        for n, text in (("bin/dotnet", DOTNET), ("here/api-gate.sh", "echo 9.9.9\n")):
            p = self.d / n
            p.parent.mkdir(exist_ok=True)
            p.write_text("#!/usr/bin/env bash\n" + text)
            p.chmod(0o755)

    def write(self, rel, text):
        p = self.repo / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text)
        return p

    def git(self, *a):
        return subprocess.run(["git", "-C", str(self.repo), "-c", "user.name=t", "-c", "user.email=t@t", *a], check=True,
                              capture_output=True, text=True).stdout.strip()

    def commit(self):
        self.git("add", "-A")
        self.git("commit", "-q", "-m", "x")

    def calls(self):
        p = self.d / "calls"
        got = p.read_text().splitlines() if p.exists() else []
        p.unlink(missing_ok=True)
        return got

    def run_sh(self, body="", preflight_only=0, resume=0, **env):
        """The gates' part of release.sh, then BODY, then the folder's site."""
        gates = TEXT[TEXT.index("# ---------------------------------------------------------------- the agent API index"):
                     TEXT.index("# ---------------------------------------------------------------- 1. export")]
        a = TEXT.index("if ((docs_once)) && resume_py check")
        folder = TEXT[a:TEXT.index("\nfi\n", a) + 4]
        last = re.search(r"^gates_seen wait.*\nearly_stage preflight\nif stage_run folder; then$", TEXT, re.M).group(0).splitlines()[0]
        script = "\n".join([
            "set -euo pipefail", f"repo={self.repo} here={self.d}/here lib={HERE}/lib work={self.work} out={self.out} src={self.work}/src",
            "stamps=$work/stamps log=$work/release.log t0=$(date +%s) cur_stage='' version=1.2.3 launcher_only=0 worktree=0 channel=dev",
            f"remote_pid='' gates_pid='' commit=HEAD full=$(git -C $repo rev-parse HEAD) KILN_GIT=abc preflight_only={preflight_only} resume={resume}",
            'mkdir -p "$stamps"; : >"$log"; preflight_key=$stamps/preflight.key; echo version=$version >"$preflight_key"',
            'source "$lib/run-locks.sh"', "low() { \"$@\"; }",
            *map(function, ("resume_py", "die", "quiet", "step", "note", "export_tree", "gates_seen", "tree_of", "end_tree", "cleanup_release")),
            "trap cleanup_release EXIT", gates, body, last,
            'rm -rf "$out"; mkdir -p "$out/sdk"; export KILN_OUT=$work/out KILN_DOCS_STAGE=$work/old-stage KILN_SDK_VERSION=$version',
            'mkdir -p "$src"; cp -a "$repo/tools" "$src/"; mkdir -p "$work/old-stage"; echo old >"$work/old-stage/Kiln.Old.xml"; printf x >"$work/src-files"',
            folder, "echo END"])
        return subprocess.run(["bash", "-c", script], env={"PATH": f"{self.d}/bin:{os.environ['PATH']}", "HOME": str(self.d), "T": str(self.d), **env},
                              capture_output=True, text=True, timeout=60)

    def ok(self, **kw):
        r = self.run_sh(**kw)
        self.assertEqual(0, r.returncode, r.stdout + r.stderr)
        return r.stdout

    def kinds(self): return [c.split()[0] for c in self.calls()]


class DocsOnce(Gates):
    def test_one_build_for_the_index_the_gate_and_the_site(self):
        self.ok()
        calls = self.calls()
        self.assertEqual(["dotnet", "index", "docs"], [c.split()[0] for c in calls])
        self.assertIn(f"--xml {self.work}/api-index/artifacts/bin --release-api 9.9.9", calls[1])
        self.assertEqual(f"docs {self.work}/preflight/site release=1.2.3", calls[2])
        self.assertEqual("docs of Kiln.Api\ndocs of Kiln.TestKit\n", (self.out / "sdk/api/index.html").read_text())
        self.assertEqual(sorted(self.git("ls-files").splitlines()), (self.out / "sdk/api/files").read_text().splitlines())
        self.assertEqual("Kiln.Api.dll Kiln.Api.xml Kiln.TestKit.dll Kiln.TestKit.xml Other.dll", " ".join((self.d / "stage").read_text().split()))

    def test_the_switch_is_the_way_before(self):
        self.ok(KILN_DOCS_ONCE="0")
        calls = self.calls()
        self.assertEqual(["index", "dotnet", "docs", "docs"], [c.split()[0] for c in calls])
        self.assertIn(f"--build-dir {self.work}/api-index", calls[0])
        self.assertIn("docs --gate-only", calls[2])
        self.assertNotIn("Other.dll", (self.d / "stage-gate").read_text())      # nor another folder for the gate
        self.assertEqual("old\n", (self.out / "sdk/api/index.html").read_text())

    def test_the_preflight_alone_builds_no_site(self):
        r = self.run_sh(preflight_only=1)
        self.assertEqual(0, r.returncode, r.stderr)
        self.assertNotIn("END", r.stdout)
        self.assertIn("docs --gate-only", self.calls()[-1])

    def test_a_name_without_docs_stops_the_run(self):
        self.write("managed/Kiln.TestKit/docs.txt", "UNDOCUMENTED\n")
        self.commit()
        for env in ({}, {"KILN_DOCS_ONCE": "0"}):
            r = self.run_sh(**env)
            self.assertEqual(1, r.returncode)
            self.assertIn("  Kiln.X\n", r.stderr)
            self.assertIn("release: the doc gate failed (above)", r.stderr)
            self.assertNotIn("END", r.stdout)

    def test_a_site_that_fails_after_the_gate_is_not_called_a_missing_doc(self):
        (self.d / "nosite").touch()
        r = self.run_sh()
        self.assertEqual(1, r.returncode)
        self.assertIn("docfx: no", r.stderr)
        self.assertIn("the doc gate or the modding site could not be built", r.stderr)

    def test_a_stale_index_stops_the_run(self):
        self.write("managed/Kiln.Api/docs.txt", "changed docs\n")
        self.commit()
        r = self.run_sh()
        self.assertEqual(1, r.returncode)
        self.assertIn("the agent API index was out of date and is regenerated", r.stderr)
        self.assertEqual("changed docs\n", (self.repo / INDEX / "INDEX.md").read_text())

    def test_a_resumed_run_takes_the_same_site_only_whole_and_of_its_commit(self):
        self.ok()
        self.calls()
        self.ok(resume=1)
        self.assertEqual([], self.calls())
        (self.work / "preflight/site/index.html").write_text("half")
        out = self.ok(resume=1)
        self.assertEqual(["docs"], self.kinds())                  # built in the folder's step
        self.assertEqual("old\n", (self.out / "sdk/api/index.html").read_text(), out)
        self.write("docs/page.md", "other\n")
        self.commit()
        self.ok(resume=1)
        self.assertEqual(["dotnet", "index", "docs"], self.kinds())
        self.assertIn("docs of Kiln.Api", (self.out / "sdk/api/index.html").read_text())

    def test_an_overlay_with_another_docs_build_is_used(self):
        (self.d / "overlay/tools/docs-site").mkdir(parents=True)
        self.ok(KILN_RELEASE_OVERLAY=str(self.d / "overlay"))
        self.assertEqual(["index", "dotnet", "docs", "docs"], self.kinds())


ENDED = "while jobs -rp | grep -qx $gates_pid; do sleep 0.05; done"


class Background(Gates):
    def undocumented(self):
        self.write("managed/Kiln.TestKit/docs.txt", "UNDOCUMENTED\n")
        self.commit()

    def test_the_first_compile_does_not_wait_for_the_gates(self):
        (self.d / "hold").touch()                                # the gates' build ends only once the first compile runs
        out = self.ok(body='step "first compile"; touch "$T/go"')
        self.assertLess(out.index("== first compile"), out.index("the API index and the doc gate: passed"))
        self.assertIn("END", out)
        log = (self.work / "release.log").read_text()
        self.assertIn("API index: current", log)
        self.assertIn("undocumented: none", log)

    def test_the_switch_runs_them_first(self):
        self.ok(body='cp "$T/calls" "$T/at-first-compile"', KILN_GATES_BACKGROUND="0")
        self.assertEqual(self.calls(), (self.d / "at-first-compile").read_text().splitlines())
        self.assertFalse((self.work / "gates.log").exists())

    def test_a_red_gate_stops_the_run_at_its_next_step(self):
        self.undocumented()
        r = self.run_sh(body=f'{ENDED}; : >"$stamps/cli.started"; cur_stage=cli; step "second compile"; echo COMPILED')
        self.assertEqual(1, r.returncode)
        self.assertNotIn("second compile", r.stdout)
        self.assertNotIn("COMPILED", r.stdout)
        self.assertIn("Kiln.X", r.stderr)
        self.assertIn("release: the API index or the doc gate stopped the release", r.stderr)
        self.assertIn("release: the doc gate failed", (self.work / "release.log").read_text())
        self.assertTrue((self.work / "stamps/cli.failed").exists())

    def test_a_red_gate_after_the_last_step_leaves_no_folder(self):
        self.undocumented()
        r = self.run_sh()
        self.assertEqual(1, r.returncode)
        self.assertFalse(self.out.exists())

    def test_a_job_of_the_run_leaves_them_to_the_run(self):
        out = self.ok(body=f'{ENDED}; job() {{ step "in a job"; echo JOB-DONE; }}; job & wait $!; step next')
        self.assertLess(out.index("JOB-DONE"), out.index("the API index and the doc gate: passed"))

    # starts a program from a thread that is not its first, as dotnet does; the program does not listen when it is asked to end
    HANG = """import os, subprocess, threading
threading.Thread(target=lambda: subprocess.run(["bash", "-c", 'trap "" TERM; echo $$ >"$T/pid.new"; mv "$T/pid.new" "$T/pid"; while :; do sleep 1; done'])).start()
"""

    def ended(self, name):
        """The process whose number is in the file NAME has ended when release.sh has."""
        pid = int((self.d / name).read_text())
        try:
            if Path(f"/proc/{pid}/stat").read_text().rsplit(")", 1)[1].split()[0] == "Z":
                return
        except OSError:
            return
        os.kill(pid, signal.SIGKILL)
        self.fail(f"{name}: still runs after the release stopped")

    def test_a_run_that_stops_ends_them_and_all_they_started(self):
        (self.d / "hang").write_text(self.HANG)
        r = self.run_sh(body='while [[ ! -e $T/pid ]]; do sleep 0.05; done; die "another stage failed"')
        self.assertEqual(1, r.returncode)
        self.ended("pid")

    def test_a_red_gate_ends_what_works_beside_the_run(self):
        self.undocumented()
        job = "job() { bash -c 'echo $$ >\"$T/%s.new\"; mv \"$T/%s.new\" \"$T/%s\"; sleep 60; true'; echo GOES-ON; }; job & %s_pid=$!\n"
        r = self.run_sh(body="".join(job % ((n,) * 4) for n in ("remote", "native", "win", "sdk"))
                        + 'for n in remote native win sdk; do while [[ ! -e $T/$n ]]; do sleep 0.05; done; done\n' + ENDED + '\nstep "next"')
        self.assertEqual(1, r.returncode)
        self.assertNotIn("GOES-ON", r.stdout)
        for n in ("remote", "native", "win", "sdk"):
            self.ended(n)

    def test_an_earlier_runs_build_is_not_read(self):
        old = self.work / "api-index/artifacts/bin/Kiln.Api/release/Kiln.Gone.dll"
        old.parent.mkdir(parents=True)
        old.write_text("gone")
        self.ok()
        self.assertNotIn("Kiln.Gone.dll", (self.d / "stage").read_text())


class Results(unittest.TestCase):
    """Stage 10 as it stands in release.sh: checks that say nothing are no good ones, whether they ran now or in the run before."""
    STAGE = re.search(r"^# -+ 10\. checks\n(.*?)^# The API record:", TEXT, re.S | re.M)[1]

    def stage(self, reused, *lines):
        with tempfile.TemporaryDirectory(prefix="release-results-") as d:
            Path(d, "say").write_text("".join(x + "\n" for x in lines))
            Path(d, "checks.sh").write_text('run_checks() { mapfile -t results <"$here/say"; }\n')
            r = subprocess.run(["bash", "-c", f"""set -euo pipefail
here={d} lib={d} work={d} log={d}/log checks=1 cur_stage=
stage_run() {{ return {int(reused)}; }}; step() {{ :; }}; stage_done() {{ :; }}
resume_py() {{ [[ $1 != get ]] || cat "$here/say"; }}
{self.STAGE}
if any_failed; then echo red; else echo good; fi"""], env={"PATH": os.environ["PATH"]}, text=True, capture_output=True, timeout=60)
        self.assertEqual(0, r.returncode, r.stderr)
        return r.stdout.splitlines()

    def test_no_result_is_red(self):
        for reused in (False, True):
            with self.subTest(reused=reused):
                said = self.stage(reused)
                self.assertEqual((2, "red"), (len(said), said[-1]), said)
                self.assertTrue(said[0].startswith("FAIL  "), said)
                self.assertEqual(["PASS  a", "good"], self.stage(reused, "PASS  a"))
                self.assertEqual(["PASS  a", "FAIL  b", "PASS  c", "red"], self.stage(reused, "PASS  a", "FAIL  b", "PASS  c"))


if __name__ == "__main__":
    unittest.main()
