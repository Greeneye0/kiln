// SPDX-License-Identifier: MIT
// Reads one value of every local world's Kiln data without opening a world. A world hosted in the game client opens its
// own data only after the game has read the save, too late for what has to be there before that (Kiln.Content's stand-ins
// for items of missing mods). Read only: nothing is staged, repaired or removed, and a world that cannot be read costs a
// warning, never more.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal static class WorldRecords
{
    /// <summary>A value as one manifest of one world has it.</summary>
    /// <param name="World">The world's folder name (its GUID).</param>
    internal readonly record struct Found(string World, string Json);

    /// <summary>How many manifests of a world are tried before its value counts as unreadable.</summary>
    private const int Tries = 6;

    /// <summary>The folder with every world's Kiln data; null: there is none.</summary>
    internal static string? Folder() => SavesNative.GetPath(SavesNative.PathData) is { } root && Directory.Exists(root) ? root : null;

    /// <summary>The value of <paramref name="key"/> in <paramref name="scope"/> of every world in <see cref="Folder"/>, on any thread. A world
    /// gives up to two: of its most recently written manifest and of its highest revision (they differ after a
    /// rollback), so a reader that unites them misses nothing either of the two knows.</summary>
    /// <param name="warn">One line per world that cannot be read.</param>
    internal static List<Found> Read(string root, string scope, string key, Action<string> warn)
    {
        var found = new List<Found>();
        List<string> worlds;
        try
        {
            worlds = Directory.EnumerateDirectories(root).Where(d => Guid.TryParse(Path.GetFileName(d), out _)).Order(StringComparer.Ordinal).ToList();
        }
        catch (Exception e) when (WorldStore.Unreadable(e))
        {
            warn($"the worlds folder cannot be listed: {e.Message}");
            return found;
        }
        foreach (var dir in worlds)
        {
            var world = Path.GetFileName(dir);
            try
            {
                ReadWorld(dir, world, scope, key, found, warn);
            }
            catch (Exception e) when (WorldStore.Unreadable(e))
            {
                warn($"world {world}: its Kiln data cannot be read: {e.Message}");
            }
        }
        return found;
    }

    private static void ReadWorld(string dir, string world, string scope, string key, List<Found> found, Action<string> warn)
    {
        var manifests = Path.Combine(dir, "manifests");
        if (!Directory.Exists(manifests)) return;
        // Displaced stagings are kept for inspection, not read.
        var all = WorldStore.ListManifestFiles(manifests, selecting: true).Where(m => !m.Name.Displaced).ToList();
        if (all.Count == 0) return;
        var newest = all.OrderByDescending(m => m.Written).ThenByDescending(m => m.Name.Revision);
        var highest = all.OrderByDescending(m => m.Name.Revision).ThenByDescending(m => m.Written);
        var read = new HashSet<string>(StringComparer.Ordinal);  // the value's blobs taken already
        var failed = "";
        foreach (var order in new[] { newest, highest })
        {
            foreach (var (name, _, _) in order.Take(Tries))
            {
                try
                {
                    var man = WorldStore.ReadManifest(Bytes(name.Path), name, world);
                    if (man["bundles"]![scope] is not { } entry) break;  // this world never had the bundle
                    var sha = WorldStore.BlobHash(scope, entry);
                    if (read.Contains(sha)) break;
                    var doc = WorldStore.ReadBlob(scope, entry, Bytes(WorldStore.BlobPath(dir, sha)));
                    read.Add(sha);
                    if (doc["keys"]?[key] is JsonObject value) found.Add(new Found(world, value.ToJsonString()));
                    break;
                }
                catch (Exception e) when (WorldStore.Unreadable(e))
                {
                    failed = e.Message;  // an older manifest of this world may do
                }
            }
        }
        if (read.Count == 0 && failed.Length > 0) warn($"world {world}: its Kiln data cannot be read: {failed}");
    }

    /// <summary>A file's bytes, with everything shared: whoever renames, replaces or deletes it meanwhile (a save, the launcher)
    /// is not in its way. What was read half is caught by the checks of the store's own readers.</summary>
    private static byte[] Bytes(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }
}
