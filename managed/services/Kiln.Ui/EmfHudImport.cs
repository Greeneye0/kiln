// SPDX-License-Identifier: MIT
// A player's EMF HUD layout, read once into Kiln's own HUD layout (docs/kiln/ui.md, "The EMF HUD layout, read once"). EMF's HUD
// editor saved layouts as <game>/emf/hud/<slug>.json (format 1); the converter below turns one into the game parts' layouts, the
// player's bars and the line boxes' scale and hide, and EmfHudImportRun decides when that happens: once per profile, when the
// profile has no layout of its own and the game's UI space has been measured. Nothing in EMF's folder is ever changed.
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Kiln;

/// <summary>What one EMF layout file says, in Kiln's terms. Converting never throws for what a file holds.</summary>
internal sealed class EmfHudImported
{
    /// <summary>Why nothing was imported (a file that is not JSON or not a layout, a format newer than this knows); null when the
    /// file was understood. What a file says wrong in one field is a note and drops only that field.</summary>
    public string? Refusal { get; init; }

    /// <summary>The game parts that moved, scaled or hid: keys <c>@kiln</c> / <c>game-&lt;part&gt;</c>, anchor top left, offsets
    /// in 1080-canvas units.</summary>
    public IReadOnlyDictionary<HudPanelKey, HudPanelLayout> Parts { get; init; } = new Dictionary<HudPanelKey, HudPanelLayout>();

    /// <summary>The player's bars (none when the file says nothing of them).</summary>
    public BarsLayout Bars { get; init; } = BarsLayout.None;

    /// <summary>The scale and hide of the three line stacks. Their offsets are never taken: Kiln's boxes start elsewhere.</summary>
    public IReadOnlyDictionary<HudAnchor, EmfHudStack> Stacks { get; init; } = new Dictionary<HudAnchor, EmfHudStack>();

    /// <summary>What was dropped or moved, for the log and the marker.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>Nothing to write.</summary>
    public bool IsEmpty => Parts.Count == 0 && Bars.IsEmpty && Stacks.Count == 0;
}

/// <summary>One line stack's scale and hide from the file.</summary>
internal readonly record struct EmfHudStack(float Scale, bool Hidden);

/// <summary>EMF's layout JSON to Kiln's layouts. Pure: text and a width in, values out.</summary>
internal static class EmfHudImport
{
    /// <summary>EMF's file size limit (kLayoutFileMax).</summary>
    internal const int MaxBytes = 64 * 1024;

    /// <summary>The scopes of the 14 game parts, in the order of <see cref="GameHudPart"/>.</summary>
    internal static readonly string[] PartScopes =
    [
        "playerStatusParent", "buffRow", "doActionbar", "compassSurvivalMeterParent", "meterParent", "journalInfo",
        "headDiveAndGliderParent", "lootLogRoot", "bossRoot", "crosshairAligner", "chatParent", "notificationParent", "multiToolRoot", "floatingResourceWidgetRoot",
    ];

    private static readonly string[] BarScopes = ["bar:health", "bar:mana", "bar:stamina"];
    private static readonly string[] StackScopes = ["lines:top_right", "lines:bottom_right", "lines:bottom_left"];
    private static readonly HudAnchor[] StackAnchors = [HudAnchor.TopRight, HudAnchor.BottomRight, HudAnchor.BottomLeft];
    private static readonly string[] BarNames = ["health", "mana", "stamina"];
    // EMF's colour parts and Kiln's slots
    private static readonly (string Name, BarColorSlot Slot)[] ColourParts =
        [("fill", BarColorSlot.Fill), ("empty", BarColorSlot.Empty), ("end", BarColorSlot.FillEnd), ("damage", BarColorSlot.Damage), ("heal", BarColorSlot.Heal)];

    /// <summary>The height of the game's UI canvas (units).</summary>
    internal const float Height = GameHudPartsPlan.CanvasHeight;

