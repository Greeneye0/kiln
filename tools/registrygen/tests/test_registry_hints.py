#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Tests of registrygen's analyzer hint table (managed/Kiln.Analyzers/src/Kiln.Analyzers/RegistryHints.g.cs): the old data
paths each registry field covers, made from the schemas and regmap/common alone, so a registry a later lane adds (here a
fixture "creatures" over templates and a hooks registry "limits") is in the table with no other change.

    python3 -I tools/registrygen/tests/test_registry_hints.py        (exit 0 = every test passed)
"""
import json
import re
import shutil
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
sys.path.insert(0, str(HERE.parent))

import registrygen as rg  # noqa: E402

CREATURES = {
    "registrySchema": 1, "registry": "creatures", "typeName": "Creature", "version": "0.1.0", "stability": "experimental",
    "experimentalId": "KILNX031", "doc": "Fixture creatures.",
    "ids": {"game": "game:<stable name>", "mod": "<mod id>:<name>", "rule": "Lower-case template names.", "names": "Made from the id."},
    "fields": {
        "health": {"type": "struct", "applies": "now", "fields": {
            "perPlayer": {"type": "float", "min": 0, "max": 100, "ops": "number"}}},
        "faction": {"type": "enum", "values": ["vukah", "fell"], "applies": "now", "ops": "set"}},
    "entry": {"add": False, "remove": False}, "raw": "refused",
}
CREATURES_MAP = {
    "regmap": 1, "registry": "creatures",
    "entries": {"kind": "resource", "resourceType": "keen::ecs::TemplateResource", "name": "name", "unnamed": "template_%.8s"},
    "rows": {
        "health.perPlayer": {"paths": ["EnemyScaling.playerCountScaling.healthScaling"], "conv": "float", "read": "now", "backend": "live"},
        "faction": {"paths": ["Faction.faction"], "conv": "enum", "values": {"vukah": "Vukah", "fell": "Fell"}, "read": "now", "backend": "live"}}}
LIMITS = {
    "registrySchema": 1, "registry": "limits", "typeName": "Limits", "version": "0.1.0", "stability": "experimental",
    "experimentalId": "KILNX031", "doc": "Fixture limits.",
    "ids": {"game": "game:limits", "mod": "<mod id>:<name>", "rule": "One entry."},
    "fields": {"maxAltars": {"type": "int", "min": 1, "max": 255, "applies": "now", "ops": "number"}},
    "entry": {"add": False, "remove": False}, "raw": "refused"}
LIMITS_MAP = {
    "regmap": 1, "registry": "limits", "entries": {"kind": "hooks", "unnamed": "limits"},
    "rows": {"maxAltars": {"paths": ["altarCap"], "conv": "int", "read": "now", "backend": "hook",
                           "evidence": "sigdb limits/AltarLimit (server 0x93dea0): min(altarsPerFlameLevel[level], 16)"}}}


# dev.32's registries over the elements of a collection (as R2b's buffs and abilities do): the old kiln.gamedata sections
# "buffs" (keen::BuffType) and "sequences" (keen::actor::ActorSubSequenceResource) name the same members from the element
BUFFS = {
    "registrySchema": 1, "registry": "buffs", "typeName": "Buff", "version": "0.1.0", "stability": "experimental",
    "experimentalId": "KILNX031", "doc": "Fixture buffs.", "ids": {"game": "game:<stable name>", "mod": "<mod id>:<name>", "rule": "Ids.", "names": "Made from the id."},
    "fields": {"duration": {"type": "float", "min": 0, "max": 3600, "applies": "now", "ops": "number"}},
    "entry": {"add": False, "remove": False}, "raw": "refused"}
BUFFS_MAP = {
    "regmap": 1, "registry": "buffs",
    "entries": {"kind": "array", "resourceType": "keen::BuffTypeCollectionResource", "array": "buffs", "id": "buffTypeId", "unnamed": "buff_%08x"},
    "rows": {"duration": {"paths": ["duration"], "conv": "float", "read": "now", "backend": "live"}}}
ABILITIES = {
    "registrySchema": 1, "registry": "abilities", "typeName": "Ability", "version": "0.1.0", "stability": "experimental",
    "experimentalId": "KILNX031", "doc": "Fixture abilities.", "ids": {"game": "game:<stable name>", "mod": "<mod id>:<name>", "rule": "Ids.", "names": "Made from the id."},
    "fields": {"timing": {"type": "struct", "applies": "now", "fields": {"hit": {"type": "float", "min": 0, "max": 60, "ops": "number"}}}},
    "entry": {"add": False, "remove": False}, "raw": "refused"}
ABILITIES_MAP = {
    "regmap": 1, "registry": "abilities",
    "entries": {"kind": "resource", "resourceType": "keen::actor::ActorSequenceResource", "name": "subSequences[0].name", "unnamed": "ability_%.8s"},
    "rows": {"timing.hit": {"paths": ["subSequences[0].events[keen::actor::SpawnImpact#0].time"], "conv": "eventTime", "read": "now", "backend": "live"}}}


def tree_with(*extra):
    """A copy of the repository's schemas and regmap/common, plus fixture registries."""
    import tempfile
    root = Path(tempfile.mkdtemp(prefix="registry-hints-"))
    shutil.copytree(REPO / "schema" / "registry", root / "schema" / "registry")
    shutil.copytree(REPO / "regmap" / "common", root / "regmap" / "common")
    (root / "native" / "services" / "content").mkdir(parents=True)
    shutil.copy(REPO / "native" / "services" / "content" / "gamedata_res.cpp", root / "native" / "services" / "content")
    # a fixture stands in for a registry of that name (the merged tree has real creatures, limits, buffs and abilities): its
    # own lock rows go, so the fixture is locked as the new registry it plays
    lock_path = root / "schema" / "registry" / "ids.lock.json"
    lock = json.loads(lock_path.read_text(encoding="utf-8"))
    for schema, mapping in extra:
        lock["registries"].pop(schema["registry"], None)
        (root / "schema" / "registry" / f"{schema['registry']}.json").write_text(json.dumps(schema))
        (root / "regmap" / "common" / f"{mapping['registry']}.json").write_text(json.dumps(mapping))
    lock_path.write_text(json.dumps(lock, indent=2) + "\n", encoding="utf-8")
    rg.update_lock(root)
    return root


