// SPDX-License-Identifier: MIT
namespace Kiln;

// Paths in blocks are portable mod-relative names. Folder mods follow deployment links, including external targets;
// package content keeps a strict no-links view of its host-owned cache.
internal static class BlockFiles
{
    /// <summary>What a mod's package holds, after "x is not in the mod's folder. " (Kiln.Mod.targets: KilnModFolders, KilnNamedFiles).</summary>
    internal const string NotPacked = "The build packs the files a JSON file of the mod names, the PNGs of textures/ and the folders content, assets, skills, quests, blocks, icons, " +
        "impact, audio, vfx, models and registries (KilnModFolders): put a file that only code names there, or add a None item with CopyToOutputDirectory";

    internal static string InMod(BlockContext ctx, string? name, string field, string? directory = null)
    {
        var dir = directory ?? ctx.Mod.DirectoryOf(ctx.Mod.Id);
        var relative = WithoutOwnFolder(name?.Replace('\\', '/'), dir);
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains(':') || relative.Contains('\0') || Path.IsPathRooted(relative)
            || relative.Split('/').Any(p => p == ".." || p != "." && (p.EndsWith('.') || p.EndsWith(' '))))
            throw new BlockError(ctx.Block, field, $"\"{name}\": a file in the mod's folder, with a relative path");
        if (string.IsNullOrWhiteSpace(dir))
            throw new BlockError(ctx.Block, field, "the mod's folder is unknown; cannot resolve a file");
        try
        {
            var root = Path.GetFullPath(ModFiles.ContentDirectory(dir, out var followLinks));
            var file = Path.GetFullPath(Path.Combine(root, relative));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!file.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, comparison))
                throw new BlockError(ctx.Block, field, $"\"{name}\": a file in the mod's folder, with a relative path");
            if (!followLinks)
            {
                relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                var slash = relative.LastIndexOf('/');
                using var parent = ModFileDirectory.OpenPackage(root, slash < 0 ? "" : relative[..slash]);
                if (parent?.Named(relative[(slash + 1)..], directory: false) != true)
                    throw new BlockError(ctx.Block, field, $"\"{name}\" is not in the package's content");
            }
            if (!File.Exists(file))
                throw new BlockError(ctx.Block, field, $"\"{name}\" is not in the mod's folder ({file}). {NotPacked}");
            return file;
        }
        catch (Exception e) when (e is not BlockError && e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new BlockError(ctx.Block, field, $"\"{name}\": cannot read a file in the mod's folder ({e.Message})");
        }
    }

    // A full path into the mod's own folder (Path.Combine(Context.Info.Directory, "icons", "a.png"), which mods of 0.2.0-dev.23
    // had to write) names the same file as the rest of it does; the rest is then checked as any name. Compared as written: no
    // path is resolved here, so nothing outside the folder gets a relative name.
    private static string? WithoutOwnFolder(string? name, string? dir)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dir) || !Path.IsPathFullyQualified(name)) return name;
        if (After(dir) is { } rest) return rest;
        try { return After(ModFiles.ContentDirectory(dir)) ?? name; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return name; }

        string? After(string folder)
        {
            var start = folder.Replace('\\', '/').TrimEnd('/') + "/";
            return name.StartsWith(start, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? name[start.Length..] : null;
        }
    }
}
