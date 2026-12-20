// SPDX-License-Identifier: MIT
// Item data between worlds (Persist.Carried), the parts that need no game, disk or network: the snapshot a world makes of
// a character's carried values at a save, its codec, the ledger and reducer that decide what an arriving snapshot does on
// this world, and the pairing of snapshot entries with the item entities kiln.items saw saved (capture) or rebuilt (join)
// through its carried pairs (CarriedNative.cs, native/services/items/carried_map.h). The world's record of them and its
// staging with the save are CarriedStore.cs, the delivery to the player's Kiln (channel kiln:carried-items and the
// companion file next to the character) CarriedSync.cs and CarriedCompanion.cs. docs/kiln/services/saves.md "Carried values".
using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>Where a saved item record sits in the character's save (kiln.items' KIS_PLACE_*).</summary>
internal enum CarriedPlace : uint
{
    /// <summary>Owned equipment: the index is the worn ordinal, 0 to 15.</summary>
    Worn = 1,

    /// <summary>The main inventory pages: the index is the position in that range.</summary>
    Main = 2,

    /// <summary>The extra (backpack) pages: the index is the position in that range.</summary>
    Extra = 3,
}

/// <summary>One carried value of one saved item: the record's place, the item id and record hash kiln.items read there, and
/// the value's JSON. The place and the hash bind the value to that saved record, never to a name or a look-alike.</summary>
internal sealed record CarriedEntry(CarriedPlace Place, uint Index, uint Item, ulong Record, string Mod, string Key, string Json)
{
    internal static int Compare(CarriedEntry a, CarriedEntry b)
    {
        var c = a.Place.CompareTo(b.Place);
        if (c == 0) c = a.Index.CompareTo(b.Index);
        if (c == 0) c = string.CompareOrdinal(a.Mod, b.Mod);
        if (c == 0) c = string.CompareOrdinal(a.Key, b.Key);
        return c;
    }

    public override string ToString() => $"{CarriedCodec.PlaceName(Place)} {Index} item {Item}: {Mod}:{Key}";
}

/// <summary>A complete snapshot of one character's carried values, made by the world the character was saved on. Its id is
/// the SHA-256 of its canonical form: equal snapshots, equal ids. <see cref="Ancestry"/> names the snapshots it descends
/// from, so a world can tell a descendant from a rollback across several hops (A, B, C, back to A).</summary>
internal sealed class CarriedSnapshot
{
    public const int Schema = 1;

    public CarriedSnapshot(Guid character, string world, ulong generation, ulong revision, IEnumerable<string> ancestry, ulong witness,
        IEnumerable<CarriedEntry> entries)
    {
        Character = character;
        World = world;
        Generation = generation;
        Revision = revision;
        Ancestry = ancestry.Take(CarriedCodec.MaxAncestry).ToArray();
        Witness = witness;
        var sorted = entries.ToList();
        sorted.Sort(CarriedEntry.Compare);
        Entries = sorted;
        (Id, Wire) = CarriedCodec.Freeze(this);
    }

    /// <summary>The character's id (the game's character GUID).</summary>
    public Guid Character { get; }

    /// <summary>The world that made it, and that world's save generation.</summary>
    public string World { get; }

    public ulong Generation { get; }

    /// <summary>One more than the snapshot it descends from (1: the first, and the one after the last number there is).</summary>
    public ulong Revision { get; }

    /// <summary>The ids of the snapshots it descends from, the most important first (<see cref="CarriedLedger.Next"/>): a
    /// world that names fewer in its own next snapshot keeps the first ones.</summary>
    public IReadOnlyList<string> Ancestry { get; }

    /// <summary>The inventory witness of the character record the world captured (kiln.items' W): a join of that same record
    /// reads the same value.</summary>
    public ulong Witness { get; }

    /// <summary>Sorted by place, index, mod and key. Empty: the character carries nothing (an explicit removal).</summary>
    public IReadOnlyList<CarriedEntry> Entries { get; }

    public string Id { get; }

    internal byte[] Wire { get; }

    /// <summary>True when <paramref name="witness"/> and <paramref name="entries"/> (sorted) are this snapshot's: a save
    /// that changed nothing carried makes no new revision.</summary>
    public bool Holds(ulong witness, IReadOnlyList<CarriedEntry> entries) =>
        Witness == witness && Entries.Count == entries.Count && Entries.SequenceEqual(entries);

    public override string ToString() =>
        $"snapshot {Id[..12]} of character {Character} revision {Revision} from {World} generation {Generation}: {Entries.Count} value(s)";
}

