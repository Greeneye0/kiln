# SPDX-License-Identifier: MIT
"""A server that crashes, hangs, never starts or never stops, and the runs without an agent: each has its verdict."""
import json
import os
from pathlib import Path
import re
import shutil
import signal
import time
import unittest

import world
from world import HITS, SHORT, plain
import formats
from lab import run as runner


class Faults(world.Running):
    # ---- a server that misbehaves ----
    def test_a_crash_without_a_reference_is_unsure(self):
        r, said = self.lab(HITS, die=["swing", 139])
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertRegex(r["message"], r"ended by itself \(code 139\) while .*step 2 \(swing\).*; the last line of its log: \S")
        self.assertIn("name it with --last", r["message"])
        self.assertTrue((Path(r["evidence"]) / "boot-1/kiln.log").is_file())

    def test_the_games_own_error_is_named(self):
        for how in ("error", "error_out"):
            with self.subTest(how):
                r, said = self.lab(HITS, die=["swing", 41], **{how: "SmallDynamicArray is out of elements 16"})
                self.assertRegex(r["message"], r"ended by itself \(code 41\) while .*; the game's error: \[X .*\] SmallDynamicArray is out of elements 16")

    def test_a_hang(self):
        began = time.monotonic()
        r, said = self.lab(HITS.replace("limit_s = 20", "limit_s = 3"), hang="swing")
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertLess(time.monotonic() - began, 40)

    def test_a_server_that_never_comes_up(self):
        r, said = self.lab(HITS, boot_s=30)
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("mods.done", r["message"])

    def test_a_server_that_does_not_stop(self):
        folder = self.scenario(HITS, deaf=True)
        setup, known, found = self.setup_of(folder, grace_s=0.5)
        _, (r,) = runner.run_all(found, setup, known)
        self.assertEqual(r["verdict"], "UNSURE")
        self.assertIn("did not stop", r["message"])

    def test_a_crash_on_the_way_out(self):
        r, said = self.lab(HITS, exit=3)
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("code 3 when it was asked to stop", r["message"])

    def test_a_server_that_ends_after_the_last_step(self):
        """The lab asks for the clock twice: once before the steps and once after them."""
        for code, want, words in ((0, "UNSURE", "ended by itself (code 0)"), (137, "INFRA", "killed from outside")):
            with self.subTest(code):
                self.scenario(HITS, die=["clock", code, 2])
                self.assertEqual(self.pipe("run", "--once")[0], formats.EXIT[want])
                r = json.loads(max(self.runs.glob("lab-*/*/result.json"), key=lambda p: p.stat().st_mtime_ns).read_text())
                self.assertEqual(r["verdict"], want)
                self.assertIn(words, r["message"])

    def test_a_step_that_went_on_in_vain_is_no_green(self):
        """The fact holds, but not because of what the step waited for."""
        r, said = self.lab(SHORT.replace('event = "swing.done", count = 3', 'event = "swing.done", count = 4'))
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertRegex(r["message"], r"the facts hold, but step 2 \(swing\) went on in vain: swing.done came 3 times and not 4")

    def test_an_event_that_was_lost_on_the_way(self):
        r, said = self.lab(SHORT, "--once", drops="hit.done")
        self.assertEqual(r["verdict"], "INFRA", said)  # not "Kiln lost three hits"
        self.assertRegex(r["message"], r"told \d+ events in start 1, and only \d+ are in its file")

    def test_a_killed_keeper(self):
        """The process that holds the server is gone: its server goes with it, and the run says what happened."""
        self.scenario(HITS.replace("[[fact]]", '[[step]]\ndo = "pause"\nseconds = 15\nwhy = "to be killed"\n[[fact]]', 1), child=True)
        p, log = self.process("run")
        self.until(lambda: "swing" in self.record_of_events(), "the blows")
        keeper = [int(x.split()[0]) for x in self.left_behind() if "keeper.py" in Path(f"/proc/{x.split()[0]}/cmdline").read_text()]
        self.assertEqual(len(keeper), 1)
        os.kill(keeper[0], signal.SIGKILL)
        self.assertEqual(p.wait(20), 3, log.read_text())
        self.assertIn("the process that holds the server ended", self.result()["message"])

    def test_what_a_server_leaves_behind_is_ended(self):
        r, said = self.lab(HITS, child=True)
        self.assertEqual(r["verdict"], "PASS", said)  # tearDown looks for the process

    def test_a_fault_is_a_fact_of_every_scenario(self):
        r, said = self.lab(HITS, "--once", fault="native")
        self.assertEqual(r["verdict"], "FAIL", said)
        self.assertIn("faulted (0xC0000005)", r["message"])
        self.scenario(HITS.replace("limit_s = 20", 'limit_s = 20\nfaults = "this lab makes one"'), fault="native")
        self.assertEqual(self.pipe("run", "--once")[0], 0)

    def test_a_mods_exception_is_a_fault_without_an_agent_too(self):
        r, said = self.lab(plain(), "--once", fault="mod")
        self.assertEqual(r["verdict"], "FAIL", said)
        self.assertIn("lab: threw in OnTick", r["message"])

    def test_a_mod_that_does_not_load(self):
        r, said = self.lab(HITS, without_mod="lab-agent")
        self.assertEqual(r["verdict"], "BROKEN", said)
        self.assertIn("a member that is not there", r["message"])

    def test_mods_that_nobody_can_name(self):
        """What is loaded has to be known: Kiln's line without the names, and a mod that no one asked for."""
        for order, words in ((False, "does not say which mods are loaded"), ("lab-agent, stranger", "stranger")):
            with self.subTest(order):
                r, said = self.lab(HITS, order=order)
                self.assertEqual(r["verdict"], "INFRA", said)
                self.assertIn(words, r["message"])
                shutil.rmtree(self.runs)

    def test_a_silent_agent(self):
        r, said = self.lab(HITS, silent=True)
        self.assertEqual(r["verdict"], "BROKEN", said)
        self.assertIn("writes no events", r["message"])

    def test_a_row_that_is_off(self):
        r, said = self.lab(HITS, row_off="kiln.labbot")
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("switched off", r["message"])

    def test_a_step_that_cannot_be_done(self):
        r, said = self.lab(HITS.replace("Animal_Test_Dummy", "Wrong_Template"))
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("step 1 (spawn)", r["message"])

    def test_a_slow_server(self):
        steady = HITS.replace("limit_s = 20", 'limit_s = 20\nneeds = ["steady"]').replace(
            "[[fact]]", '[[step]]\ndo = "pause"\nseconds = 5.5\nwhy = "steps are counted"\n[[fact]]', 1)
        r, said = self.lab(steady, rate=40)
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("40", r["message"])
        self.assertAlmostEqual(r["health"]["steps_per_s"], 40, delta=2)

    # ---- without an agent ----
    def test_labbot_test_alone(self):
        r, said = self.lab(HITS.split("[[step]]")[0].replace("lab-agent", "labbot-test") + '''
[[step]]
who = "A"
do = "give"
item = "Consumable_Bandage_T1"
count = 2
[[step]]
who = "A"
do = "inventory"
as = "bag"
[[step]]
who = "A"
do = "command"
line = "lab hello"
until = { line = "SAID", within_s = 5 }
[[step]]
who = "A"
do = "leave"
until = { event = "bot.left", within_s = 5 }
[[fact]]
id = "it has two bandages"
expect = "item_count(bag, \\"Consumable_Bandage_T1\\") == 2 and said(\\"lab hello\\") == 1 and count(\\"bot.left\\", \\"who == 'A'\\") == 1"
''')
        self.assertEqual(r["verdict"], "PASS", said)

    def test_who_may_run_an_admin_command(self):
        """The rights come from the user groups in the server's settings. Without any the game lets everybody in as a guest."""
        text = HITS.split("[[step]]")[0].replace("lab-agent", "labbot-test") + '''
[[step]]
who = "A"
do = "command"
line = "admin hello"
until = { line = "SAID", within_s = 5 }
[[fact]]
id = "it ran"
expect = 'said("admin hello") == 1'
'''
        r, said = self.lab(text)
        self.assertEqual(r["verdict"], "PASS", said)
        _, said = self.lab(re.sub(r'(kind\s*= "bot")', r'\1\ngroup = "least"', text))
        self.assertRegex(said, r"BROKEN .*A may not run /admin hello: its group is 'least'")

    def test_control_peer_matches_player_and_villager_graph_hashes(self):
        """A server with merged player/villager graphs accepts the lab peer when HELLO carries status.json's hashes."""
        text = HITS.split("[[step]]")[0].replace("lab-agent", "labbot-test") + '''
[[step]]
who = "A"
do = "command"
line = "lab hello"
until = { line = "SAID", within_s = 5 }
[[fact]]
id = "it ran"
expect = 'said("lab hello") == 1'
'''
        r, said = self.lab(text, playeranim={"hash": "a1b2c3d4e5f60718", "villager": "1807f6e5d4c3b2a1"})
        self.assertEqual(r["verdict"], "PASS", said)


if __name__ == "__main__":
    unittest.main()
