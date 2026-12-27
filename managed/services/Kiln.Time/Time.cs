// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>How <see cref="Time.Set(double, TimeSetMode)"/> moves the clock.</summary>
public enum TimeSetMode
{
    /// <summary>Jump forward to the next time the clock shows the given hour (later today, or tomorrow). The game's
    /// day/night clock keeps counting up, so weather and other timers keep running.</summary>
    Forward = 0,

    /// <summary>Call the game's own setTimeOfDay, like the in-game admin menu and loading a save: the day/night clock
    /// restarts at day 0. Weather timed on the old clock may then stall for a while; call
    /// <see cref="Time.ResetWeather"/> after it.</summary>
    GameReset = 1,
}

/// <summary>The day and night cycle (<see cref="Time.SetCycle"/>).</summary>
public enum TimeCycle
{
    /// <summary>The game's: day and night pass at the server's set lengths (faster while players sleep).</summary>
    Normal = 0,
    /// <summary>The sun stands still at the hour it is; sleeping doesn't move it.</summary>
    Stopped = 1,
    /// <summary>A whole day and night in about 90 seconds.</summary>
    Fast = 2,
}

/// <summary>A snapshot of the server's day/night clock.</summary>
/// <param name="Hours">Time of day, 0..24, at the current game clock (reflects a set at once).</param>
/// <param name="HoursField">The game's own time-of-day field, updated once per sim step.</param>
/// <param name="IsDay">Day phase (<see cref="DayStart"/> to <see cref="NightStart"/>), as of the last step.</param>
/// <param name="DayStart">Start of the day phase in hours (6 by default).</param>
/// <param name="NightStart">Start of the night phase in hours (18 by default).</param>
/// <param name="DayLength">Real time the day phase lasts (game setting <c>dayTimeDuration</c>).</param>
/// <param name="NightLength">Real time the night phase lasts (game setting <c>nightTimeDuration</c>).</param>
/// <param name="TimeScale">1 normally; the game raises it while players sleep at night.</param>
/// <param name="ChangeCounter">Goes up on every re-anchor; the server re-sends the clock to clients when it moves.</param>
/// <param name="SyncedCounter">The counter the server last sent to clients; null when not observed yet.</param>
/// <param name="GameTime">The day/night cycle clock (one cycle = day + night length).</param>
/// <param name="EcsTime">The world's ECS time.</param>
/// <param name="WeatherAvailable">Whether <see cref="Time.ResetWeather"/> can work.</param>
/// <param name="WeatherLayers">Number of weather layers (0 = unknown).</param>
public readonly record struct DayTimeState(
    double Hours,
    double HoursField,
    bool IsDay,
    double DayStart,
    double NightStart,
    TimeSpan DayLength,
    TimeSpan NightLength,
    float TimeScale,
    uint ChangeCounter,
    uint? SyncedCounter,
    TimeSpan GameTime,
    TimeSpan EcsTime,
    bool WeatherAvailable,
    int WeatherLayers)
{
    /// <summary>"HH:mm" of <see cref="Hours"/>.</summary>
    public string Clock => Time.Format(Hours);

    /// <summary>A one-line description: the clock, day or night, the day and night lengths in minutes, the time scale and
    /// the change counter.</summary>
    public override string ToString() =>
        $"{Clock} ({(IsDay ? "day" : "night")}, day {DayLength.TotalMinutes:F0} min, night {NightLength.TotalMinutes:F0} min, " +
        $"scale {TimeScale:F2}, counter {ChangeCounter})";
}

/// <summary>
/// The server world's time of day and this screen's local clock (service <c>kiln.time</c>). Except for the client-only
/// <see cref="SetLocal"/> and <see cref="Local"/>, changes replicate to every client through the game's
/// own sync and are saved with the world. Client reads and holds work from any thread. Change server time on the tick thread
/// (mod code normally runs there).
/// </summary>
/// <remarks>Holds have an owner (since 1.0): the clock's speed (<see cref="SetSpeed"/>) and each weather layer
/// (<see cref="SetWeather(string, TimeSpan?, int?)"/> without a duration) keep one hold per mod. The newest wins; when it
/// ends, the one beneath comes back. A release, and a mod's unload (or reload), end only that mod's own holds. Admin tools
/// end everyone's with <see cref="ReleaseAllSpeed"/> and <see cref="ReleaseAllWeather"/>. A hold of the same field by the
/// Gate (<c>Gate.Hold</c> on <c>worldState</c>) lies above all of these.</remarks>
[ServerOnly]
public static unsafe partial class Time
{
    private const int Ok = 0, InvalidArgument = 1, Unavailable = 3, WrongThread = 4, Revoked = 6;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeState
    {
        public uint Size;
        public byte IsDay, WeatherAvailable, WeatherChoiceReady, R1;
        public double Hours, HoursField, DayStartHours, NightStartHours, DayLengthS, NightLengthS;
        public float TimeScale;
        public uint ChangeCounter;
        public long EcsTimeNs, GameTimeNs, AnchorEcsNs, AnchorGameNs;
        public uint SyncedCounter, WeatherLayers;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<NativeState*, int> Get;
        public delegate* unmanaged[Cdecl]<double, uint, int> SetTimeOfDay;
        public delegate* unmanaged[Cdecl]<int> ResetWeather;
    }

