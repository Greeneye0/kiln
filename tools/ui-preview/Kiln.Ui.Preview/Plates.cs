// SPDX-License-Identifier: MIT
// The visual gate's renders (tools/ui-preview/README.md "Plates"): one scene per plate of the approved design
// (tools/ui-preview/plates.json), drawn by Kiln.Ui's real code and the real kiln.ui.theme / kiln.ui.widgets through the
// shim, over the render harness's stand-in for the game (the local game's UI data, or placeholders). Each plate writes
// <id>.png at the plate's size and <id>.status.json: which of its regions the scene could draw with code that exists
// (a region whose code does not exist yet is "not implemented" and is reported, never failed). compare.py scores them.
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln.UiPreview;

internal sealed record PlateRegion(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("rect")] float[] Rect,
    [property: JsonPropertyName("owner")] string Owner);

internal sealed record PlateSpec(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("scene")] string Scene,
    [property: JsonPropertyName("size")] int[] Size,
    [property: JsonPropertyName("regions")] PlateRegion[] Regions)
{
    /// <summary>Pixels per UI unit the plate is drawn at (null: the game's rule for the window size).</summary>
    [JsonPropertyName("ui_scale")] public float? UiScale { get; init; }
    [JsonPropertyName("what")] public string What { get; init; } = "";
    /// <summary>The input the widgets see while the plate is drawn: keyboard (default), xbox, playstation or switch (a pad
    /// with those glyphs). preview.sh --glyphs overrides it for every plate.</summary>
    [JsonPropertyName("input")] public string? Input { get; init; }
}

internal sealed record PlateConfig([property: JsonPropertyName("plates")] PlateSpec[] Plates)
{
    [JsonPropertyName("mock_dir")] public string MockDir { get; init; } = "";
}

/// <summary>One plate's scene while it runs: its size, its work folder, what it could not draw, the frame loop.</summary>
internal sealed unsafe class PlateRun(PlateSpec spec, string work, int w, int h, string mockDir) : IDisposable
{
    public PlateSpec Spec { get; } = spec;
    public string Work { get; } = work;
    public int W { get; } = w;
    public int H { get; } = h;
    /// <summary>The mock's folder (its icons/ are the sample mods' icons; outside the tree), "" when absent.</summary>
    public string MockDir { get; } = Directory.Exists(mockDir) ? mockDir : "";
    public bool Menu { get; set; }
    public byte* Pixels { get; set; }
    public readonly Dictionary<string, string> Missing = new(StringComparer.Ordinal);
    public readonly List<string> Notes = [];
    public readonly List<IDisposable> Owned = [];

    /// <summary>A region the scene cannot draw with code that exists yet: reported as not implemented, never scored as a failure.</summary>
    public void NotImplemented(string region, string why)
    {
        if (Spec.Regions.Any(r => r.Name == region)) Missing.TryAdd(region, why);
        else Notes.Add($"(no region {region}) {why}");
    }

    /// <summary>Every region not implemented (<paramref name="except"/> left as they are).</summary>
    public void NotImplementedAll(string why, params string[] except)
    {
        foreach (var r in Spec.Regions)
            if (!except.Contains(r.Name)) Missing.TryAdd(r.Name, why);
    }

    public PlateRegion Region(string name) => Spec.Regions.First(r => r.Name == name);

    /// <summary>One frame of the overlay (the Kiln menu open when <see cref="Menu"/>).</summary>
    public byte* Frame() => Pixels = Plates.FrameFn(Menu ? 1 : 0);

    /// <summary>Frames until the theme's game data (fonts, art) is in and the scene settled; the last frame is the picture.</summary>
    public byte* Settle(int extra = 3)
    {
        for (var i = 0; i < 4; i++) Frame();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Plates.Ready() == 0 && sw.ElapsedMilliseconds < 20000)
        {
            Frame();
            Thread.Sleep(5);
        }
        if (Plates.Ready() == 0) Notes.Add("the theme's game data was still loading after 20 s");
        Thread.Sleep(250);  // style.cpp loads the game's faces on a worker, as in the game
        for (var i = 0; i < 4 + extra; i++) Frame();
        return Pixels;
    }

    public void Dispose()
    {
        foreach (var d in Owned) d.Dispose();
        Owned.Clear();
    }
}

