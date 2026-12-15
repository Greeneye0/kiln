// SPDX-License-Identifier: MIT
// Creature and template names for players (since 0.2.0-dev.31.35): CreatureTemplate.DisplayName and TemplateInfo.DisplayName
// are never empty (Kiln's catalog name, else one made from the template name), DisplayNameSource says which (Derived: the
// catalog has none); CreatureInfo, EntityInfo and TrackedEntity name their creature through its template. No game here: no
// catalog is loaded. The placed-item-name gate (since 0.2.0-dev.33.7, kiln#303) decides whether EntityInfo.DisplayName
// uses the placing item's name; Spawn.TemplateOverride stands in for the build's template list.
using Kiln;
using Xunit;

namespace Kiln.CreaturesTests;

public sealed class DisplayNameTests
{
    private static readonly Guid Vukah = new("0a1b2c3d-0000-4000-8000-000000000001");

    private static CreatureTemplate Template(string name, string display) =>
        new(Vukah, name, display, CreatureKind.Enemy, CreatureFlags.Catalog, Faction.None, 1, 1, 0, Guid.Empty, Guid.Empty, 0, 0, 1, 1,
            Guid.Empty, Guid.Empty);

    [Fact]
    public void A_templates_display_name_is_the_catalog_name_else_one_made_from_its_name()
    {
        var known = Template("Enemy_Vukah_Melee", "Vukah");
        Assert.Equal("Vukah", known.DisplayName);
        Assert.Equal(DisplayNameSource.Catalog, known.DisplayNameSource);
        Assert.Equal("Enemy_Vukah_Melee (Vukah)", known.ToString());

        var unknown = Template("Enemy_Scavenger_Archer", "");
        Assert.Equal("Scavenger Archer", unknown.DisplayName);         // never "" since 0.2.0-dev.31.35
        Assert.Equal(DisplayNameSource.Derived, unknown.DisplayNameSource);  // what "" used to say: the catalog has none
        Assert.Equal("Enemy_Scavenger_Archer", unknown.ToString());   // unchanged: the catalog's name only
        Assert.Equal("Vukah", (unknown with { DisplayName = "Vukah" }).DisplayName);
        Assert.Equal(DisplayNameSource.Catalog, (unknown with { DisplayName = "Vukah" }).DisplayNameSource);
        Assert.Equal(Template("Enemy_Scavenger_Archer", ""), unknown);  // equality compares the catalog's name, not the made one

        Assert.Equal(Vukah.ToString("D"), Template("", "").DisplayName);   // never empty: the GUID when there is no name at all
    }

    [Fact]
    public void A_spawn_templates_display_name_works_the_same()
    {
        var t = new TemplateInfo(Vukah, "Enemy_Vukah_Melee", "", TemplateKind.Creature, true, true);
        Assert.Equal("Vukah Melee", t.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, t.DisplayNameSource);
        Assert.Equal("Enemy_Vukah_Melee", t.ToString());
        Assert.Equal("Vukah", (t with { DisplayName = "Vukah" }).DisplayName);
        Assert.Equal(DisplayNameSource.Catalog, (t with { DisplayName = "Vukah" }).DisplayNameSource);
        Assert.Equal("Enemy_Vukah_Melee (Vukah)", (t with { DisplayName = "Vukah" }).ToString());
    }

    [Fact]
    public void Entities_are_named_through_their_template_name_or_id()
    {
        var entity = new EntityId(42);
        var seen = new EntityInfo(entity, Vukah, "Animal_Wolf_T2", default, 0, false, 0, null, EntityId.None);
        Assert.Equal("Wolf (T2)", seen.DisplayName);                  // no template list here: made from the template name
        Assert.Equal(DisplayNameSource.Derived, seen.DisplayNameSource);
        Assert.Equal("Entity 0000002a", (seen with { Template = null, TemplateName = null }).DisplayName);

        var tracked = new TrackedEntity(1, entity, Vukah, "NPC_Workshop_Bard01", default, default, DateTimeOffset.UnixEpoch, true,
            SpawnFlags.None, "", "test");
        Assert.Equal("Workshop Bard", tracked.DisplayName);

        var info = new CreatureInfo(entity, Vukah, "Enemy_Vukah_Melee", CreatureKind.Enemy, false, default, 0, 0, Faction.None, 1, 1,
            100, 100, 1, 1, 1, 1, default, default, default, EntityId.None, EntityId.None, default, Guid.Empty, 0, 0, false, false,
            false, false, 0, 0);
        Assert.Equal("Vukah Melee", info.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, info.DisplayNameSource);
        Assert.Equal("Entity 0000002a", (info with { TemplateName = "" }).DisplayName);
    }

