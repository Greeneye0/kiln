// SPDX-License-Identifier: MIT
// The player's copy of a character's carried values (Persist.Carried): kiln/data/characters/items/<character>.json on the
// player's machine, next to the character sidecar (CharacterSidecar) and, like it, never in the game's save folder. It holds
// the last snapshot a world sent (CarriedSync) or a hosted world wrote, exactly as that world made it (canonical JSON with its
// id), and one older copy (.prev). Written atomically and through to the disk, off the tick thread (Kiln.Saves' writer), before
// the world is told it arrived: a world's update is decoded and checked there too, and acknowledged on a later tick only when
// that exact write landed and the visit is still the one it came for (CarriedSync.ClientAcks). A file of
// another format (a newer Kiln's) is never rewritten: it is not offered, and an update is refused while it is there. A file
// that cannot be read is moved aside (.corrupt-...) before a good one replaces it, never lost.
// The values in it are readable and editable by whoever controls this machine: the next world validates them, and a world
// never takes them as proof of anything (docs/kiln/services/saves.md "Carried values", privacy).
using System.Collections.Concurrent;
using System.Text.Json;

namespace Kiln;

internal static class CarriedCompanion
{
    /// <summary>What the player's copy of one character is.</summary>
    internal enum State
    {
        /// <summary>No file (nor its older copy): the character carries nothing yet.</summary>
        None,

        /// <summary>A snapshot of this format: <see cref="Read.Bytes"/>.</summary>
        Ok,

        /// <summary>Another format (a newer Kiln wrote it): kept as it is, never offered or replaced by this Kiln.</summary>
        Unknown,

        /// <summary>Unreadable (and so is its older copy): not offered; a good update moves it aside first.</summary>
        Damaged,
    }

    internal readonly record struct Read(State State, byte[]? Bytes, string Why);

    private static readonly object Writing = new();

    /// <summary>Writes still to do, by path: the newest bytes (the writer's job takes them), the snapshot they are, and for a
    /// world's update to this player (<see cref="Visit"/> not empty) that they are still to be decoded and checked.</summary>
    private sealed record Job(Guid Id, byte[] Bytes, string SnapshotId, Guid Visit);

    private static readonly Dictionary<string, Job> Pending = new(StringComparer.Ordinal);

    /// <summary>Writes that finished, told on the tick thread: a hosted world's (<see cref="Landed"/>) and a world's updates
    /// to this player (<see cref="ClientLanded"/>).</summary>
    private static readonly ConcurrentQueue<(Guid Id, string SnapshotId, bool Ok)> Done = new();
    private static readonly ConcurrentQueue<(Guid Id, Guid Visit, string SnapshotId, bool Ok, string Why)> ClientDone = new();

    internal static string Dir => Path.Combine(KilnPaths.Root, "data", "characters", "items");

    internal static string PathOf(Guid id) => Path.Combine(Dir, $"{id:N}.json");

    /// <summary>The character's copy: what is still to be written of it (the newest, as the character sidecar's
    /// <c>Load</c> gives its newest contents), else the file, else its older copy.</summary>
    internal static Read Load(Guid id)
    {
        var path = PathOf(id);
        lock (Pending)
            if (Pending.TryGetValue(path, out var waiting))
                return new Read(State.Ok, waiting.Bytes, "");
        var first = Classify(path);
        if (first.State is State.Ok or State.Unknown) return first;
        var older = Classify(path + ".prev");
        if (older.State is State.Ok or State.Unknown)
        {
            if (first.State == State.Damaged)
                SavesRuntime.Log(LogLevel.Warn, $"carried: {Path.GetFileName(path)} is unreadable ({first.Why}); its older copy is used");
            return older;
        }
        return first.State == State.Damaged ? first : older.State == State.Damaged ? older : new Read(State.None, null, "");
    }

