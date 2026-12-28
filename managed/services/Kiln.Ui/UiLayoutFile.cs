// SPDX-License-Identifier: MIT
// The two files of the named UI layouts (docs/kiln/files.md):
//   kiln/data/kiln-ui/layouts.json          the player's layouts, the same in every profile
//   <profile's config>/_ui-layout-undo.json which one this profile used last, and what was there before it (one step back)
// Both are written a moment after a change and at a mod's unload or the game's quit. One that cannot be read, or that a newer
// Kiln wrote, is left as it is: what the player does stays in memory this start.
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Kiln;

/// <summary>A layout as JSON, and back. What is not understood in a file is left out by itself.</summary>
internal static class UiLayoutJson
{
    private static readonly string[] BarNames = ["health", "mana", "stamina"];

    public static void Write(Utf8JsonWriter json, UiLayoutData l)
    {
        json.WriteStartObject();
        json.WriteString("name", l.Name);
        if (l.Width > 0) json.WriteNumber("width", l.Width);
        json.WriteStartObject("mods");
        var mods = l.Windows.Keys.Select(k => k.Mod).Concat(l.Pieces.Keys.Select(k => k.Mod)).Distinct(StringComparer.Ordinal);
        foreach (var mod in mods.Order(StringComparer.Ordinal))
        {
            json.WriteStartObject(mod);
            foreach (var (kind, window) in new[] { ("screens", false), ("windows", true) })
            {
                var some = l.Windows.Where(w => w.Key.Mod == mod && w.Key.Window == window).OrderBy(w => w.Key.Id, StringComparer.Ordinal).ToArray();
                if (some.Length == 0) continue;
                json.WriteStartObject(kind);
                foreach (var (key, entry) in some)
                {
                    json.WritePropertyName(key.Id);
                    if (entry is { } e) UiPlacements.ToJson(e).WriteTo(json);
                    else json.WriteNullValue();
                }
                json.WriteEndObject();
            }
            var hud = l.Pieces.Where(p => p.Key.Mod == mod).OrderBy(p => p.Key.Id, StringComparer.Ordinal).ToArray();
            if (hud.Length > 0)
            {
                json.WriteStartObject("hud");
                foreach (var (key, piece) in hud)
                {
                    if (piece is not { } p)
                    {
                        json.WriteNull(key.Id);
                        continue;
                    }
                    json.WriteStartObject(key.Id);
                    json.WriteString("anchor", p.Layout.Anchor.ToString());
                    json.WriteNumber("offsetX", p.Layout.OffsetX);
                    json.WriteNumber("offsetY", p.Layout.OffsetY);
                    json.WriteNumber("scale", p.Layout.Scale);
                    json.WriteBoolean("hidden", p.Layout.Hidden);
                    if (p.Follow != 0) json.WriteNumber("follow", p.Follow);
                    json.WriteEndObject();
                }
                json.WriteEndObject();
            }
            json.WriteEndObject();
        }
        json.WriteEndObject();
        if (l.Bars is { } bars)
        {
            json.WriteStartObject("bars");
            foreach (var bar in BarColors.Bars)
            {
                var b = bars.Of(bar);
                if (b == default) continue;
                json.WriteStartObject(BarNames[(int)bar]);
                json.WriteNumber("dx", b.Dx);
                json.WriteNumber("dy", b.Dy);
                json.WriteBoolean("hidden", b.Hidden);
                if (b.Follow != 0) json.WriteNumber("follow", b.Follow);
                json.WriteEndObject();
            }
            json.WriteStartArray("order");
            for (var i = 0; i < 3; i++) json.WriteStringValue(BarNames[(int)bars.Order.At(i)]);
            json.WriteEndArray();
            json.WriteBoolean("statusUp", bars.StatusUp);
            json.WriteEndObject();
        }
        json.WriteEndObject();
    }

