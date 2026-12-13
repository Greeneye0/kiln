// SPDX-License-Identifier: MIT
// Mods that did not start, said once per game start in the game itself (HadToRegister, 2026-12-01: two Greeneye mods
// needed an update for the game build and a Kiln mod threw in OnLoad, and only kiln.log said so). When the game first
// reaches its main menu, Kiln's mod list (ModCatalog: Kiln mods, native mods, plugins, chain lines and every engine's mods)
// is read once on a worker; when any need attention (the Mods page's "Needs attention": failed, or listed and missing),
// one toast says how many, names at most three (then "and N more": 32.11, the player asked) and where to look. The
// launcher's Play page names each one with its reason (launch_state.failed); the launcher shows no desktop notification
// for it while the game runs (32.11, notice-dup: the same news twice, bottom right with the system's sound). The toast stays
// until the player clicks it away (32.11, the player's call): a click on it (its close mark), any click on a game screen
// where the pointer is free (the main menu, the pause menu...), or the Kiln menu opening (the full list is there; also the
// controller's way). Clicks are only seen, never taken: they reach the game as before, and the toast captures nothing.
//
// A client's mods load at the menu world's first step, and Kiln.Ui starts at the first service tick after that (or in a
// mod's OnLoad), so the game can be at its main menu already when Kiln.Ui starts, and the main menu can come before the
// last OnLoad: Start covers the first, and the read waits for Lifecycle.ModsLoaded. Kiln.Ui never starts on a dedicated
// server (no kiln.ui there: UiEngine.EnsureStarted), so neither does this.
using System.Text.Json;

namespace Kiln;

internal static class ModStartNotice
{
    /// <summary>Its seconds as an everyday toast (it is one the player clicks away: no timer, UiEngine.AddToast).</summary>
    internal const double Seconds = 12;
    /// <summary>How long the read waits for the start's mods to finish loading; after that it says nothing.</summary>
    private static readonly TimeSpan WaitForMods = TimeSpan.FromMinutes(3);
    private static int _armed;

    /// <summary>The most mods the toast names; the others are "and N more" (the Mods page lists them all).</summary>
    internal const int NamesShown = 3;

    /// <summary>The toast for the mods that need attention, by name (pure: tests); null when none do. Its first line, the
    /// count, is the toast's title; the names and where to look are its body, which kiln.ui.chrome draws a size under the
    /// title (UiToastsLook.Split: the first line is the title).</summary>
    internal static string? Text(IReadOnlyList<string> names)
    {
        if (names.Count == 0) return null;
        var shown = string.Join(", ", names.Take(NamesShown));
        if (names.Count > NamesShown) shown = KilnText.Plural("modstart.names_more", names.Count - NamesShown, ("names", shown));
        return KilnText.Plural("modstart.title", names.Count) + "\n" + shown + "\n" + KilnText.T("modstart.where");
    }

    /// <summary>The names of the rows that need attention (the Mods page's "Needs attention"), in the page's order: a row's
    /// name, else its id (pure: tests).</summary>
    internal static List<string> Names(IEnumerable<CatalogMod> mods) =>
        mods.Where(m => m.NeedsAttention).Select(m =>
        {
            var name = string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name.Trim();
            // Package integrity refusals must say why in the toast too, not only in kiln.log and Mods.
            return m.Engine == "kiln" && m.Folder?.EndsWith(".kiln", StringComparison.OrdinalIgnoreCase) == true && m.Reason is { } reason
                ? name + " — " + reason : name;
        }).ToList();

    /// <summary>Package integrity reasons each get a toast; the ordinary three-name summary must not hide them.</summary>
    internal static List<string> Texts(IEnumerable<CatalogMod> mods)
    {
        var rows = mods.ToArray();
        bool Package(CatalogMod m) => m.Engine == "kiln" && m.Folder?.EndsWith(".kiln", StringComparison.OrdinalIgnoreCase) == true;
        var texts = new List<string>();
        if (Text(Names(rows.Where(m => !Package(m)))) is { } summary) texts.Add(summary);
        foreach (var name in Names(rows.Where(Package))) texts.Add(Text([name])!);
        return texts;
    }

