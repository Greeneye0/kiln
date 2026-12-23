// SPDX-License-Identifier: MIT
// Paid changes (kiln#248, since 0.2.0-dev.32.35): one exact cost (ItemCosts) and a set of instance data changes on one item,
// as one operation that a crash or a restart never leaves half done without saying so. The intent goes on the item's record
// before the cost is submitted (InstanceStore.Paid.cs); when the receipt settles, in the same tick, a committed cost applies
// every change and closes the intent, a refused or uncertain one only closes it. Every staging of a save first takes in the
// receipts that settled (ItemCosts.Durable.Stage, quietly), so a generation holds either the intent and a cost still waiting,
// or the outcome; and it holds the receipts (bundle service/kiln.item_costs/world, key "receipts") and the outcomes (key
// "paid") beside the items' data. After a load an intent left in a record is decided from what the save proves (Recover):
// rolled forward only when the save proves the debit, else Uncertain or Refused, never refunded by Kiln.
// docs/kiln/modding/item-costs.md "Pay for a change to one item". Tick thread, server side.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>The instance data changes of one paid change: keys of one item set to values or removed, all applied in the same
/// tick once the cost is committed, or none. Since 0.2.0-dev.32.35.</summary>
/// <remarks>Each key at most once; at most <see cref="MaxChanges"/> changes; <see cref="Persist.Session"/> keys are refused
/// (a paid change must outlive a restart). A <see cref="Persist.Carried"/> key of the calling mod's own is changed as
/// Carried (since 1.0.0): the intent on the item's record keeps each key's scope, so a recovery after a restart gives the
/// value back as Carried; the intent itself, the cost and its receipt stay on this world and never travel. The values are
/// read as JSON when <see cref="PaidChanges.Apply"/> is called: later edits to the objects do not count.</remarks>
public sealed class InstanceChanges
{
    /// <summary>The most changes one paid change makes.</summary>
    public const int MaxChanges = 16;

    internal sealed record Change(InstanceKeyInfo Info, Func<InstanceStore, string>? Json);

    internal readonly List<Change> List = [];

    /// <summary>The changes so far.</summary>
    public int Count => List.Count;

    /// <summary>Sets <paramref name="key"/> to <paramref name="value"/> (replacing what the item has).</summary>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException">A <see cref="Persist.Session"/> key, a key already in these changes, or more than
    /// <see cref="MaxChanges"/> changes.</exception>
    public InstanceChanges Set<T>(InstanceKey<T> key, T value) where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        Check(key.Info);
        List.Add(new Change(key.Info, store => store.JsonForSet(key.Info, value)));
        return this;
    }

    /// <summary>Removes the item's value of <paramref name="key"/> (nothing happens for that key when it has none).</summary>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="ArgumentException">As <see cref="Set{T}"/>.</exception>
    public InstanceChanges Remove<T>(InstanceKey<T> key) where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(key);
        Check(key.Info);
        List.Add(new Change(key.Info, null));
        return this;
    }

    private void Check(InstanceKeyInfo info)
    {
        if (info.Persist == Persist.Session)
            throw new ArgumentException($"instance key {info.ModId}:{info.Name} is Persist.Session: a paid change must outlive a restart", "key");
        if (List.Any(c => ReferenceEquals(c.Info, info) || (c.Info.ModId == info.ModId && c.Info.Name == info.Name)))
            throw new ArgumentException($"instance key {info.ModId}:{info.Name} is in these changes already", "key");
        if (List.Count >= MaxChanges) throw new ArgumentException($"at most {MaxChanges} changes in one paid change", "key");
    }
}

/// <summary>Where a paid change is. Since 0.2.0-dev.32.35.</summary>
public enum PaidChangeState
{
    /// <summary>Its cost has not settled yet.</summary>
    Pending = 0,

    /// <summary>The cost was taken and every change is on the item.</summary>
    Applied = 1,

    /// <summary>Nothing was taken and nothing changed (<see cref="PaidChangeResult.Refusal"/> says why).</summary>
    Refused = 2,

    /// <summary>Whether the cost was taken is not known (the game's call faulted, or the save that came back after a restart
    /// cannot prove it). Nothing changed. Kiln never refunds it; <see cref="PaidChangeResult.Cost"/> has what is known.</summary>
    Uncertain = 3,

    /// <summary>The cost was taken before a restart, the save that came back proves it, and the changes were made after the
    /// load, on the item's saved record: they are on the item when it is back.</summary>
    Recovered = 4,

    /// <summary>The cost was taken, but the item's data was gone before the changes could be made (the item was destroyed,
    /// or its record was lost or set aside). <see cref="PaidChangeResult.Cost"/> is the receipt: the mod may refund it.</summary>
    PaidNotApplied = 5,
}

/// <summary>Why a paid change was refused. Since 0.2.0-dev.32.35.</summary>
public enum PaidChangeRefusal
{
    /// <summary>Not refused.</summary>
    None = 0,

    /// <summary>The cost was refused: <see cref="PaidChangeResult.Cost"/>'s <see cref="CostReceipt.Refusal"/> says why.</summary>
    Cost = 1,

    /// <summary>The request id belongs to another paid change, or to a cost made outside <see cref="PaidChanges"/>.</summary>
    RequestConflict = 2,

