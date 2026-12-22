// SPDX-License-Identifier: MIT
// Mod icons (0.2.0-dev.32.2; DESIGN "Mod icons", docs/kiln/modding/mod-icons.md): the picture a mod shows in Kiln's menus
// and the launcher. A declared and readable icon first (the manifest's, else mod-icon.png in the mod folder, any framework); a missing or unreadable one shows the fixed die of the mod's
// engine: Kiln (flame, ember brown), ShroudForge (smith's tools, aubergine), EML (crystal, blue-green), XHL (bough, moss),
// every other engine the compass rose (slate). The five dies are Kiln's own art (launcher/src/assets/mod-icons, embedded
// here from that folder: one copy for the launcher and the game; tools/mod-icons/make-emblems.py made them).
//
// The rules are the launcher's (crates/kiln-manage/src/mod_icons.rs); schema/fixtures/mod-icons/cases.json holds the cases
// both are tested on. Reading happens off the render thread (the mod list's worker, ModCatalog.Read); the render thread only
// turns the bytes into a texture (Texture), once per picture.
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Kiln;

/// <summary>The picture a mod shows in Kiln's menus and the launcher: its own icon, or the default emblem of its engine
/// (<see cref="ModIcons"/>). Since 0.2.0-dev.32.2.</summary>
[Experimental("KILNX033")]
public sealed class ModIcon
{
    internal ModIcon(string emblem, string? path, byte[] png)
    {
        Emblem = emblem;
        Path = path;
        _png = png;
    }

    private readonly byte[] _png;

    /// <summary>The emblem family of the mod's engine: <c>kiln</c>, <c>shroudforge</c>, <c>eml</c>, <c>xhl</c> or
    /// <c>other</c>. Set when the mod's own icon shows too, so a caller can tint or group by engine.</summary>
    public string Emblem { get; }

    /// <summary>The mod's own icon file when it is the picture; null when the default emblem shows (no icon, a missing
    /// file, one that is not a PNG, or one over <see cref="ModIcons.MaxEdge"/> px a side or <see cref="ModIcons.MaxBytes"/>).</summary>
    public string? Path { get; }

    /// <summary>True when the picture is the default emblem.</summary>
    public bool IsDefault => Path is null;

    /// <summary>The picture as PNG bytes (the mod's file as it is, or the emblem's 256 x 256 sRGB master): give them to
    /// <see cref="Ui.LoadImage(byte[])"/> to draw it in a window of your own.</summary>
    public ReadOnlyMemory<byte> Png => _png;

    internal byte[] PngArray => _png;

    /// <summary>The family and, for a mod's own icon, its file.</summary>
    public override string ToString() => Path is null ? $"default {Emblem} emblem" : $"{Emblem}: {Path}";
}

/// <summary>Which picture a mod shows: its own icon when it can be read, else the default emblem of its engine. Its own
/// icon is the file its manifest names (<c>kiln.mod.json</c> <c>"icon"</c>, or the <c>mod.json</c> <c>"icon"</c> of a
/// ShroudForge, EML, XHL, EMF or Shroudtopia mod), else <see cref="Convention"/> (<c>mod-icon.png</c>) at the root of the
/// mod's folder, which any framework's mod can ship. Kiln's Mods and Settings pages and the Kiln Launcher show the same. Any thread; a file is read at most once
/// while it stays the same. Since 0.2.0-dev.32.2.</summary>
[Experimental("KILNX033"), AnyThread]
public static class ModIcons
{
    /// <summary>The file name of a mod's icon in every framework: <c>mod-icon.png</c> at the root of the mod's folder (no
    /// manifest needed; docs/kiln/modding/mod-icons.md). A manifest's own icon, when it names one Kiln can read, comes first.</summary>
    public const string Convention = "mod-icon.png";

    /// <summary>An icon's side in px: 256 x 256, sRGB, straight alpha.</summary>
    public const int Size = 256;
    /// <summary>The middle square that holds the icon's silhouette (21 px free on each side).</summary>
    public const int SafeSize = 214;
    /// <summary>The largest icon file read, in bytes; a larger one shows the emblem.</summary>
    public const int MaxBytes = 2 * 1024 * 1024;
    /// <summary>The longest side read, in px; a larger icon shows the emblem.</summary>
    public const int MaxEdge = 1024;

