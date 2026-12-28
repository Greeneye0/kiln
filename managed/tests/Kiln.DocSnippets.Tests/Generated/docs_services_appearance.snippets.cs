// Made by tools/docs-site/snippets.py from docs/kiln/services/appearance.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_appearance_1
{
    using static DocSnippets.docs_services_appearance_1.Stubs;
    internal static class Stubs
    {
        public static Player player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 29 "docs/kiln/services/appearance.md"
var look = Appearance.Of(player.Entity);            // null until the character is set up
if (look is not null)
    Log.Info(look.DisplayName);                     // "Preset 07 (Female), Skin 03, Hair: Pony Bun, Hair Colour 12"
#line default
        }
    }
}

namespace DocSnippets.docs_services_appearance_2
{
    using static DocSnippets.docs_services_appearance_2.Stubs;
    internal static class Stubs
    {
        public static Player player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 53 "docs/kiln/services/appearance.md"
var hero = CharacterCatalog.FindPreset("Preset 07")!;
Appearance.Set(player.Entity, Appearance.Of(player.Entity)!.WithPreset(hero.Id));
#line default
        }
    }
}

namespace DocSnippets.docs_services_appearance_3
{
    public sealed partial class Snippet : Mod
    {
#line 105 "docs/kiln/services/appearance.md"
[Subscribe]
void OnLook(CharacterLookChangingEvent e)
{
    if (e.Source == LookChangeSource.Barber && e.Look.Body != e.Old!.Body) e.Cancel();   // no body change at the barber
}
#line default
    }
}

namespace DocSnippets.docs_services_appearance_4
{
    using static DocSnippets.docs_services_appearance_4.Stubs;
    internal static class Stubs
    {
        public static Player player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 131 "docs/kiln/services/appearance.md"
CharacterBody.Set(player.Entity, new BodyShape { Height = 1.2f });        // 1.2 times as tall and as wide
var shape = CharacterBody.Of(player.Entity) ?? BodyShape.Normal;          // null until the character is set up
CharacterBody.Set(player.Entity, shape with { Camera = 1f });            // camera at the game's height
CharacterBody.Reset(player.Entity);                                       // the game's size
#line default
        }
    }
}

namespace DocSnippets.docs_services_appearance_5
{
    using static DocSnippets.docs_services_appearance_5.Stubs;
    internal static class Stubs
    {
        public static Player player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 193 "docs/kiln/services/appearance.md"
// a dwarf
CharacterBody.Set(player.Entity, BodyShape.Uniform(0.8f) with { Proportions = new()
{
    Legs = new(Length: 0.75f, Thickness: 1.3f), Arms = new(0.9f, 1.3f), Torso = new(0.95f, 1.25f), Head = new(1.15f, 1.15f),
} });

// single bones and groups by name, on top of what the character has: a longer left arm and a thin neck
var shape = CharacterBody.Of(player.Entity) ?? BodyShape.Normal;
CharacterBody.Set(player.Entity, shape with { Proportions = new()
{
    Bones = new Dictionary<string, BoneSize> { ["ArmL"] = new(Length: 1.2f), ["j16"] = new(Thickness: 0.7f) },
} });
var legs = CharacterBody.Of(player.Entity)?.Proportions?.Legs;               // what is set now (null: the game's)
#line default
        }
    }
}

namespace DocSnippets.docs_services_appearance_6
{
    using static DocSnippets.docs_services_appearance_6.Stubs;
    internal static class Stubs
    {
        public static Player player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 263 "docs/kiln/services/appearance.md"
var ember = Blocks.Define("ember-skin", new CharacterColorBlock { Name = "Ember", Kind = CharacterColorKind.Skin, Color = "#b8452c" });
var tiefling = Blocks.Define("tiefling", new CharacterPresetBlock
{
    Name = "Tiefling", Group = "Race", Base = "Preset 08", Skin = ember, Data = new { darkvision = 18 },
});
Appearance.Set(player.Entity, Appearance.Of(player.Entity)!.WithPreset(new CharacterPresetRef(tiefling.Id)));
#line default
        }
    }
}

namespace DocSnippets.docs_services_appearance_7
{
    using static DocSnippets.docs_services_appearance_7.Stubs;
    internal static class Stubs
    {
        public static Player player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 347 "docs/kiln/services/appearance.md"
var places = BodyPlaces.All;                                   // every place of the loaded mods, with its parts
var parts = BodyPlaces.PartsFor("my-mod:back");                // also the registry kiln:bodyPlaces
BodyPlaces.Set(player.Entity, "my-mod:back", "my-mod:pack");   // server: saved and sent
BodyPlaces.Set(player.Entity, "my-mod:back", "my-mod:pack",
    new PartColors { Main = new Color(184, 69, 44) });         // with a colour of the part's own
var worn = BodyPlaces.Of(player.Entity);                       // server and client
BodyPlaces.Clear(player.Entity, "my-mod:back");

BodyPlaces.TryOn(player.Entity, "my-mod:back", parts[0].Id);   // client: only on this PC, not saved
var tried = BodyPlaces.TriedOn(player.Entity);                 // client: what is tried on, by place (since 1.0)
BodyPlaces.EndTryOn(player.Entity);
var state = BodyPlaces.StateOf(player.Entity, "my-mod:back");  // client: drawn, or why not

BodyRegions.Hide(player.Entity, "my-mod:ears");                // server: a region of the game's own body
BodyRegions.Show(player.Entity, "my-mod:ears");
var hidden = BodyRegions.HiddenOn(player.Entity);              // each with who asks for it
#line default
        }
    }
}

namespace DocSnippets.docs_services_appearance_8
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 396 "docs/kiln/services/appearance.md"
if (!Capabilities.Is(Client.RangedWeaponCapability) || !Capabilities.Is(BodyPlaces.Capability)) return;
if (BodyPlaces.FindPart("my-mod:bow") is not { } bow) return;
void UpdateBow(EntityId who, RangedWeapon hand)
{
    if (!hand.Known || hand.InHand)
    {
        if (BodyPlaces.EndTryOnAt(who, "my-mod:back")) Log.Info($"Removed the bow preview for {who}");
    }
    else if (!BodyPlaces.TryOn(who, "my-mod:back", bow.Id)) Log.Warn($"Cannot show the bow for {who}");
}
Client.RangedWeaponChanged += UpdateBow;
UpdateBow(Client.LocalPlayer, Client.GetRangedWeapon(Client.LocalPlayer));
if (Client.TryGetOtherPlayers(out var others))
    foreach (var p in others)
        if (p.IsLoaded) UpdateBow(p.Entity, Client.GetRangedWeapon(p.Entity));
#line default
        }
    }
}
