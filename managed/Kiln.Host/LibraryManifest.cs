// SPDX-License-Identifier: MIT
// Shared by the host and SDK. Only validated, normalized values leave this reader. No mod code is loaded here.
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kiln.Host;

internal sealed record LibraryMember(string Id, string Owner, string Kind, SemVersion? Version, VersionRange? Range,
    int Major, string Canonical, string Fingerprint, JsonElement Definition, bool Optional)
{
    internal string Role => Definition.GetProperty("role").GetString()!;
    internal string Effect => Definition.GetProperty("effect").GetString()!;
    internal string[] Modes => Definition.TryGetProperty("modes", out var modes) && modes.ValueKind == JsonValueKind.Array
        ? modes.EnumerateArray().Select(m => m.GetString()!).ToArray() : [];
    internal bool HasMode(string mode) => Definition.TryGetProperty("modes", out var modes) && modes.ValueKind == JsonValueKind.Array
        && modes.EnumerateArray().Any(m => m.ValueEquals(mode));

    internal string? Mismatch(Manifest importer, Manifest? provider)
    {
        var want = $"{importer.Id} {importer.Version} needs {Id} ({Kind} {Range}, {Role}/world)";
        if (provider is null) return $"MissingDependency: {want}, {Owner} absent. Install a compatible provider.";
        var actual = provider.Libraries?.Provides.GetValueOrDefault(Id);
        var found = $"{provider.Id} {provider.Version}";
        if (actual is null) return $"ContractMismatch: {want}, {found} has no such member. Update the integration or provider.";
        found += $" supplies {actual.Kind} {actual.Version}";
        if (actual.Major != Major || !Range!.Satisfies(actual.Version!.Value))
            return $"RangeMismatch: {want}, {found}. Choose a compatible version.";
        if (actual.Fingerprint == Fingerprint && actual.Canonical == Canonical) return null;
        return $"ContractMismatch: {want}, {found} with different {Difference(actual)}. Update the integration or provider.";
    }

    internal string Difference(LibraryMember actual)
    {
        using var expected = JsonDocument.Parse(Canonical);
        using var observed = JsonDocument.Parse(actual.Canonical);
        return expected.RootElement.EnumerateObject().Select(p => p.Name)
            .Union(observed.RootElement.EnumerateObject().Select(p => p.Name)).Order(StringComparer.Ordinal)
            .FirstOrDefault(k => !expected.RootElement.TryGetProperty(k, out var a)
                || !observed.RootElement.TryGetProperty(k, out var b) || a.GetRawText() != b.GetRawText()) ?? "shape";
    }
}

/// <summary>A requirement on a different process. Never adds a local dependency, key or execution grant.</summary>
internal sealed record LibraryPeer(string Id, VersionRange Range, string Protocol, int Wire,
    IReadOnlyList<LibraryMember> Members)
{
    internal string? Mismatch(Manifest authority, Manifest? client)
    {
        var need = $"{authority.Id} {authority.Version} needs client {Id} {Range} for {Protocol} wire {Wire}";
        if (client is null || client.Id != Id || client.Side == ManifestSide.Server)
            return $"MissingDependency: {need}. Install and enable the client package and its dependencies.";
        var found = $"{client.Id} {client.Version}";
        if (!Range.Satisfies(client.ParsedVersion))
            return $"RangeMismatch: {need}, found {found}. Install a matching client release.";
        var wire = client.Libraries?.Protocols.GetValueOrDefault(Protocol) ?? 0;
        if (wire != Wire)
            return $"ContractMismatch: {need}, {found} declares {(wire == 0 ? "no protocol" : $"wire {wire}")}. Update the client integration.";
        return Members.Select(m => m.Mismatch(authority, client)).FirstOrDefault(reason => reason is not null);
    }
}

internal sealed record LibraryNumber(string Registry, string Entry, string Field, SemVersion Version,
    int Minimum, int Maximum, int Fallback, string Ops, string Applies, string? Contributor, string? Key, bool Effective)
{
    internal string? DataPack { get; init; }

    // The alphabet excludes separators. Pin only the implementation's declared inputs.
    internal string Pin => string.Create(CultureInfo.InvariantCulture,
        $"{Registry}|{Entry}|{Field}|{Version}|int|{Minimum}|{Maximum}|{Fallback}|{Ops}|{Applies}|{Contributor}|{Key}|{(Effective ? "effective" : "accepted")}")
        + (DataPack is null ? "" : "|pack:" + DataPack);
    internal bool Compatible(SemVersion active) => active.Major == Version.Major
        && (Version.Major != 0 || active.Minor == Version.Minor) && active.CompareTo(Version) >= 0;

    internal bool DeclaredBy(string owner, JsonElement registry)
    {
        static JsonElement Get(JsonElement obj, string name) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var found) ? found : default;
        static string? Text(JsonElement v) => v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static int? Integer(JsonElement v) => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
        var field = Get(Get(registry, "fields"), Field);
        var applies = Get(field, "applies");
        var backend = Get(registry, "backend");
        var version = Text(Get(registry, "version"));
        return Integer(Get(registry, "registrySchema")) == 1 && Text(Get(registry, "registry")) == Registry
            && Text(Get(registry, "declaredBy")) == owner && (backend.ValueKind == JsonValueKind.Undefined || Text(backend) == "kiln")
            && version is not null && SemVersion.TryParse(version, out var active) && active.ToString() == version
            && Regex.IsMatch(version, @"\A[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}\z") && Compatible(active)
            && Text(Get(field, "type")) == "int" && Integer(Get(field, "min")) == Minimum
            && Integer(Get(field, "max")) == Maximum && Integer(Get(field, "default")) == Fallback
            && Text(Get(field, "ops")) == Ops && Text(applies.ValueKind == JsonValueKind.Undefined ? Get(registry, "applies") : applies) == Applies
            && Integer(Get(Get(Get(registry, "entries"), Entry), Field)) is { } n && n >= Minimum && n <= Maximum;
    }
}

