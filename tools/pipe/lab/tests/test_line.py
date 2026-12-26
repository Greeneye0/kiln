# SPDX-License-Identifier: MIT
"""A last release that cannot use what this commit's labs use: a Kiln of another version line, and one that does not know the newest build of the game."""
import json
import os
import tarfile
import unittest
from unittest import mock

import world
from test_mods import DOTNET
from lab import last, parts
from lab.mods import BuildFailed
from lab.play import Broken

OLD_STAMP = "Kiln 0.2.0-dev.7+20251201.7654321"
NEW_STAMP = "Kiln 1.0.0-beta.1+20260101.abcdef1"
THERE_AND_BACK = world.plain("there.and.back", mods=["keeps"]).replace('new = true', 'new = true\nkiln = "last"').replace('[[step]]\ndo = "mark"\nname = "here"', '''
[[step]]
do = "restart"
kiln = "this"
[[step]]
do = "restart"
kiln = "last"''').replace('count("world.running") == 1', 'world(3).revision == 2')
SIDE_BY_SIDE = world.plain("side.by.side").replace('do = "mark"\nname = "here"', 'do = "restart"\nkiln = "last"\nnew = true').replace('count("world.running") == 1', "world(2).revision == 0")


class Line(world.Running):
    def setUp(self):
        super().setUp()
        world.put(self.repo / "VERSION", "1.0.0-beta\n")
        world.put(self.repo / "managed/Kiln.Api/Kiln.Api.csproj", "<Project/>")
        world.put(self.repo / "managed/Kiln.Api/Api.cs", "api of 1.0")
        world.put(self.repo / "labs/mods/keeps/kiln.mod.json", json.dumps(dict(id="keeps", version="1.0.0", apiVersion="1.0")))
        self.last = self.tmp / "last-source"
        world.put(self.last / "VERSION", "0.2.0-dev\n")
        world.put(self.last / "managed/Kiln.Api/Kiln.Api.csproj", "<Project/>")
        world.put(self.last / "managed/Kiln.Api/Api.cs", "api of 0.2")
        world.put(self.last / "mods/tests/keeps/kiln.mod.json", "an older one")
        world.put(self.last / "native/big.cpp", "not needed for a lab mod")
        world.put(self.last / "launcher/node_modules/x/VERSION", "no")

    def archive(self, folder=None):
        """The sources as a release has them: one folder in a .tar.gz."""
        out = self.tmp / "kiln-0.2.0-dev.7-src.tar.gz"
        with tarfile.open(out, "w:gz") as tar:
            tar.add(folder or self.last, "kiln-0.2.0-dev.7")
        return out

    def two(self, *args, now=None, old=None):
        return ("--once", "--runtime", self.kiln("now", NEW_STAMP, **{"api": "1.0", **(now or {})}), "--last", self.kiln("last", OLD_STAMP, **{"api": "0.2", **(old or {})}), *args)

    # ---- its lab mods ----
    def test_the_last_release_gets_lab_mods_of_its_own_line(self):
        self.scenario(THERE_AND_BACK)
        r, said = self.run_lab(*self.two())
        self.assertEqual(r["verdict"], "BROKEN", said)
        self.assertIn("are for Kiln 1.0.0, and the last release is a Kiln 0.2.0, which does not load them: name its source archive with --last-source", r["message"])
        for source in (self.last, self.archive()):
            parts._remove(self.runs)
            r, said = self.run_lab(*self.two("--last-source", source))
            self.assertEqual(r["verdict"], "PASS", said)
            self.assertEqual([x["mods"] for x in r["health"]["starts"]], [["keeps"]] * 3)
            self.assertNotEqual(r["parts"]["labmods/keeps"], r["parts"]["last/labmods/keeps"])
        self.assertEqual((self.last / "mods/tests/keeps/kiln.mod.json").read_text(), "an older one")  # what somebody named is only read

    def test_the_reference_gets_them_too(self):
        self.scenario(world.plain(mods=["keeps"]).replace('count("world.running") == 1', "world(1).revision == 5"))
        r, said = self.run_lab(*self.two())
        self.assertEqual(r["verdict"], "FAIL", said)
        self.assertIn("gave no answer: the lab mods of this commit are for Kiln 1.0.0", r["message"])
        parts._remove(self.runs)
        r, said = self.run_lab(*self.two("--last-source", self.last))
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn("the same does not hold here", r["message"])

    def test_one_line_builds_nothing_twice(self):
        world.put(self.last / "VERSION", "1.0.0-alpha.3\n")
        self.scenario(THERE_AND_BACK)
        r, said = self.run_lab(*self.two("--last-source", self.last, old=dict(api="1.0")))
        self.assertEqual(r["verdict"], "PASS", said)
        self.assertNotIn("last/labmods/keeps", r["parts"])

    def compiled(self):
        """A dotnet that writes down what it was given, and two lab mods, one of which asks for what only this Kiln has."""
        world.put(self.tmp / "bin/dotnet", DOTNET, 0o755)
        env = mock.patch.dict(os.environ, PATH=f"{self.tmp / 'bin'}:{os.environ['PATH']}", FAKE_DOTNET_LOG=str(self.tmp / "log"), PIPE_CORES="2")
        env.start()
        self.addCleanup(env.stop)
        for m, says in (("first", "mod"), ("second", "no C# there")):
            world.put(self.repo / f"mods/tests/{m}/{m.title()}.csproj", '<Project><ProjectReference Include="../../../managed/Kiln.Api/Kiln.Api.csproj" /></Project>')
            world.put(self.repo / f"mods/tests/{m}/Mod.cs", says)
            world.put(self.repo / f"mods/tests/{m}/kiln.mod.json", json.dumps(dict(id=m, apiVersion="1.0")))
        (self.tmp / "for-last").mkdir()
        return last.LastSource(self.archive(), self.tmp / "for-last", self.repo, parts.Parts(self.store), lambda text: None)

    def test_a_lab_mod_is_compiled_against_the_last_release(self):
        x = self.compiled()
        self.assertEqual(sorted(p.relative_to(x.home).as_posix() for p in x.home.rglob("*") if p.is_file()), ["VERSION", "managed/Kiln.Api/Api.cs", "managed/Kiln.Api/Kiln.Api.csproj"])
        got = x.mods({"first": self.repo / "mods/tests/first"})["first"]
        self.assertEqual(json.loads((got / "kiln.mod.json").read_text())["apiVersion"], "0.2")
        made = next((self.store / "part/.build").glob("*/artifacts/obj/Kiln.Api/release/Kiln.Api.dll"))
        self.assertEqual(made.read_text(), "api of 0.2<Project/>")
        with self.assertRaises(BuildFailed) as e:
            x.mods({"second": self.repo / "mods/tests/second"})
        self.assertRegex(str(e.exception), r"the lab mods do not compile for the last release \(0\.2\.0\): mods/tests/second/Mod.cs:3: CS1003")
        world.put(self.tmp / "private/other/Other.csproj", "<Project/>")
        with self.assertRaises(Broken) as e:
            x.mods({"other": self.tmp / "private/other"})
        self.assertIn("only mods of this repository can be compiled", str(e.exception))

    def test_check_compiles_them_before_a_gate(self):
        self.compiled()
        world.put(self.repo / "mods/tests/second/Mod.cs", "good")
        self.scenario(THERE_AND_BACK.replace("keeps", "first"))
        self.scenario(world.plain(mods=["second"]))
        self.assertEqual(self.pipe("check", "--compile", "--last-source", self.last)[0], 0)
        self.assertEqual(sorted(p.name.split("@")[0] for p in (self.store / "part/labmods").iterdir()), ["first", "first", "second", "second"])
        world.put(self.repo / "mods/tests/second/Mod.cs", "only 1.0 has it")  # it compiles for this Kiln only
        only = DOTNET.replace('if "no C#" in s.read_text():', 'if "only 1.0" in s.read_text() and "api of 0.2" in (project.parent / "../../../managed/Kiln.Api/Api.cs").read_text():')
        world.put(self.tmp / "bin/dotnet", only, 0o755)
        code, said = self.pipe("check", "--compile", "--last-source", self.last)
        self.assertEqual(code, 0, said)
        self.assertIn("note: the lab mods do not compile for the last release (0.2.0)", said)
        self.scenario(THERE_AND_BACK.replace("keeps", "second"))  # now a start of the last release needs it
        code, said = self.pipe("check", "--compile", "--last-source", self.last)
        self.assertEqual(code, 4, said)

    def test_what_is_no_source(self):
        self.scenario(THERE_AND_BACK)
        world.put(self.tmp / "text.tar.gz", "no archive")
        (self.tmp / "empty").mkdir()
        for source, code, words in ((self.tmp / "nothing", 4, "there is no such archive or folder"), (self.tmp / "text.tar.gz", 3, "cannot be read"), (self.tmp / "empty", 4, "these are no sources of Kiln")):
            got, said = self.pipe("run", *self.two("--last-source", source))
            self.assertEqual(got, code, said)
            self.assertIn(words, said)

    # ---- its build of the game ----
    def builds(self, *common):
        """The game builds 1000 and 2000. This commit knows both, the last release only `common`."""
        self.parts = parts.Parts(self.store)
        folder = self.tmp / "made/game"
        world.put(folder / "enshrouded_server.kfc", "the data of 2000\n")
        world.put(folder / "fake-game.json", json.dumps(dict(image="2" * 64)))
        new = self.parts.add("game", "2000", folder, dict(exe_sha256="2" * 64))
        for home, known in ((self.repo, ("1000", "2000")), (self.last, common)):
            for n in known:
                world.put(home / f"sigdb/builds/server/{n}.json", json.dumps(dict(sha256=("0" if n == "1000" else "2") * 64, steam_build=int(n))))
        return new

    def played(self, r):
        """The game's hash that each start told."""
        return [x["exe_sha256"][0] for x in r["health"]["starts"]]

    def test_only_the_last_releases_own_world_is_on_a_build_it_knows(self):
        self.builds("1000")
        self.scenario(SIDE_BY_SIDE)
        r, said = self.run_lab(*self.two("--last-source", self.last))
        self.assertEqual((r["verdict"], self.played(r)), ("PASS", ["2", "0"]), said)
        self.assertIn("the last release does not know the game build 2000; the newest that both know is 1000", said)
        self.assertEqual((r["parts"]["game"].split()[0], r["parts"]["last/game"].split()[0]), ("2000", "1000"))

    def test_a_world_that_goes_from_one_to_the_other_stays_on_one_build(self):
        self.builds("1000")
        self.scenario(THERE_AND_BACK)
        r, said = self.run_lab(*self.two("--last-source", self.last))
        self.assertEqual((r["verdict"], self.played(r)), ("PASS", ["0", "0", "0"]), said)

    def test_a_last_release_that_knows_the_build(self):
        self.builds("1000", "2000")
        self.scenario(SIDE_BY_SIDE)
        r, said = self.run_lab(*self.two("--last-source", self.last))
        self.assertEqual((r["verdict"], self.played(r)), ("PASS", ["2", "2"]), said)

    def test_the_reference_is_on_a_build_it_knows(self):
        """This Kiln does not last on the newest build, which only this commit knows. A last release that is idle there would excuse it."""
        self.builds("1000")
        self.scenario(world.plain())
        r, said = self.run_lab(*self.two("--last-source", self.last, now=dict(die=["start", 7])))
        self.assertEqual(r["verdict"], "FAIL", said)
        self.assertIn("on the game build 1000, the newest that it knows) lasts here", r["message"])
        self.assertEqual((r["parts"]["game"].split()[0], r["parts"]["last/game"].split()[0]), ("2000", "1000"))
        parts._remove(self.runs)  # and when the new build does not even start alone, it is not Kiln's fault
        game = self.tmp / "made/game"
        self.parts.drop(self.parts.get("game", "2000"))
        world.put(game / "fake-game.json", json.dumps(dict(image="2" * 64, die=["start", 7])))
        self.parts.add("game", "2000", game, dict(exe_sha256="2" * 64))
        r, said = self.run_lab(*self.two("--last-source", self.last))
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn("Not even the game without Kiln starts here", r["message"])

    def test_a_table_does_not_call_the_old_build_the_new_one(self):
        self.builds("1000")
        self.scenario(THERE_AND_BACK)
        code, said = self.pipe("run", "--game", "1000,2000", *self.two("--last-source", self.last))
        self.assertEqual(code, 3, said)
        self.assertRegex(said, r"there.and.back +PASS +INFRA")
        self.assertIn("the last release does not know the game build 2000: nothing can be said here about that build", said)

    def test_ready_brings_both(self):
        self.builds("1000")
        self.assertRegex(self.pipe("ready", "--last-source", self.archive())[1], r"ready after .*: game/2000, wine/fake-1, prefix/p1, game/1000")
        self.parts.drop(self.parts.get("game", "1000"))
        code, said = self.pipe("ready", "--last-source", self.last)
        self.assertEqual(code, 3, said)
        self.assertIn("does not have the game build 1000", said)
        self.assertIn("pipe lab part give game/1000", said)


if __name__ == "__main__":
    unittest.main()
