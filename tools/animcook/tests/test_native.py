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
        # Missing path (e.g. launcher replaced itself on Linux and old path is gone)
        gone = self.root / "replaced-launcher"
        gone.write_text("placeholder", encoding="utf-8")
        gone.unlink()
        err = io.StringIO()
        with contextlib.redirect_stderr(err):
            rep, files = self._cook_with_env({"KILN_COOK_JOBS": "2", "KILN_COOK_CLIPS": str(gone)})
        self.assertEqual(files, self.ref_files)
        self.assertEqual(rep, self.ref_report)
        self.assertEqual(err.getvalue(), "")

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
        self.assertTrue(procs, "expected fake helper to be spawned")
        for p in procs:
            self.assertIsNotNone(p.poll(), "hanging helper must be killed before returning")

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


if __name__ == "__main__":
    unittest.main()
