// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Text;

namespace Kiln;

/// <summary>
/// The managed host's Pre and Post, timed per handler (0.2.0-dev.32.17; player report Dw7ar2f5D: a 2.3 s Pre of the
/// whole "host" that tick-stats.jsonl could not attribute): each Kiln service tick handler and queued event
/// (<see cref="ServiceTick"/>), each part of Kiln.Host's own step and each mod's Pre and Post. A call longer than
/// <see cref="WarnMs"/> logs "&lt;name&gt; took N ms in Pre" (or Post) once per name per session
/// (<see cref="NewSession"/>); the step's longest call of at least <see cref="NoteMs"/> (<see cref="Worst"/>) is what
/// Kiln.Host hands the core for tick-stats.jsonl's worst step (<c>worst.hostSlow</c>).
/// </summary>
/// <remarks>The thread that drives the mods (Kiln.Host drives one world at a time, under its drive lock). A timed call
/// uses <see cref="Stopwatch.GetTimestamp"/> and compares and allocates nothing: a handler's name is made once,
/// its UTF-8 copy alongside it, a log line only when it warns.</remarks>
internal static class PreTiming
{
    /// <summary>One timed handler: its name, made once, and the session it last warned in.</summary>
    internal sealed class Label(string name, string phase = "Pre", string? warnName = null)
    {
        public readonly string Name = name;
        public readonly string Phase = phase;
        public readonly string WarnName = warnName ?? name;
        internal int WarnedIn = -1;
        // since the last TakeTotals: what the stats line says of it
        internal long Ticks, MaxTicks, Bytes;
        internal int Calls;
        internal bool Listed;
        /// <summary>The name as UTF-8, prepared with the label, never on its first slow note.</summary>
        public byte[] Utf8 { get; } = Encoding.UTF8.GetBytes(name);
    }

    /// <summary>A call longer than this logs once per handler per session.</summary>
    public const double WarnMs = 250;

    /// <summary>The shortest call that counts as the step's worst for tick-stats (its "over50" mark).</summary>
    public const double NoteMs = 50;

    /// <summary>The shortest call handed to the core's per-step top handler (for hosted rollback attribution, even below
    /// <see cref="NoteMs"/>).</summary>
    internal const double StepTopMinMs = 2;

    internal static long WarnTicks = TicksOf(WarnMs), NoteTicks = TicksOf(NoteMs), StepTopMinTicks = TicksOf(StepTopMinMs);

    /// <summary>Tests: a clock in Stopwatch ticks in place of <see cref="Stopwatch.GetTimestamp"/>.</summary>
    internal static Func<long>? Clock;

    /// <summary>Where a warning goes (Kiln's log; tests record it).</summary>
    internal static Action<string> Warn = DefaultWarn;

    private static int _session;
    private static Label? _worst;
    private static long _worstTicks;
    private static Label? _stepTop;
    private static long _stepTopTicks;

    /// <summary>Now, in Stopwatch ticks.</summary>
    public static long Now() => Clock is null ? Stopwatch.GetTimestamp() : Clock();

    /// <summary>Accounts the call that began at <paramref name="start"/> to <paramref name="label"/> and returns now (the
    /// next call's start). Re-reads the clock only when a warning was written so warning output is never charged to the next
    /// handler while steady calls cost a single timestamp read.</summary>
    public static long Lap(Label label, long start)
    {
        var now = Now();
        return AccountCore(label, now - start) ? Now() : now;
    }

    /// <summary>One call of <paramref name="label"/> that took <paramref name="ticks"/> Stopwatch ticks.</summary>
    public static void Account(Label label, long ticks) => _ = AccountCore(label, ticks);

    private static bool AccountCore(Label label, long ticks)
    {
        Total(label, ticks);
        if (ticks > _stepTopTicks)
        {
            _stepTopTicks = ticks;
            _stepTop = label;
        }
        if (ticks < NoteTicks) return false;
        if (ticks > _worstTicks)
        {
            _worstTicks = ticks;
            _worst = label;
        }
        if (ticks <= WarnTicks || label.WarnedIn == _session) return false;
        label.WarnedIn = _session;
        try
        {
            Warn(WarnText(label.WarnName, MsOf(ticks), (Pause() - _stepPause).TotalMilliseconds, label.Phase));
        }
        catch
        {
            // a log that cannot be written never stops the step
        }
        return true;
    }

