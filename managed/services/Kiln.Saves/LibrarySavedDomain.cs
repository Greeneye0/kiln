// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

internal sealed record LibrarySchema(int Version, string Fingerprint);
internal sealed record LibraryIdentity(Guid Id, string Name, string[] FormerNames, bool Retired = false);
internal sealed record LibraryValue(byte[] Bytes, LibraryIdentity[] Entries, Guid[] References);
internal sealed record LibraryMigration(LibrarySchema From, LibrarySchema To, Func<LibraryValue, LibraryValue> Convert);
internal enum LibrarySaveStatus { Stale, Missing, Quarantined, Pending, Incompatible, Refused, Current }

// This is an internal, owner-bound storage protocol. It has no public service registration.
// It operates at explicit recovery points. The writer and staging paths see raw bytes only.
internal sealed partial class LibrarySavedDomain
{
    private const string State = "record", Prior = "prior", Transition = "migration";
    private const int MaxPayload = 256 * 1024;
    private readonly WorldStore _store;
    private readonly string _owner, _name, _world;
    private readonly WeakReference<ModContext> _provider;
    private readonly int _session;
    internal readonly string Scope;
    private static bool Live(WeakReference<ModContext> owner) =>
        owner.TryGetTarget(out var mod) && mod is { Alive: true, Unloading: false };
    private bool Active
    {
        get
        {
            // All access to the world's mutable bundles, including recovery, is serialized on tick.
            Services.RequireTickThread(nameof(LibrarySavedDomain));
            return _store.Session == _session && _store.WorldId == _world && Live(_provider);
        }
    }
    private WorldStore.Bundle? Bundle => Active ? _store.FindBundle(Scope) : null;

    private sealed record Document(int Format, string World, string Owner, string Domain, LibrarySchema Schema, LibraryValue Data,
        int Count, string History, string? Protocol);
    private sealed record MigrationReceipt(LibrarySchema From, LibrarySchema To, string Before, string After, uint Revision, uint Unix);

