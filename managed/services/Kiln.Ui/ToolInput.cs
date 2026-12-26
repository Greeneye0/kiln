// SPDX-License-Identifier: MIT
// Kiln.ToolInput (since 0.2.0-dev.32.16): a mod's tool input session. While it is active, Kiln holds back from the game the
// keys, mouse buttons and wheel notches the mod chose and hands them to the mod, and (through kiln.client.game_input's hold)
// keeps the game's action bar on its slot and the game actions the mod chose released, whatever the player bound them to.
// Movement, the camera, jump and the glider pass through unless the mod lists them. The session ends, with a reason the mod
// sees, when a game screen opens over play, the local player dies, the client world changes, the mod unloads, or the mod
// closes it. Mechanism only: the mod picks every key; Kiln adds none.
// It composes what exists: KeyInput (an owning listener for keys and the left and right buttons, KeyListenFlags.Own; a plain
// listener for the wheel's notches, which cannot be owned), GameInput's v2 hold (Kiln.Client, internal), Ui.Screens and
// Kiln.Players' Dead state. The wheel reaches the game only as raw input and window messages, which kiln.ui edits before the
// game reads them, so a kept notch never cycles the hotbar; Hotbar also holds it for the slot keys, a pad and any other
// binding (docs/re/game-input.md "The action bar's selection").
using System.Collections.Frozen;

namespace Kiln;

/// <summary>Why a tool input session ended (<see cref="ToolInputSession.Ended"/>). Since 0.2.0-dev.32.16.</summary>
public enum ToolInputEnd
{
    /// <summary>Not ended: the session is active, or it never began (<see cref="ToolInputSession.Ok"/> false).</summary>
    None = 0,

    /// <summary>The mod ended it (<see cref="ToolInputSession.Dispose"/>).</summary>
    Closed = 1,

    /// <summary>A game screen opened over play: the pause menu, the inventory or another tab of the in-game menu, the map, a
    /// crafting menu, a chest, a dialog, the text chat (any <see cref="ScreenKind"/> but <see cref="ScreenKind.InGame"/>).
    /// Kiln's own menu and windows do not end it: while they have the input the session takes nothing.</summary>
    GameMenu = 2,

    /// <summary>The local player died (Kiln.Players' <see cref="PlayerStateId.Dead"/>).</summary>
    Death = 3,

    /// <summary>The client world ended or changed, or the local player is another entity (leaving the world, joining
    /// another).</summary>
    World = 4,

    /// <summary>The mod that began it is unloading.</summary>
    Unloaded = 5,
}

/// <summary>One notch of the mouse wheel a session took (<see cref="ToolInputOptions.Wheel"/>). Since 0.2.0-dev.32.16.</summary>
/// <param name="Delta">+1 for a notch up (or right, <paramref name="Horizontal"/>), -1 for down (or left).</param>
/// <param name="Horizontal">A tilt of the wheel (left or right) rather than a turn.</param>
/// <param name="Mods">Ctrl, Shift and Alt held at the notch.</param>
public readonly record struct ToolInputWheel(int Delta, bool Horizontal, KeyMods Mods);

/// <summary>What <see cref="ToolInput.Begin"/> holds back from the game and hands to the mod. Every input is the mod's
/// choice: Kiln takes nothing it is not given. Since 0.2.0-dev.32.16.</summary>
public sealed class ToolInputOptions
{
    /// <summary>A name for kiln.log and the refusals of other sessions; null or empty: the mod's id.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Keyboard keys taken with any modifiers, as <see cref="KeyPress.Code"/> gives them (the Keys page's codes:
    /// letters and digits are their virtual keys, 0x41 'A', 0x31 '1'; the middle and side mouse buttons are 0x04 to 0x06).
    /// A taken press, its repeats and its release go to <see cref="OnKey"/> and never to the game.</summary>
    public IReadOnlyCollection<uint> Keys { get; init; } = [];

