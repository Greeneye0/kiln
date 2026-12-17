// SPDX-License-Identifier: MIT
using System.Text.Json;
using Xunit;

namespace Kiln.Api.Tests;

public enum Difficulty
{
    Easy,
    Normal,
    Hard,
}

[Comment("PvP rules.")]
public sealed class PvpSection
{
    [Comment("Players may hurt each other.")]
    public bool Enabled { get; set; }

    [Range(0, 10), Synced]
    public double DamageFactor { get; set; } = 1.0;
}

public sealed class TestConfig
{
    [Comment("How many homes a player may set.")]
    [Range(1, 50)]
    public int MaxHomes { get; set; } = 3;

    public string Greeting { get; set; } = "Welcome!";

    public Difficulty Difficulty { get; set; } = Difficulty.Normal;

    [Range(1, 3600)]
    public TimeSpan Cooldown { get; set; } = TimeSpan.FromSeconds(30);

    [RequiresRestart]
    public int Port { get; set; } = 8080;

    public List<string> Banned { get; set; } = ["griefer"];

    public PvpSection Pvp { get; set; } = new();

    [ConfigIgnore]
    public int NotInFile { get; set; } = 7;
}

public sealed class ConfigTests : KilnTest
{
    private string File(string id) => Path.Combine(Root, "config", id + ".json");

    private ModConfig<TestConfig> Register(ModContext mod, ConfigKind kind = ConfigKind.Common) =>
        As(mod, () => Config.Register<TestConfig>(kind));

    [Fact]
    public void Reset_discards_the_previous_watchers_pending_loads()
    {
        var old = Register(NewMod("old"));
        System.IO.File.WriteAllText(File("old"), System.IO.File.ReadAllText(File("old")).Replace("\"maxHomes\": 3", "\"maxHomes\": 7"));
        System.IO.File.SetLastWriteTimeUtc(File("old"), DateTime.UtcNow.AddSeconds(5));
        Config.Look();  // marked for the tick, which does not come before the reset
        Config.Reset();
        var fresh = Register(NewMod("fresh"));
        ConfigChangedEvent? changed = null;
        fresh.Changed += value => changed = value;
        var text = System.IO.File.ReadAllText(File("fresh")).Replace("\"maxHomes\": 3", "\"maxHomes\": 12");
        System.IO.File.WriteAllText(File("fresh"), text);
        System.IO.File.SetLastWriteTimeUtc(File("fresh"), DateTime.UtcNow.AddSeconds(5));
        Step(); // the first step looks (inline in tests) and loads
        Assert.NotNull(changed);
        Assert.Contains("maxHomes", changed!.Changed);
        Assert.Equal(3, old.Value.MaxHomes);  // the old registry's pending load went with it
    }

    [Fact]
    public void The_service_tick_never_looks_at_the_config_files()
    {
        // HTR 2026-12-10: Kiln's file polls ran in the server's Pre, where a slow disk held the hosted world for seconds. The
        // look at every file runs off the tick; the tick only loads a file the look found changed.
        OffTickPoller.InlineForTests = false;
        var cfg = Register(NewMod("quiet"));
        ConfigChangedEvent? changed = null;
        cfg.Changed += value => changed = value;
        var tickThread = Environment.CurrentManagedThreadId;
        int onTick = 0, offTick = 0;
        var real = ConfigFile.StampOf;
        try
        {
            ConfigFile.StampOf = path =>
            {
                if (Environment.CurrentManagedThreadId == tickThread) Interlocked.Increment(ref onTick);
                else Interlocked.Increment(ref offTick);
                return ConfigFile.DiskStamp(path);
            };
            Step(600);  // ten seconds of a 60 Hz world, nothing changed
            Assert.Equal(0, onTick);
            var text = System.IO.File.ReadAllText(File("quiet")).Replace("\"maxHomes\": 3", "\"maxHomes\": 9");
            System.IO.File.WriteAllText(File("quiet"), text);
            System.IO.File.SetLastWriteTimeUtc(File("quiet"), DateTime.UtcNow.AddSeconds(5));
            var look = new Thread(Config.Look);
            look.Start();
            look.Join();
            Assert.True(offTick > 0);
            Assert.Null(changed);  // values change on the tick only
            Step();
            Assert.NotNull(changed);
            Assert.Equal(9, cfg.Value.MaxHomes);
            var afterLoad = onTick;  // the load's own stamp of the file it read (and of its canonical rewrite, if any)
            Assert.True(afterLoad <= 2, $"the load stat'ed the file {afterLoad} times on the tick");
            Step(600);
            Assert.Equal(afterLoad, onTick);
        }
        finally
        {
            ConfigFile.StampOf = real;
        }
    }

