# SPDX-License-Identifier: MIT
"""Compiled clip cooker integration (`anicook/native.py`): fallback when the helper is missing, replaced,
failing, prints non-protocol output, or hangs; per-job fallback for unsupported clips (CUBICSPLINE, STEP,
rootMotion, "from", .gltf); and byte-for-byte parity when `KILN_COOK_CLIPS` points to a real `kiln` binary.

    python3 -m unittest discover -s tools/animcook/tests -p test_native.py -v
"""
import contextlib
import io
import json
import os
import shutil
import stat
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
sys.path[:0] = [str(ROOT), str(ROOT / "samples"), str(ROOT.parent / "kfc"), str(ROOT.parent / "modelcook")]

import make_golem  # noqa: E402
from anicook import clips as C, native as N, recipe as R  # noqa: E402
from kfc.refl import TypeDb  # noqa: E402

TYPES = TypeDb.load(ROOT / "types" / "anim-types.json")

# Covers LINEAR clips, CUBICSPLINE (Slam), STEP (Fall), rootMotion (Step), events, custom tolerance, and "from"
MIXED_CLIPS = {
    "idle": {"animation": "Idle", "loop": True},
    "walk": {"animation": "WalkF", "loop": True},
    "slam": {"animation": "Slam"},
    "fall": {"animation": "Fall"},
    "step_rm": {"animation": "Step", "rootMotion": True},
    "step_seam": {"animation": "Step", "loop": True},
    "right": {"animation": "WalkR", "tolerance": {"rotation": 0.002}},
    "events": {"animation": "Flinch", "events": [{"at": 0.25, "noise": 8}]},
    "quick": {"from": "walk", "speed": 2.0},
    "back": {"from": "step_rm", "reverse": True},
}
RETARGET_CLIPS = {
    "r_idle": {"animation": "Idle", "loop": True},
    "r_walk": {"animation": "WalkF"},
    "r_slam": {"animation": "Slam"},
}


def make_recipe(gltf="golem.glb"):
    return {
        "format": 1,
        "tool": "animcook",
        "out": "cooked",
        "mod": "native-test",
        "steps": [
            {"op": "skeleton", "name": "golem", "gltf": gltf},
            {"op": "clips", "skeleton": "golem", "gltf": gltf, "clips": MIXED_CLIPS},
            {"op": "clips", "skeleton": "golem", "gltf": gltf, "retarget": True, "clips": RETARGET_CLIPS},
        ],
    }


def snapshot(mod):
    return {f.relative_to(mod).as_posix(): f.read_bytes() for f in sorted(mod.rglob("*")) if f.is_file()}


class NativeFallbackTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.root = Path(cls.tmp.name)
        cls.glb = cls.root / "golem.glb"
        make_golem.write(cls.glb)
        cls.gltf = cls.root / "golem.gltf"
        make_golem.write(cls.gltf, as_gltf=True)
        # Reference pure-Python output (KILN_COOK_JOBS=1, no KILN_COOK_CLIPS)
        cls.ref_report, cls.ref_files = cls._cook_with_env({"KILN_COOK_JOBS": "1", "KILN_COOK_CLIPS": ""})

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def setUp(self):
        N._DISABLED.clear()

    @classmethod
    def _mod_dir(cls, gltf="golem.glb"):
        d = cls.root / "mod"
        shutil.rmtree(d, ignore_errors=True)
        (d / "assets").mkdir(parents=True)
        (d / "kiln.mod.json").write_text(json.dumps({"id": "native-test", "version": "1.0.0", "side": "both", "clients": "mod"}))
        shutil.copy(cls.glb if gltf.endswith(".glb") else cls.gltf, d / "assets" / gltf)
        r = d / "assets" / "cook.json"
        r.write_text(json.dumps(make_recipe(gltf), indent=1))
        return r, d

    @classmethod
    def _cook_with_env(cls, env_patch, gltf="golem.glb"):
        r, mod = cls._mod_dir(gltf=gltf)
        with mock.patch.dict(os.environ, env_patch), contextlib.redirect_stdout(io.StringIO()):
            rep = R.Run(r, TYPES).run(update_manifest=True)
        assert rep["ok"], json.dumps(rep, indent=1)[:2000]
        return rep, snapshot(mod)

    def _write_fake_exe(self, name, body):
        p = self.root / name
        if os.name == "nt":
            # On Windows tests we can wrap with a .cmd or skip POSIX shebang tests
            p = self.root / f"{name}.py"
            p.write_text(body, encoding="utf-8")
            return p
        p.write_text(f"#!{sys.executable}\n{body}", encoding="utf-8")
        p.chmod(p.stat().st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)
        return p

    def test_missing_or_unlinked_exe_falls_back_cleanly(self):
        # Missing path (e.g. launcher replaced itself on Linux: path ending with " (deleted)")
        gone = self.root / "kiln-launcher (deleted)"
        err = io.StringIO()
        with contextlib.redirect_stderr(err):
            rep, files = self._cook_with_env({"KILN_COOK_JOBS": "2", "KILN_COOK_CLIPS": str(gone)})
        self.assertEqual(files, self.ref_files)
        self.assertEqual(rep, self.ref_report)
        lines = [ln for ln in err.getvalue().splitlines() if ln.strip()]
        self.assertEqual(len(lines), 1, f"expected one plain fallback line across both steps, got: {lines!r}")
        self.assertIn("falling back to Python", lines[0])

    def test_unexecutable_or_popen_oserror_falls_back_cleanly(self):
        exe = self.root / "not-executable"
        exe.write_text("not a binary", encoding="utf-8")
        real_popen = subprocess.Popen

        def fail_native(cmd, *a, **kw):
            if N.ARG in cmd:
                raise OSError("Text file busy")
            return real_popen(cmd, *a, **kw)

        err = io.StringIO()
        with mock.patch.object(N.subprocess, "Popen", side_effect=fail_native), contextlib.redirect_stderr(err):
            rep, files = self._cook_with_env({"KILN_COOK_JOBS": "2", "KILN_COOK_CLIPS": str(exe)})
        self.assertEqual(files, self.ref_files)
        self.assertEqual(rep, self.ref_report)
        self.assertIn("could not start", err.getvalue())

    @unittest.skipIf(os.name == "nt", "shebang fake executable is Unix-only")
    def test_failing_garbage_and_crashing_programs_fall_back_cleanly(self):
        cases = [
            ("exit1", "import sys; sys.exit(1)\n"),
            ("garbage", "import sys; sys.stdout.buffer.write(b'Kiln Launcher help\\n'); sys.stdout.buffer.flush()\n"),
            ("crash_mid", "import os, sys; sys.stdin.buffer.read(); sys.stdout.buffer.write(b'KCR1\\x00'); sys.stdout.buffer.flush(); os._exit(9)\n"),
        ]
        for name, body in cases:
            with self.subTest(name):
                exe = self._write_fake_exe(f"fake_{name}", body)
                err = io.StringIO()
                with contextlib.redirect_stderr(err):
                    rep, files = self._cook_with_env({"KILN_COOK_JOBS": "2", "KILN_COOK_CLIPS": str(exe)})
                self.assertEqual(files, self.ref_files)
                self.assertEqual(rep, self.ref_report)
                self.assertIn("falling back to Python", err.getvalue())

    @unittest.skipIf(os.name == "nt", "shebang fake executable is Unix-only")
    def test_hanging_program_is_killed_and_falls_back(self):
        exe = self._write_fake_exe("fake_hang", "import time; time.sleep(600)\n")
        procs = []
        real_popen = subprocess.Popen

        def spy_popen(*a, **kw):
            p = real_popen(*a, **kw)
            if a and N.ARG in a[0]:
                procs.append(p)
            return p

        err = io.StringIO()
        t0 = time.monotonic()
        with mock.patch.object(N, "STUCK", 1.0), mock.patch.object(N.subprocess, "Popen", side_effect=spy_popen), contextlib.redirect_stderr(err):
            rep, files = self._cook_with_env({"KILN_COOK_JOBS": "2", "KILN_COOK_CLIPS": str(exe)})
        self.assertLess(time.monotonic() - t0, 30.0)
        self.assertEqual(files, self.ref_files)
        self.assertEqual(rep, self.ref_report)
        self.assertIn("did not answer", err.getvalue())
        self.assertEqual(len(procs), 1, "hanging helper must be disabled after first step, not spawned again")
        self.assertEqual(len([ln for ln in err.getvalue().splitlines() if ln.strip()]), 1)
        for p in procs:
            self.assertIsNotNone(p.poll(), "hanging helper must be killed before returning")

    @unittest.skipIf(os.name == "nt", "shebang fake executable is Unix-only")
    def test_stdout_flood_without_reading_stdin_does_not_deadlock(self):
        # Child floods >256 KB of non-protocol stdout without reading stdin while parent sends a >128 KB request:
        # must detect bad header immediately instead of deadlocking until STUCK.
        exe = self._write_fake_exe(
            "fake_flood",
            "import sys; sys.stdout.buffer.write(b'X' * (300 * 1024)); sys.stdout.buffer.flush()\n",
        )
        from anicook.gltfdoc import Doc
        from anicook import skeleton as K
        doc = Doc(self.glb)
        sk = K.from_gltf(doc)
        # Build >128 KB of jobs (larger than Linux 64 KB pipe buffer)
        big_jobs = [(f"Idle_{'a' * 1024}_{i}", False, {}, None) for i in range(160)]
        err = io.StringIO()
        t0 = time.monotonic()
        with mock.patch.dict(os.environ, {"KILN_COOK_CLIPS": str(exe)}), mock.patch.object(N, "STUCK", 3.0), contextlib.redirect_stderr(err):
            farm = N.start(self.glb, doc, sk, None, big_jobs, wanted=2)
            self.assertIsNotNone(farm)
            try:
                got = farm.result(0)
            finally:
                farm.close()
        elapsed = time.monotonic() - t0
        self.assertIsNone(got)
        self.assertLess(elapsed, 2.0, f"deadlocked waiting for STUCK ({elapsed:.2f}s): {err.getvalue()!r}")
        self.assertIn("failed", err.getvalue())

    @unittest.skipIf(os.name == "nt", "shebang fake executable is Unix-only")
    def test_corrupt_huge_length_and_killed_child_fall_back_without_oom(self):
        # Header claims 4 GiB raw clip length then closes: must reject immediately without allocating 4 GiB.
        exe = self._write_fake_exe(
            "fake_huge_len",
            "import sys; sys.stdout.buffer.write(b'KCR1\\x01\\xff\\xff\\xff\\xff'); sys.stdout.buffer.flush()\n",
        )
        err = io.StringIO()
        with contextlib.redirect_stderr(err):
            rep, files = self._cook_with_env({"KILN_COOK_JOBS": "2", "KILN_COOK_CLIPS": str(exe)})
        self.assertEqual(files, self.ref_files)
        self.assertEqual(rep, self.ref_report)
        lines = [ln for ln in err.getvalue().splitlines() if ln.strip()]
        self.assertEqual(len(lines), 1, f"expected 1 warning line across both steps, got {lines!r}")
        self.assertIn("falling back to Python", lines[0])

    @unittest.skipIf(os.name == "nt", "shebang fake executable is Unix-only")
    def test_give_way_close_ends_helper_immediately(self):
        exe = self._write_fake_exe("fake_giveway", "import time; time.sleep(600)\n")
        from anicook.gltfdoc import Doc
        from anicook import skeleton as K
        doc = Doc(self.glb)
        sk = K.from_gltf(doc)
        jobs = [("Idle", True, {}, None)]
        with mock.patch.dict(os.environ, {"KILN_COOK_CLIPS": str(exe)}):
            farm = N.start(self.glb, doc, sk, None, jobs, wanted=2)
            self.assertIsNotNone(farm)
            time.sleep(0.1)
            t0 = time.monotonic()
            farm.close()
            elapsed = time.monotonic() - t0
        self.assertLess(elapsed, 1.5, f"close() waited for child instead of ending it immediately ({elapsed:.2f}s)")
        self.assertIsNotNone(farm.proc.poll(), "helper must be terminated by close()")

    def test_spaces_umlauts_and_cp1252_stderr_safety(self):
        # Path with spaces, umlauts, and non-CP1252 characters must never raise UnicodeEncodeError when logging fallback
        odd_dir = self.root / "Kiln Übung (test) 日本"
        odd_dir.mkdir(exist_ok=True)
        exe = odd_dir / "kiln helper"
        exe.write_text("x", encoding="utf-8")
        real_popen = subprocess.Popen

        def fail_with_unicode(cmd, *a, **kw):
            if N.ARG in cmd:
                raise OSError(f"cannot start {exe}")
            return real_popen(cmd, *a, **kw)

        raw_err = io.BytesIO()
        cp1252_err = io.TextIOWrapper(raw_err, encoding="cp1252", errors="strict")
        with mock.patch.object(N.subprocess, "Popen", side_effect=fail_with_unicode), contextlib.redirect_stderr(cp1252_err):
            rep, files = self._cook_with_env({"KILN_COOK_JOBS": "2", "KILN_COOK_CLIPS": str(exe)})
        cp1252_err.flush()
        self.assertEqual(files, self.ref_files)
        self.assertEqual(rep, self.ref_report)
        text = raw_err.getvalue().decode("cp1252")
        self.assertIn("falling back to Python", text)

    @unittest.skipIf(os.name == "nt", "shebang fake executable is Unix-only")
    def test_all_fallback_protocol_response_produces_identical_cook(self):
        # Valid KCR1 stream answering STATUS_FALLBACK (0) for every job (simulating unsupported clips)
        body = (
            "import struct, sys\n"
            "data = sys.stdin.buffer.read()\n"
            "assert data[:4] == b'KCC1'\n"
            "sys.stdout.buffer.write(b'KCR1' + b'\\x00' * 32)\n"
            "sys.stdout.buffer.flush()\n"
        )
        exe = self._write_fake_exe("fake_fallback", body)
        err = io.StringIO()
        with contextlib.redirect_stderr(err):
            rep, files = self._cook_with_env({"KILN_COOK_JOBS": "2", "KILN_COOK_CLIPS": str(exe)})
        self.assertEqual(files, self.ref_files)
        self.assertEqual(rep, self.ref_report)
        self.assertEqual(err.getvalue(), "")

    def test_gltf_non_glb_skips_native_cleanly(self):
        # .gltf (not .glb) must not spawn the native helper and must produce the same cook via Python
        exe = self.root / "dummy-exe"
        exe.write_text("x", encoding="utf-8")
        real_popen = subprocess.Popen

        def forbid_native(cmd, *a, **kw):
            if N.ARG in cmd:
                raise AssertionError(f"must not spawn native helper for .gltf: {cmd!r}")
            return real_popen(cmd, *a, **kw)

        err = io.StringIO()
        with mock.patch.object(N.subprocess, "Popen", side_effect=forbid_native), contextlib.redirect_stderr(err):
            rep_gltf, files_gltf = self._cook_with_env({"KILN_COOK_JOBS": "2", "KILN_COOK_CLIPS": str(exe)}, gltf="golem.gltf")
            rep_ref, files_ref = self._cook_with_env({"KILN_COOK_JOBS": "1", "KILN_COOK_CLIPS": ""}, gltf="golem.gltf")
        self.assertEqual(err.getvalue(), "")
        self.assertEqual(files_gltf, files_ref)
        self.assertEqual(rep_gltf, rep_ref)

    def test_whole_numbers_mixed_with_floats_match_or_fall_back(self):
        # 1. A Skeleton whose rest quaternion holds a whole number (int, e.g. from a hand-edited .skeleton.json
        # with [1, 1e-8, 1e-8, 0] where Python 3.14 sum([1, 1e-16, 1e-16, 0]) differs from float-only sum)
        # must hand the clip back to Python because Rust only sees f64.
        from anicook.gltfdoc import Doc
        from anicook import skeleton as K
        doc = Doc(self.glb)
        sk = K.from_gltf(doc)
        int_rest = [((0, 1, 0), (1, 1e-8, 1e-8, 0), (1, 1, 1))] + list(sk.rest[1:])
        sk_int = K.Skeleton(sk.names, sk.parents, int_rest, nodes=sk.nodes, guid=sk.guid, source=sk.source)
        exe = self.root / "dummy-whole-exe"
        exe.write_text("x", encoding="utf-8")
        jobs = [("Idle", True, {"rotation": 0, "position": 0.0002, "scale": 1}, None)]
        with mock.patch.dict(os.environ, {"KILN_COOK_CLIPS": str(exe)}):
            self.assertIsNone(N.start(self.glb, doc, sk_int, None, jobs, wanted=2))
            # Huge int (> 2^53) in translation or tolerance also hands back to Python.
            big_rest = [((1 << 60, 0, 0), (0.0, 0.0, 0.0, 1.0), (1, 1, 1))] + list(sk.rest[1:])
            sk_big = K.Skeleton(sk.names, sk.parents, big_rest, nodes=sk.nodes, guid=sk.guid, source=sk.source)
            self.assertIsNone(N.start(self.glb, doc, sk_big, None, jobs, wanted=2))
            self.assertIsNone(N.start(self.glb, doc, sk, None, [("Idle", True, {"rotation": 1 << 60}, None)], wanted=2))
        # 2. Whole numbers (0, 1) in glTF JSON node TRS + whole-number recipe tolerances with a real binary
        # match Python 3.14 byte-for-byte.
        real_bin = os.environ.get("KILN_TEST_COOK_CLIPS", "").strip()
        if real_bin and os.path.isfile(real_bin):
            # Rewrite golem.glb JSON so a node has whole-number ints mixed with floats
            import struct as _st
            raw = self.glb.read_bytes()
            jlen = _st.unpack_from("<I", raw, 12)[0]
            gjson = json.loads(raw[20:20 + jlen].decode("utf-8"))
            gjson["nodes"][0]["translation"] = [0, 1, 0]
            gjson["nodes"][0]["rotation"] = [1, 1e-8, 1e-8, 0]
            gjson["nodes"][0]["scale"] = [1, 1, 1]
            jb = json.dumps(gjson).encode("utf-8")
            jb += b" " * (-len(jb) % 4)
            tail = raw[20 + jlen:]
            p_int = self.root / "golem_ints.glb"
            p_int.write_bytes(_st.pack("<III", 0x46546C67, 2, 12 + 8 + len(jb) + len(tail))
                              + _st.pack("<II", len(jb), 0x4E4F534A) + jb + tail)
            d_int = Doc(p_int)
            s_int = K.from_gltf(d_int)
            int_jobs = [("Idle", True, {"rotation": 0, "position": 0.0002, "scale": 1}, None)]
            with mock.patch.dict(os.environ, {"KILN_COOK_CLIPS": real_bin}):
                farm = N.start(p_int, d_int, s_int, None, int_jobs, wanted=2)
                self.assertIsNotNone(farm)
                try:
                    got = farm.result(0)
                finally:
                    farm.close()
            self.assertIsNotNone(got)
            raw_py, info_py, _, _ = C.make_clip(d_int, "Idle", s_int, None, loop=True, tolerance={"rotation": 0, "position": 0.0002, "scale": 1})
            self.assertEqual(got[0], raw_py)
            self.assertEqual(got[1]["keys"], info_py["keys"])

    def test_real_compiled_binary_when_provided(self):
        """When KILN_TEST_COOK_CLIPS names a built `kiln` binary, prove supported clips come from Rust,
        unsupported ones (Slam/Fall/Step rootMotion) fall back to Python, and every output byte matches Python."""
        real_bin = os.environ.get("KILN_TEST_COOK_CLIPS", "").strip()
        if not real_bin or not os.path.isfile(real_bin):
            self.skipTest("set KILN_TEST_COOK_CLIPS to a built kiln binary to run end-to-end native parity")
        fallback_anims = []
        orig_make_clip = C.make_clip

        def spy_make_clip(doc, anim_name, *a, **kw):
            fallback_anims.append((anim_name, kw.get("root_motion") if "root_motion" in kw else (a[4] if len(a) > 4 else None)))
            return orig_make_clip(doc, anim_name, *a, **kw)

        err = io.StringIO()
        with mock.patch.object(C, "make_clip", side_effect=spy_make_clip), contextlib.redirect_stderr(err):
            rep, files = self._cook_with_env({"KILN_COOK_JOBS": "2", "KILN_COOK_CLIPS": real_bin})
        self.assertEqual(err.getvalue(), "")
        # Every cooked binary, sidecar and manifest must be byte-identical to pure Python;
        # cook-report.json may differ by <= 1 ULP in libm acos error floats (checked below).
        no_report = lambda fs: {k: v for k, v in fs.items() if not k.endswith("cook-report.json")}
        self.assertEqual(no_report(files), no_report(self.ref_files))
        # Also prove the real compiled binary runs from a directory with spaces and umlauts
        odd_dir = self.root / "Kiln Übung (bin)"
        odd_dir.mkdir(exist_ok=True)
        odd_bin = odd_dir / ("kiln helper.exe" if os.name == "nt" else "kiln helper")
        shutil.copy2(real_bin, odd_bin)
        err2 = io.StringIO()
        with contextlib.redirect_stderr(err2):
            _, files_odd = self._cook_with_env({"KILN_COOK_JOBS": "2", "KILN_COOK_CLIPS": str(odd_bin)})
        self.assertEqual(err2.getvalue(), "")
        self.assertEqual(no_report(files_odd), no_report(self.ref_files))
        # Only Slam (CUBICSPLINE), Fall (STEP), Step (rootMotion) and retarget Slam should fall back to Python!
        names = sorted(a for a, _ in fallback_anims)
        self.assertEqual(names, ["Fall", "Slam", "Slam", "Step"], f"unexpected Python fallbacks: {fallback_anims}")
        # All report fields match (libm vs host libm on 3.12+ <= 1e-12; 3.10/3.11 plain sum() <= 1e-7)
        err_tol = 1e-11 if sys.version_info >= (3, 12) else 1e-7
        for st_got, st_ref in zip(rep["steps"], self.ref_report["steps"]):
            if st_got["op"] != "clips":
                self.assertEqual(st_got, st_ref)
                continue
            for cg, cr in zip(st_got["clips"], st_ref["clips"]):
                for k in ("name", "guid", "mode", "ok", "frames", "duration", "loop", "bytes", "segments", "keys", "warnings"):
                    self.assertEqual(cg[k], cr[k], (cg["name"], k))
                for ek in ("rotationDeg", "position", "scale"):
                    self.assertAlmostEqual(cg["errors"][ek], cr["errors"][ek], delta=err_tol, msg=(cg["name"], ek))

    def test_native_uses_places_for_play_busy_host_and_windows_priority(self):
        """Compiled clip helper must honor cook.places: expand to threads-1 at normal priority at Play,
        cap to 2 places when another game runs, take/release places, and run below normal in background."""
        import struct as _st
        from anicook.gltfdoc import Doc
        from anicook import skeleton as K
        from cook import places, pool

        doc = Doc(self.glb)
        sk = K.from_gltf(doc)
        jobs = [(f"Idle", True, {}, None) for _ in range(16)]
        exe = self.root / "fake_places_exe"
        exe.write_text("x", encoding="utf-8")

        BELOW = 0x00004000

        def capture_launch(places_dir, play, busy, fake_nt=False):
            seen = {}

            class DummyProc:
                def __init__(self, cmd, **kw):
                    seen["cmd"] = cmd
                    seen["kw"] = kw
                    self.stdin = io.BytesIO()
                    self.stdout = io.BytesIO(b"KCR1" + b"\x00" * len(jobs))
                    self._rc = 0

                def poll(self):
                    return self._rc

                def kill(self):
                    self._rc = -9

                def wait(self, timeout=None):
                    return self._rc

            def fake_popen(cmd, **kw):
                p = DummyProc(cmd, **kw)
                seen["proc"] = p
                # Check how many slot locks are held at spawn time.
                if not fake_nt:
                    probe = places.Places(folder=places_dir, threads_fn=lambda: 16, free_memory_fn=lambda: 64 << 30, busy_fn=lambda: False)
                    try:
                        taken = probe.take_more(16, force_play=True)
                        seen["free_at_spawn"] = len(taken)
                        for fd in taken:
                            probe.release_one(fd)
                    finally:
                        probe.close()
                return p

            with mock.patch.dict(os.environ, {"KILN_COOK_CLIPS": str(exe), places.ENV_DIR: str(places_dir)}), \
                    mock.patch.object(pool, "threads", return_value=16), \
                    mock.patch.object(pool, "free_memory", return_value=64 << 30), \
                    mock.patch.object(places, "BusyMeter", return_value=mock.Mock(busy=lambda *a, **kw: busy)), \
                    mock.patch.object(N.subprocess, "Popen", side_effect=fake_popen):
                ctx_nt = mock.patch.object(N, "_IS_WINDOWS", True) if fake_nt else contextlib.nullcontext()
                ctx_below = mock.patch.object(N.subprocess, "BELOW_NORMAL_PRIORITY_CLASS", BELOW, create=True) if fake_nt else contextlib.nullcontext()
                with ctx_nt, ctx_below:
                    hold = places.PlayHold(places_dir) if play else contextlib.nullcontext()
                    with hold:
                        farm = N.start(self.glb, doc, sk, None, jobs, wanted=0)
                        self.assertIsNotNone(farm)
                        try:
                            seen["req_threads"] = _st.unpack_from("<I", farm.req, 4)[0]
                            _ = farm.result(0)
                        finally:
                            farm.close()
            return seen

        with tempfile.TemporaryDirectory() as d:
            # 1. Idle background on 16 threads -> 8 threads, holds 8 places, releases all after close.
            bg = capture_launch(d, play=False, busy=False)
            self.assertEqual(bg["req_threads"], 8)
            self.assertEqual(bg["free_at_spawn"], 0, "native helper should hold its background places while running")
            if os.name != "nt":
                self.assertEqual(bg["kw"].get("env", {}).get(N.ENV_LOW), "1", "Unix background helper sets KILN_COOK_LOW=1")
            # After close(), all 8 background places are free again.
            after = places.Places(folder=d, threads_fn=lambda: 16, free_memory_fn=lambda: 64 << 30, busy_fn=lambda: False)
            try:
                fds = after.take_more(8)
                self.assertEqual(len(fds), 8, "all places released after Native.close()")
            finally:
                after.close()

            # 2. Play on 16 threads -> 15 threads (all but one)!
            pl = capture_launch(d, play=True, busy=True)
            self.assertEqual(pl["req_threads"], 15, "Play must expand compiled clip helper to threads - 1")
            if os.name != "nt":
                self.assertNotIn(N.ENV_LOW, pl["kw"].get("env", {}), "Unix Play helper runs at normal priority")

            # 3. Another game busy in background on 16 threads -> capped at 2!
            bz = capture_launch(d, play=False, busy=True)
            self.assertEqual(bz["req_threads"], 2, "busy host must cap compiled clip helper to 2 places")

            # 4. Windows creationflags: BELOW_NORMAL in background, normal (no BELOW_NORMAL) at Play!
            win_bg = capture_launch(d, play=False, busy=False, fake_nt=True)
            self.assertTrue(win_bg["kw"].get("creationflags", 0) & BELOW, f"background must set BELOW_NORMAL: {win_bg['kw']}")
            win_pl = capture_launch(d, play=True, busy=False, fake_nt=True)
            self.assertFalse(win_pl["kw"].get("creationflags", 0) & BELOW, f"Play must run at normal priority: {win_pl['kw']}")


if __name__ == "__main__":
    unittest.main()
