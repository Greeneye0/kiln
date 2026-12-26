// Made by tools/docs-site/snippets.py from docs/kiln/services/client-game-input.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_client_game_input_1
{
    using Kiln;
    using static DocSnippets.docs_services_client_game_input_1.Stubs;
    internal static class Stubs
    {
        public static bool holdToRepeat => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 38 "docs/kiln/services/client-game-input.md"


if (!GameInput.Available) { Log.Info(Capabilities.Why("client.game_input")); return; }

// Hold left mouse with a melee weapon: light attacks every 120 ms instead of the heavy attack.
var repeat = GameInput.Repeat(GameAction.PrimaryAttack, TimeSpan.FromMilliseconds(120),
    () => GameInput.IsHeld(GameAction.PrimaryAttack) && holdToRepeat);

// A bow that lets go by itself once fully drawn (the player keeps holding to draw the next one).
var autoRelease = GameInput.OnSample((ref GameInputSample s) =>
{
    if (s.HeldKind == ActionKind.Bow && s.BowFullyDrawn && s.IsHeld(GameAction.PrimaryAttack))
        s.Release(GameAction.PrimaryAttack);
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_client_game_input_2
{
    using System.Numerics;
    using Kiln;
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 231 "docs/kiln/services/client-game-input.md"



using var player = GameInput.Play();

// A heavy attack: hold past the game's hold time (0.25 s for the main hand), then let go.
var heavy = player.Hold(GameAction.PrimaryAttack);
await Task.Delay(400);
_ = await player.Release(GameAction.PrimaryAttack);  // answered with the hold, at the same sample
var held = await heavy;                              // the hold's answer comes when it ends
if (!held.Ok) Log.Info($"heavy attack: {held.Reason}");

// A dodge to the left (the movement stick held left while Evade is down), then the third hotbar slot.
var dodge = await player.Press(GameAction.Dodge, new Vector2(-1f, 0f), samples: 2);
if (!dodge.Ok) Log.Info($"dodge: {dodge.Reason}");
if (await player.SelectSlot(2) is { Ok: false } slot) Log.Info($"slot: {slot.Reason}");
#line default
        }
    }
}

namespace DocSnippets.docs_services_client_game_input_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 364 "docs/kiln/services/client-game-input.md"
if (GameInput.Movement is { } m) Log.Info($"the player pushes {m.Player}, the game goes on with {m.Game}");
#line default
        }
    }
}

namespace DocSnippets.docs_services_client_game_input_4
{
    using static DocSnippets.docs_services_client_game_input_4.Stubs;
    internal static class Stubs
    {
        public static bool InTheAir() => false;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 379 "docs/kiln/services/client-game-input.md"
var split = GameInput.TapOrHold(new()
{
    Source = [GameAction.Jump, GameAction.Glide],   // what the jump key carries in the air
    Tap = [GameAction.Jump],                        // let go quickly: a jump
    Hold = [GameAction.Glide],                      // keep it down: the glider
    TapGap = TimeSpan.FromMilliseconds(200),        // the game takes a new jump only 200 ms after the last
    When = () => InTheAir(),
    Decided = d => Log.Info($"{d}"),
});
// split.Dispose() when the mod switches it off
#line default
        }
    }
}
