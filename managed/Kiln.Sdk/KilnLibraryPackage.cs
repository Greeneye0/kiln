// SPDX-License-Identifier: MIT
using System.Text.Json;
using Kiln.Host;
using Microsoft.Build.Framework;

namespace Kiln.Sdk;

/// <summary>Verify the exact inventory that goes to ZipDirectory. No reference to the provider's output.</summary>
public sealed class KilnLibraryPackage : Microsoft.Build.Utilities.Task
{
    [Required] public string Root { get; set; } = "";
    [Required] public string Source { get; set; } = "";

    public override bool Execute()
    {
        try
        {
            var staged = File.ReadAllText(Path.Combine(Root, Manifest.FileName));
            var source = File.ReadAllText(Source);
            var manifest = Manifest.Parse(staged);
            var original = Manifest.Parse(source);
            // Compare the entire section, including private sources and peer requirements that
            // intentionally never appear in an exported reference. Read each file only once.
            var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            using var finalJson = JsonDocument.Parse(staged, options);
            using var originalJson = JsonDocument.Parse(source, options);
            if (manifest.Libraries is null || original.Libraries is null || manifest.Id != original.Id ||
                manifest.Version != original.Version || manifest.ApiVersion != original.ApiVersion ||
                manifest.Gate != original.Gate ||
                manifest.Side != original.Side || manifest.Clients != original.Clients ||
                manifest.EntryAssembly != original.EntryAssembly || manifest.EntryType != original.EntryType ||
                !manifest.Dependencies.Select(d => (d.Id, d.RangeText, d.Optional))
                    .SequenceEqual(original.Dependencies.Select(d => (d.Id, d.RangeText, d.Optional))) ||
                !JsonElement.DeepEquals(finalJson.RootElement.GetProperty("libraries"), originalJson.RootElement.GetProperty("libraries")))
                throw new InvalidDataException("The final library declarations have changed since compilation. Rebuild before packing.");
            LibraryImage.FromDirectory(manifest, Root);
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.LogError(null, "KILN042", null, Source, 0, 0, 0, 0, $"library package: {e.Message}");
            return false;
        }
    }
}
