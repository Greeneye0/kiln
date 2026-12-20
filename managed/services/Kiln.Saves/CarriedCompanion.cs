// SPDX-License-Identifier: MIT
// The player's copy of a character's carried values (Persist.Carried): kiln/data/characters/items/<character>.json on the
// player's machine, next to the character sidecar (CharacterSidecar) and, like it, never in the game's save folder. It holds
// the last snapshot a world sent (CarriedSync) or a hosted world wrote, exactly as that world made it (canonical JSON with its
// id), and one older copy (.prev). Written atomically and through to the disk before the world is told it arrived. A file of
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

    /// <summary>A hosted world's writes still to do, by path: the newest bytes (the writer's job takes them).</summary>
    private static readonly Dictionary<string, (Guid Id, byte[] Bytes, string SnapshotId)> Pending = new(StringComparer.Ordinal);

    /// <summary>Hosted writes that finished (path, snapshot id, success), told on the tick thread (<see cref="Landed"/>).</summary>
    private static readonly ConcurrentQueue<(Guid Id, string SnapshotId, bool Ok)> Done = new();

    internal static string Dir => Path.Combine(KilnPaths.Root, "data", "characters", "items");

    internal static string PathOf(Guid id) => Path.Combine(Dir, $"{id:N}.json");

    /// <summary>The character's copy: the file, else its older copy.</summary>
    internal static Read Load(Guid id)
    {
        var path = PathOf(id);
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
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new Read(State.Damaged, null, e.Message);
        }
        if (bytes.Length > CarriedCodec.MaxBytes) return new Read(State.Damaged, null, $"{bytes.Length} bytes, over {CarriedCodec.MaxBytes}");
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = CarriedCodec.MaxDepth });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return new Read(State.Damaged, null, "not a JSON object");
            var schema = doc.RootElement.TryGetProperty("schema", out var s) && s.TryGetInt32(out var n) ? n : 0;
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
                var disk = new DiskTime();
                Directory.CreateDirectory(Dir);
                if (now.State == State.Ok) File.Copy(path, path + ".prev", overwrite: true);
                else if (now.State == State.Damaged && File.Exists(path))
                {
                    // the only copy of the damaged bytes must not disappear: aside first, or no replacement
                    var aside = path + ".corrupt-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + Guid.NewGuid().ToString("N");
                    WorldStore.WriteAtomic(aside, File.ReadAllBytes(path), ref disk, WorldStore.Durability.Through);
                }
                WorldStore.WriteAtomic(path, bytes, ref disk, WorldStore.Durability.Through);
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
    internal static void WriteLater(Guid id, byte[] bytes, string snapshotId, string? world)
    {
        var path = PathOf(id);
        lock (Pending) Pending[path] = (id, bytes, snapshotId);
        Queue(path, world);
    }

    private static void Queue(string path, string? world) =>
        SaveWriter.Shared.Background(new SaveWriter.FileJob
        {
            Epoch = 0, Root = "", WorldId = world, What = $"carried items {Path.GetFileName(path)}", Work = () => Flush(path),
        });

    private static DiskTime Flush(string path)
    {
        (Guid Id, byte[] Bytes, string SnapshotId) job;
        lock (Pending)
            if (!Pending.TryGetValue(path, out job)) return new DiskTime();
        var ok = Write(job.Id, job.Bytes, out var why);
        lock (Pending)
            if (Pending.TryGetValue(path, out var now) && ReferenceEquals(now.Bytes, job.Bytes) && ok) Pending.Remove(path);
        if (!ok) SavesRuntime.Log(LogLevel.Warn, $"carried: {Path.GetFileName(path)} not written ({why}); the next save tries again");
        Done.Enqueue((job.Id, job.SnapshotId, ok));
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
}
