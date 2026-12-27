# SPDX-License-Identifier: MIT
"""soundcook tests.

Offline (no game files): the native FramelessQOA encoder/decoder against tools/kfc's Python reference (byte for
byte), the native PCM pipeline against the pure-Python one, the decoders and the resampler on synthetic tones and on
SoundSample's committed sources, recipes (sounds, cues, voice-overs, fallback, narration, manifest, index, re-cook
rules, errors), overrides against a synthetic KFC (tools/kfc's test builder) for a client and a dedicated server.
With the installed client (skipped when absent; read only): the bundled reflection matches the game's, vanilla sound
resources re-encode byte for byte with it, the native encoder reproduces the game's own QOA slices, and SoundSample's
recipe cooks with its override.

    python3 -m unittest discover -s tools/soundcook/tests -v
The native helper is built on first use (tools/soundcook/native/build.sh, needs cc); its tests skip without it.
"""
import array
import contextlib
import io
import json
import math
import os
import random
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
import uuid
import weakref
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
TOOL = HERE.parent
REPO = TOOL.parents[1]
sys.path.insert(0, str(TOOL))
sys.path.insert(0, str(TOOL / "samples"))
sys.path.insert(0, str(TOOL.parent / "kfc"))
sys.path.insert(0, str(TOOL.parent / "kfc" / "tests"))

import soundcook  # noqa: E402
import tones  # noqa: E402
from kfc import sound as S  # noqa: E402
from kfc.archive import Kfc  # noqa: E402
from sndcook import cookpaths as CP, gamesounds as GS, pcm as P, recipe, res as R  # noqa: E402
from sndcook.native import Native, NativeError  # noqa: E402

NATIVE = Native.find(log=lambda m: None)
GAME = Path(os.environ["KILN_TEST_GAME"]) if os.environ.get("KILN_TEST_GAME") else None  # a game folder copy; no installed-game default
HAVE_CLIENT = GAME is not None and (GAME / "enshrouded.kfc").exists() and (GAME / "enshrouded.exe").exists()
SAMPLE = REPO / "mods" / "samples" / "SoundSample"
NS = "11111111-2222-4333-8444-555555555555"


def sine(n, freq, amp=8000, rate=48000, phase=0.0):
    return [int(round(amp * math.sin(2 * math.pi * freq * i / rate + phase))) for i in range(n)]


def inter(chans):
    return [chans[c][i] for i in range(len(chans[0])) for c in range(len(chans))]


def goertzel(x, freq, rate=48000):
    w = 2 * math.pi * freq / rate
    c = 2 * math.cos(w)
    s1 = s2 = 0.0
    for v in x:
        s1, s2 = v + c * s1 - s2, s1
    return s1 * s1 + s2 * s2 - c * s1 * s2


def dominant(x, freq, rate=48000):
    """Energy at freq vs at 0.8 x and 1.25 x freq: >> 1 for a clean tone."""
    e = goertzel(x, freq, rate)
    return e / max(1e-9, max(goertzel(x, freq * 0.8, rate), goertzel(x, freq * 1.25, rate)))


