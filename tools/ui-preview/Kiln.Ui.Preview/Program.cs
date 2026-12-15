// SPDX-License-Identifier: MIT
// Renders the Kiln mod manager (managed/services/Kiln.Ui/ModManager.cs) to PNG files without the game: Kiln.Ui's real
// code draws through the headless kiln.ui shim (tools/ui-preview/shim.cpp), from sample scenes whose state files and
// profile are written into a scratch kiln folder and read by the real ModCatalog. Usage: tools/ui-preview/README.md.
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Kiln;

namespace Kiln.UiPreview;

internal static unsafe class Program
{
    private sealed class PreviewBackend(nint table) : IKilnBackend
    {
        public string Version => "0.2.0-dev";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text)
        {
            if (level >= LogLevel.Warn) Console.Error.WriteLine($"[{level}] {text}");
        }
        public nint Service(string name, uint minVersion) => name == "kiln.ui" && minVersion <= 4 ? table : Plates.Service(name, minVersion);
    }

    private static delegate* unmanaged[Cdecl]<int, int, float, byte*, byte*, nint> _open;
    private static delegate* unmanaged[Cdecl]<int, byte*> _frame;
    private static delegate* unmanaged[Cdecl]<int, int, void> _key;
    private static delegate* unmanaged[Cdecl]<float, float, int, void> _mouse;
    private static delegate* unmanaged[Cdecl]<int, void> _page;
    private static delegate* unmanaged[Cdecl]<int*, int*, int*, int*, void> _atlas;

    /// <summary>The overlay's font atlas now: texture size, glyphs made, font sources.</summary>
    private static string Atlas()
    {
        int w = 0, h = 0, g = 0, s = 0;
        if (_atlas != null) _atlas(&w, &h, &g, &s);
        return $"font atlas {w}x{h} ({w * h * 4 / 1024} KiB RGBA), {g} glyphs, {s} font sources";
    }

    private static int Main(string[] args)
    {
        string? Arg(string name, string? def = null)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
        }
        var shim = Arg("--shim") ?? throw new ArgumentException("--shim PATH (libkiln_ui_preview.so)");
        var outDir = Path.GetFullPath(Arg("--out", "preview")!);
        var size = Arg("--size", "1920x1080")!.Split('x');
        int w = int.Parse(size[0]), h = int.Parse(size[1]);
        var scale = float.Parse(Arg("--scale", "1")!, System.Globalization.CultureInfo.InvariantCulture);
        var font = Arg("--font");
        var bold = Arg("--bold-font");
        var colors = Arg("--game-colors");   // the game's UI bundle and its layout (game_colors.py), else the neutral stand-in
        var layout = Arg("--game-layout");
        var only = Arg("--scene");
        var language = Arg("--language");           // Kiln's language (kiln.json ui.language), e.g. zh-CN
        var locales = Arg("--locales");             // the folder of its locale files (a stub translation, outside the tree)
        var fontResource = Arg("--font-resource");  // the game's UiFontResource and its font files (game_fonts.py)
        var fontBlobs = Arg("--font-blobs");
        var gameLanguage = uint.Parse(Arg("--game-language", "0")!, System.Globalization.CultureInfo.InvariantCulture);
        var suffix = Arg("--suffix", $"{w}x{h}" + (scale != 1 ? $"@{scale:0.##}" : ""))!;
        Directory.CreateDirectory(outDir);

        var lib = NativeLibrary.Load(shim);
        _open = (delegate* unmanaged[Cdecl]<int, int, float, byte*, byte*, nint>)NativeLibrary.GetExport(lib, "kiln_preview_open");
        _frame = (delegate* unmanaged[Cdecl]<int, byte*>)NativeLibrary.GetExport(lib, "kiln_preview_frame");
        _key = (delegate* unmanaged[Cdecl]<int, int, void>)NativeLibrary.GetExport(lib, "kiln_preview_key");
        _mouse = (delegate* unmanaged[Cdecl]<float, float, int, void>)NativeLibrary.GetExport(lib, "kiln_preview_mouse");
        _page = (delegate* unmanaged[Cdecl]<int, void>)NativeLibrary.GetExport(lib, "kiln_preview_page");
        if (bold is not null)
        {
            var setBold = (delegate* unmanaged[Cdecl]<byte*, void>)NativeLibrary.GetExport(lib, "kiln_preview_bold_font");
            var b = System.Text.Encoding.UTF8.GetBytes(bold + "\0");
            fixed (byte* p = b) setBold(p);
        }
        if (colors is not null && layout is not null)
        {
            var setColors = (delegate* unmanaged[Cdecl]<byte*, byte*, int>)NativeLibrary.GetExport(lib, "kiln_preview_game_colors");
            var c = System.Text.Encoding.UTF8.GetBytes(colors + "\0");
            var l = System.Text.Encoding.UTF8.GetBytes(layout + "\0");
            fixed (byte* pc = c)
            fixed (byte* pl = l)
                if (setColors(pc, pl) != 0) Console.Error.WriteLine("the game's colours were not read: the game look is its neutral stand-in");
        }
        if (fontResource is not null && fontBlobs is not null)
        {
            var setRes = (delegate* unmanaged[Cdecl]<byte*, byte*, int>)NativeLibrary.GetExport(lib, "kiln_preview_font_resource");
            var r = System.Text.Encoding.UTF8.GetBytes(fontResource + "\0");
            var d = System.Text.Encoding.UTF8.GetBytes(fontBlobs + "\0");
            fixed (byte* pr = r)
            fixed (byte* pd = d)
                if (setRes(pr, pd) != 0) Console.Error.WriteLine("the game's font resource was not read");
        }
        ((delegate* unmanaged[Cdecl]<uint, void>)NativeLibrary.GetExport(lib, "kiln_preview_game_language"))(gameLanguage);
        _atlas = (delegate* unmanaged[Cdecl]<int*, int*, int*, int*, void>)NativeLibrary.GetExport(lib, "kiln_preview_atlas");
        if (locales is not null) KilnText.Directory = Path.GetFullPath(locales);
        var plates = Arg("--plates");  // plates.json: the design's plates (Plates.cs), with the theme's game data or placeholders
        var shellScenes = Arg("--shell-scenes");  // the shell's scenes that are no plate (ShellScenes.cs), drawn the same way
        var navigation = Arg("--check-nav");
        if (plates is not null || shellScenes is not null || navigation is not null) Plates.Prepare(lib, Arg("--theme-data"));
        nint table;
        var fontBytes = System.Text.Encoding.UTF8.GetBytes((font ?? "") + "\0");
        fixed (byte* f = fontBytes) table = _open(w, h, scale, font is null ? null : f, null);

        var work = Path.Combine(outDir, "work");
        KilnPaths.Root = Path.Combine(work, "kiln-root");  // keybinds.json and the like land here, never in the tree
        Directory.CreateDirectory(KilnPaths.Root);
        Backend.Current = new PreviewBackend(table);
        UiNative.ResetForTests();
        UiEngine.EnsureStarted();
        Samples.RegisterExtras();

        if (navigation is not null) return NavigationCheck.Run(work, w, h, navigation);
        if (plates is not null) return Plates.Run(plates, outDir, w, h, only, Arg("--run-id"), Arg("--glyphs"));
        if (shellScenes is not null) return ShellScenes.Run(shellScenes, outDir, w, h, Arg("--glyphs"));
        Plates.SetInput(lib, Arg("--glyphs") ?? "keyboard");
        if (only is "checks") return RenderChecks(outDir, suffix, w, h);
        if (args.Contains("--check-z")) return CheckZ(lib, Path.Combine(work, "check-z"));
        if (args.Contains("--check-text"))
            return Math.Max(CheckText(lib, Path.Combine(work, "check-text"), w, h, "text"), CheckText(lib, Path.Combine(work, "check-textarea"), w, h, "textarea"));

        var rendered = 0;
        foreach (var scene in Scenes.All)
        {
            if (only is not null && only != "all" && !scene.Name.Equals(only, StringComparison.OrdinalIgnoreCase)) continue;
            if (scene.OnlyAt is { } at && at != suffix && only is null) continue;
            if (suffix is "3440x1440" or "1920x1200" && !scene.GamePage && only is null) continue;  // these sizes are for the game page
            var root = Path.Combine(work, scene.Name);
            if (Directory.Exists(root)) Directory.Delete(root, true);
            var kilnMods = scene.Build(root);
            ModCatalog.Sources = () => new CatalogSources
            {
                KilnRoot = Path.Combine(root, "kiln"), KilnMods = () => kilnMods, Side = "client", ProcessStartUtc = DateTime.UtcNow.AddMinutes(-5),
            };
            ModCatalog.WaitForSnapshot();
            var look = scene.Look ?? LookSettings.Default;
            PlayerLook.Use(language is null ? look : look with { Language = language });  // the player's look (and language) of this scene
            GraphicsTools.Use(scene.Graphics ?? GraphicsSettings.Default);  // Kiln's graphics settings of this scene
            if (scene.Graphics?.Upscaler == UpscalerChoice.Amd) PreviewVendorFiles(Path.Combine(root, "kiln"), "amd");  // AMD's files are there
            VendorFiles.ResetForTests();  // this scene's folder, looked at afresh
            VendorFiles.RootOverride = Path.Combine(root, "kiln");
            Samples.Windows(scene.Windows);
            var page = ModManagerHost.Page;
            page.Section = scene.Section;
            page.Filter = scene.Filter;
            page.Search = scene.Search;
            page.Selected = scene.Selected;
            ModManagerHost.ResetForTests();
            GamePageHost.ResetForTests();
            // the game page: kiln.ui says the game shows it; the Kiln menu itself is not "open" (the stand-alone host)
            _page(scene.GamePage ? (scene.Bright ? 2 : 1) : 0);
            var menu = scene.GamePage || scene.Windows ? 0 : 1;
            byte* px = null;
            for (var i = 0; i < 4; i++) px = _frame(menu);
            Thread.Sleep(250);  // the game font loads on a worker (style.cpp), as in the game
            for (var i = 0; i < 4; i++) px = _frame(menu);
            if (language is not null && KilnText.NeedsGlyphs(language))
            {
                // the language group's font loads on a worker too; Kiln's texts stay English until it joined the atlas
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (KilnText.Gated && sw.ElapsedMilliseconds < 60000)
                {
                    px = _frame(menu);
                    Thread.Sleep(20);
                }
                var ready = sw.ElapsedMilliseconds;
                sw.Restart();
                px = _frame(menu);  // the first frame in the language: its glyphs are made as they are drawn
                Console.WriteLine($"{scene.Name}: {language} glyphs ready after {ready} ms{(KilnText.Gated ? " (NOT READY: English)" : "")}; " +
                                  $"first frame in it {sw.ElapsedMilliseconds} ms; {Atlas()}");
                // the mod list's sentences are made in the language of its read: read again in this one
                for (var n = 0; n < 250 && ModCatalog.Snapshot(TimeSpan.FromHours(1)).Generation is { } g && g != KilnText.Generation; n++)
                {
                    px = _frame(menu);
                    Thread.Sleep(20);
                }
                for (var i = 0; i < 3; i++) px = _frame(menu);
            }
            foreach (var (key, times) in scene.Keys)
                for (var t = 0; t < times; t++)
                {
                    _key(key, 1);
                    _frame(menu);
                    _key(key, 0);
                    _frame(menu);
                }
            for (var i = 0; i < 3; i++) px = _frame(menu);
            var file = Path.Combine(outDir, $"{scene.Name}{(language is null ? "" : "-" + language)}-{suffix}.png");
            WritePng(file, px, w, h);
            Console.WriteLine($"{file}  ({ModCatalog.Snapshot(TimeSpan.FromHours(1)).Mods.Count} mods; {Atlas()})");
            if (scene.Summary) File.WriteAllText(Path.ChangeExtension(file, ".txt"), ModCatalog.Summary(ModCatalog.Snapshot(TimeSpan.FromHours(1))));
            rendered++;
        }
        return rendered > 0 ? 0 : 1;
    }

    // The z-order the page leaves other windows in (managed-ui F11): a window opened over the stand-alone page (kiln-set's
    // SET tools window is an ordinary one) must stay in front when the player clicks the page beside it. Prints the
    // front-most window before and after the click; exit 0 when the window stayed in front.
    private static int CheckZ(nint lib, string root)
    {
        var front = (delegate* unmanaged[Cdecl]<byte*, int, int>)NativeLibrary.GetExport(lib, "kiln_preview_front_window");
        string Front()
        {
            var buf = stackalloc byte[256];
            return front(buf, 256) != 0 ? System.Text.Encoding.UTF8.GetString(buf, new ReadOnlySpan<byte>(buf, 256).IndexOf((byte)0)) : "";
        }
        if (Directory.Exists(root)) Directory.Delete(root, true);
        var kilnMods = Scenes.All[0].Build(root);
        ModCatalog.Sources = () => new CatalogSources { KilnRoot = Path.Combine(root, "kiln"), KilnMods = () => kilnMods, Side = "client" };
        ModCatalog.WaitForSnapshot();
        _page(0);
        for (var i = 0; i < 4; i++) _frame(1);
        var tools = Ui.Window("Shrouded Engine Tweaks", ui => ui.Text("SET tools stand-in"), new UiWindowOptions { Width = 500, Height = 300, Position = (0.75f, 0.3f) });
        for (var i = 0; i < 3; i++) _frame(1);
        var before = Front();
        _mouse(300, 900, 0);
        _frame(1);
        _mouse(300, 900, 1);  // a click on the page, beside the window
        _frame(1);
        _mouse(300, 900, 0);
        for (var i = 0; i < 3; i++) _frame(1);
        var after = Front();
        tools.Dispose();
        Console.WriteLine($"front before the click: {before}");
        Console.WriteLine($"front after the click:  {after}");
        var ok = after.StartsWith("Shrouded Engine Tweaks", StringComparison.Ordinal);

        // a mod's full-screen screen open first (managed-ui R6): the menu opened over it must be in front of it, or it is open
        // but cannot be seen (and Escape closes the unseen menu first)
        for (var i = 0; i < 3; i++) _frame(0);  // the menu closed
        var screen = Ui.Screen("A mod's screen", ui => ui.Text("a full-screen mod screen"), new UiScreenOptions { FullScreen = true });
        screen.Open();
        for (var i = 0; i < 3; i++) _frame(0);
        var under = Front();
        for (var i = 0; i < 3; i++) _frame(1);  // the menu key
        var menu = Front();
        screen.Dispose();
        Console.WriteLine($"front with a full-screen screen open: {under}");
        Console.WriteLine($"front after the menu opened over it:  {menu}");
        ok &= menu.Contains("###kiln.menu.main", StringComparison.Ordinal);
        return ok ? 0 : 1;
    }

    // A ShroudForge text setting typed into with the real ImGui (managed-ui R1): ImGui makes its own copy of an active
    // field's text once, when the field becomes active, and then takes the buffer size it is given every frame as its only
    // bound. Clicks into the field, types 3 KB in pieces and checks after every frame that the size ImGui was given still
    // fits its copy. Exit 1 at the first frame where it does not (the next typed bytes would land outside ImGui's buffer).
    private static int CheckText(nint lib, string root, int w, int h, string control)
    {
        Console.WriteLine($"check-text: a {control} setting");
        var chars = (delegate* unmanaged[Cdecl]<byte*, void>)NativeLibrary.GetExport(lib, "kiln_preview_chars");
        var cursor = (delegate* unmanaged[Cdecl]<int>)NativeLibrary.GetExport(lib, "kiln_preview_mouse_cursor");
        var state = (delegate* unmanaged[Cdecl]<int*, int*, int*, int>)NativeLibrary.GetExport(lib, "kiln_preview_text_state");
        if (Directory.Exists(root)) Directory.Delete(root, true);
        var kiln = Path.Combine(root, "kiln");
        var folder = Path.Combine(root, "mods", "notes");
        Directory.CreateDirectory(Path.Combine(kiln, "state"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "mod.json"), """{"id":"notes","name":"Notes","version":"1.0.0","capabilities":["runtime"]}""");
        File.WriteAllText(Path.Combine(folder, "extended.mod.json"), $$"""{ "schemaVersion": 1, "enabled": true, "settings": { "note": { "value": "old", "label": "Note", "control": "{{control}}" } } }""");
        File.WriteAllText(Path.Combine(kiln, "state", "shroudforge.json"), JsonSerializer.Serialize(new { pid = Environment.ProcessId, mode = "hosted", menu = "kiln", modsDir = Path.Combine(root, "mods") }));
        ShroudForgeUi.ResetForTests();
        ShroudForgeUi.Load(folder);
        ModCatalog.Sources = () => new CatalogSources { KilnRoot = kiln, Side = "client" };
        ModCatalog.WaitForSnapshot();
        var page = ModManagerHost.Page;
        page.Section = ModManagerSection.Mods;
        page.Filter = new EngineFilter("shroudforge");
        page.Selected = "shroudforge/notes";
        _page(0);
        for (var i = 0; i < 4; i++) _frame(1);
        // find the field: the details column, where the mouse turns into a text cursor
        float fx = 0, fy = 0;
        for (var y = 150f; y < h - 80 && fy == 0; y += 4)
        {
            _mouse(w * 0.8f, y, 0);
            _frame(1);
            if (cursor() == 1) (fx, fy) = (w * 0.8f, y);
        }
        if (fy == 0)
        {
            Console.WriteLine("check-text: the setting's text field was not found");
            return 2;
        }
        _mouse(fx, fy, 1);
        _frame(1);
        _mouse(fx, fy, 0);
        _frame(1);
        _key(520 /* ImGuiKey_End */, 1);  // the end of the text (a click in a text area puts the cursor where it lands)
        _frame(1);
        _key(520, 0);
        _frame(1);
        int cap, size, len;
        if (state(&cap, &size, &len) == 0)
        {
            Console.WriteLine("check-text: clicking the field did not activate it");
            return 2;
        }
        Console.WriteLine($"check-text: active at y={fy}: ImGui's copy {size} bytes, size given {cap}, text {len}");
        var piece = System.Text.Encoding.UTF8.GetBytes(new string('x', 300) + "\0");
        for (var i = 0; i < 10; i++)
        {
            fixed (byte* p = piece) chars(p);
            _frame(1);
            state(&cap, &size, &len);
            if (cap + 1 > size)
            {
                Console.WriteLine($"check-text: after {(i + 1) * 300} bytes typed ImGui was given a buffer of {cap} bytes for its copy of {size}: " +
                                  $"{len} bytes held, {cap - 1 - len} more accepted, {size - 1 - len} fit");
                return 1;
            }
        }
        Console.WriteLine($"check-text: 3000 bytes typed, ImGui's copy {size} bytes, size given {cap}, text {len}: in bounds");
        // leave the field (Escape: ImGui puts the text back), so the next check starts from a field that is not active
        _key(526 /* ImGuiKey_Escape */, 1);
        _frame(1);
        _key(526, 0);
        _frame(1);
        return len >= 3003 ? 0 : 1;
    }

    /// <summary>A vendor's files in a scene's kiln/vendor/ with the sizes the manifest pins (empty, sparse) and the
    /// launcher's receipt: the Graphics page reads names, sizes and the receipt's component only.</summary>
    private static void PreviewVendorFiles(string kilnRoot, string vendor)
    {
        if (VendorFiles.Of(vendor) is not { } c) return;
        var dir = Directory.CreateDirectory(Path.Combine(kilnRoot, "vendor", c.Vendor, c.Version)).FullName;
        foreach (var (name, size) in c.Files)
        {
            using var f = File.Create(Path.Combine(dir, name));
            f.SetLength(size);
        }
        File.WriteAllText(Path.Combine(dir, VendorFiles.Receipt), $"{{\"format\": 1, \"component\": \"{c.Id}\"}}\n");
    }

    // The guided check runner's screen and HUD line (Kiln.Testing's CheckScreen) drawn from sample state: the list with a
    // check running, a check waiting for its Confirm yes, and the fail note being typed. Only with --scene checks.
    private static int RenderChecks(string outDir, string suffix, int w, int h)
    {
        var now = DateTime.UtcNow;
        foreach (var (name, view, state) in Kiln.Testing.CheckSamples.All(now))
        {
            using var screen = Ui.Screen("Guided checks", ui => Kiln.Testing.CheckScreen.Draw(ui, view, state, _ => { }, now.AddSeconds(5),
                "Keys: list Ctrl+Shift+F5 · pass Ctrl+Shift+F6 · fail Ctrl+Shift+F7 · skip Ctrl+Shift+F8 (Kiln menu, Keys)"),
                new UiScreenOptions { Width = 980, Height = 700, Resizable = true });
            using var hud = Hud.Show("kiln.checks", Kiln.Testing.CheckScreen.HudText(view, "Ctrl+Shift+F6", "Ctrl+Shift+F7", "Ctrl+Shift+F8", "Ctrl+Shift+F5"),
                HudAnchor.TopCenter, new Color(255, 225, 150));
            screen.Open();
            byte* px = null;
            for (var i = 0; i < 4; i++) px = _frame(0);
            Thread.Sleep(250);
            for (var i = 0; i < 6; i++) px = _frame(0);
            var file = Path.Combine(outDir, $"{name}-{suffix}.png");
            WritePng(file, px, w, h);
            Console.WriteLine(file);
            screen.Close();
            _frame(0);
        }
        return 0;
    }

    // PNG: RGB, one IDAT (zlib from .NET), CRCs.
    internal static void WritePng(string path, byte* rgba, int w, int h)
    {
        var raw = new byte[(w * 3 + 1) * h];
        for (var y = 0; y < h; y++)
        {
            var o = y * (w * 3 + 1);
            raw[o] = 0;
            var src = rgba + (long)y * w * 4;
            for (var x = 0; x < w; x++)
            {
                raw[o + 1 + x * 3] = src[x * 4];
                raw[o + 2 + x * 3] = src[x * 4 + 1];
                raw[o + 3 + x * 3] = src[x * 4 + 2];
            }
        }
        using var z = new MemoryStream();
        using (var zs = new ZLibStream(z, CompressionLevel.Optimal, leaveOpen: true)) zs.Write(raw);
        using var fs = File.Create(path);
        fs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = 8;
        ihdr[9] = 2;
        Chunk(fs, "IHDR", ihdr);
        Chunk(fs, "IDAT", z.ToArray());
        Chunk(fs, "IEND", []);
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        var t = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        var crc = Crc(t, data);
        BinaryPrimitives.WriteUInt32BigEndian(len, crc);
        s.Write(len);
    }

    private static uint Crc(byte[] a, byte[] b)
    {
        var c = 0xFFFFFFFFu;
        foreach (var arr in new[] { a, b })
            foreach (var x in arr)
            {
                c ^= x;
                for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
        return c ^ 0xFFFFFFFFu;
    }
}

