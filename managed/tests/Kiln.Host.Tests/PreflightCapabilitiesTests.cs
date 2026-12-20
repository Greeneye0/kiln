// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Host.Tests;

public sealed unsafe class PreflightCapabilitiesTests : ModsFixture
{
    private const uint CapFlagSession = 1; // KILN_CAP_FLAG_SESSION (kiln_caps.h)

    private readonly record struct FakeCapRow(CapabilityState State, CapabilityReason Reason, uint Flags = 0);

    private string StateDir => Path.Combine(Root, "state");

    public override void Dispose()
    {
        DrainPrepared();
        base.Dispose();
    }

    private static void DrainPrepared()
    {
        if (PackageContentBootstrap.TakePrepared() is not { } prepared) return;
        foreach (var files in prepared.Files.Values) files.RetirePackage();
        prepared.Files.Clear();
        foreach (var lease in prepared.Leases.Values) lease.Dispose();
        prepared.Leases.Clear();
    }

    private string PackManifest(string packageName, string manifestJson)
    {
        var staging = Directory.CreateDirectory(Path.Combine(Root, "staging-" + Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(staging, Manifest.FileName), manifestJson);
        var path = Path.Combine(ModsDir, packageName + ".kiln");
        ZipFile.CreateFromDirectory(staging, path);
        Directory.Delete(staging, true);
        return path;
    }

    private string PackTallyWithFeatures(params string[] features)
    {
        var folder = Install("Tally", "tally-staging-" + Guid.NewGuid().ToString("N"));
        var manifestPath = Path.Combine(folder, Manifest.FileName);
        var node = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        node["features"] = new JsonArray(features.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray());
        File.WriteAllText(manifestPath, node.ToJsonString());
        var package = Path.Combine(ModsDir, "tally.kiln");
        ZipFile.CreateFromDirectory(folder, package);
        Directory.Delete(folder, true);
        return package;
    }

    private List<(string Id, string Directory, string Source)> ReadModFilesIndex()
    {
        var path = ModFilesIndex.PathFor(StateDir, Environment.ProcessId);
        Assert.True(File.Exists(path), $"expected mod-files index at {path}");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("mods").EnumerateArray()
            .Select(e => (
                e.GetProperty("id").GetString()!,
                e.GetProperty("directory").GetString()!,
                e.GetProperty("source").GetString()!))
            .ToList();
    }

    private sealed class FakeNativePreflightApi : IDisposable
    {
        private static FakeNativePreflightApi? s_active;

        private readonly string _kilnDir;
        private readonly string _modsDir;
        private readonly string _dataDir;
        private readonly string _logsDir;
        private readonly string _stateDir;
        private readonly byte* _versionUtf8;
        private readonly nuint _versionLen;
        private readonly Capabilities.CapsTable* _caps;
        private readonly KilnApi* _api;
        private bool _disposed;

        public readonly Dictionary<string, FakeCapRow> Rows = new(StringComparer.Ordinal);
        public readonly List<string> Logs = [];
        public bool ExposeCaps = true;
        public bool BypassServiceVersionCheck;
        public byte HooksEnabled = 1;
        public uint Side = KilnAbi.SideClient;
        public int? FindErrorRc;
        public int FeatureCalls;
        public int CapsFindCalls;

        public KilnApi* Api => _api;

        public FakeNativePreflightApi(
            string kilnDir, string modsDir, string dataDir, string logsDir, string stateDir,
            uint? capsSizeOverride = null, uint capsVersion = Capabilities.ServiceVersion, bool nullFind = false,
            string? product = null)
        {
            if (s_active is not null)
                throw new InvalidOperationException("previous FakeNativePreflightApi was not disposed");

            _kilnDir = kilnDir;
            _modsDir = modsDir;
            _dataDir = dataDir;
            _logsDir = logsDir;
            _stateDir = stateDir;

            var versionBytes = Encoding.UTF8.GetBytes(product ?? "0.2.0-dev.33.9");
            _versionLen = (nuint)versionBytes.Length;
            _versionUtf8 = (byte*)NativeMemory.Alloc(_versionLen);
            fixed (byte* src = versionBytes)
                Buffer.MemoryCopy(src, _versionUtf8, versionBytes.Length, versionBytes.Length);

            _caps = (Capabilities.CapsTable*)NativeMemory.AllocZeroed((nuint)sizeof(Capabilities.CapsTable));
            *_caps = new Capabilities.CapsTable
            {
                Header = new ServiceHeader
                {
                    Size = capsSizeOverride ?? (uint)sizeof(Capabilities.CapsTable),
                    Version = capsVersion,
                },
                Find = nullFind ? null : &FindCap,
            };

            _api = (KilnApi*)NativeMemory.AllocZeroed((nuint)sizeof(KilnApi));
            *_api = new KilnApi
            {
                Size = (uint)sizeof(KilnApi),
                AbiVersion = KilnAbi.Version,
                Version = &GetVersion,
                Log = &OnLog,
                BuildInfo = &GetBuildInfo,
                Feature = &OnFeature,
                Path = &GetPath,
                OwnerCreate = &OnOwnerCreate,
                OwnerRevoke = &OnOwnerRevoke,
                Service = &GetService,
                Side = &GetSide,
            };

            s_active = this;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (ReferenceEquals(s_active, this)) s_active = null;
            NativeMemory.Free(_api);
            NativeMemory.Free(_caps);
            NativeMemory.Free(_versionUtf8);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static KilnStr GetVersion()
        {
            var self = s_active!;
            return new KilnStr { Ptr = self._versionUtf8, Len = self._versionLen };
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnLog(ulong owner, int level, KilnStr text) =>
            s_active?.Logs.Add($"{(LogLevel)level}: {text}");

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int GetBuildInfo(KilnBuildInfo* info)
        {
            var self = s_active!;
            if (info == null || info->Size < (uint)sizeof(KilnBuildInfo)) return KilnAbi.ErrInvalidArgument;
            info->Side = self.Side;
            info->Verified = 1;
            info->HooksEnabled = self.HooksEnabled;
            info->KilnVersion = new KilnStr { Ptr = self._versionUtf8, Len = self._versionLen };
            return KilnAbi.Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static byte OnFeature(KilnStr name)
        {
            // Simulate native api_feature (sigdb-only) returning false for plugin/service capabilities.
            Interlocked.Increment(ref s_active!.FeatureCalls);
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int GetPath(int kind, byte* buffer, nuint capacity, nuint* outLen)
        {
            var self = s_active!;
            var path = kind switch
            {
                KilnAbi.PathKiln => self._kilnDir,
                KilnAbi.PathMods => self._modsDir,
                KilnAbi.PathData => self._dataDir,
                KilnAbi.PathLogs => self._logsDir,
                KilnAbi.PathState => self._stateDir,
                _ => null,
            };
            if (path is null) return KilnAbi.ErrInvalidArgument;
            var bytes = Encoding.UTF8.GetBytes(path);
            if (outLen != null) *outLen = (nuint)bytes.Length;
            if (buffer == null || capacity < (nuint)bytes.Length) return KilnAbi.ErrBufferTooSmall;
            fixed (byte* src = bytes)
                Buffer.MemoryCopy(src, buffer, (long)capacity, bytes.Length);
            return KilnAbi.Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static ulong OnOwnerCreate(KilnStr id) => 0;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnOwnerRevoke(ulong owner) { }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void* GetService(KilnStr name, uint minVersion)
        {
            var self = s_active!;
            if (self.ExposeCaps && name.ToString() == Capabilities.ServiceName &&
                (self.BypassServiceVersionCheck || minVersion <= self._caps->Header.Version))
                return self._caps;
            return null;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static uint GetSide() => s_active!.Side;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int FindCap(NativeStr name, Capabilities.CapRow* outRow)
        {
            if (outRow == null || outRow->Size < (uint)sizeof(Capabilities.CapRow))
                return KilnAbi.ErrInvalidArgument;
            var self = s_active!;
            Interlocked.Increment(ref self.CapsFindCalls);
            if (self.FindErrorRc is { } err) return err;
            if (!self.Rows.TryGetValue(name.ToString(), out var row))
                return KilnAbi.ErrNotFound;
            outRow->State = (uint)row.State;
            outRow->Reason = (uint)row.Reason;
            outRow->Flags = row.Flags;
            return KilnAbi.Ok;
        }
    }

    private FakeNativePreflightApi CreateNativeApi(
        uint? capsSizeOverride = null, uint capsVersion = Capabilities.ServiceVersion, bool nullFind = false) =>
        new(Root, ModsDir, DataDir, LogsDir, StateDir, capsSizeOverride, capsVersion, nullFind);

    [Fact]
    public void Boot_package_with_unregistered_service_capability_is_materialized_and_indexed()
    {
        var package = PackManifest("grounding-hook",
            """{"id":"grounding-hook","version":"0.2.5","apiVersion":"0.2","side":"both","boot":true,"features":["mods.boot.resource_patches"]}""");

        using var native = CreateNativeApi();
        native.Rows["tick"] = new(CapabilityState.Available, CapabilityReason.None);
        try
        {
            PackageContentBootstrap.Prepare(native.Api);

            var row = Assert.Single(ReadModFilesIndex());
            Assert.Equal("grounding-hook", row.Id);
            Assert.Equal(package, row.Source);
            Assert.True(File.Exists(Path.Combine(row.Directory, Manifest.FileName)),
                $"expected materialized manifest in {row.Directory}");
            Assert.Equal(0, native.FeatureCalls);
            Assert.True(native.CapsFindCalls >= 1);
        }
        finally
        {
            DrainPrepared();
        }
    }

    [Fact]
    public void Unavailable_core_capability_is_rejected_at_preflight_and_valid_duplicate_is_selected()
    {
        PackManifest("a-broken",
            """{"id":"fuel-mod","version":"1.0.0","apiVersion":"0.2","side":"both","features":["items.fuel"]}""");
        var valid = PackManifest("b-valid",
            """{"id":"fuel-mod","version":"2.0.0","apiVersion":"0.2","side":"both","features":["tick"]}""");

        using var native = CreateNativeApi();
        native.Rows["items.fuel"] = new(CapabilityState.Unavailable, CapabilityReason.SymbolMissing);
        native.Rows["tick"] = new(CapabilityState.Available, CapabilityReason.None);
        try
        {
            PackageContentBootstrap.Prepare(native.Api);

            var row = Assert.Single(ReadModFilesIndex());
            Assert.Equal("fuel-mod", row.Id);
            Assert.Equal(valid, row.Source);
            Assert.Contains("\"2.0.0\"", File.ReadAllText(Path.Combine(row.Directory, Manifest.FileName)));
        }
        finally
        {
            DrainPrepared();
        }
    }

    [Fact]
    public void Single_package_with_unavailable_core_capability_is_omitted_from_mod_files_index()
    {
        PackManifest("broken",
            """{"id":"fuel-mod","version":"1.0.0","apiVersion":"0.2","side":"both","features":["items.fuel"]}""");

        using var native = CreateNativeApi();
        native.Rows["items.fuel"] = new(CapabilityState.Unavailable, CapabilityReason.SymbolMissing);
        try
        {
            PackageContentBootstrap.Prepare(native.Api);
            Assert.Empty(ReadModFilesIndex());
        }
        finally
        {
            DrainPrepared();
        }
    }

    [Theory]
    [InlineData(CapabilityState.Pending, CapabilityReason.Session, 0u)]
    [InlineData(CapabilityState.Pending, CapabilityReason.Session, CapFlagSession)]
    [InlineData(CapabilityState.Available, CapabilityReason.None, CapFlagSession)]
    public void Pending_or_session_flagged_core_capability_is_rejected_at_preflight(
        CapabilityState state, CapabilityReason reason, uint flags)
    {
        PackManifest("session-mod",
            """{"id":"session-mod","version":"1.0.0","apiVersion":"0.2","side":"both","features":["session.feature"]}""");

        using var native = CreateNativeApi();
        native.Rows["session.feature"] = new(state, reason, flags);
        try
        {
            PackageContentBootstrap.Prepare(native.Api);
            Assert.Empty(ReadModFilesIndex());
        }
        finally
        {
            DrainPrepared();
        }
    }

    [Theory]
    [InlineData(CapabilityReason.Faulted, 0u, true)]
    [InlineData(CapabilityReason.Policy, 0u, false)]
    [InlineData(CapabilityReason.ServiceMissing, 0u, false)]
    [InlineData(CapabilityReason.Faulted, CapFlagSession, false)]
    public void Tasks_pool_transient_startup_fault_is_deferred_while_permanent_unavailability_is_rejected(
        CapabilityReason reason, uint flags, bool expectedIndexed)
    {
        PackManifest("tasks-mod",
            """{"id":"tasks-mod","version":"1.0.0","apiVersion":"0.2","side":"both","features":["tasks.pool"]}""");

        using var native = CreateNativeApi();
        native.Rows["tasks.pool"] = new(CapabilityState.Unavailable, reason, flags);
        try
        {
            PackageContentBootstrap.Prepare(native.Api);
            var rows = ReadModFilesIndex();
            if (expectedIndexed) Assert.Equal("tasks-mod", Assert.Single(rows).Id);
            else Assert.Empty(rows);
        }
        finally
        {
            DrainPrepared();
        }
    }

    [Theory]
    [InlineData("1.0.0-rc.1")]
    [InlineData("0.2.0-dev.33.9")]
    public void Library_selection_checks_the_running_core_on_1x(string core)
    {
        using var native = new FakeNativePreflightApi(Root, ModsDir, DataDir, LogsDir, StateDir, product: core);
        var config = HostConfig.Default with { CommunityLibraries = true };
        var build = new KilnBuildInfo { Size = (uint)sizeof(KilnBuildInfo) };
        Assert.Equal(KilnAbi.Ok, native.Api->BuildInfo(&build));
        var installed = LibraryInstallation.Installed!;
        var expected = installed.Api.Major == 0 ||
            LibraryTarget.ProductVersion(typeof(LibraryInstallation).Assembly)!.Value.ToString() == core;
        Assert.Equal(expected, LibraryInstallation.SelectForPreflight(config, native.Api) is not null);
        Assert.Equal(expected, LibraryInstallation.Select(config, native.Api, in build) is not null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Library_package_with_service_capability_defers_preflight_and_follows_real_host_capability(bool available)
    {
        var package = PackTallyWithFeatures("mods.boot.resource_patches");
        var inspected = ModCandidate.Read(package);
        Assert.Null(inspected.Error);
        Assert.NotNull(inspected.LibraryDigest);

        var product = LibraryTarget.ProductVersion(typeof(LibraryInstallation).Assembly)!.Value.ToString();
        using var native = new FakeNativePreflightApi(Root, ModsDir, DataDir, LogsDir, StateDir, product: product);
        native.Side = KilnAbi.SideServer;
        try
        {
            PackageContentBootstrap.Prepare(native.Api);

            var preflightRow = Assert.Single(ReadModFilesIndex());
            Assert.Equal("tally", preflightRow.Id);
            Assert.Equal(package, preflightRow.Source);
            Assert.Equal(0, native.FeatureCalls);

            var host = new FakeHost();
            using var manager = NewManager(host, new ModManagerOptions
            {
                Side = ManifestSide.Server,
                Libraries = LibraryInstallation.Installed,
                KilnVersion = product,
                HasFeature = _ => false,
                Capability = name => name == "mods.boot.resource_patches"
                    ? (available
                        ? new Capability(name, CapabilityState.Available, CapabilityReason.None, "", "kiln-content")
                        : new Capability(name, CapabilityState.Unavailable, CapabilityReason.Policy,
                            "no boot phase in this process", "kiln-content"))
                    : new Capability(name, CapabilityState.Unavailable, CapabilityReason.Unknown,
                        "no capability of this name is registered", ""),
            });

            manager.PrepareGameplayHooks();
            if (available)
            {
                Assert.Equal("tally", Assert.Single(ReadModFilesIndex()).Id);
                manager.LoadAll();
                Assert.NotNull(manager.Find("tally"));
                Assert.Equal("tally", Assert.Single(ReadModFilesIndex()).Id);
                manager.UnloadAll("done");
            }
            else
            {
                Assert.Empty(ReadModFilesIndex());
                manager.LoadAll();
                Assert.Empty(manager.Mods);
                Assert.Empty(ReadModFilesIndex());
                var record = Assert.Single(manager.Records, r => r.Key == "tally");
                Assert.Equal(ModState.Failed, record.State);
                Assert.Equal(
                    "needs feature mods.boot.resource_patches, unavailable: no boot phase in this process [policy]",
                    record.Error);
            }
        }
        finally
        {
            DrainPrepared();
        }
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("small-table")]
    [InlineData("old-version")]
    [InlineData("null-find")]
    [InlineData("find-error")]
    public void Missing_invalid_or_erroring_kiln_caps_defers_service_capabilities_without_falling_back_to_api_feature(string mode)
    {
        var package = PackManifest("grounding-hook",
            """{"id":"grounding-hook","version":"0.2.5","apiVersion":"0.2","side":"both","boot":true,"features":["mods.boot.resource_patches"]}""");

        using var native = mode switch
        {
            "small-table" => CreateNativeApi(capsSizeOverride: (uint)sizeof(ServiceHeader)),
            "old-version" => CreateNativeApi(capsVersion: 0),
            "null-find" => CreateNativeApi(nullFind: true),
            _ => CreateNativeApi(),
        };
        if (mode == "absent") native.ExposeCaps = false;
        if (mode == "old-version") native.BypassServiceVersionCheck = true;
        if (mode == "find-error") native.FindErrorRc = KilnAbi.ErrInternal;

        try
        {
            PackageContentBootstrap.Prepare(native.Api);

            var row = Assert.Single(ReadModFilesIndex());
            Assert.Equal("grounding-hook", row.Id);
            Assert.Equal(package, row.Source);
            Assert.Equal(0, native.FeatureCalls);
        }
        finally
        {
            DrainPrepared();
        }
    }

    [Fact]
    public void Preflight_host_handles_null_api_edge_feature_names_and_concurrent_queries()
    {
        var nullHost = new PackageContentBootstrap.PreflightHost(0);
        Assert.False(nullHost.HasFeature(null));
        Assert.False(nullHost.HasFeature(""));
        Assert.True(nullHost.HasFeature("mods.boot.resource_patches"));
        nullHost.Log(LogLevel.Info, "no-op with null api");

        using var native = CreateNativeApi();
        native.Rows["tick"] = new(CapabilityState.Available, CapabilityReason.None);
        native.Rows["items.fuel"] = new(CapabilityState.Unavailable, CapabilityReason.SymbolMissing);
        native.Rows["tasks.pool"] = new(CapabilityState.Unavailable, CapabilityReason.Faulted);

        var host = new PackageContentBootstrap.PreflightHost((nint)native.Api);
        Assert.False(host.HasFeature(null));
        Assert.False(host.HasFeature(""));
        Assert.Equal(0, native.CapsFindCalls);

        var nonAscii = "mods.café.λ";
        var longName = new string('a', 200);
        Assert.True(host.HasFeature(nonAscii));
        Assert.True(host.HasFeature(longName));
        Assert.Equal(2, native.CapsFindCalls);

        Parallel.For(0, 64, i =>
        {
            switch (i % 6)
            {
                case 0: Assert.True(host.HasFeature("tick")); break;
                case 1: Assert.False(host.HasFeature("items.fuel")); break;
                case 2: Assert.True(host.HasFeature("tasks.pool")); break;
                case 3: Assert.True(host.HasFeature("mods.boot.resource_patches")); break;
                case 4: Assert.True(host.HasFeature(nonAscii)); break;
                default: Assert.False(host.HasFeature("")); break;
            }
        });
        Assert.Equal(0, native.FeatureCalls);
    }

    [Fact]
    public void Duplicate_boot_packages_where_first_needs_unavailable_service_capability_fall_back_to_second_at_host_start()
    {
        var first = PackManifest("a-missing-service",
            """{"id":"boot-dup","version":"1.0.0","apiVersion":"0.2","side":"both","boot":true,"features":["mods.boot.resource_patches"]}""");
        var second = PackManifest("b-valid-fallback",
            """{"id":"boot-dup","version":"2.0.0","apiVersion":"0.2","side":"both","boot":true}""");

        using var native = CreateNativeApi();
        native.Side = KilnAbi.SideServer;
        try
        {
            PackageContentBootstrap.Prepare(native.Api);
            var preflightRow = Assert.Single(ReadModFilesIndex());
            Assert.Equal("boot-dup", preflightRow.Id);
            Assert.Equal(first, preflightRow.Source);

            var host = new FakeHost();
            using var manager = NewManager(host, new ModManagerOptions
            {
                Side = ManifestSide.Server,
                KilnVersion = "0.2.0-dev.33.9",
                HasFeature = _ => false,
                Capability = name => name == "mods.boot.resource_patches"
                    ? new Capability(name, CapabilityState.Unavailable, CapabilityReason.ServiceMissing,
                        "kiln-content did not load", "kiln-content")
                    : new Capability(name, CapabilityState.Unavailable, CapabilityReason.Unknown,
                        "no capability of this name is registered", ""),
            });

            manager.PrepareGameplayHooks();
            var hostRow = Assert.Single(ReadModFilesIndex());
            Assert.Equal("boot-dup", hostRow.Id);
            Assert.Equal(second, hostRow.Source);

            var bootCandidates = manager.BootCandidates();
            var roles = manager.ResolveBootRoles(bootCandidates, out var rejected);
            var admitted = Assert.Single(roles);
            Assert.Equal(hostRow.Directory, admitted.Key);
            Assert.Equal(BootRoles.DedicatedServer, admitted.Value);
            Assert.Contains(first, rejected.Keys);
            Assert.Contains("mods.boot.resource_patches", rejected[first]);
            Assert.Contains("\"2.0.0\"", File.ReadAllText(Path.Combine(admitted.Key, Manifest.FileName)));
        }
        finally
        {
            DrainPrepared();
        }
    }

    [Fact]
    public void Safe_idle_rejects_core_capabilities_and_defers_unregistered_service_capabilities()
    {
        PackManifest("core-mod",
            """{"id":"core-mod","version":"1.0.0","apiVersion":"0.2","side":"both","features":["tick"]}""");
        PackManifest("tasks-mod",
            """{"id":"tasks-mod","version":"1.0.0","apiVersion":"0.2","side":"both","features":["tasks.pool"]}""");
        var servicePkg = PackManifest("service-mod",
            """{"id":"service-mod","version":"1.0.0","apiVersion":"0.2","side":"both","boot":true,"features":["mods.boot.resource_patches"]}""");

        using var native = CreateNativeApi();
        native.HooksEnabled = 0;
        native.Rows["tick"] = new(CapabilityState.Unavailable, CapabilityReason.Policy);
        native.Rows["tasks.pool"] = new(CapabilityState.Unavailable, CapabilityReason.Policy);
        try
        {
            PackageContentBootstrap.Prepare(native.Api);

            var row = Assert.Single(ReadModFilesIndex());
            Assert.Equal("service-mod", row.Id);
            Assert.Equal(servicePkg, row.Source);
            Assert.Equal(0, native.FeatureCalls);

            var host = new FakeHost();
            using var manager = NewManager(host, new ModManagerOptions
            {
                Side = ManifestSide.Client,
                KilnVersion = "0.2.0-dev.33.9",
                HasFeature = _ => false,
                Capability = name => new Capability(name, CapabilityState.Unavailable, CapabilityReason.Unknown,
                    "no capability of this name is registered", ""),
            });

            manager.PrepareGameplayHooks();
            Assert.Empty(ReadModFilesIndex());
        }
        finally
        {
            DrainPrepared();
        }
    }
}
