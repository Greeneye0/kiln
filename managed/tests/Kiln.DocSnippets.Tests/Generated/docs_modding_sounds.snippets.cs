// Made by tools/docs-site/snippets.py from docs/kiln/modding/sounds.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_sounds_3
{
    using static DocSnippets.docs_modding_sounds_3.Stubs;
    internal static class Stubs
    {
        public static Task fight => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 313 "docs/kiln/modding/sounds.md"
var beat = SoundId.Named(Context, "beat");
var strings = SoundId.Named(Context, "strings");
var metal = SoundId.Named(Context, "metal");
using var ready = Audio.Preload(beat);
using var quiet = Audio.HoldGameMusic(fadeOut: TimeSpan.FromMilliseconds(250),
    fadeIn: TimeSpan.FromSeconds(1), reason: "fight");
using var band = Audio.PlayGroup([
    new(beat, 1, SoundScene.Music), new(strings, .6f, SoundScene.Music),
    new(metal, 0, SoundScene.Music)], wait: TimeSpan.FromSeconds(2));
while (band.State == SoundState.Pending && !fight.IsCompleted)
    await Task.Delay(16);
if (band.Failure is { } failed)
    throw new InvalidOperationException($"Layer {failed.Handle} failed with {failed.Reason}");
Sound.SetVolume(band.Layers[2], .75f, TimeSpan.FromSeconds(1));
await fight;
band.Stop(TimeSpan.FromSeconds(1)); // yours fades out while the game's music fades back in
#line default
        }
    }
}
