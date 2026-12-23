#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only: feature playeranim.draw_time on client game exes; no game code is executed.

  python3 -I draw_time_sigdb_test.py --exe <enshrouded.exe> [--exe ...]

On every exe: the pattern matches once; both programs that evaluate an animation graph call that function; the clock and the period it
multiplies are the world's own (the two constants the core reads the world's tick by, seen from the view); and, where a build record lists the
feature, its address is this one."""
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

SITE = "playeranim/ViewTime"
OFFSETS = {"playeranim/view.kind": 0xA1, "playeranim/view.time": 0x78, "playeranim/view.clock": 0x6C, "playeranim/view.period": 0x50}
PROGRAMS = ("client_update_animation_graph_2", "server_update_animation_graph_2")


def program_updates(exe, image, names):
    _, register = catalog.resolve_register_program(exe, "client")
    out = {}
    for site, _how in catalog.registrations(image, register):
        descriptor = catalog.descriptor_at(image, site)
        if descriptor is None:
            continue
        try:
            program = catalog.read_descriptor(image, descriptor)
        except Exception:  # a registration whose descriptor is built at run time
            continue
        if program["name"] in names:
            out[program["name"]] = struct.unpack_from("<Q", image.img, descriptor + 0x10)[0] - image.base
    return out


def calls(image, start, target, size=0x1800):
    """Whether one of the code's calls from `start` on goes to `target`."""
    body = image.img[start:start + size]
    return any(body[i] == 0xE8 and start + i + 5 + struct.unpack_from("<i", body, i + 1)[0] == target for i in range(len(body) - 5))


class DrawTimeTest(unittest.TestCase):
    def test_client_exes(self):
        doc = next(d for name, d, _ in compose("client") if name == "playeranim.json")
        core = json.loads((ROOT / "sigdb/symbols/client.json").read_text())
        for path in self.args.exe:
            with self.subTest(exe=path):
                image = Image(path)
                resolver = Resolver(image, doc)
                hits = resolver.scan(parse(doc["symbols"][SITE]["find"][0]["pattern"])[0], resolver.text_lo, resolver.text_hi, limit=100)
                self.assertEqual(len(hits), 1, f"not unique: {[hex(h) for h in hits]}")
                symbols, constants, features = resolver.run()
                self.assertTrue(features["playeranim.draw_time"], {n: s for n, s in symbols.items() if not s["ok"]})
                self.assertEqual({n: constants[n]["value"] for n in OFFSETS}, OFFSETS)
                updates = program_updates(path, image, PROGRAMS)
                self.assertEqual(sorted(updates), sorted(PROGRAMS))
                for name, start in updates.items():
                    self.assertTrue(calls(image, start, hits[0]), f"{name} ({start:#x}) asks another function for its time")
                _, world, _ = Resolver(image, core).run()
                self.assertEqual(world["storage.clock"]["value"] - constants["playeranim/view.clock"]["value"],
                                 world["storage.clock_period"]["value"] - constants["playeranim/view.period"]["value"], "another world's clock")
                record = ROOT / f"sigdb/builds/client/{hashlib.sha256(Path(path).read_bytes()).hexdigest()}.json"
                listed = json.loads(record.read_text()) if record.exists() else {}
                if listed.get("features", {}).get("playeranim.draw_time"):
                    self.assertEqual(listed["symbols"][SITE], hex(hits[0]))
                print(f"{path}: {SITE} {hits[0]:#x}; record lists playeranim.draw_time: {bool(listed.get('features', {}).get('playeranim.draw_time'))}", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", action="append", required=True)
    DrawTimeTest.args = parser.parse_args()
    unittest.main(argv=[sys.argv[0]], verbosity=2)
