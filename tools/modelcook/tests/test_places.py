# SPDX-License-Identifier: MIT
"""Dynamic helper places (cook/places.py and cook/pool.py): two cooks share and yield between pieces, Play takes all
threads but one at normal priority, another game caps background cooks to two places, memory is checked before every
new helper, and a process that dies leaves nothing taken.

    python3 -m unittest discover -s tools/modelcook/tests -p test_places.py -v
"""
import os
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE.parent))

from cook import places, pool  # noqa: E402
from test_mesh_once import Base, MODELS, STEPS  # noqa: E402


class PlacesRules(unittest.TestCase):
    def test_caps_for_background_play_and_other_game(self):
        self.assertEqual(places.cap_for(16, play=False, other_game_busy=False), 8)
        self.assertEqual(places.cap_for(16, play=True, other_game_busy=False), 15)
        self.assertEqual(places.cap_for(16, play=True, other_game_busy=True), 15)
        self.assertEqual(places.cap_for(16, play=False, other_game_busy=True), 2)
        self.assertEqual(places.cap_for(8, play=False, other_game_busy=False), 4)
        self.assertEqual(places.cap_for(8, play=True, other_game_busy=False), 7)
        self.assertEqual(places.cap_for(8, play=False, other_game_busy=True), 2)
        self.assertEqual(places.cap_for(2, play=False, other_game_busy=False), 1)
        self.assertEqual(places.cap_for(2, play=True, other_game_busy=False), 1)
        self.assertEqual(places.cap_for(1, play=True, other_game_busy=False), 1)

    def test_two_cooks_share_and_yield_down_to_fair_share_without_collapsing(self):
        big_mem = lambda: 64 << 30  # noqa: E731
        with tempfile.TemporaryDirectory() as d:
            a = places.Places(folder=d, threads_fn=lambda: 8, free_memory_fn=big_mem, busy_fn=lambda: False)
            try:
                fds_a = a.take_more(8)
                self.assertEqual(len(fds_a), 4, "half of 8 threads in background")
                b = places.Places(folder=d, threads_fn=lambda: 8, free_memory_fn=big_mem, busy_fn=lambda: False)
                try:
                    self.assertEqual(b.take_more(8), [], "all 4 slots taken by A")
                    self.assertEqual(a.active_peers(), 2)
                    b.set_waiting(True)
                    # A yields one at a time down to its fair share (4 // 2 = 2), B grabs each freed slot.
                    fds_b = []
                    for _ in range(2):
                        time.sleep(places.YIELD_GAP + 0.01)
                        self.assertTrue(a.should_yield(fds_a[-1], todo_len=5))
                        a.release_one(fds_a.pop())
                        got = b.take_more(8)
                        self.assertEqual(len(got), 1)
                        fds_b.extend(got)
                    self.assertEqual((len(fds_a), len(fds_b)), (2, 2))
                    # At fair share (2 each), A must NOT yield below 2 even if wait is still set.
                    time.sleep(places.YIELD_GAP + 0.01)
                    self.assertFalse(a.should_yield(fds_a[-1], todo_len=5))
                    b.set_waiting(False)
                finally:
                    b.close()
                # Once B finishes, A can immediately grow back to all 4 slots.
                regained = a.take_more(8)
                self.assertEqual(len(regained), 2)
                self.assertEqual(a.held_count(), 4)
            finally:
                a.close()

    def test_play_lock_expands_cap_and_release_shrinks_it(self):
        big_mem = lambda: 64 << 30  # noqa: E731
        with tempfile.TemporaryDirectory() as d:
            p = places.Places(folder=d, threads_fn=lambda: 8, free_memory_fn=big_mem, busy_fn=lambda: False)
            try:
                fds = p.take_more(10)
                self.assertEqual(len(fds), 4)
                with places.PlayHold(d):
                    self.assertTrue(places.is_play(d))
                    more = p.take_more(10, force_play=True)
                    self.assertEqual(len(more), 3, "expands from 4 to 7 (8 - 1)")
                    fds.extend(more)
                    self.assertEqual(p.held_count(), 7)
                # Play ended: cap returns to 4, so excess places yield back down to 4.
                self.assertFalse(places.is_play(d))
                p._play_at = -1.0
                yielded = 0
                while fds and p.should_yield(fds[-1], todo_len=5):
                    p.release_one(fds.pop())
                    yielded += 1
                self.assertEqual((yielded, p.held_count()), (3, 4))
            finally:
                p.close()

    def test_other_game_busy_caps_background_to_two_places(self):
        big_mem = lambda: 64 << 30  # noqa: E731
        busy = [False]
        with tempfile.TemporaryDirectory() as d:
            p = places.Places(folder=d, threads_fn=lambda: 16, free_memory_fn=big_mem, busy_fn=lambda: busy[0])
            try:
                fds = p.take_more(16)
                self.assertEqual(len(fds), 8)
                busy[0] = True
                yielded = 0
                while fds and p.should_yield(fds[-1], todo_len=10):
                    p.release_one(fds.pop())
                    yielded += 1
                self.assertEqual((yielded, p.held_count()), (6, 2))
                # Play overrides other-game throttling.
                with places.PlayHold(d):
                    more = p.take_more(16, force_play=True)
                    self.assertEqual(len(more), 13)
            finally:
                p.close()

    def test_memory_is_checked_before_each_new_helper(self):
        free = [places.RESERVE + 2 * places.PER_HELPER]
        with tempfile.TemporaryDirectory() as d:
            p = places.Places(folder=d, threads_fn=lambda: 16, free_memory_fn=lambda: free[0], busy_fn=lambda: False)
            try:
                first = p.take_more(8)
                self.assertEqual(len(first), 2)
                # While those 2 are still warming up, no more fit; once free rises, 2 more fit.
                self.assertEqual(p.take_more(8, pending_warmup=2), [])
                free[0] = places.RESERVE + 4 * places.PER_HELPER
                more = p.take_more(8, pending_warmup=2)
                self.assertEqual(len(more), 2)
                self.assertEqual(p.held_count(), 4)
            finally:
                p.close()

    def test_busy_meter_and_parsers_for_linux_and_macos(self):
        # Linux /proc/stat: nice CPU (background cooks at nice 19) is NOT counted as another game.
        samples = iter([
            places._parse_proc_stat_other_busy("cpu  100 0 20 880 0 0 0 0\n"),
            places._parse_proc_stat_other_busy("cpu  100 500 20 1380 0 0 0 0\n"),  # +500 nice, +0 user/sys -> 0% other
            places._parse_proc_stat_other_busy("cpu  700 500 120 1680 0 0 0 0\n"),  # +700 user/sys of 1000 -> 70% other
            places._parse_proc_stat_other_busy("cpu  800 500 120 2580 0 0 0 0\n"),  # +100 user/sys of 1000 -> 10% other
        ])
        m = places.BusyMeter(sample_fn=lambda: next(samples), every=0.0)
        self.assertFalse(m.busy(now=1.0))
        self.assertTrue(m.busy(now=2.0))
        self.assertFalse(m.busy(now=3.0))

        # macOS vm_stat parser.
        vm = (
            "Mach Virtual Memory Statistics: (page size of 16384 bytes)\n"
            "Pages free:                               1000.\n"
            "Pages active:                             5000.\n"
            "Pages inactive:                           2000.\n"
            "Pages purgeable:                           500.\n"
        )
        self.assertEqual(places._parse_vm_stat(vm), 3000 * 16384)
        self.assertIsNone(places._parse_vm_stat(""))

        # Windows low-priority CPU delta helper (excludes background cooks without negative jumps).
        prev_win = {(10, 1000): 500, (20, 1000): 300}
        cur_win = {(10, 1000): 900, (30, 2500): 250, (40, 1500): 999}
        self.assertEqual(places._delta_low_priority(prev_win, 2000, cur_win), 650)

    def test_a_killed_process_gives_all_places_and_play_lock_back(self):
        with tempfile.TemporaryDirectory() as d:
            holder = Path(d) / "holder.py"
            holder.write_text(
                f"import sys, time\n"
                f"sys.path.insert(0, {str(HERE.parent)!r})\n"
                f"from cook import places\n"
                f"play = places.PlayHold({d!r})\n"
                f"p = places.Places(folder={d!r}, threads_fn=lambda: 8, free_memory_fn=lambda: 64 << 30, busy_fn=lambda: False)\n"
                f"fds = p.take_more(4, force_play=True)\n"
                f"p.set_waiting(True)\n"
                f"print(len(fds), flush=True)\n"
                f"time.sleep(600)\n",
                encoding="utf-8",
            )
            proc = subprocess.Popen([sys.executable, "-I", str(holder)], stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
            try:
                line = proc.stdout.readline().strip()
                self.assertEqual(line, "4", proc.stderr.read() if not line else "")
                self.assertTrue(places.is_play(d))
                # All 4 background slots are held while holder is alive.
                probe = places.Places(folder=d, threads_fn=lambda: 8, free_memory_fn=lambda: 64 << 30, busy_fn=lambda: False)
                try:
                    self.assertTrue(probe._someone_waiting_locked())
                    self.assertEqual(probe.active_peers(), 2)
                finally:
                    probe.close()
                proc.kill()
                proc.wait(timeout=10)
            finally:
                if proc.poll() is None:
                    proc.kill()
                    proc.wait(timeout=10)
                if proc.stdout:
                    proc.stdout.close()
                if proc.stderr:
                    proc.stderr.close()

            # Immediately after SIGKILL / TerminateProcess, OS kernel released every lock.
            self.assertFalse(places.is_play(d))
            after = places.Places(folder=d, threads_fn=lambda: 8, free_memory_fn=lambda: 64 << 30, busy_fn=lambda: False)
            try:
                self.assertFalse(after._someone_waiting_locked())
                self.assertEqual(after.active_peers(), 1)
                self.assertEqual(len(after.take_more(4)), 4)
            finally:
                after.close()


class SecondCookGetsPlaces(unittest.TestCase):
    def test_second_farm_does_not_run_alone_when_first_holds_all_places(self):
        with tempfile.TemporaryDirectory() as d:
            work_mod = Path(d) / "sleepwork.py"
            work_mod.write_text(
                "import os, time\n"
                "def work(delay):\n"
                "    def piece(jobs):\n"
                "        for x in jobs:\n"
                "            time.sleep(delay)\n"
                "            yield (x, os.getpid())\n"
                "    return piece\n",
                encoding="utf-8",
            )
            sys.path.insert(0, d)
            try:
                import sleepwork  # noqa: E402

                with mock.patch.object(pool, "threads", return_value=8), \
                        mock.patch.object(pool, "free_memory", return_value=64 << 30), \
                        mock.patch.object(places, "BusyMeter", return_value=mock.Mock(busy=lambda *a, **kw: False)):
                    # First cook starts alone and takes all 4 background places (cap = 8 // 2 = 4).
                    jobs_a = list(range(24))
                    farm_a = pool.start(sleepwork.work, 0.15, jobs_a, 0, 2 << 20, folder=d)
                    self.assertIsNotNone(farm_a)
                    self.assertEqual(farm_a.places.held_count(), 4)
                    # Second cook arrives while all 4 places are taken: starts with 0 helpers, NOT None.
                    jobs_b = list(range(16))
                    farm_b = pool.start(sleepwork.work, 0.12, jobs_b, 0, 2 << 20, folder=d)
                    self.assertIsNotNone(farm_b, "second cook keeps a Farm so it gets places as they free up")
                    self.assertEqual(farm_b.places.held_count(), 0)

                    res_a, res_b = [], []
                    max_b_helpers = [0]

                    def run_farm(farm, jobs, out, track_max=False):
                        try:
                            for n in range(len(jobs)):
                                ans = farm.result(n)
                                if track_max:
                                    max_b_helpers[0] = max(max_b_helpers[0], farm.places.held_count())
                                if ans is None:
                                    time.sleep(0.12)
                                    ans = (jobs[n], os.getpid())
                                out.append(ans)
                        finally:
                            farm.close()

                    t_a = threading.Thread(target=run_farm, args=(farm_a, jobs_a, res_a))
                    t_b = threading.Thread(target=run_farm, args=(farm_b, jobs_b, res_b, True))
                    t_a.start()
                    t_b.start()
                    t_a.join(timeout=60)
                    t_b.join(timeout=60)
                    self.assertFalse(t_a.is_alive() or t_b.is_alive())
                    self.assertEqual([x for x, _ in res_a], jobs_a)
                    self.assertEqual([x for x, _ in res_b], jobs_b)
                    # Second cook acquired helper places mid-step and ran helpers in separate PIDs.
                    self.assertGreaterEqual(max_b_helpers[0], 1, "second cook acquired freed places mid-step")
                    helper_pids_b = {pid for _, pid in res_b if pid != os.getpid()}
                    self.assertTrue(helper_pids_b, f"second cook used helper processes, got {res_b}")
            finally:
                sys.path.remove(d)
                sys.modules.pop("sleepwork", None)

    @unittest.skipUnless(hasattr(os, "nice"), "Unix nice priority check")
    def test_helper_runs_at_normal_priority_at_play_and_lowered_in_background(self):
        with tempfile.TemporaryDirectory() as d:
            work_mod = Path(d) / "nicework.py"
            work_mod.write_text(
                "import os\n"
                "def work(_ctx):\n"
                "    def piece(jobs):\n"
                "        for _ in jobs:\n"
                "            yield os.nice(0)\n"
                "    return piece\n",
                encoding="utf-8",
            )
            sys.path.insert(0, d)
            try:
                import nicework  # noqa: E402

                parent_nice = os.nice(0)
                with mock.patch.object(pool, "threads", return_value=8), \
                        mock.patch.object(pool, "free_memory", return_value=64 << 30), \
                        mock.patch.object(places, "BusyMeter", return_value=mock.Mock(busy=lambda *a, **kw: False)):
                    farm_bg = pool.start(nicework.work, None, [0, 1], 0, 2 << 20, folder=d)
                    try:
                        bg_nice = farm_bg.result(0)
                    finally:
                        farm_bg.close()
                    with places.PlayHold(d):
                        farm_play = pool.start(nicework.work, None, [0, 1], 0, 2 << 20, folder=d)
                        try:
                            play_nice = farm_play.result(0)
                        finally:
                            farm_play.close()
                self.assertEqual(play_nice, parent_nice, "Play helper keeps parent (normal) priority")
                self.assertEqual(bg_nice, 19, "background helper runs at lowest Unix priority (nice 19)")
            finally:
                sys.path.remove(d)
                sys.modules.pop("nicework", None)


class ReviewHardening(unittest.TestCase):
    def test_typedb_from_exe_handles_corrupt_and_readonly_cache_atomically(self):
        import json
        sys.path.insert(0, str(HERE.parents[1] / "kfc"))
        from kfc import refl
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            fake_exe = root / "fake.exe"
            fake_exe.write_bytes(b"fake-exe-payload")
            import hashlib
            h = hashlib.sha256(b"fake-exe-payload").hexdigest()
            sample_dump = {"exe_sha256": h, "image_base": 0x140000000, "count": 1, "types": [{"name": "keen::Foo", "hash": 1, "kind": 0}]}
            # 1. Half-written / corrupt cache file (from another concurrent cook) must not crash TypeDb.from_exe.
            types_dir = root / "out" / "types"
            types_dir.mkdir(parents=True)
            cache_file = types_dir / f"{h[:16]}.json"
            cache_file.write_text("{truncated", encoding="utf-8")
            with mock.patch.dict(os.environ, {"KILN_OUT": str(root / "out")}), \
                    mock.patch.object(refl, "extract", return_value=sample_dump) as ex:
                db = refl.TypeDb.from_exe(fake_exe)
                self.assertEqual(db.get("keen::Foo")["hash"], 1)
                self.assertEqual(ex.call_count, 1)
            # Cache is now valid JSON with matching sha256.
            self.assertEqual(json.loads(cache_file.read_text(encoding="utf-8"))["exe_sha256"], h)
            # 2. Read-only cache dir must fall back cleanly instead of failing the cook.
            ro_out = root / "ro"
            (ro_out / "types").mkdir(parents=True)
            if os.name != "nt":
                os.chmod(ro_out / "types", 0o500)
                try:
                    with mock.patch.dict(os.environ, {"KILN_OUT": str(ro_out)}), \
                            mock.patch.object(refl, "extract", return_value=sample_dump):
                        db = refl.TypeDb.from_exe(fake_exe)
                        self.assertEqual(db.get("keen::Foo")["hash"], 1)
                finally:
                    os.chmod(ro_out / "types", 0o700)

    @unittest.skipIf(os.name == "nt", "Unix fcntl.flock ENOSYS simulation")
    def test_unsupported_locking_on_network_drive_does_not_fake_play_or_wait(self):
        import errno
        import fcntl
        with tempfile.TemporaryDirectory() as d:
            p = places.Places(folder=d, threads_fn=lambda: 8, free_memory_fn=lambda: 64 << 30, busy_fn=lambda: False)
            try:
                (Path(d) / "play").write_bytes(b"")
                (Path(d) / "wait").write_bytes(b"")
                with mock.patch.object(fcntl, "flock", side_effect=OSError(errno.ENOSYS, "Function not implemented")):
                    self.assertFalse(places.is_play(d), "ENOSYS must not look like Play is held")
                    self.assertFalse(p._someone_waiting_locked(), "ENOSYS must not look like someone waits")
            finally:
                p.close()

    def test_play_hold_and_wait_survive_transient_probe_contention(self):
        with tempfile.TemporaryDirectory() as d:
            calls = [0]
            real_lock_sh = places.lock_sh

            def busy_once(fd):
                calls[0] += 1
                if calls[0] in (1, 3):
                    return False
                return real_lock_sh(fd)

            with mock.patch.object(places, "lock_sh", side_effect=busy_once):
                with places.PlayHold(d) as hold:
                    self.assertIsNotNone(hold.fd, "PlayHold must retry past a transient probe lock")
                p = places.Places(folder=d, threads_fn=lambda: 8, free_memory_fn=lambda: 64 << 30, busy_fn=lambda: False)
                try:
                    p.set_waiting(True)
                    self.assertIsNotNone(p._wait_fd, "set_waiting must retry past a transient probe lock")
                finally:
                    p.close()

    def test_should_yield_shrinks_helpers_under_memory_pressure(self):
        free = [places.RESERVE + 4 * places.PER_HELPER]
        with tempfile.TemporaryDirectory() as d:
            p = places.Places(folder=d, threads_fn=lambda: 8, free_memory_fn=lambda: free[0], busy_fn=lambda: False)
            try:
                fds = p.take_more(4)
                self.assertEqual(len(fds), 4)
                free[0] = places.RESERVE // 2
                self.assertTrue(p.should_yield(fds[-1], todo_len=5), "must yield helpers when free memory drops below reserve")
            finally:
                p.close()

    def test_solo_cook_with_memory_for_only_one_helper_does_not_spawn_farm(self):
        with tempfile.TemporaryDirectory() as d:
            with mock.patch.object(pool, "threads", return_value=8), \
                    mock.patch.object(pool, "free_memory", return_value=places.RESERVE + places.PER_HELPER), \
                    mock.patch.object(places, "BusyMeter", return_value=mock.Mock(busy=lambda *a, **kw: False)):
                farm = pool.start(pool.models, (None, None), [0, 1, 2], 0, 2 << 20, folder=d)
                if farm is not None:
                    farm.close()
                self.assertIsNone(farm, "solo cook with room for only 1 helper should run in-process instead of spawning 1 helper")

    def test_active_peers_does_not_reopen_own_peer_lock(self):
        with tempfile.TemporaryDirectory() as d:
            p = places.Places(folder=d, threads_fn=lambda: 8, free_memory_fn=lambda: 64 << 30, busy_fn=lambda: False)
            try:
                opened = []
                real_open = os.open

                def spy_open(path, *a, **kw):
                    opened.append(Path(path).name)
                    return real_open(path, *a, **kw)

                with mock.patch.object(os, "open", side_effect=spy_open):
                    self.assertEqual(p.active_peers(), 1)
                self.assertNotIn("peer0", opened, "must not reopen own peer lock file (unsafe on POSIX/NFS)")
            finally:
                p.close()


class ByteParityAcrossThreads(Base):
    def test_modelcook_is_byte_identical_across_1_2_and_16_threads(self):
        with tempfile.TemporaryDirectory() as d:
            results = {}
            for t_count in (1, 2, 16):
                jobs = 1 if t_count == 1 else 0
                with mock.patch.object(pool, "threads", return_value=t_count), \
                        mock.patch.object(pool, "free_memory", return_value=64 << 30), \
                        mock.patch.object(pool, "WORTH", 0), \
                        mock.patch.dict(os.environ, {places.ENV_DIR: d}):
                    report, files = self.cook(STEPS, jobs=jobs)
                results[t_count] = (report, files)
            self.assertEqual(results[1], results[2])
            self.assertEqual(results[1], results[16])


if __name__ == "__main__":
    unittest.main()
