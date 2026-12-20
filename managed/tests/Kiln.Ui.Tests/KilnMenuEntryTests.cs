// SPDX-License-Identifier: MIT
// The player's setting to hide Kiln's own "Mods" entry in the game's menus (accessibility; kiln.json "ui": {"kilnMenusAndNotices":
// false}, Settings > Kiln "Show Kiln in the game's menus and notices", the launcher's Settings > Game & Kiln > Kiln in the game;
// the same switch also quiets the footer line and What's new: KilnQuietTests):
// it hides the entry through the same flag a mod's Ui.Menus.KilnEntryVisible = false does, a mod cannot show it again
// (player off always hides), the attention marker keeps its own flag, kiln.json is read and written like the rest of the
// "ui" section, and a kiln.json that says off hides the entry at start. The switch in the game's Settings:
// KilnMenuEntrySettingsTests. No game.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Kiln;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.KilnMenuEntryTests;

/// <summary>Kiln's own entry in the game's menus against a fake kiln.ui that records what it is told (menu_set), a kiln.json in a
/// temporary folder and no Kiln surface open.</summary>
public abstract unsafe class KilnMenuEntryFixture : IDisposable
{
    protected static readonly List<(ulong Entry, string Text, uint Flags)> Sets = [];

    private readonly IKilnBackend _previous = Backend.Current;
    protected readonly string _dir = Path.Combine(Path.GetTempPath(), "kiln-menu-entry-" + Guid.NewGuid().ToString("N"));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RecordMenuSet(ulong entry, NativeStr text, uint flags)
    {
        lock (Sets) Sets.Add((entry, text.ToString(), flags));
        return 0;
    }

    protected KilnMenuEntryFixture()
    {
        Directory.CreateDirectory(_dir);
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        FakeUiTable.Table->Base.Base.Base.MenuSet = &RecordMenuSet;
        lock (Sets) Sets.Clear();
        KilnMenuEntryShim.Menus.Reset();
        PlayerLook.ResetForTests();
        PlayerLook.PathOverride = Path.Combine(_dir, "kiln.json");  // a change made in the game is saved here, not to a real kiln.json
        // the menu key the texts name is read from keybinds.json in the config folder: an empty one of this test's own, so a
        // binding another test saved (or left loaded) never changes it (Insert, KeyBindings.MenuDefault)
        KilnPaths.Config = Path.Combine(_dir, "config");
        ConfirmPanel.ResetForTests();
    }

    public void Dispose()
    {
        PlayerLook.ResetForTests();
        ConfirmPanel.ResetForTests();
        KilnPaths.Config = null!;
        KilnMenuEntryShim.Menus.Reset();
        Backend.Current = new FakeUiTable.Backend();
        FakeUiTable.Free();
        UiNative.ResetForTests();
        Backend.Current = _previous;
        lock (Sets) Sets.Clear();
        try { Directory.Delete(_dir, true); }
        catch (IOException) { }
    }

    // what kiln.ui was last told for Kiln's own entries (menu_set with entry 0)
    protected static uint Told()
    {
        lock (Sets)
        {
            Assert.NotEmpty(Sets);
            Assert.All(Sets, c => Assert.Equal(0ul, c.Entry));
            return Sets[^1].Flags;
        }
    }

    protected const uint Hidden = 1, Marked = 2;  // KILN_UI_ENTRY_HIDDEN, KILN_UI_ENTRY_ATTENTION
}

[Collection(UiSerial.Name)]
public sealed class KilnMenuEntryTests : KilnMenuEntryFixture
{
    // ---- precedence: the entry shows only while the player's setting is on and no mod hid it

    [Fact]
    public void The_player_setting_hides_Kiln_s_entry_through_the_same_flag_a_mod_uses()
    {
        KilnMenuEntryShim.Menus.PlayerVisible(false);
        Assert.Equal(Hidden, Told());
        KilnMenuEntryShim.Menus.PlayerVisible(true);
        Assert.Equal(0u, Told());
    }

    [Fact]
    public void A_mod_cannot_show_the_entry_the_player_hid_and_the_player_cannot_show_what_a_mod_hid()
    {
        Assert.True(KilnMenuEntryShim.Menus.Visible);  // 33.23: the property reads what shows
        KilnMenuEntryShim.Menus.PlayerVisible(false);
        KilnMenuEntryShim.Menus.ModVisible(true);   // a mod saying "visible" is no vote to show it
        Assert.Equal(Hidden, Told());
        Assert.False(KilnMenuEntryShim.Menus.Visible);
        KilnMenuEntryShim.Menus.ModVisible(false);
        Assert.Equal(Hidden, Told());
        KilnMenuEntryShim.Menus.ModVisible(true);
        Assert.Equal(Hidden, Told());
        KilnMenuEntryShim.Menus.PlayerVisible(true);  // both off the entry: shown
        Assert.Equal(0u, Told());
        Assert.True(KilnMenuEntryShim.Menus.Visible);

        KilnMenuEntryShim.Menus.ModVisible(false);
        Assert.Equal(Hidden, Told());
        Assert.False(KilnMenuEntryShim.Menus.Visible);
        KilnMenuEntryShim.Menus.PlayerVisible(false);
        KilnMenuEntryShim.Menus.PlayerVisible(true);  // the mod's hide stands: the player's setting only adds
        Assert.Equal(Hidden, Told());
        Assert.False(KilnMenuEntryShim.Menus.Visible);
        KilnMenuEntryShim.Menus.ModVisible(true);
        Assert.Equal(0u, Told());
    }