    /// <param name="json">The layout file's text.</param>
    /// <param name="width">The width of the game's UI space in 1080-canvas units (1080 times the aspect ratio): EMF's x is a percent
    /// of it. The file does not say which aspect ratio it was made on, so the one now is used.</param>
    public static EmfHudImported Convert(string json, float width)
    {
        if (!float.IsFinite(width) || !(width > 1)) return Refused("the width of the game's UI space is not known");
        if (Encoding.UTF8.GetByteCount(json) > MaxBytes) return Refused("larger than 64 KB");
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }); }
        catch (JsonException e) { return Refused("not JSON: " + e.Message); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Refused("not a HUD layout (the file is not a JSON object)");
            var notes = new List<string>();
            try { return Read(root, width, notes); }
            catch (InvalidOperationException e)  // an invalid Unicode escape in a name or a string
            {
                return Refused("not readable: " + e.Message);
            }
        }
    }

    private static EmfHudImported Refused(string why) => new() { Refusal = why };

    private static EmfHudImported Read(JsonElement root, float width, List<string> notes)
    {
        if (!Field(root, "format", out var format)) return Refused("no \"format\"");
        if (format.ValueKind != JsonValueKind.Number || !format.TryGetDouble(out var f) || !double.IsFinite(f)) return Refused("\"format\" is not a number");
        if (f > 1) return Refused($"made by a newer EMF (format {f.ToString("0.###", CultureInfo.InvariantCulture)}): nothing was imported");
        if (f != 1) return Refused($"format {f.ToString("0.###", CultureInfo.InvariantCulture)} is not a HUD layout format");

        var parts = new Dictionary<HudPanelKey, HudPanelLayout>();
        var bars = BarsLayout.None;
        var stacks = new Dictionary<HudAnchor, EmfHudStack>();
        if (Field(root, "elements", out var elements))
        {
            if (elements.ValueKind != JsonValueKind.Object) notes.Add("\"elements\" is not an object, skipped");
            else
                foreach (var prop in elements.EnumerateObject())
                {
                    var name = prop.Name;
                    var part = Array.FindIndex(PartScopes, s => Same(s, name));
                    var bar = Array.FindIndex(BarScopes, s => Same(s, name));
                    var stack = Array.FindIndex(StackScopes, s => Same(s, name));
                    if (part < 0 && bar < 0 && stack < 0)
                    {
                        notes.Add($"unknown part \"{name}\" skipped");
                        continue;
                    }
                    if (prop.Value.ValueKind != JsonValueKind.Object)
                    {
                        notes.Add($"{name}: not an object, skipped");
                        continue;
                    }
                    var x = Offset(prop.Value, "x", name, notes);
                    var y = Offset(prop.Value, "y", name, notes);
                    var hidden = Hidden(prop.Value, name, notes);
                    if (part >= 0)
                    {
                        var scale = Scale(prop.Value, name, notes);
                        var ox = Math.Clamp(x / 100 * width, -GameHudPartsPlan.MoveMax, GameHudPartsPlan.MoveMax);
                        var oy = Math.Clamp(y / 100 * Height, -GameHudPartsPlan.MoveMax, GameHudPartsPlan.MoveMax);
                        if (ox == 0) ox = 0;
                        if (oy == 0) oy = 0;
                        var layout = new HudPanelLayout(HudAnchor.TopLeft, ox, oy, scale, hidden);
                        var key = new HudPanelKey("@kiln", GameHudPartsPlan.Id((GameHudPart)part));
                        if (layout != new HudPanelLayout(HudAnchor.TopLeft, 0, 0)) parts[key] = layout;
                        else parts.Remove(key);
                    }
                    else if (bar >= 0)
                    {
                        if (Field(prop.Value, "scale", out var s) && !(s.ValueKind == JsonValueKind.Number && s.TryGetDouble(out var one) && one == 1))
                            notes.Add($"{name}.scale: a bar has no scale of its own, left out");
                        bars = BarsOps.Move(bars, (HudBar)bar, x / 100 * width, y / 100 * Height);  // rounded and clamped there
                        bars = BarsOps.SetHidden(bars, (HudBar)bar, hidden);
                    }
                    else
                    {
                        // a stack's place is not taken: Kiln's boxes start elsewhere (a saved box is absolute)
                        var scale = Scale(prop.Value, name, notes);
                        if (scale != 1 || hidden) stacks[StackAnchors[stack]] = new EmfHudStack(scale, hidden);
                        else stacks.Remove(StackAnchors[stack]);
                        if (x != 0 || y != 0) notes.Add($"{name}: its place is not imported (Kiln's boxes start elsewhere)");
                    }
                }
        }

        if (Field(root, "vitals_order", out var order))
        {
            if (Order(order) is { } o)
            {
                if (o != BarOrder.Default) bars = bars with { Order = o };
            }
            else notes.Add("vitals_order is not health, mana and stamina once each, left at health, mana, stamina");
        }
        if (Field(root, "buffs_up", out var up))
        {
            if (up.ValueKind is JsonValueKind.True or JsonValueKind.False) bars = BarsOps.SetStatusUp(bars, up.GetBoolean());
            else notes.Add("buffs_up is not true or false, left at false");
        }
        if (Field(root, "colours", out var colours))
        {
            if (colours.ValueKind != JsonValueKind.Object) notes.Add("colours is not an object, skipped");
            else
                foreach (var prop in colours.EnumerateObject())
                {
                    if (Same(prop.Name, "panel"))
                    {
                        // "game" and a bad value both leave the game's own (a later spelling of "panel" wins)
                        Colour(prop.Value, "colours.panel", notes, out var panel);
                        bars = BarsOps.SetPanel(bars, panel);
                        continue;
                    }
                    var bar = Array.FindIndex(BarNames, s => Same(s, prop.Name));
                    if (bar < 0)
                    {
                        notes.Add($"colours: unknown bar \"{prop.Name}\" skipped");
                        continue;
                    }
                    if (prop.Value.ValueKind != JsonValueKind.Object)
                    {
                        notes.Add($"colours.{prop.Name}: not an object, skipped");
                        continue;
                    }
                    foreach (var part in prop.Value.EnumerateObject())
                    {
                        var at = Array.FindIndex(ColourParts, p => Same(p.Name, part.Name));
                        if (at < 0)
                        {
                            notes.Add($"colours.{prop.Name}: unknown part \"{part.Name}\" skipped");
                            continue;
                        }
                        // "game" and a colour that is not one both leave the game's own (a later spelling of the same part wins)
                        Colour(part.Value, $"colours.{prop.Name}.{part.Name}", notes, out var rgba);
                        bars = BarsOps.SetColor(bars, (HudBar)bar, ColourParts[at].Slot, rgba);
                    }
                }
        }
        return new EmfHudImported { Parts = parts, Bars = bars, Stacks = stacks, Notes = notes };
    }

    private static bool Field(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        var found = false;
        foreach (var p in obj.EnumerateObject())
            if (p.NameEquals(name)) { value = p.Value; found = true; }  // the last one of a repeated name, as a map would keep it
        return found;
    }

    // EMF reads part and bar names in any case
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static float Round(double v) => (float)(Math.Round(v * 100.0) / 100.0);

    // a percent of the UI space: -100 to 100 in hundredths; a field that is not a number is the default 0
    private static float Offset(JsonElement obj, string field, string where, List<string> notes)
    {
        if (!Field(obj, field, out var v)) return 0;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var d))
        {
            notes.Add($"{where}.{field} is not a number, left at 0");
            return 0;
        }
        if (!double.IsFinite(d))
        {
            notes.Add($"{where}.{field}: {d.ToString("0.###", CultureInfo.InvariantCulture)} is outside -100 to 100, left at 0");
            return 0;
        }
        var clamped = Math.Clamp(d, -100, 100);
        if (d is < -100 or > 100) notes.Add($"{where}.{field}: {d.ToString("0.###", CultureInfo.InvariantCulture)} is outside -100 to 100, kept at {clamped.ToString("0.##", CultureInfo.InvariantCulture)}");
        return Round(clamped);
    }

    private static float Scale(JsonElement obj, string where, List<string> notes)
    {
        if (!Field(obj, "scale", out var v)) return 1;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var d))
        {
            notes.Add($"{where}.scale is not a number, left at 1");
            return 1;
        }
        if (!double.IsFinite(d))
        {
            notes.Add($"{where}.scale: {d.ToString("0.###", CultureInfo.InvariantCulture)} is outside 0.5 to 2, left at 1");
            return 1;
        }
        var clamped = Math.Clamp(d, GameHudPartsPlan.ScaleMin, GameHudPartsPlan.ScaleMax);
        if (d is < GameHudPartsPlan.ScaleMin or > GameHudPartsPlan.ScaleMax)
            notes.Add($"{where}.scale: {d.ToString("0.###", CultureInfo.InvariantCulture)} is outside 0.5 to 2, kept at {clamped.ToString("0.##", CultureInfo.InvariantCulture)}");
        return Round(clamped);
    }

    private static bool Hidden(JsonElement obj, string where, List<string> notes)
    {
        if (!Field(obj, "hidden", out var v)) return false;
        if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) return v.GetBoolean();
        notes.Add($"{where}.hidden is not true or false, left at false");
        return false;
    }

    private static BarOrder? Order(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 3) return null;
        Span<HudBar> a = stackalloc HudBar[3];
        var i = 0;
        foreach (var item in v.EnumerateArray())
        {
            var at = item.ValueKind == JsonValueKind.String ? Array.FindIndex(BarNames, n => Same(n, item.GetString()!)) : -1;
            if (at < 0) return null;
            a[i++] = (HudBar)at;
        }
        var order = new BarOrder(a[0], a[1], a[2]);
        return order.IsPermutation ? order : null;
    }

    /// <summary>A colour of EMF's file: "#rrggbb", "#rrggbbaa" (the # is optional there), or "game". Returns whether the value was a
    /// colour or "game"; <paramref name="rgba"/> is null for "game" and for a value that is neither (the game's own colour). EMF's
    /// "#rrggbb" keeps the game's alpha, as Kiln's does; an explicit alpha of 00 would be Kiln's "the game's alpha", so it becomes
    /// 01 (it was meant as see-through).</summary>
    private static bool Colour(JsonElement v, string where, List<string> notes, out uint? rgba)
    {
        rgba = null;
        var text = v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (text is not null && Same(text, "game")) return true;
        if (text is not null)
        {
            var spelled = text.Length > 0 && text[0] == '#' ? text : "#" + text;
            if (BarColors.Parse(spelled) is { } parsed)
            {
                rgba = spelled.Length == 9 && (parsed & 0xFF) == 0 ? parsed | 1u : parsed;
                return true;
            }
        }
        notes.Add($"{where}: not a colour (#rrggbb or #rrggbbaa), left at the game's");
        return false;
    }

    /// <summary>EMF's profile_slug (profiles.cpp): the file name of a layout's name. Letters and digits of ASCII, lower case, runs of
    /// anything else become one "-"; a name with letters outside ASCII gets the FNV-1a hash of its lower-cased UTF-8 bytes after
    /// it (so such names stay apart); a name with nothing usable is "profile-" and the hash; Windows device names get "-profile".</summary>
    internal static string Slug(string raw)
    {
        var name = raw.Trim(' ', '\t');
        var bytes = Encoding.UTF8.GetBytes(name);
        var slug = new StringBuilder();
        var dash = false;
        var other = false;
        foreach (var b in bytes)
        {
            if (b >= 0x80) other = true;
            var c = b is >= (byte)'A' and <= (byte)'Z' ? (char)(b - 'A' + 'a') : (char)b;
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                if (dash && slug.Length > 0) slug.Append('-');
                dash = false;
                slug.Append(c);
            }
            else dash = true;
        }
        uint h = 0x811c9dc5u;
        foreach (var b in bytes) h = (h ^ (b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b - 'A' + 'a') : b)) * 0x01000193u;
        var hash = h.ToString("x8", CultureInfo.InvariantCulture);
        if (slug.Length == 0) return "profile-" + hash;
        if (other) return slug + "-" + hash;
        var s = slug.ToString();
        return Devices.Contains(s) ? s + "-profile" : s;
    }

    private static readonly HashSet<string> Devices =
    [
        "con", "prn", "aux", "nul", "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9",
    ];

    /// <summary>The value of <c>[hud_editor] active_layout</c> in EMF's emf_core.ini text (section and key in any case; a
    /// <c>;</c> ends the value; trimmed), or null when there is none or it is empty.</summary>
    internal static string? ActiveLayoutName(string iniText)
    {
        var inside = false;
        string? found = null;
        foreach (var raw in iniText.Split('\n'))
        {
            var line = raw.Trim(' ', '\t', '\r', '﻿');
            if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
            if (line[0] == '[')
            {
                var end = line.IndexOf(']');
                inside = end > 0 && Same(line[1..end].Trim(), "hud_editor");
                continue;
            }
            if (!inside) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0 || !Same(line[..eq].Trim(), "active_layout")) continue;
            var value = line[(eq + 1)..];
            var semi = value.IndexOf(';');
            if (semi >= 0) value = value[..semi];
            found = value.Trim(' ', '\t');  // the last one wins, as the Windows ini reader gives it
        }
        return string.IsNullOrEmpty(found) ? null : found;
    }
}

