// SPDX-License-Identifier: MIT
// The items service as Build's history uses it (IJournalItems; since 0.2.0-dev.32.18), for the journal tests: a prop of a
// container template has one 8-slot inventory (its own entity), empty until the test puts items in. A prop put back is set
// up after ReadyAfter reads, as the game sets up a new prop's inventory a frame or so later. Gives run at the next tick,
// as kiln.items runs them in its program and answers then. What Kiln.Items does in the game is checked in a running game,
// not here.
using Kiln;

namespace TerrainTests;

internal sealed class FakeJournalItems : IJournalItems
{
    public sealed class Inv
    {
        public readonly (ItemId Item, int Count, EntityId Entity, int Level, ItemRarity? Rarity)[] Slots = new (ItemId, int, EntityId, int, ItemRarity?)[8];
        public int Reads;
        public bool Ready;
    }

    /// <summary>Props of these templates are containers.</summary>
    public readonly HashSet<Guid> ContainerTemplates = new();
    public readonly Dictionary<EntityId, Inv> Inventories = new();
    /// <summary>Item entity values (gear), as kiln.items' item instances read them.</summary>
    public readonly Dictionary<EntityId, JournalGear> Gears = new();
    public readonly Dictionary<EntityId, int> Fuels = new();
    /// <summary>Every give asked for: container, stack, slot.</summary>
    public readonly List<(EntityId Container, JournalStack Stack, SlotId Slot)> Gives = new();
    /// <summary>Reads of a container put back before its inventory is set up.</summary>
    public int ReadyAfter = 1;
    /// <summary>Read throws, as with kiln.items off.</summary>
    public bool Unreadable;
    /// <summary>Gives of this item are refused with this reason.</summary>
    public (ItemId Item, string Why)? Refuse;
    /// <summary>The game's maximum on recreated gear; a give keeps wear as a ratio, not a custom maximum.</summary>
    public int? RestoredDurabilityMax;
    /// <summary>A real instance store's fake world can supply stamped refs for the item entities.</summary>
    public Func<EntityId, EntityId, ItemId, int, ItemInstanceRef>? RefOf;
    /// <summary>False: game data cannot say which templates have an inventory (kiln.gamedata off).</summary>
    public bool TemplatesKnown = true;
    /// <summary>Answers complete as kiln.items completes them: continuations run asynchronously (with no synchronization
    /// context, on the thread pool).</summary>
    public bool AnswerAsync;
    /// <summary>NextTick waits for the harness's next step (kiln.build's own service tick), as in the game.</summary>
    public bool RealTicks;
    /// <summary>Calls made off the tick thread, where kiln.items refuses to read or give.</summary>
    public int OffTick;
    /// <summary>Runs at each tick after the gives due then: what a player does in between.</summary>
    public Action? AfterTick;
    public int Ticks;
    /// <summary>The spawn serial of an entity (0: unknown, as without one); null: always unknown.</summary>
    public Func<EntityId, ulong>? SerialOf;
    public ulong Serial(EntityId entity) => SerialOf?.Invoke(entity) ?? 0;
    public Func<EntityId, bool>? Exists;
    public bool IsCurrent(EntityId entity, ulong serial) =>
        (Exists?.Invoke(entity) ?? true) && (SerialOf is null || SerialOf(entity) == serial);
    private readonly object _lock = new();
    private readonly List<Action> _due = new();
    private uint _nextItem = 700000;

    private void Called()
    {
        if (!Game.IsTickThread) Interlocked.Increment(ref OffTick);
    }

    public Inv Of(EntityId container)
    {
        if (!Inventories.TryGetValue(container, out var inv)) Inventories[container] = inv = new Inv { Ready = true };
        return inv;
    }

    /// <summary>Puts a stack in a slot, as the game would (no give).</summary>
    public void Put(EntityId container, int slot, ItemId item, int count) => Of(container).Slots[slot] = (item, count, EntityId.None, 0, null);

    /// <summary>Puts a piece of gear in a slot, with its item entity's values.</summary>
    public EntityId PutGear(EntityId container, int slot, ItemId item, int level, ItemRarity rarity, JournalGear? gear, int? fuel = null)
    {
        var e = new EntityId(++_nextItem);
        Of(container).Slots[slot] = (item, 1, e, level, rarity);
        if (gear is not null) Gears[e] = gear;
        if (fuel is { } f) Fuels[e] = f;
        return e;
    }

