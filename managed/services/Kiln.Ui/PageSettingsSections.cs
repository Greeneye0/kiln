// SPDX-License-Identifier: MIT
// The Settings page's form: the settings a [ShowWhen] greys out or leaves out, drawn under the setting they need with an arrow
// before its name (PageSettingsTree.cs has the order and the arrows), and its sections, which open and close.
// Both only change what is drawn: SettingsOwner.Fields stay as they are, so Undo, Reset to defaults, the Modified marks and
// the saving know nothing of either.
using System.Globalization;

namespace Kiln;

internal sealed partial class PageSettings
{
    /// <summary>Every section's caption opens and closes it. False: only the sections a mod marks with [Collapsed].</summary>
    internal static bool EverySectionCloses = true;

    /// <summary>A run of a form's shown fields under one caption (null: none over it). <paramref name="Id"/> is unique in the
    /// form; <paramref name="Closes"/>: its caption opens and closes it.</summary>
    private sealed record FieldGroup(string? Caption, string Id, int Start, int End, bool Closes, bool StartsClosed)
    {
        public string FocusKey { get; } = SectionPrefix + Id;
        public string Widget { get; } = "##" + SectionPrefix + Id;

        // A group lives only as long as its shown fields. Fit the two ends together once per layout, including
        // the spaces that keep a closed section's mark off the scroll bar.
        private (float Width, float Scale, uint Revision, bool Open, string Language) _layout;
        private (string Name, string? Mark) _words;
        public (string Name, string? Mark) Words(UiDraw ui, UiTokens t, IReadOnlyList<SettingField> shown, bool open, float width, float s)
        {
            var layout = (width, s, t.Revision, open, KilnText.Language);
            if (_layout == layout) return _words;
            var mark = open ? null : SectionMark(shown, Start, End);
            if (mark is not null)
            {
                var room = width - 40 * s;  // leave room for the divider, and up to a third of the rest for the caption
                var keep = Math.Min(room / 3, ui.MeasureStyledText(Caption!, GameTextStyle.UiCaption).Width);
                var limit = room - keep - ui.MeasureStyledText("  ", GameTextStyle.UiSecondary).Width;
                mark = limit > 0 ? SettingsDraw.Fit(ui, mark, GameTextStyle.UiSecondary, limit) + "  " : null;
                if (mark is not null) width = room - ui.MeasureStyledText(mark, GameTextStyle.UiSecondary).Width;
            }
            _words = (SettingsDraw.Fit(ui, Caption!, GameTextStyle.UiCaption, Math.Max(1, width)), mark);
            _layout = layout;
            return _words;
        }
    }

    private const string SectionPrefix = "section:";

    // the sections the player opened (true) or closed since the game started, by owner and section
    private readonly Dictionary<(string Owner, string Section), bool> _sections = [];
    private (IReadOnlyList<SettingField>? Of, FieldGroup[] Groups) _groups = (null, []);

    // the open form's fields by config and path, and what of them needs another setting: made again when the owner is read again
    private (IReadOnlyList<SettingField>? Of, Dictionary<(string File, string Path), SettingField>? ByPath, int Captions) _fieldMap;
    private readonly Dictionary<string, (SettingField Of, SettingField Field, bool Hide, string? By)> _dressed = new(StringComparer.Ordinal);
    private object? _gesture;
    private long _conditionsAt;
    private readonly List<SettingField> _drawn = [];
    private IReadOnlyList<SettingField> _visible = [];
    private string? _openFor;  // a setting the form is opened on: its section opens
    private string? _focusCaption, _lastCaptionField;
    private readonly Dictionary<string, string> _hiddenBy = new(StringComparer.Ordinal);
    private float? _focusedTop;
    private (string Owner, string File) _valuesOf;
    private Func<string, object?>? _valueOf;

    private void ForgetSections()
    {
        _sections.Clear();
        _arrows.Clear();
        ReleaseSectionFields();
    }

    // The last set of fields can refer to a mod's config class. Keep only the player's choices across visits.
    private void ReleaseSectionFields()
    {
        _groups = (null, []);
        _fieldMap = default;
        _gesture = null;
        _dressed.Clear();
        _drawn.Clear();
        _visible = [];
        _shown = (null, "", [], null);
        _formPlan = [];
        _lastCaption = _focusCaption = _lastCaptionField = null;
        _focusedTop = null;
        _hiddenBy.Clear();
        _openFor = null;
        ReleaseTree();
    }

