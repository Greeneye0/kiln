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

        /// <summary>Another format or unavailable on disk: never offered or replaced by this Kiln.</summary>
        Unknown,

        /// <summary>Unreadable (and so is its older copy): not offered; a good update moves it aside first.</summary>
        Damaged,
    }

    internal sealed record Read(State State, byte[]? Bytes, string Why);

    // The writer gets only the character id and this completion. Peer, visit and mod state stay on the tick.
    internal sealed class Reading
    {
        internal volatile Read? Result;
        internal volatile bool Canceled;
    }

    internal static Reading LoadLater(Guid id)
    {
        var reading = new Reading();
        SaveWriter.Shared.Background(new SaveWriter.FileJob
        {
            Epoch = 0, Root = "", WorldId = null, What = $"carried items read {id:N}",
            Work = () =>
            {
                if (!reading.Canceled) reading.Result = Load(id);
                return new DiskTime();
            },
        });
        return reading;
    }

    private static readonly object Writing = new();

    /// <summary>Writes still to do, by path: the newest bytes (the writer's job takes them), the snapshot they are, and for a
    /// world's update to this player (<see cref="Visit"/> not empty) that they are still to be decoded and checked.</summary>
    private sealed class Job(Guid id, byte[] bytes, string snapshotId, Guid visit)
    {
        internal readonly Guid Id = id, Visit = visit;
        internal readonly byte[] Bytes = bytes;
        internal readonly string SnapshotId = snapshotId;

        // Usually only the writer reads this. A new hello can overtake that writer and needs the same check.
        private readonly Lazy<(ulong Revision, IReadOnlyList<string> Ancestry, string Why)> _check = new(() =>
        {
            var snapshot = CarriedCodec.Decode(bytes, id, out var why, out _);
            if (snapshot is null) return (0, [], why);
            return snapshot.Id == snapshotId ? (snapshot.Revision, snapshot.Ancestry, "") : (0, [], "its id is not the update's");
        });

        /// <summary>The snapshot's ancestry once <see cref="Valid"/> read it (empty when it did not read).</summary>
        internal IReadOnlyList<string> Ancestry => _check.Value.Ancestry;

        internal bool Valid(out ulong revision, out string why)
        {
            revision = 0;
            why = "";
            if (Visit == Guid.Empty) return true;  // the hosted world froze this copy
            (revision, var ancestry, why) = _check.Value;
            if (why.Length != 0) return false;
            lock (Pending)
                if (_landed.Character == Id && _landed.Visit == Visit && SnapshotId != _landed.Id && !ancestry.Contains(_landed.Id) &&
                    // the history first: after the last number there is the count starts again (CarriedLedger.Next), so the
                    // one after it has a lower number and names the landed one, and a late retry from before has a higher one
                    (_landed.Ancestry.Contains(SnapshotId) || revision <= _landed.Revision))
                {
                    why = "this visit already wrote a later or conflicting snapshot";
                    return false;
                }
            return true;
        }
    }

    // Only updates within one visit are ordered. A different world may replace a mismatched lineage.
    private static (Guid Character, Guid Visit, ulong Revision, string Id, IReadOnlyList<string> Ancestry) _landed = (default, default, 0, "", []);

    // Exact fingerprints of the last verified pair, never timestamps or unchecked ids from the files.
    // A quick rejoin or rotation need not decode and rebuild either snapshot a second time.
    private sealed record Verified(Guid Character, string Hash);
    private static volatile Verified? _verified, _rotated;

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
        Job? waiting;
        lock (Pending) Pending.TryGetValue(path, out waiting);
        var first = Classify(path, id, out _);
        // A failed hosted write stays pending across visits. The effective file may have changed.
        if (first.State == State.Unknown) return first;
        var older = first.State == State.Ok ? null : Classify(path + ".prev", id, out _);
        if (older?.State == State.Unknown) return older;
        if (waiting is not null && waiting.Valid(out _, out _)) return new Read(State.Ok, waiting.Bytes, "");
        if (older is null) return first;
        if (older.State == State.Ok)
        {
            if (first.State == State.Damaged)
                SavesRuntime.Log(LogLevel.Warn, $"carried: {Path.GetFileName(path)} is unreadable ({first.Why}); its older copy is used");
            return older;
        }
        return first.State == State.Damaged ? first : older;
    }

    private static Read Classify(string path, Guid id, out Verified? fingerprint, bool writing = false)
    {
        fingerprint = null;
        byte[] bytes;
        try
        {
            using var file = File.OpenRead(path);
            WorldStore.Io("read");
            var length = file.Length;
            if (length > CarriedCodec.MaxBytes) return new Read(State.Unknown, null, $"{length} bytes, over {CarriedCodec.MaxBytes}");
            bytes = new byte[(int)length];
            file.ReadExactly(bytes);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new Read(State.None, null, "");
        }
        catch (Exception e) when (!writing && (e is IOException or UnauthorizedAccessException))
        {
            // Do not report a missing copy, rotate it, or disclose a local path to the server.
            SavesRuntime.Log(LogLevel.Warn, $"carried: {Path.GetFileName(path)} could not be read: {e.Message}");
            return new Read(State.Unknown, null, "the player's copy could not be read from disk");
        }
        var candidate = new Verified(id, CarriedStore.HashOf(bytes));
        if (_verified != candidate && _rotated != candidate)
        {
            if (CarriedCodec.Decode(bytes, id, out var why, out var unknown) is null)
                return new Read(unknown ? State.Unknown : State.Damaged, null, why);
            _verified = candidate;
        }
        fingerprint = candidate;
        return new Read(State.Ok, bytes, "");
    }

    /// <summary>Writes <paramref name="bytes"/> (a snapshot of this format) as the character's copy, through to the disk,
    /// keeping the one before as <c>.prev</c>. False with <paramref name="why"/> when it was not written: the file is of a
    /// newer format (kept), or the disk refused. Any thread; one write of the folder at a time.</summary>
    internal static bool Write(Guid id, byte[] bytes, out string why) => Write(id, bytes, out why, out _, retryIo: false);

    private static bool Write(Guid id, byte[] bytes, out string why, out bool deferred, bool retryIo)
    {
        deferred = false;
        var path = PathOf(id);
        lock (Writing)
        {
            try
            {
                var now = Classify(path, id, out var current, writing: true);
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
                // Replace rotates a good primary over .prev. With a missing or damaged primary
                // that older copy is the effective file. Neither operation may hide a newer format.
                var previous = Classify(path + ".prev", id, out _, writing: true);
                if (previous.State == State.Unknown)
                {
                    why = $"{Path.GetFileName(path)}.prev is {previous.Why}: it is kept as it is";
                    return false;
                }
                var disk = new DiskTime();
                CharacterSidecar.Replace(path, bytes, now.State == State.Ok, ref disk);
                if (current is not null) _rotated = current;
                _verified = new Verified(id, CarriedStore.HashOf(bytes));
                why = "";
                return true;
            }
            catch (Exception e) when (!retryIo && (e is IOException or UnauthorizedAccessException))
            {
                deferred = true;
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
        lock (Pending)
        {
            // A delayed retry can arrive before the writer has even seen the newer revision. Only compare
            // within a visit, and as Valid does once it lands: the history first (one that names the other is
            // newer), then the numbers, keeping the first of equal revisions. The writer still checks the whole
            // snapshot and its id.
            if (job.Visit != Guid.Empty && Pending.TryGetValue(path, out var queued) && queued.Visit == job.Visit &&
                !CarriedCodec.NamesAncestor(job.Bytes, queued.SnapshotId) &&
                (CarriedCodec.NamesAncestor(queued.Bytes, job.SnapshotId) ||
                 CarriedCodec.RevisionHint(queued.Bytes) is > 0 and var revision && revision >= CarriedCodec.RevisionHint(job.Bytes))) return;
            Pending[path] = job;
        }
        Queue(path, world);
    }

    private static void Queue(string path, string? world)
    {
        // RunFile retries I/O exceptions, including at shutdown. Only the last attempt reports a
        // failed write to the tick. Each retry picks up the latest pending job for this path.
        var attempt = 0;
        SaveWriter.Shared.Background(new SaveWriter.FileJob
        {
            Epoch = 0, Root = "", WorldId = world, What = $"carried items {Path.GetFileName(path)}",
            Work = () => Flush(path, retryIo: ++attempt < SidecarFiles.WriteAttempts),
        });
    }

    private static DiskTime Flush(string path, bool retryIo)
    {
        Job? job;
        lock (Pending)
            if (!Pending.TryGetValue(path, out job)) return new DiskTime();
        var deferred = false;
        var ok = job.Valid(out var revision, out var why) && Write(job.Id, job.Bytes, out why, out deferred, retryIo);
        lock (Pending)
        {
            if (ok && job.Visit != Guid.Empty) _landed = (job.Id, job.Visit, revision, job.SnapshotId, job.Ancestry);
            // Only a hosted I/O failure waits. A format refusal must never mask a newer file on the next visit.
            if ((!deferred || job.Visit != Guid.Empty) && Pending.TryGetValue(path, out var now) && ReferenceEquals(now, job)) Pending.Remove(path);
        }
        if (!ok) SavesRuntime.Log(LogLevel.Warn, $"carried: {Path.GetFileName(path)} not written ({why}); " +
                                                 (job.Visit != Guid.Empty ? "not acknowledged: the world sends it again"
                                                     : deferred ? "the next save tries again" : "the player's copy stays as it is"));
        if (deferred) SaveFailures.Failed();  // the disk refused every attempt (a copy of a newer format is no failure)
        if (job.Visit == Guid.Empty) Done.Enqueue((job.Id, job.SnapshotId, ok));
        else ClientDone.Enqueue((job.Id, job.Visit, job.SnapshotId, ok, why));
        return new DiskTime();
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
        lock (Pending)
        {
            Pending.Clear();
            _landed = (default, default, 0, "", []);
            _verified = _rotated = null;
        }
        while (Done.TryDequeue(out _)) { }
        while (ClientDone.TryDequeue(out _)) { }
    }
}
