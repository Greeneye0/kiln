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
#line 176 "docs/kiln/services/client-game-input.md"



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