    // The table with its later additions; an older kiln-time.dll has only Table (Services.Get refuses a table smaller
    // than the struct asked for, so the additions are read through this view after a size check).
    [StructLayout(LayoutKind.Sequential)]
    private struct TableV2
    {
        public Table Base;
        public delegate* unmanaged[Cdecl]<float, int> SetTimeScale;
        public delegate* unmanaged[Cdecl]<float> TimeScaleHold;
    }

    // v3 (0.2.0-dev.32, the Gate): the setters with the caller's owner, so the Gate's journal of worldState.timeOfDay and
    // timeScale names the mod (Conflicts; its value comes back off when the mod is removed). Same write, at once.
    [StructLayout(LayoutKind.Sequential)]
    private struct TableV4
    {
        public TableV3 V3;
        public delegate* unmanaged[Cdecl]<ulong, double, uint, int> SetTimeOfDayBy;
        public delegate* unmanaged[Cdecl]<ulong, float, int> SetTimeScaleBy;
    }

    // v5 (1.0): a hold for each owner. client_get between is the client clock's (ClientTime.cs).
    [StructLayout(LayoutKind.Sequential)]
    private struct TableV5
    {
        public TableV4 V4;
        public nint ClientGet;
        public delegate* unmanaged[Cdecl]<ulong*, int> TimeScaleHolder;
        public delegate* unmanaged[Cdecl]<ulong, float> TimeScaleHeldBy;
        public delegate* unmanaged[Cdecl]<ulong, int> ReleaseTimeScales;
        public delegate* unmanaged[Cdecl]<uint, ulong, ulong*, int*, int> WeatherHolder;
        public delegate* unmanaged[Cdecl]<ulong, ulong*, int> WeatherChangeOwner;
        public delegate* unmanaged[Cdecl]<ulong, int> ResetWeatherBy;
    }

    private static TableV2* T2 => T != null && T->Header.Size >= (uint)sizeof(TableV2) ? (TableV2*)T : null;
    private static TableV4* T4 => T != null && T->Header.Size >= (uint)sizeof(TableV4) ? (TableV4*)T : null;
    private static TableV5* T5 => T != null && T->Header.Size >= (uint)sizeof(TableV5) ? (TableV5*)T : null;
    private static bool HasScale => T2 != null && T2->SetTimeScale != null && T2->TimeScaleHold != null;

    private static Table* _table;
    private static Table* T => _table != null ? _table : (_table = Services.Get<Table>("kiln.time", 1));

    /// <summary>True when the native service is loaded and usable on this game build (capability <c>kiln.time</c>).</summary>
    [AnyThread]
    public static bool Available => T != null;

    /// <summary>True once the server world exists and its clock can be read.</summary>
    [AnyThread]
    public static bool Ready => TryGetState(out _);

    /// <summary>Time of day in hours, 0..24 (e.g. 13.5 = 13:30). Setting it calls <see cref="Set(double, TimeSetMode)"/>
    /// in <see cref="TimeSetMode.Forward"/> mode (tick thread).</summary>
    [RequiresCapability(TimeCaps.Service)]
    public static double OfDay
    {
        [AnyThread]
        get => State.Hours;
        [TickThreadOnly]
        set => Set(value);
    }

    /// <summary>The current clock state. Throws when the service or the world is not available. Any thread.</summary>
    [AnyThread]
    [RequiresCapability(TimeCaps.Service)]
    public static DayTimeState State
    {
        get
        {
            if (T == null) throw TimeCaps.Off(TimeCaps.Service, "kiln.time is unavailable on this game build");
            NativeState s;
            Check(T->Get(&s), "Time.State");
            return Convert(in s);
        }
    }

