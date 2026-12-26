# SPDX-License-Identifier: MIT
"""Compare Kiln's independent sound check with kfc.sound, including the actual validation report."""
import hashlib
import io
import json
import os
import random
import struct
import subprocess
import sys
import tempfile
import unittest
import weakref
from contextlib import redirect_stderr
from pathlib import Path
from unittest import mock

TOOLS = Path(__file__).resolve().parents[2]
sys.path[:0] = [str(TOOLS / "soundcook"), str(TOOLS / "kfc")]

from kfc import sound as S
from sndcook import pcm as P, recipe, res as R, validate as V

EXE = os.environ.get("KILN_TEST_COOK_SOUNDS")


def example(frames, channels, qoa, pcm):
    return dict(stats=dict(frames=frames, channels=channels), pcm=pcm, qoa=qoa)


def reference(job):
    n, ch = job["stats"]["frames"], job["stats"]["channels"]
    decoded = S.decode_qoa(job["qoa"], n, ch)
    original = P.split(P.from_bytes(job["pcm"]), ch)
    pairs = [(sum(x*x for x in a), sum((x-y)**2 for x, y in zip(a, b))) for a, b in zip(original, decoded)]
    raw = P.to_bytes([x for row in zip(*decoded) for x in row])
    return pairs, hashlib.sha256(raw).digest()


