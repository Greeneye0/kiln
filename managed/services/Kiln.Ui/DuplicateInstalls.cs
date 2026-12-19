// SPDX-License-Identifier: MIT
using System.Text.Json;

#pragma warning disable KILNX033
namespace Kiln;

internal static class DuplicateInstalls
{
    internal const string ProfileWins = "the profile lists the id too (the profile wins over kiln/mods)";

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
            result[loaded[0]] = others;
            foreach (var copy in others) result[copy] = [];
        }
        return result;
    }

    // Only a direct child of kiln/mods, still skipped by this host, with the same manifest.
    // Never move a Library package, an engine-reported path, or a link. No recursive deletion.
    internal static string? Archive(string root, CatalogMod copy, Func<bool> stillSkipped)
    {
        try
        {
            if (!copy.SkippedDropIn || copy.Engine != "kiln" || copy.State != ModRunState.NotLoaded ||
                copy.Folder is not { } folder || !Path.IsPathFullyQualified(folder)) return null;
            var source = new DirectoryInfo(folder);
            var mods = new DirectoryInfo(Path.Combine(root, "mods"));
            if (source.Parent?.FullName != mods.FullName || !Plain(source) || !Plain(mods) ||
                !Plain(new DirectoryInfo(root))) return null;
            var file = new FileInfo(Path.Combine(source.FullName, "kiln.mod.json"));
            if (!Plain(file) || ModCatalog.ReadJson(file.FullName, out _) is not { ValueKind: JsonValueKind.Object } doc ||
                !doc.TryGetProperty("id", out var id) || id.GetString() != copy.Id ||
                !doc.TryGetProperty("version", out var version) || version.GetString() != copy.Version || !stillSkipped()) return null;
            var backup = Path.Combine(root, "duplicate-backup-" + Guid.NewGuid().ToString("N"));
            Directory.Move(source.FullName, backup);
            return backup;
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
            (KilnText.T(row.Mod.State == ModRunState.Loaded ? "modspage.detail.loaded_copy" : "modspage.detail.profile_copy",
                ("path", row.Mod.Folder ?? "")), GameTextStyle.UiSecondary, 18, UiToken.Sub),
        };
        foreach (var other in row.Duplicates)
            lines.Add((KilnText.T("modspage.detail.skipped_copy", ("path", other.Folder ?? "")), GameTextStyle.UiSecondary, 18, UiToken.Sub));
        if (row.Mod.ExtraGameFolder is { } extra)
            lines.Add((KilnText.T("modspage.detail.folder_copy", ("path", extra)), GameTextStyle.UiSecondary, 18, UiToken.Sub));
        lines.Add((KilnText.T("modspage.detail.review_duplicate"), GameTextStyle.UiSecondary, 18, UiToken.Sub));
        Box(ui, width, UiToken.Warn, lines, 0);
        if (_archiving is { IsCompleted: false }) return;
        foreach (var copy in row.Duplicates.Where(m => m.SkippedDropIn))
        {
            if (ui.ActionButton(KilnText.T("modspage.detail.remove_duplicate") + "##kiln.mods.archive." + copy.Key,
                UiButtonKind.Secondary, new UiWidgetOptions { Compact = true }))
            {
                var ask = new ConfirmQuestion(KilnText.T("modspage.detail.remove_duplicate"),
                    KilnText.T("modspage.detail.archive_question", ("path", copy.Folder!)),
                    KilnText.T("shell.confirm.remove.safe"), KilnText.T("modspage.detail.archive"));
                ConfirmPanel.Ask(ask, yes =>
                {
                    if (!yes || _archiving is { IsCompleted: false }) return;
                    _archiveKey = row.Key;
                    _archiving = Task.Run(() =>
                    {
                        var path = DuplicateInstalls.Archive(KilnPaths.Root, copy, () =>
                        {
                            var current = Mods.All;
                            return current.Any(m => m.Id == copy.Id && m.Directory == copy.Folder && m.State == ModState.Skipped &&
                                m.Error == DuplicateInstalls.ProfileWins) && current.Any(m => m.Id == copy.Id && m.State == ModState.Loaded &&
                                m.Directory == row.Mod.Folder);
                        });
                        ModCatalog.Invalidate();
                        return path;
                    });
                });
            }
            if (ui.LastWidget.Focused) ctx.Focused(FocusPrimary);
        }
    }
}
