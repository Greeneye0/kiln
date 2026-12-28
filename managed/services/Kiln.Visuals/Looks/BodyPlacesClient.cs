// SPDX-License-Identifier: MIT
// What this game client shows in mods' places (0.2.0-dev.33.34, experimental KILNX037): what the server sent, with a
// TryOn of this PC laid over it. The drawing side (BodyPartSync, BodyPartNative) owns the channel and native's table:
//  - with every list it would write for an entity (from a frame, or the host's own) it calls Received and writes the answer;
//  - it sets Write (put a list into this client's native table) and State (what native says about a place);
//  - on a new world it calls Reset.
namespace Kiln;

internal static class BodyPlacesClient
{
    private static readonly object Gate = new();
    private static readonly Dictionary<uint, PlacedDraw> Server = new();
    /// <summary>Per entity: the places tried on, by their number (null: the place empty).</summary>
    private static readonly Dictionary<uint, Dictionary<uint, PlacedRow?>> Tried = new();
    private static readonly Dictionary<uint, PlacedDraw> Shown = new();
    private static int _standIns;

    /// <summary>Set by the drawing side: writes an entity's list (null: none) into this client's native table.</summary>
    internal static Action<uint, PlacedDraw?>? Write;

    /// <summary>Set by the drawing side: what native says about the part in a place (entity, place number).</summary>
    internal static Func<uint, uint, PlacedPartState>? State;

    /// <summary>The server's list for an entity (null: none). Answers what this client writes: the list with its TryOn over
    /// it. Tick thread.</summary>
    internal static PlacedDraw? Received(uint entity, PlacedDraw? fromServer)
    {
        lock (Gate)
        {
            if (fromServer is null) Server.Remove(entity);
            else Server[entity] = fromServer;
        }
        var now = Effective(entity);
        Announce(entity, now);
        return now;
    }

