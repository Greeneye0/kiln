// SPDX-License-Identifier: MIT
// The Settings form's side panel (the in-game UI redesign, 0.2.0-dev.32.2, lane C3; DESIGN.md "Settings and actions": "the
// right pane explains the focused setting"; plates 16 and 17; the mock's settings.js inspector() and style.css .panel.info):
// the framed panel with the setting's motif, "Setting details", its name and what it does; VALUE (current, default, the range
// and its increment, or the choices); SCOPE (who can change it, when it takes effect); a pending restart with the value
// running this session; why the last change was refused; for a slider whose range only ends the slider, a field to type an
// exact value past it; and "# Show raw ID" for the config key. What it says is SettingsFacts (pure, tested). Render thread.
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface

namespace Kiln;

/// <summary>What the inspector says about a field, as words (no drawing).</summary>
internal static class SettingsFacts
{
    /// <summary>The VALUE pairs: Current, Default, then Range and Increment (a slider) or Choices (in words; a swatch or item
    /// setting's choices are drawn as their tiles instead: <see cref="SettingsInspector"/>).</summary>
    public static IReadOnlyList<(string Key, string Value)> Value(SettingField f, object? shown)
    {
        // a list setting's chosen items are drawn with their icons instead (SettingsInspector.ChosenItems): here only how many
        var current = f.Items is { Many: true } spec ? SettingItemLists.ButtonWords(spec, shown) : SettingsText.Value(f, shown);
        var pairs = new List<(string, string)> { (KilnText.T("settingspage.inspector.current"), current) };
        if (f.Default is not null) pairs.Add((KilnText.T("settingspage.inspector.default"), SettingsText.Value(f, f.Default)));
        switch (f.Kind)
        {
            case SettingControl.Slider:
                pairs.Add((KilnText.T("settingspage.inspector.range"), SettingsText.Range(f)));
                if (f.Step > 0) pairs.Add((KilnText.T("settingspage.inspector.increment"), SettingsText.Number(f, f.Step)));
                break;
            case SettingControl.Choice when f.Visual != SettingVisual.None:
            case SettingControl.Items:
                break;
            case SettingControl.Choice:
            case SettingControl.Toggle:
                pairs.Add((KilnText.T("settingspage.inspector.choices"), SettingsText.ChoiceList(f)));
                break;
            default:
                if (f.Hint is { Length: > 0 } hint) pairs.Add((KilnText.T("settingspage.inspector.format"), hint));
                break;
        }
        return pairs;
    }

    /// <summary>The SCOPE pairs: who can change it, when it takes effect.</summary>
    public static IReadOnlyList<(string Key, string Value)> Scope(SettingField f) =>
    [
        (KilnText.T("settingspage.inspector.changed_by"), KilnText.T(f.Who switch
        {
            SettingWho.Host => "settingspage.who.host",
            SettingWho.Server => "settingspage.who.server",
            SettingWho.Game => "settingspage.who.game",
            _ => "settingspage.who.player",
        })),
        (KilnText.T("settingspage.inspector.takes_effect"), KilnText.T(f.RequiresRestart ? "settingspage.when.next_launch"
            // a config's entry ("<config id>/<path>") is applied and saved on the world's tick: in the main menu or a paused game
            // it waits for a world to run (the form's bar says so too)
            : f.Key.Contains('/') && !ConfigScreens.Ticking ? "settingspage.when.world" : "settingspage.when.now")),
    ];

    /// <summary>"Active this session · 160 m" while a restart is pending; else null.</summary>
    public static string? Pending(SettingField f) =>
        f.RestartPending ? KilnText.T("settingspage.inspector.active", ("value", SettingsText.Value(f, f.Active))) : null;
}

/// <summary>The inspector panel beside an owner's form.</summary>
internal sealed class SettingsInspector
{
    private readonly SettingPreviewCache _previews;
    private readonly SettingPreviewPlayback _playback = new();
    private bool _raw;
    private string _exactKey = "", _exact = "";
    private string? _exactError;

    internal SettingsInspector(SettingPreviewCache? previews = null) =>
        _previews = previews ?? new SettingPreviewCache();

