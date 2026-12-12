// SPDX-License-Identifier: MIT
// EMF mods' settings through kiln-emf's private service "kiln.emf.settings" (EmfSettingsService.cs, EmfSettings.cs): the choice of
// the service or the command file, the values read from kiln-emf by its generation (no ini), the change shown while it is sent,
// each answer's code in the player's words, the lock by the mod's side, texts sent as they are, the native table's marshalling,
// and the Keys page's EMF rows on the same path. No game: a fake service, and a fake native table made of function pointers.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.EmfSettingsServiceTests;

internal sealed class FakeService : IEmfSettingsService
{
    private readonly object _gate = new();
    private uint _generation = 7;
    public readonly Dictionary<string, string> Values = new(StringComparer.OrdinalIgnoreCase);  // "mod/key"
    public readonly List<string> Sets = [];
    public readonly Dictionary<string, int> Answers = new(StringComparer.OrdinalIgnoreCase);    // key -> code to answer
    public string Why = "";
    public Func<string, string> Store = static v => v;  // what kiln-emf keeps of a value it takes
    public int Gets;
    public Action<string>? BeforeSet;

    public uint Generation { get { lock (_gate) return _generation; } }

    public int Set(string mod, string key, string value, out string why)
    {
        BeforeSet?.Invoke(value);
        lock (_gate)
        {
            Sets.Add($"{mod} {key} {value}");
            why = Why;
            if (Answers.TryGetValue(key, out var code) && code != 0) return code;
            var stored = Store(value);
            if (!Values.TryGetValue(mod + "/" + key, out var old) || old != stored) _generation++;
            Values[mod + "/" + key] = stored;
            why = "";
            return 0;
        }
    }

    public bool TryGet(string mod, string key, out string value)
    {
        lock (_gate)
        {
            Gets++;
            return Values.TryGetValue(mod + "/" + key, out value!) || (value = "") is null;
        }
    }

    /// <summary>kiln-emf changes a value by itself (a mod's setting_set, a command): the generation moves.</summary>
    public void Poke(string mod, string key, string value)
    {
        lock (_gate)
        {
            Values[mod + "/" + key] = value;
            _generation++;
        }
    }
}

[Collection(UiSerial.Name)]
public sealed class EmfSettingsServiceTests : IDisposable
{
    private const string Id = "kill_counter";