    /// <summary>Presses taken only with exactly these modifiers (Ctrl+Z, Shift+R); the same key with other modifiers goes on
    /// to the game. <see cref="KeyChord.VirtualKey"/> is a <see cref="KeyPress.Code"/> as in <see cref="Keys"/>.</summary>
    public IReadOnlyCollection<KeyChord> Chords { get; init; } = [];

    /// <summary>The wheel's notches go to <see cref="OnWheel"/> (with the modifiers held), not to the game.</summary>
    public bool Wheel { get; init; }

    /// <summary>The left and right mouse buttons over the game's view go to <see cref="OnKey"/> (press, release, with
    /// <see cref="KeyPress.Position"/>), not to the game. Over a Kiln window or while Kiln's menu is open they stay
    /// Kiln's.</summary>
    public bool Pointer { get; init; }

    /// <summary>The game's action bar (hotbar) keeps its slot, whatever the player bound to change it: the wheel, the slot
    /// keys, a pad (capability <c>client.actionbar_hold</c>, <see cref="ToolInput.HotbarAvailable"/>). Since 1.0.0 the bar
    /// also keeps its page (the swap to the other bar, Alt by default), a swap key held past the session's end included
    /// (capability <c>client.actionbar_page_hold</c>; where it is off, only the page can still change). Combine it with
    /// <see cref="Wheel"/> to get the notches as well.</summary>
    public bool Hotbar { get; init; }

    /// <summary>The game's own actions held released at every input sample, whatever the player bound them to (capability
    /// <c>client.game_input</c>, <see cref="GameInput.Available"/>): <see cref="GameAction.PrimaryAttack"/> and
    /// <see cref="GameAction.SecondaryAttack"/> keep a tool from swinging or drawing the bow.</summary>
    public IReadOnlyCollection<GameAction> HoldActions { get; init; } = [];

    /// <summary>A taken key or button: its press, repeats and release (<see cref="KeyPress.Owned"/> for the repeats and the
    /// release; <see cref="KeyPress.Ended"/> when ownership ended early, at a focus loss). Runs on the game's window thread as
    /// the mod, before the game would have seen the input: keep it short.</summary>
    public Action<KeyPress>? OnKey { get; init; }

    /// <summary>A taken notch of the wheel. Window thread, as the mod.</summary>
    public Action<ToolInputWheel>? OnWheel { get; init; }

    /// <summary>Once, when the session ends, with the reason, on the thread that ended it (as the mod; not for
    /// <see cref="ToolInputEnd.Unloaded"/>, where the mod is already going).</summary>
    public Action<ToolInputEnd>? OnEnd { get; init; }
}

/// <summary>A tool input session (<see cref="ToolInput.Begin"/>). Dispose it to end it. Since 0.2.0-dev.32.16.</summary>
public sealed class ToolInputSession : IDisposable, IKilnResult
{
    private readonly ToolInputOptions _options;
    private readonly ToolInputRouter _router;
    private readonly ModContext? _mod;
    private readonly HashSet<uint> _down = [];
    private IDisposable? _keys, _wheel, _hold;
    private Action? _retire;  // on the mod's Retiring while active
    private int _ended;  // a ToolInputEnd; None while active

    internal ToolInputSession(ToolInputOptions options, ModContext? mod, string name, string? reason, uint world, EntityId player)
    {
        _options = options;
        _router = new ToolInputRouter(options);
        _mod = mod;
        DisplayName = name;
        Reason = reason;
        Ok = reason == null;
        World = world;
        Player = player;
    }

    /// <summary>The session began. False: <see cref="Reason"/> says why, and nothing was taken.</summary>
    public bool Ok { get; }

    /// <summary>Why it did not begin; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; }

    /// <summary>Its name: <see cref="ToolInputOptions.DisplayName"/>, else the mod's id. Never null.</summary>
    public string DisplayName { get; }

    /// <summary>It began and has not ended.</summary>
    public bool Active => Ok && Volatile.Read(ref _ended) == (int)ToolInputEnd.None;

    /// <summary>Why it ended; <see cref="ToolInputEnd.None"/> while active or when it never began.</summary>
    public ToolInputEnd Ended => (ToolInputEnd)Volatile.Read(ref _ended);