    [Fact]
    public void A_mod_s_true_takes_back_only_its_own_hide_and_its_unload_takes_it_back()
    {
        var a = Mod("menu-entry.hider-a");
        var b = Mod("menu-entry.hider-b");
        try
        {
            As(a, () => KilnMenuEntryShim.Menus.ModVisible(false));
            Assert.Equal(Hidden, Told());
            As(b, () => KilnMenuEntryShim.Menus.ModVisible(true));   // b never hid it: a's hide stands
            Assert.Equal(Hidden, Told());
            As(b, () => KilnMenuEntryShim.Menus.ModVisible(false));
            As(a, () => KilnMenuEntryShim.Menus.ModVisible(true));
            Assert.Equal(Hidden, Told());                              // b's hide stands
            b.Retire();                                                // b unloads: its hide goes with it
            Assert.Equal(0u, Told());

            As(a, () => KilnMenuEntryShim.Menus.ModVisible(false));
            KilnMenuEntryShim.Menus.PlayerVisible(false);
            a.Retire();
            Assert.Equal(Hidden, Told());                              // the player's hide is no mod's: it stays
            KilnMenuEntryShim.Menus.PlayerVisible(true);
            Assert.Equal(0u, Told());
        }
        finally
        {
            a.Retire();
            b.Retire();
        }
    }

