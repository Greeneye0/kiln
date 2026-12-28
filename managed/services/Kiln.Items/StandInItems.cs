// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>The stand-ins ("[Missing: mod:item]") that hold the ids of items whose mod is gone, or whose item this world did not
/// take. They are real records in the game's registry, so a lookup finds them; what they look like is only the game's item their
/// definition was made from. Kiln.Content fills this (as it makes one, and as its list of definitions changes), Kiln.Visuals asks it
/// before it draws an item on a character. Any thread; reading takes no lock. Internal: no public API.</summary>
internal static class StandInItems
{
    private static readonly Lock Gate = new();
    private static volatile HashSet<uint> _ids = [];  // never changed once it is here
    private static int _version;

    /// <summary>Whether <paramref name="item"/> is a stand-in now.</summary>
    internal static bool Has(uint item) => _ids is { Count: > 0 } ids && ids.Contains(item);

    /// <summary>Changes whenever the set does.</summary>
    internal static int Version => Volatile.Read(ref _version);

    /// <summary>One more, the moment it is made.</summary>
    internal static void Add(uint item)
    {
        lock (Gate)
            if (!_ids.Contains(item)) Take([.. _ids, item]);
    }

    /// <summary>All there are now.</summary>
    internal static void Set(HashSet<uint> items)
    {
        lock (Gate)
            if (!_ids.SetEquals(items)) Take(items);
    }

    private static void Take(HashSet<uint> items)
    {
        _ids = items;
        Interlocked.Increment(ref _version);
    }
}
