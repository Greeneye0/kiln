// SPDX-License-Identifier: MIT
// The player's look of Kiln's UI (0.2.0-dev.29.16, docs/kiln/ui.md "Looks and themes"): kiln.json's "ui" section (look,
// theme, background, opacity, scale), read at start and again when the file changes (checked every 2 seconds), changed on
// Kiln's menu (Mods > Kiln settings > Look; shown at once, written back to kiln.json half a second after the last change with
// a value edit that keeps the file's comments), and handed to kiln.ui (set_look). KilnLook gives Kiln's own pages the
// palette of the look in use.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

#pragma warning disable KILNX033 // the game-look settings go to the redesign's experimental surface (UiGameLook, UiWidgets)

namespace Kiln;

/// <summary>kiln.json's <c>ui</c> section, clamped. <paramref name="Language"/>: the language of Kiln's own texts, "auto" (the
/// game's) or a tag (UiLanguage, KilnText). Since 0.2.0-dev.32.2 (Settings > Kiln, the game-look UI): <paramref name="TextScale"/>
/// (<c>text_scale</c>: 0.8, 1, 1.2 or 1.4, every type size), <paramref name="Sounds"/> (<c>sounds</c>: the game's menu sounds in
/// Kiln's UI), <paramref name="ReducedMotion"/> (<c>reduced_motion</c>: changes show at once) and <paramref name="Glyphs"/>
/// (<c>glyphs</c>: the controller glyphs hints draw, auto, xbox, playstation or switch), handed to kiln.ui.theme and
/// kiln.ui.widgets. <paramref name="KilnMenusAndNotices"/> (<c>kilnMenusAndNotices</c>): Kiln shows itself in the game's menus and
/// notices (the player's setting "Show Kiln in the game's menus and notices"; off makes Kiln quiet: its "Mods" entry, its line in
/// the main menu's footer and its What's new window go, whatever a mod sets: Ui.Menus.SetPlayerEntryVisible, KilnQuiet; what the
/// player has to act on still shows). Since 0.2.0-dev.32.37 (kiln#251): <paramref name="Rumble"/> (<c>rumble</c>: the player's
/// "Controller rumble", the game's vibration sounds turned into controller rumble by Kiln.Audio; off by default, as in the game
/// on PC) and <paramref name="RumbleStrength"/> (<c>rumble_strength</c>: 0 to 2, 1 as the game's sounds ask), handed to
/// kiln.ui.input (set_game_rumble). <paramref name="RumbleQuietMs"/> is the silence a sound container needs before
/// Kiln.Audio will start another pulse. <paramref name="EquipmentManager"/> (<c>equipment_manager</c>, off by default): mods'
/// equipment slots on a screen of their own instead of the panel on the Character page (kiln#408).</summary>
internal sealed record LookSettings(string Look, string Theme, float Background, float Opacity, float Scale, string Language = KilnText.Auto,
    float TextScale = 1f, bool Sounds = true, bool ReducedMotion = false, string Glyphs = "auto", bool KilnMenusAndNotices = true,
    bool Rumble = false, float RumbleStrength = 1f, int RumbleQuietMs = 300, bool EquipmentManager = false, bool Subsurface = true)
{
    public static readonly LookSettings Default = new("game", "", 0.55f, 1f, 1f);
    public static readonly string[] Looks = ["game", "translucent", "kiln", "theme"];

    /// <summary>The text scale's steps (DESIGN.md "Canvas and backdrop").</summary>
    public static readonly float[] TextScales = [0.8f, 1f, 1.2f, 1.4f];

    /// <summary>The controller glyph settings, in <see cref="UiGlyphFamily"/>'s order.</summary>
    public static readonly string[] GlyphFamilies = ["auto", "xbox", "playstation", "switch"];

    /// <summary>The rumble strength's steps on Settings > Kiln (a value from kiln.json between them is kept as written).</summary>
    public static readonly float[] RumbleStrengths = [0.25f, 0.5f, 0.75f, 1f, 1.5f, 2f];
    public static readonly int[] RumbleQuietSteps = [50, 100, 150, 200, 300, 500, 1000];

    /// <summary>The rumble strength step nearest to <paramref name="v"/> (what the picker shows as chosen).</summary>
    public static float RumbleStepOf(float v)
    {
        var best = 1f;
        foreach (var t in RumbleStrengths)
            if (Math.Abs(t - v) < Math.Abs(best - v)) best = t;
        return best;
    }

    /// <summary>The nearest text-scale step (1 for a value that is not a number).</summary>
    public static float TextScaleOf(float v)
    {
        if (!float.IsFinite(v)) return 1f;
        var best = 1f;
        foreach (var t in TextScales)
            if (Math.Abs(t - v) < Math.Abs(best - v)) best = t;
        return best;
    }

    /// <summary>The glyph setting as kiln.ui.widgets takes it.</summary>
    public UiGlyphFamily GlyphFamily => (UiGlyphFamily)Math.Max(0, Array.IndexOf(GlyphFamilies, Glyphs));

    public LookSettings Clamped() => this with
    {
        Look = Looks.Contains(Look) ? Look : "game",
        Theme = Theme ?? "",
        Background = Clamp(Background, 0.1f, 1f, 0.55f),
        Opacity = Clamp(Opacity, 0.3f, 1f, 1f),
        Scale = Clamp(Scale, 0.75f, 1.5f, 1f),
        Language = LanguageOf(Language),
        TextScale = TextScaleOf(TextScale),
        Glyphs = GlyphFamilies.Contains((Glyphs ?? "").Trim().ToLowerInvariant()) ? Glyphs!.Trim().ToLowerInvariant() : "auto",
        RumbleStrength = Clamp(RumbleStrength, 0f, 2f, 1f),
        RumbleQuietMs = Math.Max(RumbleQuietSteps[0], RumbleQuietMs),
    };

    /// <summary>These settings with what the player changed from <paramref name="before"/> to <paramref name="now"/>.</summary>
    public LookSettings WithChanges(LookSettings before, LookSettings now) => new(
        Pick(Look, before.Look, now.Look), Pick(Theme, before.Theme, now.Theme), Pick(Background, before.Background, now.Background),
        Pick(Opacity, before.Opacity, now.Opacity), Pick(Scale, before.Scale, now.Scale), Pick(Language, before.Language, now.Language),
        Pick(TextScale, before.TextScale, now.TextScale), Pick(Sounds, before.Sounds, now.Sounds),
        Pick(ReducedMotion, before.ReducedMotion, now.ReducedMotion), Pick(Glyphs, before.Glyphs, now.Glyphs),
        Pick(KilnMenusAndNotices, before.KilnMenusAndNotices, now.KilnMenusAndNotices), Pick(Rumble, before.Rumble, now.Rumble),
        Pick(RumbleStrength, before.RumbleStrength, now.RumbleStrength), Pick(RumbleQuietMs, before.RumbleQuietMs, now.RumbleQuietMs),
        Pick(EquipmentManager, before.EquipmentManager, now.EquipmentManager), Pick(Subsurface, before.Subsurface, now.Subsurface));

    private static T Pick<T>(T file, T before, T now) => EqualityComparer<T>.Default.Equals(before, now) ? file : now;

    /// <summary>"auto" for null, blank or any spelling of auto; else the tag as written canonically ("zh-CN").</summary>
    public static string LanguageOf(string? language) =>
        string.IsNullOrWhiteSpace(language) || string.Equals(language.Trim(), KilnText.Auto, StringComparison.OrdinalIgnoreCase)
            ? KilnText.Auto
            : KilnText.Canonical(language);

    private static float Clamp(float v, float lo, float hi, float fallback) => float.IsFinite(v) ? Math.Clamp(v, lo, hi) : fallback;

    public UiLook Kind => Look switch { "translucent" => UiLook.Translucent, "kiln" => UiLook.Kiln, "theme" => UiLook.Theme, _ => UiLook.Game };

    public UiPlayerLook ToPublic() => new(Kind, Kind == UiLook.Theme && Theme.Length > 0 ? UiThemes.IdNow(Theme) : null, Background, Opacity, Scale);
}

