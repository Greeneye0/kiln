// SPDX-License-Identifier: MIT
// Mod icons (ModIcons): a mod's own icon or its engine's default emblem, the rules shared with the launcher
// (schema/fixtures/mod-icons/cases.json, run by crates/kiln-manage/src/mod_icons.rs too), the embedded emblems, the cache,
// and the mod list's rows. No game.
#pragma warning disable KILNX033
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

namespace Kiln.ModIconsTests;

public sealed class ModIconsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-icons-" + Guid.NewGuid().ToString("N"));

    public ModIconsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private static string RepoRoot([CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("no repository above " + source);
    }

    /// <summary>A PNG header of <paramref name="w"/> x <paramref name="h"/> px (RGBA, sRGB) and an empty IDAT, padded with
    /// zeros to <paramref name="pad"/> bytes (the same bytes as mod_icons.rs' test header).</summary>
    internal static byte[] Png(int w, int h, int pad = 0)
    {
        var b = new List<byte>([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string kind, byte[] body)
        {
            var len = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(len, (uint)body.Length);
            b.AddRange(len);
            b.AddRange(System.Text.Encoding.ASCII.GetBytes(kind));
            b.AddRange(body);
            b.AddRange(new byte[4]);
        }
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)w);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)h);
        ihdr[8] = 8;
        ihdr[9] = 6;
        Chunk("IHDR", ihdr);
        Chunk("sRGB", [0]);
        Chunk("IDAT", []);
        while (b.Count < pad) b.Add(0);
        return [.. b];
    }

    /// <summary>A fixture's <c>files</c> written into <paramref name="dir"/> (cases.json, "about").</summary>
    private static void WriteFiles(string dir, JsonElement files)
    {
        foreach (var f in files.EnumerateObject())
        {
            var p = Path.Combine(dir, f.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            var v = f.Value.GetString()!;
            if (v.StartsWith("png ", StringComparison.Ordinal))
            {
                var parts = v[4..].Split(' ');
                var wh = parts[0].Split('x');
                File.WriteAllBytes(p, Png(int.Parse(wh[0]), int.Parse(wh[1]), parts.Length > 2 && parts[1] == "pad" ? int.Parse(parts[2]) : 0));
            }
            else File.WriteAllText(p, v.StartsWith("text ", StringComparison.Ordinal) ? v[5..] : v);
        }
    }

    [Fact]
    public void Every_shared_case_picks_the_launchers_icon()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "schema", "fixtures", "mod-icons", "cases.json")));
        var cases = doc.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        Assert.True(cases.Length >= 20);
        var bad = new List<string>();
        for (var i = 0; i < cases.Length; i++)
        {
            var c = cases[i];
            var name = c.GetProperty("name").GetString()!;
            var dir = Path.Combine(_root, "case" + i);
            Directory.CreateDirectory(dir);
            WriteFiles(dir, c.GetProperty("files"));
            var engine = c.GetProperty("engine").GetString()!;
            var want = c.GetProperty("expect");
            var icon = ModIcons.For(engine, dir);
            var declared = ModIcons.Declared(engine, dir);
            var wantDeclared = want.GetProperty("declared").ValueKind == JsonValueKind.Null ? null : want.GetProperty("declared").GetString();
            if (icon.Emblem != want.GetProperty("emblem").GetString()) bad.Add($"{name}: emblem {icon.Emblem}");
            if (declared != wantDeclared) bad.Add($"{name}: declared {declared ?? "null"}, want {wantDeclared ?? "null"}");
            var shown = want.GetProperty("shown").ValueKind == JsonValueKind.Null ? null : Path.GetFullPath(Path.Combine(dir, want.GetProperty("shown").GetString()!));
            if (icon.Path != shown) bad.Add($"{name}: shows {icon.Path ?? "the emblem"}, want {shown ?? "the emblem"}");
        }
        Assert.True(bad.Count == 0, string.Join("\n", bad));
    }

    [Theory]
    [InlineData("kiln", "kiln"), InlineData("native", "kiln"), InlineData("plugin", "kiln"), InlineData("shroudforge", "shroudforge")]
    [InlineData("eml", "eml"), InlineData("xhl", "xhl"), InlineData("emf", "other"), InlineData("shroudtopia", "other")]
    [InlineData("chain", "other"), InlineData("set", "other"), InlineData("", "other"), InlineData("Kiln", "other")]
    public void Each_engine_has_its_family(string engine, string emblem) => Assert.Equal(emblem, ModIcons.EmblemOf(engine));

    /// <summary>The emblems Kiln.Ui embeds are the launcher's files, byte for byte (one copy, linked), each a 256 x 256 PNG.</summary>
    [Fact]
    public void The_default_emblems_are_the_launchers_masters()
    {
        Assert.Equal(["kiln", "shroudforge", "eml", "xhl", "other"], ModIcons.Emblems);
        foreach (var e in ModIcons.Emblems)
        {
            var icon = ModIcons.Default(e == "other" ? "emf" : e);
            Assert.True(icon.IsDefault);
            Assert.Null(icon.Path);
            Assert.Equal(e, icon.Emblem);
            var master = File.ReadAllBytes(Path.Combine(RepoRoot(), "launcher", "src", "assets", "mod-icons", $"default-{e}.png"));
            Assert.True(master.AsSpan().SequenceEqual(icon.Png.Span), e);
            Assert.Equal((ModIcons.Size, ModIcons.Size), ModIcons.PngSize(icon.Png.Span));
            Assert.Same(icon, ModIcons.Default(e == "other" ? "set" : e));
        }
    }

    private string KilnMod(string name, string? icon, byte[]? png)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        var iconKey = icon is null ? "" : $", \"icon\": \"{icon}\"";
        File.WriteAllText(Path.Combine(dir, "kiln.mod.json"), $"{{ \"id\": \"{name}\", \"version\": \"1.0.0\", \"apiVersion\": \"0.2\"{iconKey}, // comments are fine\n }}");
        if (icon is not null && png is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, icon))!);
            File.WriteAllBytes(Path.Combine(dir, icon), png);
        }
        return dir;
    }

    [Fact]
    public void A_file_is_read_once_while_it_stays_the_same_and_again_when_it_changes()
    {
        var dir = KilnMod("cached", "icon.png", Png(256, 256));
        var a = ModIcons.For("kiln", dir);
        Assert.False(a.IsDefault);
        Assert.Same(a, ModIcons.For("kiln", dir));
        var file = Path.Combine(dir, "icon.png");
        File.WriteAllBytes(file, Png(128, 128));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1));
        var b = ModIcons.For("kiln", dir);
        Assert.NotSame(a, b);
        Assert.Equal((128, 128), ModIcons.PngSize(b.Png.Span));
        // gone: the emblem, and back
        File.Delete(file);
        Assert.True(ModIcons.For("kiln", dir).IsDefault);
        // the same file seen by another engine keeps that engine's family
        File.WriteAllBytes(file, Png(256, 256));
        Assert.Equal("kiln", ModIcons.For("kiln", dir).Emblem);
    }

    [Fact]
    public void Folder_mod_icons_follow_links_even_outside_the_mod_folder()
    {
        if (OperatingSystem.IsWindows()) return;  // links need rights there; the rule is the same code
        var outside = Path.Combine(_root, "outside.png");
        File.WriteAllBytes(outside, Png(256, 256));
        var dir = KilnMod("linked", "icon.png", null);
        TestLinks.File(Path.Combine(dir, "icon.png"), outside);
        Assert.False(ModIcons.For("kiln", dir).IsDefault);
        // a link inside the folder is fine too
        File.WriteAllBytes(Path.Combine(dir, "real.png"), Png(256, 256));
        var dir2 = KilnMod("linked2", "icons/icon.png", null);
        Directory.CreateDirectory(Path.Combine(dir2, "icons"));
        File.WriteAllBytes(Path.Combine(dir2, "real.png"), Png(256, 256));
        TestLinks.File(Path.Combine(dir2, "icons", "icon.png"), Path.Combine(dir2, "real.png"));
        Assert.False(ModIcons.For("kiln", dir2).IsDefault);
        // and a mod folder that is itself a link (a developer's checkout linked into kiln/mods)
        var link = Path.Combine(_root, "mods-link");
        TestLinks.Directory(link, dir2);
        Assert.False(ModIcons.For("kiln", link).IsDefault);
    }

    [Fact]
    public void Package_icons_still_refuse_links_even_when_the_folder_icon_was_cached()
    {
        var dir = KilnMod("package-icon", "icon.png", null);
        var outside = Path.Combine(_root, "outside-package-icon.png");
        File.WriteAllBytes(outside, Png(256, 256));
        try { File.CreateSymbolicLink(Path.Combine(dir, "icon.png"), outside); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        { Assert.Skip("this platform or account cannot create links: " + e.Message); }
        Assert.False(ModIcons.For("kiln", dir).IsDefault);
        var source = dir + ".kiln";
        var files = new ModFiles(source, "Package", _ => throw new NotSupportedException(), _ => false, () => [])
            { PhysicalDirectory = dir };
        files.Register();
        Assert.True(ModIcons.For("kiln", source).IsDefault);
        GC.KeepAlive(files);
    }

    [Theory]
    [InlineData("engine")]
    [InlineData("separator")]
    [InlineData("manifest")]
    [InlineData("hit")]
    public void A_physical_package_icon_never_follows_links(string which)
    {
        var dir = KilnMod("package", "icons/icon.png", Png(128, 128));
        var files = new ModFiles(dir + ".kiln", "Package", _ => throw new NotSupportedException()) { PhysicalDirectory = dir };
        files.Register();
        var iconDir = Path.Combine(dir, "icons");
        if (which == "manifest")
        {
            var manifest = Path.Combine(dir, "kiln.mod.json");
            File.Move(manifest, manifest + ".real");
            TestLinks.File(manifest, manifest + ".real");
        }
        else if (which == "engine") TestLinks.File(Path.Combine(dir, ModIcons.Convention), Path.Combine(iconDir, "icon.png"));
        else
        {
            if (which == "hit") Assert.False(ModIcons.For("kiln", dir).IsDefault);
            Directory.Move(iconDir, iconDir + ".real");
            TestLinks.Directory(iconDir, iconDir + ".real");
        }
        Assert.True(ModIcons.For(which == "engine" ? "native" : "kiln", which == "separator" ? dir + Path.DirectorySeparatorChar : dir).IsDefault);
        GC.KeepAlive(files);
    }

    [Fact]
    public void Changing_the_game_folder_spelling_does_not_change_the_package_icon_policy()
    {
        var cache = Directory.CreateDirectory(Path.Combine(_root, "game", ".kiln-content", "hash")).FullName;
        var alias = Path.Combine(_root, "game-link");
        TestLinks.Directory(alias, Path.Combine(_root, "game"));
        File.WriteAllBytes(Path.Combine(_root, "pic.png"), Png(128, 128));
        TestLinks.File(Path.Combine(cache, ModIcons.Convention), Path.Combine(_root, "pic.png"));
        var files = new ModFiles(Path.Combine(_root, "example.kiln"), "Package", _ => Stream.Null)
            { PhysicalDirectory = Path.Combine(alias, ".kiln-content", "hash") };
        files.Register();
        Assert.True(ModIcons.For("kiln", cache).IsDefault);
        GC.KeepAlive(files);
    }

    [Fact]
    public void An_empty_install_folder_has_no_icon() => Assert.True(ModIcons.For("kiln", "").IsDefault);

    [Fact]
    public void Of_a_mod_id_Kiln_never_saw_is_the_Kiln_emblem()
    {
        var icon = ModIcons.Of("no-such-mod");
        Assert.True(icon.IsDefault);
        Assert.Equal("kiln", icon.Emblem);
        Assert.True(ModIcons.For("kiln", null).IsDefault);
        Assert.True(ModIcons.For("kiln", Path.Combine(_root, "nowhere")).IsDefault);
    }

    [Theory]
    [InlineData("icon.png", true, true), InlineData("icons/My_Mod-1.2.PNG", true, true), InlineData("assets/x/icon", false, true)]
    [InlineData("assets/x/icon", true, false), InlineData("../icon.png", true, false), InlineData("/icon.png", true, false)]
    [InlineData("icons\\mod.png", true, false), InlineData("C:/icon.png", true, false), InlineData("icons/.icon.png", true, false)]
    [InlineData("", true, false), InlineData("a//b.png", true, false)]
    public void The_path_rule_is_the_manifests(string path, bool own, bool ok) => Assert.Equal(ok, ModIcons.SafePath(path, own));

    /// <summary>The mod list's rows carry their picture: a Kiln mod's own icon, the emblem of one without, read with the rest
    /// of the list (off the render thread).</summary>
    [Fact]
    public void The_mod_list_reads_each_rows_icon()
    {
        var kiln = Path.Combine(_root, "game", "kiln");
        Directory.CreateDirectory(Path.Combine(kiln, "state"));
        var own = KilnMod("own", "icons/own.png", Png(256, 256));
        var none = KilnMod("none", null, null);
        var s = ModCatalog.Read(new CatalogSources
        {
            KilnRoot = kiln, Side = "client",
            KilnMods = () =>
            [
                new KilnModInput("own", "Own", "1.0.0", own, ModSide.Client, ModState.Loaded, null, [], 0),
                new KilnModInput("none", "None", "1.0.0", none, ModSide.Client, ModState.Loaded, null, [], 1),
            ],
        });
        var rowOwn = Assert.Single(s.Mods, m => m.Id == "own");
        Assert.Equal(Path.GetFullPath(Path.Combine(own, "icons", "own.png")), rowOwn.Icon!.Path);
        var rowNone = Assert.Single(s.Mods, m => m.Id == "none");
        Assert.True(rowNone.Icon!.IsDefault);
        Assert.Equal("kiln", rowNone.Icon.Emblem);
    }

    [Fact]
    public void Mod_icon_png_is_the_icon_of_every_framework_without_a_manifest()
    {
        foreach (var engine in new[] { "shroudlink", "native", "greeneye", "shroudtopia", "emf", "eml", "xhl", "shroudforge", "kiln", "someday" })
        {
            var dir = Path.Combine(_root, "conv-" + engine);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, ModIcons.Convention), Png(256, 256));
            var icon = ModIcons.For(engine, dir);
            Assert.Equal(Path.GetFullPath(Path.Combine(dir, "mod-icon.png")), icon.Path);
            Assert.Equal(ModIcons.EmblemOf(engine), icon.Emblem);
        }
    }

    /// <summary>A whole PNG: IHDR (<paramref name="depth"/> bits, RGBA, <paramref name="interlace"/>), one IDAT holding
    /// <paramref name="raw"/> zero bytes zlib-compressed, IEND.</summary>
    private static byte[] RealPng(int w, int h, int depth, bool interlace, long raw)
    {
        var b = new MemoryStream();
        void Chunk(string kind, ReadOnlySpan<byte> body)
        {
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(len, (uint)body.Length);
            b.Write(len);
            b.Write(System.Text.Encoding.ASCII.GetBytes(kind));
            b.Write(body);
            b.Write(new byte[4]);
        }
        b.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)w);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)h);
        ihdr[8] = (byte)depth;
        ihdr[9] = 6;
        ihdr[12] = (byte)(interlace ? 1 : 0);
        Chunk("IHDR", ihdr);
        var z = new MemoryStream();
        using (var zs = new System.IO.Compression.ZLibStream(z, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var zeros = new byte[1 << 20];
            for (var left = raw; left > 0; left -= zeros.Length) zs.Write(zeros, 0, (int)Math.Min(left, zeros.Length));
        }
        Chunk("IDAT", z.ToArray());
        Chunk("IEND", []);
        return b.ToArray();
    }

    /// <summary>A PNG's image data inflated, as an RGBA PNG of that size needs it: a filter byte and the pixels of each row,
    /// per Adam7 pass when interlaced.</summary>
    private static long RawSize(int w, int h, int depth, bool interlace)
    {
        long Rows(int pw, int ph) => pw == 0 || ph == 0 ? 0 : (long)ph * (1 + ((long)pw * depth * 4 + 7) / 8);
        if (!interlace) return Rows(w, h);
        (int x, int y, int dx, int dy)[] passes = [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];
        return passes.Sum(p => Rows((w - p.x + p.dx - 1) / p.dx, (h - p.y + p.dy - 1) / p.dy));
    }

    /// <summary>A zlib bomb (a valid 256 x 256 header over image data that inflates to far more than the picture needs, a few
    /// KiB on disk) shows the emblem: the overlay's decoder would grow its buffer to hold all of it. Real pictures up to the
    /// largest a 1024 px PNG can hold (16-bit RGBA, interlaced) are read.</summary>
    [Fact]
    public void A_png_whose_data_inflates_past_its_size_shows_the_emblem()
    {
        var bomb = RealPng(256, 256, 8, false, 64L << 20);
        Assert.True(bomb.Length < ModIcons.MaxBytes);
        Assert.False(ModIcons.InflatesWithinSize(bomb, 256, 256));
        var dir = KilnMod("bomb", "icon.png", bomb);
        Assert.True(ModIcons.For("kiln", dir).IsDefault);
        // the same file holding what its size needs is the icon
        foreach (var (w, depth, interlace) in new[] { (256, 8, false), (256, 8, true), (1024, 16, true), (1024, 16, false), (37, 8, true) })
        {
            var png = RealPng(w, w, depth, interlace, RawSize(w, w, depth, interlace));
            Assert.True(ModIcons.InflatesWithinSize(png, w, w), $"{w} px, {depth} bits, interlaced {interlace}");
            File.WriteAllBytes(Path.Combine(dir, "icon.png"), png);
            File.SetLastWriteTimeUtc(Path.Combine(dir, "icon.png"), DateTime.UtcNow.AddMinutes(w + depth + (interlace ? 1 : 0)));
            Assert.False(ModIcons.For("kiln", dir).IsDefault, $"{w} px, {depth} bits, interlaced {interlace}");
        }
        // the emblems Kiln ships pass too, and data that is not zlib at all is the decoder's to refuse
        foreach (var e in ModIcons.Emblems)
            Assert.True(ModIcons.InflatesWithinSize(ModIcons.Default(e).Png.Span, ModIcons.Size, ModIcons.Size), e);
        Assert.True(ModIcons.InflatesWithinSize(Png(256, 256), 256, 256));
    }

    [Fact]
    public void A_png_header_gives_its_size_and_anything_else_none()
    {
        Assert.Equal((300, 200), ModIcons.PngSize(Png(300, 200)));
        Assert.Null(ModIcons.PngSize(Png(0, 200)));
        Assert.Null(ModIcons.PngSize("GIF89a not a png at all, but long enough"u8));
        Assert.Null(ModIcons.PngSize([]));
    }
}
