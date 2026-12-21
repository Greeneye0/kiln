// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json;

namespace Kiln;

/// <summary>Per-character bundles and save receipts for independent owned entity records.</summary>
internal sealed class OwnedRecordStore(WorldStore world)
{
    internal const string Service = "kiln.owned-entities";
    private const string StateScope = ServiceCharacters.Prefix + Service + "/state";
    private const string UncertainKey = "unmatchedWorldSave";
    private const string ScopeOwner = "kiln:owned-entities";
    private const int Schema = 1, MaxDefinition = 128, MaxDisplayName = 128, MaxPayload = 8192;
    private static readonly JsonDocumentOptions PayloadOptions = new() { MaxDepth = 16, AllowDuplicateProperties = false };

    private readonly Dictionary<(CharacterKey Owner, Guid Id), Pending> _pending = [];
    private readonly Dictionary<uint, Batch> _staged = [];

    internal bool Unmatched => world.FindBundle(StateScope)?.Keys.ContainsKey(UncertainKey) == true;

    // Reconciliation checks the same claim before and after reading the body every step.
    // Keep only active lookups warm. A write replaces the JSON string, even for a deletion.
    internal sealed class ActiveRecord(OwnedRestoreKey key, string definition)
    {
        internal string Definition { get; } = definition;
        private readonly string _scope = ServiceCharacters.Scope(Service, key.Owner);
        private readonly string _name = key.Id.ToString("N");
        private string? _json;
        private OwnedEntityRecord? _record;

        internal OwnedEntityRecord? Current(WorldStore store, string mod)
        {
            if (!InNamespace(Definition, mod)) return null;
            var json = store.FindBundle(_scope)?.Keys.GetValueOrDefault(_name)?.Json;
            if (_record?.Session == store.Session && ReferenceEquals(json, _json)) return _record;
            _record = store.OwnedRecords.Read(key.Owner, key.Id, json) is { Deleted: false } data &&
                data.Record.Definition == Definition ? data.Record : null;
            _json = json;
            return _record;
        }
    }

    internal void OnLoad(DataMatch match)
    {
        // An older sidecar may predate a creation or deletion. Carry the refusal across subsequent saves, which
        // would otherwise make that older fallback appear exact on the next restart.
        if (match == DataMatch.Older)
            world.GetBundleRaw(StateScope, ScopeOwner).Keys[UncertainKey] = new WorldStore.Slot { Json = "true" };
    }

    internal IReadOnlyList<OwnedEntityRecord> For(CharacterKey owner, string mod)
    {
        CheckCharacter(owner);
        var records = new List<OwnedEntityRecord>();
        if (world.FindBundle(ServiceCharacters.Scope(Service, owner)) is not { } bundle) return records;
        foreach (var (key, slot) in bundle.Keys)
            if (Guid.TryParseExact(key, "N", out var id) && id != Guid.Empty &&
                Read(owner, id, slot.Json) is { Deleted: false } data && InNamespace(data.Record.Definition, mod))
                records.Add(data.Record);
        return records;
    }

    internal OwnedEntityRecord? Find(CharacterKey owner, Guid id, string mod)
    {
        CheckCharacter(owner);
        if (id == Guid.Empty) return null;
        var bundle = world.FindBundle(ServiceCharacters.Scope(Service, owner));
        return Read(owner, id, bundle?.Keys.GetValueOrDefault(id.ToString("N"))?.Json) is { Deleted: false } data &&
            InNamespace(data.Record.Definition, mod) ? data.Record : null;
    }

    /// <summary>What Create answers when it creates nothing: a record with an empty id and revision 0, its receipt complete
    /// with null.</summary>
    internal static OwnedEntityChange NotCreated(CharacterKey owner, string definition, string displayName, uint payloadVersion,
        string payloadJson, bool desiredPresence) =>
        new(new OwnedEntityRecord(Guid.Empty, owner, definition, displayName, payloadVersion, payloadJson, desiredPresence, 0),
            Task.FromResult<OwnedEntityReceipt?>(null));

    // In Create, Update and Delete, retired is the calling instance when it is the retired one: after every check, its write
    // gives way to a reload of the mod that already runs (WorldStore.RetiredMayWrite).
    internal OwnedEntityChange Create(CharacterKey owner, string mod, string definition, string displayName,
        uint payloadVersion, string payloadJson, bool desiredPresence, ModContext? retired = null)
    {
        CheckWritable();
        CheckCharacter(owner);
        if (!ValidDefinition(definition) || !InNamespace(definition, mod))
            throw new ArgumentException("an owned entity definition is a Kiln ID in the calling mod's namespace", nameof(definition));
        var name = CheckName(displayName);
        CheckPayload(payloadVersion, payloadJson);
        if (retired is not null && !WorldStore.RetiredMayWrite("OwnedEntityRecords.Create", retired))
            return NotCreated(owner, definition, displayName, payloadVersion, payloadJson, desiredPresence);
        var bundle = world.GetBundleRaw(ServiceCharacters.Scope(Service, owner), ScopeOwner);
        Guid id;
        do { id = Guid.NewGuid(); } while (bundle.Keys.ContainsKey(id.ToString("N")));
        var record = new OwnedEntityRecord(id, owner, definition, name, payloadVersion, payloadJson, desiredPresence, 1)
        {
            Session = world.Session,
        };
        return Write(bundle, record, deleted: false);
    }

