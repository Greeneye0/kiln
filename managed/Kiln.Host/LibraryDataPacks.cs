// SPDX-License-Identifier: MIT
namespace Kiln.Host;

// A cold number can come from a required JSON-only pack. Do not let a declaration
// inside the importing mod vouch for a different source. Only carry the identity
// and raw schema digest across staging, never a ZipArchive, mod instance or DLL.
internal sealed record LibraryDataPack(string Id, string Directory, string Archive, string Schema)
{
    internal bool Matches(ModCandidate candidate) =>
        candidate.Id == Id && candidate.Directory == Directory && candidate.Package?.Hash == Archive;

    internal bool Matches(LoadedMod loaded) => loaded.Instance is DataOnlyMod && loaded.Id == Id &&
        loaded.Directory == Directory && loaded.PackageHash == Archive;

    // Capture each selected registry once before the content stage. If this source
    // is missing, incompatible or ambiguous, the requesting operation stays closed.
    // A failed claim cannot change another mod's own position or eligibility.
    internal static Dictionary<string, LibraryDataPack>? Capture(IReadOnlyList<ModCandidate> order)
    {
        Dictionary<string, List<KeyValuePair<string, LibraryNumber>>>? requests = null;
        foreach (var provider in order)
        {
            if (provider.Manifest?.Libraries is not { Numbers.Count: > 0 } library) continue;
            foreach (var pair in library.Numbers)
            {
                if (pair.Value.DataPack is not { } id) continue;
                requests ??= new(StringComparer.Ordinal);
                if (!requests.TryGetValue(id, out var rows)) requests.Add(id, rows = []);
                rows.Add(pair);
            }
        }
        if (requests is null) return null;

        var result = new Dictionary<string, LibraryDataPack>(StringComparer.Ordinal);
        foreach (var source in order)
        {
            if (!requests.TryGetValue(source.Id, out var rows) || source.Package is not { } package ||
                source.Manifest is not { HasCode: false, Side: ManifestSide.Server, Clients: ManifestClients.None,
                    Boot: ManifestBoot.None, Libraries: null } manifest || GateGeneration.Of(manifest) != 1) continue;

            // Narrow first surface. A cold declaration and manifest only. Additional
            // contributors and live edits use the separate edit proof.
            var extra = package.Names.Where(file => file != Manifest.FileName).Take(2).ToArray();
            if (extra is not [var file] || !rows.Exists(p => FileFor(p.Value, source.Id) == file)) continue;
            try
            {
                using var doc = LibraryImage.Descriptor(package.Open(file), why => new InvalidDataException(why), out var digest);
                var pack = new LibraryDataPack(source.Id, source.Directory, package.Hash, digest);
                foreach (var (query, number) in rows)
                    if (FileFor(number, source.Id) == file && number.DeclaredBy(source.Id, doc.RootElement))
                        result.Add(query, pack);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or InvalidOperationException)
            {
                // The package reader and library diagnostics own the refusal. Never
                // substitute the declared default or an importer's copy of the file.
            }
        }
        return result;
    }

    private static string FileFor(LibraryNumber spec, string owner) => "registries/" + spec.Registry[(owner.Length + 1)..] + ".json";
}
