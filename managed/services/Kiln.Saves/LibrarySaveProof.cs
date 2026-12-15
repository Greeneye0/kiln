// SPDX-License-Identifier: MIT
using System.Security.Cryptography;

namespace Kiln;

internal sealed unsafe partial class WorldStore
{
    private bool _libraryNewWorld;
    private Dictionary<string, string>? _libraryOnLoad;

    // Called only by the explicit library-domain recovery step. Never do synchronous
    // verification in a query, world event callback or the writer's serialization path.
    internal bool CanStartLibraryDomain(string scope)
    {
        if (!_libraryNewWorld || _closed || _deferred is not null || _loadedRevision != 0 || Generation != 0 ||
            _stagedGens.Count != 0 || Match != DataMatch.None || FindBundle(scope) is not null ||
            !Guid.TryParse(WorldId, out var world) || world == Guid.Empty || Root is not { } root) return false;
        try
        {
            return Writer.TryExclusive("verifying a new library domain", TimeSpan.Zero, () =>
                !Directory.EnumerateFileSystemEntries(Path.Combine(root, "manifests")).Any()
                && !Directory.EnumerateFileSystemEntries(Path.Combine(root, "blobs")).Any()
                && SavesRuntime.WorldFile is { } file && Absent(file), out var empty) && empty;
        }
        catch (Exception e) when (Unreadable(e)) { return false; }

        static bool Absent(string path)
        {
            try { _ = File.GetAttributes(path); return false; }
            catch (FileNotFoundException) { return true; }
        }
    }

    // Match is published before the writer confirms. Require either the exact loaded
    // blob or this session's last staging, a committed manifest, a complete inventory,
    // identical domain bytes and the matching world file before returning a receipt.
    internal Header? ConfirmLibraryBundle(Bundle bundle)
    {
        if (_closed || _deferred is not null || _stagedGens.Count != 0 || Match != DataMatch.Exact ||
            Generation == 0 || Generation != _loadedRevision || _loadedUnix == 0 || Root is not { } root ||
            !Guid.TryParse(WorldId, out var world) || world == Guid.Empty || SavesRuntime.WorldFile is not { } file ||
            !bundle.Scope.StartsWith(LibraryProvenance.Prefix, StringComparison.Ordinal) || FindBundle(bundle.Scope) != bundle ||
            bundle.Keys.Values.Any(s => s.Json is null || s.Value is not null)) return null;
        var target = new Header(world, Generation, _loadedUnix);
        try
        {
            bool Verify()
            {
                if (ReadHeader(file) != target) return false;
                var loaded = _libraryOnLoad?.GetValueOrDefault(bundle.Scope);
                string? expected = null;
                if (loaded is null && (Writer.WriteFailed(root, Generation)
                    || (expected = Writer.LatestBundles(Session, Generation)) is null)) return false;
                var path = CommittedPath(root, Generation, target.Unix);
                if (!TryLoadManifest(new(path, Generation, target.Unix, false), out var inventory, out _, expected)) return false;
                var original = inventory.Find(row => row.Scope == bundle.Scope).Original;
                return original != null && (loaded == null || Convert.ToHexStringLower(SHA256.HashData(original)) == loaded)
                    && original.AsSpan().SequenceEqual(Serialize(bundle, null)) && ReadHeader(file) == target;
            }
            return Writer.TryExclusive("checking a library save", TimeSpan.Zero, Verify, out var exact) && exact ? target : null;
        }
        catch (Exception e) when (Unreadable(e)) { return null; }
    }
}
