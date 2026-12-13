// SPDX-License-Identifier: MIT
// The words the HUD page and the arrange mode use for entries, in the player's language (Kiln's own texts): a game part's name,
// a line box's place, the reason an entry has no rectangle, a state badge. Pure given the texts (tests read the English ones).
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface (tones)

namespace Kiln;

internal static class HudNames
{
    /// <summary>The entry's name: a game part and a line box in Kiln's words, a mod's panel as its owner titled it.</summary>
    public static string Of(HudEntry e) => e.Kind switch
    {
        HudGroupKind.Game when e.Part is { } p => Part(p),
        HudGroupKind.Lines when e.Line is { } a => KilnText.T("hudpage.line_box", ("where", Anchor(a))),
        _ => string.IsNullOrWhiteSpace(e.Title) ? e.Id : e.Title,
    };

    /// <summary>A short name for the label drawn on the outline: the entry's name.</summary>
    public static string Label(HudEntry e) => Of(e);

    /// <summary>A group's caption over its entries.</summary>
    public static string Of(HudGroup g) => g.Kind switch
    {
        HudGroupKind.Game => KilnText.T("hudpage.group.game"),
        HudGroupKind.Lines => KilnText.T("hudpage.group.lines"),
        _ => g.Caption,
    };

    /// <summary>A game part's name.</summary>
    public static string Part(GameHudPart p) => p switch
    {
        GameHudPart.Vitals => KilnText.T("hudpage.parts.vitals"),
        GameHudPart.Buffs => KilnText.T("hudpage.parts.buffs"),
        GameHudPart.Hotbar => KilnText.T("hudpage.parts.hotbar"),
        GameHudPart.Compass => KilnText.T("hudpage.parts.compass"),
        GameHudPart.Shroud => KilnText.T("hudpage.parts.shroud"),
        GameHudPart.Quests => KilnText.T("hudpage.parts.quests"),
        GameHudPart.Oxygen => KilnText.T("hudpage.parts.oxygen"),
        GameHudPart.Loot => KilnText.T("hudpage.parts.loot"),
        GameHudPart.Boss => KilnText.T("hudpage.parts.boss"),
        GameHudPart.Chat => KilnText.T("hudpage.parts.chat"),
        GameHudPart.Notifications => KilnText.T("hudpage.parts.notifications"),
        GameHudPart.Multitool => KilnText.T("hudpage.parts.multitool"),
        _ => KilnText.T("hudpage.parts.crosshair"),
    };

    /// <summary>The place a line box's anchor names ("top left").</summary>
    public static string Anchor(HudAnchor a) => a switch
    {
        HudAnchor.TopLeft => KilnText.T("hudpage.anchor.topleft"),
        HudAnchor.TopCenter => KilnText.T("hudpage.anchor.topcenter"),
        HudAnchor.TopRight => KilnText.T("hudpage.anchor.topright"),
        HudAnchor.MiddleLeft => KilnText.T("hudpage.anchor.middleleft"),
        HudAnchor.Center => KilnText.T("hudpage.anchor.center"),
        HudAnchor.MiddleRight => KilnText.T("hudpage.anchor.middleright"),
        HudAnchor.BottomLeft => KilnText.T("hudpage.anchor.bottomleft"),
        HudAnchor.BottomCenter => KilnText.T("hudpage.anchor.bottomcenter"),
        _ => KilnText.T("hudpage.anchor.bottomright"),
    };

    /// <summary>One line on why an entry has no rectangle.</summary>
    public static string Why(HudNoRect why) => why switch
    {
        HudNoRect.NotSeen => KilnText.T("hudpage.norect.notseen"),
        HudNoRect.NotMeasured => KilnText.T("hudpage.norect.notmeasured"),
        HudNoRect.NoPlace => KilnText.T("hudpage.norect.noplace"),
        _ => "",
    };

    /// <summary>A state badge's words.</summary>
    public static string Badge(HudBadgeKind k, HudEntry e) => k switch
    {
        HudBadgeKind.Moved => KilnText.T("hudpage.badge.moved"),
        HudBadgeKind.Scaled => KilnText.T("hudpage.badge.scaled", ("scale", HudEntries.ScaleText(e.Layout.Scale))),
        _ => KilnText.T("hudpage.badge.hidden"),
    };

    /// <summary>The tone of a state badge.</summary>
    public static UiTone Tone(HudBadgeKind k) => k == HudBadgeKind.Hidden ? UiTone.Warn : UiTone.Info;
}
