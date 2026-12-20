// SPDX-License-Identifier: MIT
#pragma warning disable KILNX031
using System.IO.Compression;
using Kiln.Hooks.Tests;
using TestHookTable = Kiln.Hooks.Tests.FakeRegistry;
using Kiln.Registry;
using Xunit;

namespace Kiln.Host.Tests;

// Production assemblies, manifest reader, loader, dispatch and registries. Only the game and core table are simulated.
public sealed class LibraryEnginePackageTests : ModsFixture
{
    private const string Harvest = "orchard:api.harvest";
    private const string Symbol = "orchard/Harvest";

    private string Archive(string project)
    {
        // Optional SDK rehearsal. Use the original provider and consumer archives byte for byte.
        if (Environment.GetEnvironmentVariable("KILN_ORCHARD_ENGINE") is { Length: > 0 } engine)
        {
            var folder = Environment.GetEnvironmentVariable("KILN_ORCHARD_PACKAGES");
            if (string.IsNullOrEmpty(folder))
                throw new InvalidOperationException("Set KILN_ORCHARD_PACKAGES to the matching example group.");
            var package = project == "OrchardEngine" ? engine
                : Path.Combine(folder, project.ToLowerInvariant() + "-1.0.0.kiln");
            var copy = Path.Combine(ModsDir, project + ".kiln");
            File.Copy(package, copy);
            return copy;
        }

        var source = Install(project, project);
        if (project == "OrchardEngine")
        {
            // Exercise the real package path. The simulated game resolves the fixture's name.
            var symbols = Directory.CreateDirectory(Path.Combine(source, "sigdb"));
            File.WriteAllText(Path.Combine(symbols.FullName, "server.json"), "{}");
        }
        var file = source + ".kiln";
        ZipFile.CreateFromDirectory(source, file);
        Directory.Delete(source, true);
        return file;
    }

    [Fact]
    public void MissingInstalledHooksRefusesTheProviderAtResolution()
    {
        var provider = ModCandidate.Read(Archive("OrchardEngine"));
        Assert.Null(provider.Error);
        Assert.NotNull(provider.LibraryImage?.HooksVersion);
        var installed = LibraryInstallation.Installed!;
        var env = new ResolveEnvironment(SemVersion.Parse("0.2"), installed.Api, ManifestSide.Server,
            _ => true, ResolveEnvironment.NoneLoaded) { Libraries = installed };
        Assert.Single(Resolver.Resolve([provider], env).Order);
        var noHooks = env with { Libraries = installed with { HooksService = null } };
        var failure = Assert.Single(Resolver.Resolve([provider], noHooks).Rejected);
        Assert.Contains("Kiln.Hooks", failure.Reason);
        var metadata = new ModCandidate { Directory = provider.Directory, Manifest = provider.Manifest,
            RequiredHooks = provider.LibraryImage!.HooksVersion };
        Assert.Equal(failure.Reason, Assert.Single(Resolver.Resolve([metadata], noHooks).Rejected).Reason);
    }