@unittest.skipUnless(NATIVE, "kiln-soundcook not built and no C compiler")
class NativeQoaTests(unittest.TestCase):
    def test_encoder_matches_python_reference(self):
        rnd = random.Random(5)
        cases = {
            "mono tone": [sine(4800, 440)],
            "stereo": [sine(3001, 300), sine(3001, 500, phase=1.0)],
            "noise": [[max(-32768, min(32767, int(rnd.gauss(0, 12000)))) for _ in range(2500)]],
            "full-scale square": [[32767 if (i // 37) % 2 else -32768 for i in range(1000)]],
            "silence": [[0] * 100],
            "1 frame": [[1234]], "19 frames": [sine(19, 1000)], "20 frames": [sine(20, 1000)],
            "21 frames": [sine(21, 1000)],
            "8 channels": [sine(500, 100 * (c + 1)) for c in range(8)],
            "6 channels": [sine(777, 150 * (c + 1)) for c in range(6)],
        }
        for name, chans in cases.items():
            with self.subTest(name):
                ref = S.encode_qoa(chans)
                got = NATIVE.encode(P.to_bytes(inter(chans)), len(chans))
                self.assertEqual(got, ref)

    def test_decoder_matches_python_on_any_bytes(self):
        # random slices push the LMS weights far out: checks the 32-bit prediction wrap and the int16 clamp
        rnd = random.Random(9)
        for ch, frames in ((1, 997), (2, 400), (4, 60)):
            data = bytes(rnd.randrange(256) for _ in range(S.qoa_size(frames, ch)))
            py = inter(S.decode_qoa(data, frames, ch))
            self.assertEqual(P.from_bytes(NATIVE.decode(data, frames, ch)), py)

    def test_selftest(self):
        r = subprocess.run([str(NATIVE.path), "selftest"], capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stdout)
        self.assertGreater(json.loads(r.stdout)["snr_db"], 30)


@unittest.skipUnless(NATIVE, "kiln-soundcook not built and no C compiler")
class PipelineTests(unittest.TestCase):
    """The native pipeline and the pure-Python one give the same int16 PCM and QOA for 48 kHz WAV."""

    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        d = Path(cls.tmp.name)
        f = [x / 32768 for x in sine(9000, 440, 20000)]
        g = [x / 32768 for x in sine(9000, 700, 12000)]
        cls.files = {
            "s16 stereo": (tones.write_wav(d / "a.wav", 48000, [f, g]), d / "a.wav"),
            "s24 mono": (tones.write_wav(d / "b.wav", 48000, [f], bits=24), d / "b.wav"),
            "f32 mono": (tones.write_wav(d / "c.wav", 48000, [f], fmt="float"), d / "c.wav"),
        }
        # 8-bit and float64 WAVs by hand
        cls.files["u8 mono"] = (None, cls._wav(d / "d.wav", 1, 8, bytes(int(128 + 100 * math.sin(i / 7)) for i in range(5000))))
        cls.files["f64 mono"] = (None, cls._wav(d / "e.wav", 3, 64, struct.pack("<3000d", *(0.3 * math.sin(i / 9) for i in range(3000)))))

    @staticmethod
    def _wav(p, tag, bits, data):
        fmt = struct.pack("<HHIIHH", tag, 1, 48000, 48000 * bits // 8, bits // 8, bits)
        p.write_bytes(b"RIFF" + struct.pack("<I", 4 + 8 + len(fmt) + 8 + len(data)) + b"WAVE" + b"fmt " +
                      struct.pack("<I", len(fmt)) + fmt + b"data" + struct.pack("<I", len(data)) + data)
        return p

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def test_same_bytes(self):
        variants = [{}, {"channels": "mono"}, {"gain": -6.0}, {"normalize": -20.0}, {"start": 0.01, "end": 0.15},
                    {"channels": "stereo"}, {"gain": 30.0}]
        for name, (_, path) in self.files.items():
            for v in variants:
                with self.subTest(f"{name} {v}"):
                    nb, nq, ns = NATIVE.cook(path, seed=77, **v)
                    pp, ps = P.cook(path, seed=77, **v)
                    self.assertEqual(P.from_bytes(nb), pp)
                    self.assertEqual(nq, S.encode_qoa(P.split(pp, ps["channels"])))
                    for k in ("frames", "channels", "exact", "mixed", "clipped", "normalize_limited"):
                        self.assertEqual(ns[k], ps[k], k)

    def test_exact_passthrough_and_dither(self):
        _, path = self.files["s16 stereo"]
        pcm, st = P.cook(path)
        self.assertTrue(st["exact"])
        src = P.read_wav(path)
        self.assertEqual(pcm, [int(v * 32768) for v in src["data"]])
        _, st2 = P.cook(path, channels="mono")
        self.assertFalse(st2["exact"])                     # a mixdown is requantized with dither
        _, st3 = P.cook(path, gain=30.0)
        self.assertGreater(st3["clipped"], 0)

    def test_python_refuses_what_needs_the_helper(self):
        with tempfile.TemporaryDirectory() as d:
            p = Path(d) / "x.wav"
            tones.write_wav(p, 44100, [[0.1] * 100])
            with self.assertRaises(P.PcmError):
                P.cook(p)


@unittest.skipUnless(NATIVE, "kiln-soundcook not built and no C compiler")
class DecodeResampleTests(unittest.TestCase):
    def test_resampler_quality(self):
        with tempfile.TemporaryDirectory() as d:
            p = Path(d) / "t.wav"
            n = 88200
            tones.write_wav(p, 44100, [[0.5 * math.sin(2 * math.pi * 1000 * i / 44100) for i in range(n)]])
            pcm_b, _, st = NATIVE.cook(p, seed=1)
        self.assertTrue(st["resampled"])
        self.assertEqual(st["frames"], 96000)
        got = P.from_bytes(pcm_b)
        ideal = [0.5 * 32767 * math.sin(2 * math.pi * 1000 * i / 48000) for i in range(96000)]
        mid = slice(4800, 91200)
        err = sum((a - b) ** 2 for a, b in zip(got[mid], ideal[mid]))
        sig = sum(b * b for b in ideal[mid])
        self.assertGreater(10 * math.log10(sig / err), 50)    # no delay, no aliasing, only the dither's noise

    def test_sample_sources(self):
        cases = [("sfx/blip_a.wav", 48000, 1, 1200), ("sfx/blip_b.ogg", 44100, 1, 1500),
                 ("sfx/blip_c.mp3", 44100, 1, 1800), ("sfx/stereo_tone.flac", 44100, 2, 440),
                 ("sfx/hum_loop.wav", 48000, 1, 220), ("ambience/ambience_loop.ogg", 48000, 2, 330),
                 ("vo/en/narration_intro.flac", 48000, 1, 392)]
        for rel, rate, ch, freq in cases:
            with self.subTest(rel):
                src = SAMPLE / "audio" / rel
                pr = NATIVE.probe(src)
                self.assertEqual((pr["rate"], pr["channels"]), (rate, ch))
                pcm_b, qoa, st = NATIVE.cook(src, channels="keep", seed=3)
                self.assertEqual(st["frames"], (pr["frames"] * 48000 + rate // 2) // rate)
                self.assertEqual(len(qoa), S.qoa_size(st["frames"], ch))
                left = P.from_bytes(pcm_b)[0::ch]
                self.assertGreater(dominant(left[:48000], freq), 50)
        pcm_b, _, _ = NATIVE.cook(SAMPLE / "audio" / "sfx" / "stereo_tone.flac", seed=3)
        right = P.from_bytes(pcm_b)[1::2]
        self.assertGreater(dominant(right[:48000], 660), 50)

    def test_errors(self):
        with tempfile.TemporaryDirectory() as d:
            p = Path(d) / "x.wav"
            p.write_text("not audio")
            with self.assertRaises(NativeError):
                NATIVE.cook(p)
            q = Path(d) / "three.wav"
            tones.write_wav(q, 48000, [[0.1] * 100] * 3)
            with self.assertRaises(NativeError):          # 3 channels: the game plays 1, 2, 4, 6, 8
                NATIVE.cook(q)
            self.assertEqual(NATIVE.cook(q, channels="mono")[2]["channels"], 1)

    def test_any_folder(self):
        """Names with letters outside the PC's old code page (the game's folder, or the user's, where the temporary files
        are), and a path of more than 260 characters: Windows refuses both to a program that does not ask for them."""
        with tempfile.TemporaryDirectory() as d:
            odd = Path(d) / "J\u00f6rg \u017b\u00f3\u0142\u0107 \u0418\u0433\u0440\u044b \u65e5\u672c"
            deep = odd.joinpath(*["a folder with a name of fifty characters or nearly"] * 6)
            try:
                for folder in (odd, deep):
                    CP.fs_path(folder).mkdir(parents=True, exist_ok=True)
                    tones.write_wav(CP.fs_path(folder / "tone.wav"), 44100, [[0.1] * 441])
                    with self.subTest(len(str(folder))), mock.patch("tempfile.tempdir", str(odd)):
                        self.assertEqual(NATIVE.cook(folder / "tone.wav")[2]["frames"], 480)
                with self.assertRaisesRegex(NativeError, "\u65e5\u672c"):
                    NATIVE.cook(odd / "not there.wav")
            finally:
                shutil.rmtree(("\\\\?\\" if os.name == "nt" else "") + str(odd))


def _mod(root, steps, extra=None, sources=True):
    """A synthetic mod: audio/ with 48 kHz WAVs, assets/cook.json."""
    a = root / "assets"
    a.mkdir(parents=True, exist_ok=True)
    (root / "kiln.mod.json").write_text(json.dumps({"id": "testmod"}))
    if sources:
        au = root / "audio"
        tones.write_wav(au / "chime.wav", 48000, [tones.tone(997, 0.5, 48000)])
        tones.write_wav(au / "long.wav", 48000, [tones.tone(440, 1.5, 48000), tones.tone(660, 1.5, 48000)])
        tones.write_wav(au / "t1.wav", 48000, [tones.tone(1200, 0.2, 48000)])
        tones.write_wav(au / "t2.wav", 48000, [tones.tone(1500, 0.2, 48000)])
        tones.write_wav(au / "en.wav", 48000, [tones.beeps(523.25, 2, 0.3, 0.2, 48000)])
        tones.write_wav(au / "de.wav", 48000, [tones.beeps(783.99, 3, 0.3, 0.15, 48000)])
        tones.write_wav(au / "narr.wav", 48000, [tones.beeps(392.0, 3, 0.5, 0.2, 48000)])
    doc = {"format": 1, "tool": "soundcook", "out": "cooked", "guidNamespace": NS, "voiceoverFallback": "en",
           "steps": steps}
    doc.update(extra or {})
    (a / "cook.json").write_text(json.dumps(doc, indent=1))
    return a / "cook.json"


BASIC_STEPS = [
    {"op": "sound", "name": "chime", "src": "../audio/chime.wav", "channels": "mono", "cue": {"scene": "Ui", "volume": 0.8}},
    {"op": "sound", "name": "long", "src": "../audio/long.wav", "channels": "stereo"},
    {"op": "sound", "name": "t1", "src": "../audio/t1.wav"},
    {"op": "sound", "name": "t2", "src": "../audio/t2.wav"},
    {"op": "cue", "name": "blips", "sounds": ["t1", {"sound": "t2", "chance": 0.5}], "positional": {"min": 2, "max": 40},
     "sleep": 0.25, "stealingMode": "Oldest", "pitch": 0.8, "pitchRandomness": 0.1},
    {"op": "cue", "name": "music", "sounds": ["long"], "scene": "Music", "loop": True},
    {"op": "voiceover", "name": "hello", "volume": 0.7, "languages": {"en": ["../audio/en.wav"], "De_De": ["../audio/de.wav"]},
     "subtitles": {"en": "Hello.", "de": "Hallo."}},
    {"op": "voiceover", "name": "narr", "narration": True, "fallback": None, "languages": {"en": ["../audio/narr.wav"]}},
]


class RecipeTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name) / "mod"
        self.path = _mod(self.root, BASIC_STEPS)

    def tearDown(self):
        self.tmp.cleanup()

    def run_recipe(self, native=NATIVE, **kw):
        return recipe.run(self.path, None, native, log=lambda m: None, **kw)

    def test_out_is_the_mods_cooked_folder(self):
        """A cook writes into the mod's assets/cooked folder only: another "out" is refused with what to change, and nothing is written."""
        for out in ("built", "../cooked", ".", "cooked/../../audio"):
            path = _mod(self.root, BASIC_STEPS, {"out": out}, sources=False)
            before = sorted(str(f) for f in self.root.rglob("*"))
            with self.assertRaises(recipe.RecipeError, msg=out) as e:
                recipe.run(path, None, NATIVE, log=lambda m: None, update_manifest=True)
            self.assertIn("outside the mod's assets/cooked folder", str(e.exception))
            self.assertIn('"out": "cooked"', str(e.exception))
            with self.assertRaises(recipe.RecipeError):
                recipe.needs_cook(path)
            self.assertEqual(sorted(str(f) for f in self.root.rglob("*")), before)
        # a step's name that would lead out of the folder, and another manifest than the mod's: refused, nothing written
        for extra, steps in (({}, [dict(BASIC_STEPS[0], name="../../../escaped")]), ({"manifest": "../elsewhere.json"}, BASIC_STEPS)):
            path = _mod(self.root, steps, extra)
            before = sorted(str(f) for f in self.root.rglob("*"))
            with self.assertRaises(recipe.RecipeError):
                recipe.run(path, None, NATIVE, log=lambda m: None, update_manifest=True)
            self.assertEqual(sorted(str(f) for f in self.root.rglob("*")), before)
        self.assertEqual(recipe.out_dir(_mod(self.root, BASIC_STEPS, {"out": "cooked/snd"}, sources=False), {"out": "cooked/snd"}),
                         (self.root / "assets/cooked/snd").resolve())
        # the report is a file of the cook like its outputs: a link in its place is refused before anything is written, and the file it
        # points to is left alone
        path = _mod(self.root, BASIC_STEPS)
        victim = self.root.parent / "victim.json"
        victim.write_text("theirs")
        report = self.root / "assets" / "cooked" / recipe.report_name(json.loads(path.read_text()))
        report.parent.mkdir(parents=True, exist_ok=True)
        if report.exists() or report.is_symlink():
            report.unlink()
        report.symlink_to(victim)
        before = sorted(str(f) for f in self.root.rglob("*"))
        with self.assertRaises(recipe.RecipeError) as e:
            recipe.run(path, None, NATIVE, log=lambda m: None, update_manifest=True)
        self.assertIn("is a link", str(e.exception))
        self.assertEqual((victim.read_text(), sorted(str(f) for f in self.root.rglob("*"))), ("theirs", before))

    def test_cook_outputs_manifest_index(self):
        self.assertTrue(recipe.needs_cook(self.path))
        r = self.run_recipe(update_manifest=True, cross_check=True)
        self.assertTrue(r["ok"], json.dumps(r["steps"], indent=1)[:3000])
        self.assertEqual(r["types"]["source"], "bundled")
        t = R.load_bundled()
        cooked = self.root / "assets" / "cooked"
        g = lambda op, n: str(uuid.uuid5(uuid.UUID(NS), f"{op}:{n}"))  # noqa: E731
        idx = json.loads((cooked / "audio.json").read_text())
        self.assertEqual(idx["mod"], "testmod")
        self.assertEqual(idx["cues"]["chime"]["guid"], g("cue", "chime"))
        self.assertEqual(idx["sounds"]["chime"]["guid"], g("sound", "chime"))
        self.assertEqual(idx["cues"]["chime"]["playScene"], "Ui")
        self.assertEqual(idx["cues"]["music"]["playScene"], "Music")
        # a dedicated server gets no cue, so it knows a take's longest length from these two
        self.assertEqual([(idx["cues"][n]["pitch"], idx["cues"][n]["pitchRandomness"]) for n in ("blips", "chime")], [(0.8, 0.1), (1.0, 0.0)])
        self.assertFalse(idx["sounds"]["chime"]["streamed"])
        self.assertTrue(idx["sounds"]["long"]["streamed"])
        # the voiced line: en + de cooked, fr/es/zh filled from the mod-wide fallback en
        hello = idx["voiceovers"]["hello"]
        self.assertEqual(hello["guid"], g("voiceover", "hello"))
        self.assertEqual(hello["languages"]["en"]["cue"], g("cue", "hello.en"))
        self.assertEqual(hello["languages"]["de"]["cue"], g("cue", "hello.de"))
        for lk in ("fr", "es", "zh"):
            self.assertEqual(hello["languages"][lk], {"cue": g("cue", "hello.en"), "durationMs": 1000, "fallbackOf": "en"})
        self.assertEqual(hello["durations10ms"], [0, 0, 0, 0, 0])
        self.assertEqual(hello["subtitles"]["de"], "Hallo.")
        # narration: fallback null (silence) and durations for the lore queue
        narr = idx["voiceovers"]["narr"]
        self.assertTrue(narr["narration"])
        self.assertEqual([narr["languages"][k] is None for k in R.LANGS], [False, True, True, True, True])
        self.assertEqual(narr["durations10ms"][0], 210)                         # 3 x 0.5 s + 2 x 0.2 s + 0.2 s tail
        self.assertEqual(idx["cues"]["narr.en"]["playScene"], "LoreVoiceover")
        vo = R.decode(t, R.VO, (cooked / "sound" / "narr.vo.bin").read_bytes())
        self.assertEqual(vo["languages"][0], g("cue", "narr.en"))
        self.assertEqual(vo["languages"][1], R.NULL_GUID)
        self.assertEqual(vo["durations"], [210, 0, 0, 0, 0])
        # cues
        cue = R.decode(t, R.CUE, (cooked / "sound" / "blips.cue.bin").read_bytes())
        self.assertTrue(cue["hasPosition"])
        self.assertEqual((cue["minDistance"], cue["maxDistance"]), (2.0, 40.0))
        self.assertEqual(cue["avoidRepeatingLastX"], 1)
        self.assertEqual(cue["sleep"]["value"], 250_000_000)
        self.assertEqual(cue["stealingMode"], "Oldest")
        self.assertEqual([e["value"]["chance"] for e in cue["entries"]], [1.0, 0.5])
        hcue = R.decode(t, R.CUE, (cooked / "sound" / "hello.en.cue.bin").read_bytes())
        self.assertEqual((hcue["scene"], hcue["hasPosition"]), ("Voice", False))
        self.assertAlmostEqual(hcue["volume"], 0.7, places=6)
        # sounds
        s = R.decode(t, R.SOUND, (cooked / "sound" / "long.sound.bin").read_bytes())
        self.assertEqual((s["channelConfiguration"], s["frameCount"], s["framesPerSecond"]), ("Stereo", 72000, 48000))
        blob = (cooked / "sound" / "long.qoa").read_bytes()
        self.assertEqual(s["streamedData"]["hash"], R.content_hash(blob))
        self.assertEqual(s["debugName"], "testmod_long")
        back = S.decode_qoa(blob, 72000, 2)
        self.assertGreater(dominant(back[1][:24000], 660), 50)
        # manifest
        man = json.loads((self.root / "assets" / "assets.json").read_text())
        by_file = {e["file"]: e for e in man["entries"]}
        e = by_file["cooked/sound/long.sound.bin"]
        self.assertEqual(e["patch"], [{"offset": 24, "blob": "cooked/sound/long.qoa"}])
        self.assertEqual(by_file["cooked/sound/long.qoa"], {"kind": "blob", "file": "cooked/sound/long.qoa", "side": "client"})
        self.assertNotIn("side", by_file["cooked/sound/hello.vo.bin"])        # voice-overs go to both sides
        self.assertEqual(by_file["cooked/sound/hello.vo.bin"]["type"], R.VO)
        self.assertTrue(all(o["checks"].get("native_equals_python_encoder", True) for s in r["steps"] for o in s["outputs"]))
        # cook again when a source or an output changes
        self.assertFalse(recipe.needs_cook(self.path))
        (self.root / "audio" / "t1.wav").write_bytes((self.root / "audio" / "t2.wav").read_bytes())
        self.assertTrue(recipe.needs_cook(self.path))
        self.run_recipe(update_manifest=True)
        self.assertFalse(recipe.needs_cook(self.path))
        (cooked / "sound" / "chime.sound.bin").write_bytes(b"x")
        self.assertTrue(recipe.needs_cook(self.path))
        # a report that does not read is a cook owed, not an error that ends the whole check
        self.run_recipe(update_manifest=True)
        self.assertFalse(recipe.needs_cook(self.path))
        for broken in ("{", "[]"):
            (cooked / recipe.report_name(recipe.load(self.path))).write_text(broken)
            self.assertTrue(recipe.needs_cook(self.path), broken)

    def test_a_second_id_of_a_cooked_file_stays_listed(self):
        self.assertTrue(self.run_recipe(update_manifest=True)["ok"])
        listed = self.root / "assets" / "assets.json"
        man = json.loads(listed.read_text())
        own = next(e for e in man["entries"] if e["file"] == "cooked/sound/hello.vo.bin")
        second = dict(own, guid="11111111-2222-3333-4444-555555555555")
        # before and behind the file's own entry: the cook finds its own one either way
        for entries in ([second, *man["entries"]], [*man["entries"], second]):
            listed.write_text(json.dumps({"format": 1, "entries": entries}))
            self.assertTrue(self.run_recipe()["ok"])
        # repairing another file's entry leaves it alone
        broken = [dict(e, guid=second["guid"]) if e["file"].endswith("chime.sound.bin") else e for e in [second, *man["entries"]]]
        listed.write_text(json.dumps({"format": 1, "entries": broken}))
        self.assertEqual({e["file"] for e in self.run_recipe()["manifest"]["mismatched"]}, {"cooked/sound/chime.sound.bin"})
        self.assertTrue(self.run_recipe(update_manifest=True)["ok"])
        after = json.loads(listed.read_text())["entries"]
        self.assertIn(second, after)
        self.assertIn(own, after)
        self.assertEqual(len(after), len(man["entries"]) + 1)
        # and so does a change of the file's own entry
        listed.write_text(json.dumps({"format": 1, "entries": [second, *(dict(e, mode="other") if e == own else e for e in man["entries"])]}))
        self.assertEqual({e["file"] for e in self.run_recipe()["manifest"]["mismatched"]}, {own["file"]})
        self.assertTrue(self.run_recipe(update_manifest=True)["ok"])
        after = json.loads(listed.read_text())["entries"]
        self.assertEqual([e for e in after if e["file"] == own["file"]], [second, own])
        # without the file's own entry the second one may be an old id of the cook: it is replaced
        listed.write_text(json.dumps({"format": 1, "entries": [second if e == own else e for e in man["entries"]]}))
        self.assertTrue(self.run_recipe(update_manifest=True)["ok"])
        after = json.loads(listed.read_text())["entries"]
        self.assertNotIn(second, after)
        self.assertIn(own, after)

    def test_manifest_mismatch_and_stale(self):
        r = self.run_recipe()
        self.assertFalse(r["ok"])                      # no assets.json yet: every entry is missing
        self.assertTrue(r["manifest"]["missing"])
        self.assertTrue(self.run_recipe(update_manifest=True)["ok"])
        doc = json.loads(self.path.read_text())
        doc["steps"] = [s for s in doc["steps"] if s["name"] != "music"]
        self.path.write_text(json.dumps(doc))
        r = self.run_recipe()
        self.assertEqual([e["file"] for e in r["manifest"]["stale"]], ["cooked/sound/music.cue.bin"])
        self.assertTrue(self.run_recipe(update_manifest=True)["ok"])
        files = {e["file"] for e in json.loads((self.root / "assets" / "assets.json").read_text())["entries"]}
        self.assertNotIn("cooked/sound/music.cue.bin", files)
        # a finished file of the author's for a cooked sound stays after the cook's entry: the later one wins
        path = self.root / "assets" / "assets.json"
        want = json.loads(path.read_text())["entries"]
        at = next(i for i, e in enumerate(want) if e["file"] == "cooked/sound/chime.sound.bin")
        want.insert(at + 1, dict(want[at], file="own/chime.bin"))
        for given in ([dict(e, mode="override") if e["file"] == "cooked/sound/chime.sound.bin" else e for e in want],
                      [e for e in want if e["file"] != "cooked/sound/chime.sound.bin"]):
            path.write_text(json.dumps({"format": 1, "entries": given}))
            self.assertTrue(self.run_recipe(update_manifest=True)["ok"])
            self.assertEqual(json.loads(path.read_text())["entries"], want)

    @unittest.skipUnless(NATIVE, "kiln-soundcook not built")
    def test_python_path_gives_the_same_files(self):
        a = self.run_recipe(update_manifest=True)
        b_root = Path(self.tmp.name) / "mod2"
        shutil.copytree(self.root, b_root, ignore=shutil.ignore_patterns("cooked"))
        b = recipe.run(b_root / "assets" / "cook.json", None, None, update_manifest=True, log=lambda m: None)
        self.assertTrue(a["ok"] and b["ok"])
        sa = {o["file"]: o["sha256"] for o in a["outputs"] if not o["file"].endswith("audio.json")}
        sb = {o["file"]: o["sha256"] for o in b["outputs"] if not o["file"].endswith("audio.json")}
        self.assertEqual(sa, sb)

    def test_validation_failure_names_the_sound_and_closes_workers_before_returning(self):
        import threading
        tones.write_wav(self.root / "audio" / "tick.wav", 48000, [tones.tone(997, 0.01, 48000)])
        steps = [{"op": "sound", "name": f"s{i}", "src": "../audio/tick.wav"} for i in range(5)]
        p = _mod(self.root, steps, sources=False)
        recipe.run(p, None, None, update_manifest=True, log=lambda m: None)
        files = lambda: {f: f.read_bytes() for f in self.root.rglob("*") if f.is_file()}
        before = files()
        cook, check = recipe._cook_pcm, recipe.V.sound
        for error in (ValueError("broken decoder"), KeyboardInterrupt()):
            with self.subTest(type(error).__name__):
                workers, checked = set(), []

                def cooking(*args):
                    workers.add(threading.current_thread())
                    return cook(*args)

                def checking(*args):
                    if checked:
                        raise error
                    checked.append(True)
                    return check(*args)

                # Hold both generators so collection cannot shut down the pool on the caller's behalf.
                validate = recipe.V.checked_sounds
                held = []

                def track(jobs):
                    held.extend([jobs, validate(jobs)])
                    return held[-1]

                with mock.patch.object(recipe, "_cook_pcm", cooking), mock.patch.object(recipe.V, "sound", checking), \
                        mock.patch.object(recipe.V, "checked_sounds", track):
                    if isinstance(error, KeyboardInterrupt):
                        with self.assertRaises(KeyboardInterrupt):
                            recipe.run(p, None, NATIVE, update_manifest=True, log=lambda m: None)
                    else:
                        with self.assertRaisesRegex(recipe.RecipeError, r"step .*sound s1 .*tick.wav.*broken decoder"):
                            recipe.run(p, None, NATIVE, update_manifest=True, log=lambda m: None)
                self.assertTrue(workers and not any(t.is_alive() for t in workers))
                self.assertTrue(all(g.gi_frame is None for g in held))
                self.assertEqual(files(), before)

    def test_a_mods_sounds_are_not_in_memory_all_at_once(self):
        """Each sound is checked as soon as it is cooked and its samples go: 21 minutes of music took 5 GB before."""
        tones.write_wav(self.root / "audio" / "tick.wav", 48000, [tones.tone(997, 0.02, 48000)])
        steps = [{"op": "sound", "name": f"s{i}", "src": "../audio/tick.wav"} for i in range(40)]
        p = _mod(self.root, steps, sources=False)
        for native in (NATIVE, None) if NATIVE else (None,):
            with self.subTest("native" if native else "Python"):
                samples, most, cooked, checked = [], [0], [0], [0]
                cook, check = recipe._cook_pcm, recipe.V.sound

                def cooking(*a):
                    cooked[0] += 1
                    r = cook(*a)
                    samples.append(weakref.ref(r[0]) if isinstance(r[0], array.array) else lambda: True)
                    return r

                def checking(*a):
                    most[0] = max(most[0], cooked[0] - checked[0], sum(s() is not None for s in samples))
                    checked[0] += 1
                    return check(*a)

                with mock.patch.dict(os.environ, KILN_COOK_SOUNDS=""), \
                        mock.patch.object(recipe, "_cook_pcm", cooking), mock.patch.object(recipe.V, "sound", checking), \
                        mock.patch.object(recipe.os, "cpu_count", lambda: 4):
                    r = recipe.run(p, None, native, update_manifest=True, log=lambda m: None)
                self.assertTrue(r["ok"])
                self.assertEqual((cooked[0], checked[0]), (40, 40))
                self.assertLessEqual(most[0], 4 if native else 1)

    def test_errors(self):
        bad = [
            ({"steps": [{"op": "sound", "name": "x", "src": "../audio/chime.wav", "volume": 1}]}, "unknown key"),
            ({"guidNamespace": None}, "guidNamespace"),
            ({"steps": [{"op": "voiceover", "name": "v", "fallback": "fr", "languages": {"en": ["../audio/en.wav"]}}]}, "fallback"),
            ({"steps": [{"op": "voiceover", "name": "v", "languages": {"jp": ["../audio/en.wav"]}}]}, "slots"),
            ({"steps": [{"op": "sound", "name": "x", "src": "../../outside.wav"}]}, "outside"),
            ({"steps": [{"op": "cue", "name": "c", "sounds": ["nope"]}]}, "not a sound"),
            ({"steps": [{"op": "cue", "name": "c", "sounds": ["@missing"]}]}, "not declared"),
            ({"steps": [{"op": "sound", "name": "a b", "src": "../audio/chime.wav"}]}, "name"),
            ({"steps": [{"op": "explode", "name": "x"}]}, "op"),
            ({"steps": [{"tool": "texcook", "op": "x"}]}, "tool"),
            ({"steps": [{"op": "cue", "name": "c", "sounds": ["chime"], "positional": [1, 2]},
                        {"op": "sound", "name": "chime", "src": "../audio/chime.wav"}]}, "positional"),
        ]
        for extra, frag in bad:
            with self.subTest(frag):
                p = _mod(self.root, extra.pop("steps", BASIC_STEPS), extra, sources=False)
                with self.assertRaises(recipe.RecipeError) as cm:
                    recipe.run(p, None, NATIVE, log=lambda m: None)
                self.assertIn(frag, str(cm.exception))

    def test_clipping_low_snr_and_extreme_gain_warn_instead_of_refusing(self):
        # Uncorrelated full-scale +/-32768 binary noise exceeds QOA's max quantizer step (14336), yielding SNR < 6 dB.
        rnd = random.Random(1)
        tones.write_wav(self.root / "audio" / "low_snr.wav", 48000,
                        [[(32767 if rnd.randrange(2) else -32768) / 32768.0 for _ in range(4800)]])
        steps = [
            {"op": "sound", "name": "clipped", "src": "../audio/chime.wav", "gain": 30},
            {"op": "sound", "name": "hot", "src": "../audio/chime.wav", "gain": 60},
            {"op": "sound", "name": "quiet", "src": "../audio/chime.wav", "gain": -120},
            {"op": "sound", "name": "norm_low", "src": "../audio/chime.wav", "normalize": -110},
            {"op": "sound", "name": "low_snr", "src": "../audio/low_snr.wav"},
            {"op": "cue", "name": "loud", "sounds": ["clipped"], "volume": 2.5, "pitchRandomness": 1.5},
        ]
        p = _mod(self.root, steps, sources=False)
        r = recipe.run(p, None, NATIVE, update_manifest=True, log=lambda m: None)
        self.assertTrue(r["ok"], json.dumps(r["steps"], indent=1)[:3000])
        by_name = {o["name"]: o for s in r["steps"] for o in s["outputs"]}
        self.assertNotIn("clipping_below_0.1%", by_name["clipped"]["checks"])
        self.assertTrue(any("clipped" in w for w in by_name["clipped"]["warnings"]), by_name["clipped"]["warnings"])
        self.assertTrue(any("gain" in w and "60" in w for w in by_name["hot"]["warnings"]), by_name["hot"]["warnings"])
        self.assertTrue(any("gain" in w and "-120" in w for w in by_name["quiet"]["warnings"]), by_name["quiet"]["warnings"])
        self.assertTrue(any("normalize" in w and "-110" in w for w in by_name["norm_low"]["warnings"]), by_name["norm_low"]["warnings"])
        self.assertNotIn("snr_above_6dB", by_name["low_snr"]["checks"])
        self.assertLess(by_name["low_snr"]["snr_db"], 6.0)
        self.assertTrue(any("very low fidelity" in w for w in by_name["low_snr"]["warnings"]), by_name["low_snr"]["warnings"])
        self.assertTrue(any("volume" in w for w in by_name["loud"]["warnings"]), by_name["loud"]["warnings"])
        self.assertTrue(any("pitchRandomness" in w for w in by_name["loud"]["warnings"]), by_name["loud"]["warnings"])
        # IEEE-754 double overflow in gain scaling still fails (format/arithmetic ceiling)
        p_ov = _mod(self.root, [{"op": "sound", "name": "ov", "src": "../audio/chime.wav", "gain": 7000}], sources=False)
        with self.assertRaises(recipe.RecipeError):
            recipe.run(p_ov, None, NATIVE, log=lambda m: None)

    def test_a_number_the_cue_cannot_hold_is_named(self):
        chime = {"op": "sound", "name": "chime", "src": "../audio/chime.wav"}
        for field, bad in (("volume", 1e39), ("volume", 10 ** 400), ("pitch", -1e39), ("sleep", 1e10), ("positional", {"min": 1, "max": 1e39}), ("maxCount", 2 ** 32)):
            with self.subTest(field=field, value=repr(bad)[:20]):
                p = _mod(self.root, [chime, {"op": "cue", "name": "c", "sounds": ["chime"], field: bad}], sources=False)
                with self.assertRaises(recipe.RecipeError) as e:
                    recipe.run(p, None, NATIVE, log=lambda m: None)
                self.assertIn(field, str(e.exception))

    def test_mixed_recipe_runs_only_sound_steps(self):
        steps = [{"tool": "modelcook", "op": "model", "gltf": "src/x.gltf", "base": "bronze"}] + \
                [dict(s, tool="soundcook") for s in BASIC_STEPS[:2]]
        p = _mod(self.root, steps, {"tool": "modelcook", "inputs": {"bronze": {"guid": NS, "type": "keen::RenderModel"}}},
                 sources=False)
        doc = recipe.load(p)
        self.assertEqual([i for i, _ in recipe.own_steps(doc)], [1, 2])
        self.assertEqual(recipe.other_tools(doc), ["modelcook"])
        self.assertEqual(recipe.report_name(doc), "cook-report.soundcook.json")
        r = recipe.run(p, None, NATIVE, update_manifest=True, log=lambda m: None)
        self.assertTrue(r["ok"])
        self.assertEqual(r["inputs"], {})                          # the model input is modelcook's business
        self.assertTrue((self.root / "assets" / "cooked" / "cook-report.soundcook.json").exists())
        self.assertFalse((self.root / "assets" / "cooked" / "cook-report.json").exists())
        self.assertEqual([s["step"] for s in r["steps"]], [1, 2])


def _synthetic_game(d, server=False):
    """A KFC with one vanilla Ui cue (+ its sound) and one vanilla voice-over, layouts from the bundled reflection."""
    from test_kfc import build_kfc
    t = R.load_bundled()
    snd_guid, cue_guid, vo_guid = ("aaaaaaaa-0000-4000-8000-000000000001", "aaaaaaaa-0000-4000-8000-000000000002",
                                   "aaaaaaaa-0000-4000-8000-000000000003")
    q = S.encode_qoa([sine(2000, 800)])
    sd, _ = R.sound_desc(2000, 1, q, "vanilla_click")
    cue = R.cue_defaults(1, "Ui")
    cue.update(volume=0.375, pitchRandomness=0.055, maxCount=5, entries=[R.entry(snd_guid)])
    vo = R.vo_desc([cue_guid, cue_guid, R.NULL_GUID, R.NULL_GUID, cue_guid], [0, 0, 0, 0, 0])
    res = [(vo_guid, t.get(R.VO)["hash"], 0, R.encode(t, R.VO, vo))]
    if not server:
        res = [(snd_guid, t.get(R.SOUND)["hash"], 0, R.encode(t, R.SOUND, sd)),
               (cue_guid, t.get(R.CUE)["hash"], 0, R.encode(t, R.CUE, cue))] + res
    build_kfc(d, res, [b"unused"], chunk_size=4096)
    k = Kfc(d)
    kb = bytearray((d / "test.kfc").read_bytes())
    vo_ = struct.unpack_from("<I", kb, 0x80)[0] + 0x80
    for i, (h, _) in enumerate(sorted(k.bundles.items())):
        struct.pack_into("<I", kb, vo_ + 12 * i, t.get(h)["layout"])
    k.close()
    name = "test_server" if server else "test"
    if server:
        for f in list(d.glob("test*")):
            f.rename(d / f.name.replace("test", "test_server", 1))
    (d / f"{name}.kfc").write_bytes(bytes(kb))
    return snd_guid, cue_guid, vo_guid


def naming(folder, root):
    """The files under `folder` whose bytes hold `root`, a folder of this computer, in either of its spellings."""
    needles = {str(root), str(Path(root).resolve())}
    needles |= {json.dumps(n)[1:-1] for n in needles}
    return sorted(f.relative_to(folder).as_posix() for f in Path(folder).rglob("*") if f.is_file() and any(n.encode() in f.read_bytes() for n in needles))


class OverrideTests(unittest.TestCase):
    """Overrides against a synthetic game (nothing from the real one)."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)  # run after the game archives close
        base = Path(self.tmp.name)
        self.game_dir = base / "game"
        self.game_dir.mkdir()
        self.snd, self.cue, self.vo = _synthetic_game(self.game_dir)
        self.root = base / "mod"
        self.steps = [
            {"op": "sound", "name": "chime", "src": "../audio/chime.wav", "channels": "mono"},
            {"op": "cue", "name": "click", "base": "click", "guid": "@click", "mode": "override", "sounds": ["chime"],
             "pitchRandomness": 0},
            {"op": "cue", "name": "click_plus", "base": "click", "addSounds": ["chime"], "volume": 0.9},
            {"op": "cue", "name": "vanilla_mix", "sounds": ["@click_sound", "chime"]},
            {"op": "voiceover", "name": "line", "base": "line", "guid": "@line", "fallback": None,
             "languages": {"de": ["../audio/de.wav"]}},
        ]
        self.inputs = {"click": {"guid": self.cue, "type": R.CUE}, "click_sound": {"guid": self.snd, "type": R.SOUND},
                       "line": {"guid": self.vo, "type": R.VO}}
        self.path = _mod(self.root, self.steps, {"inputs": self.inputs})

    def test_client(self):
        g = recipe.Game(self.game_dir)
        self.addCleanup(g.close)
        self.assertEqual(g.side, "client")
        r = recipe.run(self.path, g, NATIVE, update_manifest=True, log=lambda m: None)
        self.assertTrue(r["ok"], json.dumps(r["steps"], indent=1)[:3000])
        t = R.load_bundled()
        sub = self.root / "assets" / "cooked" / "sound"
        chime = str(uuid.uuid5(uuid.UUID(NS), "sound:chime"))
        c = R.decode(t, R.CUE, (sub / "click.cue.bin").read_bytes())
        self.assertEqual((c["scene"], c["volume"], c["maxCount"], c["pitchRandomness"]), ("Ui", 0.375, 5, 0.0))
        self.assertEqual([e["value"]["sound"] for e in c["entries"]], [chime])
        c2 = R.decode(t, R.CUE, (sub / "click_plus.cue.bin").read_bytes())
        self.assertEqual([e["value"]["sound"] for e in c2["entries"]], [self.snd, chime])
        self.assertAlmostEqual(c2["volume"], 0.9, places=6)
        modes = {o["name"]: (o["mode"], o["checks"]) for s in r["steps"] for o in s["outputs"]}
        self.assertEqual(modes["click"][0], "override")
        self.assertTrue(modes["click"][1]["mode_override"])
        self.assertEqual(modes["click_plus"][0], "new")
        self.assertTrue(modes["vanilla_mix"][1]["takes_exist"])
        # a vanilla voice-over with its German slot replaced; en and zh keep the vanilla cue, fr/es stay empty
        v = R.decode(t, R.VO, (sub / "line.vo.bin").read_bytes())
        self.assertEqual(v["languages"], [self.cue, str(uuid.uuid5(uuid.UUID(NS), "cue:line.de")), R.NULL_GUID,
                                          R.NULL_GUID, self.cue])
        self.assertEqual(modes["line"][0], "override")

    def test_nothing_it_writes_names_a_folder_of_this_computer(self):
        g = recipe.Game(self.game_dir)
        self.addCleanup(g.close)
        r = recipe.run(self.path, g, NATIVE, update_manifest=True, log=lambda m: None)
        self.assertTrue(r["ok"], json.dumps(r["steps"], indent=1)[:3000])
        for folder in (self.tmp.name, REPO):
            self.assertEqual(naming(self.root, folder), [], folder)
        rep = json.loads((self.root / "assets" / "cooked" / "cook-report.json").read_text())
        self.assertEqual((rep["recipe"], rep["game"]["kfc"]), ("assets/cook.json", g.kfc.path.name))
        self.assertEqual(rep["native"] and rep["native"]["path"], NATIVE and Path(NATIVE.path).name)

    def test_dedicated_server_skips_client_only_bases(self):
        sdir = Path(self.tmp.name) / "server"
        sdir.mkdir()
        _synthetic_game(sdir, server=True)
        g = recipe.Game(sdir)
        self.addCleanup(g.close)
        self.assertEqual(g.side, "server")
        r = recipe.run(self.path, g, NATIVE, update_manifest=True, log=lambda m: None)
        self.assertTrue(r["ok"], json.dumps(r["steps"], indent=1)[:3000])
        out = {o["name"]: o for s in r["steps"] for o in s["outputs"]}
        self.assertIn("client-only", out["click"]["skipped"])
        self.assertIn("client-only", r["inputs"]["click"]["why"])
        self.assertTrue(out["line"]["ok"])                     # voice-overs exist on servers too

    def test_server_does_not_search_for_a_sound_helper(self):
        with mock.patch.dict(os.environ, {"KILN_SERVER_COOK": "1"}), \
             mock.patch("sndcook.native.candidates", side_effect=AssertionError("searched for helper")):
            self.assertIsNone(Native.find())

    def test_server_does_not_decode_client_pcm(self):
        sdir = Path(self.tmp.name) / "server"
        sdir.mkdir()
        _synthetic_game(sdir, server=True)
        g = recipe.Game(sdir)
        self.addCleanup(g.close)
        with mock.patch.object(recipe, "_cook_pcm", wraps=recipe._cook_pcm) as encode:
            r = recipe.run(self.path, g, None, update_manifest=True, log=lambda m: None)
            self.assertTrue(r["ok"])
            encode.assert_not_called()
        self.assertFalse(any((self.root / "assets/cooked").rglob("*.qoa")))

    def test_server_probe_reads_only_fixed_wave_header_fields(self):
        data = b"RIFF" + bytes(4) + b"WAVEfmt " + struct.pack("<I", 1000000)
        stream = io.BytesIO(data)
        with mock.patch("builtins.open", return_value=stream), mock.patch.object(stream, "read", wraps=stream.read) as read:
            self.assertIsNone(P._probe_wav("test.wav", 0, 0))
            self.assertLessEqual(max(c.args[0] for c in read.call_args_list), 24)

    def test_dedicated_server_without_native_helper_skips_non_48k_and_compressed_audio(self):
        """A dedicated server ships no kiln-soundcook.exe: non-48kHz WAV, FLAC, OGG and MP3 sounds must not fail the
        server cook, must keep shipped client assets.json untouched, and must still write audio.json and voiceovers."""
        sdir = Path(self.tmp.name) / "server-nonative"
        sdir.mkdir()
        _synthetic_game(sdir, server=True)
        g = recipe.Game(sdir)
        self.addCleanup(g.close)
        mod = Path(self.tmp.name) / "mod-server-audio"
        (mod / "audio").mkdir(parents=True)
        (mod / "assets").mkdir(parents=True)
        (mod / "kiln.mod.json").write_text(json.dumps({"id": "srv-audio", "name": "SrvAudio", "version": "1.0.0"}))
        # 44.1 kHz WAV (0.5 s = 22050 frames), minimal FLAC header (48 kHz mono, 24000 frames = 0.5 s), dummy MP3
        S.write_wav(mod / "audio" / "wav44.wav", 44100, [[0] * 22050])
        streaminfo = bytearray(34)
        packed = (48000 << 44) | (0 << 41) | (15 << 36) | 24000
        streaminfo[10:18] = packed.to_bytes(8, "big")
        (mod / "audio" / "clip.flac").write_bytes(b"fLaC" + bytes([0x80, 0, 0, 34]) + bytes(streaminfo))
        (mod / "audio" / "music.mp3").write_bytes(b"ID3" + b"\x00" * 32)
        doc = {
            "format": 1, "tool": "soundcook", "out": "cooked", "guidNamespace": NS,
            "steps": [
                {"op": "sound", "name": "w44", "src": "../audio/wav44.wav", "cue": {"loop": True, "pitch": 0.9}},
                {"op": "sound", "name": "fl", "src": "../audio/clip.flac", "cue": True},
                {"op": "sound", "name": "m3", "src": "../audio/music.mp3", "cue": {"scene": "Music"}},
                {"op": "voiceover", "name": "narr", "narration": True, "languages": {"en": ["../audio/clip.flac"]}, "fallback": "en"},
                {"op": "voiceover", "name": "talk", "narration": False, "languages": {"en": ["../audio/music.mp3"]}, "fallback": "en"},
            ],
        }
        rpath = mod / "assets" / "cook.json"
        rpath.write_text(json.dumps(doc, indent=2))
        # pre-existing client manifest entries for client-only sounds/cues must be preserved untouched
        client_entries = [
            {"kind": "resource", "guid": str(uuid.uuid5(uuid.UUID(NS), "sound:w44")), "type": R.SOUND, "part": 0,
             "file": "cooked/sound/w44.sound.bin", "mode": "new", "side": "client"},
            {"kind": "resource", "guid": str(uuid.uuid5(uuid.UUID(NS), "cue:w44")), "type": R.CUE, "part": 0,
             "file": "cooked/sound/w44.cue.bin", "mode": "new", "side": "client"},
        ]
        (mod / "assets" / "assets.json").write_text(json.dumps({"format": 1, "entries": client_entries}, indent=2) + "\n")
        r = recipe.run(rpath, g, None, update_manifest=True, log=lambda m: None)
        self.assertTrue(r["ok"], json.dumps(r["steps"], indent=1)[:3000])
        self.assertFalse((mod / "assets/cooked/sound/w44.sound.bin").exists())
        self.assertFalse((mod / "assets/cooked/sound/w44.cue.bin").exists())
        self.assertTrue((mod / "assets/cooked/sound/narr.vo.bin").is_file())
        self.assertTrue((mod / "assets/cooked/sound/talk.vo.bin").is_file())
        idx = json.loads((mod / "assets/cooked/audio.json").read_text())
        self.assertEqual(idx["cues"]["w44"]["loop"], True)
        self.assertAlmostEqual(idx["cues"]["w44"]["pitch"], 0.9, places=4)
        self.assertEqual(idx["cues"]["w44"]["durationMs"], 500)
        self.assertEqual(idx["cues"]["fl"]["durationMs"], 500)
        self.assertIsNone(idx["cues"]["m3"]["durationMs"])
        self.assertEqual(idx["voiceovers"]["narr"]["durations10ms"][0], 50)
        self.assertEqual(idx["voiceovers"]["talk"]["durations10ms"][0], 0)
        # shipped client entries in assets.json were not treated as stale
        man_files = {e["file"] for e in json.loads((mod / "assets/assets.json").read_text())["entries"]}
        self.assertIn("cooked/sound/w44.sound.bin", man_files)
        self.assertIn("cooked/sound/w44.cue.bin", man_files)
        self.assertIn("cooked/sound/narr.vo.bin", man_files)
        self.assertFalse(recipe.needs_cook(rpath))
        # on a client without kiln-soundcook, non-48kHz WAV still fails (clients need the audio bytes)
        cdir = Path(self.tmp.name) / "client-nonative"
        cdir.mkdir()
        _synthetic_game(cdir, server=False)
        cg = recipe.Game(cdir)
        self.addCleanup(cg.close)
        with self.assertRaises(recipe.RecipeError):
            recipe.run(rpath, cg, None, update_manifest=True, log=lambda m: None)

    def test_missing_input_on_client_is_an_error(self):
        doc = json.loads(self.path.read_text())
        doc["inputs"]["click"]["guid"] = "bbbbbbbb-0000-4000-8000-000000000009"
        self.path.write_text(json.dumps(doc))
        g = recipe.Game(self.game_dir)
        self.addCleanup(g.close)
        with self.assertRaises(recipe.RecipeError):
            recipe.run(self.path, g, NATIVE, log=lambda m: None)


class GoneSoundTests(unittest.TestCase):
    """A game sound an update took away is left out of its cue with a warning; any other missing take fails."""
    GONE, GONE2 = "bbbbbbbb-0000-4000-8000-000000000001", "bbbbbbbb-0000-4000-8000-000000000002"
    TYPO = "aaaaaaaa-0000-4000-8000-00000000000f"

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)  # run after the game archives close
        base = Path(self.tmp.name)
        self.game_dir = base / "game"
        self.game_dir.mkdir()
        self.snd = _synthetic_game(self.game_dir)[0]
        self.root = base / "mod"
        real = GS.FILE
        self.addCleanup(setattr, GS, "FILE", real)
        GS.FILE = base / "game-sounds.bin"   # an earlier build's sounds too: GONE and GONE2
        GS.FILE.write_bytes(b"".join(sorted(map(GS.key, (self.snd, self.GONE, self.GONE2)))))

    def cook(self, cues, inputs=None, extra=()):
        steps = [{"op": "sound", "name": "chime", "src": "../audio/chime.wav", "channels": "mono"}, *extra]
        steps += [{"op": "cue", "name": n, **c} for n, c in cues.items()]
        path = _mod(self.root, steps, {"inputs": inputs or {}})
        g = recipe.Game(self.game_dir)
        self.addCleanup(g.close)
        r = recipe.run(path, g, NATIVE, update_manifest=True, log=lambda m: None)
        return path, r, {o["name"]: o for s in r["steps"] for o in s["outputs"] if o["kind"] == "cue"}

    def takes(self, name):
        data = (self.root / "assets" / "cooked" / "sound" / f"{name}.cue.bin").read_bytes()
        c = R.decode(R.load_bundled(), R.CUE, data)
        return [e["value"]["sound"] for e in c["entries"]], c["avoidRepeatingLastX"], data

    def test_a_gone_game_sound_is_left_out_with_a_warning(self):
        chime = str(uuid.uuid5(uuid.UUID(NS), "sound:chime"))
        cues = {"mix": {"sounds": [self.snd, self.GONE, "chime"], "avoidRepeatingLastX": 2},
                "one": {"sounds": [self.GONE, self.GONE2, self.snd]},
                "by_input": {"sounds": ["@old", "chime"]}}
        inputs = {"old": {"guid": self.GONE2, "type": R.SOUND}}
        _, r, out = self.cook(cues, inputs)
        self.assertTrue(r["ok"], json.dumps(r["steps"], indent=1)[:3000])
        self.assertEqual(self.takes("mix")[:2], ([self.snd, chime], 1))
        self.assertEqual(self.takes("one")[:2], ([self.snd], 0))      # never below 0
        self.assertEqual(self.takes("by_input")[0], [chime])
        self.assertEqual(out["mix"]["warnings"],
                         [f"this game build no longer has 1 of the game's sounds the cue names; it plays without: {self.GONE}"])
        self.assertIn(f"2 of the game's sounds the cue names; it plays without: {self.GONE}, {self.GONE2}",
                      out["one"]["warnings"][0])
        first = [self.takes(n)[2] for n in cues]
        self.cook(cues, inputs)
        self.assertEqual([self.takes(n)[2] for n in cues], first)     # the same build, the same bytes

    def test_the_index_of_a_cue_that_lost_a_take(self):
        """audio.json is all a dedicated server knows of a cue: its takes, their length and its pitch are the cooked cue's."""
        _, r, _ = self.cook({"left": {"sounds": [self.GONE, self.snd, "chime"], "pitch": 0.7, "pitchRandomness": 0.1},
                             "plain": {"sounds": [self.snd, "chime"], "pitch": 0.7, "pitchRandomness": 0.1}})
        self.assertTrue(r["ok"])
        cues = json.loads((self.root / "assets" / "cooked" / "audio.json").read_text())["cues"]
        self.assertEqual(cues["left"]["takes"], self.takes("left")[0])
        self.assertGreater(cues["left"]["durationMs"], 0)
        for k in ("takes", "durationMs", "pitch", "pitchRandomness"):
            self.assertEqual(cues["left"][k], cues["plain"][k], k)
        self.assertEqual((cues["left"]["pitch"], cues["left"]["pitchRandomness"]), (0.7, 0.1))

    def test_the_warning_is_in_the_cooks_output(self):
        path, _, _ = self.cook({"mix": {"sounds": [self.GONE, "chime"]}})
        out = io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(io.StringIO()):
            rc = soundcook.main(["--game", str(self.game_dir), "--no-native", "recipe", str(path), "--update-manifest"])
        self.assertEqual(rc, 0, out.getvalue())
        self.assertIn(f"  warning: this game build no longer has 1 of the game's sounds the cue names; it plays without: "
                      f"{self.GONE}", out.getvalue())

    def test_what_is_not_a_game_sound_still_fails(self):
        own = str(uuid.uuid5(uuid.UUID(NS), "sound:not_cooked"))     # a sound of the mod's own that is missing
        for label, bad in (("typo", self.TYPO), ("the mod's own", own)):
            with self.subTest(label):
                _, r, out = self.cook({"c": {"sounds": [self.snd, self.GONE, bad]}})
                self.assertFalse(r["ok"])
                self.assertFalse(out["c"]["checks"]["takes_exist"])
                self.assertIn(f"not a sound of the game or of this recipe (a mistyped GUID?): {bad}", out["c"]["warnings"])
                self.assertEqual(self.takes("c")[0], [self.snd, bad])
        with self.subTest("a name"), self.assertRaisesRegex(recipe.RecipeError, "not a sound of this recipe"):
            self.cook({"c": {"sounds": ["chmie"]}})

    def test_no_take_left_still_fails(self):
        _, r, out = self.cook({"c": {"sounds": [self.GONE, self.GONE2]}})
        self.assertFalse(r["ok"])
        self.assertFalse(out["c"]["checks"]["takes_exist"])
        self.assertIn(f"none of the cue's takes left: {self.GONE}, {self.GONE2}", out["c"]["warnings"][0])

    def test_other_missing_inputs_still_stop_the_cook(self):
        old = {"old": {"guid": self.GONE, "type": R.SOUND}}
        with self.assertRaisesRegex(recipe.RecipeError, "is not in"):
            self.cook({"c": {"sounds": ["@typo", "chime"]}}, {"typo": {"guid": self.TYPO, "type": R.SOUND}})
        with self.assertRaisesRegex(recipe.RecipeError, "is not in"):   # a step's own guid, not a take
            self.cook({}, old, extra=[{"op": "sound", "name": "swap", "src": "../audio/t1.wav", "guid": "@old",
                                       "mode": "override"}])

    def test_a_missing_or_damaged_list_never_stops_a_cook_that_needs_none(self):
        key = GS.key(self.GONE)
        for label, data in (("missing", None), ("empty", b""), ("cut short", key + key[:3])):
            with self.subTest(label):
                GS.FILE.unlink(missing_ok=True)
                if data is not None:
                    GS.FILE.write_bytes(data)
                GS.load.cache_clear()
                self.assertTrue(self.cook({"c": {"sounds": [self.snd, "chime"]}})[1]["ok"])
                self.assertEqual(GS.had(self.GONE), label == "cut short")   # its whole keys still count
                self.assertFalse(GS.had(self.TYPO))
        GS.FILE.unlink()
        GS.FILE.mkdir()     # there, but not readable as a file
        GS.load.cache_clear()
        _, r, out = self.cook({"c": {"sounds": [self.snd, self.GONE]}})
        self.assertFalse(out["c"]["checks"]["takes_exist"])     # as before there was a list: a failed check, no crash

    def test_each_take_keeps_its_own_chance(self):
        _, r, out = self.cook({"c": {"sounds": [{"sound": self.snd, "chance": 0.25}, {"sound": self.GONE, "chance": 0.5},
                                                {"sound": "chime", "chance": 0.75}], "avoidRepeatingLastX": 1}})
        self.assertTrue(r["ok"])
        c = R.decode(R.load_bundled(), R.CUE, self.takes("c")[2])
        chime = str(uuid.uuid5(uuid.UUID(NS), "sound:chime"))
        self.assertEqual([(e["value"]["sound"], e["value"]["chance"]) for e in c["entries"]], [(self.snd, 0.25), (chime, 0.75)])
        self.assertEqual(c["avoidRepeatingLastX"], 1)

    def test_a_damaged_list_is_not_replaced(self):
        path = Path(self.tmp.name) / "list.bin"
        path.write_bytes(GS.key(self.GONE) + b"abc")
        with self.assertRaisesRegex(ValueError, "restore it"):
            GS.add(self.game_dir, path)
        self.assertEqual(path.read_bytes(), GS.key(self.GONE) + b"abc")

    def test_the_list_only_grows_and_ships(self):
        path = Path(self.tmp.name) / "list.bin"
        path.write_bytes(GS.key(self.GONE))
        self.assertEqual(GS.add(self.game_dir, path), (1, 1, 2))
        self.assertEqual(GS.add(self.game_dir, path), (1, 0, 2))
        self.assertEqual(GS.load(path), {GS.key(self.GONE), GS.key(self.snd)})
        shipped = (TOOL / "types" / "game-sounds.bin").read_bytes()
        keys = [shipped[i:i + GS.SIZE] for i in range(0, len(shipped), GS.SIZE)]
        self.assertEqual(len(shipped) % GS.SIZE, 0)
        self.assertGreater(len(keys), 16000)
        self.assertEqual(keys, sorted(set(keys)))


@unittest.skipUnless(HAVE_CLIENT, "no client folder copy: set KILN_TEST_GAME")
class GameTests(unittest.TestCase):
    """Against the installed client, read only. Nothing from the game is written outside the temp dir."""

    @classmethod
    def setUpClass(cls):
        cls.game = recipe.Game(GAME)
        cls.t = cls.game.types

    @classmethod
    def tearDownClass(cls):
        cls.game.close()

    def test_bundled_reflection_matches_the_game(self):
        bundled = R.load_bundled()
        self.assertEqual(R.layouts(bundled), R.layouts(self.t),
                         "the client's sound types changed: refresh types/sound-types.json (kfc.py types --closure)")

    def test_vanilla_resources_reencode_with_the_bundled_types(self):
        bt = R.load_bundled()
        k = self.game.kfc
        for tn in (R.SOUND, R.CUE, R.VO):
            keys = k.resources_of_type(self.t.get(tn)["hash"])
            self.assertGreater(len(keys), 1000, tn)
            for key in keys[::25]:
                data = k.read(key)
                self.assertTrue(R.roundtrip(bt, tn, data), f"{tn} {key.guid}")

    @unittest.skipUnless(NATIVE, "kiln-soundcook not built")
    def test_native_encoder_reproduces_game_slices(self):
        k = self.game.kfc
        keys = k.resources_of_type(self.t.get(R.SOUND)["hash"])
        picked, seen = [], set()
        for key in keys:
            s = R.decode(self.t, R.SOUND, k.read(key))
            if s["format"] != "FramelessQOA" or not 20000 < s["frameCount"] < 120000:
                continue
            kind = (s["channelConfiguration"], isinstance(s["data"], dict) and bool(s["data"].get("bytes")))
            if kind not in seen:
                seen.add(kind)
                picked.append(s)
            if len(picked) == 4:
                break
        self.assertGreaterEqual(len(picked), 3)
        # Re-encoding decoded audio can tie: two scale factors reconstruct a slice perfectly (rank 0) and the game's
        # encoder, which saw the original audio, took the larger one; the reference keeps the first. Over a 613-sound
        # sample 418 match exactly and every mismatch looked at was such a tie, so most picks must match.
        exact = 0
        for s in picked:
            ch, n = S.CHANNELS[s["channelConfiguration"]], s["frameCount"]
            data = S.sound_bytes(k, s)
            pcm = S.decode_qoa(data, n, ch)
            ours = NATIVE.encode(P.to_bytes(inter(pcm)), ch)
            body = (math.ceil(n / 20) - 1) * 8 * ch               # all but the padded last slice of each channel
            if ours[:body] == data[:body]:
                exact += 1
                # the last slices decode to the same samples (only their unused padding residuals may differ)
                self.assertEqual(S.decode_qoa(ours, n, ch), pcm, s["debugName"])
        self.assertGreaterEqual(exact, len(picked) - 1, [s["debugName"] for s in picked])

    def test_sample_recipe_cooks_with_its_override(self):
        with tempfile.TemporaryDirectory() as d:
            mod = Path(d) / "SoundSample"
            shutil.copytree(SAMPLE, mod, ignore=shutil.ignore_patterns("cooked", "bin", "obj"))
            r = recipe.run(mod / "assets" / "cook.json", self.game, NATIVE, log=lambda m: None)
            self.assertTrue(all(s["ok"] for s in r["steps"]), json.dumps(r["steps"], indent=1)[:3000])
            self.assertFalse(r["manifest"]["missing"] or r["manifest"]["mismatched"] or r["manifest"]["stale"],
                             "mods/samples/SoundSample/assets/assets.json is out of date: run build-assets.sh")
            out = {o["name"]: o for s in r["steps"] for o in s["outputs"]}
            self.assertEqual(out["dialog_confirm"]["mode"], "override")
            self.assertTrue(out["dialog_confirm"]["checks"]["mode_override"])
            c = R.decode(self.t, R.CUE, (mod / "assets" / "cooked" / "sound" / "dialog_confirm.cue.bin").read_bytes())
            v = R.decode(self.t, R.CUE, self.game.read(self.t, "b096387a-cc73-475a-bacd-69ce8cad9fc9", R.CUE))
            for f in ("scene", "volume", "maxCount", "stealingMode", "priority"):
                self.assertEqual(c[f], v[f], f)
            self.assertEqual(c["pitchRandomness"], 0.0)


if __name__ == "__main__":
    unittest.main()
