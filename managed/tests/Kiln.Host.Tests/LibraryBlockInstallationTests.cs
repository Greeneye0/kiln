// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Host.Tests;

public sealed unsafe class LibraryBlockInstallationTests : ModsFixture
{
    private static readonly Version HostVersion = typeof(LibraryInstallation).Assembly.GetName().Version!;
    private static readonly Version ApiVersion = typeof(Kiln.Mods).Assembly.GetName().Version!;

    private sealed class CustomAlc(string name, bool collectible) : AssemblyLoadContext(name, collectible)
    {
        protected override Assembly? Load(AssemblyName assemblyName) => null;
    }

    private sealed class NativeProbeState
    {
        public uint Side = KilnAbi.SideServer;
        public KilnBuildInfo Build;
        public int BuildInfoRc = KilnAbi.Ok;
        public bool HasContent = true, HasGameData = true, HasAssets = true;
        public uint ContentVersion = 4, GameDataVersion = 1, AssetsVersion = 1;
        public uint ContentSize = LibraryBlocksService.ContentMinSize;
        public uint GameDataSize = LibraryBlocksService.GameDataMinSize;
        public uint AssetsSize = LibraryBlocksService.AssetsMinSize;
        public int NullContentSlot = -1, NullGameDataSlot = -1, NullAssetsSlot = -1;
    }

    private static readonly byte[] CoreVersion = PinnedVersion();

