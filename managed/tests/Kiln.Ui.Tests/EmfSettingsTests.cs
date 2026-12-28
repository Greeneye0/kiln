// SPDX-License-Identifier: MIT
// EMF mods' settings on the Kiln menu's Settings page (EmfSettings.cs): kiln-emf's schema and ini as the form's fields for each EMF
// type, what a malformed schema or ini means (no settings, or the defaults, never an exception), the checks a value passes before
// a command is sent, the exact command line appended to <game>/emf/commands.txt (also onto a file that does not end in a line
// break, and after kiln-emf took the file), the locked form where no server world steps, the change just sent that shows until the
// ini has it, and that a Kiln mod's source stays what it was. No game.
using System.Text;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.EmfSettingsTests;

[Collection(UiSerial.Name)]
public sealed class EmfSettingsTests : IDisposable
{
    private const string Id = "kill_counter";

    // what settings_write_schema writes for a mod with one setting of each kind (native/plugins/emf/src/settings.cpp)
    private const string Schema = """
        {
          "format": 1, "source": "emf", "file": "emf/kill_counter.ini", "valueFormat": "ini", "id": "kill_counter", "mod": "kill_counter",
          "modVersion": "1.2.0", "kind": "common", "name": "Kill Counter",
          "sections": [ { "path": "kill_counter", "comment": "Kill Counter", "synced": false } ],
          "entries": [
            { "path": "kill_counter.enabled", "type": "bool", "comment": "Enabled: the mod's switch (applies at the next start)", "default": true, "requiresRestart": true, "synced": false, "emfType": "bool" },
            { "path": "kill_counter.show", "type": "bool", "comment": "Show counter: Draw the count on the HUD", "requiresRestart": false, "emfType": "bool", "label": "Show counter", "default": true, "help": "Draw the count on the HUD", "group": "Display" },
            { "path": "kill_counter.scale", "type": "float", "comment": "Scale", "requiresRestart": false, "emfType": "slider", "label": "Scale", "default": 1.0, "min": 0.5, "max": 2.0, "step": 0.25, "group": "Display" },
            { "path": "kill_counter.count", "type": "int", "comment": "Digits: How many digits show", "requiresRestart": true, "emfType": "int", "label": "Digits", "default": 5, "min": 1, "max": 20, "help": "How many digits show", "group": "Display" },
            { "path": "kill_counter.mode", "type": "int", "comment": "Size", "requiresRestart": false, "emfType": "choice", "label": "Size", "default": 1, "min": 0, "max": 2, "choices": ["Off", "Small", "Big"], "group": "Look" },
            { "path": "kill_counter.theme", "type": "enum", "comment": "Theme", "requiresRestart": false, "emfType": "select", "label": "Theme", "default": "dark", "options": ["dark", "light"], "optionLabels": ["Dark", "Light"], "group": "Look" },
            { "path": "kill_counter.hotkey", "type": "string", "comment": "Toggle key", "requiresRestart": false, "emfType": "keybind", "label": "Toggle key", "default": "F3", "group": "Look" },
            { "path": "kill_counter.tint", "type": "string", "comment": "Tint", "requiresRestart": false, "emfType": "color", "label": "Tint", "default": "#ff8800", "group": "Look" },
            { "path": "kill_counter.title", "type": "string", "comment": "Title: Shown above the count", "requiresRestart": false, "emfType": "text", "label": "Title", "default": "Kills", "maxLength": 12, "help": "Shown above the count", "group": "Look" },
            { "path": "kill_counter.radius", "type": "int", "comment": "Radius", "requiresRestart": false, "emfType": "int", "label": "Radius", "default": 30 }
          ]
        }
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-emf-settings-" + Guid.NewGuid().ToString("N"));
    private long _now = 1000;
    private bool _hosting = true;

    private string Config => Path.Combine(_root, "config");
    private string Game => Path.Combine(_root, "game");
    private string Commands => Path.Combine(Game, "emf", "commands.txt");
    private EmfSettingsStore.ModRef Mod => new(Id, "Kill Counter", Config);

    public EmfSettingsTests()
    {
        Directory.CreateDirectory(Path.Combine(Config, ".schema", "emf"));
        Directory.CreateDirectory(Path.Combine(Config, "emf"));
        Directory.CreateDirectory(Game);
        EmfSettingsStore.ResetForTests();
        EmfSettingsStore.Mods = () => [Mod];
        EmfSettingsStore.GameDir = () => Game;
        EmfSettingsStore.Hosting = () => _hosting;
        EmfSettingsStore.Clock = () => _now;
        EmfSettingsStore.SubmitInline = true;  // the page hands a change to a writer thread; here it is sent where it is made
        SettingsOwners.ResetForTests();
        SettingsOwners.GraphicsListed = false;
        ModCatalog.SetForTests(new CatalogSnapshot { ReadAtMs = Environment.TickCount64, Version = 1 });
        WriteSchema(Schema);
    }

    public void Dispose()
    {
        EmfSettingsStore.ResetForTests();
        SettingsOwners.ResetForTests();
        ModCatalog.SetForTests(null);
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private void WriteSchema(string json) => File.WriteAllText(Path.Combine(Config, ".schema", "emf", Id + ".json"), json);
    private void WriteIni(string text) => File.WriteAllText(Path.Combine(Config, "emf", Id + ".ini"), text);

    // the worker's read, now (a second one in the same tick changes nothing the page would not see)
    private void Load() => EmfSettingsStore.Read(Mod);

    private ISettingsSource Source()
    {
        Load();
        return SettingsOwners.Source(Id)!;
    }

    private IReadOnlyList<SettingField> Fields() => Source().Owner().Fields;
    private SettingField Field(string key) => Fields().Single(f => f.Key == key);
    private static string NotChanged(string why) => KilnText.T("emf.settings.not_changed", ("why", why));

    // a reason as its key and its number: "why_max:2"
    private static string Why(string spec)
    {
        var parts = spec.Split(':');
        return parts.Length == 1 ? KilnText.T("emf.settings." + parts[0])
            : KilnText.T("emf.settings." + parts[0], (parts[0] == "why_min" ? "min" : "max", parts[1]));
    }

    private string Sent() => File.Exists(Commands) ? File.ReadAllText(Commands) : "";

    [Fact]
    public void Every_emf_type_becomes_the_picker_kiln_has_for_it()
    {
        var o = Source().Owner();
        Assert.Equal((Id, "Kill Counter", SettingsOwnerKind.Mod, Id), (o.Id, o.Name, o.Kind, o.ModId));
        Assert.Equal(["show", "scale", "count", "mode", "theme", "hotkey", "tint", "title", "radius"], o.Fields.Select(f => f.Key));  // never `enabled`

        var show = Field("show");
        Assert.Equal(("Show counter", "Display", "Draw the count on the HUD", SettingControl.Toggle, (object?)true, (object?)true),
            (show.Label, show.Section, show.Description, show.Kind, show.Value, show.Default));
        Assert.Equal(SettingWho.Host, show.Who);
        Assert.False(show.RequiresRestart);

        var scale = Field("scale");  // a float slider: its step gives the decimals, a drag applies when it is let go
        Assert.Equal((SettingControl.Slider, 0.5, 2.0, 0.25, 2, (object?)1.0, false), (scale.Kind, scale.Min, scale.Max, scale.Step, scale.Digits, scale.Value, scale.LiveDrag));

        var count = Field("count");  // an int: whole steps; the comment's part after ": " is its words
        Assert.Equal((SettingControl.Slider, 1.0, 20.0, 1.0, 0, (object?)5.0, true), (count.Kind, count.Min, count.Max, count.Step, count.Digits, count.Value, count.RequiresRestart));
        Assert.Equal("How many digits show", count.Description);

        var mode = Field("mode");  // a choice stores the index
        Assert.Equal(SettingControl.Choice, mode.Kind);
        Assert.Equal([("0", "Off"), ("1", "Small"), ("2", "Big")], mode.Choices.Select(c => (c.Value, c.Label)));
        Assert.Equal(("1", "1"), (mode.Value, mode.Default));
        Assert.Equal("Look", mode.Section);

        var theme = Field("theme");  // a select stores the option, shows its label
        Assert.Equal([("dark", "Dark"), ("light", "Light")], theme.Choices.Select(c => (c.Value, c.Label)));
        Assert.Equal("dark", theme.Value);

        Assert.Equal((SettingControl.Text, "F3", KilnText.T("emf.settings.hint_key")), (Field("hotkey").Kind, Field("hotkey").Value, Field("hotkey").Hint));
        Assert.Equal((SettingControl.Text, "#ff8800", KilnText.T("emf.settings.hint_color")), (Field("tint").Kind, Field("tint").Value, Field("tint").Hint));
        Assert.Equal((SettingControl.Text, "Kills", KilnText.T("emf.settings.hint_text", ("max", 12))), (Field("title").Kind, Field("title").Value, Field("title").Hint));
        Assert.Equal((SettingControl.Text, "30", KilnText.T("emf.settings.hint_number")), (Field("radius").Kind, Field("radius").Value, Field("radius").Hint));  // no range: a text
        Assert.Equal("Display", Field("show").Section);
        Assert.Equal("General", Field("radius").Section);  // among grouped ones it is not part of the group before it
        Assert.Equal("emf/kill_counter.ini · scale", scale.RawId);
        Assert.All(o.Fields, f => Assert.Null(f.Locked));
    }

    [Fact]
    public void Values_come_from_the_ini_as_kiln_emf_reads_it()
    {
        // a byte order mark, CRLF, comments, keys in any case, a value past its range (clamped), one that is no choice or number
        // (the default), another mod's section (not read)
        WriteIni("\uFEFF; mine\r\n[other]\r\nscale=2\r\n[Kill_Counter]\r\nEnabled=0\r\nSHOW = yes\r\nscale=9\r\ncount=abc\r\nmode=2\r\n" +
                 "theme=Light\r\ntint=#AABBCC\r\ntitle=Big kills\r\nradius=45\r\n# end\r\nscale=1.5\r\nunknown=1\r\n");
        Assert.Equal(true, Field("show").Value);
        Assert.Equal(1.5, Field("scale").Value);  // the last scale; 9 would have been clamped to 2
        Assert.Equal(5.0, Field("count").Value);
        Assert.Equal("2", Field("mode").Value);
        Assert.Equal("light", Field("theme").Value);
        Assert.Equal("#aabbcc", Field("tint").Value);
        Assert.Equal("Big kills", Field("title").Value);
        Assert.Equal("45", Field("radius").Value);
        Assert.Equal(9, Fields().Count);  // `enabled` and the keys the schema does not have are no fields
        WriteIni("[kill_counter]\nscale=9\nmode=7\n");
        Assert.Equal(2.0, Field("scale").Value);
        Assert.Equal("1", Field("mode").Value);
    }

    [Fact]
    public void A_missing_or_unreadable_ini_shows_the_defaults()
    {
        Assert.Equal(1.0, Field("scale").Value);  // no file
        WriteIni("");
        Assert.Equal("Kills", Field("title").Value);
        File.WriteAllBytes(Path.Combine(Config, "emf", Id + ".ini"), Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("[kill_counter]\r\nscale=2\r\n")).ToArray());
        Assert.Equal(1.0, Field("scale").Value);  // UTF-16: left alone, never read as text
        Assert.Equal(9, Fields().Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"format\":1,\"id\":\"kill_counter\"")]  // half written
    [InlineData("{\"format\":2,\"id\":\"kill_counter\",\"entries\":[{\"path\":\"kill_counter.x\",\"type\":\"bool\"}]}")]
    [InlineData("{\"format\":1,\"id\":\"other\",\"entries\":[{\"path\":\"other.x\",\"type\":\"bool\"}]}")]
    [InlineData("{\"format\":1,\"id\":\"kill_counter\",\"entries\":{}}")]
    [InlineData("{\"format\":1,\"id\":\"kill_counter\",\"entries\":[]}")]
    [InlineData("{\"format\":1,\"id\":\"kill_counter\",\"entries\":[{\"path\":\"kill_counter.enabled\",\"type\":\"bool\"}]}")]  // only the switch
    [InlineData("{\"format\":1,\"id\":\"kill_counter\",\"entries\":[7,null,\"x\",{\"path\":5},{\"path\":\"kill_counter.bad key\",\"type\":\"bool\"},{\"path\":\"other.y\"}," +
                "{\"path\":\"kill_counter.c\",\"type\":\"int\",\"emfType\":\"choice\"},{\"path\":\"kill_counter.s\",\"type\":\"enum\",\"emfType\":\"select\"}]}")]
    public void A_schema_that_is_no_use_means_no_settings_and_never_an_exception(string json)
    {
        WriteSchema(json);
        Load();
        Assert.False(EmfSettingsStore.Has(Id));
        Assert.Empty(EmfSettingsStore.ModIds());
        Assert.False(SettingsOwners.Has(Id));
        Assert.Null(SettingsOwners.Source(Id));
        Assert.DoesNotContain(Id, SettingsOwners.ModIds());
        Assert.DoesNotContain(Id, SettingsOwners.Ids());
    }

    [Fact]
    public void A_missing_or_huge_schema_file_means_no_settings()
    {
        File.Delete(Path.Combine(Config, ".schema", "emf", Id + ".json"));
        Load();
        Assert.False(SettingsOwners.Has(Id));
        WriteSchema(new string(' ', EmfSchema.MaxBytes + 1));
        Load();
        Assert.False(SettingsOwners.Has(Id));
        Assert.Null(EmfSchema.Parse(Id, [0xFF, 0xFE, 0x00]));
    }

    [Fact]
    public void A_mod_with_settings_is_listed_and_opens_and_the_ones_without_are_not()
    {
        Load();
        Assert.True(SettingsOwners.Has(Id));
        Assert.Contains(Id, SettingsOwners.ModIds());
        Assert.Contains(Id, SettingsOwners.Ids());
        Assert.Equal(9, SettingsOwners.Source(Id)!.Owner().Fields.Count);
        Assert.False(SettingsOwners.Has("not_an_emf_mod"));
        Assert.Null(SettingsOwners.Source("not_an_emf_mod"));
        EmfSettingsStore.Mods = () => [];  // kiln-emf lists nothing (another profile)
        Assert.False(SettingsOwners.Has(Id));
    }

    // the catalog's row for the mod as kiln-emf's emf.json gives it (status word and the state the catalog makes of it)
    private CatalogSnapshot Snapshot(string word, ModRunState state) => new()
    {
        ReadAtMs = Environment.TickCount64, Version = 2,
        Mods = [new CatalogMod { Engine = "emf", Id = Id, Name = "Kill Counter", State = state, Word = word, Emf = new EmfFacts(Config, true, false, []) }],
    };

    [Theory]
    [InlineData("loaded")]
    [InlineData("script")]
    public void A_mod_kiln_emf_loaded_in_this_session_is_listed(string word)
    {
        var s = Snapshot(word, ModRunState.Loaded);
        Assert.Equal([Mod], EmfSettingsStore.ListedMods(s));
        ModCatalog.SetForTests(s);
        EmfSettingsStore.ResetForTests();
        Load();
        Assert.True(SettingsOwners.Has(Id));
        Assert.Contains(Id, SettingsOwners.ModIds());
    }

    [Theory]
    [InlineData("disabled", "Disabled")]
    [InlineData("failed", "Failed")]
    [InlineData("rejected", "Failed")]
    [InlineData("pending", "Waiting")]
    [InlineData("not-loaded", "NotLoaded")]
    [InlineData("own-loader", "Loaded")]
    public void A_mod_that_is_not_loaded_is_not_listed_though_its_schema_file_is_there(string word, string state)
    {
        var s = Snapshot(word, Enum.Parse<ModRunState>(state));
        Assert.Empty(EmfSettingsStore.ListedMods(s));
        ModCatalog.SetForTests(s);
        EmfSettingsStore.ResetForTests();
        Assert.True(File.Exists(Path.Combine(Config, ".schema", "emf", Id + ".json")));
        EmfSettingsStore.Read(Mod);
        Assert.False(SettingsOwners.Has(Id));
        Assert.DoesNotContain(Id, SettingsOwners.ModIds());
        Assert.Null(SettingsOwners.Source(Id));
    }

    [Fact]
    public void A_mod_absent_from_emf_json_is_not_listed()
    {
        Assert.Empty(EmfSettingsStore.ListedMods(new CatalogSnapshot { ReadAtMs = Environment.TickCount64, Version = 3 }));
    }

    [Fact]
    public void The_ini_reader_takes_the_first_section_of_the_name_and_the_last_value()
    {
        var v = EmfIni.Values(Encoding.UTF8.GetBytes("\uFEFFx=0\n[a]\n; c\nk = 1 \r\nK=2\n# c\nname = a b=c\nempty=\nnoeq\n[b]\nk=3\n[a]\nk=4\n"), "A");
        Assert.Equal(3, v.Count);
        Assert.Equal(("2", "a b=c", ""), (v["k"], v["name"], v["empty"]));
        Assert.False(v.ContainsKey("x"));
        Assert.Empty(EmfIni.Values(Encoding.UTF8.GetBytes("k=1\n[b]\nk=3\n"), "a"));
        Assert.Empty(EmfIni.Values([], "a"));
    }

    // ---- a change ----

    [Fact]
    public void A_change_is_one_set_command_line_in_stored_form()
    {
        var s = Source();
        Assert.True(s.Set("scale", 1.5));
        Assert.True(s.Set("show", false));
        Assert.True(s.Set("count", 7.0));
        Assert.True(s.Set("mode", "2"));
        Assert.True(s.Set("theme", "light"));
        Assert.True(s.Set("hotkey", "F5"));
        Assert.True(s.Set("tint", "#F80"));
        Assert.True(s.Set("title", "Big  kills"));
        Assert.True(s.Set("radius", "45"));
        Assert.Equal("set kill_counter scale 1.5\nset kill_counter show 0\nset kill_counter count 7\nset kill_counter mode 2\n" +
                     "set kill_counter theme light\nset kill_counter hotkey F5\nset kill_counter tint #ff8800\nset kill_counter title Big kills\n" +
                     "set kill_counter radius 45\n", Sent());
        Assert.True(Directory.Exists(Path.Combine(Game, "emf")));
        Assert.True(s.Set("title", ""));  // an empty value is a word of its own on the line
        Assert.EndsWith("set kill_counter title \"\"\n", Sent());
        Assert.True(s.Set("scale", 1.6));  // a slider snaps to its step as kiln-emf does
        Assert.EndsWith("set kill_counter scale 1.5\n", Sent());
        Assert.Equal(Sent().Length, Sent().Replace("\r", "").Length);  // LF only
        Assert.False(Sent().StartsWith('\uFEFF'));  // UTF-8 without a byte order mark
    }

    [Fact]
    public void A_change_is_added_after_the_lines_that_wait_and_after_a_line_that_has_no_end()
    {
        var s = Source();
        Directory.CreateDirectory(Path.Combine(Game, "emf"));
        File.WriteAllText(Commands, "set kill_counter show 0\n");
        Assert.True(s.Set("scale", 2.0));
        Assert.Equal("set kill_counter show 0\nset kill_counter scale 2\n", Sent());
        File.WriteAllText(Commands, "emf.mods");  // a hand-written line, no line break
        Assert.True(s.Set("scale", 0.5));
        Assert.Equal("emf.mods\nset kill_counter scale 0.5\n", Sent());
        File.WriteAllText(Commands, "");
        Assert.True(s.Set("scale", 0.75));
        Assert.Equal("set kill_counter scale 0.75\n", Sent());
        Assert.Empty(Directory.GetFiles(Path.Combine(Game, "emf"), "*.tmp*"));
    }

    [Fact]
    public void A_file_kiln_emf_took_is_made_again_and_a_file_nobody_takes_stops_growing()
    {
        var s = Source();
        Directory.CreateDirectory(Path.Combine(Game, "emf"));
        File.WriteAllText(Commands, "set kill_counter show 0\n");
        File.Move(Commands, Commands + ".running");  // kiln-emf renamed it to read it
        Assert.True(s.Set("scale", 2.0));
        Assert.Equal("set kill_counter scale 2\n", Sent());
        Assert.Equal("set kill_counter show 0\n", File.ReadAllText(Commands + ".running"));  // what it took is not touched
        File.WriteAllText(Commands, new string('#', EmfCommandFile.MaxQueued + 1));
        Assert.True(s.Set("scale", 0.5));  // accepted; the send finds the file full
        Assert.Equal(NotChanged(KilnText.T("emf.settings.why_queued")), Field("scale").Error);
        Assert.Equal(EmfCommandFile.MaxQueued + 1, File.ReadAllText(Commands).Length);
    }

    [Fact]
    public void A_file_another_program_holds_is_reported_and_nothing_half_written_is_left()
    {
        var s = Source();
        Directory.CreateDirectory(Path.Combine(Game, "emf"));
        File.WriteAllText(Commands, "emf.mods\n");
        using (var held = new FileStream(Commands, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.True(s.Set("scale", 2.0));  // accepted; the send fails
            Assert.StartsWith(NotChanged("").Trim(), Field("scale").Error);
        }
        Assert.Equal("emf.mods\n", Sent());  // nothing half written
        Assert.True(s.Set("scale", 2.0));
        Assert.Null(Field("scale").Error);  // the refusal goes with the next change that goes through
    }

    [Theory]
    [InlineData("#1E90FF", "#1e90ff")]
    [InlineData("1e90ff", "#1e90ff")]
    [InlineData("F80", "#ff8800")]
    [InlineData("30, 144, 255", "#1e90ff")]
    public void A_colour_is_taken_in_every_form_the_colour_box_takes(string typed, string sent)
    {
        var s = Source();
        Assert.True(s.Set("tint", typed));
        Assert.Equal($"set kill_counter tint {sent}\n", Sent());
    }

    [Theory]
    [InlineData("scale", 3.0, "why_max:2")]
    [InlineData("scale", 0.2, "why_min:0.5")]
    [InlineData("scale", "x", "why_number")]
    [InlineData("scale", double.NaN, "why_number")]
    [InlineData("count", 25.0, "why_max:20")]
    [InlineData("count", 0.0, "why_min:1")]
    [InlineData("mode", "3", "why_choice")]
    [InlineData("mode", "-1", "why_choice")]
    [InlineData("mode", "1.5", "why_choice")]
    [InlineData("mode", "Big", "why_choice")]
    [InlineData("theme", "blue", "why_option")]
    [InlineData("theme", "Light", "why_option")]
    [InlineData("show", "yes", "why_switch")]
    [InlineData("tint", "red", "why_color")]
    [InlineData("tint", "#12345", "why_color")]
    [InlineData("tint", "#ff880080", "why_color")]
    [InlineData("tint", "300, 0, 0", "why_color")]
    [InlineData("tint", "#gggggg", "why_color")]
    [InlineData("title", "1234567890123", "why_long")]
    [InlineData("title", "a\nset kill_counter show 0", "why_breaks")]
    [InlineData("title", "a\rb", "why_breaks")]
    [InlineData("title", "a\tb", "why_control")]
    [InlineData("hotkey", "F\n5", "why_breaks")]
    [InlineData("hotkey", "\"F5\"", "why_quote")]
    [InlineData("hotkey", "\u0007", "why_control")]
    [InlineData("radius", "abc", "why_number")]
    [InlineData("radius", "1\n", "why_breaks")]
    public void A_value_kiln_emf_would_refuse_or_a_line_cannot_carry_is_refused_here_and_nothing_is_sent(string key, object value, string why)
    {
        var s = Source();
        Assert.False(s.Set(key, value));
        Assert.Equal(NotChanged(Why(why)), Field(key).Error);
        Assert.False(File.Exists(Commands));
        Assert.False(EmfSettingRules.TryStore(EmfSettingsStore.Get(Id)!.Defs.Single(d => d.Key == key), value, out _, out _));
    }

    [Fact]
    public void An_unknown_key_or_a_refused_change_leaves_every_other_field_alone()
    {
        var s = Source();
        Assert.False(s.Set("nothing", true));
        Assert.False(s.Set("enabled", false));  // the Mods page's switch, never here
        Assert.False(File.Exists(Commands));
        Assert.True(s.Set("scale", 2.0));
        Assert.False(s.Set("mode", "9"));
        Assert.Equal(2.0, Field("scale").Value);
        Assert.Null(Field("scale").Error);
        Assert.NotNull(Field("mode").Error);
        Assert.Equal("set kill_counter scale 2\n", Sent());
    }

    [Fact]
    public void The_command_line_refuses_what_could_become_a_second_command()
    {
        Assert.Equal("set kill_counter title Hi", EmfCommandFile.LineOf("kill_counter", "title", "Hi"));
        Assert.Equal("set kill_counter title \"\"", EmfCommandFile.LineOf("kill_counter", "title", ""));
        Assert.Throws<ArgumentException>(() => EmfCommandFile.LineOf("kill_counter", "title", "a\nb"));
        Assert.Throws<ArgumentException>(() => EmfCommandFile.LineOf("kill_counter", "title", "a\rb"));
        Assert.Throws<ArgumentException>(() => EmfCommandFile.LineOf("kill_counter", "title", "a\"b"));
        Assert.Throws<ArgumentException>(() => EmfCommandFile.LineOf("kill_counter", "t itle", "a"));
        Assert.Throws<ArgumentException>(() => EmfCommandFile.LineOf("Kill Counter", "title", "a"));
        var channel = new EmfCommandFile(() => Game);
        Assert.False(channel.Submit("kill_counter", "title", "a\nb", out var why));
        Assert.Equal(KilnText.T("emf.settings.why_line"), why);  // not the developer's exception text
        Assert.False(File.Exists(Commands));
    }

    [Fact]
    public void A_send_that_fails_takes_the_value_off_again_and_shows_why()
    {
        WriteIni("[kill_counter]\nscale=1\n");
        var s = Source();
        EmfSettingsStore.Channel = new Failing();
        Assert.True(s.Set("scale", 1.5));  // checked and accepted; the send is what failed
        Assert.Equal(1.0, Field("scale").Value);  // no pending value left over
        Assert.Equal(NotChanged(KilnText.T("emf.settings.why_write", ("why", "disk full"))), Field("scale").Error);
        EmfSettingsStore.Channel = new EmfCommandFile(() => Game);
        Assert.True(s.Set("scale", 1.5));
        Assert.Null(Field("scale").Error);
        Assert.Equal(1.5, Field("scale").Value);
    }

    private sealed class Failing : IEmfSettingsChannel
    {
        public bool Submit(string mod, string key, string value, out string why)
        {
            why = KilnText.T("emf.settings.why_write", ("why", "disk full"));
            return false;
        }
    }

    [Fact]
    public void The_writer_thread_sends_quick_changes_in_the_order_they_were_made_and_the_caller_never_waits_for_the_disk()
    {
        EmfSettingsStore.SubmitInline = false;
        var s = Source();
        var gate = new ManualResetEventSlim(false);
        EmfSettingsStore.Channel = new Slow(gate, new EmfCommandFile(() => Game));
        for (var i = 1; i <= 5; i++) Assert.True(s.Set("count", (double)i));
        Assert.False(File.Exists(Commands));  // returned while the first send still waits
        Assert.Equal(5.0, Field("count").Value);  // and shows the value
        gate.Set();
        EmfSettingsStore.Flush();
        Assert.Equal("set kill_counter count 1\nset kill_counter count 2\nset kill_counter count 3\nset kill_counter count 4\nset kill_counter count 5\n", Sent());
    }

    private sealed class Slow(ManualResetEventSlim gate, IEmfSettingsChannel inner) : IEmfSettingsChannel
    {
        public bool Submit(string mod, string key, string value, out string why)
        {
            gate.Wait(5000);
            return inner.Submit(mod, key, value, out why);
        }
    }

    [Fact]
    public void Every_locale_has_the_settings_texts_in_its_own_words()
    {
        string[] keys = ["locked", "not_changed", "hint_key", "hint_color", "hint_text", "hint_number", "why_switch", "why_number", "why_whole", "why_min", "why_max",
            "why_range", "why_choice", "why_option", "why_text", "why_color", "why_long", "why_breaks", "why_control", "why_quote", "why_line", "why_write",
            "why_link", "why_queued"];
        var dir = Path.Combine(RepoRoot(), "runtime", "locales");
        var files = Directory.GetFiles(dir, "*.json").Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(11, files.Length);
        var en = Flat(Path.Combine(dir, "en.json"));
        foreach (var f in files)
        {
            var t = Flat(f);
            foreach (var k in keys.Select(k => "emf.settings." + k))
            {
                Assert.True(t.TryGetValue(k, out var v) && v.Trim().Length > 0, $"{Path.GetFileName(f)} has no {k}");
                if (Path.GetFileName(f) != "en.json") Assert.True(v != en[k], $"{Path.GetFileName(f)}: {k} is English");
                foreach (var ph in new[] { "{why}", "{min}", "{max}" })
                    Assert.Equal(en[k].Contains(ph), v.Contains(ph));  // the same placeholders as English
            }
        }
    }

    private static Dictionary<string, string> Flat(string file)
    {
        var r = new Dictionary<string, string>(StringComparer.Ordinal);
        void Walk(System.Text.Json.JsonElement e, string path)
        {
            if (e.ValueKind == System.Text.Json.JsonValueKind.Object)
                foreach (var p in e.EnumerateObject()) Walk(p.Value, path.Length == 0 ? p.Name : path + "." + p.Name);
            else if (e.ValueKind == System.Text.Json.JsonValueKind.String) r[path] = e.GetString()!;
        }
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(file));
        Walk(doc.RootElement, "");
        return r;
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("no repository above " + source);
    }

    // ---- the rules of settings.cpp normalize, as the page applies them ----

    private EmfSettingDef WholeSlider()
    {
        // a whole-number slider: min 1, step 2 (so the steps are 1, 3, 5, 7, 9)
        WriteSchema(Schema.Replace("\"entries\": [", "\"entries\": [ { \"path\": \"kill_counter.level\", \"type\": \"int\", \"comment\": \"Level\", \"emfType\": \"slider\", \"label\": \"Level\", \"default\": 1, \"min\": 1, \"max\": 9, \"step\": 2 },"));
        Load();
        return EmfSettingsStore.Get(Id)!.Defs.Single(d => d.Key == "level");
    }

    [Theory]
    [InlineData(1.0, "1")]
    [InlineData(2.0, "3")]  // half a step up counts from the minimum, away from zero (not to the even step)
    [InlineData(3.0, "3")]
    [InlineData(4.0, "5")]
    [InlineData(1.9, "1")]
    [InlineData(6.0, "7")]
    [InlineData(8.0, "9")]
    [InlineData("4", "5")]
    public void A_whole_number_slider_snaps_to_its_step_counted_from_its_minimum(object value, string stored)
    {
        var d = WholeSlider();
        Assert.True(d.Whole);
        Assert.True(EmfSettingRules.TryStore(d, value, out var got, out _));
        Assert.Equal(stored, got);
    }

    [Fact]
    public void A_snap_past_the_maximum_is_refused_as_kiln_emf_does()
    {
        var d = WholeSlider();
        Assert.False(EmfSettingRules.TryStore(d, 10.0, out _, out var why));  // 10 snaps to 11
        Assert.Equal(Why("why_max:9"), why);
    }

    [Theory]
    [InlineData("count", "1.5")]
    [InlineData("count", 2.5)]
    [InlineData("radius", "30.2")]
    public void An_int_refuses_a_fraction_and_sends_nothing(string key, object value)
    {
        var s = Source();
        Assert.False(s.Set(key, value));
        Assert.Equal(NotChanged(Why("why_whole")), Field(key).Error);
        Assert.False(File.Exists(Commands));
    }

    [Fact]
    public void An_int_takes_a_whole_number_in_any_spelling()
    {
        var s = Source();
        Assert.True(s.Set("count", 7.0));
        Assert.True(s.Set("radius", "40.0"));
        Assert.Equal("set kill_counter count 7\nset kill_counter radius 40\n", Sent());
    }

    // ---- links and the retries ----

    [Fact]
    public void An_emf_folder_that_is_a_link_is_refused_before_it_is_used()
    {
        var other = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(other);
        TestLinks.Directory(Path.Combine(Game, "emf"), other);
        Assert.False(new EmfCommandFile(() => Game).Submit(Id, "scale", "2", out var why));
        Assert.Equal(KilnText.T("emf.settings.why_link"), why);
        Assert.Empty(Directory.GetFiles(other));
    }

    [Fact]
    public void A_schema_folder_that_is_a_link_gives_no_settings()
    {
        var other = Path.Combine(_root, "elsewhere-schema");
        Directory.CreateDirectory(Path.Combine(other, "emf"));
        File.WriteAllText(Path.Combine(other, "emf", Id + ".json"), Schema);
        Directory.Delete(Path.Combine(Config, ".schema"), true);
        TestLinks.Directory(Path.Combine(Config, ".schema"), other);
        Load();
        Assert.Null(EmfSettingsStore.Get(Id));
    }

    [Fact]
    public void A_mod_id_that_is_no_emf_id_reads_no_schema()
    {
        var odd = new EmfSettingsStore.ModRef("..", "Odd", Config);
        File.WriteAllText(Path.Combine(Config, ".schema", "emf", "...json"), Schema);
        EmfSettingsStore.Read(odd);
        EmfSettingsStore.Mods = () => [odd];
        Assert.Null(EmfSettingsStore.Get(".."));
    }

    [Fact]
    public void A_file_that_is_denied_for_a_moment_is_tried_again()
    {
        var denied = 3;  // the system's answer while a renamed file still counts as deleted
        EmfCommandFile.Open = path =>
        {
            if (denied-- > 0) throw new UnauthorizedAccessException("access denied");
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        };
        var s = Source();
        Assert.True(s.Set("scale", 2.0));
        Assert.Null(Field("scale").Error);
        Assert.Equal("set kill_counter scale 2\n", Sent());
        denied = int.MaxValue;  // and one that stays denied is said, after the last try
        Assert.True(s.Set("scale", 1.5));
        Assert.StartsWith(NotChanged("").Trim(), Field("scale").Error);
        Assert.Equal("set kill_counter scale 2\n", Sent());
    }

    [Fact]
    public void Flush_waits_for_the_send_that_is_under_way()
    {
        EmfSettingsStore.SubmitInline = false;
        var s = Source();
        var gate = new ManualResetEventSlim(false);
        EmfSettingsStore.Channel = new Slow(gate, new EmfCommandFile(() => Game));
        Assert.True(s.Set("count", 3.0));
        Task.Run(() => { Thread.Sleep(300); gate.Set(); }, TestContext.Current.CancellationToken);
        EmfSettingsStore.Flush();
        Assert.Equal("set kill_counter count 3\n", Sent());  // not before the send is done, however long it takes
    }

    // ---- an empty file, a locked form, a reopened page ----

    [Fact]
    public void An_empty_command_file_is_not_a_command_that_waits()
    {
        var channel = new EmfCommandFile(() => Game);
        Directory.CreateDirectory(Path.GetDirectoryName(Commands)!);
        Assert.False(channel.Waiting());  // none
        File.WriteAllText(Commands, "");  // kiln-emf leaves such a file where it is
        Assert.False(channel.Waiting());
        File.WriteAllText(Commands, "set kill_counter show 0\n");
        Assert.True(channel.Waiting());
        File.WriteAllText(Commands, "");
        WriteIni("[kill_counter]\nscale=1\n");
        var s = Source();
        Assert.True(s.Set("scale", 1.5));
        _now += EmfSettingsStore.PendingMs;
        File.WriteAllText(Commands, "");  // taken and nothing waits
        Load();
        Assert.Equal(1.0, Field("scale").Value);
    }

    [Fact]
    public void A_refusal_goes_when_the_form_is_locked()
    {
        var s = Source();
        Assert.False(s.Set("count", 25.0));
        Assert.NotNull(Field("count").Error);
        _hosting = false;  // the world is left, or a world of someone else is joined
        Assert.All(Fields(), f => Assert.Null(f.Error));
        _hosting = true;  // and when it is up again the old refusal does not come back
        Assert.All(Fields(), f => Assert.Null(f.Error));
    }

    [Fact]
    public void A_change_still_shows_when_the_page_is_opened_again_after_the_time_while_its_command_waits()
    {
        WriteIni("[kill_counter]\nscale=1\n");
        var s = Source();
        Assert.True(s.Set("scale", 1.5));
        Load();  // the page's last read: the command waits (the world is paused)
        _now += 10 * EmfSettingsStore.PendingMs;  // the page was closed far longer than the time
        var reads = HoldReads();  // the worker's read does not run until the test says
        // opened again: the owner is asked before the new read is done
        var m = EmfSettingsStore.Get(Id)!;
        Assert.Single(reads);
        Assert.Equal("1.5", EmfSettingsStore.Shown(m)["scale"]);
        Assert.Equal(1.5, s.Owner().Fields.Single(f => f.Key == "scale").Value);
        File.Delete(Commands);  // the world steps and takes it, refusing it
        Load();
        Assert.Equal("1", EmfSettingsStore.Shown(EmfSettingsStore.Get(Id)!)["scale"]);
    }

    // the reads a page's ask starts, kept for the test to run (or not) where it chooses: no worker, no timing
    private static List<Action> HoldReads()
    {
        var held = new List<Action>();
        EmfSettingsStore.Background = held.Add;
        return held;
    }

    // a channel the test steps in: DuringWait runs once, in the first Waiting() asked, after the answer is known
    private sealed class Hooked(IEmfSettingsChannel inner) : IEmfSettingsChannel
    {
        public Action? DuringWait;
        public bool Submit(string mod, string key, string value, out string why) => inner.Submit(mod, key, value, out why);

        public bool Waiting()
        {
            var answer = inner.Waiting();
            var hook = DuringWait;
            DuringWait = null;
            hook?.Invoke();
            return answer;
        }
    }

    // the first send fails once the gate opens, the next goes through
    private sealed class FirstFails(ManualResetEventSlim gate) : IEmfSettingsChannel
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public bool Submit(string mod, string key, string value, out string why)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                gate.Wait(5000);
                why = "disk full";
                return false;
            }
            why = "";
            return true;
        }
    }

    [Fact]
    public void A_read_is_stamped_with_the_time_it_began()
    {
        WriteIni("[kill_counter]\nscale=1\n");
        var s = Source();
        var hooked = new Hooked(new EmfCommandFile(() => Game));
        EmfSettingsStore.Channel = hooked;
        HoldReads();
        _now = 2000;
        hooked.DuringWait = () =>  // the player changes the value while the files are read
        {
            _now = 3000;
            Assert.True(s.Set("scale", 1.5));
            _now = 3500;
        };
        Load();
        // the read began before the change: it must not count as a read after it
        Assert.Equal(2000, EmfSettingsStore.Get(Id)!.ReadAtMs);
    }

    [Fact]
    public void An_older_read_does_not_take_back_that_a_command_waits()
    {
        WriteIni("[kill_counter]\nscale=1\n");
        var s = Source();
        var hooked = new Hooked(new EmfCommandFile(() => Game));
        EmfSettingsStore.Channel = hooked;
        HoldReads();
        hooked.DuringWait = () => Assert.True(s.Set("scale", 1.5));  // sent while this read is under way, after it found nothing waiting
        Load();
        Assert.True(File.Exists(Commands));
        _now += 10 * EmfSettingsStore.PendingMs;
        Assert.Equal("1.5", EmfSettingsStore.Shown(EmfSettingsStore.Get(Id)!)["scale"]);  // the command still waits
    }

    [Fact]
    public void A_refusal_of_an_older_write_goes_when_a_newer_one_is_sent()
    {
        EmfSettingsStore.SubmitInline = false;
        var s = Source();
        var gate = new ManualResetEventSlim(false);
        var channel = new FirstFails(gate);
        EmfSettingsStore.Channel = channel;
        Assert.True(s.Set("scale", 1.5));  // the writer holds this one
        Assert.True(s.Set("scale", 2.0));
        gate.Set();  // it fails, the newer goes through
        EmfSettingsStore.Flush();
        Assert.Equal(2, channel.Calls);
        Assert.Null(Field("scale").Error);
    }

    [Fact]
    public void A_change_sent_just_before_the_page_closes_still_shows_when_it_is_opened_again()
    {
        WriteIni("[kill_counter]\nscale=1\n");
        var s = Source();
        Load();  // the last read: nothing waits yet
        Assert.True(s.Set("scale", 1.5));  // sent; the page closes before it reads again
        _now += 10 * EmfSettingsStore.PendingMs;
        var reads = HoldReads();
        Assert.Equal("1.5", EmfSettingsStore.Shown(EmfSettingsStore.Get(Id)!)["scale"]);
        foreach (var read in reads) read();  // the page's read, run here and now: the command still waits
        Assert.Equal("1.5", EmfSettingsStore.Shown(EmfSettingsStore.Get(Id)!)["scale"]);
    }

    private const string Loose = """
        {
          "format": 1, "source": "emf", "id": "kill_counter", "mod": "kill_counter", "name": "Kill Counter",
          "entries": [
            { "path": "kill_counter.gain", "type": "float", "emfType": "slider", "label": "Gain", "default": 0.5, "min": 0, "max": 1 },
            { "path": "kill_counter.offset", "type": "float", "emfType": "slider", "label": "Offset", "default": 1.5, "min": 0.5, "max": 4.5, "step": 1 }
          ]
        }
        """;

    [Fact]
    public void A_value_within_the_slack_past_a_bound_is_sent_as_the_bound()
    {
        WriteSchema(Loose);
        var s = Source();
        Assert.True(s.Set("gain", -1e-11));  // settings.cpp refuses "-1E-11" for a minimum of 0
        Assert.Equal("set kill_counter gain 0\n", Sent());
        Assert.True(s.Set("gain", 1 + 1e-11));
        Assert.EndsWith("set kill_counter gain 1\n", Sent());
        Assert.False(s.Set("gain", -0.001));
    }

    [Fact]
    public void A_slider_shows_the_decimals_of_its_minimum_as_well_as_of_its_step()
    {
        WriteSchema(Loose);
        Assert.Equal(1, Field("offset").Digits);  // 0.5, 1.5, 2.5 ... with a step of 1
        Assert.Equal(2, Field("gain").Digits);  // no step: the span's rule
    }

    // ---- where no server world steps ----

    [Fact]
    public void Outside_a_world_this_player_hosts_the_fields_show_but_are_locked_and_nothing_is_sent()
    {
        _hosting = false;  // the main menu, a loading screen, a game joined as a guest
        var s = Source();
        var fields = s.Owner().Fields;
        Assert.Equal(9, fields.Count);
        Assert.All(fields, f =>
        {
            Assert.Equal(KilnText.T("emf.settings.locked"), f.Locked);
            Assert.False(f.Editable);
        });
        Assert.Equal(1.0, Field("scale").Value);  // the ini's values still show
        Assert.Equal(SettingsMarker.None, s.Owner().Marker);  // a locked value is never "modified"
        Assert.False(s.Set("scale", 2.0));
        Assert.False(File.Exists(Commands));
        _hosting = true;  // the world is up: the same form is open
        Assert.All(Fields(), f => Assert.Null(f.Locked));
        Assert.True(s.Set("scale", 2.0));
    }

    [Fact]
    public void Without_kiln_client_nothing_is_taken_to_step_and_the_form_is_locked()
    {
        EmfSettingsStore.ResetForTests();  // the default: the session state kiln.client reports; none here
        Assert.Equal(KilnText.T("emf.settings.locked"), EmfSettingsStore.LockedNow());
    }

    // ---- the change just sent ----

    [Fact]
    public void A_change_shows_at_once_until_the_ini_has_it_or_a_few_seconds_are_over()
    {
        WriteIni("[kill_counter]\nscale=1\nmode=1\n");
        var s = Source();
        Assert.True(s.Set("scale", 1.5));
        Assert.True(s.Set("mode", "2"));
        Assert.Equal(1.5, Field("scale").Value);  // the ini still says 1: the page does not flicker back
        Assert.Equal("2", Field("mode").Value);
        _now += 400;
        Load();  // read again before kiln-emf wrote
        Assert.Equal(1.5, Field("scale").Value);
        WriteIni("[kill_counter]\nscale=1.5\nmode=1\n");  // kiln-emf saved the scale
        _now += 400;
        Load();
        Assert.Equal(1.5, Field("scale").Value);  // the ini's own now
        Assert.Equal("2", Field("mode").Value);  // still waiting for its turn
        File.Delete(Commands);  // kiln-emf took the file
        Load();
        _now += EmfSettingsStore.PendingMs;  // and refused the mode: the old value is the truth again
        Load();
        Assert.Equal("1", Field("mode").Value);
        Assert.Equal(1.5, Field("scale").Value);
    }

    [Fact]
    public void A_change_keeps_showing_while_its_command_waits_to_be_taken()
    {
        // the pause menu of a world hosted offline stops the world: kiln-emf takes the file only when it steps again
        WriteIni("[kill_counter]\nscale=1\n");
        var s = Source();
        Assert.True(s.Set("scale", 1.5));
        for (var i = 0; i < 10; i++)  // far longer than PendingMs, the page reading once a second
        {
            _now += 1000;
            Load();
            Assert.Equal(1.5, Field("scale").Value);
        }
        File.Delete(Commands);  // the world steps again: taken, applied and saved
        WriteIni("[kill_counter]\nscale=1.5\n");
        _now += 1000;
        Load();
        Assert.Equal(1.5, Field("scale").Value);
    }

    [Fact]
    public void A_value_put_back_before_the_ini_changed_is_not_taken_for_the_ini()
    {
        WriteIni("[kill_counter]\nscale=1\n");
        var s = Source();
        Assert.True(s.Set("scale", 1.5));
        Assert.True(s.Set("scale", 1.0));  // back to what the ini has, in the same breath
        Assert.Equal(1.0, Field("scale").Value);
        Assert.Equal("set kill_counter scale 1.5\nset kill_counter scale 1\n", Sent());
        _now += 400;
        WriteIni("[kill_counter]\nscale=1.5\n");  // the first command's save is what the ini shows for a moment
        Load();
        Assert.Equal(1.0, Field("scale").Value);
    }

    [Fact]
    public void The_pages_target_sends_through_the_owner_id()
    {
        Load();
        var target = new SettingsOwners.Target();
        target.Set(Id, "scale", 0.75);
        Assert.Equal(1, target.Revision);
        Assert.Equal("set kill_counter scale 0.75\n", Sent());
        target.Set("nobody", "scale", 0.75);
        Assert.Equal("set kill_counter scale 0.75\n", Sent());
    }

    [Fact]
    public void A_form_of_these_fields_edits_through_the_editor_and_undoes()
    {
        var s = Source();
        var target = new SettingsOwners.Target();
        var editor = new SettingsEditor();
        editor.Change(target, Id, Field("show"), false, inGesture: false, 0);
        editor.Change(target, Id, Field("scale"), 2.0, inGesture: true, 10);  // a drag: not sent while it moves (LiveDrag is off)
        Assert.Equal("set kill_counter show 0\n", Sent());
        editor.End(target, Id, "scale", 20);
        Assert.Equal("set kill_counter show 0\nset kill_counter scale 2\n", Sent());
        Assert.True(editor.Undo(target, Id, 30));
        Assert.EndsWith("set kill_counter scale 1\n", Sent());
        Assert.NotNull(s);
    }

    // ---- Kiln's own ----

    [Fact]
    public void Kiln_keeps_its_own_source_and_comes_first()
    {
        Assert.NotNull(SettingsOwners.Source(SettingsOwners.KilnId));
        Assert.IsNotType<EmfSettingsSource>(SettingsOwners.Source(SettingsOwners.KilnId));
        Load();
        Assert.Equal([SettingsOwners.KilnId, Id], SettingsOwners.Ids());
        Assert.True(SettingsOwners.Has(SettingsOwners.KilnId));
    }
}

// a Kiln mod's source is what it was: a mod of Kiln with a typed config keeps its own source and form, even where an EMF mod has its id
[Collection(UiSerial.Name)]
public sealed class KilnModSourceTests : IDisposable
{
    private const string Mod = "flame-altars";
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-emf-settings-kiln-" + Guid.NewGuid().ToString("N"));
    private readonly ModContext _mod;

    public KilnModSourceTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        KilnPaths.Root = _root;
        KilnPaths.Config = null!;
        Config.Reset();
        ConfigScreens.ResetForTests();
        SettingsOwners.ResetForTests();
        SettingsActions.ResetForTests();
        EmfSettingsStore.ResetForTests();
        ModCatalog.SetForTests(new CatalogSnapshot { ReadAtMs = Environment.TickCount64, Version = 1 });
        _mod = HostAccess.CreateContext(new ModInfo(Mod, "Flame Altars", "1.0.0", _root), 0, _root);
        var previous = HostAccess.Current;
        HostAccess.Current = _mod;
        try { Config.Register<Kiln.SettingsPageTests.AltarConfig>(); }
        finally { HostAccess.Current = previous; }
    }

    public void Dispose()
    {
        EmfSettingsStore.ResetForTests();
        ConfigScreens.ResetForTests();
        SettingsOwners.ResetForTests();
        SettingsActions.ResetForTests();
        ModCatalog.SetForTests(null);
        _mod.Retire();
        Config.Reset();
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = null!;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    [Fact]
    public void A_mod_with_a_typed_config_is_the_same_with_an_emf_mod_of_the_id_beside_it()
    {
        var before = SettingsOwners.Source(Mod)!.Owner();
        Assert.IsNotType<EmfSettingsSource>(SettingsOwners.Source(Mod));
        Assert.Equal(7, before.Fields.Count);
        Assert.Equal([Mod], SettingsOwners.ModIds());

        // an EMF mod of the same id with settings of its own: Kiln's owner stays, and no EMF field joins it
        Directory.CreateDirectory(Path.Combine(_root, "config", ".schema", "emf"));
        File.WriteAllText(Path.Combine(_root, "config", ".schema", "emf", Mod + ".json"),
            "{\"format\":1,\"id\":\"flame-altars\",\"entries\":[{\"path\":\"flame-altars.x\",\"type\":\"bool\",\"emfType\":\"bool\",\"default\":true}]}");
        var emf = new EmfSettingsStore.ModRef(Mod, "Flame Altars", Path.Combine(_root, "config"));
        EmfSettingsStore.Mods = () => [emf];
        EmfSettingsStore.Read(emf);
        Assert.True(EmfSettingsStore.Has(Mod));
        Assert.Equal([Mod], SettingsOwners.ModIds());  // one row
        Assert.IsNotType<EmfSettingsSource>(SettingsOwners.Source(Mod));
        var after = SettingsOwners.Source(Mod)!.Owner();
        Assert.Equal(before.Fields.Select(f => f.Key), after.Fields.Select(f => f.Key));
        Assert.Equal((before.Name, before.HasPage, before.HasActions), (after.Name, after.HasPage, after.HasActions));
        // and Kiln's own change still goes to its config
        Assert.True(SettingsOwners.Source(Mod)!.Set(after.Fields.First(f => f.Key.EndsWith("/greeting", StringComparison.Ordinal)).Key, "Hail"));
    }

    [Fact]
    public void A_mod_Kiln_has_nothing_for_is_not_listed()
    {
        Assert.Null(SettingsOwners.Source("nobody"));
        Assert.False(SettingsOwners.Has("nobody"));
    }
}
