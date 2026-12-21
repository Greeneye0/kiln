// SPDX-License-Identifier: MIT
// The game-look UI's foundation for mods and Kiln's own pages (kiln.ui.theme, ThemeNative.cs): the design tokens, the one
// UI scale, the design's type scale, the game's own UI art by its configuration's field names, nine-slice and tinted
// drawing, and the game's UI sounds. Experimental (KILNX033) while the redesign lands in 0.2.0-dev.32.2.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

#pragma warning disable KILNX033 // this file defines the experimental surface

namespace Kiln;

/// <summary>A colour token of Kiln's game look (<see cref="UiTokens"/>). The design's values: opaque reading surfaces,
/// ivory type, gold for focus and selection, ember for Kiln's own small marks.</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public enum UiToken
{
    /// <summary>Names, actions and body text.</summary>
    Ink = 0,
    /// <summary>Descriptions and captions.</summary>
    Sub = 1,
    /// <summary>Secondary metadata and idle tabs.</summary>
    Muted = 2,
    /// <summary>The reading surface of panels and windows.</summary>
    Panel = 3,
    /// <summary>A darker surface.</summary>
    PanelDark = 4,
    /// <summary>A list's surface, the top of its gradient.</summary>
    ListTop = 5,
    /// <summary>A list's surface, the bottom of its gradient.</summary>
    ListBottom = 6,
    /// <summary>Sunken controls: text fields and drop-downs.</summary>
    Field = 7,
    /// <summary>Scroll rails and the section rail.</summary>
    Rail = 8,
    /// <summary>The header and the hint bar.</summary>
    Bar = 9,
    /// <summary>A panel's border.</summary>
    Edge = 10,
    /// <summary>A sunken control's border.</summary>
    FieldEdge = 11,
    /// <summary>Separators and row lines.</summary>
    Rule = 12,
    /// <summary>A hovered row.</summary>
    Hover = 13,
    /// <summary>A hovered control.</summary>
    HoverControl = 14,
    /// <summary>A selected row's band.</summary>
    Selected = 15,
    /// <summary>A selected row's left bar.</summary>
    SelectedBar = 16,
    /// <summary>The frames' ornament gold.</summary>
    Trim = 17,
    /// <summary>The focus outline.</summary>
    Gold = 18,
    /// <summary>The chosen tab's rule.</summary>
    TabRule = 19,
    /// <summary>A focused row's cream fill (controller focus).</summary>
    FocusFill = 20,
    /// <summary>Text on the focus fill.</summary>
    FocusInk = 21,
    /// <summary>Secondary text on the focus fill.</summary>
    FocusSub = 22,
    /// <summary>Kiln's signature colour, for small origin marks only.</summary>
    Ember = 23,
    /// <summary>Success.</summary>
    Ok = 24,
    /// <summary>Information.</summary>
    Info = 25,
    /// <summary>Warning.</summary>
    Warn = 26,
    /// <summary>Failure.</summary>
    Bad = 27,
    /// <summary>The panels' faint ring pattern.</summary>
    Pattern = 28,
    /// <summary>A button's label.</summary>
    ButtonLabel = 29,
    /// <summary>A destructive button's label.</summary>
    DestructiveLabel = 30,
    /// <summary>The destructive tint.</summary>
    Destructive = 31,
    /// <summary>Local dimming behind a confirmation.</summary>
    Scrim = 32,
    /// <summary>Tooltips and pop-ups.</summary>
    Tooltip = 33,
    /// <summary>A tooltip's border.</summary>
    TooltipEdge = 34,
    /// <summary>A key cap.</summary>
    Keycap = 35,
    /// <summary>A key cap's legend.</summary>
    KeycapInk = 36,
    /// <summary>A key cap's lower edge.</summary>
    KeycapShade = 37,
    /// <summary>Gold captions over a detail.</summary>
    CaptionGold = 38,
    /// <summary>A slider's filled track.</summary>
    SliderFill = 39,
    /// <summary>Placeholder text.</summary>
    Placeholder = 40,
    /// <summary>The divider rule's warm end.</summary>
    Divider = 41,
    /// <summary>A toast's surface.</summary>
    Toast = 42,
    /// <summary>A toast's border.</summary>
    ToastEdge = 43,
    /// <summary>A state badge's ground.</summary>
    Badge = 44,
    /// <summary>The flat scroll thumb drawn when the game's art is missing.</summary>
    ScrollThumb = 45,
}

/// <summary>A size of Kiln's game look in UI units (pixels at 1920x1080 and scale 1; times <see cref="UiScaleInfo.Scale"/>
/// on screen).</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public enum UiMetric
{
    /// <summary>The spacing scale's first step: 4.</summary>
    Space1 = 0,
    /// <summary>8.</summary>
    Space2 = 1,
    /// <summary>12.</summary>
    Space3 = 2,
    /// <summary>16.</summary>
    Space4 = 3,
    /// <summary>24.</summary>
    Space5 = 4,
    /// <summary>32.</summary>
    Space6 = 5,
    /// <summary>A main panel's inner padding: 32.</summary>
    PanelPadding = 6,
    /// <summary>Between content panes: 22.</summary>
    Gutter = 7,
    /// <summary>After the section rail: 30.</summary>
    RailGap = 8,
    /// <summary>The full-screen shell's outer inset: 72.</summary>
    OuterInset = 9,
    /// <summary>The section rail's width: 254.</summary>
    SidebarWidth = 10,
    /// <summary>A rail row: 66.</summary>
    SidebarRow = 11,
    /// <summary>A library row: 82.</summary>
    LibraryRow = 12,
    /// <summary>A settings row: 78.</summary>
    PropertyRow = 13,
    /// <summary>The shell's header: 112.</summary>
    HeaderHeight = 14,
    /// <summary>The hint bar: 84.</summary>
    FooterHeight = 15,
    /// <summary>A text field or drop-down: 47.</summary>
    ControlHeight = 16,
    /// <summary>A button: 49.</summary>
    ButtonHeight = 17,
    /// <summary>The focus outline's width: 2.</summary>
    FocusWidth = 18,
    /// <summary>The focus outline's gap to the control: 3.</summary>
    FocusOffset = 19,
    /// <summary>Key caps' corner radius: 3.</summary>
    KeycapRadius = 20,
    /// <summary>Controls' and panels' corner radius: 0 (square).</summary>
    CornerRadius = 21,
    /// <summary>The shortest scroll thumb: 36.</summary>
    ScrollMinThumb = 22,
    /// <summary>A scrolled list's fade at a cut edge: 17.</summary>
    CutFade = 23,
    /// <summary>A mod's icon in lists: 56.</summary>
    ListIcon = 24,
    /// <summary>The textured scroll rail's width: 25.</summary>
    ScrollbarWidth = 25,
    /// <summary>The ornamented frame's drawn border: 35.</summary>
    FrameEdge = 26,
    /// <summary>A button's drawn end caps: 25.</summary>
    ButtonEdge = 27,
    /// <summary>A selected row's left bar: 3.</summary>
    SelectedBar = 28,
    /// <summary>The bounded work area on wide screens: 1992.</summary>
    WorkMaxWidth = 29,
    /// <summary>Rules: 1.</summary>
    Hairline = 30,
}

