// SPDX-License-Identifier: MIT
// KilnPack: the packed assets.json of a mod that leaves its cooked files out names one blob per model again,
// unless the package already requires a Kiln release that shares meshes (0.2.0-dev.33.28 or newer, or 1.0).
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln.Host;
using Microsoft.Build.Framework;

namespace Kiln.Sdk;

/// <summary>
/// Since 0.2.0-dev.33.28 a cook names one .blob file for the looks of one mesh in assets.json. A package that ships assets/cooked keeps
/// that: every release reads a model's blob by the file its entry names. A package without the cooked files is cooked on each player's
/// machine, and a cook from before 0.2.0-dev.33.28 writes a blob per model: it would rewrite a shared manifest, and the player's mod would
/// differ from the server's. So when kiln.mod.json still admits a Kiln older than 0.2.0-dev.33.28, a model that names another model's blob,
/// which the package does not hold, is given its own again. When kiln.mod.json requires Kiln 0.2.0-dev.33.28 or newer (through
/// dependencies.kiln or an apiVersion above 0.2.73, including 1.0), the shared manifest stays as cooked so players keep one copy of the mesh.
/// </summary>
public sealed class KilnCookMeshes : Microsoft.Build.Utilities.Task
{
    private static readonly SemVersion FirstKilnWithSharedMeshes = SemVersion.Parse("0.2.0-dev.33.28");
    private static readonly SemVersion LastApiWithoutSharedMeshes = SemVersion.Parse("0.2.73");

    /// <summary>The folder KilnPack staged the package's files in.</summary>
    [Required] public string Root { get; set; } = "";

    /// <inheritdoc/>
    public override bool Execute()
    {
        var file = Path.Combine(Root, "assets", "assets.json");
        if (!File.Exists(file)) return true;
        if (RequiresSharedMeshesKiln()) return true;
        try { NameOwnBlobs(file); }
        catch (Exception e) when (e is JsonException or ArgumentException) { }  // no JSON, or a key twice: packed as it is; the cook and kiln lint say so
        return true;
    }

    private bool RequiresSharedMeshesKiln()
    {
        var manifestFile = Path.Combine(Root, Manifest.FileName);
        if (!File.Exists(manifestFile)) return false;
        Manifest manifest;
        try { manifest = Manifest.Parse(File.ReadAllText(manifestFile)); }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or JsonException or ArgumentException or IOException) { return false; }
        if (manifest.ApiRange.StartsAbove(LastApiWithoutSharedMeshes)) return true;
        return manifest.Dependencies.Any(d => d is { Id: Manifest.KilnId, Optional: false } && !d.Range.AdmitsKilnBefore(FirstKilnWithSharedMeshes));
    }

    private void NameOwnBlobs(string file)
    {
        var document = JsonNode.Parse(File.ReadAllText(file));
        if ((document as JsonObject)?["entries"] is not JsonArray entries) return;

        static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : "";
        // a cooked model's resource entry, the blob it names and the blob a cook of its own would name
        var models = new List<(JsonObject Entry, JsonObject Patch, string Blob, string Own)>();
        foreach (var entry in entries.OfType<JsonObject>())
        {
            var bin = Text(entry["file"]);
            if (Text(entry["kind"]) == "resource" && Text(entry["type"]) == "keen::RenderModel" && bin.StartsWith("cooked/", StringComparison.Ordinal)
                && bin.EndsWith(".bin", StringComparison.Ordinal) && entry["patch"] is JsonArray { Count: 1 } patches && patches[0] is JsonObject patch)
                models.Add((entry, patch, Text(patch["blob"]), bin[..^4] + ".blob"));
        }
        var owned = models.Select(m => m.Own).ToHashSet(StringComparer.Ordinal);
        var changed = false;
        foreach (var (entry, patch, blob, own) in models)
        {
            if (blob == own || !owned.Contains(blob) || File.Exists(Path.Combine(Root, "assets", blob))) continue;
            patch["blob"] = own;
            if (!entries.OfType<JsonObject>().Any(e => Text(e["kind"]) == "blob" && Text(e["file"]) == own))
                entries.Insert(entries.IndexOf(entry), new JsonObject { ["kind"] = "blob", ["file"] = own });
            changed = true;
        }
        if (!changed) return;
        File.SetAttributes(file, FileAttributes.Normal);  // the staged copy of a read-only file is read-only
        File.WriteAllText(file, document!.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
    }
}
