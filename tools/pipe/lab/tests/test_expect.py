# SPDX-License-Identifier: MIT
"""The language of `expect`: what it can say, what it refuses, and that a value nobody saw is neither true nor false."""
import math
import unittest

import world  # noqa: F401  (puts tools/pipe on the path)
from lab import expect, judge
from lab.expect import Unseen, Wrong


class Scope:
    def __init__(self, names=None):
        self.names = names or {}

    def call(self, name, args):
        if name == "blind":
            return Unseen("nobody looked")
        return judge.FUNCTIONS[name](None, *args)


def said(text, **names):
    return expect.judge(expect.parse(text), Scope(names))


class Says(unittest.TestCase):
    def test_values(self):
        for text, names in (("2 + 3 * 4 == 14", {}), ("(2 + 3) * 4 == 20", {}), ("-2 < -1", {}), ("7 / 2 == 3.5", {}), ("1 < 2 < 3", {}),
                            ("x.a.b == 5", {"x": {"a": {"b": 5}}}), ("x[1] == 'b'", {"x": ["a", "b"]}), ("x[-1] == 'b'", {"x": ["a", "b"]}), ('"a" in ["a", "b"]', {}),
                            ('"c" not in ["a", "b"]', {}), ("not false and true", {}), ("x != none", {"x": 3}), ("len(x) == 2", {"x": [1, 2]}),
                            ("max(1, 5, 3) == 5 and min([4, 2]) == 2", {}), ("abs(0 - 3) == 3", {}), ('"b" in "abc"', {})):
            with self.subTest(text):
                self.assertIs(said(text, **names)[0], True)
        self.assertIs(said("3 < 2 < 5")[0], False)

    def test_a_miss_shows_the_values(self):
        ok, found = said("a.given == a.left", a={"given": 3, "left": 1})
        self.assertIs(ok, False)
        self.assertIn("3", found)
        self.assertIn("1", found)

    def test_unseen_is_neither(self):
        for text in ("blind() == 3", "blind() + 1 > 2", "not (blind() == 3)", "blind() == 3 and true", "blind() == 3 or false", "x.b == 1", "x.b != 1", "l[5] == 1", "1 / (x.a - 1) == 1",
                     "x.n < 5", "x.n >= 0", "x.nan != 3", "x.nan == x.nan", "1e200 * 1e200 > 3", "first(e) == 1", "max(e) < 3"):
            with self.subTest(text):
                ok, found = said(text, x={"a": 1, "n": None, "nan": math.nan}, l=[1], e=[])
                self.assertIsInstance(ok, Unseen)
                self.assertTrue(found)
        self.assertIs(said("blind() == 3 and false")[0], False)
        self.assertIs(said("blind() == 3 or true")[0], True)

    def test_refused_when_read(self):
        for text, why in (("", "empty"), ("a = 3", "=="), ("a == ", "end"), ("(1 + 2", ")"), ("1 2", "left over"), ('"open', "no end"), ("a & b", "and"),
                          ("a; b", "means nothing"), ("lambda: 1", ""), ("a if b else c", ""), ("x[", ""), ("a.b()", ""), ("a not b", ""), ("`ls`", "")):
            with self.subTest(text):
                with self.assertRaises(Wrong) as e:
                    expect.parse(text)
                self.assertIn(why, str(e.exception))
        for text in ("(" * 100 + "1" + ")" * 100, "1+" * 300 + "1", "[" * 100 + "]" * 100, "-" * 100 + "1", "1 == " + "x" * 700, "9e999 > 1"):
            with self.assertRaises(Wrong):
                expect.parse(text)

    def test_a_field_is_an_entry_and_never_a_part_of_python(self):
        self.assertIsInstance(said("a.__class__ == 1", a={"x": 1})[0], Unseen)
        for thing in (3, "x", [1]):
            with self.assertRaises(Wrong):
                said("a.__class__ == 1", a=thing)

    def test_true_is_not_one_inside_a_list_either(self):
        self.assertIs(said("a == b", a=[1, {"x": 0}], b=[1.0, {"x": 0}])[0], True)
        self.assertIs(said("a == b", a=[1], b=[True])[0], False)
        self.assertIs(said("none in a", a=[1, None])[0], True)

    def test_mistakes_seen_before_a_run(self):
        functions = {n: judge.arity(f) for n, f in judge.FUNCTIONS.items()}

        def wrong(text):
            return "; ".join(w for _, w in expect.problems(expect.parse(text), {"dummy"}, functions))
        self.assertEqual(wrong("hits(dummy) == 3"), "")
        self.assertIn("dummy", wrong("hits(dumy) == 3"))
        self.assertIn("hits", wrong("hit(dummy) == 3"))
        self.assertIn("hits", wrong("hits() == 3"))
        self.assertIn("hits", wrong("hits(dummy, dummy, dummy) == 3"))

    def test_wrong_while_judged(self):
        for text, names in (("a + 1 == 2", {"a": "x"}), ("a < 1", {"a": "x"}), ("1 not in a", {"a": 3}), ("a.b == 1", {"a": 3}), ("a and true", {"a": 3}), ("a", {"a": 3}),
                            ("a == 1", {"a": True}), ("a == 1", {"a": "1"}), ("1 in a", {"a": ["1", "2"]}), ("1 not in a", {"a": ["1", "2"]}), ("true in a", {"a": [1]}),
                            ("1 in a", {"a": "123"})):
            with self.subTest(text):
                with self.assertRaises(Wrong):
                    said(text, **names)


