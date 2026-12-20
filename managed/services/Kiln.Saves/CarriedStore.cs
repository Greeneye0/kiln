// SPDX-License-Identifier: MIT
// One world's record of each character's carried values (Persist.Carried): the ledger of the snapshots it made or took, its
// last snapshot, and the offers it kept for inspection. Staged with the world's save, in the same generation as the
// character's instance records: kiln.items' captures-done staging hands over the carried pairs of each character it froze
// (PlayerStorageNative.StageBatch), and this store pairs them with the carried values of the same settled InstanceStore
// state (WorldStore.Stage). A snapshot is published (sent to the player's Kiln, CarriedSync.cs) only once BOTH its
// generation's staging is on disk and the game wrote that generation's world file, in either order. A failed or interrupted
// write, a refused capture or a snapshot over the wire budget keeps the last good copy and says why; the next save retries.
// Nothing here edits the game's saves. docs/kiln/services/saves.md "Carried values".
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>An offer a world did not take, kept for inspection: its bytes as they came (any format), why, and from where.</summary>
internal sealed record CarriedParked(string Reason, string Source, long UnixMs, string Bytes)
{
    public JsonObject Write() => new() { ["reason"] = Reason, ["source"] = Source, ["unixMs"] = UnixMs, ["bytes"] = Bytes };

    public static CarriedParked Read(JsonObject o) => new(o["reason"]?.GetValue<string>() ?? "", o["source"]?.GetValue<string>() ?? "",
        o["unixMs"]?.GetValue<long>() ?? 0, o["bytes"]?.GetValue<string>() ?? throw new FormatException("a parked offer without its bytes"));
}

internal sealed class CarriedStore(WorldStore owner)
{
    internal const string Prefix = "carried-items/", Mod = "kiln-carried", Key = "record";
    internal const int Format = 1;

    /// <summary>Offers kept per character; the oldest goes first (said in the log). Offers come from players' machines: the
    /// bound keeps a client that sends a new offer at every join from growing this world's save without end.</summary>
    internal const int MaxParked = 4;

    internal static string Scope(CharacterKey c) => Prefix + c.Text;

    /// <summary>One character's record on this world.</summary>
    internal sealed class Record
    {
        public CarriedLedger Ledger = new();
        public CarriedSnapshot? Last;
        public readonly List<CarriedParked> Parked = [];

        /// <summary>The bytes of a record this Kiln could not read: kept as they are, never staged over, and no offer is
        /// taken for the character (a damaged ledger authorizes nothing).</summary>
        public string? Unreadable;

        /// <summary>Why this world's last save did not make a new snapshot for the character (its last good one stays).</summary>
        public string? Degraded;
    }

    private readonly Dictionary<CharacterKey, Record> _records = [];

    /// <summary>The carried pairs of the captures of the save being staged, by character: the map, or null with why.</summary>
    private readonly Dictionary<CharacterKey, (uint Generation, CarriedMap? Map, string Why)> _captured = [];

    private readonly Dictionary<uint, Dictionary<CharacterKey, CarriedSnapshot>> _pending = [];
    private readonly Dictionary<CharacterKey, CarriedSnapshot> _committed = [];
    private readonly Dictionary<uint, SaveWriter.StageJob> _stages = [];
    private readonly ConcurrentQueue<(uint Generation, bool Success, SaveWriter.StageJob Job)> _outcomes = new();

    /// <summary>Generations whose world file the game wrote before their staging was on disk: published when it lands.</summary>
    private readonly HashSet<uint> _worldWritten = [];

    /// <summary>Called on the tick thread when a character's snapshot became publishable (both writes done).</summary>
    internal Action<CharacterKey, CarriedSnapshot>? Published;

    internal string? Failure { get; private set; }

    internal void Clear()
    {
        _records.Clear();
        _captured.Clear();
        _pending.Clear();
        _committed.Clear();
        _stages.Clear();
        _worldWritten.Clear();
        while (_outcomes.TryDequeue(out _)) { }
        Failure = null;
    }