    /// <summary>A key or button the session took (<see cref="ToolInputOptions.Keys"/>, <see cref="ToolInputOptions.Chords"/>,
    /// <see cref="ToolInputOptions.Pointer"/>) is down now: pressed, its release not yet come. <paramref name="code"/> is a
    /// <see cref="KeyPress.Code"/> as in <see cref="ToolInputOptions.Keys"/> (the left and right buttons: 0x01, 0x02). Any
    /// thread.</summary>
    public bool IsDown(uint code)
    {
        lock (_down) return Active && _down.Contains(code);
    }

    /// <summary>Ends the session (<see cref="ToolInputEnd.Closed"/>); nothing after it. Any thread, also inside its own
    /// handlers.</summary>
    public void Dispose() => End(ToolInputEnd.Closed);

    internal ModContext? Mod => _mod;
    internal uint World { get; }
    internal EntityId Player { get; }

    internal void Start(IDisposable? keys, IDisposable? wheel, IDisposable? hold)
    {
        // full fences (not plain stores): End's CAS then DisposeParts on another thread must see these, or this must see
        // its end; a plain store could pass the read of _ended below and leave a part in after the end
        Interlocked.Exchange(ref _keys, keys);
        Interlocked.Exchange(ref _wheel, wheel);
        Interlocked.Exchange(ref _hold, hold);
        if (!Active) DisposeParts();  // ended while its parts went in (a screen opened): nothing stays taken
    }

    // The mod's unload ends it; an earlier end takes the handler off again (a mod may begin many sessions in one load).
    internal void EndAtUnload(ModContext mod)
    {
        Action retire = () => End(ToolInputEnd.Unloaded);
        Volatile.Write(ref _retire, retire);
        if (!mod.TryOnRetiring(retire))
        {
            // gone meanwhile: no subscription (it would never run); the session ends now, as the unload would have ended it
            Volatile.Write(ref _retire, null);
            End(ToolInputEnd.Unloaded);
            return;
        }
        if (!Active) Unwatch();
        if (!mod.Alive) End(ToolInputEnd.Unloaded);  // retired meanwhile: its Retiring may have run already
    }

    private void Unwatch()
    {
        if (_mod != null && Interlocked.Exchange(ref _retire, null) is { } retire) _mod.Retiring -= retire;
    }

    // The owning listener: a press the router takes is the session's (and the mod's), then its repeats and release.
    internal bool OnOwned(KeyPress p)
    {
        if (!p.Owned)
        {
            if (!Active || !_router.Takes(p)) return false;
            lock (_down) _down.Add(p.Code);
        }
        else if (!p.Down)
            lock (_down) _down.Remove(p.Code);
        if (Active && _options.OnKey is { } fn) UiModCalls.Invoke(_mod, fn, p, $"ToolInput '{DisplayName}' OnKey");
        return true;
    }

    // The plain listener: the wheel's notches only (it is asked for the middle and side buttons and keys as well).
    internal bool OnPlain(KeyPress p)
    {
        if (!Active || !_router.TakesWheel(p)) return false;
        if (_options.OnWheel is { } fn) UiModCalls.Invoke(_mod, fn, ToolInputRouter.WheelOf(p), $"ToolInput '{DisplayName}' OnWheel");
        return true;
    }

    /// <summary>Ends it once with <paramref name="why"/>: the listeners and the hold go (an owned press's release then
    /// reaches nobody, still not the game), then OnEnd (unless <paramref name="notify"/> is false: a start that failed).
    /// False when it had ended already.</summary>
    internal bool End(ToolInputEnd why, bool notify = true)
    {
        if (!Ok || Interlocked.CompareExchange(ref _ended, (int)why, (int)ToolInputEnd.None) != (int)ToolInputEnd.None) return false;
        DisposeParts();
        Unwatch();
        lock (_down) _down.Clear();
        ToolInput.Ended(this);
        if (!notify) return true;
        UiEngine.Log(LogLevel.Info, $"tool input '{DisplayName}' ended: {why}");
        if (why != ToolInputEnd.Unloaded && _options.OnEnd is { } fn)
            UiModCalls.Invoke(_mod, fn, why, $"ToolInput '{DisplayName}' OnEnd");
        return true;
    }

