// SPDX-License-Identifier: MIT
// What this game client shows in mods' places (0.2.0-dev.33.34, experimental KILNX037): what the server sent, with a
// TryOn of this PC laid over it. The drawing side (BodyPartSync, BodyPartNative) owns the channel and native's table:
//  - it passes every list for an entity (from a frame, or the host's own) to Received;
//  - it sets Write (put a list into this client's native table) and State (what native says about a place);
//  - on a new world it calls Reset.
namespace Kiln;

internal static class BodyPlacesClient
{
    private static readonly object Gate = new();
    private static readonly Dictionary<uint, PlacedDraw> Server = new();
    private static readonly Dictionary<uint, PlacedRow[]> Attached = new();
    private static readonly HashSet<uint> Previewing = [];
    // One choice per mod instance in each place. Last is visible, including a choice to show the place empty.
    private readonly record struct Choice(ModContext? Owner, PlacedRow? Row);
    private static readonly Dictionary<uint, Dictionary<uint, List<Choice>>> Tried = new();
    private static readonly HashSet<ModContext> Watched = [];
    private static volatile HashSet<uint>? _redraw;
    private static readonly Dictionary<uint, PlacedDraw> Shown = new();
    private static int _standIns;

    /// <summary>Set by the drawing side: writes an entity's list (null: none) into this client's native table.</summary>
    internal static Action<uint, PlacedDraw?>? Write;

    /// <summary>Set by the drawing side: what native says about the part in a place (entity, place number).</summary>
    internal static Func<uint, uint, PlacedPartState>? State;

    /// <summary>Draws the server's list for an entity (null means none) with this client's try-ons over it. Tick thread.</summary>
    internal static void Received(uint entity, PlacedDraw? fromServer)
    {
        lock (Gate)
        {
            if (fromServer is null) Server.Remove(entity);
            else Server[entity] = fromServer;
        }
        Redraw(entity);
    }