    private static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 12,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
    };

    internal LibrarySavedDomain(WorldStore store, ModContext provider, string name, ILibraryEffectProof? evidence = null)
    {
        Services.RequireTickThread(nameof(LibrarySavedDomain));
        var owner = provider.Info.Id;
        if (!Name(owner) || !Name(name)) throw new ArgumentException("A library domain needs a stable owner and local name.");
        if (store.WorldId is not { } world || !Guid.TryParse(world, out var id) || id == Guid.Empty)
            throw new InvalidOperationException("A persistent world is required.");
        _store = store;
        _provider = new(provider);
        _world = world;
        _owner = owner;
        _name = name;
        _session = store.Session;
        _evidence = evidence;
        Scope = LibraryProvenance.Prefix + owner + "/" + name;
    }

    private static bool Name(string? text) => text is { Length: > 0 and <= 64 } && char.IsAsciiLetterOrDigit(text[0])
        && text.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_' or '.');

    private static bool Qualified(string? text) => text?.Split(':') is [var owner, var local] && Name(owner) && Name(local);
    private static bool Fingerprint(string? value) => value is { Length: 64 } && value.All(c => char.IsAsciiHexDigitLower(c));
    private static bool Schema(LibrarySchema? schema) => schema is { Version: > 0 } && Fingerprint(schema.Fingerprint);
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static T? Parse<T>(string? text) where T : class
    {
        if (text is not { Length: > 0 and <= 2 * 1024 * 1024 }) return null;
        try { return JsonSerializer.Deserialize<T>(text, Json); }
        catch (JsonException) { return null; }
    }
    private static WorldStore.Slot Encoded<T>(T value) => new() { Json = JsonSerializer.Serialize(value, Json) };

    private static bool Valid(LibraryValue? data)
    {
        if (data is not { Bytes.Length: <= MaxPayload, Entries.Length: <= 1024, References.Length: <= 8192 }) return false;
        var ids = new Dictionary<Guid, LibraryIdentity>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.Entries)
        {
            if (item is not { FormerNames.Length: <= 32 } || item.Id == Guid.Empty || !ids.TryAdd(item.Id, item)
                || !Qualified(item.Name) || !names.Add(item.Name)) return false;
            var prefix = item.Name[..(item.Name.IndexOf(':') + 1)];
            foreach (var alias in item.FormerNames)
                if (!Qualified(alias) || !alias.StartsWith(prefix, StringComparison.Ordinal) || !names.Add(alias)) return false;
            if (names.Count > 4096) return false;
        }
        return data.References.All(id => ids.TryGetValue(id, out var item) && !item.Retired);
    }

    // Names are permanently reserved within a domain. A rename retains the original
    // consumer namespace and identity. A retired product can never become a new one.
    private static bool Preserved(LibraryValue prior, LibraryValue next)
    {
        var byId = next.Entries.ToDictionary(item => item.Id);
        foreach (var row in prior.Entries)
        {
            if (!byId.TryGetValue(row.Id, out var item) || row.Retired && (!item.Retired || row.Name != item.Name)) return false;
            var names = item.FormerNames.ToHashSet(StringComparer.Ordinal);
            if (!row.FormerNames.All(names.Contains)) return false;
            if (row.Name != item.Name && (!names.Contains(row.Name) ||
                !item.Name.StartsWith(row.Name[..(row.Name.IndexOf(':') + 1)], StringComparison.Ordinal))) return false;
        }
        return true;
    }

    private Document? Decode(string? raw)
    {
        var row = Parse<Document>(raw);
        return row is { Format: 1 } && row.World == _world && row.Owner == _owner && row.Domain == _name
            && row.Count is >= 0 and <= ReceiptLimit && Fingerprint(row.History)
            && Schema(row.Schema) && Valid(row.Data) ? row : null;
    }

    internal LibrarySaveStatus Initialize(LibrarySchema schema, LibraryValue data)
    {
        if (!Active) return LibrarySaveStatus.Stale;
        if (!Schema(schema) || !Valid(data) || !_store.CanStartLibraryDomain(Scope)) return LibrarySaveStatus.Refused;
        if (_evidence != null && (!Qualified(_evidence.Protocol) ||
            !_evidence.Protocol.StartsWith(_owner + ":", StringComparison.Ordinal))) return LibrarySaveStatus.Refused;
        var row = Encoded(new Document(1, _world, _owner, _name, schema, data, 0, EmptyHistory, _evidence?.Protocol));
        if (!Active) return LibrarySaveStatus.Stale;
        _store.GetBundleRaw(Scope, LibraryProvenance.Authority).Keys.Add(State, row);
        return LibrarySaveStatus.Pending;
    }

    private LibrarySaveStatus Inspect(out Document? row, out WorldStore.Header stamp)
    {
        row = null;
        stamp = default;
        if (!Active) return LibrarySaveStatus.Stale;
        if (Bundle is not { } bundle) return LibrarySaveStatus.Missing;
        if (bundle.Keys.ContainsKey(LibraryProvenance.Hold)) return LibrarySaveStatus.Quarantined;
        if (Decode(bundle.Keys.GetValueOrDefault(State)?.Json) is not { } record) return LibrarySaveStatus.Incompatible;
        if (record.Protocol != _evidence?.Protocol) return LibrarySaveStatus.Quarantined;
        if (!Inventory(bundle, record, out var receipts, out var intent)) return LibrarySaveStatus.Incompatible;
        if (intent is not null) return LibrarySaveStatus.Pending;
        if (_store.ConfirmLibraryBundle(bundle) is not { } pair) return LibrarySaveStatus.Pending;
        if (!Proven(bundle, pair, receipts)) return LibrarySaveStatus.Quarantined;
        row = record;
        stamp = pair;
        return LibrarySaveStatus.Current;
    }

    internal LibrarySaveStatus Read(LibrarySchema schema, out LibraryValue? value)
    {
        value = null;
        var status = Inspect(out var row, out _);
        if (status != LibrarySaveStatus.Current) return status;
        if (row!.Schema != schema) return LibrarySaveStatus.Incompatible;
        value = row.Data;
        return LibrarySaveStatus.Current;
    }

    internal LibrarySaveStatus Migrate(LibrarySchema target, params LibraryMigration[] steps)
    {
        var status = Inspect(out var row, out var stamp);
        if (status != LibrarySaveStatus.Current) return status;
        if (row!.Schema == target) return LibrarySaveStatus.Current;
        if (!Schema(target) || target.Version <= row.Schema.Version || steps is not { Length: > 0 and <= 32 })
            return LibrarySaveStatus.Incompatible;
        var plan = steps.ToArray();
        var expected = row.Schema;
        foreach (var step in plan)
        {
            if (step is null || step.Convert is null || !Schema(step.To) || step.From != expected ||
                step.To.Version != expected.Version + 1) return LibrarySaveStatus.Incompatible;
            expected = step.To;
        }
        if (expected != target) return LibrarySaveStatus.Incompatible;
        var bundle = Bundle!;
        var prior = bundle.Keys[State].Json!;
        if (!_store.LibraryMigrations.Add(Scope)) return LibrarySaveStatus.Refused;
        try
        {
            // A callback can mutate even its input arrays. Validate against a separate
            // decoded copy and publish only the complete result after every step succeeds.
            var next = row;
            foreach (var step in plan)
            {
                var copy = Parse<LibraryValue>(JsonSerializer.Serialize(next.Data, Json))!;
                LibraryValue proposed;
                try { proposed = step.Convert(copy); }
                catch (Exception) { return LibrarySaveStatus.Refused; }
                // A conversion can itself close the world or start unloading its provider.
                // Never call another step from that instance, even under a matching id.
                if (Bundle != bundle) return LibrarySaveStatus.Stale;
                if (!Valid(proposed) || !Preserved(next.Data, proposed)) return LibrarySaveStatus.Refused;
                next = next with { Schema = step.To, Data = Parse<LibraryValue>(JsonSerializer.Serialize(proposed, Json))! };
            }
            if (Bundle != bundle || bundle.Keys.GetValueOrDefault(State)?.Json != prior ||
                Inspect(out _, out var current) != LibrarySaveStatus.Current || current != stamp)
                return LibrarySaveStatus.Stale;
            var revised = Encoded(next);
            var receipt = Encoded(new MigrationReceipt(row.Schema, target, Hash(prior), Hash(revised.Json!), stamp.Revision, stamp.Unix));
            bundle.Keys[Prior] = new() { Json = prior };
            bundle.Keys[Transition] = receipt;
            bundle.Keys[State] = revised;
            return LibrarySaveStatus.Pending;
        }
        finally { _store.LibraryMigrations.Remove(Scope); }
    }
}

internal sealed unsafe partial class WorldStore
{
    private HashSet<string>? _libraryMigrations;
    internal HashSet<string> LibraryMigrations => _libraryMigrations ??= new(StringComparer.Ordinal);
}
