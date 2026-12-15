// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Text.Json.Nodes;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>Controlled mod entry points for call-tree and retirement tests. Real assemblies, package selection
/// and the actual loader are tested separately in LibraryIntegrationTests.</summary>
public abstract class LibraryHarness : ModsFixture
{
    private sealed class TestMod(Action<ModLibraries> setup) : Mod
    {
        internal Action<ModLibraries>? Action;
        public override void OnLoad()
        {
            Context.Tick.Pre += Step;
            setup(Context.Libraries);
        }
        private void Step(in TickInfo tick) => Action?.Invoke(Context.Libraries);
    }

    internal readonly FakeHost Host = new();
    internal readonly List<(string Owner, string Id, LibraryStatus Status)> Faults = [];
    internal Action? ReportingFault;
    internal readonly LibraryRuntime Runtime;
    private readonly List<LoadedMod> _created = [];
    private readonly Dictionary<string, LibraryRuntime.Participant> _active = new();
    private readonly Dictionary<string, ModCandidate> _sources = new();
    private Dictionary<string, LibraryRuntime.Publication> _sets = new();
    private readonly bool _observations;
    private readonly bool _numbers;
    private ulong _step;

    protected LibraryHarness() : this(null) { }

    private protected LibraryHarness(LibraryObservationHost? observations, ILibraryNumberSource? numbers = null)
    {
        _observations = observations is not null;
        _numbers = numbers is not null;
        Runtime = new((owner, id, status) =>
        {
            Faults.Add((owner.Id, id, status));
            ReportingFault?.Invoke();
        }, observations, numbers,
            id => _active.GetValueOrDefault(id)?.Mod);
        Runtime.WorldChanged(LibraryRole.Authority, 1, "world-a");
    }

    internal static ModCandidate Package(string id, string provides = "", string uses = "", bool client = false, bool advanced = false,
        bool optional = false, bool both = false)
    {
        var deps = new JsonObject();
        var members = new JsonObject { ["format"] = 1, ["binding"] = 1 };
        var manifest = new JsonObject
        {
            ["id"] = id, ["version"] = "1", ["apiVersion"] = "=" + LibraryManifest.FixtureApi,
            ["entryAssembly"] = "Test.dll", ["gate"] = 1, ["dependencies"] = deps, ["libraries"] = members,
            ["side"] = both ? "both" : client ? "client" : "server",
        };
        if (advanced) manifest["native"] = true;
        void Add(string key, string names, bool give)
        {
            if (names == "") return;
            var rows = new JsonArray();
            members[key] = rows;
            foreach (var spec in names.Split(' '))
            {
                var pieces = spec.Split('/');
                var kind = pieces.Length == 1 ? "call" : pieces[1];
                var name = pieces[0];
                var input = new JsonObject { ["type"] = "i32", ["min"] = "0" };
                var row = new JsonObject
                {
                    ["kind"] = kind, ["input"] = input, ["thread"] = client ? "clientTick" : "serverTick",
                    ["role"] = client ? "client" : "authority", ["scope"] = "world",
                    ["effect"] = pieces.Length == 3 ? pieces[2] : "query", ["units"] = "items",
                };
                if (give)
                {
                    row["name"] = "api." + name;
                    row["version"] = "1.0.0";
                }
                else
                {
                    var p = name.Split(':');
                    deps[p[0]] = optional ? new JsonObject { ["optional"] = true, ["version"] = "*" } : "*";
                    row["id"] = p[0] + ":api." + p[1];
                    row["major"] = 1;
                    row["range"] = "^1";
                }
                if (kind is "call" or "modifier") row["output"] = input.DeepClone();
                if (kind != "call") row["order"] = "points";
                if (kind == "decision") { row["default"] = "allow"; row["fault"] = "deny"; }
                if (kind == "modifier") row["refusal"] = "stop";
                if (kind == "notice") row["phase"] = "final";
                rows.Add(row);
            }
        }
        Add("provides", provides, true);
        Add("uses", uses, false);
        return LibraryManifestTests.Candidate(manifest.ToJsonString());
    }

    internal string Shape(string id) => _sources[id.Split(':')[0]].Manifest!.Libraries!.Provides[id].Canonical;
    internal LibraryCall<int, int> Key(string id) => new(id, Shape(id));
    internal LibraryDecision<int> Decision(string id) => new(id, Shape(id));
    internal LibraryModifier<int, int> Modifier(string id) => new(id, Shape(id));
    internal LibraryNotice<int> Notice(string id) => new(id, Shape(id));

    internal void Plan(params ModCandidate[] packages)
    {
        var env = LibraryManifestTests.Environment with
        {
            Libraries = LibraryTarget.Fixture with { AllowTestMutations = true, AllowTestObservations = _observations, AllowTestNumbers = _numbers },
            Side = packages[0].Manifest!.Side,
            Loaded = _active.Where(p => !p.Value.Closing).ToDictionary(p => p.Key, p => p.Value.Mod.Manifest),
        };
        var result = Resolver.Resolve(packages, env);
        Assert.Empty(result.Rejected);
        _sets = Runtime.Prepare(result.Order, false);
        foreach (var c in result.Order) _sources[c.Id] = c;
    }

    internal LibraryRuntime.Participant Stage(string id, Action<ModLibraries> setup, string? packageHash = null)
    {
        var manifest = _sources[id].Manifest!;
        var owner = Host.OwnerCreate(id);
        var context = HostAccess.CreateContext(new ModInfo(id, id, "1", Root), owner, DataDir);
        var mod = new LoadedMod
        {
            Owner = owner, Directory = Root, Manifest = manifest, ModContext = context, Instance = new TestMod(setup), PackageHash = packageHash,
            Context = new ModLoadContext(id, Root), ResolvedDependencies = [],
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