internal static unsafe class PlayerLook
{
    /// <summary>Held while kiln.json is read or written in this process: by the look and by Kiln's graphics settings
    /// (GraphicsTools), which write their sections of the same file (each reads the file, changes its section, writes it
    /// back: two at once would lose one's change).</summary>
    internal static readonly object FileLock = new();
    // The menu only schedules a save. It must not wait for a worker reading or flushing kiln.json.
    private static readonly object SaveTimerLock = new();
    private static volatile LookSettings _current = LookSettings.Default;
    private static int _started;
    private static Timer? _watch, _save;
    private static DateTime _stamp;
    private static volatile bool _savePending;
    private static int _edit;
    private static LookSettings _lastRead = LookSettings.Default;
    private static bool _saveWarned;
    // kiln.json could not be read (held by a virus scan or a sync, half saved by a hand edit): the settings that stand in for
    // the file's until it can be. The player's changes meanwhile are laid over the file's own settings then; writing them all
    // would put the stand-ins (the defaults, when the session's first read failed) over every ui key of the file. Under FileLock.
    private static LookSettings? _standIn;
    private static readonly DateTime ReadAgain = DateTime.MaxValue;  // a stamp no file has: the next poll reads it again

    /// <summary>The setting in use.</summary>
    internal static LookSettings Current => _current;

    /// <summary>Tests: kiln.json somewhere else.</summary>
    internal static string? PathOverride;

