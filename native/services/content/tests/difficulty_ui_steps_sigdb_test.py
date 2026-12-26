#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""difficultyUi's 32 steps per list (0.2.0-dev.33.17) on every supplied, read-only client image.

The world settings menu's Detailed Settings copies each slider's steps (keen::FbUiBundle difficultySettings.settingValues.<option>.steps,
a BlobArray<float>) into a dynamic array of the menu's own: 32 floats of inline storage, capacity 32, a grow callback, and an allocator
word of 0. A list of more than 32 steps makes the copy grow the array, and with no allocator the game stops with "No allocator set in
BaseDynamicArray" (HadToRegister's crash with a data pack of lists up to 217 steps, client 27410447). Kiln's difficultyUi schema says
maxItems 32 for every list; this test proves, from the code of each build, that 32 is what the menu holds:

  1. reflection: the offset of every option's steps header in keen::FbUiBundle;
  2. every instruction that addresses such a header leads, at its next call, to one copy helper; every option but durability and
     worldRefreshTime (no reader: read "never" rows) is read at least once;
  3. the helper grows the array only when the list holds more than its capacity, through the array's grow callback, with no
     "may fail" flag;
  4. each reading function (or the constructor it calls) builds the array with the inline storage, capacity 32, the grow callback and
     an allocator word of 0;
  5. the grow callback ends in the array's resize, whose inline storage is 32 floats and which, past it with an allocator word of 0
     and no "may fail" flag, takes the "No allocator set in BaseDynamicArray" stop.