    [Fact]
    public void The_first_config_is_watched_during_registration_callbacks()
    {
        var previous = Config.ServerValuesFor;
        ModConfig<TestConfig> cfg;
        try
        {
            Config.ServerValuesFor = file =>
            {
                var path = file.FilePath;
                var tmp = path + ".edit";
                System.IO.File.WriteAllText(tmp, System.IO.File.ReadAllText(path).Replace("\"maxHomes\": 3", "\"maxHomes\": 5"));
                System.IO.File.SetLastWriteTimeUtc(tmp, System.IO.File.GetLastWriteTimeUtc(path));
                System.IO.File.Move(tmp, path, overwrite: true);
                return null;
            };
            cfg = Register(NewMod("opening"));
        }
        finally
        {
            Config.ServerValuesFor = previous;
        }
        Assert.Equal(3, cfg.Value.MaxHomes);
        Assert.Equal(cfg.Stamp, ConfigFile.DiskStamp(cfg.FilePath));
        Assert.True(SpinWait.SpinUntil(() =>
        {
            Step();
            return cfg.Value.MaxHomes == 5;
        }, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void An_unrelated_file_and_a_save_superseding_a_queued_edit_do_not_cause_a_tick_read()
    {
        var quiet = Register(NewMod("untouched"));
        var cfg = Register(NewMod("selfwrite"));
        System.IO.File.WriteAllText(cfg.FilePath, """{ "maxHomes": 12 }""");
        Config.Look(); // the edit would load on the next tick
        System.IO.File.WriteAllText(File("unregistered"), "{}");
        cfg.Set("port", 9090); // this save wins before the tick
        var events = new List<ConfigChangedEvent>();
        cfg.Changed += events.Add;
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref cfg.SignalledPath) == cfg.FilePath, TimeSpan.FromSeconds(10)));
        Assert.Null(Volatile.Read(ref quiet.SignalledPath));

        var tickThread = Environment.CurrentManagedThreadId;
        var real = ConfigFile.StampOf;
        int onTick = 0, offTick = 0;
        try
        {
            ConfigFile.StampOf = path =>
            {
                if (Environment.CurrentManagedThreadId == tickThread) Interlocked.Increment(ref onTick);
                else Interlocked.Increment(ref offTick);
                return real(path);
            };
            OffTickPoller.InlineForTests = false;
            var look = new Thread(Config.Look);
            look.Start();
            look.Join();
            Step(600);
            Assert.True(offTick > 0);
            Assert.Equal(0, onTick);
            Assert.Empty(events);
            Assert.Equal(3, cfg.Value.MaxHomes);
            Assert.Equal(["port"], cfg.PendingRestart);
        }
        finally
        {
            ConfigFile.StampOf = real;
        }
    }

