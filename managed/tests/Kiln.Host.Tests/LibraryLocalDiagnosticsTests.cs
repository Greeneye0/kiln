// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.Host.Tests.LibraryVectorTests;

namespace Kiln.Host.Tests;

public sealed class LibraryLocalDiagnosticsTests : ModsFixture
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

    private sealed class WeatherDriver : LibrarySiteCatalog.IResolver, ILibraryObservationDriver
    {
        private readonly record struct SlotRow(ulong Ticket, ulong Owner, int Priority, ILibraryObservation Observer);
        private readonly List<SlotRow> _staged = [];
        private readonly List<SlotRow> _published = [];
        private ulong _nextTicket = 1;

        public long Revision => 1;
        public string Image => "local-weather-test";

        public LibrarySiteCatalog.Proof? Resolve(LibrarySiteCatalog.Request claim) => new(
            claim, Revision, Image,
            new(claim.Entry.Symbol, LibraryFunctionMap.WeatherCapability, new(400, 8), LibraryFunctionMap.WeatherCatalog),
            [], Abi: "weather.sampleAt/now/i64");

        public ulong Stage(int slot, ulong owner, int priority, ILibraryObservation observer)
        {
            if (slot != 0) return 0;
            var ticket = _nextTicket++;
            _staged.Add(new(ticket, owner, priority, observer));
            return ticket;
        }

        public bool Publish(int slot)
        {
            if (slot != 0) return false;
            _published.Clear();
            _published.AddRange(_staged.OrderByDescending(r => r.Priority).ThenBy(r => r.Ticket));
            return true;
        }

        public bool Ready(int slot, ulong owner, ulong ticket) =>
            slot == 0 && _staged.Any(r => r.Ticket == ticket && r.Owner == owner);

        public void Close(int slot, ulong owner, ulong ticket)
        {
            if (slot != 0) return;
            var removed = _staged.Where(r => r.Ticket == ticket && r.Owner == owner).ToArray();
            _staged.RemoveAll(r => r.Ticket == ticket && r.Owner == owner);
            _published.RemoveAll(r => r.Ticket == ticket && r.Owner == owner);
            foreach (var row in removed) row.Observer.Released();
        }

        public void Dispatch(long timestamp)
        {
            foreach (var row in _published.ToArray())
            {
                if (row.Observer.Notify(timestamp) == 0)
                {
                    row.Observer.Disabled();
                    _staged.RemoveAll(r => r.Owner == row.Owner);
                    _published.RemoveAll(r => r.Owner == row.Owner);
                    row.Observer.Released();
                }
            }
        }
    }

    private static string LocalFixture(string name) => Fixture(name).Replace("=0.2.63-libraries.1", LibraryManifest.LocalApi);

    private static string SampleFile(string relative, [CallerFilePath] string path = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(path)!, "../../../mods/samples/Community/Local", relative));

    private static LibraryImage TestImage(string name, LibraryFunctionMap functions)
    {
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var image = (LibraryImage)typeof(LibraryImage).GetConstructor(flags, [typeof(string), typeof(byte[])])!
            .Invoke([name, Encoding.UTF8.GetBytes(name)]);
        typeof(LibraryImage).GetProperty(nameof(LibraryImage.Functions), flags)!.SetValue(image, functions);
        return image;
    }

    private static ModCandidate LocalCatalogCandidate(string folder)
    {
        var manifest = Manifest.Parse(SampleFile($"{folder}/kiln.mod.json"));
        var functions = manifest.Libraries?.Provides.Values.Any(m => m.Kind == "function") == true
            ? LibraryFunctionMap.Read(manifest, file => new MemoryStream(Encoding.UTF8.GetBytes(SampleFile($"{folder}/{file}"))))
            : null;
        return new ModCandidate
        {
            Directory = folder.ToLowerInvariant(),
            Manifest = manifest,
            LibraryImage = functions is null ? null : TestImage(manifest.EntryAssembly, functions),
        };
    }

    private static ModCandidate LocalPackage(string id, string provides = "", string uses = "", bool client = false)
    {
        var deps = new JsonObject();
        var members = new JsonObject { ["format"] = 1, ["binding"] = 1 };
        var manifest = new JsonObject
        {
            ["id"] = id, ["version"] = "1.0.0", ["apiVersion"] = LibraryManifest.LocalApi,
            ["entryAssembly"] = "Test.dll", ["gate"] = 1, ["dependencies"] = deps, ["libraries"] = members,
            ["side"] = client ? "client" : "server",
        };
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
                    ["effect"] = "query", ["units"] = "items",
                };
                if (give) { row["name"] = "api." + name; row["version"] = "1.0.0"; }
                else
                {
                    var p = name.Split(':');
                    deps[p[0]] = "*";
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
        return new ModCandidate { Directory = id, Manifest = Manifest.Parse(manifest.ToJsonString()) };
    }

    [Fact]
    public void DisabledLocalBindingGivesOperatorCommunityLibrariesRecoveryAdvice()
    {
        var localMarket = Manifest.Parse(LocalFixture("market"));
        var localShop = Manifest.Parse(LocalFixture("shop"));
        var fixtureMarket = Manifest.Parse(Fixture("market"));
        var localRecords = new List<ModRecord>
        {
            new() { Key = "market", Directory = "private/local-market", Manifest = localMarket, State = ModState.Failed },
            new() { Key = "shop", Directory = "private/local-shop", Manifest = localShop, State = ModState.Failed },
        };
        var fixtureRecords = new List<ModRecord>
        {
            new() { Key = "legacy-market", Directory = "private/fixture-market", Manifest = fixtureMarket, State = ModState.Failed },
        };

        var reports = LibraryRuntime.Reports(null, localRecords, LibraryManifest.LocalApi, "0.2.0-dev", ManifestSide.Server);
        var marketFact = Assert.Single(reports["private/local-market"].Members, m => m.Id == "market:api.quote");
        Assert.Equal("Unsupported", marketFact.Status);
        Assert.Equal(LibraryManifest.LocalApi, reports["private/local-market"].Api);
        Assert.Contains("mods.community_libraries", marketFact.Remedy);
        Assert.Contains("kiln.json", marketFact.Remedy);
        Assert.Contains("restart", marketFact.Remedy);
        Assert.DoesNotContain("private/local-market", marketFact.Summary);

        var shopFact = Assert.Single(reports["private/local-shop"].Members);
        Assert.Equal("Unsupported", shopFact.Status);
        Assert.Equal(["shop", "market"], shopFact.Chain);
        Assert.Contains("mods.community_libraries", shopFact.Summary);

        var fixtureReports = LibraryRuntime.Reports(null, fixtureRecords, LibraryManifest.FixtureApi, "0.2.0-dev", ManifestSide.Server);
        var legacyFact = Assert.Single(fixtureReports["private/fixture-market"].Members, m => m.Id == "market:api.quote");
        Assert.Equal("Unsupported", legacyFact.Status);
        Assert.Equal("Use a verified runtime that supports this binding.", legacyFact.Remedy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LocalBindingProviderFaultReportsUncertainRemedyWithoutLeakingExceptionText(bool throws)
    {
        var host = new FakeHost();
        var faults = new List<(string Owner, string Id, LibraryStatus Status)>();
        var runtime = new LibraryRuntime((mod, id, status) => faults.Add((mod.Id, id, status)));
        runtime.WorldChanged(LibraryRole.Authority, 1, "secret-world-name");
        var provider = LocalPackage("vault", provides: "price/call");
        var consumer = LocalPackage("clerk", uses: "vault:price/call");
        var target = LibraryInstallation.Installed!;
        var env = new ResolveEnvironment(SemVersion.Parse("0.2"), target.Api, ManifestSide.Server, _ => true, ResolveEnvironment.NoneLoaded)
        {
            Libraries = target,
        };
        var resolved = Resolver.Resolve([consumer, provider], env);
        Assert.Empty(resolved.Rejected);
        var sets = runtime.Prepare(resolved.Order, false);

        LibraryBinding<int, int> call = default;
        var key = new LibraryCall<int, int>("vault:api.price", provider.Manifest!.Libraries!.Provides["vault:api.price"].Canonical);
        var mods = new List<LoadedMod>();
        LoadedMod StageMod(ModCandidate c, Action<ModLibraries> setup)
        {
            var owner = host.OwnerCreate(c.Id);
            var ctx = HostAccess.CreateContext(new ModInfo(c.Id, c.Id, c.Manifest!.Version, Root), owner, DataDir);
            var mod = new LoadedMod
            {
                Owner = owner, Directory = Root, Manifest = c.Manifest, ModContext = ctx,
                Instance = new TestMod(setup), Context = new ModLoadContext(c.Id, Root), ResolvedDependencies = [],
            };
            mods.Add(mod);
            HostAccess.Bind(mod.Instance, ctx);
            var participant = runtime.Stage(mod, sets[c.Id]);
            mod.Library = participant;
            participant.Configure();
            mod.Loaded = true;
            return mod;
        }
        try
        {
            var vaultMod = StageMod(provider, api => api.Provide(key, _ =>
                throws ? throw new InvalidOperationException("secret-stack-token") : LibraryAnswer<int>.Accept(-5)));
            var clerkMod = StageMod(consumer, api => call = api.Bind(key));
            Assert.Empty(runtime.Publish(sets));

            var testMod = (TestMod)clerkMod.Instance;
            LibraryResult<int> result = default;
            testMod.Action = api => result = call.TryCall(api.World, 10);
            runtime.BeginTick(LibraryRole.Authority);
            runtime.Tick(clerkMod.Library!, LibraryRole.Authority, Tick(1));

            var expected = throws ? LibraryStatus.ProviderFault : LibraryStatus.InvalidResponse;
            Assert.Equal(expected, result.Status);
            Assert.Single(faults);

            var records = mods.Select(m => new ModRecord
            {
                Key = m.Id, Directory = m.Id, Manifest = m.Manifest, Mod = m, State = ModState.Loaded,
            }).ToList();
            var reports = LibraryRuntime.Reports(runtime, records, LibraryManifest.LocalApi, "0.2.0-dev", ManifestSide.Server);

            foreach (var who in new[] { "vault", "clerk" })
            {
                var report = reports[who];
                Assert.Equal(LibraryManifest.LocalApi, report.Api);
                Assert.Equal("server", report.Side);
                var fact = Assert.Single(report.Members);
                Assert.Equal("Unavailable", fact.Status);
                Assert.Equal(expected.ToString(), fact.LastResult);
                Assert.Equal("clerk", fact.Caller);
                Assert.Equal("vault", fact.ExecutionOwner);
                Assert.Equal(1, fact.Calls);
                Assert.Equal(0, fact.Refusals);
                Assert.Contains($"{expected} stopped this member.", fact.Remedy);
                Assert.Contains(LibraryReasons.UncertainRemedy, fact.Remedy);
                Assert.DoesNotContain("secret-stack-token", fact.Summary);
                Assert.DoesNotContain("secret-world-name", fact.Summary);
                Assert.DoesNotContain(Root, fact.Summary);
            }
        }
        finally
        {
            runtime.Stop();
            foreach (var mod in mods) { mod.ModContext.Retire(); mod.Context.Unload(); }
        }
    }

    [Fact]
    public void LocalSharedCatalogObservationFaultDisablesOnlyTheFailingObserverAndKeepsOrderedAliases()
    {
        var host = new FakeHost();
        var driver = new WeatherDriver();
        var observations = new LibraryObservationHost(new LibrarySiteCatalog(driver, capacity: 4), driver);
        var faults = new List<(string Owner, string Id, LibraryStatus Status)>();
        var runtime = new LibraryRuntime((mod, id, status) => faults.Add((mod.Id, id, status)), observations);
        runtime.WorldChanged(LibraryRole.Authority, 1, "secret-world");

        var barometer = LocalCatalogCandidate("Barometer");
        var skytime = LocalCatalogCandidate("Skytime");
        var cloudwatch = LocalCatalogCandidate("Cloudwatch");
        var weatherlog = LocalCatalogCandidate("Weatherlog");
        var target = LibraryInstallation.Installed! with { HasObservationDriver = true };
        var env = new ResolveEnvironment(SemVersion.Parse("0.2"), target.Api, ManifestSide.Server, _ => true, ResolveEnvironment.NoneLoaded)
        {
            Libraries = target,
        };
        var resolved = Resolver.Resolve([weatherlog, cloudwatch, skytime, barometer], env);
        Assert.Empty(resolved.Rejected);
        var sets = runtime.Prepare(resolved.Order, false);

        var readingKey = new LibraryObservation<long>("barometer:api.reading",
            barometer.Manifest!.Libraries!.Provides["barometer:api.reading"].Canonical);
        var sampleKey = new LibraryObservation<long>("skytime:api.sample",
            skytime.Manifest!.Libraries!.Provides["skytime:api.sample"].Canonical);
        var lastKey = new LibraryCall<bool, long>("weatherlog:api.last",
            weatherlog.Manifest!.Libraries!.Provides["weatherlog:api.last"].Canonical);

        var seen = new List<long>();
        var mods = new List<LoadedMod>();
        LoadedMod StageMod(ModCandidate c, Action<ModLibraries> setup)
        {
            var owner = host.OwnerCreate(c.Id);
            var ctx = HostAccess.CreateContext(new ModInfo(c.Id, c.Id, c.Manifest!.Version, Root), owner, DataDir);
            var mod = new LoadedMod
            {
                Owner = owner, Directory = Root, Manifest = c.Manifest, ModContext = ctx,
                Instance = new TestMod(setup), Context = new ModLoadContext(c.Id, Root), ResolvedDependencies = [],
            };
            mods.Add(mod);
            HostAccess.Bind(mod.Instance, ctx);
            var participant = runtime.Stage(mod, sets[c.Id]);
            mod.Library = participant;
            participant.Configure();
            mod.Loaded = true;
            return mod;
        }
        try
        {
            StageMod(barometer, _ => { });
            StageMod(skytime, _ => { });
            StageMod(cloudwatch, api => api.Observe(readingKey, _ => throw new InvalidOperationException("private-observer-crash"), 10));
            StageMod(weatherlog, api =>
            {
                long latest = 0;
                var sub = api.Observe(sampleKey, ts => { latest = ts; seen.Add(ts); }, 5);
                api.Provide(lastKey, _ => LibraryAnswer<long>.Accept(latest), sub);
            });
            Assert.Empty(runtime.Publish(sets));

            // Dispatch twice on the owning authority tick thread: cloudwatch throws on first sample, weatherlog succeeds on both.
            runtime.BeginTick(LibraryRole.Authority);
            driver.Dispatch(1001);
            driver.Dispatch(1002);
            Assert.Equal([1001L, 1002L], seen);
            Assert.Equal(("cloudwatch", "barometer:api.reading", LibraryStatus.ProviderFault), Assert.Single(faults));

            var records = mods.Select(m => new ModRecord
            {
                Key = m.Id, Directory = m.Id, Manifest = m.Manifest, Mod = m, State = ModState.Loaded,
            }).ToList();
            var reports = LibraryRuntime.Reports(runtime, records, LibraryManifest.LocalApi, "0.2.0-dev", ManifestSide.Server);

            // Faulted observer classifies as Disabled (not Unavailable blaming provider).
            var cwFact = Assert.Single(reports["cloudwatch"].Members);
            Assert.Equal("Disabled", cwFact.Status);
            Assert.Equal("cloudwatch", cwFact.ExecutionOwner);
            Assert.Equal("Correct the failed handler and reload its owner.", cwFact.Remedy);
            Assert.DoesNotContain("private-observer-crash", cwFact.Summary);

            // Sibling observer stays Ready on the shared site.
            var wlUse = Assert.Single(reports["weatherlog"].Members, m => m.Id == "skytime:api.sample");
            Assert.Equal("Ready", wlUse.Status);

            // Both providers report shared aliases and ordered observers with calls and per-observer states.
            var barFact = Assert.Single(reports["barometer"].Members);
            Assert.Equal(["barometer:api.reading", "skytime:api.sample"], barFact.Aliases);
            Assert.Equal(2, barFact.Order.Length);
            Assert.Equal(("cloudwatch", "barometer:api.reading", 10, 1L, "Disabled"),
                (barFact.Order[0].Owner, barFact.Order[0].Member, barFact.Order[0].Priority, barFact.Order[0].Calls, barFact.Order[0].Status));
            Assert.Equal(("weatherlog", "skytime:api.sample", 5, 2L, "Ready"),
                (barFact.Order[1].Owner, barFact.Order[1].Member, barFact.Order[1].Priority, barFact.Order[1].Calls, barFact.Order[1].Status));
        }
        finally
        {
            runtime.Stop();
            foreach (var mod in mods) { mod.ModContext.Retire(); mod.Context.Unload(); }
        }
    }

    [Fact]
    public void LocalClientBindingReportsClientSideAndRoleWithZeroPrivatePaths()
    {
        var host = new FakeHost();
        var runtime = new LibraryRuntime((_, _, _) => { });
        runtime.WorldChanged(LibraryRole.Client, 3, "client-secret-world");
        var provider = LocalPackage("clockbook", provides: "seconds/call", client: true);
        var consumer = LocalPackage("chime", uses: "clockbook:seconds/call", client: true);
        var target = LibraryInstallation.Installed!;
        var env = new ResolveEnvironment(SemVersion.Parse("0.2"), target.Api, ManifestSide.Client, _ => true, ResolveEnvironment.NoneLoaded)
        {
            Libraries = target,
        };
        var resolved = Resolver.Resolve([consumer, provider], env);
        Assert.Empty(resolved.Rejected);
        var sets = runtime.Prepare(resolved.Order, false);

        var key = new LibraryCall<int, int>("clockbook:api.seconds",
            provider.Manifest!.Libraries!.Provides["clockbook:api.seconds"].Canonical);
        LibraryBinding<int, int> call = default;
        var mods = new List<LoadedMod>();
        LoadedMod StageMod(ModCandidate c, Action<ModLibraries> setup)
        {
            var owner = host.OwnerCreate(c.Id);
            var ctx = HostAccess.CreateContext(new ModInfo(c.Id, c.Id, c.Manifest!.Version, Root), owner, DataDir);
            var mod = new LoadedMod
            {
                Owner = owner, Directory = Root, Manifest = c.Manifest, ModContext = ctx,
                Instance = new TestMod(setup), Context = new ModLoadContext(c.Id, Root), ResolvedDependencies = [],
            };
            mods.Add(mod);
            HostAccess.Bind(mod.Instance, ctx);
            var participant = runtime.Stage(mod, sets[c.Id]);
            mod.Library = participant;
            participant.Configure();
            mod.Loaded = true;
            return mod;
        }
        try
        {
            StageMod(provider, api => api.Provide(key, v => LibraryAnswer<int>.Accept(v + 1)));
            var chime = StageMod(consumer, api => call = api.Bind(key));
            Assert.Empty(runtime.Publish(sets));

            var answer = 0;
            ((TestMod)chime.Instance).Action = api => answer = call.TryCall(api.World, 41).Value;
            runtime.BeginTick(LibraryRole.Client);
            runtime.Tick(chime.Library!, LibraryRole.Client, Tick(1));
            Assert.Equal(42, answer);

            var records = mods.Select(m => new ModRecord
            {
                Key = m.Id, Directory = m.Id, Manifest = m.Manifest, Mod = m, State = ModState.Loaded,
            }).ToList();
            var reports = LibraryRuntime.Reports(runtime, records, LibraryManifest.LocalApi, "0.2.0-dev", ManifestSide.Client);
            var chimeReport = reports["chime"];
            Assert.Equal("client", chimeReport.Side);
            Assert.Equal(LibraryManifest.LocalApi, chimeReport.Api);
            var fact = Assert.Single(chimeReport.Members);
            Assert.Equal("client", fact.Role);
            Assert.Equal("Ready", fact.Status);
            Assert.Equal(["chime", "clockbook"], fact.Chain);
            Assert.Equal(1, fact.Calls);
            Assert.Equal("Success", fact.LastResult);
            Assert.DoesNotContain("client-secret-world", fact.Summary);
            Assert.DoesNotContain(Root, fact.Summary);
        }
        finally
        {
            runtime.Stop();
            foreach (var mod in mods) { mod.ModContext.Retire(); mod.Context.Unload(); }
        }
    }
}
