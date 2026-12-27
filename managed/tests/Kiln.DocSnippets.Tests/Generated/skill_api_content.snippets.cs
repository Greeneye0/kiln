// Made by tools/docs-site/snippets.py from agent/skills/kiln-modding/references/api-content.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.skill_api_content_2
{
    using static DocSnippets.skill_api_content_2.Stubs;
    internal static class Stubs
    {
        public static ItemInstanceRef copy => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 90 "agent/skills/kiln-modding/references/api-content.md"
var change = await Items.SetBuffDuration(copy, 120);
if (!change.Ok) Log.Warn($"duration: {change.Reason}");
#line default
        }
    }
}

namespace DocSnippets.skill_api_content_3
{
    using static DocSnippets.skill_api_content_3.Stubs;
    internal static class Stubs
    {
        public static EntityId tree => default!;
        public static EntityId creature => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 153 "agent/skills/kiln-modding/references/api-content.md"
var hit = Harvesting.HitWith(tree, new HarvestHit { By = creature, Drops = HarvestDrops.None });
if (!hit.Ok) Log.Warn($"harvest refused: {hit.Reason}");
#line default
        }
    }
}

namespace DocSnippets.skill_api_content_4
{
    public sealed partial class Snippet : Mod
    {
#line 167 "agent/skills/kiln-modding/references/api-content.md"
public override void OnBoot(BootContext boot)   // manifest: "boot": true, "side": "both", "clients": "mod"
{
    // The anim.player_states row is decided only after the merge.
    try
    {
        var lunge = PlayerAnimStates.Define(new("lunge", "lunge", "SM_Main/Parry_FullBody") { BlendIn = 0.25f });
        if (lunge.Status == PlayerAnimStateStatus.Refused) Log.Warn($"lunge: {lunge.Reason}");
    }
    catch (KilnUnavailableException e) { Log.Warn(e.Message); }
}
#line default
    }
}
