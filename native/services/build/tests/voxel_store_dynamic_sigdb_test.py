#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only sigdb qualification of build.voxel_store_dynamic across cached Enshrouded binaries."""
import hashlib
import json
from pathlib import Path
import struct
import sys
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image
from sides import compose
from sigdb_check import HOLE, Resolver

# Reference RVAs for 1.0.2.4 and 1.0.2.5 (VOXELSTORE-DYNAMIC.md §5.3).
KNOWN_RVAS = {
    "client": {
        27234833: {
            "build/VoxelStoreCreate": 0x10D8960,
            "build/TlsfAllocatorDestroy": 0x8C5C80,
            "build/TlsfAddPool": 0x4C1F00,
            "build/TlsfFree": 0x4C2710,
            "build/AllocatorGetStats": 0x8C70F0,
            "build/VoxelUsedBudget": 0x10E1A90,
        },
        27410447: {
            "build/VoxelStoreCreate": 0x10D8AE0,
            "build/TlsfAllocatorDestroy": 0x8C5D10,
            "build/TlsfAddPool": 0x4C1F70,
            "build/TlsfFree": 0x4C2780,
            "build/AllocatorGetStats": 0x8C7180,
            "build/VoxelUsedBudget": 0x10E1C10,
        },
    },
    "server": {
        27235125: {
            "build/VoxelStoreCreate": 0x83F520,
            "build/TlsfAllocatorDestroy": 0x59C2E0,
            "build/TlsfAddPool": 0x24DAF0,
            "build/TlsfFree": 0x24E1F0,
            "build/AllocatorGetStats": 0x59D750,
            "build/VoxelUsedBudget": 0x8486B0,
        },
        27410843: {
            "build/VoxelStoreCreate": 0x83F630,
            "build/TlsfAllocatorDestroy": 0x59C340,
            "build/TlsfAddPool": 0x24DB40,
            "build/TlsfFree": 0x24E240,
            "build/AllocatorGetStats": 0x59D7B0,
            "build/VoxelUsedBudget": 0x8487C0,
        },
    },
}

EXPECTED_CONSTANTS = {
    "build/world.store": 0x1220,
    "build/vstore.alloc": 0x08,
    "build/vstore_params.terraforming_size": 0x18,
    "build/vstore.chunk_map": 0x120,
    "build/vstore.mip_set": 0x5300,
    "build/mip_set.count": 0x38,
    "build/tlsf.heap": 0x08,
    "build/tlsf.parent_alloc": 0x100,
    "build/tlsf.spinlock": 0xF8,
    "build/tlsf.primary_ptr": 0x78,
    "build/tlsf.primary_size": 0x80,
    "build/tlsf.control": 0x08,
    "build/tlsf.stats_live_count": 0xB0,
    "build/tlsf.stats_used": 0xA0,
    "build/tlsf.is_frozen": 0x108,
    "build/tlsf.flags": 0x70,
    "build/heap.name_ptr": 0x08,
    "build/heap.name_len": 0x10,
    "build/heap.pool_count": 0xC8,
    "build/heap.peak_pools": 0xCC,
    "build/heap.committed": 0xD0,
    "build/heap.peak_committed": 0xD8,
    "build/heap.capacity": 0xE8,
}

TOP_LEVEL_SYMBOLS = (
    "build/VoxelStoreCreate",
    "build/TlsfAllocatorDestroy",
    "build/VoxelUsedBudget",
    "build/TlsfAddPool",
    "build/TlsfAllocatorFreeInternal",
    "build/TlsfAllocatorAllocInternal",
    "build/TlsfHeapAddPool",
    "build/AllocatorGetStats",
)

TARGETS = []


