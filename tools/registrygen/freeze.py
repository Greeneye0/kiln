#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The registry freeze (Kiln 1.0 item 1): what makes "stable, additive only" true for Kiln's registry schemas.

registrygen.py imports this module on first use (registrygen._freeze(); it imports registrygen back). It holds:

ids.lock.json format 2, written only on request (registrygen.py lock --format 2) and kept from then on. Format 1 stays what
the 0.x tool reads and writes, byte for byte. Format 2 keeps every format-1 record (registry and field ids, versions, since,
history, retired names, field contracts) as it is and adds:
  registries.<r>.stability   experimental or stable. A registry recorded stable never goes back.
  registries.<r>.frozen      the registry version at which the lock first recorded it stable (1.0.0 for the freeze step).
  registries.<r>.contract    the registry's own contract: kind, C# names (entry type, struct and list element types, enum
                             types, csName properties, typed action builders), side, key and world kind, the id forms
                             (ids.game, ids.mod, ids.rule), entry operations (add, remove, texts), raw, editsPerCall, traits,
                             aliases and their publication versions.
  registries.<r>.actions     an instance registry's actions: each argument's type, required, range and values in their order,
                             the receipt's fields, pending. A Gate row's proof state (state, reason) and doc texts are not
                             contract: proving a row later changes nothing here.
  field contracts            plus effective joinedClient, units, formulas, null enum values, map keys and reference targets,
                             instance holds, cadence, holdLimit, save, replication and transactions, function and tap
                             capabilities, parameter options, order, calling convention and sret.
  declared.<kiln:r>          Kiln's own declared registries (schema/registry/kiln/*.json): version, since, history,
                             stability, frozen, contract and field contracts, retired names. Never an id: a declared
                             registry's ids are given at run time, and it never enters schema.g.h, Kiln.Registry or the Gate.
  history entries            {"version": "1.0.0", "freeze": true}: the step from 0.x to stable 1.0.0. It is additive only and
                             needs no migration; a breaking change cannot ride it.

The rules (format 2; a stable schema also takes no breaking step under format 1):
  - a stable registry takes no breaking change and no breaking step, with a migration or without; it retires no field. A
    change that needs one is a new registry name, which is an addition.
  - a registry becomes stable in the freeze step only (0.x -> 1.0.0; gameFunctions, stable at 0.x before the conversion,
    keeps that). A 1.x version is stable; a new registry starts at 0.x experimental or at 1.x stable.
  - the 1.x API check requires all 64 original Kiln schemas to have graduated. New experimental registries may still
    start at 0.x. The conversion alone does not graduate anything.
  - experimental registries keep the 0.x rules: a breaking change needs the next 0.<minor> and its migration file (a declared
    registry has no run-time migration, so its breaking step needs none).
  - the additive direction of each recorded key: see field_change, registry_change and actions_change.

The published baseline (registrygen.py --check --baseline <git ref> | --baseline-dir <root>): the tree's schemas and lock
compared with a release's lock and schemas. Every published registry and field keeps its id, since and retired record, the
history only grows, a published stable registry stays stable and takes no breaking step, and every published contract
(fields, registry, actions, declared registries) changes additively unless an experimental registry took a breaking step since.
A lock rewritten by hand or from scratch does not get around it: the baseline is the release's, not the tree's.
"""
import copy
import json
import math
import os
import re
import shutil
import subprocess
import sys
from dataclasses import dataclass, field as dc_field
from pathlib import Path, PurePosixPath

import declared_gen
import registrygen as rg

# Only baseline checks import the release library. Loading schemas and writing locks stay independent.
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "release/lib"))

FORMAT = 2
DECLARED_DIR = declared_gen.SRC
# Kiln's 1.0 commitments, already present in 33.16. A partial export can omit both a schema and
# its lock record. Keep the names independently of either input. Later additions may start experimental.
LEGACY_NATIVE = frozenset("""
    abilities arsenals assets balance buffs clientSkills clientStations creatureState creatures difficulty
    difficultyPresets difficultyUi drops fog gameFunctions impacts intro inventoryState itemState items knowledge
    limits localAudio localCamera localMap localMarkers localPlayer localRender localScreen localSurfaces localTexts
    localUi loot lootRules mapMarkerLooks mapZoom materials movement perks personalPins petState playerAnimation
    playerCamera playerMarkers playerState randomLoot recipes skills spawns stations storage terrainMaterials world
    worldState