/// <summary>What the run-once needs of the world, as one seam (tests have a fake; <see cref="EmfHudImportRun.LiveHost"/> is the game).</summary>
internal interface IEmfHudImportHost
{
    /// <summary>The active profile's config folder (the layout file and the marker live under it).</summary>
    string Profile { get; }

    /// <summary>Loads the active profile's layout file if that is not done yet.</summary>
    void LoadProfile();

    /// <summary>The layout file could not be read: edits stay in memory, so nothing is imported and no marker is written.</summary>
    bool LayoutReadOnly { get; }

    /// <summary>The profile has a layout of a game part or of the bars.</summary>
    bool HasPartsOrBars { get; }

    /// <summary>An editor holds an unsaved arrangement draft on game parts or player bars.</summary>
    bool HasPartsOrBarsDraft { get; }

    bool MarkerExists(string profile);

    /// <summary>Writes the marker whole into <paramref name="profile"/> (false when it could not or the profile switched).</summary>
    bool WriteMarker(string profile, string json);

    /// <summary>The active layout's name from EMF's ini, or null.</summary>
    string? ActiveLayoutName();

    /// <summary>The text of EMF's &lt;slug&gt;.json and its path, or null when there is no such usable file.</summary>
    string? ReadLayout(string slug, out string path);

