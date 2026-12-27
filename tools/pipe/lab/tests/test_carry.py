# SPDX-License-Identifier: MIT
"""A part from one machine to another through a pipe: it comes whole, or nothing of it stays."""
import io
import os
import subprocess
import sys
import tarfile
import unittest

import world
from lab import carry, game, parts
from lab.play import Machine


class Carry(world.World):
    def setUp(self):
        super().setUp()
        self.near = parts.Parts(self.store)

    def given(self, name="game/1000"):
        out = io.BytesIO()
        carry.give(self.near, self.near.get(*name.split("/")), out)
        return out.getvalue()

    def far(self):
        return parts.Parts(self.tmp / "far/store", games=self.tmp / "far/games")

    def take(self, sent):
        return carry.take(self.far(), io.BytesIO(sent), game.Games(self.far()))

    def test_every_kind_of_part_comes_as_it_was(self):
        """Files, programs, links and empty folders."""
        folder = self.tmp / "made/odd"
        world.put(folder / "bin/run", "#!/bin/sh\n", 0o755)
        world.put(folder / "a.txt", "a\n")
        (folder / "empty").mkdir()
        os.symlink("bin/run", folder / "link")
        self.near.add("tools", "odd", folder, dict(stamp="s"))
        for name in ("tools/odd", "game/1000", "wine/fake-1", "prefix/p1"):
            got = self.take(self.given(name))
            self.assertEqual(got.digest, self.near.get(*name.split("/")).digest)
            self.assertEqual(got.facts, {**self.near.get(*name.split("/")).facts, parts.MADE_HERE: "yes"})
            self.far().check(got, whole=True)
            self.assertEqual(self.take(self.given(name)).digest, got.digest)  # it is there already
        self.assertEqual(game.Games(self.far()).current.key, "1000")  # the first build of that machine

    def test_through_two_processes(self):
        env = {**os.environ, "KILN_LAB_GAMES": str(self.tmp / "third"), "PIPE_STORE": str(self.tmp / "third-store")}
        lab = [sys.executable, "-I", str(world.PIPE / "lab"), "part"]
        giver = subprocess.Popen([*lab, "give", "game/1000"], cwd=self.repo, stdout=subprocess.PIPE)
        r = subprocess.run([*lab, "take"], cwd=self.repo, stdin=giver.stdout, env=env, capture_output=True, text=True)
        giver.stdout.close()
        self.assertEqual((giver.wait(), r.returncode, r.stdout), (0, 0, "game/1000\n"), r.stderr)

    def test_the_same_name_with_other_files(self):
        sent = self.given()
        world.put(self.tmp / "other/enshrouded_server.exe", "another\n")
        self.far().add("game", "1000", self.tmp / "other")
        with self.assertRaises(Machine) as e:
            self.take(sent)
        self.assertIn("this machine has a part game/1000 with other files", str(e.exception))

    def test_what_does_not_come_whole_leaves_nothing(self):
        sent = self.given()

        def other(name="", data=None, more="", link=""):
            """The same tar with one file more or changed."""
            out = io.BytesIO()
            with tarfile.open(fileobj=io.BytesIO(sent)) as a, tarfile.open(fileobj=out, mode="w") as b:
                for x in a:
                    body = a.extractfile(x).read()
                    if x.name == name and link:
                        x.type, x.linkname, x.size, body = tarfile.SYMTYPE, link, 0, b""
                    elif x.name == name:
                        body, x.size = data, len(data)
                    b.addfile(x, io.BytesIO(body))
                if more:
                    b.addfile(tarfile.TarInfo(more), io.BytesIO())
            return out.getvalue()
        kfc = "files/enshrouded_server.kfc"
        cases = [("send it again", sent[:len(sent) // 2]), ("send it again", b""), ("has to come from", b"\0" * 20480), ("did not come", other("MANIFEST.json", b"{}")),
                 ("came with 6 bytes and hash", other(kfc, b"other\n")), ("does not name", other(more="files/kiln/x.dll")), ("does not name", other(more="../../out")),
                 ("is no file", other(kfc, link="/etc/passwd"))]
        for want, data in cases:
            with self.subTest(want), self.assertRaises(Machine) as e:
                self.take(data)
            self.assertIn(want, str(e.exception))
            self.assertEqual(list(self.far().all()), [])
            left = self.tmp / "far/games/part/.tmp"
            self.assertEqual(list(left.iterdir()) if left.is_dir() else [], [])


if __name__ == "__main__":
    unittest.main()
