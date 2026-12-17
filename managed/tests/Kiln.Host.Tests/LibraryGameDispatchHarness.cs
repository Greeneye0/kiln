// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>Controlled test harness for library-owned <c>gameFunction</c> dispatch, hook chains,
/// quiescence, diagnostics and <see cref="LibraryGameCatalog"/> bridge publication.</summary>
public abstract class LibraryGameDispatchHarness : ModsFixture
{
    internal sealed class TestMod(Action<ModLibraries> setup) : Mod
    {
        internal Action<ModLibraries>? Action;
        public override void OnLoad()
        {
            Context.Tick.Pre += Step;
            setup(Context.Libraries);
        }
        private void Step(in TickInfo tick) => Action?.Invoke(Context.Libraries);
    }

    internal static readonly string[] AllModes = ["after", "before", "call", "cancel", "edit", "observe", "override"];

    internal readonly FakeHost Host = new();
    internal readonly List<(string Owner, string Id, LibraryStatus Status)> Faults = [];
    internal Action? ReportingFault;
    internal Action<ulong, string>? OnOwnerCreated;
    internal readonly LibraryRuntime Runtime;
    private readonly List<LoadedMod> _created = [];
    private readonly Dictionary<string, LibraryRuntime.Participant> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ModCandidate> _sources = new(StringComparer.Ordinal);
    private Dictionary<string, LibraryRuntime.Publication> _sets = new(StringComparer.Ordinal);
    private ulong _step;

    protected LibraryGameDispatchHarness() : this(null) { }

    internal LibraryGameDispatchHarness(ILibraryGameRegistry? gameRegistry)
    {
        Runtime = new((owner, id, status) =>
        {
            Faults.Add((owner.Id, id, status));
            ReportingFault?.Invoke();
        }, find: id => _active.GetValueOrDefault(id)?.Mod, gameRegistry: gameRegistry);
        Runtime.WorldChanged(LibraryRole.Authority, 1, "world-a");
    }

    internal sealed record GameMemberSpec(
        string Name,
        string[]? Modes = null,
        string Effect = "mutation",
        bool Client = false,
        string Input = "u32",
        string Output = "u32",
        string Units = "fruit",
        string Kind = "gameFunction",
        JsonNode? InputShape = null,
        JsonNode? OutputShape = null);

    internal sealed record GameUseSpec(
        string Provider,
        string Name,
        string[]? Modes = null,
        string Effect = "mutation",
        bool Client = false,
        bool Optional = false,
        string Input = "u32",
        string Output = "u32",
        string Units = "fruit",
        string Kind = "gameFunction",
        JsonNode? InputShape = null,
        JsonNode? OutputShape = null);

    internal static ModCandidate GamePackage(
        string id,
        GameMemberSpec[]? provides = null,
        GameUseSpec[]? uses = null,
        bool client = false,
        bool both = false,
        string version = "1.0.0")
    {
        var deps = new JsonObject();
        var members = new JsonObject { ["format"] = 1, ["binding"] = 1 };
        var manifest = new JsonObject
        {
            ["id"] = id,
            ["version"] = version,
            ["apiVersion"] = "0.2.64",
            ["entryAssembly"] = "Test.dll",
            ["gate"] = 1,
            ["dependencies"] = deps,
            ["libraries"] = members,
            ["side"] = both ? "both" : client ? "client" : "server",
            ["clients"] = "none",
        };
        if (provides is { Length: > 0 })
        {
            var rows = new JsonArray();
            members["provides"] = rows;
            foreach (var p in provides)
            {
                var row = new JsonObject
                {
                    ["name"] = p.Name,
                    ["version"] = "1.0.0",
                    ["kind"] = p.Kind,
                    ["role"] = p.Client ? "client" : "authority",
                    ["thread"] = p.Client ? "clientTick" : "serverTick",
                    ["scope"] = "world",
                    ["effect"] = p.Effect,
                    ["input"] = p.InputShape?.DeepClone() ?? JsonValue.Create(p.Input),
                    ["output"] = p.OutputShape?.DeepClone() ?? JsonValue.Create(p.Output),
                    ["units"] = p.Units,
                };
                if (p.Kind == "gameFunction")
                {
                    var modes = new JsonArray();
                    foreach (var mode in (p.Modes ?? AllModes).Order(StringComparer.Ordinal))
                        modes.Add(mode);
                    row["modes"] = modes;
                }
                rows.Add(row);
            }
        }
        if (uses is { Length: > 0 })
        {
            var rows = new JsonArray();
            members["uses"] = rows;
            foreach (var u in uses)
            {
                deps[u.Provider] = u.Optional
                    ? new JsonObject { ["optional"] = true, ["version"] = "^1.0" }
                    : JsonValue.Create("^1.0");
                var row = new JsonObject
                {
                    ["id"] = $"{u.Provider}:{u.Name}",
                    ["major"] = 1,
                    ["range"] = "^1.0",
                    ["kind"] = u.Kind,
                    ["role"] = u.Client ? "client" : "authority",
                    ["thread"] = u.Client ? "clientTick" : "serverTick",
                    ["scope"] = "world",
                    ["effect"] = u.Effect,
                    ["input"] = u.InputShape?.DeepClone() ?? JsonValue.Create(u.Input),
                    ["output"] = u.OutputShape?.DeepClone() ?? JsonValue.Create(u.Output),
                    ["units"] = u.Units,
                };
                if (u.Kind == "gameFunction")
                {
                    var modes = new JsonArray();
                    foreach (var mode in (u.Modes ?? AllModes).Order(StringComparer.Ordinal))
                        modes.Add(mode);
                    row["modes"] = modes;
                }
                rows.Add(row);
            }
        }
        var parsed = Manifest.Parse(manifest.ToJsonString());
        return new ModCandidate { Directory = id, Manifest = parsed };
    }