    /// <summary>The measured width of the game's UI space in 1080-canvas units, or null while there is no usable measurement.</summary>
    float? MeasuredWidth();

    /// <summary>Asks for the measurement to be made (the game's HUD parts are read for a few seconds).</summary>
    void WantMeasurement();

    /// <summary>Writes imported game parts and player bars into <paramref name="profile"/> after verifying ownership at the point of application.</summary>
    HudLayouts.ImportWriteResult ApplyParts(string profile, IReadOnlyDictionary<HudPanelKey, HudPanelLayout> parts, BarsLayout bars);

    /// <summary>Scale and hide for a line box in <paramref name="profile"/>; only succeeds when measured and without a saved override or arrangement draft.</summary>
    HudPanels.LineBoxLookResult ApplyStack(string profile, HudAnchor anchor, float scale, bool hidden);

    void Log(string line);
}

/// <summary>The one-time import: every UI tick it does as little as a comparison until the profile changes.</summary>
internal sealed class EmfHudImportRun(IEmfHudImportHost host)
{
    /// <summary>The marker's name under the profile's <c>emf/</c> folder.</summary>
    internal const string MarkerName = "hud-import.json";

    private string? _doneFor;
    private string? _profile;
    private string? _text, _path, _layoutName;

    /// <summary>The profile this run has finished with (tests).</summary>
    internal string? DoneFor => _doneFor;

