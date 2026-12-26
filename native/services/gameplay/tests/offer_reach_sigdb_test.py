#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Verify the interaction_query_new distance call on both sides without running the game."""
from pathlib import Path
import struct
import sys

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent))
from grapple_sigdb_test import Image, Resolver, CACHE, Cs, CS_ARCH_X86, CS_MODE_64, writes, ROOT
import json

def check(path):
    image = Image(path)
    doc = json.loads((ROOT / "sigdb/symbols/server.d/offer-reach.json").read_text())
    doc["constants"] = {}
    syms, _, features = Resolver(image, doc).run()
    assert features.get("gameplay.offer_reach"), path
    ret = syms["gameplay/OfferDistanceRet"]["rva"]
    fn = syms["gameplay/OfferDistance"]["rva"]
    data = image.img
    assert data[ret - 5] == 0xe8 and ret + struct.unpack_from("<i", data, ret - 4)[0] == fn
    # CheckRangeAndAngle copies its root id r9d to eax, then r8d. Feet xyz are on its stack.
    start = bytes(data[ret - 350:ret]).rfind(bytes.fromhex("41 8b c1"))
    assert start >= 0, (path, bytes(data[ret-300:ret-250]).hex())
    md = Cs(CS_ARCH_X86, CS_MODE_64)
    instructions = list(md.disasm(bytes(data[ret - 350 + start:ret]), ret - 350 + start))
    root = next(i for i, ins in enumerate(instructions) if ins.op_str == "r8d, eax")
    # In 26430625 one rejection branch clears eax, writes the rejection and
    # jumps to the epilogue. Check every path that actually reaches the call.
    by_addr = {ins.address: ins for ins in instructions}
    live = {instructions[0].address}
    for ins in instructions[:-1]:
        if ins.address not in live:
            continue
        if ins.address != instructions[0].address and writes(ins, {"al", "ax", "eax", "rax"}):
            block = instructions[instructions.index(ins):root]
            assert ins.op_str == "eax, eax" and block[4].mnemonic == "jmp" and int(block[4].op_str, 0) > ret
            continue
        if ins.mnemonic != "jmp":
            live.add(ins.address + ins.size)
        if ins.mnemonic.startswith("j") and int(ins.op_str, 0) in by_addr:
            live.add(int(ins.op_str, 0))
    assert ret - 5 in live
    assert not any(writes(i, {"r8b", "r8w", "r8d", "r8"}) for i in instructions[root+1:])
    assert instructions[-1].address == ret - 5
    assert data[ret - 26:ret - 21] == bytes.fromhex("4c 8d 4c 24 20")
    assert data[ret:ret + 23] == bytes.fromhex("f30f108c2430010000 440f28e8 f30f59c9 440f2fe9 76 11")
    print(f"{path.parent.name}: {fn:#x} -> {ret:#x} root, feet and squared comparison OK")

if __name__ == "__main__":
    builds = {}
    for folder in (CACHE, Path.home() / "kiln-runner/game-exes/sfi-binaries"):
        for path in folder.glob("*-*/enshrouded*.exe"):
            if path.parent.name.startswith(("server-", "client-")):
                builds[path.parent.name] = path
    if "--if-present" in sys.argv and not {"client-27410447", "server-27410843"} <= builds.keys():
        print("SKIP offer reach binaries (run with --need game-exes)")
        sys.exit(0)
    assert {"client-27410447", "server-27410843"} <= builds.keys(), builds.keys()
    for label, path in sorted(builds.items()):
        check(path)
    print(f"offer reach: {len(builds)} binaries checked")
