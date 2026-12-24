// SPDX-License-Identifier: MIT
// The game is about to read a saved world: the native LOADING event, which kiln.saves raises from the game's load step
// before the game makes its first placed thing. Kiln's services that must add something to the world for it (Kiln.Content's
// stand-ins) hear it on the tick thread, inside the load step where that runs there, and read that save's records from its
// files. The world's store is not opened, loaded or closed for it: a second open with another revision would detach every
// record mods hold.
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>A saved world the game is about to read, and what Kiln wrote with it.</summary>
internal sealed class LoadingSave(string world, uint revision, uint unix)
{
    /// <summary>The world's id, as <see cref="WorldStore.WorldId"/> names it.</summary>
    public string World => world;
    public uint Revision => revision;

    /// <summary>The bundles of <paramref name="scopes"/> from this save's own files (never an older save's), each with its
    /// keys under "keys"; a scope it has no bundle for is left out. Null when there is nothing to read: no file of this save
    /// yet, or one that is missing, cut short or unreadable (kiln.log says so then).</summary>
    public IReadOnlyDictionary<string, JsonObject>? Peek(params string[] scopes)
    {
        if (SavesNative.GetPath(SavesNative.PathData) is not { } root) return null;
        var found = WorldStore.Peek(Path.Combine(root, world), world, revision, unix, scopes, out var problem);
        if (problem != null)
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: Kiln's records of world {world} revision {revision} cannot be read before the game " +
                                            $"loads it ({problem}): nothing is prepared for things of mods that are missing");
        return found;
    }
}

internal static unsafe partial class SavesRuntime
{
    /// <summary>Kiln's own services only, on the tick thread, with no mod context: the game is about to read this save's
    /// placed things. A handler must be quick: the game's load step waits for it.</summary>
    internal static event Action<LoadingSave>? Loading;

    /// <summary>The save whose <see cref="Loading"/> was raised and that the game has not read yet; null: none. A dedicated server
    /// knows its save in its first steps, before the registries are ready, and reads the placed things some 250 steps in, on
    /// the tick thread, in the call that ends in LOADED: until then what was too early for the event can still be made.</summary>
    internal static LoadingSave? Reading { get; private set; }

    private static (ulong Seq, LoadingSave Save)? _loading;

    private static void QueueLoading(in SavesNative.Event ev, string? world)
    {
        if (world == null) return;
        _loading = (ev.Seq, new LoadingSave(world, ev.Revision, ev.WorldUnix));
        HandleLoading();
    }

    /// <summary>The pump inside the game's load step: the events and the load's handlers only, none of the store's ticks.</summary>
    private static void PumpLoading()
    {
        DrainEvents();
        HandleLoading();
    }

    /// <summary>A game client hosting its own world (or a lab's hosted close without the native status).</summary>
    private static bool Hosted => _labHosted || (SavesNative.ReadStatus() is { } s && (s.Features & SavesNative.ClientHosted) != 0);

    private static void HandleLoading()
    {
        if (_loading is not { } load) return;
        // A hosted game's previous world is still open: its last files are written by its close, so this save's records may
        // not be whole on disk yet. The next pump tries again, while the load still waits.
        if (Hosted && Store.WorldId != null) return;
        _loading = null;
        if (!SavesLoadingNative.Begin(load.Seq)) return;  // the game read on (kiln.saves said so): nothing may be added now
        Reading = load.Save;
        try
        {
            foreach (var handler in Loading?.GetInvocationList() ?? [])
            {
                try
                {
                    ((Action<LoadingSave>)handler)(load.Save);
                }
                catch (Exception e)
                {
                    Log(LogLevel.Error, $"Kiln.Saves: preparing world {load.Save.World} revision {load.Save.Revision} failed: {e}");
                }
            }
        }
        finally
        {
            SavesLoadingNative.Done(load.Seq);
        }
    }
}

internal sealed partial class WorldStore
{
    /// <summary>Reads the bundles of <paramref name="scopes"/> that <paramref name="revision"/>'s own manifests hold (as a
    /// load selects them, never an older revision), without touching any store: no open, no load, no lock, nothing written
    /// or removed. A manifest is written whole and renamed into place and blobs are named by their hash, so a reader needs
    /// no lock. The first manifest whose asked-for blobs are whole wins; null when there is none: <paramref name="problem"/>
    /// says why when the save has one. Files another program holds are tried again for a moment (the game's load waits).</summary>
    internal static Dictionary<string, JsonObject>? Peek(string root, string world, uint revision, uint unix, IReadOnlyCollection<string> scopes, out string? problem)
    {
        for (var tries = 1; ; tries++)
        {
            if (PeekOnce(root, world, revision, unix, scopes, out var failed) is { } found)
            {
                problem = null;
                return found;
            }
            problem = failed?.Message;
            if (tries == 4 || failed is not (IOException or UnauthorizedAccessException) || failed is FileNotFoundException or DirectoryNotFoundException) return null;
            Thread.Sleep(100);
        }
    }

    private static Dictionary<string, JsonObject>? PeekOnce(string root, string world, uint revision, uint unix, IReadOnlyCollection<string> scopes, out Exception? failed)
    {
        failed = null;
        try
        {
            Io("list");
            foreach (var (file, _) in Candidates(ListManifests(Path.Combine(root, "manifests")), revision, unix))
            {
                try
                {
                    Io("read");
                    var manifest = ReadManifest(File.ReadAllBytes(file.Path), file, world);
                    var found = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                    foreach (var (scope, entry) in manifest["bundles"]!.AsObject())
                    {
                        if (!scopes.Contains(scope)) continue;
                        Io("read");
                        found[scope] = ReadBlob(scope, entry, File.ReadAllBytes(BlobPath(root, BlobHash(scope, entry))));
                    }
                    return found;
                }
                catch (Exception e) when (Unreadable(e))
                {
                    failed = e;  // a staging of the same revision may be whole
                }
            }
        }
        catch (DirectoryNotFoundException)
        {
            // no folder yet: nothing was ever written for this world
        }
        catch (Exception e) when (Unreadable(e))
        {
            failed = e;
        }
        return null;
    }
}
