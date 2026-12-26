// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The ranged weapon in a player's hand on this client. Since 1.0.</summary>
public enum RangedWeaponKind
{
    /// <summary>No known ranged weapon. Check <see cref="RangedWeapon.Known"/> first.</summary>
    None,
    /// <summary>A bow.</summary>
    Bow,
    /// <summary>A staff.</summary>
    Staff,
    /// <summary>A wand.</summary>
    Wand,
}

/// <summary>The game's ranged action on this client. Since 1.0.</summary>
public enum RangedWeaponStep
{
    /// <summary>The client cannot see the player or read the hand.</summary>
    Unknown,
    /// <summary>Idle. A weapon selected on the action bar can still be in hand.</summary>
    Holster,
    /// <summary>Aiming, including quick aim.</summary>
    Aim,
    /// <summary>Aiming and charging.</summary>
    AimAndCharge,
    /// <summary>Firing.</summary>
    Fire,
    /// <summary>Finishing the shot.</summary>
    FireEaseOut,
}

/// <summary>One player's hand as this client sees it. Since 1.0.</summary>
/// <param name="Step">The ranged action, independent of a weapon selected on the bar.</param>
/// <param name="Kind">Which kind is in hand, or None.</param>
/// <param name="Item">The item type in hand, or <see cref="ItemId.None"/>.</param>
public readonly record struct RangedWeapon(RangedWeaponStep Step, RangedWeaponKind Kind, ItemId Item)
{
    /// <summary>False while unloaded, unreadable or outside a client world.</summary>
    public bool Known => Step != RangedWeaponStep.Unknown;
    /// <summary>True while the player holds a bow, staff or wand, even before aiming.</summary>
    public bool InHand => Known && Kind != RangedWeaponKind.None;
}

public static unsafe partial class Client
{
    /// <summary>The game client can read ranged weapons. Off on a dedicated server. Since 1.0.</summary>
    public const string RangedWeaponCapability = "characters.ranged";

    /// <summary>Reads a loaded player's ranged weapon now, including your own predicted hand.
    /// Call on the game's main thread, for example in <see cref="Tick"/>. Returns an unknown hand elsewhere,
    /// on a dedicated server and for a player this client cannot read. Works with any server. Since 1.0.</summary>
    [ClientOnly, TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static RangedWeapon GetRangedWeapon(EntityId player)
    {
        if (player.IsNone || !ModContext.TryReader("Client.GetRangedWeapon", Assembly.GetCallingAssembly(), out _)) return default;
        if (_inRangedChange == player) return _rangedChange;
        var table = RangedNative.Api;
        RangedNative.Row row;
        uint n, session;
        return table != null && table->Read(player.Value, &row, 1, &n, &session) == 0 && n == 1 && row.Entity == player.Value
            ? row.Weapon : default;
    }

    /// <summary>A loaded player's hand, item or ranged action changed. The arguments are the player and the new
    /// reading. An unknown reading ends the old observation on loss of the player, travel or world exit.
    /// Delivered on the game's main thread before this frame's client programs, after local prediction or the
    /// server update visible here. No replay on subscription. Read <see cref="GetRangedWeapon"/> for the initial
    /// value. Unloading the mod or throwing five times in a row removes a handler. Client only. Since 1.0.</summary>
    [ClientOnly]
    public static event Action<EntityId, RangedWeapon>? RangedWeaponChanged
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        add
        {
            if (value is null || !ModContext.TryCaller(nameof(RangedWeaponChanged), Assembly.GetCallingAssembly(), out var mod, value)) return;
            var table = RangedNative.Api;
            if (table == null) return;
            lock (Lock)
            {
                if (mod is not null && !Watch(mod)) return;
                if (_ranged is null)
                {
                    var feed = new RangedFeed();
                    // On the client thread we can take the baseline now. An off-thread late add waits for the next frame.
                    feed.Seed(table);
                    if (table->Watch(&OnRangedFrame) != 0) return;
                    _ranged = feed;
                }
                _ranged.Handlers = [.. _ranged.Handlers, new RangedHandler(value, mod)];
            }
        }
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        remove
        {
            if (value is null || !ModContext.TryCaller(nameof(RangedWeaponChanged), Assembly.GetCallingAssembly(), out var mod, value)) return;
            lock (Lock)
            {
                if (_ranged is not { } feed) return;
                var i = Array.FindLastIndex(feed.Handlers, h => h.Fn == value && ReferenceEquals(h.Mod, mod));
                if (i >= 0) RemoveRanged(h => ReferenceEquals(h, feed.Handlers[i]));
            }
        }
    }

    private sealed class RangedHandler(Action<EntityId, RangedWeapon> fn, ModContext? mod)
    {
        internal readonly Action<EntityId, RangedWeapon> Fn = fn;
        internal readonly ModContext? Mod = mod;
        internal volatile bool Active = true;
        internal int Faults;
    }