/// <summary>A motion token: durations in milliseconds, travel in UI units. With the player's reduced motion every
/// duration and travel is 0 (cooldowns stay).</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public enum UiMotion
{
    /// <summary>The shell opens: 220 ms.</summary>
    OpenMs = 0,
    /// <summary>The shell closes: 150 ms.</summary>
    CloseMs = 1,
    /// <summary>A section's content settles: 140 ms.</summary>
    SectionMs = 2,
    /// <summary>Hover highlight: 100 ms.</summary>
    HoverMs = 3,
    /// <summary>Press: 70 ms.</summary>
    PressMs = 4,
    /// <summary>A notice enters: 160 ms.</summary>
    NoticeInMs = 5,
    /// <summary>A notice stays: 4800 ms.</summary>
    NoticeHoldMs = 6,
    /// <summary>A notice fades out: 200 ms.</summary>
    NoticeOutMs = 7,
    /// <summary>The hover sound's cooldown: 1000 ms.</summary>
    HoverSoundMs = 8,
    /// <summary>The shell rises 6 units as it opens.</summary>
    OpenTravel = 9,
    /// <summary>A section's content moves 6 units sideways.</summary>
    SectionTravel = 10,
    /// <summary>A press moves 1 unit.</summary>
    PressTravel = 11,
    /// <summary>A notice leaving moves 7 units up.</summary>
    NoticeTravel = 12,
}

/// <summary>An easing curve of Kiln's game look (<see cref="UiTokens.Ease"/>).</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public enum UiEase
{
    /// <summary>Entrances and section changes: cubic-bezier(.2, .75, .22, 1).</summary>
    Standard = 0,
    /// <summary>Leaving: ease-in.</summary>
    Close = 1,
    /// <summary>Linear.</summary>
    Linear = 2,
    /// <summary>Hover and press: ease.</summary>
    Press = 3,
}

/// <summary>A face of the game's UI font (Harmonique Display).</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public enum UiFace
{
    /// <summary>Regular.</summary>
    Regular = 0,
    /// <summary>Bold.</summary>
    Bold = 1,
    /// <summary>Italic.</summary>
    Italic = 2,
    /// <summary>Bold italic.</summary>
    BoldItalic = 3,
}

/// <summary>A type style of Kiln's type scale (one of the <c>GameTextStyle.Ui*</c> styles).</summary>
/// <param name="Size">Its size in UI units at text scale 1.</param>
/// <param name="Tracking">Its letter spacing, in em.</param>
/// <param name="LineHeight">Its line advance, times the size.</param>
/// <param name="Face">The game font's face.</param>
/// <param name="Uppercase">Drawn in capitals.</param>
/// <param name="Color">The colour token of its text.</param>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public readonly record struct UiTypeToken(float Size, float Tracking, float LineHeight, UiFace Face, bool Uppercase, UiToken Color);

/// <summary>The tokens in effect: Kiln's design with the player's text scale and motion setting, and inside a draw
/// callback a <see cref="UiDraw.TokenOverride"/> in force. A snapshot; ask again for changes.</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public sealed unsafe class UiTokens
{
    private readonly ThemeNative.Tokens _t;

    internal UiTokens(in ThemeNative.Tokens t) => _t = t;

    // A span over this object's own bytes, by reference (the GC tracks it): not a pointer out of a fixed block, which stops
    // pinning the object when the block ends.
    internal ReadOnlySpan<byte> Bytes => MemoryMarshal.AsBytes(new ReadOnlySpan<ThemeNative.Tokens>(in _t));

    /// <summary>A colour token.</summary>
    public Color this[UiToken token]
    {
        get
        {
            var i = (int)token;
            if ((uint)i >= ThemeNative.Colors) return default;
            fixed (ThemeNative.Tokens* p = &_t) return Color.FromRgba(p->Colors[i]);
        }
    }

    /// <summary>The type style of one of Kiln's text styles (<c>GameTextStyle.UiScreenTitle</c> to
    /// <c>GameTextStyle.UiPlaceholder</c>); default for any other style.</summary>
    public UiTypeToken TypeOf(GameTextStyle style)
    {
        var i = (int)style - UiGameLook.FirstTypeStyle;
        if (i < 0 || i >= ThemeNative.TypeStyles) return default;
        fixed (ThemeNative.Tokens* p = &_t)
        {
            var t = ((ThemeNative.TypeToken*)p->Type)[i];
            return new UiTypeToken(t.Size, t.Tracking, t.LineHeight, (UiFace)t.Face, t.Uppercase != 0, (UiToken)t.Color);
        }
    }

    /// <summary>A size in UI units.</summary>
    public float Metric(UiMetric metric)
    {
        var i = (int)metric;
        if ((uint)i >= ThemeNative.Metrics) return 0;
        fixed (ThemeNative.Tokens* p = &_t) return p->Metrics[i];
    }

    /// <summary>A motion token: milliseconds or UI units.</summary>
    public float Motion(UiMotion motion)
    {
        var i = (int)motion;
        if ((uint)i >= ThemeNative.Motions) return 0;
        fixed (ThemeNative.Tokens* p = &_t) return p->Motion[i];
    }

    /// <summary>The eased progress (0 to 1) of a transition <paramref name="elapsedMs"/> into <paramref name="durationMs"/>
    /// on <paramref name="ease"/>'s curve; 1 when the duration is 0 (reduced motion).</summary>
    public float Ease(UiEase ease, float elapsedMs, float durationMs)
    {
        if (!(durationMs > 0)) return 1;
        var e = Math.Clamp((int)ease, 0, 3);
        fixed (ThemeNative.Tokens* p = &_t)
            return UiGameLook.Bezier(p->Easing[e * 4], p->Easing[e * 4 + 1], p->Easing[e * 4 + 2], p->Easing[e * 4 + 3],
                Math.Clamp(elapsedMs / durationMs, 0, 1));
    }

    /// <summary>The player's text-scale step: 0.8, 1.0, 1.2 or 1.4. It multiplies every type size.</summary>
    public float TextScale => _t.TextScale;

    /// <summary>The player turned animation off: draw changes at once.</summary>
    public bool ReducedMotion => (_t.Flags & 1) != 0;

    /// <summary>The player turned Kiln's UI sounds off.</summary>
    public bool SoundsOff => (_t.Flags & 2) != 0;

    /// <summary>A <see cref="UiDraw.TokenOverride"/> is in effect.</summary>
    public bool Overridden => (_t.Flags & 4) != 0;

    /// <summary>Changes whenever the player's settings change.</summary>
    public uint Revision => _t.Revision;
}

