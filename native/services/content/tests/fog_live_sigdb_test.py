#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Live fog's site and layout (sigdb/symbols/client.d/fog-live.json) on every supplied, read-only game image.

kiln.content's render back-end of game:fog (registry/fog_render.h) runs a mid link inside the renderer's fog update and writes
the renderer's own copy of the fog values there. This test proves, from each client build's code and reflection, what that
relies on:

  1. the definitions resolve once on the client and not at all on the server; both features are on;
  2. the site is the call right after the cached tail's stores, which both paths reach: the generation test's skip lands on the
     tail's first instruction and the copies fall through into it; from there to the site the code is straight (no branch, no
     call) and no branch of the function lands inside it or inside the site's five bytes;
  3. r14 is the fog object: written once, by the prologue's mov r14, rcx, before the site (the site contract's text);
  4. each material's dirty bit is its index (bts i right before material i's 16-byte copy), every store to the dirty mask in
     the update ORs a bit in, and the five copies are evenly spaced on both sides;
  5. every captured copy pairs a resource offset with an object offset that the game's reflection names as the schema field's
     path (regmap/common/fog.json), so each of the 17 fields has exactly one place, and the height pair's places are the ones
     the tail stores from the blended source (store1/store2);
  6. after the site nothing in the update, nor in the direct callees checked below, stores to one of those
     places or to the dirty mask with that object as the base (the material refresh that consumes the bits runs after the
     update returns);
  7. a lost probe turns off only the feature that lists it, and no other client feature lists a fog name;
  8. the qualification's constants are this build's values (for the builds it lists);
  9. the primary frame and retirement call sites use the captured object, and the qualified client still has the measured
     dirty-bit consumer and preview mask. These checks fingerprint instructions, not pixels or all possible views.

