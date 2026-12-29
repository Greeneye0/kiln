// SPDX-License-Identifier: MIT
// CreatureRef.Rouse, Settle, HoldThreat and ReleaseThreat (since 1.0, kiln#511): the managed face of kiln.creatures' rouse
// (0.2.0-dev.33.41) and aggro_hold (0.2.0-dev.33.42). docs/kiln/services/creatures.md has what the native rows write.
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What <see cref="CreatureRef.Rouse"/> or <see cref="CreatureRef.Settle"/> did. Since 1.0.</summary>
/// <param name="Ok">The creature could be asked. True also when its state was right as it was.</param>
/// <param name="Changed">This call wrote the state.</param>
/// <param name="Before">Its AI state before the call.</param>
/// <param name="After">Its AI state after the call.</param>
/// <param name="Reason">Why the state was left as it was, or why it could not be asked; null when it was written.</param>
public sealed record RouseResult(bool Ok, bool Changed, EnemyState Before, EnemyState After, string? Reason) : IKilnResult
{
    /// <summary>The answer in plain English (never null or empty).</summary>
    public string DisplayName => Changed ? $"{Before} to {After}" : Ok ? $"Left in {After}: {Reason}" : $"Refused: {Reason}";
}

/// <summary>What <see cref="CreatureRef.HoldThreat"/> or <see cref="CreatureRef.ReleaseThreat"/> did. Since 1.0.</summary>
/// <param name="Ok">The creature could be asked.</param>
/// <param name="Held">The calling mod has an entry in the creature's threat memory. It can be true after a refusal, when the
/// entry was written in part: release it then too.</param>
/// <param name="Changed">This call wrote or cleared the entry.</param>
/// <param name="Reason">Why nothing was written, or why it was refused; null when it was written.</param>
public sealed record ThreatHoldResult(bool Ok, bool Held, bool Changed, string? Reason) : IKilnResult
{
    /// <summary>The answer in plain English (never null or empty).</summary>
    public string DisplayName => !Ok ? $"Refused: {Reason}" : Held ? "Target held in its threat memory"
        : Reason is null ? "Target let go" : $"Target not held: {Reason}";
}

/// <summary>kiln.creatures' rows at offsets 632 to 664.</summary>
internal static unsafe class RouseNative
{
    public const uint Fight = 0, Settle = 1, Hold = 0, Release = 1;
    private const uint WithRouse = 648, WithHold = 664;

    /// <summary>KilnCreatureRouseResult (32 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct RouseOut
    {
        public uint Size, Changed, Before, After;
        public NativeStr Reason;
    }

    /// <summary>KilnCreatureAggroResult (32 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct HoldOut
    {
        public uint Size, Changed, Slot, Held;
        public NativeStr Reason;
    }

    [StructLayout(LayoutKind.Explicit, Size = 664)]
    internal struct Table
    {
        [FieldOffset(0)] public ServiceHeader Header;
        [FieldOffset(632)] public delegate* unmanaged[Cdecl]<ulong, uint, uint, RouseOut*, int> Rouse;
        [FieldOffset(648)] public delegate* unmanaged[Cdecl]<ulong, uint, uint, uint, HoldOut*, int> Hold;
    }

    internal static Table* RequireRouse(string api)
    {
        Creatures.RequireTick(api);
        if (!Backend.Current.OnServerWorldThread || Lifecycle.Phase == ServerPhase.Idle)
            throw new InvalidOperationException($"{api} needs the server world tick thread");
        var t = (Table*)CreaturesNative.T;
        if (t == null || t->Header.Size < WithRouse || t->Rouse == null)
            throw new KilnUnavailableException("kiln.creatures", $"{api}: this kiln.creatures cannot rouse (needs 0.2.0-dev.33.41)");
        return t;
    }

    internal static Table* RequireHold(string api)
    {
        Creatures.RequireTick(api);
        if (!Backend.Current.OnServerWorldThread || Lifecycle.Phase == ServerPhase.Idle)
            throw new InvalidOperationException($"{api} needs the server world tick thread");
        var t = (Table*)CreaturesNative.T;
        if (t == null || t->Header.Size < WithHold || t->Hold == null)
            throw new KilnUnavailableException("kiln.creatures", $"{api}: this kiln.creatures cannot hold a threat (needs 0.2.0-dev.33.42)");
        return t;
    }

    internal static string? Words(NativeStr reason, string otherwise, bool changed)
    {
        if (changed) return null;
        var why = reason.ToString();
        return string.IsNullOrEmpty(why) ? otherwise : why;
    }
}

