// SPDX-License-Identifier: MIT
// VisualSlot.Cloak (1.0). The game has no such slot, so native kiln.visuals and kiln:visuals know nothing of it: the entries
// live in VisualsRuntime's server tables like every slot's (owners, priorities, base layer, despawn, unload), and what wins is
// drawn as a part in Kiln's own place kiln:cloak, sent with the character's other parts (BodyPartSync.SetCloak). So a Kiln
// 1.0 client that has the cloak's mod draws it (a 33.x one gets the row, knows no such part and draws nothing), and the
// character's saved look never has it.
// A try-on is a BodyPlacesClient choice in that place.
namespace Kiln;

internal static unsafe partial class VisualsRuntime
{
    /// <summary>The slots of the server tables: native's, and <see cref="VisualSlot.Cloak"/>.</summary>
    internal const int ManagedSlotCount = VisualsNative.SlotCount + 1;
    private const int CloakIndex = (int)VisualSlot.Cloak;
    private const uint NativeMask = (1u << VisualsNative.SlotCount) - 1;

    /// <summary>A preview set before the player's character is there, by owner.</summary>
    private static readonly Dictionary<ulong, (ModContext? Mod, VisualOverride Entry, uint Session)> PendingCloaks = [];

    /// <summary>Gives the winner of the cloak slot to the drawing side.</summary>
    private static void DrawCloak(EntityId entity)
    {
        EffectiveSlot won;
        lock (StateLock) won = ServerEntities.TryGetValue(entity.Value, out var es) ? es.Slots[CloakIndex] : default;
        try { BodyPartSync.SetCloak(entity, won.Active ? new CloakDraw(CloakRow(in won)) : null); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            _host.Log(LogLevel.Warn, $"visuals: a cloak can't be sent to Kiln clients ({e.Message}); players don't see it");
        }
    }

    private static PlacedRow? CloakRow(in EffectiveSlot won) => won.Mode == VisualsNative.ModeItem && won.ItemId != 0
        ? CloakPaint.Row(won.ItemId, won.DyeItemId, (won.SyncFlags & VisualsNative.FlagColors) != 0 ? won.Colors.ToPublic() : null)
        : null;

    /// <summary>What is seen: this PC's try-on, else the server's winner, or on a joined client what the server sent (which
    /// has a hidden cloak as none).</summary>
    private static VisualOverride? EffectiveCloak(EntityId entity)
    {
        if (BodyPlacesClient.TriedAt(entity.Value, CloakSlots.Number, out var tried))
            return tried is { } t ? Seen(t) : VisualOverride.Hide(VisualSlot.Cloak);
        if (JoinedClient) return BodyPlacesClient.SentAt(entity.Value, CloakSlots.Number) is { } sent ? Seen(sent) : null;
        EffectiveSlot won;
        lock (StateLock) won = ServerEntities.TryGetValue(entity.Value, out var es) ? es.Slots[CloakIndex] : default;
        if (!won.Active) return null;
        return VisualsNative.FromNative(new VisualsNative.OverrideEntry
        {
            EntityId = entity.Value, Slot = CloakIndex, Mode = won.Mode, ItemId = won.ItemId, DyeItemId = won.DyeItemId,
            Flags = won.SyncFlags, Priority = won.Priority,
        }, won.Colors);

        static VisualOverride Seen(in PlacedRow r) => VisualOverride.Show(VisualSlot.Cloak, new ItemId(r.Item)) with
        {
            Colors = PlaceColors.From(in r) is { Main: { } a, Second: { } b, Third: { } c } ? new VisualColors(a, b, c) : null,
        };
    }

    private static void PreviewCloak(ulong owner, ModContext? mod, VisualOverride entry)
    {
        lock (StateLock)
        {
            if (!_host.InGame && LocalPlayerOverride is not { IsNone: false }) return;
            if (_host.LocalPlayer.IsNone)
            {
                PendingCloaks[owner] = (mod, entry, _host.ClientWorldSession);
                return;
            }
            PendingCloaks.Remove(owner);
        }
        TryCloak(_host.LocalPlayer, mod, entry);
    }

    private static void TryCloak(EntityId local, ModContext? mod, VisualOverride entry)
    {
        PlacedRow? row = null;
        if (entry.Item is { } item) row = CloakPaint.Row(item.Value, entry.Dye?.Value ?? 0, entry.Colors);
        else if (!entry.Hidden)
        {
            // only other colours: on the cloak that is there now
            if (EffectiveCloak(local)?.Item is not { } worn) return;
            row = CloakPaint.Row(worn.Value, 0, entry.Colors);
        }
        BodyPlacesClient.TryOn(local.Value, CloakSlots.Number, row, mod);
    }

