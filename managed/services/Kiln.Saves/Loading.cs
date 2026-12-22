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
    /// yet, or one that is missing, cut short or unreadable.</summary>
    public IReadOnlyDictionary<string, JsonObject>? Peek(params string[] scopes) =>
        SavesNative.GetPath(SavesNative.PathData) is { } root ? WorldStore.Peek(Path.Combine(root, world), world, revision, unix, scopes) : null;
}

internal static unsafe partial class SavesRuntime
{
    /// <summary>Kiln's own services only, on the tick thread, with no mod context: the game is about to read this save's
    /// placed things. A handler must be quick: the game's load step waits for it.</summary>
    internal static event Action<LoadingSave>? Loading;

    private static (ulong Seq, LoadingSave Save)? _loading;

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