    internal OwnedEntityChange? Update(OwnedEntityRecord expected, string mod, string displayName, uint payloadVersion,
        string payloadJson, bool desiredPresence, ModContext? retired = null)
    {
        CheckWritable();
        if (Current(expected, mod) is not { } found || payloadVersion < found.Record.PayloadVersion) return null;
        var name = CheckName(displayName);
        CheckPayload(payloadVersion, payloadJson);
        if (retired is not null && !WorldStore.RetiredMayWrite("OwnedEntityRecords.Update", retired)) return null;
        return Write(found.Bundle, found.Record with
        {
            DisplayName = name, PayloadVersion = payloadVersion, PayloadJson = payloadJson,
            DesiredPresence = desiredPresence, Revision = found.Record.Revision + 1,
        }, deleted: false);
    }

    internal OwnedEntityChange? Delete(OwnedEntityRecord expected, string mod, ModContext? retired = null)
    {
        CheckWritable();
        if (Current(expected, mod) is not { } found) return null;
        if (retired is not null && !WorldStore.RetiredMayWrite("OwnedEntityRecords.Delete", retired)) return null;
        return Write(found.Bundle, found.Record with
        {
            PayloadJson = "null", DesiredPresence = false, Revision = found.Record.Revision + 1,
        }, deleted: true);
    }

    private (WorldStore.Bundle Bundle, OwnedEntityRecord Record)? Current(OwnedEntityRecord expected, string mod)
    {
        if (expected.Session != world.Session || expected.Owner.IsNone || expected.Owner.IsAccountOnly || expected.Id == Guid.Empty ||
            world.FindBundle(ServiceCharacters.Scope(Service, expected.Owner)) is not { } bundle ||
            Read(expected.Owner, expected.Id, bundle.Keys.GetValueOrDefault(expected.Id.ToString("N"))?.Json) is not { Deleted: false } current ||
            current.Record.Revision != expected.Revision || current.Record.Revision == ulong.MaxValue ||
            !InNamespace(current.Record.Definition, mod)) return null;
        return (bundle, current.Record);
    }

    private OwnedEntityChange Write(WorldStore.Bundle bundle, OwnedEntityRecord record, bool deleted)
    {
        var json = Encode(record, deleted);
        bundle.Keys[record.Id.ToString("N")] = new WorldStore.Slot { Json = json };
        var key = (record.Owner, record.Id);
        if (_pending.Remove(key, out var previous)) previous.Supersede();
        var pending = new Pending(record, json, deleted);
        _pending[key] = pending;
        return new OwnedEntityChange(record, pending.Source.Task);
    }

    private void CheckWritable()
    {
        if (Unmatched) throw new InvalidOperationException("the owned entity sidecar did not match the world file; restore a matching world backup and sidecar before changing records");
    }

    private static void CheckCharacter(CharacterKey owner)
    {
        if (owner.IsNone || owner.IsAccountOnly)
            throw new ArgumentException("an owned entity needs a character (account and character ID)", nameof(owner));
    }

    internal static bool InNamespace(string definition, string mod) =>
        definition.Length > mod.Length && definition[mod.Length] == ':' && definition.StartsWith(mod, StringComparison.Ordinal);

