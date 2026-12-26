#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Host tests of tools/labbot/labagent.py against a fake server with the lab agent's events, no game:
    python3 -I tools/labbot/test_labagent.py"""
import os
import sys
import threading
import time
import unittest
from unittest import mock

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import labagent  # noqa: E402
import labbot  # noqa: E402
import test_labbot  # noqa: E402


class FakeAgent(test_labbot.FakeLab):
    """A server with mods/tests/lab-agent: an event log, and waits that are answered when their event comes."""

    PAGE = 2  # events per answer (the mod: 500)

    def __init__(self, **kw):
        self.log, self.came, self.blows = [], threading.Condition(), {}
        super().__init__(**kw)

    def add(self, event, **fields):
        with self.came:
            self.log.append(dict(fields, event=event, step=100 + len(self.log), n=len(self.log) + 1))
            self.came.notify_all()

    def later(self, seconds, event, **fields):
        threading.Timer(seconds, self.add, (event,), fields).start()

    def reply(self, addr, o):
        if "pending" not in o:
            super().reply(addr, o)
            return
        threading.Thread(target=lambda: super(FakeAgent, self).reply(addr, dict(o["pending"](), seq=o["seq"])), daemon=True).start()

    def answer(self, rq):
        op = rq["op"]
        if op in ("clock", "mark"):
            if op == "mark":
                self.add("mark", name=rq["name"])
            return {"step": 100 + len(self.log), "last": len(self.log)}
        if op == "settle":
            return {"step": 100 + len(self.log)}
        if op == "events":
            new = self.log[rq["since"]:][:self.PAGE]
            return {"events": [e for e in new if rq.get("name") in (None, e["event"])], "last": rq["since"] + len(new)}
        if op == "wait":
            return {"pending": lambda: self.wait_for(rq)}
        if op == "swing":
            last = len(self.log)
            for i in range(1, rq["times"] + 1):
                self.later(0.05 * i, "swing.done", **dict({"bot": rq["id"], "blow": i, "weapon": "Sword", "started": True, "hits": 1}, **self.blows.get(i, {})))
            return {"id": rq["id"], "started": rq["times"], "last": last}
        return super().answer(rq)

    def wait_for(self, rq):
        names = rq["event"] if isinstance(rq["event"], list) else [rq["event"]]

        def found():
            hits = [e for e in self.log[rq["since"]:] if e["event"] in names and all(e.get(k) == v for k, v in rq["where"].items())]
            return hits[:rq["count"]]

        with self.came:
            if self.came.wait_for(lambda: len(found()) == rq["count"], rq["within"]):
                return {"events": found(), "last": found()[-1]["n"]}
            return {"ok": False, "timeout": True, "events": found(), "last": len(self.log), "error": f"no {names[0]}: the last events: swing.done"}


class LabAgentTests(unittest.TestCase):
    def lab(self, **kw):
        self.fake = FakeAgent(**kw)
        self.addCleanup(self.fake.close)
        lab = labagent.Agent(self.fake.port, timeout=3)
        self.addCleanup(lab.close)
        return lab

    def test_a_server_with_labbot_test_alone_is_named(self):
        fake = test_labbot.FakeLab()
        self.addCleanup(fake.close)
        with self.assertRaisesRegex(labbot.LabBotError, "load lab-agent in place of labbot-test"):
            labagent.Agent(fake.port, timeout=3)

    def test_there_is_no_sleep(self):
        with open(labagent.__file__) as f:
            self.assertNotIn("sleep(", f.read())

    def test_a_wait_returns_when_its_event_comes(self):
        lab = self.lab()
        self.fake.later(0.3, "world.saved", revision=4)
        at = time.monotonic()
        self.assertEqual(lab.wait("world.saved", within=10)["revision"], 4)
        self.assertLess(time.monotonic() - at, 2)

    def test_an_event_from_before_the_question_counts_and_one_from_before_the_deed_does_not(self):
        lab = self.lab()
        self.fake.add("hit.done", target=7, damage=1)
        lab.mark("the deed")
        self.fake.add("hit.done", target=7, damage=2)
        self.fake.add("hit.done", target=8, damage=3)
        self.assertEqual(lab.wait("hit.done", target=7)["damage"], 2)
        self.assertEqual(lab.hits(7), 1)
        self.assertEqual(lab.hits(), 2)
        self.assertEqual(lab.hits(7, since=0), 2)

    def test_a_busy_server_does_not_keep_the_question_for_events_open(self):
        lab = self.lab()
        self.fake.add("hit.done", target=7)
        answer = self.fake.answer

        def busy(rq):
            if rq["op"] == "events":
                self.fake.add("hit.done", target=7)  # one more with every question
            return answer(rq)
        with mock.patch.object(self.fake, "answer", busy):
            self.assertLess(len(lab.events("hit.done", since=0)), 4)

    def test_a_wait_in_vain_says_what_came(self):
        lab = self.lab()
        self.fake.add("hit.done", target=7)
        with self.assertRaisesRegex(labagent.NotSeen, r"the last events: swing.done \(1 of 3 in the 0.2 s") as e:
            lab.wait("hit.done", count=3, within=0.2, target=7)
        self.assertEqual([x["n"] for x in e.exception.events], [1])

    def test_a_long_wait_is_asked_in_pieces_and_counts_each_event_once(self):
        lab = self.lab()
        self.fake.add("hit.done", target=7)
        self.fake.later(0.5, "hit.done", target=7)
        with mock.patch.object(labagent, "LONGEST_WAIT", 0.2):
            came = lab.wait("hit.done", count=2, within=5, target=7)
        self.assertEqual([x["n"] for x in came], [1, 2])
        self.assertGreater(len([r for r in self.fake.requests if r["op"] == "wait"]), 1)

    def test_what_no_event_tells_is_asked_again_after_some_steps(self):
        lab, answers = self.lab(), iter([None, None, "there"])
        self.assertEqual(lab.until(lambda: next(answers), within=5), "there")
        self.assertEqual(len([r for r in self.fake.requests if r["op"] == "settle"]), 2)
        with self.assertRaisesRegex(labagent.NotSeen, "the last answer: still away"):
            lab.until(lambda: "still away", lambda x: x == "there", within=0.2)

    def test_a_refused_wait_is_no_missing_event(self):
        lab = self.lab()
        with mock.patch.object(self.fake, "wait_for", lambda rq: {"ok": False, "error": "wait: count 0 is not 1 to 1000"}):
            with self.assertRaisesRegex(labbot.LabBotError, "count 0") as e:
                lab.wait("hit.done")
        self.assertNotIsInstance(e.exception, labagent.NotSeen)

    def test_swings_end_with_their_blows(self):
        lab = self.lab()
        bot = lab.join("Alder")
        self.fake.add("swing.done", bot=bot.id, blow=9, started=True)  # of an earlier swing
        self.assertEqual([b["blow"] for b in bot.swing(5021, times=3)], [1, 2, 3])
        self.assertEqual(self.fake.requests[-2], {"op": "swing", "id": 1, "times": 3, "kind": "light", "target": 5021, "seq": self.fake.requests[-2]["seq"]})

    def test_a_blow_the_game_did_not_begin_is_an_error(self):
        lab = self.lab()
        bot = lab.join("Alder")
        self.fake.blows[2] = {"started": False, "error": "the game began no blow"}
        with self.assertRaisesRegex(labbot.LabBotError, "blow 2 of 2 with Sword: the game began no blow"):
            bot.swing(5021, times=2)

    def test_a_bot_that_joined_by_itself_is_found_by_its_name(self):
        lab = self.lab()
        self.fake.add("bot.spawned", bot=3, entity=18, name="Birch")
        self.fake.later(0.1, "bot.spawned", bot=1, entity=16, name="Alder")
        self.assertEqual(lab.bot_called("Alder", within=5).id, 1)

    def test_a_bot_that_leaves_ends_the_wait_for_it(self):
        lab = self.lab()
        bot = lab.join("Alder")
        self.fake.later(0.1, "bot.left", bot=bot.id, reason="the server is full")
        with self.assertRaisesRegex(labbot.LabBotError, "the server is full"):
            bot.wait_ready(5)

    def test_a_fixture_stands_for_its_entity(self):
        lab = self.lab()
        self.fake.add("hit.done", target=4242)
        self.assertEqual(lab.wait("hit.done", target=labbot.Fixture(4242, 9))["n"], 1)


if __name__ == "__main__":
    unittest.main()
