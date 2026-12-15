// SPDX-License-Identifier: MIT
#if KILN_NUMBER_FIXTURE
#pragma warning disable KILNX036
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryAppliedPrices : ModsFixture
{
    internal static LibraryTarget Target => Environment.GetEnvironmentVariable("KILN_LIBRARY_LOCAL") == "1"
        ? LibraryInstallation.Installed ?? throw new InvalidOperationException("Missing installed library binding.")
        : LibraryTarget.Fixture;

    private static bool s_published;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Server() => KilnAbi.SideServer;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void* NumberService(KilnStr name, uint revision) =>
        s_published && name.ToString() == "kiln.internal.registry.numbers" && revision == 1
            ? (void*)Prices.price_numbers() : null;

    [Fact]
    public unsafe void InstalledReaderNeedsTheLivePrivateTableAndAQualifiedBuild()
    {
        var host = new FakeHost();
        using var stage = new Prices(host, LoadPackages(false));
        var api = new KilnApi { Size = (uint)sizeof(KilnApi), AbiVersion = KilnAbi.Version, Service = &NumberService, Side = &Server };
        var build = new KilnBuildInfo { Size = (uint)sizeof(KilnBuildInfo), Side = KilnAbi.SideServer };
        s_published = true;
        try
        {
            Assert.Null(NativeLibraryNumbers.FromHost(&api, in build));
            build.Verified = 1;
            Assert.Null(NativeLibraryNumbers.FromHost(&api, in build));
            build.HooksEnabled = 1;
            build.Side = KilnAbi.SideClient;
            Assert.Null(NativeLibraryNumbers.FromHost(&api, in build));
            build.Side = KilnAbi.SideServer;
            using var reader = NativeLibraryNumbers.FromHost(&api, in build);
            Assert.NotNull(reader);
            var field = new LibraryNumber("market:prices", "market:torch", "price", SemVersion.Parse("0.3.2"),
                1, 1000, 100, "number", "now", null, null, false);
            var lease = reader.Attach(field, stage.Digest);
            Assert.NotNull(lease);
            var applied = lease.Read()!;
            Assert.True(lease.Current(applied.Revision));
            s_published = false;
            Assert.Null(NativeLibraryNumbers.FromHost(&api, in build));
            Assert.False(lease.Current(applied.Revision));
            s_published = true;
            Assert.Null(lease.Read());
            Assert.Null(reader.Attach(field, stage.Digest));
        }
        finally { s_published = false; }
    }

    internal sealed class Prices : IDisposable
    {
        private const string Dll = "kiln_number_fixture";
        [DllImport(Dll)] private static extern nint price_stage(byte[] bytes, nuint size,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string owner, [MarshalAs(UnmanagedType.LPUTF8Str)] string file);
        [DllImport(Dll)] internal static extern void price_close();
        [DllImport(Dll)] internal static extern nint price_numbers();
        [DllImport(Dll)] internal static extern void price_owner(ulong owner);
        [DllImport(Dll)] internal static extern int price_mask(int enabled);
        internal NativeLibraryNumbers Reader { get; }
        internal string Digest { get; }
        private readonly ILibraryNumberWatch? _control;
        private bool _closed;

        internal Prices(FakeHost host, string package, bool mismatch = false)
            : this(host, Declaration(package, mismatch), "market", "registries/prices.json")
        {
            // An independent control reads the actual stage even in the mismatched package case.
            _control = Reader.Attach(new("market:prices", "market:torch", "price", SemVersion.Parse("0.3.2"),
                1, 1000, 100, "number", "now", "rates", "starter", true), Digest);
            Assert.NotNull(_control);
        }

        private static byte[] Declaration(string package, bool mismatch)
        {
            using var file = ZipFile.OpenRead(package);
            using var source = file.GetEntry("registries/prices.json")!.Open();
            using var buffer = new MemoryStream();
            source.CopyTo(buffer);
            if (mismatch) buffer.WriteByte(32);
            return buffer.ToArray();
        }

        internal Prices(FakeHost host, byte[] bytes, string owner, string file)
        {
            Digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var table = price_stage(bytes, (nuint)bytes.Length, owner, file);
            Assert.NotEqual(0, table);
            host.Services["kiln.registry.declared"] = table;
            Reader = NativeLibraryNumbers.Open(price_numbers())!;
            Assert.NotNull(Reader);
        }

        internal bool Current(ulong revision) => _control!.Current(revision);
        internal AppliedNumber? Read() => _control!.Read();
        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            Reader.Dispose();
            price_close();
        }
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
        using var manager = NewManager(host, new() { Libraries = LibraryAppliedPrices.Target, Numbers = prices.Reader, ModsJsonFile = file });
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
            Libraries = LibraryAppliedPrices.Target, Numbers = prices.Reader });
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
    public void TheSameFieldCanProveDifferentInputsWithoutHardcodingAnEditor()
    {
        var host = new FakeHost();
        var path = LoadPackages(true);
        using var prices = new Prices(host, path);
        using var file = ZipFile.OpenRead(path);
        using var stream = file.GetEntry("registries/prices.json")!.Open();
        var digest = Convert.ToHexStringLower(SHA256.HashData(stream));
        var field = new LibraryNumber("market:prices", "market:torch", "price", SemVersion.Parse("0.3.2"),
            1, 1000, 100, "number", "now", null, null, false);
        Assert.Null(prices.Reader.Attach(field, new string('0', 64)));
        Assert.Null(prices.Reader.Attach(field with { Field = "missing" }, digest));
        var plain = prices.Reader.Attach(field, digest);
        var named = prices.Reader.Attach(field with { Contributor = "rates", Key = "starter", Effective = true }, digest);
        Assert.NotNull(plain);
        Assert.NotNull(named);
        Assert.NotSame(plain, named);
        var first = plain.Read()!;
        Assert.Equal(100, first.Value);
        Assert.True(plain.Current(first.Revision));
        Assert.False(named.Current(first.Revision));
        Assert.False(named.Read()!.Accepted);
        Assert.Equal(1, Prices.price_mask(1));
        Assert.False(plain.Current(first.Revision));
        Assert.Equal(120, plain.Read()!.Value);
        Assert.False(named.Read()!.Accepted);
        prices.Dispose();
        Assert.Null(plain.Read());
        Assert.False(named.Current(first.Revision));
        Assert.Null(prices.Reader.Attach(field, digest));
    }

    [Fact]
    public void AnotherRegistrySuppliesDistinctSignedFieldsAndCannotReviveAClosedView()
    {
        var host = new FakeHost();
        var bytes = """
            {
                "registrySchema":1,"registry":"harbor:fares","declaredBy":"harbor","version":"2.1.3",
                "doc":"Crossing prices and weather credits.","applies":"worldLoad",
                "fields":{"cost":{"type":"int","min":1,"max":500,"default":10,"ops":"set"},
                          "credit":{"type":"int","min":-50,"max":0,"default":-1,"ops":"number","applies":"now"}},
                "entries":{"harbor:south":{"cost":25,"credit":-5}}
            }
            """u8.ToArray();
        var input = new LibraryNumber("harbor:fares", "harbor:south", "cost", SemVersion.Parse("2.1.3"),
            1, 500, 10, "set", "worldLoad", null, null, false);
        using var first = new Prices(host, bytes, "harbor", "registries/fares.json");
        var cost = first.Reader.Attach(input, first.Digest)!;
        var credit = first.Reader.Attach(input with { Field = "credit", Minimum = -50, Maximum = 0,
            Fallback = -1, Ops = "number", Applies = "now" }, first.Digest)!;
        var live = cost.Read()!;
        Assert.Equal((25, 1, 500, 10, "set", "worldLoad", input.Version),
            (live.Value, live.Minimum, live.Maximum, live.Fallback, live.Ops, live.Applies, live.Version));
        Assert.True(credit.Read() is { Value: -5, Minimum: -50, Maximum: 0, Fallback: -1, Ops: "number", Applies: "now" });
        Assert.False(credit.Current(live.Revision));
        Assert.Null(first.Reader.Attach(input with { Entry = "harbor:north" }, first.Digest));
        Assert.Null(first.Reader.Attach(input with { Field = "Cost" }, first.Digest));
        Assert.Null(first.Reader.Attach(input with { Contributor = "market" }, first.Digest));
        Assert.Null(first.Reader.Attach(input, ""));
        Prices.price_close();
        Assert.False(cost.Current(live.Revision));
        Assert.Null(credit.Read());
        using var next = new Prices(host, bytes, "harbor", "registries/fares.json");
        var current = next.Reader.Attach(input, first.Digest)!;
        Assert.NotEqual(live.Revision, current.Read()!.Revision);
        Assert.Null(cost.Read());
    }

    [Fact]
    public unsafe void ReaderRequiresACompleteCompatiblePrivateTable()
    {
        Assert.Null(NativeLibraryNumbers.Open(0));
        uint shortPrefix = sizeof(uint);
        Assert.Null(NativeLibraryNumbers.Open((nint)(&shortPrefix)));
        var actual = *(NativeLibraryNumbers.Table*)Prices.price_numbers();
        Assert.Equal(96, sizeof(NativeLibraryNumbers.Row));
        for (var i = 0; i < 8; i++)
        {
            var bad = actual;
            switch (i)
            {
                case 0: bad.Revision++; break;
                case 1: bad.RowSize--; break;
                case 2: bad.Reserved = 1; break;
                case 3: bad.Context = 0; break;
                case 4: bad.Attach = null; break;
                case 5: bad.Read = null; break;
                case 6: bad.Current = null; break;
                case 7: bad.Close = null; break;
            }
            Assert.Null(NativeLibraryNumbers.Open((nint)(&bad)));
        }
    }

    [Fact]
    public async Task ClosingTheHostAndReadingAViewCanOverlap()
    {
        using var prices = new Prices(new FakeHost(), LoadPackages(true));
        var revision = prices.Read()!.Revision;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            for (int i = 0; i < 2000 && prices.Current(revision); i++)
                if (prices.Read() is { } current) Assert.Equal(revision, current.Revision);
        })).ToArray();
        start.SetResult();
        await Task.Yield();
        prices.Dispose();
        await Task.WhenAll(readers);
        Assert.Null(prices.Read());
        Assert.False(prices.Current(revision));
    }

    [Fact]
    public void AValidDeployedSchemaFromDifferentBytesDoesNotProveTheSelectedInventory()
    {
        var host = new FakeHost();
        using var prices = new Prices(host, LoadPackages(false), mismatch: true);
        using var manager = NewManager(host, new() { Libraries = LibraryAppliedPrices.Target, Numbers = prices.Reader });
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
