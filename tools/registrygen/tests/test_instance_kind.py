#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Tests of registrygen's instance kind (the Gate, DESIGN 2.1-2.3): a schema with "kind": "instance" and a key is checked by its own
rules (holds, cadence, holdLimit, save, side, replicates, actions; no entries, ids, raw or regmap rows), gets ids.lock rows, the
binders' native descriptors (gate_schema.g.h), Kiln.Gate's GateField<T> statics and a page, and never reaches the definitions
outputs (schema.g.h, Kiln.Registry, the data-pack section schema, the hints).

    python3 -I tools/registrygen/tests/test_instance_kind.py        (exit 0 = every test passed)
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

CREATURE = {
    "registrySchema": 1, "registry": "creatureState", "version": "0.1.0", "stability": "experimental", "experimentalId": "KILNX032",
    "doc": "One creature's live values.", "kind": "instance", "key": "entity",
    "fields": {
        "health": {"type": "int", "min": 0, "max": 1000000, "ops": "number", "holds": ["pin", "min", "max"], "cadence": "step",
                   "holdLimit": "step", "replicates": "game", "doc": "Health points.", "state": "proven"},
        "healthMax": {"type": "int", "min": 0, "max": 1000000, "readOnly": True},
        "attributes": {"type": "struct", "fields": {
            "stamina": {"type": "float", "min": 0, "max": 100000, "ops": "number", "holds": ["pin", "min", "max", "range"], "cadence": "step"}}},
        "invulnerable": {"type": "bool", "ops": "set", "holds": ["pin"], "cadence": "inline", "save": "session"},
        "faction": {"type": "enum", "values": ["wild", "friendly"], "ops": "set", "reason": "the faction's write is not traced yet"},
        "buffs": {"type": "list", "of": {"type": "struct", "fields": {"buff": {"type": "ref", "registry": "things", "ops": "set"}}}, "ops": "list"},
    },
    "actions": {"damage": {"doc": "Damages the creature through the game's own code.", "arguments": {"amount": {"type": "number"}}}},
}