def rows(text, table):
    """The tuples of one generated table: ("a", "b", true) per line."""
    body = text.split(f" {table} =", 1)[1].split("};", 1)[0]
    out = []
    for m in re.finditer(r"\(([^()]*)\)", body):
        out.append(tuple(json.loads(x.strip()) for x in m.group(1).split(", ")))
    return out


class HintsTest(unittest.TestCase):
    def test_the_shipped_registries_cover_their_old_paths(self):
        text = rg.render_hints(rg.load(REPO), REPO)
        paths = rows(text, "Paths")
        self.assertIn(("keen::ItemInfo", "maxstacksize", "items.maxStack", True), paths)
        # a formula's inputs are covered, not one to one
        self.assertTrue(any(r[0] == "keen::ItemInfo" and r[2] == "items.power" and not r[3] for r in paths))
        # array entries: their element's paths below the array
        self.assertTrue(any(r[2] == "recipes.duration" and r[1].endswith("[].craftingduration") for r in paths), paths[:5])
        sections = dict(rows(text, "Sections"))
        self.assertEqual("keen::ItemInfo", sections["items"])
        self.assertEqual("keen::ecs::TemplateResource", sections["templates"])
        self.assertTrue(sections["recipes"].endswith("[]"))
        self.assertIn("balance", [r[0] for r in rows(text, "Registries")])
        self.assertNotIn("keen::", "".join(r[2] for r in paths))  # the Kiln side names Kiln fields only

    def test_a_member_is_the_field_whose_own_member_it_is_never_a_formula_that_only_reads_it(self):
        # itemLevelRange.minLevel is items.levels.min (and only an input of the armor and power formulas); damageSetup.speedMod
        # is items.speed (and an input of power): KILN124 names the field a mod edits by changing the member
        paths = rows(rg.render_hints(rg.load(REPO), REPO), "Paths")

        def fields(root, path):
            return sorted((r[2], r[3]) for r in paths if r[0] == root and r[1] == path)
        self.assertEqual([("items.levels.min", True)], fields("keen::ItemInfo", "itemlevelrange.minlevel"))
        self.assertEqual([("items.speed", True)], fields("keen::ItemInfo", "damagesetup.speedmod"))
        self.assertEqual([("items.power", False)], fields("keen::ItemInfo", "damagesetup.dmgmod"))
        self.assertEqual([("items.armor.blunt", False)], fields("keen::ItemInfo", "armorsetup.distribution.blunt"))
        # fields whose own member it is (configurations of one list, dev.32 J1c's too): all stay
        self.assertLessEqual({("items.manaCost", False), ("items.staminaCost", False), ("items.gem.damage", False), ("items.bonus.health", False)},
                             set(fields("keen::ItemInfo", "impactvalues")))

    def test_a_configuration_is_named_by_its_config(self):
        # a data pack names one configuration of a list by its name ("impactValues.ManaCost": 30, SpellTweaks): that is the
        # field whose row names that config, not every field of the list
        paths = rows(rg.render_hints(rg.load(REPO), REPO), "Paths")
        self.assertIn(("keen::ItemInfo", "impactvalues.manacost", "items.manaCost", False), paths)
        self.assertIn(("keen::ItemInfo", "impactvalues.staminacost", "items.staminaCost", False), paths)

    def test_a_config_by_program_or_the_one_shown_is_named_by_its_config_ids(self):
        # dev.32 round 2: buffs.tick.interval's config comes from the buff's program: a pack's "impactValues.0x765574f2" (the
        # burn's wait) is that field's; the program reference (its second path) is no member of the field, and the forms "shown"
        # and "program" are no config name a pack writes
        paths = rows(rg.render_hints(rg.load(REPO), REPO), "Paths")
        buff = [r for r in paths if r[0] == "keen::BuffType"]
        self.assertIn(("keen::BuffType", "impactvalues.0x765574f2", "buffs.tick.interval", False), buff)
        self.assertIn(("keen::BuffType", "impactvalues.0xe21b4b72", "buffs.tick.interval", False), buff)
        self.assertFalse([r for r in paths if r[1].split(".")[0] == "impact" and r[2] == "buffs.tick.interval"], buff)
        self.assertFalse([r for r in paths if r[1].endswith((".shown", ".program"))])
        # an enum config by its id (impacts.pushBack)
        self.assertIn(("keen::ecs::TemplateResource", "impactconfiguration.configvalues.0xe5254945", "impacts.pushBack", False), paths)

    def test_a_config_by_id_is_named_by_its_aliases_too(self):
        # dev.32 J1c: a pack names a configuration by an alias of the config vocabulary as often as by its id (SpellTweaks'
        # "ImpactConfiguration.configValues.PushBackStrength", the gem docs' "impactValues.Scaled_Damage_Cut"): an id row's
        # field is that alias's too (tools/impact/data/configs.json), but never an alias two config ids share (kiln.gamedata
        # takes neither: "DebuffType" is 0x81456618 and 0x5adb2644)
        paths = rows(rg.render_hints(rg.load(REPO), REPO), "Paths")
        self.assertIn(("keen::ecs::TemplateResource", "impactconfiguration.configvalues.pushbackstrength", "impacts.pushBack", False), paths)
        self.assertIn(("keen::ecs::TemplateResource", "impactconfiguration.configvalues.0xe5254945", "impacts.pushBack", False), paths)
        # the item fields of J1c by a gem's config alias (the gem docs' pack) and by id
        self.assertIn(("keen::ItemInfo", "impactvalues.scaled_damage_cut", "items.gem.damage", False), paths)
        self.assertIn(("keen::ItemInfo", "impactvalues.0x3ff81f2b", "items.gem.debuffDuration", False), paths)
        aliases = rg.config_aliases(REPO)
        self.assertIn("pushbackstrength", aliases["0xe5254945"])
        self.assertFalse([ids for ids, names in aliases.items() if "debufftype" in names])

    def test_a_later_registry_is_picked_up_from_its_schema_and_regmap(self):
        root = tree_with((CREATURES, CREATURES_MAP), (LIMITS, LIMITS_MAP))
        try:
            model = rg.load(root)
            self.assertEqual([], model.errors)
            text = rg.render_hints(model, root)
            paths = rows(text, "Paths")
            self.assertIn(("keen::ecs::TemplateResource", "enemyscaling.playercountscaling.healthscaling", "creatures.health.perPlayer", True), paths)
            # an enum is covered, but its values have other names: not one to one for a fix
            self.assertIn(("keen::ecs::TemplateResource", "faction.faction", "creatures.faction", False), paths)
            self.assertIn(("altarlimit", "limits.maxAltars"), rows(text, "Hooks"))
            self.assertIn("creatures", [r[0] for r in rows(text, "Registries")])
            # and the generated file is one of registrygen's outputs: --check fails while it is stale
            outputs = rg.render(model, rg.read_lock(root))
            self.assertIn(rg.HINTS, outputs)
        finally:
            shutil.rmtree(root)

    def test_a_registry_over_a_collection_covers_the_old_section_of_its_elements(self):
        # an old section that lists a collection's elements (buffs, skills, arsenals) or a sequence's sub-sequences starts at the
        # element; a registry over the collection's array, or over the first sub-sequence, covers it there too, with the event
        # type's namespace left out as a data pack writes it ("events[SpawnImpact#0].time")
        root = tree_with((BUFFS, BUFFS_MAP), (ABILITIES, ABILITIES_MAP))
        try:
            model = rg.load(root)
            self.assertEqual([], model.errors)
            paths = rows(rg.render_hints(model, root), "Paths")
            self.assertIn(("keen::BuffType", "duration", "buffs.duration", True), paths)
            self.assertIn(("keen::actor::ActorSubSequenceResource", "events[spawnimpact#0].time", "abilities.timing.hit", False), paths)
        finally:
            shutil.rmtree(root)

    def test_a_registry_over_several_collections_covers_each_ones_resource_patches(self):
        # randomLoot (kind "arrays", LOOT): two sources, the label tables of enemies and containers and the world's chest tables;
        # a resource patch on either resource names the element through its array, in lower case as the analyzer matches it
        paths = rows(rg.render_hints(rg.load(REPO), REPO), "Paths")
        for rtype in ("keen::DefaultLootLabelCollectionResource", "keen::SceneRandomLootResource"):
            self.assertIn((rtype, "lootsettings[].modifier.level.value", "randomLoot.level.value", True), paths)
            self.assertIn((f"{rtype}/lootSettings[]", "modifier.level.value", "randomLoot.level.value", True), paths)

    def test_every_registry_of_the_schema_is_in_the_table(self):
        # the merged tree's registries (17 at dev.32's integration) each cover old paths or hooked functions
        model = rg.load(REPO)
        text = rg.render_hints(model, REPO)
        named = {r[2].split(".", 1)[0] for r in rows(text, "Paths")} | {r[1].split(".", 1)[0] for r in rows(text, "Hooks")}
        # (the Gate's registries, instance, assets and function, have no old paths; one of shown texts alone, lore, has no field to name)
        self.assertEqual(sorted(n for n, r in model.registries.items() if r.rows and not r.instance and not r.assets and not r.function), sorted(named))
        self.assertEqual(["lore"], [n for n, r in model.registries.items() if not r.rows and not r.instance and not r.assets and not r.function])

    def test_gamedata_sections_follow_the_native_table(self):
        # the section -> root type table must name what gamedata_res.cpp builds each section from
        src = (REPO / "native" / "services" / "content" / "gamedata_res.cpp").read_text(encoding="utf-8")
        for section, root in rg.GAMEDATA_SECTIONS.items():
            if section == "itemdata":
                continue
            self.assertRegex(src, r'"%s",\s*"%s"' % (re.escape(section), re.escape(root)))
        self.assertEqual([], rg.section_drift(REPO))
        # and the collections those sections list come from
        for section, (rtype, array) in rg.SECTION_COLLECTIONS.items():
            self.assertRegex(src, r'KILN_GD_%s\];[^}]*?build_collection\(r, "%s", "%s"' % (section.upper(), re.escape(rtype), re.escape(array)))

    def test_the_committed_table_is_current(self):
        model = rg.load(REPO)
        want = rg.render_hints(model, REPO)
        have = (REPO / rg.HINTS).read_text(encoding="utf-8")
        self.assertEqual(want, have, "run tools/registrygen/registrygen.py")


if __name__ == "__main__":
    unittest.main()
