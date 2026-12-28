// SPDX-License-Identifier: MIT
// The parts of the body on the figure in the game's own character preview (0.2.0-dev.33.42; capability visuals.preview_parts): the
// creator, the barber, the inventory and character pages. Native puts them on while the game fills and updates that preview
// (preview_parts.cpp); what it wears right now is decided here, and native hears of it only when it changes:
//   1. in an editor: the look a mod shows with SetPreview(CharacterLook) (the one set last), else the staged draft, each
//      over what the character has. Use the same merge as Apply (AppearanceRuntime.BarberDraftLook).
//      A server may still refuse a change when the player applies it.
//   2. at the barber without either: what the character wears in the world, until the player picks another body
//   3. on the pages with the player's own figure: native reads what the character wears itself
// As long as nobody ever wore a mod's part and no look names one, native is not asked for anything.
namespace Kiln;

/// <summary>What a character wears of mods' parts on this client: the items by <see cref="VisualSlot"/> number (Hair to
/// BodyFeet; 0: hidden), and the parts in mods' places with the hidden regions.</summary>
internal sealed record WornParts(IReadOnlyDictionary<uint, uint> Items, PlacedDraw? Draw)
{
    internal static readonly WornParts None = new(new Dictionary<uint, uint>(), null);
    internal bool IsEmpty => Items.Count == 0 && Draw is null;
}

/// <summary>What the open editor holds: the save slot the creator fills (null: the barber), the look that is previewed or
/// staged as Kiln's layer (null: neither) over the game's fields, and those the editor opened with.</summary>
internal sealed record EditedLook(ushort? SaveSlot, LookOverlayValue? Layer, CharacterLook Game, CharacterLook Opened, bool HairShown,
    bool BeardShown);

/// <summary>The figure as native takes it. <paramref name="Own"/>: it wears what that character wears in the world; else
/// <paramref name="Items"/> and <paramref name="Draw"/> are all it wears.</summary>
internal sealed record FigureParts(EntityId Own, ushort? SaveSlot, (uint Slot, uint Item)[] Items, PlacedDraw? Draw)
{
    internal static readonly FigureParts Game = new(EntityId.None, null, [], null);
    internal bool IsGame => Own.IsNone && Items.Length == 0 && Draw is null;
    public bool Equals(FigureParts? o) => o is not null && Own == o.Own && SaveSlot == o.SaveSlot &&
        Items.AsSpan().SequenceEqual(o.Items) && PlacedDraws.Same(Draw, o.Draw);
    public override int GetHashCode() => HashCode.Combine(Own, SaveSlot, Items.Length);
}

internal static class CharacterEditorParts
{
    /// <summary>The figure's own list in native's table of placed parts: no entity has this number.</summary>
    internal const uint ListId = 0xFFFFFFFE; // kiln-game-value: not a game value: a number of Kiln's own, above every entity id

    // Around a whole decision and the call into native, so an older decision never overwrites a newer one. Taken before
    // CharacterEditorRuntime.Gate and the look layer's locks, never inside them.
    private static readonly object Deciding = new();
    private static FigureParts _sent = FigureParts.Game;
    private static bool _leaving;  // native still has something of Kiln's on a figure
    private static bool _watchParts; // a missing definition can return while this draft is still open
    private static HudScreen _hud;
    private static (CharacterEditorMode Mode, HudScreen Hud, uint Session, EntityId Player, int Loaded, (uint, uint, uint, ushort) Picked) _seen;
    private static int _any, _changed, _wanted;

    /// <summary>Any thread, any lock held: what a character on this client wears changed. The first part there is
    /// (<paramref name="any"/>) starts looking: until then nobody's figure needs one.</summary>
    internal static void WornMayHaveChanged(bool any)
    {
        if (any && Interlocked.Exchange(ref _any, 1) == 0) Volatile.Write(ref _wanted, 1);
        if (Volatile.Read(ref _any) != 0) Volatile.Write(ref _changed, 1);
    }

    /// <summary>The body's slots among a client's overrides (Hair to BodyFeet).</summary>
    internal static void Overrides(ReadOnlySpan<VisualsNative.OverrideEntry> entries)
    {
        foreach (ref readonly var e in entries)
        {
            if (e.Slot is < (uint)VisualSlot.Hair or > (uint)VisualSlot.BodyFeet || e.Mode is not (VisualsNative.ModeItem or VisualsNative.ModeHide)) continue;
            WornMayHaveChanged(any: true);
            return;
        }
    }

    /// <summary>Each client tick, no lock held (the start takes the editor's).</summary>
    internal static void StartIfWanted()
    {
        if (Volatile.Read(ref _wanted) == 0 || Interlocked.Exchange(ref _wanted, 0) == 0) return;
        if (CharacterEditorRuntime.Host.PreviewPartsAvailable) CharacterEditorRuntime.EnsureStarted();
    }

    /// <summary>Each UI frame: another page, another world, other parts, another body picked in the game's own list.</summary>
    internal static void OnUiFrame(HudScreen hud, CharacterEditorMode mode)
    {
        lock (Deciding)
        {
            _hud = hud;
            if (Volatile.Read(ref _any) == 0 && !_leaving && _sent.IsGame && !_watchParts) return;
            var host = CharacterEditorRuntime.Host;
            var now = (mode, hud, host.ClientWorldSession, host.LocalPlayer, BodyPlaceCatalog.Version + StandInItems.Version,
                mode == CharacterEditorMode.None ? default : CharacterEditorRuntime.PickedNow());
            if (Interlocked.Exchange(ref _changed, 0) == 0 && now == _seen && !_leaving &&
                (_sent.IsGame || host.PreviewPartsAvailable)) return;
            _seen = now;
            Refresh();
        }
    }

