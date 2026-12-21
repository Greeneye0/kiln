// SPDX-License-Identifier: MIT
// One world's record of each character's carried values (Persist.Carried): the ledger of the snapshots it made or took, its
// last snapshot, the offers it kept (their values as set-aside records of the character in InstanceStore, resolved only by
// the existing claim and discard: /instances, InstanceData.Claim/Discard; at most MaxParked unresolved per account, the next
// refused, none evicted), and whether this world changed the values after that snapshot (ChangedHere: a paid change that
// settled with the character away, or a save that could make no snapshot of newer values). Staged with the world's save, in
// the same generation as the character's instance records: kiln.items' captures-done staging hands over the carried pairs of
// each character it froze (PlayerStorageNative.StageBatch), and this store pairs them with the carried values of the same
// settled InstanceStore state (WorldStore.Stage). A snapshot is published (sent to the player's Kiln, CarriedSync.cs) only
// once BOTH its generation's staging is on disk and the game wrote that generation's world file, in either order. A failed or
// interrupted write, a refused capture or a snapshot over the wire budget keeps the last good copy and says why; the next
// save retries.
// Nothing here edits the game's saves. docs/kiln/services/saves.md "Carried values".
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Kiln;

/// <summary>An offer a world did not take, kept until an admin or a mod resolves it. Its values that read as this Kiln's format
/// are set-aside records of the character's own holder (<see cref="Records"/>: InstanceStore's parked records, which
/// <c>/instances</c> and InstanceData.Parked, Claim and Discard list, claim and discard); bytes that do not read as this
/// format are kept as they came (<see cref="Opaque"/>), for inspection only. <see cref="Hash"/>: the offer's bytes, one
/// unresolved copy each. <see cref="Snapshot"/>: the id of the snapshot it is (null: it did not read, or an older Kiln kept
/// it); only such an offer joins this world's line once it is resolved (<see cref="CarriedLedger.Settle"/>).</summary>
internal sealed record CarriedParked(string Id, string Hash, string Reason, string Source, long UnixMs, ulong Revision, byte[]? Opaque,
    IReadOnlyList<string> Records, string? Snapshot = null)
{
    public JsonObject Write()
    {
        var o = new JsonObject
        {
            ["id"] = Id, ["hash"] = Hash, ["reason"] = Reason, ["source"] = Source, ["unixMs"] = UnixMs, ["revision"] = Revision,
            ["records"] = new JsonArray(Records.Select(r => (JsonNode?)r).ToArray()),
        };
        if (Opaque is { } bytes)
        {
            // exactly as they came: as text when they are UTF-8, else base64 (never a lossy decode)
            if (CarriedStore.Utf8(bytes) is not null) o["bytes"] = CarriedStore.Utf8Text(bytes);
            else o["bytes64"] = Convert.ToBase64String(bytes);
        }
        if (Snapshot is { } snapshot) o["snapshot"] = snapshot;
        return o;
    }

    public static CarriedParked Read(JsonObject o, CharacterKey character, int position)
    {
        var bytes = o["bytes64"]?.GetValue<string>() is { } b64 ? Convert.FromBase64String(b64)
            : o["bytes"]?.GetValue<string>() is { } text ? Encoding.UTF8.GetBytes(text) : null;
        var hash = o["hash"]?.GetValue<string>();
        if (bytes is not null)
        {
            var actual = CarriedStore.HashOf(bytes);
            if (hash is not null && hash != actual) throw new FormatException("a kept offer's bytes do not match its hash");
            hash = actual;  // the original bytes-only records had no hash
        }
        else if (hash is null) throw new FormatException("a kept offer without its hash");
        if (o.ContainsKey("records") && o["records"] is not JsonArray) throw new FormatException("invalid kept record list");
        var records = (o["records"] as JsonArray ?? []).Select(r => r?.GetValue<string>() ?? throw new FormatException("a kept offer's record id is null")).ToList();
        if ((bytes is null) == (records.Count == 0) || (o["bytes"] is not null && o["bytes64"] is not null))
            throw new FormatException("a kept offer needs either bytes or records");
        var timestamp = o["unixMs"]?.GetValue<long>() ?? 0;
        _ = DateTimeOffset.FromUnixTimeMilliseconds(timestamp);  // safe to display in /instances
        // Older saves allowed several identical byte offers. The bytes alone cannot identify a discard.
        // Give each original position its own stable id, persisted by Write before any reordering.
        var id = o["id"]?.GetValue<string>();
        if (id is null || (bytes is not null && id.Length == 16 && hash.StartsWith(id, StringComparison.Ordinal)))
            id = CarriedStore.HashOf(Encoding.UTF8.GetBytes($"{character.Text}/{position}/{timestamp}/{hash}"))[..16];
        if (!InstanceCommand.LooksLikeRecordId(id)) throw new FormatException("invalid kept offer id");
        // without a readable id the offer is kept all the same, and joins nothing
        var snapshot = o["snapshot"] is JsonValue s && s.TryGetValue<string>(out var sid) && CarriedCodec.IsId(sid) ? sid : null;
        return new CarriedParked(id, hash, o["reason"]?.GetValue<string>() ?? "", o["source"]?.GetValue<string>() ?? "",
            timestamp, o["revision"]?.GetValue<ulong>() ?? 0, bytes, records, snapshot);
    }
}

