// SPDX-License-Identifier: MIT
// GameInput.Share and GameInput.Shares (since Kiln 1.0): a mod takes some of what the game reads of the player's input
// while a share lives: a stick, a trigger, the mouse's look, the movement, the whole controller, or the mouse for a panel.
// The rules (who wins, the ends, giving back) are kiln.ui.input's (native/core/abi/services/kiln_ui_input.h share_take ..
// share_list; native/services/ui/input_share.h); this is their managed face, with two things of its own: a share tied to a
// window ends with it (and closes it when the player leaves it), and a share with an Update is asked for its values at each
// client step and ends when that throws. Here because kiln.ui.input is Kiln.Ui's binding and a share can hold a UiWindow;
// the members are C# extensions on GameInput (Kiln.Client).
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What a <see cref="GameInputShare"/> takes from the game. Since Kiln 1.0.</summary>
[Flags]
public enum GameInputChannels
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>A controller's left stick, as the game reads it: <see cref="GameInputFilter.LeftStick"/> instead.</summary>
    LeftStick = 1,

    /// <summary>A controller's right stick: <see cref="GameInputFilter.RightStick"/> instead.</summary>
    RightStick = 2,

    /// <summary>A controller's left trigger: <see cref="GameInputFilter.LeftTrigger"/> instead.</summary>
    LeftTrigger = 4,

    /// <summary>A controller's right trigger: <see cref="GameInputFilter.RightTrigger"/> instead.</summary>
    RightTrigger = 8,

    /// <summary>The mouse motion the game turns the camera with, scaled by <see cref="GameInputFilter.MouseLook"/> (0 holds
    /// the camera).</summary>
    MouseLook = 16,

    /// <summary>The whole controller, for a panel: the game sees an idle pad; <see cref="PadInput"/> and key listeners still
    /// see every button.</summary>
    Controller = 32,

    /// <summary>The mouse, for a panel; the keyboard stays the game's. In play Kiln draws its own cursor; over the game's map
    /// the panel follows the game's cursor. Escape ends it.</summary>
    Mouse = 64,

    /// <summary>The movement the character walks and a glider steers by, from any device:
    /// <see cref="GameInputFilter.Movement"/> instead.</summary>
    Movement = 128,
}

/// <summary>Why a <see cref="GameInputShare"/> ended (<see cref="GameInputShare.Ended"/>). Since Kiln 1.0.</summary>
public enum GameInputShareEnd
{
    /// <summary>Not ended: the share is active, or it never began (<see cref="GameInputShare.Ok"/> false).</summary>
    None = 0,

    /// <summary>The game window lost the focus.</summary>
    FocusLost = 1,

    /// <summary>The client world ended or changed (leaving it, joining another).</summary>
    WorldChanged = 2,

    /// <summary>The game screen changed under a <see cref="GameInputChannels.Mouse"/> or
    /// <see cref="GameInputChannels.Controller"/> share.</summary>
    ScreenChanged = 3,

    /// <summary>The local player died.</summary>
    Death = 4,

    /// <summary>The player pressed Escape (the newest mouse share).</summary>
    Escape = 5,

    /// <summary>The player held Menu / Start for a second (the newest controller share).</summary>
    MenuHeld = 6,

    /// <summary>The mod ended it: <see cref="GameInputShare.Dispose"/>, or its window closed.</summary>
    Closed = 7,

    /// <summary>The mod that took it is unloading.</summary>
    Unloaded = 8,

    /// <summary><see cref="GameInputShareOptions.Update"/> threw or answered values out of range.</summary>
    Failed = 9,
}

/// <summary>What the game gets instead of the player's input, for the channels a share takes. Every value left at its
/// default means "nothing": a centred stick, a released trigger, a held camera, standing still. Since Kiln 1.0.</summary>
public readonly record struct GameInputFilter
{
    /// <summary>The left stick, right and up positive, each -1..1.</summary>
    public Vector2 LeftStick { get; init; }

    /// <summary>The right stick, right and up positive, each -1..1.</summary>
    public Vector2 RightStick { get; init; }

    /// <summary>The left trigger, 0..1.</summary>
    public float LeftTrigger { get; init; }

    /// <summary>The right trigger, 0..1.</summary>
    public float RightTrigger { get; init; }

    /// <summary>The scale of the mouse motion that turns the camera, 0..4: 0 holds it, 1 leaves it as it is.</summary>
    public float MouseLook { get; init; }

    /// <summary>The movement, right and forward (from where the camera looks) positive, each -1..1: zero stands still.</summary>
    public Vector2 Movement { get; init; }

    internal bool ValidFor(GameInputChannels take)
    {
        static bool In(float v, float lo, float hi) => v >= lo && v <= hi;  // false for NaN
        static bool Stick(Vector2 v) => In(v.X, -1, 1) && In(v.Y, -1, 1);
        return ((take & GameInputChannels.LeftStick) == 0 || Stick(LeftStick))
            && ((take & GameInputChannels.RightStick) == 0 || Stick(RightStick))
            && ((take & GameInputChannels.LeftTrigger) == 0 || In(LeftTrigger, 0, 1))
            && ((take & GameInputChannels.RightTrigger) == 0 || In(RightTrigger, 0, 1))
            && ((take & GameInputChannels.MouseLook) == 0 || In(MouseLook, 0, 4))
            && ((take & GameInputChannels.Movement) == 0 || Stick(Movement));
    }
}

