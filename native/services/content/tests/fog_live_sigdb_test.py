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
  6. after the site nothing in the update, nor in the two functions it then calls with the fog object, stores to one of those
     places or to the dirty mask with that object as the base (the material refresh that consumes the bits runs after the
     update returns);
  7. a lost probe turns off only the feature that lists it, and no other client feature lists a fog name;
  8. the qualification's constants are this build's values (for the builds it lists).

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
LIVE, HEIGHT = "render.fog_live", "render.fog_height"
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


def check_client(x, doc, paths):
    symbols, constants, features = Resolver(x.im, doc).run()
    bad = {n: s for n, s in symbols.items() if not s.get("ok")}
    assert not bad and features[LIVE] and features[HEIGHT], (bad, features)
    c = {n: r["value"] for n, r in constants.items() if r.get("ok")}
    site, update, cached = symbols[SITE]["rva"], symbols[UPDATE]["rva"], symbols[CACHED]["rva"]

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
    places = {}
    for field, path in paths.items():
        off, size = x.path_offset(res, path)
        assert size == 4, (path, size)
        hit = [lo + off - r for r, n, lo in pairs if r <= off and off + 4 <= r + n]
        assert len(hit) == 1, (field, path, hex(off), hit)
        places[field] = hit[0]
    assert len(set(places.values())) == len(places) == 17, places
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
        if f not in (LIVE, HEIGHT):
            assert not ours & set(d.get("symbols", []) + d.get("constants", [])), f
    for probe in [n for n in doc["symbols"] if n.startswith("@")]:
        cut = copy.deepcopy(doc)
        del cut["symbols"][probe]
        _, _, feats = Resolver(x.im, cut).run()
        lists = {f for f in (LIVE, HEIGHT) if probe in doc["features"][f]["symbols"]}
        assert {f for f in (LIVE, HEIGHT) if not feats[f]} == lists, (probe, feats)

    # 8. the qualification's measured values hold on the builds it lists
    sha = hashlib.sha256(Path(x.path).read_bytes()).hexdigest()
    listed = 0
    for f in (LIVE, HEIGHT):
        for b in doc["features"][f]["qualification"]["builds"]:
            if b["exe_sha256"] == sha:
                listed += 1
                assert b["constants"] == {n: c[n] for n in doc["features"][f]["constants"]}, (f, b["constants"])
    print(f"{Path(x.path).parent.name}: site {site:#x} in {update:#x}, tail {cached:#x}, dirty {dirty:#x}, "
          f"materials {l0:#x}+{stride:#x}·i, height {height} from {sources}, callees {sorted(hex(t) for t in callees)} clean, "
          f"{'qualified' if listed == 2 else 'not in the qualification'}")
    return sha, listed == 2


def check_server(x, doc):
    symbols, _c, features = Resolver(x.im, doc).run()
    assert not symbols[UPDATE]["ok"] and "0 matches" in symbols[UPDATE]["error"], symbols[UPDATE]
    assert not features[LIVE] and not features[HEIGHT]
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
    assert len(paths) == 17, sorted(paths)
    qualified = set()
    for p in clients:
        sha, q = check_client(Exe(p), doc, paths)
        if q:
            qualified.add(sha)
    for p in servers:
        check_server(Exe(p), doc)
    for f in (LIVE, HEIGHT):
        for b in doc["features"][f]["qualification"]["builds"]:
            assert a.client or b["exe_sha256"] in qualified, f"{f}: qualified build {b['exe_sha256'][:8]} was not checked"
    print(f"fog_live_sigdb_test: {len(clients)} client(s), {len(servers)} server(s): all checks passed")


if __name__ == "__main__":
    main()
