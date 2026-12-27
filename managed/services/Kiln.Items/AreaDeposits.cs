// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The base the player stands in, named by its index or by a Quick Stack Station there. Since 1.0.0.</summary>
public sealed class DepositTarget
{
    private DepositTarget(int index, EntityId station) => (BaseIndex, Station) = (index, station);
    /// <summary>The base index, or -1 when the station chooses the base.</summary>
    public int BaseIndex { get; }
    /// <summary>The station, or None for a base index.</summary>
    public EntityId Station { get; }
    /// <summary>The base with this index, zero or higher.</summary>
    public static DepositTarget ForBase(int index) => index >= 0 ? new(index, default) : throw new ArgumentOutOfRangeException(nameof(index));
    /// <summary>The base this Quick Stack Station stands in.</summary>
    public static DepositTarget ForStation(EntityId station) => !station.IsNone ? new(-1, station) : throw new ArgumentException("no station", nameof(station));
}

/// <summary>Limit a deposit to the first MaxChests eligible chests. Zero (the default) means the whole base. Since 1.0.0.</summary>
public sealed class DepositOptions
{
    /// <summary>The most chests to try. Zero means every chest in the base.</summary>
    public int MaxChests { get; init; }
}

/// <summary>Committed (possibly zero items), rolled back, or unable to run in the player's own pass. Since 1.0.0.</summary>
public enum DepositOutcome
{
    /// <summary>The game stored what fit, which can be nothing.</summary>
    Done = 1,
    /// <summary>The game took the whole deposit back. Nothing moved.</summary>
    Refused = 2,
    /// <summary>The deposit never started, for example because the player left. Nothing moved.</summary>
    NotRun = 3,
}

/// <summary>Why this amount moved or stayed. NoRoom also covers stacks the game would not store. Since 1.0.0.</summary>
public enum DepositReason
{
    /// <summary>Stored in the chest.</summary>
    Moved,
    /// <summary>A mod keeps this slot or this amount in the bags.</summary>
    Kept,
    /// <summary>None of the chests tried already holds this item.</summary>
    NoMatch,
    /// <summary>The matching chests are full, or the game wouldn't store the stack.</summary>
    NoRoom,
    /// <summary>A mod stopped the transfer into a matching chest.</summary>
    Protected,
}

/// <summary>One item at one destination, or an amount left in the bags with its reason. Since 1.0.0.</summary>
public sealed class DepositEntry
{
    internal DepositEntry(AreaDepositNative.Row r) =>
        (Item, Chest, Count, Reason) = (new(r.Item), new(r.Chest), r.Count, (DepositReason)r.Reason);
    /// <summary>The item.</summary>
    public ItemId Item { get; }
    /// <summary>The item's name for players. Never null.</summary>
    public string DisplayName => ItemNames.Of(Item).Name;
    /// <summary>None means this amount stayed with the player.</summary>
    public EntityId Chest { get; }
    /// <summary>How many of the item moved or stayed.</summary>
    public ulong Count { get; }
    /// <summary>Why this amount moved or stayed.</summary>
    public DepositReason Reason { get; }
}

/// <summary>The committed amounts, or an empty list for a refusal or a request that did not run. Since 1.0.0.</summary>
public sealed class AreaDepositResult
{
    internal AreaDepositResult(DepositOutcome outcome, DepositEntry[] rows) => (Outcome, Entries) = (outcome, Array.AsReadOnly(rows));
    /// <summary>Whether the deposit was made.</summary>
    public DepositOutcome Outcome { get; }
    /// <summary>What moved and what stayed. Empty unless the outcome is Done.</summary>
    public IReadOnlyList<DepositEntry> Entries { get; }
}

/// <summary>One completed area deposit, after the game commits, including when nothing fit. Since 1.0.0.</summary>
[ServerOnly, TickThreadOnly]
public sealed class AreaDepositedEvent : KilnEvent, IEntityEvent
{
    internal AreaDepositedEvent(EntityId player, DepositTarget target, AreaDepositResult result) =>
        (Player, Target, Result) = (player, target, result);
    /// <summary>The player whose bags were stacked.</summary>
    public EntityId Player { get; }
    /// <summary>The base the deposit went to.</summary>
    public DepositTarget Target { get; }
    /// <summary>What moved and what stayed.</summary>
    public AreaDepositResult Result { get; }
    public bool Involves(EntityId entity) => !entity.IsNone &&
        (entity == Player || entity == Target.Station || Result.Entries.Any(e => e.Chest == entity));
}

public static unsafe partial class Items
{
    private const string AreaCapability = "items.deposit";
    private static AreaDepositNative.Table* DepositTable
    {
        get
        {
            var table = (AreaDepositNative.Table*)T;
            return table != null && T->Header.Version >= 9 && T->Header.Size >= sizeof(AreaDepositNative.Table) &&
                table->Targets != null && table->Area != null && table->Take != null ? table : null;
        }
    }

    /// <summary>Whether this runtime supports area deposits. Since 1.0.0.</summary>
    public static bool DepositAreaAvailable => DepositTable != null && Capabilities.Is(AreaCapability);

    /// <summary>The storage chests that accept deposits in this base, in the order tried. Does not queue a transfer.
    /// Checks the same player, inventory rights and location as DepositArea. Since 1.0.0.</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability(AreaCapability)]
    public static IReadOnlyList<EntityId> DepositTargets(EntityId player, DepositTarget target)
    {
        var table = CheckDeposit(player, target);
        uint count = 0;
        var rc = table->Targets(player.Value, target.BaseIndex, target.Station.Value, null, 0, &count);
        if (rc == ItemsNative.Ok && count == 0) return [];
        if (rc != ItemsNative.BufferTooSmall) throw DepositError(rc);
        var chests = new uint[count];
        fixed (uint* p = chests)
            rc = table->Targets(player.Value, target.BaseIndex, target.Station.Value, p, count, &count);
        if (rc != ItemsNative.Ok) throw DepositError(rc);
        return Array.ConvertAll(chests[..(int)count], id => new EntityId(id));
    }