Usage: difficulty_ui_steps_sigdb_test.py [--exe=<client enshrouded.exe> ...] [--require-all]: the given exes, else every client
build of regmap/client from KILN_GAME_EXES_CACHE (<sha256>.exe) or the archive (client-<build>/enshrouded.exe). Reads the files only.
"""

import argparse
import json
import os
import struct
import sys
from pathlib import Path

from capstone import CS_ARCH_X86, CS_MODE_64, Cs
from capstone.x86 import X86_OP_IMM, X86_OP_MEM, X86_OP_REG, X86_REG_RIP

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))

from peimg import Image  # noqa: E402

LIMIT = 32
SCHEMA = ROOT / "schema/registry/difficultyUi.json"
ARCHIVE = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")  # the archived static copies (runners get them synced)
NO_ALLOCATOR = b"No allocator set in BaseDynamicArray"
NO_CHANGE = b"Cannot increase slice capacity"
UNREAD = {"durability", "worldRefreshTime"}  # no located reader: read "never" rows in regmap/common/difficultyUi.json

# reflection records (tools/kfc/kfc/refl.py): qualified name, its length, the hash of the name, fields
REC_QNAME, REC_COUNT, REC_HASH, REC_FIELDS = 0x20, 0x48, 0x50, 0x58
FIELD_STRIDE = 0x30


def fnv1a32(b):
    h = 0x811C9DC5
    for c in b:
        h = ((h ^ c) * 0x01000193) & 0xFFFFFFFF
    return h


class Exe:
    def __init__(self, path):
        self.path = path
        self.im = Image(path)
        self.img = self.im.img
        self.dis = Cs(CS_ARCH_X86, CS_MODE_64)
        self.dis.detail = True
        self.roots = None
        self.pdata = self._pdata()

    def q(self, rva):
        return struct.unpack_from("<Q", self.img, rva)[0]

    def d(self, rva):
        return struct.unpack_from("<I", self.img, rva)[0]

    def _pdata(self):
        b = Path(self.path).read_bytes()
        pe = struct.unpack_from("<I", b, 0x3C)[0]
        opt = pe + 24
        rva, size = struct.unpack_from("<II", b, opt + 112 + 3 * 8)  # data directory 3: the exception table
        rows = sorted(struct.unpack_from("<III", self.img, rva + i) for i in range(0, size, 12))
        return rows

    def chunk(self, rva):
        """The exception-table entry [begin, end) holding rva, or None (a leaf has none)."""
        lo, hi = 0, len(self.pdata)
        while lo < hi:
            mid = (lo + hi) // 2
            if self.pdata[mid][0] <= rva:
                lo = mid + 1
            else:
                hi = mid
        return self.pdata[lo - 1] if lo and self.pdata[lo - 1][0] <= rva < self.pdata[lo - 1][1] else None

    def root(self, entry):
        """The primary entry's begin of a chained unwind entry (a function's cold or split parts chain to its start)."""
        b, e, u = entry
        for _ in range(16):
            flags, count = self.img[u] >> 3, self.img[u + 2]
            if not flags & 4:
                return b
            b, e, u = struct.unpack_from("<III", self.img, u + 4 + ((count + 1) & ~1) * 2)
        return b

    def function(self, rva):
        """The start of the function holding rva (its primary entry), or None."""
        c = self.chunk(rva)
        return self.root(c) if c else None

    def parts(self, start):
        """Every [begin, end) of the function starting at start, in address order."""
        if self.roots is None:
            self.roots = {}
            for c in self.pdata:
                self.roots.setdefault(self.root(c), []).append((c[0], c[1]))
        return sorted(self.roots.get(start, []))

    def size(self, start):
        return sum(e - b for b, e in self.parts(start))

    def code(self, start):
        """The instructions of every part of the function starting at start."""
        return [i for b, e in self.parts(start) for i in self.dis.disasm(self.img[b:e], b)]

    def strings(self, needle):
        out, at = [], self.img.find(needle)
        while at >= 0:
            out.append(at)
            at = self.img.find(needle, at + 1)
        return out

    def rip_target(self, i, op):
        return i.address + i.size + op.mem.disp if op.type == X86_OP_MEM and op.mem.base == X86_REG_RIP else None

    def lea_targets(self, code):
        out = []
        for i in code:
            if i.mnemonic == "lea" and len(i.operands) == 2:
                t = self.rip_target(i, i.operands[1])
                if t is not None:
                    out.append((i, t))
        return out

    # ---- reflection
    def record(self, name):
        """The reflection record of a type by its qualified name: a record points at its name, says its length and its hash."""
        raw = name.encode()
        h = fnv1a32(raw)
        for at in self.strings(raw):
            ptr = struct.pack("<QQ", self.im.base + at, len(raw))
            for sec in (".rdata", ".data"):
                va, vsz = self.im.sections[sec]
                o = self.img.find(ptr, va, va + vsz)
                while o >= 0:
                    rec = o - REC_QNAME
                    if rec % 8 == 0 and self.d(rec + REC_HASH) == h:
                        return rec
                    o = self.img.find(ptr, o + 1, va + vsz)
        raise AssertionError(f"{self.path}: no reflection record of {name}")

    def fields(self, rec):
        count, fp = self.d(rec + REC_COUNT), self.q(rec + REC_FIELDS)
        assert fp and 0 < count < 4096, (hex(rec), count)
        fr = fp - self.im.base
        out = {}
        for k in range(count):
            e = fr + k * FIELD_STRIDE
            n, ln = self.q(e), self.q(e + 8)
            name = self.img[n - self.im.base:n - self.im.base + ln].decode()
            out[name] = (self.q(e + 0x18), self.q(e + 0x10) - self.im.base)
        return out


def headers(x, options):
    """Every option's steps header offset in keen::FbUiBundle, from the build's reflection."""
    bundle = x.fields(x.record("keen::FbUiBundle"))
    ds_off, ds_rec = bundle["difficultySettings"]
    sv_off, sv_rec = x.fields(ds_rec)["settingValues"]
    values = x.fields(sv_rec)
    assert set(options) <= set(values), sorted(set(options) - set(values))  # the menu's other settings are not step lists
    out = {}
    for name in options:
        off, rec = values[name]
        steps_off = x.fields(rec)["steps"][0]
        out[name] = ds_off + sv_off + off + steps_off
    return out


def reader_sites(x, header):
    """Instructions that address the header (a displacement or an immediate of its offset) and the first call after each."""
    sites = []
    va, vsz = x.im.text_va, len(x.im.text)
    raw = struct.pack("<I", header)
    at = x.img.find(raw, va, va + vsz)
    while at >= 0:
        for start in range(at - 1, at - 9, -1):
            got = list(x.dis.disasm(x.img[start:start + 16], start, 1))
            if not got or start + got[0].size < at + 4:
                continue
            i = got[0]
            if any((op.type == X86_OP_MEM and op.mem.base not in (0, X86_REG_RIP) and op.mem.disp == header)
                   or (op.type == X86_OP_IMM and op.imm == header and i.mnemonic in ("add", "mov", "lea")) for op in i.operands):
                c = x.chunk(i.address)
                if c is None:
                    break
                f = x.root(c)
                after = [c for c in x.dis.disasm(x.img[i.address:min(c[1], i.address + 0x80)], i.address, 24)]
                call = next((c for c in after if c.mnemonic == "call"), None)
                if call is not None and call.operands[0].type == X86_OP_IMM:
                    sites.append((i.address, f, call.operands[0].imm))
                break
        at = x.img.find(raw, at + 1, va + vsz)
    return sites


def mem(op):
    return op.type == X86_OP_MEM and op.mem.index == 0


def helper_shape(x, helper):
    """The copy helper: the array's offset in the reading config, its capacity and grow callback after it, and the stop it takes
    with no grow callback. Offsets are followed through a register that holds the config plus a constant (lea rdi, [rcx+0x88])."""
    assert x.function(helper) == helper, hex(helper)
    code = x.code(helper)
    at = {"rcx": 0}  # registers holding the config (rcx at entry) plus an offset
    caps, grows, array = [], [], None
    for k, i in enumerate(code):
        ops = i.operands
        if i.mnemonic == "lea" and len(ops) == 2 and mem(ops[1]) and x.dis.reg_name(ops[1].mem.base) in at:
            reg, off = x.dis.reg_name(ops[0].reg), at[x.dis.reg_name(ops[1].mem.base)] + ops[1].mem.disp
            if reg == "r8":
                caps.append(off)  # lea r8, [cfg+CAP]; cmp count, [r8]
            else:
                at[reg] = off
        elif i.mnemonic == "cmp" and len(ops) == 2 and mem(ops[1]) and x.dis.reg_name(ops[1].mem.base) in at:
            caps.append(at[x.dis.reg_name(ops[1].mem.base)] + ops[1].mem.disp)
        elif i.mnemonic == "mov" and len(ops) == 2 and ops[0].type == X86_OP_REG and x.dis.reg_name(ops[0].reg) == "rax" and mem(ops[1]) \
                and x.dis.reg_name(ops[1].mem.base) in at:
            grows.append(at[x.dis.reg_name(ops[1].mem.base)] + ops[1].mem.disp)
        elif (i.mnemonic, i.op_str) == ("call", "rax"):
            before = code[max(0, k - 6):k]
            assert ("xor", "r8d, r8d") in [(b.mnemonic, b.op_str) for b in before], hex(i.address)  # no "may fail" flag
            for b in before:
                if b.mnemonic == "add" and b.op_str.startswith("rcx, "):
                    array = b.operands[1].imm
                if b.mnemonic == "mov" and b.op_str.startswith("rcx, ") and b.operands[1].type == X86_OP_REG:
                    array = at.get(x.dis.reg_name(b.operands[1].reg))
            break
    assert array is not None and array + 0x10 in caps and array + 0x18 in grows, \
        (hex(helper), array, [hex(c) for c in caps], [hex(g) for g in grows])
    assert any(x.img[t:t + len(NO_CHANGE)] == NO_CHANGE for _, t in x.lea_targets(code)), hex(helper)
    return array


def resize_shape(x, grow):
    """The grow callback tail-jumps to the array's resize: inline storage 32 floats, then the allocator word or the stop."""
    head = list(x.dis.disasm(x.img[grow:grow + 0x60], grow, 24))
    jump = next(i for i in head if i.mnemonic == "jmp" and i.operands[0].type == X86_OP_IMM)
    resize = jump.operands[0].imm
    assert x.function(resize) == resize, hex(resize)
    code = x.code(resize)
    texts = [(i.mnemonic, i.op_str) for i in code]
    assert ("mov", f"edx, {LIMIT:#x}") in texts, hex(resize)                 # the inline capacity
    assert any(m == "cmp" and o.endswith(f", {LIMIT:#x}") for m, o in texts), hex(resize)
    assert any(m == "lea" and o.endswith("[rcx + 0x28]") for m, o in texts), hex(resize)   # inline storage after the allocator word
    k = next(n for n, (m, o) in enumerate(texts) if (m, o) == ("mov", "rax, qword ptr [rcx + 0x20]"))
    assert texts[k + 2] == ("and", "rcx, 0xfffffffffffffffe"), texts[k:k + 4]  # the allocator word (bit 0: a flag)
    # with no allocator: the "may fail" flag (r8b) decides between returning false and the stop
    assert texts[k + 4] == ("test", "r8b, r8b") and texts[k + 5][0] == "je", texts[k:k + 6]
    stop = int(texts[k + 5][1], 16)
    tail = list(x.dis.disasm(x.img[stop:stop + 0x20], stop))
    t = next(x.rip_target(i, i.operands[1]) for i in tail if i.mnemonic == "lea")
    assert x.img[t:t + len(NO_ALLOCATOR)] == NO_ALLOCATOR, hex(stop)
    return resize