/// <summary>Evidence for a specific target. A manifest or version alone never grants a binding.</summary>
internal sealed record LibraryTarget(SemVersion Api, int Format, int Binding, bool AllowTestMutations = false,
    bool HasObservationDriver = false, bool HasNumberReader = false, bool AllowTestPeers = false)
{
    internal static readonly LibraryTarget Fixture = new(SemVersion.Parse(LibraryManifest.FixtureApi), 1, 1);
    internal string? BindingPin { get; init; }
    internal bool AllowTestProviders { get; init; }
    // A test host may supply its own service instance. A package cannot provide
    // a path, select another assembly or opt its host into product queries.
    internal Assembly? BlockService { get; init; }
    // Host-verified Kiln.Hooks assembly for gameFunction providers using checked adapters.
    internal Assembly? HooksService { get; init; }
    // Only the live runtime needs a core table. Offline checking and TestKit have no running core.
    internal bool MissingGameRegistry { get; init; }

    // Every 0.2.0 build stamped Kiln's assemblies 0.2.0.0, so an unchanged 0.x library names
    // exactly this identity for Kiln.Blocks or Kiln.Hooks.
    internal static readonly Version LegacyServiceReference = new(0, 2, 0, 0);

    /// <summary>Whether a library's own reference to Kiln.Blocks or Kiln.Hooks may bind to the host's
    /// <paramref name="service"/>, compared by the service's real assembly version. The exact identity binds as
    /// it always has; the target, format and binding of that case are the resolver's and loader's checks.
    /// Kiln's assembly versions follow the product (X.Y.Z.0) and its API only grows within a major, so across
    /// releases a verified 1.x service also takes the legacy 0.2.0.0 of an unchanged 0.x library, or the
    /// reference of a library compiled with an earlier 1.x release. Both need a qualified stable 1.x target
    /// with format 1, binding 1 and the local pin. A later release than the service, another major, another
    /// 0.x identity and version data Kiln never stamps (a revision, or a missing component) never cross.
    /// The mod API, a manifest range and the version a package was built for play no part here.</summary>
    internal static bool ServiceReferenceMatches(Version requested, Version? service, LibraryTarget? target)
    {
        if (service is null || !Complete(requested) || !Complete(service)) return false;
        if (service == requested) return true;
        return target is not null && ProductReference(service) && service.Major == LibraryManifest.LastBindingMajor &&
            CarriesServiceReferences(target) &&
            (requested == LegacyServiceReference ||
             (ProductReference(requested) && requested.Major == service.Major && requested < service));
    }

    private static bool Complete(Version version) => version.Build >= 0 && version.Revision >= 0;
    private static bool ProductReference(Version version) => Complete(version) && version.Revision == 0;

    // A qualified installed 1.x target: stable 1.x API, format 1, binding 1 and the local binding pin.
    private static bool CarriesServiceReferences(LibraryTarget target) =>
        target.Format == 1 && target.Binding == 1 && target.BindingPin == LibraryManifest.LocalPin &&
        target.Api.Major == LibraryManifest.LastBindingMajor && LibraryManifest.QualifiedRuntimeApi(target.Api);

    internal static string? BlockRefusal(Version? requested, LibraryTarget? target) =>
        ServiceRefusal(requested, target, target?.BlockService, "Kiln.Blocks", "product queries");

    internal static string? HooksRefusal(Version? requested, LibraryTarget? target) =>
        ServiceRefusal(requested, target, target?.HooksService, "Kiln.Hooks", "game function adapters");

    private static string? ServiceRefusal(Version? requested, LibraryTarget? target, Assembly? assembly,
        string name, string use)
    {
        if (requested is null) return null;
        var service = HostService(assembly, name);
        if (service is not null && ServiceReferenceMatches(requested, service, target)) return null;
        var refusal = $"Unavailable: {name} {requested} {use} require the matching host service.";
        // A library compiled with a later 1.x release than this host's service. Its apiVersion can still be a
        // binding floor, so say which host it needs.
        if (service is not null && ProductReference(requested) && requested.Major == LibraryManifest.LastBindingMajor &&
            (service.Major != requested.Major || requested > service))
        {
            var release = requested.ToString(3);
            return refusal + $" A library compiled with Kiln {release} needs a verified Kiln {release} or later " +
                $"{requested.Major}.x host, even when its apiVersion is {LibraryManifest.LocalApi} or {LibraryManifest.GameFunctionApi}. " +
                $"This host provides {name} {service}. Update Kiln and restart, or rebuild the library with the oldest Kiln it supports.";
        }
        return refusal + " Use a qualified target and restart.";
    }

    // The 1.x host, projection and services must be from the same product. AssemblyVersion alone
    // cannot distinguish a release from its release candidate. The source revision after '+' can differ.
    internal static SemVersion? ProductVersion(Assembly assembly)
    {
        var rows = assembly.GetCustomAttributes<AssemblyInformationalVersionAttribute>().Take(2).ToArray();
        var text = rows.Length == 1 ? rows[0].InformationalVersion?.Split('+')[0] : null;
        return SemVersion.TryParse(text, out var version) && version.ToString() == text ? version : null;
    }

    internal static bool SameProduct(Assembly host, Assembly component) =>
        host.GetName().Version is { Revision: 0 } version && component.GetName().Version == version &&
        ProductVersion(host) is { } product && product.Release.ToString() == version.ToString(3) &&
        ProductVersion(component) == product;

    private static Version? HostService(Assembly? assembly, string name)
    {
        var host = typeof(LibraryTarget).Assembly;
        if (assembly is not { IsCollectible: false, IsDynamic: false } ||
            assembly.GetName() is not { Name: var simple, Version: { } version } || simple != name ||
            AssemblyLoadContext.GetLoadContext(assembly) != AssemblyLoadContext.GetLoadContext(host)) return null;
        if (version.Major == 0 && host.GetName().Version?.Major == 0) return version;
        return version.Major == LibraryManifest.LastBindingMajor && SameProduct(host, assembly) ? version : null;
    }

    internal static string? Refusal(Manifest manifest, SemVersion actual, LibraryTarget? target, bool selectingFiles = false,
        ManifestSide process = ManifestSide.Server)
    {
        if (manifest.Libraries is not { } libraries) return null;
        var exactApi = actual.ToString();
        if (target is null || target.Api.ToString() != exactApi || target.Format != 1 || target.Binding != libraries.Binding ||
            target.BindingPin != libraries.BindingPin ||
            (libraries.BindingPin == LibraryManifest.LocalPin
                ? !LibraryManifest.CarriesBindingFloor(manifest, actual)
                : exactApi != LibraryManifest.FixtureApi || !manifest.ApiRange.Satisfies(actual)))
            return $"Unavailable: {manifest.Id} {manifest.Version} needs library format 1 binding {libraries.Binding}. Verify the target runtime before loading.";
        if (libraries.Members.Any(m => m.Kind == "gameFunction") &&
            (target.BindingPin != LibraryManifest.LocalPin || actual < SemVersion.Parse(LibraryManifest.GameFunctionApi)))
            return $"Unavailable: {manifest.Id} {manifest.Version} requires Kiln API {LibraryManifest.GameFunctionApi} for game functions. Verify the target runtime before loading.";
        if (target.MissingGameRegistry && libraries.Members.Any(m => m.Kind == "gameFunction"))
            return $"Unavailable: {manifest.Id} requires the game function registry. Check that hooks are enabled and the Kiln core and host versions match.";
        if (!target.AllowTestMutations && libraries.Members.Any(m => m.Effect != "query" && m.Kind != "gameFunction"))
            return $"Unavailable: {manifest.Id} requires an unqualified mutation. Use a query-only integration.";
        if (libraries.Members.Any(m => m.Kind == "function"))
        {
            if (target.BindingPin == LibraryManifest.LocalPin && process != ManifestSide.Server)
                return $"Unavailable: {manifest.Id} requires a dedicated server for catalog observations. Remove this integration on the client.";
            if (!target.HasObservationDriver && !(selectingFiles && target.BindingPin == LibraryManifest.LocalPin))
                return $"Unavailable: {manifest.Id} requires a shared function binding. Use a target with a qualified mapping.";
        }
        if (!target.HasNumberReader && libraries.Numbers.Count != 0 && !(selectingFiles && target.BindingPin == LibraryManifest.LocalPin))
            return $"Unavailable: {manifest.Id} requires applied declared data. Use a target with verified data support.";
        if (!target.AllowTestPeers && libraries.Peers.Count != 0)
            return $"Unavailable: {manifest.Id} requires mandatory peer admission. Use a target with verified client readiness.";
        if (manifest.Boot != ManifestBoot.None)
            return $"Unavailable: {manifest.Id} requires a boot author. Keep boot work separate from portable runtime bindings.";
        return null;
    }
}