    /// <summary>The emblem families, in the order of the design's sheet.</summary>
    public static IReadOnlyList<string> Emblems { get; } = ["kiln", "shroudforge", "eml", "xhl", "other"];

    /// <summary>The emblem family of an engine kind (the Mods page's engines: <c>kiln</c>, <c>native</c>, <c>plugin</c>,
    /// <c>shroudforge</c>, <c>eml</c>, <c>xhl</c>, <c>emf</c>, ...): Kiln's own kinds the Kiln flame, ShroudForge, EML and XHL
    /// their own, every other engine <c>other</c> (the compass rose).</summary>
    public static string EmblemOf(string engine) => engine switch
    {
        "kiln" or "native" or "plugin" => "kiln",
        "shroudforge" => "shroudforge",
        "eml" => "eml",
        "xhl" => "xhl",
        _ => "other",
    };

    /// <summary>The default emblem of <paramref name="engine"/> (see <see cref="EmblemOf"/>).</summary>
    public static ModIcon Default(string engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        return Defaults[EmblemOf(engine)];
    }

    /// <summary>The picture of the Kiln mod <paramref name="modId"/> (<see cref="Mods.Get"/>, loaded or not); the Kiln
    /// emblem for an id Kiln never saw.</summary>
    public static ModIcon Of(string modId)
    {
        ArgumentNullException.ThrowIfNull(modId);
        return Mods.Get(modId) is { } m ? For("kiln", m.Directory) : Default("kiln");
    }