def zero(code, k, reg):
    """reg holds 0 at code[k] as far as the instructions before it in the listing say (its last write is a self-xor or a 0)."""
    names = {reg, {"rdx": "edx", "rdi": "edi", "r8": "r8d", "rsi": "esi", "rbx": "ebx", "r9": "r9d", "r12": "r12d", "r13": "r13d",
                   "r14": "r14d", "r15": "r15d", "rax": "eax", "rcx": "ecx"}.get(reg, reg)}
    for i in reversed(code[:k]):
        ops = i.op_str.split(", ")
        if ops and ops[0] in names and i.mnemonic not in ("cmp", "test", "push") and not i.mnemonic.startswith("j"):
            return (i.mnemonic == "xor" and len(ops) == 2 and ops[0] == ops[1]) or (i.mnemonic == "mov" and ops[1] in ("0", "0x0"))
        if i.mnemonic == "call" and reg in ("rax", "rcx", "rdx", "r8", "r9", "r10", "r11"):  # a call keeps the nonvolatile ones
            return False
    return False


def builds_arrays(x, func, grow, array):
    """func (or a constructor it calls) builds a reading config: inline data, capacity 32, the grow callback, allocator 0."""
    code = x.code(func)

    def const(k, reg):
        """The 16 bytes an xmm register holds at code[k]: its last load from a rip constant before it, if that is its last write."""
        for i in reversed(code[max(0, k - 64):k]):
            if i.operands and i.operands[0].type == X86_OP_REG and x.dis.reg_name(i.operands[0].reg) == reg:
                t = x.rip_target(i, i.operands[1]) if len(i.operands) == 2 and i.mnemonic in ("movdqa", "movups", "movaps", "movdqu") else None
                return x.img[t:t + 16] if t is not None else b""
        return b""

    found = 0
    for n, i in enumerate(code):
        if not (i.mnemonic == "lea" and x.rip_target(i, i.operands[1]) == grow):
            continue
        reg = x.dis.reg_name(i.operands[0].reg)
        store = next((s for s in code[n + 1:n + 16] if s.mnemonic == "mov" and len(s.operands) == 2 and mem(s.operands[0])
                      and s.operands[1].type == X86_OP_REG and x.dis.reg_name(s.operands[1].reg) == reg), None)
        if store is None:  # a copy of another config (it takes the other's grow callback): not a new one
            continue
        base, g = x.dis.reg_name(store.operands[0].mem.base), store.operands[0].mem.disp
        win = code[max(0, n - 48):n + 48]
        at = lambda d: [s for s in win if len(s.operands) == 2 and mem(s.operands[0])  # noqa: E731
                        and x.dis.reg_name(s.operands[0].mem.base) == base and s.operands[0].mem.disp == d]
        # capacity 32 (with count 0): one 16-byte store of {0, 32} at the count, or an immediate store of 32 at the capacity
        cap = [s for s in at(g - 0x10) if s.mnemonic.startswith("mov") and s.operands[1].type == X86_OP_REG
               and const(code.index(s), x.dis.reg_name(s.operands[1].reg)) == struct.pack("<QQ", 0, LIMIT)]
        cap += [s for s in at(g - 0x08) if s.mnemonic == "mov" and s.operands[1].type == X86_OP_IMM and s.operands[1].imm == LIMIT]
        # the data pointer at the array: its inline storage, 0x28 past it (lea r, [base+g+0x10]; mov [base+g-0x18], r)
        data = [s for s in at(g - 0x18) if s.mnemonic == "mov" and s.operands[1].type == X86_OP_REG]
        # the allocator word after the grow callback: 0
        alloc = [s for s in at(g + 0x08) if s.mnemonic == "mov" and (
            (s.operands[1].type == X86_OP_IMM and s.operands[1].imm == 0)
            or (s.operands[1].type == X86_OP_REG and zero(code, code.index(s), x.dis.reg_name(s.operands[1].reg))))]
        assert cap and data and alloc, (hex(func), hex(i.address), "a config of another shape", bool(cap), bool(data), bool(alloc))
        found += 1
    if found:
        return found
    # the constructor the function calls (it builds the config in place: rcx = config)
    for i in code:
        if i.mnemonic == "call" and i.operands[0].type == X86_OP_IMM:
            callee = i.operands[0].imm
            if x.function(callee) == callee and x.size(callee) < 0x400 and \
                    any(t == grow for _, t in x.lea_targets(x.code(callee))):
                if builds_arrays(x, callee, grow, array):
                    return 1
    return 0


