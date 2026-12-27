# SPDX-License-Identifier: MIT
"""Several builds of the game on one machine: which one a lab takes, who fetches"""
import json
import os
import shutil
import subprocess
import sys
import threading
import time
import unittest
from unittest import mock

import world
from lab import game, parts, play, ready
from lab.play import Machine


class Builds(world.Running):
    def setUp(self):
        super().setUp()
        self.parts = parts.Parts(self.store)
        self.have = game.Games(self.parts, lambda text: self.said.append(text))
        self.said = []

    def build(self, n, by_hand=False, age=0):
        """A build of the game that a run brought (or a person), last used `age` seconds ago."""
        folder = shutil.copytree(self.tmp / "made/game", self.tmp / f"made/game-{n}")
        world.put(folder / "enshrouded_server.kfc", f"the data of {n}\n")
        with open(folder / "enshrouded_server.exe", "a") as f:
            f.write(f"\n# {n}\n")
        got = self.parts.add("game", str(n), folder, {"exe_sha256": parts.file_hash(folder / "enshrouded_server.exe"), **({} if by_hand else {parts.MADE_HERE: "yes"})})
        os.utime(got.home / "SEEN.json", (time.time() - age,) * 2)
        return got

    def keys(self):
        return [p.key for p in self.have.all()]

    def steam(self, build, seconds=0):
        """A steamcmd that brings this build, and counts how often it was asked."""
        world.put(self.tmp / "steamcmd", f'''#!/bin/sh
echo asked >>"{self.tmp}/asked"
while [ $# -gt 0 ]; do [ "$1" = +force_install_dir ] && to=$2; shift; done
sleep {seconds}
mkdir -p "$to/steamapps"; cp "{self.tmp}/made/game"/* "$to/"; echo "# {build}" >>"$to/enshrouded_server.exe"
printf '"StateFlags" "4"\\n"buildid" "{build}"\\n' >"$to/steamapps/appmanifest_2278520.acf"
''', 0o755)
        os.environ["STEAMCMD"] = str(self.tmp / "steamcmd")

    def asked(self):
        return len((self.tmp / "asked").read_text().splitlines()) if (self.tmp / "asked").exists() else 0

    # ---- one place ----
    def test_every_store_of_the_machine_finds_the_same_build(self):
        other = parts.Parts(self.tmp / "another-store")
        self.assertEqual(other.get("game", "1000").digest, self.parts.get("game", "1000").digest)
        self.assertEqual([p.name for p in other.all()], ["game/1000"])
        self.assertFalse((self.store / "part/game").exists())
        with mock.patch.dict(os.environ, PIPE_STORE=str(self.tmp / "another-store")):
            self.assertEqual(self.pipe("game", "list")[1].split()[0], "1000")

    def test_two_stores_that_need_it_at_once_fetch_it_once(self):
        self.parts.drop(self.parts.get("game", "1000"))
        self.steam(2000, 0.5)
        got, said = [], []

        def one(store):
            got.append(ready.Maker(self.repo, parts.Parts(self.tmp / store, said.append), said.append).game())
        ts = [threading.Thread(target=one, args=(f"store-{n}",)) for n in range(3)]
        [t.start() for t in ts]
        [t.join() for t in ts]
        self.assertEqual(([p.key for p in got], self.asked()), (["2000"] * 3, 1))
        self.assertTrue(any("waiting for it" in x for x in said), said)
        self.assertEqual(self.have.current.key, "2000")

    def test_a_fetch_that_is_killed(self):
        """Its steamcmd goes too, and the next one that brings a build takes away what it had: up to 8 GB, which may be what the disk lacks."""
        self.parts.drop(self.parts.get("game", "1000"))
        self.steam(2000, 60)
        text = (self.tmp / "steamcmd").read_text()
        world.put(self.tmp / "steamcmd", text.replace("sleep 60\n", f'echo half >"$to/half"\necho $$ >"{self.tmp}/pid"\nsleep 60\n'), 0o755)
        p = subprocess.Popen([sys.executable, "-I", str(world.PIPE / "lab"), "game", "get"], cwd=self.repo, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        self.addCleanup(lambda: p.poll() is None and p.kill())
        self.until(lambda: (self.tmp / "pid").exists(), "steamcmd")
        there = self.games / "part/.tmp"
        self.have.make_room(0)
        self.assertEqual(len(list(there.glob("*/tree/half"))), 1)  # it is at work: nobody touches it
        p.kill()
        p.wait()
        self.until(lambda: self.left_behind() == [], "the end of steamcmd and of what it started")
        self.assertEqual(len(list(there.glob("*/tree/half"))), 1)
        self.have.make_room(0)
        self.assertEqual(list(there.iterdir()), [])

    def test_who_waits_can_be_stopped(self):
        stop = threading.Event()
        with self.parts.lock("game", "to-come"):
            threading.Timer(0.3, stop.set).start()
            with self.assertRaises(play.Stopped):
                ready.Maker(self.repo, parts.Parts(self.store), lambda text: None, stop.is_set).game(build="7")

    # ---- which one ----
    def test_old_and_new(self):
        with self.assertRaises(Machine) as e:
            self.have.named("old")
        self.assertIn("only one build of the game, 1000", str(e.exception))
        self.build(2000), self.build(3000)
        self.assertEqual([self.have.named(x).key for x in ("new", "old", "2000")], ["3000", "2000", "2000"])
        with self.assertRaises(Machine) as e:
            self.have.named("current")
        self.assertIn("it has 3000, 2000, 1000", str(e.exception))
        self.assertEqual(self.pipe("game", "current", "1000"), (0, "game/1000\n"))
        self.assertEqual([self.have.named(x).key for x in ("current", "old")], ["1000", "1000"])
        self.pipe("game", "current", "new")
        self.assertEqual([self.have.named(x).key for x in ("current", "old")], ["3000", "2000"])
        code, said = self.pipe("game", "current", "4000")
        self.assertEqual(code, 3, said)
        self.assertIn("no game build 4000; it has 3000, 2000, 1000", said)

    def test_a_lab_takes_the_build_that_is_named(self):
        self.build(2000)
        self.scenario(world.plain())
        for word, key in (("2000", "2000"), ("old", "1000"), ("new", "2000")):
            with self.subTest(word):
                shutil.rmtree(self.runs, ignore_errors=True)
                r, said = self.run_lab("--game", word)
                self.assertEqual(r["parts"]["game"].split()[0], key, said)

    def test_a_commit_that_does_not_know_the_new_build_keeps_its_own(self):
        new = self.build(2000)
        self.have.point(new)
        self.assertEqual(ready.Maker(self.repo, self.parts, print).game().key, "2000")  # nobody knows a build: the one that is current
        world.put(self.repo / "sigdb/builds/server/a.json", json.dumps(dict(sha256="0" * 64, steam_build=1000)))
        self.assertEqual(ready.Maker(self.repo, self.parts, print).game().key, "1000")

    def test_a_build_that_steam_no_longer_has(self):
        self.steam(3000)
        code, said = self.pipe("game", "get", "2000")
        self.assertEqual(code, 3, said)
        self.assertIn("Steam has the game build 3000 now, which is kept, and 2000 is wanted", said)
        self.assertIn("pipe lab part give game/2000", said)
        self.assertEqual(self.keys(), ["3000", "1000"])
        code, said = self.pipe("game", "get", "2000")  # 8 GB are not fetched a second time to learn the same
        self.assertEqual((code, self.asked()), (3, 1), said)
        self.assertIn("does not have the game build 2000", said)

    def test_the_folder_of_another_tool_is_taken_only_when_it_has_the_right_build(self):
        folder = shutil.copytree(self.tmp / "made/game", self.tmp / "installed")
        world.put(folder / "steamapps/appmanifest_2278520.acf", '"StateFlags"\t\t"4"\n"buildid"\t\t"2000"\n')
        self.steam(3000)
        with mock.patch.dict(os.environ, KILN_LAB_GAME=str(folder)):
            self.assertEqual(self.pipe("game", "get", "2000")[0], 0)
            self.assertEqual(self.asked(), 0)
            code, said = self.pipe("game", "get", "3000")
        self.assertEqual((code, self.asked()), (0, 1), said)
        self.assertIn("has the game build 2000, and 3000 is wanted: Steam is asked", said)
        code, said = self.pipe("game", "get", "3000", "--from", folder)
        self.assertEqual(code, 4, said)
        self.assertIn("holds the game build 2000, not 3000", said)

    def test_two_builds_with_the_same_program(self):
        """An update that changes only the game's data: its number tells them apart, not the program's hash."""
        folder = shutil.copytree(self.tmp / "made/game", self.tmp / "installed")
        for n in (2000, 3000):
            world.put(folder / "enshrouded_server.kfc", f"the data of {n}\n")
            world.put(folder / "steamapps/appmanifest_2278520.acf", f'"StateFlags"\t\t"4"\n"buildid"\t\t"{n}"\n')
            self.assertEqual(self.pipe("game", "get", "--from", folder)[1].splitlines()[-1], f"game/{n}")
        self.assertEqual((self.parts.get("game", "3000") / "enshrouded_server.kfc").read_text(), "the data of 3000\n")

    # ---- which stay ----
    def test_an_old_build_goes_when_two_newer_ones_are_here(self):
        day = 2 * 86400
        for n in (2000, 3000, 4000):
            self.build(n, age=day)
            self.have.tidy()
        self.assertEqual(self.keys(), ["4000", "3000", "1000"])  # 1000 was brought by hand
        self.build(5000)
        self.have.point(self.parts.get("game", "3000"))
        self.have.tidy()
        self.assertEqual(self.keys(), ["5000", "4000", "3000", "1000"])  # current stays, however old it is
        self.have.point(self.parts.get("game", "5000"))
        self.have.tidy()
        self.assertEqual(self.keys(), ["5000", "4000", "1000"])
        self.build(2500, age=3600)  # used today: somebody is at work with it
        self.have.tidy()
        self.assertIn("2500", self.keys())

    def test_no_build_goes_while_a_lab_uses_it(self):
        for n in (2000, 3000, 4000):
            self.build(n, age=9 * 86400)
        p = subprocess.Popen([sys.executable, "-I", "-c", f"""
import sys; sys.path.insert(0, {str(world.PIPE)!r})
from lab import game, parts
g = game.Games(parts.Parts({str(self.store)!r}, games={str(self.games)!r}))
print(g.hold(g.named("2000")), flush=True); sys.stdin.read()"""], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
        self.addCleanup(p.stdout.close)
        self.assertEqual(p.stdout.readline(), "True\n")
        os.utime(self.parts.get("game", "2000").home / "SEEN.json", (1, 1))
        self.have.tidy(0)
        self.assertEqual(self.keys(), ["4000", "3000", "2000", "1000"])
        self.assertIn("in use", next(x for x in self.pipe("game", "list")[1].splitlines() if x.startswith("2000")))
        for words in (("game", "drop", "2000"), ("part", "drop", "game/2000")):
            code, said = self.pipe(*words)
            self.assertEqual(code, 3, said)
            self.assertIn("game/2000 stays: a lab on this machine uses it", said)
        p.communicate("")
        self.have.tidy(0)
        self.assertEqual(self.keys(), ["4000", "3000", "1000"])

    def test_a_lab_holds_its_build_until_it_ends(self):
        old, _, _ = self.build(2000, age=9 * 86400), self.build(3000), self.build(4000)
        self.scenario(world.HITS.replace("[[fact]]", '[[step]]\ndo = "pause"\nseconds = 1.5\nwhy = "somebody tidies meanwhile"\n[[fact]]', 1), image=old.facts["exe_sha256"])
        p, log = self.process("run", "--game", "2000")
        self.until(lambda: "swing" in self.record_of_events(), "the blows")
        os.utime(self.parts.get("game", "2000").home / "SEEN.json", (1, 1))
        self.have.tidy()
        self.assertIn("2000", self.keys())
        self.assertEqual(p.wait(20), 0, log.read_text())
        self.have.tidy()
        self.assertNotIn("2000", self.keys())

    def test_a_disk_without_room(self):
        for n in (2000, 3000, 4000):
            self.build(n)
        self.steam(5000)
        disk = [6e9]

        def usage(path):
            return mock.Mock(free=disk[0] + 8e9 * (4 - len(self.keys())))
        with mock.patch.object(game, "GAME_GB", 9.0), mock.patch.object(game, "FREE_GB", 5.0), mock.patch.object(game.shutil, "disk_usage", usage):
            code, said = self.pipe("game", "get", "5000")
            self.assertEqual(code, 0, said)
            self.assertIn("part game/2000: 2 newer builds are here and no lab uses it, dropped", said)  # it was used today, and now there is no room
            disk[0] = -4e9
            code, said = self.pipe("game", "get", "6000")
            self.assertEqual(code, 3, said)
            self.assertIn("a build of the game needs 9 GB and 5 GB beside it", said)
            self.assertIn("Builds here: 5000 (0.0 GB), 4000", said)
        self.assertEqual(self.asked(), 1)  # nothing was begun


if __name__ == "__main__":
    unittest.main()
