// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln.Host;

namespace Kiln.Sdk;

public sealed partial class KilnLibraryKeys
{
    // Generate from normalized public shapes only. Private bindings, peer policy, package
    // paths and implementation notes are not part of the consumer interface.
    private static string ProviderPage(Manifest manifest)
    {
        var owner = manifest.Id;
        var api = manifest.Libraries!;
        var page = new StringBuilder();
        page.AppendLine($"# `{owner}` public API");
        page.AppendLine();
        page.AppendLine($"Package `{manifest.ParsedVersion}` · contract format 1 · C# binding {api.Binding}");
        page.AppendLine();
        page.AppendLine("This experimental C# API requires a qualified host. Check each language adapter separately.");
        page.AppendLine();
        page.AppendLine($"Pin `{owner}.contract.json` with a `KilnLibraryReference` item. Add a direct dependency on `{owner}`");
        page.AppendLine($"using a compatible package range such as `={manifest.ParsedVersion}`. Declare each member you use");
        page.AppendLine("in `libraries.uses`. The examples below pin exact member versions. Add `using Kiln;`.");
        page.AppendLine("Use the full key in `OnLoad`. When the owner name is unambiguous, you can import");
        page.AppendLine("`Kiln.Contracts` and use the short name shown in each heading.");
        page.AppendLine();
        page.AppendLine("| Member | Kind | Version | Role | Units |");
        page.AppendLine("| --- | --- | --- | --- | --- |");
        var members = api.Provides.Values.OrderBy(m => m.Id, StringComparer.Ordinal).ToArray();
        foreach (var m in members)
            page.AppendLine($"| `{m.Id}` | {m.Kind} | {m.Version} | {m.Role} | `{m.Definition.GetProperty("units").GetString()}` |");
        foreach (var m in members)
        {
            var segment = OwnerName(owner);
            var key = segment;
            foreach (var part in m.Id[(owner.Length + 1)..].Split('.'))
            {
                segment = SegmentName(segment, part);
                key += "." + segment;
            }
            var request = TypeOf(m.Definition.GetProperty("input"));
            var response = m.Definition.TryGetProperty("output", out var output) ? TypeOf(output) : null;
            var shape = JsonNode.Parse(m.Canonical)!.AsObject();
            shape.Add("range", "=" + m.Version);
            page.AppendLine();
            page.AppendLine($"## `{key}`");
            page.AppendLine();
            page.AppendLine($"`{m.Id}` · {m.Kind} {m.Version} · {m.Effect} · `{shape["thread"]}` · {shape["scope"]} scope");
            page.AppendLine();
            page.AppendLine($"The input type is `{request}`." + (response is null ? "" : $" The output type is `{response}`."));
            page.AppendLine();
            switch (m.Kind)
            {
                case "decision":
                    page.AppendLine($"The first decisive vote wins. All pass means `{shape["default"]}`. A voter fault produces `{shape["fault"]}`.");
                    break;
                case "modifier":
                    page.AppendLine("Each listener receives the subject, the original value and the current value. Passing keeps the current value.");
                    break;
                case "notice":
                    page.AppendLine("Observe the final fact once. A notice cannot change a completed result.");
                    break;
                case "function" when shape["units"]?.GetValue<string>() == "sampleTimestamp":
                    page.AppendLine("Dedicated server only. Copies a signed timestamp from the verified weather operation. The listener cannot change the call.");
                    break;
                case "function":
                    page.AppendLine("Direct observation requires a declared subscription and a supported site. The copied argument confers no right to call the original.");
                    break;
                default:
                    page.AppendLine(m.Effect == "mutation"
                        ? "Mutation is unavailable on the ordinary host. Never retry an uncertain result automatically."
                        : "Bind during setup and retain the binding. Call it on the indicated tick with the current world and a validated input.");
                    break;
            }
            page.AppendLine();
            // A valid owner can shadow Mod, a name from the consumer's assembly,
            // or an implicitly imported class. Keep the public key unambiguous.
            key = "global::Kiln.Contracts." + key;
            page.AppendLine("```csharp");
            page.AppendLine(m.Kind switch
            {
                "call" => $"var binding = Context.Libraries.Bind({key});",
                "modifier" => $"Context.Libraries.Subscribe({key}, (_, _, _) => LibraryChange<{response}>.Pass());",
                "decision" => $"Context.Libraries.Subscribe({key}, _ => LibraryVote.Pass);",
                "notice" => $"Context.Libraries.Subscribe({key}, value => {{ }});",
                "function" => $"Context.Libraries.Observe({key}, value => {{ }});",
                _ => throw new InvalidDataException($"Unknown library member kind {m.Kind}."),
            });
            page.AppendLine("```");
            page.AppendLine();
            page.AppendLine("Add this object to the consumer’s `libraries.uses` array.");
            page.AppendLine();
            page.AppendLine("```json");
            page.AppendLine(shape.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            page.AppendLine("```");
            page.AppendLine();
            page.AppendLine($"Shape SHA-256 `{m.Fingerprint}`");
        }
        page.AppendLine();
        page.AppendLine("## Checking an update");
        page.AppendLine();
        page.AppendLine($"Run `kiln library diff previous.contract.json {owner}.contract.json` before updating a pin.");
        page.AppendLine("A `RangeMismatch` means the selected provider or member is outside the requested versions.");
        page.AppendLine("For `ContractMismatch`, compare the reported field with the public shape, then rebuild against a compatible contract.");
        page.AppendLine("For `StaleGeneration`, check the current world and binding before issuing another request.");
        page.AppendLine("A `ProviderFault` can leave the effect uncertain. Inspect the provider diagnostics before taking further action.");
        return page.ToString().ReplaceLineEndings("\n");
    }
}