    private static AreaDepositNative.Table* CheckDeposit(EntityId player, DepositTarget target)
    {
        Services.RequireTickThread("Items.DepositArea");
        ArgumentNullException.ThrowIfNull(target);
        if (player.IsNone) throw new ArgumentException("no player", nameof(player));
        if (!DepositAreaAvailable) throw DepositError(ItemsNative.Unavailable);
        return DepositTable;
    }

    private static Exception DepositError(int rc) => rc == ItemsNative.NotFound
        ? new ArgumentException("The player must be in this base, with inventory access and a valid target.")
        : ServiceCaps.Unavailable(AreaCapability, $"Area deposit unavailable or already pending ({rc}).");

    private sealed record WaitingDeposit(ulong Ticket, EntityId Player, DepositTarget Target, TaskCompletionSource<AreaDepositResult> Done,
        Action? Detach);
    private static readonly List<WaitingDeposit> Deposits = [];
    private static IDisposable? _depositTick;
    internal static Func<string, Action<ulong>, IDisposable?> AddDepositTick = (name, step) => ServiceTickAccess.Add(name, step);
    private static readonly AreaDepositResult NotDeposited = new(DepositOutcome.NotRun, []);

    /// <summary>Quick-stack the player's bags into matching chests in the same base, in one game transaction.
    /// One outstanding request per player. The task completes on a server tick. Since 1.0.0.</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability(AreaCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<AreaDepositResult> DepositArea(EntityId player, DepositTarget target, DepositOptions? options = null)
    {
        const string api = "Items.DepositArea";
        if (!ModContext.TryCallerOrRetired(api, Assembly.GetCallingAssembly(), out var mod) ||
            (mod is not null && ModContext.LateCall(api, mod))) return Task.FromResult(NotDeposited);
        var table = CheckDeposit(player, target);
        if (options is { MaxChests: < 0 }) throw new ArgumentOutOfRangeException(nameof(options));
        _depositTick ??= AddDepositTick("kiln.items deposits", AnswerDeposits) ?? throw DepositError(ItemsNative.Unavailable);
        ulong ticket = 0;
        var rc = table->Area(mod?.Owner ?? 0, player.Value, target.BaseIndex, target.Station.Value, (uint)(options?.MaxChests ?? 0), &ticket);
        if (rc != ItemsNative.Ok)
        {
            StopDepositTickIfIdle();
            throw DepositError(rc);
        }
        var done = new TaskCompletionSource<AreaDepositResult>();
        Action? detach = null;
        if (mod != null)
        {
            // Keep only the ticket in the retirement callback. A callback can run on a different thread.
            var id = ticket;
            Action retire = () => CancelDeposit(id);
            if (mod.TryOnRetiring(retire)) detach = () => mod.Retiring -= retire;
            else retire();
        }
        Deposits.Add(new(ticket, player, target, done, detach));
        return done.Task;
    }

    private static void CancelDeposit(ulong id)
    {
        var table = T;
        if (table != null && table->Cancel != null) table->Cancel(id);
    }

    private static void StopDepositTickIfIdle()
    {
        if (Deposits.Count != 0) return;
        _depositTick?.Dispose();
        _depositTick = null;
    }

    private static AreaDepositResult? AnswerDeposit(ulong ticket)
    {
        var t = DepositTable;
        if (t == null) return NotDeposited;
        uint state = 0, count = 0;
        var rc = t->Take(ticket, &state, null, 0, &count);
        if (rc == ItemsNative.Ok && state == 0) return null;
        if (rc == ItemsNative.Ok) return new((DepositOutcome)state, []);
        if (rc != ItemsNative.BufferTooSmall) return NotDeposited;
        var rows = new AreaDepositNative.Row[count];
        fixed (AreaDepositNative.Row* p = rows) rc = t->Take(ticket, &state, p, count, &count);
        return rc == ItemsNative.Ok ? new((DepositOutcome)state, Array.ConvertAll(rows, r => new DepositEntry(r))) : NotDeposited;
    }

    private static void AnswerDeposits(ulong step)
    {
        List<(WaitingDeposit, AreaDepositResult)>? ready = null;
        for (int i = Deposits.Count - 1; i >= 0; --i)
        {
            var request = Deposits[i];
            if (AnswerDeposit(request.Ticket) is not { } result) continue;
            Deposits.RemoveAt(i);
            request.Detach?.Invoke();
            (ready ??= []).Add((request, result));
        }
        StopDepositTickIfIdle();
        if (ready == null) return;
        for (int i = ready.Count - 1; i >= 0; --i)
        {
            var (request, result) = ready[i];
            try
            {
                if (result.Outcome == DepositOutcome.Done && Events.HasSubscribers<AreaDepositedEvent>())
                    Events.Post(new AreaDepositedEvent(request.Player, request.Target, result));
            }
            finally { request.Done.TrySetResult(result); }
        }
    }
}

internal static unsafe class AreaDepositNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        internal ItemsNative.WithKeptAmount Prefix;
        internal delegate* unmanaged[Cdecl]<uint, int, uint, uint*, uint, uint*, int> Targets;
        internal delegate* unmanaged[Cdecl]<ulong, uint, int, uint, uint, ulong*, int> Area;
        internal delegate* unmanaged[Cdecl]<ulong, uint*, Row*, uint, uint*, int> Take;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Row
    {
        public uint Item, Chest;
        public ulong Count;
        public uint Reason, Reserved;
    }
}