    internal SettingPreviewCache Previews => _previews;
    internal SettingPreviewPlayback Playback => _playback;

    /// <summary>Releases cached setting preview textures and resets sprite-sheet playback.</summary>
    internal void ReleasePreviews()
    {
        _previews.ReleaseAll();
        _playback.Reset();
    }

    /// <summary>The page was left (PageSettings.Hidden): the exact-value box's text goes; the next visit reads the
    /// field's value again (that box applies on Enter only). Cached preview textures are also freed.</summary>
    internal void Forget()
    {
        _exactKey = "";
        _exactError = null;
        ReleasePreviews();
    }

    /// <summary>Clears inspector session state (exact-value draft and raw-ID toggle) on profile change or restart.</summary>
    internal void Reset()
    {
        Forget();
        _raw = false;
    }

    /// <summary>Draws the panel at the cursor, <paramref name="widthUnits"/> x <paramref name="heightUnits"/>, about
    /// <paramref name="f"/> (null: the owner has no fields; the panel says so). <paramref name="apply"/> applies a value
    /// typed in the exact-value field; <paramref name="typed"/> reads such a text (null: not a value the field takes).
    /// <paramref name="highlightedChoice"/> is an optional transient choice value being hovered or focused in an open
    /// drop-down or tile row.</summary>
    public void Draw(UiDraw ui, ShellPageContext ctx, UiTokens t, SettingsOwner owner, SettingField? f, object? shown,
        Action<string, object> apply, Func<string, string, object?> typed, float widthUnits, float heightUnits,
        string? highlightedChoice = null)
    {
        if (!ui.BeginGamePanel("kiln.settings.inspector", UiPanelStyle.Framed, widthUnits, heightUnits))
        {
            _playback.Pause();
            return;
        }
        var panel = ui.Cursor;
        var inside = SettingsDraw.BeginInside(ui, "kiln.settings.inspector.in", scroll: true);
        try
        {
            using var _ = ui.Id("kiln.settings.inspector");
            if (inside) Body(ui, ctx, t, owner, f, shown, apply, typed, panel, highlightedChoice);
            else _playback.Pause();
        }
        finally
        {
            ui.EndChild();
            ui.EndGamePanel();
        }
    }