class InstanceKind(unittest.TestCase):
    def tree(self, inst=None):
        t = Tree(MINI)
        t.write(inst or CREATURE, (inst or CREATURE)["registry"])
        return t

    def errors_of(self, inst):
        t = self.tree(inst)
        try:
            return rg.load(t.root).errors
        finally:
            t.close()

    def test_a_good_instance_registry_loads(self):
        self.assertEqual(self.errors_of(CREATURE), [])
        t = self.tree()
        try:
            m = rg.load(t.root)
            reg = m.registries["creatureState"]
            self.assertTrue(reg.instance)
            self.assertFalse(m.registries["things"].instance)
            self.assertTrue(all(r.applies == "now" for r in reg.rows))  # applies defaults to now for a live value
        finally:
            t.close()

    def test_its_own_rules(self):
        def bad(change, needle):
            s = copy.deepcopy(CREATURE)
            change(s)
            errs = self.errors_of(s)
            self.assertTrue(any(needle in e for e in errs), f"{needle!r} not in {errs}")
        bad(lambda s: s.update(key="horse"), "key is one of")
        bad(lambda s: s.pop("key"), '"key" is missing')
        bad(lambda s: s.update(entry={"add": True, "remove": False}), "unknown key \"entry\"")
        bad(lambda s: s.update(raw="allowed"), "unknown key \"raw\"")
        bad(lambda s: s.update(side="both"), "side is server")
        bad(lambda s: s["fields"]["health"].update(holds=["pin", "hug"]), "holds is a list of")
        bad(lambda s: s["fields"]["health"].pop("cadence"), "needs its cadence")
        bad(lambda s: s["fields"]["healthMax"].update(holds=["pin"], cadence="step"), "only a writable number")
        bad(lambda s: s["fields"]["invulnerable"].update(holds=["min"]), "held by pin only")
        bad(lambda s: s["fields"]["faction"].update(cadence="step"), "cadence is for a field with holds")
        bad(lambda s: s["fields"]["health"].update(applies="worldLoad"), "applies now")
        bad(lambda s: s["fields"]["health"].update(holdLimit="tick"), "holdLimit")
        bad(lambda s: s["fields"]["health"].update(save="forever"), "save is world or session")
        bad(lambda s: s["fields"]["health"].update(replicates="maybe"), "replicates is game")
        bad(lambda s: s["fields"]["health"].update(state="probably"), "state is proven")
        bad(lambda s: s["fields"]["health"].update(reason="x"), "reason is the text of an unproven field")
        bad(lambda s: s["actions"].update(health={"doc": "x"}), "share a name")
        bad(lambda s: s["actions"].update(heal={"doc": "x", "cost": 1}), "takes arguments, csBuilder, doc, pending, reason, receipt, state only")
        bad(lambda s: s["actions"].update(heal={"doc": "x", "arguments": {"amount": {"type": "money"}}}), "needs a type")
        bad(lambda s: s["actions"].update(heal={"doc": "x", "arguments": {"why": {"type": "enum"}}}), "an enum's values")
        bad(lambda s: s["actions"].update(heal={"doc": "x", "arguments": {"n": {"type": "bool", "min": 1}}}), "min is a number")
        bad(lambda s: s["actions"].update(heal={"doc": "x", "receipt": {"entity": "horse"}}), "receipt is an object")
        bad(lambda s: s["actions"].update(heal={"doc": "x", "pending": 1}), "pending is true or false")
        # a definitions registry still takes none of it
        d = copy.deepcopy(MINI)
        d["kind"] = "sometimes"
        t = Tree(d)
        try:
            self.assertTrue(any("kind is definitions or instance" in e for e in rg.load(t.root).errors))
        finally:
            t.close()

    def test_outputs(self):
        t = self.tree()
        try:
            rg.update_lock(t.root)
            m = rg.load(t.root)
            lock = t.lock()
            self.assertEqual(lock["registries"]["creatureState"]["kind"], "instance")
            self.assertIn("attributes.stamina", lock["registries"]["creatureState"]["fields"])
            out = rg.render(m, lock)
            # never in the definitions outputs
            self.assertNotIn("creatureState", out[rg.NATIVE])
            self.assertNotIn("creatureState", out[f"{rg.CS_DIR}/RegistrySchema.gen.cs"])
            self.assertNotIn("creatureState", out[rg.SECTION])
            self.assertNotIn(f"{rg.CS_DIR}/CreatureState.gen.cs", out)
            # the binders' descriptors
            native = out[rg.GATE_NATIVE]
            self.assertIn('inline constexpr const char kCreatureStateRegistry[] = "creatureState";', native)
            self.assertIn("inline constexpr uint32_t kCreatureStateKey = KILN_GATE_KEY_ENTITY;", native)
            self.assertIn('{{"health", 6}, KILN_REGISTRY_TYPE_INT, KILN_REGISTRY_APPLIES_NOW, (1u << KILN_GATE_PIN) | (1u << KILN_GATE_MIN) | (1u << KILN_GATE_MAX), KILN_GATE_CADENCE_STEP,', native)
            self.assertIn("KILN_GATE_F_SAVED | KILN_GATE_F_GAME_REPLICATES | KILN_GATE_F_HOLD_STEP_LIMIT, KILN_GATE_SAVE_WORLD, KILN_REGISTRY_MAPPED,", native)
            self.assertIn('{{"healthMax", 9}, KILN_REGISTRY_TYPE_INT', native)
            self.assertIn("KILN_GATE_F_READ_ONLY", native)
            self.assertIn('KILN_GATE_SAVE_SESSION, KILN_REGISTRY_UNPROVEN', native)  # invulnerable: session, unproven by default
            self.assertIn('"the faction\'s write is not traced yet"', native)
            self.assertIn("0.0, 1000000.0", native)
            self.assertIn("1.0, 0.0", native)  # a field without a range: min above max
            self.assertNotIn("buffs[].buff", native)  # a list element's leaf is not a field of its own
            self.assertIn("KILN_GATE_F_LIST", native)
            # Kiln.Gate's statics
            cs = out[f"{rg.GATE_CS_DIR}/CreatureState.gen.cs"]
            self.assertIn('[global::System.Diagnostics.CodeAnalysis.Experimental("KILNX032")]\npublic static class CreatureState', cs)
            self.assertIn('public static readonly global::Kiln.GateField<int> Health = new("creatureState", "health");', cs)
            self.assertIn("public static class Attributes", cs)
            self.assertIn('public static readonly global::Kiln.GateField<double> Stamina = new("creatureState", "attributes.stamina");', cs)
            self.assertIn('global::Kiln.GateField<bool> Invulnerable', cs)
            self.assertIn('global::Kiln.GateField<string> Faction', cs)
            self.assertIn("a hold restores it after the step", cs)
            # actions (lane G10's framework): a typed builder per action
            self.assertIn('public static global::Kiln.GateAction Damage(global::Kiln.GateKey key, double amount)', cs)
            self.assertIn('a.Set("amount", amount);', cs)
            self.assertIn('return global::Kiln.GateActions.Of(Name, key, "damage", a);', cs)
            # ... and the binders' action fields and descriptors (gate_actions.h)
            self.assertIn('#include "gate_actions.h"', native)
            self.assertIn('{{"damage", 6}, KILN_REGISTRY_TYPE_INT, KILN_REGISTRY_APPLIES_NOW, 0u, KILN_GATE_CADENCE_DEFAULT,', native)
            self.assertIn("KILN_GATE_F_ACTION, KILN_GATE_SAVE_SESSION, KILN_REGISTRY_UNPROVEN, 0u,", native)
            self.assertIn('{{"amount", 6}, KILN_GATE_ARG_NUMBER, KILN_GATE_ARG_REQUIRED, 1.0, 0.0, {nullptr, 0}, {nullptr, 0}},', native)
            self.assertIn("inline constexpr KilnGateActionDesc kCreatureStateActions[] = {", native)
            self.assertIn("inline constexpr uint32_t kCreatureStateActDamage = 0;", native)
            # its page
            doc = out[f"{rg.DOCS}/creatureState.md"]
            self.assertIn("# creatureState (instance registry)", doc)
            self.assertIn("| `health` | int", doc)
            self.assertIn("pin, min, max | step | world |", doc)
            self.assertIn("unproven: writes refused (the faction's write is not traced yet)", doc)
            self.assertIn("| `damage` | `amount` (number) |", doc)
            # a mixed page keeps the write and hold promise of its writable fields; a read-only unproven field's state blocks no
            # read. The row names no reason token: a native ticket says gate:unproven, C#'s Gate.Hold gate:refused or gate:range
            self.assertIn("- Values are live: a write applies at the Gate's next turn (one-time, owned by the mod), a hold is re-applied "
                          "at its cadence until released. Kiln.Gate: `CreatureState.<Field>`; refs: `creatureState[<key>].<field>`.", doc)
            self.assertNotIn("- Read-only:", doc)
            self.assertIn("| `healthMax` | int 0..1000000 | - | - | world | read-only; unproven: reads not blocked, writes and holds "
                          "refused (no lab proof of this field on this game build yet) |", doc)
            self.assertNotIn("gate:unproven", doc)
            self.assertNotIn("read-only; unproven: writes refused", doc)
            # ... and a writable list or enum still says it is written as JSON
            self.assertIn("(read and written as JSON)</summary>\n    public static readonly global::Kiln.GateField<string> Faction", cs)
            self.assertIn("(read and written as JSON)</summary>\n    public static readonly global::Kiln.GateField<string> Buffs", cs)
            self.assertNotIn("read as JSON)", cs)
            # deterministic
            self.assertEqual(out, rg.render(rg.load(t.root), t.lock()))
        finally:
            t.close()

    def test_a_page_of_writable_fields_only(self):
        s = copy.deepcopy(CREATURE)
        del s["fields"]["healthMax"]
        t = self.tree(s)
        try:
            rg.update_lock(t.root)
            doc = rg.render(rg.load(t.root), t.lock())[f"{rg.DOCS}/creatureState.md"]
            self.assertIn("- Values are live: a write applies at the Gate's next turn", doc)
            self.assertNotIn("Read-only", doc)
            self.assertNotIn("reads not blocked", doc)
            self.assertIn("unproven: writes refused (the faction's write is not traced yet)", doc)
        finally:
            t.close()

    def test_a_text_leaf_and_a_language_key(self):
        # dev.32 G3b (localTexts): the game's texts, read-only, inside a list of a client view keyed by language and page
        texts = {
            "registrySchema": 1, "registry": "localTexts", "version": "0.1.0", "stability": "experimental", "experimentalId": "KILNX032",
            "doc": "Texts.", "kind": "instance", "key": "language", "side": "client", "worldKind": "client",
            "fields": {
                "languages": {"type": "list", "of": {"type": "text"}, "readOnly": True, "save": "session"},
                "pages": {"type": "int", "min": 1, "max": 9, "readOnly": True, "save": "session"},
                "texts": {"type": "list", "readOnly": True, "save": "session", "of": {"type": "struct", "fields": {
                    "tag": {"type": "int", "min": 0, "max": 4294967295}, "text": {"type": "text"}}}},
            },
        }
        self.assertEqual(self.errors_of(texts), [])
        t = self.tree(texts)
        try:
            rg.update_lock(t.root)
            out = rg.render(rg.load(t.root), t.lock())
            native = out[rg.GATE_NATIVE]
            self.assertIn("inline constexpr uint32_t kLocalTextsKey = KILN_GATE_KEY_ID;", native)
            self.assertIn('{{"texts", 5}, KILN_REGISTRY_TYPE_LIST', native)
            self.assertNotIn("texts[].text", native)  # a list element's leaf is no field of its own
            self.assertEqual(t.lock()["registries"]["localTexts"]["fields"]["languages"]["element"], "text")
            page = out[f"{rg.DOCS}/localTexts.md"]
            self.assertIn("| `languages` | list of text |", page)
            cs = out[f"{rg.GATE_CS_DIR}/LocalTexts.gen.cs"]
            self.assertIn('global::Kiln.GateField<string> Texts', cs)
            # every field read-only: the page promises no write or hold, the statics no write
            self.assertNotIn("Values are live", page)
            self.assertNotIn("a write applies", page)
            self.assertIn("- Read-only: mods read these values; the Gate refuses a write or a hold of any of them. A read can still fail: "
                          "on the wrong side or thread, or for a key with no value. Kiln.Gate: `LocalTexts.<Field>`; "
                          "refs: `localTexts[<key>].<field>`.", page)
            self.assertIn("| `pages` | int 1..9 | - | - | session | read-only; unproven: reads not blocked, writes and holds refused "
                          "(no lab proof of this field on this game build yet) |", page)
            self.assertNotIn("gate:unproven", page)
            self.assertNotIn("writes refused (", page)
            self.assertIn("(read-only; read as JSON)</summary>\n    public static readonly global::Kiln.GateField<string> Languages", cs)
            self.assertIn("(read-only; read as JSON)</summary>\n    public static readonly global::Kiln.GateField<string> Texts", cs)
            self.assertNotIn("written", cs)
        finally:
            t.close()

        # proven read-only fields have no state note; the page's actions are requests of their own
        proven = copy.deepcopy(texts)
        for f in proven["fields"].values():
            f["state"] = "proven"
        proven["actions"] = {"refresh": {"doc": "Reads the table again."}}
        t = self.tree(proven)
        try:
            rg.update_lock(t.root)
            page = rg.render(rg.load(t.root), t.lock())[f"{rg.DOCS}/localTexts.md"]
            self.assertIn("| `pages` | int 1..9 | - | - | session | read-only |", page)
            self.assertIn("- Read-only: mods read these values; the Gate refuses a write or a hold of any of them; the actions below are "
                          "requests of their own. A read can still fail:", page)
            self.assertNotIn("unproven: reads", page)
            self.assertIn("| `refresh` | - | Reads the table again. Unproven: refused", page)
        finally:
            t.close()

        def bad(change, needle, base=texts):
            s = copy.deepcopy(base)
            change(s)
            errs = self.errors_of(s)
            self.assertTrue(any(needle in e for e in errs), f"{needle!r} not in {errs}")
        bad(lambda s: s["fields"].update(title={"type": "text", "readOnly": True}), "a list's element or a leaf of a list's elements")
        bad(lambda s: s["fields"]["languages"].update(readOnly=False, ops="list"), "a text is read-only")
        bad(lambda s: s["fields"]["texts"]["of"]["fields"]["text"].update(readOnly=False, ops="set"), "a text is read-only")
        bad(lambda s: s.update(key="locale"), "key is one of")
        # a definitions registry names texts by id, never holds them
        d = copy.deepcopy(MINI)
        d["fields"]["rows"]["of"]["fields"]["label"] = {"type": "text", "readOnly": True}
        tree = Tree(d)
        try:
            self.assertTrue(any("a text is a Gate instance registry's" in e for e in rg.load(tree.root).errors))
        finally:
            tree.close()

    def test_a_kind_class_never_takes_a_public_kiln_types_name(self):
        """TM3: an instance (or asset) kind's class is generated into Kiln.Gate in namespace Kiln, so a public Kiln type of
        the same name in another assembly is one full name in two assemblies, and a project referencing both cannot name
        either (CS0433). The merged tree broke this way: G15's clientSkills and clientStations made Kiln.ClientSkills and
        Kiln.ClientStations, shipped in Kiln.Skills and Kiln.Blocks, and Kiln.TestKit's fakes stopped compiling. Kiln.Gate's
        own record (which lists the generated classes) is no clash; a typeName gives the kind another class."""
        t = self.tree()
        try:
            for project, line in (("Kiln.Skills", "Kiln.CreatureState"), ("Kiln.Gate", "[KILNX032]Kiln.PetState")):
                d = t.root / "managed" / "services" / project
                d.mkdir(parents=True)
                (d / "PublicAPI.Shipped.txt").write_text("#nullable enable\n" + line + "\n")
            errs = rg.load(t.root).errors
            self.assertTrue(any("creatureState" in e and "Kiln.CreatureState" in e and "Kiln.Skills" in e and "CS0433" in e
                                for e in errs), errs)
            renamed = copy.deepcopy(CREATURE)
            renamed["typeName"] = "CreatureLiveState"
            t.write(renamed, "creatureState")
            self.assertEqual(rg.load(t.root).errors, [])
        finally:
            t.close()

    def test_a_struct_csName_names_its_nested_class(self):
        """INT3d: an instance registry's struct is a nested static class of its Gate type, named after the struct (loot ->
        Loot); a csName names it otherwise. creatureState's loot made Kiln.CreatureState.Loot, a public type whose simple name
        is also the Loot property of the item, armor, prop and cosmetic blocks, so every `Loot.Tables` and `Loot.Rolled` the
        docs write for that property read as a member of the Gate's type (drift.py names: 4 findings, tools/check.sh's drift
        stage failed). A definitions registry's struct still takes no csName (its property and type follow its name)."""
        s = copy.deepcopy(CREATURE)
        s["fields"]["attributes"]["csName"] = "Vitals"
        self.assertEqual(self.errors_of(s), [])
        t = self.tree(s)
        try:
            rg.update_lock(t.root)
            m = rg.load(t.root)
            cs = rg.render(m, t.lock())[f"{rg.GATE_CS_DIR}/CreatureState.gen.cs"]
            self.assertIn("    public static class Vitals\n", cs)
            self.assertNotIn("public static class Attributes", cs)
            self.assertIn('public static readonly global::Kiln.GateField<double> Stamina = new("creatureState", "attributes.stamina");', cs)
        finally:
            t.close()
        s["fields"]["attributes"]["csName"] = "not a name"
        self.assertTrue(any("csName must be a C# member name" in e for e in self.errors_of(s)))
        d = copy.deepcopy(MINI)
        d["fields"] = {**d["fields"], "inner": {"type": "struct", "csName": "Inner2", "applies": "restart",
                                                "fields": {"x": {"type": "int", "min": 0, "max": 9}}}}
        t = Tree(d)
        try:
            self.assertTrue(any("csName is for a field with a value or a list" in e for e in rg.load(t.root).errors))
        finally:
            t.close()

    def test_a_struct_class_name_is_checked_against_every_member_of_its_scope(self):
        """Codex R3-08: a struct's nested class (its csName, else its name) is a member of the class it is in, beside every other
        member render_gate_cs writes there: the registry's Name constant, each field's GateField, the other structs' classes and
        each action's builder. The sibling-field check alone let a root struct renamed Name through, and the generated C# did not
        compile (CS0102); a member named as the class it is in does not either (CS0542). The real alias, creatureState's
        loot as DeathLoot, still generates."""
        def clash(change, needle):
            s = copy.deepcopy(CREATURE)
            change(s)
            errs = self.errors_of(s)
            self.assertTrue(any(needle in e for e in errs), f"{needle!r} not in {errs}")
        clash(lambda s: s["fields"]["attributes"].update(csName="Name"),
              "creatureState.attributes: Kiln.CreatureState.Name is also the registry's Name constant")
        clash(lambda s: s["fields"]["attributes"].update(csName="Health"),
              "creatureState.attributes: Kiln.CreatureState.Health is also the GateField of creatureState.health")
        clash(lambda s: s["fields"]["attributes"].update(csName="Damage"),
              "creatureState action damage: Kiln.CreatureState.Damage is also the nested class of creatureState.attributes")
        clash(lambda s: s["fields"]["attributes"].update(csName="CreatureState"),
              "creatureState.attributes: Kiln.CreatureState.CreatureState has the name of the class it is in")
        clash(lambda s: s["fields"]["attributes"].update(csName="Stamina"),
              "creatureState.attributes.stamina: Kiln.CreatureState.Stamina.Stamina has the name of the class it is in")
        clash(lambda s: s["fields"].update(name={"type": "int", "min": 0, "max": 9, "readOnly": True}),
              "creatureState.name: Kiln.CreatureState.Name is also the registry's Name constant")
        clash(lambda s: s["fields"].update(stats={"type": "struct", "csName": "Attributes", "fields": {
                  "level": {"type": "int", "min": 0, "max": 99, "readOnly": True}}}),
              "creatureState.stats: Kiln.CreatureState.Attributes is also the nested class of creatureState.attributes")
        # the real alias generates: creatureState's loot is Kiln.CreatureState.DeathLoot
        s = copy.deepcopy(CREATURE)
        s["fields"]["loot"] = {"type": "struct", "csName": "DeathLoot", "fields": {"disabled": {"type": "bool", "ops": "set"}}}
        self.assertEqual(self.errors_of(s), [])
        t = self.tree(s)
        try:
            rg.update_lock(t.root)
            m = rg.load(t.root)
            cs = rg.render(m, t.lock())[f"{rg.GATE_CS_DIR}/CreatureState.gen.cs"]
            self.assertIn("    public static class DeathLoot\n", cs)
            self.assertIn('public static readonly global::Kiln.GateField<bool> Disabled = new("creatureState", "loot.disabled");', cs)
        finally:
            t.close()
        real = rg.load(REPO)
        self.assertEqual(real.errors, [])
        self.assertIn("    public static class DeathLoot\n",
                      rg.render(real, rg.read_lock(REPO))[f"{rg.GATE_CS_DIR}/CreatureState.gen.cs"])

    def test_a_typed_builder_beside_a_published_key_only_builder(self):
        """v1-gate-media: an action whose builder was published taking the key only (its request {}) keeps that builder byte for
        byte and gets its arguments through a builder of its own name (csBuilder); an overload under the old name would break
        `var f = LocalAudio.Voiceover;` (CS8917). csRequired makes an argument a required parameter of the typed builder while the
        wire keeps it optional, so the old {} still parses and the freeze reads the arguments as appended optional ones. Both
        keys are checked, and the typed builder is a member of its class like every other."""
        base = copy.deepcopy(CREATURE)
        base["actions"]["poke"] = {"doc": "Pokes it."}
        typed = copy.deepcopy(base)
        typed["actions"]["poke"] = {"doc": "Pokes it.", "csBuilder": "PokeWith", "receipt": {"poked": "bool"}, "arguments": {
            "how": {"type": "string", "required": False, "csRequired": True},
            "where": {"type": "vec3", "required": False, "csRequired": True},
            "hard": {"type": "bool", "required": False}}}

        def render(s):
            self.assertEqual(self.errors_of(s), [])
            t = self.tree(s)
            try:
                rg.update_lock(t.root)
                m = rg.load(t.root)
                return rg.render(m, t.lock()), m.registries["creatureState"]
            finally:
                t.close()
        (before, reg0), (after, reg1) = render(base), render(typed)
        path = f"{rg.GATE_CS_DIR}/CreatureState.gen.cs"
        cs0, cs1 = before[path], after[path]
        start = cs0.index("    /// <summary>Pokes it.</summary>\n")
        old = cs0[start:cs0.index("    }\n", start) + 6]
        self.assertIn("public static global::Kiln.GateAction Poke(global::Kiln.GateKey key)\n", old)
        self.assertIn(old, cs1)  # the published key-only builder, summary and body unchanged
        self.assertEqual(cs1.count("GateAction Poke("), 1)
        self.assertIn("    /// <summary>Pokes it. Poke(key) builds the request with no arguments.</summary>\n"
                      "    public static global::Kiln.GateAction PokeWith(global::Kiln.GateKey key, string how, "
                      "global::System.Numerics.Vector3 where, bool? hard = null)\n"
                      "    {\n        var a = new global::Kiln.GateArgs();\n        a.Set(\"how\", how);\n"
                      "        a.Set(\"where\", where.X, where.Y, where.Z);\n        if (hard != null) a.Set(\"hard\", hard.Value);\n"
                      "        return global::Kiln.GateActions.Of(Name, key, \"poke\", a);\n    }\n", cs1)
        # the wire: no argument is required, so the key-only request {} still parses (the binder answers the missing ones)
        native = after[rg.GATE_NATIVE]
        self.assertIn('{{"how", 3}, KILN_GATE_ARG_STRING, 0u,', native)
        self.assertIn('{{"where", 5}, KILN_GATE_ARG_VEC3, 0u,', native)
        self.assertNotIn("csRequired", native + cs1)
        page = after[f"{rg.DOCS}/creatureState.md"]
        self.assertIn("`how` (string, needed)", page)
        self.assertIn("`hard` (bool, optional)", page)
        self.assertIn("Kiln.Gate: `CreatureState.PokeWith(key, ...)` with its arguments; `CreatureState.Poke(key)` builds the "
                      "request with none", page)
        # The wire contract stays additive. The separate C# binding belongs to the registry's names in format 2.
        import freeze
        add, brk = freeze.actions_change(freeze.action_contracts(reg0), freeze.action_contracts(reg1))
        self.assertEqual(brk, [])
        self.assertIn("action poke: argument how (optional)", add)
        self.assertNotIn("csBuilder", json.dumps(freeze.action_contracts(reg1)))
        self.assertEqual(freeze.csharp_names(reg1)["builders"]["poke"]["name"], "PokeWith")

        def bad(change, needle):
            s = copy.deepcopy(typed)
            change(s)
            errs = self.errors_of(s)
            self.assertTrue(any(needle in e for e in errs), f"{needle!r} not in {errs}")
        poke = lambda s: s["actions"]["poke"]  # noqa: E731
        bad(lambda s: poke(s).update(csBuilder="Poke"), "csBuilder Poke is the name of the action's key-only builder")
        bad(lambda s: poke(s).update(csBuilder="poke-with"), "csBuilder is the C# name of the action's typed builder")
        # A final newline is C# whitespace and must not hide a collision with Poke(key), another type or a local.
        bad(lambda s: poke(s).update(csBuilder="Poke\n"), "csBuilder is the C# name of the action's typed builder")
        bad(lambda s: s.update(typeName="PokeWith\n"), "typeName must be a C# type name")
        bad(lambda s: s["fields"]["attributes"].update(csName="PokeWith\n"), "csName must be a C# member name")
        for arg in ("a\n", "key\n", "keyArgument\n", "class\n"):
            bad(lambda s: poke(s)["arguments"].update({arg: {"type": "int", "required": False}}), "not a Kiln name")
        bad(lambda s: poke(s).update(csBuilder=7), "csBuilder is the C# name of the action's typed builder")
        bad(lambda s: poke(s).update(arguments={}), "csBuilder names a builder of the action's arguments: the action has none")
        bad(lambda s: poke(s)["arguments"]["how"].pop("required"), "csRequired is for an argument the wire keeps optional")
        bad(lambda s: poke(s)["arguments"]["how"].update(required=True), "csRequired is for an argument the wire keeps optional")
        bad(lambda s: poke(s)["arguments"]["how"].update(csRequired=False), "csRequired is true (or left out)")
        bad(lambda s: poke(s)["arguments"]["how"].update(csRequired="yes"), "csRequired is true (or left out)")
        bad(lambda s: poke(s).pop("csBuilder"), "csRequired is for an argument of an action with a csBuilder")
        bad(lambda s: s["actions"]["damage"]["arguments"]["amount"].update(csRequired=True),
            "csRequired is for an argument of an action with a csBuilder")
        bad(lambda s: s["actions"]["damage"]["arguments"]["amount"].update(csName="Amount"), "takes csRequired, doc, max, min,")
        # its name in its class: CS0102 against every other member, CS0542 against the class
        bad(lambda s: poke(s).update(csBuilder="Name"),
            "creatureState action poke: Kiln.CreatureState.Name is also the registry's Name constant")
        bad(lambda s: poke(s).update(csBuilder="Health"),
            "creatureState action poke: Kiln.CreatureState.Health is also the GateField of creatureState.health")
        bad(lambda s: poke(s).update(csBuilder="Damage"),
            "creatureState action poke: Kiln.CreatureState.Damage is also the builder of the action damage")
        bad(lambda s: poke(s).update(csBuilder="Attributes"), "Kiln.CreatureState.Attributes is also the nested class of "
            "creatureState.attributes")
        bad(lambda s: poke(s).update(csBuilder="CreatureState"),
            "creatureState action poke: Kiln.CreatureState.CreatureState has the name of the class it is in")
        bad(lambda s: s["actions"].update(prod={"doc": "x", "csBuilder": "PokeWith", "arguments": {"n": {"type": "int", "required": False}}}),
            "creatureState action prod: Kiln.CreatureState.PokeWith is also the typed builder of the action poke")
        bad(lambda s: s["actions"].update(pokeWith={"doc": "x"}),
            "Kiln.CreatureState.PokeWith is also the builder of the action pokeWith")
        # a present but falsy csBuilder would render the csRequired arguments as required parameters of the published Poke(key)
        for falsy in (None, "", False, 0):
            bad(lambda s, f=falsy: poke(s).update(csBuilder=f), "csBuilder is the C# name of the action's typed builder")
        # Poke(key)'s request {} is valid only while no argument is required on the wire: a required one is refused, csRequired or not
        bad(lambda s: poke(s)["arguments"]["hard"].pop("required"), "argument 'hard': an action with a csBuilder keeps its key-only builder")
        bad(lambda s: poke(s)["arguments"]["hard"].update(required=True), "argument 'hard': an action with a csBuilder keeps its key-only")
        # the renderer on its own: csRequired counts in the typed builder only, so a schema past the checks keeps Poke(key)'s parameters
        loose = {"doc": "x", "arguments": {"how": {"type": "string", "required": False, "csRequired": True}}}
        for falsy in (None, ""):
            cs = "".join(rg.render_gate_cs_action(None, "poke", {**loose, "csBuilder": falsy}))
            self.assertIn("Poke(global::Kiln.GateKey key, string? how = null)", cs)
        # every builder's parameters (the shared renderer: the key, cs_param_name of each argument, the GateArgs local a)
        dmg = lambda s: s["actions"]["damage"]["arguments"]  # noqa: E731
        bad(lambda s: dmg(s).update(a={"type": "int", "required": False}),
            "creatureState.damage: argument 'a' is the C# parameter a, the name of the builder's GateArgs local (CS0136)")
        bad(lambda s: dmg(s).update(key={"type": "string", "required": False}, keyArgument={"type": "string", "required": False}),
            "argument 'keyArgument' is the C# parameter keyArgument, the parameter of argument 'key' too (CS0100)")
        bad(lambda s: poke(s)["arguments"].update(a={"type": "int", "required": False}), "the name of the builder's GateArgs local")
        ok = copy.deepcopy(typed)  # an argument key (keyArgument) and a keyword (@class) are parameters of their own
        ok["actions"]["poke"]["arguments"].update({"key": {"type": "string", "required": False},  # keyArgument alone: fine too
                                                   "class": {"type": "string", "required": False}})
        self.assertEqual(self.errors_of(ok), [])

        # the repository's three: the seven key-only builders as published, the four typed ones beside them
        real = rg.load(REPO)
        self.assertEqual(real.errors, [])
        out = rg.render(real, rg.read_lock(REPO))
        for cls, old_name, new_name, action in (("LocalAudio", "Voiceover", "PlayVoiceover", "voiceover"),
                                                ("LocalAudio", "Narrate", "NarrateVoiceover", "narrate"),
                                                ("LocalMarkers", "Set", "SetMarker", "set"),
                                                ("PlayerMarkers", "Send", "SendMarker", "send")):
            cs = out[f"{rg.GATE_CS_DIR}/{cls}.gen.cs"]
            self.assertIn(f"    public static global::Kiln.GateAction {old_name}(global::Kiln.GateKey key)\n    {{\n"
                          f"        var a = new global::Kiln.GateArgs();\n"
                          f"        return global::Kiln.GateActions.Of(Name, key, \"{action}\", a);\n    }}\n", cs)
            self.assertIn(f"    public static global::Kiln.GateAction {new_name}(global::Kiln.GateKey key, ", cs)
            spec = real.registries[cls[0].lower() + cls[1:]].doc["actions"][action]
            self.assertNotEqual(spec.get("state"), "unproven", action)  # on since 1.0: nothing ships switched off
            self.assertTrue(all(a.get("required") is False for a in spec["arguments"].values()), action)

    def test_play_input_stands_beside_the_published_input(self):
        """localPlayer.input: Input(key) keeps its one signature and its empty request, PlayInput takes the arguments."""
        real = rg.load(REPO)
        self.assertEqual(real.errors, [])
        cs = rg.render(real, rg.read_lock(REPO))[f"{rg.GATE_CS_DIR}/LocalPlayer.gen.cs"]
        self.assertEqual(cs.count("GateAction Input("), 1)
        self.assertIn("    public static global::Kiln.GateAction Input(global::Kiln.GateKey key)\n"
                      "    {\n        var a = new global::Kiln.GateArgs();\n"
                      "        return global::Kiln.GateActions.Of(Name, key, \"input\", a);\n    }\n", cs)
        self.assertEqual(cs.count("GateAction PlayInput("), 1)
        self.assertIn("GateAction PlayInput(global::Kiln.GateKey key, string step, string? action = null, ", cs)

    def test_no_regmap_rows(self):
        t = self.tree()
        try:
            res = regmap_check.Result()
            (t.root / "regmap" / "common").mkdir(parents=True)
            (t.root / "regmap" / "common" / "creatureState.json").write_text(json.dumps({"registry": "creatureState", "rows": {}}))
            errs = [e for e in regmap_check.check(t.root, None).errors if "creatureState" in e]
            self.assertTrue(any("an instance registry has no regmap rows" in e for e in errs), errs)
            (t.root / "regmap" / "common" / "creatureState.json").unlink()
            errs = [e for e in regmap_check.check(t.root, None).errors if "creatureState" in e]
            self.assertEqual(errs, [])
            del res
        finally:
            t.close()

    def test_the_repository_is_unchanged(self):
        """The repository's outputs are current, the instance registries' included (G7-G9 add them)."""
        m = rg.load(REPO)
        self.assertEqual(m.errors, [])
        out = rg.render(m, rg.read_lock(REPO))
        self.assertEqual([], rg.stale(REPO, out))


    def test_action_descriptors_compile(self):
        """The binders' action descriptors (gate_schema.g.h) compile against gate_actions.h, with every argument type."""
        import shutil, subprocess, tempfile
        cxx = shutil.which("clang++") or shutil.which("g++")
        if not cxx:
            self.skipTest("no C++ compiler")
        s = copy.deepcopy(CREATURE)
        s["actions"]["spawn"] = {"doc": "Spawns one.", "pending": True, "receipt": {"entity": "key"}, "state": "proven", "arguments": {
            "template": {"type": "id"}, "at": {"type": "vec3", "required": False}, "count": {"type": "int", "min": 1, "max": 8, "required": False},
            "why": {"type": "enum", "values": ["test", "event"]}, "silent": {"type": "bool", "required": False},
            "target": {"type": "key", "required": False}, "note": {"type": "string", "required": False, "doc": "a line"},
            "extra": {"type": "json", "required": False}, "power": {"type": "number", "min": 0}}}
        s["actions"]["poke"] = {"doc": "No arguments."}
        t = self.tree(s)
        try:
            rg.update_lock(t.root)
            out = rg.render(rg.load(t.root), t.lock())
            native = out[rg.GATE_NATIVE]
            cs = out[f"{rg.GATE_CS_DIR}/CreatureState.gen.cs"]
        finally:
            t.close()
        self.assertIn("KILN_GATE_ACTION_F_PENDING | KILN_GATE_ACTION_F_RECEIPT", native)
        self.assertIn('{"{\\"entity\\":\\"key\\"}", 16}', native)
        self.assertIn("double power, global::System.Numerics.Vector3? at = null, long? count = null", cs)
        self.assertIn("if (count != null) a.Set(\"count\", count.Value);", cs)
        self.assertIn("if (at != null) a.Set(\"at\", at.Value.X, at.Value.Y, at.Value.Z);", cs)
        self.assertIn("if (extra != null) a.SetJson(\"extra\", extra);", cs)
        self.assertIn("public static global::Kiln.GateAction Poke(global::Kiln.GateKey key)", cs)
        core = REPO / "native" / "core"
        with tempfile.TemporaryDirectory() as d:
            h = Path(d) / "gate_schema.g.h"
            h.write_text(native, encoding="utf-8")
            tu = Path(d) / "use.cpp"
            tu.write_text('#include "gate_schema.g.h"\nusing namespace kiln::gate::schema;\n'
                          "static_assert(kCreatureStateFieldDamage + 1 == kCreatureStateFieldSpawn);\n"
                          "static_assert(kCreatureStateActionCount == 3 && kCreatureStateActSpawn == 1);\n"
                          "static_assert(kCreatureStateActions[1].arg_count == 9 && kCreatureStateActions[2].args == nullptr);\n"
                          "static_assert((kCreatureStateFields[kCreatureStateFieldPoke].flags & KILN_GATE_F_ACTION) != 0);\n"
                          "int main() { return kCreatureStateFieldCount == kCreatureStateFieldPoke + 1 ? 0 : 1; }\n", encoding="utf-8")
            r = subprocess.run([cxx, "-std=c++20", "-fsyntax-only", "-Wall", "-Werror", f"-I{core / 'src'}", f"-I{core / 'abi'}",
                                f"-I{REPO / 'native' / 'third_party'}", f"-I{d}", str(tu)], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stderr[-3000:])

    def test_gate_field_schema_and_enum_values(self):
        """GateFieldSchema.gen.cs and gate_schema.g.h emit enum names and exact unsigned-32-bit int ranges deterministically."""
        s = copy.deepcopy(CREATURE)
        s["fields"]["gem"] = {"type": "int", "min": 0, "max": 4294967295, "readOnly": True}
        s["fields"]["bigCounter"] = {"type": "int", "min": 0, "max": 1000000000000, "readOnly": True}
        s["fields"]["signedId"] = {"type": "int", "min": -1, "max": 4294967295, "readOnly": True}
        t = self.tree(s)
        try:
            rg.update_lock(t.root)
            out1 = rg.render(rg.load(t.root), t.lock())
            out2 = rg.render(rg.load(t.root), t.lock())
        finally:
            t.close()
        self.assertEqual(out1, out2)
        native = out1[rg.GATE_NATIVE]
        self.assertIn('{"wild,friendly", 13}', native)
        meta = out1[f"{rg.GATE_CS_DIR}/GateFieldSchema.gen.cs"]
        self.assertIn('("creatureState", "faction") => Values0', meta)
        self.assertIn('("creatureState", "gem") => true', meta)
        self.assertNotIn('"bigCounter"', meta)
        self.assertNotIn('"signedId"', meta)


if __name__ == "__main__":
    unittest.main(verbosity=1)