    [Fact]
    public void A_locked_file_gets_only_one_more_check_per_watcher_signal()
    {
        var cfg = Register(NewMod("held"));
        var seen = cfg.Seen;
        using var held = new FileStream(cfg.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        cfg.SignalledPath = cfg.FilePath; // one signal while the editor still owns the file
        Config.Poll();
        Assert.Equal(cfg.FilePath, cfg.RecheckPath);
        Config.Poll();
        Assert.Null(cfg.SignalledPath);
        Assert.Null(cfg.RecheckPath);
        Assert.Same(seen, cfg.Seen);
        Assert.False(Backend.Logged("cannot read"));
    }

    [Fact]
    public void The_pool_timer_finds_a_changed_config_and_the_tick_loads_it()
    {
        OffTickPoller.InlineForTests = false;
        var cfg = Register(NewMod("timed"));
        var text = System.IO.File.ReadAllText(File("timed")).Replace("\"maxHomes\": 3", "\"maxHomes\": 11");
        System.IO.File.WriteAllText(File("timed"), text);
        System.IO.File.SetLastWriteTimeUtc(File("timed"), DateTime.UtcNow.AddSeconds(5));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (cfg.Value.MaxHomes != 11 && sw.ElapsedMilliseconds < 15_000)  // the watcher's signal, or the 5 s safety look
        {
            Thread.Sleep(20);
            Step();
        }
        Assert.Equal(11, cfg.Value.MaxHomes);
    }

    [Fact]
    public void First_load_writes_a_commented_file_with_the_defaults()
    {
        var mod = NewMod("cfgmod");
        var cfg = Register(mod);
        Assert.Equal("cfgmod", cfg.Id);
        var text = System.IO.File.ReadAllText(File("cfgmod"));
        Assert.Contains("// How many homes a player may set.", text);
        Assert.Contains("Range: 1 .. 50", text);
        Assert.Contains("\"maxHomes\": 3", text);
        Assert.Contains("\"pvp\": {", text);
        Assert.Contains("// PvP rules.", text);
        Assert.Contains("One of: Easy, Normal, Hard", text);
        Assert.Contains("Requires a restart", text);
        Assert.Contains("\"cooldown\": \"30s\"", text);
        Assert.DoesNotContain("notInFile", text);
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        Assert.Equal(3, doc.RootElement.GetProperty("maxHomes").GetInt32());
        Assert.Equal("cfgmod-server", Register(mod, ConfigKind.Server).Id);
    }

    [Fact]
    public void Existing_values_are_kept_clamped_and_unknown_keys_preserved()
    {
        System.IO.File.WriteAllText(File("keep"), """
            // my notes
            {
              "maxHomes": 99,
              "greeting": "Hi there",
              "difficulty": "hard",
              "cooldown": "2m",
              "banned": ["a", "b"],
              "pvp": { "enabled": true, "damageFactor": -3 },
              "mystery": { "x": 1 },
            }
            """);
        var cfg = Register(NewMod("keep"));
        Assert.Equal(50, cfg.Value.MaxHomes);
        Assert.Equal("Hi there", cfg.Value.Greeting);
        Assert.Equal(Difficulty.Hard, cfg.Value.Difficulty);
        Assert.Equal(TimeSpan.FromMinutes(2), cfg.Value.Cooldown);
        Assert.Equal(["a", "b"], cfg.Value.Banned);
        Assert.True(cfg.Value.Pvp.Enabled);
        Assert.Equal(0, cfg.Value.Pvp.DamageFactor);
        Assert.Contains(cfg.Warnings, w => w.Contains("maxHomes") && w.Contains("using 50"));
        var text = System.IO.File.ReadAllText(File("keep"));
        Assert.Contains("\"maxHomes\": 50", text);
        Assert.Contains("\"mystery\"", text);
        Assert.Contains("Unknown key", text);
        Assert.True(Backend.Logged("unknown key(s) kept: mystery"));
    }

    [Fact]
    public void Bad_values_fall_back_to_the_default_with_a_warning()
    {
        System.IO.File.WriteAllText(File("bad"), """{ "maxHomes": "lots", "difficulty": "Nightmare", "pvp": 5 }""");
        var cfg = Register(NewMod("bad"));
        Assert.Equal(3, cfg.Value.MaxHomes);
        Assert.Equal(Difficulty.Normal, cfg.Value.Difficulty);
        Assert.Equal(3, cfg.Warnings.Count);
    }

    [Fact]
    public void Broken_json_keeps_the_values_and_the_file()
    {
        var cfg = Register(NewMod("broken"));
        cfg.Set("maxHomes", 7);
        System.IO.File.WriteAllText(File("broken"), "{ \"maxHomes\": 9, oops");
        Config.Poll();
        Assert.Equal(7, cfg.Value.MaxHomes);
        Assert.NotNull(cfg.LastError);
        Assert.Equal("{ \"maxHomes\": 9, oops", System.IO.File.ReadAllText(File("broken")));
        System.IO.File.WriteAllText(File("broken"), "{ \"maxHomes\": 9 }");
        Config.Poll();
        Assert.Equal(9, cfg.Value.MaxHomes);
        Assert.Null(cfg.LastError);
    }

    [Fact]
    public void The_timer_compares_a_same_stamp_repair_with_the_refused_text()
    {
        var cfg = Register(NewMod("repair"));
        var good = System.IO.File.ReadAllText(cfg.FilePath);
        var bad = good.Replace("\"maxHomes\": 3", "\"maxHomes\": x");
        System.IO.File.WriteAllText(cfg.FilePath, bad);
        System.IO.File.SetLastWriteTimeUtc(cfg.FilePath, DateTime.UtcNow.AddSeconds(5));
        Config.Poll();
        Assert.NotNull(cfg.LastError);
        var events = new List<ConfigChangedEvent>();
        cfg.Changed += events.Add;

        // Restore the original atomically so even a look during the replacement cannot see a different stamp.
        var tmp = cfg.FilePath + ".tmp";
        System.IO.File.WriteAllText(tmp, good);
        System.IO.File.SetLastWriteTimeUtc(tmp, System.IO.File.GetLastWriteTimeUtc(cfg.FilePath));
        OffTickPoller.InlineForTests = false;
        System.IO.File.Move(tmp, cfg.FilePath, overwrite: true);
        Assert.Equal(cfg.Stamp, ConfigFile.DiskStamp(cfg.FilePath));
        Assert.True(SpinWait.SpinUntil(() =>
        {
            Step();
            return cfg.LastError is null;
        }, TimeSpan.FromSeconds(10)));
        Assert.Equal(3, cfg.Value.MaxHomes);
        Assert.Empty(events);
    }

    [Fact]
    public void A_refused_manual_reload_keeps_the_last_good_text_for_watcher_recovery()
    {
        var cfg = Register(NewMod("manualrepair"));
        cfg.Set("port", 9090);
        var good = System.IO.File.ReadAllText(cfg.FilePath);
        var events = new List<ConfigChangedEvent>();
        cfg.Changed += events.Add;
        System.IO.File.WriteAllText(cfg.FilePath, "{ oops");
        cfg.Reload();
        Assert.NotNull(cfg.LastError);
        Assert.Equal(["port"], cfg.PendingRestart);
        cfg.Value.MaxHomes = 12;
        System.IO.File.WriteAllText(cfg.FilePath, good);
        Config.Poll();
        Assert.Null(cfg.LastError);
        // The file snapshot lists every live/file difference, including the unsaved edit.
        Assert.Equal(["maxHomes", "port"], cfg.PendingRestart);
        Assert.Equal(12, cfg.Value.MaxHomes);
        Assert.Empty(events);

        cfg.Reload(); // a successful explicit reload still replaces in-memory edits
        Assert.Equal(3, cfg.Value.MaxHomes);
        Assert.Equal(["port"], cfg.PendingRestart);
        var restored = Assert.Single(events);
        Assert.Equal(["maxHomes"], restored.Changed);
        Assert.Empty(restored.PendingRestart);

        System.IO.File.WriteAllText(cfg.FilePath, "[]");
        Config.Poll();
        Assert.NotNull(cfg.LastError);
        System.IO.File.WriteAllText(cfg.FilePath, good);
        cfg.Reload(); // a manual repair also must not re-announce the port
        Assert.Null(cfg.LastError);
        Assert.Single(events);
    }

    [Fact]
    public void A_failed_canonical_rewrite_does_not_hide_a_user_undo()
    {
        var cfg = Register(NewMod("undorewrite"));
        var original = System.IO.File.ReadAllText(cfg.FilePath);
        var tmp = cfg.FilePath + ".tmp";
        System.IO.Directory.CreateDirectory(tmp); // the file can be edited, but Kiln cannot rewrite it
        System.IO.File.WriteAllText(cfg.FilePath, """{ "maxHomes": 12 }""");
        Config.Poll();
        Assert.Equal(12, cfg.Value.MaxHomes);
        Assert.NotNull(cfg.LastWriteError);
        System.IO.Directory.Delete(tmp);

        var events = new List<ConfigChangedEvent>();
        cfg.Changed += events.Add;
        System.IO.File.WriteAllText(cfg.FilePath, original);
        Config.Poll();
        Assert.Equal(3, cfg.Value.MaxHomes);
        Assert.Equal(["maxHomes"], Assert.Single(events).Changed);
        Assert.Equal(original, System.IO.File.ReadAllText(cfg.FilePath));
    }

    [Fact]
    public void Saving_over_invalid_json_clears_the_error_and_allows_a_new_refusal()
    {
        var cfg = Register(NewMod("savefix"));
        const string bad = "{ oops";
        System.IO.File.WriteAllText(cfg.FilePath, bad);
        Config.Poll();
        Assert.NotNull(cfg.LastError);
        cfg.Save();
        Assert.Null(cfg.LastWriteError);
        Assert.Null(cfg.LastError);
        System.IO.File.WriteAllText(cfg.FilePath, bad);
        Config.Poll();
        Assert.NotNull(cfg.LastError);
        Assert.Equal(2, Backend.Lines.Count(l => l.Contains("is not valid JSON")));
    }

    [Theory]
    [InlineData("{ oops")]
    [InlineData("[]")]
    public void Restoring_the_exact_good_text_clears_the_refusal_without_replaying_pending_changes(string bad)
    {
        var cfg = Register(NewMod("restore"));
        cfg.Set("port", 9090);
        var good = System.IO.File.ReadAllText(cfg.FilePath);
        var events = new List<ConfigChangedEvent>();
        cfg.Changed += events.Add;

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            System.IO.File.WriteAllText(cfg.FilePath, bad);
            Config.Poll();
            Assert.NotNull(cfg.LastError);
            System.IO.File.SetLastWriteTimeUtc(cfg.FilePath, DateTime.UtcNow.AddSeconds(5));
            Config.Poll(); // the same refusal is logged only once, until the file is repaired
            Assert.Equal(attempt, Backend.Lines.Count(l => l.Contains("keeping the previous values")));

            System.IO.File.WriteAllText(cfg.FilePath, good);
            Config.Poll();
            Assert.Null(cfg.LastError);
            Assert.Null(cfg.Schema()["error"]);
            Assert.Equal(8080, cfg.Value.Port);
            Assert.Equal(["port"], cfg.PendingRestart);
            Assert.Empty(events);
        }
    }