    // Laid out by hand from the panel's top at plate 16's places (the cogwheel's middle 76 units down, the rule at 127, the caption
    // at 155, the name's middle at TitleMiddle, what it does TitleToAbout under it, an optional preview under the description, a
    // group caption 65 under the text before it and 55 under a pair, pairs 42 apart); a last item makes the panel as tall as what
    // it holds, so it scrolls.
    private void Body(UiDraw ui, ShellPageContext ctx, UiTokens t, SettingsOwner owner, SettingField? f, object? shown,
        Action<string, object> apply, Func<string, string, object?> typed, UiCursor panel, string? highlightedChoice)
    {
        var s = ctx.Scale;
        var p = ui.Cursor;  // the panel's inside (it scrolls when the text is long)
        // the text gives the scroll bar its gutter while the panel scrolls; a preview always leaves it (kiln#340, below)
        float x0 = panel.WindowX + 35 * s, xEnd = panel.WindowX + panel.WindowWidth - 35 * s;
        var x1 = xEnd - (p.ScrollMaxY > 0 ? SettingPreviewLayout.ScrollGutterUnits * s : 0);
        var w = x1 - x0;
        var top = panel.WindowY - p.ScrollY;

        // the motif: the game's cogwheel, a rule under it (style.css .motif)
        // (Kiln's own cogwheel where this game build lacks the art or it does not load: never a blank)
        var cog = UiGameLook.ArtAt(SettingsIcons.CogPath);
        if (cog is { State: UiArtState.Ready })
            ui.NineSlice(cog, x0, top + 46 * s, x0 + 61 * s, top + 107 * s, t[UiToken.CaptionGold], UiLayer.Window, Stretched);
        else if (cog is not { State: UiArtState.Loading })
            SettingsIcons.Cogwheel(ui, x0 + 30.5f * s, top + 76.5f * s, 61 * s, t[UiToken.CaptionGold]);
        ui.DrawRect(UiLayer.Window, x0, top + 127 * s, x1, top + 128 * s, t[UiToken.Divider].WithAlpha(150));
        float y;
        if (f is null)
        {
            // no setting to explain: the owner has none, or the form's search hides them all (kiln#301)
            _previews.TryGet(null, "", null, out _);
            _playback.Reset();
            y = SettingsDraw.Paragraph(ui, t, KilnText.T(owner.Fields.Count > 0 ? "settingspage.inspector.no_match" : "settingspage.inspector.none"), GameTextStyle.UiBody, UiToken.Sub, x0, top + 150 * s, w, s);
            End(ui, x0, y, s);
            return;
        }
        var caption = SettingsDraw.Fit(ui, KilnText.T("settingspage.inspector.caption"), GameTextStyle.UiCaption, w);  // a long translation: cut with "…"
        Centred(ui, t, x0, top + 155 * s, caption, GameTextStyle.UiCaption, null, s);
        // the raw id on demand (DESIGN.md: ids only in a raw "#" view), at the caption line's end
        // (as wide as its words need with the player's text scale, a little more than 40 units for its box); where the
        // caption leaves no room for it or its words would be cut there (a large Kiln size or text scale, a long
        // translation), on a line of its own under the caption, the rest of the panel moved down by that line
        var raw = KilnText.T("settingspage.inspector.raw");
        var rawNeed = ui.MeasureStyledText(raw, GameTextStyle.UiControl).Width + 40 * s;
        var rawW = Math.Max(Math.Min(w * 0.45f, 190 * s), Math.Min(w * 0.6f, rawNeed));
        var g = PageSettings.Grow(t);
        float rawY = top + 155 * s, below = 0;
        if (rawNeed > rawW || x0 + ui.MeasureStyledText(caption, GameTextStyle.UiCaption).Width + 16 * s > x1 - rawW)
        {
            rawW = Math.Min(w, rawNeed);
            below = 36 * s * g;
            rawY += below;
            ui.PlaceNextWidget(x0, rawY - 14 * s * g, x0 + rawW, rawY + 14 * s * g);
        }
        else ui.PlaceNextWidget(x1 - rawW, rawY - 14 * s * g, x1, rawY + 14 * s * g);
        // words wider than the whole column (the largest Kiln size and text scale) are smaller, not cut
        var rawFull = t.TypeOf(GameTextStyle.UiControl).Size;
        using (ui.TokenOverride(UiKit.Sized(t, GameTextStyle.UiControl, TextFit.SizeFor(rawNeed - 40 * s, rawW - 40 * s, rawFull, 14))))
            ui.CheckOption(raw + "##raw", ref _raw, new UiWidgetOptions { Compact = true });
        // a long word in the setting's name (German compounds at 150 % size and 140 % text scale) is smaller so it fits the column
        var titleType = t.TypeOf(TitleStyle);
        var titleFull = titleType.Size;
        var titleSize = titleFull;
        if (titleFull > 0 && w > 0)
        {
            var labelW = ui.MeasureStyledText(f.Label, TitleStyle).Width;
            if (labelW > w)
            {
                var maxWord = f.Label.IndexOf(' ') < 0 && f.Label.IndexOf('\n') < 0 ? labelW : 0f;
                if (maxWord == 0f)
                    foreach (var word in f.Label.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries))
                        maxWord = Math.Max(maxWord, ui.MeasureStyledText(word, TitleStyle).Width);
                titleSize = TextFit.SizeFor(maxWord, w, titleFull, 18);
            }
        }
        var titleLh = SettingsDraw.LineHeight(ui, t, TitleStyle, s);
        if (titleSize < titleFull)
        {
            titleLh *= titleSize / titleFull;
            var titleInk = titleType.Color == UiToken.Ink ? (UiToken?)null : UiToken.Ink;
            using (ui.TokenOverride(UiKit.Sized(t, TitleStyle, titleSize)))
                y = SettingsDraw.Paragraph(ui, t, f.Label, TitleStyle, titleInk, x0, top + TitleMiddle * s + below - titleLh / 2, w, s, titleLh);
        }
        else y = SettingsDraw.Paragraph(ui, t, f.Label, TitleStyle, UiToken.Ink, x0, top + TitleMiddle * s + below - titleLh / 2, w, s);
        var bodyLh = SettingsDraw.LineHeight(ui, t, AboutStyle, s);
        var textEnd = y;
        if (f.Description is { Length: > 0 } about)
            textEnd = SettingsDraw.Paragraph(ui, t, about, AboutStyle, UiToken.Sub, x0, y + TitleToAbout * s - (bodyLh + titleLh) / 2, w, s);
        if (f.Note is { Length: > 0 } note)
            textEnd = SettingsDraw.Paragraph(ui, t, note, GameTextStyle.UiSecondary, UiToken.Sub, x0, textEnd + 12 * s, w, s);

