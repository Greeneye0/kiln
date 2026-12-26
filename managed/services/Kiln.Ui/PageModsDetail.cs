// SPDX-License-Identifier: MIT
// The Mods page's detail pane (lane C2; DESIGN.md "Reading the screen", "Information architecture"; plates 01, 12, 15; the
// mock's style.css .framed / .art / .orbit / .artwork / .artlabel / .detailbody / .eyeline / .byline / .description /
// .divider / .pair / .actions). The framed pane, top to bottom:
//  - the art header (239 units): the mod's icon, or its engine's emblem, in the orbit ring over the warm glow and the panels'
//    pattern, "MOD DETAILS" at its foot;
//  - the body (scrolls when it is long): the eyeline (KILN MOD and the state badge), the name, "By ... · Version ...", the
//    line to the mod's own page (ModHomepage.cs), the do-not-save warning of a package kiln-sfi flags (with the banner's Hide), the problem and what to do about it, the
//    description, INSTALLATION (Runs on, Load order or the missing requirement), the ids and paths on demand, the mod's
//    other entries in the game's menu, its status lines, ShroudForge's own block (news, waits, switch and settings), an
//    EMF mod's switch lines (EmfSwitch.cs) and SET's tools button;
//  - the actions, pinned (18 / 32 / 24 units): the gold main action (the mod's menu entry, ShroudForge's or an EMF mod's
//    Enable / Disable, else View installation / View error), the stone Settings (the Settings page's form of the mod: S,
//    X / Square), and the installation toggle when the main action is something else.
// The menu entries' directory (route "entries", the list's foot button) takes the pane's place: every entry mods added to
// the menu the player can open here, each doing what its row in the menu does (hidden ones included).
// Render thread only.

#pragma warning disable KILNX033 // the redesign's own use of its experimental surface

namespace Kiln;

internal sealed partial class PageMods
{
    // style.css .art 239, .detailbody 26 / 37, .actions 18 / 32 / 24, .orbit 255, .artlabel 31 / 16
    private const float ArtH = 239, BodyTop = 26, BodyX = 37, ActionsTop = 18, ActionsX = 32, ActionsBottom = 24, Orbit = 255,
        ArtLabelX = 31, ArtLabelBottom = 16, ActionGap = 12;

    private bool _focusPrimary, _focusSettings;
    private string? _rawKey;  // the mod whose ids and paths show (the installation action)
    private ModDetail? _detail;
    private (string? Key, long Snap, long Facts, int Text, bool Raw, bool? Switch, int Entries, bool Settings, bool Muted) _detailOf;
    private string? _allKey;  // the mod whose every version's notes show (WHAT'S NEW)

    private static readonly UiNineSliceOptions Stretched = new() { Stretch = true };

    /// <summary>The clipboard ("Copy path"; tests give their own).</summary>
    internal Func<string, bool> CopyText = ClipboardText.Set;
    /// <summary>The page's clock in milliseconds: "Copied", and the looks at the manifests (tests give their own).</summary>
    internal Func<long> NowMs = () => Environment.TickCount64;
    /// <summary>How long the action says "Copied" after a copy.</summary>
    internal const long CopiedMs = 1500;
    private string? _copiedKey;  // the mod whose path was asked for last
    private long _copiedAtMs;
    private bool _copyFailed;  // that copy did not reach the clipboard
    private ulong _copyFrame;  // the last frame that drew the action
    private int _revealCopy;  // frames left in which the action is kept in view (the details just opened)

    /// <summary>Puts the mod's whole path on the clipboard (the "Copy path" action); false when it has none or the
    /// clipboard refused. The line then says "Could not copy" for a moment where it would say "Copied".</summary>
    internal bool CopyPath(ModsRow row, ModDetail d)
    {
        if (d.Path is not { Length: > 0 } path) return false;
        var copied = CopyText(path);
        (_copiedKey, _copiedAtMs, _copyFailed) = (row.Key, NowMs(), !copied);
        return copied;
    }

    /// <summary>The path of <paramref name="row"/>'s mod was copied a moment ago (the action says "Copied").</summary>
    internal bool CopiedLately(ModsRow row) => !_copyFailed && AskedLately(row);

    /// <summary>A copy of <paramref name="row"/>'s path was refused a moment ago (the action says "Could not copy").</summary>
    internal bool CopyFailedLately(ModsRow row) => _copyFailed && AskedLately(row);

    private bool AskedLately(ModsRow row) => _copiedKey == row.Key && NowMs() - _copiedAtMs is >= 0 and < CopiedMs;

