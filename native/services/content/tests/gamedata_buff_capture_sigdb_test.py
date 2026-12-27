#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Verify buff clone capture sigdb symbol, probes, clean room, mutations, and isolation on read-only game images."""

import argparse
import copy
import json
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))

from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
import sides  # noqa: E402

FEATURE = "gamedata.buff_clone_save_layout"
PROBES = [
    "@gamedata/BuffCaptureCall.unlock",
    "@gamedata/BuffCaptureFn.spill",
]
EXPECTED_WINDOW = bytes.fromhex("48 89 44 24 28 48 8D 4D C7 49 8D 46 54 48 89 44 24 20")
CLEAN_ROOM_BYTES = 18  # 18 bytes of non-RIP-relative setup before `call characters/Capture`


def layout_holds(image, symbols, c, merged_symbols):
    assert c["gamedata/buff_capture_call.res_off"] == 0x67, c
    assert c["gamedata/buff_capture_call.mgr_off"] == 0x6F, c
    assert c["gamedata/buff_capture_call.home_r8"] == 0x18, c

    site = symbols["gamedata/BuffCaptureCall"]["rva"]
    fn = symbols["gamedata/BuffCaptureFn"]["rva"]

    # Exact 18-byte clean window followed by 5-byte E8 CALL resolving to BuffCaptureFn == characters/Capture.
    assert image.img[site : site + CLEAN_ROOM_BYTES] == EXPECTED_WINDOW, (hex(site), image.img[site : site + CLEAN_ROOM_BYTES].hex(" "))
    call_at = site + CLEAN_ROOM_BYTES
    assert image.img[call_at] == 0xE8, (hex(call_at), hex(image.img[call_at]))
    rel = struct.unpack_from("<i", image.img, call_at + 1)[0]
    assert call_at + 5 + rel == fn, (hex(call_at + 5 + rel), hex(fn))

    # Immediately before site is `mov r8, r12` (4D 8B C4).
    assert image.img[site - 3 : site] == b"\x4d\x8b\xc4", image.img[site - 3 : site].hex(" ")

    # Cross-check against merged sigdb symbols from player-storage.json.
    if merged_symbols.get("characters/Capture", {}).get("ok"):
        assert fn == merged_symbols["characters/Capture"]["rva"], (hex(fn), hex(merged_symbols["characters/Capture"]["rva"]))
    if merged_symbols.get("saves/CapturesDone", {}).get("ok"):
        cd = merged_symbols["saves/CapturesDone"]["rva"]
        assert cd < site < cd + 0x400, (hex(cd), hex(site))

    # Clean-room branch check across CapturesDone: no branch target may land in [site+1 .. site+22].
    try:
        import capstone
        md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
        start = merged_symbols["saves/CapturesDone"]["rva"] if merged_symbols.get("saves/CapturesDone", {}).get("ok") else site - 0x227
        for ins in md.disasm(image.img[start : site + 0x80], start):
            if ins.mnemonic.startswith("j"):
                try:
                    tgt = int(ins.op_str, 16)
                except ValueError:
                    continue
                assert not (site < tgt < site + CLEAN_ROOM_BYTES + 5), (
                    f"BuffCaptureCall ({site:#x}): branch at {ins.address:#x} ({ins.mnemonic} {ins.op_str}) "
                    f"lands inside clean room [{site+1:#x}..{site+CLEAN_ROOM_BYTES+4:#x}]"
                )
    except ImportError:
        pass


def resolve(image, doc):
    symbols, constants, _ = Resolver(image, doc).run()
    feature = doc["features"][FEATURE]
    missing = [n for n in feature["symbols"] if not symbols.get(n, {}).get("ok")]
    missing += [n for n in feature["constants"] if not constants.get(n, {}).get("ok")]
    return symbols, constants, missing


