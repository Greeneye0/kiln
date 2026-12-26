#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""registrygen: Kiln's registry schemas (schema/registry/<registry>.json) -> the files made from them.

    registrygen.py [--root <repo>]               write every output (refused while a check below fails)
    registrygen.py [--root <repo>] --check       exit 1 when a schema is invalid, a name is not in ids.lock.json, or an
                                                 output differs from what the schemas give. Format 2 and 1.x require a
                                                 previous release baseline (auto-detected from tags, or supplied below)
    registrygen.py [--root <repo>] lock          add every new registry and field to schema/registry/ids.lock.json
                                                 (each gets the next id, never one used before; nothing is removed). The
                                                 lock keeps its format: format 1 stays format 1, byte for byte
    registrygen.py [--root <repo>] lock --format 2
                                                 the opt-in upgrade of a current format-1 lock to format 2 (freeze.py: each
                                                 registry's stability and own contract, Gate actions, Kiln's declared
                                                 registries; every id, version and history kept, no generated file changes)
    registrygen.py [--root <repo>] retire <registry>.<field> <version>
                                                 move a field that left its schema to the lock's "retired" list (never of a
                                                 stable registry; kiln:<name>.<field> for a declared one, format 2)
    registrygen.py [--root <repo>] --check --baseline <git ref> | --baseline-dir <root>
                                                 also hold the tree to a published release's lock and schemas (freeze.py:
                                                 ids, history, stability and contracts); a rewritten lock does not get round it

Outputs:
  native/services/content/registry/schema.g.h            the native descriptor: registries, field ids, types, ranges, applies
  managed/services/Kiln.Registry/Generated/<R>.gen.cs      the C# entry types of each registry (Kiln.Registry)
  managed/services/Kiln.Registry/Generated/RegistrySchema.gen.cs   the field catalog (Kiln.Registry.RegistrySchema)
  schema/registry-section.schema.json                    the data section's schema (content/*.json "registry")
  docs/kiln/modding/registries/<registry>.md             one page per registry: the reference made from the schema, then the
                                                         hand-written sections of schema/registry/<registry>.guide.md
  managed/Kiln.Analyzers/src/Kiln.Analyzers/RegistryHints.g.cs   the analyzers' hint table (KILN124, KILN125): the old data
                                                         paths and game functions each registry field covers, from
                                                         regmap/common (Kiln's part: the analyzers read a mod's old paths)

The rules the schemas follow are schema/registry-schema.schema.json's plus what a JSON schema cannot say: every leaf has
"applies" (its own or its parent's), ops fit the type, Kiln names only (no game member, type or offset), refs name a
registry Kiln knows, ids are never reused (ids.lock.json), a major version bump ships a migration, a stable registry takes
no breaking step (with format 2: stays stable and changes only additively, freeze.py). Kiln's own declared registries
(schema/registry/kiln/*.json) are checked and locked too, never generated here (declared_gen.py makes their files). Python
3.10+, standard library. --check uses tools/release/lib for the API rule and release history. An exported
predecessor (--baseline-dir) works without Git.
"""
import argparse
import json
import re
import sys
from dataclasses import dataclass, field as dc_field
from pathlib import Path

SCHEMA_DIR = "schema/registry"
MIGRATIONS_DIR = f"{SCHEMA_DIR}/migrations"
LOCK = "schema/registry/ids.lock.json"
NATIVE = "native/services/content/registry/schema.g.h"
CS_DIR = "managed/services/Kiln.Registry/Generated"
SECTION = "schema/registry-section.schema.json"
DOCS = "docs/kiln/modding/registries"
HINTS = "managed/Kiln.Analyzers/src/Kiln.Analyzers/RegistryHints.g.cs"
# The Gate's instance registries ("kind": "instance", DESIGN 2.1): their GateField<T> statics and the binders' field descriptors
GATE_CS_DIR = "managed/services/Kiln.Gate/Generated"
GATE_NATIVE = "native/core/src/gate_schema.g.h"
# The Gate's asset registry ("kind": "assets", DESIGN 6.1): kiln.assets' binder descriptors, apart from the instance kinds'
GATE_ASSETS_NATIVE = "native/core/src/gate_assets_schema.g.h"
# The Gate's function registry ("kind": "function"): canonical game functions & mid-function taps
GATE_FUNCTIONS_NATIVE = "native/core/src/gate_functions_schema.g.h"
GATE_FUNCTIONS_ABI = "native/core/abi/game_functions.g.h"
GATE_FUNCTIONS_ABI_DIR = "native/core/abi/game_functions"
GATE_FUNCTIONS_ABI_COMMON = f"{GATE_FUNCTIONS_ABI_DIR}/common.g.h"
HOOKS_CS_DIR = "managed/services/Kiln.Hooks/Generated"
# The function registry's full page (game symbols, registers, types): docs/re/ is not staged by tools/docs-site (only
# docs/kiln/modding is), so it stays off the published site; DOCS/<name>.md is the public page (Kiln names only)
GATE_FUNCTIONS_INTERNAL_DOC = "docs/re/game-functions.md"
HAND_PAGES = ("README.md", "views.md", "declared.md")  # pages of the registries' folder that no schema makes (declared.md: G13)
# A registry page ends with the hand-written part of schema/registry/<registry>.guide.md. Every guide has these sections, in this
# order, and no other "##" section: every registry page then has the same shape (what it holds, ids and fields from the schema,
# then these).
GUIDE_SECTIONS = ("Edit it from a data pack", "Edit it from C#", "Views", "Worked example", "In multiplayer", "Known limits")
# The old paths' sections and the game type their paths start from: kiln.gamedata's (native gamedata_res.cpp builds each from
# that type; tests check the two agree) and the item data section. kiln.content's items, recipes, loot and drops sections start
# where the registry of the same name does (regmap/common entries).
GAMEDATA_SECTIONS = {"templates": "keen::ecs::TemplateResource", "arsenals": "keen::enemy::EnemyArsenalResource",
                     "sequences": "keen::actor::ActorSubSequenceResource", "buffs": "keen::BuffType", "perks": "keen::Perk",
                     "skills": "keen::SkillTreeNode", "itemdata": "keen::ItemInfo"}
CONTENT_SECTIONS = ("items", "recipes", "loot", "drops")
# The old kiln.gamedata sections whose entries are the elements of one collection's array (gamedata_res.cpp build_collection;
# the tests check the two agree): a registry over that array covers the section's paths, which start at the element.
SECTION_COLLECTIONS = {"arsenals": ("keen::enemy::EnemyArsenalRegistryResource", "arsenals"),
                       "buffs": ("keen::BuffTypeCollectionResource", "buffs"), "skills": ("keen::SkillTreeResource", "nodes")}
# ... and "sequences", one entry per sub-sequence of an actor sequence: a registry row on subSequences[k] covers its paths
# (not one to one: the row names one sub-sequence, a sequences entry may be another)
SECTION_SUBSEQUENCES = ("sequences", "keen::actor::ActorSequenceResource", "subSequences")
# conversions whose Kiln value is the game's value (a data pack's number or bool moves to the registry unchanged)
HINT_EXACT = ("int", "float", "bool", "time")

APPLIES = ("now", "worldLoad", "restart")
# 32.37 lane G: the shown texts an added entry may take (schema entry.texts; native ir.h kTextSlots, the IR's "name" / "description")
TEXT_SLOTS = ("name", "description")
JOINED_CLIENT = ("now", "worldLoad", "rejoin", "restart", "serverOnly", "localOnly", "unknown")
TYPES = ("int", "float", "bool", "enum", "flags", "ref", "time", "struct", "list", "map", "text")
NUMBERS = ("int", "float", "time")
RESERVED_MODS = ("game", "kiln")
OPS_FOR = {"int": ("number", "set"), "float": ("number", "set"), "time": ("number", "set"), "bool": ("set",),
           "enum": ("set",), "flags": ("set",), "ref": ("set",), "list": ("list", "indexed"),
           # a raw map (dev.32 R2d): one key at a time, a value or (on a number kind) the relative operations
           "map": ("number", "set")}
# A raw map's keys (dev.32 R2d, buffs.configs): the game's config ids, "0x" and 8 hex digits (kiln.gamedata's names of them).
# The only map, and the only field of the raw tier: its mechanics are proven per build like any field's; what a key means
# differs per program and is not proven (regmap row "meaning": "unproven").
MAP_KEYS = {"configId": r"0x[0-9a-fA-F]{8}"}
# review of lane modattr-equip (0.2.0-dev.32.37): a map with "modAttributeKeys": true (items.configs) also takes a mod attribute's key for
# its id ("configs.mymod:spell-echo", ":base", ":multiplier", ":adder"; native ir.cpp mod_attribute_key resolves it at load to the hex
# key, so the field's contract, its keys, does not change). Any case: the native reader makes it lower case, as C#'s Attributes.Define does.
MOD_ATTRIBUTE_KEY = r"[a-zA-Z0-9._-]{1,64}:[a-zA-Z][a-zA-Z0-9._-]{0,63}(:([bB][aA][sS][eE]|[mM][uU][lL][tT][iI][pP][lL][iI][eE][rR]|[aA][dD][dD][eE][rR]))?"
TIERS = ("raw",)
# One id grammar (native regmap.cpp is_kiln_id, C# RegistryId, the data section's schema): <namespace>:<name>, lower case,
# a game entry's clash suffix "~<8 to 32 hex digits>" at the end.
KILN_ID = re.compile(r"^[a-z0-9][a-z0-9_.-]*:[a-z0-9_.-]+(~[0-9a-f]{8,32})?$")
DECLARED_NAME = re.compile(r"^[a-z0-9][a-z0-9._-]{0,63}:[a-z][A-Za-z0-9]{0,63}$")
# Kiln.Registry's hand-written types: no generated type may take their names.
HANDWRITTEN_TYPES = ("RegistryId", "RegistryValueList", "RegistryEntryList", "RegistryFixedList", "RegistrySchema",
                     "RegistryFieldSpec", "RegistryFieldType", "RegistryOps", "RegistryFieldAttribute", "IRegistryEntry",
                     "IRegistryCells", "RegistryCells", "RegistryApplies", "RegistryListOp",
                     # 0.2.0-dev.31 shapes kept by hand beside the generated ones (RegistryLegacy.cs, owner 2026-11-27)
                     "Registries", "Registry", "ItemLootRarity")
# Registries a ref may name besides the schemas here: Kiln registries that later phases add (their ids follow the same
# rules; until they exist, a ref to them is checked as an id's shape only).
LATER_REGISTRIES = ("inputCategories", "templates")
# '$' also matches before a final newline. C# treats that newline as whitespace,
# so e.g. "Poke\n" could evade the collision check and overload Poke(key).
NAME = re.compile(r"^[a-z][A-Za-z0-9]*\Z")
TYPE_NAME = re.compile(r"^[A-Z][A-Za-z0-9]*\Z")
# Game words a schema must not carry (Kiln names only; the game's names and offsets live in regmap/).
GAME_WORDS = re.compile(r"\+0[xX][0-9a-fA-F]+|(?<![A-Za-z0-9])(?:keen::[A-Za-z0-9_:<>,]*|0[xX][0-9a-fA-F]{4,}(?![A-Za-z0-9]))")
# Not marked <auto-generated/> and not named *.g.cs (both make Roslyn treat a file as generated code): the public API gate
# (PublicAPI.*.txt) records the generated API only when the compiler treats the file as the project's own code.
CS_HEADER = "// SPDX-License-Identifier: MIT\n// Generated by tools/registrygen/registrygen.py from schema/registry/{src}. Do not edit.\n"


class LockError(Exception):
    pass


@dataclass
class Row:
    """One addressable field: a scalar leaf, a list, or a leaf inside a list's elements ("inputs[].count")."""
    registry: str
    path: str
    kind: str
    applies: str
    ops: str
    read_only: bool
    spec: dict
    element: str = ""          # a list: its element's kind
    list_path: str = ""        # a leaf inside list elements: the list's path
    enum_type: str = ""        # enum / flags: the C# type name

    @property
    def qualified(self):
        return f"{self.registry}.{self.path}"


# The edits one call takes of a registry whose schema declares no "editsPerCall" (items, recipes, loot, drops, balance): the
# cap one OnRegistry callback had before caps were per registry (owner 2026-11-26: "make it a registry").
DEFAULT_EDITS_PER_CALL = 4096
# The largest cap a schema may declare: what one call's copied IR and its commit on the world thread are measured for
# (limits.md; registry_live_transactions_test cap cases).
MAX_EDITS_PER_CALL = 16384


@dataclass
class Registry:
    name: str
    src: str
    doc: dict
    rows: list = dc_field(default_factory=list)
    guide: str = ""            # the hand-written sections of <registry>.guide.md ("" when the file is not there)

    @property
    def leaves(self):
        return self.rows

    @property
    def type_name(self):
        return self.doc.get("typeName") or pascal(self.name)

    @property
    def version(self):
        return self.doc.get("version", "0.0.0")

    @property
    def edits_per_call(self):
        """How many edits of this registry one call (an OnRegistry callback's batch, a Registries.Change draft) takes."""
        return self.doc.get("editsPerCall", DEFAULT_EDITS_PER_CALL)

    @property
    def instance(self):
        """A Gate instance registry (live values of one creature, character, item, holder or the world): no entries, no regmap
        rows, no stage; its binder is a service's code (DESIGN 2.1)."""
        return self.doc.get("kind") == "instance"

    @property
    def assets(self):
        """The Gate's asset registry (references to models, textures, sounds, VFX, ... with owner layers; DESIGN 6.1): keyed by
        asset ids, no regmap rows, no stage; its binder is kiln.assets (a LAYERED kind)."""
        return self.doc.get("kind") == "assets"

    @property
    def function(self):
        """The Gate's function registry ("kind": "function"): canonical game functions and mid-function taps."""
        return self.doc.get("kind") == "function"


@dataclass
class Model:
    registries: dict
    errors: list
    root: str = "."
    declared: dict = dc_field(default_factory=dict)  # Kiln's own declared registries (freeze.Declared): locked, never generated
    warnings: list = dc_field(default_factory=list)


def _freeze():
    """tools/registrygen/freeze.py (the registry freeze: ids.lock.json format 2, the stable rules, Kiln's declared registries,
    the published baseline). It imports this module back, so it is imported on first use and finds this module under its
    own name even when this file runs as __main__."""
    sys.modules.setdefault("registrygen", sys.modules[__name__])
    here = str(Path(__file__).resolve().parent)
    if here not in sys.path:
        sys.path.insert(0, here)
    import freeze
    return freeze


def pascal(s):
    s = re.sub(r"[^A-Za-z0-9]+", " ", s).strip()
    return "".join(w[:1].upper() + w[1:] for w in s.split())


def vtuple(v):
    try:
        return tuple(int(x) for x in v.split("."))
    except (ValueError, AttributeError):
        return (0, 0, 0)


# ---------------------------------------------------------------- load and check

def load(root):
    root = Path(root)
    errors, regs, docs = [], {}, {}
    files = sorted(p for p in (root / SCHEMA_DIR).glob("*.json") if p.name != "ids.lock.json")
    for p in files:
        try:
            d = json.loads(p.read_text(encoding="utf-8"))
        except (OSError, ValueError) as e:
            errors.append(f"{p.name}: not JSON ({e})")
            continue
        name = d.get("registry")
        if name != p.stem:
            errors.append(f"{p.name}: \"registry\" is {name!r}, the file's name says {p.stem!r}")
            continue
        docs[name] = (p.name, d)
    known = set(docs) | set(LATER_REGISTRIES)
    for p in sorted((root / SCHEMA_DIR).glob("*.guide.md")):
        if p.name[:-len(".guide.md")] not in docs:
            errors.append(f"{p.name}: no schema/registry/{p.name[:-len('.guide.md')]}.json for this guide")
    for name, (src, d) in docs.items():
        reg = Registry(name, src, d)
        if not (reg.instance or reg.assets or reg.function):
            reg.guide, guide_errs = read_guide(root, name)
            errors += guide_errs
        errors += check_schema(reg, known, root)
        regs[name] = reg
    errors += check_lengths(regs)
    errors += check_type_names(regs)
    errors += check_kiln_names(regs, kiln_type_names(root))
    errors += check_gate_class_names(regs, kiln_type_owners(root))
    errors += check_game_words(regs, game_names(root, regs))
    # Kiln's own declared registries (schema/registry/kiln/*.json): checked and locked, kept out of every output of this file
    definitions = {n for n, r in regs.items() if not (r.instance or r.assets or r.function)}
    declared, declared_errors = _freeze().load_declared(root, definitions)
    errors += declared_errors
    warnings = [w for d in declared.values() for w in d.warnings]
    return Model(regs, errors, str(root), declared, warnings)


def texts_alone(reg):
    """A registry of shown texts alone (lore): it says that it has no field; its entries are changed by name and description."""
    return (not (reg.instance or reg.assets or reg.function) and reg.doc.get("fields") == {}
            and bool((reg.doc.get("entry") or {}).get("texts")))


def check_schema(reg, known, root=None):
    """Walk and validate one schema. Published registry exports have no checkout or sigdb."""
    if reg.function:
        return check_function(reg, root)
    check = check_instance if reg.instance else check_assets if reg.assets else check_registry
    errors = check(reg.doc, reg.name)
    if not texts_alone(reg):
        walk(reg, reg.doc.get("fields") or {}, "", "now" if reg.instance else None, None, False, errors, known)
    if reg.instance or reg.assets:
        errors += check_instance_fields(reg) if reg.instance else check_assets_fields(reg)
        errors += check_gate_cs_names(reg)
    else:
        errors += check_aliases(reg)
    return errors


def guide_sections(text):
    """The "##" headings of a guide, outside code fences."""
    heads, fence = [], None
    for line in text.splitlines():
        m = re.match(r"^ {0,3}(`{3,}|~{3,})", line)
        if m:
            fence = None if fence and line.strip().startswith(fence) else (fence or m.group(1))
        elif fence is None and line.startswith("## "):
            heads.append(line[3:].strip())
    return heads


def read_guide(root, name):
    """(text, errors) of schema/registry/<name>.guide.md: the registry page's hand-written sections, in GUIDE_SECTIONS' order."""
    p = Path(root) / SCHEMA_DIR / f"{name}.guide.md"
    if not p.is_file():
        return "", []
    text = p.read_text(encoding="utf-8").strip()
    heads = guide_sections(text)
    if tuple(heads) != GUIDE_SECTIONS:
        return text, [f"{p.name}: the sections are {heads}, a registry page has exactly {list(GUIDE_SECTIONS)} (in this order)"]
    return text, []


def missing_guides(model):
    """The registries with no guide file: in a real tree every registry page has the same shape (tests may use bare trees)."""
    return [f"{SCHEMA_DIR}/{name}.guide.md is missing: every registry page ends with the sections {', '.join(GUIDE_SECTIONS)}"
            for name, reg in sorted(model.registries.items())
            if not reg.guide and not reg.instance and not reg.assets and not reg.function]


def check_lengths(regs):
    """A list as long as another field (lengthField) names a read-only whole number of the same registry."""
    errs = []
    for reg in regs.values():
        rows = {r.path: r for r in reg.rows}
        for r in reg.rows:
            lf = r.spec.get("lengthField") if r.kind == "list" else None
            if lf is None:
                continue
            other = rows.get(lf)
            if other is None or other.kind != "int":
                errs.append(f"{r.qualified}: lengthField {lf!r} is not a whole-number field of {reg.name}")
            elif not other.read_only:
                errs.append(f"{r.qualified}: lengthField {lf!r} must be read-only (indexed edits cannot grow the list with it)")
    return errs


def type_names(reg):
    """Every C# type the generator makes for a registry: (name, what) pairs."""
    out = [(reg.type_name + "Entry", "entry"), (reg.type_name + "Fields", "field ids")]

    def visit(fields):
        for key, spec in fields.items():
            if not isinstance(spec, dict):
                continue
            if spec.get("type") == "struct":
                out.append((spec.get("typeName") or reg.type_name + pascal(key), "struct"))
                visit(spec.get("fields") or {})
            elif spec.get("type") == "list" and isinstance(spec.get("of"), dict) and spec["of"].get("type") == "struct":
                out.append((spec["of"].get("typeName") or reg.type_name + pascal(key) + "Item", "list element"))
                visit(spec["of"].get("fields") or {})
    visit(reg.doc.get("fields") or {})
    enums = {}
    for r in reg.rows:
        if r.enum_type and r.kind != "list":
            vals = enum_values(r)
            if r.enum_type in enums and enums[r.enum_type] != vals:
                out.append((r.enum_type, "enum"))     # the same name with other values: a second type
            elif r.enum_type not in enums:
                enums[r.enum_type] = vals
                out += [(r.enum_type, "enum"), (r.enum_type + "Names", "enum names")]
    return out


def enum_values(row):
    """An enum or flags field's C# values: its schema values but the one C# reads as null (nullValue), with its kind."""
    none = row.spec.get("nullValue")
    return (row.kind, tuple(v for v in row.spec.get("values", []) if v != none))


def enum_owners(model_regs, order=None):
    """Each enum type several fields share (one name for one set of values, dev.32 api-shape: RegistryRarity for items.rarity
    and loot.fixedRarity): the registry whose file declares it (the first in the lock's order, else by name) and the fields."""
    owners = {}
    for reg in (order or sorted(model_regs.values(), key=lambda r: r.name)):
        for r in reg.rows:
            if r.enum_type and r.kind != "list":
                owners.setdefault(r.enum_type, (reg.name, []))[1].append(r.qualified)
    return owners


def check_type_names(regs):
    errs, seen, enums = [], {}, {}
    for reg in regs.values():
        if reg.function:
            continue
        for r in reg.rows:
            if r.enum_type and r.kind != "list":
                enums.setdefault(r.enum_type, set()).add(enum_values(r))
        for n, what in type_names(reg):
            # an enum (and its names) declared once and used by fields of several registries: the same values everywhere
            shared = what in ("enum", "enum names") and len(enums.get(n.removesuffix("Names") if what == "enum names" else n, ())) == 1
            if n in HANDWRITTEN_TYPES:
                errs.append(f"{reg.name}: the C# type {n} ({what}) is one of Kiln.Registry's own types")
            elif n in seen and not (shared and seen[n].endswith(" " + what)):
                errs.append(f"{reg.name}: the C# type name {n} is used twice ({seen[n]} and {reg.name} {what})")
            elif n not in seen:
                seen[n] = f"{reg.name} {what}"
    return errs


KILN_TYPE_LINE = re.compile(r"^(?:\[\w+\])?~?Kiln\.([A-Z]\w*)(?:<[^<>]*>)?$")


def kiln_type_names(root):
    """{name: assembly} of the public types of namespace Kiln in every PublicAPI record but Kiln.Registry's: a generated
    type of the same name makes the name ambiguous (CS0104) in a mod that has both `using Kiln;` and `using Kiln.Registry;`."""
    out = {}
    managed = Path(root) / "managed"
    if not managed.is_dir():
        return out
    for p in sorted(managed.rglob("PublicAPI.*.txt")):
        if p.name not in ("PublicAPI.Shipped.txt", "PublicAPI.Unshipped.txt") or p.parent.name == "Kiln.Registry" \
                or {"bin", "obj"} & set(p.parts):
            continue
        for line in p.read_text(encoding="utf-8-sig").splitlines():
            m = KILN_TYPE_LINE.match(line.strip())
            if m:
                out.setdefault(m.group(1), p.parent.name)
    return out


def kiln_type_owners(root):
    """{name: {assemblies}} of the public types of namespace Kiln in every PublicAPI record (Kiln.Gate's and Kiln.Registry's
    too): every assembly that declares Kiln.<name>, where kiln_type_names keeps the first only."""
    out = {}
    managed = Path(root) / "managed"
    if not managed.is_dir():
        return out
    for p in sorted(managed.rglob("PublicAPI.*.txt")):
        if p.name not in ("PublicAPI.Shipped.txt", "PublicAPI.Unshipped.txt") or {"bin", "obj"} & set(p.parts):
            continue
        for line in p.read_text(encoding="utf-8-sig").splitlines():
            m = KILN_TYPE_LINE.match(line.strip())
            if m:
                out.setdefault(m.group(1), set()).add(p.parent.name)
    return out


def check_gate_class_names(regs, owners):
    """TM3 (dev.32 round 3): an instance or asset kind's class is generated into Kiln.Gate in namespace Kiln (Kiln.<type
    name>), so a public Kiln type of that name in another assembly is one full name in two assemblies: a project that
    references both (a mod, Kiln.TestKit) cannot name either (CS0433). Kiln.Gate's own record lists the generated classes."""
    errs = []
    for reg in regs.values():
        if not (reg.instance or reg.assets):
            continue
        others = sorted(owners.get(reg.type_name, set()) - {"Kiln.Gate"})
        if others:
            errs.append(f"{reg.name}: its Kiln.Gate class Kiln.{reg.type_name} has the full name of a public type of "
                        f"{', '.join(others)}: a project referencing both cannot name either (CS0433); give the kind a "
                        f"typeName")
    return errs


def check_kiln_names(regs, kiln):
    """dev.32 review-beta1: a generated type never takes the name of a public Kiln type (the rule that named RegistryRarity
    beside Kiln.Rarity): Kiln.Registry's types are used with `using Kiln;` in the same file."""
    errs = []
    for reg in regs.values():
        if reg.function:
            continue
        for n, what in type_names(reg):
            if n in kiln:
                errs.append(f"{reg.name}: the C# type {n} ({what}) has the name of Kiln.{n} ({kiln[n]}): a mod with "
                            f"`using Kiln;` and `using Kiln.Registry;` cannot name either (CS0104); give it a typeName "
                            f"such as Registry{n}")
    return errs


def game_names(root, regs):
    """The game's member and type names regmap/ maps the fields onto (Kiln names only: a schema must not use them),
    leaving out words that are Kiln names too (a game member may share a Kiln field's name)."""
    kiln = set(regs)
    for reg in regs.values():
        for r in reg.rows:
            kiln.update(p for p in r.path.replace("[]", "").split("."))
        kiln.update(a for a in (reg.doc.get("aliases") or {}) if isinstance(a, str))  # an alias is a Kiln name (EMBER Q2)
    words = set()
    for p in sorted((Path(root) / "regmap" / "common").glob("*.json")):
        try:
            d = json.loads(p.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue
        e = d.get("entries") or {}
        for k in ("resourceType", "nameFrom"):
            for part in re.split(r"[:.]+", str(e.get(k) or "")):
                words.add(part)
        for k in ("array", "name", "guid", "id"):
            words.update(str(e.get(k) or "").split("."))
        for row in (d.get("rows") or {}).values():
            for path in row.get("paths") or []:
                words.update(str(path).split("."))
    return {w for w in words if w and w not in kiln and w != "keen" and re.search(r"[A-Z]", w)}


def check_game_words(regs, words):
    errs = []
    pat = re.compile(r"\b(" + "|".join(sorted(map(re.escape, words), key=len, reverse=True)) + r")\b") if words else None
    for reg in regs.values():
        if reg.function:
            continue
        d = reg.doc
        texts = [("doc", d.get("doc")), ("ids.rule", (d.get("ids") or {}).get("rule")),
                 ("entry.addDoc", (d.get("entry") or {}).get("addDoc")),
                 ("entry.removeDoc", (d.get("entry") or {}).get("removeDoc"))]
        texts += [(f"traits.{k}", v) for k, v in (d.get("traits") or {}).items()]

        def visit(fields, prefix):
            for key, spec in (fields or {}).items():
                if isinstance(spec, dict):
                    texts.append((f"{prefix}{key}.doc", spec.get("doc")))
                    visit(spec.get("fields"), f"{prefix}{key}.")
                    if isinstance(spec.get("of"), dict):
                        texts.append((f"{prefix}{key}[].doc", spec["of"].get("doc")))
                        visit(spec["of"].get("fields"), f"{prefix}{key}[].")
        visit(d.get("fields"), "")
        for where, text in texts:
            if not isinstance(text, str):
                continue
            m = GAME_WORDS.search(text) or (pat.search(text) if pat else None)
            if m:
                errs.append(f"{reg.name}.{where}: names the game's {m.group(0)!r} (Kiln names only; the game's names and offsets live in regmap/)")
    return errs


def check_registry(d, name):
    errs = []
    need = ["registrySchema", "registry", "version", "stability", "doc", "ids", "fields", "entry", "raw"]
    for k in need:
        if k not in d:
            errs.append(f"{name}: \"{k}\" is missing")
    allowed = set(need) | {"$schema", "experimentalId", "traits", "typeName", "editsPerCall", "kind", "aliases", "side"}
    if d.get("kind", "definitions") not in ("definitions", "instance", "assets", "function"):
        errs.append(f"{name}: kind is definitions or instance, or assets (the Gate's asset registry), or function")
    for k in d:
        if k not in allowed:
            errs.append(f"{name}: unknown key \"{k}\"")
    if d.get("side", "both") not in ("both", "server", "client"):
        errs.append(f"{name}: side is one of both, server, client")
    if d.get("registrySchema") != 1:
        errs.append(f"{name}: registrySchema must be 1")
    if not NAME.match(name or ""):
        errs.append(f"{name}: a registry name is lower camel case (Kiln names only)")
    if not re.match(r"^[0-9]+\.[0-9]+\.[0-9]+$", str(d.get("version", ""))):
        errs.append(f"{name}: version must be <major>.<minor>.<patch>")
    if d.get("stability") not in ("experimental", "stable"):
        errs.append(f"{name}: stability is experimental or stable")
    if d.get("stability") == "experimental" and not re.match(r"^KILNX[0-9]{3}$", str(d.get("experimentalId", ""))):
        errs.append(f"{name}: an experimental registry needs its experimentalId (KILNX0nn)")
    if "editsPerCall" in d and (type(d["editsPerCall"]) is not int or not DEFAULT_EDITS_PER_CALL <= d["editsPerCall"] <= MAX_EDITS_PER_CALL):
        errs.append(f"{name}: editsPerCall is a whole number from {DEFAULT_EDITS_PER_CALL} to {MAX_EDITS_PER_CALL}")
    if "typeName" in d and not TYPE_NAME.match(str(d["typeName"])):
        errs.append(f"{name}: typeName must be a C# type name")
    ids = d.get("ids") or {}
    for k in ("game", "mod", "rule"):
        if not isinstance(ids.get(k), str) or not ids.get(k):
            errs.append(f"{name}: ids.{k} is missing")
    # dev.32 displayname-reg: where an entry's DisplayName comes from (a registry of one entry is named after itself)
    if "names" in ids and (not isinstance(ids["names"], str) or not ids["names"].strip()):
        errs.append(f"{name}: ids.names is a text (where an entry's DisplayName comes from)")
    elif "<" in str(ids.get("game", "")) and not ids.get("names"):
        errs.append(f"{name}: ids.names is missing (where an entry's DisplayName comes from: docs/kiln/modding/display-names.md)")
    for k in ("game", "mod"):
        if isinstance(ids.get(k), str) and re.sub(r"<[^>]*>", "", ids[k]) != re.sub(r"<[^>]*>", "", ids[k]).lower():
            errs.append(f"{name}: ids.{k} is not lower case (Kiln ids are lower case: D3)")
    for t in (d.get("traits") or {}):
        if not NAME.match(t):
            errs.append(f"{name}: trait {t!r} is not a Kiln name (lower camel case)")
    e = d.get("entry") or {}
    if not isinstance(e.get("add"), bool) or e.get("remove") not in (False, "hidden", "disabled"):
        errs.append(f"{name}: entry needs add (true/false) and remove (false, hidden, disabled)")
    for k in ("addDoc", "removeDoc"):  # why a registry takes no add / remove (dev.32 R3c), or what its remove means
        if k in e and (not isinstance(e[k], str) or not e[k].strip()):
            errs.append(f"{name}: entry.{k} is a text")
    if "texts" in e:  # 32.37 lane G / 33.30 lore: the shown texts an entry takes (added entries or stock gameTexts)
        t = e["texts"]
        if not isinstance(t, list) or not t or any(x not in TEXT_SLOTS for x in t) or len(set(t)) != len(t):
            errs.append(f"{name}: entry.texts lists the shown texts an entry takes, each once: {', '.join(TEXT_SLOTS)}")
    if d.get("raw") not in ("allowed", "refused"):
        errs.append(f"{name}: raw is allowed or refused")
    return errs


def alias_rows(reg):
    """(alias path, field path) for every name the schema's "aliases" give (EMBER Q2, 0.2.0-dev.32.1): a leaf alias names one
    scalar field ("playerLevelMax" -> "xpCurve.levelMax"), a struct alias every leaf of a struct at the root under its own
    name ("shroudTime.base" -> "fogResistance.base"). Kiln reads an edit naming one as the field (ir.cpp parse_batch,
    RegistrySchema.Find); reports and conflicts name the field."""
    out = []
    aliases = reg.doc.get("aliases")
    if not isinstance(aliases, dict):
        return out
    for alias, a in aliases.items():
        of = a.get("of") if isinstance(a, dict) else None
        if not isinstance(of, str):
            continue
        if any(r.path == of for r in reg.rows):
            out.append((alias, of))
        else:
            out += [(alias + r.path[len(of):], r.path) for r in reg.rows if r.path.startswith(of + ".")]
    return out


def check_aliases(reg):
    """A registry's "aliases": {"<name>": {"of": <field or root struct>, "doc": <why the other name>, "since": <version>}}."""
    aliases = reg.doc.get("aliases")
    if aliases is None:
        return []
    if not isinstance(aliases, dict):
        return [f"{reg.name}: aliases is an object (an alias's name: its field)"]
    errs = []
    roots, paths = set(reg.doc.get("fields") or {}), {r.path for r in reg.rows}
    for alias, a in aliases.items():
        where = f"{reg.name}: alias {alias!r}"
        if not NAME.match(alias):
            errs.append(f"{where}: an alias is one lower camel case name (no dots), at the registry's root")
            continue
        if alias in roots or alias in paths:
            errs.append(f"{where}: the registry already has a field of that name")
            continue
        if not isinstance(a, dict) or set(a) - {"of", "doc", "since"} or not isinstance(a.get("of"), str) or \
                not isinstance(a.get("doc"), str) or not a["doc"].strip() or not isinstance(a.get("since"), str):
            errs.append(f"{where}: an alias is {{\"of\": <a field or a struct at the root>, \"doc\": <why the other name>, "
                        f"\"since\": <the schema version that added it>}}")
            continue
        of = a["of"]
        leaf = [r for r in reg.rows if r.path == of]
        under = [r for r in reg.rows if r.path.startswith(of + ".")]
        if not leaf and not under:
            errs.append(f"{where}: of names no field or struct of {reg.name} ({of})")
        elif any(r.kind in ("list", "map") or r.list_path for r in leaf + under) or "[" in of:
            errs.append(f"{where}: of ({of}) is a list, a map or inside a list: an alias names a scalar field or a struct of them")
        elif under and "." in of:
            errs.append(f"{where}: a struct alias names a struct at the registry's root, not {of}")
        if not _freeze().semver(a["since"]):
            errs.append(f"{where}: since must be <major>.<minor>.<patch>")
        elif vtuple(a["since"]) > vtuple(reg.version):
            errs.append(f"{where}: since {a['since']} is after the schema's version {reg.version}")
    seen = set()
    for p, _ in alias_rows(reg):
        if p in paths or p in seen:
            errs.append(f"{reg.name}: the alias path {p} is a field's own name, or given twice")
        seen.add(p)
    return errs


FIELD_KEYS = {"type", "doc", "applies", "ops", "readOnly", "min", "max", "unit", "values", "registry", "fields", "of",
              "maxItems", "minItems", "formula", "side", "since", "typeName", "optional", "fixedLength", "lengthField", "lengthOffset", "joinedClient",
              "nullValue", "csName", "keys", "tier", "addsKeys", "modAttributeKeys",
              # instance registries (the Gate, DESIGN 2.1)
              "holds", "cadence", "holdLimit", "inStep", "save", "replicates", "state", "reason", "transactional"}

# ---------------------------------------------------------------- instance registries (the Gate, DESIGN 2.1-2.3)

INSTANCE_KEYS = {"entity": "KILN_GATE_KEY_ENTITY", "character": "KILN_GATE_KEY_CHARACTER", "item": "KILN_GATE_KEY_ITEM",
                 "holder": "KILN_GATE_KEY_HOLDER", "world": "KILN_GATE_KEY_WORLD", "pet": "KILN_GATE_KEY_PET",
                 # dev.32 G3b (localTexts): a language and a page of its table ("de-de", "de-de:3"), the binder's key text
                 "language": "KILN_GATE_KEY_ID"}
HOLD_KINDS = ("pin", "min", "max", "range")
CADENCES = ("step", "change", "inline")
INSTANCE_ONLY = ("holds", "cadence", "holdLimit", "inStep", "save", "replicates")
NAME_OR_DOT = re.compile(r"^[a-z][A-Za-z0-9]*$")


def check_instance(d, name):
    """An instance registry's own keys: kind, key (what one value belongs to), side, actions; no entries, ids, raw or traits."""
    errs = []
    need = ["registrySchema", "registry", "version", "stability", "doc", "kind", "key", "fields"]
    for k in need:
        if k not in d:
            errs.append(f"{name}: \"{k}\" is missing")
    allowed = set(need) | {"$schema", "experimentalId", "typeName", "side", "actions", "worldKind"}
    for k in d:
        if k not in allowed:
            errs.append(f"{name}: unknown key \"{k}\" (an instance registry has no entries, ids, raw paths or traits)")
    if d.get("registrySchema") != 1:
        errs.append(f"{name}: registrySchema must be 1")
    if not NAME.match(name or ""):
        errs.append(f"{name}: a registry name is lower camel case (Kiln names only)")
    if not re.match(r"^[0-9]+\.[0-9]+\.[0-9]+$", str(d.get("version", ""))):
        errs.append(f"{name}: version must be <major>.<minor>.<patch>")
    if d.get("stability") not in ("experimental", "stable"):
        errs.append(f"{name}: stability is experimental or stable")
    if d.get("stability") == "experimental" and not re.match(r"^KILNX[0-9]{3}$", str(d.get("experimentalId", ""))):
        errs.append(f"{name}: an experimental registry needs its experimentalId (KILNX0nn)")
    if "typeName" in d and not TYPE_NAME.match(str(d["typeName"])):
        errs.append(f"{name}: typeName must be a C# type name")
    if d.get("key") not in INSTANCE_KEYS:
        errs.append(f"{name}: key is one of {', '.join(INSTANCE_KEYS)} (what one value belongs to)")
    if d.get("side", "server") not in ("server", "client"):
        errs.append(f"{name}: side is server (shared, the server owns it) or client (client-owned, never sent)")
    if d.get("worldKind", "server") not in ("server", "client", "prediction"):
        errs.append(f"{name}: worldKind is server, client or prediction")
    actions = d.get("actions") or {}
    if not isinstance(actions, dict):
        errs.append(f"{name}: actions is an object (action name -> its doc and arguments)")
        actions = {}
    for a, spec in actions.items():
        if not NAME.match(a):
            errs.append(f"{name}: action {a!r} is not a Kiln name (lower camel case)")
        if not isinstance(spec, dict) or not isinstance(spec.get("doc"), str) or not isinstance(spec.get("arguments", {}), dict):
            errs.append(f"{name}: action {a!r} needs a doc and its arguments (an object of argument name -> JSON schema)")
        elif set(spec) - ACTION_KEYS:
            errs.append(f"{name}: action {a!r} takes {', '.join(sorted(ACTION_KEYS))} only")
        else:
            errs += check_action(name, a, spec)
    if set(actions) & set((d.get("fields") or {}).keys()):
        errs.append(f"{name}: an action and a field share a name")
    return errs


# the Gate's actions framework (lane G10; native/core/src/gate_actions.h): what one action of an instance registry declares
ACTION_KEYS = {"doc", "arguments", "receipt", "pending", "state", "reason", "csBuilder"}
ARG_TYPES = {"number": "KILN_GATE_ARG_NUMBER", "int": "KILN_GATE_ARG_INT", "bool": "KILN_GATE_ARG_BOOL",
             "string": "KILN_GATE_ARG_STRING", "id": "KILN_GATE_ARG_ID", "key": "KILN_GATE_ARG_KEY",
             "vec3": "KILN_GATE_ARG_VEC3", "enum": "KILN_GATE_ARG_ENUM", "json": "KILN_GATE_ARG_JSON"}
ARG_KEYS = {"type", "required", "min", "max", "values", "doc", "csRequired"}
RECEIPT_TYPES = {"number", "int", "bool", "string", "id", "key", "vec3", "json", "list"}


def check_action(name, a, spec):
    """One action: its arguments (type, required, range, enum values, doc), its receipt's fields, pending, state/reason, and
    the C# names of an action whose published builder is key-only (csBuilder, csRequired: render_gate_cs_action)."""
    errs = []
    q = f"{name}.{a}"
    if "csBuilder" in spec:  # null, "" and false included: a falsy builder would put its arguments on the key-only one
        builder = spec["csBuilder"]
        if not isinstance(builder, str) or not TYPE_NAME.match(builder):
            errs.append(f"{q}: csBuilder is the C# name of the action's typed builder (a C# member name)")
        elif builder == pascal(a):
            errs.append(f"{q}: csBuilder {builder} is the name of the action's key-only builder: a typed builder takes another name")
        if not spec.get("arguments"):
            errs.append(f"{q}: csBuilder names a builder of the action's arguments: the action has none")
        for arg, aspec in (spec.get("arguments") or {}).items():
            if isinstance(aspec, dict) and aspec.get("required", True) is not False:
                errs.append(f"{q}: argument {arg!r}: an action with a csBuilder keeps its key-only builder, whose request has no "
                            f"arguments: each argument is optional on the wire (required: false; csRequired for the typed builder)")
    params = {"key": "the key"}  # the C# parameters of the action's builders (render_gate_cs_builder: cs_param_name)
    for arg in (spec.get("arguments") or {}):
        p = cs_param_name(arg).lstrip("@")  # @class and class are one C# name
        if not NAME.match(arg):
            continue
        if p == CS_ARGS_LOCAL:
            errs.append(f"{q}: argument {arg!r} is the C# parameter {p}, the name of the builder's GateArgs local (CS0136): "
                        f"rename the argument")
        elif p in params:
            errs.append(f"{q}: argument {arg!r} is the C# parameter {p}, the parameter of {params[p]} too (CS0100): rename the argument")
        else:
            params[p] = f"argument {arg!r}"
    for arg, aspec in (spec.get("arguments") or {}).items():
        if not NAME.match(arg):
            errs.append(f"{q}: argument {arg!r} is not a Kiln name (lower camel case)")
        if not isinstance(aspec, dict) or aspec.get("type") not in ARG_TYPES:
            errs.append(f"{q}: argument {arg!r} needs a type ({', '.join(ARG_TYPES)})")
            continue
        if set(aspec) - ARG_KEYS:
            errs.append(f"{q}: argument {arg!r} takes {', '.join(sorted(ARG_KEYS))} only")
        if "required" in aspec and not isinstance(aspec["required"], bool):
            errs.append(f"{q}: argument {arg!r}: required is true or false")
        for k in ("min", "max"):
            if k in aspec and (aspec["type"] not in ("number", "int") or isinstance(aspec[k], bool) or not isinstance(aspec[k], (int, float))):
                errs.append(f"{q}: argument {arg!r}: {k} is a number of a number or int argument")
        if isinstance(aspec.get("min"), (int, float)) and isinstance(aspec.get("max"), (int, float)) and aspec["min"] > aspec["max"]:
            errs.append(f"{q}: argument {arg!r}: min is above max")
        vals = aspec.get("values")
        if aspec["type"] == "enum":
            if not isinstance(vals, list) or not vals or any(not isinstance(v, str) or not NAME.match(v) for v in vals) or len(set(vals)) != len(vals):
                errs.append(f"{q}: argument {arg!r}: an enum's values are Kiln names, each once")
        elif vals is not None:
            errs.append(f"{q}: argument {arg!r}: values are an enum's")
        if "doc" in aspec and not isinstance(aspec["doc"], str):
            errs.append(f"{q}: argument {arg!r}: doc is a string")
        if "csRequired" in aspec:
            if aspec["csRequired"] is not True:
                errs.append(f"{q}: argument {arg!r}: csRequired is true (or left out)")
            elif "csBuilder" not in spec:
                errs.append(f"{q}: argument {arg!r}: csRequired is for an argument of an action with a csBuilder")
            elif aspec.get("required", True):
                errs.append(f"{q}: argument {arg!r}: csRequired is for an argument the wire keeps optional (required: false): "
                            f"a required one is required in every builder already")
    rec = spec.get("receipt", {})
    if not isinstance(rec, dict) or any(not NAME.match(k) or v not in RECEIPT_TYPES for k, v in rec.items()):
        errs.append(f"{q}: receipt is an object of field name -> {', '.join(sorted(RECEIPT_TYPES))}")
    if "pending" in spec and not isinstance(spec["pending"], bool):
        errs.append(f"{q}: pending is true or false (the game finishes it in a later step)")
    if spec.get("state", "unproven") not in ("proven", "unproven"):
        errs.append(f"{q}: state is proven or unproven")
    if spec.get("reason") is not None and (spec.get("state", "unproven") != "unproven" or not isinstance(spec["reason"], str)):
        errs.append(f"{q}: reason is the text of an unproven action")
    return errs


def check_instance_fields(reg):
    """Each instance field: applies now, its holds and their cadence, holdLimit, save, replicates; structs only group fields."""
    errs = []
    for r in reg.rows:
        q = f"{reg.name}.{r.path}"
        sp = r.spec
        if r.applies != "now":
            errs.append(f"{q}: an instance field applies now (a live value)")
        if r.list_path:
            for k in INSTANCE_ONLY:
                if k in sp:
                    errs.append(f"{q}: {k} is the list's, not its elements'")
            continue
        holds = sp.get("holds", [])
        if not isinstance(holds, list) or any(h not in HOLD_KINDS for h in holds) or len(set(holds)) != len(holds):
            errs.append(f"{q}: holds is a list of {', '.join(HOLD_KINDS)} (each once), or []")
            holds = []
        if holds and (r.read_only or r.kind not in ("int", "float", "time", "bool", "enum")):
            errs.append(f"{q}: only a writable number, bool or enum takes holds")
        if holds and r.kind in ("bool", "enum") and set(holds) - {"pin"}:
            errs.append(f"{q}: a bool or enum is held by pin only")
        cad = sp.get("cadence")
        if holds and cad not in CADENCES:
            errs.append(f"{q}: a field with holds needs its cadence ({', '.join(CADENCES)})")
        if not holds and cad is not None:
            errs.append(f"{q}: cadence is for a field with holds")
        if sp.get("holdLimit") not in (None, "step"):
            errs.append(f"{q}: holdLimit is \"step\" (the game acts on the field inside one step) or absent")
        if "inStep" in sp and (sp["inStep"] is not True or not holds):
            errs.append(f"{q}: inStep is true (a hold can be applied inside the game's step) or absent, on a field with holds")
        if sp.get("save", "world") not in ("world", "session"):
            errs.append(f"{q}: save is world or session")
        if sp.get("replicates", "none") not in ("game", "kiln", "none"):
            errs.append(f"{q}: replicates is game, kiln or none")
    for r in reg.rows:
        st = r.spec.get("state", "unproven")
        if st not in ("proven", "unproven"):
            errs.append(f"{reg.name}.{r.path}: state is proven (a lab showed it) or unproven (writes refused, with a reason)")
        if r.spec.get("reason") is not None and (st != "unproven" or not isinstance(r.spec["reason"], str)):
            errs.append(f"{reg.name}.{r.path}: reason is the text of an unproven field")
    return errs


# ---------------------------------------------------------------- the asset registry (the Gate, DESIGN 6.1)

ASSET_KEYS = {"asset": "KILN_GATE_KEY_ASSET"}
ASSET_ONLY = ("holds", "cadence", "holdLimit", "inStep", "save", "replicates", "state", "reason")


def check_assets(d, name):
    """The asset registry's own keys: kind, key (asset), side; no entries, ids, raw paths, traits or actions (the binder's ids)."""
    errs = []
    need = ["registrySchema", "registry", "version", "stability", "doc", "kind", "key", "fields"]
    for k in need:
        if k not in d:
            errs.append(f"{name}: \"{k}\" is missing")
    allowed = set(need) | {"$schema", "experimentalId", "typeName", "side"}
    for k in d:
        if k not in allowed:
            errs.append(f"{name}: unknown key \"{k}\" (an asset registry has no entries, ids, raw paths, traits or actions: kiln.assets names its entries)")
    if d.get("registrySchema") != 1:
        errs.append(f"{name}: registrySchema must be 1")
    if not NAME.match(name or ""):
        errs.append(f"{name}: a registry name is lower camel case (Kiln names only)")
    if not re.match(r"^[0-9]+\.[0-9]+\.[0-9]+$", str(d.get("version", ""))):
        errs.append(f"{name}: version must be <major>.<minor>.<patch>")
    if d.get("stability") not in ("experimental", "stable"):
        errs.append(f"{name}: stability is experimental or stable")
    if d.get("stability") == "experimental" and not re.match(r"^KILNX[0-9]{3}$", str(d.get("experimentalId", ""))):
        errs.append(f"{name}: an experimental registry needs its experimentalId (KILNX0nn)")
    if "typeName" in d and not TYPE_NAME.match(str(d["typeName"])):
        errs.append(f"{name}: typeName must be a C# type name")
    if d.get("key") not in ASSET_KEYS:
        errs.append(f"{name}: key is asset (an asset registry's entries are asset ids)")
    if d.get("side", "both") not in ("both", "server", "client"):
        errs.append(f"{name}: side is both, server or client")
    return errs


def check_assets_fields(reg):
    """Each asset field: a layer (writable, set) or read-only; no holds or saves (layers are the mods' own: they come back with
    them at each start, D14); an applies of its own (restart for what the game reads once, now for what Kiln answers live)."""
    errs = []
    for r in reg.rows:
        q = f"{reg.name}.{r.path}"
        for k in ASSET_ONLY:
            if k in r.spec:
                errs.append(f"{q}: {k} is an instance field's (an asset field is a layer or read-only)")
        if not r.read_only and r.ops != "set":
            errs.append(f"{q}: a writable asset field is a layer: ops set")
        if not r.read_only and r.kind not in ("ref", "enum", "bool", "int", "float"):
            errs.append(f"{q}: a writable asset field is a plain value or a ref")
    return errs


def walk(reg, fields, prefix, applies, list_path, read_only, errors, known, side=None, joined=None):
    if not isinstance(fields, dict) or not fields:
        errors.append(f"{reg.name}.{prefix or '(root)'}: fields must be a non-empty object")
        return
    if side is None:
        side = reg.doc.get("side", "both") if not (reg.instance or reg.assets) else "both"
    # the C# properties of one type (this object's fields): a csName names no other one (a definitions registry's Kiln.Registry
    # type; Kiln.Gate's generated classes name a field's GateField after its key: check_gate_cs_names checks those)
    props = {}
    for key, spec in fields.items():
        if NAME.match(key) and isinstance(spec, dict) and not (reg.instance or reg.assets):
            name = str(spec.get("csName") or pascal(key))
            if name in props:
                errors.append(f"{reg.name}.{prefix}{key}: csName {name} is the C# property of {reg.name}.{prefix}{props[name]} too")
            props.setdefault(name, key)
    for key, spec in fields.items():
        path = f"{prefix}{key}"
        q = f"{reg.name}.{path}"
        if not NAME.match(key):
            errors.append(f"{q}: {key!r} is not a Kiln name (lower camel case, letters and digits)")
            continue
        if not isinstance(spec, dict):
            errors.append(f"{q}: a field is an object")
            continue
        for k in spec:
            if k not in FIELD_KEYS:
                errors.append(f"{q}: unknown key \"{k}\"")
        # Effective metadata belongs to the row, not to the source JSON (the latter also makes nested C# types).
        spec = dict(spec)
        if "side" not in spec and side != "both":
            spec["side"] = side
        if "joinedClient" not in spec and joined is not None:
            spec["joinedClient"] = joined
        field_side, field_joined = spec.get("side", "both"), spec.get("joinedClient", "unknown")
        t = spec.get("type")
        if t not in TYPES:
            errors.append(f"{q}: type {t!r} is not one of {', '.join(TYPES)}")
            continue
        # dev.32 G3b: a text leaf (the game's texts, localTexts): read-only, inside an instance registry's list only
        if t == "text" and not text_ok(reg, list_path, bool(spec.get("readOnly", read_only)), q, errors):
            continue
        a = spec.get("applies", applies)
        if a is None:
            errors.append(f"{q}: no applies (now, worldLoad or restart), on the field or its parent")
            a = "restart"
        elif a not in APPLIES:
            errors.append(f"{q}: applies {a!r} is not one of now, worldLoad, restart")
        if spec.get("side", "both") not in ("both", "server", "client"):
            errors.append(f"{q}: side is one of both, server, client")
        if "joinedClient" in spec and spec["joinedClient"] not in JOINED_CLIENT:
            errors.append(f"{q}: joinedClient is one of {', '.join(JOINED_CLIENT)}")
        if not (reg.instance or reg.assets):
            errors += ownership_errors(q, field_side, field_joined)
        ro = bool(spec.get("readOnly", read_only))
        if "transactional" in spec and (spec["transactional"] is not True or not reg.instance or ro or list_path or
                                        t not in ("int", "float", "time", "bool", "enum")):
            errors.append(f"{q}: transactional is true on a synchronously reversible writable instance scalar, or absent")
        if spec.get("optional") is not None and (t != "ref" or not isinstance(spec.get("optional"), bool)):
            errors.append(f"{q}: optional (true or false) is for ref fields only")
        for k in ("fixedLength", "lengthField", "lengthOffset"):
            if k in spec and t != "list":
                errors.append(f"{q}: {k} is for lists only")
        # C# only (not the field's contract): the enum value its C# property reads as null, so the property is the nullable of
        # an enum of the other values (loot.fixedRarity: none, the RegistryRarity? null)
        if "nullValue" in spec and (t != "enum" or spec["nullValue"] not in (spec.get("values") or [])):
            errors.append(f"{q}: nullValue is one of an enum field's values")
        if "typeName" in spec and not TYPE_NAME.match(str(spec["typeName"])):
            errors.append(f"{q}: typeName must be a C# type name")
        # C# only (not the field's contract): the C# property's name when it is not the field's (loot.fixedRarity is
        # ItemLootEntry.Rarity, so that dev.31's FixedRarity, another type, keeps its name beside it); a leaf's or a list's,
        # and an instance registry's struct's: the name of its nested class in Kiln.Gate (INT3d: creatureState's loot is
        # CreatureState.DeathLoot, not a public type Loot beside the blocks' Loot property)
        if "csName" in spec:
            if t == "struct" and not reg.instance:
                errors.append(f"{q}: csName is for a field with a value or a list (a struct's property and type follow its name)")
            elif not TYPE_NAME.match(str(spec["csName"])):
                errors.append(f"{q}: csName must be a C# member name")
        if t != "map":
            for k in ("keys", "tier", "addsKeys", "modAttributeKeys"):
                if k in spec:
                    errors.append(f"{q}: {k} is for a raw map only (the raw tier: a named field's meaning is proven)")
        if t == "map":
            # dev.32 R2d: a raw map, a registry's top-level field (never in a struct or a list's elements)
            if prefix or list_path:
                errors.append(f"{q}: a map is a top-level field of its registry, never in a struct or a list's elements")
                continue
            if spec.get("keys") not in MAP_KEYS:
                errors.append(f"{q}: a map names its keys (keys: {', '.join(MAP_KEYS)})")
            if spec.get("tier") not in TIERS:
                errors.append(f"{q}: a map is the raw tier (tier: raw): what a key means is not proven")
            # attr-gear R2 (items.configs): an absolute value of a key the entry lacks adds it (the live back-end builds it)
            if "addsKeys" in spec and not isinstance(spec["addsKeys"], bool):
                errors.append(f"{q}: addsKeys is true or false")
            if "modAttributeKeys" in spec and not isinstance(spec["modAttributeKeys"], bool):
                errors.append(f"{q}: modAttributeKeys is true or false")
            for k in ("min", "max", "values", "unit", "registry", "of", "fields", "formula", "maxItems", "minItems", "typeName"):
                if k in spec:
                    errors.append(f"{q}: {k} is not for a map (each key's value is the game's own kind, checked per entry)")
            ops = check_ops(q, spec, t, ro, errors)
            reg.rows.append(Row(reg.name, path, t, a, ops, ro, spec))
            continue
        if t == "struct":
            if "ops" in spec:
                errors.append(f"{q}: a struct has no ops (its fields have)")
            walk(reg, spec.get("fields"), path + ".", a, list_path, ro, errors, known, field_side, spec.get("joinedClient"))
            continue
        if t == "list":
            if list_path:
                errors.append(f"{q}: a list inside a list's elements is not supported")
                continue
            of = spec.get("of")
            if not isinstance(of, dict) or of.get("type") not in TYPES:
                errors.append(f"{q}: a list needs \"of\" (its element)")
                continue
            if of.get("type") == "text" and not text_ok(reg, path, bool(spec.get("readOnly", read_only)), q + "[]", errors):
                continue
            if of.get("type") == "list":
                errors.append(f"{q}: a list of lists is not supported")
                continue
            element_side = of.get("side", field_side)
            element_joined = of.get("joinedClient", spec.get("joinedClient"))
            if element_side not in ("both", "server", "client"):
                errors.append(f"{q}[]: side is one of both, server, client")
            if element_joined is not None and element_joined not in JOINED_CLIENT:
                errors.append(f"{q}[]: joinedClient is one of {', '.join(JOINED_CLIENT)}")
            if not (reg.instance or reg.assets):
                errors += ownership_errors(q + "[]", element_side, element_joined or "unknown")
            ops = check_ops(q, spec, "list", ro, errors)
            fixed = spec.get("fixedLength") is not None or spec.get("lengthField") is not None
            if spec.get("fixedLength") is not None and (not isinstance(spec["fixedLength"], int) or isinstance(spec["fixedLength"], bool) or spec["fixedLength"] < 1):
                errors.append(f"{q}: fixedLength is a whole number of at least 1")
            if spec.get("lengthOffset") is not None and (not isinstance(spec["lengthOffset"], int) or spec.get("lengthField") is None):
                errors.append(f"{q}: lengthOffset is a whole number beside lengthField")
            if spec.get("fixedLength") is not None and spec.get("lengthField") is not None:
                errors.append(f"{q}: fixedLength or lengthField, not both")
            if fixed and not ro and ops != "indexed":
                errors.append(f"{q}: a list of fixed length takes only indexed edits (ops indexed: {key}[i] with a value or a number op)")
            if ops == "indexed" and not fixed:
                errors.append(f"{q}: ops indexed is for a list of fixed length (fixedLength or lengthField)")
            if ops == "indexed" and of.get("type") not in ("int", "float", "time", "bool", "enum", "ref"):
                errors.append(f"{q}: ops indexed needs plain values")
            row = Row(reg.name, path, "list", a, ops, ro, spec, element=of["type"])
            if of["type"] != "struct":
                check_scalar(q + "[]", of, errors, known)
                if of["type"] in ("enum", "flags"):
                    row.enum_type = of.get("typeName") or reg.type_name + pascal(key) + "Value"
            check_range(q, {"maxItems": spec.get("maxItems"), "minItems": spec.get("minItems")}, errors, "maxItems", "minItems")
            if spec.get("minItems") is not None and (ops != "list" or spec.get("fixedLength") or spec.get("lengthField")):
                errors.append(f"{q}: minItems is for a list of ops list (a list that clear, remove and replace change)")
            if isinstance(spec.get("minItems"), int) and isinstance(spec.get("maxItems"), int) and spec["minItems"] > spec["maxItems"]:
                errors.append(f"{q}: minItems {spec['minItems']} is above maxItems {spec['maxItems']}")
            reg.rows.append(row)
            if of["type"] == "struct":
                walk(reg, of.get("fields"), path + "[].", a, path, ro, errors, known, element_side, element_joined)
            continue
        ops = check_ops(q, spec, t, ro, errors)
        check_scalar(q, spec, errors, known)
        row = Row(reg.name, path, t, a, ops, ro, spec, list_path=list_path or "")
        if t in ("enum", "flags"):
            row.enum_type = spec.get("typeName") or reg.type_name + pascal(path.replace("[]", ""))
        reg.rows.append(row)


def ownership_errors(q, side, joined):
    """Availability never silently implies personal ownership (or shared join participation)."""
    if joined == "localOnly" and side != "client":
        return [f"{q}: joinedClient localOnly requires side client (the client authors its own value)"]
    if side == "client" and joined not in ("localOnly", "unknown"):
        return [f"{q}: side client cannot declare joinedClient {joined}: use localOnly for a personal value or unknown"]
    if side == "server" and joined not in ("serverOnly", "unknown"):
        return [f"{q}: side server cannot declare joinedClient {joined}: no client copy exists"]
    return []


def text_ok(reg, list_path, ro, q, errors):
    """A text leaf (dev.32 G3b): the game's own texts in a Gate view (localTexts), so only read-only, only in an instance
    registry, only a list's element or a leaf of its elements (the Gate's descriptors have no text value; its lists read as
    JSON). Definitions registries name texts by id, never hold them."""
    ok = True
    if not reg.instance:
        errors.append(f"{q}: a text is a Gate instance registry's (a definitions registry names texts by id)")
        ok = False
    if not ro:
        errors.append(f"{q}: a text is read-only (a view of the game's texts)")
        ok = False
    if not list_path:
        errors.append(f"{q}: a text is a list's element or a leaf of a list's elements (read as JSON)")
        ok = False
    return ok


def check_ops(q, spec, t, ro, errors):
    ops = spec.get("ops")
    if ro:
        if ops not in (None, "none"):
            errors.append(f"{q}: a read-only field takes no ops (it has {ops!r})")
        return "none"
    if ops is None:
        errors.append(f"{q}: ops is missing ({' or '.join(OPS_FOR[t])})")
        return OPS_FOR[t][0]
    if ops not in OPS_FOR[t]:
        errors.append(f"{q}: ops {ops!r} does not fit a {t} ({' or '.join(OPS_FOR[t])})")
    return ops


def check_scalar(q, spec, errors, known, *, declared=False):
    t = spec.get("type")
    for k in ("min", "max"):
        if (spec.get(k) is not None or (declared and k in spec)) and t in ("bool", "enum", "flags", "ref"):
            errors.append(f"{q}: {k} is for numbers")
    if t in ("enum", "flags"):
        vals = spec.get("values")
        if not isinstance(vals, list) or not vals:
            errors.append(f"{q}: an {t} needs values")
        else:
            for v in vals:
                if not isinstance(v, str) or not NAME.fullmatch(v) or (declared and len(v) > 64):
                    errors.append(f"{q}: value {v!r} is not a Kiln name (lower camel case)")
            if len(set(map(str, vals))) != len(vals):
                errors.append(f"{q}: values repeat")
            if t == "flags" and len(vals) > 32:
                errors.append(f"{q}: at most 32 flags")
    if t == "ref":
        r = spec.get("registry")
        if r not in known:
            errors.append(f"{q}: ref names registry {r!r}, which Kiln does not know")
    check_range(q, spec, errors)


def check_range(q, spec, errors, *extra):
    lo, hi = spec.get("min"), spec.get("max")
    if spec.get("type") in NUMBERS and (lo is None or hi is None):
        errors.append(f"{q}: a number field needs min and max (the IR refuses values outside them)")
    for k, v in (("min", lo), ("max", hi)):
        if v is not None and (isinstance(v, bool) or not isinstance(v, (int, float))):
            errors.append(f"{q}: {k} must be a number")
    if isinstance(lo, (int, float)) and isinstance(hi, (int, float)) and lo > hi:
        errors.append(f"{q}: min {lo} is above max {hi}")
    for k in extra:
        v = spec.get(k)
        if v is not None and (not isinstance(v, int) or isinstance(v, bool) or v < 1):
            errors.append(f"{q}: {k} must be a whole number of at least 1")


# ---------------------------------------------------------------- the ids lock

LOCK_DOC = ("Every registry and field name Kiln's registry schemas have published, with its numeric id (schema.g.h's field "
            "ids), the version that published it and its contract (kind, applies, ops, read-only, range, values), and each "
            "registry's version history. Names and ids are never reused: a field that leaves its schema moves to \"retired\" "
            "(registrygen.py retire, only in a breaking step). Within one breaking line (0.<minor> while experimental, <major> "
            "from 1.0.0) a field may only be added, widen its range, append enum values or apply earlier; anything else needs "
            "the next breaking version and schema/registry/migrations/<registry>-<from>-<to>.json. Written by "
            "tools/registrygen/registrygen.py lock; never edit it by hand.")
APPLIES_RANK = {"now": 0, "worldLoad": 1, "restart": 2}


def read_lock(root):
    p = Path(root) / LOCK
    if not p.is_file():
        return {"format": 1, "registries": {}, "retiredRegistries": {}}
    return json.loads(p.read_text(encoding="utf-8"))


def write_lock(root, lock):
    p = Path(root) / LOCK
    p.parent.mkdir(parents=True, exist_ok=True)
    regs = lock.get("registries", {})
    regs = {k: regs[k] for k in sorted(regs, key=lambda k: regs[k]["id"])}
    for lr in regs.values():
        lr["fields"] = dict(sorted(lr.get("fields", {}).items(), key=lambda kv: kv[1]["id"]))
        lr["retired"] = dict(sorted(lr.get("retired", {}).items(), key=lambda kv: kv[1]["id"]))
    if lock.get("format", 1) >= 2:  # written only after the opt-in upgrade (lock --format 2), then kept
        out = _freeze().lock_document(lock, regs)
    else:
        out = {"format": 1, "doc": LOCK_DOC, "registries": regs, "retiredRegistries": lock.get("retiredRegistries", {})}
    p.write_text(json.dumps(out, indent=2) + "\n", encoding="utf-8")


def breaking_key(v):
    """The part of a version a breaking change must raise: the minor while 0.x (experimental), the major from 1.0.0."""
    t = vtuple(v)
    return (t[0],) if t[0] >= 1 else (0, t[1])


def next_breaking(v):
    t = vtuple(v)
    return f"{t[0] + 1}.0.0" if t[0] >= 1 else f"0.{t[1] + 1}.0"


def is_breaking_step(was, ver):
    return breaking_key(ver) > breaking_key(was)


def contract(row):
    """What a field promises: kind, applies, ops, ranges, shape and effective availability/ownership."""
    if row.kind == "function":
        s = row.spec
        c = {
            "kind": "function",
            "side": s.get("side", "both"),
            "stability": s.get("stability", "internal"),
            "symbol": s.get("symbol", ""),
            "modes": list(s.get("modes") or []),
            "taps": [t.get("name", "") for t in (s.get("taps") or []) if isinstance(t, dict)],
        }
        c.update(function_signature(s))
        return c
    s, el = row.spec, scalar_spec(row)
    c = {"kind": row.kind, "applies": row.applies, "ops": row.ops, "readOnly": row.read_only}
    if s.get("side", "both") != "both":
        c["side"] = s["side"]
    if s.get("joinedClient", "unknown") != "unknown":
        c["joinedClient"] = s["joinedClient"]
    if row.kind == "list":
        c["element"] = row.element
    for k in ("min", "max"):
        if el.get(k) is not None:
            c[k] = el[k]
    if el.get("type") in ("enum", "flags"):
        c["values"] = list(el.get("values", []))
    if s.get("optional"):
        c["optional"] = True
    for k in ("maxItems", "minItems", "fixedLength", "lengthField", "lengthOffset"):
        if s.get(k) is not None:
            c[k] = s[k]
    if row.kind == "map":  # dev.32 R2d: its keys and tier are its contract (another keys or tier is a breaking change)
        c["keys"], c["tier"] = s.get("keys"), s.get("tier")
        if s.get("addsKeys"):
            c["addsKeys"] = True  # attr-gear R2: taking it away again is breaking
    return c


CONTRACT_KEYS = ("kind", "applies", "ops", "readOnly", "element", "min", "max", "values", "optional", "maxItems", "minItems",
                 "fixedLength", "lengthField", "lengthOffset", "keys", "tier", "addsKeys", "side", "joinedClient")
# The signature half of a function's contract (since gameFunctions 0.1.8): what generated bindings and taps depend on.
# Any change to one of these is breaking; a lock written before they were recorded takes them as an addition.
FUNCTION_SIGNATURE_KEYS = ("thread", "params", "returns", "returnSize", "stackArgs", "tapMasks")
FUNCTION_CONTRACT_KEYS = ("kind", "side", "stability", "symbol", "modes", "taps") + FUNCTION_SIGNATURE_KEYS
# What a function without a single mode records but promises to nobody: it can be neither called nor hooked, only its taps
# can. Its first modes may come with these put right; from then on they are as strict as everything else.
FUNCTION_FIRST_MODES_KEYS = ("params", "returns", "returnSize", "stackArgs", "sret", "parameterOptions", "order")


def first_modes(old, new):
    """Whether a function gets its first modes: none before, some now."""
    return old.get("modes") == [] and bool(new.get("modes"))


def _gf_bindings(items):
    return [f"{b.get('name', '')}:{b.get('type', '')}@{b.get('reg', '')}" for b in (items or []) if isinstance(b, dict)]


def function_signature(s):
    """A function's signature as ids.lock records it: thread, each param as name:type@reg, the return type and its sret
    size, the stack argument count, and per tap its mode, checked flag and read/write bindings (the register masks)."""
    sig = {
        "thread": s.get("thread", "any"),
        "params": _gf_bindings(s.get("params")),
        "returns": s.get("returns", "void"),
        "returnSize": int(s.get("returnSize") or 0),
        "stackArgs": int(s.get("stackArgs") or 0),
        "tapMasks": [
            {"name": t.get("name", ""), "mode": t.get("mode", "observe"), "checked": bool(t.get("checked", False)),
             "reads": _gf_bindings(t.get("reads")), "writes": _gf_bindings(t.get("writes"))}
            for t in (s.get("taps") or []) if isinstance(t, dict)
        ],
    }
    return sig
GF_STABILITY_RANK = {"internal": 0, "service": 1, "advanced": 2}


def contract_change(old, new):
    """(additive changes, breaking changes) between two contracts of one field, in words."""
    if old.get("kind") == "function" or new.get("kind") == "function":
        add, brk = [], []
        if old.get("kind") != new.get("kind"):
            brk.append(f"kind {old.get('kind')!r} -> {new.get('kind')!r}")
            return add, brk
        os, ns = old.get("side", "both"), new.get("side", "both")
        if os != ns:
            if ns == "both" and os in ("server", "client"):
                add.append(f"side {os} -> {ns}")
            else:
                brk.append(f"side {os!r} -> {ns!r}")
        ost, nst = old.get("stability", "internal"), new.get("stability", "internal")
        if ost != nst:
            if GF_STABILITY_RANK.get(nst, -1) > GF_STABILITY_RANK.get(ost, -1):
                add.append(f"stability {ost} -> {nst}")
            else:
                brk.append(f"stability {ost!r} -> {nst!r}")
        if old.get("symbol") != new.get("symbol"):
            brk.append(f"symbol {old.get('symbol')!r} -> {new.get('symbol')!r}")
        om, nm = list(old.get("modes") or []), list(new.get("modes") or [])
        if om != nm:
            if set(om).issubset(set(nm)):
                added = [m for m in nm if m not in om]
                add.append(f"modes + {', '.join(added)}" if added else "modes reordered")
            else:
                brk.append(f"modes {om!r} -> {nm!r}")
        ot, nt = list(old.get("taps") or []), list(new.get("taps") or [])
        if ot != nt:
            if nt[:len(ot)] == ot and len(nt) > len(ot):
                add.append(f"taps + {', '.join(nt[len(ot):])}")
            else:
                brk.append(f"taps {ot!r} -> {nt!r}")
        for k in FUNCTION_SIGNATURE_KEYS:
            if k not in new:
                continue
            if k not in old:
                add.append(f"{k} recorded")  # a lock from before the signature was part of the contract
                continue
            a, b = old[k], new[k]
            if a == b:
                continue
            if k == "tapMasks" and isinstance(a, list) and isinstance(b, list) and b[:len(a)] == a:
                add.append(f"tapMasks + {', '.join(str(x.get('name')) for x in b[len(a):])}")  # a new tap, as above
            elif k in FUNCTION_FIRST_MODES_KEYS and first_modes(old, new):
                add.append(f"{k} {a!r} -> {b!r} (with its first modes)")
            else:
                brk.append(f"{k} {a!r} -> {b!r}")
        return add, brk
    add, brk = [], []
    for k in CONTRACT_KEYS:
        a, b = old.get(k), new.get(k)
        if k == "side":
            a, b = old.get(k, "both"), new.get(k, "both")
        elif k == "lengthOffset":
            # Native FieldSpec and the generated catalogs use zero when omitted.
            a, b = old.get(k, 0), new.get(k, 0)
        elif k == "joinedClient":
            b = new.get(k, "unknown")
            # Legacy locks never recorded visibility. Keep their existing shared timing; a new personal
            # declaration is an ownership change, not an additive marker. Non-default sides are recorded.
            newly_personal = b == "localOnly" and new.get("side") == "client"
            a = old.get(k, "unknown" if newly_personal else b)
        if a == b:
            continue
        if k == "min" and a is not None and b is not None and b < a:
            add.append(f"min {a} -> {b}")
        elif k == "max" and a is not None and b is not None and b > a:
            add.append(f"max {a} -> {b}")
        elif k == "maxItems" and a is not None and (b is None or b > a):
            add.append(f"maxItems {a} -> {b}")
        elif k == "minItems" and a is not None and (b is None or b < a):
            add.append(f"minItems {a} -> {b}")
        elif k == "values" and a is not None and b is not None and b[:len(a)] == a:
            add.append(f"values + {', '.join(b[len(a):])}")
        elif k == "applies" and a in APPLIES_RANK and b in APPLIES_RANK and APPLIES_RANK[b] < APPLIES_RANK[a]:
            add.append(f"applies {a} -> {b}")
        # a read-only field that becomes writable promises more and breaks no reader (dev.32 round 3: creatures.tameable,
        # creatures.favoriteBait): its ops go from none to the ops of its type
        elif k == "readOnly" and a is True and b is False:
            add.append("readOnly true -> false (now writable)")
        elif k == "ops" and a == "none" and old.get("readOnly") is True and new.get("readOnly") is False:
            add.append(f"ops none -> {b}")
        elif k == "ops" and a == "set" and b == "number" and new.get("kind") in (*NUMBERS, "map"):
            # ir.cpp value_ops still takes an absolute set. Number also admits relative edits.
            add.append("ops set -> number")
        else:
            brk.append(f"{k} {a!r} -> {b!r}")
    return add, brk


def migration_names(lr, frm, to):
    """A migration can refer to older published names, but its destination must exist at that step."""
    records = lr["retired"] | lr["fields"]
    before, after = vtuple(frm), vtuple(to)
    old = {p for p, f in records.items() if vtuple(f["since"]) <= before}
    new = {p for p, f in records.items() if vtuple(f["since"]) <= after
           and (p not in lr["retired"] or vtuple(f["retiredIn"]) > after)}
    return old, new


def migration_path(name, frm, to):
    return f"{MIGRATIONS_DIR}/{name}-{frm}-{to}.json"


def migration_errors(root, name, frm, to, old_names, new_names):
    rel = migration_path(name, frm, to)
    p = Path(root) / rel
    if not p.is_file():
        return [f"{name}: the breaking step {frm} -> {to} ships {rel} (ids and fields old -> new)"]
    try:
        m = json.loads(p.read_text(encoding="utf-8"))
    except (OSError, ValueError) as e:
        return [f"{name}: {rel} is not JSON ({e})"]
    return check_migration(m, name, frm, to, old_names, new_names)


def check_migration(m, name, frm, to, old_names, new_names):
    """Check a pending or published step against the names available at its endpoints."""
    rel = migration_path(name, frm, to)
    errs = []
    if not isinstance(m, dict) or m.get("registry") != name or m.get("from") != frm or m.get("to") != to \
            or not isinstance(m.get("ids"), dict) or not isinstance(m.get("fields"), dict):
        return [f"{name}: {rel} is {{\"registry\": \"{name}\", \"from\": \"{frm}\", \"to\": \"{to}\", \"ids\": {{old: new}}, \"fields\": {{old: new}}}}"]
    for old, new in m["ids"].items():
        for i in (old, new):
            if not isinstance(i, str) or not KILN_ID.fullmatch(i):
                errs.append(f"{name}: {rel}: {i!r} is not a Kiln id (lower case <namespace>:<name>)")
    for old, new in m["fields"].items():
        if old not in old_names:
            errs.append(f"{name}: {rel}: field {old!r} was not published before {to}")
        if old in new_names:
            # ir.cpp Renamer::field leaves a current name alone, even if a migration names it.
            errs.append(f"{name}: {rel}: cannot rename field {old!r} while it still exists at {to}")
        if not isinstance(new, str) or new not in new_names:
            errs.append(f"{name}: {rel}: field {old!r} -> {new!r}: the schema {to} has no field {new!r}")
        elif ("[]." in old) != ("[]." in new):
            errs.append(f"{name}: {rel}: field {old!r} -> {new!r}: a list element rename must preserve the index")
    return errs


def transition(model, lock):
    """(refusals, pending): what the schemas may not do to the lock, and what 'lock' still has to record. Format 1 (the 0.x
    tool) keeps its rules for experimental registries, refuses a stable registry at 1.x and any stable declared registry
    (format 2 records those), and lets no stable registry take a breaking step; format 2 adds freeze.py's rules (stability,
    the freeze step, registry contracts, actions, declared registries, the lock's own integrity)."""
    refuse, pending = list(model.errors), []
    fmt = lock.get("format", 1)
    if type(fmt) is not int or fmt not in (1, 2):
        refuse.append(f"ids.lock.json: format {fmt!r} is not one this registrygen.py reads (1, or 2 from the registry freeze)")
        return refuse, pending
    fz = _freeze()
    v2 = fmt == 2
    malformed = fz.integrity_errors(lock, model)
    if malformed or (v2 and refuse):
        return refuse + malformed, pending  # preserve format 1's independent signature diagnostics
    regs = lock.get("registries", {})
    for name in sorted(lock.get("retiredRegistries", {})):
        if name in model.registries:
            refuse.append(f"{name}: the registry name was retired and is never reused")
    for name in sorted(regs):
        if name not in model.registries:
            refuse.append(f"{name}: in ids.lock.json but no schema file: a registry is never removed, only retired")
    for name, reg in model.registries.items():
        lr = regs.get(name)
        stable = reg.doc.get("stability") == "stable"
        if not v2 and stable:  # an experimental registry at 1.x keeps the 0.x tool's rules (its major is its breaking line)
            high = [v for v in (reg.version, (lr or {}).get("version", "0.0.0")) if vtuple(v)[0] >= 1]
            if high:
                refuse.append(f"{name}: version {high[0]} of a stable registry is the stable 1.x line, which ids.lock.json "
                              f"records from format 2 on (the stable rules): run tools/registrygen/registrygen.py lock "
                              f"--format 2 first")
                continue
        if lr is None:
            pending.append(f"{name}: the registry is not in ids.lock.json (run tools/registrygen/registrygen.py lock)")
            pending += [f"{r.qualified}: not in ids.lock.json (run tools/registrygen/registrygen.py lock)" for r in reg.rows]
            if v2:
                refuse += fz.new_registry_errors(name, reg.version, reg.doc.get("stability"))
            continue
        fields, retired = lr.get("fields", {}), lr.get("retired", {})
        was, ver = lr.get("version", "0.0.0"), reg.version
        history = lr.get("history", [{"version": was}])
        new_names = {r.path for r in reg.rows}
        # every breaking step of the history ships its migration
        for a, b in zip(history, history[1:]):
            if b.get("breaking"):
                frm, to = a["version"], b["version"]
                refuse += migration_errors(model.root, name, frm, to, *migration_names(lr, frm, to))
        if vtuple(ver) < vtuple(was):
            refuse.append(f"{name}: version {ver} is below the published {was}")
            continue
        if v2:
            refuse += fz.stability_errors(name, lr, ver, reg.doc.get("stability"))
            stable = stable or lr.get("stability") == "stable"
        freeze = v2 and fz.is_freeze_step(was, ver)  # 0.x -> 1.0.0: additive only, no migration
        step = is_breaking_step(was, ver) and not freeze
        if step and stable:
            refuse.append(f"{name}: a stable registry takes no breaking step ({was} -> {ver}), with a migration or without: a "
                          f"change that needs one is a new registry")
        elif step:
            refuse += migration_errors(model.root, name, was, ver, set(fields) | set(retired), new_names)
        changed = False
        for r in reg.rows:
            if r.path in retired:
                refuse.append(f"{r.qualified}: the name was retired in {retired[r.path].get('retiredIn')} and is never reused")
            elif r.path not in fields:
                changed = True
                pending.append(f"{r.qualified}: not in ids.lock.json (run tools/registrygen/registrygen.py lock)")
            else:
                if v2:
                    ckeys = fz.FUNCTION_KEYS if r.kind == "function" else fz.FIELD_KEYS
                else:
                    ckeys = FUNCTION_CONTRACT_KEYS if r.kind == "function" else CONTRACT_KEYS
                old = {k: v for k, v in fields[r.path].items() if k in ckeys}
                if error := stable_id_error(lock, r):
                    refuse.append(error)
                current = fz.field_contract(r, reg) if v2 else contract(r)
                add, brk = fz.field_change(old, current) if v2 else contract_change(old, current)
                if brk and (stable or freeze):
                    refuse.append(fz.breaking_refusal(r.qualified, brk, freeze, stable))
                elif brk and not step:
                    refuse.append(f"{r.qualified}: {'; '.join(brk)} is a breaking change: it needs version "
                                  f"{next_breaking(was)} and a migration (now {ver})")
                if add or brk:
                    changed = True
                    pending.append(f"{r.qualified}: changed ({'; '.join(add + brk)}): run tools/registrygen/registrygen.py lock")
                elif not fz.matches_record(old, current, v2, reg.function):
                    pending.append(f"{r.qualified}: refresh the field contract in ids.lock.json (run tools/registrygen/registrygen.py lock)")
        if v2:  # the registry's own contract and its actions (format 2 records them)
            contract_now = fz.registry_contract(reg)
            for what, add, brk in fz.registry_changes(lr, reg, contract_now):
                if brk and (stable or freeze):
                    refuse.append(fz.breaking_refusal(f"{name} ({what})", brk, freeze, stable))
                elif brk and not step:
                    refuse.append(f"{name}: {'; '.join(brk)} ({what}) is a breaking change: it needs version "
                                  f"{next_breaking(was)} and a migration (now {ver})")
                if add or brk:
                    changed = True
                    pending.append(f"{name}: the {what} changed ({'; '.join(add + brk)}): run tools/registrygen/registrygen.py lock")
                elif what == "contract" and lr["contract"] != contract_now:
                    # A redundant csName or reordered text slots change the record, not the API.
                    # Keep the exact record readable as the next release's baseline.
                    pending.append(f"{name}: refresh the contract in ids.lock.json (run tools/registrygen/registrygen.py lock)")
        if reg.instance and isinstance(reg.doc.get("actions"), dict):
            for action in sorted(reg.doc["actions"].keys() & retired.keys()):
                refuse.append(f"{name}.{action}: the action reuses a retired field name")
        for p, _ in alias_rows(reg):  # EMBER Q2: an alias is a name too, and a retired name is never used again
            if p in retired:
                refuse.append(f"{name}.{p}: the alias reuses a name retired in {retired[p].get('retiredIn')}: never reused")
        for path in sorted(fields):
            if path not in new_names:
                if stable:
                    refuse.append(f"{name}.{path}: in ids.lock.json but not in the schema: a stable registry keeps every field")
                else:
                    refuse.append(f"{name}.{path}: in ids.lock.json but not in the schema: removed without being retired "
                                  f"(only in a breaking step: registrygen.py retire {name}.{path} {next_breaking(was) if not step else ver})")
        if changed and ver == was:
            what = {p.split(':')[0] for p in pending if p.startswith(name + '.')}
            what |= {p.split(' changed (')[0].replace(': the ', "'s ") for p in pending if p.startswith(name + ': the ')}
            refuse.append(f"{name}: the schema changed ({', '.join(sorted(what))}) without a version bump (now {ver})")
        elif ver != was and not changed and not step:
            pending.append(f"{name}: version {ver} is not recorded (run tools/registrygen/registrygen.py lock)")
        elif step:
            pending.append(f"{name}: the breaking step {was} -> {ver} is not recorded (run tools/registrygen/registrygen.py lock)")
    declared_refuse, declared_pending = fz.declared_transition(model, lock, v2)
    return refuse + declared_refuse, pending + declared_pending


def lock_errors(model, lock):
    refuse, pending = transition(model, lock)
    return refuse + pending


def update_lock(root, fmt=None):
    """Record the schemas in ids.lock.json. The lock keeps its format; fmt=2 is the opt-in upgrade of a current format-1 lock
    (freeze.py: nothing but format 2's records is added, so no generated output changes), and no lock goes back to format 1."""
    m = load(root)
    lock = read_lock(root)
    have = lock.get("format", 1)
    if fmt is not None and fmt not in (1, 2):
        raise LockError(f"ids.lock.json is not changed: --format is 1 or 2, not {fmt}")
    if fmt is not None and fmt < have:
        raise LockError(f"ids.lock.json is not changed: it is format {have}, and a lock never goes back to format {fmt}")
    if fmt == 2 and have == 1:
        refuse, pending = transition(m, lock)
        if refuse or pending:
            raise LockError("ids.lock.json is not changed: the upgrade to format 2 takes a current format-1 lock (run "
                            "tools/registrygen/registrygen.py lock first, then lock --format 2):\n  " +
                            "\n  ".join(refuse + pending))
        new = _freeze().upgrade(m, lock)
        refuse, pending = transition(m, new)
        if refuse or pending:  # the upgrade records what is there: anything else is this tool's bug
            raise LockError("ids.lock.json is not changed: the format-2 lock would not hold the tree:\n  " +
                            "\n  ".join(refuse + pending))
        write_lock(root, new)
        return read_lock(root)
    v2 = have >= 2
    refuse, _ = transition(m, lock)
    if refuse:
        raise LockError("ids.lock.json is not changed:\n  " + "\n  ".join(refuse))
    regs = lock.setdefault("registries", {})
    lock.setdefault("retiredRegistries", {})
    used_reg = [r["id"] for r in regs.values()] + [r.get("id", 0) for r in lock["retiredRegistries"].values()]
    for name, reg in m.registries.items():
        lr = regs.get(name)
        if lr is None:
            nid = max(used_reg, default=0) + 1
            used_reg.append(nid)
            lr = regs[name] = {"id": nid, "version": reg.version, "since": reg.version,
                               "history": [{"version": reg.version}], "fields": {}, "retired": {}}
        if reg.instance:
            lr["kind"] = "instance"  # the Gate's instance registry (no regmap rows, not the stage's)
        elif reg.assets:
            lr["kind"] = "assets"  # the Gate's asset registry (kiln.assets' binder; no regmap rows, not the stage's)
        elif reg.function:
            lr["kind"] = "function"  # the Gate's function registry (kiln.gate.functions; no regmap rows)
        else:
            lr.pop("kind", None)
        fields, retired = lr.setdefault("fields", {}), lr.setdefault("retired", {})
        history = lr.setdefault("history", [{"version": lr.get("version", reg.version)}])
        used = [f["id"] for f in fields.values()] + [f["id"] for f in retired.values()]
        for r in reg.rows:
            previous = fields.get(r.path)
            if previous is None:
                nid = max(used, default=0) + 1
                used.append(nid)
                fields[r.path] = {"id": nid, "since": reg.version}
            if error := stable_id_error(lock, r):
                raise LockError(error)
            entry = {"id": fields[r.path]["id"], "since": fields[r.path]["since"]}
            current = _freeze().field_contract(r, reg) if v2 else contract(r)
            if not v2 and r.kind != "function" and previous is not None and "joinedClient" not in previous and "side" not in previous:
                if not contract_change(previous, current)[1]:
                    current.pop("joinedClient", None)
            entry.update(current)
            fields[r.path] = entry
        if reg.version != lr.get("version"):
            if v2:  # the freeze step 0.x -> 1.0.0 is recorded as such, never as a breaking step
                history.append(_freeze().history_entry(lr.get("version", "0.0.0"), reg.version))
            else:
                step = is_breaking_step(lr.get("version", "0.0.0"), reg.version)
                history.append({"version": reg.version, **({"breaking": True} if step else {})})
            lr["version"] = reg.version
    if v2:
        _freeze().record(m, lock)
    errors = _freeze().integrity_errors(lock)
    if errors:
        raise LockError("ids.lock.json is not changed:\n  " + "\n  ".join(errors))
    write_lock(root, lock)
    return read_lock(root)


def retire(root, qualified, version):
    """Move a field that left its schema to the lock's "retired" list: only in a breaking step of an experimental registry
    (a stable one keeps every field; the freeze step is additive only). kiln:<name>.<field> retires a declared registry's
    field (format 2)."""
    lock = read_lock(root)
    v2 = lock.get("format", 1) >= 2
    if qualified.startswith("kiln:"):
        if not v2:
            raise LockError(f"{qualified}: a declared registry's fields are recorded by ids.lock.json format 2 "
                            f"(tools/registrygen/registrygen.py lock --format 2)")
        _freeze().retire_declared(lock, qualified, version)
        write_lock(root, lock)
        return
    name, _, path = qualified.partition(".")
    lr = lock.get("registries", {}).get(name)
    if lr is None or path not in lr.get("fields", {}):
        raise LockError(f"{qualified}: not a published field")
    schema = Path(root) / SCHEMA_DIR / f"{name}.json"
    try:
        now = json.loads(schema.read_text(encoding="utf-8")).get("stability") if schema.is_file() else None
    except ValueError:
        now = None
    if lr.get("stability") == "stable" or now == "stable":
        raise LockError(f"{qualified}: {name} is stable: a stable registry keeps every field (a change that needs a retired "
                        f"name is a new registry)")
    was = lr.get("version", "0.0.0")
    history = lr.get("history", [{"version": was}])
    same_step = version == was and history and history[-1].get("breaking") and history[-1]["version"] == version
    if v2 and vtuple(was)[0] == 0 and vtuple(version)[0] >= 1:
        raise LockError(f"{qualified}: the freeze step ({was} -> {version}) is additive only: retire the field in a 0.x "
                        f"breaking step ({next_breaking(was)}, with its migration) first")
    if not (is_breaking_step(was, version) or same_step):
        raise LockError(f"{qualified}: a field is retired only in a breaking step: version {next_breaking(was)} "
                        f"(with its migration), not {version}")
    f = lr["fields"].pop(path)
    lr.setdefault("retired", {})[path] = {"id": f["id"], "since": f["since"], "retiredIn": version}
    write_lock(root, lock)


def field_id(lock, row):
    lr = lock["registries"][row.registry]
    return (lr["id"] << 16) | lr["fields"][row.path]["id"]


def stable_id_error(lock, row):
    if row.kind == "function" and row.spec.get("stableId") is not None:
        expected = field_id(lock, row)
        if row.spec["stableId"] != expected:
            return f"{row.qualified}: stableId {row.spec['stableId']} does not match locked id {expected} (0x{expected:08x})"
    return None


def ordered(model, lock):
    return [model.registries[n] for n in sorted(model.registries, key=lambda n: lock["registries"][n]["id"])]


# ---------------------------------------------------------------- shared helpers

def num_text(v):
    # a type's own limit (difficulty's float32 bounds, 3.4028234663852886e+38) as a float's text, not its 39 digits
    if isinstance(v, float) and abs(v) >= 1e15:
        return repr(v)
    return str(int(v)) if isinstance(v, (int, float)) and float(v).is_integer() else str(v)


def range_text(spec):
    lo, hi = spec.get("min"), spec.get("max")
    if lo is None and hi is None:
        return ""
    return f" {num_text(lo) if lo is not None else ''}..{num_text(hi) if hi is not None else ''}"


def scalar_spec(row):
    """The spec that holds a row's values, range and unit (a list's element, else the row's own)."""
    if row.kind == "list" and row.element != "struct":
        return row.spec["of"]
    return row.spec


def type_text(row):
    s = row.spec
    if row.kind == "list":
        of = s["of"]
        el = of["type"]
        if el == "ref":
            el = f"ref {of.get('registry')}"
        elif el in ("enum", "flags"):
            el = f"{el} ({', '.join(of.get('values', []))})"
        elif el == "struct":
            el = "entries"
        else:
            el = el + range_text(of)
        if s.get("fixedLength"):
            return f"list of {el}, exactly {s['fixedLength']}"
        if s.get("lengthField"):
            off = int(s.get("lengthOffset") or 0)
            return f"list of {el}, as long as {s['lengthField']}" + (f" + {off}" if off else "")
        return f"list of {el}" + (f", at least {s['minItems']}" if s.get("minItems") else "") + \
            (f", at most {s['maxItems']}" if s.get("maxItems") else "")
    if row.kind == "ref":
        return f"ref {s.get('registry')}" + (", optional" if s.get("optional") else "")
    if row.kind == "map":
        if s.get("modAttributeKeys"):
            return "map: config id (0x and 8 hex digits), or a mod attribute's key (mymod:name), to the config's own kind, raw"
        return "map: config id (0x and 8 hex digits) to the config's own kind, raw"
    if row.kind in ("enum", "flags"):
        return f"{row.kind} ({', '.join(s.get('values', []))})"
    unit = f" {s['unit']}" if s.get("unit") else ""
    return f"{row.kind}{unit}{range_text(s)}"


def inherited_formula(reg, row):
    """A struct's formula (items.armor: gear.armor) holds for its leaves."""
    node = reg.doc["fields"]
    found = ""
    for p in row.path.replace("[]", "").split("."):
        spec = node.get(p) if isinstance(node, dict) else None
        if not isinstance(spec, dict):
            break
        found = spec.get("formula", found)
        node = spec.get("fields") or (spec.get("of") or {}).get("fields") or {}
    return found


def cstr(s):
    return json.dumps(s or "")


def cnum(v):
    if v is None:
        return "0.0"
    r = repr(float(v))
    return r if ("e" in r or "." in r) else r + ".0"


def ident(path):
    return path.replace("[]", "").replace(".", "_")


# ---------------------------------------------------------------- native

NATIVE_KIND = {"map": "Map", "int": "Int", "float": "Float", "bool": "Bool", "enum": "Enum", "flags": "Flags", "ref": "Ref",
               "time": "Time", "list": "List", "struct": "Struct"}


def migration_steps(model, lock):
    """The id migrations of every registry's breaking steps in ids.lock.json's history, oldest first per registry:
    (registry, from, to, {"ids": {old: new}, "fields": {old: new}}). kiln.content applies them to edits (schema.g.h kRenames)."""
    steps = []
    for reg in ordered(model, lock):
        lr = lock.get("registries", {}).get(reg.name, {})
        history = lr.get("history", [{"version": lr.get("version", reg.version)}])
        for a, b in zip(history, history[1:]):
            if not b.get("breaking"):
                continue
            p = Path(model.root) / migration_path(reg.name, a["version"], b["version"])
            if p.is_file():
                m = json.loads(p.read_text(encoding="utf-8"))
                steps.append((reg.name, a["version"], b["version"], m))
    return steps


def render_native(model, lock):
    out = ["// SPDX-License-Identifier: MIT",
           "// Generated by tools/registrygen/registrygen.py from schema/registry/*.json and ids.lock.json. Do not edit.",
           "// The registries' Kiln fields for kiln.content's registry stage: one row per field (a scalar leaf, a list, a leaf",
           "// of a list's elements \"inputs[].count\"), with its permanent id ((registry id << 16) | field id, never reused),",
           "// type, range, ops and applies. schema_ir.h turns it into the edit IR's descriptor (ir.h).",
           "#pragma once",
           "#include <cstddef>",
           "#include <cstdint>",
           "",
           "namespace kc::registry::gen {",
           "",
           "enum class Kind : uint8_t { Int, Float, Bool, Enum, Flags, Ref, Time, List, Struct, Map };",
           "enum class Applies : uint8_t { Now = 1, WorldLoad = 2, Restart = 3 };  // KILN_REGISTRY_APPLIES_*",
           "enum class Ops : uint8_t { None, Set, Number, List, Indexed };  // Indexed: a list of fixed length, edited per element",
           "enum class Side : uint8_t { Both, Server, Client };",
           "",
           "struct Field {",
           "    uint32_t id;           // permanent: (registry id << 16) | field id (schema/registry/ids.lock.json)",
           "    const char* registry;",
           "    const char* path;      // \"maxStack\", \"damage.fire\", \"inputs\", \"inputs[].count\"",
           "    Kind kind;",
           "    Kind element;          // a list: its elements' kind (else the same as kind)",
           "    bool has_min, has_max;",
           "    double min, max;       // a number's (a list of numbers: its elements') range",
           "    uint32_t max_items;    // a list: at most this many (0: no limit)",
           "    const char* values;    // enum / flags (or a list's): Kiln names joined by '|'",
           "    const char* ref;       // ref (or a list of refs): the registry",
           "    const char* list;      // a leaf of a list's elements: the list's path",
           "    bool read_only;",
           "    Applies applies;",
           "    Ops ops;",
           "    const char* unit;",
           "    const char* formula;",
           "    bool optional;         // a ref that may be absent (cleared)",
           "    uint32_t fixed_length; // a list of exactly this many elements (0: see length_field, or not fixed)",
           "    const char* length_field;  // a list as long as this field's value + length_offset (\"\": none)",
           "    int32_t length_offset;",
           "    Side side = Side::Both;  // which game process reads the field",
           '    const char* joined_client = "unknown";  // additive schema metadata, not local applies',
           "    bool raw = false;      // a raw map (dev.32 R2d, kind Map): the raw tier, what a key means is not proven",
           "    bool adds_keys = false;  // a raw map whose absent keys an absolute value adds (attr-gear R2, items.configs)",
           "};",
           "",
           "struct Registry {",
           "    uint16_t id;",
           "    const char* name;",
           "    const char* version;",
           "    bool experimental;",
           "    bool add;",
           "    const char* remove;    // \"\" (entries cannot be removed), \"hidden\", \"disabled\"",
           "    bool raw;",
           "    size_t first, count;   // its rows in kFields",
           "    uint32_t edits_per_call;  // edits of this registry one call takes (schema editsPerCall; 4096 when not declared)",
           "    const char* add_doc;     // why entries are not added (entry.addDoc), \"\" when the schema says nothing",
           "    const char* remove_doc;  // why entries are not removed, or what a remove means (entry.removeDoc)",
           "    const char* texts = \"\";  // the shown texts an added entry takes (entry.texts, 32.37), \"|\"-separated: \"name|description\"",
           "};",
           "",
           "inline constexpr uint32_t kRegistrySchema = 1;",
           ""]
    rows, regs = [], []
    for reg in ordered(model, lock):
        first = len(rows)
        rows += [(reg, r) for r in reg.rows]
        d = reg.doc
        regs.append(f"    {{{lock['registries'][reg.name]['id']}, {cstr(reg.name)}, {cstr(reg.version)}, "
                    f"{'true' if d.get('stability') == 'experimental' else 'false'}, "
                    f"{'true' if d['entry'].get('add') else 'false'}, {cstr(d['entry'].get('remove') or '')}, "
                    f"{'true' if d.get('raw') == 'allowed' else 'false'}, {first}, {len(reg.rows)}, {reg.edits_per_call}u, "
                    f"{cstr(d['entry'].get('addDoc') or '')}, {cstr(d['entry'].get('removeDoc') or '')}"
                    + (f", {cstr('|'.join(d['entry']['texts']))}" if d['entry'].get('texts') else "") + "},")
    out.append("inline constexpr Registry kRegistries[] = {")
    out += regs
    out += ["};", "", "inline constexpr Field kFields[] = {"]
    for reg, r in rows:
        s, el = r.spec, scalar_spec(r)
        values = "|".join(el.get("values", [])) if el.get("type") in ("enum", "flags") else ""
        ref = el.get("registry", "") if el.get("type") == "ref" else ""
        side = s.get("side", "both")
        side_init = (f", Side::{pascal(side)}, {cstr(s.get('joinedClient', 'unknown'))}" + (", true" if s.get("tier") == "raw" else "") +
                     (", true" if s.get("addsKeys") else ""))
        out.append(f"    {{0x{field_id(lock, r):08x}u, {cstr(r.registry)}, {cstr(r.path)}, Kind::{NATIVE_KIND[r.kind]}, "
                   f"Kind::{NATIVE_KIND[r.element or r.kind]}, "
                   f"{'true' if el.get('min') is not None else 'false'}, {'true' if el.get('max') is not None else 'false'}, "
                   f"{cnum(el.get('min'))}, {cnum(el.get('max'))}, {int(s.get('maxItems') or 0)}u, {cstr(values)}, {cstr(ref)}, "
                   f"{cstr(r.list_path)}, {'true' if r.read_only else 'false'}, Applies::{pascal(r.applies)}, "
                   f"Ops::{pascal(r.ops)}, {cstr(el.get('unit'))}, {cstr(s.get('formula') or inherited_formula(reg, r))}, "
                   f"{'true' if s.get('optional') else 'false'}, {int(s.get('fixedLength') or 0)}u, {cstr(s.get('lengthField'))}, "
                   f"{int(s.get('lengthOffset') or 0)}{side_init}}},")
    out += ["};", "",
            "// The fewest values a list takes where its schema says so (minItems; 0.2.0-dev.33.17: a difficultyUi slider needs a step,",
            "// docs/re/world-settings.md): the stage refuses an edit that leaves fewer (ir.cpp, compose.cpp) and the boot writer never",
            "// writes fewer (boot_bridge.cpp). Every other list may be empty. The last row is empty (id 0).",
            "struct ListMin {",
            "    uint32_t id;           // the field's id (kFields)",
            "    uint32_t min_items;    // at least this many values",
            "};",
            "",
            "inline constexpr ListMin kListMins[] = {"]
    for reg, r in rows:
        if r.spec.get("minItems"):
            out.append(f"    {{0x{field_id(lock, r):08x}u, {int(r.spec['minItems'])}u}},")
    out += ["    {0u, 0u},",
            "};", "",
            "// The id migrations of the schemas' breaking steps (schema/registry/migrations/<registry>-<from>-<to>.json), oldest",
            "// first per registry: kiln.content reads an edit naming an old field or Kiln id as the new one before it is matched",
            "// (ir.cpp parse_batch). The last row is empty (registry nullptr).",
            "struct Rename {",
            "    const char* registry;",
            "    const char* from;      // the breaking step's versions",
            "    const char* to;",
            "    bool field;            // a field path (else a Kiln id)",
            "    const char* old_name;",
            "    const char* new_name;",
            "};",
            "",
            "inline constexpr Rename kRenames[] = {"]
    for name, frm, to, m in migration_steps(model, lock):
        for kind, renames in (("true", m.get("fields", {})), ("false", m.get("ids", {}))):
            for old in sorted(renames):
                out.append(f"    {{{cstr(name)}, {cstr(frm)}, {cstr(to)}, {kind}, {cstr(old)}, {cstr(renames[old])}}},")
    out += ["    {nullptr, nullptr, nullptr, false, nullptr, nullptr},",
            "};", "",
            "// Other names of fields (the schemas' \"aliases\", EMBER Q2, since 0.2.0-dev.32.1): an edit naming one is read as the field",
            "// before it is checked and matched (ir.cpp parse_batch); reports, registry.json and conflicts name the field. The last",
            "// row is empty (registry nullptr).",
            "struct Alias {",
            "    const char* registry;",
            "    const char* alias;     // the other name (\"playerLevelMax\", \"shroudTime.base\")",
            "    const char* field;     // the field's path (\"xpCurve.levelMax\", \"fogResistance.base\")",
            "};",
            "",
            "inline constexpr Alias kAliases[] = {"]
    for reg in ordered(model, lock):
        for alias, field in alias_rows(reg):
            out.append(f"    {{{cstr(reg.name)}, {cstr(alias)}, {cstr(field)}}},")
    out += ["    {nullptr, nullptr, nullptr},",
            "};", "", "// Field ids by name: <registry>_<path> with '.' as '_' and '[]' left out.", "namespace field {"]
    for reg, r in rows:
        out.append(f"inline constexpr uint32_t {r.registry}_{ident(r.path)} = 0x{field_id(lock, r):08x}u;")
    out += ["}  // namespace field", "", "}  // namespace kc::registry::gen"]
    return "\n".join(out) + "\n"


# ---------------------------------------------------------------- C#

CS_SCALAR = {"int": "int", "float": "double", "bool": "bool", "time": "global::System.TimeSpan", "ref": "RegistryId"}
CS_GET = {"int": "Int", "float": "Double", "bool": "Bool", "time": "Time", "ref": "Id"}
CS_KIND = {"int": "Int", "float": "Float", "bool": "Bool", "enum": "Enum", "flags": "Flags", "ref": "Ref", "time": "Time",
           "list": "List", "map": "Map"}


def singleton(reg):
    """A registry of one entry (game:balance): its game id names no entry by a rule ("game:<...>")."""
    return "<" not in (reg.doc.get("ids") or {}).get("game", "<")


def entry_names(reg):
    """Where an entry's DisplayName comes from (schema ids.names; a registry of one entry is named after the registry)."""
    names = (reg.doc.get("ids") or {}).get("names")
    if names:
        return names
    if not singleton(reg):
        return ""
    words = " ".join(w[:1].upper() + w[1:] for w in re.findall(r"[a-z0-9]+|[A-Z][a-z0-9]*", reg.name))  # docs only: the C# names it
    return f"The registry's name as words (\"{words}\"): its one entry is no game thing with a name of its own."


def lower_first(text):
    return text[:1].lower() + text[1:]


def experimental(reg):
    d = reg.doc
    if d.get("stability") != "experimental":
        return ""
    return (f'[global::System.Diagnostics.CodeAnalysis.Experimental("{d["experimentalId"]}", '
            f'UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/registries/{reg.name}.md")]')


def xml(s):
    return (s or "").replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")


def summary(text, indent):
    return [f"{indent}/// <summary>{xml(text)}</summary>"] if text else []


class CsWriter:
    def __init__(self, model, lock, reg):
        self.lock, self.reg, self.model = lock, reg, model
        self.rows = {r.path: r for r in reg.rows}
        self.types, self.enums = [], []
        self.fields_class = f"{reg.type_name}Fields"
        self.owners = enum_owners(model.registries, ordered(model, lock))

    def fid(self, row):
        return f"{self.fields_class}.{pascal(row.path.replace('[]', ' ').replace('.', ' '))}"

    def prop(self, row, name, indent, doc=None):
        marker = f', JoinedClient = "{row.spec["joinedClient"]}"' if "joinedClient" in row.spec else ""
        if row.spec.get("side", "both") != "both":
            marker += f', Side = "{row.spec["side"]}"'
        if row.spec.get("tier") == "raw":
            marker += ", Raw = true"
        attr = f'{indent}[RegistryField("{row.qualified}", RegistryApplies.{pascal(row.applies)}{marker})]'
        doc = summary(doc or row.spec.get("doc"), indent)
        fid = self.fid(row)
        if row.kind == "map":  # dev.32 R2d: a raw map, by key (RegistryRawMap, hand-written)
            return doc + [attr, f"{indent}public RegistryRawMap {name} => new(_c, {fid}, _i);"]
        if row.kind == "list":
            of = row.spec["of"]
            if of["type"] == "struct":
                el = of.get("typeName") or self.reg.type_name + pascal(row.path) + "Item"
                leaves = self.fields_class + "." + pascal(row.path) + "Element"
                body = (f"public RegistryEntryList<{el}> {name} => new(_c, {fid}, static (c, i) => new {el}(c, i), "
                        f"static (c, i) => RegistryCells.Snapshot(c, i, {leaves}));")
                return doc + [attr, indent + body]
            if of["type"] in ("enum", "flags"):
                t, get = "string", f"RegistryCells.Text(c, {fid}, i)"
            else:
                t, get = CS_SCALAR[of["type"]], f"RegistryCells.{CS_GET[of['type']]}(c, {fid}, i)"
            if row.ops == "indexed":
                body = (f"public RegistryFixedList<{t}> {name} => new(_c, {fid}, static (c, i) => {get}, "
                        f"static (c, i, v) => RegistryCells.Set(c, {fid}, i, v));")
            elif row.read_only:
                body = f"public global::System.Collections.Generic.IReadOnlyList<{t}> {name} => new RegistryValueList<{t}>(_c, {fid}, static (c, i) => {get});"
            else:
                body = (f"public RegistryValueList<{t}> {name} => new(_c, {fid}, static (c, i) => {get}, "
                        f"static (c, i, v) => RegistryCells.Set(c, {fid}, i, v));")
            return doc + [attr, indent + body]
        if row.kind in ("enum", "flags"):
            t = row.enum_type
            names = f"{t}Names.All"
            none = row.spec.get("nullValue")
            if none is not None:
                getter = f"RegistryCells.OptionalEnum(_c, {fid}, _i, {names}, \"{none}\") is int k ? ({t})k : null"
                setter = f"RegistryCells.SetOptionalEnum(_c, {fid}, _i, {names}, \"{none}\", (int?)value)"
            elif row.kind == "enum":
                getter = f"({t})RegistryCells.Enum(_c, {fid}, _i, {names})"
                setter = f"RegistryCells.SetEnum(_c, {fid}, _i, {names}, (int)value)"
            else:
                getter = f"({t})RegistryCells.Flags(_c, {fid}, _i, {names})"
                setter = f"RegistryCells.SetFlags(_c, {fid}, _i, {names}, (uint)value)"
            owner, fields = self.owners.get(t, (self.reg.name, [row.qualified]))
            if owner == self.reg.name:
                # one registry's own enum keeps its first field's doc; one several registries share says whose values it is
                shared = len({f.split(".", 1)[0] for f in fields}) > 1
                enum_doc = f"The values of {' and '.join(fields)}." if shared else row.spec.get("doc")
                self.enum(t, list(enum_values(row)[1]), row.kind == "flags", enum_doc)
            if none is not None:
                t += "?"
        elif row.kind == "ref" and row.spec.get("optional"):
            t = "RegistryId?"
            getter = f"RegistryCells.OptionalId(_c, {fid}, _i)"
            setter = f"RegistryCells.SetOptional(_c, {fid}, _i, value)"
        else:
            t = CS_SCALAR[row.kind]
            getter = f"RegistryCells.{CS_GET[row.kind]}(_c, {fid}, _i)"
            setter = f"RegistryCells.Set(_c, {fid}, _i, value)"
        # a read-only leaf of a list's elements is the element's identity (a drop entry's item): given on an element the callback
        # appends, read-only once it is made (the stage refuses the set then), as a data pack's append gives it
        given = row.read_only and row.list_path and row.spec.get("readOnly") and not self.rows[row.list_path].read_only
        if row.read_only and not given:
            return doc + [attr, f"{indent}public {t} {name} => {getter};"]
        return doc + [attr, f"{indent}public {t} {name} {{ get => {getter}; set => {setter}; }}"]

    def enum(self, name, values, flags, doc):
        if any(n == name for n, _ in self.enums):
            return
        lines = summary(doc, "")
        ex = experimental(self.reg)
        if ex:
            lines.append(ex)
        if flags:
            lines += ["[global::System.Flags]", f"public enum {name} : uint", "{",
                      "    /// <summary>None of them.</summary>", "    None = 0,"]
            for i, v in enumerate(values):
                lines += [f"    /// <summary>{v}</summary>", f"    {pascal(v)} = 1u << {i},"]
        else:
            lines += [f"public enum {name}", "{"]
            for i, v in enumerate(values):
                lines += [f"    /// <summary>{v}</summary>", f"    {pascal(v)} = {i},"]
        lines += ["}", "", f"internal static class {name}Names", "{",
                  f"    internal static readonly string[] All = {{ {', '.join(json.dumps(v) for v in values)} }};", "}"]
        self.enums.append((name, lines))

    def struct_class(self, name, children, doc, element):
        lines = summary(doc, "")
        ex = experimental(self.reg)
        if ex:
            lines.append(ex)
        lines += [f"public sealed partial class {name}", "{",
                  "    private readonly IRegistryCells _c;",
                  "    private readonly int _i;",
                  f"    internal {name}(IRegistryCells cells, int index) {{ _c = cells; _i = index; }}"]
        if element:
            lines += ["", "    /// <summary>The element's index in its list.</summary>", "    public int Index => _i;"]
        lines += self.members(children, "    ")
        lines.append("}")
        self.types.append((name, lines))

    def members(self, children, indent):
        out = []
        for key, spec, row, sub in children:
            out.append("")
            if row is not None:
                out += self.prop(row, spec.get("csName") or pascal(key), indent)
            else:
                tname = spec.get("typeName") or self.reg.type_name + pascal(key)
                self.struct_class(tname, sub, spec.get("doc"), False)
                out += summary(spec.get("doc"), indent)
                out.append(f"{indent}public {tname} {pascal(key)} => new(_c, _i);")
        return out

    def tree(self, fields, prefix):
        out = []
        for key, spec in fields.items():
            path = prefix + key
            if spec.get("type") == "struct":
                out.append((key, spec, None, self.tree(spec.get("fields", {}), path + ".")))
                continue
            out.append((key, spec, self.rows.get(path), None))
            if spec.get("type") == "list" and spec["of"].get("type") == "struct":
                el = spec["of"].get("typeName") or self.reg.type_name + pascal(key) + "Item"
                self.struct_class(el, self.tree(spec["of"].get("fields", {}), path + "[]."), spec.get("doc"), True)
        return out

    def alias_members(self):
        """EMBER Q2: an alias's property on the entry, the same cells as its field's (a struct alias: the struct's class)."""
        out = []
        for alias, a in (self.reg.doc.get("aliases") or {}).items():
            row = self.rows.get(a["of"])
            same = "The same field as" if row is not None else "The same fields as"
            doc = f"{a['doc']} {same} {a['of']}: an edit through either name is the one edit. Since schema {a['since']}."
            out.append("")
            if row is not None:
                # the field's [RegistryField] stays on its own property: one property per field (an alias is no field)
                out += [x for x in self.prop(row, pascal(alias), "    ", doc=doc) if not x.lstrip().startswith("[RegistryField(")]
                continue
            spec = self.reg.doc["fields"][a["of"]]
            out += summary(doc, "    ")
            out.append(f"    public {spec.get('typeName') or self.reg.type_name + pascal(a['of'])} {pascal(alias)} => new(_c, _i);")
        return out

    def render(self):
        reg = self.reg
        entry = f"{reg.type_name}Entry"
        body = self.members(self.tree(reg.doc["fields"], ""), "    ") + self.alias_members()
        lines = [CS_HEADER.format(src=reg.src).rstrip("\n"), "#nullable enable", "namespace Kiln.Registry;", ""]
        lines += summary(f"An entry of the {reg.name} registry. {reg.doc.get('doc')}", "")
        ex = experimental(reg)
        if ex:
            lines.append(ex)
        lines += [f"public sealed partial class {entry} : IRegistryEntry", "{",
                  "    private readonly IRegistryCells _c;",
                  "    private const int _i = -1;",
                  f"    internal {entry}(RegistryId id, IRegistryCells cells) {{ Id = id; _c = cells; }}",
                  "",
                  "    /// <summary>The entry's Kiln id (game:&lt;stable name&gt; or &lt;mod id&gt;:&lt;name&gt;).</summary>",
                  "    public RegistryId Id { get; }",
                  "",
                  "    /// <summary>The registry's name.</summary>",
                  f"    public string Registry => \"{reg.name}\";"]
        # dev.32 displayname-reg (owner 11-29): every entry has the name players see; a registry's one entry is named after it
        of = "Singleton(Registry)" if singleton(reg) else "Of(Registry, Id)"
        # The shared name properties arrived in dev.32; on a later registry they arrived with that registry instead.
        names_since = "0.2.0-dev.32"
        introduced = re.search(r"\bSince (0\.2\.0-dev\.(\d+(?:\.\d+)*))\.", reg.doc.get("doc", ""))
        if introduced and tuple(map(int, introduced[2].split("."))) >= (32,):
            names_since = introduced[1]
        lines += ["",
                  f"    /// <summary>The name players see for this entry, never null or empty (since {names_since}): "
                  + xml(lower_first(entry_names(reg))) + " <see cref=\"DisplayNameSource\"/> says where it comes from "
                  "(docs/kiln/modding/display-names.md). Any thread; never waits.</summary>",
                  f"    public string DisplayName => RegistryDisplayNames.{of}.Name;",
                  "",
                  f"    /// <summary>Where <see cref=\"DisplayName\"/> comes from. Since {names_since}.</summary>",
                  f"    public global::Kiln.DisplayNameSource DisplayNameSource => RegistryDisplayNames.{of}.Source;"]
        if template_entries(self.model.root, reg.name):  # dev.32 J1d: the entry's template in the template view
            lines += ["",
                      "    /// <summary>This entry's template in the registry views (<see cref=\"RegistryViews.EntryOf\"/>): every component of",
                      "    /// it, read-only, through its kinds (<c>Template.Get&lt;TimeSpan&gt;(\"components[lifeTime].lifeTime\")</c>); edit one",
                      "    /// through the registry field that covers it, or <see cref=\"RegistryStage.View\"/>. Nothing is read until a field is;",
                      "    /// a read throws <see cref=\"KilnUnavailableException\"/> before the views open (inside GameStart). Since 0.2.0-dev.32.</summary>",
                      f"    public RegistryViewEntry Template => RegistryViews.EntryOf(\"{reg.name}\", Id);"]
        lines += body
        lines.append("}")
        for _, t in self.types:
            lines += [""] + t
        for _, t in self.enums:
            lines += [""] + t
        lines += ["", f"internal static class {self.fields_class}", "{"]
        for r in reg.rows:
            lines.append(f"    internal const int {pascal(r.path.replace('[]', ' ').replace('.', ' '))} = 0x{field_id(self.lock, r):08x};")
        for r in reg.rows:
            if r.kind == "list" and r.element == "struct":
                leaves = [x for x in reg.rows if x.list_path == r.path]
                items = ", ".join(f'("{x.path[len(r.path) + 3:]}", {pascal(x.path.replace("[]", " ").replace(".", " "))})' for x in leaves)
                lines.append(f"    internal static readonly (string Field, int Id)[] {pascal(r.path)}Element = {{ {items} }};")
        lines.append("}")
        return "\n".join(lines) + "\n"


def render_cs_catalog(model, lock):
    lines = [CS_HEADER.format(src="*.json").rstrip("\n"), "#nullable enable", "namespace Kiln.Registry;", "",
             "public static partial class RegistrySchema", "{",
             "    /// <summary>The registry schema format (registrySchema).</summary>",
             "    public const int Format = 1;", "",
             "    private static readonly RegistryFieldSpec[] s_fields =", "    {"]
    vers, caps = [], []

    def dn(v):
        return "null" if v is None else cnum(v)

    for reg in ordered(model, lock):
        vers.append(f'        ["{reg.name}"] = "{reg.version}",')
        caps.append(f'        ["{reg.name}"] = {reg.edits_per_call},')
        for r in reg.rows:
            s, el = r.spec, scalar_spec(r)
            values = el.get("values", []) if el.get("type") in ("enum", "flags") else []
            vals = "null" if not values else "new[] { " + ", ".join(json.dumps(v) for v in values) + " }"
            ref = json.dumps(el.get("registry")) if el.get("type") == "ref" else "null"
            unit = json.dumps(el.get("unit")) if el.get("unit") else "null"
            formula = s.get("formula") or inherited_formula(reg, r)
            elk = f"RegistryFieldType.{CS_KIND[r.element]}" if r.element and r.element != "struct" else "null"
            if r.element == "struct":
                elk = "RegistryFieldType.Struct"
            lines.append(f"        new(0x{field_id(lock, r):08x}, \"{r.qualified}\", RegistryFieldType.{CS_KIND[r.kind]}, {elk}, "
                         f"RegistryApplies.{pascal(r.applies)}, RegistryOps.{pascal(r.ops)}, {dn(el.get('min'))}, {dn(el.get('max'))}, "
                         f"{int(s.get('maxItems') or 0)}, {vals}, {ref}, {unit}, {json.dumps(formula) if formula else 'null'}, "
                         f"{'true' if r.read_only else 'false'}, {'true' if s.get('optional') else 'false'}, {int(s.get('fixedLength') or 0)}, "
                         f"{json.dumps(s['lengthField']) if s.get('lengthField') else 'null'}, {int(s.get('lengthOffset') or 0)}, "
                         f"\"{lock['registries'][reg.name]['fields'][r.path]['since']}\") {{ JoinedClient = \"{s.get('joinedClient', 'unknown')}\"" +
                         (f', Side = "{s["side"]}"' if s.get("side", "both") != "both" else "") +
                         (", Raw = true" if s.get("tier") == "raw" else "") + (", AddsKeys = true" if s.get("addsKeys") else "") + " },")
    singles = [reg.name for reg in ordered(model, lock) if singleton(reg)]
    lines += ["    };", "",
              "    /// <summary>The registries of one entry (game:balance, ...): their entry is named after the registry.</summary>",
              "    internal static bool IsSingleton(string registry) => registry is " +
              (" or ".join(json.dumps(n) for n in singles) if singles else "\"\"") + ";", "",
              "    private static readonly global::System.Collections.Generic.Dictionary<string, string> s_versions = new()",
              "    {"] + vers + ["    };", "",
              "    private static readonly global::System.Collections.Generic.Dictionary<string, int> s_editsPerCall = new()",
              "    {"] + caps + ["    };", "",
              "    // EMBER Q2: the other names of fields (the schemas' \"aliases\"): Find reads one as its field",
              "    private static readonly global::System.Collections.Generic.Dictionary<string, string> s_aliases = new()",
              "    {"] + [f'        ["{reg.name}.{alias}"] = "{reg.name}.{field}",' for reg in ordered(model, lock)
                         for alias, field in alias_rows(reg)] + ["    };", "}"]
    return "\n".join(lines) + "\n"


# ---------------------------------------------------------------- the data section's schema

def value_schema(spec):
    """A plain value of a field's spec as the parser takes it (ir.cpp scalar_of / flags_of): its JSON type, a number's range.
    An enum's names stay plain strings (the parser reads them in any case); an id is <namespace>:<name>."""
    t = spec.get("type")
    out = {"int": {"type": "number"}, "float": {"type": "number"}, "time": {"type": "number"}, "bool": {"type": "boolean"},
           "enum": {"type": "string"}, "flags": {"type": "array", "items": {"type": "string"}},
           "ref": {"type": "string", "pattern": ":"}}.get(t, {})
    out = dict(out)
    if t in NUMBERS:
        if spec.get("min") is not None:
            out["minimum"] = spec["min"]
        if spec.get("max") is not None:
            out["maximum"] = spec["max"]
    if t == "ref" and spec.get("optional"):
        out = {"anyOf": [out, {"type": "null"}]}
    return out


def element_schema(of):
    """One element of a list field as the parser takes it (ir.cpp struct_of): a plain value, or an object of the element's
    fields where a struct inside the element is a nested object ({"count": {"min": 1}}, as the C# types and the docs show
    it) or, the older spelling the parser still reads, dotted leaves ({"count.min": 1})."""
    if of.get("type") != "struct":
        return value_schema(of)

    def obj(fields, dotted):
        props = {}
        for key, spec in (fields or {}).items():
            if not isinstance(spec, dict):
                continue
            if spec.get("type") == "struct":
                props[key] = obj(spec.get("fields"), False)
                if dotted:
                    for leaf, leaf_spec in leaves(spec.get("fields"), key + "."):
                        props[leaf] = dict(value_schema(leaf_spec), description=f"The older, dotted spelling of {key}: {{...}}'s leaf.")
            else:
                props[key] = value_schema(spec)
        return {"type": "object", "additionalProperties": False, "properties": props}

    def leaves(fields, prefix):
        for key, spec in (fields or {}).items():
            if isinstance(spec, dict) and spec.get("type") == "struct":
                yield from leaves(spec.get("fields"), prefix + key + ".")
            elif isinstance(spec, dict):
                yield prefix + key, spec

    return dict(obj(of.get("fields"), True), description="An element: its fields by name; a struct of the element as a nested object.")


def list_schema(element, max_items=None, min_items=None):
    """The list operations of one list field with its elements' schema (the shared "list" def says the shape only).
    max_items (the field's maxItems): a replace, or an append, of more values than the list may hold is refused by Kiln
    (ir.cpp, compose.cpp), so the schema says so too and kiln lint reports it (0.2.0-dev.33.17: difficultyUi's 32).
    min_items (minItems): a replace of fewer values is refused by Kiln the same way; a clear (or a remove) is taken, as the
    appends after it may fill the list again, and Kiln refuses it if the list is still shorter after every stage (compose.cpp
    refuse_short_lists), which a schema of one edit cannot see."""
    arr = {"type": "array", "minItems": 1, "items": element}
    replace = {"type": "array", "items": element}
    if max_items:
        replace["maxItems"] = max_items
        append = dict(arr, maxItems=max_items)
    else:
        append = arr
    if min_items:
        replace["minItems"] = min_items
    return {"anyOf": [{"const": "clear"},
                      {"type": "object", "additionalProperties": False, "minProperties": 1, "maxProperties": 1,
                       "properties": {"clear": {"const": True}, "append": append, "remove": arr,
                                      "replace": replace}}]}


def shown_text(one):
    return {
        "description": "A shown text: in every language, or {\"<language>\": \"text\"} (\"en\", \"de\", \"pt-BR\", \"*\" for every language); the game's language picks its own key, then its primary language, then en, then *.",
        "anyOf": [
            one,
            {"type": "object", "minProperties": 1, "maxProperties": 64,
             "propertyNames": {"pattern": "^(\\*|[A-Za-z0-9][A-Za-z0-9_-]{1,11})$"},
             "additionalProperties": one},
        ],
    }


def render_section(model, lock):
    defs = {
        # the parser's two forms (ir.cpp selector_of, the IR's schema): a plain string is {"id": <it>}
        "select": {
            "description": "Which entries: an id, a case-insensitive glob over ids (game:material_*), or an old debug-name selector, as a plain string or as {\"id\": ...}; the object form also takes where: conditions on the entry's fields; has / hasNot: traits, and in the registries whose entries are templates the template's components as component:<kind> (the kind's name in the template view, component:inventoryCraftingStock).",
            "anyOf": [
                {"type": "string", "minLength": 1},
                {"type": "object", "additionalProperties": False, "required": ["id"],
                 "properties": {"id": {"type": "string", "minLength": 1}, "where": {"type": "object"},
                                "has": {"type": "array", "items": {"type": "string"}},
                                "hasNot": {"type": "array", "items": {"type": "string"}}}},
            ],
        },
        "op": {
            "description": "A value (set), or relative operations evaluated as data packs evaluate them: r = clamp(v * mul + add, min, max), then raiseOnly / lowerOnly against v; v is the value beneath, or the game's value with \"base\": \"game\".",
            "anyOf": [
                {"type": ["number", "boolean", "string", "array"]},
                {"type": "object", "additionalProperties": False, "minProperties": 1,
                 "properties": {"set": {}, "mul": {"type": "number"}, "add": {"type": "number"}, "min": {"type": "number"},
                                "max": {"type": "number"}, "raiseOnly": {"type": "boolean"}, "lowerOnly": {"type": "boolean"},
                                "base": {"const": "game"}}},
            ],
        },
        "list": {
            "description": "A list operation: clear, append, remove (values to take out), replace (the whole list).",
            "anyOf": [
                {"const": "clear"},
                {"type": "object", "additionalProperties": False, "minProperties": 1, "maxProperties": 1,
                 "properties": {"clear": {"const": True}, "append": {"type": "array", "minItems": 1},
                                "remove": {"type": "array", "minItems": 1}, "replace": {"type": "array"}}},
            ],
        },
        # 32.37 lane G (ir.cpp text_set_of): a shown text in every language, or per language key ("*": every language)
        "text": shown_text({"type": "string", "minLength": 1, "maxLength": 4096}),
        # 33.30: a lore note's title or text, of any length
        "longText": shown_text({"type": "string", "minLength": 1}),
    }
    edits = []
    for reg in ordered(model, lock):
        name = reg.name
        writable = [r.path for r in reg.rows if not r.read_only and r.ops != "indexed" and r.kind != "map"]
        writable += [alias for alias, field in alias_rows(reg) if field in writable]  # EMBER Q2: an alias is the field
        indexed = [re.escape(r.path).replace(r"\[\]", r"\[([0-9]+|\*)\]") for r in reg.rows if not r.read_only and "[]" in r.path]
        indexed += [re.escape(r.path) + r"\[([0-9]+|\*)\]" for r in reg.rows if r.kind == "list" and not r.read_only]
        # a field of fixed length takes only indexed edits: "xpPerLevel[2]"
        # a registry whose every field is read-only (stations) takes no field: a schema that matches nothing ("enum": [] is
        # no valid JSON Schema for ajv, which refuses the whole document)
        rd = {"$defs": {"field": {"enum": writable} if writable else
                        {"not": {}, "description": f"Every field of the {name} registry is read-only: an edit names none."}}}
        refs = [{"$ref": f"#/$defs/{name}/$defs/field"}]
        if indexed:
            rd["$defs"]["fieldIndexed"] = {"type": "string", "pattern": "^(" + "|".join(indexed) + ")$"}
            refs.append({"$ref": f"#/$defs/{name}/$defs/fieldIndexed"})
        # dev.32 R2d: a raw map's key ("configs.0x765574f2"): one key at a time, never the whole map
        keyed = [re.escape(r.path) + r"\." + (f"({MAP_KEYS[r.spec['keys']]}|{MOD_ATTRIBUTE_KEY})" if r.spec.get("modAttributeKeys") else MAP_KEYS[r.spec["keys"]])
                 for r in reg.rows if r.kind == "map" and not r.read_only and r.spec.get("keys") in MAP_KEYS]
        if keyed:
            mod_keys = any(r.spec.get("modAttributeKeys") for r in reg.rows if r.kind == "map")
            rd["$defs"]["fieldKey"] = {"type": "string", "pattern": "^(" + "|".join(keyed) + ")$",
                                       "description": "A raw map's key (the raw tier): the game's config id. What it means differs per program and is not proven." +
                                       (" Or a mod attribute's key (\"configs.mymod:spell-echo\", \":base\", \":multiplier\"): that attribute's bonus "
                                        "on the item, Kiln's own value, from 0 (since 0.2.0-dev.32.37)." if mod_keys else "")}
            refs.append({"$ref": f"#/$defs/{name}/$defs/fieldKey"})
        field_ref = refs[0] if len(refs) == 1 else {"anyOf": refs}
        e = reg.doc["entry"]
        props = {"registry": {"const": name}, "select": {"$ref": "#/$defs/select"}, "field": field_ref,
                 "op": {"$ref": "#/$defs/op"}, "list": {"$ref": "#/$defs/list"}, "exclusive": {"type": "boolean"},
                 "yield": {"type": "boolean"}}
        if reg.doc.get("raw") == "allowed":
            props["raw"] = {"type": "object", "description": "Advanced tier: raw game paths; refused per entry where the game's names changed."}
        kinds = (["add"] if e.get("add") else []) + (["remove"] if e.get("remove") else [])
        if kinds:
            props["entry"] = {"enum": kinds}
        # a list field's elements are checked by its own schema: a list op naming the field (append, remove, replace), and the
        # list's value in an added entry's fields
        lists = [r for r in reg.rows if r.kind == "list" and not r.read_only and r.ops == "list"]
        checks = []
        for r in lists:
            key = "list." + r.path
            rd["$defs"][key] = list_schema(element_schema(r.spec["of"]), r.spec.get("maxItems"), r.spec.get("minItems"))
            then = {"list": {"$ref": f"#/$defs/{name}/$defs/{key}"}}
            if r.spec.get("maxItems") or r.spec.get("minItems"):
                # "op": [...] or {"set": [...]} sets the whole list: at most maxItems (at least minItems) values too (ir.cpp
                # value_of); maxItems holds for an array only, properties for an object only, so a value of another shape is left
                # to "op"
                n = {k: r.spec[k] for k in ("maxItems", "minItems") if r.spec.get(k)}
                then["op"] = dict(n, properties={"set": dict(n)})
            checks.append({"if": {"required": ["field"], "properties": {"field": {"const": r.path}}},
                           "then": {"properties": then}})
        if e.get("add"):
            # the one id grammar (KILN_ID) for a mod's own entry: not the reserved game: and kiln:, no clash suffix
            props["id"] = {"type": "string", "pattern": "^(?!(game|kiln):)[a-z0-9][a-z0-9_.-]*:[a-z0-9_.-]+$"}
            props["like"] = {"type": "string", "minLength": 1}
            props["fields"] = {"type": "object", "propertyNames": {"$ref": f"#/$defs/{name}/$defs/field"}}
            if lists:
                props["fields"]["properties"] = {r.path: dict({"type": "array", "items": element_schema(r.spec["of"])},
                                                              **{k: r.spec[k] for k in ("maxItems", "minItems") if r.spec.get(k)})
                                                 for r in lists}
        if e.get("texts"):
            # 32.37 lane G / 33.30 lore: shown texts for added entries or exact stock game entries ("gameTexts": true)
            props["gameTexts"] = {"type": "boolean",
                                  "description": "Opt in to overriding one exact game entry's shown texts by its id."}
            for slot in e.get("texts") or ():
                props[slot] = {"$ref": "#/$defs/text" if reg.rows else "#/$defs/longText",  # a registry of texts alone: notes
                               "description": f"The entry's shown {slot}: a text in every language, or per language. "
                                              + (f"On an add the new entry's (left out: its like entry's); with select and no field, "
                                                 f"the {slot} of entries a mod added or (with gameTexts: true) one exact game entry."
                                                 if e.get("add") else
                                                 f"With select (one exact game id), gameTexts: true and no field, overrides the {slot} of that game entry.")}
        rd["$defs"]["edit"] = {"type": "object", "additionalProperties": False, "required": ["registry"],
                               "description": f"An edit of the {name} registry (docs/kiln/modding/registries/{name}.md).",
                               "properties": props}
        if checks:
            rd["$defs"]["edit"]["allOf"] = checks
        defs[name] = rd
        edits.append({"$ref": f"#/$defs/{name}/$defs/edit"})
    # G13 (DESIGN 6.2): an edit of a declared registry ("<mod>:<name>", "kiln:<name>"): its fields are its declaration's, which
    # kiln.content checks when it reads the section (registry/declared.cpp); here only the edit's shape
    defs["declared"] = {"type": "object", "additionalProperties": False, "required": ["registry"],
                        "description": "An edit of a declared registry (docs/kiln/modding/registries/declared.md): its fields are its declaration's.",
                        "properties": {
                            "registry": {"type": "string", "pattern": DECLARED_NAME.pattern},
                            "select": {"$ref": "#/$defs/select"},
                            "field": {"type": "string", "pattern": "^[a-z][A-Za-z0-9]*(\\[(\\*|[0-9]+)\\])?(\\.[a-z][A-Za-z0-9]*(\\[(\\*|[0-9]+)\\])?)*$"},
                            "op": {"$ref": "#/$defs/op"}, "list": {"$ref": "#/$defs/list"},
                            "exclusive": {"type": "boolean"}, "yield": {"type": "boolean"},
                            "entry": {"enum": ["add", "remove"]}, "id": {"type": "string"}, "like": {"type": "string"},
                            "fields": {"type": "object"}}}
    edits.append({"$ref": "#/$defs/declared"})
    defs["edit"] = {"oneOf": edits}
    doc = {
        "$schema": "https://json-schema.org/draft/2020-12/schema",
        "$id": "registry-section.schema.json",
        "title": "Kiln data pack \"registry\" section (generated)",
        "description": ("Generated from schema/registry/*.json by tools/registrygen/registrygen.py. Do not edit. Edits of Kiln "
                        "registries by stage: every mod's add, then every mod's alter, then every mod's final (later in load "
                        "order wins and is reported; relative operations stack; exclusive keeps the strict rule; yield applies "
                        "only where no earlier writer set the field). Read by the registry stage "
                        "(docs/kiln/modding/registries/README.md)."),
        "type": "object", "additionalProperties": False,
        "properties": {s: {"type": "array", "items": {"$ref": "#/$defs/edit"}} for s in ("add", "alter", "final")},
        "$defs": defs,
    }
    return json.dumps(doc, indent=2) + "\n"


# ---------------------------------------------------------------- docs

APPLIES_TEXT = {"now": "takes effect at the next use", "worldLoad": "takes effect when a world loads",
                "restart": "takes effect after a game restart"}
Q = "\x60"


def code(s):
    return f"{Q}{s}{Q}"


def struct_docs(fields, prefix):
    """(path, doc) of every group of fields (a struct or a list's elements) that has a doc."""
    out = []
    for key, spec in fields.items():
        if not isinstance(spec, dict):
            continue
        if spec.get("type") == "struct":
            if spec.get("doc"):
                out.append((prefix + key, spec["doc"]))
            out += struct_docs(spec.get("fields") or {}, prefix + key + ".")
        elif spec.get("type") == "list" and isinstance(spec.get("of"), dict) and spec["of"].get("type") == "struct":
            out += struct_docs(spec["of"].get("fields") or {}, prefix + key + "[].")
    return out


def template_entries(root, registry):
    """dev.32 J1d: the registry's entries are templates (regmap/common: a resource registry of keen::ecs::TemplateResource), so
    its entry type links its template's view entry."""
    p = Path(root) / "regmap" / "common" / f"{registry}.json"
    if not p.is_file():
        return False
    try:
        e = json.loads(p.read_text(encoding="utf-8")).get("entries") or {}
    except ValueError:
        return False
    return e.get("kind") == "resource" and e.get("resourceType") == "keen::ecs::TemplateResource"


def regmap_rows(root, registry):
    p = Path(root) / "regmap" / "common" / f"{registry}.json"
    if not p.is_file():
        return None
    try:
        return json.loads(p.read_text(encoding="utf-8")).get("rows") or {}
    except ValueError:
        return None


def mapping_text(rows, path):
    if rows is None:
        return "no regmap yet"
    row = rows.get(path)
    if row is None:
        return "not mapped yet"
    state = row.get("state", "mapped")
    if state == "mapped" and row.get("meaning") == "unproven":  # a raw map (dev.32 R2d): its mechanics, not its meaning
        return "mapped (raw: what a key means is not proven)"
    if state == "mapped" and row.get("read") == "never":
        return "mapped (this game version does not read it; edits are taken and logged once)"
    return state if state == "mapped" else f"{state}: {str(row.get('reason', '')).replace('|', '/')}"


def render_doc(model, lock, reg):
    d = reg.doc
    lr = lock["registries"][reg.name]
    stab = (f"experimental ({d['experimentalId']}: may change in any release until it is marked stable)"
            if d.get("stability") == "experimental" else "stable (frozen by the API 1.0.0 contract: additive only)")
    out = [f"# The {code(reg.name)} registry",
           "",
           f"<!-- Generated from schema/registry/{reg.src} by tools/registrygen/registrygen.py. Do not edit. -->",
           "",
           d.get("doc", ""),
           "",
           f"Schema version {reg.version}, {stab}. C# entry type {code('Kiln.Registry.' + reg.type_name + 'Entry')}. "
           "What registries are, the stages, the conflict rules and how ids are made: [README](README.md).",
           "",
           f"Edits per call: {reg.edits_per_call:,}. One {code('OnRegistry')} callback (one phase of one entry point) or one "
           f"{code('Registries.Change')} takes at most this many edits of this registry; a call with more is refused whole, with "
           "the reason in kiln.log and registry.json, and nothing of it applies (the other calls do). "
           + ("The schema declares it (" + code("editsPerCall") + ") to fit every field of every entry of the current game data."
              if "editsPerCall" in d else f"The default for a registry whose schema declares none ({DEFAULT_EDITS_PER_CALL:,})."),
           "",
           "## Ids",
           "",
           f"- Game entries: {code(d['ids']['game'])}. Mod entries: {code(d['ids']['mod'])}. All ids are lower case. The mod ids "
           f"{' and '.join(code(m) for m in RESERVED_MODS)} are reserved: no mod's entries use them.",
           f"- {d['ids']['rule']}",
           f"- Names: {code('DisplayName')} (never empty; [display names](../display-names.md)) is {lower_first(entry_names(reg))}",
           "",
           "## Fields",
           "",
           f"Applies: {code('now')} = {APPLIES_TEXT['now']}; {code('worldLoad')} = {APPLIES_TEXT['worldLoad']}; "
           f"{code('restart')} = {APPLIES_TEXT['restart']}. Ops: {code('number')} = a value or the relative operations "
           f"(mul, add, min, max, raiseOnly, lowerOnly); {code('set')} = a value; {code('list')} = clear, append, remove, "
           f"replace; {code('indexed')} = a list of fixed length, edited one element at a time ({code('xpPerLevel[2]')}) with a "
           "value or a number operation. A field of a list's elements is named with [] in this table and with the element's "
           f"index in an edit ({code('entries[3].chance')}, or [*] for every element). Mapping: whether this Kiln maps the "
           "field onto the game; an unproven or unmapped field is refused per entry, with the reason, until a Kiln update "
           "maps it. Joined client: when a joined Kiln client consumes a server edit; see [README](README.md#what-a-joined-client-sees).",
           ""]
    groups = struct_docs(d.get("fields") or {}, "")
    if groups:
        out += ["Groups of fields:", ""] + [f"- {code(p)}: {doc}" for p, doc in groups] + [""]
    if not reg.rows:  # a registry of shown texts alone (lore): no table to head
        del out[-2:]
        out += ["None. An entry has its shown texts alone (below)."]
    else:
        out += ["| Field | Type | Applies | Ops | Since | Mapping | Joined client | About |",
                "|---|---|---|---|---|---|---|---|"]
    rows_map = regmap_rows(model.root, reg.name)
    for r in reg.rows:
        about = r.spec.get("doc") or ""
        f = r.spec.get("formula") or inherited_formula(reg, r)
        if f:
            about = (about + " " if about else "") + f"Formula: {code(f)}."
        if r.spec.get("side") == "client":
            about = (about + " " if about else "") + "Read by game clients only."
        elif r.spec.get("side") == "server":
            about = (about + " " if about else "") + "Read by game servers only."
        if r.spec.get("tier") == "raw":
            about = (about + " " if about else "") + (f"The raw tier: an edit names one key ({code(r.path + '.0x<8 hex digits>')}); "
                                                     "Kiln proves its read, write and revert per game build, never what a key means.")
            if r.spec.get("addsKeys"):
                about += " An absolute value of a key the entry lacks adds the config."
        ops = "read-only" if r.read_only else r.ops
        about = about.replace("|", "/")
        out.append(f"| {code(r.path)} | {type_text(r)} | {r.applies} | {ops} | {lr['fields'][r.path]['since']} | "
                   f"{mapping_text(rows_map, r.path)} | {r.spec.get('joinedClient', 'unknown')} | {about} |")
    out.append("")
    aliases = d.get("aliases") or {}
    if aliases:  # EMBER Q2
        given = alias_rows(reg)
        out += ["## Other names", "",
                "An edit may name these fields by another name too. Kiln reads it as the field: the stage, its conflicts, kiln.log and "
                f"registry.json name the field, an edit naming one field by both names is refused, and in C# the {code(reg.type_name + 'Entry')} "
                "property of the other name is the field's. A Kiln whose schema of this registry is older than the name's Since does not know it.", "",
                "| Name | Is | Since | Why |", "|---|---|---|---|"]
        for alias, a in aliases.items():
            leaves = [p for p, _ in given if p.startswith(alias + ".")]
            what = code(a["of"]) + (f" ({', '.join(code(p) for p in leaves)})" if leaves else "")
            out.append(f"| {code(alias)} | {what} | {a['since']} | {a['doc'].replace('|', '/')} |")
        out.append("")
    traits = d.get("traits") or {}
    templates = template_entries(model.root, reg.name)
    if traits:
        out += ["## Traits", "", f"Selectors ask for these with {code('has')} / {code('hasNot')}.", "",
                "| Trait | Means |", "|---|---|"]
        out += [f"| {code(k)} | {v} |" for k, v in traits.items()]
        out.append("")
    if templates:  # EMBER #10 (0.2.0-dev.32.1): a template entry's components, by their kind in the template view
        selector = code('"has": ["component:inventoryCraftingStock"]')
        out += ["## Components", "",
                f"Each entry is a template, so a selector's {code('has')} / {code('hasNot')} also name the components its template holds or "
                f"lacks, as {code('component:<kind>')} with the kind's Kiln name from the {code('template')} view ([views](views.md)): "
                f"{selector}. A kind no template holds selects nothing (since 0.2.0-dev.32.1).", ""]
    e = d["entry"]
    out += ["## Entries", ""]
    out.append(f"- Add (stage add, id {code('<your mod id>:<name>')}): {'yes' if e.get('add') else 'no'}." +
               (f" {e['addDoc']}" if e.get("addDoc") else ""))
    if e.get("add"):
        out.append("- Add requires GameStart and an explicit present Kiln `like` id; clone chains end at a game entry. "
                   "Kiln retains the stable identity and pins the structural base install-wide. Use a new id for an incompatible base.")
        if e.get("texts"):
            slots = " and ".join(code(t) for t in e["texts"])
            example = code('{"en": ..., "de": ...}')
            out.append(f"- Shown texts (since 0.2.0-dev.32.37): an add takes {slots}, a text in every language or per language "
                       f"({example}); without them the entry shows its like entry's. An alter or final edit "
                       f"with {code('select')} and no field changes them on entries a mod added. "
                       f"[Names and descriptions](README.md#names-and-descriptions-of-added-entries).")
    elif e.get("texts"):
        slots = " and ".join(code(t) for t in e["texts"])
        example = code('{"en": ..., "de": ...}')
        out.append(f"- Shown texts: an alter or final edit with {code('select')} (one exact game id), "
                   f"{code('\"gameTexts\": true')} and no field overrides {slots} per language ({example}).")
    out.append(f"- Remove ({e['remove']}): {e.get('removeDoc') or 'yes'}" if e.get("remove") else
               "- Remove: no." + (f" {e['removeDoc']}" if e.get("removeDoc") else ""))
    raw_at_start = d.get("raw") == "allowed" and isinstance(rows_map, dict) and any(
        isinstance(r, dict) and r.get("backend") == "boot" for r in rows_map.values()
    )
    out.append(
        f"- Raw game paths in edits (the Advanced tier): {d.get('raw')} "
        "(written at game start; changes take effect after a restart, from GameStart only)."
        if raw_at_start
        else f"- Raw game paths in edits (the Advanced tier): {d.get('raw')}."
    )
    if raw_at_start and reg.name in ("balance", "difficulty", "movement", "world"):
        out += [
            "",
            "A start-time raw edit written in this registry that no mapped Kiln field covers is allowed; Kiln records a save "
            "note in `kiln/state/registry.json` (`saves`, readable from C# via `RegistryFieldOutcome.SaveNote`) and writes "
            "one startup log line per mod and registry: worlds or characters saved with it can keep what it allowed after the "
            "mod is removed, so back up saves first.",
        ]
    retired = lr.get("retired") or {}
    if retired:
        out += ["", "## Retired names", "", "Never used again.", ""]
        out += [f"- {code(k)} (since {v.get('since')}, retired in {v.get('retiredIn')})" for k, v in retired.items()]
    if reg.guide:
        out += ["", reg.guide]
    return "\n".join(out) + "\n"


# ---------------------------------------------------------------- the analyzers' hint table

def regmap_docs(root):
    out = {}
    folder = Path(root) / "regmap" / "common"
    for p in sorted(folder.glob("*.json")) if folder.is_dir() else []:
        try:
            d = json.loads(p.read_text(encoding="utf-8"))
        except ValueError:
            continue
        if isinstance(d, dict) and d.get("registry") == p.stem:
            out[p.stem] = d
    return out


def entry_root(entries):
    """The root an entry's row paths start at: the resource type, or "<type>/<array>[]" for the elements of an array."""
    kind, rtype = entries.get("kind", "resource"), entries.get("resourceType", "")
    if not rtype or kind == "hooks":
        return None
    if kind == "array":
        return f"{rtype}/{entries.get('array', '')}[]"
    return rtype


def section_drift(root):
    """GAMEDATA_SECTIONS against native gamedata_res.cpp's section table: one line per section that names another type."""
    p = Path(root) / "native" / "services" / "content" / "gamedata_res.cpp"
    if not p.is_file():
        return []
    src = p.read_text(encoding="utf-8")
    found = dict(re.findall(r'\{KILN_GD_[A-Z]+, "([a-z]+)", "([^"]+)"', src))
    out = []
    for section, rtype in GAMEDATA_SECTIONS.items():
        if section in found and found[section] != rtype:
            out.append(f"gamedata section {section} starts at {found[section]} in gamedata_res.cpp, not {rtype}")
    return out


def hint_path(path):
    """A row's member path as the analyzers match a mod's: lower case, a type in brackets without its namespaces
    ("events[keen::actor::SpawnImpact#0].time" -> "events[spawnimpact#0].time", as data packs write it)."""
    return re.sub(r"\[(?:[A-Za-z0-9_]+::)+", "[", path).lower()


def config_aliases(root):
    """The config vocabulary's aliases of each config id (tools/impact/data/configs.json: the impact programs' own variable names),
    lower case, as a data pack may name a configuration ("impactValues.Scaled_Damage_Cut"); an alias two ids share is none of
    theirs (kiln.gamedata takes neither, gamedata_walk.cpp config_ids). Empty when the vocabulary is not in the tree."""
    f = Path(root) / "tools" / "impact" / "data" / "configs.json"
    if not f.is_file():
        return {}
    configs = json.loads(f.read_text(encoding="utf-8")).get("configs") or []
    owners = {}
    for c in configs:
        for a in c.get("aliases") or []:
            owners.setdefault(str(a).lower(), set()).add(str(c.get("id", "")).lower())
    out = {}
    for c in configs:
        cid = str(c.get("id", "")).lower()
        out[cid] = sorted({str(a).lower() for a in c.get("aliases") or [] if owners[str(a).lower()] == {cid}})
    return out


def render_hints(model, root):
    """RegistryHints.g.cs: every old data path a registry field covers, for KILN124 and its fix, and every game function a
    hooks registry's field covers, for KILN125. Made from the schemas and regmap/common, so a new registry is in it once its
    files are; nothing here is kept by hand."""
    # the Gate's registries (instance, assets, function) have no old paths: the table is the definitions registries'
    model = Model({n: r for n, r in model.registries.items() if not r.instance and not r.assets and not r.function},
                  model.errors, model.root)
    docs = regmap_docs(root)
    aliases = config_aliases(root)
    paths, hooks, sections = [], [], dict(GAMEDATA_SECTIONS)
    for name in sorted(model.registries):
        reg = model.registries[name]
        m = docs.get(name)
        if not m:
            continue
        entries = m.get("entries") or {}
        base = entry_root(entries)
        if base and name in CONTENT_SECTIONS:
            sections[name] = base
        # the roots its rows start at: one, or one per source of an "arrays" registry (randomLoot's label and chest tables)
        # or one per type of a "resources" registry (fishing's templates and spawn tables)
        each = {"arrays": "array", "resources": "resource"}.get(entries.get("kind"))
        bases = [b for b in (entry_root({**s, "kind": each}) for s in entries.get("sources") or [] if isinstance(s, dict)) if b] \
            if each else [base] if base else []
        # KILN124 points at the stable tier: a raw map (dev.32 R2d) is no such field, so no old path is hinted at it
        fields = {r.path for r in reg.rows if r.kind != "map"}
        for field, row in sorted((m.get("rows") or {}).items()):
            if field not in fields or "[]" in field or not isinstance(row, dict) or row.get("state") == "unmapped":
                continue
            ps = [p for p in row.get("paths") or [] if isinstance(p, str)]
            # dev.32.2: a list of every event of a kind ("events[<Type>#*]") is no path a mod writes (it names one event, "#1"), and
            # its element fields are not hinted (as no list's are): no hint for it
            if any("#*]" in p for p in ps):
                continue
            if entries.get("kind") == "hooks":
                for fn in re.findall(r"\bsigdb [a-z][a-z0-9_.-]*/([A-Za-z_][A-Za-z0-9_]*)", str(row.get("evidence", ""))):
                    hooks.append((fn.lower(), f"{name}.{field}"))
                continue
            if not bases:
                continue
            exact = len(ps) == 1 and row.get("conv") in HINT_EXACT
            # rank: 0 one to one, 1 the field's own member (its first path), 2 an input its formula only reads
            ranked = [(p, 0 if exact else 1 if k == 0 else 2) for k, p in enumerate(ps)]
            if row.get("conv") == "impactConfig" and isinstance(row.get("config"), str):
                # one configuration of the list, as a data pack names it ("impactValues.ManaCost"): that field's own member. Only
                # the configurations are (dev.32 round 2: a "program" row's second path, the entry's program, is no member of the
                # field); "program" names its configs by id per program (a pack's "impactValues.0x765574f2"), "shown" none
                ranked = ranked[:1]
                config = row["config"]
                names = sorted(set(row.get("programs", {}).values())) if config == "program" else [] if config == "shown" else [config]
                # dev.32 J1c: a config id's aliases too (SpellTweaks' "configValues.PushBackStrength" is impacts.pushBack)
                names += [a for n in list(names) for a in aliases.get(n.lower(), []) if a not in (x.lower() for x in names)]
                ranked += [(f"{ps[0]}.{n}", 1) for n in names] if ps else []
            # a row of a "resources" registry starts at its own type; one without a type only tells the entries apart
            roots = [b for b in bases if b == row.get("resourceType")] if each == "resource" else bases
            for p, rank in ranked:
                q = hint_path(p)
                for root_ in roots:
                    paths.append((root_, q, f"{name}.{field}", exact, rank))
                    if "/" in root_:
                        # a resource patch on the registry's resource names the element through the array (lower case, as
                        # the analyzer matches a patch's path)
                        rtype, arr = root_.split("/", 1)
                        paths.append((rtype, f"{arr.lower()}.{q}", f"{name}.{field}", exact, rank))
                        # an old section that lists that array's elements names the member from the element
                        for section, coll in SECTION_COLLECTIONS.items():
                            if coll == (rtype, arr[:-2]):
                                paths.append((GAMEDATA_SECTIONS[section], q, f"{name}.{field}", exact, rank))
                    sub = re.match(r"%s\[\d+\]\.(.+)$" % re.escape(SECTION_SUBSEQUENCES[2].lower()), q)
                    if root_ == SECTION_SUBSEQUENCES[1] and sub:
                        paths.append((GAMEDATA_SECTIONS[SECTION_SUBSEQUENCES[0]], sub.group(1), f"{name}.{field}", False, rank))
    # a member several fields name is the field(s) of its best rank: itemLevelRange.minLevel is items.levels.min, not the armor
    # or power formula that reads it (views.cpp cover() ranks the same way)
    best = {}
    for root_, p, _, _, rank in paths:
        best[(root_, p)] = min(rank, best.get((root_, p), 3))
    paths = sorted({r[:4] for r in paths if r[4] == best[(r[0], r[1])]})
    hooks = sorted(set(hooks))

    def lit(v):
        return "true" if v is True else "false" if v is False else json.dumps(v)

    def table(rows):
        return "".join(f"        ({', '.join(lit(x) for x in r)}),\n" for r in rows)

    regs = [(n, model.registries[n].version) for n in sorted(model.registries)]
    return ("// SPDX-License-Identifier: MIT\n"
            "// Generated by tools/registrygen/registrygen.py from schema/registry/*.json and regmap/common/*.json. Do not edit.\n"
            "// The registry fields that cover a mod's old paths (docs/kiln/modding/analyzers.md, KILN124 and KILN125): Kiln's\n"
            "// part, like regmap/; the analyzers compare what a mod already names (its data pack paths, resource patches, hooked\n"
            "// functions) with it and point at the Kiln field. Paths are lower case, as the game's walker matches them.\n"
            "namespace Kiln.Analyzers;\n\n"
            "internal static class RegistryHints\n{\n"
            "    /// <summary>Every registry of the schema: name and schema version.</summary>\n"
            "    internal static readonly (string Name, string Version)[] Registries = {\n"
            + table(regs) +
            "    };\n\n"
            "    /// <summary>Where an old section's paths start (a game type, or \"&lt;type&gt;/&lt;array&gt;[]\" for an array's elements).</summary>\n"
            "    internal static readonly (string Section, string Root)[] Sections = {\n"
            + table(sorted(sections.items())) +
            "    };\n\n"
            "    /// <summary>(root, member path, Kiln field, exact): exact = the same value one to one (a number or a bool).</summary>\n"
            "    internal static readonly (string Root, string Path, string Field, bool Exact)[] Paths = {\n"
            + table(paths) +
            "    };\n\n"
            "    /// <summary>(game function, Kiln field): a hooks registry's field over the function a mod hooks.</summary>\n"
            "    internal static readonly (string Function, string Field)[] Hooks = {\n"
            + table(hooks) +
            "    };\n}\n")


# ---------------------------------------------------------------- driver

def render(model, lock):
    # the definitions registries (the stage's, data packs', Kiln.Registry's); the Gate's instance/assets/function registries apart
    defs = Model({n: r for n, r in model.registries.items() if not r.instance and not r.assets and not r.function},
                 model.errors, model.root)
    out = {NATIVE: render_native(defs, lock),
           f"{CS_DIR}/RegistrySchema.gen.cs": render_cs_catalog(defs, lock),
           SECTION: render_section(defs, lock),
           HINTS: render_hints(defs, model.root)}
    for reg in ordered(defs, lock):
        out[f"{CS_DIR}/{pascal(reg.name)}.gen.cs"] = CsWriter(defs, lock, reg).render()
        out[f"{DOCS}/{reg.name}.md"] = render_doc(defs, lock, reg)
    inst = [r for r in ordered(model, lock) if r.instance]
    if inst:
        out[GATE_NATIVE] = render_gate_native(inst, lock)
        for reg in inst:
            out[f"{GATE_CS_DIR}/{reg.type_name}.gen.cs"] = render_gate_cs(reg)
            out[f"{DOCS}/{reg.name}.md"] = render_gate_doc(reg, lock)
    assets = [r for r in ordered(model, lock) if r.assets]
    if assets:
        out[GATE_ASSETS_NATIVE] = render_gate_assets_native(assets, lock)
        for reg in assets:
            out[f"{GATE_CS_DIR}/{reg.type_name}.gen.cs"] = render_gate_assets_cs(reg)
            out[f"{DOCS}/{reg.name}.md"] = render_gate_assets_doc(reg, lock)
    if inst or assets:
        out[f"{GATE_CS_DIR}/GateFieldSchema.gen.cs"] = render_gate_field_schema_cs(inst + assets)
    funcs = [r for r in ordered(model, lock) if r.function]
    if funcs:
        out[GATE_FUNCTIONS_NATIVE] = render_gate_functions_native(funcs, lock, model.root)
        out.update(render_gate_functions_abi_files(funcs, lock, model.root))
        for reg in funcs:
            out[f"{HOOKS_CS_DIR}/{reg.type_name}.gen.cs"] = render_hooks_game_functions_cs(reg, lock)
            out[f"{DOCS}/{reg.name}.md"] = render_gate_functions_doc(reg, lock, public=True)
            out[GATE_FUNCTIONS_INTERNAL_DOC] = render_gate_functions_doc(reg, lock, public=False)
    return out


# ---------------------------------------------------------------- the Gate's instance registries: outputs

GATE_TYPE = {"int": "KILN_REGISTRY_TYPE_INT", "float": "KILN_REGISTRY_TYPE_FLOAT", "time": "KILN_REGISTRY_TYPE_FLOAT",
             "bool": "KILN_REGISTRY_TYPE_BOOL", "enum": "KILN_REGISTRY_TYPE_ENUM", "ref": "KILN_REGISTRY_TYPE_ID",
             "list": "KILN_REGISTRY_TYPE_LIST", "flags": "KILN_REGISTRY_TYPE_LIST"}
GATE_CS_TYPE = {"int": "int", "float": "double", "time": "double", "bool": "bool"}  # everything else reads as JSON text
GATE_CADENCE = {"step": "KILN_GATE_CADENCE_STEP", "change": "KILN_GATE_CADENCE_CHANGE", "inline": "KILN_GATE_CADENCE_INLINE"}
GATE_HOLD = {"pin": "KILN_GATE_PIN", "min": "KILN_GATE_MIN", "max": "KILN_GATE_MAX", "range": "KILN_GATE_RANGE"}


def gate_fields(reg):
    """The instance registry's addressable fields in schema order: every row but a list element's leaves."""
    return [r for r in reg.rows if not r.list_path]


def gate_flags(reg, r):
    f = []
    if r.read_only:
        f.append("KILN_GATE_F_READ_ONLY")
    if reg.doc.get("side", "server") == "client":
        f.append("KILN_GATE_F_CLIENT_OWNED")
    if r.spec.get("save", "world") == "world":
        f.append("KILN_GATE_F_SAVED")
    if r.spec.get("replicates") == "game":
        f.append("KILN_GATE_F_GAME_REPLICATES")
    if r.spec.get("transactional"):
        f.append("KILN_GATE_FIELD_TRANSACTIONAL")
    if r.spec.get("holdLimit") == "step":
        f.append("KILN_GATE_F_HOLD_STEP_LIMIT")
    if r.spec.get("inStep"):
        f.append("KILN_GATE_F_IN_STEP")
    if r.kind in ("list", "flags"):
        f.append("KILN_GATE_F_LIST")
    return " | ".join(f) or "0u"


def render_gate_native(regs, lock):
    out = ["// SPDX-License-Identifier: MIT",
           "// Generated by tools/registrygen/registrygen.py from the instance registries of schema/registry (\"kind\": \"instance\"). Do not edit.",
           "// The Gate's binder descriptors (kiln.internal.gate register_kind, native/core/src/gate_internal.h): one KilnGateFieldDesc per",
           "// field, in schema order (the kind-local field index), with its ids.lock id. A binder copies the array into its KilnGateKindDesc.",
           "#pragma once",
           "#include <cstdint>",
           "",
           "#include \"gate_internal.h\"",
           "#include \"services/kiln_registry.h\"",
           *(["#include \"gate_actions.h\""] if any(r.doc.get("actions") for r in regs) else []),
           "",
           "namespace kiln::gate::schema {",
           ""]
    for reg in regs:
        t = reg.type_name
        out.append(f"// {reg.name} {reg.version}: key {reg.doc['key']}, side {reg.doc.get('side', 'server')}")
        out.append(f"inline constexpr const char k{t}Registry[] = {cstr(reg.name)};")
        out.append(f"inline constexpr uint32_t k{t}Key = {INSTANCE_KEYS[reg.doc['key']]};")
        out.append(f"inline constexpr uint32_t k{t}Side = {'KILN_SIDE_CLIENT' if reg.doc.get('side') == 'client' else 'KILN_SIDE_SERVER'};")
        out.append(f"inline constexpr KilnGateFieldDesc k{t}Fields[] = {{")
        for r in gate_fields(reg):
            holds = " | ".join(f"(1u << {GATE_HOLD[h]})" for h in r.spec.get("holds", [])) or "0u"
            cad = GATE_CADENCE.get(r.spec.get("cadence"), "KILN_GATE_CADENCE_DEFAULT")
            save = "KILN_GATE_SAVE_SESSION" if r.spec.get("save") == "session" else "KILN_GATE_SAVE_WORLD"
            proven = r.spec.get("state", "unproven") == "proven"
            reason = "" if proven else r.spec.get("reason") or "no lab proof of this field on this game build yet"
            lo = r.spec.get("min")
            hi = r.spec.get("max")
            lo_t, hi_t = (cnum(lo), cnum(hi)) if lo is not None or hi is not None else ("1.0", "0.0")  # min > max: no range
            if lo is None and hi is not None:
                lo_t = "-1e308"
            if hi is None and lo is not None:
                hi_t = "1e308"
            ev = ",".join(r.spec.get("values") or []) if r.kind == "enum" else ""
            out.append(f"    {{{{{cstr(r.path)}, {len(r.path.encode())}}}, {GATE_TYPE[r.kind]}, KILN_REGISTRY_APPLIES_NOW, {holds}, {cad},")
            out.append(f"     {gate_flags(reg, r)}, {save}, {'KILN_REGISTRY_MAPPED' if proven else 'KILN_REGISTRY_UNPROVEN'}, {field_id(lock, r)}u,")
            out.append(f"     {lo_t}, {hi_t}, {{{cstr(reason)}, {len(reason.encode())}}}, {{{cstr(ev)}, {len(ev.encode())}}}}},")
        acts = reg.doc.get("actions") or {}
        first_action = len(gate_fields(reg))
        # the actions framework (gate_actions.h): one KILN_GATE_F_ACTION field per action after the value fields
        for a, spec in acts.items():
            proven = spec.get("state", "unproven") == "proven"
            reason = "" if proven else spec.get("reason") or "no lab proof of this action on this game build yet"
            flags = "KILN_GATE_F_ACTION" + (" | KILN_GATE_F_CLIENT_OWNED" if reg.doc.get("side") == "client" else "")
            out.append(f"    {{{{{cstr(a)}, {len(a.encode())}}}, KILN_REGISTRY_TYPE_INT, KILN_REGISTRY_APPLIES_NOW, 0u, KILN_GATE_CADENCE_DEFAULT,")
            out.append(f"     {flags}, KILN_GATE_SAVE_SESSION, {'KILN_REGISTRY_MAPPED' if proven else 'KILN_REGISTRY_UNPROVEN'}, 0u,")
            out.append(f"     1.0, 0.0, {{{cstr(reason)}, {len(reason.encode())}}}, {{\"\", 0}}}},")
        out.append("};")
        out.append(f"inline constexpr uint32_t k{t}FieldCount = sizeof(k{t}Fields) / sizeof(k{t}Fields[0]);")
        if acts:
            out += render_gate_actions(reg, t, first_action)
        out.append("")
    out.append("}  // namespace kiln::gate::schema")
    return "\n".join(out) + "\n"


def cks(text):
    return "{" + cstr(text) + ", " + str(len((text or "").encode())) + "}" if text else "{nullptr, 0}"


def render_gate_actions(reg, t, first):
    """The actions framework's descriptors of one registry (gate_actions.h KilnGateActionDesc, KilnGateActionArg)."""
    out = [f"// {reg.name}'s actions (kiln::gate::actions::Table; field k{t}Field<Name>, table index k{t}Act<Name>)"]
    acts = reg.doc.get("actions") or {}
    for i, (a, spec) in enumerate(acts.items()):
        out.append(f"inline constexpr uint32_t k{t}Field{pascal(a)} = {first + i};")
        out.append(f"inline constexpr uint32_t k{t}Act{pascal(a)} = {i};")
        args = spec.get("arguments") or {}
        if args:
            out.append(f"inline constexpr KilnGateActionArg k{t}{pascal(a)}Args[] = {{")
            for n, aspec in args.items():
                flags = "KILN_GATE_ARG_REQUIRED" if aspec.get("required", True) else "0u"
                lo, hi = aspec.get("min"), aspec.get("max")
                lo_t, hi_t = (cnum(lo), cnum(hi)) if lo is not None or hi is not None else ("1.0", "0.0")
                if lo is None and hi is not None:
                    lo_t = "-1e308"
                if hi is None and lo is not None:
                    hi_t = "1e308"
                vals = ",".join(aspec.get("values") or [])
                out.append(f"    {{{cks(n)}, {ARG_TYPES[aspec['type']]}, {flags}, {lo_t}, {hi_t}, {cks(vals)}, {cks(aspec.get('doc'))}}},")
            out.append("};")
    out.append(f"inline constexpr KilnGateActionDesc k{t}Actions[] = {{")
    for i, (a, spec) in enumerate(acts.items()):
        flags = []
        if spec.get("pending"):
            flags.append("KILN_GATE_ACTION_F_PENDING")
        if spec.get("receipt"):
            flags.append("KILN_GATE_ACTION_F_RECEIPT")
        if reg.doc.get("side") == "client":
            flags.append("KILN_GATE_ACTION_F_CLIENT")
        receipt = json.dumps(spec.get("receipt"), separators=(",", ":")) if spec.get("receipt") else ""
        args = spec.get("arguments") or {}
        arr = f"k{t}{pascal(a)}Args" if args else "nullptr"
        out.append(f"    {{sizeof(KilnGateActionDesc), {first + i}, {cks(a)}, {cks(spec.get('doc'))}, {cks(receipt)}, {arr}, {len(args)}u,")
        out.append(f"     {' | '.join(flags) or '0u'}}},")
    out.append("};")
    out.append(f"inline constexpr uint32_t k{t}ActionCount = sizeof(k{t}Actions) / sizeof(k{t}Actions[0]);")
    return out


CS_KEYWORDS = {"abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue",
               "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally",
               "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
               "long", "namespace", "new", "null", "object", "operator", "out", "override", "params", "private", "protected",
               "public", "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string",
               "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort",
               "using", "virtual", "void", "volatile", "while"}
ARG_CS = {"number": "double", "int": "long", "bool": "bool", "string": "string", "id": "string", "key": "global::Kiln.GateKey",
          "enum": "string", "json": "string"}


def render_gate_cs_action(reg, a, spec):
    """A typed builder of one action: CreatureState.Damage(key, amount, kind = null) -> GateAction (GateArgs inside).

    An action whose C# builder was published key-only (LocalAudio.Voiceover(key): its exact empty request) keeps it, and its
    arguments get a builder of their own name, csBuilder (LocalAudio.PlayVoiceover(key, line, ...)): a second signature under
    the old name, an overload, breaks `var f = LocalAudio.Voiceover;` (CS8917). Both build the same action, by its name. An
    argument with csRequired is a parameter the typed builder requires while the wire keeps it optional (the key-only
    request has none of it; the binder answers a request without it)."""
    if spec.get("csBuilder"):  # the key-only builder exactly as published, then the typed one
        return (render_gate_cs_builder(a, {**spec, "arguments": {}}, pascal(a), "")
                + render_gate_cs_builder(a, spec, spec["csBuilder"], f" {pascal(a)}(key) builds the request with no arguments.", True))
    return render_gate_cs_builder(a, spec, pascal(a), "")


CS_ARGS_LOCAL = "a"  # the GateArgs local of every builder: no argument's parameter takes its name (check_action)


def cs_param_name(n):
    """The C# parameter of argument n in its action's builders: the key's own parameter is key (an argument key is keyArgument),
    a C# keyword is escaped (@class). check_action checks that the parameters of one action are distinct names."""
    p = n + "Argument" if n == "key" else n
    return "@" + p if p in CS_KEYWORDS else p


def render_gate_cs_builder(a, spec, method, note, typed=False):
    """One builder method of action a, named method; note: what follows the action's doc in its summary. typed: the csBuilder
    one, the only builder whose parameters csRequired makes required (the key-only one keeps every wire-optional one optional)."""
    args = list((spec.get("arguments") or {}).items())
    needed = lambda s: s.get("required", True) or (typed and s.get("csRequired"))  # noqa: E731
    req = [(n, s) for n, s in args if needed(s)]
    opt = [(n, s) for n, s in args if not needed(s)]
    params, body, loc = ["global::Kiln.GateKey key"], [], CS_ARGS_LOCAL

    for n, s in req + opt:
        p, optional = cs_param_name(n), (n, s) in opt
        if s["type"] == "vec3":
            params.append(f"global::System.Numerics.Vector3{'?' if optional else ''} {p}{' = null' if optional else ''}")
            v = f"{p}.Value" if optional else p
            line = f"{loc}.Set({json.dumps(n)}, {v}.X, {v}.Y, {v}.Z);"
        else:
            cs = ARG_CS[s["type"]]
            nullable = optional and not cs.startswith("string")
            params.append(f"{cs}{'?' if optional else ''} {p}{' = null' if optional else ''}")
            call = "SetJson" if s["type"] == "json" else "Set"
            line = f"{loc}.{call}({json.dumps(n)}, {p}{'.Value' if nullable else ''});"
        body.append(f"        if ({p} != null) {line}" if optional else f"        {line}")
    lines = summary(spec.get("doc", a) + (" The game finishes it in a later step (its result is pending first)." if spec.get("pending") else "")
                    + note, "    ")
    lines.append(f"    public static global::Kiln.GateAction {method}({', '.join(params)})")
    lines.append("    {")
    lines.append(f"        var {loc} = new global::Kiln.GateArgs();")
    lines += body
    lines.append(f"        return global::Kiln.GateActions.Of(Name, key, {json.dumps(a)}, {loc});")
    lines.append("    }")
    return lines


def gate_cs_tree(reg):
    """Kiln.Gate's class of an instance registry as render_gate_cs writes it: (tree, class_name). tree: the fields by struct path
    ({"health": Row, "attributes": {"stamina": Row}}); class_name: each struct path's nested static class ("attributes" ->
    Attributes; a struct's csName names its class). check_gate_cs_names checks these very names."""
    tree, class_name = {}, {}
    for r in gate_fields(reg):
        node, fields = tree, reg.doc.get("fields") or {}
        parts = r.path.split(".")
        for i, part in enumerate(parts[:-1]):
            spec = fields.get(part) or {}
            class_name[".".join(parts[:i + 1])] = str(spec.get("csName") or pascal(part))
            fields = spec.get("fields") or {}
            node = node.setdefault(part, {})
        node[parts[-1]] = r
    return tree, class_name


def scope_name_errors(cls, members):
    """The members one C# class declares (cls: its dotted name in Kiln; members: [(who, C# name, what it is)] in the order the
    generator writes them): a name once in the class (CS0102), and never the class's own (CS0542)."""
    errs, seen, own = [], {}, cls.rsplit(".", 1)[-1]
    for who, name, what in members:
        if name == own:
            errs.append(f"{who}: Kiln.{cls}.{name} has the name of the class it is in (CS0542): rename it (a struct: its csName; "
                        f"the registry's class: its typeName)")
        elif name in seen:
            errs.append(f"{who}: Kiln.{cls}.{name} is also {seen[name]} (a C# class declares a name once, CS0102): rename one "
                        f"(a struct: its csName)")
        else:
            seen[name] = what
    return errs


def check_gate_cs_names(reg):
    """Codex R3-08: the members of Kiln.Gate's generated class, by the names the generator gives them, in each C# scope: an
    instance registry's class (the Name constant, each field's GateField, each struct's nested class, each action's builder) and
    each nested class (its fields and structs); an asset registry's class (Name and each field's GateField). The sibling-field
    csName check (walk) alone let a root struct renamed Name through, and the generated C# did not compile."""
    const = (reg.name, "Name", "the registry's Name constant")
    if reg.assets:
        return scope_name_errors(reg.type_name, [const] + [(f"{reg.name}.{r.path}", pascal(r.path),
                                                            f"the GateField of {reg.name}.{r.path}") for r in gate_fields(reg)])
    tree, class_name = gate_cs_tree(reg)
    errs = []

    def scope(node, cls, prefix, extra):
        members = []
        for key, v in node.items():
            q = f"{reg.name}.{prefix}{key}"
            if isinstance(v, dict):
                members.append((q, class_name[prefix + key], f"the nested class of {q}"))
            else:
                members.append((q, pascal(key), f"the GateField of {q}"))
        errs.extend(scope_name_errors(cls, ([const] if not prefix else []) + members + extra))
        for key, v in node.items():
            if isinstance(v, dict):
                scope(v, f"{cls}.{class_name[prefix + key]}", prefix + key + ".", [])

    actions = reg.doc.get("actions") if isinstance(reg.doc.get("actions"), dict) else {}
    builders = [(f"{reg.name} action {a}", pascal(a), f"the builder of the action {a}") for a in actions]
    builders += [(f"{reg.name} action {a}", str(spec["csBuilder"]), f"the typed builder of the action {a}")
                 for a, spec in actions.items() if isinstance(spec, dict) and isinstance(spec.get("csBuilder"), str)]
    scope(tree, reg.type_name, "", builders)
    return errs


def gate_json_note(r):
    """How a GateField<string>'s value travels (instance and asset statics): a read-only field is only ever read."""
    return "read as JSON" if r.read_only else "read and written as JSON"


def render_gate_cs(reg):
    xid = reg.doc.get("experimentalId")
    exp = f'[global::System.Diagnostics.CodeAnalysis.Experimental("{xid}")]\n' if reg.doc.get("stability") == "experimental" and xid else ""
    lines = [CS_HEADER.format(src=reg.src).rstrip("\n"), "#nullable enable", "namespace Kiln;", ""]
    lines += summary(reg.doc.get("doc", reg.name) + f" The Gate's instance registry {reg.name}: one value per {reg.doc['key']} key.", "")
    lines.append(f"{exp}public static class {reg.type_name}")
    lines.append("{")
    lines.append(f"    /// <summary>The registry's name: <c>{xml(reg.name)}</c>.</summary>")
    lines.append(f"    public const string Name = {json.dumps(reg.name)};")
    tree, class_name = gate_cs_tree(reg)

    def emit(node, indent, prefix=""):
        for key, v in node.items():
            pad = " " * indent
            if isinstance(v, dict):
                lines.append(f"{pad}/// <summary>The <c>{xml(key)}</c> fields.</summary>")
                lines.append(f"{pad}public static class {class_name[prefix + key]}")
                lines.append(f"{pad}{{")
                emit(v, indent + 4, prefix + key + ".")
                lines.append(f"{pad}}}")
                continue
            r = v
            cs = GATE_CS_TYPE.get(r.kind, "string")
            bits = []
            if r.read_only:
                bits.append("read-only")
            if r.spec.get("holds"):
                bits.append("holds " + ", ".join(r.spec["holds"]) + f" ({r.spec.get('cadence')})")
            if r.spec.get("holdLimit") == "step":
                bits.append("the game acts on it inside one step: a hold restores it after the step")
            if r.spec.get("inStep"):
                bits.append("held inside the game's step only" if r.spec.get("cadence") == "inline"
                            else "GateCadence.Inline holds it inside the game's step")
            if cs == "string":
                bits.append(gate_json_note(r))
            tail = f" ({'; '.join(bits)})" if bits else ""
            lines.extend(summary((r.spec.get("doc") or r.path) + tail, pad))
            lines.append(f"{pad}public static readonly global::Kiln.GateField<{cs}> {pascal(key)} = new({json.dumps(reg.name)}, {json.dumps(r.path)});")
    emit(tree, 4)
    for a, spec in (reg.doc.get("actions") or {}).items():
        lines += render_gate_cs_action(reg, a, spec)
    lines.append("}")
    return "\n".join(lines) + "\n"


def render_gate_doc(reg, lock):
    q = "\x60"
    fields = gate_fields(reg)
    acts = reg.doc.get("actions") or {}
    refs = "Kiln.Gate: " + q + f"{reg.type_name}.<Field>" + q + "; refs: " + q + f"{reg.name}[<key>].<field>" + q + "."
    if any(not r.read_only for r in fields):
        values = ("- Values are live: a write applies at the Gate's next turn (one-time, owned by the mod), a hold is re-applied at its "
                  "cadence until released. " + refs)
    else:  # nothing here takes a write or a hold (gate_core.cpp refuses both); a read keeps its own refusals
        values = ("- Read-only: mods read these values; the Gate refuses a write or a hold of any of them"
                  + ("; the actions below are requests of their own" if acts else "")
                  + ". A read can still fail: on the wrong side or thread, or for a key with no value. " + refs)
    lines = [f"# {reg.name} (instance registry)", "",
             f"Generated from schema/registry/{reg.src} by tools/registrygen/registrygen.py: edit the schema, never this page.", "",
             reg.doc.get("doc", ""), "",
             f"- Key: {q}{reg.doc['key']}{q} (one value per {reg.doc['key']}); side: {reg.doc.get('side', 'server')}; version {reg.version}"
             + (f", experimental ({reg.doc.get('experimentalId')})" if reg.doc.get("stability") == "experimental" else ""),
             values, "",
             "| Field | Type | Holds | Cadence | Saved | Notes |", "|---|---|---|---|---|---|"]
    for r in fields:
        notes = []
        if r.read_only:
            notes.append("read-only")
        if r.spec.get("holdLimit") == "step":
            notes.append("the game acts on it inside one step: a min hold does not prevent what the game did meanwhile")
        if r.spec.get("inStep"):
            notes.append("held inside the game's step only, never written" if r.spec.get("cadence") == "inline"
                         else "cadence inline holds it inside the game's step")
        if r.spec.get("replicates"):
            notes.append(f"replicated by {r.spec['replicates']}")
        if r.spec.get("state", "unproven") == "unproven":
            why = r.spec.get("reason") or "no lab proof of this field on this game build yet"
            # the state blocks no read; the row names no reason, as a native ticket and Kiln.Gate's Hold give different ones (gate.md)
            notes.append(f"unproven: reads not blocked, writes and holds refused ({why})" if r.read_only
                         else f"unproven: writes refused ({why})")
        if r.spec.get("doc"):
            notes.append(r.spec["doc"])
        lines.append(f"| {q}{r.path}{q} | {type_text(r)} | {', '.join(r.spec.get('holds', [])) or '-'} | {r.spec.get('cadence', '-')} | "
                     f"{r.spec.get('save', 'world')} | {'; '.join(notes)} |")
    if acts:
        lines += ["", "| Action | Arguments | What it does |", "|---|---|---|"]
        for a, spec in acts.items():
            def arg_text(k, sp):
                t = sp.get("type", "?") + ("" if sp.get("required", True) else ", needed" if sp.get("csRequired") else ", optional")
                if sp.get("min") is not None or sp.get("max") is not None:
                    t += f", {sp.get('min', '')}..{sp.get('max', '')}"
                if sp.get("values"):
                    t += ": " + "/".join(sp["values"])
                return f"{q}{k}{q} ({t})"
            what = spec.get("doc", "")
            if spec.get("csBuilder"):
                what += (f" Kiln.Gate: {q}{reg.type_name}.{spec['csBuilder']}(key, ...){q} with its arguments; "
                         f"{q}{reg.type_name}.{pascal(a)}(key){q} builds the request with none (a needed argument left out is "
                         "refused). The wire keeps every argument optional.")
            if spec.get("receipt"):
                what += " Receipt: " + ", ".join(f"{q}{k}{q} ({v})" for k, v in spec["receipt"].items()) + "."
            if spec.get("pending"):
                what += " Pending first: the game finishes it in a later step."
            if spec.get("state", "unproven") == "unproven":
                what += " Unproven: refused (" + (spec.get("reason") or "no lab proof of this action on this game build yet") + ")."
            lines.append(f"| {q}{a}{q} | {', '.join(arg_text(k, sp) for k, sp in (spec.get('arguments') or {}).items()) or '-'} | {what} |")
    return "\n".join(lines) + "\n"


# ---------------------------------------------------------------- the Gate's asset registry: outputs

GATE_APPLIES = {"now": "KILN_REGISTRY_APPLIES_NOW", "worldLoad": "KILN_REGISTRY_APPLIES_WORLDLOAD", "restart": "KILN_REGISTRY_APPLIES_RESTART"}


def render_gate_assets_native(regs, lock):
    out = ["// SPDX-License-Identifier: MIT",
           "// Generated by tools/registrygen/registrygen.py from the asset registry of schema/registry (\"kind\": \"assets\"). Do not edit.",
           "// kiln.assets' binder descriptors (kiln.internal.gate register_kind, native/core/src/gate_internal.h): one KilnGateFieldDesc per",
           "// field, in schema order (the kind-local field index), with its ids.lock id. The kind is LAYERED (kiln.assets keeps each owner's",
           "// layers) and NO_SAVE (the layers come back with their mods at each start).",
           "#pragma once",
           "#include <cstdint>",
           "",
           "#include \"gate_internal.h\"",
           "#include \"services/kiln_registry.h\"",
           "",
           "namespace kiln::gate::schema {",
           ""]
    for reg in regs:
        t = reg.type_name
        side = reg.doc.get("side", "both")
        out.append(f"// {reg.name} {reg.version}: key {reg.doc['key']}, side {side}")
        out.append(f"inline constexpr const char k{t}Registry[] = {cstr(reg.name)};")
        out.append(f"inline constexpr uint32_t k{t}Key = {ASSET_KEYS[reg.doc['key']]};")
        out.append(f"inline constexpr uint32_t k{t}Space = KILN_GATE_SPACE_ASSET;")
        out.append(f"inline constexpr KilnGateFieldDesc k{t}Fields[] = {{")
        for r in gate_fields(reg):
            flags = ["KILN_GATE_F_READ_ONLY"] if r.read_only else []
            if r.kind in ("list", "flags"):
                flags.append("KILN_GATE_F_LIST")
            if side == "client":
                flags.append("KILN_GATE_F_CLIENT_OWNED")
            lo, hi = r.spec.get("min"), r.spec.get("max")
            lo_t, hi_t = (cnum(lo), cnum(hi)) if lo is not None or hi is not None else ("1.0", "0.0")  # min > max: no range
            ev = ",".join(r.spec.get("values") or []) if r.kind == "enum" else ""
            out.append(f"    {{{{{cstr(r.path)}, {len(r.path.encode())}}}, {GATE_TYPE[r.kind]}, {GATE_APPLIES[r.applies]}, 0u, KILN_GATE_CADENCE_DEFAULT,")
            out.append(f"     {' | '.join(flags) or '0u'}, KILN_GATE_SAVE_SESSION, KILN_REGISTRY_MAPPED, {field_id(lock, r)}u,")
            out.append(f"     {lo_t}, {hi_t}, {{\"\", 0}}, {{{cstr(ev)}, {len(ev.encode())}}}}},")
        out.append("};")
        out.append(f"inline constexpr uint32_t k{t}FieldCount = sizeof(k{t}Fields) / sizeof(k{t}Fields[0]);")
        out.append("")
    out.append("}  // namespace kiln::gate::schema")
    return "\n".join(out) + "\n"


def render_gate_field_schema_cs(regs):
    """Internal Gate field metadata for Kiln.Gate: enum names (for Gate.Hold by name) and unsigned 32-bit int ranges
    (non-asset int with 0 <= min and int.MaxValue < max <= uint.MaxValue, for GateField<int> fields carrying 32-bit unsigned ids)."""
    enums = []
    u32s = []
    for reg in regs:
        for r in gate_fields(reg):
            if r.kind == "enum" and r.spec.get("values"):
                enums.append((reg.name, r.path, list(r.spec["values"])))
            if not reg.assets and r.kind == "int":
                lo, hi = r.spec.get("min"), r.spec.get("max")
                if isinstance(lo, (int, float)) and not isinstance(lo, bool) and lo >= 0 and \
                        isinstance(hi, (int, float)) and not isinstance(hi, bool) and 2147483647 < hi <= 4294967295:
                    u32s.append((reg.name, r.path))
    lines = [
        "// SPDX-License-Identifier: MIT",
        "// Generated by tools/registrygen/registrygen.py from schema/registry/*.json. Do not edit.",
        "#nullable enable",
        "namespace Kiln;",
        "",
        "internal static class GateFieldSchema",
        "{",
    ]
    # share identical value lists (e.g. creatureState.relations.*) as static readonly arrays
    shared = {}
    for _, _, vals in enums:
        key = tuple(vals)
        if key not in shared:
            shared[key] = f"Values{len(shared)}"
    for key, name in shared.items():
        items = ", ".join(json.dumps(v) for v in key)
        lines.append(f"    private static readonly string[] {name} = [{items}];")
    lines.append("")
    lines.append("    internal static string[]? EnumValues(string registry, string field) => (registry, field) switch")
    lines.append("    {")
    for reg_name, path, vals in enums:
        lines.append(f"        ({json.dumps(reg_name)}, {json.dumps(path)}) => {shared[tuple(vals)]},")
    lines.append("        _ => null,")
    lines.append("    };")
    lines.append("")
    lines.append("    internal static bool IsUnsignedInt32(string registry, string field) => (registry, field) switch")
    lines.append("    {")
    for reg_name, path in u32s:
        lines.append(f"        ({json.dumps(reg_name)}, {json.dumps(path)}) => true,")
    lines.append("        _ => false,")
    lines.append("    };")
    lines.append("}")
    return "\n".join(lines) + "\n"


def render_gate_assets_cs(reg):
    xid = reg.doc.get("experimentalId")
    exp = f'[global::System.Diagnostics.CodeAnalysis.Experimental("{xid}")]\n' if reg.doc.get("stability") == "experimental" and xid else ""
    lines = [CS_HEADER.format(src=reg.src).rstrip("\n"), "#nullable enable", "namespace Kiln;", ""]
    lines += summary(reg.doc.get("doc", reg.name) + f" The Gate's asset registry {reg.name}: refs assets[<asset id>].<field>.", "")
    lines.append(f"{exp}public static class {reg.type_name}")
    lines.append("{")
    lines.append(f"    /// <summary>The registry's name: <c>{xml(reg.name)}</c>.</summary>")
    lines.append(f"    public const string Name = {json.dumps(reg.name)};")
    for r in gate_fields(reg):
        cs = "long" if r.kind == "int" else GATE_CS_TYPE.get(r.kind, "string")  # an asset's whole numbers are 64-bit (loaded scalars)
        bits = ["read-only" if r.read_only else "a layer of the writing mod"]
        if cs == "string":
            bits.append(gate_json_note(r))
        lines.extend(summary((r.spec.get("doc") or r.path) + f" ({'; '.join(bits)})", "    "))
        lines.append(f"    public static readonly global::Kiln.GateField<{cs}> {pascal(r.path)} = new({json.dumps(reg.name)}, {json.dumps(r.path)}, global::Kiln.GateSpace.Asset);")
    lines.append("}")
    return "\n".join(lines) + "\n"


def render_gate_assets_doc(reg, lock):
    q = "\x60"
    lines = [f"# {reg.name} (asset registry)", "",
             f"Generated from schema/registry/{reg.src} by tools/registrygen/registrygen.py: edit the schema, never this page.", "",
             reg.doc.get("doc", ""), "",
             f"- Key: an asset id; side: {reg.doc.get('side', 'both')}; version {reg.version}"
             + (f", experimental ({reg.doc.get('experimentalId')})" if reg.doc.get("stability") == "experimental" else ""),
             "- A write is a layer of the writing mod (kiln.assets keeps each owner's layers; the last one is served). Removing the mod "
             "takes its layers off. Kiln.Gate: " + q + f"{reg.type_name}.<Field>" + q + "; refs: " + q + f"{reg.name}[<asset id>].<field>" + q
             + ". The report: registry.json's " + q + "assets" + q + " member (every entry with a layer, its layers and the conflicts).", "",
             "| Field | Type | Applies | Notes |", "|---|---|---|---|"]
    for r in gate_fields(reg):
        notes = ["read-only" if r.read_only else "a layer"]
        if r.spec.get("doc"):
            notes.append(r.spec["doc"])
        lines.append(f"| {q}{r.path}{q} | {type_text(r)} | {r.applies} | {'; '.join(notes)} |")
    return "\n".join(lines) + "\n"


# ---------------------------------------------------------------- the Gate's function registry ("kind": "function")

GF_ENTRY_ID = re.compile(r"^[a-z][A-Za-z0-9]*\.[a-z][A-Za-z0-9]*$")
GF_PARAM_NAME = re.compile(r"^[a-z][A-Za-z0-9_]*$")
GF_TAP_NAME = re.compile(r"^[a-z][A-Za-z0-9]*$")
GF_REL32_HOLE = re.compile(r"\{([A-Za-z0-9_./-]+):rel32\}")
GF_STACK_REG = re.compile(r"^stack([0-9]|1[0-5])$")
GF_REFLECTED_PREFIXES = ("enum:", "struct:", "ptr:", "constPtr:", "byval:")
GF_REFLECTED_NAME = re.compile(r"^[A-Za-z_][A-Za-z0-9_:<>,]*$")

GF_SIDES = {"server": "KILN_GF_SIDE_SERVER", "client": "KILN_GF_SIDE_CLIENT", "both": "KILN_GF_SIDE_BOTH"}
GF_THREADS = {
    "any": "KILN_GF_THREAD_ANY",
    "serverTick": "KILN_GF_THREAD_SERVER_TICK",
    "clientMain": "KILN_GF_THREAD_CLIENT_MAIN",
    "render": "KILN_GF_THREAD_RENDER",
    "jobWorker": "KILN_GF_THREAD_JOB_WORKER",
}
GF_STABILITIES = {
    "internal": "KILN_GF_STABILITY_INTERNAL",
    "service": "KILN_GF_STABILITY_SERVICE",
    "advanced": "KILN_GF_STABILITY_ADVANCED",
}
GF_MODES = {
    "call": "KILN_GF_MODE_CALL",
    "observe": "KILN_GF_MODE_OBSERVE",
    "before": "KILN_GF_MODE_BEFORE",
    "after": "KILN_GF_MODE_AFTER",
    "cancel": "KILN_GF_MODE_CANCEL",
    "override": "KILN_GF_MODE_OVERRIDE",
}
GF_TAP_MODES = {"observe": "KILN_GF_TAP_OBSERVE", "modify": "KILN_GF_TAP_MODIFY"}
# A link order's owner names (kiln.hooks before/after: comma-separated, matched loosely by hooks_chain.cpp norm_owner)
GF_ORDER_OWNER = re.compile(r"^[A-Za-z0-9_.:-]+$")
GF_ORDER_KEYS = ("priority", "before", "after")

# Primitive canonical type -> (C++ type, KILN_SIG_* macro, byte size, is_float)
GF_PRIMITIVES = {
    "void": ("void", "KILN_SIG_VOID", 0, False),
    "bool": ("bool", "KILN_SIG_BOOL", 1, False),
    "s8": ("int8_t", "KILN_SIG_S8", 1, False),
    "u8": ("uint8_t", "KILN_SIG_U8", 1, False),
    "s16": ("int16_t", "KILN_SIG_S16", 2, False),
    "u16": ("uint16_t", "KILN_SIG_U16", 2, False),
    "s32": ("int32_t", "KILN_SIG_S32", 4, False),
    "u32": ("uint32_t", "KILN_SIG_U32", 4, False),
    "s64": ("int64_t", "KILN_SIG_S64", 8, False),
    "u64": ("uint64_t", "KILN_SIG_U64", 8, False),
    "f32": ("float", "KILN_SIG_F32", 4, True),
    "f64": ("double", "KILN_SIG_F64", 8, True),
    "xmm128": ("KilnXmm", "KILN_SIG_BYVAL", 16, False),
    "opaquePtr": ("void*", "KILN_SIG_PTR", 8, False),
    "constOpaquePtr": ("const void*", "KILN_SIG_PTR", 8, False),
    "sretPtr": ("void*", "KILN_SIG_PTR", 8, False),
    "entityId": ("uint32_t", "KILN_SIG_U32", 4, False),
    "slotId": ("uint64_t", "KILN_SIG_U64", 8, False),
}

# x86-64 register table: name -> (KilnRegisters field, KILN_GF_REG_* macro, bit, width_bytes, is_xmm)
GF_REGS = {}
for _i in range(16):
    GF_REGS[f"xmm{_i}"] = (f"xmm{_i}", f"KILN_GF_REG_XMM{_i}", _i, 16, True)
for _bit, (_r64, _r32, _r16, _r8) in enumerate([
    ("rax", "eax", "ax", "al"),
    ("rbx", "ebx", "bx", "bl"),
    ("rcx", "ecx", "cx", "cl"),
    ("rdx", "edx", "dx", "dl"),
    ("rsi", "esi", "si", "sil"),
    ("rdi", "edi", "di", "dil"),
    ("rbp", "ebp", "bp", "bpl"),
    ("rsp", "esp", "sp", "spl"),
    ("r8", "r8d", "r8w", "r8b"),
    ("r9", "r9d", "r9w", "r9b"),
    ("r10", "r10d", "r10w", "r10b"),
    ("r11", "r11d", "r11w", "r11b"),
    ("r12", "r12d", "r12w", "r12b"),
    ("r13", "r13d", "r13w", "r13b"),
    ("r14", "r14d", "r14w", "r14b"),
    ("r15", "r15d", "r15w", "r15b"),
], start=16):
    _macro = f"KILN_GF_REG_{_r64.upper()}"
    GF_REGS[_r64] = (_r64, _macro, _bit, 8, False)
    GF_REGS[_r32] = (_r64, _macro, _bit, 4, False)
    GF_REGS[_r16] = (_r64, _macro, _bit, 2, False)
    GF_REGS[_r8] = (_r64, _macro, _bit, 1, False)
GF_REGS["rflags"] = ("rflags", "KILN_GF_REG_RFLAGS", 32, 8, False)
GF_REGS["trampoline_rsp"] = ("trampoline_rsp", "KILN_GF_REG_TRAMPOLINE_RSP", 33, 8, False)
GF_REGS["rip"] = ("rip", "KILN_GF_REG_RIP", 34, 8, False)

GF_WIN64_GPR_POS = (
    ("rcx", "ecx", "cx", "cl"),
    ("rdx", "edx", "dx", "dl"),
    ("r8", "r8d", "r8w", "r8b"),
    ("r9", "r9d", "r9w", "r9b"),
)

GF_RESERVED_PARAM_NAMES = {
    "caller", "cancelled", "result", "cancel", "set_result",
    "call_original", "original_called", "sret_out", "flush_", "api_", "call_",
}
GF_RESERVED_TAP_NAMES = {"caller", "from_regs_", "flush_"}
# orig_<name>_: the entry snapshot BeforeEvent, OverrideEvent and ModifyEvent compare against to write back only changes
GF_RESERVED_SNAPSHOT = re.compile(r"^orig_.*_$")

CPP_KEYWORDS = {
    "alignas", "alignof", "and", "and_eq", "asm", "auto", "bitand", "bitor", "bool", "break", "case", "catch", "char",
    "char8_t", "char16_t", "char32_t", "class", "compl", "concept", "const", "consteval", "constexpr", "constinit",
    "const_cast", "continue", "co_await", "co_return", "co_yield", "decltype", "default", "delete", "do", "double",
    "dynamic_cast", "else", "enum", "explicit", "export", "extern", "false", "float", "for", "friend", "goto", "if",
    "inline", "int", "long", "mutable", "namespace", "new", "noexcept", "not", "not_eq", "nullptr", "operator", "or",
    "or_eq", "private", "protected", "public", "register", "reinterpret_cast", "requires", "return", "short", "signed",
    "sizeof", "static", "static_assert", "static_cast", "struct", "switch", "template", "this", "thread_local", "throw",
    "true", "try", "typedef", "typeid", "typename", "union", "unsigned", "using", "virtual", "void", "volatile",
    "wchar_t", "while", "xor", "xor_eq",
}


def _gf_sides_list(side):
    return ("server", "client") if side == "both" else (side,)


def _compose_sigdb_symbols(root):
    """Compose sigdb/symbols/{server,client}.json + .d overlays matching tools/sigport/sides.py.
    Returns None when sigdb/symbols/ is not present (bare synthetic test trees)."""
    sym_dir = Path(root) / "sigdb" / "symbols"
    if not sym_dir.is_dir():
        return None
    out = {}
    for side in ("server", "client"):
        base_file = sym_dir / f"{side}.json"
        if not base_file.is_file():
            out[side] = set()
            continue
        docs = [json.loads(base_file.read_text(encoding="utf-8"))]
        own_dir = sym_dir / f"{side}.d"
        own = {p.name: p for p in sorted(own_dir.glob("*.json"))} if own_dir.is_dir() else {}
        if side == "server":
            docs += [json.loads(p.read_text(encoding="utf-8")) for p in own.values()]
        else:
            srv_dir = sym_dir / "server.d"
            shared = {p.name: p for p in sorted(srv_dir.glob("*.json"))} if srv_dir.is_dir() else {}
            for fname in sorted(set(shared) | set(own)):
                if fname in own:
                    over = json.loads(own[fname].read_text(encoding="utf-8"))
                    ext = over.get("extends")
                    if ext and (sym_dir / ext).is_file():
                        base = json.loads((sym_dir / ext).read_text(encoding="utf-8"))
                        merged_doc = {}
                        for sec in ("symbols", "constants", "features"):
                            dst = dict(base.get(sec) or {})
                            for k, v in (over.get(sec) or {}).items():
                                dst[k] = v
                            for k in (over.get("remove") or {}).get(sec, []):
                                dst.pop(k, None)
                            merged_doc[sec] = dst
                        docs.append(merged_doc)
                    else:
                        docs.append(over)
                else:
                    docs.append(json.loads(shared[fname].read_text(encoding="utf-8")))
        names = set()
        for doc in docs:
            syms = doc.get("symbols") or {}
            names.update(syms.keys())
            for defn in syms.values():
                if isinstance(defn, dict):
                    for finder in defn.get("find") or []:
                        if isinstance(finder, dict):
                            for m in GF_REL32_HOLE.finditer(str(finder.get("pattern") or "")):
                                names.add(m.group(1))
        out[side] = names
    return out


def _load_reflected_types(root):
    """Load the latest schema-2 sigdb/types/{server,client}/*.json dump per side.
    Returns None when sigdb/types/ is absent (bare test trees)."""
    types_dir = Path(root) / "sigdb" / "types"
    if not types_dir.is_dir():
        return None
    builds_dir = Path(root) / "sigdb" / "builds"
    out = {}
    for side in ("server", "client"):
        sdir = types_dir / side
        if not sdir.is_dir():
            out[side] = {}
            continue
        candidates = []
        for p in sorted(sdir.glob("*.json")):
            try:
                doc = json.loads(p.read_text(encoding="utf-8"))
            except (OSError, ValueError):
                continue
            if doc.get("schema") != 2:
                continue
            sb = 0
            bfile = builds_dir / side / p.name
            if bfile.is_file():
                try:
                    sb = int(json.loads(bfile.read_text(encoding="utf-8")).get("steam_build", 0) or 0)
                except (OSError, ValueError, TypeError):
                    sb = 0
            candidates.append((sb, p.name, doc))
        if not candidates:
            out[side] = {}
            continue
        _, _, best = max(candidates, key=lambda x: (x[0], x[1]))
        tmap = {}
        tlist = best.get("types")
        if isinstance(tlist, list):
            for t in tlist:
                if isinstance(t, dict) and isinstance(t.get("qualifiedName"), str):
                    tmap[t["qualifiedName"]] = t
        elif isinstance(tlist, dict):
            for k, v in tlist.items():
                tmap[k] = v if isinstance(v, dict) else {"qualifiedName": k}
        for extra_sec in ("components", "events"):
            for qn in best.get(extra_sec) or []:
                if isinstance(qn, str) and qn not in tmap:
                    tmap[qn] = {"qualifiedName": qn}
        out[side] = tmap
    return out


def _gf_parse_type(tref):
    """Returns (kind_tag, payload) or (None, None) if invalid.
    kind_tag is 'primitive' or one of 'enum', 'struct', 'ptr', 'constPtr', 'byval'."""
    if not isinstance(tref, str) or not tref:
        return None, None
    if tref in GF_PRIMITIVES:
        return "primitive", tref
    for pref in GF_REFLECTED_PREFIXES:
        if tref.startswith(pref):
            qname = tref[len(pref):]
            if qname and GF_REFLECTED_NAME.match(qname):
                return pref[:-1], qname
            return None, None
    return None, None


def _gf_type_info(tref, reflected_by_side, side, reg=None, explicit_size=None, is_return=False, sret=False):
    """Resolve canonical type string to (cpp_type, kiln_sig_kind, byte_size, is_float)."""
    tag, payload = _gf_parse_type(tref)
    if tag == "primitive":
        return GF_PRIMITIVES[payload]
    # Look up reflected type metadata if available
    tinfo = None
    if reflected_by_side:
        for s in _gf_sides_list(side):
            if payload in reflected_by_side.get(s, {}):
                tinfo = reflected_by_side[s][payload]
                break
    if tag == "ptr":
        return ("void*", "KILN_SIG_PTR", 8, False)
    if tag == "constPtr":
        return ("const void*", "KILN_SIG_PTR", 8, False)
    if tag == "enum":
        size = explicit_size or (int(tinfo["size"]) if isinstance(tinfo, dict) and tinfo.get("size") else None)
        if size is None and reg and reg in GF_REGS and not GF_REGS[reg][4]:
            size = GF_REGS[reg][3]
        size = size or 4
        inner = str(tinfo.get("inner", "")) if isinstance(tinfo, dict) else ""
        signed = "sint" in inner or inner.startswith("int")
        table = {
            (1, False): ("uint8_t", "KILN_SIG_U8", 1, False),
            (1, True): ("int8_t", "KILN_SIG_S8", 1, False),
            (2, False): ("uint16_t", "KILN_SIG_U16", 2, False),
            (2, True): ("int16_t", "KILN_SIG_S16", 2, False),
            (4, False): ("uint32_t", "KILN_SIG_U32", 4, False),
            (4, True): ("int32_t", "KILN_SIG_S32", 4, False),
            (8, False): ("uint64_t", "KILN_SIG_U64", 8, False),
            (8, True): ("int64_t", "KILN_SIG_S64", 8, False),
        }
        return table.get((size, signed), ("uint32_t", "KILN_SIG_U32", 4, False))
    if tag == "struct":
        size = explicit_size or (int(tinfo["size"]) if isinstance(tinfo, dict) and tinfo.get("size") else 0)
        if is_return:
            return ("void*" if sret else "uint64_t", "KILN_SIG_STRUCT", size, False)
        return ("void*", "KILN_SIG_PTR", 8, False)
    if tag == "byval":
        size = explicit_size or (int(tinfo["size"]) if isinstance(tinfo, dict) and tinfo.get("size") else 8)
        cpp = "uint64_t" if size in (1, 2, 4, 8) else "const void*"
        return (cpp, "KILN_SIG_BYVAL", size, False)
    return ("uint64_t", "KILN_SIG_U64", 8, False)


def _gf_priority(item):
    """The kiln.hooks priority of an entry's or tap's link: its "order"'s, 0 without one (the higher runs first)."""
    order = item.get("order")
    p = order.get("priority") if isinstance(order, dict) else None
    return p if isinstance(p, int) else 0


def _gf_check_order(where, order, errs):
    """An entry's or tap's "order": the multiplexer link's kiln.hooks order (priority, before, after owner lists)."""
    if not isinstance(order, dict) or not order:
        errs.append(f"{where}: order must be a non-empty object with priority, before and/or after")
        return
    for k in order:
        if k not in GF_ORDER_KEYS:
            errs.append(f"{where}: unknown key \"{k}\" in order")
    if "priority" in order:
        pr = order["priority"]
        if type(pr) is not int or not -(1 << 31) <= pr < (1 << 31):
            errs.append(f"{where}: order.priority must be a 32-bit signed integer")
    for k in ("before", "after"):
        if k not in order:
            continue
        v = order[k]
        toks = v.split(",") if isinstance(v, str) else []
        if not toks or any(not GF_ORDER_OWNER.match(tok) for tok in toks):
            errs.append(f"{where}: order.{k} must be comma-separated owner names (e.g. \"kiln.set,kiln.npcai\")")


def _gf_check_type(where, tref, allow_void, allow_sret_ptr, side, reflected, errs, allow_xmm128=False):
    tag, payload = _gf_parse_type(tref)
    if tag is None:
        errs.append(f"{where}: invalid type {tref!r}")
        return False
    if tag == "primitive":
        if payload == "void" and not allow_void:
            errs.append(f"{where}: type 'void' is valid for returns only")
            return False
        if payload == "sretPtr" and not allow_sret_ptr:
            errs.append(f"{where}: type 'sretPtr' is valid for parameters only")
            return False
        if payload == "xmm128" and not allow_xmm128:
            errs.append(f"{where}: type 'xmm128' is valid for XMM tap bindings only")
            return False
        return True
    if reflected is not None:
        for s in _gf_sides_list(side):
            if payload not in reflected.get(s, {}):
                errs.append(f"{where}: reflected type {payload!r} not found in sigdb/types/{s}/")
                return False
    return True


def check_function(reg, root):
    """Validate a 'kind': 'function' registry against schema rules, sigdb/symbols/, sigdb/types/, and Win64 ABI."""
    d, name = reg.doc, reg.name
    errs = []
    need = ["registrySchema", "registry", "version", "stability", "doc", "kind", "entries"]
    for k in need:
        if k not in d:
            errs.append(f"{name}: \"{k}\" is missing")
    allowed = set(need) | {"$schema", "experimentalId", "typeName"}
    for k in d:
        if k not in allowed:
            errs.append(f"{name}: unknown key \"{k}\"")
    if d.get("registrySchema") != 1:
        errs.append(f"{name}: registrySchema must be 1")
    if not NAME.match(name or ""):
        errs.append(f"{name}: a registry name is lower camel case")
    if not re.match(r"^[0-9]+\.[0-9]+\.[0-9]+$", str(d.get("version", ""))):
        errs.append(f"{name}: version must be <major>.<minor>.<patch>")
    if d.get("stability") not in ("experimental", "stable"):
        errs.append(f"{name}: stability is experimental or stable")
    if d.get("stability") == "experimental" and not re.match(r"^KILNX[0-9]{3}$", str(d.get("experimentalId", ""))):
        errs.append(f"{name}: an experimental registry needs its experimentalId (KILNX0nn)")
    if "typeName" in d and not TYPE_NAME.match(str(d["typeName"])):
        errs.append(f"{name}: typeName must be a PascalCase type name")
    if not isinstance(d.get("doc"), str) or not d["doc"].strip():
        errs.append(f"{name}: doc must be a non-empty string")

    entries = d.get("entries")
    if not isinstance(entries, list) or not entries:
        if "entries" in d:
            errs.append(f"{name}: entries must be a non-empty list")
        return errs

    sigdb_syms = _compose_sigdb_symbols(root) if root is not None else None
    reflected = _load_reflected_types(root) if root is not None else None

    entry_allowed = {
        "id", "stableId", "displayName", "side", "thread", "symbol", "callingConvention", "stability",
        "modes", "capability", "doc", "stackArgs", "params", "returns", "sret", "returnSize", "taps", "calls", "notes",
        "order",
    }
    entry_req = ("id", "side", "thread", "symbol", "callingConvention", "stability", "modes", "params", "returns")
    param_allowed = {"name", "type", "reg", "size", "mutable"}
    tap_allowed = {"name", "symbol", "mode", "checked", "mutatesMemory", "capability", "reads", "writes", "notes", "order"}
    call_allowed = {"name", "displayName", "callee", "symbol", "side", "notes"}
    binding_allowed = {"name", "reg", "type"}

    seen_ids = set()
    # (side_one, symbol) -> entry_id for top-level functions
    func_sym_owners = {}
    # (side_one, symbol) -> (entry_id, tap_name) for taps
    tap_sym_owners = {}
    # (side_one, symbol) -> "<entry_id>#<call>" for named calls
    call_sym_owners = {}
    # (where, sides, callee) of every named call, checked once all the functions are known
    call_callees = []
    # Track entries with their modes so we can cross-check taps vs functions
    entry_meta = []

    for idx, entry in enumerate(entries):
        if not isinstance(entry, dict):
            errs.append(f"{name}.entries[{idx}]: entry must be an object")
            continue
        eid = entry.get("id")
        where = f"{name}.{eid}" if isinstance(eid, str) and eid else f"{name}.entries[{idx}]"
        for k in entry_req:
            if k not in entry:
                errs.append(f"{where}: \"{k}\" is missing")
        for k in entry:
            if k not in entry_allowed:
                errs.append(f"{where}: unknown key \"{k}\"")
        if not isinstance(eid, str) or not GF_ENTRY_ID.match(eid):
            errs.append(f"{where}: id must match <area>.<name> (lower camel case)")
        else:
            area, fn_name = eid.split(".", 1)
            if area in CPP_KEYWORDS or fn_name in CPP_KEYWORDS:
                errs.append(f"{where}: id parts must not be C++ keywords")
            if eid in seen_ids:
                errs.append(f"{where}: duplicate function id {eid!r}")
            else:
                seen_ids.add(eid)
                reg.rows.append(Row(reg.name, eid, "function", "now", "none", False, entry))
        if "stableId" in entry:
            sid = entry["stableId"]
            if type(sid) is not int or not 1 <= sid <= 0xFFFFFFFF:
                errs.append(f"{where}: stableId must be an integer in 1..0xffffffff")
        side = entry.get("side")
        if side not in GF_SIDES:
            errs.append(f"{where}: side must be one of {', '.join(GF_SIDES)}")
            side = "both"
        thread = entry.get("thread")
        if thread not in GF_THREADS:
            errs.append(f"{where}: thread must be one of {', '.join(GF_THREADS)}")
        elif side == "client" and thread == "serverTick":
            errs.append(f"{where}: side 'client' cannot use thread 'serverTick'")
        elif side == "server" and thread == "clientMain":
            errs.append(f"{where}: side 'server' cannot use thread 'clientMain'")
        if entry.get("callingConvention") != "win64":
            errs.append(f"{where}: callingConvention must be 'win64'")
        if entry.get("stability") not in GF_STABILITIES:
            errs.append(f"{where}: stability must be one of {', '.join(GF_STABILITIES)}")
        modes = entry.get("modes")
        if not isinstance(modes, list) or any(not isinstance(m, str) or m not in GF_MODES for m in modes) \
                or len(set(modes)) != len(modes):
            errs.append(f"{where}: modes must be a list of unique values from {', '.join(GF_MODES)}")
            modes = []
        if "cancel" in modes and "before" not in modes:
            errs.append(f"{where}: mode 'cancel' requires 'before' in modes")
        if "stackArgs" in entry and (type(entry["stackArgs"]) is not int or not 0 <= entry["stackArgs"] <= 16):
            errs.append(f"{where}: stackArgs must be an integer in 0..16")
        if "sret" in entry and not isinstance(entry["sret"], bool):
            errs.append(f"{where}: sret must be true or false")
        if "returnSize" in entry and (type(entry["returnSize"]) is not int or entry["returnSize"] < 0):
            errs.append(f"{where}: returnSize must be a non-negative integer")
        for opt_str in ("capability", "displayName", "doc", "notes"):
            if opt_str in entry and not isinstance(entry[opt_str], str):
                errs.append(f"{where}: {opt_str} must be a string")
        for non_empty in ("capability", "displayName"):
            if non_empty in entry and isinstance(entry[non_empty], str) and not entry[non_empty].strip():
                errs.append(f"{where}: {non_empty} must not be empty")
        if "order" in entry:
            _gf_check_order(where, entry["order"], errs)

        sym = entry.get("symbol")
        if not isinstance(sym, str) or not sym.strip():
            errs.append(f"{where}: symbol must be a non-empty string")
        else:
            for s in _gf_sides_list(side):
                if (s, sym) in func_sym_owners:
                    errs.append(f"{where}: duplicate (side={s}, symbol={sym!r}), already owned by {func_sym_owners[(s, sym)]}")
                else:
                    func_sym_owners[(s, sym)] = eid or where
                if sigdb_syms is not None and sym not in sigdb_syms.get(s, set()):
                    errs.append(f"{where}: symbol {sym!r} not found in composed sigdb/symbols/ for side {s}")

        # Validate returns
        _gf_check_type(f"{where}.returns", entry.get("returns"), True, False, side, reflected, errs)

        # Validate params and Win64 register positions
        params = entry.get("params")
        sret = bool(entry.get("sret", False))
        if sret and entry.get("returns") == "void":
            errs.append(f"{where}: sret=true cannot be combined with returns='void'")
        if not isinstance(params, list):
            errs.append(f"{where}: params must be a list")
            params = []
        if len(params) + (1 if sret else 0) > 20:
            errs.append(f"{where}: at most 20 Win64 argument positions (including sret)")
        min_stack = max(0, len(params) + (1 if sret else 0) - 4)
        if "stackArgs" in entry and type(entry["stackArgs"]) is int and entry["stackArgs"] < min_stack:
            errs.append(f"{where}: stackArgs ({entry['stackArgs']}) cannot be less than declared stack parameters ({min_stack})")
        seen_pnames = set()
        for pi, p in enumerate(params):
            pw = f"{where}.params[{pi}]"
            if not isinstance(p, dict):
                errs.append(f"{pw}: param must be an object")
                continue
            for k in ("name", "type"):
                if k not in p:
                    errs.append(f"{pw}: \"{k}\" is missing")
            for k in p:
                if k not in param_allowed:
                    errs.append(f"{pw}: unknown key \"{k}\"")
            pn = p.get("name")
            if not isinstance(pn, str) or not GF_PARAM_NAME.match(pn):
                errs.append(f"{pw}: name {pn!r} is invalid")
            elif pn in CPP_KEYWORDS or pn in GF_RESERVED_PARAM_NAMES or GF_RESERVED_SNAPSHOT.match(pn):
                errs.append(f"{pw}: param name {pn!r} is reserved in C++ event bindings")
            elif pn in seen_pnames:
                errs.append(f"{pw}: duplicate param name {pn!r}")
            else:
                seen_pnames.add(pn)
            if "size" in p and (type(p["size"]) is not int or p["size"] < 1):
                errs.append(f"{pw}: size must be a positive integer")
            if "mutable" in p and not isinstance(p["mutable"], bool):
                errs.append(f"{pw}: mutable must be true or false")
            ptype = p.get("type")
            type_ok = _gf_check_type(pw, ptype, False, True, side, reflected, errs)
            if sret and pi == 0 and ptype == "sretPtr":
                errs.append(f"{pw}: sret=true already reserves rcx; do not also declare params[0] as sretPtr")
            preg = p.get("reg")
            if preg is not None:
                if not isinstance(preg, str) or (preg not in GF_REGS and not GF_STACK_REG.match(preg)):
                    errs.append(f"{pw}: unknown register {preg!r}")
                elif type_ok:
                    pos = pi + (1 if sret else 0)
                    _, _, _, is_flt = _gf_type_info(ptype, reflected, side, reg=preg, explicit_size=p.get("size"))
                    if pos < 4:
                        if is_flt:
                            expected = f"xmm{pos}"
                            if preg != expected:
                                errs.append(f"{pw}: Win64 float param at position {pos} expects register {expected!r}, got {preg!r}")
                        else:
                            expected_set = GF_WIN64_GPR_POS[pos]
                            if preg not in expected_set:
                                errs.append(f"{pw}: Win64 param at position {pos} expects one of {expected_set}, got {preg!r}")
                    else:
                        expected = f"stack{pos - 4}"
                        if preg != expected:
                            errs.append(f"{pw}: Win64 param at position {pos} expects {expected!r}, got {preg!r}")

        # Validate taps
        taps = entry.get("taps")
        if taps is not None and not isinstance(taps, list):
            errs.append(f"{where}: taps must be a list")
            taps = []
        seen_taps = set()
        for ti, tap in enumerate(taps or []):
            tw = f"{where}.taps[{ti}]"
            if not isinstance(tap, dict):
                errs.append(f"{tw}: tap must be an object")
                continue
            for k in ("name", "symbol", "mode", "reads"):
                if k not in tap:
                    errs.append(f"{tw}: \"{k}\" is missing")
            for k in tap:
                if k not in tap_allowed:
                    errs.append(f"{tw}: unknown key \"{k}\"")
            tn = tap.get("name")
            if not isinstance(tn, str) or not GF_TAP_NAME.match(tn):
                errs.append(f"{tw}: tap name {tn!r} must be lower camel case")
            elif tn in seen_taps:
                errs.append(f"{tw}: duplicate tap name {tn!r} in {where}")
            else:
                seen_taps.add(tn)
            if "checked" in tap and not isinstance(tap["checked"], bool):
                errs.append(f"{tw}: checked must be true or false")
            if "mutatesMemory" in tap and not isinstance(tap["mutatesMemory"], bool):
                errs.append(f"{tw}: mutatesMemory must be true or false")
            if "capability" in tap and (not isinstance(tap["capability"], str) or not tap["capability"].strip()):
                errs.append(f"{tw}: capability must be a non-empty string")
            if "notes" in tap and not isinstance(tap["notes"], str):
                errs.append(f"{tw}: notes must be a string")
            if "order" in tap:
                _gf_check_order(tw, tap["order"], errs)
            tmode = tap.get("mode")
            if tmode not in GF_TAP_MODES:
                errs.append(f"{tw}: mode must be 'observe' or 'modify'")
            tsym = tap.get("symbol")
            if not isinstance(tsym, str) or not tsym.strip():
                errs.append(f"{tw}: symbol must be a non-empty string")
            else:
                for s in _gf_sides_list(side):
                    if (s, tsym) in tap_sym_owners:
                        prev_e, prev_t = tap_sym_owners[(s, tsym)]
                        errs.append(f"{tw}: duplicate tap symbol {tsym!r} on side {s} (already used by {prev_e}.{prev_t})")
                    else:
                        tap_sym_owners[(s, tsym)] = (eid or where, tn or str(ti))
                    if sigdb_syms is not None and tsym not in sigdb_syms.get(s, set()):
                        errs.append(f"{tw}: tap symbol {tsym!r} not found in composed sigdb/symbols/ for side {s}")
            reads = tap.get("reads")
            writes = tap.get("writes")
            if not isinstance(reads, list):
                errs.append(f"{tw}: reads must be a list")
                reads = []
            if writes is not None and not isinstance(writes, list):
                errs.append(f"{tw}: writes must be a list")
                writes = []
            if tmode == "observe" and writes:
                errs.append(f"{tw}: observe tap must not declare writes")
            if tmode == "modify" and not writes:
                errs.append(f"{tw}: modify tap must declare non-empty writes")

            read_map = {}
            for ri, b in enumerate(reads):
                bw = f"{tw}.reads[{ri}]"
                if not isinstance(b, dict):
                    errs.append(f"{bw}: binding must be an object")
                    continue
                for k in ("name", "reg", "type"):
                    if k not in b:
                        errs.append(f"{bw}: \"{k}\" is missing")
                for k in b:
                    if k not in binding_allowed:
                        errs.append(f"{bw}: unknown key \"{k}\"")
                bn, breg, btype = b.get("name"), b.get("reg"), b.get("type")
                if not isinstance(bn, str) or not GF_PARAM_NAME.match(bn) or bn in CPP_KEYWORDS or bn in GF_RESERVED_TAP_NAMES or GF_RESERVED_SNAPSHOT.match(bn):
                    errs.append(f"{bw}: invalid binding name {bn!r}")
                elif bn in read_map:
                    errs.append(f"{bw}: duplicate read name {bn!r}")
                else:
                    read_map[bn] = (breg, btype)
                if not isinstance(breg, str) or breg not in GF_REGS:
                    errs.append(f"{bw}: invalid tap register {breg!r}")
                elif btype == "xmm128" and not GF_REGS[breg][4]:
                    errs.append(f"{bw}: type 'xmm128' requires an xmm0..xmm15 register, got {breg!r}")
                _gf_check_type(bw, btype, False, False, side, reflected, errs, allow_xmm128=True)

            write_seen = set()
            for wi, b in enumerate(writes or []):
                bw = f"{tw}.writes[{wi}]"
                if not isinstance(b, dict):
                    errs.append(f"{bw}: binding must be an object")
                    continue
                for k in ("name", "reg", "type"):
                    if k not in b:
                        errs.append(f"{bw}: \"{k}\" is missing")
                for k in b:
                    if k not in binding_allowed:
                        errs.append(f"{bw}: unknown key \"{k}\"")
                bn, breg, btype = b.get("name"), b.get("reg"), b.get("type")
                if not isinstance(bn, str) or not GF_PARAM_NAME.match(bn) or bn in CPP_KEYWORDS or bn in GF_RESERVED_TAP_NAMES or GF_RESERVED_SNAPSHOT.match(bn):
                    errs.append(f"{bw}: invalid binding name {bn!r}")
                elif bn in write_seen:
                    errs.append(f"{bw}: duplicate write name {bn!r}")
                else:
                    write_seen.add(bn)
                if not isinstance(breg, str) or breg not in GF_REGS:
                    errs.append(f"{bw}: invalid tap register {breg!r}")
                elif GF_REGS[breg][0] == "rsp":
                    errs.append(f"{bw}: register {breg!r} (rsp) is read-only and cannot appear in tap writes")
                elif btype == "xmm128" and not GF_REGS[breg][4]:
                    errs.append(f"{bw}: type 'xmm128' requires an xmm0..xmm15 register, got {breg!r}")
                _gf_check_type(bw, btype, False, False, side, reflected, errs, allow_xmm128=True)
                if bn in read_map and read_map[bn] != (breg, btype):
                    errs.append(f"{bw}: write {bn!r} disagrees with read {bn!r} ({read_map[bn]} vs {(breg, btype)})")

        # Validate named calls: one call instruction inside this function, wrapped by name (kiln.gate.functions wrap_call)
        calls = entry.get("calls")
        if calls is not None and not isinstance(calls, list):
            errs.append(f"{where}: calls must be a list")
            calls = []
        seen_calls = set()
        for ci, call in enumerate(calls or []):
            cw = f"{where}.calls[{ci}]"
            if not isinstance(call, dict):
                errs.append(f"{cw}: call must be an object")
                continue
            for k in ("name", "displayName", "callee", "symbol"):
                if k not in call:
                    errs.append(f"{cw}: \"{k}\" is missing")
            for k in call:
                if k not in call_allowed:
                    errs.append(f"{cw}: unknown key \"{k}\"")
            cn = call.get("name")
            if not isinstance(cn, str) or not GF_TAP_NAME.match(cn):
                errs.append(f"{cw}: call name {cn!r} must be lower camel case")
            elif cn in seen_calls:
                errs.append(f"{cw}: duplicate call name {cn!r} in {where}")
            else:
                seen_calls.add(cn)
            if not isinstance(call.get("displayName"), str) or not call["displayName"].strip():
                errs.append(f"{cw}: displayName must be a non-empty string")
            if "notes" in call and not isinstance(call["notes"], str):
                errs.append(f"{cw}: notes must be a string")
            csides = _gf_sides_list(side)
            if "side" in call:
                if call["side"] not in ("server", "client") or side != "both":
                    errs.append(f"{cw}: side is \"server\" or \"client\", and only for a function of side \"both\"")
                else:
                    csides = (call["side"],)
            callee = call.get("callee")
            if not isinstance(callee, str) or not GF_ENTRY_ID.match(callee):
                errs.append(f"{cw}: callee must be the id of a listed function")
            else:
                call_callees.append((cw, csides, callee))
            csym = call.get("symbol")
            if not isinstance(csym, str) or not csym.strip():
                errs.append(f"{cw}: symbol must be a non-empty string")
                continue
            for s in csides:
                if (s, csym) in call_sym_owners:
                    errs.append(f"{cw}: duplicate call symbol {csym!r} on side {s} (already used by {call_sym_owners[(s, csym)]})")
                else:
                    call_sym_owners[(s, csym)] = f"{eid}#{cn}"
                if sigdb_syms is not None and csym not in sigdb_syms.get(s, set()):
                    errs.append(f"{cw}: call symbol {csym!r} not found in composed sigdb/symbols/ for side {s}")

        entry_meta.append((eid or where, side, sym, modes, taps or [], _gf_priority(entry)))

    listed = {e.get("id"): e.get("side") for e in entries if isinstance(e, dict)}
    for cw, csides, callee in call_callees:
        if callee not in listed:
            errs.append(f"{cw}: callee {callee!r} is not a listed function")
            continue
        for s in csides:
            if listed[callee] != "both" and listed[callee] != s:
                errs.append(f"{cw}: callee {callee!r} is not listed for the {s}")
    for (s, csym), who in sorted(call_sym_owners.items()):
        if (s, csym) in func_sym_owners:
            errs.append(f"{name}.{who}: call symbol {csym!r} is the function symbol of {func_sym_owners[(s, csym)]}")

    # Cross-check tap symbols against top-level function symbols:
    # A tap may sit on its OWN parent function's symbol. Both are links of one chain there, so when the parent has entry
    # modes too their priorities must differ: which of the two runs first is said here, not left to who subscribed first.
    for eid, side, _sym, modes, taps, priority in entry_meta:
        for tap in taps:
            if not isinstance(tap, dict):
                continue
            tsym = tap.get("symbol")
            tn = tap.get("name", "?")
            if not isinstance(tsym, str):
                continue
            for s in _gf_sides_list(side):
                owner = func_sym_owners.get((s, tsym))
                if owner is None:
                    continue
                if owner != eid:
                    errs.append(f"{name}.{eid}.taps.{tn}: symbol {tsym!r} collides with function {owner} on side {s}")
                elif modes and _gf_priority(tap) == priority:
                    errs.append(f"{name}.{eid}.taps.{tn}: the tap sits on the function's own symbol {tsym!r}, and the function has "
                                f"entry modes {modes}: give one of them an \"order\" with another priority, so that it is said "
                                "which of the two runs first")

    return errs


def _gf_reg_mask_expr(bindings):
    """Build a C++ uint64_t bitmask expression of KILN_GF_REG_* constants for tap reads or writes."""
    macros = []
    seen = set()
    for b in bindings or []:
        r = b.get("reg")
        if r in GF_REGS:
            m = GF_REGS[r][1]
            if m not in seen:
                seen.add(m)
                macros.append(m)
    return " | ".join(macros) if macros else "0ull"


def _gf_entry_ident(entry_id):
    area, fn = entry_id.split(".", 1)
    return f"{pascal(area)}_{pascal(fn)}"


def _gf_stack_args(entry):
    total = len(entry.get("params") or []) + (1 if entry.get("sret") else 0)
    min_stack = max(0, total - 4)
    if "stackArgs" in entry:
        return max(int(entry["stackArgs"]), min_stack)
    return min_stack


def _gf_can_direct_win64(entry, reflected):
    """True when entry matches standard Win64 ABI and can use the direct prepare_call + leaf-SEH fast path."""
    if entry.get("callingConvention") != "win64":
        return False
    if bool(entry.get("sret", False)):
        return False
    side = entry.get("side", "both")
    params = entry.get("params") or []
    min_stack = max(0, len(params) - 4)
    if _gf_stack_args(entry) != min_stack:
        return False
    ret_tag, _ = _gf_parse_type(entry.get("returns"))
    if ret_tag is None:
        return False
    if ret_tag == "primitive" and entry.get("returns") == "xmm128":
        return False
    if ret_tag == "struct":
        _, _, ret_size, _ = _gf_type_info(
            entry["returns"], reflected, side, explicit_size=entry.get("returnSize"), is_return=True, sret=False
        )
        if ret_size not in (1, 2, 4, 8):
            return False
    for pi, p in enumerate(params):
        ptag, _ = _gf_parse_type(p.get("type"))
        if ptag is None:
            return False
        if ptag == "primitive" and p.get("type") == "xmm128":
            return False
        _, _, _, is_flt = _gf_type_info(p["type"], reflected, side, reg=p.get("reg"), explicit_size=p.get("size"))
        preg = p.get("reg")
        if preg is not None:
            if pi < 4:
                if is_flt:
                    if preg != f"xmm{pi}":
                        return False
                elif preg not in GF_WIN64_GPR_POS[pi]:
                    return False
            else:
                if preg != f"stack{pi - 4}":
                    return False
    return True


def _gf_order_fields(order):
    """The order_before, order_after, order_priority initializers of a FuncDesc/TapDesc row ("" without an order: the
    struct's defaults, so rows without one stay as they were)."""
    if not order:
        return ""
    def s(v):
        return cstr(v) if v else "nullptr"
    return f", {s(order.get('before'))}, {s(order.get('after'))}, {int(order.get('priority', 0))}"


def render_gate_functions_native(regs, lock, root):
    reflected = _load_reflected_types(root)
    out = [
        "// SPDX-License-Identifier: MIT",
        "// gate: binder raw (generated game-function catalog schema; symbol strings are catalog descriptors, no game access)",
        "// Generated by tools/registrygen/registrygen.py from schema/registry/gameFunctions.json and ids.lock.json. Do not edit.",
        "#pragma once",
        "#include <cstddef>",
        "#include <cstdint>",
        "",
        '#include "services/kiln_gate_functions.h"',
        '#include "services/kiln_hooks.h"',
        "",
        "namespace kiln::gate::functions_schema {",
        "",
        "struct TapDesc {",
        "    const char* name;",
        "    const char* symbol;",
        "    const char* capability;",
        "    uint32_t mode;",
        "    bool checked;",
        "    uint64_t read_mask;",
        "    uint64_t write_mask;",
        "    // the tap link's kiln.hooks order (catalog \"order\"); null / 0 when the catalog sets none",
        "    const char* order_before = nullptr;",
        "    const char* order_after = nullptr;",
        "    int32_t order_priority = 0;",
        "};",
        "",
        "// One named call of the game (catalog \"calls\"): the call instruction, and the listed function it calls.",
        "struct CallDesc {",
        "    const char* name;",
        "    const char* display_name;",
        "    const char* symbol;",
        "    const char* capability;",
        "    uint32_t callee_id;",
        "    uint32_t sides;",
        "};",
        "",
        "struct FuncDesc {",
        "    const char* id;",
        "    const char* display_name;",
        "    const char* symbol;",
        "    const char* capability;",
        "    uint32_t stable_id;",
        "    uint32_t side;",
        "    uint32_t thread;",
        "    uint32_t stability;",
        "    uint32_t modes;",
        "    uint32_t param_count;",
        "    uint32_t stack_args;",
        "    uint32_t ret_kind;",
        "    uint32_t ret_size;",
        "    bool sret;",
        "    const TapDesc* taps;",
        "    uint32_t tap_count;",
        "    // the entry link's kiln.hooks order (catalog \"order\"); null / 0 when the catalog sets none",
        "    const char* order_before = nullptr;",
        "    const char* order_after = nullptr;",
        "    int32_t order_priority = 0;",
        "    // the named calls inside it (catalog \"calls\"); null / 0 for a function without any",
        "    const CallDesc* calls = nullptr;",
        "    uint32_t call_count = 0;",
        "};",
        "",
    ]

    stable_ids = {r.spec["id"]: field_id(lock, r) for reg in regs for r in reg.rows}
    func_rows = []
    sig_rows = []
    for reg in regs:
        for r in reg.rows:
            entry = r.spec
            eid = entry["id"]
            ident_name = _gf_entry_ident(eid)
            sid = field_id(lock, r)
            side = entry["side"]
            sret = bool(entry.get("sret", False))
            params = entry.get("params") or []
            taps = entry.get("taps") or []
            parent_cap = entry.get("capability") or ""

            if taps:
                out.append(f"inline constexpr TapDesc kTaps_{ident_name}[] = {{")
                for tap in taps:
                    tcap = tap.get("capability") or parent_cap
                    tmode = GF_TAP_MODES[tap["mode"]]
                    tchk = "true" if tap.get("checked") else "false"
                    rmask = _gf_reg_mask_expr(tap.get("reads"))
                    wmask = _gf_reg_mask_expr(tap.get("writes"))
                    out.append(f"    {{{cstr(tap['name'])}, {cstr(tap['symbol'])}, {cstr(tcap)}, {tmode}, {tchk}, {rmask}, {wmask}"
                               f"{_gf_order_fields(tap.get('order'))}}},")
                out.append("};")
                out.append("")

            calls = entry.get("calls") or []
            if calls:
                out.append(f"inline constexpr CallDesc kCalls_{ident_name}[] = {{")
                for call in calls:
                    csides = GF_SIDES[call.get("side") or side]
                    out.append(f"    {{{cstr(call['name'])}, {cstr(call['displayName'])}, {cstr(call['symbol'])}, "
                               f"{cstr(parent_cap)}, 0x{stable_ids[call['callee']]:08x}u, {csides}}},")
                out.append("};")
                out.append("")

            if params:
                out.append(f"inline constexpr KilnSigArg kParams_{ident_name}[] = {{")
                for p in params:
                    _, sig_kind, bsize, _ = _gf_type_info(
                        p["type"], reflected, side, reg=p.get("reg"), explicit_size=p.get("size")
                    )
                    out.append(f"    {{{cks(p['name'])}, {sig_kind}, {bsize}u}},")
                out.append("};")
                out.append("")

            _, ret_kind, ret_size, _ = _gf_type_info(
                entry["returns"], reflected, side,
                explicit_size=entry.get("returnSize"), is_return=True, sret=sret
            )
            modes_expr = " | ".join(GF_MODES[m] for m in (entry.get("modes") or [])) or "0u"
            dname = entry.get("displayName") or eid
            nstack = _gf_stack_args(entry)
            taps_ptr = f"kTaps_{ident_name}" if taps else "nullptr"
            tail = _gf_order_fields(entry.get("order"))
            if calls:  # positional initializers: the order members come first
                tail = (tail or ", nullptr, nullptr, 0") + f", kCalls_{ident_name}, {len(calls)}u"
            func_rows.append(
                f"    {{{cstr(eid)}, {cstr(dname)}, {cstr(entry['symbol'])}, {cstr(parent_cap)}, "
                f"0x{sid:08x}u, {GF_SIDES[side]}, {GF_THREADS[entry['thread']]}, {GF_STABILITIES[entry['stability']]}, "
                f"{modes_expr}, {len(params)}u, {nstack}u, {ret_kind}, {ret_size}u, "
                f"{'true' if sret else 'false'}, {taps_ptr}, {len(taps)}u{tail}}},"
            )
            params_ptr = f"kParams_{ident_name}" if params else "nullptr"
            sig_rows.append(
                f"    {{sizeof(KilnSig), {len(params)}u, {params_ptr}, {ret_kind}, {ret_size}u, "
                f"{'1u' if sret else '0u'}, {{0, 0, 0, 0, 0, 0, 0}}}},"
            )

    out.append("inline constexpr FuncDesc kFunctions[] = {")
    out += func_rows
    out += [
        "};",
        "",
        "inline constexpr uint32_t kFunctionCount = static_cast<uint32_t>(sizeof(kFunctions) / sizeof(kFunctions[0]));",
        "",
        "inline constexpr KilnSig kSigs[] = {",
    ]
    out += sig_rows
    out += [
        "};",
        "",
        "static_assert(sizeof(kSigs) / sizeof(kSigs[0]) == kFunctionCount, \"kSigs matches kFunctions\");",
        "",
        "}  // namespace kiln::gate::functions_schema",
    ]
    return "\n".join(out) + "\n"


def _gf_read_tap_reg_expr(reg, cpp_type, regs_var="regs"):
    field, _, _, width, is_xmm = GF_REGS[reg]
    if is_xmm:
        if cpp_type == "KilnXmm":
            return f"kiln::gate::functions::detail::read_xmm128({regs_var}->{field})"
        return f"kiln::gate::functions::detail::read_xmm<{cpp_type}>({regs_var}->{field})"
    return f"kiln::gate::functions::detail::read_gpr<{cpp_type}, {width}>({regs_var}->{field})"


def _gf_write_tap_reg_stmt(reg, cpp_type, val_expr, regs_var="regs"):
    field, _, _, width, is_xmm = GF_REGS[reg]
    if is_xmm:
        if cpp_type == "KilnXmm":
            return f"kiln::gate::functions::detail::write_xmm128({regs_var}->{field}, {val_expr});"
        return f"kiln::gate::functions::detail::write_xmm({regs_var}->{field}, {val_expr});"
    return f"kiln::gate::functions::detail::write_gpr<{width}>({regs_var}->{field}, {val_expr});"


def render_gate_functions_abi_common():
    out = [
        "// SPDX-License-Identifier: MIT",
        "// gate: binder raw (generated C++20 runtime helpers for kiln.gate.functions; no game access)",
        "// Generated by tools/registrygen/registrygen.py from schema/registry/gameFunctions.json and ids.lock.json. Do not edit.",
        "// Shared C++20 runtime helpers for per-area headers in native/core/abi/game_functions/<area>.g.h.",
        "#ifndef KILN_GAME_FUNCTIONS_COMMON_G_H",
        "#define KILN_GAME_FUNCTIONS_COMMON_G_H",
        "",
        "#ifndef __cplusplus",
        '#error "game_functions/common.g.h requires C++20"',
        "#endif",
        "",
        "#include <atomic>",
        "#include <concepts>",
        "#include <cstddef>",
        "#include <cstdint>",
        "#include <cstring>",
        "#include <type_traits>",
        "#include <utility>",
        "#if defined(_WIN32) && defined(_MSC_VER) && (defined(_M_X64) || defined(__x86_64__))",
        "#include <excpt.h>",
        "#endif",
        "",
        '#include "kiln_api.h"',
        '#include "services/kiln_gate_functions.h"',
        "",
        "namespace kiln::gate::functions {",
        "",
        "template <typename Ret>",
        "struct CallResult {",
        "    KilnResult status = KILN_ERR_UNAVAILABLE;",
        "    Ret value{};",
        "    bool ok() const noexcept { return status == KILN_OK; }",
        "    explicit operator bool() const noexcept { return ok(); }",
        "};",
        "",
        "template <>",
        "struct CallResult<void> {",
        "    KilnResult status = KILN_ERR_UNAVAILABLE;",
        "    bool ok() const noexcept { return status == KILN_OK; }",
        "    explicit operator bool() const noexcept { return ok(); }",
        "};",
        "",
        "class Subscription {",
        "public:",
        "    Subscription() = default;",
        "    Subscription(const KilnGateFunctionsApi* api, KilnHandle handle, KilnResult status = KILN_OK) noexcept",
        "        : api_(api), handle_(handle), status_(status) {}",
        "    ~Subscription() { reset(); }",
        "    Subscription(const Subscription&) = delete;",
        "    Subscription& operator=(const Subscription&) = delete;",
        "    Subscription(Subscription&& other) noexcept",
        "        : api_(other.api_), handle_(other.handle_), status_(other.status_) {",
        "        other.api_ = nullptr;",
        "        other.handle_ = 0;",
        "        other.status_ = KILN_ERR_UNAVAILABLE;",
        "    }",
        "    Subscription& operator=(Subscription&& other) noexcept {",
        "        if (this != &other) {",
        "            reset();",
        "            api_ = other.api_;",
        "            handle_ = other.handle_;",
        "            status_ = other.status_;",
        "            other.api_ = nullptr;",
        "            other.handle_ = 0;",
        "            other.status_ = KILN_ERR_UNAVAILABLE;",
        "        }",
        "        return *this;",
        "    }",
        "    void reset() noexcept {",
        "        if (api_ && handle_ != 0 && api_->unsubscribe) api_->unsubscribe(handle_);",
        "        api_ = nullptr;",
        "        handle_ = 0;",
        "    }",
        "    KilnHandle release() noexcept {",
        "        KilnHandle h = handle_;",
        "        api_ = nullptr;",
        "        handle_ = 0;",
        "        return h;",
        "    }",
        "    KilnHandle detach() noexcept { return release(); }",
        "    KilnHandle handle() const noexcept { return handle_; }",
        "    KilnResult status() const noexcept { return status_; }",
        "    bool ok() const noexcept { return status_ == KILN_OK && handle_ != 0; }",
        "    explicit operator bool() const noexcept { return ok(); }",
        "",
        "private:",
        "    const KilnGateFunctionsApi* api_ = nullptr;",
        "    KilnHandle handle_ = 0;",
        "    KilnResult status_ = KILN_ERR_UNAVAILABLE;",
        "};",
        "",
        "class ScopedFake {",
        "public:",
        "    ScopedFake() = default;",
        "    ScopedFake(const KilnGateFunctionsApi* api, KilnHandle handle, void* user, void (*deleter)(void*),",
        "               KilnResult status = KILN_OK) noexcept",
        "        : api_(api), handle_(handle), user_(user), deleter_(deleter), status_(status) {}",
        "    ~ScopedFake() { reset(); }",
        "    ScopedFake(const ScopedFake&) = delete;",
        "    ScopedFake& operator=(const ScopedFake&) = delete;",
        "    ScopedFake(ScopedFake&& other) noexcept",
        "        : api_(other.api_), handle_(other.handle_), user_(other.user_), deleter_(other.deleter_), status_(other.status_) {",
        "        other.api_ = nullptr;",
        "        other.handle_ = 0;",
        "        other.user_ = nullptr;",
        "        other.deleter_ = nullptr;",
        "        other.status_ = KILN_ERR_UNAVAILABLE;",
        "    }",
        "    ScopedFake& operator=(ScopedFake&& other) noexcept {",
        "        if (this != &other) {",
        "            reset();",
        "            api_ = other.api_;",
        "            handle_ = other.handle_;",
        "            user_ = other.user_;",
        "            deleter_ = other.deleter_;",
        "            status_ = other.status_;",
        "            other.api_ = nullptr;",
        "            other.handle_ = 0;",
        "            other.user_ = nullptr;",
        "            other.deleter_ = nullptr;",
        "            other.status_ = KILN_ERR_UNAVAILABLE;",
        "        }",
        "        return *this;",
        "    }",
        "    void reset() noexcept {",
        "        if (api_ && handle_ != 0 && api_->clear_fake) api_->clear_fake(handle_);",
        "        if (user_ && deleter_) deleter_(user_);",
        "        api_ = nullptr;",
        "        handle_ = 0;",
        "        user_ = nullptr;",
        "        deleter_ = nullptr;",
        "    }",
        "    KilnHandle handle() const noexcept { return handle_; }",
        "    KilnResult status() const noexcept { return status_; }",
        "    bool ok() const noexcept { return status_ == KILN_OK && handle_ != 0; }",
        "    explicit operator bool() const noexcept { return ok(); }",
        "",
        "private:",
        "    const KilnGateFunctionsApi* api_ = nullptr;",
        "    KilnHandle handle_ = 0;",
        "    void* user_ = nullptr;",
        "    void (*deleter_)(void*) = nullptr;",
        "    KilnResult status_ = KILN_ERR_UNAVAILABLE;",
        "};",
        "",
        "namespace detail {",
        "",
        "inline constinit std::atomic<const KilnGateFunctionsApi*> g_api{nullptr};",
        "",
        "inline std::atomic<const KilnGateFunctionsApi*>& global_api() noexcept {",
        "    return g_api;",
        "}",
        "",
        "template <typename... Ts>",
        "struct TypeList {};",
        "",
        "template <typename T>",
        "inline uint64_t encode_u64(T v) noexcept {",
        "    if constexpr (std::is_pointer_v<T>) {",
        "        return static_cast<uint64_t>(reinterpret_cast<uintptr_t>(v));",
        "    } else if constexpr (std::is_same_v<T, bool>) {",
        "        return v ? 1ull : 0ull;",
        "    } else {",
        "        using U = std::make_unsigned_t<T>;",
        "        return static_cast<uint64_t>(static_cast<U>(v));",
        "    }",
        "}",
        "",
        "template <typename T>",
        "inline T decode_u64(uint64_t raw) noexcept {",
        "    if constexpr (std::is_pointer_v<T>) {",
        "        return reinterpret_cast<T>(static_cast<uintptr_t>(raw));",
        "    } else if constexpr (std::is_same_v<T, bool>) {",
        "        return (raw & 0xFFull) != 0;",
        "    } else {",
        "        return static_cast<T>(raw);",
        "    }",
        "}",
        "",
        "template <typename T, size_t Pos>",
        "inline T read_arg(const KilnCallFrame* f) noexcept {",
        "    if constexpr (std::is_floating_point_v<T>) {",
        "        T v{};",
        "        if constexpr (Pos < 4) {",
        "            std::memcpy(&v, f->xmm[Pos], sizeof(T));",
        "        } else if (f->stack) {",
        "            std::memcpy(&v, &f->stack[Pos - 4], sizeof(T));",
        "        }",
        "        return v;",
        "    } else {",
        "        uint64_t raw = 0;",
        "        if constexpr (Pos < 4) {",
        "            raw = f->gpr[Pos];",
        "        } else if (f->stack) {",
        "            raw = f->stack[Pos - 4];",
        "        }",
        "        return decode_u64<T>(raw);",
        "    }",
        "}",
        "",
        "template <size_t Pos, typename T>",
        "inline void write_arg(KilnCallFrame* f, T v) noexcept {",
        "    if constexpr (std::is_floating_point_v<T>) {",
        "        if constexpr (Pos < 4) {",
        "            std::memcpy(f->xmm[Pos], &v, sizeof(T));",
        "            if constexpr (sizeof(T) < 16) std::memset(f->xmm[Pos] + sizeof(T), 0, 16 - sizeof(T));",
        "        } else if (f->stack) {",
        "            if constexpr (sizeof(T) == sizeof(uint64_t)) {",
        "                std::memcpy(&f->stack[Pos - 4], &v, sizeof(uint64_t));",
        "            } else {",
        "                uint64_t raw = 0;",
        "                std::memcpy(&raw, &v, sizeof(T));",
        "                f->stack[Pos - 4] = raw;",
        "            }",
        "        }",
        "    } else {",
        "        const uint64_t raw = encode_u64(v);",
        "        if constexpr (Pos < 4) {",
        "            f->gpr[Pos] = raw;",
        "        } else if (f->stack) {",
        "            f->stack[Pos - 4] = raw;",
        "        }",
        "    }",
        "}",
        "",
        "template <typename T>",
        "inline T read_ret(const KilnCallFrame* f) noexcept {",
        "    if constexpr (std::is_floating_point_v<T>) {",
        "        T v{};",
        "        std::memcpy(&v, f->xmm0r, sizeof(T));",
        "        return v;",
        "    } else {",
        "        return decode_u64<T>(f->rax);",
        "    }",
        "}",
        "",
        "template <typename T>",
        "inline void write_ret(KilnCallFrame* f, T v) noexcept {",
        "    if constexpr (std::is_floating_point_v<T>) {",
        "        std::memcpy(f->xmm0r, &v, sizeof(T));",
        "        if constexpr (sizeof(T) < 16) std::memset(f->xmm0r + sizeof(T), 0, 16 - sizeof(T));",
        "    } else {",
        "        f->rax = encode_u64(v);",
        "    }",
        "}",
        "",
        "template <typename T>",
        "inline T read_xmm(const KilnXmm& x) noexcept {",
        '    static_assert(sizeof(T) <= sizeof(KilnXmm), "read_xmm type exceeds 16 bytes");',
        "    T v{};",
        "    std::memcpy(&v, x.bytes, sizeof(T));",
        "    return v;",
        "}",
        "",
        "template <typename T>",
        "inline void write_xmm(KilnXmm& x, T v) noexcept {",
        '    static_assert(sizeof(T) <= sizeof(KilnXmm), "write_xmm type exceeds 16 bytes");',
        "    std::memcpy(x.bytes, &v, sizeof(T));",
        "}",
        "",
        "inline KilnXmm read_xmm128(const KilnXmm& x) noexcept {",
        "    KilnXmm v{};",
        "    std::memcpy(v.bytes, x.bytes, sizeof(v.bytes));",
        "    return v;",
        "}",
        "",
        "inline void write_xmm128(KilnXmm& x, const KilnXmm& v) noexcept {",
        "    std::memcpy(x.bytes, v.bytes, sizeof(x.bytes));",
        "}",
        "",
        "template <typename T, size_t Width>",
        "inline T read_gpr(uintptr_t reg) noexcept {",
        "    uint64_t raw = static_cast<uint64_t>(reg);",
        "    if constexpr (Width == 1) raw &= 0xFFull;",
        "    else if constexpr (Width == 2) raw &= 0xFFFFull;",
        "    else if constexpr (Width == 4) raw &= 0xFFFFFFFFull;",
        "    return decode_u64<T>(raw);",
        "}",
        "",
        "template <size_t Width, typename T>",
        "inline void write_gpr(uintptr_t& reg, T v) noexcept {",
        "    const uint64_t bits = encode_u64(v);",
        "    if constexpr (Width == 8) {",
        "        reg = static_cast<uintptr_t>(bits);",
        "    } else if constexpr (Width == 4) {",
        "        reg = static_cast<uintptr_t>(bits & 0xFFFFFFFFull);",
        "    } else if constexpr (Width == 2) {",
        "        reg = (reg & ~uintptr_t{0xFFFFu}) | static_cast<uintptr_t>(bits & 0xFFFFull);",
        "    } else if constexpr (Width == 1) {",
        "        reg = (reg & ~uintptr_t{0xFFu}) | static_cast<uintptr_t>(bits & 0xFFull);",
        "    }",
        "}",
        "",
        "template <typename T>",
        "inline bool value_changed(const T& a, const T& b) noexcept {",
        "    if constexpr (std::is_floating_point_v<T> || std::is_same_v<T, KilnXmm>) {",
        "        return std::memcmp(&a, &b, sizeof(T)) != 0;",
        "    } else {",
        "        return a != b;",
        "    }",
        "}",
        "",
        "// The optional on_disabled argument of the generated subscription functions: nullptr (none), or a callable taking",
        "// the subscription's KilnHandle. Kiln calls it once when it switches the subscription off after a fault (its own",
        "// or another subscription of the same owner on the same function; kiln_gate_functions.h, \"Faults\"), on the",
        "// faulting thread, outside Kiln's locks. A core whose table predates state() never calls it.",
        "template <typename D>",
        "concept disabled_callback = std::is_null_pointer_v<std::remove_cvref_t<D>> ||",
        "                            std::invocable<std::remove_cvref_t<D>&, KilnHandle>;",
        "",
        "template <typename P>",
        "concept api_ptr = std::is_null_pointer_v<std::remove_cvref_t<P>> ||",
        "                  (std::is_pointer_v<std::remove_cvref_t<P>> &&",
        "                   std::is_same_v<std::remove_cv_t<std::remove_pointer_t<std::remove_cvref_t<P>>>,",
        "                                  KilnGateFunctionsApi>);",
        "",
        "template <typename Fn, typename OnDisabled = std::nullptr_t>",
        "struct CallbackBox {",
        "    const KilnGateFunctionsApi* api;",
        "    Fn fn;",
        "    OnDisabled on_disabled{};",
        "};",
        "",
        "template <typename OnDisabled>",
        "struct DisabledBox {",
        "    const KilnGateFunctionsApi* api;",
        "    OnDisabled on_disabled{};",
        "};",
        "",
        "template <typename Box>",
        "inline void KILN_CALL destroy_box(void* p) {",
        "    delete static_cast<Box*>(p);",
        "}",
        "",
        "template <typename Box>",
        "inline void KILN_CALL disabled_box(KilnHandle h, void* p) {",
        "    static_cast<Box*>(p)->on_disabled(h);",
        "}",
        "",
        "template <typename Fn>",
        "inline void destroy_fake_box(void* p) {",
        "    delete static_cast<Fn*>(p);",
        "}",
        "",
        "inline KilnStr resolve_label(const char* custom, const char* fallback, size_t fallback_len) noexcept {",
        "    if (custom && custom[0] != '\\0') return KilnStr{custom, std::strlen(custom)};",
        "    return KilnStr{fallback, fallback_len};",
        "}",
        "",
        "template <typename EventT, bool PassApi, bool FlushAfter, typename Fn, typename OnDisabled = std::nullptr_t>",
        "inline Subscription subscribe_impl(const KilnGateFunctionsApi* api, KilnOwner owner, uint32_t stable_id,",
        "                                   uint32_t phase, int32_t priority, uint32_t flags, KilnStr label, Fn&& cb,",
        "                                   OnDisabled&& on_disabled = nullptr) {",
        "    if (!api || !api->subscribe) return Subscription{nullptr, 0, KILN_ERR_UNAVAILABLE};",
        "    using DecayFn = std::decay_t<Fn>;",
        "    using DecayDis = std::decay_t<OnDisabled>;",
        "    KilnGameFuncSubDesc desc{};",
        "    desc.size = sizeof(desc);",
        "    desc.func_id = stable_id;",
        "    desc.phase = phase;",
        "    desc.priority = priority;",
        "    desc.flags = flags;",
        "    desc.label = label;",
        "    // Stateless fast path (no box, user == nullptr): the thunk makes a fresh DecayFn{} per call, which only matches",
        "    // the boxed path (one instance, destroyed on unsubscribe) when making and dropping one has no effect: trivial.",
        "    if constexpr (std::is_empty_v<DecayFn> && std::is_trivially_default_constructible_v<DecayFn> &&",
        "                  std::is_trivially_destructible_v<DecayFn> && !PassApi && std::is_null_pointer_v<DecayDis>) {",
        "        (void)cb;",
        "        (void)on_disabled;",
        "        auto thunk = [](KilnGameFuncCall* c, void*) {",
        "            EventT ev(c);",
        "            DecayFn fn{};",
        "            fn(ev);",
        "            if constexpr (FlushAfter) ev.flush_();",
        "        };",
        "        KilnHandle h = 0;",
        "        const KilnResult rc = api->subscribe(owner, &desc, +thunk, nullptr, &h);",
        "        if (rc != KILN_OK) return Subscription{nullptr, 0, rc};",
        "        return Subscription{api, h, KILN_OK};",
        "    } else {",
        "        using Box = CallbackBox<DecayFn, DecayDis>;",
        "        auto* box = new Box{api, std::forward<Fn>(cb), std::forward<OnDisabled>(on_disabled)};",
        "        auto thunk = [](KilnGameFuncCall* c, void* u) {",
        "            auto* b = static_cast<Box*>(u);",
        "            if constexpr (PassApi) {",
        "                EventT ev(b->api, c);",
        "                b->fn(ev);",
        "                if constexpr (FlushAfter) ev.flush_();",
        "            } else {",
        "                EventT ev(c);",
        "                b->fn(ev);",
        "                if constexpr (FlushAfter) ev.flush_();",
        "            }",
        "        };",
        "        desc.destroy_user = &destroy_box<Box>;",
        "        if constexpr (!std::is_null_pointer_v<DecayDis>) desc.on_disabled = &disabled_box<Box>;",
        "        KilnHandle h = 0;",
        "        const KilnResult rc = api->subscribe(owner, &desc, +thunk, box, &h);",
        "        if (rc != KILN_OK) {",
        "            delete box;",
        "            return Subscription{nullptr, 0, rc};",
        "        }",
        "        return Subscription{api, h, KILN_OK};",
        "    }",
        "}",
        "",
        "template <typename EventT, bool PassApi, bool FlushAfter, auto Fn, typename OnDisabled = std::nullptr_t>",
        "inline Subscription subscribe_nttp_impl(const KilnGateFunctionsApi* api, KilnOwner owner, uint32_t stable_id,",
        "                                        uint32_t phase, int32_t priority, uint32_t flags, KilnStr label,",
        "                                        OnDisabled&& on_disabled = nullptr) {",
        "    if constexpr (std::is_pointer_v<decltype(Fn)>) {",
        '        static_assert(Fn != nullptr, "callback function pointer must not be null");',
        "    }",
        "    if (!api || !api->subscribe) return Subscription{nullptr, 0, KILN_ERR_UNAVAILABLE};",
        "    using DecayDis = std::decay_t<OnDisabled>;",
        "    KilnGameFuncSubDesc desc{};",
        "    desc.size = sizeof(desc);",
        "    desc.func_id = stable_id;",
        "    desc.phase = phase;",
        "    desc.priority = priority;",
        "    desc.flags = flags;",
        "    desc.label = label;",
        "    if constexpr (std::is_null_pointer_v<DecayDis>) {",
        "        (void)on_disabled;",
        "        auto thunk = [](KilnGameFuncCall* c, void* u) {",
        "            if constexpr (PassApi) {",
        "                EventT ev(static_cast<const KilnGateFunctionsApi*>(u), c);",
        "                Fn(ev);",
        "                if constexpr (FlushAfter) ev.flush_();",
        "            } else {",
        "                (void)u;",
        "                EventT ev(c);",
        "                Fn(ev);",
        "                if constexpr (FlushAfter) ev.flush_();",
        "            }",
        "        };",
        "        void* const user = PassApi ? const_cast<KilnGateFunctionsApi*>(api) : nullptr;",
        "        KilnHandle h = 0;",
        "        const KilnResult rc = api->subscribe(owner, &desc, +thunk, user, &h);",
        "        if (rc != KILN_OK) return Subscription{nullptr, 0, rc};",
        "        return Subscription{api, h, KILN_OK};",
        "    } else {",
        "        using Box = DisabledBox<DecayDis>;",
        "        auto* box = new Box{api, std::forward<OnDisabled>(on_disabled)};",
        "        auto thunk = [](KilnGameFuncCall* c, void* u) {",
        "            if constexpr (PassApi) {",
        "                EventT ev(static_cast<Box*>(u)->api, c);",
        "                Fn(ev);",
        "                if constexpr (FlushAfter) ev.flush_();",
        "            } else {",
        "                (void)u;",
        "                EventT ev(c);",
        "                Fn(ev);",
        "                if constexpr (FlushAfter) ev.flush_();",
        "            }",
        "        };",
        "        desc.destroy_user = &destroy_box<Box>;",
        "        desc.on_disabled = &disabled_box<Box>;",
        "        KilnHandle h = 0;",
        "        const KilnResult rc = api->subscribe(owner, &desc, +thunk, box, &h);",
        "        if (rc != KILN_OK) {",
        "            delete box;",
        "            return Subscription{nullptr, 0, rc};",
        "        }",
        "        return Subscription{api, h, KILN_OK};",
        "    }",
        "}",
        "",
        "template <typename EventT, bool FlushAfter, typename Fn, typename OnDisabled = std::nullptr_t>",
        "inline Subscription subscribe_tap_impl(const KilnGateFunctionsApi* api, KilnOwner owner, uint32_t stable_id,",
        "                                       uint32_t tap_index, uint32_t mode, bool checked, int32_t priority,",
        "                                       uint32_t flags, KilnStr label, Fn&& cb, OnDisabled&& on_disabled = nullptr) {",
        "    if (!api || !api->subscribe_tap) return Subscription{nullptr, 0, KILN_ERR_UNAVAILABLE};",
        "    using DecayFn = std::decay_t<Fn>;",
        "    using DecayDis = std::decay_t<OnDisabled>;",
        "    KilnGameFuncTapDesc desc{};",
        "    desc.size = sizeof(desc);",
        "    desc.func_id = stable_id;",
        "    desc.tap_index = tap_index;",
        "    desc.mode = mode;",
        "    desc.priority = priority;",
        "    desc.flags = flags | (checked ? KILN_GF_SUB_CHECKED : 0u);",
        "    // TYPED_ISOLATED: flush_ writes only the tap's declared fields, so the core may hand this handler the live",
        "    // registers. It is a request: the core honours it only for Kiln's service and trusted-plugin owners; a mod's",
        "    // handler (an advanced mod, or an owner from the public owner_create) still gets the shadow copy, masked to the",
        "    // write_mask. Tables older than 208 bytes do not know the flag.",
        "    if (api->header.size >= offsetof(KilnGateFunctionsApi, note_call_fault) + sizeof(api->note_call_fault)) {",
        "        desc.flags |= KILN_GF_SUB_TYPED_ISOLATED;",
        "    }",
        "    desc.label = label;",
        "    // Stateless fast path, as subscribe_impl: only for a trivial empty callable (a fresh DecayFn{} per call).",
        "    if constexpr (std::is_empty_v<DecayFn> && std::is_trivially_default_constructible_v<DecayFn> &&",
        "                  std::is_trivially_destructible_v<DecayFn> && std::is_null_pointer_v<DecayDis>) {",
        "        (void)cb;",
        "        (void)on_disabled;",
        "        auto thunk = [](KilnRegisters* regs, uintptr_t caller, void*) {",
        "            using RawEv = std::remove_const_t<EventT>;",
        "            EventT ev = RawEv::from_regs_(regs, caller);",
        "            DecayFn fn{};",
        "            fn(ev);",
        "            if constexpr (FlushAfter) ev.flush_(regs);",
        "        };",
        "        KilnHandle h = 0;",
        "        const KilnResult rc = api->subscribe_tap(owner, &desc, +thunk, nullptr, &h);",
        "        if (rc != KILN_OK) return Subscription{nullptr, 0, rc};",
        "        return Subscription{api, h, KILN_OK};",
        "    } else {",
        "        using Box = CallbackBox<DecayFn, DecayDis>;",
        "        auto* box = new Box{api, std::forward<Fn>(cb), std::forward<OnDisabled>(on_disabled)};",
        "        auto thunk = [](KilnRegisters* regs, uintptr_t caller, void* u) {",
        "            auto* b = static_cast<Box*>(u);",
        "            using RawEv = std::remove_const_t<EventT>;",
        "            EventT ev = RawEv::from_regs_(regs, caller);",
        "            b->fn(ev);",
        "            if constexpr (FlushAfter) ev.flush_(regs);",
        "        };",
        "        desc.destroy_user = &destroy_box<Box>;",
        "        if constexpr (!std::is_null_pointer_v<DecayDis>) desc.on_disabled = &disabled_box<Box>;",
        "        KilnHandle h = 0;",
        "        const KilnResult rc = api->subscribe_tap(owner, &desc, +thunk, box, &h);",
        "        if (rc != KILN_OK) {",
        "            delete box;",
        "            return Subscription{nullptr, 0, rc};",
        "        }",
        "        return Subscription{api, h, KILN_OK};",
        "    }",
        "}",
        "",
        "template <typename EventT, bool FlushAfter, auto Fn, typename OnDisabled = std::nullptr_t>",
        "inline Subscription subscribe_tap_nttp_impl(const KilnGateFunctionsApi* api, KilnOwner owner, uint32_t stable_id,",
        "                                            uint32_t tap_index, uint32_t mode, bool checked, int32_t priority,",
        "                                            uint32_t flags, KilnStr label, OnDisabled&& on_disabled = nullptr) {",
        "    if constexpr (std::is_pointer_v<decltype(Fn)>) {",
        '        static_assert(Fn != nullptr, "callback function pointer must not be null");',
        "    }",
        "    if (!api || !api->subscribe_tap) return Subscription{nullptr, 0, KILN_ERR_UNAVAILABLE};",
        "    using DecayDis = std::decay_t<OnDisabled>;",
        "    KilnGameFuncTapDesc desc{};",
        "    desc.size = sizeof(desc);",
        "    desc.func_id = stable_id;",
        "    desc.tap_index = tap_index;",
        "    desc.mode = mode;",
        "    desc.priority = priority;",
        "    desc.flags = flags | (checked ? KILN_GF_SUB_CHECKED : 0u);",
        "    // TYPED_ISOLATED: flush_ writes only the tap's declared fields, so the core may hand this handler the live",
        "    // registers. It is a request: the core honours it only for Kiln's service and trusted-plugin owners; a mod's",
        "    // handler (an advanced mod, or an owner from the public owner_create) still gets the shadow copy, masked to the",
        "    // write_mask. Tables older than 208 bytes do not know the flag.",
        "    if (api->header.size >= offsetof(KilnGateFunctionsApi, note_call_fault) + sizeof(api->note_call_fault)) {",
        "        desc.flags |= KILN_GF_SUB_TYPED_ISOLATED;",
        "    }",
        "    desc.label = label;",
        "    auto thunk = [](KilnRegisters* regs, uintptr_t caller, void*) {",
        "        using RawEv = std::remove_const_t<EventT>;",
        "        EventT ev = RawEv::from_regs_(regs, caller);",
        "        Fn(ev);",
        "        if constexpr (FlushAfter) ev.flush_(regs);",
        "    };",
        "    if constexpr (std::is_null_pointer_v<DecayDis>) {",
        "        (void)on_disabled;",
        "        KilnHandle h = 0;",
        "        const KilnResult rc = api->subscribe_tap(owner, &desc, +thunk, nullptr, &h);",
        "        if (rc != KILN_OK) return Subscription{nullptr, 0, rc};",
        "        return Subscription{api, h, KILN_OK};",
        "    } else {",
        "        using Box = DisabledBox<DecayDis>;",
        "        auto* box = new Box{api, std::forward<OnDisabled>(on_disabled)};",
        "        desc.destroy_user = &destroy_box<Box>;",
        "        desc.on_disabled = &disabled_box<Box>;",
        "        KilnHandle h = 0;",
        "        const KilnResult rc = api->subscribe_tap(owner, &desc, +thunk, box, &h);",
        "        if (rc != KILN_OK) {",
        "            delete box;",
        "            return Subscription{nullptr, 0, rc};",
        "        }",
        "        return Subscription{api, h, KILN_OK};",
        "    }",
        "}",
        "",
        "#if defined(_WIN32) && defined(_MSC_VER) && (defined(_M_X64) || defined(__x86_64__))",
        "template <typename T>",
        "using Win64Arg = std::conditional_t<std::is_floating_point_v<T>, T, uint64_t>;",
        "",
        "template <typename Ret>",
        "using Win64Ret = std::conditional_t<std::is_void_v<Ret> || std::is_floating_point_v<Ret>, Ret, uint64_t>;",
        "",
        "template <typename T>",
        "inline Win64Arg<T> to_win64_arg(T v) noexcept {",
        "    if constexpr (std::is_floating_point_v<T>) return v;",
        "    else return encode_u64(v);",
        "}",
        "",
        "template <typename Ret>",
        "inline Ret from_win64_ret(Win64Ret<Ret> raw) noexcept {",
        "    if constexpr (std::is_floating_point_v<Ret>) return raw;",
        "    else return decode_u64<Ret>(raw);",
        "}",
        "",
        "// Leaf SEH helper (no C++ objects with destructors): mirrors hooks_seh.cpp call_gf_frame filter.",
        "template <typename WRet, typename... WArgs>",
        "inline bool direct_call_seh(uintptr_t target, unsigned long* out_code,",
        "                            std::conditional_t<std::is_void_v<WRet>, char, WRet>* out_ret,",
        "                            WArgs... args) noexcept {",
        "    using FnPtr = WRet(KILN_CALL*)(WArgs...);",
        "    const auto fn = reinterpret_cast<FnPtr>(target);",
        "    __try {",
        "        if constexpr (std::is_void_v<WRet>) {",
        "            (void)out_ret;",
        "            fn(args...);",
        "        } else {",
        "            *out_ret = fn(args...);",
        "        }",
        "        return true;",
        "    } __except (*out_code = _exception_code(), EXCEPTION_EXECUTE_HANDLER) {",
        "        return false;",
        "    }",
        "}",
        "#endif",
        "",
        "template <typename Ret, size_t NStack, size_t... Pos, typename... Args>",
        "#if defined(_WIN32) && defined(_MSC_VER) && (defined(_M_X64) || defined(__x86_64__))",
        "__declspec(noinline)",
        "#endif",
        "inline CallResult<Ret> call_slow_impl(const KilnGateFunctionsApi* api, KilnOwner owner, uint32_t stable_id,",
        "                                      std::index_sequence<Pos...>, Args... args) noexcept {",
        "    CallResult<Ret> res{};",
        "    if (!api || !api->call) {",
        "        res.status = KILN_ERR_UNAVAILABLE;",
        "        return res;",
        "    }",
        "    KilnCallFrame frame{};",
        "    [[maybe_unused]] uint64_t stack_buf[NStack > 0 ? NStack : 1]{};",
        "    if constexpr (NStack > 0) frame.stack = stack_buf;",
        "    (write_arg<Pos>(&frame, args), ...);",
        "    res.status = api->call(owner, stable_id, &frame);",
        "    if constexpr (!std::is_void_v<Ret>) {",
        "        if (res.status == KILN_OK) res.value = read_ret<Ret>(&frame);",
        "    }",
        "    return res;",
        "}",
        "",
        "template <typename Ret, size_t NStack, bool DirectWin64 = false, size_t... Pos, typename... Args>",
        "inline CallResult<Ret> call_impl(const KilnGateFunctionsApi* api, KilnOwner owner, uint32_t stable_id,",
        "                                 std::index_sequence<Pos...> seq, Args... args) noexcept {",
        "    if (!api) {",
        "        CallResult<Ret> res{};",
        "        res.status = KILN_ERR_UNAVAILABLE;",
        "        return res;",
        "    }",
        "#if defined(_WIN32) && defined(_MSC_VER) && (defined(_M_X64) || defined(__x86_64__))",
        "    if constexpr (DirectWin64) {",
        "        if (api->header.size >= offsetof(KilnGateFunctionsApi, note_call_fault) + sizeof(api->note_call_fault) &&",
        "            api->prepare_call && api->note_call_fault) {",
        "            uintptr_t target = 0;",
        "            const KilnResult pr = api->prepare_call(owner, stable_id, 0, 0, &target);",
        "            if (pr == KILN_OK) {",
        "                using WRet = Win64Ret<Ret>;",
        "                std::conditional_t<std::is_void_v<WRet>, char, WRet> raw_ret{};",
        "                unsigned long fault_code = 0;",
        "                if (!direct_call_seh<WRet>(target, &fault_code, &raw_ret, to_win64_arg(args)...)) [[unlikely]] {",
        "                    api->note_call_fault(stable_id, target, fault_code);",
        "                    CallResult<Ret> res{};",
        "                    res.status = KILN_GF_ERR_FAULTED;",
        "                    return res;",
        "                }",
        "                CallResult<Ret> res{};",
        "                res.status = KILN_OK;",
        "                if constexpr (!std::is_void_v<Ret>) res.value = from_win64_ret<Ret>(raw_ret);",
        "                return res;",
        "            }",
        "            if (pr != KILN_GF_ERR_USE_SLOW_CALL) {",
        "                CallResult<Ret> res{};",
        "                res.status = pr;",
        "                return res;",
        "            }",
        "        }",
        "    }",
        "#endif",
        "    return call_slow_impl<Ret, NStack>(api, owner, stable_id, seq, args...);",
        "}",
        "",
        "template <typename Ret, size_t NStack, size_t... Pos, typename... Args>",
        "#if defined(_WIN32) && defined(_MSC_VER) && (defined(_M_X64) || defined(__x86_64__))",
        "__declspec(noinline)",
        "#endif",
        "inline CallResult<Ret> call_ex_slow_impl(const KilnGateFunctionsApi* api, KilnOwner owner, uint32_t stable_id,",
        "                                         int32_t below_priority, uint32_t flags, std::index_sequence<Pos...>,",
        "                                         Args... args) noexcept {",
        "    CallResult<Ret> res{};",
        "    if (!api) {",
        "        res.status = KILN_ERR_UNAVAILABLE;",
        "        return res;",
        "    }",
        "    const bool has_call_ex =",
        "        api->header.size >= offsetof(KilnGateFunctionsApi, call_ex) + sizeof(api->call_ex) && api->call_ex != nullptr;",
        "    const bool has_call =",
        "        api->header.size >= offsetof(KilnGateFunctionsApi, call) + sizeof(api->call) && api->call != nullptr;",
        "    if (!has_call_ex && !has_call) {",
        "        res.status = KILN_ERR_UNAVAILABLE;",
        "        return res;",
        "    }",
        "    KilnCallFrame frame{};",
        "    [[maybe_unused]] uint64_t stack_buf[NStack > 0 ? NStack : 1]{};",
        "    if constexpr (NStack > 0) frame.stack = stack_buf;",
        "    (write_arg<Pos>(&frame, args), ...);",
        "    if (has_call_ex) {",
        "        res.status = api->call_ex(owner, stable_id, &frame, below_priority, flags);",
        "    } else {",
        "        res.status = api->call(owner, stable_id, &frame);",
        "    }",
        "    if constexpr (!std::is_void_v<Ret>) {",
        "        if (res.status == KILN_OK) res.value = read_ret<Ret>(&frame);",
        "    }",
        "    return res;",
        "}",
        "",
        "template <typename Ret, size_t NStack, bool DirectWin64 = false, size_t... Pos, typename... Args>",
        "inline CallResult<Ret> call_ex_impl(const KilnGateFunctionsApi* api, KilnOwner owner, uint32_t stable_id,",
        "                                    int32_t below_priority, uint32_t flags, std::index_sequence<Pos...> seq,",
        "                                    Args... args) noexcept {",
        "    if (!api) {",
        "        CallResult<Ret> res{};",
        "        res.status = KILN_ERR_UNAVAILABLE;",
        "        return res;",
        "    }",
        "#if defined(_WIN32) && defined(_MSC_VER) && (defined(_M_X64) || defined(__x86_64__))",
        "    if constexpr (DirectWin64) {",
        "        if (api->header.size >= offsetof(KilnGateFunctionsApi, note_call_fault) + sizeof(api->note_call_fault) &&",
        "            api->prepare_call && api->note_call_fault) {",
        "            uintptr_t target = 0;",
        "            const KilnResult pr = api->prepare_call(owner, stable_id, below_priority, flags, &target);",
        "            if (pr == KILN_OK) {",
        "                using WRet = Win64Ret<Ret>;",
        "                std::conditional_t<std::is_void_v<WRet>, char, WRet> raw_ret{};",
        "                unsigned long fault_code = 0;",
        "                if (!direct_call_seh<WRet>(target, &fault_code, &raw_ret, to_win64_arg(args)...)) [[unlikely]] {",
        "                    api->note_call_fault(stable_id, target, fault_code);",
        "                    CallResult<Ret> res{};",
        "                    res.status = KILN_GF_ERR_FAULTED;",
        "                    return res;",
        "                }",
        "                CallResult<Ret> res{};",
        "                res.status = KILN_OK;",
        "                if constexpr (!std::is_void_v<Ret>) res.value = from_win64_ret<Ret>(raw_ret);",
        "                return res;",
        "            }",
        "            if (pr != KILN_GF_ERR_USE_SLOW_CALL) {",
        "                CallResult<Ret> res{};",
        "                res.status = pr;",
        "                return res;",
        "            }",
        "        }",
        "    }",
        "#endif",
        "    return call_ex_slow_impl<Ret, NStack>(api, owner, stable_id, below_priority, flags, seq, args...);",
        "}",
        "",
        "template <typename Ret, size_t NStack, size_t... Pos, typename... Args>",
        "inline CallResult<Ret> invoke_test_impl(const KilnGateFunctionsApi* api, uint32_t stable_id,",
        "                                        uintptr_t caller, std::index_sequence<Pos...>, Args... args) noexcept {",
        "    CallResult<Ret> res{};",
        "    if (!api || !api->invoke_hook_for_test) {",
        "        res.status = KILN_ERR_UNAVAILABLE;",
        "        return res;",
        "    }",
        "    KilnCallFrame frame{};",
        "    [[maybe_unused]] uint64_t stack_buf[NStack > 0 ? NStack : 1]{};",
        "    if constexpr (NStack > 0) frame.stack = stack_buf;",
        "    (write_arg<Pos>(&frame, args), ...);",
        "    res.status = api->invoke_hook_for_test(stable_id, &frame, caller);",
        "    if constexpr (!std::is_void_v<Ret>) {",
        "        if (res.status == KILN_OK) res.value = read_ret<Ret>(&frame);",
        "    }",
        "    return res;",
        "}",
        "",
        "template <typename Ret, typename... Args, size_t... Pos, typename Fn>",
        "inline ScopedFake set_fake_impl(const KilnGateFunctionsApi* api, uint32_t stable_id,",
        "                                TypeList<Args...>, std::index_sequence<Pos...>, Fn&& fn) {",
        "    if (!api || !api->set_fake) return ScopedFake{nullptr, 0, nullptr, nullptr, KILN_ERR_UNAVAILABLE};",
        "    using DecayFn = std::decay_t<Fn>;",
        "    auto* box = new DecayFn(std::forward<Fn>(fn));",
        "    auto thunk = [](KilnCallFrame* f, void* u) -> KilnResult {",
        "        (void)f;",
        "        auto& cb = *static_cast<DecayFn*>(u);",
        "        using R = std::invoke_result_t<DecayFn&, Args...>;",
        "        if constexpr (std::is_void_v<Ret>) {",
        "            if constexpr (std::is_same_v<R, KilnResult>) {",
        "                return cb(read_arg<Args, Pos>(f)...);",
        "            } else {",
        "                cb(read_arg<Args, Pos>(f)...);",
        "                return KILN_OK;",
        "            }",
        "        } else {",
        "            if constexpr (std::is_same_v<R, CallResult<Ret>>) {",
        "                auto r = cb(read_arg<Args, Pos>(f)...);",
        "                if (r.status == KILN_OK) write_ret(f, r.value);",
        "                return r.status;",
        "            } else {",
        "                write_ret(f, static_cast<Ret>(cb(read_arg<Args, Pos>(f)...)));",
        "                return KILN_OK;",
        "            }",
        "        }",
        "    };",
        "    KilnHandle h = 0;",
        "    const KilnResult rc = api->set_fake(stable_id, +thunk, box, &h);",
        "    if (rc != KILN_OK) {",
        "        delete box;",
        "        return ScopedFake{nullptr, 0, nullptr, nullptr, rc};",
        "    }",
        "    return ScopedFake{api, h, box, &destroy_fake_box<DecayFn>, KILN_OK};",
        "}",
        "",
        "inline KilnResult trigger_tap_test_impl(const KilnGateFunctionsApi* api, uint32_t stable_id,",
        "                                        uint32_t tap_index, KilnRegisters& regs, uintptr_t caller) noexcept {",
        "    if (!api || !api->trigger_tap_for_test) return KILN_ERR_UNAVAILABLE;",
        "    return api->trigger_tap_for_test(stable_id, tap_index, &regs, caller);",
        "}",
        "",
        "}  // namespace detail",
        "",
        "inline void bind(const KilnGateFunctionsApi* table) noexcept {",
        "    detail::g_api.store(table, std::memory_order_release);",
        "}",
        "",
        "inline const KilnGateFunctionsApi* bound() noexcept {",
        "    return detail::g_api.load(std::memory_order_acquire);",
        "}",
        "",
        "inline const KilnGateFunctionsApi* bind_from(const KilnApi* api) noexcept {",
        "    if (!api || api->size < offsetof(KilnApi, service) + sizeof(api->service) || !api->service) {",
        "        bind(nullptr);",
        "        return nullptr;",
        "    }",
        "    const auto* t = static_cast<const KilnGateFunctionsApi*>(",
        "        api->service(KilnStr{KILN_GATE_FUNCTIONS_SERVICE, sizeof(KILN_GATE_FUNCTIONS_SERVICE) - 1},",
        "                     KILN_GATE_FUNCTIONS_VERSION));",
        "    if (!t || t->header.version < KILN_GATE_FUNCTIONS_VERSION ||",
        "        t->header.size < offsetof(KilnGateFunctionsApi, report_json) + sizeof(t->report_json)) {",
        "        bind(nullptr);",
        "        return nullptr;",
        "    }",
        "    bind(t);",
        "    return t;",
        "}",
        "",
        "// One lock-free read through state() / tap_state() when the core has them, else a copy of the info record.",
        "inline bool is_resolved(uint32_t stable_id, const KilnGateFunctionsApi* api = bound()) noexcept {",
        "    if (!api) return false;",
        "    if (api->header.size >= offsetof(KilnGateFunctionsApi, state) + sizeof(api->state) && api->state) {",
        "        const uint32_t s = api->state(stable_id);",
        "        return s == KILN_GF_STATE_RESOLVED || s == KILN_GF_STATE_HOOKED;",
        "    }",
        "    if (!api->info) return false;",
        "    KilnGameFuncInfo info{};",
        "    info.size = sizeof(info);",
        "    if (api->info(stable_id, &info) != KILN_OK) return false;",
        "    return (info.state == KILN_GF_STATE_RESOLVED || info.state == KILN_GF_STATE_HOOKED) && info.address != 0;",
        "}",
        "",
        "inline bool is_tap_resolved(uint32_t stable_id, uint32_t tap_index,",
        "                            const KilnGateFunctionsApi* api = bound()) noexcept {",
        "    if (!api) return false;",
        "    if (api->header.size >= offsetof(KilnGateFunctionsApi, tap_state) + sizeof(api->tap_state) && api->tap_state) {",
        "        const uint32_t s = api->tap_state(stable_id, tap_index);",
        "        return s == KILN_GF_STATE_RESOLVED || s == KILN_GF_STATE_HOOKED;",
        "    }",
        "    if (!api->tap_info) return false;",
        "    KilnGameFuncTapInfo info{};",
        "    info.size = sizeof(info);",
        "    if (api->tap_info(stable_id, tap_index, &info) != KILN_OK) return false;",
        "    return (info.state == KILN_GF_STATE_RESOLVED || info.state == KILN_GF_STATE_HOOKED) && info.address != 0;",
        "}",
        "",
        "inline uintptr_t address_of(uint32_t stable_id, const KilnGateFunctionsApi* api = bound()) noexcept {",
        "    if (!api) return 0;",
        "    if (api->header.size >= offsetof(KilnGateFunctionsApi, address) + sizeof(api->address) && api->address) {",
        "        return api->address(stable_id);",
        "    }",
        "    if (!api->info) return 0;",
        "    KilnGameFuncInfo info{};",
        "    info.size = sizeof(info);",
        "    if (api->info(stable_id, &info) != KILN_OK) return 0;",
        "    if (info.state != KILN_GF_STATE_RESOLVED && info.state != KILN_GF_STATE_HOOKED) return 0;",
        "    return info.address;",
        "}",
        "",
        "inline uintptr_t tap_address_of(uint32_t stable_id, uint32_t tap_index,",
        "                                const KilnGateFunctionsApi* api = bound()) noexcept {",
        "    if (!api) return 0;",
        "    if (api->header.size >= offsetof(KilnGateFunctionsApi, tap_address) + sizeof(api->tap_address) &&",
        "        api->tap_address) {",
        "        return api->tap_address(stable_id, tap_index);",
        "    }",
        "    if (!api->tap_info) return 0;",
        "    KilnGameFuncTapInfo info{};",
        "    info.size = sizeof(info);",
        "    if (api->tap_info(stable_id, tap_index, &info) != KILN_OK) return 0;",
        "    if (info.state != KILN_GF_STATE_RESOLVED && info.state != KILN_GF_STATE_HOOKED) return 0;",
        "    return info.address;",
        "}",
        "",
        "}  // namespace kiln::gate::functions",
        "",
        "#endif /* KILN_GAME_FUNCTIONS_COMMON_G_H */",
    ]
    return "\n".join(out) + "\n"


def _render_gate_functions_area_abi(area, items, reflected):
    guard = f"KILN_GAME_FUNCTIONS_AREA_{re.sub(r'[^A-Za-z0-9]', '_', area).upper()}_G_H"
    out = [
        "// SPDX-License-Identifier: MIT",
        "// gate: binder raw (generated C++20 typed bindings for kiln.gate.functions; symbol literals are catalog metadata, no game access)",
        "// Generated by tools/registrygen/registrygen.py from schema/registry/gameFunctions.json and ids.lock.json. Do not edit.",
        f"#ifndef {guard}",
        f"#define {guard}",
        "",
        '#include "common.g.h"',
        "",
        "namespace kiln::gate::functions {",
        "",
    ]

    for entry, sid in items:
        eid = entry["id"]
        _, fn_name = eid.split(".", 1)
        side = entry["side"]
        modes = set(entry.get("modes") or [])
        sret = bool(entry.get("sret", False))
        params = entry.get("params") or []
        taps = entry.get("taps") or []
        nstack = _gf_stack_args(entry)
        ret_cpp, _, _, _ = _gf_type_info(
            entry["returns"], reflected, side,
            explicit_size=entry.get("returnSize"), is_return=True, sret=sret
        )
        ret_void = (ret_cpp == "void")
        modes_expr = " | ".join(GF_MODES[m] for m in (entry.get("modes") or [])) or "0u"
        eid_len = len(eid.encode("utf-8"))

        # Event param descriptors: (name, cpp_type, pos, is_mutable)
        pinfo = []
        for pi, p in enumerate(params):
            pcpp, _, _, _ = _gf_type_info(p["type"], reflected, side, reg=p.get("reg"), explicit_size=p.get("size"))
            pos = pi + (1 if sret else 0)
            pinfo.append((p["name"], pcpp, pos, p.get("mutable", True)))

        # Call/fake argument list includes hidden sret buffer at Pos=0 when sret=true.
        call_pinfo = list(pinfo)
        if sret:
            sret_param = "sretOut" if all(n != "sretOut" for n, _, _, _ in pinfo) else "sretOut_"
            call_pinfo.insert(0, (sret_param, "void*", 0, False))

        call_sig = ", ".join(f"{t} {n}" for n, t, _, _ in call_pinfo)
        call_names = ", ".join(n for n, _, _, _ in call_pinfo)
        call_types = ", ".join(t for _, t, _, _ in call_pinfo)
        call_pos_seq = ", ".join(str(pos) for _, _, pos, _ in call_pinfo)

        out += [
            f"namespace {area}::{fn_name} {{",
            "",
            f"inline constexpr const char* kId = {cstr(eid)};",
            f"inline constexpr uint32_t kStableId = 0x{sid:08x}u;",
            f"inline constexpr const char* kSymbol = {cstr(entry['symbol'])};",
            f"inline constexpr uint32_t kSide = {GF_SIDES[side]};",
            f"inline constexpr uint32_t kThread = {GF_THREADS[entry['thread']]};",
            f"inline constexpr uint32_t kModes = {modes_expr};",
            f"inline constexpr uint32_t kStability = {GF_STABILITIES[entry['stability']]};",
            "",
            "inline bool is_resolved(const KilnGateFunctionsApi* api = bound()) noexcept {",
            "    return kiln::gate::functions::is_resolved(kStableId, api);",
            "}",
            "inline uintptr_t address(const KilnGateFunctionsApi* api = bound()) noexcept {",
            "    return kiln::gate::functions::address_of(kStableId, api);",
            "}",
            "",
        ]

        # Read-only Event struct
        out.append("struct Event {")
        for n, t, _, _ in pinfo:
            out.append(f"    {t} const {n};")
        out += [
            "    uintptr_t caller() const noexcept { return caller_; }",
            "    bool cancelled() const noexcept { return (flags_ & KILN_GF_CALL_CANCELLED) != 0; }",
        ]
        if sret:
            out.append("    void* sret_out() const noexcept { return sret_out_; }")
        if not ret_void:
            out.append(f"    {ret_cpp} result() const noexcept {{ return result_; }}")
        init_items = [f"{n}(detail::read_arg<{t}, {pos}>(kiln_call_->frame))" for n, t, pos, _ in pinfo]
        init_items += ["caller_(kiln_call_->caller)", "flags_(kiln_call_->flags)"]
        if sret:
            init_items.append("sret_out_(detail::read_arg<void*, 0>(kiln_call_->frame))")
        if not ret_void:
            init_items.append(f"result_(detail::read_ret<{ret_cpp}>(kiln_call_->frame))")
        out += [
            "    explicit Event(const KilnGameFuncCall* kiln_call_) noexcept",
            f"        : {', '.join(init_items)} {{}}",
            "",
            "private:",
            "    uintptr_t caller_;",
            "    uint32_t flags_;",
        ]
        if sret:
            out.append("    void* sret_out_;")
        if not ret_void:
            out.append(f"    {ret_cpp} result_;")
        out += ["};", ""]

        # BeforeEvent struct
        if "before" in modes:
            out.append("struct BeforeEvent {")
            for n, t, _, mut in pinfo:
                qual = "" if mut else " const"
                out.append(f"    {t}{qual} {n};")
            out += [
                "    uintptr_t caller() const noexcept { return call_->caller; }",
                "    bool cancelled() const noexcept { return (call_->flags & KILN_GF_CALL_CANCELLED) != 0; }",
            ]
            if sret:
                out.append("    void* sret_out() const noexcept { return detail::read_arg<void*, 0>(call_->frame); }")
            if "cancel" in modes:
                out.append("    void cancel() noexcept { call_->flags |= KILN_GF_CALL_CANCELLED; }")
                if not ret_void:
                    out.append(f"    void set_result({ret_cpp} value) noexcept {{ detail::write_ret(call_->frame, value); }}")
                    out.append(f"    void cancel({ret_cpp} value) noexcept {{ set_result(value); cancel(); }}")
            # flush_ writes back only what the subscriber changed (as a tap's ModifyEvent): an untouched argument keeps
            # its slot as the game passed it (a narrow one's upper bits, a float's other xmm lanes). orig_<name>_ is the
            # entry snapshot; the generated thunk calls flush_ once, after the handler returns, so it never moves (only
            # OverrideEvent's flush_, which call_original runs before each call, updates its snapshot).
            binit = [f"{n}(detail::read_arg<{t}, {pos}>(kiln_call_->frame))" for n, t, pos, _ in pinfo] + ["call_(kiln_call_)"]
            binit += [f"orig_{n}_({n})" for n, _, _, mut in pinfo if mut]
            out += [
                "    explicit BeforeEvent(KilnGameFuncCall* kiln_call_) noexcept",
                f"        : {', '.join(binit)} {{}}",
                "    void flush_() const noexcept {",
            ]
            for n, _, pos, mut in pinfo:
                if mut:
                    out.append(f"        if (detail::value_changed({n}, orig_{n}_)) detail::write_arg<{pos}>(call_->frame, {n});")
            out += ["    }", "", "private:", "    KilnGameFuncCall* call_;"]
            out += [f"    {t} orig_{n}_;" for n, t, _, mut in pinfo if mut]
            out += ["};", ""]

        # AfterEvent struct
        if "after" in modes:
            out.append("struct AfterEvent {")
            for n, t, _, _ in pinfo:
                out.append(f"    {t} const {n};")
            out += [
                "    uintptr_t caller() const noexcept { return call_->caller; }",
                "    bool cancelled() const noexcept { return (call_->flags & KILN_GF_CALL_CANCELLED) != 0; }",
                "    // The call is unwinding (it threw or faulted): there is no result; only undo what a BEFORE set up.",
                "    bool unwinding() const noexcept { return (call_->flags & KILN_GF_CALL_UNWINDING) != 0; }",
            ]
            if sret:
                out.append("    void* sret_out() const noexcept { return detail::read_arg<void*, 0>(call_->frame); }")
            if not ret_void:
                out.append(f"    {ret_cpp} result() const noexcept {{ return detail::read_ret<{ret_cpp}>(call_->frame); }}")
                out.append(f"    void set_result({ret_cpp} value) noexcept {{ detail::write_ret(call_->frame, value); }}")
            ainit = [f"{n}(detail::read_arg<{t}, {pos}>(kiln_call_->frame))" for n, t, pos, _ in pinfo] + ["call_(kiln_call_)"]
            out += [
                "    explicit AfterEvent(KilnGameFuncCall* kiln_call_) noexcept",
                f"        : {', '.join(ainit)} {{}}",
                "",
                "private:",
                "    KilnGameFuncCall* call_;",
                "};",
                "",
            ]

        # OverrideEvent struct
        if "override" in modes:
            out.append("struct OverrideEvent {")
            for n, t, _, mut in pinfo:
                qual = "" if mut else " const"
                out.append(f"    {t}{qual} {n};")
            out += [
                "    uintptr_t caller() const noexcept { return call_->caller; }",
                "    bool original_called() const noexcept { return (call_->flags & KILN_GF_CALL_ORIG_CALLED) != 0; }",
                "    KilnResult call_original() noexcept {",
                "        flush_();",
                "        if (!api_ || !api_->call_original) return KILN_ERR_UNAVAILABLE;",
                "        return api_->call_original(call_);",
                "    }",
            ]
            if sret:
                out.append("    void* sret_out() const noexcept { return detail::read_arg<void*, 0>(call_->frame); }")
            if not ret_void:
                out.append(f"    {ret_cpp} result() const noexcept {{ return detail::read_ret<{ret_cpp}>(call_->frame); }}")
                out.append(f"    void set_result({ret_cpp} value) noexcept {{ detail::write_ret(call_->frame, value); }}")
            # orig_<name>_ is what the frame holds, so it follows each write: an OVERRIDE that changes an argument for
            # call_original and puts it back before returning restores the frame.
            oinit = [f"{n}(detail::read_arg<{t}, {pos}>(kiln_call_->frame))" for n, t, pos, _ in pinfo] + ["api_(kiln_api_)", "call_(kiln_call_)"]
            oinit += [f"orig_{n}_({n})" for n, _, _, mut in pinfo if mut]
            out += [
                "    OverrideEvent(const KilnGateFunctionsApi* kiln_api_, KilnGameFuncCall* kiln_call_) noexcept",
                f"        : {', '.join(oinit)} {{}}",
                "    void flush_() const noexcept {",
            ]
            for n, _, pos, mut in pinfo:
                if mut:
                    out.append(f"        if (detail::value_changed({n}, orig_{n}_)) {{ detail::write_arg<{pos}>(call_->frame, {n}); orig_{n}_ = {n}; }}")
            out += ["    }", "", "private:", "    const KilnGateFunctionsApi* api_;", "    KilnGameFuncCall* call_;"]
            out += [f"    mutable {t} orig_{n}_;" for n, t, _, mut in pinfo if mut]
            out += ["};", ""]

        # call(), call_unhooked(), and call_downstream() when "call" in modes
        if "call" in modes:
            direct_lit = "true" if _gf_can_direct_win64(entry, reflected) else "false"
            comma_sig = f", {call_sig}" if call_sig else ""
            comma_args = f", {call_names}" if call_names else ""
            out += [
                f"inline CallResult<{ret_cpp}> call(const KilnGateFunctionsApi* kiln_api_, KilnOwner kiln_owner_{comma_sig}) noexcept {{",
                f"    return detail::call_impl<{ret_cpp}, {nstack}, {direct_lit}>(kiln_api_, kiln_owner_, kStableId, std::index_sequence<{call_pos_seq}>{{}}{comma_args});",
                "}",
                f"inline CallResult<{ret_cpp}> call(KilnOwner kiln_owner_{comma_sig}) noexcept {{",
                f"    return call(bound(), kiln_owner_{comma_args});",
                "}",
                f"inline CallResult<{ret_cpp}> call_unhooked(const KilnGateFunctionsApi* kiln_api_, KilnOwner kiln_owner_{comma_sig}) noexcept {{",
                f"    return detail::call_ex_impl<{ret_cpp}, {nstack}, {direct_lit}>(kiln_api_, kiln_owner_, kStableId, 0, KILN_GF_CALL_EX_BYPASS_ALL, std::index_sequence<{call_pos_seq}>{{}}{comma_args});",
                "}",
                f"inline CallResult<{ret_cpp}> call_unhooked(KilnOwner kiln_owner_{comma_sig}) noexcept {{",
                f"    return call_unhooked(bound(), kiln_owner_{comma_args});",
                "}",
                f"inline CallResult<{ret_cpp}> call_downstream(const KilnGateFunctionsApi* kiln_api_, KilnOwner kiln_owner_, int32_t kiln_below_priority_{comma_sig}) noexcept {{",
                f"    return detail::call_ex_impl<{ret_cpp}, {nstack}, {direct_lit}>(kiln_api_, kiln_owner_, kStableId, kiln_below_priority_, KILN_GF_CALL_EX_DOWNSTREAM, std::index_sequence<{call_pos_seq}>{{}}{comma_args});",
                "}",
                f"inline CallResult<{ret_cpp}> call_downstream(KilnOwner kiln_owner_, int32_t kiln_below_priority_{comma_sig}) noexcept {{",
                f"    return call_downstream(bound(), kiln_owner_, kiln_below_priority_{comma_args});",
                "}",
                "",
            ]

        # Entry hook subscriptions: observe / before / after / override_fn
        def emit_sub(fn_method, phase_macro, ev_type, ev_arg_type, flush_after, pass_api):
            pa = "true" if pass_api else "false"
            fa = "true" if flush_after else "false"
            req = f"requires std::invocable<Fn&, {ev_arg_type}> && detail::disabled_callback<OnDisabled>"
            nreq = f"requires std::invocable<decltype(Fn), {ev_arg_type}> && detail::disabled_callback<OnDisabled>"
            out.append(f"template <typename Fn, typename OnDisabled = std::nullptr_t> {req}")
            out.append(f"inline Subscription {fn_method}(const KilnGateFunctionsApi* api, KilnOwner owner, Fn&& cb, int32_t priority = 0, uint32_t flags = 0, const char* label = nullptr, OnDisabled&& on_disabled = nullptr) {{")
            out.append(f"    return detail::subscribe_impl<{ev_type}, {pa}, {fa}>(api, owner, kStableId, {phase_macro}, priority, flags, detail::resolve_label(label, kId, {eid_len}u), std::forward<Fn>(cb), std::forward<OnDisabled>(on_disabled));")
            out.append("}")
            out.append(f"template <typename Fn, typename OnDisabled = std::nullptr_t> {req}")
            out.append(f"inline Subscription {fn_method}(KilnOwner owner, Fn&& cb, int32_t priority = 0, uint32_t flags = 0, const char* label = nullptr, OnDisabled&& on_disabled = nullptr) {{")
            out.append(f"    return {fn_method}(bound(), owner, std::forward<Fn>(cb), priority, flags, label, std::forward<OnDisabled>(on_disabled));")
            out.append("}")
            out.append(f"template <auto Fn, typename OnDisabled = std::nullptr_t, detail::api_ptr ApiPtr = const KilnGateFunctionsApi*> {nreq}")
            out.append(f"inline Subscription {fn_method}(ApiPtr api, KilnOwner owner, int32_t priority = 0, uint32_t flags = 0, const char* label = nullptr, OnDisabled&& on_disabled = nullptr) {{")
            out.append(f"    return detail::subscribe_nttp_impl<{ev_type}, {pa}, {fa}, Fn>(static_cast<const KilnGateFunctionsApi*>(api), owner, kStableId, {phase_macro}, priority, flags, detail::resolve_label(label, kId, {eid_len}u), std::forward<OnDisabled>(on_disabled));")
            out.append("}")
            out.append(f"template <auto Fn, typename OnDisabled = std::nullptr_t> {nreq}")
            out.append(f"inline Subscription {fn_method}(KilnOwner owner, int32_t priority = 0, uint32_t flags = 0, const char* label = nullptr, OnDisabled&& on_disabled = nullptr) {{")
            out.append(f"    return {fn_method}<Fn>(bound(), owner, priority, flags, label, std::forward<OnDisabled>(on_disabled));")
            out.append("}")
            out.append("")

        if "observe" in modes:
            emit_sub("observe", "KILN_GF_PHASE_OBSERVE", "const Event", "const Event&", False, False)
        if "before" in modes:
            emit_sub("before", "KILN_GF_PHASE_BEFORE", "BeforeEvent", "BeforeEvent&", True, False)
        if "after" in modes:
            emit_sub("after", "KILN_GF_PHASE_AFTER", "AfterEvent", "AfterEvent&", False, False)
        if "override" in modes:
            emit_sub("override_fn", "KILN_GF_PHASE_OVERRIDE", "OverrideEvent", "OverrideEvent&", True, True)

        # set_fake when entry-hookable or callable
        if modes:
            out += [
                f"template <typename Fn> requires std::invocable<Fn&{(', ' + call_types) if call_types else ''}>",
                "inline ScopedFake set_fake(const KilnGateFunctionsApi* api, Fn&& fn) {",
                f"    return detail::set_fake_impl<{ret_cpp}>(api, kStableId, detail::TypeList<{call_types}>{{}}, std::index_sequence<{call_pos_seq}>{{}}, std::forward<Fn>(fn));",
                "}",
                f"template <typename Fn> requires std::invocable<Fn&{(', ' + call_types) if call_types else ''}>",
                "inline ScopedFake set_fake(Fn&& fn) {",
                "    return set_fake(bound(), std::forward<Fn>(fn));",
                "}",
                "",
            ]

        # invoke_for_test (always emitted)
        sig_with_caller = f"{call_sig}, uintptr_t kiln_caller_ = 0" if call_sig else "uintptr_t kiln_caller_ = 0"
        args_with_caller = f"{call_names}, kiln_caller_" if call_names else "kiln_caller_"
        comma_call_names = f", {call_names}" if call_names else ""
        out += [
            f"inline CallResult<{ret_cpp}> invoke_for_test(const KilnGateFunctionsApi* kiln_api_, {sig_with_caller}) noexcept {{",
            f"    return detail::invoke_test_impl<{ret_cpp}, {nstack}>(kiln_api_, kStableId, kiln_caller_, std::index_sequence<{call_pos_seq}>{{}}{comma_call_names});",
            "}",
            f"inline CallResult<{ret_cpp}> invoke_for_test({sig_with_caller}) noexcept {{",
            f"    return invoke_for_test(bound(), {args_with_caller});",
            "}",
            "",
        ]

        # Per-call names: what wrap_call takes, for a native mod's IDE
        for call in entry.get("calls") or []:
            cname = call["name"]
            out += [
                f"// {call['displayName']}: the call {eid} makes to {call['callee']} at one place. A wrapper has",
                f"// {call['callee']}'s signature.",
                f"struct call_{cname} {{",
                f"    static constexpr const char* kName = {cstr(eid + '#' + cname)};",
                f"    static constexpr const char* kDisplayName = {cstr(call['displayName'])};",
                f"    static constexpr const char* kCallee = {cstr(call['callee'])};",
                "",
                "    static KilnResult wrap(KilnOwner owner, const KilnHookOrder* order, void* fn, void** original, KilnHandle* out,",
                "                           const KilnGateFunctionsApi* api = bound()) noexcept {",
                "        if (!api || api->header.size < offsetof(KilnGateFunctionsApi, wrap_call) + sizeof(api->wrap_call) || !api->wrap_call)",
                "            return KILN_ERR_UNAVAILABLE;",
                f"        return api->wrap_call(owner, KilnStr{{kName, {len((eid + '#' + cname).encode('utf-8'))}u}}, order, fn, original, out);",
                "    }",
                "};",
                "",
            ]

        # Per-tap structs
        for ti, tap in enumerate(taps):
            tname = tap["name"]
            tmode = tap["mode"]
            tchk = bool(tap.get("checked", False))
            tmut_mem = bool(tap.get("mutatesMemory", False))
            rmask = _gf_reg_mask_expr(tap.get("reads"))
            wmask = _gf_reg_mask_expr(tap.get("writes"))
            reads = tap.get("reads") or []
            writes = tap.get("writes") or []
            tlabel = f"{eid}.{tname}"
            tlabel_len = len(tlabel.encode("utf-8"))

            out += [
                f"struct tap_{tname} {{",
                f"    static constexpr const char* kName = {cstr(tname)};",
                f"    static constexpr uint32_t kTapIndex = {ti}u;",
                f"    static constexpr const char* kSymbol = {cstr(tap['symbol'])};",
                f"    static constexpr uint32_t kMode = {GF_TAP_MODES[tmode]};",
                f"    static constexpr bool kChecked = {'true' if tchk else 'false'};",
                f"    static constexpr bool kMutatesMemory = {'true' if tmut_mem else 'false'};",
                f"    static constexpr uint64_t kReadMask = {rmask};",
                f"    static constexpr uint64_t kWriteMask = {wmask};",
                "",
                "    static bool is_resolved(const KilnGateFunctionsApi* api = bound()) noexcept {",
                "        return kiln::gate::functions::is_tap_resolved(kStableId, kTapIndex, api);",
                "    }",
                "    static uintptr_t address(const KilnGateFunctionsApi* api = bound()) noexcept {",
                "        return kiln::gate::functions::tap_address_of(kStableId, kTapIndex, api);",
                "    }",
                "",
                "    struct Event {",
            ]
            ev_inits = []
            for rb in reads:
                rcpp, _, _, _ = _gf_type_info(rb["type"], reflected, side, reg=rb["reg"])
                out.append(f"        {rcpp} const {rb['name']};")
                ev_inits.append(_gf_read_tap_reg_expr(rb["reg"], rcpp, "kiln_regs_"))
            ev_inits.append("kiln_caller_")
            out += [
                "        const uintptr_t caller;",
                "        static Event from_regs_(const KilnRegisters* kiln_regs_, uintptr_t kiln_caller_) noexcept {",
                "            (void)kiln_regs_;",
                f"            return Event{{{', '.join(ev_inits)}}};",
                "        }",
                "    };",
                "",
                "    template <typename Fn, typename OnDisabled = std::nullptr_t> requires std::invocable<Fn&, const Event&> && detail::disabled_callback<OnDisabled>",
                "    static Subscription observe(const KilnGateFunctionsApi* api, KilnOwner owner, Fn&& cb, int32_t priority = 0, uint32_t flags = 0, const char* label = nullptr, OnDisabled&& on_disabled = nullptr) {",
                f"        return detail::subscribe_tap_impl<const Event, false>(api, owner, kStableId, kTapIndex, KILN_GF_TAP_OBSERVE, kChecked, priority, flags, detail::resolve_label(label, {cstr(tlabel)}, {tlabel_len}u), std::forward<Fn>(cb), std::forward<OnDisabled>(on_disabled));",
                "    }",
                "    template <typename Fn, typename OnDisabled = std::nullptr_t> requires std::invocable<Fn&, const Event&> && detail::disabled_callback<OnDisabled>",
                "    static Subscription observe(KilnOwner owner, Fn&& cb, int32_t priority = 0, uint32_t flags = 0, const char* label = nullptr, OnDisabled&& on_disabled = nullptr) {",
                "        return observe(bound(), owner, std::forward<Fn>(cb), priority, flags, label, std::forward<OnDisabled>(on_disabled));",
                "    }",
                "    template <auto Fn, typename OnDisabled = std::nullptr_t, detail::api_ptr ApiPtr = const KilnGateFunctionsApi*> requires std::invocable<decltype(Fn), const Event&> && detail::disabled_callback<OnDisabled>",
                "    static Subscription observe(ApiPtr api, KilnOwner owner, int32_t priority = 0, uint32_t flags = 0, const char* label = nullptr, OnDisabled&& on_disabled = nullptr) {",
                f"        return detail::subscribe_tap_nttp_impl<const Event, false, Fn>(static_cast<const KilnGateFunctionsApi*>(api), owner, kStableId, kTapIndex, KILN_GF_TAP_OBSERVE, kChecked, priority, flags, detail::resolve_label(label, {cstr(tlabel)}, {tlabel_len}u), std::forward<OnDisabled>(on_disabled));",
                "    }",
                "    template <auto Fn, typename OnDisabled = std::nullptr_t> requires std::invocable<decltype(Fn), const Event&> && detail::disabled_callback<OnDisabled>",
                "    static Subscription observe(KilnOwner owner, int32_t priority = 0, uint32_t flags = 0, const char* label = nullptr, OnDisabled&& on_disabled = nullptr) {",
                "        return observe<Fn>(bound(), owner, priority, flags, label, std::forward<OnDisabled>(on_disabled));",
                "    }",
            ]

            if tmode == "modify":
                write_names = {wb["name"] for wb in writes}
                ro_reads = [rb for rb in reads if rb["name"] not in write_names]
                out += ["", "    struct ModifyEvent {"]
                mev_inits = []
                w_fields = []
                for rb in ro_reads:
                    rcpp, _, _, _ = _gf_type_info(rb["type"], reflected, side, reg=rb["reg"])
                    out.append(f"        {rcpp} const {rb['name']};")
                    mev_inits.append(f"{rb['name']}({_gf_read_tap_reg_expr(rb['reg'], rcpp, 'kiln_regs_')})")
                for wb in writes:
                    wcpp, _, _, _ = _gf_type_info(wb["type"], reflected, side, reg=wb["reg"])
                    out.append(f"        {wcpp} {wb['name']};")
                    mev_inits.append(f"{wb['name']}({_gf_read_tap_reg_expr(wb['reg'], wcpp, 'kiln_regs_')})")
                    w_fields.append((wb, wcpp))
                mev_inits.append("caller(kiln_caller_)")
                for wb, _ in w_fields:
                    mev_inits.append(f"orig_{wb['name']}_({wb['name']})")
                out += [
                    "        const uintptr_t caller;",
                    "        ModifyEvent(const KilnRegisters* kiln_regs_, uintptr_t kiln_caller_) noexcept",
                    f"            : {', '.join(mev_inits)} {{",
                    "            (void)kiln_regs_;",
                    "        }",
                    "        static ModifyEvent from_regs_(const KilnRegisters* kiln_regs_, uintptr_t kiln_caller_) noexcept {",
                    "            return ModifyEvent(kiln_regs_, kiln_caller_);",
                    "        }",
                    "        void flush_(KilnRegisters* kiln_regs_) const noexcept {",
                    "            (void)kiln_regs_;",
                ]
                for wb, wcpp in w_fields:
                    out.append(f"            if (kiln::gate::functions::detail::value_changed({wb['name']}, orig_{wb['name']}_)) {{")
                    out.append("                " + _gf_write_tap_reg_stmt(wb["reg"], wcpp, wb["name"], "kiln_regs_"))
                    out.append("            }")
                out += [
                    "        }",
                    "",
                    "    private:",
                ]
                for wb, wcpp in w_fields:
                    out.append(f"        {wcpp} orig_{wb['name']}_;")
                out += [
                    "    };",
                    "",
                    "    template <typename Fn, typename OnDisabled = std::nullptr_t> requires std::invocable<Fn&, ModifyEvent&> && detail::disabled_callback<OnDisabled>",
                    "    static Subscription modify(const KilnGateFunctionsApi* api, KilnOwner owner, Fn&& cb, int32_t priority = 0, uint32_t flags = 0, const char* label = nullptr, OnDisabled&& on_disabled = nullptr) {",
                    f"        return detail::subscribe_tap_impl<ModifyEvent, true>(api, owner, kStableId, kTapIndex, KILN_GF_TAP_MODIFY, kChecked, priority, flags, detail::resolve_label(label, {cstr(tlabel)}, {tlabel_len}u), std::forward<Fn>(cb), std::forward<OnDisabled>(on_disabled));",
                    "    }",
                    "    template <typename Fn, typename OnDisabled = std::nullptr_t> requires std::invocable<Fn&, ModifyEvent&> && detail::disabled_callback<OnDisabled>",
                    "    static Subscription modify(KilnOwner owner, Fn&& cb, int32_t priority = 0, uint32_t flags = 0, const char* label = nullptr, OnDisabled&& on_disabled = nullptr) {",
                    "        return modify(bound(), owner, std::forward<Fn>(cb), priority, flags, label, std::forward<OnDisabled>(on_disabled));",
                    "    }",
                    "    template <auto Fn, typename OnDisabled = std::nullptr_t, detail::api_ptr ApiPtr = const KilnGateFunctionsApi*> requires std::invocable<decltype(Fn), ModifyEvent&> && detail::disabled_callback<OnDisabled>",
                    "    static Subscription modify(ApiPtr api, KilnOwner owner, int32_t priority = 0, uint32_t flags = 0, const char* label = nullptr, OnDisabled&& on_disabled = nullptr) {",
                    f"        return detail::subscribe_tap_nttp_impl<ModifyEvent, true, Fn>(static_cast<const KilnGateFunctionsApi*>(api), owner, kStableId, kTapIndex, KILN_GF_TAP_MODIFY, kChecked, priority, flags, detail::resolve_label(label, {cstr(tlabel)}, {tlabel_len}u), std::forward<OnDisabled>(on_disabled));",
                    "    }",
                    "    template <auto Fn, typename OnDisabled = std::nullptr_t> requires std::invocable<decltype(Fn), ModifyEvent&> && detail::disabled_callback<OnDisabled>",
                    "    static Subscription modify(KilnOwner owner, int32_t priority = 0, uint32_t flags = 0, const char* label = nullptr, OnDisabled&& on_disabled = nullptr) {",
                    "        return modify<Fn>(bound(), owner, priority, flags, label, std::forward<OnDisabled>(on_disabled));",
                    "    }",
                ]

            out += [
                "",
                "    static KilnResult trigger_for_test(const KilnGateFunctionsApi* api, KilnRegisters& regs, uintptr_t caller = 0) noexcept {",
                "        return detail::trigger_tap_test_impl(api, kStableId, kTapIndex, regs, caller);",
                "    }",
                "    static KilnResult trigger_for_test(KilnRegisters& regs, uintptr_t caller = 0) noexcept {",
                "        return trigger_for_test(bound(), regs, caller);",
                "    }",
                "};",
                "",
            ]

        out += [f"}}  // namespace {area}::{fn_name}", ""]

    out += [
        "}  // namespace kiln::gate::functions",
        "",
        f"#endif /* {guard} */",
    ]
    return "\n".join(out) + "\n"


def render_gate_functions_abi_files(regs, lock, root):
    reflected = _load_reflected_types(root)
    by_area = {}
    for reg in regs:
        for r in reg.rows:
            entry = r.spec
            area = entry["id"].split(".", 1)[0]
            by_area.setdefault(area, []).append((entry, field_id(lock, r)))

    areas = sorted(by_area)
    files = {GATE_FUNCTIONS_ABI_COMMON: render_gate_functions_abi_common()}
    for area in areas:
        files[f"{GATE_FUNCTIONS_ABI_DIR}/{area}.g.h"] = _render_gate_functions_area_abi(area, by_area[area], reflected)

    umbrella = [
        "// SPDX-License-Identifier: MIT",
        "// gate: binder raw (generated umbrella include for kiln.gate.functions; no game access)",
        "// Generated by tools/registrygen/registrygen.py from schema/registry/gameFunctions.json and ids.lock.json. Do not edit.",
        "// Umbrella header including every per-area binding under native/core/abi/game_functions/<area>.g.h.",
        "// Prefer including game_functions/<area>.g.h directly in translation units that only touch one area.",
        "#ifndef KILN_GAME_FUNCTIONS_G_H",
        "#define KILN_GAME_FUNCTIONS_G_H",
        "",
        '#include "game_functions/common.g.h"',
    ]
    for area in areas:
        umbrella.append(f'#include "game_functions/{area}.g.h"')
    umbrella += ["", "#endif /* KILN_GAME_FUNCTIONS_G_H */"]
    files[GATE_FUNCTIONS_ABI] = "\n".join(umbrella) + "\n"
    return files


GF_CS_SIDES = {"server": "Server", "client": "Client", "both": "Both"}
GF_CS_THREADS = {
    "any": "Any",
    "serverTick": "ServerTick",
    "clientMain": "ClientMain",
    "render": "Render",
    "jobWorker": "JobWorker",
}
GF_CS_MODES = {
    "call": "Call",
    "observe": "Observe",
    "before": "Before",
    "after": "After",
    "cancel": "Cancel",
    "override": "Override",
}
GF_CS_INTERNAL_PAREN = re.compile(
    r"\s*\([^)]*(?:native/|server\.d/|client\.d/|sigdb|dev\d+|sret|rcx|rdx|r8|r9|0x[0-9a-fA-F]+)[^)]*\)",
    re.IGNORECASE,
)


def _gf_humanize_type(m):
    raw = m.group(1).split("::")[-1]
    words = re.sub(r"([a-z0-9])([A-Z])", r"\1 \2", raw).replace("_", " ").lower()
    return words


def _gf_public_doc(entry, keep_symbol=False):
    """An entry's doc in plain words for the published outputs (the C# descriptors' summaries and the gameFunctions page):
    no hex address or +0x offset, C++ source path, keen:: name or em dash, and (unless keep_symbol: the page's tables
    name it anyway) not the entry's own sigdb symbol. A hex size reads in decimal ("0xF0-byte" -> "240-byte"); a
    "via"/"at"/"in"/"from"/"and" that only led into a removed word goes with it."""
    doc = (entry.get("doc") or "").replace("\u2014", " - ")
    sym = entry.get("symbol") or ""
    if not doc:
        return ""
    lead = r"(?:\b(?:via|at|in|from|and)\s+)?"
    doc = GF_CS_INTERNAL_PAREN.sub("", doc)
    if sym and "/" in sym and not keep_symbol:
        doc = re.sub(lead + re.escape(sym) + r"(?![\w/])", "", doc)
    doc = re.sub(r"\ba\s+keen::([A-Za-z0-9_:<>,]*)", lambda m: ("an " if _gf_humanize_type(m)[:1] in "aeiou" else "a ") + _gf_humanize_type(m), doc)
    doc = re.sub(r"\bkeen::([A-Za-z0-9_:<>,]*)", _gf_humanize_type, doc)
    doc = re.sub(r"\b0x([0-9a-fA-F]+)-byte\b", lambda m: f"{int(m.group(1), 16)}-byte", doc)
    doc = re.sub(lead + r"\s*\+\s*0x[0-9a-fA-F]+\b", "", doc)
    doc = re.sub(lead + r"(?<!\w)0x[0-9a-fA-F]+\b", "", doc)
    doc = re.sub(lead + r"\bnative/[A-Za-z0-9_./-]+", "", doc)
    doc = re.sub(r"\b(?:via|at)\s+(?=[.,;:]|\s*$)", "", doc)
    doc = re.sub(r"\s{2,}", " ", doc).strip()
    return re.sub(r"\s+([.,;:])", r"\1", doc)


def _gf_cs_summary(entry):
    """Build a plain-English XML doc summary for an advanced C# GameFunctionDescriptor.
    Never leaks raw sigdb symbols, hex RVAs, C++ source paths, keen:: types, or em dashes."""
    dname = (entry.get("displayName") or entry["id"]).replace("\u2014", " - ").strip()
    doc = _gf_public_doc(entry)
    modes = ", ".join(entry.get("modes") or []) or "none"
    base = f"{dname} ({entry['id']})."
    if doc:
        if not doc.endswith("."):
            doc += "."
        base = f"{base} {doc}"
    return f"{base} Side: {entry['side']}; thread: {entry['thread']}; modes: {modes}."


def render_hooks_game_functions_cs(reg, lock):
    """Emit managed/services/Kiln.Hooks/Generated/GameFunctions.gen.cs with descriptors for 'advanced' functions only."""
    xid = reg.doc.get("experimentalId") if reg.doc.get("stability") == "experimental" else None
    by_area = {}
    for r in reg.rows:
        entry = r.spec
        if entry.get("stability") != "advanced":
            continue
        area, fn_name = entry["id"].split(".", 1)
        by_area.setdefault(area, []).append((fn_name, entry, field_id(lock, r)))

    lines = [
        CS_HEADER.format(src=reg.src).rstrip("\n"),
        "#nullable enable",
        *([f"#pragma warning disable {xid}"] if xid else []),
        "namespace Kiln;",
        "",
        f"public static partial class {reg.type_name}",
        "{",
    ]
    for area in sorted(by_area, key=lambda a: pascal(a)):
        area_cls = pascal(area)
        lines.append(f"    /// <summary>Advanced game-function descriptors in the <c>{xml(area)}</c> area.</summary>")
        lines.append(f"    public static class {area_cls}")
        lines.append("    {")
        for fn_name, entry, sid in sorted(by_area[area], key=lambda item: pascal(item[0])):
            member = pascal(fn_name)
            modes_list = entry.get("modes") or []
            modes_cs = (
                " | ".join(f"global::Kiln.GameFunctionModes.{GF_CS_MODES[m]}" for m in modes_list)
                if modes_list
                else "global::Kiln.GameFunctionModes.None"
            )
            cap = entry.get("capability") or ""
            dname = entry.get("displayName") or entry["id"]
            lines.extend(summary(_gf_cs_summary(entry), "        "))
            lines.append(f"        public static readonly global::Kiln.GameFunctionDescriptor {member} = new(")
            lines.append(f"            {json.dumps(entry['id'])},")
            lines.append(f"            0x{sid:08x}u,")
            lines.append(f"            {json.dumps(entry['symbol'])},")
            lines.append(f"            global::Kiln.GameFunctionSide.{GF_CS_SIDES[entry['side']]},")
            lines.append(f"            global::Kiln.GameFunctionThread.{GF_CS_THREADS[entry['thread']]},")
            lines.append("            global::Kiln.GameFunctionStability.Advanced,")
            lines.append(f"            {modes_cs},")
            lines.append(f"            {json.dumps(cap)},")
            lines.append(f"            {json.dumps(dname)});")
        lines.append("    }")
    lines.append("}")
    return "\n".join(lines) + "\n"


def _render_gate_functions_internal_doc(reg, lock):
    q = "\x60"
    lines = [
        f"# {reg.name} (function registry, internal)",
        "",
        f"<!-- Generated from schema/registry/{reg.src} by tools/registrygen/registrygen.py. Do not edit. -->",
        "",
        "Internal: the game's symbols, registers and types behind every entry, for Kiln's maintainers. This page is not "
        f"published; mods use the public page, {q}docs/kiln/modding/registries/{reg.name}.md{q}, which names none of them.",
        "",
        reg.doc.get("doc", ""),
        "",
        f"- Version: {reg.version}"
        + (f", experimental ({reg.doc.get('experimentalId')})" if reg.doc.get("stability") == "experimental" else ", stable"),
        f"- C ABI service: {q}kiln.gate.functions{q} ({q}native/core/abi/services/kiln_gate_functions.h{q})",
        f"- C++20 typed bindings: per-area headers {q}native/core/abi/game_functions/<area>.g.h{q} or umbrella {q}native/core/abi/game_functions.g.h{q} ({q}namespace kiln::gate::functions{q})",
        "",
        "## Functions",
        "",
        "| Id | Display name | Side | Thread | Stability | Modes | Capability | Symbol | Taps |",
        "|---|---|---|---|---|---|---|---|---|",
    ]
    for r in reg.rows:
        e = r.spec
        modes = ", ".join(e.get("modes") or []) or "taps only"
        taps = ", ".join(t["name"] for t in (e.get("taps") or [])) or "-"
        cap = e.get("capability") or "-"
        dname = e.get("displayName") or e["id"]
        lines.append(
            f"| {q}{e['id']}{q} | {dname} | {e['side']} | {e['thread']} | {e['stability']} | "
            f"{modes} | {q}{cap}{q} | {q}{e['symbol']}{q} | {taps} |"
        )
    lines += ["", "## Signatures and taps", ""]
    for r in reg.rows:
        e = r.spec
        sid = field_id(lock, r)
        params_txt = ", ".join(
            f"{p['name']}: {p['type']}" + (f" ({p['reg']})" if p.get("reg") else "")
            for p in (e.get("params") or [])
        ) or "none"
        lines.append(f"### {q}{e['id']}{q}")
        lines.append("")
        if e.get("doc"):
            lines.append(e["doc"])
            lines.append("")
        lines.append(f"- Stable id: {q}0x{sid:08x}{q}")
        lines.append(f"- Symbol: {q}{e['symbol']}{q} ({e['side']}, {e['thread']}, {e['callingConvention']})")
        lines.append(f"- Stability: {e['stability']}; capability: {q}{e.get('capability') or '-'}{q}")
        lines.append(f"- Parameters: {params_txt}")
        lines.append(f"- Returns: {q}{e['returns']}{q}")
        taps = e.get("taps") or []
        if taps:
            lines += ["", "| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |", "|---|---|---|---|---|---|---|"]
            for t in taps:
                tcap = t.get("capability") or e.get("capability") or "-"
                reads_txt = ", ".join(f"{b['name']}:{b['type']} ({b['reg']})" for b in (t.get("reads") or [])) or "-"
                writes_txt = ", ".join(f"{b['name']}:{b['type']} ({b['reg']})" for b in (t.get("writes") or [])) or "-"
                mode_txt = f"{t['mode']} (mutates memory)" if t.get("mutatesMemory") else t["mode"]
                lines.append(
                    f"| {q}{t['name']}{q} | {q}{t['symbol']}{q} | {mode_txt} | "
                    f"{'yes' if t.get('checked') else 'no'} | {q}{tcap}{q} | {reads_txt} | {writes_txt} |"
                )
        calls = e.get("calls") or []
        if calls:
            lines += ["", "| Named call | Display name | Goes to | Side | Symbol | Notes |", "|---|---|---|---|---|---|"]
            for c in calls:
                lines.append(f"| {q}{e['id']}#{c['name']}{q} | {c['displayName']} | {q}{c['callee']}{q} | "
                             f"{c.get('side') or e['side']} | {q}{c['symbol']}{q} | {c.get('notes') or '-'} |")
        lines.append("")
    return "\n".join(lines) + "\n"



# What the public gameFunctions page must never carry (the registry principle: mods never know game internals): a doc
# sentence that matches any of these, or names a catalog symbol, is left out of the entry's meaning.
GF_PUBLIC_LEAK_WORDS = (
    r"(?i:\b(?:[re]?[abcd]x|[re]?[sd]i|[re]?[sb]p|[sd]il|[sb]pl|r(?:8|9|1[0-5])[dwb]?|xmm\d+|rip|rflags)\b)",  # registers
    r"keen::", r"\b\w+::\w+",                                    # the game's (and any C++) qualified names
    r"(?i:\bwin64\b)", r"(?i:\bsret)", r"(?i:\b0x[0-9a-f]+)", r"\boffset\b", r"\bRVA\b",
    r"native/", r"\.(?:cpp|hpp|h|json|md)\b", r"(?i:\bsigdb\b)", r"\b(?:server|client)\.d\b",  # sources and sigdb
    r"\b[a-z][a-z0-9_]*(?:\.[a-z]+)?/(?:[A-Z]\w*|[a-z_]\w*\.\w+)",  # a sigdb name's shape: area/Name, area/x.y
    r"\b[a-z]+(?:_[a-z0-9]+){2,}\b",                              # the game's (or Kiln's C++) snake_case function names
)
GF_PUBLIC_TIERS = ("service", "advanced")  # the internal tier is Kiln's own (Registries.GameFunctions hides it too)


def _gf_public_leak_re(reg):
    syms = {e["symbol"] for e in reg.doc.get("entries") or []}
    syms |= {t["symbol"] for e in reg.doc.get("entries") or [] for t in (e.get("taps") or [])}
    syms |= {c["symbol"] for e in reg.doc.get("entries") or [] for c in (e.get("calls") or [])}
    words = list(GF_PUBLIC_LEAK_WORDS)
    words += [r"(?<![\w/])" + re.escape(x) + r"(?![\w/])" for x in sorted(syms, key=len, reverse=True) if x]
    return re.compile("|".join(words))


def _gf_public_meaning(entry, leak):
    """The entry's doc for the public page: the C# summary's scrub, then only the sentences that name nothing of the
    game's (see GF_PUBLIC_LEAK_WORDS). Empty when no sentence is left (the display name says what it is)."""
    kept = [x for x in re.split(r"(?<=[.;])\s+", _gf_public_doc(entry)) if x and not leak.search(x)]
    text = " ".join(kept).strip()
    if text.endswith(";"):
        text = text[:-1] + "."
    if text and not text.endswith("."):
        text += "."
    return text


GF_PUBLIC_KIND = {"void": "nothing", "bool": "bool", "s8": "s8", "u8": "u8", "s16": "s16", "u16": "u16", "s32": "s32",
                  "u32": "u32", "s64": "s64", "u64": "u64", "f32": "f32", "f64": "f64", "xmm128": "128-bit vector",
                  "opaquePtr": "pointer", "constOpaquePtr": "read-only pointer", "sretPtr": "return buffer",
                  "entityId": "entity id", "slotId": "slot id"}
GF_PUBLIC_KIND_PREFIX = {"enum": "enum", "struct": "struct", "ptr": "pointer", "constPtr": "read-only pointer",
                         "byval": "struct (by value)"}


def _gf_public_kind(tref):
    """A catalog type as a Kiln argument kind: primitives by name, every game type by its kind only (no keen:: name)."""
    tag, payload = _gf_parse_type(tref)
    if tag == "primitive":
        return GF_PUBLIC_KIND[payload]
    return GF_PUBLIC_KIND_PREFIX.get(tag, "value")


def _gf_public_accessor(tref):
    return {"f32": "ArgF32", "f64": "ArgF64"}.get(tref, "ArgInt")


def _gf_write_mask(tap):
    """The tap's writable registers as the bit set GameFunctionTapInfo.WriteMask and kWriteMask report."""
    mask = 0
    for b in tap.get("writes") or []:
        if b.get("reg") in GF_REGS:
            mask |= 1 << GF_REGS[b["reg"]][2]
    return mask


def render_gate_functions_doc(reg, lock, public=True):
    """The function registry's page. public=False: the full internal page (GATE_FUNCTIONS_INTERNAL_DOC). public=True: the
    published page, which names only Kiln's catalog (ids, tiers, stages, threads, argument kinds, tap write masks and
    what each function means), never a game symbol, register, game type, calling convention, offset or source path."""
    if not public:
        return _render_gate_functions_internal_doc(reg, lock)
    q = "\x60"
    leak = _gf_public_leak_re(reg)
    rows = [r for r in reg.rows if r.spec.get("stability") in GF_PUBLIC_TIERS]
    lines = [
        f"# {reg.name} (function registry)",
        "",
        f"<!-- Generated from schema/registry/{reg.src} by tools/registrygen/registrygen.py. Do not edit. -->",
        "",
        "This page lists the built-in game functions a mod may call or hook, and the points inside them (taps) it may "
        "observe or change. Kiln identifies each one by a stable name and finds it on supported game builds.",
        "",
        "From mod API 0.2.64, both C# views and the native registry also list "
        "[community game functions](../community-libraries.md#share-a-game-function) while their providers are loaded. "
        f"Look them up by provider and member ID, such as {q}orchard:api.harvest{q}. Use the provider's typed "
        f"contract with {q}Context.Libraries{q} to call or hook the function. Compatible "
        "[numeric hooks](../../services/hooks.md#share-a-hook-with-another-mod) share the same "
        "subscription order and override winner. The table below covers built-in entries.",
        "",
        f"- Version: {reg.version}"
        + (f", experimental ({reg.doc.get('experimentalId')})" if reg.doc.get("stability") == "experimental" else ", stable"),
        f"- C ABI service: {q}kiln.gate.functions{q} ({q}kiln_gate_functions.h{q})",
        f"- C++20 typed bindings: {q}game_functions/<area>.g.h{q} or {q}game_functions.g.h{q} ({q}namespace kiln::gate::functions{q})",
        f"- C#: {q}Kiln.GameFunctions{q} (Kiln.Hooks) and {q}Registries.GameFunctions{q} (Kiln.Registry)",
        f"- Listed: the service and advanced tiers ({len(rows)} functions). Internal-tier functions are not listed on this page, though mods can still reach them by name through {q}kiln.gate.functions{q} and {q}Kiln.GameFunctions{q}.",
        "",
        "**Stability tiers (information only):** mods (native, hosted, and C#) may call, subscribe to and tap any listed "
        "function whose **Stages**, side, thread and capability allow it, regardless of tier. Kiln logs one information "
        "line per mod and function on first use of a **service** or **internal** entry and records it in "
        f"{q}state/hooks.json{q}:",
        "- **advanced**: kept through 1.x like the rest of the API.",
        "- **service**: Kiln's own services sit on it; its order, arguments or its entry may change in any release, and "
        "cancelling or overriding it can break the Kiln feature that uses it.",
        "- **internal**: a scope anchor or a function nobody has tried from a mod; may change or go in any release.",
        "",
        "The 1.0 compatibility promise covers only **advanced**. Only the host's community library catalog projection "
        "keeps the narrower advanced-only rule.",
        "",
        "How to read it: **Stages** are the ways a mod may use a function (call it; observe, before, after, cancel or "
        "override its entry). **Thread** is the game thread it runs on. **Arguments** give each argument's zero-based "
        f"position, the accessor that reads it from a hooked call ({q}ArgInt{q}, {q}ArgF32{q}, {q}ArgF64{q}) and its kind. "
        f"A tap's **write_mask** is the set it may change, as {q}GameFunctionTapInfo.WriteMask{q} reports it; 0 means "
        "observe only.",
        "",
        "Before handlers run in descending priority order. Ties normally follow subscription order. "
        f"At {q}INT32_MIN{q}, Kiln's own observers run closest to the game regardless of when a mod subscribes. "
        "That means their before handlers run last and their after handlers run first. "
        "The latest override or the game's function runs between the before and after handlers. "
        "After handlers follow the reverse order, then observe handlers run.",
        "",
        "A before that cancels (where the function allows it) skips the rest of the befores, every override and the game's function. "
        "Only the after handlers the call reached still run, with the call marked cancelled: all of a mod's afters when "
        "one of its befores on that function ran, and otherwise those above the cancelling before. If the game's "
        f"function or an override throws, the after handlers still run, marked unwinding ({q}GameFunctionCall.Unwinding{q}, "
        f"{q}AfterEvent::unwinding(){q}), so a before/after pair can undo its state. A native fault in a handler switches "
        "off that mod's other subscriptions on the same function too, so a pair never runs half; the optional "
        f"on-disabled callback ({q}onDisabled{q} in C#, {q}on_disabled{q} in C/C++) says so.",
        "",
        "## Functions",
        "",
        "| Id | Display name | Side | Thread | Tier | Stages | Capability | Taps |",
        "|---|---|---|---|---|---|---|---|",
    ]
    for r in rows:
        e = r.spec
        modes = ", ".join(e.get("modes") or []) or "taps only"
        taps = ", ".join(t["name"] for t in (e.get("taps") or [])) or "-"
        cap = e.get("capability") or "-"
        dname = e.get("displayName") or e["id"]
        lines.append(f"| {q}{e['id']}{q} | {dname} | {e['side']} | {e['thread']} | {e['stability']} | {modes} | "
                     f"{q}{cap}{q} | {taps} |")
    named = [(r.spec, c) for r in reg.rows for c in (r.spec.get("calls") or [])]  # every tier: a mod looks names up here
    if named:
        lines += [
            "",
            "## Named calls",
            "",
            "One place where a function calls another. A native mod wraps just that call by its name with "
            f"{q}wrap_call{q}; its wrapper has the signature of the function the call goes to. C# mods read them with "
            f"{q}GameFunctions.NamedCalls{q}. When the called function has few callers, wrap the function itself "
            "instead. [Wrap one call of a function](../../services/hooks.md#wrap-one-call-of-a-function) says how, what "
            "a wrapper can't do and how to ask for a name.",
            "",
            "| Named call | Display name | Goes to | Side | Thread | What it is |",
            "|---|---|---|---|---|---|",
        ]
        for e, c in named:
            note = c.get("notes") or ""
            lines.append(f"| {q}{e['id']}#{c['name']}{q} | {c['displayName']} | {q}{c['callee']}{q} | "
                         f"{c.get('side') or e['side']} | {e['thread']} | {'-' if not note or leak.search(note) else note} |")
    lines += ["", "## Functions in detail", ""]
    for r in rows:
        e = r.spec
        sid = field_id(lock, r)
        args = ", ".join(f"{i} {q}{p['name']}{q}: {_gf_public_kind(p['type'])} ({_gf_public_accessor(p['type'])})"
                         for i, p in enumerate(e.get("params") or [])) or "none"
        lines.append(f"### {q}{e['id']}{q}")
        lines.append("")
        meaning = _gf_public_meaning(e, leak)
        if meaning:
            lines += [meaning, ""]
        lines.append(f"- Stable id: {q}0x{sid:08x}{q}")
        lines.append(f"- Side and thread: {e['side']}, {e['thread']}")
        lines.append(f"- Tier: {e['stability']}; capability: {q}{e.get('capability') or '-'}{q}")
        lines.append(f"- Stages: {', '.join(e.get('modes') or []) or 'taps only'}")
        lines.append(f"- Arguments: {args}")
        lines.append(f"- Returns: {_gf_public_kind(e['returns'])}")
        taps = e.get("taps") or []
        if taps:
            lines += ["", "| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |", "|---|---|---|---|---|---|---|"]
            for t in taps:
                tcap = t.get("capability") or e.get("capability") or "-"
                reads_txt = ", ".join(b["name"] for b in (t.get("reads") or [])) or "-"
                writes_txt = ", ".join(b["name"] for b in (t.get("writes") or [])) or "-"
                mode_txt = f"{t['mode']} (mutates memory)" if t.get("mutatesMemory") else t["mode"]
                lines.append(f"| {q}{t['name']}{q} | {mode_txt} | {'yes' if t.get('checked') else 'no'} | {q}{tcap}{q} | "
                             f"{reads_txt} | {writes_txt} | {q}0x{_gf_write_mask(t):x}{q} |")
        lines.append("")
    return "\n".join(lines) + "\n"


def write_outputs(root, outputs):
    for rel, text in outputs.items():
        p = Path(root) / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        if not p.is_file() or p.read_text(encoding="utf-8") != text:
            p.write_text(text, encoding="utf-8")
    if GATE_FUNCTIONS_ABI in outputs:
        gf_dir = Path(root) / GATE_FUNCTIONS_ABI_DIR
        if gf_dir.is_dir():
            for existing in sorted(gf_dir.glob("*.g.h")):
                rel = f"{GATE_FUNCTIONS_ABI_DIR}/{existing.name}"
                if rel not in outputs:
                    existing.unlink()
    if any(k.startswith(HOOKS_CS_DIR + "/") for k in outputs):
        hooks_dir = Path(root) / HOOKS_CS_DIR
        if hooks_dir.is_dir():
            for existing in sorted(hooks_dir.glob("*.gen.cs")):
                rel = f"{HOOKS_CS_DIR}/{existing.name}"
                if rel not in outputs:
                    existing.unlink()


def stale(root, outputs):
    bad = [rel for rel, text in sorted(outputs.items())
           if not (Path(root) / rel).is_file() or (Path(root) / rel).read_text(encoding="utf-8") != text]
    for d, pat in ((CS_DIR, "*.cs"), (DOCS, "*.md"), (GATE_CS_DIR, "*.gen.cs"),
                   (HOOKS_CS_DIR, "*.gen.cs"), (GATE_FUNCTIONS_ABI_DIR, "*.g.h")):
        folder = Path(root) / d
        for p in sorted(folder.glob(pat)) if folder.is_dir() else []:
            rel = f"{d}/{p.name}"
            if rel not in outputs and p.name not in HAND_PAGES:
                bad.append(rel + " (no schema makes it)")
    return bad


def main(argv=None):
    ap = argparse.ArgumentParser(description="Kiln registry schemas -> generated files")
    ap.add_argument("--root", default=str(Path(__file__).resolve().parents[2]))
    ap.add_argument("--check", action="store_true")
    ap.add_argument("--format", type=int, help="with lock: 2 upgrades a current format-1 ids.lock.json (opt-in, freeze.py)")
    base_arg = ap.add_mutually_exclusive_group()
    base_arg.add_argument("--baseline", metavar="REF", help="also hold the tree to this git ref's lock and schemas (a release tag)")
    base_arg.add_argument("--baseline-dir", metavar="ROOT", help="the same, from a release's tree on disk")
    base_arg.add_argument("--release-baseline", action="store_true",
                          help="check the previous release tag or KILN_REGISTRY_BASELINE[_DIR] even on legacy 0.x")
    ap.add_argument("cmd", nargs="*")
    a = ap.parse_args(argv)
    root = Path(a.root)
    if a.format is not None and a.cmd[:1] != ["lock"]:
        print("usage: registrygen.py lock --format 2 (--format goes with lock only)", file=sys.stderr)
        return 2
    explicit = a.baseline is not None or a.baseline_dir is not None
    if (explicit or a.release_baseline) and a.cmd:
        print("usage: registrygen.py [--check] --baseline <git ref> | --baseline-dir <root> (not with a command)", file=sys.stderr)
        return 2
    try:
        if a.cmd[:1] == ["lock"]:
            if len(a.cmd) != 1:
                print("usage: registrygen.py lock [--format 2]", file=sys.stderr)
                return 2
            before = read_lock(root).get("format", 1)
            after = update_lock(root, a.format).get("format", 1)
            print(f"registrygen: ids.lock.json up to date (format {after}" +
                  (f", upgraded from format {before})" if after != before else ")"))
            return 0
        if a.cmd[:1] == ["retire"]:
            if len(a.cmd) != 3:
                print("usage: registrygen.py retire <registry>.<field> <version>", file=sys.stderr)
                return 2
            retire(root, a.cmd[1], a.cmd[2])
            return 0
        if a.cmd:
            print(f"registrygen: unknown command {a.cmd[0]}", file=sys.stderr)
            return 2
    except LockError as e:
        print(f"registrygen: {e}", file=sys.stderr)
        return 1
    model = load(root)
    lock = read_lock(root)
    errs = lock_errors(model, lock) + missing_guides(model)
    base = None
    if a.check or explicit or a.release_baseline:
        fz = _freeze()
        try:
            base = fz.checked_baseline(model, lock, a.baseline, a.baseline_dir, ci=a.release_baseline)
            if base is not None and not errs:
                errs += [f"baseline {base.label}: {e}" for e in fz.baseline_errors(model, lock, base)]
        except (LockError, OSError, UnicodeError) as e:
            errs.append(str(e))
    if errs:
        for e in errs:
            print(f"registrygen: {e}", file=sys.stderr)
        return 1
    for w in model.warnings:
        print(f"registrygen: warning: {w}", file=sys.stderr)
    outputs = render(model, lock)
    if a.check:
        bad = stale(root, outputs)
        for b in bad:
            print(f"registrygen: stale: {b} (run tools/registrygen/registrygen.py)", file=sys.stderr)
        if not bad:
            print(f"registrygen: {len(model.registries)} registries, "
                  f"{sum(len(r.rows) for r in model.registries.values())} fields, "
                  f"{len(model.declared)} declared, ids.lock.json format {lock.get('format', 1)}, outputs current" +
                  (f", held to {base.label}" if base is not None else
                   ", no release baseline (legacy 0.x)" if a.release_baseline else ""))
        return 1 if bad else 0
    write_outputs(root, outputs)
    print(f"registrygen: wrote {len(outputs)} files" + (f" (held to {base.label})" if base is not None else ""))
    return 0


if __name__ == "__main__":
    sys.exit(main())