/// <summary>The snapshot's wire and file form: canonical JSON, read with budgets (the bytes come from a player's machine).</summary>
internal static class CarriedCodec
{
    /// <summary>The largest snapshot read or written: kiln.net's largest message (the ceiling of its maxMessageBytes setting),
    /// the only way a snapshot reaches another world. The byte budget also bounds how many values a snapshot can hold.</summary>
    public const int MaxBytes = 16 * 1024 * 1024;

    /// <summary>The most ancestors a snapshot is read with. This Kiln names far fewer (<see cref="CarriedLedger.MaxNamed"/>):
    /// a later one may name more, and the worlds of this version still take its snapshots.</summary>
    public const int MaxAncestry = 4096;

    public const int MaxName = 200;
    // The converter reads one list shared by main and backpack, plus 16 worn optionals.
    private const int Worn = 16, Listed = (int)StorageNative.CarriedMaxPairs - Worn;

    /// <summary>A value may nest as deep as the store lets it (System.Text.Json's 64), under the snapshot's own 4 levels.</summary>
    public const int MaxDepth = 64 + 8;

    internal static string PlaceName(CarriedPlace p) => p switch
    {
        CarriedPlace.Worn => "worn",
        CarriedPlace.Main => "main",
        CarriedPlace.Extra => "extra",
        _ => "?",
    };

    private static CarriedPlace? PlaceOf(string? name) => name switch
    {
        "worn" => CarriedPlace.Worn,
        "main" => CarriedPlace.Main,
        "extra" => CarriedPlace.Extra,
        _ => null,
    };

    private static string Hex(ulong v) => v.ToString("x16", CultureInfo.InvariantCulture);