    [Fact]
    public void Editing_the_file_raises_the_change_event_on_the_service_tick()
    {
        var mod = NewMod("live");
        var cfg = Register(mod);
        ConfigChangedEvent? local = null, bus = null;
        string? handlerMod = null;
        As(mod, () => cfg.Changed += e =>
        {
            local = e;
            handlerMod = ModContext.CurrentMod?.Info.Id;
        });
        Events.On<ConfigChangedEvent>(e => bus = e);
        var text = System.IO.File.ReadAllText(File("live"))
            .Replace("\"maxHomes\": 3", "\"maxHomes\": 12")
            .Replace("\"port\": 8080", "\"port\": 9090")
            .Replace("\"enabled\": false", "\"enabled\": true");
        System.IO.File.WriteAllText(File("live"), text);
        System.IO.File.SetLastWriteTimeUtc(File("live"), DateTime.UtcNow.AddSeconds(5));
        Step(26);  // polling fallback (watcher signals may come too)
        Assert.NotNull(local);
        Assert.Same(local, bus);
        Assert.Equal("live", handlerMod);
        Assert.Equal(ConfigChangeSource.File, local!.Source);
        Assert.Contains("maxHomes", local.Changed);
        Assert.Contains("pvp.enabled", local.Changed);
        Assert.Equal(["port"], local.PendingRestart);
        Assert.Equal(12, cfg.Value.MaxHomes);
        Assert.Equal(8080, cfg.Value.Port);  // requires restart: running value stays
        Assert.Equal(["port"], cfg.PendingRestart);
        Assert.True(cfg.Value.Pvp.Enabled);
    }

