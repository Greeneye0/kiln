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
from sides import compose, merged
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
                build_doc = next(d for name, d, _ in compose(side) if name == "build.json")

                # Every top-level pattern must match 1/1 uniquely in .text.
                for sym in TOP_LEVEL_SYMBOLS:
                    raw_pat = build_doc["symbols"][sym]["find"][0]["pattern"]
                    wild_pat = HOLE.sub(
                        lambda m: "??" if m.group(2) == "d8" else ("?? ??" if m.group(2) == "d16" else "?? ?? ?? ??"),
                        raw_pat,
                    )
                    matches = image.find(wild_pat)
                    self.assertEqual(len(matches), 1, f"{side} {path.name}: {sym} matched {len(matches)} times")

                # Resolve the full build.voxel_store_dynamic subset cleanly.
                subset = {
                    "symbols": {
                        k: build_doc["symbols"][k]
                        for k in (
                            *TOP_LEVEL_SYMBOLS,
                            "@build/VoxelStoreCreate.fields",
                            "@build/TlsfAllocatorFreeInternal.fields",
                            "@build/TlsfHeapGetName.fields",
                            "@build/TlsfAllocatorAllocInternal.fields",
                            "@build/TlsfHeapAddPool.fields",
                        )
                    },
                    "constants": {k: build_doc["constants"][k] for k in EXPECTED_CONSTANTS},
                    "features": {"build.voxel_store_dynamic": build_doc["features"]["build.voxel_store_dynamic"]},
                }
                # build/world.store requires 2 votes in full build.json; in this isolated subset VoxelUsedBudget supplies 1.
                subset["constants"]["build/world.store"] = {"min_votes": 1}

                symbols, fields, features = Resolver(image, subset).run()
                self.assertTrue(features["build.voxel_store_dynamic"], f"{side} {path.name}: feature off")

                for key, expected in EXPECTED_CONSTANTS.items():
                    self.assertTrue(fields[key]["ok"], f"{side} {path.name}: constant {key} failed: {fields[key]}")
                    self.assertEqual(fields[key]["value"], expected, f"{side} {path.name}: constant {key} drifted")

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