    // The graphics page shows changes to the saved preference. Only native startup applies it.
    internal static bool SubsurfaceAtStart { get; private set; } = true;
    internal static bool? SubsurfaceOverride => Environment.GetEnvironmentVariable("KILN_SUBSURFACE") switch
    {
        "1" => true, "0" => false, _ => null,
    };

    internal static string KilnJson => PathOverride ?? Path.Combine(KilnPaths.Root, "kiln.json");

    /// <summary>This kiln.ui takes the player's look (its looks tail).</summary>
    internal static bool Available
    {
        get
        {
            var t = UiNative.Looks;
            return t != null && t->SetLook != null;
        }
    }

    /// <summary>Reads kiln.json, hands the look to kiln.ui and watches the file (once; a game client with the looks tail).</summary>
    internal static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;  // also without the looks tail: the language is read here
        Reload();
        SubsurfaceAtStart = SubsurfaceOverride ?? Current.Subsurface;
        _watch = new Timer(_ => Poll(), null, 2000, 2000);
    }

    internal static void Poll()
    {
        try
        {
            if (_savePending) return;
            var stamp = Stamp();
            if (stamp == _stamp) return;
            if (Reload()) SaveNow();
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Debug, "look: " + e.Message);
        }
    }

    private static DateTime Stamp()
    {
        try { return File.Exists(KilnJson) ? File.GetLastWriteTimeUtc(KilnJson) : default; }
        catch (IOException) { return default; }
        catch (UnauthorizedAccessException) { return default; }
    }

    // True when the player changed the look while the file could not be read: those changes are to be saved now.
    private static bool Reload()
    {
        LookSettings s, was;
        ItemIconLimits icons;
        var changes = false;
        lock (FileLock)
        {
            lock (SaveTimerLock)
            {
                if (_savePending && _standIn is null) return false;
                was = _current;
            }
            _stamp = Stamp();
            List<string> notes = [];
            s = Read(KilnJson, notes.Add, was, out var read, retrying: _standIn is not null);
            if (read || _standIn is null)  // a file that stays unreadable is told once, not at every poll
                foreach (var w in notes) UiEngine.Log(LogLevel.Warn, "kiln.json: " + w);
            if (!read)
            {
                _standIn ??= was;
                _stamp = ReadAgain;
                return false;
            }
            _lastRead = s;
            // A menu edit made during the read belongs on top of the file too.
            lock (SaveTimerLock)
            {
                var before = _standIn ?? was;
                was = _current;
                if (before != was) s = s.WithChanges(before, was);
                _current = s;
                _standIn = null;
                changes = s != _lastRead;
            }
            icons = ItemIconLimits.Read(KilnJson, w => UiEngine.Log(LogLevel.Warn, "kiln.json: " + w));
        }
        // the item icon cache's limits (GitHub issue #138): kiln.json "ui": {"item_icons": {...}}
        if (icons.MaxIcons != ItemIcons.MaxEntries || icons.MaxBytes != ItemIcons.MaxBytes)
        {
            ItemIcons.Configure(icons);
            UiEngine.Log(LogLevel.Info, $"item icons: at most {icons.MaxIcons} icons, {icons.MaxMib} MiB (kiln.json)");
        }
        if (s == was) return changes;
        UiEngine.Log(LogLevel.Info, $"look: {Describe(s)} (kiln.json)");
        Apply();
        UiLanguage.Apply(s.Language);
        return changes;
    }

    internal static string Describe(LookSettings s) =>
        $"{s.Look}{(s.Kind == UiLook.Theme ? " " + s.Theme : "")}{(s.Kind == UiLook.Translucent ? $", background {s.Background:0.##}" : "")}, " +
        $"opacity {s.Opacity:0.##}, scale {s.Scale:0.##}";

    /// <summary>kiln.json's <c>ui</c> section (the defaults for what it lacks; values clamped). <paramref name="warn"/> hears
    /// about a file it cannot read and an unknown look.</summary>
    internal static LookSettings Read(string path, Action<string>? warn = null, LookSettings? keep = null) => Read(path, warn, keep, out _);

    /// <param name="read">False: the file is there and could not be read, or is not valid JSON.</param>
    private static LookSettings Read(string path, Action<string>? warn, LookSettings? keep, out bool read, bool retrying = false)
    {
        read = true;
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        // A new installation has no file. During a retry the file may just be between two names.
        catch (Exception e) when (!retrying && e is (FileNotFoundException or DirectoryNotFoundException))
        {
            return LookSettings.Default;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // held by another program for a moment (a virus scan, a sync): the look in use stays, as Kiln's graphics
            // settings do; the defaults would be written over the file's ui keys by the player's next look change
            warn?.Invoke($"not readable ({e.Message}): {(keep is null ? "the default look" : "the look stays as it is")}");
            read = false;
            return keep ?? LookSettings.Default;
        }
        return Parse(text, warn, keep, out read);
    }

    /// <param name="whenInvalid">What text that is not valid JSON gives (a half-saved or mistyped file); else the defaults.</param>
    internal static LookSettings Parse(string text, Action<string>? warn = null, LookSettings? whenInvalid = null) => Parse(text, warn, whenInvalid, out _);

    private static LookSettings Parse(string text, Action<string>? warn, LookSettings? whenInvalid, out bool valid)
    {
        valid = true;
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("ui", out var ui) || ui.ValueKind != JsonValueKind.Object)
                return LookSettings.Default;
            var d = LookSettings.Default;
            string Str(string key, string def) => ui.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? def : def;
            float Num(string key, float def) => ui.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var x) ? (float)x : def;
            int Int(string key, int def) => ui.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : def;
            bool Bool(string key, bool def) => ui.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : def;
            var look = Str("look", d.Look).Trim().ToLowerInvariant();
            if (!LookSettings.Looks.Contains(look))
            {
                warn?.Invoke($"ui.look \"{look}\" is not game, translucent, kiln or theme: the game's look");
                look = "game";
            }
            return new LookSettings(look, Str("theme", "").Trim(), Num("background", d.Background), Num("opacity", d.Opacity), Num("scale", d.Scale),
                Str("language", KilnText.Auto), Num("text_scale", d.TextScale), Bool("sounds", d.Sounds), Bool("reduced_motion", d.ReducedMotion),
                Str("glyphs", d.Glyphs), Bool("kilnMenusAndNotices", d.KilnMenusAndNotices), Bool("rumble", d.Rumble),
                Num("rumble_strength", d.RumbleStrength), Int("rumble_quiet_ms", d.RumbleQuietMs), Bool("equipment_manager", d.EquipmentManager), Bool("subsurface", d.Subsurface)).Clamped();
        }
        catch (JsonException e)
        {
            warn?.Invoke($"not valid JSON ({e.Message}): {(whenInvalid is null ? "the default look" : "the look stays as it is")}");
            valid = false;
            return whenInvalid ?? LookSettings.Default;
        }
    }

    /// <summary>Hands the setting to kiln.ui. A theme that is not offered (its mod is not loaded, or not yet) is the game's look
    /// until it is. Any thread.</summary>
    internal static void Apply()
    {
        // the player's "Show Kiln in the game's menus and notices" (KilnQuiet): the Mods entry here, the footer line (re-sent when
        // the flag changed), and What's new asks KilnQuiet itself when it opens; nothing is sent while unchanged
        Ui.Menus.SetPlayerEntryVisible(_current.KilnMenusAndNotices);
        MainMenuFooter.Push();
        ApplyGameLook(_current);
        var t = UiNative.Looks;
        if (t == null || t->SetLook == null) return;
        var s = _current;
        UiNative.Look l = default;
        l.Size = (uint)sizeof(UiNative.Look);
        l.Kind = (uint)s.Kind;
        if (s.Kind == UiLook.Theme)
        {
            var theme = UiThemes.Find(s.Theme);
            if (theme is { OfferedToPlayer: true }) l.Theme = theme.Handle;
            else l.Kind = (uint)UiLook.Game;
        }
        l.Background = s.Background;
        l.Opacity = s.Opacity;
        l.Scale = s.Scale;
        t->SetLook(&l);
    }

    /// <summary>The game-look settings (0.2.0-dev.32.2) to kiln.ui.theme (text scale, sounds, reduced motion) and kiln.ui.widgets
    /// (the controller glyphs), and the player's "Controller rumble" (0.2.0-dev.32.37) to kiln.ui.input; nothing where they are
    /// not here. Any thread.</summary>
    private static void ApplyGameLook(LookSettings s)
    {
        UiGameLook.SetPlayer(s.TextScale, s.Sounds, s.ReducedMotion);
        // kiln.ui.widgets starts at Automatic: told only when the setting differs from what it has (again if it could not be told)
        var g = s.GlyphFamily;
        if (g != _glyphsTold && UiWidgets.SetGlyphs(g)) _glyphsTold = g;
        ApplyRumble(s);
        if (Interlocked.Exchange(ref _equipmentManager, s.EquipmentManager ? 1 : 0) == (s.EquipmentManager ? 1 : 0)) return;
        try { EquipmentManagerChanged?.Invoke(); }
        catch (Exception e) { UiEngine.Log(LogLevel.Warn, "Equipment Manager setting: " + e.Message); }
    }

    private static UiGlyphFamily _glyphsTold = UiGlyphFamily.Auto;
    private static int _equipmentManager;

    /// <summary>The player switched the Equipment Manager on or off (<see cref="LookSettings.EquipmentManager"/>): Kiln.Map's
    /// MenuRoutes starts or stops it. Raised on the thread that applied the setting.</summary>
    internal static event Action? EquipmentManagerChanged;

    /// <summary>The player's "Controller rumble" to kiln.ui.input (set_game_rumble; it starts off), told when it differs from
    /// what kiln.ui.input was last told; then <see cref="RumbleChanged"/> (Kiln.Audio's mapping of the game's vibration sounds
    /// follows it).</summary>
    private static void ApplyRumble(LookSettings s)
    {
        var now = (s.Rumble, s.RumbleStrength);
        bool raise;
        lock (RumbleLock)
        {
            // again on a later apply when it could not be told (kiln.ui.input published late)
            if (_rumbleTold != now && UiNative.InputHasRumble && UiNative.Input->SetGameRumble(s.Rumble ? 1u : 0u, s.RumbleStrength) == UiNative.Ok)
                _rumbleTold = now;
            raise = _rumbleRaised != now;
            _rumbleRaised = now;
        }
        if (!raise) return;
        try { RumbleChanged?.Invoke(s.Rumble, s.RumbleStrength); }
        catch (Exception e) { UiEngine.Log(LogLevel.Warn, "rumble setting: " + e.Message); }
    }

    private static readonly object RumbleLock = new();
    private static (bool On, float Strength)? _rumbleTold, _rumbleRaised;

    /// <summary>The player's "Controller rumble" changed (on, strength): Kiln.Audio's GameRumble follows it. Raised on the thread
    /// that applied the setting.</summary>
    internal static event Action<bool, float>? RumbleChanged;

    /// <summary>Tests and the preview: this setting in use at once (kiln.ui is told), not saved.</summary>
    internal static void Use(LookSettings s)
    {
        _current = s.Clamped();
        Apply();
        UiLanguage.Apply(_current.Language);
    }

    /// <summary>A theme came or went: the player's may be among them.</summary>
    internal static void ThemesChanged()
    {
        if (_current.Kind == UiLook.Theme) Apply();
    }

    /// <summary>The player changed the look on Kiln's menu: shown at once, saved to kiln.json half a second after the last
    /// change (a worker).</summary>
    internal static void Change(LookSettings s)
    {
        s = s.Clamped();
        lock (SaveTimerLock)
        {
            if (s == _current) return;
            _current = s;
            _savePending = true;
            _edit++;
            _save ??= new Timer(_ => SaveNow(), null, Timeout.Infinite, Timeout.Infinite);
            _save.Change(500, Timeout.Infinite);
        }
        Apply();
        UiLanguage.Apply(_current.Language);
    }

    /// <summary>Writes a change that still waits for its half second now: a mod's unload (UiEngine.Retire), which the game's quit
    /// is too, so a change made just before quitting is kept (the Settings page applies each change as it is made). Not on the
    /// render thread.</summary>
    internal static void FlushSave()
    {
        // A failed save hands pending edits to the next poll. At quit there may be no next poll.
        if (_savePending || (Volatile.Read(ref _standIn) is { } before && before != _current)) SaveNow();
    }

    private static void SaveNow()
    {
        int edit;
        lock (SaveTimerLock) edit = _edit;
        try
        {
            bool unread;
            lock (FileLock) unread = _standIn is not null;
            if (unread) Reload();  // the file's own settings first, the player's changes over them
            lock (FileLock)
            {
                if (_standIn is not null)
                {
                    if (!_saveWarned) UiEngine.Log(LogLevel.Warn, "look: not saved to kiln.json yet, which cannot be read; saved once it can be");
                    _saveWarned = true;
                    return;
                }
                var s = _current;
                if (Save(KilnJson, s) is { } error)
                {
                    // A reader can let us read the file yet deny the replacement. Retry only the edits.
                    _standIn = _lastRead;
                    _stamp = ReadAgain;
                    if (!_saveWarned) UiEngine.Log(LogLevel.Warn, $"look: not saved to kiln.json: {error}");
                    _saveWarned = true;
                    return;
                }
                _lastRead = s;
                _saveWarned = false;
                UiEngine.Log(LogLevel.Info, $"look: {Describe(s)} saved to kiln.json");
                _stamp = Stamp();
            }
        }
        finally
        {
            lock (SaveTimerLock)
                if (_edit == edit) _savePending = false;
        }
    }

    /// <summary>Writes the setting into kiln.json's <c>ui</c> section (the rest of the file as it was); null, or what went
    /// wrong.</summary>
    internal static string? Save(string path, LookSettings s)
    {
        try
        {
            var text = File.Exists(path) ? File.ReadAllText(path) : "";
            var updated = Splice(text, s);
            if (updated == text) return null;
            var tmp = path + ".kiln-" + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    f.Write(new UTF8Encoding(false).GetBytes(updated));
                    f.Flush(flushToDisk: true);
                }
                File.Move(tmp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SfEditException or JsonException)
        {
            return e.Message;
        }
    }

    private static string Num(float v) => Math.Round(v, 2).ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>The JSON(C) text with the <c>ui</c> section set to <paramref name="s"/>: values spliced in place, missing keys
    /// (or the section) added; comments and layout kept. Throws <see cref="SfEditException"/> for text that is not a JSON
    /// object.</summary>
    internal static string Splice(string text, LookSettings s)
    {
        var values = new (string Key, string Json)[]
        {
            ("look", ShroudForgePackages.Quote(s.Look)), ("theme", ShroudForgePackages.Quote(s.Theme)),
            ("background", Num(s.Background)), ("opacity", Num(s.Opacity)), ("scale", Num(s.Scale)),
            ("language", ShroudForgePackages.Quote(s.Language)),
        };
        // the language is written once it is not auto (or the file has it already): a file that never chose one keeps its
        // other lines as they were
        if (s.Language == KilnText.Auto && !HasKey(text, "language")) values = values[..^1];
        // the game-look settings (0.2.0-dev.32.2) the same way: once one is not its default, or the file has it
        var d = LookSettings.Default;
        var extra = new (string Key, string Json, bool IsDefault)[]
        {
            ("text_scale", Num(s.TextScale), s.TextScale == d.TextScale), ("sounds", s.Sounds ? "true" : "false", s.Sounds == d.Sounds),
            ("equipment_manager", s.EquipmentManager ? "true" : "false", s.EquipmentManager == d.EquipmentManager),
            ("reduced_motion", s.ReducedMotion ? "true" : "false", s.ReducedMotion == d.ReducedMotion),
            ("glyphs", ShroudForgePackages.Quote(s.Glyphs), s.Glyphs == d.Glyphs),
            ("kilnMenusAndNotices", s.KilnMenusAndNotices ? "true" : "false", s.KilnMenusAndNotices == d.KilnMenusAndNotices),
            ("subsurface", s.Subsurface ? "true" : "false", s.Subsurface == d.Subsurface),
            ("rumble", s.Rumble ? "true" : "false", s.Rumble == d.Rumble),
            ("rumble_strength", Num(s.RumbleStrength), s.RumbleStrength == d.RumbleStrength),
            ("rumble_quiet_ms", s.RumbleQuietMs.ToString(System.Globalization.CultureInfo.InvariantCulture), s.RumbleQuietMs == d.RumbleQuietMs),
        };
        values = [.. values, .. extra.Where(x => !x.IsDefault || HasKey(text, x.Key)).Select(x => (x.Key, x.Json))];
        if (text.Trim().Length == 0)
        {
            var nl = "\n";
            return "{" + nl + "  \"ui\": {" + nl + string.Join("," + nl, values.Select(v => "    " + ShroudForgePackages.Quote(v.Key) + ": " + v.Json)) +
                   nl + "  }" + nl + "}" + nl;
        }
        var root = JsonSpans.Parse(text);
        if (root.Kind != '{') throw new SfEditException("kiln.json is not a JSON object");
        var ui = root.Get("ui");
        if (ui is null || ui.Kind != '{')
        {
            var indent = root.Members.Count > 0 ? JsonSpans.LineIndent(text, root.Members[^1].KeyStart) : "";
            var obj = new JsonObject();
            foreach (var (k, json) in values) obj[k] = JsonNode.Parse(json);
            var rendered = ShroudForgePackages.Render(obj, indent, text.Contains("\r\n", StringComparison.Ordinal));
            if (ui is null) return JsonSpans.InsertMember(text, root, "ui", rendered);
            return text[..ui.Start] + rendered + text[ui.End..];
        }
        foreach (var (key, json) in values)
        {
            root = JsonSpans.Parse(text);
            ui = root.Get("ui")!;
            var v = ui.Get(key);
            if (v is null) text = JsonSpans.InsertMember(text, ui, key, json);
            else if (text[v.Start..v.End] != json) text = text[..v.Start] + json + text[v.End..];
        }
        return text;
    }

    private static bool HasKey(string text, string key)
    {
        try
        {
            if (text.Trim().Length == 0) return false;
            var root = JsonSpans.Parse(text);
            return root.Kind == '{' && root.Get("ui") is { Kind: '{' } ui && ui.Get(key) is not null;
        }
        catch (SfEditException)
        {
            return false;
        }
    }

    internal static void ResetForTests()
    {
        _current = LookSettings.Default;
        SubsurfaceAtStart = true;
        _glyphsTold = UiGlyphFamily.Auto;
        lock (RumbleLock) _rumbleTold = _rumbleRaised = null;
        _started = 0;
        _watch?.Dispose();
        _watch = null;
        _save?.Dispose();
        _save = null;
        _savePending = false;
        _edit = 0;
        _lastRead = LookSettings.Default;
        _saveWarned = false;
        _standIn = null;
        _stamp = default;
        PathOverride = null;
    }
}