    /// <summary>Like <see cref="State"/>, without throwing. Any thread.</summary>
    [AnyThread]
    public static bool TryGetState(out DayTimeState state)
    {
        state = default;
        if (T == null) return false;
        NativeState s;
        if (T->Get(&s) != Ok) return false;
        state = Convert(in s);
        return true;
    }

    // kiln.time's own flag (any thread): weather_set would take a request now. Not the layers (a tick-thread read).
    internal static bool WeatherChoiceReadyNow()
    {
        if (T == null) return false;
        NativeState s;
        return T->Get(&s) == Ok && s.WeatherChoiceReady != 0;
    }

    /// <summary>True in the day phase, as of the last step (<see cref="DayTimeState.IsDay"/>).</summary>
    [AnyThread]
    [RequiresCapability(TimeCaps.Service)]
    public static bool IsDay => State.IsDay;
    /// <summary>Real time the day phase lasts (game setting <c>dayTimeDuration</c>;
    /// <see cref="DayTimeState.DayLength"/>).</summary>
    [AnyThread]
    [RequiresCapability(TimeCaps.Service)]
    public static TimeSpan DayLength => State.DayLength;
    /// <summary>Real time the night phase lasts (game setting <c>nightTimeDuration</c>;
    /// <see cref="DayTimeState.NightLength"/>).</summary>
    [AnyThread]
    [RequiresCapability(TimeCaps.Service)]
    public static TimeSpan NightLength => State.NightLength;

    /// <summary>Sets the time of day (hours; wrapped into 0..24). Tick thread only.</summary>
    [TickThreadOnly]
    [RequiresCapability(TimeCaps.Service)]
    public static void Set(double hours, TimeSetMode mode = TimeSetMode.Forward)
    {
        if (T == null) throw TimeCaps.Off(TimeCaps.Service, "kiln.time is unavailable on this game build");
        if (!double.IsFinite(hours)) throw new ArgumentOutOfRangeException(nameof(hours));
        Services.RequireTickThread("Time.Set");
        var watched = Events.HasSubscribers<TimeSetEvent>();
        var before = watched && TryGetState(out var s0) ? s0.Hours : double.NaN;
        var owner = Services.CallerOwner;
        Check(T4 is var t4 && t4 != null && owner != 0 ? t4->SetTimeOfDayBy(owner, hours, (uint)mode) : T->SetTimeOfDay(hours, (uint)mode),
            "Time.Set");
        if (watched) TimeEvents.AfterSet(before, hours, mode);
    }

    /// <summary>Sets the time of day from a clock time (e.g. <c>TimeSpan.FromHours(7.5)</c> = 07:30).</summary>
    [TickThreadOnly]
    [RequiresCapability(TimeCaps.Service)]
    public static void Set(TimeSpan timeOfDay, TimeSetMode mode = TimeSetMode.Forward) => Set(timeOfDay.TotalHours, mode);

    /// <summary>Sets the time from text: "7", "7.5", "07:30", "19:45", "7:30pm", "noon", "midnight", "dawn", "dusk".
    /// Throws <see cref="FormatException"/> on anything else.</summary>
    [TickThreadOnly]
    [RequiresCapability(TimeCaps.Service)]
    public static void Set(string text, TimeSetMode mode = TimeSetMode.Forward)
    {
        if (!TryParse(text, out var hours)) throw new FormatException($"not a time of day: '{text}'");
        Set(hours, mode);
    }

    /// <summary>Ends all weather and lets every weather layer pick a new phenomenon on the server's next weather
    /// update (in the same frame). Clients follow through the game's weather sync. Tick thread only.</summary>
    [TickThreadOnly]
    [RequiresCapability(TimeCaps.Service)]
    public static void ResetWeather()
    {
        if (T == null) throw TimeCaps.Off(TimeCaps.Service, "kiln.time is unavailable on this game build");
        Services.RequireTickThread("Time.ResetWeather");
        var owner = Services.CallerOwner;   // WeatherChangedEvent.By of the rolls that follow
        Check(T5 is var t5 && t5 != null && owner != 0 ? t5->ResetWeatherBy(owner) : T->ResetWeather(), "Time.ResetWeather");
    }

    /// <summary>True when this build can hold the clock's speed (<see cref="SetSpeed"/>, <see cref="SetCycle"/>;
    /// capability <c>time.speed</c>).</summary>
    [AnyThread]
    public static bool CanSetSpeed => HasScale && T2->TimeScaleHold() > -1.5f;

