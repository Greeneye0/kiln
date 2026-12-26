# SPDX-License-Identifier: MIT
"""Parts: whole or not there, looked at before and after, made once."""
import errno
import json
import os
from pathlib import Path
import shutil
import threading
import time
import unittest
from unittest import mock

import world
from lab import parts, server
from lab.play import Broken, Machine


class Store(world.World):
    def make_parts(self):
        self.said = []
        self.parts = parts.Parts(self.store, self.said.append)
        src = self.tmp / "src"
        world.put(src / "a.exe", "program", 0o755)
        world.put(src / "deep/b.txt", "text")
        os.symlink("deep/b.txt", src / "link")
        self.src = src
        self.part = self.parts.add("game", "1", src)

    def again(self):
        """Another run on this machine: it has hashed nothing yet."""
        return parts.Parts(self.store)

    def test_a_part_is_whole_and_read_only(self):
        self.assertEqual(self.parts.check(self.part), dict(files=3, hashed=0))
        self.assertEqual(self.again().check(self.part)["hashed"], 3)
        self.assertEqual(os.stat(self.part / "a.exe").st_mode & 0o777, 0o555)
        self.assertEqual(os.stat(self.part / "deep/b.txt").st_mode & 0o777, 0o444)
        other = parts.Parts(self.tmp / "store2").add("game", "1", self.src)
        self.assertEqual(other.digest, self.part.digest)

    def damage(self, how, names):
        how()
        for p in (self.parts, self.again()):  # the run that knows the part, and one that comes later
            if self.again().get("game", "1"):
                with self.assertRaises(parts.Damaged) as e:
                    p.check(self.part, "before the start")
                self.assertIn(names, str(e.exception))
                self.assertIn("before the start", str(e.exception))
        self.assertIsNone(self.again().get("game", "1"))  # it is dropped, so the next run makes it new
        self.assertEqual(self.parts.add("game", "1", self.src).digest, self.part.digest)

    def test_an_empty_folder_belongs_to_it(self):
        """Wine's prefix has some that the game needs (Temp, LocalLow). A part that lost them made every real server end while it started."""
        (self.src / "drive/Temp").mkdir(parents=True)
        p = self.parts.add("prefix", "1", self.src)
        self.assertEqual(self.again().check(p), dict(files=4, hashed=4))
        for copy in ((), ("*",)):
            to = self.tmp / f"lab{len(copy)}"
            self.parts.lay(p, to, copy=copy)
            self.assertTrue((to / "drive/Temp").is_dir())
            world.put(to / "drive/Temp/x", "written by the server")  # into the lab's own folder, not the part's
        self.again().check(p)
        self.assertNotEqual(p.digest, self.part.digest)  # else a part without it would pass for this one
        world.put(p / "drive/Temp/x", "")
        with self.assertRaises(parts.Damaged) as e:
            self.again().check(p)
        self.assertIn("drive/Temp/x is new in it", str(e.exception))
        p = self.parts.add("prefix", "1", self.src)
        os.rmdir(p / "drive/Temp")
        world.put(p / "drive/Temp", "a file now")
        with self.assertRaises(parts.Damaged) as e:
            self.again().check(p)
        self.assertIn("drive/Temp was a folder and is a file", str(e.exception))

    def test_a_prefix_is_not_copied_whole(self):
        """Wine's own libraries are over a GB. What a lab may write is its own all the same."""
        big, small = "x" * 70000, "small"
        for rel, text in (("drive_c/windows/system32/kernel32.dll", big), ("drive_c/windows/win.ini", small), ("drive_c/users/steamuser/big.dat", big), ("system.reg", big)):
            world.put(self.tmp / "pfx" / rel, text)
        p, lab = self.parts.add("prefix", "1", self.tmp / "pfx"), self.tmp / "lab"
        self.parts.lay(p, lab, copy=server.written_in_prefix)
        links = {rel for rel in p.manifest["files"] if (lab / rel).is_file() and os.path.samefile(lab / rel, p / rel)}
        self.assertEqual(links, {"drive_c/windows/system32/kernel32.dll"})
        for rel in ("drive_c/windows/win.ini", "drive_c/users/steamuser/big.dat", "system.reg"):
            world.put(lab / rel, "written by the server")
        self.again().check(p)

    def test_a_changed_byte(self):
        def change():
            os.chmod(self.part / "a.exe", 0o755)
            (self.part / "a.exe").write_text("Program")
        self.damage(change, "a.exe has changed")

    def test_a_changed_byte_with_the_old_time(self):
        """Size and time are as before: only the inode's own look or the whole hash of a new run sees it."""
        f = self.part / "a.exe"
        was = os.stat(f)
        os.chmod(f, 0o755)
        with open(f, "r+b") as x:
            x.write(b"P")
        os.utime(f, ns=(was.st_atime_ns, was.st_mtime_ns))
        with self.assertRaises(parts.Damaged):
            self.again().check(self.part)

    def test_gone_new_and_another_link(self):
        for how, names in ((lambda: os.unlink(self.part / "deep/b.txt"), "deep/b.txt is gone"), (lambda: world.put(self.part / "deep/new", ""), "deep/new is new"),
                           (lambda: (os.unlink(self.part / "link"), os.symlink("a.exe", self.part / "link")), "link is another link")):
            with self.subTest(names):
                self.damage(how, names)
                self.part = self.parts.get("game", "1")

    def test_a_write_through_a_link(self):
        lab = self.tmp / "lab"
        self.parts.lay(self.part, lab, copy=["*.txt"])
        os.chmod(lab / "deep/b.txt", 0o644)
        (lab / "deep/b.txt").write_text("the lab's own copy")
        self.parts.check(self.part)
        os.chmod(lab / "a.exe", 0o755)
        (lab / "a.exe").write_text("written through")
        with self.assertRaises(parts.Damaged) as e:
            self.parts.check(self.part, "after the stop")
        self.assertIn("a.exe", str(e.exception))

    def test_two_parts_with_one_file(self):
        self.parts.add("runtime", "1", self.src)
        self.parts.lay(self.part, self.tmp / "lab")
        with self.assertRaises(Broken):
            self.parts.lay(self.parts.get("runtime", "1"), self.tmp / "lab")

    def test_two_that_need_one_part_make_it_once(self):
        made, got = [], []

        def make(folder):
            made.append(1)
            time.sleep(0.2)
            world.put(folder / "x", "x")
        ts = [threading.Thread(target=lambda: got.append(self.again().made("world", "w", make))) for _ in range(4)]
        for t in ts:
            t.start()
        for t in ts:
            t.join()
        self.assertEqual((len(made), len({p.digest for p in got}), len(got)), (1, 1, 4))

    def test_a_full_disk_says_so_and_leaves_nothing(self):
        with mock.patch.object(parts.shutil, "copytree", side_effect=OSError(errno.ENOSPC, "No space left on device")):
            with self.assertRaises(Machine) as e:
                self.parts.add("game", "2", self.src)
        self.assertIn("full", str(e.exception))
        self.assertIsNone(self.parts.get("game", "2"))
        self.assertEqual(list((self.games / "part/.tmp").iterdir()), [])

    def test_a_make_that_fails_leaves_nothing(self):
        def make(folder):
            world.put(folder / "x", "x")
            raise Broken("no")
        with self.assertRaises(Broken):
            self.parts.made("world", "w", make)
        self.assertIsNone(self.parts.get("world", "w"))
        self.assertEqual(list((self.store / "part/.tmp").iterdir()), [])

    def test_names(self):
        for kind, key in (("gme", "1"), ("game", "../x"), ("game", ""), ("game", "a/b")):
            with self.assertRaises(Broken):
                self.parts.add(kind, key, self.src)
        with self.assertRaises(Broken):
            self.parts.add("game", "3", self.tmp / "nothing")

    def test_a_manifest_that_was_touched_is_no_part(self):
        m = self.part.home / "MANIFEST.json"
        got = json.loads(m.read_text())
        got["files"]["a.exe"]["sha256"] = "0" * 64
        m.write_text(json.dumps(got))
        self.assertIsNone(self.again().get("game", "1"))
        self.assertEqual(self.parts.add("game", "1", self.src).digest, self.part.digest)

    def test_a_key_stands_for_one_content(self):
        self.assertEqual(self.parts.add("game", "1", self.src).digest, self.part.digest)
        with self.assertRaises(Broken) as e:
            self.parts.add("game", "1", self.src, dict(exe_sha256="1"))
        world.put(self.src / "deep/b.txt", "a new build")
        with self.assertRaises(Broken) as e:  # not the old part, silently
            self.parts.add("game", "1", self.src)
        self.assertIn("game/1 already", str(e.exception))
        self.assertEqual((self.part / "deep/b.txt").read_text(), "text")

    def test_a_mode_that_was_changed_is_put_back(self):
        os.chmod(self.part / "deep/b.txt", 0o666)
        self.parts.check(self.part)
        self.assertEqual(os.stat(self.part / "deep/b.txt").st_mode & 0o777, 0o444)
        self.assertIn("deep/b.txt", self.said[-1])

    def test_a_part_that_was_made_anew_meanwhile(self):
        """A lab's links lead to the files of the old one, so looking at the new one would prove nothing."""
        old = self.again().get("game", "1")
        self.parts.drop(self.part)
        new = self.parts.add("game", "1", self.src)
        with self.assertRaises(Machine) as e:
            self.again().check(old, "after the stop")
        self.assertIn("made anew", str(e.exception))
        self.assertEqual(self.again().check(new)["files"], 3)  # and the new one stays

    def test_what_dead_makers_and_old_runs_left(self):
        left = world.put(self.store / "part/.tmp/0-dead/files/x", "x").parents[1]
        os.utime(left, (1, 1))
        busy = world.put(self.store / "part/.tmp/0-busy/files/x", "x").parents[1]
        hashed = self.parts.add("runtime", "ab" * 12, self.src)
        mod = self.parts.add("labmods", "probe@" + "cd" * 12, self.src)
        named = self.parts.add("runtime", "by-hand", self.src)
        self.assertEqual((left.exists(), busy.exists()), (False, True))
        for p in (hashed, named, self.part):
            os.utime(p.home / "SEEN.json", (1, 1))
        self.parts.tidy()
        self.assertEqual({p.name for p in self.parts.all()}, {"game/1", "runtime/by-hand", mod.name})

    def test_a_folder_as_old_as_the_archive_it_came_from(self):
        """Wine's archive gives its folder a date of last year: that alone makes it no leftover, while somebody works in it."""
        with self.parts.folder() as mine:
            by_hand = world.put(self.store / f"part/.tmp/{os.getpid()}-mods/x", "x").parent   # one without a lock, of somebody who lives
            for d in (mine, by_hand):
                os.utime(d, (1, 1))
            with self.parts.folder():
                self.assertTrue(mine.is_dir() and by_hand.is_dir())

    def test_the_command(self):
        self.assertIn("game/1", self.pipe("part", "list")[1])
        self.assertEqual(self.pipe("part", "add", "wine/w1", self.src, "--fact", "tag=ge")[0], 0)
        self.assertIn("tag=ge", self.pipe("part", "list")[1])
        self.assertEqual(self.pipe("part", "check")[0], 0)
        self.assertEqual(self.pipe("part", "drop", "wine/w1")[0], 0)
        self.assertEqual(self.pipe("part", "check", "wine/w1")[0], 3)
        self.assertEqual(self.pipe("part", "add", "wine")[0], 4)
        shutil.rmtree(self.src)
        self.assertEqual(self.pipe("part", "add", "wine/w2", self.src)[0], 4)


if __name__ == "__main__":
    unittest.main()
