// SPDX-License-Identifier: MIT
// Kiln.GameInput: the local player's game actions where the game client has resolved its own input (kiln.client.game_input,
// native/core/abi/services/kiln_client_game_input.h; docs/kiln/services/client.md "Game input"). Since Kiln
// 0.2.0-dev.31.30 (mod API 0.2.28). The public surface is the one settled for the Combat And Attack Tweaks author (the
// preview SDK 0.2.0-dev.31.30-preview.1): GameAction, GameInputHandler, GameInputSample and GameInput, member for member.
// Since 0.2.0-dev.33.18 (v3, kiln#351): GameInputOptions (subscriptions and plays that also run unfocused), GameInputPlayer
// (presses, holds, releases, a direction and the action bar's slot from a mod's own code) and GameInputResult. Since
// 0.2.0-dev.33.22 (kiln#359): GameInputPlayer.SelectAmmo and StepAmmo (the staff's spell, the bow's arrow).
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The game's own digital actions, after its rebinding and controller mapping, decoded from the local player's
/// input record. Append only. Since Kiln 0.2.0-dev.31.30 (mod API 0.2.28).</summary>
/// <remarks>Each action is a set of the game's <c>keen::ecs::PlayerInputType</c> bits in the record's digital input
/// (docs/re/game-input.md): the bits that mean its input is down, and the bits the game derives from it (tap, hold,
/// release), which <see cref="GameInputSample.Press"/> and <see cref="GameInputSample.Release"/> clear.</remarks>
public enum GameAction
{
    /// <summary>Light attack / fire (left mouse by default): the game's <c>MainhandAction</c> and
    /// <c>RangedCombatShoot</c> (with its tap); a long hold makes the game add <c>MainhandAction_Hold</c>, its heavy
    /// attack, which a press for one sample does not.</summary>
    PrimaryAttack,
    /// <summary>Aim, as the right mouse button does by default with a bow, a staff or a wand in hand.</summary>
    /// <remarks>With keyboard and mouse and one of those in hand it is the game's <c>Block</c>, the input that aims them
    /// there (<see cref="GameInputSample.IsHeld"/> also reads the game's other aim key, <c>RangedCombatArm</c>, and
    /// <see cref="Block"/> reads as held too while <c>Block</c> is down). With a controller, or with anything else in hand, it
    /// is <c>RangedCombatArm</c>. While Kiln presses it, and as it lets go, the input is as held even when the player set it
    /// to toggle (a press of <see cref="Block"/> too), so a release always ends the aim. Before Kiln 0.2.0-dev.33.22 it was
    /// <c>RangedCombatArm</c> everywhere, which with a wand in hand draws the ranged slot's bow or staff.</remarks>
    SecondaryAttack,
    /// <summary>Block (the game's <c>Block</c>).</summary>
    Block,
    /// <summary>Dodge (the game's <c>Evade</c>).</summary>
    Dodge,
    /// <summary>Jump (the game's <c>Jump</c>).</summary>
    Jump,
    /// <summary>Interact (the game's <c>ContextualAction</c>, with its tap and hold).</summary>
    Interact,
    /// <summary>Sneak (the game's <c>Sneak</c>): the key as held, before the game's own sneak toggle setting. Character
    /// flight sinks while it is held. Since Kiln 0.2.0-dev.32.37.</summary>
    Sneak,
    /// <summary>Sprint (the game's <c>Sprint</c>): the key as held. Character flight is faster while it is held. Since Kiln
    /// 0.2.0-dev.33.4.</summary>
    Sprint,
    /// <summary>Weapon special (the game's <c>SpecialAbility</c>, with its tap and hold): the held weapon's special skill.
    /// A build whose reflection lacks these names never reads it as held, and a press there changes nothing (a
    /// <see cref="GameInputPlayer"/> step answers <see cref="GameInputRefusal.Unsupported"/>). Since Kiln
    /// 0.2.0-dev.33.18.</summary>
    Special,
    /// <summary>Glide (the game's <c>Glider</c>): opens the glider in the air. A shared key or button produces
    /// <see cref="Jump"/> and this on the same press (<see cref="GameInput.TapOrHold"/> tells them apart). A build whose
    /// reflection lacks the name never reads it as held, and a press there changes nothing (a
    /// <see cref="GameInputPlayer"/> step answers <see cref="GameInputRefusal.Unsupported"/>). Since Kiln 1.0.</summary>
    Glide,
    /// <summary>The right mouse button and the controller's aim trigger as themselves, whatever is in the hand. Since Kiln
    /// 1.0.</summary>
    /// <remarks>With keyboard and mouse it is the input of the game's <c>Block</c> binding (the right mouse button unless
    /// the player moved it), with a controller the game's <c>RangedCombatArm</c> (the trigger); decided at each sample.
    /// Unlike <see cref="SecondaryAttack"/> it does not change with the item, and unlike <see cref="Block"/> it is the
    /// trigger on a controller: read it to aim something of your own. Once the game has used a press to cancel an action it
    /// reads as up until the next press. It reads the input and does not take it from the game;
    /// <see cref="GameInputSample.Release"/> or a hold does, and then the item's own block or aim does not happen either. A
    /// build whose reflection lacks the input record's device never reads it as held, and a <see cref="GameInputPlayer"/>
    /// step there answers <see cref="GameInputRefusal.Unsupported"/>. A server reads a player's with
    /// <c>PlayerStates.InputOf</c> (Kiln.Players, <c>PlayerInputButtons.SecondaryButton</c>).</remarks>
    SecondaryButton,
}

/// <summary>The local player's movement input at the newest client step (<see cref="GameInput.Movement"/>): right and
/// forward positive, each -1..1, from where the camera looks. Since Kiln 1.0.</summary>
/// <param name="Player">What the player's keys and controller say.</param>
/// <param name="Game">What the game gets: the same, or what a mod put there (a movement share, a
/// <see cref="GameInputPlayer"/> step's direction).</param>
/// <param name="Shared">A movement share (<c>GameInput.Share</c> with <c>GameInputChannels.Movement</c>) wrote
/// <paramref name="Game"/>.</param>
public readonly record struct GameMovement(Vector2 Player, Vector2 Game, bool Shared);

/// <summary>What <see cref="GameInput.TapOrHold"/> decided. Since Kiln 1.0.</summary>
public enum GameTapOrHoldDecision
{
    /// <summary>Let go before <see cref="GameTapOrHoldOptions.HoldTime"/>.</summary>
    Tap = 1,
    /// <summary>Still down at <see cref="GameTapOrHoldOptions.HoldTime"/>.</summary>
    Hold = 2,
}

/// <summary>What <see cref="GameInput.TapOrHold"/> watches and what it does with the decision. Since Kiln 1.0.</summary>
public sealed class GameTapOrHoldOptions
{
    /// <summary>The input: these actions newly down together at one step (one key or button can be bound to several, as
    /// jump and glide are by default on a controller; give both). At least one.</summary>
    public required IReadOnlyCollection<GameAction> Source { get; init; }

    /// <summary>Pressed for the game when it was a tap; may be empty.</summary>
    public IReadOnlyCollection<GameAction> Tap { get; init; } = [];

    /// <summary>Pressed for the game when it was a hold; may be empty.</summary>
    public IReadOnlyCollection<GameAction> Hold { get; init; } = [];

