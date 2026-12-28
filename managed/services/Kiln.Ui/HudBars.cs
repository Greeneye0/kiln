// SPDX-License-Identifier: MIT
// The player's own bars in the HUD editor (health, mana, stamina): what the player keeps of them in the "bars" section of the
// layout file (_hud-layout.json, next to the panels), without drawing and without the native table (tests run it with plain
// values). BarsLayout is the saved layout; BarsJson reads it forgivingly (a bad value drops that field, never the file) and
// writes it with only the fields that are set; BarsNativePlan turns it into the rows and the layout the kiln.ui.playerbars table's
// set_bar_edits takes (native/core/abi/services/kiln_ui_playerbars.h). docs/kiln/ui.md, "The player's own bars in the HUD editor".
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Kiln;

/// <summary>One of the three bars the editor can change (the focus bar is never touched). The values are the native bar ids.</summary>
internal enum HudBar
{
    Health = 0,
    Mana = 1,
    Stamina = 2,
}

/// <summary>One of a bar's five colours.</summary>
internal enum BarColorSlot
{
    /// <summary>The filled part.</summary>
    Fill = 0,
    /// <summary>The part not filled.</summary>
    Empty = 1,
    /// <summary>The bright end of the fill.</summary>
    FillEnd = 2,
    /// <summary>The part that was just lost.</summary>
    Damage = 3,
    /// <summary>The part that was just gained.</summary>
    Heal = 4,
}

/// <summary>What the player set on one bar. Every field is optional: null is the game's own. Colours are 0xRRGGBBAA; an alpha of 0
/// keeps the game's alpha for that colour.</summary>
internal sealed record BarEdit(float? Dx = null, float? Dy = null, bool? Hidden = null, uint? Fill = null, uint? Empty = null,
    uint? FillEnd = null, uint? Damage = null, uint? Heal = null)
{
    public static readonly BarEdit None = new();

    /// <summary>Nothing is set.</summary>
    public bool IsEmpty => this == None;

    /// <summary>The bar's place is the player's word (a move or a hide).</summary>
    public bool HasPlace => Dx is not null || Dy is not null || Hidden is not null;

    public uint? Color(BarColorSlot slot) => slot switch
    {
        BarColorSlot.Fill => Fill,
        BarColorSlot.Empty => Empty,
        BarColorSlot.FillEnd => FillEnd,
        BarColorSlot.Damage => Damage,
        _ => Heal,
    };

    public BarEdit WithColor(BarColorSlot slot, uint? rgba) => slot switch
    {
        BarColorSlot.Fill => this with { Fill = rgba },
        BarColorSlot.Empty => this with { Empty = rgba },
        BarColorSlot.FillEnd => this with { FillEnd = rgba },
        BarColorSlot.Damage => this with { Damage = rgba },
        _ => this with { Heal = rgba },
    };

    /// <summary>How many colours are set.</summary>
    public int ColorCount => BarColors.Slots.Count(s => Color(s) is not null);

    /// <summary>The offset the editor shows: the saved one, 0 when none.</summary>
    public float X => Dx ?? 0;
    public float Y => Dy ?? 0;
}

/// <summary>The bars from the top down, as bar ids.</summary>
internal readonly record struct BarOrder(HudBar First, HudBar Second, HudBar Third)
{
    public static readonly BarOrder Default = new(HudBar.Health, HudBar.Mana, HudBar.Stamina);

    public HudBar At(int place) => place switch { 0 => First, 1 => Second, _ => Third };

    /// <summary>The bar's place from the top (0, 1 or 2).</summary>
    public int PlaceOf(HudBar bar) => First == bar ? 0 : Second == bar ? 1 : 2;

    /// <summary>The three are each bar once.</summary>
    public bool IsPermutation => First != Second && First != Third && Second != Third && Enum.IsDefined(First) && Enum.IsDefined(Second) && Enum.IsDefined(Third);

    /// <summary>The bar swapped one place up (-1) or down (+1); the same order at an end.</summary>
    public BarOrder Moved(HudBar bar, int delta)
    {
        var at = PlaceOf(bar);
        var to = at + Math.Sign(delta);
        if (delta == 0 || to < 0 || to > 2) return this;
        Span<HudBar> a = [First, Second, Third];
        (a[at], a[to]) = (a[to], a[at]);
        return new BarOrder(a[0], a[1], a[2]);
    }
}