/// <summary>What <c>GameInput.Share</c> takes and how it behaves. Since Kiln 1.0.</summary>
public sealed class GameInputShareOptions
{
    /// <summary>The channels taken from the game; at least one.</summary>
    public required GameInputChannels Take { get; init; }

    /// <summary>What the game gets instead, for the filtering channels. Default: nothing.</summary>
    public GameInputFilter Filter { get; init; }

    /// <summary>What the share is for, shown in <c>GameInput.Shares</c> and kiln.log; null or empty: the mod's id. At most
    /// 63 bytes of UTF-8 are kept.</summary>
    public string? DisplayName { get; init; }

    /// <summary>A Kiln window the share belongs to: the share ends when the window closes, and the window closes when the
    /// share ends because the player left it (Escape, Menu / Start held, the focus, the world, the screen, death) or
    /// <see cref="Update"/> failed. With <see cref="GameInputChannels.Mouse"/> or <see cref="GameInputChannels.Controller"/>
    /// the window takes the pointer and the pad even with <see cref="UiWindowOptions.Interactive"/> false, which is how a
    /// panel lets the keyboard stay the game's. It must be open. A window has one share: a second one with the same window
    /// ends the first (<see cref="GameInputShareEnd.Closed"/>).</summary>
    public UiWindow? Window { get; init; }

    /// <summary>Asked for the values at each client step while the share lives, with the values it has; the answer replaces
    /// them. Runs on the game's main thread. One that throws, or answers a value out of range, ends the share
    /// (<see cref="GameInputShareEnd.Failed"/>).</summary>
    public Func<GameInputFilter, GameInputFilter>? Update { get; init; }

    /// <summary>Once, when the share ends, with the reason, on the thread that saw the end (as the mod; not for
    /// <see cref="GameInputShareEnd.Unloaded"/>).</summary>
    public Action<GameInputShareEnd>? OnEnd { get; init; }
}

/// <summary>One live share (<c>GameInput.Share</c>). Dispose it to give the input back. Since Kiln 1.0.</summary>
public sealed unsafe class GameInputShare : IDisposable, IKilnResult
{
    private const int NativeInvalid = 1, NativeNotFound = 2, NativeBuffer = 5, NativeRevoked = 6;

    // the native end callback's `user`: never a pointer, so a late call after the share is gone finds nothing
    private static readonly ConcurrentDictionary<nint, GameInputShare> Live = new();
    private static long _nextId;
    private static readonly object TickGate = new();
    private static IKilnBackend? _tickBackend;

    private readonly nint _id;
    private readonly ModContext? _mod;
    private readonly Func<GameInputFilter, GameInputFilter>? _update;
    private readonly Action<GameInputShareEnd>? _onEnd;
    private readonly UiWindow? _window;
    private readonly object _valueGate = new();  // _take and _filter are what the native side took last
    private GameInputChannels _take;
    private GameInputFilter _filter;
    private Action? _retire;
    private GameInputFilter _next;
    private ulong _handle;
    private int _ended;

    private GameInputShare(GameInputShareOptions options, ModContext? mod, string name, string? reason)
    {
        _id = (nint)Interlocked.Increment(ref _nextId);
        _mod = mod;
        _update = options.Update;
        _onEnd = options.OnEnd;
        _window = options.Window;
        _take = options.Take;
        _filter = options.Filter;
        DisplayName = name;
        Reason = reason;
        Ok = reason == null;
    }

    /// <summary>The input was taken. False: <see cref="Reason"/> says why, and nothing was.</summary>
    public bool Ok { get; }

    /// <summary>Why it did not begin; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; private set; }

    /// <summary>It began and has not ended.</summary>
    public bool Active => Ok && Volatile.Read(ref _ended) == 0;

