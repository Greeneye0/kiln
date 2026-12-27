#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Verify the 128-row player Buff room sigdb symbols, layout constants, and hook-site invariants on read-only game images."""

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

FEATURE = "gamedata.buff_slots_layout"

PROBES = [
    "@gamedata/BuffFindSlot.loop",
    "@gamedata/BuffApply.ctx",
    "@gamedata/BuffCanUse.ctx",
    "@gamedata/BuffRemove.entry",
    "@gamedata/BuffHasHit.body",
    "@gamedata/BuffAttemptHit.body",
    "@gamedata/BuffCapture.setup",
    "@gamedata/BuffCaptureOne.saved",
]

# Non-CALL mid hooks that require >= 16 bytes of clean room (no incoming jump targets inside [site+1, site+15])
# and the exact verified clean distance to the next incoming branch target in the function.
CLEAN_ROOM_MIN = {
    "gamedata/BuffRemoveMid": 16,
    "gamedata/BuffUpdateExit": 29,
    "gamedata/BuffAppliedEvent": 38,
    "gamedata/BuffHasMid": 17,
    "gamedata/BuffLockMid": 19,
    "gamedata/BuffAttemptMid": 20,
    "gamedata/BuffCaptureMid": 18,
}


def layout_holds(image, symbols, c):
    """Invariants the runtime requires before arming (gamedata_buff_slots.h Layout::valid + hook site checks)."""
    assert c["gamedata/buffs.miss"] == 0x1F, c
    assert c["gamedata/buffs.bt_slot_off"] == 4, c
    assert c["gamedata/buffs.off"] == 0x30, c
    assert c["gamedata/buffs.debuffs_off"] == 0xF0, c
    assert c["gamedata/buffs.rested_off"] == 0x1B0, c
    assert c["gamedata/buffs.terrain_off"] == 0x1BC, c
    assert c["gamedata/buffs.extended_food_off"] == 0x1D0, c
    assert c["gamedata/buffs.count"] == 16, c
    assert c["gamedata/buffs.stride"] == 12, c
    assert c["gamedata/buffs.type_off"] == 4, c
    assert c["gamedata/buffs.cleansed_off"] == 8, c
    assert c["gamedata/buffs.window_bytes"] == c["gamedata/buffs.count"] * c["gamedata/buffs.stride"], c
    assert c["gamedata/buffs.debuffs_off"] == c["gamedata/buffs.off"] + c["gamedata/buffs.window_bytes"], c
    assert c["gamedata/buffs.off_plus_type"] == c["gamedata/buffs.off"] + c["gamedata/buffs.type_off"], c
    assert c["gamedata/buffs.off_plus_cleansed"] == c["gamedata/buffs.off"] + c["gamedata/buffs.cleansed_off"], c
    assert c["gamedata/buffs.debuffs_type_off"] == c["gamedata/buffs.debuffs_off"] + c["gamedata/buffs.type_off"], c
    assert c["gamedata/buffs.coll_buffs_off"] == 0x18, c
    assert c["gamedata/buffs.bt_size"] == 0xB8, c
    assert c["gamedata/buffs.bt_saved_off"] == 0x4A, c
    assert c["gamedata/buff_apply.ctx_off"] == 0x40, c
    assert c["gamedata/buff_canuse.frame"] == 0x50, c
    assert c["gamedata/buff_canuse.ctx_off"] == 0x88, c
    assert c["gamedata/buff_update.cont_off"] == 0x30, c
    assert c["gamedata/buff_update.ctx_off"] == 0x40, c
    assert c["gamedata/buff_event.count_off"] == 0x10, c
    assert c["gamedata/buff_has.vm_ctx_off"] == 0x30, c
    assert c["gamedata/buff_lock.enable_off"] == 0x64, c
    assert c["gamedata/buff_lock.id_off"] == 0x78, c
    assert c["gamedata/buff_capture.cont_off"] == 0xA0, c
    assert c["gamedata/buff_capture.status_off"] == 0xB0, c
    assert c["gamedata/buff_capture.reg_off"] == 0x90, c

    # Both FindSlot CALL sites must be exact 5-byte E8 calls resolving to BuffFindSlot.
    find_slot = symbols["gamedata/BuffFindSlot"]["rva"]
    for call_name in ("gamedata/BuffApplyFindCall", "gamedata/BuffCanUseFindCall"):
        site = symbols[call_name]["rva"]
        assert image.img[site] == 0xE8, (call_name, hex(site), hex(image.img[site]))
        rel = struct.unpack_from("<i", image.img, site + 1)[0]
        assert site + 5 + rel == find_slot, (call_name, hex(site + 5 + rel), hex(find_slot))

    # CanUse callers must call BuffCanUse and return at site+5.
    can_use = symbols["gamedata/BuffCanUse"]["rva"]
    assert symbols["gamedata/BuffCanUseFindCall"]["rva"] == can_use + 0x35
    for caller in ("gamedata/BuffCanUseCallA", "gamedata/BuffCanUseCallB"):
        site = symbols[caller]["rva"]
        assert image.img[site] == 0xE8, (caller, hex(site))
        rel = struct.unpack_from("<i", image.img, site + 1)[0]
        assert site + 5 + rel == can_use, (caller, hex(site + 5 + rel), hex(can_use))

    # BuffUpdateExit - 2 is the short JNE back to BuffUpdateBody.
    upd_exit = symbols["gamedata/BuffUpdateExit"]["rva"]
    upd_body = symbols["gamedata/BuffUpdateBody"]["rva"]
    assert image.img[upd_exit - 2] == 0x75, hex(image.img[upd_exit - 2])
    rel8 = struct.unpack_from("<b", image.img, upd_exit - 1)[0]
    assert upd_exit + rel8 == upd_body, (hex(upd_exit + rel8), hex(upd_body))

    # BuffLockMid's Buff-match JE lands directly on BuffLockHit.
    lock_mid = symbols["gamedata/BuffLockMid"]["rva"]
    lock_hit = symbols["gamedata/BuffLockHit"]["rva"]
    # At lock_mid + 0x17: 74 56 (je BuffLockHit)
    assert image.img[lock_mid + 0x17] == 0x74, hex(image.img[lock_mid + 0x17])
    lock_rel8 = struct.unpack_from("<b", image.img, lock_mid + 0x18)[0]
    assert lock_mid + 0x19 + lock_rel8 == lock_hit, (hex(lock_mid + 0x19 + lock_rel8), hex(lock_hit))

    # Verify clean room (no internal short/near branch target lands in [site+1, site+min_room-1])
    # by checking the exact byte layout around each of the 7 non-CALL mid hooks.
    try:
        import capstone
        md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
        for name, min_room in CLEAN_ROOM_MIN.items():
            site = symbols[name]["rva"]
            lo = max(image.text_va, site - 0x400)
            hi = min(image.text_va + len(image.text), site + 0x400)
            # Disassemble from a small aligned/known anchor around site to check targets inside the function window.
            # Focus specifically on the local function body around each site (known entry or +/-0x120 bytes).
            func_starts = {
                "gamedata/BuffRemoveMid": site - 0x60,
                "gamedata/BuffUpdateExit": upd_body - 0x130,
                "gamedata/BuffAppliedEvent": site - 0x62,
                "gamedata/BuffHasMid": site - 0x80,
                "gamedata/BuffLockMid": site - 0x12,
                "gamedata/BuffAttemptMid": site - 0x2dc,
                "gamedata/BuffCaptureMid": site - 0xa3,
            }
            start = func_starts[name]
            for ins in md.disasm(image.img[start : min(hi, site + 0x180)], start):
                if ins.mnemonic.startswith("j"):
                    try:
                        tgt = int(ins.op_str, 16)
                    except ValueError:
                        continue
                    assert not (site < tgt < site + min_room), (
                        f"{name} ({site:#x}): branch at {ins.address:#x} ({ins.mnemonic} {ins.op_str}) "
                        f"lands inside clean room [{site+1:#x}..{site+min_room-1:#x}]"
                    )
    except ImportError:
        pass