    private static ModContext Mod(string id) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), 0, Path.GetTempPath());

    private static void As(ModContext mod, Action f)
    {
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try { f(); }
        finally { HostAccess.Current = previous; }
    }

    [Fact]
    public void The_attention_marker_keeps_its_own_flag_whoever_hid_the_entry()
    {
        KilnMenuEntryShim.Menus.Attention(true);
        Assert.Equal(Marked, Told());
        KilnMenuEntryShim.Menus.PlayerVisible(false);
        Assert.Equal(Hidden | Marked, Told());
        KilnMenuEntryShim.Menus.PlayerVisible(true);
        Assert.Equal(Marked, Told());
        KilnMenuEntryShim.Menus.ModVisible(false);
        KilnMenuEntryShim.Menus.PlayerVisible(false);
        Assert.Equal(Hidden | Marked, Told());
        KilnMenuEntryShim.Menus.ModVisible(true);
        Assert.Equal(Hidden | Marked, Told());   // still hidden by the player
        KilnMenuEntryShim.Menus.Attention(false);
        Assert.Equal(Hidden, Told());
        KilnMenuEntryShim.Menus.PlayerVisible(true);
        Assert.Equal(0u, Told());
    }

    [Theory]
    [InlineData(0u, 0u)]
    [InlineData(Hidden, Hidden)]
    [InlineData(Marked, Marked)]
    [InlineData(0x100u, Hidden)]                  // the player's hide is not a native flag: it is the hidden flag
    [InlineData(0x100u | Hidden, Hidden)]
    [InlineData(0x100u | Marked, Hidden | Marked)]
    [InlineData(0x100u | Hidden | Marked, Hidden | Marked)]
    public void What_kiln_ui_is_told_follows_from_who_asked_for_what(uint asked, uint told) =>
        Assert.Equal(told, KilnMenuEntryShim.Menus.NativeFlags(asked));

    [Fact]
    public void Nothing_is_sent_again_while_the_flags_stay_the_same()
    {
        KilnMenuEntryShim.Menus.PlayerVisible(false);
        int n;
        lock (Sets) n = Sets.Count;
        KilnMenuEntryShim.Menus.PlayerVisible(false);   // a look slider drags: every frame applies the look again
        KilnMenuEntryShim.Menus.ModVisible(true);
        lock (Sets) Assert.Equal(n, Sets.Count);
    }

    // ---- the saved setting: kiln.json "ui": {"kilnMenusAndNotices": false}

    [Fact]
    public void Kilnjson_reads_the_setting_as_the_launcher_writes_it()
    {
        Assert.True(LookSettings.Default.KilnMenusAndNotices);
        Assert.True(PlayerLook.Parse("{}").KilnMenusAndNotices);
        Assert.True(PlayerLook.Parse("""{ "ui": { "kilnMenusAndNotices": true } }""").KilnMenusAndNotices);
        Assert.False(PlayerLook.Parse("""{ "ui": { "kilnMenusAndNotices": false } }""").KilnMenusAndNotices);
        Assert.False(PlayerLook.Parse("""
            // the launcher edited this
            { "ui": { "look": "kiln", "kilnMenusAndNotices": false, }, }
            """).KilnMenusAndNotices);
        Assert.True(PlayerLook.Parse("""{ "ui": { "kilnMenusAndNotices": "no" } }""").KilnMenusAndNotices);   // not a boolean: shown
        Assert.True(PlayerLook.Parse("""{ "kilnMenusAndNotices": false }""").KilnMenusAndNotices);            // not in "ui": shown
    }

    [Fact]
    public void Kilnjson_gets_the_setting_only_once_it_is_off_or_the_file_has_it()
    {
        const string file = """
            {
              // Kiln
              "ui": { "look": "game", "theme": "", "background": 0.55, "opacity": 1, "scale": 1 }
            }
            """;
        Assert.Equal(file, PlayerLook.Splice(file, LookSettings.Default));   // on is the default: the file as it was
        var off = PlayerLook.Splice(file, LookSettings.Default with { KilnMenusAndNotices = false });
        Assert.Contains("\"kilnMenusAndNotices\": false", off);
        Assert.Contains("// Kiln", off);
        Assert.False(PlayerLook.Parse(off).KilnMenusAndNotices);
        Assert.Equal(off, PlayerLook.Splice(off, LookSettings.Default with { KilnMenusAndNotices = false }));
        var on = PlayerLook.Splice(off, LookSettings.Default);                // turned back on: the file says so
        Assert.Contains("\"kilnMenusAndNotices\": true", on);
        Assert.True(PlayerLook.Parse(on).KilnMenusAndNotices);
        Assert.False(PlayerLook.Parse(PlayerLook.Splice("", LookSettings.Default with { KilnMenusAndNotices = false })).KilnMenusAndNotices);
        Assert.False(PlayerLook.Parse(PlayerLook.Splice("{ \"policy\": \"any\" }", LookSettings.Default with { KilnMenusAndNotices = false })).KilnMenusAndNotices);
    }

    [Fact]
    public void A_kilnjson_that_says_off_hides_the_entry_at_start_and_a_mod_cannot_show_it()
    {
        File.WriteAllText(PlayerLook.KilnJson, """{ "ui": { "kilnMenusAndNotices": false } }""");
        PlayerLook.Start();
        Assert.False(PlayerLook.Current.KilnMenusAndNotices);
        Assert.Equal(Hidden, Told());
        KilnMenuEntryShim.Menus.ModVisible(true);
        Assert.Equal(Hidden, Told());
    }

    [Fact]
    public void The_look_in_use_decides_the_player_s_side_and_a_change_is_saved_to_kilnjson()
    {
        PlayerLook.Use(LookSettings.Default with { KilnMenusAndNotices = false });
        Assert.Equal(Hidden, Told());
        PlayerLook.Change(PlayerLook.Current with { KilnMenusAndNotices = true });
        Assert.Equal(0u, Told());
        PlayerLook.Change(PlayerLook.Current with { KilnMenusAndNotices = false });
        PlayerLook.FlushSave();
        Assert.False(PlayerLook.Read(PlayerLook.KilnJson).KilnMenusAndNotices);
        Assert.Contains("\"kilnMenusAndNotices\": false", File.ReadAllText(PlayerLook.KilnJson));
        PlayerLook.Change(PlayerLook.Current with { KilnMenusAndNotices = true });
        PlayerLook.FlushSave();
        Assert.True(PlayerLook.Read(PlayerLook.KilnJson).KilnMenusAndNotices);
    }

    [Fact]
    public void The_launcher_s_schema_says_the_same_as_Kiln_Ui_reads()
    {
        // launcher/src/data/kiln-json.snapshot.json holds the switch the launcher shows: same key, on by default, no restart
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "launcher", "src", "data", "kiln-json.snapshot.json")));
        var e = doc.RootElement.GetProperty("entries").EnumerateArray().Single(x => x.GetProperty("path").GetString() == "ui.kilnMenusAndNotices");
        Assert.Equal("bool", e.GetProperty("type").GetString());
        Assert.Equal(LookSettings.Default.KilnMenusAndNotices, e.GetProperty("default").GetBoolean());
        Assert.True(LookSettings.Default.KilnMenusAndNotices);
        Assert.False(e.GetProperty("requiresRestart").GetBoolean());  // Kiln.Ui reads kiln.json again while the game runs
    }

    private static string RepoRoot([CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("no repository above " + source);
    }
}