    private void DisposeParts()
    {
        foreach (var d in (IDisposable?[])[Interlocked.Exchange(ref _keys, null), Interlocked.Exchange(ref _wheel, null),
                     Interlocked.Exchange(ref _hold, null)])
        {
            try
            {
                d?.Dispose();
            }
            catch (Exception e)
            {
                UiEngine.Log(LogLevel.Error, $"tool input '{DisplayName}': ending: {e}");
            }
        }
    }
}

/// <summary>Tool input sessions: a mod holds keys, mouse buttons, the wheel, the hotbar and game actions back from the game
/// while one of its tools is in use, and gets them itself. One session at a time in the game. Game client only. Since
/// 0.2.0-dev.32.16.</summary>
/// <remarks>Capability row <c>ui.tool_input</c>: Kiln's overlay input that owns presses (kiln.ui.input), the game's screens
/// (feature <c>ui.screens</c>, which ends a session at a menu) and a game client. <see cref="ToolInputOptions.Hotbar"/>
/// needs <c>client.actionbar_hold</c> as well and <see cref="ToolInputOptions.HoldActions"/> <c>client.game_input</c>; a
/// session that asks for one of them where it is off does not begin (its <see cref="ToolInputSession.Reason"/> names the
/// row).</remarks>
[ClientOnly]
public static class ToolInput
{
    internal const string Capability = "ui.tool_input";

    private static readonly object Gate = new();
    private static ToolInputSession? _current;
    internal static IToolInputHost Host = new ToolInputGameHost();

    /// <summary>Sessions can begin here (capability <c>ui.tool_input</c>).</summary>
    [CapabilityGuard(Capability)]
    public static bool Available => Host.State().Ok;

    /// <summary><see cref="ToolInputOptions.Hotbar"/> works here (capabilities <c>ui.tool_input</c> and
    /// <c>client.actionbar_hold</c>).</summary>
    [CapabilityGuard(GameInput.ActionbarCapability)]
    public static bool HotbarAvailable => Available && Host.HotbarState() == null;

