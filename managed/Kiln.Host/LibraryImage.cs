// SPDX-License-Identifier: MIT
// Shared package check for the mod SDK and loader. Only metadata from the selected package is read.
// Revision 1 is portable: Kiln's own service assemblies are open to it as to every mod (KilnServiceAssemblies), another mod's
// assembly is not. A CLR integration with another mod belongs in a separate, required adapter, not in a base DLL.
using System.Buffers;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace Kiln.Host;

internal sealed partial class LibraryImage
{
    private readonly byte[] _bytes;
    private readonly string _name;
    public string Hash { get; }
    // Set only when the entry needs the exact service the host verified: a query about an applied block, or a provided
    // gameFunction. Any other use of Kiln.Blocks or Kiln.Hooks is an ordinary service reference.
    internal Version? BlocksVersion { get; private init; }
    internal Version? HooksVersion { get; private init; }
    /// <summary>Every Kiln service assembly the entry refers to (<see cref="KilnServiceAssemblies"/>), never by version.</summary>
    internal IReadOnlyList<string> Services { get; private init; } = [];
    /// <summary>Those of <see cref="Services"/> that a Kiln before <see cref="KilnServiceAssemblies.FirstKilnForContracts"/>
    /// refuses in a mod with a contract.</summary>
    internal IEnumerable<string> NewServices => Services.Where(s =>
        !(s == "Kiln.Blocks" && BlocksVersion is not null) && !(s == "Kiln.Hooks" && HooksVersion is not null));
    internal LibraryFunctionMap? Functions { get; private set; }
    internal Dictionary<string, string> Registries { get; } = new(StringComparer.Ordinal);

