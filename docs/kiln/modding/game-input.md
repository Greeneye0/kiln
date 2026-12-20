# Game input: hold-to-repeat and other action tricks (GameInput)

`GameInput` (Kiln.Client, since Kiln 0.2.0-dev.31.30, mod API 0.2.28) reads the local player's game actions where the
game client has already resolved its own input, and lets a mod press or release an action for one input sample. The
player's own key bindings and controller work unchanged, the game's menus and chat are respected, and Kiln's own UI and
an unfocused window stop it. Since 0.2.0-dev.33.18 a mod can also play inputs from its own code with
[`GameInput.Play`](#play-inputs-from-code-since-020-dev3318): holds with a real release, a dodge in a direction, the hotbar
slot, the weapon special, each with a result, and unfocused when it asks. Reference and rules:
[../services/client-game-input.md](../services/client-game-input.md).

> **Not checked in a real game yet.** It is a supported API on the supported game clients, covered by host tests, C#
> tests and read-only tests of the game's code; a real game has not confirmed it (plays, since 0.2.0-dev.33.18, least of
> all). Tell us what you see.

## Hold to repeat light attacks, in about ten lines

```csharp
using Kiln;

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
```

While the player holds the light attack with any input it is bound to, the game sees a short press every 100 ms instead
of one long hold: light attacks instead of the heavy attack. Letting go stops it. A `Repeat` belongs to the world of its
first sample and ends when that world does (and when the mod unloads, or when you dispose it), which is why the example
starts one at the first client tick of each world.

Only for melee weapons, with your mod's own switch:

```csharp
_repeat = GameInput.Repeat(GameAction.PrimaryAttack, TimeSpan.FromMilliseconds(intervalMs),
    whileHeld: () => config.HoldToAttack && GameInput.IsHeld(GameAction.PrimaryAttack) && _heldMelee);

_watch = GameInput.OnSample((ref GameInputSample s) => _heldMelee = s.HeldKind == ActionKind.Melee);
```

## A bow that releases itself when fully drawn

```csharp
_bow = GameInput.OnSample((ref GameInputSample s) =>
{
    if (s.HeldKind == ActionKind.Bow && s.BowFullyDrawn && s.IsHeld(GameAction.PrimaryAttack))
        s.Release(GameAction.PrimaryAttack);   // the shot leaves; still holding draws the next one
});
```

`BowFullyDrawn` is the game's own test: its draw has lasted the charge duration it took when the draw started, which
already includes the player's skills and any `ActionSpeed` multiplier (Kiln.Combat).

## Reading only

```csharp
if (GameInput.WasPressed(GameAction.Dodge)) Log.Info("dodge went down at the last sample");
bool aiming = GameInput.IsHeld(GameAction.SecondaryAttack);
bool wandInHand = GameInput.HeldItem == myWand;  // ItemId? of the item in hand, null when nothing is held
```

`SecondaryAttack` is the aim: with a bow, a staff or a wand in hand it reads the right mouse button (since
0.2.0-dev.33.22; before, only the game's other aim key, Q by default).

Reads work from any thread and never throw: false (or a null `HeldItem`) where game input is unavailable, and when the
last sample is older than 250 ms (a loading screen, the main menu). `HeldItem` (since 0.2.0-dev.32.17) is the game's own
held item on your PC, any item, without asking the server; `Items.Get(id)` gives its name.

## Play inputs from code (since 0.2.0-dev.33.18)

`GameInput.Play()` gives a `GameInputPlayer`. Each call queues one step and answers with a `GameInputResult` when the
game has it (or why not). What the game sees is what a real key held that long gives: a short press is a tap, a hold
past the game's hold time adds its hold input, and letting go sends its release.

```csharp
using System.Numerics;
using Kiln;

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
```

### Aim and cast

Hold `SecondaryAttack` to aim the bow, staff or wand in hand, as the right mouse button does (since 0.2.0-dev.33.22), and
hold `PrimaryAttack` while aiming. A staff casts when the button is still down at the end of its charge, so a short press
casts nothing:

```csharp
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
```

Choose the staff's spell first with `SelectAmmo` (since 0.2.0-dev.33.22, mod API 0.2.70): its place in the list the game
shows, 0 for the first, as the number keys do while aiming. With a bow in hand it is the arrow, with a fishing rod the bait.

```csharp
public async Task<bool> ThirdSpell(GameInputPlayer player) => (await player.SelectAmmo(2)).Ok;
public async Task<bool> NextSpell(GameInputPlayer player) => (await player.StepAmmo(1)).Ok;  // while aiming only
```

The list is the player's own, in the order they sort it by, so the same place can be another spell for someone else. `Ok`
says the game got the input; it ignores a place past the list's end.

### Good to know about plays

- **Results.** `result.Ok`, or `result.Refusal` and `result.Reason`: a closed gate (a menu, Kiln's UI), `NoPlayer` (no
  world yet), `Unsupported` (this game build lacks it: the special's names, the stick, the hotbar's or the spell's input), `Blocked`
  (another mod's tool mode keeps that input), `Down` (a second hold of the same action: release it first), and more
  ([the list](../services/client-game-input.md#plays-since-020-dev3318)).
- **Nothing gets stuck.** Opening a menu, leaving the world, disposing the player or unloading your mod lets go of
  everything it holds at once; so does dropping the player without disposing it, once .NET collects it. Keep it in a
  field for as long as you use it.
- **Answers arrive off the game's main thread**: `await` them; never `.Result` or `.Wait()` inside a handler.
- **Unfocused, on purpose.** `GameInput.Play(GameInputOptions.WhileUnfocused)` (and
  `GameInput.OnSampleWith(handler, GameInputOptions.WhileUnfocused)`) keep working while the game window is not in front, for
  automation a player starts on purpose. Menus, Kiln's UI and the main menu still stop it, and the keyboard itself is
  never read unfocused. Not tried in a game yet: the game's code keeps sampling input in the background, but how often
  it steps there was not measured.

## Good to know

- Handlers and `whileHeld` run on the game's main thread about 60 times a second, inside the game's input step. Keep
  them short: no waiting, no file or network work.
- `Press` and `Release` work only inside the handler that got the sample. Handlers run in the order they subscribed;
  the later `Press` or `Release` of the same action wins.
- Nothing runs while a game menu, the inventory, the map, the chat, Kiln's menu or a Kiln window has the input, or while
  the game window is not in front (unless you asked for `GameInputOptions.WhileUnfocused`). Reading still works there (the
  game's answer is "not held").
- Multiplayer: the presses are the local player's own input and go to the host or server like the player's own; the
  server still decides. Each player's setting is their own; nothing needs syncing.
- Test it: `GameInput` is client-only and has no Kiln.TestKit fake ([unit-tests.md](unit-tests.md)); keep the logic in
  a plain method you can test without it.