    /// <summary>Begins a session with <paramref name="options"/>: from now until it ends, what they name is the mod's and
    /// not the game's. Not <see cref="ToolInputSession.Ok"/> (with the reason) where <see cref="Available"/> is false, a
    /// game screen is open or the player is dead or not in a world, another session is active, or a piece the options ask for
    /// is off here. The session belongs to the calling mod. A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
    /// begins nothing: not Ok, with the reason "the mod has unloaded" (since 1.0). Any thread.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">The options take and hold nothing, or name a key a session cannot take (the
    /// left and right buttons: <see cref="ToolInputOptions.Pointer"/>; the wheel: <see cref="ToolInputOptions.Wheel"/>; a
    /// pad's button; 0).</exception>
    /// <exception cref="ArgumentOutOfRangeException">An action that is no <see cref="GameAction"/>.</exception>
    /// <exception cref="InvalidOperationException">Not called from mod code, or the mod is unloading.</exception>
    public static ToolInputSession Begin(ToolInputOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ToolInputRouter.Validate(options);
        // a late call begins nothing (not Ok, "the mod has unloaded"), where it threw "call it from mod code" before 1.0
        if (!UiModCalls.TryCaller("ToolInput.Begin", out var caller))
            return new ToolInputSession(options, null, string.IsNullOrEmpty(options.DisplayName) ? "Tool input" : options.DisplayName,
                UiModCalls.Unloaded, 0, EntityId.None);
        var mod = caller ?? throw new InvalidOperationException("tool input sessions belong to a mod: call ToolInput.Begin from mod code");
        UiModCalls.RequireAlive(mod);
        var name = string.IsNullOrEmpty(options.DisplayName) ? mod.Info.Id : options.DisplayName;
        var facts = Host.Facts();
        var why = Refusal(options, facts);
        ToolInputSession session;
        lock (Gate)
        {
            if (why == null && _current is { Active: true } other)
                why = $"the tool input session '{other.DisplayName}' of mod '{other.Mod?.Info.Id ?? "kiln"}' is active";
            session = new ToolInputSession(options, mod, name, why, facts.World, facts.Player);
            if (why != null) return session;
            _current = session;
        }
        // the hold first (it may refuse), then the listeners: a press can come as soon as one is in
        IDisposable? hold = null, keys = null, wheel = null;
        string? failed = null;
        try
        {
            if (options.Hotbar || options.HoldActions.Count > 0)
                hold = Host.Hold(mod, options.Hotbar, options.HoldActions, out failed);
            if (failed == null && (options.Keys.Count > 0 || options.Chords.Count > 0 || options.Pointer))
            {
                var flags = KeyListenFlags.Own | (options.Pointer ? KeyListenFlags.Pointer : 0) |
                            (options.Keys.Any(MouseKeys.IsButton) || options.Chords.Any(c => MouseKeys.IsButton(c.VirtualKey)) ? KeyListenFlags.Mouse : 0);
                keys = Host.Listen(session.OnOwned, flags, out failed);
            }
            if (failed == null && options.Wheel)
                wheel = Host.Listen(session.OnPlain, KeyListenFlags.Mouse, out failed);
        }
        catch
        {
            // a piece threw (KeyInput.Listen when the mod began to unload on another thread): what went in goes again, and
            // this session must not stay the active one (it would refuse every later Begin and keep its hold)
            session.Start(keys, wheel, hold);
            session.End(ToolInputEnd.Closed, notify: false);
            throw;
        }
        session.Start(keys, wheel, hold);
        if (failed != null)
        {
            // a piece refused after the checks: nothing stays taken; the mod sees a session that ended at once
            UiEngine.Log(LogLevel.Warn, $"tool input '{name}' of mod '{mod.Info.Id}' did not begin: {failed}");
            session.End(ToolInputEnd.Closed, notify: false);
            return new ToolInputSession(options, mod, name, failed, facts.World, facts.Player);
        }
        session.EndAtUnload(mod);
        Host.WatchTicks();
        UiEngine.Log(LogLevel.Info, $"tool input '{name}' of mod '{mod.Info.Id}' began");
        return session;
    }

    /// <summary>Why <paramref name="options"/> cannot begin now; null when they can.</summary>
    internal static string? Refusal(ToolInputOptions options, in ToolInputFacts facts)
    {
        var state = Host.State();
        if (!state.Ok) return $"tool input is unavailable here ({Capability}: {state.Why})";
        if (ToolInputRouter.EndFor(facts, facts.World, facts.Player) is { } end)
            return end switch
            {
                ToolInputEnd.World => "not in a world with a local player",
                ToolInputEnd.GameMenu => $"a game screen is open ({facts.Screen})",
                _ => "the local player is dead",
            };
        if (options.Hotbar && Host.HotbarState() is { } hotbar) return $"the hotbar cannot be held here ({hotbar})";
        if (options.HoldActions.Count > 0 && Host.ActionsState() is { } actions) return $"game actions cannot be held here ({actions})";
        return null;
    }

    /// <summary>The active session's end checks against the facts now (Kiln's client tick; a test calls it).</summary>
    internal static void Check()
    {
        var s = Volatile.Read(ref _current);
        if (s is not { Active: true }) return;
        if (ToolInputRouter.EndFor(Host.Facts(), s.World, s.Player) is { } end) s.End(end);
    }

    /// <summary>The game's screen changed (Ui.Screens, the game's UI thread): a screen over play ends the session.</summary>
    internal static void ScreenChanged(GameScreen current)
    {
        var s = Volatile.Read(ref _current);
        if (s is not { Active: true } || current.Kind == ScreenKind.InGame) return;
        var facts = Host.Facts() with { Screen = current.Kind };
        if (ToolInputRouter.EndFor(facts, s.World, s.Player) is { } end) s.End(end);
    }