    public void Tick()
    {
        host.LoadProfile();
        var profile = host.Profile;
        if (_profile != profile)
        {
            _profile = profile;
            _text = _path = _layoutName = null;
        }
        if (_doneFor == profile) return;
        if (host.LayoutReadOnly) { _doneFor = profile; return; }
        if (host.MarkerExists(profile)) { _doneFor = profile; return; }
        if (host.HasPartsOrBars)
        {
            Finish(profile, "existing-layout", null, null, null, null, "the profile already had a HUD layout of its own");
            return;
        }
        if (host.HasPartsOrBarsDraft) return;  // wait until the player applies or discards the active game-part or bar draft
        if (_text is null)
        {
            var name = host.ActiveLayoutName() ?? "Default";
            var slug = EmfHudImport.Slug(name);
            _text = host.ReadLayout(slug, out _path);
            _layoutName = name;
            if (_text is null && slug != "default")
            {
                _text = host.ReadLayout("default", out _path);
                _layoutName = "Default";
            }
            if (_text is null)
            {
                Finish(profile, "no-layout", null, null, null, null, "there is no EMF HUD layout file");
                return;
            }
        }
        if (host.MeasuredWidth() is not { } width)
        {
            host.WantMeasurement();  // the layout needs the game's UI space; asked again next tick
            return;
        }
        var imported = EmfHudImport.Convert(_text, width);
        if (imported.Refusal is { } refusal)
        {
            host.Log($"EMF HUD layout {_path} was not imported: {refusal}");
            Finish(profile, "refused", _path, _layoutName, width, imported, refusal);
            return;
        }
        var partsWrite = host.ApplyParts(profile, imported.Parts, imported.Bars);
        if (partsWrite == HudLayouts.ImportWriteResult.ExistingLayout)
        {
            Finish(profile, "existing-layout", null, null, null, null, "the profile already had a HUD layout of its own");
            return;
        }
        if (partsWrite != HudLayouts.ImportWriteResult.Written)
        {
            _text = _path = _layoutName = null;  // profile switched or became read-only mid-tick: do not mark or write
            return;
        }
        var stacks = new List<string>();
        var skipped = new List<string>();
        var extraNotes = new List<string>();
        var notDrawn = 0;
        var keptExisting = 0;
        foreach (var (anchor, look) in imported.Stacks.OrderBy(s => s.Key))
        {
            switch (host.ApplyStack(profile, anchor, look.Scale, look.Hidden))
            {
                case HudPanels.LineBoxLookResult.Saved:
                    stacks.Add(anchor.ToString());
                    break;
                case HudPanels.LineBoxLookResult.NotDrawn:
                    skipped.Add(anchor.ToString());
                    notDrawn++;
                    break;
                case HudPanels.LineBoxLookResult.HasOverride:
                    skipped.Add(anchor.ToString());
                    keptExisting++;
                    extraNotes.Add($"{anchor}: already has a saved layout in this profile, kept");
                    break;
                case HudPanels.LineBoxLookResult.HasDraft:
                    skipped.Add(anchor.ToString());
                    keptExisting++;
                    extraNotes.Add($"{anchor}: has an unsaved arrangement draft, kept");
                    break;
                default:
                    _text = _path = _layoutName = null;  // profile switched or became read-only mid-apply: do not mark
                    return;
            }
        }
        var skippedDetail = skipped.Count == 0 ? ""
            : notDrawn > 0 && keptExisting > 0 ? $" ({skipped.Count} left out: {notDrawn} not drawn yet, {keptExisting} already customised or being arranged)"
            : keptExisting > 0 ? $" ({skipped.Count} left out: already customised or being arranged)"
            : $" ({skipped.Count} left out: not drawn yet)";
        var what = $"{imported.Parts.Count} game part(s), {(imported.Bars.IsEmpty ? "no" : "the")} player's bars, " +
                   $"{stacks.Count} line box(es) scaled or hidden{skippedDetail}";
        host.Log($"EMF HUD layout '{_layoutName}' ({_path}) read once into this profile: {what}" +
                 (imported.Notes.Count > 0 ? $"; {imported.Notes.Count} field(s) dropped" : ""));
        var appliedAny = imported.Parts.Count > 0 || !imported.Bars.IsEmpty || stacks.Count > 0;
        Finish(profile, appliedAny ? "imported" : "nothing", _path, _layoutName, width, imported, null, stacks, skipped, extraNotes);
    }