    public InventoryContents? Read(EntityId entity)
    {
        Called();
        if (Unreadable) throw new KilnUnavailableException("kiln.items", "switched off by the test");
        lock (_lock) return ReadLocked(entity);
    }

    private InventoryContents? ReadLocked(EntityId entity)
    {
        if (Build.Prop(entity) is not { } prop) return null;  // gone: its inventory with it
        if (!Inventories.TryGetValue(entity, out var inv))
        {
            if (!ContainerTemplates.Contains(prop.Template)) return null;
            Inventories[entity] = inv = new Inv();
        }
        var ready = inv.Ready || ++inv.Reads > ReadyAfter;
        inv.Ready = ready;
        var slots = new List<InventorySlot>();
        for (var i = 0; i < 8; i++)
        {
            var s = inv.Slots[i];
            slots.Add(new InventorySlot(SlotId.Of(entity, i), s.Count > 0 ? s.Item : ItemId.None, s.Count, s.Entity, s.Level, s.Rarity,
                InventoryCategory.Generic, 0, !s.Entity.IsNone, false, false, 0)
                { Ref = s.Entity.IsNone ? default : RefOf?.Invoke(entity, s.Entity, s.Item, i) ?? default });
        }
        return new InventoryContents(entity, ready, 0, 8, 8, [(entity, InventoryCategory.Generic)], slots);
    }

    public bool? HoldsItems(Guid template) => TemplatesKnown ? ContainerTemplates.Contains(template) : null;

    public JournalGear? Gear(InventorySlot slot) => Gears.TryGetValue(slot.ItemEntity, out var g) ? g : null;

    public int? Fuel(EntityId itemEntity) => Fuels.TryGetValue(itemEntity, out var f) ? f : null;

    public Task<JournalGive> Give(EntityId container, JournalStack stack, SlotId slot)
    {
        Called();
        var done = new TaskCompletionSource<JournalGive>(AnswerAsync ? TaskCreationOptions.RunContinuationsAsynchronously : TaskCreationOptions.None);
        lock (_lock)
        {
            Gives.Add((container, stack, slot));
            _due.Add(() =>
            {
                JournalGive r;
                lock (_lock) r = Apply(container, stack, slot);
                done.SetResult(r);
            });
        }
        return done.Task;
    }

    private JournalGive Apply(EntityId container, JournalStack s, SlotId slot)
    {
        if (Refuse is { } r && r.Item == s.Item) return new(0, EntityId.None, r.Why);
        if (Build.Prop(container) is null || !Inventories.TryGetValue(container, out var inv)) return new(0, EntityId.None, "no inventory");
        var at = slot.Inventory == container && inv.Slots[slot.Index].Count == 0 ? slot.Index : Array.FindIndex(inv.Slots, x => x.Count == 0);
        if (at < 0) return new(0, EntityId.None, "no room");
        var e = s.Entity ? new EntityId(++_nextItem) : EntityId.None;
        inv.Slots[at] = (s.Item, s.Count, e, s.Level, s.Rarity);
        if (s.Gear is { } g) Gears[e] = g with
        {
            Gem = ItemId.None, GemLevel = 0,  // made again with an empty gem slot
            DurabilityMax = RestoredDurabilityMax ?? g.DurabilityMax,
            Durability = RestoredDurabilityMax is { } max && g.DurabilityMax > 0
                ? (int)((long)g.Durability * max / g.DurabilityMax) : g.Durability,
        };
        return new(s.Count, e, null);
    }

    public Task<string?> SetFuel(EntityId itemEntity, int units)
    {
        Called();
        lock (_lock) Fuels[itemEntity] = units;
        if (!AnswerAsync) return Task.FromResult<string?>(null);
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock) _due.Add(() => done.SetResult(null));
        return done.Task;
    }

    public Task NextTick()
    {
        List<Action> due;
        lock (_lock)
        {
            Ticks++;
            due = _due.ToList();
            _due.Clear();
        }
        foreach (var a in due) a();
        AfterTick?.Invoke();
        return RealTicks ? Build.NextServiceTick() : Task.CompletedTask;
    }
}
