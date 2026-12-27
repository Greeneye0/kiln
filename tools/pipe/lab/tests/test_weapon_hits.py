# SPDX-License-Identifier: MIT
"""gate-weapon-hits, the scenario that guards the releases, on the stand-in server: red for each way in which a listener costs hits, and
never red when the bot or the lab's own mod did not do its part."""
import json
import re
import unittest

import world

HOME = "labs/gate-weapon-hits"


CASES = {  # what goes wrong on the server: (the verdict, words of its message, whether the controls hold)
    "healthy": ({}, "PASS", "7 facts hold", True),
    "hits-are-lost": (dict(listener="loses", rate=90), "FAIL", "0 hits of 2 blows, 2 heard by the mod", True),
    "the-mod-hears-none": (dict(listener="nothing"), "FAIL", "2 hits of 2 blows, 0 heard by the mod", True),
    "one-hit-is-lost": (dict(listener="once", rate=90), "FAIL", "1 hits of 2 blows", True),
    "one-hit-is-lost-without-a-listener-too": (dict(listener="both"), "PASS", "7 facts hold", True),
    "half-the-hits-are-lost": (dict(listener="half", rate=90), "FAIL", "1 hits of 2 blows", True),
    # a slow server can take a hit away, never all of them and never give one
    "healthy-on-a-slow-server": (dict(rate=30), "PASS", "7 facts hold", True),
    "one-hit-is-lost-on-a-slow-server": (dict(listener="once", rate=30), "PASS", "7 facts hold", True),
    "half-the-hits-are-lost-on-a-slow-server": (dict(listener="half", rate=30), "UNSURE", "and below 54 a blow can pass its target", True),
    "hits-are-lost-on-a-slow-server": (dict(listener="loses", rate=30), "FAIL", "0 hits of 2 blows, 2 heard by the mod, none when it struck again", True),
    "the-mod-hears-none-on-a-slow-server": (dict(listener="nothing", rate=30), "FAIL", "2 hits of 2 blows, 0 heard by the mod", True),
    "the-bot-never-strikes": (dict(never=True), "UNSURE", "a control does not hold", False),
    "it-strikes-only-without-a-listener": (dict(listener="sits"), "UNSURE", "the game began 0 of 2 blows (the bot sits)", True),
    "something-is-in-the-way": (dict(in_the_way=True), "UNSURE", "sword: 0 hits of 2 blows, 2 on something else, none when it struck again", False),
    "the-first-creature-does-not-fight": (dict(lazy=True), "PASS", "7 facts hold", True),
    "the-mod-does-not-answer": (dict(listener="dead"), "UNSURE", "hit-listener.listening came 0 times", None),
    "no-mod-has-the-command": (dict(without_command=True), "BROKEN", "no mod of this lab has the command /listen", None),
}


class WeaponHits(world.Running):
    def test_each_way_it_can_go(self):
        """All cases in one run, side by side: each is the scenario under a name of its own, with its own trouble."""
        text = (world.REPO / HOME / "scenario.toml").read_text(encoding="utf-8")
        for x in re.search(r"touches = \[(.*)\]", text)[1].split(","):
            world.put(self.repo / x.strip(' "').replace("/**", "/x.txt"), "x")
        world.put(self.repo / "native/names.cpp", " ".join(f'"{x}"' for x in re.search(r"rows = \[(.*)\]", text)[1].replace('"', "").split(", ")))
        world.put(self.repo / "mods/tests/hit-listener/kiln.mod.json", json.dumps(dict(id="hit-listener", version="1.0.0")))
        world.git(self.repo, "add", "-A")
        # the stand-in strikes in 30 ms, so the waits in vain may be a tenth of what a real server needs
        script = re.sub(r"within_s=(\d+)", lambda m: f"within_s={int(m[1]) / 10:g}", (world.REPO / HOME / "steps.py").read_text(encoding="utf-8"))
        for case, (fake, *_) in CASES.items():
            self.scenario(text.replace('"gate-weapon-hits"', f'"combat.{case}"', 1), script, **fake)
        _, said = self.run_lab("--once")
        got = {r["step"].removeprefix("lab/combat."): r for r in self.found}
        self.assertEqual(set(got), set(CASES))
        for case, (_, verdict, words, controls) in CASES.items():
            with self.subTest(case):
                r = got[case]
                self.assertEqual(r["verdict"], verdict, r["message"])
                self.assertIn(words, r["message"])
                if controls is not None:
                    self.assertEqual(all(c["ok"] is True for c in r["controls"]), controls)
        self.assertEqual([f["ok"] for f in got["hits-are-lost"]["facts"]], [False] * 6 + [True])  # every weapon and the guard, and no fault
        self.assertEqual(got["the-first-creature-does-not-fight"]["health"]["creatures_replaced"], ["alone"])
        self.assertNotIn("creatures_replaced", got["healthy"]["health"])
        again = {case: [x.partition(" at ")[0] for x in r["health"].get("struck_again", [])] for case, r in got.items()}
        self.assertEqual({k: v for k, v in again.items() if k in ("healthy", "hits-are-lost", "one-hit-is-lost") and v}, {})
        self.assertEqual(again["one-hit-is-lost-on-a-slow-server"], ["sword beside: 1 of 2 hit"])
        self.assertEqual(again["one-hit-is-lost-without-a-listener-too"], ["sword alone: 1 of 2 hit", "sword beside: 1 of 2 hit"])


if __name__ == "__main__":
    unittest.main()
