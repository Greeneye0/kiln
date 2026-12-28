// SPDX-License-Identifier: MIT
// The places, parts and hidden regions of the loaded mods (0.2.0-dev.33.34). Kiln.Blocks registers
// them when a mod's blocks commit and forgets a mod's when it reloads; BodyPlaces and BodyRegions read them,
// AppearanceRuntime draws from them, and native kiln.visuals gets the parts through BodyPartNative.SetDefs after each change.
// A part in a place is NOT in CharacterCatalog: BodyPartInfo has a slot of the game's, so its pickers would offer it there.
using System.Text;

namespace Kiln;

/// <summary>A place a mod makes (BodyPlaceBlock). <paramref name="Key"/> is its full name, mod:name.</summary>
internal sealed record ModPlace(string Mod, string Block, string Key, string Name, string? Description, LookUnlock Unlock);

/// <summary>A part that goes in a place. <paramref name="Def"/> is what native draws from, without its regions: those are
/// looked up by name (<paramref name="Regions"/>) each time the list is handed over.</summary>
internal sealed record ModPlacedPart(string Mod, string Block, uint Item, string Place, string Name, PlacedPartDef Def,
    IReadOnlyList<string> Regions);

/// <summary>A region of the body (BodyRegionBlock). Equal regions of two mods have one <paramref name="Shape"/>.</summary>
internal sealed record ModRegion(string Mod, string Block, string Key, string Name, BodyPartSlot Of, Guid Shape);

internal static class BodyPlaceCatalog
{
    private static readonly object Gate = new();
    private static readonly List<ModPlace> PlaceList = [];
    private static readonly List<ModPlacedPart> PartList = [];
    private static readonly List<ModRegion> RegionList = [];
    /// <summary>The regions a part in one of the game's 15 slots hides, by its item: native only knows the placed parts'.</summary>
    private static readonly Dictionary<uint, (string Mod, string Block, string[] Regions)> SlotRegions = new();
    private static int _version;
    /// <summary>What the log named already: the crowds of <see cref="CrowdOf"/>, and parts native can't hold.</summary>
    private static readonly HashSet<string> CrowdsTold = new(StringComparer.Ordinal);

    /// <summary>The engine raises at most this many blend shapes on one model, its own (Female, Hood, Tight ...) among them.</summary>
    internal const int MaxHiddenPerSlot = 4;

    /// <summary>The models native holds for one part (body_places_core.h).</summary>
    internal const int MaxModels = 256;

    /// <summary>Where the parts go after a change (native; tests capture it).</summary>
    internal static Action<IReadOnlyList<PlacedPartDef>> Publish = BodyPartNative.SetDefs;

    /// <summary>Changes with every registration and removal.</summary>
    internal static int Version => Volatile.Read(ref _version);

    /// <summary>A place's or a bone set's number: FNV-1a 32 of the full name's UTF-8 bytes.</summary>
    internal static uint NumberOf(string key)
    {
        var h = 0x811c9dc5u;
        foreach (var b in Encoding.UTF8.GetBytes(key)) h = (h ^ b) * 0x01000193u;
        return h;
    }

    /// <summary>The other registered name that has <paramref name="key"/>'s number, or null.</summary>
    internal static string? ClashOf(string key)
    {
        var n = NumberOf(key);
        lock (Gate)
        {
            foreach (var p in PlaceList)
                if (p.Key != key && NumberOf(p.Key) == n) return p.Key;
            return null;
        }
    }

    /// <summary>Registers (or replaces) a place. Another name with the same number: false, and that name.</summary>
    internal static bool TryRegister(ModPlace place, out string? clash)
    {
        clash = null;
        bool parts;
        lock (Gate)
        {
            var n = NumberOf(place.Key);
            foreach (var p in PlaceList)
                if (p.Key != place.Key && NumberOf(p.Key) == n)
                {
                    clash = p.Key;
                    return false;
                }
            var at = PlaceList.FindIndex(p => p.Key == place.Key);
            if (at >= 0) PlaceList[at] = place;
            else PlaceList.Add(place);
            parts = PartList.Count > 0;
            Interlocked.Increment(ref _version);
        }
        if (parts) PublishDefs();   // a part may name this place by its block name (ResolvePlace)
        return true;
    }

    /// <summary>The full name of the place <paramref name="written"/> means: itself, or the place whose block is called so
    /// and keeps an older name (Was). A place no loaded mod makes stays as written.</summary>
    internal static string ResolvePlace(string written)
    {
        lock (Gate) return ResolvePlaceLocked(written);
    }

