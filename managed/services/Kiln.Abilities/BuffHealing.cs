// SPDX-License-Identifier: MIT
// healing-received while an entity has a buff (since 0.2.0-dev.32.37): a source of Combat's healing-received shares
// (Kiln.Combat/HealingReceived.cs) for any buff, the game's included. (A status block's "healing-received" modifier is not
// one of these: it grants Kiln's healing-received attribute through the game's own apply, as perks and talents do.)
using System.Runtime.CompilerServices;
using System.Reflection;
namespace Kiln;

public static partial class Abilities
{
    /// <summary>While an entity has <paramref name="buff"/>, the healing it receives changes by <paramref name="share"/>
    /// (0.25 a quarter more, -0.5 half): one more share of <c>Combat.AddHealingReceived</c>'s sum, read from the entity's
    /// buff slots at each heal (a player, a creature, an NPC). For a buff that is not a mod's own status block, such as the
    /// game's Hemotoxin (a status block says it with <c>Stat.HealingReceived</c> in its modifies). Several buffs and
    /// registrations add up. It holds until disposed or its mod unloads. Tick thread, server. Since 0.2.0-dev.32.37. Since
    /// 1.0, a call from a mod that has unloaded adds nothing: the handle it answers does nothing.</summary>
    /// <example><code>
    /// Abilities.AddHealingReceivedWhile(GameBuffs.Ids.Hemotoxin_5ac4f364, -0.5);   // Hemotoxin also halves heals
    /// </code></example>
    /// <exception cref="ArgumentException"><paramref name="buff"/> is <see cref="BuffId.None"/>, or <paramref name="share"/>
    /// is not a finite number.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <seealso cref="Combat.HealingReceivedOf"/>
    [ServerOnly]
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable AddHealingReceivedWhile(BuffId buff, double share)
    {
        const string api = "Abilities.AddHealingReceivedWhile";
        if (!ModContext.TryCallerOrRetired(api, Assembly.GetCallingAssembly(), out var mod)) return NothingHandle.Instance;
        Game.AssertTickThread();
        if (buff.IsNone) throw new ArgumentException("buff id 0 names no buff", nameof(buff));
        if (!double.IsFinite(share)) throw new ArgumentException($"{share} is not a number", nameof(share));
        if (ModContext.LateCall(api, mod)) return NothingHandle.Instance;
        return BuffHealing.Add(buff, share, mod);
    }
}

/// <summary>The buffs that change healing received, as one provider of Combat's sum.</summary>
internal static class BuffHealing
{
    private sealed class Entry(BuffId buff, double share, ModContext? owner) : IDisposable
    {
        public readonly BuffId Buff = buff;
        public readonly double Share = share;
        public readonly ModContext? Owner = owner;
        public Action? OnRetire;
        public void Dispose() => Remove(this);
    }

    private static readonly object Gate = new();
    private static readonly List<Entry> Entries = new();
    private static IDisposable? _provider;

    /// <summary>Tests: the buffs of an entity (null: kiln.players' buff slots).</summary>
    internal static Func<EntityId, IEnumerable<uint>>? BuffsOverride;

    internal static IDisposable Add(BuffId buff, double share, ModContext? owner)
    {
        var e = new Entry(buff, share, owner);
        if (owner is not null)
        {
            e.OnRetire = () => Remove(e);
            if (!owner.TryOnRetiring(e.OnRetire)) return NothingHandle.Instance;  // it unloaded in between
        }
        lock (Gate)
        {
            Entries.Add(e);
            using var noModFlow = ModAttribution.WithoutModFlow();  // the source is Kiln's, shared by every mod
            _provider ??= HealingReceivedRuntime.AddProvider(Sum);
        }
        return e;
    }

    private static void Remove(Entry e)
    {
        IDisposable? drop = null;
        lock (Gate)
        {
            if (!Entries.Remove(e)) return;
            if (Entries.Count == 0)
            {
                drop = _provider;
                _provider = null;
            }
        }
        if (e.Owner is { } owner && e.OnRetire is { } retire) owner.Retiring -= retire;
        drop?.Dispose();
    }

    /// <summary>The sum of the shares of the buffs <paramref name="entity"/> has (each registration once per buff it has).</summary>
    internal static double Sum(EntityId entity)
    {
        Entry[] list;
        lock (Gate)
        {
            if (Entries.Count == 0) return 0;
            list = Entries.ToArray();
        }
        var has = new HashSet<uint>(BuffsOverride is { } f ? f(entity) : PlayerStates.BuffsOf(entity).Select(b => b.Id));
        var sum = 0.0;
        foreach (var e in list)
            if (has.Contains(e.Buff.Value)) sum += e.Share;
        return sum;
    }
}
