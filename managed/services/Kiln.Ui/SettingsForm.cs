// SPDX-License-Identifier: MIT
// The Settings section's model without drawing (the in-game UI redesign, 0.2.0-dev.32.2, lane C3; DESIGN.md "Settings and
// actions", plates 02, 16, 17; the mock's settings.js): what a page of settings is made of and the rules it follows, so the
// tests reach them without a game.
//  - SettingField: one setting as the form shows it (a toggle, a slider, a choice or a text), with its words (never a raw
//    key: a config's "trackingRadius" is "Tracking radius"; the raw id only in the inspector's "# Show raw ID", and beside a
//    setting a search found by it alone), its value,
//    default, range or choices, who may change it, whether it applies at the next launch and what runs until then;
//  - SettingsOwner: Kiln, Graphics, or a mod, with its fields; its marker in the directory (Needs restart before Modified);
//  - SettingsDirectory: the directory's search (an owner's name, mod id or settings) and order (Kiln's own entries first, then the
//    mods by name), and the form's search over one owner's settings; SettingsSearch keeps the directory's results;
//  - SettingsEditor / SettingsHistory: live apply (no Apply button), one Undo step per gesture (a slider drag, typing a text),
//    per-owner Undo of the last change, Reset to defaults as one step that keeps locked values;
//  - ConfigFields: a mod's typed configs (Kiln.Api's registry, ConfigScreens' model) as fields, and a field's value back;
//  - SettingsText: the words (Humanize), number and range texts, and line wrapping for the inspector; a mod's own words for
//    its settings, in the player's language, come first (SettingsWords.cs).
// Render thread for the editor (the page's); the rest is pure.
using System.Globalization;
using System.Text;

namespace Kiln;

/// <summary>How a setting is edited (the form's visual pickers).</summary>
internal enum SettingControl
{
    /// <summary>The game's switch (bool).</summary>
    Toggle = 0,
    /// <summary>A slider over a range, with the value typed by clicking it (a number).</summary>
    Slider = 1,
    /// <summary>A drop-down of named choices (an enum).</summary>
    Choice = 2,
    /// <summary>A text field (a name, a duration, a list).</summary>
    Text = 3,
    /// <summary>One of the game's items or a list of them ([ItemPicker]): their icons and a button that opens the item page.</summary>
    Items = 4,
}

/// <summary>Who may change a setting (the inspector's "Changed by").</summary>
internal enum SettingWho
{
    /// <summary>The player, here.</summary>
    Player = 0,
    /// <summary>Whoever hosts the world (a server config: editable here while you host or play alone).</summary>
    Host = 1,
    /// <summary>The server you are on (read-only here while connected).</summary>
    Server = 2,
    /// <summary>The game's own settings (read-only here).</summary>
    Game = 3,
}

/// <summary>A setting's marker in the directory and on its owner (DESIGN.md: Needs restart takes precedence).</summary>
internal enum SettingsMarker
{
    None = 0,
    /// <summary>At least one editable value differs from its default.</summary>
    Modified = 1,
    /// <summary>A saved launch-time value differs from the value running this session.</summary>
    NeedsRestart = 2,
}

/// <summary>One choice of a <see cref="SettingControl.Choice"/> field: the value stored and the words shown; for a visual
/// picker (<see cref="SettingField.Visual"/>) its swatch colour, or its item and the item's rarity colour.</summary>
internal readonly record struct SettingChoice(string Value, string Label)
{
    /// <summary>The swatch's colour (<see cref="SettingVisual.Swatches"/>); null: none.</summary>
    public Color? Swatch { get; init; }

    /// <summary>The item shown in the slot (<see cref="SettingVisual.Items"/>); none: no item.</summary>
    public ItemId Item { get; init; }

    /// <summary>The slot's rarity tint when Kiln knows the item's rarity; null: the plain slot.</summary>
    public Color? Rarity { get; init; }

#pragma warning disable KILNX033 // optional setting preview metadata
    /// <summary>Optional local PNG or sprite-sheet preview declared on this choice; null when none.</summary>
    public ConfigPreview? Preview { get; init; }
#pragma warning restore KILNX033
}

/// <summary>One setting as the form shows it. Values are bool (Toggle), double (Slider), string (Choice: a choice's
/// <see cref="SettingChoice.Value"/>; Text; Items: the entry's text, <see cref="SettingItemLists"/>).</summary>
internal sealed record SettingField
{
    /// <summary>Unique within its owner ("menus-client/modEntries", "look.size").</summary>
    public required string Key { get; init; }

    /// <summary>The setting's name, in words.</summary>
    public required string Label { get; init; }

    /// <summary>What it does (a config entry's comment); null: none.</summary>
    public string? Description { get; init; }

    /// <summary>A line of Kiln's own under the description (that the server reads the entry); null: none.</summary>
    public string? Note { get; init; }

    /// <summary>The caption of the group it starts or belongs to; null: the owner's first, uncaptioned group.</summary>
    public string? Section { get; init; }

    /// <summary>The section's own name, the same in every language ("lights-client/fountain"); null: its caption is.</summary>
    public string? SectionId { get; init; }

    /// <summary>The section is closed until the player opens it ([Collapsed]).</summary>
    public bool SectionStartsClosed { get; init; }

    /// <summary>The config that answers whether the setting is used now ([ShowWhen]), and its path there; null: always used.</summary>
    public (ConfigFile File, string Path)? Needs { get; init; }

    /// <summary>It is not used now: <see cref="Locked"/> says what it needs. The page's own (PageSettings.Dressed), never an
    /// owner's.</summary>
    public bool Unused { get; init; }

    public SettingControl Kind { get; init; }

    public object? Value { get; init; }

    /// <summary>The default; null: it has none (Reset leaves it, it never counts as modified).</summary>
    public object? Default { get; init; }

    /// <summary>The value running this session, for a setting that applies at the next launch; null for any other.</summary>
    public object? Active { get; init; }

