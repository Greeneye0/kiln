#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only: feature audio.game_sounds on client game exes; no game code is executed.

  python3 -I game_sounds_sigdb_test.py --exe <enshrouded.exe> [--exe ...]

On every exe: each site's pattern matches once, the notifier site is the game's program handle_notifier_events, a sound
at a place still carries its source entity as the first field of its params, the entry offsets are the ones both FX sound
functions write, and, where a build record lists the feature, its addresses are these."""
import argparse
import hashlib
import json
from pathlib import Path
import struct
import sys
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
sys.path.insert(0, str(ROOT / "tools/typegen"))
import catalog
from peimg import Image
from sides import compose
from sigdb_check import Resolver, parse

SITES = ("audio/FxSoundAt", "audio/FxSoundAttached", "audio/NotifierEvents")
OFFSETS = {"audio/fx.guid": 0x160, "audio/fx.start_time": 0x178}


def program_update(exe, image, name):
    _, register = catalog.resolve_register_program(exe, "client")
    for site, _how in catalog.registrations(image, register):
        descriptor = catalog.descriptor_at(image, site)
        if descriptor is None:
            continue
        try:
            program = catalog.read_descriptor(image, descriptor)
        except Exception:  # a registration whose descriptor is built at run time
            continue
        if program["name"] == name:
            return struct.unpack_from("<Q", image.img, descriptor + 0x10)[0] - image.base
    return None


class GameSoundQualificationTest(unittest.TestCase):
    def test_client_exes(self):
        doc = next(d for name, d, _ in compose("client") if name == "audio.json")
        for path in self.args.exe:
            with self.subTest(exe=path):
                image = Image(path)
                resolver = Resolver(image, doc)
                at = {}
                for site in SITES:
                    pattern = parse(doc["symbols"][site]["find"][0]["pattern"])[0]
                    hits = resolver.scan(pattern, resolver.text_lo, resolver.text_hi, limit=100)
                    self.assertEqual(len(hits), 1, f"{site} is not unique: {[hex(h) for h in hits]}")
                    at[site] = hits[0]
                symbols, constants, features = resolver.run()
                self.assertTrue(features["audio.game_sounds"], {n: s for n, s in symbols.items() if not s["ok"]})
                for name, offset in OFFSETS.items():
                    self.assertEqual(constants[name]["value"], offset, name)
                self.assertEqual(program_update(path, image, "handle_notifier_events"), at["audio/NotifierEvents"])
                body = image.img[at["audio/FxSoundAt"]:at["audio/FxSoundAt"] + 0x140]
                self.assertEqual(body.count(bytes.fromhex("44 8B 06")), 1, "the source entity is read from params+0")
                sha = hashlib.sha256(Path(path).read_bytes()).hexdigest()
                record = ROOT / f"sigdb/builds/client/{sha}.json"
                listed = json.loads(record.read_text()) if record.exists() else {}
                if listed.get("features", {}).get("audio.game_sounds"):
                    for site, address in at.items():
                        self.assertEqual(listed["symbols"][site], hex(address), site)
                print(f"{path}: {', '.join(f'{s} {a:#x}' for s, a in at.items())}; record lists audio.game_sounds: "
                      f"{bool(listed.get('features', {}).get('audio.game_sounds'))}", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", action="append", required=True)
    GameSoundQualificationTest.args = parser.parse_args()
    unittest.main(argv=[sys.argv[0]], verbosity=2)
