// SPDX-License-Identifier: MIT
namespace Kiln;

// FreeCrafting and KeepConsumables are native hooks inside the game's own transactions (kiln.rules creative.cpp,
// docs/re/creative-mode-146.md Part 3): the recipe's payment answers "paid" for an operator with FREE_CRAFTING (the
// output still goes in through the same transaction), and the consume removals (fired arrows and thrown items, staff
// ammunition; food, drinks, potions and bandages) remove nothing for an actor with KEEP_CONSUMABLES. KeepConsumables
// needs at least one of the two hooks (the status says which). No managed event mints items. Where the hook is
// not installed (unknown build, an older kiln.rules) the rule stays off and is listed in Denied, as before. The same
// holds for character flight, glider steering (its turn factor and held dive each on their own), NoClip, NoGlider and
// FallSpeed, and the tool radii and MineAnyMaterial
// (since 0.2.0-dev.32.16) (their hooks, this server's build).
internal static class RulesCrafting
{
    /// <summary>Free crafts and kept consumables so far (kiln.rules' counters; 0 without them).</summary>
    public static (ulong Crafts, ulong Kept) Counters =>
        RulesNative.CreativeStatus(out var c) ? (c.CraftsFree, c.ConsumesKept) : (0UL, 0UL);

    private static int _altarRemovalUnavailableSaid;

    internal static EffectiveRules Supported(EffectiveRules rules)
    {
        var (hooks, hooks2) = RulesNative.BothHooks;
        if (rules.IgnoreActiveAltarRemovalInhibitors && (hooks & RulesNative.HookActiveAltarRemoval) == 0 &&
            Interlocked.Exchange(ref _altarRemovalUnavailableSaid, 1) == 0)
            RulesRuntime.Log(LogLevel.Warn, "active altar removal stays off: the native rules.active_altar_removal hook is unavailable on this build; other rules still apply");
        return Supported(rules, hooks, rules.FlightPose == FlightPose.Levitate && Capabilities.Is(RulesNative.LevitateCapability), hooks2,
            rules.LootReach?.Loose is null || Capabilities.Is(Loot.ReachCapability), !rules.InstantPickup || Capabilities.Is(Loot.InstantCapability),
            rules.LootReach?.Collects != true || LootCollector.Available);
    }