    /// <summary>A change applies at the next launch (the inspector's "Takes effect").</summary>
    public bool RequiresRestart { get; init; }

    public double Min { get; init; }
    public double Max { get; init; }

    /// <summary>The slider's step; 0: continuous.</summary>
    public double Step { get; init; }

    /// <summary>The range's low end only ends the slider: lower values may be typed (the inspector's exact value).</summary>
    public bool SoftMin { get; init; }

    /// <summary>The range's high end only ends the slider: higher values may be typed.</summary>
    public bool SoftMax { get; init; }

    /// <summary>The decimals numbers show with.</summary>
    public int Digits { get; init; }

    /// <summary>Put after numbers as it is (" m", "%").</summary>
    public string Unit { get; init; } = "";

    public IReadOnlyList<SettingChoice> Choices { get; init; } = [];

    /// <summary>A choice drawn as swatches or item slots instead of the drop-down (every choice has the visual); None: the
    /// drop-down. Too many choices for two lines of tiles are the drop-down still (<see cref="SettingTiles.Of"/>).</summary>
    public SettingVisual Visual { get; init; }

    /// <summary>What an item setting (<see cref="SettingControl.Items"/>) holds; null: another kind.</summary>
    public SettingItemSpec? Items { get; init; }

    /// <summary>Why it cannot be changed here now (shown under its name); null: it can.</summary>
    public string? Locked { get; init; }

    public SettingWho Who { get; init; }

    /// <summary>Why the last change was refused; null: it was not.</summary>
    public string? Error { get; init; }

    /// <summary>A text field's format ("a duration: 30s, 5m, 1h30m"); null: none.</summary>
    public string? Hint { get; init; }

    /// <summary>The raw id, for the inspector's "# Show raw ID" only.</summary>
    public string RawId { get; init; } = "";

    /// <summary>A slider drag applies as it moves (cheap and harmless, the player sees the effect); otherwise the value
    /// applies when the drag ends. One Undo step either way.</summary>
    public bool LiveDrag { get; init; }

#pragma warning disable KILNX033 // optional setting preview metadata
    /// <summary>Optional local PNG or sprite-sheet preview declared on the setting itself; null when none.</summary>
    public ConfigPreview? Preview { get; init; }
#pragma warning restore KILNX033

    /// <summary>The loaded mod whose <see cref="ModFiles"/> supplies preview PNGs for this setting and its choices; null
    /// for settings without a declaring mod.</summary>
    public SettingPreviewOwner? PreviewOwner { get; init; }

    /// <summary>It can be changed here now.</summary>
    public bool Editable => Locked is null;

    /// <summary>A saved launch-time value differs from what runs this session.</summary>
    public bool RestartPending => RequiresRestart && Active is not null && !SettingValues.Same(Value, Active);

    /// <summary>It holds its default (or has none).</summary>
    public bool IsDefault => Default is null || SettingValues.Same(Value, Default);