    // ---- [ShowWhen] ----

    private void MapFields(SettingsOwner owner)
    {
        if (ReferenceEquals(_fieldMap.Of, owner.Fields)) return;
        Dictionary<(string, string), SettingField>? byPath = null;
        if (owner.Fields.Any(f => f.Needs is not null))
        {
            byPath = new Dictionary<(string, string), SettingField>(owner.Fields.Count);
            foreach (var f in owner.Fields)
                if (f.Key.IndexOf('/') is var slash and > 0) byPath[(f.Key[..slash], f.Key[(slash + 1)..])] = f;
        }
        var captions = 0;
        string? last = null;
        foreach (var f in owner.Fields)
            if (f.Section is not null && (f.SectionId ?? f.Section) != last)
            {
                last = f.SectionId ?? f.Section;
                captions++;
            }
        _fieldMap = (owner.Fields, byPath, captions);
        _dressed.Clear();
    }

    /// <summary>The field as the form shows it now: one whose [ShowWhen] does not hold by the values shown (a drag in progress
    /// counts) is locked with a line that says what it needs; its name, value and focus stay. A server's lock says its own
    /// line. <paramref name="hide"/>: it is to be left out.</summary>
    internal SettingField Dressed(SettingsOwner owner, SettingField f, out bool hide)
    {
        hide = false;
        if (f.Needs is not { } needs) return f;
        MapFields(owner);
        // Parsing an enum or duration from the form's displayed value allocates. The snapshot is immutable
        // between reads except for an active gesture and a controller omitted from the form (read from Config).
        var revision = Config.ChangeRevision;
        if (!ReferenceEquals(_gesture, _editor.Gesture) || _conditionsAt != revision)
        {
            _gesture = _editor.Gesture;
            _conditionsAt = revision;
            _dressed.Clear();
        }
        if (!_dressed.TryGetValue(f.Key, out var row) || !ReferenceEquals(row.Of, f))
        {
            _valuesOf = (owner.Id, needs.File.Id);
            row = (f, f, false, null);
            if (needs.File.UnmetCondition(needs.Path, _valueOf ??= ShownValue) is { } unmet)
            {
                var by = _fieldMap.ByPath!.GetValueOrDefault((needs.File.Id, unmet.Needs.Path));
                row.Hide = unmet.Hidden && f.Error is null && !f.RestartPending;
                row.By = by?.Key;
                if (f.Locked is null) row.Field = f with { Locked = SettingsText.Needs(by, unmet.Needs), Unused = true };
            }
            _dressed[f.Key] = row;
        }
        hide = row.Hide;
        if (hide && row.By is not null) _hiddenBy[f.Key] = row.By;
        return row.Field;
    }

    private object? ShownValue(string path) =>
        _fieldMap.ByPath!.TryGetValue((_valuesOf.File, path), out var f) ? _editor.Shown(_valuesOf.Owner, f)
            : Config.All.FirstOrDefault(x => x.Id == _valuesOf.File)?.Get(path);

    // A dependency may itself be hidden. Follow it to the first control that the player can actually see.
    private string? VisibleController(string? key)
    {
        if (key is null || !_hiddenBy.TryGetValue(key, out var target)) return null;
        for (var i = 0; i < _hiddenBy.Count && _hiddenBy.TryGetValue(target, out var parent); i++) target = parent;
        return target;
    }

    // ---- sections ----