internal sealed partial class LibraryManifest
{
    // Exact prerelease equality keeps the original controlled fixtures out of
    // the on-disk binding. A bare minimum also protects readers predating this key.
    internal const string FixtureApi = "0.2.63-libraries.1";
    internal const string LocalApi = "0.2.63";
    internal const string GameFunctionApi = "0.2.64";
    internal const string LocalPin = "csharp/1/1/" + LocalApi;
    internal static bool IsLocalApi(string api) => api is LocalApi or GameFunctionApi;
    // The pin and the 0.2.63 and 0.2.64 floors name the binding a package was built for,
    // not the running API. A stable 1.x runtime keeps binding 1, so it qualifies with the
    // same pin and installation evidence. A later major needs its own binding evidence.
    internal const int LastBindingMajor = 1;

    /// <summary>A running API that can carry binding 1: a stable release without build metadata,
    /// either 0.x from <see cref="LocalApi"/> on or any 1.x. Never a prerelease or a later major.
    /// This qualifies the version only. Callers still need the pins and the verified components.</summary>
    internal static bool QualifiedRuntimeApi(SemVersion api) =>
        !api.IsPrerelease && api.Build.Length == 0 &&
        (api.Major == 0 ? api >= SemVersion.Parse(LocalApi) : api.Major == LastBindingMajor);