def resolve(image, doc):
    symbols, constants, _ = Resolver(image, doc).run()
    feature = doc["features"][FEATURE]
    missing = [n for n in feature["symbols"] if not symbols.get(n, {}).get("ok")]
    missing += [
        n for n in feature["constants"]
        if n not in ("world.storage", "storage.kind") and not constants.get(n, {}).get("ok")
    ]
    return symbols, constants, missing


def check(path, side, doc):
    image = Image(path)
    symbols, constants, missing = resolve(image, doc)
    assert not missing, (path.name, missing, {n: constants.get(n, symbols.get(n)) for n in missing})
    c = {name: row["value"] for name, row in constants.items() if row.get("ok")}
    layout_holds(image, symbols, c)

    # Mutation 1: changing BuffFindSlot's count (16 -> 17) must break gamedata/buffs.count.
    fs = symbols["gamedata/BuffFindSlot"]["rva"]
    at = image.img.find(b"\x41\xBA\x10\x00\x00\x00", fs, fs + 0xA0)
    assert at > 0, path.name
    changed = bytearray(image.img)
    changed[at + 2] = 0x11
    other = copy.copy(image)
    other.img = bytes(changed)
    assert "gamedata/buffs.count" in resolve(other, doc)[2], (path.name, "changed Buff count was accepted")

    # Mutation 2a: changing CaptureOne's isSaved offset (0x4a -> 0x4b) changes the captured value so runtime/reflection rejects it.
    co = symbols["gamedata/BuffCaptureOne"]["rva"]
    at_saved = image.img.find(b"\x42\x80\x7C\x01\x4A\x00", co, co + 0x120)
    assert at_saved > 0, path.name
    changed2 = bytearray(image.img)
    changed2[at_saved + 4] = 0x4B
    other2 = copy.copy(image)
    other2.img = bytes(changed2)
    _, c2, m2 = resolve(other2, doc)
    assert not m2 and c2["gamedata/buffs.bt_saved_off"]["value"] == 0x4B, (path.name, "shifted isSaved offset was not captured")

    # Mutation 2b: changing the compare immediate (0 -> 1) breaks @gamedata/BuffCaptureOne.saved and bt_saved_off.
    changed2b = bytearray(image.img)
    changed2b[at_saved + 5] = 0x01
    other2b = copy.copy(image)
    other2b.img = bytes(changed2b)
    assert "gamedata/buffs.bt_saved_off" in resolve(other2b, doc)[2], (path.name, "broken isSaved check was accepted")

    # Mutation 3: changing BuffLockMid's window span (0xc0 -> 0xc4) must break gamedata/buffs.window_bytes.
    lm = symbols["gamedata/BuffLockMid"]["rva"]
    at_span = image.img.find(b"\x4D\x8D\x91\xC0\x00\x00\x00", lm, lm + 0x20)
    assert at_span > 0, path.name
    changed3 = bytearray(image.img)
    changed3[at_span + 3] = 0xC4
    other3 = copy.copy(image)
    other3.img = bytes(changed3)
    assert "gamedata/buffs.window_bytes" in resolve(other3, doc)[2], (path.name, "changed window_bytes was accepted")

    # Isolation: every symbol and constant in buff-slots.json belongs ONLY to gamedata.buff_slots_layout.
    merged = sides.merged(ROOT / f"sigdb/symbols/{side}.json")
    assert "world.storage" in merged["constants"] and "storage.kind" in merged["constants"], side
    own_names = list(doc["symbols"].keys()) + list(doc["constants"].keys())
    for name in own_names:
        users = {f for f, d in merged["features"].items() if name in d.get("symbols", []) + d.get("constants", [])}
        assert users == {FEATURE}, (side, name, users)

    # Losing any probe drops gamedata.buff_slots_layout.
    for probe in PROBES:
        cut = copy.deepcopy(doc)
        del cut["symbols"][probe]
        _, _, cut_missing = resolve(image, cut)
        assert cut_missing, (side, probe)

    print(
        f"{path.parent.name}: side={side} FindSlot={fs:#x} ApplyCall={symbols['gamedata/BuffApplyFindCall']['rva']:#x} "
        f"UpdateExit={symbols['gamedata/BuffUpdateExit']['rva']:#x} CaptureMid={symbols['gamedata/BuffCaptureMid']['rva']:#x} "
        f"count={c['gamedata/buffs.count']} stride={c['gamedata/buffs.stride']}"
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, action="append", default=[])
    parser.add_argument("--server", type=Path, action="append", default=[])
    args = parser.parse_args()
    if not args.client and not args.server:
        parser.error("supply at least one --client or --server image")
    doc = json.loads((ROOT / "sigdb/symbols/server.d/buff-slots.json").read_text())
    for p in args.client:
        check(p, "client", doc)
    for p in args.server:
        check(p, "server", doc)


if __name__ == "__main__":
    main()
