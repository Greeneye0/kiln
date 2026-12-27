// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal sealed record StorageChoice(JsonObject Pair, long Revision, bool Paired, string Source, bool Historical)
{
    internal bool EmptyFallback => PlayerStorageDocument.IsEmptyFallback(Pair);
}

/// <summary>The Kiln-owned v1 storage value. Item bytes are authoritative; the mirror is for tools. Malformed entries
/// are isolated with their original JSON, and unsupported future documents are never rewritten.</summary>
internal sealed class PlayerStorageDocument
{
    internal const int MaxBytes = 128 * 1024, ServerMaxBytes = 1024 * 1024, MaxStorages = StorageNative.MaxStorages, MaxReturns = 8;

    /// <summary>How many pairs besides the current one go to the player's copy.</summary>
    internal const int CarriedPairs = 8;

    /// <summary>Why a bag is held: what is in it changed elsewhere (<see cref="PlayerStorageParkReason.Stale"/>).</summary>
    internal const string StaleReason = "changed elsewhere since this server's copy";
    internal JsonObject Data { get; }
    internal bool ReadOnly { get; }
    internal string? Original { get; }
    internal PlayerStorageDocument(JsonObject data, bool readOnly = false, string? original = null) => (Data, ReadOnly, Original) = (data, readOnly, original);
    internal long Revision => Number(Data["revision"]);

    internal static PlayerStorageDocument Empty(Guid character) => new(new JsonObject
    {
        ["v"] = 1, ["character"] = character.ToString(), ["revision"] = 0,
        ["current"] = new JsonObject { ["witness"] = "", ["worldRev"] = 0, ["storages"] = new JsonObject(), ["parked"] = new JsonObject() },
        ["history"] = new JsonArray(), ["quarantine"] = new JsonArray(),
    });

