#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only sigdb check for items.gathering (server & client exes).

Verifies that sigdb/symbols/server.d/gather.json (inherited by client) resolves every place where the game hands out a fresh
reward, on each supplied executable, that each place starts with the instructions gather.cpp counts on (docs/re/gathering.md),
that a hook's bytes never reach into the place Kiln goes on from, that nothing in the game jumps or returns into the bytes a
hook writes, and that one damaged place turns items.gathering off.

--measured DIR takes every game build in DIR (server-*/enshrouded_server.exe and client-*/enshrouded.exe).

Static input files only; never launches or modifies an executable.
"""
import argparse
from concurrent.futures import ProcessPoolExecutor
import copy
import json
from pathlib import Path
import struct
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
import sides  # noqa: E402

FEATURE = "items.gathering"
# What stands at each place: the first bytes of the instruction the frame reads in gather.cpp belong to.
FIRST = {
    "gather/PlantGive": "49 3B FE",  # cmp rdi, r14: the stacks from rdi up to r14
    "gather/NodeDrops": "49 63 07",  # movsxd rax, [r15]: the list of drops
    "gather/NodePut": "41 80 7E 20 00",  # cmp byte [r14+0x20], 0: into the world?
    "gather/NodeSpawned": "85 DB",  # test ebx, ebx: the loose item
    "gather/NodeBagGive": "89 7C 24 28 89 5C 24 20",  # mov [rsp+0x28], edi / mov [rsp+0x20], ebx: amount, item
    "gather/DigGive": "48 83 7C 24 78 00",  # cmp qword [rsp+0x78], 0: how many materials
    "gather/BreakableCall": "E8",
    "gather/PieceLoot": "E8",
    "gather/RegrowGive": "E8",
}
PATCH = 14  # the longest jump kiln.hooks writes
NEAR = 5  # the jump it writes when memory is free within 2 GB
# The thirteen places gather.cpp hooks.
HOOKED = ("PlantGive", "NodeDrops", "NodeItemAmount", "NodeTemplateParts", "NodeSpawned", "NodeBagGive", "DigGive", "BreakableCall",
          "BreakableLoot", "BreakableSpawned", "PieceLoot", "LootSpawned", "RegrowGive")
# hook -> where Kiln lets the game go on instead: behind the hook's bytes, or right after the call it replaces
ONWARD = (("gather/NodeDrops", "gather/NodePut"), ("gather/NodeDrops", "gather/NodeNext"), ("gather/BreakableLoot", "gather/BreakableDone"))


def feature_doc(side: str) -> dict:
    doc = sides.merged(ROOT / f"sigdb/symbols/{side}.json")
    own = json.loads((ROOT / "sigdb/symbols/server.d/gather.json").read_text(encoding="utf-8"))
    return {
        "format": 1,
        "side": side,
        "symbols": {k: doc["symbols"][k] for k in own["symbols"]},
        "constants": {k: doc["constants"][k] for k in own["constants"]},
        "features": {FEATURE: doc["features"][FEATURE]},
    }


def missing_of(image: Image, doc: dict):
    symbols, constants, _ = Resolver(image, doc).run()
    feat = doc["features"][FEATURE]
    missing = [n for n in feat["symbols"] if not symbols.get(n, {}).get("ok")]
    missing += [n for n in feat["constants"] if not constants.get(n, {}).get("ok")]
    return symbols, constants, missing


def replaced(image: Image, at: int) -> tuple[int, int, bool, list[int]]:
    """What a hook at `at` replaces: the bytes under the short jump, under the long one (whole instructions), whether the hook
    library refuses the long one (an instruction of its first 14 bytes counts from its own address), and the return addresses
    of the calls in there."""
    from capstone import CS_ARCH_X86, CS_GRP_BRANCH_RELATIVE, CS_MODE_64, Cs
    from capstone.x86 import X86_OP_MEM, X86_REG_RIP

    decoder = Cs(CS_ARCH_X86, CS_MODE_64)
    decoder.detail = True
    size = near = 0
    refused = False
    returns = []
    for ins in decoder.disasm(bytes(image.img[at : at + 40]), at):
        refused |= ins.group(CS_GRP_BRANCH_RELATIVE) or any(o.type == X86_OP_MEM and o.mem.base == X86_REG_RIP for o in ins.operands)
        size += ins.size
        if ins.mnemonic == "call":
            returns.append(at + size)
        if not near and size >= NEAR:
            near = size
        if size >= PATCH:
            return near, size, bool(refused), returns
    raise AssertionError(f"{at:#x}: no whole instructions")


def check_replaced(image: Image, side: str, name: str, at: int) -> int:
    """Nothing may jump or return into the middle of what a hook writes: not with the short jump, and not with the long one
    unless the hook library refuses that one there (gather_hook_test.cpp shows it does). Returns how many ways lead into the
    long one."""
    near, far, refused, returns = replaced(image, at)
    ways = jumps_into(image, at - 0x4000, at + 0x4000, at, at + far)
    targets = [jump_target(image, a) for a in ways] + returns
    short = [hex(t) for t in targets if at < t < at + near]
    assert not short, (side, name, "the game goes on inside the short jump", short)
    long = [t for t in targets if at < t < at + far]
    assert refused or not long, (side, name, "the game goes on inside the long jump", [hex(t) for t in long])
    return len(long)


def jump_target(image: Image, a: int) -> int | None:
    img = image.img
    b = img[a]
    if b == 0xEB or 0x70 <= b <= 0x7F:
        return a + 2 + struct.unpack_from("<b", img, a + 1)[0]
    if b == 0xE9:
        return a + 5 + struct.unpack_from("<i", img, a + 1)[0]
    if b == 0x0F and 0x80 <= img[a + 1] <= 0x8F:
        return a + 6 + struct.unpack_from("<i", img, a + 2)[0]
    return None


def jumps_into(image: Image, start: int, end: int, lo: int, hi: int) -> list[int]:
    """Short and near jumps in [start, end) that land inside (lo, hi): bytes read as jumps that are none only add targets."""
    return [a for a in range(max(start, 0), end) if (to := jump_target(image, a)) is not None and lo < to < hi]


def check_exe(side: str, path: Path) -> str:
    doc = feature_doc(side)
    image = Image(path)
    symbols, constants, missing = missing_of(image, doc)
    assert not missing, (side, path.parent.name, missing)
    s = {k: symbols[k]["rva"] for k in doc["features"][FEATURE]["symbols"]}
    c = {k: constants[k]["value"] for k in doc["features"][FEATURE]["constants"]}
    for name, first in FIRST.items():
        want = bytes.fromhex(first)
        assert image.img[s[name] : s[name] + len(want)] == want, (side, path.parent.name, name, image.img[s[name] : s[name] + 8].hex(" "))
    for hook, onward in ONWARD:
        assert s[onward] >= s[hook] + PATCH, (side, hook, onward)
    assert s["gather/PieceNext"] == s["gather/PieceLoot"] + 5, "the piece's way on is the instruction after its call"
    assert c["gather/dig.count_sp"] == c["gather/dig.list_sp"] + 8, c
    assert c["gather/breakable.amount_sp"] == c["gather/breakable.item_sp"] + 4 and c["gather/breakable.level_sp"] == c["gather/breakable.item_sp"] + 8, c
    assert c["gather/hit.target"] == c["gather/hit.root"] + 4, c
    assert [c["gather/node." + field] for field in ("height_min", "height_max", "speed_min", "speed_max")] == [0x24, 0x28, 0x34, 0x38], c
    # a five byte jump at the loop's head: the loop comes back to its first byte only
    head = s["gather/NodeDrops"]
    inside = jumps_into(image, s["gather/NodeNext"] - 0x40, s["gather/NodeNext"], head, head + 5)
    assert not inside, (side, "the loop comes back into the hook's bytes", [hex(a) for a in inside])

    into = {name: check_replaced(image, side, name, s["gather/" + name]) for name in HOOKED}
    # the finder finds: the jumps to right behind the broken piece's call, and the call's own way back
    assert into["PieceLoot"] >= 2 and into["BreakableSpawned"] >= 1 and into["NodeDrops"] >= 1, (side, into)

    for victim in ("gather/PlantGive", "gather/NodeDrops", "gather/DigGive", "gather/BreakableLoot", "gather/PieceLoot", "gather/RegrowGive"):
        cut = copy.deepcopy(doc)
        cut["symbols"][victim] = {"find": [{"pattern": "CC CC CC CC CC CC CC CC CC CC CC CC CC CC CC CC"}]}
        assert missing_of(image, cut)[2], (side, path.parent.name, victim, "the feature stayed on")
    return f"ok  {side:6s} {path.parent.name}: " + " ".join(f"{k.split('/')[1]}={v:#x}" for k, v in s.items())


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--server", type=Path, action="append", default=[])
    ap.add_argument("--client", type=Path, action="append", default=[])
    ap.add_argument("--measured", type=Path, metavar="DIR")
    args = ap.parse_args()
    if args.measured:
        args.server += sorted(args.measured.glob("server-*/enshrouded_server.exe"))
        args.client += sorted(args.measured.glob("client-*/enshrouded.exe"))
        if not args.server or not args.client:
            ap.error(f"--measured: no server and client builds in {args.measured}")
    if not args.server and not args.client:
        print("SKIP items.gathering sigdb check: supply --server and/or --client static exe copies")
        return 0
    exes = [("server", p) for p in args.server] + [("client", p) for p in args.client]
    with ProcessPoolExecutor(max_workers=4) as pool:
        for line in pool.map(check_exe, *zip(*exes)):
            print(line, flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