/// <summary>The palette of the look in use, for Kiln's own pages (<see cref="GameColors"/>) and <see cref="UiDraw.Palette"/>.</summary>
internal static unsafe class KilnLook
{
    private static UiPalette _player = UiPalette.Neutral;
    private static bool _gameColors, _gameFont;
    private static (byte State, byte Language)? _glyphs;

    /// <summary>The player's palette as of this frame's start.</summary>
    internal static UiPalette Player => Override ?? _player;

    /// <summary>The game's colours (else the stand-in) and font were read from the game, as of this frame's start.</summary>
    internal static bool GameColorsRead => _gameColors;
    internal static bool GameFontRead => _gameFont;

    /// <summary>kiln.ui's glyphs of a Chinese, Japanese, Korean or Cyrillic language as of this frame's start (UiNative.Glyphs*, the
    /// keen::LanguageId); null when this kiln.ui does not say.</summary>
    internal static (byte State, byte Language)? Glyphs => _glyphs;

    /// <summary>Tests: kiln.ui's glyph state as if read at a frame's start (null: a kiln.ui that does not say).</summary>
    internal static void GlyphsForTests((byte State, byte Language)? glyphs) => _glyphs = glyphs;

    /// <summary>Tests and the preview: a palette in place of kiln.ui's.</summary>
    internal static UiPalette? Override;