    private FieldGroup[] Groups(SettingsOwner owner, IReadOnlyList<SettingField> shown)
    {
        if (ReferenceEquals(_groups.Of, shown)) return _groups.Groups;
        MapFields(owner);
        var groups = new List<FieldGroup>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var start = 0; start < shown.Count;)
        {
            var first = shown[start];
            var end = start + 1;
            while (end < shown.Count && (shown[end].Section is null ||
                   (shown[end].SectionId ?? shown[end].Section) == (first.SectionId ?? first.Section))) end++;
            var id = first.SectionId ?? first.Section ?? "";
            for (var n = 2; !ids.Add(id); n++) id = (first.SectionId ?? first.Section ?? "") + "#" + n.ToString(CultureInfo.InvariantCulture);
            var closes = first.Section is not null && _fieldMap.Captions > 1 && (EverySectionCloses || first.SectionStartsClosed);
            groups.Add(new FieldGroup(first.Section, id, start, end, closes, first.SectionStartsClosed));
            start = end;
        }
        _groups = (shown, groups.ToArray());
        return _groups.Groups;
    }

    private bool IsOpen(string ownerId, FieldGroup g, bool searching) =>
        searching || !g.Closes || (_sections.TryGetValue((ownerId, g.Id), out var open) ? open : !g.StartsClosed);

    private static bool HasCaption(FieldGroup[] groups, string key)
    {
        foreach (var g in groups)
            if (g.Closes && g.FocusKey == key) return true;
        return false;
    }

    private static FieldGroup? GroupOf(FieldGroup[] groups, IReadOnlyList<SettingField> shown, string key)
    {
        foreach (var g in groups)
            for (var i = g.Start; i < g.End; i++)
                if (shown[i].Key == key) return g;
        return null;
    }

    // a jump to a setting (a focus target, the match the player went to, the setting a form is opened on) opens its section
    private bool OpenSectionOf(string ownerId, FieldGroup[] groups, IReadOnlyList<SettingField> shown, string? key)
    {
        if (key is null || GroupOf(groups, shown, key) is not { } g || IsOpen(ownerId, g, false)) return false;
        _sections[(ownerId, g.Id)] = true;
        return true;
    }

    // what the menu remembers as focused for the setting explained: its row, or its section's caption while that is closed
    private string FocusKeyOf(SettingsOwner owner, IReadOnlyList<SettingField> shown, string key, bool searching) =>
        !searching && GroupOf(Groups(owner, shown), shown, key) is { } g && !IsOpen(owner.Id, g, false) ? g.FocusKey : FieldKey(key);

    // what a closed section says of the settings in it: a refused value and a change that waits for a restart always, else that
    // one is off its default
    internal static string? SectionMark(IReadOnlyList<SettingField> shown, int start, int end)
    {
        bool error = false, restart = false, modified = false;
        for (var i = start; i < end; i++)
        {
            var f = shown[i];
            error |= f.Error is not null;
            restart |= f.RestartPending;
            modified |= (f.Editable || f.Unused) && !f.IsDefault;
        }
        if (error)
            return restart ? KilnText.T("settingspage.marker.error") + " · " + KilnText.T("settingspage.marker.restart") : KilnText.T("settingspage.marker.error");
        return restart ? KilnText.T("settingspage.marker.restart") : modified ? KilnText.T("settingspage.marker.modified") : null;
    }

    // half a caption's row, in units: it ends where the first row under it starts
    private const float CaptionReach = CaptionToField;

    // A section's caption that opens and closes it: a row of its own for the pointer, the keys and the controller, the arrow
    // before the words. The row stays inside the text's edges: one as wide as the region would let the region move sideways.
    // Answers whether it has the focus.
    private bool CaptionDraw(UiDraw ui, ShellPageContext ctx, UiTokens t, SettingsOwner owner, IReadOnlyList<SettingField> shown, FieldGroup g, bool open,
        float x0, float x1, float cy, bool focus)
    {
        var s = ctx.Scale;
        var reach = CaptionReach * s * Grow(t);
        if (focus) ui.FocusKeyboardHere();
        SettingsDraw.MoveTo(ui, x0, cy - reach);
        var pressed = ui.Selectable(g.Widget, false, x1 - x0, 2 * reach);
        var it = ui.LastItem;
        if (it.Focused)
            ui.DrawRect(UiLayer.Window, x0 - 6 * s, cy - reach, x1 + 6 * s, cy + reach, t[UiToken.SelectedBar], 0, Math.Max(1, MathF.Round(s)));
        SettingsDraw.Arrow(ui, x0 + 5 * s, cy, 10 * s, open, t[it.Hovered || it.Focused ? UiToken.Ink : UiToken.CaptionGold]);
        var words = x0 + 18 * s;
        var (name, mark) = g.Words(ui, t, shown, open, x1 - words, s);
        SettingsDraw.Divider(ui, words, cy, name, s, mark);
        if (it.Focused) ctx.Focused(g.FocusKey);
        if (!pressed) return it.Focused;
        _editor.Flush(_target, ctx.NowMs);  // a value being typed in it applies, as when its box loses the focus
        _sections[(owner.Id, g.Id)] = !open;
        if (open && !it.Focused) _focusCaption = g.FocusKey;
        ctx.Focused(g.FocusKey);
        UiGameLook.PlaySound(open ? UiSound.Close : UiSound.Open);
        return true;
    }
}