class IndependentCheck(unittest.TestCase):
    @unittest.skipUnless(EXE, "set KILN_TEST_COOK_SOUNDS to kiln")
    def test_sums_and_decoded_bytes(self):
        rand = random.Random(7145)
        cases = []
        for ch in (1, 2, 4, 6, 8):
            for frames in (1, 19, 20, 21, 41, 3777):
                size = S.qoa_size(frames, ch)
                for data in (rand.randbytes(size), bytes(size), b"\xff" * size, b"\xdb\xb6\x6d\xfb" * (size // 4)):
                    cases.append(example(frames, ch, data, rand.randbytes(2 * frames * ch)))
        with mock.patch.dict(os.environ, KILN_COOK_SOUNDS=EXE):
            self.assertEqual(list(V.checked_sounds(cases)), cases)
        for i, job in enumerate(cases):
            with self.subTest(case=i):
                self.assertEqual(job["checked"], reference(job))

    def test_failed_batch_replays_once_in_python(self):
        real = subprocess.Popen
        for program in ("raise SystemExit(1)", "print('junk')", "import time; time.sleep(30)",
                        "import sys; sys.stdout.buffer.write(bytes(1000000))"):
            def start(args, **kw):
                return real([sys.executable, "-I", "-c", program], **kw)
            with self.subTest(program=program), mock.patch.dict(os.environ, KILN_COOK_SOUNDS=sys.executable), \
                    mock.patch.object(V, "TIMEOUT", .4), mock.patch.object(subprocess, "Popen", side_effect=start) as run:
                jobs = [example(48000, 1, bytes(19200), bytes(96000)) for _ in range(4)]
                self.assertEqual(list(V.checked_sounds(jobs)), jobs)
                self.assertEqual(run.call_count, 1)
                self.assertFalse(any("checked" in job for job in jobs))

    @unittest.skipUnless(EXE, "set KILN_TEST_COOK_SOUNDS to kiln")
    def test_recipe_with_and_without_check(self):
        with tempfile.TemporaryDirectory() as d:
            base = Path(d) / "assets"
            base.mkdir()
            steps = []
            for i, samples in enumerate(([0] * 201, [-32768, 32767] * 101, list(range(432)))):
                S.write_wav(base / f"{i}.wav", 48000, [samples])
                steps.append(dict(op="sound", name=f"s{i}", src=f"{i}.wav"))
            path = base / "cook.json"
            path.write_text(json.dumps(dict(format=1, tool="soundcook", steps=steps,
                                            guidNamespace="11111111-2222-4333-8444-555555555555")), encoding="utf-8")

            def cook(exe):
                with mock.patch.dict(os.environ, KILN_COOK_SOUNDS=exe):
                    self.assertTrue(recipe.run(path, update_manifest=True)["ok"])
                return {p.name: p.read_bytes() for p in base.rglob("*") if p.is_file()}

            expected = cook("")
            for failure in (None, PermissionError("blocked"), ValueError("invalid answer")):
                with self.subTest(failure=failure), redirect_stderr(io.StringIO()) as log, \
                        mock.patch.object(V, "_check_batch", side_effect=failure) as check:
                    self.assertEqual(cook(EXE if failure else str(base / "gone")), expected)
                    self.assertEqual(log.getvalue().count("using Python"), 1, log.getvalue())
                    self.assertEqual(check.call_count, int(failure is not None))
            with mock.patch.object(S, "decode_qoa", side_effect=AssertionError("decoded in Python")):
                self.assertEqual(cook(EXE), expected)

    def test_check_is_bound_to_bytes_in_resource(self):
        frames = 201
        pcm = struct.pack("<201h", *range(frames))
        qoa = bytes(S.qoa_size(frames, 1))
        job = example(frames, 1, qoa, pcm)
        t = R.load_bundled()
        changed = b"\xff" * len(qoa)
        desc, blob = R.sound_desc(frames, 1, changed, "changed")
        data = R.encode(t, R.SOUND, desc)
        expected = V.sound(t, data, blob, P.from_bytes(pcm), frames, 1, {})
        self.assertEqual(V.sound(t, data, blob, pcm, frames, 1, {}, checked=reference(job), original=qoa), expected)

    def test_long_sound_uses_reported_decoder_on_disagreement(self):
        frames = 201
        pcm = struct.pack("<201h", *range(frames))
        qoa = bytes(S.qoa_size(frames, 1))
        t = R.load_bundled()
        desc, blob = R.sound_desc(frames, 1, qoa, "long")
        data = R.encode(t, R.SOUND, desc)
        native = mock.Mock()
        native.decode.return_value = pcm
        checked = reference(example(frames, 1, qoa, pcm))
        with mock.patch.object(R, "RATE", 1):
            info = V.sound(t, data, blob, pcm, frames, 1, {}, native, checked, qoa)[2]
        native.decode.assert_called_once_with(qoa, frames, 1)
        self.assertEqual(info, {"decoder": "kiln-soundcook", "snr_db": "inf"})

    def test_corrupt_complete_reply_is_ignored(self):
        real = subprocess.Popen

        def start(args, **kw):
            program = "import sys; sys.stdin.buffer.read(); sys.stdout.buffer.write(b'KSR1' + bytes(80))"
            return real([sys.executable, "-I", "-c", program], **kw)

        job = example(1, 1, bytes(8), bytes(2))
        with mock.patch.dict(os.environ, KILN_COOK_SOUNDS=sys.executable), mock.patch.object(subprocess, "Popen", side_effect=start):
            self.assertEqual(list(V.checked_sounds([job])), [job])
        self.assertNotIn("checked", job)


class Streaming(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        base = Path(tmp.name) / "assets"
        base.mkdir()
        S.write_wav(base / "tick.wav", 48000, [list(range(200))])
        self.path = base / "cook.json"
        steps = [dict(op="sound", name=f"s{i}", src="tick.wav") for i in range(7)]
        self.path.write_text(json.dumps(dict(format=1, tool="soundcook", steps=steps,
                                             guidNamespace="11111111-2222-4333-8444-555555555555")), encoding="utf-8")

    def test_batches_release_samples_and_slices_in_order(self):
        seen, refs, batches = [], [], []

        def exchange(exe, jobs):
            self.assertTrue(all(ref() is None for ref in refs))
            self.assertTrue(all("pcm" not in j and "qoa" not in j for j in seen))
            seen.extend(jobs)
            batches.append(len(jobs))
            for j in jobs:
                self.assertEqual(j["pcm"].itemsize, 2)
                refs.append(weakref.ref(j["pcm"]))

        with mock.patch.dict(os.environ, KILN_COOK_SOUNDS=sys.executable), \
                mock.patch.object(V, "BATCH_BYTES", 1000, create=True), mock.patch.object(V, "_check_batch", exchange):
            # Four workers, using the Python encoder so this test needs no C compiler.
            cook = recipe._cook_pcm
            with mock.patch.object(recipe.os, "cpu_count", return_value=4), \
                    mock.patch.object(recipe, "_cook_pcm", side_effect=lambda j, _, cross: cook(j, None, cross)):
                report = recipe.run(self.path, native=mock.Mock(path="encoder", version="test"), update_manifest=True)
        self.assertTrue(report["ok"])
        self.assertEqual(batches, [2, 2, 2, 1])
        self.assertEqual([j["name"] for j in seen], [f"s{i}" for i in range(7)])
        self.assertTrue(all(ref() is None for ref in refs))
        self.assertTrue(all("pcm" not in j and "qoa" not in j for j in seen))

    def test_single_over_target_and_one_failed_launch_per_cook(self):
        batches = []

        def exchange(exe, jobs):
            batches.append(len(jobs))
            raise OSError("unavailable")

        with mock.patch.dict(os.environ, KILN_COOK_SOUNDS=sys.executable), \
                mock.patch.object(V, "BATCH_BYTES", 100, create=True), mock.patch.object(V, "_check_batch", exchange):
            for _ in range(2):
                self.assertTrue(recipe.run(self.path, update_manifest=True)["ok"])
        self.assertEqual(batches, [1, 1])

    def test_first_resource_error_stops_the_cook(self):
        def bad(job, native, cross):
            if job["name"] in ("s3", "s5"):
                raise ValueError("bad source")
            return [], b"", dict(frames=1, channels=3), "test", None

        with mock.patch.dict(os.environ, KILN_COOK_SOUNDS=""), mock.patch.object(recipe, "_cook_pcm", bad):
            with self.assertRaisesRegex(recipe.RecipeError, r"step 0 sound s0: 3 channels"):
                recipe.run(self.path, update_manifest=True)
        self.assertFalse((self.path.parent / "cooked").exists())