def check(path, options):
    x = Exe(path)
    hdr = headers(x, options)
    sites = {name: reader_sites(x, h) for name, h in hdr.items()}
    read = {name for name, s in sites.items() if s}
    assert read == set(options) - UNREAD, ("read", sorted(set(options) - UNREAD - read), "unexpected", sorted(read & UNREAD))
    helpers = {h for s in sites.values() for _, _, h in s}
    assert len(helpers) == 1, [hex(h) for h in helpers]
    helper = helpers.pop()
    array = helper_shape(x, helper)
    funcs = {f for s in sites.values() for _, f, _ in s}
    # the grow callback: a function whose address a reading function (or the constructor it calls) stores, ending in the resize
    grows = set()
    for f in funcs:
        code = x.code(f)
        cands = [t for _, t in x.lea_targets(code)]
        for i in code:
            if i.mnemonic == "call" and i.operands[0].type == X86_OP_IMM:
                c = i.operands[0].imm
                if x.function(c) == c and x.size(c) < 0x400:
                    cands += [t for _, t in x.lea_targets(x.code(c))]
        for t in set(cands):
            head = list(x.dis.disasm(x.img[t:t + 0x60], t, 24)) if x.im.text_va <= t < x.im.text_va + len(x.im.text) else []
            jmp = next((i for i in head if i.mnemonic == "jmp" and i.operands[0].type == X86_OP_IMM), None)
            if jmp and "ret" in [i.mnemonic for i in head] and x.function(t) is None:
                try:
                    resize_shape(x, t)
                    grows.add(t)
                except (AssertionError, StopIteration, IndexError):
                    pass
    assert len(grows) == 1, [hex(g) for g in grows]
    grow = grows.pop()
    resize = resize_shape(x, grow)
    for f in sorted(funcs):
        assert builds_arrays(x, f, grow, array), (hex(f), "no config of capacity 32, inline data, allocator 0")
    n = sum(len(s) for s in sites.values())
    print(f"{Path(path).parent.name}: {n} reads of {len(read)} lists in {len(funcs)} functions -> copy {helper:#x} -> grow {grow:#x} -> "
          f"resize {resize:#x}: {LIMIT} inline steps, no allocator past them")
    return n