internal static unsafe class Plates
{
    public static nint Lib;
    public static delegate* unmanaged[Cdecl]<int, byte*> FrameFn;
    public static delegate* unmanaged[Cdecl]<int, int, void> Key;
    public static delegate* unmanaged[Cdecl]<float, float, int, void> Mouse;
    public static delegate* unmanaged[Cdecl]<int, void> Page;
    /// <summary>kiln_preview_widgets_specimen (state 0 none, 1 hover, 2 pressed, 3 focused; open); null on a shim without it.</summary>
    public static delegate* unmanaged[Cdecl]<int, int, int> Specimen;
    private static delegate* unmanaged[Cdecl]<byte*, nint> _service;
    private static delegate* unmanaged[Cdecl]<int> _ready;

    private static nint Export(string name) => NativeLibrary.GetExport(Lib, name);

    internal static bool Focused(string id)
    {
        var focus = (delegate* unmanaged[Cdecl]<byte*, int>)Export("kiln_preview_focused");
        fixed (byte* p = System.Text.Encoding.UTF8.GetBytes(id + "\0")) return focus(p) != 0;
    }

    /// <summary>What <see cref="Ui.MenuOpen"/> answers from now on (the shim says open until told otherwise).</summary>
    public static void MenuStatus(bool open) => ((delegate* unmanaged[Cdecl]<int, void>)Export("kiln_preview_menu_status"))(open ? 1 : 0);

