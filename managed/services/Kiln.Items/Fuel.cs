// SPDX-License-Identifier: MIT
// Water in containers: kiln.items v2's fuel functions (native/core/abi/services/kiln_items.h, "water").
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

public static unsafe partial class Items
{
    /// <summary>
    /// Water in containers: watering cans, water pouches, the water pump, barrels and wells. The game calls it Fuel; it
    /// counts 64 units per charge by default (a stock can of 100 charges holds 6,400 units).
    /// </summary>
    /// <remarks>
    /// Writes run inside kiln.items' program in the next sim step, through the game's tracked write, so players see the
    /// new amount and the next save keeps it, as after the game's own fill or pour. A task completes on the tick thread
    /// one or two steps later. Call everything on the tick thread.
    /// </remarks>
    public static class Fuel
    {
        /// <summary>Stock units per charge. Use <see cref="ReadUnitsPerCharge"/> when boot patches can change the table.</summary>
        public const int UnitsPerCharge = 64;

        /// <summary>Read the current balancing table's water units per charge after boot. Returns null when no
        /// unique readable value is available. Since 0.2.0-dev.33.7.</summary>
        [TickThreadOnly]
        public static uint? ReadUnitsPerCharge()
        {
            Services.RequireTickThread("Items.Fuel.ReadUnitsPerCharge");
            if (!ReflectedResources.Available) return null;
            try
            {
                var tables = ReflectedResources.All("keen::BalancingTable").Take(2).ToArray();
                if (tables.Length != 1) return null;
                var value = tables[0].Get<uint>("waterChargeAmount");
                return value == 0 ? null : value;
            }
            catch (Exception e) when (e is ArgumentException or InvalidDataException or KeyNotFoundException
                or InvalidOperationException or NotSupportedException or OverflowException or InvalidCastException)
            { return null; }
        }

        /// <summary>True when the native service has the water functions and they resolved on this game build
        /// (capability <c>items.fuel</c>), and its program is not off (read live: it can break in a session).</summary>
        public static bool Available => Can(Caps.Fuel) && Status() is { Program: not (0 or 4) };

        /// <summary>The water <paramref name="container"/> holds (an item entity, a barrel, a well), or null when it
        /// holds none.</summary>
        [RequiresCapability(Caps.Fuel)]
        [TickThreadOnly]
        public static FuelLevel? Read(EntityId container)
        {
            Services.RequireTickThread("Items.Fuel.Read");
            var t = RequireV2("Items.Fuel.Read");
            int cur = 0, max = 0;
            var rc = t->FuelRead(container.Value, &cur, &max);
            return rc switch
            {
                ItemsNative.Ok => new FuelLevel(cur, max),
                ItemsNative.NotFound => null,
                _ => throw Failure("Items.Fuel.Read", rc),
            };
        }

        /// <summary>Sets <paramref name="container"/>'s water to <paramref name="units"/> (clamped to 0..max).</summary>
        [RequiresCapability(Caps.Fuel)]
        [TickThreadOnly]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        public static Task<FuelResult> Set(EntityId container, int units, bool dryRun = false) =>
            ModContext.TryCallerOrRetired("Items.Fuel.Set", System.Reflection.Assembly.GetCallingAssembly(), out var mod)
                ? Submit(mod, "Items.Fuel.Set", container, ItemsNative.FuelSet, units, ItemId.None, dryRun)
                : LateResult(container, ItemId.None);

        /// <summary>Adds <paramref name="units"/> (negative: takes) to <paramref name="container"/>'s water.</summary>
        [RequiresCapability(Caps.Fuel)]
        [TickThreadOnly]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        public static Task<FuelResult> Add(EntityId container, int units, bool dryRun = false) =>
            ModContext.TryCallerOrRetired("Items.Fuel.Add", System.Reflection.Assembly.GetCallingAssembly(), out var mod)
                ? Submit(mod, "Items.Fuel.Add", container, ItemsNative.FuelAdd, units, ItemId.None, dryRun)
                : LateResult(container, ItemId.None);

