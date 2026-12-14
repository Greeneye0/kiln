// SPDX-License-Identifier: MIT
// Abilities.HarvestSequenceOf (since 0.2.0-dev.33.2): the swing the game plays when a player chops or mines with a tool,
// read from the item's own data, so a mod can play it on a companion before Harvesting.Hit. The game's data
// (ItemInfo.sequences[], decoded for Tool_T1_Axe_Scrap_Grassland and Tool_T1_Pickaxe_Scrap_Grassland in
// docs/re/actionspeed-audit.md's inputs) gives a tool two entries for its Primary trigger: its combat swing
// (Attack_Player_2H_Tool_Combat_Chain_1, which requires Combat_Target_Not_Static: a target that moves) and its harvest
// swing (the axe's Mine_Chop_Tree_Interaction1, the pickaxe's Mine_Terraforming_Ore_Interaction_StoneMining), which
// requires neither that nor a skill. Usage: docs/kiln/services/abilities.md "A tool's harvest swing".
using System.Text.Json.Nodes;

namespace Kiln;

public static unsafe partial class Abilities
{
    // the game's ItemActionRequirement name (kiln.gamedata gives requirements by name) on a tool's combat swing
    private const string CombatSwingRequirement = "Combat_Target_Not_Static";

    /// <summary>The swing the game plays when a player chops a tree or mines with <paramref name="item"/>, or null when
    /// the item is not such a tool. The tier 1 axe's is <c>Mine_Chop_Tree_Interaction1</c>, the tier 1 pickaxe's
    /// <c>Mine_Terraforming_Ore_Interaction_StoneMining</c>; every item answers from its own data as the game has it now
    /// (a mod's changes included). Of the item's <c>sequences</c>, a tool has two for the Primary trigger: its combat
    /// swing, which requires <c>Combat_Target_Not_Static</c> (a target that moves), and its harvest swing. This is the
    /// first Primary entry with neither that requirement nor a required skill, for an item that has such a combat swing:
    /// null for a sword, a bow, a rake, food, and an item kiln.gamedata does not know. Play it with
    /// <see cref="PlaySequence(EntityId, Guid, bool)"/>, on a villager too: the animation and its effects play, but there
    /// is no used item, so harvesting stays with <c>Harvesting.Hit</c>. Tick thread. Since 0.2.0-dev.33.2.</summary>
    /// <exception cref="KilnUnavailableException">kiln.gamedata is not here, or the game's data is not loaded yet.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public static Guid? HarvestSequenceOf(ItemId item)
    {
        Game.AssertTickThread();
        if (!Content.GameDataAvailable)
            throw ServiceCaps.Unavailable("kiln.gamedata", "Abilities.HarvestSequenceOf reads the item's sequences from kiln.gamedata, which is not here");
        if (Content.Status() is not { Ready: true })
            throw ServiceCaps.Unavailable("kiln.gamedata", "Abilities.HarvestSequenceOf: the game's data is not loaded yet (no server world)");
        if (Content.ItemData.Get(item.Value) is not { } data) return null;
        try
        {
            return HarvestSequence(data.GetJson("sequences"));
        }
        catch (KeyNotFoundException)
        {
            return null;  // an item kind without a sequences list
        }
    }

    /// <summary>The harvest swing of an item's <c>sequences</c> (kiln.gamedata's JSON: the <c>{path, type, value}</c>
    /// node or the bare array): see <see cref="HarvestSequenceOf"/>.</summary>
    internal static Guid? HarvestSequence(JsonNode? sequences)
    {
        if ((sequences is JsonObject o && o.ContainsKey("path") ? o["value"] : sequences) is not JsonArray list) return null;
        Guid? harvest = null;
        var tool = false;
        foreach (var x in list)
        {
            if (x is not JsonObject e || e["triggeredBy"]?.ToString() != "Primary") continue;
            if (e["sequence"] is not JsonValue v || !v.TryGetValue<string>(out var text) || !Guid.TryParse(text, out var g) || g == Guid.Empty)
                continue;
            if (Requires(e["requirements"], CombatSwingRequirement))
            {
                tool = true;
                continue;
            }
            if (harvest is null && !NamesSkill(e["requiredSkill"])) harvest = g;
        }
        return tool ? harvest : null;
    }

    private static bool Requires(JsonNode? requirements, string name) => requirements switch
    {
        JsonArray a => a.Any(r => r is JsonValue rv && rv.TryGetValue<string>(out var s) && string.Equals(s, name, StringComparison.OrdinalIgnoreCase)),
        JsonValue r when r.TryGetValue<string>(out var s) => s.Split(new[] { ',', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase)),
        _ => false,
    };

    // a required skill: a reference other than none (kiln.gamedata writes a zero reference "none"), read as a costOverride is
    private static bool NamesSkill(JsonNode? value) => HasCostOverride(value);
}