    internal static EffectiveRules Supported(EffectiveRules rules, uint hooks, bool levitate = false,
        uint hooks2 = uint.MaxValue, bool lootReach = true, bool lootInstant = true, bool lootCollect = true)
    {
        if (rules.FlightPose == FlightPose.Levitate && !RulesNative.SupportsLevitate(hooks, levitate))
            rules = rules with { FlightPose = FlightPose.Superman };
        var noCraft = rules.FreeCrafting && (hooks & RulesNative.HookCraft) == 0;
        var noKeep = rules.KeepConsumables && (hooks & (RulesNative.HookConsume | RulesNative.HookConsumeBuff)) == 0;
        var noFly = rules.CharacterFlight != CharacterFlightMode.Off && (hooks & RulesNative.HookFlight) == 0;
        var noSteer = rules.GlideSteer is not null && (hooks & RulesNative.HookGlideSteer) == 0;
        // the player's game is told what this server runs: a value only their game has the hook for would part the two
        var noTurn = rules.GlideTurn is { } gt && ((gt.Factor is { } tf && tf != 1) || (gt.FactorWhileBack is { } bf && bf != 1)) &&
                     (hooks2 & RulesNative.Hook2GlideTurn) == 0;
        var noDive = rules.GlideTurn is { DiveOnHeldForward: true } && (hooks2 & RulesNative.Hook2GlideDive) == 0;
        var noClip = rules.NoClip && (hooks & RulesNative.HookNoClip) == 0;
        var noGlider = rules.NoGlider && (hooks & RulesNative.HookNoGlider) == 0;
        var noFall = rules.FallSpeed != 1 && (hooks & RulesNative.HookFallSpeed) == 0;
        var noAirJumps = (rules.AirJumps is not null || rules.AirJumpSpeed is not null) && (hooks2 & RulesNative.Hook2AirJumps) == 0;
        var noUpdrafts = rules.UpdraftsPerFlight is not null && (hooks2 & RulesNative.Hook2Updrafts) == 0;
        var noRoll = rules.NoLandingRoll && (hooks2 & RulesNative.Hook2LandingRoll) == 0;
        var noAltarPlacement = rules.ActiveAltarPlacement != ActiveAltarPlacementRules.None &&
            (hooks & RulesNative.HookActiveAltarPlacement) == 0;
        var noAltarRemoval = rules.IgnoreActiveAltarRemovalInhibitors && (hooks & RulesNative.HookActiveAltarRemoval) == 0;
        var noRadius = (rules.DigRadius != 1 || rules.RakeRadius != 1 || rules.OvergrowthRadius != 1 || rules.DecayRadius != 1) &&
            (hooks & RulesNative.HookToolRadius) == 0;
        var noMineAny = rules.MineAnyMaterial && (hooks & RulesNative.HookMineAny) == 0;
        var noReach = rules.LootReach?.Loose is not null && !lootReach;
        var noCollect = rules.LootReach?.Collects == true && !lootCollect;
        var noInstant = rules.InstantPickup && !lootInstant;
        if (!noCraft && !noKeep && !noFly && !noSteer && !noClip && !noGlider && !noFall && !noAltarPlacement && !noAltarRemoval &&
            !noRadius && !noMineAny && !noAirJumps && !noUpdrafts && !noRoll && !noTurn && !noDive && !noReach && !noCollect && !noInstant)
            return rules;
        var denied = rules.Denied.ToList();
        if (noCraft) denied.Add("freeCraftingUnavailable");
        if (noKeep) denied.Add("keepConsumablesUnavailable");
        if (noFly) denied.Add("characterFlightUnavailable");
        if (noSteer) denied.Add("glideSteerUnavailable");  // GlideBoost then flies as before
        if (noTurn) denied.Add("glideTurnUnavailable");  // the glider steers on, at the game's turn rate
        if (noDive) denied.Add("glideDiveUnavailable");
        if (noClip) denied.Add("noClipUnavailable");
        if (noGlider) denied.Add("noGliderUnavailable");
        if (noFall) denied.Add("fallSpeedUnavailable");
        if (noAirJumps) denied.Add("airJumpsUnavailable");
        if (noUpdrafts) denied.Add("updraftsUnavailable");
        if (noRoll) denied.Add("noLandingRollUnavailable");
        if (noAltarPlacement) denied.Add("activeAltarPlacementUnavailable");
        if (noAltarRemoval) denied.Add("activeAltarRemovalUnavailable");
        if (noRadius) denied.Add("toolRadiusUnavailable");
        if (noMineAny) denied.Add("mineAnyMaterialUnavailable");
        if (noReach) denied.Add("lootReachUnavailable");
        if (noCollect) denied.Add("lootCollectUnavailable");
        if (noInstant) denied.Add("instantPickupUnavailable");
        return rules with
        {
            NoGlider = rules.NoGlider && !noGlider, FallSpeed = noFall ? 1 : rules.FallSpeed,
            AirJumps = noAirJumps ? null : rules.AirJumps, AirJumpSpeed = noAirJumps ? null : rules.AirJumpSpeed,
            UpdraftsPerFlight = noUpdrafts ? null : rules.UpdraftsPerFlight,
            NoLandingRoll = rules.NoLandingRoll && !noRoll,
            NoClip = rules.NoClip && !noClip,
            ActiveAltarPlacement = noAltarPlacement ? ActiveAltarPlacementRules.None : rules.ActiveAltarPlacement,
            IgnoreActiveAltarRemovalInhibitors = rules.IgnoreActiveAltarRemovalInhibitors && !noAltarRemoval,
            FreeCrafting = rules.FreeCrafting && !noCraft, KeepConsumables = rules.KeepConsumables && !noKeep,
            CharacterFlight = noFly ? CharacterFlightMode.Off : rules.CharacterFlight,
            GlideSteer = noSteer ? null : rules.GlideSteer,
            GlideTurn = Trimmed(rules.GlideTurn, noTurn, noDive),
            DigRadius = noRadius ? 1 : rules.DigRadius, RakeRadius = noRadius ? 1 : rules.RakeRadius,
            OvergrowthRadius = noRadius ? 1 : rules.OvergrowthRadius, DecayRadius = noRadius ? 1 : rules.DecayRadius,
            MineAnyMaterial = rules.MineAnyMaterial && !noMineAny,
            LootReach = Trimmed(rules.LootReach, noReach, noCollect), InstantPickup = rules.InstantPickup && !noInstant,
            Denied = denied,
        };
    }

    // The glide turn rule without what this build cannot do; null when nothing of it is left.
    private static GlideTurnRule? Trimmed(GlideTurnRule? turn, bool noTurn, bool noDive)
    {
        if (turn is null || (!noTurn && !noDive)) return turn;
        if (noTurn) turn = turn with { Factor = null, FactorWhileBack = null };
        if (noDive) turn = turn with { DiveOnHeldForward = false };
        return turn is { Factor: null, FactorWhileBack: null, DiveOnHeldForward: false } ? null : turn;
    }

    // The reach without what this build cannot do; null when nothing of it is left.
    private static LootReachRule? Trimmed(LootReachRule? reach, bool noReach, bool noCollect)
    {
        if (reach is null) return null;
        if (noReach) reach = reach with { Loose = null };
        if (noCollect) reach = reach with { Corpses = null, Chests = null, Plants = null };
        return reach is { Loose: null, Corpses: null, Chests: null, Plants: null } ? null : reach;
    }
}
