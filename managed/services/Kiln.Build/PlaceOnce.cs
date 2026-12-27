// SPDX-License-Identifier: MIT
// Build.PlaceOnce: run a world edit once per world (a mod's new outpost), remembered in WorldData (Kiln.Saves) under
// the calling mod. The record and the edit reach the disk with the same world save: the edit's chunks are in Kiln's
// save regions, the record in that save's mod-data generation. A crash before the next save loses both, and the next
// boot places it again; never one without the other.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>A PlaceOnce record (one per key, per mod, per world). Only <see cref="Key"/>, <see cref="PlacedAt"/> and
/// <see cref="KilnVersion"/> are filled for a record made by the edit overload
/// (<see cref="Build.PlaceOnce(string, Func{Task{bool}})"/>).</summary>
public sealed class PlaceOnceRecord
{
    /// <summary>The key the mod gave to <c>PlaceOnce</c>.</summary>
    public string Key { get; set; } = "";

    /// <summary>When it was placed (UTC).</summary>
    public DateTimeOffset PlacedAt { get; set; }

    /// <summary>The position it was pasted at: <c>[x, y, z]</c> in world metres. Empty for the edit overload.</summary>
    public double[] At { get; set; } = [];

    /// <summary>The quarter turns the paste used (<see cref="PasteOptions.Rotation"/>).</summary>
    public int Rotation { get; set; }

    /// <summary>The name of the schematic (<see cref="Kiln.Schematic.Name"/>).</summary>
    public string Schematic { get; set; } = "";

    /// <summary>The hash of the schematic (<see cref="Kiln.Schematic.Hash"/>).</summary>
    public string Hash { get; set; } = "";

    /// <summary>The cells the paste covered: <c>[x, y, z, sizeX, sizeY, sizeZ]</c> in cells. Empty for the edit
    /// overload.</summary>
    public int[] Box { get; set; } = [];

    /// <summary>How many cells the paste changed.</summary>
    public long Cells { get; set; }

    /// <summary>How many props the paste placed.</summary>
    public int Props { get; set; }

    /// <summary>The Kiln version that placed it.</summary>
    public string KilnVersion { get; set; } = "";
}

/// <summary>What <see cref="Build.PlaceOnce(string, Schematic, WorldPosition, PasteOptions?)"/> did.</summary>
/// <param name="Placed">True when it placed now; false when the world already had it (<see cref="Record"/>) or the
/// edit failed (<see cref="Error"/>).</param>
/// <param name="AlreadyPlaced">True when the calling mod had already placed this key in this world, so nothing was placed
/// now.</param>
/// <param name="Record">The record: the new one when <paramref name="Placed"/>, the earlier one when
/// <paramref name="AlreadyPlaced"/>, otherwise null.</param>
/// <param name="Paste">The paste's result; null when it did not paste (already placed, the world never started, or the edit
/// overload was used).</param>
/// <param name="Error">Why it failed, in words; null when it did not fail.</param>
public sealed record PlaceOnceResult(bool Placed, bool AlreadyPlaced, PlaceOnceRecord? Record, PasteResult? Paste, string? Error = null)
    : IKilnResult
{
    /// <summary>The structure is in the world: placed now, or by an earlier call. Since 0.2.0-dev.27.</summary>
    public bool Ok => Placed || AlreadyPlaced;

    /// <summary>Why it is not (<see cref="Error"/>, else the paste's reason); null when <see cref="Ok"/>.
    /// Since 0.2.0-dev.27.</summary>
    public string? Reason => Ok ? null : Error ?? Paste?.Reason ?? "not placed";
}

public static partial class Build
{
    private const string PlaceOnceKey = "kiln.build.placeonce";

    private sealed class PlaceOnceBook
    {
        public Dictionary<string, PlaceOnceRecord> Records { get; set; } = new();
    }

    /// <summary>The calling mod's PlaceOnce records in this world.</summary>
    public static IReadOnlyList<PlaceOnceRecord> PlacedOnce => WorldData.TryGet<PlaceOnceBook>(PlaceOnceKey, out var b)
        ? b.Records.Values.OrderBy(r => r.PlacedAt).ToList()
        : [];

    /// <summary>Whether the calling mod placed <paramref name="key"/> in this world.</summary>
    public static bool WasPlaced(string key) => WorldData.TryGet<PlaceOnceBook>(PlaceOnceKey, out var b) && b.Records.ContainsKey(key);