    /// <summary>The server world's clock is there: kiln.time holds the speed on it only (it binds the clock at that
    /// world's first step). A client in its menu, or a server before its world runs, has none: <see cref="SetSpeed"/>
    /// then throws <see cref="InvalidOperationException"/>, and <c>time.speed</c> is pending.</summary>
    internal static bool ServerClock => TryGetState(out _) && ServerWorldThere();

    private static bool ServerWorldThere()
    {
        var w = ReflectedValue.World;
        return w != null && w->ServerWorld != null && w->ServerWorld() != 0;
    }

    // Why time.speed is off (with CanSetSpeed false): no kiln.time, an older one, or a build where it cannot hold it.
    internal static CapabilityReason SpeedOffReason(out string text)
    {
        if (T == null)
        {
            text = "kiln.time is not loaded";
            return CapabilityReason.ServiceMissing;
        }
        if (!HasScale)
        {
            text = "kiln.time cannot hold the clock's speed (an older Kiln)";
            return CapabilityReason.ServiceOlder;
        }
        text = "kiln.time cannot hold the clock's speed on this game build (see kiln.log)";
        return CapabilityReason.SymbolMissing;
    }

    /// <summary>The clock speed Kiln holds (0 = stopped, 1 = the game's normal speed), or null when the game decides
    /// (1, faster while players sleep). The newest mod's hold, or the Gate's over it (<see cref="SpeedHolder"/>).</summary>
    [AnyThread]
    public static double? HeldSpeed
    {
        get
        {
            if (!HasScale) return null;
            var v = T2->TimeScaleHold();
            return v >= 0 ? v : null;  // -1: the game decides; -2: this build cannot hold it
        }
    }

    /// <summary>Whose hold <see cref="HeldSpeed"/> is: the id of the mod ("kiln" when no C# mod is behind it: Kiln's own
    /// code, a native plugin), or null when the game decides. Any thread. Since 1.0.</summary>
    [AnyThread]
    public static string? SpeedHolder
    {
        get
        {
            var t = T5;
            ulong owner = 0;
            if (t == null || HeldSpeed is null || t->TimeScaleHolder(&owner) != Ok) return null;
            return HolderName(owner);
        }
    }

    /// <summary>The speed the calling mod holds itself (what its <see cref="SetSpeed"/> asked), or null when it holds
    /// none. Another mod's newer hold may be the one the clock runs at (<see cref="HeldSpeed"/>,
    /// <see cref="SpeedHolder"/>). Tick thread. Since 1.0.</summary>
    [TickThreadOnly]
    public static double? OwnSpeed
    {
        get
        {
            Services.RequireTickThread("Time.OwnSpeed");
            var t = T5;
            if (t == null) return null;
            var v = t->TimeScaleHeldBy(Services.CallerOwner);
            return v >= 0 ? v : null;
        }
    }

    internal static string HolderName(ulong owner) => ModContext.ModOfOwner(owner)?.Id ?? "kiln";

    /// <summary>Holds the day/night clock at a speed: 0 stops it (sleeping doesn't move it either), 1 is the game's
    /// normal speed, more runs it faster (at most 1000). Null ends the calling mod's own hold.</summary>
    /// <remarks>
    /// <para>Each mod has one hold (since 1.0). The newest wins; when it ends (null here, or the mod unloads or reloads) the
    /// one beneath comes back, and with none left the game decides again. Setting it again, also to the same speed, makes the
    /// calling mod's hold the newest. Null ends no other mod's hold; an admin tool uses <see cref="ReleaseAllSpeed"/> for
    /// that. A <c>Gate</c> hold of <c>worldState.timeScale</c> lies above them.</para>
    /// <para>Clients follow through the game's own daytime sync. Session state: it ends when the world closes or the server
    /// restarts. A change of <see cref="HeldSpeed"/> made by a call or by a mod's unload posts
    /// <see cref="TimeSpeedChangedEvent"/>.</para>
    /// </remarks>
    /// <example><code>
    /// Time.SetSpeed(0);                    // this mod stops the clock
    /// var mine = Time.OwnSpeed;            // 0, also while another mod's newer hold runs it faster
    /// var who = Time.SpeedHolder;          // whose hold the clock runs at
    /// Time.SetSpeed(null);                 // this mod's hold ends; another mod's comes back
    /// </code></example>
    [TickThreadOnly]
    [RequiresCapability(TimeCaps.Speed)]
    public static void SetSpeed(double? speed)
    {
        if (!ModContext.TryCallerOrRetired("Time.SetSpeed", out var mod)) return;
        if (!HasScale) throw TimeCaps.Off(TimeCaps.Speed, "kiln.time cannot hold the clock's speed (an older Kiln)");
        if (speed is { } v && (!double.IsFinite(v) || v < 0 || v > 1000)) throw new ArgumentOutOfRangeException(nameof(speed), "0..1000");
        Services.RequireTickThread("Time.SetSpeed");
        if (ModContext.LateCall("Time.SetSpeed", mod)) return;  // its mod is gone: nothing would end the hold
        var watched = Events.HasSubscribers<TimeSpeedChangedEvent>();
        var before = watched ? HeldSpeed : null;
        var scale = speed is { } x ? (float)x : -1f;
        var owner = Services.CallerOwner;
        var rc = T4 is var t4 && t4 != null && owner != 0 ? t4->SetTimeScaleBy(owner, scale) : T2->SetTimeScale(scale);
        if (rc == Revoked) return;
        Check(rc, "Time.SetSpeed");
        if (speed is not null) WatchUnload(mod);
        if (watched) PostSpeedChange(before, mod?.Info.Id ?? "kiln");
    }

