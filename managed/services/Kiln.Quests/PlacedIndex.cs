// SPDX-License-Identifier: MIT
// The index behind WorldFinds (since 1.0): every placed entity of the world scene, kept compactly (20 bytes each; about
// 1.6 million of them, some 32 MB). It exists only while a mod that asked WorldFinds something is loaded (WorldFindsUsers.cs):
// a server without such a mod reads and keeps nothing more than before. Its own background thread reads the scene one chunk
// at a time, the areas asked about first, and the rest once the world progress index (WorldIndex.cs, whose templates and
// route it shares) has finished. A server that stops ends its reads as it ends those of that index (GameReads): the chunks
// read stay, and the next ask reads the rest.
using System.Collections.Concurrent;

namespace Kiln;

/// <summary>One build of the index. A lookup or a wait works on the one it began with; dropping it (the last mod that asked
/// unloaded) only takes it out of <see cref="Current"/> and tells its thread to stop, so nobody waits for anybody.</summary>
internal sealed class PlacedIndex
{
    /// <summary>One placed entity: its template (an index into <see cref="Templates"/>), scene loot id and position
    /// (16.16 fixed point, as the game data stores it).</summary>
    internal readonly record struct Record(int Template, uint LootId, uint X, uint Y, uint Z)
    {
        public WorldPosition Position => new(X / Scale, Y / Scale, Z / Scale);
    }

    /// <summary>A chunk's placed entities, or why it did not read (then an ask reads it again from RetryAt on).</summary>
    internal sealed record Chunk(Record[] Items, string? Error = null, long RetryAt = 0);

    private const double Scale = 65536.0;
    private static readonly TimeSpan ChunkRetry = TimeSpan.FromSeconds(30);
    private static volatile PlacedIndex _current = new();

    internal readonly ConcurrentDictionary<int, Chunk> Chunks = new();
    private readonly ConcurrentQueue<int> _asked = new();         // chunks read before the next in line
    private readonly object _gate = new();
    private readonly Dictionary<Guid, int> _templateIndices = [];
    private TemplateData[] _templates = [];
    private Thread? _thread;
    private int _next;                                            // the sequential pass's next chunk
    private volatile WorldIndexState _state;
    private volatile bool _stop;

    /// <summary>The index in use: an empty one that was never started while nobody asked.</summary>
    internal static PlacedIndex Current => _current;

    /// <summary>The templates the records index into. A snapshot: it only grows.</summary>
    internal TemplateData[] Templates => Volatile.Read(ref _templates);

    internal WorldIndexState State => _state;

    /// <summary>The current index, started (with the world progress index it builds on) when somebody is there to ask. Any
    /// thread; never waits.</summary>
    internal static PlacedIndex Started()
    {
        WorldIndex.EnsureStarted();
        var index = _current;
        if (index.Idle) return index;
        lock (WorldFindsUsers.Gate)
        {
            index = _current;
            if (WorldFindsUsers.Any) index.Start();
        }
        return index;
    }

    /// <summary>Lets go of the index: its thread ends after the chunk it is reading, its waits end now. Under
    /// <see cref="WorldFindsUsers.Gate"/>; never waits.</summary>
    internal static void Drop()
    {
        var old = _current;
        _current = new();
        old._stop = true;
    }

    private bool Idle => _state is WorldIndexState.Ready or WorldIndexState.Failed && _asked.IsEmpty;