/// <summary>Whether an offer was kept here (<see cref="CarriedStore.Park"/>): kept now or already, else why it was not.</summary>
internal readonly record struct CarriedKept(bool Kept, string Why, CarriedParked? Offer);

internal sealed class CarriedStore(WorldStore owner)
{
    internal const string Prefix = "carried-items/", Mod = "kiln-carried", Key = "record";
    internal const int Format = 1;

    /// <summary>Unresolved offers kept per account (its characters together). Offers come from players' machines, and so do
    /// the character ids under the account: the server authenticates only the account. Each offer is at most
    /// <see cref="CarriedCodec.MaxBytes"/> (kiln.net's largest message), so this keeps a client that sends a new offer at
    /// every join, under any character id, from growing this world's save without end. A full account keeps what it has:
    /// the next offer is refused and stays the player's (CarriedSync); nothing kept is ever dropped to make room. An admin or
    /// a mod resolves an offer with /instances or InstanceData.Claim and Discard. A storage bound, not a gameplay one: mods
    /// never see it, and a world that takes the player's copy keeps nothing.</summary>
    internal const int MaxParked = 4;

    internal static string Scope(CharacterKey c) => Prefix + c.Text;

    /// <summary>One character's record on this world.</summary>
    internal sealed class Record
    {
        public CarriedLedger Ledger = new();
        public CarriedSnapshot? Last;

        /// <summary>The item each place of <see cref="Last"/> was made of: its Kiln record (InstanceStore), set with
        /// <see cref="Last"/> by a snapshot made here or a copy taken here (the items its values went onto). Only these items
        /// still hold its values here, never another with the same value (InstanceStore.CarriedPast). Null: not known (a
        /// record of a build before this was kept), so no item counts as the snapshot's.</summary>
        public Dictionary<(CarriedPlace Place, uint Index), string>? Made;
        public readonly List<CarriedParked> Parked = [];

        /// <summary>The bytes of a record this Kiln could not read: kept as they are, never staged over, and no offer is
        /// taken for the character (a damaged ledger authorizes nothing).</summary>
        public string? Unreadable;

        /// <summary>Why this world's last save did not make a new snapshot for the character (its last good one stays).</summary>
        public string? Degraded;

        /// <summary>An offer was kept since the last staging (<see cref="ParkedUnstaged"/>), or in the staging of generation
        /// <see cref="ParkedIn"/> not published yet: nothing goes to the player's copy until the kept offer is on disk with
        /// its world file, so a replaced copy is always recoverable here.</summary>
        public bool ParkedUnstaged;
        public uint ParkedIn;

        public bool HoldsDelivery => ParkedUnstaged || ParkedIn != 0;

        /// <summary>Why this world's carried values of the character are past its last snapshot: a paid change settled or
        /// recovered while the character was not in game, or a staging wrote newer ones without a snapshot
        /// (<see cref="MovedOn"/>). The next copy the player brings is not taken over them (kept as a dispute). Cleared by
        /// the next snapshot, which holds the change.</summary>
        public string? ChangedHere;

        /// <summary>The generation whose earlier staging set <see cref="ChangedHere"/>, until kiln.log says so (0: nothing to
        /// say). The captures-done staging of the same save usually clears the mark.</summary>
        public uint ChangedIn;
    }

    private readonly Dictionary<CharacterKey, Record> _records = [];

    /// <summary>The carried pairs of the captures of the save being staged, by character: the map, or null with why.</summary>
    private readonly Dictionary<CharacterKey, (uint Generation, CarriedMap? Map, string Why)> _captured = [];

    private readonly Dictionary<uint, Dictionary<CharacterKey, (Guid Visit, CarriedSnapshot Snapshot)>> _pending = [];
    private readonly Dictionary<uint, (SaveWriter.StageJob Job, ulong Sequence)> _stages = [];
    private readonly ConcurrentQueue<(uint Generation, bool Success, SaveWriter.StageJob Job)> _outcomes = new();

    /// <summary>Generations whose world file the game wrote before their staging was on disk: published when it lands.</summary>
    private readonly HashSet<uint> _worldWritten = [];

    /// <summary>Called on the tick thread when a character's snapshot became publishable (both writes done).</summary>
    internal Action<CharacterKey, Guid, CarriedSnapshot>? Published;

    internal string? Failure { get; private set; }

