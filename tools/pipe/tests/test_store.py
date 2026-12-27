# SPDX-License-Identifier: MIT
"""Store, keys, tree, result and journal, each alone."""
import errno
import json
import os
import subprocess
import threading
import time
import unittest
from unittest import mock

from tests.made_up import MadeUp
import formats
import graph
import keys
from formats import PipeError
from store import Store

KEY = "ab" * 32


class TheStore(MadeUp):
    def setUp(self):
        super().setUp()
        self.s = Store(self.store)

    def blob(self, sha):
        return f"{self.store}/blob/{sha[:2]}/{sha}"

    def test_bytes(self):
        sha = self.s.put_bytes(b"hello")
        self.assertEqual(b"hello", self.s.read(sha))
        self.assertEqual(sha, self.s.put_bytes(b"hello"))
        self.assertIsNone(self.s.get("0" * 64))
        self.assertEqual([], os.listdir(f"{self.store}/tmp"))

    def test_a_damaged_blob_is_a_miss(self):
        sha = self.s.put_bytes(b"hello")
        os.chmod(self.blob(sha), 0o644)
        with open(self.blob(sha), "wb") as f:
            f.write(b"jello")
        self.assertIsNone(Store(self.store).get(sha))
        self.assertIsNone(self.s.get(sha))
        self.s.put_bytes(b"hello")
        self.assertEqual(b"hello", self.s.read(sha))

    def test_a_damaged_blob_makes_way_for_a_whole_one(self):
        with open(f"{self.home}/file", "wb") as f:
            f.write(b"hello")
        for put in (lambda s: s.put_bytes(b"hello"), lambda s: s.put_file(f"{self.home}/file")[0]):
            sha = self.s.put_bytes(b"hello")
            os.chmod(self.blob(sha), 0o644)
            with open(self.blob(sha), "r+b") as f:  # of the same size
                f.write(b"j")
            put(Store(self.store))
            self.assertEqual(b"hello", Store(self.store).read(sha))

    def test_a_release_takes_only_what_releases_made(self):
        """The results and object caches of other runs lie beside those of releases, the files are the same."""
        sha = self.s.put_bytes(b"x")
        r = lambda key: formats.new_result(step="x", key=key, verdict="PASS", exit=0, outputs=[{"path": "a", "mode": "644", "sha256": sha, "size": 1}])
        with mock.patch.dict(os.environ, PIPE_TRUST="release"):
            release = Store(self.store)
        self.s.put_result(r("1" * 64))
        release.put_result(r("2" * 64))
        self.assertIsNone(release.result("x", "1" * 64))
        self.assertEqual([1, 1], [len(s.last("x", 5)) for s in (self.s, release)])
        self.assertTrue(release.usable(release.result("x", "2" * 64)))
        self.assertTrue(self.s.usable(self.s.result("x", "2" * 64)), "what a release made is good for everybody")
        self.assertNotEqual(self.s.cache("cc", "sha256:1"), release.cache("cc", "sha256:1"))
        for s in (self.s, release):
            for used in (time.time() - 20 * 86400,):
                os.utime(f"{s.cache('cc', 'sha256:1')}.used", (used, used))
        self.s.trim()
        self.assertEqual([[], []], [os.listdir(f"{s.caches}/cc") for s in (self.s, release)], "both are tidied")
        with mock.patch.dict(os.environ, PIPE_TRUST="yes"), self.assertRaises(PipeError):
            Store(self.store)

    def test_outputs_that_lead_out_of_their_folder(self):
        """A record may come from another machine."""
        sha, link = self.s.put_bytes(b"x"), self.s.put_bytes(b"../..")
        one = lambda path, mode="644", sha256=sha, size=1: {"path": path, "mode": mode, "sha256": sha256, "size": size}
        for outputs in ([one("../out")], [one(f"{self.home}/out")], [one("a//b")], [one("a\0b")], [one("a"), one("a")], [one("a", "link"), one("a/b")],
                        [one("a", size=-1)], [one("a", size=True)], [one("a", "777")], [{"path": "a"}], ["a"], "a"):
            with self.subTest(outputs=outputs):
                self.assertTrue(formats.bad_outputs(outputs))
                with self.assertRaises(PipeError):
                    self.s.lay_out({"outputs": outputs}, f"{self.home}/laid")
        self.assertFalse(os.path.exists(f"{self.home}/laid"))
        self.assertEqual("", formats.bad_outputs([one("a/b"), one("a/c", "link"), one("ab")]))
        for target in (b"../..", b"/etc", b"", b"a\0b"):
            r = formats.new_result(step="x", key=KEY, verdict="PASS", exit=0, outputs=[one("a", "link", self.s.put_bytes(target), len(target))])
            with self.subTest(target=target):
                self.assertFalse(self.s.usable(r))
                self.assertFalse(self.s.lay_out(r, f"{self.home}/links"))
        self.assertEqual([], os.listdir(f"{self.home}/links"))
        self.assertTrue(link)

    def test_results(self):
        a = self.s.put_bytes(b"#!/bin/sh\n")
        out = [{"path": "bin/x", "mode": "755", "sha256": a, "size": 10}, {"path": "y", "mode": "644", "sha256": a, "size": 10},
               {"path": "l", "mode": "link", "sha256": self.s.put_bytes(b"bin/x"), "size": 5}]
        r = formats.new_result(step="a/b", key=KEY, verdict="PASS", exit=0, outputs=out)
        self.s.put_result(r)
        self.assertEqual(r, self.s.result("a/b", KEY))
        self.assertIsNone(self.s.result("a", KEY))
        self.assertTrue(self.s.usable(r))
        to = f"{self.home}/dep"
        self.assertTrue(self.s.lay_out(r, to))
        self.assertEqual((0o555, 0o444), tuple(os.stat(f"{to}/{p}").st_mode & 0o777 for p in ("bin/x", "y")))
        self.assertEqual("bin/x", os.readlink(f"{to}/l"))
        os.unlink(self.blob(a))
        self.assertFalse(self.s.usable(r))
        self.assertFalse(self.s.lay_out(r, f"{self.home}/dep2"))

    def test_a_torn_or_foreign_record_is_a_miss(self):
        self.s.put_result(formats.new_result(step="a", key=KEY, verdict="PASS", exit=0))
        path = f"{self.store}/rec/a/{KEY}.json"
        with open(path, "rb") as f:
            text = f.read()
        for bad in (text[:40], text.replace(b'"schema": 1', b'"schema": 2'), text.replace(b'"step": "a"', b'"step": "b"')):
            self.assertNotEqual(text, bad)
            with open(path, "wb") as f:
                f.write(bad)
            self.assertIsNone(self.s.result("a", KEY))

    def test_another_format_is_refused(self):
        formats.write_atomic(f"{self.store}/format", b"2\n")
        with self.assertRaisesRegex(PipeError, "has format '2', this pipe knows 1"):
            Store(self.store)

    def test_looking_makes_nothing(self):
        s = Store(f"{self.home}/none", create=False)
        self.assertIsNone(s.get("0" * 64))
        self.assertEqual([], s.last("a"))
        self.assertFalse(os.path.exists(f"{self.home}/none"))

    def test_newest_first(self):
        for i, v in enumerate(("PASS", "FAIL", "PASS")):
            self.s.put_result(formats.new_result(step="a", key=f"{i}" * 64, verdict=v, exit=0 if v == "PASS" else 1))
            os.utime(f"{self.store}/rec/a/{str(i) * 64}.json", (1000 + i, 1000 + i))
        self.assertEqual(["2", "1", "0"], [r["key"][0] for r in self.s.last("a", 5)])
        self.assertEqual("0", self.s.last("a", 2, verdict="PASS")[1]["key"][0])

    def test_trim_takes_the_oldest_and_leaves_today(self):
        old = [self.s.put_bytes(bytes([i]) * 1000) for i in range(4)]
        for i, sha in enumerate(old):
            os.utime(self.blob(sha), (1000 + i, 1000))
        new = self.s.put_bytes(b"n" * 1000)
        formats.write_atomic(f"{self.store}/cap", b"0.0000025")  # 2,500 bytes
        self.assertEqual(3000, self.s.trim())
        self.assertEqual([None, None, None], [self.s.get(x) for x in old[:3]])
        self.assertTrue(self.s.get(old[3]) and self.s.get(new))
        formats.write_atomic(f"{self.store}/cap", b"0")
        self.assertTrue(self.s.trim() >= 0 and self.s.get(new))

    def test_trim_on_a_drive_that_gets_full(self):
        """What the last hours of a long night did not use goes too, as far as the cap; what was used just now stays."""
        now, blobs = time.time(), [self.s.put_bytes(bytes([i]) * 1000) for i in range(4)]
        formats.write_atomic(f"{self.store}/cap", b"0.0000015")  # 1,500 bytes
        for sha, hours in zip(blobs, (20, 5, 3, 1)):
            os.utime(self.blob(sha), (now - hours * 3600, 1000))
        with mock.patch("store.free_bytes", return_value=61e9):
            self.assertEqual(0, self.s.trim(), "there is room: a day")
        with mock.patch("store.free_bytes", return_value=59e9):
            self.assertEqual(3000, self.s.trim())
        self.assertEqual([None] * 3, [self.s.get(x) for x in blobs[:3]])
        self.assertTrue(self.s.get(blobs[3]))
        formats.write_atomic(f"{self.store}/cap", b"0")
        with mock.patch("store.free_bytes", return_value=0):
            self.assertEqual(0, self.s.trim(), "used in the last two hours")

    def cache(self, name, image, days, mb):
        path = self.s.cache(name, image)
        os.makedirs(f"{path}/closed")
        for f in (f"{path}/x", f"{path}/closed/y"):
            with open(f, "wb") as out:
                out.write(os.urandom(mb << 19))
        os.chmod(f"{path}/closed", 0o555)
        with open(f"{path}.packed", "w") as f:
            f.write("x\n")
        when = time.time() - days * 86400
        os.utime(f"{path}.used", (when, when))
        return path

    def test_trim_takes_whole_caches(self):
        """The old one always, the others from the one unused for longest while all are too big, today's never."""
        old, second, first, today = (self.cache(n, i, d, 2) for n, i, d in (("a", "1", 15), ("b", "1", 5), ("a", "2", 9), ("a", "3", 0)))
        os.makedirs(f"{self.store}/part/game/1")
        self.s.trim()
        self.assertEqual([False, True, True, True], [os.path.exists(p) for p in (old, second, first, today)])
        self.assertEqual([], [p for p in (f"{old}.packed", f"{old}.used") if os.path.exists(p)])
        with mock.patch("store.CACHE_GB", 0.005):
            self.s.trim()
        self.assertEqual([True, False, True], [os.path.exists(p) for p in (second, first, today)])
        with mock.patch("store.CACHE_GB", 0):
            self.s.trim()
        self.assertEqual([False, True, True], [os.path.exists(p) for p in (second, today, f"{self.store}/part/game/1")])
        self.assertEqual([], os.listdir(f"{self.store}/tmp"))

    def test_trim_sweeps_what_killed_engines_left(self):
        held, old = self.s.try_lock("held"), self.s.try_lock("old")
        os.close(old)
        os.makedirs(f"{self.store}/rec/a")
        for n in ("tmp/1-ab", f"rec/a/{KEY}.json.1.ab.tmp"):
            open(f"{self.store}/{n}", "w").close()
        for folder in ("tmp", "rec/a", "lock"):
            for n in os.listdir(f"{self.store}/{folder}"):
                os.utime(f"{self.store}/{folder}/{n}", (1000, 1000))
        open(f"{self.store}/tmp/2-cd", "w").close()
        self.s.trim()
        self.assertEqual((["2-cd"], []), (os.listdir(f"{self.store}/tmp"), os.listdir(f"{self.store}/rec/a")))
        self.assertIsNone(Store(self.store).try_lock("held"), "a lock that is held stays")
        os.close(held)

    def test_many_engines_make_the_store(self):
        gate, found = threading.Barrier(8), []

        def make():
            gate.wait()
            try:
                Store(f"{self.home}/new")
            except BaseException as e:  # noqa: BLE001
                found.append(e)
        threads = [threading.Thread(target=make) for _ in range(8)]
        [t.start() for t in threads]
        [t.join() for t in threads]
        self.assertEqual([], found)

    def test_many_writers(self):
        def work():
            s = Store(self.store)
            for i in range(60):
                sha = s.put_bytes(b"%d" % (i % 7))
                self.assertIsNotNone(s.get(sha))
                s.put_result(formats.new_result(step="a", key=KEY, verdict="PASS", exit=0, wall_s=float(i)))
                self.assertIsNotNone(s.result("a", KEY))
        found = []

        def guarded():
            try:
                work()
            except BaseException as e:  # noqa: BLE001
                found.append(e)
        threads = [threading.Thread(target=guarded) for _ in range(8)]
        [t.start() for t in threads]
        [t.join() for t in threads]
        self.assertEqual([], found)

    def test_a_lock_is_one_engines(self):
        fd = self.s.try_lock("a", KEY)
        self.assertIsNone(Store(self.store).try_lock("a", KEY))
        os.close(fd)
        fd = Store(self.store).try_lock("a", KEY)
        self.assertIsNotNone(fd)
        os.close(fd)


