// SPDX-License-Identifier: MIT
// Salvage (1.0, kiln.items): one piece of gear salvaged as the game does it, and what came out. The native side
// (salvage.cpp) puts the game's own request into the player's input around one run; this side asks and waits. The method
// is Greeneye0's Auto Loot's (MIT, Copyright (c) 2026 Greeneye0).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>How a salvage ended. Since 1.0.0.</summary>
public enum SalvageOutcome
{
    /// <summary>The game salvaged the piece: it is gone, and <see cref="SalvageResult.Got"/> says what came in.</summary>
    Salvaged = 1,
    /// <summary>The game kept the piece: there is no room for what would come out, or it cannot be salvaged.</summary>
    Refused = 2,
    /// <summary>The piece was no longer in that slot when its turn came, or the player had left. Kiln did nothing.</summary>
    Gone = 3,
    /// <summary>It did not run: the player's own item actions were in the way for two seconds, or the world closed.</summary>
    NotRun = 4,
    /// <summary>The player wears the piece or holds it in their hands. Kiln did nothing: only what is put away is
    /// salvaged.</summary>
    Worn = 5,
}

/// <summary>One thing a salvage gave. Since 1.0.0.</summary>
/// <param name="Item">The item.</param>
/// <param name="Count">How many of it.</param>
public sealed record SalvageGot(ItemId Item, int Count)
{
    /// <summary>The item's name for players, as <see cref="ItemInfo.DisplayName"/> gives it. Never null or empty.</summary>
    public string DisplayName => ItemNames.Of(Item).Name;
}

/// <summary>The answer to <see cref="Items.Salvage"/>. Since 1.0.0.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Item">The piece that was asked for.</param>
/// <param name="Got">What came into the player's bags; empty unless <see cref="SalvageOutcome.Salvaged"/>.</param>
public sealed record SalvageResult(SalvageOutcome Outcome, ItemId Item, IReadOnlyList<SalvageGot> Got)
{
    /// <summary>The name of the piece for players. Never null or empty; a call that asked nothing names no item.</summary>
    public string DisplayName => ItemNames.Of(Item).Name;
}

public static unsafe partial class Items
{
    internal const string SalvageCapability = "items.salvage";

    private static readonly object SalvageGate = new();
    private static readonly List<(ulong Ticket, ItemId Item, TaskCompletionSource<SalvageResult> Done)> Salvaging = new();
    private static IDisposable? _salvageTick;
    private static bool _salvageLooked;

    /// <summary>The table (tests set it). Null: kiln.items has no salvage here.</summary>
    internal static ISalvageTable? SalvageTable;
    /// <summary>Whether a capability row is on (tests set it).</summary>
    internal static Func<string, bool> SalvageCapabilityOn = name => Capabilities.Is(name);
    /// <summary>How the answers get their tick (tests set it).</summary>
    internal static Func<string, Action<ulong>, IDisposable?> SalvageAddTick = (name, step) => ServiceTickAccess.Add(name, step);

    /// <summary>True when <see cref="Salvage"/> works here: capability <c>items.salvage</c> (<see cref="Capabilities.Why"/>
    /// says why not). Read live: false before the game's type data is loaded.</summary>
    public static bool SalvageAvailable => SalvageCapabilityOn(SalvageCapability) && CurrentSalvage is { } t && t.Status() != 0;

    /// <summary>Salvages the piece of gear in <paramref name="slot"/> of <paramref name="player"/>, as the game's own
    /// salvage action does: the game works out what comes out, swaps the piece for it and keeps the piece when there is no
    /// room. The player's own item actions, moves and sorts go first, so the answer may take a few steps; the task completes
    /// on the tick thread.</summary>
    /// <param name="player">The player who carries the piece.</param>
    /// <param name="slot">A slot of one of that player's inventories that holds a piece of gear.</param>
    /// <exception cref="ArgumentException">No player or slot, a slot that is not this player's, an empty slot, or a slot with
    /// a plain stack.</exception>
    /// <exception cref="KilnUnavailableException"><c>items.salvage</c> is off here, that piece already waits to be
    /// salvaged, or too many salvages wait.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(SalvageCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<SalvageResult> Salvage(EntityId player, SlotId slot)
    {
        if (!ModContext.TryCallerOrRetired("Items.Salvage", Assembly.GetCallingAssembly(), out var mod)) return NothingSalvaged();
        Services.RequireTickThread("Items.Salvage");
        if (mod is { Alive: false }) throw new InvalidOperationException("the mod is unloading");
        if (player == EntityId.None) throw new ArgumentException("no player", nameof(player));
        if (slot.IsNone) throw new ArgumentException("no slot", nameof(slot));
        if (!SalvageCapabilityOn(SalvageCapability) || CurrentSalvage is not { } table)
            throw ServiceCaps.Unavailable(SalvageCapability, "Items.Salvage: not available here");
        if (mod is not null && ModContext.LateCall("Items.Salvage", mod)) return NothingSalvaged();  // the retired instance's own call
        var rc = table.Salvage(mod?.Owner ?? 0, player.Value, slot.Value, out var ticket);
        if (rc == ItemsNative.InvalidArgument) throw new ArgumentException($"slot {slot} holds no piece of gear", nameof(slot));
        if (rc == ItemsNative.NotFound) throw new ArgumentException($"{player} is no player, or slot {slot} is empty or not theirs", nameof(slot));
        if (rc != ItemsNative.Ok)
            throw ServiceCaps.Unavailable(SalvageCapability,
                $"Items.Salvage: kiln.items cannot salvage here, that piece already waits, or too many salvages wait ({rc})");
        var done = new TaskCompletionSource<SalvageResult>();
        lock (SalvageGate)
        {
            Salvaging.Add((ticket, ItemId.None, done));
            _salvageTick ??= SalvageAddTick("kiln.items salvage", _ => AnswerSalvages());
        }
        return done.Task;
    }

