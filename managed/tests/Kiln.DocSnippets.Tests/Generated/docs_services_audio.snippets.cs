// Made by tools/docs-site/snippets.py from docs/kiln/services/audio.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_audio_2
{
    using static DocSnippets.docs_services_audio_2.Stubs;
    internal static class Stubs
    {
        public static EntityId creature => default!;
        public static float speed => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 125 "docs/kiln/services/audio.md"
// server code (tick thread): a wind loop on a flying creature, heard by everyone within 80 m, whenever they arrive
var wind = SoundId.Named(Context, "wind_loop");                 // a cue cooked with "loop"
var h = Sound.PlayLoopOn(wind, creature, volume: 0.4f, radius: 80f);

// each step or so, by how fast it flies (0..1): the fade covers the gap between two calls
Sound.SetVolume(h, 0.2f + 0.8f * speed, TimeSpan.FromMilliseconds(100));
Sound.SetPitch(h, 0.8f + 0.5f * speed, TimeSpan.FromMilliseconds(100));

Sound.Stop(h, TimeSpan.FromMilliseconds(300));                  // it landed; gone creatures and unloads end it anyway
#line default
        }
    }
}

namespace DocSnippets.docs_services_audio_4
{
    using static DocSnippets.docs_services_audio_4.Stubs;
    internal static class Stubs
    {
        public static EntityId horse => default!;
        public static System.Collections.Generic.HashSet<SoundId> hooves => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 291 "docs/kiln/services/audio.md"
// client code: the hooves of one creature at a third of their volume, its other sounds as they are
var listening = Audio.OnGameSound(e =>
{
    if (e.Entity == horse && hooves.Contains(e.Sound)) e.Volume *= 0.3f;   // 0 silences it
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_audio_5
{
    using static DocSnippets.docs_services_audio_5.Stubs;
    internal static class Stubs
    {
        public static System.Collections.Concurrent.ConcurrentDictionary<EntityId, float> horses => default!;
        public static System.Collections.Generic.HashSet<SoundId> hooves => default!;
        public static VfxId dust => default!;
        public static Color ground => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 330 "docs/kiln/services/audio.md"
// client code. horses: your horses and how fast each goes (0..1), which your mod keeps up to date; hooves: the cues of
// their clips; dust: your own effect (a VfxBlock); ground: the colour your mod holds for what they walk on
var steps = new System.Collections.Concurrent.ConcurrentQueue<(EntityId Horse, WorldPosition At)>();

var hoofSounds = Audio.OnGameSound(e =>
{
    if (!horses.TryGetValue(e.Entity, out var speed) || !hooves.Contains(e.Sound)) return;
    e.Volume *= 0.25f + 0.75f * speed;                              // the clip has the loudest step
    if (e.Position is { } at) steps.Enqueue((e.Entity, at));        // only noted: no game calls in here
});

var hoofDust = Events.On<RenderFrameEvent>(_ =>
{
    while (steps.TryDequeue(out var step))
    {
        var speed = horses.GetValueOrDefault(step.Horse);
        Vfx.PlayAt(dust, step.At, parameters: new VfxParams().Set("color", ground).Set("count", 0.5f + 1.5f * speed));
    }
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_audio_6
{
    using static DocSnippets.docs_services_audio_6.Stubs;
    internal static class Stubs
    {
        public static Task fight => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 365 "docs/kiln/services/audio.md"
using var quiet = Audio.HoldGameMusic(0, TimeSpan.FromMilliseconds(300),
    TimeSpan.FromSeconds(1), timeout: TimeSpan.FromMinutes(5), reason: "boss fight");
var music = Audio.GameMusic;
foreach (var track in music.Tracks)
    Context.Log.Info($"{track.DisplayName} has played for {track.Age}");
await fight; // disposal also runs if this task fails
#line default
        }
    }
}
