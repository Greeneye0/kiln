// Made by tools/docs-site/snippets.py from agent/skills/kiln-modding/references/quests-talents-sounds.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.skill_quests_talents_sounds_3
{
    using static DocSnippets.skill_quests_talents_sounds_3.Stubs;
    internal static class Stubs
    {
        public static Task scene => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 252 "agent/skills/kiln-modding/references/quests-talents-sounds.md"
if (!Capabilities.Is("audio.mixer")) return;
using var hold = Audio.HoldGameMusic(0.2f);
await scene;
#line default
        }
    }
}