    private static RangedFeed? _ranged;
    [ThreadStatic] private static EntityId _inRangedChange;
    [ThreadStatic] private static RangedWeapon _rangedChange;

    // Under Client.Lock, including from Forget. No mod callback runs under that lock.
    private static void RemoveRanged(Predicate<RangedHandler> remove)
    {
        if (_ranged is not { } feed) return;
        foreach (var h in feed.Handlers)
            if (remove(h)) h.Active = false;
        feed.Handlers = Array.FindAll(feed.Handlers, h => h.Active);
        if (feed.Handlers.Length != 0) return;
        _ranged = null;
        RangedNative.Api->Watch(null);
    }

    private sealed class RangedFeed
    {
        internal RangedHandler[] Handlers = [];
        private readonly RangedNative.Row[] _last = new RangedNative.Row[PlayerSlots];
        private uint _count, _session;
        private bool _seedNext;

        internal void Seed(RangedNative.Table* table)
        {
            fixed (RangedNative.Row* rows = _last)
            {
                uint count, session;
                var rc = table->Read(0, rows, PlayerSlots, &count, &session);
                _seedNext = rc == 4; // KILN_ERR_WRONG_THREAD
                _session = session;
                _count = rc == 0 && count <= PlayerSlots ? count : 0;
            }
        }

        internal void Frame(RangedHandler[] handlers, bool stopping)
        {
            // One snapshot and two small passes. Retire the old occupant before announcing any new one.
            var now = stackalloc RangedNative.Row[PlayerSlots];
            uint count = 0, session = 0;
            if (!stopping && (RangedNative.Api->Read(0, now, PlayerSlots, &count, &session) != 0 || count > PlayerSlots))
                count = 0;
            if (!_seedNext || session != _session)
            {
                uint matched = 0;
                for (var i = 0; i < _count; i++)
                {
                    ref readonly var old = ref _last[i];
                    var j = 0;
                    if (session == _session)
                        while (j < count && !now[j].SamePlayer(old)) j++;
                    if (session != _session || j == count) Tell(handlers, old.Entity, default);
                    else
                    {
                        matched |= 1u << j;
                        if (old.Weapon != now[j].Weapon) Tell(handlers, old.Entity, now[j].Weapon);
                    }
                }
                for (var j = 0; j < count; j++)
                    if ((matched & (1u << j)) == 0) Tell(handlers, now[j].Entity, now[j].Weapon);
            }
            _seedNext = false;
            _session = session;
            _count = count;
            new ReadOnlySpan<RangedNative.Row>(now, (int)count).CopyTo(_last);
        }
    }

    private static void Tell(RangedHandler[] handlers, uint entity, RangedWeapon now)
    {
        var outer = ModAttribution.Capture();
        _inRangedChange = new EntityId(entity);
        _rangedChange = now;
        try
        {
            foreach (var h in handlers)
            {
                if (!h.Active || h.Mod is { Alive: false }) continue;
                using var admission = ModAttribution.Admit(h.Mod);
                if (admission.Refused) continue;
                outer.SwitchTo(h.Mod, Sync);
                try
                {
                    h.Fn(_inRangedChange, now);
                    h.Faults = 0;
                }
                catch (Exception e)
                {
                    Report(h.Mod, "Client.RangedWeaponChanged handler threw", e);
                    if (++h.Faults >= MaxFaults)
                    {
                        lock (Lock) RemoveRanged(candidate => ReferenceEquals(candidate, h));
                        Report(h.Mod, "Client.RangedWeaponChanged handler removed after five faults in a row", null);
                    }
                }
            }
        }
        finally
        {
            _inRangedChange = default;
            outer.Restore();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRangedFrame(uint stopping)
    {
        try
        {
            RangedFeed? feed;
            RangedHandler[] handlers;
            lock (Lock)
            {
                feed = _ranged;
                if (feed is null) return;
                handlers = feed.Handlers;
            }
            feed.Frame(handlers, stopping != 0);
        }
        catch (Exception e) { Report(null, "Client.RangedWeaponChanged dispatch failed", e); }
    }
}

internal static unsafe class RangedNative
{
    internal const string Service = "kiln.characters.ranged";
    private static Table* _api;
    internal static Table* Api => _api != null ? _api : (_api = Services.Get<Table>(Service, 1));

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint, Row*, uint, uint*, uint*, int> Read;
        public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<uint, void>, int> Watch;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Row
    {
        public uint Entity, Item, Kind, Step;
        public ulong Account;
        public uint Travel, Slot;
        internal readonly RangedWeapon Weapon => new((RangedWeaponStep)Step, (RangedWeaponKind)Kind, new ItemId(Item));
        internal readonly bool SamePlayer(in Row other) => Entity == other.Entity && Account == other.Account &&
            Travel == other.Travel && Slot == other.Slot;
    }
}
