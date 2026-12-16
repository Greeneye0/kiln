// SPDX-License-Identifier: MIT
#pragma warning disable KILNX031
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed unsafe class PreflightCapabilityTests : ModsFixture
{
    private sealed class NativeCapsProbe
    {
        public string KilnDir = "";
        public string ModsDir = "";
        public string DataDir = "";
        public uint Side = KilnAbi.SideServer;
        public bool ExposeCaps = true;
        public readonly HashSet<string> SigdbFeatures = new(StringComparer.Ordinal);
        public readonly Dictionary<string, Capability> Rows = new(StringComparer.Ordinal);
        public readonly List<string> Logs = [];
        public int OwnerCreateCalls;
    }

    private static NativeCapsProbe? s_probe;
    private static readonly byte[] s_versionUtf8 = "0.2.0-dev.33.9"u8.ToArray();
    private static byte[] s_rowName = [];
    private static byte[] s_rowText = [];
    private static byte[] s_rowSource = [];
    private static Capabilities.CapsTable s_capsTable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static KilnStr ProbeVersion()
    {
        fixed (byte* p = s_versionUtf8) return new KilnStr { Ptr = p, Len = (nuint)s_versionUtf8.Length };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ProbeLog(ulong owner, int level, KilnStr text) =>
        s_probe?.Logs.Add($"{(LogLevel)level}: {text}");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte ProbeFeature(KilnStr name) =>
        s_probe is { } probe && probe.SigdbFeatures.Contains(name.ToString()) ? (byte)1 : (byte)0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ProbePath(int kind, byte* buf, nuint cap, nuint* len)
    {
        var probe = s_probe!;
        var value = kind switch
        {
            KilnAbi.PathKiln => probe.KilnDir,
            KilnAbi.PathMods => probe.ModsDir,
            KilnAbi.PathData => probe.DataDir,
            _ => "",
        };
        var bytes = Encoding.UTF8.GetBytes(value);
        if (len != null) *len = (nuint)bytes.Length;
        if (buf == null) return KilnAbi.Ok;
        if (cap < (nuint)bytes.Length) return KilnAbi.ErrBufferTooSmall;
        bytes.CopyTo(new Span<byte>(buf, bytes.Length));
        return KilnAbi.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong ProbeOwnerCreate(KilnStr _)
    {
        if (s_probe is not null) s_probe.OwnerCreateCalls++;
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ProbeOwnerRevoke(ulong _) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ProbeSide() => s_probe?.Side ?? KilnAbi.SideServer;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* ProbeService(KilnStr name, uint minVersion)
    {
        if (s_probe is not { ExposeCaps: true }) return null;
        if (name.ToString() != Capabilities.ServiceName || minVersion > Capabilities.ServiceVersion) return null;
        return Unsafe.AsPointer(ref s_capsTable);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ProbeCapsFind(NativeStr name, Capabilities.CapRow* outRow)
    {
        if (outRow == null || outRow->Size < (uint)sizeof(Capabilities.CapRow)) return KilnAbi.ErrInvalidArgument;
        var key = name.ToString();
        if (s_probe is not { } probe || !probe.Rows.TryGetValue(key, out var cap)) return KilnAbi.ErrNotFound;
        s_rowName = GC.AllocateArray<byte>(Encoding.UTF8.GetByteCount(cap.Name), pinned: true);
        Encoding.UTF8.GetBytes(cap.Name, s_rowName);
        s_rowText = GC.AllocateArray<byte>(Encoding.UTF8.GetByteCount(cap.ReasonText), pinned: true);
        Encoding.UTF8.GetBytes(cap.ReasonText, s_rowText);
        s_rowSource = GC.AllocateArray<byte>(Encoding.UTF8.GetByteCount(cap.Source), pinned: true);
        Encoding.UTF8.GetBytes(cap.Source, s_rowSource);
        outRow->State = (uint)cap.State;
        outRow->Reason = (uint)cap.Reason;
        outRow->Flags = cap.SessionDependent ? 1u : 0u;
        outRow->Name = new NativeStr { Ptr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(s_rowName)), Len = (nuint)s_rowName.Length };
        outRow->Text = new NativeStr { Ptr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(s_rowText)), Len = (nuint)s_rowText.Length };
        outRow->Source = new NativeStr { Ptr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(s_rowSource)), Len = (nuint)s_rowSource.Length };
        return KilnAbi.Ok;
    }

    private KilnApi MakeApi()
    {
        s_capsTable = new Capabilities.CapsTable
        {
            Header = new ServiceHeader { Size = (uint)sizeof(Capabilities.CapsTable), Version = Capabilities.ServiceVersion },
            Find = &ProbeCapsFind,
        };
        return new KilnApi
        {
            Size = (uint)sizeof(KilnApi),
            AbiVersion = KilnAbi.Version,
            Version = &ProbeVersion,
            Log = &ProbeLog,
            Feature = &ProbeFeature,
            Path = &ProbePath,
            OwnerCreate = &ProbeOwnerCreate,
            OwnerRevoke = &ProbeOwnerRevoke,
            Service = &ProbeService,
            Side = &ProbeSide,
        };
    }

    private string PackFolder(string folder)
    {
        var archive = folder + ".kiln";
        ZipFile.CreateFromDirectory(folder, archive);
        Directory.Delete(folder, recursive: true);
        return archive;
    }

    private Dictionary<string, (string Directory, string Source)> ReadIndex()
    {
        var path = ModFilesIndex.PathFor(Path.Combine(Root, "state"), Environment.ProcessId);
        Assert.True(File.Exists(path), $"expected mod file index at {path}");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("mods").EnumerateArray().ToDictionary(
            e => e.GetProperty("id").GetString()!,
            e => (e.GetProperty("directory").GetString()!, e.GetProperty("source").GetString()!),
            StringComparer.Ordinal);
    }

    private static Capability LookupFrom(Dictionary<string, Capability> rows, string name) =>
        rows.TryGetValue(name, out var row)
            ? row
            : new Capability(name, CapabilityState.Unavailable, CapabilityReason.Unknown, "no capability of this name is registered", "");

    private static void SetPrepared(ModManager manager, ModManager.PreparedPackages prepared) =>
        typeof(ModManager).GetField("_packages", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, prepared);

    [Fact]
    public void KilnBootModWithResourcePatchesCapabilitySurvivesNativePreflightAndLoadsAfterPlugins()
    {
        var folder = WriteManifest("grounding-hook-expanded",
            """{"id":"grounding-hook-expanded","name":"Grounding Hook Expanded","version":"1.0.0","apiVersion":"0.2","side":"both","boot":true,"features":["mods.boot.resource_patches"]}""");
        var archive = PackFolder(folder);

        s_probe = new NativeCapsProbe
        {
            KilnDir = Root,
            ModsDir = ModsDir,
            DataDir = DataDir,
            Side = KilnAbi.SideClient,
            SigdbFeatures = { "tick", "mods.boot" },
            Rows =
            {
                ["tick"] = new("tick", CapabilityState.Available, CapabilityReason.None, "", "sigdb"),
                ["mods.boot"] = new("mods.boot", CapabilityState.Available, CapabilityReason.None, "", "sigdb"),
            },
        };
        ModManager.PreparedPackages? prepared = null;
        try
        {
            var api = MakeApi();
            PackageContentBootstrap.Prepare(&api);
            prepared = PackageContentBootstrap.TakePrepared();

            Assert.Equal(0, s_probe.OwnerCreateCalls);
            Assert.NotNull(prepared);
            var index = ReadIndex();
            Assert.True(index.TryGetValue("grounding-hook-expanded", out var row), "boot .kiln mod must remain in mod-files index during preflight");
            Assert.Equal(archive, row.Source);
            Assert.True(File.Exists(Path.Combine(row.Directory, Manifest.FileName)));

            // After boot_svc::decide and load_plugins, kiln-content registers mods.boot.resource_patches = Available.
            var runtimeRows = new Dictionary<string, Capability>(s_probe.Rows, StringComparer.Ordinal)
            {
                ["mods.boot.resource_patches"] = new("mods.boot.resource_patches", CapabilityState.Available, CapabilityReason.None, "", "service:kiln-content.dll"),
            };
            var host = new FakeHost { Feature = f => s_probe.SigdbFeatures.Contains(f) };
            using var manager = NewManager(host, new ModManagerOptions
            {
                Side = ManifestSide.Client,
                HostedServerMods = true,
                KilnVersion = "0.2.0-dev.33.9",
                HasFeature = host.HasFeature,
                Capability = name => LookupFrom(runtimeRows, name),
            });
            SetPrepared(manager, prepared);
            manager.PreparePackageFiles();
            Assert.True(ReadIndex().ContainsKey("grounding-hook-expanded"));
            var bootCandidates = manager.BootCandidates();
            var roles = manager.ResolveBootRoles(bootCandidates, out _);
            Assert.Single(roles);
            Assert.Equal(BootRoles.Client | BootRoles.HostedServer, roles[row.Directory]);
            BootGeneration.Record(1,
                [new BootModReport("grounding-hook-expanded", 1, BootModState.Committed, [], [])],
                new Dictionary<string, IReadOnlyList<BootStaged>>());
            manager.LoadAll();
            Assert.NotNull(manager.Find("grounding-hook-expanded"));
        }
        finally
        {
            BootGeneration.Record(0, [], new Dictionary<string, IReadOnlyList<BootStaged>>());
            s_probe = null;
            _ = PackageContentBootstrap.TakePrepared();
        }
    }

    [Fact]
    public void FolderBootModAlongsideKilnModSurvivesPreflight()
    {
        var bootFolder = WriteManifest("folder-boot",
            """{"id":"folder-boot","name":"Folder Boot","version":"1.0.0","apiVersion":"0.2","side":"both","boot":true,"features":["mods.boot.resource_patches"]}""");
        var kilnFolder = WriteManifest("other-pack",
            """{"id":"other-pack","name":"Other Pack","version":"1.0.0","apiVersion":"0.2","side":"both"}""");
        var archive = PackFolder(kilnFolder);

        s_probe = new NativeCapsProbe
        {
            KilnDir = Root,
            ModsDir = ModsDir,
            DataDir = DataDir,
            Side = KilnAbi.SideClient,
            SigdbFeatures = { "tick", "mods.boot" },
            Rows =
            {
                ["tick"] = new("tick", CapabilityState.Available, CapabilityReason.None, "", "sigdb"),
                ["mods.boot"] = new("mods.boot", CapabilityState.Available, CapabilityReason.None, "", "sigdb"),
            },
        };
        try
        {
            var api = MakeApi();
            PackageContentBootstrap.Prepare(&api);
            var index = ReadIndex();
            Assert.Equal(["folder-boot", "other-pack"], index.Keys.Order(StringComparer.Ordinal).ToArray());
            Assert.Equal(bootFolder, index["folder-boot"].Directory);
            Assert.Equal(archive, index["other-pack"].Source);
        }
        finally
        {
            s_probe = null;
            _ = PackageContentBootstrap.TakePrepared();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void KilnModAndLibraryWithServiceCapabilitiesDeferAtPreflightAndEnforceAtHostRuntimeStart(bool pluginsLoaded)
    {
        var plainFolder = WriteManifest("service-mod",
            """{"id":"service-mod","name":"Service Mod","version":"1.0.0","apiVersion":"0.2","features":["kiln.items","items.storage","content.new","registry.items.weight"]}""");
        PackFolder(plainFolder);

        var libFolder = Install("Market", "market");
        var manifestPath = Path.Combine(libFolder, Manifest.FileName);
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["features"] = new JsonArray("kiln.items", "registry.items.weight");
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        var libArchive = PackFolder(libFolder);

        var preflightRows = new Dictionary<string, Capability>(StringComparer.Ordinal)
        {
            ["tick"] = new("tick", CapabilityState.Available, CapabilityReason.None, "", "sigdb"),
        };
        var preflightHost = new FakeHost { Feature = f => f == "tick" };
        PackageContentBootstrap.Prepare(preflightHost, ModsDir, DataDir, HostProfile.Legacy, pin: true, new ModManagerOptions
        {
            Profile = HostProfile.Legacy,
            Libraries = LibraryTarget.Fixture,
            KilnVersion = "0.2.0-dev.33.9",
            HasFeature = preflightHost.HasFeature,
            Capability = name => LookupFrom(preflightRows, name),
        });
        var prepared = PackageContentBootstrap.TakePrepared();
        Assert.NotNull(prepared);

        // Both the regular .kiln mod and .kiln library survive preflight, and the library has no preflight refusal pin.
        var preflightIndex = ReadIndex();
        Assert.True(preflightIndex.ContainsKey("service-mod"));
        Assert.True(preflightIndex.ContainsKey("market"));
        Assert.Null(prepared!.Preflight![libArchive].Refusal);

        var runtimeRows = new Dictionary<string, Capability>(preflightRows, StringComparer.Ordinal);
        if (pluginsLoaded)
        {
            runtimeRows["kiln.items"] = new("kiln.items", CapabilityState.Available, CapabilityReason.None, "v1", "service:kiln-items.dll");
            runtimeRows["items.storage"] = new("items.storage", CapabilityState.Available, CapabilityReason.None, "", "service:kiln-items.dll");
            runtimeRows["content.new"] = new("content.new", CapabilityState.Available, CapabilityReason.None, "", "service:kiln-content.dll");
            runtimeRows["registry.items.weight"] = new("registry.items.weight", CapabilityState.Available, CapabilityReason.None, "", "service:kiln-content.dll");
        }
        else
        {
            runtimeRows["kiln.items"] = new("kiln.items", CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "kiln-items.dll not loaded", "core");
        }

        var runtimeHost = new FakeHost { Feature = f => f == "tick" };
        using var manager = NewManager(runtimeHost, new ModManagerOptions
        {
            Profile = HostProfile.Legacy,
            Libraries = LibraryTarget.Fixture,
            KilnVersion = "0.2.0-dev.33.9",
            HasFeature = runtimeHost.HasFeature,
            Capability = name => LookupFrom(runtimeRows, name),
        });
        SetPrepared(manager, prepared);
        manager.PreparePackageFiles();
        var runtimeIndex = ReadIndex();
        manager.LoadAll();

        if (pluginsLoaded)
        {
            Assert.True(runtimeIndex.ContainsKey("service-mod"));
            Assert.True(runtimeIndex.ContainsKey("market"));
            Assert.NotNull(manager.Find("service-mod"));
            Assert.NotNull(manager.Find("market"));
        }
        else
        {
            Assert.Empty(runtimeIndex);
            Assert.Null(manager.Find("service-mod"));
            Assert.Null(manager.Find("market"));
            Assert.True(runtimeHost.Has("kiln-items.dll not loaded"), runtimeHost.Dump());
            Assert.False(runtimeHost.Has("was refused at preflight"), runtimeHost.Dump());
        }
    }

    [Fact]
    public void PreflightStillRejectsKnownUnavailableSigdbHoldsSessionSideApiDisabledAndResolvesDuplicates()
    {
        PackFolder(WriteManifest("missing-sigdb",
            """{"id":"missing-sigdb","version":"1.0.0","apiVersion":"0.2","features":["items.fuel"]}"""));
        PackFolder(WriteManifest("held-cap",
            """{"id":"held-cap","version":"1.0.0","apiVersion":"0.2","features":["held.feature"]}"""));
        PackFolder(WriteManifest("wrong-side-cap",
            """{"id":"wrong-side-cap","version":"1.0.0","apiVersion":"0.2","features":["kiln.client"]}"""));
        PackFolder(WriteManifest("session-cap",
            """{"id":"session-cap","version":"1.0.0","apiVersion":"0.2","features":["items.moves"]}"""));
        PackFolder(WriteManifest("client-only",
            """{"id":"client-only","version":"1.0.0","apiVersion":"0.2","side":"client"}"""));
        PackFolder(WriteManifest("bad-api",
            """{"id":"bad-api","version":"1.0.0","apiVersion":"999"}"""));
        var disabled = WriteManifest("disabled-mod",
            """{"id":"disabled-mod","version":"1.0.0","apiVersion":"0.2"}""");
        File.WriteAllText(Path.Combine(disabled, ".disabled"), "");
        // Duplicate id: first copy requires a known-unavailable sigdb feature; second copy requires an unregistered service row.
        WriteManifest("dup-a",
            """{"id":"dup","version":"1.0.0","apiVersion":"0.2","features":["items.fuel"]}""");
        var dupWinner = WriteManifest("dup-b",
            """{"id":"dup","version":"2.0.0","apiVersion":"0.2","features":["mods.boot.resource_patches"]}""");

        s_probe = new NativeCapsProbe
        {
            KilnDir = Root,
            ModsDir = ModsDir,
            DataDir = DataDir,
            Side = KilnAbi.SideServer,
            SigdbFeatures = { "tick" },
            Rows =
            {
                ["tick"] = new("tick", CapabilityState.Available, CapabilityReason.None, "", "sigdb"),
                ["items.fuel"] = new("items.fuel", CapabilityState.Unavailable, CapabilityReason.SymbolMissing, "symbol items/FuelTick: 0 matches", "sigdb"),
                ["held.feature"] = new("held.feature", CapabilityState.Unavailable, CapabilityReason.Policy, "game test pending: check-1", "core"),
                ["kiln.client"] = new("kiln.client", CapabilityState.Unavailable, CapabilityReason.WrongSide, "serves the game client only", "core"),
                ["items.moves"] = new("items.moves", CapabilityState.Pending, CapabilityReason.Session, "no world yet", "core") { SessionDependent = true },
            },
        };
        try
        {
            var api = MakeApi();
            PackageContentBootstrap.Prepare(&api);
            var index = ReadIndex();
            var survivor = Assert.Single(index);
            Assert.Equal("dup", survivor.Key);
            Assert.Equal(dupWinner, survivor.Value.Directory);
        }
        finally
        {
            s_probe = null;
            _ = PackageContentBootstrap.TakePrepared();
        }
    }

    [Fact]
    public void PreflightWithoutKilnCapsTableDefersUnknownFeaturesInsteadOfDroppingBootMods()
    {
        PackFolder(WriteManifest("boot-pack",
            """{"id":"boot-pack","version":"1.0.0","apiVersion":"0.2","side":"both","boot":true,"features":["mods.boot.resource_patches"]}"""));

        s_probe = new NativeCapsProbe
        {
            KilnDir = Root,
            ModsDir = ModsDir,
            DataDir = DataDir,
            Side = KilnAbi.SideClient,
            ExposeCaps = false,
            SigdbFeatures = { "tick" },
        };
        try
        {
            var api = MakeApi();
            PackageContentBootstrap.Prepare(&api);
            var index = ReadIndex();
            Assert.True(index.ContainsKey("boot-pack"));
        }
        finally
        {
            s_probe = null;
            _ = PackageContentBootstrap.TakePrepared();
        }
    }
}