""".split())
LEGACY_DECLARED = {"kiln:" + n for n in ("clearance", "gemSockets", "itemCosts", "lootTables", "modValues",
                                          "movementProfiles", "playerRules", "rarityRolls", "stationMenus", "toolFamilies")}
FREEZE_TO = "1.0.0"
STABILITY = ("experimental", "stable")
HISTORY_KEYS = {"version", "breaking", "freeze"}

LOCK_DOC = ("Every registry and field name Kiln's registry schemas have published, with its numeric id (schema.g.h's field "
            "ids), the version that published it and its contract, each registry's version history, stability and own "
            "contract (format 2: tools/registrygen/freeze.py), and Kiln's own declared registries (schema/registry/kiln, "
            "\"declared\": contracts, no ids). Names and ids are never reused: a field that leaves its schema moves to "
            "\"retired\" (registrygen.py retire, only in a breaking step of an experimental registry). An experimental "
            "registry (0.x) changes additively within 0.<minor>; anything else needs the next 0.<minor> and "
            "schema/registry/migrations/<registry>-<from>-<to>.json. The freeze step 0.x -> 1.0.0 makes a registry stable "
            "and is additive only. A stable registry stays stable, changes only additively and takes no breaking step: a "
            "change that needs one is a new registry. Written by tools/registrygen/registrygen.py lock; never edit it by "
            "hand.")

# format 2's keys beside format 1's contract keys (rg.CONTRACT_KEYS, rg.FUNCTION_CONTRACT_KEYS)
FIELD_EXTRAS = ("registry", "holds", "cadence", "holdLimit", "save", "replicates", "transactional",
                "unit", "formula", "nullValue", "modAttributeKeys")
FUNCTION_EXTRAS = ("capability", "tapCapabilities", "callingConvention", "sret", "parameterOptions", "tapOptions", "order")
DECLARED_EXTRAS = ("registry", "default", "unit", "elementUnit")
FIELD_KEYS = rg.CONTRACT_KEYS + FIELD_EXTRAS
FUNCTION_KEYS = rg.FUNCTION_CONTRACT_KEYS + FUNCTION_EXTRAS
DECLARED_KEYS = rg.CONTRACT_KEYS + DECLARED_EXTRAS
REGISTRY_ORDER = ("stability", "frozen", "contract", "actions")
NAME_WORDS = {"types": "C# type", "enums": "C# enum", "properties": "C# property"}
DECLARED_ORDER = ("version", "since", "history", "stability", "frozen", "contract", "fields", "retired")

# what native/services/content/registry/declared.cpp reads (top_keys, field_keys, the field types it knows)
DECLARED_TOP = {"$schema", "registrySchema", "registry", "declaredBy", "version", "stability", "experimentalId",
                "editsPerCall", "doc", "typeName", "ids", "traits", "entry", "raw", "backend", "applies", "fields", "entries",
                "kind"}
DECLARED_FIELD = {"type", "doc", "applies", "ops", "readOnly", "min", "max", "unit", "values", "registry", "fields", "of",
                  "maxItems", "side", "since", "typeName", "optional", "fixedLength", "lengthField", "lengthOffset",
                  "joinedClient", "default"}
DECLARED_TYPES = ("int", "float", "bool", "enum", "flags", "ref", "time", "struct", "list")
# Hard Class 3 caps (refused past them) vs. tested soft bounds (warned above, containers grow; registry/declared.h).
MAX_DECLARED_BYTES = 1 << 20
MAX_DECLARED_DEPTH = 32
MAX_DECLARED_FIELDS = 512
MAX_DECLARED_ENTRIES = 65536
MAX_DECLARED_VALUES = 1 << 20
MAX_DOC_BYTES = 4096
MAX_LIST_VALUES = 4096
MAX_INT32 = (1 << 31) - 1


def major(v):
    return rg.vtuple(v)[0]


def is_freeze_step(was, ver):
    """0.x -> 1.x: the freeze step (additive only, no migration), never a breaking step."""
    return major(was) == 0 and major(ver) >= 1


def history_entry(was, ver):
    if is_freeze_step(was, ver):
        return {"version": ver, "freeze": True}
    return {"version": ver, **({"breaking": True} if rg.is_breaking_step(was, ver) else {})}


def semver(v):
    return isinstance(v, str) and len(v.split(".")) == 3 and all(p.isdigit() for p in v.split("."))


class _DeclaredTargets:
    """The stage knows definitions and declarations, including ones loaded after the referring file."""

    def __init__(self, definitions, declared):
        # declared_service.cpp supplies generated_schema(), not model.cpp's extra
        # entry sources. A ref to a future table must wait for its definition.
        self.known = set(definitions) | set(declared)

    def __contains__(self, name):
        if not isinstance(name, str):
            return False
        if name in self.known:
            return True
        # Only the host can resolve another mod's declarations. Its owner must be a mod
        # (declared.cpp name_ok, ir.cpp kReservedMods), not a missing kiln:<name>.
        reserved = (*rg.RESERVED_MODS, "kiln.api", "enshrouded", "native", "permissions")
        return bool(rg.DECLARED_NAME.fullmatch(name) and name.partition(":")[0] not in reserved)


# ---------------------------------------------------------------- contracts (what format 2 records)

def ref_target(row):
    if row.kind == "ref":
        return row.spec.get("registry")
    if row.kind == "list" and row.element == "ref":
        return (row.spec.get("of") or {}).get("registry")
    return None


def instance_extras(spec):
    c = {}
    holds = spec.get("holds") or []
    if holds:
        c["holds"] = sorted(holds)
        c["cadence"] = spec.get("cadence")
    if spec.get("holdLimit") is not None:
        c["holdLimit"] = spec["holdLimit"]
    c["save"] = spec.get("save", "world")
    c["replicates"] = spec.get("replicates", "none")
    if spec.get("transactional"):
        c["transactional"] = True
    return c


def function_extras(entry):
    cap = entry.get("capability") or ""
    taps = [t for t in entry.get("taps") or [] if isinstance(t, dict)]
    c = {"capability": cap, "tapCapabilities": [t.get("capability") or cap for t in taps],
         "callingConvention": entry.get("callingConvention", ""), "sret": bool(entry.get("sret", False))}
    # The format-1 name:type@register signature omits explicit ABI sizes and typed setter availability.
    params = {p["name"]: {"size": p.get("size"), "mutable": p.get("mutable", True)}
              for p in entry.get("params") or [] if isinstance(p, dict) and "name" in p
              and ("size" in p or not p.get("mutable", True))}
    if params:
        c["parameterOptions"] = params
    if entry.get("order"):
        c["order"] = entry["order"]
    if taps:
        c["tapOptions"] = [{"symbol": t.get("symbol"), "mutatesMemory": t.get("mutatesMemory", False),
                            "order": t.get("order")} for t in taps]
    return c


def field_contract(row, reg=None):
    """format 2's contract of one field: format 1's (rg.contract) plus FIELD_EXTRAS or FUNCTION_EXTRAS."""
    c = rg.contract(row)
    if row.kind == "function":
        c.update(function_extras(row.spec))
        return c
    target = ref_target(row)
    if target is not None:
        c["registry"] = target
    if rg.scalar_spec(row).get("unit"):
        c["unit"] = rg.scalar_spec(row)["unit"]
    for key in ("nullValue", "modAttributeKeys"):
        if row.spec.get(key):
            c[key] = row.spec[key]
    if reg is not None and not reg.instance and not reg.assets:
        formula = rg.inherited_formula(reg, row)
        if formula:
            c["formula"] = formula
    if reg is not None and reg.instance and not row.list_path:
        c.update(instance_extras(row.spec))
    return c


def declared_field_contract(row):
    """A declared field's contract: format 1's keys, its ref target and its default (a library's number pin names it)."""
    c = field_contract(row)
    # DeclaredSchemas.Row exposes the list's own unit. Keep the element's unit separately.
    if row.kind == "list" and row.element != "struct" and "unit" in c:
        c["elementUnit"] = c.pop("unit")
    if "unit" in row.spec:
        c["unit"] = row.spec["unit"]
    if "default" in row.spec:
        c["default"] = row.spec["default"]
    return c


def csharp_names(reg):
    """The C# names the generators make from a schema: struct and list element types and enum types (Kiln.Registry), a struct's
    nested class (Kiln.Gate), and every csName. The entry type (typeName) is the contract's own key."""
    kind = reg.doc.get("kind", "definitions")
    types, enums, props = {}, {}, {}
    if kind == "function":
        return {"types": types, "enums": enums, "properties": props}

    def visit(fields, prefix):
        for key, spec in (fields or {}).items():
            if not isinstance(spec, dict):
                continue
            path = prefix + key
            if "csName" in spec:
                props[path] = str(spec["csName"])
            t = spec.get("type")
            if t == "struct":
                if kind == "definitions":
                    types[path] = str(spec.get("typeName") or reg.type_name + rg.pascal(key))
                elif kind == "instance":
                    types[path] = str(spec.get("csName") or rg.pascal(key))
                visit(spec.get("fields"), path + ".")
            elif t == "list" and isinstance(spec.get("of"), dict) and spec["of"].get("type") == "struct":
                if kind == "definitions":
                    types[path + "[]"] = str(spec["of"].get("typeName") or reg.type_name + rg.pascal(key) + "Item")
                visit(spec["of"].get("fields"), path + "[].")
    visit(reg.doc.get("fields"), "")
    if kind == "definitions":
        for r in reg.rows:
            if r.enum_type:
                enums[r.path] = r.enum_type
    names = {"types": types, "enums": enums, "properties": props}
    if kind == "instance":
        # Keep the separate typed builder bound to its wire action. Swapping two methods
        # of the same signature is invisible to an API inventory. The key-only request
        # still has no required wire arguments, even when the typed method needs inputs.
        for action, spec in (reg.doc.get("actions") or {}).items():
            if isinstance(spec, dict) and spec.get("csBuilder"):
                # render_gate_cs_builder puts required parameters first, preserving order in each group.
                args = {n: {"required": bool(arg.get("required", True) or arg.get("csRequired"))}
                        for n, arg in (spec.get("arguments") or {}).items()}
                names.setdefault("builders", {})[action] = {
                    "name": spec["csBuilder"],
                    "arguments": dict(sorted(args.items(), key=lambda pair: not pair[1]["required"])),
                }
    return names


def registry_contract(reg):
    """A registry's own contract (format 2's registries.<r>.contract)."""
    d = reg.doc
    kind = d.get("kind", "definitions")
    c = {"kind": kind, "typeName": reg.type_name}
    if kind == "instance":
        c.update(side=d.get("side", "server"), key=d.get("key"), worldKind=d.get("worldKind", "server"))
    elif kind == "assets":
        c.update(side=d.get("side", "both"), key=d.get("key"))
    elif kind == "definitions":
        ids, e = d.get("ids") or {}, d.get("entry") or {}
        c["side"] = d.get("side", "both")
        c["ids"] = {k: ids.get(k) for k in ("game", "mod", "rule")}
        c["entry"] = {"add": bool(e.get("add")), "remove": e.get("remove", False)}
        if e.get("texts"):
            c["entry"]["texts"] = list(e["texts"])
        c["raw"] = d.get("raw")
        c["editsPerCall"] = reg.edits_per_call
        c["traits"] = sorted(d.get("traits") or {})
        c["aliases"] = {a: s.get("of") for a, s in sorted((d.get("aliases") or {}).items()) if isinstance(s, dict)}
        if c["aliases"]:
            c["aliasSince"] = {a: d["aliases"][a].get("since") for a in c["aliases"]}
    c["names"] = csharp_names(reg)
    return c


def action_contracts(reg):
    """An instance registry's actions as the lock records them (no doc, no proof state)."""
    out = {}
    for a, spec in (reg.doc.get("actions") or {}).items():
        if not isinstance(spec, dict):
            continue
        args = {}
        for n, s in (spec.get("arguments") or {}).items():
            if not isinstance(s, dict):
                continue
            c = {"type": s.get("type"), "required": bool(s.get("required", True))}
            for k in ("min", "max"):
                if k in s:
                    c[k] = s[k]
            if "values" in s:
                c["values"] = list(s["values"])
            args[n] = c
        out[a] = {"arguments": args, "receipt": dict(spec.get("receipt") or {}), "pending": bool(spec.get("pending", False))}
    return out


@dataclass
class Declared:
    """One of Kiln's own declared registries (schema/registry/kiln/<name>.json): checked, locked, never generated here."""
    name: str
    src: str
    doc: dict
    rows: list = dc_field(default_factory=list)
    warnings: list = dc_field(default_factory=list)

    @property
    def version(self):
        return self.doc.get("version", "0.0.0")

    @property
    def stability(self):
        return self.doc.get("stability", "experimental")


def declared_contract(dreg):
    d = dreg.doc
    ids, e = d.get("ids") or {}, d.get("entry") or {}
    return {"kind": d.get("kind", "definitions"), "typeName": d.get("typeName", ""), "declaredBy": d.get("declaredBy"),
            "backend": d.get("backend", "kiln"), "side": d.get("side", "both"),
            "ids": {k: ids.get(k) for k in ("game", "mod", "rule")},
            "entry": {"add": e.get("add", True), "remove": e.get("remove", False)}, "raw": d.get("raw", "refused"),
            "entries": sorted(d.get("entries") or {}),
            "names": csharp_names(rg.Registry(dreg.name, dreg.src, d, dreg.rows)),
            "editsPerCall": d.get("editsPerCall", rg.DEFAULT_EDITS_PER_CALL), "traits": sorted(d.get("traits") or {})}


# ---------------------------------------------------------------- additive or breaking

def _words(v):
    return ", ".join(str(x) for x in v)


def _extra_change(k, a, b, old):
    """(additive, breaking) words for one of FIELD_EXTRAS / FUNCTION_EXTRAS / DECLARED_EXTRAS, a != b."""
    if k == "holds":
        sa, sb = set(a or []), set(b or [])
        if sa <= sb:
            return f"holds + {_words(sorted(sb - sa))}", None
    elif k == "default" and a is None and b is None:
        return None, "explicit null default removed" if k in old else "explicit null default added"
    elif k == "cadence" and not old.get("holds"):
        return f"cadence {b} (new holds)", None
    elif k == "replicates" and (a or "none") == "none":
        return f"replicates none -> {b}", None
    elif k in ("transactional", "modAttributeKeys") and not a and b:
        return k, None
    elif k in ("tapCapabilities", "tapOptions") and isinstance(b, list) and b[:len(a or [])] == (a or []):
        return f"{k} appended", None
    return None, f"{k} {a!r} -> {b!r}"


def field_change(old, new):
    """(additive, breaking) between two recorded contracts of one field (format 2): format 1's rules (rg.contract_change),
    a side that widens to both, and the extras: holds grow, a field without holds may take them (and their cadence),
    replicates none -> game/kiln, transactional appears, taps' capabilities append; any other extra change is breaking."""
    function = old.get("kind") == "function" or new.get("kind") == "function"
    base = rg.FUNCTION_CONTRACT_KEYS if function else rg.CONTRACT_KEYS
    o = {k: v for k, v in old.items() if k in base}
    n = {k: v for k, v in new.items() if k in base}
    add, brk = [], []
    if not function:
        was, now = o.get("side", "both"), n.get("side", "both")
        if was != now and now == "both":
            add.append(f"side {was} -> both")
            o.pop("side", None)
        if not o.get("addsKeys") and n.get("addsKeys"):
            add.append("addsKeys")
            n.pop("addsKeys")
        # Format 1 treats a missing shared timing as a legacy omission. Here the old schema or the
        # converted lock already supplied that timing. Resolving an unknown is a recordable addition.
        if "joinedClient" not in o and "joinedClient" in n and not (
                n["joinedClient"] == "localOnly" and n.get("side") == "client"):
            add.append(f"joinedClient unknown -> {n['joinedClient']}")
    a, b = rg.contract_change(o, n)
    add += a
    brk += b
    for k in (FUNCTION_EXTRAS if function else FIELD_EXTRAS + tuple(x for x in DECLARED_EXTRAS if x not in FIELD_EXTRAS)):
        x, y = old.get(k), new.get(k)
        if x == y and (k in old) == (k in new):
            continue
        a, b = _extra_change(k, x, y, old)
        if a:
            add.append(a)
        if b:
            brk.append(b)
    return add, brk


def _map_change(what, a, b, add, brk):
    for k in sorted(set(a) | set(b)):
        if k not in a:
            add.append(f"{what} + {k}")
        elif k not in b:
            brk.append(f"{what} {k} gone")
        elif a[k] != b[k]:
            brk.append(f"{what} {k}: {a[k]!r} -> {b[k]!r}")


def _published(path, published):
    """Whether a property path (a field, or a struct or list holding fields) was published: None counts as published."""
    if published is None:
        return True
    return any(f == path or f.startswith(path + ".") or f.startswith(path + "[]") for f in published)


def _property_change(a, b, published, add, brk):
    """csName overrides: a field's C# property is its csName, else its key in PascalCase. A csName on a new field is an
    addition; a published field's property that changes name (a csName added, changed or dropped) is breaking."""
    for p in sorted(set(a) | set(b)):
        default = rg.pascal(p.rsplit(".", 1)[-1].replace("[]", ""))
        x, y = a.get(p, default), b.get(p, default)
        if x == y:
            continue
        if p not in a and not _published(p, published):
            add.append(f"C# property + {p}")
        else:
            brk.append(f"C# property {p}: {x!r} -> {y!r}")


def registry_change(old, new, published=None):
    """(additive, breaking) between two registry contracts. Additive: side server/client -> both, entry add false -> true,
    entry remove false -> hidden/disabled, more entry texts, raw refused -> allowed, editsPerCall raised, new traits, new
    aliases, new C# names (a new struct or enum, a new field's csName). Every other change of a recorded key is breaking (an
    alias retargeted or gone, a trait gone, a name changed, a csName on a published field (published: its field paths), the id
    forms, kind, key, world kind, backend)."""
    add, brk = [], []
    for k in sorted(set(old) | set(new)):
        if k not in old:
            add.append(f"{k} recorded")
            continue
        if k not in new:
            brk.append(f"{k} gone")
            continue
        a, b = old[k], new[k]
        if a == b:
            continue
        if k == "side" and b == "both" and a in ("server", "client"):
            add.append(f"side {a} -> both")
        elif k == "raw" and a == "refused" and b == "allowed":
            add.append("raw refused -> allowed")
        elif k == "editsPerCall" and isinstance(a, int) and isinstance(b, int) and b > a:
            add.append(f"editsPerCall {a} -> {b}")
        elif k in ("traits", "entries") and set(a) <= set(b):
            add.append(f"{k} + {_words(sorted(set(b) - set(a)))}")
        elif k in ("aliases", "aliasSince") and isinstance(a, dict) and isinstance(b, dict):
            _map_change("alias" if k == "aliases" else "alias since", a, b, add, brk)
        elif k == "names" and isinstance(a, dict) and isinstance(b, dict):
            for sub in sorted(set(a) | set(b)):
                if sub == "properties":
                    _property_change(a.get(sub) or {}, b.get(sub) or {}, published, add, brk)
                elif sub == "builders":
                    before, after = a.get(sub) or {}, b.get(sub) or {}
                    shared = before.keys() & after.keys()
                    _map_change("C# builder", {n: before[n].get("name") for n in shared},
                                {n: after[n].get("name") for n in shared}, add, brk)
                    # Apply the same optional and positional argument rules to the separate C# call.
                    more, breaks = actions_change(before, after)
                    add.extend(f"C# builder {s}" for s in more)
                    brk.extend(f"C# builder {s}" for s in breaks)
                else:
                    _map_change(NAME_WORDS.get(sub, f"C# {sub}"), a.get(sub) or {}, b.get(sub) or {}, add, brk)
        elif k == "entry" and isinstance(a, dict) and isinstance(b, dict):
            if a.get("add") != b.get("add"):
                (add if b.get("add") and not a.get("add") else brk).append(f"entry.add {a.get('add')} -> {b.get('add')}")
            if a.get("remove", False) != b.get("remove", False):
                (add if a.get("remove", False) is False else brk).append(
                    f"entry.remove {a.get('remove', False)} -> {b.get('remove', False)}")
            ta, tb = set(a.get("texts") or []), set(b.get("texts") or [])
            if ta != tb:
                (add if ta <= tb else brk).append(f"entry.texts {sorted(ta)} -> {sorted(tb)}")
        else:
            brk.append(f"{k} {a!r} -> {b!r}")
    return add, brk


def _bound_change(q, k, a, b, add, brk):
    if a == b:
        return
    if a is None:
        brk.append(f"{q} {k} {b} (a new bound)")
    elif b is None:
        add.append(f"{q} {k} {a} -> none")
    elif (k == "min" and b < a) or (k == "max" and b > a):
        add.append(f"{q} {k} {a} -> {b}")
    else:
        brk.append(f"{q} {k} {a} -> {b}")


def actions_change(old, new):
    """(additive, breaking) between two action tables. Additive: a new action; a new argument that is optional, after the
    old ones; an argument required -> optional; a range that widens or loses a bound; enum values appended; a new receipt
    field. Breaking: an action or argument gone, a new required argument, optional -> required, a type, a narrower range or a
    new bound, values reordered or gone, arguments reordered, a receipt field gone or retyped, pending changed."""
    add, brk = [], []
    for a in sorted(set(old) | set(new)):
        if a not in old:
            add.append(f"action {a}")
            continue
        if a not in new:
            brk.append(f"action {a} gone")
            continue
        oa, na = old[a], new[a]
        if bool(oa.get("pending")) != bool(na.get("pending")):
            brk.append(f"action {a}: pending {bool(oa.get('pending'))} -> {bool(na.get('pending'))}")
        oargs, nargs = oa.get("arguments") or {}, na.get("arguments") or {}
        gone = [n for n in oargs if n not in nargs]
        for n in gone:
            brk.append(f"action {a}: argument {n} gone")
        if not gone and list(nargs)[:len(oargs)] != list(oargs):
            brk.append(f"action {a}: arguments {list(oargs)} -> {list(nargs)} (a new argument goes after the old ones)")
        for n, s in nargs.items():
            q = f"action {a}: argument {n}"
            if n not in oargs:
                (brk if s.get("required", True) else add).append(f"{q} ({'required' if s.get('required', True) else 'optional'})")
                continue
            o = oargs[n]
            if o.get("type") != s.get("type"):
                brk.append(f"{q} type {o.get('type')} -> {s.get('type')}")
            if bool(o.get("required", True)) != bool(s.get("required", True)):
                (add if o.get("required", True) else brk).append(
                    f"{q} {'required -> optional' if o.get('required', True) else 'optional -> required'}")
            for k in ("min", "max"):
                _bound_change(q, k, o.get(k), s.get(k), add, brk)
            ov, nv = o.get("values"), s.get("values")
            if ov != nv:
                if isinstance(ov, list) and isinstance(nv, list) and nv[:len(ov)] == ov:
                    add.append(f"{q} values + {_words(nv[len(ov):])}")
                else:
                    brk.append(f"{q} values {ov} -> {nv}")
        orc, nrc = oa.get("receipt") or {}, na.get("receipt") or {}
        _map_change(f"action {a}: receipt", orc, nrc, add, brk)
    return add, brk


def registry_changes(lr, reg, contract):
    """[(what, additive, breaking)] of a registry's own contract and actions against its format-2 lock entry."""
    published = set(lr.get("fields") or {}) | set(lr.get("retired") or {})
    out = [("contract", *registry_change(lr.get("contract") or {}, contract, published))]
    if reg.instance or "actions" in lr:
        out.append(("actions", *actions_change(lr.get("actions") or {}, action_contracts(reg))))
    return out


def breaking_refusal(q, brk, freeze, stable):
    if freeze:
        return (f"{q}: {'; '.join(brk)} is a breaking change, and the freeze step (0.x -> stable {FREEZE_TO}) is additive "
                f"only: take a 0.x breaking step with its migration first, then freeze")
    if stable:
        return (f"{q}: {'; '.join(brk)} is a breaking change, and a stable registry takes none (with a migration or "
                f"without): a change that needs one is a new name")
    return None


# ---------------------------------------------------------------- stability

def stability_errors(name, entry, ver, now):
    """A registry's (or a declared registry's) stability against its format-2 lock entry."""
    if now not in STABILITY:
        return []
    errs = []
    was, before = entry.get("version", "0.0.0"), entry.get("stability", "experimental")
    if before == "stable" and now != "stable":
        errs.append(f"{name}: a stable registry stays stable (ids.lock.json recorded it stable at {entry.get('frozen')}): "
                    f"stability is stable")
    if now == "stable" and before != "stable" and not (is_freeze_step(was, ver) and ver == FREEZE_TO):
        errs.append(f"{name}: a registry becomes stable in the freeze step, 0.x -> {FREEZE_TO} (now {was} -> {ver})")
    if is_freeze_step(was, ver) and ver != FREEZE_TO:
        errs.append(f"{name}: the freeze step lands on {FREEZE_TO}, not {ver}")
    if major(ver) >= 1 and now != "stable":
        errs.append(f"{name}: {ver} is a stable version (1.x): its stability is stable (an experimental registry stays 0.x)")
    return errs


def new_registry_errors(name, ver, now):
    if now == "stable" and major(ver) < 1:
        return [f"{name}: a new stable registry starts at {FREEZE_TO} or later (now {ver}); an experimental one at 0.x"]
    if now == "experimental" and major(ver) >= 1:
        return [f"{name}: {ver} is a stable version (1.x): a new experimental registry starts at 0.x"]
    return []


def record_stability(entry, now):
    entry["stability"] = now if now in STABILITY else "experimental"
    if entry["stability"] == "stable":
        entry.setdefault("frozen", entry["version"])


# ---------------------------------------------------------------- Kiln's own declared registries

def load_declared(root, definitions):
    """{name: Declared}, errors: schema/registry/kiln/*.json (this folder only: migrations and subfolders are never schemas)."""
    out, errors = {}, []
    try:
        files = declared_gen.load(Path(root))
    except SystemExit as e:  # the generator reports bad schema files to its CLI
        return {}, [str(e)]
    except (OSError, ValueError, TypeError, AttributeError) as e:
        return {}, [f"{DECLARED_DIR}: invalid declared schema ({e})"]
    targets = _DeclaredTargets(definitions, (d["registry"] for _, _, d in files))
    for stem, text, d in files:
        name = d["registry"]
        out[name] = parse_declared(d, name, f"kiln/{stem}.json", errors, targets, text=text)
    return out, errors


def _declared_json_error(value, depth=1):
    """Match declared::parse_text before walking the schema. Native JSON numbers must fit a finite double."""
    if not isinstance(value, (dict, list)):
        if isinstance(value, (int, float)):
            try:
                if math.isfinite(value):
                    return None
            except OverflowError:  # Python accepts integer literals larger than a double.
                pass
            return "a declaration needs finite JSON numbers"
        return None
    if depth > MAX_DECLARED_DEPTH:
        return f"a declaration nests at most {MAX_DECLARED_DEPTH} levels"
    children = value.values() if isinstance(value, dict) else value
    for child in children:
        if error := _declared_json_error(child, depth + 1):
            return error
    return None


def _value_count(value, *, nested=False):
    """declared.cpp values_of counts the list, its elements and each leaf of a flattened struct element."""
    if isinstance(value, list):
        return 1 + sum(_value_count(v) for v in value)
    if isinstance(value, dict):
        return (0 if nested else 1) + sum(_value_count(v, nested=True) for v in value.values())
    return 1


def parse_declared(d, name, src, errors, targets, *, text):
    dreg = Declared(name, src, d)
    if len(text.encode()) > MAX_DECLARED_BYTES:
        errors.append(f"{name}: a declaration is at most 1 MiB")
        return dreg
    if error := _declared_json_error(d):
        errors.append(f"{name}: {error}")
        return dreg
    issues = check_declared(d, name, dreg.warnings)
    fields = d.get("fields")
    if isinstance(fields, dict) and fields:
        walk_declared(dreg, fields, "", d.get("applies"), "", False, issues, targets, dreg.warnings)
        if len(dreg.rows) > MAX_DECLARED_FIELDS:
            dreg.warnings.append(
                f"{name}: {len(dreg.rows)} declared fields (known to work up to {MAX_DECLARED_FIELDS}; continuing, bounded by the 1 MiB declaration limit)"
            )
        if not issues:
            issues += rg.check_lengths({name: dreg})
            for row in dreg.rows:
                if "default" in row.spec and not _declared_value(row.spec, row.spec["default"]):
                    issues.append(f"{row.qualified}: default does not match the field's type or range")
            defaults = {r.path: r.spec["default"] for r in dreg.rows if "default" in r.spec}
            sizes = {k: _value_count(v) for k, v in defaults.items()}
            default_count = sum(sizes.values())
            if default_count > MAX_DECLARED_VALUES:
                issues.append(f"{name}: at most {MAX_DECLARED_VALUES} values in defaults")
            if not issues:
                issues += _declared_lengths(dreg, defaults)
            held = 0
            for key, entry in d.get("entries", {}).items():
                values = {}
                if not _declared_values(fields, entry, d.get("traits", {}), values):
                    issues.append(f"{name}: entry {key!r} does not match the declared fields or traits")
                elif not issues:
                    issues += _declared_lengths(dreg, defaults | values, key)
                    held += default_count + sum(_value_count(v) - sizes.get(k, 0) for k, v in values.items())
                    if held > MAX_DECLARED_VALUES:
                        issues.append(f"{name}: at most {MAX_DECLARED_VALUES} values in entries including defaults")
                        break
    else:
        issues.append(f"{name}: fields must be a non-empty object")
    errors.extend(issues)
    return dreg


def _declared_type_name(s):
    return isinstance(s, str) and len(s) <= 64 and rg.TYPE_NAME.fullmatch(s)


def _declared_text(q, text, errors, *, required=False, bounded=True, warnings=None):
    if not isinstance(text, str) or (required and not text):
        errors.append(f"{q}: expected non-empty text" if required else f"{q}: expected text")
    elif rg.GAME_WORDS.search(text):
        errors.append(f"{q}: Kiln names only in declared registry text")
    elif bounded and len(text.encode()) > MAX_DOC_BYTES and warnings is not None:
        warnings.append(
            f"{q}: text is {len(text.encode())} bytes (known to work up to {MAX_DOC_BYTES} bytes; continuing, bounded by the 1 MiB declaration limit)"
        )


def check_declared(d, name, warnings=None):
    errs = []
    for k in ("registrySchema", "registry", "declaredBy", "version", "stability", "doc", "fields"):
        if k not in d:
            errs.append(f"{name}: \"{k}\" is missing")
    for k in d:
        if k not in DECLARED_TOP:
            errs.append(f"{name}: unknown key \"{k}\" (declared.cpp reads {', '.join(sorted(DECLARED_TOP))})")
    if type(d.get("registrySchema")) is not int or d["registrySchema"] != 1:
        errs.append(f"{name}: registrySchema must be 1")
    if not rg.NAME.fullmatch(name[5:]) or len(name[5:]) > 64:
        errs.append(f"{name}: a declared Kiln name is lower camel case, up to 64 letters and digits")
    if d.get("declaredBy") != "kiln":
        errs.append(f"{name}: declaredBy is kiln (schema/registry/kiln holds Kiln's own declared registries)")
    if not isinstance(d.get("version"), str) or not re.fullmatch(r"[0-9]{1,9}(?:\.[0-9]{1,9}){2}", d["version"]):
        errs.append(f"{name}: version must be <major>.<minor>.<patch>")
    if d.get("stability") not in STABILITY:
        errs.append(f"{name}: stability is experimental or stable")
    if (d.get("stability") == "experimental" or "experimentalId" in d) and \
            not re.fullmatch(r"KILNX[0-9]{3}", str(d.get("experimentalId", ""))):
        errs.append(f"{name}: an experimental registry needs its experimentalId (KILNX0nn)")
    _declared_text(name + ".doc", d.get("doc"), errs, required=True, warnings=warnings)
    if "typeName" in d and not _declared_type_name(d["typeName"]):
        errs.append(f"{name}: typeName must be a C# type name")
    if "applies" in d and d["applies"] not in rg.APPLIES:
        errs.append(f"{name}: applies is one of {', '.join(rg.APPLIES)}")
    e = d.get("entry")
    if "entry" in d and (not isinstance(e, dict) or set(e) - {"add", "remove", "removeDoc"}
                         or not isinstance(e.get("add", True), bool)
                         or (e.get("remove", False) is not False and e.get("remove") != "hidden")):
        errs.append(f"{name}: a declared entry allows add true/false and remove false or hidden")
    if d.get("raw", "refused") != "refused":
        errs.append(f"{name}: raw is refused for a declared registry")
    if d.get("backend", "kiln") not in ("kiln", "binder"):
        errs.append(f"{name}: backend is kiln or binder")
    for k in ("ids", "traits", "entries"):
        if k in d and not isinstance(d[k], dict):
            errs.append(f"{name}: {k} is an object")
    for k in ("ids", "traits"):
        if isinstance(d.get(k), dict):
            for key, text in d[k].items():
                if isinstance(text, str):
                    _declared_text(f"{name}.{k}.{key}", text, errs, bounded=False)
    if isinstance(d.get("traits"), dict):
        for key, doc in d["traits"].items():
            if not rg.NAME.fullmatch(key) or len(key) > 64 or not isinstance(doc, str):
                errs.append(f"{name}: trait {key!r} needs a Kiln name and text")
    if isinstance(d.get("entries"), dict):
        if len(d["entries"]) > MAX_DECLARED_ENTRIES:
            errs.append(f"{name}: at most {MAX_DECLARED_ENTRIES} entries")
        for key, values in d["entries"].items():
            if len(key) > 256 or "~" in key or not rg.KILN_ID.fullmatch(key) or not isinstance(values, dict):
                errs.append(f"{name}: entry {key!r} needs a lower-case Kiln id and an object of values")
    if "editsPerCall" in d and (type(d["editsPerCall"]) is not int or
                                not rg.DEFAULT_EDITS_PER_CALL <= d["editsPerCall"] <= rg.MAX_EDITS_PER_CALL):
        errs.append(f"{name}: editsPerCall is a whole number from {rg.DEFAULT_EDITS_PER_CALL} to {rg.MAX_EDITS_PER_CALL}")
    if d.get("kind", "definitions") != "definitions":
        errs.append(f"{name}: a declared registry's kind is definitions")
    return errs


def _declared_lengths(dreg, values, entry=None):
    """declared.cpp list_length_error checks defaults and then each entry with its defaults filled in."""
    errors = []
    for row in dreg.rows:
        count = row.spec.get("lengthField")
        if not count or row.path not in values or (entry is None and count not in values):
            continue
        if count not in values or len(values[row.path]) != values[count] + row.spec.get("lengthOffset", 0):
            errors.append(f"{row.qualified}: {entry or 'default'} list length disagrees with lengthField {count}")
    return errors


def _declared_values(fields, values, traits=None, effective=None, prefix="", element_keys=None):
    """Static entries and struct elements accept both nested and dotted field names."""
    if not isinstance(values, dict):
        return False
    # parse_entries iterates the native JSON object's sorted keys. In a list element
    # ir.cpp dotted_element also rejects a leaf given both nested and dotted.
    for path, value in sorted(values.items()):
        if path == "_traits" and traits is not None:
            if not isinstance(value, list) or any(not isinstance(t, str) or not rg.NAME.fullmatch(t)
                                                  or len(t) > 64 or (traits and t not in traits) for t in value):
                return False
            continue
        spec = {"type": "struct", "fields": fields}
        for key in path.split("."):
            if spec.get("type") != "struct" or key not in spec["fields"]:
                return False
            spec = spec["fields"][key]
        if spec["type"] == "struct":
            if not _declared_values(spec["fields"], value, None, effective, prefix + path + ".", element_keys):
                return False
        elif not _declared_value(spec, value):
            return False
        elif effective is not None:
            effective[prefix + path] = value
        elif element_keys is not None:
            if prefix + path in element_keys:
                return False
            element_keys.add(prefix + path)
    return True


def _declared_value(spec, value):
    """Defaults and entry values use the types and bounds of registry/ir.cpp value_of."""
    kind = spec.get("type")
    if kind in rg.NUMBERS:
        if type(value) not in (int, float):  # parse_declared already checked every number is finite
            return False
        if kind == "int" and (int(value) != value or not -(2 ** 63) <= value < 2 ** 63):
            return False
        return spec["min"] <= value <= spec["max"]
    if kind == "bool":
        return type(value) is bool
    if kind in ("enum", "flags"):
        names = {s.lower() for s in spec["values"]}
        values = [value] if kind == "enum" else value
        return (isinstance(values, list) and all(isinstance(v, str) and v.lower() in names for v in values)
                and len({v.lower() for v in values}) == len(values))
    if kind == "ref":
        return (value is None and spec.get("optional", False)) or (isinstance(value, str) and ":" in value)
    if kind == "list":
        limit = min(spec.get("maxItems", MAX_LIST_VALUES), MAX_LIST_VALUES)
        return (isinstance(value, list) and len(value) <= limit
                and len(value) == spec.get("fixedLength", len(value))
                # ir.cpp element_value uses the list's FieldSpec. Only scalar ref fields can be optional.
                and all(v is not None and _declared_value(spec["of"], v) for v in value))
    return kind == "struct" and _declared_values(spec["fields"], value, element_keys=set())


def _declared_list(q, spec, of, ops, ro, errors, warnings=None):
    # declared.cpp Walk::fields: fixedLength stays bounded by ir.cpp kMaxListValues (4096) because a single list literal
    # cannot hold more; maxItems above 4096 warns (bounded by int32 for RegistryFieldSpec.MaxItems).
    fixed = "fixedLength" in spec or "lengthField" in spec
    if "fixedLength" in spec and (type(spec["fixedLength"]) is not int or not 1 <= spec["fixedLength"] <= MAX_LIST_VALUES):
        errors.append(f"{q}: fixedLength is a whole number from 1 to {MAX_LIST_VALUES}")
    if "maxItems" in spec:
        n = spec["maxItems"]
        if type(n) is not int or not 1 <= n <= MAX_INT32:
            errors.append(f"{q}: maxItems is a whole number from 1 to {MAX_INT32}")
        elif n > MAX_LIST_VALUES and warnings is not None:
            warnings.append(
                f"{q}: maxItems is {n} (known to work up to {MAX_LIST_VALUES}; single list values and list ops stay capped at "
                f"{MAX_LIST_VALUES} in the IR, while composed lists can grow up to maxItems via appends)"
            )
    if "lengthField" in spec and ("fixedLength" in spec or not isinstance(spec["lengthField"], str)
                                  or not spec["lengthField"]):
        errors.append(f"{q}: lengthField names a field and cannot accompany fixedLength")
    if "lengthOffset" in spec and ("lengthField" not in spec or type(spec["lengthOffset"]) is not int
                                   or not -(2 ** 63) <= spec["lengthOffset"] < 2 ** 63):
        errors.append(f"{q}: lengthOffset is a signed whole number beside lengthField")
    if not ro and (ops == "indexed") != fixed:
        errors.append(f"{q}: ops indexed requires a fixed length, and a writable fixed list requires indexed")
    if of["type"] == "flags" or (of["type"] == "struct" and ops == "indexed"):
        errors.append(f"{q}: unsupported list element for {ops}: {of['type']}")
    if of["type"] != "struct" and set(of) & {"ops", "default", "applies"}:
        errors.append(f"{q}[]: ops, default and applies belong on the list")


def walk_declared(dreg, fields, prefix, applies, list_path, read_only, errors, targets, warnings=None):
    """The rows of a declared registry, as declared.cpp's Walk reads them (applies and readOnly inherit; every value and list
    says joinedClient, declared_gen's rule for Kiln's own)."""
    for key, spec in fields.items():
        path = prefix + key
        q = f"{dreg.name}.{path}"
        if not rg.NAME.fullmatch(key) or len(key) > 64:
            errors.append(f"{q}: {key!r} is not a Kiln name (lower camel case, letters and digits)")
            continue
        if not isinstance(spec, dict):
            errors.append(f"{q}: a field is an object")
            continue
        for k in spec:
            if k not in DECLARED_FIELD:
                errors.append(f"{q}: unknown key \"{k}\"")
        t = spec.get("type")
        if t not in DECLARED_TYPES:
            errors.append(f"{q}: type {t!r} is not one of {', '.join(DECLARED_TYPES)}")
            continue
        a = spec.get("applies", applies)
        if a is None:
            errors.append(f"{q}: no applies (now, worldLoad or restart), on the field, its parent or the registry")
            a = "restart"
        elif a not in rg.APPLIES:
            errors.append(f"{q}: applies {a!r} is not one of {', '.join(rg.APPLIES)}")
        if spec.get("side", "both") not in ("both", "server", "client"):
            errors.append(f"{q}: side is one of both, server, client")
        if "readOnly" in spec and not isinstance(spec["readOnly"], bool):
            errors.append(f"{q}: readOnly is true or false")
        for k in ("doc", "unit", "since"):
            if k in spec:
                _declared_text(f"{q}.{k}", spec[k], errors, warnings=warnings)
        if "joinedClient" in spec and spec["joinedClient"] not in rg.JOINED_CLIENT:
            errors.append(f"{q}: joinedClient is one of {', '.join(rg.JOINED_CLIENT)}")
        if "typeName" in spec and not _declared_type_name(spec["typeName"]):
            errors.append(f"{q}: typeName must be a C# type name")
        if "optional" in spec and (t != "ref" or type(spec["optional"]) is not bool):
            errors.append(f"{q}: optional is a boolean on a ref")
        if t != "list" and set(spec) & {"lengthOffset", "fixedLength", "lengthField"}:
            errors.append(f"{q}: length keys belong on a list")
        if list_path and "default" in spec:
            errors.append(f"{q}: a list element has no default")
        ro = bool(spec.get("readOnly", read_only))
        # Walk::ops distinguishes an omitted read-only operation from an explicit JSON null.
        if ro and t != "struct" and "ops" in spec and spec["ops"] is None:
            errors.append(f"{q}: a read-only field omits ops or sets it to none")
        if t == "struct":
            for k in ("ops", "default"):
                if k in spec:
                    errors.append(f"{q}: a struct has no {k} (its fields have)")
            sub = spec.get("fields")
            if isinstance(sub, dict) and sub:
                walk_declared(dreg, sub, path + ".", a, list_path, ro, errors, targets, warnings)
            else:
                errors.append(f"{q}: fields must be a non-empty object")
            continue
        if "joinedClient" not in spec:
            errors.append(f"{q}: joinedClient is missing (when a joined client consumes it: every field of Kiln's own)")
        if t == "list":
            if list_path:
                errors.append(f"{q}: a list inside a list's elements is not supported")
                continue
            of = spec.get("of")
            if not isinstance(of, dict) or of.get("type") not in DECLARED_TYPES or of.get("type") == "list":
                errors.append(f"{q}: a list needs \"of\" (its element, not a list)")
                continue
            ops = rg.check_ops(q, spec, "list", ro, errors)
            if of["type"] != "struct":
                rg.check_scalar(q + "[]", of, errors, targets, declared=True)
            _declared_list(q, spec, of, ops, ro, errors, warnings)
            enum = of.get("typeName", "") if of["type"] == "enum" else ""
            dreg.rows.append(rg.Row(dreg.name, path, "list", a, ops, ro, dict(spec), element=of["type"], enum_type=enum))
            if of["type"] == "struct":
                sub = of.get("fields")
                if isinstance(sub, dict) and sub:
                    walk_declared(dreg, sub, path + "[].", a, path, ro, errors, targets, warnings)
                else:
                    errors.append(f"{q}[]: fields must be a non-empty object")
            continue
        ops = rg.check_ops(q, spec, t, ro, errors)
        rg.check_scalar(q, spec, errors, targets, declared=True)
        enum = spec.get("typeName", "") if t in ("enum", "flags") else ""
        dreg.rows.append(rg.Row(dreg.name, path, t, a, ops, ro, dict(spec), list_path=list_path, enum_type=enum))


def declared_transition(model, lock, v2):
    """(refusals, pending) of Kiln's declared registries. Format 1 does not record them, so a stable one needs format 2;
    format 2 holds them to the same rules as the registries (no ids, no migration file)."""
    refuse, pending = [], []
    if not v2:
        for name, d in sorted(model.declared.items()):
            if d.stability == "stable":
                refuse.append(f"{name}: a stable declared registry is recorded by ids.lock.json format 2 (the stable rules): "
                              f"run tools/registrygen/registrygen.py lock --format 2 first")
        return refuse, pending
    recorded = lock.get("declared") or {}
    for name in sorted(recorded):
        if name not in model.declared:
            refuse.append(f"{name}: in ids.lock.json but no {DECLARED_DIR}/ file: a declared registry is never removed")
    for name, d in sorted(model.declared.items()):
        ld = recorded.get(name)
        if ld is None:
            pending.append(f"{name}: the declared registry is not in ids.lock.json (run tools/registrygen/registrygen.py lock)")
            pending += [f"{name}.{r.path}: not in ids.lock.json (run tools/registrygen/registrygen.py lock)" for r in d.rows]
            refuse += new_registry_errors(name, d.version, d.stability)
            continue
        was, ver = ld.get("version", "0.0.0"), d.version
        if rg.vtuple(ver) < rg.vtuple(was):
            refuse.append(f"{name}: version {ver} is below the published {was}")
            continue
        refuse += stability_errors(name, ld, ver, d.stability)
        stable = d.stability == "stable" or ld.get("stability") == "stable"
        freeze = is_freeze_step(was, ver)
        step = rg.is_breaking_step(was, ver) and not freeze
        if step and stable:
            refuse.append(f"{name}: a stable registry takes no breaking step ({was} -> {ver}): a change that needs one is a "
                          f"new registry")
        fields, retired = ld.get("fields") or {}, ld.get("retired") or {}
        changed, own = False, []

        def judge(q, add, brk):
            nonlocal changed
            if brk and (stable or freeze):
                refuse.append(breaking_refusal(q, brk, freeze, stable))
            elif brk and not step:
                refuse.append(f"{q}: {'; '.join(brk)} is a breaking change: it needs version {rg.next_breaking(was)} "
                              f"(now {ver})")
            if add or brk:
                changed = True
                own.append(f"{q}: changed ({'; '.join(add + brk)}): run tools/registrygen/registrygen.py lock")
        for r in d.rows:
            q = f"{name}.{r.path}"
            if r.path in retired:
                refuse.append(f"{q}: the name was retired in {retired[r.path].get('retiredIn')} and is never reused")
            elif r.path not in fields:
                changed = True
                own.append(f"{q}: not in ids.lock.json (run tools/registrygen/registrygen.py lock)")
            else:
                current = declared_field_contract(r)
                add, brk = field_change(fields[r.path], current)
                judge(q, add, brk)
                if not (add or brk) and fields[r.path] != current:
                    own.append(f"{q}: refresh the field contract in ids.lock.json (run tools/registrygen/registrygen.py lock)")
        judge(name, *registry_change(ld.get("contract") or {}, declared_contract(d)))
        now = {r.path for r in d.rows}
        for path in sorted(fields):
            if path not in now:
                refuse.append(f"{name}.{path}: in ids.lock.json but not in the schema: " +
                              ("a stable registry keeps every field" if stable else
                               f"removed without being retired (only in a breaking step: registrygen.py retire {name}.{path} "
                               f"{rg.next_breaking(was) if not step else ver})"))
        pending += own
        if changed and ver == was:
            refuse.append(f"{name}: the schema changed without a version bump (now {ver})")
        elif ver != was and not changed:
            pending.append(f"{name}: version {ver} is not recorded (run tools/registrygen/registrygen.py lock)")
    return refuse, pending


def record_declared(model, lock):
    out = lock.setdefault("declared", {})
    for name, d in model.declared.items():
        ld = out.get(name)
        if ld is None:
            ld = out[name] = {"version": d.version, "since": d.version, "history": [{"version": d.version}],
                              "fields": {}, "retired": {}}
        ld.setdefault("retired", {})
        ld["fields"] = {r.path: declared_field_contract(r) for r in d.rows}
        if d.version != ld["version"]:
            ld["history"].append(history_entry(ld["version"], d.version))
            ld["version"] = d.version
        record_stability(ld, d.stability)
        ld["contract"] = declared_contract(d)


def retire_declared(lock, qualified, version):
    name, _, path = qualified.partition(".")
    ld = (lock.get("declared") or {}).get(name)
    if ld is None or path not in (ld.get("fields") or {}):
        raise rg.LockError(f"{qualified}: not a published field of a declared registry")
    if ld.get("stability") == "stable":
        raise rg.LockError(f"{qualified}: {name} is stable: a stable registry keeps every field")
    was = ld.get("version", "0.0.0")
    history = ld.get("history") or [{"version": was}]
    same_step = version == was and history[-1].get("breaking") and history[-1]["version"] == version
    if not ((rg.is_breaking_step(was, version) and not is_freeze_step(was, version)) or same_step):
        raise rg.LockError(f"{qualified}: a field is retired only in a breaking step: version {rg.next_breaking(was)}, "
                           f"not {version}")
    ld["fields"].pop(path)
    ld.setdefault("retired", {})[path] = {"retiredIn": version}


# ---------------------------------------------------------------- the lock: record, upgrade, write, integrity

def record(model, lock):
    """Format 2's own records, after the format-1 part of `lock` is current: stability, contract, actions, declared."""
    regs = lock["registries"]
    for name, reg in model.registries.items():
        lr = regs[name]
        record_stability(lr, reg.doc.get("stability"))
        lr["contract"] = registry_contract(reg)
        if reg.instance:
            lr["actions"] = action_contracts(reg)
        else:
            lr.pop("actions", None)
    record_declared(model, lock)
    return lock


def upgrade(model, lock):
    """A copy of a current format-1 lock in format 2: every record kept, the format-2 records added."""
    new = copy.deepcopy(lock)
    new["format"] = FORMAT
    for name, reg in model.registries.items():
        lr = new["registries"][name]
        for r in reg.rows:
            # Format 1 intentionally left shared joinedClient values out of older records. Rebuild the
            # complete contract in writer order, including the effective inherited timing, on conversion.
            f = lr["fields"][r.path]
            lr["fields"][r.path] = {"id": f["id"], "since": f["since"], **field_contract(r, reg)}
    return record(model, new)


def lock_document(lock, regs):
    """The format-2 file: registries (format 1's keys as they are, then REGISTRY_ORDER), retiredRegistries, declared."""
    out_regs = {}
    for name, lr in regs.items():
        e = {k: v for k, v in lr.items() if k not in REGISTRY_ORDER}
        e.update((k, lr[k]) for k in REGISTRY_ORDER if k in lr)
        out_regs[name] = e
    declared = {}
    for name in sorted(lock.get("declared") or {}):
        ld = lock["declared"][name]
        e = {k: ld[k] for k in DECLARED_ORDER if k in ld}
        e.update((k, v) for k, v in ld.items() if k not in DECLARED_ORDER)
        e["fields"] = dict(sorted((e.get("fields") or {}).items()))
        e["retired"] = dict(sorted((e.get("retired") or {}).items()))
        declared[name] = e
    return {"format": FORMAT, "doc": LOCK_DOC, "registries": out_regs,
            "retiredRegistries": lock.get("retiredRegistries", {}), "declared": declared}


def _entry_integrity(name, e, ids, pending=None, *, v2=True):
    errs = []
    if not isinstance(e, dict):
        return [f"{name}: a lock entry is an object"]
    ver, history = e.get("version"), e.get("history")
    if not semver(ver):
        return [f"{name}: version {ver!r} is not <major>.<minor>.<patch>"]
    if not isinstance(history, list) or not history or not all(isinstance(h, dict) and semver(h.get("version"))
                                                               for h in history):
        return [f"{name}: history is a list of {{\"version\": <major>.<minor>.<patch>, ...}}"]
    for h in history:
        if set(h) - HISTORY_KEYS:
            errs.append(f"{name}: a history entry takes {', '.join(sorted(HISTORY_KEYS))} only ({h})")
        if any(type(h[k]) is not bool for k in ("breaking", "freeze") if k in h):
            errs.append(f"{name}: breaking and freeze flags are booleans")
    vs = [h["version"] for h in history]
    if any(rg.vtuple(a) >= rg.vtuple(b) for a, b in zip(vs, vs[1:])):
        errs.append(f"{name}: the history {vs} is not in ascending order")
    if vs[-1] != ver:
        errs.append(f"{name}: the history ends at {vs[-1]}, the version is {ver}")
    if e.get("since") != vs[0]:
        errs.append(f"{name}: since {e.get('since')} is not the history's first version {vs[0]}")
    if history[0].get("breaking") or history[0].get("freeze"):
        errs.append(f"{name}: the history's first version is no step")
    for a, b in zip(history, history[1:]):
        fz, br = v2 and is_freeze_step(a["version"], b["version"]), rg.is_breaking_step(a["version"], b["version"])
        if bool(b.get("freeze")) != fz or (fz and b["version"] != FREEZE_TO):
            errs.append(f"{name}: {a['version']} -> {b['version']}: freeze marks the step 0.x -> {FREEZE_TO}, and only it")
        if bool(b.get("breaking")) != (br and not fz):
            errs.append(f"{name}: {a['version']} -> {b['version']}: breaking marks a breaking step (0.<minor> or <major>), "
                        f"and only it")
    stab, frozen = e.get("stability"), e.get("frozen")
    if v2 and stab not in STABILITY:
        errs.append(f"{name}: stability is experimental or stable")
    if stab == "stable":
        if frozen not in vs:
            errs.append(f"{name}: frozen ({frozen}) names the history's version at which it went stable")
        else:
            later = history[vs.index(frozen) + 1:]
            if any(major(v) >= 1 for v in vs[:vs.index(frozen)]):
                errs.append(f"{name}: frozen {frozen} is later than the first stable major version")
            if any(h.get("breaking") for h in later):
                errs.append(f"{name}: a breaking step after it went stable at {frozen}")
    elif frozen is not None:
        errs.append(f"{name}: frozen is a stable registry's")
    if v2 and stab != "stable" and (any(h.get("freeze") for h in history) or major(ver) >= 1):
        errs.append(f"{name}: a registry past the freeze step (1.x) is stable")
    breaking = {h["version"] for h in history if h.get("breaking")}
    # retire writes the tombstone before lock records the next history step. Accept it only while the
    # schema is actually taking that experimental step. Published locks have no pending transitions.
    if pending and pending.doc.get("stability") == "experimental" and (not v2 or major(pending.version) == 0) \
            and rg.is_breaking_step(ver, pending.version):
        breaking.add(pending.version)
    seen = {}
    for part in ("fields", "retired"):
        block = e.get(part)
        if not isinstance(block, dict):
            errs.append(f"{name}: {part} is an object")
            continue
        for p, f in block.items():
            if not isinstance(f, dict):
                errs.append(f"{name}.{p}: a lock record is an object")
                continue
            if ids:
                fid = f.get("id")
                if type(fid) is not int or not 1 <= fid <= 0xffff:
                    errs.append(f"{name}.{p}: id {fid!r} must fit the low 16 bits of a field id (1..65535)")
                elif fid in seen:
                    errs.append(f"{name}.{p}: id {fid} is {name}.{seen[fid]}'s too: ids are never shared")
                else:
                    seen[fid] = p
                if f.get("since") not in vs:
                    errs.append(f"{name}.{p}: since {f.get('since')} is not a version of the history")
            elif "id" in f:
                errs.append(f"{name}.{p}: a declared registry's field has no id in ids.lock.json (its ids are given at "
                            f"run time)")
            if part == "retired":
                r = f.get("retiredIn")
                if not semver(r) or r not in breaking:
                    errs.append(f"{name}.{p}: retiredIn {r!r} is not a breaking step of the history")
                elif frozen in vs and rg.vtuple(r) > rg.vtuple(frozen):
                    errs.append(f"{name}.{p}: retired in {r}, after it went stable at {frozen}")
                elif ids and rg.vtuple(f.get("since")) >= rg.vtuple(r):
                    errs.append(f"{name}.{p}: retiredIn {r} must be after since {f.get('since')}")
    return errs


def integrity_errors(lock, model=None):
    """What both locks must hold on their own: ids whole, unique and never shared, each history in
    order and marked right (breaking steps, the one freeze step), stability with its frozen version, no breaking step or
    retired field after it, no id in a declared registry."""
    errs = []
    v2 = lock.get("format", 1) == FORMAT
    regs = lock.get("registries")
    if not isinstance(regs, dict):
        return ["ids.lock.json: registries is an object"]
    # Format 1 takes stability and declared contracts from schemas alone. A mixed lock
    # could otherwise shadow those records during a comparison or conversion.
    if not v2 and "declared" in lock:
        errs.append("ids.lock.json: the declared section requires format 2")
    seen = {}
    for part in ("registries", "retiredRegistries"):
        block = lock.get(part, {})
        if not isinstance(block, dict):
            errs.append(f"ids.lock.json: {part} is an object")
            continue
        for name, lr in block.items():
            rid = lr.get("id") if isinstance(lr, dict) else None
            if type(rid) is not int or not 1 <= rid <= 0xffff:
                errs.append(f"{name}: registry id {rid!r} must fit the high 16 bits of a field id (1..65535)")
            elif rid in seen:
                errs.append(f"{name}: registry id {rid} is {seen[rid]}'s too: ids are never shared")
            else:
                seen[rid] = name
    for name, lr in regs.items():
        reg = model.registries.get(name) if model else None
        errs += _entry_integrity(name, lr, True, reg, v2=v2)
        if not v2:
            if isinstance(lr, dict) and any(k in lr for k in REGISTRY_ORDER):
                errs.append(f"{name}: stability, frozen, contract and actions require format 2")
            if isinstance(lr, dict) and reg and lr.get("version") == reg.version and \
                    lr.get("kind", "definitions") != reg.doc.get("kind", "definitions"):
                errs.append(f"{name}: registry kind must agree with the schema")
            continue
        if isinstance(lr, dict) and not isinstance(lr.get("contract"), dict):
            errs.append(f"{name}: format 2 records every registry's contract (registrygen.py lock --format 2 writes it)")
        elif isinstance(lr, dict) and lr.get("kind", "definitions") != lr["contract"].get("kind"):
            errs.append(f"{name}: registry kind must agree with the recorded contract")
    if not v2:
        return errs
    declared = lock.get("declared", {})
    if not isinstance(declared, dict):
        return errs + ["ids.lock.json: declared is an object"]
    for name, ld in declared.items():
        if not name.startswith("kiln:"):
            errs.append(f"{name}: a declared registry of Kiln's is named kiln:<name>")
        if isinstance(ld, dict) and "id" in ld:
            errs.append(f"{name}: a declared registry has no id in ids.lock.json (its ids are given at run time)")
        errs += _entry_integrity(name, ld, False, model.declared.get(name) if model else None)
        if isinstance(ld, dict) and not isinstance(ld.get("contract"), dict):
            errs.append(f"{name}: format 2 records every declared registry's contract")
    return errs


# ---------------------------------------------------------------- the published baseline

@dataclass
class Baseline:
    """A release's ids.lock.json and registry schemas (the published record a tree is held to)."""
    label: str
    lock: dict
    schemas: dict
    declared: dict
    migrations: dict
    _regs: dict = dc_field(default_factory=dict)
    _declared: dict = dc_field(default_factory=dict)
    tagged_head: "Baseline | None" = None
    missing_predecessor: bool = False

    @property
    def v2(self):
        return self.lock.get("format", 1) >= 2

    def registry(self, name):
        """The baseline schema as a walked rg.Registry (rows with their contracts), or None."""
        if name not in self._regs:
            doc = self.schemas.get(name)
            reg = None
            if isinstance(doc, dict):
                reg = rg.Registry(name, f"{name}.json", doc)
                errors = rg.check_schema(reg, set(self.schemas) | set(rg.LATER_REGISTRIES))
                errors += rg.check_lengths({name: reg})
                if errors:
                    raise rg.LockError(f"baseline {self.label}: {errors[0]}")
            self._regs[name] = reg
        return self._regs[name]

    def stability(self, name):
        lr = self.lock.get("registries", {}).get(name, {})
        if "stability" in lr:
            return lr["stability"]
        return (self.schemas.get(name) or {}).get("stability", "experimental")


def release_tags(root):
    """CI has a checkout but no proposed release version. Use API history's release names and order
    over strict ancestors. Release preflight supplies its own verified export and never comes here."""
    if not (Path(root) / ".git").exists():
        return None, None  # an export can be inside a different repository
    import apihistory
    try:
        tags = apihistory.release_tags(str(root))
        if not tags:
            return None, None
        heads = apihistory.release_tags(str(root), points_at="HEAD")
        ancestors = set(apihistory.git(str(root), "tag", "--merged", "HEAD", "-l", "v*").split())
        ancestors.difference_update(tag for tag, _ in heads)
        previous = next((tag for tag, _ in reversed(tags) if tag in ancestors), None)
        if not heads:
            return previous, None
        dirty = subprocess.run(["git", "-C", str(root), "diff", "--quiet", "--no-ext-diff", "HEAD", "--", rg.SCHEMA_DIR],
                               capture_output=True, timeout=30)
        head = heads[-1][0] if dirty.returncode == 1 else None
    except (OSError, subprocess.TimeoutExpired, apihistory.HistoryError):
        return None, None
    return previous, head


class _ExportedApi:
    """Give the API gate the files in an offline export, without asking Git about an enclosing checkout."""
    def __init__(self, tree):
        self.root = Path(tree.repo)
        self.label = tree.repo
        self.read = tree.read

    def files(self):
        return [p.relative_to(self.root).as_posix() for p in (self.root / "managed").rglob("*") if p.is_file()]


def stable_api(root):
    """A hand-reverted schema directory must not also turn off the check on a 1.x build."""
    version = Path(root) / "VERSION"
    if version.is_file() and major(version.read_text(encoding="utf-8").strip().split("-")[0]) >= 1:
        return True
    import apigate
    tree = apigate.WorkTree(str(root))
    if not (Path(root) / ".git").exists() or not shutil.which("git"):
        tree = _ExportedApi(tree)
    return apigate.rule_for(tree).stable


def checked_baseline(model, lock, ref=None, directory=None, *, ci=False):
    """Require an independent predecessor for the converted tree and for any 1.x candidate, even without Git."""
    root = Path(model.root)
    v2 = lock.get("format") == FORMAT
    if not v2 and stable_api(root):
        raise rg.LockError("the 1.x API requires ids.lock.json format 2 and a release baseline")
    required = v2 or any(major(r.version) >= 1 for regs in (model.registries, model.declared) for r in regs.values())
    if ref is None and directory is None:
        if not ci and not required:
            return None
        ref = os.environ.get("KILN_REGISTRY_BASELINE")
        directory = os.environ.get("KILN_REGISTRY_BASELINE_DIR")
        if ref and directory:
            raise rg.LockError("choose one registry baseline, a git ref or an exported directory")
        if ref is None and not directory:
            previous, head = release_tags(root)
            if previous or head:
                base = baseline_from_git(root, f"refs/tags/{previous or head}")
                # Compare dirty edits with HEAD for diagnostics, but never let a second edit
                # make the candidate tag the sole evidence for the changes committed in it.
                base.missing_predecessor = required and not previous
                if previous and head:
                    # A dirty guide or a reformatted lock must not mask changes committed in the candidate tag.
                    base.tagged_head = baseline_from_git(root, f"refs/tags/{head}")
                return base
        if not required and not ref and not directory:
            return None  # unchanged policy for offline 0.x jobs on the legacy lock
    if directory:
        if (Path(directory) / rg.LOCK).resolve() == (root / rg.LOCK).resolve():
            raise rg.LockError("the registry baseline directory must be a separate previous release tree")
        return baseline_from_dir(directory)
    if not ref:
        raise rg.LockError("missing registry baseline: fetch previous release tags, supply --baseline REF, "
                           "or use --baseline-dir ROOT (KILN_REGISTRY_BASELINE_DIR) for an offline export")
    return baseline_from_git(root, ref, previous=required or ci)


def matches_record(recorded, expected, v2, function):
    """Use the same sparse format-1 rules for current locks and exported predecessors."""
    if recorded == expected:
        return True
    if v2:
        return False
    expected = expected.copy()
    if "joinedClient" not in recorded and "side" not in recorded:
        # The old writer omitted timings on default-side fields, including localOnly assets.
        expected.pop("joinedClient", None)
    if function and not any(k in recorded for k in rg.FUNCTION_SIGNATURE_KEYS):
        for k in rg.FUNCTION_SIGNATURE_KEYS:  # pre-0.1.8 signatures are in the schema only
            expected.pop(k)
    return recorded == expected


def _check_baseline_contract(base, reg, lr):
    """A partial lock alongside a complete schema must not erase published promises."""
    name = reg.name
    fields = lr["fields"]
    none_meant = not isinstance(reg, Declared) and rg.texts_alone(reg)
    if (not (fields or none_meant) or len(reg.rows) != len(fields) or set(fields) != {r.path for r in reg.rows}
            or lr["version"] != reg.version):
        raise rg.LockError(f"baseline {base.label}: {name} fields or version disagree with {rg.LOCK}")
    if isinstance(reg, Declared):
        expected = {r.path: declared_field_contract(r) for r in reg.rows}
        if fields != expected or lr["contract"] != declared_contract(reg) or lr["stability"] != reg.stability:
            raise rg.LockError(f"baseline {base.label}: {name} declared contract disagrees with {rg.LOCK}")
        return
    if reg.doc.get("stability") not in STABILITY or lr.get("kind", "definitions") != reg.doc.get("kind", "definitions"):
        raise rg.LockError(f"baseline {base.label}: invalid kind or stability for {name}")
    if base.v2 and (lr["stability"] != reg.doc["stability"] or lr["contract"] != registry_contract(reg)
                    or any(actions_change(lr.get("actions", {}), action_contracts(reg)))):
        raise rg.LockError(f"baseline {base.label}: {name} contract or actions disagree with {rg.LOCK}")
    for row in reg.rows:
        if error := rg.stable_id_error(base.lock, row):
            raise rg.LockError(f"baseline {base.label}: {error}")
        expected = field_contract(row, reg) if base.v2 else rg.contract(row)
        recorded = fields[row.path]
        if base.v2:
            keys = FUNCTION_KEYS if reg.function else FIELD_KEYS
        else:
            keys = rg.FUNCTION_CONTRACT_KEYS if reg.function else rg.CONTRACT_KEYS
        if not matches_record({k: v for k, v in recorded.items() if k in keys}, expected, base.v2, reg.function):
            raise rg.LockError(f"baseline {base.label}: {row.qualified} contract disagrees with {rg.LOCK}")


def baseline_from_files(label, files):
    """Read published schemas and the migrations named by their lock. A partial export cannot prove compatibility."""
    if rg.LOCK not in files:
        raise rg.LockError(f"baseline {label}: no {rg.LOCK}")
    try:
        lock = json.loads(files[rg.LOCK])
        if not isinstance(lock, dict) or type(lock.get("format")) is not int or lock["format"] not in (1, 2) \
                or not isinstance(lock.get("registries"), dict) \
                or not lock["registries"]:
            raise rg.LockError(f"baseline {label}: expected a nonempty format 1 or 2 {rg.LOCK}")
        schemas, declared, migrations = {}, {}, {}
        for rel, text in sorted(files.items()):
            p = PurePosixPath(rel)
            if p.suffix != ".json" or rel == rg.LOCK:
                continue
            if str(p.parent) == rg.SCHEMA_DIR:
                schemas[p.stem] = json.loads(text)
            elif str(p.parent) == DECLARED_DIR:
                declared["kiln:" + p.stem] = json.loads(text)
        if set(schemas) != set(lock["registries"]):
            raise rg.LockError(f"baseline {label}: schemas disagree with {rg.LOCK}: "
                               f"{sorted(set(schemas) ^ set(lock['registries']))}")
        errors = integrity_errors(lock)
        if errors:
            raise rg.LockError(f"baseline {label}: {errors[0]}")
        if lock["format"] == 2 and set(declared) != set(lock.get("declared", {})):
            raise rg.LockError(f"baseline {label}: declared schemas disagree with {rg.LOCK}")
        base = Baseline(label, lock, schemas, declared, migrations)
        targets = _DeclaredTargets((n for n, d in schemas.items() if d.get("kind", "definitions") == "definitions"), declared)
        for name, doc in {**schemas, **declared}.items():
            if not isinstance(doc, dict) or doc.get("registry") != name or not semver(doc.get("version")):
                raise rg.LockError(f"baseline {label}: invalid schema for {name}")
            if name in declared:
                d = parse_declared(doc, name, name, errors, targets, text=files[f"{DECLARED_DIR}/{name[5:]}.json"])
                if errors:
                    raise rg.LockError(f"baseline {label}: {errors[0]}")
                base._declared[name] = d
                if base.v2:
                    _check_baseline_contract(base, d, lock["declared"][name])
                continue
            lr = lock["registries"][name]
            _check_baseline_contract(base, base.registry(name), lr)
            hist = lr["history"]
            for a, b in zip(hist, hist[1:]):
                if b.get("breaking"):
                    frm, to = a["version"], b["version"]
                    rel = rg.migration_path(name, frm, to)
                    if rel not in files:
                        raise rg.LockError(f"baseline {label}: missing {rel}")
                    m = json.loads(files[rel])
                    errors = rg.check_migration(m, name, frm, to, *rg.migration_names(lr, frm, to))
                    if errors:
                        raise rg.LockError(f"baseline {label}: {errors[0]}")
                    migrations[rel] = m
    except ValueError as e:
        raise rg.LockError(f"baseline {label}: not JSON ({e})")
    except (TypeError, KeyError, AttributeError) as e:
        raise rg.LockError(f"baseline {label}: incomplete registry data ({e})")
    return base


def baseline_from_dir(root):
    root = Path(root)
    files = {}
    for folder in (rg.SCHEMA_DIR, DECLARED_DIR, rg.MIGRATIONS_DIR):
        for p in (root / folder).glob("*.json"):
            if p.is_file():
                files[p.relative_to(root).as_posix()] = p.read_text(encoding="utf-8")
    return baseline_from_files(str(root), files)


def baseline_from_git(root, ref, *, previous=False):
    """The baseline at a git commit (a release tag): git ls-tree + cat-file, nothing checked out."""
    import apihistory
    import release_guard
    try:
        sha = release_guard.commit_of(root, ref)
        if not sha:
            raise rg.LockError(f"baseline {ref}: not a commit of this repository (fetch the release tags, or give the "
                               "release's tree with --baseline-dir)")
        if previous and (sha == release_guard.commit_of(root, "HEAD") or "-beta." in ref):
            raise rg.LockError(f"baseline {ref}: use a previous release, excluding HEAD and beta tags")
        listing = apihistory.git(str(root), "ls-tree", "-r", "-z", sha, "--", rg.SCHEMA_DIR, binary=True)
        paths = {}
        for item in listing.split(b"\0"):
            if item:
                meta, path = item.split(b"\t", 1)
                p = PurePosixPath(path.decode())
                if p.suffix == ".json" and str(p.parent) in (rg.SCHEMA_DIR, DECLARED_DIR, rg.MIGRATIONS_DIR):
                    paths[str(p)] = meta.split()[2].decode()
        blobs = apihistory.Blobs(str(root))
        blobs.prefetch(paths.values())
        files = {path: blobs.get(blob) for path, blob in paths.items()}
    except (OSError, apihistory.HistoryError, ValueError) as e:
        raise rg.LockError(f"baseline {ref}: git failed ({e})") from e
    return baseline_from_files(f"{ref} ({sha[:10]})", files)


def _versions(history):
    return [h.get("version") for h in history]


def _freeze_errors(name, old_stable, old, current, label):
    if old_stable:
        if old.get("frozen") and current.get("frozen") != old["frozen"]:
            return [f"{name}: frozen at {old['frozen']} in {label}, {current.get('frozen')} now"]
        frozen = current.get("frozen")
        if not old.get("frozen") and frozen and (major(frozen) != 0 or rg.vtuple(frozen) < rg.vtuple(old["version"])):
            return [f"{name}: stable at {old['version']} in {label}, frozen must record the 0.x conversion version"]
    elif current.get("stability") == "stable" and (current.get("frozen") != FREEZE_TO or
            not any(h.get("freeze") and h.get("version") == FREEZE_TO for h in current.get("history", []))):
        return [f"{name}: experimental in {label}, stable now without the freeze step to {FREEZE_TO}"]
    return []


def baseline_errors(model, lock, base):
    """What the tree (its schemas, `model`, and its lock) does to the published baseline `base`."""
    errs = []
    label = base.label
    if base.missing_predecessor:
        errs.append("missing registry baseline: the only tag is HEAD, supply the previous release ref or export")
    if base.tagged_head is not None:
        errs += [f"also checked {base.tagged_head.label}: {e}" for e in baseline_errors(model, lock, base.tagged_head)]
    if base.v2 and lock.get("format") != FORMAT:
        errs.append(f"ids.lock.json: cannot downgrade the published format {FORMAT} lock")
    stable = stable_api(model.root)
    if stable or (Path(model.root) / "managed/Kiln.Api/Mods.cs").is_file():
        for names, schemas, folder in ((LEGACY_NATIVE, base.schemas, rg.SCHEMA_DIR),
                                       (LEGACY_DECLARED, base.declared, DECLARED_DIR)):
            for name in sorted(names - schemas.keys()):
                errs.append(f"{name}: missing from format {base.lock['format']} baseline {label}, supply the complete {folder} tree")
    if stable:
        registries = {**model.registries, **model.declared}
        for name in sorted((LEGACY_NATIVE | LEGACY_DECLARED) & registries.keys()):
            reg = registries[name]
            if major(reg.version) < 1 or reg.doc.get("stability") != "stable":
                errs.append(f"{name}: the 1.x API requires graduation to stable {FREEZE_TO} (now {reg.version})")
    for rel, old in base.migrations.items():
        try:
            m = json.loads((Path(model.root) / rel).read_text(encoding="utf-8"))
        except (OSError, ValueError):
            m = None
        if not isinstance(m, dict) or any(m.get(k) != old[k] for k in ("registry", "from", "to", "ids", "fields")):
            errs.append(f"{rel}: a published migration must keep its original renames")
    old_regs = base.lock.get("registries") or {}
    old_gone = base.lock.get("retiredRegistries") or {}
    cur_regs, cur_gone = lock.get("registries") or {}, lock.get("retiredRegistries") or {}
    old_ids = {lr.get("id"): n for n, lr in old_regs.items()} | {r.get("id"): n for n, r in old_gone.items()}
    for name, r in sorted(old_gone.items()):
        if cur_gone.get(name) != r:
            errs.append(f"{name}: retired in {label} with id {r.get('id')}: kept as it is")
    for name, olr in sorted(old_regs.items()):
        clr = cur_regs.get(name)
        if clr is None:
            errs.append(f"{name}: published in {label} with registry id {olr.get('id')}, no longer in ids.lock.json: a "
                        f"registry is never removed")
            continue
        if clr.get("id") != olr.get("id"):
            errs.append(f"{name}: registry id {olr.get('id')} in {label}, {clr.get('id')} now: ids never change")
        errs += _compare_registry(name, olr, clr, model.registries.get(name), base)
    for name, clr in sorted(cur_regs.items()):
        if name not in old_regs and name not in old_gone and clr.get("id") in old_ids:
            errs.append(f"{name}: takes registry id {clr.get('id')}, published in {label} for {old_ids[clr.get('id')]}: "
                        f"ids are never reused")
    errs += _compare_declared(model, lock, base)
    return errs


def _publication_errors(name, old_version, old_fields, old_retired, current, label):
    """New names and new tombstones must postdate the previous release, even after multiple steps."""
    errs = []
    for part in ("fields", "retired"):
        for path, f in current.get(part, {}).items():
            if path in old_retired:
                continue
            if part == "retired" and not rg.is_breaking_step(old_version, f.get("retiredIn")):
                errs.append(f"{name}.{path}: retiredIn {f.get('retiredIn')} needs a breaking step after {old_version} in {label}")
            if path not in old_fields and "since" in f and rg.vtuple(f["since"]) <= rg.vtuple(old_version):
                errs.append(f"{name}.{path}: since {f['since']} but absent at {old_version} in {label}")
    return errs


def _compare_registry(name, olr, clr, reg, base):
    errs, label = [], base.label
    o_hist = olr.get("history") or [{"version": olr.get("version")}]
    c_hist = clr.get("history") or []
    prefix = c_hist[:len(o_hist)] == o_hist
    if not prefix:
        errs.append(f"{name}: the history {_versions(o_hist)} published in {label} is now {_versions(c_hist)}: a history "
                    f"only grows")
    if clr.get("since") != olr.get("since"):
        errs.append(f"{name}: since {olr.get('since')} in {label}, {clr.get('since')} now")
    o_ver = olr.get("version", "0.0.0")
    c_ver = reg.version if reg is not None else clr.get("version", "0.0.0")
    if rg.vtuple(c_ver) < rg.vtuple(o_ver):
        errs.append(f"{name}: version {c_ver} is below {o_ver}, published in {label}")
    o_stable = base.stability(name) == "stable"
    errs += _freeze_errors(name, o_stable, olr, clr, label)
    if o_stable and reg is not None and reg.doc.get("stability") != "stable":
        errs.append(f"{name}: stable in {label}: a stable registry stays stable")
    steps = c_hist[len(o_hist):] if prefix else c_hist
    lock_ver = clr.get("version", o_ver)
    pending_break = rg.is_breaking_step(lock_ver, c_ver) and not is_freeze_step(lock_ver, c_ver)
    took_break = any(h.get("breaking") for h in steps) or pending_break
    if o_stable and took_break:
        errs.append(f"{name}: stable in {label}: a breaking step since ({_versions(steps) or c_ver}) is refused, migration "
                    f"or not")
    broke = took_break and not o_stable
    o_fields, o_retired = olr.get("fields") or {}, olr.get("retired") or {}
    errs += _publication_errors(name, o_ver, o_fields, o_retired, clr, label)
    c_fields, c_retired = clr.get("fields") or {}, clr.get("retired") or {}
    rows = {r.path: r for r in reg.rows} if reg is not None else {}
    # The export has already been checked against its schemas. Use those same rows for details
    # missing from format 1, including inherited joinedClient and pre-0.1.8 function signatures.
    oreg = base.registry(name)
    prior = {r.path: field_contract(r, oreg) for r in oreg.rows} if not base.v2 else o_fields
    changed = set(rows) != set(o_fields)
    used = {f.get("id"): p for p, f in list(o_fields.items()) + list(o_retired.items())}
    for path, of in sorted(o_fields.items()):
        q = f"{name}.{path}"
        if path in c_fields:
            cf = c_fields[path]
            if cf.get("id") != of.get("id"):
                errs.append(f"{q}: field id {of.get('id')} in {label}, {cf.get('id')} now: ids never change")
            if cf.get("since") != of.get("since"):
                errs.append(f"{q}: since {of.get('since')} in {label}, {cf.get('since')} now")
            row = rows.get(path)
            if row is not None:
                add, brk = field_change(prior[path], field_contract(row, reg))
                changed |= bool(add or brk)
                if brk and not broke:
                    errs.append(f"{q}: {'; '.join(brk)} since {label}: " +
                                ("a stable registry takes no breaking change" if o_stable else
                                 "a breaking change needs a breaking step (0.<minor>, with its migration)"))
        elif path in c_retired:
            if c_retired[path].get("since") != of.get("since"):
                errs.append(f"{q}: retirement changed since {of.get('since')}")
            if c_retired[path].get("id") != of.get("id"):
                errs.append(f"{q}: field id {of.get('id')} in {label}, retired as {c_retired[path].get('id')}: ids never "
                            f"change")
            if not broke:
                errs.append(f"{q}: retired since {label} without a breaking step of an experimental registry")
        else:
            errs.append(f"{q}: published in {label} with id {of.get('id')}, dropped from ids.lock.json without being retired")
    for path, orr in sorted(o_retired.items()):
        cr = c_retired.get(path)
        if cr != orr:
            errs.append(f"{name}.{path}: retired in {label} (id {orr.get('id')}, retiredIn {orr.get('retiredIn')}): kept as "
                        f"it is")
    for path, cf in sorted(c_fields.items()):
        if path not in o_fields and cf.get("id") in used:
            errs.append(f"{name}.{path}: takes field id {cf.get('id')}, published in {label} for {name}.{used[cf.get('id')]}: "
                        f"ids are never reused")
    if reg is not None:
        old_contract = olr.get("contract") if base.v2 else registry_contract(oreg)
        old_actions = olr.get("actions") if base.v2 else action_contracts(oreg)
        checks = []
        if isinstance(old_contract, dict):
            contract = registry_contract(reg)
            checks.append(registry_change(old_contract, contract, set(o_fields) | set(o_retired)))
            for alias, since in contract.get("aliasSince", {}).items():
                if alias not in old_contract.get("aliases", {}) and rg.vtuple(since) <= rg.vtuple(o_ver):
                    errs.append(f"{name}.{alias}: alias since {since} but absent at {o_ver} in {label}")
        if isinstance(old_actions, dict) and (old_actions or reg.instance):
            checks.append(actions_change(old_actions, action_contracts(reg)))
        for add, brk in checks:
            changed |= bool(add or brk)
            if brk and not broke:
                errs.append(f"{name}: {'; '.join(brk)} since {label}: " +
                            ("a stable registry takes no breaking change" if o_stable else
                             "a breaking change needs a breaking step (0.<minor>, with its migration)"))
    if changed and o_ver == c_ver and (base.v2 or o_stable):
        errs.append(f"{name}: changed since {label} without a version bump ({o_ver})")
    return errs


def _compare_declared(model, lock, base):
    errs, label = [], base.label
    old_lock = base.lock.get("declared") or {}
    cur_lock = lock.get("declared") or {}
    for name, odoc in sorted(base.declared.items()):
        d = model.declared.get(name)
        if d is None:
            errs.append(f"{name}: declared by Kiln in {label}, no {DECLARED_DIR}/ file now: a declared registry is never "
                        f"removed")
            continue
        old = old_lock.get(name)
        if old is not None:
            o_ver, o_stab = old.get("version", "0.0.0"), old.get("stability", "experimental")
            o_fields, o_retired, o_contract = old.get("fields") or {}, old.get("retired") or {}, old.get("contract") or {}
        else:
            odreg = base._declared[name]
            o_ver, o_stab = odoc.get("version", "0.0.0"), odoc.get("stability", "experimental")
            o_fields = {r.path: declared_field_contract(r) for r in odreg.rows}
            o_retired, o_contract = {}, declared_contract(odreg)
        if rg.vtuple(d.version) < rg.vtuple(o_ver):
            errs.append(f"{name}: version {d.version} is below {o_ver}, published in {label}")
        if o_stab == "stable" and d.stability != "stable":
            errs.append(f"{name}: stable in {label}: a stable registry stays stable")
        cl = cur_lock.get(name)
        if cl is not None:
            errs += _freeze_errors(name, o_stab == "stable", old or odoc, cl, label)
            errs += _publication_errors(name, o_ver, o_fields, o_retired, cl, label)
        if cl is not None and old is not None:
            oh, ch = old.get("history") or [], cl.get("history") or []
            if ch[:len(oh)] != oh:
                errs.append(f"{name}: the history {_versions(oh)} published in {label} is now {_versions(ch)}: a history "
                            f"only grows")
        # Format 1 published no declared history. Conversion may start on a new minor,
        # but a step from an older minor into the published line cannot excuse a break.
        versions = _versions(cl["history"]) if cl is not None else []
        took_break = any(rg.is_breaking_step(o_ver, v) and not is_freeze_step(o_ver, v)
                         for v in [*versions, d.version])
        if o_stab == "stable" and took_break:
            errs.append(f"{name}: stable in {label}: a breaking step since ({o_ver} -> {d.version}) is refused")
        broke = took_break and o_stab != "stable"
        rows = {r.path: r for r in d.rows}
        changed = set(rows) != set(o_fields)
        why = "a stable registry takes no breaking change" if o_stab == "stable" else \
            "a breaking change needs a breaking step (the next 0.<minor>)"
        for path, oc in sorted(o_fields.items()):
            q = f"{name}.{path}"
            if path in rows:
                add, brk = field_change(oc, declared_field_contract(rows[path]))
                changed |= bool(add or brk)
                if brk and not broke:
                    errs.append(f"{q}: {'; '.join(brk)} since {label}: {why}")
            elif broke and (cl is None or path in (cl.get("retired") or {})):
                continue
            else:
                errs.append(f"{q}: published in {label}, gone without being retired in a breaking step: {why}")
        for path in sorted(o_retired):
            if ((cl or {}).get("retired") or {}).get(path) != o_retired[path]:
                errs.append(f"{name}.{path}: retired in {label}: kept as it is")
        add, brk = registry_change(o_contract, declared_contract(d))
        if (changed or add or brk) and o_ver == d.version and (base.v2 or o_stab == "stable"):
            errs.append(f"{name}: changed since {label} without a version bump ({o_ver})")
        if brk and not broke:
            errs.append(f"{name}: {'; '.join(brk)} since {label}: {why}")
    return errs
