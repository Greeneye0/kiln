// SPDX-License-Identifier: MIT
// Holds can come and go on any thread. Prepare belongs to the UI thread. Publish only
// from under Gate, never from a snapshot taken before installing a hook.
using System.Runtime.Loader;

namespace Kiln;

internal static unsafe class GameHudPlayHide
{
    private sealed class Hold(ModContext? owner, uint generation, long? expires, PlayDisplayHolder info) : IDisposable
    {
        internal readonly ModContext? Owner = owner;
        internal readonly PlayDisplayHolder Info = info;
        internal bool Live(long now, uint world) =>
            Owner is not { Alive: false } and not { Unloading: true } &&
            generation == world && (expires is null || now < expires);

        public void Dispose()
        {
            lock (Gate)
            {
                if (!Holds.Remove(this)) return;
                PublishLocked();
            }
        }
    }

    private static readonly object Gate = new();
    private static readonly IDisposable Nothing = new UiEngine.Handle(static () => { });
    private static readonly List<Hold> Holds = [];
    private static volatile int _prepared;  // 0 not tried, 1 ready, -1 failed
    private static volatile bool _active, _hideOverlay;
    private static bool _sentGame, _sentOverlay, _watching;
    internal static int TickRequests { get; private set; }
    internal static Func<long> Clock = static () => Environment.TickCount64;
    internal static Func<DateTimeOffset> UtcClock = static () => DateTimeOffset.UtcNow;
    internal static Func<uint> Generation = static () => ClientEvents.Generation;
    internal static Action SubscribeTick = Subscribe;

    private static void Subscribe()
    {
        Ui.Screens.EnsureTickInternal();
        if (!Ui.Screens.TickSubscribed)
            throw new KilnUnavailableException(Ui.GameHud.PlayDisplayCapability, "the game's UI tick is unavailable");
    }

    internal static bool Available(out string why)
    {
        if (GameHudNative.T == null) { why = GameHudNative.NoService; return false; }
        if (GameHudNative.H == null) { why = GameHudNative.NoPlayHide; return false; }
        if (_prepared < 0)
        {
            why = "Kiln could not control the play display (see kiln.log)";
            return false;
        }
        if (!Capabilities.Is(Ui.GameHud.PlayDisplayCapability))
        {
            why = Capabilities.Why(Ui.GameHud.PlayDisplayCapability);
            return false;
        }
        why = "";
        return true;
    }

    internal static IDisposable Hide(ModContext? mod, PlayDisplayHoldOptions? options)
    {
        if (mod is { Unloading: true } or { Alive: false }) return Nothing;
        if (!Available(out var why)) throw new KilnUnavailableException(Ui.GameHud.PlayDisplayCapability, why);
        long? expires = null;
        DateTimeOffset? until = null;
        if (options?.Timeout is { } duration)
        {
            if (duration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "Timeout must be positive.");
            expires = Clock() + (long)Math.Ceiling(duration.TotalMilliseconds);
            var utc = UtcClock();
            until = duration > DateTimeOffset.MaxValue - utc ? DateTimeOffset.MaxValue : utc + duration;
        }

        var reason = string.IsNullOrWhiteSpace(options?.Reason) ? null : options.Reason;
        var handle = new Hold(mod, Generation(), expires,
            new(mod?.Info.Id ?? "kiln", until, options?.HideKilnOverlay ?? false, reason));
        UiModCalls.Watch(mod);
        SubscribeTick();  // No orphan if the subscription fails.
        lock (Gate)
        {
            if (_prepared < 0 || !handle.Live(Clock(), Generation())) return Nothing;
            TickRequests++;
            if (!_watching && AssemblyLoadContext.GetLoadContext(typeof(GameHudPlayHide).Assembly) is { } context)
            {
                context.Unloading += static _ => Shutdown();
                _watching = true;
            }
            // Never disconnect a live owner's fault handler between overlapping holds.
            if (mod is not null && !Holds.Exists(h => ReferenceEquals(h.Owner, mod)))
            {
                mod.CallbackFaulted -= RemoveOwnedBy;
                mod.CallbackFaulted += RemoveOwnedBy;
            }
            Holds.Add(handle);
            RefreshLocked();
        }
        return handle;
    }

    internal static PlayDisplayState Read()
    {
        if (!_active) return PlayDisplayState.Visible;
        lock (Gate)
        {
            RefreshLocked();
            if (Holds.Count == 0) return PlayDisplayState.Visible;
            var list = Holds.ConvertAll(static h => h.Info);
            var until = list.TrueForAll(static h => h.Until.HasValue) ? list.Max(static h => h.Until) : null;
            return new(true, _hideOverlay, until, list);
        }
    }

    internal static bool ShouldHideKilnOverlay(GameScreen screen, MenuHost host) =>
        _hideOverlay && screen.State == GameUiState.Play && screen.Hud == HudScreen.InGame &&
        host == MenuHost.None && !HudPanels.Arranging;

    internal static void RemoveOwnedBy(ModContext? mod)
    {
        if (mod is null) return;
        lock (Gate)
        {
            mod.CallbackFaulted -= RemoveOwnedBy;
            if (Holds.RemoveAll(h => ReferenceEquals(h.Owner, mod)) != 0) PublishLocked();
        }
    }

    internal static void ScreenChanged(GameScreen prev, GameScreen cur)
    {
        if (_active && cur.State != GameUiState.Play) Shutdown();
    }

    internal static void Tick(GameScreen screen)
    {
        if (!_active) return;
        if (screen.State != GameUiState.Play) { Shutdown(); return; }
        var prepared = _prepared;
        if (prepared == 0)
        {
            var state = GameHudNative.Prepare(GameHudNative.PlayHide);
            prepared = (state.Ready & GameHudNative.PlayHide) != 0 ? 1 : -1;
        }
        lock (Gate)
        {
            if (_prepared == 0) _prepared = prepared;
            // A guarded read in the tap can fail after successful installation.
            var table = GameHudNative.H;
            if (_sentGame && table != null)
            {
                byte hidden = 0;
                if (table->PlayHidden(&hidden, null) != 0 || hidden == 0) _prepared = -1;
            }
            RefreshLocked();
        }
    }

    private static void RefreshLocked()
    {
        if (Holds.Count != 0)
        {
            var now = Clock();
            var generation = Generation();
            for (var i = Holds.Count - 1; i >= 0; --i)
                if (!Holds[i].Live(now, generation)) Holds.RemoveAt(i);
        }
        PublishLocked();
    }

    private static void PublishLocked()
    {
        var game = Holds.Count != 0;
        var overlay = Holds.Exists(static h => h.Info.HideKilnOverlay);
        if (_prepared > 0 && (_sentGame != game || _sentOverlay != overlay))
        {
            var table = GameHudNative.H;
            if (table == null || table->SetPlayHidden(game ? (byte)1 : (byte)0, overlay ? (byte)1 : (byte)0) != 0)
                _prepared = -1;
            _sentGame = game;
            _sentOverlay = overlay;
        }
        if (_prepared < 0)
        {
            Holds.Clear();
            game = overlay = _sentGame = _sentOverlay = false;
        }
        _hideOverlay = overlay;
        _active = game;
    }

    internal static void Shutdown()
    {
        lock (Gate)
        {
            Holds.Clear();
            PublishLocked();
        }
    }

    internal static void ResetForTests()
    {
        Shutdown();
        _prepared = 0;
        TickRequests = 0;
        Clock = static () => Environment.TickCount64;
        UtcClock = static () => DateTimeOffset.UtcNow;
        Generation = static () => ClientEvents.Generation;
        SubscribeTick = Subscribe;
    }
}