    [Fact]
    public void Set_validates_writes_and_notifies()
    {
        var cfg = Register(NewMod("setter"));
        ConfigChangedEvent? ev = null;
        cfg.Changed += e => ev = e;
        Assert.False(cfg.TrySet("maxHomes", 500, out var err));
        Assert.Contains("1..50", err);
        Assert.False(cfg.TrySet("nope", 1, out err));
        Assert.True(cfg.TrySet("maxHomes", "20", out _));
        Assert.Equal(20, cfg.Value.MaxHomes);
        Assert.Equal(ConfigChangeSource.Api, ev!.Source);
        cfg.Set("difficulty", "easy");
        cfg.Set("cooldown", "1h");
        cfg.Set("banned", "[\"x\", \"y\"]");
        cfg.Set("pvp.damageFactor", JsonDocument.Parse("2.5").RootElement);
        cfg.Set("port", 1);
        Assert.Equal(Difficulty.Easy, cfg.Value.Difficulty);
        Assert.Equal(TimeSpan.FromHours(1), cfg.Value.Cooldown);
        Assert.Equal(["x", "y"], cfg.Value.Banned);
        Assert.Equal(2.5, cfg.Value.Pvp.DamageFactor);
        Assert.Equal(8080, cfg.Value.Port);
        Assert.Equal(1, cfg.Entries.Single(e => e.Path == "port").FileValue);
        var text = System.IO.File.ReadAllText(File("setter"));
        Assert.Contains("\"maxHomes\": 20", text);
        Assert.Contains("\"port\": 1", text);
        Assert.Contains("\"cooldown\": \"1h\"", text);
        Assert.Equal(20, cfg.Get("maxHomes"));
    }