    internal void Clear()
    {
        _records.Clear();
        _captured.Clear();
        _pending.Clear();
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
        if (owner.FindBundle(Scope(character)) is { } bundle)
        {
            // A legacy world has no bundle. A bundle without its record has lost the
            // lineage needed to admit an offer. Preserve all its original keys.
            var json = bundle.Keys.GetValueOrDefault(Key)?.Json;
            try
            {
                Read(json ?? throw new FormatException("missing carried record"), character, r);
                // The ledger does not say whether its last snapshot was made here. One taken from another world is what
                // that world knows as its last: this world's saves must not push it out.
                if (r.Last is { } last && !string.Equals(last.World, owner.WorldId, StringComparison.OrdinalIgnoreCase)) r.Ledger.Take(last);
            }
            catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException or ArgumentException)
            {
                r = new Record { Unreadable = json ?? "" };
                SavesRuntime.Log(LogLevel.Warn, $"carried: the record of character {character} is unreadable and kept as it is " +
                                                $"(no snapshot is made or taken for it here): {e.Message}");
            }
        }
        return _records[character] = r;
    }

    internal static void Read(string json, CharacterKey character, Record r)
    {
        if (JsonNode.Parse(json) is not JsonObject o) throw new FormatException("not a JSON object");
        if (o["format"]?.GetValue<int>() is not Format) throw new FormatException($"format {o["format"]?.ToJsonString() ?? "none"}");
        if (!Guid.TryParse(o["character"]?.GetValue<string>(), out var id) || id != character.Id)
            throw new FormatException("the record is for another character");
        r.Ledger = CarriedLedger.Read(o["ledger"] as JsonObject ?? throw new FormatException("no ledger"));
        if (o["snapshot"]?.GetValue<string>() is { } text)
        {
            r.Last = CarriedCodec.Decode(Encoding.UTF8.GetBytes(text), character.Id, out var why, out _)
                     ?? throw new FormatException("its last snapshot: " + why);
            if (r.Last.Id != r.Ledger.LastId || r.Last.Revision != r.Ledger.LastRevision ||
                !r.Last.Ancestry.SequenceEqual(r.Ledger.LastAncestry))
                throw new FormatException("its last snapshot is not the ledger's");
        }
        else if (r.Ledger.LastId is not null) throw new FormatException("its last snapshot is missing");
        if (o.ContainsKey("parked") && o["parked"] is not JsonArray) throw new FormatException("invalid parked offer list");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in o["parked"] as JsonArray ?? [])
        {
            var offer = CarriedParked.Read(p as JsonObject ?? throw new FormatException("a parked offer is not an object"), character, r.Parked.Count);
            if (!ids.Add(offer.Id)) throw new FormatException("duplicate kept offer id");
            r.Parked.Add(offer);
        }
        r.Degraded = o["degraded"]?.GetValue<string>();
        r.ChangedHere = o["changedHere"]?.GetValue<string>();
        r.Made = ReadMade(o["made"]);
    }

    // Damaged or not there: not known, so no item counts as the last snapshot's (a question), never an unreadable record.
    private static Dictionary<(CarriedPlace, uint), string>? ReadMade(JsonNode? node)
    {
        if (node is not JsonArray list) return null;
        var made = new Dictionary<(CarriedPlace, uint), string>();
        foreach (var item in list)
        {
            if (item is not JsonArray { Count: 3 } a || a[0] is not JsonValue place || a[1] is not JsonValue index || a[2] is not JsonValue record ||
                !place.TryGetValue<uint>(out var p) || !index.TryGetValue<uint>(out var i) || !record.TryGetValue<string>(out var id) ||
                id.Length == 0 || !made.TryAdd(((CarriedPlace)p, i), id))
                return null;
        }
        return made;
    }

    private static bool SameMade(Dictionary<(CarriedPlace, uint), string>? a, Dictionary<(CarriedPlace, uint), string> b) =>
        a is not null && a.Count == b.Count && b.All(kv => a.TryGetValue(kv.Key, out var id) && string.Equals(id, kv.Value, StringComparison.Ordinal));

    private void Write(CharacterKey character, Record r)
    {
        if (r.Unreadable is not null) return;  // never staged over
        var o = Node(character, r);
        owner.GetBundleRaw(Scope(character), Mod).Keys[Key] = new WorldStore.Slot { Json = o.ToJsonString() };
    }

    /// <summary>The record as <see cref="Write"/> keeps it and <see cref="Read"/> reads it.</summary>
    internal static string Text(CharacterKey character, Record r) => Node(character, r).ToJsonString();

    private static JsonObject Node(CharacterKey character, Record r)
    {
        var o = new JsonObject
        {
            ["format"] = Format,
            ["character"] = character.Id.ToString("D"),
            ["ledger"] = r.Ledger.Write(),
        };
        if (r.Last is { } last) o["snapshot"] = Utf8Text(CarriedCodec.Encode(last));
        if (r.Parked.Count > 0) o["parked"] = new JsonArray(r.Parked.Select(p => (JsonNode?)p.Write()).ToArray());
        if (r.Degraded is { } d) o["degraded"] = d;
        if (r.ChangedHere is { } changed) o["changedHere"] = changed;
        if (r.Made is { } made)
            o["made"] = new JsonArray(made.OrderBy(m => m.Key.Place).ThenBy(m => m.Key.Index)
                .Select(m => (JsonNode?)new JsonArray((uint)m.Key.Place, m.Key.Index, m.Value)).ToArray());
        return o;
    }

    /// <summary>A JSON string node of UTF-8 <paramref name="bytes"/> (a snapshot, a kept offer's text), written from them:
    /// the same text as a string node of their UTF-16 copy, without that copy. Escaping UTF-8 also needs no buffer of six
    /// characters per character, nor output room for three bytes per character, as UTF-16 did. For a 16 MiB snapshot that
    /// was about 33 MB at every write and 218 MB more at the first. The bytes are valid UTF-8 and unchanged while the node
    /// lives.</summary>
    internal static JsonNode Utf8Text(byte[] bytes) => JsonValue.Create(new Utf8Bytes(bytes), Utf8BytesInfo)!;

    private readonly record struct Utf8Bytes(byte[] Value);

    // Written only, the way BlobCatalog's converters write; the record is read as JSON text (Read).
    private sealed class Utf8BytesConverter : JsonConverter<Utf8Bytes>
    {
        public override Utf8Bytes Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, Utf8Bytes value, JsonSerializerOptions options) => writer.WriteStringValue(value.Value);
    }

    // The node keeps this type info and writes through it when it is written without options, as Text writes the record.
    private static readonly JsonTypeInfo<Utf8Bytes> Utf8BytesInfo = (JsonTypeInfo<Utf8Bytes>)new JsonSerializerOptions
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        Converters = { new Utf8BytesConverter() },
    }.GetTypeInfo(typeof(Utf8Bytes));

    // ------------------------------------------------------------------------------------------------ staging ----

    /// <summary>kiln.items froze <paramref name="character"/> in the captures-done batch of <paramref name="generation"/>:
    /// its carried pairs (null with <paramref name="why"/>: refused, incomplete, or not read). Tick thread, before the
    /// batch is released (its maps go with it).</summary>
    internal void Captured(CharacterKey character, uint generation, CarriedMap? map, string why)
    {
        if (character.IsNone || character.IsAccountOnly) return;
        _captured[character] = (generation, map, why);
    }

    /// <summary>A staging of <paramref name="generation"/>. The captures-done one: each captured character's carried values,
    /// read now from the same settled InstanceStore state the staging writes, become that character's snapshot in this
    /// generation. Every other one makes no snapshot, and can still be the generation's last: kiln.items' storage went off,
    /// the batch was refused, the disk was full or the process ended before the captures-done one. So each of them says
    /// itself which values it writes are past the character's last snapshot. Tick thread, inside WorldStore.Stage before the
    /// bundles are serialized.</summary>
    internal void Stage(uint generation, Dictionary<InstanceSlot, string> frozen, bool capturesDone)
    {
        if (!capturesDone)
        {
            foreach (var v in CarriedSync.DecidedVisits().ToArray()) MovedOn(v, frozen, generation, last: false);
            return;
        }
        // offers kept since the last staging are in this one: they are on disk once this generation is published
        foreach (var r in _records.Values)
            if (r.HoldsDelivery)
            {
                r.ParkedUnstaged = false;
                r.ParkedIn = generation;
            }
        var made = new HashSet<CharacterKey>();
        foreach (var (character, (gen, map, why)) in _captured.ToArray())
        {
            if (gen != generation) continue;
            _captured.Remove(character);
            if (ServerCharacters.Enabled) continue;  // server-held characters keep their values here: nothing travels
            if (CarriedSync.ForCapture(character, map) is not { } visit)
            {
                // its items' values are not this visit's yet (a save right after a join): the last good snapshot stays
                SavesRuntime.Log(LogLevel.Info, $"carried: character {character}: no snapshot at generation {generation}: no matching decided visit");
                continue;
            }
            try
            {
                if (StageCharacter(generation, character, map, why, visit, frozen)) made.Add(character);
            }
            catch (Exception e) when (e is FormatException or InvalidDataException or InvalidOperationException or JsonException or ArgumentException)
            {
                // one character never stops the world's save: its last good snapshot stays
                Degrade(character, $"generation {generation}: {e.Message}");
            }
        }
        foreach (var older in _captured.Where(c => c.Value.Generation < generation).Select(c => c.Key).ToArray()) _captured.Remove(older);
        // this staging writes the items of every visit, also of one it made no snapshot of, for whatever reason
        foreach (var v in CarriedSync.DecidedVisits().ToArray())
            if (!made.Contains(v.Key)) MovedOn(v, frozen, generation, last: true);
    }

    /// <summary>True: the character's last snapshot holds the values of this staging (a new one, or they are the same).</summary>
    private bool StageCharacter(uint generation, CharacterKey character, CarriedMap? map, string why, CarriedSync.Visit visit, Dictionary<InstanceSlot, string> frozen)
    {
        var r = RecordOf(character);
        if (r.Unreadable is not null) return false;
        if (map is null)
        {
            Degrade(character, $"generation {generation}: no carried pairs ({why})");
            return false;
        }
        if (!OffersIntact(character, r))
        {
            Failure = $"generation {generation}: a kept offer of character {character} and its records do not agree";
            SavesRuntime.Log(LogLevel.Warn, $"carried: {Failure}; nothing is published");
            return false;
        }
        var instances = owner.Instances;
        var entries = CarriedPairing.Export(map, entity => instances.CarriedValuesOf(entity, map, visit, frozen), out var refused);
        if (entries is null)
        {
            Degrade(character, $"generation {generation}: {refused}");
            return false;
        }
        entries.Sort(CarriedEntry.Compare);
        var snapshot = r.Last is { } last && !r.Ledger.Joins && last.Holds(map.Witness, entries)
            ? last
            : r.Ledger.Next(character.Id, owner.WorldId ?? "", generation, map.Witness, entries);
        var bytes = CarriedCodec.Encode(snapshot);
        if (bytes.Length > CarriedCodec.MaxBytes)
        {
            Degrade(character, $"generation {generation}: its carried values are {bytes.Length} bytes, over {CarriedCodec.MaxBytes}, " +
                               "the largest message kiln.net carries: they stay on this world's items");
            return false;
        }
        // the items it was made of, by place: only they hold its values here (also when the values are the last snapshot's)
        var placed = entries.Select(e => (e.Place, e.Index)).ToHashSet();
        var made = new Dictionary<(CarriedPlace, uint), string>();
        foreach (var p in map.Pairs)
            if (p.Entity != 0 && placed.Contains((p.Place, p.Index)) && instances.CarriedRecordOf(p.Entity) is { } record)
                made[(p.Place, p.Index)] = record;
        var changed = !ReferenceEquals(snapshot, r.Last);
        if (changed)
        {
            r.Ledger.Made(snapshot);
            r.Last = snapshot;
        }
        var moved = !SameMade(r.Made, made);
        r.Made = made;
        if (changed || moved || r.Degraded is not null || r.ChangedHere is not null)
        {
            r.Degraded = null;
            (r.ChangedHere, r.ChangedIn) = (null, 0);  // the new snapshot holds this world's own changes
            Write(character, r);
        }
        if (!_pending.TryGetValue(generation, out var pending)) _pending[generation] = pending = [];
        pending[character] = (visit.Token, snapshot);
        foreach (var old in _pending.Keys.OrderByDescending(g => g).Skip(4).ToArray()) _pending.Remove(old);
        return true;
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

    /// <summary>A staging writes the items of <paramref name="visit"/>'s character and makes no snapshot. When their carried
    /// values are not the last snapshot's any more, a copy that continues from that snapshot does not hold them: the record
    /// says so (<see cref="Record.ChangedHere"/>). With the same values nothing is marked, and such a copy is taken as before.
    /// kiln.log is told once no snapshot of this save can follow (<paramref name="last"/>, or the next save).</summary>
    private void MovedOn(CarriedSync.Visit visit, Dictionary<InstanceSlot, string> frozen, uint generation, bool last)
    {
        var r = RecordOf(visit.Key);
        if (r.Unreadable is not null) return;
        if (r.ChangedHere is null)
        {
            string? change;
            try
            {
                change = owner.Instances.CarriedSince(visit, r.Last, r.Made, frozen);
            }
            catch (Exception e) when (e is FormatException or InvalidDataException or InvalidOperationException or JsonException or ArgumentException)
            {
                change = $"they could not be compared with it ({e.Message})";  // never at the cost of the world's save
            }
            if (change is null) return;
            var why = visit.Join is null ? $": no carried pairs of the join ({visit.JoinWhy})" : "";
            r.ChangedHere = $"the save of generation {generation} could make no snapshot of them{why}; {change}";
            r.ChangedIn = generation;
            Write(visit.Key, r);
        }
        if (r.ChangedIn == 0 || (!last && r.ChangedIn == generation)) return;
        r.ChangedIn = 0;
        SavesRuntime.Log(LogLevel.Warn, $"carried: character {visit.Key}: {r.ChangedHere}: its values here are past its last snapshot until the next one");
    }

    // A replacement staging supersedes all evidence from a previous capture of this same revision.
    internal void BeginStage(uint generation)
    {
        _pending.Remove(generation);
        _stages.Remove(generation);
        _worldWritten.Remove(generation);
    }

    internal void Track(SaveWriter.StageJob job, ulong sequence)
    {
        if (!_pending.ContainsKey(job.Gen)) return;
        _stages[job.Gen] = (job, sequence);
        var before = job.Finished;
        job.Finished = success =>
        {
            before?.Invoke(success);
            _outcomes.Enqueue((job.Gen, success, job));
        };
        foreach (var older in _stages.Keys.Where(g => !_pending.ContainsKey(g)).ToArray()) BeginStage(older);
    }

    /// <summary>The writer's outcomes, on the tick thread: a staging that landed after its world write publishes now.</summary>
    internal void PollWrites()
    {
        while (_outcomes.TryDequeue(out var o))
        {
            if (o.Job.Epoch != owner.Session) continue;  // another world session's job: nothing of this world
            if (!_stages.TryGetValue(o.Generation, out var newest) || !ReferenceEquals(newest.Job, o.Job)) continue;
            if (!o.Success)
            {
                BeginStage(o.Generation);
                Failure = $"generation {o.Generation}: its carried records could not be written";
                SavesRuntime.Log(LogLevel.Warn, $"carried: {Failure}; the last published snapshots stay");
                continue;
            }
            if (_worldWritten.Remove(o.Generation)) Publish(o.Generation);
        }
    }

    /// <summary>The game wrote the world file of <paramref name="generation"/> (WorldStore.Commit). Its snapshots are
    /// published now when their staging is on disk, else when it lands (PollWrites); never when it failed.</summary>
    internal void Committed(uint generation, ulong? sequence)
    {
        PollWrites();
        if (!_pending.ContainsKey(generation)) return;
        if (!_stages.TryGetValue(generation, out var stage) || (sequence.HasValue && (sequence == 0 || sequence != stage.Sequence)))
        {
            BeginStage(generation);
            Failure = $"generation {generation} was written without a matching staging of its carried records";
            SavesRuntime.Log(LogLevel.Warn, $"carried: {Failure}; nothing of it is published");
            return;
        }
        if (Volatile.Read(ref stage.Job.Written))
        {
            Publish(generation);
            return;
        }
        _worldWritten.Add(generation);  // the staging lands later: PollWrites publishes it then
    }

    private void Publish(uint generation)
    {
        if (!_pending.Remove(generation, out var snapshots)) return;
        foreach (var older in _stages.Keys.Where(g => g <= generation).ToArray()) BeginStage(older);
        _worldWritten.RemoveWhere(g => g <= generation);
        Failure = null;
        foreach (var r in _records.Values)
            if (!r.ParkedUnstaged && r.ParkedIn != 0 && r.ParkedIn <= generation)
                r.ParkedIn = 0;  // its kept offers are on disk with this generation's world file
        foreach (var (character, (visit, snapshot)) in snapshots)
        {
            // a visit took a newer snapshot after this staging: the next save publishes that one
            if (RecordOf(character).Last?.Id != snapshot.Id) continue;
            Published?.Invoke(character, visit, snapshot);
        }
    }

    // ------------------------------------------------------------------------------------------------ visits ----

    /// <summary>A visit took <paramref name="snapshot"/>: it is the character's last here, and the next save descends from it.
    /// <paramref name="made"/>: the items its values went onto, by place. It is on disk with the next save (in memory until
    /// then: a crash before it reads the player's copy again).</summary>
    internal void Took(CharacterKey character, CarriedSnapshot snapshot, Dictionary<(CarriedPlace, uint), string> made)
    {
        var r = RecordOf(character);
        if (r.Unreadable is not null) return;
        r.Ledger.Take(snapshot);
        r.Last = snapshot;
        r.Made = made;
        Write(character, r);
    }

    /// <summary>This world changed <paramref name="character"/>'s carried values while it was not in game (a paid change):
    /// the next copy the player brings is kept as a dispute, not taken over them. Tick thread.</summary>
    internal void ChangedHere(CharacterKey character, string why)
    {
        // The paid journal also recovers server-held records. They have no personal lineage to advance.
        if (ServerCharacters.Enabled || character.IsNone || character.IsAccountOnly) return;
        var r = RecordOf(character);
        if (r.Unreadable is not null) return;
        (r.ChangedHere, r.ChangedIn) = (why, 0);
        Write(character, r);
        SavesRuntime.Log(LogLevel.Info, $"carried: character {character}: {why}: its values here are past its last snapshot until the next one");
    }

    /// <summary>Whether delivery to <paramref name="character"/>'s copy waits for a kept offer to be on disk.</summary>
    internal bool HoldsDelivery(CharacterKey character) => _records.TryGetValue(character, out var r) && r.HoldsDelivery;

    internal static string HashOf(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static string? Utf8(byte[] bytes)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    /// <summary>Keeps an offer this world did not take (all of it, or only <paramref name="entries"/> of it: values not
    /// attached), with why and from where. Values that read (<paramref name="entries"/>) become set-aside records of the
    /// character's holder, which nothing attaches by itself; bytes that do not read are kept as they came. The same bytes
    /// unresolved already: kept. Not kept, with why: over the account's bound or the holder's record cap (nothing kept is
    /// dropped for it), over the wire bound, or the character's record here is unreadable. A snapshot this world took or made
    /// itself (<paramref name="own"/>) holds nothing it lacks: one is kept for an admin while nothing else of the account
    /// waits, so any number of them leaves the room to offers this world never had. <paramref name="snapshot"/>: the id of an
    /// offer that reads. Tick thread.</summary>
    internal CarriedKept Park(CharacterKey character, byte[] bytes, IReadOnlyList<CarriedEntry>? entries, ulong revision, string reason, string source,
        bool partial = false, bool own = false, string? snapshot = null)
    {
        var r = RecordOf(character);
        if (r.Unreadable is not null) return new CarriedKept(false, "this world's record of the character is unreadable: nothing more is kept in it", null);
        if (bytes.Length > CarriedCodec.MaxBytes)
            return new CarriedKept(false, $"the offer is {bytes.Length} bytes, over the {CarriedCodec.MaxBytes} kiln.net carries at most: not kept here", null);
        // An empty removal can itself be disputed. Retain its exact bytes even though there is no item record.
        if (entries is { Count: 0 }) entries = null;
        // Two subsets of the same size can hold different keys. Preserve the earlier hash for a complete offer.
        var hash = HashOf(bytes);
        if (entries is not null)
        {
            hash += $"+{entries.Count}";
            if (partial)
                hash += "+" + HashOf(JsonSerializer.SerializeToUtf8Bytes(entries.Order(Comparer<CarriedEntry>.Create(CarriedEntry.Compare))
                    .Select(e => new { e.Place, e.Index, e.Mod, e.Key })));
        }
        if (r.Parked.FirstOrDefault(p => p.Hash == hash && Unresolved(character, p)) is { } already) return new CarriedKept(true, "kept already", already);
        var held = UnresolvedOf(character.Account);
        if (own && held > 0)
            return new CarriedKept(false, $"this world had it before, and {held} offer(s) of the account already wait", null);
        if (held >= MaxParked)
            return new CarriedKept(false, $"this world keeps {held} unresolved offer(s) of the account already, the most it keeps ({MaxParked}; resolve one " +
                                          "with /instances claim or discard): this one is not kept", null);
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var text = $"carried offer {id} from {source}, revision {revision}: {reason}";
        IReadOnlyList<string> records = [];
        if (entries is not null)
        {
            if (owner.Instances.ParkCarried(character, entries, text, out var refused) is not { } made) return new CarriedKept(false, refused, null);
            records = made;
        }
        var kept = new CarriedParked(id, hash, reason, source, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), revision, entries is null ? bytes : null, records,
            snapshot);
        r.Parked.Add(kept);
        r.ParkedUnstaged = true;
        Write(character, r);
        SavesRuntime.Log(LogLevel.Warn, $"carried: character {character}: {text} " +
                                        (entries is null ? $"({bytes.Length} bytes kept as they came)" : $"({entries.Count} value(s) in {records.Count} set-aside record(s))"));
        owner.Instances.NotifyKept(character, records);
        return new CarriedKept(true, "", kept);
    }

    /// <summary>Whether a kept offer still holds something: its bytes, or one of its records in the character's holder.</summary>
    internal bool Unresolved(CharacterKey character, CarriedParked p) =>
        p.Opaque is not null || p.Records.Any(id => owner.Instances.HasRecord(character, id));

    // Reuse the operator's character budget for first-time imports. Existing records, including old ones
    // above a subsequently reduced limit, stay usable.
    internal bool HasRoomForCharacter(CharacterKey character, int maximum) =>
        owner.FindBundle(Scope(character)) is not null ||
        owner.BundlesWithPrefix($"{Prefix}{character.Account:x16}.").Count() < maximum;

    // The index and the set-aside values live in separate bundles. A missing bundle is not a resolution.
    internal bool OffersIntact(CharacterKey character, Record record) =>
        record.Unreadable is null && owner.Instances.KeptIndexed(character, record.Parked);

    /// <summary>The unresolved offers of an account's characters on this world.</summary>
    internal int UnresolvedOf(ulong account)
    {
        var prefix = $"{Prefix}{account:x16}.";
        var characters = owner.BundlesWithPrefix(prefix).Select(b => CharacterKey.TryParse(b.Scope[Prefix.Length..], out var c) ? c : default)
            .Concat(_records.Keys.Where(c => c.Account == account)).Where(c => !c.IsNone).Distinct();
        return characters.Sum(c => RecordOf(c) is { Unreadable: null } r ? r.Parked.Count : MaxParked);
    }

    /// <summary>The kept offer <paramref name="id"/> and its character (null: none).</summary>
    internal (CharacterKey Character, CarriedParked Offer)? FindOffer(string id)
    {
        foreach (var b in owner.BundlesWithPrefix(Prefix))
            if (CharacterKey.TryParse(b.Scope[Prefix.Length..], out var c) && RecordOf(c).Parked.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) is { } p)
                return (c, p);
        return null;
    }

    /// <summary>Remove exactly the record explicitly resolved. Other missing records are still owed
    /// by the archive. A partial claim of one mod leaves the shared record indexed.</summary>
    internal void Resolved(CharacterKey character, CarriedParked offer, string record)
    {
        var r = RecordOf(character);
        if (r.Unreadable is not null || owner.Instances.HasRecord(character, record)) return;
        var index = r.Parked.IndexOf(offer);
        if (index < 0) return;
        var remaining = offer.Records.Where(id => !string.Equals(id, record, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (remaining.Length > 0)
        {
            r.Parked[index] = offer with { Records = remaining };
            Write(character, r);
            return;
        }
        r.Parked.RemoveAt(index);
        SavesRuntime.Log(LogLevel.Info, $"carried: character {character}: kept offer {offer.Id} is resolved (its records were claimed or discarded)");
        Settle(character, r, offer);
    }

    /// <summary>Nothing of <paramref name="offer"/> is kept any more. The ledger remembers that this world went on from it, in
    /// the same write as the offer's removal: a save has both or neither, and the next snapshot names it whenever one is
    /// made.</summary>
    private void Settle(CharacterKey character, Record r, CarriedParked offer)
    {
        var settled = offer.Snapshot is { } id && !r.Parked.Exists(p => p.Snapshot == id) ? id : null;
        if (settled is not null) r.Ledger.Settle(settled, offer.Revision);
        Write(character, r);
        if (settled is not null) CarriedSync.Settled(character, settled);
    }

    /// <summary>What the claim or discard of (a part of) <paramref name="offer"/> means in the world it came from, for the
    /// admin who did it.</summary>
    internal string EffectElsewhere(CharacterKey character, CarriedParked offer)
    {
        var r = RecordOf(character);
        // one copy can be kept twice: whole, and later the values of it that did not go on their items
        if (r.Parked.Find(p => p.Id == offer.Id || (p.Snapshot is not null && p.Snapshot == offer.Snapshot)) is { } open)
            return $"kept offer {open.Id} still has record(s) {string.Join(", ", open.Records)}: nothing changes in another world until each is claimed or discarded";
        if (offer.Snapshot is not { } id || !r.Ledger.Settled(id))
            return $"kept offer {offer.Id} is gone here only: its copy did not read or an older Kiln kept it, so nothing changes in another world";
        return $"kept offer {offer.Id} is settled: from the next save on, the player takes this world's values along, and a world whose last values are the " +
               "offered ones replaces them with these. A world that was played on since keeps its own and shows a new offer";
    }

    /// <summary>The kept offer of a record of <paramref name="character"/>'s holder (null: the record is not one).</summary>
    internal CarriedParked? OfferOfRecord(CharacterKey character, string record) =>
        RecordOf(character).Parked.FirstOrDefault(p => p.Records.Contains(record, StringComparer.OrdinalIgnoreCase));

    /// <summary>Drops one kept offer of bytes that did not read, or of a copy without values (<see cref="CarriedParked.Opaque"/>):
    /// an admin's discard of exactly that offer, logged with who and why. An offer with records is discarded record by record
    /// (its values are InstanceStore's set-aside records). False: no such offer, or it holds records.</summary>
    internal bool DiscardOpaque(CharacterKey character, string id, string by)
    {
        var r = RecordOf(character);
        if (r.Unreadable is not null || r.Parked.FirstOrDefault(p => p.Id == id) is not { Opaque: { } bytes } p || p.Records.Count > 0) return false;
        r.Parked.Remove(p);
        SavesRuntime.Log(LogLevel.Warn, $"carried: character {character}: kept offer {id} ({bytes.Length} bytes, {p.Reason}) discarded by {by}");
        Settle(character, r, p);
        return true;
    }

    /// <summary>What the admin command shows of the kept offers (<paramref name="character"/>: one character's).</summary>
    internal IReadOnlyList<string> Listing(CharacterKey? character)
    {
        var lines = new List<string>();
        foreach (var b in owner.BundlesWithPrefix(Prefix).OrderBy(b => b.Scope, StringComparer.Ordinal))
        {
            if (!CharacterKey.TryParse(b.Scope[Prefix.Length..], out var c) || (character is { } only && only != c)) continue;
            var r = RecordOf(c);
            if (r.Unreadable is not null) lines.Add($"  character {c}: its carried record is unreadable and kept as it is");
            foreach (var p in r.Parked.Where(p => Unresolved(c, p)))
                lines.Add($"  kept offer {p.Id} of character {c} from {p.Source}, revision {p.Revision}, " +
                          DateTimeOffset.FromUnixTimeMilliseconds(p.UnixMs).ToString("yyyy-MM-dd HH:mm") + " UTC: " + p.Reason + "; " +
                          (p.Opaque is { } o ? $"{(p.Snapshot is null ? $"{o.Length} bytes that do not read as carried values" : "a copy without any values")} (discard {p.Id})"
                              : $"records {string.Join(", ", p.Records.Where(id => owner.Instances.HasRecord(c, id)))} (claim or discard each)"));
        }
        if (lines.Count > 0)
            lines.Insert(0, "carried offers kept here (claim: the offered values win, discard: this world's win; both count in the world the offer came from too):");
        return lines;
    }
}