    /// <summary>The start of an overlay frame (render thread, before any look is pushed): the player's palette.</summary>
    internal static void BeginFrame()
    {
        if (Info() is { } i)
        {
            _player = i.Palette;
            _gameColors = i.GameColors;
            _gameFont = i.GameFont;
            _glyphs = (i.Glyphs, i.GlyphLanguage);
        }
    }

    /// <summary>Inside a frame: the palette of the look pushed now (the player's when none is).</summary>
    internal static UiPalette PaletteHere() => Override ?? Info()?.Palette ?? _player;

    private static (UiPalette Palette, bool GameColors, bool GameFont, byte Glyphs, byte GlyphLanguage)? Info()
    {
        var t = UiNative.Looks;
        if (t == null || t->GetLookInfo == null) return null;
        UiNative.LookInfo i = default;
        i.Size = (uint)sizeof(UiNative.LookInfo);
        if (t->GetLookInfo(&i) != UiNative.Ok) return null;
        var n = (int)Math.Min(i.RoleCount, 16);
        return (UiPalette.From(new ReadOnlySpan<uint>(i.Roles, n)), i.GameColors != 0, i.GameFont != 0, i.Glyphs, i.GlyphLanguage);
    }
}

/// <summary>Mods > Kiln settings > Look: the player's look of Kiln's UI.</summary>
internal static class LookPage
{
    private static int _scaleDrag = -1;  // the size slider's value while it is held (applied when let go: the page would move under it)
    private static string _itemsKey = "\0";
    private static byte[] _items = [];
    private static string[] _ids = [];

