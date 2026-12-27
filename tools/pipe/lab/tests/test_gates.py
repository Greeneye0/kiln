# SPDX-License-Identifier: MIT
"""The gates about starts, saves and storages on the stand-in server: green when nothing is wrong, red for each fault they are there to find, and
never red when the lab's own mod did not do its part."""
import json
import re
import shutil
import unittest
import zipfile

import world

# gate -> case -> (what goes wrong in this Kiln; `last`: in the last release, `both`: in both; the verdict, words of its message)
CASES = {
    "gate-start": {
        "healthy": ({}, "PASS", "4 facts hold"),
        "a-row-is-gone": (dict(row_off="combat.hits"), "FAIL", "combat.hits is unavailable: switched off"),
        "the-last-one-has-no-row-either": (dict(both=dict(row_off="combat.hits")), "PASS", ""),
        "it-is-idle": (dict(idle="no symbol definitions"), "FAIL", 'it says "safe idle: no symbol definitions'),
        "the-game-is-unknown": (dict(unverified=True), "FAIL", 'it says "UNVERIFIED (policy any)"'),
        "the-last-one-does-not-know-the-game": (dict(last=dict(unverified=True)), "UNSURE", 'the last release boots here and tells its capabilities: not as meant: no line "build <hash>: verified"; it says "UNVERIFIED'),
        "an-error-line": (dict(errors=["hook 3 is off at 0x12ab"]), "FAIL", "hook 3 is off at 0x12ab"),
        "both-write-it": (dict(errors=["hook 3 is off at 0x12ab"], last=dict(errors=["hook 4 is off at 0x99"])), "PASS", ""),
        "the-last-one-does-not-boot": (dict(last=dict(idle="too old")), "UNSURE", "a control does not hold"),
    },
    "gate-stop": {
        "healthy": ({}, "PASS", "8 facts hold"),
        "a-save-is-empty": (dict(keeper="back"), "FAIL", "after a kill the chest is as in the last save"),
        "the-save-at-a-stop-is-old": (dict(keeper="late"), "FAIL", "after a stop the chest is as it was"),
        "a-chest-is-empty": (dict(keeper="empty"), "FAIL", "after a kill the chest is as in the last save"),
        "one-item-less": (dict(keeper="crooked"), "FAIL", "after a kill the extra storage is as in the last save"),
        "a-stop-ends-badly": (dict(exit=5), "FAIL", "a server that is asked to stop ends with code 0"),
        "the-mod-cannot": (dict(keeper="fails"), "UNSURE", "there is no room for it"),
    },
    "gate-old-save": {
        "healthy": ({}, "PASS", "6 facts hold"),
        "no-way-back": (dict(keeper="new_form"), "FAIL", "the last release has what this one saved"),
        "the-old-chest-is-empty": (dict(keeper="empty"), "FAIL", "this release has what the last one saved"),
        "an-error-line": (dict(errors=["a chest is unreadable"]), "FAIL", "this release writes no error line about them"),
        "the-last-one-does-not-know-the-game": (dict(last=dict(unverified=True, row_off="kiln.labbot")), "UNSURE", "it is unavailable: switched off. That is the last release"),
    },
    "gate-update": {
        "healthy": ({}, "PASS", "6 facts hold"),
        "the-chest-is-empty": (dict(keeper="empty"), "FAIL", "the chest and the extra storage are as before"),
        "a-file-of-the-last-one-is-in-the-way": (dict(chokes_on="kiln/services/only-last.dll"), "FAIL", "no mod fails beside the files of the last release"),
    },
    "gate-loaders": {
        "healthy": ({}, "PASS", "14 facts hold"),
        "as-33.31": (dict(loaders="crash"), "FAIL", "the server ended by itself (code 5)"),
        "both-crash": (dict(both=dict(loaders="crash")), "INFRA", "does not last here either"),
        "eml-does-nothing": (dict(loaders="eml"), "FAIL", "EML's mod changed the game's data"),
        "shroudforge-does-nothing": (dict(loaders="shroudforge"), "FAIL", "ShroudForge's mod wrote into the running game"),
        "it-is-never-let-in": (dict(loaders="shut"), "FAIL", "ShroudForge's mod wrote into the running game"),
        "it-is-never-let-in-on-a-slow-server": (dict(loaders="shut", rate=30), "UNSURE", "the game never let ShroudForge in at"),
        "one-mistake-ends-all": (dict(loaders="mistake"), "FAIL", "ShroudForge goes on with the other mod"),
        "it-is-called-again": (dict(loaders="again"), "FAIL", "is taken out, once"),
        "a-stop-ends-badly": (dict(exit=5), "FAIL", "the server with the mods stops with code 0"),
        "nothing-is-saved": (dict(loaders="unsaved"), "FAIL", "the next start has the world that it saved"),
        "another-error-line": (dict(errors=["a hook is off"]), "FAIL", "a hook is off"),
        "a-recipe-is-as-before": (dict(loaders="recipe"), "FAIL", "Food_T3_Flat_Bread: seconds: 150, meant 75"),
        "no-quest": (dict(loaders="quest"), "FAIL", "Kiln sees the item, the recipe, the quest"),
        "nobody-counts-the-visit": (dict(loaders="visit"), "FAIL", "Enshwick's script counted the player's visit"),
        "a-fault-in-its-log": (dict(loaders="fault"), "FAIL", "Enshwick runs its six mods without a fault"),
        "the-changes-stay": (dict(loaders="stuck"), "FAIL", "without the mods the game has its own numbers again"),
    },
    "gate-own-mods": {
        "healthy": ({}, "PASS", "6 facts hold"),
        "a-mod-is-missing": (dict(without_mod="second"), "FAIL", "second is not loaded"),
        "it-is-missing-in-both": (dict(both=dict(without_mod="second")), "INFRA", "second is not loaded"),
        "blows-are-lost": (dict(lose=1), "FAIL", "the player's blows land beside them"),
        "as-33.33": (dict(villager="mute"), "FAIL", "request 2 waited 8.1 s and gave no reason (the villager was busy with another action, A1B2 (3))"),
        "it-had-not-to-wait": (dict(villager="once"), "UNSURE", "request 2 came in the middle of another action and waited only 0.2 s"),
        "it-is-refused": (dict(villager="refused"), "FAIL", "request 2 was refused: the action is not declared"),
        "it-is-broken-off": (dict(villager="left"), "FAIL", "request 2 ended as Interrupted"),
        "no-place-for-it": (dict(villager="nowhere"), "UNSURE", "no place holds it"),
        "a-service-is-loud": (dict(errors=["a hook is off"]), "FAIL", "a hook is off"),
    },
    "gate-storage": {
        "healthy": ({}, "PASS", "8 facts hold"),
        "as-33.32": (dict(keeper="forgets"), "FAIL", "what only the first server knew of is set aside there and not lost"),
        "it-is-there-twice": (dict(keeper="doubles"), "FAIL", "is in 2 places"),
        "the-newer-copy-is-ignored": (dict(keeper="old"), "FAIL", "the other server gets what the player's copy has"),
        "nobody-says-so": (dict(keeper="silent"), "FAIL", "the player is told about it"),
        "the-chest-is-empty": (dict(keeper="empty"), "FAIL", "the world of the first server and its chest are as they were"),
    },
}
ALWAYS = {"gate-own-mods": dict(rate=900)}  # how the stand-in is in every case: here a minute of play goes by quickly


