#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Verify the template span arena layout and hooks on supplied, read-only game images (#272)."""

import argparse
import copy
import json
import struct
import sys
from pathlib import Path

from capstone import Cs, CS_ARCH_X86, CS_MODE_64, CS_GRP_CALL, CS_GRP_JUMP
from capstone.x86 import X86_OP_IMM

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))

import abifp  # noqa: E402
from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
import sides  # noqa: E402

FEATURE = "gamedata.template_span_layout"

NEW_PROBES = [
    "@gamedata/RegisterTemplateInfo.span1",
    "@gamedata/RegisterTemplateInfo.span2",
    "@gamedata/RegisterTemplateInfo.comp_count1",
    "@gamedata/RegisterTemplateInfo.comp_count2",
    "@gamedata/SpanArenaAlloc.fields",
    "@gamedata/SpanArenaAlloc.fast",
    "@gamedata/SpanArenaSetCapacity.entry",
    "@gamedata/SpanArenaSetCapacity.inline_reset",
]

NEW_SYMBOLS = [
    "gamedata/SpanArenaAlloc",
    "gamedata/DestroyTemplateStorage",
    "gamedata/SpanArenaSetCapacity",
]

NEW_CONSTANTS = [
    "gamedata/span.arena",
    "gamedata/tmplres.comp_count",
    "gamedata/sarr.count",
    "gamedata/sarr.cap",
    "gamedata/sarr.grow",
    "gamedata/sarr.alloc",
    "gamedata/sarr.inline_buf",
    "gamedata/span.entry_shift",
    "gamedata/span.inline_cap",
    "gamedata/ts.span_arena",
    "gamedata/ts.span_grow",
    "gamedata/ts.span_alloc",
]

REG_SIG = abifp.parse_sig({"args": [{"type": "ptr"}, {"type": "ptr"}, {"type": "ptr"}, {"type": "u8"}], "ret": "ptr"})
DTOR_SIG = abifp.parse_sig({"args": [{"type": "ptr"}], "ret": "void"})


