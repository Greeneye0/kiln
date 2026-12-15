// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

namespace Kiln.Host;

// Trusted host lookup for the installed Kiln.Blocks service assembly.
// Resolves only Kiln.Blocks.dll beside Kiln.Host.dll into the host's own
// non-collectible AssemblyLoadContext, verifies PE metadata and MVID before
// loading, and requires a verified build plus the live native services that
// Blocks.Available and owner-backed kind application depend on.
internal static unsafe class LibraryBlocksService
{
    internal const string AssemblySimpleName = "Kiln.Blocks";
    internal const string AssemblyFileName = "Kiln.Blocks.dll";
    internal const string RuntimePinKey = "Kiln.Library.Runtime.v1";

    private const long MaxAssemblyBytes = 64L * 1024 * 1024;

    // Matches native/core/abi/services/kiln_{content,gamedata,assets}.h and
    // ContentNative.FromService / GameDataNative.Table / AssetsNative.Table.
    internal static readonly uint ContentMinSize = (uint)(sizeof(ServiceHeader) + 29 * sizeof(nint));
    internal static readonly uint GameDataMinSize = (uint)(sizeof(ServiceHeader) + 16 * sizeof(nint));
    internal static readonly uint AssetsMinSize = (uint)(sizeof(ServiceHeader) + 18 * sizeof(nint));

    private const int ContentSlotStatus = 0;
    private const int ContentSlotRevertOwner = 14;
    private const int ContentSlotSubscribeReady = 18;
    private const int ContentSlotDefine = 24;
    private const int GameDataSlotStatus = 0;
    private const int GameDataSlotDefine = 14;
    private const int AssetsSlotResourcePut = 4;
    private const int AssetsSlotRevertOwner = 15;

    private static readonly object Gate = new();
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static LibraryTarget Attach(LibraryTarget target, KilnApi* api, in KilnBuildInfo build)
    {
        if (target.BindingPin != LibraryManifest.LocalPin) return target;
        var service = FromHost(api, in build);
        return service is null ? target : target with { BlockService = service };
    }

    internal static LibraryTarget AttachForPreflight(LibraryTarget target, KilnApi* api)
    {
        if (target.BindingPin != LibraryManifest.LocalPin) return target;
        var service = FromPreflightHost(api);
        return service is null ? target : target with { BlockService = service };
    }

    internal static Assembly? FromHost(KilnApi* api, in KilnBuildInfo build) =>
        ValidBuild(api, in build) && HasLiveNativeServices(api) ? ResolveInstalled() : null;

    internal static Assembly? FromPreflightHost(KilnApi* api)
    {
        if (api == null || api->Size < (uint)sizeof(KilnApi) || api->AbiVersion != KilnAbi.Version ||
            api->BuildInfo == null) return null;
        KilnBuildInfo build = default;
        build.Size = (uint)sizeof(KilnBuildInfo);
        if (api->BuildInfo(&build) != KilnAbi.Ok || !ValidBuild(api, in build)) return null;
        return ResolveInstalled();
    }

    internal static bool ValidBuild(KilnApi* api, in KilnBuildInfo build) =>
        api != null && api->Size >= (uint)sizeof(KilnApi) && api->AbiVersion == KilnAbi.Version &&
        api->Side != null && api->OwnerCreate != null && api->OwnerRevoke != null &&
        build.Size >= (uint)sizeof(KilnBuildInfo) && build.Verified == 1 && build.HooksEnabled == 1 &&
        api->Side() == build.Side && build.Side is (KilnAbi.SideServer or KilnAbi.SideClient);

