// Made by tools/docs-site/snippets.py from docs/kiln/services/items.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_items_8
{
    public sealed partial class Snippet : Mod
    {
        public override void OnLoad()
        {
#line 687 "docs/kiln/services/items.md"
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

namespace DocSnippets.docs_services_items_24
{
    using static DocSnippets.docs_services_items_24.Stubs;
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
#line 2454 "docs/kiln/services/items.md"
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

namespace DocSnippets.docs_services_items_25
{
    using static DocSnippets.docs_services_items_25.Stubs;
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
#line 2473 "docs/kiln/services/items.md"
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

namespace DocSnippets.docs_services_items_26
{
    using static DocSnippets.docs_services_items_26.Stubs;
    internal static class Stubs
    {
        public static EntityId station => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 2501 "docs/kiln/services/items.md"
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