        // Optional local PNG / sprite-sheet preview under the description; absent, loading or invalid previews leave
        // the normal layout untouched. It is fitted to the column less the scroll bar's gutter whether or not the bar shows
        // (SettingPreviewLayout.FitWidth), left-aligned like a preview the height cap narrows: its size, and so the panel's
        // height, never swings with last frame's scroll range (kiln#340's on/off flicker).
        var preview = SettingPreviewResolver.Resolve(f, shown, highlightedChoice);
        var cy = textEnd - bodyLh / 2 + 65 * s;
        if (preview is not null && f.PreviewOwner is { } previewOwner &&
            _previews.TryGet(previewOwner, f.Key, preview, out var ready))
        {
            var (pw, ph) = SettingPreviewLayout.Fit(ready.Sheet.FrameWidth, ready.Sheet.FrameHeight,
                SettingPreviewLayout.FitWidth(xEnd - x0, s), panel.WindowHeight, s);
            if (pw > 0f && ph > 0f)
            {
                var previewY = textEnd + SettingPreviewLayout.TopGapUnits * s;
                var visible = SettingPreviewLayout.IsVisible(previewY, ph, p.WindowY, p.WindowHeight);
                var frame = _playback.Frame(previewOwner, f.Key, preview, ready.Sheet, ctx.NowMs, visible, t.ReducedMotion);
                var (u0, v0, u1, v1) = ready.Sheet.FrameUv(frame);
                var hl = Math.Max(1f, MathF.Round(s));
                ui.DrawRect(UiLayer.Window, x0, previewY, x0 + pw, previewY + ph, t[UiToken.Field]);
                SettingsDraw.MoveTo(ui, x0, previewY);
                ui.ImagePart(ready.Image, pw, ph, u0, v0, u1, v1);
                ui.DrawRect(UiLayer.Window, x0, previewY, x0 + pw, previewY + ph, t[UiToken.FieldEdge], 0, hl);
                cy = previewY + ph + SettingPreviewLayout.BottomGapUnits * s;
            }
            else _playback.Pause();
        }
        else
        {
            if (preview is null || f.PreviewOwner is null)
            {
                _previews.TryGet(null, f.Key, null, out _);
                _playback.Reset();
            }
            else _playback.Pause();
        }

