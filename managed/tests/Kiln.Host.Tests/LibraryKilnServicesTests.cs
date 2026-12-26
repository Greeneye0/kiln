// SPDX-License-Identifier: MIT
// A mod with a libraries contract uses Kiln's own services like any mod (0.2.0-dev.33.27). Another mod's assembly stays out.
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.Host.Tests.LibraryGameManifestTests;

namespace Kiln.Host.Tests;

public sealed class LibraryKilnServicesTests : ModsFixture
{
    private static readonly Version Stamp = typeof(ModManager).Assembly.GetName().Version!;

    private static string Managed([CallerFilePath] string self = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "../.."));

    [Fact]
    public void EveryServiceFolderIsInTheSharedList()
    {
        // Kiln.Example teaches how a service is made and is offered to no mod. Game and Testing have their own folders.
        var folders = Directory.GetDirectories(Path.Combine(Managed(), "services"), "Kiln.*").Select(d => Path.GetFileName(d))
            .Where(d => File.Exists(Path.Combine(Managed(), "services", d, d + ".csproj")));
        Assert.Equal(folders.Except(["Kiln.Example"]).Concat(["Kiln.Game", "Kiln.Testing"]).Order(StringComparer.Ordinal),
            KilnServiceAssemblies.Names);
        foreach (var inside in new[] { "Kiln.Api", "Kiln.Host", "Kiln.Sdk", "Kiln.TestKit", "Kiln.Example" })
            Assert.False(KilnServiceAssemblies.Contains(inside));
    }

    [Fact]
    public void ClientTrackingStartsBeforeTheVisualsThatUseIt()
    {
        var startup = ServiceTick.AutoStart.ToList();
        var replication = startup.IndexOf(("Kiln.Replication", "Kiln.ReplicationStartup"));
        Assert.True(replication >= 0 && replication < startup.IndexOf(("Kiln.Visuals", "Kiln.VisualsStartup")));
        var package = File.ReadAllLines(Path.Combine(Managed(), "..", "pipeline", "run", "signed-names.txt"));
        Assert.Contains("kiln/host/Kiln.Replication.dll", package);
        Assert.Contains("kiln/host/Kiln.Visuals.dll", package);
    }

    private static (Manifest Manifest, byte[] Bytes) Entry(bool provider, params string[] references)
    {
        var manifest = Manifest.Parse(provider ? OrchardProviderJson() : OrchardConsumerJson());
        return (manifest, BuildManagedModAssembly(provider ? "Orchard" : "Picker", "Entry", manifest,
            [.. references.Select(r => (r, Stamp, default(AssemblyFlags), (string?)null, (byte[]?)null))]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProvidersAndUsersMayReferToEveryService(bool provider)
    {
        var (manifest, bytes) = Entry(provider, KilnServiceAssemblies.Names);
        var image = LibraryImage.VerifyEntry(manifest, bytes);
        Assert.Equal(KilnServiceAssemblies.Names, image.Services);
        Assert.Null(image.BlocksVersion);
        // Only the provided gameFunction keeps the exact Hooks service, as before this rule.
        Assert.Equal(provider ? Stamp : null, image.HooksVersion);
        Assert.Equal(provider, !image.NewServices.Contains("Kiln.Hooks"));
        Assert.Contains("Kiln.Blocks", image.NewServices);
    }

    [Theory]
    [InlineData("Orchard2")]
    [InlineData("SampleLib.Api")]
    [InlineData("AcmeMarket")]
    [InlineData("kiln.vfx")]
    public void AnotherModsAssemblyStaysRefused(string assembly)
    {
        var (manifest, bytes) = Entry(false, assembly);
        var why = Assert.Throws<InvalidDataException>(() => LibraryImage.VerifyEntry(manifest, bytes)).Message;
        Assert.Contains($"picker 1.0.0: portable binding 1 cannot reference CLR assembly {assembly}. Use generated keys or a separate required adapter.", why);
    }

    [Theory]
    [InlineData("Kiln.Nonsense")]
    [InlineData("Kiln.Host")]
    [InlineData("Kiln.Sdk")]
    [InlineData("Kiln.TestKit")]
    [InlineData("Kiln.Example")]
    public void AKilnAssemblyThatIsNoServiceIsNamedInThePlainReason(string assembly)
    {
        var (manifest, bytes) = Entry(false, assembly);
        Archive("picker", OrchardConsumerJson(), ("Picker.dll", bytes));
        var why = Assert.Throws<InvalidDataException>(() => LibraryImage.VerifyEntry(manifest, bytes)).Message;
        Assert.Contains($"cannot reference CLR assembly {assembly}. This Kiln offers mods no service of that name. " +
            "If the mod was built with a newer Kiln, update Kiln.", why);
        var host = new FakeHost();
        using var manager = NewManager(host, Options());
        manager.LoadAll();
        Assert.Empty(manager.Mods);
        Assert.True(host.Lines.Exists(l => l.Contains("picker") && l.Contains(assembly + ". This Kiln offers mods no service")), host.Dump());
    }

    [Theory]
    [InlineData("0.1.0.0")]
    [InlineData("9.0.0.0")]
    public void AServiceResolvesWhateverVersionTheModWasBuiltWith(string version)
    {
        // Kiln 1.0 stamps its assemblies 1.0.0.0, and a mod built with 33.27 refers to 0.2.0.0.
        var (manifest, bytes) = Entry(false, "Kiln.Vfx");
        var context = new ModLoadContext("picker", ModsDir, library: LibraryImage.VerifyEntry(manifest, bytes));
        try
        {
            var vfx = context.LoadFromAssemblyName(new AssemblyName("Kiln.Vfx") { Version = Version.Parse(version) });
            Assert.Equal("Kiln.Vfx", vfx.GetName().Name);
            Assert.Same(AssemblyLoadContext.GetLoadContext(typeof(ModManager).Assembly), AssemblyLoadContext.GetLoadContext(vfx));
        }
        finally { context.Unload(); }
    }

    [Fact]
    public void AServiceThisKilnDoesNotShipIsOneLineAndNoneOfTheModsCodeRuns()
    {
        // Stands in for an older or incomplete kiln/host: a service of the list that is not beside Kiln.Host here.
        var service = KilnServiceAssemblies.Names.First(n => !File.Exists(Path.Combine(AppContext.BaseDirectory, n + ".dll")));
        Archive("orchard", OrchardProviderJson(), ("Orchard.dll", Entry(true, "Kiln.Vfx", service).Bytes));
        var host = new FakeHost();
        using var manager = NewManager(host, Options());
        manager.LoadAll();
        Assert.Empty(manager.Mods);
        var line = Assert.Single(host.Lines, l => l.Contains(service));
        Assert.StartsWith($"Error: orchard needs a newer Kiln runtime (it uses {service}.dll, which runtime 0.2.0-dev.33.27 doesn't have", line);
        Assert.Empty(host.OwnerIds.Values.Where(o => o.Contains("orchard")));
    }

    // As Kiln.Sdk stamps a mod: the Kiln build it was compiled against.
    private static string BuiltWith(string manifest, string version)
    {
        var json = JsonNode.Parse(manifest)!.AsObject();
        json["kilnBuild"] = new JsonObject { ["version"] = version, ["created"] = "2026-12-22T10:00:00Z" };
        return json.ToJsonString();
    }

    private static readonly KilnBuild Release = new("1.0.0+20270110.def5678", "2027-01-10T10:00:00Z");

    [Fact]
    public void AServiceMissingFromALibraryBuiltWithABetaNamesTheBeta()
    {
        var service = KilnServiceAssemblies.Names.First(n => !File.Exists(Path.Combine(AppContext.BaseDirectory, n + ".dll")));
        Archive("orchard", BuiltWith(OrchardProviderJson(), "1.0.0+20261222.abc1234.beta.2"), ("Orchard.dll", Entry(true, "Kiln.Vfx", service).Bytes));
        var host = new FakeHost();
        using var manager = NewManager(host, Options(build: Release));
        manager.LoadAll();
        Assert.Empty(manager.Mods);
        Assert.StartsWith($"Error: orchard uses {service}.dll, which runtime 1.0.0+20270110.def5678 doesn't have. " +
            "Likely reason: it was built with 1.0.0 beta 2; build it again for 1.0.0", Assert.Single(host.Lines, l => l.Contains(service)));
    }

    [Theory]
    [InlineData("1.0.0+20261222.abc1234.beta.2", "orchard failed on a missing or changed member. Likely reason: it was built with 1.0.0 beta 2; build it again for 1.0.0")]
    [InlineData("1.0.0+20270110.def5678", "mod orchard 1.0.0: library construction failed. Check the entry type and its compatible bindings.")]
    public void ALibraryWhoseOwnTypeNoLongerFitsNamesTheBetaItWasBuiltWith(string built, string said)
    {
        // The runtime's words name the mod's own type and nothing of Kiln's: "Method ... in type 'Entry' ... does not have an implementation".
        var bytes = BuildManagedModAssembly("Orchard", "Entry", Manifest.Parse(OrchardProviderJson()), lacksMember: true, []);
        Archive("orchard", BuiltWith(OrchardProviderJson(), built), ("Orchard.dll", bytes));
        var host = new FakeHost();
        using var manager = NewManager(host, Options(build: Release));
        manager.LoadAll();
        Assert.Empty(manager.Mods);
        Assert.True(host.Has("Error: " + said), host.Dump());
        Assert.Equal(host.OwnerIds.Where(o => o.Value == "mod:orchard").Select(o => o.Key), host.Revoked);  // what it had is taken back
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnEffectLibraryAndItsUserLoadTogetherAndTheCallArrives(bool hosting)
    {
        Pack("EffectLibrary");
        Pack("EffectUser");
        var host = new FakeHost();
        var player = "";
        host.OnLine = text => { if (text.Contains("played burst")) player = ModContext.CurrentMod?.Info.Id ?? ""; };
        using var manager = NewManager(host, Options(hosting ? ManifestSide.Client : ManifestSide.Server));
        manager.LoadAll();
        if (hosting) manager.StartHosting();
        Assert.True(manager.Mods.Count == 2, host.Dump());
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "world");
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("played burst with 'tint=#40a0ff size=2'"), host.Dump());
        Assert.True(host.Has("asked, True"), host.Dump());
        Assert.Equal("sparks", player);  // what the library plays is the library's
        Assert.All(manager.Mods, m => Assert.Equal(0, m.Faults));

        // A required library takes its user along, the user first, as with an exports dependency.
        var gone = new List<string>();
        foreach (var mod in manager.Mods.ToList()) mod.ModContext.UnloadStarting += () => { gone.Add(mod.Id); return null; };
        Assert.True(manager.Unload("sparks", out _), host.Dump());
        Assert.Equal(["sparks-user", "sparks"], gone);
        Assert.Empty(manager.Mods);
    }

    [Fact]
    public void ReloadingTheLibraryBringsItsUserBackOnTheNewOne()
    {
        // A library players need too (clients mod) asks for a restart instead, whatever services it uses.
        Pack("EffectLibrary", m => { m["side"] = "server"; m["clients"] = "none"; });
        Pack("EffectUser");
        var host = new FakeHost();
        using var manager = NewManager(host, Options());
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "world");
        manager.Pre(Tick(1), []);
        Assert.Single(host.Lines, l => l.Contains("played burst"));
        Assert.True(manager.Reload("sparks", out var why), why + host.Dump());
        Assert.Equal(["sparks", "sparks-user"], manager.Mods.Select(m => m.Id));
        manager.Pre(Tick(2), []);
        Assert.Equal(2, host.Lines.Count(l => l.Contains("played burst")));
        Assert.All(manager.Mods, m => Assert.Equal(0, m.Faults));
    }

    private static ModManagerOptions Options(ManifestSide side = ManifestSide.Server, KilnBuild? build = null) => new()
    {
        KilnVersion = "0.2.0-dev.33.27", Side = side, Libraries = LibraryInstallation.Installed, KilnBuild = build,
    };

    private void Pack(string sample, Action<JsonObject>? change = null)
    {
        var folder = Install(sample, sample);
        if (change is not null)
        {
            var file = Path.Combine(folder, Manifest.FileName);
            var manifest = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            change(manifest);
            File.WriteAllText(file, manifest.ToJsonString());
        }
        ZipFile.CreateFromDirectory(folder, Path.Combine(ModsDir, sample + ".kiln"));
        Directory.Delete(folder, recursive: true);
    }

    private void Archive(string id, string manifest, params (string Name, byte[] Bytes)[] files)
    {
        using var zip = ZipFile.Open(Path.Combine(ModsDir, id + ".kiln"), ZipArchiveMode.Create);
        using (var writer = new StreamWriter(zip.CreateEntry(Manifest.FileName).Open())) writer.Write(manifest);
        foreach (var (name, bytes) in files)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(bytes);
        }
    }
}
