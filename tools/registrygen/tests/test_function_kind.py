#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Tests of registrygen's function kind ("kind": "function", schema/registry/gameFunctions.json):
validation against sigdb/symbols/ and sigdb/types/, Win64 register & mode/tap rules, ids.lock.json storage under
"fields" (launcher report.ts compatible), generated native schema (gate_functions_schema.g.h), C++20 typed bindings
(game_functions.g.h, compile- and behavior-tested with clang++), docs (gameFunctions.md), and regmap_check exclusion.

    python3 -I -m unittest tools/registrygen/tests/test_function_kind.py
"""
import copy
import json
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
sys.path.insert(0, str(HERE.parent))
sys.path.insert(0, str(HERE))

import registrygen as rg  # noqa: E402
import regmap_check  # noqa: E402
from test_registrygen import MINI, Tree  # noqa: E402


SERVER_SYMS = {
    "symbols": {
        "items/EquipItem": {"find": [{"pattern": "48 89 5C 24 08 E8 {items/Helper:rel32}"}]},
        "combat/ApplyDamage": {"find": [{"pattern": "48 89 5C 24 10"}]},
        "combat/DamageRaw": {"find": [{"pattern": "89 45 F0"}]},
        "combat/DamageMod": {"find": [{"pattern": "01 45 F0"}]},
        "combat/XmmGuid": {"find": [{"pattern": "0F 28 F0"}]},
        "combat/MemMutate": {"find": [{"pattern": "C7 45 F0 00 00 00 00"}]},
        "items/SretFunc": {"find": [{"pattern": "48 89 4C 24 08"}]},
        "server/OnlyFunc": {"find": [{"pattern": "48 83 EC 28"}]},
    },
    "constants": {},
    "features": {
        "items.equip": {"symbols": ["items/EquipItem"]},
    },
}

CLIENT_SYMS = {
    "symbols": {
        "ui/GameUiFrame": {"find": [{"pattern": "48 89 5C 24 08"}]},
        "preview/RecordFrame": {"find": [{"pattern": "40 55 56 57"}]},
        "preview/RecordHook": {"find": [{"pattern": "49 8B 06"}]},
        "ui/SlotTap": {"find": [{"pattern": "48 8B C1"}]},
    },
    "constants": {},
    "features": {},
}

SERVER_D_SHARED = {
    "symbols": {
        "shared/DroppedOnClient": {"find": [{"pattern": "90 90 90"}]},
        "shared/KeptOnClient": {"find": [{"pattern": "CC CC CC"}]},
    },
    "constants": {},
    "features": {},
}

CLIENT_D_OVERLAY = {
    "extends": "server.d/shared.json",
    "symbols": {
        "client/AddedInOverlay": {"find": [{"pattern": "C3"}]},
    },
    "remove": {
        "symbols": ["shared/DroppedOnClient"],
    },
}

TYPES_DUMP = {
    "schema": 2,
    "side": "server",
    "exe_sha256": "0" * 64,
    "components": [],
    "events": [],
    "types": [
        {
            "name": "EquipmentSlot",
            "qualifiedName": "keen::EquipmentSlot",
            "kind": 12,
            "size": 1,
            "align": 1,
            "inner": "keen::uint8",
            "values": [{"name": "Armour_Head", "value": 5}],
        },
        {
            "name": "Result12",
            "qualifiedName": "keen::Result12",
            "kind": 18,
            "size": 12,
            "align": 4,
            "fields": [],
        },
    ],
}

SAMPLE = {
    "$schema": "../registry-function.schema.json",
    "registrySchema": 1,
    "registry": "gameFunctions",
    "typeName": "GameFunctions",
    "version": "0.1.0",
    "stability": "experimental",
    "experimentalId": "KILNX035",
    "kind": "function",
    "doc": "Canonical catalog of game functions and mid-function taps.",
    "entries": [
        {
            "id": "ui.gameUiFrame",
            "displayName": "UI Frame Update",
            "side": "client",
            "thread": "clientMain",
            "symbol": "ui/GameUiFrame",
            "callingConvention": "win64",
            "stability": "service",
            "modes": ["observe", "before", "after"],
            "capability": "ui.screens",
            "params": [
                {"name": "uiSystem", "type": "opaquePtr", "reg": "rcx"},
                {"name": "arg2", "type": "constOpaquePtr", "reg": "rdx", "mutable": False},
            ],
            "returns": "void",
            "taps": [
                {
                    "name": "slotLoaded",
                    "symbol": "ui/SlotTap",
                    "mode": "observe",
                    "capability": "ui.preview",
                    "reads": [{"name": "uiSlot", "reg": "rcx", "type": "opaquePtr"}],
                }
            ],
        },
        {
            "id": "ui.recordFrame",
            "displayName": "Record Frame",
            "side": "client",
            "thread": "render",
            "symbol": "preview/RecordFrame",
            "callingConvention": "win64",
            "stability": "internal",
            "modes": [],
            "capability": "ui.preview",
            "params": [{"name": "application", "type": "opaquePtr", "reg": "rcx"}],
            "returns": "void",
            "taps": [
                {
                    "name": "entry",
                    "symbol": "preview/RecordFrame",
                    "mode": "observe",
                    "reads": [{"name": "application", "reg": "rcx", "type": "opaquePtr"}],
                },
                {
                    "name": "recordHook",
                    "symbol": "preview/RecordHook",
                    "mode": "observe",
                    "reads": [
                        {"name": "optionsSlot", "reg": "r14", "type": "opaquePtr"},
                        {"name": "frameBase", "reg": "rbp", "type": "opaquePtr"},
                    ],
                },
            ],
        },
        {
            "id": "items.equipItem",
            "displayName": "Equip Item",
            "side": "both",
            "thread": "jobWorker",
            "symbol": "items/EquipItem",
            "callingConvention": "win64",
            "stability": "advanced",
            "modes": ["call", "observe", "before", "after", "cancel", "override"],
            "capability": "items.equip",
            "params": [
                {"name": "resultOut", "type": "sretPtr", "reg": "rcx"},
                {"name": "tx", "type": "opaquePtr", "reg": "rdx"},
                {"name": "fromSlot", "type": "slotId", "reg": "r8"},
                {"name": "equipSlot", "type": "enum:keen::EquipmentSlot", "reg": "r9b"},
            ],
            "returns": "opaquePtr",
        },
        {
            "id": "combat.applyDamage",
            "displayName": "Apply Damage",
            "side": "both",
            "thread": "jobWorker",
            "symbol": "combat/ApplyDamage",
            "callingConvention": "win64",
            "stability": "service",
            "modes": [],
            "capability": "combat.damage_calc",
            "params": [
                {"name": "resultOut", "type": "sretPtr", "reg": "rcx"},
                {"name": "args", "type": "opaquePtr", "reg": "rdx"},
                {"name": "ctx", "type": "opaquePtr", "reg": "r8"},
            ],
            "returns": "opaquePtr",
            "taps": [
                {
                    "name": "damageRaw",
                    "symbol": "combat/DamageRaw",
                    "mode": "observe",
                    "checked": True,
                    "reads": [
                        {"name": "rawSum", "reg": "eax", "type": "s32"},
                        {"name": "frameBase", "reg": "rbp", "type": "opaquePtr"},
                    ],
                },
                {
                    "name": "damageMod",
                    "symbol": "combat/DamageMod",
                    "mode": "modify",
                    "checked": True,
                    "reads": [
                        {"name": "damage", "reg": "eax", "type": "s32"},
                        {"name": "scale", "reg": "xmm1", "type": "f32"},
                    ],
                    "writes": [
                        {"name": "damage", "reg": "eax", "type": "s32"},
                        {"name": "scale", "reg": "xmm1", "type": "f32"},
                    ],
                },
                {
                    "name": "xmmGuid",
                    "symbol": "combat/XmmGuid",
                    "mode": "modify",
                    "reads": [
                        {"name": "guid", "reg": "xmm6", "type": "xmm128"},
                        {"name": "strView", "reg": "xmm7", "type": "xmm128"},
                    ],
                    "writes": [
                        {"name": "guid", "reg": "xmm6", "type": "xmm128"},
                    ],
                },
                {
                    "name": "memMutate",
                    "symbol": "combat/MemMutate",
                    "mode": "observe",
                    "mutatesMemory": True,
                    "reads": [
                        {"name": "frameBase", "reg": "rbp", "type": "opaquePtr"},
                    ],
                },
            ],
        },
        {
            "id": "items.sretCall",
            "displayName": "Sret Call",
            "side": "both",
            "thread": "any",
            "symbol": "items/SretFunc",
            "callingConvention": "win64",
            "stability": "service",
            "modes": ["call", "observe", "before", "after"],
            "sret": True,
            "returnSize": 12,
            "params": [
                {"name": "owner", "type": "opaquePtr", "reg": "rdx"},
                {"name": "a", "type": "u32", "reg": "r8d"},
                {"name": "b", "type": "f32", "reg": "xmm3"},
                {"name": "extra", "type": "u64", "reg": "stack0"},
            ],
            "returns": "struct:keen::Result12",
        },
    ],
}


def make_tree(schema=None, include_sigdb=True):
    t = Tree(MINI)
    t.write(schema if schema is not None else copy.deepcopy(SAMPLE), "gameFunctions")
    if include_sigdb:
        sym_dir = t.root / "sigdb" / "symbols"
        (sym_dir / "server.d").mkdir(parents=True)
        (sym_dir / "client.d").mkdir(parents=True)
        (sym_dir / "server.json").write_text(json.dumps(SERVER_SYMS), encoding="utf-8")
        # Client gets server.d shared files plus client.json and client.d overlays.
        # Put items/EquipItem + combat/* in server.d/combat.json so both sides inherit them!
        client_base = copy.deepcopy(CLIENT_SYMS)
        client_base["symbols"].update(SERVER_SYMS["symbols"])
        client_base["symbols"].pop("server/OnlyFunc")
        (sym_dir / "client.json").write_text(json.dumps(client_base), encoding="utf-8")
        (sym_dir / "server.d" / "shared.json").write_text(json.dumps(SERVER_D_SHARED), encoding="utf-8")
        (sym_dir / "client.d" / "shared.json").write_text(json.dumps(CLIENT_D_OVERLAY), encoding="utf-8")
        for side in ("server", "client"):
            td = t.root / "sigdb" / "types" / side
            td.mkdir(parents=True)
            dump = copy.deepcopy(TYPES_DUMP)
            dump["side"] = side
            (td / f"{'0' * 64}.json").write_text(json.dumps(dump), encoding="utf-8")
    return t


class FunctionKindTests(unittest.TestCase):
    def errors_of(self, schema, include_sigdb=True):
        t = make_tree(schema, include_sigdb=include_sigdb)
        try:
            return rg.load(t.root).errors
        finally:
            t.close()

    def test_valid_function_registry_loads(self):
        t = make_tree()
        try:
            m = rg.load(t.root)
            self.assertEqual(m.errors, [])
            reg = m.registries["gameFunctions"]
            self.assertTrue(reg.function)
            self.assertFalse(reg.instance)
            self.assertFalse(reg.assets)
            self.assertEqual(len(reg.rows), 5)
            self.assertEqual(rg.missing_guides(m), ["schema/registry/things.guide.md is missing: every registry page ends with the sections " + ", ".join(rg.GUIDE_SECTIONS)])
        finally:
            t.close()

    def test_sigdb_symbol_validation_and_overlays(self):
        def bad(change, needle):
            s = copy.deepcopy(SAMPLE)
            change(s)
            errs = self.errors_of(s)
            self.assertTrue(any(needle in e for e in errs), f"{needle!r} not in {errs}")

        # Missing symbol on client
        bad(lambda s: s["entries"][0].update(symbol="ui/DoesNotExist"), "ui/DoesNotExist")
        # Symbol present on server only, declared "both" -> missing on client
        bad(lambda s: s["entries"][2].update(symbol="server/OnlyFunc"), "client")
        # Symbol removed by client.d overlay -> fails on client
        bad(lambda s: s["entries"][0].update(symbol="shared/DroppedOnClient"), "shared/DroppedOnClient")
        # Tap symbol missing
        bad(lambda s: s["entries"][0]["taps"][0].update(symbol="ui/MissingTap"), "ui/MissingTap")

        # Valid: {name:rel32} capture accepted on both sides
        s = copy.deepcopy(SAMPLE)
        s["entries"].append({
            "id": "items.helper",
            "side": "both",
            "thread": "jobWorker",
            "symbol": "items/Helper",
            "callingConvention": "win64",
            "stability": "internal",
            "modes": ["observe"],
            "params": [],
            "returns": "void",
        })
        self.assertEqual(self.errors_of(s), [])

        # Valid: client.d added symbol and inherited server.d symbol both accepted
        s2 = copy.deepcopy(SAMPLE)
        s2["entries"].append({
            "id": "ui.overlayFn",
            "side": "client",
            "thread": "clientMain",
            "symbol": "client/AddedInOverlay",
            "callingConvention": "win64",
            "stability": "internal",
            "modes": ["observe"],
            "params": [],
            "returns": "void",
        })
        s2["entries"].append({
            "id": "ui.sharedFn",
            "side": "both",
            "thread": "any",
            "symbol": "shared/KeptOnClient",
            "callingConvention": "win64",
            "stability": "internal",
            "modes": ["observe"],
            "params": [],
            "returns": "void",
        })
        self.assertEqual(self.errors_of(s2), [])

    def test_reflected_type_validation(self):
        def bad(change, needle):
            s = copy.deepcopy(SAMPLE)
            change(s)
            errs = self.errors_of(s)
            self.assertTrue(any(needle in e for e in errs), f"{needle!r} not in {errs}")

        bad(lambda s: s["entries"][2]["params"][3].update(type="enum:keen::NoSuchEnum"), "keen::NoSuchEnum")
        bad(lambda s: s["entries"][2].update(returns="struct:keen::NoSuchStruct"), "keen::NoSuchStruct")
        bad(lambda s: s["entries"][0]["taps"][0]["reads"][0].update(type="ptr:keen::Ghost"), "keen::Ghost")
        bad(lambda s: s["entries"][0]["params"][0].update(type="void"), "void")
        bad(lambda s: s["entries"][0].update(returns="sretPtr"), "sretPtr")

    def test_modes_taps_and_win64_register_rules(self):
        def bad(change, needle):
            s = copy.deepcopy(SAMPLE)
            change(s)
            errs = self.errors_of(s)
            self.assertTrue(any(needle in e for e in errs), f"{needle!r} not in {errs}")

        # Top-level checks
        bad(lambda s: s.pop("entries"), '"entries" is missing')
        bad(lambda s: s.update(extraKey=1), 'unknown key "extraKey"')
        # Entry id format & duplicates
        bad(lambda s: s["entries"][0].update(id="noDotHere"), "id")
        bad(lambda s: s["entries"][1].update(id="ui.gameUiFrame"), "duplicate")
        # Duplicate (side, symbol): server entry colliding with "both" entry
        bad(lambda s: s["entries"].append({
            "id": "items.equipDup", "side": "server", "thread": "jobWorker", "symbol": "items/EquipItem",
            "callingConvention": "win64", "stability": "internal", "modes": ["observe"], "params": [], "returns": "void",
        }), "items/EquipItem")
        # Tap sharing parent symbol disallowed when parent has non-empty modes
        bad(lambda s: s["entries"][0]["taps"].append({
            "name": "badEntryTap", "symbol": "ui/GameUiFrame", "mode": "observe", "reads": [],
        }), "ui/GameUiFrame")
        # Duplicate tap name within function
        bad(lambda s: s["entries"][0]["taps"].append({
            "name": "slotLoaded", "symbol": "client/AddedInOverlay", "mode": "observe", "reads": [],
        }), "slotLoaded")
        # cancel without before
        bad(lambda s: s["entries"][2].update(modes=["call", "cancel"]), "before")
        # observe tap with writes
        bad(lambda s: s["entries"][0]["taps"][0].update(writes=[{"name": "x", "reg": "rax", "type": "u64"}]), "writes")
        # modify tap without writes
        bad(lambda s: s["entries"][3]["taps"][1].update(writes=[]), "writes")
        # modify tap writing rsp (read-only)
        bad(lambda s: s["entries"][3]["taps"][1].update(writes=[{"name": "sp", "reg": "rsp", "type": "opaquePtr"}]), "rsp")
        # Invalid register name
        bad(lambda s: s["entries"][0]["taps"][0]["reads"][0].update(reg="zmm99"), "zmm99")
        # Win64 param register position mismatch
        bad(lambda s: s["entries"][0]["params"][0].update(reg="rdx"), "rcx")
        bad(lambda s: s["entries"][0]["params"][0].update(type="f32", reg="rcx"), "xmm0")
        # 5th arg must be stack0
        bad(lambda s: s["entries"][2]["params"].append({"name": "fifth", "type": "u32", "reg": "r10"}), "stack0")
        # sret: true shifts param 0 to rdx (position 1)
        bad(lambda s: s["entries"][0].update(sret=True, returns="struct:keen::Result12", returnSize=12), "rdx")
        # sret: true with returns='void' refused
        bad(lambda s: s["entries"][4].update(returns="void"), "sret=true")
        # stackArgs < declared stack parameters refused
        bad(lambda s: s["entries"][4].update(stackArgs=0), "stackArgs")
        # Reserved event member names refused
        bad(lambda s: s["entries"][0]["params"][0].update(name="caller"), "reserved")
        bad(lambda s: s["entries"][0]["taps"][0]["reads"][0].update(name="caller"), "invalid binding name")
        # orig_<name>_ is the snapshot an event compares against before writing back
        bad(lambda s: s["entries"][0]["params"][0].update(name="orig_uiSystem_"), "reserved")
        bad(lambda s: s["entries"][0]["taps"][0]["reads"][0].update(name="orig_uiSlot_"), "invalid binding name")
        # xmm128 refused on GPR and on function params/returns
        bad(lambda s: s["entries"][3]["taps"][2]["reads"][0].update(reg="rax"), "xmm0..xmm15")
        bad(lambda s: s["entries"][3]["taps"][2]["writes"][0].update(reg="rax"), "xmm0..xmm15")
        bad(lambda s: s["entries"][0]["params"][0].update(type="xmm128"), "xmm128")
        bad(lambda s: s["entries"][0].update(returns="xmm128"), "xmm128")
        # mutatesMemory must be boolean
        bad(lambda s: s["entries"][3]["taps"][3].update(mutatesMemory="yes"), "mutatesMemory")
        # Side/thread consistency: client cannot use serverTick, server cannot use clientMain
        bad(lambda s: s["entries"][0].update(side="client", thread="serverTick"), "serverTick")
        bad(lambda s: s["entries"][0].update(side="server", thread="clientMain"), "clientMain")

        # Valid 5th arg in stack0, float in xmm1, and side='both' with serverTick/clientMain
        s = copy.deepcopy(SAMPLE)
        s["entries"][2]["params"].append({"name": "fifth", "type": "u32", "reg": "stack0"})
        s["entries"][0]["params"][1] = {"name": "dt", "type": "f32", "reg": "xmm1"}
        s["entries"][2]["thread"] = "serverTick"
        s["entries"][3]["thread"] = "clientMain"
        self.assertEqual(self.errors_of(s), [])

    def test_link_order_validation_and_emission(self):
        # "order" on an entry or a tap: the multiplexer link's kiln.hooks priority/before/after (gfz-order)
        def bad(change, needle):
            s = copy.deepcopy(SAMPLE)
            change(s)
            errs = self.errors_of(s)
            self.assertTrue(any(needle in e for e in errs), f"{needle!r} not in {errs}")

        bad(lambda s: s["entries"][2].update(order={}), "order must be a non-empty object")
        bad(lambda s: s["entries"][2].update(order="kiln.set"), "order must be a non-empty object")
        bad(lambda s: s["entries"][2].update(order={"label": "x"}), 'unknown key "label" in order')
        bad(lambda s: s["entries"][2].update(order={"priority": "high"}), "order.priority")
        bad(lambda s: s["entries"][2].update(order={"priority": True}), "order.priority")
        bad(lambda s: s["entries"][2].update(order={"priority": 1 << 31}), "order.priority")
        bad(lambda s: s["entries"][2].update(order={"before": ""}), "order.before")
        bad(lambda s: s["entries"][2].update(order={"before": "kiln.set,,kiln.npcai"}), "order.before")
        bad(lambda s: s["entries"][2].update(order={"after": "kiln set"}), "order.after")
        bad(lambda s: s["entries"][2].update(order={"after": ["kiln.set"]}), "order.after")
        bad(lambda s: s["entries"][0]["taps"][0].update(order={"priority": 1.5}), "taps[0]: order.priority")
        bad(lambda s: s["entries"][0]["taps"][0].update(order={"before": "a b"}), "taps[0]: order.before")

        s = copy.deepcopy(SAMPLE)
        s["entries"][2]["order"] = {"before": "kiln.set,kiln.shroudforge,kiln.npcai", "after": "kiln.creatures,kiln.build"}
        s["entries"][0]["taps"][0]["order"] = {"priority": -100}
        s["entries"][3]["taps"][1]["order"] = {"priority": -2147483648, "after": "service:kiln-chat.dll"}
        self.assertEqual(self.errors_of(s), [])

        t = make_tree(s)
        try:
            lock = rg.update_lock(t.root)
            m = rg.load(t.root)
            out = rg.render(m, lock)
            schema_h = out[rg.GATE_FUNCTIONS_NATIVE]
            self.assertIn("const char* order_before = nullptr;", schema_h)
            self.assertIn("int32_t order_priority = 0;", schema_h)
            rows ={line.split(",")[0].strip(" {\""): line for line in schema_h.splitlines() if line.startswith("    {\"")}
            self.assertTrue(rows["items.equipItem"].endswith(
                '0u, "kiln.set,kiln.shroudforge,kiln.npcai", "kiln.creatures,kiln.build", 0},'), rows["items.equipItem"])
            self.assertTrue(rows["slotLoaded"].endswith(", nullptr, nullptr, -100},"), rows["slotLoaded"])
            self.assertTrue(rows["damageMod"].endswith(', nullptr, "service:kiln-chat.dll", -2147483648},'), rows["damageMod"])
            # rows without an order keep their old text: the struct's defaults
            self.assertTrue(rows["ui.gameUiFrame"].endswith("kTaps_Ui_GameUiFrame, 1u},"), rows["ui.gameUiFrame"])
            self.assertNotIn("nullptr, nullptr, 0", rows["damageRaw"])

            cxx = shutil.which("clang++") or shutil.which("g++")
            if cxx:
                with tempfile.TemporaryDirectory(prefix="gf-order-") as td:
                    td = Path(td)
                    (td / "gate_functions_schema.g.h").write_text(schema_h, encoding="utf-8")
                    (td / "harness.cpp").write_text(
                        '#include <cstring>\n'
                        '#include "gate_functions_schema.g.h"\n'
                        'using namespace kiln::gate::functions_schema;\n'
                        'static const FuncDesc* by_id(const char* id) {\n'
                        '    for (const auto& f : kFunctions) if (!std::strcmp(f.id, id)) return &f;\n'
                        '    return nullptr;\n'
                        '}\n'
                        '// a hand-written row without the order fields still builds under -Wextra -Werror\n'
                        'static const FuncDesc kOld = {"t.x", "X", "t/X", "", 1u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,\n'
                        '    KILN_GF_STABILITY_SERVICE, 0u, 0u, 0u, KILN_SIG_VOID, 0u, false, nullptr, 0u};\n'
                        'int main() {\n'
                        '    const FuncDesc* e = by_id("items.equipItem");\n'
                        '    if (!e || std::strcmp(e->order_before, "kiln.set,kiln.shroudforge,kiln.npcai") ||\n'
                        '        std::strcmp(e->order_after, "kiln.creatures,kiln.build") || e->order_priority != 0) return 1;\n'
                        '    const FuncDesc* u = by_id("ui.gameUiFrame");\n'
                        '    if (!u || u->order_before || u->order_after || u->order_priority) return 2;\n'
                        '    if (u->taps[0].order_priority != -100 || u->taps[0].order_before || u->taps[0].order_after) return 3;\n'
                        '    const FuncDesc* c = by_id("combat.applyDamage");\n'
                        '    if (!c || c->taps[0].order_priority || c->taps[0].order_after) return 4;\n'
                        '    if (c->taps[1].order_priority != -2147483647 - 1 || std::strcmp(c->taps[1].order_after, "service:kiln-chat.dll")) return 5;\n'
                        '    return kOld.order_before || kOld.order_after || kOld.order_priority ? 6 : 0;\n'
                        '}\n', encoding="utf-8")
                    exe = td / "harness"
                    r = subprocess.run(
                        [cxx, "-std=c++20", "-Wall", "-Wextra", "-Werror", f"-I{REPO / 'native' / 'core' / 'abi'}",
                         f"-I{td}", str(td / "harness.cpp"), "-o", str(exe)], capture_output=True, text=True)
                    self.assertEqual(r.returncode, 0, r.stderr)
                    r = subprocess.run([str(exe)], capture_output=True, text=True)
                    self.assertEqual(r.returncode, 0, f"harness exit {r.returncode}")
        finally:
            t.close()

    def test_ids_lock_and_stable_id_and_evolution(self):
        t = make_tree()
        try:
            lock = rg.update_lock(t.root)
            lr = lock["registries"]["gameFunctions"]
            self.assertEqual(lr["kind"], "function")
            # Stored under "fields" (launcher report.ts compatibility!)
            self.assertIn("fields", lr)
            self.assertNotIn("entries", lr)
            eq = lr["fields"]["items.equipItem"]
            self.assertEqual(eq["kind"], "function")
            self.assertEqual(eq["side"], "both")
            self.assertEqual(eq["stability"], "advanced")
            self.assertEqual(eq["symbol"], "items/EquipItem")
            self.assertEqual(eq["modes"], ["call", "observe", "before", "after", "cancel", "override"])
            self.assertEqual(lr["fields"]["combat.applyDamage"]["taps"], ["damageRaw", "damageMod", "xmmGuid", "memMutate"])

            # Matching explicit stableId passes
            expected_sid = (lr["id"] << 16) | eq["id"]
            s = copy.deepcopy(SAMPLE)
            s["entries"][2]["stableId"] = expected_sid
            t.write(s, "gameFunctions")
            self.assertEqual(rg.lock_errors(rg.load(t.root), lock), [])

            # Mismatched explicit stableId is refused
            s["entries"][2]["stableId"] = expected_sid + 1
            t.write(s, "gameFunctions")
            errs = rg.lock_errors(rg.load(t.root), lock)
            self.assertTrue(any("stableId" in e for e in errs), errs)

            # Removing a mode without breaking version bump is refused
            s = copy.deepcopy(SAMPLE)
            s["version"] = "0.1.1"
            s["entries"][2]["modes"] = ["call", "observe"]
            t.write(s, "gameFunctions")
            errs = rg.lock_errors(rg.load(t.root), lock)
            self.assertTrue(any("breaking change" in e for e in errs), errs)

            # Adding a mode with patch bump is additive (accepted by update_lock)
            s = copy.deepcopy(SAMPLE)
            s["version"] = "0.1.1"
            s["entries"][0]["modes"] = ["observe", "before", "after", "cancel"]
            t.write(s, "gameFunctions")
            lock2 = rg.update_lock(t.root)
            self.assertEqual(lock2["registries"]["gameFunctions"]["fields"]["ui.gameUiFrame"]["modes"],
                             ["observe", "before", "after", "cancel"])

            # Removing a locked entry without retirement is refused
            s = copy.deepcopy(SAMPLE)
            s["version"] = "0.1.2"
            s["entries"] = [e for e in s["entries"] if e["id"] != "combat.applyDamage"]
            t.write(s, "gameFunctions")
            errs = rg.lock_errors(rg.load(t.root), lock2)
            self.assertTrue(any("combat.applyDamage" in e and "removed without being retired" in e for e in errs), errs)
        finally:
            t.close()

    def test_ids_lock_covers_the_signature(self):
        # Z item 7: params, returns, thread, sret and tap read/write masks are part of the lock contract, so a signature
        # change without a breaking version step is refused; a lock written before they were recorded takes them.
        t = make_tree()
        try:
            lock = rg.update_lock(t.root)
            ad = lock["registries"]["gameFunctions"]["fields"]["combat.applyDamage"]
            self.assertEqual(ad["params"], ["resultOut:sretPtr@rcx", "args:opaquePtr@rdx", "ctx:opaquePtr@r8"])
            self.assertEqual(ad["returns"], "opaquePtr")
            self.assertEqual([m["name"] for m in ad["tapMasks"]], ["damageRaw", "damageMod", "xmmGuid", "memMutate"])
            self.assertEqual(ad["tapMasks"][1]["writes"], ["damage:s32@eax", "scale:f32@xmm1"])

            def refused(mutate, needle):
                s = copy.deepcopy(SAMPLE)
                s["version"] = "0.1.1"
                mutate(s)
                t.write(s, "gameFunctions")
                errs = rg.lock_errors(rg.load(t.root), lock)
                self.assertTrue(any(needle in e and "breaking change" in e for e in errs), (needle, errs))

            refused(lambda s: s["entries"][0].update(thread="any"), "thread")
            refused(lambda s: s["entries"][0]["params"][0].update(type="u64"), "params")
            refused(lambda s: s["entries"][0]["params"][0].update(reg="rdx"), "params")
            refused(lambda s: s["entries"][3].update(returns="void"), "returns")
            refused(lambda s: s["entries"][3]["params"][0].update(type="opaquePtr"), "params")  # the sret pointer
            refused(lambda s: s["entries"][3].update(returnSize=24), "returnSize")
            refused(lambda s: s["entries"][3]["taps"][1]["writes"].pop(), "tapMasks")
            refused(lambda s: s["entries"][3]["taps"][0]["reads"][0].update(reg="ecx"), "tapMasks")
            refused(lambda s: s["entries"][3]["taps"][0].update(checked=False), "tapMasks")

            # The same signature with only text changed is no contract change.
            s = copy.deepcopy(SAMPLE)
            s["entries"][3]["doc"] = "Reworded."
            t.write(s, "gameFunctions")
            self.assertEqual(rg.lock_errors(rg.load(t.root), lock), [])

            # A lock from before the signature was recorded: an additive bump records it, nothing is refused.
            t.write(copy.deepcopy(SAMPLE), "gameFunctions")
            legacy = copy.deepcopy(lock)
            for f in legacy["registries"]["gameFunctions"]["fields"].values():
                for k in rg.FUNCTION_SIGNATURE_KEYS:
                    f.pop(k, None)
            rg.write_lock(t.root, legacy)
            errs = rg.lock_errors(rg.load(t.root), legacy)
            self.assertFalse(any("breaking change" in e for e in errs), errs)
            s = copy.deepcopy(SAMPLE)
            s["version"] = "0.1.1"
            t.write(s, "gameFunctions")
            relocked = rg.update_lock(t.root)
            self.assertEqual(relocked["registries"]["gameFunctions"]["fields"]["combat.applyDamage"]["params"],
                             ad["params"])
        finally:
            t.close()

    def test_outputs_and_cpp_compilation(self):
        t = make_tree()
        try:
            lock = rg.update_lock(t.root)
            m = rg.load(t.root)
            out = rg.render(m, lock)
            # Excluded from definitions & instance & assets outputs
            self.assertNotIn('"gameFunctions"', out[rg.NATIVE])
            self.assertNotIn("GameFunctions", out[f"{rg.CS_DIR}/RegistrySchema.gen.cs"])
            self.assertNotIn("GameFunctions", out[rg.SECTION])
            self.assertNotIn(f"{rg.CS_DIR}/GameFunctions.gen.cs", out)
            self.assertNotIn(rg.GATE_NATIVE, out)
            self.assertNotIn(rg.GATE_ASSETS_NATIVE, out)

            # Schema native header
            schema_h = out[rg.GATE_FUNCTIONS_NATIVE]
            self.assertIn("namespace kiln::gate::functions_schema", schema_h)
            self.assertIn("struct TapDesc", schema_h)
            self.assertIn("struct FuncDesc", schema_h)
            self.assertIn("kTaps_Ui_GameUiFrame", schema_h)
            self.assertIn("kTaps_Combat_ApplyDamage", schema_h)
            self.assertIn("kFunctions[]", schema_h)
            self.assertIn("kFunctionCount", schema_h)
            self.assertIn("KILN_GF_REG_RAX", schema_h)
            self.assertIn("KILN_GF_REG_XMM1", schema_h)

            # Docs page (no em dashes, documents mutatesMemory & per-area headers)
            doc_md = out[f"{rg.DOCS}/gameFunctions.md"]
            self.assertIn("# gameFunctions", doc_md)
            self.assertIn("items.equipItem", doc_md)
            self.assertIn("combat.applyDamage", doc_md)
            self.assertIn("observe (mutates memory)", doc_md)
            self.assertIn("`game_functions/<area>.g.h`", doc_md)
            self.assertNotIn("\u2014", doc_md)
            internal_md = out[rg.GATE_FUNCTIONS_INTERNAL_DOC]
            self.assertIn("native/core/abi/game_functions/<area>.g.h", internal_md)
            self.assertNotIn("\u2014", internal_md)

            # Per-area headers + common + umbrella + stale check!
            expected_headers = {
                rg.GATE_FUNCTIONS_ABI,
                rg.GATE_FUNCTIONS_ABI_COMMON,
                f"{rg.GATE_FUNCTIONS_ABI_DIR}/combat.g.h",
                f"{rg.GATE_FUNCTIONS_ABI_DIR}/items.g.h",
                f"{rg.GATE_FUNCTIONS_ABI_DIR}/ui.g.h",
            }
            for rel in expected_headers:
                self.assertIn(rel, out)
                self.assertNotIn("\u2014", out[rel])
                self.assertIn("gate: binder raw", out[rel])
            self.assertIn("gate: binder raw", schema_h)
            self.assertIn('#include "game_functions/common.g.h"', out[rg.GATE_FUNCTIONS_ABI])
            self.assertIn('#include "game_functions/combat.g.h"', out[rg.GATE_FUNCTIONS_ABI])
            self.assertIn('#include "game_functions/items.g.h"', out[rg.GATE_FUNCTIONS_ABI])
            self.assertIn('#include "game_functions/ui.g.h"', out[rg.GATE_FUNCTIONS_ABI])
            self.assertIn("read_xmm128", out[f"{rg.GATE_FUNCTIONS_ABI_DIR}/combat.g.h"])
            self.assertIn("write_xmm128", out[f"{rg.GATE_FUNCTIONS_ABI_DIR}/combat.g.h"])
            self.assertIn("kMutatesMemory = true", out[f"{rg.GATE_FUNCTIONS_ABI_DIR}/combat.g.h"])
            self.assertIn("orig_damage_", out[f"{rg.GATE_FUNCTIONS_ABI_DIR}/combat.g.h"])
            self.assertIn("value_changed", out[f"{rg.GATE_FUNCTIONS_ABI_DIR}/combat.g.h"])
            self.assertIn("call_unhooked(", out[f"{rg.GATE_FUNCTIONS_ABI_DIR}/items.g.h"])
            self.assertIn("call_downstream(", out[f"{rg.GATE_FUNCTIONS_ABI_DIR}/items.g.h"])
            self.assertNotIn("call_unhooked(", out[f"{rg.GATE_FUNCTIONS_ABI_DIR}/ui.g.h"])
            self.assertNotIn("call_downstream(", out[f"{rg.GATE_FUNCTIONS_ABI_DIR}/ui.g.h"])

            # Verify write_outputs + stale() catches orphan area headers under native/core/abi/game_functions/
            rg.write_outputs(t.root, out)
            self.assertEqual(rg.stale(t.root, out), [])
            orphan = t.root / rg.GATE_FUNCTIONS_ABI_DIR / "orphan.g.h"
            orphan.write_text("// stale\n", encoding="utf-8")
            self.assertTrue(any("orphan.g.h" in b for b in rg.stale(t.root, out)))
            rg.write_outputs(t.root, out)
            self.assertFalse(orphan.exists())
            self.assertEqual(rg.stale(t.root, out), [])

            # Verify Phase 5b C# codegen (GameFunctions.gen.cs): only advanced entries emitted, never internal/service!
            cs_rel = f"{rg.HOOKS_CS_DIR}/GameFunctions.gen.cs"
            self.assertIn(cs_rel, out)
            cs_text = out[cs_rel]
            self.assertNotIn("<auto-generated", cs_text)
            self.assertNotIn("\u2014", cs_text)
            self.assertIn("namespace Kiln;", cs_text)
            self.assertIn("public static partial class GameFunctions", cs_text)
            self.assertIn("public static class Items", cs_text)
            self.assertIn("public static readonly global::Kiln.GameFunctionDescriptor EquipItem = new(", cs_text)
            self.assertIn('"items.equipItem"', cs_text)
            # Internal and service entries MUST NEVER appear in GameFunctions.gen.cs
            self.assertNotIn("GameUiFrame", cs_text)
            self.assertNotIn("RecordFrame", cs_text)
            self.assertNotIn("ApplyDamage", cs_text)
            self.assertNotIn("SretCall", cs_text)
            self.assertNotIn("public static class Ui", cs_text)
            self.assertNotIn("public static class Combat", cs_text)
            # XML <summary> comments must not leak raw sigdb symbols or hex RVAs
            for line in cs_text.splitlines():
                if line.lstrip().startswith("///"):
                    self.assertNotIn("items/EquipItem", line)
                    self.assertNotIn("0x", line)
                    self.assertNotIn("\u2014", line)
            # Verify stale() + write_outputs() catches and removes orphan *.gen.cs under HOOKS_CS_DIR
            cs_orphan = t.root / rg.HOOKS_CS_DIR / "Orphan.gen.cs"
            cs_orphan.write_text("// stale\n", encoding="utf-8")
            self.assertTrue(any("Orphan.gen.cs" in b for b in rg.stale(t.root, out)))
            rg.write_outputs(t.root, out)
            self.assertFalse(cs_orphan.exists())
            self.assertEqual(rg.stale(t.root, out), [])

            # Typed C++20 headers: write to temp dir and compile+run a host test exercising every feature!
            cxx = shutil.which("clang++") or shutil.which("g++")
            if cxx:
                with tempfile.TemporaryDirectory(prefix="gf-cpp-") as td:
                    td = Path(td)
                    (td / "game_functions").mkdir()
                    (td / "game_functions.g.h").write_text(out[rg.GATE_FUNCTIONS_ABI], encoding="utf-8")
                    for rel in expected_headers:
                        if rel.startswith(rg.GATE_FUNCTIONS_ABI_DIR + "/"):
                            (td / "game_functions" / Path(rel).name).write_text(out[rel], encoding="utf-8")
                    (td / "gate_functions_schema.g.h").write_text(schema_h, encoding="utf-8")
                    harness = td / "harness.cpp"
                    harness.write_text(
                        '#include <cassert>\n'
                        '#include <cmath>\n'
                        '#include <cstdint>\n'
                        '#include <cstring>\n'
                        '#include <string>\n'
                        '#include "game_functions.g.h"\n'
                        '#include "gate_functions_schema.g.h"\n'
                        'namespace gf = kiln::gate::functions;\n'
                        'struct Mock {\n'
                        '    KilnGameFuncFn sub_fn = nullptr; void* sub_user = nullptr; KilnGameFuncDestroyFn sub_dtor = nullptr;\n'
                        '    KilnGameTapFn tap_fn = nullptr; void* tap_user = nullptr; KilnGameFuncDestroyFn tap_dtor = nullptr;\n'
                        '    KilnGameFuncFakeFn fake_fn = nullptr; void* fake_user = nullptr;\n'
                        '    std::string last_sub_label;\n'
                        '    std::string last_tap_label;\n'
                        '    uint32_t info_state = KILN_GF_STATE_RESOLVED;\n'
                        '    uintptr_t info_addr = 0x140012340ull;\n'
                        '    uint32_t tap_state = KILN_GF_STATE_HOOKED;\n'
                        '    uintptr_t tap_addr = 0x140056780ull;\n'
                        '    int destroyed = 0;\n'
                        '    bool orig_called = false;\n'
                        '    uint64_t orig_seen_gpr3 = 0;\n'
                        '    int call_calls = 0;\n'
                        '    int call_ex_calls = 0;\n'
                        '    int32_t last_call_ex_below = 0;\n'
                        '    uint32_t last_call_ex_flags = 0;\n'
                        '};\n'
                        'static Mock g_mock;\n'
                        'static KilnResult KILN_CALL m_info(uint32_t sid, KilnGameFuncInfo* out) {\n'
                        '    std::memset(out, 0, sizeof(*out)); out->size = sizeof(*out); out->stable_id = sid;\n'
                        '    out->state = g_mock.info_state; out->address = g_mock.info_addr; return KILN_OK;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_tap_info(uint32_t sid, uint32_t ti, KilnGameFuncTapInfo* out) {\n'
                        '    std::memset(out, 0, sizeof(*out)); out->size = sizeof(*out); out->func_id = sid; out->tap_index = ti;\n'
                        '    out->state = g_mock.tap_state; out->address = g_mock.tap_addr; return KILN_OK;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_sub(KilnOwner, const KilnGameFuncSubDesc* d, KilnGameFuncFn fn, void* u, KilnHandle* out) {\n'
                        '    g_mock.sub_fn = fn; g_mock.sub_user = u; g_mock.sub_dtor = d->destroy_user;\n'
                        '    g_mock.last_sub_label = d->label.ptr ? std::string(d->label.ptr, d->label.len) : std::string();\n'
                        '    *out = 101; return KILN_OK;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_sub_tap(KilnOwner, const KilnGameFuncTapDesc* d, KilnGameTapFn fn, void* u, KilnHandle* out) {\n'
                        '    g_mock.tap_fn = fn; g_mock.tap_user = u; g_mock.tap_dtor = d->destroy_user;\n'
                        '    g_mock.last_tap_label = d->label.ptr ? std::string(d->label.ptr, d->label.len) : std::string();\n'
                        '    *out = 202; return KILN_OK;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_unsub(KilnHandle h) {\n'
                        '    if (h == 101 && g_mock.sub_dtor) { g_mock.sub_dtor(g_mock.sub_user); g_mock.sub_dtor = nullptr; g_mock.destroyed++; }\n'
                        '    if (h == 202 && g_mock.tap_dtor) { g_mock.tap_dtor(g_mock.tap_user); g_mock.tap_dtor = nullptr; g_mock.destroyed++; }\n'
                        '    return KILN_OK;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_call(KilnOwner, uint32_t, KilnCallFrame* f) {\n'
                        '    ++g_mock.call_calls;\n'
                        '    return g_mock.fake_fn ? g_mock.fake_fn(f, g_mock.fake_user) : KILN_ERR_UNAVAILABLE;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_call_ex(KilnOwner, uint32_t, KilnCallFrame* f, int32_t below, uint32_t flags) {\n'
                        '    ++g_mock.call_ex_calls;\n'
                        '    g_mock.last_call_ex_below = below;\n'
                        '    g_mock.last_call_ex_flags = flags;\n'
                        '    return g_mock.fake_fn ? g_mock.fake_fn(f, g_mock.fake_user) : KILN_ERR_UNAVAILABLE;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_call_orig(KilnGameFuncCall* c) {\n'
                        '    g_mock.orig_called = true; c->flags |= KILN_GF_CALL_ORIG_CALLED; g_mock.orig_seen_gpr3 = c->frame->gpr[3];\n'
                        '    c->frame->rax = c->frame->gpr[0]; return KILN_OK;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_set_fake(uint32_t, KilnGameFuncFakeFn fn, void* u, KilnHandle* out) {\n'
                        '    g_mock.fake_fn = fn; g_mock.fake_user = u; *out = 303; return KILN_OK;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_clear_fake(KilnHandle) {\n'
                        '    g_mock.fake_fn = nullptr; g_mock.fake_user = nullptr; return KILN_OK;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_invoke(uint32_t sid, KilnCallFrame* f, uintptr_t caller) {\n'
                        '    KilnGameFuncCall c{sizeof(c), 0, sid, 0, f, caller, 101, nullptr};\n'
                        '    if (g_mock.sub_fn) g_mock.sub_fn(&c, g_mock.sub_user);\n'
                        '    return KILN_OK;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_trigger(uint32_t, uint32_t, KilnRegisters* r, uintptr_t caller) {\n'
                        '    if (g_mock.tap_fn) g_mock.tap_fn(r, caller, g_mock.tap_user);\n'
                        '    return KILN_OK;\n'
                        '}\n'
                        'int main() {\n'
                        '    KilnGateFunctionsApi api{};\n'
                        '    api.header = {sizeof(api), KILN_GATE_FUNCTIONS_VERSION};\n'
                        '    api.info = &m_info; api.tap_info = &m_tap_info;\n'
                        '    api.subscribe = &m_sub; api.subscribe_tap = &m_sub_tap; api.unsubscribe = &m_unsub;\n'
                        '    api.call = &m_call; api.call_original = &m_call_orig; api.call_ex = &m_call_ex;\n'
                        '    api.set_fake = &m_set_fake; api.clear_fake = &m_clear_fake;\n'
                        '    api.invoke_hook_for_test = &m_invoke; api.trigger_tap_for_test = &m_trigger;\n'
                        '    // Unbound helpers return false / 0\n'
                        '    assert(!gf::is_resolved(gf::items::equipItem::kStableId));\n'
                        '    assert(gf::address_of(gf::items::equipItem::kStableId) == 0);\n'
                        '    assert(!gf::items::equipItem::is_resolved());\n'
                        '    assert(gf::items::equipItem::address() == 0);\n'
                        '    assert(!gf::combat::applyDamage::tap_damageRaw::is_resolved());\n'
                        '    assert(gf::combat::applyDamage::tap_damageRaw::address() == 0);\n'
                        '    gf::bind(&api);\n'
                        '    assert(gf::bound() == &api);\n'
                        '    assert(gf::is_resolved(gf::items::equipItem::kStableId));\n'
                        '    assert(gf::address_of(gf::items::equipItem::kStableId) == 0x140012340ull);\n'
                        '    assert(gf::items::equipItem::is_resolved());\n'
                        '    assert(gf::items::equipItem::address() == 0x140012340ull);\n'
                        '    assert(gf::is_tap_resolved(gf::combat::applyDamage::kStableId, 0));\n'
                        '    assert(gf::tap_address_of(gf::combat::applyDamage::kStableId, 0) == 0x140056780ull);\n'
                        '    assert(gf::combat::applyDamage::tap_damageRaw::is_resolved());\n'
                        '    assert(gf::combat::applyDamage::tap_damageRaw::address() == 0x140056780ull);\n'
                        '    g_mock.info_state = KILN_GF_STATE_UNAVAILABLE;\n'
                        '    assert(!gf::items::equipItem::is_resolved());\n'
                        '    assert(gf::items::equipItem::address() == 0);\n'
                        '    g_mock.info_state = KILN_GF_STATE_RESOLVED;\n'
                        '    g_mock.tap_state = KILN_GF_STATE_UNRESOLVED;\n'
                        '    assert(!gf::combat::applyDamage::tap_damageRaw::is_resolved());\n'
                        '    assert(gf::combat::applyDamage::tap_damageRaw::address() == 0);\n'
                        '    g_mock.tap_state = KILN_GF_STATE_HOOKED;\n'
                        '    assert(kiln::gate::functions_schema::kFunctionCount == 5u);\n'
                        '    // Test set_fake + call\n'
                        '    {\n'
                        '        int dummy = 42;\n'
                        '        auto fk = gf::items::equipItem::set_fake([&](void* out, void*, uint64_t slot, uint8_t eq) -> void* {\n'
                        '            assert(slot == 99 && eq == 5); return out;\n'
                        '        });\n'
                        '        auto res = gf::items::equipItem::call(1, &dummy, nullptr, 99, 5);\n'
                        '        assert(res.ok() && res.value == &dummy);\n'
                        '        // Test call_unhooked and call_downstream (bound + explicit api)\n'
                        '        auto ru = gf::items::equipItem::call_unhooked(1, &dummy, nullptr, 99, 5);\n'
                        '        assert(ru.ok() && ru.value == &dummy && g_mock.call_ex_calls == 1 &&\n'
                        '               g_mock.last_call_ex_flags == KILN_GF_CALL_EX_BYPASS_ALL && g_mock.last_call_ex_below == 0);\n'
                        '        auto ru2 = gf::items::equipItem::call_unhooked(&api, 1, &dummy, nullptr, 99, 5);\n'
                        '        assert(ru2.ok() && ru2.value == &dummy && g_mock.call_ex_calls == 2 &&\n'
                        '               g_mock.last_call_ex_flags == KILN_GF_CALL_EX_BYPASS_ALL);\n'
                        '        auto rd = gf::items::equipItem::call_downstream(1, -10, &dummy, nullptr, 99, 5);\n'
                        '        assert(rd.ok() && rd.value == &dummy && g_mock.call_ex_calls == 3 &&\n'
                        '               g_mock.last_call_ex_flags == KILN_GF_CALL_EX_DOWNSTREAM && g_mock.last_call_ex_below == -10);\n'
                        '        auto rd2 = gf::items::equipItem::call_downstream(&api, 1, 0, &dummy, nullptr, 99, 5);\n'
                        '        assert(rd2.ok() && rd2.value == &dummy && g_mock.call_ex_calls == 4 &&\n'
                        '               g_mock.last_call_ex_flags == KILN_GF_CALL_EX_DOWNSTREAM && g_mock.last_call_ex_below == 0);\n'
                        '        // Older test shim (header.size == 152 < 160) falls back cleanly to api->call\n'
                        '        KilnGateFunctionsApi old_api = api;\n'
                        '        old_api.header.size = offsetof(KilnGateFunctionsApi, report_json) + sizeof(old_api.report_json);\n'
                        '        old_api.call_ex = nullptr;\n'
                        '        const int prev_calls = g_mock.call_calls;\n'
                        '        auto rf = gf::items::equipItem::call_unhooked(&old_api, 1, &dummy, nullptr, 99, 5);\n'
                        '        assert(rf.ok() && rf.value == &dummy && g_mock.call_calls == prev_calls + 1 && g_mock.call_ex_calls == 4);\n'
                        '        auto rf2 = gf::items::equipItem::call_downstream(&old_api, 1, 0, &dummy, nullptr, 99, 5);\n'
                        '        assert(rf2.ok() && rf2.value == &dummy && g_mock.call_calls == prev_calls + 2 && g_mock.call_ex_calls == 4);\n'
                        '        // Truncated table smaller than offsetof(call) + sizeof(call) fails closed with UNAVAILABLE\n'
                        '        KilnGateFunctionsApi tiny_api = api;\n'
                        '        tiny_api.header.size = sizeof(KilnServiceHeader);\n'
                        '        auto rt = gf::items::equipItem::call_unhooked(&tiny_api, 1, &dummy, nullptr, 99, 5);\n'
                        '        assert(rt.status == KILN_ERR_UNAVAILABLE && g_mock.call_calls == prev_calls + 2 && g_mock.call_ex_calls == 4);\n'
                        '    }\n'
                        '    // Test sret: true + stack0 + float xmm3\n'
                        '    {\n'
                        '        char sret_buf[12]{};\n'
                        '        auto fk = gf::items::sretCall::set_fake([&](void* out, void* ctx, uint32_t a, float b, uint64_t extra) -> void* {\n'
                        '            assert(out == sret_buf && ctx == reinterpret_cast<void*>(0x42) && a == 7 && std::fabs(b - 1.5f) < 1e-5f && extra == 0x9999ull);\n'
                        '            return out;\n'
                        '        });\n'
                        '        auto res = gf::items::sretCall::call(1, sret_buf, reinterpret_cast<void*>(0x42), 7u, 1.5f, 0x9999ull);\n'
                        '        assert(res.ok() && res.value == sret_buf);\n'
                        '        auto rsu = gf::items::sretCall::call_unhooked(1, sret_buf, reinterpret_cast<void*>(0x42), 7u, 1.5f, 0x9999ull);\n'
                        '        assert(rsu.ok() && rsu.value == sret_buf && g_mock.last_call_ex_flags == KILN_GF_CALL_EX_BYPASS_ALL);\n'
                        '        auto rsd = gf::items::sretCall::call_downstream(1, 5, sret_buf, reinterpret_cast<void*>(0x42), 7u, 1.5f, 0x9999ull);\n'
                        '        assert(rsd.ok() && rsd.value == sret_buf && g_mock.last_call_ex_flags == KILN_GF_CALL_EX_DOWNSTREAM && g_mock.last_call_ex_below == 5);\n'
                        '        void* seen_sret = nullptr;\n'
                        '        auto obs = gf::items::sretCall::observe(1, [&](const gf::items::sretCall::Event& ev) {\n'
                        '            seen_sret = ev.sret_out();\n'
                        '            assert(ev.a == 7u && std::fabs(ev.b - 1.5f) < 1e-5f && ev.extra == 0x9999ull);\n'
                        '        });\n'
                        '        auto r2 = gf::items::sretCall::invoke_for_test(sret_buf, reinterpret_cast<void*>(0x42), 7u, 1.5f, 0x9999ull);\n'
                        '        assert(r2.ok() && seen_sret == sret_buf);\n'
                        '    }\n'
                        '    // Test before + cancel + arg mutation + destroy_user\n'
                        '    {\n'
                        '        int seen = 0;\n'
                        '        auto sub = gf::items::equipItem::before(1, [&](gf::items::equipItem::BeforeEvent& ev) {\n'
                        '            seen = ev.equipSlot;\n'
                        '            ev.equipSlot = 7;\n'
                        '            ev.cancel(ev.resultOut);\n'
                        '        });\n'
                        '        int out_buf = 0;\n'
                        '        auto r = gf::items::equipItem::invoke_for_test(&out_buf, nullptr, 12, 3, 0x1234);\n'
                        '        assert(r.ok() && seen == 3 && r.value == &out_buf);\n'
                        '    }\n'
                        '    assert(g_mock.destroyed >= 2);\n'
                        '    // Test override + call_original\n'
                        '    {\n'
                        '        auto sub = gf::items::equipItem::override_fn(1, [&](gf::items::equipItem::OverrideEvent& ev) {\n'
                        '            ev.call_original();\n'
                        '        });\n'
                        '        int out_buf = 0;\n'
                        '        auto r = gf::items::equipItem::invoke_for_test(&out_buf, nullptr, 1, 2, 0x5678);\n'
                        '        assert(r.ok() && g_mock.orig_called && r.value == &out_buf);\n'
                        '    }\n'
                        '    // BEFORE and OVERRIDE write back only the arguments a subscriber changed: an untouched narrow argument\n'
                        '    // keeps its register\'s upper bits, an untouched float its xmm lanes (as ModifyEvent does for taps)\n'
                        '    {\n'
                        '        auto keep = gf::items::sretCall::before(1, [](gf::items::sretCall::BeforeEvent& ev) { assert(ev.a == 7u); });\n'
                        '        KilnCallFrame f{}; uint64_t stk[1] = {0xDEAD0000BEEF0001ull}; f.stack = stk;\n'
                        '        int sret_buf = 0; f.gpr[0] = reinterpret_cast<uintptr_t>(&sret_buf); f.gpr[1] = 0x42;\n'
                        '        f.gpr[2] = 0xABCD000000000007ull;\n'
                        '        const float b = 1.5f; std::memcpy(f.xmm[3], &b, sizeof b); std::memset(f.xmm[3] + 4, 0x5A, 12);\n'
                        '        assert(api.invoke_hook_for_test(gf::items::sretCall::kStableId, &f, 0) == KILN_OK);\n'
                        '        assert(f.gpr[2] == 0xABCD000000000007ull);\n'
                        '        for (int i = 4; i < 16; ++i) assert(f.xmm[3][i] == 0x5A);\n'
                        '        assert(stk[0] == 0xDEAD0000BEEF0001ull);\n'
                        '        keep.reset();\n'
                        '        auto change = gf::items::sretCall::before(1, [](gf::items::sretCall::BeforeEvent& ev) { ev.a = 9u; });\n'
                        '        assert(api.invoke_hook_for_test(gf::items::sretCall::kStableId, &f, 0) == KILN_OK);\n'
                        '        assert(f.gpr[2] == 9u);\n'
                        '        for (int i = 4; i < 16; ++i) assert(f.xmm[3][i] == 0x5A);\n'
                        '        assert(stk[0] == 0xDEAD0000BEEF0001ull);\n'
                        '        change.reset();\n'
                        '        auto ov = gf::items::equipItem::override_fn(1, [](gf::items::equipItem::OverrideEvent& ev) { ev.call_original(); });\n'
                        '        KilnCallFrame g{}; int out_buf = 0; g.gpr[0] = reinterpret_cast<uintptr_t>(&out_buf);\n'
                        '        g.gpr[2] = 12; g.gpr[3] = 0x7700000000000003ull;\n'
                        '        assert(api.invoke_hook_for_test(gf::items::equipItem::kStableId, &g, 0) == KILN_OK);\n'
                        '        assert(g.gpr[3] == 0x7700000000000003ull && g.rax == reinterpret_cast<uintptr_t>(&out_buf));\n'
                        '        ov.reset();\n'
                        '        // an OVERRIDE that passes a changed argument to the original and puts it back before it returns\n'
                        '        // leaves the frame as it came (the snapshot follows what call_original wrote)\n'
                        '        auto swap = gf::items::equipItem::override_fn(1, [](gf::items::equipItem::OverrideEvent& ev) {\n'
                        '            const auto keep = ev.equipSlot; ev.equipSlot = 9; ev.call_original(); ev.equipSlot = keep;\n'
                        '        });\n'
                        '        KilnCallFrame h{}; h.gpr[0] = reinterpret_cast<uintptr_t>(&out_buf); h.gpr[3] = 0x7700000000000003ull;\n'
                        '        assert(api.invoke_hook_for_test(gf::items::equipItem::kStableId, &h, 0) == KILN_OK);\n'
                        '        assert(g_mock.orig_seen_gpr3 == 9 && h.gpr[3] == 3);\n'
                        '    }\n'
                        '    // Test modify tap (scalar + f32) including dirty-bit changed-only writeback\n'
                        '    {\n'
                        '        // 1) Unmodified 32-bit damage preserves upper 32 bits of rax; untouched NaN preserves exact payload; -0.0f vs +0.0f writes!\n'
                        '        auto sub_noop = gf::combat::applyDamage::tap_damageMod::modify(1,\n'
                        '            [](gf::combat::applyDamage::tap_damageMod::ModifyEvent& ev) {\n'
                        '                assert(ev.damage == 100);\n'
                        '                // Leave ev.damage and ev.scale completely untouched\n'
                        '            });\n'
                        '        KilnRegisters regs{};\n'
                        '        regs.rax = 0xCAFEBABE00000064ull; // upper 32 bits non-zero, eax = 100\n'
                        '        uint32_t nan_bits = 0x7FC12345u;\n'
                        '        std::memcpy(regs.xmm1.bytes, &nan_bits, sizeof nan_bits);\n'
                        '        assert(gf::combat::applyDamage::tap_damageMod::trigger_for_test(regs, 0x99) == KILN_OK);\n'
                        '        assert(regs.rax == 0xCAFEBABE00000064ull);\n'
                        '        uint32_t nan_after = 0; std::memcpy(&nan_after, regs.xmm1.bytes, sizeof nan_after);\n'
                        '        assert(nan_after == 0x7FC12345u);\n'
                        '        sub_noop.reset();\n'
                        '        // 2) Modify ONLY float (+0.0f -> -0.0f): rax upper 32 bits stay intact while xmm1 sign bit updates\n'
                        '        auto sub_neg0 = gf::combat::applyDamage::tap_damageMod::modify(1,\n'
                        '            [](gf::combat::applyDamage::tap_damageMod::ModifyEvent& ev) {\n'
                        '                ev.scale = -0.0f;\n'
                        '            });\n'
                        '        float pos0 = 0.0f; std::memcpy(regs.xmm1.bytes, &pos0, sizeof pos0);\n'
                        '        assert(gf::combat::applyDamage::tap_damageMod::trigger_for_test(regs, 0x99) == KILN_OK);\n'
                        '        assert(regs.rax == 0xCAFEBABE00000064ull);\n'
                        '        uint32_t neg0_bits = 0; std::memcpy(&neg0_bits, regs.xmm1.bytes, sizeof neg0_bits);\n'
                        '        assert(neg0_bits == 0x80000000u);\n'
                        '        sub_neg0.reset();\n'
                        '        // 3) Modifying both damage and scale commits both\n'
                        '        auto sub = gf::combat::applyDamage::tap_damageMod::modify(1,\n'
                        '            [](gf::combat::applyDamage::tap_damageMod::ModifyEvent& ev) {\n'
                        '                assert(ev.damage == 100);\n'
                        '                ev.damage = 250;\n'
                        '                ev.scale = 2.5f;\n'
                        '            });\n'
                        '        regs.rax = 100;\n'
                        '        float s0 = 1.0f; std::memcpy(regs.xmm1.bytes, &s0, sizeof s0);\n'
                        '        assert(gf::combat::applyDamage::tap_damageMod::trigger_for_test(regs, 0x99) == KILN_OK);\n'
                        '        assert(regs.rax == 250);\n'
                        '        float s1 = 0.0f; std::memcpy(&s1, regs.xmm1.bytes, sizeof s1);\n'
                        '        assert(std::fabs(s1 - 2.5f) < 1e-5f);\n'
                        '    }\n'
                        '    // Test xmm128 (16-byte KilnXmm) read and write round-trip\n'
                        '    {\n'
                        '        static_assert(gf::combat::applyDamage::tap_memMutate::kMutatesMemory);\n'
                        '        static_assert(!gf::combat::applyDamage::tap_xmmGuid::kMutatesMemory);\n'
                        '        auto sub = gf::combat::applyDamage::tap_xmmGuid::modify(1,\n'
                        '            [](gf::combat::applyDamage::tap_xmmGuid::ModifyEvent& ev) {\n'
                        '                for (uint8_t i = 0; i < 16; ++i) {\n'
                        '                    assert(ev.guid.bytes[i] == static_cast<uint8_t>(0x10 + i));\n'
                        '                    assert(ev.strView.bytes[i] == static_cast<uint8_t>(0xA0 + i));\n'
                        '                    ev.guid.bytes[i] = static_cast<uint8_t>(0xF0 - i);\n'
                        '                }\n'
                        '            });\n'
                        '        KilnRegisters regs{};\n'
                        '        for (uint8_t i = 0; i < 16; ++i) {\n'
                        '            regs.xmm6.bytes[i] = static_cast<uint8_t>(0x10 + i);\n'
                        '            regs.xmm7.bytes[i] = static_cast<uint8_t>(0xA0 + i);\n'
                        '        }\n'
                        '        assert(gf::combat::applyDamage::tap_xmmGuid::trigger_for_test(regs, 0x77) == KILN_OK);\n'
                        '        for (uint8_t i = 0; i < 16; ++i) {\n'
                        '            assert(regs.xmm6.bytes[i] == static_cast<uint8_t>(0xF0 - i));\n'
                        '            assert(regs.xmm7.bytes[i] == static_cast<uint8_t>(0xA0 + i));\n'
                        '        }\n'
                        '    }\n'
                        '    // Test custom labels vs default labels on entry & tap subscriptions\n'
                        '    {\n'
                        '        auto s1 = gf::items::equipItem::observe(1, [](const gf::items::equipItem::Event&) {});\n'
                        '        assert(g_mock.last_sub_label == "items.equipItem");\n'
                        '        auto s2 = gf::items::equipItem::before(1, [](gf::items::equipItem::BeforeEvent&) {}, 10, 0, "custom/BeforeEquip");\n'
                        '        assert(g_mock.last_sub_label == "custom/BeforeEquip");\n'
                        '        auto s3 = gf::items::equipItem::after(&api, 1, [](gf::items::equipItem::AfterEvent&) {}, 5, 0, "custom/AfterEquip");\n'
                        '        assert(g_mock.last_sub_label == "custom/AfterEquip");\n'
                        '        auto s4 = gf::items::equipItem::override_fn(1, [](gf::items::equipItem::OverrideEvent&) {}, 0, 0, "custom/OverrideEquip");\n'
                        '        assert(g_mock.last_sub_label == "custom/OverrideEquip");\n'
                        '        auto t1 = gf::combat::applyDamage::tap_damageRaw::observe(1, [](const gf::combat::applyDamage::tap_damageRaw::Event&) {});\n'
                        '        assert(g_mock.last_tap_label == "combat.applyDamage.damageRaw");\n'
                        '        auto t2 = gf::combat::applyDamage::tap_damageRaw::observe(1, [](const gf::combat::applyDamage::tap_damageRaw::Event&) {}, 0, 0, "custom/DamageRaw");\n'
                        '        assert(g_mock.last_tap_label == "custom/DamageRaw");\n'
                        '        auto t3 = gf::combat::applyDamage::tap_damageMod::modify(1, [](gf::combat::applyDamage::tap_damageMod::ModifyEvent&) {}, 20, 0, "custom/DamageMod");\n'
                        '        assert(g_mock.last_tap_label == "custom/DamageMod");\n'
                        '    }\n'
                        '    // Test detail::value_changed across all supported primitive, pointer, and XMM types\n'
                        '    {\n'
                        '        using gf::detail::value_changed;\n'
                        '        assert(!value_changed(uint8_t{5}, uint8_t{5}) && value_changed(uint8_t{5}, uint8_t{6}));\n'
                        '        assert(!value_changed(uint16_t{5}, uint16_t{5}) && value_changed(uint16_t{5}, uint16_t{6}));\n'
                        '        assert(!value_changed(uint32_t{5}, uint32_t{5}) && value_changed(uint32_t{5}, uint32_t{6}));\n'
                        '        assert(!value_changed(uint64_t{5}, uint64_t{5}) && value_changed(uint64_t{5}, uint64_t{6}));\n'
                        '        assert(!value_changed(int8_t{-1}, int8_t{-1}) && value_changed(int8_t{-1}, int8_t{1}));\n'
                        '        assert(!value_changed(int16_t{-1}, int16_t{-1}) && value_changed(int16_t{-1}, int16_t{1}));\n'
                        '        assert(!value_changed(int32_t{-1}, int32_t{-1}) && value_changed(int32_t{-1}, int32_t{1}));\n'
                        '        assert(!value_changed(int64_t{-1}, int64_t{-1}) && value_changed(int64_t{-1}, int64_t{1}));\n'
                        '        assert(!value_changed(true, true) && value_changed(true, false));\n'
                        '        assert(!value_changed(0.0f, 0.0f) && value_changed(0.0f, -0.0f));\n'
                        '        assert(!value_changed(0.0, 0.0) && value_changed(0.0, -0.0));\n'
                        '        double dnan1 = 0.0, dnan2 = 0.0;\n'
                        '        uint64_t dnan_bits = 0x7FF8000012345678ull;\n'
                        '        std::memcpy(&dnan1, &dnan_bits, sizeof dnan1);\n'
                        '        std::memcpy(&dnan2, &dnan_bits, sizeof dnan2);\n'
                        '        assert(!value_changed(dnan1, dnan2));\n'
                        '        assert(!value_changed(static_cast<void*>(nullptr), static_cast<void*>(nullptr)));\n'
                        '        assert(value_changed(static_cast<void*>(nullptr), reinterpret_cast<void*>(0x10)));\n'
                        '        assert(!value_changed(static_cast<const void*>(nullptr), static_cast<const void*>(nullptr)));\n'
                        '        assert(value_changed(static_cast<const void*>(nullptr), reinterpret_cast<const void*>(0x10)));\n'
                        '        KilnXmm xa{}, xb{};\n'
                        '        assert(!value_changed(xa, xb));\n'
                        '        xb.bytes[15] = 1;\n'
                        '        assert(value_changed(xa, xb));\n'
                        '    }\n'
                        '    gf::bind(nullptr);\n'
                        '    return 0;\n'
                        '}\n',
                        encoding="utf-8",
                    )
                    exe = td / "harness"
                    compilers = [c for c in (shutil.which("clang++"), shutil.which("g++")) if c]
                    for comp in compilers:
                        for std in ("-std=c++20", "-std=c++23"):
                            res = subprocess.run(
                                [comp, std, "-Wall", "-Wextra", "-Werror", "-Wfloat-equal",
                                 f"-I{REPO / 'native' / 'core' / 'abi'}", f"-I{td}",
                                 str(harness), "-o", str(exe)],
                                capture_output=True, text=True,
                            )
                            self.assertEqual(res.returncode, 0, f"{comp} {std} compile failed:\n{res.stderr}")
                        run_res = subprocess.run([str(exe)], capture_output=True, text=True)
                        self.assertEqual(run_res.returncode, 0, f"{comp} harness failed:\n{run_res.stderr}")
                    # Also compile a standalone per-area include without umbrella game_functions.g.h
                    area_tu = td / "area_only.cpp"
                    area_tu.write_text('#include "game_functions/combat.g.h"\nint main() { return kiln::gate::functions::combat::applyDamage::tap_xmmGuid::kTapIndex == 2u ? 0 : 1; }\n', encoding="utf-8")
                    res_area = subprocess.run(
                        [cxx, "-std=c++20", "-Wall", "-Wextra", "-Werror", "-Wfloat-equal",
                         f"-I{REPO / 'native' / 'core' / 'abi'}", f"-I{td}",
                         str(area_tu), "-o", str(td / "area_only")],
                        capture_output=True, text=True,
                    )
                    self.assertEqual(res_area.returncode, 0, f"standalone area compile failed:\n{res_area.stderr}")
        finally:
            t.close()

    def test_regmap_check_wants_no_rows(self):
        t = make_tree()
        try:
            (t.root / "regmap" / "common").mkdir(parents=True)
            (t.root / "regmap" / "common" / "gameFunctions.json").write_text(
                json.dumps({"registry": "gameFunctions", "rows": {}})
            )
            errs = [e for e in regmap_check.check(t.root, None).errors if e.startswith("gameFunctions")]
            self.assertTrue(any("function registry has no regmap rows" in e for e in errs), errs)
            (t.root / "regmap" / "common" / "gameFunctions.json").unlink()
            errs = [e for e in regmap_check.check(t.root, None).errors if e.startswith("gameFunctions")]
            self.assertEqual(errs, [])
        finally:
            t.close()

    def test_hooks_cs_codegen_only_advanced_and_clean_docs(self):
        s = copy.deepcopy(SAMPLE)
        # Add an advanced entry with raw sigdb symbol and hex RVA in doc to ensure C# XML summary stays clean
        s["entries"].append({
            "id": "combat.calcHit",
            "displayName": "Calculate Hit",
            "side": "server",
            "thread": "serverTick",
            "symbol": "server/OnlyFunc",
            "callingConvention": "win64",
            "stability": "advanced",
            "modes": ["call", "override"],
            "doc": "Computes hit result via server/OnlyFunc at 0x14001234 (native/services/combat/hit.cpp).",
            "params": [],
            "returns": "void",
        })
        t = make_tree(s)
        try:
            lock = rg.update_lock(t.root)
            m = rg.load(t.root)
            out = rg.render(m, lock)
            cs_rel = f"{rg.HOOKS_CS_DIR}/GameFunctions.gen.cs"
            self.assertIn(cs_rel, out)
            cs = out[cs_rel]
            self.assertIn("public static class Combat", cs)
            self.assertIn("public static class Items", cs)
            self.assertNotIn("public static class Ui", cs)
            self.assertIn("CalcHit", cs)
            self.assertIn("EquipItem", cs)
            self.assertNotIn("ApplyDamage", cs)
            self.assertNotIn("SretCall", cs)
            self.assertNotIn("GameUiFrame", cs)
            self.assertNotIn("RecordFrame", cs)
            for line in cs.splitlines():
                if line.lstrip().startswith("///"):
                    self.assertNotIn("server/OnlyFunc", line)
                    self.assertNotIn("0x14001234", line)
                    self.assertNotIn("native/services/", line)
                    self.assertNotIn("\u2014", line)
        finally:
            t.close()

    def test_docs_page_prose_names_no_game_internals(self):
        # docs/kiln/modding/registries/*.md is published (tools/docs-site/docfx.json): an entry's doc prose gets the C#
        # summary's scrub (no source paths, hex addresses or offsets, keen:: names), and a sentence that still names
        # something of the game's is left out; the internal page (docs/re/) keeps the doc as written
        s = copy.deepcopy(SAMPLE)
        s["entries"].append({
            "id": "combat.calcHit",
            "displayName": "Calculate Hit",
            "side": "server",
            "thread": "serverTick",
            "symbol": "server/OnlyFunc",
            "callingConvention": "win64",
            "stability": "advanced",
            "modes": ["call", "override"],
            "doc": "Computes hit result via server/OnlyFunc at 0x14001234 into a keen::HitResult at +0x30 "
                   "(native/services/combat/hit.cpp), clearing its 0x30-byte scratch at state + 0x90b80. "
                   "Entry-hooked via RawHook in combat.cpp. Returns the hit count in rax; reads server/OtherSym first.",
            "params": [],
            "returns": "void",
        })
        t = make_tree(s)
        try:
            lock = rg.update_lock(t.root)
            out = rg.render(rg.load(t.root), lock)
            doc_md = out[f"{rg.DOCS}/gameFunctions.md"]
            section = doc_md[doc_md.index("### `combat.calcHit`"):]
            self.assertEqual("Computes hit result into a hit result, clearing its 48-byte scratch at state.",
                             section.splitlines()[2])
            self.assertNotIn("server/OnlyFunc", doc_md)
            self.assertNotIn("RawHook", doc_md)
            self.assertNotIn("server/OtherSym", doc_md)
            internal = out[rg.GATE_FUNCTIONS_INTERNAL_DOC]
            self.assertIn("| `server/OnlyFunc` |", internal)
            self.assertIn("Entry-hooked via RawHook in combat.cpp.", internal)
            cs = out[f"{rg.HOOKS_CS_DIR}/GameFunctions.gen.cs"]
            self.assertIn("/// <summary>Calculate Hit (combat.calcHit). Computes hit result into a hit result, clearing its "
                          "48-byte scratch at state.", cs)
        finally:
            t.close()

    # What the public page must never show (the registry principle; coordinator 2026-12-10): registers, keen:: names,
    # the calling convention, or any catalog symbol. Kept apart from the generator's own word list on purpose.
    PUBLIC_REGS = re.compile(r"(?i)\b(?:[re]?[abcd]x|[re]?[sd]i|[re]?[sb]p|r(?:8|9|1[0-5])[dwb]?|xmm\d+)\b")

    def assert_public_page_clean(self, page, catalog):
        self.assertIsNone(self.PUBLIC_REGS.search(page), self.PUBLIC_REGS.search(page) and self.PUBLIC_REGS.search(page).group(0))
        self.assertNotIn("keen::", page)
        self.assertNotRegex(page, r"(?i)\bwin64\b")
        self.assertNotIn("native/", page)
        for e in catalog["entries"]:
            for sym in [e["symbol"]] + [t["symbol"] for t in (e.get("taps") or [])]:
                self.assertNotRegex(page, r"(?<![\w/])" + re.escape(sym) + r"(?![\w/])", f"{e['id']} names {sym}")

    def test_public_page_names_no_symbol_register_or_game_type(self):
        t = make_tree(copy.deepcopy(SAMPLE))
        try:
            lock = rg.update_lock(t.root)
            out = rg.render(rg.load(t.root), lock)
            page = out[f"{rg.DOCS}/gameFunctions.md"]
            internal = out[rg.GATE_FUNCTIONS_INTERNAL_DOC]
            self.assert_public_page_clean(page, SAMPLE)
            self.assertIn("At `INT32_MIN`, Kiln's own observers run closest to the game", page)
            self.assertIn("their before handlers run last and their after handlers run first", page)
            # service and advanced tiers only; kinds, accessors and write masks instead of types and registers
            self.assertIn("### `items.equipItem`", page)
            self.assertNotIn("ui.recordFrame", page)
            self.assertIn("- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `tx`: pointer (ArgInt), 2 `fromSlot`: "
                          "slot id (ArgInt), 3 `equipSlot`: enum (ArgInt)", page)
            self.assertIn("| `damageMod` | modify | yes | `combat.damage_calc` | damage, scale | damage, scale | `0x10002` |",
                          page)
            self.assertIn("- Side and thread: both, jobWorker", page)
            # the internal page keeps all of it
            for word in ("`combat/DamageMod`", "(rcx)", "keen::EquipmentSlot", "win64", "ui.recordFrame"):
                self.assertIn(word, internal)
        finally:
            t.close()

    def test_shipped_public_page_names_no_game_internals(self):
        catalog = json.loads((REPO / "schema/registry/gameFunctions.json").read_text(encoding="utf-8"))
        self.assert_public_page_clean((REPO / rg.DOCS / "gameFunctions.md").read_text(encoding="utf-8"), catalog)
        self.assertTrue((REPO / rg.GATE_FUNCTIONS_INTERNAL_DOC).is_file())

    def test_shipped_game_functions_schema(self):
        m = rg.load(REPO)
        self.assertEqual([e for e in m.errors if e.startswith("gameFunctions")], [])
        self.assertIn("gameFunctions", m.registries)
        reg = m.registries["gameFunctions"]
        self.assertTrue(reg.function)
        ids = [r.path for r in reg.rows]
        for expected in ("ui.gameUiFrame", "ui.recordFrame", "ui.dispatchCommand", "ui.commandLoop",
                         "items.equipItem", "combat.applyDamage"):
            self.assertIn(expected, ids)

    def test_p8_p9_p10_p11_p12_codegen_and_behavior(self):
        # P8: direct Win64 eligibility checks
        s = copy.deepcopy(SAMPLE)
        t = make_tree(s)
        try:
            lock = rg.update_lock(t.root)
            m = rg.load(t.root)
            reflected = rg._load_reflected_types(t.root)
            entries = {r.path: r.spec for r in m.registries["gameFunctions"].rows}
            self.assertTrue(rg._gf_can_direct_win64(entries["items.equipItem"], reflected))
            self.assertFalse(rg._gf_can_direct_win64(entries["items.sretCall"], reflected))

            bad_cc = copy.deepcopy(entries["items.equipItem"])
            bad_cc["callingConvention"] = "custom"
            self.assertFalse(rg._gf_can_direct_win64(bad_cc, reflected))

            bad_reg = copy.deepcopy(entries["items.equipItem"])
            bad_reg["params"][0]["reg"] = "r10"
            self.assertFalse(rg._gf_can_direct_win64(bad_reg, reflected))

            bad_flt_reg = copy.deepcopy(entries["items.equipItem"])
            bad_flt_reg["params"][1] = {"name": "f", "type": "f32", "reg": "rdx"}
            self.assertFalse(rg._gf_can_direct_win64(bad_flt_reg, reflected))

            extra_stack = copy.deepcopy(entries["items.equipItem"])
            extra_stack["stackArgs"] = 2
            self.assertFalse(rg._gf_can_direct_win64(extra_stack, reflected))

            out = rg.render(m, lock)
            common_h = out[rg.GATE_FUNCTIONS_ABI_COMMON]
            items_h = out[f"{rg.GATE_FUNCTIONS_ABI_DIR}/items.g.h"]
            combat_h = out[f"{rg.GATE_FUNCTIONS_ABI_DIR}/combat.g.h"]

            # P8: common.g.h Win64 direct-call fast path + leaf SEH + header.size fallback
            self.assertIn("#include <excpt.h>", common_h)
            self.assertIn("api->prepare_call", common_h)
            self.assertIn("api->note_call_fault", common_h)
            self.assertIn("KILN_GF_ERR_USE_SLOW_CALL", common_h)
            self.assertIn("KILN_GF_ERR_FAULTED", common_h)
            self.assertIn("_exception_code()", common_h)
            self.assertIn("EXCEPTION_EXECUTE_HANDLER", common_h)
            self.assertIn("offsetof(KilnGateFunctionsApi, note_call_fault)", common_h)
            # items.equipItem uses DirectWin64=true, items.sretCall uses DirectWin64=false
            eq_section = items_h[items_h.index("namespace items::equipItem {"):items_h.index("namespace items::sretCall {")]
            sret_section = items_h[items_h.index("namespace items::sretCall {"):]
            self.assertIn("detail::call_impl<void*, 0, true>", eq_section)
            self.assertIn("detail::call_ex_impl<void*, 0, true>", eq_section)
            self.assertIn("detail::call_impl<void*, 1, false>", sret_section)
            self.assertIn("detail::call_ex_impl<void*, 1, false>", sret_section)

            # P9: lock-free address / tap_address with header.size fallback
            self.assertIn("offsetof(KilnGateFunctionsApi, address) + sizeof(api->address)", common_h)
            self.assertIn("api->address(stable_id)", common_h)
            self.assertIn("offsetof(KilnGateFunctionsApi, tap_address) + sizeof(api->tap_address)", common_h)
            self.assertIn("api->tap_address(stable_id, tap_index)", common_h)

            # P10: generated taps pass KILN_GF_SUB_TYPED_ISOLATED
            self.assertIn("KILN_GF_SUB_TYPED_ISOLATED", common_h)

            # P11: namespace-scope inline constinit g_api, no function-local static atomic
            self.assertIn("inline constinit std::atomic<const KilnGateFunctionsApi*> g_api{nullptr};", common_h)
            self.assertNotIn("static std::atomic<const KilnGateFunctionsApi*>", common_h)

            # P12: dead orig_*_ = store removed from BeforeEvent::flush_(), kept in OverrideEvent::flush_()
            be_block = eq_section[eq_section.index("struct BeforeEvent {"):eq_section.index("struct AfterEvent {")]
            ov_block = eq_section[eq_section.index("struct OverrideEvent {"):eq_section.index("inline CallResult<void*> call(")]
            self.assertNotRegex(be_block, r"orig_[A-Za-z0-9_]+_\s*=")
            self.assertIn("orig_equipSlot_ = equipSlot;", ov_block)
            self.assertIn("std::is_empty_v<DecayFn>", common_h)
            # The stateless path makes a fresh DecayFn{} per call: only for trivial empty callables (both impls).
            self.assertEqual(common_h.count("std::is_trivially_default_constructible_v<DecayFn>"), 2)
            self.assertEqual(common_h.count("std::is_trivially_destructible_v<DecayFn>"), 2)
            self.assertNotIn("std::is_default_constructible_v<DecayFn>", common_h)
            self.assertIn("subscribe_nttp_impl", common_h)
            self.assertIn("subscribe_tap_nttp_impl", common_h)

            # Compile and execute a C++20/C++23 host harness testing P9, P10, P11, P12 end-to-end
            compilers = [c for c in (shutil.which("clang++"), shutil.which("g++")) if c]
            if compilers:
                with tempfile.TemporaryDirectory(prefix="gf-p8-12-") as td:
                    td = Path(td)
                    (td / "game_functions").mkdir()
                    (td / "game_functions.g.h").write_text(out[rg.GATE_FUNCTIONS_ABI], encoding="utf-8")
                    for rel in (rg.GATE_FUNCTIONS_ABI_COMMON,
                                f"{rg.GATE_FUNCTIONS_ABI_DIR}/combat.g.h",
                                f"{rg.GATE_FUNCTIONS_ABI_DIR}/items.g.h",
                                f"{rg.GATE_FUNCTIONS_ABI_DIR}/ui.g.h"):
                        (td / "game_functions" / Path(rel).name).write_text(out[rel], encoding="utf-8")
                    harness = td / "p12_harness.cpp"
                    harness.write_text(
                        '#include <cassert>\n'
                        '#include <cmath>\n'
                        '#include <cstdint>\n'
                        '#include <cstring>\n'
                        '#include <string>\n'
                        '#include "game_functions.g.h"\n'
                        'namespace gf = kiln::gate::functions;\n'
                        'struct M {\n'
                        '    int addr_calls = 0, tap_addr_calls = 0, info_calls = 0, tap_info_calls = 0;\n'
                        '    KilnGameFuncFn sub_fn = nullptr; void* sub_user = nullptr;\n'
                        '    KilnGameFuncDestroyFn sub_dtor = nullptr; KilnGameFuncDisabledFn sub_dis = nullptr;\n'
                        '    uint32_t sub_flags = 0; int32_t sub_prio = 0; std::string sub_label;\n'
                        '    KilnGameTapFn tap_fn = nullptr; void* tap_user = nullptr;\n'
                        '    KilnGameFuncDestroyFn tap_dtor = nullptr; KilnGameFuncDisabledFn tap_dis = nullptr;\n'
                        '    uint32_t tap_flags = 0; int32_t tap_prio = 0; std::string tap_label;\n'
                        '    int orig_calls = 0;\n'
                        '    int dtor_calls = 0;\n'
                        '};\n'
                        'static M g;\n'
                        'static uintptr_t KILN_CALL m_addr(uint32_t) { ++g.addr_calls; return 0x1400AAA0ull; }\n'
                        'static uintptr_t KILN_CALL m_tap_addr(uint32_t, uint32_t) { ++g.tap_addr_calls; return 0x1400BBB0ull; }\n'
                        'static KilnResult KILN_CALL m_info(uint32_t sid, KilnGameFuncInfo* out) {\n'
                        '    ++g.info_calls; std::memset(out, 0, sizeof(*out)); out->size = sizeof(*out);\n'
                        '    out->stable_id = sid; out->state = KILN_GF_STATE_RESOLVED; out->address = 0x14001110ull; return KILN_OK;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_tap_info(uint32_t sid, uint32_t ti, KilnGameFuncTapInfo* out) {\n'
                        '    ++g.tap_info_calls; std::memset(out, 0, sizeof(*out)); out->size = sizeof(*out);\n'
                        '    out->func_id = sid; out->tap_index = ti; out->state = KILN_GF_STATE_HOOKED; out->address = 0x14002220ull; return KILN_OK;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_sub(KilnOwner, const KilnGameFuncSubDesc* d, KilnGameFuncFn fn, void* u, KilnHandle* out) {\n'
                        '    g.sub_fn = fn; g.sub_user = u; g.sub_dtor = d->destroy_user; g.sub_dis = d->on_disabled;\n'
                        '    g.sub_flags = d->flags; g.sub_prio = d->priority;\n'
                        '    g.sub_label = d->label.ptr ? std::string(d->label.ptr, d->label.len) : std::string();\n'
                        '    *out = 11; return KILN_OK;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_sub_tap(KilnOwner, const KilnGameFuncTapDesc* d, KilnGameTapFn fn, void* u, KilnHandle* out) {\n'
                        '    g.tap_fn = fn; g.tap_user = u; g.tap_dtor = d->destroy_user; g.tap_dis = d->on_disabled;\n'
                        '    g.tap_flags = d->flags; g.tap_prio = d->priority;\n'
                        '    g.tap_label = d->label.ptr ? std::string(d->label.ptr, d->label.len) : std::string();\n'
                        '    *out = 22; return KILN_OK;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_unsub(KilnHandle h) {\n'
                        '    if (h == 11 && g.sub_dtor) { g.sub_dtor(g.sub_user); g.sub_dtor = nullptr; ++g.dtor_calls; }\n'
                        '    if (h == 22 && g.tap_dtor) { g.tap_dtor(g.tap_user); g.tap_dtor = nullptr; ++g.dtor_calls; }\n'
                        '    return KILN_OK;\n'
                        '}\n'
                        'static KilnResult KILN_CALL m_call_orig(KilnGameFuncCall* c) {\n'
                        '    ++g.orig_calls; c->flags |= KILN_GF_CALL_ORIG_CALLED; c->frame->rax = c->frame->gpr[0]; return KILN_OK;\n'
                        '}\n'
                        'static int g_fn_hits = 0;\n'
                        'namespace {\n'
                        'void nttp_observe(const gf::items::equipItem::Event& ev) { if (ev.equipSlot == 4) ++g_fn_hits; }\n'
                        'void nttp_before(gf::items::equipItem::BeforeEvent& ev) { ++g_fn_hits; ev.equipSlot = 9; }\n'
                        'void nttp_after(gf::items::equipItem::AfterEvent& ev) { if (!ev.unwinding()) ++g_fn_hits; }\n'
                        'void nttp_override(gf::items::equipItem::OverrideEvent& ev) {\n'
                        '    ++g_fn_hits; ev.equipSlot = 8; ev.call_original(); ev.equipSlot = 4;\n'
                        '}\n'
                        'void nttp_tap_obs(const gf::combat::applyDamage::tap_damageRaw::Event& ev) { if (ev.rawSum == 77) ++g_fn_hits; }\n'
                        'void nttp_tap_mod(gf::combat::applyDamage::tap_damageMod::ModifyEvent& ev) { ++g_fn_hits; ev.damage = 333; }\n'
                        '// Empty but not trivial: its constructor and destructor count, so a fresh one per call would show.\n'
                        'int g_life_ctor = 0, g_life_dtor = 0, g_life_calls = 0;\n'
                        'struct LifeBefore {\n'
                        '    LifeBefore() { ++g_life_ctor; }\n'
                        '    LifeBefore(const LifeBefore&) { ++g_life_ctor; }\n'
                        '    LifeBefore(LifeBefore&&) noexcept { ++g_life_ctor; }\n'
                        '    ~LifeBefore() { ++g_life_dtor; }\n'
                        '    void operator()(gf::items::equipItem::BeforeEvent&) const { ++g_life_calls; }\n'
                        '};\n'
                        'struct LifeTap {\n'
                        '    LifeTap() { ++g_life_ctor; }\n'
                        '    LifeTap(const LifeTap&) { ++g_life_ctor; }\n'
                        '    LifeTap(LifeTap&&) noexcept { ++g_life_ctor; }\n'
                        '    ~LifeTap() { ++g_life_dtor; }\n'
                        '    void operator()(const gf::combat::applyDamage::tap_damageRaw::Event&) const { ++g_life_calls; }\n'
                        '};\n'
                        '}\n'
                        'int main() {\n'
                        '    KilnGateFunctionsApi api{};\n'
                        '    api.header = {sizeof(api), KILN_GATE_FUNCTIONS_VERSION};\n'
                        '    api.info = &m_info; api.tap_info = &m_tap_info;\n'
                        '    api.address = &m_addr; api.tap_address = &m_tap_addr;\n'
                        '    api.subscribe = &m_sub; api.subscribe_tap = &m_sub_tap; api.unsubscribe = &m_unsub;\n'
                        '    api.call_original = &m_call_orig;\n'
                        '    gf::bind(&api);\n'
                        '    // P9: lock-free address() / tap_address() bypass info() / tap_info()\n'
                        '    assert(gf::items::equipItem::address() == 0x1400AAA0ull);\n'
                        '    assert(g.addr_calls == 1 && g.info_calls == 0);\n'
                        '    assert(gf::combat::applyDamage::tap_damageRaw::address() == 0x1400BBB0ull);\n'
                        '    assert(g.tap_addr_calls == 1 && g.tap_info_calls == 0);\n'
                        '    // P9 fallback: older 176B table falls back to info() / tap_info()\n'
                        '    KilnGateFunctionsApi old_api = api;\n'
                        '    old_api.header.size = offsetof(KilnGateFunctionsApi, tap_state) + sizeof(old_api.tap_state);\n'
                        '    assert(gf::items::equipItem::address(&old_api) == 0x14001110ull && g.info_calls == 1 && g.addr_calls == 1);\n'
                        '    assert(gf::combat::applyDamage::tap_damageRaw::address(&old_api) == 0x14002220ull && g.tap_info_calls == 1 && g.tap_addr_calls == 1);\n'
                        '    // P10: generated taps pass KILN_GF_SUB_TYPED_ISOLATED on 208B table, omitted on legacy 176B table\n'
                        '    {\n'
                        '        auto s1 = gf::combat::applyDamage::tap_damageRaw::observe(1, [](const auto&) {});\n'
                        '        assert((g.tap_flags & KILN_GF_SUB_TYPED_ISOLATED) != 0);\n'
                        '        assert(g.tap_user == nullptr && g.tap_dtor == nullptr);\n'
                        '        auto s2 = gf::combat::applyDamage::tap_damageMod::modify(1, [](auto& ev) { ev.damage = 55; });\n'
                        '        assert((g.tap_flags & KILN_GF_SUB_TYPED_ISOLATED) != 0);\n'
                        '        assert(g.tap_user == nullptr && g.tap_dtor == nullptr);\n'
                        '        KilnRegisters regs{}; regs.rax = 10; regs.rbx = 0xDEADBEEFull; regs.rcx = 0x12345678ull;\n'
                        '        g.tap_fn(&regs, 0, g.tap_user);\n'
                        '        assert(regs.rax == 55 && regs.rbx == 0xDEADBEEFull && regs.rcx == 0x12345678ull);\n'
                        '        auto s_old = gf::combat::applyDamage::tap_damageRaw::observe(&old_api, 1, [](const auto&) {});\n'
                        '        assert((g.tap_flags & KILN_GF_SUB_TYPED_ISOLATED) == 0);\n'
                        '    }\n'
                        '    // P12: stateless lambdas on entry hooks do zero heap allocation\n'
                        '    {\n'
                        '        auto s_obs = gf::items::equipItem::observe(1, [](const auto&) { ++g_fn_hits; });\n'
                        '        assert(g.sub_user == nullptr && g.sub_dtor == nullptr);\n'
                        '        auto s_bef = gf::items::equipItem::before(1, [](auto& ev) { ev.equipSlot = 6; });\n'
                        '        assert(g.sub_user == nullptr && g.sub_dtor == nullptr);\n'
                        '        KilnCallFrame f{}; f.gpr[3] = 2;\n'
                        '        KilnGameFuncCall c{sizeof(c), 0, gf::items::equipItem::kStableId, 0, &f, 0, 11, nullptr};\n'
                        '        g.sub_fn(&c, g.sub_user);\n'
                        '        assert(f.gpr[3] == 6);\n'
                        '        auto s_aft = gf::items::equipItem::after(1, [](auto&) { ++g_fn_hits; });\n'
                        '        assert(g.sub_user == nullptr && g.sub_dtor == nullptr);\n'
                        '        // Capturing lambda allocates box and invokes dtor on reset\n'
                        '        int cap = 0;\n'
                        '        const int prev_dtors = g.dtor_calls;\n'
                        '        {\n'
                        '            auto s_cap = gf::items::equipItem::before(1, [&](auto&) { ++cap; });\n'
                        '            assert(g.sub_user != nullptr && g.sub_dtor != nullptr);\n'
                        '            g.sub_fn(&c, g.sub_user);\n'
                        '            assert(cap == 1);\n'
                        '        }\n'
                        '        assert(g.dtor_calls == prev_dtors + 1);\n'
                        '        // An empty callable with a non-trivial constructor/destructor is boxed like a stateful one: made\n'
                        '        // once at subscribe, never per call, and destroyed on unsubscribe (entry and tap)\n'
                        '        {\n'
                        '            auto s_life = gf::items::equipItem::before(1, LifeBefore{});\n'
                        '            assert(g.sub_user != nullptr && g.sub_dtor != nullptr);\n'
                        '            const int ctors = g_life_ctor, dtors = g_life_dtor;\n'
                        '            g.sub_fn(&c, g.sub_user);\n'
                        '            g.sub_fn(&c, g.sub_user);\n'
                        '            assert(g_life_calls == 2 && g_life_ctor == ctors && g_life_dtor == dtors);\n'
                        '            auto t_life = gf::combat::applyDamage::tap_damageRaw::observe(1, LifeTap{});\n'
                        '            assert(g.tap_user != nullptr && g.tap_dtor != nullptr);\n'
                        '            const int tctors = g_life_ctor, tdtors = g_life_dtor;\n'
                        '            KilnRegisters lregs{};\n'
                        '            g.tap_fn(&lregs, 0, g.tap_user);\n'
                        '            assert(g_life_calls == 3 && g_life_ctor == tctors && g_life_dtor == tdtors);\n'
                        '        }\n'
                        '        assert(g_life_ctor == g_life_dtor);\n'
                        '    }\n'
                        '    // P12: NTTP <&fn> overloads for observe, before, after, override_fn, tap observe, tap modify\n'
                        '    {\n'
                        '        g_fn_hits = 0;\n'
                        '        KilnCallFrame f{}; int out_buf = 0; f.gpr[0] = reinterpret_cast<uintptr_t>(&out_buf); f.gpr[3] = 4;\n'
                        '        KilnGameFuncCall c{sizeof(c), 0, gf::items::equipItem::kStableId, 0, &f, 0, 11, nullptr};\n'
                        '        // Bound form including literal 0 owner with 1..4 args (no ambiguity with api_ptr!)\n'
                        '        auto n0 = gf::items::equipItem::observe<&nttp_observe>(0);\n'
                        '        assert(g.sub_user == nullptr && g.sub_dtor == nullptr && g.sub_label == "items.equipItem");\n'
                        '        g.sub_fn(&c, g.sub_user); assert(g_fn_hits == 1);\n'
                        '        auto n1 = gf::items::equipItem::before<&nttp_before>(0, 10, 0, "nttp/before");\n'
                        '        assert(g.sub_user == nullptr && g.sub_dtor == nullptr && g.sub_prio == 10 && g.sub_label == "nttp/before");\n'
                        '        g.sub_fn(&c, g.sub_user); assert(g_fn_hits == 2 && f.gpr[3] == 9);\n'
                        '        auto n2 = gf::items::equipItem::before<&nttp_before>(0, 5, 0);\n'
                        '        assert(g.sub_prio == 5);\n'
                        '        auto n3 = gf::items::equipItem::after<&nttp_after>(&api, 1, -2, 0, "nttp/after");\n'
                        '        assert(g.sub_user == nullptr && g.sub_dtor == nullptr && g.sub_prio == -2 && g.sub_label == "nttp/after");\n'
                        '        g.sub_fn(&c, g.sub_user); assert(g_fn_hits == 3);\n'
                        '        // override_fn<&fn> with explicit api even when bound() == nullptr\n'
                        '        gf::bind(nullptr);\n'
                        '        auto n4 = gf::items::equipItem::override_fn<&nttp_override>(&api, 1, 0, 0, "nttp/ov");\n'
                        '        assert(g.sub_dtor == nullptr);\n'
                        '        f.gpr[3] = 4;\n'
                        '        g.sub_fn(&c, g.sub_user);\n'
                        '        assert(g_fn_hits == 4 && g.orig_calls == 1 && f.gpr[3] == 4 && f.rax == reinterpret_cast<uintptr_t>(&out_buf));\n'
                        '        gf::bind(&api);\n'
                        '        // NTTP with on_disabled\n'
                        '        KilnHandle disabled_h = 0;\n'
                        '        {\n'
                        '            auto n5 = gf::items::equipItem::before<&nttp_before>(1, 0, 0, nullptr, [&](KilnHandle h) { disabled_h = h; });\n'
                        '            assert(g.sub_user != nullptr && g.sub_dtor != nullptr && g.sub_dis != nullptr);\n'
                        '            g.sub_dis(11, g.sub_user);\n'
                        '            assert(disabled_h == 11);\n'
                        '        }\n'
                        '        // Tap NTTP observe & modify (bound + explicit api + literal 0 owner + KILN_GF_SUB_TYPED_ISOLATED)\n'
                        '        auto t1 = gf::combat::applyDamage::tap_damageRaw::observe<&nttp_tap_obs>(0, 3, 0, "nttp/tap_obs");\n'
                        '        assert(g.tap_user == nullptr && g.tap_dtor == nullptr && (g.tap_flags & KILN_GF_SUB_TYPED_ISOLATED) != 0 && g.tap_prio == 3);\n'
                        '        KilnRegisters regs{}; regs.rax = 77;\n'
                        '        g.tap_fn(&regs, 0, g.tap_user); assert(g_fn_hits == 5);\n'
                        '        auto t2 = gf::combat::applyDamage::tap_damageMod::modify<&nttp_tap_mod>(&api, 1, 7, 0, "nttp/tap_mod");\n'
                        '        assert(g.tap_user == nullptr && g.tap_dtor == nullptr && (g.tap_flags & KILN_GF_SUB_TYPED_ISOLATED) != 0 && g.tap_prio == 7);\n'
                        '        g.tap_fn(&regs, 0, g.tap_user); assert(g_fn_hits == 6 && regs.rax == 333);\n'
                        '        KilnHandle tap_dis_h = 0;\n'
                        '        {\n'
                        '            auto t3 = gf::combat::applyDamage::tap_damageMod::modify<&nttp_tap_mod>(1, 0, 0, nullptr, [&](KilnHandle h) { tap_dis_h = h; });\n'
                        '            assert(g.tap_user != nullptr && g.tap_dtor != nullptr && g.tap_dis != nullptr);\n'
                        '            g.tap_dis(22, g.tap_user);\n'
                        '            assert(tap_dis_h == 22);\n'
                        '        }\n'
                        '    }\n'
                        '    gf::bind(nullptr);\n'
                        '    return 0;\n'
                        '}\n',
                        encoding="utf-8",
                    )
                    for ci, comp in enumerate(compilers):
                        for std in ("-std=c++20", "-std=c++23"):
                            # One binary per compiler and standard, each run: the C++20 build is tested too.
                            exe = td / f"p12_harness_{ci}_{std.removeprefix('-std=').replace('+', 'x')}"
                            res = subprocess.run(
                                [comp, std, "-Wall", "-Wextra", "-Werror", "-Wfloat-equal",
                                 f"-I{REPO / 'native' / 'core' / 'abi'}", f"-I{td}",
                                 str(harness), "-o", str(exe)],
                                capture_output=True, text=True,
                            )
                            self.assertEqual(res.returncode, 0, f"{comp} {std} compile failed:\n{res.stderr}")
                            run_res = subprocess.run([str(exe)], capture_output=True, text=True)
                            self.assertEqual(run_res.returncode, 0, f"{comp} {std} p12_harness failed:\n{run_res.stderr}")
        finally:
            t.close()


if __name__ == "__main__":
    unittest.main()
