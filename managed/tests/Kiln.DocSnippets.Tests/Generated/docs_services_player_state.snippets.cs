// Made by tools/docs-site/snippets.py from docs/kiln/services/player-state.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_player_state_3
{
    using static DocSnippets.docs_services_player_state_3.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 93 "docs/kiln/services/player-state.md"
if (Capabilities.Is("players.aim") && Capabilities.Is("players.positions")
    && Capabilities.Is("queries.voxel_ray") && Capabilities.Is("queries.ground")
    && Players.AimPoint(player, 30) is { OnGround: true } aim)
    Log.Info($"{player} aims at {aim.Position}, {aim.Distance:F1} m away");   // e.g. Explosions.Explode(aim.Position, ...)
#line default
        }
    }
}

namespace DocSnippets.docs_services_player_state_4
{
#line 179 "docs/kiln/services/player-state.md"
public sealed class SteepGroundJump : Mod
{
    private IDisposable? _jump;

    public override void OnLoad()
    {
        if (!Capabilities.Is("players.jump_selection")) return;
        _jump = Players.OnJumpSelecting((ref JumpSelection jump) =>
        {
            if (jump.Chosen == JumpType.Mountain)
                jump.Chosen = JumpType.Default;
        });
    }

    public override void OnUnload() => _jump?.Dispose();
}
#line default
}

namespace DocSnippets.docs_services_player_state_6
{
    using static DocSnippets.docs_services_player_state_6.Stubs;
    internal static class Stubs
    {
        public static Player player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 302 "docs/kiln/services/player-state.md"
using var stun = player.HoldActionsWith(
    PlayerActions.All,
    new PlayerActionHoldOptions { InProgress = PlayerActionHoldInProgress.Cut });
#line default
        }
    }
}