    [Fact]
    public void A_file_that_cannot_be_written_is_never_reported_as_saved()
    {
        var cfg = Register(NewMod("unwritable"));
        Assert.True(cfg.TrySet("maxHomes", 5, out _));
        Assert.Null(cfg.LastWriteError);
        var raised = 0;
        cfg.Changed += _ => raised++;
        var file = File("unwritable");
        System.IO.File.Delete(file);
        System.IO.Directory.CreateDirectory(file);  // the file's place is taken: every write fails
        try
        {
            // TrySet is all or nothing: false, and the entry is as it was, in the game and in the file's values
            Assert.False(cfg.TrySet("maxHomes", 20, out var err));
            Assert.Contains("cannot write", err);
            Assert.Equal(5, cfg.Value.MaxHomes);
            Assert.Equal(5, cfg.Entries.Single(e => e.Path == "maxHomes").FileValue);
            Assert.Equal(0, raised);
            Assert.Contains("cannot write", cfg.LastWriteError);
            Assert.False(cfg.TrySet("port", 1, out err));  // requires a restart: only the file would have changed
            Assert.Contains("cannot write", err);
            Assert.Empty(cfg.PendingRestart);

            // Set and Save do what they did before 0.2.0-dev.28: they do not throw, the value applies for this session,
            // the failure is logged; LastWriteError is how a mod learns of it
            cfg.Set("maxHomes", 20);
            Assert.Equal(20, cfg.Value.MaxHomes);
            Assert.Equal(1, raised);
            Assert.Contains("cannot write", cfg.LastWriteError);
            Assert.Throws<ArgumentException>(() => cfg.Set("maxHomes", 500));  // a refused value is still an argument error
            cfg.Value.Greeting = "changed in code";
            cfg.Save();
            Assert.Contains("cannot write", cfg.LastWriteError);

            // the value Set left unsaved is not reported as saved by a later TrySet of the same value
            Assert.False(cfg.TrySet("maxHomes", 20, out err));
            Assert.Contains("not saved", err);
            Assert.Contains("cannot write", err);
            Assert.Equal(20, cfg.Value.MaxHomes);
            Assert.False(System.IO.File.Exists(file + ".tmp"));  // no half-written file is left beside it
        }
        finally
        {
            System.IO.Directory.Delete(file, true);
        }
        // writable again: the next write carries everything the failed ones could not
        Assert.True(cfg.TrySet("maxHomes", 20, out _));
        Assert.Null(cfg.LastWriteError);
        var text = System.IO.File.ReadAllText(file);
        Assert.Contains("\"maxHomes\": 20", text);
        Assert.Contains("changed in code", text);
        cfg.Save();
        Assert.Null(cfg.LastWriteError);
    }