    private static Read Classify(string path)
    {
        byte[] bytes;
        try
        {
            if (!File.Exists(path)) return new Read(State.None, null, "");
            WorldStore.Io("read");
            using var file = File.OpenRead(path);
            if (file.Length > CarriedCodec.MaxBytes) return new Read(State.Damaged, null, $"{file.Length} bytes, over {CarriedCodec.MaxBytes}");
            bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new Read(State.Damaged, null, e.Message);
        }
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = CarriedCodec.MaxDepth });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return new Read(State.Damaged, null, "not a JSON object");
            var schema = doc.RootElement.TryGetProperty("schema", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var n) ? n : 0;
            return schema == CarriedSnapshot.Schema ? new Read(State.Ok, bytes, "")
                : schema > CarriedSnapshot.Schema ? new Read(State.Unknown, bytes, $"format {schema}, written by a newer Kiln")
                : new Read(State.Damaged, null, $"format {schema}");
        }
        catch (JsonException e)
        {
            return new Read(State.Damaged, null, "not JSON: " + e.Message);
        }
    }

    /// <summary>Writes <paramref name="bytes"/> (a snapshot of this format) as the character's copy, through to the disk,
    /// keeping the one before as <c>.prev</c>. False with <paramref name="why"/> when it was not written: the file is of a
    /// newer format (kept), or the disk refused. Any thread; one write of the folder at a time.</summary>
    internal static bool Write(Guid id, byte[] bytes, out string why)
    {
        var path = PathOf(id);
        lock (Writing)
        {
            try
            {
                var now = Classify(path);
                if (now.State == State.Unknown)
                {
                    why = $"{Path.GetFileName(path)} is {now.Why}: it is kept as it is";
                    return false;
                }
                if (now.State == State.Ok && now.Bytes.AsSpan().SequenceEqual(bytes))
                {
                    why = "";  // written already (an update whose ack was lost)
                    return true;
                }
                var disk = new DiskTime();
                CharacterSidecar.Replace(path, bytes, now.State == State.Ok, ref disk);
                why = "";
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                why = e.Message;
                return false;
            }
        }
    }

    /// <summary>A hosted world's own player: the write goes to Kiln.Saves' writer, off the tick thread; its outcome is told
    /// by <see cref="Landed"/> on the tick. A newer one replaces a write still waiting.</summary>
    internal static void WriteLater(Guid id, byte[] bytes, string snapshotId, string? world) => Later(new Job(id, bytes, snapshotId, Guid.Empty), world);

    /// <summary>A world's update to this player (<paramref name="visit"/>): decoded and checked, then written, by Kiln.Saves'
    /// writer, off the tick thread; its outcome is told by <see cref="ClientLanded"/> on the tick. A newer update of the
    /// character replaces one still waiting (the newest is written once).</summary>
    internal static void UpdateLater(Guid id, Guid visit, byte[] bytes, string snapshotId) => Later(new Job(id, bytes, snapshotId, visit), null);

    private static void Later(Job job, string? world)
    {
        var path = PathOf(job.Id);
        lock (Pending) Pending[path] = job;
        Queue(path, world);
    }

    private static void Queue(string path, string? world) =>
        SaveWriter.Shared.Background(new SaveWriter.FileJob
        {
            Epoch = 0, Root = "", WorldId = world, What = $"carried items {Path.GetFileName(path)}", Work = () => Flush(path),
        });

    private static DiskTime Flush(string path)
    {
        Job? job;
        lock (Pending)
            if (!Pending.TryGetValue(path, out job)) return new DiskTime();
        var why = "";
        var ok = (job.Visit == Guid.Empty || Valid(job, out why)) && Write(job.Id, job.Bytes, out why);
        lock (Pending)
            // written, or a world's update that does not read (never written): the job is done; a hosted write that failed waits
            if (Pending.TryGetValue(path, out var now) && ReferenceEquals(now, job) && (ok || job.Visit != Guid.Empty)) Pending.Remove(path);
        if (!ok) SavesRuntime.Log(LogLevel.Warn, $"carried: {Path.GetFileName(path)} not written ({why}); " +
                                                 (job.Visit == Guid.Empty ? "the next save tries again" : "not acknowledged: the world sends it again"));
        if (job.Visit == Guid.Empty) Done.Enqueue((job.Id, job.SnapshotId, ok));
        else ClientDone.Enqueue((job.Id, job.Visit, job.SnapshotId, ok, why));
        return new DiskTime();
    }

    // a world's update: a snapshot of this format of the character, with the id the update named
    private static bool Valid(Job job, out string why)
    {
        var snapshot = CarriedCodec.Decode(job.Bytes, job.Id, out why, out _);
        if (snapshot is null) return false;
        if (snapshot.Id == job.SnapshotId) return true;
        why = "its id is not the update's";
        return false;
    }

    /// <summary>Hosted writes still to do are tried again (every save and a world's close).</summary>
    internal static void RetryPending()
    {
        string[] paths;
        lock (Pending) paths = Pending.Keys.ToArray();
        foreach (var path in paths) Queue(path, null);
    }

    /// <summary>The hosted writes that finished since the last call. Tick thread.</summary>
    internal static IEnumerable<(Guid Id, string SnapshotId, bool Ok)> Landed()
    {
        while (Done.TryDequeue(out var d)) yield return d;
    }

    /// <summary>The world's updates whose write finished (or that did not read) since the last call. Tick thread.</summary>
    internal static IEnumerable<(Guid Id, Guid Visit, string SnapshotId, bool Ok, string Why)> ClientLanded()
    {
        while (ClientDone.TryDequeue(out var d)) yield return d;
    }

    /// <summary>Tests: a new process (writes still queued are forgotten).</summary>
    internal static void ResetForTests()
    {
        lock (Pending) Pending.Clear();
        while (Done.TryDequeue(out _)) { }
        while (ClientDone.TryDequeue(out _)) { }
    }
}