    /// <summary>The picture of the mod of engine <paramref name="engine"/> in <paramref name="folder"/> (a mod folder; a
    /// file, for engines whose mod is one DLL, has no icon of its own): the manifest's icon, else
    /// <see cref="Convention"/>, else the emblem.</summary>
    public static ModIcon For(string engine, string? folder)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var emblem = EmblemOf(engine);
        if (string.IsNullOrEmpty(folder)) return Defaults[emblem];
        folder = ModFiles.ContentDirectory(folder, out var followLinks);
        if (!Directory.Exists(folder)) return Defaults[emblem];
        // the manifest's own icon first, then the convention every framework can use
        string[] candidates = Declared(engine, folder, followLinks) is { } rel ? [rel, Convention] : [Convention];
        foreach (var c in candidates)
            if (Cached(emblem, folder, System.IO.Path.GetFullPath(System.IO.Path.Combine(folder, c)), followLinks) is { } icon) return icon;
        return Defaults[emblem];
    }

    // One file as the icon (null: it cannot be shown), read again only when its size or time changes.
    private static ModIcon? Cached(string emblem, string folder, string file, bool followLinks)
    {
        try
        {
            var relative = System.IO.Path.GetRelativePath(folder, file).Replace('\\', '/');
            var slash = relative.LastIndexOf('/');
            using var parent = followLinks ? null : ModFileDirectory.OpenPackage(folder, slash < 0 ? "" : relative[..slash]);
            using var f = followLinks ? File.OpenRead(file) : parent?.Read(relative[(slash + 1)..]);
            if (f is not FileStream stream || stream.Length > MaxBytes) return null;
            var stamp = (stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks);
            var key = emblem + "\n" + followLinks + "\n" + file;
            if (Files.TryGetValue(key, out var hit) && hit.Stamp == stamp) return hit.Icon;
            var icon = ReadIcon(stream) is { } png ? new ModIcon(emblem, file, png) : null;
            Files[key] = (stamp, icon);
            return icon;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static string? Declared(string engine, string folder) =>
        Declared(engine, ModFiles.ContentDirectory(folder, out var followLinks), followLinks);

    /// <summary>The icon path a mod's manifest names, relative to its folder: <c>kiln.mod.json</c> for <c>kiln</c> (Kiln's
    /// rule: a .png), <c>mod.json</c> for shroudforge, eml, xhl, emf and shroudtopia (any safe name); null for none.</summary>
    private static string? Declared(string engine, string folder, bool followLinks)
    {
        var (file, own) = engine switch
        {
            "kiln" => ("kiln.mod.json", true),
            "shroudforge" or "eml" or "xhl" or "emf" or "shroudtopia" => ("mod.json", false),
            _ => ((string?)null, false),
        };
        if (file is null) return null;
        try
        {
            var path = System.IO.Path.Combine(folder, file);
            using var parent = followLinks ? null : ModFileDirectory.OpenPackage(folder, "");
            using var input = followLinks ? File.OpenRead(path) : parent?.Read(file);
            if (input is null) return null;
            // a UTF-8 byte order mark (Windows editors write one) is no JSON: skip it, as kiln_manage's reader and Kiln.Host do
            using var buffer = new MemoryStream();
            input.CopyTo(buffer);
            var bytes = buffer.ToArray();
            var json = bytes.AsMemory(bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? 3 : 0);
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("icon", out var v) || v.ValueKind != JsonValueKind.String) return null;
            var rel = v.GetString();
            return rel is not null && SafePath(rel, own) ? rel : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Kiln.Host's <c>"icon"</c> rule (Manifest.IsIconPath): '/' between names that start with a letter, digit,
    /// '_' or '-' and hold only those and '.', 1 to 200 characters; a .png for <paramref name="own"/> (kiln.mod.json).</summary>
    internal static bool SafePath(string path, bool own)
    {
        if (path.Length is 0 or > 200) return false;
        foreach (var name in path.Split('/'))
        {
            if (name.Length == 0 || !(char.IsAsciiLetterOrDigit(name[0]) || name[0] is '_' or '-')) return false;
            foreach (var c in name)
                if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) return false;
        }
        return !own || path.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The icon file's bytes when it can be shown: a mod-relative file (folder-mod links followed), at most
    /// <see cref="MaxBytes"/>, a PNG of at most <see cref="MaxEdge"/> px a side whose image data unpacks to no more than
    /// that size needs (<see cref="InflatesWithinSize"/>).</summary>
    private static byte[]? ReadIcon(FileStream stream)
    {
        var length = stream.Length;
        if (length > MaxBytes) return null;
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) return null;
        if (PngSize(bytes) is not var (w, h) || w > MaxEdge || h > MaxEdge || !InflatesWithinSize(bytes, w, h)) return null;
        return bytes;
    }

    /// <summary>False when the PNG's image data (its IDAT chunks, inflated) comes to more than any PNG of
    /// <paramref name="w"/> x <paramref name="h"/> px can hold (8 bytes a pixel, a filter byte a row, Adam7's extra rows):
    /// a zlib bomb, a couple of MiB that the overlay's decoder (stb_image, whose output buffer grows as the data asks) would
    /// unpack to up to 2 GiB on the render thread. Data that is broken or missing passes: the decoder refuses it and the
    /// emblem shows (<see cref="Texture"/>). The launcher reads no pixels: its WebView decodes into the header's size.</summary>
    internal static bool InflatesWithinSize(ReadOnlySpan<byte> png, int w, int h)
    {
        var limit = (long)h * (8L * w + 1) + 16L * h + 65536;
        var idat = new MemoryStream();
        for (var at = 8L; at + 12 <= png.Length;)
        {
            var len = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.Slice((int)at, 4));
            if (at + 12 + len > png.Length) break;
            var kind = png.Slice((int)at + 4, 4);
            if (kind.SequenceEqual("IEND"u8)) break;
            if (kind.SequenceEqual("IDAT"u8)) idat.Write(png.Slice((int)at + 8, (int)len));
            at += 12 + len;
        }
        idat.Position = 0;
        try
        {
            using var z = new System.IO.Compression.ZLibStream(idat, System.IO.Compression.CompressionMode.Decompress);
            var buffer = new byte[64 * 1024];
            long total = 0;
            for (int n; (n = z.Read(buffer)) > 0;)
                if ((total += n) > limit) return false;
            return true;
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }

    /// <summary>A PNG's size from its header; null when the bytes are not a PNG (or say 0 px).</summary>
    internal static (int Width, int Height)? PngSize(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> sig = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
        if (data.Length < 33 || !data[..8].SequenceEqual(sig) || !data[12..16].SequenceEqual("IHDR"u8)) return null;
        var w = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data[16..20]);
        var h = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data[20..24]);
        if (w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue) return null;
        return ((int)w, (int)h);
    }

    private static readonly ConcurrentDictionary<string, ((long, long) Stamp, ModIcon? Icon)> Files = new(StringComparer.Ordinal);

    private static readonly Dictionary<string, ModIcon> Defaults = Emblems.ToDictionary(e => e, e => new ModIcon(e, null, Embedded(e)));

    private static byte[] Embedded(string emblem)
    {
        using var s = typeof(ModIcons).Assembly.GetManifestResourceStream($"Kiln.mod-icons.default-{emblem}.png")
            ?? throw new InvalidOperationException($"Kiln.Ui lacks its {emblem} mod emblem");
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    // ---- the picture as an image (render thread) ----

    private static readonly Dictionary<ModIcon, UiImage?> Textures = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// <paramref name="icon"/> as an image to draw (a <see cref="UiRowContent.Icon"/>, <see cref="UiDraw.NineSliceImage"/>,
    /// <see cref="UiKit.ModPicture"/>): the same image Kiln's Mods and Settings pages draw, made once per picture and owned by
    /// Kiln (its <see cref="UiImage.Dispose"/> does nothing). A picture the overlay cannot decode gives its engine's emblem.
    /// Ask again each frame (it is a dictionary look-up): Kiln may let a picture go when it holds many, and an image kept
    /// from an earlier frame then draws nothing. Keep the <see cref="ModIcon"/> instead: <see cref="Of"/> and
    /// <see cref="For"/> read the mod's folder, which a draw callback must not do every frame. Null without an overlay (a
    /// server, drawing off). Since 0.2.0-dev.32.9.
    /// </summary>
    /// <example><code>
    /// _icon ??= ModIcons.Of(Context.Id);  // once
    /// var row = new UiRowContent { Title = "Flamebound Ledger", Icon = ModIcons.Image(_icon) };  // each frame
    /// </code></example>
    [RenderThread]
    public static UiImage? Image(ModIcon icon)
    {
        ArgumentNullException.ThrowIfNull(icon);
        return Texture(icon);
    }

    /// <summary>The image of <paramref name="icon"/> for Kiln's own pages and <see cref="Image"/> (render thread): made once
    /// per picture and kept by Kiln, never freed by a mod (<see cref="UiImage.KilnOwned"/>). A picture the overlay cannot
    /// decode falls back to its engine's emblem. Null without an overlay.</summary>
    internal static UiImage? Texture(ModIcon icon) =>
        OwnTexture(icon) ?? (icon.IsDefault || !UiNative.HasGameUi ? null : OwnTexture(Defaults[icon.Emblem]));

    /// <summary><see cref="Texture"/> without the emblem in its place: null when the overlay cannot decode the picture (a
    /// window's title row then keeps Kiln's mark, UiTitleMark.OwnerIcon).</summary>
    internal static UiImage? OwnTexture(ModIcon icon)
    {
        if (!UiNative.HasGameUi) return null;
        lock (Textures)
        {
            if (!Textures.TryGetValue(icon, out var t) || t is { Handle: 0 })
            {
                // icons whose file changed leave their old picture here: drop the mods' pictures now and then (the menu
                // makes the ones it draws again; the emblems stay)
                if (Textures.Count >= 256)
                    foreach (var old in Textures.Keys.Where(k => !k.IsDefault).ToList())
                    {
                        Textures[old]?.Free();
                        Textures.Remove(old);
                    }
                using var noModFlow = ModAttribution.WithoutModFlow();
                var saved = ModContext.CurrentMod;
                ModContext.CurrentMod = null;  // Kiln's own picture: no mod's unload frees it
                try { t = Ui.LoadImage(icon.PngArray); }
                finally { ModContext.CurrentMod = saved; }
                if (t is not null) t.KilnOwned = true;  // a mod's Dispose of the shared image does nothing
                Textures[icon] = t;
            }
            return t;
        }
    }

    internal static void ResetForTests()
    {
        lock (Textures) Textures.Clear();
    }
}