class Counting(unittest.TestCase):
    """Nothing counted is 0 only when somebody was there to count."""

    def setUp(self):
        self.record = judge.Record(agent=True)
        self.record.players, self.log = ["A"], type("Log", (), dict(text="[I 1] [host] mods: 1 loaded\n"))()
        self.record.begin_start(1, self.log)

    def ask(self, text):
        return expect.judge(expect.parse(text), self.record.scope())[0]

    def told(self, start=1, **event):
        self.record.add({"event": "mark", "from": "agent", "start": start, **event})

    def test_hits_that_nobody_could_count(self):
        self.record.kept["dog"] = dict(entity=7, start=1)
        self.assertIsInstance(self.ask("hits(dog) == 0"), Unseen)  # the agent said nothing in this start
        self.told()
        self.assertIs(self.ask("hits(dog) == 0"), True)
        self.assertIsInstance(self.ask("swings(A) == 0"), Unseen)  # this player was never there
        self.record.alive("A", 1, 100)
        self.told(event="swing.done", bot=1)
        self.assertIs(self.ask("swings(A) == 1"), True)
        self.record.begin_start(2, self.log)
        self.record.alive("A", 1, 100)
        self.assertIsInstance(self.ask("swings(A) == 1"), Unseen)  # what happened in the second start is not known
        self.assertIs(self.ask("hits(dog) == 0"), True)  # the dog was in the first
        with self.assertRaises(Wrong):
            self.ask("hits(3) == 0")

    def test_a_count_says_what_was_counted(self):
        self.log.text += "[E 2] [kiln] hook 3 is off\n"
        found = lambda: expect.judge(expect.parse("len(errors()) == 0"), self.record.scope())
        self.assertEqual(found()[0], False)
        self.assertRegex(found()[1], r"^len\(errors\(\)\) is 1 \(.*hook 3 is off.*\)$")
        self.log.text += "[E 3] [kiln] hook 4 is off\n"
        self.assertRegex(found()[1], r"^len\(errors\(\)\) is 2 \(.*hook 3 is off.*, \.\.\.\)$")

    def test_a_log_that_is_not_there(self):
        self.assertIs(self.ask('said("no such word") == 0 and len(errors()) == 0'), True)
        for text in ('said("x", 2) == 0', "len(errors(2)) == 0", 'len(lines("probe", "WRONG")) == 0', "len(saved(3)) == 0", "world(2) == none", 'row("a") == "absent"'):
            with self.subTest(text):
                self.assertIsInstance(self.ask(text), Unseen)
        self.log.text += '[I 2] [mod:probe] probe: SAW {"a": 1}\n'
        self.assertIs(self.ask('len(lines("probe", "WRONG")) == 0 and first(lines("probe", "SAW")).a == 1'), True)
        self.log.text += '[I 2] [mod:probe] probe: SAW {"a": NaN}\n'
        self.assertIsInstance(self.ask('len(lines("probe", "SAW")) == 2'), Unseen)
        with self.assertRaises(Wrong):
            self.ask('said("x", 0) == 0')


