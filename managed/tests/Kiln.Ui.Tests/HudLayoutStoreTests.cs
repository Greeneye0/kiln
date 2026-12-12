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
    private string FilePath => Path.Combine(_root, "hud-layout.json");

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
        HudLayouts.Debounce = TimeSpan.Zero;
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [key] = Layout });
        Assert.True(SpinWait.SpinUntil(() => File.Exists(FilePath), TimeSpan.FromSeconds(5)));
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
