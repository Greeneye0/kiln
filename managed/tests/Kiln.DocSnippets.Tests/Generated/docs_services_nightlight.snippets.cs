// Made by tools/docs-site/snippets.py from docs/kiln/services/nightlight.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_nightlight_1
{
    using static DocSnippets.docs_services_nightlight_1.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 22 "docs/kiln/services/nightlight.md"
NightLight.Hold(0.25f);                                        // server mod: a dark night for everyone
NightLight.HoldFor(player, NightLightOptions.Of(0f));          // near black for one player
NightLight.Hold(new NightLightOptions { Moon = 0.2f, Sky = 0.3f, Fade = TimeSpan.FromSeconds(30) });
NightLight.ReleaseFor(player);
NightLight.Release();                                          // this mod's hold for everyone

ClientNightLight.Hold(0.25f);                                  // client mod: this screen only
NightLightState now = ClientNightLight.State;                  // what is in force here, and whose it is
NightLightDrawn drawn = ClientNightLight.Drawn;                // what this screen draws right now
NightLightEye eye = ClientNightLight.Eye;                      // read on a later frame
if (eye.Drawing && eye.Known)
{
    string limit = $"{eye.Limit:F2} ({eye.LimitSource})";
    if (eye.OpenSky is float sky) limit += $" with {sky:P0} open sky";
    Log.Info($"Exposure {eye.Exposure:F2} became {eye.Used:F2}, limit {limit}");
}
#line default
        }
    }
}
