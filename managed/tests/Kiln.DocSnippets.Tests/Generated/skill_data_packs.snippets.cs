// Made by tools/docs-site/snippets.py from agent/skills/kiln-modding/references/data-packs.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.skill_data_packs_1
{
    using static DocSnippets.skill_data_packs_1.Stubs;
    internal static class Stubs
    {
        public static Player player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 133 "agent/skills/kiln-modding/references/data-packs.md"
if (!Capabilities.Is("kiln.gamedata") || !Capabilities.Is("abilities.buffs") ||
    !Capabilities.Is("abilities.buff_list")) return;
if (Content.Buffs.Get("MyMod_Frostbite") is not { } buff) return;
if (!Abilities.IsBuffSaved(buff.Id)) Log.Warn("Frostbite cannot carry over.");
var grant = await Abilities.GrantBuff(player.Entity, buff.Id, TimeSpan.FromMinutes(10), player.Entity);
if (!grant.Active) Log.Warn("Frostbite is no longer active.");
#line default
        }
    }
}