        /// <summary>Fills <paramref name="container"/> to its max.</summary>
        [RequiresCapability(Caps.Fuel)]
        [TickThreadOnly]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        public static Task<FuelResult> Fill(EntityId container, bool dryRun = false) =>
            ModContext.TryCallerOrRetired("Items.Fuel.Fill", System.Reflection.Assembly.GetCallingAssembly(), out var mod)
                ? Submit(mod, "Items.Fuel.Fill", container, ItemsNative.FuelFill, 0, ItemId.None, dryRun)
                : LateResult(container, ItemId.None);

        /// <summary>Fills every water container in <paramref name="holder"/>'s inventories (a player's backpack, action
        /// bars and equipment, a chest), only those of <paramref name="item"/> when given.</summary>
        [RequiresCapability(Caps.Fuel)]
        [TickThreadOnly]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        public static Task<FuelResult> FillAll(EntityId holder, ItemId item = default, bool dryRun = false) =>
            ModContext.TryCallerOrRetired("Items.Fuel.FillAll", System.Reflection.Assembly.GetCallingAssembly(), out var mod)
                ? Submit(mod, "Items.Fuel.FillAll", holder, ItemsNative.FuelFill | ItemsNative.FuelInventories, 0, item, dryRun)
                : LateResult(holder, item);

        /// <summary>Sets every water container in <paramref name="holder"/>'s inventories to <paramref name="units"/>
        /// (each clamped to its max), only those of <paramref name="item"/> when given.</summary>
        [RequiresCapability(Caps.Fuel)]
        [TickThreadOnly]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        public static Task<FuelResult> SetAll(EntityId holder, int units, ItemId item = default, bool dryRun = false) =>
            ModContext.TryCallerOrRetired("Items.Fuel.SetAll", System.Reflection.Assembly.GetCallingAssembly(), out var mod)
                ? Submit(mod, "Items.Fuel.SetAll", holder, ItemsNative.FuelSet | ItemsNative.FuelInventories, units, item, dryRun)
                : LateResult(holder, item);

        /// <summary>Fills every water container of the given items in <paramref name="holder"/>'s inventories, one
        /// request per item (an empty list: every container). The result adds up the requests.</summary>
        [RequiresCapability(Caps.Fuel)]
        [TickThreadOnly]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        public static Task<FuelResult> FillAll(EntityId holder, IEnumerable<ItemId> items, bool dryRun = false) =>
            ModContext.TryCallerOrRetired("Items.Fuel.FillAll", System.Reflection.Assembly.GetCallingAssembly(), out var mod)
                ? FuelSequence.FillEach(mod, holder, items.Distinct().ToList(), dryRun)
                : LateResult(holder, ItemId.None);

        // FillAll's request for one item, for a caller already named. `first`: made in the mod's own call, which FillAll has
        // looked at; the others follow an await, and a mod that unloaded in between fills no more.
        internal static Task<FuelResult> FillFor(ModContext? mod, EntityId holder, ItemId item, bool dryRun, bool first) =>
            !first && mod is not null && ModContext.LateCall("Items.Fuel.FillAll", mod)
                ? LateResult(holder, item)
                : Submit(mod, "Items.Fuel.FillAll", holder, ItemsNative.FuelFill | ItemsNative.FuelInventories, 0, item, dryRun);

        /// <summary>
        /// A refill policy: every sim step, after the game's own fill and pour, the containers get water back as
        /// <paramref name="policy"/> says (full, or a rate up to a level), until the returned handle is disposed (or the
        /// calling mod unloads, or the server world closes). <paramref name="inventories"/> true: every container in
        /// <paramref name="entity"/>'s inventories (only <paramref name="item"/> when given); false:
        /// <paramref name="entity"/> itself (an item entity, a barrel, a well).
        /// </summary>
        /// <remarks>It does not end when the entity goes away. A player's entity id is reused by the next player who
        /// joins, so dispose it when the player leaves (Kiln.Rules' <c>Water</c> rule does that for you).</remarks>
        [RequiresCapability(Caps.Fuel)]
        [TickThreadOnly]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        public static FuelKeep Refill(EntityId entity, FuelRefill policy, ItemId item = default, bool inventories = true) =>
            ModContext.TryCallerOrRetired("Items.Fuel.Refill", System.Reflection.Assembly.GetCallingAssembly(), out var mod)
                ? RefillAs(mod, "Items.Fuel.Refill", entity, policy, item, inventories)
                : new FuelKeep(entity, item, inventories, policy ?? FuelRefill.Full);  // late: a policy that never was set

