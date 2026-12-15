// SPDX-License-Identifier: MIT
namespace Kiln.Host;

internal sealed partial class LibraryImage
{
    // The checker keeps only metadata while resolving a large selection. Reopen
    // just the ordinary contributors a local provider names and compare the exact
    // bytes against the reviewed archive. A folder or a different library has its
    // own loader checks. No mod assembly is loaded in the checker.
    internal static void VerifyRegistryContributors(IEnumerable<ModCandidate> candidates, Func<string, string?> archiveHash)
    {
        var owners = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (candidate.Manifest?.Libraries is not { BindingPin: LibraryManifest.LocalPin } library) continue;
            foreach (var number in library.Numbers.Values)
                if (number.Contributor is { } owner) owners.Add(owner);
        }
        if (owners.Count == 0) return;
        foreach (var candidate in candidates)
        {
            if (candidate.Manifest is not { Libraries: null } manifest || !owners.Contains(manifest.Id)
                || archiveHash(manifest.Id) is not { } digest) continue;
            var package = ModPackage.Read(candidate.Directory);
            if (package.Hash != digest || !manifest.HasCode || !package.Exists(manifest.EntryAssembly))
                throw Bad(manifest, $"registry contributor changed or is missing {manifest.EntryAssembly}. Review the archive again.");
            _ = VerifyEntryCore(manifest, package.ReadBytes(manifest.EntryAssembly), false, contributor: true);
        }
    }
}
