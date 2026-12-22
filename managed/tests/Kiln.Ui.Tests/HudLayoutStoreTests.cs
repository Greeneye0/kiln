// SPDX-License-Identifier: MIT
using Kiln.FakeUi;
using Xunit;

namespace Kiln.HudLayoutTests;

[Collection(UiSerial.Name)]
public sealed class HudLayoutStoreTests : IDisposable
{
    private readonly string _previous = KilnPaths.Config;
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly string _root = Directory.CreateTempSubdirectory("kiln-hud-").FullName;
    private static readonly HudPanelKey A = new("mod", "panel"), B = new("Mod", "panel");
    private static readonly HudPanelLayout Layout = new(HudAnchor.BottomRight, -48, -72.25f, 1.75f, true);
    private string FilePath => Path.Combine(_root, HudLayouts.FileName);

    public HudLayoutStoreTests()
    {
        Backend.Current = new FakeUiTable.Backend();
        KilnPaths.Config = _root;
        Restart();
    }

    private static void Restart()
    {
        HudLayouts.ResetForTests();
        HudLayouts.Debounce = TimeSpan.FromHours(1);
        HudLayouts.Load();
    }

    public void Dispose()
    {
        HudLayouts.ResetForTests();
        KilnPaths.Config = _previous == Path.Combine(KilnPaths.Root, "config") ? null! : _previous;
        Backend.Current = _backend;
        Directory.Delete(_root, true);
    }

