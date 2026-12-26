// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Greeneye0 (slot sign placement, Greeneye's Auto Loot)
#pragma warning disable KILNX033 // Kiln's own device and popup snapshots
namespace Kiln;

/// <summary>Where a sign goes inside an inventory slot. Since 1.0.</summary>
public enum SlotCorner
{
    /// <summary>Upper left.</summary>
    TopLeft,
    /// <summary>Upper right.</summary>
    TopRight,
    /// <summary>Lower left.</summary>
    BottomLeft,
    /// <summary>Lower right.</summary>
    BottomRight
}

/// <summary>A tinted game icon in the corner of an item slot. Since 1.0.</summary>
public sealed class SlotSign(NativeUiImageRef image)
{
    /// <summary>The game's UI image reference.</summary>
    public NativeUiImageRef Image { get; } = image;
    /// <summary>The sign's colour.</summary>
    public Color Tint { get; init; } = Color.White;
    /// <summary>Where to draw it.</summary>
    public SlotCorner Corner { get; init; }
}

public static partial class Ui
{
    public static partial class Inventory
    {
        /// <summary>The occupied slot under the pointer, or the last drawn focused slot while using a pad.
        /// Null outside inventory screens or with no fresh hit. Since 1.0.</summary>
        [ClientOnly, AnyThread]
        public static VisibleSlot? Pointed
        {
            get
            {
                if (!UiModCalls.TryOwner("Ui.Inventory.Pointed", out _)) return null;
                if (UiWidgets.Input.Device != UiInputDevice.Gamepad)
                    return Hovered is { Item.Value: > 0 } hit ? hit : null;
                try { return SlotSigns.Focused(UiSlotsBridge.Read().Snapshot); }
                catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { return null; }
            }
        }

        /// <summary>Called after the game UI frame on entering, changing or leaving an occupied slot.
        /// Dispose to stop. The callback receives null on leaving. Since 1.0.</summary>
        [ClientOnly, AnyThread, RequiresCapability(Values.SlotsCapability)]
        public static UiValueRegistration OnPointedChanged([ClientMainThread] Action<VisibleSlot?> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            var watch = new PointedChange(handler);
            return UiSlotsBridge.Subscribe(frame =>
            {
                var s = frame.Ok ? frame.Snapshot : null;
                watch.Update(s == null || !UiInventoryBridge.PointerScreen(s.Screen) ? null :
                    UiWidgets.Input.Device == UiInputDevice.Gamepad ? SlotSigns.Focused(s) : Pointed);
            }, handler);
        }

        /// <summary>A sign for each occupied slot, chosen by item, inventory page and slot index or other slot
        /// data. Return null to skip a slot. The game draws the signs over its latest completed snapshot.
        /// Dispose the pass to stop. Since 1.0.</summary>
        [ClientOnly, AnyThread, RequiresCapability(NativePanel.Capability)]
        public static NativeUiPass SignWhen([ClientMainThread] Func<VisibleSlot, SlotSign?> rule)
        {
            ArgumentNullException.ThrowIfNull(rule);
            NativeUiPass? pass = null;
            var registered = NativeUiRuntime.AddPass(NativeUiPart.Play, draw =>
            {
                if (Volatile.Read(ref pass) is { Active: true } current) SlotSigns.Draw(draw, current, rule);
            }, NativeUiPhase.After, 0, rule);
            Volatile.Write(ref pass, registered);
            return registered;
        }
    }
}

internal sealed class PointedChange(Action<VisibleSlot?> changed)
{
    private VisibleSlot? _last;
    internal void Update(VisibleSlot? next)
    {
        if (_last?.InventoryPage == next?.InventoryPage && _last?.SlotIndex == next?.SlotIndex &&
            _last?.HolderSerial == next?.HolderSerial && _last?.Item == next?.Item &&
            _last?.ClientEntity == next?.ClientEntity) return;
        _last = next;
        changed(next);
    }
}

internal static class SlotSigns
{
    internal static VisibleSlot? Focused(VisibleSlotsSnapshot? s)
    {
        if (s == null || !UiInventoryBridge.PointerScreen(s.Screen) ||
            UiSlotsBridge.Now() - (long)s.CaptureMs > UiInventoryBridge.SelectedMaxAgeMs) return null;
        for (int i = s.Slots.Count - 1; i >= 0; --i)
        {
            var slot = s.Slots[i];
            if ((slot.Availability & UiValuesNative.NativeState) != 0 && slot.NativeState.Count > 0 && slot.NativeState[0] != 0)
                return slot.Item.Value != 0 ? slot : null;
        }
        return null;
    }

    internal static UiRect Rect(UiRect slot, SlotCorner corner)
    {
        var unit = Math.Min(slot.Width, slot.Height);
        var side = unit * 0.22f;
        var gap = unit * 0.055f;
        var x = corner is SlotCorner.TopLeft or SlotCorner.BottomLeft ? gap : slot.Width - gap - side;
        var y = corner is SlotCorner.TopLeft or SlotCorner.TopRight ? gap : slot.Height - gap - side;
        return new(slot.X + x, slot.Y + y, side, side);
    }

    internal static void Draw(NativeUiDraw draw, NativeUiPass pass, Func<VisibleSlot, SlotSign?> rule)
    {
        var screen = Ui.Screens.Current;
        if (!UiInventoryBridge.PointerScreen(screen)) return;
        VisibleSlotsResult frame;
        try { frame = Ui.Values.Slots(); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { return; }
        if (!frame.Ok || frame.Snapshot is not { } s || s.Screen.Hud != screen.Hud ||
            UiSlotsBridge.Now() - (long)s.CaptureMs > UiInventoryBridge.SelectedMaxAgeMs) return;
        DrawSlots(draw, pass, rule, s.Slots, UiNative.ReadPopups());
    }

    internal static void DrawSlots(NativeUiDraw draw, NativeUiPass pass, Func<VisibleSlot, SlotSign?> rule,
        IReadOnlyList<VisibleSlot> slots, UiNative.Popups? popups)
    {
        var open = false;
        foreach (var slot in slots)
        {
            if (!pass.Active) break;
            if (slot.Item.Value == 0 || slot.OuterUi is not { Width: > 16 and <= 400, Height: > 16 and <= 400 } box ||
                UiInventoryBridge.UnderPopup(box, popups)) continue;
            var sign = rule(slot);
            // A rule is mod code. It can remove this pass or retire its owner before returning.
            if (!pass.Active) break;
            if (sign == null || sign.Image.IsEmpty) continue;
            if (!open && !(open = draw.BeginLayer($"kilnSlotSigns{pass.Handle:x}"))) return;
            var r = Rect(box, sign.Corner);
            draw.Image(r.X, r.Y, r.Width, r.Height, sign.Image, sign.Tint);
        }
        if (open) draw.EndLayer();
    }
}