        private static FuelKeep RefillAs(ModContext? mod, string api, EntityId entity, FuelRefill policy, ItemId item, bool inventories)
        {
            ArgumentNullException.ThrowIfNull(policy);
            Services.RequireTickThread("Items.Fuel.Refill");
            var t = RequireV2("Items.Fuel.Refill");
            if (entity.IsNone) throw new ArgumentException("no entity", nameof(entity));
            var r = new ItemsNative.FuelRequest
            {
                Size = (uint)sizeof(ItemsNative.FuelRequest), Entity = entity.Value, Item = item.Value, Limit = policy.Limit,
                Flags = (policy.IsFull ? ItemsNative.FuelFill : ItemsNative.FuelAdd) | (inventories ? ItemsNative.FuelInventories : 0),
                Units = policy.IsFull ? 0 : (int)Math.Clamp(Math.Ceiling(policy.UnitsPerSecond), 1, 1_000_000_000),
            };
            var keep = new FuelKeep(entity, item, inventories, policy);
            if (mod is not null && ModContext.LateCall(api, mod)) return keep;
            long key;
            lock (Gate)
            {
                key = ++_next;
                Keeps[key] = keep;
            }
            ulong handle = 0;
            var rc = t->FuelKeep(mod?.Owner ?? 0, &r, &OnRefill, (void*)key, &handle);
            if (rc != ItemsNative.Ok)
            {
                lock (Gate) Keeps.Remove(key);
                throw rc == ItemsNative.Unavailable
                    ? new NotSupportedException("Items.Fuel.Refill: " + (Status()?.Detail ?? "kiln.items is not loaded") + " (or 256 refills are active)")
                    : Failure("Items.Fuel.Refill", rc);
            }
            keep.Attach(handle, key);
            // a tracked write of a container this refill covers is written over every step: kiln.world asks who did it
            ComponentKeepers.Add(FuelKeepers.Keeper);
            keep.Origin = mod?.Info.Id ?? "kiln";
            if (mod != null)
            {
                Action retire = keep.Dispose;
                if (mod.TryOnRetiring(retire)) keep.Detach = () => mod.Retiring -= retire;
                else keep.Dispose();  // it unloaded meanwhile
            }
            return keep;
        }

        /// <summary>Keeps water containers full (<see cref="Refill"/> with <see cref="FuelRefill.Full"/>).</summary>
        [RequiresCapability(Caps.Fuel)]
        [TickThreadOnly]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        public static FuelKeep KeepFull(EntityId entity, ItemId item = default, bool inventories = true) =>
            ModContext.TryCallerOrRetired("Items.Fuel.KeepFull", System.Reflection.Assembly.GetCallingAssembly(), out var mod)
                ? RefillAs(mod, "Items.Fuel.KeepFull", entity, FuelRefill.Full, item, inventories)
                : new FuelKeep(entity, item, inventories, FuelRefill.Full);