    // Only the running registry can vouch for the archive generation. Never fall back
    // to yesterday's registry.json. A missing advisory must not suppress other notices.
    internal static string? TemplateWarning(string report)
    {
        if (report.Length > PageConflicts.MaxReport || !report.Contains("\"templateAdvisory\"", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = JsonDocument.Parse(report);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("base", out var b) || b.ValueKind != JsonValueKind.Object ||
                !b.TryGetProperty("templateAdvisory", out var a) || a.ValueKind != JsonValueKind.Object ||
                !a.TryGetProperty("count", out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out int count) || count <= 0 ||
                !a.TryGetProperty("packages", out var ids) || ids.ValueKind != JsonValueKind.Array) return null;
            var names = new List<string>();
            foreach (var id in ids.EnumerateArray().Take(NamesShown))
            {
                if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 and <= 80 } name ||
                    name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))) return null;
                names.Add(name);
            }
            var shown = string.Join(", ", names);
            if (ids.GetArrayLength() > NamesShown)
                shown = KilnText.Plural("modstart.names_more", ids.GetArrayLength() - NamesShown, ("names", shown));
            return KilnText.T("modstart.template_risk", ("count", count)) +
                   (shown.Length == 0 ? "" : "\n" + shown) + "\n" + KilnText.T("modstart.template_action");
        }
        catch (JsonException) { return null; }
    }

    /// <summary>A runtime refusal from the host, consumed once on the UI thread (including failures after startup).</summary>
    internal static string? NextPackageNotice() => PackageFileNotices.Pending.TryDequeue(out var text) ? text : null;

    /// <summary>Kiln.Ui started at this screen (pure: tests): the main menu, or a game build whose screens Kiln does not read
    /// (a client's mods load in the menu, so that is where it is).</summary>
    internal static bool AtStart(bool screensKnown, ScreenKind now) => !screensKnown || now == ScreenKind.MainMenu;

    /// <summary>A screen change that arrives at the main menu (pure: tests).</summary>
    internal static bool Arrives(ScreenKind before, ScreenKind now) => now == ScreenKind.MainMenu && before != ScreenKind.MainMenu;

    /// <summary>Kiln.Ui started (UiEngine.EnsureStarted, right after Ui.Screens.Start): at the main menu already, the
    /// notice is armed now; otherwise the first arrival there arms it (ScreenChanged).</summary>
    public static void Start()
    {
        try
        {
            if (AtStart(Ui.Screens.Available, Ui.Screens.Current.Kind)) Arm();
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Warn, "mod start notice: " + e.Message);
        }
    }

    /// <summary>The game's screen changed (game UI thread): the first arrival at the main menu arms the notice.</summary>
    public static void ScreenChanged(GameScreen before, GameScreen now)
    {
        if (Arrives(before.Kind, now.Kind)) Arm();
    }

    /// <summary>Once per process (one game start): waits on a worker until the start's mods are loaded, reads the mod list
    /// once and shows the toast when any need attention.</summary>
    private static void Arm()
    {
        if (Interlocked.Exchange(ref _armed, 1) != 0) return;
        var sources = ModCatalog.Sources;
        _ = Task.Run(async () =>
        {
            try
            {
                var until = DateTime.UtcNow + WaitForMods;
                while (!Lifecycle.ModsLoaded && DateTime.UtcNow < until) await Task.Delay(250).ConfigureAwait(false);
                if (!Lifecycle.ModsLoaded)
                {
                    UiEngine.Log(LogLevel.Info, "mod start notice: the mods did not finish loading in time; nothing shown");
                    return;
                }
                var snap = ModCatalog.Read(sources());
                var texts = Texts(snap.Mods);
                foreach (var text in texts) UiEngine.AddToast(text, ToastKind.Warning, Seconds, HudAnchor.BottomRight, dismiss: true);
                if (texts.Count > 0) UiEngine.Log(LogLevel.Info, $"mod start notice shown: {Names(snap.Mods).Count} mod(s) need attention");
                if (snap.Mods.Any(m => m.Engine is "eml" or "shroudforge") &&
                    RegistryReads.Backend() is { } registry && registry.Report(out var report) == RegistryReads.Ok &&
                    TemplateWarning(report) is { } advisory)
                    UiEngine.AddToast(advisory, ToastKind.Warning, Seconds, HudAnchor.BottomRight, dismiss: true);
            }
            catch (Exception e)
            {
                UiEngine.Log(LogLevel.Warn, "mod start notice: the mod list could not be read: " + e.Message);
            }
        });
    }
}
