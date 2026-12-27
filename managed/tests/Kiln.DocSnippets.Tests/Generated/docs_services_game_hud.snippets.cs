// Made by tools/docs-site/snippets.py from docs/kiln/services/game-hud.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_game_hud_2
{
    public sealed partial class Snippet : Mod
    {
#line 273 "docs/kiln/services/game-hud.md"
private sealed record Shot(bool Start);
private NetChannel? _shots;
private IDisposable? _hold;
public override void OnLoad() =>
    _shots = Network.Channel("mymod:shot", "1", required: false)
        .RegisterJson<Shot>((shot, _) => ShowShot(shot), NetDirection.ToClient);
private void ShowShot(Shot shot)
{
    _hold?.Dispose();
    _hold = null;
    if (!shot.Start) return;
    try { _hold = Ui.GameHud.HidePlayDisplay(new() { Timeout = TimeSpan.FromSeconds(15), Reason = "intro" }); }
    catch (KilnUnavailableException) { } // Keep the ordinary HUD on this client.
}
public bool StartShot(EntityId player) => _shots?.SendTo(player, new Shot(true)) == true;
#line default
    }
}