    /// <summary>How long it must stay down to be a hold. Default 250 ms; at most 10 s.</summary>
    public TimeSpan HoldTime { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>A tap is sent only once the <see cref="Tap"/> actions have been up this long (the game ignores a second
    /// jump within 200 ms). Default: at once. At most 10 s.</summary>
    public TimeSpan TapGap { get; init; }

    /// <summary>Asked at each step, except while the player still keeps a decided hold down: false leaves the input to the
    /// game. Null: always. Runs on the game's main thread; keep it short. One that throws answers false.</summary>
    public Func<bool>? When { get; init; }

    /// <summary>Told each decision, on the game's main thread, at the step the press is sent.</summary>
    public Action<GameTapOrHoldDecision>? Decided { get; init; }
}

/// <summary>Where a <see cref="GameInput"/> sample stands: open, or the gate that is closed. Since Kiln
/// 0.2.0-dev.33.18.</summary>
/// <remarks>The values of kiln.client.game_input's <c>KILN_GAME_INPUT_GATE_*</c>. When several gates are closed, the first
/// of <see cref="NotPlaying"/>, <see cref="KilnUi"/>, <see cref="GameMenu"/> and <see cref="Unfocused"/> is the one
/// named.</remarks>
public enum GameInputGate
{
    /// <summary>Every gate is open: a world in play, the in-game HUD, no Kiln UI with the input, the game window in the
    /// foreground.</summary>
    Open = 0,
    /// <summary>No world in play (the main menu, a loading screen).</summary>
    NotPlaying = 1,
    /// <summary>A game screen other than the in-game HUD has the input (menus, inventory, map, chat, dialogs).</summary>
    GameMenu = 2,
    /// <summary>Kiln's menu or a Kiln window has the input.</summary>
    KilnUi = 3,
    /// <summary>The game window is not the foreground window. Only <see cref="GameInputOptions.WhileUnfocused"/> runs
    /// here.</summary>
    Unfocused = 4,
    /// <summary>Kiln's screen state is not available here (kiln-ui missing, or its screens off on this game build): never
    /// open.</summary>
    Unknown = 5,
}

/// <summary>What a <see cref="GameInput"/> subscription or <see cref="GameInputPlayer"/> asks for beyond the default.
/// Since Kiln 0.2.0-dev.33.18.</summary>
[Flags]
public enum GameInputOptions
{
    /// <summary>The default: only while every gate is open (<see cref="GameInputGate.Open"/>).</summary>
    None = 0,
    /// <summary>Also while the only closed gate is <see cref="GameInputGate.Unfocused"/> (the game window is not in the
    /// foreground). Every other gate still closes it: no world in play, a game screen, Kiln's UI.</summary>
    /// <remarks>Explicit, per subscription or player: what runs unfocused is the mod's own code, never the keyboard's (Kiln
    /// key handlers bound to real keys keep the focus gate, and so do <see cref="GameInput.Repeat"/> and the subscriptions
    /// made without it). Any mod may ask. Read from the game's code only, not seen in a game: its input writer has no focus
    /// test (only the keyboard, mouse and pad stop reaching it), so samples keep coming unfocused; how often the game steps
    /// while in the background was not measured.</remarks>
    WhileUnfocused = 1,
}

/// <summary>Why a <see cref="GameInputPlayer"/> step did not play (<see cref="GameInputResult.Refusal"/>). Since Kiln
/// 0.2.0-dev.33.18.</summary>
public enum GameInputRefusal
{
    /// <summary>Not refused: played.</summary>
    None = 0,
    /// <summary>A gate is closed (<see cref="GameInputResult.Gate"/> says which; <see cref="GameInputGate.Unfocused"/>
    /// for a player made without <see cref="GameInputOptions.WhileUnfocused"/>). A step that was down ends there.</summary>
    Gate = 1,
    /// <summary>A sample of it was not written: the game skipped its input writer for a step (blocked input) while the step
    /// was down, so Kiln took its input back out of that step's message.</summary>
    Skipped = 2,
    /// <summary>The game did not get what the step asked for: the record changed under it before the game's input message
    /// sent it, or another <see cref="GameInputPlayer"/> kept the action down at that sample (two players of one action are
    /// two keys bound to it: down wins over the other's release) or selected another slot (or spell) at it.</summary>
    Changed = 3,
    /// <summary>No local player in a live client world, or it changed (a respawn as a new entity). In a live client world
    /// that has no player yet the step waits about a second for one first (since 0.2.0-dev.33.24).</summary>
    NoPlayer = 4,
    /// <summary>The client world ended.</summary>
    WorldEnded = 5,
    /// <summary>The player was disposed (or finalized: dropped without disposing it), or its mod unloaded, first.</summary>
    Ended = 6,
    /// <summary>Not on this game build: the action's names (<see cref="GameAction.Special"/>), the movement stick (row
    /// <c>client.game_input_stick</c>), the action bar's selection input (row <c>client.actionbar_hold</c>) or the input of
    /// <see cref="GameInputPlayer.SelectAmmo"/>.</summary>
    Unsupported = 7,
    /// <summary>A hold keeps it from the game: Kiln.ToolInput (another mod's tool mode) releases that action or holds the
    /// action bar now.</summary>
    Blocked = 8,
    /// <summary><see cref="GameInputPlayer.Press(GameAction, int)"/> or <see cref="GameInputPlayer.Hold(GameAction)"/> of
    /// an action this player holds down: <see cref="GameInputPlayer.Release"/> it first.</summary>
    Down = 9,
    /// <summary><see cref="GameInputPlayer.Release"/> of an action this player does not hold down.</summary>
    NotDown = 10,
    /// <summary>The game's input record could not be read or written.</summary>
    Fault = 11,
    /// <summary><c>play.SelectAmmoItem(ItemId)</c> (Kiln.Ui's <c>GameInputAmmo</c>) of an item that is not in the list the game
    /// shows for the item in hand now (<c>GameInput.Ammo</c>), or no list has been read yet. Nothing was sent. Since Kiln
    /// 0.2.0-dev.33.23 (mod API 0.2.71).</summary>
    NotListed = 12,
}

/// <summary>Called for each input sample of the local player (<see cref="GameInput.OnSample"/>), on the game's main
/// thread inside its input writer. Since Kiln 0.2.0-dev.31.30 (mod API 0.2.28).</summary>
/// <param name="sample">The sample: read it, and <see cref="GameInputSample.Press"/> or
/// <see cref="GameInputSample.Release"/> actions for it. Valid only during the call.</param>
public delegate void GameInputHandler(ref GameInputSample sample);

/// <summary>One input sample of the local player, in the game's input writer, after the game resolved it. Since Kiln
/// 0.2.0-dev.31.30 (mod API 0.2.28).</summary>
/// <remarks>A sample lives for one <see cref="GameInputHandler"/> call: <see cref="Press"/> and <see cref="Release"/>
/// outside it throw <see cref="InvalidOperationException"/>, and a default instance reads as nothing held.</remarks>
public unsafe ref struct GameInputSample
{
    private readonly GameInputNative.Sample* _sample;

    internal GameInputSample(GameInputNative.Sample* sample) => _sample = sample;

    /// <summary>The local player.</summary>
    public EntityId Player => _sample != null ? new EntityId(_sample->Player) : EntityId.None;

    /// <summary>The <see cref="ActionKind"/> of the held item (Melee, Bow, Tool), or null.</summary>
    /// <remarks>From Kiln's item catalog: the equipment slot MeleeWeapon is Melee and Tool is Tool (the axes; the game puts
    /// its fishing rods, instruments and camera in that slot too, so they read Tool as well); a BuildTool item that digs
    /// (the game's HasPIDE and IsTerraformer flags: pickaxes) is Tool too, since Kiln 0.2.0-dev.31.34; a RangeWeapon is Bow
    /// when the game's ranged weapon state holds it as a bow (or, before the game has it there, when its name says Bow).
    /// The Construction Hammer, blueprints, water containers, staffs, wands, spells and everything else are null. On a
    /// server this game joined, the catalog is empty and it was always null before Kiln 0.2.0-dev.33.22; since then the
    /// game's own item registry answers there.</remarks>
    public ActionKind? HeldKind =>
        _sample != null && _sample->HeldKind is >= (int)ActionKind.Melee and <= (int)ActionKind.Tool ? (ActionKind)_sample->HeldKind : null;

    /// <summary>The item the local player holds, or null when nothing is held. Since 0.2.0-dev.32.17.</summary>
    /// <remarks>The game's own held item at this sample (the id its input writer looks up for the step), of any kind, not
    /// only the weapons and tools <see cref="HeldKind"/> names; Kiln.Items (<c>Items.Get</c>) gives its name and details.
    /// Read on the game client at the same place and under the same capability row as <see cref="HeldKind"/>
    /// (<c>client.game_input</c>); a default instance reads null.</remarks>
    public ItemId? HeldItem => _sample != null && _sample->HeldItem != 0 ? new ItemId(_sample->HeldItem) : null;

    /// <summary>A bow draw has reached its effective charge duration (ActionSpeed included).</summary>
    /// <remarks>The game's own test: its ranged weapon state is AimAndCharge for the held bow, and the client world's
    /// time since the draw started has reached the charge duration the game took at the draw's start (with skills and
    /// <c>ActionSpeed</c>).</remarks>
    public bool BowFullyDrawn => _sample != null && (_sample->Flags & GameInputNative.FlagBowDrawn) != 0;

    /// <summary>The action as the game sampled it (before handlers).</summary>
    /// <param name="action">The action; an unknown value reads as not held.</param>
    public bool IsHeld(GameAction action) => _sample != null && (_sample->Held & GameInputNative.Bit(action)) != 0;

    /// <summary>The sample's gate: <see cref="GameInputGate.Open"/>, or <see cref="GameInputGate.Unfocused"/> at a sample
    /// that asks only the handlers subscribed with <see cref="GameInputOptions.WhileUnfocused"/>. A default instance reads
    /// <see cref="GameInputGate.Unknown"/>. Since Kiln 0.2.0-dev.33.18.</summary>
    public GameInputGate Gate => _sample != null ? (GameInputGate)_sample->Gate : GameInputGate.Unknown;

    /// <summary>Sets <paramref name="action"/> for this sample.</summary>
    /// <remarks>The game sees the action's input down for this sample, without the bits it derives from a hold (so a
    /// press for one sample is a tap, never a heavy attack). The later of <see cref="Press"/> and <see cref="Release"/>
    /// for the same action wins, also across handlers (they run in the order they subscribed).</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not a <see cref="GameAction"/>.</exception>
    /// <exception cref="InvalidOperationException">Outside the sample's own handler call.</exception>
    public void Press(GameAction action)
    {
        var bit = Require(action);
        _sample->Press |= bit;
        _sample->Release &= ~bit;
    }

    /// <summary>Clears <paramref name="action"/> for this sample.</summary>
    /// <remarks>The game sees the action's input up for this sample, and none of the bits it derives from it.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not a <see cref="GameAction"/>.</exception>
    /// <exception cref="InvalidOperationException">Outside the sample's own handler call.</exception>
    public void Release(GameAction action)
    {
        var bit = Require(action);
        _sample->Release |= bit;
        _sample->Press &= ~bit;
    }

    private uint Require(GameAction action)
    {
        var bit = GameInputNative.Bit(action);
        if (bit == 0) throw new ArgumentOutOfRangeException(nameof(action), action, "not a GameAction");
        if (_sample == null || GameInput.Live != (nint)_sample)
            throw new InvalidOperationException("the sample is not live: Press and Release work only inside its GameInput.OnSample handler");
        return bit;
    }
}

/// <summary>Reads and changes the local player's game actions where the game has resolved its own input (rebinding,
/// controllers, menus and focus included). Client only. Handlers run only on the local gameplay path: never while the
/// game's menus, inventory, map or chat or Kiln's UI have input, and never unfocused unless the mod asks
/// (<see cref="GameInputOptions.WhileUnfocused"/>, since 0.2.0-dev.33.18). Kiln always clears synthetic presses that the
/// outbound input message would resend after a skipped writer step. Since Kiln 0.2.0-dev.31.30 (mod API 0.2.28).</summary>
/// <remarks>
/// <para>Where: the game client's local input writer, once per client world step (about 60 a second) on the game's main
/// thread, after the game applied its key bindings, controller mapping and menu handling; Kiln reads there and writes
/// there, before the simulation and the input message use the record. Nothing polls the keyboard.</para>
/// <para>The gates (Kiln's own input state, read at each client world step): a world in play, the game's in-game HUD and
/// no other game screen, neither Kiln's menu nor a Kiln window capturing input, and the game window in the foreground.
/// A subscription or player made with <see cref="GameInputOptions.WhileUnfocused"/> also runs when the foreground window is
/// the only gate closed (<see cref="GameInputSample.Gate"/> reads <see cref="GameInputGate.Unfocused"/> then). Reading
/// (<see cref="IsHeld"/>, <see cref="WasPressed"/>) is not gated: it is the game's own answer.</para>
/// <para>Plays (<see cref="Play"/>, since 0.2.0-dev.33.18): presses, holds and releases with the game's own tap, hold and
/// release inputs, a direction for them, and the action bar's slot, from a mod's own code, each answered with a
/// <see cref="GameInputResult"/>.</para>
/// <para>Multiplayer: the sample is the local player's input, sent to the host or server as the game sends its own; the
/// host or server still decides what happens.</para>
/// <para>Capability row <c>client.game_input</c>. Nothing is hooked until the first use of any member.</para>
/// </remarks>
[ClientOnly]
public static unsafe class GameInput
{
    internal const string Capability = "client.game_input";
    private const int MaxFaults = 5;

    internal static readonly ServiceCapRows Rows = new(GameInputNative.Service, ReportRows);

    static GameInput() => Rows.Ensure();

    // The native sample of the handler call running now on the main thread (0: none): what makes a sample live.
    [ThreadStatic] internal static nint Live;

    /// <summary>A client with a local player, and the game's input sites resolved here (capability <c>client.game_input</c>).</summary>
    public static bool Available =>
        GameInputNative.Members != null && Capabilities.Is(Capability) && Client.IsClient && Client.HasLocalPlayer;

    /// <summary>Whether <paramref name="action"/> was held at the last sample.</summary>
    /// <remarks>The game's own sample of the local player's keys and controller, taken before any handler or
    /// <see cref="GameInputPlayer"/> writes its input into that step, so a mod's presses are never in it (one player's:
    /// <see cref="GameInputPlayer.IsHeld"/>; what the game gets from everyone, since 1.0: <see cref="IsHeldInGame"/>).
    /// Fresh within 250 ms in the live client world; false otherwise, and false where <see cref="Available"/> is false. Any
    /// thread; never throws.</remarks>
    public static bool IsHeld(GameAction action) => TryLast(out var s) && (s.Held & GameInputNative.Bit(action)) != 0;

    /// <summary>Whether <paramref name="action"/> is down in what the game itself gets: held by the player's keys or
    /// controller, or by any mod. Since 1.0.</summary>
    /// <remarks>
    /// <para>The input the game goes on with at the newest client step: the player's keys and controller, plus every mod's
    /// presses and holds (<see cref="OnSample"/> answers, <see cref="Repeat"/>, every <see cref="GameInputPlayer"/>'s
    /// steps), less what a mod releases. So it reads true for another mod's held charge, and false for a key the player
    /// holds that a mod releases.</para>
    /// <para><b>Which read to use.</b> Does the player press it themself: <see cref="IsHeld"/>. Does my own player keep it
    /// down: <see cref="GameInputPlayer.IsHeld"/>. Is the game getting it, whoever presses: this one. Do not use this one
    /// to decide what your own mod presses from what it pressed: it reads itself.</para>
    /// <para>Fresh within 250 ms in the live client world; false otherwise, where <see cref="Available"/> is false, and on a
    /// Kiln before 1.0. Like <see cref="IsHeld"/>, the first use installs game input's hooks. Any thread; never
    /// throws.</para>
    /// </remarks>
    public static bool IsHeldInGame(GameAction action)
    {
        var t = GameInputNative.Members;
        if (t == null || !Capabilities.Is(Capability) || !GameInputNative.HasHeldInGame(t)) return false;
        uint held = 0;
        return t->HeldInGame(&held) == GameInputNative.Ok && (held & GameInputNative.Bit(action)) != 0;
    }

    /// <summary>Whether <paramref name="action"/> went down at the last sample.</summary>
    /// <remarks>Held at the last sample and not at the one before it in the same client world, in the game's own sample
    /// (<see cref="IsHeld"/>: a play's steps are not in it). Any thread; never throws.</remarks>
    public static bool WasPressed(GameAction action) => TryLast(out var s) && (s.Pressed & GameInputNative.Bit(action)) != 0;

    /// <summary>The item the local player held at the last sample, or null. Since 0.2.0-dev.32.17.</summary>
    /// <remarks>The last sample's <see cref="GameInputSample.HeldItem"/>: the game's own held item, fresh within 250 ms in the
    /// live client world. Null when nothing is held, when there is no fresh sample (none yet in this client world, or the
    /// last one older than 250 ms) and where <see cref="Available"/> is false (a dedicated server, capability
    /// <c>client.game_input</c> off). A read is a use of game input, as <see cref="IsHeld"/> is: the first use installs its
    /// hooks. Any thread; never throws.</remarks>
    public static ItemId? HeldItem => TryLast(out var s) && s.HeldItem != 0 ? new ItemId(s.HeldItem) : null;

    /// <summary>The local player's selected action bar (hotbar) slot, or null when Kiln has no read of it. Since Kiln
    /// 0.2.0-dev.33.23 (mod API 0.2.71).</summary>
    /// <remarks>The game's own selection (<c>keen::ecs::SlotSelection.actionbarSlotSelection.index</c>): 0..15, slot
    /// <c>index % 8</c> of bar <c>index / 8</c>, the number a server reads as
    /// <c>PlayerStates.EquipmentOf(player).HotbarIndex</c>. It is what <see cref="GameInputPlayer.SelectSlot"/> and
    /// <see cref="GameInputPlayer.StepSlot"/> change, and the slot keys and the wheel: read it after their answer. kiln-tools'
    /// held-item observer reads it at each client world step (the read it already takes for the item in hand), fresh
    /// within one step. Null on a dedicated server, before the local player is in a world, in a new world's first step,
    /// on a client build kiln-tools' presentation is not qualified for (the current client is; older builds may not be),
    /// and on a Kiln before 0.2.0-dev.33.23. Any thread; never throws.</remarks>
    public static int? HotbarSlot
    {
        get
        {
            var t = ToolsHotbarNative.Members;
            if (t == null) return null;
            var slot = uint.MaxValue;
            return t->HotbarSlot(&slot) == GameInputNative.Ok && slot < ToolsHotbarNative.Slots ? (int)slot : null;
        }
    }

    /// <summary>The local player's movement input at the newest client step, or null where Kiln cannot read it (a
    /// server, a build without the movement input, a Kiln before 1.0). Zero and not shared when there is no fresh step,
    /// and at the very first read. Since Kiln 1.0.</summary>
    /// <remarks>Any thread; never throws. The first use installs game input's hooks, and the movement is read from then
    /// on: that first read is zero.</remarks>
    /// <example><code>
    /// if (GameInput.Movement is { } m) Log.Info($"stick {m.Player}, the game gets {m.Game}");
    /// </code></example>
    public static GameMovement? Movement
    {
        get
        {
            var t = GameInputNative.Members;
            if (t == null || !Capabilities.Is(Capability) || !GameInputNative.HasMovement(t)) return null;
            var m = new GameInputNative.Movement { Size = (uint)sizeof(GameInputNative.Movement) };
            return t->ReadMovement(&m) == GameInputNative.Ok
                ? new GameMovement(new(m.PlayerX, m.PlayerY), new(m.GameX, m.GameY), (m.Flags & GameInputNative.MovementShared) != 0)
                : null;
        }
    }

    /// <summary>Tap or hold on one of the game's own inputs: the game does not get the input until it is decided, then
    /// gets one press of <see cref="GameTapOrHoldOptions.Tap"/> or <see cref="GameTapOrHoldOptions.Hold"/>. Dispose the
    /// handle to stop. Since Kiln 1.0.</summary>
    /// <remarks>
    /// <para>While undecided, and after a hold until the player lets go, the <see cref="GameTapOrHoldOptions.Source"/>
    /// actions are kept from the game, so without <see cref="GameTapOrHoldOptions.When"/> a jump on the ground waits for the
    /// decision too: say when the two meanings apply. Where two watch the same action, the newest whose
    /// <see cref="GameTapOrHoldOptions.When"/> answers true decides; one that decided a hold keeps the input until it is let
    /// go. A closed gate (a game screen, Kiln's UI, the window losing the focus, leaving the world) starts it over and keeps
    /// nothing back; an input already down is then not a new press. Disposing, the mod's unload, or five throws in a row of
    /// <see cref="GameTapOrHoldOptions.When"/> or of <see cref="GameTapOrHoldOptions.Decided"/> end it, and the input is the
    /// player's again.</para>
    /// <para>Client only, on this player's game. Any thread.</para>
    /// </remarks>
    /// <exception cref="ArgumentException">No source action, nothing to do with a decision, or a time out of range.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An action that is no <see cref="GameAction"/>.</exception>
    /// <exception cref="InvalidOperationException">On a dedicated server, where GameInput is unavailable, on a Kiln before
    /// 1.0, or when one of the actions has no input on this game build.</exception>
    /// <example><code>
    /// // jump and glide are one button: in the air, tap to jump, hold to open the glider
    /// var gesture = GameInput.TapOrHold(new()
    /// {
    ///     Source = [GameAction.Jump, GameAction.Glide],
    ///     Tap = [GameAction.Jump],
    ///     Hold = [GameAction.Glide],
    ///     When = () => InTheAir(),   // your own test; on the ground the key stays the game's
    /// });
    /// </code></example>
    public static IDisposable TapOrHold(GameTapOrHoldOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var source = Mask(options.Source, nameof(options.Source));
        var tap = Mask(options.Tap, nameof(options.Tap));
        var hold = Mask(options.Hold, nameof(options.Hold));
        if (source == 0) throw new ArgumentException("no source action", nameof(options));
        if (tap == 0 && hold == 0 && options.Decided == null)
            throw new ArgumentException("nothing to do with a decision: give Tap, Hold or Decided", nameof(options));
        var holdMs = options.HoldTime.TotalMilliseconds;
        var gapMs = options.TapGap.TotalMilliseconds;
        if (!(holdMs >= 1 && holdMs <= GameInputNative.MaxTapMs))
            throw new ArgumentException("HoldTime is 1 ms to 10 s", nameof(options));
        if (!(gapMs >= 0 && gapMs <= GameInputNative.MaxTapMs)) throw new ArgumentException("TapGap is 0 to 10 s", nameof(options));
        var t = Require((Delegate?)options.Decided ?? options.When, out var mod);
        if (!GameInputNative.HasTapOrHold(t))
            throw new InvalidOperationException("GameInput.TapOrHold needs Kiln 1.0 (kiln.client.game_input has no tap_or_hold)");
        var reg = new Registration(mod, null, options.When, null, 0) { Decided = options.Decided };
        var cfg = new GameInputNative.TapHoldSpec
        {
            Size = (uint)sizeof(GameInputNative.TapHoldSpec),
            Source = source,
            Tap = tap,
            Hold = hold,
            HoldMs = (uint)holdMs,
            TapGapMs = (uint)gapMs,
        };
        ulong native = 0;
        var rc = t->TapOrHold(mod.Owner, &cfg, &OnTapWhenNative, &OnDecidedNative, (void*)reg.Handle, &native);
        reg.NativeHandle = native;
        if (rc == GameInputNative.Unavailable)
        {
            reg.Refused();
            throw new InvalidOperationException(
                $"GameInput.TapOrHold: one of the actions has no input on this game build, or GameInput is unavailable ({Capabilities.Get(Capability).ReasonText})");
        }
        reg.Start(rc, "TapOrHold");
        return reg;
    }

    private static uint Mask(IReadOnlyCollection<GameAction>? actions, string name)
    {
        uint mask = 0;
        foreach (var a in actions ?? [])
        {
            var bit = GameInputNative.Bit(a);
            if (bit == 0) throw new ArgumentOutOfRangeException(name, a, "not a GameAction");
            mask |= bit;
        }
        return mask;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte OnTapWhenNative(GameInputNative.Sample* s, void* user)
    {
        var reg = Resolve(user);
        if (reg == null || reg.Disposed || !reg.Mod.Alive) return 0;
        using var admission = ModAttribution.Admit(reg.Mod);
        if (admission.Refused) return 0;
        if (reg.WhileHeld is not { } when) return 1;
        var outerMod = ModAttribution.Capture();
        try
        {
            outerMod.SwitchTo(reg.Mod);
            var on = when();
            reg.Faults = 0;
            return on ? (byte)1 : (byte)0;
        }
        catch (Exception e)
        {
            Fault(reg, ref reg.Faults, $"GameInput.TapOrHold When {when.Method.DeclaringType?.Name}.{when.Method.Name} threw", e);
            return 0;
        }
        finally
        {
            outerMod.Restore();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDecidedNative(uint decision, GameInputNative.Sample* s, void* user)
    {
        var reg = Resolve(user);
        if (reg?.Decided is not { } decided || reg.Disposed || !reg.Mod.Alive) return;
        using var admission = ModAttribution.Admit(reg.Mod);
        if (admission.Refused) return;
        var outerMod = ModAttribution.Capture();
        try
        {
            outerMod.SwitchTo(reg.Mod);
            decided((GameTapOrHoldDecision)decision);
            reg.DecidedFaults = 0;
        }
        catch (Exception e)
        {
            Fault(reg, ref reg.DecidedFaults, $"GameInput.TapOrHold Decided {decided.Method.DeclaringType?.Name}.{decided.Method.Name} threw", e);
        }
        finally
        {
            outerMod.Restore();
        }
    }

    /// <summary>Calls <paramref name="handler"/> for each local input sample until the returned handle is disposed.</summary>
    /// <remarks>On the game's main thread, only while the gates are open (see the class remarks). Handlers run in the
    /// order they subscribed. A handler that throws five times in a row is removed. The handle also ends when the mod
    /// unloads. Any thread.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    /// <exception cref="InvalidOperationException">On a dedicated server, or where GameInput is unavailable.</exception>
    public static IDisposable OnSample(GameInputHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var t = Require(handler, out var mod);
        var reg = new Registration(mod, handler, null, null, 0);
        ulong native = 0;
        var rc = t->Subscribe(mod.Owner, &OnSampleNative, (void*)reg.Handle, &native);
        reg.NativeHandle = native;
        reg.Start(rc, "OnSample");
        return reg;
    }

    /// <summary>Calls <paramref name="handler"/> for each local input sample until the returned handle is disposed, with
    /// <paramref name="options"/>. Since Kiln 0.2.0-dev.33.18.</summary>
    /// <remarks>As <see cref="OnSample(GameInputHandler)"/>, which <see cref="GameInputOptions.None"/> is. With
    /// <see cref="GameInputOptions.WhileUnfocused"/> the handler is also asked at samples whose only closed gate is the
    /// foreground window (<see cref="GameInputSample.Gate"/> reads <see cref="GameInputGate.Unfocused"/>; only such
    /// handlers run there, and repeats do not), and its presses and releases are written there as at an open sample.
    /// Any thread.</remarks>
    /// <param name="handler">The handler.</param>
    /// <param name="options">What it asks for beyond the default.</param>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> has a value outside
    /// <see cref="GameInputOptions"/>.</exception>
    /// <exception cref="InvalidOperationException">On a dedicated server, or where GameInput is unavailable.</exception>
    public static IDisposable OnSampleWith(GameInputHandler handler, GameInputOptions options)
    {
        ArgumentNullException.ThrowIfNull(handler);
        RequireOptions(options);
        if (options == GameInputOptions.None) return OnSample(handler);
        var t = Require(handler, out var mod);
        RequirePlays(t);
        var reg = new Registration(mod, handler, null, null, 0);
        ulong native = 0;
        var rc = t->Subscribe2(mod.Owner, (uint)options, &OnSampleNative, (void*)reg.Handle, &native);
        reg.NativeHandle = native;
        reg.Start(rc, "OnSampleWith");
        return reg;
    }

    /// <summary>A new <see cref="GameInputPlayer"/>: presses, holds and releases of the local player's actions, a
    /// direction for them and the action bar's slot, from this mod's own code, each with its own result. Dispose it to end
    /// it. Since Kiln 0.2.0-dev.33.18.</summary>
    /// <remarks>A player counts toward the 64 game input subscriptions of the process (<see cref="OnSample(GameInputHandler)"/>,
    /// <see cref="Repeat"/> and Kiln.ToolInput's holds together) and ends when the mod unloads. Any thread.</remarks>
    /// <param name="options">What it asks for beyond the default: <see cref="GameInputOptions.WhileUnfocused"/> lets its
    /// steps play while the game window is not in the foreground.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> has a value outside
    /// <see cref="GameInputOptions"/>.</exception>
    /// <exception cref="InvalidOperationException">On a dedicated server, where GameInput is unavailable, or with 64
    /// subscriptions already.</exception>
    public static GameInputPlayer Play(GameInputOptions options = GameInputOptions.None)
    {
        RequireOptions(options);
        var t = Require(null, out var mod);
        RequirePlays(t);
        var player = new GameInputPlayer(mod, options);
        ulong native = 0;
        var rc = t->Play(mod.Owner, (uint)options, &OnDoneNative, &native);
        if (rc != GameInputNative.Ok || native == 0)
            throw rc switch
            {
                GameInputNative.Revoked => new InvalidOperationException($"mod '{mod.Info.Id}' is unloading"),
                GameInputNative.BufferTooSmall => new InvalidOperationException(
                    $"GameInput.Play: {GameInputNative.MaxSubscriptions} subscriptions (OnSample, Repeat and players together) already"),
                GameInputNative.Unavailable => new InvalidOperationException(
                    $"GameInput is unavailable here (kiln.client.game_input answered unavailable: {Capabilities.Get(Capability).ReasonText})"),
                _ => new InvalidOperationException($"kiln.client.game_input's play answered {rc}"),
            };
        player.Core.Native = native;
        lock (Gate)
        {
            if (!Watched.Contains(mod) && mod.TryOnRetiring(() => Forget(mod))) Watched.Add(mod);
            Players.Add(player.Core);
        }
        if (!mod.Alive) player.Dispose();  // retired meanwhile: its Retiring may have run before this was in the list
        return player;
    }

    private static void RequireOptions(GameInputOptions options)
    {
        if ((options & ~GameInputOptions.WhileUnfocused) != 0)
            throw new ArgumentOutOfRangeException(nameof(options), options, "not a GameInputOptions value");
    }

    private static void RequirePlays(GameInputNative.Table* t)
    {
        if (!GameInputNative.HasPlay(t))
            throw new InvalidOperationException("kiln.client.game_input has no plays (a Kiln before 0.2.0-dev.33.18)");
    }

    internal static void Ended(GameInputPlayer.Life player)
    {
        lock (Gate) Players.Remove(player);
    }

    /// <summary>Presses and releases <paramref name="action"/> every <paramref name="interval"/> (at least 50 ms) while
    /// <paramref name="whileHeld"/> is true (default: while the action itself is held). Stops when the handle is disposed,
    /// the world ends or the mod unloads.</summary>
    /// <remarks>A press for one sample, then releases until <paramref name="interval"/> after it, then the next press:
    /// with the default condition a held button becomes a train of taps. It writes nothing while the condition is false
    /// or the gates are closed, and starts again from a press when the condition turns true. <paramref name="whileHeld"/>
    /// runs on the game's main thread at each sample. Any thread.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not a <see cref="GameAction"/>.</exception>
    /// <exception cref="InvalidOperationException">On a dedicated server, or where GameInput is unavailable.</exception>
    public static IDisposable Repeat(GameAction action, TimeSpan interval, Func<bool>? whileHeld = null)
    {
        var bit = GameInputNative.Bit(action);
        if (bit == 0) throw new ArgumentOutOfRangeException(nameof(action), action, "not a GameAction");
        var t = Require(whileHeld, out var mod);
        var ms = interval.TotalMilliseconds;
        var intervalMs = ms < GameInputNative.MinRepeatMs ? GameInputNative.MinRepeatMs : ms >= uint.MaxValue ? uint.MaxValue : (uint)ms;
        var reg = new Registration(mod, null, whileHeld, action, bit);
        ulong native = 0;
        var rc = t->Repeat(mod.Owner, (uint)action, intervalMs, &OnConditionNative, (void*)reg.Handle, &native);
        reg.NativeHandle = native;
        reg.Start(rc, "Repeat");
        return reg;
    }

    private static bool TryLast(out GameInputNative.Sample sample)
    {
        sample = default;
        var t = GameInputNative.Members;
        if (t == null || !Capabilities.Is(Capability)) return false;
        var s = new GameInputNative.Sample { Size = (uint)sizeof(GameInputNative.Sample) };
        uint reason = 0;
        if (t->Last(&s, &reason) != GameInputNative.Ok || reason != GameInputNative.ReasonNone || s.Sequence == 0) return false;
        sample = s;
        return true;
    }

    private static GameInputNative.Table* Require(Delegate? code, out ModContext mod)
    {
        Rows.Ensure();
        if (!Client.IsClient) throw new InvalidOperationException("GameInput is client only: this is a dedicated server");
        var t = GameInputNative.Members;
        if (t == null)
            throw new InvalidOperationException(GameInputNative.Header != null || Services.Get<ServiceHeader>("kiln.client", 1) != null
                ? "kiln.client.game_input is not here (a Kiln before 0.2.0-dev.31.30)"
                : "kiln.client.game_input is not here");
        if (!Capabilities.Is(Capability))
        {
            var row = Capabilities.Get(Capability);
            throw new InvalidOperationException($"GameInput is unavailable here ({Capability}: {row.ReasonText})");
        }
        mod = ModContext.CurrentMod ?? (code != null ? ModContext.OwnerOf(code) : null)
            ?? throw new InvalidOperationException("GameInput subscriptions belong to a mod: call from mod code");
        if (!mod.Alive) throw new InvalidOperationException($"mod '{mod.Info.Id}' is unloading");
        return t;
    }

    // One OnSample or Repeat: its native subscription, the GCHandle native calls back with, and the mod it ends with.
    private sealed class Registration : IDisposable
    {
        public readonly ModContext Mod;
        public readonly GameInputHandler? Handler;
        public readonly Func<bool>? WhileHeld;
        public readonly GameAction? Action;
        public readonly uint Bit;
        public readonly nint Handle;
        public ulong NativeHandle;
        public Action<GameTapOrHoldDecision>? Decided;  // TapOrHold
        public uint Session;  // Repeat: the client world it belongs to (0 until its first sample)
        public int Faults;
        public int DecidedFaults;  // TapOrHold's Decided counts on its own: When answers at every sample in between
        private int _disposed;

        public Registration(ModContext mod, GameInputHandler? handler, Func<bool>? whileHeld, GameAction? action, uint bit)
        {
            Mod = mod;
            Handler = handler;
            WhileHeld = whileHeld;
            Action = action;
            Bit = bit;
            Handle = GCHandle.ToIntPtr(GCHandle.Alloc(this));
        }

        public bool Disposed => Volatile.Read(ref _disposed) != 0;

        // the native side took nothing
        public void Refused()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) GCHandle.FromIntPtr(Handle).Free();
        }

        public void Start(int rc, string api)
        {
            if (rc == GameInputNative.Ok && NativeHandle != 0)
            {
                lock (Gate)
                {
                    if (!Watched.Contains(Mod) && Mod.TryOnRetiring(() => Forget(Mod))) Watched.Add(Mod);
                    LiveSet.Add(this);
                }
                if (!Mod.Alive) Dispose();  // retired meanwhile: its Retiring may have run before this was in the list
                return;
            }
            GCHandle.FromIntPtr(Handle).Free();
            Interlocked.Exchange(ref _disposed, 1);
            throw rc switch
            {
                GameInputNative.Revoked => new InvalidOperationException($"mod '{Mod.Info.Id}' is unloading"),
                GameInputNative.BufferTooSmall => new InvalidOperationException(
                    $"GameInput.{api}: {GameInputNative.MaxSubscriptions} subscriptions (OnSample, Repeat and TapOrHold together) already"),
                GameInputNative.Unavailable => new InvalidOperationException(
                    $"GameInput is unavailable here (kiln.client.game_input answered unavailable: {Capabilities.Get(Capability).ReasonText})"),
                _ => new InvalidOperationException($"kiln.client.game_input's {api} answered {rc}"),
            };
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            var t = GameInputNative.Members;
            if (t != null && NativeHandle != 0) t->Unsubscribe(NativeHandle);  // returns once a call in flight has ended
            lock (Gate) LiveSet.Remove(this);
            GCHandle.FromIntPtr(Handle).Free();
        }
    }

    private static readonly object Gate = new();
    private static readonly HashSet<Registration> LiveSet = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    // a player's life, not the player: a player the mod drops without Dispose is collected, and its finalizer ends it
    private static readonly HashSet<GameInputPlayer.Life> Players = new(ReferenceEqualityComparer.Instance);

    private static void Forget(ModContext mod)
    {
        Registration[] mine;
        GameInputPlayer.Life[] players;
        lock (Gate)
        {
            mine = LiveSet.Where(r => ReferenceEquals(r.Mod, mod)).ToArray();
            players = Players.Where(p => ReferenceEquals(p.Mod, mod)).ToArray();
            Watched.Remove(mod);
        }
        foreach (var r in mine) r.Dispose();
        foreach (var p in players) p.End();
    }

    // A player's step is decided: on the game's main thread, under kiln.client.game_input's list lock. Completes the step's
    // task (its continuations run elsewhere: RunContinuationsAsynchronously), nothing more.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDoneNative(GameInputNative.Result* r, void* user)
    {
        try
        {
            if (r != null) GameInputPlayer.Decided((long)(nint)user, *r);
        }
        catch
        {
            // nothing unwinds into the game's main thread
        }
    }

    private static Registration? Resolve(void* user)
    {
        try
        {
            return user != null ? GCHandle.FromIntPtr((nint)user).Target as Registration : null;
        }
        catch (InvalidOperationException)
        {
            return null;  // freed meanwhile
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnSampleNative(GameInputNative.Sample* s, void* user)
    {
        var reg = Resolve(user);
        if (reg?.Handler is not { } handler || reg.Disposed || !reg.Mod.Alive) return;
        using var admission = ModAttribution.Admit(reg.Mod);
        if (admission.Refused) return;
        var outerMod = ModAttribution.Capture();
        var outerLive = Live;
        try
        {
            outerMod.SwitchTo(reg.Mod);
            Live = (nint)s;
            var sample = new GameInputSample(s);
            handler(ref sample);
            reg.Faults = 0;
        }
        catch (Exception e)
        {
            Fault(reg, ref reg.Faults, $"GameInput.OnSample handler {handler.Method.DeclaringType?.Name}.{handler.Method.Name} threw", e);
        }
        finally
        {
            Live = outerLive;
            outerMod.Restore();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte OnConditionNative(GameInputNative.Sample* s, void* user)
    {
        var reg = Resolve(user);
        if (reg == null || reg.Disposed || !reg.Mod.Alive) return 0;
        // the world ends: a repeat belongs to the client world of its first sample
        if (reg.Session == 0) reg.Session = s->ClientSession;
        else if (reg.Session != s->ClientSession)
        {
            reg.Dispose();
            return 0;
        }
        using var admission = ModAttribution.Admit(reg.Mod);
        if (admission.Refused) return 0;
        if (reg.WhileHeld is not { } cond) return (s->Held & reg.Bit) != 0 ? (byte)1 : (byte)0;
        var outerMod = ModAttribution.Capture();
        try
        {
            outerMod.SwitchTo(reg.Mod);
            var on = cond();
            reg.Faults = 0;
            return on ? (byte)1 : (byte)0;
        }
        catch (Exception e)
        {
            Fault(reg, ref reg.Faults, $"GameInput.Repeat({reg.Action}) condition {cond.Method.DeclaringType?.Name}.{cond.Method.Name} threw", e);
            return 0;
        }
        finally
        {
            outerMod.Restore();
        }
    }

    private static void Fault(Registration reg, ref int faults, string what, Exception e)
    {
        try
        {
            reg.Mod.Log.Error(e, what);
            if (++faults < MaxFaults) return;
            reg.Mod.Log.Warn($"{what}: removed after {MaxFaults} faults in a row");
            reg.Dispose();  // from inside the call: kiln.client.game_input marks it and returns at once
        }
        catch
        {
            // nothing unwinds into the game's main thread
        }
    }

    /// <summary>Kiln's own subscriber (no mod: Kiln.Rules' flight keys, since 0.2.0-dev.32.37): <paramref name="handler"/>
    /// at every open sample under a native owner of Kiln's (<paramref name="ownerId"/>), for the life of the process (or
    /// until the handle is disposed). Null with <paramref name="why"/> where game input is unavailable. A handler that
    /// throws is logged once and keeps running (Kiln's own code). Any thread.</summary>
    internal static IDisposable? ServiceOnSample(string ownerId, GameInputHandler handler, out string? why)
    {
        ArgumentNullException.ThrowIfNull(handler);
        why = null;
        try
        {
            Rows.Ensure();
            if (!Client.IsClient) { why = "a dedicated server"; return null; }
            var t = GameInputNative.Members;
            if (t == null) { why = "kiln.client.game_input is not here"; return null; }
            if (!Capabilities.Is(Capability)) { why = $"{Capability}: {Capabilities.Get(Capability).ReasonText}"; return null; }
            var owner = Backend.Current.OwnerCreate(ownerId);
            if (owner == 0) { why = "no owner for Kiln's own subscriber"; return null; }
            var sub = new ServiceSubscription(handler, ownerId).Bind();
            ulong native = 0;
            var rc = t->Subscribe(owner, &OnServiceSampleNative, (void*)sub.Handle, &native);
            if (rc != GameInputNative.Ok || native == 0)
            {
                sub.Free();
                why = $"kiln.client.game_input's subscribe answered {rc}";
                return null;
            }
            sub.NativeHandle = native;
            return sub;
        }
        catch (Exception e)
        {
            why = e.Message;
            return null;
        }
    }

    private sealed class ServiceSubscription(GameInputHandler handler, string ownerId) : IDisposable
    {
        public readonly GameInputHandler Handler = handler;
        public readonly string OwnerId = ownerId;
        public readonly nint Handle = GCHandle.ToIntPtr(GCHandle.Alloc(null));
        public ulong NativeHandle;
        public int Told;
        private int _disposed;

        public bool Disposed => Volatile.Read(ref _disposed) != 0;

        public void Free()
        {
            Interlocked.Exchange(ref _disposed, 1);
            GCHandle.FromIntPtr(Handle).Free();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            var t = GameInputNative.Members;
            if (t != null && NativeHandle != 0) t->Unsubscribe(NativeHandle);
            GCHandle.FromIntPtr(Handle).Free();
        }

        // the handle's target is set once the object exists (a primary constructor cannot pass `this` to its initializers)
        public ServiceSubscription Bind()
        {
            var h = GCHandle.FromIntPtr(Handle);
            h.Target = this;
            return this;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnServiceSampleNative(GameInputNative.Sample* s, void* user)
    {
        ServiceSubscription? sub;
        try
        {
            sub = user != null ? GCHandle.FromIntPtr((nint)user).Target as ServiceSubscription : null;
        }
        catch (InvalidOperationException)
        {
            return;
        }
        if (sub is null || sub.Disposed) return;
        var outerLive = Live;
        var outerMod = ModAttribution.Capture();
        try
        {
            outerMod.SwitchTo(null);
            Live = (nint)s;
            var sample = new GameInputSample(s);
            sub.Handler(ref sample);
        }
        catch (Exception e)
        {
            if (Interlocked.Exchange(ref sub.Told, 1) == 0)
                try { Backend.Current.Log(0, LogLevel.Warn, $"{sub.OwnerId}: game input handler threw: {e.Message}"); } catch { }
        }
        finally
        {
            Live = outerLive;
            outerMod.Restore();
        }
    }

    /// <summary>The row of kiln.client.game_input's action-bar hold (v2, since 0.2.0-dev.32.16): Kiln.ToolInput's Hotbar.</summary>
    internal const string ActionbarCapability = "client.actionbar_hold";

    /// <summary>kiln.client.game_input's hold (v2, since 0.2.0-dev.32.16) for <paramref name="mod"/>: at every open sample the
    /// game's action-bar selection input is zeroed (<paramref name="actionBar"/>) and the actions of
    /// <paramref name="release"/> are released, after every OnSample handler and Repeat, until the returned handle is disposed
    /// or the mod unloads (the native side ends a revoked owner's holds). Null with <paramref name="why"/> when it cannot be
    /// held here. Kiln.ToolInput's game side (Kiln.Ui); any thread.</summary>
    internal static IDisposable? Hold(ModContext mod, bool actionBar, IEnumerable<GameAction> release, out string? why)
    {
        uint mask = 0;
        foreach (var a in release)
        {
            var bit = GameInputNative.Bit(a);
            if (bit == 0) throw new ArgumentOutOfRangeException(nameof(release), a, "not a GameAction");
            mask |= bit;
        }
        why = null;
        Rows.Ensure();
        var t = GameInputNative.Members;
        if (t == null || !GameInputNative.HasHold(t))
        {
            why = t == null ? "kiln.client.game_input is not here" : "kiln.client.game_input has no hold (a Kiln before 0.2.0-dev.32.16)";
            return null;
        }
        if (!Capabilities.Is(Capability))
        {
            why = $"{Capability}: {Capabilities.Get(Capability).ReasonText}";
            return null;
        }
        if (actionBar && !Capabilities.Is(ActionbarCapability))
        {
            why = $"{ActionbarCapability}: {Capabilities.Get(ActionbarCapability).ReasonText}";
            return null;
        }
        var spec = new GameInputNative.HoldSpec
        {
            Size = (uint)sizeof(GameInputNative.HoldSpec),
            Flags = actionBar ? GameInputNative.HoldActionbar : 0u,
            Release = mask,
        };
        ulong handle = 0;
        var rc = t->Hold(mod.Owner, &spec, &handle);
        if (rc == GameInputNative.Ok && handle != 0) return new HoldHandle(handle);
        why = rc switch
        {
            GameInputNative.Revoked => $"mod '{mod.Info.Id}' is unloading",
            GameInputNative.BufferTooSmall => $"{GameInputNative.MaxSubscriptions} game input subscriptions already",
            GameInputNative.Unavailable => $"kiln.client.game_input answered unavailable ({(actionBar ? ActionbarCapability : Capability)}: " +
                $"{Capabilities.Get(actionBar ? ActionbarCapability : Capability).ReasonText})",
            _ => $"kiln.client.game_input's hold answered {rc}",
        };
        return null;
    }

    private sealed class HoldHandle(ulong handle) : IDisposable
    {
        private ulong _handle = handle;

        public void Dispose()
        {
            var h = Interlocked.Exchange(ref _handle, 0);
            var t = GameInputNative.Members;
            if (h != 0 && t != null) t->Unsubscribe(h);  // NOT_FOUND after the owner's revocation: already ended
        }
    }

    private static void ReportRows()
    {
        if (GameInputNative.Members != null || Capabilities.TryGetRow(Capability, out _)) return;  // the core's row stands
        var (reason, text) = ServiceCaps.Cause(CapabilityReason.ServiceMissing,
            "kiln.client.game_input is not here (a Kiln before 0.2.0-dev.31.30)", GameInputNative.Service);
        ServiceCaps.Report(Capability, CapabilityState.Unavailable, reason, text);
    }
}

/// <summary>Plays the local player's game actions from a mod's own code: presses, holds and releases (each with a
/// direction if asked), and the action bar's slot, each answered with a <see cref="GameInputResult"/>. From
/// <see cref="GameInput.Play"/>; dispose it to end it. Client only. Since Kiln 0.2.0-dev.33.18.</summary>
/// <remarks>
/// <para>What the game sees is what its own input mapper gives a real key (docs/re/game-input.md "Holds, taps and
/// releases"): while an action is down, its down inputs, and its hold input once it has been down longer than the game's
/// hold time (0.25 s for <see cref="GameAction.PrimaryAttack"/>'s heavy attack, 0.6 s for <see cref="GameAction.Interact"/>
/// and <see cref="GameAction.Special"/>); at the sample it goes up, its release input and, after a short press (no longer
/// than that time), its tap input. One sample is one client world step, about 1/60 s.</para>
/// <para>Order: steps of one action run in the order they were queued, each when the one before it has completed; steps
/// of different actions run side by side. At each sample Kiln writes the <see cref="GameInput.OnSample(GameInputHandler)"/>
/// handlers and repeats first, then the players, then Kiln.ToolInput's holds (a hold wins:
/// <see cref="GameInputRefusal.Blocked"/>). Two players of one action (two mods, or one mod's two players) are two keys
/// bound to it: it is down while either holds it down, and a release or press-up of one while the other keeps it down
/// sends nothing and answers <see cref="GameInputRefusal.Changed"/>; of two slot selections at one sample the later
/// player's is sent.</para>
/// <para>Nothing stays pressed: a closed gate, the end of the client world, a new local player, <see cref="Dispose"/>, the
/// mod's unload and a player dropped without Dispose (when the garbage collector finalizes it) end every step (an action
/// that was down goes up at once) and answer the open ones refused. Keep a reference to a player for as long as its steps
/// should run. When the game skips its input writer for a step, Kiln takes its down inputs, direction and slot back out of
/// that step's message and answers the steps that were down <see cref="GameInputRefusal.Skipped"/>.</para>
/// <para>The answers (each step's task) complete off the game's main thread; a player keeps up to 16 unfinished steps. Any
/// thread, also from inside an <see cref="GameInput.OnSample(GameInputHandler)"/> handler (the step starts at the next
/// sample).</para>
/// <para>Multiplayer: the steps are the local player's input, sent to the host or server as the game sends its own; the
/// host or server still decides what happens.</para>
/// </remarks>
[ClientOnly]
public sealed unsafe class GameInputPlayer : IDisposable
{
    // The steps waiting for their answer, by the id native calls back with (user): any player's.
    private static readonly ConcurrentDictionary<long, Waiting> Open = new();
    private static long _nextStep;

    private readonly record struct Waiting(Life Player, TaskCompletionSource<GameInputResult> Task);

    // The native play and what ends it. GameInput's list (for the mod's unload) and the steps waiting for an answer hold
    // this, never the player itself: a player the mod drops without Dispose is collected, and its finalizer ends the play.
    internal sealed class Life(ModContext mod)
    {
        internal readonly ModContext Mod = mod;
        internal ulong Native;
        private int _ended;

        internal bool Ended => Volatile.Read(ref _ended) != 0;

        // Every action the play holds goes up at once, its unfinished steps answer Ended. Any thread, once.
        internal void End()
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0) return;
            var native = Interlocked.Exchange(ref Native, 0);
            var t = GameInputNative.Members;
            // native answers the unfinished steps ENDED before unsubscribe returns (from inside a callback: at the end of
            // the sample); a revoked owner's play ended without answers (NOT_FOUND here). What is still open is answered here.
            if (t != null && native != 0) t->Unsubscribe(native);
            foreach (var (id, w) in Open)
                if (ReferenceEquals(w.Player, this) && Open.TryRemove(id, out _))
                    w.Task.TrySetResult(GameInputResult.Ending);
            GameInput.Ended(this);
        }
    }

    internal readonly Life Core;

    internal GameInputPlayer(ModContext mod, GameInputOptions options)
    {
        Core = new Life(mod);
        Options = options;
    }

    /// <summary>A player the mod dropped without <see cref="Dispose"/>: ended as Dispose does, on the finalizer
    /// thread.</summary>
    ~GameInputPlayer()
    {
        try
        {
            Core.End();
        }
        catch
        {
            // nothing unwinds into the finalizer thread
        }
    }

    internal ModContext Mod => Core.Mod;

    /// <summary>What this player asked for beyond the default (<see cref="GameInput.Play"/>).</summary>
    public GameInputOptions Options { get; }

    /// <summary>Presses <paramref name="action"/>: down for <paramref name="samples"/> samples, then up at the next one,
    /// as a real key pressed that long.</summary>
    /// <remarks>A press of one sample is a tap (a light attack for <see cref="GameAction.PrimaryAttack"/>); one held longer
    /// than the game's hold time adds the hold input (its heavy attack). The answer comes at the up sample. Read back whether
    /// this player still keeps it down with <see cref="IsHeld"/>. <see cref="GameInput.IsHeld"/> and
    /// <see cref="GameInput.WasPressed"/> read the game's own sample of the keys, taken before any player's steps are
    /// written, so this press is not in them; <see cref="GameInput.IsHeldInGame"/> reads what the game gets, whoever
    /// presses (since 1.0).</remarks>
    /// <param name="action">The action.</param>
    /// <param name="samples">Samples it stays down: 1 to 36000 (about 10 minutes).</param>
    /// <returns>The step's answer: <see cref="GameInputResult.Ok"/> when every sample was written and the game sent it.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not a <see cref="GameAction"/>, or
    /// <paramref name="samples"/> is outside 1..36000.</exception>
    /// <exception cref="ObjectDisposedException">The player is disposed.</exception>
    /// <exception cref="InvalidOperationException">16 unfinished steps already.</exception>
    public Task<GameInputResult> Press(GameAction action, int samples = 1) =>
        Queue(Step(GameInputNative.StepPress, action, Samples(samples), null));

    /// <summary>Presses <paramref name="action"/> with the movement stick held toward <paramref name="direction"/> while it
    /// is down: a dodge that way for <see cref="GameAction.Dodge"/>, as a real player does it.</summary>
    /// <remarks>The direction is the game's movement stick (<c>keen::ecs::ClientPlayerInputData.movementStick</c>), from the
    /// camera: X right (-1 left .. 1 right), Y forward (-1 back .. 1 forward). It replaces the keys' own while the step keeps
    /// the action down; a later step's direction wins. A build without the stick's checks (row <c>client.game_input_stick</c>
    /// off) answers <see cref="GameInputRefusal.Unsupported"/>. Otherwise as <see cref="Press(GameAction, int)"/>.</remarks>
    /// <param name="action">The action.</param>
    /// <param name="direction">The stick: each component in -1..1.</param>
    /// <param name="samples">Samples it stays down: 1 to 36000.</param>
    /// <returns>The step's answer.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not a <see cref="GameAction"/>,
    /// <paramref name="direction"/> has a component outside -1..1 (or not a number), or <paramref name="samples"/> is
    /// outside 1..36000.</exception>
    /// <exception cref="ObjectDisposedException">The player is disposed.</exception>
    /// <exception cref="InvalidOperationException">16 unfinished steps already.</exception>
    public Task<GameInputResult> Press(GameAction action, Vector2 direction, int samples = 1) =>
        Queue(Step(GameInputNative.StepPress, action, Samples(samples), Stick(direction)));

    /// <summary>Holds <paramref name="action"/> down from the next sample until <see cref="Release"/> (of this player) lets
    /// it go.</summary>
    /// <remarks>The game adds the action's hold input once it has been down longer than its hold time (a heavy attack, a
    /// held interaction, a charged special). A staff casts when <see cref="GameAction.PrimaryAttack"/> is still down at the end
    /// of its charge: while <see cref="GameAction.SecondaryAttack"/> is held to aim, hold it too for the staff's charge time; a
    /// press of a few samples ends before that and casts nothing. The answer comes when the hold ends: <see cref="GameInputResult.Ok"/> when a
    /// <see cref="Release"/> ended it, else refused with what ended it (a closed gate, the end of the world, the player
    /// disposed: the action goes up at once). <see cref="IsHeld"/> reads whether it is still down.</remarks>
    /// <param name="action">The action.</param>
    /// <returns>The hold's answer, when it ends.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not a <see cref="GameAction"/>.</exception>
    /// <exception cref="ObjectDisposedException">The player is disposed.</exception>
    /// <exception cref="InvalidOperationException">16 unfinished steps already.</exception>
    public Task<GameInputResult> Hold(GameAction action) => Queue(Step(GameInputNative.StepHold, action, 0, null));

    /// <summary>Holds <paramref name="action"/> down with the movement stick toward <paramref name="direction"/> until
    /// <see cref="Release"/> lets it go.</summary>
    /// <remarks>The stick as in <see cref="Press(GameAction, Vector2, int)"/>; otherwise as
    /// <see cref="Hold(GameAction)"/>.</remarks>
    /// <param name="action">The action.</param>
    /// <param name="direction">The stick: each component in -1..1.</param>
    /// <returns>The hold's answer, when it ends.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not a <see cref="GameAction"/>, or
    /// <paramref name="direction"/> has a component outside -1..1 (or not a number).</exception>
    /// <exception cref="ObjectDisposedException">The player is disposed.</exception>
    /// <exception cref="InvalidOperationException">16 unfinished steps already.</exception>
    public Task<GameInputResult> Hold(GameAction action, Vector2 direction) =>
        Queue(Step(GameInputNative.StepHold, action, 0, Stick(direction)));

    /// <summary>Lets go of this player's <see cref="Hold(GameAction)"/> of <paramref name="action"/>: the action goes up at the
    /// next sample, with the game's release input (and its tap input after a short hold).</summary>
    /// <remarks>Its answer and the hold's come at that sample. A release queued behind a
    /// <see cref="Press(GameAction, int)"/> of the same action runs after the press has gone up, and answers
    /// <see cref="GameInputRefusal.NotDown"/>; so does one with no hold of this player to end.</remarks>
    /// <param name="action">The action.</param>
    /// <returns>The step's answer.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not a <see cref="GameAction"/>.</exception>
    /// <exception cref="ObjectDisposedException">The player is disposed.</exception>
    /// <exception cref="InvalidOperationException">16 unfinished steps already.</exception>
    public Task<GameInputResult> Release(GameAction action) => Queue(Step(GameInputNative.StepRelease, action, 0, null));

    /// <summary>Whether this player keeps <paramref name="action"/> down: a <see cref="Press(GameAction, int)"/> not yet up
    /// or a <see cref="Hold(GameAction)"/> not yet released, as of the last sample. Since Kiln 0.2.0-dev.33.23 (mod API
    /// 0.2.71).</summary>
    /// <remarks>This player's own steps only, from what kiln.client.game_input writes for it: a step goes down at its first
    /// sample (false while it waits its turn) and up at its up sample, a release or a closed gate. The keys and other
    /// players are not counted. <see cref="GameInput.IsHeld"/> is the game's own sample of the keys, taken before any
    /// player's steps are written, so it does not count this player's steps either; <c>player.IsHeld(action) ||
    /// GameInput.IsHeld(action)</c> is the keys or this player. Another player's steps are in neither: for every holder
    /// at once read <see cref="GameInput.IsHeldInGame"/> (since 1.0).
    /// False for a value outside <see cref="GameAction"/>, after <see cref="Dispose"/>, where the row
    /// <c>client.game_input</c> is off and on a Kiln before 0.2.0-dev.33.23. Any thread; never throws.</remarks>
    /// <param name="action">The action.</param>
    public bool IsHeld(GameAction action)
    {
        var bit = GameInputNative.Bit(action);
        if (bit == 0 || Core.Ended) return false;
        var t = GameInputNative.Members;
        var native = Volatile.Read(ref Core.Native);
        if (!GameInputNative.HasPlayHeld(t) || native == 0) return false;
        uint down = 0;
        try
        {
            // NOT_FOUND after an End racing this read: down stays 0
            return t->PlayHeld(native, &down) == GameInputNative.Ok && (down & bit) != 0;
        }
        finally
        {
            GC.KeepAlive(this);
        }
    }

    /// <summary>Selects the action bar's (hotbar's) slot <paramref name="slot"/> (0: the first), as a slot key does.</summary>
    /// <remarks>Kiln writes the game's own selection input for one sample
    /// (<c>keen::ecs::ClientPlayerInput.clientOnlyPlayerInput.actionbarSelection</c>, an absolute slot), and the game turns
    /// it into the slot change it sends; it clamps the slot inside the bar. A build without the action bar's checks (row
    /// <c>client.actionbar_hold</c> off) answers <see cref="GameInputRefusal.Unsupported"/>. Read the slot back with
    /// <see cref="GameInput.HotbarSlot"/> (since 0.2.0-dev.33.23) and what is in hand with <see cref="GameInput.HeldItem"/>;
    /// on a server, <c>PlayerStates.EquipmentOf(player).HotbarIndex</c> and <c>PlayerHotbarChangedEvent</c> give the
    /// slot.</remarks>
    /// <param name="slot">The slot: 0 to 127.</param>
    /// <returns>The step's answer.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slot"/> is outside 0..127.</exception>
    /// <exception cref="ObjectDisposedException">The player is disposed.</exception>
    /// <exception cref="InvalidOperationException">16 unfinished steps already.</exception>
    public Task<GameInputResult> SelectSlot(int slot)
    {
        if (slot is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(slot), slot, "a slot is 0..127");
        return Queue(new GameInputNative.Step { Size = (uint)sizeof(GameInputNative.Step), Kind = GameInputNative.StepSelect, Slot = slot });
    }

    /// <summary>Moves the action bar's (hotbar's) selection by <paramref name="step"/> slots (+1 the next, -1 the previous),
    /// as a mouse wheel notch does.</summary>
    /// <remarks>The game's own relative selection input for one sample; the game wraps it inside the bar. Otherwise as
    /// <see cref="SelectSlot"/>.</remarks>
    /// <param name="step">The step: -128 to 127, not 0.</param>
    /// <returns>The step's answer.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="step"/> is 0 or outside -128..127.</exception>
    /// <exception cref="ObjectDisposedException">The player is disposed.</exception>
    /// <exception cref="InvalidOperationException">16 unfinished steps already.</exception>
    public Task<GameInputResult> StepSlot(int step)
    {
        if (step is 0 or < -128 or > 127) throw new ArgumentOutOfRangeException(nameof(step), step, "a step is -128..127, not 0");
        return Queue(new GameInputNative.Step
        {
            Size = (uint)sizeof(GameInputNative.Step),
            Kind = GameInputNative.StepSelect,
            Flags = GameInputNative.StepRelative,
            Slot = step,
        });
    }

    /// <summary>Chooses the spell of the staff in hand, as the game's own selection keys and its spell wheel do while
    /// aiming: <paramref name="index"/> is its place in the list the game shows (0: the first). With a bow in hand it is the
    /// arrow, with a fishing rod the bait, with a building item the material. Since Kiln 0.2.0-dev.33.22 (mod API
    /// 0.2.70).</summary>
    /// <remarks>Kiln writes the game's own selection input for one sample
    /// (<c>keen::ecs::ClientPlayerInput.clientOnlyPlayerInput.inventoryStockSelection</c>, an absolute place), and the game
    /// sends the item it finds there. The list is the game's: what the player carries for the item in hand, in the order the
    /// player sorts it by, so a spell's place can change. The answer says the game got the input, not that the choice
    /// changed: the game ignores a place past the list's end, or an item in hand that has no such list. A build without the
    /// input answers <see cref="GameInputRefusal.Unsupported"/>. Read the list back with <c>play.Ammo</c> or
    /// <c>GameInput.Ammo</c> (Kiln.Ui, since 0.2.0-dev.33.23): its entry <c>[index]</c> is the row this picks, and its
    /// <c>Selected</c> the row the game marks chosen. <c>play.SelectAmmoItem(ItemId)</c> picks by item.</remarks>
    /// <param name="index">The place in the list: 0 to 127.</param>
    /// <returns>The step's answer.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is outside 0..127.</exception>
    /// <exception cref="ObjectDisposedException">The player is disposed.</exception>
    /// <exception cref="InvalidOperationException">16 unfinished steps already.</exception>
    public Task<GameInputResult> SelectAmmo(int index)
    {
        if (index is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(index), index, "an index is 0..127");
        return Queue(new GameInputNative.Step { Size = (uint)sizeof(GameInputNative.Step), Kind = GameInputNative.StepSelectAmmo, Slot = index });
    }

    /// <summary>Moves the choice of <see cref="SelectAmmo"/> by <paramref name="step"/> (+1 the next spell, arrow, bait or
    /// material, -1 the previous), as the game's next and previous keys do. Since Kiln 0.2.0-dev.33.22 (mod API
    /// 0.2.70).</summary>
    /// <remarks>The game's own relative selection input for one sample; the game wraps it in the list. It takes one for a
    /// spell or an arrow only while the weapon is raised: hold <see cref="GameAction.SecondaryAttack"/> first
    /// (<see cref="SelectAmmo"/> needs no aim). Otherwise as <see cref="SelectAmmo"/>; the choice reads back the same way
    /// (<c>play.Ammo.Selected</c>).</remarks>
    /// <param name="step">The step: -128 to 127, not 0.</param>
    /// <returns>The step's answer.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="step"/> is 0 or outside -128..127.</exception>
    /// <exception cref="ObjectDisposedException">The player is disposed.</exception>
    /// <exception cref="InvalidOperationException">16 unfinished steps already.</exception>
    public Task<GameInputResult> StepAmmo(int step)
    {
        if (step is 0 or < -128 or > 127) throw new ArgumentOutOfRangeException(nameof(step), step, "a step is -128..127, not 0");
        return Queue(new GameInputNative.Step
        {
            Size = (uint)sizeof(GameInputNative.Step),
            Kind = GameInputNative.StepSelectAmmo,
            Flags = GameInputNative.StepRelative,
            Slot = step,
        });
    }

    /// <summary>Ends the player: every action it holds goes up at once, and its unfinished steps answer
    /// <see cref="GameInputRefusal.Ended"/>. Also when the mod unloads, and when the garbage collector finalizes a player
    /// the mod dropped without disposing it. Any thread; a second call does nothing.</summary>
    /// <remarks>The steps' answers come before it returns, on the thread that calls it (their continuations run
    /// elsewhere). From inside an <see cref="GameInput.OnSample(GameInputHandler)"/> handler they come at the end of that
    /// sample.</remarks>
    public void Dispose()
    {
        Core.End();
        GC.SuppressFinalize(this);
    }

    internal static void Decided(long id, in GameInputNative.Result r)
    {
        if (Open.TryRemove(id, out var w)) w.Task.TrySetResult(new GameInputResult(r));
    }

    private static uint Samples(int samples) =>
        samples is >= 1 and <= (int)GameInputNative.MaxSamples
            ? (uint)samples
            : throw new ArgumentOutOfRangeException(nameof(samples), samples, $"samples is 1..{GameInputNative.MaxSamples}");

    private static Vector2 Stick(Vector2 direction) =>
        direction.X is >= -1f and <= 1f && direction.Y is >= -1f and <= 1f  // false for NaN
            ? direction
            : throw new ArgumentOutOfRangeException(nameof(direction), direction, "each component of a direction is -1..1");

    private static GameInputNative.Step Step(uint kind, GameAction action, uint samples, Vector2? stick)
    {
        if (GameInputNative.Bit(action) == 0) throw new ArgumentOutOfRangeException(nameof(action), action, "not a GameAction");
        return new GameInputNative.Step
        {
            Size = (uint)sizeof(GameInputNative.Step),
            Kind = kind,
            Action = (uint)action,
            Samples = samples,
            Flags = stick.HasValue ? GameInputNative.StepStick : 0u,
            StickX = stick?.X ?? 0f,
            StickY = stick?.Y ?? 0f,
        };
    }

    private Task<GameInputResult> Queue(GameInputNative.Step step)
    {
        ObjectDisposedException.ThrowIf(Core.Ended, this);
        var t = GameInputNative.Members;
        var native = Volatile.Read(ref Core.Native);
        if (t == null || !GameInputNative.HasPlay(t) || native == 0) return Task.FromResult(GameInputResult.Ending);
        var id = Interlocked.Increment(ref _nextStep);
        var task = new TaskCompletionSource<GameInputResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Open[id] = new Waiting(Core, task);
        var now = new GameInputNative.Result { Size = (uint)sizeof(GameInputNative.Result) };
        int rc;
        try
        {
            rc = t->PlayStep(native, &step, (void*)(nint)id, &now);
        }
        catch
        {
            Open.TryRemove(id, out _);
            throw;
        }
        finally
        {
            GC.KeepAlive(this);  // not finalized while its step is queued (GameInput.Play().Press(...))
        }
        // QUEUED: native answers it once through OnDoneNative (maybe already). Anything else: no answer comes for it.
        if (rc == GameInputNative.Ok && now.Status == GameInputNative.ResultQueued) return task.Task;
        if (!Open.TryRemove(id, out _)) return task.Task;  // Dispose answered it meanwhile
        return rc switch
        {
            GameInputNative.Ok => Task.FromResult(new GameInputResult(now)),
            GameInputNative.NotFound => Task.FromResult(GameInputResult.Ending),  // ended: disposed, or the mod unloads
            // its arguments were checked before it was queued: a kiln-core older than the step does not know its kind
            GameInputNative.InvalidArgument when step.Kind == GameInputNative.StepSelectAmmo => Task.FromResult(GameInputResult.Unknown),
            GameInputNative.BufferTooSmall => throw new InvalidOperationException(
                $"GameInputPlayer: {GameInputNative.MaxSteps} unfinished steps already"),
            GameInputNative.Unavailable => throw new InvalidOperationException(
                $"GameInput is unavailable here ({GameInput.Capability}: {Capabilities.Get(GameInput.Capability).ReasonText})"),
            _ => throw new InvalidOperationException($"kiln.client.game_input's play_step answered {rc}"),
        };
    }
}

/// <summary>The answer to one <see cref="GameInputPlayer"/> step: played, or refused and why. Since Kiln
/// 0.2.0-dev.33.18.</summary>
public sealed record GameInputResult : IKilnResult
{
    internal static readonly GameInputResult Ending = new(GameInputRefusal.Ended, GameInputGate.Open);
    internal static readonly GameInputResult Unknown = new(GameInputRefusal.Unsupported, GameInputGate.Open);
    internal static readonly GameInputResult NotListed = new(GameInputRefusal.NotListed, GameInputGate.Open);

    internal GameInputResult(in GameInputNative.Result r)
    {
        Refusal = r.Status == GameInputNative.ResultAccepted ? GameInputRefusal.None
            : r.Reason is >= 1 and <= 11 ? (GameInputRefusal)r.Reason : GameInputRefusal.Fault;
        Gate = r.Gate <= (uint)GameInputGate.Unknown ? (GameInputGate)r.Gate : GameInputGate.Unknown;
        Unchecked = Ok && (r.Flags & GameInputNative.ResultUnchecked) != 0;
        Samples = (int)Math.Min(r.Samples, int.MaxValue);
        Reason = Ok ? null : Words(Refusal, Gate);
    }

    private GameInputResult(GameInputRefusal refusal, GameInputGate gate)
    {
        Refusal = refusal;
        Gate = gate;
        Reason = Words(refusal, gate);
    }

    /// <summary>True when the step played: every sample of it was written, and the game's input message sent what Kiln
    /// wrote.</summary>
    public bool Ok => Refusal == GameInputRefusal.None;

    /// <summary>Why not, in words; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; }

    /// <summary>Why not, as a value; <see cref="GameInputRefusal.None"/> when <see cref="Ok"/>.</summary>
    public GameInputRefusal Refusal { get; }

    /// <summary>The gate at the sample that decided it (for a step refused at once, the gate then).</summary>
    public GameInputGate Gate { get; }

    /// <summary><see cref="Ok"/>, but the game's input message for the step's last sample was not seen (the next sample
    /// came first), so it was not checked.</summary>
    public bool Unchecked { get; }

    /// <summary>The samples Kiln wrote for it: the down samples and the up sample (0 when it never started).</summary>
    public int Samples { get; }

    private static string Words(GameInputRefusal refusal, GameInputGate gate) => refusal switch
    {
        GameInputRefusal.Gate => gate switch
        {
            GameInputGate.NotPlaying => "no world is in play",
            GameInputGate.GameMenu => "a game screen has the input",
            GameInputGate.KilnUi => "Kiln's UI has the input",
            GameInputGate.Unfocused => "the game window is not in the foreground",
            _ => "the game's screen state is not known here",
        },
        GameInputRefusal.Skipped => "the game skipped its input writer for a sample of it",
        GameInputRefusal.Changed => "the game did not get what the step asked for (the record changed, or another player kept the action down)",
        GameInputRefusal.NoPlayer => "no local player in a live client world",
        GameInputRefusal.WorldEnded => "the client world ended",
        GameInputRefusal.Ended => "the player ended first",
        GameInputRefusal.Unsupported => "not on this game build",
        GameInputRefusal.Blocked => "a hold (Kiln.ToolInput) keeps it from the game",
        GameInputRefusal.Down => "this player holds the action down already",
        GameInputRefusal.NotDown => "this player does not hold the action down",
        GameInputRefusal.NotListed => "the item is not in the list the game shows for the item in hand",
        _ => "the game's input record could not be read or written",
    };
}

/// <summary>The one member of kiln.tools (native/core/abi/services/kiln_tools.h; kiln-tools' service) that Kiln.Client
/// reads: hotbar_slot, since 0.2.0-dev.33.23. Byte-exact with the header up to it: Kiln.Api.Tests' GameInputTests check
/// it.</summary>
internal static unsafe class ToolsHotbarNative
{
    public const string Service = "kiln.tools";
    public const int HotbarSlotOffset = 64;  // a table before 0.2.0-dev.33.23 ends here. kiln-game-value: not a game value: Kiln's own C ABI (kiln_tools.h)
    public const uint Slots = 16;            // actionbarSlotSelection.index: 0..15 (docs/re/player-state.md, the bound kiln-tools checks)

    /// <summary>KilnToolsApi up to hotbar_slot (72 bytes); the members before it are not read here.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public nint Status, RegisterAction, UnregisterAction, DefineFamily, RemoveFamily, MaterialSnapshot, PresentationStatus;
        public delegate* unmanaged[Cdecl]<uint*, int> HotbarSlot;  // since 0.2.0-dev.33.23: read only when the header covers it
    }

    private sealed record Found(IKilnBackend Backend, nint Table);
    private static volatile Found? _found;

    /// <summary>kiln.tools' table when its header covers <see cref="Table.HotbarSlot"/>, else null. kiln-tools registers it
    /// when it loads: a miss is asked again at the next read.</summary>
    public static Table* Members
    {
        get
        {
            var backend = Backend.Current;
            ServiceHeader* h;
            if (_found is { } found && ReferenceEquals(found.Backend, backend)) h = (ServiceHeader*)found.Table;
            else
            {
                h = Services.Get<ServiceHeader>(Service, 1);
                if (h != null) _found = new Found(backend, (nint)h);
            }
            return h != null && h->Size >= (uint)sizeof(Table) && ((Table*)h)->HotbarSlot != null ? (Table*)h : null;
        }
    }
}

/// <summary>kiln.client.game_input v4 (native/core/abi/services/kiln_client_game_input.h; v1 since 0.2.0-dev.31.30, v2's hold
/// since 0.2.0-dev.32.16, v3's subscribe2, play and play_step since 0.2.0-dev.33.18, v4's play_held since 0.2.0-dev.33.23). Byte-exact with the header: Kiln.Api.Tests' GameInputTests check every size and offset.</summary>
internal static unsafe class GameInputNative
{
    public const string Service = "kiln.client.game_input";
    public const int Ok = 0, InvalidArgument = 1, Unavailable = 3, BufferTooSmall = 5, Revoked = 6, NotFound = 2;
    public const uint ReasonNone = 0, ReasonNoSample = 1, ReasonStale = 2;
    public const uint FlagBowDrawn = 1;
    public const uint HoldActionbar = 1;  // KILN_GAME_HOLD_ACTIONBAR
    public const int V1Size = 40;         // the table up to unsubscribe (v1)
    public const int V2Size = 48;         // ... up to hold (v2)
    public const int V3Size = 72;         // ... up to play_step (v3)
    public const int V4Size = 80;         // ... up to play_held (v4)
    public const int V5Size = 88;         // ... up to held_in_game (v5)
    public const int MovementSize = 96;   // ... up to movement (1.0)
    public const int TapOrHoldSize = 104; // ... up to tap_or_hold (1.0)
    public const uint MovementShared = 1; // KILN_GAME_MOVEMENT_SHARED
    public const uint MaxTapMs = 10000;   // hold_ms and tap_gap_ms
    public const uint MinRepeatMs = 50;
    public const int MaxSubscriptions = 64;
    public const int ActionCount = 11;
    public const uint StepPress = 1, StepHold = 2, StepRelease = 3, StepSelect = 4, StepSelectAmmo = 5;  // KILN_GAME_STEP_*
    public const uint StepStick = 1, StepRelative = 2;  // KILN_GAME_STEP_STICK, _RELATIVE
    public const uint ResultQueued = 1, ResultAccepted = 2, ResultRefused = 3;       // KILN_GAME_RESULT_*
    public const uint ResultUnchecked = 1;                                           // KILN_GAME_RESULT_UNCHECKED
    public const int MaxSteps = 16;                                                  // KILN_GAME_PLAY_MAX_STEPS
    public const uint MaxSamples = 36000;                                            // KILN_GAME_PLAY_MAX_SAMPLES

    /// <summary>The bit of an action in the masks; 0 for a value outside <see cref="GameAction"/>.</summary>
    public static uint Bit(GameAction action) => (uint)action < ActionCount ? 1u << (int)action : 0u;

    /// <summary>KilnGameInputSample (72 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Sample
    {
        public uint Size, Player, ClientSession, Step, Held, Pressed, Press, Release;
        public int HeldKind;
        public uint HeldItem, Flags, Gate;
        public ulong Digital, Sequence, AgeNs;
    }

    /// <summary>KilnGameInputHold (16 bytes, v2).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct HoldSpec
    {
        public uint Size, Flags, Release, Reserved;
    }

    /// <summary>KilnGameInputMovement (24 bytes, 1.0).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Movement
    {
        public uint Size, Flags;
        public float PlayerX, PlayerY, GameX, GameY;
    }

    /// <summary>KilnGameInputTapHold (24 bytes, 1.0).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TapHoldSpec
    {
        public uint Size, Source, Tap, Hold, HoldMs, TapGapMs;
    }

    /// <summary>KilnGameInputStep (32 bytes, v3).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Step
    {
        public uint Size, Kind, Action, Samples, Flags;
        public int Slot;
        public float StickX, StickY;
    }

    /// <summary>KilnGameInputResult (48 bytes, v3).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Result
    {
        public uint Size, Status, Reason, Gate, Flags, Samples, FirstStep, LastStep;
        public ulong FirstSequence, LastSequence;
    }

    /// <summary>KilnClientGameInputApi (104 bytes; a v5 table ends at <see cref="V5Size"/>, before <see cref="Table.ReadMovement"/>; a v1 table ends at <see cref="V1Size"/>, before <see cref="Hold"/>; a v2
    /// table at <see cref="V2Size"/>, before <see cref="Subscribe2"/>; a v3 table at <see cref="V3Size"/>, before
    /// <see cref="PlayHeld"/>; a v4 table at <see cref="V4Size"/>, before <see cref="HeldInGame"/>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<Sample*, uint*, int> Last;
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<Sample*, void*, void>, void*, ulong*, int> Subscribe;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, delegate* unmanaged[Cdecl]<Sample*, void*, byte>, void*, ulong*, int> Repeat;
        public delegate* unmanaged[Cdecl]<ulong, int> Unsubscribe;
        public delegate* unmanaged[Cdecl]<ulong, HoldSpec*, ulong*, int> Hold;  // v2: read only when HasHold
        public delegate* unmanaged[Cdecl]<ulong, uint, delegate* unmanaged[Cdecl]<Sample*, void*, void>, void*, ulong*, int> Subscribe2;  // v3: HasPlay
        public delegate* unmanaged[Cdecl]<ulong, uint, delegate* unmanaged[Cdecl]<Result*, void*, void>, ulong*, int> Play;  // v3
        public delegate* unmanaged[Cdecl]<ulong, Step*, void*, Result*, int> PlayStep;  // v3
        public delegate* unmanaged[Cdecl]<ulong, uint*, int> PlayHeld;  // v4: read only when HasPlayHeld
        public delegate* unmanaged[Cdecl]<uint*, int> HeldInGame;       // v5: read only when HasHeldInGame
        public delegate* unmanaged[Cdecl]<Movement*, int> ReadMovement;  // 1.0 movement: HasMovement
        public delegate* unmanaged[Cdecl]<ulong, TapHoldSpec*, delegate* unmanaged[Cdecl]<Sample*, void*, byte>,
            delegate* unmanaged[Cdecl]<uint, Sample*, void*, void>, void*, ulong*, int> TapOrHold;  // 1.0: HasTapOrHold
    }

    /// <summary>The table has v2's hold (its header covers it).</summary>
    public static bool HasHold(Table* t) => t != null && t->Header.Size >= V2Size && t->Hold != null;

    /// <summary>The table has v3's subscribe2, play and play_step (its header covers them).</summary>
    public static bool HasPlay(Table* t) =>
        t != null && t->Header.Size >= V3Size && t->Subscribe2 != null && t->Play != null && t->PlayStep != null;

    /// <summary>The table has v4's play_held (its header covers it).</summary>
    public static bool HasPlayHeld(Table* t) => HasPlay(t) && t->Header.Size >= V4Size && t->PlayHeld != null;

    /// <summary>The table has v5's held_in_game (its header covers it).</summary>
    public static bool HasHeldInGame(Table* t) => HasPlayHeld(t) && t->Header.Size >= V5Size && t->HeldInGame != null;

    /// <summary>The table has 1.0's movement (its header covers it).</summary>
    public static bool HasMovement(Table* t) => t != null && t->Header.Size >= MovementSize && t->ReadMovement != null;

    /// <summary>The table has 1.0's tap_or_hold (its header covers it).</summary>
    public static bool HasTapOrHold(Table* t) => t != null && t->Header.Size >= TapOrHoldSize && t->TapOrHold != null;

    private sealed record Found(IKilnBackend Backend, nint Table);
    private static volatile Found? _found;

    /// <summary>kiln.client.game_input's table (any size), or null.</summary>
    public static ServiceHeader* Header
    {
        get
        {
            var backend = Backend.Current;
            if (_found is { } found && ReferenceEquals(found.Backend, backend)) return (ServiceHeader*)found.Table;
            var h = Services.Get<ServiceHeader>(Service, 1);
            if (h != null) _found = new Found(backend, (nint)h);
            return h;
        }
    }

    /// <summary>The table when it has every v1 member, else null (v2's <see cref="Table.Hold"/>: <see cref="HasHold"/>).</summary>
    public static Table* Members
    {
        get
        {
            var h = Header;
            return h != null && h->Size >= V1Size ? (Table*)h : null;
        }
    }
}
