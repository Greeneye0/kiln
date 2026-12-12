// SPDX-License-Identifier: MIT
using System.Text.Json;

namespace Kiln;

/// <summary>Panel layouts in the active profile. Keep them separate from ui-placement.json, which older
/// Kiln versions rebuild with just the windows and screens they know about.</summary>
internal static class HudLayouts
{
    private const int Version = 1;
    private sealed class Profile(string directory)
    {
        internal readonly string Directory = directory;
        internal readonly string FilePath = Path.Combine(directory, "hud-layout.json");
        internal readonly Dictionary<HudPanelKey, HudPanelLayout> Entries = [];
        internal bool ReadOnly, Dirty;
        internal Timer? Worker;
    }

    // Only Load and Flush (startup, unload and the worker) take Disk. No file operations under Gate.
    private static readonly object Disk = new(), Gate = new();
    private static Profile? _profile;
    internal static TimeSpan Debounce = TimeSpan.FromSeconds(1);

    internal static bool ValidId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 256) return false;
        for (int i = 0; i < id.Length; i++)
        {
            if (char.IsControl(id[i])) return false;
            if (!char.IsSurrogate(id[i])) continue;
            if (!char.IsSurrogatePair(id, i)) return false;
            i++;
        }
        return true;
    }

    public static void Load()
    {
        lock (Gate)
            if (_profile?.Directory == KilnPaths.Config) return;
        lock (Disk)
        {
            var directory = KilnPaths.Config;
            if (_profile?.Directory == directory) return;
            FlushLocked();
            var next = new Profile(directory);
            ReadFile(next);
            lock (Gate) _profile = next;
        }
    }

    public static HudPanelLayout? Read(HudPanelKey key)
    {
        lock (Gate)
            return _profile is { } p && p.Directory == KilnPaths.Config && p.Entries.TryGetValue(key, out var value) ? value : null;
    }

    /// <summary>Called under the registry lock after checking ownership. Null removes a single override.</summary>
    public static void Write(IReadOnlyDictionary<HudPanelKey, HudPanelLayout?> changes)
    {
        var batch = changes.ToArray();
        foreach (var (key, value) in batch)
            if (!ValidId(key.Mod) || !ValidId(key.Id) || value is { } layout && !HudLayout.Valid(layout))
                throw new ArgumentException("Invalid panel key or HUD layout.", nameof(changes));
        lock (Gate)
        {
            if (_profile is not { } p || p.Directory != KilnPaths.Config) return;
            foreach (var (key, value) in batch)
            {
                if (value is not { } next)
                    p.Dirty |= p.Entries.Remove(key);
                else if (!p.Entries.TryGetValue(key, out var old) || old != next)
                {
                    p.Entries[key] = next;
                    p.Dirty = true;
                }
            }
            if (p.ReadOnly || !p.Dirty || p.Worker is not null) return;
            // Don't keep a mod's execution context alive for the delayed write.
            using (ExecutionContext.SuppressFlow())
                p.Worker = new Timer(static state =>
                {
                    lock (Disk)
                        if (ReferenceEquals(state, _profile)) FlushLocked();
                }, p, Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    public static void Flush()
    {
        lock (Disk) FlushLocked();
    }

    // Serialize the snapshot along with the write. A delayed flush must never replace a later edit's file.
    private static void FlushLocked()
    {
        if (_profile is not { } p) return;
        KeyValuePair<HudPanelKey, HudPanelLayout>[] snapshot;
        lock (Gate)
        {
            p.Worker?.Dispose();
            p.Worker = null;
            if (!p.Dirty || p.ReadOnly) return;
            snapshot = [.. p.Entries];
            p.Dirty = false;
        }
        try
        {
            Replace(p, snapshot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            lock (Gate) p.Dirty = true;
            UiEngine.Log(LogLevel.Warn, $"{p.FilePath}: {e.Message} (will retry saving HUD layouts on the next flush)");
        }
    }

    internal static void ResetForTests()
    {
        lock (Disk)
        lock (Gate)
        {
            _profile?.Worker?.Dispose();
            _profile = null;
            Debounce = TimeSpan.FromSeconds(1);
        }
    }

    private static void ReadFile(Profile p)
    {
        try
        {
            using var file = File.OpenRead(p.FilePath);
            using var doc = JsonDocument.Parse(file);
            var root = doc.RootElement;
            // TryGetProperty alone would accept a duplicate that masks a future version or another set of mods.
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().Count(p => p.NameEquals("version")) != 1 ||
                root.EnumerateObject().Count(p => p.NameEquals("mods")) != 1 ||
                !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var number) || number != Version ||
                !root.TryGetProperty("mods", out var mods) || mods.ValueKind != JsonValueKind.Object)
                throw new JsonException("Unrecognized HUD layout format");
            foreach (var mod in mods.EnumerateObject())
            {
                if (mod.Value.ValueKind != JsonValueKind.Object || Key(mod) is not { } owner) continue;
                foreach (var panel in mod.Value.EnumerateObject())
                {
                    try
                    {
                        if (Key(panel) is { } id && Parse(panel.Value) is { } layout)
                            p.Entries[new(owner, id)] = layout;
                    }
                    catch (InvalidOperationException) { } // An invalid Unicode escape in a panel field.
                }
            }
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            p.ReadOnly = true;
            UiEngine.Log(LogLevel.Warn, $"{p.FilePath}: {e.Message} (HUD layout edits will stay in memory this start)");
        }
    }

    // JsonDocument defers decoding escaped names until the property is read.
    private static string? Key(JsonProperty property)
    {
        try
        {
            var name = property.Name;
            return ValidId(name) ? name : null;
        }
        catch (InvalidOperationException) { return null; }
    }

    private static HudPanelLayout? Parse(JsonElement value)
    {
        float Number(string key) =>
            value.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetSingle(out var f) ? f : float.NaN;
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("anchor", out var a) || a.ValueKind != JsonValueKind.String ||
            a.GetString() is not { } name || !Enum.TryParse<HudAnchor>(name, out var anchor) || anchor.ToString() != name ||
            !value.TryGetProperty("hidden", out var h) || h.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return null;
        var layout = new HudPanelLayout(anchor, Number("offsetX"), Number("offsetY"), Number("scale"), h.GetBoolean());
        return HudLayout.Valid(layout) ? layout : null;
    }

    private static void Replace(Profile profile, KeyValuePair<HudPanelKey, HudPanelLayout>[] entries)
    {
        Directory.CreateDirectory(profile.Directory);
        string temp = profile.FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var json = new Utf8JsonWriter(file, new() { Indented = true }))
            {
                json.WriteStartObject();
                json.WriteNumber("version", Version);
                json.WriteStartObject("mods");
                foreach (var mod in entries.GroupBy(entry => entry.Key.Mod).OrderBy(group => group.Key, StringComparer.Ordinal))
                {
                    json.WriteStartObject(mod.Key);
                    foreach (var (key, layout) in mod.OrderBy(entry => entry.Key.Id, StringComparer.Ordinal))
                    {
                        json.WriteStartObject(key.Id);
                        json.WriteString("anchor", layout.Anchor.ToString());
                        json.WriteNumber("offsetX", layout.OffsetX);
                        json.WriteNumber("offsetY", layout.OffsetY);
                        json.WriteNumber("scale", layout.Scale);
                        json.WriteBoolean("hidden", layout.Hidden);
                        json.WriteEndObject();
                    }
                    json.WriteEndObject();
                }
                json.WriteEndObject();
                json.WriteEndObject();
            }
            File.Move(temp, profile.FilePath, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
