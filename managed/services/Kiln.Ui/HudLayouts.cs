// SPDX-License-Identifier: MIT
using System.Text.Json;

namespace Kiln;

/// <summary>Panel layouts in the active profile. Keep them separate from ui-placement.json, which older
/// Kiln versions rebuild with just the windows and screens they know about.</summary>
internal static class HudLayouts
{
    // Mod configs use <mod id>.json. A mod id cannot start with an underscore.
    internal const string FileName = "_hud-layout.json";
    private const int Version = 1;
    private sealed class Profile(string directory)
    {
        internal readonly string Directory = directory;
        internal readonly string FilePath = Path.Combine(directory, FileName);
        internal Dictionary<HudPanelKey, HudPanelLayout> Entries = [];
        internal readonly Dictionary<HudPanelKey, HudPanelLayout?> Pending = [];
        // the player's bars: the "bars" section (HudBars.cs), saved with the panels in the same file
        internal BarsLayout Bars = BarsLayout.None;
        internal bool BarsPending;
        internal bool ReadOnly, SaveFailed;
        internal Timer? Worker;
    }

    // Only Load and Flush (startup, unload and the worker) take Disk. No file operations under Gate.
    private static readonly object Disk = new(), Gate = new();
    // Only profiles with unsaved edits survive a switch. Accessed under Disk.
    private static readonly Dictionary<string, Profile> Suspended = new(StringComparer.Ordinal);
    private static Profile? _profile;
    internal static TimeSpan Debounce = TimeSpan.FromSeconds(1);
    private static long _revision;

    /// <summary>Changes whenever a saved layout or the active profile changes (the game parts' demand rule polls it).</summary>
    internal static long Revision => Interlocked.Read(ref _revision);

    /// <summary>The active profile's layout file could not be read (or was found unreadable at a save): edits stay in memory this start.</summary>
    internal static bool IsReadOnly
    {
        get
        {
            lock (Gate) return _profile is { } p && p.Directory == KilnPaths.Config && p.ReadOnly;
        }
    }

    /// <summary>Whether the active profile has a saved layout whose key matches.</summary>
    internal static bool Any(Func<HudPanelKey, bool> match)
    {
        lock (Gate)
            return _profile is { } p && p.Directory == KilnPaths.Config && p.Entries.Keys.Any(match);
    }

    internal enum ImportWriteResult
    {
        Written = 0,
        ExistingLayout = 1,
        Aborted = 2,
    }

    /// <summary>Atomically writes imported game parts and player bars into <paramref name="expectedProfile"/> only if that
    /// profile is still active, writable, and has no saved game parts or player bars yet.</summary>
    internal static ImportWriteResult TryWriteImportPartsAndBars(
        string expectedProfile,
        IReadOnlyDictionary<HudPanelKey, HudPanelLayout> parts,
        BarsLayout bars)
    {
        ArgumentNullException.ThrowIfNull(bars);
        var batch = parts.ToArray();
        foreach (var (key, layout) in batch)
            if (!ValidId(key.Mod) || !ValidId(key.Id) || !HudLayout.Valid(layout))
                throw new ArgumentException("Invalid panel key or HUD layout.", nameof(parts));
        if (!BarsOps.IsValid(bars))
            throw new ArgumentException("Invalid player bars layout.", nameof(bars));
        lock (Gate)
        {
            if (_profile is not { } p || p.Directory != expectedProfile || p.Directory != KilnPaths.Config || p.ReadOnly)
                return ImportWriteResult.Aborted;
            if (p.Entries.Keys.Any(HudPanels.IsGameKey) || !p.Bars.IsEmpty)
                return ImportWriteResult.ExistingLayout;
            bool changed = false;
            foreach (var (key, layout) in batch)
            {
                if (!Update(p.Entries, key, layout)) continue;
                p.Pending[key] = layout;
                changed = true;
            }
            if (!bars.IsEmpty && p.Bars != bars)
            {
                p.Bars = bars;
                p.BarsPending = true;
                Interlocked.Increment(ref _revision);
                changed = true;
            }
            if (changed && p.Worker is null) Schedule(p);
            return ImportWriteResult.Written;
        }
    }