    /// <summary>Ends every mod's speed hold, and Kiln's: the game decides the clock's speed again. For admin tools and the
    /// like; a mod that only wants its own hold back calls <see cref="SetSpeed"/> with null. The mods are not told; they read
    /// <see cref="OwnSpeed"/> or take <see cref="TimeSpeedChangedEvent"/>. A <c>Gate</c> hold stays. Tick thread. Since
    /// 1.0.</summary>
    [TickThreadOnly]
    [RequiresCapability(TimeCaps.Speed)]
    public static void ReleaseAllSpeed()
    {
        if (!ModContext.TryCaller("Time.ReleaseAllSpeed", out var mod)) return;
        var t = T5;
        if (t == null) throw TimeCaps.Off(TimeCaps.Speed, "kiln.time has no holds with an owner (an older Kiln)");
        Services.RequireTickThread("Time.ReleaseAllSpeed");
        var watched = Events.HasSubscribers<TimeSpeedChangedEvent>();
        var before = watched ? HeldSpeed : null;
        Check(t->ReleaseTimeScales(Services.CallerOwner), "Time.ReleaseAllSpeed");
        if (watched) PostSpeedChange(before, mod?.Info.Id ?? "kiln");
    }

    private static void PostSpeedChange(double? before, string by)
    {
        var after = HeldSpeed;
        if (after != before) SpeedNotices.Post(by, new TimeSpeedChangedEvent(before, after, by));
    }

    // The mods that took a hold and are not gone yet: each one's unload is watched once.
    private static readonly ConcurrentDictionary<ModContext, byte> SpeedWatched = new();

    private static void WatchUnload(ModContext? mod)
    {
        if (mod is null || T5 == null || !SpeedWatched.TryAdd(mod, 0)) return;
        if (!mod.TryOnRetiring(() =>
            {
                SpeedWatched.TryRemove(mod, out _);
                EndSpeedOf(mod);
            }))
            SpeedWatched.TryRemove(mod, out _);  // it went meanwhile
    }

    // A mod unloads: its hold ends here, so that the listeners hear of the change. kiln.time ends a removed owner's hold by
    // itself too (any thread, no event): that is what is left where this cannot run.
    private static void EndSpeedOf(ModContext mod)
    {
        var t = T5;
        if (t == null || !Game.IsTickThread || !(t->TimeScaleHeldBy(mod.Owner) >= 0)) return;
        var watched = Events.HasSubscribers<TimeSpeedChangedEvent>();
        var before = watched ? HeldSpeed : null;
        if (t->V4.SetTimeScaleBy(mod.Owner, -1f) == Ok && watched) PostSpeedChange(before, mod.Info.Id);
    }

    // One key per mod: a handler that sets the speed again waits for the next step.
    internal static readonly ChangeNotices<TimeSpeedChangedEvent, string> SpeedNotices = new("kiln.time");

    /// <summary>The day and night cycle as the held speed shows it.</summary>
    [AnyThread]
    public static TimeCycle Cycle => HeldSpeed switch
    {
        null => TimeCycle.Normal,
        0 => TimeCycle.Stopped,
        1 => TimeCycle.Normal,
        _ => TimeCycle.Fast,
    };