    [Fact]
    public void An_entity_with_a_placing_item_is_named_by_that_item()
    {
        var entity = new EntityId(42);
        try
        {
            DisplayNames.ItemOverride = (id, language) => id == 1234 ? ("Dog Bowl", DisplayNameSource.Catalog) : null;
            // the template's record says a placed prop (a feeder, as the game files it: family "Container" while its
            // Kind is the name-judged Creature — the placing family is what counts), it saves, it has no LifeTime
            Spawn.TemplateOverride = id => id == Vukah
                ? new TemplateInfo(Vukah, "Animal_Feeding_Feeder", "Feeder", TemplateKind.Creature, true, true, false, false) { Family = "Container" }
                : null;
            var placed = new EntityInfo(entity, Vukah, "Animal_Feeding_Feeder", default, 0, false, 0, null, EntityId.None) { ItemId = 1234 };
            Assert.Equal("Dog Bowl", placed.DisplayName);
            Assert.Equal(DisplayNameSource.Catalog, placed.DisplayNameSource);
            Assert.Equal(1234u, placed.ItemId);

            // no placing item: the template chain as before
            var plain = new EntityInfo(entity, Vukah, "Animal_Feeding_Feeder", default, 0, false, 0, null, EntityId.None);
            Assert.Equal("Feeder", plain.DisplayName);
            Assert.Equal(DisplayNameSource.Catalog, plain.DisplayNameSource);

            // a sentinel id, an item nothing names, blank item text, no Kiln.Items at all: the template chain answers
            var sentinel = placed with { ItemId = uint.MaxValue };
            Assert.Equal(0u, sentinel.ItemId);
            Assert.Equal(plain, sentinel);
            Assert.Equal(plain.GetHashCode(), sentinel.GetHashCode());
            Assert.Equal("Feeder", sentinel.DisplayName);
            Assert.Equal("Feeder", (new EntityInfo(entity, Vukah, "Animal_Feeding_Feeder", default, 0, false, 0, null, EntityId.None) { ItemId = uint.MaxValue }).DisplayName);
            Assert.Equal(0u, (new EntityInfo(entity, Vukah, "Animal_Feeding_Feeder", default, 0, false, 0, null, EntityId.None) { ItemId = uint.MaxValue }).ItemId);

            // with-expression keeps ItemId, and 9-tuple deconstruction stays compatible with shipped callers
            var renamed = placed with { TemplateName = "Other_Feeder" };
            Assert.Equal(1234u, renamed.ItemId);
            var (dEntity, dTemplate, dName, dPos, dYaw, dTracked, dSerial, dSpawnTime, dParent) = placed;
            Assert.Equal((entity, (Guid?)Vukah, "Animal_Feeding_Feeder", default(WorldPosition), 0f, false, 0UL, (long?)null, EntityId.None),
                (dEntity, dTemplate, dName, dPos, dYaw, dTracked, dSerial, dSpawnTime, dParent));

            // Game and Mod item sources win too; blank text and Derived fall back to the template chain
            DisplayNames.ItemOverride = (id, language) => id == 1234 ? ("Game Dog Bowl", DisplayNameSource.Game) : null;
            Assert.Equal(("Game Dog Bowl", DisplayNameSource.Game), (placed.DisplayName, placed.DisplayNameSource));
            DisplayNames.ItemOverride = (id, language) => id == 1234 ? ("Mod Dog Bowl", DisplayNameSource.Mod) : null;
            Assert.Equal(("Mod Dog Bowl", DisplayNameSource.Mod), (placed.DisplayName, placed.DisplayNameSource));
            DisplayNames.ItemOverride = (id, language) => ("   ", DisplayNameSource.Game);
            Assert.Equal(("Feeder", DisplayNameSource.Catalog), (placed.DisplayName, placed.DisplayNameSource));
            DisplayNames.ItemOverride = (id, language) => ("Made up", DisplayNameSource.Derived);
            Assert.Equal("Feeder", placed.DisplayName);
            DisplayNames.ItemOverride = null;
            Assert.Equal("Feeder", placed.DisplayName);
        }
        finally
        {
            DisplayNames.ResetForTests();
            Spawn.TemplateOverride = null;
        }
    }