class Verdicts(unittest.TestCase):
    """Every way a run can end, and what it means."""
    good, bad, blind = (dict(id=i, expect="", ok=ok, found="f") for i, ok in (("good", True), ("bad", False), ("blind", None)))

    def says(self, *args, **kw):
        return judge.decide(*args, **kw)[0]

    def test_all(self):
        good, bad, blind = self.good, self.bad, self.blind
        for want, got in (
                ("PASS", self.says("done", "", [good], [good])), ("FAIL", self.says("done", "", [good, bad], [good])),
                ("FAIL", self.says("done", "", [blind, bad], [])), ("UNSURE", self.says("done", "", [good, blind], [good])),
                ("UNSURE", self.says("done", "", [bad], [bad])), ("UNSURE", self.says("done", "", [good], [blind])),
                ("UNSURE", self.says("early", "no dog", [good], [good])), ("UNSURE", self.says("early", "no dog", [bad], [good])),
                ("UNSURE", self.says("done", "", [good], [], unclean="it crashed")), ("FAIL", self.says("done", "", [bad], [], unclean="it crashed")),
                ("UNSURE", self.says("done", "", [good], [good], late="step 2")), ("FAIL", self.says("done", "", [bad], [good], late="step 2")),
                ("UNSURE", self.says("done", "", [good], [], steady=float("nan"), needs_steady=True)),
                ("UNSURE", self.says("done", "", [good], [], steady=40.0, needs_steady=True)), ("UNSURE", self.says("done", "", [bad], [], needs_steady=True)),
                ("PASS", self.says("done", "", [good], [], steady=59.0, needs_steady=True)), ("PASS", self.says("done", "", [good], [], steady=40.0)),
                ("STOPPED", self.says("stopped", "x", [bad], [])), ("BROKEN", self.says("broken", "x", [bad], [])), ("INFRA", self.says("machine", "x", [bad], [])),
                ("UNSURE", self.says("gone", "x", [bad], []))):  # with the last release asked: test_last.py
            self.assertEqual(want, got)

    def test_a_slow_server_hides_nothing(self):
        _, text = judge.decide("done", "", [self.good, self.bad], [self.good], steady=40.0, needs_steady=True)
        self.assertEqual(text, "the server made 40 steps a second and the scenario needs 54. Seen to be wrong meanwhile: bad: f")

    def test_second_tries(self):
        def r(v, m=""):
            return dict(verdict=v, exit=0, began="b", wall_s=1.0, message=m, evidence="e")
        for first, second, want in (("FAIL", "FAIL", "FAIL"), ("FAIL", "PASS", "UNSURE"), ("FAIL", "INFRA", "FAIL"), ("FAIL", "UNSURE", "FAIL"), ("FAIL", "BROKEN", "BROKEN"),
                                    ("FAIL", "STOPPED", "STOPPED"), ("INFRA", "PASS", "PASS"), ("INFRA", "FAIL", "FAIL")):
            out = judge.combine([r(first, "one"), r(second, "two")])
            other = second if want == "FAIL" and first == "FAIL" != second else first
            self.assertEqual((want, [t["verdict"] for t in out["tries"]]), (out["verdict"], [other]), (first, second))
        self.assertIn("one", judge.combine([r("FAIL", "one"), r("PASS", "two")])["message"])
        self.assertRegex(judge.combine([r("FAIL", "one"), r("INFRA", "two")])["message"], "one.*no answer.*two")
        self.assertEqual(judge.combine([r("PASS")])["tries"], [])
        self.assertEqual([judge.again(v) for v in ("PASS", "FAIL", "UNSURE", "INFRA", "BROKEN", "STOPPED")], [None, "alone", None, "elsewhere", None, None])


if __name__ == "__main__":
    unittest.main()