    /// <summary>A whole day and night takes this long in <see cref="TimeCycle.Fast"/>.</summary>
    public static readonly TimeSpan FastCycle = TimeSpan.FromSeconds(90);

    /// <summary>The speed <see cref="TimeCycle.Fast"/> uses for a cycle of <paramref name="day"/> + <paramref name="night"/>:
    /// one cycle in <see cref="FastCycle"/>, at least 2.</summary>
    public static double FastSpeed(TimeSpan day, TimeSpan night)
    {
        var cycle = day.TotalSeconds + night.TotalSeconds;
        return Math.Clamp(double.IsFinite(cycle) && cycle > 0 ? cycle / FastCycle.TotalSeconds : 28, 2, 1000);
    }

    /// <summary>Normal (the game's), Stopped (the sun stands still) or Fast (a whole day and night in about 90 s). The same
    /// hold as <see cref="SetSpeed"/>: Stopped and Fast take the calling mod's, Normal ends it (since 1.0 no other mod's: an
    /// older hold beneath comes back). Tick thread.</summary>
    [TickThreadOnly]
    [RequiresCapability(TimeCaps.Speed)]
    public static void SetCycle(TimeCycle cycle)
    {
        switch (cycle)
        {
            case TimeCycle.Normal: SetSpeed(null); break;
            case TimeCycle.Stopped: SetSpeed(0); break;
            case TimeCycle.Fast:
                var s = State;
                SetSpeed(FastSpeed(s.DayLength, s.NightLength));
                break;
            default: throw new ArgumentOutOfRangeException(nameof(cycle));
        }
    }

    /// <summary>"HH:mm" for hours 0..24.</summary>
    public static string Format(double hours)
    {
        var minutes = (int)Math.Round(((hours % 24 + 24) % 24) * 60) % (24 * 60);
        return $"{minutes / 60:D2}:{minutes % 60:D2}";
    }

    /// <summary>Parses "7", "7.5", "07:30", "7:30:15", "7pm", "7:30 am", "noon", "midnight", "dawn" (6:00),
    /// "dusk" (18:00).</summary>
    public static bool TryParse(string? text, out double hours)
    {
        hours = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim().ToLowerInvariant();
        switch (s)
        {
            case "noon": hours = 12; return true;
            case "midnight": hours = 0; return true;
            case "dawn" or "morning" or "day": hours = 6; return true;
            case "dusk" or "evening" or "night": hours = 18; return true;
        }
        var pm = false;
        var am = false;
        if (s.EndsWith("pm")) { pm = true; s = s[..^2].TrimEnd(); }
        else if (s.EndsWith("am")) { am = true; s = s[..^2].TrimEnd(); }
        double h;
        if (s.Contains(':'))
        {
            var parts = s.Split(':');
            if (parts.Length is < 2 or > 3) return false;
            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hh) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var mm) || mm > 59)
                return false;
            var ss = 0;
            if (parts.Length == 3 && (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out ss) || ss > 59))
                return false;
            h = hh + mm / 60.0 + ss / 3600.0;
        }
        else if (!double.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out h)) return false;
        if (pm || am)
        {
            if (h < 1 || h >= 13) return false;
            if (h >= 12) h -= 12;
            if (pm) h += 12;
        }
        if (h < 0 || h > 24) return false;
        hours = h % 24;
        return true;
    }

    private static DayTimeState Convert(in NativeState s) => new(
        s.Hours, s.HoursField, s.IsDay != 0, s.DayStartHours, s.NightStartHours,
        TimeSpan.FromSeconds(s.DayLengthS), TimeSpan.FromSeconds(s.NightLengthS), s.TimeScale, s.ChangeCounter,
        s.SyncedCounter == uint.MaxValue ? null : s.SyncedCounter,
        TimeSpan.FromTicks(s.GameTimeNs / 100), TimeSpan.FromTicks(s.EcsTimeNs / 100), s.WeatherAvailable != 0,
        (int)s.WeatherLayers);

    private static void Check(int rc, string api)
    {
        switch (rc)
        {
            case Ok: return;
            case InvalidArgument: throw new ArgumentException($"{api}: invalid argument");
            case Unavailable: throw new InvalidOperationException($"{api}: not available (no server world yet, or the game build lacks it)");
            case WrongThread: throw new InvalidOperationException($"{api} must be called on the tick thread (use Scheduler.Post)");
            default: throw new InvalidOperationException($"{api} failed (kiln error {rc})");
        }
    }
}