    private void DrawDetail(UiDraw ui, ShellPageContext ctx, PageRect r, CatalogSnapshot snap)
    {
        Place(ui, r.X, r.Y);
        if (!ui.BeginGamePanel("##kiln.mods.detail", UiPanelStyle.Framed, r.Width / _s, r.Height / _s)) return;
        try
        {
            if (ctx.Route == EntriesRoute)
            {
                EntriesDirectory(ui, ctx, r);
                return;
            }
            var row = _lib.Selected;
            // no picture where the detail has the page to itself (its back line is there) or the page is low
            var art = !_shape.Folded && !_shape.Short;
            if (art) Art(ui, r, row?.Mod);
            var top = art ? ArtH + BodyTop : _shape.Folded ? BackLineFoot : BodyTop;
            if (row is null)
            {
                if (_shape.Folded) BackLine(ui, ctx, r, _focusPrimary);
                var x = r.X + U(BodyX);
                var y = r.Y + U(top);
                Text(ui, x, y, KilnText.T("modspage.detail.caption"), GameTextStyle.UiCaption, 0, UiToken.CaptionGold);
                y += LineHeight(ui, GameTextStyle.UiCaption, 0) + U(9);
                Paragraph(ui, x, y, r.Width - U(2 * BodyX), KilnText.T("modspage.detail.pick"), GameTextStyle.UiSubsection, 0, UiToken.Ink);
                return;
            }
            var d = DetailOf(row, snap);
            var actionsH = U(ActionsTop + _t.Metric(UiMetric.ButtonHeight) + ActionsBottom);
            var body = new PageRect(r.X + U(BodyX), r.Y + U(top), r.Width - U(2 * BodyX), Math.Max(0, r.Height - U(top) - actionsH));
            // (nothing below to take the focus: the back line does)
            if (_shape.Folded) BackLine(ui, ctx, r, _focusPrimary && d.PrimaryDisabled && !d.InstallationAction);
            // a gap between what the detail says and the scroll rail beside it (the badge and the right-aligned values stood
            // at the rail), where the detail has the page or scrolled last frame
            var gap = _shape.Folded || _bodyScrolls ? U(10) : 0;
            Place(ui, body.X - gap, body.Y);
            var pad = gap > 0 ? ui.PushVar(UiStyleVar.WindowPadding, gap, 0) : default;
            var shown = ui.BeginChild("##kiln.mods.body", body.Width + gap, body.Height,
                UiChildFlags.NavFlattened | (gap > 0 ? UiChildFlags.Padding : UiChildFlags.None), UiWindowFlags.NoBackground);
            pad.Dispose();
            if (shown)
            {
                Body(ui, ctx, row, d);
                _bodyScrolls = ui.Cursor.ScrollMaxY > 0;
            }
            ui.EndChild();
            Actions(ui, ctx, r, row, d);
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    // The back line's middle and foot, units from the panel's top
    private const float BackLineMid = 36, BackLineFoot = 66;

    private bool _bodyScrolls;

    // Where the detail has the page to itself: "‹  Mods" at its top goes back to the list, as Back does
    private void BackLine(UiDraw ui, ShellPageContext ctx, PageRect r, bool focus)
    {
        var back = "‹  " + KilnText.T("shell.sections.mods");
        var (bw, bh) = Measure(ui, back, GameTextStyle.UiControl);
        var (x, y) = (r.X + U(BodyX), r.Y + U(BackLineMid) - bh / 2);
        if (focus) ui.FocusKeyboardHere();
        Place(ui, x - U(8), y - U(4));
        if (ui.Selectable("##kiln.mods.back", false, bw + U(16), bh + U(8)))
        {
            ctx.PopToRoot();
            _focusRow = true;
            UiGameLook.PlaySound(UiSound.Back);
        }
        var item = ui.LastItem;
        if (item.Focused) DetailFocused(ctx);
        Text(ui, x, y, back, GameTextStyle.UiControl, 0, item.Hovered ? UiToken.Ink : UiToken.CaptionGold);
    }

    // The detail of the selected row, made again only when something it says changed.
    private ModDetail DetailOf(ModsRow row, CatalogSnapshot snap)
    {
        var m = row.Mod;
        // ShroudForge's switch as its own block shows it (the last read and an edit waiting to be written; never a file read)
        var on = m.Engine == "shroudforge" && m.Folder is { } folder ? ShroudForgeUi.SwitchOn(folder)
            : m.Engine == "emf" ? EmfSwitchUi.SwitchOn(m) : null;
        var (entries, entriesHash) = EntriesOf(m);
        var settings = SettingsOf(row) is not null;
        var raw = _rawKey == row.Key;
        // the player's "Show after updates" for a Kiln mod with notes: read from the seen file's copy in memory (a worker reads
        // the file once), so the detail is made again when the switch changes
        var muted = false;
        if (ModsRules.ChangelogPart(m) is { } noted)
        {
            ModChangelogSeen.Shared.Want();
            muted = ModChangelogSeen.Shared.IsMuted(noted.Id);
        }
        var of = (row.Key, snap.Version, _facts.Stamp, KilnText.Generation, raw, on, entriesHash, settings, muted);
        if (_detail is not null && of == _detailOf) return _detail;
        _detailOf = of;
        return _detail = ModDetail.For(row, AboutCache.Get(m),
            new ModDetailFacts(snap.Side, snap, entries, settings, on, raw, muted, AboutCache.Failure(m)));
    }

    private static int HashOf(IReadOnlyList<GameMenuRow> rows)
    {
        var h = new HashCode();
        foreach (var r in rows) h.Add(r);
        return h.ToHashCode();
    }

    // The mod's own entries in the menu the player can open here (a Kiln mod's: Ui.Menus names their owner by its name),
    // looked up again only when the menu's list or the mod changed (with their hash for the detail's cache key).
    private (IReadOnlyList<GameMenuRow> Rows, CatalogMod? Mod, IReadOnlyList<GameMenuRow> Mine, int Hash) _entriesOf = ([], null, [], 0);

    private (IReadOnlyList<GameMenuRow> Mine, int Hash) EntriesOf(CatalogMod m)
    {
        if (_menuRows.Count == 0) return ([], 0);
        if (ReferenceEquals(_entriesOf.Rows, _menuRows) && ReferenceEquals(_entriesOf.Mod, m)) return (_entriesOf.Mine, _entriesOf.Hash);
        // a Kiln mod's, or those of a pair's Kiln part
        var names = m.Parts().Where(p => p.Engine == "kiln").Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        List<GameMenuRow>? mine = null;
        foreach (var e in _menuRows)
            if (e.Mod is { } owner && names.Contains(owner)) (mine ??= []).Add(e);
        IReadOnlyList<GameMenuRow> list = mine is null ? [] : mine;
        _entriesOf = (_menuRows, m, list, list.Count == 0 ? 0 : HashOf(list));
        return (list, _entriesOf.Hash);
    }

    // ---- the art header ----

    private void Art(UiDraw ui, PageRect r, CatalogMod? m)
    {
        float x0 = r.X, y0 = r.Y, x1 = r.Right, y1 = r.Y + U(ArtH);
        float w = x1 - x0, h = y1 - y0;
        // its own child region: what is drawn here is clipped to the header (style.css .art: overflow hidden)
        Place(ui, x0, y0);
        if (ui.BeginChild("##kiln.mods.art", w, h, UiChildFlags.None,
                UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse))
        {
            ArtGround(ui, x0, y0, w, h);
            var pattern = UiGameLook.Art(UiArt.PanelPattern);
            if (pattern is { State: UiArtState.Ready })  // (null without kiln.ui.theme's art)
            {
                var side = U(660);
                var pcy = y0 + h * 0.57f;
                ui.NineSlice(pattern, x0 + w / 2 - side / 2, pcy - side / 2, x0 + w / 2 + side / 2, pcy + side / 2, _t[UiToken.Pattern],
                    UiLayer.Window, Stretched);
            }
            // the orbit (.orbit): a thin gold ring 255 units across at 55 % height, a fainter one 11 units out, a line
            // fading out at each side
            float ox = x0 + w / 2, oy = y0 + h * 0.55f, rr = U(Orbit) / 2, hair = MathF.Max(1, U(1));
            var gold = _t[UiToken.CaptionGold];
            ui.DrawRect(UiLayer.Window, ox - rr, oy - rr, ox + rr, oy + rr, gold.WithAlpha(53), rr, hair);
            var ro = rr + U(11);
            ui.DrawRect(UiLayer.Window, ox - ro, oy - ro, ox + ro, oy + ro, gold.WithAlpha(28), ro, hair);
            var line = UiGameLook.Art(UiArt.GradientRight);
            if (line is { State: UiArtState.Ready })
            {
                ui.NineSlice(line, ox - rr - U(55), oy, ox - rr, oy + hair, gold.WithAlpha(94), UiLayer.Window, Stretched);
                ui.NineSlice(line, ox + rr, oy, ox + rr + U(55), oy + hair, gold.WithAlpha(94), UiLayer.Window,
                    new UiNineSliceOptions { Stretch = true, FlipX = true });
            }
            // the mod's icon (or its engine's emblem): 85 % x 97 % of the header, kept square
            if (m is not null && IconOf(m) is { } icon)
            {
                var side = MathF.Min(w * 0.85f, h * 0.97f);
                var cy = y0 + h / 2;
                ui.NineSliceImage(icon, ox - side / 2, cy - side / 2, ox + side / 2, cy + side / 2, Stretched);
            }
            // MOD DETAILS at its foot
            var label = KilnText.T("modspage.detail.caption");
            var (lw, lh) = Measure(ui, label, GameTextStyle.UiMark, 13);
            float bx = x0 + U(ArtLabelX), by1 = y1 - U(ArtLabelBottom), by0 = by1 - lh - U(8);
            ui.DrawRect(UiLayer.Window, bx, by0, bx + lw + U(16), by1, _t[UiToken.ListBottom]);
            Text(ui, bx + U(8), by0 + U(4), label, GameTextStyle.UiMark, 13, UiToken.Sub);
            // the framed panel's gold line over the art, as plate 01 draws it: the panel's frame drawn again here, where this
            // child clips it to the header (the panel drew it before this child covered it)
            FrameOverArt(ui, r);
        }
        ui.EndChild();
        ui.DrawRect(UiLayer.Window, x0, y1 - MathF.Max(1, U(1)), x1, y1, _t[UiToken.Divider]);
    }

    // The framed panel's frame (kiln.ui.widgets' panel_begin, KILN_UI_PANEL_FRAMED: the game's frame 4 units outside the panel,
    // its edge the theme's frame edge, no centre) over the panel's whole rectangle.
    private void FrameOverArt(UiDraw ui, PageRect r)
    {
        var frame = UiGameLook.Art(UiArt.FrameFull);
        if (frame is not { State: UiArtState.Ready }) return;
        float fe = _t.Metric(UiMetric.FrameEdge) * _s, o = 4 * _s;
        ui.NineSlice(frame, r.X - o, r.Y - o, r.Right + o, r.Bottom + o, Color.White, UiLayer.Window,
            new UiNineSliceOptions { Edge = (fe, fe, fe, fe), NoCenter = true });
    }

    // The header's ground: the mock's radial gradient (style.css .art at 52 % 85 %: warm at the middle, the list's slate at
    // 34 %, darker at 67 %, the darkest at the edge) as nested rounded shapes, outermost first (the child clips them).
    private void ArtGround(UiDraw ui, float x0, float y0, float w, float h)
    {
        const int levels = 18;
        float cx = x0 + w * 0.52f, cy = y0 + h * 0.85f, rx = w * 0.67f, ry = h * 0.92f;
        ui.DrawRect(UiLayer.Window, x0, y0, x0 + w, y0 + h, Ground(1));
        for (var k = 0; k < levels; k++)
        {
            var t = 1 - (float)k / levels;
            float ex = rx * t, ey = ry * t;
            ui.DrawRect(UiLayer.Window, cx - ex, cy - ey, cx + ex, cy + ey, Ground(t - 0.5f / levels), ey);
        }
    }

    // The gradient's colour at t (0 the middle, 1 the edge), from the tokens: the warm middle is the selected row's slate
    // with a quarter of Kiln's ember.
    private Color Ground(float t)
    {
        var warm = Mix(_t[UiToken.Selected], _t[UiToken.Ember], 0.25f);
        if (t <= 0.34f) return Mix(warm, _t[UiToken.Selected], t / 0.34f);
        if (t <= 0.67f) return Mix(_t[UiToken.Selected], _t[UiToken.ListTop], (t - 0.34f) / 0.33f);
        return Mix(_t[UiToken.ListTop], _t[UiToken.ListBottom], Math.Clamp((t - 0.67f) / 0.33f, 0, 1));
    }

    private static Color Mix(Color a, Color b, float k)
    {
        byte L(byte x, byte y) => (byte)Math.Clamp(MathF.Round(x + (y - x) * k), 0, 255);
        return new Color(L(a.R, b.R), L(a.G, b.G), L(a.B, b.B), L(a.A, b.A));
    }

    /// <summary>Opens a mod's page (Client.OpenUrl asks the player first; tests give their own).</summary>
    internal Func<string, bool> OpenUrl = static url =>
    {
        _ = Client.OpenUrl(url);  // the dialog answers later; the click's part is done
        return true;
    };

    /// <summary>The line of the mod's own page was chosen: false when the mod names none.</summary>
    internal bool OpenHomepage(ModDetail d) => d.Homepage is { Length: > 0 } url && OpenUrl(url);

    // The mod's own page under the byline: a quiet line at the left (a selectable: the pointer, A / Enter); the link's
    // dialog names the host and asks before anything opens. A long host goes on over lines: cut short, its end (the site)
    // would be what is missing.
    private void HomepageLine(UiDraw ui, ShellPageContext ctx, ModDetail d, float width)
    {
        var words = Wrap(ui, d.HomepageLabel, GameTextStyle.UiSecondary, 17, width - U(8));
        var lh = LineHeight(ui, GameTextStyle.UiSecondary, 17);
        var h = words.Length * lh + U(16);
        using (ui.PushColor(UiColorSlot.Header, Color.Black.WithAlpha(0)))
        using (ui.PushColor(UiColorSlot.HeaderHovered, _t[UiToken.Hover]))
        using (ui.PushColor(UiColorSlot.HeaderActive, _t[UiToken.Selected]))
            if (ui.Selectable("##kiln.mods.homepage", false, width, h)) OpenHomepage(d);
        var it = ui.LastItem;
        if (it.Focused) ctx.Focused(FocusPrimary);
        for (var i = 0; i < words.Length; i++)
            Text(ui, it.MinX + U(4), it.MinY + U(8) + i * lh, words[i], GameTextStyle.UiSecondary, 17, it.Hovered || it.Focused ? UiToken.Ink : UiToken.CaptionGold);
    }

    // ---- the body ----

    private void Body(UiDraw ui, ShellPageContext ctx, ModsRow row, ModDetail d)
    {
        var m = row.Mod;
        var c = ui.Cursor;
        var w = c.AvailWidth;
        using (ui.PushVar(UiStyleVar.ItemSpacing, 0, 0))
        {
            // the eyeline: KILN MOD and the badge
            var x = c.ScreenX;
            var y = c.ScreenY;
            var capH = LineHeight(ui, GameTextStyle.UiCaption, 0);
            var badgeW = Measure(ui, d.Badge, GameTextStyle.UiSecondary, 17).W + U(9 * 2 + 7 + 12);
            var badgeH = U(29);
            var eyeH = MathF.Max(capH, badgeH);
            Text(ui, x, y + (eyeH - capH) / 2, Fit(ui, d.Caption, GameTextStyle.UiCaption, 0, w - badgeW - U(12)), GameTextStyle.UiCaption, 0,
                UiToken.CaptionGold);
            ui.PlaceNextWidget(x + w - badgeW, y + (eyeH - badgeH) / 2, x + w, y + (eyeH + badgeH) / 2);
            ui.StateBadge(d.Badge, d.Tone);
            y += eyeH + U(3);  // .eyeline's 9 less the title's line box above its capitals
            // the name and the byline
            y += Paragraph(ui, x, y, w, d.Title, GameTextStyle.UiWindowTitle, 0, UiToken.Ink);
            if (d.Byline.Length > 0) y += U(8) + Byline(ui, x, y + U(8), w, d.Byline);
            Advance(ui, c, y);
            if (d.Homepage is not null) HomepageLine(ui, ctx, d, w);
            if (d.DoNotSave is { } warning) Safety(ui, ctx, warning, w);
            if (d.Problem is not null) Problem(ui, d);
            DuplicateWarning(ui, ctx, row, w);
            if (d.MetadataError is not null) MetadataWarning(ui, d.MetadataError);
            // the description
            c = ui.Cursor;
            y = c.ScreenY + U(21);
            y += Paragraph(ui, c.ScreenX, y, w, d.Description, GameTextStyle.UiBody, 0, UiToken.Ink) + U(14);
            Advance(ui, c, y);
            // WHAT'S NEW: a Kiln mod's notes per version (its manifest's "changelog")
            if (d.Changelog.Count > 0) WhatsNew(ui, ctx, row, d, w);
            // INSTALLATION: where it runs, its load order or the missing requirement; the ids and paths on demand
            ui.SectionDivider(KilnText.T("modspage.detail.installation"));
            foreach (var (key, value) in d.Pairs) ui.ValueRow(key, value);
            if (d.InstallationAction)
            {
                // A profile-disabled EMF mod cannot be enabled here. Its installation link is still usable.
                if (_focusPrimary && d.PrimaryDisabled)
                {
                    ui.FocusKeyboardHere();
                    _focusPrimary = false;
                }
                DetailsToggle(ui, ctx, row, w);
            }
            if (_rawKey == row.Key) Raw(ui, ctx, row, d, w);
            if (d.MoreEntries.Count > 0)
            {
                Gap(ui, 16);
                ui.SectionDivider(KilnText.T("modspage.detail.entries"));
                foreach (var e in d.MoreEntries) EntryRow(ui, ctx, e, false, w);
            }
            if (m.Engine == "kiln") Status(ui, m, w);
            if (m.Companion is { Engine: "kiln" } settingsPart) Status(ui, settingsPart, w);
        }
        // the engines' own blocks keep their drawing (plain ImGui in the player's look): ShroudForge's news, waits, switch
        // and settings; SET's tools button
        var k = _s / (ui.Scale > 0 ? ui.Scale : 1);
        if (m.Engine == "shroudforge")
        {
            Gap(ui, 16);
            // its switch is this pane's Enable / Disable action: not a second on/off box
            using (ui.FontSize(17 * k)) ShroudForgeUi.Draw(ui, m.Parts()[0], _s, k, Caption, switchShown: d.Primary is not (ModPrimaryAction.Enable or ModPrimaryAction.Disable));
        }
        if (d.SwitchNotes.Count > 0)
        {
            Gap(ui, 16);
            EmfSwitchUi.Draw(ui, m, d.SwitchNotes, k);
        }
        if (m.Engine == "set")
        {
            Gap(ui, 16);
            using (ui.FontSize(17 * k)) SetTools.Draw(ui, m);
        }
        Gap(ui, 12);
    }

    // "By Iona Vale · Version 1.4.2": the middle dot in the divider's colour with room around it (style.css .byline i);
    // a translation without the dot is drawn as it is. Returns its height.
    private float Byline(UiDraw ui, float x, float y, float width, string text)
    {
        var dot = text.IndexOf('·');
        if (dot <= 0 || dot >= text.Length - 1) return Paragraph(ui, x, y, width, text, GameTextStyle.UiSecondary, 20, UiToken.Sub);
        string a = text[..dot].TrimEnd(), b = text[(dot + 1)..].TrimStart();
        var (aw, ah) = Measure(ui, a, GameTextStyle.UiSecondary, 20);
        var dw = Measure(ui, "·", GameTextStyle.UiSecondary, 20).W;
        var bw = Measure(ui, b, GameTextStyle.UiSecondary, 20).W;
        var gap = U(10);
        if (aw + dw + bw + 2 * gap > width) return Paragraph(ui, x, y, width, a + " · " + b, GameTextStyle.UiSecondary, 20, UiToken.Sub);
        Text(ui, x, y, a, GameTextStyle.UiSecondary, 20, UiToken.Sub);
        Text(ui, x + aw + gap, y, "·", GameTextStyle.UiSecondary, 20, UiToken.Divider);
        Text(ui, x + aw + gap + dw + gap, y, b, GameTextStyle.UiSecondary, 20, UiToken.Sub);
        return MathF.Max(ah, LineHeight(ui, GameTextStyle.UiSecondary, 20));
    }

    // WHAT'S NEW: the mod's notes per version, from its manifest (Kiln mods only; anywhere the Kiln menu opens, in a world too: only
    // the main menu's window is main-menu-only). The newest version shows, every version on demand, and "Show after updates" is
    // the window's mute for this mod (on = the window shows it; it never changes what was seen).
    private void WhatsNew(UiDraw ui, ShellPageContext ctx, ModsRow row, ModDetail d, float width)
    {
        ui.SectionDivider(KilnText.T("modspage.detail.whatsnew"));
        var all = _allKey == row.Key;
        var c = ui.Cursor;
        var y = c.ScreenY + U(8);
        // an entry's caption and bullets are made once (ModChangelogScreen.Drawn), not every frame
        for (int i = 0, n = all ? d.Changelog.Count : 1; i < n; i++)
        {
            var e = ModChangelogScreen.Drawn(d.Changelog[i]);
            Text(ui, c.ScreenX, y, Fit(ui, e.Caption, GameTextStyle.UiCaption, 16, width), GameTextStyle.UiCaption, 16, UiToken.CaptionGold);
            y += LineHeight(ui, GameTextStyle.UiCaption, 16) + U(6);
            foreach (var bullet in e.Bullets)
            {
                Text(ui, c.ScreenX + U(6), y, "•", GameTextStyle.UiBody, 20, UiToken.CaptionGold);
                y += Paragraph(ui, c.ScreenX + U(24), y, Math.Max(U(40), width - U(24)), bullet, GameTextStyle.UiBody, 20, UiToken.Ink) + U(5);
            }
            y += U(10);
        }
        Advance(ui, c, y);
        if (d.Changelog.Count > 1) VersionsToggle(ui, ctx, row, d.Changelog.Count, all, width);
        Gap(ui, 6);
        var after = !d.ChangelogMuted;
        if (ui.Toggle(KilnText.T("modspage.detail.whatsnew_after") + "##kiln.mods.changelog", ref after))
        {
            var noted = ModsRules.ChangelogPart(row.Mod) ?? row.Mod;
            _ = ModChangelogSeen.Shared.SetMuted(noted.Id, !after, noted.Version);
        }
        if (ui.LastWidget.Focused) ctx.Focused(FocusPrimary);
        Gap(ui, 14);
    }

    // "Show every version (5)" / "Show only the newest": a quiet line under the newest notes (a selectable: the pointer, A / Enter).
    private void VersionsToggle(UiDraw ui, ShellPageContext ctx, ModsRow row, int count, bool all, float width)
    {
        var words = all ? KilnText.T("modspage.detail.whatsnew_less") : KilnText.T("modspage.detail.whatsnew_all", ("count", count));
        var (tw, th) = Measure(ui, words, GameTextStyle.UiSecondary, 17);
        var h = th + U(16);
        using (ui.PushColor(UiColorSlot.Header, Color.Black.WithAlpha(0)))
        using (ui.PushColor(UiColorSlot.HeaderHovered, _t[UiToken.Hover]))
        using (ui.PushColor(UiColorSlot.HeaderActive, _t[UiToken.Selected]))
            if (ui.Selectable("##kiln.mods.whatsnew.all", false, width, h)) _allKey = all ? null : row.Key;
        var it = ui.LastItem;
        if (it.Focused) ctx.Focused(FocusPrimary);
        Text(ui, it.MaxX - tw - U(4), it.MinY + (h - th) / 2, words, GameTextStyle.UiSecondary, 17, it.Hovered || it.Focused ? UiToken.Ink : UiToken.Muted);
    }

    // The installation's ids and paths on demand when the main action is something else: a quiet line under the pairs
    // (a selectable: the pointer, A / Enter).
    private void DetailsToggle(UiDraw ui, ShellPageContext ctx, ModsRow row, float width)
    {
        var shown = _rawKey == row.Key;
        var words = KilnText.T(shown ? "modspage.detail.hide_details" : "modspage.detail.show_details");
        var (tw, th) = Measure(ui, words, GameTextStyle.UiSecondary, 17);
        var c = ui.Cursor;
        var h = th + U(16);
        using (ui.PushColor(UiColorSlot.Header, Color.Black.WithAlpha(0)))
        using (ui.PushColor(UiColorSlot.HeaderHovered, _t[UiToken.Hover]))
        using (ui.PushColor(UiColorSlot.HeaderActive, _t[UiToken.Selected]))
            if (ui.Selectable("##kiln.mods.details", false, width, h)) ToggleRaw(row);
        var it = ui.LastItem;
        if (it.Focused) DetailFocused(ctx);
        Text(ui, it.MaxX - tw - U(4), it.MinY + (h - th) / 2, words, GameTextStyle.UiSecondary, 17, it.Hovered || it.Focused ? UiToken.Ink : UiToken.Muted);
    }

    // "Copy path" under the folder: a quiet line like the details' own (a selectable: the pointer, A / Enter), "Copied"
    // for a moment after it, "Could not copy" when the clipboard refused. The moment ends when the line is gone for a frame
    // (another mod, closed details) or the page is (Hidden): what shows when the player comes back offers the copy again.
    private void CopyPathAction(UiDraw ui, ShellPageContext ctx, ModsRow row, ModDetail d, float width)
    {
        if (ui.FrameNumber - _copyFrame > 1) _copiedKey = null;
        _copyFrame = ui.FrameNumber;
        var failed = CopyFailedLately(row);
        var words = Fit(ui, KilnText.T(failed ? "modspage.detail.path_not_copied" : CopiedLately(row) ? "modspage.detail.path_copied" : "modspage.detail.copy_path"),
            GameTextStyle.UiSecondary, 17, width - U(8));
        var (tw, th) = Measure(ui, words, GameTextStyle.UiSecondary, 17);
        var h = th + U(16);
        using (ui.PushColor(UiColorSlot.Header, Color.Black.WithAlpha(0)))
        using (ui.PushColor(UiColorSlot.HeaderHovered, _t[UiToken.Hover]))
        using (ui.PushColor(UiColorSlot.HeaderActive, _t[UiToken.Selected]))
            if (ui.Selectable("##kiln.mods.copypath", false, width, h)) CopyPath(row, d);
        var it = ui.LastItem;
        if (it.Focused) ctx.Focused(FocusPrimary);
        // The details open under the description, often below the pane's edge, where the arrows and the pad never find the
        // line from the button (ImGui skips what a pane hides). A few frames: the new scroll bar wraps the folder once more.
        if (_revealCopy > 0)
        {
            _revealCopy--;
            var view = ui.Cursor;
            if (it.MaxY > view.WindowY + view.WindowHeight) ui.ScrollHere(1);
        }
        Text(ui, it.MaxX - tw - U(4), it.MinY + (h - th) / 2, words, GameTextStyle.UiSecondary, 17,
            failed ? UiToken.Bad : it.Hovered || it.Focused ? UiToken.Ink : UiToken.Muted);
    }

    // The cursor of the body to `y` (screen pixels): what was drawn by hand above it takes its room.
    private static void Advance(UiDraw ui, in UiCursor from, float y)
    {
        var h = y - from.ScreenY;
        if (h > 0) ui.Space(1, h);
    }

    private void Gap(UiDraw ui, float units) => ui.Space(1, U(units));

    // A section caption for the engines' own blocks (ShroudForgeUi's label callback): the design's divider.
    private void Caption(UiDraw ui, string text, float s)
    {
        Gap(ui, 8);
        ui.SectionDivider(text);
    }

    // kiln-sfi's warning for this package: the whole text, and the banner's Hide (DESIGN: kept with its package).
    private void Safety(UiDraw ui, ShellPageContext ctx, SfiWarning w, float width)
    {
        var tone = w.MustNotSave ? UiToken.Bad : UiToken.Warn;
        var hidden = !SfiSafetyNotice.Model.BannerUp;
        (string Text, GameTextStyle Style, float Size, UiToken Ink)[] lines =
        [
            (w.MustNotSave ? KilnText.T("modspage.safety.do_not_save") : KilnText.T("modspage.safety.off_this_start"), GameTextStyle.UiCaption, 0, tone),
            (SfiSafetyNotice.StatusLine(w), GameTextStyle.UiSecondary, 18, tone),
            (w.Text, GameTextStyle.UiSecondary, 18, UiToken.Ink),
            (hidden ? KilnText.T("modspage.safety.hidden") : "", GameTextStyle.UiSecondary, 17, UiToken.Muted),
        ];
        var buttonH = hidden ? 0 : U(_t.Metric(UiMetric.ButtonHeight) * 0.8f) + U(12);
        var (x, y) = Box(ui, width, tone, lines, buttonH);
        if (hidden) return;
        var c = ui.Cursor;
        Place(ui, x, y);
        if (ui.ActionButton(KilnText.T("modspage.safety.hide") + "##kiln.mods.sfi.hide", UiButtonKind.Secondary,
                new UiWidgetOptions { Compact = true }))
            SfiSafetyNotice.Model.Dismiss();
        if (ui.LastWidget.Focused) ctx.Focused(FocusPrimary);
        Place(ui, c.ScreenX, c.ScreenY);  // after the box, where Box left the cursor
    }

    // The player-facing issue and what to do about it, before the diagnostics: a tinted box with its tone's edge.
    private void Problem(UiDraw ui, ModDetail d)
    {
        var tone = d.ProblemTone switch { UiTone.Bad => UiToken.Bad, UiTone.Warn => UiToken.Warn, UiTone.Ok => UiToken.Ok, _ => UiToken.Info };
        Box(ui, ui.Cursor.AvailWidth, tone,
            [(d.Problem ?? "", GameTextStyle.UiControl, 0, UiToken.Ink), (d.Help ?? "", GameTextStyle.UiSecondary, 18, UiToken.Sub)], 0);
    }

    // Shown when refreshing the mod's manifest metadata failed while the last readable details remain displayed.
    private void MetadataWarning(UiDraw ui, string text) =>
        Box(ui, ui.Cursor.AvailWidth, UiToken.Warn, [(text, GameTextStyle.UiSecondary, 18, UiToken.Ink)], 0);

    // A tinted box with its tone's edge 16 units under the cursor, holding `lines` (empty ones left out) and `extra` pixels
    // after them (a button the caller places there): the box first, then the text over it. The cursor goes after the box;
    // returns where the extra room starts.
    private (float X, float Y) Box(UiDraw ui, float width, UiToken tone,
        IReadOnlyList<(string Text, GameTextStyle Style, float Size, UiToken Ink)> lines, float extra)
    {
        var c = ui.Cursor;
        var top = c.ScreenY + U(16);
        float x = c.ScreenX + U(16), inner = width - U(28);
        var h = U(12);
        foreach (var l in lines)
            if (l.Text.Length > 0) h += Wrap(ui, l.Text, l.Style, l.Size, inner).Length * LineHeight(ui, l.Style, l.Size) + U(6);
        var extraAt = top + h;
        h += extra + U(6);
        ui.DrawRect(UiLayer.Window, c.ScreenX, top, c.ScreenX + width, top + h, _t[tone].WithAlpha(24));
        ui.DrawRect(UiLayer.Window, c.ScreenX, top, c.ScreenX + MathF.Max(2, U(3)), top + h, _t[tone]);
        var y = top + U(12);
        foreach (var l in lines)
            if (l.Text.Length > 0) y += Paragraph(ui, x, y, inner, l.Text, l.Style, l.Size, l.Ink) + U(6);
        Advance(ui, c, top + h);
        return (x, extraAt);
    }

    // The ids and paths, shown on demand (the installation action): the id and engine as pairs, the folder wrapped, the
    // dependencies with their state.
    private void Raw(UiDraw ui, ShellPageContext ctx, ModsRow row, ModDetail d, float width)
    {
        for (var i = 0; i < d.Raw.Count; i++)
        {
            var (key, value) = d.Raw[i];
            var c = ui.Cursor;
            var kw = Measure(ui, key, GameTextStyle.UiControl).W;
            if (Measure(ui, value, GameTextStyle.UiControl).W <= width - kw - U(18))
            {
                ui.ValueRow(key, value);
                if (i == d.PathRow) CopyPathAction(ui, ctx, row, d, width);
                continue;
            }
            // a long value (a folder): the key, then the value wrapped under it
            var y = c.ScreenY + U(10);
            y += Paragraph(ui, c.ScreenX, y, width, key, GameTextStyle.UiControl, 0, UiToken.Sub) + U(4);
            y += Paragraph(ui, c.ScreenX, y, width, value, GameTextStyle.UiSecondary, 17, UiToken.Ink) + U(10);
            ui.DrawRect(UiLayer.Window, c.ScreenX, y - MathF.Max(1, U(1)), c.ScreenX + width, y, _t[UiToken.Rule]);
            Advance(ui, c, y);
            if (i == d.PathRow) CopyPathAction(ui, ctx, row, d, width);
        }
        if (d.EngineNotes.Length > 0)
        {
            var en = ui.Cursor;
            Advance(ui, en, en.ScreenY + U(10) + Paragraph(ui, en.ScreenX, en.ScreenY + U(10), width, d.EngineNotes, GameTextStyle.UiSecondary, 17,
                UiToken.Muted) + U(4));
        }
        if (d.Needs.Count == 0) return;
        var at = ui.Cursor;
        var ny = at.ScreenY + U(12);
        ny += Paragraph(ui, at.ScreenX, ny, width, KilnText.T("modspage.detail.needs"), GameTextStyle.UiControl, 0, UiToken.Sub) + U(4);
        foreach (var (text, tone) in d.Needs)
        {
            var ink = tone switch { UiTone.Bad => UiToken.Bad, UiTone.Info => UiToken.Muted, _ => UiToken.Ink };
            ny += Paragraph(ui, at.ScreenX + U(12), ny, width - U(12), text, GameTextStyle.UiSecondary, 18, ink) + U(2);
        }
        Advance(ui, at, ny + U(8));
    }

    // What a Kiln mod says about itself (StatusLines: a worker refreshes them; never on the render thread).
    private void Status(UiDraw ui, CatalogMod m, float width)
    {
        IReadOnlyList<ModStatus> status;
        try { status = StatusLines.Snapshot(TimeSpan.FromMilliseconds(500)); }
        catch (Exception) { status = []; }
        ModStatus? mine = null;
        foreach (var x in status)  // (a loop: no closure a frame)
            if (x.ModId == m.Id)
            {
                mine = x;
                break;
            }
        if (mine is not { Lines.Count: > 0 }) return;
        Gap(ui, 16);
        ui.SectionDivider(KilnText.T("modspage.detail.status"));
        var c = ui.Cursor;
        var y = c.ScreenY + U(8);
        foreach (var line in mine.Lines) y += Paragraph(ui, c.ScreenX, y, width, line, GameTextStyle.UiSecondary, 18, UiToken.Ink) + U(4);
        Advance(ui, c, y);
    }

    // One entry of the game's menu: its Open button, its words, and (in the directory) its mod and whether the menu shows it.
    private void EntryRow(UiDraw ui, ShellPageContext ctx, GameMenuRow e, bool owner, float width)
    {
        var c = ui.Cursor;
        var bh = U(_t.Metric(UiMetric.ButtonHeight) * 0.8f);
        var open = KilnText.T("mods.menus.open");
        var bw = Measure(ui, open, GameTextStyle.UiButton).W + U(2 * _t.Metric(UiMetric.ButtonEdge) + 16);
        var y = c.ScreenY + U(8);
        ui.PlaceNextWidget(c.ScreenX, y, c.ScreenX + bw, y + bh);
        if (ui.ActionButton(open + "##kiln.mods.entry." + e.Handle, UiButtonKind.Secondary, new UiWidgetOptions { Compact = true }))
            Activate(ctx, e);
        if (ui.LastWidget.Focused) ctx.Focused(FocusPrimary);
        var tx = c.ScreenX + bw + U(16);
        var tw = width - bw - U(16);
        var th = LineHeight(ui, GameTextStyle.UiControl, 0);
        var sub = owner ? e.Drawn ? e.Mod ?? KilnText.T("mods.menus.plugin") : KilnText.T("mods.menus.hidden", ("mod", e.Mod ?? KilnText.T("mods.menus.plugin"))) : "";
        var sh = sub.Length > 0 ? LineHeight(ui, GameTextStyle.UiSecondary, 17) : 0;
        var ty = y + (bh - th - sh) / 2;
        Text(ui, tx, ty, Fit(ui, e.Text, GameTextStyle.UiControl, 0, tw), GameTextStyle.UiControl, 0, UiToken.Ink);
        if (sub.Length > 0) Text(ui, tx, ty + th, Fit(ui, sub, GameTextStyle.UiSecondary, 17, tw), GameTextStyle.UiSecondary, 17, UiToken.Muted);
        Advance(ui, c, y + MathF.Max(bh, th + sh) + U(4));
    }

    // Does what choosing the entry in its menu does: out of the entry's way first (its action runs after the next game UI
    // frame and may open a view of its own that a later close would shut again).
    private static void Activate(ShellPageContext ctx, GameMenuRow e)
    {
        ctx.Close();
        if (!GameMenuEntries.Activate(e.Handle)) Hud.Toast(KilnText.T("mods.menus.unavailable", ("entry", e.Text)), ToastKind.Warning);
    }

    // ---- the actions ----

    private void Actions(UiDraw ui, ShellPageContext ctx, PageRect r, ModsRow row, ModDetail d)
    {
        var bh = U(_t.Metric(UiMetric.ButtonHeight));
        var y = r.Bottom - U(ActionsBottom) - bh;
        Place(ui, r.X + U(ActionsX), y);
        var settings = d.Settings ? KilnText.T("modspage.detail.settings") : "";
        // the square-ended stone fits its label (.action padding), not the widget's 170-unit least width
        var sw = d.Settings ? Measure(ui, settings, GameTextStyle.UiButton).W / _s + 44 : 0;
        if (_focusPrimary && !d.PrimaryDisabled) ui.FocusKeyboardHere();
        _focusPrimary = false;
        // a mod's own entry names the main action: its words on one line that leaves room for Settings in the pane, and
        // never ImGui's id syntax (the id is the page's own, "###": the focus stays on the button when its words change)
        var room = r.Width - U(2 * ActionsX) - (d.Settings ? U(sw + ActionGap) : 0) - U(2 * _t.Metric(UiMetric.ButtonEdge) + 16);
        if (ui.ActionButton(PrimaryText(ui, d.PrimaryLabel, room) + "###kiln.mods.primary", UiButtonKind.Primary,
                new UiWidgetOptions { Disabled = d.PrimaryDisabled }) && !d.PrimaryDisabled)
            Primary(ctx, row, d);
        if (ui.LastWidget.Focused) DetailFocused(ctx);
        if (d.Settings)
        {
            ui.SameLine(0, U(ActionGap));
            if (_focusSettings)
            {
                ui.FocusKeyboardHere();
                _focusSettings = false;
            }
            if (ui.ActionButton(settings + "##kiln.mods.settings", UiButtonKind.Secondary, new UiWidgetOptions { Width = sw }))
                OpenSettings(ctx, SettingsOf(row) ?? row.Mod.Id);
            if (ui.LastWidget.Focused) ctx.Focused(FocusSettings);  // back from Settings: focus here again
        }
        else _focusSettings = false;
    }

    private (string Label, string Words) _primaryWords = ("", "");

    // The main action's words as a button label: one plain line in which "##" never starts the label's id part (made again
    // when the words change), cut with "..." to `room` pixels (one measure a frame when it fits).
    private string PrimaryText(UiDraw ui, string label, float room)
    {
        if (label != _primaryWords.Label) _primaryWords = (label, ModsRules.ButtonWords(label));
        return Fit(ui, _primaryWords.Words, GameTextStyle.UiButton, 0, Math.Max(U(40), room));
    }

    private void Primary(ShellPageContext ctx, ModsRow row, ModDetail d)
    {
        switch (d.Primary)
        {
            case ModPrimaryAction.MenuEntry when d.PrimaryEntry is { } e:
                Activate(ctx, e);
                break;
            case ModPrimaryAction.TryAgain:
                TryAgain(row);
                break;
            case ModPrimaryAction.Enable when row.Mod.Engine == "emf":
                EmfSwitchUi.Set(row.Mod, true);
                break;
            case ModPrimaryAction.Disable when row.Mod.Engine == "emf":
                AskThen(ModAsk.Disable, row.Title, () => EmfSwitchUi.Set(row.Mod, false));
                break;
            case ModPrimaryAction.Enable when row.Mod.Folder is { } folder:
                Switch(folder, true);
                break;
            case ModPrimaryAction.Disable when row.Mod.Folder is { } folder:
                AskThen(ModAsk.Disable, row.Title, () => Switch(folder, false));
                break;
            default:
                ToggleRaw(row);
                break;
        }
    }

    // The crash guard's Try again: off the list. A Kiln mod loads at once in the menu; in a world (where a crash would cost what
    // is not saved yet), and for every other loader's mod, it starts at the next game start. A pair's: each part it skips.
    private static void TryAgain(ModsRow row)
    {
        bool found = false, later = false;
        foreach (var m in row.Mod.Parts())
        {
            if (m.SkippedStartId is not { } id || !Kiln.Mods.TryAgain(m.Engine, id)) continue;
            found = true;
            if (m.Engine == "kiln" && !Client.InGame)
                Kiln.Mods.Reload(m.Id, r =>
                {
                    if (!r.Ok) Hud.Toast(r.Message, ToastKind.Warning);
                    ModCatalog.Invalidate();
                });
            else later = true;
        }
        if (!found) Hud.Toast(KilnText.T("modspage.detail.try_again_gone", ("mod", row.Title)), ToastKind.Info);
        else if (later) Hud.Toast(KilnText.T("modspage.detail.try_again_next_start", ("mod", row.Title)), ToastKind.Info);
        ModCatalog.Invalidate();
    }

    private void ToggleRaw(ModsRow row)
    {
        _rawKey = _rawKey == row.Key ? null : row.Key;
        _revealCopy = _rawKey is null ? 0 : 3;
    }

    /// <summary>What a destructive action asks first.</summary>
    internal enum ModAsk
    {
        Disable = 0,
    }

    /// <summary>The one way the page asks before a destructive action: Kiln's confirmation in the shell (ConfirmPanel, plate 11);
    /// <paramref name="onYes"/> runs only on its action button. Without a question to ask it in (ConfirmPanel.Ask null: no Kiln
    /// surface yet, as on the shell's first frame, or Kiln's own questions full; a question up keeps the page's input) nothing
    /// is done: the action never runs unasked. The press answers with the error sound, kiln.log says why, and the next press
    /// asks. Returns whether a question was asked.</summary>
    internal static bool AskThen(ModAsk ask, string modName, Action onYes)
    {
        var question = ask switch
        {
            _ => ConfirmQuestion.DisableMod(modName),
        };
        if (ConfirmPanel.Ask(question, yes => { if (yes) onYes(); }) is not null) return true;
        UiEngine.Log(LogLevel.Info, $"mods page: no confirmation could be shown now, \"{question.Title}\" not done (press it again)");
        UiGameLook.PlaySound(UiSound.Error);
        return false;
    }

    // ---- the menu entries' directory ----

    private void EntriesDirectory(UiDraw ui, ShellPageContext ctx, PageRect r)
    {
        var x = r.X + U(BodyX);
        var w = r.Width - U(2 * BodyX);
        var y = r.Y + U(BodyX);
        var pause = GameMenuEntries.Here() == MenuLocation.PauseMenu;
        Text(ui, x, y, KilnText.T(pause ? "mods.captions.pause_entries" : "mods.captions.main_entries"), GameTextStyle.UiCaption, 0,
            UiToken.CaptionGold);
        y += LineHeight(ui, GameTextStyle.UiCaption, 0) + U(12);
        var summary = GameMenuEntries.Summary(GameMenuEntries.Mode, _menuRows,
            pause && GameMenuEntries.ScrollStatus() == GameMenuEntries.ScrollOn);
        y += Paragraph(ui, x, y, w, summary, GameTextStyle.UiSecondary, 19, UiToken.Sub) + U(16);
        Place(ui, x, y);
        if (ui.BeginChild("##kiln.mods.entries", w, Math.Max(0, r.Bottom - U(BodyX) - y), UiChildFlags.NavFlattened, UiWindowFlags.NoBackground))
        {
            using (ui.PushVar(UiStyleVar.ItemSpacing, 0, 0))
                foreach (var e in _menuRows) EntryRow(ui, ctx, e, true, ui.Cursor.AvailWidth);
        }
        ui.EndChild();
    }
}