    /// <summary>The look choices: the three looks, then the themes mods offer (and the player's theme while it is not).</summary>
    internal static (string[] Labels, string[] Ids) Choices(LookSettings cur, IReadOnlyList<UiTheme> offered)
    {
        var labels = new List<string> { KilnText.T("settings.look.game"), KilnText.T("settings.look.translucent"), KilnText.T("settings.look.kiln") };
        var ids = new List<string> { "game", "translucent", "kiln" };
        foreach (var t in offered)
        {
            labels.Add(KilnText.T("settings.look.theme", ("theme", t.DisplayName), ("mod", t.ModName)));
            ids.Add("theme:" + t.Id);
        }
        if (cur.Kind == UiLook.Theme && cur.Theme.Length > 0 && !offered.Any(t => t.Id == UiThemes.IdNow(cur.Theme)))
        {
            labels.Add(KilnText.T("settings.look.theme_missing", ("theme", cur.Theme)));
            ids.Add(IdOf(cur));
        }
        return (labels.ToArray(), ids.ToArray());
    }

    internal static string IdOf(LookSettings s) => s.Kind == UiLook.Theme ? "theme:" + UiThemes.IdNow(s.Theme) : s.Look;

    internal static LookSettings Pick(LookSettings cur, string id) =>
        id.StartsWith("theme:", StringComparison.Ordinal) ? cur with { Look = "theme", Theme = id[6..] } : cur with { Look = id };

