// SPDX-License-Identifier: MIT
// The player's "Controller rumble" setting (Settings > Kiln, kiln.json ui.rumble / ui.rumble_strength / ui.rumble_quiet_ms;
// since 0.2.0-dev.32.37, kiln#251): Kiln's own mapping of the game's vibration sounds (GamepadVibrations) to the controller's
// motors (PadRumble). While the setting is on, Kiln keeps a vibration handler of its own and turns each burst into a short
// fading effect on the controller the player last moved. Off (the default, as in the game on PC): no handler, so kiln.audio
// does not hook the vibration site for it. docs/kiln/services/audio.md "Controller rumble".
namespace Kiln;

internal static class GameRumble
{
    private static readonly object Lock = new();
    private static IDisposable? _sub;
    private static Pulses? _pulses;
    private static float _strength = 1f;
    private static int _started;

    // Kiln's rumble tuning (not values read from the game's data): the share of each motor, the lengths, the floor, the history prune threshold
    // kiln-game-value: not a game value: Kiln's rumble tuning
    internal const float LowShare = 0.6f, HighShare = 0.35f, Floor = 0.02f;
    // kiln-game-value: not a game value: Kiln's repeat-history prune threshold
    internal const int PruneThreshold = 256;
    internal static readonly TimeSpan MinDuration = TimeSpan.FromMilliseconds(150), MaxDuration = TimeSpan.FromMilliseconds(250),
        UnknownDuration = TimeSpan.FromMilliseconds(200);

    /// <summary>Follows the player's setting from now on (Kiln.Audio's start, game client only).</summary>
    internal static void Start()
    {
        if (Client.IsDedicatedServer || Interlocked.Exchange(ref _started, 1) != 0) return;
        PlayerLook.RumbleChanged += Follow;
        var s = PlayerLook.Current;
        Follow(s.Rumble, s.RumbleStrength);
    }

    /// <summary>The setting is <paramref name="on"/> at <paramref name="strength"/>: the handler is there while it is on.</summary>
    internal static void Follow(bool on, float strength) => Follow(on, strength, TimeProvider.System);

    internal static void Follow(bool on, float strength, TimeProvider clock)
    {
        Volatile.Write(ref _strength, strength);
        lock (Lock)
        {
            if (on && _sub is null)
            {
                _pulses = new Pulses(clock);
                _sub = GamepadVibrations.Add(null, _pulses.OnVibration);
            }
            else if (!on && _sub is not null)
            {
                _sub.Dispose();
                _sub = null;
                _pulses = null;
            }
        }
    }

    /// <summary>Kiln's handler is subscribed (the setting is on).</summary>
    internal static bool Following
    {
        get { lock (Lock) return _sub is not null; }
    }

    /// <summary>Tests: tracked keys in the current repeat history.</summary>
    internal static int TrackedKeysForTests
    {
        get { lock (Lock) return _pulses?.Count ?? 0; }
    }

    // One history per subscription. Disabling and re-enabling starts fresh, even when a
    // callback from the previous subscription is still returning. Never take Lock here,
    // because unsubscribe may be waiting for an in-flight vibration.
    private sealed class Pulses(TimeProvider clock)
    {
        private readonly Dictionary<(uint Container, Guid Clip), long> _last = [];

        internal int Count
        {
            get { lock (_last) return _last.Count; }
        }

        internal void OnVibration(GamepadVibrationEvent e, uint container)
        {
            if (Map(e, Volatile.Read(ref _strength), e.Listener) is not { } m) return;
            // Earlier hosts leave the token at zero. There the best available key is the clip.
            var key = (container, container == 0 ? e.Sound : Guid.Empty);
            int quietMs = Math.Max(LookSettings.RumbleQuietSteps[0], PlayerLook.Current.RumbleQuietMs);
            var quiet = TimeSpan.FromMilliseconds(quietMs);
            lock (_last)
            {
                long now = clock.GetTimestamp();
                bool seen = _last.TryGetValue(key, out long previous);
                if (!seen && _last.Count >= PruneThreshold)
                {
                    var stale = TimeSpan.FromMilliseconds(Math.Max(quietMs, LookSettings.RumbleQuietSteps[^1]));
                    foreach (var entry in _last)
                        if (clock.GetElapsedTime(entry.Value, now) >= stale)
                            _last.Remove(entry.Key);
                }
                _last[key] = now; // every rumble-worthy request extends the burst, even a suppressed repeat
                if (seen && clock.GetElapsedTime(previous, now) < quiet) return;
            }
            var effect = PadRumble.Play(e.Controller, m.Low, m.High, m.Duration, fade: true);
            if (effect.IsValid)
                AudioLog.Debug(FormattableString.Invariant(
                    $"rumble pulse from container {container}, clip {e.Sound}, intensity {e.Intensity:0.###}, low {m.Low:0.###}, high {m.High:0.###}, {m.Duration.TotalMilliseconds:0} ms"));
        }
    }

    /// <summary>
    /// One vibration sound as a rumble effect, or null when it is too weak to feel: s = intensity × strength × attenuation
    /// (a positional sound: 1 within its min distance of <paramref name="listener"/>, the event's
    /// <see cref="GamepadVibrationEvent.Listener"/> (the local player at the client world's last step, hosting or joined),
    /// falling linearly to 0 at its max distance; 1 when the listener is not known or the sound is not positional); low = 0.6 s, high = 0.35 s (each 0 to 1);
    /// the duration is the clip's clamped to 150..250 ms, 200 ms when not known. Skipped when both motors are under 0.02.
    /// </summary>
    internal static (float Low, float High, TimeSpan Duration)? Map(GamepadVibrationEvent e, float strength, WorldPosition? listener)
    {
        var s = e.Intensity * strength * Attenuation(e, listener);
        if (!float.IsFinite(s) || s <= 0) return null;
        var low = Math.Clamp(LowShare * s, 0f, 1f);
        var high = Math.Clamp(HighShare * s, 0f, 1f);
        if (low < Floor && high < Floor) return null;
        var d = e.Duration <= TimeSpan.Zero ? UnknownDuration : e.Duration < MinDuration ? MinDuration : e.Duration > MaxDuration ? MaxDuration : e.Duration;
        return (low, high, d);
    }

    /// <summary>1 inside the sound's min distance, linearly to 0 at its max distance; 1 for a sound that is not positional or
    /// a listener that is not known.</summary>
    internal static float Attenuation(GamepadVibrationEvent e, WorldPosition? listener)
    {
        if (!e.Positional || listener is not { } at) return 1f;
        var d = (float)at.DistanceTo(e.Position);
        if (d <= e.MinDistance) return 1f;
        if (d >= e.MaxDistance) return 0f;
        return 1f - (d - e.MinDistance) / (e.MaxDistance - e.MinDistance);
    }

    /// <summary>Tests: not following, as before Start.</summary>
    internal static void ResetForTests()
    {
        lock (Lock)
        {
            _sub?.Dispose();
            _sub = null;
            _pulses = null;
        }
        if (Interlocked.Exchange(ref _started, 0) != 0) PlayerLook.RumbleChanged -= Follow;
        Volatile.Write(ref _strength, 1f);
    }
}