    private static string ResolvePlaceLocked(string written)
    {
        if (PlaceList.Any(p => p.Key == written)) return written;
        return PlaceList.FirstOrDefault(p => $"{p.Mod}:{p.Block}" == written)?.Key ?? written;
    }

    internal static void Register(ModPlacedPart part)
    {
        lock (Gate)
        {
            var at = PartList.FindIndex(p => p.Item == part.Item);
            if (at >= 0) PartList[at] = part;
            else PartList.Add(part);
            Interlocked.Increment(ref _version);
        }
        PublishDefs();
    }

    internal static void Register(ModRegion region)
    {
        lock (Gate)
        {
            var at = RegionList.FindIndex(r => r.Key == region.Key);
            if (at >= 0) RegionList[at] = region;
            else RegionList.Add(region);
            Interlocked.Increment(ref _version);
        }
        PublishDefs();   // a part that names it was waiting for its shape
    }

    internal static void RegisterSlotRegions(string mod, string block, uint item, IReadOnlyList<string> regions)
    {
        lock (Gate)
        {
            if (regions.Count == 0) SlotRegions.Remove(item);
            else SlotRegions[item] = (mod, block, [.. regions]);
            Interlocked.Increment(ref _version);
        }
    }

    /// <summary>Forgets a mod's content (it reloads, or is gone). Saved looks keep naming it; it isn't drawn meanwhile.</summary>
    internal static void Forget(string mod)
    {
        bool defs;
        lock (Gate)
        {
            var n = PlaceList.RemoveAll(p => p.Mod == mod);
            var d = PartList.RemoveAll(p => p.Mod == mod) + RegionList.RemoveAll(r => r.Mod == mod);
            foreach (var item in SlotRegions.Where(kv => kv.Value.Mod == mod).Select(kv => kv.Key).ToList())
            {
                SlotRegions.Remove(item);
                n++;
            }
            defs = d > 0;
            if (n + d > 0) Interlocked.Increment(ref _version);
        }
        if (defs) PublishDefs();
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            PlaceList.Clear();
            PartList.Clear();
            RegionList.Clear();
            SlotRegions.Clear();
            CrowdsTold.Clear();
            Interlocked.Increment(ref _version);
        }
    }

    private static void PublishDefs()
    {
        PlacedPartDef[] defs;
        List<string>? left = null;
        lock (Gate)
        {
            var list = new List<PlacedPartDef>(PartList.Count);
            foreach (var p in PartList)
            {
                var def = p.Def with { Place = NumberOf(ResolvePlaceLocked(p.Place)), Regions = ShapesLocked(p.Regions) };
                // native refuses the whole list for one part it can't hold: that part stays out, by name
                var why = def.Models.Count > MaxModels ? $"{def.Models.Count} models, the most is {MaxModels}"
                    : def.Regions.Count > BodyPartNative.MaxList ? $"hides {def.Regions.Count} regions, the most is {BodyPartNative.MaxList}"
                    : null;
                if (why is null) list.Add(def);
                else if (CrowdsTold.Add($"part {p.Mod}:{p.Block}")) (left ??= []).Add($"{p.Mod}:{p.Block} ({why})");
            }
            defs = [.. list];
        }
        if (left is not null)
            Backend.Current.Log(0, LogLevel.Warn, $"looks: parts in places that can't be drawn: {string.Join(", ", left)}");
        try { Publish(defs); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"looks: the parts in mods' places can't be drawn ({e.Message})");
        }
    }

    // by its full name, or by its block name where the block keeps an older one (Was), as ResolvePlace
    private static ModRegion? RegionLocked(string written) =>
        RegionList.FirstOrDefault(r => r.Key == written) ?? RegionList.FirstOrDefault(r => $"{r.Mod}:{r.Block}" == written);

    private static Guid[] ShapesLocked(IReadOnlyList<string> regions)
    {
        var list = new List<Guid>(regions.Count);
        foreach (var name in regions)
            if (RegionLocked(name) is { } r && !list.Contains(r.Shape)) list.Add(r.Shape);
        return [.. list];
    }

    // ---- reading ----

    internal static ModPlace? Place(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        lock (Gate) return PlaceList.FirstOrDefault(p => p.Key == key);
    }

    internal static ModPlace? PlaceByNumber(uint number)
    {
        lock (Gate) return PlaceList.FirstOrDefault(p => NumberOf(p.Key) == number);
    }

    /// <summary>A place by its full name, or by a block name only one mod uses.</summary>
    internal static ModPlace? FindPlace(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Trim();
        lock (Gate) return FindIn(PlaceList, name, p => p.Key, p => p.Block);
    }

    internal static ModPlacedPart? PartByItem(uint item)
    {
        lock (Gate) return PartList.FirstOrDefault(p => p.Item == item);
    }

    /// <summary>A placed part by its block key (mod:block), or by a block name only one mod uses.</summary>
    internal static ModPlacedPart? FindPart(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Trim();
        lock (Gate) return FindIn(PartList, name, p => $"{p.Mod}:{p.Block}", p => p.Block);
    }

    internal static ModRegion? Region(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        lock (Gate) return RegionLocked(key);
    }

    internal static ModRegion? FindRegion(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Trim();
        lock (Gate) return FindIn(RegionList, name, r => r.Key, r => r.Block);
    }

    /// <summary>The first registered region with this shape (two mods can describe one).</summary>
    internal static ModRegion? RegionByShape(Guid shape)
    {
        lock (Gate) return RegionList.FirstOrDefault(r => r.Shape == shape);
    }

    /// <summary>The regions the part with this item hides (a slot part's or a placed one's), with its block key.</summary>
    internal static (string Key, IReadOnlyList<string> Regions) RegionsOfItem(uint item)
    {
        lock (Gate)
        {
            if (SlotRegions.TryGetValue(item, out var s)) return ($"{s.Mod}:{s.Block}", s.Regions);
            return PartList.FirstOrDefault(p => p.Item == item) is { } p ? ($"{p.Mod}:{p.Block}", p.Regions) : ("", []);
        }
    }

    /// <summary>A sentence for the log when more regions of one body slot are hidden on a character than the engine can hide
    /// (<see cref="MaxHiddenPerSlot"/>), once per set of names; else null. The order is the one they are drawn in: code's, the
    /// slot parts', the placed parts'; the first stay hidden.</summary>
    internal static string? CrowdOf(LookOverlayValue? o)
    {
        if (o?.Regions is null && o?.Places is null && o?.Parts is null && (o?.Hair ?? 0) == 0 && (o?.Beard ?? 0) == 0) return null;
        lock (Gate) if (RegionList.Count <= MaxHiddenPerSlot) return null;
        var asked = new List<(ModRegion Region, string By)>();
        void Ask(IEnumerable<string> names, string by)
        {
            foreach (var n in names)
                if (Region(n) is { } r && !asked.Exists(a => a.Region.Shape == r.Shape)) asked.Add((r, by));
        }
        Ask(o!.Regions ?? [], "code");
        var parts = (o.Parts?.Values.AsEnumerable() ?? []).Append(o.Hair).Append(o.Beard)
            .Concat((o.Places ?? []).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value.Part));
        foreach (var item in parts.Where(i => i != 0))
        {
            var (by, regions) = RegionsOfItem(item);
            Ask(regions, by);
        }
        foreach (var slot in asked.GroupBy(a => a.Region.Of).Where(g => g.Count() > MaxHiddenPerSlot))
        {
            var names = string.Join(", ", slot.Select(a => $"{a.Region.Key} ({a.By})"));
            lock (Gate) if (!CrowdsTold.Add(names)) continue;
            return $"{slot.Count()} regions of the body's {slot.Key} are hidden on one character, and the game hides at most " +
                   $"{MaxHiddenPerSlot} of one body slot at a time (its own shapes, Female or Hood for example, count too): the last of " +
                   $"{names} stay visible";
        }
        return null;
    }

    private static T? FindIn<T>(List<T> list, string name, Func<T, string> key, Func<T, string> block) where T : class
    {
        foreach (var x in list)
            if (key(x) == name) return x;
        T? found = null;
        foreach (var x in list)
            if (block(x) == name)
            {
                if (found is not null) return null;   // two mods use the short name: say the full one
                found = x;
            }
        return found;
    }

    internal static IReadOnlyList<ModPlace> Places()
    {
        lock (Gate) return [.. PlaceList.OrderBy(p => p.Key, StringComparer.Ordinal)];
    }

    internal static IReadOnlyList<ModPlacedPart> PartsOf(string place)
    {
        lock (Gate) return [.. PartList.Where(p => ResolvePlaceLocked(p.Place) == place)];
    }

    internal static IReadOnlyList<ModRegion> Regions()
    {
        lock (Gate) return [.. RegionList.OrderBy(r => r.Key, StringComparer.Ordinal)];
    }
}