    private static string Schema(string kind) => $$"""
        {
          "format": 1, "source": "emf", "file": "emf/kill_counter.ini", "valueFormat": "ini", "id": "kill_counter", "mod": "kill_counter",
          "modVersion": "1.2.0", "kind": "{{kind}}", "name": "Kill Counter",
          "entries": [
            { "path": "kill_counter.enabled", "type": "bool", "default": true, "requiresRestart": true, "emfType": "bool" },
            { "path": "kill_counter.show", "type": "bool", "requiresRestart": false, "emfType": "bool", "label": "Show counter", "default": true, "group": "Display" },
            { "path": "kill_counter.scale", "type": "float", "requiresRestart": false, "emfType": "slider", "label": "Scale", "default": 1.0, "min": 0.5, "max": 2.0, "step": 0.25, "group": "Display" },
            { "path": "kill_counter.count", "type": "int", "requiresRestart": false, "emfType": "int", "label": "Digits", "default": 5, "min": 1, "max": 20, "group": "Display" },
            { "path": "kill_counter.hotkey", "type": "string", "requiresRestart": false, "emfType": "keybind", "label": "Toggle key", "default": "F3", "group": "Look" },
            { "path": "kill_counter.title", "type": "string", "requiresRestart": false, "emfType": "text", "label": "Title", "default": "Kills", "maxLength": 40, "group": "Look" }
          ]
        }
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-emf-service-" + Guid.NewGuid().ToString("N"));
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly FakeService _svc = new();
    private readonly List<Action> _jobs = [];
    private long _now = 1000;
    private bool _hosting = true;

    private string Config => Path.Combine(_root, "config");
    private string Game => Path.Combine(_root, "game");
    private string Commands => Path.Combine(Game, "emf", "commands.txt");
    private EmfSettingsStore.ModRef Mod => new(Id, "Kill Counter", Config, Path.Combine(_root, "mods", Id));

    public EmfSettingsServiceTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        Directory.CreateDirectory(Path.Combine(Config, ".schema", "emf"));
        Directory.CreateDirectory(Path.Combine(Config, "emf"));
        Directory.CreateDirectory(Game);
        EmfSettingsStore.ResetForTests();
        EmfSettingsStore.Mods = () => [Mod];
        EmfSettingsStore.GameDir = () => Game;
        EmfSettingsStore.Hosting = () => _hosting;
        EmfSettingsStore.Clock = () => _now;
        EmfSettingsStore.Background = _jobs.Add;
        EmfSettingsStore.SubmitInline = true;
        EmfSettingsStore.Service = () => _svc;
        ModCatalog.SetForTests(new CatalogSnapshot { ReadAtMs = Environment.TickCount64, Version = 1 });
        SettingsOwners.ResetForTests();
        SettingsOwners.GraphicsListed = false;
        WriteSchema("common");
        _svc.Values[Id + "/count"] = "9";
        _svc.Values[Id + "/title"] = "Kills";
    }

    public void Dispose()
    {
        UiEngine.ResetCaptureForTests();
        EmfSettingsStore.ResetForTests();
        SettingsOwners.ResetForTests();
        ModCatalog.SetForTests(null);
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    // The store parses the schema again only when its time stamp or size changed (EmfSettingsStore.SchemaOf). "client", "server" and
    // "common" have the same length, and two writes within the file system's time step get the same time, so a rewrite here gives
    // the file a time of its own: the next read sees a new schema every time, not when the clock has moved.
    private int _schemaWrites;

    private void WriteSchema(string kind)
    {
        var path = Path.Combine(Config, ".schema", "emf", Id + ".json");
        File.WriteAllText(path, Schema(kind));
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++_schemaWrites));
    }
    private void WriteIni(string text) => File.WriteAllText(Path.Combine(Config, "emf", Id + ".ini"), text);
    private void Load() => EmfSettingsStore.Read(Mod);

    private ISettingsSource Source()
    {
        Load();
        return SettingsOwners.Source(Id)!;
    }

    private IReadOnlyList<SettingField> Fields() => Source().Owner().Fields;
    private SettingField Field(string key) => Fields().Single(f => f.Key == key);
    private string Sent() => File.Exists(Commands) ? File.ReadAllText(Commands) : "";
    private static string NotChanged(string why) => KilnText.T("emf.settings.not_changed", ("why", why));

    [Fact]
    public void With_the_service_a_change_goes_to_it_in_stored_form_and_not_to_the_command_file()
    {
        Assert.True(Source().Set("count", 12.0));
        Assert.True(Source().Set("show", false));
        Assert.True(Source().Set("scale", 1.3));  // snapped to the step before it is sent, as kiln-emf would
        Assert.Equal([$"{Id} count 12", $"{Id} show 0", $"{Id} scale 1.25"], _svc.Sets);
        Assert.Equal("", Sent());
        Assert.False(File.Exists(Commands));
    }

    [Fact]
    public void Without_the_service_a_change_still_goes_to_the_command_file_and_the_values_are_the_inis()
    {
        EmfSettingsStore.Service = () => null;
        WriteIni("[kill_counter]\ncount=3\n");
        Assert.Equal(3.0, Field("count").Value);  // the ini's, not the service's 9
        Assert.True(Source().Set("count", 4.0));
        Assert.Equal($"set {Id} count 4\n", Sent());
        Assert.Empty(_svc.Sets);
        Assert.Equal(0u, EmfSettingsStore.Generation);
    }

    [Fact]
    public void The_values_come_from_kiln_emf_and_the_ini_is_not_read()
    {
        WriteIni("[kill_counter]\ncount=3\nscale=2\nshow=0\n");
        var count = Field("count");
        Assert.Equal(9.0, count.Value);
        Assert.Equal(1.0, Field("scale").Value);  // kiln-emf has no value: the schema's default
        Assert.Equal(true, Field("show").Value);
        _svc.Poke(Id, "count", "11");
        Assert.Equal(11.0, Field("count").Value);
        File.Delete(Path.Combine(Config, "emf", Id + ".ini"));
        Assert.Equal(11.0, Field("count").Value);  // no file needed
        Assert.Equal(_svc.Generation, EmfSettingsStore.Generation);
    }

    [Fact]
    public void A_new_generation_reads_the_values_at_once_and_an_unchanged_one_asks_for_none()
    {
        Assert.Null(EmfSettingsStore.Get(Id));  // not read yet: the read waits for its worker
        Assert.Single(_jobs);
        _jobs.Single()();
        _jobs.Clear();
        Assert.Equal(9.0, EmfSettingFields.Of(EmfSettingsStore.Get(Id)!, EmfSettingsStore.Shown(EmfSettingsStore.Get(Id)!), null).Single(f => f.Key == "count").Value);
        Assert.Empty(_jobs);  // the generation is the same, the second is not over
        var gets = _svc.Gets;
        _now += EmfSettingsStore.ReadEveryMs + 1;
        EmfSettingsStore.Get(Id);  // the schema's time stamp is looked at again, the values are not asked for
        Assert.Single(_jobs);
        _jobs.Single()();
        _jobs.Clear();
        Assert.Equal(gets, _svc.Gets);
        _svc.Poke(Id, "count", "15");  // kiln-emf changed it: no waiting for the second
        EmfSettingsStore.Get(Id);
        Assert.Single(_jobs);
        _jobs.Single()();
        Assert.Equal("15", EmfSettingsStore.Get(Id)!.Values["count"]);
        Assert.True(_svc.Gets > gets);
    }

    [Fact]
    public void A_change_shows_where_it_is_going_until_the_values_are_read_at_the_new_generation_with_no_time_limit()
    {
        _svc.Store = static v => v == "1.5" ? "1.25" : v;  // kiln-emf keeps its own form
        Load();
        var m = EmfSettingsStore.Get(Id)!;
        Assert.True(EmfSettingsStore.Change(m, m.Defs.Single(d => d.Key == "scale"), 1.5));
        Assert.Equal("1.5", EmfSettingsStore.Shown(EmfSettingsStore.Get(Id)!)["scale"]);  // answered, not read yet
        _now += 100 * EmfSettingsStore.PendingMs;
        Assert.Equal("1.5", EmfSettingsStore.Shown(EmfSettingsStore.Get(Id)!)["scale"]);  // nothing times out
        Load();
        Assert.Equal("1.25", EmfSettingsStore.Shown(EmfSettingsStore.Get(Id)!)["scale"]);  // kiln-emf's value now
        Assert.Equal(1.25, Field("scale").Value);
    }

    [Fact]
    public void A_change_that_is_the_same_value_leaves_no_trace_behind()
    {
        Load();
        var m = EmfSettingsStore.Get(Id)!;
        Assert.True(EmfSettingsStore.Change(m, m.Defs.Single(d => d.Key == "count"), 9.0));  // already so: kiln-emf's generation does not move
        Load();
        Assert.Equal("9", EmfSettingsStore.Shown(EmfSettingsStore.Get(Id)!)["count"]);
        Assert.Null(EmfSettingsStore.ErrorOf(Id, "count"));
    }

    [Theory]
    [InlineData(1, "why_argument")]
    [InlineData(2, "why_unknown_mod")]
    [InlineData(3, "locked")]
    [InlineData(200, "why_number")]
    [InlineData(201, "why_whole")]
    [InlineData(202, "why_min:1")]  // the count's own minimum
    [InlineData(203, "why_max:20")]
    [InlineData(204, "why_range")]
    [InlineData(205, "why_switch")]
    [InlineData(206, "why_choice")]
    [InlineData(207, "why_option")]
    [InlineData(208, "why_color")]
    [InlineData(209, "why_breaks")]
    [InlineData(210, "why_long")]
    [InlineData(211, "why_no_setting")]
    [InlineData(212, "why_switch_key")]
    public void Every_code_kiln_emf_answers_has_its_own_words_and_the_old_value_stays(int code, string words)
    {
        _svc.Answers["count"] = code;
        _svc.Why = "english words for the log";
        Assert.True(Source().Set("count", 12.0));  // accepted for sending: the answer comes from the writer
        var text = words.Contains(':')
            ? KilnText.T("emf.settings." + words.Split(':')[0], (words.StartsWith("why_min") ? "min" : "max", words.Split(':')[1]))
            : KilnText.T("emf.settings." + words);
        var field = Field("count");
        Assert.Equal(NotChanged(text), field.Error);
        Assert.Equal(9.0, field.Value);  // what was being sent is taken off
        Assert.DoesNotContain("english words", field.Error);
        Assert.Equal(9, int.Parse(_svc.Values[Id + "/count"]));
    }

    [Theory]
    [InlineData(999, "boom", "boom")]
    [InlineData(7, "", "#7")]
    [InlineData(-1, "", "#-1")]
    public void A_code_the_page_does_not_know_shows_kiln_emfs_english_words_or_its_number(int code, string why, string shown)
    {
        _svc.Answers["count"] = code;
        _svc.Why = why;
        Assert.True(Source().Set("count", 12.0));
        Assert.Equal(NotChanged(KilnText.T("emf.settings.why_other", ("why", shown))), Field("count").Error);
    }

    [Fact]
    public void A_service_that_throws_is_a_refusal_not_an_end_of_the_writer()
    {
        EmfSettingsStore.Service = () => new Throwing();
        Assert.True(Source().Set("count", 12.0));
        Assert.StartsWith(NotChanged(KilnText.T("emf.settings.why_other", ("why", "gone"))).Split("gone")[0], Field("count").Error);
        Assert.Contains("gone", Field("count").Error);
    }

    private sealed class Throwing : IEmfSettingsService
    {
        public uint Generation => 1;
        public int Set(string mod, string key, string value, out string why) => throw new InvalidOperationException("gone");
        public bool TryGet(string mod, string key, out string value) { value = ""; return false; }
    }

    [Fact]
    public void A_new_refusal_replaces_the_old_one_and_a_later_success_takes_it_off()
    {
        _svc.Answers["count"] = 203;
        Source().Set("count", 12.0);
        Assert.NotNull(Field("count").Error);
        _svc.Answers.Clear();
        Source().Set("count", 13.0);
        Assert.Null(Field("count").Error);
    }

    [Fact]
    public void A_value_is_checked_here_before_it_is_sent_with_the_same_words()
    {
        Assert.False(Source().Set("count", 2.5));  // an int field
        Assert.Equal(NotChanged(KilnText.T("emf.settings.why_whole")), Field("count").Error);
        Assert.False(Source().Set("count", 99.0));
        Assert.Equal(NotChanged(KilnText.T("emf.settings.why_max", ("max", "20"))), Field("count").Error);
        Assert.Empty(_svc.Sets);
    }

    [Fact]
    public void The_switch_is_never_sent_from_this_page()
    {
        Assert.False(Source().Set("enabled", false));
        Assert.Empty(_svc.Sets);
        Assert.DoesNotContain(Fields(), f => f.Key == "enabled");
    }

    [Fact]
    public void A_text_goes_as_it_is_with_quotes_and_spaces_and_the_command_file_would_have_refused_them()
    {
        Assert.True(Source().Set("title", "say \"hi\"  now"));
        Assert.True(Source().Set("title", ""));
        Assert.Equal([$"{Id} title say \"hi\"  now", $"{Id} title "], _svc.Sets);
        // a line break is no value anywhere
        Assert.False(Source().Set("title", "a\nb"));
        Assert.Equal(2, _svc.Sets.Count);
        EmfSettingsStore.Service = () => null;
        Assert.False(Source().Set("title", "say \"hi\""));
        Assert.Equal(NotChanged(KilnText.T("emf.settings.why_quote")), Field("title").Error);
    }

    [Fact]
    public void Kiln_emf_has_the_last_word_on_what_is_locked_and_the_form_shows_what_it_would_say_by_the_mods_side()
    {
        _hosting = false;
        // a mod for both sides, or none given ("common" in the schema): locked as before
        Assert.Equal(KilnText.T("emf.settings.locked"), EmfSettingsStore.LockedFor(null));
        Assert.All(Fields(), f => Assert.Equal(KilnText.T("emf.settings.locked"), f.Locked));
        // a client mod: not locked where no server world runs, with the service
        WriteSchema("client");
        _now += EmfSettingsStore.ReadEveryMs + 1;
        Assert.All(Fields(), f => Assert.Null(f.Locked));
        Assert.Null(EmfSettingsStore.LockedFor(EmfSettingsStore.Get(Id)));
        Assert.True(Source().Set("count", 12.0));
        Assert.Equal([$"{Id} count 12"], _svc.Sets);
        // a server mod: locked in the form, and kiln-emf's own answer wins when it is asked anyway
        WriteSchema("server");
        _now += EmfSettingsStore.ReadEveryMs + 1;
        Assert.All(Fields(), f => Assert.NotNull(f.Locked));
        _svc.Answers["count"] = 3;
        var m = EmfSettingsStore.Get(Id)!;
        Assert.True(EmfSettingsStore.Change(m, m.Defs.Single(d => d.Key == "count"), 14.0));
        Assert.Equal(NotChanged(KilnText.T("emf.settings.locked")), EmfSettingsStore.ErrorOf(Id, "count"));
        // hosting: every mod
        _hosting = true;
        Assert.All(Fields(), f => Assert.Null(f.Locked));
    }

    [Fact]
    public void Without_the_service_a_client_mod_is_locked_where_no_server_world_steps_as_before()
    {
        EmfSettingsStore.Service = () => null;
        WriteSchema("client");
        _hosting = false;
        Assert.All(Fields(), f => Assert.Equal(KilnText.T("emf.settings.locked"), f.Locked));
        Assert.False(Source().Set("count", 12.0));
        Assert.False(File.Exists(Commands));
        _hosting = true;
        Assert.True(Source().Set("count", 12.0));
        Assert.Equal($"set {Id} count 12\n", Sent());
    }

    [Fact]
    public void The_schemas_kind_is_read_as_the_mods_side()
    {
        Assert.Equal("client", EmfSchema.Parse(Id, Encoding.UTF8.GetBytes(Schema("client")))!.Kind);
        Assert.Equal("", EmfSchema.Parse(Id, "{ \"id\": \"kill_counter\", \"entries\": [] }"u8)!.Kind);
        Assert.Equal("server", EmfSchema.Parse(Id, Encoding.UTF8.GetBytes(Schema("Server")))!.Kind);
    }

    [Fact]
    public void The_service_seam_is_asked_again_after_a_reset_and_a_throwing_seam_means_no_service()
    {
        EmfSettingsStore.ResetForTests();
        Assert.Null(EmfSettingsStore.Service());  // no kiln-emf in this process
        EmfSettingsStore.Service = static () => throw new InvalidOperationException("no backend");
        Assert.Equal(0u, EmfSettingsStore.Generation);
        EmfSettingsStore.Mods = () => [Mod];
        EmfSettingsStore.Hosting = () => true;
        Assert.NotNull(Source());  // reads the ini, as without the service
    }

    // ---- the Keys page's EMF rows on the same path ----

    [Fact]
    public void The_keys_pages_rows_come_from_the_service_are_set_through_it_and_unlock_for_a_client_mod()
    {
        _svc.Values[Id + "/hotkey"] = "G";
        _hosting = false;
        WriteSchema("client");
        Load();
        var row = EmfKeyRows.Collect().Single();
        Assert.Equal(("hotkey", "G", null), (row.Key, row.Value, row.Locked));
        Assert.True(EmfKeyRows.Set(row, "K", out var why));
        Assert.Equal("", why);
        Assert.Equal([$"{Id} hotkey K"], _svc.Sets);
        Assert.False(File.Exists(Commands));
        Load();
        Assert.Equal("K", EmfKeyRows.Collect().Single().Value);
        // a refusal is on the row
        _svc.Answers["hotkey"] = 209;
        Assert.True(EmfKeyRows.Set(row, "J", out _));
        Assert.Equal(NotChanged(KilnText.T("emf.settings.why_breaks")), EmfKeyRows.Collect().Single().Error);
        // a server mod is locked where no server world steps
        WriteSchema("common");
        _now += EmfSettingsStore.ReadEveryMs + 1;
        Load();
        Assert.Equal(KilnText.T("emf.settings.locked"), EmfKeyRows.Collect().Single().Locked);
    }

    [Fact]
    public void An_older_service_refusal_cannot_cover_a_newer_edit()
    {
        var source = Source();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var second = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        _svc.Answers["count"] = 203;
        _svc.BeforeSet = value =>
        {
            if (value == "12")
            {
                started.Set();
                release.Wait(5000);
            }
            else
            {
                _svc.Answers.Clear();
                second.Set();
                finish.Wait(5000);
            }
        };
        EmfSettingsStore.SubmitInline = false;
        try
        {
            Assert.True(source.Set("count", 12.0));
            Assert.True(started.Wait(5000));
            Assert.True(source.Set("count", 13.0));
            release.Set();
            Assert.True(second.Wait(5000));
            Assert.Equal("13", EmfSettingsStore.Shown(EmfSettingsStore.Get(Id)!)["count"]);
            Assert.Null(EmfSettingsStore.ErrorOf(Id, "count"));
        }
        finally
        {
            release.Set();
            finish.Set();
            EmfSettingsStore.Flush();
        }
        Assert.Equal(13.0, Field("count").Value);
    }

    [Fact]
    public void An_older_service_success_preserves_a_newer_validation_error()
    {
        var source = Source();
        bool? accepted = null;
        _svc.BeforeSet = _ => accepted = source.Set("count", 99.0);
        Assert.True(source.Set("count", 12.0));
        Assert.False(accepted);
        Assert.Equal(NotChanged(KilnText.T("emf.settings.why_max", ("max", "20"))), Field("count").Error);
    }

    [Fact]
    public void A_locked_mod_does_not_clear_an_unlocked_client_mods_refusal()
    {
        _hosting = false;
        WriteSchema("client");
        var other = Mod with { Id = "other" };
        File.WriteAllText(Path.Combine(Config, ".schema", "emf", "other.json"), Schema("server").Replace(Id, other.Id));
        EmfSettingsStore.Mods = () => [Mod, other];
        EmfSettingsStore.Read(other);
        _svc.Answers["count"] = 203;
        Assert.True(Source().Set("count", 12.0));
        Assert.NotNull(EmfSettingsStore.ErrorOf(Id, "count"));
        Assert.All(new EmfSettingsSource(other.Id).Owner().Fields, f => Assert.NotNull(f.Locked));
        Assert.NotNull(EmfSettingsStore.ErrorOf(Id, "count"));
        Assert.Equal(SettingWho.Player, Field("count").Who);
    }

    [Fact]
    public void The_keys_page_refreshes_when_the_generation_read_finishes()
    {
        _svc.Values[Id + "/hotkey"] = "G";
        Load();
        var page = new PageKeys();
        Assert.Equal(KeyChord.Parse("G"), page.Action("emf/kill_counter/hotkey")!.Key);
        _svc.Poke(Id, "hotkey", "H");
        Assert.Equal(KeyChord.Parse("G"), page.Action("emf/kill_counter/hotkey")!.Key);
        _jobs.Single()();
        Assert.Equal(KeyChord.Parse("H"), page.Action("emf/kill_counter/hotkey")!.Key);
    }

    [Fact]
    public void The_keys_page_reads_the_rows_again_at_once_when_the_generation_moves()
    {
        _svc.Values[Id + "/hotkey"] = "G";
        Load();
        var page = new PageKeys();
        Assert.Equal(KeyChord.Parse("G"), page.Action("emf/kill_counter/hotkey")!.Key);
        _svc.Poke(Id, "hotkey", "H");  // a mod's own setting_set in the game
        Load();  // the store's worker
        Assert.Equal(KeyChord.Parse("H"), page.Action("emf/kill_counter/hotkey")!.Key);  // within the 250 ms: the generation says so
        Assert.Equal(_svc.Generation, EmfSettingsStore.Generation);
    }
}

// the native table: kiln-emf's function pointers, as Kiln.Ui calls them
[Collection(UiSerial.Name)]
public sealed unsafe class EmfSettingsNativeTests : IDisposable
{
    private static readonly Dictionary<string, string> Values = [];
    private static readonly List<string> Calls = [];
    private static uint _generation = 40;
    private static int _answer;
    private static string _english = "";
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly EmfSettingsNative.Table* _table;

    private static void Text(byte* buf, uint size, string text)
    {
        if (buf == null || size == 0) return;
        var b = Encoding.UTF8.GetBytes(text);
        var n = Math.Min(b.Length, (int)size - 1);
        for (var i = 0; i < n; i++) buf[i] = b[i];
        buf[n] = 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NSet(NativeStr mod, NativeStr key, NativeStr value, byte* why, uint size)
    {
        Calls.Add($"set {mod}/{key}={value}");
        Text(why, size, "");
        if (_answer != 0)
        {
            Text(why, size, _english);
            return _answer;
        }
        Values[mod + "/" + key] = value.ToString();
        _generation++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NGet(NativeStr mod, NativeStr key, byte* buf, uint size, uint* outLen)
    {
        Calls.Add($"get {mod}/{key} size {size}");
        if (!Values.TryGetValue(mod + "/" + key, out var v)) return 2;
        var b = Encoding.UTF8.GetBytes(v);
        *outLen = (uint)b.Length;
        if (b.Length > size) return 5;
        for (var i = 0; i < b.Length; i++) buf[i] = b[i];
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint NGeneration() => _generation;

    public EmfSettingsNativeTests()
    {
        Values.Clear();
        Calls.Clear();
        _answer = 0;
        _english = "";
        FakeUiTable.Install();
        _table = (EmfSettingsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(EmfSettingsNative.Table));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(EmfSettingsNative.Table), Version = 1 };
        _table->Set = &NSet;
        _table->Get = &NGet;
        _table->Generation = &NGeneration;
        EmfSettingsNative.ResetForTests();
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        EmfSettingsNative.ResetForTests();
        FakeUiTable.Free();
        NativeMemory.Free(_table);
    }

    [Fact]
    public void A_table_is_used_only_when_it_is_whole_and_of_a_version_this_understands()
    {
        Assert.NotNull(EmfSettingsNative.Of(_table));
        Assert.Null(EmfSettingsNative.Of(null));
        _table->Header.Size -= 1;
        Assert.Null(EmfSettingsNative.Of(_table));  // an older, smaller table
        _table->Header.Size += 1;
        _table->Header.Version = 0;
        Assert.Null(EmfSettingsNative.Of(_table));
        _table->Header.Version = 1;
        _table->Header.Size = (uint)sizeof(EmfSettingsNative.Table) + 16;  // a newer one with more slots is fine
        Assert.NotNull(EmfSettingsNative.Of(_table));
        _table->Header.Size = (uint)sizeof(EmfSettingsNative.Table);
        var get = _table->Get;
        _table->Get = null;
        Assert.Null(EmfSettingsNative.Of(_table));  // a slot that was not filled
        _table->Get = get;
    }

    [Fact]
    public void Set_and_get_carry_the_strings_both_ways_and_the_generation_is_read_without_arguments()
    {
        var svc = EmfSettingsNative.Of(_table)!;
        Assert.Equal(0, svc.Set("kill_counter", "title", "Kills é 日本", out var why));
        Assert.Equal("", why);
        Assert.Equal(["set kill_counter/title=Kills é 日本"], Calls);
        Assert.True(svc.TryGet("kill_counter", "title", out var v));
        Assert.Equal("Kills é 日本", v);
        Assert.Equal(41u, svc.Generation);
        Assert.Equal(0, svc.Set("kill_counter", "title", "", out _));
        Assert.True(svc.TryGet("kill_counter", "title", out v));  // declared and empty: found
        Assert.Equal("", v);
        Assert.False(svc.TryGet("kill_counter", "nokey", out v));
        Assert.Equal("", v);
    }

    [Fact]
    public void A_refusal_gives_its_code_and_the_english_words()
    {
        var svc = EmfSettingsNative.Of(_table)!;
        _answer = 202;
        _english = "below the minimum 1";
        Assert.Equal(202, svc.Set("kill_counter", "count", "0", out var why));
        Assert.Equal("below the minimum 1", why);
        _english = new string('x', 600);  // longer than the buffer: cut, never read past it
        Assert.Equal(202, svc.Set("kill_counter", "count", "0", out why));
        Assert.Equal(255, why.Length);
    }

    [Fact]
    public void A_value_longer_than_the_first_buffer_is_asked_for_again_with_the_length_kiln_emf_said()
    {
        var svc = EmfSettingsNative.Of(_table)!;
        var long256 = new string('a', 700);
        Values["m/k"] = long256;
        Assert.True(svc.TryGet("m", "k", out var v));
        Assert.Equal(long256, v);
        Assert.Equal(["get m/k size 256", "get m/k size 700"], Calls);
    }

    [Fact]
    public void Find_takes_the_table_from_the_backend_and_remembers_it()
    {
        Backend.Current = new FakeUiTable.Backend();
        Assert.Null(EmfSettingsNative.Find());  // none registered
        EmfSettingsNative.ResetForTests();
        FakeUiTable.Other["kiln.emf.settings"] = (nint)_table;
        var first = EmfSettingsNative.Find();
        Assert.NotNull(first);
        Assert.Same(first, EmfSettingsNative.Find());
        FakeUiTable.Other.Remove("kiln.emf.settings");
        Assert.Same(first, EmfSettingsNative.Find());  // the table lives as long as the process
    }

    [Fact]
    public void A_miss_is_not_asked_again_every_frame()
    {
        Backend.Current = new FakeUiTable.Backend();
        Assert.Null(EmfSettingsNative.Find());
        FakeUiTable.Other["kiln.emf.settings"] = (nint)_table;
        Assert.Null(EmfSettingsNative.Find());  // asked a moment ago: the answer stands for EmfSettingsNative.RetryMs
        FakeUiTable.Other.Remove("kiln.emf.settings");
    }
}
