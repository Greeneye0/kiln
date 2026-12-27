# SPDX-License-Identifier: MIT
"""Quarantine: a red that everybody knows blocks nobody for a while, and nothing else gets through with it."""
import datetime
import subprocess
import sys
import types

import complete
import quarantine
from formats import PipeError
from tests.made_up import STEPS, PIPE, SmallBuild

DAY = datetime.date(2026, 12, 25)
ROW = {"step": "odd/a", "owner": "framework", "reason": "asks for the time on a busy machine", "since": DAY, "until": DAY + datetime.timedelta(14)}


def text(*rows):
    def value(v):
        return f'"{v}"' if isinstance(v, str) else str(v)
    return "schema = 1\n" + "".join("[[quarantine]]\n" + "".join(f"{k} = {value(v)}\n" for k, v in {**ROW, **r}.items() if v is not None) for r in rows)


class Rows(SmallBuild):
    def wrong(self, *rows):
        with self.assertRaises(PipeError) as e:
            quarantine.parse(text(*rows))
        return str(e.exception)

    def test_what_a_row_says(self):
        self.assertEqual([quarantine.Row(**ROW)], quarantine.parse(text({})))
        self.assertEqual([], quarantine.parse("schema = 1\n"))
        for k in ROW:
            self.assertIn(f"{k}: a row has", self.wrong({k: None}), k)
        self.assertIn("until: a row has", self.wrong({"until": "2026-12-31"}))
        self.assertIn("until: a row has", self.wrong({"until": datetime.datetime(2026, 12, 31, 1)}))
        self.assertIn("because: a row has", self.wrong({"because": "x"}))
        self.assertIn("test: a row has", self.wrong({"test": ""}))
        self.assertIn("needs a reason", self.wrong({"reason": "flaky"}))
        self.assertIn("at most 14 days after since, not 15", self.wrong({"until": DAY + datetime.timedelta(15)}))
        self.assertIn("at most 14 days after since, not -1", self.wrong({"until": DAY - datetime.timedelta(1)}))
        self.assertIn("row 2 (odd/a): is there twice", self.wrong({}, {}))
        self.assertEqual(2, len(quarantine.parse(text({}, {"test": "T"}))))
        self.assertIn("11 rows, more than 10", self.wrong(*({"step": f"odd/{n}"} for n in range(11))))
        for bad in ("schema = 2\n", "", "schema = 1\nstep = 'x'\n", "schema = 1\n[quarantine]\nstep = 'x'\n", "schema = 1\n[["):
            with self.assertRaises(PipeError):
                quarantine.parse(bad)

    def test_which_step_it_may_name(self):
        tables = {"odd": ("", {"kind": "check", "tier": "full"}), "made": ("", {"kind": "build"}), "done": ("", {"kind": "check", "tier": "release"}),
                  "away": ("", {"kind": "check", "tier": "full"})}
        graph = types.SimpleNamespace(tables=tables, steps={"odd/a": 1, "made": 1, "done": 1}, absent={"away": "release"})

        def of(step):
            tree = types.SimpleNamespace(files={quarantine.FILE: 1}, read=lambda p: text({"step": step}).encode(), git=lambda *_: "", commit="HEAD")
            return quarantine.of(tree, graph)
        self.assertEqual("odd/a", of("odd/a")[0].step)
        self.assertEqual("away/x", of("away/x")[0].step)   # its input folder was not given: nobody can tell
        for step in ("odd", "odd/*", "odd/b", "made", "gone"):
            with self.subTest(step), self.assertRaisesRegex(PipeError, "is no step of a check"):
                of(step)
        with self.assertRaisesRegex(PipeError, r"\[\[accept\]\]"):
            of("done")
        self.assertEqual([], quarantine.of(types.SimpleNamespace(files={}), graph))

    def test_what_it_excuses(self):
        def ask(rows, verdict="FAIL", tests=(), step="odd/a", exit_=1, day=DAY):
            said = [{"message": "exit 1"}, *({"message": "no", "test": t} for t in tests)]
            return quarantine.excuse(quarantine.parse(text(*rows)), day)({"step": step, "verdict": verdict, "exit": exit_, "findings": said}, [])
        whole, one, two = {}, {"test": "T.one"}, {"test": "T.two", "owner": "launcher", "until": DAY + datetime.timedelta(3)}
        self.assertEqual({"reason": "in quarantine until 2027-01-08: asks for the time on a busy machine", "by": "framework"}, ask([whole]))
        self.assertTrue(ask([whole], day=ROW["until"]), "the last day counts")
        self.assertIsNone(ask([whole], day=ROW["until"] + datetime.timedelta(1)))
        self.assertIsNone(ask([whole], day=DAY - datetime.timedelta(1)))
        self.assertIsNone(ask([whole], step="odd/ab"))
        self.assertTrue(ask([one], tests=["T.one"]))
        self.assertTrue(ask([one], "UNSURE", ["T.one"], exit_=0))   # red, then green
        self.assertEqual({"reason": "in quarantine until 2026-12-28: asks for the time on a busy machine", "by": "framework, launcher"},
                         ask([one, two], tests=["T.two", "T.one"]))
        self.assertIsNone(ask([one], tests=["T.one", "T.three"]), "another red test beside it")
        self.assertIsNone(ask([one, two], tests=["T.one", "T.two"], day=DAY + datetime.timedelta(4)), "the time of one of the two is over")
        self.assertIsNone(ask([one]), "red without the name of a test")
        self.assertIsNone(ask([one], "UNSURE", exit_=0))
        for exit_ in (None, 0, 139):
            self.assertIsNone(ask([one], tests=["T.one"], exit_=exit_), "it did not end by itself")

    def test_when_its_time_is_over(self):
        rows = quarantine.parse(text({}, {"test": "T.one"}))
        self.assertEqual([], quarantine.over(rows, DAY))
        self.assertEqual([], quarantine.over(rows, ROW["until"]))
        late = quarantine.over(rows, ROW["until"] + datetime.timedelta(1))
        self.assertEqual(2, len(late))
        self.assertIn("odd/a  T.one: its quarantine ended on 2027-01-08 (framework: asks", late[1])
        self.assertIn("still to come", quarantine.over(rows, DAY - datetime.timedelta(1))[0])
        self.assertIn("not in quarantine any more since 2027-01-08, it counts: odd/a", quarantine.notes(rows, {"odd/a"}, DAY + datetime.timedelta(20))[0])
        self.assertEqual([], quarantine.notes(rows, {"odd/b"}, DAY))


    def test_a_new_date_brings_no_new_days(self):
        def row(since, until, **more):
            return quarantine.Row(**{**ROW, "since": DAY + datetime.timedelta(since), "until": DAY + datetime.timedelta(until), **more})

        def last(old, new):
            (r,) = quarantine.whole_time([new], old)
            return (r.until - DAY).days, (r.first - DAY).days if r.first else None
        self.assertEqual((14, None), last([], row(0, 14)))
        self.assertEqual((14, None), last([row(0, 14), row(0, 5)], row(0, 14)))
        for old, new in (([row(0, 5)], row(4, 14)), ([row(0, 14)], row(14, 28)), ([row(0, 14)], row(20, 30)), ([row(0, 14), row(14, 28)], row(28, 42)),
                         ([row(28, 40), row(0, 14), row(14, 28)], row(41, 50)), ([row(0, 14)], row(15, 29, test="T.one")), ([row(0, 14, test="T.one")], row(15, 29)),
                         ([row(0, 14, step="odd/a", owner="somebody", reason="for quite another reason")], row(10, 24))):
            with self.subTest(new.what, since=new.since):
                self.assertEqual((14, 0), last(old, new))
        self.assertEqual((10, 0), last([row(0, 14)], row(3, 10)), "a row may end sooner")
        for old, new in ((row(0, 14), row(29, 43)), (row(0, 14, step="odd/b"), row(14, 28)), (row(0, 14, test="T.one"), row(14, 28, test="T.two"))):
            self.assertEqual(((new.until - DAY).days, None), last([old], new), new)