    internal static bool ValidDefinition(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxDefinition) return false;
        var colon = id.IndexOf(':');
        return colon > 0 && colon < id.Length - 1 && id.LastIndexOf(':') == colon &&
            id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.' or '~' or ':');
    }

    private static string CheckName(string displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        var name = displayName.Trim();
        if (name.Length > MaxDisplayName)
            throw new ArgumentException($"an owned entity display name is at most {MaxDisplayName} characters", nameof(displayName));
        return name;
    }

    private static void CheckPayload(uint payloadVersion, string payloadJson)
    {
        if (payloadVersion == 0) throw new ArgumentOutOfRangeException(nameof(payloadVersion));
        ArgumentNullException.ThrowIfNull(payloadJson);
        if (!PayloadFits(payloadJson))
            throw new ArgumentException($"an owned entity payload is at most {MaxPayload} UTF-8 bytes", nameof(payloadJson));
        try { using var doc = JsonDocument.Parse(payloadJson, PayloadOptions); }
        catch (JsonException e) { throw new ArgumentException("an owned entity payload needs valid JSON with unique property names and at most 16 nested levels", nameof(payloadJson), e); }
    }

    private static bool PayloadFits(string payload) =>
        payload.Length <= MaxPayload && Encoding.UTF8.GetByteCount(payload) <= MaxPayload;

    private (OwnedEntityRecord Record, bool Deleted)? Read(CharacterKey owner, Guid id, string? json)
    {
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = PayloadOptions.MaxDepth + 1 });
            var root = doc.RootElement;
            if (root.GetProperty("schema").GetInt32() != Schema) return null;
            var definition = root.GetProperty("definition").GetString();
            var displayName = root.GetProperty("displayName").GetString();
            var version = root.GetProperty("payloadVersion").GetUInt32();
            var payload = root.GetProperty("payload").GetRawText();
            var presence = root.GetProperty("desiredPresence").GetBoolean();
            var revision = root.GetProperty("revision").GetUInt64();
            var deleted = root.GetProperty("deleted").GetBoolean();
            if (!ValidDefinition(definition) || string.IsNullOrWhiteSpace(displayName) ||
                displayName.Length > MaxDisplayName || version == 0 || !PayloadFits(payload) || revision == 0) return null;
            return (new OwnedEntityRecord(id, owner, definition!, displayName, version, payload, presence, revision)
            {
                Session = world.Session,
            }, deleted);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            // An unknown or unreadable record keeps its original slot, including its ID.
            return null;
        }
    }

    private static string Encode(OwnedEntityRecord record, bool deleted)
    {
        var output = new System.Buffers.ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(output);
        writer.WriteStartObject();
        writer.WriteNumber("schema", Schema);
        writer.WriteString("definition", record.Definition);
        writer.WriteString("displayName", record.DisplayName);
        writer.WriteNumber("payloadVersion", record.PayloadVersion);
        writer.WritePropertyName("payload");
        writer.WriteRawValue(record.PayloadJson, skipInputValidation: true); // validated before creating the slot
        writer.WriteBoolean("desiredPresence", record.DesiredPresence);
        writer.WriteNumber("revision", record.Revision);
        writer.WriteBoolean("deleted", deleted);
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    // Staging and current changes are tick-thread state. Only a prepared immutable batch goes to the writer.
    internal Batch? Stage(uint generation, string worldId, IReadOnlyList<(string Scope, byte[] Data)> bundles)
    {
        if (_staged.Remove(generation, out var previous)) previous.Finish(0);
        foreach (var old in _staged.Keys.OrderDescending().Skip(3).ToArray())
            if (_staged.Remove(old, out var stale)) stale.Finish(0);
        if (_pending.Count == 0) return null;
        foreach (var key in _pending.Where(kv => kv.Value.Source.Task.IsCompleted).Select(kv => kv.Key).ToArray())
            _pending.Remove(key);
        if (_pending.Count == 0) return null;
        var byScope = _pending.Values.ToLookup(p => ServiceCharacters.Scope(Service, p.Record.Owner), StringComparer.Ordinal);
        var included = new List<Pending>();
        foreach (var (scope, bytes) in bundles)
        {
            if (!byScope.Contains(scope)) continue;
            using var document = JsonDocument.Parse(bytes);
            var keys = document.RootElement.GetProperty("keys");
            foreach (var pending in byScope[scope])
                if (keys.TryGetProperty(pending.Record.Id.ToString("N"), out var slot) &&
                    string.Equals(slot.GetRawText(), pending.Json, StringComparison.Ordinal))
                    included.Add(pending);
        }
        if (included.Count == 0) return null;
        var batch = new Batch(worldId, generation, included.ToArray());
        _staged.Add(generation, batch);
        return batch;
    }

    internal Batch? Commit(uint generation)
    {
        _staged.Remove(generation, out var batch);
        foreach (var old in _staged.Keys.Where(g => g < generation).ToArray())
            if (_staged.Remove(old, out var stale)) stale.Finish(0);
        return batch;
    }

    internal void Clear()
    {
        foreach (var pending in _pending.Values) pending.Source.TrySetResult(null);
        foreach (var batch in _staged.Values) batch.Finish(0);
        _pending.Clear();
        _staged.Clear();
    }

    internal sealed class Batch
    {
        private readonly string _worldId;
        private readonly uint _generation;
        private readonly Pending[] _changes;

        internal Batch(string worldId, uint generation, Pending[] changes)
        {
            (_worldId, _generation, _changes) = (worldId, generation, changes);
            foreach (var change in changes) change.Hold();
        }

        internal void Finish(uint worldUnix)
        {
            foreach (var change in _changes) change.Release(_worldId, _generation, worldUnix);
        }
    }

    internal sealed class Pending(OwnedEntityRecord record, string json, bool deleted)
    {
        internal readonly TaskCompletionSource<OwnedEntityReceipt?> Source = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal OwnedEntityRecord Record { get; } = record;
        internal string Json { get; } = json;
        private readonly object _gate = new();
        private int _holds;
        private bool _superseded;

        internal void Hold()
        {
            lock (_gate) _holds++;
        }

        internal void Release(string worldId, uint generation, uint worldUnix)
        {
            lock (_gate)
            {
                _holds--;
                if (worldUnix != 0)
                    Source.TrySetResult(new OwnedEntityReceipt(worldId, Record.Owner, Record.Id, Record.Revision, generation, worldUnix, deleted));
                else if (_superseded && _holds == 0)
                    Source.TrySetResult(null);
            }
        }

        internal void Supersede()
        {
            lock (_gate)
            {
                _superseded = true;
                if (_holds == 0) Source.TrySetResult(null);
            }
        }
    }
}