        internal static void Forget(long key)
        {
            lock (Gate) Keeps.Remove(key);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void OnRefill(ulong handle, ItemsNative.FuelChange* c, uint count, void* user)
        {
            try
            {
                FuelKeep? keep;
                lock (Gate) Keeps.TryGetValue((long)user, out keep);
                if (keep is null || count == 0) return;
                var changes = new FuelChange[count];
                for (var i = 0; i < count; i++)
                    changes[i] = new FuelChange(new EntityId(c[i].Container), new ItemId(c[i].Item), new SlotId(c[i].Slot),
                        c[i].Before, c[i].After, c[i].Max);
                keep.Raise(changes);
            }
            catch
            {
                // never let an exception cross into native code
            }
        }

        internal static void End(ulong handle)
        {
            var t = V2;
            if (t != null && handle != 0) t->FuelKeepEnd(handle);
        }

        // ---------------------------------------------------------------------------------------- plumbing ------

        private static readonly object Gate = new();
        private static readonly Dictionary<long, FuelKeep> Keeps = new();
        private static readonly Dictionary<long, (TaskCompletionSource<FuelResult> Tcs, ModContext? Mod, ulong Ticket)> InFlight = new();
        private static readonly HashSet<ModContext> Watched = new();
        private static long _next;

        private static Task<FuelResult> LateResult(EntityId entity, ItemId item) =>
            Task.FromResult(FuelResult.Fail(ItemsStatus.Unavailable, entity, item, Items.Unloaded));

        // `mod`: who the task is for. The public members refuse a late call before this. The retired instance's own write acts,
        // as in 0.2.0-dev.33.23 and as its gives do (1.0 late calls): Kiln's revoke does not redo the water a mod puts back as
        // it unloads.
        private static Task<FuelResult> Submit(ModContext? mod, string api, EntityId entity, uint flags, int units, ItemId item, bool dryRun,
            int limit = 0)
        {
            Services.RequireTickThread("Items.Fuel");
            var t = RequireV2("Items.Fuel");
            if (entity.IsNone) return Task.FromResult(FuelResult.Fail(ItemsStatus.Invalid, entity, item, "no entity"));
            var r = new ItemsNative.FuelRequest
            {
                Size = (uint)sizeof(ItemsNative.FuelRequest), Entity = entity.Value, Item = item.Value, Units = units,
                Flags = flags | (dryRun ? ItemsNative.FuelDryRun : 0), Limit = limit,
            };
            var tcs = new TaskCompletionSource<FuelResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            long key;
            lock (Gate)
            {
                // never add first: the cleanup of a gone mod never runs, so the set would keep it
                if (mod != null && !Watched.Contains(mod) && mod.TryOnRetiring(() => Retire(mod))) Watched.Add(mod);
                key = ++_next;
                InFlight[key] = (tcs, mod, 0);
            }
            ulong ticket = 0;
            var rc = t->Fuel(Services.CallerOwner, &r, &OnDone, (void*)key, &ticket);
            if (rc != ItemsNative.Ok)
            {
                lock (Gate) InFlight.Remove(key);
                return Task.FromResult(FuelResult.Fail(rc == ItemsNative.InvalidArgument ? ItemsStatus.Invalid : ItemsStatus.Unavailable,
                    entity, item, rc == ItemsNative.InvalidArgument ? "refused: bad arguments"
                        : "water writes are not available: " + (Status()?.Detail ?? "kiln.items is not loaded")));
            }
            lock (Gate)
            {
                if (InFlight.TryGetValue(key, out var p)) InFlight[key] = (p.Tcs, p.Mod, ticket);
            }
            return tcs.Task;
        }

        private static void Retire(ModContext mod)
        {
            List<ulong> tickets = new();
            lock (Gate)
            {
                Watched.Remove(mod);
                foreach (var (k, p) in InFlight.Where(kv => kv.Value.Mod == mod).ToList())
                {
                    InFlight.Remove(k);
                    if (p.Ticket != 0) tickets.Add(p.Ticket);
                }
            }
            var t = V2;
            if (t != null) foreach (var tk in tickets) t->V1.Cancel(tk);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void OnDone(ItemsNative.FuelResult* r, void* user)
        {
            try
            {
                (TaskCompletionSource<FuelResult> Tcs, ModContext? Mod, ulong Ticket) p;
                lock (Gate)
                {
                    if (!InFlight.Remove((long)user, out p)) return;
                }
                var changes = new FuelChange[Math.Min(r->ChangeCount, 16u)];
                var c = (ItemsNative.FuelChange*)r->Changes;
                for (var i = 0; i < changes.Length; i++)
                    changes[i] = new FuelChange(new EntityId(c[i].Container), new ItemId(c[i].Item), new SlotId(c[i].Slot),
                        c[i].Before, c[i].After, c[i].Max);
                var status = Enum.IsDefined(typeof(ItemsStatus), r->Status) ? (ItemsStatus)r->Status : ItemsStatus.Refused;
                p.Tcs.TrySetResult(new FuelResult(status, new EntityId(r->Entity), new ItemId(r->Item), (int)r->Matched,
                    (int)r->Changed, changes, ItemsNative.Text(r->Message, 160), (int)r->Steps,
                    (r->Flags & ItemsNative.FuelDryRun) != 0));
            }
            catch
            {
                // never let an exception cross into native code
            }
        }
    }

    private static ItemsNative.TableV2* _v2;

    // The v2 table, or null when the native service is v1 (an older runtime).
    private static ItemsNative.TableV2* V2
    {
        get
        {
            if (_v2 != null) return _v2;
            var t = T;
            if (t == null || t->Header.Size < (uint)sizeof(ItemsNative.TableV2)) return null;
            return _v2 = (ItemsNative.TableV2*)t;
        }
    }

    private static ItemsNative.TableV2* RequireV2(string api)
    {
        var t = V2;
        if (t == null)
            throw T == null
                ? ServiceCaps.Unavailable(Caps.Service, "kiln.items is unavailable")
                : ServiceCaps.Unavailable(Caps.Fuel, $"{api}: this Kiln runtime's kiln.items has no water functions (update Kiln)");
        return t;
    }
}

/// <summary>The water a container holds, in units (64 per stock charge).</summary>
/// <param name="Units">The water the container holds now, in units.</param>
/// <param name="Max">The most it can hold, in units.</param>
public readonly record struct FuelLevel(int Units, int Max)
{
    /// <summary><see cref="Units"/> in stock charges (64 units each).</summary>
    public double Charges => Units / (double)Items.Fuel.UnitsPerCharge;
    /// <summary><see cref="Max"/> in stock charges (64 units each).</summary>
    public double MaxCharges => Max / (double)Items.Fuel.UnitsPerCharge;
    /// <summary>True when the container holds its maximum.</summary>
    public bool IsFull => Units >= Max;
    /// <summary>Units and charges, held and maximum, for logs.</summary>
    public override string ToString() => $"{Units}/{Max} ({Charges:0.#}/{MaxCharges:0.#} charges)";
}

/// <summary>One container a water write changed.</summary>
/// <param name="Container">The item entity, or the placed container.</param>
/// <param name="Item">Its item (none for a placed container).</param>
/// <param name="Slot">Where it sits (none for a placed container).</param>
/// <param name="Before">Units before the write.</param>
/// <param name="After">Units after it (a dry run: what they would be).</param>
/// <param name="Max">The container's max, in units.</param>
public readonly record struct FuelChange(EntityId Container, ItemId Item, SlotId Slot, int Before, int After, int Max);

/// <summary>What a water write did. <see cref="Status"/> is <see cref="ItemsStatus.Done"/> also when nothing needed a
/// change (<see cref="Changed"/> 0); <see cref="ItemsStatus.SlotChanged"/> when the entity holds no water;
/// <see cref="ItemsStatus.NoInventory"/> when a holder has no inventory.</summary>
/// <param name="Status">How it ended; see the type's summary.</param>
/// <param name="Entity">The entity the write was for: a holder or the container itself.</param>
/// <param name="Item">The item it was limited to; none when it was not limited.</param>
/// <param name="Matched">How many containers it found.</param>
/// <param name="Changed">How many of them it changed.</param>
/// <param name="Changes">The containers it changed: before, after and maximum (only the first 16).</param>
/// <param name="Message">Why it failed, in words; empty when there is nothing to add.</param>
/// <param name="Steps">How many sim steps passed between the request and the write.</param>
/// <param name="DryRun">True when nothing was written: the result says what would change.</param>
public sealed record FuelResult(ItemsStatus Status, EntityId Entity, ItemId Item, int Matched, int Changed,
    IReadOnlyList<FuelChange> Changes, string Message, int Steps, bool DryRun) : IKilnResult
{
    /// <summary>True when <see cref="Status"/> is <see cref="ItemsStatus.Done"/>, also when nothing needed a
    /// change.</summary>
    public bool Ok => Status == ItemsStatus.Done;

    // IKilnResult's reason is null when the change was made; the record's Message says why otherwise (since 0.2.0-dev.27)
    string? IKilnResult.Reason => Ok ? null : Message;

    internal static FuelResult Fail(ItemsStatus s, EntityId e, ItemId item, string why) =>
        new(s, e, item, 0, 0, Array.Empty<FuelChange>(), why, 0, false);

    /// <summary>The status and how many containers changed, for logs.</summary>
    public override string ToString() =>
        $"{Status}: {Changed} of {Matched} container(s) changed{(DryRun ? " (dry run)" : "")}{(Message.Length > 0 ? ": " + Message : "")}";
}

/// <summary>How a refill policy gives water back (<see cref="Items.Fuel.Refill"/>).</summary>
public sealed record FuelRefill
{
    /// <summary>Units per second of game time; <see cref="double.PositiveInfinity"/> keeps the containers full.</summary>
    public double UnitsPerSecond { get; init; } = double.PositiveInfinity;