    /// <summary>A new world: nothing is received or tried on any more.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            VisualsRuntime.ResetLocalVisuals(turns: false);
            Server.Clear();
            Tried.Clear();
            Shown.Clear();
            _standIns = StandInItems.Version;
        }
    }

    internal static bool TryOn(uint entity, uint place, PlacedRow? row)
    {
        if (Write is not { } write) return false;
        lock (Gate)
        {
            if (!Tried.TryGetValue(entity, out var t)) Tried[entity] = t = new Dictionary<uint, PlacedRow?>();
            t[place] = row;
        }
        var now = Effective(entity);
        write(entity, now);
        Announce(entity, now);
        return true;
    }

    internal static void EndTryOn(uint entity)
    {
        lock (Gate)
            if (!Tried.Remove(entity)) return;
        var now = Effective(entity);
        Write?.Invoke(entity, now);
        Announce(entity, now);
    }

    internal static PlacedPartState StateOf(uint entity, uint place) => State?.Invoke(entity, place) ?? PlacedPartState.Unavailable;

    internal static IReadOnlyDictionary<BodyPlaceRef, PlacedPart> PartsOf(uint entity)
    {
        PlacedDraw? draw;
        lock (Gate) Server.TryGetValue(entity, out draw);
        return Parts(draw);
    }

    internal static IReadOnlyList<HiddenRegion> HiddenOn(uint entity)
    {
        PlacedDraw? draw;
        lock (Gate) Server.TryGetValue(entity, out draw);
        if (draw is null) return [];
        var list = new List<HiddenRegion>();
        foreach (var row in draw.Parts)
        {
            if (StandInItems.Has(row.Item)) continue;
            var (key, regions) = BodyPlaceCatalog.RegionsOfItem(row.Item);
            list.AddRange(regions.Select(r => new HiddenRegion(new BodyRegionRef(r), key)));
        }
        foreach (var shape in draw.Regions)
            if (BodyPlaceCatalog.RegionByShape(shape) is { } r) list.Add(new HiddenRegion(new BodyRegionRef(r.Key), "server"));
        return list;
    }

    /// <summary>On the client tick, retry just the lists whose visible parts changed. The server can send the
    /// list before its definition takes the id back from a stand-in in this client's own world.</summary>
    internal static void FollowStandIns()
    {
        var version = StandInItems.Version;
        if (version == _standIns) return;
        uint[] entities;
        lock (Gate)
        {
            _standIns = version;
            entities = [.. Server.Keys.Union(Tried.Keys)];
        }
        foreach (var entity in entities)
        {
            var now = Effective(entity);
            lock (Gate)
                if (PlacedDraws.Same(Shown.GetValueOrDefault(entity), now)) continue;
            Write?.Invoke(entity, now);
            Announce(entity, now);
        }
    }

    /// <summary>All that is drawn on an entity of this client: the server's list with the try-ons.</summary>
    internal static PlacedDraw? DrawnOn(uint entity) => Effective(entity);

    private static PlacedDraw? Effective(uint entity)
    {
        lock (Gate)
        {
            Server.TryGetValue(entity, out var server);
            if (!Tried.TryGetValue(entity, out var tried) && (server is null || !server.Parts.Any(r => StandInItems.Has(r.Item)))) return server;
            var rows = (server?.Parts ?? []).Where(r => tried?.ContainsKey(r.Place) != true && !StandInItems.Has(r.Item)).ToList();
            if (tried is not null)
                rows.AddRange(tried.Values.Where(r => r is { } row && !StandInItems.Has(row.Item)).Select(r => r!.Value));
            rows.Sort((a, b) => a.Place.CompareTo(b.Place));
            var regions = server?.Regions ?? [];
            return rows.Count == 0 && regions.Count == 0 ? null : new PlacedDraw(rows, regions);
        }
    }

    private static IReadOnlyDictionary<BodyPlaceRef, PlacedPart> Parts(PlacedDraw? draw)
    {
        if (draw is null || draw.Parts.Count == 0) return BodyPlaces.Nothing;
        var parts = new Dictionary<BodyPlaceRef, PlacedPart>(draw.Parts.Count);
        foreach (var row in draw.Parts)
            if (BodyPlaceCatalog.PlaceByNumber(row.Place) is { } p)
                parts[new BodyPlaceRef(p.Key)] = new PlacedPart(new LookItemRef(row.Item), PlaceColors.From(in row));
        return parts.AsReadOnly();
    }

    private static void Announce(uint entity, PlacedDraw? now)
    {
        bool tryOn;
        lock (Gate)
        {
            Shown.TryGetValue(entity, out var was);
            tryOn = Tried.ContainsKey(entity);
            VisualsRuntime.WatchLocalVisual(entity, turns: false, active: tryOn);
            if (PlacedDraws.Same(was, now)) return;
            if (now is null) Shown.Remove(entity);
            else Shown[entity] = now;
        }
        if (!Events.HasSubscribers<BodyPartsShownEvent>()) return;
        var hidden = new List<BodyRegionRef>();
        foreach (var row in now?.Parts ?? [])
            hidden.AddRange(BodyPlaceCatalog.RegionsOfItem(row.Item).Regions.Select(r => new BodyRegionRef(r)));
        foreach (var shape in now?.Regions ?? [])
            if (BodyPlaceCatalog.RegionByShape(shape) is { } r) hidden.Add(new BodyRegionRef(r.Key));
        Events.Post(new BodyPartsShownEvent(new EntityId(entity), Parts(now), [.. hidden.Distinct()], tryOn));
    }
}

/// <summary>Two lists with the same rows and regions (records compare their lists by reference).</summary>
internal static class PlacedDraws
{
    internal static bool Same(PlacedDraw? a, PlacedDraw? b) => a is null || b is null
        ? a is null && b is null
        : a.Parts.SequenceEqual(b.Parts) && a.Regions.SequenceEqual(b.Regions);
}