    [Fact]
    public void The_hud_layout_mod_can_own_its_own_config_file()
    {
        string modConfig = Path.Combine(_root, "hud-layout.json");
        const string config = """{"version":1,"mods":{},"customSetting":true}""";
        File.WriteAllText(modConfig, config);
        Restart();
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Layout });
        HudLayouts.Flush();
        Restart();
        Assert.Equal(config, File.ReadAllText(modConfig));
        Assert.Equal(Layout, HudLayouts.Read(A));
    }

    [Fact]
    public void Accepted_edits_coalesce_and_reset_only_removes_the_selected_owner()
    {
        var legacy = Path.Combine(_root, "ui-placement.json");
        File.WriteAllText(legacy, "leave these windows alone");
        var group = new HudPanelKey("@kiln", "hud-lines-TopLeft");
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Layout, [B] = Layout, [group] = Layout });
        var moved = Layout with { Hidden = false, OffsetX = -99 };
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = moved });
        HudLayouts.Load();
        Assert.Equal(moved, HudLayouts.Read(A));
        Assert.False(File.Exists(FilePath));
        HudLayouts.Flush();
        Restart();
        Assert.Equal(moved, HudLayouts.Read(A));
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = null });
        HudLayouts.Flush();
        Restart();
        Assert.Null(HudLayouts.Read(A));
        Assert.Equal(Layout, HudLayouts.Read(B));
        Assert.Equal(Layout, HudLayouts.Read(group));
        Assert.Equal("leave these windows alone", File.ReadAllText(legacy));
    }

    [Fact]
    public void Changing_profile_separates_pending_edits_and_cannot_leak_the_old_cache()
    {
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Layout });
        KilnPaths.Config = Path.Combine(_root, "second");
        Assert.Null(HudLayouts.Read(A));
        HudLayouts.Load();
        Assert.Null(HudLayouts.Read(A));
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [B] = Layout });
        KilnPaths.Config = _root;
        HudLayouts.Load();
        Assert.Equal(Layout, HudLayouts.Read(A));
        Assert.Null(HudLayouts.Read(B));
        KilnPaths.Config = Path.Combine(_root, "second");
        HudLayouts.Load();
        Assert.Equal(Layout, HudLayouts.Read(B));
        Assert.Null(HudLayouts.Read(A));
    }

    [Fact]
    public void A_failed_save_at_profile_switch_is_retried_only_for_the_original_profile()
    {
        Directory.CreateDirectory(FilePath);
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Layout });
        KilnPaths.Config = Path.Combine(_root, "second");
        HudLayouts.Load();
        Assert.Null(HudLayouts.Read(A));
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [B] = Layout });
        Directory.Delete(FilePath);
        KilnPaths.Config = _root;
        HudLayouts.Load();
        Assert.Null(HudLayouts.Read(B));
        Assert.Equal(Layout, HudLayouts.Read(A));
        HudLayouts.Flush();
        Restart();
        Assert.Equal(Layout, HudLayouts.Read(A));
        KilnPaths.Config = Path.Combine(_root, "second");
        HudLayouts.Load();
        Assert.Null(HudLayouts.Read(A));
        Assert.Equal(Layout, HudLayouts.Read(B));
    }

    [Theory]
    [InlineData(false, """{"version":2,"mods":{"future":{}}}""")]
    [InlineData(true, """{"version":2,"mods":{"future":{}}}""")]
    [InlineData(true, "{")]
    public void A_delayed_flush_preserves_an_unreadable_replacement(bool existing, string replacement)
    {
        if (existing)
        {
            HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [B] = Layout });
            HudLayouts.Flush();
        }
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Layout });
        File.WriteAllText(FilePath, replacement);
        HudLayouts.Flush();
        Assert.Equal(replacement, File.ReadAllText(FilePath));
        Assert.Equal(Layout, HudLayouts.Read(A));
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = null });
        HudLayouts.Flush();
        Assert.Null(HudLayouts.Read(A));
        Assert.Equal(replacement, File.ReadAllText(FilePath));
        Assert.Single(Directory.GetFiles(_root));
        File.Delete(FilePath);
        Restart();
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Layout });
        HudLayouts.Flush();
        Restart();
        Assert.Equal(Layout, HudLayouts.Read(A));
    }

    [Fact]
    public void A_delayed_save_keeps_other_panels_from_a_newer_compatible_file()
    {
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Layout });
        HudLayouts.Flush();
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = null });
        File.WriteAllText(FilePath, """
            {"version":1,"mods":{
              "mod":{"panel":{"anchor":"Center","offsetX":0,"offsetY":0,"scale":1,"hidden":false}},
              "Mod":{"panel":{"anchor":"BottomRight","offsetX":-48,"offsetY":-72.25,"scale":1.75,"hidden":true}}
            }}
            """);
        HudLayouts.Flush();
        Restart();
        Assert.Null(HudLayouts.Read(A));
        Assert.Equal(Layout, HudLayouts.Read(B));
    }

    private sealed class CallbackBackend(Action warning) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text)
        {
            if (level == LogLevel.Warn) warning();
        }
    }

    [Fact]
    public void An_edit_reentering_from_a_load_warning_sees_the_new_profile()
    {
        File.WriteAllText(FilePath, "{");
        Backend.Current = new CallbackBackend(() =>
            HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Layout }));
        Restart();
        Assert.Equal(Layout, HudLayouts.Read(A));
        Assert.Equal("{", File.ReadAllText(FilePath));
    }

    [Fact]
    public void A_reentrant_retry_warns_once_and_preserves_the_newest_edit()
    {
        int warnings = 0;
        var latest = Layout with { OffsetX = -20 };
        Backend.Current = new CallbackBackend(() =>
        {
            if (++warnings != 1) return;
            HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = latest });
            HudLayouts.Flush();
        });
        Directory.CreateDirectory(FilePath);
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Layout });
        HudLayouts.Flush();
        Assert.Equal(1, warnings);
        Directory.Delete(FilePath);
        HudLayouts.Flush();
        Restart();
        Assert.Equal(latest, HudLayouts.Read(A));
    }

    [Fact]
    public void Invalid_batch_rolls_back_and_keys_cannot_alias()
    {
        Assert.True(HudLayouts.ValidId("a/b😀"));
        foreach (var id in new[] { "", " ", "x\n", "x\ud800", new string('x', 257) })
        {
            Assert.False(HudLayouts.ValidId(id));
            Assert.ThrowsAny<ArgumentException>(() => HudLayouts.Write(
                new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Layout, [new("mod", id)] = Layout }));
        }
        Assert.ThrowsAny<ArgumentException>(() => HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?>
            { [A] = Layout, [B] = Layout with { Scale = float.NaN } }));
        Assert.Null(HudLayouts.Read(A));
        HudLayouts.Flush();
        Assert.False(File.Exists(FilePath));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"version":2,"mods":{"future":{}}}""")]
    [InlineData("""{"version":1,"mods":[]}""")]
    public void Unknown_or_unreadable_profile_survives_an_edit(string original)
    {
        File.WriteAllText(FilePath, original);
        Restart();
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Layout });
        Assert.Equal(Layout, HudLayouts.Read(A));
        HudLayouts.Flush();
        Assert.Equal(original, File.ReadAllText(FilePath));
    }

    [Fact]
    public void A_bad_panel_does_not_discard_valid_siblings()
    {
        File.WriteAllText(FilePath, """
            {"version":1,"mods":{"mod":{
              "bad":{"anchor":"TopLeft","offsetX":1e99,"offsetY":2,"scale":1,"hidden":true},
              "unknown":{"anchor":"999","offsetX":0,"offsetY":2,"scale":1,"hidden":true},
              "zero":{"anchor":"Center","offsetX":1,"offsetY":2,"scale":0,"hidden":false},
              "panel":{"anchor":"BottomRight","offsetX":-48,"offsetY":-72.25,"scale":1.75,"hidden":true}
            }}}
            """);
        Restart();
        Assert.Equal(Layout, HudLayouts.Read(A));
        foreach (var id in new[] { "bad", "unknown", "zero" }) Assert.Null(HudLayouts.Read(new("mod", id)));
    }

    [Fact]
    public void Broken_unicode_ids_and_anchors_do_not_hide_other_owners()
    {
        File.WriteAllText(FilePath, """
            {"version":1,"mods":{
              "bad\ud800":{"unicode":{}},
              "mod":{
                "\udc00":{"anchor":"Center","offsetX":0,"offsetY":1,"scale":1,"hidden":true},
                "broken":{"anchor":"\ud800","offsetX":1,"offsetY":2,"scale":1,"hidden":true},
                "panel":{"anchor":"BottomRight","offsetX":-48,"offsetY":-72.25,"scale":1.75,"hidden":true}
              }
            }}
            """);
        Restart();
        Assert.Null(HudLayouts.Read(new("mod", "broken")));
        Assert.Null(HudLayouts.Read(new("mod", "\ufffd")));
        Assert.Equal(Layout, HudLayouts.Read(A));
    }

    [Fact]
    public void Ambiguous_version_does_not_overwrite_a_newer_profile()
    {
        const string original = """{"version":2,"version":1,"mods":{}}""";
        File.WriteAllText(FilePath, original);
        Restart();
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Layout });
        HudLayouts.Flush();
        Assert.Equal(original, File.ReadAllText(FilePath));
    }

    [Fact]
    public void Worker_saves_an_accepted_edit_before_unload()
    {
        var key = new HudPanelKey("mod", "a/b😀");
        var backend = (FakeUiTable.Backend)Backend.Current;
        bool Refused() { lock (backend.Logs) return backend.Logs.Any(l => l.Contains("will retry saving HUD layouts", StringComparison.Ordinal)); }
        HudLayouts.Debounce = TimeSpan.Zero;
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [key] = Layout });
        // The worker is a timer on a pool thread, which a loaded machine can give more than 5 s late. It saves, or says that
        // the replace was refused (Windows holds a new file now and then) and leaves the edit for the next flush.
        Assert.True(SpinWait.SpinUntil(() => File.Exists(FilePath) || Refused(), TimeSpan.FromSeconds(60)), "the worker saved nothing");
        if (Refused()) HudLayouts.Flush();  // as at unload; not after a save, which must hold the edit by itself (Restart waits for its end)
        Restart();
        Assert.Equal(Layout, HudLayouts.Read(key));
        Assert.Single(Directory.GetFiles(_root));
    }

    [Fact]
    public void A_failed_replace_leaves_no_temp_and_can_retry()
    {
        Directory.CreateDirectory(FilePath);
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Layout });
        HudLayouts.Flush();
        Assert.Empty(Directory.GetFiles(_root));
        Directory.Delete(FilePath);
        HudLayouts.Flush();
        Restart();
        Assert.Equal(Layout, HudLayouts.Read(A));
    }
}