/// <summary>What the player saved for the three bars, their panel and the status list: the "bars" section. Value equality: two
/// layouts that say the same are equal.</summary>
internal sealed record BarsLayout(BarEdit Health, BarEdit Mana, BarEdit Stamina, BarOrder? Order = null, uint? Panel = null, bool? StatusUp = null)
{
    public static readonly BarsLayout None = new(BarEdit.None, BarEdit.None, BarEdit.None);

    /// <summary>Nothing is set: the game's own bars (the section is left out of the file).</summary>
    public bool IsEmpty => this == None;

    public BarEdit Of(HudBar bar) => bar switch { HudBar.Health => Health, HudBar.Mana => Mana, _ => Stamina };

    public BarsLayout With(HudBar bar, BarEdit edit) => bar switch
    {
        HudBar.Health => this with { Health = edit },
        HudBar.Mana => this with { Mana = edit },
        _ => this with { Stamina = edit },
    };

    /// <summary>The order in effect (the game's own when none is set).</summary>
    public BarOrder EffectiveOrder => Order ?? BarOrder.Default;
}

/// <summary>The edits a pure function of the layout makes: what each button of the editor does.</summary>
internal static class BarsOps
{
    /// <summary>The offset the most the game takes (UI units, either way).</summary>
    public const float MoveMax = 4000;

    private static float Clamp(float v)
    {
        if (!float.IsFinite(v)) return 0;
        var r = Math.Clamp(MathF.Round(v), -MoveMax, MoveMax);
        return r == 0 ? 0 : r;
    }

    /// <summary>Every offset is finite and within <see cref="MoveMax"/>, and any order is a permutation of the three bars.</summary>
    public static bool IsValid(BarsLayout l)
    {
        if (l.Order is { IsPermutation: false }) return false;
        foreach (var bar in BarColors.Bars)
        {
            var e = l.Of(bar);
            if (e.Dx is { } dx && (!float.IsFinite(dx) || MathF.Abs(dx) > MoveMax)) return false;
            if (e.Dy is { } dy && (!float.IsFinite(dy) || MathF.Abs(dy) > MoveMax)) return false;
        }
        return true;
    }

    /// <summary>The bar at (<paramref name="dx"/>, <paramref name="dy"/>); 0, 0 leaves the offsets unset (but keeps a hide).</summary>
    public static BarsLayout Move(BarsLayout l, HudBar bar, float dx, float dy)
    {
        dx = Clamp(dx);
        dy = Clamp(dy);
        var e = l.Of(bar);
        return l.With(bar, e with { Dx = dx == 0 && dy == 0 ? null : dx, Dy = dx == 0 && dy == 0 ? null : dy });
    }

    public static BarsLayout SetHidden(BarsLayout l, HudBar bar, bool hidden) => l.With(bar, l.Of(bar) with { Hidden = hidden ? true : null });

    public static BarsLayout SetColor(BarsLayout l, HudBar bar, BarColorSlot slot, uint? rgba) => l.With(bar, l.Of(bar).WithColor(slot, rgba));

    /// <summary>The bar one place up (-1) or down (+1); the identity order is stored as no order.</summary>
    public static BarsLayout MoveInOrder(BarsLayout l, HudBar bar, int delta)
    {
        var next = l.EffectiveOrder.Moved(bar, delta);
        return l with { Order = next == BarOrder.Default ? null : next };
    }

    public static BarsLayout SetPanel(BarsLayout l, uint? rgba) => l with { Panel = rgba };

    public static BarsLayout SetStatusUp(BarsLayout l, bool up) => l with { StatusUp = up ? true : null };

    /// <summary>One bar's own edits back to the game's (its place in the order stays: that belongs to all three).</summary>
    public static BarsLayout ResetBar(BarsLayout l, HudBar bar) => l.With(bar, BarEdit.None);

    /// <summary>Everything back to the game's.</summary>
    public static BarsLayout ResetAll(BarsLayout _) => BarsLayout.None;

