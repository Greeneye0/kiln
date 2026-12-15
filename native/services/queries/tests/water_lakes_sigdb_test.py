#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""kiln.queries water lakes (sigdb queries.water_lakes, since 0.2.0-dev.33.7) on explicit, read-only executable copies.

    python3 -I native/services/queries/tests/water_lakes_sigdb_test.py --exe <enshrouded_server.exe> --exe <enshrouded.exe> ...

Checked: every pattern of water-lakes.json matches once on every pinned build (server 26430253..27410843 and client
26430625..27410447); the symbols and constants resolve to the pinned values (including the 26430xxx -> 27054xxx
sim_state lake-vector offset shift from 0x1420/0x1428 to 0x1460/0x1468); and breaking any pattern of water-lakes.json
turns off queries.water_lakes alone without affecting queries.water or queries.water_write. No executable is launched
or modified; mutations change an in-memory image only.
"""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import struct
import sys
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))

from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

FILES = ("queries-water.json", "water-write.json", "water-lakes.json")
READ, WRITE, LAKES = "queries.water", "queries.water_write", "queries.water_lakes"
SYMBOLS = (
    "WaterJobsWait",
    "WaterLakeStep",
    "WaterLakeCalc",
    "WaterRegisterLake",
    "WaterFindLake",
    "WaterDispensersLoop",
    "WaterDispenserTick",
    "WaterKeepLakeDisp",
)

# steam build -> (side, RVAs in SYMBOLS order, (lakes_data, lakes_count))
PINNED = {
    26430253: ("server", (0x5db870, 0x86d570, 0x869b50, 0x88cbf0, 0x8a63e0, 0x9058b0, 0x907ca0, 0x8bcce0), (0x1420, 0x1428)),
    27054986: ("server", (0x5df3f0, 0x8787b0, 0x874d90, 0x898b10, 0x8b39d0, 0x9161f0, 0x918870, 0x8cb160), (0x1460, 0x1468)),
    27094742: ("server", (0x5df350, 0x878d40, 0x875320, 0x8990a0, 0x8b3f60, 0x916780, 0x918e00, 0x8cb6f0), (0x1460, 0x1468)),
    27235125: ("server", (0x5df360, 0x878bd0, 0x8751b0, 0x898f30, 0x8b3df0, 0x916610, 0x918c90, 0x8cb580), (0x1460, 0x1468)),
    27410843: ("server", (0x5df3c0, 0x878db0, 0x875390, 0x899110, 0x8b3fd0, 0x9167f0, 0x918e70, 0x8cb760), (0x1460, 0x1468)),
    26430625: ("client", (0x8f0b30, 0x10e8620, 0x10e4c00, 0x1107480, 0x1120970, 0x117ecd0, 0x11810c0, 0x1137070), (0x1420, 0x1428)),
    27054636: ("client", (0x8f6f30, 0x11112b0, 0x110d890, 0x1130df0, 0x114b9b0, 0x11ad060, 0x11af6e0, 0x1162f40), (0x1460, 0x1468)),
    27063612: ("client", (0x8f6ea0, 0x1111d90, 0x110e370, 0x11318d0, 0x114c490, 0x11adb40, 0x11b01c0, 0x1163a20), (0x1460, 0x1468)),
    27093864: ("client", (0x8f6fa0, 0x1111310, 0x110d8f0, 0x1130e50, 0x114ba10, 0x11ad0c0, 0x11af740, 0x1162fa0), (0x1460, 0x1468)),
    27234833: ("client", (0x8f7390, 0x1111840, 0x110de20, 0x1131380, 0x114bf40, 0x11ad5f0, 0x11afc70, 0x11634d0), (0x1460, 0x1468)),
    27410447: ("client", (0x8f7420, 0x1111a90, 0x110e070, 0x11315d0, 0x114c190, 0x11ad840, 0x11afec0, 0x1163720), (0x1460, 0x1468)),
}

COMMON_CONSTANTS = {
    "queries/water.lake_busy": 0x3E5D8,
    "queries/water.lake_resume": 0x720,
    "queries/water.sim_jobs": 0x08,
    "queries/water.jobs_queue": 0x08,
    "queries/water.job_lock": 0x148,
    "queries/water.job_queued": 0x1A0,
    "queries/water.job_active": 0x1C0,
    "queries/water.lake_sim_state": 0x40,
    "queries/water.lake_max_cell": 0x08,
    "queries/water.lake_columns": 0x1C,
    "queries/water.lake_extent": 0x20,
    "queries/water.lake_delta": 0x28,
    "queries/water.lake_avg_surface": 0x34,
    "queries/water.lake_max_y": 0x38,
    "queries/water.lake_min_y": 0x3A,
    "queries/water.lake_id": 0x3C,
    "queries/water.lake_deleted": 0x3F,
    "queries/water.lake_keep": 0x40,
    "queries/water.lake_keep_height": 0x44,
    "queries/water.disp_bits": 0x3E4E0,
    "queries/water.disp_cap": 0x3E4E8,
    "queries/water.disp_values": 0x3E518,
    "queries/water.disp_stride": 0x38,
    "queries/water.disp_type": 0x0C,
    "queries/water.disp_volume": 0x14,
    "queries/water.disp_lake": 0x28,
    "queries/water.disp_disabled": 0x30,
}


def side_of(path):
    return "server" if Path(path).name.lower() == "enshrouded_server.exe" else "client"


def doc_for(side):
    doc = {"symbols": {}, "constants": {}, "features": {}}
    lake_doc = None
    found = set()
    for name, d, _ in compose(side):
        if name in FILES:
            found.add(name)
            if name == "water-lakes.json":
                lake_doc = d
            for key in doc:
                doc[key].update(d.get(key, {}))
    assert found == set(FILES), f"{side}: {sorted(set(FILES) - found)} not composed"
    return doc, lake_doc


def changed(image, at):
    raw = bytearray(image.img)
    raw[at] ^= 0xFF
    out = copy.copy(image)
    out.img = bytes(raw)
    return out


class WaterLakesSigdbTest(unittest.TestCase):
    exes = []

    @classmethod
    def setUpClass(cls):
        cls.builds = []
        for path in cls.exes:
            p = Path(path)
            side = side_of(p)
            sha = hashlib.sha256(p.read_bytes()).hexdigest()
            record_path = ROOT / "sigdb" / "builds" / side / f"{sha}.json"
            record = json.loads(record_path.read_text())
            build = record["steam_build"]
            if record["sha256"] != sha or record["side"] != side:
                raise AssertionError(f"{path}: build record mismatch")
            if PINNED.get(build, (None,))[0] != side:
                raise AssertionError(f"{path}: steam build {build} ({side}) is not pinned here")
            image = Image(p)
            doc, lake_doc = doc_for(side)
            cls.builds.append((side, build, image, doc, lake_doc, record, Resolver(image, doc).run()))

    def hits(self, image, doc, symbols, spec):
        resolver = Resolver(image, doc)
        lo, hi = resolver.text_lo, resolver.text_hi
        if "scope" in spec:
            lo = symbols[spec["scope"]["symbol"]]["rva"]
            hi = min(hi, lo + spec["scope"]["size"])
        return resolver.scan(parse(spec["pattern"])[0], lo, hi, limit=1000)

    def test_resolution(self):
        self.assertTrue(self.builds, "no executable given")
        for side, build, image, doc, lake_doc, record, (symbols, constants, features) in self.builds:
            with self.subTest(side=side, build=build):
                self.assertTrue(features.get(LAKES), (build, {n: r for n, r in symbols.items() if not r.get("ok")}))
                self.assertTrue(features.get(READ), build)
                self.assertTrue(features.get(WRITE), build)
                for name, definition in lake_doc["symbols"].items():
                    for spec in definition.get("find", []):
                        self.assertEqual(len(self.hits(image, doc, symbols, spec)), 1, f"{build} {name}: not unique")
                _, want_rvas, (want_data, want_count) = PINNED[build]
                for name, want in zip(SYMBOLS, want_rvas):
                    full = "queries/" + name
                    self.assertTrue(symbols[full]["ok"], (build, full, symbols[full]))
                    self.assertEqual(symbols[full]["rva"], want, f"{build} {full}")
                    if record and "water-lakes" in record.get("services", {}):
                        self.assertEqual(record["symbols"][full], hex(want), f"{build} {full}: record")
                expected = dict(COMMON_CONSTANTS)
                expected["queries/water.lakes_data"] = want_data
                expected["queries/water.lakes_count"] = want_count
                for name, want in expected.items():
                    self.assertTrue(constants[name]["ok"], (build, name, constants[name]))
                    self.assertEqual(constants[name]["value"], want, f"{build} {name}")
                qualified = lake_doc["features"][LAKES]["qualification"]["builds"]
                matches = [q for q in qualified if q["exe_sha256"] == record["sha256"]]
                self.assertEqual(len(matches), int(build in (27235125, 27234833, 27410843, 27410447)))
                for q in matches:
                    self.assertEqual(q["steam_build"], build)
                    guards = {"lake_busy", "lake_resume", "sim_jobs", "jobs_queue", "job_lock", "job_queued", "job_active",
                              "lakes_data", "lakes_count", "lake_keep", "lake_keep_height",
                              "lake_delta", "lake_max_y", "disp_volume", "disp_disabled"}
                    self.assertTrue({"queries/water." + field for field in guards} <= q["constants"].keys())
                    for name, want in q["constants"].items():
                        self.assertEqual(constants[name]["value"], want, name)
                cell = symbols["queries/WaterCellSize"]["rva"]
                self.assertEqual(struct.unpack_from("<f", image.img, cell)[0], 0.5, f"{build}: cell size")
                print(f"RESOLVED {side} {build}: {LAKES}", flush=True)

    def test_each_lake_pattern_turns_off_only_water_lakes(self):
        self.assertTrue(self.builds, "no executable given")
        for side, build, image, doc, lake_doc, _, (symbols, _, features) in self.builds:
            if not (features.get(READ) and features.get(WRITE) and features.get(LAKES)):
                self.fail(f"{build}: all three water features must resolve first")
            cases = []
            for name, definition in lake_doc["symbols"].items():
                for i, spec in enumerate(definition.get("find", [])):
                    cases.append((f"{name}[{i}]", spec))
            self.assertEqual(len(cases), 19)
            for label, spec in cases:
                with self.subTest(build=build, pattern=label):
                    self.assertNotEqual(spec["pattern"].split()[0], "??", label)
                    (at,) = self.hits(image, doc, symbols, spec)
                    _, _, after = Resolver(changed(image, at), doc).run()
                    self.assertEqual(
                        (bool(after.get(READ)), bool(after.get(WRITE)), bool(after.get(LAKES))),
                        (True, True, False),
                        label,
                    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--exe", action="append", required=True, help="an executable copy (repeat)")
    WaterLakesSigdbTest.exes = parser.parse_args().exe
    unittest.main(argv=[sys.argv[0]], verbosity=2)
