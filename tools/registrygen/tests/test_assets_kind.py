#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Tests of registrygen's assets kind (the Gate's asset registry, DESIGN 6.1): a schema with "kind": "assets" and key "asset" is
checked by its own rules (layers or read-only fields, no holds, saves, entries, ids, raw paths or regmap rows), gets ids.lock rows
marked "assets", kiln.assets' binder descriptors (gate_assets_schema.g.h, apart from the instance kinds' gate_schema.g.h),
Kiln.Gate's GateField<T> statics and a page, and never reaches the definitions outputs (schema.g.h, Kiln.Registry, the data-pack
section schema, the hints). The shipped schema/registry/assets.json loads and is current.

    python3 -I tools/registrygen/tests/test_assets_kind.py        (exit 0 = every test passed)
"""
import copy
import json
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
sys.path.insert(0, str(HERE.parent))
sys.path.insert(0, str(HERE))

import registrygen as rg  # noqa: E402
import regmap_check  # noqa: E402
from test_registrygen import MINI, Tree  # noqa: E402

ASSETS = {
    "registrySchema": 1, "registry": "assets", "typeName": "AssetRegistry", "version": "0.1.0", "stability": "experimental",
    "experimentalId": "KILNX032", "doc": "References to assets.", "kind": "assets", "key": "asset",
    "fields": {
        "kind": {"type": "enum", "values": ["model", "texture"], "readOnly": True, "applies": "restart"},
        "override": {"type": "ref", "registry": "assets", "ops": "set", "applies": "restart", "doc": "A layer."},
        "layers": {"type": "int", "min": 0, "max": 1000, "readOnly": True, "applies": "now"},
        "usedBy": {"type": "list", "of": {"type": "ref", "registry": "assets"}, "readOnly": True, "applies": "now"},
        "loaded": {"type": "int", "min": -9223372036854775808, "max": 9223372036854775807, "readOnly": True, "applies": "now"},
    },
}


class AssetsKind(unittest.TestCase):
    def tree(self, schema=None):
        t = Tree(MINI)
        t.write(schema or ASSETS, "assets")
        return t

    def errors_of(self, schema):
        t = self.tree(schema)
        try:
            return rg.load(t.root).errors
        finally:
            t.close()

    def test_a_good_asset_registry_loads(self):
        self.assertEqual(self.errors_of(ASSETS), [])
        t = self.tree()
        try:
            m = rg.load(t.root)
            reg = m.registries["assets"]
            self.assertTrue(reg.assets)
            self.assertFalse(reg.instance)
            self.assertFalse(m.registries["things"].assets)
            self.assertEqual({r.path: r.applies for r in reg.rows}["override"], "restart")
        finally:
            t.close()

    def test_its_own_rules(self):
        def bad(change, needle):
            s = copy.deepcopy(ASSETS)
            change(s)
            errs = self.errors_of(s)
            self.assertTrue(any(needle in e for e in errs), f"{needle!r} not in {errs}")
        bad(lambda s: s.update(key="entity"), "key is asset")
        bad(lambda s: s.pop("key"), '"key" is missing')
        bad(lambda s: s.update(entry={"add": True, "remove": False}), 'unknown key "entry"')
        bad(lambda s: s.update(ids={"game": "game:x", "mod": "m:x", "rule": "r"}), 'unknown key "ids"')
        bad(lambda s: s.update(actions={}), 'unknown key "actions"')
        bad(lambda s: s.update(side="everywhere"), "side is both, server or client")
        bad(lambda s: s["fields"]["override"].update(holds=["pin"]), "holds is an instance field's")
        bad(lambda s: s["fields"]["override"].update(save="world"), "save is an instance field's")
        bad(lambda s: s["fields"].update(weight={"type": "float", "min": 0, "max": 1, "ops": "number", "applies": "now"}),
            "a layer: ops set")
        bad(lambda s: s["fields"]["override"].pop("applies"), "no applies")
        bad(lambda s: s["fields"]["override"].update(registry="nowhere"), "which Kiln does not know")
        # Codex R3-08: Kiln.Gate's class declares a name once (CS0102): a field named name is the registry's Name constant
        bad(lambda s: s["fields"].update(name={"type": "int", "min": 0, "max": 9, "readOnly": True, "applies": "now"}),
            "assets.name: Kiln.AssetRegistry.Name is also the registry's Name constant")

    def test_outputs(self):
        t = self.tree()
        try:
            rg.update_lock(t.root)
            m = rg.load(t.root)
            lock = t.lock()
            self.assertEqual(lock["registries"]["assets"]["kind"], "assets")
            self.assertIn("override", lock["registries"]["assets"]["fields"])
            out = rg.render(m, lock)
            # never in the definitions outputs, nor in the instance kinds' header
            self.assertNotIn('"assets"', out[rg.NATIVE])
            self.assertNotIn("AssetRegistry", out[f"{rg.CS_DIR}/RegistrySchema.gen.cs"])
            self.assertNotIn("AssetRegistry", out[rg.SECTION])
            self.assertNotIn(f"{rg.CS_DIR}/Assets.gen.cs", out)
            self.assertNotIn(rg.GATE_NATIVE, out)  # no instance registry in this tree: no instance header
            native = out[rg.GATE_ASSETS_NATIVE]
            self.assertIn('inline constexpr const char kAssetRegistryRegistry[] = "assets";', native)
            self.assertIn("inline constexpr uint32_t kAssetRegistryKey = KILN_GATE_KEY_ASSET;", native)
            self.assertIn("inline constexpr uint32_t kAssetRegistrySpace = KILN_GATE_SPACE_ASSET;", native)
            self.assertIn('{{"override", 8}, KILN_REGISTRY_TYPE_ID, KILN_REGISTRY_APPLIES_RESTART, 0u, KILN_GATE_CADENCE_DEFAULT,', native)
            self.assertIn('{{"kind", 4}, KILN_REGISTRY_TYPE_ENUM, KILN_REGISTRY_APPLIES_RESTART', native)
            self.assertIn('{{"usedBy", 6}, KILN_REGISTRY_TYPE_LIST, KILN_REGISTRY_APPLIES_NOW, 0u, KILN_GATE_CADENCE_DEFAULT,\n'
                          '     KILN_GATE_F_READ_ONLY | KILN_GATE_F_LIST, KILN_GATE_SAVE_SESSION', native)
            self.assertIn("kAssetRegistryFieldCount", native)
            cs = out[f"{rg.GATE_CS_DIR}/AssetRegistry.gen.cs"]
            self.assertIn('[global::System.Diagnostics.CodeAnalysis.Experimental("KILNX032")]', cs)
            self.assertIn('public static readonly global::Kiln.GateField<string> Override = new("assets", "override", global::Kiln.GateSpace.Asset);', cs)
            self.assertIn('public static readonly global::Kiln.GateField<long> Loaded = new("assets", "loaded", global::Kiln.GateSpace.Asset);', cs)
            # JSON text: a read-only field is only read, a layer is read and written
            self.assertIn("kind (read-only; read as JSON)</summary>", cs)
            self.assertIn("usedBy (read-only; read as JSON)</summary>", cs)
            self.assertIn("A layer. (a layer of the writing mod; read and written as JSON)</summary>", cs)
            self.assertEqual(cs.count("read and written as JSON"), 1)
            page = out[f"{rg.DOCS}/assets.md"]
            self.assertIn("# assets (asset registry)", page)
            self.assertIn("| `override` | ref assets | restart |", page)
        finally:
            t.close()

    def test_regmap_check_wants_no_rows(self):
        t = self.tree()
        try:
            (t.root / "regmap" / "common").mkdir(parents=True)
            (t.root / "regmap" / "common" / "assets.json").write_text(json.dumps({"registry": "assets", "rows": {}}))
            errs = [e for e in regmap_check.check(t.root, None).errors if e.startswith("assets")]
            self.assertTrue(any("the asset registry has no regmap rows" in e for e in errs), errs)
            (t.root / "regmap" / "common" / "assets.json").unlink()
            errs = [e for e in regmap_check.check(t.root, None).errors if e.startswith("assets")]
            self.assertEqual(errs, [])
        finally:
            t.close()

    def test_the_shipped_schema(self):
        m = rg.load(REPO)
        self.assertEqual([e for e in m.errors if e.startswith("assets")], [])
        reg = m.registries["assets"]
        self.assertTrue(reg.assets)
        names = [r.path for r in reg.rows]
        for f in ("kind", "source", "override", "layers", "usedBy", "loaded"):
            self.assertIn(f, names)
        self.assertEqual([r.path for r in reg.rows if not r.read_only], ["override"])


if __name__ == "__main__":
    unittest.main()
