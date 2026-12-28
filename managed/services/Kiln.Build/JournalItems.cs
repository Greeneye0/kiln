// SPDX-License-Identifier: MIT
// The items a removed container held, in Build's history (since 0.2.0-dev.32.18). Removing a prop that has an inventory (a
// chest, a station) destroys its items with it; before, undo brought the prop back empty.
//
// A journaled removal reads the prop's items right before the game destroys it (Snapshot): every stack with the slot it
// was in, and for an item with an item entity (gear, a tool, a can) what a give can make again: level, upgrades, rarity,
// dye, wear, gem slot, water. Undo puts the prop back, waits until the game has set up its inventory, then gives each stack
// back into its slot (never merged, all or nothing per stack; Restore) and records what the container holds right after.
// Redo removes it again only while it still holds exactly that; otherwise the container is left alone and the result says
// so, as for any prop that changed since. Whatever cannot be read or put back is named in UndoResult.Reason
// (Complete = false), never dropped silently.
//
// Item entities are new, but Kiln.Saves' instance data is captured as JSON and explicitly transferred to the new stamped
// item (InstanceStore.Journal.cs), without weakening save matching. A gem in a gem slot comes back beside its gear, not
// in the slot; the prop's own water (a barrel's) is not kept.
//
// Threads: a restore runs on the tick thread from start to end, whoever called the undo. kiln.items completes its tasks
// with their continuations run asynchronously, so an await of one would go on on the thread pool when no mod's scheduler
// is current (Kiln's own /build undo, a job's rollback), where items can be neither read nor given; every answer is
// therefore waited for a tick at a time (OnTicks). A restore does not run on the calling mod's scheduler either: a mod
// that unloads while its undo waits for an inventory does not stop its items being given back (Restore).
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>What an item with an item entity was, as a give can make it again (ItemSockets.GearState's part).</summary>
internal sealed record JournalGear(int Level, int Unlocked, ItemId Dye, bool HasDurability, int Durability, int DurabilityMax,
    bool Socket, ItemId Gem, int GemLevel);

/// <summary>One stack a container held: <paramref name="Inventory"/> is the position of its 8-slot inventory in the
/// container's inventories (link order), <paramref name="Index"/> the slot in it. <paramref name="Entity"/>: it had an item
/// entity; <paramref name="Gear"/>: what was read of it (null: could not be read); <paramref name="Fuel"/>: its water in
/// units (null: none, or not readable).</summary>
internal sealed record JournalStack(int Inventory, int Index, ItemId Item, int Count, int Level, ItemRarity? Rarity, bool Entity,
    JournalGear? Gear, int? Fuel, string Name)
{
    internal JournalInstanceData? Data { get; init; }
}

/// <summary>The items a removed prop held. <paramref name="Unread"/> (not null): they could not be read, and why.</summary>
internal sealed record JournalInventory(IReadOnlyList<JournalStack> Stacks, string? Unread);

/// <summary>What one give did: how many were given, the item entity it made (gear), and a note or why it fell short.</summary>
internal readonly record struct JournalGive(int Given, EntityId ItemEntity, string? Why);

/// <summary>The items service as history uses it (Kiln.Items in the game; tests replace it).</summary>
internal interface IJournalItems
{
    /// <summary>The entity's inventory now, or null when it has none. Throws when items cannot be read here.</summary>
    InventoryContents? Read(EntityId entity);

    /// <summary>Whether props of <paramref name="template"/> have an inventory, by game data; null when that cannot be
    /// read. Asked only when <see cref="Read"/> cannot read a prop's items.</summary>
    bool? HoldsItems(Guid template);

    /// <summary>Storage can be added to a placed entity even when its template has none.</summary>
    bool? LiveInventory(EntityId entity) => false;

    /// <summary>What the item in <paramref name="slot"/> is (its item entity's values), or null when it cannot be read.</summary>
    JournalGear? Gear(InventorySlot slot);

    /// <summary>The water an item entity holds in units, or null (none, or not readable).</summary>
    int? Fuel(EntityId itemEntity);

    /// <summary>Gives <paramref name="stack"/> into <paramref name="container"/>, into <paramref name="slot"/> first (none: any).</summary>
    Task<JournalGive> Give(EntityId container, JournalStack stack, SlotId slot);

    /// <summary>Sets an item entity's water; null when done, else why not.</summary>
    Task<string?> SetFuel(EntityId itemEntity, int units);

    /// <summary>Completes on the next tick (tick thread).</summary>
    Task NextTick();

    /// <summary>The spawn serial the entity has now (<see cref="EntityRef.Serial"/>; tick thread): 0 when it is gone or has
    /// none known.</summary>
    ulong Serial(EntityId entity) => 0;

    /// <summary>Whether the id still belongs to the spawn of <paramref name="serial"/> (<see cref="EntityRef.IsAlive"/>;
    /// tick thread): true when that cannot be told.</summary>
    bool IsCurrent(EntityId entity, ulong serial) => true;
}

internal static class JournalItems
{
    /// <summary>The items service; tests replace it.</summary>
    internal static IJournalItems IO = new GameJournalItems();

    // Only used after an inventory read failed. A plain template alone says nothing about
    // storage added by GameFurnitureBlock while the world was running.
    internal static bool NoInventory(PlacedProp prop) => IO.HoldsItems(prop.Template) == false && IO.LiveInventory(prop.Entity) == false;

    /// <summary>Why a restore fell short, what the container held right after (null when unknown) and its serial at restore.</summary>
    internal sealed record Outcome(IReadOnlyList<string> Why, string? After, ulong Serial = 0);

    /// <summary>The items <paramref name="prop"/> holds, read before it is removed; null when it has no inventory.</summary>
    internal static JournalInventory? Snapshot(PlacedProp prop)
    {
        InventoryContents? c;
        try { c = IO.Read(prop.Entity); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            return NoInventory(prop) ? null : new([], e.Message);
        }
        if (c is null || !c.Initialized) return null;
        var stacks = new List<JournalStack>();
        foreach (var s in c.Slots)
        {
            if (s.IsEmpty) continue;
            var entity = !s.ItemEntity.IsNone;
            stacks.Add(new JournalStack(IndexOf(c, s.Slot.Inventory), s.Slot.Index, s.Item, s.Count, s.Level, s.Rarity, entity,
                entity ? IO.Gear(s) : null, entity ? IO.Fuel(s.ItemEntity) : null, s.DisplayName)
                { Data = entity ? SavesRuntime.Store.Instances.CaptureJournal(s.Ref) : null });
        }
        return new(stacks, null);
    }

    private static int IndexOf(InventoryContents c, EntityId inventory)
    {
        for (var i = 0; i < c.Inventories.Count; i++)
            if (c.Inventories[i].Inventory == inventory) return i;
        return -1;
    }

    /// <summary>What a container holds, for redo's check: every non-empty slot (its inventory's position, index, item,
    /// count). Null when it cannot be read or has no set-up inventory.</summary>
    internal static string? Fingerprint(InventoryContents? c)
    {
        if (c is null || !c.Initialized) return null;
        return string.Join(";", c.Slots.Where(s => !s.IsEmpty)
            .Select(s => $"{IndexOf(c, s.Slot.Inventory)}:{s.Slot.Index}:{s.Item.Value:x8}x{s.Count}"));
    }

    // IsAlive can accept an unreadable incarnation. Redo needs to confirm the stamp it saved.
    internal static string? IdentityConflict(EntityId container, ulong serial) =>
        serial != 0 && IO.Serial(container) != serial ? "a container whose identity changed or could not be checked was left alone" : null;

    /// <summary>Why the container must be left alone (its items are not what <paramref name="expected"/> says any more, or
    /// cannot be checked); null when they are.</summary>
    internal static string? Changed(EntityId container, string? expected, ulong serial)
    {
        if (IdentityConflict(container, serial) is { } conflict) return conflict;
        string? now;
        try { now = Fingerprint(IO.Read(container)); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { now = null; }
        if (expected is null || now is null) return "a container whose items could not be checked was left alone";
        return now == expected ? null : "a container's items changed since and it was left alone";
    }

    /// <summary>Gives <paramref name="items"/> back into <paramref name="container"/> (a prop undo or redo just put back as
    /// <paramref name="name"/>), once the game has set up its inventory; waits for that until <paramref name="until"/>.
    /// Tick thread. Runs with no synchronization context, so its awaits come back on the ticks of kiln.build itself, not on
    /// the calling mod's scheduler (which drops them when that mod unloads).</summary>
    internal static Task<Outcome> Restore(EntityId container, string name, JournalInventory items, TimeSpan until)
    {
        var sync = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { return RestoreCore(container, name, items, until); }
        finally { SynchronizationContext.SetSynchronizationContext(sync); }
    }

    /// <summary>The answer of <paramref name="task"/> (a give, a water write), waited for a tick at a time so that what
    /// follows runs on the tick thread (see the file's head).</summary>
    internal static async Task<T> OnTicks<T>(IJournalItems io, Task<T> task)
    {
        while (!task.IsCompleted) await io.NextTick();
        return await task;  // completed: goes on here, on the tick thread
    }

    private static async Task<Outcome> RestoreCore(EntityId container, string name, JournalInventory items, TimeSpan until)
    {
        var io = IO;
        var why = new List<string>();
        if (items.Unread is { } unread)
        {
            why.Add($"{name} came back, but its items, if it held any, are not back: they could not be read when it was removed ({unread})");
            return new(why, null);
        }
        InventoryContents now;
        // The put-back prop, as it is now: once it is gone or its id is another entity's, or the world ended, the wait ends
        // (an endless timeout never would, and whatever later had the id with an inventory got the stacks).
        var session = Lifecycle.ServerSession;
        var serial = io.Serial(container);
        var seen = serial != 0;
        bool Gone()
        {
            if (session != Lifecycle.ServerSession || Lifecycle.Phase is ServerPhase.Stopping or ServerPhase.Idle) return true;
            if (serial != 0) return !io.IsCurrent(container, serial);
            // Placement can precede the world transform. While Build still sees the new prop,
            // wait for its first identity before handing it any stacks.
            serial = io.Serial(container);
            if (serial == 0)
            {
                // Even when no identity service can answer, the placed prop itself must still exist.
                if (Build.Prop(container) is null) return true;
                if (!io.IsCurrent(container, 0)) return seen;
            }
            seen = true;
            return false;
        }
        Outcome Lost()
        {
            why.Add(items.Stacks.Count == 0 ? $"{name} was gone before its inventory was ready"
                : $"{name} was gone, so its remaining items were not put back");
            return new(why, null);  // redo must never remove a replacement, even an empty one
        }
        while (true)
        {
            if (Gone()) return Lost();
            InventoryContents? read;
            try { read = seen ? io.Read(container) : null; }
            catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
            {
                why.Add($"the items of {name} could not be put back ({e.Message})");
                return new(why, null);
            }
            if (read is { Initialized: true }) { now = read; break; }
            if (Build.Elapsed >= until)
            {
                if (items.Stacks.Count > 0) why.Add($"the inventory of {name} was not ready in time, so its items were not put back");
                return new(why, items.Stacks.Count == 0 ? "" : null, serial);
            }
            await io.NextTick();
        }
        var gives = new List<(JournalStack Stack, Task<JournalGive> Task)>();
        foreach (var s in items.Stacks) gives.Add((s, Give(io, container, s, SlotOf(now, s))));
        var after = new List<Task>();
        foreach (var (s, task) in gives)
        {
            var r = await Settle(io, task);
            if (Gone()) return Lost();
            if (r.Given < s.Count) why.Add($"{s.Count - r.Given} x {s.Name} could not be put back into {name} ({r.Why ?? "no room"})");
            else if (r.Why is { } note) why.Add($"{s.Name} was put back into {name} {note}");
            if (r.Given == 0) continue;
            if (s.Entity && s.Gear is null)
                why.Add($"{s.Name} was put back into {name} without its upgrades, dye, wear or gem slot: they could not be read when it was removed");
            if (s.Gear is { HasDurability: true } gear)
            {
                // GiveLike keeps wear as a ratio of the game's maximum, not a mod's custom maximum. Read the new gear
                // rather than treating a successful give as proof that the recorded maximum survived.
                JournalGear? restored = null;
                try
                {
                    if (!r.ItemEntity.IsNone && io.Read(container)?.Slots.FirstOrDefault(candidate => candidate.ItemEntity == r.ItemEntity) is { } slot)
                        restored = io.Gear(slot);
                }
                catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { }
                if (restored is null)
                    why.Add($"the maximum durability of {s.Name} ({gear.DurabilityMax}) could not be checked after it was put back into {name}");
                else if (!restored.HasDurability || restored.DurabilityMax != gear.DurabilityMax)
                    why.Add($"{s.Name} was put back into {name} without its maximum durability ({gear.DurabilityMax}; now {restored.DurabilityMax})");
            }
            if (s.Data is { } data)
            {
                foreach (var note in data.Why) why.Add($"{s.Name}: {note}");
                string? failed;
                try
                {
                    var item = r.ItemEntity.IsNone ? default : io.Read(container)?.Slots
                        .FirstOrDefault(slot => slot.ItemEntity == r.ItemEntity)?.Ref ?? default;
                    failed = SavesRuntime.Store.Instances.RestoreJournal(data, item);
                }
                catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException) { failed = e.Message; }
                if (failed is not null) why.Add($"the instance data of {s.Name} could not be put back into {name} ({failed})");
            }
            if (s.Fuel is { } units)
            {
                if (r.ItemEntity.IsNone) why.Add($"the water in {s.Name} could not be put back (no item entity)");
                else after.Add(Water(io, r.ItemEntity, units, s.Name, why));
            }
            if (s.Gear is { Gem.IsNone: false } g)
                after.Add(Gem(io, container, new JournalStack(-1, 0, g.Gem, 1, g.GemLevel, null, true, null, null, "a gem"), s.Name, name, why));
        }
        foreach (var t in after) await t;
        if (Gone()) return Lost();
        string? fingerprint;
        try { fingerprint = Fingerprint(io.Read(container)); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { fingerprint = null; }
        return new(why, fingerprint, serial);
    }

    // The slot the stack was in, as the container put back has it (same inventory position, same index); none when it has
    // no such slot (a template changed since), and the give goes to any slot.
    private static SlotId SlotOf(InventoryContents now, JournalStack s)
    {
        if (s.Inventory < 0 || s.Inventory >= now.Inventories.Count) return default;
        var inventory = now.Inventories[s.Inventory].Inventory;
        foreach (var slot in now.Slots)
            if (slot.Slot.Inventory == inventory && slot.Slot.Index == s.Index) return slot.Slot;
        return default;
    }

    private static Task<JournalGive> Give(IJournalItems io, EntityId container, JournalStack s, SlotId slot)
    {
        try { return io.Give(container, s, slot); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return Task.FromResult(new JournalGive(0, EntityId.None, e.Message));
        }
    }

    private static async Task<JournalGive> Settle(IJournalItems io, Task<JournalGive> task)
    {
        try { return await OnTicks(io, task); }
        catch (Exception e) when (e is OperationCanceledException or NotSupportedException or InvalidOperationException)
        {
            return new JournalGive(0, EntityId.None, e.Message);
        }
    }

    private static async Task Water(IJournalItems io, EntityId item, int units, string what, List<string> why)
    {
        string? failed;
        try { failed = await OnTicks(io, io.SetFuel(item, units)); }
        catch (Exception e) when (e is OperationCanceledException or NotSupportedException or InvalidOperationException) { failed = e.Message; }
        if (failed is not null) why.Add($"the water in {what} could not be put back ({failed})");
    }

    private static async Task Gem(IJournalItems io, EntityId container, JournalStack gem, string gear, string name, List<string> why)
    {
        var r = await Settle(io, Give(io, container, gem, default));
        why.Add(r.Given > 0
            ? $"the gem in the gem slot of {gear} was put back into {name} beside it, not in the slot"
            : $"the gem in the gem slot of {gear} could not be put back into {name} ({r.Why ?? "no room"})");
    }
}

// Kiln.Items as history uses it. Gives run as Kiln's own (no mod's), so a mod that unloads does not cancel their answers.
internal sealed class GameJournalItems : IJournalItems
{
    public InventoryContents? Read(EntityId entity) => Items.Read(entity);

    public bool? LiveInventory(EntityId entity)
    {
        try { return World.Has(entity, "InventorySetup"); }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or ArgumentException or KeyNotFoundException)
        {
            return null;
        }
    }

    public ulong Serial(EntityId entity)
    {
        try { return EntityRef.Of(entity).Serial; }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException) { return 0; }
    }

    public bool IsCurrent(EntityId entity, ulong serial)
    {
        try { return new EntityRef(entity, serial).IsAlive; }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException)
        {
            return serial == 0 && Build.Prop(entity) is not null;
        }
    }

    // The template's InventorySetup (the component the game keeps an inventory's setup in), as kiln.gamedata has it.
    public bool? HoldsItems(Guid template)
    {
        try
        {
            if (!Capabilities.Is("kiln.gamedata") || Content.Templates.Get(template.ToString("D")) is not { } t) return null;
            try { return t.GetJson("InventorySetup") is not JsonObject o || o["absent"] is null; }
            catch (KeyNotFoundException) { return false; }
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or ArgumentException or FormatException
            or KeyNotFoundException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public JournalGear? Gear(InventorySlot slot)
    {
        if (slot.Ref.IsNone) return null;
        try
        {
            var g = ItemSockets.Read(slot.Ref);
            return g.Found
                ? new JournalGear(g.Level, g.PerksUnlocked, g.Dye, g.HasDurability, g.Durability, g.DurabilityMax, g.HasSocket, g.Gem, g.GemLevel)
                : null;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { return null; }
    }

    public int? Fuel(EntityId itemEntity)
    {
        try { return Items.Fuel.Available && Items.Fuel.Read(itemEntity) is { } f ? f.Units : null; }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { return null; }
    }

    public async Task<JournalGive> Give(EntityId container, JournalStack s, SlotId slot)
    {
        var at = slot.IsNone ? (SlotId?)null : slot;
        const GiveOptions options = GiveOptions.NoMerge | GiveOptions.AllOrNothing;
        if (!s.Entity) return Map(await Answer(AsKiln(() => Items.Give(container, s.Item, s.Count, null, options, at))), null);
        if (s.Gear is { } g && ItemSockets.HasV7)
        {
            var session = Lifecycle.ServerSession;
            var serial = Serial(container);
            var state = new ItemSockets.GearState(true, true, false, s.Item, container, slot, g.Socket, ItemId.None, 0, g.Level,
                g.HasDurability, g.Durability, g.DurabilityMax, g.Dye, 0, g.Unlocked);
            var like = await Answer(AsKiln(() => ItemSockets.GiveLike(container, state, s.Rarity, slot)));
            if (like.Status is not (ItemsStatus.Unavailable or ItemsStatus.Invalid)) return Map(like, null);
            if (session != Lifecycle.ServerSession || Lifecycle.Phase is ServerPhase.Stopping or ServerPhase.Idle ||
                !IsCurrent(container, serial)) return new JournalGive(0, EntityId.None, "the container is gone");
        }
        // no item entity values (unreadable) or no way to make them again here: its level and rarity
        var gear = new Gear(s.Level is >= 1 and <= 255 ? s.Level : null, s.Rarity);
        var plain = Map(await Answer(AsKiln(() => Items.Give(container, s.Item, 1, gear, options, at))), null);
        return s.Gear is null || plain.Given == 0 ? plain
            : plain with { Why = "at its level and rarity only: this server cannot make its upgrades, dye, wear and gem slot again" };
    }

    public async Task<string?> SetFuel(EntityId itemEntity, int units)
    {
        if (!Items.Fuel.Available) return "water in items is not available here";
        var r = await Answer(AsKiln(() => Items.Fuel.Set(itemEntity, units)));
        return r.Ok ? null : r.Message.Length > 0 ? r.Message : r.Status.ToString();
    }

    public Task NextTick() => Build.NextServiceTick();

    // kiln.items' answer, back on the tick thread (JournalItems.OnTicks): the plain give after a refused GiveLike, and the
    // restore that awaits this give, must not go on on the thread pool.
    private Task<T> Answer<T>(Task<T> task) => JournalItems.OnTicks(this, task);

    private static JournalGive Map(ItemsResult r, string? note) =>
        new(r.Status is ItemsStatus.Done or ItemsStatus.Partial ? r.Done : 0,
            r.Changes.FirstOrDefault(c => !c.ItemEntity.IsNone).ItemEntity,
            r.Status == ItemsStatus.Done ? note : r.Message.Length > 0 ? r.Message : r.Status.ToString());

    private static Task<T> AsKiln<T>(Func<Task<T>> submit)
    {
        var mod = ModAttribution.Capture();
        mod.SwitchTo(null);
        try { return submit(); }
        finally { mod.Restore(); }
    }
}