    // The canonical body, in the order and forms of the JsonObject tree this codec wrote before (through
    // af6189c386), without building that tree. Each value is still parsed with the default options (depth 64) and
    // written from its parsed element, so its text becomes canonical as before. A disposed JsonDocument returns its
    // buffers to the pool, where JsonNode.Parse kept a new copy of every value until the snapshot was written.
    private static void WriteBody(Utf8JsonWriter writer, CarriedSnapshot s)
    {
        var parsed = 0;
        var parsing = false;
        try
        {
            writer.WriteStartObject();
            writer.WriteNumber("schema", CarriedSnapshot.Schema);
            writer.WriteString("character", s.Character.ToString("D"));
            // The tree dereferenced each top-level value, so a null world failed rather than writing null.
            writer.WriteString("world", s.World ?? throw new NullReferenceException());
            writer.WriteNumber("generation", s.Generation);
            writer.WriteNumber("revision", s.Revision);
            writer.WriteStartArray("ancestry");
            foreach (var a in s.Ancestry) writer.WriteStringValue(a);
            writer.WriteEndArray();
            writer.WriteString("witness", Hex(s.Witness));
            writer.WriteStartArray("entries");
            foreach (var e in s.Entries)
            {
                parsing = true;
                using var value = JsonDocument.Parse(e.Json);
                parsing = false;
                parsed++;
                writer.WriteStartObject();
                writer.WriteString("place", PlaceName(e.Place));
                writer.WriteNumber("index", e.Index);
                writer.WriteNumber("item", e.Item);
                writer.WriteString("record", Hex(e.Record));
                writer.WriteString("mod", e.Mod);
                writer.WriteString("key", e.Key);
                writer.WritePropertyName("value");
                value.RootElement.WriteTo(writer);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        catch when (!parsing)
        {
            // The tree parsed every value before writing anything. A later value that does not parse
            // still reports its own error ahead of a world, name or value that cannot be written.
            for (var i = parsed; i < s.Entries.Count; i++) JsonDocument.Parse(s.Entries[i].Json).Dispose();
            throw;
        }
    }

    // Room for the whole canonical form, so the buffer is not regrown and copied while it fills. Canonical values are
    // ASCII (the writer escapes every other character), so their length is their size. Names may need escapes of six
    // bytes per character. A value in another form can only make the buffer grow, as it always did.
    private static int Room(CarriedSnapshot s)
    {
        long room = 512 + 6L * (s.World?.Length ?? 0) + 67L * s.Ancestry.Count;
        foreach (var e in s.Entries) room += 128 + 6L * ((e.Mod?.Length ?? 0) + (e.Key?.Length ?? 0)) + (e.Json?.Length ?? 0);
        return (int)Math.Min(room, Array.MaxLength);
    }

    // Hash the canonical body including its closing brace, then append the id in the same writer.
    // Keep these immutable bytes through staging, publication and retries. Encoding again reparses every value.
    internal static (string Id, byte[] Wire) Freeze(CarriedSnapshot s)
    {
        var buffer = new ArrayBufferWriter<byte>(Room(s));
        using var writer = new Utf8JsonWriter(buffer);
        WriteBody(writer, s);
        writer.Flush();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(buffer.WrittenSpan);
        hash.AppendData("}"u8);
        var id = Convert.ToHexStringLower(hash.GetHashAndReset());
        writer.WriteString("id", id);
        writer.WriteEndObject();
        writer.Flush();
        return (id, buffer.WrittenSpan.ToArray());
    }

    public static byte[] Encode(CarriedSnapshot s) => s.Wire;

    // Only for coalescing two updates of one visit before the writer takes them. Body writes revision
    // before the first collection. Never walk the entries here or use the hint to accept a snapshot.
    internal static ulong RevisionHint(ReadOnlySpan<byte> bytes)
    {
        var reader = new Utf8JsonReader(bytes);
        try
        {
            if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var revision = reader.ValueTextEquals("revision"u8);
                    if (!reader.Read() || reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) break;
                    if (revision && reader.TokenType == JsonTokenType.Number && reader.TryGetUInt64(out var value)) return value;
                }
        }
        catch (JsonException) { }  // no usable header
        return 0;
    }

    // Also only for coalescing: whether the snapshot's ancestry names id. Body writes ancestry as its first collection,
    // so this reads the header and that list only. After the last revision number the count starts again
    // (CarriedLedger.Next): the history says which of two updates is newer, the numbers only when it names neither.
    internal static bool NamesAncestor(ReadOnlySpan<byte> bytes, string id)
    {
        var reader = new Utf8JsonReader(bytes);
        try
        {
            if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var ancestry = reader.ValueTextEquals("ancestry"u8);
                    if (!reader.Read()) break;
                    if (!ancestry)
                    {
                        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) break;
                        continue;
                    }
                    if (reader.TokenType != JsonTokenType.StartArray) break;
                    while (reader.Read() && reader.TokenType == JsonTokenType.String)
                        if (reader.ValueTextEquals(id)) return true;
                    break;
                }
        }
        catch (JsonException) { }  // no usable header
        return false;
    }

    // A different schema can exceed this reader's depth. After a parse failure
    // inspect only the version, without building the body or accepting any values. Skip walks
    // iteratively and cannot descend more levels than the already bounded input has bytes.
    private static bool OtherSchema(ReadOnlySpan<byte> bytes)
    {
        // Some file writers prepend a UTF-8 BOM. Recognize their version for preservation
        // only. The normal decoder still requires a snapshot without a preamble.
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = bytes.Length });
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var schema = reader.ValueTextEquals("schema"u8);
                if (!reader.Read()) break;
                if (schema) return reader.TokenType != JsonTokenType.Number ||
                    !reader.TryGetInt32(out var version) || version != CarriedSnapshot.Schema;
                reader.Skip();
            }
        }
        catch (JsonException) { }  // unreadable, with no evidence of a different schema
        return false;
    }

    /// <summary>Reads a snapshot. Null with <paramref name="why"/> when the bytes are not one: over a budget, damaged (the id
    /// does not match the contents), unsorted or of another character. <paramref name="unknown"/>: another schema, kept
    /// as it is by the caller, never rewritten.</summary>
    public static CarriedSnapshot? Decode(ReadOnlySpan<byte> bytes, Guid character, out string why, out bool unknown)
    {
        if (bytes.Length <= MaxBytes) return Decode(bytes.ToArray(), character, out why, out unknown);
        unknown = false;
        return Fail($"{bytes.Length} bytes, over {MaxBytes}", out why);
    }

    /// <inheritdoc cref="Decode(ReadOnlySpan{byte}, Guid, out string, out bool)"/>
    public static CarriedSnapshot? Decode(byte[] bytes, Guid character, out string why, out bool unknown)
    {
        unknown = false;
        why = "";
        bytes ??= [];  // a null array reached the span overload as an empty input
        if (bytes.Length > MaxBytes) return Fail($"{bytes.Length} bytes, over {MaxBytes}", out why);
        // The same parser and limits as JsonNode.Parse, over the caller's array instead of a copy of it.
        // The nodes read through the document, so every read below stays inside its lifetime.
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes.AsMemory(), new JsonDocumentOptions { MaxDepth = MaxDepth });
        }
        catch (JsonException e)
        {
            unknown = OtherSchema(bytes);
            return Fail(unknown ? "an unrecognized schema" : $"not JSON ({e.Message})", out why);
        }
        using (document)
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? Read(JsonObject.Create(document.RootElement)!, character, out why, out unknown)
                : Fail("not a JSON object", out why);
    }

    private static CarriedSnapshot? Read(JsonObject o, Guid character, out string why, out bool unknown)
    {
        unknown = false;
        why = "";
        try
        {
            if (o["schema"] is not JsonValue version || !version.TryGetValue<int>(out var schema))
            {
                unknown = true;
                return Fail("an unrecognized schema", out why);
            }
            if (schema != CarriedSnapshot.Schema)
            {
                unknown = true;
                return Fail($"schema {schema}, this Kiln reads {CarriedSnapshot.Schema}", out why);
            }
            if (!Guid.TryParse(o["character"]?.GetValue<string>(), out var ch)) return Fail("no character", out why);
            if (ch != character) return Fail($"a snapshot of character {ch}, not {character}", out why);
            var world = Name(o["world"], "world");
            var generation = o["generation"]?.GetValue<ulong>() ?? throw new FormatException("no generation");
            var revision = o["revision"]?.GetValue<ulong>() ?? throw new FormatException("no revision");
            if (revision == 0) return Fail("revision 0", out why);
            if (revision == ulong.MaxValue) return Fail("no representable next revision", out why);
            var ancestry = (o["ancestry"] as JsonArray ?? throw new FormatException("no ancestry"))
                .Select(a => Id(a?.GetValue<string>())).ToList();
            if (ancestry.Count > MaxAncestry) return Fail($"{ancestry.Count} ancestors, over {MaxAncestry}", out why);
            if (ancestry.Distinct(StringComparer.Ordinal).Count() != ancestry.Count) return Fail("an ancestor twice", out why);
            var witness = Word(o["witness"], "witness");
            var list = o["entries"] as JsonArray ?? throw new FormatException("no entries");
            var entries = new List<CarriedEntry>(list.Count);
            uint main = 0, extra = 0;
            foreach (var n in list)
            {
                if (n is not JsonObject e) throw new FormatException("an entry is not an object");
                var place = PlaceOf(e["place"]?.GetValue<string>()) ?? throw new FormatException("an entry has no known place");
                var index = e["index"]?.GetValue<uint>() ?? throw new FormatException("an entry has no index");
                if (index >= (place == CarriedPlace.Worn ? Worn : Listed)) throw new FormatException($"index {index} is out of range");
                if (place == CarriedPlace.Main) main = Math.Max(main, index + 1);
                if (place == CarriedPlace.Extra) extra = Math.Max(extra, index + 1);
                if (main + extra > Listed) throw new FormatException("main and backpack positions exceed the character list");
                var item = e["item"]?.GetValue<uint>() ?? throw new FormatException("an entry has no item");
                var mod = Name(e["mod"], "mod");
                if (mod.Contains(':')) throw new FormatException($"owner {mod} is Kiln's own: it never travels");
                if (!CharacterSync.ValidModId(mod)) throw new FormatException("invalid mod id");
                var key = Name(e["key"], "key");
                var value = e["value"] ?? throw new FormatException($"{mod}:{key} has no value");
                var json = value.ToJsonString();  // parsed already, so within MaxDepth
                if (Encoding.UTF8.GetByteCount(json) > InstanceStore.MaxValueBytes)
                    throw new FormatException($"{mod}:{key} is over {InstanceStore.MaxValueBytes} bytes");
                var entry = new CarriedEntry(place, index, item, Word(e["record"], "record"), mod, key, json);
                if (entries.Count > 0 && CarriedEntry.Compare(entries[^1], entry) >= 0)
                    throw new FormatException($"the values are not sorted, or {entry} is there twice");
                if (entries.Count > 0 && entries[^1] is var previous && previous.Place == place && previous.Index == index &&
                    (previous.Item != item || previous.Record != entry.Record))
                    throw new FormatException("inconsistent item records at one place");
                entries.Add(entry);
            }
            var s = new CarriedSnapshot(ch, world, generation, revision, ancestry, witness, entries);
            // The world's record stores this canonical form and reads it back through this same codec.
            // Escaping UTF-8 text can make it larger than the incoming bytes.
            if (s.Wire.Length > MaxBytes) return Fail($"canonical snapshot is {s.Wire.Length} bytes, over {MaxBytes}", out why);
            var stated = o["id"]?.GetValue<string>();
            if (!string.Equals(stated, s.Id, StringComparison.Ordinal)) return Fail("damaged: its id does not match its contents", out why);
            return s;
        }
        catch (Exception e) when (e is FormatException or InvalidOperationException or JsonException or OverflowException or ArgumentException)
        {
            return Fail(e.Message, out why);
        }
    }

    private static CarriedSnapshot? Fail(string text, out string why)
    {
        why = text;
        return null;
    }

    private static string Name(JsonNode? n, string what)
    {
        var s = n?.GetValue<string>() ?? throw new FormatException($"no {what}");
        if (s.Length == 0 || s.Length > MaxName) throw new FormatException($"{what} is empty or over {MaxName} characters");
        return s;
    }

    private static string Id(string? s) => IsId(s) ? s! : throw new FormatException("an ancestor is not a snapshot id");

    internal static bool IsId(string? s) => s is { Length: 64 } && s.All(char.IsAsciiHexDigitLower);

    private static ulong Word(JsonNode? n, string what)
    {
        var s = n?.GetValue<string>() ?? throw new FormatException($"no {what}");
        return s.Length == 16 && ulong.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v)
            ? v : throw new FormatException($"{what} is not 16 hex digits");
    }
}

