// SPDX-License-Identifier: MIT
// kiln.content's new items one by one (since 1.0), for ContentNames: an ask for an item's name, on any thread and in a draw
// callback, compares the item's version in kiln.content (item_definition_version) with the one Kiln has here and copies the item's
// definition only when it changed (item_definitions). Both answer from a table of kiln.content's own (native/services/content/
// definition_rows.h): no ask waits for a world's build, a data pack or the listing, and none reads the other items. So an item
// answers by its definition at the first ask however it was added (NewContent.Define, a registry add, a data pack, content
// sync), and by its new one at the next ask after a change. An older kiln.content without the two: ContentNames' listing.
using System.Collections.Concurrent;
using System.Text.Json;

namespace Kiln;

internal static unsafe class ItemDefinitions
{
    // Def null: taken out as of Version. An older answer never replaces a newer one (Merge).
    private sealed record Row(ContentNames.Def? Def, ulong Version);

    private static readonly object Gate = new();  // writers only; no native call is made under it
    private static readonly ConcurrentDictionary<uint, Row> Items = new();
    private static readonly ConcurrentDictionary<string, uint> ByRegistryId = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<uint, long> Retry = new();  // item id (0: all of them) -> when a failed copy is tried again
    private static ulong _seen;  // every change up to this version was merged

    /// <summary>How long after a copy that failed the next one is made; what is known answers meanwhile.</summary>
    internal const long RetryMs = 2000;

    /// <summary>Whether this kiln.content answers item by item.</summary>
    internal static bool On => ContentNames.ListingOverride is null && ContentNative.HasItemDefinitions(Content.T);

    /// <summary>The definition of the new item with this id as it is now, or null: a game item, an unknown id, an item taken
    /// out. Any thread; never waits.</summary>
    internal static ContentNames.Def? Find(uint id)
    {
        ulong version;
        if (id == 0 || Content.T->ItemDefinitionVersion(id, &version) != ContentNative.Ok) return null;
        if (Items.TryGetValue(id, out var have) && have.Version >= version) return have.Def;
        if (Copy(id, 0) == ContentNative.NotFound) return null;  // taken out meanwhile
        return Items.TryGetValue(id, out have) ? have.Def : null;
    }

    /// <summary>The item a registry add made under this Kiln id, or null. Any thread; never waits. A miss copies what changed
    /// since the last one that looked, and nothing when nothing changed.</summary>
    internal static uint? ItemOf(string kilnId)
    {
        if (Known(kilnId) is { } known) return known;
        ulong version;
        if (Content.T->ItemDefinitionVersion(0, &version) != ContentNative.Ok || version <= Volatile.Read(ref _seen)) return null;
        Copy(0, Volatile.Read(ref _seen));
        return Known(kilnId);
    }

    /// <summary>The newest version whose changes are here (since 1.0, ItemMatcher's cache): copies what changed since the last ask, and
    /// stays where it is when that copy failed. Any thread; never waits.</summary>
    internal static ulong Changes()
    {
        ulong version;
        var seen = Volatile.Read(ref _seen);
        if (Content.T->ItemDefinitionVersion(0, &version) != ContentNative.Ok || version <= seen) return seen;
        Copy(0, seen);
        return Volatile.Read(ref _seen);
    }

    /// <summary>Every new item's definition as of <see cref="Changes"/>.</summary>
    internal static IEnumerable<ContentNames.Def> All()
    {
        Changes();
        return Items.Values.Select(static r => r.Def).OfType<ContentNames.Def>();
    }

    // The id may have gone to another item, or its item may be gone, since it was noted: the item itself says
    private static uint? Known(string kilnId) =>
        ByRegistryId.TryGetValue(kilnId, out var id) && Find(id)?.RegistryId == kilnId ? id : null;

    private static int Copy(uint id, ulong since)
    {
        if (Retry.TryGetValue(id, out var at) && ContentNames.Clock() < at) return ContentNative.Unavailable;
        string why;
        try
        {
            ulong version = 0;
            var json = NativeText.Read((b, cap, len) =>
            {
                ulong v = 0;
                var rc = Content.T->ItemDefinitions(id, since, b, cap, len, &v);
                version = v;
                return rc;
            }, out var rc);
            if (rc == ContentNative.NotFound) return rc;
            if (rc == ContentNative.Ok)
            {
                Merge(json);
                if (id == 0)
                    lock (Gate)
                        if (version > _seen) Volatile.Write(ref _seen, version);
                Retry.TryRemove(id, out _);
                return rc;
            }
            why = ContentNative.Message(rc);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            why = e.Message;
        }
        Retry[id] = ContentNames.Clock() + RetryMs;
        Backend.Current.Log(0, LogLevel.Debug, $"Kiln.Content: new items' names and icons: {(id == 0 ? "the changed definitions" : $"item 0x{id:x8}")} could not be read: {why}");
        return ContentNative.Internal;
    }

    private static void Merge(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var rows = new List<(uint Id, Row Row)>();
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            var version = e.GetProperty("version").GetUInt64();
            if (e.TryGetProperty("gone", out _)) rows.Add((ContentNames.Hex(e.GetProperty("id").GetString()) ?? 0, new Row(null, version)));
            else if (ContentNames.ParseItem(e) is { } d) rows.Add((d.Id, new Row(d, version)));
        }
        lock (Gate)
            foreach (var (id, row) in rows)
            {
                if (Items.TryGetValue(id, out var have) && have.Version >= row.Version) continue;
                Items[id] = row;
                if (have?.Def?.RegistryId is { } was && was != row.Def?.RegistryId && ByRegistryId.TryGetValue(was, out var its) && its == id)
                    ByRegistryId.TryRemove(was, out _);
                if (row.Def?.RegistryId is { } now) ByRegistryId[now] = id;
            }
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Items.Clear();
            ByRegistryId.Clear();
            Retry.Clear();
            _seen = 0;
        }
    }
}