    /// <summary>Why it ended; <see cref="GameInputShareEnd.None"/> while it is active or when it never began.</summary>
    public GameInputShareEnd Ended => (GameInputShareEnd)Volatile.Read(ref _ended);

    /// <summary>What it is for. Never null.</summary>
    public string DisplayName { get; }

    /// <summary>The channels it takes.</summary>
    public GameInputChannels Take
    {
        get
        {
            lock (_valueGate) return _take;
        }
    }

    /// <summary>What it gives the game for them.</summary>
    public GameInputFilter Filter
    {
        get
        {
            lock (_valueGate) return _filter;
        }
    }

    // only where kiln.client says so: without it (the test kit has none) kiln.ui.input answers for itself
    internal static bool NotAClient => Client.Available && !Client.IsClient;

    internal bool Panel => Active && (Take & (GameInputChannels.Mouse | GameInputChannels.Controller)) != 0;

    /// <summary>New values for the channels it takes. False when it has ended (or never began). Any thread.</summary>
    /// <exception cref="ArgumentException">A value out of range.</exception>
    public bool Set(GameInputFilter filter) => Set(Take, filter);

    /// <summary>New channels and values; the share keeps its place (a newer one still wins). False when it has ended, or
    /// when the new channels cannot be taken here. Any thread.</summary>
    /// <exception cref="ArgumentException">No channel, an unknown one, or a value out of range.</exception>
    public bool Set(GameInputChannels take, GameInputFilter filter)
    {
        Check(take, filter);
        if (!Active || !UiNative.InputHasShares) return false;
        var s = Build(take, filter, default);
        lock (_valueGate)  // share_set calls no mod code: two threads' sets end with the same values on both sides
        {
            var rc = UiNative.Input->ShareSet(Volatile.Read(ref _handle), &s);
            if (rc != UiNative.Ok) return false;  // NotFound: the native side ended it; its end call says why
            _take = take;
            _filter = filter;
        }
        return true;
    }

    /// <summary>Gives the input back (<see cref="GameInputShareEnd.Closed"/>). Any thread; safe to call twice.</summary>
    public void Dispose() => End(GameInputShareEnd.Closed);

    internal static void Check(GameInputChannels take, in GameInputFilter filter)
    {
        const GameInputChannels all = (GameInputChannels)255;
        if (take == GameInputChannels.None || (take & ~all) != 0) throw new ArgumentException("take at least one channel", nameof(take));
        if (!filter.ValidFor(take)) throw new ArgumentException("a value out of range for a channel taken", nameof(filter));
    }

    private static UiNative.Share Build(GameInputChannels take, in GameInputFilter f, NativeStr why) => new()
    {
        Size = (uint)sizeof(UiNative.Share),
        What = (uint)take,
        LeftX = f.LeftStick.X,
        LeftY = f.LeftStick.Y,
        RightX = f.RightStick.X,
        RightY = f.RightStick.Y,
        LeftTrigger = f.LeftTrigger,
        RightTrigger = f.RightTrigger,
        MouseLook = f.MouseLook,
        MoveX = f.Movement.X,
        MoveY = f.Movement.Y,
        Why = why,
    };

    internal static GameInputShare Begin(GameInputShareOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Check(options.Take, options.Filter);
        if (!UiModCalls.TryCaller("GameInput.Share", (Delegate?)options.Update ?? options.OnEnd, out var caller))
            return Refused(options, null, UiModCalls.Unloaded);
        var mod = caller ?? throw new InvalidOperationException("input shares belong to a mod: call GameInput.Share from mod code");
        UiModCalls.RequireAlive(mod);
        return TakeShare(options, mod);
    }

    // The shared HUD key belongs to Kiln (native owner 0), never to the first panel's mod.
    internal static GameInputShare ForHud(bool pad, Action<GameInputShareEnd> ended) => TakeShare(new()
    {
        Take = pad ? GameInputChannels.Mouse | GameInputChannels.Controller : GameInputChannels.Mouse,
        DisplayName = KilnText.T("hudmouse.key"),
        OnEnd = ended,
    }, null);