class InARun(SmallBuild):
    def setUp(self):
        super().setUp()
        self.steps(STEPS)
        self.write("run/odd.sh", """\
            #!/bin/bash
            echo '{"findings": [{"test": "T.'$1'", "message": "too slow"}]}' >"$PIPE_REPORT"
            exit 1
            """)
        self.write("odd/a.txt", "")
        self.write("odd/b.txt", "")
        self.write("pipeline/checks/odd.toml", 'schema = 1\n[check.odd]\ndiscover = "odd/*.txt"\nrun = "run/odd.sh {name}"\nwhy = "odd {name}"\ntier = "full"\n'
                                               'class = "pure"\nowner = "o"\nprotects = "p"\nram_gb = 0.25\n')
        self.today = quarantine.today()

    def rows(self, *rows, since=0):
        first = self.today + datetime.timedelta(since)
        self.write(quarantine.FILE, text(*({"since": first, "until": first + datetime.timedelta(3), **r} for r in rows)))

    def test_red_that_blocks_nobody(self):
        self.pipe("check", "odd/a", want=1)
        self.rows({}, {"step": "odd/b", "test": "T.b"})
        r = self.pipe("check", "odd", want=0)
        self.assertIn("GREEN", r.stdout)
        self.assertIn("2 accepted", r.stdout)
        self.assertRegex(r.stdout, r"accepted  odd/a: in quarantine until \S+: asks for the time")
        self.assertRegex(r.stdout, r"\nin quarantine until \S+, so its red blocks nobody: odd/b  T.b \(framework: asks")
        self.assertEqual("FAIL", self.result("odd/a")["verdict"], "what it said stays")
        self.rows({}, {"step": "odd/b", "test": "T.other"})
        self.assertIn("RED  1 of 2", self.pipe("check", "odd", want=1).stdout)
        self.assertNotIn("quarantine", self.pipe("run", "all", want=0).stdout)

    def test_after_its_time(self):
        self.rows({}, since=-4)
        r = self.pipe("check", "odd/a", want=1)
        self.assertIn("not in quarantine any more since", r.stdout)
        found = [t for p, t in complete.findings(self.repo)[0] if p == quarantine.FILE]
        self.assertEqual(1, len(found))
        self.assertIn("its quarantine ended on", found[0])
        self.rows({})
        self.assertEqual([], [t for p, t in complete.findings(self.repo)[0] if p == quarantine.FILE])

    def test_the_same_row_with_new_dates(self):
        def commit(days):
            self.rows({"until": self.today + datetime.timedelta(days + 14)}, since=days)
            self.commit(f"in quarantine from {days}")
        commit(-20)
        self.write(quarantine.FILE, text())
        self.commit("out of it")
        commit(-8)
        r = self.pipe("check", "odd/a", want=1)
        self.assertIn(f"not in quarantine any more since {self.today - datetime.timedelta(6)} (it was in quarantine from {self.today - datetime.timedelta(20)} on, "
                      "and 14 days is all there is", r.stdout)
        self.rows({}, since=0)     # not committed yet
        self.pipe("check", "odd/a", want=1)

    def test_a_row_that_is_wrong_switches_nothing_off(self):
        for row, why in (({"step": "odd/c"}, "'odd/c' is no step"), ({"reason": "flaky"}, "needs a reason")):
            self.rows(row)
            self.assertIn(why, self.pipe("check", "odd/a", want=4).stdout)
        r = subprocess.run([sys.executable, f"{PIPE}/complete.py", self.repo], capture_output=True, text=True)
        self.assertEqual(1, r.returncode)
        self.assertIn("needs a reason that somebody else understands", r.stdout)
