// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json;
using Kiln.Host;
using Microsoft.Build.Framework;

namespace Kiln.Sdk;

/// <summary>Generate local typed keys and a portable reference without linking provider assemblies.</summary>
public sealed partial class KilnLibraryKeys : Microsoft.Build.Utilities.Task
{
    [Required] public string Source { get; set; } = "";
    [Required] public string ModId { get; set; } = "";
    [Required] public string OutputFile { get; set; } = "";
    [Required] public string ReferenceFile { get; set; } = "";
    public string DocumentationFile { get; set; } = "";
    public ITaskItem[] References { get; set; } = [];
    public ITaskItem[] Dependencies { get; set; } = [];
    [Output] public string Generated { get; private set; } = "";
    [Output] public string Contract { get; private set; } = "";
    [Output] public string Documentation { get; private set; } = "";

    public override bool Execute()
    {
        var optedIn = References.Length != 0 || TestContract.Length != 0;
        try
        {
            if (TestContract.Length != 0) return GenerateDouble();
            var text = File.Exists(Source) ? File.ReadAllText(Source) : "{}";
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("libraries", out _))
            {
                if (References.Length != 0) throw new InvalidDataException("Declare the imported members in kiln.mod.json before adding KilnLibraryReference.");
                return true;
            }
            optedIn = true;
            var manifest = Manifest.Parse(text);
            var libraries = manifest.Libraries!;
            if (manifest.Id != ModId) throw new InvalidDataException($"KilnModId {ModId} disagrees with the library owner {manifest.Id} in {Source}.");
            foreach (var item in Dependencies)
            {
                var dep = manifest.Dependencies.FirstOrDefault(d => d.Id == item.ItemSpec);
                var version = item.GetMetadata("Version");
                var optional = string.Equals(item.GetMetadata("Optional"), "true", StringComparison.OrdinalIgnoreCase);
                if (dep is null || dep.Optional != optional || dep.RangeText != (version.Length == 0 ? "*" : version))
                    throw new InvalidDataException($"KilnDependency {item.ItemSpec} disagrees with the library manifest. Keep one matching dependency declaration.");
            }
            var owners = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in References)
                CheckReference(item.GetMetadata("FullPath"), libraries, owners);