/// <summary>Token changes for <see cref="UiDraw.TokenOverride"/>: only what is set here changes; the rest stays.</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public sealed unsafe class UiTokenOverride
{
    internal ThemeNative.Override Native;

    /// <summary>An empty override.</summary>
    public UiTokenOverride() => Native.Size = (uint)sizeof(ThemeNative.Override);

    /// <summary>Sets a colour token.</summary>
    /// <returns>This override, to chain calls.</returns>
    /// <seealso cref="TryGetColor"/>
    public UiTokenOverride SetColor(UiToken token, Color color)
    {
        var i = (int)token;
        if ((uint)i >= ThemeNative.Colors) return this;
        Native.ColorMask |= 1ul << i;
        Native.Colors[i] = color.Rgba;
        return this;
    }

    /// <summary>Sets one of Kiln's type styles (<c>GameTextStyle.Ui*</c>); other styles are ignored.</summary>
    /// <returns>This override, to chain calls.</returns>
    /// <seealso cref="TryGetType"/>
    public UiTokenOverride SetType(GameTextStyle style, UiTypeToken type)
    {
        var i = (int)style - UiGameLook.FirstTypeStyle;
        if (i < 0 || i >= ThemeNative.TypeStyles) return this;
        Native.TypeMask |= 1u << i;
        fixed (byte* p = Native.Type)
            ((ThemeNative.TypeToken*)p)[i] = new ThemeNative.TypeToken
            {
                Size = type.Size, Tracking = type.Tracking, LineHeight = type.LineHeight, Face = (byte)type.Face,
                Uppercase = type.Uppercase ? (byte)1 : (byte)0, Color = (byte)type.Color,
            };
        return this;
    }

    /// <summary>Sets a size, in UI units (0 or more).</summary>
    /// <returns>This override, to chain calls.</returns>
    /// <seealso cref="TryGetMetric"/>
    public UiTokenOverride SetMetric(UiMetric metric, float units)
    {
        var i = (int)metric;
        if ((uint)i >= ThemeNative.Metrics) return this;
        Native.MetricMask |= 1u << i;
        Native.Metrics[i] = units;
        return this;
    }

    /// <summary>Sets a motion token. The player's reduced motion still wins.</summary>
    /// <returns>This override, to chain calls.</returns>
    /// <seealso cref="TryGetMotion"/>
    public UiTokenOverride SetMotion(UiMotion motion, float value)
    {
        var i = (int)motion;
        if ((uint)i >= ThemeNative.Motions) return this;
        Native.MotionMask |= 1u << i;
        Native.Motion[i] = value;
        return this;
    }

    // ---- reading this override back (since 1.0): what each Set put in it, not the tokens in effect (UiGameLook.Tokens) ----

    /// <summary>The colour <see cref="SetColor"/> gave <paramref name="token"/> in this override, the last one set. False when
    /// this override sets none for it (the token keeps Kiln's design there), or for a token outside Kiln's list. It reads this
    /// object only, as <see cref="SetColor"/> writes it: any thread, one at a time with the setters; a late call of a mod that has
    /// unloaded reads it as well (nothing of Kiln's is asked or changed). Since 1.0.</summary>
    /// <seealso cref="SetColor"/>
    public bool TryGetColor(UiToken token, out Color color)
    {
        var i = (int)token;
        if ((uint)i >= ThemeNative.Colors || (Native.ColorMask & (1ul << i)) == 0)
        {
            color = default;
            return false;
        }
        color = Color.FromRgba(Native.Colors[i]);
        return true;
    }

    /// <summary>The type <see cref="SetType"/> gave <paramref name="style"/> in this override, the last one set. False when this
    /// override sets none for it, or for a style that is not one of Kiln's (<c>GameTextStyle.Ui*</c>, which SetType ignores).
    /// Any thread, and a late call, as <see cref="TryGetColor"/>. Since 1.0.</summary>
    /// <seealso cref="SetType"/>
    public bool TryGetType(GameTextStyle style, out UiTypeToken type)
    {
        var i = (int)style - UiGameLook.FirstTypeStyle;
        if (i < 0 || i >= ThemeNative.TypeStyles || (Native.TypeMask & (1u << i)) == 0)
        {
            type = default;
            return false;
        }
        ThemeNative.TypeToken t;
        fixed (byte* p = Native.Type) t = ((ThemeNative.TypeToken*)p)[i];
        type = new UiTypeToken(t.Size, t.Tracking, t.LineHeight, (UiFace)t.Face, t.Uppercase != 0, (UiToken)t.Color);
        return true;
    }

    /// <summary>The size <see cref="SetMetric"/> gave <paramref name="metric"/> in this override, in UI units, the last one set.
    /// False when this override sets none for it, or for a metric outside Kiln's list. Any thread, and a late call, as
    /// <see cref="TryGetColor"/>. Since 1.0.</summary>
    /// <seealso cref="SetMetric"/>
    public bool TryGetMetric(UiMetric metric, out float units)
    {
        var i = (int)metric;
        if ((uint)i >= ThemeNative.Metrics || (Native.MetricMask & (1u << i)) == 0)
        {
            units = 0;
            return false;
        }
        units = Native.Metrics[i];
        return true;
    }

    /// <summary>The value <see cref="SetMotion"/> gave <paramref name="motion"/> in this override, the last one set (the player's
    /// reduced motion still wins when it is drawn). False when this override sets none for it, or for a motion outside Kiln's
    /// list. Any thread, and a late call, as <see cref="TryGetColor"/>. Since 1.0.</summary>
    /// <seealso cref="SetMotion"/>
    public bool TryGetMotion(UiMotion motion, out float value)
    {
        var i = (int)motion;
        if ((uint)i >= ThemeNative.Motions || (Native.MotionMask & (1u << i)) == 0)
        {
            value = 0;
            return false;
        }
        value = Native.Motion[i];
        return true;
    }
}

/// <summary>The one UI scale of Kiln's game look (<see cref="UiGameLook.Scale"/>).</summary>
/// <param name="Scale">Pixels per UI unit: the game's pixels per unit times the player's Kiln size.</param>
/// <param name="PixelsPerUnit">The game's own pixels per UI unit (its 1920x1080 canvas and UI-scale setting).</param>
/// <param name="GameScale">The game's UI-scale setting as a factor (above 1: the game draws its UI larger).</param>
/// <param name="PlayerScale">Kiln's own size setting.</param>
/// <param name="TextScale">The player's text-scale step.</param>
/// <param name="CanvasWidth">The game's canvas width in UI units.</param>
/// <param name="CanvasHeight">The game's canvas height in UI units.</param>
/// <param name="FromGame">True when read from the game's UI this second; false: min(width / 1920, height / 1080).</param>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public readonly record struct UiScaleInfo(float Scale, float PixelsPerUnit, float GameScale, float PlayerScale, float TextScale,
    float CanvasWidth, float CanvasHeight, bool FromGame);