class TheResult(unittest.TestCase):
    def test_bad_records(self):
        good = formats.new_result(step="a", key=KEY, verdict="PASS", exit=0)
        for change, needle in (({"schema": 2}, "format 2"), ({"extra": 1}, "unknown field extra"), ({"verdict": "GREEN"}, "GREEN"),
                               ({"exit": 1}, "PASS with exit 1"), ({"digest": "0"}, "digest is not"), ({"key": "x"}, "key 'x'"),
                               ({"findings": [{"file": "x"}]}, "finding without a message"), ({"outputs": [{"path": "x"}]}, "output")):
            with self.subTest(change), self.assertRaisesRegex(PipeError, needle):
                formats.check_result({**good, **change})
        with self.assertRaisesRegex(PipeError, "no tries"):
            formats.check_result({k: v for k, v in good.items() if k != "tries"})
        formats.check_result({**good, "facts": [], "controls": []})

    def test_worst(self):
        self.assertEqual("FAIL", formats.worst(["PASS", "INFRA", "FAIL", "BROKEN"]))
        self.assertEqual("PASS", formats.worst([]))


class TheJournal(MadeUp):
    def test_a_torn_line(self):
        path = f"{self.home}/journal.jsonl"
        j = formats.Journal(path)
        j.write("end", step="a", key=KEY, verdict="PASS", wall_s=1.0, message="")
        j.close()
        with open(path, "ab") as f:
            f.write(b'{"schema":1,"t":"2026-')
        j = formats.Journal(path)
        j.write("done", verdict="PASS", exit=0, wall_s=1.0, message="")
        j.close()
        self.assertEqual(["end", "done"], [e["ev"] for e in formats.Journal.read(path)])

    def test_a_disk_that_fills_up_in_the_middle_of_a_line(self):
        j, write = formats.Journal(f"{self.home}/journal.jsonl"), os.write

        def part(fd, data):
            if len(data) <= 40:   # well before the end of the line, however long it is
                raise OSError(errno.ENOSPC, "No space left on device")
            return write(fd, data[:20])
        with mock.patch.object(formats.os, "write", part), self.assertRaises(OSError):
            j.write("done", verdict="FAIL", exit=1, wall_s=1.0, message="")
        j.write("done", verdict="PASS", exit=0, wall_s=1.0, message="")
        j.close()
        self.assertEqual(["PASS"], [e["verdict"] for e in formats.Journal.read(j.path)])

    def test_only_known_lines(self):
        j = formats.Journal(f"{self.home}/journal.jsonl")
        with self.assertRaises(ValueError):
            j.write("finish", step="a")
        with self.assertRaises(ValueError):
            j.write("end", step="a")
        j.close()
        with open(f"{self.home}/journal.jsonl", "w", encoding="utf-8") as f:
            f.write('{"schema":2,"ev":"end"}\n')
        with self.assertRaisesRegex(PipeError, "journal format 2"):
            formats.Journal.read(f"{self.home}/journal.jsonl")


