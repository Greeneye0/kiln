// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln.Host;
using Microsoft.Build.Framework;

namespace Kiln.Sdk;

public sealed partial class KilnLibraryKeys
{
    public string TestContract { get; set; } = "";
    public string TestVersion { get; set; } = "";
    public string TestEntry { get; set; } = "";
    public string TestManifestFile { get; set; } = "";
    [Output] public string TestManifest { get; private set; } = "";

    // Generate a single loose TestKit provider entirely from the public pin.
    // It has no production dependencies or private data, peer or native rights.
    private bool GenerateDouble()
    {
        if (File.Exists(Source) || References.Length != 0 || Dependencies.Length != 0)
            throw new InvalidDataException("A test provider needs a separate project without a manifest, imports or dependencies.");
        if (TestManifestFile.Length == 0 || TestEntry.Length == 0 || TestVersion.Length == 0)
            throw new InvalidDataException("Specify the simulated provider version, assembly and test manifest output.");
        using var doc = JsonDocument.Parse(File.ReadAllText(TestContract));
        var root = doc.RootElement;
        LibraryManifest.UniqueKeys(root);
        if (root.GetProperty("owner").GetString() != ModId)
            throw new InvalidDataException("The test project's KilnModId must match its public contract owner.");
        var rows = root.GetProperty("members");
        if (rows.GetArrayLength() is < 1 or > LibraryManifest.MaxMembers)
            throw new InvalidDataException($"A test contract must have 1 to {LibraryManifest.MaxMembers} members.");
        string? role = null;
        var provisions = new JsonArray();
        foreach (var row in rows.EnumerateArray())
        {
            var shape = row.GetProperty("shape");
            var id = shape.GetProperty("id").GetString();
            if (id is null || !id.StartsWith(ModId + ":", StringComparison.Ordinal))
                throw new InvalidDataException("Every test member must belong to the indicated owner.");
            role ??= shape.GetProperty("role").GetString();
            if (role != shape.GetProperty("role").GetString() || shape.GetProperty("effect").GetString() != "query" ||
                shape.GetProperty("kind").GetString() == "function")
                throw new InvalidDataException("Test providers support one role and only local queries, modifiers, decisions and notices.");
            var provision = JsonNode.Parse(shape.GetRawText())!.AsObject();
            provision.Remove("id");
            provision.Remove("major");
            provision["name"] = id[(ModId.Length + 1)..];
            provision["version"] = row.GetProperty("version").GetString();
            provisions.Add(provision);
        }
        var text = new JsonObject
        {
            ["id"] = ModId, ["version"] = TestVersion, ["name"] = $"TestKit double for {ModId}",
            ["apiVersion"] = "=" + LibraryManifest.FixtureApi, ["gate"] = 1,
            ["side"] = role == "authority" ? "server" : "client",
            ["entryAssembly"] = TestEntry, ["entryType"] = "Kiln.Contracts.ProviderDouble",
            ["libraries"] = new JsonObject { ["format"] = 1, ["binding"] = 1, ["provides"] = provisions },
        }.ToJsonString();
        var manifest = Manifest.Parse(text);
        // Round-trip through the production reader and reference writer. This also
        // checks every hash, major, version, binding, field and unknown property.
        var normalized = Reference(ModId, manifest.Libraries!);
        if (!JsonNode.DeepEquals(JsonNode.Parse(normalized), JsonNode.Parse(root.GetRawText())))
            throw new InvalidDataException("Use the unmodified SDK contract, including its member versions, hashes and binding revision.");
        var source = Render(manifest, testProvider: true) + DoubleSource(manifest);
        Write(TestManifestFile, text);
        Write(OutputFile, source);
        TestManifest = TestManifestFile;
        Generated = OutputFile;
        return true;
    }

    private static string DoubleSource(Manifest manifest)
    {
        var fields = new StringBuilder();
        var sources = new StringBuilder();
        var calls = new StringBuilder();
        foreach (var member in manifest.Libraries!.Provides.Values.OrderBy(m => m.Id, StringComparer.Ordinal))
        {
            var symbol = OwnerName(manifest.Id);
            var key = $"global::Kiln.Contracts.{symbol}";
            var local = member.Id[(manifest.Id.Length + 1)..].Split('.');
            foreach (var part in local)
            {
                symbol = SegmentName(symbol, part);
                key += "." + symbol;
            }
            var suffix = string.Join("_", local.Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
            var input = TypeOf(member.Definition.GetProperty("input"));
            if (member.Kind == "call")
            {
                var output = TypeOf(member.Definition.GetProperty("output"));
                var answer = $"global::Kiln.LibraryAnswer<{output}>";
                fields.Append($"    private global::System.Func<{input}, {answer}>? Reply_{suffix} {{ get; set; }}\n");
                calls.Append($"        api.Provide({key}, Reply_{suffix} ?? (static _ => {answer}.Reject()));\n");
                continue;
            }
            var source = member.Kind switch
            {
                "modifier" => $"LibraryModifierSource<{input}, {TypeOf(member.Definition.GetProperty("output"))}>",
                "decision" => $"LibraryDecisionSource<{input}>",
                "notice" => $"LibraryNoticeSource<{input}>",
                _ => throw new InvalidDataException("Unsupported test contract."),
            };
            fields.Append($"    private global::Kiln.{source} Source_{suffix} {{ get; set; }}\n");
            sources.Append($"        Source_{suffix} = api.Define({key});\n");
        }
        return "public sealed partial class ProviderDouble : global::Kiln.Mod\n{\n" + fields +
            "    partial void Configure();\n    public override void OnLoad()\n    {\n" +
            "        var api = Context.Libraries;\n" + sources + "        Configure();\n" + calls + "    }\n}\n";
    }
}