    private static GameInputShare TakeShare(GameInputShareOptions options, ModContext? mod)
    {
        if (NotAClient) return Refused(options, mod, "input shares belong to a game client");
        if (!UiNative.InputHasShares)
            return Refused(options, mod, "kiln.ui.input has no input shares here (a Kiln before 1.0, or kiln-ui is not here)");
        if (options.Window is { } closed && (closed.Disposed || !closed.Open)) return Refused(options, mod, "the window is not open");

        var share = new GameInputShare(options, mod, string.IsNullOrEmpty(options.DisplayName) ? mod?.Info.Id ?? "Kiln" : options.DisplayName, null);
        Live[share._id] = share;  // before the take: an end can come on another thread before it returns
        var s = Build(options.Take, options.Filter, Utf8.Of(share.DisplayName));
        ulong handle = 0;
        var rc = UiNative.Input->ShareTake(UiModCalls.OwnerId(mod), &s, &OnEndNative, (void*)share._id, &handle);
        if (rc != UiNative.Ok || handle == 0)
        {
            Live.TryRemove(share._id, out _);
            return Refused(options, mod, rc switch
            {
                NativeRevoked => $"mod '{mod?.Info.Id}' is unloading",
                NativeBuffer => "32 input shares are live already",
                NativeInvalid => "kiln.ui.input refused the values",
                UiNative.Unavailable => "the input cannot be shared now: not a game client with a world in play, the game window " +
                    "not in front, or (for the mouse) Kiln's drawing off, or (for movement) no movement input on this game build",
                _ => $"kiln.ui.input's share_take answered {rc}",
            });
        }
        Volatile.Write(ref share._handle, handle);
        if (mod != null) share.EndAtUnload(mod);
        if (share._window is { } window) window.Attach(share);
        if (share._update != null) WatchTicks();
        return share;
    }

    private static GameInputShare Refused(GameInputShareOptions options, ModContext? mod, string why) =>
        new(options, mod, string.IsNullOrEmpty(options.DisplayName) ? mod?.Info.Id ?? "Input share" : options.DisplayName, why);

    private void EndAtUnload(ModContext mod)
    {
        Action retire = () => End(GameInputShareEnd.Unloaded);
        Volatile.Write(ref _retire, retire);
        if (!mod.TryOnRetiring(retire))
        {
            Volatile.Write(ref _retire, null);
            End(GameInputShareEnd.Unloaded);
            return;
        }
        if (!Active) Unwatch();
        if (!mod.Alive) End(GameInputShareEnd.Unloaded);
    }

    private void Unwatch()
    {
        if (_mod != null && Interlocked.Exchange(ref _retire, null) is { } retire) _mod.Retiring -= retire;
    }

    // Ends it once. `native`: kiln.ui.input ended it, so there is nothing to give back there.
    internal bool End(GameInputShareEnd why, bool native = false)
    {
        if (!Ok || Interlocked.CompareExchange(ref _ended, (int)why, 0) != 0) return false;
        Live.TryRemove(_id, out _);
        var handle = Volatile.Read(ref _handle);
        if (!native && handle != 0 && UiNative.InputHasShares) UiNative.Input->ShareEnd(handle);
        Unwatch();
        if (_window is { } window)
        {
            window.Detach(this);
            if (why is not (GameInputShareEnd.Closed or GameInputShareEnd.Unloaded)) window.Open = false;
        }
        if (why != GameInputShareEnd.Unloaded && _onEnd is { } fn)
            UiModCalls.Invoke(_mod, fn, why, $"input share '{DisplayName}' OnEnd");
        return true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnEndNative(ulong handle, uint end, void* user)
    {
        try
        {
            if (Live.TryGetValue((nint)user, out var share)) share.End((GameInputShareEnd)end, native: true);
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Error, $"input share end: {e}");  // nothing unwinds into the game
        }
    }

