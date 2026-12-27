# SPDX-License-Identifier: MIT
"""A folder is released only if whole green runs of release-checks and release-gate saw exactly its content; and `pipe prove` finds one changed source line
and one changed byte in the store. Every fault is planted here once."""
import glob
import json
import os
import shutil
import tempfile
import types
import unittest

from tests.world import OLD, V, World, put, read, run

import formats
import known
import release

NONE = "no whole green run of release-checks is known for exactly these files"
NO_LAB = "no whole green run of release-gate is known for exactly these files"


class Refused(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        tmp = tempfile.TemporaryDirectory(prefix="pipe-test-", ignore_cleanup_errors=True)
        cls.addClassCleanup(tmp.cleanup)
        cls.w = World(f"{tmp.name}/w")
        cls.addClassCleanup(cls.w.close)

    def setUp(self):
        for d in ("runs", "runs-of-the-door"):
            shutil.rmtree(f"{self.w.base}/{d}", ignore_errors=True)
        self.zip = f"{self.w.release}/runtime/kiln-runtime-{V}.zip"
        self.sums = read(f"{self.w.release}/SHA256SUMS")

    def asked(self, needle, code=1):
        r = self.w.pipe("plan", f"release:{V}", *self.w.inputs())
        self.assertIn(needle, r.out)
        self.assertEqual(code, r.code, r.out)
        return r.out

    def commit_after(self, path, text):
        self.addCleanup(self.w.git, "reset", "-q", "--hard", self.w.git("rev-parse", "HEAD"))
        put(f"{self.w.kiln}/{path}", text, 0o755 if path.endswith(".sh") else 0o644)
        self.w.commit("one more")

    def test_one_changed_byte(self):
        self.w.check_whole()
        self.asked("checked as a whole", 0)
        with open(self.zip, "rb") as f:
            was = f.read()
        self.addCleanup(put, self.zip, was)
        put(self.zip, was[:-1] + bytes([was[-1] ^ 1]))
        self.assertIn(f"saw another runtime/kiln-runtime-{V}.zip", self.asked(NONE))
        r = self.w.pipe("run", f"release:{V}", *self.w.inputs())
        self.assertEqual(1, r.code, r.out)
        self.assertIn(NONE, r.out)
        self.assertFalse(os.path.exists(f"{self.w.state}/{V}/ledger.jsonl"), "nothing was written about it")

    def test_labs_that_nobody_ran(self):
        self.w.check_whole(targets=("release-checks",))
        said = self.asked(NO_LAB + ", so this folder is not released: no run of it is known at all\ncheck it: pipe run release-gate --input release=DIR")
        self.assertNotIn(NONE, said)
        self.commit_after("pipeline/run/gate-lab.sh", "#!/bin/sh\nexit 1\n")
        self.w.check_whole(want=1, targets=("release-gate",))
        said = self.asked(NO_LAB)
        self.assertIn("its answer is FAIL", said)
        shutil.rmtree(f"{self.w.base}/runs")
        self.assertIn(NONE, self.asked(NO_LAB))   # both are said at once

    def test_one_run_with_both(self):
        """As the target release does it. Without a [build] table the machine's store has to know what the steps saw."""
        toml = f"{self.w.kiln}/pipeline/checks/release.toml"
        self.commit_after("pipeline/checks/release.toml", read(toml) + '[target.both]\nwhy = "both"\nsteps = ["release-checks", "release-gate"]\n')
        self.w.check_whole(targets=("both",))
        self.assertRegex(self.asked("checked as a whole", 0), r"(?m)^checked as a whole: both-[0-9a-f]{8}-1$")

    def test_a_folder_made_outside_the_lane_of_releases(self):
        """What it took from the store there may have been left by a branch that nobody read."""
        for path, more in (("pipeline/steps.toml", '[step.made]\nrun = "pipeline/run/check-cli.sh"\nwhy = "a part"\nkind = "pack"\n'),
                           ("pipeline/checks/release.toml", '[target.both]\nwhy = "both"\nsteps = ["made", "release-checks", "release-gate"]\n')):
            self.commit_after(path, read(f"{self.w.kiln}/{path}") + more)
        names = set()
        for lane, why in (("", "it made the folder with what any run on that machine may have left in its store, not in the lane of releases"),
                          ("release", "made was built outside the build image")):   # that is the next question
            r = self.w.pipe("run", "both", "--input", f"release={self.w.release}", PIPE_TRUST=lane, PIPE_SEAL="none")
            self.assertEqual(0, r.code, r.out)
            names.add(r.out.split("  run ", 1)[1].split()[0])
            self.assertIn(why, self.asked(NONE))
        self.assertEqual(2, len(names), "the answer of one lane is none in the other")

    def test_an_accept_that_was_taken_back(self):
        data = f"docs/kiln/release-notes/{V}.toml"
        was = read(f"{self.w.kiln}/{data}")
        self.commit_after("pipeline/run/check-cli.sh", """#!/bin/sh
echo '{"findings": [{"file": "kiln", "message": "too new"}]}' >"$PIPE_REPORT"
exit 1
""")
        lines = "".join(f'\n[[accept]]\ncheck = "{c}"\nfile = "kiln"\nfinding = "too new"\nreason = "known"\n'
                        for c in ("check-cli", f"check-each/kiln-runtime-{V}", f"check-each/kiln-server-{V}"))
        self.commit_after(data, was + lines)
        self.w.check_whole()
        self.asked("checked as a whole", 0)
        self.commit_after(data, was)
        self.assertIn("check-cli was accepted there by an [[accept]] that this checkout's data file has no more", self.asked(NONE))

    def test_a_file_more_and_a_mode(self):
        self.w.check_whole()
        more = f"{self.w.release}/sdk/more.txt"
        put(more, "x")
        self.addCleanup(lambda: os.path.exists(more) and os.unlink(more))
        self.assertIn("saw no sdk/more.txt", self.asked(NONE))
        os.unlink(more)
        self.addCleanup(os.chmod, self.zip, 0o644)
        os.chmod(self.zip, 0o755)
        self.assertIn(f"saw another runtime/kiln-runtime-{V}.zip", self.asked(NONE))

    def test_a_check_that_never_ran(self):
        for one in ("check-sums", "check-cli"):   # each by itself, and the target without the last of them
            self.assertEqual(0, self.w.pipe("run", one, "--input", f"release={self.w.release}").code)
        r = self.w.pipe("run", "release-checks", "--only", "check-cli", "--input", f"release={self.w.release}")
        self.assertEqual(0, r.code, r.out)
        self.assertIn("it left out check-", self.asked(NONE))

    def test_a_check_that_came_later(self):
        self.w.check_whole()
        toml = f"{self.w.kiln}/pipeline/checks/release.toml"
        self.commit_after("pipeline/checks/release.toml", read(toml).replace('"check-each"]', '"check-each", "check-new"]') +
                          '[check.check-new]\nrun = "pipeline/run/check-cli.sh"\nsrc = ["release:**"]\nwhy = "new"\n')
        self.assertIn("it left out check-new", self.asked(NONE))
        self.w.check_whole()
        self.asked("checked as a whole", 0)

    def test_a_red_run_and_a_dirty_one(self):
        path = f"{self.w.kiln}/pipeline/run/check-cli.sh"
        was = read(path)
        self.addCleanup(put, path, was, 0o755)
        put(path, "#!/bin/sh\necho more\n", 0o755)
        self.w.check_whole()   # with a change that nobody committed
        put(path, was, 0o755)
        self.assertIn("changes that are in no commit", self.asked(NONE))
        self.commit_after("pipeline/run/check-cli.sh", "#!/bin/sh\nexit 1\n")
        self.w.check_whole(want=1)
        self.assertIn("its answer is FAIL", self.asked(NONE))

    def door_said(self, place="runs-of-the-door", trust="release", code=0):
        for path in glob.glob(f"{self.w.base}/{place}/*/plan.json"):
            put(path, json.dumps({**json.loads(read(path)), "door": {"trust": trust, "exit": code}}))

    def test_what_the_door_brought(self):
        """A run of another machine: this store knows nothing of it, and the folder with its results is enough."""
        self.w.check_whole()
        os.rename(f"{self.w.base}/runs", f"{self.w.base}/runs-of-the-door")
        for p in os.listdir(f"{self.w.base}/runs-of-the-door"):   # what a door keeps of a run
            for n in ("accept.jsonl", "alive", "made"):
                shutil.rmtree(f"{self.w.base}/runs-of-the-door/{p}/{n}", ignore_errors=True)
        shutil.rmtree(f"{self.w.base}/store")
        self.assertIn("its door says nothing about it", self.asked(NONE))   # an older door, or somebody who copied a folder there
        self.door_said()
        self.assertIn("nobody knows the environment of check-each/", self.asked(NONE))   # no [build] in the data file, so no commit says it
        self.addCleanup(self.w.git, "reset", "-q", "--hard", self.w.git("rev-parse", "HEAD"))
        with open(f"{self.w.kiln}/docs/kiln/release-notes/{V}.toml", "a", encoding="utf-8") as f:
            f.write('\n[build]\nnexus = "off"\n')
        self.w.commit("how it is built")
        self.w.check_whole()
        shutil.rmtree(f"{self.w.base}/runs-of-the-door")
        os.rename(f"{self.w.base}/runs", f"{self.w.base}/runs-of-the-door")
        self.door_said()
        shutil.rmtree(f"{self.w.base}/store")
        self.asked("checked as a whole", 0)

    def test_what_the_door_says_stands_above_the_run(self):
        """Any run may write into the part of the shared store that is not a release's, and a journal says what a machine wants it to say."""
        self.w.check_whole()
        for trust, code, why in (("", 0, "it was no run for a release"), ("release", 3, "its door ended it with 3"), ("release", None, "its door has not ended it"), ("release", 0, None)):
            self.door_said("runs", trust, code)
            self.assertIn(why or "checked as a whole", self.asked(NONE if why else "checked as a whole", 1 if why else 0))

    def test_a_release_without_its_full_check(self):
        self.addCleanup(self.w.git, "reset", "-q", "--hard", self.w.git("rev-parse", "HEAD"))
        self.addCleanup(shutil.rmtree, f"{self.w.state}/{V}", ignore_errors=True)   # the last run gets as far as its ledger
        self.w.data(unchecked=None)
        self.w.commit("nothing is said about it")
        self.w.check_whole()
        r = self.w.pipe("run", f"release:{V}", *self.w.inputs())
        self.assertEqual(1, r.code, r.out)
        self.assertIn(f"  pipe check --full: no run of it is known at all\n    start it: check-elsewhere --full --for {V}\n", r.out)
        self.assertIn('unchecked = "', r.out)
        self.assertEqual({"release-gate", "release-checks"}, {p.split("/")[-2].rsplit("-", 2)[0] for p in glob.glob(f"{self.w.base}/runs/*/plan.json")}, "refused before anything was signed")

        def brought(name, target, exit_, **more):
            run_ = f"{self.w.base}/runs-of-the-door/{name}"
            put(f"{run_}/plan.json", json.dumps({"schema": 1, "run": name, "target": target, "commit": self.w.build, "tree": "", "dirty": False, "only": [], "began": "2026-12-25T00:00:00Z",
                                                 "forecast_s": 1, "steps": [], "door": {"trust": "release", "exit": exit_}, **more}))
            put(f"{run_}/journal.jsonl", '{"schema":1,"t":"2026-12-25T00:00:00Z","ev":"done","verdict":"PASS","exit":0,"wall_s":1}\n')
        brought("check-full-1", "check:full", 3)
        self.assertIn("pipe check --full: check-full-1: its door ended it with 3", self.w.pipe("run", f"release:{V}", *self.w.inputs()).out)

        def red(name, *steps):
            """A full check of another machine in which these were red, with only "exit 1" to say about it."""
            run_, t = f"{self.w.base}/runs-of-the-door/{name}", "2026-12-25T00:00:00Z"
            brought(name, "check:full", 1, steps=[{"step": s, "kind": "check"} for s in ("fine", *steps)])
            put(f"{run_}/journal.jsonl", "".join(json.dumps({"schema": 1, "t": t, **e}) + "\n" for e in (
                *({"ev": "end", "step": s, "key": 64 * "a", "verdict": "FAIL" if s in steps else "PASS", "wall_s": 1, "message": ""} for s in ("fine", *steps)),
                {"ev": "done", "verdict": "FAIL", "exit": 1, "wall_s": 1, "message": ""})))
            for s in steps:
                put(f"{run_}/steps/{s.replace('/', '~')}/result.json", json.dumps(formats.new_result(step=s, key=64 * "a", verdict="FAIL", exit=1, findings=[
                    {"message": "stale (/home/runner/runs/one/docs/index):"}, *([{"file": "docs/a.md", "message": "docs/a.md:3: no\n such thing"}] if s == "tests/two" else [])])))
        # one line in the data file for a red step of exactly that run, and the check is not repeated. All that is red needs its line
        red("check-full-1", "tests/one", "tests/two")
        for step, words, then in (("tests/one", "stale (index):", "check-full-1: tests/two was FAIL, and nothing says who accepted that"), ("tests/two", "docs/a.md:3: no such thing", "")):
            r = self.w.pipe("accept", step, "--run", "check-full-1", "--release", V, "--reason", "a busy machine")
            self.assertEqual(0, r.code, r.out)
            self.assertIn("1 [[accept]] written", r.out)
            self.assertIn(f'check = "{step}"\nkey = "{64 * "a"}"\nfinding = "{words}"\nreason = "a busy machine"\n', read(f"{self.w.kiln}/{release.data_path(V)}"))
            self.w.commit(f"{step} is accepted")
            r = self.w.pipe("run", f"release:{V}", *self.w.inputs())
            self.assertIn(then or "not green there, and accepted: tests/two was FAIL: a busy machine", r.out)
            self.assertEqual(1 if then else 0, r.code, r.out)
        self.assertIn("accepted  tests/one: stale (index):: a busy machine", self.w.pipe("status", V).out)
        self.assertIn("0 [[accept]] written", self.w.pipe("accept", "tests/one", "--release", V, "--reason", "again").out)
        shutil.rmtree(f"{self.w.base}/runs-of-the-door/check-full-1")
        brought("check-full-2", "check:full", 0)
        r = self.w.pipe("run", f"release:{V}", *self.w.inputs())
        self.assertNotIn("nobody knows of these", r.out)
        self.assertIn("before the freeze: pipe check --full, green in check-full-2 @", r.out)
        self.assertEqual(0, r.code, r.out)

    def test_another_value_than_the_release_has(self):
        self.addCleanup(self.w.git, "reset", "-q", "--hard", self.w.git("rev-parse", "HEAD"))
        with open(f"{self.w.kiln}/docs/kiln/release-notes/{V}.toml", "a", encoding="utf-8") as f:
            f.write('\n[build]\nnexus = "off"\n')
        self.w.commit("how it is built")
        r = self.w.pipe("run", "release-checks", "--input", f"release={self.w.release}", KILN_NEXUS_ENABLED="1")
        self.assertEqual(0, r.code, r.out)
        self.assertIn("ran with another KILN_NEXUS_ENABLED than docs/kiln/release-notes/", self.asked(NONE))

    def signed_for_a_test(self):
        """check-each looks at signatures, and the data file names keys that were made for a test. -> the data file without them"""
        toml, data = "pipeline/checks/release.toml", f"docs/kiln/release-notes/{V}.toml"
        self.commit_after(toml, read(f"{self.w.kiln}/{toml}").replace('env = ["KILN_NEXUS_ENABLED"]', 'env = ["KILN_NEXUS_ENABLED", "KILN_TEST_SIGNER"]'))
        was = read(f"{self.w.kiln}/{data}")
        self.commit_after(data, was + '\n[test_keys]\nauthenticode = "-----BEGIN CERTIFICATE-----"\nupdater = "x"\n')
        return data, was

    def test_a_folder_held_against_keys_made_for_a_test(self):
        """The data file loses its [test_keys] after the build: the same folder, and a run that was green with them."""
        data, was = self.signed_for_a_test()
        self.w.check_whole()
        self.commit_after(data, was)
        self.assertIn(f"check-each/kiln-runtime-{V}: it was held against keys made for a test, and such a build never goes out", self.asked(NONE))

    def test_a_shell_names_no_keys(self):
        data, was = self.signed_for_a_test()
        self.commit_after(data, was)
        for t in ("release-gate", "release-checks"):
            r = self.w.pipe("run", t, "--input", f"release={self.w.release}", KILN_TEST_SIGNER="of a shell")
            self.assertEqual(0, r.code, r.out)
        self.asked("checked as a whole", 0)
        r = self.w.pipe("why", "check-each", KILN_TEST_SIGNER="")
        self.assertNotIn("of a shell", r.out)


class Proved(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        tmp = tempfile.TemporaryDirectory(prefix="pipe-test-", ignore_cleanup_errors=True)
        cls.addClassCleanup(tmp.cleanup)
        cls.w = w = World(f"{tmp.name}/w")
        cls.addClassCleanup(w.close)
        w.prepare()
        cls.path = f"{w.state}/{V}/{w.receipt[:12]}/in/receipt.json"
        cls.receipt = json.loads(read(cls.path))

    def proof(self, receipt=None, *more):
        path = self.path
        if receipt:
            path = f"{self.w.base}/other.json"
            put(path, json.dumps(receipt))
        return self.w.pipe("prove", path, *more)

    def other(self, **more):
        """The receipt with something else about the run of release-checks."""
        checks, *labs = self.receipt["checked"]
        return {**self.receipt, "checked": [{**checks, **more}, *labs]}

    def test_the_receipt_names_the_run_and_no_place(self):
        checks, labs = self.receipt["checked"]
        self.assertRegex(checks["run"], "^release-checks-[0-9a-f]{8}-1$")
        self.assertRegex(labs["run"], "^release-gate-[0-9a-f]{8}-1$")
        self.assertEqual({"check-sums", "check-cli", f"check-each/kiln-runtime-{V}", f"check-each/kiln-server-{V}"}, {s["step"] for s in checks["steps"]})
        self.assertEqual({"gate-ready", "gate-lab"}, {s["step"] for s in labs["steps"]})
        self.assertEqual({"check-sums", "pc-signed", "pc-scan"}, {s["step"] for s in self.receipt["pc-checks"]})
        self.assertNotIn(self.w.base, read(self.path))
        self.assertIsNone(next(s for s in self.receipt["pc-checks"] if s["step"] == "pc-scan")["env"])
        r = self.proof(None, "--input", f"release={self.w.release}")
        self.assertEqual(0, r.code, r.out)
        self.assertIn("1 keys hold a value of the machine and are taken as said", r.out)

    def test_the_checks_before_the_freeze(self):
        """The receipt names the full check, and the one of what was touched since the release before. A release without them says why, and the receipt is made too."""
        self.assertEqual([], self.receipt["before_freeze"])
        l = types.SimpleNamespace(tree=types.SimpleNamespace(repo=self.w.kiln, env=None, commit=self.w.git("rev-parse", "HEAD")))
        built, places = self.receipt["commit"], [f"{self.w.base}/before", f"{self.w.base}/before-elsewhere"]
        first = self.w.git("rev-list", "--max-parents=0", "HEAD").splitlines()[0]
        self.addCleanup(self.w.git, "reset", "-q", "--hard", l.tree.commit)
        self.w.data(accept='\n[[accept]]\ncheck = "y"\nfile = "f"\nfinding = "z"\nreason = "r"\n')
        self.w.commit("y is accepted")
        accepts = self.w.git("rev-parse", "HEAD")
        self.w.data()
        self.w.commit("and no more")
        l.tree.commit = self.w.git("rev-parse", "HEAD")
        full, touched = "pipe check --full", f"pipe check --base v{OLD}"
        self.w.git("tag", "-f", f"v{OLD}", built)
        self.w.git("tag", "-f", f"v{V}", built)       # not the one before, and a test build is none
        self.w.git("tag", "-f", "v99.0.0", built)

        def made(name, target, commit=built, answer="PASS", dirty=False, place=0, **more):
            run = f"{places[place]}/{name}"
            put(f"{run}/plan.json", json.dumps({"target": target, "commit": commit, "dirty": dirty, "steps": [{"step": "x"}], "answer": answer, **more}))
        real, state = known.runs_.Runs, known.report.state
        self.addCleanup(setattr, known.runs_, "Runs", real)
        self.addCleanup(setattr, known.report, "state", state)
        known.runs_.Runs = lambda place: types.SimpleNamespace(all=lambda: [types.SimpleNamespace(name=n, plan=lambda n=n: json.loads(read(f"{place}/{n}/plan.json")),
                                                                                                          events=lambda n=n: json.loads(read(f"{place}/{n}/plan.json")).get("said", []))
                                                                            for n in sorted(os.listdir(place))])
        known.report.state = lambda run: {"answer": run.plan()["answer"], "steps": run.plan().get("ended", [])}

        def red(step, by, reason="a busy machine", verdict="FAIL"):
            return {"ended": [{"step": "x", "state": "ended", "verdict": "PASS", "key": "k"}, {"step": step, "state": "ended", "verdict": verdict, "key": "k"}],
                    "said": [{"ev": "accept", "step": step, "key": "k", "reason": reason, "by": by}] if by else []}
        for place in places:
            os.makedirs(place)
        self.assertEqual(([], {full: [], touched: []}), known.before_freeze(l, built, V, places))
        made("a-red", "check:full", answer="FAIL")
        made("b-dirty", "check:full", dirty=True)
        made("c-elsewhere", "check:full", commit=first if first != built else "0" * 40)
        made("d-no-base", "check:changed")
        made("e-young", "check:changed", base=["0" * 40])
        made("ea-any-lane", "check:full", door={"trust": "", "exit": 0})
        made("eb-refused", "check:changed", base=[built], door={"trust": "release", "exit": 3})
        made("ec-nothing-said", "check:full", place=1)
        made("ed-here", "check:full")
        made("ee-cached", "check:full", trust="release", ended=[{"step": "x", "kind": "check", "state": "ended", "verdict": "PASS", "key": "k", "from": {"commit": first}}])
        made("ee-red", "check:full", trust="release", **red("y", ""))
        made("ef-gone", "check:changed", base=[built], commit=accepts, trust="release", **red("y", known.release.BY_DATA))
        found, open_ = known.before_freeze(l, built, V, places)
        self.assertEqual([], found)
        for command, whys in ((full, ("a-red: its answer is FAIL", "b-dirty: it looked at a checkout with changes", "c-elsewhere: its commit ", "ea-any-lane: it was no run for a release",
                                      "ed-here: it was no run for a release",
                                      "ee-cached: x was taken", "ee-red: y was FAIL, and nothing says who", "ec-nothing-said: its door says nothing about it")),
                              (touched, ("d-no-base: it compared with something younger", "e-young: it compared with something younger", "eb-refused: its door ended it with 3",
                                         "ef-gone: y was accepted there by an [[accept]] that this checkout's data file has no more"))):
            self.assertEqual(len(whys), len(open_[command]))
            for why, said in zip(whys, open_[command]):
                self.assertTrue(said.startswith(why), said)
        made("f-full", "check:full", place=1, door={"trust": "release", "exit": 0})
        made("g-touched", "check:changed", base=[built], trust="release", **red("y", "somebody", "in quarantine until 2027-01-08: a busy machine"))
        found, open_ = known.before_freeze(l, built, V, places)
        self.assertEqual({}, open_)
        self.assertEqual({full: [], touched: [{"step": "y", "verdict": "FAIL", "reason": "in quarantine until 2027-01-08: a busy machine"}]}, {r["asked"]: r["excused"] for r in found})
        self.assertEqual([("f-full", full, []), ("g-touched", touched, [built])], sorted((r["run"], r["asked"], r["base"]) for r in found))
        l.tree.commit = accepts      # the data file has the line: the run that stands on it counts
        os.remove(f"{places[0]}/g-touched/plan.json")
        os.rmdir(f"{places[0]}/g-touched")
        self.assertEqual({full: "f-full", touched: "ef-gone"}, {r["asked"]: r["run"] for r in known.before_freeze(l, built, V, places)[0]})
        # a line with the step's key: a red full run counts when the file has one for everything that is red in it, and nothing in it is left open
        self.w.data(accept=f'\n[[accept]]\ncheck = "y"\nkey = "{64 * "a"}"\nfinding = "exit 1"\nreason = "known"\n')
        self.w.commit("y is accepted by its key")
        l.tree.commit = self.w.git("rev-parse", "HEAD")
        shutil.rmtree(f"{places[1]}/f-full")
        for n in ("a-red", "ee-red"):
            shutil.rmtree(f"{places[0]}/{n}")

        def ended(step, verdict="FAIL", key="a", state="ended"):
            return {"step": step, "state": state, "verdict": verdict, "key": 64 * key}
        door = {"trust": "release", "exit": 1}
        for steps, more, why in (([ended("y", key="b")], {}, "its answer is FAIL"), ([ended("y"), ended("z")], {}, "z was FAIL, and nothing says who accepted that"),
                                 ([ended("y"), ended("z", "UNSURE")], {}, "z was UNSURE, and nothing says who accepted that"),
                                 ([ended("y"), ended("z", state="skipped"), ended("w", state="waiting")], {}, "z and 1 more never ran in it"),
                                 ([ended("y")], {"door": {**door, "exit": 5}}, "its door ended it with 5"), ([ended("y")], {"answer": "STOPPED"}, "its answer is STOPPED"),
                                 ([ended("y")], {"door": {**door, "trust": ""}}, "it was no run for a release"), ([ended("y")], {}, "")):
            with self.subTest(why):
                made("fa-red", "check:full", place=1, ended=[ended("x", "PASS"), *steps], **{"answer": "FAIL", "door": door, **more})
                found, open_ = known.before_freeze(l, built, V, places)
                rows = [r["excused"] for r in found if r["run"] == "fa-red"]
                self.assertEqual([] if why else [[{"step": "y", "verdict": "FAIL", "reason": "known"}]], rows)
                self.assertTrue(not why or [x for x in open_[full] if x.startswith(f"fa-red: {why}")], open_)
        made("f-full", "check:full", place=1, door={"trust": "release", "exit": 0})
        shutil.rmtree(f"{places[1]}/fa-red")
        # nobody ran the second one: the full run counts for it, if it has every check that was touched
        put(f"{self.w.kiln}/pipeline/checks/long.toml", '''schema = 1
[check.long]
run = "pipeline/run/check-sums.sh"
why = "too long for every full check"
src = ["docs/**"]
tier = "touched"
class = "pure"
owner = "o"
protects = "p"
''')
        self.w.commit("a long check")
        l.tree.commit = self.w.git("rev-parse", "HEAD")
        for n in ("ef-gone", "f-full"):
            shutil.rmtree(next(f"{p}/{n}" for p in places if os.path.exists(f"{p}/{n}")))
        now = known.touched(self.w.kiln, l.tree.commit, f"v{OLD}")
        self.assertIn("long", now)
        made("h-full", "check:full", commit=l.tree.commit, trust="release", steps=[{"step": s} for s in ["x", *sorted(now - {"long"})]])
        found, open_ = known.before_freeze(l, built, V, places)
        self.assertEqual([full], [r["asked"] for r in found])
        self.assertEqual(f"h-full: it has no long, touched since v{OLD}", open_[touched][0])
        made("i-full", "check:full", commit=l.tree.commit, trust="release", steps=[{"step": s} for s in ["x", *sorted(now)]])
        shutil.rmtree(f"{places[0]}/h-full")
        found, open_ = known.before_freeze(l, built, V, places)
        self.assertEqual({}, open_)
        self.assertEqual([("i-full", touched, [built]), ("i-full", full, [])], sorted((r["run"], r["asked"], r["base"]) for r in found))

    def test_one_source_line(self):
        w = self.w
        self.addCleanup(w.git, "checkout", "-q", "main")
        w.git("checkout", "-q", "-b", "other")
        with open(f"{w.kiln}/pipeline/run/check-cli.sh", "a", encoding="utf-8") as f:
            f.write("# one more line\n")
        w.commit("one line")
        top = w.git("rev-parse", "HEAD")
        r = self.proof(self.other(commit=top))
        self.assertEqual(1, r.code, r.out)
        self.assertIn("WRONG  check-cli: its inputs give the key", r.out)

    def test_one_byte_of_the_folder(self):
        other = f"{self.w.base}/copy"
        run("cp", "-a", self.w.release, other)
        with open(f"{other}/README.txt", "a", encoding="utf-8") as f:
            f.write(" ")
        r = self.proof(None, "--input", f"release={other}")
        self.assertEqual(1, r.code, r.out)
        self.assertIn("WRONG  release:README.txt: it is another file", r.out)

    def test_a_check_less_and_a_red_one(self):
        steps = self.receipt["checked"][0]["steps"]
        r = self.proof(self.other(steps=steps[1:]))
        self.assertIn(f"WRONG  {steps[0]['step']}: the commit has this check, the receipt does not", r.out)
        r = self.proof(self.other(steps=[{**steps[0], "verdict": "FAIL"}, *steps[1:]]))
        self.assertIn(f"WRONG  {steps[0]['step']}: it is FAIL, and nobody accepted that", r.out)
        r = self.proof(self.other(steps=[{**steps[0], "env": {"KILN_TEST_SIGNER": "x"}}, *steps[1:]]))
        self.assertIn(f"WRONG  {steps[0]['step']}: it was held against keys made for a test", r.out)
        r = self.proof({**self.receipt, "checked": self.receipt["checked"][:1]})
        self.assertIn("WRONG  gate-lab: the commit has this check, no run of the receipt does", r.out)


if __name__ == "__main__":
    unittest.main()