    [Fact]
    public void Code_changes_are_saved_and_survive_a_reregistration()
    {
        var mod = NewMod("saver");
        var cfg = Register(mod);
        cfg.Value.Greeting = "changed in code";
        cfg.Save();
        mod.Retire();
        Assert.Null(Config.Find("saver"));
        var again = Register(NewMod("saver"));
        Assert.Equal("changed in code", again.Value.Greeting);
    }

    [Fact]
    public void Schema_lists_entries_with_ranges_and_synced_values()
    {
        var cfg = Register(NewMod("schema"));
        var schema = cfg.Schema();
        var entries = schema["entries"]!.AsArray();
        var homes = entries.Single(e => e!["path"]!.GetValue<string>() == "maxHomes")!;
        Assert.Equal("int", homes["type"]!.GetValue<string>());
        Assert.Equal(1, homes["min"]!.GetValue<double>());
        Assert.Equal(50, homes["max"]!.GetValue<double>());
        Assert.Contains(entries, e => e!["path"]!.GetValue<string>() == "pvp.damageFactor" && e["synced"]!.GetValue<bool>());
        Assert.Equal("""{"pvp":{"damageFactor":1}}""", cfg.SyncedValuesJson());
        Assert.Single(Config.Schema());
        Assert.Same(cfg, Config.Find("SCHEMA"));
    }