/// <summary>Bindings and a config page, so the Keys section and a mod's inline settings have something to show.</summary>
internal static class Samples
{
    public static float Range = 24, Speed = 1.25f;
    public static bool Glow = true;

    public static void RegisterExtras()
    {
        KeyBindings.Register("frost-edge.wheel", "F6", null, "Open the frost wheel", "Frost Edge");
        KeyBindings.Register("better-waypoints.place", "Ctrl+B", null, "Place a waypoint here", "Better Waypoints");
        KeyBindings.Register("quick-stack.all", "Q", null, "Stack into nearby chests", "Quick Stack");
        KeyBindings.Register("glider-tweaks.boost", "Shift+Space", null, "Glider boost", "Glider Tweaks");
        Ui.AddConfigPage("frost-edge", ui =>
        {
            ui.Slider("Frost range (m)", ref Range, 4, 64);
            ui.Slider("Projectile speed", ref Speed, 0.5f, 3f);
            ui.Checkbox("Glowing edge", ref Glow);
            ui.Button("Reset to defaults");
        });
        // a sample mod with a theme for its own window, offered to the player too (docs/kiln/ui.md "Looks and themes")
        var mod = HostAccess.CreateContext(new ModInfo("frost-edge", "Frost Edge", "1.4.0", Path.GetTempPath()) { Side = ModSide.Client }, 77,
            Path.GetTempPath());
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try
        {
            Frost = Ui.Themes.Define("frost", new UiThemeSpec
            {
                Name = "Frost",
                Base = UiStyle.Game,
                Roles =
                {
                    [UiThemeRole.WindowBackground] = Color.FromRgba(0x0d1720ff), [UiThemeRole.PanelBackground] = Color.FromRgba(0x1c3242ff),
                    [UiThemeRole.FrameBackground] = Color.FromRgba(0x081018ff), [UiThemeRole.Border] = Color.FromRgba(0x6fb7d9ff),
                    [UiThemeRole.Accent] = Color.FromRgba(0xa6e3ffff), [UiThemeRole.Button] = Color.FromRgba(0x1f4058ff),
                    [UiThemeRole.Header] = Color.FromRgba(0x2c6585ff), [UiThemeRole.Text] = Color.FromRgba(0xe8f6ffff),
                    [UiThemeRole.TextMuted] = Color.FromRgba(0x9fbfd0ff),
                },
                Background = 0.92f,
                Rounding = 6,
                OfferToPlayer = true,
            });
            FrostWindow = Ui.Window("Frost Edge", ui =>
            {
                ui.Text("Frost range");
                ui.Slider("##range", ref Range, 4, 64);
                ui.Checkbox("Glowing edge", ref Glow);
                ui.Separator("This window uses its mod's own theme");
                ui.TextWrapped("Frost Edge gives its window the Frost theme. Kiln's own windows next to it keep the player's look.");
                ui.Button("Apply");
            }, new UiWindowOptions { Width = 420, Height = 300, Position = (0.27f, 0.42f), StartOpen = false, Theme = Frost });
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
        KilnWindow = Ui.Window("Kiln: Console", ui =>
        {
            ui.Text("Kiln's own window, in the player's look");
            var line = "help";
            ui.InputText("##line", ref line, 64);
            ui.SameLine();
            ui.Button("Run");
            ui.Separator();
            ui.TextDisabled("> /devtools status");
            ui.Text("kiln.ui: drawing, 60 fps, overlay 0.4 ms");
            ui.Text(Color.Green, "3 mods loaded, no faults");
            var p = ui.Palette;
            ui.Text(p.Attention, "ui.Palette.Attention for a mod's own drawing");
        }, new UiWindowOptions { Width = 520, Height = 300, Position = (0.68f, 0.42f), StartOpen = false });
    }

    public static UiTheme? Frost;
    private static UiWindow? FrostWindow, KilnWindow;
    private static HudLine? _hud;
    private static bool _toasted;

    /// <summary>The scene's windows with the Kiln menu closed: a mod's themed window, a Kiln window, a HUD line, a toast.</summary>
    public static void Windows(bool on)
    {
        if (FrostWindow is not null) FrostWindow.Open = on;
        if (KilnWindow is not null) KilnWindow.Open = on;
        if (on)
        {
            _hud ??= Hud.Show("preview.hud", "Frost Edge: 3 charges", HudAnchor.TopRight);
            if (!_toasted) Hud.Toast("Kiln: the look follows your setting", ToastKind.Success, 60);
            _toasted = true;
        }
        else if (_hud is not null)
        {
            _hud.Dispose();
            _hud = null;
        }
    }
}

/// <summary>A sample session: the files of a game folder and Kiln's own mod list.</summary>
internal sealed record Scene(string Name, Func<string, IReadOnlyList<KilnModInput>> Build)
{
    public ModManagerSection Section { get; init; } = ModManagerSection.Mods;
    public EngineFilter Filter { get; init; } = EngineFilter.All;
    public string Search { get; init; } = "";
    public string? Selected { get; init; }
    /// <summary>ImGuiKey values pressed after the scene settles (navigation).</summary>
    public (int Key, int Times)[] Keys { get; init; } = [];
    /// <summary>Render only at this size suffix unless named with --scene.</summary>
    public string? OnlyAt { get; init; }
    public bool Summary { get; init; }
    /// <summary>Inside the game's main menu (GamePageHost) instead of the stand-alone page; also rendered at 3440x1440.</summary>
    public bool GamePage { get; init; }
    /// <summary>The game page over a bright, high-contrast stand-in (readability).</summary>
    public bool Bright { get; init; }
    /// <summary>The player's look in this scene (null: the default, the game's).</summary>
    public LookSettings? Look { get; init; }
    /// <summary>The Kiln menu closed: a mod's themed window, a Kiln window, a HUD line and a toast instead.</summary>
    public bool Windows { get; init; }
    /// <summary>Kiln's graphics settings in this scene (null: the defaults, all off).</summary>
    public GraphicsSettings? Graphics { get; init; }
}

internal static class Scenes
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static int Pid => Environment.ProcessId;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static void Write(string path, object o)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(o, Json));
    }

    private static string Folder(string root, params string[] parts)
    {
        var p = Path.Combine([root, .. parts]);
        Directory.CreateDirectory(p);
        return p;
    }

    private static KilnModInput K(string root, string id, string name, string version, ModSide side, ModState state, int index,
        string? error = null, params ModDependency[] deps) =>
        new(id, name, version, Folder(root, "library", "kiln", id, version), side, state, error, deps, index);

    private static object Entry(string root, string kind, string id, string version, bool enabled = true, bool create = true) =>
        new { id, version, path = create ? Folder(root, "library", kind, id, version) : Path.Combine(root, "library", kind, id, version), enabled };

    public static readonly Scene[] All =
    [
        new("typical", Typical) { Selected = "kiln/storage-labels", Summary = true },
        new("typical-emf", Typical) { Filter = new EngineFilter("emf"), Selected = "emf/fishing-plus" },
        new("typical-search", Typical) { Search = "map", OnlyAt = "1920x1080" },
        new("typical-config", Typical) { Selected = "kiln/frost-edge", OnlyAt = "1920x1080" },
        // a side "server" mod in the menu: it waits for the player's own world (not "Not loaded", not "Server only")
        new("typical-hosted", Typical) { Selected = "kiln/kiln-test-helper", OnlyAt = "1920x1080" },
        new("shroudforge-settings", SfSettings) { Filter = new EngineFilter("shroudforge"), Selected = "shroudforge/sf-crafting-essentials", Summary = true },
        new("game-page-shroudforge", SfSettings) { Filter = new EngineFilter("shroudforge"), Selected = "shroudforge/sf-crafting-essentials", GamePage = true },
        new("typical-keys", Typical) { Keys = [(516 /* ImGuiKey_DownArrow */, 3)], OnlyAt = "1920x1080" },
        new("problems", Problems) { Filter = EngineFilter.Attention, Summary = true },
        new("problems-ember", Problems) { Filter = new EngineFilter("ember"), OnlyAt = "1920x1080" },
        new("empty", Empty),
        new("network", Typical) { Section = ModManagerSection.Network, OnlyAt = "1920x1080" },
        new("keys", Typical) { Section = ModManagerSection.Keys, OnlyAt = "1920x1080" },
        new("overlay", Typical) { Section = ModManagerSection.Overlay, OnlyAt = "1920x1080" },
        // Kiln's graphics tools (0.2.0-dev.29.18): the frame cap, DLSS preset K and a custom render scale, the readout on
        new("graphics", Typical)
        {
            Section = ModManagerSection.Graphics, OnlyAt = "1920x1080",
            Graphics = GraphicsSettings.Default with { FpsCap = 60, DlssPreset = "K", DlssScale = DlssScaleMode.Custom, RenderScale = 0.75f, Readout = true },
        },
        new("graphics-per-mode", Typical)
        {
            Section = ModManagerSection.Graphics, OnlyAt = "1920x1080",
            Graphics = GraphicsSettings.Default with { DlssScale = DlssScaleMode.PerMode, PerformanceScale = 0.6f },
        },
        // (phase B) AMD FSR behind the game's FSR 3 (the shim says FSR 4 runs); Intel XeSS without its files
        new("graphics-amd", Typical)
        {
            Section = ModManagerSection.Graphics, OnlyAt = "1920x1080", Graphics = GraphicsSettings.Default with { Upscaler = UpscalerChoice.Amd },
        },
        new("graphics-xess", Typical)
        {
            Section = ModManagerSection.Graphics, OnlyAt = "1920x1080", Graphics = GraphicsSettings.Default with { Upscaler = UpscalerChoice.Xess },
        },
        new("game-page", Typical) { Selected = "kiln/storage-labels", GamePage = true },
        new("game-page-bright", Typical) { Selected = "kiln/storage-labels", GamePage = true, Bright = true },
        new("game-page-problems", Problems) { Filter = EngineFilter.Attention, GamePage = true, OnlyAt = "1920x1080" },
        // the looks of Kiln's UI (0.2.0-dev.29.16, docs/kiln/ui.md "Looks and themes")
        new("look-settings", Typical) { Filter = EngineFilter.Settings, OnlyAt = "1920x1080" },
        new("look-translucent", Typical) { Selected = "kiln/storage-labels", Look = LookSettings.Default with { Look = "translucent", Background = 0.45f }, OnlyAt = "1920x1080" },
        new("look-translucent-settings", Typical) { Filter = EngineFilter.Settings, Look = LookSettings.Default with { Look = "translucent", Background = 0.45f }, OnlyAt = "1920x1080" },
        new("look-kiln", Typical) { Selected = "kiln/storage-labels", Look = LookSettings.Default with { Look = "kiln" }, OnlyAt = "1920x1080" },
        new("look-theme", Typical) { Selected = "kiln/storage-labels", Look = LookSettings.Default with { Look = "theme", Theme = "frost-edge:frost" }, OnlyAt = "1920x1080" },
        new("look-scale", Typical) { Selected = "kiln/storage-labels", Look = LookSettings.Default with { Scale = 1.25f, Opacity = 0.85f }, OnlyAt = "1920x1080" },
        new("look-game-page-translucent", Typical) { Selected = "kiln/storage-labels", GamePage = true, Look = LookSettings.Default with { Look = "translucent", Background = 0.45f }, OnlyAt = "1920x1080" },
        new("look-windows-game", Typical) { Windows = true, OnlyAt = "1920x1080" },
        new("look-windows-translucent", Typical) { Windows = true, Look = LookSettings.Default with { Look = "translucent", Background = 0.45f }, OnlyAt = "1920x1080" },
        new("look-windows-kiln", Typical) { Windows = true, Look = LookSettings.Default with { Look = "kiln" }, OnlyAt = "1920x1080" },
        new("look-windows-theme", Typical) { Windows = true, Look = LookSettings.Default with { Look = "theme", Theme = "frost-edge:frost" }, OnlyAt = "1920x1080" },
    ];

    private static void Boot(string kiln, string profileFile, params object[] plugins) =>
        Write(Path.Combine(kiln, "state", "boot.json"), new
        {
            format = 1, pid = Pid, side = "client", kiln = "0.2.0-dev",
            profile = new { mode = "active", id = "ember-run", name = "Ember run", file = profileFile, missing = Array.Empty<object>() },
            chain = Array.Empty<object>(), plugins,
        });

    private static string SfFixture([System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "..", "schema", "fixtures", "shroudforge", "cases.json"));

    private static IReadOnlyList<KilnModInput> SfSettings(string root)
    {
        var kiln = Folder(root, "kiln");
        var folder = Folder(root, "mods", "crafting");
        var fixtures = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(SfFixture()))!;
        var fixture = fixtures["cases"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "patch-mod")!;
        File.WriteAllText(Path.Combine(folder, "mod.json"), fixture["mod"]!.ToJsonString());
        File.WriteAllText(Path.Combine(folder, "extended.mod.json"), fixture["extended"]!.GetValue<string>());
        ShroudForgeUi.Load(folder);
        Write(Path.Combine(kiln, "state", "shroudforge.json"), new { pid = Pid, mode = "hosted", menu = "kiln", menuKey = "SDL:66", runtime = "running" });
        Write(Path.Combine(root, "shroudforge", "state.json"), new { runtime = new { pid = Pid, running = true, updatedAt = Now / 1000, active = new[] { "sf-crafting-essentials" }, errors = new { } } });
        return [];
    }

    // About 25 mods over five engines: Kiln, EMF, EML, SET, ShroudForge; one failed, one switched off.
    private static IReadOnlyList<KilnModInput> Typical(string root)
    {
        var kiln = Folder(root, "kiln");
        var kilnMods = new List<KilnModInput>
        {
            K(root, "frost-edge", "Frost Edge", "1.4.2", ModSide.Both, ModState.Loaded, 0),
            K(root, "large-watering-can", "Large Watering Can", "1.1.0", ModSide.Both, ModState.Loaded, 1),
            K(root, "better-waypoints", "Better Waypoints", "2.0.1", ModSide.Client, ModState.Loaded, 2),
            K(root, "quick-stack", "Quick Stack", "1.4.0", ModSide.Both, ModState.Loaded, 3),
            K(root, "storage-labels", "Storage Labels", "0.9.3", ModSide.Client, ModState.Failed, -1,
                "Needs Quick Stack 2.0 or newer, but 1.4.0 is installed.", new ModDependency("quick-stack", ">=2.0", false), new ModDependency("kiln", ">=0.2.0", false)),
            K(root, "day-length", "Day Length", "1.0.0", ModSide.Server, ModState.Loaded, 4),
            K(root, "glider-tweaks", "Glider Tweaks", "0.6.0", ModSide.Client, ModState.Loaded, 5, null, new ModDependency("frost-edge", "^1.2", true)),
            K(root, "creative-tools", "Creative Tools", "3.2.0", ModSide.Both, ModState.Loaded, 6),
            K(root, "kiln-test-helper", "Test helper for hosted worlds", "0.1.1", ModSide.Server, ModState.Skipped, -1,
                "side 'server': loads while this client hosts a world"),
        };
        var profileFile = Path.Combine(kiln, "profile.json");
        Write(profileFile, new
        {
            format = 1, id = "ember-run", name = "Ember run", generation = 7,
            mods = new Dictionary<string, object[]>
            {
                ["kiln"] = kilnMods.Select(m => (object)new { id = m.Id, version = m.Version, path = m.Directory }).ToArray(),
                ["emf"] =
                [
                    Entry(root, "emf", "beastmaster", "0.3.3"), Entry(root, "emf", "pet-wheel", "1.0.2"), Entry(root, "emf", "auto-torch", "0.4.0"),
                    Entry(root, "emf", "map-notes", "1.2.0"), Entry(root, "emf", "fishing-plus", "0.2.1", enabled: false),
                ],
                ["eml"] =
                [
                    Entry(root, "eml", "bigger-stacks", "0.1.0"), Entry(root, "eml", "brighter-nights", "1.0.0"),
                    Entry(root, "eml", "lantern-glow", "0.3.0"), Entry(root, "eml", "quiet-bells", "0.1.2"),
                ],
                ["set"] =
                [
                    Entry(root, "set", "sprint-forever", "1.0.0"), Entry(root, "set", "hotbar-plus", "0.5.0"),
                    Entry(root, "set", "fast-travel-anywhere", "2.1.0"), Entry(root, "set", "night-sky", "1.1.0"),
                ],
                ["shroudforge"] =
                [
                    Entry(root, "shroudforge", "sfpkg-core", "1.0.0"), Entry(root, "shroudforge", "shroud-timer", "0.8.0"),
                    Entry(root, "shroudforge", "builders-grid", "1.3.1"),
                ],
            },
        });
        Boot(kiln, profileFile);
        Write(Path.Combine(kiln, "state", "native.json"), new { format = 1, pid = Pid, phase = "boot", mods = Array.Empty<object>() });
        object Emf(string id, string name, string version, string status, string? reason = null) =>
            new { id, name, version, status, reason = reason ?? "", source = "profile", folder = Path.Combine(root, "library", "emf", id, version), side = "client" };
        Write(Path.Combine(kiln, "state", "emf.json"), new
        {
            format = 1, plugin = "kiln-emf", version = "0.1.0", side = "client", steppedAside = false, steppedAsideReason = "", emfIdle = "",
            updatedUnixMs = Now,
            mods = new[]
            {
                Emf("beastmaster", "Beastmaster", "0.3.3", "loaded"), Emf("pet-wheel", "Pet Wheel", "1.0.2", "loaded"),
                Emf("auto-torch", "Auto Torch", "0.4.0", "loaded"), Emf("map-notes", "Map Notes", "1.2.0", "loaded"),
                Emf("fishing-plus", "Fishing Plus", "0.2.1", "disabled", "switched off in the profile"),
            },
        });
        object Eml(string id, string name, string version) =>
            new { id, version, name, source = "profile", path = Path.Combine(root, "library", "eml", id, version), state = "loaded", reason = (string?)null };
        Write(Path.Combine(kiln, "state", "eml.json"), new
        {
            format = 1, pid = Pid, kilnEml = "0.1.0", eml = "0.2.0", phase = "done", patched = 13, error = (string?)null,
            mods = new[] { Eml("bigger-stacks", "Bigger Stacks", "0.1.0"), Eml("brighter-nights", "Brighter Nights", "1.0.0"), Eml("lantern-glow", "Lantern Glow", "0.3.0"), Eml("quiet-bells", "Quiet Bells", "0.1.2") },
        });
        object Set(string id, string name, string version) =>
            new { id, name, version, folder = Path.Combine(root, "shrouded_engine_tweaks", "mods", id), status = "loaded", reason = "" };
        Write(Path.Combine(kiln, "state", "set.json"), new
        {
            format = 1, plugin = "kiln-set", version = "0.2.0", pid = Pid, side = "client", status = "running", steppedAside = false, updatedUnixMs = Now,
            mods = new[] { Set("sprint-forever", "Sprint Forever", "1.0.0"), Set("hotbar-plus", "Hotbar Plus", "0.5.0"), Set("fast-travel-anywhere", "Fast Travel Anywhere", "2.1.0"), Set("night-sky", "Night Sky", "1.1.0") },
        });
        Write(Path.Combine(kiln, "state", "shroudforge.json"), new { format = 1, side = "client", mode = "hosted", reason = "", updated = Now / 1000, modsDir = Path.Combine(root, "mods") });
        foreach (var (id, name) in new[] { ("sfpkg-core", "SF Pack Core"), ("shroud-timer", "Shroud Timer"), ("builders-grid", "Builder's Grid") })
        {
            var version = id == "sfpkg-core" ? "1.0.0" : id == "shroud-timer" ? "0.8.0" : "1.3.1";
            var folder = Path.Combine(root, "library", "shroudforge", id, version);
            Write(Path.Combine(folder, "mod.json"), new { id, name, version });
            Write(Path.Combine(folder, "extended.mod.json"), new { schemaVersion = 1, id, name, enabled = true });
        }
        return kilnMods;
    }

    // Many things wrong at once: failed mods in three engines, a missing folder, an engine that is not installed, Ember's
    // waiting mods, a stale report, a malformed one.
    private static IReadOnlyList<KilnModInput> Problems(string root)
    {
        var kiln = Folder(root, "kiln");
        var kilnMods = new List<KilnModInput>
        {
            K(root, "frost-edge", "Frost Edge", "1.4.2", ModSide.Both, ModState.Loaded, 0),
            K(root, "storage-labels", "Storage Labels", "0.9.3", ModSide.Client, ModState.Failed, -1,
                "Needs Quick Stack 2.0 or newer, but Quick Stack is not installed.", new ModDependency("quick-stack", ">=2.0", false)),
            K(root, "boss-rush", "Boss Rush", "0.2.0", ModSide.Both, ModState.Failed, -1,
                "OnLoad threw System.InvalidOperationException: the creature table has no entry 'fell_ogre_02'. The mod may be made for another game version."),
            K(root, "weather-control", "Weather Control", "1.1.0", ModSide.Both, ModState.Disabled, -1, "Switched off after 5 errors in 10 seconds (NullReferenceException in Tick)."),
        };
        var profileFile = Path.Combine(kiln, "profile.json");
        Write(profileFile, new
        {
            format = 1, id = "ember-run", name = "Ember run", generation = 9,
            mods = new Dictionary<string, object[]>
            {
                ["kiln"] =
                [
                    .. kilnMods.Select(m => (object)new { id = m.Id, version = m.Version, path = m.Directory }),
                    Entry(root, "kiln", "lost-mod", "1.0.0", create: false),
                ],
                ["emf"] = [Entry(root, "emf", "beastmaster", "0.3.3"), Entry(root, "emf", "pet-wheel", "1.0.2")],
                ["shroudforge"] = [Entry(root, "shroudforge", "shroud-timer", "0.8.0")],
                ["ember"] = [Entry(root, "ember", "server-motd", "0.1.0"), Entry(root, "ember", "vote-kick", "0.2.0")],
                ["greeneye"] = [Entry(root, "greeneye", "fps-unlock", "2.0.0")],
                ["flame"] = [Entry(root, "flame", "lantern-flame", "1.0.0")],
            },
        });
        Write(Path.Combine(kiln, "state", "boot.json"), new
        {
            format = 1, pid = Pid, side = "client", kiln = "0.2.0-dev",
            profile = new
            {
                mode = "active", id = "ember-run", name = "Ember run", file = profileFile,
                missing = new[] { new { kind = "kiln", id = "lost-mod", path = Path.Combine(root, "library", "kiln", "lost-mod", "1.0.0") } },
            },
            chain = new[] { new { path = Path.Combine(root, "old-fps-fix.dll"), source = "chain", status = "missing", detail = "", error = "the file is not there" } },
            plugins = new[] { new { id = "kiln-emf", file = "kiln-emf.dll", status = "loaded", error = (string?)null } },
        });
        Write(Path.Combine(kiln, "state", "emf.json"), new
        {
            format = 1, plugin = "kiln-emf", steppedAside = false, steppedAsideReason = "", emfIdle = "", updatedUnixMs = Now,
            mods = new object[]
            {
                new { id = "beastmaster", name = "Beastmaster", version = "0.3.3", status = "rejected", reason = "needs EMF API 29, this is 27: update Kiln" },
                new { id = "pet-wheel", name = "Pet Wheel", version = "1.0.2", status = "loaded", reason = "" },
            },
        });
        Write(Path.Combine(kiln, "state", "shroudforge.json"), new { format = 1, mode = "not-installed", reason = "no ShroudForge runtime found", updated = Now / 1000 });
        Write(Path.Combine(kiln, "state", "ember.json"), new
        {
            format = 1, plugin = "kiln-ember", abi = (object?)null, steppedAside = false, updatedUnixMs = Now,
            mods = new[] { new { id = "server-motd", status = "waiting-for-abi", reason = "" }, new { id = "vote-kick", status = "waiting-for-abi", reason = "" } },
        });
        // a report from yesterday's start, and one cut off mid-write
        Write(Path.Combine(kiln, "state", "greeneye.json"), new { format = 1, updatedUnixMs = Now - 86_400_000, mods = new[] { new { id = "fps-unlock", status = "loaded" } } });
        File.WriteAllText(Path.Combine(kiln, "state", "flame.json"), "{\"format\": 1, \"mods\": [{\"id\": \"lantern-fl");
        return kilnMods;
    }

    private static IReadOnlyList<KilnModInput> Empty(string root)
    {
        var kiln = Folder(root, "kiln");
        var profileFile = Path.Combine(kiln, "profile.json");
        Write(profileFile, new { format = 1, id = "vanilla", name = "Vanilla", generation = 1, mods = new { } });
        Boot(kiln, profileFile);
        return [];
    }
}