    public static void Draw(UiDraw ui, float s, Action<UiDraw, string, float> caption)
    {
        if (!PlayerLook.Available) return;
        var cur = PlayerLook.Current;
        var (labels, ids) = Choices(cur, UiThemes.Offered());
        var key = string.Join("\n", labels);
        if (key != _itemsKey)
        {
            _itemsKey = key;
            _items = UiDraw.ComboItems(labels);
            _ids = ids;
        }
        caption(ui, KilnText.T("settings.look.caption"), s);
        var index = Math.Max(0, Array.IndexOf(_ids, IdOf(cur)));
        ui.NextItemWidth(360 * s);
        if (ui.Combo(KilnText.T("settings.look.look") + "##kiln.look", ref index, _items, _ids.Length) && index < _ids.Length)
            PlayerLook.Change(Pick(cur, _ids[index]));
        cur = PlayerLook.Current;
        if (cur.Kind == UiLook.Translucent)
        {
            var bg = (int)MathF.Round(cur.Background * 100);
            ui.NextItemWidth(360 * s);
            if (ui.Slider(KilnText.T("settings.look.background") + "##kiln.look.bg", ref bg, 10, 100)) PlayerLook.Change(cur with { Background = bg / 100f });
        }
        cur = PlayerLook.Current;
        var op = (int)MathF.Round(cur.Opacity * 100);
        ui.NextItemWidth(360 * s);
        if (ui.Slider(KilnText.T("settings.look.opacity") + "##kiln.look.opacity", ref op, 30, 100)) PlayerLook.Change(cur with { Opacity = op / 100f });
        var size = _scaleDrag >= 0 ? _scaleDrag : (int)MathF.Round(PlayerLook.Current.Scale * 100);
        ui.NextItemWidth(360 * s);
        ui.Slider(KilnText.T("settings.look.size") + "##kiln.look.scale", ref size, 75, 150);
        var it = ui.LastItem;
        if (it.Active) _scaleDrag = size;
        else if (_scaleDrag >= 0 || size != (int)MathF.Round(PlayerLook.Current.Scale * 100))
        {
            PlayerLook.Change(PlayerLook.Current with { Scale = size / 100f });  // let go (or a keyboard / gamepad step)
            _scaleDrag = -1;
        }
        ui.TextWrapped(KilnLook.GameColorsRead ? KilnText.T("settings.look.game_read") : KilnText.T("settings.look.game_not_read"));
        ui.TextDisabled(KilnText.T("settings.look.saved"));
        ui.Space(1, 14 * s);
        LanguagePage.Draw(ui, s, caption);
    }