/// <summary>Kiln's names for the game's UI art (<see cref="UiGameLook.Art"/>); <see cref="UiGameLook.ArtAt"/> takes any other
/// field of the game's UI configuration.</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public enum UiArt
{
    /// <summary>The ornamented gold frame with corner rings (a detail pane, a dialog).</summary>
    FrameFull = 0,
    /// <summary>Gold lines at the top and bottom.</summary>
    Frame = 1,
    /// <summary>A thin gold frame.</summary>
    FrameSimple = 2,
    /// <summary>A minimal top and bottom rule.</summary>
    FrameMinimal = 3,
    /// <summary>A panel's body (white mask).</summary>
    PanelShape = 4,
    /// <summary>The body under <see cref="FrameFull"/> (white mask).</summary>
    PanelShapeFull = 5,
    /// <summary>The panels' ring pattern (white mask).</summary>
    PanelPattern = 6,
    /// <summary>The main action's stone.</summary>
    Button = 7,
    /// <summary>A button's hover and focus glow (white mask).</summary>
    ButtonGlow = 8,
    /// <summary>The main action's gold trim (white mask, tint <see cref="UiToken.Trim"/>).</summary>
    ButtonOrnament = 9,
    /// <summary>The destructive stone.</summary>
    ButtonDestructive = 10,
    /// <summary>The square-ended secondary stone.</summary>
    ButtonPlain = 11,
    /// <summary>Its glow (white mask).</summary>
    ButtonPlainGlow = 12,
    /// <summary>Its destructive variant.</summary>
    ButtonPlainDestructive = 13,
    /// <summary>The switch, on.</summary>
    ToggleOn = 14,
    /// <summary>The switch, off.</summary>
    ToggleOff = 15,
    /// <summary>The switch's focus glow.</summary>
    ToggleGlow = 16,
    /// <summary>A slider's knob.</summary>
    SliderKnob = 17,
    /// <summary>A slider's value line.</summary>
    SliderLine = 18,
    /// <summary>The gold scroll thumb.</summary>
    ScrollThumb = 19,
    /// <summary>The dark scroll rail with end caps.</summary>
    ScrollTrack = 20,
    /// <summary>The active tab's glow.</summary>
    TabGlow = 21,
    /// <summary>The top tab bar's band.</summary>
    TabBand = 22,
    /// <summary>The selected entry band (white mask).</summary>
    RowBand = 23,
    /// <summary>A left-to-right fade (white mask).</summary>
    GradientRight = 24,
    /// <summary>A top-to-bottom fade (white mask).</summary>
    GradientBottom = 25,
    /// <summary>An inner glow box (white mask).</summary>
    InnerGlow = 26,
    /// <summary>A small glow box (white mask).</summary>
    GlowSmall = 27,
    /// <summary>A large glow box (white mask).</summary>
    GlowLarge = 28,
    /// <summary>A section divider.</summary>
    Separator = 29,
    /// <summary>A divider heavy on the left.</summary>
    SeparatorLeft = 30,
    /// <summary>A hairline.</summary>
    Hairline = 31,
    /// <summary>A vertical hairline.</summary>
    HairlineVertical = 32,
    /// <summary>A chip or key cap (white mask).</summary>
    RoundedBox = 33,
    /// <summary>A chip's outline (white mask).</summary>
    RoundedOutline = 34,
    /// <summary>A dot (white mask).</summary>
    Circle = 35,
    /// <summary>A ring (white mask).</summary>
    CircleOutline = 36,
    /// <summary>A diamond (white mask).</summary>
    Diamond = 37,
    /// <summary>A triangle (white mask).</summary>
    Triangle = 38,
    /// <summary>A soft round glow (white mask).</summary>
    SoftGlow = 39,
    /// <summary>An item slot (white mask).</summary>
    Slot = 40,
    /// <summary>An item slot's outline (white mask).</summary>
    SlotOutline = 41,
    /// <summary>A card (white mask).</summary>
    Card = 42,
    /// <summary>A card's focus outline (white mask).</summary>
    CardOutline = 43,
    /// <summary>A screen title's band.</summary>
    Headline = 44,
    /// <summary>A progress bar's track.</summary>
    ProgressTrack = 45,
    /// <summary>A progress bar's fill.</summary>
    ProgressBar = 46,
    /// <summary>The hold-to-confirm ring's track.</summary>
    HoldRing = 47,
    /// <summary>The hold-to-confirm ring's fill.</summary>
    HoldFill = 48,
    /// <summary>The attention marker.</summary>
    Attention = 49,
}

/// <summary>Where a piece of the game's art is (<see cref="UiGameArt.State"/>).</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public enum UiArtState
{
    /// <summary>Not in the game's data on this build (or no such field): draw the flat fallback.</summary>
    Missing = 0,
    /// <summary>Being read and uploaded: the first frames after the first ask.</summary>
    Loading = 1,
    /// <summary>Drawable.</summary>
    Ready = 2,
    /// <summary>Found but not decodable or uploadable (kiln.log says why): draw the flat fallback. A failure for now (no
    /// room for another picture, a texture the game's files cannot give yet) is read again when asked later.</summary>
    Failed = 3,
}

/// <summary>One of the game's UI textures, read from the player's own game files at run time (<see cref="UiGameLook.Art"/>,
/// <see cref="UiGameLook.ArtAt"/>). Kiln owns it for the session; draw it with <see cref="UiDraw.NineSlice"/>.</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public sealed class UiGameArt
{
    internal ulong Handle;

    /// <summary>The field of the game's UI configuration it comes from.</summary>
    public string Path { get; internal init; } = "";

    /// <summary>Whether it draws now.</summary>
    public UiArtState State { get; internal init; }

    /// <summary>Its width in pixels (when ready).</summary>
    public int Width { get; internal init; }

    /// <summary>Its height in pixels (when ready).</summary>
    public int Height { get; internal init; }

    /// <summary>The configuration's nine-slice border, left, top, right and bottom, as fractions of the texture; all 0 for a
    /// plain texture.</summary>
    public (float Left, float Top, float Right, float Bottom) Border { get; internal init; }

    private UiImage? _image;

    /// <summary>The picture as an image, for every place that takes one: a list row's or a card's icon
    /// (<see cref="UiRowContent.Icon"/>, <see cref="UiCardContent.Image"/>), a HUD line's (<see cref="HudLine.Icon"/>),
    /// <see cref="UiDraw.Image(UiImage, float, float)"/>. Null until <see cref="State"/> is <see cref="UiArtState.Ready"/>
    /// (ask again each frame). Kiln's, shared for the session: its <see cref="UiImage.Dispose"/> does nothing. Drawn as it
    /// is: most of the game's icons are white masks, which read on Kiln's dark rows; for a tinted one draw it with
    /// <see cref="UiDraw.NineSlice"/> or <see cref="UiKit.Icon"/>. Since 0.2.0-dev.32.9.</summary>
    public UiImage? Image => Handle == 0 ? null : _image ??= new UiImage { Handle = Handle, Width = Width, Height = Height, KilnOwned = true };
}

/// <summary>How <see cref="UiDraw.NineSlice"/> and <see cref="UiDraw.NineSliceImage"/> cut and draw an image.</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public sealed class UiNineSliceOptions
{
    /// <summary>Where the source is cut, as fractions of the source: left, top, right, bottom. All 0: the game art's own
    /// border (for <see cref="UiGameArt"/>), else one stretched piece.</summary>
    public (float Left, float Top, float Right, float Bottom) Border { get; init; }

    /// <summary>How thick each border is drawn, in pixels. All 0: the source's pixels times <see cref="Scale"/>. Borders
    /// thicker than the rectangle shrink together.</summary>
    public (float Left, float Top, float Right, float Bottom) Edge { get; init; }

    /// <summary>With no <see cref="Edge"/>: drawn pixels per source pixel (0 = 1).</summary>
    public float Scale { get; init; }

    /// <summary>Only the border: a frame over something else.</summary>
    public bool NoCenter { get; init; }

    /// <summary>One piece, ignoring any border: a tinted mask, a gradient, a glow.</summary>
    public bool Stretch { get; init; }

    /// <summary>Mirrored left to right.</summary>
    public bool FlipX { get; init; }

    /// <summary>Mirrored top to bottom.</summary>
    public bool FlipY { get; init; }

    /// <summary>The source rectangle in the image, 0 to 1 (all 0: the whole image).</summary>
    public (float U0, float V0, float U1, float V1) Source { get; init; }
}

/// <summary>One of the game's own UI sounds (<see cref="UiGameLook.PlaySound"/>).</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public enum UiSound
{
    /// <summary>The pointer reaches a control (1 s cooldown, as the game).</summary>
    Hover = 0,
    /// <summary>Keyboard or controller focus moves.</summary>
    Focus = 1,
    /// <summary>A press.</summary>
    Click = 2,
    /// <summary>An activation or a confirmation.</summary>
    Confirm = 3,
    /// <summary>One level back.</summary>
    Back = 4,
    /// <summary>A cancel.</summary>
    Cancel = 5,
    /// <summary>Denied input.</summary>
    Error = 6,
    /// <summary>The shell or a window opens.</summary>
    Open = 7,
    /// <summary>The shell or a window closes.</summary>
    Close = 8,
    /// <summary>A section or tab changes.</summary>
    Tab = 9,
    /// <summary>Focus enters a neighbouring pane, a record is selected.</summary>
    Pane = 10,
    /// <summary>A switch flips.</summary>
    Toggle = 11,
    /// <summary>A slider step.</summary>
    Slider = 12,
    /// <summary>A notice.</summary>
    Notice = 13,
    /// <summary>A character typed with the controller.</summary>
    TextEnter = 14,
    /// <summary>A character deleted.</summary>
    TextDelete = 15,
    /// <summary>A side panel slides in.</summary>
    SideIn = 16,
    /// <summary>A side panel slides out.</summary>
    SideOut = 17,
}