    internal static void Ended(ToolInputSession s)
    {
        lock (Gate)
            if (ReferenceEquals(_current, s)) _current = null;
    }

    /// <summary>The row <c>ui.tool_input</c> (UiCaps).</summary>
    internal static (bool Ok, CapabilityReason Reason, string Why) State() => Host.State();

    internal static void ResetForTests(IToolInputHost host)
    {
        lock (Gate) _current = null;
        Host = host;
    }
}

/// <summary>The facts a session's ends are read from.</summary>
internal readonly record struct ToolInputFacts(bool InGame, uint World, EntityId Player, ScreenKind? Screen, bool? Dead);

/// <summary>A session's routing table and end rules (pure: host-tested).</summary>
internal sealed class ToolInputRouter
{
    private readonly FrozenSet<uint> _keys;
    private readonly FrozenSet<KeyChord> _chords;
    private readonly bool _pointer, _wheel;

    public ToolInputRouter(ToolInputOptions o)
    {
        _keys = o.Keys.ToFrozenSet();
        _chords = o.Chords.Select(c => c with { Mods = c.Mods & ModMask }).ToFrozenSet();
        _pointer = o.Pointer;
        _wheel = o.Wheel;
    }

    private const KeyMods ModMask = KeyMods.Ctrl | KeyMods.Shift | KeyMods.Alt;

    /// <summary>The options can make a session: they take or hold something, and only what a session can take.</summary>
    public static void Validate(ToolInputOptions o)
    {
        foreach (var a in o.HoldActions)
            if (GameInputNative.Bit(a) == 0) throw new ArgumentOutOfRangeException(nameof(o), a, "not a GameAction");
        foreach (var k in o.Keys.Concat(o.Chords.Select(c => c.VirtualKey)))
        {
            if (k is 0x01 or 0x02)
                throw new ArgumentException($"key 0x{k:X}: the left and right mouse buttons come with ToolInputOptions.Pointer", nameof(o));
            if (MouseKeys.IsWheel(k)) throw new ArgumentException($"key 0x{k:X}: the wheel's notches come with ToolInputOptions.Wheel", nameof(o));
            if (k == 0 || k > 0xFF && !MouseKeys.IsWheel(k))
                throw new ArgumentException($"key 0x{k:X}: a session takes keyboard keys and the middle and side mouse buttons (0x01 to 0xFF)", nameof(o));
        }
        if (o.Keys.Count == 0 && o.Chords.Count == 0 && !o.Wheel && !o.Pointer && !o.Hotbar && o.HoldActions.Count == 0)
            throw new ArgumentException("the options take and hold nothing", nameof(o));
    }

    /// <summary>An owning listener's press is the session's: never while Kiln's overlay has the input; the left and right
    /// buttons with Pointer; a key by its code with any modifiers (Keys) or with exactly the chord's (Chords).</summary>
    public bool Takes(in KeyPress p)
    {
        if (p.Captured || p.TextInput || p.IsPad) return false;
        if (p.IsPointer) return _pointer;
        var code = p.Code;
        return _keys.Contains(code) || _chords.Contains(new KeyChord(code, p.Mods & ModMask));
    }

    /// <summary>A notch of the wheel is the session's (Wheel), never while Kiln's overlay has the input.</summary>
    public bool TakesWheel(in KeyPress p) => _wheel && MouseKeys.IsWheel(p.VirtualKey) && p.Down && !p.Captured && !p.TextInput;

    public static ToolInputWheel WheelOf(in KeyPress p) => p.VirtualKey switch
    {
        MouseKeys.WheelUp => new(1, false, p.Mods & ModMask),
        MouseKeys.WheelDown => new(-1, false, p.Mods & ModMask),
        MouseKeys.WheelLeft => new(-1, true, p.Mods & ModMask),
        _ => new(1, true, p.Mods & ModMask),
    };

