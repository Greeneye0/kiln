// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>One server-world sim step.</summary>
/// <remarks>
/// A world steps up to 60 times a second, less on a slow machine; an empty dedicated server about 24.5 times. Use
/// <see cref="ClockDelta"/> or <see cref="WallDelta"/> for time, never the number of steps.
/// </remarks>
public readonly struct TickInfo
{
    internal TickInfo(ulong step, uint clock, uint clockDelta, long clockPeriod, double wallDeltaMs)
    {
        Step = step;
        Clock = clock;
        ClockDelta = clockDelta;
        ClockPeriod = clockPeriod;
        WallDeltaMs = wallDeltaMs;
    }

    /// <summary>Steps since the server started, from 1.</summary>
    public ulong Step { get; }

    /// <summary>The game's 60 Hz tick clock.</summary>
    public uint Clock { get; }

    /// <summary>Game clock advance since the previous step (60 Hz units; 2-3 on a dedicated server).</summary>
    public uint ClockDelta { get; }

    /// <summary>The game's raw tick period value.</summary>
    public long ClockPeriod { get; }

    /// <summary>Wall-clock milliseconds since the previous step started.</summary>
    public double WallDeltaMs { get; }

    /// <summary>Game time elapsed since the previous step.</summary>
    public TimeSpan ClockDeltaTime => TimeSpan.FromSeconds(ClockDelta / 60.0);

    /// <summary>Wall time elapsed since the previous step.</summary>
    public TimeSpan WallDelta => TimeSpan.FromMilliseconds(WallDeltaMs);

    /// <summary>The step's wall time for a limit Kiln means in seconds, at most 40 ms (a dedicated server's step). A server
    /// makes 25 to 60 steps a second, so a step count is no time; one that is slower, or stood still, keeps the 25 steps for
    /// each second the limit always had, so it is shorter for nobody (native: play_clock.h).</summary>
    internal double LimitSeconds => Math.Clamp(WallDeltaMs, 0, 40) / 1000;
}

/// <summary>A handler of <see cref="TickEvents.Pre"/> or <see cref="TickEvents.Post"/>; it gets the step's
/// <see cref="TickInfo"/>.</summary>
public delegate void TickHandler(in TickInfo tick);

/// <summary>Server-world tick events of one mod.</summary>
public sealed class TickEvents
{
    private TickHandler? _pre, _post;

    /// <summary>Before the world's sim step. None of the world's jobs are running.</summary>
    public event TickHandler? Pre
    {
        add => Change(ref _pre, value, add: true);
        remove => Change(ref _pre, value, add: false);
    }

    /// <summary>After the sim step, once the world's jobs have finished. Costs the server a little parallelism, so
    /// Kiln only waits for the jobs while some mod listens here.</summary>
    public event TickHandler? Post
    {
        add => Change(ref _post, value, add: true);
        remove => Change(ref _post, value, add: false);
    }

    // As the compiler's own event accessors: a mod may subscribe from any thread (a continuation on the thread pool), and
    // two changes at once must not lose one (a plain += read the list, then wrote it back over the other's change).
    private static void Change(ref TickHandler? field, TickHandler? value, bool add)
    {
        TickHandler? seen, next;
        do
        {
            seen = Volatile.Read(ref field);
            next = (TickHandler?)(add ? Delegate.Combine(seen, value) : Delegate.Remove(seen, value));
        } while (!ReferenceEquals(Interlocked.CompareExchange(ref field, next, seen), seen));
    }

    internal bool HasPost => _post is not null;
    internal void RaisePre(in TickInfo tick) => _pre?.Invoke(in tick);
    internal void RaisePost(in TickInfo tick) => _post?.Invoke(in tick);

    // Capture the current list, but recheck the package before each handler.
    // A handler can synchronously start unloading its own generation.
    internal void RaiseLibrary(in TickInfo tick, ModLibraries owner, bool post)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(post ? _post : _pre))
        {
            using var admission = new ModLibraries.EventAdmission(owner);
            if (admission.Refused) break;
            handler(in tick);
        }
    }

    internal void Clear()
    {
        _pre = null;
        _post = null;
    }
}

/// <summary>Lines of the game's own log.</summary>
public sealed class GameLogEvents
{
    private Action<LogLevel, string>? _line;

    /// <summary>One game log line (without trailing newline), on the tick thread, a step or so after it was written.</summary>
    public event Action<LogLevel, string>? Line
    {
        add => _line += value;
        remove => _line -= value;
    }

    internal bool HasListeners => _line is not null;
    internal void Raise(LogLevel level, string text) => _line?.Invoke(level, text);
    internal void RaiseLibrary(LogLevel level, string text, ModLibraries owner)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(_line))
        {
            using var admission = new ModLibraries.EventAdmission(owner);
            if (admission.Refused) break;
            handler(level, text);
        }
    }
    internal void Clear() => _line = null;
}