    /// <summary>The level kept or refilled to, in units; 0 = each container's max. A container above it is left as it
    /// is.</summary>
    public int Limit { get; init; }

    /// <summary>True when the policy keeps containers full every step (<see cref="UnitsPerSecond"/> is
    /// infinite).</summary>
    public bool IsFull => double.IsPositiveInfinity(UnitsPerSecond);

    /// <summary>Full every step.</summary>
    public static FuelRefill Full { get; } = new();

    /// <summary><paramref name="charges"/> stock charges per second (64 units each).</summary>
    public static FuelRefill ChargesPerSecond(double charges, int limitUnits = 0) =>
        new() { UnitsPerSecond = Math.Max(charges, 0.001) * Items.Fuel.UnitsPerCharge, Limit = Math.Max(limitUnits, 0) };

    /// <summary>The policy and its limit, for logs.</summary>
    public override string ToString() =>
        (IsFull ? "keep full" : $"{UnitsPerSecond / Items.Fuel.UnitsPerCharge:0.##} charges/s") + (Limit > 0 ? $" up to {Limit} units" : "");
}

/// <summary>Water a refill policy gave back (<see cref="Items.Fuel.Refill"/>): posted on the tick thread in the Pre after
/// it happened, at most once per step and policy, with every container it changed since the last one. Not cancelable
/// (it happened). Built only while someone subscribes.</summary>
public sealed class WaterRefilledEvent : KilnEvent
{
    internal WaterRefilledEvent(FuelKeep keep, IReadOnlyList<FuelChange> changes)
    {
        Keep = keep;
        Changes = changes;
    }