class TheTree(MadeUp):
    def setUp(self):
        super().setUp()
        for n in "ab":
            self.write(f"{n}.txt", f"{n}\n")
        self.write("gone.txt", "gone\n")
        self.write("run/x.sh", "#!/bin/sh\n")
        self.write(".gitignore", "*.log\n")
        self.commit()

    def tree(self):
        t = keys.Tree.of(self.repo)
        self.addCleanup(t.close)
        return t

    def test_clean(self):
        t = self.tree()
        self.assertFalse(t.dirty)
        self.assertEqual(self.git("rev-parse", "HEAD"), t.commit)
        self.assertEqual({"a.txt", "b.txt", "gone.txt", "run/x.sh", ".gitignore"}, set(t.files))
        self.assertEqual("100755", t.files["run/x.sh"][0])

    def test_files_that_git_was_told_not_to_look_at(self):
        before = self.tree()
        self.git("update-index", "--assume-unchanged", "a.txt")
        self.git("update-index", "--skip-worktree", "b.txt", "gone.txt")
        self.write("a.txt", "changed\n")
        self.write("b.txt", "changed too\n")
        os.unlink(f"{self.repo}/gone.txt")  # as a sparse checkout does it
        self.assertEqual("", self.git("status", "--porcelain"))
        t = self.tree()
        self.assertEqual((b"changed\n", b"changed too\n"), (t.read("a.txt"), t.read("b.txt")))
        self.assertEqual(before.files["gone.txt"], t.files["gone.txt"])

    def test_a_persons_own_settings_change_nothing(self):
        with open(f"{self.home}/mine", "w", encoding="ascii") as f:
            f.write("*.txt\n")
        self.write("new.txt", "new\r\n")
        want = self.tree().files
        self.git("config", "core.excludesFile", f"{self.home}/mine")
        self.git("config", "core.autocrlf", "true")
        t = self.tree()
        self.assertEqual(want, t.files)
        t.export(f"{self.home}/view", ["a.txt", "new.txt"])
        with open(f"{self.home}/view/a.txt", "rb") as f:
            self.assertEqual(b"a\n", f.read())

    def test_what_git_makes_of_a_file_is_in_its_row(self):
        plain = self.tree().row("a.txt")
        self.write(".gitattributes", "* text=auto eol=lf\n*.txt eol=crlf\n*.bin filter=lfs\n")
        self.write("x.bin", "x\n")
        t = self.tree()
        self.assertEqual([plain[0], "100644 eol=crlf", plain[2]], t.row("a.txt"))
        self.assertEqual("100755", t.row("run/x.sh")[1], "eol=lf is what a blob holds")
        t.export(f"{self.home}/view", ["a.txt"])
        with open(f"{self.home}/view/a.txt", "rb") as f:
            self.assertEqual(b"a\r\n", f.read())
        with self.assertRaisesRegex(PipeError, "x.bin goes through a git filter"):
            t.row("x.bin")

    def test_links(self):
        os.symlink("../a.txt", f"{self.repo}/run/in")
        os.symlink("../../a.txt", f"{self.repo}/run/out")
        os.symlink("/etc/hostname", f"{self.repo}/far")
        t = self.tree()
        self.assertEqual("120000", t.row("run/in")[1])
        for n in ("run/out", "far"):
            with self.assertRaisesRegex(PipeError, f"{n} is a link to .*, outside the repository"):
                t.row(n)

    def test_a_submodule_counts_with_its_commit(self):
        other = f"{self.home}/other"
        subprocess.run(["git", "clone", "-q", self.repo, other], check=True, capture_output=True)
        self.git("-c", "protocol.file.allow=always", "submodule", "add", "-q", other, "third/x")
        self.commit("a submodule")
        t = self.tree()
        self.assertEqual("160000", t.row("third/x")[1])
        self.assertEqual({"a.txt", "third/x/a.txt", "third/x/run/x.sh"}, {"a.txt", "third/x/a.txt", "third/x/run/x.sh"} & set(t.expand(["a.txt", "third/x"])))
        t.export(f"{self.home}/view", ["third/x"])
        self.assertEqual(0o555, os.stat(f"{self.home}/view/third/x/run/x.sh").st_mode & 0o777)
        self.write("third/x/a.txt", "changed\n")
        with self.assertRaisesRegex(PipeError, "third/x is a submodule with changes that are not committed") as e:
            self.tree().row("third/x")
        self.assertEqual("BROKEN", e.exception.verdict)
        self.git("submodule", "deinit", "-q", "-f", "third/x")
        with self.assertRaisesRegex(PipeError, "git submodule update --init third/x") as e:
            self.tree().inside("third/x")
        self.assertEqual("INFRA", e.exception.verdict)
        self.assertEqual(t.row("third/x"), self.tree().row("third/x"))  # what the store has of it can be taken

    def test_a_submodule_in_a_submodule(self):
        def git(where, *args):
            return subprocess.run(["git", "-C", where, "-c", "protocol.file.allow=always", "-c", "user.name=t", "-c", "user.email=t@t", *args],
                                  check=True, capture_output=True, text=True).stdout.strip()
        inner, outer = f"{self.home}/inner", f"{self.home}/outer"
        for r in (inner, outer):
            git(self.home, "clone", "-q", self.repo, r)
        git(outer, "submodule", "add", "-q", inner, "deep/y")
        git(outer, "commit", "-q", "-m", "a submodule")
        git(self.repo, "submodule", "add", "-q", outer, "third/x")
        self.commit("a submodule with one in it")
        with self.assertRaisesRegex(PipeError, "third/x/deep/y is a submodule and not here: git submodule update --init --recursive third/x") as e:
            self.tree().inside("third/x")
        self.assertEqual("INFRA", e.exception.verdict)
        git(self.repo, "submodule", "update", "-q", "--init", "--recursive")
        t = self.tree()
        files = t.expand(["third/x"])
        self.assertIn("third/x/deep/y/run/x.sh", files)
        self.assertNotIn("third/x/deep/y", files)
        self.assertEqual(sorted(files), sorted(t.export(f"{self.home}/view", ["third/x"])))
        self.assertEqual(0o555, os.stat(f"{self.home}/view/third/x/deep/y/run/x.sh").st_mode & 0o777)
        said = t.submodules(["a.txt", "third/x"])
        self.assertEqual({"third/x": {"commit": git(outer, "rev-parse", "HEAD"), "date": int(git(outer, "show", "-s", "--format=%ct")),
                                      "inside": {"deep/y": git(inner, "rev-parse", "HEAD")}}}, said)
        self.write("third/x/deep/y/a.txt", "changed\n")
        with self.assertRaisesRegex(PipeError, "third/x is a submodule with changes that are not committed"):
            self.tree().row("third/x")

    def test_dirty_with_a_new_file_and_nothing_touched(self):
        before = self.tree()
        self.write("new.txt", "new\n")
        self.write("x.log", "ignored\n")
        self.write("a.txt", "changed\n")
        os.rename(f"{self.repo}/b.txt", f"{self.repo}/c.txt")
        os.unlink(f"{self.repo}/gone.txt")
        self.git("add", "new.txt")  # some of it in the index already, some not
        status = self.git("status", "--porcelain")
        objects = self.git("count-objects")
        with open(f"{self.repo}/.git/index", "rb") as f:
            index = f.read()
        t = self.tree()
        with open(f"{self.repo}/.git/index", "rb") as f:
            self.assertEqual(index, f.read())
        self.assertTrue(t.dirty)
        self.assertEqual({"a.txt", "run/x.sh", ".gitignore", "new.txt", "c.txt"}, set(t.files))
        self.assertEqual(before.files["b.txt"], t.files["c.txt"])
        self.assertNotEqual(before.files["a.txt"], t.files["a.txt"])
        self.assertEqual(b"new\n", t.read("new.txt"))
        self.assertEqual((status, objects), (self.git("status", "--porcelain"), self.git("count-objects")))
        t.export(f"{self.home}/view", ["new.txt", "run/x.sh"])
        self.assertEqual(["new.txt", "run"], sorted(os.listdir(f"{self.home}/view")))
        self.assertEqual(0o555, os.stat(f"{self.home}/view/run/x.sh").st_mode & 0o777)

    def test_a_linked_worktree(self):
        self.git("worktree", "add", "-q", f"{self.home}/second")
        with open(f"{self.home}/second/new.txt", "w", encoding="utf-8") as f:
            f.write("n")
        t = keys.Tree.of(f"{self.home}/second")
        self.addCleanup(t.close)
        self.assertTrue(t.dirty)
        self.assertIn("new.txt", t.files)

    def test_not_a_checkout(self):
        with self.assertRaisesRegex(PipeError, "is not in a git checkout"):
            keys.Tree.of(self.home)