    /// <summary>The item is in no holder a save keeps (not a world holder, not a player's inventory with a character).</summary>
    NotKept = 3,

    /// <summary>The calling mod has unloaded: code of the mod that outlived it (its own thread, a timer, an await), or code
    /// Kiln runs for it as it unloads. Nothing was taken and nothing changed; the request id stays free. Since 1.0.</summary>
    ModUnloaded = 4,
}

/// <summary>A paid change's outcome. Since 0.2.0-dev.32.35.</summary>
public sealed record PaidChangeResult : IKilnResult
{
    internal PaidChangeResult(Guid requestId, PaidChangeState state, ItemInstanceRef target, ItemId item, string mod, IReadOnlyList<string> keys)
    {
        RequestId = requestId;
        State = state;
        Target = target;
        Item = item;
        Mod = mod;
        Keys = keys;
    }

    /// <summary>The request id the change was made under.</summary>
    public Guid RequestId { get; }

    /// <summary>Where it is.</summary>
    public PaidChangeState State { get; internal init; }

    /// <summary>The item the changes are for, as of this session; <see cref="ItemInstanceRef.None"/> for a change of before a
    /// restart whose item has not come back yet.</summary>
    public ItemInstanceRef Target { get; internal init; }

    /// <summary>The item type of <see cref="Target"/>.</summary>
    public ItemId Item { get; }

    /// <summary>The name players see for <see cref="Item"/>, as <see cref="ItemInfo.DisplayName"/> gives it; "Nothing" for no
    /// item. Never null or empty.</summary>
    public string DisplayName => Item.IsNone ? DisplayNames.NoItem : ItemNames.Of(Item).Name;

    /// <summary>Which source answered <see cref="DisplayName"/>.</summary>
    public DisplayNameSource DisplayNameSource => Item.IsNone ? DisplayNameSource.Derived : ItemNames.Of(Item).Source;

    /// <summary>The id of the mod that asked for it.</summary>
    public string Mod { get; }

    /// <summary>The keys it changes, as <c>"mod:name"</c>.</summary>
    public IReadOnlyList<string> Keys { get; }

    /// <summary>The cost's receipt (null while <see cref="PaidChangeState.Pending"/>, or when no receipt is known).</summary>
    public CostReceipt? Cost { get; internal init; }

    /// <summary>Why it was refused (<see cref="PaidChangeRefusal.None"/> when not refused).</summary>
    public PaidChangeRefusal Refusal { get; internal init; }

    /// <summary>True when the cost was taken and the changes are made (<see cref="PaidChangeState.Applied"/> or
    /// <see cref="PaidChangeState.Recovered"/>).</summary>
    public bool Ok => State is PaidChangeState.Applied or PaidChangeState.Recovered;

    /// <summary>Why not <see cref="Ok"/>; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; internal init; }

    /// <summary>The result in one line, for a log.</summary>
    public override string ToString() => $"paid change {RequestId} on {DisplayName} ({string.Join(", ", Keys)}): {State}" +
                                         (Refusal != PaidChangeRefusal.None ? $" ({Refusal})" : "") + (Reason is { } r ? $": {r}" : "");
}

/// <summary>A paid change that was running when the world was saved was decided after a load (Recovered, Uncertain or
/// Refused), or a recovered one's item data was lost before it came back (PaidNotApplied). Tick thread, after the load.
/// Since 0.2.0-dev.32.35.</summary>
[ServerOnly]
public sealed class PaidChangeRecoveredEvent : KilnEvent
{
    internal PaidChangeRecoveredEvent(PaidChangeResult result) => Result = result;

    /// <summary>What became of it.</summary>
    public PaidChangeResult Result { get; }
}

/// <summary>
/// One exact cost and instance data changes on one item, as one operation (kiln#248). Since 0.2.0-dev.32.35.
/// </summary>
/// <remarks>
/// <para>What is guaranteed. The cost is <see cref="ItemCosts"/>' (a stack take, or a gear wear for a gear selection). The
/// changes go on the item when its receipt is committed, in the same tick, all of them; when the cost is refused or
/// uncertain, none. A save never holds a taken cost without its changes or the changes without the cost: each staging takes
/// in the receipts that settled first, and the intent rides the item's record in the same generation. One request id is one
/// paid change: the same call again (same cost, same changes) gets the same task or result, across a restart too; anything
/// else under it is <see cref="PaidChangeRefusal.RequestConflict"/>.</para>
/// <para>After a restart. A change whose cost had settled is answered from the save. One still running when the world was
/// saved is decided at the load: rolled forward (<see cref="PaidChangeState.Recovered"/>) only when the cost was paid from a
/// world holder (a chest, a station) and the world's data is the world file's own, since only then does the world that came
/// back prove the debit; a cost paid from a player's inventory (the character's file may be older than the world's) or a load
/// of older data is <see cref="PaidChangeState.Uncertain"/>; a cost the save shows waiting at the game's snapshot never ran
/// (<see cref="PaidChangeState.Refused"/>). Each one raises <see cref="PaidChangeRecoveredEvent"/> and is listed by
/// <see cref="Recovered"/>. Kiln never refunds an uncertain one.</para>
/// <para>Capabilities: <c>saves.instance_data</c>, and the cost's (<c>items.costs.stacks</c> or <c>items.costs.wear</c>).
/// Tick thread, server side, from mod code.</para>
/// </remarks>
public static class PaidChanges
{
    internal const string Scope = "service/kiln.item_costs/world";
    internal const string ReceiptsKey = "receipts", ResultsKey = "paid";
    internal const int Format = 1;
    internal const int ResultsKept = 4096;