    internal static bool HasLiveNativeServices(KilnApi* api)
    {
        if (api == null || api->Service == null) return false;
        var content = (ServiceHeader*)Lookup(api, "kiln.content"u8, 3);
        if (content == null || content->Version < 3 || content->Size < ContentMinSize) return false;
        var contentSlots = (nint*)(content + 1);
        if (contentSlots[ContentSlotStatus] == 0 || contentSlots[ContentSlotRevertOwner] == 0 ||
            contentSlots[ContentSlotSubscribeReady] == 0 || contentSlots[ContentSlotDefine] == 0) return false;

        var gamedata = (ServiceHeader*)Lookup(api, "kiln.gamedata"u8, 1);
        if (gamedata == null || gamedata->Version < 1 || gamedata->Size < GameDataMinSize) return false;
        var gdSlots = (nint*)(gamedata + 1);
        if (gdSlots[GameDataSlotStatus] == 0 || gdSlots[GameDataSlotDefine] == 0) return false;

        var assets = (ServiceHeader*)Lookup(api, "kiln.assets"u8, 1);
        if (assets == null || assets->Version < 1 || assets->Size < AssetsMinSize) return false;
        var assetSlots = (nint*)(assets + 1);
        if (assetSlots[AssetsSlotResourcePut] == 0 || assetSlots[AssetsSlotRevertOwner] == 0) return false;

        return true;
    }

    private static void* Lookup(KilnApi* api, ReadOnlySpan<byte> name, uint minVersion)
    {
        fixed (byte* p = name)
            return api->Service(new KilnStr { Ptr = p, Len = (nuint)name.Length }, minVersion);
    }

    internal static Assembly? ResolveInstalled()
    {
        var hostAssembly = typeof(LibraryInstallation).Assembly;
        var apiAssembly = typeof(Kiln.Mods).Assembly;
        if (hostAssembly.IsCollectible || hostAssembly.IsDynamic ||
            apiAssembly.IsCollectible || apiAssembly.IsDynamic) return null;
        var context = AssemblyLoadContext.GetLoadContext(hostAssembly);
        if (context is null || context.IsCollectible ||
            AssemblyLoadContext.GetLoadContext(apiAssembly) != context) return null;
        var hostLocation = hostAssembly.Location;
        var apiLocation = apiAssembly.Location;
        if (string.IsNullOrEmpty(hostLocation) || string.IsNullOrEmpty(apiLocation)) return null;
        var hostDir = Path.GetDirectoryName(Path.GetFullPath(hostLocation));
        var apiDir = Path.GetDirectoryName(Path.GetFullPath(apiLocation));
        if (string.IsNullOrEmpty(hostDir) || string.IsNullOrEmpty(apiDir) ||
            !PathComparer.Equals(hostDir, apiDir)) return null;
        return ResolveFromDirectory(context, hostDir, hostAssembly.GetName().Version,
            apiAssembly.GetName().Version, LibraryManifest.LocalPin, apiAssembly);
    }

    internal static Assembly? ResolveFromDirectory(AssemblyLoadContext? context, string? hostDirectory,
        Version? expectedVersion, Version? expectedApiVersion, string expectedPin, Assembly apiAssembly,
        Func<string, Stream>? openMetadata = null)
    {
        if (context is null || context.IsCollectible || string.IsNullOrEmpty(hostDirectory) ||
            !Path.IsPathFullyQualified(hostDirectory) || expectedVersion is null || expectedApiVersion is null ||
            expectedPin != LibraryManifest.LocalPin || apiAssembly.IsCollectible || apiAssembly.IsDynamic)
            return null;

        try
        {
            var fullDir = Path.GetFullPath(hostDirectory);
            var path = Path.GetFullPath(Path.Combine(fullDir, AssemblyFileName));
            if (!PathComparer.Equals(Path.GetDirectoryName(path), fullDir) ||
                Path.GetFileName(path) != AssemblyFileName)
                return null;

            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null ||
                (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                info.Length is <= 0 or > MaxAssemblyBytes)
                return null;

            Guid peMvid;
            using (var stream = openMetadata is not null
                ? openMetadata(path)
                : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (!VerifyPeMetadata(stream, expectedVersion, expectedApiVersion, expectedPin, out peMvid))
                    return null;
            }

            Assembly loaded;
            lock (Gate)
            {
                var existing = context.Assemblies
                    .Where(a => string.Equals(a.GetName().Name, AssemblySimpleName, StringComparison.OrdinalIgnoreCase))
                    .Take(2).ToArray();
                if (existing.Length > 1) return null;
                loaded = existing.Length == 1 ? existing[0] : context.LoadFromAssemblyPath(path);
            }

            return VerifyLoaded(loaded, context, path, peMvid, expectedVersion, expectedApiVersion, expectedPin, apiAssembly)
                ? loaded : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException
            or InvalidOperationException or FileLoadException or ArgumentException)
        {
            return null;
        }
    }

