// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

[assembly: AssemblyMetadata("Kiln.Library.Runtime.v1", Kiln.Host.LibraryManifest.LocalPin)]

namespace Kiln.Host;

// The application config can opt in to an installed binding. It cannot
// supply a version, replace a component or grant any operation.
internal static class LibraryInstallation
{
    private const string HooksAssemblySimpleName = "Kiln.Hooks";
    private const string HooksAssemblyFileName = "Kiln.Hooks.dll";
    private const string RuntimePinKey = "Kiln.Library.Runtime.v1";
    private const long MaxAssemblyBytes = 64L * 1024 * 1024;
    private static readonly object HooksGate = new();
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static LibraryTarget? Installed { get; } = AttachInstalledHooks(MatchComponents(
        Kiln.Mods.RuntimeApiVersion, typeof(LibraryInstallation).Assembly, typeof(Kiln.Mods).Assembly));

    internal static LibraryTarget? MatchComponents(string runtimeApi, Assembly host, Assembly api)
    {
        var target = Match(runtimeApi, ReadPin(host), ReadPin(api));
        if (target is null || host.GetName().Version?.Major != target.Api.Major ||
            api.GetName().Version?.Major != target.Api.Major) return null;
        if (target.Api.Major == 0) return target;
        // A later projection can satisfy the CLR reference. Check the product independently of the mod API.
        return host.GetName().Name == "Kiln.Host" && api.GetName().Name == "Kiln.Api" &&
            AssemblyLoadContext.GetLoadContext(host) == AssemblyLoadContext.GetLoadContext(api) &&
            LibraryTarget.SameProduct(host, api) ? target : null;
    }

    internal static LibraryTarget? Select(HostConfig config) => config.CommunityLibraries ? Installed : null;

    // Only live selection has a core. Use the same product as the resolver's Kiln dependency,
    // independently of the release API and the game build's capability checks.
    private static unsafe LibraryTarget? Select(HostConfig config, KilnApi* api)
    {
        var target = Select(config);
        if (target is null || target.Api.Major == 0) return target;
        if (api == null || api->Size < (uint)sizeof(KilnApi) || api->AbiVersion != KilnAbi.Version ||
            api->Version == null) return null;
        var text = api->Version().ToString();
        return SemVersion.TryParse(text, out var core) && core.ToString() == text &&
            LibraryTarget.ProductVersion(typeof(LibraryInstallation).Assembly) == core ? target : null;
    }

    internal static unsafe LibraryTarget? Select(HostConfig config, KilnApi* api, in KilnBuildInfo build) =>
        Select(config, api) is { } target ? AttachHooks(LibraryBlocksService.Attach(target, api, in build), api, in build) : null;

    internal static unsafe LibraryTarget? SelectForPreflight(HostConfig config, KilnApi* api) =>
        Select(config, api) is { } target ? AttachHooksForPreflight(LibraryBlocksService.AttachForPreflight(target, api), api) : null;

    internal static LibraryTarget? Match(string api, string? host, string? projection)
    {
        // The pins prove the binding. The API only has to be a release that can carry it.
        if (host != LibraryManifest.LocalPin || projection != host ||
            !SemVersion.TryParse(api, out var version) || version.Release.ToString() != api ||
            !LibraryManifest.QualifiedRuntimeApi(version)) return null;
        return new(version, 1, 1) { BindingPin = host };
    }

    internal static string? ReadPin(Assembly component)
    {
        var rows = component.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(row => row.Key == RuntimePinKey).Take(2).ToArray();
        return rows.Length == 1 ? rows[0].Value : null;
    }

    private static LibraryTarget? AttachInstalledHooks(LibraryTarget? target)
    {
        if (target is null || target.BindingPin != LibraryManifest.LocalPin) return target;
        var hooks = ResolveInstalledHooks();
        return hooks is null ? target : target with { HooksService = hooks };
    }

    private static unsafe LibraryTarget AttachHooks(LibraryTarget target, KilnApi* api, in KilnBuildInfo build)
    {
        if (target.BindingPin != LibraryManifest.LocalPin) return target;
        var hooks = LibraryBlocksService.ValidBuild(api, in build) ? target.HooksService ?? ResolveInstalledHooks() : null;
        return target.HooksService == hooks ? target : target with { HooksService = hooks };
    }

    private static unsafe LibraryTarget AttachHooksForPreflight(LibraryTarget target, KilnApi* api)
    {
        if (target.BindingPin != LibraryManifest.LocalPin) return target;
        var valid = false;
        if (api != null && api->Size >= (uint)sizeof(KilnApi) && api->AbiVersion == KilnAbi.Version &&
            api->BuildInfo != null)
        {
            KilnBuildInfo build = default;
            build.Size = (uint)sizeof(KilnBuildInfo);
            valid = api->BuildInfo(&build) == KilnAbi.Ok && LibraryBlocksService.ValidBuild(api, in build);
        }
        var hooks = valid ? target.HooksService ?? ResolveInstalledHooks() : null;
        return target.HooksService == hooks ? target : target with { HooksService = hooks };
    }