    /// <summary>The refill policy that gave the water back.</summary>
    public FuelKeep Keep { get; }

    /// <summary>The holder (or the container itself) the policy is on.</summary>
    public EntityId Entity => Keep.Entity;

    /// <summary>The containers it changed since the last event, with their units before and after.</summary>
    public IReadOnlyList<FuelChange> Changes { get; }

    /// <summary>Units given back, over every container.</summary>
    public long Units => Changes.Sum(c => (long)Math.Max(0, c.After - c.Before));

    /// <summary>Id of the mod that set the policy ("kiln" outside mod code).</summary>
    public string Origin => Keep.Origin;

    /// <summary>The units given back, the entity, the policy and the mod, for logs.</summary>
    public override string ToString() => $"{Units} units back to {Changes.Count} container(s) of {Entity} ({Keep.Policy}) by {Origin}";
}

/// <summary>An active refill policy (<see cref="Items.Fuel.Refill"/>). Dispose it to stop.</summary>
public sealed class FuelKeep : IDisposable
{
    private ulong _handle;
    private long _key;
    private long _units;
    internal Action? Detach;

    internal FuelKeep(EntityId entity, ItemId item, bool inventories, FuelRefill policy)
    {
        Entity = entity;
        Item = item;
        Inventories = inventories;
        Policy = policy;
    }

    internal void Attach(ulong handle, long key)
    {
        _handle = handle;
        _key = key;
        Id = handle;
        Session = Lifecycle.ServerSession;
    }

    /// <summary>kiln.items' number for it (kiln.log's "refill N"), also after it ended.</summary>
    internal ulong Id { get; private set; }

    /// <summary>The server world it was set in (Lifecycle.ServerSession). That world's closing ends it natively
    /// (kiln.items' drop_world) whether or not the handle is disposed: in another session it is no policy of the
    /// running world.</summary>
    internal long Session { get; private set; }

    /// <summary>Set and not disposed, in the server world that runs now.</summary>
    internal bool Current => Active && Session == Lifecycle.ServerSession;