    private static Task<SalvageResult> NothingSalvaged() => Task.FromResult(new SalvageResult(SalvageOutcome.NotRun, ItemId.None, []));

    private static void AnswerSalvages()
    {
        List<(TaskCompletionSource<SalvageResult> Done, SalvageResult Answer)>? answered = null;
        lock (SalvageGate)
        {
            for (var i = Salvaging.Count - 1; i >= 0; i--)
            {
                var (ticket, item, done) = Salvaging[i];
                var rc = SalvageTable!.Take(ticket, out var result);
                if (rc == ItemsNative.Ok && result.State == ItemSalvageNative.Pending)
                {
                    Salvaging[i] = (ticket, new ItemId(result.Item), done);  // the name, should the ticket go unanswered
                    continue;
                }
                Salvaging.RemoveAt(i);
                (answered ??= []).Add((done, rc == ItemsNative.Ok ? Read(result) : new SalvageResult(SalvageOutcome.NotRun, item, [])));
            }
            if (Salvaging.Count == 0)
            {
                _salvageTick?.Dispose();
                _salvageTick = null;
            }
        }
        if (answered is null) return;
        for (var i = answered.Count - 1; i >= 0; i--) answered[i].Done.TrySetResult(answered[i].Answer);  // oldest first
    }

    private static SalvageResult Read(ItemSalvageNative.Result r)
    {
        var got = new SalvageGot[Math.Min(r.GotCount, ItemSalvageNative.GotRoom)];
        for (var i = 0; i < got.Length; i++) got[i] = new SalvageGot(new ItemId(r.Got[2 * i]), (int)r.Got[2 * i + 1]);
        return new SalvageResult((SalvageOutcome)r.State, new ItemId(r.Item), got);
    }

    internal static ISalvageTable? CurrentSalvage
    {
        get
        {
            if (SalvageTable != null || _salvageLooked) return SalvageTable;
            var t = Services.Get<ItemsNative.Table>(ItemsNative.Service, ItemsNative.Version);
            if (t == null) return null;  // not loaded yet: asked again
            _salvageLooked = true;
            var salvage = ItemSalvageNative.Get(t);
            if (salvage != null) SalvageTable = new NativeSalvageTable(salvage);
            return SalvageTable;
        }
    }

    /// <summary>Forgets every waiting salvage (tests).</summary>
    internal static void ResetSalvage()
    {
        lock (SalvageGate)
        {
            Salvaging.Clear();
            _salvageTick?.Dispose();
            _salvageTick = null;
        }
        SalvageTable = null;
        _salvageLooked = false;
    }
}

/// <summary>The salvage members appended to kiln.items v9 after the loot members (kiln_items.h, offsets 504..520; table
/// size 528).</summary>
internal static unsafe class ItemSalvageNative
{
    internal const uint Pending = 0, GotRoom = 16;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Result
    {
        internal uint Size, State, Item, GotCount;
        internal fixed uint Got[2 * (int)GotRoom];  // {item, count} pairs
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        internal ItemLootNative.Table Prefix;
        internal delegate* unmanaged[Cdecl]<uint> Status;
        internal delegate* unmanaged[Cdecl]<ulong, uint, ulong, ulong*, int> Salvage;
        internal delegate* unmanaged[Cdecl]<ulong, Result*, int> Take;
    }

    /// <summary>The table with the salvage members, or null (an older Kiln).</summary>
    internal static Table* Get(ItemsNative.Table* t)
    {
        if (t == null || t->Header.Version < 9 || t->Header.Size < sizeof(Table)) return null;
        return (Table*)t;
    }
}

/// <summary>The salvage members of the kiln.items table, so tests can stand in for them.</summary>
internal interface ISalvageTable
{
    uint Status();
    int Salvage(ulong owner, uint player, ulong slot, out ulong ticket);
    int Take(ulong ticket, out ItemSalvageNative.Result result);
}

internal sealed unsafe class NativeSalvageTable(ItemSalvageNative.Table* table) : ISalvageTable
{
    private readonly ItemSalvageNative.Table* _t = table;

    public uint Status() => _t->Status();

    public int Salvage(ulong owner, uint player, ulong slot, out ulong ticket)
    {
        ulong t = 0;
        var rc = _t->Salvage(owner, player, slot, &t);
        ticket = t;
        return rc;
    }

    public int Take(ulong ticket, out ItemSalvageNative.Result result)
    {
        ItemSalvageNative.Result r = default;
        r.Size = (uint)sizeof(ItemSalvageNative.Result);
        var rc = _t->Take(ticket, &r);
        result = r;
        return rc;
    }
}
