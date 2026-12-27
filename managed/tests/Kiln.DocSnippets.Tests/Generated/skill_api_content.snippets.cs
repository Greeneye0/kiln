// Made by tools/docs-site/snippets.py from agent/skills/kiln-modding/references/api-content.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.skill_api_content_2
{
    public sealed partial class Snippet : Mod
    {
#line 159 "agent/skills/kiln-modding/references/api-content.md"
public override void OnBoot(BootContext boot)   // manifest: "boot": true, "side": "both", "clients": "mod"
{
    if (!Capabilities.Is("anim.player_states")) return;
    var lunge = PlayerAnimStates.Define(new("lunge", "lunge", "SM_Main/Parry_FullBody") { BlendIn = 0.25f });
    if (lunge.Status == PlayerAnimStateStatus.Refused) Log.Warn($"lunge: {lunge.Reason}");
}
#line default
    }
}