    /// <summary>"kiln.items' water refill 1 (keep full) of the inventories of 1, set by kiln" (WorldWriteResult.WrittenOverBy).</summary>
    internal string Describe(string? itemName = null) =>
        $"kiln.items' water refill {Id} ({Policy}) of {(Inventories ? $"the inventories of {Entity}" : Entity.ToString())}" +
        (Item.IsNone ? "" : $", {itemName ?? $"item 0x{Item.Value:x8}"} only") + $", set by {Origin}";

    /// <summary>The holder or container the policy is on.</summary>
    public EntityId Entity { get; }
    /// <summary>The item the policy is limited to; none for every container.</summary>
    public ItemId Item { get; }
    /// <summary>True when <see cref="Entity"/> is a holder and the policy covers the containers in its inventories;
    /// false when it is the container itself.</summary>
    public bool Inventories { get; }
    /// <summary>How the water is given back.</summary>
    public FuelRefill Policy { get; }
    /// <summary>True until the policy is disposed.</summary>
    public bool Active => Volatile.Read(ref _handle) != 0;

    /// <summary>Id of the mod that set it ("kiln" outside mod code).</summary>
    public string Origin { get; internal set; } = "kiln";

    /// <summary>Units given back so far.</summary>
    public long UnitsAdded => Interlocked.Read(ref _units);

    /// <summary>Raised on the tick thread (Pre) with the containers this policy refilled since the last call.</summary>
    public event Action<IReadOnlyList<FuelChange>>? Refilled;

    internal void Raise(FuelChange[] changes)
    {
        if (!Active) return;
        FuelKeepers.Note(this, changes, Lifecycle.ServerSession, ServiceTick.Step, id => Items.Get(id)?.Name);
        Interlocked.Add(ref _units, changes.Sum(c => (long)Math.Max(0, c.After - c.Before)));
        try
        {
            Refilled?.Invoke(changes);
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Error, $"kiln.items: a Refilled handler of {Origin} threw: {e.Message}");
        }
        if (Events.HasSubscribers<WaterRefilledEvent>()) Events.Post(new WaterRefilledEvent(this, changes));
    }

    /// <summary>Stops the policy. Calling it again does nothing.</summary>
    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h == 0) return;
        Items.Fuel.End(h);
        Items.Fuel.Forget(_key);
        FuelKeepers.Forget(Id);  // its reports name it no more, and hold nothing of it or its handlers
        Detach?.Invoke();
        Detach = null;
    }
}

/// <summary>kiln.world's question about a tracked write of <c>Fuel</c> that did not hold (Kiln.Api's ComponentKeepers):
/// which refill wrote over it? Answered only from what a refill reported changing: a refill writes every container it
/// covers back to its level each step, after the game's programs (native/services/items/items.cpp, run_fuel_jobs;
/// kiln_items is registered before kiln_world_writes, so in the step after a write the refill runs first and the check
/// sees what it left), and reports each container it changed once per Pre (on_refill, <see cref="FuelKeep.Raise"/>). A
/// refill is named only when its report for the container arrived in the same Pre as the write's answer (kiln-items
/// delivers its Pre before kiln-world: the report of the step the write was checked in, never one of the step it was
/// applied in, which came a Pre earlier), starts from exactly the units the write left, left exactly the units the
/// container holds now (what the check found), and the refill was set in the running server world and is not disposed.
/// Otherwise nothing is named: a refill that covers the container but did not write (one capped below the value, one of a
/// world that closed, one whose change came before the write) never is. A report keeps the refill's number and name, not
/// the refill: a disposed refill's reports are dropped and nothing of it or its handlers stays here. Only the policies
/// set through <see cref="Items.Fuel.Refill"/> report here; a native plugin's fuel_keep does not.</summary>
internal static class FuelKeepers
{
    internal static readonly ComponentKeepers.Keeper Keeper = Who;

    /// <summary>Fuel's current units, <c>dataStorage[0]</c>, within the component (docs/re/items.md section 12).</summary>
    internal const int UnitsOffset = 8;

    /// <summary>The newest reports kept per container.</summary>
    private const int PerContainer = 4;

    /// <summary>One change a refill reported: the refill by its number, its name and the server world it was set in.</summary>
    internal readonly record struct Report(ulong Keep, string Name, long KeepSession, int Before, int After, long Session, ulong Step);