/// <summary>What an arriving snapshot does on this world.</summary>
internal enum CarriedVerdict
{
    /// <summary>No snapshot came: nothing changes. A missing snapshot is never an empty one.</summary>
    Missing,

    /// <summary>The snapshot this world has already: nothing to do.</summary>
    Same,

    /// <summary>Taken: a first visit, or a descendant of the last snapshot this world took or made.</summary>
    Accept,

    /// <summary>An older snapshot than this world's last: never a rollback. Kept for inspection.</summary>
    Stale,

    /// <summary>Not certain: the same revision with other contents, lost ancestry, or a character save that is not the one
    /// the snapshot was made with. Kept for inspection, nothing attached.</summary>
    Parked,

    /// <summary>Not this character's, or not readable.</summary>
    Refused,
}

internal readonly record struct CarriedDecision(CarriedVerdict Verdict, string Reason)
{
    public bool Takes => Verdict == CarriedVerdict.Accept;
}

/// <summary>One world's memory of one character's snapshots: the last one it took or made (and that one's ancestry, for the
/// next), and the ids it knew before, so a returning older copy is recognised as a rollback.</summary>
internal sealed class CarriedLedger
{
    public const int MaxKnown = 64;

    /// <summary>How many ancestors the next snapshot names: first <see cref="MaxTaken"/> of the snapshot this world took last
    /// and that one's ancestors, then the last <see cref="MaxBegan"/> own snapshots a visit here began with, then the last
    /// <see cref="MaxMade"/> made here.</summary>
    public const int MaxNamed = MaxTaken + MaxBegan + MaxMade, MaxTaken = 160, MaxBegan = 64, MaxMade = 32;