/// <summary>A controller family whose button pictures <see cref="UiGameLook.PadGlyph"/> draws.</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public enum UiPadFamily
{
    /// <summary>The family Kiln's hints draw now: the player's controller glyph setting (Settings &gt; Kiln). Kiln does
    /// not detect the controller's family yet, so the setting's Automatic draws Xbox.</summary>
    Current = 0,
    /// <summary>Xbox: A, B, X, Y, LB, RB.</summary>
    Xbox = 1,
    /// <summary>PlayStation: Cross, Circle, Square, Triangle, L1, R1.</summary>
    PlayStation = 2,
    /// <summary>Nintendo Switch.</summary>
    Switch = 3,
}

/// <summary>A controller button by its position, as the game names them (<see cref="UiGameLook.PadGlyph"/>).</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public enum UiPadButton
{
    /// <summary>A / Cross: confirm.</summary>
    FaceBottom = 0,
    /// <summary>B / Circle: back.</summary>
    FaceRight = 1,
    /// <summary>X / Square: the alternate action.</summary>
    FaceLeft = 2,
    /// <summary>Y / Triangle: search.</summary>
    FaceTop = 3,
    /// <summary>LB / L1: the previous section.</summary>
    ShoulderLeft = 4,
    /// <summary>RB / R1: the next section.</summary>
    ShoulderRight = 5,
    /// <summary>LT / L2.</summary>
    TriggerLeft = 6,
    /// <summary>RT / R2.</summary>
    TriggerRight = 7,
    /// <summary>View / Create.</summary>
    View = 8,
    /// <summary>Menu / Options.</summary>
    Menu = 9,
    /// <summary>The d-pad.</summary>
    Dpad = 10,
    /// <summary>The d-pad, up.</summary>
    DpadUp = 11,
    /// <summary>The d-pad, down.</summary>
    DpadDown = 12,
    /// <summary>The d-pad, left.</summary>
    DpadLeft = 13,
    /// <summary>The d-pad, right.</summary>
    DpadRight = 14,
    /// <summary>The d-pad, up and down: moving through a list.</summary>
    DpadVertical = 15,
    /// <summary>The d-pad, left and right.</summary>
    DpadHorizontal = 16,
    /// <summary>The left stick.</summary>
    LeftStick = 17,
    /// <summary>The left stick, pressed.</summary>
    LeftStickPress = 18,
    /// <summary>The left stick, up and down.</summary>
    LeftStickVertical = 19,
    /// <summary>The left stick, left and right.</summary>
    LeftStickHorizontal = 20,
    /// <summary>The right stick.</summary>
    RightStick = 21,
    /// <summary>The right stick, pressed.</summary>
    RightStickPress = 22,
    /// <summary>The right stick, up and down: scrolling.</summary>
    RightStickVertical = 23,
    /// <summary>The right stick, left and right.</summary>
    RightStickHorizontal = 24,
}