    private static readonly object Gate = new();
    private static readonly Dictionary<EntityId, List<Report>> Last = new();
    private static long _session = -1;

    /// <summary>A refill's report (tick thread, Pre): what it changed, stamped with the server world and the service step
    /// it arrived in.</summary>
    internal static void Note(FuelKeep keep, IReadOnlyList<FuelChange> changes, long session, ulong step, Func<ItemId, string?>? name = null)
    {
        var text = keep.Describe(keep.Item.IsNone ? null : name?.Invoke(keep.Item));
        lock (Gate)
        {
            if (session != _session)
            {
                Last.Clear();  // another server world: its entity ids are new
                _session = session;
            }
            foreach (var c in changes)
            {
                if (c.Before == c.After) continue;
                if (!Last.TryGetValue(c.Container, out var list)) Last[c.Container] = list = [];
                list.Add(new Report(keep.Id, text, keep.Session, c.Before, c.After, session, step));
                if (list.Count > PerContainer) list.RemoveAt(0);
            }
            // only the last two steps matter: drop the rest so the map stays as small as the refills' reach
            if (Last.Count > 4096)
                foreach (var stale in Last.Where(e => e.Value[^1].Step + 2 < step).Select(e => e.Key).ToList()) Last.Remove(stale);
        }
    }

    /// <summary>A disposed refill: its reports go.</summary>
    internal static void Forget(ulong keep)
    {
        lock (Gate)
            foreach (var (container, list) in Last.ToList())
                if (list.RemoveAll(r => r.Keep == keep) > 0 && list.Count == 0) Last.Remove(container);
    }

    /// <summary>Tests: how many reports of the refill numbered <paramref name="keep"/> are kept.</summary>
    internal static int Reports(ulong keep)
    {
        lock (Gate) return Last.Values.Sum(list => list.Count(r => r.Keep == keep));
    }

    /// <summary>Tests: forget every report.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            Last.Clear();
            _session = -1;
        }
    }

    private static string? Who(EntityId entity, string component, int offset, ReadOnlyMemory<byte> written) =>
        component == "Fuel" ? Attribute(entity, offset, written.Span, Items.Fuel.Read(entity)?.Units, Lifecycle.ServerSession, ServiceTick.Step) : null;

    /// <summary>The refill that wrote over the units a tracked write left in <paramref name="container"/>, which now holds
    /// <paramref name="now"/> units (null: not known), or null when that cannot be shown (see the class).</summary>
    internal static string? Attribute(EntityId container, int offset, ReadOnlySpan<byte> written, int? now, long session, ulong step)
    {
        if (now is null || step == 0 || offset < 0 || offset > UnitsOffset || offset + written.Length < UnitsOffset + 4) return null;  // the units are not in the write
        var units = BitConverter.ToInt32(written[(UnitsOffset - offset)..]);
        Report[] reports;
        lock (Gate)
        {
            if (session != _session || !Last.TryGetValue(container, out var list)) return null;
            reports = [.. list];
        }
        for (var i = reports.Length - 1; i >= 0; i--)
        {
            var r = reports[i];
            if (r.Session != session || r.KeepSession != session || r.Step != step) continue;  // not this world, or not this Pre's report
            if (r.Before != units || r.After != now) continue;  // not from the value the write left, or not what the check found
            return r.Name;
        }
        return null;
    }
}

// Async helpers live outside the unsafe Items class (C# allows no await in an unsafe context).
internal static class FuelSequence
{
    public static async Task<FuelResult> FillEach(ModContext? mod, EntityId holder, List<ItemId> items, bool dryRun)
    {
        if (items.Count == 0) return await Items.Fuel.FillFor(mod, holder, ItemId.None, dryRun, first: true);
        FuelResult? sum = null;
        foreach (var item in items)
        {
            var r = await Items.Fuel.FillFor(mod, holder, item, dryRun, first: sum is null);
            if (!r.Ok) return r;
            sum = sum is null ? r : sum with { Matched = sum.Matched + r.Matched, Changed = sum.Changed + r.Changed, Changes = [.. sum.Changes, .. r.Changes] };
        }
        return sum!;
    }
}