    // What the next snapshot descends from. The game saves about every 30 s and nearly every save of an inventory in play is
    // a new snapshot, so one list of the latest saves forgets the world the character came from within minutes. Another
    // world's last is a copy that a visit began with. Each move between worlds puts one id in front, and no number of saves
    // or visits here moves the first MaxTaken down. A world that took a copy and changed nothing has an own snapshot of this
    // world as its last: those a visit here began with come next. The saves in between matter only to this world restored
    // from a backup: the latest are enough.
    private IReadOnlyList<string> _taken = [];
    private readonly List<string> _began = [], _made = [];

    // Kept offers that were claimed or discarded, newest first. What this world has came after them, by that decision.
    private readonly List<(string Id, ulong Revision)> _settled = [];

    /// <summary>The most settled offers the ledger remembers. One forgotten is a dispute again when it comes back.</summary>
    public const int MaxSettled = 64;

    public string? LastId { get; private set; }

    public ulong LastRevision { get; private set; }

    public IReadOnlyList<string> LastAncestry { get; private set; } = [];

    /// <summary>Ids this world took or made before the last, newest first (at most <see cref="MaxKnown"/>).</summary>
    public List<string> Known { get; } = [];

    /// <summary>Whether this world took or made the snapshot itself: the values here are that one's or later.</summary>
    public bool Had(string id) => id == LastId || Known.Contains(id);

    /// <summary>Whether an offer of this snapshot was kept here and every value of it claimed or discarded since
    /// (<see cref="Settle"/>).</summary>
    public bool Settled(string id) => _settled.Exists(s => s.Id == id);

    /// <summary>Whether the last snapshot does not name a settled offer yet: the next save makes a new one, also of the same
    /// values.</summary>
    public bool Joins => Joining.Any();

    private IEnumerable<(string Id, ulong Revision)> Joining => _settled.Where(s => s.Id != LastId && !LastAncestry.Contains(s.Id));

