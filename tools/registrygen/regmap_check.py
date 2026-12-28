#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""regmap_check: Kiln's regmap (regmap/) checked offline against the game's types.

    regmap_check.py [--root <repo>]                          against the committed type dumps (sigdb/types/<side>/*.json)
    regmap_check.py [--root <repo>] --exe <a copy of the exe>   against that executable's own reflection (tools/kfc refl;
                                                             the file is read as data, never run)
    regmap_check.py ... --exe <copy> --record --side <server|client> --game-build <b> --steam-build <b>
                                                             write regmap/<side>/<exe sha256>.json from the proof

What it checks: every row's paths resolve from its entry's root type (an array's element, a list's element) to a member
of the kind its conversion needs; an int field's schema range fits its storage type; enum and flags names exist in the
game's enum; a static array holds the schema's maxItems; the routing rule (regmap/README.md); rows name schema fields.
A schema field with no row is listed as unmapped (not an error: it is refused per entry until a row exists). A root type
the type source does not have (the committed dumps hold the ECS closure only, not the resource types) is listed as
absent; --exe checks everything. Without --exe it also checks that every committed verified record (regmap/<side>/*.json)
was proven on this regmap/common (its regmapDigest). Exit 0: no error.
"""
import argparse
import hashlib
import json
import multiprocessing
import os
import re
import sys
from dataclasses import dataclass, field
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import registrygen as rg  # noqa: E402
import regmap_ids  # noqa: E402

# reflection kinds (tools/kfc/kfc/refl.py, the same numbers in sigdb/types)
K_BOOL, K_U8, K_S8, K_U16, K_S16, K_U32, K_S32, K_U64, K_S64, K_F32, K_F64 = range(1, 12)
K_ENUM, K_BM8, K_BM16, K_BM32, K_BM64, K_TYPEDEF, K_STRUCT, K_STATIC_ARRAY = range(12, 20)
K_BLOB_ARRAY, K_BLOB_VARIANT, K_OBJECT_REF, K_GUID = 24, 27, 28, 29
INT_RANGE = {K_U8: (0, 255), K_S8: (-128, 127), K_U16: (0, 65535), K_S16: (-32768, 32767), K_U32: (0, 4294967295),
             K_S32: (-2147483648, 2147483647), K_U64: (0, 2 ** 64 - 1), K_S64: (-2 ** 63, 2 ** 63 - 1)}
FLOATS = (K_F32, K_F64)
BITMASKS = (K_BM8, K_BM16, K_BM32, K_BM64)
ARRAYS = (K_STATIC_ARRAY, K_BLOB_ARRAY)
READ_RANK = {"now": 0, "worldLoad": 1, "restart": 2}
# 0.2.0-dev.32.3 (cstock-live step 2): the Kiln overlays a boot row may name ("live"): a value set after the start reaches the game
# through a Kiln service (kiln-items' crafting-stock overlay); regmap.h kLiveOverlays
LIVE_OVERLAYS = ("baseStock",)
# The rows that have their overlay without naming it (regmap.h kLiveOverlayRows): regmap/common is bound to its lab proof
# (regmapDigest), so storage.craftingStock's row gains its "live" key with the next proof of regmap/common.
LIVE_OVERLAY_ROWS = {("storage", "craftingStock"): "baseStock"}


def row_live(registry, field, row):
    """The Kiln overlay a row's later values go through: its "live" key, else the table's for a boot hasComponent row."""
    registered = LIVE_OVERLAY_ROWS.get((registry, field))
    if row.get("conv") != "hasComponent" or row.get("backend") != "boot":
        return None
    if "live" in row:
        return registered if row["live"] == registered else None
    return registered
CONVS = ("int", "float", "bool", "time", "enum", "flags", "ref", "refList", "formula", "impactConfig", "list", "stackCount",
         "inventoryWalk", "unlock", "optionalEnum", "component", "eventTime", "position", "flag", "configMap", "hasComponent", "nodeLinks",
         "toolWear", "knowledgeKind", "knowledgeRewards", "tooltipRow", "actionSpeed", "visibilityRange", "fishingCatchCount")
# Kiln-valued rows (dev.32 round 3, G11b): no game member holds the value, a Kiln service does (items.toolWear: kiln.items' per-use
# debit, kiln.internal.toolwear); the conv names the one registry and the schema type it serves; the row has no paths, backend live
KILN_VALUED = {"toolWear": ("items", "int"), "actionSpeed": ("items", "float"), "visibilityRange": ("creatures", "float"),
               "fishingCatchCount": ("fishing", "float")}  # attr-gear: items.attackSpeed; 1.0: creatures.visibilityRange (kiln.world.relevance), fishing.catchCountFactor (kiln.fishing)
# attr-gear: an item field's tooltip row ("row": the row's loca id, "format": its number format, "signed", "rowBase"; regmap.cpp
# load_common checks the same): on an item config field, a plain member's row (arrowSpeed) or a tooltipRow field (the row alone)
ROW_FORMATS = ("Normal", "Percentage", "Duration", "DurationMilliseconds", "Float")
ROW_CONVS = ("impactConfig", "float", "tooltipRow")
TEMPLATE = "keen::ecs::TemplateResource"  # a template's paths start at one of its components, by type name (Level.dataStorage[0])
# One member of a path: a name, then optionally selectors: [<index>] (an array's element) or [<Type>#<k>] (the k-th element of
# that type in a list of variants; Type qualified, or its last name part when one variant of the list's base has it). The
# same grammar as kiln.gamedata's paths (docs/kiln/services/gamedata.md "Paths"), which kiln.content reads them with.
PART = re.compile(r"^([A-Za-z_][A-Za-z0-9_]*)((?:\[[^\[\]]+\])*)$")
SELECTOR = re.compile(r"\[([^\[\]]+)\]")
FIRST_EVENT_TIME = re.compile(r"\[[^\[\]#]+#0\]\.time$")
# an impactConfig "program" row's programs: a program's GUID (kiln.content's guid_text, lower case) -> a config id
GUID_TEXT = re.compile(r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")
CONFIG_ID = re.compile(r"^0x[0-9a-f]{8}$")
# TM2 (R3c's skills.amountPerLevel on J1c's check): "0x<id>.<member>" names one member of the config (a scaled config's growth,
# scaleFactor); its kind is that member's own storage
CONFIG_MEMBER = re.compile(r"^(0x[0-9a-f]{8})\.([A-Za-z_][A-Za-z0-9_]*)$")


def config_member(config):
    """(the config id, the member a row names after it, or None) of an impactConfig row's "config"; None for another form."""
    if isinstance(config, str):
        m = CONFIG_MEMBER.match(config)
        if m:
            return m.group(1), m.group(2)
        if CONFIG_ID.match(config):
            return config, None
    return None
# an impactConfig row's "config": Kiln's names of item costs (regmap.cpp, model.cpp config_path), "shown" (the entry's one whole or
# fractional config), "program" (by the entry's Impact program, "programs"), or the config's id
CONFIG_NAMES = ("ManaCost", "StaminaCost", "shown", "program")
# dev.32 J1c: the impact-config kinds the proof producer and kilnctl name (runner/kilnctl roundtrip.rs CONFIG_KIND_TABLE): the game's
# config type of each and the storage of its value. A scaled config keeps its value at another place than a plain one, so it is a
# kind of its own; an enum config's types are one per enum (none here). A kind whose value is stored otherwise on a build is another
# kind there (a whole-number kind's binder refuses fractions, P3): every row over impact configs is then wrong on that build.
CONFIG_KINDS = (
    ("sint32", "keen::impact::Sint32ImpactConfig", "whole"),
    ("float", "keen::impact::FloatImpactConfig", "float"),
    ("time", "keen::impact::TimeImpactConfig", "time"),
    ("uint32", "keen::impact::Uint32ImpactConfig", "whole"),
    ("scaledSint32", "keen::impact::ScaledSint32ImpactConfig", "whole"),
    ("scaledFloat", "keen::impact::ScaledFloatImpactConfig", "float"),
    ("scaledTime", "keen::impact::ScaledTimeImpactConfig", "time"),
    ("scaledUint32", "keen::impact::ScaledUint32ImpactConfig", "whole"),
    # debuff-perkhits (32.37): a buff reference (items.debuff): its value a 16-byte BuffTypeReference the game hashes to the buff's id
    ("buff", "keen::impact::BuffImpactConfig", "ref"),
)


# The Impact VM's type hash of a Time variable (GLOAD/GSTORE take its nanoseconds as milliseconds; docs/re/abilities.md section 3)
IMPACT_TIME_TYPE = 0xdfe4e404


def NO_PROGRAM_DATA(_guid):
    """TypeDb.programs of an exe whose game data (the .kfc beside it) cannot be read: no program can be vouched for."""
    raise LookupError("no .kfc beside the exe")


def game_archive(folder):
    """(archive, backup): the game's own archive in a game folder, read only. A mod loader's patched one holds its mods' resources
    where the game's were, so the `.bak` pair it kept is taken when there is one (Kfc.unpatched, backup True), else the folder's own
    pair. The client mirror's candidate reads the game's programs from it, and the offline client proof (client-only step 3,
    client_offline_resources.py) copies the client resources from it."""
    from kfc.archive import Kfc  # noqa: E402 (tools/kfc on sys.path)
    backup = Kfc.unpatched(folder)
    return (backup or Kfc(folder)), backup is not None


def file_sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def archive_identity(archive, backup):
    """An archive's identity as the client offline proof records it (kilnctl client_offline.rs Archive): its index and resources files'
    SHA-256, and whether it is a loader's `.bak` pair."""
    return {"indexSha256": file_sha256(archive.path), "resourcesSha256": file_sha256(archive._resources), "backup": bool(backup)}


def program_reader(exe, dump):
    """The Impact programs of the game data beside `exe` (its .kfc), decoded with the exe's own reflection: guid -> [(configId,
    variable type hash)], or None for a program the data lacks. NO_PROGRAM_DATA when there is no readable .kfc."""
    try:
        from kfc import blob, refl  # noqa: E402 (tools/kfc on sys.path: TypeDb.from_exe)
        from kfc.archive import ResourceKey  # noqa: E402
        # the game's own archive: a mod loader's patched one holds its mods' resources where the game's were (Kfc.unpatched)
        archive, _ = game_archive(exe.parent)
        types = refl.TypeDb(dump)
        prog_t = types.get("keen::ImpactProgram")
        if prog_t is None:
            return NO_PROGRAM_DATA
        dec = blob.Decoder(types)
    except (OSError, ValueError, ImportError):
        return NO_PROGRAM_DATA
    cache = {}

    def read(guid):
        if guid not in cache:
            key = ResourceKey(guid, prog_t["hash"], 0)
            if not archive.has(key):
                cache[guid] = None
            else:
                p = dec.decode(prog_t, archive.read(key))
                cache[guid] = [(v["configId"]["value"], v["type"]["value"]) for v in p.get("dataLayout") or []]
        return cache[guid]
    return read


def split_path(dotted):
    """A path's members: dots outside brackets split it."""
    parts, depth, cur = [], 0, ""
    for ch in dotted:
        depth += ch == "["
        depth -= ch == "]"
        if ch == "." and depth == 0:
            parts.append(cur)
            cur = ""
        else:
            cur += ch
    parts.append(cur)
    return parts
# A hooks registry's values (regmap entries kind "hooks"; native registry/limits.h kValues): name -> (the Kiln value's type, the
# sigdb symbols and constants of Kiln's hook of it, which must resolve on the exe for the row to be ok there)
HOOK_FRAGMENTS = ("limits.json", "body-store.json")  # the sigdb fragments those names are in
HOOK_VALUES = {"altarCap": ("int", ("limits/AltarLimit",), ("limits/altars.cap", "limits/altars.table", "limits/altars.registry")),
               "uiTextureBytes": ("int", ("limits/UiTextureBudget",), ()),
               "sceneViews": ("int", ("core/TaskSystemCreate", "render/FogTilesCreate", "render/ViewCreate", "render/ViewDestroy", "render/SceneBind",
                                      "preview/RendererInit"),
                              ("views/tasks_asked.queues", "views/fog_asked.tiles", "views/root.scenes", "views/root.drawn_most", "views/view.scene",
                               "preview/renderer_config.max_scenes", "preview/renderer_config.max_views")),
               # kiln.build's (kiln.bodies ask), in its own fragment: only on the exes its feature was measured on
               "animatedBodyMemory": ("int", ("build/AnimatedBodiesCreate",), ("build/bodies.server_heap",)),
               "animatedBodies": ("int", ("build/AnimatedBodiesCreate",), ("build/bodies.count",)),
               "giftRange": ("float", ("limits/GiftRange",), ())}


class TypeDb:
    """Types by qualified name: {name, kind, size, inner, fields[{name, type}], values[{name}], layout, count}."""

    def __init__(self, types, exe_sha256="", side=""):
        self.by_name = {t["name"]: t for t in types}
        self.exe_sha256 = exe_sha256
        self.side = side

    @classmethod
    def from_refl(cls, dump):
        return cls(dump["types"], dump.get("exe_sha256", ""), dump.get("side", ""))

    @classmethod
    def from_dump(cls, dump):
        """A committed sigdb/types dump (schema 2)."""
        types = []
        for t in dump["types"]:
            x = {"name": t["qualifiedName"], "kind": t["kind"], "size": t["size"], "inner": t.get("inner"),
                 "fields": t.get("fields", []), "values": t.get("values", []), "layout": None}
            types.append(x)
        db = cls(types, dump.get("exe_sha256", ""), dump.get("side", ""))
        for t in db.by_name.values():  # a static array's count from its size
            if t["kind"] == K_STATIC_ARRAY and t.get("inner") in db.by_name and db.by_name[t["inner"]]["size"]:
                t["count"] = t["size"] // db.by_name[t["inner"]]["size"]
        return db

    @classmethod
    def from_exe(cls, exe):
        sys.path.insert(0, str(HERE.parent / "kfc"))
        from kfc import refl  # noqa: E402
        dump = refl.extract(str(exe))
        db = cls.from_refl(dump)
        db.exe_path = str(exe)
        db.side = "server" if "server" in Path(exe).name.lower() else "client"
        db.programs = program_reader(Path(exe), dump)
        return db

    exe_path = ""
    side = ""
    # TM2 (review of R2c): with an exe, its game data's Impact programs: a program's GUID (guid_text) -> [(configId, the variable's
    # Impact type hash)] of its data layout, or None when the build's data has no such program; NO_PROGRAM_DATA when the data
    # beside the exe cannot be read; None (no exe) checks nothing
    programs = None

    def hook_names(self, root):
        """Names this exe resolves for hooks, with the same overlays and measured constants as the runtime."""
        if not self.exe_path:
            return None
        if getattr(self, "_hooks", None) is not None:
            return self._hooks
        side = self.side or ("server" if "server" in Path(self.exe_path).name.lower() else "client")
        # the resolver from this tool's own tree; the fragment from the checked root, else from this tool's tree (kilnctl and the
        # lab run the check in a scratch root that holds only regmap/ and schema/)
        sys.path.insert(0, str(HERE.parent / "sigport"))
        from peimg import Image  # noqa: E402
        from sigdb_check import Resolver  # noqa: E402
        from sides import compose  # noqa: E402
        directory = Path(root) / "sigdb/symbols"
        if not directory.is_dir():
            directory = HERE.parents[1] / "sigdb/symbols"
        fragments = {n: d for n, d, _ in compose(side, directory) if n in (*HOOK_FRAGMENTS, "build.json")}
        image = Image(self.exe_path)
        ok = set()
        for part in HOOK_FRAGMENTS:
            if part not in fragments:
                continue
            doc = fragments[part]
            if part == "body-store.json":  # the shared heap symbols live in build.json
                common = fragments.get("build.json", {})
                doc = {s: {**common.get(s, {}), **doc.get(s, {})} for s in ("symbols", "constants", "features")}
            syms, consts, features = Resolver(image, doc).run()
            found = {n for n, r in list(syms.items()) + list(consts.items()) if r.get("ok")}
            qualified = set()
            for name, feature in doc.get("features", {}).items():
                if "qualification" not in feature:
                    continue
                measured = [b for b in feature["qualification"].get("builds", []) if b.get("exe_sha256") == self.exe_sha256]
                if features.get(name) and len(measured) == 1 and all(
                        k in found and consts.get(k, {}).get("value") == v for k, v in measured[0].get("constants", {}).items()):
                    qualified.add(name)
                else:
                    found -= set(feature.get("symbols", [])) | set(feature.get("constants", []))
            if part == "body-store.json" and ("build.body_store_dynamic" not in qualified or
                                             (side == "client" and "build.body_store_display" not in qualified)):
                continue
            ok |= found
        self._hooks = ok
        return ok

    def get(self, name):
        return self.by_name.get(name)

    def resolve(self, t):
        for _ in range(16):
            if t is None or t["kind"] != K_TYPEDEF:
                return t
            t = self.by_name.get(t.get("inner"))
        return t

    def fields(self, t):
        out, cur, chain = [], self.resolve(t), []
        while cur is not None and cur["kind"] == K_STRUCT:
            chain.append(cur)
            cur = self.resolve(self.by_name.get(cur.get("inner"))) if cur.get("inner") else None
        for c in reversed(chain):
            out += c.get("fields", [])
        return out

    def member_type(self, type_name, member):
        for f in self.fields(self.get(type_name)):
            if f["name"] == member:
                return self.get(f["type"])
        return None

    def component(self, name):
        """A template's component type by its name without namespaces (Level -> keen::ecs::Level), or None."""
        t = self.get("keen::ecs::" + name) if name and ":" not in name else None
        return t if t is not None and self.resolve(t) is not None and self.resolve(t)["kind"] == K_STRUCT else None

    def derives(self, t, base):
        """t is base, or a struct whose chain of bases reaches it."""
        for _ in range(32):
            if t is None:
                return False
            if t["name"] == base:
                return True
            t = self.get(t.get("inner")) if t.get("kind") == K_STRUCT and t.get("inner") else None
        return False

    def variant(self, base, want):
        """(type, error): the type a [Type#k] selector names among the variants of base."""
        if "::" in want:
            t = self.get(want)
            if t is None:
                return None, f"{want} is not in the type source"
            return (t, None) if self.derives(t, base) else (None, f"{want} is not a variant of {base}")
        found = [t for n, t in self.by_name.items() if n.rsplit("::", 1)[-1] == want and self.derives(t, base)]
        if len(found) == 1:
            return found[0], None
        return None, f"{want}: {'no' if not found else str(len(found))} variants of {base} have that name"

    def path(self, root, dotted):
        """The type at a dotted member path from a root type; (type, error). A member may carry selectors: [<index>] for an
        array's element (a static array's within its count), [<Type>#<k>] for a variant of a list of variants; from a template
        root, the first part names a component by its type."""
        t = self.get(root)
        parts = split_path(dotted)
        if root == TEMPLATE and parts and parts[0] and not any(f["name"] == parts[0] for f in self.fields(t)):
            t = self.component(parts[0])
            if t is None:
                return None, f"{dotted}: {parts[0]} is not a component type of the type source"
            parts = parts[1:]
        for pi, part in enumerate(parts):
            m = PART.match(part)
            if not m:
                return None, f"{dotted}: {part!r} is not a member name with [<index>] or [<Type>#<k>] selectors"
            name, sels = m.group(1), SELECTOR.findall(m.group(2))
            r = self.resolve(t)
            if r is None or r["kind"] != K_STRUCT:
                return None, f"{dotted}: {t['name'] if t else '?'} has no members"
            nxt = None
            for f in self.fields(r):
                if f["name"] == name:
                    nxt = self.get(f["type"])
                    if nxt is None:
                        return None, f"{dotted}: the type of {name} ({f['type']}) is not in the type source"
                    break
            if nxt is None:
                return None, f"{dotted}: {r['name']} has no member {name}"
            t = nxt
            for si, sel in enumerate(sels):
                arr = self.resolve(t)
                if arr is None or arr["kind"] not in ARRAYS:
                    return None, f"{dotted}: {name} is not a list ([{sel}])"
                el = self.get(arr.get("inner"))
                if el is None:
                    return None, f"{dotted}: the elements of {name} ({arr.get('inner')}) are not in the type source"
                elr = self.resolve(el)
                if sel.isdigit():
                    if elr is not None and elr["kind"] == K_BLOB_VARIANT:
                        return None, f"{dotted}: {name} holds variants: name one with [<Type>#<k>], not [{sel}]"
                    if arr["kind"] == K_STATIC_ARRAY and arr.get("count") and int(sel) >= arr["count"]:
                        return None, f"{dotted}: {name} holds {arr['count']} elements, not [{sel}]"
                    t = el
                    continue
                want, hash_, k = sel.partition("#")
                if not want or (hash_ and not k.isdigit() and k != "*"):
                    return None, f"{dotted}: [{sel}] is neither an index nor <Type>#<k>"
                if elr is None or elr["kind"] != K_BLOB_VARIANT:
                    return None, f"{dotted}: [{sel}] picks a variant, and {name} holds no variants"
                t, err = self.variant(elr.get("inner"), want)
                if err:
                    return None, f"{dotted}: {err}"
                if k == "*":
                    # dev.32.2 (abilities' event lists): [<Type>#*] is every element of that variant type in the list's order, a
                    # list of its own whose element is the variant type; it ends a list row's path (its element rows start there)
                    if pi != len(parts) - 1 or si != len(sels) - 1:
                        return None, f"{dotted}: [{sel}] (every element of a kind) ends a list row's path"
                    return {"name": f"{name}[{sel}]", "kind": K_BLOB_ARRAY, "size": 8, "inner": t["name"]}, None
        return t, None

    def element(self, t):
        r = self.resolve(t)
        if r is None or r["kind"] not in ARRAYS:
            return None
        return self.get(r.get("inner"))


@dataclass
class Result:
    errors: list = field(default_factory=list)
    unmapped: list = field(default_factory=list)
    absent: list = field(default_factory=list)
    resolved: int = 0
    rows: dict = field(default_factory=dict)       # qualified field -> "ok" | "unmapped"
    layouts: dict = field(default_factory=dict)    # root type -> layout hash


def common_digest(root):
    """kilnctl regproof's regmapDigest of regmap/common (regmap/README.md): sha256 over "<file name>\n<sha256 of its
    bytes>\n" for each regular *.json file, in name order; kiln.content computes the same at load."""
    files = sorted((p for p in (Path(root) / "regmap" / "common").glob("*.json") if p.is_file()), key=lambda p: p.name.encode())
    return hashlib.sha256("".join(f"{p.name}\n{hashlib.sha256(p.read_bytes()).hexdigest()}\n" for p in files).encode()).hexdigest()


# client-only step 3: a client record's row proven by the client's own offline boot proof (kilnctl regproof, client_offline.rs), the
# record's "provenance": {"<registry>.<field>": "client-offline"}; the record's provenBy is unchanged (server lab, client mirror or lab)
CLIENT_OFFLINE = "client-offline"


def client_local_rows(root):
    """The client-local rows (schema side client, joinedClient localOnly, as registrygen walks them): each player's own game
    authors them, they are never compared at the join and no server proof covers them."""
    model = rg.load(root)
    return {r.qualified for reg in model.registries.values() if not (reg.instance or reg.assets or reg.function) for r in reg.rows
            if r.spec.get("side", "both") == "client" and r.spec.get("joinedClient") == "localOnly"}


def provenance_problems(name, side, rec, local):
    """A record's per-row provenance: client-offline only, only on a client record, only for a client-local row it has ok."""
    prov = rec.get("provenance")
    if prov is None:
        return []
    if not isinstance(prov, dict):
        return [f"{name}: provenance is an object of \"<registry>.<field>\": \"{CLIENT_OFFLINE}\""]
    out = []
    for q, word in sorted(prov.items()):
        if side != "client":
            out.append(f"{name}: {q}: provenance {word!r} on a server record: a server row is proven by the lab alone")
        elif word != CLIENT_OFFLINE:
            out.append(f"{name}: {q}: provenance {word!r} is not known ({CLIENT_OFFLINE}: the client's offline boot proof)")
        elif q not in local():
            out.append(f"{name}: {q}: provenance {CLIENT_OFFLINE} proves client-local fields only (schema side client, joinedClient "
                       "localOnly): a shared row is proven by the server lab and mirrored")
        elif (rec.get("rows") or {}).get(q) != "ok":
            out.append(f"{name}: {q}: provenance {CLIENT_OFFLINE} names a row the record does not have ok")
    return out


ADVISORY_KEYS = {"measuredExeSha256", "warnAt"}


def template_advisory(rec, side, exe_sha256):
    """A client record's measured world-load warning threshold (regmap/README.md, kiln#272) when it was measured on this
    exe, else None. A re-proof of the same exe keeps it; another exe is unmeasured."""
    if not isinstance(rec, dict):
        return None
    a = rec.get("templateAdvisory")
    if (side == "client" and rec.get("side") == side and str(rec.get("exeSha256", "")).lower() == exe_sha256.lower() and
            isinstance(a, dict) and set(a) == ADVISORY_KEYS and a["measuredExeSha256"] == rec["exeSha256"] and
            type(a["warnAt"]) is int and 0 < a["warnAt"] < 2 ** 64):
        return dict(a)
    return None


def advisory_problems(name, side, rec):
    """The optional templateAdvisory (kiln#272): a client record's own measurement, else kiln.content ignores it."""
    if "templateAdvisory" not in rec:
        return []
    if template_advisory(rec, side, str(rec.get("exeSha256", ""))) is None:
        return [f"{name}: templateAdvisory is a client record's {{\"measuredExeSha256\": <this record's exeSha256>, "
                "\"warnAt\": <positive count>}} (kiln.content ignores any other form)"]
    return []


def record_problems(root):
    """The committed build records that kiln.content would not enable (review3 S3): a verified record whose regmapDigest is
    missing or is not this tree's regmap/common's. Such a record turns every registry edit off on its build, so an edit of
    regmap/common needs a new proof (kilnctl regproof) and a new client mirror before it ships. A row's provenance
    (client-only step 3) is client-offline, for a client-local row of a client record only. A templateAdvisory is the
    record's own exe's measurement."""
    out = []
    digest = common_digest(root)
    cache = {}

    def local():
        if "rows" not in cache:
            cache["rows"] = client_local_rows(root)
        return cache["rows"]
    for side in ("server", "client"):
        for p in sorted((Path(root) / "regmap" / side).glob("*.json")):
            name = f"regmap/{side}/{p.name}"
            try:
                rec = json.loads(p.read_text(encoding="utf-8"))
            except (OSError, ValueError) as e:
                out.append(f"{name}: not readable JSON ({e})")
                continue
            if "markedLocally" in rec:
                out.append(f"{name}: an instance's copy (markedLocally) was committed; commit kilnctl regproof's --out copy "
                           "(verified-regmap-*.json), or kiln.content tells every player to re-prove their own server")
            out += provenance_problems(name, side, rec, local)
            out += advisory_problems(name, side, rec)
            if rec.get("verified") is not True:
                continue
            want = {"server": ("lab", "carry"), "client": ("mirror", "lab", "carry")}[side]
            if rec.get("provenBy") == "carry":
                # Since dev.32.15: a static layout proof enables reads only, never class-4 writes or an unknown backend.
                maps = load_regmap(root)
                for q, state in rec.get("rows", {}).items():
                    if state != "ok":
                        continue
                    registry, _, field = q.partition(".")
                    row = maps.get(registry, {}).get("rows", {}).get(field, {})
                    if row.get("backend") != "none":
                        out.append(f"{name}: static carry cannot prove {q}: it is not a known read-only row; a lab proof is required")
            if rec.get("provenBy") not in want:
                out.append(f"{name}: a verified {side} record is proven by {' or '.join(want)} (kilnctl regproof writes provenBy), "
                           f"not {rec.get('provenBy')!r}: a reflection-only candidate proves nothing")
            have = rec.get("regmapDigest")
            if not have:
                out.append(f"{name}: a verified record names no regmapDigest (kiln.content enables none of its rows)")
            elif have != digest:
                out.append(f"{name}: the record's regmapDigest {have[:12]} is not regmap/common's {digest[:12]}: regmap/common was "
                           "edited after the proof, so every registry edit would be refused on this build; re-prove it "
                           "(kilnctl regproof, then --mirror for the client) or revert the edit")
    return out


def load_regmap(root):
    out = {}
    for p in sorted((Path(root) / "regmap" / "common").glob("*.json")):
        d = json.loads(p.read_text(encoding="utf-8"))
        out[d.get("registry", p.stem)] = d
    return out


def kind_name(t):
    names = {K_BOOL: "bool", K_U8: "u8", K_S8: "s8", K_U16: "u16", K_S16: "s16", K_U32: "u32", K_S32: "s32", K_U64: "u64",
             K_S64: "s64", K_F32: "f32", K_F64: "f64", K_ENUM: "enum", K_STRUCT: "struct", K_STATIC_ARRAY: "static array",
             K_BLOB_ARRAY: "blob array", K_OBJECT_REF: "object reference", K_GUID: "guid"}
    return f"{t['name']} ({names.get(t['kind'], 'kind ' + str(t['kind']))})" if t else "?"


def row_registry(q):
    """The registry of a qualified field ("skills.links" -> "skills")."""
    return q.split(".", 1)[0]


def check_conv(db, q, conv, types, row, spec):
    """Errors of one row's member types against its conversion."""
    errs = []
    rs = [db.resolve(t) for t in types]

    def want(i, ok, what):
        if i >= len(rs) or rs[i] is None or not ok(rs[i]):
            errs.append(f"{q}: {row['paths'][i] if i < len(row['paths']) else '?'} is {kind_name(types[i] if i < len(types) else None)}, "
                        f"a {conv} row needs {what}")
            return False
        return True

    is_int = lambda r: r["kind"] in INT_RANGE  # noqa: E731

    def is_id(r):  # a 32-bit id: an integer, or a struct of one integer (keen::HashKey32)
        if r is None:
            return False
        if r["kind"] in INT_RANGE:
            return True
        fs = db.fields(r) if r["kind"] == K_STRUCT else []
        return len(fs) == 1 and (db.resolve(db.get(fs[0]["type"])) or {}).get("kind") in INT_RANGE
    is_num = lambda r: r["kind"] in INT_RANGE or r["kind"] in FLOATS  # noqa: E731
    if conv == "int":
        if want(0, is_int, "an integer") and spec.get("type") in ("int",):
            lo, hi = INT_RANGE[rs[0]["kind"]]
            if spec.get("min") is not None and spec["min"] < lo or spec.get("max") is not None and spec["max"] > hi:
                errs.append(f"{q}: the schema's range {spec.get('min')}..{spec.get('max')} does not fit {kind_name(types[0])} ({lo}..{hi})")
    elif conv == "float":
        want(0, is_num, "a number")
    elif conv == "bool":
        want(0, lambda r: r["kind"] == K_BOOL, "a bool")
    elif conv == "time":
        want(0, lambda r: r["name"] == "keen::Time", "a keen::Time")
    elif conv == "eventTime":
        # the first event of a kind in a list of events, by its time; kiln.content moves every event of that kind at the same
        # time with it (regmap/README.md)
        if want(0, lambda r: r["name"] == "keen::Time", "a keen::Time") and not FIRST_EVENT_TIME.search(row["paths"][0]):
            errs.append(f"{q}: an eventTime row names the first event of a kind: <list>[<Type>#0].time")
    elif conv == "position":
        # a world position's axis: a signed 64-bit 32.32 fixed-point number of metres (keen::WorldPosition's x, y, z)
        want(0, lambda r: r["kind"] == K_S64, "a signed 64-bit integer (32.32 fixed-point metres)")
    elif conv in ("enum", "optionalEnum"):
        at = 1 if conv == "optionalEnum" else 0
        if conv == "optionalEnum":
            want(0, lambda r: r["kind"] == K_BOOL, "the switch (a bool) first")
        if want(at, lambda r: r["kind"] == K_ENUM, "an enum"):
            have = {v["name"] for v in rs[at].get("values", [])}
            for k, v in row.get("values", {}).items():
                if conv == "optionalEnum" and k == "none":
                    continue
                if v not in have:
                    errs.append(f"{q}: {k} maps to {v}, which {rs[at]['name']} does not have")
            for k in spec.get("values", []):
                if k not in row.get("values", {}):
                    errs.append(f"{q}: the schema's value {k} has no game name in the row")
    elif conv == "flags":
        if want(0, lambda r: r["kind"] in BITMASKS, "a bitmask"):
            en = db.resolve(db.get(rs[0].get("inner")))
            have = {v["name"] for v in (en or {}).get("values", [])}
            for k, v in row.get("values", {}).items():
                if v not in have:
                    errs.append(f"{q}: {k} maps to {v}, which the bitmask's enum does not have")
            for k in spec.get("values", []):
                if k not in row.get("values", {}):
                    errs.append(f"{q}: the schema's value {k} has no game name in the row")
    elif conv == "flag":  # one named bit of a bitmask, a bool (creatures.tameable); read-only until a writer of one bit exists
        if want(0, lambda r: r["kind"] in BITMASKS, "a bitmask"):
            en = db.resolve(db.get(rs[0].get("inner")))
            have = {v["name"] for v in (en or {}).get("values", [])}
            values = row.get("values", {})
            if len(values) != 1:
                errs.append(f"{q}: a flag row maps one Kiln name to one bit of the bitmask (\"values\")")
            for k, v in values.items():
                if v not in have:
                    errs.append(f"{q}: {k} maps to {v}, which the bitmask's enum does not have")
        if row.get("backend") not in ("none", "live"):
            errs.append(f"{q}: a flag row is read only (backend none) or written live (one bit, the others as the game has them)")
    elif conv == "ref" and "numRange" in row:
        want(0, is_int, "an integer (numRange: the number names the entry)")
    elif conv == "ref" and len(row.get("paths", [])) == 1:
        want(0, lambda r: r["kind"] in (K_OBJECT_REF, K_GUID) or (spec.get("registry") == "items" and is_id(r)),
             "the reference (an object reference or a GUID), or for an item its 32-bit id")
    elif conv == "ref":
        want(0, is_id, "the 32-bit id first")
        want(1, lambda r: r["kind"] in (K_OBJECT_REF, K_GUID), "the reference (an object reference or a GUID) second")
    elif conv == "component":
        for i in range(len(rs)):
            want(i, lambda r: r["kind"] == K_STRUCT, "a component type")
        values = row.get("values", {})
        if sorted(values.values()) != sorted(row.get("paths", [])):
            errs.append(f"{q}: a component row maps one Kiln name to each of its paths (\"values\")")
        for k in spec.get("values", []):
            if k not in values:
                errs.append(f"{q}: the schema's value {k} has no component in the row")
        if row.get("backend") != "none":
            errs.append(f"{q}: a component row is read-only (backend none)")
    elif conv == "hasComponent":
        # dev.32 R3c (storage.craftingStock, water): whether the template holds one component, a bool; the boot back-end adds
        # it (zeroed) or removes it on its copy; "needs": the components a template must hold to be given it
        paths = row.get("paths", [])
        if len(paths) != 1 or not PART.match(str(paths[0])) or "[" in str(paths[0]) or db.component(str(paths[0])) is None:
            errs.append(f"{q}: a hasComponent row names one component type (its one path)")
        if spec.get("type") != "bool":
            errs.append(f"{q}: a hasComponent row is a bool (the schema says {spec.get('type')})")
        needs = row.get("needs", [])
        if not isinstance(needs, list):
            errs.append(f"{q}: needs is a list of component types")
        else:
            for c in needs:
                if db.component(str(c)) is None:
                    errs.append(f"{q}: needs {c}: not a component type of the type source")
    elif conv == "nodeLinks":
        # dev.32 R3c (skills.links): the entry's incoming and outgoing link ids; the entries linked with it share one, read-only
        if len(row.get("paths", [])) != 2:
            errs.append(f"{q}: a nodeLinks row names the entry's two lists of link ids (incoming, outgoing)")
        for i in range(min(2, len(rs))):
            if want(i, lambda r: r["kind"] in ARRAYS, "an array of link ids"):
                el = db.resolve(db.element(types[i]))
                if not is_id(el):
                    errs.append(f"{q}: {row['paths'][i]} does not hold ids")
        if spec.get("type") != "ref" or spec.get("registry") != row_registry(q):  # the list's element (check_rows hands its scalar spec)
            errs.append(f"{q}: a nodeLinks row is a list of references to its own registry's entries")
        if row.get("backend") not in ("none", "live"):  # dev.32 G6b: live (a link taken away; one added is kiln.skills' at the start)
            errs.append(f"{q}: a nodeLinks row is read-only (backend none) or live")
    elif conv == "refList":
        if want(0, lambda r: r["kind"] in ARRAYS, "an array of references first"):
            el = db.resolve(db.element(types[0]))
            if el is None or el["kind"] not in (K_OBJECT_REF, K_GUID):
                errs.append(f"{q}: {row['paths'][0]} does not hold references")
        if want(1, lambda r: r["kind"] in ARRAYS, "an array of ids second"):
            el = db.resolve(db.element(types[1]))
            if el is None or not is_id(el):
                errs.append(f"{q}: {row['paths'][1]} does not hold ids")
            a, b = rs[0], rs[1]
            if a and b and a["kind"] == K_STATIC_ARRAY and b["kind"] == K_STATIC_ARRAY and a.get("count") != b.get("count"):
                errs.append(f"{q}: the two arrays differ in length")
    elif conv in ("formula", "stackCount"):
        for i in range(len(rs)):
            want(i, is_num, "a number")
    elif conv == "impactConfig":
        want(0, lambda r: r["name"] == "keen::impact::Configurations", "the impact configurations")
        # dev.32 (buffs.tick.interval): "config": "program" takes the config id from "programs", by the entry's Impact program
        # (the reference the second path names), as the native loader does (regmap.cpp load_common)
        progs = row.get("programs")
        if row.get("config") == "program":
            want(1, lambda r: r["kind"] == K_OBJECT_REF, "the entry's program (an object reference) second")
            if not isinstance(progs, dict) or not progs:
                errs.append(f"{q}: a program config row maps each program it knows to its config id (\"programs\")")
            else:
                for g, cid in progs.items():
                    if not GUID_TEXT.match(g) or not isinstance(cid, str) or not CONFIG_ID.match(cid):
                        errs.append(f"{q}: programs maps a program's GUID (lower case) to a config id (0x and 8 hex digits): {g!r}: {cid!r}")
        elif progs is not None:
            errs.append(f"{q}: programs is for a row whose config is \"program\"")
        # TM2 (review of R2c): each listed program, in this exe's game data, still holds a Time variable bound to the mapped id;
        # a game update that rewrote a program under the same GUID would otherwise keep the row's old meaning unseen
        if row.get("config") == "program" and isinstance(progs, dict) and db.programs is not None:
            for g, cid in sorted(progs.items()):
                if not isinstance(cid, str) or not CONFIG_ID.match(cid):
                    continue
                try:
                    variables = db.programs(g)
                except LookupError as e:
                    errs.append(f"{q}: the program rows cannot be checked against this exe's game data ({e}): put the exe beside its .kfc")
                    break
                if variables is None:
                    errs.append(f"{q}: the program {g} is not in this build's data: its row needs a Kiln update")
                elif not any(c == int(cid, 16) and ty == IMPACT_TIME_TYPE for c, ty in variables):
                    errs.append(f"{q}: the program {g} holds no time value bound to {cid} on this build (its tick interval moved): "
                                "its row needs a Kiln update")
        config = row.get("config")
        named = config_member(config)
        if not isinstance(config, str) or not (config in CONFIG_NAMES or named):
            errs.append(f"{q}: an impactConfig row names its config: {', '.join(CONFIG_NAMES)}, its id (0x and 8 lower-case hex "
                        f"digits) or a member of it (0x<id>.<member>), not {config!r}")
        elif named and named[1] is not None:
            # a member of the config (TM2): its own storage is the kind; every scaled kind's type the build has holds it as a number
            member, found = named[1], False
            for kind, type_name, _ in CONFIG_KINDS:
                if not kind.startswith("scaled") or db.get(type_name) is None:
                    continue
                mt = db.member_type(type_name, member)
                m = db.resolve(mt) if mt is not None else None
                if m is None:
                    continue
                found = True
                if m["kind"] not in INT_RANGE and m["kind"] not in FLOATS:
                    errs.append(f"{q}: {type_name}.{member} is {kind_name(m)} on this build, not a number")
            if not found:
                errs.append(f"{q}: no scaled config type of this build has the member {member!r}")
        # dev.32 J1c: the build's config kinds hold their values in their kinds' storage (a kind the build lacks is fine)
        stores = {"whole": lambda r: r["kind"] in INT_RANGE, "float": lambda r: r["kind"] in FLOATS,
                  "time": lambda r: r["name"] == "keen::Time", "ref": lambda r: r["kind"] in (K_OBJECT_REF, K_GUID)}
        for kind, type_name, storage in CONFIG_KINDS:
            if db.get(type_name) is None:
                continue
            vt = db.member_type(type_name, "value")
            value = db.resolve(vt) if vt is not None else None
            if value is None or not stores[storage](value):
                errs.append(f"{q}: {type_name}'s value is {kind_name(value)} on this build, the config kind {kind} is stored as "
                            f"{storage}: the kinds of impact configs need a Kiln update")
        # review of dev.32 round 2 (impacts.pushBack): an enum field's config maps each schema value to the game's name, as an enum
        # row does (the live binder writes only through the row's values; the model reads a game name the row lacks as no value)
        if spec.get("type") == "enum":
            values = row.get("values") or {}
            for k in spec.get("values", []):
                if k not in values:
                    errs.append(f"{q}: the schema's value {k} has no game name in the row")
            for k in values:
                if k not in spec.get("values", []):
                    errs.append(f"{q}: {k} is not a value of the schema's field")
        elif "values" in row:
            errs.append(f"{q}: values are for an impactConfig row of an enum field")
    elif conv == "tooltipRow":
        # attr-gear (items.attackSpeedShown): the item's list of tooltip rows; the row by its loca id ("row")
        if want(0, lambda r: r["kind"] in ARRAYS, "the list of tooltip rows"):
            el = db.resolve(db.element(types[0]))
            if el is None or el.get("name") != "keen::ImpactUiValue":
                errs.append(f"{q}: the list's elements are {kind_name(el)}, a tooltipRow row needs keen::ImpactUiValue")
            elif any(db.member_type(el["name"], m) is None for m in ("locaId", "valueFormat", "value")):
                errs.append(f"{q}: keen::ImpactUiValue lacks locaId, valueFormat or value on this build")
        if spec.get("type") != "float":
            errs.append(f"{q}: a tooltipRow row is a number (the schema says {spec.get('type')})")
    elif conv == "configMap":
        # dev.32 R2d (buffs.configs): every config of the entry by its id, the configurations themselves
        if len(rs) != 1:
            errs.append(f"{q}: a configMap row has one path, the impact configurations")
        want(0, lambda r: r["name"] == "keen::impact::Configurations", "the impact configurations")
    elif conv == "list":
        if want(0, lambda r: r["kind"] in ARRAYS, "an array"):
            if rs[0]["kind"] == K_STATIC_ARRAY and spec.get("maxItems") and rs[0].get("count") and spec["maxItems"] > rs[0]["count"]:
                errs.append(f"{q}: maxItems {spec['maxItems']} is more than the game's {rs[0]['count']} slots")
            el, of = db.resolve(db.element(types[0])), spec.get("of") or {}
            if of.get("type") == "int":
                if el is None or el["kind"] not in INT_RANGE:
                    errs.append(f"{q}: the elements are {kind_name(el)}, the schema says int")
                else:
                    lo, hi = INT_RANGE[el["kind"]]
                    if of.get("min", 0) < lo or of.get("max", 0) > hi:
                        errs.append(f"{q}: the elements' range {of.get('min')}..{of.get('max')} does not fit {kind_name(el)} ({lo}..{hi})")
    elif conv == "inventoryWalk":
        if want(0, lambda r: r["kind"] == K_STRUCT, "the root group (a struct)"):
            names = {f["name"] for f in db.fields(rs[0])}
            if not {"stacks", "groups"} <= names:
                errs.append(f"{q}: {rs[0]['name']} has no stacks and groups")
    elif conv == "unlock":
        want(0, lambda r: r["kind"] == K_STRUCT, "the knowledge requirement (a struct)")
    return errs


def list_element_root(db, root, rows, list_path):
    """The element type of a list row's array (inventoryWalk: the stacks' element)."""
    row = rows.get(list_path)
    if not row or not row.get("paths"):
        return None
    t, err = db.path(root, row["paths"][0])
    if err:
        return None
    if row.get("conv") == "inventoryWalk":
        t, err = db.path(t["name"], "stacks")
        if err:
            return None
    el = db.element(t)
    return el["name"] if el else None


def applicable(side, process):
    return not process or side == "both" or side == process


def source_side(e, q, specs, res):
    """Validate availability independently of the current process and of personal/shared ownership."""
    side = e.get("side", "both")
    if side not in ("both", "server", "client"):
        res.errors.append(f"{q}.side is one of both, server, client")
        return side
    for spec in specs.values():
        field_side = spec.spec.get("side", "both")
        if side != "both" and field_side != "both" and field_side != side:
            res.errors.append(f"{spec.qualified}: side {field_side} has no available source on entries side {side}")
    return side


def check(root, db):
    """Every row of regmap/common against the schema and a type source."""
    res = Result()
    model = rg.load(root)
    res.errors += [f"schema: {e}" for e in model.errors]
    maps = load_regmap(root)
    for name, reg in model.registries.items():
        m = maps.get(name)
        if reg.instance:  # the Gate's instance registries: a service's binder, proven by its lab (DESIGN 2.1, 2.8), no rows
            if m is not None:
                res.errors.append(f"{name}: an instance registry has no regmap rows (regmap/common/{name}.json): its binder is a service's code")
            continue
        if reg.assets:  # the Gate's asset registry: kiln.assets' binder names and serves its entries (DESIGN 6.1), no rows
            if m is not None:
                res.errors.append(f"{name}: the asset registry has no regmap rows (regmap/common/{name}.json): kiln.assets is its binder")
            continue
        if reg.function:  # the Gate's function registry: kiln.gate.functions uses sigdb/symbols/, no regmap rows
            if m is not None:
                res.errors.append(f"{name}: a function registry has no regmap rows (regmap/common/{name}.json): its symbols live in sigdb/symbols/")
            continue
        if m is None and not reg.rows:  # lore: texts alone, no field to map; registry/regmap.cpp declares its entries' source
            continue
        if m is None:
            res.errors.append(f"{name}: no regmap/common/{name}.json")
            continue
        rows = m.get("rows", {})
        specs = {r.path: r for r in reg.rows}
        for f in rows:
            if f not in specs:
                res.errors.append(f"{name}.{f}: the schema has no such field")
        # a refusal reason is shown to players and mod authors: Kiln words only (the game's names belong in "evidence")
        game = rg.game_names(root, model.registries)
        for f, row in rows.items():
            for key in ("reason", "meaningReason"):  # meaningReason: a raw map's (dev.32 R2d), shown as its record's meaning
                reason = str(row.get(key) or "")
                bad = rg.GAME_WORDS.search(reason) or next((w for w in sorted(game) if re.search(r"\b" + re.escape(w) + r"\b", reason)), None)
                if bad:
                    res.errors.append(f"{name}.{f}: the {key} names the game's {bad.group(0) if hasattr(bad, 'group') else bad!r} "
                                      "(Kiln words only; game members go in evidence)")
        # 0.2.0-dev.32 (P3x): the join's registry part (kiln.registry.boot, docs/kiln/network.md "Registry boot values and
        # order") holds a field exactly when every joining client must hold the same value of it: a boot- or hook-routed row a
        # client needs (clientNeeds). The schema says so to mod authors as joinedClient "restart"; the two must agree, else a
        # join always differs (a field one side keeps out) or a difference no join sees. An element leaf has its list's marker.
        for f, row in rows.items():
            spec = specs.get(f)
            if spec is None or spec.read_only or row.get("state") == "unmapped":
                continue
            joined = spec.spec.get("joinedClient")
            local = spec.spec.get("side", "both") == "client" and joined == "localOnly"
            in_join = row.get("backend") in ("boot", "hook") and bool(row.get("clientNeeds"))
            # 0.2.0-dev.32.3 (cstock-live step 2): a boot row with a live overlay ("live": "baseStock") keeps its start value in
            # the join and takes a later value through the overlay: no joinedClient restart (regmap.cpp check_routing's exception)
            overlay = row_live(name, f, row) in LIVE_OVERLAYS and row.get("backend") == "boot"
            if in_join and joined != "restart" and not local and not overlay:
                res.errors.append(f"{name}.{f}: a client-needed boot value takes part in the join's registry part, but the schema's "
                                  f"joinedClient is {joined or 'unknown'} (restart: a joining client needs the same value)")
            elif joined == "restart" and not in_join:
                res.errors.append(f"{name}.{f}: joinedClient restart (every joining client needs the same value) needs a boot or hook "
                                  "row with clientNeeds, so the join's registry part compares it")
        e = m.get("entries", {})
        side = source_side(e, f"{name}: entries", specs, res)
        if e.get("kind") == "arrays":
            for i, src in enumerate(e.get("sources") or []):
                child_side = source_side(src, f"{name}: entries.sources[{i}]", specs, res)
                if side != "both" and child_side != "both" and side != child_side:
                    res.errors.append(f"{name}: entries.sources[{i}].side {child_side} conflicts with entries.side {side}")
        specs = {p: s for p, s in specs.items() if applicable(s.spec.get("side", "both"), db.side)}
        if not applicable(side, db.side) or not specs:
            continue
        if e.get("kind") == "hooks":
            check_hooks(root, db, name, e, rows, specs, res)
            continue
        if e.get("kind") == "arrays":
            # several game sources (randomLoot): every row resolves from every source's element type
            check_arrays(db, name, e, specs, rows, res)
            continue
        if e.get("kind") == "resources":
            # whole resources of several types (fishing): a row resolves on its own source type
            check_resources(db, name, e, specs, rows, res)
            continue
        rtype = e.get("resourceType", "")
        root_t = db.get(rtype)
        if root_t is None:
            res.absent.append(rtype)
        entry_root = rtype if root_t is not None else None
        if root_t is not None:
            res.layouts[rtype] = root_t.get("layout")
            if e.get("kind") == "array":
                t, err = db.path(rtype, e.get("array", ""))
                el = db.element(t) if t else None
                if err or el is None:
                    res.errors.append(f"{name}: entries.array {e.get('array')}: {err or 'not an array'}")
                    entry_root = None
                else:
                    entry_root = el["name"]
                    res.layouts[entry_root] = el.get("layout")
            for member in ("name", "guid", "id", "keyMember"):
                if e.get(member) and entry_root and db.path(entry_root, e[member])[1]:
                    res.errors.append(f"{name}: entries.{member} {e[member]}: {db.path(entry_root, e[member])[1]}")
            if "withComponent" in e:
                wc = e["withComponent"]
                if rtype != TEMPLATE or e.get("kind") != "resource" or not isinstance(wc, list) or not wc:
                    res.errors.append(f"{name}: entries.withComponent is a list of component types of template resources")
                else:
                    for c in wc:
                        if db.component(str(c)) is None:
                            res.errors.append(f"{name}: entries.withComponent {c}: not a component type of the type source")
        if "traits" in e:  # dev.32 R3c: a template entry's Kiln traits by the components it holds
            tr = e["traits"]
            schema_traits = set((model.registries[name].doc.get("traits") or {}).keys()) if name in model.registries else set()
            if rtype != TEMPLATE or e.get("kind") != "resource" or not isinstance(tr, dict):
                res.errors.append(f"{name}: entries.traits maps a Kiln trait to component types (template entries)")
            else:
                for trait, comps in tr.items():
                    if trait not in schema_traits:
                        res.errors.append(f"{name}: entries.traits.{trait}: the schema has no such trait")
                    if not isinstance(comps, list) or not comps:
                        res.errors.append(f"{name}: entries.traits.{trait} is a list of component types")
                        continue
                    for c in comps:
                        if db.component(str(c)) is None:
                            res.errors.append(f"{name}: entries.traits.{trait} {c}: not a component type of the type source")
        if e.get("keyMember") and e.get("key") != "items":
            res.errors.append(f"{name}: entries.keyMember goes with \"key\": \"items\"")
        check_rows(db, name, specs, rows, res, entry_root, root_t is not None)
    return res


def check_resources(db, name, e, specs, rows, res):
    """Entries of kind resources: each source is a whole resource type. A row names the source type whose resources have its
    value (resourceType) and resolves from it; the one row without (a component row: what kind an entry is) has each of its
    paths on some source type. regmap.cpp load_common checks the same shape."""
    sources = e.get("sources") or []
    if not sources:
        res.errors.append(f"{name}: entries.sources lists the game sources of kind resources")
        return
    types = []
    for i, src in enumerate(sources):
        rtype = src.get("resourceType", "")
        root_t = db.get(rtype)
        if root_t is None:
            res.absent.append(rtype)
            continue
        res.layouts[rtype] = root_t.get("layout")
        if "%.8s" not in src.get("unnamed", ""):
            res.errors.append(f"{name}: entries.sources[{i}].unnamed is a pattern over the resource's GUID (%.8s)")
        if src.get("name") and db.path(rtype, src["name"])[1]:
            res.errors.append(f"{name}: entries.sources[{i}].name {src['name']}: {db.path(rtype, src['name'])[1]}")
        wc = src.get("withComponent")
        if wc is not None:
            if rtype != TEMPLATE or not isinstance(wc, list) or not wc:
                res.errors.append(f"{name}: entries.sources[{i}].withComponent is a list of component types of template resources")
            else:
                for c in wc:
                    if db.component(str(c)) is None:
                        res.errors.append(f"{name}: entries.sources[{i}].withComponent {c}: not a component type of the type source")
        if src.get("namedBy") and not any(db.path(t, src["namedBy"])[1] is None for t in types):
            res.errors.append(f"{name}: entries.sources[{i}].namedBy {src['namedBy']}: no earlier source's type has it")
        types.append(rtype)
    if len(types) != len(sources):
        for path in specs:
            res.rows[f"{name}.{path}"] = "unmapped"
        return
    for path, row in rows.items():
        if row.get("resourceType") and row["resourceType"] not in types:
            res.errors.append(f"{name}.{path}: resourceType is one of the source types")
        for c in row.get("needs", []):
            if db.component(str(c)) is None:
                res.errors.append(f"{name}.{path}: needs {c}: not a component type of the type source")
    shared = []  # the rows of no one source type
    for path, spec_row in specs.items():
        row = rows.get(path)
        if row is not None and row.get("state") != "unmapped" and not row.get("resourceType"):
            shared.append(path)
    for path in shared:
        row, q = rows[path], f"{name}.{path}"
        errs = []
        if row.get("conv") != "component" or row.get("backend") != "none":
            errs.append(f"{q}: a row of kind resources names its source type (resourceType), but a read-only component row")
        for p in row.get("paths", []):
            if not any(db.path(t, p)[1] is None for t in types):
                errs.append(f"{q}: {p}: no source type has it")
        values = row.get("values", {})
        if sorted(values.values()) != sorted(row.get("paths", [])):
            errs.append(f"{q}: a component row maps one Kiln name to each of its paths (\"values\")")
        for k in specs[path].spec.get("values", []):
            if k not in values:
                errs.append(f"{q}: the schema's value {k} has no path in the row")
        res.errors += errs
        res.rows[q] = "ok" if not errs else "unmapped"
        res.resolved += not errs
    seen = set(shared)
    for rtype in dict.fromkeys(types):
        own = {p: s for p, s in specs.items() if (rows.get(p) or {}).get("resourceType") == rtype}
        seen.update(own)
        sub = Result()
        check_rows(db, name, own, rows, sub, rtype, True)
        res.errors += sub.errors
        res.rows.update(sub.rows)
        res.unmapped += sub.unmapped
        res.resolved += sub.resolved
        res.layouts.update(sub.layouts)
    for path in specs:
        if path not in seen:  # no row, or an unmapped one of no type
            res.unmapped.append(f"{name}.{path}")
            res.rows[f"{name}.{path}"] = "unmapped"


def check_rows(db, name, specs, rows, res, entry_root, root_known):
    """Each schema field's row against its member types from entry_root (None: the root type is not in the source)."""
    if True:
        for path, spec_row in specs.items():
            q = f"{name}.{path}"
            row = rows.get(path)
            if row is None or row.get("state") == "unmapped":
                res.unmapped.append(q)
                res.rows[q] = "unmapped"
                continue
            errs = []
            conv = row.get("conv")
            if conv not in CONVS:
                errs.append(f"{q}: conv {conv!r} is not one of regmap/README.md's")
            read, backend = row.get("read"), row.get("backend")
            if read == "unknown":
                if row.get("state") != "unproven":
                    errs.append(f"{q}: the game's read time is not traced: the row is unproven until it is")
                if spec_row.applies == "now":
                    errs.append(f"{q}: the game's read time is not traced: the schema ships the cautious applies (worldLoad or restart), not now")
            elif read == "never":
                pass  # game never reads this member on this build: edits are taken and logged once in kiln.log
            elif read not in READ_RANK:
                errs.append(f"{q}: read is now, worldLoad, restart, never or unknown")
            elif READ_RANK[read] > READ_RANK[spec_row.applies] and not (row_live(name, path, row) in LIVE_OVERLAYS and backend == "boot"):
                # (a live overlay's row: its own read is the template's at the start; the overlay applies a later value now)
                errs.append(f"{q}: the schema promises it applies {spec_row.applies} but the game reads it at {read} only")
            if spec_row.read_only:
                if backend != "none":
                    errs.append(f"{q}: a read-only field has no back-end (backend none)")
            elif backend == "boot" and spec_row.applies != "restart" and not (row_live(name, path, row) in LIVE_OVERLAYS):
                errs.append(f"{q}: a boot back-end write acts only after a restart, the schema says {spec_row.applies}")
            elif backend == "live" and spec_row.applies == "restart":
                errs.append(f"{q}: a restart field goes through the boot back-end (before the game reads it)")
            elif backend not in ("live", "boot"):
                errs.append(f"{q}: a writable field needs a back-end (live or boot)")
            # a row's [<Type>#<k>] selector names its type qualified: kilnctl dumps only the types a path names that way and
            # kiln.content's eventTime binder finds the event by it (a last name, which TypeDb.path accepts, would fail both)
            for p in row.get("paths", []):
                for sel in SELECTOR.findall(p):
                    if not sel.isdigit() and "::" not in sel.partition("#")[0]:
                        errs.append(f"{q}: [{sel}] names a variant type by its last name; Kiln's mapping names it qualified")
                    # dev.32.2: every element of a kind ([<Type>#*]) is a list's elements: only a list row (one path) names them
                    if sel.endswith("#*") and (conv != "list" or len(row.get("paths", [])) != 1):
                        errs.append(f"{q}: [{sel}] (every element of a kind) is a list row's one path (conv list)")
            # dev.32 R2d: a raw map's row (conv configMap) maps its mechanics, never a meaning: it says so, with the reason in
            # Kiln words players and mod authors read; only a raw-tier field's row may say it, and a raw map takes no other conv
            raw_tier = spec_row.spec.get("tier") == "raw"
            if raw_tier != (conv == "configMap"):
                errs.append(f"{q}: a raw map's row is conv configMap, and a configMap row is a raw map's")
            if raw_tier:
                if row.get("meaning") != "unproven":
                    errs.append(f"{q}: a raw map's row says its meaning is unproven (\"meaning\": \"unproven\"): Kiln proves its mechanics only")
                if not str(row.get("meaningReason") or ""):
                    errs.append(f"{q}: a raw map's row says why its meaning is unproven (meaningReason, Kiln words)")
            elif "meaning" in row or "meaningReason" in row:
                errs.append(f"{q}: meaning and meaningReason are for a raw map's row (a named field's meaning is proven)")
            if conv in KILN_VALUED:
                want_reg, want_kind = KILN_VALUED[conv]
                if row.get("paths") or name != want_reg or spec_row.kind != want_kind or backend != "live":
                    errs.append(f"{q}: a {conv} row is Kiln's value of {want_reg} (no game member: no paths), a{'n' if want_kind == 'int' else ''} "
                                f"{want_kind} field, backend live")
            # EMBER Q1a (items.placedMaterial / placedTerrain): a ref row whose one path is a whole number, not a reference: a
            # number in numRange [lo, hi] names the entry whose 32-bit id is the number minus lo, any other none; read-only (a
            # write would have to keep the reference it goes with in step); regmap.cpp load_common checks the same
            if "numRange" in row:
                nr = row["numRange"]
                if conv != "ref":
                    errs.append(f"{q}: numRange is for a ref row (its one path a whole number)")
                elif not (isinstance(nr, list) and len(nr) == 2 and all(isinstance(x, int) and not isinstance(x, bool) and 0 <= x <= 0xffffffff for x in nr)
                          and nr[0] <= nr[1]):
                    errs.append(f"{q}: numRange is [lo, hi], whole numbers from 0 with lo <= hi")
                elif len(row.get("paths", [])) != 1:
                    errs.append(f"{q}: a numRange ref row has one path, the number")
                elif backend != "none":
                    errs.append(f"{q}: a numRange ref row is read-only (backend none)")
            # attr-gear: an item field's tooltip row, and a field one value with another (sameAs)
            if any(k in row for k in ("row", "format", "signed", "rowBase")):
                if name != "items" or conv not in ROW_CONVS:
                    errs.append(f"{q}: row, format, signed and rowBase name an item field's tooltip row ({', '.join(ROW_CONVS)} rows)")
                elif not (isinstance(row.get("row"), str) and CONFIG_ID.match(row["row"])) or row.get("format") not in ROW_FORMATS:
                    errs.append(f"{q}: row is the row's loca id (0x and 8 lower-case hex digits) and format its number format ({', '.join(ROW_FORMATS)})")
                if "signed" in row and not isinstance(row["signed"], bool):
                    errs.append(f"{q}: signed is true or false")
                if "rowBase" in row and not (isinstance(row["rowBase"], (int, float)) and not isinstance(row["rowBase"], bool) and row["rowBase"] > 0):
                    errs.append(f"{q}: rowBase is a number above 0")
            if conv == "tooltipRow" and ("row" not in row or len(row.get("paths", [])) != 1):
                errs.append(f"{q}: a tooltipRow row names the item's list of rows (one path) and its row (row, format)")
            if "sameAs" in row:
                other = rows.get(row["sameAs"]) if isinstance(row["sameAs"], str) else None
                if other is None or "sameAs" in other or other.get("paths") != row.get("paths") or other.get("conv") != conv or other.get("config") != row.get("config"):
                    errs.append(f"{q}: sameAs names a row of the same registry with the same paths, conv and config, which has no sameAs of its own")
            # 0.2.0-dev.32.3 (cstock-live step 2): "live" names a Kiln overlay of a boot hasComponent row (regmap.cpp load_common)
            if "live" in row and row_live(name, path, row) not in LIVE_OVERLAYS:
                errs.append(f"{q}: live names a Kiln overlay (baseStock) of its registered boot hasComponent row (storage.craftingStock)")
            # dev.32: the native loader (regmap.cpp load_common) turns such a row off; fail it here first
            if "resize" in row and (not isinstance(row["resize"], bool) or (row["resize"] and (conv != "list" or backend != "boot"))):
                errs.append(f"{q}: resize is true or false, and only for a list row of the boot back-end")
            if "sortBy" in row and (conv != "list" or backend != "boot" or f"{path}[].{row['sortBy']}" not in rows):
                errs.append(f"{q}: sortBy names a member of the elements of a list row of the boot back-end")
            base = entry_root
            if conv == "knowledgeRewards":
                if name != "balance" or path not in ("skillPoints.shroudRoot", "skillPoints.elixirWell") or row.get("config") != path.split(".")[1]:
                    errs.append(f"{q}: knowledgeRewards maps a balance skill-point family")
                target = db.resolve(db.get("keen::GameKnowledgeResource"))
                base = target["name"] if target else None
                if target is not None:
                    res.layouts[target["name"]] = target.get("layout")
            if conv in ("knowledgeKind", "knowledgeRewards"):
                query = db.resolve(db.get("keen::GameKnowledgeQueryResourceDb"))
                if query is None:
                    base = None
                else:
                    res.layouts[query["name"]] = query.get("layout")
                    for member in ("queries[0].actions[0].name", "queries[0].actions[0].type", "queries[0].actions[0].query.knowledgeOrQueryId.value"):
                        _, error = db.path(query["name"], member)
                        if error: errs.append(f"{q}: named-knowledge classification: {error}")
            if spec_row.list_path:
                base = list_element_root(db, entry_root, rows, spec_row.list_path) if entry_root else None
            if root_known and base is None and conv not in ("knowledgeKind", "knowledgeRewards"):
                errs.append(f"{q}: its list's element type is not found")
            if base is not None:
                types = []
                for p in row.get("paths", []):
                    t, err = db.path(base, p)
                    if err:
                        errs.append(f"{q}: {err}")
                    types.append(t)
                if not any("has no member" in x or "not in the type source" in x for x in errs) and types:
                    if conv == "knowledgeRewards":
                        errs += check_conv(db, q, "int", types, row, spec_row.spec)
                    elif conv == "knowledgeKind":
                        errs += check_conv(db, q, "int", types, row, {"type": "int", "min": 0, "max": 4294967295})
                    else:
                        errs += check_conv(db, q, conv, types, row, rg.scalar_spec(spec_row) if spec_row.kind == "list" and spec_row.element != "struct" and conv != "list" else spec_row.spec)
                if not errs:
                    res.resolved += 1
            res.errors += errs
            res.rows[q] = "ok" if not errs and base is not None else "unmapped"


def check_arrays(db, name, e, specs, rows, res):
    """Entries of kind arrays: each source's array member must exist; a row is ok only when it resolves on every source's
    element type (randomLoot: the label tables and the scene tables share their leading layout)."""
    sources = e.get("sources") or []
    if not sources:
        res.errors.append(f"{name}: entries.sources lists the game sources of kind arrays")
        return
    per = []
    for i, src in enumerate(sources):
        if not applicable(src.get("side", "both"), db.side):
            continue
        rtype = src.get("resourceType", "")
        root_t = db.get(rtype)
        if root_t is None:
            res.absent.append(rtype)
            per.append(None)
            continue
        res.layouts[rtype] = root_t.get("layout")
        t, err = db.path(rtype, src.get("array", ""))
        el = db.element(t) if t else None
        if err or el is None:
            res.errors.append(f"{name}: entries.sources[{i}].array {src.get('array')}: {err or 'not an array'}")
            per.append(None)
            continue
        res.layouts[el["name"]] = el.get("layout")
        if src.get("id") and db.path(el["name"], src["id"])[1]:
            res.errors.append(f"{name}: entries.sources[{i}].id {src['id']}: {db.path(el['name'], src['id'])[1]}")
        used = src.get("usedBy")
        if bool(src.get("id")) == bool(used):
            res.errors.append(f"{name}: entries.sources[{i}] names its elements by their id member or by usedBy (one of them)")
        pattern = src.get("unnamed", "")
        if "%08x" not in pattern or "%u" in pattern:
            res.errors.append(f"{name}: entries.sources[{i}].unnamed takes its key (%08x: the id, or usedBy's id) and may take its "
                              "resource's GUID (%.8s); an index is no stable name")
        if isinstance(used, dict):
            ut, uerr = db.path(rtype, used.get("array", ""))
            uel = db.element(ut) if ut else None
            if uerr or uel is None:
                res.errors.append(f"{name}: entries.sources[{i}].usedBy.array {used.get('array')}: {uerr or 'not an array'}")
            else:
                res.layouts[uel["name"]] = uel.get("layout")
                for member in ("index", "id"):
                    err = db.path(uel["name"], used.get(member, ""))[1]
                    if err:
                        res.errors.append(f"{name}: entries.sources[{i}].usedBy.{member} {used.get(member)}: {err}")
        elif used is not None:
            res.errors.append(f"{name}: entries.sources[{i}].usedBy names the array that uses the elements, its index and its id member")
        per.append(el["name"])
    if not per:
        return
    if any(p is None for p in per):
        for path in specs:
            res.rows[f"{name}.{path}"] = "unmapped"
        return
    results = []
    for root in per:
        sub = Result()
        check_rows(db, name, specs, rows, sub, root, True)
        results.append(sub)
    first = results[0]
    for sub in results:
        for err in sub.errors:
            if err not in res.errors:
                res.errors.append(err)
    for q, state in first.rows.items():
        res.rows[q] = "ok" if all(sub.rows.get(q) == "ok" for sub in results) else "unmapped"
    res.unmapped += [q for q in first.unmapped]
    res.resolved += min(sub.resolved for sub in results)


def check_hooks(root, db, name, e, rows, specs, res):
    """A hooks registry (no resource): each row names one of Kiln's hook values; with an exe, its sigdb names must resolve."""
    if e.get("resourceType"):
        res.errors.append(f"{name}: entries of kind hooks have no resourceType (their values are Kiln's hooks)")
    resolved = db.hook_names(root)
    for path, spec_row in specs.items():
        q = f"{name}.{path}"
        row = rows.get(path)
        if row is None or row.get("state") == "unmapped":
            res.unmapped.append(q)
            res.rows[q] = "unmapped"
            continue
        errs = []
        paths = row.get("paths", [])
        hv = HOOK_VALUES.get(paths[0]) if len(paths) == 1 else None
        if hv is None:
            errs.append(f"{q}: a hooks row names one of Kiln's hook values ({', '.join(HOOK_VALUES)})")
        elif row.get("conv") != hv[0] or spec_row.kind != hv[0]:
            errs.append(f"{q}: the hook value {paths[0]} is a{'n' if hv[0] == 'int' else ''} {hv[0]}: conv and schema type {hv[0]}")
        read, backend = row.get("read"), row.get("backend")
        if read not in READ_RANK:
            errs.append(f"{q}: read is now, worldLoad or restart (the hooked function is the game's reader)")
        elif READ_RANK[read] > READ_RANK[spec_row.applies]:
            errs.append(f"{q}: the schema promises it applies {spec_row.applies} but the game reads it at {read} only")
        if spec_row.read_only:
            if backend != "none":
                errs.append(f"{q}: a read-only field has no back-end (backend none)")
        elif backend != "hook":
            errs.append(f"{q}: a hooks registry's field goes through the hook back-end (backend hook)")
        elif spec_row.applies != "restart":
            errs.append(f"{q}: a hook takes its value at start, the schema says {spec_row.applies}")
        side = spec_row.spec.get("side", "both")
        if db.side and side not in ("both", db.side):
            res.errors += errs
            continue
        missing = [n for n in (hv[1] + hv[2] if hv else ()) if resolved is not None and n not in resolved]
        if missing:
            errs.append(f"{q}: Kiln's hook of it does not resolve on this exe ({', '.join(missing)})")
        res.errors += errs
        if not errs:
            res.resolved += 1
        res.rows[q] = "ok" if not errs and resolved is not None else ("unmapped" if errs else "ok")


def previous_record(root, side, game_build):
    """The newest record of this side from an earlier game build (by number), or None."""
    best = None
    for p in sorted((Path(root) / "regmap" / side).glob("*.json")):
        d = json.loads(p.read_text(encoding="utf-8"))
        b = str(d.get("gameBuild", ""))
        if b.isdigit() and str(game_build).isdigit() and int(b) < int(game_build) and (best is None or int(b) > int(best["gameBuild"])):
            best = d
    return best


def load_id_table(path):
    """A previous build's id table: as --ids-out writes it ({<registry>: {<guid>: <id>}}), or as kiln.content writes it at run
    time (<data>/content/registry/ids-<side>-<exe sha256>.json: {"format", "side", "exeSha256", ..., "registries": {...}})."""
    return id_table_of(json.loads(Path(path).read_text(encoding="utf-8")))


def id_table_of(doc):
    if isinstance(doc, dict) and isinstance(doc.get("registries"), dict) and "format" in doc:
        return doc["registries"]
    return doc


def compute_aliases(root, entries, previous, previous_table, game_build):
    """The record's aliases and this build's id table from its entries (regmap_entries.py), the previous record and the
    previous build's id table. Registries in load order: loot takes the items' ids."""
    maps = load_regmap(root)
    previous_table = id_table_of(previous_table) if previous_table is not None else None
    prev = regmap_ids.aliases_from_json((previous or {}).get("aliases", {}))
    per, table = {}, {}
    item_ids, guid_ids = {}, {}
    # templates have no regmap file (the model's builtin source names them: debug name, else template_<guid8>); their
    # clashes and names outside the grammar are pinned here like any registry's
    builtin = {"templates": {"unnamed": "template_%.8s"}}
    # keyed registries after the registry they take their ids from (loot: items by 32-bit id; creatures: templates by GUID)
    order = ["templates", "items", "recipes", "loot", "drops", "balance"]
    order += sorted(n for n in maps if n not in order and maps[n].get("entries", {}).get("key"))
    order += sorted(n for n in maps if n not in order)
    for name in order:
        if (name not in maps and name not in builtin) or name not in entries.get("registries", {}):
            continue
        src = maps[name].get("entries", {}) if name in maps else builtin[name]
        es = entries["registries"][name]
        key = src.get("key")
        al, ids, t = regmap_ids.record_aliases(name, src, prev.get(name, {}), (previous_table or {}).get(name, {}), es, game_build,
                                               item_ids if key == "items" else None,
                                               guid_ids.get(key) if key and key != "items" else None)
        if name == "items":
            item_ids = {e["id"]: i for e, i in zip(es, ids)}
        guid_ids[name] = {e["guid"].lower(): i for e, i in zip(es, ids) if e.get("guid")}
        per[name] = al
        table[name] = t
    return regmap_ids.aliases_json(per), table


def record(root, db, side, game_build, steam_build, entries=None, previous=None, previous_table=None, current=None):
    """(record, id table): the record of this build from the proof; its aliases from the entries when given, else the
    previous record's carried as they are. A client exe's measured templateAdvisory is kept from its earlier record
    (`current`, or `previous` when kilnctl regproof re-proves the same exe)."""
    db.side = side
    res = check(root, db)
    proof = ("regmap_check.py --exe: every mapped row resolved and type-checked against this exe's own reflection"
             if not res.errors and not res.absent else "regmap_check.py --exe: not every row resolved (see rows)")
    if entries is not None:
        aliases, table = compute_aliases(root, entries, previous, previous_table, game_build)
    else:
        aliases, table = (previous or {}).get("aliases") or {"renames": [], "removals": [], "suffixes": []}, None
    # dev.32 R2d: a raw map's row is ok for its mechanics; the record says that what a key means is not proven (its reason)
    meaning = {}
    for name, m in sorted(load_regmap(root).items()):
        for f, row in sorted((m.get("rows") or {}).items()):
            if isinstance(row, dict) and row.get("meaning") == "unproven":
                meaning[f"{name}.{f}"] = "unproven: " + str(row.get("meaningReason") or "")
    rec = {"regmap": 1, "side": side, "exeSha256": db.exe_sha256, "gameBuild": game_build, "steamBuild": steam_build,
            # verified: the proof covered every root type; a row that failed it is listed "unmapped" and refused alone
            "verified": not res.absent,
            "proof": proof,
            "layouts": {k: f"0x{v:08x}" for k, v in sorted(res.layouts.items()) if v is not None},
            "rows": dict(sorted(res.rows.items())),
            "aliases": aliases}
    if meaning:
        rec["meaning"] = meaning
    advisory = template_advisory(current, side, db.exe_sha256) or template_advisory(previous, side, db.exe_sha256)
    if advisory:
        rec["templateAdvisory"] = advisory
    return rec, table


def check_dump(job):
    """(label, None, what check says) for one committed type dump; None for one of an older form."""
    root, side, path = job
    d = json.loads(path.read_text(encoding="utf-8"))
    if d.get("schema") != 2:
        return None
    db = TypeDb.from_dump(d)
    db.side = side
    return f"sigdb/types/{side}/{path.name}", None, check(root, db)


def check_dumps(root):
    """Every committed dump, several at once: each is some 20 MB of JSON."""
    jobs = [(root, side, p) for side in ("server", "client") for p in sorted((root / "sigdb" / "types" / side).glob("*.json"))]
    cores = min(int(os.environ.get("PIPE_CORES") or os.cpu_count() or 1), len(jobs))
    if cores < 2 or "fork" not in multiprocessing.get_all_start_methods():
        return [x for x in map(check_dump, jobs) if x]
    with multiprocessing.get_context("fork").Pool(cores) as pool:
        return [x for x in pool.map(check_dump, jobs, chunksize=1) if x]


def main(argv=None):
    ap = argparse.ArgumentParser(description="Kiln's regmap checked against the game's types")
    ap.add_argument("--root", default=str(HERE.parents[1]))
    ap.add_argument("--exe")
    ap.add_argument("--record", action="store_true")
    ap.add_argument("--side", choices=("server", "client"))
    ap.add_argument("--game-build", default="")
    ap.add_argument("--steam-build", default="")
    ap.add_argument("--entries", help="this build's entries (regmap_entries.py; kept outside the repository)")
    ap.add_argument("--previous", help="the previous build's record (default: the newest earlier record of this side)")
    ap.add_argument("--ids-in", help="the previous build's id table (written by --ids-out for that build)")
    ap.add_argument("--ids-out", help="write this build's id table here (GUID -> id: names, keep it outside the repository)")
    a = ap.parse_args(argv)
    root = Path(a.root)
    sources = []
    if a.exe:
        db = TypeDb.from_exe(a.exe)
        db.side = a.side or db.side
        sources.append((a.exe, db, check(root, db)))
    else:
        sources = check_dumps(root)
    bad = 0
    if not a.exe:
        # the committed tree (tools/check.sh): every verified record is bound to this regmap/common
        for e in record_problems(root):
            print(f"regmap_check: {e}", file=sys.stderr)
            bad += 1
    for label, db, res in sources:
        for e in res.errors:
            print(f"regmap_check: {label}: {e}", file=sys.stderr)
        bad += len(res.errors)
        print(f"regmap_check: {label}: {res.resolved} rows resolved, {len(res.unmapped)} fields unmapped, "
              f"{len(res.absent)} root types not in this source{' (' + ', '.join(res.absent) + ')' if res.absent else ''}, "
              f"{len(res.errors)} errors")
        if a.record:
            if not a.exe or not a.side:
                print("regmap_check: --record needs --exe and --side", file=sys.stderr)
                return 2
            prev = json.loads(Path(a.previous).read_text(encoding="utf-8")) if a.previous else previous_record(root, a.side, a.game_build)
            entries = json.loads(Path(a.entries).read_text(encoding="utf-8")) if a.entries else None
            if entries is None:
                print("regmap_check: no --entries: the previous record's aliases are carried as they are", file=sys.stderr)
            prev_table = load_id_table(Path(a.ids_in)) if a.ids_in else None
            out = root / "regmap" / a.side / f"{db.exe_sha256}.json"
            try:
                current = json.loads(out.read_text(encoding="utf-8")) if out.is_file() else None
            except (OSError, ValueError):
                current = None
            rec, table = record(root, db, a.side, a.game_build, a.steam_build, entries, prev, prev_table, current)
            if a.ids_out and table is not None:
                Path(a.ids_out).write_text(json.dumps(table), encoding="utf-8")
            out.parent.mkdir(parents=True, exist_ok=True)
            out.write_text(json.dumps(rec, indent=2) + "\n", encoding="utf-8")
            print(f"regmap_check: wrote {out.relative_to(root)} (verified: {str(rec['verified']).lower()})")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
