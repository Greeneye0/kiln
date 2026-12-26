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
    /// nothing and records nothing. Since 1.0.</remarks>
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
    /// edit and records nothing (since 1.0).</remarks>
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

    private static async Task<PlaceOnceResult> PlaceOnceCore(string key, Func<Task<(bool Ok, PasteResult? Paste, PlaceOnceRecord Record)>> run,
        ModContext? caller)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var mod = ModContext.CurrentMod ?? throw new InvalidOperationException("PlaceOnce needs a mod context (call it from mod code)");
        // the world must run (save loaded, so WorldData holds this world's records)
        var until = DateTime.UtcNow + TimeSpan.FromMinutes(5);
        while (!(Spawn.Available ? Spawn.WorldRunning : Grid is not null))
        {
            if (ModContext.LateCall("Build.PlaceOnce", caller)) return PlaceOnceUnloaded;  // the retired instance never ticks again
            if (DateTime.UtcNow > until) return new PlaceOnceResult(false, false, null, null, "the world did not start running");
            await mod.Scheduler.NextTick();
        }
        // One placement of a key at a time: the record is written only once the edit is done (a paste waits for tiles over
        // several ticks), so a second call meanwhile (two players joining) waits for the first and then finds its record,
        // or places when the first failed.
        var slot = (mod, Lifecycle.ServerSession, key);
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        while (true)
        {
            Task? running;
            lock (Placing)
                if (!Placing.TryGetValue(slot, out running)) { Placing[slot] = mine.Task; break; }
            await running;  // never faults: set in the finally below
        }
        try
        {
            var book = WorldData.Get<PlaceOnceBook>(PlaceOnceKey);
            if (book.Records.TryGetValue(key, out var have)) return new PlaceOnceResult(false, true, have, null);
            // The retired instance: its record would be refused once a reload runs, and the next call would place it again.
            if (ModContext.LateCall("Build.PlaceOnce", caller)) return PlaceOnceUnloaded;
            var (ok, paste, record) = await run();
            if (!ok) return new PlaceOnceResult(false, false, null, paste, paste is null ? "the edit reported failure" : $"paste: {paste.Cells.Refusal}, {paste.PropsFailed} prop(s) failed");
            record.Key = key;
            record.PlacedAt = DateTimeOffset.UtcNow;
            record.KilnVersion = Game.KilnVersion;
            book = WorldData.Get<PlaceOnceBook>(PlaceOnceKey);
            book.Records[key] = record;
            WorldData.Set(PlaceOnceKey, book);
            mod.Log.Info($"build: placed '{key}' once in world {Saves.WorldId} ({record.Cells} cells, {record.Props} props)");
            return new PlaceOnceResult(true, false, record, paste);
        }
        finally
        {
            lock (Placing) Placing.Remove(slot);
            mine.SetResult();
        }
    }

    // The PlaceOnce calls that are placing now, by mod, server world and key.
    private static readonly Dictionary<(ModContext Mod, long Session, string Key), Task> Placing = new();
}