    /// <summary>The kept offer of snapshot <paramref name="id"/> is claimed or discarded: this world's next snapshot descends
    /// from it too, so the world that has it as its last takes that one.</summary>
    public void Settle(string id, ulong revision)
    {
        if (revision >= ulong.MaxValue - 1) revision = 0;  // no number comes after it (Next): its id is what counts
        _settled.RemoveAll(s => s.Id == id);
        _settled.Insert(0, (id, revision));
        if (_settled.Count > MaxSettled) _settled.RemoveRange(MaxSettled, _settled.Count - MaxSettled);
    }

    /// <summary>Records <paramref name="s"/>, taken from a visit, as this world's last.</summary>
    public void Take(CarriedSnapshot s)
    {
        Last(s);
        _taken = [s.Id, .. s.Ancestry];
        _began.Clear();
        _made.Clear();
    }

    /// <summary>Records <paramref name="s"/>, made at a save of this world and staged (<see cref="Next"/>), as its last.</summary>
    public void Made(CarriedSnapshot s)
    {
        _taken = [.. Joining.Select(j => j.Id).Where(s.Ancestry.Contains), .. _taken];
        Last(s);
        Front(_made, s.Id, MaxMade);
    }

    /// <summary>A visit began with a snapshot this world <see cref="Had"/>, or with the values of its last: the character may
    /// have been where that one is the last now, so the next snapshots name it.</summary>
    public void Began(string id) => Front(_began, id, MaxBegan);

    private static void Front(List<string> ids, string id, int most)
    {
        ids.Remove(id);
        ids.Insert(0, id);
        if (ids.Count > most) ids.RemoveRange(most, ids.Count - most);
    }

    private void Last(CarriedSnapshot s)
    {
        if (LastId is { } last && last != s.Id)
        {
            Known.Remove(last);
            Known.Insert(0, last);
            if (Known.Count > MaxKnown) Known.RemoveRange(MaxKnown, Known.Count - MaxKnown);
        }
        Known.Remove(s.Id);
        LastId = s.Id;
        LastRevision = s.Revision;
        LastAncestry = s.Ancestry;
    }

    /// <summary>The snapshot of this world's next save: one revision on from the last and every offer settled since, descending
    /// from them.</summary>
    public CarriedSnapshot Next(Guid character, string world, ulong generation, ulong witness, IEnumerable<CarriedEntry> entries)
    {
        // A copy comes from the player's machine, and any server they joined wrote it: its revision can be the last there is
        // (Decode refuses one without a next). The numbers start again then. What is newer is said by the ancestry (Decide).
        if (LastRevision >= ulong.MaxValue - 1)
        {
            var again = Clone();
            again.LastRevision = 0;
            return again.Next(character, world, generation, witness, entries);
        }
        // This world's saves come last: after a restart all of these are _taken, and what is cut there must be the oldest saves,
        // not the visits. No id twice: Decode refuses that.
        var made = _made.Except(_began).ToList();
        var joining = Joining.ToList();
        var taken = joining.Select(j => j.Id).Concat(_taken).ToList();
        var ancestry = taken.Take(MaxTaken).Concat(_began).Concat(taken.Skip(MaxTaken)).Except(made).Take(MaxNamed - made.Count).Concat(made);
        return new CarriedSnapshot(character, world, generation, joining.Select(j => j.Revision).Append(LastRevision).Max() + 1, ancestry, witness, entries);
    }

    /// <summary>A copy, so a staging can advance it while the world's in-memory ledger stays as it was.</summary>
    public CarriedLedger Clone()
    {
        var c = new CarriedLedger { LastId = LastId, LastRevision = LastRevision, LastAncestry = LastAncestry.ToArray(), _taken = _taken };
        c.Known.AddRange(Known);
        c._began.AddRange(_began);
        c._made.AddRange(_made);
        c._settled.AddRange(_settled);
        return c;
    }

    /// <summary>The ledger as the world's carried record keeps it.</summary>
    public JsonObject Write()
    {
        var o = new JsonObject
        {
            ["last"] = LastId,
            ["revision"] = LastRevision,
            ["ancestry"] = new JsonArray(LastAncestry.Select(a => (JsonNode?)a).ToArray()),
            ["known"] = new JsonArray(Known.Select(a => (JsonNode?)a).ToArray()),
        };
        if (_settled.Count > 0)
            o["settled"] = new JsonArray(_settled.Select(s => (JsonNode?)new JsonObject { ["id"] = s.Id, ["revision"] = s.Revision }).ToArray());
        return o;
    }

