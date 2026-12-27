# SPDX-License-Identifier: MIT
"""A new build of the game: what is done with it before labs run on it, in which order, and what is said when it does not work."""
import json
import shutil
import unittest

import world
from lab import parts

BOOTSNAP = """
import argparse, os, pathlib, sys
p = argparse.ArgumentParser()
p.add_argument("op"), p.add_argument("--game"), p.add_argument("--json", action="store_true")
a = p.parse_args()
assert not [k for k in os.environ if k.startswith("KILN_")]
game = pathlib.Path(a.game)
if "broken for the tool" in (game / "enshrouded_server.kfc").read_text():
    sys.exit("bootsnap: this build of the game cannot be read")
to = game / "kiln/data/boot-gamedata" / ("%032x" % len((game / "enshrouded_server.kfc").read_text()))
to.mkdir(parents=True)
(to / "gamedata.bin").write_text("boot data")
"""


class NewBuild(world.Running):
    def setUp(self):
        super().setUp()
        self.parts = parts.Parts(self.store)
        world.put(self.repo / "tools/bootsnap/bootsnap.py", BOOTSNAP)
        self.pipe("game", "current", "1000")

    def folder(self, n, data="", **faults):
        """A folder with a build of the game, as steamcmd leaves it."""
        folder = shutil.copytree(self.tmp / "made/game", self.tmp / f"steam-{n}")
        world.put(folder / "enshrouded_server.kfc", f"the data of {n}\n{data}")
        world.put(folder / "steamapps/appmanifest_2278520.acf", f'"StateFlags"\t\t"4"\n"buildid"\t\t"{n}"\n')
        with open(folder / "enshrouded_server.exe", "a") as f:
            f.write(f"\n# {n}\n")
        world.put(folder / "fake-game.json", json.dumps(dict(image=parts.file_hash(folder / "enshrouded_server.exe"), **faults)))
        return folder

    def have(self, kind):
        return [p.key for p in self.parts.all() if p.kind == kind]

    def save(self):
        return world.put(self.tmp / "saved/world0.ksd", json.dumps(dict(revision=41, note="the owner's", id="00000000-1111-2222-3333-444444444444"))).parent

    def test_everything_once_and_in_its_order(self):
        code, said = self.pipe("world", "make", "town", "--from", self.save())
        self.assertEqual((code, said.splitlines()[-1]), (0, "world/town@1000"), said)
        self.assertEqual(json.loads((self.parts.get("world", "town@1000") / "world0.ksd").read_text())["revision"], 42)  # this build saved it
        self.assertEqual(self.have("world"), ["town@1000"])  # nothing of the folder itself stays
        code, said = self.pipe("game", "new", "2000", "--from", self.folder(2000))
        self.assertEqual(code, 0, said)
        order = ["the game 2000 without Kiln starts and stops: ", "the game's boot data: ", "the world town: ", "ready after ", "--set smoke --game 1000,2000"]
        at = [said.find(x) for x in order]
        self.assertEqual((sorted(at), min(at) >= 0), (at, True), said)
        self.assertEqual(json.loads((self.parts.get("world", "town@2000") / "world0.ksd").read_text()), dict(revision=43, note="the owner's", id="00000000-1111-2222-3333-444444444444"))
        self.assertEqual(json.loads((self.games / "reference/2000.json").read_text())["build"], "2000")
        self.assertEqual(self.pipe("game", "current"), (0, "game/1000\n"))  # it is current when a person says so
        self.assertEqual(self.pipe("world", "list")[1].split(), ["town", "2000,", "1000"])
        kept = {p.name: p.manifest["made"] for p in self.parts.all()}
        code, said = self.pipe("game", "new", "2000")
        self.assertEqual((code, {p.name: p.manifest["made"] for p in self.parts.all()}), (0, kept), said)
        self.assertNotIn("the world town", said)
        self.assertEqual(list(self.runs.glob("try-*")), [])

    def test_a_lab_gets_the_boot_data_and_the_world_of_its_build(self):
        self.pipe("world", "make", "town", "--from", self.save())
        self.pipe("game", "new", "2000", "--from", self.folder(2000, "longer"))
        self.pipe("game", "new", "1000")
        self.assertEqual(len(self.have("snapshot")), 2)
        text = world.plain(world="town")
        self.scenario(text.replace("new = true\n", ""))
        for build, revision in (("1000", 42), ("2000", 43)):
            r, said = self.run_lab("--game", build, "--runtime", self.kiln("k"))
            shutil.rmtree(self.runs)
            self.assertEqual(r["verdict"], "PASS", said)
            self.assertEqual((r["parts"]["world"].split()[0], r["parts"]["snapshot"].split()[0].split("@")[1].split("-")[0]), (f"town@{build}", build))
        world.put(self.repo / "tools/bootsnap/bootsnap.py", BOOTSNAP + "# another\n")  # its boot data may be other data
        r, said = self.run_lab("--game", "2000", "--runtime", self.kiln("k"))
        self.assertNotIn("snapshot", r["parts"], said)

    def test_a_game_that_does_not_start_alone_ends_it_there(self):
        self.pipe("world", "make", "town", "--from", self.save())
        code, said = self.pipe("game", "new", "2000", "--from", self.folder(2000, die=["start", 7]))
        self.assertEqual(code, 3, said)
        self.assertIn("the game 2000 without Kiln does not start and stop here", said)
        self.assertIn("(code 7)", said)
        self.assertTrue(list((self.games / "reference/2000-reference").glob("boot-1/*.log")), said)
        self.assertEqual((self.have("snapshot"), self.have("world")), ([], ["town@1000"]))
        self.assertIn("2000", self.have("game"))  # the build stays: a person wants to look

    def test_a_tool_that_cannot_read_the_new_build(self):
        code, said = self.pipe("game", "new", "2000", "--from", self.folder(2000, "broken for the tool"))
        self.assertEqual(code, 3, said)
        self.assertIn("bootsnap.py ended with code 1: bootsnap: this build of the game cannot be read", said)
        self.assertTrue((self.games / "reference/2000.json").is_file())

    def test_worlds(self):
        self.assertEqual(self.pipe("world", "make", "empty", "--empty")[0], 0)
        self.assertEqual(self.have("world"), ["empty@1000"])
        for want, words in (("there is a world/empty@1000 already", ["empty", "--empty"]), ("there is no world 'town' of an older build than 1000", ["town"]),
                            ("holds no save", ["town", "--from", self.tmp / "nothing"]), ("is no name of a world", ["a@b", "--empty"]), ("either --from", ["a", "--from", "x", "--empty"])):
            with self.subTest(want):
                code, said = self.pipe("world", "make", *words)
                self.assertEqual(code, 4, said)
                self.assertIn(want, said)
        self.scenario(world.plain(world="town").replace("new = true\n", ""))
        r, said = self.run_lab()
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn("this machine has no part world/town@1000. pipe lab world make town --from SAVE", r["message"])


if __name__ == "__main__":
    unittest.main()