def check(path, side, doc):
    image = Image(path)
    symbols, constants, missing = resolve(image, doc)
    assert not missing, (path.name, missing, {n: constants.get(n, symbols.get(n)) for n in missing})
    c = {name: row["value"] for name, row in constants.items() if row.get("ok")}

    merged = sides.merged(ROOT / f"sigdb/symbols/{side}.json")
    merged_symbols, _, _ = Resolver(image, merged).run()
    layout_holds(image, symbols, c, merged_symbols)

    site = symbols["gamedata/BuffCaptureCall"]["rva"]
    fn = symbols["gamedata/BuffCaptureFn"]["rva"]

    # Mutation 1: changing `mov r8, r12` (4D 8B C4 -> 4D 8B C5) must break BuffCaptureCall.
    m1 = bytearray(image.img)
    assert m1[site - 3 : site] == b"\x4d\x8b\xc4"
    m1[site - 1] = 0xC5
    i1 = copy.copy(image)
    i1.img = bytes(m1)
    assert "gamedata/BuffCaptureCall" in resolve(i1, doc)[2], (path.name, "mutated mov r8, r12 accepted")

    # Mutation 2: changing post-loop unlock `test r12, r12` (4D 85 E4 -> 4D 85 C0) must break @BuffCaptureCall.unlock.
    at_test = image.img.find(b"\x4d\x85\xe4\x74\x0b", site, site + 128)
    assert at_test > 0, path.name
    m2 = bytearray(image.img)
    m2[at_test + 2] = 0xC0
    i2 = copy.copy(image)
    i2.img = bytes(m2)
    assert "@gamedata/BuffCaptureCall.unlock" in resolve(i2, doc)[2], (path.name, "mutated unlock test r12 accepted")

    # Mutation 3: shifting skip-path reload offset (0x67 -> 0x68) must break 2-vote consensus on res_off.
    at_reload = image.img.find(b"\x4c\x8b\x65\x67", site, site + 64)
    assert at_reload > 0, path.name
    m3 = bytearray(image.img)
    m3[at_reload + 3] = 0x68
    i3 = copy.copy(image)
    i3.img = bytes(m3)
    assert "gamedata/buff_capture_call.res_off" in resolve(i3, doc)[2], (path.name, "disagreeing res_off accepted")

    # Mutation 4: shifting Capture prologue R8 spill offset (0x18 -> 0x19) must surface the shifted constant.
    assert image.img[fn + 5 : fn + 10] == b"\x4c\x89\x44\x24\x18", path.name
    m4 = bytearray(image.img)
    m4[fn + 9] = 0x19
    i4 = copy.copy(image)
    i4.img = bytes(m4)
    _, c4, miss4 = resolve(i4, doc)
    assert not miss4 and c4["gamedata/buff_capture_call.home_r8"]["value"] == 0x19, (path.name, "shifted home_r8 not captured")

    # Mutation 5: changing Capture prologue `lea rbp, [rsp-0x40]` must break @BuffCaptureFn.spill.
    at_lea = image.img.find(b"\x48\x8d\x6c\x24\xc0", fn, fn + 48)
    assert at_lea > 0, path.name
    m5 = bytearray(image.img)
    m5[at_lea + 4] = 0xC8
    i5 = copy.copy(image)
    i5.img = bytes(m5)
    assert "@gamedata/BuffCaptureFn.spill" in resolve(i5, doc)[2], (path.name, "mutated Capture frame accepted")

    # Isolation: every symbol and constant in buff-clone-save.json belongs ONLY to gamedata.buff_clone_save_layout.
    own_names = list(doc["symbols"].keys()) + list(doc["constants"].keys())
    for name in own_names:
        users = {f for f, d in merged["features"].items() if name in d.get("symbols", []) + d.get("constants", [])}
        assert users == {FEATURE}, (side, name, users)

    # Losing either probe drops gamedata.buff_clone_save_layout.
    for probe in PROBES:
        cut = copy.deepcopy(doc)
        del cut["symbols"][probe]
        assert resolve(image, cut)[2], (side, probe)

    print(
        f"{path.parent.name}: side={side} BuffCaptureCall={site:#x} BuffCaptureFn={fn:#x} "
        f"res_off={c['gamedata/buff_capture_call.res_off']:#x} mgr_off={c['gamedata/buff_capture_call.mgr_off']:#x} "
        f"home_r8={c['gamedata/buff_capture_call.home_r8']:#x}"
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, action="append", default=[])
    parser.add_argument("--server", type=Path, action="append", default=[])
    args = parser.parse_args()
    if not args.client and not args.server:
        parser.error("supply at least one --client or --server image")
    doc = json.loads((ROOT / "sigdb/symbols/server.d/buff-clone-save.json").read_text())
    for p in args.client:
        check(p, "client", doc)
    for p in args.server:
        check(p, "server", doc)


if __name__ == "__main__":
    main()
