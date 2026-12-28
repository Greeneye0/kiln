// Made by tools/docs-site/snippets.py from docs/kiln/modding/inventory.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_inventory_2
{
    public sealed partial class Snippet : Mod
    {
        public override void OnLoad()
        {
#line 100 "docs/kiln/modding/inventory.md"
// the replacing mod: when a piece of gear arrives, give a levelled copy in its place
Events.On<ItemsReceivedEvent>(e =>
{
    if (e.Ref.IsNone || e.Mod == "my-leveller" || !Items.ReplacesAvailable) return;   // gear only; not our own copies
    _ = Items.Replace(e.Player, e.Ref, e.Item, gear: new Gear(Level: 30));         // the next tier: another ItemId
});

// a mod that follows items: whatever replaced an item it knows takes its place
var looted = new HashSet<ItemInstanceRef>();
Events.On<ItemsReceivedEvent>(e =>
{
    if (e.Kind == ReceivedKind.World && !e.Ref.IsNone) looted.Add(e.Ref);
    if (!e.Replaces.IsNone && looted.Remove(e.Replaces) && !e.Ref.IsNone) looted.Add(e.Ref);
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_inventory_3
{
    using static DocSnippets.docs_modding_inventory_3.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
        public static ItemId freshMeat => default!;
        public static ItemId spoiledMeat => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 135 "docs/kiln/modding/inventory.md"
if (Items.StackReplacesAvailable && Items.Read(player) is { } inventory)
    foreach (var s in inventory.Slots)
        if (s.Item == freshMeat)
            _ = Items.ReplaceStack(player, s, spoiledMeat, s.Count);   // all of it, if it is still all there
#line default
        }
    }
}

namespace DocSnippets.docs_modding_inventory_4
{
    using static DocSnippets.docs_modding_inventory_4.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
        public static EntityId chest => default!;
        public static ItemId flint => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 159 "docs/kiln/modding/inventory.md"
if (!Items.Available || !Items.CheckedMovesAvailable) return;    // kiln.items, and checked moves on this Kiln
var seen = Items.Read(player)!.Slots.First(s => s.Item == flint);   // what the player dragged
var spot = Items.Read(chest)!.Slots.First(s => s.IsEmpty);          // where they dropped it
MoveResult r = await Items.MoveChecked(player, seen, chest, 3, spot);   // exactly 3, exactly into that slot
if (r.Status == ItemsStatus.SlotChanged) { /* the view was old: send the player a fresh one */ }
#line default
        }
    }
}

namespace DocSnippets.docs_modding_inventory_5
{
    using static DocSnippets.docs_modding_inventory_5.Stubs;
    internal static class Stubs
    {
        public static Player actor => default!;
        public static EntityId chest => default!;
        public static SlotId coatSlot => default!;
        public static SlotId bagSlot => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 196 "docs/kiln/modding/inventory.md"
if (!Items.Available || !Capabilities.Is(Items.InventoryKindsCapability)) return;
if (!Capabilities.Is("items.move")) return;
var access = Items.MayAccessChest(actor, chest, checkLocks: true);
if (!access.Allowed || !access.Chest.HasSerial) return;  // show access.Reason, or wait for a serial
var owner = ((PlayerRef)actor).Entity;
var coat = Items.Read(chest)?.Slots.FirstOrDefault(s => s.Slot == coatSlot && s.IsGear);
var bag = Items.Read(actor.Entity)?.Slots.FirstOrDefault(s => s.Slot == bagSlot && s.IsEmpty);
if (coat is null || bag is null) return;
MoveResult result = await Items.MoveChestItem(actor, access.Chest, coat, owner, bag);
if (!result.Succeeded) { /* show result.Message and refresh both inventories on the next tick */ }
#line default
        }
    }
}

