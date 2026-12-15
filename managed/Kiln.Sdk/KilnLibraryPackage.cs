// SPDX-License-Identifier: MIT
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
            var manifest = Manifest.Read(Root);
            var original = Manifest.Parse(File.ReadAllText(Source));
            if (manifest.Libraries is null || original.Libraries is null || manifest.Id != original.Id ||
                manifest.Version != original.Version || manifest.Gate != original.Gate ||
                !manifest.Dependencies.Select(d => (d.Id, d.RangeText, d.Optional))
                    .SequenceEqual(original.Dependencies.Select(d => (d.Id, d.RangeText, d.Optional))) ||
                manifest.Libraries.Members.Count() != original.Libraries.Members.Count() ||
                !manifest.Libraries.Observations.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .SequenceEqual(original.Libraries.Observations.OrderBy(p => p.Key, StringComparer.Ordinal)) ||
                !manifest.Libraries.Numbers.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .SequenceEqual(original.Libraries.Numbers.OrderBy(p => p.Key, StringComparer.Ordinal)) ||
                !manifest.Libraries.Members.Zip(original.Libraries.Members)
                    .All(p => System.Text.Json.JsonElement.DeepEquals(p.First.Definition, p.Second.Definition)))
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
