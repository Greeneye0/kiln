// Made by tools/docs-site/snippets.py from docs/kiln/services/items.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_items_8
{
    using System.Collections.Concurrent;
#line 678 "docs/kiln/services/items.md"


public sealed class GreenThumb : Mod
{
    private static readonly ItemId Wheat = new(2435149273);   // Material_T3_Wheat_Grains
    private readonly ConcurrentDictionary<EntityId, bool> _farmers = new();

    public override void OnLoad()
    {
        if (!Gathering.Available) return;   // Capabilities.Why("items.gathering") says why
        Context.Tick.Pre += (in TickInfo tick) =>
        {
            if (tick.Step % 25 != 0) return;   // about once a second
            foreach (var player in Players.All)
                _farmers[player.Entity] = Skills.Has(player.Entity, "green-thumb:farming", "double-wheat");
        };
        Gathering.OnReward(reward =>
        {
            if (reward.Source != GatherSource.Plant || reward.Planted != true) return;   // planted by a player, not wild
            if (!_farmers.GetValueOrDefault(reward.Player)) return;
            foreach (var line in reward.Lines)
                if (line.Item == Wheat) line.Amount *= 2;
        });
    }
}
#line default
}

namespace DocSnippets.docs_services_items_9
{
    using static DocSnippets.docs_services_items_9.Stubs;
    internal static class Stubs
    {
        public static HashSet<Guid> trees => default!;
        public static ItemId resin => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 708 "docs/kiln/services/items.md"
Gathering.OnReward(reward =>
{
    if (reward.Source == GatherSource.Node && reward.Last && trees.Contains(reward.Template))
        reward.Add(resin, 2);   // it lies on the ground beside the logs
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_items_10
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 718 "docs/kiln/services/items.md"
Events.On<ItemsReceivedEvent>(e =>
{
    if (e.Fresh) Log.Info($"{e.Player} gathered {e.Count} x {e.DisplayName} ({e.RewardSource}, reward {e.RewardId})");
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_items_11
{
    public sealed partial class Snippet : Mod
    {
        public override void OnLoad()
        {
#line 759 "docs/kiln/services/items.md"
// a shelf of my mod tells its players what they put in and took out
var shelf = Blocks.Define("bookshelf", new ContainerBlock { Name = "Bookshelf", Slots = 16 });
Items.OnContentsChanged(shelf.PlacedTemplate, e =>
{
    Log.Info($"{e.Container}: {string.Join(", ", e.Came)} in, {string.Join(", ", e.Went)} out");
    if (!e.Player.IsNone) Log.Info($"by {e.Player}");
    if (Capabilities.Is("kiln.items") && Items.Read(e.Container) is { } now) Log.Info($"{now.UsedSlots} of {now.AvailableSlots} slots are in use");
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_items_27
{
    using static DocSnippets.docs_services_items_27.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
        public static EntityId chest => default!;
        public static ItemId wood => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 2521 "docs/kiln/services/items.md"
if (!Capabilities.Is("items.transfer")) return;
if (!Capabilities.Is("items.move")) return;
using var keep = Items.Transfers.KeepAmount(wood, 10, player);
uint minimum = Items.Transfers.KeptAmount(wood, player);
var moved = await Items.QuickStack(player, chest);
Log.Info($"Kept at least {minimum} if available. Move result {moved.Status}.");
#line default
        }
    }
}

namespace DocSnippets.docs_services_items_28
{
    using static DocSnippets.docs_services_items_28.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
        public static EntityId station => default!;
        public static ItemId wood => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 2540 "docs/kiln/services/items.md"
if (!Capabilities.Is("items.deposit")) return;
if (!Capabilities.Is("items.transfer")) return;
var target = DepositTarget.ForStation(station);
if (!Items.DepositAreaAvailable || Items.DepositTargets(player, target).Count == 0) return;
using var keep = Items.Transfers.KeepAmount(wood, 10, player);
var result = await Items.DepositArea(player, target, new DepositOptions { MaxChests = 0 });
foreach (var row in result.Entries)
    Log.Info($"{row.Count} {row.DisplayName} {row.Reason} {row.Chest}");
#line default
        }
    }
}

namespace DocSnippets.docs_services_items_29
{
    using static DocSnippets.docs_services_items_29.Stubs;
    internal static class Stubs
    {
        public static EntityId station => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 2568 "docs/kiln/services/items.md"
if (!Capabilities.Is("items.station_use")) return;
var blocked = station;
Events.On<StationUsedEvent>(use =>
{
    if (use.Station == blocked) use.Cancel();
});
#line default
        }
    }
}