class Gates(world.Running):
    def gate(self, name):
        """All cases of one gate in one run, side by side: each is the scenario under a name of its own, with its own trouble."""
        text = (world.REPO / "labs" / name / "scenario.toml").read_text(encoding="utf-8")
        for x in re.search(r"touches = \[(.*)\]", text)[1].split(","):
            world.put(self.repo / x.strip(' "').replace("/**", "/x.txt"), "x")
        rows = re.search(r"rows = \[(.*)\]", text)
        world.put(self.repo / "native/names.cpp", " ".join(f'"{x}"' for x in rows[1].replace('"', "").split(", ")) if rows else "")
        for mod in re.search(r"mods = \[(.*)\]", text)[1].replace('"', "").split(", "):
            if mod and mod != "lab-agent":
                world.put(self.repo / "mods/tests" / mod / "kiln.mod.json", json.dumps(dict(id=mod, version="1.0.0")))
        world.git(self.repo, "add", "-A")
        script = world.REPO / "labs" / name / "steps.py"
        # the stand-in is quick, so what a real server needs seconds for is over in a tenth of that
        def quick(text):
            for pattern in (r"(QUIET_S = )([\d.]+)()$", r"(lab\.until\(.*, )(\d+)(\))$", r"(within_s = )(\d+)( \})$"):
                text = re.sub(pattern, lambda m: f"{m[1]}{float(m[2]) / 10:g}{m[3]}", text, flags=re.M)
            return text
        # and the player's minute has two rounds
        text = re.sub(r"\b(rounds (?:=|>=) |swings\(Ada\) >= )(\d+)", lambda m: f"{m[1]}{int(m[2]) // 10}", text) if name == "gate-own-mods" else text
        script, text = quick(script.read_text(encoding="utf-8")) if script.is_file() else None, quick(text)
        for case, (wrong, *_) in CASES[name].items():
            both, last = wrong.get("both", {}), wrong.get("last", {})
            this = {k: v for k, v in wrong.items() if k not in ("both", "last")}
            folder = self.scenario(text.replace(f'"{name}"', f'"x.{case}"', 1), script, builds=dict(this=this, last=last), **ALWAYS.get(name, {}), **both)
            if (files := world.REPO / "labs" / name / "files").is_dir():
                shutil.copytree(files, folder / "files")
        last = self.kiln("last", "Kiln 0.2.0-fake+20251201.1234567", build="last")
        world.put(last / "kiln/services/only-last.dll", "a service that this Kiln has no more")
        world.put(self.tmp / "ours/kiln/mods/first/kiln.mod.json", json.dumps(dict(id="first", version="1.0.0")))
        with zipfile.ZipFile(self.tmp / "ours/kiln/mods/the-second-1.0.kiln", "w") as z:  # as most of ours come
            z.writestr("kiln.mod.json", json.dumps(dict(id="second", version="1.0.0")))
        also = ["--also", f"own-mods={self.tmp}/ours"] if "own-mods" in text else []
        self.run_lab("--once", "--runtime", self.kiln("this", build="this"), "--last", last, *also)
        got = {r["step"].removeprefix("lab/x."): r for r in self.found}
        self.assertEqual(set(got), set(CASES[name]))
        for case, (_, verdict, words) in CASES[name].items():
            with self.subTest(case):
                self.assertEqual(got[case]["verdict"], verdict, got[case]["message"])
                self.assertIn(words, got[case]["message"])
        return got

    def test_start(self):
        self.gate("gate-start")

    def test_stop(self):
        self.gate("gate-stop")

    def test_old_save(self):
        self.gate("gate-old-save")

    def test_update(self):
        self.gate("gate-update")

    def test_loaders(self):
        self.gate("gate-loaders")

    def test_own_mods(self):
        self.gate("gate-own-mods")

    def test_storage(self):
        self.gate("gate-storage")


if __name__ == "__main__":
    unittest.main()
