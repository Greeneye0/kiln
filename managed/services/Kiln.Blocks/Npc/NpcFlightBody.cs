// SPDX-License-Identifier: MIT
// What the game needs to fly a body, in one place: a creature of a mod gets it here, from its animation's flight roles and its ai.flight.
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>The flight data of a creature template of a mod.</summary>
internal static class NpcFlightBody
{
    /// <summary>The game's component that makes a body a flyer.</summary>
    internal const string Component = "Flying";

    /// <summary>m/s², for a body that gets the component from Kiln. It is added zeroed, and with 0 the game's own flight never changes speed.</summary>
    internal const double DefaultAcceleration = 40; // kiln-game-value: not a game value: Kiln's default for a body it gives flight data to

    /// <summary>Whether the running game's template has flight data; null where that can't be read here (tests replace it).</summary>
    internal static Func<string, bool?> GameHasFlightData = ReadHasFlightData;

    /// <summary>Whether the running game can put a new body on the ground from its template; null where its types can't be read (tests replace it).</summary>
    internal static Func<bool?> GameCanStartOnGround = ReadCanStartOnGround;

    internal static bool HasFlightData(string template) =>
        GameHasFlightData(template) ?? Stock.Contains(NpcCompiler.GameTemplate(template)?.Name ?? template);

    /// <summary>Writes into a template's fields what its flight roles and ai.flight ask for.</summary>
    /// <returns>The components its base lacks, or null. A flying creature as base keeps its own data wherever the block says nothing.</returns>
    internal static IReadOnlyList<string>? Lower(BlockContext ctx, Lowered low, JsonObject fields, AIBlock ai, NpcFlightRoles? roles, string template)
    {
        var flight = ai.Flight;
        if (roles == null && flight == null) return null;
        var flies = HasFlightData(template);
        if (roles == null && !flies)
            throw new BlockError(ctx.Block, "ai.flight", $"{template} can't fly: give the animation flightRoles, or start from a flying creature");
        roles?.Apply(fields, added: !flies);

        // a value of ai.tune for the same field stands: it is already in the fields
        void Set(string field, JsonNode value)
        {
            if (!fields.ContainsKey($"{Component}.{field}")) fields[$"{Component}.{field}"] = value;
        }
        if (flight?.Acceleration is { } acceleration) Set("maxAcceleration", acceleration);
        else if (!flies) Set("maxAcceleration", DefaultAcceleration);
        // Whether it is in the air when it appears: ai.flight.startsFlying is put into effect here and nowhere else. Not set on a
        // body that gets the component from Kiln, the zeroed field means on the ground.
        if (flight?.StartsFlying is { } starts) Set("flyAfterSpawn", starts);
        if (flight?.FallsWhenHit is { } falls)
        {
            Set("fallOnHit", falls);
            Set("fallOnParryStun", falls);
        }
        return flies ? null : StartOnGround(ctx, low, fields);
    }

    /// <summary>The game's running state of a flyer. A template may list it, with the value a new body starts with.</summary>
    private const string StateComponent = "DynamicFlying";

