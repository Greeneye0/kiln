// SPDX-License-Identifier: MIT
// ShroudForge's key does something else too (SharedKeyNotice.cs, KeysModel.WithWindow, SfShortcuts.ToChords): which claims of
// kiln/state/shroudforge.json give a key, which bindings the same press fires, the log line per start, the one toast in a
// world, and the seen file. No game.
using System.Text.Json;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.SharedKeyNoticeTests;

[Collection(UiSerial.Name)]
public sealed class SharedKeyNoticeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kiln-shared-key-" + Guid.NewGuid().ToString("N"));
    private readonly Func<uint, uint, uint>? _layout = KeyLayout.Map;
    private readonly List<string> _toasts = [], _log = [];
    private IReadOnlyList<KeyGroup> _groups = [];
    private bool _loaded = true, _playing, _draws = true;

    public SharedKeyNoticeTests()
    {
        KilnText.ResetForTests();
        KeyLayout.Map = null;
    }

    public void Dispose()
    {
        KeyLayout.Map = _layout;
        KilnText.ResetForTests();
        try { Directory.Delete(_dir, true); }
        catch (IOException) { }
    }

    private static IReadOnlyList<KeyGroup> Page(string? window, params (string Id, string Name, string Mod, string Key)[] rows) =>
        KeysModel.WithWindow(KeysModel.Build(rows.Select(r => (r.Id, r.Name, r.Mod, KeyChord.Parse(r.Key), KeyChord.Parse(r.Key), true)),
            KeyBindings.MenuDefault, "Kiln", "Open Kiln menu"), window);

    private static readonly (string, string, string, string) Toggle = ("looter.toggle", "Looting on or off", "Looter", "F9");

    private SharedKeyWatch Watch() => new()
    {
        Groups = () => _groups, ModsLoaded = () => _loaded, Playing = () => _playing, Draws = () => _draws,
        Toast = _toasts.Add, Log = (_, text) => _log.Add(text), Seen = new SharedKeySeen(() => Path.Combine(_dir, "state", SharedKeySeen.FileName)),
    };

    private static void Look(SharedKeyWatch w, int times)
    {
        for (var i = 0; i < times; i++) w.Look();
    }

    // ---- whose key ----

    [Theory]
    [InlineData("""{"mode": "hosted", "menu": "helper", "menuKey": "SDL:66"}""", "SDL:66")]
    [InlineData("""{"mode": "hosted", "menu": "helper", "menuKey": ""}""", null)]       // no key
    [InlineData("""{"mode": "hosted", "menu": "helper"}""", null)]                      // not written yet
    [InlineData("""{"mode": "hosted", "menu": "kiln", "menuKey": "SDL:66"}""", null)]   // Kiln's own binding has it
    [InlineData("""{"mode": "hosted", "menu": "off", "menuKey": "SDL:66"}""", null)]
    [InlineData("""{"mode": "hosted", "menu": "unavailable", "menuKey": "SDL:66"}""", null)]
    [InlineData("""{"mode": "hosted", "menu": "helper", "menuKey": "SDL:66", "runtime": "stopped"}""", null)]
    [InlineData("""{"mode": "self-hosted", "menu": "helper", "menuKey": "SDL:66"}""", null)]
    public void Only_a_running_window_of_ShroudForge_s_has_a_key_of_its_own(string status, string? key)
    {
        using var doc = JsonDocument.Parse(status);
        Assert.Equal(key, ShroudForgeMenu.WindowKeyOf(ShroudForgeMenu.Read(doc.RootElement)));
    }

    [Theory]
    [InlineData("SDL:66", "F9")]
    [InlineData("Ctrl+Alt+Shift+SDL:66", "Ctrl+Shift+Alt+F9")]
    [InlineData("SDL:66|Mouse:4", "F9 Mouse4")]
    [InlineData("Ctrl+Mouse:2", "Ctrl+MouseMiddle")]
    [InlineData("SDL:47", "LeftBracket")]
    [InlineData("SDL:88", "Enter")]
    [InlineData("SDL:4", "A")]
    [InlineData("SDL:224", "LeftCtrl")]
    [InlineData("Meta+SDL:66", "")]     // Kiln's chords have no Windows key
    [InlineData("Mouse:1", "")]         // nor the left button
    [InlineData("F9", "")]
    [InlineData("", "")]
    public void ShroudForge_s_form_as_Kiln_chords(string binding, string chords) =>
        Assert.Equal(chords, string.Join(" ", SfShortcuts.ToChords(binding)));

    [Fact]
    public void A_letter_is_the_one_its_place_gives_on_this_layout()
    {
        KeyLayout.Map = static (code, type) => type != KeyLayout.VscToVkEx ? 0u : code switch { 0x15 => 'Z', 0x2C => 'Y', 0x32 => 0xBCu, _ => 0u };
        Assert.Equal("Z", Assert.Single(SfShortcuts.ToChords("SDL:28")).ToString());  // a German keyboard: Z where a US one has Y
        Assert.Empty(SfShortcuts.ToChords("SDL:16"));                                 // a French one: punctuation on the M key
        Assert.Equal("F9", Assert.Single(SfShortcuts.ToChords("SDL:66")).ToString());
    }

    // ---- who shares it ----

    [Theory]
    [InlineData("SDL:66", "F9", true)]
    [InlineData("SDL:66", "Ctrl+F9", false)]   // ShroudForge takes exactly its modifiers, and so does Kiln
    [InlineData("Ctrl+SDL:66", "F9", false)]
    [InlineData("Ctrl+SDL:66", "Ctrl+F9", true)]
    [InlineData("SDL:66", "F8", false)]
    [InlineData("SDL:66|Mouse:4", "Mouse4", true)]
    [InlineData("SDL:66", "None", false)]
    public void Two_keys_clash_only_when_one_press_fires_both(string window, string key, bool shared) =>
        Assert.Equal(shared, SharedKeyNotice.Find(Page(window, ("m.a", "Do it", "Mod", key)))!.Count == 1);

    [Fact]
    public void Kiln_s_own_page_on_the_key_counts_as_ShroudForge_s_window_does()
    {
        var page = Page(null, (ShroudForgeMenu.BindingId, "ShroudForge mods", "ShroudForge", "F9"), Toggle);
        var s = Assert.Single(SharedKeyNotice.Find(page)!);
        Assert.Equal(("looter.toggle", "F9", "F9"), (s.Other.Id, s.Key.ToString(), s.OtherKey.ToString()));
        Assert.Empty(SharedKeyNotice.Find(Page("SDL:73"))!.Where(x => x.Other.Id != KeyBindings.MenuId));
        Assert.Single(SharedKeyNotice.Find(Page("SDL:73"))!);  // Insert: Kiln's own menu key
        Assert.Null(SharedKeyNotice.Find(Page(null, Toggle)));  // no ShroudForge
        Assert.Null(SharedKeyNotice.Find(Page("", Toggle)));    // no key
    }

    [Fact]
    public void The_window_s_row_joins_or_makes_ShroudForge_s_group_in_its_place()
    {
        Assert.Equal(["Kiln", "Looter", "ShroudForge", "Zoo"], Page("SDL:66", Toggle, ("z.z", "Z", "Zoo", "Z")).Select(g => g.Name));
        var joined = Page("SDL:66", (KeysModel.WindowId, "Taken id", "ShroudForge", "F1")).Single(g => g.Name == "ShroudForge");
        Assert.Equal(["@" + KeysModel.WindowId, KeysModel.WindowId], joined.Actions.Select(a => a.Id));
        Assert.False(joined.CanReset);
    }

    // ---- when Kiln says it ----

    [Fact]
    public void The_log_says_it_once_a_start_and_the_toast_comes_once_in_a_world()
    {
        _groups = Page("SDL:66", Toggle);
        _loaded = false;
        var w = Watch();
        Look(w, 3);
        Assert.Empty(_log);  // the mods' bindings are not all there yet
        _loaded = true;
        Look(w, 5);
        Assert.Contains("\"Looting on or off\" (Looter, looter.toggle, on F9)", Assert.Single(_log), StringComparison.Ordinal);
        Assert.Empty(_toasts);  // the main menu
        _playing = true;
        Look(w, 1);
        Assert.Empty(_toasts);  // the world just came up
        Look(w, 5);
        Assert.Equal(["F9 opens ShroudForge and also: Looting on or off (Looter). To change that, pick another key in the Kiln menu under Keys."], _toasts);
        Assert.True(w.Done);

        var next = Watch();  // the next start: the log again, no toast
        Look(next, 3);
        Assert.Equal((2, 1), (_log.Count, _toasts.Count));

        _groups = Page("SDL:67", Toggle with { Item4 = "F10" });  // both moved to another key: another clash
        Look(Watch(), 3);
        Assert.Equal(2, _toasts.Count);
        Assert.StartsWith("F10 opens ShroudForge and also:", _toasts[1], StringComparison.Ordinal);
    }

    [Fact]
    public void A_new_action_on_the_key_is_named_alone_and_many_are_counted()
    {
        _playing = true;
        _groups = Page("SDL:66", Toggle);
        Look(Watch(), 2);
        _groups = Page("SDL:66", Toggle, ("b.b", "B", "Bee", "F9"), ("c.c", "C", "Cee", "F9"), ("d.d", "D", "Dee", "F9"), ("e.e", "E", "Eee", "F9"));
        Look(Watch(), 2);
        Assert.Equal("F9 opens ShroudForge and also: B (Bee), C (Cee), D (Dee) and 1 more. To change that, pick another key in the Kiln menu under Keys.", _toasts[1]);
    }

    [Fact]
    public void Nothing_shared_or_nothing_drawn_shows_nothing_and_is_not_counted_as_seen()
    {
        _playing = true;
        _groups = Page("SDL:66", ("m.a", "Do it", "Mod", "F8"));
        Look(Watch(), 3);
        _draws = false;
        _groups = Page("SDL:66", Toggle);
        Look(Watch(), 3);
        Assert.Empty(_toasts);
        _draws = true;
        Look(Watch(), 3);
        Assert.Single(_toasts);
    }

    [Fact]
    public void Without_ShroudForge_the_watch_goes_on_and_a_fault_ends_it_quietly()
    {
        _playing = true;
        _groups = Page(null, Toggle);
        var w = Watch();
        Look(w, 5);
        Assert.False(w.Done);  // ShroudForge may still say who has its key
        Assert.Empty(_log);
        _groups = null!;
        Look(w, 2);
        Assert.True(w.Done);
        Assert.Single(_log);
        Assert.Empty(_toasts);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"format": 1, "seen": 3}""")]
    [InlineData("""{"format": 1, "seen": [4, null, "F1|x|F1"]}""")]
    public void A_damaged_seen_file_only_means_the_toast_comes_once_more(string text)
    {
        var file = Path.Combine(_dir, "state", SharedKeySeen.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        _playing = true;
        _groups = Page("SDL:66", Toggle);
        Look(Watch(), 2);
        Look(Watch(), 2);
        Assert.Single(_toasts);
        Assert.Contains("F9|looter.toggle|F9", new SharedKeySeen(() => file).Read());
    }

    [Fact]
    public void The_seen_file_keeps_the_newest()
    {
        var seen = new SharedKeySeen(() => Path.Combine(_dir, "state", SharedKeySeen.FileName));
        seen.Add(Enumerable.Range(0, SharedKeySeen.Most).Select(i => "a" + i).ToList(), ["new"]);
        var read = seen.Read();
        Assert.Equal((SharedKeySeen.Most, "a1", "new"), (read.Count, read[0], read[^1]));
    }
}