    private static byte[] PinnedVersion()
    {
        var text = LibraryTarget.ProductVersion(typeof(LibraryInstallation).Assembly)!.Value.ToString();
        var bytes = GC.AllocateArray<byte>(System.Text.Encoding.UTF8.GetByteCount(text), pinned: true);
        System.Text.Encoding.UTF8.GetBytes(text, bytes);
        return bytes;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static KilnStr ProbeVersion()
    {
        fixed (byte* p = CoreVersion) return new KilnStr { Ptr = p, Len = (nuint)CoreVersion.Length };
    }

    private static NativeProbeState? s_probe;
    private static readonly nint[] s_contentTable = GC.AllocateArray<nint>(36, pinned: true);
    private static readonly nint[] s_gameDataTable = GC.AllocateArray<nint>(24, pinned: true);
    private static readonly nint[] s_assetsTable = GC.AllocateArray<nint>(24, pinned: true);

    [Fact]
    public void RuntimeProbeFixtureMatchesTheActualInstalledServiceTables()
    {
        // Keep the test tables independent of the host's private slot constants.
        // Compare with the structs the managed services dereference during apply.
        static Type Table(string assembly, string name) =>
            Assembly.Load(assembly).GetType($"Kiln.{name}+Table", throwOnError: true)!;
        static int Slot(Type table, string name) =>
            (Marshal.OffsetOf(table, name).ToInt32() - sizeof(ServiceHeader)) / sizeof(nint);
        static uint Through(Type table, string name) =>
            checked((uint)(Marshal.OffsetOf(table, name).ToInt32() + sizeof(nint)));

        var content = Table("Kiln.Content", "ContentNative");
        var data = Table("Kiln.Content", "GameDataNative");
        var assets = Table("Kiln.Assets", "AssetsNative");
        Assert.Equal(LibraryBlocksService.ContentMinSize, Through(content, "Info"));
        Assert.Equal(LibraryBlocksService.GameDataMinSize, Through(data, "Definitions"));
        Assert.Equal(LibraryBlocksService.AssetsMinSize, Through(assets, "ResourceData"));
        Assert.Equal(0, Slot(content, "GetStatus"));
        Assert.Equal(14, Slot(content, "RevertOwner"));
        Assert.Equal(18, Slot(content, "SubscribeReady"));
        Assert.Equal(24, Slot(content, "Define"));
        Assert.Equal(0, Slot(data, "Status"));
        Assert.Equal(14, Slot(data, "Define"));
        Assert.Equal(4, Slot(assets, "ResourcePut"));
        Assert.Equal(15, Slot(assets, "RevertOwner"));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void StubFn() { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ProbeSide() => s_probe!.Side;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ProbeBuildInfo(KilnBuildInfo* info)
    {
        if (s_probe!.BuildInfoRc != KilnAbi.Ok) return s_probe.BuildInfoRc;
        *info = s_probe.Build;
        return KilnAbi.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong ProbeOwnerCreate(KilnStr _) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ProbeOwnerRevoke(ulong _) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* ProbeService(KilnStr name, uint minVersion)
    {
        var state = s_probe!;
        var text = name.ToString();
        static void* Fill(nint[] backing, uint size, uint version, int slotCount, int nullSlot)
        {
            var stub = (nint)(delegate* unmanaged[Cdecl]<void>)&StubFn;
            for (int i = 0; i < backing.Length; i++) backing[i] = 0;
            fixed (nint* ptr = backing)
            {
                var header = (ServiceHeader*)ptr;
                header->Size = size;
                header->Version = version;
                var slots = (nint*)(header + 1);
                for (int i = 0; i < slotCount; i++) slots[i] = i == nullSlot ? 0 : stub;
                return ptr;
            }
        }
        return text switch
        {
            "kiln.content" when state.HasContent && state.ContentVersion >= minVersion =>
                Fill(s_contentTable, state.ContentSize, state.ContentVersion, 29, state.NullContentSlot),
            "kiln.gamedata" when state.HasGameData && state.GameDataVersion >= minVersion =>
                Fill(s_gameDataTable, state.GameDataSize, state.GameDataVersion, 16, state.NullGameDataSlot),
            "kiln.assets" when state.HasAssets && state.AssetsVersion >= minVersion =>
                Fill(s_assetsTable, state.AssetsSize, state.AssetsVersion, 18, state.NullAssetsSlot),
            _ => null,
        };
    }

    internal static KilnApi MakeApi(bool ownerCreate = true, bool ownerRevoke = true, bool service = true, bool buildInfo = true) => new()
    {
        Size = (uint)sizeof(KilnApi),
        AbiVersion = KilnAbi.Version,
        Version = &LibraryBlockInstallationTests.ProbeVersion,
        Side = &ProbeSide,
        BuildInfo = buildInfo ? &ProbeBuildInfo : null,
        OwnerCreate = ownerCreate ? &ProbeOwnerCreate : null,
        OwnerRevoke = ownerRevoke ? &ProbeOwnerRevoke : null,
        Service = service ? &ProbeService : null,
    };

    internal static KilnBuildInfo MakeBuild(uint side = KilnAbi.SideServer, byte verified = 1, byte hooks = 1) => new()
    {
        Size = (uint)sizeof(KilnBuildInfo),
        Side = side,
        Verified = verified,
        HooksEnabled = hooks,
    };

    internal static HostConfig EnabledConfig() => HostConfig.Default with { CommunityLibraries = true };

    private static string LocalSampleFile(string relative, [CallerFilePath] string path = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(path)!, "../../../mods/samples/Community/Local", relative));

    private static byte[] EmitSyntheticBlocksPe(
        string assemblyName = "Kiln.Blocks",
        Version? version = null,
        string? culture = null,
        string[]? pins = null,
        bool includeApiReference = true,
        bool includeQuery = true,
        bool includePlanQuery = true,
        bool includeQueryId = true)
    {
        var name = new AssemblyName(assemblyName)
        {
            Version = version ?? HostVersion,
            CultureName = culture ?? "",
        };
        var builder = new PersistedAssemblyBuilder(name, typeof(object).Assembly);
        var metaCtor = typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!;
        foreach (var pin in pins ?? [LibraryManifest.LocalPin])
            builder.SetCustomAttribute(new CustomAttributeBuilder(metaCtor, [LibraryBlocksService.RuntimePinKey, pin]));

        var module = builder.DefineDynamicModule(assemblyName + ".dll");
        var handle = module.DefineType("Kiln.BlockHandle", TypeAttributes.Public | TypeAttributes.Class);
        handle.CreateType();

        var product = module.DefineType("Kiln.BlockProduct", TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed);
        product.CreateType();

        var plan = module.DefineType("Kiln.BlockPlan", TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed);
        if (includeQueryId)
        {
            var getter = plan.DefineMethod("get_QueryId", MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
                typeof(string), Type.EmptyTypes);
            var il = getter.GetILGenerator();
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
            var prop = plan.DefineProperty("QueryId", PropertyAttributes.None, typeof(string), null);
            prop.SetGetMethod(getter);
        }
        plan.CreateType();

        var ctx = module.DefineType("Kiln.BlockCompileContext", TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed);
        if (includePlanQuery)
        {
            var callType = includeApiReference ? typeof(LibraryCall<int, int>) : typeof(object);
            var method = ctx.DefineMethod("PlanQuery", MethodAttributes.Public | MethodAttributes.HideBySig,
                plan, [typeof(string), typeof(IReadOnlyList<>).MakeGenericType(product), callType, typeof(int)]);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
        }
        ctx.CreateType();

        var blocks = module.DefineType("Kiln.Blocks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        if (includeQuery)
        {
            var bindingType = includeApiReference ? typeof(LibraryBinding<int, int>) : typeof(object);
            var worldType = includeApiReference ? typeof(LibraryWorld) : typeof(object);
            var resultType = includeApiReference ? typeof(LibraryResult<int>) : typeof(int);
            var method = blocks.DefineMethod("Query", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                resultType, [handle, bindingType, worldType]);
            var il = method.GetILGenerator();
            if (includeApiReference)
            {
                var local = il.DeclareLocal(resultType);
                il.Emit(OpCodes.Ldloca_S, local);
                il.Emit(OpCodes.Initobj, resultType);
                il.Emit(OpCodes.Ldloc_0);
            }
            else
            {
                il.Emit(OpCodes.Ldc_I4_0);
            }
            il.Emit(OpCodes.Ret);
        }
        blocks.CreateType();

        using var ms = new MemoryStream();
        builder.Save(ms);
        return ms.ToArray();
    }

    [Fact]
    public void TrustedLookupRequiresVerifiedBuildLiveNativeServicesAndOwnerControl()
    {
        var enabled = EnabledConfig();
        var disabled = HostConfig.Default with { CommunityLibraries = false };
        var state = new NativeProbeState { Build = MakeBuild(KilnAbi.SideServer) };
        s_probe = state;
        try
        {
            var api = MakeApi();
            var build = state.Build;

            Assert.Null(LibraryInstallation.Select(disabled, &api, in build));
            Assert.Null(LibraryInstallation.SelectForPreflight(disabled, &api));
            Assert.Null(LibraryInstallation.Select(enabled)!.BlockService);
            if (HostVersion.Major == 1)
            {
                var missingVersion = api;
                missingVersion.Version = null;
                Assert.Null(LibraryInstallation.Select(enabled, &missingVersion, in build));
                Assert.Null(LibraryInstallation.SelectForPreflight(enabled, &missingVersion));
            }
            Assert.Null(LibraryBlocksService.Attach(LibraryTarget.Fixture, &api, in build).BlockService);
            Assert.Null(LibraryBlocksService.AttachForPreflight(LibraryTarget.Fixture, &api).BlockService);

            // Unverified build, hooks off, side mismatch, invalid side, missing owner create/revoke.
            foreach (var bad in new[]
            {
                MakeBuild(KilnAbi.SideServer, verified: 0, hooks: 1),
                MakeBuild(KilnAbi.SideServer, verified: 1, hooks: 0),
                MakeBuild(KilnAbi.SideClient, verified: 1, hooks: 1),
                MakeBuild(99, verified: 1, hooks: 1),
            })
            {
                var b = bad;
                state.Build = b;
                Assert.Null(LibraryInstallation.Select(enabled, &api, in b)!.BlockService);
                Assert.Null(LibraryInstallation.SelectForPreflight(enabled, &api)!.BlockService);
            }
            state.Build = build;

            var noCreate = MakeApi(ownerCreate: false);
            var noRevoke = MakeApi(ownerRevoke: false);
            var noService = MakeApi(service: false);
            Assert.Null(LibraryInstallation.Select(enabled, &noCreate, in build)!.BlockService);
            Assert.Null(LibraryInstallation.Select(enabled, &noRevoke, in build)!.BlockService);
            Assert.Null(LibraryInstallation.Select(enabled, &noService, in build)!.BlockService);
            Assert.Null(LibraryInstallation.SelectForPreflight(enabled, &noCreate)!.BlockService);
            Assert.Null(LibraryInstallation.SelectForPreflight(enabled, &noRevoke)!.BlockService);

            // Preflight succeeds before native plugins load, while runtime requires all three live services.
            state.HasContent = state.HasGameData = state.HasAssets = false;
            var preflight = LibraryInstallation.SelectForPreflight(enabled, &api)!;
            Assert.NotNull(preflight.BlockService);
            Assert.Null(LibraryTarget.BlockRefusal(preflight.BlockService!.GetName().Version, preflight));
            Assert.Null(LibraryInstallation.Select(enabled, &api, in build)!.BlockService);

            // Missing, undersized, old version or null critical slots on any of the three native tables refuse runtime admission.
            static void CheckServiceFailure(HostConfig cfg, KilnApi* hostApi, in KilnBuildInfo currentBuild, Action<NativeProbeState> mutate)
            {
                var before = new NativeProbeState { Build = currentBuild };
                mutate(before);
                s_probe = before;
                Assert.Null(LibraryInstallation.Select(cfg, hostApi, in currentBuild)!.BlockService);
            }
            CheckServiceFailure(enabled, &api, in build, s => s.HasContent = false);
            CheckServiceFailure(enabled, &api, in build, s => s.ContentVersion = 2);
            CheckServiceFailure(enabled, &api, in build, s => s.ContentSize = LibraryBlocksService.ContentMinSize - (uint)sizeof(nint));
            CheckServiceFailure(enabled, &api, in build, s => s.NullContentSlot = 0);
            CheckServiceFailure(enabled, &api, in build, s => s.NullContentSlot = 14);
            CheckServiceFailure(enabled, &api, in build, s => s.NullContentSlot = 18);
            CheckServiceFailure(enabled, &api, in build, s => s.NullContentSlot = 24);
            CheckServiceFailure(enabled, &api, in build, s => s.HasGameData = false);
            CheckServiceFailure(enabled, &api, in build, s => s.GameDataVersion = 0);
            CheckServiceFailure(enabled, &api, in build, s => s.GameDataSize = LibraryBlocksService.GameDataMinSize - (uint)sizeof(nint));
            CheckServiceFailure(enabled, &api, in build, s => s.NullGameDataSlot = 0);
            CheckServiceFailure(enabled, &api, in build, s => s.NullGameDataSlot = 14);
            CheckServiceFailure(enabled, &api, in build, s => s.HasAssets = false);
            CheckServiceFailure(enabled, &api, in build, s => s.AssetsVersion = 0);
            CheckServiceFailure(enabled, &api, in build, s => s.AssetsSize = LibraryBlocksService.AssetsMinSize - (uint)sizeof(nint));
            CheckServiceFailure(enabled, &api, in build, s => s.NullAssetsSlot = 4);
            CheckServiceFailure(enabled, &api, in build, s => s.NullAssetsSlot = 15);

            // Both verified dedicated server and client hosts with live native services admit the exact trusted host assembly.
            foreach (var side in new[] { KilnAbi.SideServer, KilnAbi.SideClient })
            {
                s_probe = new NativeProbeState { Side = side, Build = MakeBuild(side) };
                var b = s_probe.Build;
                var selected = LibraryInstallation.Select(enabled, &api, in b)!;
                Assert.NotNull(selected.BlockService);
                Assert.False(selected.BlockService!.IsCollectible);
                Assert.False(selected.BlockService.IsDynamic);
                Assert.Same(AssemblyLoadContext.GetLoadContext(typeof(LibraryTarget).Assembly),
                    AssemblyLoadContext.GetLoadContext(selected.BlockService));
                Assert.Null(LibraryTarget.BlockRefusal(selected.BlockService.GetName().Version, selected));
                Assert.Same(preflight.BlockService, selected.BlockService);
            }
        }
        finally { s_probe = null; }
    }

    [Fact]
    public void TrustedLookupRejectsMissingSymlinkTamperedMetadataAndCollectibleContext()
    {
        var realBlocksPath = Path.Combine(Path.GetDirectoryName(typeof(LibraryInstallation).Assembly.Location)!,
            LibraryBlocksService.AssemblyFileName);
        Assert.True(File.Exists(realBlocksPath));
        var apiAssembly = typeof(Kiln.Mods).Assembly;

        // 1. Missing file and corrupt non-PE file.
        var emptyDir = Directory.CreateDirectory(Path.Combine(Root, "host-empty")).FullName;
        var guardAlc = new CustomAlc("guard-empty", collectible: false);
        Assert.Null(LibraryBlocksService.ResolveFromDirectory(guardAlc, emptyDir, HostVersion, ApiVersion, LibraryManifest.LocalPin, apiAssembly));
        File.WriteAllBytes(Path.Combine(emptyDir, LibraryBlocksService.AssemblyFileName), "not a PE"u8.ToArray());
        Assert.Null(LibraryBlocksService.ResolveFromDirectory(guardAlc, emptyDir, HostVersion, ApiVersion, LibraryManifest.LocalPin, apiAssembly));
        Assert.Empty(guardAlc.Assemblies);

        // 2. Wrong assembly name copied as Kiln.Blocks.dll is rejected before loading.
        var wrongNameDir = Directory.CreateDirectory(Path.Combine(Root, "host-wrong-name")).FullName;
        File.Copy(apiAssembly.Location, Path.Combine(wrongNameDir, LibraryBlocksService.AssemblyFileName));
        Assert.Null(LibraryBlocksService.ResolveFromDirectory(guardAlc, wrongNameDir, HostVersion, ApiVersion, LibraryManifest.LocalPin, apiAssembly));
        Assert.Empty(guardAlc.Assemblies);

        // 3. Symlinked Kiln.Blocks.dll is rejected without loading.
        var linkDir = Directory.CreateDirectory(Path.Combine(Root, "host-link")).FullName;
        var linkPath = Path.Combine(linkDir, LibraryBlocksService.AssemblyFileName);
        var linked = false;
        try
        {
            File.CreateSymbolicLink(linkPath, realBlocksPath);
            linked = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
        if (linked)
        {
            Assert.Null(LibraryBlocksService.ResolveFromDirectory(guardAlc, linkDir, HostVersion, ApiVersion, LibraryManifest.LocalPin, apiAssembly));
            Assert.Empty(guardAlc.Assemblies);
        }

        // 4. Synthetic PE metadata rejections (missing/wrong/duplicate pin, version, culture, missing Api ref, missing entrypoints).
        using (var valid = new MemoryStream(EmitSyntheticBlocksPe()))
            Assert.True(LibraryBlocksService.VerifyPeMetadata(valid, HostVersion, ApiVersion, LibraryManifest.LocalPin, out _));

        foreach (var badPe in new[]
        {
            EmitSyntheticBlocksPe(assemblyName: "Other.Blocks"),
            EmitSyntheticBlocksPe(version: new Version(9, 9, 9, 9)),
            EmitSyntheticBlocksPe(culture: "en-US"),
            EmitSyntheticBlocksPe(pins: []),
            EmitSyntheticBlocksPe(pins: ["csharp/1/2/0.2.63"]),
            EmitSyntheticBlocksPe(pins: [LibraryManifest.LocalPin, LibraryManifest.LocalPin]),
            EmitSyntheticBlocksPe(includeApiReference: false),
            EmitSyntheticBlocksPe(includeQuery: false),
            EmitSyntheticBlocksPe(includePlanQuery: false),
            EmitSyntheticBlocksPe(includeQueryId: false),
        })
        {
            using var stream = new MemoryStream(badPe);
            Assert.False(LibraryBlocksService.VerifyPeMetadata(stream, HostVersion, ApiVersion, LibraryManifest.LocalPin, out _));
        }

        // 5. Collectible ALC is rejected before loading.
        var copyDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kiln-blocks-alc-" + Guid.NewGuid().ToString("N"))).FullName;
        var otherDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kiln-blocks-other-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var copyPath = Path.Combine(copyDir, LibraryBlocksService.AssemblyFileName);
            File.Copy(realBlocksPath, copyPath);
            var collectible = new CustomAlc("guard-collectible", collectible: true);
            try
            {
                Assert.Null(LibraryBlocksService.ResolveFromDirectory(collectible, copyDir, HostVersion, ApiVersion, LibraryManifest.LocalPin, apiAssembly));
                Assert.Empty(collectible.Assemblies);
            }
            finally { collectible.Unload(); }

            // 6. Wrong version/pin/API expectations reject before loading into a clean non-collectible ALC.
            Assert.Null(LibraryBlocksService.ResolveFromDirectory(guardAlc, copyDir, new Version(9, 0, 0, 0), ApiVersion, LibraryManifest.LocalPin, apiAssembly));
            Assert.Null(LibraryBlocksService.ResolveFromDirectory(guardAlc, copyDir, HostVersion, new Version(9, 0, 0, 0), LibraryManifest.LocalPin, apiAssembly));
            Assert.Null(LibraryBlocksService.ResolveFromDirectory(guardAlc, copyDir, HostVersion, ApiVersion, "csharp/1/2/0.2.63", apiAssembly));
            Assert.Empty(guardAlc.Assemblies);

            // 7. Valid cold-load into a non-collectible ALC succeeds and reuses the same assembly.
            var cold = LibraryBlocksService.ResolveFromDirectory(guardAlc, copyDir, HostVersion, ApiVersion, LibraryManifest.LocalPin, apiAssembly);
            Assert.NotNull(cold);
            Assert.Same(cold, LibraryBlocksService.ResolveFromDirectory(guardAlc, copyDir, HostVersion, ApiVersion, LibraryManifest.LocalPin, apiAssembly));

            // 8. A second directory holding a valid copy cannot satisfy a context whose Kiln.Blocks loaded elsewhere.
            File.Copy(realBlocksPath, Path.Combine(otherDir, LibraryBlocksService.AssemblyFileName));
            Assert.Null(LibraryBlocksService.ResolveFromDirectory(guardAlc, otherDir, HostVersion, ApiVersion, LibraryManifest.LocalPin, apiAssembly));

            // 9. Same-path MVID replacement (via controllable read seam on all platforms, plus atomic rename on Unix)
            //    rejects the stale loaded image without ever truncating a mapped assembly file.
            var replacementBytes = EmitSyntheticBlocksPe();
            Assert.Null(LibraryBlocksService.ResolveFromDirectory(guardAlc, copyDir, HostVersion, ApiVersion,
                LibraryManifest.LocalPin, apiAssembly, _ => new MemoryStream(replacementBytes)));
            if (!OperatingSystem.IsWindows())
            {
                var staged = Path.Combine(copyDir, "Kiln.Blocks.staged.dll");
                File.WriteAllBytes(staged, replacementBytes);
                File.Move(staged, copyPath, overwrite: true);
                Assert.Null(LibraryBlocksService.ResolveFromDirectory(guardAlc, copyDir, HostVersion, ApiVersion,
                    LibraryManifest.LocalPin, apiAssembly));
            }
        }
        finally
        {
            foreach (var dir in new[] { copyDir, otherDir })
                try { ModPackageCache.Delete(dir); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void LocalManifestsRequireBareApiFloorAndMatchingBlockService()
    {
        var wickJson = LocalSampleFile("Wick/kiln.mod.json");
        var campJson = LocalSampleFile("CampLights/kiln.mod.json");
        var wick = Manifest.Parse(wickJson);
        var camp = Manifest.Parse(campJson);
        Assert.Equal("0.2.63", wick.ApiVersion);
        Assert.Equal("0.2.63", camp.ApiVersion);
        Assert.Equal(LibraryManifest.LocalPin, wick.Libraries!.BindingPin);
        Assert.Equal(LibraryManifest.LocalPin, camp.Libraries!.BindingPin);
        Assert.False(wick.ApiRange.Satisfies(SemVersion.Parse("0.2.62")));
        Assert.False(wick.ApiRange.Satisfies(LibraryTarget.Fixture.Api));
        // On 0.x the floor's own range covers the running API. On 1.x the 0.2.63 floor is carried to binding 1.
        Assert.True(LibraryManifest.CarriesBindingFloor(wick, SemVersion.Parse(Mods.RuntimeApiVersion)));

        var installed = LibraryInstallation.Installed!;
        var wickCandidate = new ModCandidate { Directory = "wick", Manifest = wick };
        var campCandidate = new ModCandidate { Directory = "camp-lights", Manifest = camp, RequiredBlocks = HostVersion };
        var serverEnv = new ResolveEnvironment(SemVersion.Parse("0.2"), installed.Api, ManifestSide.Server,
            _ => true, ResolveEnvironment.NoneLoaded) { Libraries = installed };

        // Without BlockService, Wick resolves while CampLights is refused.
        var withoutBlocks = Resolver.Resolve([campCandidate, wickCandidate], serverEnv);
        Assert.Equal(["wick"], withoutBlocks.Order.Select(c => c.Id));
        var refusal = Assert.Single(withoutBlocks.Rejected);
        Assert.Equal("camp-lights", refusal.Candidate.Id);
        Assert.Contains("product queries require the matching host service", refusal.Reason);

        // With verified trusted BlockService, both resolve on dedicated server and hosted client, and skip on joined client.
        s_probe = new NativeProbeState { Build = MakeBuild(KilnAbi.SideServer) };
        try
        {
            var api = MakeApi();
            var build = s_probe.Build;
            var withBlocks = LibraryInstallation.Select(EnabledConfig(), &api, in build)!;
            Assert.NotNull(withBlocks.BlockService);
            var enabled = serverEnv with { Libraries = withBlocks };
            Assert.Equal(["wick", "camp-lights"], Resolver.Resolve([campCandidate, wickCandidate], enabled).Order.Select(c => c.Id));
            Assert.Equal(["wick", "camp-lights"], Resolver.Resolve([campCandidate, wickCandidate],
                enabled with { Side = ManifestSide.Client, Hosting = true }).Order.Select(c => c.Id));
            Assert.Empty(Resolver.Resolve([campCandidate, wickCandidate],
                enabled with { Side = ManifestSide.Client, Hosting = false }).Order);

            var wrongVersion = new ModCandidate { Directory = "camp-lights", Manifest = camp, RequiredBlocks = new Version(9, 0, 0, 0) };
            Assert.Contains("product queries require the matching host service",
                Assert.Single(Resolver.Resolve([wrongVersion, wickCandidate], enabled).Rejected).Reason);
        }
        finally { s_probe = null; }
    }
}

public sealed unsafe class LibraryLocalBlockPackageTests : ModsFixture
{
    private static string RequirePackagesDir()
    {
        var dir = Environment.GetEnvironmentVariable("KILN_LOCAL_BLOCKS_PACKAGES");
        if (string.IsNullOrEmpty(dir))
            Assert.Skip("Run managed/tests/LibraryFixtures/local-blocks.sh to pack local Wick and CampLights archives.");
        return dir;
    }

    private sealed class HostProbe
    {
        public uint Side = KilnAbi.SideServer;
        public KilnBuildInfo Build;
        public bool HasContent = true, HasGameData = true, HasAssets = true;
    }

    private static HostProbe? s_probe;
    private static readonly nint[] s_content = GC.AllocateArray<nint>(36, pinned: true);
    private static readonly nint[] s_gamedata = GC.AllocateArray<nint>(24, pinned: true);
    private static readonly nint[] s_assets = GC.AllocateArray<nint>(24, pinned: true);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Stub() { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Side() => s_probe!.Side;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int BuildInfo(KilnBuildInfo* info) { *info = s_probe!.Build; return KilnAbi.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong OwnerCreate(KilnStr _) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OwnerRevoke(ulong _) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* Service(KilnStr name, uint minVersion)
    {
        var p = s_probe!;
        static void* Fill(nint[] arr, uint size, uint ver, int slots)
        {
            var stub = (nint)(delegate* unmanaged[Cdecl]<void>)&Stub;
            fixed (nint* ptr = arr)
            {
                var h = (ServiceHeader*)ptr;
                h->Size = size;
                h->Version = ver;
                var s = (nint*)(h + 1);
                for (int i = 0; i < slots; i++) s[i] = stub;
                return ptr;
            }
        }
        return name.ToString() switch
        {
            "kiln.content" when p.HasContent && 4 >= minVersion => Fill(s_content, LibraryBlocksService.ContentMinSize, 4, 29),
            "kiln.gamedata" when p.HasGameData && 1 >= minVersion => Fill(s_gamedata, LibraryBlocksService.GameDataMinSize, 1, 16),
            "kiln.assets" when p.HasAssets && 1 >= minVersion => Fill(s_assets, LibraryBlocksService.AssetsMinSize, 1, 18),
            _ => null,
        };
    }

    private static KilnApi Api() => new()
    {
        Size = (uint)sizeof(KilnApi),
        AbiVersion = KilnAbi.Version,
        Version = &LibraryBlockInstallationTests.ProbeVersion,
        Side = &Side,
        BuildInfo = &BuildInfo,
        OwnerCreate = &OwnerCreate,
        OwnerRevoke = &OwnerRevoke,
        Service = &Service,
    };

    private static KilnBuildInfo Build(uint side = KilnAbi.SideServer, byte verified = 1, byte hooks = 1) => new()
    {
        Size = (uint)sizeof(KilnBuildInfo),
        Side = side,
        Verified = verified,
        HooksEnabled = hooks,
    };

    private void CopyPackages(string dir)
    {
        File.Copy(Path.Combine(dir, "wick-1.0.0.kiln"), Path.Combine(ModsDir, "wick-1.0.0.kiln"));
        File.Copy(Path.Combine(dir, "camp-lights-1.0.0.kiln"), Path.Combine(ModsDir, "camp-lights-1.0.0.kiln"));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_packages")]
    private static extern ref ModManager.PreparedPackages Packages(ModManager manager);

    [Fact]
    public void PreflightAndRuntimeHostSelectLocalBlockPackagesAndEnforceLiveAvailability()
    {
        var dir = RequirePackagesDir();
        CopyPackages(dir);
        var config = HostConfig.Default with { CommunityLibraries = true };
        var api = Api();

        // Step 1: Preflight before native plugins load admits Wick and CampLights on a verified build.
        s_probe = new HostProbe { Build = Build(), HasContent = false, HasGameData = false, HasAssets = false };
        try
        {
            var preflightTarget = LibraryInstallation.SelectForPreflight(config, &api)!;
            Assert.NotNull(preflightTarget.BlockService);
            var preflightHost = new FakeHost();
            ModManager.PreparedPackages prepared;
            using (var preflightManager = NewManager(preflightHost, new ModManagerOptions { Libraries = preflightTarget }))
            {
                preflightManager.PreparePackageFiles();
                prepared = preflightManager.TakePackages();
            }

            // Step 2: Runtime without live kiln.content still refuses CampLights while loading Wick.
            var missingContentBuild = Build();
            var noContentTarget = LibraryInstallation.Select(config, &api, in missingContentBuild)!;
            Assert.Null(noContentTarget.BlockService);
            var hostNoContent = new FakeHost();
            using (var manager = NewManager(hostNoContent, new ModManagerOptions { Libraries = noContentTarget }))
            {
                Packages(manager) = prepared;
                Assert.All(Packages(manager).Preflight!.Values, pin => Assert.Null(pin.Refusal));
                manager.LoadAll();
                Assert.NotNull(manager.Find("wick"));
                Assert.Null(manager.Find("camp-lights"));
                Assert.True(hostNoContent.Has("product queries require the matching host service"), hostNoContent.Dump());
                manager.UnloadAll("done");
            }

            // Step 3: Runtime with all live native services loads both and binds CampLights to the host Kiln.Blocks assembly.
            s_probe = new HostProbe { Build = Build(), HasContent = true, HasGameData = true, HasAssets = true };
            var liveBuild = s_probe.Build;
            var liveTarget = LibraryInstallation.Select(config, &api, in liveBuild)!;
            Assert.NotNull(liveTarget.BlockService);
            var hostLive = new FakeHost();
            using (var manager = NewManager(hostLive, new ModManagerOptions { Libraries = liveTarget }))
            {
                manager.PreparePackageFiles();
                manager.LoadAll();
                var wick = manager.Find("wick");
                var camp = manager.Find("camp-lights");
                Assert.NotNull(wick);
                Assert.NotNull(camp);
                Assert.DoesNotContain(camp!.Context.Assemblies,
                    a => string.Equals(a.GetName().Name, "Kiln.Blocks", StringComparison.OrdinalIgnoreCase));
                // Ask for the identity the package itself references. On 0.x that is the host's own
                // version. An unchanged 0.x package on a 1.x host references the legacy 0.2.0.0, and
                // one compiled with an earlier 1.x release references that release.
                var reference = ModCandidate.Read(Path.Combine(ModsDir, "camp-lights-1.0.0.kiln")).LibraryImage!.BlocksVersion!;
                var hostBlocks = liveTarget.BlockService!.GetName().Version!;
                LibraryServiceReferences.Expect("BLOCKS", reference, hostBlocks);
                Assert.True(LibraryServiceReferences.Binds(reference, hostBlocks), $"{reference} on {hostBlocks}");
                Assert.Equal("0.2.63", camp.Manifest.ApiVersion);
                var resolved = camp.Context.LoadFromAssemblyName(new AssemblyName("Kiln.Blocks") { Version = reference });
                Assert.Same(liveTarget.BlockService, resolved);
                Assert.Same(AssemblyLoadContext.GetLoadContext(typeof(LibraryTarget).Assembly),
                    AssemblyLoadContext.GetLoadContext(resolved));
                var reload = manager.ReloadCore("wick");
                Assert.False(reload.Ok);
                Assert.Contains("RestartRequired", reload.Message);
                manager.UnloadAll("done");
            }
        }
        finally
        {
            s_probe = null;
        }
    }

    [Fact]
    public void ACrossedBlocksReferenceBindsOnlyToAnEqualOrNewerVerifiedService()
    {
        // The real CampLights archive with only its Kiln.Blocks reference rewritten, through the loader's
        // preflight, resolver, load context and service check. Wick stays as packed.
        var dir = RequirePackagesDir();
        var source = Path.Combine(dir, "camp-lights-1.0.0.kiln");
        var packed = ModCandidate.Read(source);
        Assert.Null(packed.Error);
        var entry = packed.Manifest!.EntryAssembly!;
        File.Copy(Path.Combine(dir, "wick-1.0.0.kiln"), Path.Combine(ModsDir, "wick-1.0.0.kiln"));
        var camp = Path.Combine(ModsDir, "camp-lights-1.0.0.kiln");
        var config = HostConfig.Default with { CommunityLibraries = true };
        var api = Api();
        s_probe = new HostProbe { Build = Build(), HasContent = true, HasGameData = true, HasAssets = true };
        try
        {
            var liveBuild = s_probe.Build;
            var target = LibraryInstallation.Select(config, &api, in liveBuild)!;
            var service = target.BlockService!.GetName().Version!;
            LibraryServiceReferences.Expect("BLOCKS", packed.LibraryImage!.BlocksVersion!, service);
            var bound = new List<Version>();
            foreach (var reference in LibraryServiceReferences.Around(service, packed.LibraryImage!.BlocksVersion!))
            {
                LibraryServiceReferences.Repack(source, camp, entry, "Kiln.Blocks", reference);
                var read = ModCandidate.Read(camp);
                Assert.Null(read.Error);
                Assert.Equal(reference, read.LibraryImage!.BlocksVersion);
                var binds = LibraryServiceReferences.Binds(reference, service);
                var host = new FakeHost();
                using (var manager = NewManager(host, new ModManagerOptions { Libraries = target }))
                {
                    manager.PreparePackageFiles();
                    manager.LoadAll();
                    Assert.NotNull(manager.Find("wick"));
                    var loaded = manager.Find("camp-lights");
                    Assert.True(binds == (loaded is not null), $"{reference} on Kiln.Blocks {service}: {host.Dump()}");
                    if (loaded is not null)
                    {
                        Assert.Same(target.BlockService,
                            loaded.Context.LoadFromAssemblyName(new AssemblyName("Kiln.Blocks") { Version = reference }));
                        // The binding never rewrites the declaration it was admitted with.
                        Assert.Equal("0.2.63", loaded.Manifest.ApiVersion);
                        bound.Add(reference);
                    }
                    else
                    {
                        Assert.True(host.Has($"Kiln.Blocks {reference} product queries require the matching host service"), host.Dump());
                        if (LibraryServiceReferences.NeedsLaterHost(reference, service))
                            Assert.True(host.Has($"needs a verified Kiln {reference.ToString(3)} or later 1.x host"), host.Dump());
                    }
                    manager.UnloadAll("done");
                }
                File.Delete(camp);
            }
            Assert.Contains(service, bound);
        }
        finally
        {
            s_probe = null;
        }
    }

    [Fact]
    public void ALaterReleasesBlocksPackageNamesTheHostItNeeds()
    {
        // CampLights and Wick packed, unchanged, by a later 1.x release than this host.
        var dir = Environment.GetEnvironmentVariable("KILN_LATER_BLOCKS_PACKAGES");
        if (string.IsNullOrEmpty(dir))
            Assert.Skip("Set KILN_LATER_BLOCKS_PACKAGES to CampLights and Wick packed by a later 1.x release.");
        CopyPackages(dir);
        var config = HostConfig.Default with { CommunityLibraries = true };
        var api = Api();
        s_probe = new HostProbe { Build = Build(), HasContent = true, HasGameData = true, HasAssets = true };
        try
        {
            var liveBuild = s_probe.Build;
            var target = LibraryInstallation.Select(config, &api, in liveBuild)!;
            var service = target.BlockService!.GetName().Version!;
            var camp = ModCandidate.Read(Path.Combine(ModsDir, "camp-lights-1.0.0.kiln"));
            var reference = camp.LibraryImage!.BlocksVersion!;
            LibraryServiceReferences.Expect("BLOCKS", reference, service);
            Assert.True(reference.Major == 1 && reference.Revision == 0 && reference > service, $"{reference} on {service}");
            Assert.Equal("0.2.63", camp.Manifest!.ApiVersion);
            var needs = $"needs a verified Kiln {reference.ToString(3)} or later 1.x host";
            var env = new ResolveEnvironment(SemVersion.Parse("0.2"), target.Api, ManifestSide.Server, _ => true,
                ResolveEnvironment.NoneLoaded) { Libraries = target };
            var wick = ModCandidate.Read(Path.Combine(ModsDir, "wick-1.0.0.kiln"));
            var rejected = Assert.Single(Resolver.Resolve([camp, wick], env).Rejected, r => r.Candidate.Id == "camp-lights");
            Assert.Contains(needs, rejected.Reason);
            Assert.Contains($"This host provides Kiln.Blocks {service}.", rejected.Reason);
            var host = new FakeHost();
            using var manager = NewManager(host, new ModManagerOptions { Libraries = target });
            manager.PreparePackageFiles();
            manager.LoadAll();
            Assert.Null(manager.Find("camp-lights"));
            Assert.True(host.Has(needs), host.Dump());
            manager.UnloadAll("done");
        }
        finally
        {
            s_probe = null;
        }
    }

    [Fact]
    public void LocalBlockPackagesRejectPrivateBlocksDllVanillaClientsAndUnverifiedPreflight()
    {
        var dir = RequirePackagesDir();
        var config = HostConfig.Default with { CommunityLibraries = true };
        var api = Api();
        var campSource = Path.Combine(dir, "camp-lights-1.0.0.kiln");

        foreach (var (kind, expected) in new[]
        {
            ("private", "additional DLL Kiln.Blocks.dll"),
            ("vanilla", "clients kiln or mod"),
        })
        {
            var altered = Path.Combine(Root, kind + "-camp-lights.kiln");
            using (var input = ZipFile.OpenRead(campSource))
            using (var output = ZipFile.Open(altered, ZipArchiveMode.Create))
            {
                foreach (var entry in input.Entries)
                {
                    using var src = entry.Open();
                    using var dst = output.CreateEntry(entry.FullName).Open();
                    if (kind == "vanilla" && entry.FullName == "kiln.mod.json")
                    {
                        var node = JsonNode.Parse(src)!.AsObject();
                        node["clients"] = "none";
                        using var writer = new StreamWriter(dst);
                        writer.Write(node.ToJsonString());
                    }
                    else src.CopyTo(dst);
                }
                if (kind == "private")
                {
                    using var dst = output.CreateEntry("Kiln.Blocks.dll").Open();
                    dst.Write("never opened"u8);
                }
            }
            var read = ModCandidate.Read(altered);
            Assert.NotNull(read.Error);
            Assert.Contains(expected, read.Error);
        }

        // Unverified preflight pins a refusal that blocks CampLights at LoadAll.
        CopyPackages(dir);
        s_probe = new HostProbe { Build = Build(verified: 0) };
        try
        {
            var preflightTarget = LibraryInstallation.SelectForPreflight(config, &api)!;
            Assert.Null(preflightTarget.BlockService);
            var preflightHost = new FakeHost();
            ModManager.PreparedPackages prepared;
            using (var preflightManager = NewManager(preflightHost, new ModManagerOptions { Libraries = preflightTarget }))
            {
                preflightManager.PreparePackageFiles();
                prepared = preflightManager.TakePackages();
            }

            s_probe = new HostProbe { Build = Build(verified: 1), HasContent = true, HasGameData = true, HasAssets = true };
            var liveBuild = s_probe.Build;
            var liveTarget = LibraryInstallation.Select(config, &api, in liveBuild)!;
            var host = new FakeHost();
            using var manager = NewManager(host, new ModManagerOptions { Libraries = liveTarget });
            Packages(manager) = prepared;
            Assert.Contains("product queries require the matching host service",
                Packages(manager).Preflight![Path.Combine(ModsDir, "camp-lights-1.0.0.kiln")].Refusal);
            manager.LoadAll();
            Assert.NotNull(manager.Find("wick"));
            Assert.Null(manager.Find("camp-lights"));
            Assert.True(host.Has("refused at preflight"), host.Dump());
            manager.UnloadAll("done");
        }
        finally
        {
            s_probe = null;
        }
    }
}