public readonly unsafe partial struct CreatureRef
{
    /// <summary>Puts a creature at rest into its fight: one that is idle, asleep, roaming, on patrol, on its way home or
    /// guarding goes to <see cref="EnemyState.Combat"/>. It needs a target first (<see cref="PreferTarget"/>, and a step for
    /// the game to take it up). A creature in any other state, such as an attack, a hit or its death, is left as it is.
    /// Nothing is held: the game's own AI goes on from there, and leaves the fight at the next step when the creature does not
    /// know of its target, as one that slept or that dropped its fight. Call <see cref="HoldThreat"/> at every tick
    /// for as long as it should fight. Server world, tick thread. Since 1.0.</summary>
    /// <returns>Whether the state was written, both states, and why not.</returns>
    /// <example><code>
    /// var body = EntityRef.Of(scout.Entity);
    /// var target = EntityRef.Of(player);
    /// if (!body.HasSerial || !target.HasSerial) return;
    /// scout.PreferTarget(player, 10);
    /// try
    /// {
    ///     for (var i = 0; i &lt; 120; i++)
    ///     {
    ///         await Context.Scheduler.NextTick();
    ///         if (!body.IsAlive || !target.IsAlive || !scout.HoldThreat(player).Ok) break;
    ///         if (scout.Target == player) _ = scout.Rouse();
    ///     }
    /// }
    /// finally
    /// {
    ///     if (body.IsAlive) { _ = scout.ReleaseThreat(player); scout.ReleaseTarget(); }
    /// }
    /// </code></example>
    /// <exception cref="KeyNotFoundException">The creature is gone.</exception>
    /// <exception cref="KilnUnavailableException">kiln.creatures is missing or older than 0.2.0-dev.33.41.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    /// <seealso cref="Settle"/>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public RouseResult Rouse() => WriteState(RouseNative.Fight, "CreatureRef.Rouse", "Rouse");

    /// <summary>Ends the fight of a creature that has nobody left to fight: from <see cref="EnemyState.Combat"/> to
    /// <see cref="EnemyState.Idle"/>, never back to sleep. While its selected target still exists it is left as it is. Server world,
    /// tick thread. Since 1.0.</summary>
    /// <returns>Whether the state was written, both states, and why not.</returns>
    /// <exception cref="KeyNotFoundException">The creature is gone.</exception>
    /// <exception cref="KilnUnavailableException">kiln.creatures is missing or older than 0.2.0-dev.33.41.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    /// <seealso cref="Rouse"/>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public RouseResult Settle() => WriteState(RouseNative.Settle, "CreatureRef.Settle", "Settle");

    private RouseResult WriteState(uint mode, string api, string change)
    {
        if (Creatures.IsLate(_owner, api, () => Creatures.RequireTick(api)))
            return new RouseResult(false, false, default, default, "the mod has unloaded");  // a late call: nothing
        var t = RouseNative.RequireRouse(api);
        var o = Creatures.RequireOwner(_owner, api);
        var n = new RouseNative.RouseOut { Size = (uint)sizeof(RouseNative.RouseOut) };
        var rc = t->Rouse(o.Native, Entity.Value, mode, &n);
        if (rc != CreaturesNative.Unavailable) Creatures.Check(rc, $"entity {Entity}: {change}");
        var ok = rc == CreaturesNative.Ok;
        var changed = ok && n.Changed != 0;
        if (changed) Creatures.Changed(Entity, change);
        return new RouseResult(ok, changed, (EnemyState)n.Before, (EnemyState)n.After,
            RouseNative.Words(n.Reason, ok ? "its state was right as it was" : "its state cannot be written", changed));
    }

    /// <summary>Gives the creature an entry for <paramref name="target"/> in its threat memory, for a target it does not know of:
    /// one too far away or behind it, or one the game never makes an entry for, without a faction, such as a door or
    /// a training dummy. Without an entry the game drops the target. An entry the game wrote itself is left alone. The entry fades, so call this every
    /// tick while it should hold, then <see cref="ReleaseThreat"/> once, even after a refusal with <see cref="ThreatHoldResult.Held"/>
    /// set. The mod's unload also releases the entry. Server world, tick thread. Since 1.0.</summary>
    /// <param name="target">Whom to remember.</param>
    /// <returns>Whether the calling mod holds the entry, and why not.</returns>
    /// <exception cref="ArgumentException">No target, or the creature itself.</exception>
    /// <exception cref="KeyNotFoundException">The creature is gone.</exception>
    /// <exception cref="KilnUnavailableException">kiln.creatures is missing or older than 0.2.0-dev.33.42.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public ThreatHoldResult HoldThreat(EntityId target) => WriteThreat(target, RouseNative.Hold, "CreatureRef.HoldThreat");

    /// <summary>Clears the entry <see cref="HoldThreat"/> wrote for <paramref name="target"/>. One the game has taken over
    /// since stays. Server world, tick thread. Since 1.0.</summary>
    /// <param name="target">Whom to let go.</param>
    /// <returns>Whether the entry was cleared, and why not.</returns>
    /// <exception cref="ArgumentException">No target, or the creature itself.</exception>
    /// <exception cref="KeyNotFoundException">The creature is gone.</exception>
    /// <exception cref="KilnUnavailableException">kiln.creatures is missing or older than 0.2.0-dev.33.42.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public ThreatHoldResult ReleaseThreat(EntityId target) => WriteThreat(target, RouseNative.Release, "CreatureRef.ReleaseThreat");

    private ThreatHoldResult WriteThreat(EntityId target, uint mode, string api)
    {
        if (Creatures.IsLate(_owner, api, () => Creatures.RequireTick(api)))
            return new ThreatHoldResult(false, false, false, "the mod has unloaded");  // a late call: nothing
        if (target.IsNone || target.Equals(Entity)) throw new ArgumentException($"entity {Entity}: cannot hold {target} as its threat", nameof(target));
        var t = RouseNative.RequireHold(api);
        var o = Creatures.RequireOwner(_owner, api);
        var n = new RouseNative.HoldOut { Size = (uint)sizeof(RouseNative.HoldOut) };
        var rc = t->Hold(o.Native, Entity.Value, target.Value, mode, &n);
        if (rc != CreaturesNative.Unavailable) Creatures.Check(rc, $"entity {Entity}: threat of {target}");
        var ok = rc == CreaturesNative.Ok;
        var changed = ok && n.Changed != 0;
        return new ThreatHoldResult(ok, n.Held != 0, changed,
            RouseNative.Words(n.Reason, ok ? "nothing to write" : "its threat memory cannot be written", changed));
    }
}