    /// <summary>The bare 0.2.63 or 0.2.64 floor of a local binding on <paramref name="actual"/>: its own range on 0.x,
    /// and carried by any qualified 1.x. The exact fixture prerelease never gets this.</summary>
    internal static bool CarriesBindingFloor(Manifest manifest, SemVersion actual) =>
        manifest.Libraries?.BindingPin == LocalPin && IsLocalApi(manifest.ApiVersion) && QualifiedRuntimeApi(actual) &&
        (manifest.ApiRange.Satisfies(actual) || actual.Major == LastBindingMajor);
    internal string? BindingPin { get; private init; }
    internal const int MaxMembers = 128;
    private static readonly Regex Local = new(@"\A[a-z][a-zA-Z0-9]*(\.[a-z][a-zA-Z0-9]*)+\z", RegexOptions.NonBacktracking);
    private static readonly Regex Identifier = new(@"\A[a-z][a-zA-Z0-9]{0,63}\z", RegexOptions.NonBacktracking);
    private static readonly Regex Owner = new(@"\A[a-z0-9][a-z0-9._-]{0,63}\z", RegexOptions.NonBacktracking);
    private static readonly Regex EnumName = new(@"\A[a-zA-Z][a-zA-Z0-9]{0,63}\z", RegexOptions.NonBacktracking);
    internal int Binding { get; private init; }
    internal Dictionary<string, LibraryMember> Provides { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, LibraryMember> Uses { get; } = new(StringComparer.Ordinal);
    // An implementation detail. The readiness dependency is not part of the exported shape.
    internal Dictionary<string, string> Observations { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, LibraryNumber> Numbers { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, LibraryPeer> Peers { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, int> Protocols { get; } = new(StringComparer.Ordinal);
    internal IEnumerable<LibraryMember> Members => Provides.Values.Concat(Uses.Values);

    // SDK and loader must agree on the private admission policy even after repackaging. In
    // particular an edited manifest removing the last peer leaves an unexpected assembly pin.
    internal string? PeerPin(Manifest owner)
    {
        if (Peers.Count == 0 && Protocols.Count == 0) return null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            owner.Id,
            Side = owner.Side.ToString(),
            Clients = Manifest.ClientsName(owner.Clients),
            Protocols = Protocols.OrderBy(p => p.Key, StringComparer.Ordinal).ToArray(),
            Peers = Peers.Values.OrderBy(p => p.Protocol, StringComparer.Ordinal).Select(p => new
            {
                p.Id, p.Range.Text, p.Protocol, p.Wire,
                Members = p.Members.OrderBy(m => m.Id, StringComparer.Ordinal).Select(m => new { m.Fingerprint, m.Range!.Text }).ToArray()
            }).ToArray()
        });
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static InvalidDataException Bad(string why) => new($"{Manifest.FileName}: libraries: {why}");
    private static bool ValidOwner(string id) => Owner.IsMatch(id) && id is not ("kiln" or "game" or "native" or "permissions" or "enshrouded")
        && !id.StartsWith("kiln.", StringComparison.Ordinal) && !id.StartsWith("native.", StringComparison.Ordinal);

    internal static LibraryManifest? Parse(JsonElement root, string id, string api, int? gate,
        ManifestSide side, List<ManifestDependency> dependencies)
    {
        if (!root.TryGetProperty("libraries", out var section)) return null;
        if (root.EnumerateObject().Count(p => p.NameEquals("libraries")) != 1) throw Bad("duplicate libraries selector");
        if (!ValidOwner(id)) throw Bad($"reserved or invalid owner '{id}'");
        var local = IsLocalApi(api);
        if (api != "=" + FixtureApi && !local)
            throw Bad($"binding 1 requires apiVersion {LocalApi} or {GameFunctionApi} and an explicit Gate generation");
        if (gate is null) throw Bad("record the existing Gate generation explicitly before changing apiVersion");
        UniqueKeys(section);
        Keys(section, "format", "binding", "provides", "uses", "observations", "numbers", "peers", "protocols");
        if (Number(section, "format") != 1 || Number(section, "binding") != 1) throw Bad("unsupported format or binding revision");
        var result = new LibraryManifest { Binding = 1, BindingPin = local ? LocalPin : null };
        Read("provides", result.Provides, true);
        Read("uses", result.Uses, false);
        if (section.TryGetProperty("peers", out var peers))
        {
            if (side == ManifestSide.Client || peers.ValueKind != JsonValueKind.Array || peers.GetArrayLength() is < 1 or > 16)
                throw Bad("a server or both-side package can require 1 to 16 client protocols");
            foreach (var row in peers.EnumerateArray())
            {
                var peer = ReadPeer(id, side, row);
                if (!result.Peers.TryAdd(peer.Protocol, peer)) throw Bad($"duplicate protocol {peer.Protocol}");
            }
        }
        if (section.TryGetProperty("protocols", out var protocols))
        {
            if (side == ManifestSide.Server || protocols.ValueKind != JsonValueKind.Object ||
                protocols.EnumerateObject().Count() is < 1 or > 16 || !result.Provides.Values.Any(m => m.Role == "client"))
                throw Bad("a client provider can support 1 to 16 protocols");
            foreach (var protocol in protocols.EnumerateObject())
            {
                CheckProtocol(protocol.Name);
                result.Protocols.Add(protocol.Name, Wire(protocols, protocol.Name));
            }
        }
        if (section.TryGetProperty("observations", out var sources))
        {
            if (sources.ValueKind != JsonValueKind.Object || !sources.EnumerateObject().Any())
                throw Bad("observations must map local queries to required observations");
            foreach (var source in sources.EnumerateObject())
            {
                var key = id + ":" + source.Name;
                if (result.Provides.GetValueOrDefault(key) is not { Kind: "call", Effect: "query" } query ||
                    source.Value.ValueKind != JsonValueKind.String || source.Value.GetString() is not { } imported ||
                    result.Uses.GetValueOrDefault(imported) is not { Kind: "function", Effect: "query", Optional: false } function ||
                    query.Role != function.Role)
                    throw Bad($"{key} needs a local query and a direct required observation in the same role");
                result.Observations.Add(key, imported);
            }
        }
        if (section.TryGetProperty("numbers", out var numbers))
        {
            if (numbers.ValueKind != JsonValueKind.Object || !numbers.EnumerateObject().Any())
                throw Bad("numbers must map local queries to declared fields");
            foreach (var input in numbers.EnumerateObject())
            {
                var key = id + ":" + input.Name;
                if (result.Observations.ContainsKey(key) ||
                    result.Provides.GetValueOrDefault(key) is not { Kind: "call", Effect: "query", Role: "authority" })
                    throw Bad($"{key} needs a local authority query with one data source");
                result.Numbers.Add(key, ReadNumber(id, key, input.Value, dependencies));
            }
        }
        if (result.Provides.Count + result.Uses.Count == 0) throw Bad("declare at least one member");
        return result;

        void Read(string key, Dictionary<string, LibraryMember> into, bool provides)
        {
            if (!section.TryGetProperty(key, out var array)) return;
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > MaxMembers)
                throw Bad($"{key} must have at most {MaxMembers} entries");
            foreach (var entry in array.EnumerateArray())
            {
                var member = Member(entry, id, provides, side, dependencies, local, allowGameFunction: api == GameFunctionApi);
                if (!into.TryAdd(member.Id, member)) throw Bad($"duplicate member '{member.Id}' across kinds");
            }
        }
    }

    private static void CheckProtocol(string name)
    {
        var colon = name.IndexOf(':');
        if (colon < 1 || !ValidOwner(name[..colon]) || name.Length - colon - 1 > 128 || !Local.IsMatch(name[(colon + 1)..]))
            throw Bad("a protocol needs an authority-qualified name");
    }

    private static int Wire(JsonElement obj, string key)
    {
        var version = Number(obj, key);
        return version is > 0 and <= ushort.MaxValue ? version : throw Bad("wire must be 1 to 65535");
    }

    private static LibraryPeer ReadPeer(string owner, ManifestSide side, JsonElement row)
    {
        Keys(row, "id", "range", "protocol", "wire", "members");
        var id = Text(row, "id");
        if (!ValidOwner(id) || (id == owner && side != ManifestSide.Both))
            throw Bad("a server-only package cannot be its own client");
        var version = Text(row, "range");
        if (string.IsNullOrWhiteSpace(version) || !VersionRange.TryParse(version, out var range, out _))
            throw Bad($"invalid peer package range for {id}");
        var protocol = Text(row, "protocol");
        CheckProtocol(protocol);
        if (!protocol.StartsWith(owner + ":", StringComparison.Ordinal)) throw Bad($"only {owner} may require its protocols");
        var list = Get(row, "members");
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is < 1 or > 8)
            throw Bad($"{protocol} needs 1 to 8 client members");
        // Validate member shapes with the same reader. Only the named client is in scope here.
        List<ManifestDependency> client = [new(id, version, range, false)];
        var members = new List<LibraryMember>();
        foreach (var item in list.EnumerateArray())
        {
            var m = Member(item, owner, false, ManifestSide.Client, client);
            if (m.Effect != "query" || members.Exists(existing => existing.Id == m.Id))
                throw Bad($"{protocol} requires distinct query members");
            members.Add(m);
        }
        return new(id, range, protocol, Wire(row, "wire"), members);
    }

    private static LibraryNumber ReadNumber(string id, string name, JsonElement row, List<ManifestDependency> dependencies)
    {
        Keys(row, "registry", "entry", "field", "version", "type", "min", "max", "default", "ops", "applies", "edit", "dataPack");
        var pack = row.TryGetProperty("dataPack", out _) ? Text(row, "dataPack") : null;
        if (pack is not null && (!ValidOwner(pack) || pack == id || !dependencies.Exists(d => d.Id == pack && !d.Optional)
            || row.TryGetProperty("edit", out _) || Text(row, "applies") != "restart"))
            throw Bad($"{name} needs a required direct data pack with a restart declaration and no live edit");
        var owner = pack ?? id;
        var registry = Text(row, "registry");
        var entry = Text(row, "entry");
        var field = Text(row, "field");
        if (!registry.StartsWith(owner + ":", StringComparison.Ordinal) || !Identifier.IsMatch(registry[(owner.Length + 1)..])
            || !entry.StartsWith(owner + ":", StringComparison.Ordinal) || !Owner.IsMatch(entry[(owner.Length + 1)..]) || !Identifier.IsMatch(field))
            throw Bad($"{name} must use an exact field of a declared entry owned by {owner}");
        var version = Text(row, "version");
        if (!SemVersion.TryParse(version, out var floor) || floor.ToString() != version ||
            !Regex.IsMatch(version, @"\A[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}\z"))
            throw Bad($"{name} needs an exact registry schema version");
        OneOf(row, "type", "int");
        int min = (int)Decimal(row, "min", int.MinValue, int.MaxValue);
        int max = (int)Decimal(row, "max", min, int.MaxValue);
        int fallback = (int)Decimal(row, "default", min, max);
        var ops = OneOf(row, "ops", "number", "set");
        var applies = OneOf(row, "applies", "now", "worldLoad", "restart");
        string? contributor = null, key = null;
        var effective = false;
        if (row.TryGetProperty("edit", out var edit))
        {
            Keys(edit, "owner", "key", "op", "proof");
            contributor = Text(edit, "owner");
            key = Text(edit, "key");
            if (!ValidOwner(contributor) || !Identifier.IsMatch(key) || !dependencies.Exists(d => d.Id == contributor))
                throw Bad($"{name} requires a named edit from a direct dependency");
            OneOf(edit, "op", "set");
            effective = OneOf(edit, "proof", "effective", "accepted") == "effective";
        }
        return new(registry, entry, field, floor, min, max, fallback, ops, applies, contributor, key, effective) { DataPack = pack };
    }

    // Check the original token stream, including escaped key spellings, before conversion to a map.
    internal static void UniqueKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!keys.Add(property.Name)) throw Bad($"duplicate key '{property.Name}'");
                UniqueKeys(property.Value);
            }
        }
        if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) UniqueKeys(child);
    }

    private static void Keys(JsonElement obj, params ReadOnlySpan<string> allowed)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw Bad("expected an object");
        foreach (var property in obj.EnumerateObject())
            if (!allowed.Contains(property.Name)) throw Bad($"unknown or misplaced key '{property.Name}'");
    }

    private static JsonElement Get(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var e) ? e : throw Bad($"missing {key}");

    private static int Number(JsonElement obj, string key)
    {
        var e = Get(obj, key);
        return e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var v) && v >= 0 && e.GetRawText() == v.ToString(CultureInfo.InvariantCulture)
            ? v : throw Bad($"{key} must be a non-negative 32-bit integer");
    }

    private static string Text(JsonElement obj, string key)
    {
        var e = Get(obj, key);
        return e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 and <= 256 } s ? s : throw Bad($"invalid {key}");
    }

    private static string OneOf(JsonElement obj, string key, params ReadOnlySpan<string> options)
    {
        var s = Text(obj, key);
        return options.Contains(s) ? s : throw Bad($"unsupported {key} '{s}'");
    }

    internal static bool WeatherObservation(JsonElement entry)
    {
        static bool Only(JsonElement array, string value) => array.ValueKind == JsonValueKind.Array &&
            array.GetArrayLength() == 1 && array[0].ValueKind == JsonValueKind.String && array[0].ValueEquals(value);
        return Text(entry, "role") == "authority" && Text(entry, "thread") == "serverTick" &&
            Text(entry, "units") == "sampleTimestamp" && Text(entry, "input") == "i64" &&
            Text(entry, "stage") == "observe" && Only(Get(entry, "sides"), "server") &&
            Only(Get(entry, "capabilities"), "weatherSample");
    }

    private static LibraryMember Member(JsonElement entry, string owner, bool provides, ManifestSide side,
        List<ManifestDependency> dependencies, bool local = false, bool allowGameFunction = false)
    {
        var name = Text(entry, provides ? "name" : "id");
        SemVersion? version = null;
        VersionRange? range = null;
        int major;
        var optional = false;
        if (provides)
        {
            if (!SemVersion.TryParse(Text(entry, "version"), out var v)) throw Bad($"invalid version for {name}");
            version = v;
            major = v.Major;
        }
        else
        {
            var colon = name.IndexOf(':');
            if (colon < 1 || !ValidOwner(name[..colon])) throw Bad($"invalid qualified id '{name}'");
            owner = name[..colon];
            name = name[(colon + 1)..];
            var dependency = dependencies.Find(d => d.Id == owner) ?? throw Bad($"add a direct dependency on {owner} to use {name}");
            optional = dependency.Optional;
            var requested = Text(entry, "range");
            if (string.IsNullOrWhiteSpace(requested)) throw Bad("empty member range");
            if (!VersionRange.TryParse(requested, out range, out var error)) throw Bad(error);
            major = Number(entry, "major");
        }
        if (name.Length > 128 || !Local.IsMatch(name)) throw Bad($"invalid local name '{name}'");
        var id = $"{owner}:{name}";
        var role = OneOf(entry, "role", "authority", "client");
        if ((role == "authority" && side == ManifestSide.Client) || (role == "client" && side == ManifestSide.Server))
            throw Bad($"{id} role conflicts with package side");
        OneOf(entry, "thread", role == "authority" ? "serverTick" : "clientTick");
        OneOf(entry, "scope", "world");
        if (!Identifier.IsMatch(Text(entry, "units"))) throw Bad($"invalid units for {id}");
        var kind = Text(entry, "kind");
        if (kind is "call" or "gameFunction") OneOf(entry, "effect", "query", "mutation");
        else OneOf(entry, "effect", "query");
        Shape(Get(entry, "input"));
        string[] extra;
        switch (kind)
        {
            case "call":
                Shape(Get(entry, "output"));
                extra = ["output"];
                break;
            case "gameFunction":
                if (!allowGameFunction)
                    throw Bad($"{id} requires apiVersion {GameFunctionApi}");
                Shape(Get(entry, "output"));
                List(entry, "modes", static s => s is "after" or "before" or "call" or "cancel" or "edit" or "observe" or "override");
                var hasBefore = false;
                var needsBefore = false;
                foreach (var mode in Get(entry, "modes").EnumerateArray())
                {
                    if (mode.ValueEquals("before")) hasBefore = true;
                    else if (mode.ValueEquals("cancel") || mode.ValueEquals("edit")) needsBefore = true;
                }
                if (needsBefore && !hasBefore)
                    throw Bad($"{id} modes cancel and edit require before");
                extra = ["output", "modes"];
                break;
            case "modifier":
                Shape(Get(entry, "output"));
                OneOf(entry, "refusal", "stop");
                OneOf(entry, "order", "points");
                extra = ["output", "order", "refusal"];
                break;
            case "decision":
                OneOf(entry, "default", "allow", "deny");
                OneOf(entry, "fault", "allow", "deny");
                OneOf(entry, "order", "points");
                extra = ["order", "default", "fault"];
                break;
            case "notice":
                OneOf(entry, "order", "points");
                OneOf(entry, "phase", "final");
                extra = ["order", "phase"];
                break;
            case "function" when local:
                if (side != ManifestSide.Server || !WeatherObservation(entry))
                    throw Bad($"{id} requires the dedicated server weather timestamp observation");
                if (provides && !Identifier.IsMatch(Text(entry, "mapping"))) throw Bad($"invalid mapping for {id}");
                extra = provides ? ["stage", "sides", "capabilities", "mapping"] : ["stage", "sides", "capabilities"];
                break;
            case "function":
                OneOf(entry, "stage", "observe");
                List(entry, "sides", static s => s is "client" or "server");
                List(entry, "capabilities", Identifier.IsMatch);
                if (provides && !Identifier.IsMatch(Text(entry, "mapping"))) throw Bad($"invalid mapping for {id}");
                extra = provides ? ["stage", "sides", "capabilities", "mapping"] : ["stage", "sides", "capabilities"];
                break;
            default: throw Bad($"unsupported kind '{kind}'");
        }
        string[] identity = provides ? ["name", "version"] : ["id", "major", "range"];
        Keys(entry, [.. identity, "kind", "role", "thread", "scope", "effect", "input", "units", .. extra]);
        var canonical = Canonical(entry, id, major);
        return new(id, owner, kind, version, range, major, canonical,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))), entry.Clone(), optional);
    }

    private static void List(JsonElement obj, string key, Func<string, bool> valid)
    {
        var values = Get(obj, key);
        if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() is < 1 or > 32) throw Bad($"invalid {key}");
        string? prior = null;
        foreach (var value in values.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } s || !valid(s) || string.CompareOrdinal(prior, s) >= 0)
                throw Bad($"invalid, repeated or unordered {key}");
            prior = s;
        }
    }

    private static void Shape(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("fields", out var fields))
        {
            Keys(value, "fields");
            if (fields.ValueKind != JsonValueKind.Array || fields.GetArrayLength() is < 2 or > 7)
                throw Bad("a flat record has 2 to 7 ordered fields");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in fields.EnumerateArray())
            {
                var name = Text(field, "name");
                if (!Identifier.IsMatch(name) || !names.Add(name)) throw Bad($"invalid or repeated field '{name}'");
                Atom(field, true);
            }
        }
        else Atom(value, false);
    }

    internal static (Int128 Min, Int128 Max)? Limits(string type) => type switch
    {
        "i8" => (sbyte.MinValue, sbyte.MaxValue), "u8" => (byte.MinValue, byte.MaxValue),
        "i16" => (short.MinValue, short.MaxValue), "u16" => (ushort.MinValue, ushort.MaxValue),
        "i32" => (int.MinValue, int.MaxValue), "u32" => (uint.MinValue, uint.MaxValue),
        "i64" => (long.MinValue, long.MaxValue), "u64" => (ulong.MinValue, ulong.MaxValue),
        _ => null,
    };

    private static Int128 Decimal(JsonElement obj, string key, Int128 lo, Int128 hi)
    {
        var s = Text(obj, key);
        if (!Int128.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v)
            || v < lo || v > hi || v.ToString(CultureInfo.InvariantCulture) != s) throw Bad($"invalid decimal {key}");
        return v;
    }

    private static void Atom(JsonElement value, bool field)
    {
        var simple = value.ValueKind == JsonValueKind.String;
        var type = simple ? value.GetString()! : Text(value, "type");
        string[] extra = [];
        if (Limits(type) is { } bounds)
        {
            if (!simple)
            {
                var min = value.TryGetProperty("min", out _) ? Decimal(value, "min", bounds.Min, bounds.Max) : bounds.Min;
                if (value.TryGetProperty("max", out _)) Decimal(value, "max", min, bounds.Max);
                extra = ["min", "max"];
            }
        }
        else if (type is "text" or "bytes")
        {
            if (Number(value, "maxBytes") is < 1 or > 65536) throw Bad("maxBytes must be 1 to 65536");
            extra = ["maxBytes"];
        }
        else if (type == "enum")
        {
            var values = Get(value, "values");
            if (values.ValueKind != JsonValueKind.Object || values.EnumerateObject().Count() is < 1 or > 64) throw Bad("invalid enum values");
            var used = new HashSet<Int128>();
            foreach (var pair in values.EnumerateObject())
                if (!EnumName.IsMatch(pair.Name) || !used.Add(Decimal(values, pair.Name, int.MinValue, int.MaxValue))) throw Bad("invalid enum name or alias");
            extra = ["values"];
        }
        else if (type is not ("f32" or "f64" or "bool" or "playerKey" or "contentId"))
            throw Bad($"unsupported atom '{type}'");
        if (simple) return;
        string[] keys = field ? ["name", "optional"] : [];
        Keys(value, ["type", "nullable", .. keys, .. extra]);
        foreach (var flag in new[] { "nullable", "optional" })
            if (value.TryGetProperty(flag, out var f) && f.ValueKind != JsonValueKind.True) throw Bad($"omit {flag} unless true");
        if (!field && value.EnumerateObject().Count() == 1) throw Bad("use the scalar spelling for an unconstrained atom");
    }

    // Values are ASCII identifiers, decimal strings or bounded unsigned JSON numbers. Sorting only objects
    // keeps record order contractual. No ambient serializer, locale, private mapping or package version.
    private static string Canonical(JsonElement entry, string id, int major)
    {
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            var properties = entry.EnumerateObject().Where(p => p.Name is not ("id" or "major" or "range" or "name" or "version" or "mapping"))
                .ToDictionary(p => p.Name, p => p.Value);
            writer.WriteStartObject();
            foreach (var key in properties.Keys.Append("id").Append("major").Order(StringComparer.Ordinal))
            {
                if (key == "id") writer.WriteString(key, id);
                else if (key == "major") writer.WriteNumber(key, major);
                else { writer.WritePropertyName(key); Write(properties[key]); }
            }
            writer.WriteEndObject();
            void Write(JsonElement value)
            {
                if (value.ValueKind == JsonValueKind.Object)
                {
                    writer.WriteStartObject();
                    foreach (var p in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    { writer.WritePropertyName(p.Name); Write(p.Value); }
                    writer.WriteEndObject();
                }
                else if (value.ValueKind == JsonValueKind.Array)
                {
                    writer.WriteStartArray();
                    foreach (var child in value.EnumerateArray()) Write(child);
                    writer.WriteEndArray();
                }
                else value.WriteTo(writer);
            }
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}