    /// <summary>The layout of a value; null when it is none, or has no name.</summary>
    public static UiLayoutData? Read(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || UiLayoutData.CleanName(Text(value, "name")) is not { } name) return null;
        var windows = new Dictionary<(string Mod, bool Window, string Id), UiPlacements.Entry?>();
        var pieces = new Dictionary<HudPanelKey, LayoutPiece?>();
        if (value.TryGetProperty("mods", out var mods) && mods.ValueKind == JsonValueKind.Object)
            foreach (var m in mods.EnumerateObject())
            {
                if (m.Value.ValueKind != JsonValueKind.Object || Key(m) is not { } mod) continue;
                foreach (var kind in m.Value.EnumerateObject())
                {
                    var what = Key(kind);
                    if (what is not ("screens" or "windows" or "hud") || kind.Value.ValueKind != JsonValueKind.Object) continue;
                    foreach (var item in kind.Value.EnumerateObject())
                    {
                        if (Key(item) is not { } id) continue;
                        var none = item.Value.ValueKind == JsonValueKind.Null;
                        try
                        {
                            if (what == "hud")
                            {
                                if (none) pieces[new(mod, id)] = null;
                                else if (HudLayouts.Parse(item.Value) is { } layout)
                                    pieces[new(mod, id)] = new LayoutPiece(layout, Follow(item.Value));
                            }
                            else if (none) windows[(mod, what == "windows", id)] = null;
                            else if (UiPlacements.Parse(item.Value) is { } entry)
                                windows[(mod, what == "windows", id)] = entry with { AlsoKilns = false };
                        }
                        catch (InvalidOperationException) { }  // an invalid Unicode escape in a field: that entry is dropped
                    }
                }
            }
        BarsPlace? places = null;
        if (value.TryGetProperty("bars", out var bars) && bars.ValueKind == JsonValueKind.Object)
        {
            // the names and the checks of the HUD layout's own section (BarsJson); a colour somebody wrote in is not taken along
            var p = BarsPlace.From(BarsJson.Read(bars));
            foreach (var bar in BarColors.Bars)
                if (bars.TryGetProperty(BarNames[(int)bar], out var b) && b.ValueKind == JsonValueKind.Object)
                    p = p.With(bar, p.Of(bar) with { Follow = Follow(b) });
            places = p;
        }
        var width = value.TryGetProperty("width", out var w) && w.ValueKind == JsonValueKind.Number && w.TryGetSingle(out var f) &&
                    f is > 0 and <= UiLayoutData.MaxWidth ? f : 0;
        return new UiLayoutData { Name = name, Width = width, Windows = windows, Pieces = pieces, Bars = places };
    }

    private static float Follow(JsonElement v) =>
        v.TryGetProperty("follow", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetSingle(out var f) && UiLayoutData.IsFollow(f) ? f : 0;

    internal static string? Text(JsonElement v, string key)
    {
        try { return v.TryGetProperty(key, out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null; }
        catch (InvalidOperationException) { return null; }
    }

    // JsonDocument decodes an escaped name only when it is read
    private static string? Key(JsonProperty property)
    {
        try { return HudLayouts.ValidId(property.Name) ? property.Name : null; }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>Whether the file is of a version this Kiln writes.</summary>
    internal static bool Known(JsonElement root, int version) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Number &&
        v.TryGetInt32(out var n) && n == version;

    /// <summary>Writes a file whole or not at all.</summary>
    internal static void Replace(string path, Action<Utf8JsonWriter> body)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var json = new Utf8JsonWriter(file, new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                json.WriteStartObject();
                body(json);
                json.WriteEndObject();
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    internal static bool IsFileProblem(Exception e) => e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException;
}

/// <summary>The player's layouts. One list for every profile. Any thread; never reads or writes the disk under the list's lock.</summary>
internal static class UiLayoutStore
{
    private const int Version = 1;
    private static readonly object Disk = new(), Gate = new();
    private static List<UiLayoutData> _layouts = [];
    // changes since the last write, by name (null: removed). Put over what the file holds then: another game of this folder,
    // started from another profile, may have added its own
    private static readonly List<(string Name, UiLayoutData? Layout)> Pending = [];
    private static string? _path;
    private static bool _readOnly;
    private static Timer? _worker;

    /// <summary>How long after a change the file is written. Tests set it.</summary>
    internal static TimeSpan Debounce = TimeSpan.FromMilliseconds(500);

    public static string FilePath => Path.Combine(KilnPaths.Root, "data", "kiln-ui", "layouts.json");

    /// <summary>The file could not be read, or a newer Kiln wrote it: it is left as it is, changes stay in memory this start.</summary>
    public static bool IsReadOnly
    {
        get
        {
            Load();
            lock (Gate) return _readOnly;
        }
    }

    /// <summary>The layouts, oldest first.</summary>
    public static IReadOnlyList<UiLayoutData> All()
    {
        Load();
        lock (Gate) return [.. _layouts];
    }

    public static UiLayoutData? Find(string? name)
    {
        if (name is null) return null;
        Load();
        lock (Gate) return _layouts.Find(l => UiLayoutData.SameName(l.Name, name));
    }

    /// <summary>Keeps the layout: in the place of the one with that name, or at the end.</summary>
    public static void Put(UiLayoutData layout)
    {
        Load();
        lock (Gate) Change(layout.Name, layout);
    }

    /// <summary>Keeps the layout as a new one: its name with " (2)" and so on when there is one of that name.</summary>
    public static UiLayoutData Add(UiLayoutData layout)
    {
        Load();
        lock (Gate)
        {
            layout = layout with { Name = FreeLocked(layout.Name) };
            Change(layout.Name, layout);
            return layout;
        }
    }

    public static bool Remove(string name)
    {
        Load();
        lock (Gate)
        {
            if (!_layouts.Exists(l => UiLayoutData.SameName(l.Name, name))) return false;
            Change(name, null);
            return true;
        }
    }

    /// <summary>False when there is no layout <paramref name="from"/>, or another one is called <paramref name="to"/>.</summary>
    public static bool Rename(string from, string to)
    {
        Load();
        lock (Gate)
        {
            var at = _layouts.FindIndex(l => UiLayoutData.SameName(l.Name, from));
            if (at < 0 || _layouts.FindIndex(l => UiLayoutData.SameName(l.Name, to)) is var other && other >= 0 && other != at) return false;
            if (_layouts[at].Name == to) return true;
            Change(from, _layouts[at] with { Name = to });
            return true;
        }
    }

    private static string FreeLocked(string name)
    {
        bool Taken(string n) => _layouts.Exists(l => UiLayoutData.SameName(l.Name, n));
        if (!Taken(name)) return name;
        for (var i = 2; ; i++)
        {
            var tail = $" ({i})";
            var head = name.Length + tail.Length <= UiLayoutData.MaxName ? name : name[..(UiLayoutData.MaxName - tail.Length)];
            if (char.IsHighSurrogate(head[^1])) head = head[..^1];
            if (!Taken(head.TrimEnd() + tail)) return head.TrimEnd() + tail;
        }
    }

    // under Gate
    private static void Change(string name, UiLayoutData? layout)
    {
        Apply(_layouts, name, layout);
        Pending.Add((name, layout));
        Schedule();
    }

    // a layout with another name than `name`: that one was renamed, and keeps its place in the list
    private static void Apply(List<UiLayoutData> layouts, string name, UiLayoutData? layout)
    {
        var at = layouts.FindIndex(l => UiLayoutData.SameName(l.Name, name));
        if (layout is null)
        {
            if (at >= 0) layouts.RemoveAt(at);
        }
        else
        {
            if (at >= 0) layouts[at] = layout;
            else layouts.Add(layout);
            layouts.RemoveAll(l => !ReferenceEquals(l, layout) && UiLayoutData.SameName(l.Name, layout.Name));
        }
    }

    private static void Load()
    {
        var path = FilePath;
        lock (Gate)
            if (_path == path) return;
        string? warning = null;
        lock (Disk)
        {
            lock (Gate)
                if (_path == path) return;
            List<UiLayoutData> read = [];
            var readOnly = false;
            try { read = ReadFile(path); }
            catch (Exception e) when (UiLayoutJson.IsFileProblem(e))
            {
                readOnly = true;
                warning = $"{path}: {e.Message} (the file is left as it is; changes to the UI layouts stay in memory this start)";
            }
            lock (Gate) (_path, _layouts, _readOnly) = (path, read, readOnly);
        }
        if (warning is not null) UiEngine.Log(LogLevel.Warn, warning);
    }

    private static List<UiLayoutData> ReadFile(string path)
    {
        var layouts = new List<UiLayoutData>();
        try
        {
            using var file = File.OpenRead(path);
            using var doc = JsonDocument.Parse(file);
            if (!UiLayoutJson.Known(doc.RootElement, Version) || !doc.RootElement.TryGetProperty("layouts", out var all) ||
                all.ValueKind != JsonValueKind.Array)
                throw new JsonException("not a layouts file of this Kiln's version");
            foreach (var one in all.EnumerateArray())
                if (UiLayoutJson.Read(one) is { } l) Apply(layouts, l.Name, l);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        return layouts;
    }

    // under Gate
    private static void Schedule()
    {
        if (_readOnly || _worker is not null) return;
        using (ExecutionContext.IsFlowSuppressed() ? default(AsyncFlowControl?) : ExecutionContext.SuppressFlow())
            _worker = new Timer(static _ => Flush(), null, Debounce, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Writes what changed now; nothing when nothing did. Not on the render thread.</summary>
    public static void Flush()
    {
        string? warning = null;
        lock (Disk)
        {
            string path;
            (string Name, UiLayoutData? Layout)[] changes;
            lock (Gate)
            {
                _worker?.Dispose();
                _worker = null;
                if (_path is null || _readOnly || Pending.Count == 0) return;
                path = _path;
                changes = [.. Pending];
            }
            try
            {
                var layouts = ReadFile(path);
                foreach (var (name, layout) in changes) Apply(layouts, name, layout);
                UiLayoutJson.Replace(path, json =>
                {
                    json.WriteString("comment", "Kiln: the UI layouts the player saved (F10 > HUD > Layouts), for every profile. null: at its own place.");
                    json.WriteNumber("version", Version);
                    json.WriteStartArray("layouts");
                    foreach (var l in layouts) UiLayoutJson.Write(json, l);
                    json.WriteEndArray();
                });
                lock (Gate)
                {
                    Pending.RemoveRange(0, changes.Length);
                    foreach (var (name, layout) in Pending) Apply(layouts, name, layout);
                    _layouts = layouts;
                }
            }
            catch (Exception e) when (UiLayoutJson.IsFileProblem(e))
            {
                // a file somebody made unreadable meanwhile is not written over; a full or busy disk is tried again at the next flush
                if (e is JsonException or InvalidOperationException)
                    lock (Gate) _readOnly = true;
                warning = $"{path}: {e.Message} (the UI layouts are not saved yet)";
            }
        }
        if (warning is not null) UiEngine.Log(LogLevel.Warn, warning);
    }

    internal static void ResetForTests()
    {
        lock (Disk)
        lock (Gate)
        {
            _worker?.Dispose();
            _worker = null;
            _path = null;
            _layouts = [];
            _readOnly = false;
            Pending.Clear();
            Debounce = TimeSpan.FromMilliseconds(500);
        }
    }
}

/// <summary>What the active profile remembers of layouts: the one used last, and the arrangement before it (one step back).</summary>
internal static class UiLayoutUndo
{
    internal const string FileName = "_ui-layout-undo.json";  // no mod's config: a mod id cannot start with an underscore
    private const int Version = 1;
    private static readonly object Disk = new(), Gate = new();
    private static string? _directory;
    private static string? _used;
    private static UiLayoutData? _before;
    private static bool _readOnly, _dirty;
    // a profile that was left before its change was written
    private static readonly Dictionary<string, (string? Used, UiLayoutData? Before)> Left = new(StringComparer.Ordinal);
    private static Timer? _worker;

    /// <summary>The name of the layout used last in this profile, and what was there before (null: nothing to take back).</summary>
    public static (string? Used, UiLayoutData? Before) Get()
    {
        Load();
        lock (Gate) return (_used, _before);
    }

    public static void Set(string? used, UiLayoutData? before)
    {
        Load();
        lock (Gate)
        {
            if (_used == used && _before is null && before is null) return;
            (_used, _before, _dirty) = (used, before, true);
            if (_readOnly || _worker is not null) return;
            using (ExecutionContext.IsFlowSuppressed() ? default(AsyncFlowControl?) : ExecutionContext.SuppressFlow())
                _worker = new Timer(static _ => Flush(), null, UiLayoutStore.Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private static void Load()
    {
        var directory = KilnPaths.Config;
        lock (Gate)
            if (_directory == directory) return;
        string? warning = null;
        lock (Disk)
        {
            lock (Gate)
                if (_directory == directory) return;
            string? used = null;
            UiLayoutData? before = null;
            bool readOnly = false, dirty = false;
            lock (Gate)
                if (Left.Remove(directory, out var left)) (used, before, dirty) = (left.Used, left.Before, true);
            if (!dirty)
            {
                var path = Path.Combine(directory, FileName);
                try
                {
                    using var file = File.OpenRead(path);
                    using var doc = JsonDocument.Parse(file);
                    var root = doc.RootElement;
                    if (!UiLayoutJson.Known(root, Version)) throw new JsonException("not a file of this Kiln's version");
                    used = UiLayoutData.CleanName(UiLayoutJson.Text(root, "used"));
                    if (root.TryGetProperty("before", out var b)) before = UiLayoutJson.Read(b);
                }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
                catch (Exception e) when (UiLayoutJson.IsFileProblem(e))
                {
                    readOnly = true;
                    warning = $"{path}: {e.Message} (the file is left as it is this start)";
                }
            }
            lock (Gate)
            {
                if (_directory is { } was && _dirty && !_readOnly) Left[was] = (_used, _before);
                (_directory, _used, _before, _readOnly, _dirty) = (directory, used, before, readOnly, dirty);
            }
        }
        if (warning is not null) UiEngine.Log(LogLevel.Warn, warning);
    }

    /// <summary>Writes what changed now; nothing when nothing did. Not on the render thread.</summary>
    public static void Flush()
    {
        string? warning = null;
        lock (Disk)
        {
            List<(string Directory, string? Used, UiLayoutData? Before)> write = [];
            lock (Gate)
            {
                _worker?.Dispose();
                _worker = null;
                foreach (var (d, l) in Left) write.Add((d, l.Used, l.Before));
                Left.Clear();
                if (_dirty && !_readOnly && _directory is { } now) write.Add((now, _used, _before));
                _dirty = false;
            }
            foreach (var (directory, used, before) in write)
                try
                {
                    UiLayoutJson.Replace(Path.Combine(directory, FileName), json =>
                    {
                        json.WriteString("comment", "Kiln: the UI layout used last in this profile, and what was in its place before (HUD page > Undo).");
                        json.WriteNumber("version", Version);
                        if (used is not null) json.WriteString("used", used);
                        if (before is null) return;
                        json.WritePropertyName("before");
                        UiLayoutJson.Write(json, before);
                    });
                }
                catch (Exception e) when (UiLayoutJson.IsFileProblem(e))
                {
                    warning = $"{Path.Combine(directory, FileName)}: {e.Message} (Undo of the UI layout is not saved)";
                    lock (Gate)
                        if (_directory == directory) _dirty = true;
                        else Left.TryAdd(directory, (used, before));
                }
        }
        if (warning is not null) UiEngine.Log(LogLevel.Warn, warning);
    }

    internal static void ResetForTests()
    {
        lock (Disk)
        lock (Gate)
        {
            _worker?.Dispose();
            _worker = null;
            (_directory, _used, _before, _readOnly, _dirty) = (null, null, null, false, false);
            Left.Clear();
        }
    }
}