    private void Finish(string profile, string result, string? path, string? layout, float? width, EmfHudImported? imported, string? reason,
        List<string>? stacks = null, List<string>? stacksLeftOut = null, List<string>? extraNotes = null)
    {
        var json = Marker(result, path, layout, width, imported, reason, stacks, stacksLeftOut, extraNotes);
        if (!host.WriteMarker(profile, json))
            host.Log("could not write the EMF HUD import marker (emf/" + MarkerName + "); the layout stays as it is");
        _doneFor = profile;
        _text = null;
    }

    private static string Marker(string result, string? path, string? layout, float? width, EmfHudImported? imported, string? reason,
        List<string>? stacks, List<string>? stacksLeftOut, List<string>? extraNotes)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteNumber("format", 1);
            json.WriteString("result", result);
            json.WriteString("at", DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
            if (reason is not null) json.WriteString("reason", reason);
            if (path is not null) json.WriteString("source", path);
            if (layout is not null) json.WriteString("layout", layout);
            if (width is { } w) json.WriteNumber("uiWidth", w);
            if (imported is { Refusal: null })
            {
                json.WriteStartArray("gameParts");
                foreach (var key in imported.Parts.Keys.OrderBy(k => k.Id, StringComparer.Ordinal)) json.WriteStringValue(key.Id);
                json.WriteEndArray();
                json.WriteBoolean("bars", !imported.Bars.IsEmpty);
                json.WriteStartArray("lineBoxes");
                foreach (var s in stacks ?? []) json.WriteStringValue(s);
                json.WriteEndArray();
                json.WriteStartArray("lineBoxesLeftOut");
                foreach (var s in stacksLeftOut ?? []) json.WriteStringValue(s);
                json.WriteEndArray();
                json.WriteStartArray("notes");
                foreach (var n in imported.Notes) json.WriteStringValue(n);
                foreach (var n in extraNotes ?? []) json.WriteStringValue(n);
                json.WriteEndArray();
            }
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    // ---- the game ----

    /// <summary>The run of the game: every UI tick (GameUi.OnTick).</summary>
    internal static EmfHudImportRun Live = new(new LiveHost());

    /// <summary>The real host: HudLayouts, HudPanels, GameHudParts and EMF's files under the game folder.</summary>
    internal sealed class LiveHost : IEmfHudImportHost
    {
        /// <summary>The game folder (the parent of the kiln folder); tests give their own.</summary>
        internal static Func<string> GameDir = static () => KilnPaths.Server;

        public string Profile => KilnPaths.Config;
        public void LoadProfile() => HudLayouts.Load();
        public bool LayoutReadOnly => HudLayouts.IsReadOnly;
        public bool HasPartsOrBars => HudLayouts.Any(HudPanels.IsGameKey) || !HudLayouts.ReadBars().IsEmpty;
        public bool HasPartsOrBarsDraft => HudPanels.HasGamePartDraft || PlayerBarEdits.HasPreview;

        private static string MarkerPath(string profile) => Path.Combine(profile, "emf", MarkerName);

        public bool MarkerExists(string profile)
        {
            try { return File.Exists(MarkerPath(profile)); }
            catch (Exception) { return false; }
        }

        public bool WriteMarker(string profile, string json)
        {
            if (KilnPaths.Config != profile) return false;
            try
            {
                var path = MarkerPath(profile);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temp, json, new UTF8Encoding(false));
                    File.Move(temp, path, true);
                }
                finally { File.Delete(temp); }
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        public string? ActiveLayoutName()
        {
            var text = ReadSmallText(Path.Combine(GameDir(), "emf", "emf_core.ini"), 256 * 1024);
            return text is null ? null : EmfHudImport.ActiveLayoutName(text);
        }

        public string? ReadLayout(string slug, out string path)
        {
            path = Path.Combine(GameDir(), "emf", "hud", slug + ".json");
            return ReadSmallText(path, EmfHudImport.MaxBytes);
        }

        // a plain file of at most `max` bytes: no link, no reparse point; the byte order mark of UTF-8 and UTF-16 is honoured
        private static string? ReadSmallText(string path, int max)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > max) return null;
                var bytes = File.ReadAllBytes(path);
                if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
                if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
                var skip = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
                return Encoding.UTF8.GetString(bytes, skip, bytes.Length - skip);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }

        public float? MeasuredWidth() => HudPanels.MeasuredGameWidth();

        public void WantMeasurement() => GameHudParts.Available(out _, wantRead: true);

        public HudLayouts.ImportWriteResult ApplyParts(string profile, IReadOnlyDictionary<HudPanelKey, HudPanelLayout> parts, BarsLayout bars) =>
            HudLayouts.TryWriteImportPartsAndBars(profile, parts, bars);

        public HudPanels.LineBoxLookResult ApplyStack(string profile, HudAnchor anchor, float scale, bool hidden) =>
            HudPanels.TrySaveLineBoxLook(anchor, scale, hidden, profile);

        public void Log(string line) => UiEngine.Log(LogLevel.Info, line);
    }

    internal static void ResetForTests() => Live = new EmfHudImportRun(new LiveHost());
}
