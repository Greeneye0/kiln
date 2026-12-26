// SPDX-License-Identifier: MIT
using System.Buffers.Binary;

namespace LabBotTest;

/// <summary>Where the game's <c>HitEvent</c> keeps what a lab reads, by field name on this build.</summary>
internal sealed record HitLayout(int By, int Target, int Part, int Impact, int Health, int Stamina, int Flags, uint Blocked, uint Killing, uint Healing, uint NoCreature)
{
    /// <param name="offsetOf">The offset of a <c>HitEvent</c> field (base classes included); null when it has none.</param>
    /// <param name="flagOf">The bit of a <c>HitEventFlags</c> name; null when it has none.</param>
    /// <exception cref="InvalidOperationException">The build lacks a name: which ones.</exception>
    internal static HitLayout Of(Func<string, int?> offsetOf, Func<string, int?> flagOf)
    {
        var missing = new List<string>();
        var layout = new HitLayout(Offset("rootSourceId"), Offset("rootTargetId"), Offset("targetId"), Offset("impactId"), Offset("healthChange"), Offset("staminaChange"),
            Offset("flags"), Flag("WasBlocked"), Flag("WasKillingBlow"), Flag("WasHealing"), Flag("WasTerrain") | Flag("WasBuilding"));
        return missing.Count == 0 ? layout
            : throw new InvalidOperationException($"this game build's HitEvent has no {string.Join(", ", missing)}: hits cannot be counted (compare the names in Hits.cs)");

        int Offset(string name)
        {
            if (offsetOf(name) is { } at) return at;
            missing.Add(name);
            return 0;
        }

        uint Flag(string name)
        {
            if (flagOf(name) is { } bit and >= 0 and < 32) return 1u << bit;
            missing.Add("flag " + name);
            return 0;
        }
    }
}

/// <summary>One hit the game's server applied, out of the game's own <c>HitEvent</c>. Kiln's hit events are not used on
/// purpose: a lab counts hits to notice when Kiln loses some (docs/re/labbot.md, "Blows and guards").</summary>
internal readonly record struct Hit(uint By, uint Target, uint Impact, int Damage, int Stamina, bool Blocked, bool Killing)
{
    /// <summary>The hit in <paramref name="data"/>, or null for what is no blow on a creature or player: a heal, a hit on
    /// terrain or a building.</summary>
    internal static Hit? Read(ReadOnlySpan<byte> data, HitLayout at)
    {
        var flags = U32(data, at.Flags);
        if ((flags & (at.Healing | at.NoCreature)) != 0) return null;
        // the creature, not its weak spot; a target that is no part of another may have no root
        var target = U32(data, at.Target) is > 0 and var root ? root : U32(data, at.Part);
        return new Hit(U32(data, at.By), target, U32(data, at.Impact), -(int)U32(data, at.Health), -(int)U32(data, at.Stamina),
            (flags & at.Blocked) != 0, (flags & at.Killing) != 0);
    }

    /// <summary>One hit for each blow and target: a hit on a weak spot comes twice in a step, for the spot and for its
    /// creature. The one that took the most health stays.</summary>
    internal static IEnumerable<Hit> PerBlow(IEnumerable<Hit> step) =>
        step.GroupBy(h => (h.By, h.Target, h.Impact)).Select(g => g.MaxBy(h => h.Damage));

    private static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
}
