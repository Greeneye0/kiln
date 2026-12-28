// SPDX-License-Identifier: MIT
// Duplicate installations on the in-game Mods page (kiln#352): copies of one mod (the same engine and id) in different
// folders, exactly one of them loaded, show as one row that names every copy (a Kiln copy only when the host skipped it
// because the profile lists the same id). Such a loose kiln/mods copy can be moved, intact, into kiln/backups.
using System.Text.Json;

namespace Kiln;

internal static class DuplicateInstalls
{
    /// <summary>Kiln's markers in a folder Kiln put there itself (kiln_manage::found::kiln_owned): never a player's copy.</summary>
    private static readonly string[] KilnMarkers = [".kiln-library.json", ".kiln-source.json", ".kiln-managed"];

    // Keep the raw catalog for diagnostics. Only fold distinct paths with one known winner.
    // Empty lists mark the rows folded under the winner. Never hide a failure or another active instance.
    internal static Dictionary<CatalogMod, List<CatalogMod>> Group(IReadOnlyList<CatalogMod> mods)
    {
        var result = new Dictionary<CatalogMod, List<CatalogMod>>(ReferenceEqualityComparer.Instance);
        foreach (var group in mods.Where(m => !string.IsNullOrWhiteSpace(m.Folder) && m.Id.Length > 0)
                     .GroupBy(m => (m.Engine, m.Id)))
        {
            if (group.Count() < 2 || group.Any(m => m.Missing || m.Warn || m.State is not (ModRunState.Loaded or ModRunState.NotLoaded))) continue;
            var loaded = group.Where(m => m.State == ModRunState.Loaded).ToArray();
            if (loaded.Length != 1 || group.Select(m => ModCatalog.NormPath(m.Folder!))
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() != group.Count()) continue;
            var others = group.Where(m => m.State == ModRunState.NotLoaded).ToList();
            // a Kiln copy folds only when the host skipped it because the profile lists the same id; one skipped for
            // another reason (a .kiln package a folder wins over, an unloaded mod) keeps its own row and says why
            if (others.Any(m => m.Engine == "kiln" && !ProfileWon(m))) continue;
            result[loaded[0]] = others;
            foreach (var copy in others) result[copy] = [];
        }
        return result;
    }

    /// <summary>Whether Kiln.Host skipped this Kiln copy because the profile lists its id (<see cref="DropinReasons"/>;
    /// the catalog shows reasons as sentences, so the first letter's case is ignored).</summary>
    private static bool ProfileWon(CatalogMod m) =>
        string.Equals(m.Reason, DropinReasons.ProfileWins(m.Id), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="dir"/> holds one of Kiln's markers: a copy Kiln placed (a profile mod's copy for
    /// an engine's own loader) or deployed there. Kiln manages those; the player is never offered to move them.</summary>
    internal static bool KilnMarked(string dir)
    {
        foreach (var marker in KilnMarkers)
        {
            try
            {
                if (File.Exists(Path.Combine(dir, marker)) || Directory.Exists(Path.Combine(dir, marker))) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return true;  // cannot tell: treat it as Kiln's, so nothing is offered
            }
        }
        return false;
    }

    /// <summary>Whether <paramref name="folder"/> is one of the runtime's own kiln/mods folders (a runtime part's, such as
    /// kiln-admin), listed in Kiln's install receipt next to the mods folder.</summary>
    internal static bool RuntimeOwned(string kilnRoot, string folder) =>
        RuntimeReceipt.ModFolders(Path.Combine(kilnRoot, ".install.json")).Contains(Path.GetFileName(folder.TrimEnd('\\', '/')));

    /// <summary>Moves a skipped kiln/mods copy, whole, to <c>kiln/backups/duplicate-&lt;folder&gt;-&lt;time&gt;</c> and
    /// returns that path; null when it refuses or the move fails (nothing then changed). Refuses: anything but a Kiln
    /// copy the host skipped for the profile (<see cref="CatalogMod.SkippedDropIn"/>); a path with "." or ".."; a folder
    /// that is not a direct child of <c>kiln/mods</c>; a link or junction (the folder, kiln/mods, kiln or kiln/backups);
    /// the runtime's own folders and folders with Kiln's marker; a manifest that is not the copy's id and version; the
    /// loaded copy, or a loaded copy that is gone (never the only copy); and, last, a host that no longer reports it
    /// skipped beside the loaded copy (<paramref name="stillSkipped"/>). One rename on one volume: the folder moves
    /// intact or not at all; nothing is deleted or copied. A folder swapped for a link after the checks is renamed as the
    /// link itself, never followed.</summary>
    internal static string? Archive(string root, CatalogMod copy, string? loadedFolder, Func<bool> stillSkipped)
    {
        try
        {
            if (!copy.SkippedDropIn || copy.Engine != "kiln" || copy.State != ModRunState.NotLoaded ||
                copy.Folder is not { } folder || !Path.IsPathFullyQualified(folder) ||
                folder.Split('/', '\\').Any(part => part is "." or "..")) return null;
            if (loadedFolder is null || ModCatalog.SamePath(loadedFolder, folder) ||
                !(Directory.Exists(loadedFolder) || File.Exists(loadedFolder))) return null;
            var source = new DirectoryInfo(folder);
            var kiln = new DirectoryInfo(root);
            var mods = new DirectoryInfo(Path.Combine(kiln.FullName, "mods"));
            if (source.Parent is not { } parent || !ModCatalog.SamePath(parent.FullName, mods.FullName) || !Plain(source) ||
                !Plain(mods) || !Plain(kiln)) return null;
            if (KilnMarked(source.FullName) || RuntimeOwned(kiln.FullName, source.FullName)) return null;
            var file = new FileInfo(Path.Combine(source.FullName, "kiln.mod.json"));
            if (!Plain(file) || ModCatalog.ReadJson(file.FullName, out _) is not { ValueKind: JsonValueKind.Object } doc ||
                !doc.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != copy.Id ||
                !doc.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String ||
                version.GetString() != copy.Version) return null;
            var backups = new DirectoryInfo(Path.Combine(kiln.FullName, "backups"));
            if (backups.Exists ? !Plain(backups) : File.Exists(backups.FullName)) return null;
            if (!stillSkipped()) return null;
            backups.Create();
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
            var target = Path.Combine(backups.FullName, $"duplicate-{source.Name}-{stamp}");
            for (var n = 2; Directory.Exists(target) || File.Exists(target); n++)
                target = Path.Combine(backups.FullName, $"duplicate-{source.Name}-{stamp}-{n}");
            Directory.Move(source.FullName, target);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }

        static bool Plain(FileSystemInfo f) => f.Exists && (f.Attributes & FileAttributes.ReparsePoint) == 0 && f.LinkTarget is null;
    }
}

internal sealed partial class PageMods
{
    private Task<string?>? _archiving;
    private string? _archiveKey;