        SettingsDraw.Divider(ui, x0, cy, KilnText.T("settingspage.inspector.value"), s);
        y = cy + 12 * s;
        foreach (var (k, v) in SettingsFacts.Value(f, shown)) y = Pair(ui, t, k, v, x0, x1, y, s);
        if (f.Kind == SettingControl.Choice && f.Visual != SettingVisual.None) y = VisualChoices(ui, t, f, shown, x0, x1, y, s);
        if (f is { Kind: SettingControl.Items, Items: { Many: true } spec }) y = ChosenItems(ui, t, spec, shown, x0, x1, y, s);
        cy = y + 34 * s;
        SettingsDraw.Divider(ui, x0, cy, KilnText.T("settingspage.inspector.scope"), s);
        y = cy + 12 * s;
        foreach (var (k, v) in SettingsFacts.Scope(f)) y = Pair(ui, t, k, v, x0, x1, y, s);
        if (f.Locked is { } locked) y = SettingsDraw.Paragraph(ui, t, locked, GameTextStyle.UiSecondary, UiToken.Sub, x0, y + 12 * s, w, s);
        if (SettingsFacts.Pending(f) is { } active)
        {
            // style.css #fieldinfo .pending: the badge, then what runs until the next launch, 62 under the last pair's middle
            var py = y + 26 * s;
            var bw = ui.MeasureStyledText(KilnText.T("settingspage.marker.restart"), GameTextStyle.UiMark).Width + 36 * s;
            ui.PlaceNextWidget(x0, py, x0 + bw, py + 30 * s);
            ui.StateBadge(KilnText.T("settingspage.marker.restart"), UiTone.Warn);
            y = py + 30 * s;
            // on its own line under the badge where it does not fit beside it: its end is the value in use
            if (ui.MeasureStyledText(active, GameTextStyle.UiSecondary).Width <= w - bw - 14 * s)
                Centred(ui, t, x0 + bw + 14 * s, py + 15 * s, active, GameTextStyle.UiSecondary, UiToken.Sub, s);
            else y = SettingsDraw.Paragraph(ui, t, active, GameTextStyle.UiSecondary, UiToken.Sub, x0, y + 8 * s, w, s);
        }
        if (f.Error is { } error) y = SettingsDraw.Paragraph(ui, t, error, GameTextStyle.UiSecondary, UiToken.Bad, x0, y + 12 * s, w, s);
        if (f.Kind == SettingControl.Slider && f.Editable && (f.SoftMin || f.SoftMax)) y = Exact(ui, ctx, t, owner, f, shown, apply, typed, x0, w, y);