    [Fact]
    public void Npcs_transient_expiring_and_unknown_creature_families_keep_their_templates_name()
    {
        var entity = new EntityId(42);
        var npcId = new Guid("0a1b2c3d-0000-4000-8000-000000000010");
        var townsfolkId = new Guid("0a1b2c3d-0000-4000-8000-000000000011");
        var npcNoneId = new Guid("0a1b2c3d-0000-4000-8000-000000000012");
        var npcStatueId = new Guid("0a1b2c3d-0000-4000-8000-000000000013");
        var npcSwitchId = new Guid("0a1b2c3d-0000-4000-8000-000000000014");
        var futurePetId = new Guid("0a1b2c3d-0000-4000-8000-000000000015");
        var helperNoFamilyId = new Guid("0a1b2c3d-0000-4000-8000-000000000016");
        var baitId = new Guid("0a1b2c3d-0000-4000-8000-000000000017");
        var fireworkId = new Guid("0a1b2c3d-0000-4000-8000-000000000018");
        var bedId = new Guid("0a1b2c3d-0000-4000-8000-000000000019");
        var loreId = new Guid("0a1b2c3d-0000-4000-8000-00000000001a");
        try
        {
            DisplayNames.ItemOverride = (id, language) => id == 888 ? ("Placing Item", DisplayNameSource.Catalog) : null;
            var map = new Dictionary<Guid, TemplateInfo>
            {
                [npcId] = new(npcId, "NPC_Workshop_Blacksmith", "Blacksmith", TemplateKind.Npc, true, true, false, false) { Family = "Npc" },
                [townsfolkId] = new(townsfolkId, "Base_NPC_Townfolk", "Townsfolk", TemplateKind.Other, true, true, false, false) { Family = "Npc_Townsfolk" },
                [npcNoneId] = new(npcNoneId, "NPC_Villager_Extra", "Villager", TemplateKind.Npc, true, true, false, false) { Family = "None" },
                [npcStatueId] = new(npcStatueId, "NPC_unlock_Soul_knowledge_SpawnStatue", "Statue", TemplateKind.Npc, true, true, false, false) { Family = "Prop" },
                [npcSwitchId] = new(npcSwitchId, "NPC_unlock_Soul_knowledge", "Switch", TemplateKind.Npc, true, true, false, false) { Family = "Switch" },
                [futurePetId] = new(futurePetId, "Animal_Pet_Dog_New", "Dog", TemplateKind.Creature, true, true, false, false) { Family = "Pet" },
                [helperNoFamilyId] = new(helperNoFamilyId, "PLACEMENT_HELPER_Animal_Pet_Cat", "Cat", TemplateKind.Other, true, true, false, false) { Family = "None" },
                [baitId] = new(baitId, "FoodBait_T1_Goat", "Goat Bait", TemplateKind.Other, false, true, true, false) { Family = "Prop" },
                [fireworkId] = new(fireworkId, "Player_Consumable_Fireworks_01_Shooter_purple", "Fireworks", TemplateKind.Other, false, true, false, true) { Family = "Prop" },
                [bedId] = new(bedId, "Animal_Pet_Housing_Sleeping_Bed_Cat", "Cat Bed Template", TemplateKind.Creature, true, true, false, false) { Family = "Prop" },
                [loreId] = new(loreId, "LoreText_Note", "Lore Note", TemplateKind.Other, true, true, false, false) { Family = "None" },
            };
            Spawn.TemplateOverride = id => map.GetValueOrDefault(id);
            EntityInfo Of(Guid id) => new(entity, id, map[id].Name, default, 0, false, 0, null, EntityId.None) { ItemId = 888 };

            // NPC and Npc_Townsfolk (even with Kind Other), plus Kind Npc with Family None: template name
            Assert.Equal("Blacksmith", Of(npcId).DisplayName);
            Assert.Equal("Townsfolk", Of(townsfolkId).DisplayName);
            Assert.Equal("Villager", Of(npcNoneId).DisplayName);
            // unknown future family on Kind Creature, or PLACEMENT_HELPER_* outside prop families: fail closed
            Assert.Equal("Dog", Of(futurePetId).DisplayName);
            Assert.Equal("Cat", Of(helperNoFamilyId).DisplayName);
            // transient-only (DoNotSave without LifeTime) and expiring-only (LifeTime without DoNotSave): template name
            Assert.Equal("Goat Bait", Of(baitId).DisplayName);
            Assert.Equal("Fireworks", Of(fireworkId).DisplayName);
            // ItemId is still reported on every carrier
            Assert.Equal(888u, Of(baitId).ItemId);
            Assert.Equal(888u, Of(fireworkId).ItemId);
            // concrete non-living prop families (even with Kind Creature or Npc) and saved non-expiring LoreText take the item name
            Assert.Equal("Placing Item", Of(bedId).DisplayName);
            Assert.Equal("Placing Item", Of(npcStatueId).DisplayName);
            Assert.Equal("Placing Item", Of(npcSwitchId).DisplayName);
            Assert.Equal("Placing Item", Of(loreId).DisplayName);
        }
        finally
        {
            DisplayNames.ResetForTests();
            Spawn.TemplateOverride = null;
        }
    }

