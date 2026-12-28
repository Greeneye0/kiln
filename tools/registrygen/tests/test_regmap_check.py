#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Tests of tools/registrygen/regmap_check.py on made-up types (no game data) and on the repository's regmap/.

    python3 -I tools/registrygen/tests/test_regmap_check.py
"""
import copy
import json
import os
import shutil
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
sys.path.insert(0, str(HERE.parent))

import regmap_check as rc  # noqa: E402

# Made-up reflection records in tools/kfc refl.extract's shape (kinds as refl: 2 u8, 4 u16, 6 u32, 10 f32, 12 enum,
# 13 bitmask8, 17 typedef, 18 struct, 19 static array, 24 blob array, 28 object reference, 29 guid).
def T(name, kind, size, inner=None, fields=None, values=None, layout=0x1234, count=0):
    t = {"name": name, "kind": kind, "size": size, "inner": inner, "layout": layout, "count": count}
    if fields is not None:
        t["fields"] = [{"name": n, "type": ty, "offset": o} for n, ty, o in fields]
    if values is not None:
        t["values"] = [{"name": n, "value": v} for n, v in values]
    return t

TYPES = {"types": [
    T("keen::uint16", 4, 2), T("keen::uint32", 6, 4), T("keen::uint8", 2, 1), T("keen::float32", 10, 4), T("keen::bool", 1, 1),
    T("keen::sint64", 9, 8), T("keen::Guid", 29, 16),
    T("keen::Time", 18, 8, fields=[("value", "keen::sint64", 0)]),
    T("keen::Rarity", 12, 1, inner="keen::uint8", values=[("Common", 0), ("Rare", 1)]),
    T("keen::Bitmask8<keen::Rarity>", 13, 1, inner="keen::Rarity"),
    T("keen::RarityMask", 17, 1, inner="keen::Bitmask8<keen::Rarity>"),
    T("keen::ThingId", 17, 4, inner="keen::uint32"),
    T("keen::ObjectReference<keen::Thing>", 28, 16),
    T("keen::StaticArray<keen::uint32,3>", 19, 12, inner="keen::uint32", count=3),
    T("keen::Row", 18, 8, fields=[("n", "keen::uint32", 0), ("x", "keen::float32", 4)]),
    T("keen::BlobArray<keen::Row>", 24, 8, inner="keen::Row"),
    T("keen::Thing", 18, 64, layout=0xabcdef01, fields=[
        ("size", "keen::uint16", 0), ("color", "keen::Rarity", 2), ("mask", "keen::RarityMask", 3), ("on", "keen::bool", 4),
        ("time", "keen::Time", 8), ("id", "keen::ThingId", 16), ("ref", "keen::ObjectReference<keen::Thing>", 20),
        ("three", "keen::StaticArray<keen::uint32,3>", 36), ("rows", "keen::BlobArray<keen::Row>", 48), ("debugName", "keen::Guid", 0)]),
]}

SCHEMA = {
    "registrySchema": 1, "registry": "things", "version": "1.0.0", "stability": "experimental", "experimentalId": "KILNX031",
    "doc": "Test.", "ids": {"game": "game:<stable name>", "mod": "<mod id>:<name>", "rule": "Lower case.", "names": "Made from the id."}, "traits": {},
    "fields": {
        "size": {"type": "int", "min": 1, "max": 65535, "applies": "worldLoad", "ops": "number"},
        "color": {"type": "enum", "values": ["common", "rare"], "applies": "now", "ops": "set"},
        "mask": {"type": "flags", "values": ["common", "rare"], "applies": "now", "ops": "set"},
        "on": {"type": "bool", "applies": "now", "ops": "set"},
        "time": {"type": "time", "min": 0, "max": 100, "applies": "now", "ops": "number"},
        "other": {"type": "ref", "registry": "things", "applies": "now", "ops": "set"},
        "three": {"type": "list", "of": {"type": "int", "min": 0, "max": 9}, "maxItems": 3, "applies": "restart", "ops": "list"},
        "rows": {"type": "list", "applies": "now", "ops": "list", "of": {"type": "struct", "fields": {
            "n": {"type": "int", "min": 0, "max": 9, "ops": "number"}, "x": {"type": "float", "min": 0, "max": 1, "ops": "number"}}}},
    },
    "entry": {"add": True, "remove": "hidden"}, "raw": "allowed",
}

ROWS = {
    "size": {"paths": ["size"], "conv": "int", "read": "worldLoad", "backend": "live"},
    "color": {"paths": ["color"], "conv": "enum", "values": {"common": "Common", "rare": "Rare"}, "read": "now", "backend": "live"},
    "mask": {"paths": ["mask"], "conv": "flags", "values": {"common": "Common", "rare": "Rare"}, "read": "now", "backend": "live"},
    "on": {"paths": ["on"], "conv": "bool", "read": "now", "backend": "live"},
    "time": {"paths": ["time"], "conv": "time", "read": "now", "backend": "live"},
    "other": {"paths": ["id", "ref"], "conv": "ref", "read": "now", "backend": "live"},
    "three": {"paths": ["three"], "conv": "list", "read": "restart", "backend": "boot"},
    "rows": {"paths": ["rows"], "conv": "list", "read": "now", "backend": "live"},
    "rows[].n": {"paths": ["n"], "conv": "int", "read": "now", "backend": "live"},
    "rows[].x": {"paths": ["x"], "conv": "float", "read": "now", "backend": "live"},
}


# Two game sources of one registry's entries (kind arrays, randomLoot): a collection of tables with ids, and resources of
# tables without; both element types start with the same fixed array of {mode, value} and a float.
ARRAY_TYPES = {"types": TYPES["types"] + [
    T("keen::Mode", 12, 1, inner="keen::uint8", values=[("Set", 0), ("None", 3)]),
    T("keen::ModVal", 18, 8, fields=[("mode", "keen::Mode", 0), ("value", "keen::float32", 4)]),
    T("keen::StaticArray<keen::ModVal,2>", 19, 16, inner="keen::ModVal", count=2),
    T("keen::Table", 18, 20, fields=[("vals", "keen::StaticArray<keen::ModVal,2>", 0), ("top", "keen::float32", 16)]),
    T("keen::IdTable", 18, 24, inner="keen::Table", fields=[("id", "keen::uint32", 20)]),
    T("keen::BlobArray<keen::IdTable>", 24, 8, inner="keen::IdTable"),
    T("keen::BlobArray<keen::Table>", 24, 8, inner="keen::Table"),
    T("keen::Collection", 18, 8, fields=[("tables", "keen::BlobArray<keen::IdTable>", 0)]),
    T("keen::NodeBase", 18, 8, fields=[("nodeId", "keen::uint32", 0)]),
    T("keen::Chest", 18, 12, inner="keen::NodeBase", fields=[("tableIndex", "keen::uint32", 8)]),
    T("keen::BlobArray<keen::Chest>", 24, 8, inner="keen::Chest"),
    T("keen::Scene", 18, 16, fields=[("tables", "keen::BlobArray<keen::Table>", 0), ("chests", "keen::BlobArray<keen::Chest>", 8)]),
]}
ARRAY_SCHEMA = dict(SCHEMA, registry="tables", fields={
    "first": {"type": "struct", "applies": "now", "fields": {
        "mode": {"type": "enum", "values": ["set", "none"], "ops": "set"},
        "weight": {"type": "float", "min": 0, "max": 9, "ops": "number"}}},
    "top": {"type": "float", "min": 0, "max": 9, "applies": "now", "ops": "number"},
}, entry={"add": False, "remove": False})
ARRAY_ROWS = {
    "first.mode": {"paths": ["vals[0].mode"], "conv": "enum", "values": {"set": "Set", "none": "None"}, "read": "now", "backend": "live"},
    "first.weight": {"paths": ["vals[0].value"], "conv": "float", "read": "now", "backend": "live"},
    "top": {"paths": ["top"], "conv": "float", "read": "now", "backend": "live"},
}
ARRAY_ENTRIES = {"kind": "arrays", "sources": [
    {"resourceType": "keen::Collection", "array": "tables", "id": "id", "unnamed": "labels_%08x"},
    {"resourceType": "keen::Scene", "array": "tables", "usedBy": {"array": "chests", "index": "tableIndex", "id": "nodeId"},
     "unnamed": "world_%.8s_%08x"}]}


class Tree:
    def __init__(self, rows=None, schema=None, entries=None):
        self.root = Path(tempfile.mkdtemp(prefix="regmap-check-"))
        (self.root / "schema" / "registry").mkdir(parents=True)
        name = (schema or SCHEMA)["registry"]
        (self.root / "schema" / "registry" / f"{name}.json").write_text(json.dumps(schema or SCHEMA))
        sys.path.insert(0, str(HERE.parent))
        import registrygen
        registrygen.update_lock(self.root)
        (self.root / "regmap" / "common").mkdir(parents=True)
        (self.root / "regmap" / "common" / f"{name}.json").write_text(json.dumps({
            "regmap": 1, "registry": name, "entries": entries or {"kind": "resource", "resourceType": "keen::Thing", "name": "debugName"},
            "rows": ROWS if rows is None else rows}))

    def close(self):
        shutil.rmtree(self.root, ignore_errors=True)


class Checks(unittest.TestCase):
    def run_check(self, rows=None, schema=None, types=TYPES, entries=None):
        t = Tree(rows, schema, entries)
        try:
            return rc.check(t.root, rc.TypeDb.from_refl(types))
        finally:
            t.close()

    def test_a_path_may_index_a_static_array(self):
        r = self.run_check(ARRAY_ROWS, ARRAY_SCHEMA, ARRAY_TYPES, ARRAY_ENTRIES)
        self.assertEqual(r.errors, [])
        rows = copy.deepcopy(ARRAY_ROWS)
        rows["first.weight"]["paths"] = ["vals[2].value"]  # two elements only
        errs = self.run_check(rows, ARRAY_SCHEMA, ARRAY_TYPES, ARRAY_ENTRIES).errors
        self.assertTrue(any("tables.first.weight" in e and "2 elements" in e for e in errs), errs)
        rows["first.weight"]["paths"] = ["top[0]"]  # not an array (the merged path grammar: an index takes a static or blob array)
        errs = self.run_check(rows, ARRAY_SCHEMA, ARRAY_TYPES, ARRAY_ENTRIES).errors
        self.assertTrue(any("top is not a list" in e for e in errs), errs)

    def test_kind_arrays_resolves_every_row_on_every_source(self):
        r = self.run_check(ARRAY_ROWS, ARRAY_SCHEMA, ARRAY_TYPES, ARRAY_ENTRIES)
        self.assertEqual(r.errors, [])
        self.assertEqual(r.resolved, len(ARRAY_ROWS))
        self.assertEqual(set(r.rows.values()), {"ok"})
        self.assertIn("keen::IdTable", r.layouts)
        self.assertIn("keen::Table", r.layouts)
        # a member only one source's element has: the row is refused (unmapped), with the error
        rows = copy.deepcopy(ARRAY_ROWS)
        rows["top"]["paths"] = ["id"]
        r = self.run_check(rows, ARRAY_SCHEMA, ARRAY_TYPES, ARRAY_ENTRIES)
        self.assertEqual(r.rows["tables.top"], "unmapped")
        self.assertTrue(any("keen::Table has no member id" in e for e in r.errors), r.errors)
        # a source whose array or id is missing
        bad = copy.deepcopy(ARRAY_ENTRIES)
        bad["sources"][1]["array"] = "nope"
        r = self.run_check(ARRAY_ROWS, ARRAY_SCHEMA, ARRAY_TYPES, bad)
        self.assertTrue(any("entries.sources[1].array" in e for e in r.errors), r.errors)
        self.assertEqual(set(r.rows.values()), {"unmapped"})
        bad = copy.deepcopy(ARRAY_ENTRIES)
        bad["sources"][0]["id"] = "nope"
        r = self.run_check(ARRAY_ROWS, ARRAY_SCHEMA, ARRAY_TYPES, bad)
        self.assertTrue(any("entries.sources[0].id" in e for e in r.errors), r.errors)
        # a source without an id member is named by what uses it (usedBy), never by its index (a game update moves an index)
        bad = copy.deepcopy(ARRAY_ENTRIES)
        del bad["sources"][1]["usedBy"]
        bad["sources"][1]["unnamed"] = "world_%.8s_%u"
        r = self.run_check(ARRAY_ROWS, ARRAY_SCHEMA, ARRAY_TYPES, bad)
        self.assertTrue(any("entries.sources[1] names its elements by their id member or by usedBy" in e for e in r.errors), r.errors)
        self.assertTrue(any("an index is no stable name" in e for e in r.errors), r.errors)
        for member in ("array", "index", "id"):
            bad = copy.deepcopy(ARRAY_ENTRIES)
            bad["sources"][1]["usedBy"][member] = "nope"
            r = self.run_check(ARRAY_ROWS, ARRAY_SCHEMA, ARRAY_TYPES, bad)
            self.assertTrue(any(f"entries.sources[1].usedBy.{member} nope" in e for e in r.errors), (member, r.errors))
        # a source type the type source does not have is counted absent
        r = self.run_check(ARRAY_ROWS, ARRAY_SCHEMA, TYPES, ARRAY_ENTRIES)
        self.assertEqual(sorted(r.absent), ["keen::Collection", "keen::Scene"])

    def test_good_rows_pass(self):
        r = self.run_check()
        self.assertEqual(r.errors, [])
        self.assertEqual(r.resolved, len(ROWS))

    def test_only_a_registry_without_fields_needs_no_map(self):
        texts = {**SCHEMA, "fields": {}, "entry": {"add": False, "remove": False, "texts": ["name"]}, "raw": "refused"}
        for schema, missing in ((SCHEMA, True), (texts, False)):  # lore: texts alone, its source is declared in registry/regmap.cpp
            t = Tree(None, schema)
            try:
                (t.root / "regmap" / "common" / "things.json").unlink()
                errs = rc.check(t.root, rc.TypeDb.from_refl(TYPES)).errors
                self.assertEqual("things: no regmap/common/things.json" in errs, missing, errs)
            finally:
                t.close()

    def test_missing_member(self):
        rows = copy.deepcopy(ROWS)
        rows["size"]["paths"] = ["sizes"]
        errs = self.run_check(rows).errors
        self.assertTrue(any("things.size" in e and "sizes" in e for e in errs), errs)

    def test_kind_mismatch(self):
        rows = copy.deepcopy(ROWS)
        rows["on"]["paths"] = ["size"]
        self.assertTrue(any("things.on" in e and "bool" in e for e in self.run_check(rows).errors))
        rows = copy.deepcopy(ROWS)
        rows["time"]["paths"] = ["size"]
        self.assertTrue(any("things.time" in e for e in self.run_check(rows).errors))

    def test_range_must_fit_the_storage(self):
        s = copy.deepcopy(SCHEMA)
        s["fields"]["size"]["max"] = 70000
        errs = self.run_check(schema=s).errors
        self.assertTrue(any("things.size" in e and "65535" in e for e in errs), errs)

    def test_enum_names_must_exist(self):
        rows = copy.deepcopy(ROWS)
        rows["color"]["values"]["rare"] = "Mythic"
        self.assertTrue(any("things.color" in e and "Mythic" in e for e in self.run_check(rows).errors))
        rows = copy.deepcopy(ROWS)
        del rows["mask"]["values"]["rare"]
        self.assertTrue(any("things.mask" in e and "rare" in e for e in self.run_check(rows).errors))

    # dev.32 TAME review: a bool that is one bit of a bitmask (creatures.tameable: Wildlife.enabledFeatures' Tameable)
    def test_a_tool_wear_row_is_kilns_value_of_the_items_registry(self):
        """G11b (items.toolWear): conv toolWear names no game member (kiln.items' per-use debit holds the value): a whole number of
        the items registry, live; a path, another back-end, another registry or another type fails."""
        items = dict(SCHEMA, registry="items", fields={"size": SCHEMA["fields"]["size"],
                                                        "wear": {"type": "int", "min": 0, "max": 32767, "applies": "now", "ops": "number"}})
        rows = {"size": ROWS["size"], "wear": {"conv": "toolWear", "read": "now", "backend": "live"}}
        r = self.run_check(rows, items)
        self.assertEqual(r.errors, [])
        self.assertEqual(r.rows["items.wear"], "ok")
        for bad in ({"paths": ["size"]}, {"backend": "none"}):
            e = self.run_check(dict(rows, wear=dict(rows["wear"], **bad)), items).errors
            self.assertTrue(any("items.wear" in x and "toolWear" in x for x in e), e)
        e = self.run_check(rows, dict(items, registry="things")).errors  # another registry
        self.assertTrue(any("things.wear" in x and "toolWear" in x for x in e), e)
        fl = dict(items, fields=dict(items["fields"], wear={"type": "float", "min": 0, "max": 1, "applies": "now", "ops": "number"}))
        e = self.run_check(rows, fl).errors  # a whole number
        self.assertTrue(any("items.wear" in x and "toolWear" in x for x in e), e)

    def test_a_number_range_ref_names_an_entry_by_a_number_read_only(self):
        """EMBER Q1a (items.placedMaterial / placedTerrain): a ref row whose one path is a whole number, not a reference
        ("numRange": [lo, hi]: a number in it names the entry whose 32-bit id is the number minus lo); read-only, an integer
        member, lo <= hi; anything else fails."""
        s = copy.deepcopy(SCHEMA)
        s["fields"]["placed"] = {"type": "ref", "registry": "things", "readOnly": True, "optional": True, "applies": "now"}
        rows = copy.deepcopy(ROWS)
        rows["placed"] = {"paths": ["size"], "conv": "ref", "numRange": [128, 255], "read": "now", "backend": "none"}
        self.assertEqual(self.run_check(rows, s).errors, [])
        for bad, word in (({"paths": ["ref"]}, "integer"), ({"backend": "live"}, "read-only"), ({"paths": ["id", "ref"]}, "one path"),
                          ({"numRange": [5, 1]}, "numRange"), ({"numRange": [0]}, "numRange"), ({"numRange": [-1, 3]}, "numRange")):
            e = self.run_check(dict(rows, placed=dict(rows["placed"], **bad)), s).errors
            self.assertTrue(any("things.placed" in x and word in x for x in e), (bad, e))
        e = self.run_check(dict(rows, size=dict(rows["size"], numRange=[0, 9])), s).errors  # a ref row's only
        self.assertTrue(any("things.size" in x and "numRange" in x for x in e), e)

    def test_a_flag_row_is_one_named_bit_of_a_bitmask_read_only(self):
        s = copy.deepcopy(SCHEMA)
        s["fields"]["rare"] = {"type": "bool", "readOnly": True, "applies": "now"}
        rows = copy.deepcopy(ROWS)
        rows["rare"] = {"paths": ["mask"], "conv": "flag", "values": {"rare": "Rare"}, "read": "now", "backend": "none"}
        self.assertEqual(self.run_check(rows, s).errors, [])
        bad = copy.deepcopy(rows)
        bad["rare"]["values"] = {"rare": "Mythic"}           # a bit the bitmask's enum does not have
        self.assertTrue(any("things.rare" in e and "Mythic" in e for e in self.run_check(bad, s).errors))
        bad = copy.deepcopy(rows)
        bad["rare"]["values"] = {"rare": "Rare", "common": "Common"}   # one bit, one name
        self.assertTrue(any("things.rare" in e and "one" in e for e in self.run_check(bad, s).errors))
        bad = copy.deepcopy(rows)
        bad["rare"]["paths"] = ["on"]                         # not a bitmask
        self.assertTrue(any("things.rare" in e and "bitmask" in e for e in self.run_check(bad, s).errors))
        live, ws = copy.deepcopy(rows), copy.deepcopy(s)
        live["rare"]["backend"] = "live"                      # dev.32 round 3 (G7): one bit written live (bind_flag)
        ws["fields"]["rare"] = {"type": "bool", "ops": "set", "applies": "now"}
        self.assertEqual(self.run_check(live, ws).errors, [])
        bad = copy.deepcopy(rows)
        bad["rare"]["backend"] = "boot"                       # no boot writer of one bit
        self.assertTrue(any("things.rare" in e for e in self.run_check(bad, s).errors))

    # dev.32 round 2 (buffs.tick.interval): an impactConfig value whose config id depends on the entry's Impact program
    def test_a_program_config_row_maps_each_program_to_its_config_id(self):
        types = {"types": [dict(t, fields=t["fields"] + [{"name": "configs", "type": "keen::impact::Configurations", "offset": 40}])
                           if t["name"] == "keen::Thing" else t for t in TYPES["types"]] +
                 [T("keen::impact::Configurations", 18, 16, fields=[("simple", "keen::uint32", 0)])]}
        s = copy.deepcopy(SCHEMA)
        s["fields"]["tick"] = {"type": "time", "min": 0, "max": 9, "applies": "now", "ops": "number"}
        rows = copy.deepcopy(ROWS)
        rows["tick"] = {"paths": ["configs", "ref"], "conv": "impactConfig", "config": "program", "read": "now", "backend": "live",
                        "programs": {"51a10f44-8a11-46e4-90a1-ff5abd0b8b9b": "0x765574f2"}}
        self.assertEqual(self.run_check(rows, s, types).errors, [])
        for bad_progs, word in (({}, "maps each program"), (None, "maps each program"),
                                ({"51A10F44-8A11-46E4-90A1-FF5ABD0B8B9B": "0x765574f2"}, "lower case"),
                                ({"51a10f44-8a11-46e4-90a1-ff5abd0b8b9b": "WaitTime"}, "config id")):
            bad = copy.deepcopy(rows)
            if bad_progs is None:
                del bad["tick"]["programs"]
            else:
                bad["tick"]["programs"] = bad_progs
            errs = self.run_check(bad, s, types).errors
            self.assertTrue(any("things.tick" in e and word in e for e in errs), (bad_progs, errs))
        bad = copy.deepcopy(rows)
        bad["tick"]["paths"] = ["configs", "size"]  # the program is a reference, never a number
        self.assertTrue(any("things.tick" in e and "program" in e for e in self.run_check(bad, s, types).errors))
        bad = copy.deepcopy(rows)
        bad["tick"]["config"] = "0x765574f2"  # programs only with the program form
        self.assertTrue(any("things.tick" in e and "programs is for" in e for e in self.run_check(bad, s, types).errors))

    # TM2 (review of R2c): with an exe, each program a "program" row lists is read from the game's data beside it (the .kfc): its
    # code must hold a Time variable bound to the mapped config id, or a game update that changed a listed program under the same
    # GUID would keep the row's old meaning unseen (the proof round-trips one program; the reflection diff never sees code)
    def test_with_an_exe_each_mapped_program_holds_its_time_variable(self):
        types = {"types": [dict(t, fields=t["fields"] + [{"name": "configs", "type": "keen::impact::Configurations", "offset": 40}])
                           if t["name"] == "keen::Thing" else t for t in TYPES["types"]] +
                 [T("keen::impact::Configurations", 18, 16, fields=[("simple", "keen::uint32", 0)])]}
        s = copy.deepcopy(SCHEMA)
        s["fields"]["tick"] = {"type": "time", "min": 0, "max": 9, "applies": "now", "ops": "number"}
        rows = copy.deepcopy(ROWS)
        g1, g2 = "51a10f44-8a11-46e4-90a1-ff5abd0b8b9b", "11dc1506-843b-4034-8d54-6a17dfc9682a"
        rows["tick"] = {"paths": ["configs", "ref"], "conv": "impactConfig", "config": "program", "read": "now", "backend": "live",
                        "programs": {g1: "0x765574f2", g2: "0xe21b4b72"}}
        T_TIME, T_FLOAT = rc.IMPACT_TIME_TYPE, 0xe89f7410

        def check(programs):
            tree = Tree(rows, s)
            try:
                db = rc.TypeDb.from_refl(types)
                db.programs = programs  # the exe's program data: guid -> [(configId, variable type)], None: not in this build's data
                return rc.check(tree.root, db).errors
            finally:
                tree.close()
        good = {g1: [(0, T_FLOAT), (0x765574f2, T_TIME)], g2: [(0xe21b4b72, T_TIME)]}
        self.assertEqual(check(lambda g: good.get(g)), [])
        for name, progs, word in (
                ("a program gone", {g1: good[g1]}, "not in this build's data"),
                ("the config bound to a float", {g1: [(0x765574f2, T_FLOAT)], g2: good[g2]}, "no time value bound to 0x765574f2"),
                ("the config unbound", {g1: [(0x11111111, T_TIME)], g2: good[g2]}, "no time value bound to 0x765574f2")):
            errs = check(lambda g, p=progs: p.get(g))
            self.assertTrue(any("things.tick" in e and word in e for e in errs), (name, errs))
        # an exe whose game data cannot be read (no .kfc beside it) cannot vouch for the programs
        errs = check(rc.NO_PROGRAM_DATA)
        self.assertTrue(any("things.tick" in e and ".kfc" in e for e in errs), errs)
        # without an exe (the committed sigdb types) there is no program data and nothing to check
        self.assertEqual(self.run_check(rows, s, types).errors, [])

    # dev.32 J1c (items.gem.*): an impactConfig row names its config (a Kiln name, shown, program or 0x and 8 hex digits), and on a
    # build's reflection every config kind the producer and kilnctl name (scaled ones included) must hold its value in the
    # storage its kind says (a scaled whole-number config whose value became a float is another kind: its exactness rule)
    def test_config_rows_name_their_config_and_the_kinds_hold_their_storage(self):
        def kinds(scaled_value="keen::sint32"):
            return {"types": [dict(t, fields=t["fields"] + [{"name": "configs", "type": "keen::impact::Configurations", "offset": 40}])
                              if t["name"] == "keen::Thing" else t for t in TYPES["types"]] + [
                T("keen::sint32", 7, 4),
                T("keen::impact::Configurations", 18, 16, fields=[("simple", "keen::uint32", 0), ("scaled", "keen::uint32", 8)]),
                T("keen::impact::ImpactConfig", 18, 64, fields=[("configId", "keen::uint32", 48)]),
                T("keen::impact::Sint32ImpactConfig", 18, 72, inner="keen::impact::ImpactConfig", fields=[("value", "keen::sint32", 64)]),
                T("keen::impact::ScaledSint32ImpactConfig", 18, 96, inner="keen::impact::ImpactConfig",
                  fields=[("scaleFactor", "keen::float32", 64), ("value", scaled_value, 88)]),
                T("keen::impact::ScaledTimeImpactConfig", 18, 96, inner="keen::impact::ImpactConfig",
                  fields=[("scaleFactor", "keen::float32", 64), ("value", "keen::Time", 88)])]}
        s = copy.deepcopy(SCHEMA)
        s["fields"]["damage"] = {"type": "float", "min": 0, "max": 9, "applies": "now", "ops": "number"}
        rows = copy.deepcopy(ROWS)
        rows["damage"] = {"paths": ["configs"], "conv": "impactConfig", "config": "0x5e34f09b", "read": "now", "backend": "live"}
        self.assertEqual(self.run_check(rows, s, kinds()).errors, [])
        for name in ("ManaCost", "StaminaCost", "shown"):
            ok = copy.deepcopy(rows)
            ok["damage"]["config"] = name
            self.assertEqual(self.run_check(ok, s, kinds()).errors, [], name)
        for bad_config in ("0x5E34F09B", "Scaled_Damage_Cut", "0x5e34f09", "", None):
            bad = copy.deepcopy(rows)
            if bad_config is None:
                del bad["damage"]["config"]
            else:
                bad["damage"]["config"] = bad_config
            errs = self.run_check(bad, s, kinds()).errors
            self.assertTrue(any("things.damage" in e and "names its config" in e for e in errs), (bad_config, errs))
        # a scaled whole-number kind's value retyped to a float on this build: the kind's storage is not its own
        errs = self.run_check(rows, s, kinds("keen::float32")).errors
        self.assertTrue(any("things.damage" in e and "ScaledSint32ImpactConfig" in e and "scaledSint32" in e for e in errs), errs)
        # a kind's type the build lacks (ScaledFloat, Uint32 here) is none of the row's business; the table covers every kind
        self.assertEqual({k for k, _, _ in rc.CONFIG_KINDS} >= {"sint32", "float", "time", "scaledSint32", "scaledFloat", "scaledTime"}, True)
        # TM2 (R3c's skills.amountPerLevel on J1c's check): "0x<id>.<member>" names a member of the config (a scaled config's
        # growth, scaleFactor): its kind is the member's own storage, which every scaled kind's type the build has must hold as a
        # number; a member no scaled type has, or one stored otherwise, is refused
        member = copy.deepcopy(rows)
        member["damage"]["config"] = "0x5e34f09b.scaleFactor"
        self.assertEqual(self.run_check(member, s, kinds()).errors, [])
        for bad_member in ("0x5e34f09b.nope", "0x5e34f09b.value.x", "0x5e34f09b.", "0x5E34F09B.scaleFactor"):
            bad = copy.deepcopy(rows)
            bad["damage"]["config"] = bad_member
            errs = self.run_check(bad, s, kinds()).errors
            self.assertTrue(any("things.damage" in e for e in errs), (bad_member, errs))
        self.assertEqual(rc.config_member("0x5e34f09b.scaleFactor"), ("0x5e34f09b", "scaleFactor"))
        self.assertEqual(rc.config_member("0x5e34f09b"), ("0x5e34f09b", None))
    # review of dev.32 round 2 (impacts.pushBack): an impactConfig row of an enum field maps each of the schema's values to the
    # game's name, as an enum row does (the binder writes a Kiln value only through the row's values; one the row lacks would be
    # refused at every edit, a row without values would read no entry and refuse every edit); a number config has no values
    def test_an_enum_impact_config_row_maps_every_schema_value(self):
        types = {"types": [dict(t, fields=t["fields"] + [{"name": "configs", "type": "keen::impact::Configurations", "offset": 40}])
                           if t["name"] == "keen::Thing" else t for t in TYPES["types"]] +
                 [T("keen::impact::Configurations", 18, 16, fields=[("simple", "keen::uint32", 0)])]}
        s = copy.deepcopy(SCHEMA)
        s["fields"]["push"] = {"type": "enum", "values": ["none", "big"], "applies": "now", "ops": "set"}
        s["fields"]["amount"] = {"type": "float", "min": 0, "max": 9, "applies": "now", "ops": "number"}
        rows = copy.deepcopy(ROWS)
        rows["push"] = {"paths": ["configs"], "conv": "impactConfig", "config": "0xe5254945", "values": {"none": "None", "big": "Big"},
                        "read": "now", "backend": "live"}
        rows["amount"] = {"paths": ["configs"], "conv": "impactConfig", "config": "0x765574f2", "read": "now", "backend": "live"}
        self.assertEqual(self.run_check(rows, s, types).errors, [])
        for change, word in ((lambda r: r["push"]["values"].pop("big"), "the schema's value big has no game name"),
                             (lambda r: r["push"].pop("values"), "the schema's value none has no game name"),
                             (lambda r: r["push"]["values"].update(huge="Huge"), "huge is not a value of the schema's field"),
                             (lambda r: r["amount"].update(values={"big": "Big"}), "values are for an impactConfig row of an enum field")):
            bad = copy.deepcopy(rows)
            change(bad)
            errs = self.run_check(bad, s, types).errors
            self.assertTrue(any(word in e for e in errs), (word, errs))

    # dev.32 R2d: a raw map row (conv configMap, a raw-tier map field): every config of the entry by its id. Kiln proves its
    # mechanics per build; what a key means differs per program and is not proven, so the row says so ("meaning": "unproven",
    # with a reason in Kiln words), and only a raw-tier field's row may say it (a named field's meaning is always proven)
    MEANING = "what each config does differs per program; Kiln proves its read, write and revert, not its meaning"

    def config_map(self):
        types = {"types": [dict(t, fields=t["fields"] + [{"name": "configs", "type": "keen::impact::Configurations", "offset": 40}])
                           if t["name"] == "keen::Thing" else t for t in TYPES["types"]] +
                 [T("keen::impact::Configurations", 18, 16, fields=[("simple", "keen::uint32", 0)])]}
        s = copy.deepcopy(SCHEMA)
        s["fields"]["configs"] = {"type": "map", "keys": "configId", "tier": "raw", "applies": "now", "ops": "number"}
        rows = copy.deepcopy(ROWS)
        rows["configs"] = {"paths": ["configs"], "conv": "configMap", "read": "now", "backend": "live", "meaning": "unproven",
                           "meaningReason": self.MEANING}
        return types, s, rows

    def test_a_config_map_row_is_the_configurations_and_says_its_meaning_is_unproven(self):
        types, s, rows = self.config_map()
        self.assertEqual(self.run_check(rows, s, types).errors, [])
        for change, word in ((lambda r: r["configs"].update(paths=["size"]), "configurations"),
                             (lambda r: r["configs"].pop("meaning"), "meaning"),
                             (lambda r: r["configs"].update(meaning="proven"), "meaning"),
                             (lambda r: r["configs"].pop("meaningReason"), "meaningReason"),
                             (lambda r: r["configs"].update(meaningReason="keen::impact::Configurations differ"), "Kiln words"),
                             (lambda r: r["size"].update(meaning="unproven", meaningReason=self.MEANING), "meaning"),
                             (lambda r: r["configs"].update(conv="impactConfig", config="0x765574f2"), "configMap"),
                             (lambda r: r["size"].update(conv="configMap"), "configMap")):
            bad = copy.deepcopy(rows)
            change(bad)
            errs = self.run_check(bad, s, types).errors
            self.assertTrue(any(word in e for e in errs), (word, errs))

    # attr-gear: an item field's tooltip row (row, format, signed, rowBase), a tooltip row alone (conv tooltipRow), a field one value
    # with another (sameAs), Kiln's attack speed factor (conv actionSpeed); regmap.cpp load_common checks the same
    def item_rows(self):
        types = {"types": [dict(t, fields=t["fields"] + [{"name": "configs", "type": "keen::impact::Configurations", "offset": 40},
                                                         {"name": "uiValues", "type": "keen::BlobArray<keen::ImpactUiValue>", "offset": 56}])
                           if t["name"] == "keen::Thing" else t for t in TYPES["types"]] +
                 [T("keen::impact::Configurations", 18, 16, fields=[("simple", "keen::uint32", 0)]),
                  T("keen::ImpactUiValue", 18, 16, fields=[("locaId", "keen::uint32", 0), ("valueFormat", "keen::uint8", 4), ("value", "keen::uint32", 8)]),
                  T("keen::BlobArray<keen::ImpactUiValue>", 24, 8, inner="keen::ImpactUiValue")]}
        s = copy.deepcopy(SCHEMA)
        s["registry"] = "items"
        s["fields"]["other"]["registry"] = "items"
        for f in ("draw", "charge", "shown", "speed", "launch"):
            s["fields"][f] = {"type": "float", "min": 0, "max": 9, "applies": "now", "ops": "number"}
        s["fields"]["rows"]["of"]["fields"]["n"]["max"] = 9
        rows = copy.deepcopy(ROWS)
        rows["draw"] = {"paths": ["configs"], "conv": "impactConfig", "config": "0x579b2657", "read": "now", "backend": "live",
                        "row": "0x8d660f4a", "format": "Duration", "signed": False}
        rows["charge"] = dict(rows["draw"], row="0x5c76837c", sameAs="draw")
        rows["shown"] = {"paths": ["uiValues"], "conv": "tooltipRow", "read": "now", "backend": "live", "row": "0xce1adcb5", "format": "Duration"}
        rows["speed"] = {"conv": "actionSpeed", "read": "now", "backend": "live"}
        rows["launch"] = {"paths": ["size"], "conv": "float", "read": "now", "backend": "live", "row": "0x036b8596", "format": "Percentage", "rowBase": 75}
        return types, s, rows

    def test_item_rows_same_as_and_kiln_values(self):
        types, s, rows = self.item_rows()
        self.assertEqual(self.run_check(rows, s, types).errors, [])
        for change, word in ((lambda r: r["draw"].update(row="0xNOPE"), "row is the row's loca id"),
                             (lambda r: r["draw"].update(format="Percent"), "row is the row's loca id"),
                             (lambda r: r["draw"].update(signed="no"), "signed is true or false"),
                             (lambda r: r["launch"].update(rowBase=0), "rowBase is a number above 0"),
                             (lambda r: r["size"].update(row="0x036b8596", format="Normal"), "tooltip row"),
                             (lambda r: r["shown"].pop("row"), "a tooltipRow row names"),
                             (lambda r: r["shown"].update(paths=["size"]), "tooltip rows"),
                             (lambda r: r["charge"].update(sameAs="launch"), "sameAs names a row"),
                             (lambda r: r["charge"].update(sameAs="nothing"), "sameAs names a row"),
                             (lambda r: r["draw"].update(sameAs="charge"), "sameAs names a row"),
                             (lambda r: r["speed"].update(paths=["size"]), "Kiln's value of items")):
            bad = copy.deepcopy(rows)
            change(bad)
            errs = self.run_check(bad, s, types).errors
            self.assertTrue(any(word in e for e in errs), (word, errs))

        # dev.33.37: creatures.visibilityRange (conv visibilityRange) is Kiln-valued on creatures only (no paths, float, live)
        cs = copy.deepcopy(SCHEMA)
        cs["registry"] = "creatures"
        cs["fields"]["other"]["registry"] = "creatures"
        cs["fields"]["visibilityRange"] = {"type": "float", "min": 0, "max": 3.4028234663852886e+38, "applies": "now", "ops": "number"}
        crows = copy.deepcopy(ROWS)
        crows["visibilityRange"] = {"conv": "visibilityRange", "read": "now", "backend": "live"}
        self.assertEqual(self.run_check(crows, cs, types).errors, [])
        bad_vr = copy.deepcopy(crows)
        bad_vr["visibilityRange"]["paths"] = ["size"]
        self.assertTrue(any("Kiln's value of creatures" in e for e in self.run_check(bad_vr, cs, types).errors))
        s2 = copy.deepcopy(s)
        s2["registry"] = "things"  # a tooltip row is an item field's only
        s2["fields"]["other"]["registry"] = "things"
        errs = self.run_check(rows, s2, types).errors
        self.assertTrue(any("tooltip row" in e for e in errs), errs)

    def test_the_record_names_a_raw_rows_unproven_meaning(self):
        types, s, rows = self.config_map()
        t = Tree(rows, s)
        try:
            rec, _ = rc.record(t.root, rc.TypeDb.from_refl(dict(types, exe_sha256="ab" * 32)), "server", "1", "2")
            self.assertEqual(rec["rows"]["things.configs"], "ok")  # its mechanics are a mapping like any other
            self.assertEqual(rec["meaning"], {"things.configs": "unproven: " + self.MEANING})
        finally:
            t.close()

    def test_static_array_holds_max_items(self):
        s = copy.deepcopy(SCHEMA)
        s["fields"]["three"]["maxItems"] = 4
        self.assertTrue(any("things.three" in e and "3" in e for e in self.run_check(schema=s).errors))

    def test_list_elements_fit_their_storage(self):
        s = copy.deepcopy(SCHEMA)
        s["fields"]["three"]["of"]["max"] = 5000000000
        self.assertTrue(any("things.three" in e and "4294967295" in e for e in self.run_check(schema=s).errors))

    def test_routing(self):
        rows = copy.deepcopy(ROWS)
        rows["size"]["read"] = "restart"
        self.assertTrue(any("things.size" in e and "restart" in e for e in self.run_check(rows).errors))
        rows = copy.deepcopy(ROWS)
        rows["three"]["backend"] = "live"
        self.assertTrue(any("things.three" in e and "boot" in e for e in self.run_check(rows).errors))

    # P3x: the join's registry part (kiln.registry.boot, docs/kiln/network.md) holds a field exactly when its schema says
    # joinedClient "restart": a boot- or hook-routed row a joining client needs (clientNeeds). Either without the other is a
    # mismatch a player would meet as a join that always differs, or a difference no join ever sees.
    def test_the_join_part_and_joined_client_agree(self):
        joined = copy.deepcopy(SCHEMA)
        joined["fields"]["three"]["joinedClient"] = "restart"
        rows = copy.deepcopy(ROWS)
        rows["three"]["clientNeeds"] = True
        self.assertEqual([e for e in self.run_check(rows, joined).errors if "join" in e], [])
        self.assertTrue(any("things.three" in e and "joinedClient" in e for e in self.run_check(rows).errors),
                        "a client-needed boot row of a field whose schema does not say joinedClient restart")
        self.assertTrue(any("things.three" in e and "clientNeeds" in e for e in self.run_check(schema=joined).errors),
                        "joinedClient restart over a boot row no client needs")
        live = copy.deepcopy(SCHEMA)
        live["fields"]["size"]["joinedClient"] = "restart"
        self.assertTrue(any("things.size" in e and "join" in e for e in self.run_check(schema=live).errors),
                        "joinedClient restart over a live row")

    def test_client_local_boot_keeps_client_needs_without_joining(self):
        schema, rows = copy.deepcopy(SCHEMA), copy.deepcopy(ROWS)
        schema["fields"]["three"].update(side="client", joinedClient="localOnly")
        rows["three"]["clientNeeds"] = True
        self.assertEqual(self.run_check(rows, schema).errors, [])
        schema["fields"]["three"].update(side="both", joinedClient="restart")
        self.assertEqual(self.run_check(rows, schema).errors, [])
        schema["fields"]["three"]["joinedClient"] = "unknown"
        self.assertTrue(any("joinedClient" in e for e in self.run_check(rows, schema).errors))

    def test_client_source_is_skipped_on_server_and_checked_on_client(self):
        entries = {"kind": "resource", "resourceType": "keen::ClientOnly", "side": "client"}
        t = Tree(entries=entries)
        try:
            server = rc.TypeDb.from_refl(dict(TYPES, side="server"))
            result = rc.check(t.root, server)
            self.assertEqual((result.errors, result.absent, result.rows, result.resolved), ([], [], {}, 0))
            rec, _ = rc.record(t.root, server, "server", "test", "test")
            self.assertTrue(rec["verified"])
            self.assertEqual(rec["rows"], {})
            client = rc.TypeDb.from_refl(dict(TYPES, side="client"))
            self.assertEqual(rc.check(t.root, client).absent, ["keen::ClientOnly"])
            client.by_name["keen::ClientOnly"] = dict(client.by_name["keen::Thing"], name="keen::ClientOnly")
            checked = rc.check(t.root, client)
            self.assertEqual(checked.errors, [])
            self.assertEqual(checked.resolved, len(ROWS))
            client.by_name["keen::ClientOnly"]["fields"] = []
            self.assertTrue(any("has no member" in e for e in rc.check(t.root, client).errors))
        finally:
            t.close()

    def test_client_field_on_shared_source_is_not_resolved_on_server(self):
        schema = copy.deepcopy(SCHEMA)
        schema["fields"] = {"on": dict(schema["fields"]["on"], side="client", joinedClient="localOnly")}
        rows = {"on": dict(ROWS["on"], paths=["missingClientMember"])}
        t = Tree(rows, schema)
        try:
            server = rc.TypeDb.from_refl(dict(TYPES, side="server"))
            result = rc.check(t.root, server)
            self.assertEqual((result.errors, result.absent, result.rows, result.layouts), ([], [], {}, {}))
            client = rc.TypeDb.from_refl(dict(TYPES, side="client"))
            self.assertTrue(any("missingClientMember" in e for e in rc.check(t.root, client).errors))
        finally:
            t.close()

    def test_absent_client_root_does_not_invalidate_shared_server_record(self):
        t = Tree()
        try:
            schema = copy.deepcopy(SCHEMA)
            schema.update(registry="looks", side="client")
            schema["fields"] = {"on": dict(SCHEMA["fields"]["on"], joinedClient="localOnly")}
            (t.root / "schema/registry/looks.json").write_text(json.dumps(schema))
            (t.root / "regmap/common/looks.json").write_text(json.dumps({
                "regmap": 1, "registry": "looks", "entries": {"kind": "resource", "resourceType": "keen::ClientOnly", "side": "client"},
                "rows": {"on": ROWS["on"]}}))
            rec, _ = rc.record(t.root, rc.TypeDb.from_refl(TYPES), "server", "test", "test")
            self.assertTrue(rec["verified"])
            self.assertEqual(rec["rows"], {"things." + p: "ok" for p in ROWS})
        finally:
            t.close()

    def test_mixed_shared_source_checks_only_applicable_fields(self):
        schema = copy.deepcopy(SCHEMA)
        schema["fields"] = {p: schema["fields"][p] for p in ("size", "on")}
        schema["fields"]["on"].update(side="client", joinedClient="localOnly")
        rows = {"size": ROWS["size"], "on": dict(ROWS["on"], paths=["clientOnlyMember"])}
        t = Tree(rows, schema)
        try:
            server = rc.TypeDb.from_refl(dict(TYPES, side="server"))
            result = rc.check(t.root, server)
            self.assertEqual((result.errors, result.absent, result.rows), ([], [], {"things.size": "ok"}))
            client = rc.TypeDb.from_refl(dict(TYPES, side="client"))
            self.assertTrue(any("clientOnlyMember" in e for e in rc.check(t.root, client).errors))
        finally:
            t.close()

    def test_dump_type_db_retains_its_side(self):
        dump = {"schema": 2, "side": "server", "types": []}
        self.assertEqual(rc.TypeDb.from_dump(dump).side, "server")

    def test_array_sources_are_filtered_by_side(self):
        entries = copy.deepcopy(ARRAY_ENTRIES)
        entries["sources"][1].update(side="client", resourceType="keen::MissingClientScene")
        t = Tree(ARRAY_ROWS, ARRAY_SCHEMA, entries)
        try:
            server = rc.TypeDb.from_refl(dict(ARRAY_TYPES, side="server"))
            result = rc.check(t.root, server)
            self.assertEqual((result.errors, result.absent), ([], []))
            self.assertEqual(set(result.rows.values()), {"ok"})
            client = rc.TypeDb.from_refl(dict(ARRAY_TYPES, side="client"))
            self.assertEqual(rc.check(t.root, client).absent, ["keen::MissingClientScene"])
        finally:
            t.close()

    def test_source_side_and_field_side_must_be_valid_and_overlap(self):
        bad = self.run_check(entries={"kind": "resource", "resourceType": "keen::Thing", "side": "moon"})
        self.assertTrue(any("entries.side" in e for e in bad.errors), bad.errors)
        schema = copy.deepcopy(SCHEMA)
        schema["fields"]["size"].update(side="server", joinedClient="serverOnly")
        bad = self.run_check(schema=schema, entries={"kind": "resource", "resourceType": "keen::Thing", "side": "client"})
        self.assertTrue(any("things.size" in e and "source" in e and "side" in e for e in bad.errors), bad.errors)

    def test_untraced_read_time_ships_the_cautious_applies(self):
        rows = copy.deepcopy(ROWS)
        rows["color"].update({"read": "unknown", "state": "unproven", "reason": "when the game reads the color is not traced"})
        self.assertTrue(any("things.color" in e and "cautious" in e for e in self.run_check(rows).errors))

    def test_reasons_in_kiln_words(self):
        rows = copy.deepcopy(ROWS)
        rows["on"].update({"read": "now", "state": "unproven", "reason": "the reader of mask is not traced"})
        self.assertEqual(self.run_check(rows).errors, [])
        schema = copy.deepcopy(SCHEMA)
        rows["three"]["paths"] = ["threeValues"]
        rows["on"]["reason"] = "the reader of threeValues is not traced"
        TYPES2 = copy.deepcopy(TYPES)
        TYPES2["types"][-1]["fields"].append({"name": "threeValues", "type": "keen::StaticArray<keen::uint32,3>", "offset": 36})
        errs = self.run_check(rows, schema, TYPES2).errors
        self.assertTrue(any("things.on" in e and "threeValues" in e for e in errs), errs)

    def test_record_carries_and_computes_aliases(self):
        t = Tree()
        try:
            db = rc.TypeDb.from_refl(dict(TYPES, exe_sha256="ab" * 32))
            G1, G2 = "10000000-0000-0000-0000-000000000001", "20000000-0000-0000-0000-000000000002"
            maps = t.root / "regmap" / "common"
            d = json.loads((maps / "things.json").read_text())
            d["entries"]["unnamed"] = "thing_%08x"
            (maps / "things.json").write_text(json.dumps(d))
            # the tool takes its registries in load order; a test registry rides as "items"
            (maps / "things.json").rename(maps / "items.json")
            d["registry"] = "items"
            (maps / "items.json").write_text(json.dumps(d))
            e1 = {"registries": {"items": [{"guid": G1, "name": "Sword", "id": 1}, {"guid": G2, "name": "Sword", "id": 2}]}}
            rec1, table1 = rc.record(t.root, db, "server", "1", "", e1, None, None)
            self.assertEqual(rec1["aliases"]["renames"], [{"registry": "items", "guid": G1, "id": "game:sword"}])
            self.assertEqual(rec1["aliases"]["suffixes"], [{"registry": "items", "guid": G2, "id": "game:sword~20000000"}])
            e2 = {"registries": {"items": [{"guid": G2, "name": "Sword", "id": 2}]}}
            rec2, table2 = rc.record(t.root, db, "server", "2", "", e2, rec1, table1)
            self.assertEqual(rec2["aliases"]["removals"], [{"registry": "items", "id": "game:sword", "removedIn": "2"}])
            self.assertEqual(table2, {"items": {G2: "game:sword~20000000"}})
            rec3, _ = rc.record(t.root, db, "server", "3", "", None, rec2, None)      # no entries: carried as they are
            self.assertEqual(rec3["aliases"], rec2["aliases"])
        finally:
            t.close()

    def test_record_pins_template_names_outside_the_grammar(self):
        # templates have no regmap file of their own (the model's builtin source names them); their pins ride in the record
        t = Tree()
        try:
            db = rc.TypeDb.from_refl(dict(TYPES, exe_sha256="ab" * 32))
            G = "9a0ade54-4473-4eca-9fd4-e2b01051f2e0"
            e = {"registries": {"templates": [{"guid": G, "name": "VFX_Ball flower_deflected", "id": 0},
                                              {"guid": "11111111-0000-0000-0000-000000000001", "name": "Plain", "id": 0}]}}
            rec, table = rc.record(t.root, db, "server", "1", "", e, None, None)
            self.assertIn({"registry": "templates", "guid": G, "id": "game:vfx_ball_flower_deflected"}, rec["aliases"]["renames"])
            self.assertEqual(len(rec["aliases"]["renames"]), 1)  # only the name outside the grammar: no full name list
            self.assertEqual(table["templates"][G], "game:vfx_ball_flower_deflected")
        finally:
            t.close()

    def test_the_run_time_id_table_is_read_as_the_previous_table(self):
        # review finding 4: kiln.content's table ({"format", ..., "registries": {...}}) feeds --ids-in as the tool's own does
        G = "30000000-0000-0000-0000-000000000003"
        for wrap in (lambda tb: tb, lambda tb: {"format": 1, "side": "server", "exeSha256": "ab" * 32, "decoder": "x", "registries": tb}):
            t = Tree()
            try:
                db = rc.TypeDb.from_refl(dict(TYPES, exe_sha256="ab" * 32))
                maps = t.root / "regmap" / "common"
                d = json.loads((maps / "things.json").read_text())
                d["registry"] = "items"
                (maps / "things.json").rename(maps / "items.json")
                (maps / "items.json").write_text(json.dumps(d))
                rec1, table1 = rc.record(t.root, db, "server", "1", "", {"registries": {"items": [{"guid": G, "name": "Axe", "id": 3}]}}, None, None)
                # build 2: the game renamed the entry's debug name; the previous build's table keeps its Kiln id
                _, table2 = rc.record(t.root, db, "server", "2", "", {"registries": {"items": [{"guid": G, "name": "Axe_Renamed", "id": 3}]}}, rec1, wrap(table1))
                self.assertEqual(table2["items"][G], "game:axe")
            finally:
                t.close()

    def test_a_position_needs_a_signed_64_bit_member(self):
        # dev.32 (world.noBuildZones): a world position's axis is a signed 64-bit 32.32 fixed-point number of metres
        types = copy.deepcopy(TYPES)
        thing = next(t for t in types["types"] if t["name"] == "keen::Thing")
        thing["fields"].append({"name": "x", "type": "keen::sint64", "offset": 56})
        s = copy.deepcopy(SCHEMA)
        s["fields"]["px"] = {"type": "float", "unit": "m", "min": -100000, "max": 100000, "applies": "now", "ops": "number"}
        rows = copy.deepcopy(ROWS)
        rows["px"] = {"paths": ["x"], "conv": "position", "read": "now", "backend": "live"}
        self.assertEqual(self.run_check(rows, s, types).errors, [])
        rows["px"]["paths"] = ["size"]
        errs = self.run_check(rows, s, types).errors
        self.assertTrue(any("things.px" in e and "signed 64-bit" in e for e in errs), errs)

    def test_resize_is_for_a_list_row_of_the_boot_back_end(self):
        # dev.32 review: the native loader (regmap.cpp load_common) refuses "resize" anywhere but on a list row of the boot
        # back-end, and not as true/false; tools/check.sh must fail the same rows before a build turns them off
        rows = copy.deepcopy(ROWS)
        rows["three"]["resize"] = True
        self.assertEqual(self.run_check(rows).errors, [])
        for field, value in (("size", True), ("rows", True), ("three", "yes")):
            bad = copy.deepcopy(ROWS)
            bad[field]["resize"] = value
            errs = self.run_check(bad).errors
            self.assertTrue(any(f"things.{field}" in e and "resize" in e for e in errs), (field, value, errs))

    def test_hooks_honor_overlay_removals_and_qualification_values(self):
        with tempfile.TemporaryDirectory() as root:
            symbols = Path(root) / "sigdb/symbols"
            for side in ("server", "client"):
                (symbols / (side + ".d")).mkdir(parents=True)
            (symbols / "client.d/limits.json").write_text(json.dumps({"symbols": {"limits/GiftRange": {}}}))
            base = {"symbols": {"removed": {}, "create": {}}, "constants": {"count": {}},
                    "features": {"build.body_store_dynamic": {"symbols": ["create"], "constants": ["count"],
                                 "qualification": {"builds": [{"exe_sha256": "known", "constants": {"count": 2048}}]}}}}
            (symbols / "server.d/body-store.json").write_text(json.dumps(base))
            overlay = {"extends": "server.d/body-store.json", "remove": {"symbols": ["removed"]},
                       "features": {"build.body_store_display": {"qualification": {"builds": [{"exe_sha256": "known"}]}}}}
            (symbols / "client.d/body-store.json").write_text(json.dumps(overlay))
            count = 4096

            def resolve(_, doc):
                return ({s: {"ok": True} for s in doc.get("symbols", {})},
                        {c: {"ok": True, "value": count} for c in doc.get("constants", {})},
                        {f: True for f in doc.get("features", {})})

            def names(sha="known"):
                db = rc.TypeDb([], sha, "client")
                db.exe_path = "fixture.exe"
                return db.hook_names(root)

            with mock.patch.dict(sys.modules, peimg=mock.Mock(), sigdb_check=mock.Mock(Resolver=lambda i, d: mock.Mock(run=lambda: resolve(i, d)))):
                self.assertEqual(names(), {"limits/GiftRange"})
                count = 2048
                self.assertEqual(names(), {"limits/GiftRange", "create", "count"})
                self.assertEqual(names("older"), {"limits/GiftRange"})
                overlay["features"].clear()
                (symbols / "client.d/body-store.json").write_text(json.dumps(overlay))
                self.assertEqual(names(), {"limits/GiftRange"})

    def test_a_hooks_registry_names_kilns_hook_values(self):
        # dev.32 (limits): no resource; each row names one of Kiln's hook values; restart fields through the hook back-end
        s = copy.deepcopy(SCHEMA)
        s["registry"] = "caps"
        s["fields"] = {"most": {"type": "int", "min": 1, "max": 255, "applies": "restart", "ops": "number"},
                       "reach": {"type": "float", "min": 0, "max": 1000, "applies": "restart", "ops": "number"}}
        t = Path(tempfile.mkdtemp(prefix="regmap-hooks-"))
        try:
            (t / "schema" / "registry").mkdir(parents=True)
            (t / "schema" / "registry" / "caps.json").write_text(json.dumps(s))
            import registrygen
            registrygen.update_lock(t)
            (t / "regmap" / "common").mkdir(parents=True)

            def check(rows, entries=None):
                (t / "regmap" / "common" / "caps.json").write_text(json.dumps({
                    "regmap": 1, "registry": "caps", "entries": entries or {"kind": "hooks", "unnamed": "caps"}, "rows": rows}))
                return rc.check(t, rc.TypeDb.from_refl(TYPES))
            good = {"most": {"paths": ["altarCap"], "conv": "int", "read": "now", "backend": "hook"},
                    "reach": {"paths": ["giftRange"], "conv": "float", "read": "now", "backend": "hook"}}
            r = check(good)
            self.assertEqual(r.errors, [])
            self.assertEqual(r.absent, [])  # no root type to look for
            self.assertEqual(r.resolved, 2)
            bad = copy.deepcopy(good)
            bad["most"]["paths"] = ["altarLimit"]
            self.assertTrue(any("caps.most" in e and "hook values" in e for e in check(bad).errors))
            bad = copy.deepcopy(good)
            bad["reach"]["conv"] = "int"
            self.assertTrue(any("caps.reach" in e and "float" in e for e in check(bad).errors))
            bad = copy.deepcopy(good)
            bad["most"]["backend"] = "boot"
            self.assertTrue(any("caps.most" in e and "hook back-end" in e for e in check(bad).errors))
            r = check(good, {"kind": "hooks", "unnamed": "caps", "resourceType": "keen::Thing"})
            self.assertTrue(any("no resourceType" in e for e in r.errors), r.errors)
        finally:
            shutil.rmtree(t, ignore_errors=True)

    @unittest.skipUnless(Path("/mnt/Dongus/kiln-wave/sfi/out/binaries/server-26430253/enshrouded_server.exe").is_file(), "no pinned server exe")
    def test_hooks_rows_resolve_in_a_scratch_root(self):
        # kilnctl and the lab check a scratch root with only regmap/ and schema/: the hooks rows' sigdb names still resolve
        exe = "/mnt/Dongus/kiln-wave/sfi/out/binaries/server-26430253/enshrouded_server.exe"
        t = Path(tempfile.mkdtemp(prefix="regmap-scratch-"))
        try:
            shutil.copytree(REPO / "schema", t / "schema")
            (t / "regmap").mkdir()
            shutil.copytree(REPO / "regmap" / "common", t / "regmap" / "common")
            db = rc.TypeDb.from_refl({"types": [], "exe_sha256": "x"})
            db.exe_path, db.side = exe, "server"
            names = db.hook_names(t)
            self.assertTrue({"limits/AltarLimit", "limits/GiftRange", "limits/altars.cap", "limits/altars.table", "limits/altars.registry"} <= names, names)
        finally:
            shutil.rmtree(t, ignore_errors=True)

    def test_missing_rows_are_unmapped_not_errors(self):
        rows = copy.deepcopy(ROWS)
        del rows["on"]
        r = self.run_check(rows)
        self.assertEqual(r.errors, [])
        self.assertEqual(r.unmapped, ["things.on"])

    def test_types_not_in_the_dump_are_counted(self):
        r = self.run_check(types={"types": [t for t in TYPES["types"] if t["name"] != "keen::Thing"]})
        self.assertEqual(r.errors, [])
        self.assertEqual(r.resolved, 0)
        self.assertEqual(r.absent, ["keen::Thing"])

    def test_record_from_the_proof(self):
        t = Tree()
        try:
            db = rc.TypeDb.from_refl(dict(TYPES, exe_sha256="ab" * 32))
            rec, _ = rc.record(t.root, db, "server", "1", "2")
            self.assertTrue(rec["verified"])
            self.assertEqual(rec["layouts"], {"keen::Thing": "0xabcdef01"})
            self.assertEqual(rec["rows"]["things.size"], "ok")
            self.assertEqual(rec["aliases"], {"renames": [], "removals": [], "suffixes": []})
            rows = copy.deepcopy(ROWS)
            rows["size"]["paths"] = ["gone"]
            (t.root / "regmap" / "common" / "things.json").write_text(json.dumps({
                "regmap": 1, "registry": "things", "entries": {"kind": "resource", "resourceType": "keen::Thing"}, "rows": rows}))
            rec, _ = rc.record(t.root, db, "server", "1", "2")
            self.assertEqual(rec["rows"]["things.size"], "unmapped")
        finally:
            t.close()

    def test_sigdb_dump_shape(self):
        dump = {"schema": 2, "side": "server", "exe_sha256": "00" * 32, "components": [], "events": [], "types": [
            {"name": "Row", "qualifiedName": "keen::Row", "hash": "0x0", "kind": 18, "size": 8, "align": 4,
             "fields": [{"name": "n", "offset": 0, "type": "keen::uint32"}]},
            {"name": "uint32", "qualifiedName": "keen::uint32", "hash": "0x0", "kind": 6, "size": 4, "align": 4}]}
        db = rc.TypeDb.from_dump(dump)
        self.assertEqual(db.member_type("keen::Row", "n")["name"], "keen::uint32")


# dev.32 creatures: a template's paths start at a component by its type name, and an attribute's slot is an index
TEMPLATE_TYPES = {"types": TYPES["types"] + [
    T("keen::StaticArray<keen::uint32,2>", 19, 8, inner="keen::uint32", count=2),
    T("keen::ecs::Component", 18, 0, fields=[]),
    T("keen::ecs::Level", 18, 16, inner="keen::ecs::Component", fields=[("dataStorage", "keen::StaticArray<keen::uint32,2>", 8)]),
    T("keen::ecs::Side", 18, 1, inner="keen::ecs::Component", fields=[("side", "keen::Rarity", 0)]),
    T("keen::ecs::Prowl", 18, 4, inner="keen::ecs::Component", fields=[("range", "keen::float32", 0)]),
    T("keen::ecs::Herd", 18, 16, inner="keen::ecs::Component", fields=[("home", "keen::ObjectReference<keen::Thing>", 0)]),
    T("keen::ecs::TemplateResource", 18, 24, fields=[("name", "keen::Guid", 0), ("components", "keen::BlobArray<keen::Row>", 16)]),
]}
BEASTS = {
    "registrySchema": 1, "registry": "beasts", "version": "0.1.0", "stability": "experimental", "experimentalId": "KILNX031",
    "doc": "Test.", "ids": {"game": "game:<stable name>", "mod": "<mod id>:<name>", "rule": "Lower case.", "names": "Made from the id."}, "traits": {},
    "fields": {
        "kind": {"type": "enum", "values": ["prowler", "herder"], "readOnly": True, "applies": "now"},
        "level": {"type": "int", "min": 1, "max": 100, "applies": "now", "ops": "number"},
        "side": {"type": "enum", "values": ["common", "rare"], "applies": "now", "ops": "set"},
        "home": {"type": "ref", "registry": "beasts", "readOnly": True, "applies": "now"},
    },
    "entry": {"add": False, "remove": False}, "raw": "allowed",
}
BEAST_ROWS = {
    "kind": {"paths": ["Prowl", "Herd"], "conv": "component", "values": {"prowler": "Prowl", "herder": "Herd"}, "read": "now", "backend": "none"},
    "level": {"paths": ["Level.dataStorage[0]"], "conv": "int", "read": "now", "backend": "live"},
    "side": {"paths": ["Side.side"], "conv": "enum", "values": {"common": "Common", "rare": "Rare"}, "read": "now", "backend": "live"},
    "home": {"paths": ["Herd.home"], "conv": "ref", "read": "now", "backend": "none"},
}


class TemplateRoots(unittest.TestCase):
    def run_beasts(self, rows=None, entries=None):
        root = Path(tempfile.mkdtemp(prefix="regmap-check-"))
        try:
            (root / "schema" / "registry").mkdir(parents=True)
            (root / "schema" / "registry" / "beasts.json").write_text(json.dumps(BEASTS))
            import registrygen
            registrygen.update_lock(root)
            (root / "regmap" / "common").mkdir(parents=True)
            e = entries or {"kind": "resource", "resourceType": "keen::ecs::TemplateResource", "name": "name", "key": "templates",
                            "withComponent": ["Prowl", "Herd"]}
            (root / "regmap" / "common" / "beasts.json").write_text(json.dumps({"regmap": 1, "registry": "beasts", "entries": e,
                                                                                 "rows": BEAST_ROWS if rows is None else rows}))
            return rc.check(root, rc.TypeDb.from_refl(TEMPLATE_TYPES))
        finally:
            shutil.rmtree(root, ignore_errors=True)

    def test_component_paths_indexes_and_kind_rows_pass(self):
        r = self.run_beasts()
        self.assertEqual(r.errors, [])
        self.assertEqual(r.resolved, len(BEAST_ROWS))

    def test_an_index_past_a_static_array_fails(self):
        rows = copy.deepcopy(BEAST_ROWS)
        rows["level"]["paths"] = ["Level.dataStorage[2]"]
        errs = self.run_beasts(rows).errors
        self.assertTrue(any("beasts.level" in e and "2 elements" in e for e in errs), errs)

    def test_a_first_part_that_is_no_component_fails(self):
        rows = copy.deepcopy(BEAST_ROWS)
        rows["side"]["paths"] = ["Sides.side"]
        errs = self.run_beasts(rows).errors
        self.assertTrue(any("beasts.side" in e and "not a component type" in e for e in errs), errs)

    def test_a_component_row_maps_every_path_and_schema_value(self):
        rows = copy.deepcopy(BEAST_ROWS)
        rows["kind"]["values"] = {"prowler": "Prowl"}
        errs = self.run_beasts(rows).errors
        self.assertTrue(any("beasts.kind" in e and "one Kiln name to each of its paths" in e for e in errs), errs)
        self.assertTrue(any("beasts.kind" in e and "herder" in e for e in errs), errs)

    def test_a_one_path_ref_is_the_reference_alone(self):
        rows = copy.deepcopy(BEAST_ROWS)
        rows["home"]["paths"] = ["Level.dataStorage[0]"]
        errs = self.run_beasts(rows).errors
        self.assertTrue(any("beasts.home" in e and "the reference" in e for e in errs), errs)

    # dev.32 R3c (storage.craftingStock, storage.water): a bool that is whether the template holds a component; the boot
    # back-end adds or removes it; "needs" names the components a template must hold to be given it
    def test_a_has_component_row_is_a_bool_over_one_component(self):
        beasts = copy.deepcopy(BEASTS)
        beasts["fields"]["herds"] = {"type": "bool", "applies": "restart", "ops": "set"}
        beasts["fields"]["prowls"] = {"type": "bool", "readOnly": True, "applies": "restart"}
        rows = copy.deepcopy(BEAST_ROWS)
        rows["herds"] = {"paths": ["Herd"], "conv": "hasComponent", "needs": ["Level"], "read": "restart", "backend": "boot"}
        rows["prowls"] = {"paths": ["Prowl"], "conv": "hasComponent", "read": "restart", "backend": "none"}

        def errs(rows, schema=beasts):
            global BEASTS
            keep = BEASTS
            BEASTS = schema
            try:
                return self.run_beasts(rows).errors
            finally:
                BEASTS = keep
        self.assertEqual(errs(rows), [])
        bad = copy.deepcopy(rows)
        bad["herds"]["paths"] = ["Herd.home"]                    # a member, not a component
        self.assertTrue(any("beasts.herds" in e and "one component type" in e for e in errs(bad)), errs(bad))
        bad = copy.deepcopy(rows)
        bad["herds"]["paths"] = ["Herd", "Prowl"]                # one component
        self.assertTrue(any("beasts.herds" in e and "one component type" in e for e in errs(bad)), errs(bad))
        bad = copy.deepcopy(rows)
        bad["herds"]["needs"] = ["Nope"]                          # needs: component types
        self.assertTrue(any("beasts.herds" in e and "needs Nope" in e for e in errs(bad)), errs(bad))
        bad = copy.deepcopy(rows)
        bad["herds"]["backend"] = "live"                          # the component list changes at the start only
        self.assertTrue(any("beasts.herds" in e for e in errs(bad)), errs(bad))
        s = copy.deepcopy(beasts)
        s["fields"]["herds"]["type"] = "int"                      # a bool
        s["fields"]["herds"]["min"], s["fields"]["herds"]["max"], s["fields"]["herds"]["ops"] = 0, 1, "number"
        self.assertTrue(any("beasts.herds" in e and "bool" in e for e in errs(rows, s)), errs(rows, s))

    # 0.2.0-dev.32.3 (cstock-live step 2, storage.craftingStock): "live": "baseStock" lets a boot hasComponent row serve a now
    # field: the boot back-end writes the start's value (the join compares it), a value after the start goes through kiln-items'
    # crafting stock overlay; no joinedClient restart (regmap.cpp check_routing's one exception). The explicit key, like the
    # implicit table, is restricted to storage.craftingStock, never an unrelated boot hasComponent row.
    def test_a_live_overlay_is_restricted_to_its_registered_boot_row(self):
        beasts = copy.deepcopy(BEASTS)
        beasts["fields"]["herds"] = {"type": "bool", "applies": "now", "ops": "set", "joinedClient": "serverOnly"}
        rows = copy.deepcopy(BEAST_ROWS)
        rows["herds"] = {"paths": ["Herd"], "conv": "hasComponent", "needs": ["Level"], "read": "now", "backend": "boot",
                         "live": "baseStock", "clientNeeds": True}

        def errs(rows, schema=beasts):
            global BEASTS
            keep = BEASTS
            BEASTS = schema
            try:
                return self.run_beasts(rows).errors
            finally:
                BEASTS = keep
        e = errs(rows)
        self.assertTrue(any("beasts.herds" in x and "live names a Kiln overlay" in x for x in e), e)
        self.assertTrue(any("beasts.herds" in x and "only after a restart" in x for x in e), e)
        self.assertIsNone(rc.row_live("beasts", "herds", rows["herds"]))
        bad = copy.deepcopy(rows)
        del bad["herds"]["live"]                                  # without the overlay: a boot row of a now field, joined
        e = errs(bad)
        self.assertTrue(any("beasts.herds" in x and "only after a restart" in x for x in e), e)
        self.assertTrue(any("beasts.herds" in x and "joinedClient" in x for x in e), e)
        bad = copy.deepcopy(rows)
        bad["herds"]["live"] = "toolWear"                         # the one overlay there is
        self.assertTrue(any("beasts.herds" in x and "live names a Kiln overlay" in x for x in errs(bad)), errs(bad))
        bad = copy.deepcopy(rows)
        bad["level"] = dict(bad["level"], live="baseStock")       # a hasComponent row's only
        self.assertTrue(any("beasts.level" in x and "live names a Kiln overlay" in x for x in errs(bad)), errs(bad))
        # storage.craftingStock's committed row has its overlay from the table until the next proof of regmap/common names it
        # (a regmap/common edit turns every row of the proven records off)
        boot = {"paths": ["InventoryCraftingStock"], "conv": "hasComponent", "read": "restart", "backend": "boot"}
        self.assertEqual(rc.row_live("storage", "craftingStock", boot), "baseStock")
        self.assertEqual(rc.row_live("storage", "craftingStock", dict(boot, live="baseStock")), "baseStock")
        self.assertIsNone(rc.row_live("storage", "water", dict(boot, live="baseStock")))
        self.assertIsNone(rc.row_live("storage", "craftingStock", dict(boot, backend="none")))
        self.assertIsNone(rc.row_live("storage", "water", boot))
        common = json.loads((REPO / "regmap" / "common" / "storage.json").read_text())
        self.assertEqual(rc.row_live("storage", "craftingStock", common["rows"]["craftingStock"]), "baseStock")

    def test_template_traits_name_schema_traits_and_component_types(self):
        global BEASTS
        keep = BEASTS
        BEASTS = copy.deepcopy(BEASTS)
        BEASTS["traits"] = {"home": "has a home"}
        base = {"kind": "resource", "resourceType": "keen::ecs::TemplateResource", "name": "name", "withComponent": ["Prowl", "Herd"]}
        try:
            self.assertEqual(self.run_beasts(entries=dict(base, traits={"home": ["Herd"]})).errors, [])
            errs = self.run_beasts(entries=dict(base, traits={"home": ["Nope"]})).errors
            self.assertTrue(any("entries.traits.home Nope" in e for e in errs), errs)
            errs = self.run_beasts(entries=dict(base, traits={"lair": ["Herd"]})).errors
            self.assertTrue(any("entries.traits.lair: the schema has no such trait" in e for e in errs), errs)
        finally:
            BEASTS = keep

    def test_with_component_names_component_types_of_templates(self):
        errs = self.run_beasts(entries={"kind": "resource", "resourceType": "keen::ecs::TemplateResource", "name": "name",
                                        "withComponent": ["Prowl", "Nope"]}).errors
        self.assertTrue(any("withComponent Nope" in e for e in errs), errs)
        errs = self.run_beasts(entries={"kind": "resource", "resourceType": "keen::Thing", "name": "debugName", "withComponent": ["Prowl"]}).errors
        self.assertTrue(any("withComponent is a list of component types of template resources" in e for e in errs), errs)
# A sequence-like resource for dev.32's abilities: a blob array of sub-sequences whose events are variants of a base event
# (paths with an index and a [Type#k] selector, the eventTime conversion).
SEQ_TYPES = {"types": TYPES["types"] + [
    T("keen::sint64", 9, 8),
    T("keen::Event", 18, 16, fields=[("time", "keen::Time", 0), ("duration", "keen::Time", 8)]),
    T("keen::BaseSpawn", 18, 24, inner="keen::Event", fields=[("count", "keen::uint8", 16)]),
    T("keen::act::Spawn", 18, 32, inner="keen::BaseSpawn", fields=[("radius", "keen::float32", 24)]),
    T("keen::ds::Spawn", 18, 32, fields=[("time", "keen::Time", 0)]),            # same last name, another base
    T("keen::act::Pay", 18, 24, inner="keen::Event"),
    T("keen::BlobVariant<keen::Event>", 27, 12, inner="keen::Event"),
    T("keen::BlobArray<keen::BlobVariant<keen::Event>>", 24, 8, inner="keen::BlobVariant<keen::Event>"),
    T("keen::Events", 17, 8, inner="keen::BlobArray<keen::BlobVariant<keen::Event>>"),
    T("keen::BlobString", 25, 8),
    T("keen::Sub", 18, 24, fields=[("events", "keen::Events", 0), ("length", "keen::Time", 8), ("name", "keen::BlobString", 16)]),
    T("keen::BlobArray<keen::Sub>", 24, 8, inner="keen::Sub"),
    T("keen::Seq", 18, 24, fields=[("id", "keen::Guid", 0), ("subs", "keen::BlobArray<keen::Sub>", 16)]),
]}

SEQ_SCHEMA = {
    "registrySchema": 1, "registry": "things", "version": "1.0.0", "stability": "experimental", "experimentalId": "KILNX031",
    "doc": "Test.", "ids": {"game": "game:<stable name>", "mod": "(none)", "rule": "Lower case.", "names": "Made from the id."}, "traits": {},
    "fields": {"release": {"type": "time", "min": 0, "max": 600, "applies": "now", "ops": "number"},
               "length": {"type": "time", "min": 0, "max": 600, "applies": "now", "ops": "number"}},
    "entry": {"add": False, "remove": False}, "raw": "refused",
}
SEQ_ROWS = {"release": {"paths": ["subs[0].events[keen::act::Spawn#0].time"], "conv": "eventTime", "read": "now", "backend": "live"},
            "length": {"paths": ["subs[0].length"], "conv": "time", "read": "now", "backend": "live"}}


# Registry trial merge (dev.32): the lanes' path forms where they meet. A template's paths start at a component by its type
# (R2a) and may index a static array (R2a) and pick a variant of a list (R2b) below it.
COMBINED_TYPES = {"types": TEMPLATE_TYPES["types"] + [t for t in SEQ_TYPES["types"] if t["name"] not in {x["name"] for x in TEMPLATE_TYPES["types"]}] + [
    T("keen::ecs::Brain", 18, 24, inner="keen::ecs::Component", fields=[("events", "keen::Events", 0), ("slots", "keen::StaticArray<keen::uint32,2>", 8)]),
]}


class CombinedForms(unittest.TestCase):
    def test_a_component_first_path_with_an_index_and_a_variant_selector(self):
        db = rc.TypeDb.from_refl(COMBINED_TYPES)
        for path, leaf in (("Brain.events[keen::act::Spawn#0].time", "keen::Time"), ("Brain.events[keen::act::Spawn#2].radius", "keen::float32"),
                           ("Brain.slots[1]", "keen::uint32"), ("Level.dataStorage[0]", "keen::uint32")):
            t, err = db.path(rc.TEMPLATE, path)
            self.assertIsNone(err, path)
            self.assertEqual(t["name"], leaf, path)
        for path, why in (("Brain.events[0].time", "variant"), ("Brain.slots[2]", "2 elements"), ("Brain.slots[keen::act::Spawn#0]", "no variants"),
                          ("Brains.events[keen::act::Spawn#0].time", "not a component type"), ("Brain.events[keen::ds::Spawn#0].time", "keen::Event")):
            t, err = db.path(rc.TEMPLATE, path)
            self.assertIsNotNone(err, path)
            self.assertIn(why, err, path)


class Selectors(unittest.TestCase):
    def check(self, rows=None, name="subs[0].name"):
        t = Tree(rows if rows is not None else SEQ_ROWS, SEQ_SCHEMA)
        try:
            common = t.root / "regmap" / "common" / "things.json"
            d = json.loads(common.read_text())
            d["entries"] = {"kind": "resource", "resourceType": "keen::Seq", "name": name}
            common.write_text(json.dumps(d))
            return rc.check(t.root, rc.TypeDb.from_refl(SEQ_TYPES))
        finally:
            t.close()

    def test_an_index_and_a_variant_selector_resolve(self):
        r = self.check()
        self.assertEqual(r.errors, [])
        self.assertEqual(r.resolved, 2)
        db = rc.TypeDb.from_refl(SEQ_TYPES)
        t, err = db.path("keen::Seq", "subs[0].events[keen::act::Spawn#3].radius")
        self.assertIsNone(err)
        self.assertEqual(t["name"], "keen::float32")
        t, err = db.path("keen::Seq", "subs[0].events[Spawn#0].count")  # a last name: the one variant of the base
        self.assertIsNone(err, err)
        self.assertEqual(t["name"], "keen::uint8")

    def test_a_selector_names_a_variant_of_the_lists_base(self):
        db = rc.TypeDb.from_refl(SEQ_TYPES)
        for path, why in (("subs[0].events[keen::ds::Spawn#0].time", "keen::Event"),     # another base
                          ("subs[0].events[keen::act::Nope#0].time", "keen::act::Nope"),
                          ("subs[0].length[0]", "not a list"),                           # an index on a scalar
                          ("subs[0].events[keen::act::Spawn#x].time", "#x"),
                          ("subs[x].length", "[x]"),
                          ("subs[0].events[0].time", "variant")):                         # a plain index into variants
            t, err = db.path("keen::Seq", path)
            self.assertIsNotNone(err, path)
            self.assertIn(why, err, path)

    def test_entry_names_resolve_through_an_index(self):
        self.assertEqual(self.check(name="subs[0].name").errors, [])
        errs = self.check(name="subs[0].label").errors
        self.assertTrue(any("entries.name" in e and "label" in e for e in errs), errs)

    def test_a_rows_variant_selector_names_its_type_qualified(self):
        # review of dev.32: kilnctl dumps only the variant types a path names qualified and kiln.content's eventTime binder finds
        # the event by its qualified type, so a last name would pass here and fail every lab proof and every edit
        rows = copy.deepcopy(SEQ_ROWS)
        rows["release"]["paths"] = ["subs[0].events[Spawn#0].time"]
        errs = self.check(rows).errors
        self.assertTrue(any("things.release" in e and "qualified" in e for e in errs), errs)
        self.assertEqual(self.check().errors, [])

    def test_event_time_names_the_first_event_of_a_kind(self):
        rows = copy.deepcopy(SEQ_ROWS)
        rows["release"]["paths"] = ["subs[0].events[keen::act::Spawn#1].time"]
        errs = self.check(rows).errors
        self.assertTrue(any("things.release" in e and "#0" in e for e in errs), errs)
        rows["release"]["paths"] = ["subs[0].length"]
        errs = self.check(rows).errors
        self.assertTrue(any("things.release" in e and "#0" in e for e in errs), errs)
        rows["release"]["paths"] = ["subs[0].events[keen::act::Spawn#0].count"]
        errs = self.check(rows).errors
        self.assertTrue(any("things.release" in e and "keen::Time" in e for e in errs), errs)

    # dev.32.2 (reg-abilities): every event of one kind as a list, [<Type>#*] closing a list row's path; the element rows start at
    # that variant type, so a leaf the kind has resolves and one only another kind has does not
    def event_list_rows(self):
        rows = copy.deepcopy(SEQ_ROWS)
        rows["spawns"] = {"paths": ["subs[0].events[keen::act::Spawn#*]"], "conv": "list", "read": "now", "backend": "live"}
        rows["spawns[].time"] = {"paths": ["time"], "conv": "time", "read": "now", "backend": "live"}
        rows["spawns[].radius"] = {"paths": ["radius"], "conv": "float", "read": "now", "backend": "live"}
        return rows

    def event_list_schema(self):
        schema = copy.deepcopy(SEQ_SCHEMA)
        schema["fields"]["spawns"] = {"type": "list", "maxItems": 4096, "applies": "now", "ops": "list", "doc": "The spawns.", "of": {
            "type": "struct", "typeName": "ThingSpawn", "fields": {
                "time": {"type": "time", "min": 0, "max": 600, "ops": "number", "doc": "When."},
                "radius": {"type": "float", "min": 0, "max": 100, "ops": "number", "doc": "How far."}}}}
        return schema

    def check_with(self, rows, schema):
        t = Tree(rows, schema)
        try:
            common = t.root / "regmap" / "common" / "things.json"
            d = json.loads(common.read_text())
            d["entries"] = {"kind": "resource", "resourceType": "keen::Seq", "name": "subs[0].name"}
            common.write_text(json.dumps(d))
            return rc.check(t.root, rc.TypeDb.from_refl(SEQ_TYPES))
        finally:
            t.close()

    def test_every_event_of_a_kind_is_a_list(self):
        r = self.check_with(self.event_list_rows(), self.event_list_schema())
        self.assertEqual(r.errors, [])
        self.assertEqual(r.resolved, 5)
        db = rc.TypeDb.from_refl(SEQ_TYPES)
        t, err = db.path("keen::Seq", "subs[0].events[keen::act::Spawn#*]")
        self.assertIsNone(err, err)
        self.assertEqual(db.element(t)["name"], "keen::act::Spawn")

    def test_an_event_list_selector_ends_a_list_rows_path(self):
        rows = self.event_list_rows()
        rows["spawns[].radius"]["paths"] = ["nope"]  # a member the kind does not have
        errs = self.check_with(rows, self.event_list_schema()).errors
        self.assertTrue(any("things.spawns[].radius" in e and "nope" in e for e in errs), errs)
        db = rc.TypeDb.from_refl(SEQ_TYPES)
        for path, why in (("subs[0].events[keen::act::Spawn#*].time", "ends"), ("subs[*].length", "[*]"),
                          ("subs[0].length[keen::act::Spawn#*]", "not a list")):
            t, err = db.path("keen::Seq", path)
            self.assertIsNotNone(err, path)
            self.assertIn(why, err, path)
        rows = self.event_list_rows()
        rows["release"]["paths"] = ["subs[0].events[keen::act::Spawn#*]"]  # only a list row takes every event of a kind
        errs = self.check_with(rows, self.event_list_schema()).errors
        self.assertTrue(any("things.release" in e and "#*" in e for e in errs), errs)


# attr-gear R4 (abilities 0.1.4): a release's chance, counts, consume and skill references are leaves of an event list's elements;
# their storage on the game builds (SpawnEntityEvent: minSpawnCount / maxSpawnCount uint8, consume bool, chance float32,
# requiredSkill / forbiddenSkill skilltree_nodes::NodeReference, a typedef of an ObjectReference) bounds the schema.
RELEASE_TYPES = {"types": [t for t in SEQ_TYPES["types"] if t["name"] != "keen::act::Spawn"] + [
    T("keen::ObjectReference<keen::skilltree_nodes::Node>", 28, 16),
    T("keen::skilltree_nodes::NodeReference", 17, 16, inner="keen::ObjectReference<keen::skilltree_nodes::Node>"),
    T("keen::act::Spawn", 18, 64, inner="keen::BaseSpawn", fields=[
        ("radius", "keen::float32", 24), ("consume", "keen::bool", 28), ("requiredSkill", "keen::skilltree_nodes::NodeReference", 32),
        ("minSpawnCount", "keen::uint8", 48), ("maxSpawnCount", "keen::uint8", 49), ("chance", "keen::float32", 52)]),
]}


class ReleaseMembers(unittest.TestCase):
    LEAVES = {  # leaf -> (the member, its conversion)
        "chance": ("chance", "float"), "count.min": ("minSpawnCount", "int"), "count.max": ("maxSpawnCount", "int"),
        "consume": ("consume", "bool"), "skill": ("requiredSkill", "ref"), "forbiddenSkill": ("forbiddenSkill", "ref"),
    }

    def test_the_repositorys_rows_map_each_member_on_its_storage(self):
        rows = json.loads((REPO / "regmap" / "common" / "abilities.json").read_text())["rows"]
        schema = json.loads((REPO / "schema" / "registry" / "abilities.json").read_text())
        element = schema["fields"]["releases"]["of"]["fields"]
        self.assertTrue(schema["version"] >= "0.1.4", schema["version"])
        for leaf, (member, conv) in self.LEAVES.items():
            row = rows.get("releases[]." + leaf)
            self.assertIsNotNone(row, leaf)
            self.assertEqual((row["paths"], row["conv"], row["read"], row["backend"], row.get("clientNeeds")), ([member], conv, "now", "live", True), leaf)
            spec = element[leaf.split(".")[0]]
            spec = spec["fields"][leaf.split(".")[1]] if "." in leaf else spec
            if conv == "int":
                self.assertEqual((spec["type"], spec["min"], spec["max"]), ("int", 0, 255), leaf)  # a uint8 on every build
            if conv == "ref":
                self.assertEqual((spec["type"], spec["registry"], spec.get("optional")), ("ref", "skills", True), leaf)
        self.assertEqual((element["chance"]["min"], element["chance"]["max"]), (0, 1))

    def check(self, leaves):
        rows = copy.deepcopy(SEQ_ROWS)
        rows["spawns"] = {"paths": ["subs[0].events[keen::act::Spawn#*]"], "conv": "list", "read": "now", "backend": "live"}
        fields = {"time": {"type": "time", "min": 0, "max": 600, "ops": "number", "doc": "When."}}
        rows["spawns[].time"] = {"paths": ["time"], "conv": "time", "read": "now", "backend": "live"}
        for name, (member, conv, spec) in leaves.items():
            rows["spawns[]." + name] = {"paths": [member], "conv": conv, "read": "now", "backend": "live"}
            fields[name] = dict(spec, doc="A member.")
        schema = copy.deepcopy(SEQ_SCHEMA)
        schema["fields"]["spawns"] = {"type": "list", "maxItems": 4096, "applies": "now", "ops": "list", "doc": "The spawns.",
                                      "of": {"type": "struct", "typeName": "ThingSpawn", "fields": fields}}
        t = Tree(rows, schema)
        try:
            common = t.root / "regmap" / "common" / "things.json"
            d = json.loads(common.read_text())
            d["entries"] = {"kind": "resource", "resourceType": "keen::Seq", "name": "subs[0].name"}
            common.write_text(json.dumps(d))
            return rc.check(t.root, rc.TypeDb.from_refl(RELEASE_TYPES)).errors
        finally:
            t.close()

    def test_counts_consume_chance_and_a_skill_reference_resolve_on_their_storage(self):
        byte = {"type": "int", "min": 0, "max": 255, "ops": "number"}
        ref = {"type": "ref", "registry": "things", "optional": True, "ops": "set"}
        ok = {"min": ("minSpawnCount", "int", byte), "max": ("maxSpawnCount", "int", byte),
              "consume": ("consume", "bool", {"type": "bool", "ops": "set"}),
              "chance": ("chance", "float", {"type": "float", "min": 0, "max": 1, "ops": "number"}),
              "skill": ("requiredSkill", "ref", ref)}
        self.assertEqual(self.check(ok), [])
        wide = dict(ok, max=("maxSpawnCount", "int", dict(byte, max=300)))  # a count past its byte
        self.assertTrue(any("spawns[].max" in e and "does not fit" in e for e in self.check(wide)), self.check(wide))
        not_ref = dict(ok, skill=("chance", "ref", ref))  # a reference row over a number
        self.assertTrue(any("spawns[].skill" in e and "reference" in e for e in self.check(not_ref)), self.check(not_ref))
        not_bool = dict(ok, consume=("chance", "bool", {"type": "bool", "ops": "set"}))
        self.assertTrue(any("spawns[].consume" in e and "bool" in e for e in self.check(not_bool)), self.check(not_bool))


class Records(unittest.TestCase):
    """review3 S3: a committed verified record is bound to the tree's regmap/common (regmapDigest), so an edit of
    regmap/common that was not re-proven fails the check (kiln.content would enable no row of that build)."""

    def tree_with_record(self, **record):
        t = Tree()
        self.addCleanup(t.close)
        (t.root / "regmap" / "server").mkdir()
        rec = {"regmap": 1, "side": "server", "exeSha256": "ab" * 32, "verified": True, "rows": {}, "provenBy": "lab"}
        rec.update(record)
        (t.root / "regmap" / "server" / f"{'ab' * 32}.json").write_text(json.dumps(rec))
        return t

    def test_digest_is_kilnctls(self):
        t = Tree()
        self.addCleanup(t.close)
        import hashlib
        body = (t.root / "regmap" / "common" / "things.json").read_bytes()
        want = hashlib.sha256(f"things.json\n{hashlib.sha256(body).hexdigest()}\n".encode()).hexdigest()
        self.assertEqual(rc.common_digest(t.root), want)

    def test_a_record_of_the_trees_common_passes(self):
        t = Tree()
        self.addCleanup(t.close)
        t = self.tree_with_record(regmapDigest=rc.common_digest(t.root))
        self.assertEqual(rc.record_problems(t.root), [])
        self.assertEqual(rc.main(["--root", str(t.root)]), 0)

    def test_an_edit_of_common_that_was_not_re_proven_fails(self):
        t = Tree()
        self.addCleanup(t.close)
        t = self.tree_with_record(regmapDigest=rc.common_digest(t.root))
        f = t.root / "regmap" / "common" / "things.json"
        f.write_text(f.read_text() + "\n")  # even a cosmetic edit: every row of the build would go off
        problems = rc.record_problems(t.root)
        self.assertEqual(len(problems), 1, problems)
        self.assertIn("regmapDigest", problems[0])
        self.assertEqual(rc.main(["--root", str(t.root)]), 1)

    def test_a_stray_file_in_common_fails(self):
        t = Tree()
        self.addCleanup(t.close)
        t = self.tree_with_record(regmapDigest=rc.common_digest(t.root))
        shutil.copy(t.root / "regmap" / "common" / "things.json", t.root / "regmap" / "common" / "things - Copy.json")
        self.assertEqual(len(rc.record_problems(t.root)), 1)

    def test_a_verified_record_without_a_digest_fails(self):
        t = self.tree_with_record()
        self.assertEqual(len(rc.record_problems(t.root)), 1)

    def test_an_instance_marked_record_is_not_committed(self):
        # review3 S4: kilnctl regproof --mark's instance copy says "markedLocally"; the tree takes the --out copy
        t = Tree()
        self.addCleanup(t.close)
        t = self.tree_with_record(regmapDigest=rc.common_digest(t.root), markedLocally=True)
        problems = rc.record_problems(t.root)
        self.assertEqual(len(problems), 1, problems)
        self.assertIn("markedLocally", problems[0])

    def test_a_verified_server_record_is_lab_proven(self):
        # review3 S5: the gate copy's reflection-only candidate (verified, every row ok) must never be committed as a proof
        t = Tree()
        self.addCleanup(t.close)
        for proven_by in (None, "mirror"):
            t = self.tree_with_record(regmapDigest=rc.common_digest(t.root), provenBy=proven_by)
            problems = rc.record_problems(t.root)
            self.assertEqual(len(problems), 1, problems)
            self.assertIn("provenBy", problems[0])

    def test_carry_records_enable_only_known_read_only_rows(self):
        t = Tree()
        self.addCleanup(t.close)
        t = self.tree_with_record(regmapDigest=rc.common_digest(t.root), provenBy="carry", rows={"things.size": "unproven"})
        self.assertEqual(rc.record_problems(t.root), [])
        recpath = t.root / "regmap" / "server" / f"{'ab' * 32}.json"
        rec = json.loads(recpath.read_text())
        for row in ("things.size", "missing.field"):
            rec["rows"] = {row: "ok"}
            recpath.write_text(json.dumps(rec))
            problems = rc.record_problems(t.root)
            self.assertTrue(any("static carry cannot prove" in p for p in problems), problems)
        common = t.root / "regmap" / "common" / "things.json"
        mapping = json.loads(common.read_text())
        mapping["rows"]["size"]["backend"] = "none"
        common.write_text(json.dumps(mapping))
        rec["rows"] = {"things.size": "ok"}
        rec["regmapDigest"] = rc.common_digest(t.root)
        recpath.write_text(json.dumps(rec))
        self.assertEqual(rc.record_problems(t.root), [])

    def test_an_unverified_record_enables_nothing_and_passes(self):
        t = self.tree_with_record(verified=False, regmapDigest="00" * 32)
        self.assertEqual(rc.record_problems(t.root), [])

    # client-only step 3: a client record's row may be proven by the client's own offline boot proof ("provenance":
    # {"<registry>.<field>": "client-offline"}), and only a client-local row (schema side client, joinedClient localOnly); the
    # records' provenBy stays server lab, client mirror or lab
    LOCAL = dict(SCHEMA, fields=dict(SCHEMA["fields"], three=dict(SCHEMA["fields"]["three"], side="client", joinedClient="localOnly")))

    def record_on(self, side, schema=None, **record):
        t = Tree(schema=schema or self.LOCAL)
        self.addCleanup(t.close)
        (t.root / "regmap" / side).mkdir()
        rec = {"regmap": 1, "side": side, "exeSha256": "cd" * 32, "verified": True, "provenBy": "mirror" if side == "client" else "lab",
               "regmapDigest": rc.common_digest(t.root), "rows": {"things.three": "ok", "things.size": "ok"}}
        rec.update(record)
        (t.root / "regmap" / side / f"{'cd' * 32}.json").write_text(json.dumps(rec))
        return rc.record_problems(t.root)

    def test_client_offline_proves_a_client_local_row_of_the_client_record(self):
        self.assertEqual(self.record_on("client", provenance={"things.three": "client-offline"}), [])
        self.assertEqual(self.record_on("client", provenance={"things.three": "client-offline"}, verified=False), [])
        self.assertEqual(self.record_on("client", provenance={"things.three": "client-offline"}, provenBy="lab"), [])
        self.assertEqual(self.record_on("client"), [], "a record without provenance is as before")

    def test_client_offline_is_refused_for_any_other_row_or_record(self):
        cases = [
            ("client", {"things.size": "client-offline"}, {}, "client-local"),             # a shared row
            ("client", {"things.three": "lab"}, {}, "client-offline"),                     # another word
            ("client", {"things.three": "client-offline"}, {"rows": {"things.three": "unproven"}}, "not have ok"),
            ("client", {"things.gone": "client-offline"}, {}, "client-local"),             # no such field
            ("server", {"things.three": "client-offline"}, {}, "server"),                  # never on a server record
            ("client", ["things.three"], {}, "object"),
        ]
        for side, prov, extra, word in cases:
            problems = self.record_on(side, provenance=prov, **extra)
            self.assertEqual(len(problems), 1, (side, prov, problems))
            self.assertIn(word, problems[0], (side, prov))
        # the schema decides: the same row without localOnly is shared
        problems = self.record_on("client", schema=SCHEMA, provenance={"things.three": "client-offline"})
        self.assertEqual(len(problems), 1, problems)
        self.assertIn("client-local", problems[0])
        # provenBy is unchanged: a client record is mirror or lab, never client-offline as a whole
        problems = self.record_on("client", provenBy="client-offline", provenance={"things.three": "client-offline"})
        self.assertEqual(len(problems), 1, problems)
        self.assertIn("provenBy", problems[0])

    def test_template_advisory_is_the_client_records_own_measurement(self):
        # kiln#272: kiln.content reads it only in this form (regmap.cpp load_record); any other is silently no warning
        mine = {"measuredExeSha256": "cd" * 32, "warnAt": 72}
        self.assertEqual(self.record_on("client", templateAdvisory=mine), [])
        bad = [("client", dict(mine, measuredExeSha256="ef" * 32)), ("client", dict(mine, warnAt=0)),
               ("client", dict(mine, warnAt=-1)), ("client", dict(mine, warnAt=7.5)), ("client", dict(mine, warnAt=True)),
               ("client", dict(mine, extra=1)), ("client", {"warnAt": 72}), ("client", [72]), ("server", mine)]
        for side, advisory in bad:
            problems = self.record_on(side, templateAdvisory=advisory)
            self.assertEqual(len(problems), 1, (side, advisory, problems))
            self.assertIn("templateAdvisory", problems[0])

    def test_a_re_proof_of_the_same_client_exe_keeps_its_measured_advisory(self):
        t = Tree()
        self.addCleanup(t.close)
        sha = "ab" * 32
        db = rc.TypeDb.from_refl(dict(TYPES, exe_sha256=sha))
        earlier = {"regmap": 1, "side": "client", "exeSha256": sha, "verified": True,
                   "templateAdvisory": {"measuredExeSha256": sha, "warnAt": 72}}
        # kilnctl regproof --mirror passes the tree's record of the same exe as --previous; a manual --record finds it in place
        for args in ({"previous": earlier}, {"current": earlier}):
            rec, _ = rc.record(t.root, db, "client", "1", "2", **args)
            self.assertEqual(rec.get("templateAdvisory"), earlier["templateAdvisory"], args)
        other = dict(earlier, exeSha256="ef" * 32, templateAdvisory={"measuredExeSha256": "ef" * 32, "warnAt": 72})
        for side, args in (("client", {"previous": other}), ("server", {"current": dict(earlier, side="server")}),
                           ("client", {"current": dict(earlier, templateAdvisory={"measuredExeSha256": sha, "warnAt": 0})})):
            rec, _ = rc.record(t.root, db, side, "1", "2", **args)
            self.assertNotIn("templateAdvisory", rec, (side, args))
        (t.root / "regmap" / "client").mkdir()
        out = t.root / "regmap" / "client" / f"{sha}.json"
        out.write_text(json.dumps(earlier))
        exe = t.root / "client.exe"
        exe.write_bytes(b"")
        with mock.patch.object(rc.TypeDb, "from_exe", return_value=db):
            rc.main(["--root", str(t.root), "--exe", str(exe), "--record", "--side", "client", "--game-build", "1"])
        self.assertEqual(json.loads(out.read_text())["templateAdvisory"], earlier["templateAdvisory"])


# 0.2.0-dev.32.2 (client-looks): the shipped mapping of a registry a player's own game owns, checked on made-up client and server
# reflections with the game's own type and member names (the client's layout, rlooks / rwl): every row resolves on the client; the
# server is never asked for the client-only source, and its record holds none of the registry's rows.
UI_BASE = [T("keen::float32", 10, 4), T("keen::float", 17, 4, inner="keen::float32"), T("keen::bool", 1, 1), T("keen::uint32", 6, 4),
           T("keen::sint64", 9, 8), T("keen::Time", 18, 8, fields=[("value", "keen::sint64", 0)]),
           T("keen::BlobArray<keen::float>", 24, 8, inner="keen::float"),
           T("keen::FbUiDifficultyOptionValue", 18, 12, fields=[("isAvailable", "keen::bool", 0), ("steps", "keen::BlobArray<keen::float>", 4)])]
UI_OPTIONS = ["enemyDamage", "enemyHealth", "enemyStamina", "enemyPerceptionRange", "enemyAttackFrequency", "bossHealth", "bossDamage",
              "miningXp", "questXp", "combatXp", "playerHealth", "playerStamina", "playerMana", "playerDivingTime", "shroudTime", "durability",
              "dayTime", "nightTime", "foodDuration", "productionTime", "plantGrowTime", "weaponUpgradeCost", "perkUpgradeRecyclingFactor",
              "worldRefreshTime", "miningDamage", "dropAmount", "starvingTime", "bodyHeat", "flameLevelFogRemoval"]
UI_DIFFICULTY = [
    T("keen::FbUiDifficultyOptionValues", 18, 360, fields=[(n, "keen::FbUiDifficultyOptionValue", 12 * i) for i, n in enumerate(UI_OPTIONS)]
      + [("tombstoneMode", "keen::bool", 348)]),
    T("keen::FbUiDifficultySettings", 18, 1536, fields=[("settingValues", "keen::FbUiDifficultyOptionValues", 0)]),
]


class ClientLooks(unittest.TestCase):
    def tree(self, *names):
        """A scratch root with the repository's schema and mapping of each registry (and its lock)."""
        root = Path(tempfile.mkdtemp(prefix="regmap-client-looks-"))
        self.addCleanup(shutil.rmtree, root, True)
        (root / "schema" / "registry").mkdir(parents=True)
        (root / "regmap" / "common").mkdir(parents=True)
        for n in names:
            shutil.copy(REPO / "schema" / "registry" / f"{n}.json", root / "schema" / "registry")
            shutil.copy(REPO / "regmap" / "common" / f"{n}.json", root / "regmap" / "common")
            for mig in (REPO / "schema" / "registry" / "migrations").glob(f"{n}-*.json"):  # its lock record names their steps
                (root / "schema" / "registry" / "migrations").mkdir(exist_ok=True)
                shutil.copy(mig, root / "schema" / "registry" / "migrations")
        sys.path.insert(0, str(HERE.parent))
        import registrygen
        # the names' own records of the repository's lock, in its format: a stable 1.x registry has no place in a new format-1 lock
        lock = json.loads((REPO / "schema" / "registry" / "ids.lock.json").read_text(encoding="utf-8"))
        lock["registries"] = {n: r for n, r in lock["registries"].items() if n in names}
        lock.pop("declared", None)  # format 2 records them too; this root has no declared schema
        (root / "schema" / "registry" / "ids.lock.json").write_text(json.dumps(lock))
        registrygen.update_lock(root)
        return root

    def client_only(self, name, client_types, bundle_member=None):
        root = self.tree(name)
        rows = json.loads((REPO / "regmap" / "common" / f"{name}.json").read_text(encoding="utf-8"))["rows"]
        client = rc.TypeDb.from_refl({"types": client_types, "side": "client", "exe_sha256": "cd" * 32})
        res = rc.check(root, client)
        self.assertEqual((res.errors, res.absent, res.unmapped), ([], [], []))
        self.assertEqual(res.rows, {f"{name}.{p}": "ok" for p in rows})
        self.assertEqual(res.resolved, len(rows))
        # the server's reflection (its UI bundle an empty one-byte type, no fog or marker resource type): nothing is resolved,
        # nothing is absent, no error, and the server record is verified without one row of the registry
        server_types = [t for t in client_types if t["name"] not in ("keen::FbUiBundle", "keen::VolumetricFog3Resource",
                                                                     "keen::MapMarkerRegistryResource")]
        server_types.append(T("keen::FbUiBundle", 18, 1, fields=[]))
        server = rc.TypeDb.from_refl({"types": server_types, "side": "server", "exe_sha256": "ab" * 32})
        res = rc.check(root, server)
        self.assertEqual((res.errors, res.absent, res.rows, res.resolved, res.layouts), ([], [], {}, 0, {}))
        rec, _ = rc.record(root, server, "server", "1", "2")
        self.assertTrue(rec["verified"])
        self.assertFalse([q for q in rec["rows"] if q.startswith(name + ".")])
        crec, _ = rc.record(root, client, "client", "1", "2")
        self.assertTrue(crec["verified"])
        self.assertEqual({q for q in crec["rows"] if q.startswith(name + ".")}, {f"{name}.{p}" for p in rows})
        # a client layout that lost a member fails that row on the client (never silently passed)
        if bundle_member:
            broken = copy.deepcopy(client_types)
            for t in broken:
                if t["name"] == bundle_member[0]:
                    t["fields"] = [f for f in t["fields"] if f["name"] != bundle_member[1]]
            bad = rc.check(root, rc.TypeDb.from_refl({"types": broken, "side": "client"}))
            self.assertTrue(any("has no member" in e for e in bad.errors), bad.errors)
        return root


class ClientLooksDifficultyUi(ClientLooks):
    def test_difficulty_ui_rows_are_the_clients(self):
        bundle = T("keen::FbUiBundle", 18, 81976, fields=[("difficultySettings", "keen::FbUiDifficultySettings", 78880)])
        self.client_only("difficultyUi", UI_BASE + UI_DIFFICULTY + [bundle], ("keen::FbUiDifficultyOptionValues", "dayTime"))


FOG = [T("keen::float32", 10, 4), T("keen::float", 17, 4, inner="keen::float32"), T("keen::uint32", 6, 4), T("keen::Color", 17, 4, inner="keen::uint32"),
       T("keen::VolumetricFog3Material", 18, 12, fields=[("extinction", "keen::float", 0), ("albedoColor", "keen::Color", 4), ("densityScale", "keen::float", 8)]),
       T("keen::VolumetricFog3MaterialWithNoiseBlend", 18, 16, inner="keen::VolumetricFog3Material", fields=[("noiseBlend", "keen::float", 12)]),
       T("keen::StaticArray<keen::VolumetricFog3MaterialWithNoiseBlend,5>", 19, 80, inner="keen::VolumetricFog3MaterialWithNoiseBlend", count=5),
       T("keen::VolumetricFog3BarrierMaterial", 18, 24, fields=[("extinction", "keen::float", 0), ("albedoColor", "keen::Color", 4)]),
       T("keen::Vector3f", 18, 12, fields=[("x", "keen::float", 0), ("y", "keen::float", 4), ("z", "keen::float", 8)]),
       T("keen::VolumetricFog3Resource", 18, 280, fields=[
           ("materials", "keen::StaticArray<keen::VolumetricFog3MaterialWithNoiseBlend,5>", 0x30), ("rainExtinction", "keen::float", 0x80),
           ("snowExtinction", "keen::float", 0x84), ("blizzardExtinction", "keen::float", 0x88), ("heightFogMaterial", "keen::VolumetricFog3Material", 0x8c),
           ("detailNoiseScale", "keen::Vector3f", 0x10), ("detailNoiseMorphSpeed", "keen::float", 0x1c),
           ("cloudDetailNoiseTiling", "keen::float", 0xc4), ("cloudDetailNoiseWindScale", "keen::float", 0xc8),
           ("cameraFadeOutScale", "keen::float", 0xd0), ("cameraFadeOutEnd", "keen::float", 0xd4), ("cameraFadeOutPower", "keen::float", 0xd8),
           ("dangerousBarrierFogMaterial", "keen::VolumetricFog3BarrierMaterial", 0xe0), ("deadlyBarrierFogMaterial", "keen::VolumetricFog3BarrierMaterial", 0xf8),
           ("barrierDetailNoiseScale", "keen::float", 0x110), ("barrierDetailNoiseMorphSpeed", "keen::float", 0x114)])]


class ClientLooksFog(ClientLooks):
    def test_fog_rows_are_the_clients(self):
        root = self.client_only("fog", FOG, ("keen::VolumetricFog3Resource", "snowExtinction"))
        # a material named past the game's five is refused, never wrapped onto another
        fewer = copy.deepcopy(FOG)
        fewer[6] = T("keen::StaticArray<keen::VolumetricFog3MaterialWithNoiseBlend,4>", 19, 64, inner="keen::VolumetricFog3MaterialWithNoiseBlend", count=4)
        fewer[9]["fields"][0]["type"] = fewer[6]["name"]
        bad = rc.check(root, rc.TypeDb.from_refl({"types": fewer, "side": "client"}))
        self.assertTrue(any("fog.trees" in e for e in bad.errors), bad.errors)


UI_MAP = [T("keen::FbUiMapIsolineConfig", 18, 8, fields=[("thickness", "keen::float32", 0), ("alpha", "keen::float32", 4)]),
          T("keen::StaticArray<keen::FbUiMapIsolineConfig,3>", 19, 24, inner="keen::FbUiMapIsolineConfig", count=3),
          T("keen::FbUiMapZoomConfig", 18, 28, fields=[("zoomScale", "keen::float32", 0), ("isolineConfigs", "keen::StaticArray<keen::FbUiMapIsolineConfig,3>", 4)]),
          T("keen::BlobArray<keen::FbUiMapZoomConfig>", 24, 8, inner="keen::FbUiMapZoomConfig"),
          T("keen::FbUiAdventureMap", 18, 656, fields=[("zoomConfigs", "keen::BlobArray<keen::FbUiMapZoomConfig>", 424)]),
          T("keen::FbUiMenu", 18, 5928, fields=[("map", "keen::FbUiAdventureMap", 944)])]


class ClientLooksMapZoom(ClientLooks):
    def test_map_zoom_rows_are_the_clients(self):
        bundle = T("keen::FbUiBundle", 18, 81976, fields=[("menu", "keen::FbUiMenu", 59920), ("difficultySettings", "keen::FbUiDifficultySettings", 78880)])
        self.client_only("mapZoom", UI_BASE + UI_DIFFICULTY + UI_MAP + [bundle], ("keen::FbUiMapZoomConfig", "zoomScale"))


UI_PREGAME = [T("keen::FbUiStartUpLogoSequence", 18, 120, fields=[("logoFadeDuration", "keen::Time", 0), ("logoIdleDuration", "keen::Time", 8),
                                                                     ("postLogoDelay", "keen::Time", 104), ("mainMenuFadeInDuration", "keen::Time", 112)]),
              T("keen::FbUiPreGame", 18, 552, fields=[("startUpSequence", "keen::FbUiStartUpLogoSequence", 0)])]


class ClientLooksIntro(ClientLooks):
    def test_intro_rows_are_the_clients(self):
        bundle = T("keen::FbUiBundle", 18, 81976, fields=[("preGame", "keen::FbUiPreGame", 55024), ("menu", "keen::FbUiMenu", 59920),
                                                          ("difficultySettings", "keen::FbUiDifficultySettings", 78880)])
        root = self.client_only("intro", UI_BASE + UI_DIFFICULTY + UI_MAP + UI_PREGAME + [bundle], ("keen::FbUiStartUpLogoSequence", "postLogoDelay"))
        # a time row needs the game's Time: a plain number there is refused
        plain = copy.deepcopy(UI_BASE + UI_DIFFICULTY + UI_MAP + UI_PREGAME + [bundle])
        for t in plain:
            if t["name"] == "keen::FbUiStartUpLogoSequence":
                t["fields"][0]["type"] = "keen::uint32"
        bad = rc.check(root, rc.TypeDb.from_refl({"types": plain, "side": "client"}))
        self.assertTrue(any("intro.logoFade" in e for e in bad.errors), bad.errors)


MARKERS = [T("keen::bool", 1, 1), T("keen::uint8", 2, 1), T("keen::uint32", 6, 4), T("keen::float32", 10, 4),
           T("keen::ObjectReference<keen::LocaTag>", 28, 16), T("keen::LocaTagReference", 17, 16, inner="keen::ObjectReference<keen::LocaTag>"),
           T("keen::HashKey32", 18, 4, fields=[("value", "keen::uint32", 0)]), T("keen::MapMarkerTypeId", 17, 4, inner="keen::HashKey32"),
           T("keen::MapMarkerType", 18, 80, fields=[("typeName", "keen::LocaTagReference", 0), ("markerId", "keen::MapMarkerTypeId", 16),
                                                     ("canBeFiltered", "keen::bool", 23), ("isFastTravelDestination", "keen::bool", 24)]),
           T("keen::BlobArray<keen::MapMarkerType>", 24, 8, inner="keen::MapMarkerType"),
           T("keen::BlobArray<keen::MapMarkerTypeId>", 24, 8, inner="keen::MapMarkerTypeId"),
           T("keen::MapMarkerMap", 18, 24, fields=[("keys", "keen::BlobArray<keen::MapMarkerTypeId>", 8), ("values", "keen::BlobArray<keen::MapMarkerType>", 16)]),
           T("keen::MapMarkerRegistryResource", 18, 24, fields=[("mapMarkers", "keen::MapMarkerMap", 0)])]


class ClientLooksMarkers(ClientLooks):
    def test_map_marker_looks_rows_are_the_clients(self):
        root = self.client_only("mapMarkerLooks", MARKERS, ("keen::MapMarkerType", "isFastTravelDestination"))
        # the kinds' id member is checked too: a layout without it fails the source, never names entries by position
        broken = copy.deepcopy(MARKERS)
        broken[8]["fields"] = [f for f in broken[8]["fields"] if f["name"] != "markerId"]
        bad = rc.check(root, rc.TypeDb.from_refl({"types": broken, "side": "client"}))
        self.assertTrue(any("entries.id markerId" in e for e in bad.errors), bad.errors)


class ReadNever(unittest.TestCase):
    def test_read_never_row_is_allowed_as_mapped(self):
        t = Tree()
        self.addCleanup(t.close)
        common = json.loads((t.root / "regmap" / "common" / "things.json").read_text(encoding="utf-8"))
        common["rows"]["size"]["read"] = "never"
        (t.root / "regmap" / "common" / "things.json").write_text(json.dumps(common), encoding="utf-8")
        r = rc.check(t.root, rc.TypeDb.from_refl(dict(TYPES, side="server")))
        self.assertEqual(r.errors, [])
        self.assertEqual(r.rows["things.size"], "ok")


class Repository(unittest.TestCase):
    def test_committed_records_are_bound_to_the_trees_common(self):
        self.assertEqual(rc.record_problems(REPO), [])

    def test_repository_against_the_committed_dumps(self):
        for side in ("server", "client"):
            for dump in sorted((REPO / "sigdb" / "types" / side).glob("*.json")):
                d = json.loads(dump.read_text())
                if d.get("schema") != 2:
                    continue
                r = rc.check(REPO, rc.TypeDb.from_dump(d))
                self.assertEqual(r.errors, [], f"{dump.name}: {r.errors}")

    @unittest.skipUnless(os.environ.get("KILN_SERVER_EXE"), "KILN_SERVER_EXE (a copy of the server exe) not set")
    def test_repository_against_the_server_exe(self):
        r = rc.check(REPO, rc.TypeDb.from_exe(os.environ["KILN_SERVER_EXE"]))
        self.assertEqual(r.errors, [])
        self.assertEqual(r.absent, [])


if __name__ == "__main__":
    unittest.main(verbosity=1)