    /// <summary>The bar differs from the game's in anything that is its own (place, hide, colours).</summary>
    public static bool IsEdited(BarsLayout l, HudBar bar) => !l.Of(bar).IsEmpty;

    /// <summary>The bar's place in the order is not the game's.</summary>
    public static bool IsReordered(BarsLayout l, HudBar bar) => l.EffectiveOrder.PlaceOf(bar) != BarOrder.Default.PlaceOf(bar);
}

/// <summary>Colours as the file keeps them: "#rrggbb" (the game's alpha) or "#rrggbbaa", and the swatches' arithmetic.</summary>
internal static class BarColors
{
    public static readonly IReadOnlyList<BarColorSlot> Slots = [BarColorSlot.Fill, BarColorSlot.Empty, BarColorSlot.FillEnd, BarColorSlot.Damage, BarColorSlot.Heal];

    public static readonly IReadOnlyList<HudBar> Bars = [HudBar.Health, HudBar.Mana, HudBar.Stamina];

    /// <summary>"#rrggbb" or "#rrggbbaa" (any case) to 0xRRGGBBAA; "#rrggbb" has alpha 0 (keeps the game's). Null for anything else.</summary>
    public static uint? Parse(string? text)
    {
        if (text is null || (text.Length != 7 && text.Length != 9) || text[0] != '#') return null;
        for (var i = 1; i < text.Length; i++)
            if (!Uri.IsHexDigit(text[i])) return null;
        var rgb = uint.Parse(text.AsSpan(1, 6), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        var a = text.Length == 9 ? uint.Parse(text.AsSpan(7, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture) : 0u;
        return rgb << 8 | a;
    }

    /// <summary>0xRRGGBBAA as the file writes it: lower case, without the alpha when it is 0.</summary>
    public static string Format(uint rgba) =>
        (rgba & 0xFF) == 0
            ? "#" + (rgba >> 8).ToString("x6", CultureInfo.InvariantCulture)
            : "#" + rgba.ToString("x8", CultureInfo.InvariantCulture);

    /// <summary>The colour the picker shows and edits (alpha is not edited: it is 255 there).</summary>
    public static Color ToColor(uint rgba) => new((byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8), 255);

    /// <summary>The colour the picker made, as the editor stores it: the picked red, green and blue, and the alpha the colour had
    /// (0 when it had none: the game's).</summary>
    public static uint From(Color c, uint? previous = null) => (uint)c.R << 24 | (uint)c.G << 16 | (uint)c.B << 8 | (previous ?? 0u) & 0xFF;

    /// <summary>The colour the picker starts from: with the alpha <paramref name="rgba"/> has, solid where it has none (0: the
    /// game's).</summary>
    public static Color Shown(uint rgba) => ToColor(rgba) with { A = (rgba & 0xFF) == 0 ? (byte)255 : (byte)rgba };

    /// <summary>What the picker made of <paramref name="shown"/>, as the editor stores it: an alpha the player did not touch
    /// stays what <paramref name="previous"/> had, another one (typed into the code box) is the new one.</summary>
    public static uint Picked(Color picked, Color shown, uint? previous) =>
        picked.A == shown.A ? From(picked, previous) : From(picked, picked.A);

    /// <summary>The colours the swatch row offers besides the game's own (its default clears the field): the game's own looks.</summary>
    public static readonly Color[] Presets =
    [
        new(214, 58, 52), new(236, 120, 44), new(236, 190, 52), new(122, 190, 62), new(46, 160, 92), new(44, 160, 190),
        new(58, 110, 218), new(92, 70, 200), new(168, 80, 200), new(220, 90, 150), new(236, 236, 236), new(58, 58, 64),
    ];
}

/// <summary>The "bars" section of the layout file.</summary>
internal static class BarsJson
{
    /// <summary>The name of the section in the file.</summary>
    public const string Section = "bars";

    private static readonly string[] Names = ["health", "mana", "stamina"];

    /// <summary>The layout of a "bars" value. Anything not understood is dropped by itself: a value that is not an object gives
    /// no layout, a field of the wrong kind, a number out of range, a colour that is not "#rrggbb" or "#rrggbbaa" or an order that
    /// is not the three bars once each leaves that field unset. Unknown names are ignored. Never throws for what a file holds.</summary>
    public static BarsLayout Read(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return BarsLayout.None;
        var l = BarsLayout.None;
        foreach (var prop in value.EnumerateObject())
        {
            try
            {
                switch (prop.Name)
                {
                    case "health" or "mana" or "stamina":
                        var bar = (HudBar)Array.IndexOf(Names, prop.Name);
                        l = l.With(bar, ReadBar(prop.Value));
                        break;
                    case "order":
                        if (ReadOrder(prop.Value) is { } order) l = l with { Order = order };
                        break;
                    case "panel":
                        l = l with { Panel = Colour(prop.Value) };
                        break;
                    case "statusUp":
                        if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False) l = l with { StatusUp = prop.Value.GetBoolean() };
                        break;
                }
            }
            catch (InvalidOperationException)  // an invalid Unicode escape in a name or a string: that field is dropped
            {
            }
        }
        return l;
    }

    private static BarEdit ReadBar(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Object) return BarEdit.None;
        var e = BarEdit.None;
        foreach (var prop in v.EnumerateObject())
        {
            try
            {
                switch (prop.Name)
                {
                    case "dx": e = e with { Dx = Offset(prop.Value) }; break;
                    case "dy": e = e with { Dy = Offset(prop.Value) }; break;
                    case "hidden":
                        if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False) e = e with { Hidden = prop.Value.GetBoolean() };
                        break;
                    case "fill": e = e with { Fill = Colour(prop.Value) }; break;
                    case "empty": e = e with { Empty = Colour(prop.Value) }; break;
                    case "fillEnd": e = e with { FillEnd = Colour(prop.Value) }; break;
                    case "damage": e = e with { Damage = Colour(prop.Value) }; break;
                    case "heal": e = e with { Heal = Colour(prop.Value) }; break;
                }
            }
            catch (InvalidOperationException)  // an invalid Unicode escape in a string: that field is dropped
            {
            }
        }
        return e;
    }

    private static float? Offset(JsonElement v) =>
        v.ValueKind == JsonValueKind.Number && v.TryGetSingle(out var f) && float.IsFinite(f) && Math.Abs(f) <= BarsOps.MoveMax
            ? (f == 0 ? 0f : f)
            : null;

    private static uint? Colour(JsonElement v) => v.ValueKind == JsonValueKind.String ? BarColors.Parse(v.GetString()) : null;

    private static BarOrder? ReadOrder(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 3) return null;
        Span<HudBar> a = stackalloc HudBar[3];
        var i = 0;
        foreach (var item in v.EnumerateArray())
        {
            var at = item.ValueKind == JsonValueKind.String ? Array.IndexOf(Names, item.GetString()) : -1;
            if (at < 0) return null;
            a[i++] = (HudBar)at;
        }
        var order = new BarOrder(a[0], a[1], a[2]);
        return order.IsPermutation ? order : null;
    }

    /// <summary>Writes the "bars" property when <paramref name="l"/> says anything; nothing when it is empty. Only fields that are set.</summary>
    public static void Write(Utf8JsonWriter json, BarsLayout l)
    {
        if (l.IsEmpty) return;
        json.WriteStartObject(Section);
        foreach (var bar in BarColors.Bars)
        {
            var e = l.Of(bar);
            if (e.IsEmpty) continue;
            json.WriteStartObject(Names[(int)bar]);
            if (e.Dx is { } dx) json.WriteNumber("dx", dx);
            if (e.Dy is { } dy) json.WriteNumber("dy", dy);
            if (e.Hidden is { } hidden) json.WriteBoolean("hidden", hidden);
            if (e.Fill is { } fill) json.WriteString("fill", BarColors.Format(fill));
            if (e.Empty is { } empty) json.WriteString("empty", BarColors.Format(empty));
            if (e.FillEnd is { } end) json.WriteString("fillEnd", BarColors.Format(end));
            if (e.Damage is { } damage) json.WriteString("damage", BarColors.Format(damage));
            if (e.Heal is { } heal) json.WriteString("heal", BarColors.Format(heal));
            json.WriteEndObject();
        }
        if (l.Order is { } order)
        {
            json.WriteStartArray("order");
            for (var i = 0; i < 3; i++) json.WriteStringValue(Names[(int)order.At(i)]);
            json.WriteEndArray();
        }
        if (l.Panel is { } panel) json.WriteString("panel", BarColors.Format(panel));
        if (l.StatusUp is { } up) json.WriteBoolean("statusUp", up);
        json.WriteEndObject();
    }
}