    /// <summary>Atomically writes <paramref name="layout"/> for <paramref name="key"/> only if the active profile is
    /// writable (and matches <paramref name="expectedProfile"/> when given) and has no saved override for
    /// <paramref name="key"/> yet.</summary>
    internal static ImportWriteResult TryWritePanelIfAbsent(string? expectedProfile, HudPanelKey key, HudPanelLayout layout)
    {
        if (!ValidId(key.Mod) || !ValidId(key.Id) || !HudLayout.Valid(layout))
            throw new ArgumentException("Invalid panel key or HUD layout.", nameof(layout));
        lock (Gate)
        {
            if (_profile is not { } p || p.Directory != KilnPaths.Config || p.ReadOnly)
                return ImportWriteResult.Aborted;
            if (expectedProfile is not null && p.Directory != expectedProfile)
                return ImportWriteResult.Aborted;
            if (p.Entries.ContainsKey(key))
                return ImportWriteResult.ExistingLayout;
            if (Update(p.Entries, key, layout))
            {
                p.Pending[key] = layout;
                if (p.Worker is null) Schedule(p);
            }
            return ImportWriteResult.Written;
        }
    }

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
        string? saveWarning, loadWarning = null;
        lock (Disk)
        {
            var directory = KilnPaths.Config;
            if (_profile?.Directory == directory) return;
            saveWarning = FlushLocked();
            if (!Suspended.Remove(directory, out var next))
            {
                next = new Profile(directory);
                try { ReadFile(next); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
                {
                    next.ReadOnly = true;
                    loadWarning = ReadOnlyWarning(next, e);
                }
            }
            lock (Gate)
            {
                if (_profile is { } previous && (previous.Pending.Count > 0 || previous.BarsPending)) Suspended[previous.Directory] = previous;
                _profile = next;
                Interlocked.Increment(ref _revision);
            }
        }
        // A log listener may itself edit or load a profile. Publish state before calling out.
        Warn(saveWarning);
        Warn(loadWarning);
    }

    public static HudPanelLayout? Read(HudPanelKey key)
    {
        lock (Gate)
            return _profile is { } p && p.Directory == KilnPaths.Config && p.Entries.TryGetValue(key, out var value) ? value : null;
    }

    /// <summary>Called under the registry lock after checking ownership. Null removes a single override.</summary>
    public static void Write(IReadOnlyDictionary<HudPanelKey, HudPanelLayout?> changes)
    {
        Profile? target;
        lock (Gate) target = _profile;
        var batch = changes.ToArray();
        foreach (var (key, value) in batch)
            if (!ValidId(key.Mod) || !ValidId(key.Id) || value is { } layout && !HudLayout.Valid(layout))
                throw new ArgumentException("Invalid panel key or HUD layout.", nameof(changes));
        lock (Gate)
        {
            if (_profile is not { } p || p != target || p.Directory != KilnPaths.Config) return;
            bool changed = false;
            foreach (var (key, value) in batch)
            {
                if (!Update(p.Entries, key, value)) continue;
                p.Pending[key] = value;
                changed = true;
            }
            if (p.ReadOnly || !changed || p.Worker is not null) return;
            Schedule(p);
        }
    }

    /// <summary>Every saved layout of the active profile and its player bars, as they are now (Ui.Layouts saves them).</summary>
    internal static (Dictionary<HudPanelKey, HudPanelLayout> Panels, BarsLayout Bars) All()
    {
        lock (Gate)
            return _profile is { } p && p.Directory == KilnPaths.Config ? (new(p.Entries), p.Bars) : ([], BarsLayout.None);
    }

    /// <summary>Puts a layout's pieces in place all at once (null: that piece's saved layout goes) and, with
    /// <paramref name="bars"/>, the player's bars as it makes them from the ones there. Answers what was there before for the
    /// same keys; null when no profile is loaded. Called under the registry lock (<see cref="HudPanels.UseLayout"/>).</summary>
    internal static (Dictionary<HudPanelKey, HudPanelLayout?> Panels, BarsLayout Bars)? Exchange(
        IReadOnlyDictionary<HudPanelKey, HudPanelLayout?> changes, Func<BarsLayout, BarsLayout>? bars)
    {
        foreach (var (key, value) in changes)
            if (!ValidId(key.Mod) || !ValidId(key.Id) || value is { } layout && !HudLayout.Valid(layout))
                throw new ArgumentException("Invalid panel key or HUD layout.", nameof(changes));
        lock (Gate)
        {
            if (_profile is not { } p || p.Directory != KilnPaths.Config) return null;
            var before = new Dictionary<HudPanelKey, HudPanelLayout?>(changes.Count);
            var barsBefore = p.Bars;
            bool changed = false;
            foreach (var (key, value) in changes)
            {
                before[key] = p.Entries.TryGetValue(key, out var was) ? was : null;
                if (!Update(p.Entries, key, value)) continue;
                p.Pending[key] = value;
                changed = true;
            }
            if (bars?.Invoke(p.Bars) is { } next && next != p.Bars && BarsOps.IsValid(next))
            {
                p.Bars = next;
                p.BarsPending = true;
                Interlocked.Increment(ref _revision);
                changed = true;
            }
            if (changed && !p.ReadOnly && p.Worker is null) Schedule(p);
            return (before, barsBefore);
        }
    }

