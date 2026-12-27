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
    using static DocSnippets.docs_modding_game_input_3.Stubs;
    internal static class Stubs
    {
        public static bool InTheAir() => false;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 53 "docs/kiln/modding/game-input.md"
GameInput.TapOrHold(new()
{
    Source = [GameAction.Jump, GameAction.Glide],
    Tap = [GameAction.Jump],
    Hold = [GameAction.Glide],
    When = () => InTheAir(),   // your own test: is the player in the air?
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_game_input_4
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
            IDisposable? _bow;
#line 71 "docs/kiln/modding/game-input.md"
_bow = GameInput.OnSample((ref GameInputSample s) =>
{
    if (s.HeldKind == ActionKind.Bow && s.BowFullyDrawn && s.IsHeld(GameAction.PrimaryAttack))
        s.Release(GameAction.PrimaryAttack);   // the shot leaves; still holding draws the next one
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_game_input_5
{
    using static DocSnippets.docs_modding_game_input_5.Stubs;
    internal static class Stubs
    {
        public static ItemId? myWand => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 84 "docs/kiln/modding/game-input.md"
if (GameInput.WasPressed(GameAction.Dodge)) Log.Info("dodge went down at the last sample");
bool aiming = GameInput.IsHeld(GameAction.SecondaryAttack);
bool wandInHand = GameInput.HeldItem == myWand;  // ItemId? of the item in hand, null when nothing is held
#line default
        }
    }
}

namespace DocSnippets.docs_modding_game_input_6
{
    using System.Numerics;
    using Kiln;
#line 109 "docs/kiln/modding/game-input.md"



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

    // what this player still keeps down (a Press not yet up, a Hold not yet released), and the slot the game has selected
    public bool StillBlocking => Player is { } p && p.IsHeld(GameAction.Block);
    public static int? Slot => GameInput.HotbarSlot;  // 0..15, null where Kiln has no read (a server, no world yet)
}
#line default
}

namespace DocSnippets.docs_modding_game_input_7
{
    public sealed partial class Snippet : Mod
    {
#line 168 "docs/kiln/modding/game-input.md"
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

namespace DocSnippets.docs_modding_game_input_8
{
    public sealed partial class Snippet : Mod
    {
#line 185 "docs/kiln/modding/game-input.md"
public async Task<bool> ThirdSpell(GameInputPlayer player) => (await player.SelectAmmo(2)).Ok;
public async Task<bool> NextSpell(GameInputPlayer player) => (await player.StepAmmo(1)).Ok;  // while aiming only
#line default
    }
}

namespace DocSnippets.docs_modding_game_input_9
{
    public sealed partial class Snippet : Mod
    {
#line 202 "docs/kiln/modding/game-input.md"
// what is nocked, and everything this bow can shoot, in the game's order
public void ShowArrows()
{
    var ammo = GameInput.Ammo;
    if (!ammo.Known) return;  // a server, or a build Kiln cannot read the list on
    if (ammo.Selected is { } nocked) Log.Info($"nocked: {nocked.DisplayName} x{nocked.Count}");
    for (var i = 0; i < ammo.Count; i++) Log.Info($"[{i}] {ammo[i].DisplayName} x{ammo[i].Count}");
}

// pick by item: its place in that list now
public async Task<bool> Nock(GameInputPlayer player, ItemId arrow)
{
    var r = await player.SelectAmmoItem(arrow);
    if (r.Refusal == GameInputRefusal.NotListed) Log.Info("the player carries none of it for this bow");
    return r.Ok;
}

// notice a change: the read returns the same list object until something in it changes
private PlayerAmmo? _seen;
public void Poll()
{
    var now = GameInput.Ammo;
    if (ReferenceEquals(now, _seen)) return;
    _seen = now;
    Log.Info(now.ToString());
}
#line default
    }
}

namespace DocSnippets.docs_modding_game_input_10
{
    using static DocSnippets.docs_modding_game_input_10.Stubs;
    internal static class Stubs
    {
        public static ItemId fireArrow => default!;
        public static ItemId cursedArrow => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 250 "docs/kiln/modding/game-input.md"
// a fire arrow: two more per shot and half again the damage; nobody may choose the cursed one
if (Capabilities.Is("combat.release"))  // off on a joined client or a build without the shot's hook
    Combat.OnRelease((ref ReleaseEvent e) =>
    {
        if (e.Ammo == fireArrow && e.IsOwnProjectile && !e.IsSkillGated) e.Count = e.GameCount + 2;
    });
if (Capabilities.Is("combat.damage_calc"))
    Combat.OnDamageCalculated((ref DamageCalculation hit) =>
    {
        if (hit.Ammunition == fireArrow) hit.Amount = (int)(hit.Amount * 1.5f);
    });
Events.On<PlayerSelectingAmmoEvent>(e =>
{
    if (e.Item == cursedArrow && e.CanCancel) e.Cancel();
});
#line default
        }
    }
}
