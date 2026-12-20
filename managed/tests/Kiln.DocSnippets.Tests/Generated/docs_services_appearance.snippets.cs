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
#line 28 "docs/kiln/services/appearance.md"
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
#line 48 "docs/kiln/services/appearance.md"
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
#line 93 "docs/kiln/services/appearance.md"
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
#line 119 "docs/kiln/services/appearance.md"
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
#line 200 "docs/kiln/services/appearance.md"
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