def pdata_bounds(image, rva):
    pdata, size = image.sections[".pdata"]
    for first, end, _ in struct.iter_unpack("<III", image.img[pdata:pdata + (size // 12) * 12]):
        if first <= rva < end:
            return first, end
    raise AssertionError(f"no .pdata entry covers {rva:#x}")


def check_no_branch_into_entry(image, disasm, first, end, nbytes=20):
    for ins in disasm.disasm(image.img[first:end], first):
        if (ins.group(CS_GRP_JUMP) or ins.group(CS_GRP_CALL)) and ins.operands and ins.operands[0].type == X86_OP_IMM:
            assert not first < ins.operands[0].imm < first + nbytes, (hex(first), ins)


def find_i32(text, tva, val):
    pat = struct.pack("<I", val)
    pos, hits = 0, []
    while True:
        idx = text.find(pat, pos)
        if idx == -1:
            break
        hits.append(tva + idx)
        pos = idx + 1
    return hits


def find_calls(text, tva, target):
    hits = []
    for i in range(len(text) - 5):
        if text[i] in (0xE8, 0xE9):
            rel = struct.unpack_from("<i", text, i + 1)[0]
            if tva + i + 5 + rel == target:
                hits.append(tva + i)
    return hits


def lost_probes(image, side, doc):
    """Every new probe/symbol/constant belongs only to gamedata.template_span_layout; the storage's destructor is
    also what gamedata.template_table_layout (the template room) is wrapped around."""
    merged = sides.merged(ROOT / f"sigdb/symbols/{side}.json")
    for name in NEW_PROBES + NEW_SYMBOLS + NEW_CONSTANTS:
        users = {f for f, d in merged["features"].items() if name in d.get("symbols", []) + d.get("constants", [])}
        expected = {FEATURE} | ({"gamedata.template_table_layout"} if name == "gamedata/DestroyTemplateStorage" else set())
        assert users == expected, (side, name, users)
    for probe in NEW_PROBES:
        cut = copy.deepcopy(doc)
        del cut["symbols"][probe]
        syms, consts, features = Resolver(image, cut).run()
        assert not features[FEATURE], (side, probe)
        assert syms["gamedata/RegisterTemplateInfo"]["ok"] and consts["gamedata/tmpl.array"]["ok"], (side, probe)


def check(path, side, doc):
    image = Image(path)
    symbols, constants, features = Resolver(image, doc).run()
    assert features[FEATURE], (path.name, symbols, constants)
    assert symbols["gamedata/RegisterTemplateInfo"]["ok"], path.name
    for k in ("gamedata/tmpl.array", "gamedata/tarr.cap", "gamedata/tarr.count"):
        assert constants[k]["ok"], (path.name, k)

    c = {name: row["value"] for name, row in constants.items()}
    # the room left for creatures (creature_room.h) steps through the TemplateInfo array by this size
    # (gamedata.template_records itself also needs world.storage, which another file of the side declares)
    assert symbols["@gamedata/RegisterTemplateInfo.entry"]["ok"] and constants["gamedata/tinfo.size"]["ok"], path.name
    assert c["gamedata/tinfo.size"] == 0xa8, (path.name, c["gamedata/tinfo.size"])
    assert c["gamedata/tmpl.array"] > 0 and c["gamedata/tmpl.array"] % 8 == 0
    assert c["gamedata/span.arena"] > c["gamedata/tmpl.array"] and c["gamedata/span.arena"] % 8 == 0
    assert c["gamedata/ts.span_arena"] == c["gamedata/span.arena"] - c["gamedata/tmpl.array"]
    assert c["gamedata/sarr.count"] == 8
    assert c["gamedata/sarr.cap"] == 16
    assert c["gamedata/sarr.grow"] == 24
    assert c["gamedata/sarr.alloc"] == 32
    assert c["gamedata/sarr.inline_buf"] == 40
    assert c["gamedata/ts.span_grow"] == c["gamedata/ts.span_arena"] + c["gamedata/sarr.grow"]
    assert c["gamedata/ts.span_alloc"] == c["gamedata/ts.span_arena"] + c["gamedata/sarr.alloc"]
    assert c["gamedata/span.entry_shift"] == 4
    assert c["gamedata/span.inline_cap"] >= 1024
    assert c["gamedata/tmplres.comp_count"] % 4 == 0

    reg = symbols["gamedata/RegisterTemplateInfo"]["rva"]
    alloc = symbols["gamedata/SpanArenaAlloc"]["rva"]
    dtor = symbols["gamedata/DestroyTemplateStorage"]["rva"]
    setcap = symbols["gamedata/SpanArenaSetCapacity"]["rva"]

    disasm = Cs(CS_ARCH_X86, CS_MODE_64)
    disasm.detail = True

    # Detour entry safety (.pdata bounds and no branch into first 20 bytes)
    reg_f, reg_e = pdata_bounds(image, reg)
    dtor_f, dtor_e = pdata_bounds(image, dtor)
    assert reg_f == reg and dtor_f == dtor
    check_no_branch_into_entry(image, disasm, reg_f, reg_e, 20)
    check_no_branch_into_entry(image, disasm, dtor_f, dtor_e, 20)

    # Typed ABI fingerprints match what detour_typed_checked requires at runtime
    code = abifp.ExeCode(path)
    assert abifp.check_sig(REG_SIG, abifp.compute(code.read, reg))[0] == "match"
    assert abifp.check_sig(DTOR_SIG, abifp.compute(code.read, dtor))[0] == "match"

    # Whole-.text audit: SpanArenaAlloc is called ONLY from RegisterTemplateInfo (twice),
    # ts.span_arena appears ONLY in DestroyTemplateStorage, and span.arena appears ONLY
    # in storage construction + RegisterTemplateInfo.
    alloc_calls = find_calls(image.text, image.text_va, alloc)
    assert len(alloc_calls) == 2 and all(reg_f <= a < reg_e for a in alloc_calls), alloc_calls
    ts_hits = find_i32(image.text, image.text_va, c["gamedata/ts.span_arena"])
    assert len(ts_hits) == 1 and dtor_f <= ts_hits[0] < dtor_e, ts_hits
    arena_hits = find_i32(image.text, image.text_va, c["gamedata/span.arena"])
    assert len(arena_hits) == 3 and sum(reg_f <= a < reg_e for a in arena_hits) == 2, arena_hits

    # Verify DestroyTemplateStorage calls SpanArenaSetCapacity(this + ts.span_arena, 0, false)
    dtor_insns = list(disasm.disasm(image.img[dtor:dtor_e], dtor))
    call_idx = next(i for i, ins in enumerate(dtor_insns)
                    if ins.mnemonic == "call" and ins.operands[0].type == X86_OP_IMM and ins.operands[0].imm == setcap)
    assert call_idx >= 3
    assert (dtor_insns[call_idx - 3].mnemonic, dtor_insns[call_idx - 3].op_str) == ("xor", "r8d, r8d")
    assert (dtor_insns[call_idx - 2].mnemonic, dtor_insns[call_idx - 2].op_str) == (
        "lea", f"rcx, [rdi + {c['gamedata/ts.span_arena']:#x}]"
    )
    assert (dtor_insns[call_idx - 1].mnemonic, dtor_insns[call_idx - 1].op_str) == ("xor", "edx, edx")

    # Verify SpanArenaSetCapacity's inline-reset fast path jumps directly to `mov al, 1; ... ret`
    # with zero CALL instructions between entry and return.
    sc_insns = list(disasm.disasm(image.img[setcap:setcap + 0x80], setcap))
    jmp_ins = sc_insns[-1]
    assert jmp_ins.mnemonic == "jmp" and jmp_ins.operands[0].type == X86_OP_IMM
    epilogue_rva = jmp_ins.operands[0].imm
    epilogue = list(disasm.disasm(image.img[epilogue_rva:epilogue_rva + 0x20], epilogue_rva))
    assert (epilogue[0].mnemonic, epilogue[0].op_str) == ("mov", "al, 1")
    ret_idx = next(i for i, ins in enumerate(epilogue) if ins.mnemonic == "ret")
    assert all(not ins.group(CS_GRP_CALL) for ins in sc_insns + epilogue[:ret_idx])

    # Negative mutation test: changing inline_cap in one compare must break the feature
    mut = copy.copy(image)
    mut_bytes = bytearray(image.img)
    mut_bytes[setcap + 0x57] ^= 1
    mut.img = bytes(mut_bytes)
    _, _, mut_features = Resolver(mut, doc).run()
    assert not mut_features[FEATURE], "mutated inline_cap must fail closed"

    lost_probes(image, side, doc)
    print(
        f"{path.parent.name}: side={side} Reg={reg:#x} Alloc={alloc:#x} Dtor={dtor:#x} SetCap={setcap:#x} "
        f"span={c['gamedata/span.arena']:#x} inline_cap={c['gamedata/span.inline_cap']}"
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, action="append", default=[])
    parser.add_argument("--server", type=Path, action="append", default=[])
    args = parser.parse_args()
    if not args.client and not args.server:
        parser.error("supply at least one --client or --server image")
    client_doc = json.loads((ROOT / "sigdb/symbols/client.d/gamedata.json").read_text())
    server_doc = json.loads((ROOT / "sigdb/symbols/server.d/gamedata.json").read_text())
    for p in args.client:
        check(p, "client", client_doc)
    for p in args.server:
        check(p, "server", server_doc)


if __name__ == "__main__":
    main()