    // Kiln's own client tick (no mod owns it): every share with an Update, once a step.
    private static void WatchTicks()
    {
        lock (TickGate)
        {
            if (ReferenceEquals(_tickBackend, Backend.Current)) return;
            _tickBackend = Backend.Current;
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
    }

    private static void OnTick(in TickInfo tick) => RunUpdates();

    // one client step (the test kit's step calls it: it has no client tick)
    internal static void RunUpdates()
    {
        if (Live.IsEmpty) return;
        foreach (var (_, share) in Live)  // not Values: that copies the table at every step
            if (share._update != null)
                try
                {
                    share.RunUpdate();
                }
                catch (Exception e)
                {
                    UiEngine.Log(LogLevel.Error, $"input share '{share.DisplayName}': {e}");
                    share.End(GameInputShareEnd.Failed);
                }
    }

    private void RunUpdate()
    {
        if (!Active || Volatile.Read(ref _handle) == 0) return;
        if (_mod is { Alive: false })
        {
            End(GameInputShareEnd.Unloaded);
            return;
        }
        _next = Filter;
        if (!UiModCalls.Invoke(_mod, static s => s._next = s._update!(s.Filter), this, $"input share '{DisplayName}' Update"))
        {
            End(GameInputShareEnd.Failed);
            return;
        }
        if (_next == Filter) return;
        if (!_next.ValidFor(Take))
        {
            _mod?.Log.Error($"input share '{DisplayName}': Update answered a value out of range; the share ends");
            End(GameInputShareEnd.Failed);
            return;
        }
        Set(Take, _next);
    }
}

/// <summary>One live share as <c>GameInput.Shares</c> lists it: every mod's, oldest first. Since Kiln 1.0.</summary>
/// <param name="ModId">The mod that took it, or null when Kiln does not know it.</param>
/// <param name="DisplayName">What it is for (<see cref="GameInputShareOptions.DisplayName"/>). Never null.</param>
/// <param name="Take">The channels it takes.</param>
/// <param name="Deciding">Of those, what it decides now: newer shares and an open game screen take the rest.</param>
/// <param name="Suspended">A game screen is open, so its filters wait.</param>
/// <param name="Filter">What it gives the game.</param>
/// <param name="Age">Since it was taken.</param>
public sealed record GameInputShareInfo(string? ModId, string DisplayName, GameInputChannels Take, GameInputChannels Deciding,
    bool Suspended, GameInputFilter Filter, TimeSpan Age);

/// <summary>Input shares, as members of <see cref="GameInput"/>. Since Kiln 1.0.</summary>
public static unsafe class GameInputShareExtensions
{
    extension(GameInput)
    {
        /// <summary>Takes what <paramref name="options"/> names from the game until the share ends; Kiln gives it back at the
        /// latest when the window loses the focus, the world ends, the player dies or the mod unloads. Who wins two shares of
        /// one channel: the newest. Since Kiln 1.0.</summary>
        /// <remarks>
        /// <para>Not <see cref="GameInputShare.Ok"/> (with the reason) on a server, on a Kiln before 1.0, without a world in
        /// play or the game window in front, or with a window that is not open. Nothing is ever restored after an end: take a
        /// new share. Keyboard and mouse, XInput (Steam Input too) and a wired DualSense go through it; other pads the game
        /// reads through DirectInput do not (their movement does). Any thread.</para>
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException">No channel, an unknown one, or a value out of range.</exception>
        /// <exception cref="InvalidOperationException">Not called from mod code, or the mod is unloading.</exception>
        /// <example><code>
        /// // hold the camera and stand still for two seconds
        /// var share = GameInput.Share(new() { Take = GameInputChannels.MouseLook | GameInputChannels.RightStick |
        ///     GameInputChannels.Movement, DisplayName = "Casting" });
        /// if (!share.Ok) Log.Info(share.Reason!);
        /// </code></example>
        [ClientOnly, AnyThread]
        public static GameInputShare Share(GameInputShareOptions options) => GameInputShare.Begin(options);

        /// <summary>Every live share, every mod's, oldest first; empty where there are none or Kiln cannot share input. Since
        /// Kiln 1.0.</summary>
        /// <example><code>
        /// foreach (var s in GameInput.Shares) Log.Info($"{s.ModId}: {s.DisplayName} decides {s.Deciding}");
        /// </code></example>
        [ClientOnly, AnyThread]
        public static IReadOnlyList<GameInputShareInfo> Shares
        {
            get
            {
                if (GameInputShare.NotAClient || !UiNative.InputHasShares) return [];
                const int cap = 32;
                var items = stackalloc UiNative.ShareInfo[cap];
                uint n = 0;
                if (UiNative.Input->ShareList(items, (uint)sizeof(UiNative.ShareInfo), cap, &n) != UiNative.Ok) return [];
                var list = new GameInputShareInfo[Math.Min(n, cap)];
                for (var i = 0; i < list.Length; i++)
                {
                    var s = &items[i];
                    var mod = ModContext.ModOfOwner(s->Owner);
                    var name = Marshal.PtrToStringUTF8((nint)s->Why) ?? "";
                    if (name.Length == 0) name = mod?.Name ?? "Input share";
                    var filter = new GameInputFilter
                    {
                        LeftStick = new(s->LeftX, s->LeftY),
                        RightStick = new(s->RightX, s->RightY),
                        LeftTrigger = s->LeftTrigger,
                        RightTrigger = s->RightTrigger,
                        MouseLook = s->MouseLook,
                        Movement = new(s->MoveX, s->MoveY),
                    };
                    list[i] = new GameInputShareInfo(mod?.Id, name, (GameInputChannels)s->What, (GameInputChannels)s->Deciding,
                        (s->Flags & UiNative.ShareSuspended) != 0, filter, TimeSpan.FromMilliseconds(s->AgeMs));
                }
                return list;
            }
        }
    }
}