            Write(OutputFile, Render(manifest));
            Generated = OutputFile;
            if (libraries.Provides.Count != 0)
            {
                Write(ReferenceFile, Reference(manifest.Id, libraries));
                Contract = ReferenceFile;
                if (DocumentationFile.Length != 0)
                {
                    Write(DocumentationFile, ProviderPage(manifest));
                    Documentation = DocumentationFile;
                }
            }
            return true;
        }
        catch (JsonException) when (!optedIn)
        {
            // Keep the ordinary manifest task's KILN001 diagnostic for a malformed source file.
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException)
        {
            Log.LogError(null, "KILN041", null, Source, 0, 0, 0, 0, $"library contract: {e.Message}");
            return false;
        }
    }

    private static void Write(string file, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        if (!File.Exists(file) || File.ReadAllText(file) != value) File.WriteAllText(file, value);
    }

    private static void CheckReference(string path, LibraryManifest libraries, HashSet<string> owners)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        LibraryManifest.UniqueKeys(root);
        var owner = root.GetProperty("owner").GetString()!;
        var uses = libraries.Uses.Values.Where(member => member.Owner == owner).ToArray();
        if (root.GetProperty("format").GetInt32() != 1 || root.GetProperty("binding").GetInt32() != libraries.Binding
            || uses.Length == 0 || !owners.Add(owner))
            throw new InvalidDataException($"Unknown, duplicate or incompatible contract reference {path}.");
        var rows = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var row in root.GetProperty("members").EnumerateArray())
        {
            var id = row.GetProperty("shape").GetProperty("id").GetString();
            if (id is null || !id.StartsWith(owner + ":", StringComparison.Ordinal) || !rows.TryAdd(id, row))
                throw new InvalidDataException($"Invalid or repeated public member in {path}.");
        }
        foreach (var use in uses)
        {
            if (!rows.TryGetValue(use.Id, out var row) || !SemVersion.TryParse(row.GetProperty("version").GetString(), out var version)
                || use.Major != version.Major || !use.Range!.Satisfies(version)
                || use.Fingerprint != row.GetProperty("sha256").GetString()
                || use.Canonical != JsonSerializer.Serialize(row.GetProperty("shape")))
                throw new InvalidDataException($"{use.Id} does not match {path}. Refresh the pinned contract or select a compatible version.");
        }
    }

    private static string Reference(string owner, LibraryManifest libraries)
    {
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("format", 1);
            writer.WriteNumber("binding", libraries.Binding);
            writer.WriteString("owner", owner);
            writer.WriteStartArray("members");
            foreach (var member in libraries.Provides.Values.OrderBy(m => m.Id, StringComparer.Ordinal))
            {
                using var json = JsonDocument.Parse(member.Canonical);
                writer.WriteStartObject();
                writer.WriteString("version", member.Version!.Value.ToString());
                writer.WriteString("sha256", member.Fingerprint);
                writer.WritePropertyName("shape");
                json.RootElement.WriteTo(writer);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(bytes.ToArray()) + "\n";
    }

    private static string Render(Manifest manifest, bool testProvider = false)
    {
        var libraries = manifest.Libraries!;
        var output = new StringBuilder("// <auto-generated/>\n#nullable enable\n");
        var members = libraries.Members.OrderBy(m => m.Id, StringComparer.Ordinal).ToArray();
        if (testProvider)
            output.Append($"[assembly: global::System.Reflection.AssemblyMetadata(\"Kiln.Library.TestProvider.v1\", \"{manifest.Id}\")]\n");
        foreach (var member in members)
        {
            output.Append($"[assembly: global::System.Reflection.AssemblyMetadata(\"Kiln.Library.v1.{member.Id}\", \"{member.Fingerprint}\")]\n");
            output.Append($"[assembly: global::System.Reflection.AssemblyMetadata(\"Kiln.Library.Shape.v1.{member.Id}\", {JsonSerializer.Serialize(member.Canonical)})]\n");
        }
        foreach (var (query, source) in libraries.Observations.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            output.Append($"[assembly: global::System.Reflection.AssemblyMetadata(\"Kiln.Library.Observation.v1.{query}\", \"{source}\")]\n");
        foreach (var (query, number) in libraries.Numbers.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            output.Append($"[assembly: global::System.Reflection.AssemblyMetadata(\"Kiln.Library.Number.v1.{query}\", {JsonSerializer.Serialize(number.Pin)})]\n");
        if (libraries.PeerPin(manifest) is { } peer)
            output.Append($"[assembly: global::System.Reflection.AssemblyMetadata(\"Kiln.Library.Peers.v1\", \"{peer}\")]\n");
        output.Append("namespace Kiln.Contracts;\n");
        foreach (var group in members.GroupBy(m => m.Owner))
        {
            var owner = OwnerName(group.Key);
            output.Append($"internal static class {owner}\n{{\n");
            Area(owner, group.ToArray(), 0, "    ");
            output.Append("}\n");
        }
        return output.ToString();

        void Area(string parent, LibraryMember[] group, int depth, string indent)
        {
            string[] PathOf(LibraryMember m) => m.Id[(m.Owner.Length + 1)..].Split('.');
            foreach (var path in group.GroupBy(m => PathOf(m)[depth]))
            {
                var name = SegmentName(parent, path.Key);
                var leaf = path.FirstOrDefault(m => PathOf(m).Length == depth + 1);
                if (leaf is null)
                {
                    output.Append($"{indent}internal static class {name}\n{indent}{{\n");
                    Area(name, path.ToArray(), depth + 1, indent + "    ");
                    output.Append($"{indent}}}\n");
                    continue;
                }
                if (path.Count() != 1) throw new InvalidDataException($"{leaf.Id} is also a contract area. Rename the member or its subarea.");
                var input = TypeOf(leaf.Definition.GetProperty("input"));
                var key = leaf.Kind switch
                {
                    "call" => $"LibraryCall<{input}, {TypeOf(leaf.Definition.GetProperty("output"))}>",
                    "modifier" => $"LibraryModifier<{input}, {TypeOf(leaf.Definition.GetProperty("output"))}>",
                    "notice" => $"LibraryNotice<{input}>",
                    "function" => $"LibraryObservation<{input}>",
                    "decision" => $"LibraryDecision<{input}>",
                    _ => throw new InvalidDataException($"No C# projection for {leaf.Kind}."),
                };
                output.Append($"{indent}/// <summary>{leaf.Id} ({leaf.Kind}, {leaf.Role}, world). Requires an admitted grant.</summary>\n");
                output.Append($"{indent}internal static readonly global::Kiln.{key} {name} = new(\"{leaf.Id}\", {JsonSerializer.Serialize(leaf.Canonical)});\n");
            }
        }
    }

    private static string SegmentName(string parent, string segment)
    {
        var name = char.ToUpperInvariant(segment[0]) + segment[1..];
        return name == parent ? "_" + name : name;
    }

    // A reversible spelling. In particular, my.mod, my-mod and my_mod never collapse to the same symbol.
    private static string OwnerName(string id)
    {
        var name = new StringBuilder();
        if (char.IsAsciiDigit(id[0])) name.Append('_');
        foreach (var c in id)
            if (char.IsAsciiLetterOrDigit(c)) name.Append(name.Length == 0 ? char.ToUpperInvariant(c) : c);
            else name.Append($"_{(int)c:X2}");
        return name.ToString();
    }

    private static string TypeOf(JsonElement shape)
    {
        if (shape.ValueKind == JsonValueKind.String) return Atom(shape.GetString()!);
        if (shape.TryGetProperty("fields", out var fields))
            return "(" + string.Join(", ", fields.EnumerateArray().Select(f => $"{TypeOf(f)} @{f.GetProperty("name").GetString()}")) + ")";
        var type = Atom(shape.GetProperty("type").GetString()!);
        if (shape.TryGetProperty("nullable", out _)) type += "?";
        return shape.TryGetProperty("optional", out _) ? $"global::Kiln.LibraryOptional<{type}>" : type;
    }

    private static string Atom(string type) => type switch
    {
        "i8" => "sbyte", "u8" => "byte", "i16" => "short", "u16" => "ushort",
        "i32" or "enum" => "int", "u32" => "uint", "i64" => "long", "u64" => "ulong",
        "f32" => "float", "f64" => "double", "bool" => "bool",
        "text" or "playerKey" or "contentId" => "string", "bytes" => "global::Kiln.LibraryBytes",
        _ => throw new InvalidDataException($"No portable C# type for {type}."),
    };
}