    internal static Assembly? ResolveInstalledHooks()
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
        return ResolveHooksFromDirectory(context, hostDir, hostAssembly.GetName().Version,
            apiAssembly.GetName().Version, apiAssembly);
    }

    internal static Assembly? ResolveHooksFromDirectory(AssemblyLoadContext? context, string? hostDirectory,
        Version? expectedVersion, Version? expectedApiVersion, Assembly apiAssembly,
        Func<string, Stream>? openMetadata = null)
    {
        if (context is null || context.IsCollectible || string.IsNullOrEmpty(hostDirectory) ||
            !Path.IsPathFullyQualified(hostDirectory) || expectedVersion is null || expectedApiVersion is null ||
            apiAssembly.IsCollectible || apiAssembly.IsDynamic)
            return null;

        try
        {
            var fullDir = Path.GetFullPath(hostDirectory);
            var path = Path.GetFullPath(Path.Combine(fullDir, HooksAssemblyFileName));
            if (!PathComparer.Equals(Path.GetDirectoryName(path), fullDir) ||
                Path.GetFileName(path) != HooksAssemblyFileName)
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
                if (!VerifyHooksPeMetadata(stream, expectedVersion, expectedApiVersion, out peMvid))
                    return null;
            }

            Assembly loaded;
            lock (HooksGate)
            {
                var existing = context.Assemblies
                    .Where(a => string.Equals(a.GetName().Name, HooksAssemblySimpleName, StringComparison.OrdinalIgnoreCase))
                    .Take(2).ToArray();
                if (existing.Length > 1) return null;
                loaded = existing.Length == 1 ? existing[0] : context.LoadFromAssemblyPath(path);
            }

            return VerifyLoadedHooks(loaded, context, path, peMvid, expectedVersion, expectedApiVersion, apiAssembly)
                ? loaded : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException
            or InvalidOperationException or FileLoadException or ArgumentException)
        {
            return null;
        }
    }

    internal static bool VerifyHooksPeMetadata(Stream stream, Version expectedVersion, Version expectedApiVersion,
        out Guid mvid)
    {
        mvid = Guid.Empty;
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        if (!pe.HasMetadata) return false;
        var md = pe.GetMetadataReader();
        if (!md.IsAssembly) return false;

        var def = md.GetAssemblyDefinition();
        if (!md.StringComparer.Equals(def.Name, HooksAssemblySimpleName) ||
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
            if (pin is not null || value != LibraryManifest.LocalPin) return false;
            pin = value;
        }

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

        bool hasHooks = false, hasAdapterAttach = false, hasAdapterCreate = false,
            hasAdapterType = false, hasBridgeType = false;
        foreach (var handle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(handle);
            if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public ||
                !md.StringComparer.Equals(type.Namespace, "Kiln")) continue;
            var staticClass = (type.Attributes & (TypeAttributes.Abstract | TypeAttributes.Sealed)) ==
                (TypeAttributes.Abstract | TypeAttributes.Sealed);
            var sealedClass = (type.Attributes & (TypeAttributes.Abstract | TypeAttributes.Sealed)) ==
                TypeAttributes.Sealed;
            if (staticClass && md.StringComparer.Equals(type.Name, "Hooks"))
            {
                hasHooks = true;
            }
            else if (staticClass && md.StringComparer.Equals(type.Name, "LibraryGameAdapter"))
            {
                foreach (var mh in type.GetMethods())
                {
                    var m = md.GetMethodDefinition(mh);
                    if ((m.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public ||
                        (m.Attributes & MethodAttributes.Static) == 0) continue;
                    if (md.StringComparer.Equals(m.Name, "Attach")) hasAdapterAttach = true;
                    else if (md.StringComparer.Equals(m.Name, "Create")) hasAdapterCreate = true;
                }
            }
            else if (sealedClass && md.StringComparer.Equals(type.Name, "LibraryGameAdapter`2"))
            {
                hasAdapterType = true;
            }
            else if (sealedClass && md.StringComparer.Equals(type.Name, "LibraryGameBridge`2"))
            {
                hasBridgeType = true;
            }
        }
        if (!hasHooks || !hasAdapterAttach || !hasAdapterCreate || !hasAdapterType || !hasBridgeType) return false;

        mvid = moduleMvid;
        return true;
    }

    private static bool VerifyLoadedHooks(Assembly loaded, AssemblyLoadContext expectedContext, string expectedPath,
        Guid expectedMvid, Version expectedVersion, Version expectedApiVersion, Assembly apiAssembly)
    {
        if (loaded.IsCollectible || loaded.IsDynamic) return false;
        if (AssemblyLoadContext.GetLoadContext(loaded) != expectedContext) return false;
        if (string.IsNullOrEmpty(loaded.Location) ||
            !PathComparer.Equals(Path.GetFullPath(loaded.Location), expectedPath)) return false;
        if (loaded.ManifestModule.ModuleVersionId != expectedMvid) return false;

        var name = loaded.GetName();
        if (name.Name != HooksAssemblySimpleName || name.Version != expectedVersion ||
            !string.IsNullOrEmpty(name.CultureName) || name.GetPublicKeyToken() is { Length: > 0 })
            return false;

        var pinRows = loaded.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(row => row.Key == RuntimePinKey).Take(2).ToArray();
        if (pinRows.Length > 1 || (pinRows.Length == 1 && pinRows[0].Value != LibraryManifest.LocalPin))
            return false;

        var apiRefs = loaded.GetReferencedAssemblies()
            .Where(r => string.Equals(r.Name, "Kiln.Api", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (apiRefs.Length != 1 || apiRefs[0].Name != "Kiln.Api" || apiRefs[0].Version != expectedApiVersion ||
            !string.IsNullOrEmpty(apiRefs[0].CultureName) || apiRefs[0].GetPublicKeyToken() is { Length: > 0 })
            return false;

        var hooksType = loaded.GetType("Kiln.Hooks", throwOnError: false);
        var adapterStatic = loaded.GetType("Kiln.LibraryGameAdapter", throwOnError: false);
        var adapterType = loaded.GetType("Kiln.LibraryGameAdapter`2", throwOnError: false);
        var bridgeType = loaded.GetType("Kiln.LibraryGameBridge`2", throwOnError: false);
        var attachResultType = loaded.GetType("Kiln.LibraryGameAttachResult`2", throwOnError: false);
        var sigDescriptorType = loaded.GetType("Kiln.SigDescriptor", throwOnError: false);
        if (hooksType is not { IsPublic: true, IsAbstract: true, IsSealed: true } || hooksType.Assembly != loaded ||
            adapterStatic is not { IsPublic: true, IsAbstract: true, IsSealed: true } || adapterStatic.Assembly != loaded ||
            adapterType is not { IsPublic: true, IsSealed: true, IsAbstract: false } || adapterType.Assembly != loaded ||
            bridgeType is not { IsPublic: true, IsSealed: true, IsAbstract: false } || bridgeType.Assembly != loaded ||
            attachResultType is not { IsPublic: true, IsSealed: true, IsAbstract: false } || attachResultType.Assembly != loaded ||
            sigDescriptorType is not { IsPublic: true, IsSealed: true, IsAbstract: false } || sigDescriptorType.Assembly != loaded)
            return false;

        var modLibrariesType = apiAssembly.GetType("Kiln.ModLibraries", throwOnError: false);
        var gameFunctionType = apiAssembly.GetType("Kiln.LibraryGameFunction`2", throwOnError: false);
        var answerType = apiAssembly.GetType("Kiln.LibraryAnswer`1", throwOnError: false);
        if (modLibrariesType is null || modLibrariesType.Assembly != apiAssembly ||
            gameFunctionType is null || gameFunctionType.Assembly != apiAssembly ||
            answerType is null || answerType.Assembly != apiAssembly)
            return false;

        bool hasAttach = false, hasCreate = false;
        foreach (var method in adapterStatic.GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (!method.IsGenericMethodDefinition || method.GetGenericArguments() is not [var tReq, var tRep])
                continue;
            var parameters = method.GetParameters();
            if (method.Name == "Attach" && parameters.Length == 5 &&
                parameters[0].ParameterType == modLibrariesType &&
                parameters[1].ParameterType.IsGenericType &&
                parameters[1].ParameterType.GetGenericTypeDefinition() == gameFunctionType &&
                parameters[2].ParameterType == sigDescriptorType &&
                parameters[3].ParameterType == typeof(int) &&
                parameters[4].ParameterType == tRep &&
                method.ReturnType.IsGenericType &&
                method.ReturnType.GetGenericTypeDefinition() == attachResultType)
            {
                hasAttach = true;
            }
            else if (method.Name == "Create" && parameters.Length == 3 &&
                parameters[0].ParameterType == modLibrariesType &&
                parameters[1].ParameterType.IsGenericType &&
                parameters[1].ParameterType.GetGenericTypeDefinition() == gameFunctionType &&
                parameters[2].ParameterType.IsGenericType &&
                parameters[2].ParameterType.GetGenericTypeDefinition() == typeof(Func<,>) &&
                parameters[2].ParameterType.GetGenericArguments() is [var fnReq, var fnRet] &&
                fnReq == tReq &&
                fnRet.IsGenericType &&
                fnRet.GetGenericTypeDefinition() == answerType &&
                method.ReturnType.IsGenericType &&
                method.ReturnType.GetGenericTypeDefinition() == bridgeType)
            {
                hasCreate = true;
            }
        }
        return hasAttach && hasCreate;
    }
}