    [Fact]
    public void A_projectile_keeps_its_templates_name_not_the_bow_that_fired_it()
    {
        var entity = new EntityId(42);
        try
        {
            DisplayNames.ItemOverride = (id, language) => id == 999 ? ("Hunters Bow", DisplayNameSource.Catalog) : null;
            // the arrow's record: DoNotSave and a LifeTime (the game removes it), no family of its own
            Spawn.TemplateOverride = id => id == Vukah
                ? new TemplateInfo(Vukah, "Projectile_Player_ArrowT4_Iron", "Iron Arrow", TemplateKind.Other, false, false, true, true) { Family = "None" }
                : null;
            var fired = new EntityInfo(entity, Vukah, "Projectile_Player_ArrowT4_Iron", default, 0, false, 0, null, EntityId.None) { ItemId = 999 };
            Assert.Equal("Iron Arrow", fired.DisplayName);  // the template's name, not the bow's
            Assert.Equal(DisplayNameSource.Catalog, fired.DisplayNameSource);
            Assert.Equal(999u, fired.ItemId);  // the bow stays information on the record
        }
        finally
        {
            DisplayNames.ResetForTests();
            Spawn.TemplateOverride = null;
        }
    }

    [Fact]
    public void An_animal_keeps_its_templates_name_however_it_was_put_there()
    {
        var entity = new EntityId(42);
        var wild = new Guid("0a1b2c3d-0000-4000-8000-000000000002");
        try
        {
            DisplayNames.ItemOverride = (id, language) => id == 777 ? ("Goat Statue", DisplayNameSource.Catalog) : null;
            Spawn.TemplateOverride = id => id == Vukah
                    // a farm animal: the game files it under "Animal" (PLACEMENT_HELPER_*), it saves, no LifeTime
                    ? new TemplateInfo(Vukah, "PLACEMENT_HELPER_T1_Animal_Farm_Goat", "Goat", TemplateKind.Other, true, true, false, false) { Family = "Animal" }
                    // a wild animal: Kind Creature, the game files it under no family
                    : id == wild
                    ? new TemplateInfo(wild, "Animal_Wildlife_T1_Goat_AG2", "Goat", TemplateKind.Creature, true, true, false, false) { Family = "None" }
                    : null;
            var farmed = new EntityInfo(entity, Vukah, "PLACEMENT_HELPER_T1_Animal_Farm_Goat", default, 0, false, 0, null, EntityId.None) { ItemId = 777 };
            Assert.Equal("Goat", farmed.DisplayName);  // the template's name, not the item's
            Assert.Equal(777u, farmed.ItemId);
            var wildlife = new EntityInfo(entity, wild, "Animal_Wildlife_T1_Goat_AG2", default, 0, false, 0, null, EntityId.None) { ItemId = 777 };
            Assert.Equal("Goat", wildlife.DisplayName);
        }
        finally
        {
            DisplayNames.ResetForTests();
            Spawn.TemplateOverride = null;
        }
    }

    [Fact]
    public void A_record_Kiln_cannot_read_fails_closed_to_the_templates_name()
    {
        var entity = new EntityId(42);
        try
        {
            DisplayNames.ItemOverride = (id, language) => id == 1234 ? ("Dog Bowl", DisplayNameSource.Catalog) : null;

            // no template at all (the record's Template is null): named from the entity id
            Spawn.TemplateOverride = id => null;
            var noTemplate = new EntityInfo(entity, null, null, default, 0, false, 0, null, EntityId.None) { ItemId = 1234 };
            Assert.Equal("Entity 0000002a", noTemplate.DisplayName);
            Assert.Equal(DisplayNameSource.Derived, noTemplate.DisplayNameSource);

            // a template the list does not know (Template(g) null): the chain from the name
            var unknown = new EntityInfo(entity, Vukah, "Animal_Wolf_T2", default, 0, false, 0, null, EntityId.None) { ItemId = 1234 };
            Assert.Equal("Wolf (T2)", unknown.DisplayName);

            // the build does not name the family ("")
            Spawn.TemplateOverride = id => id == Vukah
                ? new TemplateInfo(Vukah, "Prop_Family_Chest", "Chest", TemplateKind.Prop, true, true, false, false) { Family = "" }
                : null;
            var noFamily = new EntityInfo(entity, Vukah, "Prop_Family_Chest", default, 0, false, 0, null, EntityId.None) { ItemId = 1234 };
            Assert.Equal("Chest", noFamily.DisplayName);  // the template's name, not the item's

            // the build does not report NeverSaved (null)
            Spawn.TemplateOverride = id => id == Vukah
                ? new TemplateInfo(Vukah, "Prop_Family_Chest", "Chest", TemplateKind.Prop, true, true, null, false) { Family = "Prop" }
                : null;
            var unknownSave = new EntityInfo(entity, Vukah, "Prop_Family_Chest", default, 0, false, 0, null, EntityId.None) { ItemId = 1234 };
            Assert.Equal("Chest", unknownSave.DisplayName);
        }
        finally
        {
            DisplayNames.ResetForTests();
            Spawn.TemplateOverride = null;
        }
    }
}