    /// <summary>A batch without its cloak entries: native has no such slot.</summary>
    private static (VisualsNative.OverrideEntry[] Entries, VisualsNative.ColorsData[] Colors) WithoutCloak(
        VisualsNative.OverrideEntry[] entries, VisualsNative.ColorsData[] colors)
    {
        if (!Array.Exists(entries, static e => e.Slot == CloakIndex)) return (entries, colors);
        return ([.. entries.Where(static e => e.Slot != CloakIndex)], [.. colors.Where((_, i) => entries[i].Slot != CloakIndex)]);
    }

    /// <summary>Shows a batch's cloak previews and leaves the other entries. False when it had none.</summary>
    private static bool TakeCloakPreviews(ulong owner, ModContext? mod, ref ReadOnlySpan<VisualOverride> entries,
        ref VisualsNative.OverrideEntry[] native, ref VisualsNative.ColorsData[] colors)
    {
        var all = native;
        if (!Array.Exists(all, static e => e.Slot == CloakIndex)) return false;
        var rest = new List<VisualOverride>(entries.Length);
        foreach (var e in entries)
        {
            if (e.Slot != VisualSlot.Cloak) rest.Add(e);
            else if (!e.Hidden && e.Item is null && e.Colors is null) EndCloakPreview(owner, mod);
            else PreviewCloak(owner, mod, e);
        }
        (native, colors) = WithoutCloak(all, colors);
        entries = rest.ToArray();
        return true;
    }

    private static void EndCloakPreview(ulong owner, ModContext? mod)
    {
        lock (StateLock) PendingCloaks.Remove(owner);
        if (!_host.LocalPlayer.IsNone) BodyPlacesClient.EndTryOnAt(_host.LocalPlayer.Value, CloakSlots.Number, mod);
    }

    /// <summary>Client tick: the previews that waited for the player's character. One read without any.</summary>
    private static void PumpCloakPreviews()
    {
        if (PendingCloaks.Count == 0) return;
        (ModContext? Mod, VisualOverride Entry, uint Session)[] waiting;
        var local = _host.LocalPlayer;
        var active = _host.InGame || LocalPlayerOverride is { IsNone: false };
        var session = _host.ClientWorldSession;
        lock (StateLock)
        {
            if (active && local.IsNone) return;
            waiting = active ? [.. PendingCloaks.Values] : [];
            PendingCloaks.Clear();
        }
        foreach (var (mod, entry, requested) in waiting)
            if (requested == 0 || requested == session) TryCloak(local, mod, entry);
    }
}

/// <summary>What the cloak slot wants of the place: a cloak, or (no row) the place empty.</summary>
internal sealed record CloakDraw(PlacedRow? Row);

/// <summary>The three colours a cloak is drawn with. The place would give a part without its own colours the character's skin,
/// eyebrow and eye colour, so a cloak always brings all three.</summary>
internal static class CloakPaint
{
    /// <summary>Test seam: the colours of an item (0xRRGGBB), or null when it has none.</summary>
    internal static Func<uint, (uint, uint, uint)?>? ColorsOverride;

    internal static PlacedRow Row(uint item, uint dye, VisualColors? colors)
    {
        var c = colors is { } own
            ? (PlaceColors.Rgb(own.Color0)!.Value, PlaceColors.Rgb(own.Color1)!.Value, PlaceColors.Rgb(own.Color2)!.Value)
            : (dye != 0 ? Of(dye) : null) ?? Of(item) ?? (0xFFFFFFu, 0xFFFFFFu, 0xFFFFFFu);
        return new PlacedRow(CloakSlots.Number, item, 7, c.Item1, c.Item2, c.Item3);
    }

    // keen::Color is 0xAABBGGRR; the game takes an item's colours only with isSet
    private static (uint, uint, uint)? Of(uint item)
    {
        if (ColorsOverride is { } test) return test(item);
        try
        {
            if (!Content.GameDataAvailable || Content.ItemData.Get(item) is not { } row || !row.Get("itemColorCombinationSetup.isSet").Bool) return null;
            return (Rgb("color0"), Rgb("color1"), Rgb("color2"));

            uint Rgb(string name) => PlaceColors.Rgb(VisualsNative.ColorsData.FromKeen((uint)row.Get("itemColorCombinationSetup." + name).Integer))!.Value;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException or KeyNotFoundException or InvalidDataException)
        {
            return null;
        }
    }
}
