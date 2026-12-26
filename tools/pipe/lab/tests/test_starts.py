# SPDX-License-Identifier: MIT
"""Several starts of one server, a scenario's own steps, and several labs at once."""
import threading
import time
import unittest

import world
from world import HITS, SHORT, plain
from lab import run as runner, server as servers


class Starts(world.Running):
    # ---- several starts ----
    def test_a_restart_keeps_the_world_and_can_go_back(self):
        text = '''
schema = 1
id      = "world.back"
about = "The world of an earlier start"
level = "server"
touches = ["native/**"]
limit_s = 30
[server]
new = true
mods = ["lab-agent", "probe", "extra"]
[[player]]
name = "A"
kind = "bot"
[[step]]
who = "A"
do = "command"
line = "lab note one"
[[step]]
do = "restart"
[[step]]
who = "A"
do = "command"
line = "lab note two"
[[step]]
do = "restart"
without = ["extra"]
back_to = 1
config = { "kiln/data/task.json" = { word = "look" } }
[[step]]
do = "probe"
mod = "probe"
within_s = 5
[[fact]]
id = "each start sees the world it should"
expect = 'first(lines("probe", "WORLD", 2)).note == "one" and first(lines("probe", "WORLD", 3)).note == "one"'
[[fact]]
id = "the task reaches the third start"
expect = 'first(lines("probe", "WORLD", 1)).task == none and first(lines("probe", "WORLD", 3)).task.word == "look"'
[[fact]]
id = "the extra mod is out in the third"
expect = 'said("extra", 1) >= 1 and count("mods.done", "start == 3 and loaded == 2") == 1'
[[control]]
id = "the player was there three times"
expect = 'count("bot.spawned", "start >= 1") == 3 and world(3).revision == world(2).revision'
'''
        r, said = self.lab(text, mods={"probe": "probe: WORLD NOTE\nprobe: DONE\n", "extra": "hello\n"})
        self.assertEqual(r["verdict"], "PASS", said)
        self.assertEqual(len(r["health"]["starts"]), 3)

    def test_a_probe_that_fails(self):
        r, said = self.lab(plain(mods=["probe"]).replace('do = "mark"\nname = "here"', 'do = "probe"\nmod = "probe"\nwithin_s = 5'), mods={"probe": "FAILED no dog within 8 m\n"})
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("no dog within 8 m", r["message"])

    # ---- steps.py ----
    def test_own_steps_and_functions(self):
        script = '''
def three(lab, who, at):
    """Three single blows."""
    for _ in range(3):
        lab.do("swing", who.name, at=at)
        lab.wait(event="swing.done", within_s=5)
    return {"asked": 3}

def twice(record, x):
    return 2 * x
'''
        text = HITS.replace('do  = "swing"\nat  = "dummy"\ntimes = 3\nuntil = { event = "swing.done", count = 3, within_s = 5 }', 'do = "three"\nat = "dummy"\nas = "made"')
        text = text.replace('"hits(dummy) == 3"', '"twice(hits(dummy)) == 2 * made.asked"')
        r, said = self.lab(text, script=script)
        self.assertEqual(r["verdict"], "PASS", said)
        self.scenario(text, script.replace("range(3)", "range(int('x'))"))
        code, said = self.pipe("run")
        self.assertEqual(code, 4)
        self.assertRegex(said, r"ValueError.*steps\.py:4")
        self.assertEqual(list((self.repo / "labs").rglob("__pycache__")), [])  # it is a source folder, and the evidence is made of it

    # ---- several at once, and other runners ----
    def test_side_by_side(self):
        for n in range(3):
            self.scenario(HITS.replace("combat.hits", f"combat.hits{n}"))
        self.scenario(SHORT.replace("combat.hits", "combat.red"), lose=1)
        self.run_lab("--side", "4")
        by = {r["step"]: r for r in self.found}
        self.assertEqual([by[f"lab/combat.hits{n}"]["verdict"] for n in range(3)], ["PASS"] * 3)
        self.assertEqual((by["lab/combat.red"]["verdict"], len(by["lab/combat.red"]["tries"])), ("FAIL", 1))

    def test_a_slot_that_is_taken_is_waited_for(self):
        folder = self.scenario(HITS)
        room = servers.Room(self.runs / ".room", slots=1)
        asked = threading.Event()
        took = []

        def other():
            with room.slot(lambda text: None, lambda: False):
                asked.set()
                time.sleep(1)
                took.append(time.monotonic())
        t = threading.Thread(target=other)
        t.start()
        asked.wait()
        setup, known, found = self.setup_of(folder, room=room)
        _, (r,) = runner.run_all(found, setup, known)
        t.join()
        self.assertEqual(r["verdict"], "PASS")

    def test_a_killed_runner_leaves_no_server(self):
        self.scenario(HITS.replace("[[fact]]", '[[step]]\ndo = "pause"\nseconds = 15\nwhy = "to be killed"\n[[fact]]', 1))
        p, _ = self.process("run")
        self.until(lambda: "swing" in self.record_of_events(), "the blows")
        self.assertTrue(any("enshrouded" in x for x in self.left_behind()))
        p.kill()
        p.wait()
        self.until(lambda: not self.left_behind(), "the end of its server")
        self.assertTrue(list(self.runs.glob("lab-*/*/try-*/lab")))
        self.scenario(plain())
        code, said = self.pipe("run", "plain.start")
        self.assertEqual(code, 0, said)  # tearDown sees that this run took the folder away


if __name__ == "__main__":
    unittest.main()