    /// <summary>Reads <see cref="Write"/> back. FormatException when it is not one: a damaged ledger never authorizes an
    /// arriving snapshot (the caller keeps the record as it is and refuses imports for the character).</summary>
    public static CarriedLedger Read(JsonObject o)
    {
        static string Id(JsonNode? n) => n?.GetValue<string>() is { Length: 64 } s && s.All(char.IsAsciiHexDigitLower)
            ? s : throw new FormatException("a ledger id is not a snapshot id");
        // Every version of Write includes these four fields, even before the first snapshot.
        // Missing history cannot stand in for an empty ledger or be silently truncated.
        if (!o.ContainsKey("last") || o["revision"] is null || o["ancestry"] is not JsonArray ancestry || o["known"] is not JsonArray known)
            throw new FormatException("incomplete carried ledger");
        if (ancestry.Count > CarriedCodec.MaxAncestry || known.Count > MaxKnown)
            throw new FormatException("too many ids in the carried ledger");
        var l = new CarriedLedger();
        if (o["last"] is { } last) l.LastId = Id(last);
        l.LastRevision = o["revision"]!.GetValue<ulong>();
        if ((l.LastId is null) != (l.LastRevision == 0)) throw new FormatException("a ledger with a revision and no snapshot, or the reverse");
        if (l.LastId is null && (ancestry.Count != 0 || known.Count != 0)) throw new FormatException("a ledger with history and no snapshot");
        l.LastAncestry = ancestry.Select(Id).ToArray();
        l.Known.AddRange(known.Select(Id));
        l._taken = l.LastAncestry;  // in the order Next wrote it: what came first stays first
        if (l.LastId is { } own) l._made.Add(own);
        // A settled offer missing here costs one more question, never a value: what does not read is left out.
        foreach (var s in (o["settled"] as JsonArray ?? []).Take(MaxSettled))
            if (s is JsonObject e && e["id"] is JsonValue i && i.TryGetValue<string>(out var id) && CarriedCodec.IsId(id) && !l.Settled(id) &&
                e["revision"] is JsonValue r && r.TryGetValue<ulong>(out var revision) && revision < ulong.MaxValue - 1)
                l._settled.Add((id, revision));
        return l;
    }

    /// <summary>The rules of a visit: what <paramref name="offer"/> does here, for <paramref name="character"/> whose
    /// character record the join read with witness <paramref name="joinWitness"/>.</summary>
    public CarriedDecision Decide(CarriedSnapshot? offer, Guid character, ulong joinWitness)
    {
        if (offer is null) return new(CarriedVerdict.Missing, "no snapshot came with the character: nothing changes");
        if (offer.Character != character) return new(CarriedVerdict.Refused, $"a snapshot of character {offer.Character}, not of {character}");
        if (offer.Id == LastId && offer.Witness == joinWitness)
            return new(CarriedVerdict.Same, "the snapshot this world has already");
        if (Known.Contains(offer.Id)) return new(CarriedVerdict.Stale, "an older snapshot this world had before: values never roll back");
        if (Settled(offer.Id)) return new(CarriedVerdict.Stale, "its offer was claimed or discarded here: this world's values came after it");
        if (offer.Witness != joinWitness)
            return new(CarriedVerdict.Parked, "the character's saved inventory is not the one the snapshot was made with " +
                                              "(a restored, edited or newer character save)");
        if (LastId is null) return new(CarriedVerdict.Accept, "the character's first visit with carried values");
        // before the numbers: they can have started again since (Next)
        if (offer.Ancestry.Contains(LastId)) return new(CarriedVerdict.Accept, "a descendant of the last snapshot this world took or made");
        if (offer.Revision < LastRevision) return new(CarriedVerdict.Stale, $"revision {offer.Revision} is older than this world's {LastRevision}: values never roll back");
        if (offer.Revision == LastRevision) return new(CarriedVerdict.Parked, $"revision {offer.Revision} again, with other contents");
        return new(CarriedVerdict.Parked, "the snapshot does not descend from the last one this world took or made (lost ancestry)");
    }
}

/// <summary>One of kiln.items' carried pairs (KilnCarriedPair).</summary>
internal readonly record struct CarriedPair(CarriedPlace Place, uint Index, bool Ambiguous, uint Item, uint Count, uint Entity, uint Slot, ulong Record);