class VoxelStoreDynamicSigdbTest(unittest.TestCase):
    def test_all_targets(self):
        self.assertTrue(TARGETS, "no target binaries supplied")
        for side, path in TARGETS:
            with self.subTest(side=side, exe=str(path)):
                image = Image(path)
                docs = {name: d for name, d, _ in compose(side)}
                build_doc = docs["build.json"]
                self.assertEqual(docs["content.json"]["constants"]["content/hmap.count"]["value"], 0x54)

                # Every top-level pattern must match 1/1 uniquely in .text.
                for sym in TOP_LEVEL_SYMBOLS:
                    raw_pat = build_doc["symbols"][sym]["find"][0]["pattern"]
                    wild_pat = HOLE.sub(
                        lambda m: "??" if m.group(2) == "d8" else ("?? ??" if m.group(2) == "d16" else "?? ?? ?? ??"),
                        raw_pat,
                    )
                    matches = image.find(wild_pat)
                    self.assertEqual(len(matches), 1, f"{side} {path.name}: {sym} matched {len(matches)} times")

                # Keep the production vote requirements, including the independent world.store captures.
                symbols, fields, features = Resolver(image, build_doc).run()
                self.assertTrue(features["build.voxel_store_dynamic"], f"{side} {path.name}: feature off")

                for key, expected in EXPECTED_CONSTANTS.items():
                    self.assertTrue(fields[key]["ok"], f"{side} {path.name}: constant {key} failed: {fields[key]}")
                    self.assertEqual(fields[key]["value"], expected, f"{side} {path.name}: constant {key} drifted")

                # Follow create -> ctor -> embedded allocator vtable. Verify the actual slots and wrappers,
                # including the Win64 fifth (stack) argument and the two captured internal call targets.
                def rel32(operand):
                    return operand + 4 + struct.unpack_from("<i", image.img, operand)[0]

                create = symbols["build/VoxelStoreCreate"]["rva"]
                self.assertEqual(image.img[create + 0x47], 0xE8)
                ctor = rel32(create + 0x48)
                self.assertEqual(image.img[ctor + 6:ctor + 9], bytes.fromhex("48 8d 05"))
                self.assertEqual(image.img[ctor + 16:ctor + 20], bytes.fromhex("48 89 41 08"))
                vt = rel32(ctor + 9)
                slots = [va - image.base for va in struct.unpack_from("<5Q", image.img, vt)]
                self.assertTrue(all(image.text_va <= rva < image.text_va + len(image.text) for rva in slots))
                alloc, free = slots[1:3]
                self.assertEqual(image.img[alloc:alloc + 33], bytes.fromhex(
                    "48 83 ec 58 0f b6 84 24 80 00 00 00 88 44 24 28 44 88 4c 24 20 4d 8b c8 4c 8b c2 48 8d 54 24 30 e8"))
                self.assertEqual(image.img[free:free + 17], bytes.fromhex(
                    "48 83 ec 48 45 0f b6 c8 4c 8b c2 48 8d 54 24 20 e8"))
                self.assertEqual(rel32(alloc + 33), symbols["build/TlsfAllocatorAllocInternal"]["rva"])
                self.assertEqual(rel32(free + 17), symbols["build/TlsfAllocatorFreeInternal"]["rva"])

                # Verify tlsf_block_size ([ptr - 8] & ~3) called from TlsfAllocatorFreeInternal +0x99.
                free_rva = symbols["build/TlsfAllocatorFreeInternal"]["rva"]
                self.assertEqual(image.img[free_rva + 0x99], 0xE8)
                bs_rel = struct.unpack_from("<i", image.img, free_rva + 0x9A)[0]
                bs_rva = free_rva + 0x9E + bs_rel
                self.assertEqual(
                    image.img[bs_rva : bs_rva + 17],
                    bytes.fromhex("48 85 c9 74 09 48 8b 41 f8 48 83 e0 fc c3 33 c0 c3"),
                    f"{side} {path.name}: tlsf_block_size instruction mismatch",
                )

                # Verify hooked functions have .pdata RUNTIME_FUNCTION entries.
                pdata_start, pdata_size = image.sections[".pdata"]
                pdata_starts = {
                    struct.unpack_from("<I", image.img, p)[0]
                    for p in range(pdata_start, pdata_start + pdata_size - 11, 12)
                }
                for hooked in ("build/VoxelStoreCreate", "build/TlsfAllocatorDestroy", "build/VoxelUsedBudget"):
                    self.assertIn(symbols[hooked]["rva"], pdata_starts, f"{side} {path.name}: {hooked} missing .pdata")

                # Cross-check against committed build record and reference RVA table when present.
                digest = hashlib.sha256(path.read_bytes()).hexdigest()
                rec_path = ROOT / f"sigdb/builds/{side}/{digest}.json"
                if rec_path.is_file():
                    rec = json.loads(rec_path.read_text())
                    build = rec["steam_build"]
                    self.assertEqual(int(rec["constants"]["content/hmap.count"], 16), 0x54)
                    if build in (27410447, 27410843):
                        self.assertTrue(rec["features"]["build.voxel_store_dynamic"])
                        for sym in build_doc["features"]["build.voxel_store_dynamic"]["symbols"]:
                            self.assertEqual(int(rec["symbols"][sym], 16), symbols[sym]["rva"], sym)
                        for key, value in EXPECTED_CONSTANTS.items():
                            self.assertEqual(int(rec["constants"][key], 16), value, key)
                    if build in KNOWN_RVAS[side]:
                        for sym, expected_rva in KNOWN_RVAS[side][build].items():
                            self.assertEqual(symbols[sym]["rva"], expected_rva, f"{side} {build}: {sym}")
                    print(
                        f"{side:6s} {build} build.voxel_store_dynamic OK: "
                        f"create={symbols['build/VoxelStoreCreate']['rva']:#x} "
                        f"destroy={symbols['build/TlsfAllocatorDestroy']['rva']:#x} "
                        f"budget={symbols['build/VoxelUsedBudget']['rva']:#x}"
                    )
                else:
                    print(f"{side:6s} {path.parent.name} build.voxel_store_dynamic OK")


def _discover(argv):
    if len(argv) == 2 and Path(argv[1]).is_dir():
        root = Path(argv[1])
        found = []
        for d in sorted(root.iterdir()):
            if not d.is_dir():
                continue
            if d.name.startswith("client-") and (d / "enshrouded.exe").is_file():
                found.append(("client", d / "enshrouded.exe"))
            elif d.name.startswith("server-") and (d / "enshrouded_server.exe").is_file():
                found.append(("server", d / "enshrouded_server.exe"))
        return found
    if len(argv) == 3:
        return [("client", Path(argv[1])), ("server", Path(argv[2]))]
    raise SystemExit("usage: voxel_store_dynamic_sigdb_test.py CLIENT_EXE SERVER_EXE  OR  BINARIES_DIR")


if __name__ == "__main__":
    TARGETS = _discover(sys.argv)
    unittest.main(argv=sys.argv[:1])