        if (_raw && f.RawId.Length > 0) y = SettingsDraw.Paragraph(ui, t, f.RawId, GameTextStyle.UiSecondary, UiToken.Muted, x0, y + 18 * s, w, s);
        End(ui, x0, y, s);
    }

    // the panel's content ends at y (its scroll range)
    private static void End(UiDraw ui, float x0, float y, float s)
    {
        SettingsDraw.MoveTo(ui, x0, y);
        ui.Space(1, 1);
    }

    // one line of a style with its middle at cy
    private static void Centred(UiDraw ui, UiTokens t, float x, float cy, string text, GameTextStyle style, UiToken? ink, float s)
    {
        var h = ui.MeasureStyledText(text, style).Height;
        SettingsDraw.Text(ui, t, x, cy - h / 2, text, style, ink);
    }

    // A slider whose range only ends the slider: a value past it is typed here (ConfigScreens.TryNumber decides).
    private float Exact(UiDraw ui, ShellPageContext ctx, UiTokens t, SettingsOwner owner, SettingField f, object? shown,
        Action<string, object> apply, Func<string, string, object?> typed, float x0, float w, float y)
    {
        var s = ctx.Scale;
        if (_exactKey != owner.Id + "/" + f.Key)
        {
            _exactKey = owner.Id + "/" + f.Key;
            _exact = SettingsText.Exact(f, shown);
            _exactError = null;
        }
        y = SettingsDraw.Paragraph(ui, t, KilnText.T("settingspage.inspector.exact"), GameTextStyle.UiSecondary, UiToken.Sub, x0, y + 18 * s, w, s);
        ui.PlaceNextWidget(x0, y + 6 * s, x0 + Math.Min(w, 220 * s), y + 53 * s);
        ui.TextBox("##exact", ref _exact, "", 32, new UiWidgetOptions { Error = _exactError });
        var st = ui.LastWidget;
        if (st.Active) ctx.HoldKeys();
        if (st.Submitted)
        {
            if (typed(f.Key, _exact) is { } v)
            {
                apply(f.Key, v);
                _exactError = null;
            }
            else _exactError = KilnText.T("settingspage.inspector.exact_refused");
        }
        return y + (_exactError is null ? 53 : 75) * s;
    }

    private static readonly UiNineSliceOptions Stretched = new() { Stretch = true };

    // the setting's name and what it does, one step down the type scale from plate 16's window title (43) and body (24)
    // (HadToRegister 12-01: "the font is so large it makes description need a scroll bar on occasion"): a seven-line
    // description of the panel's width at 1920 x 1080 now fits over VALUE and SCOPE without scrolling
    internal const GameTextStyle TitleStyle = GameTextStyle.UiSubsection, AboutStyle = GameTextStyle.UiControl;
    // the name's middle under the panel's top, and its last line's middle to what it does' first (plate 16: 199 and 51 with
    // the larger type; the gaps between the lines stay as they were)
    internal const float TitleMiddle = 193, TitleToAbout = 42;

    // A swatch or item setting's choices (lane C6), as the form draws them: "Choices", then one line each, its tile (the
    // swatch's colour or the item's icon in a slot, the chosen one outlined in gold) and its name (the chosen one in ink).
    // Passive: no focus stops. Answers where it ends.
    private static float VisualChoices(UiDraw ui, UiTokens t, SettingField f, object? shown, float x0, float x1, float y, float s)
    {
        Centred(ui, t, x0, y + 21 * s, KilnText.T("settingspage.inspector.choices"), GameTextStyle.UiControl, UiToken.Sub, s);
        y += 42 * s;
        var chosen = f.ChoiceIndex(shown);
        const float tile = 26, line = 36;
        for (var i = 0; i < f.Choices.Count; i++)
        {
            var c = f.Choices[i];
            float ty0 = y + (line - tile) / 2 * s, ty1 = ty0 + tile * s, tx1 = x0 + tile * s;
            var edge = i == chosen ? t[UiToken.Gold] : c.Rarity ?? t[UiToken.FieldEdge];
            if (c.Swatch is { } colour)
            {
                ui.DrawRect(UiLayer.Window, x0, ty0, tx1, ty1, t[UiToken.Field]);
                ui.DrawRect(UiLayer.Window, x0 + 4 * s, ty0 + 4 * s, tx1 - 4 * s, ty1 - 4 * s, colour);
                ui.DrawRect(UiLayer.Window, x0, ty0, tx1, ty1, edge, 0, Math.Max(1, MathF.Round((i == chosen ? 2 : 1) * s)));
            }
            else SettingsDraw.ItemTile(ui, t, x0, ty0, tile, c.Item, edge, s, i == chosen ? 2 : 1);
            Centred(ui, t, x0 + (tile + 12) * s, y + line / 2 * s, SettingsDraw.Fit(ui, c.Label, GameTextStyle.UiControl, x1 - x0 - (tile + 12) * s),
                GameTextStyle.UiControl, i == chosen ? UiToken.Ink : UiToken.Sub, s);
            y += line * s;
        }
        ui.DrawRect(UiLayer.Window, x0, y + 5 * s, x1, y + 6 * s, t[UiToken.Rule].WithAlpha(102));
        return y + 6 * s;
    }

    // A list setting's items, as the visual choices: one line each, its icon and its name (what no item has: its text, muted), the
    // first ChosenShown and how many more there are. Passive: no focus stops. Answers where it ends.
    private static float ChosenItems(UiDraw ui, UiTokens t, SettingItemSpec spec, object? shown, float x0, float x1, float y, float s)
    {
        var texts = SettingItemLists.Parse(spec, shown);
        if (texts.Count == 0) return y;
        const float tile = 26, line = 36;
        y += 6 * s;
        // the last line says how many more; one more alone is shown instead of counted
        var count = texts.Count > ChosenShown + 1 ? ChosenShown : texts.Count;
        for (var i = 0; i < count; i++)
        {
            var id = SettingItemLists.IdOf(texts[i]);
            SettingsDraw.ItemTile(ui, t, x0, y + (line - tile) / 2 * s, tile, id, t[UiToken.FieldEdge], s);
            Centred(ui, t, x0 + (tile + 12) * s, y + line / 2 * s, SettingsDraw.Fit(ui, SettingItemLists.NameOf(texts[i]), GameTextStyle.UiControl,
                x1 - x0 - (tile + 12) * s), GameTextStyle.UiControl, id is null ? UiToken.Muted : UiToken.Ink, s);
            y += line * s;
        }
        if (count < texts.Count)
        {
            Centred(ui, t, x0 + (tile + 12) * s, y + line / 2 * s, "+" + (texts.Count - count).ToString(System.Globalization.CultureInfo.CurrentCulture),
                GameTextStyle.UiControl, UiToken.Sub, s);
            y += line * s;
        }
        ui.DrawRect(UiLayer.Window, x0, y + 5 * s, x1, y + 6 * s, t[UiToken.Rule].WithAlpha(102));
        return y + 6 * s;
    }

    // the most items of a list the panel names
    private const int ChosenShown = 12;

    // a key / value pair over a hairline, at least 42 units (the value right-aligned beside the key when both fit with
    // kPairGap between them, wrapped beside the key when there is room, else stacked right-aligned under the key so long
    // translations and large text scales never overlap or clip the key); answers where it ends
    private static float Pair(UiDraw ui, UiTokens t, string key, string value, float x0, float x1, float y, float s)
    {
        var w = x1 - x0;
        var gap = 18 * s;  // widgets_state.h kPairGap
        var lh = SettingsDraw.LineHeight(ui, t, GameTextStyle.UiControl, s);
        var rowH = Math.Max(42 * s, lh + 12 * s);
        var keyW = ui.MeasureStyledText(key, GameTextStyle.UiControl).Width;
        var valW = ui.MeasureStyledText(value, GameTextStyle.UiControl).Width;
        var sideRoom = w - keyW - gap;
        var sideMax = Math.Min(w * 0.7f, sideRoom);
        if (value.IndexOf('\n') < 0 && valW <= sideMax)
        {
            ui.PlaceNextWidget(x0, y, x1, y + rowH);
            ui.ValueRow(key, value);
            return y + rowH;
        }
        var cy = y + rowH * 0.5f;
        if (sideMax >= w * 0.35f)
        {
            var lines = SettingsDraw.Lines(ui, value, GameTextStyle.UiControl, sideMax);
            if (lines.Count > 0 && ui.MeasureStyledText(lines[0], GameTextStyle.UiControl).Width <= sideMax)
            {
                var h = Math.Max(rowH, lines.Count * lh + 16 * s);
                Centred(ui, t, x0, cy, key, GameTextStyle.UiControl, UiToken.Sub, s);
                for (var i = 0; i < lines.Count; i++)
                {
                    var line = SettingsDraw.Fit(ui, lines[i], GameTextStyle.UiControl, i == 0 ? sideMax : w);
                    var lw = ui.MeasureStyledText(line, GameTextStyle.UiControl).Width;
                    Centred(ui, t, Math.Max(i == 0 ? x0 + keyW + gap : x0, x1 - lw), cy + i * lh, line, GameTextStyle.UiControl, UiToken.Ink, s);
                }
                ui.DrawRect(UiLayer.Window, x0, y + h - 1, x1, y + h, t[UiToken.Rule].WithAlpha(102));
                return y + h;
            }
        }
        var stacked = SettingsDraw.Lines(ui, value, GameTextStyle.UiControl, w);
        var totalH = Math.Max(rowH, (stacked.Count + 1) * lh + 16 * s);
        Centred(ui, t, x0, cy, SettingsDraw.Fit(ui, key, GameTextStyle.UiControl, w), GameTextStyle.UiControl, UiToken.Sub, s);
        for (var i = 0; i < stacked.Count; i++)
        {
            var line = SettingsDraw.Fit(ui, stacked[i], GameTextStyle.UiControl, w);
            var lw = ui.MeasureStyledText(line, GameTextStyle.UiControl).Width;
            Centred(ui, t, Math.Max(x0, x1 - lw), cy + (i + 1) * lh, line, GameTextStyle.UiControl, UiToken.Ink, s);
        }
        ui.DrawRect(UiLayer.Window, x0, y + totalH - 1, x1, y + totalH, t[UiToken.Rule].WithAlpha(102));
        return y + totalH;
    }
}