    // ---- totals per handler (the once-a-minute stats line) ----
    // tick-stats has one number for the whole "host": the owner's world spent 6.5-9 s a minute there and nothing said on what.
    private static readonly List<Label> Totals = new(512);  // room for every handler: a timed call allocates nothing
    private static long _bytesAt;

    /// <summary>One call more for the label's totals. The bytes are what this thread allocated since the last accounted call
    /// or since Kiln's part of the step began (<see cref="BeginWork"/>), so they are the call's own while calls follow each
    /// other (the service ticks and the mods' Pre and Post do).</summary>
    private static void Total(Label label, long ticks)
    {
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        label.Bytes += Math.Max(0, bytes - _bytesAt);
        _bytesAt = bytes;
        label.Ticks += ticks;
        label.Calls++;
        if (ticks > label.MaxTicks) label.MaxTicks = ticks;
        if (label.Listed) return;
        label.Listed = true;
        Totals.Add(label);
    }

    /// <summary>The <paramref name="top"/> labels with the most time and those with the most bytes since the last call, as
    /// words for the stats lines; the totals start over. The thread that drives the mods.</summary>
    internal static string[] TakeTotals(int top = 12)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        double ms = 0;
        long bytes = 0;
        foreach (var l in Totals) (ms, bytes) = (ms + MsOf(l.Ticks), bytes + l.Bytes);
        string One(Label l) => string.Create(inv, $"{l.Name} ({l.Phase}) {MsOf(l.Ticks):F1} ms / {l.Calls} (max {MsOf(l.MaxTicks):F1}), {l.Bytes / 1024.0:F0} KB");
        var lines = new[]
        {
            string.Create(inv, $"handlers by time, {ms:F1} ms in all: ") + string.Join("; ", Totals.OrderByDescending(l => l.Ticks).Take(top).Select(One)),
            string.Create(inv, $"handlers by allocation, {bytes / 1048576.0:F1} MB in all: ") + string.Join("; ", Totals.OrderByDescending(l => l.Bytes).Take(top).Select(One)),
        };
        foreach (var l in Totals)
        {
            l.Ticks = l.MaxTicks = l.Bytes = 0;
            l.Calls = 0;
            l.Listed = false;
        }
        Totals.Clear();
        return lines;
    }

    /// <summary>A step of the mods begins: the last step's worst is forgotten.</summary>
    public static void BeginStep()
    {
        _bytesAt = GC.GetAllocatedBytesForCurrentThread();
        _worst = null;
        _worstTicks = 0;
        _stepTop = null;
        _stepTopTicks = 0;
        _stepPause = Pause();
    }

    /// <summary>The runtime's GC pauses so far (<see cref="GC.GetTotalPauseDuration"/>; tests: a fake).</summary>
    internal static Func<TimeSpan> Pause = GC.GetTotalPauseDuration;

    private static TimeSpan _stepPause;

    /// <summary>The process's GC pauses since this step's <see cref="BeginStep"/>, whichever thread asked for the
    /// collection. One that ran while this thread was in the game's own code counts too, though it held up nothing here.</summary>
    public static double StepPauseMs() => (Pause() - _stepPause).TotalMilliseconds;

    /// <summary>The warning's text. 0.2.0-dev.32.37 (the owner's hosted world under Wine): "kiln gc pacing took 1341 ms" was a
    /// gen0 collection that waited 1.3 s for the runtime to stop the other threads, and the next stats line said "pause
    /// +1369.59 ms". When the step's GC pauses reach <see cref="NoteMs"/> the line says so, so a GC's wait is not taken for
    /// the named handler's own work.</summary>
    internal static string WarnText(string name, double ms, double gcMs, string phase = "Pre") =>
        gcMs < NoteMs
            ? $"{name} took {ms:F0} ms in {phase}"
            : $"{name} took {ms:F0} ms in {phase} ({gcMs:F0} ms of this step were GC pauses: a collection stops every managed thread, and " +
              "under Wine that waits for wineserver, which a slow file create or rename on a busy disk holds)";

    // ---- what the tick thread runs now, for another thread to name ----
    // HTR, 2026-12-10: a service tick handler that waited seconds for the disk held the hosted world, and Kiln.Host's
    // "hosted world paused" line (written from the UI thread) named the pause menu. The tick thread marks Kiln's part of
    // a step and each timed call in it; HostedPause asks what holds the step (Holding). Plain volatile writes, no allocation.
    private static Label? _current;
    private static long _currentSince, _workSince;

    /// <summary>Kiln's part of a step begins on the tick thread (Kiln.Host: its Pre, the mods' Post).</summary>
    public static void BeginWork()
    {
        _bytesAt = GC.GetAllocatedBytesForCurrentThread();  // what hooks allocated between Pre and Post is no handler's
        Volatile.Write(ref _workSince, Now());
    }

    /// <summary>Kiln's part of the step ended: nothing of Kiln holds the step.</summary>
    public static void EndWork()
    {
        Volatile.Write(ref _current, null);
        Volatile.Write(ref _workSince, 0);
    }

    /// <summary>A timed call begins (a service tick handler, a mod's Pre or Post); <see cref="Leave"/> when it returns.</summary>
    public static void Enter(Label label) => Enter(label, Now());

    /// <summary>A timed call begins at an already-read timestamp <paramref name="now"/>; <see cref="Leave"/> when it returns.</summary>
    public static void Enter(Label label, long now)
    {
        Volatile.Write(ref _currentSince, now);
        Volatile.Write(ref _current, label);
    }

    /// <summary>The timed call returned.</summary>
    public static void Leave() => Volatile.Write(ref _current, null);

    /// <summary>When the tick thread is in Kiln's part of a step now: what it runs and for how long, as words for a log line;
    /// null when it is not (the step is held elsewhere: the game, or nothing steps). Any thread.</summary>
    public static string? Holding()
    {
        var since = Volatile.Read(ref _workSince);
        if (since == 0) return null;
        var label = Volatile.Read(ref _current);
        var labelSince = Volatile.Read(ref _currentSince);
        var now = Now();
        var total = MsOf(now - since);
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (label is null) return string.Create(inv, $"Kiln's part of the step has run for {total:F0} ms");
        return string.Create(inv, $"\"{label.Name}\" has run for {MsOf(now - labelSince):F0} ms (Kiln's part of the step: {total:F0} ms)");
    }

    /// <summary>The last step's slowest Kiln call (of at least <see cref="NoteMs"/>) as words for a log line; null when none.
    /// The tick thread, before the next step's <see cref="BeginStep"/>.</summary>
    public static string? LastWorst()
    {
        var label = _worst;
        return label is null ? null
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"\"{label.Name}\" took {MsOf(_worstTicks):F0} ms");
    }

    /// <summary>This step's longest call of at least <see cref="NoteMs"/>, null when none; <paramref name="ms"/> its time.</summary>
    public static Label? Worst(out double ms)
    {
        ms = MsOf(_worstTicks);
        return _worst;
    }

    /// <summary>This step's longest managed call (across Pre and Post, even below <see cref="NoteMs"/>); null when none.</summary>
    internal static Label? StepTop(out double ms)
    {
        ms = MsOf(_stepTopTicks);
        return _stepTop;
    }

    /// <summary>A new session (a hosted world started): each handler may warn once more.</summary>
    public static void NewSession() => _session++;

    internal static long TicksOf(double ms) => (long)(ms * Stopwatch.Frequency / 1000.0);

    internal static double MsOf(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>Test hook.</summary>
    internal static void ResetForTests()
    {
        WarnTicks = TicksOf(WarnMs);
        NoteTicks = TicksOf(NoteMs);
        StepTopMinTicks = TicksOf(StepTopMinMs);
        Clock = null;
        Warn = DefaultWarn;
        Pause = GC.GetTotalPauseDuration;
        TakeTotals();
        _session++;
        BeginStep();
        EndWork();
    }

    private static void DefaultWarn(string text) => Backend.Current.Log(0, LogLevel.Warn, text);
}
