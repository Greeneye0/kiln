// SPDX-License-Identifier: MIT
#if KILN_NUMBER_FIXTURE
#pragma warning disable KILNX036
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryAppliedPrices : ModsFixture
{
    private sealed unsafe class Prices : ILibraryNumberSource, ILibraryNumberWatch, IDisposable
    {
        private const string Dll = "kiln_number_fixture";
        [DllImport(Dll)] private static extern nint price_stage(byte[] bytes, nuint size);
        [DllImport(Dll)] private static extern void price_close();
        [DllImport(Dll)] private static extern int price_current(ulong revision);
        [DllImport(Dll)] private static extern int price_read(ulong* row, byte* version);
        [DllImport(Dll)] internal static extern void price_owner(ulong owner);
        [DllImport(Dll)] internal static extern int price_mask(int enabled);
        private readonly string _digest;

        internal Prices(FakeHost host, string package, bool mismatch = false)
        {
            using var file = ZipFile.OpenRead(package);
            using var source = file.GetEntry("registries/prices.json")!.Open();
            using var buffer = new MemoryStream();
            source.CopyTo(buffer);
            if (mismatch) buffer.WriteByte(32);
            var bytes = buffer.ToArray();
            _digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var table = price_stage(bytes, (nuint)bytes.Length);
            Assert.NotEqual(0, table);
            host.Services["kiln.registry.declared"] = table;
        }

        public ILibraryNumberWatch? Attach(LibraryNumber input, string digest) =>
            digest == _digest && input is { Registry: "market:prices", Entry: "market:torch",
                Field: "price", Contributor: "rates", Key: "starter" } ? this : null;

        public bool Current(ulong revision) => price_current(revision) != 0;
        public AppliedNumber? Read()
        {
            ulong* row = stackalloc ulong[10];
            byte* version = stackalloc byte[32];
            if (price_read(row, version) == 0) return null;
            var ops = row[5] switch { 2 => "set", 3 => "number", _ => "unknown" };
            var applies = row[6] switch { 1 => "now", 2 => "worldLoad", 3 => "restart", _ => "unknown" };
            return new(row[0], (int)row[1], SemVersion.Parse(Marshal.PtrToStringUTF8((nint)version)!),
                (int)row[2], (int)row[3], (int)row[4], ops, applies, row[7], row[8] != 0, row[9] != 0);
        }
        public void Dispose() => price_close();
    }

    private string LoadPackages(bool reverse)
    {
        var folder = Environment.GetEnvironmentVariable("KILN_NUMBER_PACKAGES")
            ?? throw new InvalidOperationException("Pack the fixtures first.");
        string[] ids = ["rates", "market", "shop", "guild"];
        if (reverse) Array.Reverse(ids);
        foreach (var (id, i) in ids.Select((id, i) => (id, i)))
            File.Copy(Assert.Single(Directory.EnumerateFiles(folder, id + "-*.kiln")), Path.Combine(ModsDir, i + ".kiln"));
        return Path.Combine(ModsDir, Array.IndexOf(ids, "market") + ".kiln");
    }

    private static JsonElement Fact(string file, string name)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        return doc.RootElement.GetProperty("mods").EnumerateArray().Single(row => row.GetProperty("id").GetString() == "market")
            .GetProperty("library").GetProperty("members").EnumerateArray()
            .Single(member => member.GetProperty("id").GetString() == "market:api." + name).Clone();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RealNamedSetFlowsThroughTheV1ServiceAndUnchangedConsumers(bool reverse)
    {
        var host = new FakeHost();
        using var prices = new Prices(host, LoadPackages(reverse));
        var file = Path.Combine(LogsDir, "mods.json");
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, Numbers = prices, ModsJsonFile = file });
        manager.PreparePackageFiles();
        manager.LoadAll();
        Assert.True(manager.Mods.Count == 4, host.Dump());
        var owner = manager.Find("rates")!.Owner;
        Prices.price_owner(owner);
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Rates submitted a 120% torch price"), host.Dump());
        Assert.False(host.Has("Shop quote ="), host.Dump());
        var live = prices.Read()!;
        Assert.Equal((owner, true, true, 120), (live.Contributor, live.Accepted, live.Effective, live.Value));
        manager.Pre(Tick(40), []);
        Assert.True(host.Has("Shop quote = 115 gold") && host.Has("Guild saw 115 gold"), host.Dump());
        Assert.Equal("Ready", Fact(file, "quote").GetProperty("status").GetString());
        Assert.Equal(1, Prices.price_mask(1));
        Assert.False(prices.Current(live.Revision));
        Assert.True(prices.Read() is { Accepted: true, Effective: false, Value: 120 });
        manager.Pre(Tick(80), []);
        Assert.Equal("requiredEdit", Fact(file, "quote").GetProperty("conflictField").GetString());
        Assert.Equal(["market", "rates"], Fact(file, "quote").GetProperty("chain").EnumerateArray().Select(n => n.GetString()));
        Assert.Contains("Restore the named edit from rates", Fact(file, "quote").GetProperty("remedy").GetString());
        if (!reverse) LibraryIntegrationTests.ExportReport(file, "overridden", Environment.GetEnvironmentVariable("KILN_NUMBER_PACKAGES"));
        Assert.Equal("Ready", Fact(file, "discount").GetProperty("status").GetString());
        Assert.Single(host.Lines, l => l.Contains("Shop quote ="));
        Assert.Equal(1, Prices.price_mask(0));
        Assert.False(prices.Current(live.Revision));
        manager.Pre(Tick(120), []);
        Assert.Equal(2, host.Lines.Count(l => l.Contains("Shop quote = 115 gold")));
        var old = manager.Find("market");
        var result = manager.ReloadCore("market");
        Assert.False(result.Ok);
        Assert.Contains("RestartRequired", result.Message);
        Assert.Same(old, manager.Find("market"));
        Prices.price_owner(0);
        Assert.True(prices.Read() is { Accepted: false, Effective: false, Value: 100 });
        manager.Pre(Tick(160), []);
        Assert.Equal("Unavailable", Fact(file, "quote").GetProperty("status").GetString());
        Assert.DoesNotContain(host.Lines, l => l.Contains("Shop quote = 95"));
        Assert.All(manager.Mods, mod => Assert.Equal(0, mod.Faults));
        manager.UnloadAll("done");
    }

    [Fact]
    public void HostedAuthorityReusesOnlyTheColdRegistryAndRechecksTheNewContributorOwner()
    {
        var server = false;
        var host = new FakeHost { ServerWorldThread = () => server };
        using var prices = new Prices(host, LoadPackages(true));
        using var manager = NewManager(host, new() { Side = ManifestSide.Client, HostedServerMods = true,
            Libraries = LibraryTarget.Fixture, Numbers = prices });
        manager.PreparePackageFiles();
        manager.LoadAll();
        Assert.Empty(manager.Mods);
        ulong retired = 0;
        for (ulong world = 1; world <= 2; world++)
        {
            server = true;
            Assert.Equal(4, manager.StartHosting().Count);
            ulong owner = manager.Find("rates")!.Owner;
            Assert.NotEqual(retired, owner);
            Prices.price_owner(owner);
            manager.LibraryWorldChanged(LibraryRole.Authority, world, "host-" + world);
            manager.Pre(Tick(4 * world), []);
            Assert.Equal((int)world - 1, host.Lines.Count(line => line.Contains("Shop quote =")));
            manager.Pre(Tick(4 * world + 1), []);
            Assert.True(host.Lines.Count(line => line.Contains("Shop quote = 115 gold")) == (int)world, host.Dump());
            var current = prices.Read()!;
            Assert.Equal(owner, current.Contributor);
            Assert.Equal(4, manager.StopHosting("end").Count);
            Prices.price_owner(0);
            Assert.False(prices.Current(current.Revision));
            server = false;
            manager.LibraryWorldChanged(LibraryRole.Client, world, "joined-" + world);
            manager.Pre(Tick(4 * world + 2), []);
            Assert.Empty(manager.Mods);
            retired = owner;
        }
    }

    [Fact]
    public void AValidDeployedSchemaFromDifferentBytesDoesNotProveTheSelectedInventory()
    {
        var host = new FakeHost();
        using var prices = new Prices(host, LoadPackages(false), mismatch: true);
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, Numbers = prices });
        manager.LoadAll();
        Assert.True(manager.Mods.Count == 4, host.Dump());
        Prices.price_owner(manager.Find("rates")!.Owner);
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        manager.Pre(Tick(2), []);
        Assert.True(prices.Read() is { Effective: true, Value: 120 });
        Assert.False(host.Has("Shop quote ="), host.Dump());
        Assert.True(host.Has("Shop cannot quote."), host.Dump());
        manager.UnloadAll("done");
    }
}
#endif