    internal static void ResetForTests()
    {
        LanguagePage.ResetForTests();
        _scaleDrag = -1;
        _itemsKey = "\0";
        _items = [];
        _ids = [];
    }
}

/// <summary>Mods > Kiln settings > Language (beside Look): the language of Kiln's own texts. "Automatic" follows the game's
/// text language; each language Kiln has texts for is listed in its own name, or by its tag while the overlay cannot draw
/// that name (简体中文 needs the game's Chinese font in the overlay: an English game has none). A change shows at once and is
/// saved with the look (kiln.json <c>ui.language</c>).</summary>
internal static class LanguagePage
{
    private static string _itemsKey = "\0";
    private static byte[] _items = [];
    private static string[] _ids = [];

    /// <summary>The choices: auto (naming the game's language), English, then every locale file, in their own names; the
    /// player's setting too while no file has it.</summary>
    internal static (string[] Labels, string[] Ids) Choices(string setting)
    {
        var labels = new List<string> { KilnText.T("settings.language.auto", ("language", Name(KilnText.Setting == KilnText.Auto ? KilnText.Language : GameLanguage.Current))) };
        var ids = new List<string> { KilnText.Auto };
        foreach (var tag in KilnText.Languages())
        {
            labels.Add(Name(tag));
            ids.Add(KilnText.Canonical(tag));
        }
        if (setting != KilnText.Auto && !ids.Contains(setting, StringComparer.OrdinalIgnoreCase))
        {
            labels.Add(KilnText.T("settings.language.missing", ("language", setting)));
            ids.Add(setting);
        }
        return (labels.ToArray(), ids.ToArray());
    }

    /// <summary>A language's name as the overlay can draw it now: its own name ("简体中文") when the overlay has that
    /// language's glyphs (or the language needs none), else its tag ("zh-CN"), which is never boxes.</summary>
    internal static string Name(string language) =>
        UiLanguage.GlyphsReady(language, KilnLook.Glyphs) ? KilnText.NameOf(language) : KilnText.Canonical(language);

    public static void Draw(UiDraw ui, float s, Action<UiDraw, string, float> caption)
    {
        var cur = PlayerLook.Current;
        var (labels, ids) = Choices(cur.Language);
        var key = string.Join("\n", labels);
        if (key != _itemsKey)
        {
            _itemsKey = key;
            _items = UiDraw.ComboItems(labels);
            _ids = ids;
        }
        caption(ui, KilnText.T("settings.language.caption"), s);
        var index = Math.Max(0, Array.FindIndex(_ids, i => string.Equals(i, cur.Language, StringComparison.OrdinalIgnoreCase)));
        ui.NextItemWidth(360 * s);
        if (ui.Combo(KilnText.T("settings.language.language") + "##kiln.language", ref index, _items, _ids.Length) && index < _ids.Length)
            PlayerLook.Change(PlayerLook.Current with { Language = _ids[index] });
        ui.TextDisabled(KilnText.T("settings.language.saved"));
        ui.Space(1, 14 * s);
    }

    internal static void ResetForTests()
    {
        _itemsKey = "\0";
        _items = [];
        _ids = [];
    }
}