Usage: fog_live_sigdb_test.py [--client=<enshrouded.exe> ...] [--server=<enshrouded_server.exe> ...]: the given exes, else every
archived static copy (client-*/enshrouded.exe, server-*/enshrouded_server.exe). Reads the files only; launches nothing.
"""

import argparse
import copy
import hashlib
import json
import struct
import sys
from pathlib import Path

from capstone import CS_AC_WRITE, CS_ARCH_X86, CS_GRP_CALL, CS_GRP_JUMP, CS_GRP_RET, CS_MODE_64, Cs
from capstone.x86 import X86_OP_IMM, X86_OP_MEM, X86_OP_REG, X86_REG_R14

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))

from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
import sides  # noqa: E402

DOC = ROOT / "sigdb/symbols/client.d/fog-live.json"
REGMAP = ROOT / "regmap/common/fog.json"
ARCHIVE = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")  # the archived static copies (runners get them synced)
LIVE, HEIGHT, FADE, NOISE = "render.fog_live", "render.fog_height", "render.fog_fade", "render.fog_noise"
FEATURES = (LIVE, HEIGHT, FADE, NOISE)
UPDATE, SITE, CACHED = "fog/client.FogUpdate", "fog/client.FogUpdated", "fog/client.FogCached"
SITE_OFFSET = 125
MATERIALS = 5
MATERIAL_COPY = 16

# reflection records (tools/kfc/kfc/refl.py): qualified name, its length, inner type (array element / struct base), size, count,
# kind, the hash of the name, fields
REC_QNAME, REC_INNER, REC_SIZE, REC_COUNT, REC_KIND, REC_HASH, REC_FIELDS = 0x20, 0x38, 0x40, 0x48, 0x4C, 0x50, 0x58
FIELD_STRIDE = 0x30
K_STRUCT, K_ARRAY = 0x12, 0x13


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
        va, size = self.im.sections[".pdata"]
        self.pdata = sorted(struct.iter_unpack("<III", self.img[va:va + size // 12 * 12]))
        self.roots = None

    def q(self, rva):
        return struct.unpack_from("<Q", self.img, rva)[0]

    def d(self, rva):
        return struct.unpack_from("<I", self.img, rva)[0]

    # ---- functions (exception table; chained entries are a function's split parts)
    def chunk(self, rva):
        lo, hi = 0, len(self.pdata)
        while lo < hi:
            mid = (lo + hi) // 2
            if self.pdata[mid][0] <= rva:
                lo = mid + 1
            else:
                hi = mid
        c = self.pdata[lo - 1] if lo else None
        return c if c and c[0] <= rva < c[1] else None

    def root(self, entry):
        b, _e, u = entry
        for _ in range(16):
            flags, count = self.img[u] >> 3, self.img[u + 2]
            if not flags & 4:
                return b
            b, _e, u = struct.unpack_from("<III", self.img, u + 4 + ((count + 1) & ~1) * 2)
        return b

    def parts(self, start):
        if self.roots is None:
            self.roots = {}
            for c in self.pdata:
                self.roots.setdefault(self.root(c), []).append((c[0], c[1]))
        return sorted(self.roots.get(start, []))

    def function(self, rva):
        c = self.chunk(rva)
        return self.root(c) if c else None

    def code(self, start):
        return [i for b, e in self.parts(start) for i in self.dis.disasm(self.img[b:e], b)]

    # ---- reflection
    def record(self, name):
        raw = name.encode()
        at = self.img.find(raw)
        while at >= 0:
            ptr = struct.pack("<QQ", self.im.base + at, len(raw))
            for sec in (".rdata", ".data"):
                va, vsz = self.im.sections[sec]
                o = self.img.find(ptr, va, va + vsz)
                while o >= 0:
                    rec = o - REC_QNAME
                    if rec % 8 == 0 and self.d(rec + REC_HASH) == fnv1a32(raw):
                        return rec
                    o = self.img.find(ptr, o + 1, va + vsz)
            at = self.img.find(raw, at + 1)
        raise AssertionError(f"{self.path}: no reflection record of {name}")

    def name(self, rec):
        n, ln = self.q(rec + REC_QNAME), self.q(rec + REC_QNAME + 8)
        return self.img[n - self.im.base:n - self.im.base + ln].decode()

    def fields(self, rec):
        """{name: (offset, type record)}, a struct's base chain first (the base is the record's inner type)."""
        out = {}
        if self.d(rec + REC_KIND) == K_STRUCT and self.q(rec + REC_INNER):
            out.update(self.fields(self.q(rec + REC_INNER) - self.im.base))
        count, fp = self.d(rec + REC_COUNT), self.q(rec + REC_FIELDS)
        assert 0 <= count < 4096, (hex(rec), count)
        for k in range(count if fp else 0):
            e = fp - self.im.base + k * FIELD_STRIDE
            n, ln = self.q(e), self.q(e + 8)
            out[self.img[n - self.im.base:n - self.im.base + ln].decode()] = (self.q(e + 0x18), self.q(e + 0x10) - self.im.base)
        return out

    def path_offset(self, rec, path):
        """A regmap path ("materials[3].densityScale") as (offset in the root type, size of the leaf's type)."""
        off, size = 0, self.d(rec + REC_SIZE)
        for seg in path.split("."):
            index = None
            if seg.endswith("]"):
                seg, index = seg[:-1].split("[")
                index = int(index)
            f = self.fields(rec)
            assert seg in f, (self.name(rec), seg, sorted(f))
            o, rec = f[seg]
            off, size = off + o, self.d(rec + REC_SIZE)
            if index is not None:
                assert self.d(rec + REC_KIND) == K_ARRAY, (path, self.name(rec))
                count, el = self.d(rec + REC_COUNT), self.q(rec + REC_INNER) - self.im.base
                assert index < count and size == count * self.d(el + REC_SIZE), (path, count, size)
                off, rec, size = off + index * self.d(el + REC_SIZE), el, self.d(el + REC_SIZE)
        return off, size


def regmap_paths():
    rows = json.loads(REGMAP.read_text())["rows"]
    return {field: row["paths"][0] for field, row in (rows.items() if isinstance(rows, dict) else rows)}


def mem_write(i, base, disps):
    """i stores to [base + d] (base None: any base) for a d in disps: a memory operand the instruction writes."""
    for op in i.operands:
        if op.type == X86_OP_MEM and op.access & CS_AC_WRITE and op.mem.index == 0 and op.mem.disp in disps and \
                (base is None or op.mem.base == base):
            return True
    return False


def writes_r14(i):
    return any(i.reg_name(r) in ("r14", "r14d", "r14w", "r14b") for r in i.regs_access()[1])


LEGACY = {"a": "rax", "b": "rbx", "c": "rcx", "d": "rdx", "si": "rsi", "di": "rdi", "bp": "rbp", "sp": "rsp"}


def full(name):
    """A general register's 64-bit name (eax, ax, al -> rax; r9d -> r9); other registers as they are."""
    if name.startswith("r") and name[1:2].isdigit():
        return name.rstrip("dwb") if name[-1] in "dwb" else name
    if name in ("rax", "rbx", "rcx", "rdx", "rsi", "rdi", "rbp", "rsp"):
        return name
    core = name.removeprefix("e")
    core = core[:-1] if core.endswith(("l", "h")) and core not in ("bpl", "sil", "dil", "spl") else core
    core = {"bpl": "bp", "sil": "si", "dil": "di", "spl": "sp"}.get(core, core)
    core = core[:-1] if core.endswith("x") else core
    return LEGACY.get(core, name)


def object_stores(code, reg, disps):
    """Stores to [r + d], d in disps, where r holds the object the function got in `reg`: the registers that copy it are
    followed in code order (a fingerprint of the code's shape like the core's site contracts, not a data-flow proof)."""
    held, hits = {reg}, []
    for i in code:
        for op in i.operands:
            if op.type == X86_OP_MEM and op.access & CS_AC_WRITE and op.mem.index == 0 and op.mem.disp in disps and \
                    full(i.reg_name(op.mem.base) or "") in held:
                hits.append(i)
        if i.mnemonic == "mov" and len(i.operands) == 2 and all(o.type == X86_OP_REG for o in i.operands) and \
                full(i.reg_name(i.operands[1].reg)) in held:
            held.add(full(i.reg_name(i.operands[0].reg)))
            continue
        for r in i.regs_access()[1]:
            held.discard(full(i.reg_name(r)))
    return hits


def check_frame(x, symbols, c):
    frame, renderer, retire, update = (symbols["fog/client." + n]["rva"]
                                       for n in ("FogFrame", "RendererUpdate", "FogRetire", "FogUpdate"))
    offset = c["fog/renderer.object"]
    assert offset > 0 and offset % 8 == 0
    assert 0 < c["fog/live.handle"] == c["fog/live.generation"] - 4
    for site, arg, producer in [(frame, "rcx", "mov rcx, qword ptr [rsi + "),
                                (retire, "rdx", f"lea rdx, [rbx + {offset:#x}]")]:
        ins = x.code(x.function(site))
        k = next(j for j, i in enumerate(ins) if i.address == site)
        assert ins[k].mnemonic == "call" and ins[k].operands[0].type == X86_OP_IMM
        if site == frame:
            assert ins[k].operands[0].imm == renderer
        last = next(i for i in reversed(ins[:k]) if any(full(i.reg_name(r)) == arg for r in i.regs_access()[1]))
        assert f"{last.mnemonic} {last.op_str}".startswith(producer), last
        assert not any(i.group(CS_GRP_CALL) for i in ins[:k] if i.address > last.address)
        assert not any(i.group(CS_GRP_JUMP) and i.operands[0].type == X86_OP_IMM and
                       last.address < i.operands[0].imm < site + 5 for i in ins)
    ins = x.code(renderer)
    calls = [k for k, i in enumerate(ins) if i.mnemonic == "call" and i.operands[0].type == X86_OP_IMM
             and i.operands[0].imm == update]
    assert len(calls) == 1, calls
    k = calls[0]
    writes = [i for i in ins[:k] if any(full(i.reg_name(r)) == "rsi" for r in i.regs_access()[1])]
    assert [(i.mnemonic, i.op_str) for i in writes] == [("mov", "rsi, rcx")], writes
    assert [i.mnemonic for i in ins[k-3:k]] == ["mov", "test", "je"]
    assert ins[k-3].op_str == f"rcx, qword ptr [rsi + {offset:#x}]" and ins[k-2].op_str == "rcx, rcx"
    assert ins[k-1].operands[0].imm == ins[k].address + 5
    assert any(i.op_str == f"ebx, dword ptr [r14 + {c['fog/live.handle']:#x}]" for i in x.code(update))


def qualified_consumers(x):
    # Fingerprints for the only qualified client. Re-measure before adding a new qualification.
    def measured(rows):
        ins = {i.address: (i.mnemonic + " " + i.op_str) for i in x.code(x.function(next(iter(rows))))}
        for at, text in rows.items():
            assert ins.get(at) == text, (hex(at), text, ins.get(at))

    # The retire call consumes the old pointer through rdx, passes it to the allocator and clears its slot.
    measured({0x10a06c: "lea rdx, [rbx + 0x164a0]", 0x10a076: "call 0x1bc870"})
    measured({0x1bc879: "mov rdi, qword ptr [rdx]", 0x1bc87c: "mov rsi, rdx",
              0x1bcacd: "mov rdx, rdi", 0x1bcad3: "call qword ptr [rax + 0x10]",
              0x1bca83: "xor r13d, r13d", 0x1bcaea: "mov qword ptr [rsi], r13"})
    # Each instance's index selects its dirty bit. The caller clears the mask after this pass.
    measured({0x1d2a1d: "movzx ecx, byte ptr [rbx + 8]", 0x1d2a21: "mov eax, dword ptr [rsi + 0xc8]",
              0x1d2a27: "bt eax, ecx", 0x1d2a2a: "jae 0x1d2a30", 0x1d2a2c: "or dword ptr [rbx + 0x60], 2"})
    measured({0x1d3974: "call 0x1d2970", 0x1d39f6: "xor r12d, r12d", 0x1d39f9: "mov dword ptr [r14 + 0xc8], r12d"})
    measured({0x1d2c83: "add rcx, rcx", 0x1d2c8a: "movss xmm1, dword ptr [rax + rcx*8 + 0x78]",
              0x1d2c90: "movss xmm2, dword ptr [rax + rcx*8 + 0x80]"})
    # Blended height inputs, the renderer's dispatch, both tail stores and the height packer's reads.
    # These sites establish the source of a sample. They cannot establish how often the blend changes.
    measured({0x125a17c: "movups xmm0, xmmword ptr [rdi + 0x80]", 0x125a186: "lea rdx, [rbp - 0x58]",
              0x125a18d: "movups xmmword ptr [rbp - 0x48], xmm0", 0x125a19e: "call 0xf8290"})
    measured({0x112519: "mov rbx, rdx", 0x112528: "lea rdx, [rsp + 0x20]",
              0x11252d: "movups xmm1, xmmword ptr [rbx + 0x10]", 0x112531: "mov rcx, qword ptr [rdi + 0x164a0]",
              0x112544: "movups xmmword ptr [rsp + 0x30], xmm1", 0x112553: "call 0x1cf870"})
    leaf = x.dis.disasm(x.img[0x1cf870:0x1cf886], 0x1cf870)  # no exception table entry
    assert [(i.mnemonic, i.op_str) for i in leaf] == [
        ("movups", "xmm0, xmmword ptr [rdx]"), ("movups", "xmmword ptr [rcx + 0x468], xmm0"),
        ("movups", "xmm1, xmmword ptr [rdx + 0x10]"), ("movups", "xmmword ptr [rcx + 0x478], xmm1"), ("ret", "")]
    measured({0x1d0cb2: "mov eax, dword ptr [r14 + 0x478]", 0x1d0cb9: "mov dword ptr [r14 + 0xd8], eax",
              0x1d0cc0: "mov eax, dword ptr [r14 + 0x47c]", 0x1d0cc7: "mov dword ptr [r14 + 0xe0], eax"})
    measured({0x1bdeea: "mov rdi, qword ptr [rdx]", 0x1bdf1c: "movss xmm3, dword ptr [rdi + 0xd8]",
              0x1bdf2a: "movss xmm5, dword ptr [rdi + 0xe0]"})
    # The measured character preview requests bits 2,9,20 and optionally 1,13. The fog binding requires bit 3.
    measured({0x24455f: "mov word ptr [rsp + 0x34], 0x902", 0x244566: "mov byte ptr [rsp + 0x36], 0x14",
              0x244576: "bts ecx, eax", 0x24458c: "mov word ptr [rsp + 0x30], 0xd01",
              0x2445a7: "bts eax, edx", 0x2445b4: "or eax, ecx", 0x2445d9: "call 0xf60b0"})
    measured({0x1072a0: "test byte ptr [rsi], 8", 0x1072a3: "je 0x1072ed",
              0x1072ad: "mov rax, qword ptr [rcx + 0x164a0]", 0x1072e6: "mov qword ptr [rdi + 0xb40], rax"})
    measured({0x13c525: "mov rcx, qword ptr [rbx + 0xb40]", 0x13c52c: "call 0x1bf000",
              0x13c531: "test al, al", 0x13c533: "je 0x13c999"})


def check_client(x, doc, paths):
    symbols, constants, features = Resolver(x.im, doc).run()
    bad = {n: s for n, s in symbols.items() if not s.get("ok")}
    assert not bad and all(features[f] for f in FEATURES), (bad, features)
    c = {n: r["value"] for n, r in constants.items() if r.get("ok")}
    site, update, cached = symbols[SITE]["rva"], symbols[UPDATE]["rva"], symbols[CACHED]["rva"]

    check_frame(x, symbols, c)
    # 2. the site: one function, the cached tail reached by both paths, straight to the call
    assert x.function(site) == update and x.function(cached) == update, (hex(site), hex(update))
    assert cached == site - SITE_OFFSET, (hex(cached), hex(site))
    code = x.code(update)
    at = {i.address: k for k, i in enumerate(code)}
    assert site in at and cached in at, "the site and the tail are instruction boundaries"
    call = code[at[site]]
    assert call.mnemonic == "call" and call.size == 5 and call.bytes[0] == 0xE8, call
    before = code[at[cached] - 1]
    assert before.address + before.size == cached and not (before.group(CS_GRP_RET) or before.mnemonic == "jmp"), before
    for i in code[at[cached]:at[site]]:
        assert not (i.group(CS_GRP_JUMP) or i.group(CS_GRP_CALL) or i.group(CS_GRP_RET)), i
    jumps = [i for i in code if (i.group(CS_GRP_JUMP) or i.group(CS_GRP_CALL)) and i.operands[0].type == X86_OP_IMM]
    into = [i for i in jumps if cached < i.operands[0].imm < site + call.size]
    assert not into, into
    to_tail = [i for i in jumps if i.operands[0].imm == cached]
    assert to_tail and all(i.address < cached for i in to_tail), to_tail

    # 3. r14: once, the prologue's mov r14, rcx (the site contract's accepted text), never again before the site
    writes = [i for i in code[:at[site]] if writes_r14(i)]
    assert [(i.mnemonic, i.op_str) for i in writes] == [("mov", "r14, rcx")], writes
    contract = doc["symbols"][SITE]["site"]["reads"]["r14"]
    assert contract == ["mov r14, rcx"], contract

    # 4. dirty bits and the five material copies
    dirty, r0, l0 = c["fog/live.dirty"], c["fog/res.materials"], c["fog/live.materials"]
    stride = (c["fog/res.materials_last"] - r0) // (MATERIALS - 1)
    assert stride * (MATERIALS - 1) == c["fog/res.materials_last"] - r0 == c["fog/live.materials_last"] - l0, c
    assert stride >= MATERIAL_COPY, stride
    texts = [(i.mnemonic, i.op_str) for i in code]
    for m in range(MATERIALS):
        seq = [("mov", f"eax, dword ptr [r14 + {dirty:#x}]"), ("bts", f"eax, {m}"), ("mov", f"dword ptr [r14 + {dirty:#x}], eax"),
               ("movups", f"xmm0, xmmword ptr [r13 + {r0 + m * stride:#x}]"),
               ("movups", f"xmmword ptr [r14 + {l0 + m * stride:#x}], xmm0")]
        assert any(texts[k:k + len(seq)] == seq for k in range(len(texts))), (m, seq)
    for k, i in enumerate(code):
        if mem_write(i, X86_REG_R14, {dirty}):
            assert (i.mnemonic, i.op_str) == ("mov", f"dword ptr [r14 + {dirty:#x}], eax") and texts[k - 1][0] == "bts", i

    # 5. reflection pairs every schema field with one object place
    res = x.record("keen::VolumetricFog3Resource")
    pairs = [(r0 + m * stride, MATERIAL_COPY, l0 + m * stride) for m in range(MATERIALS)]
    for w in ("rain", "snow", "blizzard"):
        pairs.append((c[f"fog/res.{w}"], 4, c[f"fog/live.{w}"]))
    for b in ("barrier_dangerous", "barrier_deadly"):
        pairs.append((c[f"fog/res.{b}"], 16, c[f"fog/live.{b}"]))
    pairs.append((c["fog/res.height"], 8, c["fog/live.height"]))
    pairs.append((c["fog/res.height_density"], 4, c["fog/live.height_density"]))
    pairs.append((c["fog/res.camera_fade_power"], 4, c["fog/live.camera_fade_power"]))
    pairs.append((c["fog/res.detail_noise_xy"], 8, c["fog/live.detail_noise_xy"]))
    pairs.append((c["fog/res.detail_noise_z"], 4, c["fog/live.detail_noise_z"]))
    pairs.append((c["fog/res.detail_noise_morph"], 4, c["fog/live.detail_noise_morph"]))
    pairs.append((c["fog/res.barrier_noise_scale"], 4, c["fog/live.barrier_noise_scale"]))
    pairs.append((c["fog/res.barrier_noise_morph"], 4, c["fog/live.barrier_noise_morph"]))
    derived = {
        "cameraFade.slope": (c["fog/res.camera_fade_end"], c["fog/live.camera_fade_slope"]),
        "cameraFade.offset": (c["fog/res.camera_fade_scale"], c["fog/live.camera_fade_offset"]),
        "noise.cloud.tiling": (c["fog/res.cloud_noise_tiling"], c["fog/live.cloud_noise_inv_tiling"]),
        "noise.cloud.windScale": (c["fog/res.cloud_noise_wind"], c["fog/live.cloud_noise_wind_scale"]),
    }
    places = {}
    for field, path in paths.items():
        off, size = x.path_offset(res, path)
        assert size == 4, (path, size)
        if field in derived:
            want_r, live_o = derived[field]
            assert off == want_r, (field, path, hex(off), hex(want_r))
            places[field] = live_o
            continue
        hit = [lo + off - r for r, n, lo in pairs if r <= off and off + 4 <= r + n]
        assert len(hit) == 1, (field, path, hex(off), hit)
        places[field] = hit[0]
    assert len(set(places.values())) == len(places) == 33, places
    assert dirty not in places.values() and c["fog/live.generation"] not in places.values()
    sources = {c["fog/live.store1.to"]: c["fog/live.store1.from"], c["fog/live.store2.to"]: c["fog/live.store2.from"]}
    height = {f: places[f] for f in ("height.extinction", "height.density")}
    assert set(height.values()) == set(sources), (height, sources)

    # 6. nothing after the site stores to an owned place or the dirty mask through the fog object
    owned = set(places.values()) | {dirty}
    after = code[at[site] + 1:]
    stores = [i for i in after if mem_write(i, X86_REG_R14, owned)]
    assert not stores, stores
    # every direct call after the site that gets the fog object in an argument register (the last write of that register
    # before the call, after the site, is a copy of r14); their whole code stores to none of those places by any base
    args = ("rcx", "rdx", "r8", "r9")
    callees = {}
    for k, i in enumerate(after):
        if i.mnemonic != "call" or i.operands[0].type != X86_OP_IMM:
            continue
        for reg in args:
            last = next((j for j in reversed(after[:k]) if any(full(j.reg_name(r)) == reg for r in j.regs_access()[1])), None)
            if last is not None and (last.mnemonic, last.op_str) == ("mov", f"{reg}, r14"):
                callees.setdefault(i.operands[0].imm, set()).add(reg)
    assert callees, "the update hands its object on after the site"
    for t, regs in callees.items():
        start = x.function(t)
        assert start == t, hex(t)
        for reg in regs:
            hits = object_stores(x.code(start), reg, owned)
            assert not hits, (hex(t), reg, hits)

    # 7. a lost probe holds only the feature that lists it; nobody else lists a fog name
    merged = sides.merged(ROOT / "sigdb/symbols/client.json")
    ours = set(doc["symbols"]) | set(c) | {CACHED}
    for f, d in merged["features"].items():
        if f not in FEATURES:
            assert not ours & set(d.get("symbols", []) + d.get("constants", [])), f
    for probe in [n for n in doc["symbols"] if n.startswith("@")]:
        cut = copy.deepcopy(doc)
        del cut["symbols"][probe]
        _, _, feats = Resolver(x.im, cut).run()
        lists = {f for f in FEATURES if probe in doc["features"][f]["symbols"]}
        assert {f for f in FEATURES if not feats[f]} == lists, (probe, feats)

    # 8. the qualification's measured values hold on the builds it lists
    sha = hashlib.sha256(Path(x.path).read_bytes()).hexdigest()
    listed = 0
    for f in FEATURES:
        for b in doc["features"][f]["qualification"]["builds"]:
            if b["exe_sha256"] == sha:
                listed += 1
                assert b["constants"] == {n: c[n] for n in doc["features"][f]["constants"]}, (f, b["constants"])
    if listed:
        qualified_consumers(x)
    print(f"{Path(x.path).parent.name}: site {site:#x} in {update:#x}, tail {cached:#x}, dirty {dirty:#x}, "
          f"materials {l0:#x}+{stride:#x}·i, height {height} from {sources}, callees {sorted(hex(t) for t in callees)} clean, "
          f"{'qualified' if listed == len(FEATURES) else 'not in the qualification'}")
    return sha, listed == len(FEATURES)


def check_server(x, doc):
    symbols, _c, features = Resolver(x.im, doc).run()
    assert not symbols[UPDATE]["ok"] and "0 matches" in symbols[UPDATE]["error"], symbols[UPDATE]
    assert not any(features[f] for f in FEATURES)
    print(f"{Path(x.path).parent.name}: no fog update (a server renders no fog)")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--client", type=Path, action="append", default=[])
    ap.add_argument("--server", type=Path, action="append", default=[])
    a = ap.parse_args()
    clients = a.client or sorted(ARCHIVE.glob("client-*/enshrouded.exe"))
    servers = a.server or ([] if a.client else sorted(ARCHIVE.glob("server-*/enshrouded_server.exe")))
    if not clients:
        print(f"SKIP live fog site: no client exe given and none archived under {ARCHIVE}")
        return
    doc = json.loads(DOC.read_text())
    paths = regmap_paths()
    assert len(paths) == 33, sorted(paths)
    qualified = set()
    for p in clients:
        sha, q = check_client(Exe(p), doc, paths)
        if q:
            qualified.add(sha)
    for p in servers:
        check_server(Exe(p), doc)
    for f in FEATURES:
        for b in doc["features"][f]["qualification"]["builds"]:
            assert a.client or b["exe_sha256"] in qualified, f"{f}: qualified build {b['exe_sha256'][:8]} was not checked"
    print(f"fog_live_sigdb_test: {len(clients)} client(s), {len(servers)} server(s): all checks passed")


if __name__ == "__main__":
    main()
