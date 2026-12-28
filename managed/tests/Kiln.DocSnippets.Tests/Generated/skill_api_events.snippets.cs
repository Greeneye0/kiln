// Made by tools/docs-site/snippets.py from agent/skills/kiln-modding/references/api-events.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.skill_api_events_2
{
    public sealed partial class Snippet : Mod
    {
#line 40 "agent/skills/kiln-modding/references/api-events.md"
private int _hits;
[Subscribe] private void OnDown(PlayerDownedEvent e) => Log.Info($"{e.Player} is down");
[Subscribe] private void OnHit(EntityHurtEvent e) { if (!e.IsRepeat) _hits++; }
#line default
    }
}