    /// <summary>The character's record (read from the world's data the first time).</summary>
    internal Record RecordOf(CharacterKey character)
    {
        if (_records.TryGetValue(character, out var r)) return r;
        r = new Record();
        if (owner.FindBundle(Scope(character))?.Keys.GetValueOrDefault(Key)?.Json is { } json)
        {
            try { Read(json, character, r); }
            catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException or ArgumentException)
            {
                r = new Record { Unreadable = json };
                SavesRuntime.Log(LogLevel.Warn, $"carried: the record of character {character} is unreadable and kept as it is " +
                                                $"(no snapshot is made or taken for it here): {e.Message}");
            }
        }
        return _records[character] = r;
    }

    private static void Read(string json, CharacterKey character, Record r)
    {
        if (JsonNode.Parse(json) is not JsonObject o) throw new FormatException("not a JSON object");
        if (o["format"]?.GetValue<int>() is not Format) throw new FormatException($"format {o["format"]?.ToJsonString() ?? "none"}");
        r.Ledger = CarriedLedger.Read(o["ledger"] as JsonObject ?? throw new FormatException("no ledger"));
        if (o["snapshot"]?.GetValue<string>() is { } text)
        {
            r.Last = CarriedCodec.Decode(Encoding.UTF8.GetBytes(text), character.Id, out var why, out _)
                     ?? throw new FormatException("its last snapshot: " + why);
            if (r.Last.Id != r.Ledger.LastId) throw new FormatException("its last snapshot is not the ledger's");
        }
        foreach (var p in o["parked"] as JsonArray ?? [])
            r.Parked.Add(CarriedParked.Read(p as JsonObject ?? throw new FormatException("a parked offer is not an object")));
        r.Degraded = o["degraded"]?.GetValue<string>();
    }

    private void Write(CharacterKey character, Record r)
    {
        if (r.Unreadable is not null) return;  // never staged over
        var o = new JsonObject
        {
            ["format"] = Format,
            ["character"] = character.Id.ToString("D"),
            ["ledger"] = r.Ledger.Write(),
        };
        if (r.Last is { } last) o["snapshot"] = Encoding.UTF8.GetString(CarriedCodec.Encode(last));
        if (r.Parked.Count > 0) o["parked"] = new JsonArray(r.Parked.Select(p => (JsonNode?)p.Write()).ToArray());
        if (r.Degraded is { } d) o["degraded"] = d;
        owner.GetBundleRaw(Scope(character), Mod).Keys[Key] = new WorldStore.Slot { Json = o.ToJsonString() };
    }

    // ------------------------------------------------------------------------------------------------ staging ----

    /// <summary>kiln.items froze <paramref name="character"/> in the captures-done batch of <paramref name="generation"/>:
    /// its carried pairs (null with <paramref name="why"/>: refused, incomplete, or not read). Tick thread, before the
    /// batch is released (its maps go with it).</summary>
    internal void Captured(CharacterKey character, uint generation, CarriedMap? map, string why)
    {
        if (character.IsNone || character.IsAccountOnly) return;
        _captured[character] = (generation, map, why);
    }

    /// <summary>The captures-done staging of <paramref name="generation"/>: each captured character's carried values, read
    /// now from the same settled InstanceStore state the staging writes, become that character's snapshot in this
    /// generation. Tick thread, inside WorldStore.Stage before the bundles are serialized.</summary>
    internal void Stage(uint generation, Dictionary<string, JsonSerializerOptions> json)
    {
        foreach (var (character, (gen, map, why)) in _captured.ToArray())
        {
            if (gen != generation) continue;
            _captured.Remove(character);
            if (ServerCharacters.Enabled) continue;  // server-held characters keep their values here: nothing travels
            if (CarriedSync.Unsettled(character) is { } unsettled)
            {
                // its items' values are not this visit's yet (a save right after a join): the last good snapshot stays
                SavesRuntime.Log(LogLevel.Info, $"carried: character {character}: no snapshot at generation {generation}: {unsettled}");
                continue;
            }
            try { StageCharacter(generation, character, map, why, json); }
            catch (Exception e) when (e is FormatException or InvalidDataException or InvalidOperationException or JsonException or ArgumentException)
            {
                // one character never stops the world's save: its last good snapshot stays
                Degrade(character, $"generation {generation}: {e.Message}");
            }
        }
        foreach (var older in _captured.Where(c => c.Value.Generation < generation).Select(c => c.Key).ToArray()) _captured.Remove(older);
    }

    private void StageCharacter(uint generation, CharacterKey character, CarriedMap? map, string why, Dictionary<string, JsonSerializerOptions> json)
    {
        var r = RecordOf(character);
        if (r.Unreadable is not null) return;
        if (map is null)
        {
            Degrade(character, $"generation {generation}: no carried pairs ({why})");
            return;
        }
        var instances = owner.Instances;
        var entries = CarriedPairing.Export(map, entity => instances.CarriedValuesOf(entity, map.Pairs, json), out var refused);
        if (entries is null)
        {
            Degrade(character, $"generation {generation}: {refused}");
            return;
        }
        entries.Sort(CarriedEntry.Compare);
        var snapshot = r.Last is { } last && last.Holds(map.Witness, entries)
            ? last
            : r.Ledger.Next(character.Id, owner.WorldId ?? "", generation, map.Witness, entries);
        var bytes = CarriedCodec.Encode(snapshot);
        if (bytes.Length > CarriedCodec.MaxBytes)
        {
            Degrade(character, $"generation {generation}: its carried values are {bytes.Length} bytes, over {CarriedCodec.MaxBytes}, the largest " +
                               "message kiln.net carries: they stay on this world's items");
            return;
        }
        if (!ReferenceEquals(snapshot, r.Last))
        {
            r.Ledger.Take(snapshot);
            r.Last = snapshot;
        }
        r.Degraded = null;
        Write(character, r);
        if (!_pending.TryGetValue(generation, out var pending)) _pending[generation] = pending = [];
        pending[character] = snapshot;
        foreach (var old in _pending.Keys.OrderByDescending(g => g).Skip(4).ToArray()) _pending.Remove(old);
    }

    private void Degrade(CharacterKey character, string reason)
    {
        var r = RecordOf(character);
        if (r.Unreadable is null)
        {
            r.Degraded = reason;
            Write(character, r);
        }
        Failure = $"character {character}: {reason}";
        SavesRuntime.Log(LogLevel.Warn, $"carried: {Failure}; its last good snapshot stays, the next save tries again");
    }

    internal void Track(SaveWriter.StageJob job)
    {
        if (!_pending.ContainsKey(job.Gen)) return;
        _stages[job.Gen] = job;
        var before = job.Finished;
        job.Finished = success =>
        {
            before?.Invoke(success);
            _outcomes.Enqueue((job.Gen, success, job));
        };
        foreach (var older in _stages.Keys.OrderByDescending(x => x).Skip(4).ToArray()) _stages.Remove(older);
    }

    /// <summary>The writer's outcomes, on the tick thread: a staging that landed after its world write publishes now.</summary>
    internal void PollWrites()
    {
        while (_outcomes.TryDequeue(out var o))
        {
            if (o.Job.Epoch != owner.Session) continue;  // another world session's job: nothing of this world
            if (!_stages.TryGetValue(o.Generation, out var newest) || !ReferenceEquals(newest, o.Job)) continue;
            if (!o.Success)
            {
                _worldWritten.Remove(o.Generation);
                _pending.Remove(o.Generation);
                Failure = $"generation {o.Generation}: its carried records could not be written";
                SavesRuntime.Log(LogLevel.Warn, $"carried: {Failure}; the last published snapshots stay");
                continue;
            }
            if (_worldWritten.Remove(o.Generation)) Publish(o.Generation);
        }
    }

    /// <summary>The game wrote the world file of <paramref name="generation"/> (WorldStore.Commit). Its snapshots are
    /// published now when their staging is on disk, else when it lands (PollWrites); never when it failed.</summary>
    internal void Committed(uint generation)
    {
        PollWrites();
        if (!_pending.ContainsKey(generation)) return;
        if (_stages.TryGetValue(generation, out var stage) && Volatile.Read(ref stage.Written))
        {
            Publish(generation);
            return;
        }
        if (stage is null)
        {
            _pending.Remove(generation);
            Failure = $"generation {generation} was written without a tracked staging of its carried records";
            SavesRuntime.Log(LogLevel.Warn, $"carried: {Failure}; nothing of it is published");
            return;
        }
        _worldWritten.Add(generation);  // the staging lands later: PollWrites publishes it then
    }

    private void Publish(uint generation)
    {
        if (!_pending.Remove(generation, out var snapshots)) return;
        foreach (var older in _pending.Keys.Where(g => g < generation).ToArray()) _pending.Remove(older);
        _worldWritten.RemoveWhere(g => g <= generation);
        Failure = null;
        foreach (var (character, snapshot) in snapshots)
        {
            // a visit took a newer snapshot after this staging: the next save publishes that one
            if (RecordOf(character).Last?.Id != snapshot.Id) continue;
            _committed[character] = snapshot;
            Published?.Invoke(character, snapshot);
        }
    }

    /// <summary>The character's newest snapshot that is on disk with its world file (null: none this session).</summary>
    internal CarriedSnapshot? Committed(CharacterKey character) => _committed.GetValueOrDefault(character);

    // ------------------------------------------------------------------------------------------------ visits ----

    /// <summary>A visit took <paramref name="snapshot"/>: it is the character's last here, and the next save descends from it.
    /// It is on disk with the next save (in memory until then: a crash before it reads the player's copy again).</summary>
    internal void Took(CharacterKey character, CarriedSnapshot snapshot)
    {
        var r = RecordOf(character);
        if (r.Unreadable is not null) return;
        r.Ledger.Take(snapshot);
        r.Last = snapshot;
        Write(character, r);
    }

    /// <summary>Keeps an offer this world did not take, as it came, for inspection.</summary>
    internal void Park(CharacterKey character, string bytes, string reason, string source)
    {
        var r = RecordOf(character);
        if (r.Unreadable is not null) return;
        if (r.Parked.Any(p => p.Bytes == bytes)) return;  // kept already
        r.Parked.Add(new CarriedParked(reason, source, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), bytes));
        while (r.Parked.Count > MaxParked)
        {
            SavesRuntime.Log(LogLevel.Warn, $"carried: character {character}: the oldest kept offer goes ({r.Parked[0].Reason}), " +
                                            $"{MaxParked} are kept");
            r.Parked.RemoveAt(0);
        }
        Write(character, r);
    }

    /// <summary>Drops the kept offers of a character (an admin's discard); their count.</summary>
    internal int DiscardParked(CharacterKey character)
    {
        var r = RecordOf(character);
        var n = r.Parked.Count;
        if (n == 0 || r.Unreadable is not null) return 0;
        r.Parked.Clear();
        Write(character, r);
        return n;
    }
}
