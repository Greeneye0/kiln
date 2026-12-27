# SPDX-License-Identifier: MIT
"""What the run and its helpers tell each other is checked at both ends: a machine may be broken, killed, or lie."""
import hashlib
import os
import signal
import threading
import time
import unittest
from types import SimpleNamespace

import formats
import work
from tests.made_up_door import Several


class Answers(Several):
    def do(self, **more):
        return {"n": "1", "step": "slow1", "key": "0" * 64, "cores": 1, "ram_gb": 0.25, "deps": {}, **more}

    def test_a_helper_writes_nothing_that_it_was_not_to_get(self):
        """The machine that signs is a helper too, and what it is asked comes from a rented one."""
        self.slow(1)
        said, forward = [], self.door._mail
        self.door._mail = lambda name, p, m: said.append(m) if "refused" in m or "ended" in m else forward(name, p, m)
        self.helper("two")
        self.until(lambda: os.path.exists(f"{self.box('two')}/pipe") and "helps with" in self.said("two"), "the helper")
        sha = hashlib.sha256(b"x").hexdigest()
        self.bucket.objects[f"blob/{sha}"] = b"x"

        def dep(path="bin/prog", digest=None, sha256=sha):
            o = [{"path": path, "mode": "755", "sha256": sha256, "size": 1}]
            return {"prog": {"digest": digest or formats.outputs_digest(o), "outputs": o}}
        bad = ((self.do(deps=dep("../../../../../../escaped")), "cannot be right"), (self.do(deps=dep(f"{self.home}/escaped")), "cannot be right"),
               (self.do(deps=dep(digest="1" * 64)), "their digest is another one"), (self.do(), "it needs prog here"), (self.do(deps=dep()), "its key is"),
               (self.do(step="../x"), "no step ../x"), (self.do(cores=99), "is asked for 99"), (self.do(ram_gb="9"), "TypeError"), (self.do(deps=[]), "it needs prog"))
        for do, why in bad:
            with self.subTest(why=why):
                said.clear()
                self.door._say(self.door.talks["two"], message={"schema": 1, "do": do})
                self.until(lambda: said, "an answer")
                self.assertIn(why, said[0]["refused"]["why"])
        for nonsense in (1, {"n": 1}, {"n": "2", "step": None}):
            self.door._say(self.door.talks["two"], message={"schema": 1, "do": nonsense})
        said.clear()
        self.door._say(self.door.talks["two"], message={"schema": 1, "do": self.do()})
        self.until(lambda: said, "it still answers")
        self.assertEqual([], [p for p in os.listdir(self.home) if "escaped" in p])

    def test_a_step_that_is_asked_for_twice(self):
        """A run that was moved asks again for what this machine does for it already: never both at once, and an effect only one time."""
        began, now, most, held = [], [0], [0], [""]

        def tried(t, *_):
            began.append(t.step.name)
            now[0] += 1
            most[0] = max(most[0], now[0])
            time.sleep(0.2)
            now[0] -= 1
            return {"verdict": "PASS", "wall_s": 0.2, "message": "", "outputs": [], "log": None}
        sent = []
        machine = SimpleNamespace(cls="c", name="m", offers=lambda n: True, memory=lambda: (4.0, False))
        engine = SimpleNamespace(machine=machine, cores=2, ram_gb=2, tried=tried, stop=threading.Event(), asks=lambda step: held[0],
                                 _no_try=lambda t, view, ram, message, verdict: {"verdict": verdict, "wall_s": 0.0, "message": message, "log": None, "outputs": []})
        line = SimpleNamespace(post=SimpleNamespace(send=lambda **m: sent.append(m)))
        steps = [SimpleNamespace(name=n, kind=k, needs=[], shard="") for n, k in (("sign", "effect"), ("check", "check"))]
        w = work.Worker(engine, line, None, steps, {"effect", "check"}, say=lambda _: None)
        w._refuse, w._sent = lambda *_: "", lambda _: True
        asked = [threading.Thread(target=w._one, args=({"n": f"{s.name}{i}", "step": s.name, "key": "0" * 64, "cores": 1, "ram_gb": 1},)) for s in steps for i in range(2)]
        for t in asked:
            t.start()
        for t in asked:
            t.join()
        self.assertEqual(["check", "check", "sign"], sorted(began))
        self.assertEqual(2, most[0], "one of each, side by side")
        self.assertEqual({"sign0", "sign1", "check0", "check1"}, {m["ended"]["n"] for m in sent})
        held[0] = "the hold of this release"   # written here, where the private file is, and the run knows nothing of it
        w._one({"n": "sign2", "step": "sign", "key": "1" * 64, "cores": 1, "ram_gb": 1})
        self.assertEqual(("STOPPED", held[0], 3), (sent[-1]["ended"]["tried"]["verdict"], sent[-1]["ended"]["tried"]["message"], len(began)))

    def test_a_helper_whose_answers_cannot_be_right(self):
        """Its step runs here, and the run goes on."""
        out = [{"path": "../../x", "mode": "644", "sha256": "0" * 64, "size": 1}]
        good = {"verdict": "PASS", "exit": 0, "began": formats.now(), "wall_s": 1.0, "cpu_s": 1.0, "peak_mb": 1, "ram_gb": 1.0, "view": "declared", "message": "",
                "log": None, "outputs": [], "report": {}, "why": "exit", "machine": "liar", "class": "x"}
        for tried, word in (({**good, "exit": 1}, "PASS with exit 1"), ({**good, "wall_s": "1"}, "wall_s"), ({**good, "report": {"tests": 5}}, "tests must be"),
                            ({**good, "report": {"tests": {"run": 1, "units": {"A": 5}}}}, "tests.units must be"),
                            ({**good, "report": {"tests": {"run": 1, "whole": {"A": "5"}}}}, "tests.whole must be"),
                            ({"verdict": "PASS"}, "exit, began"), ({**good, "outputs": out}, "outputs cannot be right"), ({**good, "wall_s": float("nan")}, "wall_s")):
            with self.assertRaisesRegex(formats.PipeError, word):
                formats.check_tried(tried)
        self.assertEqual(good, formats.check_tried(good))
        for n, (tried, word) in enumerate(((7, "not a JSON object"), ({**good, "outputs": [{**out[0], "path": "extra"}]}, "its out does not name: extra"))):
            with self.subTest(word=word):
                if not n:
                    self.slow(3)
                m = f"m{n}"
                self.door.connect("", self.box(m))
                tell = lambda **more: self.door._say(self.door.talks[""], message={"schema": 1, "from": "liar", **more})
                self.door.lie = lambda said: tell(ended={"n": said["do"]["n"], "tried": tried}) if "do" in said else None
                p = self.home_run(machine=m, connect=False, wait=False)
                self.until(lambda: any(e["ev"] == "start" for e in self.lines(m)), "the first step")
                for _ in range(20):   # several at once: a bad one must not take the good one behind it along
                    tell(beat={"id": "1", "class": "x", "cores": "many", "ram_gb": 8, "kinds": ["check"], "offers": []})
                tell(beat={"id": "1", "class": "x", "cores": 8, "ram_gb": 8, "kinds": ["check"], "offers": []})
                self.ended(p, m)
                for text in (word, "did not get here", "says that it has 'many' cores"):
                    self.assertIn(text, self.said(m))
                self.assertNotIn("Traceback", self.said(m))
                self.assertLessEqual({r["machine"] for r in self.made(m).values()}, {m, "m0"}, "header and prog are the first machine's")
                self.door.another_run()

    def test_a_helper_that_is_being_ended_says_nothing_red(self):
        """Its job ends: the step gets its signal a moment before the helper does."""
        self.slow(6)
        h = self.helper("two")
        p = self.home_run(wait=False)
        self.until(lambda: self.ran(1) + self.ran(2) == 2, "both slow steps")
        step = next(s for s, m in self.where().items() if m == "two")
        with open(f"{self.home}/ran-{step[-1]}", encoding="utf-8") as f:
            os.kill(int(f.read()), signal.SIGTERM)
        time.sleep(1.5)   # a moment that is long enough for the wrong answer to get home
        h.terminate()
        self.ended(h, "two", 5)
        self.ended(p, "one")
        self.assertEqual([], [e for e in self.lines() if e["ev"] == "again"])
        self.assertEqual([], self.made()[step]["tries"])


if __name__ == "__main__":
    unittest.main()
