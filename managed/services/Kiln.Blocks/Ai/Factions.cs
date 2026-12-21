// SPDX-License-Identifier: MIT
// The world's faction relations: who fights whom, for every creature of a faction, on top of the game's own rule (equal factions and the players'
// side are friends; most others fight; a few species leave each other alone). Server side: kiln.npcai's hooks on the game's relation checks.
namespace Kiln;

/// <summary>What kiln.npcai reports: which hooks it has, what is set, how often the game asked and Kiln answered.</summary>
/// <param name="Available">kiln.npcai is here and found the game's checks on this build, as <see cref="Factions.Available"/>.</param>
/// <param name="Installed">Kiln's hooks on the game's relation checks are in place.</param>
/// <param name="Relations">How many faction relations are set in the world's table.</param>
/// <param name="CreatureRows">How many creatures have relations of their own.</param>
/// <param name="Pairs">How many pairs of entities have a setting of their own (a sense filter's refusals set them).</param>
/// <param name="Mapped">The mapped count kiln.npcai reports (the "mapped" in <see cref="ToString"/>).</param>
/// <param name="Calls">How many times the game asked its relation checks.</param>
/// <param name="Answered">How many of those calls Kiln answered itself.</param>
/// <param name="ByPair">Calls answered from a setting on one pair of entities.</param>
/// <param name="ByRow">Calls answered from a creature's own relations.</param>
/// <param name="ByTable">Calls answered from the world's faction table.</param>
public sealed record FactionStatus(bool Available, bool Installed, int Relations, int CreatureRows, int Pairs, int Mapped, ulong Calls, ulong Answered,
    ulong ByPair, ulong ByRow, ulong ByTable)
{
    /// <summary>One line with what kiln.npcai reports: its hooks, how much is set and how often the game asked.</summary>
    public override string ToString() =>
        $"kiln.npcai {(Available ? "on" : "off")}, hooks {(Installed ? "in" : "out")}: {Relations} relation(s), {CreatureRows} creature(s) with their own, {Pairs} pair(s), " +
        $"{Mapped} mapped; {Calls} call(s), {Answered} answered by Kiln (pair {ByPair}, creature {ByRow}, table {ByTable})";
}

/// <summary>
/// Who fights whom in the world, by faction: <c>Factions.Relate(Faction.Vukah, Faction.Scavenger, Relation.Hostile)</c>. The game's targeting, sensors and
/// "is it on my side" checks answer from it. A creature's own view goes on its <see cref="AIBlock.Relations"/> and <see cref="AIBlock.SenseFilter"/>.
/// Settings belong to the calling mod and go when it unloads; two mods on one pair: the last set wins. Tick thread. Server side (and a world a client hosts).
/// </summary>
public static unsafe class Factions
{
    /// <summary>kiln.npcai is here and found the game's checks on this build.</summary>
    public static bool Available
    {
        get
        {
            var t = AiNative.T;
            if (t == null) return false;
            var s = new AiNative.Status { Size = (uint)sizeof(AiNative.Status) };
            return t->GetStatus(&s) == AiNative.Ok && (s.Resolved & 31) == 31 && (s.Reserved & 1) == 0;
        }
    }

    /// <summary>a toward b, and b toward a unless <paramref name="mutual"/> is false. <see cref="Relation.Game"/> gives the pair back to the game.
    /// A late call (code of the mod after it unloaded: from a thread, a timer or an await) sets nothing (since 1.0).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.npcai")]
    public static void Relate(Faction a, Faction b, Relation relation, bool mutual = true)
    {
        Set(a, b, relation);
        if (mutual && a != b) Set(b, a, relation);
    }