namespace DocSnippets.docs_modding_inventory_6
{
    using static DocSnippets.docs_modding_inventory_6.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
        public static ItemId flint => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 223 "docs/kiln/modding/inventory.md"
if (!Items.Available || !Items.MovesWithinAvailable) return;    // kiln.items, and moves within one owner on this Kiln
var bag = Items.Read(player)!.Slots;
var dragged = bag.First(s => s.Item == flint);                    // what the player dragged in the mod's grid
var dropped = bag.First(s => s.IsEmpty);                          // where they dropped it
MoveResult r = await Items.MoveWithin(player, dragged, dropped, dragged.Count);
if (r.Status == ItemsStatus.SlotChanged) { /* the view was old: send the player a fresh one */ }
else if (r.Status == ItemsStatus.Partial) Log.Info($"{r.Done} of {r.Requested} fit on that stack; the rest stayed");
else if (r.Changes.Count == 2) Log.Info("the two stacks swapped");
#line default
        }
    }
}

namespace DocSnippets.docs_modding_inventory_10
{
    public sealed partial class Snippet : Mod
    {
#line 321 "docs/kiln/modding/inventory.md"
private void MakeFoodChest(EntityId chest)
{
    var change = Containers.SetAccepts(chest, ItemSelector.Where("category", "food"));
    if (!change.Done) Log.Warn(change.Message);          // no container, or this game version has no filters
    Containers.SetCraftingStock(chest, true);            // stations of its base use what is in it
    Containers.SetAreaDeposit(chest, true);              // and the quick stack station fills it
    Log.Info($"{Containers.Of(chest)}");                 // what counts now
}
#line default
    }
}

namespace DocSnippets.docs_modding_inventory_14
{
    public sealed partial class Snippet : Mod
    {
#line 578 "docs/kiln/modding/inventory.md"
public sealed class Upgrades { public Dictionary<ItemUid, int> Levels { get; set; } = []; }

void Upgrade(ItemInstanceRef sword)                              // on the server, tick thread
{
    if (!Capabilities.Is("saves.instance_data") || !Capabilities.Is("kiln.saves")) return;
    var id = sword.GetUid();                                     // drawn now if the sword has none
    var data = WorldData.Get<Upgrades>("upgrades");              // an ItemUid is its text in JSON, also as a key
    data.Levels[id] = data.Levels.GetValueOrDefault(id) + 1;
}

[Subscribe]
private void OnIdLost(ItemUidLostEvent e)
{
    if (e.Reason != InstanceLossReason.Ambiguous && Capabilities.Is("kiln.saves"))
        WorldData.Get<Upgrades>("upgrades").Levels.Remove(e.Uid);   // gone for good (Ambiguous: set aside, may come back)
}

// the mod's own data says which item an id belongs to: a set-aside id goes back on that item (this mod declares no InstanceKey)
void PutBack(ItemInstanceRef item, ItemUid uid)                  // on the server, tick thread
{
    if (!Capabilities.Is("saves.instance_data") || !Capabilities.Is("kiln.saves")) return;
    var parked = InstanceData.ParkedUids().FirstOrDefault(p => p.Uid == uid && p.State == ParkedState.SetAside);
    if (parked is not null && !InstanceData.ClaimUid(parked, item).Ok)
        Log.Info($"{uid} stays parked");                         // the item has an id already, or another item waits with it
}
#line default
    }
}

namespace DocSnippets.docs_modding_inventory_17
{
    using static DocSnippets.docs_modding_inventory_17.Stubs;
    internal static class Stubs
    {
        public static ItemId hatItem => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 831 "docs/kiln/modding/inventory.md"
if (Capabilities.Is("items.storage"))
{
    var hat = Items.RegisterEquipmentSlot("hat", "Hat", hatItem, StorageFilter.Items(hatItem), group: "Appearance");
    Visuals.SetSlotLook(hat, VisualSlot.Head);
}
#line default
        }
    }
}

namespace DocSnippets.docs_modding_inventory_18
{
    public sealed partial class Snippet : Mod
    {
        public override void OnLoad()
        {
#line 842 "docs/kiln/modding/inventory.md"
Visuals.AddGliderSlot();
#line default
        }
    }
}

namespace DocSnippets.docs_modding_inventory_19
{
    public sealed partial class Snippet : Mod
    {
        public override void OnLoad()
        {
#line 858 "docs/kiln/modding/inventory.md"
Visuals.AddCloakSlot();   // null until a loaded mod has a cloak; then Visuals.CloakSlot
#line default
        }
    }
}
