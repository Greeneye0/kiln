// SPDX-License-Identifier: MIT
// Abilities.HarvestSequenceOf (since 0.2.0-dev.33.2) offline: the harvest swing picked from an item's sequences as
// kiln.gamedata gives them. The entries are the game's own (ItemInfo.sequences of Tool_T1_Axe_Scrap_Grassland,
// Tool_T1_Pickaxe_Scrap_Grassland and Weapon_T1_1H_Sword_01, server 27235125; fields trimmed).
using System.Text.Json.Nodes;
using Kiln;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class HarvestSwingTests
{
    private static readonly Guid Chop = new("28897594-a5db-4198-920a-c361e6224a77");        // Mine_Chop_Tree_Interaction1
    private static readonly Guid Mine = new("4a4d7893-aa27-4be7-8972-dbf296cd59c3");        // Mine_Terraforming_Ore_Interaction_StoneMining
    private static readonly Guid Combat = new("673a64e1-3536-4df8-ba4a-76c33d1778ee");      // Attack_Player_2H_Tool_Combat_Chain_1
    private static readonly Guid Block = new("b9cb2fed-4c44-426e-902d-57b5c54b402d");
    private static readonly Guid Parry = new("2b856cb6-c2d2-4e93-88d4-d07ee44c613d");
    private static readonly Guid AxeSkill = new("d4d9492f-5722-4de9-a0ea-9fcf4a5bcc5e");    // ..._WoodAxe_Chop_WhirlAttack
    private static readonly Guid PickSkill = new("64d56b3c-7700-4590-8e53-9959b7d1711c");   // ..._Pickaxe_Mine_Smash

    private const string None = "00000000-0000-0000-0000-000000000000";

    private static JsonNode Entry(string trigger, Guid sequence, string requirements = "[]", string skill = None) =>
        JsonNode.Parse($$"""{"triggeredBy": "{{trigger}}", "sequence": "{{sequence}}", "requirements": {{requirements}}, "requiredSkill": "{{skill}}"}""")!;

    private static JsonNode Sequences(params JsonNode[] entries) =>
        new JsonObject { ["path"] = "sequences", ["type"] = "array", ["value"] = new JsonArray(entries) };

    [Fact]
    public void TheAxesHarvestSwingIsItsPlainPrimaryChop()
    {
        // the harvest swing comes first, the combat swing third
        var axe = Sequences(
            Entry("Primary", Chop),
            Entry("Block", Block),
            Entry("Primary", Combat, """["Combat_Target_Not_Static"]"""),
            Entry("Parry", Parry),
            Entry("SpecialAbility", AxeSkill, skill: "9dc0f6e2-31f6-41d0-a18a-6c6b4082ce4f"));
        Assert.Equal(Chop, Abilities.HarvestSequence(axe));
    }

    [Fact]
    public void ThePickaxesHarvestSwingComesAfterItsCombatSwing()
    {
        // the combat swing first (with NotInBuildingFlyMode too), the harvest swing third
        var pickaxe = Sequences(
            Entry("Primary", Combat, """["Combat_Target_Not_Static", "NotInBuildingFlyMode"]"""),
            Entry("Block", Block),
            Entry("Primary", Mine),
            Entry("Parry", Parry),
            Entry("SpecialAbility", PickSkill, """["ValidPrimaryCursor"]""", "57ddf3f4-f936-4737-9eac-323a495f17ee"));
        Assert.Equal(Mine, Abilities.HarvestSequence(pickaxe));
        // the bare array, as GetJson of the value gives it
        Assert.Equal(Mine, Abilities.HarvestSequence(pickaxe["value"]));
    }

    [Fact]
    public void AnItemWithoutACombatSwingHasNoHarvestSwing()
    {
        // the sword: Primary entries, none of them a tool's combat swing
        var sword = Sequences(
            Entry("Primary", new Guid("638aa4d9-7886-45f4-9604-966979bf01fe"), """["IsAirborne_Not_Falling"]""", "340a2ac7-0000-0000-0000-000000000001"),
            Entry("Block", Block),
            Entry("Primary", new Guid("23542042-4376-4ded-afc9-5d99cfd95aff")),
            Entry("Parry", Parry));
        Assert.Null(Abilities.HarvestSequence(sword));
        // a bow, food: one plain Primary
        Assert.Null(Abilities.HarvestSequence(Sequences(Entry("Primary", new Guid("07a47364-8c18-4763-84e8-c71f4a5a2c5b")))));
        Assert.Null(Abilities.HarvestSequence(null));
        Assert.Null(Abilities.HarvestSequence(JsonNode.Parse("[]")));
    }

    [Fact]
    public void ASkillGatedOrRequirementGatedOnlyEntryIsNotTheSwingButAPlainOneIs()
    {
        // a Primary entry that needs a skill is a skill's swing, not the harvest; the plain one after it is
        var tool = Sequences(
            Entry("Primary", Combat, """["Combat_Target_Not_Static"]"""),
            Entry("Primary", AxeSkill, skill: "9dc0f6e2-31f6-41d0-a18a-6c6b4082ce4f"),
            Entry("Primary", Chop));
        Assert.Equal(Chop, Abilities.HarvestSequence(tool));
        // a combat swing alone: none
        Assert.Null(Abilities.HarvestSequence(Sequences(Entry("Primary", Combat, """["Combat_Target_Not_Static"]"""))));
        // kiln.gamedata's "none" for a zero reference is no skill; the requirement name is matched in any case
        var named = Sequences(
            Entry("Primary", Combat, """["combat_target_not_static"]"""),
            Entry("Primary", Chop, skill: "none"));
        Assert.Equal(Chop, Abilities.HarvestSequence(named));
    }
}
