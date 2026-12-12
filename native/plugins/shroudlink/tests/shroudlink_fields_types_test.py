#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""kiln-shroudlink's component fields by name and raised event types come from kiln.types: parity with upstream's
compiled-in tables, against explicit static executable copies.

    python3 -I native/plugins/shroudlink/tests/shroudlink_fields_types_test.py --reference <exe> [--exe <exe> ...]

Never runs the game. Reads each exe's static type table the way kiln.types does (native/services/types/scan.h
find_type_table, field_entry, scalar_layout; types.cpp type_by_name, type_by_hash, type_info, type_field), then
resolves fields the way Kiln's build of shroudlink does (kiln_svc.rs `Types::walk`, kiln_fields.rs `layout`, `leaf`,
`component_hash`; game_events.rs `queue`):
  - every row of upstream's `component_fields.tsv` (generated for one build) by its layout name and size: offset,
    size and kind;
  - the SDK's COMPONENT_TYPES hashes (the component's descriptor hash, `keen::ecs::Component` excluded) and
    EVENT_TYPES hashes and sizes (what raise_event accepts);
  - the paths Ascension reads and writes, and TestEvent1 / LevelUpEvent.
On --reference (the build the tables were generated for: 27235125 for shroudlink 0.9.0) everything must match; on
every --exe the differences are reported, never failed (the tables are one build's, the lookup is the running one's).
"""
import argparse
import re
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image  # noqa: E402

UPSTREAM = ROOT / "native/plugins/shroudlink/upstream"
TSV = UPSTREAM / "server/src/component_fields.tsv"
SDK_COMPONENTS = UPSTREAM / "sdk/src/component_types.rs"
SDK_EVENTS = UPSTREAM / "sdk/src/event_types.rs"

# scan.h `td`: TypeMetadata layout (Kiln's types service reads the game's table with these)
NAME, QNAME, INNER, SIZE, COUNT, KIND, HASH, FIELDS, BYTES = 0x00, 0x20, 0x38, 0x40, 0x48, 0x4C, 0x50, 0x58, 0x90
FSTRIDE, FTYPE, FOFF = 0x30, 0x10, 0x18
# kiln_types.h KILN_TYPE_*
BOOL, ENUM, BITMASK8, BITMASK64, TYPEDEF, STRUCT, STATIC_ARRAY, OBJECT_REFERENCE, GUID = 1, 12, 13, 16, 17, 18, 19, 28, 29
KINDS = {1: "bool", 2: "u8", 3: "i8", 4: "u16", 5: "i16", 6: "u32", 7: "i32", 8: "u64", 9: "i64", 10: "f32", 11: "f64",
         12: "enum", 13: "bits", 14: "bits", 15: "bits", 16: "bits", 28: "ref", 29: "guid"}
# kiln_svc.rs / kiln_fields.rs limits
MAX_ARRAY, MAX_CHAIN, MAX_PATH, MAX_PAYLOAD = 16, 64, 512, 0x100

# Ascension's fields (component, stored size, path) -> (offset, size, kind) on 27235125 (fields-events design)
ASCENSION = {
    ("FallDamage", 16, "wasFalling"): (0, 1, "bool"),
    ("FallDamage", 16, "fallStartAltitude"): (4, 4, "f32"),
    ("PlayerSpawnPoint", 204, "target"): (0, 1, "enum"),
    ("Faction", 1, "faction"): (0, 1, "enum"),
    ("SpawnLimit", 1, "spawnLimitPool"): (0, 1, "enum"),
    ("OwnerRelationship", 4, "ownerEntityId.id"): (0, 4, "u32"),
    ("Actor", 3832, "currentState"): (3064, 8, "bits"),
    ("Actor", 3832, "currentAction.playbackContext.state"): (433, 1, "bits"),
    ("Actor", 3832, "currentAction.playbackContext.setStateMask"): (3024, 8, "bits"),
    ("Actor", 3832, "currentAction.playbackContext.unsetStateMask"): (3032, 8, "bits"),
    ("LifeTime", 24, "preventDestroy"): (17, 1, "bool"),
    ("LifeTime", 24, "endOfLife.value"): (8, 8, "i64"),
    ("LifeTime", 24, "lifeTime.value"): (0, 8, "i64"),
    ("CurrentTransform", 56, "transform.position.y"): (8, 8, "i64"),
}
NOT_LEAVES = [("Actor", 3832, "currentAction"), ("CurrentTransform", 56, "transform")]
EVENTS = {"TestEvent1": (0xBDB78CD0, 4), "LevelUpEvent": (0x4183785E, 56)}


def fnv(s):
    h = 0x811C9DC5
    for c in s:
        h = ((h ^ c) * 0x01000193) & 0xFFFFFFFF
    return h


def scalar_layout(kind, size):
    """scan.h scalar_layout: type_info refuses a type whose kind and size disagree."""
    if kind in (1, 2, 3, 13):
        return size == 1
    if kind in (4, 5, 14):
        return size == 2
    if kind in (6, 7, 10, 15):
        return size == 4
    if kind in (8, 9, 11, 16):
        return size == 8
    if kind == 12:
        return size in (1, 2, 4, 8)
    if kind in (28, 29):
        return size == 16
    return 17 <= kind <= 27


class KilnTypes:
    """kiln.types over an exe file: the table, its lookups and type_info / type_field with their checks."""

    def __init__(self, exe):
        im = Image(exe)
        self.base, self.mem = im.base, im.img
        lo, size = im.sections[".rdata"]
        self.rdata = (im.base + lo, im.base + lo + size)
        self.find_table()
        self.index = {t: i for i, t in enumerate(self.types)}
        self.by_hash, self.by_qname = {}, {}
        for t in self.types:
            h = self.d(t + HASH)
            self.by_hash[h] = t if self.by_hash.get(h, t) == t else 0  # unique_insert: a shared hash finds nothing
            self.by_qname.setdefault(self.s(t + QNAME), t)

    def has(self, va, n):
        return self.base <= va and va - self.base + n <= len(self.mem)

    def q(self, va):
        return struct.unpack_from("<Q", self.mem, va - self.base)[0] if self.has(va, 8) else 0

    def d(self, va):
        return struct.unpack_from("<I", self.mem, va - self.base)[0] if self.has(va, 4) else 0

    def b(self, va):
        return self.mem[va - self.base] if self.has(va, 1) else 0

    def s(self, va):
        p, n = self.q(va), self.q(va + 8)
        if n == 0 or n > 4096 or not self.has(p, n):
            return ""
        return self.mem[p - self.base:p - self.base + n].decode("utf-8", "replace")

    def is_type(self, t):
        if not self.has(t, BYTES):
            return False
        qn = self.s(t + QNAME)
        return bool(qn) and fnv(qn.encode()) == self.d(t + HASH)

    def find_table(self):
        lo, hi = self.rdata
        rd = self.mem[lo - self.base:hi - self.base]

        def cstr(text):
            i = rd.find(b"\0" + text + b"\0")
            return 0 if i < 0 else lo + i + 1

        def qwords(v):
            pat, out, i = struct.pack("<Q", v), [], 0
            while (i := rd.find(pat, i)) >= 0:
                if (lo + i) % 8 == 0:
                    out.append(lo + i)
                i += 1
            return out

        def lst(at, want):
            if self.s(at) != want:
                return 0, 0
            va, n = self.q(at + 16), self.q(at + 24)
            if n == 0 or n > 10000 or not all(self.is_type(self.q(va + 8 * i)) for i in range(n)):
                return 0, 0
            return va, n

        blob, u32 = cstr(b"BlobString"), cstr(b"uint32")
        d_blob = [a for a in qwords(blob) if self.is_type(a)]
        d_u32 = {a for a in qwords(u32) if self.is_type(a)}
        best = None
        for db in d_blob:
            for at in qwords(db):
                if self.q(at + 8) not in d_u32:
                    continue
                for h in qwords(at):
                    n = self.q(h + 8)
                    if not 1000 <= n <= 200000:
                        continue
                    c = (at, n, lst(h + 0x10, "ecs.component"), lst(h + 0x30, "ecs.event"))
                    if best is None or (c[2][1] and not best[2][1]):
                        best = c
        if best is None:
            raise SystemExit("the type table was not found")
        table, count, (clist, ccount), (elist, ecount) = best
        self.types = [self.q(table + 8 * i) for i in range(count)]
        if not all(self.is_type(t) for t in self.types):
            raise SystemExit("a type table entry is not a type descriptor")
        entries = set(self.types)
        self.components = {self.q(clist + 8 * i) for i in range(ccount)}
        self.events = {self.q(elist + 8 * i) for i in range(ecount)}
        self.components = self.components if self.components <= entries else set()
        self.events = self.events if self.events <= entries else set()

    def by_name(self, name):
        """type_by_name for a qualified name (the only kind shroudlink asks for)."""
        return self.by_qname.get(name)

    def info(self, t):
        """type_info: (size, kind, count, inner or None), None when refused."""
        if t not in self.index:
            return None
        size, count, kind = self.d(t + SIZE), self.d(t + COUNT), self.b(t + KIND)
        if size > 16 * 1024 * 1024 or count > 65536 or not scalar_layout(kind, size):
            return None
        inner = self.q(t + INNER)
        return size, kind, count, inner if inner in self.index else None

    def field(self, t, i):
        """type_field (scan.h field_entry): (name, type, offset), None when refused."""
        if t not in self.index or self.b(t + KIND) != STRUCT or i >= self.d(t + COUNT):
            return None
        e = self.q(t + FIELDS) + i * FSTRIDE
        if not self.has(e, FSTRIDE):
            return None
        ft, off, name = self.q(e + FTYPE), self.q(e + FOFF), self.s(e)
        if not self.is_type(ft) or not name or off > self.d(t + SIZE) or self.d(ft + SIZE) > self.d(t + SIZE) - off:
            return None
        return (name, ft, off) if ft in self.index else None


class Walker:
    """kiln_svc.rs `Types::walk` and kiln_fields.rs over a KilnTypes."""

    def __init__(self, kt):
        self.kt = kt

    def node(self, t, offset):
        i = self.kt.info(t)
        return None if i is None else {"ty": t, "offset": offset, "size": i[0], "kind": i[1], "count": i[2], "inner": i[3]}

    def resolved(self, n):
        for _ in range(MAX_CHAIN):
            if n is None or n["kind"] != TYPEDEF:
                return n
            if n["inner"] is None:
                return None
            target = self.node(n["inner"], n["offset"])
            if target is None or target["size"] != n["size"]:
                return None
            n = target
        return None

    def member(self, owner, name):
        chain, at = [owner["ty"]], owner
        for _ in range(MAX_CHAIN):
            base = self.node(at["inner"], 0) if at["inner"] is not None else None
            if base is None or base["kind"] != STRUCT:
                break
            chain.append(base["ty"])
            at = base
        for t in reversed(chain):
            i = self.kt.info(t)
            if i is None:
                return None
            for k in range(i[2]):
                f = self.kt.field(t, k)
                if f is None:
                    return None  # Types::field's `?`: an unreadable field ends the lookup
                if f[0] == name:
                    node = self.resolved(self.node(f[1], owner["offset"] + f[2]))
                    return node if node and f[2] + node["size"] <= min(owner["size"], i[0]) else None
        return None

    def walk(self, root, path):
        if not path or len(path) > MAX_PATH:
            return None
        top = self.resolved(self.node(root, 0))
        if top is None:
            return None
        n = top
        for segment in path.split("."):
            name, bracket, indices = segment.partition("[")
            rest = bracket + indices
            if not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", name) or n["kind"] != STRUCT:
                return None
            n = self.member(n, name)
            if n is None:
                return None
            while rest:
                match = re.match(r"\[(0|[1-9][0-9]*)\]", rest)
                if not match:
                    return None
                index = int(match.group(1))
                rest = rest[match.end():]
                if n["kind"] != STATIC_ARRAY or n["count"] == 0 or n["count"] > MAX_ARRAY or index >= n["count"]:
                    return None
                element = self.node(n["inner"], 0) if n["inner"] is not None else None
                if element is None or (index + 1) * element["size"] > n["size"]:
                    return None
                n = self.resolved(dict(element, offset=n["offset"] + index * element["size"]))
                if n is None:
                    return None
            if n["offset"] + n["size"] > top["size"]:
                return None
        return n

    @staticmethod
    def leaf(n):
        if n is None:
            return None
        if n["kind"] in KINDS:
            return n["offset"], n["size"], KINDS[n["kind"]]
        if n["kind"] == STATIC_ARRAY and (n["count"] == 0 or n["count"] > MAX_ARRAY or n["inner"] is None):
            return n["offset"], n["size"], "bytes"
        return None

    def layout(self, component, stored):
        if not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", component):
            return None
        for name in ("keen::ecs::" + component, "keen::ecs::Dynamic" + component):
            t = self.kt.by_name(name)
            i = self.kt.info(t) if t else None
            if i and i[0] == stored:
                return t
        return None

    def field(self, component, stored, path):
        root = self.layout(component, stored)
        return None if root is None else self.leaf(self.walk(root, path))

    def component_hash(self, component):
        if not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", component) or component == "Component":
            return None
        t = self.kt.by_name("keen::ecs::" + component)
        return self.kt.d(t + HASH) if t in self.kt.components and self.kt.info(t) else None

    def event_size(self, h):
        """game_events.rs `queue`: Types::event_size, the size raise_event accepts for this hash."""
        t = self.kt.by_hash.get(h) or None
        i = self.kt.info(t) if t in self.kt.events else None
        return i[0] if i else None


def read_tsv(path):
    layouts, cur = {}, None
    for line in path.read_text(encoding="utf-8").splitlines():
        if not line or line.startswith("#"):
            continue
        cols = line.split("\t")
        if cols[0].startswith("="):
            cur = cols[0][1:]
            layouts[cur] = (int(cols[1]), [])
        else:
            layouts[cur][1].append((cols[0], int(cols[1]), int(cols[2]), cols[3]))
    return layouts


def sdk_table(path):
    return [(int(h, 16), n, int(s)) for h, n, s in re.findall(r'\((0x[0-9a-f]+), "([^"]+)", (\d+)\)', path.read_text(encoding="utf-8"))]


def check(exe, reference, layouts):
    kt = KilnTypes(exe)
    w = Walker(kt)
    problems = []
    print(f"{exe}: {len(kt.types)} types, {len(kt.components)} components, {len(kt.events)} events")

    same = missing = lost = 0
    diffs = []
    for name, (size, fields) in layouts.items():
        # the tsv names each layout by its own type: keen::ecs::<name> of that size (layout() would pick the twin)
        t = kt.by_name("keen::ecs::" + name)
        i = kt.info(t) if t else None
        if not i or i[0] != size:
            missing += 1
            lost += len(fields)
            diffs.append(f"layout {name} ({size} bytes) missing")
            continue
        for path, off, sz, kind in fields:
            got = w.leaf(w.walk(t, path))
            if got == (off, sz, kind):
                same += 1
            else:
                diffs.append(f"{name} {path}: table {(off, sz, kind)}, kiln.types {got}")
    total = sum(len(f) for _, f in layouts.values())
    print(f"  component_fields.tsv: {same} of {total} rows the same, {len(diffs) - missing} differ, {missing} of {len(layouts)} layouts missing ({lost} rows)")
    if same != total or missing:
        problems += diffs

    comps = sdk_table(SDK_COMPONENTS)
    bad = [f"{n}: sdk {h:#010x}, kiln.types {w.component_hash(n)}" for h, n, _ in comps if w.component_hash(n) != h]
    extra = sorted(kt.s(t + NAME) for t in kt.components if kt.s(t + NAME) not in {n for _, n, _ in comps})
    print(f"  SDK COMPONENT_TYPES: {len(comps) - len(bad)} of {len(comps)} hashes the same; the game's list also has {extra[:5]}")
    if w.component_hash("Component") is not None:
        problems.append("keen::ecs::Component has a hash")
    problems += bad

    events = sdk_table(SDK_EVENTS)
    bad = [f"{n} {h:#010x}: sdk {s} bytes, kiln.types {w.event_size(h)}" for h, n, s in events if s < MAX_PAYLOAD and w.event_size(h) != s]
    print(f"  SDK EVENT_TYPES: {len(events) - len(bad)} of {len(events)} raise the same (type and size)")
    problems += bad
    for name, (h, size) in EVENTS.items():
        got = w.event_size(h)
        print(f"  {name} {h:#010x}: {got} bytes")
        if got != size:
            problems.append(f"{name}: {got} bytes, expected {size}")

    for malformed in ("currentState[", "currentAction[.playbackContext.state",
                      "currentAction.playbackContext.followUps[0][.wasTriggered",
                      "currentAction.playbackContext.followUps[01].wasTriggered"):
        if w.field("Actor", 3832, malformed) is not None:
            problems.append(f"Actor.{malformed}: accepted an invalid path")

    paths = []
    for key, want in ASCENSION.items():
        got = w.field(*key)
        if got != want:
            paths.append(f"{key}: {got}, expected {want}")
    for key in NOT_LEAVES:
        if w.field(*key) is not None:
            paths.append(f"{key}: answered, but it is no leaf")
    for bad_name in ("keen::ecs::Actor", "Component", ""):
        if w.field(bad_name, 3832, "currentState") is not None:
            paths.append(f"{bad_name!r} answered")
    print(f"  Ascension's {len(ASCENSION)} fields and {len(NOT_LEAVES) + 3} refusals: " + ("as on 27235125" if not paths else f"{len(paths)} differ"))
    problems += paths

    if problems:
        print(("FAIL" if reference else "REPORT") + f" {exe}: {len(problems)} difference(s)")
        for p in problems[:20]:
            print("    " + p)
    return not (reference and problems)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--reference", action="append", default=[], help="exe the tables were generated for: must match")
    ap.add_argument("--exe", action="append", default=[], help="another build: differences are reported only")
    ap.add_argument("--tsv", default=str(TSV))
    a = ap.parse_args()
    if not a.reference and not a.exe:
        ap.error("give --reference and/or --exe")
    layouts = read_tsv(Path(a.tsv))
    ok = all([check(e, True, layouts) for e in a.reference] + [check(e, False, layouts) for e in a.exe])
    print("shroudlink fields/types: " + ("OK" if ok else "FAILED"))
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