    // A new body with Flying chooses once whether it is a flyer, from the ground under it: a little above the ground already
    // counts as the air, and it stays a flyer when it stands later. A template that says "not flying" itself is not asked. Only
    // for a body that gets Flying here and doesn't start in the air: a creature on a flying base starts as its base does.
    private static string[] StartOnGround(BlockContext ctx, Lowered low, JsonObject fields)
    {
        if (fields[$"{Component}.flyAfterSpawn"] is JsonValue value && value.TryGetValue<bool>(out var inTheAir) && inTheAir) return [Component];
        if (GameCanStartOnGround() == false)
        {
            var (mod, text) = (ctx.Mod, $"{ctx.Block}: this game version has no {StateComponent} with a NotFlying state, so a creature that appears above the ground can start in the air");
            low.AfterCommit(() =>
            {
                lock (mod.Warnings)
                {
                    if (mod.Warnings.Contains(text)) return;
                    mod.Warnings.Add(text);
                }
                mod.ReportDirty = true;
                BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod.Id}: {text}");
            });
            return [Component];
        }
        fields.TryAdd($"{StateComponent}.state", "NotFlying");
        return [Component, StateComponent];
    }

    private static bool? ReadCanStartOnGround()
    {
        try
        {
            if (!GameTypes.Available) return null;
            return GameTypes.Find($"keen::ecs::{StateComponent}")?.Field("state")?.Type.EnumValues.Any(v => v.Name == "NotFlying") == true;
        }
        catch (Exception e) when (e is KilnUnavailableException or NotSupportedException or InvalidOperationException or ArgumentException or DllNotFoundException)
        {
            return null;
        }
    }

    private static bool? ReadHasFlightData(string template)
    {
        try
        {
            // The templates are read on the tick thread once the game has them. Elsewhere (a client's OnLoad, OnBoot) the list below answers.
            if (!Game.IsTickThread || Content.Templates.Get(template) is not { } entry) return null;
            try { return entry.GetJson(Component) is { } json && json["absent"] is null; }
            catch (KeyNotFoundException) { return false; }
        }
        catch (Exception e) when (e is KilnUnavailableException or NotSupportedException or InvalidOperationException or ArgumentException or DllNotFoundException)
        {
            return null;
        }
    }

    // The game's creature templates that carry Flying, by name, as of client build 27410447. Only for where the game can't be read.
    private static readonly HashSet<string> Stock = new(StringComparer.OrdinalIgnoreCase)
    {
        "Animal_Wildlife_Flying_Bird", "Base_Animal_Wildlife_Flying", "Base_Enemy_Boss_Circling", "Base_Enemy_Flying", "Base_Enemy_Flying_VFX",
        "Base_Enemy_Fogger_JellyFloater_hookPtE", "Base_Enemy_Skeleton_FlyingSkull", "Base_Enemy_Skeleton_HollowWisp",
        "Base_Enemy_Vulture_Hover_hook", "Base_Enemy_Vulture_hook_OLD", "Base_Enemy_Wildlife_IceWisp", "Base_Enemy_Wildlife_WillOWisp",
        "Base_Enemy_Wildlife_WillOWisp_Explosive", "Base_Wildbeast_Bat_Hover_hook", "Base_Wildbeast_Raven_Hover_hook",
        "Enemy_AncientConstruct_Modular03_Siren", "Enemy_AncientConstruct_Modular10_Slicer", "Enemy_AncientConstruct_Modular10_sleep",
        "Enemy_Boss_Fog_Dragon", "Enemy_Fog_Bug_Critter_Hover_HeavyAdd_CritterQueen", "Enemy_Fog_Bug_Critter_Hover_Ranger_Elite",
        "Enemy_Fog_Bug_Critter_Hover_hook", "Enemy_Fogger_Banshee_Hover_Elite", "Enemy_Fogger_Banshee_Hover_hook",
        "Enemy_Fogger_Banshee_Hover_hook_SummonStone", "Enemy_Fogger_JellyFloater_M", "Enemy_Fogger_JellyFloater_XL",
        "Enemy_Fogger_MageHeavy_SummonStone", "Enemy_Fogger_MageHeavy_bossHealtBar", "Enemy_Fogger_MageHeavy_hook", "Enemy_Fogger_Mage_Illusion",
        "Enemy_SkeletonGiantLizard_HollowWisp", "Enemy_Skeleton_FlyingSkull", "Enemy_Skeleton_FlyingSkull_Dungeon",
        "Enemy_Skeleton_FlyingSkull_Mage_Summon", "Enemy_Skeleton_HollowWisp", "Enemy_Skeleton_Necromancer_AfterDeath_FlyingSkull",
        "Enemy_Skeleton_Necromancer_AfterDeath_FlyingSkull_Dungeon", "Enemy_Vulture_Desert_Flying_OLD", "Enemy_Vulture_Fog_Flying_OLD",
        "Enemy_Vulture_Fog_Nest_OLD", "Enemy_Vulture_Hover_Nest_Coldheights", "Enemy_Vulture_Hover_Nest_Desert", "Enemy_Vulture_Hover_Nest_Fog",
        "Enemy_Vulture_Hover_Roaming_Coldheights", "Enemy_Vulture_Hover_Roaming_Coldheights_ShowCase", "Enemy_Vulture_Hover_Roaming_Desert",
        "Enemy_Vulture_Hover_Roaming_Fog", "Enemy_Vulture_Hover_Roaming_Fog_BossAdd", "Enemy_Vulture_Mountain_Flying_OLD",
        "Enemy_Vulture_Mountain_Nest_OLD", "Enemy_Vulture_Nest_OLD", "Enemy_Wildbeast_Bat_Frost_Hover", "Enemy_Wildbeast_Bat_Neutral_Hover",
        "Enemy_Wildbeast_Bat_Neutral_Hover_Summon_Shaman_Elite_Beast", "Enemy_Wildbeast_Bat_Shock_Hover",
        "Enemy_Wildbeast_Bat_Shock_Hover_Summon_Shaman_Elite_Beast", "Enemy_Wildbeast_Raven_Neutral_Hover",
        "Enemy_Wildbeast_Raven_Scavenger_Hover", "Enemy_Wildlife_Bird_Flying_Deprecated", "Enemy_Wildlife_IceWisp_Gen0",
        "Enemy_Wildlife_IceWisp_Gen1", "Enemy_Wildlife_IceWisp_Gen2", "Enemy_Wildlife_Plague_Mosquito_Swarm_WIP",
        "Enemy_Wildlife_Plague_WaspBee_FogMonstrosity_summon", "Enemy_Wildlife_Plague_WaspBee_Swarm_Underworld", "Enemy_Wildlife_Stinger",
        "Enemy_Wildlife_Stinger_Poison_Variant", "Enemy_Wildlife_Stinger_Summon_Shaman_Elite_Beast", "Enemy_Wildlife_WaspBee_Swarm",
        "Enemy_Wildlife_WilloWisp_Explosive_Gen0", "Enemy_Wildlife_WilloWisp_Explosive_Gen1", "Enemy_Wildlife_WilloWisp_Explosive_Gen2",
        "FakePlayer_Vulture_Mountain_OLD", "Player_Companion_FlyingSkull", "Player_Companion_FlyingSkull_GemOfSkullsPerk",
        "Player_Companion_FlyingSkull_NecromancerSkill", "Player_Companion_FlyingSkull_Throwable_T2", "Player_Companion_FlyingSkull_Throwable_T3",
        "Player_Companion_FlyingSkull_Throwable_T4", "Player_Companion_FlyingSkull_Throwable_T5", "Player_Companion_FlyingSkull_Throwable_T6",
        "enemy_fogger_banshee_hover_hook_lore_knowledgeTrigger",
    };
}
