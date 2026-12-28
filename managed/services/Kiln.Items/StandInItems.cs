// SPDX-License-Identifier: MIT
using System.Collections.Immutable;

namespace Kiln;

/// <summary>Items with a stand-in ("[Missing: mod:item]") or refused by this world and still waiting for one.
/// Kiln.Content reports them as they are made and when its definitions change. Kiln.Visuals checks before drawing
/// a character. Readers take no lock. Adding many items at world load shares the unchanged branches of the set.</summary>
internal static class StandInItems
{
    private static readonly Lock Gate = new();
    private static volatile ImmutableHashSet<uint> _ids = [];
    private static int _version;

    /// <summary>Whether the item should be left out of a look.</summary>
    internal static bool Has(uint item) => _ids is { Count: > 0 } ids && ids.Contains(item);

    /// <summary>Changes whenever the set does.</summary>
    internal static int Version => Volatile.Read(ref _version);

    /// <summary>One more, the moment it is made.</summary>
    internal static void Add(uint item)
    {
        lock (Gate)
            if (item != 0 && !_ids.Contains(item)) Take(_ids.Add(item));
    }

    /// <summary>The version after taking this list, or null if another writer got there during the read.</summary>
    internal static int? Set(HashSet<uint> items, int? expected = null)
    {
        lock (Gate)
        {
            if (expected.HasValue && expected.Value != _version) return null;
            if (_ids.Count != items.Count || !items.SetEquals(_ids)) Take(items.ToImmutableHashSet());
            return _version;
        }
    }

    private static void Take(ImmutableHashSet<uint> items)
    {
        _ids = items;
        Interlocked.Increment(ref _version);
    }
}
