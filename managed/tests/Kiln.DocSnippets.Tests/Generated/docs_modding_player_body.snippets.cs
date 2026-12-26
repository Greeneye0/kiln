// Made by tools/docs-site/snippets.py from docs/kiln/modding/player-body.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_player_body_1
{
    using static DocSnippets.docs_modding_player_body_1.Stubs;
    internal static class Stubs
    {
        public static Player player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 48 "docs/kiln/modding/player-body.md"
BodyPlaces.Set(player.Entity, "my-mod:back", "my-mod:fin");             // worn from now on, saved with the character
foreach (var (place, part) in BodyPlaces.Of(player.Entity))
    Log.Info($"{place.DisplayName}: {part.DisplayName}");

BodyRegions.Hide(player.Entity, "my-mod:human-ears");                   // a region of the game's body, with no part at all
foreach (var hidden in BodyRegions.HiddenOn(player.Entity)) Log.Info(hidden.DisplayName);

CharacterBones.SetPlace(player.Entity, "fin-up", 0.5f);                 // a clip held half way: any value of yours can drive it
var playing = CharacterBones.Playing(player.Entity);

var shape = CharacterBody.Of(player.Entity) ?? BodyShape.Normal;        // keep the height somebody else set
CharacterBody.Set(player.Entity, shape with { Proportions = new() { Legs = new(Length: 1.15f) } });

BodyPlaces.Clear(player.Entity, "my-mod:back");                         // and back again
BodyRegions.Show(player.Entity, "my-mod:human-ears");
CharacterBones.Stop(player.Entity, "fin-up");
CharacterBody.Set(player.Entity, shape with { Proportions = null });
#line default
        }
    }
}

namespace DocSnippets.docs_modding_player_body_2
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 97 "docs/kiln/modding/player-body.md"
var parts = Capabilities.Is(BodyPlaces.Capability);                     // parts in places
var regions = Capabilities.Is(BodyRegions.Capability);                  // hidden regions
var bones = Capabilities.Is(CharacterBones.OwnBonesCapability);         // bones of mods' own
var layer = Capabilities.Is(CharacterBones.LayerCapability);            // clips and turns on the player's bones
var sizes = Capabilities.Is(CharacterBody.ProportionsCapability);       // proportions
if (!parts) Log.Info(Capabilities.Why(BodyPlaces.Capability));          // the reason, for your log
#line default
        }
    }
}