    internal static PlayerStorageDocument Read(string json, Guid character, int maxBytes = MaxBytes, bool personal = true)
    {
        if (Encoding.UTF8.GetByteCount(json) > maxBytes) throw new InvalidDataException($"storage document exceeds {maxBytes} bytes before decode");
        try
        {
            var data = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 32 }) as JsonObject
                ?? throw new InvalidDataException("storage document must be an object");
            var version = data["v"]?.GetValue<int>() ?? throw new InvalidDataException("storage version missing");
            if (version > 1) return new(data, true, json);
            if (version < 0) throw new InvalidDataException("invalid storage version");
            if (!Guid.TryParse(data["character"]?.GetValue<string>(), out var id) || id != character)
                throw new InvalidDataException("storage belongs to another character");
            if (Number(data["revision"]) < 0) throw new InvalidDataException("negative storage revision");
            // v0 used the same item representation, before history and quarantine were required.
            data["v"] = 1;
            if (data["quarantine"] is not JsonArray) data["quarantine"] = new JsonArray();
            var doc = new PlayerStorageDocument(data);
            doc.CleanReturns();
            if (data["current"] is not JsonObject current)
            {
                doc.Quarantine("current", data["current"], "pair must be an object");
                data["current"] = Empty(character).Data["current"]!.DeepClone();
            }
            else
            {
                try { doc.CleanPair(current, false, personal); }
                catch (Exception e) when (Malformed(e))
                {
                    doc.Quarantine("current", current, e.Message);
                    data["current"] = Empty(character).Data["current"]!.DeepClone();
                }
            }
            var history = data["history"] as JsonArray ?? new JsonArray();
            var clean = new JsonArray();
            foreach (var entry in history)
            {
                if (entry is not JsonObject pair)
                {
                    doc.Quarantine("history", entry, "pair must be an object");
                    continue;
                }
                try
                {
                    var clone = (JsonObject)pair.DeepClone();
                    doc.CleanPair(clone, true, personal);
                    clean.Add(clone);
                }
                catch (Exception e) when (Malformed(e)) { doc.Quarantine("history", pair, e.Message); }
            }
            data["history"] = clean;
            return doc;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new InvalidDataException("invalid storage document: " + e.Message, e);
        }
    }

    private static bool Malformed(Exception e) => e is InvalidDataException or InvalidOperationException or FormatException or OverflowException or JsonException;
    private static long Number(JsonNode? node)
    {
        if (node is null) return 0;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var l)) return l;
            if (value.TryGetValue<int>(out var i)) return i;
            if (value.TryGetValue<uint>(out var u)) return u;
        }
        throw new InvalidDataException("expected integer");
    }
    private static string Text(JsonNode? node) => node?.GetValue<string>() ?? "";

    internal void Quarantine(string storage, JsonNode? record, string reason)
    {
        var raw = record?.ToJsonString() ?? "null";
        var bytes = record is JsonObject o && o["b64"] is JsonValue b && b.TryGetValue<string>(out var encoded) ? encoded : Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
        Data["quarantine"]!.AsArray().Add(new JsonObject { ["storage"] = storage, ["record"] = bytes, ["raw"] = raw, ["reason"] = reason });
    }

    private void CleanReturns()
    {
        var markers = new List<JsonObject>();
        if (Data["returns"] is not null && Data["returns"] is not JsonArray)
            Quarantine("returns", Data["returns"], "return markers must be an array");
        if (Data["returns"] is JsonArray input)
            foreach (var marker in input)
            {
                try
                {
                    if (marker is not JsonObject obj || Number(obj["revision"]) <= 0 || Text(obj["fromWitness"]).Length is 0 or > 64
                        || Text(obj["toWitness"]).Length is 0 or > 64 || Text(obj["fromWitness"]) == Text(obj["toWitness"]))
                        throw new InvalidDataException("invalid return marker");
                    markers.Add((JsonObject)obj.DeepClone());
                }
                catch (Exception e) when (Malformed(e)) { Quarantine("returns", marker, e.Message); }
            }
        Data["returns"] = BoundedReturns(markers);
    }

    private static JsonArray BoundedReturns(IEnumerable<JsonObject> markers) => new(markers
        .GroupBy(m => (Revision: Number(m["revision"]), From: Text(m["fromWitness"]), To: Text(m["toWitness"])))
        .OrderByDescending(g => g.Key.Revision).ThenBy(g => g.Key.From, StringComparer.Ordinal).ThenBy(g => g.Key.To, StringComparer.Ordinal)
        .Take(MaxReturns).Select(g => (JsonNode)g.First().DeepClone()).ToArray());

    internal long LatestReturnRevision => (Data["returns"] as JsonArray ?? []).OfType<JsonObject>().Select(m => Number(m["revision"])).DefaultIfEmpty(0).Max();

    internal void MergeReturns(PlayerStorageDocument? source)
    {
        if (ReadOnly || source is null || source.ReadOnly) return;
        Data["returns"] = BoundedReturns((Data["returns"] as JsonArray ?? []).OfType<JsonObject>()
            .Concat((source.Data["returns"] as JsonArray ?? []).OfType<JsonObject>()));
    }

    /// <summary>Another copy's pairs as the oldest history (recovery data, never live): pairs this document already has are
    /// skipped. Count and byte trimming drop them first. Returns how many entries were added.</summary>
    internal int KeepAsHistory(PlayerStorageDocument other)
    {
        if (ReadOnly || other.ReadOnly) return 0;
        var known = Entries().SelectMany(e => Pairs(e.Pair, e.Revision)).Select(p => (p.Witness, p.Revision)).ToHashSet();
        var added = 0;
        foreach (var (pair, revision) in other.Entries().ToArray())
        {
            if (Pairs(pair, revision).All(p => p.Witness.Length == 0 || known.Contains((p.Witness, p.Revision)))) continue;
            var copy = (JsonObject)pair.DeepClone();
            copy["revision"] = revision;
            copy[OfferedMark] = true;  // not a pair this document's own line went through (Covers)
            Data["history"]!.AsArray().Add(copy);
            foreach (var p in Pairs(pair, revision)) known.Add((p.Witness, p.Revision));
            added++;
        }
        MergeReturns(other);
        return added;
    }

    /// <summary>On a history pair that came from a late offer (<see cref="KeepAsHistory"/>).</summary>
    internal const string OfferedMark = "offered";

    /// <summary>Whether putting this document's current storage over the player's copy <paramref name="theirs"/> loses
    /// nothing they have and brings nothing back: what they hold is what this server restored at the join
    /// (<paramref name="arrived"/>), what it holds now, or what it had with the same inventory under their number or a later
    /// one (the same pair saved again; a pair of its own, not one a late offer added). An empty copy is judged the same way:
    /// emptied elsewhere, items this server still had would come back beside what the player took out. Items count by
    /// storage and bytes, whatever their slot.</summary>
    internal bool Covers(PlayerStorageDocument theirs, IReadOnlyList<string> arrived)
    {
        if (ReadOnly || theirs.ReadOnly) return false;
        var isolated = Data["quarantine"]!.AsArray().OfType<JsonObject>().Select(q => q["record"]?.ToJsonString()).ToHashSet();
        if (theirs.Data["quarantine"]!.AsArray().OfType<JsonObject>().Any(q => !isolated.Contains(q["record"]?.ToJsonString()))) return false;
        var held = theirs.Held();
        if (held.SequenceEqual(arrived) || held.SequenceEqual(Held())) return true;
        var (witness, revision) = (Text(theirs.Data["current"]!["witness"]), theirs.Revision);
        return Entries().Any(e => e.Pair[OfferedMark] is null && Pairs(e.Pair, e.Revision).Any(p => p.Revision >= revision && p.Witness == witness)
            && Items(e.Pair).SequenceEqual(held));
    }

    /// <summary>The items of the current pair, parked ones too, as <see cref="Covers"/> compares them.</summary>
    internal List<string> Held() => Items(Data["current"]!.AsObject());

    /// <summary>Names one pair as it was sent: its number, its world save and the inventory it goes with. A copy whose current
    /// pair has that name is what was sent, unchanged since.</summary>
    internal static long PairId(long revision, long worldRev, string witness) =>
        BinaryPrimitives.ReadInt64LittleEndian(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{revision} {worldRev} {witness}")));

    internal static long PairId(JsonElement document)
    {
        var current = document.GetProperty("current");
        return PairId(document.GetProperty("revision").GetInt64(), current.GetProperty("worldRev").GetInt64(), current.GetProperty("witness").GetString() ?? "");
    }

    /// <summary>The number of the pair here, the current one or a kept one, that <paramref name="pair"/> names
    /// (<see cref="PairId(long, long, string)"/>); null: it is not here.</summary>
    internal long? NumberOf(long pair) => ReadOnly ? null : Entries().SelectMany(e => Pairs(e.Pair, e.Revision))
        .Where(p => PairId(p.Revision, p.WorldRev, p.Witness) == pair).Select(p => (long?)p.Revision).FirstOrDefault();

    /// <summary>The current pair's name (<see cref="PairId(long, long, string)"/>).</summary>
    internal long CurrentPairId => PairId(Revision, Number(Data["current"]!["worldRev"]), Text(Data["current"]!["witness"]));

    /// <summary>Made in a world the player hosted, and never through a server since: no server has sent this copy.</summary>
    internal bool FromHome => !ReadOnly && Data["current"]?["source"] is JsonValue source && source.TryGetValue<string>(out var name) && name == "local";

    private static List<string> Items(JsonObject pair) => new[] { pair["storages"], pair["parked"] }.OfType<JsonObject>()
        .SelectMany(bags => bags.SelectMany(bag => (bag.Value?["records"] as JsonArray ?? []).Select(r => Item(bag.Key, r!))))
        .Order(StringComparer.Ordinal).ToList();

    private static string Item(string key, JsonNode record) => key + " " + Convert.ToHexString(Convert.FromBase64String(Text(record["b64"])).AsSpan(1));

    // ---- what the player's copy has had from a world ----
    // "seen", in the player's copy: per world, the number and the contents (HeldId) of the storage that world put into it last.
    // It goes with the update itself, so it says what arrived, and an older Kiln carries it on unread. In a world's own document:
    // "shared", the storage it loaded from the player's copy last; "by", the number of the last pair saved by a Kiln that keeps
    // it (another number here: an older one saved since); "arrived", the contents of the last update their game has written.

    /// <summary>How many worlds a copy names. The one with the lowest number goes first.</summary>
    internal const int MaxSeen = 32;

    /// <param name="Held">What the storage held (<see cref="HeldId(JsonObject)"/>), null: not known.</param>
    /// <param name="Without">Storages whose held items were left out of the player's copy (<see cref="WriteCarried"/>).</param>
    internal sealed record StorageMark(long Revision, string? Held, IReadOnlyList<string> Without);

    /// <summary>Names what a pair holds: the same items in the same storages have the same name, whatever their slots, the
    /// pair's number and its inventory.</summary>
    internal static string HeldId(JsonObject pair) => Name(Items(pair));

    private static string Name(List<string> items) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', items))).AsSpan(0, 8));

    internal static readonly string NoItems = Name([]);

    /// <summary>The mark of <paramref name="world"/> in this copy (null: none that reads).</summary>
    internal StorageMark? Seen(string? world) => world is null ? null : MarkOf((Data["seen"] as JsonObject)?[world.ToLowerInvariant()]);

    /// <summary>The storage this world loaded from the player's copy last (null: none was noted).</summary>
    internal StorageMark? Shared => MarkOf(Data["shared"]);

    private static StorageMark? MarkOf(JsonNode? node)
    {
        try
        {
            return node is JsonObject mark && Number(mark["revision"]) is var revision and >= 0
                ? new(revision, mark["held"]?.GetValue<string>(), (mark["without"] as JsonArray ?? []).Select(Text).ToArray()) : null;
        }
        catch (Exception e) when (Malformed(e)) { return null; }
    }

    /// <summary>At a join: <paramref name="held"/> is what the player's copy has of this storage (<see cref="NoItems"/>: none
    /// of it, null: not known).</summary>
    internal void Share(long revision, string? held)
    {
        if (!ReadOnly) Data["shared"] = new JsonObject { ["revision"] = revision, ["held"] = held };
    }

    /// <summary>At a join that an older Kiln's document wins: the newest storage the player's copy shows of it, or not known.</summary>
    internal void ShareWith(PlayerStorageDocument? theirs)
    {
        var (pair, revision) = theirs is { ReadOnly: false } && !ReadOnly ? Entries().FirstOrDefault(e => e.Pair[OfferedMark] is null
            && HeldId(e.Pair) is var id && theirs.Entries().Any(t => SameInventory(e, t) && HeldId(t.Pair) == id)) : default;
        if (pair is null) Share(Revision, null);
        else Share(revision, HeldId(pair));
    }

    private static bool SameInventory((JsonObject Pair, long Revision) a, (JsonObject Pair, long Revision) b) =>
        Pairs(a.Pair, a.Revision).Any(p => p.Witness.Length != 0 && Pairs(b.Pair, b.Revision).Any(q => q.Witness == p.Witness));

    /// <summary>The player's copy has this update now: its storage stays in the history here (<see cref="Trim"/>).</summary>
    internal void Arrived(string update)
    {
        if (!ReadOnly && JsonNode.Parse(update)?["current"] is JsonObject current) Data["arrived"] = HeldId(current);
    }

    /// <summary>Contents of which an entry stays in the history, however old: without it nobody could say any more what the
    /// player's copy had.</summary>
    private HashSet<string> Pins => new[] { Shared?.Held, Data["arrived"] is JsonValue v && v.TryGetValue<string>(out var held) ? held : null }
        .OfType<string>().Where(p => p != NoItems).ToHashSet();

    /// <summary>This pair is saved by a Kiln that keeps <see cref="Shared"/>.</summary>
    internal void SavedHere() => Data["by"] = Revision;

    /// <summary>Whether no older Kiln saved this document since <see cref="Shared"/> was kept.</summary>
    internal bool KeepsShared => Data["by"] is JsonValue by && by.TryGetValue<long>(out var revision) && revision == Revision;

    /// <summary>Takes over what <paramref name="theirs"/> says about other worlds, where it is newer.</summary>
    internal void MergeSeen(PlayerStorageDocument theirs)
    {
        if (ReadOnly || theirs.ReadOnly || theirs.Data["seen"] is not JsonObject other) return;
        foreach (var (world, node) in other)
            if (MarkOf(node) is { } mark && mark.Revision > (Seen(world)?.Revision ?? -1)) PutSeen(world, (JsonObject)node!.DeepClone());
    }

    private void PutSeen(string world, JsonObject mark)
    {
        if (Data["seen"] is not JsonObject seen) Data["seen"] = seen = new JsonObject();
        seen[world.ToLowerInvariant()] = mark;
        while (seen.Count > MaxSeen) seen.Remove(seen.MinBy(s => MarkOf(s.Value)?.Revision ?? -1).Key);
    }

    /// <summary>What goes to the player's copy: the newest pairs, and for <paramref name="world"/> which storage this is
    /// (<see cref="Seen"/>). Items held here since the copies were apart go along while they fit. When they do not, they stay on
    /// this server (<paramref name="left"/>: how many stacks), and the storage in use still goes home.</summary>
    internal string WriteCarried(string? world, out int left)
    {
        left = 0;
        if (ReadOnly) return Original!;
        // Without its own notes, and of the history no more than can go along: this runs for every player at every save.
        PlayerStorageDocument Copy() => new(new JsonObject(Data.Where(d => d.Key is not ("shared" or "by" or "arrived")).Select(d => KeyValuePair.Create(d.Key,
            d.Key == "history" ? new JsonArray(d.Value!.AsArray().Take(CarriedPairs).Select(e => e?.DeepClone()).ToArray()) : d.Value?.DeepClone()))));
        var copy = Copy();
        void See(string[] without)
        {
            if (world is null) return;
            var mark = new JsonObject { ["revision"] = Revision, ["held"] = HeldId(Data["current"]!.AsObject()) };
            if (without.Length != 0) mark["without"] = new JsonArray(without.Select(k => (JsonNode)k).ToArray());
            copy.PutSeen(world, mark);
        }
        See([]);
        try { return copy.Fit(copy.Data, CarriedPairs, MaxBytes); }
        catch (InvalidDataException) when (Data["current"]!["parked"]!.AsObject().Any(b => IsStale(b.Value))) { copy = Copy(); }
        var keys = new List<string>();
        foreach (var (pair, _) in copy.Entries().ToArray())
        {
            var parked = pair["parked"]!.AsObject();
            foreach (var (key, bag) in parked.Where(b => IsStale(b.Value)).ToArray())
            {
                var (held, waiting) = SplitHeld(bag!.AsObject());
                if (ReferenceEquals(pair, copy.Data["current"]))
                {
                    keys.Add(key);
                    left += held["records"]!.AsArray().Count;
                }
                if (waiting is null) parked.Remove(key);
                else parked[key] = waiting;
            }
        }
        See([.. keys]);
        return copy.Fit(copy.Data, CarriedPairs, MaxBytes);
    }

    private static bool IsStale(JsonNode? bag) => bag is JsonObject b && Text(b["parkReason"]) == StaleReason;

    /// <summary>What this server holds and the player's copy <paramref name="theirs"/> never had, by storage: the current
    /// items beyond those of the newest storage of this server that their copy had. Items count by what they are: one that
    /// lies in another storage now, is more worn, or is a stack split in two is still the same one, and of a stack that
    /// grew only what was added is beyond it.</summary>
    /// <param name="world">This world (<see cref="Seen"/>).</param>
    /// <param name="apart">Their copy was left as it came before, so this server's has gone its own way since.</param>
    /// <param name="known">False: it is not certain what their copy had. Nothing is held for a storage only an older Kiln
    /// saved, unless their copy shows that it never had it, nor in a world that was put back to an older save. Nor is what came
    /// here with another copy than theirs.</param>
    internal List<(string Key, JsonObject Bag)> OnlyHere(PlayerStorageDocument theirs, string? world, bool apart, out bool known)
    {
        known = true;
        if (ReadOnly || theirs.ReadOnly || Held().Count == 0) return [];
        var mine = Entries().Where(e => e.Pair[OfferedMark] is null).Select(e => (Entry: e, Id: HeldId(e.Pair))).ToList();
        var line = theirs.Entries().Select(e => (Entry: e, Id: HeldId(e.Pair))).ToList();
        var seen = theirs.Seen(world);
        List<string> Had(int i) => seen is not null && seen.Held == mine[i].Id ? ItemsWithout(mine[i].Entry.Pair, seen.Without) : Items(mine[i].Entry.Pair);

        var mark = !KeepsShared ? null : seen is not null && seen.Revision >= (Shared?.Revision ?? -1) ? seen : Shared;
        // What came here with a player's copy is never held: as a rule the world it is from still has it and holds it there, and
        // held here as well it would come twice. When their copy does not show it (another computer's, or one that another server
        // put in its place), kiln.log says that it was here: after a way there and back no world counts it as its own.
        var other = mark?.Held is { } last && !ReferenceEquals(mark, seen) && last != NoItems && line.All(t => t.Id != last);
        if (mark?.Held is not null)
        {
            // This world was put back to an older save: their copy went on from a later one of it.
            if (mark.Revision > Revision) { known = false; return []; }
            // (the very same pair; the same inventory under the same number can be another world's)
            var same = mine.FindIndex(e => line.Any(t => t.Id == e.Id && Pairs(e.Entry.Pair, e.Entry.Revision)
                .Any(p => p.Witness.Length != 0 && Pairs(t.Entry.Pair, t.Entry.Revision).Contains(p))));
            var marked = mine.FindIndex(e => e.Id == mark.Held);
            if (marked >= 0 && (same < 0 || marked <= same))
            {
                known = !other;
                return Beyond(Had(marked));
            }
            if (same >= 0) return Beyond(Had(same));
            if (mark.Held == NoItems) return Beyond([]);
            // Their copy had a storage of this world that is not here any more: what it shows counts.
            known = false;
            return Beyond([], theirs.Entries().Select(e => Amounts(Items(e.Pair))));
        }
        // An older Kiln saved here, and what it sent is not noted anywhere. The newest storage both have counts. (Saved again
        // under a later number, it has the same inventory. Many inventories with one storage push older pairs out of their copy,
        // but not that storage itself.)
        var common = mine.FindIndex(e => line.Any(t => t.Id == e.Id && SameInventory(e.Entry, t.Entry)));
        var until = common < 0 ? line.Count : 1 + line.FindIndex(t => t.Id == mine[common].Id && SameInventory(mine[common].Entry, t.Entry));
        var alike = mine.FindIndex(e => e.Id != NoItems && line.Take(until).Any(t => t.Id == e.Id));
        if (alike >= 0 && (common < 0 ? alike == 0 || theirs.IsWhole : alike < common)) common = alike;
        if (common >= 0) return Beyond(Had(common));
        if (theirs.IsWhole) return Beyond([]);
        known = false;
        return apart ? Beyond([], theirs.Entries().Select(e => Amounts(Items(e.Pair)))) : [];
    }

    /// <summary>No pair was ever dropped from this player's copy, as far as its size can tell (<see cref="Write"/>).</summary>
    private bool IsWhole => Entries().SelectMany(e => Pairs(e.Pair, e.Revision)).Where(p => p.Witness.Length != 0).Distinct().Count() <= CarriedPairs
        && Encoding.UTF8.GetByteCount(Data.ToJsonString()) <= MaxBytes / 2;

    private static List<string> ItemsWithout(JsonObject pair, IReadOnlyList<string> without)
    {
        var items = Items(pair);
        foreach (var key in without)
            if (pair["parked"]?[key] is JsonObject bag && IsStale(bag))
                foreach (var record in SplitHeld(bag).Held["records"]!.AsArray()) items.Remove(Item(key, record!));
        return items;
    }

    /// <summary>Which item a record is, whatever its count, wear and filling: its id, level, look, upgrades and socket.</summary>
    private static (string Kind, int Count) KindOf(ReadOnlySpan<byte> record)
    {
        var (flags, at, kind) = (record[6], 7, new StringBuilder());
        kind.Append(Convert.ToHexString(record[..4])).Append((flags & ~6).ToString("X2"));
        foreach (var (bit, size) in new[] { (1, 1), (2, 8), (4, 8), (8, 4), (16, 2), (32, 5) })
        {
            if ((flags & bit) == 0) continue;
            if (bit is not (2 or 4)) kind.Append(Convert.ToHexString(record.Slice(at, size)));
            at += size;
        }
        return (kind.ToString(), BinaryPrimitives.ReadUInt16LittleEndian(record[4..]));
    }

    private static Dictionary<string, long> Amounts(IEnumerable<string> items) =>
        items.Select(i => KindOf(Convert.FromHexString(i.AsSpan(i.LastIndexOf(' ') + 1)))).GroupBy(k => k.Kind).ToDictionary(g => g.Key, g => g.Sum(k => (long)k.Count));

    /// <summary>The current items beyond <paramref name="had"/>, as held bags. <paramref name="shown"/>: several storages of
    /// which each counts, the largest amount of every item.</summary>
    private List<(string Key, JsonObject Bag)> Beyond(List<string> had, IEnumerable<Dictionary<string, long>>? shown = null)
    {
        var amounts = shown is null ? Amounts(had) : shown.SelectMany(a => a).GroupBy(a => a.Key).ToDictionary(g => g.Key, g => g.Max(a => a.Value));
        var rows = new[] { "storages", "parked" }.SelectMany(part => Data["current"]![part]!.AsObject()
            .SelectMany(b => b.Value!["records"]!.AsArray().Select(r => (Part: part, b.Key, Bag: b.Value!, Record: r!, Item: Item(b.Key, r!))))).ToList();
        // First the very same ones where they were, then the same ones elsewhere, then the same items worn, split or grown.
        foreach (var name in new Func<string, string>[] { item => item, item => item[(item.LastIndexOf(' ') + 1)..] })
        {
            var left = had.CountBy(name).ToDictionary();
            had = [];
            foreach (var row in rows.ToArray())
            {
                if (left.GetValueOrDefault(name(row.Item)) is not (> 0 and var n)) continue;
                left[name(row.Item)] = n - 1;
                var (kind, count) = KindOf(Convert.FromHexString(row.Item.AsSpan(row.Item.LastIndexOf(' ') + 1)));
                amounts[kind] -= count;
                rows.Remove(row);
            }
            had = left.SelectMany(l => Enumerable.Repeat(l.Key, l.Value)).ToList();
        }
        var bags = new List<(string, JsonObject)>();
        foreach (var bag in rows.GroupBy(r => (r.Part, r.Key)))
        {
            var records = new JsonArray();
            foreach (var row in bag)
            {
                var bytes = Convert.FromBase64String(Text(row.Record["b64"]));
                var (kind, count) = KindOf(bytes.AsSpan(1));
                var covered = (int)Math.Min(count, amounts.GetValueOrDefault(kind));
                if (covered > 0) amounts[kind] -= covered;
                if (covered == count) continue;
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(5), (ushort)(count - covered));
                var record = (JsonObject)row.Record.DeepClone();
                record.Remove("waits");
                record["b64"] = Convert.ToBase64String(bytes);
                records.Add(Mirror(record, bytes));
            }
            if (records.Count != 0)
                bags.Add((bag.Key.Key, new JsonObject
                {
                    ["slots"] = bag.First().Bag["slots"]!.DeepClone(), ["records"] = records, ["refs"] = new JsonObject(),
                    ["parkReason"] = StaleReason, ["nativeParkReason"] = 17,
                }));
        }
        return bags;
    }

    /// <summary>Puts items beside the current storage, held until an admin releases them. The storage without them stays as
    /// the newest history, and the one with them has a number of its own: it is another pair than the one the player's copy
    /// has.</summary>
    /// <returns>Which lists took how many of them. The others have no room there: their bytes went to the quarantine.</returns>
    internal List<(string Key, int Stacks)> Hold(IEnumerable<(string Key, JsonObject Bag)> bags, uint player)
    {
        var current = Data["current"]!.AsObject();
        var previous = (JsonObject)current.DeepClone();
        previous["revision"] = Revision;
        Data["history"]!.AsArray().Insert(0, previous);
        Data["revision"] = checked(Revision + 1);
        current.Remove("pairs");
        current.Remove("emptyFallback");
        var (storages, parked, quarantine) = (current["storages"]!.AsObject(), current["parked"]!.AsObject(), Data["quarantine"]!.AsArray());
        static int Stacks(JsonNode? bag) => bag?["records"]?.AsArray().Count ?? 0;
        var before = parked.ToDictionary(b => b.Key, b => Stacks(b.Value));
        foreach (var group in bags.GroupBy(b => b.Key, b => b.Bag))
        {
            if (!storages.ContainsKey(group.Key) && !parked.ContainsKey(group.Key)
                && storages.Select(x => x.Key).Union(parked.Select(x => x.Key)).Count() >= MaxStorages)
            {
                foreach (var record in group.SelectMany(b => b["records"]!.AsArray())) Quarantine(group.Key, record, $"held, and more than {MaxStorages} storages");
                continue;
            }
            foreach (var bag in group) AddParked(parked, group.Key, bag, storages, quarantine, player);
        }
        return parked.Select(b => (b.Key, Stacks(b.Value) - before.GetValueOrDefault(b.Key))).Where(b => b.Item2 > 0).ToList();
    }

    /// <summary>The name of the next list for held items of a storage whose list is full. No mod registers it, so every Kiln
    /// keeps, lists and releases it like the storage of a mod that is gone. At most 32 characters follow the colon (native's
    /// key_ok; 32 more than "_e1." for an equipment slot).</summary>
    internal static string FurtherKey(string key)
    {
        var (at, number) = (key.LastIndexOf(".held", StringComparison.Ordinal), 2);
        if (at > 0 && int.TryParse(key.AsSpan(at + 5), System.Globalization.NumberStyles.None, null, out var last)) (key, number) = (key[..at], last + 1);
        var name = key.IndexOf(':') + 1;
        if (key.AsSpan(name).StartsWith("_e1.")) name += 4;
        var end = $".held{number}";
        return key[..Math.Min(key.Length, name + 32 - end.Length)] + end;
    }

    /// <summary>Adds what another copy keeps outside every storage (records nothing could read) where this one lacks it.</summary>
    internal void MergeQuarantine(PlayerStorageDocument other)
    {
        if (ReadOnly || other.ReadOnly) return;
        var mine = Data["quarantine"]!.AsArray();
        foreach (var entry in other.Data["quarantine"]!.AsArray())
            if (!mine.Any(old => JsonNode.DeepEquals(old, entry))) mine.Add(entry?.DeepClone());
    }

    internal bool AcknowledgesAfterReturn(StorageChoice choice)
    {
        var after = LatestReturnRevision;
        return Entries().Any(e => JsonNode.DeepEquals(e.Pair["storages"], choice.Pair["storages"])
            && JsonNode.DeepEquals(e.Pair["parked"], choice.Pair["parked"])
            && Pairs(e.Pair, e.Revision).Any(p => p.Revision >= after && p.Revision == choice.Revision && p.Witness == Text(choice.Pair["witness"])));
    }

    private void CleanPair(JsonObject pair, bool historical, bool personal)
    {
        if (pair["witness"] is not JsonValue witness || !witness.TryGetValue<string>(out _)) throw new InvalidDataException("witness missing");
        if (historical && (pair["revision"] is null || Number(pair["revision"]) < 0)) throw new InvalidDataException("invalid pair revision");
        if (pair["pairs"] is JsonArray aliases)
        {
            var cleanAliases = new JsonArray();
            foreach (var alias in aliases)
            {
                try
                {
                    if (alias is not JsonObject a || Text(a["witness"]).Length == 0 || Number(a["revision"]) < 0)
                        throw new InvalidDataException("invalid witness alias");
                    cleanAliases.Add(a.DeepClone());
                }
                catch (Exception e) when (Malformed(e)) { Quarantine("pairs", alias, e.Message); }
            }
            pair["pairs"] = cleanAliases;
        }
        var storages = pair["storages"] as JsonObject ?? new JsonObject();
        var parked = pair["parked"] as JsonObject ?? new JsonObject();
        // Cleaning can itself reject the last record, before native ever sees it. Count only rows
        // from this pair, never an unrelated quarantine entry, a bad ref or a previous failure.
        var hadRows = personal && !EmptyBags(storages, parked);
        if (storages.Select(x => x.Key).Union(parked.Select(x => x.Key)).Count() > MaxStorages)
        {
            Quarantine("pair", pair, $"more than {MaxStorages} storages before decode");
            pair["storages"] = new JsonObject();
            pair["parked"] = new JsonObject();
        }
        else
        {
            pair["storages"] = CleanStorages(storages);
            pair["parked"] = CleanStorages(parked);
        }
        if ((hadRows || IsEmptyFallback(pair)) && EmptyBags(pair["storages"]!.AsObject(), pair["parked"]!.AsObject()))
            pair["emptyFallback"] = true;
        else pair.Remove("emptyFallback");
    }

    private JsonObject CleanStorages(JsonObject input)
    {
        var output = new JsonObject();
        foreach (var (key, value) in input)
        {
            try
            {
                if (!key.Contains(':') || value is not JsonObject bag) throw new InvalidDataException("invalid storage key or object");
                var slots = Number(bag["slots"]);
                if (slots is < 1 or > 64 || bag["records"] is not JsonArray records || records.Count > slots)
                    throw new InvalidDataException("invalid slots or records exceed slots before decode");
                var copy = (JsonObject)bag.DeepClone();
                var kept = new JsonArray();
                var used = new HashSet<int>();
                foreach (var record in records)
                {
                    try
                    {
                        if (record is not JsonObject row) throw new InvalidDataException("record must be an object");
                        var slot = checked((int)Number(row["s"]));
                        if (slot < 0 || slot >= slots || used.Contains(slot)) throw new InvalidDataException("invalid or duplicate slot before decode");
                        var bytes = Convert.FromBase64String(Text(row["b64"]));
                        ValidateRecord(bytes, slot);
                        kept.Add(Mirror(row, bytes));
                        used.Add(slot);
                    }
                    catch (Exception e) when (Malformed(e)) { Quarantine(key, record, e.Message); }
                }
                copy["records"] = kept;
                if (copy["refs"] is JsonObject refs)
                    foreach (var (name, index) in refs.ToArray())
                    {
                        try
                        {
                            if (name is not ("arrow" or "spell" or "rangedWeapon" or "fishingBait") || Number(index) < 0 || Number(index) >= slots)
                                throw new InvalidDataException("invalid reference");
                        }
                        catch (Exception e) when (Malformed(e)) { Quarantine(key + "/refs/" + name, index, e.Message); refs.Remove(name); }
                    }
                output[key] = copy;
            }
            catch (Exception e) when (Malformed(e)) { Quarantine(key, value, e.Message); }
        }
        return output;
    }

    internal static JsonObject Mirror(JsonObject row, byte[] bytes)
    {
        var mirror = (JsonObject)row.DeepClone();
        mirror["item"] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(1));
        mirror["n"] = (int)BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(5));
        foreach (var name in new[] { "level", "durability", "maxDurability", "liquid", "maxLiquid", "appearance", "maxUpgrades", "upgrades", "socket" }) mirror.Remove(name);
        var at = 8;
        if ((bytes[7] & 1) != 0) mirror["level"] = (int)bytes[at++];
        if ((bytes[7] & 2) != 0)
        {
            mirror["durability"] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)); at += 4;
            mirror["maxDurability"] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)); at += 4;
        }
        if ((bytes[7] & 4) != 0)
        {
            mirror["liquid"] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)); at += 4;
            mirror["maxLiquid"] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)); at += 4;
        }
        if ((bytes[7] & 8) != 0) { mirror["appearance"] = Convert.ToHexStringLower(bytes.AsSpan(at, 4)); at += 4; }
        if ((bytes[7] & 16) != 0) { mirror["maxUpgrades"] = (int)bytes[at++]; mirror["upgrades"] = (int)bytes[at++]; }
        if ((bytes[7] & 32) != 0) mirror["socket"] = Convert.ToHexStringLower(bytes.AsSpan(at, 5));
        return mirror;
    }

    internal static long ParkReason(JsonObject bag) => Text(bag["parkReason"]) switch
    {
        "requested" => 16, StaleReason => 17, "locked" => 18, "returned outside Kiln" => 19,
        "" => Number(bag["nativeParkReason"]), _ => Math.Max(16, Number(bag["nativeParkReason"])),
    };

    /// <summary>Adds a bag to the list <paramref name="parked"/> has for a storage. Held items without room there go to a
    /// further list (<see cref="FurtherKey"/>), so they never push out what only waits for its mod: that one must stay under
    /// its own name to come back.</summary>
    /// <param name="others">The other storages, which count toward <see cref="MaxStorages"/> too.</param>
    private static void AddParked(JsonObject parked, string key, JsonObject bag, IEnumerable<KeyValuePair<string, JsonNode?>> others, JsonArray? quarantine, uint player)
    {
        JsonObject[] bags = parked[key] is JsonObject there ? [(JsonObject)there.DeepClone(), (JsonObject)bag.DeepClone()] : [(JsonObject)bag.DeepClone()];
        var over = bags.Sum(b => b["records"]!.AsArray().Count) - StorageNative.MaxSlots;
        var next = FurtherKey(key);
        if (over > 0 && (parked.ContainsKey(next) || others.Select(o => o.Key).Union(parked.Select(p => p.Key)).Append(key).Distinct().Count() < MaxStorages))
            foreach (var from in bags.Where(b => ParkReason(b) >= 16).Reverse())
            {
                var records = from["records"]!.AsArray();
                var moved = records.OfType<JsonObject>().Where(r => r["waits"] is null).TakeLast(over).ToArray();
                if (moved.Length == 0) continue;
                over -= moved.Length;
                var rest = (JsonObject)from.DeepClone();
                foreach (var record in moved) records.Remove(record);
                foreach (var name in (from["refs"] as JsonObject ?? []).Where(r => moved.Any(m => Number(m["s"]) == Number(r.Value))).Select(r => r.Key).ToArray())
                    from["refs"]!.AsObject().Remove(name);
                (rest["records"], rest["refs"]) = (new JsonArray(moved), new JsonObject());
                AddParked(parked, next, rest, others, quarantine, player);
                if (records.Count == 0) bags = bags.Where(b => b != from).ToArray();  // what waits alone is no held list
                if (over <= 0) break;
            }
        parked[key] = MergeParked(key, quarantine, player, bags);
    }

    // One parked bag per key in v1. Held entries go first, preserving their slots and refs. Overflow keeps its
    // original bytes in quarantine; rewriting byte0 is permitted only when assigning a record a real free cell.
    // The bag takes the held reason. Records that only waited (for their mod, or for room) say so themselves ("waits": their own
    // reason): they need no admin, and Partition gives them back once their storage is there. An older Kiln holds them too.
    internal static JsonObject MergeParked(string key, JsonArray? quarantine, uint player, params JsonObject[] bags)
    {
        var ordered = bags.OrderByDescending(b => ParkReason(b) >= 16).ToArray(); // Stable entry order within each class.
        var merged = (JsonObject)ordered[0].DeepClone();
        var rows = new JsonArray();
        var used = new HashSet<int>();
        var reason = bags.Select(ParkReason).Max();
        var full = 0;
        foreach (var bag in ordered)
            foreach (var node in bag["records"]!.AsArray())
            {
                var record = node!.AsObject();
                var slot = checked((int)Number(record["s"]));
                if (slot is < 0 or >= 64 || used.Contains(slot)) slot = Enumerable.Range(0, 64).FirstOrDefault(i => !used.Contains(i), -1);
                if (slot < 0)
                {
                    if (quarantine is null) throw new InvalidDataException("parked storage full; quarantine destination required");
                    var isolated = new JsonObject { ["storage"] = key, ["record"] = record["b64"]!.DeepClone(), ["raw"] = record.ToJsonString(), ["reason"] = "parked storage full" };
                    if (!quarantine.Any(old => JsonNode.DeepEquals(old, isolated))) quarantine.Add(isolated);
                    full++;
                    continue;
                }
                var copy = (JsonObject)record.DeepClone();
                if (slot != Number(copy["s"]))
                {
                    var bytes = Convert.FromBase64String(Text(copy["b64"]));
                    bytes[0] = (byte)slot;
                    copy["s"] = slot;
                    copy["b64"] = Convert.ToBase64String(bytes);
                }
                if (reason < 16) copy.Remove("waits");
                else if (ParkReason(bag) < 16) copy["waits"] = Math.Max(1, ParkReason(bag));
                used.Add(slot);
                rows.Add(copy);
            }
        if (full > 0)
            SavesRuntime.Log(LogLevel.Warn, $"player-storage: player {player}, key {key}: parked storage full ({rows.Count} stacks); the bytes of {full} more are preserved in quarantine, which /playerstorage release cannot give back");
        merged["records"] = rows;
        merged["slots"] = Math.Max(bags.Select(b => Math.Clamp(Number(b["slots"]), 1, 64)).Max(), used.DefaultIfEmpty(-1).Max() + 1);
        merged["nativeParkReason"] = reason;
        if (reason >= 16) merged["parkReason"] = reason switch
        {
            16 => "requested", 17 => StaleReason, 18 => "locked", 19 => "returned outside Kiln", _ => "held",
        };
        else merged.Remove("parkReason");
        return merged;
    }

    /// <summary>A held bag as the records an admin decides about, and those that only wait (null: none do).</summary>
    internal static (JsonObject Held, JsonObject? Waiting) SplitHeld(JsonObject bag)
    {
        var (held, waiting) = ((JsonObject)bag.DeepClone(), new JsonArray());
        foreach (var record in held["records"]!.AsArray().OfType<JsonObject>().Where(r => r["waits"] is not null).ToArray())
        {
            held["records"]!.AsArray().Remove(record);
            waiting.Add(record);
        }
        if (waiting.Count == 0) return (held, null);
        var reason = waiting.Max(r => r!["waits"] is JsonValue v && v.TryGetValue<int>(out var n) ? Math.Clamp(n, 1, 15) : 1);
        foreach (var record in waiting) record!.AsObject().Remove("waits");
        return (held, new JsonObject { ["slots"] = bag["slots"]!.DeepClone(), ["records"] = waiting, ["refs"] = new JsonObject(), ["nativeParkReason"] = reason });
    }

    internal static void ValidateRecord(byte[] b, int slot)
    {
        if (b.Length < 8 || b[0] != slot || (b[7] & 0xc0) != 0) throw new InvalidDataException("invalid game item record");
        var size = 8 + ((b[7] & 1) != 0 ? 1 : 0) + ((b[7] & 2) != 0 ? 8 : 0) + ((b[7] & 4) != 0 ? 8 : 0)
            + ((b[7] & 8) != 0 ? 4 : 0) + ((b[7] & 16) != 0 ? 2 : 0) + ((b[7] & 32) != 0 ? 5 : 0);
        if (b.Length != size) throw new InvalidDataException("truncated or trailing game item record bytes");
        if (BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(1)) == 0 || BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(5)) == 0)
            throw new InvalidDataException("zero item or count");
    }

    // The primary pair always participates, even when older writers supplied aliases without repeating it.
    internal static IEnumerable<(string Witness, long Revision, long WorldRev)> Pairs(JsonObject pair, long revision)
    {
        yield return (Text(pair["witness"]), revision, Number(pair["worldRev"]));
        if (pair["pairs"] is JsonArray aliases)
            foreach (var a in aliases.OfType<JsonObject>()) yield return (Text(a["witness"]), Number(a["revision"]), Number(a["worldRev"]));
    }

    private IEnumerable<StorageChoice> Candidates(string source, string witness)
    {
        if (ReadOnly) yield break;
        foreach (var (pair, revision) in Entries())
            foreach (var p in Pairs(pair, revision))
            {
                if (p.Witness.Length == 0) continue;
                var view = (JsonObject)pair.DeepClone();
                view["witness"] = p.Witness;
                view["worldRev"] = p.WorldRev;
                yield return new(view, p.Revision, p.Witness == witness, source, !ReferenceEquals(pair, Data["current"]));
            }
    }

    private IEnumerable<(JsonObject Pair, long Revision)> Entries()
    {
        yield return (Data["current"]!.AsObject(), Revision);
        foreach (var pair in Data["history"]!.AsArray().OfType<JsonObject>()) yield return (pair, Number(pair["revision"]));
    }

    internal static bool IsEmptyFallback(JsonObject pair) => pair["emptyFallback"]?.GetValueKind() == JsonValueKind.True;

    internal static bool EmptyBags(JsonObject storages, JsonObject parked) =>
        !storages.Concat(parked).Any(b => b.Value is JsonObject bag && bag["records"] is JsonArray { Count: > 0 });

    private StorageChoice? Best(string source, string witness, bool currentOnly = false) => Candidates(source, witness)
        .TakeWhile(x => !currentOnly || !x.Historical)
        .OrderByDescending(x => x.Paired).ThenByDescending(x => x.Revision).FirstOrDefault();

    internal static StorageChoice? Choose(string witness, PlayerStorageDocument? server, PlayerStorageDocument? client, bool trustClient = true)
    {
        // Pick each side's normal winner first. Skipping a failed pair inside a document could import
        // unrelated older history. An empty fallback on the wire cannot displace the destination's copy.
        var here = server?.Best("server", witness);
        var offer = trustClient ? client?.Best("client", witness) : null;
        if (here is null) return offer;
        if (offer is null) return here;
        var clientWins = here.Paired != offer.Paired ? offer.Paired : offer.Revision > here.Revision;
        if (offer.EmptyFallback)
        {
            // A failed capture may have the same inventory witness as a pre-unequip save. Refusing
            // that capture must not roll a newer destination back to its equipped history. Keep the
            // whole current payload, including other keys. Only an exact current witness or alias pairs.
            if (clientWins && here.Historical && server!.Revision > here.Revision &&
                server.Best("server", witness, currentOnly: true) is { EmptyFallback: false } current)
                return current;
            return here;
        }
        if (clientWins) return offer;
        // Only a match on the carried current payload (including its aliases) can override a failed
        // server winner. Never promote a defeated historical client payload because of the marker.
        return here.EmptyFallback && offer.Paired && !offer.Historical ? offer : here;
    }

    internal void Capture(string witness, uint worldRev, JsonObject storages, JsonObject parked, bool emptyFallback = false)
    {
        if (ReadOnly) throw new InvalidOperationException("future storage document is read-only");
        var old = Data["current"]!.AsObject();
        var equal = IsEmptyFallback(old) == emptyFallback
            && JsonNode.DeepEquals(old["storages"], storages) && JsonNode.DeepEquals(old["parked"], parked);
        if (Text(old["witness"]) == witness && equal && Number(old["worldRev"]) == worldRev) return;
        var revision = Entries().SelectMany(e => Pairs(e.Pair, e.Revision)).Select(p => p.Revision).Append(Revision).Max();
        var next = new JsonObject { ["witness"] = witness, ["worldRev"] = worldRev, ["storages"] = storages.DeepClone(), ["parked"] = parked.DeepClone() };
        if (emptyFallback) next["emptyFallback"] = true;
        if (Text(old["witness"]).Length != 0)
        {
            if (equal)
            {
                var aliases = new JsonArray();
                // A new world save alone does not need another copy of the same witness.
                // After a return, exact revisions can still prove lineage in AcknowledgesAfterReturn.
                var keepRevisions = LatestReturnRevision > 0;
                foreach (var p in Pairs(old, Revision).Distinct())
                    if (keepRevisions || p.Witness != witness) aliases.Add(Alias(p));
                if (aliases.Count != 0) next["pairs"] = aliases;
            }
            else
            {
                var previous = (JsonObject)old.DeepClone();
                previous["revision"] = Revision;
                Data["history"]!.AsArray().Insert(0, previous);
            }
        }
        Data["revision"] = checked(revision + 1);
        Data["current"] = next;
    }

    private static JsonObject Alias((string Witness, long Revision, long WorldRev) p) => new() { ["witness"] = p.Witness, ["revision"] = p.Revision, ["worldRev"] = p.WorldRev };

    private static void Trim(JsonObject data, int historyLimit, HashSet<string> pins)
    {
        var remaining = historyLimit;
        var current = data["current"]!.AsObject();
        if (current["pairs"] is JsonArray aliases)
        {
            var kept = new JsonArray();
            var reserve = data["history"]!.AsArray().Count > 0 && remaining > 0 ? 1 : 0;
            foreach (var a in aliases.OfType<JsonObject>().OrderByDescending(a => Number(a["revision"])).Take(Math.Max(0, remaining - reserve))) kept.Add(a.DeepClone());
            remaining -= kept.Count;
            current["pairs"] = kept;
        }
        var history = new JsonArray();
        foreach (var entry in data["history"]!.AsArray().OfType<JsonObject>())
        {
            if (remaining == 0)
            {
                if (pins.Count == 0) break;
                if (entry[OfferedMark] is null && pins.Remove(HeldId(entry))) history.Add(entry.DeepClone());
                continue;
            }
            var copy = (JsonObject)entry.DeepClone();
            var pairs = Pairs(entry, Number(entry["revision"])).Distinct().OrderByDescending(p => p.Revision).Take(remaining).ToArray();
            if (pairs.Length == 0) continue;
            copy["witness"] = pairs[0].Witness;
            copy["revision"] = pairs[0].Revision;
            copy["worldRev"] = pairs[0].WorldRev;
            copy.Remove("pairs");
            if (pairs.Length > 1) copy["pairs"] = new JsonArray(pairs.Skip(1).Select(p => (JsonNode)Alias(p)).ToArray());
            history.Add(copy);
            remaining -= pairs.Length;
        }
        data["history"] = history;
    }

    private static bool DropOldest(JsonObject data, HashSet<JsonObject> pinned)
    {
        var choices = new List<(long Revision, Action Remove)>();
        if (data["current"]!["pairs"] is JsonArray currentAliases)
            foreach (var alias in currentAliases.OfType<JsonObject>())
            {
                var captured = alias;
                choices.Add((Number(alias["revision"]), () => currentAliases.Remove(captured)));
            }
        var history = data["history"]!.AsArray();
        // The whole newest historical entry is pinned: the character file can still be that pre-write state.
        for (var i = 1; i < history.Count; i++)
        {
            var entry = history[i]!.AsObject();
            if (pinned.Contains(entry)) continue;
            if (entry["pairs"] is JsonArray aliases && aliases.Count > 0)
                foreach (var alias in aliases.OfType<JsonObject>())
                {
                    var captured = alias;
                    choices.Add((Number(alias["revision"]), () => aliases.Remove(captured)));
                }
            choices.Add((Number(entry["revision"]), () =>
            {
                if (entry["pairs"] is JsonArray { Count: > 0 } remaining)
                {
                    var first = remaining[0]!.AsObject();
                    entry["witness"] = first["witness"]?.DeepClone();
                    entry["revision"] = first["revision"]?.DeepClone();
                    entry["worldRev"] = first["worldRev"]?.DeepClone();
                    remaining.RemoveAt(0);
                }
                else history.Remove(entry);
            }));
        }
        if (choices.Count == 0) return false;
        choices.OrderBy(c => c.Revision).First().Remove();
        return true;
    }

    internal string Write(int historyLimit, int maxBytes = MaxBytes) => ReadOnly ? Original! : Fit((JsonObject)Data.DeepClone(), historyLimit, maxBytes);

    /// <summary>Drops the oldest pairs of <paramref name="copy"/>, a copy of this document's data, until it fits.</summary>
    private string Fit(JsonObject copy, int historyLimit, int maxBytes)
    {
        // The carried copy routinely selects 8 of the server's 32 historical pairs.
        // Only byte pressure removes pairs from the requested window.
        Trim(copy, historyLimit, Pins);
        var dropped = 0;
        var json = copy.ToJsonString();
        var bytes = Encoding.UTF8.GetByteCount(json);
        var pinned = bytes > maxBytes && Pins is { Count: > 0 } pins
            ? copy["history"]!.AsArray().OfType<JsonObject>().Where(e => e[OfferedMark] is null && pins.Remove(HeldId(e))).ToHashSet() : [];
        while (bytes > maxBytes && (DropOldest(copy, pinned) || DropOldest(copy, [])))
        {
            dropped++;
            json = copy.ToJsonString();
            bytes = Encoding.UTF8.GetByteCount(json);
        }
        if (bytes > maxBytes) throw new InvalidDataException($"storage current, newest history and quarantine exceed {maxBytes} bytes; previous copy kept");
        if (dropped > 0) SavesRuntime.Log(LogLevel.Info, $"player-storage: {Data["character"]}: trimmed {dropped} old history pairs; {bytes} bytes");
        return json;
    }

    internal static (JsonObject Active, JsonObject Parked) Partition(JsonObject storages, JsonObject parked, IReadOnlyDictionary<string, int> registrations, JsonArray? quarantine = null, uint player = 0)
    {
        var active = new JsonObject();
        var waiting = new JsonObject();
        foreach (var key in storages.Select(x => x.Key).Union(parked.Select(x => x.Key)))
        {
            var beside = parked[key] as JsonObject;
            if (beside is not null && ParkReason(beside) >= 16 && registrations.ContainsKey(key) && SplitHeld(beside) is (var held, { } ready))
            {
                // Its storage is there: what only waited for it goes back, the rest stays held.
                if (held["records"]!.AsArray().Count != 0) waiting[key] = held;
                beside = ready;
            }
            var first = (storages[key] ?? beside)!.AsObject();
            var merged = (JsonObject)first.DeepClone();
            if (storages[key] is JsonObject live && beside is { } overflow)
            {
                // A ready (possibly empty) holder may coexist with explicitly held records of the same key.
                // Never merge those held records into the usable payload just because the registration exists.
                if (overflow["parkReason"] is not null || ParkReason(overflow) >= 16)
                {
                    waiting[key] = overflow.DeepClone();
                    overflow = new JsonObject { ["slots"] = live["slots"]!.DeepClone(), ["records"] = new JsonArray(), ["refs"] = new JsonObject() };
                }
                merged["slots"] = Math.Max(Number(live["slots"]), Number(overflow["slots"]));
                merged["records"] = new JsonArray(live["records"]!.AsArray().Concat(overflow["records"]!.AsArray()).Select(r => r!.DeepClone()).ToArray());
                var refs = live["refs"] as JsonObject ?? new JsonObject();
                var allRefs = (JsonObject)refs.DeepClone();
                if (overflow["refs"] is JsonObject more)
                    foreach (var (name, value) in more)
                        if (!allRefs.ContainsKey(name)) allRefs[name] = value?.DeepClone();
                merged["refs"] = allRefs;
            }
            // A missing definition leaves its original slot usable. After the player fills it, the live
            // and parked bags can both name that slot. Bound them together if both must wait in v1.
            void KeepParked(JsonObject bag)
            {
                if (waiting.ContainsKey(key)) AddParked(waiting, key, bag, storages.Concat(parked), quarantine, player);
                else if (storages[key] is not null && beside is { } previous)
                {
                    bag["nativeParkReason"] = Math.Max(ParkReason(bag), ParkReason(previous));
                    waiting[key] = MergeParked(key, quarantine, player, bag);
                }
                else waiting[key] = bag;
            }
            if (merged["parkReason"] is not null || ParkReason(merged) >= 16 || !registrations.TryGetValue(key, out var slots))
            {
                KeepParked(merged);
                continue;
            }
            var usable = (JsonObject)merged.DeepClone();
            var excess = (JsonObject)merged.DeepClone();
            usable["slots"] = slots;
            // Live records keep their slots. A parked record goes into the live entry only on a slot no live record holds:
            // native rebuilds a LIVE record into its own slot or quarantines it, but finds a free slot for a PARKED one.
            var taken = new HashSet<long>();
            var fits = new List<JsonNode>();
            var rest = new List<JsonNode>();
            var liveCount = storages[key] is JsonObject liveBag ? liveBag["records"]!.AsArray().Count : 0;
            foreach (var (record, index) in merged["records"]!.AsArray().Select((r, i) => (r!, i)))
            {
                var slot = Number(record["s"]);
                if (slot < slots && (index < liveCount ? taken.Add(slot) : !taken.Contains(slot) && taken.Add(slot))) fits.Add(record.DeepClone());
                else rest.Add(record.DeepClone());
            }
            usable["records"] = new JsonArray(fits.ToArray());
            excess["records"] = new JsonArray(rest.ToArray());
            if (merged["refs"] is JsonObject savedRefs)
            {
                usable["refs"] = new JsonObject();
                excess["refs"] = new JsonObject();
                foreach (var (name, index) in savedRefs)
                    (Number(index) < slots ? usable : excess)["refs"]!.AsObject()[name] = index?.DeepClone();
            }
            active[key] = usable;
            if (excess["records"]!.AsArray().Count != 0) KeepParked(excess);
        }
        return (active, waiting);
    }
}