    /// <summary>Why a session that began in <paramref name="world"/> as <paramref name="player"/> ends with
    /// <paramref name="f"/>; null when it goes on. The world first (also a screen outside any world: the title, the main
    /// menu, loading), then a game screen over play, then death; an unknown screen or state ends nothing.</summary>
    public static ToolInputEnd? EndFor(in ToolInputFacts f, uint world, EntityId player)
    {
        if (!f.InGame || f.World == 0 || f.World != world || f.Player == EntityId.None || f.Player != player ||
            f.Screen is ScreenKind.None or ScreenKind.Title or ScreenKind.MainMenu or ScreenKind.Loading)
            return ToolInputEnd.World;
        if (f.Screen is { } screen && screen != ScreenKind.InGame) return ToolInputEnd.GameMenu;
        if (f.Dead == true) return ToolInputEnd.Death;
        return null;
    }
}

/// <summary>What a session needs of the game (the game's own in <see cref="ToolInputGameHost"/>; a test's fake).</summary>
internal interface IToolInputHost
{
    (bool Ok, CapabilityReason Reason, string Why) State();
    string? HotbarState();   // null: ToolInputOptions.Hotbar works here
    string? ActionsState();  // null: ToolInputOptions.HoldActions works here
    ToolInputFacts Facts();
    IDisposable? Listen(Func<KeyPress, bool> onKey, KeyListenFlags flags, out string? why);
    IDisposable? Hold(ModContext mod, bool hotbar, IReadOnlyCollection<GameAction> actions, out string? why);
    void WatchTicks();
}

/// <summary>The game's: kiln.ui.input and kiln.ui's screens, kiln.client.game_input's hold, Kiln.Client and Kiln.Players.</summary>
internal sealed unsafe class ToolInputGameHost : IToolInputHost
{
    private int _ticks;

    public (bool Ok, CapabilityReason Reason, string Why) State()
    {
        if (!Client.IsClient) return (false, CapabilityReason.WrongSide, "tool input belongs to a game client");
        if (UiNative.T == null) return (false, CapabilityReason.ServiceMissing, "kiln.ui (Kiln's overlay) is not here");
        if (UiNative.Input == null)
            return (false, CapabilityReason.ServiceOlder, "kiln.ui.input is not here (a kiln-ui.dll before 0.2.0-dev.31.13): presses cannot be owned");
        if (!Capabilities.Is("ui.screens"))
            return (false, CapabilityReason.SymbolMissing, $"the game's screens are not known here, so a menu could not end a session (ui.screens: {Capabilities.Why("ui.screens")})");
        return (true, CapabilityReason.None, "");
    }

    public string? HotbarState() =>
        Capabilities.Is(GameInput.ActionbarCapability) ? null : $"{GameInput.ActionbarCapability}: {Capabilities.Why(GameInput.ActionbarCapability)}";

    public string? ActionsState() =>
        Capabilities.Is(GameInput.Capability) ? null : $"{GameInput.Capability}: {Capabilities.Why(GameInput.Capability)}";

    public ToolInputFacts Facts()
    {
        var player = Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None;
        ScreenKind? screen = Ui.Screens.Available ? Ui.Screens.Current.Kind : null;
        bool? dead = player != EntityId.None ? PlayerStates.Check(player, PlayerStateId.Dead) : null;
        return new ToolInputFacts(Client.InGame, Client.ClientWorldSession, player, screen, dead);
    }

    public IDisposable? Listen(Func<KeyPress, bool> onKey, KeyListenFlags flags, out string? why)
    {
        var l = KeyInput.Listen(onKey, flags);
        why = l.Ok ? null : l.Reason ?? "kiln.ui refused the key listener";
        return l.Ok ? l : null;
    }

    public IDisposable? Hold(ModContext mod, bool hotbar, IReadOnlyCollection<GameAction> actions, out string? why) =>
        GameInput.Hold(mod, hotbar, actions, out why);

    // Kiln's own client tick (no mod owns it): the active session's death and world checks, once a step.
    public void WatchTicks()
    {
        if (Interlocked.Exchange(ref _ticks, 1) != 0) return;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            Client.Tick += OnTick;
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    private static void OnTick(in TickInfo tick)
    {
        try
        {
            ToolInput.Check();
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Error, $"tool input: {e}");
        }
    }
}