    /// <summary>
    /// How <paramref name="who"/> treats <paramref name="other"/>, for this pair only and one way: <see cref="Relation.Neutral"/> makes
    /// <paramref name="who"/> ignore it (the game's sensors and target choice do not take it as an enemy: it picks another or none),
    /// <see cref="Relation.Hostile"/> makes it fight it, <see cref="Relation.Friendly"/> puts it on its side, <see cref="Relation.Game"/> gives the pair
    /// back. <paramref name="other"/>'s view of <paramref name="who"/> stays its own. It holds for <paramref name="seconds"/> (0 to 86400 real seconds;
    /// 0: until given back) and counts from the next step, ahead of the creature's own relations (<see cref="AIBlock.Relations"/>) and the world's
    /// table: <see cref="Between"/> answers with it then. Timed or not, it also goes when either entity dies, despawns or unloads (an entity that
    /// comes back is a new one), when the world stops, and when the mod unloads. It belongs to the calling mod, with its creature blocks' sense
    /// filter answers; two mods on one pair: the last set wins. Both need a faction (creatures and players): a pair with an entity that has none
    /// (a prop, a part) is kept but never answers. Server side and a world a client hosts; a joined client has no kiln.npcai (NotSupportedException).
    /// A villager who fights for a mod (<c>VillagerCombat</c>) and should leave a peaceful animal alone:
    /// <c>Factions.RelatePair(villager, deer, Relation.Neutral, 30)</c>. Since 0.2.0-dev.33.2. A late call (code of the mod after it unloaded: from a
    /// thread, a timer or an await) sets nothing (since 1.0).
    /// </summary>
    /// <exception cref="ArgumentException"><see cref="EntityId.None"/>, the same entity twice, or <paramref name="seconds"/> outside 0..86400.</exception>
    /// <exception cref="KeyNotFoundException">who or other is not in the world (not raised for <see cref="Relation.Game"/>).</exception>
    /// <exception cref="NotSupportedException">kiln.npcai is not loaded here (a joined client, an unknown game build), or its hooks are not
    /// available on this build.</exception>
    /// <exception cref="InvalidOperationException">Off the tick thread, or not from mod code.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.npcai")]
    public static void RelatePair(EntityId who, EntityId other, Relation relation, double seconds = 0)
    {
        if (who.IsNone || other.IsNone) throw new ArgumentException("Factions.RelatePair: an entity, not EntityId.None");
        if (who == other) throw new ArgumentException($"Factions.RelatePair: {who} toward itself");
        if (!Enum.IsDefined(relation)) throw new ArgumentOutOfRangeException(nameof(relation), relation, "Factions.RelatePair: not a Relation");
        if (!(seconds >= 0 && seconds <= 86400)) throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "Factions.RelatePair: 0 to 86400 seconds (0: until given back)");
        if (!ModContext.TryCallerOrRetired("Factions.RelatePair", out var caller)) return;  // a late call: nothing, before the tick check
        var t = Require("Factions.RelatePair");
        RequireTick("Factions.RelatePair");
        var mod = CallerMod("Factions.RelatePair", caller);
        if (ModContext.LateCall("Factions.RelatePair", caller)) return;
        AiRuntime.Watch(mod);
        AiNative.Check(t->PairSet(AiNative.Owner(mod), who.Value, other.Value, (uint)relation, (float)seconds), $"Factions.RelatePair({who}, {other}, {relation})");
        AiRuntime.Related(mod, who, other);
    }

    /// <summary>Gives back every pair the calling mod set for <paramref name="who"/> with <see cref="RelatePair(EntityId, EntityId, Relation, double)"/>
    /// (and its sense filters' answers for it): <paramref name="who"/>'s view of others, not others' views of it, nor another mod's pairs. The game,
    /// its own relations and the world's table answer again from the next step. <see cref="EntityId.None"/> or a gone entity: nothing to give back.
    /// Since 0.2.0-dev.33.2. A late call (code of the mod after it unloaded: from a thread, a timer or an await) gives back nothing: the unload gave
    /// back the mod's pairs (since 1.0).</summary>
    /// <exception cref="NotSupportedException">kiln.npcai is not loaded here (a joined client, an unknown game build).</exception>
    /// <exception cref="InvalidOperationException">Off the tick thread, or not from mod code.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.npcai")]
    public static void ResetPairs(EntityId who)
    {
        if (who.IsNone) return;
        if (!ModContext.TryCallerOrRetired("Factions.ResetPairs", out var caller)) return;  // a late call: nothing, before the tick check
        var t = Require("Factions.ResetPairs");
        RequireTick("Factions.ResetPairs");
        var mod = CallerMod("Factions.ResetPairs", caller);
        if (ModContext.LateCall("Factions.ResetPairs", caller)) return;
        AiNative.Check(t->PairClear(AiNative.Owner(mod), who.Value), $"Factions.ResetPairs({who})");
    }

    /// <summary>Gives every relation the calling mod set back to the game. A late call (code of the mod after it unloaded: from a thread, a timer
    /// or an await) gives back nothing: the unload gave back the mod's relations (since 1.0).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.npcai")]
    public static void Reset()
    {
        if (!ModContext.TryCallerOrRetired("Factions.Reset", out var caller)) return;  // a late call: nothing, before the tick check
        var t = Require("Factions.Reset");
        RequireTick("Factions.Reset");
        var mod = CallerMod("Factions.Reset", caller);
        if (ModContext.LateCall("Factions.Reset", caller)) return;
        AiNative.Check(t->OwnerRelease(AiNative.Owner(mod)), "Factions.Reset");
        AiRuntime.Released(mod);
    }

    /// <summary>The relation the world's table holds for a toward b (any mod's); <see cref="Relation.Game"/> when none.</summary>
    public static Relation Get(Faction a, Faction b)
    {
        var t = AiNative.T;
        return t == null ? Relation.Game : (Relation)t->RelationGet((byte)a, (byte)b);
    }

    /// <summary>What the game's own check answers now: would a fight b. With Kiln's table in it.</summary>
    [RequiresCapability("kiln.npcai")]
    public static bool Fights(Faction a, Faction b)
    {
        var t = Require("Factions.Fights");
        uint h = 0, f = 0;
        AiNative.Check(t->QueryFactions((byte)a, (byte)b, &h, &f), "Factions.Fights");
        return h != 0;
    }

    /// <summary>What the game's own check answers now: is b on a's side.</summary>
    [RequiresCapability("kiln.npcai")]
    public static bool Friends(Faction a, Faction b)
    {
        var t = Require("Factions.Friends");
        uint h = 0, f = 0;
        AiNative.Check(t->QueryFactions((byte)a, (byte)b, &h, &f), "Factions.Friends");
        return f != 0;
    }

    /// <summary>What the game's checks answer now for two entities, a about b, with Kiln's table, a's own relations and its SenseFilter in them.
    /// A creature's own relations and filter answers count from the next step. Tick thread. <see cref="TryBetween"/> answers null
    /// instead of throwing for a target without a faction or without kiln.npcai.</summary>
    /// <exception cref="KeyNotFoundException">a or b has no faction: a prop, a pot, a crate, a container, an entity that is gone,
    /// <see cref="EntityId.None"/> (only creatures and players have one).</exception>
    /// <exception cref="NotSupportedException">kiln.npcai is not loaded here (a <see cref="KilnUnavailableException"/>: an
    /// unknown game build, or not a server world), or its hooks are not available on this build.</exception>
    /// <exception cref="InvalidOperationException">Off the tick thread (or in a program wrap's handler, or in OnBoot).</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.npcai")]
    public static (bool Fights, bool Friends) Between(EntityId a, EntityId b)
    {
        var t = Require("Factions.Between");
        RequireTick("Factions.Between");
        uint h = 0, f = 0;
        AiNative.Check(t->Query(a.Value, b.Value, &h, &f), $"Factions.Between({a}, {b})");
        return (h != 0, f != 0);
    }

    /// <summary>As <see cref="Between"/>, but null where Between throws because there is no answer: a or b has no faction (a
    /// prop, a pot, a crate, an entity that is gone, <see cref="EntityId.None"/>), or kiln.npcai is not loaded or its hooks
    /// are off on this build. Never throws on the tick thread; check <see cref="Available"/> once if null has
    /// to tell "no faction" from "no kiln.npcai". Since 0.2.0-dev.31.35 (mod API 0.2.32).</summary>
    /// <exception cref="InvalidOperationException">Off the tick thread (or in a program wrap's handler, or in OnBoot): a call in
    /// the wrong place, as for <see cref="Between"/>.</exception>
    [TickThreadOnly]
    public static (bool Fights, bool Friends)? TryBetween(EntityId a, EntityId b)
    {
        RequireTick("Factions.TryBetween");
        var t = AiNative.T;
        if (t == null) return null;
        uint h = 0, f = 0;
        var rc = t->Query(a.Value, b.Value, &h, &f);
        if (rc == AiNative.Ok) return (h != 0, f != 0);
        if (rc == AiNative.WrongThread) AiNative.Check(rc, $"Factions.TryBetween({a}, {b})");
        return null;
    }

    /// <summary>What kiln.npcai reports, or null without it.</summary>
    public static FactionStatus? Status
    {
        get
        {
            var t = AiNative.T;
            if (t == null) return null;
            var s = new AiNative.Status { Size = (uint)sizeof(AiNative.Status) };
            if (t->GetStatus(&s) != AiNative.Ok) return null;
            return new FactionStatus((s.Resolved & 31) == 31 && (s.Reserved & 1) == 0, (s.Installed & 1) != 0, (int)s.Relations, (int)s.Rows, (int)s.Pairs, (int)s.Mapped, s.Calls, s.Answered,
                s.ByPair, s.ByRow, s.ByTable);
        }
    }

    private static void Set(Faction a, Faction b, Relation r)
    {
        if (a == Faction.None || b == Faction.None) throw new ArgumentException("Faction.None is not a faction");
        if (!ModContext.TryCallerOrRetired("Factions.Relate", out var caller)) return;  // a late call: nothing, before the tick check
        var t = Require("Factions.Relate");
        RequireTick("Factions.Relate");
        var mod = CallerMod("Factions.Relate", caller);
        if (ModContext.LateCall("Factions.Relate", caller)) return;
        AiRuntime.Watch(mod);
        AiNative.Check(t->RelationSet(AiNative.Owner(mod), (byte)a, (byte)b, (uint)r), $"Factions.Relate({a}, {b}, {r})");
    }

    internal static AiNative.Table* Require(string api)
    {
        var t = AiNative.T;
        if (t != null) return t;
        BlocksRows.Rows.Ensure();
        // a KilnUnavailableException is a NotSupportedException: a catch written before dev.27 still catches it
        throw ServiceCaps.Unavailable("kiln.npcai", $"{api}: kiln.npcai is not loaded (an unknown game build, or not a server world)");
    }

    private static void RequireTick(string api) => Game.AssertTickThread();

    // The calling mod's id: relations belong to a mod (by id). Asked last, as in 0.2.0-dev.33.23: a live mod's own thread (no mod on it) is told
    // that kiln.npcai is missing or that it is off the tick, not that it is no mod. A late call (code of a mod that already unloaded: its thread,
    // a timer, an await; logged once) never gets here: it sets and gives back nothing, and never writes under the id a reload of the mod owns
    // now. The unloading instance's own call (code Kiln runs for the mod as it unloads: a Retiring handler) gets the same checks, then LateCall
    // stops it: its unload gives back its relations.
    private static string CallerMod(string api, ModContext? caller) =>
        caller?.Info.Id ?? throw new InvalidOperationException($"{api}: call it from mod code (relations belong to a mod)");
}
