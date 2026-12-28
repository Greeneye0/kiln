// Made by tools/docs-site/snippets.py from agent/skills/kiln-modding/references/quests-talents-sounds.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.skill_quests_talents_sounds_1
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#pragma warning disable KILN108
#line 131 "agent/skills/kiln-modding/references/quests-talents-sounds.md"
var npc = Quests.BoundNpc("mymod:ilse");
if (npc.IsNone) return;
#line default
#pragma warning restore KILN108
        }
    }
}

namespace DocSnippets.skill_quests_talents_sounds_4
{
    using static DocSnippets.skill_quests_talents_sounds_4.Stubs;
    internal static class Stubs
    {
        public static Task scene => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 258 "agent/skills/kiln-modding/references/quests-talents-sounds.md"
IDisposable? hold = null;
try { hold = Audio.HoldGameMusic(0.2f); }
catch (KilnUnavailableException e) { Log.Warn(e.Message); }
using (hold) { await scene; }
#line default
        }
    }
}
