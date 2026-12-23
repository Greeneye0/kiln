#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Where kiln.npcai changes how far a foe sees one entity (docs/re/npc-internals.md 3.8), on every measured executable.

python3 -I native/services/npcai/tests/sight_sigdb_test.py

The feature resolves from the executable's own bytes, the place is found exactly once, right behind the only code that uses
the factor for known targets, and the registers the tap reads are the ones the game uses there. The patch covers whole
instructions that nothing jumps into. It reads files only; nothing is launched or written. Without any game executable it
is skipped; with them, every listed build must be there.
"""
import sys
import unittest
from pathlib import Path

import capstone

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

BIN = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")
# build directory -> (the tap's place, the ProgramContext's offset in the frame)
BUILDS = {
    "server-26430253": (0x1401BC, 0x138), "server-27054986": (0x14236B, 0x108), "server-27094742": (0x14236B, 0x108),
    "server-27235125": (0x14235B, 0x108), "server-27410843": (0x1423AB, 0x108),
    "client-26430625": (0x380ACC, 0x138), "client-27054636": (0x384B0B, 0x108), "client-27063612": (0x384B0B, 0x108),
    "client-27093864": (0x384C3B, 0x108), "client-27234833": (0x384D2B, 0x108), "client-27410447": (0x384D2B, 0x108),
}
FEATURE, TAP, CONTEXT = "npcai.sight", "npcai/SightRange", "npcai/sight.context"
PATCH = 14  # the longest patch kiln.hooks writes at a place


def needed(doc):
    """The definitions the feature needs, with the scopes they use and the symbols that capture its constants."""
    feature = doc["features"][FEATURE]
    constants = set(feature["constants"])
    pending = list(feature["symbols"])
    pending += [n for n, d in doc["symbols"].items()
                if any("{" + c + ":" in f["pattern"] for f in d.get("find", []) for c in constants)]
    symbols = {}
    while pending:
        name = pending.pop()
        if name in symbols or name not in doc["symbols"]:
            continue
        symbols[name] = doc["symbols"][name]
        pending += [f["scope"]["symbol"] for f in symbols[name]["find"] if "scope" in f]
    return {"symbols": symbols, "constants": {c: doc["constants"][c] for c in constants if c in doc["constants"]},
            "features": {FEATURE: feature}}


class SightSigdb(unittest.TestCase):
    def test_every_build(self):
        md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
        seen = 0
        for build, (place, context) in BUILDS.items():
            side = build.split("-")[0]
            exe = BIN / build / ("enshrouded_server.exe" if side == "server" else "enshrouded.exe")
            if not exe.is_file():
                continue
            seen += 1
            with self.subTest(build=build):
                image = Image(exe)
                symbols, constants, features = Resolver(image, needed(merged(ROOT / f"sigdb/symbols/{side}.json"))).run()
                self.assertTrue(features.get(FEATURE), f"{build}: " + str(
                    {n: r for n, r in {**symbols, **constants}.items() if not r.get("ok")}))
                self.assertEqual(place, symbols[TAP]["rva"])
                self.assertEqual(context, constants[CONTEXT]["value"])

                def code(start, end):
                    return [(i.address, i.size, i.mnemonic, i.op_str) for i in md.disasm(bytes(image.img[start:end]), start)]

                # test r12b, r12b; je tap; mov rax, [rsp+..]; mulss xmm2, [rax+0x1f4]: both ways meet at the tap
                before = code(place - 18, place)
                self.assertEqual(["test r12b, r12b", f"je {place:#x}"], [f"{m} {o}" for _, _, m, o in before[:2]])
                self.assertEqual("mulss xmm2, dword ptr [rax + 0x1f4]", " ".join(before[3][2:]))
                # then the distance is handed on from xmm2, and the candidate is still in ebx after the call
                after = code(place, place + 0xC0)
                handed = next(i for i, x in enumerate(after) if x[2] == "movss" and x[3].endswith("], xmm2"))
                self.assertEqual("call", after[handed + 1][2])
                for _, _, mnemonic, operands in after[:handed]:
                    self.assertFalse(operands.startswith(("xmm2,", "ebx,", "rbx,")), f"{mnemonic} {operands}")
                # the candidate's id: this foe's slots are searched for ebx
                self.assertIn(("cmp", "dword ptr [rax + 0x34], ebx"), [x[2:] for x in code(place - 0x5C, place)] +
                              [x[2:] for x in code(place - 0x7B, place)])
                # the patch: whole instructions, none relative to rip, no jump into them
                size, patched = 0, []
                for address, length, _, operands in after:
                    if size >= PATCH:
                        break
                    patched.append(address)
                    self.assertNotIn("rip", operands)
                    size += length
                inside = range(place + 1, place + size)
                for at in range(place - 0x500, place + 0x400):
                    op = image.img[at]
                    if op == 0xEB or 0x70 <= op <= 0x7F:
                        target = at + 2 + int.from_bytes(image.img[at + 1:at + 2], "little", signed=True)
                    elif op == 0xE9 or (op == 0x0F and 0x80 <= image.img[at + 1] <= 0x8F):
                        skip = 1 if op == 0xE9 else 2
                        target = at + skip + 4 + int.from_bytes(image.img[at + skip:at + skip + 4], "little", signed=True)
                    else:
                        continue
                    self.assertNotIn(target, inside, f"{build}: {at:#x} may jump into the patch")
        if not seen:
            self.skipTest("no game executables on this machine")
        self.assertEqual(len(BUILDS), seen, "every listed build was read")


if __name__ == "__main__":
    unittest.main()
