// Made by tools/docs-site/snippets.py from docs/kiln/modding/player-states.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_player_states_1
{
#line 42 "docs/kiln/modding/player-states.md"
public sealed class CalmWindow : Mod
{
    public override void OnLoad() => Events.On<PlayerEnemiesNearbyEvent>(e =>
        Log.Info(e.Nearby ? $"{e.Player.Name}: {e.Enemies.Count} near, the first at {e.Enemies[0].Distance:0} m" : $"{e.Player.Name}: clear"));

    // A window that stays shut in a fight, and says so when enemies are only near.
    private bool MayOpen(Player player)
    {
        if (player.IsInCombat) return false;
        if (player.EnemiesNearby == true) Log.Info("Careful, something is close.");
        return true;
    }
}
#line default
}