    private void Start()
    {
        lock (_gate)
        {
            if (_thread is not null || Idle) return;
            var end = GameReads.UntilServerStop();
            if (Lifecycle.Phase == ServerPhase.Stopping) return;   // the game closes its data next
            if (_state == WorldIndexState.NotStarted) _state = WorldIndexState.Building;
            _thread = new Thread(() => Run(end)) { IsBackground = true, Name = "kiln world finds", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }
    }

    /// <summary>The server stopped and the reads were told to end (<see cref="GameReads"/>): waits for the one in flight. What
    /// was read stays, and the next <see cref="Started"/> goes on with the rest. A thread left behind keeps its index to
    /// itself: the next one is a new one.</summary>
    internal static void Stopped(long until)
    {
        PlacedIndex index;
        Thread? thread;
        lock (WorldFindsUsers.Gate) index = _current;
        lock (index._gate) thread = index._thread;
        if (thread is not null) GameReads.WaitFor(thread, until, "world finds");   // without the locks: its end takes one
        lock (WorldFindsUsers.Gate)
        {
            if (_current != index) return;   // the last mod that asked unloaded meanwhile
            lock (index._gate)
                if (index._thread is null)
                {
                    if (index._state != WorldIndexState.Building) return;
                    index._state = WorldIndexState.NotStarted;
                    index._next = 0;   // the pass comes by the chunk it was ended in again; those read are not read twice
                    return;
                }
            Drop();
        }
    }

    /// <summary>Waits until every chunk is read (or the index failed, or was dropped). For callers off the tick thread.</summary>
    internal bool Wait(TimeSpan timeout)
    {
        var endless = timeout == Timeout.InfiniteTimeSpan || timeout.TotalMilliseconds > int.MaxValue;
        var until = endless ? long.MaxValue : Environment.TickCount64 + (long)Math.Max(0, timeout.TotalMilliseconds);
        while (_state == WorldIndexState.Building && !_stop && Environment.TickCount64 < until) Thread.Sleep(20);
        return _state == WorldIndexState.Ready && !_stop;
    }

    /// <summary>Asks for a chunk: true while it is not read yet (the thread takes it next). Any thread; never reads.</summary>
    internal bool Pending(int part)
    {
        if (Chunks.TryGetValue(part, out var c))
        {
            if (c.Error is not null && Environment.TickCount64 >= c.RetryAt) _asked.Enqueue(part);
            return false;
        }
        if (_state is WorldIndexState.Failed or WorldIndexState.NotStarted) return false;
        _asked.Enqueue(part);
        return true;
    }

    private void Run(CancellationToken end)
    {
        GameReads.EndsWith(end);
        try
        {
            while (!_stop)
            {
                GameReads.ThrowIfEnded();
                // the places are listed once the route and the scene are chosen
                if (WorldIndex.PlacesState == WorldIndexState.Building) { GameReads.Pause(20); continue; }
                if (WorldIndex.PlacesState != WorldIndexState.Ready || WorldIndex.Scene is not { Width: > 0 } scene)
                {
                    GameReads.ThrowIfEnded();   // the stop set the places back: that is no failure
                    _state = WorldIndexState.Failed;
                    _asked.Clear();
                    break;
                }
                if (_asked.TryDequeue(out var part))
                {
                    if (part >= 0 && part <= scene.Global && Wanted(part)) Read(part);
                    continue;
                }
                if (_next > scene.Global)
                {
                    _state = WorldIndexState.Ready;
                    break;
                }
                // the whole pass waits for the world progress scan, which has read the templates by then
                if (WorldIndex.BossesState == WorldIndexState.Building) { GameReads.Pause(20); continue; }
                part = _next++;
                if (Wanted(part)) Read(part);
            }
        }
        catch (Exception) when (end.IsCancellationRequested)
        {
            QuestsInternals.Info("world finds: the server is stopping, so the index build ended early");
        }
        catch (Exception e)
        {
            WorldIndex.Problem($"world finds: {e.GetType().Name}: {e.Message}");
            _state = WorldIndexState.Failed;
            _asked.Clear();
        }
        finally
        {
            lock (_gate) _thread = null;
        }
    }

    private bool Wanted(int part) =>
        !Chunks.TryGetValue(part, out var c) || (c.Error is not null && Environment.TickCount64 >= c.RetryAt);

    private void Read(int part)
    {
        try
        {
            var placements = WorldIndex.EveryPlacement(part);
            GameReads.ThrowIfEnded();   // the last read may have failed for the stop
            var records = new Record[placements.Count];
            var n = 0;
            foreach (var p in placements)
            {
                if (WorldIndex.TemplateOf(p.Template) is not { } t) continue;
                records[n++] = new Record(Register(t), p.LootId, Fixed(p.Position.X), Fixed(p.Position.Y), Fixed(p.Position.Z));
            }
            if (n != records.Length) Array.Resize(ref records, n);
            Chunks[part] = new(records);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException)
        {
            GameReads.ThrowIfEnded();   // failed for the stop: the next world's asks read it
            var msg = $"chunk {part} of the world scene did not read: {e.Message}";
            Chunks[part] = new([], msg, Environment.TickCount64 + (long)ChunkRetry.TotalMilliseconds);
            WorldIndex.Problem(msg);
        }
    }

    private static uint Fixed(double metres) => (uint)Math.Clamp(Math.Round(metres * Scale), 0, uint.MaxValue);

    private int Register(TemplateData t)
    {
        if (_templateIndices.TryGetValue(t.Guid, out var i)) return i;   // only the index thread registers
        var now = _templates;
        var next = new TemplateData[now.Length + 1];
        now.CopyTo(next, 0);
        next[now.Length] = t;
        Volatile.Write(ref _templates, next);                            // before any chunk that names it is published
        return _templateIndices[t.Guid] = now.Length;
    }

    /// <summary>Tests: ends the thread and forgets everything, also who asked.</summary>
    internal static void Reset()
    {
        PlacedIndex old;
        lock (WorldFindsUsers.Gate)
        {
            old = _current;
            Drop();
        }
        WorldFindsUsers.Reset();
        Thread? thread;
        lock (old._gate) thread = old._thread;
        thread?.Join();
    }
}
