// SPDX-License-Identifier: MIT
// What a named UI layout holds (Ui.Layouts; docs/kiln/ui.md "Your layouts"): places and sizes of mods' windows and screens, places,
// sizes and hidden of the HUD's pieces, and where the player's own bars sit. Never a colour, a text size, a look or a key. Plain
// values, no game: the file (UiLayoutFile.cs), the text code (UiLayoutCode.cs) and the running UI (UiLayouts.cs) all use this.
using System.Globalization;
using System.Text;

namespace Kiln;

/// <summary>A HUD piece in a layout.</summary>
/// <param name="Layout">Its place, size and whether it is hidden.</param>
/// <param name="Follow">For a part of the game's own HUD, whose place is a distance from the game's own: how much of a difference
/// in screen width that distance takes along (0: none; 0.5: the part was moved from the left third to the middle, or from the
/// middle to the right; 1: from the left to the right; negative the other way). So a part moved to the right edge of one display
/// is at the right edge of a wider one too.</param>
internal readonly record struct LayoutPiece(HudPanelLayout Layout, float Follow = 0);

/// <summary>Where one of the player's own bars sits: moved (UI units), hidden, and <see cref="LayoutPiece.Follow"/>.</summary>
internal readonly record struct BarPlace(float Dx, float Dy, bool Hidden, float Follow = 0);

/// <summary>Where the player's own bars sit, without their colours (a layout is places only).</summary>
internal sealed record BarsPlace(BarPlace Health, BarPlace Mana, BarPlace Stamina, BarOrder Order, bool StatusUp)
{
    public BarPlace Of(HudBar bar) => bar switch { HudBar.Health => Health, HudBar.Mana => Mana, _ => Stamina };

    public BarsPlace With(HudBar bar, BarPlace place) => bar switch
    {
        HudBar.Health => this with { Health = place },
        HudBar.Mana => this with { Mana = place },
        _ => this with { Stamina = place },
    };

    public static readonly BarsPlace None = new(default, default, default, BarOrder.Default, false);

    public static BarsPlace From(BarsLayout l)
    {
        static BarPlace Place(BarEdit e) => new(e.X, e.Y, e.Hidden == true);
        return new(Place(l.Health), Place(l.Mana), Place(l.Stamina), l.EffectiveOrder, l.StatusUp == true);
    }

    /// <summary><paramref name="l"/> with its bars at these places; its colours stay.</summary>
    public BarsLayout Over(BarsLayout l)
    {
        foreach (var bar in BarColors.Bars)
        {
            var p = Of(bar);
            l = BarsOps.SetHidden(BarsOps.Move(l, bar, p.Dx, p.Dy), bar, p.Hidden);
        }
        return BarsOps.SetStatusUp(l with { Order = Order == BarOrder.Default ? null : Order }, StatusUp);
    }

    /// <summary>Every number is one a layout can hold.</summary>
    public bool IsValid => Order.IsPermutation && BarColors.Bars.All(b => Of(b) is var p && float.IsFinite(p.Dx) && float.IsFinite(p.Dy) &&
        MathF.Abs(p.Dx) <= BarsOps.MoveMax && MathF.Abs(p.Dy) <= BarsOps.MoveMax && UiLayoutData.IsFollow(p.Follow));
}

/// <summary>One layout. Never changed after it is made.</summary>
internal sealed record UiLayoutData
{
    /// <summary>The most characters of a name.</summary>
    internal const int MaxName = 40;

    /// <summary>The widest display a layout can name, in <see cref="Width"/>'s units (a row of several is less).</summary>
    internal const float MaxWidth = 60000;

    /// <summary>What the player called it (<see cref="CleanName"/>).</summary>
    public required string Name { get; init; }

    /// <summary>The width of the display it was made on, in units of a 1080-high screen (1920 for 16:9); 0: not known.</summary>
    public float Width { get; init; }

    /// <summary>The windows and screens. Null: nothing remembered, so at the mod's own place (only in what Undo keeps).</summary>
    public IReadOnlyDictionary<(string Mod, bool Window, string Id), UiPlacements.Entry?> Windows { get; init; } =
        new Dictionary<(string Mod, bool Window, string Id), UiPlacements.Entry?>();

    /// <summary>The HUD's pieces: mods' panels, the game's own parts and the shared line boxes. Null: where it belongs.</summary>
    public IReadOnlyDictionary<HudPanelKey, LayoutPiece?> Pieces { get; init; } = new Dictionary<HudPanelKey, LayoutPiece?>();

    /// <summary>The player's own bars; null: the layout says nothing about them.</summary>
    public BarsPlace? Bars { get; init; }

    internal static bool IsFollow(float f) => f is >= -1 and <= 1;

    /// <summary>The bars that are not where the game puts them.</summary>
    public IEnumerable<HudBar> ChangedBars => Bars is not { } b ? [] : BarColors.Bars.Where(x => b.Of(x) is not { Dx: 0, Dy: 0, Hidden: false });

    /// <summary>How many HUD pieces it moves, sizes or hides (the ones it leaves where they belong are not counted).</summary>
    public int PieceCount => Pieces.Count(p => p.Value is not null) + ChangedBars.Count();

    /// <summary>The mods it names, without Kiln and the game's own parts.</summary>
    public IReadOnlyList<string> Mods =>
        [.. Windows.Keys.Select(k => k.Mod).Concat(Pieces.Where(p => p.Value is not null).Select(p => p.Key.Mod))
            .Where(m => m is not ("kiln" or "@kiln")).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>A name as Kiln keeps it: one line, no control or invisible characters, no space at the ends, at most
    /// <see cref="MaxName"/> characters. Null when nothing is left.</summary>
    public static string? CleanName(string? name)
    {
        if (name is null) return null;
        var b = new StringBuilder(MaxName);
        var space = false;
        // a longer text than any name is not read to its end
        foreach (var rune in name.AsSpan(0, Math.Min(name.Length, 1024)).EnumerateRunes())
        {
            if (rune == Rune.ReplacementChar) continue;  // also half a surrogate pair
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune))
            {
                space = b.Length > 0;
                continue;
            }
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) continue;
            if (b.Length + (space ? 1 : 0) + rune.Utf16SequenceLength > MaxName) break;
            if (space) b.Append(' ');
            space = false;
            b.Append(rune.ToString());
        }
        return b.Length == 0 ? null : b.ToString();
    }

    /// <summary>The same name (case does not count).</summary>
    public static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The layout for a display <paramref name="width"/> wide (<see cref="Width"/>'s units; 0: not known, nothing
    /// changes): the game's parts and the bars keep to the side of the screen they were put on.</summary>
    public UiLayoutData For(float width)
    {
        var more = width - Width;
        if (!(width > 0) || !(Width > 0) || !float.IsFinite(more) || MathF.Abs(more) < 1) return this;
        var bars = Bars;
        if (bars is not null)
            foreach (var bar in BarColors.Bars)
                if (bars.Of(bar) is { Follow: not 0 } p) bars = bars.With(bar, p with { Dx = Shift(p.Dx, p.Follow) });
        return this with
        {
            Width = width,
            Bars = bars,
            Pieces = Pieces.ToDictionary(p => p.Key, p => p.Value is { Follow: not 0 } v
                ? v with { Layout = v.Layout with { OffsetX = Shift(v.Layout.OffsetX, v.Follow) } } : p.Value),
        };

        float Shift(float x, float follow) => Math.Clamp(x + more * follow, -GameHudPartsPlan.MoveMax, GameHudPartsPlan.MoveMax);
    }
}
