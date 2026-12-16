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
                case "gameFunction":
                {
                    var modeList = string.Join(", ", m.Modes.Select(mode => $"`{mode}`"));
                    page.AppendLine($"Kiln API `0.2.64` or later is required. The provider allows {modeList}.");
                    page.AppendLine();
                    page.AppendLine(m.HasMode("call")
                        ? "Bind in `OnLoad` and keep the binding. On the declared tick, call `binding.TryCall(Context.Libraries.World, request)` and check `Succeeded` before reading `Value`."
                        : "Hook-only access. Register handlers in `OnLoad`. Kiln runs them when the provider dispatches this action. They cannot initiate a call.");
                    if (m.HasMode("before"))
                        page.AppendLine((m.HasMode("edit"), m.HasMode("cancel")) switch
                        {
                            (true, true) => "`Before` handlers may pass, edit the request or cancel with a validated reply.",
                            (true, false) => "`Before` handlers may pass or edit the request.",
                            (false, true) => "`Before` handlers may pass or cancel with a validated reply.",
                            (false, false) => "`Before` handlers must return `Pass()`.",
                        });
                    if (m.HasMode("override"))
                        page.AppendLine("Register an override only if you intend to replace the action. The last eligible override wins and can call the original once.");
                    page.AppendLine(m.Effect == "mutation"
                        ? "This action can change game state. Call it only from a writable context. If the outcome is uncertain, check what happened before retrying."
                        : "This action runs in a read-only context.");
                    page.AppendLine();
                    page.AppendLine("Choose the lines your mod needs for `OnLoad`.");
                    break;
                }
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
                "gameFunction" => GameFunctionSnippet(m, key, request, response!),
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

    private static string GameFunctionSnippet(LibraryMember member, string key, string request, string response)
    {
        var lines = new List<string>();
        if (member.HasMode("call"))
            lines.Add($"var binding = Context.Libraries.Bind({key});");
        if (member.HasMode("before"))
            lines.Add($"Context.Libraries.Before({key}, _ => LibraryGameChange<{request}, {response}>.Pass());");
        if (member.HasMode("override"))
            lines.Add($"Context.Libraries.Override({key}, (request, original) => original.Invoke(request));");
        if (member.HasMode("after"))
            lines.Add($"Context.Libraries.After({key}, (_, _) => {{ }});");
        if (member.HasMode("observe"))
            lines.Add($"Context.Libraries.Observe({key}, (_, _) => {{ }});");
        return string.Join("\n", lines);
    }
}