    /// <summary>A new world: nothing is received or tried on any more.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            VisualsRuntime.ResetLocalVisuals(turns: false);
            Server.Clear();
            Attached.Clear();
            Previewing.Clear();
            Tried.Clear();
            Shown.Clear();
            _redraw = null;
            _standIns = StandInItems.Version;
        }
    }

    internal static bool TryOn(uint entity, uint place, PlacedRow? row, ModContext? mod = null)
    {
        if (Write is null) return false;
        lock (Gate)
        {
            // Retirement takes Gate too. It either sees this choice or has already closed registration.
            if (mod is not null && !Watched.Contains(mod))
            {
                if (!mod.TryOnRetiring(() => Retire(mod))) return false;
                Watched.Add(mod);
            }
            if (!Tried.TryGetValue(entity, out var places)) Tried[entity] = places = [];
            if (!places.TryGetValue(place, out var choices)) places[place] = choices = [];
            choices.RemoveAll(c => ReferenceEquals(c.Owner, mod));
            choices.Add(new Choice(mod, row));
        }
        Redraw(entity);
        return true;
    }

    internal static bool EndTryOnAt(uint entity, uint place, ModContext? mod)
    {
        bool visible;
        lock (Gate)
        {
            if (!Tried.TryGetValue(entity, out var places) || !places.TryGetValue(place, out var choices)) return false;
            visible = ReferenceEquals(choices[^1].Owner, mod);
            if (choices.RemoveAll(c => ReferenceEquals(c.Owner, mod)) == 0) return false;
            if (choices.Count == 0) places.Remove(place);
            if (places.Count == 0) Tried.Remove(entity);
        }
        if (visible) Redraw(entity);
        return true;
    }

    internal static void EndTryOn(uint entity)
    {
        PlayerModels.ForgetPreview(new(entity));
        lock (Gate)
            if (!Tried.Remove(entity)) return;
        Redraw(entity);
    }

    private static void Retire(ModContext mod)
    {
        var onTick = VisualsRuntime.TickThreadCheckOverride?.Invoke() ?? Game.IsTickThread;
        List<uint> changed = [];
        lock (Gate)
        {
            Watched.Remove(mod);
            foreach (var (entity, places) in Tried)
            {
                var visible = false;
                foreach (var (place, choices) in places)
                {
                    visible |= ReferenceEquals(choices[^1].Owner, mod);
                    choices.RemoveAll(c => ReferenceEquals(c.Owner, mod));
                    if (choices.Count == 0) places.Remove(place);
                }
                if (places.Count == 0) Tried.Remove(entity);
                if (!visible) continue;
                if (onTick) changed.Add(entity);
                else (_redraw ??= []).Add(entity);
            }
        }
        foreach (var entity in changed) Redraw(entity);
    }

    // Retirement can happen away from the client tick. Keep only entity ids and draw the latest state on that tick.
    internal static void FlushRedraws()
    {
        if (_redraw is null) return;
        HashSet<uint>? changed;
        lock (Gate)
        {
            changed = _redraw;
            _redraw = null;
        }
        if (changed is not null)
            foreach (var entity in changed) Redraw(entity);
    }

    internal static void Attach(uint entity, PlacedRow[] parts, bool preview)
    {
        lock (Gate)
        {
            if (parts.Length == 0) Attached.Remove(entity);
            else Attached[entity] = parts;
            if (preview) Previewing.Add(entity);
            else Previewing.Remove(entity);
        }
        Redraw(entity);
    }

    /// <summary>All that is drawn on an entity of this client: the server's list, the try-ons and what a mod's model holds.</summary>
    internal static PlacedDraw? DrawnOn(uint entity) => Rendered(entity, Effective(entity));

    private static PlacedDraw? Rendered(uint entity, PlacedDraw? now)
    {
        var render = now;
        lock (Gate)
        {
            if (Attached.TryGetValue(entity, out var parts))
            {
                var tried = Tried.GetValueOrDefault(entity);
                var rows = (now?.Parts ?? []).ToDictionary(r => r.Place);
                foreach (var part in parts)
                    if (tried?.ContainsKey(part.Place) != true && (rows.Count < 255 || rows.ContainsKey(part.Place)))
                        rows[part.Place] = part;
                render = new PlacedDraw([.. rows.Values.OrderBy(r => r.Place)], now?.Regions ?? []);
            }
        }
        return render;
    }

    private static void Redraw(uint entity)
    {
        var now = Effective(entity);
        var render = Rendered(entity, now);
        // A shown-event handler can undo a choice immediately. Its write must be the last one.
        Write?.Invoke(entity, render);
        CharacterEditorParts.WornMayHaveChanged(any: render is not null);
        Announce(entity, now);
    }

    /// <summary>Whether a place is tried on for an entity, and with what (null: empty).</summary>
    internal static bool TriedAt(uint entity, uint place, out PlacedRow? row)
    {
        lock (Gate)
        {
            row = null;
            if (!Tried.TryGetValue(entity, out var places) || !places.TryGetValue(place, out var choices)) return false;
            if (!OverridesPlace(place, choices)) return false;
            row = choices[^1].Row;
            return true;
        }
    }

    /// <summary>The drawable part sent for a place. Keep the original row for a later definition.</summary>
    internal static PlacedRow? SentAt(uint entity, uint place)
    {
        lock (Gate)
        {
            if (Server.TryGetValue(entity, out var draw))
                foreach (var row in draw.Parts)
                    if (row.Place == place) return StandInItems.Has(row.Item) ? null : row;
            return null;
        }
    }

    /// <summary>The places tried on for an entity, by name (null: the place empty).</summary>
    internal static IReadOnlyDictionary<BodyPlaceRef, PlacedPart?> TriedOn(uint entity)
    {
        KeyValuePair<uint, PlacedRow?>[] tried;
        lock (Gate) tried = Tried.TryGetValue(entity, out var t)
            ? [.. t.Select(pair => KeyValuePair.Create(pair.Key, pair.Value[^1].Row))] : [];
        var list = new Dictionary<BodyPlaceRef, PlacedPart?>(tried.Length);
        foreach (var (number, row) in tried)
            if (BodyPlaceCatalog.PlaceByNumber(number) is { } p)
                list[new BodyPlaceRef(p.Key)] = row is { } r ? new PlacedPart(new LookItemRef(r.Item), PlaceColors.From(in r)) : null;
        return list.AsReadOnly();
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
            Redraw(entity);  // include rigid attachments and refresh the open editor too
        }
    }

    // A missing cloak preview leaves the worn cloak. An explicit empty choice still hides it.
    private static bool OverridesPlace(uint place, List<Choice> choices) =>
        place != CloakSlots.Number || choices[^1].Row is not { } row || !StandInItems.Has(row.Item);

    private static PlacedDraw? Effective(uint entity)
    {
        lock (Gate)
        {
            Server.TryGetValue(entity, out var server);
            if (!Tried.TryGetValue(entity, out var tried) && (server is null || !server.Parts.Any(r => StandInItems.Has(r.Item)))) return server;
            var rows = (server?.Parts ?? []).Where(r => !StandInItems.Has(r.Item) &&
                (tried is null || !tried.TryGetValue(r.Place, out var at) || !OverridesPlace(r.Place, at))).ToList();
            if (tried is not null)
                foreach (var choices in tried.Values)
                    if (choices[^1].Row is { } row && !StandInItems.Has(row.Item)) rows.Add(row);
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
            VisualsRuntime.WatchLocalVisual(entity, turns: false, active: tryOn || Previewing.Contains(entity));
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