    /// <summary>The theme's game data, before kiln_preview_open: game_ui_data.py's folder, or null for the placeholders.</summary>
    public static void Prepare(nint lib, string? themeData)
    {
        Lib = lib;
        _service = (delegate* unmanaged[Cdecl]<byte*, nint>)Export("kiln_preview_service");
        _ready = (delegate* unmanaged[Cdecl]<int>)Export("kiln_preview_theme_ready");
        FrameFn = (delegate* unmanaged[Cdecl]<int, byte*>)Export("kiln_preview_frame");
        Key = (delegate* unmanaged[Cdecl]<int, int, void>)Export("kiln_preview_key");
        Mouse = (delegate* unmanaged[Cdecl]<float, float, int, void>)Export("kiln_preview_mouse");
        Page = (delegate* unmanaged[Cdecl]<int, void>)Export("kiln_preview_page");
        Specimen = NativeLibrary.TryGetExport(lib, "kiln_preview_widgets_specimen", out var specimen)
            ? (delegate* unmanaged[Cdecl]<int, int, int>)specimen : null;
        var data = (delegate* unmanaged[Cdecl]<byte*, int>)Export("kiln_preview_theme_data");
        var b = System.Text.Encoding.UTF8.GetBytes((themeData ?? "") + "\0");
        int game;
        fixed (byte* p = b) game = data(themeData is null ? null : p);
        Console.WriteLine($"plates: the theme's game data from {(game == 1 ? "the local game" : "the render harness's placeholders")}");
    }

    /// <summary>kiln.ui.theme, kiln.ui.widgets and the harness's game services, as the shim serves them (0: none).</summary>
    public static nint Service(string name, uint minVersion)
    {
        if (_service == null) return 0;
        var b = System.Text.Encoding.UTF8.GetBytes(name + "\0");
        fixed (byte* p = b) return _service(p);
    }

    public static int Ready() => _ready == null ? 1 : _ready();

    /// <summary>The input the widgets see (the shim's kiln.ui.widgets input snapshot): "keyboard" (keyboard and mouse), or a
    /// pad with "xbox", "playstation" or "switch" glyphs.</summary>
    public static void SetInput(nint lib, string input)
    {
        var (device, glyphs) = input switch
        {
            "keyboard" => (0u, 0u), "xbox" => (1u, 1u), "playstation" => (1u, 2u), "switch" => (1u, 3u),
            _ => throw new ArgumentException($"input \"{input}\": keyboard, xbox, playstation or switch"),
        };
        var f = (delegate* unmanaged[Cdecl]<uint, uint, int>)NativeLibrary.GetExport(lib, "kiln_preview_input");
        if (f(device, glyphs) != 0) throw new ArgumentException($"the shim refused input {input}");
    }

    private static string ThemeStatus()
    {
        var f = (delegate* unmanaged[Cdecl]<byte*, int, int>)Export("kiln_preview_theme_status");
        var buf = stackalloc byte[16384];  // with the art paths asked and not resolved (art_unresolved)
        var n = f(buf, 16384);
        return System.Text.Encoding.UTF8.GetString(buf, Math.Clamp(n, 0, 16383));
    }

    /// <summary>A plate id names files and the plate's work folder (deleted and rewritten each run): a plain name only.</summary>
    internal static bool SafeId(string? id) =>
        id is { Length: > 0 and <= 64 } && char.IsAsciiLetterOrDigit(id[0]) && !id.Contains("..", StringComparison.Ordinal)
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    /// <summary>Renders the plates of plates.json at this size (or the one named) into outDir. 0: at least one rendered.
    /// <paramref name="runId"/> goes into every status.json, so compare.py can tell this run's pictures from older ones.</summary>
    public static int Run(string config, string outDir, int w, int h, string? only, string? runId, string? glyphs)
    {
        var cfg = JsonSerializer.Deserialize<PlateConfig>(File.ReadAllText(config)) ?? throw new InvalidDataException(config);
        if (cfg.Plates.FirstOrDefault(p => !SafeId(p.Id)) is { } bad)
            throw new InvalidDataException($"{config}: plate id \"{bad.Id}\" is not a plain name (letters, digits, '.', '_', '-')");
        if (PlateScenes.Problems(cfg.Plates.Select(p => p.Scene)) is { Count: > 0 } problems)
        {
            foreach (var p in problems) Console.Error.WriteLine($"plates: {p}");
            return 1;
        }
        var mock = Environment.GetEnvironmentVariable("KILN_UI_MOCK") is { Length: > 0 } m ? m : cfg.MockDir;
        Directory.CreateDirectory(outDir);
        var works = Path.GetFullPath(Path.Combine(outDir, "work"));
        var rendered = 0;
        foreach (var spec in cfg.Plates)
        {
            if (spec.Size[0] != w || spec.Size[1] != h) continue;
            if (only is not null && only != "all" && only != spec.Id && only != spec.Scene && !spec.Id.StartsWith(only + "-", StringComparison.Ordinal)) continue;
            var work = Path.GetFullPath(Path.Combine(works, spec.Id));
            if (Path.GetDirectoryName(work) != works) throw new InvalidDataException($"plate {spec.Id}: work folder {work} is outside {works}");
            if (Directory.Exists(work)) Directory.Delete(work, true);
            Directory.CreateDirectory(work);
            using var run = new PlateRun(spec, work, w, h, mock);
            string state;
            string? failure = null;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var input = glyphs ?? spec.Input ?? "keyboard";
            try
            {
                Reset(spec);
                SetInput(Lib, input);
                if (!PlateScenes.All.TryGetValue(spec.Scene, out var scene))
                {
                    run.NotImplementedAll($"no scene \"{spec.Scene}\" in PlateScenes.All");
                    run.Settle();
                }
                else scene(run);
                state = run.Missing.Count == 0 ? "implemented" : run.Missing.Count == spec.Regions.Length ? "not implemented" : "partial";
            }
            catch (Exception e)
            {
                failure = e.ToString();
                state = "failed";
                Console.Error.WriteLine($"plates: {spec.Id} failed: {e.Message}");
                if (run.Pixels == null) run.Frame();
            }
            var png = Path.Combine(outDir, spec.Id + ".png");
            Program.WritePng(png, run.Pixels, w, h);
            var status = new Dictionary<string, object?>
            {
                ["id"] = spec.Id, ["scene"] = spec.Scene, ["run"] = runId, ["drawn_by"] = PlateScenes.DrawnBy(spec.Scene), ["input"] = input, ["size"] = new[] { w, h }, ["state"] = state, ["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1),
                ["regions"] = spec.Regions.ToDictionary(r => r.Name, r => run.Missing.TryGetValue(r.Name, out var why)
                    ? new { implemented = false, why } : new { implemented = true, why = "" }),
                ["notes"] = run.Notes, ["failure"] = failure, ["theme"] = JsonDocument.Parse(ThemeStatus()).RootElement,
            };
            File.WriteAllText(Path.Combine(outDir, spec.Id + ".status.json"), JsonSerializer.Serialize(status, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"{png}  ({state}{(run.Missing.Count > 0 ? $", {run.Missing.Count} of {spec.Regions.Length} regions not implemented" : "")}, {sw.Elapsed.TotalSeconds:0.0} s)");
            rendered++;
        }
        return rendered > 0 ? 0 : 1;
    }

    /// <summary>Between plates: the menu's page, the player's look and the input back to their defaults.</summary>
    internal static void Reset(PlateSpec spec)
    {
        Mouse(-1000, -1000, 0);
        Page(0);
        ModManagerHost.ResetForTests();
        GamePageHost.ResetForTests();
        var look = LookSettings.Default;
        if (spec.UiScale is { } want)
        {
            // the plate's pixels per unit: the player's size over the game's rule (min(w / 1920, h / 1080))
            var ppu = Math.Min(spec.Size[0] / 1920f, spec.Size[1] / 1080f);
            look = look with { Scale = want / ppu };
        }
        PlayerLook.Use(look);
        UiGameLook.SetPlayer(1, false, false);
    }
}
