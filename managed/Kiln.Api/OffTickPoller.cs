// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>
/// A periodic look at the disk that never runs on the tick thread: a pool timer calls the look every
/// <c>everyMs</c>, at most one look at a time (a disk that takes seconds, or never answers, holds only that look; the
/// timer's next calls return at once instead of stacking up behind it).
/// </summary>
/// <remarks>
/// 0.2.0-dev.32 (HTR, 2026-12-10, client 27234833): Kiln's file polls ran in the server's Pre, so a slow disk (real-time
/// scanning, a busy drive) held the hosted world for seconds ("kiln permissions took 2618 ms in Pre"). A user of this
/// class does its file-system calls in the look and hands what it found to the tick (a flag or a queue); the tick
/// thread never waits for the disk to notice a change. A look must not throw for an expected I/O failure; anything it
/// throws is logged once per poller and the next look runs as usual.
/// </remarks>
internal sealed class OffTickPoller : IDisposable
{
    /// <summary>Tests: the timer looks nothing; <see cref="TickLook"/>, called by the user's tick handler, looks inline
    /// on the tick as before, so a test that steps the world stays deterministic. Off in a game.</summary>
    internal static volatile bool InlineForTests;

    private readonly string _name;
    private readonly int _everyMs;
    private readonly Action _look;
    private readonly Timer _timer;
    private int _running, _disposed, _warned;

    /// <param name="name">For the log ("permissions", "config", "console").</param>
    /// <param name="everyMs">The period of the looks.</param>
    /// <param name="look">One look; runs on a pool thread (or the caller's, <see cref="LookNow"/>).</param>
    public OffTickPoller(string name, int everyMs, Action look)
    {
        _name = name;
        _everyMs = everyMs;
        _look = look;
        // the state is this poller: a static field of its user holds it, and the timer holds no closure. A poller is made on
        // first use, which can be a mod's call (Config.Register in OnLoad): its timer must not carry that mod's flow
        // (ModAttribution.WithoutModFlow), or every look after the mod unloaded would read as that mod's late call.
        _timer = ModAttribution.WithoutModFlow(() => new Timer(static s => ((OffTickPoller)s!).Fire(), this, everyMs, everyMs));
    }

    /// <summary>Looks done so far (tests, status).</summary>
    public int Looks => Volatile.Read(ref _looks);

    private int _looks;

    private void Fire()
    {
        if (InlineForTests || Volatile.Read(ref _disposed) != 0) return;
        LookNow();
    }

    /// <summary>One look on the calling thread, unless one is running already (then false at once).</summary>
    public bool LookNow()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return false;
        try
        {
            _look();
            Interlocked.Increment(ref _looks);
        }
        catch (Exception e)
        {
            if (Interlocked.Exchange(ref _warned, 1) == 0)
                try { Backend.Current.Log(0, LogLevel.Warn, $"{_name}: a look at the files failed ({e.GetType().Name}: {e.Message}); looking again every {_everyMs} ms"); }
                catch { /* a log that cannot be written never stops the look */ }
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
        return true;
    }

    /// <summary>The user's tick handler: nothing in a game (the timer looks); with <see cref="InlineForTests"/> the look
    /// runs here, as the tick did before.</summary>
    public void TickLook()
    {
        if (InlineForTests) LookNow();
    }

    /// <summary>The next look in about <paramref name="dueMs"/> (a file watcher saw a change), then every period again.</summary>
    public void Soon(int dueMs)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            _timer.Change(dueMs, _everyMs);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _timer.Dispose();
    }
}
