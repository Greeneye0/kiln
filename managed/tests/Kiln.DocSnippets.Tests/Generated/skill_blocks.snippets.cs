// Made by tools/docs-site/snippets.py from agent/skills/kiln-modding/references/blocks.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.skill_blocks_1
{
    using static DocSnippets.skill_blocks_1.Stubs;
    internal static class Stubs
    {
        public static string modelGuid => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 31 "agent/skills/kiln-modding/references/blocks.md"
var sword = new WeaponBlock
{
    Name = "Longblade", Class = WeaponClass.Sword,
    Visual = new VisualBlock { Model = modelGuid }
};
#line default
        }
    }
}