    private void DuplicateWarning(UiDraw ui, ShellPageContext ctx, ModsRow row, float width)
    {
        if (_archiveKey == row.Key && _archiving is { } job)
        {
            var status = !job.IsCompleted ? KilnText.T("modspage.detail.moving") :
                job.IsCompletedSuccessfully && job.Result is { } path ? KilnText.T("modspage.detail.moved", ("path", path)) :
                KilnText.T("modspage.detail.move_failed");
            MetadataWarning(ui, status);
        }
        if (row.Duplicates.Count == 0 && row.Mod.ExtraGameFolder is null) return;
        var lines = new List<(string, GameTextStyle, float, UiToken)>
        {
            (KilnText.T("modspage.detail.duplicate"), GameTextStyle.UiControl, 0, UiToken.Ink),
        };
        // for each part of the row that has another copy: the one in use, then the others
        foreach (var main in row.Mod.Parts())
        {
            var others = row.Duplicates.Where(o => o.Engine == main.Engine && o.Id == main.Id).ToList();
            if (others.Count == 0 && main.ExtraGameFolder is null) continue;
            lines.Add((KilnText.T(main.State == ModRunState.Loaded ? "modspage.detail.loaded_copy" : "modspage.detail.profile_copy",
                ("path", main.Folder ?? "")), GameTextStyle.UiSecondary, 18, UiToken.Sub));
            foreach (var other in others)
                lines.Add((KilnText.T("modspage.detail.skipped_copy", ("path", other.Folder ?? "")), GameTextStyle.UiSecondary, 18, UiToken.Sub));
            if (main.ExtraGameFolder is { } extra)
                lines.Add((KilnText.T("modspage.detail.folder_copy", ("path", extra)), GameTextStyle.UiSecondary, 18, UiToken.Sub));
        }
        lines.Add((KilnText.T("modspage.detail.review_duplicate"), GameTextStyle.UiSecondary, 18, UiToken.Sub));
        Box(ui, width, UiToken.Warn, lines, 0);
        if (_archiving is { IsCompleted: false }) return;
        foreach (var copy in row.Duplicates)
        {
            if (!copy.SkippedDropIn) continue;
            if (ui.ActionButton(KilnText.T("modspage.detail.remove_duplicate") + "##kiln.mods.archive." + copy.Key,
                UiButtonKind.Secondary, new UiWidgetOptions { Compact = true }))
            {
                var ask = new ConfirmQuestion(KilnText.T("modspage.detail.remove_duplicate"),
                    KilnText.T("modspage.detail.archive_question", ("path", copy.Folder!)),
                    KilnText.T("modspage.detail.archive_keep"), KilnText.T("modspage.detail.archive"));
                var winner = row.Mod.Parts().FirstOrDefault(p => p.Engine == copy.Engine && p.Id == copy.Id) ?? row.Mod;
                var loadedFolder = winner.State == ModRunState.Loaded ? winner.Folder : null;
                ConfirmPanel.Ask(ask, yes =>
                {
                    if (!yes || _archiving is { IsCompleted: false }) return;
                    _archiveKey = row.Key;
                    // the checks read files and the move renames a folder: a worker, never the frame
                    _archiving = Task.Run(() =>
                    {
                        try
                        {
                            return DuplicateInstalls.Archive(KilnPaths.Root, copy, loadedFolder, () =>
                            {
                                var current = Mods.All;  // the host's published snapshot: safe off the game thread
                                return current.Any(m => m.Id == copy.Id && m.Directory == copy.Folder && m.State == ModState.Skipped &&
                                    m.Error == DropinReasons.ProfileWins(copy.Id)) && current.Any(m => m.Id == copy.Id &&
                                    m.State == ModState.Loaded && m.Directory == loadedFolder);
                            });
                        }
                        finally { ModCatalog.Invalidate(); }
                    });
                });
            }
            if (ui.LastWidget.Focused) ctx.Focused(FocusPrimary);
        }
    }
}