/// <summary>kiln.items' carried map of one capture or join (KilnCarriedMap): complete, or refused with a reason.</summary>
internal sealed record CarriedMap(bool Join, bool Complete, uint Reason, ulong JoinId, ulong Seq, ulong Witness, ulong Account, Guid Character,
    uint Player, IReadOnlyList<CarriedPair> Pairs)
{
    public ulong Tag { get; init; }
    public uint Slot { get; init; }

    internal static string ReasonText(uint reason) => reason switch
    {
        1 => "a conversion failed, or its record could not be read",
        2 => "a conversion wrote outside the character's records",
        3 => "two conversions for one place",
        4 => "a saved record without its conversion",
        5 => "a converted record differs from the final one at its place",
        6 => "more conversions than a character holds, or nested captures",
        7 => "the character's layout could not be read",
        8 => "the join apply failed or was cancelled",
        _ => $"reason {reason}",
    };
}

/// <summary>A value that a join's pairs put on a live item entity, before the live checks of admission.</summary>
internal readonly record struct CarriedAttach(uint Entity, CarriedEntry Entry);

/// <summary>Binding snapshot entries to item entities through kiln.items' carried pairs, at both ends.</summary>
internal static class CarriedPairing
{
    /// <summary>A capture's entries: for every pair of the complete map whose stack had an item entity, that entity's carried
    /// values (<paramref name="carriedOf"/>: mod, key, JSON). Null with <paramref name="why"/> when the map is not complete:
    /// a failed capture never becomes an empty snapshot (which would remove everything).</summary>
    public static List<CarriedEntry>? Export(CarriedMap capture, Func<uint, IEnumerable<(string Mod, string Key, string Json)>> carriedOf, out string why)
    {
        why = "";
        if (capture.Join) return Fail("not a capture's map", out why);
        if (!capture.Complete) return Fail($"the capture's pairs were refused: {CarriedMap.ReasonText(capture.Reason)}", out why);
        var seen = new HashSet<uint>();
        var entries = new List<CarriedEntry>();
        foreach (var p in capture.Pairs)
        {
            if (p.Entity == 0) continue;  // a plain stack: no item entity, no instance data
            if (!seen.Add(p.Entity)) return Fail($"item entity {p.Entity} is at two places", out why);
            foreach (var (mod, key, json) in carriedOf(p.Entity))
                entries.Add(new CarriedEntry(p.Place, p.Index, p.Item, p.Record, mod, key, json));
        }
        return entries;
    }

    /// <summary>A join's attachments: each entry of <paramref name="snapshot"/> goes to the item entity the game built from
    /// the record at the same place, when that record's item id and hash are the entry's and the pair is not ambiguous.
    /// Nothing attaches when the map is not complete, is of another character, or read another inventory than the one the
    /// snapshot was made with. The rest is returned with its reason (kept for inspection, never put on a look-alike).</summary>
    public static (List<CarriedAttach> Attach, List<(CarriedEntry Entry, string Why)> Left) Attach(CarriedMap join, CarriedSnapshot snapshot)
    {
        var attach = new List<CarriedAttach>();
        var left = new List<(CarriedEntry, string)>();
        string? all = !join.Join ? "not a join's map"
            : !join.Complete ? $"the join's pairs were refused: {CarriedMap.ReasonText(join.Reason)}"
            : join.Character != snapshot.Character ? "the join is of another character"
            : join.Witness != snapshot.Witness ? "the joined character's inventory is not the one the snapshot was made with"
            : null;
        if (all is not null)
        {
            left.AddRange(snapshot.Entries.Select(e => (e, all)));
            return (attach, left);
        }
        var doubled = join.Pairs.Where(p => p.Entity != 0).GroupBy(p => p.Entity).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var at = new Dictionary<(CarriedPlace, uint), CarriedPair>();
        var twice = new HashSet<(CarriedPlace, uint)>();
        foreach (var p in join.Pairs)
            if (!at.TryAdd((p.Place, p.Index), p)) twice.Add((p.Place, p.Index));
        foreach (var e in snapshot.Entries)
        {
            var place = (e.Place, e.Index);
            string? why = twice.Contains(place) ? "the join built two items at its place"
                : !at.TryGetValue(place, out var p) ? "the join built no item at its place"
                : p.Ambiguous ? "its worn record equals another worn record: which item it went to is not known"
                : p.Entity == 0 ? "the join built no item entity for its record"
                : doubled.Contains(p.Entity) ? "its item entity was built for two places"
                : p.Item != e.Item ? $"the record at its place is item {p.Item}, not {e.Item}"
                : p.Record != e.Record ? "the record at its place is not the saved one (another level, perks, gem, dye, wear or count)"
                : null;
            if (why is null) attach.Add(new CarriedAttach(at[place].Entity, e));
            else left.Add((e, why));
        }
        return (attach, left);
    }

    private static List<CarriedEntry>? Fail(string text, out string why)
    {
        why = text;
        return null;
    }
}
