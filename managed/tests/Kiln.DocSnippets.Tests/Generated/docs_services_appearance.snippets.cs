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
#line 22 "docs/kiln/services/appearance.md"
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
#line 42 "docs/kiln/services/appearance.md"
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
#line 77 "docs/kiln/services/appearance.md"
[Subscribe]
void OnLook(CharacterLookChangingEvent e)
{
    if (e.Source == LookChangeSource.Barber && e.Look.Body != e.Old!.Body) e.Cancel();   // no body change at the barber
}
#line default
    }
}