    /// <summary>The index of <paramref name="value"/> among <see cref="Choices"/>, -1 for none.</summary>
    public int ChoiceIndex(object? value)
    {
        if (value is not string v) return -1;
        for (var i = 0; i < Choices.Count; i++)
            if (string.Equals(Choices[i].Value, v, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}

/// <summary>Kiln (its own preferences), Graphics, or a mod, as the directory lists it.</summary>
internal enum SettingsOwnerKind
{
    Kiln = 0,
    Graphics = 1,
    Mod = 2,
}

/// <summary>A row of the directory and the page it opens. <paramref name="HasPage"/>: the mod draws a page of its own too
/// (Ui.AddConfigPage); <paramref name="HasActions"/>: it added action buttons (Ui.AddSettingsActions); <paramref name="Order"/>:
/// the mod's place in the load order (the directory's order, as the Mods page lists them), <see cref="int.MaxValue"/> unknown.</summary>
internal sealed record SettingsOwner(string Id, string Name, SettingsOwnerKind Kind, IReadOnlyList<SettingField> Fields,
    string? ModId = null, bool HasPage = false, bool HasActions = false, int Order = int.MaxValue)
{
    public SettingsMarker Marker => SettingsMarkers.Of(Fields);
}

internal static class SettingsMarkers
{
    /// <summary>Needs restart when any field waits for the next launch, else Modified when an editable field is off its
    /// default, else none.</summary>
    public static SettingsMarker Of(IEnumerable<SettingField> fields)
    {
        var modified = false;
        foreach (var f in fields)
        {
            if (f.RestartPending) return SettingsMarker.NeedsRestart;
            if (f.Editable && !f.IsDefault) modified = true;
        }
        return modified ? SettingsMarker.Modified : SettingsMarker.None;
    }
}

internal static class SettingValues
{
    /// <summary>The same setting value: numbers within a rounding error, texts and choices as written.</summary>
    public static bool Same(object? a, object? b) => (a, b) switch
    {
        (null, null) => true,
        (double x, double y) => Math.Abs(x - y) <= 1e-9 * Math.Max(1, Math.Max(Math.Abs(x), Math.Abs(y))),
        (string x, string y) => string.Equals(x, y, StringComparison.Ordinal),
        _ => Equals(a, b),
    };
}

/// <summary>The directory's search and order, and the form's search over one owner's settings.</summary>
internal static class SettingsDirectory
{
    // a term is matched as typed: trimmed, partial, any case; a blank one matches all
    internal static string Term(string? query) => query?.Trim() ?? "";

    /// <summary>The owner's name or its mod id has the term (any case; a blank term matches all).</summary>
    public static bool NameMatches(SettingsOwner o, string? query)
    {
        var q = Term(query);
        if (q.Length == 0) return true;
        return o.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
               o.ModId is { } id && id.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The setting has the term (any case; a blank term matches all) in its label as the player sees it, in the caption
    /// of the group it is under, or in its own name in the mod's file (<see cref="KeyHit"/>, for the player who has read that).
    /// Its description, hint and values are not searched: a long sentence would list nearly every owner for a common word.</summary>
    public static bool FieldMatches(SettingField f, string? query)
    {
        var q = Term(query);
        return q.Length == 0 || InWords(f, q) || KeyHit(f, q) is not null;
    }

    private static bool InWords(SettingField f, string q) =>
        f.Label.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
        f.Section is { } section && section.Contains(q, StringComparison.CurrentCultureIgnoreCase);

    /// <summary>The setting's name in the mod's file ("route.maxDist") when only that has the term, for the row to show why it is
    /// listed; null when its label or caption has it, or nothing does. The file itself is not the setting's name: every key of a
    /// config begins with the mod's id, so a word of the id would find all of them.</summary>
    public static string? KeyHit(SettingField f, string? query)
    {
        var q = Term(query);
        if (q.Length == 0 || InWords(f, q)) return null;
        // the raw id is "<file> · <name>"; a config's key "<file>/<name>" (a key without a file is Kiln's own word for the
        // setting, which no file has)
        return NameWith(f.RawId, " · ", q) ?? (f.Key.Contains('/') ? NameWith(f.Key, "/", q) : null);
    }

    // what follows the first separator (all of it without one), when the term is in the whole and reaches into that part
    private static string? NameWith(string raw, string separator, string q)
    {
        var cut = raw.IndexOf(separator, StringComparison.Ordinal);
        var start = cut < 0 ? 0 : cut + separator.Length;
        var at = raw.LastIndexOf(q, StringComparison.OrdinalIgnoreCase);
        return at >= 0 && at + q.Length > start ? raw[start..] : null;
    }

    /// <summary>The fields that have the term, in their order and each still under its own group (a blank term: all of them).
    /// A term that is a group's caption keeps the whole group.</summary>
    public static IReadOnlyList<SettingField> MatchingFields(IReadOnlyList<SettingField> fields, string? query) =>
        Term(query).Length == 0 ? fields : fields.Where(f => FieldMatches(f, query)).ToArray();

    /// <summary>A mod's action row (<see cref="UiSettingsActions"/>) stays while the form's term is set when its caption or one of
    /// its buttons' labels has it (a blank term keeps every row; the default caption, "&lt;mod&gt; actions", is not searched).</summary>
    public static bool ActionsMatch(string? caption, IEnumerable<string> labels, string? query)
    {
        var q = Term(query);
        if (q.Length == 0) return true;
        return caption is { } c && c.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
               labels.Any(l => l.Contains(q, StringComparison.CurrentCultureIgnoreCase));
    }

    /// <summary>The owner matches the search term: its name or mod id (<see cref="NameMatches"/>), or one of its settings
    /// (<see cref="FieldMatches"/>).</summary>
    public static bool Matches(SettingsOwner o, string? query) =>
        NameMatches(o, query) || o.Fields.Any(f => FieldMatches(f, query));

    /// <summary>The labels of the settings that made the owner match, for its row to say why it is listed: none when its name or
    /// mod id has the term (the row says nothing more than it does without a search), else the first <paramref name="max"/>
    /// labels in the form's order, with the setting's name in the file where only that has the term
    /// ("Longest route (route.maxDist)").</summary>
    public static IReadOnlyList<string> FoundBy(SettingsOwner o, string? query, int max = 4)
    {
        if (Term(query).Length == 0 || NameMatches(o, query)) return [];
        return o.Fields.Where(f => FieldMatches(f, query)).Select(f => KeyHit(f, query) is { } key ? f.Label + " (" + key + ")" : f.Label)
            .Take(max).ToArray();
    }

    /// <summary>Opening the owner from a search lands on its matches (the form's search starts with the term): when the term is
    /// in its settings and not in its name. A name that has the term too would open a form of the few settings that happen to
    /// have it, or of none, while the player looked for the mod.</summary>
    public static bool CarriesTerm(SettingsOwner o, string? query) =>
        Term(query).Length > 0 && !NameMatches(o, query) && o.Fields.Any(f => FieldMatches(f, query));

    /// <summary>The matches in the directory's two groups: Kiln's own (Kiln, then Graphics) and the mods' (in load order as the
    /// Mods page lists them, then by name).</summary>
    public static (IReadOnlyList<SettingsOwner> Kiln, IReadOnlyList<SettingsOwner> Mods) Filter(IEnumerable<SettingsOwner> owners, string? query) =>
        Filter(owners, o => Matches(o, query));

    /// <summary>The same for the owners <paramref name="matches"/> keeps (<see cref="SettingsSearch"/>).</summary>
    public static (IReadOnlyList<SettingsOwner> Kiln, IReadOnlyList<SettingsOwner> Mods) Filter(IEnumerable<SettingsOwner> owners, Func<SettingsOwner, bool> matches)
    {
        var all = owners.Where(matches).ToList();
        var kiln = all.Where(o => o.Kind != SettingsOwnerKind.Mod).OrderBy(o => o.Kind).ToArray();
        var mods = all.Where(o => o.Kind == SettingsOwnerKind.Mod).OrderBy(o => o.Order)
            .ThenBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(o => o.Id, StringComparer.Ordinal).ToArray();
        return (kiln, mods);
    }

    /// <summary>How many of the settings a reset changes (<paramref name="plan"/>, <see cref="SettingsEditor.ResetPlan"/>) the
    /// form's search hides: a reset is of the whole form, so the question says it.</summary>
    public static int HiddenBy(IReadOnlyList<SettingField> plan, string? query) =>
        Term(query).Length == 0 ? 0 : plan.Count(f => !FieldMatches(f, query));
}

/// <summary>The directory's search results, kept between frames: an owner is searched again when it was read again or the term
/// changed (a library of mods with hundreds of settings is not searched every frame). One per page; render thread.</summary>
internal sealed class SettingsSearch
{
    private readonly Dictionary<string, (SettingsOwner Owner, bool Matches, IReadOnlyList<string> Found)> _of = new(StringComparer.Ordinal);
    private string _term = "";

    private (SettingsOwner Owner, bool Matches, IReadOnlyList<string> Found) Of(SettingsOwner o, string? query)
    {
        var term = SettingsDirectory.Term(query);
        if (term != _term)
        {
            _of.Clear();
            _term = term;
        }
        if (_of.TryGetValue(o.Id, out var known) && ReferenceEquals(known.Owner, o)) return known;
        return _of[o.Id] = (o, SettingsDirectory.Matches(o, term), SettingsDirectory.FoundBy(o, term));
    }

    /// <summary><see cref="SettingsDirectory.Matches"/>.</summary>
    public bool Matches(SettingsOwner o, string? query) => Of(o, query).Matches;

    /// <summary><see cref="SettingsDirectory.FoundBy"/>.</summary>
    public IReadOnlyList<string> FoundBy(SettingsOwner o, string? query) => Of(o, query).Found;
}

/// <summary>What the form changes a setting through: the owner's source (a config, kiln.json).</summary>
internal interface ISettingsTarget
{
    /// <summary>Applies <paramref name="value"/> to <paramref name="owner"/>'s field <paramref name="key"/> now.</summary>
    void Set(string owner, string key, object value);
}

/// <summary>Per owner, the changes Undo takes back: one step per change (a gesture, a reset), the last one first.</summary>
internal sealed class SettingsHistory
{
    /// <summary>Changes of one field this close together are one step (wheel notches, a held arrow key).</summary>
    public const double MergeMs = 1000;

    /// <summary>The steps kept per owner.</summary>
    public const int Depth = 32;

    /// <summary>One field's value before a step.</summary>
    public readonly record struct Edit(string Key, object? Before);

    private sealed class Step(List<Edit> edits, bool reset, double at)
    {
        public List<Edit> Edits { get; } = edits;
        public bool Reset { get; } = reset;
        public double At { get; set; } = at;
    }

    private readonly Dictionary<string, List<Step>> _steps = new(StringComparer.Ordinal);

    /// <summary>The owner has a step to take back.</summary>
    public bool CanUndo(string owner) => _steps.TryGetValue(owner, out var l) && l.Count > 0;

    /// <summary>The owner's last step is a single-field change of <paramref name="key"/> (for sub-pages editing one setting).</summary>
    public bool CanUndoKey(string owner, string key) =>
        _steps.TryGetValue(owner, out var l) && l.Count > 0 &&
        l[^1] is { Reset: false, Edits.Count: 1 } top && string.Equals(top.Edits[0].Key, key, StringComparison.Ordinal);

    /// <summary>Steps kept for the owner.</summary>
    public int Count(string owner) => _steps.TryGetValue(owner, out var l) ? l.Count : 0;

    /// <summary>A change of one field from <paramref name="before"/>. When <paramref name="merge"/> is true, a change of the
    /// same field within <see cref="MergeMs"/> of the last one joins that step (its first value is what Undo restores).</summary>
    public void Record(string owner, string key, object? before, double nowMs, bool merge = true)
    {
        var l = List(owner);
        if (merge && l.Count > 0 && l[^1] is { Reset: false, Edits.Count: 1 } top && top.Edits[0].Key == key && nowMs - top.At <= MergeMs)
        {
            top.At = nowMs;
            return;
        }
        Push(l, new Step([new Edit(key, before)], false, nowMs));
    }

    /// <summary>A reset: every field it changed, one step.</summary>
    public void RecordReset(string owner, IEnumerable<Edit> edits, double nowMs)
    {
        var list = edits.ToList();
        if (list.Count > 0) Push(List(owner), new Step(list, true, nowMs));
    }

    /// <summary>Takes the last step off: the fields' values before it, in the order to restore them; null when none.</summary>
    public IReadOnlyList<Edit>? Pop(string owner)
    {
        if (!_steps.TryGetValue(owner, out var l) || l.Count == 0) return null;
        var top = l[^1];
        l.RemoveAt(l.Count - 1);
        var r = new List<Edit>(top.Edits);
        r.Reverse();
        return r;
    }

    public void Clear(string owner) => _steps.Remove(owner);

    /// <summary>Clears all owners' undo history (profile change or session restart).</summary>
    public void Reset() => _steps.Clear();

    private List<Step> List(string owner)
    {
        if (!_steps.TryGetValue(owner, out var l)) _steps[owner] = l = [];
        return l;
    }

    private static void Push(List<Step> l, Step s)
    {
        l.Add(s);
        if (l.Count > Depth) l.RemoveAt(0);
    }
}

/// <summary>Live apply: a widget's change is applied at once and recorded for Undo; a gesture (a slider drag, typing) is held
/// (shown, applied as it moves only for <see cref="SettingField.LiveDrag"/>) and applied and recorded once when it ends.</summary>
internal sealed class SettingsEditor
{
    private sealed record Held(string Owner, string Key, object? Before, object Value, bool Live);

    private Held? _held;

    public SettingsHistory History { get; } = new();

    /// <summary>The value to show for a field: the held one while its gesture runs.</summary>
    public object? Shown(string owner, SettingField f) =>
        _held is { } h && h.Owner == owner && h.Key == f.Key && (f.Editable || f.Unused) ? h.Value : f.Value;

    /// <summary>A gesture of this field is held.</summary>
    public bool Holding(string owner, string key) => _held is { } h && h.Owner == owner && h.Key == key;

    /// <summary>Any gesture is held.</summary>
    public bool HoldingAny => _held is not null;

    /// <summary>A widget gave <paramref name="f"/> <paramref name="value"/>. <paramref name="inGesture"/>: a drag or typing is
    /// running (held until <see cref="End"/>). A locked field takes nothing.</summary>
    public void Change(ISettingsTarget target, string owner, SettingField f, object value, bool inGesture, double nowMs, bool merge = true)
    {
        if (!f.Editable) return;
        if (_held is { } other && (other.Owner != owner || other.Key != f.Key)) Flush(target, nowMs);
        var before = _held is { } h ? h.Before : f.Value;
        if (inGesture)
        {
            _held = new Held(owner, f.Key, before, value, f.LiveDrag);
            if (f.LiveDrag) target.Set(owner, f.Key, value);
            return;
        }
        _held = null;
        Commit(target, owner, f.Key, before, value, nowMs, merge);
    }

    /// <summary>The gesture of the field ended (the drag let go, Enter in a text): its value applies, one Undo step.</summary>
    public void End(ISettingsTarget target, string owner, string key, double nowMs)
    {
        if (_held is not { } h || h.Owner != owner || h.Key != key) return;
        _held = null;
        Commit(target, owner, key, h.Before, h.Value, nowMs);
    }

    /// <summary>The gesture of the field was cancelled (Esc in a text): the value it started from stays.</summary>
    public void Cancel(ISettingsTarget target, string owner, string key)
    {
        if (_held is not { } h || h.Owner != owner || h.Key != key) return;
        _held = null;
        if (h.Live && h.Before is not null) target.Set(owner, key, h.Before);
    }

    /// <summary>Applies a held gesture now (its widget is gone, another field changed, the page closes).</summary>
    public void Flush(ISettingsTarget target, double nowMs)
    {
        if (_held is not { } h) return;
        _held = null;
        Commit(target, h.Owner, h.Key, h.Before, h.Value, nowMs);
    }

    /// <summary>Undo: the owner's last step taken back. False when there is none.</summary>
    public bool Undo(ISettingsTarget target, string owner, double nowMs)
    {
        Flush(target, nowMs);
        if (History.Pop(owner) is not { } edits) return false;
        foreach (var e in edits)
            if (e.Before is not null) target.Set(owner, e.Key, e.Before);
        return true;
    }

    /// <summary>What Reset to defaults changes: every editable field with a default it does not hold.</summary>
    public static IReadOnlyList<SettingField> ResetPlan(IEnumerable<SettingField> fields) =>
        fields.Where(f => f.Editable && f.Default is not null && !f.IsDefault).ToArray();

    /// <summary>Reset to defaults (after the player confirmed): the plan's fields to their defaults, one Undo step. Locked
    /// values stay. Answers how many changed.</summary>
    public int Reset(ISettingsTarget target, string owner, IEnumerable<SettingField> fields, double nowMs)
    {
        Flush(target, nowMs);
        var plan = ResetPlan(fields);
        foreach (var f in plan) target.Set(owner, f.Key, f.Default!);
        History.RecordReset(owner, plan.Select(f => new SettingsHistory.Edit(f.Key, f.Value)), nowMs);
        return plan.Count;
    }

    /// <summary>Clears any held gesture and all undo history (profile change or session restart).</summary>
    public void Reset()
    {
        _held = null;
        History.Reset();
    }

    private void Commit(ISettingsTarget target, string owner, string key, object? before, object value, double nowMs, bool merge = true)
    {
        if (SettingValues.Same(before, value)) return;
        target.Set(owner, key, value);
        History.Record(owner, key, before, nowMs, merge);
    }
}

/// <summary>The form's words.</summary>
internal static class SettingsText
{
    // the words of the keys seen (a form is built again a few times a second: its words are made once); any thread
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Words = new(StringComparer.Ordinal);

    /// <summary>A key in words: "trackingRadius" "Tracking radius", "max_FPS" "Max FPS", "DimOnly" "Dim only", "pvp.enabled"
    /// "Enabled" (the last part of a path). Capitals runs stay (acronyms); the first word starts with a capital.</summary>
    public static string Humanize(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "";
        if (Words.TryGetValue(key, out var known)) return known;
        var words = MakeWords(key);
        if (Words.Count > 8192) Words.Clear();
        Words[key] = words;
        return words;
    }

    /// <summary>A section path in words, its parts joined by " · " ("map.compass": "Map · Compass").</summary>
    public static string SectionWords(string path)
    {
        if (Words.TryGetValue("\u0001" + path, out var known)) return known;
        var words = string.Join(" · ", path.Split('.').Select(Humanize));
        if (Words.Count > 8192) Words.Clear();
        Words["\u0001" + path] = words;
        return words;
    }

    /// <summary>Why a value was refused, in words for the form: a config's message without its id ("flame-altars-client: ") and
    /// with the entry's quoted key path ("'mapAndCompass.trackingRadius'") as the setting's name (<paramref name="label"/>);
    /// starts with a capital.</summary>
    public static string Reason(string error, string configId, string path, string label)
    {
        var r = error.Trim();
        if (r.StartsWith(configId + ":", StringComparison.OrdinalIgnoreCase)) r = r[(configId.Length + 1)..].TrimStart();
        foreach (var q in new[] { "\"", "'" })
            r = r.Replace(q + path + q, label, StringComparison.OrdinalIgnoreCase);
        return r.Length == 0 ? r : char.ToUpper(r[0], CultureInfo.CurrentCulture) + r[1..];
    }

    private static string MakeWords(string key)
    {
        var k = key.Trim();
        var dot = k.LastIndexOf('.');
        if (dot >= 0 && dot < k.Length - 1) k = k[(dot + 1)..];
        var words = new List<string>();
        var w = new StringBuilder();
        void Cut()
        {
            if (w.Length > 0) words.Add(w.ToString());
            w.Clear();
        }
        for (var i = 0; i < k.Length; i++)
        {
            var c = k[i];
            if (c is '_' or '-' or ' ' or '.')
            {
                Cut();
                continue;
            }
            if (w.Length > 0)
            {
                var p = k[i - 1];
                var next = i + 1 < k.Length ? k[i + 1] : '\0';
                // a capital after a small letter or a digit starts a word; the last capital of a run starts one before a
                // small letter ("HTTPServer": HTTP Server)
                if (char.IsUpper(c) && (char.IsLower(p) || char.IsDigit(p) || char.IsUpper(p) && char.IsLower(next))) Cut();
            }
            w.Append(c);
        }
        Cut();
        if (words.Count == 0) return "";
        var sb = new StringBuilder();
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            var acronym = word.Length > 1 && word.Count(char.IsLetter) > 1 && word.Where(char.IsLetter).All(char.IsUpper);
            if (i > 0) sb.Append(' ');
            if (acronym) sb.Append(word);
            else if (i == 0) sb.Append(char.ToUpperInvariant(word[0])).Append(word[1..].ToLowerInvariant());
            else sb.Append(word.ToLowerInvariant());
        }
        return sb.ToString();
    }

    /// <summary>A config entry's unit (<see cref="ConfigEntry.Unit"/>) as <see cref="SettingField.Unit"/>: after a no-break
    /// space ("m": "180 m", never split from its number), "%" and "°" right after the number ("85%"); "" for none.</summary>
    public static string UnitSuffix(string? unit)
    {
        var u = unit?.Trim();
        if (string.IsNullOrEmpty(u)) return "";
        return u is "%" or "°" ? u : "\u00A0" + u;
    }

    /// <summary>A number as the field shows it: its decimals and its unit ("180 m", "85%").</summary>
    public static string Number(SettingField f, double v) =>
        v.ToString("F" + Math.Clamp(f.Digits, 0, 6), CultureInfo.InvariantCulture) + f.Unit;

    /// <summary>A slider's value as the inspector's exact-value box starts with: the number with its decimals, without its unit
    /// ("180", never "180 m"); "" without a number. A field without a unit has Unit "" (String.Replace("") throws: the
    /// Settings page of 0.2.0-dev.32.10 went to the old page for the session on such a slider).</summary>
    public static string Exact(SettingField f, object? v) =>
        v is double d ? d.ToString("F" + Math.Clamp(f.Digits, 0, 6), CultureInfo.InvariantCulture) : "";

    /// <summary>A value in words: On / Off, a number, a choice's words, a text.</summary>
    public static string Value(SettingField f, object? v) => f.Kind switch
    {
        SettingControl.Toggle => v is true ? KilnText.T("settingspage.on") : KilnText.T("settingspage.off"),
        SettingControl.Slider => v is double d ? Number(f, d) : "",
        SettingControl.Choice => f.ChoiceIndex(v) is var i and >= 0 ? f.Choices[i].Label : Humanize(v as string),
        SettingControl.Items when f.Items is { } spec => SettingItemLists.Words(spec, v),
        _ => v as string ?? "",
    };

    /// <summary>What a setting that is not used now needs: "Only used while Motion is Fountain or Cascade", in the form's words.
    /// <paramref name="by"/>: the setting it depends on; null: the form does not show it (its key in words).</summary>
    public static string Needs(SettingField? by, ConfigCondition needs)
    {
        var words = needs.Values.Select(v => NeededValue(by, v)).Distinct(StringComparer.Ordinal).ToArray();
        var value = words[0];
        for (var i = 1; i < words.Length; i++)
            value = KilnText.T(i == words.Length - 1 ? "settingspage.needs.or" : "settingspage.needs.more", ("first", value), ("last", words[i]));
        return KilnText.T("settingspage.needs.line", ("setting", by?.Label ?? Humanize(needs.Path)), ("value", value));
    }

    private static string NeededValue(SettingField? by, object value)
    {
        object shown = value switch
        {
            bool or string => value,
            Enum => value.ToString() ?? "",
            TimeSpan t => ConfigScreens.FormatDuration(t),
            _ when by is { Kind: SettingControl.Slider } => Convert.ToDouble(value, CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
        };
        var words = by is not null ? Value(by, shown) : shown is bool on ? KilnText.T(on ? "settingspage.on" : "settingspage.off") : (string)shown;
        return words.Length > 0 ? words : "\"\"";
    }

    /// <summary>"40–240 m": the range with the unit once; a soft end says that values past it are allowed.</summary>
    public static string Range(SettingField f)
    {
        var lo = f.Min.ToString("F" + Math.Clamp(f.Digits, 0, 6), CultureInfo.InvariantCulture);
        return lo + "–" + Number(f, f.Max) +
               (f.SoftMin || f.SoftMax ? " " + KilnText.T(f.SoftMin && f.SoftMax ? "settingspage.inspector.soft_both"
                   : f.SoftMin ? "settingspage.inspector.soft_min" : "settingspage.inspector.soft_max") : "");
    }

    /// <summary>The choices in words, "A · B · C" (a toggle's: Off · On).</summary>
    public static string ChoiceList(SettingField f) => f.Kind == SettingControl.Toggle
        ? KilnText.T("settingspage.off") + " · " + KilnText.T("settingspage.on")
        : string.Join(" · ", f.Choices.Select(c => c.Label));

    /// <summary>The slider's printf format: the field's decimals and its unit ("%" written "%%").</summary>
    public static string SliderFormat(SettingField f) =>
        "%." + Math.Clamp(f.Digits, 0, 6).ToString(CultureInfo.InvariantCulture) + "f" + f.Unit.Replace("%", "%%", StringComparison.Ordinal);

    /// <summary>The decimals a step shows with: 0.25 has 2, 10 has 0.</summary>
    public static int DigitsOf(double step)
    {
        if (!(step > 0) || !double.IsFinite(step)) return 0;
        for (var d = 0; d <= 6; d++)
            if (Math.Abs(Math.Round(step, d) - step) <= 1e-9 * Math.Max(1, step)) return d;
        return 6;
    }

    /// <summary><paramref name="text"/> in lines no wider than <paramref name="width"/> (as <paramref name="measure"/> says),
    /// broken at spaces (Japanese and Chinese at <see cref="LineBreaks"/>); a word wider than a line has a line of its own; line
    /// breaks in the text are kept.</summary>
    public static IReadOnlyList<string> Wrap(string? text, float width, Func<string, float> measure)
    {
        var lines = new List<string>();
        if (string.IsNullOrEmpty(text)) return lines;
        foreach (var para in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = "";
            foreach (var each in para.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                for (string? rest = each; rest is not null;)
                {
                    var word = rest;
                    rest = LineBreaks.Flow(lines, ref line, ref word, width, measure);
                    var tryLine = line.Length == 0 ? word : line + " " + word;
                    if (line.Length > 0 && measure(tryLine) > width)
                    {
                        lines.Add(line);
                        line = word;
                    }
                    else line = tryLine;
                    if (rest is null) continue;
                    lines.Add(line);
                    line = "";
                }
            lines.Add(line);
        }
        return lines;
    }
}

/// <summary>A mod's typed configs (Kiln.Api's registry: <see cref="Config.All"/>) as the form's fields, through ConfigScreens'
/// model (the value it edits, a value applied that waits for the tick, a refused change's reason) and back.</summary>
internal static class ConfigFields
{
    /// <summary>A field's key: "&lt;config id&gt;/&lt;path&gt;".</summary>
    public static string Key(ConfigFile f, ConfigEntry e) => f.Id + "/" + e.Path;

    /// <summary>The configs of a mod ("kiln" for Kiln's own), in registration order.</summary>
    public static IReadOnlyList<ConfigFile> FilesOf(string modId)
    {
        try { return Config.All.Where(f => f.ModId == modId).ToArray(); }
        catch (Exception) { return []; }
    }

    /// <summary>The caption of a config's top-level entries when an owner has more than one config: the file's own name in
    /// words without the mod's id and the kind ("menus-client" "Menus", "flame-altars-server" "Server"); the mod's main
    /// file (its id alone) is "General".</summary>
    public static string FileCaption(ConfigFile f)
    {
        var id = f.Id;
        var kind = "-" + f.Kind.ToString().ToLowerInvariant();
        if (id.StartsWith(f.ModId + "-", StringComparison.OrdinalIgnoreCase)) id = id[(f.ModId.Length + 1)..];
        else if (string.Equals(id, f.ModId, StringComparison.OrdinalIgnoreCase)) id = "";
        else if (id.EndsWith(kind, StringComparison.OrdinalIgnoreCase)) id = id[..^kind.Length];
        return id.Length == 0 ? KilnText.T("settingspage.general") : SettingsText.Humanize(id);
    }

    /// <summary>Every entry of the configs as fields (but <paramref name="skip"/>'s). Sections: an entry's path ("map.radius":
    /// "Map"), else the file's caption when there are several files or <paramref name="captionFiles"/> (<see cref="FileCaption"/>).</summary>
    public static List<SettingField> Of(IReadOnlyList<ConfigFile> files, string? skip = null, bool captionFiles = false)
    {
        SettingsWords.CheckUnused(files);
        var fields = new List<SettingField>();
        foreach (var f in files)
        {
            IReadOnlyList<ConfigEntry> entries;
            try { entries = f.Entries; }
            catch (Exception) { continue; }
            var readOnly = ConfigScreens.ReadOnly(f);
            var words = SettingsWords.Of(f);
            var caption = files.Count > 1 || captionFiles ? words.File() ?? FileCaption(f) : null;
            (string? Path, bool Closed) section = (null, false);
            foreach (var e in entries)
            {
                var key = Key(f, e);
                if (key == skip) continue;
                var dot = e.Path.LastIndexOf('.');
                if (dot > 0 && (section.Path is not { } p || p.Length != dot || !e.Path.StartsWith(p, StringComparison.Ordinal)))
                    section = (e.Path[..dot], f.StartsClosed(e.Path[..dot]));
                fields.Add(Field(f, e, readOnly, caption, words) with { SectionStartsClosed = dot > 0 && section.Closed });
            }
        }
        // an entry outside every section, among sectioned ones, would read as part of the section drawn before it
        if (fields.Any(x => x.Section is not null) && fields.Any(x => x.Section is null))
            for (var i = 0; i < fields.Count; i++)
                if (fields[i].Section is null) fields[i] = fields[i] with { Section = KilnText.T("settingspage.general") };
        return fields;
    }

    /// <summary>One entry as a field, in its config's words (<see cref="SettingsWords.Of"/>).</summary>
    public static SettingField Field(ConfigFile f, ConfigEntry e, string? readOnly, string? fileCaption) =>
        Field(f, e, readOnly, fileCaption, SettingsWords.Of(f));

    private static SettingField Field(ConfigFile f, ConfigEntry e, string? readOnly, string? fileCaption, SettingsWords words)
    {
        var dot = e.Path.LastIndexOf('.');
        var section = dot > 0 ? words.Section(e.Path[..dot]) : fileCaption;
        var kind = KindOf(e);
        var label = words.Label(e.Path);
        var locked = e.FromServer ? KilnText.T("settingspage.locked.server") : readOnly is null ? null : KilnText.T("settingspage.locked.server_config");
        var who = e.FromServer || readOnly is not null ? SettingWho.Server : f.Kind == ConfigKind.Server ? SettingWho.Host : SettingWho.Player;
        var step = kind == SettingControl.Slider ? e.Step ?? (e.Type == "int" ? 1 : 0) : 0;
        var digits = e.Type == "int" ? 0 : step > 0 ? SettingsText.DigitsOf(step) : Span(e) >= 100 ? 0 : Span(e) >= 10 ? 1 : 2;
        var shown = locked is null ? ConfigScreens.Shown(f, e) : ConfigScreens.Display(e, e.Value);
        // the log names the setting by its key in words, in any language: it is for the mod's author
        Func<string> where = () => $"{f.Owner?.Info.Name ?? f.ModId} ({f.ModId}): setting '{SettingsText.Humanize(e.Path)}' ({f.Id} {e.Path})";
        Action<string>? warn = f.Owner is { } mod ? text => mod.Log.Write(LogLevel.Warn, text) : null;
        var (visual, choices) = kind == SettingControl.Choice
            ? SettingVisuals.Of(e, where, warn, words.HasTexts ? option => words.Option(e.Path, option) : null)
            : (SettingVisual.None, Array.Empty<SettingChoice>());
        return new SettingField
        {
            Key = Key(f, e),
            Label = label,
            Description = words.Description(e),
            Note = ConfigScreens.ServerReads(e),
            Section = section,
            SectionId = f.Id + "/" + (dot > 0 ? e.Path[..dot] : ""),
            Needs = e.ShowWhen.Count > 0 ? (f, e.Path) : null,
            Kind = kind,
            Value = ToSetting(e, kind, shown),
            Default = e.Default is null ? null : ToSetting(e, kind, ConfigScreens.Display(e, e.Default)),
            Active = e.RequiresRestart && !e.FromServer ? ToSetting(e, kind, ConfigScreens.Display(e, e.Value)) : null,
            RequiresRestart = e.RequiresRestart,
            Min = e.Min ?? 0,
            Max = e.Max ?? 0,
            Step = step,
            SoftMin = e.SoftMin,
            SoftMax = e.SoftMax,
            Digits = digits,
            Choices = choices,
            Visual = visual,
            Items = kind == SettingControl.Items ? SettingItemLists.Of(e, where, warn) : null,
            Unit = kind == SettingControl.Slider ? SettingsText.UnitSuffix(e.Unit) : "",
#pragma warning disable KILNX033
            Preview = e.Preview,
#pragma warning restore KILNX033
            PreviewOwner = SettingPreviewOwner.From(f),
            Locked = locked,
            Who = who,
            Error = ConfigScreens.ErrorOf(f, e.Path) is { } refused ? SettingsText.Reason(refused, f.Id, e.Path, label) : null,
            Hint = kind == SettingControl.Items ? null : e.Type switch
            {
                "duration" => KilnText.T("config.hint.duration"),
                var t when t.StartsWith("list", StringComparison.Ordinal) => KilnText.T("config.hint.list"),
                _ => null,
            },
            RawId = f.Id + " · " + e.Path,
        };
    }

    private static double Span(ConfigEntry e) => (e.Max ?? 0) - (e.Min ?? 0);

    /// <summary>The picker for an entry (ConfigScreens' rules): bool a toggle; a number with a range a slider (a whole
    /// number over at most 100 000); an enum a choice; an [ItemPicker] entry its items; anything else a text.</summary>
    public static SettingControl KindOf(ConfigEntry e) => e.ItemCategories is not null ? SettingControl.Items : e.Type switch
    {
        "bool" => SettingControl.Toggle,
        "int" when e.Min is { } lo && e.Max is { } hi && hi - lo <= 100_000 => SettingControl.Slider,
        "float" when e.Min is not null && e.Max is not null => SettingControl.Slider,
        "enum" when e.Options.Count > 0 => SettingControl.Choice,
        _ => SettingControl.Text,
    };

    /// <summary>A config value (as ConfigScreens.Display makes it) as the field's value.</summary>
    public static object? ToSetting(ConfigEntry e, SettingControl kind, object? v) => kind switch
    {
        SettingControl.Toggle => v is true,
        SettingControl.Slider => v is null ? 0.0 : Convert.ToDouble(v, CultureInfo.InvariantCulture),
        SettingControl.Choice => e.Options.FirstOrDefault(o => string.Equals(o, v?.ToString(), StringComparison.OrdinalIgnoreCase)) ?? v?.ToString() ?? "",
        _ => v as string ?? ConfigScreens.Show(e, v),
    };

    /// <summary>A field's value as ConfigScreens commits it for the entry: bool, int, double (snapped to the slider's step),
    /// an enum's name, or text for ConfigFile.TrySet to read.</summary>
    public static object FromSetting(ConfigEntry e, object value) => KindOf(e) switch
    {
        SettingControl.Toggle => value is true,
        SettingControl.Slider when e.Type == "int" => Math.Round(Convert.ToDouble(value, CultureInfo.InvariantCulture)) is var d &&
                                                   d >= int.MinValue && d <= int.MaxValue
            ? (int)d
            : d.ToString("R", CultureInfo.InvariantCulture),  // a long entry past a soft side: as text, which TrySet reads
        // a value past a soft end (the inspector's exact value) as typed: SliderValue would put it back inside the range
        SettingControl.Slider when Convert.ToDouble(value, CultureInfo.InvariantCulture) is var x && (x < e.Min || x > e.Max) => x,
        SettingControl.Slider => ConfigScreens.SliderValue(e, Convert.ToDouble(value, CultureInfo.InvariantCulture)),
        _ => value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    /// <summary>Applies a field's value to its entry (live; the tick saves it). False when the key names no entry here or the
    /// config is read-only now.</summary>
    public static bool Apply(IReadOnlyList<ConfigFile> files, string key, object value)
    {
        var slash = key.IndexOf('/');
        if (slash <= 0) return false;
        var id = key[..slash];
        var path = key[(slash + 1)..];
        var f = files.FirstOrDefault(x => x.Id == id);
        if (f is null || ConfigScreens.ReadOnly(f) is not null) return false;
        ConfigEntry? e;
        try { e = f.Entries.FirstOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase)); }
        catch (Exception) { return false; }
        if (e is null || e.FromServer) return false;
        ConfigScreens.SetLive(f, e.Path, FromSetting(e, value));
        return true;
    }

    /// <summary>A typed exact value for a slider with a soft side (the inspector's field): the value when it is a number the
    /// entry takes (ConfigScreens.TryNumber), else null.</summary>
    public static object? Typed(IReadOnlyList<ConfigFile> files, string key, string text)
    {
        var slash = key.IndexOf('/');
        if (slash <= 0) return null;
        var f = files.FirstOrDefault(x => x.Id == key[..slash]);
        ConfigEntry? e;
        try { e = f?.Entries.FirstOrDefault(x => string.Equals(x.Path, key[(slash + 1)..], StringComparison.OrdinalIgnoreCase)); }
        catch (Exception) { return null; }
        return e is not null && ConfigScreens.TryNumber(e, text, out var v) ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : null;
    }
}