    [Fact]
    public void ACrossedHooksReferenceBindsOnlyToAnEqualOrNewerVerifiedService()
    {
        // The real provider archive with only its Kiln.Hooks reference rewritten. Its OnLoad attaches the
        // checked adapter through Kiln.Hooks, so a load runs the provider's own code against the service.
        var installed = LibraryInstallation.Installed!;
        var service = installed.HooksService!.GetName().Version!;
        var provider = Archive("OrchardEngine");
        var source = Path.Combine(Root, "orchard-engine-as-packed.kiln");
        File.Move(provider, source);
        var packed = ModCandidate.Read(source);
        Assert.Null(packed.Error);
        LibraryServiceReferences.Expect("HOOKS", packed.LibraryImage!.HooksVersion!, service);
        var env = new ResolveEnvironment(SemVersion.Parse("0.2"), installed.Api, ManifestSide.Server,
            _ => true, ResolveEnvironment.NoneLoaded) { Libraries = installed };
        var owner = HookCookies.CreateOwner;
        TestHookTable.Install(typed: true);
        try
        {
            HookCookies.CreateOwner = _ => 800;
            var bound = new List<Version>();
            foreach (var reference in LibraryServiceReferences.Around(service, packed.LibraryImage!.HooksVersion!))
            {
                LibraryServiceReferences.Repack(source, provider, packed.Manifest!.EntryAssembly!, "Kiln.Hooks", reference);
                var read = ModCandidate.Read(provider);
                Assert.Null(read.Error);
                Assert.Equal(reference, read.LibraryImage!.HooksVersion);
                var binds = LibraryServiceReferences.Binds(reference, service);
                var resolved = Resolver.Resolve([read], env);
                Assert.Equal(binds, resolved.Order.Count == 1);
                if (!binds)
                {
                    var reason = Assert.Single(resolved.Rejected).Reason;
                    Assert.Contains($"Kiln.Hooks {reference} game function adapters require the matching host service", reason);
                    Assert.Equal(LibraryServiceReferences.NeedsLaterHost(reference, service),
                        reason.Contains($"needs a verified Kiln {reference.ToString(3)} or later 1.x host", StringComparison.Ordinal));
                }

                FakeTyped.SymbolTable[Symbol] = 0x1357;
                var host = new FakeHost();
                using (var manager = NewManager(host, new()
                {
                    Libraries = installed,
                    GameSession = (role, token) => role == LibraryRole.Authority && token == 1,
                }))
                {
                    manager.LoadAll();
                    var orchard = manager.Find("orchard");
                    Assert.True(binds == (orchard is not null), $"{reference} on Kiln.Hooks {service}: {host.Dump()}");
                    if (orchard is not null)
                    {
                        Assert.True(TestHookTable.HasSymbols("orchard"), host.Dump());
                        Assert.NotNull(Registries.GameFunctions.Find(Harvest));
                        Assert.Same(installed.HooksService,
                            orchard.Context.LoadFromAssemblyName(new System.Reflection.AssemblyName("Kiln.Hooks") { Version = reference }));
                        Assert.Equal("0.2.64", orchard.Manifest.ApiVersion);
                        bound.Add(reference);
                    }
                    else
                    {
                        Assert.True(host.Has($"Kiln.Hooks {reference} game function adapters require the matching host service"), host.Dump());
                        Assert.False(TestHookTable.HasSymbols("orchard"));
                    }
                    manager.UnloadAll("done");
                }
                Assert.Empty(TestHookTable.Live);
                Assert.Null(Registries.GameFunctions.Find(Harvest));
                File.Delete(provider);
            }
            Assert.Contains(service, bound);
        }
        finally
        {
            HookCookies.CreateOwner = owner;
            TestHookTable.Uninstall();
        }
    }

