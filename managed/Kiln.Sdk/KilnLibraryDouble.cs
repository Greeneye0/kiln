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
        var (owner, members) = LibraryManifest.ReadReference(TestContract);
        if (owner != ModId)
            throw new InvalidDataException("The test project's KilnModId must match its public contract owner.");
        string? role = null;
        var hasGameFunction = false;
        var provisions = new JsonArray();
        foreach (var member in members.Values.OrderBy(m => m.Id, StringComparer.Ordinal))
        {
            role ??= member.Role;
            if (member.Kind == "gameFunction") hasGameFunction = true;
            if (role != member.Role || member.Kind == "function" || (member.Effect != "query" && member.Kind != "gameFunction"))
                throw new InvalidDataException("Test providers support one role and only local queries, modifiers, decisions, notices and game functions.");
            provisions.Add(JsonSerializer.SerializeToNode(member.Definition));
        }
        var text = new JsonObject
        {
            ["id"] = ModId, ["version"] = TestVersion, ["name"] = $"TestKit double for {ModId}",
            ["apiVersion"] = hasGameFunction ? LibraryManifest.GameFunctionApi : LibraryManifest.LocalApi, ["gate"] = 1,
            ["side"] = role == "authority" ? "server" : "client",
            ["entryAssembly"] = TestEntry, ["entryType"] = "Kiln.Contracts.ProviderDouble",
            ["libraries"] = new JsonObject { ["format"] = 1, ["binding"] = 1, ["provides"] = provisions },
        }.ToJsonString();
        var manifest = Manifest.Parse(text);
        // Replay each public member through provider admission without any private rights.
        foreach (var member in members.Values)
            if (manifest.Libraries!.Provides[member.Id].Fingerprint != member.Fingerprint)
                throw new InvalidDataException($"The simulated {member.Id} does not match the public contract.");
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
            if (member.Kind == "gameFunction")
            {
                var output = TypeOf(member.Definition.GetProperty("output"));
                var answer = $"global::Kiln.LibraryAnswer<{output}>";
                fields.Append($"    private global::System.Func<{input}, {answer}>? Reply_{suffix} {{ get; set; }}\n");
                fields.Append($"    private global::Kiln.LibraryGameSource<{input}, {output}> Source_{suffix} {{ get; set; }}\n");
                calls.Append($"        Source_{suffix} = api.Define({key}, Reply_{suffix} ?? (static _ => {answer}.Reject()));\n");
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