    /// <summary>Pastes <paramref name="schematic"/> at <paramref name="at"/> unless the calling mod already placed
    /// <paramref name="key"/> in this world. Waits for the world to run and the tiles to load.</summary>
    /// <remarks>A late call (the calling mod has unloaded: its thread, timer or an await that resumed after the unload) places
    /// nothing and records nothing. A second call for a busy key waits up to five minutes, or returns an error
    /// immediately inside another edit to avoid waiting for itself. Since 1.0.</remarks>
    [TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    [RequiresCapability("kiln.build")]
    public static Task<PlaceOnceResult> PlaceOnce(string key, Schematic schematic, WorldPosition at, PasteOptions? options = null)
    {
        if (!ModContext.TryCallerOrRetired("Build.PlaceOnce", Assembly.GetCallingAssembly(), out var caller))
            return Task.FromResult(PlaceOnceUnloaded);
        ArgumentNullException.ThrowIfNull(schematic);
        return PlaceOnceCore(key, async () =>
        {
            var p = await schematic.Paste(at, options);
            return (p.Ok, p, new PlaceOnceRecord
            {
                At = [at.X, at.Y, at.Z],
                Rotation = options?.Rotation ?? 0,
                Schematic = schematic.Name,
                Hash = schematic.Hash,
                Box = [p.Box.X, p.Box.Y, p.Box.Z, p.Box.SizeX, p.Box.SizeY, p.Box.SizeZ],
                Cells = p.Cells.CellsChanged,
                Props = p.PropsPlaced,
            });
        }, caller);
    }

    /// <summary>Runs <paramref name="edit"/> (any Kiln.Build edits; return true when it worked) unless the calling
    /// mod already placed <paramref name="key"/> in this world.</summary>
    /// <remarks>An edit that takes several ticks and is cut off by a reload or a server stop leaves no record, so the next load
    /// runs it again; such an edit should look at what is already there. A late call (the calling mod has unloaded) runs no
    /// edit and records nothing (since 1.0). A second call for a key being placed waits up to five minutes for its turn.
    /// Inside another edit, asking for a busy key returns an error immediately to avoid waiting for itself.</remarks>
    [TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    [RequiresCapability("kiln.build")]
    public static Task<PlaceOnceResult> PlaceOnce(string key, Func<Task<bool>> edit)
    {
        if (!ModContext.TryCallerOrRetired("Build.PlaceOnce", Assembly.GetCallingAssembly(), out var caller, edit))
            return Task.FromResult(PlaceOnceUnloaded);
        ArgumentNullException.ThrowIfNull(edit);
        return PlaceOnceCore(key, async () => (await edit(), null, new PlaceOnceRecord()), caller);
    }

    private static PlaceOnceResult PlaceOnceUnloaded => new(false, false, null, null, "the calling mod has unloaded");

    /// <summary>Forgets a PlaceOnce record (the next PlaceOnce with that key places again). Does not undo the edit.</summary>
    public static bool ForgetPlaced(string key)
    {
        if (!WorldData.TryGet<PlaceOnceBook>(PlaceOnceKey, out var b) || !b.Records.Remove(key)) return false;
        WorldData.Set(PlaceOnceKey, b);
        return true;
    }

    // The caller's scheduler can drop a continuation on unload, so the public task and the key must
    // also be released by the two lifetime callbacks. Nothing inside the lock calls a mod or wakes a waiter.
    private static readonly Dictionary<(ModContext Mod, long Session, string Key), Task> Placing = new();
    private static readonly AsyncLocal<Task?> CurrentEdit = new();

    private static Task<PlaceOnceResult> PlaceOnceCore(string key, Func<Task<(bool Ok, PasteResult? Paste, PlaceOnceRecord Record)>> run,
        ModContext? caller)
    {
        var done = new TaskCompletionSource<PlaceOnceResult>();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = Lifecycle.ServerSession;
        var fromMenu = Lifecycle.Phase == ServerPhase.Idle;
        var mod = ModContext.CurrentMod;
        EventSubscription? stop = null;
        var slot = (mod!, session, key);

        void Release()
        {
            stop?.Dispose();
            if (mod is not null) mod.Retiring -= Retire;
            lock (Placing)
                if (Placing.TryGetValue(slot, out var owner) && owner == released.Task) Placing.Remove(slot);
            released.TrySetResult();
        }
        void Retire()
        {
            Release();
            done.TrySetResult(PlaceOnceUnloaded);
        }
        void End()
        {
            Release();
            done.TrySetResult(new(false, false, null, null, "the server world ended"));
        }

        async Task Place()
        {
            try
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(key);
                if (mod is null) throw new InvalidOperationException("PlaceOnce needs a mod context (call it from mod code)");
                if (ModContext.LateCall("Build.PlaceOnce", caller) || !mod.TryOnRetiring(Retire)) { Retire(); return; }
                stop = Events.On<ServerStoppingEvent>(_ => End(), EventPriority.Lowest);
                if (released.Task.IsCompleted) return;
                var until = DateTime.UtcNow + TimeSpan.FromMinutes(5);
                while (Lifecycle.Phase == ServerPhase.Idle || !(Spawn.Available ? Spawn.WorldRunning : Grid is not null))
                {
                    if (done.Task.IsCompleted) return;
                    if (Lifecycle.Phase == ServerPhase.Stopping) { End(); return; }
                    if (DateTime.UtcNow > until)
                    {
                        done.TrySetResult(new(false, false, null, null, "the world did not start running"));
                        return;
                    }
                    await mod.Scheduler.NextTick();
                }
                // A client mod can ask from the menu before its first hosted session exists.
                // Bind the key once, before acquiring it. A call already in a world never switches.
                if (fromMenu)
                {
                    session = Lifecycle.ServerSession;
                    lock (Placing) slot = (mod, session, key);
                }
                var waitingSince = Environment.TickCount64;
                while (true)
                {
                    if (done.Task.IsCompleted) return;
                    if (session != Lifecycle.ServerSession || Lifecycle.Phase == ServerPhase.Stopping) { End(); return; }
                    Task? running;
                    lock (Placing)
                    {
                        if (released.Task.IsCompleted) return;
                        if (!Placing.TryGetValue(slot, out running)) { Placing.Add(slot, released.Task); break; }
                    }
                    // An edit may place another key, but waiting for an unfinished edit from inside one
                    // can close a cycle, even through a different key or after an await.
                    if (CurrentEdit.Value is { IsCompleted: false })
                    {
                        done.TrySetResult(new(false, false, null, null, "an edit cannot wait for another placement in progress"));
                        return;
                    }
                    var left = Math.Max(0, 300_000 - (Environment.TickCount64 - waitingSince));
                    try { await running.WaitAsync(TimeSpan.FromMilliseconds(left)); }
                    catch (TimeoutException)
                    {
                        done.TrySetResult(new(false, false, null, null, "the earlier placement is still running"));
                        return;
                    }
                }
                if (ModContext.LateCall("Build.PlaceOnce", caller)) { Retire(); return; }
                var book = WorldData.Get<PlaceOnceBook>(PlaceOnceKey);
                if (book.Records.TryGetValue(key, out var have))
                {
                    done.TrySetResult(new(false, true, have, null));
                    return;
                }
                CurrentEdit.Value = released.Task;
                var (ok, paste, record) = await run();
                if (done.Task.IsCompleted) return;
                if (session != Lifecycle.ServerSession || Lifecycle.Phase == ServerPhase.Stopping) { End(); return; }
                if (ModContext.LateCall("Build.PlaceOnce", caller)) { Retire(); return; }
                if (!ok)
                {
                    done.TrySetResult(new(false, false, null, paste, paste is null ? "the edit reported failure" : $"paste: {paste.Cells.Refusal}, {paste.PropsFailed} prop(s) failed"));
                    return;
                }
                record.Key = key;
                record.PlacedAt = DateTimeOffset.UtcNow;
                record.KilnVersion = Game.KilnVersion;
                book = WorldData.Get<PlaceOnceBook>(PlaceOnceKey);
                book.Records[key] = record;
                WorldData.Set(PlaceOnceKey, book);
                mod.Log.Info($"build: placed '{key}' once in world {Saves.WorldId} ({record.Cells} cells, {record.Props} props)");
                done.TrySetResult(new(true, false, record, paste));
            }
            catch (OperationCanceledException e) { done.TrySetCanceled(e.CancellationToken); }
            catch (Exception e) { done.TrySetException(e); }
            finally { Release(); }
        }

        _ = Place();
        return done.Task;
    }
}