    private LibraryImage(string name, byte[] bytes)
    {
        _bytes = bytes;
        _name = name;
        Hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    public Stream Open(string name) => name == _name
        ? new MemoryStream(_bytes, writable: false)
        : throw new InvalidDataException($"No verified portable assembly named {name}.");

    public static LibraryImage FromDirectory(Manifest manifest, string root, bool allowTestProvider = false)
    {
        var files = Directory.EnumerateFiles(root).Select(f => Path.GetFileName(f));
        var fragments = Path.Combine(root, "sigdb");
        if (Directory.Exists(fragments))
            files = files.Concat(Directory.EnumerateFiles(fragments).Select(f => "sigdb/" + Path.GetFileName(f)));
        var schema = Path.Combine(root, "registries");
        if (manifest.Libraries!.Numbers.Count != 0 && Directory.Exists(schema))
            files = files.Concat(Directory.EnumerateFiles(schema).Select(f => "registries/" + Path.GetFileName(f)));
        return ReadCore(manifest, files, name => File.ReadAllBytes(Path.Combine(root, name)),
            name => File.OpenRead(Path.Combine(root, name)), allowTestProvider);
    }

    public static LibraryImage Read(Manifest manifest, IEnumerable<string> files, Func<string, byte[]> read, Func<string, Stream> open) =>
        ReadCore(manifest, files, read, open, allowTestProvider: false);

    private static LibraryImage ReadCore(Manifest manifest, IEnumerable<string> files, Func<string, byte[]> read,
        Func<string, Stream> open, bool allowTestProvider)
    {
        var libraries = manifest.Libraries!;
        var names = files.ToHashSet(StringComparer.Ordinal);
        void Require(string file)
        {
            if (!names.Contains(file)) throw Bad(manifest, $"missing {file}. Include it in the final package with this exact spelling.");
        }
        if (!manifest.HasCode) throw Bad(manifest, "a C# contract requires an entryAssembly.");
        Require(manifest.EntryAssembly);
        foreach (var export in manifest.Exports) Require(export);
        foreach (var function in libraries.Provides.Values.Where(m => m.Kind == "function"))
        {
            Require("gameFunctions.json");
            if (libraries.BindingPin == LibraryManifest.LocalPin)
            {
                if (names.Any(f => f.StartsWith("sigdb/", StringComparison.OrdinalIgnoreCase)))
                    throw Bad(manifest, "a catalog contribution cannot also supply a private sigdb fragment. Keep it in a separate package.");
                continue;
            }
            foreach (var side in function.Definition.GetProperty("sides").EnumerateArray())
                Require($"sigdb/{side.GetString()}.json");
        }
        // Refuse copies even when no provider is installed, including differently cased file names.
        foreach (var file in names.Order(StringComparer.Ordinal))
            if (!file.Contains('/') && file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && file != manifest.EntryAssembly)
                throw Bad(manifest, $"AmbiguousExport: additional DLL {file}. Binding 1 uses one entry assembly. Move CLR integrations to a required adapter.");
        var functions = libraries.Provides.Values.Any(m => m.Kind == "function")
            ? LibraryFunctionMap.Read(manifest, open) : null;
        var image = VerifyEntry(manifest, read(manifest.EntryAssembly), allowTestProvider);
        image.Functions = functions;
        // An external pack owns its own declaration. Only the resolved, staged archive
        // can establish it, never a copy shipped alongside the consuming DLL.
        foreach (var group in libraries.Numbers.Where(p => p.Value.DataPack is null).GroupBy(p => p.Value.Registry, StringComparer.Ordinal))
        {
            var file = "registries/" + group.Key[(manifest.Id.Length + 1)..] + ".json";
            Require(file);
            using var doc = Descriptor(open(file), why => Bad(manifest, $"{file}: {why}"), out var digest);
            foreach (var (id, input) in group)
                if (!input.DeclaredBy(manifest.Id, doc.RootElement))
                    throw Bad(manifest, $"{id} requires {input.Registry} {input.Entry} {input.Field}. Repair the pinned schema in {file} before starting.");
            image.Registries.Add(group.Key, digest);
        }
        return image;
    }

    internal static JsonDocument Descriptor(Stream input, Func<string, InvalidDataException> bad, out string digest)
    {
        using var owned = input;
        const int maxLength = 256 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(maxLength + 1);
        try
        {
            var n = input.ReadAtLeast(buffer.AsSpan(0, maxLength + 1), maxLength + 1, throwOnEndOfStream: false);
            if (n > maxLength) throw bad("file exceeds 256 KiB");
            digest = Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, n)));
            var doc = JsonDocument.Parse(buffer.AsMemory(0, n).ToArray(), new JsonDocumentOptions { MaxDepth = 12 });
            try { LibraryManifest.UniqueKeys(doc.RootElement); }
            catch (InvalidDataException) { doc.Dispose(); throw bad("duplicate key"); }
            return doc;
        }
        catch (JsonException) { throw bad("malformed descriptor"); }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public static LibraryImage VerifyEntry(Manifest manifest, byte[] bytes, bool allowTestProvider = false) =>
        VerifyEntryCore(manifest, bytes, allowTestProvider, contributor: false);

    private static LibraryImage VerifyEntryCore(Manifest manifest, byte[] bytes, bool allowTestProvider, bool contributor)
    {
        try
        {
            using var pe = new PEReader(new MemoryStream(bytes, writable: false));
            var localEntry = contributor || manifest.Libraries?.BindingPin == LibraryManifest.LocalPin;
            if (localEntry && (pe.PEHeaders.CorHeader is not { } header || !header.Flags.HasFlag(CorFlags.ILOnly)))
                throw Bad(manifest, $"{manifest.EntryAssembly} must be a managed IL assembly.");
            var metadata = pe.GetMetadataReader();
            var assembly = metadata.GetAssemblyDefinition();
            var name = metadata.GetString(assembly.Name);
            if (!string.Equals(name, Path.GetFileNameWithoutExtension(manifest.EntryAssembly), StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Kiln.", StringComparison.OrdinalIgnoreCase) || name.StartsWith("System.", StringComparison.OrdinalIgnoreCase))
                throw Bad(manifest, $"assembly identity {name} does not match a private entry named {manifest.EntryAssembly}.");
            var expected = new Dictionary<string, string>(StringComparer.Ordinal);
            if (manifest.Libraries is { } library)
            {
                if (library.BindingPin is { } binding) expected.Add("Kiln.Library.Binding.v1", binding);
                foreach (var member in library.Members)
                {
                    expected.Add("Kiln.Library.v1." + member.Id, member.Fingerprint);
                    expected.Add("Kiln.Library.Shape.v1." + member.Id, member.Canonical);
                }
                foreach (var (query, source) in library.Observations)
                    expected.Add("Kiln.Library.Observation.v1." + query, source);
                foreach (var (query, number) in library.Numbers)
                    expected.Add("Kiln.Library.Number.v1." + query, number.Pin);
                if (library.PeerPin(manifest) is { } peer)
                    expected.Add("Kiln.Library.Peers.v1", peer);
            }
            else if (!contributor) throw Bad(manifest, "missing library declaration.");
            var testProvider = false;
            foreach (var handle in assembly.GetCustomAttributes())
            {
                var a = metadata.GetCustomAttribute(handle);
                if (a.Constructor.Kind != HandleKind.MemberReference) continue;
                var parent = metadata.GetMemberReference((MemberReferenceHandle)a.Constructor).Parent;
                if (parent.Kind != HandleKind.TypeReference) continue;
                var type = metadata.GetTypeReference((TypeReferenceHandle)parent);
                if (!metadata.StringComparer.Equals(type.Namespace, "System.Reflection") ||
                    !metadata.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute")) continue;
                var blob = metadata.GetBlobReader(a.Value);
                if (blob.ReadUInt16() != 1 || blob.ReadSerializedString() is not { } key ||
                    !key.StartsWith("Kiln.Library.", StringComparison.Ordinal)) continue;
                if (key == "Kiln.Library.TestProvider.v1")
                {
                    if (!allowTestProvider || testProvider || blob.ReadSerializedString() != manifest.Id)
                        throw Bad(manifest, "A generated test provider is only supported in a loose TestKit folder.");
                    testProvider = true;
                    continue;
                }
                if (!expected.Remove(key, out var value) || value != blob.ReadSerializedString())
                    throw Bad(manifest, $"duplicate, unexpected or mismatched contract pin {key}. Rebuild with the selected contract.");
            }
            if (expected.Count != 0) throw Bad(manifest, $"missing contract pin {expected.Keys.First()}. Rebuild with the library SDK.");
            CheckLifecycle(manifest, metadata);
            if (localEntry && !HasModEntry(metadata, manifest.EntryType))
                throw Bad(manifest, $"{manifest.EntryAssembly} needs one concrete Kiln.Mod with a public parameterless constructor. Check entryType.");
            if (contributor) return new(manifest.EntryAssembly, bytes);
            // AssemblyRef includes calls and type uses in method bodies, even if no public signature mentions them.
            Version? blocks = null;
            Version? hooks = null;
            var services = new List<string>();
            foreach (var handle in metadata.AssemblyReferences)
            {
                var reference = metadata.GetAssemblyReference(handle);
                var dependency = metadata.GetString(reference.Name);
                if (dependency == "Kiln.Api" || Platform(dependency, metadata.GetBlobBytes(reference.PublicKeyOrToken))) continue;
                if (KilnServiceAssemblies.Contains(dependency))
                {
                    if (services.Contains(dependency) || reference.Flags != 0 || !reference.PublicKeyOrToken.IsNil || !reference.Culture.IsNil)
                        throw Bad(manifest, $"{dependency} requires a single host reference. Reference it through KilnServices.");
                    services.Add(dependency);
                    if (dependency == "Kiln.Blocks" && AsksProductQuery(metadata))
                    {
                        if (manifest.Clients == ManifestClients.None || !manifest.Libraries!.Uses.Values.Any(IsProductQuery))
                            throw Bad(manifest, "Blocks.Query and PlanQuery require clients kiln or mod and an imported authority i32 query.");
                        blocks = reference.Version;
                    }
                    if (dependency == "Kiln.Hooks" && manifest.Libraries!.Provides.Values.Any(m => m.Kind == "gameFunction"))
                        hooks = reference.Version;
                    continue;
                }
                throw Bad(manifest, $"portable binding 1 cannot reference CLR assembly {dependency}. " +
                    (dependency.StartsWith("Kiln.", StringComparison.Ordinal)
                        ? "This Kiln offers mods no service of that name. If the mod was built with a newer Kiln, update Kiln."
                        : "Use generated keys or a separate required adapter."));
            }
            return new(manifest.EntryAssembly, bytes) { BlocksVersion = blocks, HooksVersion = hooks, Services = services };
        }
        catch (Exception e) when (e is BadImageFormatException or InvalidOperationException or ArgumentException or OverflowException)
        {
            throw Bad(manifest, $"unreadable assembly metadata in {manifest.EntryAssembly}. Rebuild the package.");
        }
    }

    // An async void override can return before configuration has succeeded or
    // before cleanup has finished. Reject it in the SDK and on the same verified
    // bytes at admission. Do not execute the entry just to inspect its methods.
    private static void CheckLifecycle(Manifest manifest, MetadataReader metadata)
    {
        foreach (var handle in metadata.MethodDefinitions)
        {
            var method = metadata.GetMethodDefinition(handle);
            if ((method.Attributes & (MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.Static))
                != MethodAttributes.Virtual) continue;
            if (!metadata.StringComparer.Equals(method.Name, "OnLoad") &&
                !metadata.StringComparer.Equals(method.Name, "OnUnload")) continue;
            var signature = metadata.GetBlobReader(method.Signature);
            if (signature.ReadSignatureHeader().IsGeneric || signature.ReadCompressedInteger() != 0 ||
                signature.ReadSignatureTypeCode() != SignatureTypeCode.Void) continue;
            foreach (var attribute in method.GetCustomAttributes())
            {
                var ctor = metadata.GetCustomAttribute(attribute).Constructor;
                if (ctor.Kind != HandleKind.MemberReference) continue;
                var parent = metadata.GetMemberReference((MemberReferenceHandle)ctor).Parent;
                if (parent.Kind != HandleKind.TypeReference) continue;
                var type = metadata.GetTypeReference((TypeReferenceHandle)parent);
                if (metadata.StringComparer.Equals(type.Name, "AsyncStateMachineAttribute") &&
                    metadata.StringComparer.Equals(type.Namespace, "System.Runtime.CompilerServices") &&
                    DerivesFromMod(metadata, method.GetDeclaringType()))
                    throw Bad(manifest, $"{metadata.GetString(method.Name)} must complete synchronously. Remove async void from library setup and teardown.");
            }
        }
    }

    // Follow the loader's explicit name or single exported subclass rule using
    // only the approved image. A different class in the same DLL cannot stand
    // in for a missing entryType, even when it derives from Kiln.Mod.
    private static bool HasModEntry(MetadataReader metadata, string? entryType)
    {
        TypeDefinitionHandle selected = default;
        foreach (var handle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(handle);
            if ((type.Attributes & TypeAttributes.Abstract) != 0 ||
                !MatchesEntry(metadata, type, entryType) || !DerivesFromMod(metadata, handle, requireApi: true)) continue;
            if (!selected.IsNil) return false;
            selected = handle;
        }
        if (selected.IsNil) return false;
        var entry = metadata.GetTypeDefinition(selected);
        if (entry.GetGenericParameters().Count != 0) return false;
        foreach (var handle in entry.GetMethods())
        {
            var method = metadata.GetMethodDefinition(handle);
            if ((method.Attributes & (MethodAttributes.MemberAccessMask | MethodAttributes.Static)) != MethodAttributes.Public ||
                !metadata.StringComparer.Equals(method.Name, ".ctor")) continue;
            var signature = metadata.GetBlobReader(method.Signature);
            var header = signature.ReadSignatureHeader();
            if (header.IsInstance && !header.IsGeneric && signature.ReadCompressedInteger() == 0 &&
                signature.ReadSignatureTypeCode() == SignatureTypeCode.Void) return true;
        }
        return false;
    }

    private static bool MatchesEntry(MetadataReader metadata, TypeDefinition type, string? entryType)
    {
        var remaining = entryType.AsSpan();
        for (var left = metadata.TypeDefinitions.Count; left > 0; --left)
        {
            var parent = type.GetDeclaringType();
            if (entryType is null)
            {
                var visibility = type.Attributes & TypeAttributes.VisibilityMask;
                if (parent.IsNil) return visibility == TypeAttributes.Public;
                if (visibility != TypeAttributes.NestedPublic) return false;
            }
            else
            {
                var split = remaining.LastIndexOf(parent.IsNil ? '.' : '+');
                if (!remaining[(split + 1)..].SequenceEqual(metadata.GetString(type.Name))) return false;
                if (parent.IsNil)
                    return split < 0 ? type.Namespace.IsNil : remaining[..split].SequenceEqual(metadata.GetString(type.Namespace));
                if (split < 0) return false;
                remaining = remaining[..split];
            }
            type = metadata.GetTypeDefinition(parent);
        }
        return false;
    }

    private static bool DerivesFromMod(MetadataReader metadata, TypeDefinitionHandle type, bool requireApi = false)
    {
        EntityHandle current = type;
        // Walk local bases, including a constructed generic base. A broken cycle
        // must not turn package inspection into an unbounded traversal.
        for (var left = metadata.TypeDefinitions.Count; left > 0 && current.Kind == HandleKind.TypeDefinition; --left)
        {
            current = metadata.GetTypeDefinition((TypeDefinitionHandle)current).BaseType;
            if (current.IsNil) return false;
            if (current.Kind == HandleKind.TypeSpecification)
            {
                var signature = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)current).Signature);
                if (signature.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance ||
                    signature.ReadSignatureTypeCode() != SignatureTypeCode.TypeHandle) return false;
                current = signature.ReadTypeHandle();
            }
        }
        if (current.Kind != HandleKind.TypeReference) return false;
        var root = metadata.GetTypeReference((TypeReferenceHandle)current);
        return metadata.StringComparer.Equals(root.Namespace, "Kiln") && metadata.StringComparer.Equals(root.Name, "Mod")
            && (!requireApi || root.ResolutionScope.Kind == HandleKind.AssemblyReference &&
                metadata.StringComparer.Equals(metadata.GetAssemblyReference((AssemblyReferenceHandle)root.ResolutionScope).Name, "Kiln.Api"));
    }

    // Blocks.Query and BlockCompileContext.PlanQuery carry a library call through an applied block. They only answer on the
    // service the host verified against this game build, so their users still need exactly that one.
    private static bool AsksProductQuery(MetadataReader metadata)
    {
        foreach (var handle in metadata.MemberReferences)
        {
            var member = metadata.GetMemberReference(handle);
            if (member.Parent.Kind != HandleKind.TypeReference) continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
            if (type.ResolutionScope.Kind != HandleKind.AssemblyReference || !metadata.StringComparer.Equals(type.Namespace, "Kiln") ||
                !metadata.StringComparer.Equals(metadata.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name, "Kiln.Blocks"))
                continue;
            if (metadata.StringComparer.Equals(type.Name, "Blocks") && metadata.StringComparer.Equals(member.Name, "Query") ||
                metadata.StringComparer.Equals(type.Name, "BlockCompileContext") && metadata.StringComparer.Equals(member.Name, "PlanQuery"))
                return true;
        }
        return false;
    }

    private static bool IsProductQuery(LibraryMember member)
    {
        static bool Integer(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.ValueEquals("i32") :
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty("type", out var type) && type.ValueEquals("i32");
        return member is { Kind: "call", Effect: "query", Role: "authority" } &&
            Integer(member.Definition.GetProperty("input")) && Integer(member.Definition.GetProperty("output"));
    }

    private static bool Platform(string name, byte[] token) =>
        (name is "mscorlib" or "netstandard" or "System" or "Microsoft.CSharp" || name.StartsWith("System.", StringComparison.Ordinal)) &&
        Convert.ToHexStringLower(token) is "b03f5f7f11d50a3a" or "b77a5c561934e089" or "cc7b13ffcd2ddd51" or "7cec85d7bea7798e";

    private static InvalidDataException Bad(Manifest m, string reason) =>
        new($"libraries: {m.Id} {m.Version}: {reason}");
}