/// <summary>The foundation of Kiln's game-look UI: tokens, the one UI scale, the game's UI art and sounds. Everything
/// of the game's is read from the player's own files at run time; where it cannot be read the UI stays usable (flat,
/// the system font, silent).</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public static unsafe class UiGameLook
{
    internal const int FirstTypeStyle = 32;

    /// <summary>Whether kiln.ui.theme is here (a game client whose overlay draws, with this Kiln's kiln.ui).</summary>
    [AnyThread]
    public static bool Available => ThemeNative.Available;

    /// <summary>The tokens in effect (any thread; inside a draw callback with its <see cref="UiDraw.TokenOverride"/>).
    /// Kiln's defaults when kiln.ui.theme is not here. Cheap to ask every frame: it allocates nothing while the tokens are
    /// one of the last few sets this thread saw (a player setting or an override makes a new set once).</summary>
    [AnyThread]
    public static UiTokens Tokens
    {
        get
        {
            var t = new ThemeNative.Tokens { Size = (uint)sizeof(ThemeNative.Tokens) };
            var table = ThemeNative.T;
            if (table == null || table->GetTokens(&t) != 0) t = Defaults();
            return TokenCache.Get(t);
        }
    }

    // The token sets a thread saw last, compared by content (744 bytes): a frame's draws alternate between a few sets (the
    // default, a window's override), so each is made once, not per call.
    private static class TokenCache
    {
        private const int Slots = 6;
        [ThreadStatic] private static UiTokens?[]? _sets;
        [ThreadStatic] private static int _next;

        public static UiTokens Get(in ThemeNative.Tokens t)
        {
            var sets = _sets ??= new UiTokens?[Slots];
            fixed (ThemeNative.Tokens* p = &t)
            {
                var now = new ReadOnlySpan<byte>(p, sizeof(ThemeNative.Tokens));
                foreach (var s in sets)
                    if (s != null && now.SequenceEqual(s.Bytes)) return s;
            }
            var made = new UiTokens(t);
            sets[_next] = made;
            _next = (_next + 1) % Slots;
            return made;
        }
    }

    /// <summary>The one UI scale: the game's own pixels per UI unit times the player's Kiln size. Any thread.</summary>
    [AnyThread]
    public static UiScaleInfo Scale
    {
        get
        {
            var table = ThemeNative.T;
            var s = new ThemeNative.Scale { Size = (uint)sizeof(ThemeNative.Scale) };
            if (table == null || table->GetScale(&s) != 0) return new UiScaleInfo(1, 1, 1, 1, 1, 1920, 1080, false);
            return new UiScaleInfo(s.Value, s.PixelsPerUnit, s.GameScale, s.PlayerScale, s.TextScale, s.CanvasWidth, s.CanvasHeight,
                s.Source == 1);
        }
    }

    /// <summary>A piece of the game's UI art by Kiln's name. The first ask starts reading it (<see cref="UiArtState.Loading"/>);
    /// ask again each frame, it is cheap. Null where kiln.ui.theme is not here.</summary>
    [AnyThread]
    public static UiGameArt? Art(UiArt art)
    {
        var table = ThemeNative.T;
        if (table == null || (uint)art >= (uint)ArtCache.Length) return null;
        var a = new ThemeNative.Art { Size = (uint)sizeof(ThemeNative.Art) };
        return table->GetArt((uint)art, &a) == 0 ? Cached(ref ArtCache[(int)art], a, ArtNames[(int)art]) : null;
    }

    /// <summary>Any texture field of the game's UI configuration by its path, a UiTexture or a UiNineSliceTexture
    /// ("inputAssets.gamepadButtons.xbox.faceBottom"). Null where kiln.ui.theme is not here or the path is not a dotted
    /// name. No path is refused: Kiln remembers the 4096 paths asked most recently, and one asked before them is looked up
    /// again when asked (<see cref="UiArtState.Loading"/> for a frame or two, then its same picture). A handle Kiln has
    /// handed out stays valid for the session. Kiln keeps at most 384 pictures loaded and unloads the one unused longest
    /// (for at least two seconds) to load another, keeping its handle: drawn again, it is blank for a moment while Kiln
    /// reads it again, then the same picture. While all 384 were used recently a new one is
    /// <see cref="UiArtState.Failed"/> for now and read again when asked later.</summary>
    [AnyThread]
    public static UiGameArt? ArtAt(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        // Native paths are ASCII, up to 255 bytes plus the optional variant. Bound the pinned UTF-8
        // buffer before encoding and leave validation of the field and variant to kiln.ui.theme.
        if (path.Length > 255 + "#grey".Length) return null;
        var table = ThemeNative.T;
        if (table == null) return null;
        var a = new ThemeNative.Art { Size = (uint)sizeof(ThemeNative.Art) };
        if (table->GetArtPath(Utf8.Of(path), &a) != 0) return null;
        lock (PathCache)
        {
            // the paths asked most recently, as many as kiln.ui.theme remembers: a mod asking for ever new paths does not grow
            // this without bound, and a path asked every frame allocates nothing
            if (PathCache.TryGetValue(path, out var node))
            {
                var cached = node.Value;
                node.Value = Cached(ref cached, a, path);
                if (node != PathOrder.Last)
                {
                    PathOrder.Remove(node);
                    PathOrder.AddLast(node);
                }
                return node.Value;
            }
            UiGameArt? none = null;
            var art = Cached(ref none, a, path);
            if (PathCache.Count >= MaxPaths && PathOrder.First is { } oldest)
            {
                PathOrder.RemoveFirst();
                PathCache.Remove(oldest.Value.Path);
                oldest.Value = art;  // its node again
                PathCache[path] = oldest;
                PathOrder.AddLast(oldest);
            }
            else
            {
                // Grow the dictionary before linking the node so allocation failure cannot orphan it.
                node = new LinkedListNode<UiGameArt>(art);
                PathCache.Add(path, node);
                PathOrder.AddLast(node);
            }
            return art;
        }
    }

    /// <summary>The dotted paths of the game's UI configuration's texture fields this build declares: the names
    /// <see cref="ArtAt"/> takes ("icons.statusIcons.bed", "icons.taming.tamingAlert"). Walks the game's reflection
    /// — the same field tree kiln.ui.theme resolves a path against (native/services/ui/game_art.cpp: keen::FbUiBundle
    /// and its nested structs, the fields of type keen::UiTexture or keen::UiNineSliceTexture) — and answers them
    /// sorted; <paramref name="prefix"/> keeps the paths that start with it (ordinal, the whole dotted path). A path
    /// says the field is in this build; whether its picture can be read stays <see cref="ArtAt"/>'s answer (Loading,
    /// then Ready or Missing). Empty where kiln.ui.theme is not here (a dedicated server) or the game's reflection has
    /// no keen::FbUiBundle. The walk runs once per process and is kept: the tree is the build's static reflection
    /// (kiln.types reads it at boot and never replaces it), so a mod can ask once and keep the list (with a prefix, each
    /// ask makes a new list). Only paths <see cref="ArtAt"/> takes are listed: dotted names of letters, digits and '_',
    /// at most 255 characters. The paths are the game's own field names: a game update that renames one changes this
    /// list on the next start — which is why asking beats a hardcoded name. Any thread. Since 0.2.0-dev.33.23 (mod API
    /// 0.2.71).</summary>
    [AnyThread]
    public static IReadOnlyList<string> ArtPaths(string? prefix = null)
    {
        if (!Available) return [];
        var all = Volatile.Read(ref DeclaredPaths);
        if (all is null)
        {
            var walked = WalkDeclaredPaths();
            if (walked is null) return [];  // kiln.types has no keen::FbUiBundle (yet): walked again on the next ask
            walked.Sort(StringComparer.Ordinal);
            all = Array.AsReadOnly([.. walked]);
            Volatile.Write(ref DeclaredPaths, all);
        }
        if (string.IsNullOrEmpty(prefix)) return all;
        List<string>? matches = null;
        for (var i = 0; i < all.Count; i++)
            if (all[i].StartsWith(prefix, StringComparison.Ordinal)) (matches ??= []).Add(all[i]);
        return matches ?? [];
    }

    // The declared paths, walked once per process: null until the walk ran, and walked again while it could not
    // (kiln.types not up yet). The table is the build's static reflection (GameTypes' note: found at boot, never
    // replaced), so a kept list never goes stale mid-session.
    private static IReadOnlyList<string>? DeclaredPaths;

    internal static void ResetDeclaredPathsForTests() => Volatile.Write(ref DeclaredPaths, null);

    // The paths' root, by the name kiln.ui.theme's art_path resolves against (game_art.cpp's read_bundle).
    private const string BundleTypeName = "keen::FbUiBundle";

    // The two texture types a path addresses (game_art.cpp reads their `.image`, a nine-slice's `.border`), by short
    // name: the game's registry carries keen:: and keen::ds:: mirrors of them, and the bundle's fields point at one
    // or the other; ArtAt's walk follows whatever the field's type is.
    private static bool IsTextureType(GameType t) => t.Kind == GameTypeKind.Struct && t.Name is "UiTexture" or "UiNineSliceTexture";

    // A segment kiln.ui.theme's valid_path takes (game_art.h): one or more of [A-Za-z0-9_]. ArtAt refuses a path with any
    // other character, so such a field is not listed; every listed path is ASCII, so its length is ArtAt's byte bound.
    private static bool IsPathName(string name)
    {
        if (name.Length == 0) return false;
        foreach (var c in name)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false;
        return true;
    }

    // The bundle's field tree walked, or null when kiln.types does not (yet) have the bundle.
    private static List<string>? WalkDeclaredPaths()
    {
        if (GameTypes.Find(BundleTypeName) is not { } bundle) return null;
        var paths = new List<string>();
        WalkStruct(bundle, "", paths, new HashSet<GameType>());
        return paths;
    }

    // field_ref's walk (game_art.cpp): the type's own fields, then its base classes at offset 0 (at most 16 deep);
    // a name a derived class declares hides the base class's. A texture-typed field is a leaf (its `.image` and
    // `.border` are not paths of their own); other struct fields recurse, the types on the current path guarding
    // cycles. Primitives, arrays, typedefs and references lead nowhere ArtAt can reach, so they are not walked. A name
    // ArtAt would refuse still hides the base class's field of that name (as in field_ref), and is then skipped.
    private static void WalkStruct(GameType root, string prefix, List<string> paths, HashSet<GameType> onPath)
    {
        if (!onPath.Add(root)) return;
        var declared = new HashSet<string>(StringComparer.Ordinal);
        GameType? t = root;
        for (var depth = 0; depth < 16 && t is { Kind: GameTypeKind.Struct }; depth++)
        {
            foreach (var f in t.Fields)
            {
                if (!declared.Add(f.Name) || !IsPathName(f.Name)) continue;
                var path = prefix + f.Name;
                if (IsTextureType(f.Type))
                {
                    if (path.Length <= 255) paths.Add(path);  // ArtAt's bound for a plain path
                }
                else if (f.Type.Kind == GameTypeKind.Struct && prefix.Length < 255)
                {
                    WalkStruct(f.Type, path + ".", paths, onPath);
                }
            }
            t = t.Base;
        }
        onPath.Remove(root);
    }

    /// <summary>The game's own picture of a controller button for a family: what its hint bars show. Every button
    /// exists for every family. Null where kiln.ui.theme is not here.</summary>
    [AnyThread]
    public static UiGameArt? PadGlyph(UiPadFamily family, UiPadButton button)
    {
        var table = ThemeNative.T;
        if (table == null || table->Header.Size < (uint)sizeof(ThemeNative.Table) || table->GetPadGlyph == null) return null;
        if ((uint)family > 3 || (uint)button >= 25) return null;
        var a = new ThemeNative.Art { Size = (uint)sizeof(ThemeNative.Art) };
        var i = (int)family * 25 + (int)button;  // Current has slots of its own: it can change family
        return table->GetPadGlyph((uint)family, (uint)button, &a) == 0 ? Cached(ref PadCache[i], a, PadNames[i]) : null;
    }

    /// <summary>Plays one of the game's own UI sounds on its Ui scene (the player's UI volume applies). False when the
    /// player turned Kiln's UI sounds off, or the sound or kiln.audio is not here. A hover inside its cooldown answers true
    /// and stays silent. Any thread.</summary>
    [AnyThread]
    public static bool PlaySound(UiSound sound)
    {
        var table = ThemeNative.T;
        return table != null && table->PlaySound((uint)sound) == 0;
    }

    /// <summary>Starts reading the game's UI configuration, Kiln's art and sounds now (a menu's first open), so the first
    /// frames have them. Any thread.</summary>
    [AnyThread]
    public static void Preload()
    {
        var table = ThemeNative.T;
        if (table != null) table->Preload();
    }

    // ---- Kiln.Ui's own ----

    /// <summary>The player's settings (Kiln.Ui's call; kiln.ui refuses native plugins).</summary>
    internal static bool SetPlayer(float textScale, bool sounds, bool reducedMotion)
    {
        var table = ThemeNative.T;
        if (table == null) return false;
        var p = new ThemeNative.Player { Size = (uint)sizeof(ThemeNative.Player), TextScale = textScale, Sounds = sounds ? 1u : 0u,
            ReducedMotion = reducedMotion ? 1u : 0u };
        return table->SetPlayer(&p) == 0;
    }

    // One UiGameArt per field, made again only when what the native side answers changes (loading to ready), so asking
    // every frame allocates nothing. Reference writes are atomic: a race makes an equal object twice, nothing worse.
    private static readonly UiGameArt?[] ArtCache = new UiGameArt?[Enum.GetValues<UiArt>().Length];
    private static readonly string[] ArtNames = Enum.GetNames<UiArt>();
    private static readonly UiGameArt?[] PadCache = new UiGameArt?[4 * 25];
    private static readonly string[] PadNames = Enumerable.Range(0, 4 * 25)
        .Select(i => $"{(UiPadFamily)(i / 25)}.{(UiPadButton)(i % 25)}").ToArray();
    // ArtAt's paths, asked longest ago first in PathOrder (under the PathCache lock)
    private static readonly Dictionary<string, LinkedListNode<UiGameArt>> PathCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<UiGameArt> PathOrder = new();
    internal const int MaxPaths = 4096;  // the paths remembered: native/services/ui/game_art.cpp kMaxPaths

    internal static int PathCacheCount
    {
        get
        {
            lock (PathCache) return PathCache.Count;
        }
    }

    internal static void ResetPathsForTests()
    {
        lock (PathCache)
        {
            PathCache.Clear();
            PathOrder.Clear();
        }
    }

    private static UiGameArt Cached(ref UiGameArt? slot, in ThemeNative.Art a, string path)
    {
        var c = Volatile.Read(ref slot);
        fixed (ThemeNative.Art* p = &a)
            if (c != null && (uint)c.State == Math.Min(a.State, 3u) && c.Handle == (a.State == 2 ? a.Image : 0) && c.Width == (int)a.Width &&
                c.Height == (int)a.Height && c.Border == (p->Border[0], p->Border[1], p->Border[2], p->Border[3]))
                return c;
        var made = Wrap(a, path);
        Volatile.Write(ref slot, made);
        return made;
    }

    private static UiGameArt Wrap(in ThemeNative.Art a, string path)
    {
        fixed (ThemeNative.Art* p = &a)
            return new UiGameArt
            {
                Handle = a.State == 2 ? a.Image : 0, Path = path, State = (UiArtState)Math.Min(a.State, 3u), Width = (int)a.Width,
                Height = (int)a.Height, Border = (p->Border[0], p->Border[1], p->Border[2], p->Border[3]),
            };
    }

    // Kiln's defaults for a client without kiln.ui.theme (the same values as native/services/ui/theme_tokens.h).
    private static readonly uint[] DefaultColors =
    [
        0xfffbecff, 0xc0cdd5ff, 0xa8b2c2ff, 0x313146ff, 0x252531ff, 0x2e3042ff, 0x262b3aff, 0x202431ff, 0x1c202dff, 0x1b202dff,
        0x565a69ff, 0x636575ff, 0x5c5d6aff, 0x393e50ff, 0x464756ff, 0x424454ff, 0xcfb481ff, 0xffcb8bff, 0xf5c558ff, 0xdfbd7cff,
        0xd6d5c6ff, 0x222635ff, 0x3d4550ff, 0xed854aff, 0xa1d59dff, 0xa7d5edff, 0xffe09bff, 0xff9c99ff, 0x51587718, 0xfff1baff,
        0xffaeaeff, 0xff6060ff, 0x111522a6, 0x191e2dff, 0xad9671ff, 0xdadbd6ff, 0x222634ff, 0xa7a9a9ff, 0xd9bc8aff, 0xc9a86aff,
        0xadb6c3ff, 0x84806eff, 0x282d3dff, 0x74717aff, 0x292d39ff, 0xa89772ff,
    ];
    private static readonly (float Size, float Tracking, float Line, byte Face, byte Upper, byte Color)[] DefaultType =
    [
        (46, 0.035f, 1.10f, 1, 1, 0), (43, 0, 1.10f, 1, 0, 0), (30, 0, 1.15f, 1, 0, 0), (25, 0, 1.20f, 1, 0, 0),
        (24, 0, 1.36f, 0, 0, 0), (21, 0, 1.26f, 0, 0, 0), (18, 0, 1.26f, 0, 0, 1), (16, 0.095f, 1.20f, 1, 1, 1),
        (14, 0.095f, 1.20f, 1, 1, 38), (18, 0.045f, 1.20f, 1, 1, 2), (21, 0, 1.08f, 1, 0, 29), (15, 0, 1.15f, 1, 0, 36),
        (22, 0, 1.26f, 2, 0, 40),
    ];
    private static readonly float[] DefaultMetrics =
        [4, 8, 12, 16, 24, 32, 32, 22, 30, 72, 254, 66, 82, 78, 112, 84, 47, 49, 2, 3, 3, 0, 36, 17, 56, 25, 35, 25, 3, 1992, 1];
    private static readonly float[] DefaultMotion = [220, 150, 140, 100, 70, 160, 4800, 200, 1000, 6, 6, 1, 7];
    private static readonly float[] DefaultEasing = [0.2f, 0.75f, 0.22f, 1, 0.42f, 0, 1, 1, 0, 0, 1, 1, 0.25f, 0.1f, 0.25f, 1];

    internal static ThemeNative.Tokens Defaults()
    {
        var t = new ThemeNative.Tokens { Size = (uint)sizeof(ThemeNative.Tokens), TextScale = 1 };
        for (var i = 0; i < DefaultColors.Length; i++) t.Colors[i] = DefaultColors[i];
        var type = (ThemeNative.TypeToken*)t.Type;
        for (var i = 0; i < DefaultType.Length; i++)
        {
            var d = DefaultType[i];
            type[i] = new ThemeNative.TypeToken { Size = d.Size, Tracking = d.Tracking, LineHeight = d.Line, Face = d.Face,
                Uppercase = d.Upper, Color = d.Color };
        }
        for (var i = 0; i < DefaultMetrics.Length; i++) t.Metrics[i] = DefaultMetrics[i];
        for (var i = 0; i < DefaultMotion.Length; i++) t.Motion[i] = DefaultMotion[i];
        for (var i = 0; i < DefaultEasing.Length; i++) t.Easing[i] = DefaultEasing[i];
        return t;
    }

    // CSS cubic-bezier(x1, y1, x2, y2) at progress x (theme_tokens.h's bezier).
    internal static float Bezier(float x1, float y1, float x2, float y2, float x)
    {
        if (!(x > 0)) return 0;
        if (x >= 1) return 1;
        x1 = Math.Clamp(x1, 0, 1);
        x2 = Math.Clamp(x2, 0, 1);
        static float Coord(float a, float b, float s)
        {
            var u = 1 - s;
            return 3 * u * u * s * a + 3 * u * s * s * b + s * s * s;
        }
        float lo = 0, hi = 1, t = x;
        for (var i = 0; i < 48; i++)
        {
            var c = Coord(x1, x2, t);
            if (Math.Abs(c - x) < 1e-6f) break;
            if (c < x) lo = t;
            else hi = t;
            t = (lo + hi) * 0.5f;
        }
        return Coord(y1, y2, t);
    }
}