    internal static bool VerifyPeMetadata(Stream stream, Version expectedVersion, Version expectedApiVersion,
        string expectedPin, out Guid mvid)
    {
        mvid = Guid.Empty;
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        if (!pe.HasMetadata) return false;
        var md = pe.GetMetadataReader();
        if (!md.IsAssembly) return false;

        var def = md.GetAssemblyDefinition();
        if (!md.StringComparer.Equals(def.Name, AssemblySimpleName) ||
            def.Version != expectedVersion ||
            !def.Culture.IsNil ||
            !def.PublicKey.IsNil ||
            (def.Flags & AssemblyFlags.PublicKey) != 0)
            return false;

        var moduleMvid = md.GetGuid(md.GetModuleDefinition().Mvid);
        if (moduleMvid == Guid.Empty) return false;

        string? pin = null;
        foreach (var handle in def.GetCustomAttributes())
        {
            var attribute = md.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var parent = md.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference) continue;
            var type = md.GetTypeReference((TypeReferenceHandle)parent);
            if (!md.StringComparer.Equals(type.Namespace, "System.Reflection") ||
                !md.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute")) continue;
            var blob = md.GetBlobReader(attribute.Value);
            if (blob.RemainingBytes < 2 || blob.ReadUInt16() != 1) return false;
            var key = blob.ReadSerializedString();
            var value = blob.ReadSerializedString();
            if (blob.RemainingBytes != 2 || blob.ReadUInt16() != 0) return false;
            if (key != RuntimePinKey) continue;
            if (pin is not null) return false;
            pin = value;
        }
        if (pin != expectedPin) return false;

        var apiRefs = 0;
        foreach (var handle in md.AssemblyReferences)
        {
            var reference = md.GetAssemblyReference(handle);
            var refName = md.GetString(reference.Name);
            if (!string.Equals(refName, "Kiln.Api", StringComparison.OrdinalIgnoreCase)) continue;
            if (refName != "Kiln.Api" || reference.Version != expectedApiVersion ||
                !reference.Culture.IsNil || !reference.PublicKeyOrToken.IsNil || reference.Flags != 0)
                return false;
            apiRefs++;
        }
        if (apiRefs != 1) return false;

        bool hasBlocksQuery = false, hasPlanQuery = false, hasQueryId = false;
        foreach (var handle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(handle);
            if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public ||
                !md.StringComparer.Equals(type.Namespace, "Kiln")) continue;
            if (md.StringComparer.Equals(type.Name, "Blocks") &&
                (type.Attributes & (TypeAttributes.Abstract | TypeAttributes.Sealed)) == (TypeAttributes.Abstract | TypeAttributes.Sealed))
            {
                foreach (var mh in type.GetMethods())
                {
                    var m = md.GetMethodDefinition(mh);
                    if ((m.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public &&
                        (m.Attributes & MethodAttributes.Static) != 0 &&
                        md.StringComparer.Equals(m.Name, "Query"))
                    {
                        hasBlocksQuery = true;
                        break;
                    }
                }
            }
            else if (md.StringComparer.Equals(type.Name, "BlockCompileContext") &&
                (type.Attributes & (TypeAttributes.Abstract | TypeAttributes.Sealed)) == TypeAttributes.Sealed)
            {
                foreach (var mh in type.GetMethods())
                {
                    var m = md.GetMethodDefinition(mh);
                    if ((m.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public &&
                        (m.Attributes & MethodAttributes.Static) == 0 &&
                        md.StringComparer.Equals(m.Name, "PlanQuery"))
                    {
                        hasPlanQuery = true;
                        break;
                    }
                }
            }
            else if (md.StringComparer.Equals(type.Name, "BlockPlan") &&
                (type.Attributes & (TypeAttributes.Abstract | TypeAttributes.Sealed)) == TypeAttributes.Sealed)
            {
                foreach (var mh in type.GetMethods())
                {
                    var m = md.GetMethodDefinition(mh);
                    if ((m.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public &&
                        (m.Attributes & MethodAttributes.Static) == 0 &&
                        md.StringComparer.Equals(m.Name, "get_QueryId"))
                    {
                        hasQueryId = true;
                        break;
                    }
                }
            }
        }
        if (!hasBlocksQuery || !hasPlanQuery || !hasQueryId) return false;

        mvid = moduleMvid;
        return true;
    }

    private static bool VerifyLoaded(Assembly loaded, AssemblyLoadContext expectedContext, string expectedPath,
        Guid expectedMvid, Version expectedVersion, Version expectedApiVersion, string expectedPin, Assembly apiAssembly)
    {
        if (loaded.IsCollectible || loaded.IsDynamic) return false;
        if (AssemblyLoadContext.GetLoadContext(loaded) != expectedContext) return false;
        if (string.IsNullOrEmpty(loaded.Location) ||
            !PathComparer.Equals(Path.GetFullPath(loaded.Location), expectedPath)) return false;
        if (loaded.ManifestModule.ModuleVersionId != expectedMvid) return false;

        var name = loaded.GetName();
        if (name.Name != AssemblySimpleName || name.Version != expectedVersion ||
            !string.IsNullOrEmpty(name.CultureName) || name.GetPublicKeyToken() is { Length: > 0 })
            return false;
        if (LibraryInstallation.ReadPin(loaded) != expectedPin) return false;

        var apiRefs = loaded.GetReferencedAssemblies()
            .Where(r => string.Equals(r.Name, "Kiln.Api", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (apiRefs.Length != 1 || apiRefs[0].Name != "Kiln.Api" || apiRefs[0].Version != expectedApiVersion ||
            !string.IsNullOrEmpty(apiRefs[0].CultureName) || apiRefs[0].GetPublicKeyToken() is { Length: > 0 })
            return false;

        var blocksType = loaded.GetType("Kiln.Blocks", throwOnError: false);
        var handleType = loaded.GetType("Kiln.BlockHandle", throwOnError: false);
        var compileContextType = loaded.GetType("Kiln.BlockCompileContext", throwOnError: false);
        var planType = loaded.GetType("Kiln.BlockPlan", throwOnError: false);
        var productType = loaded.GetType("Kiln.BlockProduct", throwOnError: false);
        if (blocksType is not { IsPublic: true, IsAbstract: true, IsSealed: true } || blocksType.Assembly != loaded ||
            handleType is not { IsPublic: true } || handleType.Assembly != loaded ||
            compileContextType is not { IsPublic: true, IsSealed: true, IsAbstract: false } || compileContextType.Assembly != loaded ||
            planType is not { IsPublic: true, IsSealed: true, IsAbstract: false } || planType.Assembly != loaded ||
            productType is not { IsPublic: true, IsSealed: true, IsAbstract: false } || productType.Assembly != loaded)
            return false;

        var queryMethod = blocksType.GetMethod("Query", BindingFlags.Public | BindingFlags.Static, null,
            [handleType, typeof(LibraryBinding<int, int>), typeof(LibraryWorld)], null);
        if (queryMethod is null || queryMethod.ReturnType != typeof(LibraryResult<int>) ||
            queryMethod.ReturnType.Assembly != apiAssembly)
            return false;

        var planQueryMethod = compileContextType.GetMethod("PlanQuery", BindingFlags.Public | BindingFlags.Instance, null,
            [typeof(string), typeof(IReadOnlyList<>).MakeGenericType(productType), typeof(LibraryCall<int, int>), typeof(int)], null);
        if (planQueryMethod is null || planQueryMethod.ReturnType != planType)
            return false;

        var queryIdProp = planType.GetProperty("QueryId", BindingFlags.Public | BindingFlags.Instance);
        if (queryIdProp is null || queryIdProp.PropertyType != typeof(string) ||
            queryIdProp.GetMethod is not { IsPublic: true, IsStatic: false })
            return false;

        return true;
    }
}