class TheKey(MadeUp):
    STEP = dict(name="a", entry="a", where="", kind="build", run=("run/x.sh", "1"), why="", src=("a.txt", "run/x.sh"), deps=("d",),
                env=("SOME",), inputs=(("rel", ("f",)),))

    def setUp(self):
        super().setUp()
        self.write("a.txt", "a\n")
        self.write("run/x.sh", "#!/bin/sh\n")
        self.commit()
        os.makedirs(f"{self.home}/rel")
        self.fill("one")

    def fill(self, text):
        with open(f"{self.home}/rel/f", "w", encoding="utf-8") as f:
            f.write(text)

    def key(self, dep="0" * 64, some="x", image="i", **change):
        t = keys.Tree.of(self.repo)
        self.addCleanup(t.close)
        folder = keys.Folder("rel", f"{self.home}/rel")
        folder.hash(["f"])
        return keys.material(graph.Step(**{**self.STEP, **change}), t, {"rel": folder}, {"d": dep}, image=image, env={"SOME": some})

    def test_what_changes_it_and_what_does_not(self):
        first = self.key()
        same = {k: self.key(**{k: v}) for k, v in (("cores", 8), ("ram_gb", 9), ("limit_s", 5), ("why", "x"), ("cache", ("c",)))}
        self.assertEqual({first}, set(same.values()))
        other = [self.key(dep="1" * 64), self.key(some="y"), self.key(image="j"), self.key(run=("run/x.sh", "2")), self.key(out=("o",))]
        self.fill("two")
        other.append(self.key())
        self.write("a.txt", "b\n")
        other.append(self.key())
        self.write("run/x.sh", "#!/bin/sh\ntrue\n")
        other.append(self.key())
        os.chmod(f"{self.repo}/a.txt", 0o755)
        other.append(self.key())
        self.assertEqual(9, len({first, *other} - {first}))

    def test_a_commit_message_is_no_input(self):
        first = self.key()
        self.commit("only words")
        self.assertEqual(first, self.key())
        stamped = self.key(stamp=True)
        self.commit("more words")
        self.assertNotEqual(stamped, self.key(stamp=True))

    def test_the_format_is_fixed(self):
        """This key must never change by accident: every stored result would be lost. A wanted change raises KEY_SCHEMA."""
        doc = json.loads(self.key())
        self.assertEqual({"schema", "step", "run", "script", "out", "src", "inputs", "deps", "image", "env", "sha256", "stamp"}, set(doc))
        self.assertEqual(["f", "644", "7692c3ad3540bb803c020b3aee66cd8887123234ea0c6e7143c0add73ff431ed"], doc["inputs"]["rel"][0])
        self.assertEqual(["a.txt", "100644", "78981922613b2afb6025042ff6bd878ac1994e85"], doc["src"][0])
        self.assertEqual('{"a":["ä"],"b":1}'.encode(), formats.canonical({"b": 1, "a": ["ä"]}))

    def test_differences(self):
        old = json.loads(self.key())
        self.write("a.txt", "b\n")
        self.fill("two")
        new = json.loads(self.key(dep="1" * 64, some="y"))
        lines = keys.differences(old, new)
        self.assertEqual(["file a.txt: changed", "rel: f: changed", "output of d: 000000000000 -> 111111111111",
                          "environment SOME: 'x' -> 'y'"], lines)

    def test_an_unsealed_build_counts_only_with_the_programs_it_was_made_with_and_a_sealed_one_everywhere(self):
        tool = f"{self.home}/bin/tool"
        os.makedirs(os.path.dirname(tool))

        def image(text, needs=("tool",), kind="build", seal="none"):
            with open(tool, "w", encoding="ascii") as f:
                f.write(text)
            os.chmod(tool, 0o755)
            keys.programs.cache_clear()
            with mock.patch.dict(os.environ, PATH=os.path.dirname(tool), PIPE_SEAL=seal):
                return keys.image_of(graph.Step(**{**self.STEP, "kind": kind, "needs": needs}), "box")
        first = image("1")
        self.assertRegex(first, "^unsealed:box:[0-9a-f]{12}$")
        self.assertNotEqual(first, image("22"))
        self.assertEqual(image("1", needs=()), image("22", needs=()))
        self.assertEqual("unsealed", image("1", kind="check"))
        self.assertRegex(image("1", seal="auto"), "^[0-9a-f]{64}$")
        self.assertEqual(image("1", seal="auto"), image("22", seal="auto"))
        self.assertEqual("unsealed", image("1", kind="check", seal="auto"))
        with mock.patch.object(keys, "PACKAGES", (f"{self.home}/status",)):
            seen = []
            for text in ("a package\n", "a package\nand another\n"):
                with open(f"{self.home}/status", "w", encoding="ascii") as f:
                    f.write(text)
                seen.append([image("1", needs=(), seal=s) for s in ("none", "test")])
            self.assertNotEqual(seen[0][0], seen[1][0], "somebody installed a package")
            self.assertEqual(seen[0][1], seen[1][1], "no step of the engine's tests uses one")

    def test_a_link_that_leads_out_of_the_folder(self):
        os.symlink("/etc/hostname", f"{self.home}/rel/far")
        with self.assertRaisesRegex(PipeError, "far is a link that leads out of the folder"):
            keys.Folder("rel", f"{self.home}/rel").hash(["far"])

    def test_a_folder_that_changes_while_it_is_read(self):
        folder = keys.Folder("rel", f"{self.home}/rel")
        time.sleep(0.01)
        self.fill("three")
        with self.assertRaisesRegex(PipeError, "changed while it was read"):
            folder.hash(["f"])


if __name__ == "__main__":
    unittest.main()
