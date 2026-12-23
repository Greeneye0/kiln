#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only: feature audio.pitch on client game exes; no game code is executed.

  python3 -I pitch_sigdb_test.py --exe <enshrouded.exe> [--exe ...]

On every exe: the setter's pattern matches once, it writes a voice's pitch, the instance's three voice ids are where
SoundSetPosition reads them, and, where a build record lists the feature, its addresses are these."""
import argparse
import hashlib
import json
from pathlib import Path
import sys
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image
from sides import compose
from sigdb_check import Resolver, parse

VOICES = {"audio/inst.voice": 0x34, "audio/inst.voice2": 0x38, "audio/inst.voice3": 0x3c}


class PitchQualificationTest(unittest.TestCase):
    def test_client_exes(self):
        doc = next(d for name, d, _ in compose("client") if name == "audio.json")
        for path in self.args.exe:
            with self.subTest(exe=path):
                image = Image(path)
                resolver = Resolver(image, doc)
                pattern = parse(doc["symbols"]["audio/VoiceSetPitch"]["find"][0]["pattern"])[0]
                hits = resolver.scan(pattern, resolver.text_lo, resolver.text_hi, limit=100)
                self.assertEqual(len(hits), 1, f"audio/VoiceSetPitch is not unique: {[hex(h) for h in hits]}")
                symbols, constants, features = resolver.run()
                self.assertTrue(features["audio.pitch"], {n: s for n, s in symbols.items() if not s["ok"]})
                for name, offset in VOICES.items():
                    self.assertEqual(constants[name]["value"], offset, name)
                body = image.img[hits[0]:hits[0] + 0x138]
                self.assertEqual(body.count(bytes.fromhex("F3 0F 11 77 34")), 1, "one write of the voice's pitch (+0x34)")
                sha = hashlib.sha256(Path(path).read_bytes()).hexdigest()
                record = ROOT / f"sigdb/builds/client/{sha}.json"
                listed = json.loads(record.read_text()) if record.exists() else {}
                if listed.get("features", {}).get("audio.pitch"):
                    self.assertEqual(listed["symbols"]["audio/VoiceSetPitch"], hex(hits[0]))
                print(f"{path}: VoiceSetPitch {hits[0]:#x}, record lists audio.pitch: "
                      f"{bool(listed.get('features', {}).get('audio.pitch'))}", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", action="append", required=True)
    PitchQualificationTest.args = parser.parse_args()
    unittest.main(argv=[sys.argv[0]], verbosity=2)