    private sealed class Op
    {
        public required Guid Id;
        public required string Mod;
        public required ModContext? Context;
        public required string RecordId;
        public required ItemInstanceRef Target;
        public required ItemId Item;
        public required List<(string Mod, string Key, string? Json, bool Carried)> Changes;
        public required string Fingerprint;
        public required int World;
        public required TaskCompletionSource<PaidChangeResult> Tcs;
        public bool Retired;
        public string? LostWhy;
    }

    private sealed record Done(PaidChangeResult Result, string Fingerprint, int World, bool Restored);

    private static readonly Dictionary<Guid, Op> Ops = new();
    private static readonly Dictionary<Guid, Done> Results = new();
    private static readonly Queue<Guid> ResultOrder = new();
    private static readonly List<Guid> RecoveredIds = [];
    private static readonly List<KilnEvent> Waiting = [];
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static int _world;
    private static bool _staging;

    /// <summary>Tests: the process dies between a committed receipt and its changes (the receipt is settled, the intent
    /// stays on the record, nothing else happens).</summary>
    internal static bool CrashBeforeApply;

    /// <summary>Pays <paramref name="amount"/> of <paramref name="cost"/> and, once the cost is committed, makes
    /// <paramref name="changes"/> on <paramref name="target"/> in the same tick.</summary>
    /// <param name="cost">What pays: a stack selection is taken (<see cref="ItemCosts.Take"/>), a gear selection worn
    /// (<see cref="ItemCosts.Wear"/>).</param>
    /// <param name="amount">Items to take, or durability units to wear.</param>
    /// <param name="requestId">One id per intended paid change; send the same again to ask what became of it.</param>
    /// <param name="target">The item the changes are for (a stamped ref), in a world holder or a player's inventory.</param>
    /// <param name="changes">At least one change.</param>
    /// <param name="allowBreak">A gear cost may break the tool (<see cref="ItemCosts.Wear"/>).</param>
    /// <returns>A task that completes on the tick thread when the cost settles: <see cref="PaidChangeState.Applied"/>,
    /// <see cref="PaidChangeState.Refused"/>, <see cref="PaidChangeState.Uncertain"/> or
    /// <see cref="PaidChangeState.PaidNotApplied"/>. Not completed when the calling mod unloads first (the change still
    /// settles; <see cref="Find"/> tells).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="cost"/> or <paramref name="changes"/> is null.</exception>
    /// <exception cref="ArgumentException">An empty request id, no changes, a none, stamp-less or stale target, an item type
    /// a key does not allow, values over 64 KB as JSON together, or what <see cref="ItemCosts.Take"/> /
    /// <see cref="ItemCosts.Wear"/> refuse.</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> or the cost's capability is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, not from a mod's code, or a key's mod has
    /// unloaded.</exception>
    /// <remarks>A late call (code of the mod after it unloaded: its own thread, a timer, an await) takes and changes
    /// nothing: <see cref="PaidChangeState.Refused"/>, <see cref="PaidChangeRefusal.ModUnloaded"/>, before any check. Code
    /// Kiln runs for the mod as it unloads gets the checks above and their throws, then the same refusal (since 1.0;
    /// before, it took the cost and made the changes).</remarks>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static Task<PaidChangeResult> Apply(ItemSelection cost, int amount, Guid requestId, ItemInstanceRef target, InstanceChanges changes, bool allowBreak = false)
    {
        // a late call takes and changes nothing, before any check (and so before the tick check: no throw on its thread). The
        // retired instance's own call (Kiln running its code as it unloads) makes 0.2.0-dev.33.23's checks below, each
        // throwing as there, and then takes and changes nothing, logged once (R6, rule (b): 33.23 took the cost and applied
        // the changes, and kept the retired instance watched; no player's data is lost by not starting a paid change)
        if (!ModContext.TryCallerOrRetired("PaidChanges.Apply", out var caller))
            return Task.FromResult(new PaidChangeResult(requestId, PaidChangeState.Refused, target, target.Item, caller?.Info.Id ?? "", [])
                { Refusal = PaidChangeRefusal.ModUnloaded, Reason = $"{(caller is null ? "the mod" : $"mod '{caller.Info.Id}'")} has unloaded: nothing was taken or changed" });
        ArgumentNullException.ThrowIfNull(cost);
        ArgumentNullException.ThrowIfNull(changes);
        if (requestId == Guid.Empty) throw new ArgumentException("an empty request id: give each intended paid change its own", nameof(requestId));
        if (changes.Count == 0) throw new ArgumentException("no changes", nameof(changes));
        if (target.IsNone) throw new ArgumentException("no item (ItemInstanceRef.None)", nameof(target));
        if (!target.Entity.HasSerial) throw new ArgumentException($"{target} carries no stamp: take item refs from kiln.items' reads and results", nameof(target));
        var store = InstanceData.Use("PaidChanges.Apply", changes.List[0].Info);
        foreach (var c in changes.List) InstanceData.Use("PaidChanges.Apply", c.Info);
        if (caller is null) throw new InvalidOperationException("PaidChanges.Apply must be called from a mod's code (its handlers, OnLoad or tasks)");
        foreach (var c in changes.List.Where(c => c.Info.Persist == Persist.Carried && c.Info.ModId != caller.Info.Id))
            throw new ArgumentException($"instance key {c.Info.ModId}:{c.Info.Name} is Persist.Carried and not {caller.Info.Id}'s own: a paid change " +
                                        "changes only the calling mod's own carried keys", nameof(changes));
        var list = changes.List.Select(c => (c.Info.ModId, c.Info.Name, c.Json?.Invoke(store), c.Info.Persist == Persist.Carried)).ToList();
        var bytes = list.Sum(c => c.Item3 is { } j ? Encoding.UTF8.GetByteCount(j) : 0);
        if (bytes > InstanceStore.MaxValueBytes)
            throw new ArgumentException($"the changes are {bytes} bytes as JSON together; at most {InstanceStore.MaxValueBytes} in one paid change", nameof(changes));
        var keys = list.Select(c => $"{c.Item1}:{c.Item2}").ToList();
        var fp = Fingerprint(cost.IsStack, cost.ExpectedItem, amount, allowBreak, list);
        PaidChangeResult Refuse(PaidChangeRefusal why, string reason, ItemId item) =>
            new(requestId, PaidChangeState.Refused, target, item, caller.Info.Id, keys) { Refusal = why, Reason = reason };
        // one request id, one paid change: the same call is the same task or result, anything else a conflict
        if (Ops.TryGetValue(requestId, out var running))
            return running.Fingerprint == fp ? running.Tcs.Task : Task.FromResult(Refuse(PaidChangeRefusal.RequestConflict, "the request id is held by another paid change", target.Item));
        if (Results.TryGetValue(requestId, out var done))
            return done.Fingerprint == fp
                ? Task.FromResult(done.Result)
                : Task.FromResult(Refuse(PaidChangeRefusal.RequestConflict, "the request id was used by another paid change", target.Item));
        if (ItemCosts.Durable.Knows(requestId))
            return Task.FromResult(Refuse(PaidChangeRefusal.RequestConflict, "the request id was used by a cost made outside PaidChanges", target.Item));
        // the item: live in this session, allowed for every key, in a holder a save keeps
        LiveItem? live = null;
        foreach (var c in changes.List)
        {
            InstanceData.CarriedDecided(store, c.Info, target);
            live = store.Lookup(target, c.Info, create: true) ?? throw new ArgumentException($"{target} is stale: the item is gone, or its id belongs to another item now", nameof(target));
            if (c.Json is not null && InstanceStore.SlotOf(live, c.Info, create: false) is { } slot)
                InstanceStore.CheckScope(slot, c.Info);  // same check as Set, before any cost is submitted
        }
        if (!InstanceStore.Kept(live!))
        {
            store.DropIfEmpty(live!);
            return Task.FromResult(Refuse(PaidChangeRefusal.NotKept, "the item is in no holder a save keeps (a world holder, or a player's inventory with a character)", live!.Fields.Item));
        }
        if (ModContext.LateCall("PaidChanges.Apply", caller))  // the retired instance, after the checks
        {
            store.DropIfEmpty(live!);
            return Task.FromResult(Refuse(PaidChangeRefusal.ModUnloaded, $"mod '{caller.Info.Id}' has unloaded: nothing was taken or changed", live!.Fields.Item));
        }
        // the intent goes on the item's record before the cost is submitted: any save that has the cost has the intent
        var op = new Op
        {
            Id = requestId, Mod = caller.Info.Id, Context = caller, RecordId = live!.RecordId, Target = live.Ref, Item = live.Fields.Item, Changes = list,
            Fingerprint = fp, World = _world, Tcs = new TaskCompletionSource<PaidChangeResult>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        InstanceStore.PutJson(live.Values, InstanceStore.PaidOwner, Key(requestId), Intent(op, cost, amount, allowBreak));
        Ops[requestId] = op;
        // a live caller here (the retired instance answered above); TryOnRetiring refuses a mod gone meanwhile
        if (Watched.Add(caller) && !caller.TryOnRetiring(() => Retire(caller))) Watched.Remove(caller);
        Task<CostReceipt> paid;
        try
        {
            paid = ItemCosts.AsService(() => cost.IsStack ? ItemCosts.Take(cost, amount, requestId) : ItemCosts.Wear(cost, amount, requestId, allowBreak));
        }
        catch
        {
            Ops.Remove(requestId);
            InstanceStore.PutJson(live.Values, InstanceStore.PaidOwner, Key(requestId), null);
            store.DropIfEmpty(live);
            throw;
        }
        // refused at once (a closed id, a player not in game, the world's data not read yet): not remembered, as ItemCosts
        // does not remember it either, so the same id may be asked again
        if (paid.IsCompletedSuccessfully && Ops.ContainsKey(requestId)) Settle(op, paid.Result, remember: false);
        return op.Tcs.Task;
    }

    /// <summary>What became of the paid change made under <paramref name="requestId"/> (this world, this process or a save
    /// that came back); null when none is known (the newest <c>4096</c> are kept).</summary>
    [ServerOnly]
    [TickThreadOnly]
    public static PaidChangeResult? Find(Guid requestId)
    {
        if (Ops.TryGetValue(requestId, out var op))
            return new PaidChangeResult(op.Id, PaidChangeState.Pending, op.Target, op.Item, op.Mod, op.Changes.Select(c => $"{c.Mod}:{c.Key}").ToList())
            {
                Reason = "its cost has not settled yet",
            };
        return Results.GetValueOrDefault(requestId)?.Result;
    }

    /// <summary>The paid changes the last load of the world decided (each also raised <see cref="PaidChangeRecoveredEvent"/>),
    /// as they are now.</summary>
    [ServerOnly]
    [TickThreadOnly]
    public static IReadOnlyList<PaidChangeResult> Recovered() =>
        RecoveredIds.Select(id => Results.GetValueOrDefault(id)?.Result).OfType<PaidChangeResult>().ToList();

    // ------------------------------------------------------------------------------------------- settling ----

    /// <summary>ItemCosts' observer: every receipt as it settles, on the tick thread (a staging's quiet pump included).</summary>
    internal static void OnReceipt(CostReceipt receipt)
    {
        if (Ops.TryGetValue(receipt.RequestId, out var op)) Settle(op, receipt);
    }

    private static void Settle(Op op, CostReceipt receipt, bool remember = true)
    {
        if (CrashBeforeApply && receipt is { Committed: true, Uncertain: false }) return;
        Ops.Remove(op.Id);
        var store = SavesRuntime.Store.Instances;
        // the world's data was closed or loaded again since the intent went on (Detached): the records of now are another
        // world's (a reload's record ids are the save's), whose state has not this cost; and its load decided the intent
        var current = op.World == _world;
        if (!current) op.LostWhy ??= "the world's data was closed or loaded again before the cost settled";
        var at = current ? store.ValuesOfRecord(op.RecordId) : null;
        var key = Key(op.Id);
        PaidChangeResult r;
        var made = Make(op);
        if (receipt is { Committed: true, Uncertain: false })
        {
            if (at is not { } a || op.LostWhy is not null)
                r = made with
                {
                    State = PaidChangeState.PaidNotApplied, Cost = receipt,
                    Reason = $"the cost was taken but the item's data is gone: {op.LostWhy ?? "no item or record carries it now"}",
                };
            else
            {
                var touchedVisuals = false;
                foreach (var (mod, k, json, carried) in op.Changes)
                {
                    InstanceStore.PutJson(a.Values, mod, k, json, carried);
                    if (mod == InstanceStore.VisualsOwner) touchedVisuals = true;
                }
                if (touchedVisuals) store.BumpVisualsVersion();
                InstanceStore.PutJson(a.Values, InstanceStore.PaidOwner, key, null);
                // carried values changed on a record the character left with: past the snapshot the player took along
                if (a.Live is null && op.Changes.Any(c => c.Carried)) ChangedHere(store, op.RecordId, op.Id);
                if (a.Live is { } l)
                {
                    if (Events.HasSubscribers<InstanceDataChangedEvent>())
                        foreach (var (mod, k, json, _) in op.Changes) Waiting.Add(new InstanceDataChangedEvent(l.Ref, mod, k, removed: json is null));
                    store.DropIfEmpty(l);
                    made = made with { Target = l.Ref };
                }
                r = made with { State = PaidChangeState.Applied, Cost = receipt };
            }
        }
        else
        {
            if (at is { } a)
            {
                InstanceStore.PutJson(a.Values, InstanceStore.PaidOwner, key, null);
                if (a.Live is { } l) store.DropIfEmpty(l);
            }
            r = receipt.Uncertain
                ? made with { State = PaidChangeState.Uncertain, Cost = receipt, Reason = $"whether the cost was taken is not known: {receipt.Reason}; nothing changed" }
                : made with
                {
                    State = PaidChangeState.Refused, Cost = receipt,
                    Refusal = receipt.Refusal is CostRefusal.RequestConflict or CostRefusal.RequestClosed ? PaidChangeRefusal.RequestConflict : PaidChangeRefusal.Cost,
                    Reason = $"the cost was refused ({receipt.Refusal}): {receipt.Reason}",
                };
        }
        if (remember && current) Remember(op.Id, r, op.Fingerprint, op.World, restored: false);
        if (!_staging) Flush();
        if (!op.Retired) op.Tcs.TrySetResult(r);
    }

    private static PaidChangeResult Make(Op op) =>
        new(op.Id, PaidChangeState.Pending, op.Target, op.Item, op.Mod, op.Changes.Select(c => $"{c.Mod}:{c.Key}").ToList());

    private static void Retire(ModContext mod)
    {
        foreach (var op in Ops.Values)
            if (ReferenceEquals(op.Context, mod))
                op.Retired = true;
        Watched.Remove(mod);
    }

    private static void Remember(Guid id, PaidChangeResult r, string fp, int world, bool restored)
    {
        if (!Results.ContainsKey(id)) ResultOrder.Enqueue(id);
        Results[id] = new Done(r, fp, world, restored);
        while (ResultOrder.Count > ResultsKept) Results.Remove(ResultOrder.Dequeue());
    }

    /// <summary>Posts what waited: changes a staging applied, and the decisions of a load. Tick thread, outside a staging.</summary>
    internal static void Flush()
    {
        if (_staging || Waiting.Count == 0) return;
        var now = Waiting.ToList();
        Waiting.Clear();
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's own: each handler runs as its mod
        try
        {
            foreach (var e in now) Events.Post(e);
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    // ---------------------------------------------------------------------------------------- the world's save ----

    /// <summary>Kiln.Saves' module start: ItemCosts tells this file its receipts, opens the world's data before a request id
    /// is looked up, and waits while that data is not read.</summary>
    internal static void Wire()
    {
        ItemCosts.Runtime.Observer = OnReceipt;
        ItemCosts.Gives.Characters = new ItemGives();  // ItemCosts.Give's numbers travel with the character
        ItemCosts.Runtime.Released = Flush;
        ItemCosts.Durable.Open = () =>
        {
            if (SavesRuntime.Ensure()) SavesRuntime.Store.EnsureOpen();
        };
        ItemCosts.Durable.Waiting = () => SavesRuntime.Ensure() && SavesRuntime.Store.LoadDeferred;
    }

    /// <summary>A staging (Store.Stage, before any bundle or item record is captured): receipts that settled are taken in and
    /// their changes made (events wait for the tick), then the receipts and the outcomes go in the bundle.</summary>
    internal static void Stage(WorldStore store, bool settled)
    {
        string? receipts;
        _staging = true;
        try
        {
            receipts = ItemCosts.Durable.Stage(settled);
        }
        catch (Exception e)
        {
            receipts = null;
            SavesRuntime.Log(LogLevel.Error, $"Kiln.Saves: the item costs' receipts could not be staged ({e.Message}); this generation has none");
        }
        finally
        {
            _staging = false;
        }
        var results = new JsonArray();
        foreach (var id in ResultOrder)
            if (Results.TryGetValue(id, out var d) && (d.Restored || d.World == _world))
                results.Add(Write(d));
        if (receipts is null && results.Count == 0 && store.FindBundle(Scope) is null) return;
        var b = store.GetBundleRaw(Scope, "kiln:item_costs");
        Put(b, ReceiptsKey, receipts);
        Put(b, ResultsKey, results.Count == 0 ? null : new JsonObject { ["format"] = Format, ["results"] = results }.ToJsonString());
    }

    private static void Put(WorldStore.Bundle b, string key, string? json)
    {
        if (json is null) b.Keys.Remove(key);
        else b.Keys[key] = new WorldStore.Slot { Json = json };
    }

    private static JsonObject Write(Done d) => new()
    {
        ["request"] = d.Result.RequestId.ToString(),
        ["state"] = (int)d.Result.State,
        ["refusal"] = (int)d.Result.Refusal,
        ["reason"] = d.Result.Reason,
        ["mod"] = d.Result.Mod,
        ["item"] = d.Result.Item.Value,
        ["keys"] = new JsonArray(d.Result.Keys.Select(k => (JsonNode?)k).ToArray()),
        ["fp"] = d.Fingerprint,
    };

    /// <summary>A generation was loaded (Store.Load, after every bundle is read; also with no data): the receipts come back,
    /// the outcomes, and every intent left in an item's record is decided.</summary>
    internal static void Loaded(WorldStore store)
    {
        var exact = store.Match is DataMatch.Exact or DataMatch.Staged;
        var b = store.FindBundle(Scope);
        ItemCosts.Durable.Restore(b?.Keys.GetValueOrDefault(ReceiptsKey)?.Json, exact);
        RecoveredIds.Clear();
        if (b?.Keys.GetValueOrDefault(ResultsKey)?.Json is { } json) RestoreResults(json);
        var decided = 0;
        foreach (var h in store.Instances.Holders)
            foreach (var r in h.Records)
                decided += Recover(store.Instances, r.Values, exact, h.Key.Kind == HolderKind.Player ? h.Key.Character : CharacterKey.None);
        if (decided > 0)
            SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: {decided} paid change(s) running at the save decided: " +
                                            string.Join(", ", RecoveredIds.Select(id => Results.GetValueOrDefault(id)?.Result.State.ToString() ?? "?")));
    }

    private static void RestoreResults(string json)
    {
        try
        {
            var doc = JsonNode.Parse(json)!.AsObject();
            if (doc["format"]?.GetValue<int>() != Format) throw new JsonException($"format {doc["format"]}, this Kiln reads {Format}");
            foreach (var n in doc["results"] as JsonArray ?? [])
            {
                if (n is not JsonObject o) continue;
                var id = Guid.Parse(o["request"]!.GetValue<string>());
                var r = new PaidChangeResult(id, (PaidChangeState)o["state"]!.GetValue<int>(), ItemInstanceRef.None, new ItemId(o["item"]!.GetValue<uint>()),
                    o["mod"]!.GetValue<string>(), (o["keys"] as JsonArray ?? []).Select(k => k!.GetValue<string>()).ToList())
                {
                    Refusal = (PaidChangeRefusal)(o["refusal"]?.GetValue<int>() ?? 0),
                    Reason = o["reason"]?.GetValue<string>(),
                    Cost = ItemCosts.Durable.Lookup(id)?.Receipt,
                };
                Remember(id, r, o["fp"]?.GetValue<string>() ?? "", _world, restored: true);
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or NullReferenceException)
        {
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: the world's saved paid change outcomes do not read ({e.Message}); their receipts still answer");
        }
    }

    // one record's intents: decided from what the save proves; returns how many were decided now
    private static int Recover(InstanceStore instances, InstanceValues values, bool exact, CharacterKey character)
    {
        if (!values.ByMod.TryGetValue(InstanceStore.PaidOwner, out var intents)) return 0;
        var n = 0;
        foreach (var (key, slot) in intents.ToList())
        {
            if (!Guid.TryParseExact(key, "N", out var id) || slot.Json is null)
            {
                InstanceStore.PutJson(values, InstanceStore.PaidOwner, key, null);
                continue;
            }
            JsonObject intent;
            List<(string Mod, string Key, string? Json, bool Carried)> changes;
            PaidChangeResult made;
            string fp;
            try
            {
                intent = JsonNode.Parse(slot.Json) as JsonObject ?? throw new JsonException("the intent is no JSON object");
                if (intent["state"]?.GetValue<string>() == "recovered") continue;  // decided at an earlier load; its item not back yet
                // an intent without scopes (before 1.0.0) changes World values
                changes = (intent["changes"] as JsonArray ?? []).OfType<JsonObject>()
                    .Select(c => (Mod: c["mod"]!.GetValue<string>(), Key: c["key"]!.GetValue<string>(), Json: c["json"]?.GetValue<string>(),
                        Carried: c["carried"]?.GetValue<bool>() == true)).ToList();
                made = new PaidChangeResult(id, PaidChangeState.Pending, ItemInstanceRef.None, new ItemId(intent["item"]?.GetValue<uint>() ?? 0),
                    intent["mod"]?.GetValue<string>() ?? "", changes.Select(c => $"{c.Mod}:{c.Key}").ToList());
                fp = intent["fp"]?.GetValue<string>() ?? "";
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or NullReferenceException)
            {
                // a value this Kiln cannot read (a later Kiln's, or damaged): nothing is made of it, and the load goes on
                InstanceStore.PutJson(values, InstanceStore.PaidOwner, key, null);
                if (Results.TryGetValue(id, out var known) && known.Result.State != PaidChangeState.Pending) continue;  // decided before
                var u = new PaidChangeResult(id, PaidChangeState.Uncertain, ItemInstanceRef.None, ItemId.None, "", [])
                {
                    Cost = ItemCosts.Durable.Lookup(id)?.Receipt,
                    Reason = $"its intent on the item's record does not read ({e.Message}): whether the cost was taken is not known; nothing changed",
                };
                SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: paid change {id}: {u.Reason}");
                Remember(id, u, "", _world, restored: true);
                RecoveredIds.Add(id);
                Waiting.Add(new PaidChangeRecoveredEvent(u));
                n++;
                continue;
            }
            if (Results.TryGetValue(id, out var decided) && decided.Result.State != PaidChangeState.Pending)
            {
                // a copy of an intent whose change was decided and said so before this save (a removed item's values that
                // Build history carried back, a second record with the same intent): it is never decided again
                InstanceStore.PutJson(values, InstanceStore.PaidOwner, key, null);
                continue;
            }
            var saved = ItemCosts.Durable.Lookup(id);
            PaidChangeResult r;
            var roll = false;
            if (saved is null)
                r = made with { State = PaidChangeState.Uncertain, Reason = "the world's save has no receipt of its cost: whether it was taken is not known; nothing changed" };
            else if (saved.Receipt is { Committed: true, Uncertain: false })
            {
                // only a receipt this load brought back speaks for its save: one this process holds itself (the world loaded
                // again in this process) is of the world that ran on after the save, not of the one that came back
                roll = saved.Restored && !saved.Player && saved.Exact;
                r = roll
                    ? made with { State = PaidChangeState.Recovered, Cost = saved.Receipt }
                    : made with
                    {
                        State = PaidChangeState.Uncertain, Cost = saved.Receipt,
                        Reason = !saved.Restored
                            ? "the world was loaded again in this process: the cost was taken in the world that ran before the load, which its save does not show; nothing changed"
                            : saved.Player
                            ? "the cost was paid from a player's inventory before the restart: the character that comes back may not carry the debit; nothing changed"
                            : "the world's data is older than its world file: whether the debit is in the world that came back is not known; nothing changed",
                    };
            }
            else if (saved.Receipt.Uncertain)
                r = made with { State = PaidChangeState.Uncertain, Cost = saved.Receipt, Reason = $"whether the cost was taken is not known: {saved.Receipt.Reason}; nothing changed" };
            else
                r = made with
                {
                    State = PaidChangeState.Refused, Cost = saved.Receipt, Refusal = PaidChangeRefusal.Cost,
                    Reason = $"the cost was refused ({saved.Receipt.Refusal}): {saved.Receipt.Reason}",
                };
            if (roll)
            {
                var touchedVisuals = false;
                foreach (var (mod, k, json, carried) in changes)
                {
                    InstanceStore.PutJson(values, mod, k, json, carried);
                    if (mod == InstanceStore.VisualsOwner) touchedVisuals = true;
                }
                if (touchedVisuals) instances.BumpVisualsVersion();
                if (!character.IsNone && changes.Any(c => c.Carried))
                    SavesRuntime.Store.Carried.ChangedHere(character, $"paid change {id} recovered at the load");
                intent["state"] = "recovered";
                slot.Json = intent.ToJsonString();
            }
            else InstanceStore.PutJson(values, InstanceStore.PaidOwner, key, null);
            Remember(id, r, fp, _world, restored: true);
            RecoveredIds.Add(id);
            Waiting.Add(new PaidChangeRecoveredEvent(r));
            n++;
        }
        return n;
    }

    /// <summary>A record's values went onto its item (InstanceStore.Attach): a recovered change's mark goes, its result names
    /// the item; a running change follows the item's new ref.</summary>
    internal static void OnAttached(InstanceValues values, ItemInstanceRef item)
    {
        if (!values.ByMod.TryGetValue(InstanceStore.PaidOwner, out var intents)) return;
        foreach (var key in intents.Keys.ToList())
        {
            if (!Guid.TryParseExact(key, "N", out var id)) continue;
            if (Ops.TryGetValue(id, out var op))
            {
                op.Target = item;
                continue;
            }
            InstanceStore.PutJson(values, InstanceStore.PaidOwner, key, null);
            if (Results.TryGetValue(id, out var d) && d.Result.State == PaidChangeState.Recovered)
                Results[id] = d with { Result = d.Result with { Target = item } };
        }
    }

    /// <summary>A record's or item's values are lost (InstanceStore.Lost): a recovered change is paid but not applied; a
    /// running one will be when its cost commits.</summary>
    internal static void OnLost(InstanceValues values, InstanceLossReason reason, string detail)
    {
        if (!values.ByMod.TryGetValue(InstanceStore.PaidOwner, out var intents)) return;
        foreach (var key in intents.Keys.ToList())
        {
            if (!Guid.TryParseExact(key, "N", out var id)) continue;
            var why = $"the item's data was lost ({reason}): {detail}";
            if (Ops.TryGetValue(id, out var op))
            {
                op.LostWhy = why;
                continue;
            }
            InstanceStore.PutJson(values, InstanceStore.PaidOwner, key, null);
            if (!Results.TryGetValue(id, out var d) || d.Result.State != PaidChangeState.Recovered) continue;
            var r = d.Result with { State = PaidChangeState.PaidNotApplied, Reason = $"the cost was taken before the restart, but {why}" };
            Results[id] = d with { Result = r };
            Waiting.Add(new PaidChangeRecoveredEvent(r));
        }
    }

    /// <summary>The world's data goes (Store.DetachAll: a close, or the start of a load): the receipts and outcomes of this
    /// world go with it. A change still running settles later as PaidNotApplied or Refused (its record is gone).</summary>
    internal static void Detached()
    {
        Flush();
        Waiting.Clear();
        ItemCosts.Durable.Forget();
        Results.Clear();
        ResultOrder.Clear();
        RecoveredIds.Clear();
        _world++;
    }

    /// <summary>Tests: a new process (nothing of this one's memory stays).</summary>
    internal static void ResetForTests()
    {
        Ops.Clear();
        Results.Clear();
        ResultOrder.Clear();
        RecoveredIds.Clear();
        Waiting.Clear();
        Watched.Clear();
        CrashBeforeApply = false;
        _staging = false;
    }

    // ------------------------------------------------------------------------------------------------ helpers ----

    private static string Key(Guid id) => id.ToString("N");

    private static string Intent(Op op, ItemSelection cost, int amount, bool allowBreak) => new JsonObject
    {
        ["state"] = "pending",
        ["mod"] = op.Mod,
        ["item"] = op.Item.Value,
        ["fp"] = op.Fingerprint,
        ["cost"] = new JsonObject
        {
            ["kind"] = cost.IsStack ? "take" : "wear", ["item"] = cost.ExpectedItem.Value, ["amount"] = amount, ["allowBreak"] = allowBreak,
        },
        ["changes"] = new JsonArray(op.Changes.Select(c => (JsonNode?)Change(c)).ToArray()),
    }.ToJsonString();

    // one change of the intent: its scope is said only for a Carried key (an intent without it changes World values)
    private static JsonObject Change((string Mod, string Key, string? Json, bool Carried) c)
    {
        var o = new JsonObject { ["mod"] = c.Mod, ["key"] = c.Key, ["json"] = c.Json };
        if (c.Carried) o["carried"] = true;
        return o;
    }

    // a carried value changed on a record whose character is not in game: CarriedStore keeps the next visit's copy from
    // silently replacing it
    private static void ChangedHere(InstanceStore store, string record, Guid id)
    {
        if (store.CharacterOfRecord(record) is { IsNone: false } character)
            SavesRuntime.Store.Carried.ChangedHere(character, $"paid change {id} settled after the character left");
    }

    // what the call asks, in words that mean the same in any session (no entity ids); a carried change's scope is part of it
    // (a World change's text is as before 1.0.0)
    private static string Fingerprint(bool stack, ItemId item, int amount, bool allowBreak, List<(string Mod, string Key, string? Json, bool Carried)> changes)
    {
        var sb = new StringBuilder();
        sb.Append(stack ? "take" : "wear").Append('|').Append(item.Value).Append('|').Append(amount).Append('|').Append(allowBreak ? 1 : 0);
        foreach (var (mod, key, json, carried) in changes)
            sb.Append('\n').Append(mod).Append('\0').Append(key).Append('\0').Append(json ?? "\u0001remove").Append(carried ? "\0carried" : "");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..32];
    }
}