    // Called under Gate. Don't keep a mod's execution context alive for the delayed write.
    private static void Schedule(Profile p)
    {
        using (ExecutionContext.SuppressFlow())
            p.Worker = new Timer(static state =>
            {
                string? warning;
                lock (Disk) warning = ReferenceEquals(state, _profile) ? FlushLocked() : null;
                Warn(warning);
            }, p, Debounce, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The player's bars of the active profile (<see cref="BarsLayout.None"/> when it has none).</summary>
    public static BarsLayout ReadBars()
    {
        lock (Gate)
            return _profile is { } p && p.Directory == KilnPaths.Config ? p.Bars : BarsLayout.None;
    }

    /// <summary>Saves the player's bars in the active profile (the file's "bars" section; none when empty), the way the panels are saved:
    /// at once in memory, on disk after the debounce or at the next flush.</summary>
    public static void WriteBars(BarsLayout bars)
    {
        ArgumentNullException.ThrowIfNull(bars);
        if (!BarsOps.IsValid(bars)) throw new ArgumentException("Invalid player bars layout.", nameof(bars));
        lock (Gate)
        {
            if (_profile is not { } p || p.Directory != KilnPaths.Config || p.Bars == bars) return;
            p.Bars = bars;
            p.BarsPending = true;
            Interlocked.Increment(ref _revision);
            if (p.ReadOnly || p.Worker is not null) return;
            Schedule(p);
        }
    }

    private static bool Update(Dictionary<HudPanelKey, HudPanelLayout> entries, HudPanelKey key, HudPanelLayout? value)
    {
        if (value is not { } next)
        {
            var removed = entries.Remove(key);
            if (removed) Interlocked.Increment(ref _revision);
            return removed;
        }
        if (entries.TryGetValue(key, out var old) && old == next) return false;
        entries[key] = next;
        Interlocked.Increment(ref _revision);
        return true;
    }

    private static string ReadOnlyWarning(Profile p, Exception e) =>
        $"{p.FilePath}: {e.Message} (HUD layout edits will stay in memory this start)";

    private static void Warn(string? warning)
    {
        if (warning != null) UiEngine.Log(LogLevel.Warn, warning);
    }

    public static void Flush()
    {
        string? warning;
        lock (Disk) warning = FlushLocked();
        Warn(warning);
    }

    // Serialize the snapshot along with the write. A delayed flush must never replace a later edit's file.
    private static string? FlushLocked()
    {
        if (_profile is not { } p) return null;
        Dictionary<HudPanelKey, HudPanelLayout?> snapshot;
        BarsLayout? bars;
        lock (Gate)
        {
            p.Worker?.Dispose();
            p.Worker = null;
            if (p.ReadOnly || (p.Pending.Count == 0 && !p.BarsPending)) return null;
            snapshot = new(p.Pending);
            bars = p.BarsPending ? p.Bars : null;
        }
        try
        {
            // Another writer may have replaced the file since startup. Apply only our edits (including
            // resets) to the current version, and leave an unreadable or newer file untouched.
            var current = new Profile(p.Directory);
            bool exists = ReadFile(current);
            foreach (var (key, value) in snapshot) Update(current.Entries, key, value);
            if (bars is not null) current.Bars = bars;
            Replace(current, exists);
            lock (Gate)
            {
                // Edits made during I/O still win and already have their own worker.
                foreach (var (key, value) in snapshot)
                    if (p.Pending[key] == value) p.Pending.Remove(key);
                foreach (var (key, value) in p.Pending) Update(current.Entries, key, value);
                p.Entries = current.Entries;
                if (bars is not null && p.Bars == bars) p.BarsPending = false;
                if (!p.BarsPending) p.Bars = current.Bars;
            }
            p.SaveFailed = false;
            return null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            lock (Gate) p.ReadOnly = true;
            return ReadOnlyWarning(p, e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (p.SaveFailed) return null;
            p.SaveFailed = true;
            return $"{p.FilePath}: {e.Message} (will retry saving HUD layouts on the next flush)";
        }
    }

    internal static void ResetForTests()
    {
        lock (Disk)
        lock (Gate)
        {
            _profile?.Worker?.Dispose();
            _profile = null;
            Interlocked.Increment(ref _revision);
            Suspended.Clear();
            Debounce = TimeSpan.FromSeconds(1);
        }
    }

    private static bool ReadFile(Profile p)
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
            // "bars" is Kiln's own section; one that is missing or unreadable is no bars (a bad value never costs the file)
            if (root.TryGetProperty(BarsJson.Section, out var bars)) p.Bars = BarsJson.Read(bars);
            return true;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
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

    internal static HudPanelLayout? Parse(JsonElement value)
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

    private static void Replace(Profile profile, bool overwrite)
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
                foreach (var mod in profile.Entries.GroupBy(entry => entry.Key.Mod).OrderBy(group => group.Key, StringComparer.Ordinal))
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
                BarsJson.Write(json, profile.Bars);
                json.WriteEndObject();
            }
            File.Move(temp, profile.FilePath, overwrite);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