    internal static void OnClosed() => Refresh();

    internal static void Refresh()
    {
        lock (Deciding)
        {
            var host = CharacterEditorRuntime.Host;
            var now = Decide(host);
            if (now.Equals(_sent) && !(_leaving && now.IsGame)) return;
            if (host.ShowPreviewParts(now, out _leaving))
            {
                _sent = now;
                return;
            }
            if (!_sent.IsGame) host.ShowPreviewParts(FigureParts.Game, out _leaving);
            _sent = FigureParts.Game;
        }
    }

    private static FigureParts Decide(ICharacterEditorHost host)
    {
        _watchParts = false;
        if (!host.PreviewPartsAvailable) return FigureParts.Game;
        var mode = CharacterEditorRuntime.CurrentMode();
        var any = Volatile.Read(ref _any) != 0;
        if (mode == CharacterEditorMode.None)
            return any && CharacterEditorShape.ShowsOwnFigure(_hud) && !host.LocalPlayer.IsNone
                ? new(host.LocalPlayer, null, [], null) : FigureParts.Game;
        if (CharacterEditorRuntime.Edited() is not { } edited) return FigureParts.Game;
        _watchParts = edited.Layer is { Places.Count: > 0 } or { Parts.Count: > 0 } or { Hair: not 0 } or { Beard: not 0 };
        var own = any && edited.SaveSlot is null && !host.LocalPlayer.IsNone ? host.PartsOf(host.LocalPlayer) : WornParts.None;
        if (own.IsEmpty && edited.Layer is null) return FigureParts.Game;
        var worn = After(own, edited);
        return worn.IsEmpty ? FigureParts.Game
            : new(EntityId.None, edited.SaveSlot, [.. worn.Items.OrderBy(i => i.Key).Select(i => (i.Key, i.Value))], worn.Draw);
    }

    /// <summary>What the character would wear if the player applied now: as <see cref="AppearanceRuntime.BarberDraftLook"/>, from
    /// what this client knows.</summary>
    internal static WornParts After(WornParts own, EditedLook edited)
    {
        var layer = edited.Layer;
        var whole = layer is { Preset: not 0 } or { GamePreset: true };   // a staged preset replaces all of it
        var kept = !whole && edited.Game.Preset == edited.Opened.Preset;  // so does another body picked in the game's list
        var items = new Dictionary<uint, uint>();
        foreach (var (slot, item) in own.Items)
            if (slot switch
                {
                    (uint)VisualSlot.Hair => !whole && !edited.HairShown && layer is not { Hair: not 0 } && edited.Game.Hair == edited.Opened.Hair,
                    (uint)VisualSlot.Beard => !whole && !edited.BeardShown && layer is not { Beard: not 0 } && edited.Game.Beard == edited.Opened.Beard,
                    _ => kept,
                }) items[slot] = item;
        for (var k = 0; layer is not null && k < VisualsNative.BodyPartSlotCount; k++)
            if (layer.TryGetPart(VisualsNative.ExtraBodyPartSlots[k], out var item))
            {
                var slot = (uint)VisualSlot.BodyHead + (uint)k;
                if (StandInItems.Has(item)) items.Remove(slot); // the draft replaces what was worn, even when only the preset shows
                else items[slot] = item;
            }

        // What a mod's model holds in its hand is no part of the look.
        var rows = (own.Draw?.Parts ?? []).Where(r => kept || r.Rigid is not null).ToDictionary(r => r.Place);
        // A staged part takes the place even if it cannot supply a row yet, just as on Apply.
        if (rows.Count != 0 && layer?.Places is { } places)
            foreach (var (place, part) in places)
                if (StandInItems.Has(part.Part)) rows.Remove(BodyPlaceCatalog.NumberOf(place));
        var drawn = AppearanceRuntime.PlacedDrawOf(layer);   // a mod's hairstyle or beard in the layer hides its regions too
        foreach (var row in drawn?.Parts ?? []) rows[row.Place] = row;
        // Regions code hides stay; those of a part go with it.
        var parts = own.Items.Values.SelectMany(RegionsOf).ToHashSet();
        Guid[] regions = [.. (own.Draw?.Regions ?? []).Where(r => !parts.Contains(r)).Concat(items.Values.SelectMany(RegionsOf))
            .Concat(drawn?.Regions ?? []).Distinct()];
        return new(items, rows.Count == 0 && regions.Length == 0 ? null : new PlacedDraw([.. rows.Values.OrderBy(r => r.Place)], regions));
    }

    private static IEnumerable<Guid> RegionsOf(uint item) => item == 0 || BodyPlaceCatalog.PartByItem(item) is not null ? []
        : BodyPlaceCatalog.RegionsOfItem(item).Regions.Select(n => BodyPlaceCatalog.Region(n)?.Shape).OfType<Guid>();

    internal static void ResetForTests()
    {
        _sent = FigureParts.Game;
        _leaving = _watchParts = false;
        _hud = default;
        _seen = default;
        _any = _changed = _wanted = 0;
    }
}
