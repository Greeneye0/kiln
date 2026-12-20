// Made by tools/docs-site/snippets.py from docs/kiln/modding/game-input.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_game_input_1
{
    using Kiln;
#line 18 "docs/kiln/modding/game-input.md"


public sealed class HoldToRepeat : Mod
{
    private IDisposable? _repeat;
    private uint _world;

    public override void OnLoad() => Client.Tick += (in TickInfo t) =>
    {
        if (!GameInput.Available || Client.ClientWorldSession == _world) return;
        _world = Client.ClientWorldSession;   // a Repeat ends with its world: one per world
        _repeat = GameInput.Repeat(GameAction.PrimaryAttack, TimeSpan.FromMilliseconds(100));
    };
}
#line default
}

namespace DocSnippets.docs_modding_game_input_2
{
    public sealed class GameInputSettings { public bool HoldToAttack { get; set; } }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
            IDisposable? _repeat, _watch;
            var _heldMelee = false;
            var intervalMs = 100;
            var config = new GameInputSettings();
#line 42 "docs/kiln/modding/game-input.md"
_repeat = GameInput.Repeat(GameAction.PrimaryAttack, TimeSpan.FromMilliseconds(intervalMs),
    whileHeld: () => config.HoldToAttack && GameInput.IsHeld(GameAction.PrimaryAttack) && _heldMelee);

_watch = GameInput.OnSample((ref GameInputSample s) => _heldMelee = s.HeldKind == ActionKind.Melee);
#line default
        }
    }
}

namespace DocSnippets.docs_modding_game_input_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
            IDisposable? _bow;
#line 51 "docs/kiln/modding/game-input.md"
_bow = GameInput.OnSample((ref GameInputSample s) =>
{
    if (s.HeldKind == ActionKind.Bow && s.BowFullyDrawn && s.IsHeld(GameAction.PrimaryAttack))
        s.Release(GameAction.PrimaryAttack);   // the shot leaves; still holding draws the next one
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_game_input_4
{
    using static DocSnippets.docs_modding_game_input_4.Stubs;
    internal static class Stubs
    {
        public static ItemId? myWand => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 64 "docs/kiln/modding/game-input.md"
if (GameInput.WasPressed(GameAction.Dodge)) Log.Info("dodge went down at the last sample");
bool aiming = GameInput.IsHeld(GameAction.SecondaryAttack);
bool wandInHand = GameInput.HeldItem == myWand;  // ItemId? of the item in hand, null when nothing is held
#line default
        }
    }
}

namespace DocSnippets.docs_modding_game_input_5
{
    using System.Numerics;
    using Kiln;
#line 83 "docs/kiln/modding/game-input.md"



public sealed class Combo : Mod
{
    // one player for the mod's life, kept in a field (a player nothing refers to is ended when it is collected); made at
    // the first use where game input is available (a client with a local player), ended when the mod unloads
    private GameInputPlayer? _player;
    private GameInputPlayer? Player => _player ??= GameInput.Available ? GameInput.Play() : null;

    // light, light, heavy: two taps, then a hold past 0.25 s and its release
    public async Task LightLightHeavy()
    {
        if (Player is not { } p) return;
        if (!(await p.Press(GameAction.PrimaryAttack)).Ok) return;  // refused: a menu open, no world ...
        await Task.Delay(350);
        if (!(await p.Press(GameAction.PrimaryAttack)).Ok) return;
        await Task.Delay(350);
        var heavy = p.Hold(GameAction.PrimaryAttack);
        await Task.Delay(500);
        _ = await p.Release(GameAction.PrimaryAttack);  // the hold's own answer says how it went
        var result = await heavy;
        if (!result.Ok) Log.Info($"the heavy attack did not play: {result.Reason}");
    }

    // a dodge backwards (the movement stick held back while dodge is down), then the weapon special
    public async Task DodgeBackAndSpecial()
    {
        if (Player is not { } p) return;
        var dodge = await p.Press(GameAction.Dodge, new Vector2(0f, -1f), samples: 2);
        if (!dodge.Ok) Log.Info($"no dodge: {dodge.Reason}");
        else if (await p.Press(GameAction.Special) is { Ok: false } special) Log.Info($"no special: {special.Reason}");
    }

    // the hotbar: slot 4 (0 is the first), or one slot on like a wheel notch
    public async Task<bool> SlotFour() => Player is { } p && (await p.SelectSlot(3)).Ok;
    public async Task<bool> NextSlot() => Player is { } p && (await p.StepSlot(1)).Ok;
}
#line default
}

namespace DocSnippets.docs_modding_game_input_6
{
    public sealed partial class Snippet : Mod
    {
#line 130 "docs/kiln/modding/game-input.md"
public async Task CastOnce(GameInputPlayer player, TimeSpan charge)
{
    var aim = player.Hold(GameAction.SecondaryAttack);
    await Task.Delay(300);                               // the staff comes up
    var cast = player.Hold(GameAction.PrimaryAttack);
    await Task.Delay(charge);                            // the staff's charge time, and a little more
    _ = await player.Release(GameAction.PrimaryAttack);
    _ = await player.Release(GameAction.SecondaryAttack);  // lowers it, also when the player's aim is set to toggle
    var (aimed, held) = (await aim, await cast);
    if (!aimed.Ok || !held.Ok) Log.Info($"no cast: {aimed.Reason} {held.Reason}");
}
#line default
    }
}

namespace DocSnippets.docs_modding_game_input_7
{
    public sealed partial class Snippet : Mod
    {
#line 147 "docs/kiln/modding/game-input.md"
public async Task<bool> ThirdSpell(GameInputPlayer player) => (await player.SelectAmmo(2)).Ok;
public async Task<bool> NextSpell(GameInputPlayer player) => (await player.StepAmmo(1)).Ok;  // while aiming only
#line default
    }
}
