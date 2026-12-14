// Made by tools/docs-site/snippets.py from docs/kiln/services/content.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_content_1
{
#line 221 "docs/kiln/services/content.md"
public sealed class AtLeastTwoItems : Mod
{
    private IDisposable? _roll;

    public override void OnLoad()
    {
        if (!Capabilities.Is("content.loot_roll")) return;
        _roll = Content.OnRoll((ref LootRoll roll) =>
        {
            // Never ask for more than the container holds: a min above SlotsCap gives it no random items.
            if (!roll.HasSlots || roll.SlotsCap < 2) return;
            roll.SlotsMin = Math.Max(roll.SlotsMin, (byte)2);
            roll.SlotsMax = Math.Max(roll.SlotsMax, roll.SlotsMin);
        });
    }

    public override void OnUnload() => _roll?.Dispose();
}
#line default
}

namespace DocSnippets.docs_services_content_2
{
#line 247 "docs/kiln/services/content.md"
public sealed class FixedLootLevel : Mod
{
    private IDisposable? _roll;

    public override void OnLoad()
    {
        if (!Capabilities.Is("content.loot_roll")) return;
        _roll = Content.OnRoll((ref LootRoll roll) => roll.SetExactLevel(25));
    }

    public override void OnUnload() => _roll?.Dispose();
}
#line default
}

namespace DocSnippets.docs_services_content_3
{
    using System.Threading;
#line 274 "docs/kiln/services/content.md"


public sealed class OpenerLevelLootFloor : Mod
{
    private IDisposable? _roll;
    private Dictionary<EntityId, float> _levels = new();

    public override void OnLoad()
    {
        if (!Capabilities.Is("content.loot_roll")) return;
        Context.Tick.Pre += CaptureLevels;
        _roll = Content.OnRoll((ref LootRoll roll) =>
        {
            var levels = Volatile.Read(ref _levels);
            if (!roll.Opener.IsNone && levels.TryGetValue(roll.Opener, out var floor))
                roll.SetFloor(floor);
        });
    }

    private void CaptureLevels(in TickInfo tick)
    {
        var next = new Dictionary<EntityId, float>();
        if (Capabilities.Is("kiln.players") && Capabilities.Is("kiln.progression"))
        {
            foreach (var player in Players.All)
                if (Progression.Get(player.Entity) is { HasLevel: true } snapshot)
                    next[player.Entity] = snapshot.Level;
        }
        Volatile.Write(ref _levels, next);
    }

    public override void OnUnload() => _roll?.Dispose();
}
#line default
}

namespace DocSnippets.docs_services_content_9
{
    using static DocSnippets.docs_services_content_9.Stubs;
    internal static class Stubs
    {
        public static Guid nameGuid => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 1299 "docs/kiln/services/content.md"
var tag = Texts.TagOf(nameGuid);                 // a LocaTag GUID, e.g. an item's ItemInfo name
string? mine = Texts.Own(tag, "de");             // Kiln's own text alone: "Frostlanze", or null (the tag is the game's)
string? any  = Texts.Of(tag, "de");              // Kiln's own text, else the game's table of that language, else English
#line default
        }
    }
}

namespace DocSnippets.docs_services_content_12
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 1514 "docs/kiln/services/content.md"
// Find-style chest filter: the group heading in the player's language, refreshed until the game's words are there.
string Heading(ItemInfo item) => $"{Content.CategoryLabel(item.Category)} · {Content.RarityLabel(item.Rarity)}";
var label = Content.RarityLabel(ItemRarity.Legendary, "fr-fr");
if (label.DisplayNameSource != DisplayNameSource.Game) Log.Info($"{label.DisplayName}: {label.Reason}");
#line default
        }
    }
}

namespace DocSnippets.docs_services_content_13
{
    using static DocSnippets.docs_services_content_13.Stubs;
    internal static class Stubs
    {
        public static IReadOnlyList<(ItemId Item, int Count)> stacks => default!;
        public static ItemInfo hammer => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 1574 "docs/kiln/services/content.md"
// Sort a chest's stacks under the game's headings (a client; on a server ItemGroup is the category fallback).
foreach (var stack in stacks)
    if (Items.Get(stack.Item) is { } info)
    {
        var group = info.Group;                        // "Essentials — Storage", in the player's language
        var real = group.Place is not null;            // false: Kiln's fallback ("Materials — Unassorted"), see group.Reason
        Log.Info($"{info.DisplayName}: {group.DisplayName}");
    }
foreach (var place in Content.ItemGroups(hammer.Id, "de")) Log.Info($"{place.Place}: {place}");  // every menu that lists it
#line default
        }
    }
}

namespace DocSnippets.docs_services_content_14
{
    using static DocSnippets.docs_services_content_14.Stubs;
    internal static class Stubs
    {
        public static Dictionary<RegistryId, RegistryId> spells => default!;
    }
    [RegistryEntryPoints(RegistryEntryPoint.WorldLoad)]
    public sealed partial class Snippet : Mod
    {
        public override void OnRegistry(RegistryContext context)
        {
            if (!Kiln.Registry.Registries.Available) return;
            var registry = Kiln.Registry.Registries.For(context);
#line 1603 "docs/kiln/services/content.md"
registry.Alter(stage =>
{
    foreach (var item in stage.Items.Select("game:ammo_*"))
        if (item.Ammunition == RegistryAmmunition.Spell && item.PlacedTemplate is { } cast)
            spells[item.Id] = cast;                                   // the projectile a spell casts
    var perks = stage.Items["game:weapon_t3_1h_sword_02"].Perks;      // the perk per rarity slot
});
#line default
        }
    }
}