def recorded_builds():
    """The client builds Kiln maps difficultyUi on (regmap/client/<sha256>.json): their archived static copies, when present."""
    cache = Path(os.environ.get("KILN_GAME_EXES_CACHE", Path.home() / ".local/state/kiln/exe-cache"))
    out = []
    for rec in sorted((ROOT / "regmap/client").glob("*.json")):
        sha = rec.stem
        build = json.loads((ROOT / "sigdb/builds/client" / rec.name).read_text(encoding="utf-8")).get("steam_build")
        path = cache / (sha + ".exe")
        if not path.is_file():
            path = ARCHIVE / f"client-{build}" / "enshrouded.exe"
        out.append((build, sha, path))
    return out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--exe", action="append", default=[], help="a client exe (default: every build of regmap/client)")
    ap.add_argument("--require-all", action="store_true", help="fail when a recorded build's exe is absent")
    a = ap.parse_args()
    schema = json.loads(SCHEMA.read_text(encoding="utf-8"))
    options = list(schema["fields"])
    assert all(f.get("maxItems") == LIMIT for f in schema["fields"].values()), "the schema's maxItems is the menu's limit"
    exes = [Path(e) for e in a.exe if e]
    if not exes:
        for build, sha, path in recorded_builds():
            if path.is_file():
                exes.append(path)
            elif a.require_all:
                raise AssertionError(f"client {build} ({sha[:12]}): no archived executable")
            else:
                print(f"SKIP client {build}: archived executable absent")
    for e in exes:
        check(e, options)
    print(f"difficulty-ui-steps-sigdb: {len(exes)} build(s) hold {LIMIT} steps per list")
    return 0


if __name__ == "__main__":
    sys.exit(main())