    [Fact]
    public void ALaterReleasesHooksProviderNamesTheHostItNeeds()
    {
        // The OrchardEngine provider packed, unchanged, by a later 1.x release than this host.
        var later = Environment.GetEnvironmentVariable("KILN_LATER_ORCHARD_ENGINE");
        if (string.IsNullOrEmpty(later))
            Assert.Skip("Set KILN_LATER_ORCHARD_ENGINE to the OrchardEngine package of a later 1.x release.");
        var installed = LibraryInstallation.Installed!;
        var service = installed.HooksService!.GetName().Version!;
        var provider = Path.Combine(ModsDir, "OrchardEngine.kiln");
        File.Copy(later, provider);
        var read = ModCandidate.Read(provider);
        Assert.Null(read.Error);
        var reference = read.LibraryImage!.HooksVersion!;
        LibraryServiceReferences.Expect("HOOKS", reference, service);
        Assert.True(reference.Major == 1 && reference.Revision == 0 && reference > service, $"{reference} on {service}");
        Assert.Equal("0.2.64", read.Manifest!.ApiVersion);
        var needs = $"needs a verified Kiln {reference.ToString(3)} or later 1.x host";
        var env = new ResolveEnvironment(SemVersion.Parse("0.2"), installed.Api, ManifestSide.Server,
            _ => true, ResolveEnvironment.NoneLoaded) { Libraries = installed };
        var rejected = Assert.Single(Resolver.Resolve([read], env).Rejected);
        Assert.Contains(needs, rejected.Reason);
        Assert.Contains($"This host provides Kiln.Hooks {service}.", rejected.Reason);
        var owner = HookCookies.CreateOwner;
        TestHookTable.Install(typed: true);
        try
        {
            HookCookies.CreateOwner = _ => 800;
            FakeTyped.SymbolTable[Symbol] = 0x1357;
            var host = new FakeHost();
            using var manager = NewManager(host, new() { Libraries = installed });
            manager.LoadAll();
            Assert.Null(manager.Find("orchard"));
            Assert.True(host.Has(needs), host.Dump());
            Assert.False(TestHookTable.HasSymbols("orchard"));
            manager.UnloadAll("done");
        }
        finally
        {
            HookCookies.CreateOwner = owner;
            TestHookTable.Uninstall();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingGameAdapterOnlyAdmitsHooksAfterSuccessfulInstall(bool refuse)
    {
        Archive("OrchardEngine");
        Archive("Harvester");
        // Cancels before the provider runs. This must never turn a refused game binding into a successful call.
        Archive("FrostGuard");
        var host = new FakeHost();
        var owner = HookCookies.CreateOwner;
        TestHookTable.Install(typed: true);
        try
        {
            HookCookies.CreateOwner = _ => 800;
            FakeTyped.SymbolTable[Symbol] = 0x1357;
            FakeTyped.InstallReady = 0;
            using var manager = NewManager(host, new()
            {
                Libraries = LibraryInstallation.Installed,
                GameSession = (role, token) => role == LibraryRole.Authority && token == 1,
            });
            manager.LoadAll();
            Assert.True(manager.Mods.Count == 3, host.Dump());
            manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
            var pending = Assert.IsType<GameFunctionStatus>(Registries.GameFunctions.Find(Harvest));
            Assert.False(pending.Available);
            Assert.Equal(0, pending.SubscriberCount);
            Assert.False(GameFunctions.IsResolved(Harvest));

            if (refuse)
            {
                FakeTyped.Refuse = HooksNative.SigMismatch;
                FakeTyped.RefusalText = "fixture mapping changed";
            }
            FakeTyped.InstallReady = 1;
            manager.Pre(Tick(1), []);
            var row = Assert.IsType<GameFunctionStatus>(Registries.GameFunctions.Find(Harvest));
            Assert.Equal(!refuse, row.Available);
            Assert.Equal(refuse ? 0 : 1, row.SubscriberCount);
            Assert.Equal(!refuse, GameFunctions.IsResolved(Harvest));
            Assert.Equal(!refuse, host.Has("Harvester yield = 0 fruit"));
            Assert.Equal(refuse, host.Has("Harvester cannot harvest"));
            if (!refuse)
            {
                // The provider can dispose its lease before unloading. Even a cancelling listener
                // must not be able to produce a reply after the game connection is gone.
                var member = Assert.IsType<LibraryRuntime.Member<uint, uint>>(manager.Find("orchard")!.Library!.Members[Harvest]);
                var adapter = Assert.IsType<LibraryGameAdapter<uint, uint>>(member.Call!.Target);
                adapter.Dispose();
                Assert.Equal(LibraryStatus.StaleGeneration, adapter.Status);
                Assert.False(Registries.GameFunctions.Find(Harvest)!.Available);
                Assert.Equal(0, Registries.GameFunctions.Find(Harvest)!.SubscriberCount);
                Assert.False(GameFunctions.IsResolved(Harvest));
                manager.Pre(Tick(2), []);
                Assert.True(host.Has("Harvester cannot harvest"), host.Dump());
            }
            Assert.All(manager.Mods, mod => Assert.Equal(0, mod.Faults));
        }
        finally
        {
            HookCookies.CreateOwner = owner;
            TestHookTable.Uninstall();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public unsafe void TheSameIndependentlyPackagedConsumerEditsBothOrigins(bool cancel, bool useOverride)
    {
        Archive("OrchardEngine");
        Archive("Harvester");
        Archive("Fertilizer");
        Archive("Tally");
        if (cancel) Archive("FrostGuard");
        if (useOverride) Archive("CiderPress");

        var owner = HookCookies.CreateOwner;
        const nuint site = 0x1357;
        var host = new FakeHost();
        var valid = true;
        var seen = new List<uint>();
        FakeTyped.Function original = frame =>
        {
            seen.Add((uint)frame->Gpr[0]);
            frame->Rax = 2u * frame->Gpr[0];
        };
        TestHookTable.Install(typed: true);
        try
        {
            HookCookies.CreateOwner = _ => 800;
            FakeTyped.SymbolTable[Symbol] = site;
            FakeTyped.Functions[site] = frame =>
            {
                var value = frame->Gpr[0];
                var answered = FakeTyped.CallTyped(Assert.Single(TestHookTable.Live), original, f => f->Gpr[0] = value);
                frame->Rax = answered.Rax;
            };
            using var manager = NewManager(host, new()
            {
                Libraries = LibraryInstallation.Installed,
                GameSession = (role, token) => valid && role == LibraryRole.Authority && token == 1,
            });
            manager.LoadAll();
            int participants = 4 + (cancel ? 1 : 0) + (useOverride ? 1 : 0);
            Assert.True(manager.Mods.Count == participants, host.Dump());
            Assert.True(TestHookTable.HasSymbols("orchard"), host.Dump());
            var link = Assert.Single(TestHookTable.Live);
            Assert.Equal(site, link.Address);
            Assert.Equal("community", Registries.GameFunctions.Find(Harvest)?.Stability);
            Assert.True(GameFunctions.IsResolved(Harvest));
            var status = Assert.IsType<GameFunctionStatus>(Registries.GameFunctions.Find(Harvest));
            // Two each from Fertilizer and Tally, plus the optional cancel and override.
            Assert.Equal(4 + (cancel ? 1 : 0) + (useOverride ? 1 : 0), status.SubscriberCount);
            Assert.Equal(useOverride ? 1 : 0, status.OverrideCount);
            manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
            manager.Pre(Tick(1), []);
            uint originalInput = useOverride ? 24u : 12u;
            uint expectedFruit = cancel ? 0u : 2 * originalInput;
            Assert.True(host.Has($"Harvester yield = {expectedFruit} fruit"), host.Dump());
            Assert.True(host.Has($"Tally observed harvester: 12 trees -> {expectedFruit} fruit"), host.Dump());
            if (cancel) Assert.Empty(seen);
            else Assert.Equal([originalInput], seen);
            seen.Clear();

            // From the game, between mod ticks. An edit runs once. Cancellation runs no original.
            var result = FakeTyped.CallTyped(link, original, frame => frame->Gpr[0] = 10);
            Assert.Equal((ulong)expectedFruit, result.Rax);
            Assert.True(host.Has($"Tally observed orchard: 12 trees -> {expectedFruit} fruit"), host.Dump());
            Assert.Equal(!cancel, host.Has($"Tally after orchard: 12 trees -> {expectedFruit} fruit"));
            Assert.Equal(useOverride && !cancel, host.Has("CiderPress override orchard: 12 -> 24 trees"));
            if (cancel) Assert.Empty(seen);
            else Assert.Equal([originalInput], seen);
            seen.Clear();
            var small = FakeTyped.CallTyped(link, original, frame => frame->Gpr[0] = 3);
            Assert.Equal(useOverride ? 20ul : 10ul, small.Rax);
            Assert.Equal([useOverride ? 10u : 5u], seen);
            Assert.True(host.Has($"Fertilizer after orchard: 5 trees -> {small.Rax} fruit"), host.Dump());
            Assert.True(host.Has($"Tally observed orchard: 5 trees -> {small.Rax} fruit"), host.Dump());
            seen.Clear();

            // A stale world passes the unmodified request to the game once.
            valid = false;
            var stale = FakeTyped.CallTyped(link, original, frame => frame->Gpr[0] = 3);
            Assert.Equal(6ul, stale.Rax);
            Assert.Equal([3u], seen);
            Assert.All(manager.Mods, mod => Assert.Equal(0, mod.Faults));
            manager.UnloadAll("done");
            Assert.Empty(TestHookTable.Live);
            Assert.False(TestHookTable.HasSymbols("orchard"));
            Assert.Null(Registries.GameFunctions.Find(Harvest));
            Assert.Null(GameFunctions.Find(Harvest));
        }
        finally
        {
            HookCookies.CreateOwner = owner;
            TestHookTable.Uninstall();
        }
    }
}