    [Fact]
    public void Durations_parse_and_format()
    {
        Assert.True(Durations.TryParse("1h30m", out var a));
        Assert.Equal(TimeSpan.FromMinutes(90), a);
        Assert.True(Durations.TryParse("250ms", out var b));
        Assert.Equal(TimeSpan.FromMilliseconds(250), b);
        Assert.True(Durations.TryParse("00:05:00", out var c));
        Assert.Equal(TimeSpan.FromMinutes(5), c);
        Assert.True(Durations.TryParse("90", out var d));
        Assert.Equal(TimeSpan.FromSeconds(90), d);
        Assert.False(Durations.TryParse("5 parsecs", out _));
        Assert.Equal("1h30m", Durations.Format(TimeSpan.FromMinutes(90)));
        Assert.Equal("2d3s", Durations.Format(TimeSpan.FromDays(2) + TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void Slow_synchronous_writes_warn_at_or_above_250_ms_and_fast_writes_stay_silent()
    {
        var cfg = Register(NewMod("auto-loot"));
        long now = 1_000_000;
        long delta = 0;
        var reads = 0;
        try
        {
            ConfigFile.WriteClock = () =>
            {
                if (reads++ % 2 == 1) now += delta;
                return now;
            };

            // Fast write (just below 250 ms): stays silent.
            delta = ConfigFile.SlowWriteWarnTicks - 1;
            Assert.True(cfg.TrySet("maxHomes", 5, out _));
            Assert.False(Backend.Logged("writing auto-loot.json took"));

            // Exact threshold (250 ms): emits a warning naming the config, file and elapsed ms on the tick thread.
            delta = ConfigFile.SlowWriteWarnTicks;
            Assert.True(cfg.TrySet("maxHomes", 6, out _));
            Assert.Contains(Backend.Lines, l => l == "Warn: config auto-loot: writing auto-loot.json took 250 ms on the tick thread");

            // Slow Save() (1704 ms): also emits a warning.
            delta = (long)(1704.0 * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            cfg.Value.MaxHomes = 7;
            cfg.Save();
            Assert.Contains(Backend.Lines, l => l == "Warn: config auto-loot: writing auto-loot.json took 1704 ms on the tick thread");

            // Quiet config stays silent even on a slow write.
            var beforeQuiet = Backend.Lines.Count(l => l.Contains("writing auto-loot.json took", StringComparison.Ordinal));
            cfg.Quiet = true;
            cfg.Save();
            Assert.Equal(beforeQuiet, Backend.Lines.Count(l => l.Contains("writing auto-loot.json took", StringComparison.Ordinal)));
            cfg.Quiet = false;

            // Off-tick-thread formatting omits "on the tick thread".
            Assert.Equal("config m: writing m.json took 400 ms",
                ConfigFile.SlowWriteText("m", "/tmp/config/m.json", 400, onTickThread: false));
            Assert.Equal("config m: writing m.json took 400 ms on the tick thread",
                ConfigFile.SlowWriteText("m", "/tmp/config/m.json", 400, onTickThread: true));

            // Actual off-tick-thread slow write (via Poll -> LoadMissing -> Write) omits "on the tick thread".
            delta = (long)(300.0 * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            Backend.TickThread = false;
            System.IO.File.Delete(cfg.FilePath);
            Config.Poll();
            Assert.Contains(Backend.Lines, l => l == "Warn: config auto-loot: writing auto-loot.json took 300 ms");
            Backend.TickThread = true;
        }
        finally
        {
            Backend.TickThread = true;
            ConfigFile.WriteClock = null;
        }
    }

    private sealed class ThrowingLogBackend(IKilnBackend inner) : IKilnBackend
    {
        public string Version => inner.Version;
        public bool IsTickThread => inner.IsTickThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);
        public void Log(ulong owner, LogLevel level, string text)
        {
            if (level == LogLevel.Warn && text.Contains("took", StringComparison.Ordinal))
                throw new InvalidOperationException("logger exploded");
            inner.Log(owner, level, text);
        }
    }

    [Fact]
    public void Slow_write_diagnostic_log_exception_never_fails_TrySet_or_Save()
    {
        var cfg = Register(NewMod("throw-log"));
        long now = 1_000_000;
        var reads = 0;
        var prev = Kiln.Backend.Current;
        try
        {
            Kiln.Backend.Current = new ThrowingLogBackend(prev);
            ConfigFile.WriteClock = () =>
            {
                if (reads++ % 2 == 1) now += ConfigFile.SlowWriteWarnTicks;
                return now;
            };
            Assert.True(cfg.TrySet("maxHomes", 9, out var err), err);
            Assert.Equal(9, cfg.Value.MaxHomes);
            cfg.Value.MaxHomes = 10;
            cfg.Save();
            Assert.Null(cfg.LastWriteError);
        }
        finally
        {
            Kiln.Backend.Current = prev;
            ConfigFile.WriteClock = null;
        }
    }
}