public sealed unsafe partial class UiDraw
{
    /// <summary>Until the scope ends, <paramref name="changes"/> replace the tokens in effect for what this callback draws
    /// (Kiln's widgets, <see cref="TokenLook"/>, <see cref="StyledText"/>): <c>using (ui.TokenOverride(o)) { ... }</c>.
    /// <see cref="UiTokenScope.Pushed"/> is false (nothing changes) without kiln.ui.theme. Experimental (KILNX033).</summary>
    [Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    public UiTokenScope TokenOverride(UiTokenOverride changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var t = ThemeNative.T;
        if (t == null) return default;
        fixed (ThemeNative.Override* o = &changes.Native)
            return new UiTokenScope(t->PushTokens(o) == 0);
    }

    /// <summary>Until the scope ends, plain ImGui widgets drawn here take Kiln's game look from the tokens in effect:
    /// opaque surfaces, square corners, the design's paddings at the UI scale, the game's font at the body size.
    /// Experimental (KILNX033).</summary>
    [Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    public UiTokenScope TokenLook()
    {
        var t = ThemeNative.T;
        return t == null ? default : new UiTokenScope(t->PushLook(0) != 0);
    }

    /// <summary>Draws a piece of the game's art over (x0, y0)-(x1, y1) screen pixels on <paramref name="layer"/>: in nine
    /// pieces with its own border (the corners keep their shape), or as <paramref name="options"/> say; <paramref
    /// name="tint"/> multiplies it (a white mask takes the colour). False when it is not ready: draw a flat fallback.
    /// Experimental (KILNX033).</summary>
    [Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    public bool NineSlice(UiGameArt art, float x0, float y0, float x1, float y1, Color? tint = null, UiLayer layer = UiLayer.Window,
        UiNineSliceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(art);
        return art.State == UiArtState.Ready && art.Handle != 0 && DrawNine(art.Handle, x0, y0, x1, y1, tint, layer, options);
    }

    /// <summary><see cref="NineSlice"/> for a mod's own image (<see cref="Ui.LoadImage(byte[])"/>): give its border in
    /// <paramref name="options"/>. False when it is not drawn. Experimental (KILNX033).</summary>
    [Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    public bool NineSliceImage(UiImage image, float x0, float y0, float x1, float y1, UiNineSliceOptions options, Color? tint = null,
        UiLayer layer = UiLayer.Window)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(options);
        return image.Handle != 0 && DrawNine(image.Handle, x0, y0, x1, y1, tint, layer, options);
    }

    /// <summary>Text in one of the game's or Kiln's text styles (<c>GameTextStyle.Ui*</c>: the design's type scale at the
    /// UI scale and the player's text scale) at (x, y) screen pixels on <paramref name="layer"/>; size 0 = the style's.
    /// Experimental (KILNX033).</summary>
    [Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    public void StyledText(float x, float y, string text, GameTextStyle style, float size = 0, TextAlign align = TextAlign.Left,
        UiLayer layer = UiLayer.Window)
    {
        var t = ThemeNative.T;
        if (t == null || string.IsNullOrEmpty(text)) return;
        uint flags = align switch { TextAlign.Center => 4u, TextAlign.Right => 16u, _ => 0u };
        t->Text((uint)style, x, y, Utf8.Of(text), ContentSize(style, size), flags, (uint)layer);
    }

    // The size handed to kiln.ui.theme's text: inside a window with a content scale (UiWindow.ContentScale) the type is that much
    // larger or smaller than the look's, a style's own size (0) included (its size in the tokens times the player's text scale,
    // which kiln.ui.theme applies to a style's size and not to one given). Outside one: the size as given.
    private static float ContentSize(GameTextStyle style, float size)
    {
        var k = UiWindowChrome.ContentScale;
        if (k == 1) return size;
        if (size > 0) return size * k;
        var tokens = UiGameLook.Tokens;
        var own = tokens.TypeOf(style).Size * (tokens.TextScale > 0 ? tokens.TextScale : 1f);
        return own > 0 ? own * k : 0;
    }

    /// <summary>The size in pixels <see cref="StyledText"/> draws <paramref name="text"/> at; (0, 0) outside a draw
    /// callback or without kiln.ui.theme. Experimental (KILNX033).</summary>
    [Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    public (float Width, float Height) MeasureStyledText(string text, GameTextStyle style, float size = 0)
    {
        var t = ThemeNative.T;
        if (t == null || string.IsNullOrEmpty(text)) return (0, 0);
        float w = 0, h = 0;
        t->TextSize((uint)style, Utf8.Of(text), ContentSize(style, size), &w, &h);
        return (w, h);
    }

    private static bool DrawNine(ulong handle, float x0, float y0, float x1, float y1, Color? tint, UiLayer layer, UiNineSliceOptions? o)
    {
        var t = ThemeNative.T;
        if (t == null) return false;
        var d = new ThemeNative.NineSlice
        {
            Size = (uint)sizeof(ThemeNative.NineSlice), Layer = (uint)layer, X0 = x0, Y0 = y0, X1 = x1, Y1 = y1,
            Tint = tint?.Rgba ?? 0, Scale = o?.Scale ?? 0,
        };
        if (o != null)
        {
            d.Border[0] = o.Border.Left; d.Border[1] = o.Border.Top; d.Border[2] = o.Border.Right; d.Border[3] = o.Border.Bottom;
            d.Edge[0] = o.Edge.Left; d.Edge[1] = o.Edge.Top; d.Edge[2] = o.Edge.Right; d.Edge[3] = o.Edge.Bottom;
            d.Flags = (o.NoCenter ? 1u : 0) | (o.FlipX ? 2u : 0) | (o.FlipY ? 4u : 0) | (o.Stretch ? 8u : 0);
            (d.U0, d.V0, d.U1, d.V1) = o.Source;
        }
        return t->DrawNineSlice(handle, &d) == 0;
    }
}

/// <summary>A scope of <see cref="UiDraw.TokenOverride"/> or <see cref="UiDraw.TokenLook"/>; Dispose ends it.</summary>
[Experimental("KILNX033", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public readonly unsafe struct UiTokenScope : IDisposable
{
    private readonly bool _pushed;

    internal UiTokenScope(bool pushed) => _pushed = pushed;

    /// <summary>True when the scope took effect; false without kiln.ui.theme or outside a draw callback.</summary>
    public bool Pushed => _pushed;

    /// <summary>Ends the scope.</summary>
    public void Dispose()
    {
        if (!_pushed) return;
        var t = ThemeNative.T;
        if (t != null) t->Pop();
    }
}
