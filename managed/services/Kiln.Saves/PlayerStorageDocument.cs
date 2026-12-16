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
            Data["history"]!.AsArray().Add(copy);
            foreach (var p in Pairs(pair, revision)) known.Add((p.Witness, p.Revision));
            added++;
        }
        MergeReturns(other);
        return added;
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
        "requested" => 16, "changed elsewhere since this server's copy" => 17, "locked" => 18, "returned outside Kiln" => 19,
        "" => Number(bag["nativeParkReason"]), _ => Math.Max(16, Number(bag["nativeParkReason"])),
    };

    // One parked bag per key in v1. Held entries go first, preserving their slots and refs. Overflow keeps its
    // original bytes in quarantine; rewriting byte0 is permitted only when assigning a record a real free cell.
    internal static JsonObject MergeParked(string key, JsonArray? quarantine, uint player, params JsonObject[] bags)
    {
        var ordered = bags.OrderByDescending(b => ParkReason(b) >= 16).ToArray(); // Stable entry order within each class.
        var merged = (JsonObject)ordered[0].DeepClone();
        var rows = new JsonArray();
        var used = new HashSet<int>();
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
                    SavesRuntime.Log(LogLevel.Warn, $"player-storage: player {player}, key {key}: parked storage full; record bytes preserved in quarantine");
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
                used.Add(slot);
                rows.Add(copy);
            }
        merged["records"] = rows;
        merged["slots"] = Math.Max(bags.Select(b => Math.Clamp(Number(b["slots"]), 1, 64)).Max(), used.DefaultIfEmpty(-1).Max() + 1);
        var reason = bags.Select(ParkReason).Max();
        merged["nativeParkReason"] = reason;
        if (reason >= 16) merged["parkReason"] = reason switch
        {
            16 => "requested", 17 => "changed elsewhere since this server's copy", 18 => "locked", 19 => "returned outside Kiln", _ => "held",
        };
        else merged.Remove("parkReason");
        return merged;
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

    private static void Trim(JsonObject data, int historyLimit)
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
            if (remaining == 0) break;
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

    private static bool DropOldest(JsonObject data)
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

    internal string Write(int historyLimit, int maxBytes = MaxBytes)
    {
        if (ReadOnly) return Original!;
        var copy = (JsonObject)Data.DeepClone();
        // The carried copy routinely selects 8 of the server's 32 historical pairs.
        // Only byte pressure removes pairs from the requested window.
        Trim(copy, historyLimit);
        var dropped = 0;
        var json = copy.ToJsonString();
        var bytes = Encoding.UTF8.GetByteCount(json);
        while (bytes > maxBytes && DropOldest(copy))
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
            var first = (storages[key] ?? parked[key])!.AsObject();
            var merged = (JsonObject)first.DeepClone();
            if (storages[key] is JsonObject live && parked[key] is JsonObject overflow)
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
                if (waiting[key] is JsonObject held)
                    waiting[key] = MergeParked(key, quarantine, player, held, bag);
                else if (storages[key] is not null && parked[key] is JsonObject previous)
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