    internal static JsonNode BoundedU32(uint min, uint max) => new JsonObject
    {
        ["type"] = "u32",
        ["min"] = min.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["max"] = max.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    internal string Shape(string id)
    {
        var provider = id.Split(':')[0];
        if (_sources.TryGetValue(provider, out var src) && src.Manifest?.Libraries?.Provides.TryGetValue(id, out var p) == true)
            return p.Canonical;
        foreach (var candidate in _sources.Values)
            if (candidate.Manifest?.Libraries?.Uses.TryGetValue(id, out var u) == true)
                return u.Canonical;
        throw new KeyNotFoundException($"No canonical shape registered for {id}.");
    }

    internal LibraryGameFunction<T, R> GameKey<T, R>(string id) => new(id, Shape(id));
    internal LibraryCall<T, R> CallKey<T, R>(string id) => new(id, Shape(id));

    internal void Plan(params ModCandidate[] packages) => Plan(ManifestSide.Server, packages);

    internal void Plan(ManifestSide side, params ModCandidate[] packages)
    {
        var installed = LibraryInstallation.Installed;
        var api = installed?.Api ?? SemVersion.Parse(Mods.RuntimeApiVersion);
        var env = new ResolveEnvironment(
            SemVersion.Parse("0.2"),
            api,
            side,
            _ => true,
            _active.Where(p => !p.Value.Closing).ToDictionary(p => p.Key, p => p.Value.Mod.Manifest, StringComparer.Ordinal))
        {
            Libraries = installed ?? new LibraryTarget(api, 1, 1) { BindingPin = LibraryManifest.LocalPin },
        };
        var result = Resolver.Resolve(packages, env);
        Assert.Empty(result.Rejected);
        _sets = Runtime.Prepare(result.Order, false);
        foreach (var c in result.Order) _sources[c.Id] = c;
    }

    internal LibraryRuntime.Participant Stage(string id, Action<ModLibraries> setup, string? packageHash = null, bool advanced = false)
    {
        var manifest = _sources[id].Manifest!;
        var owner = Host.OwnerCreate(id);
        OnOwnerCreated?.Invoke(owner, id);
        var info = new ModInfo(id, id, manifest.Version, Root) { Advanced = advanced };
        var context = HostAccess.CreateContext(info, owner, DataDir);
        var mod = new LoadedMod
        {
            Owner = owner,
            Directory = Root,
            Manifest = manifest,
            ModContext = context,
            Instance = new TestMod(setup),
            PackageHash = packageHash,
            Context = new ModLoadContext(id, Root),
            ResolvedDependencies = [],
        };
        _created.Add(mod);
        HostAccess.Bind(mod.Instance, context);
        var participant = Runtime.Stage(mod, _sets[id]);
        mod.Library = participant;
        _active[id] = participant;
        participant.Configure();
        mod.Loaded = true;
        return participant;
    }

    internal string[] Finish() => Runtime.Publish(_sets);
    internal void Publish() => Assert.Empty(Finish());
    internal LibraryRuntime.Participant Owner(string id) => _active[id];

    internal void Step(string id, Action<ModLibraries> action, LibraryRole role = LibraryRole.Authority)
    {
        var participant = _active[id];
        var mod = (TestMod)participant.Mod.Instance;
        mod.Action = action;
        Runtime.BeginTick(role);
        try { Runtime.Tick(participant, role, Tick(++_step)); }
        finally { mod.Action = null; }
    }

    public override void Dispose()
    {
        Runtime.Stop();
        foreach (var mod in _created)
        {
            mod.ModContext.Retire();
            mod.Context.Unload();
        }
        base.Dispose();
    }
}