/// <summary>One bar's row of <c>set_bar_edits</c> (KilnUiPlayerBarEdit, 36 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeBarEdit
{
    public uint Bar, Flags;
    public float Dx, Dy;
    public uint Fill, Empty, FillEnd, Damage, Heal;
}

/// <summary>The layout of <c>set_bar_edits</c> (KilnUiPlayerBarsLayout, 8 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeBarsLayout
{
    public byte Order0, Order1, Order2, Flags;
    public uint Panel;
}

/// <summary>A layout as the native call takes it.</summary>
/// <param name="Edits">The rows, one for each bar that has anything set.</param>
/// <param name="Layout">The order, the panel's colour and the status list's direction; null when none is set.</param>
internal readonly record struct BarsNativePlan(NativeBarEdit[] Edits, NativeBarsLayout? Layout)
{
    // KILN_UI_PLAYERBAR_EDIT_*
    internal const uint Hidden = 1u << 0, FillSet = 1u << 1, EmptySet = 1u << 2, FillEndSet = 1u << 3, DamageSet = 1u << 4, HealSet = 1u << 5, PlaceSet = 1u << 6;
    // KILN_UI_PLAYERBARS_LAYOUT_*
    internal const uint PanelColorSet = 1u << 0, StatusUp = 1u << 1, OrderSet = 1u << 2, StatusSet = 1u << 3;

    /// <summary>Nothing to set: the call that drops Kiln's own set (count 0, no layout).</summary>
    public bool IsEmpty => Edits.Length == 0 && Layout is null;

    /// <summary>The call's arguments for <paramref name="l"/>: each field the layout sets gets its flag, each one it leaves out
    /// none (and its number 0, as the call asks).</summary>
    public static BarsNativePlan Of(BarsLayout l)
    {
        var rows = new List<NativeBarEdit>(3);
        foreach (var bar in BarColors.Bars)
        {
            var e = l.Of(bar);
            if (e.IsEmpty) continue;
            var row = new NativeBarEdit { Bar = (uint)bar };
            if (e.HasPlace)
            {
                row.Flags |= PlaceSet;
                row.Dx = e.Dx ?? 0;
                row.Dy = e.Dy ?? 0;
                if (e.Hidden == true) row.Flags |= Hidden;
            }
            if (e.Fill is { } fill) (row.Flags, row.Fill) = (row.Flags | FillSet, fill);
            if (e.Empty is { } empty) (row.Flags, row.Empty) = (row.Flags | EmptySet, empty);
            if (e.FillEnd is { } end) (row.Flags, row.FillEnd) = (row.Flags | FillEndSet, end);
            if (e.Damage is { } damage) (row.Flags, row.Damage) = (row.Flags | DamageSet, damage);
            if (e.Heal is { } heal) (row.Flags, row.Heal) = (row.Flags | HealSet, heal);
            rows.Add(row);
        }
        NativeBarsLayout? layout = null;
        if (l.Order is not null || l.Panel is not null || l.StatusUp is not null)
        {
            var n = new NativeBarsLayout();
            if (l.Order is { } order)
            {
                (n.Order0, n.Order1, n.Order2) = ((byte)order.First, (byte)order.Second, (byte)order.Third);
                n.Flags |= (byte)OrderSet;
            }
            if (l.Panel is { } panel)
            {
                n.Panel = panel;
                n.Flags |= (byte)PanelColorSet;
            }
            if (l.StatusUp is { } up) n.Flags |= (byte)(StatusSet | (up ? StatusUp : 0));
            layout = n;
        }
        return new BarsNativePlan([.. rows], layout);
    }
}
