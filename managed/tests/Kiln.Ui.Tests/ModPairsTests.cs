// SPDX-License-Identifier: MIT
// A mod and its Kiln settings part ("settingsFor" in kiln.mod.json) are one row of the in-game Mods page, as in the
// launcher's Mods list (launcher/src/shell/mods.ts attachPairs): only a declared pair counts, never the same name. What
// pairs is schema/fixtures/mod-pairs.json, which the launcher's own test reads too (launcher/unit/mod-pairs-table.test.ts).
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;


namespace Kiln.ModPairsTests;

public sealed class ModPairsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-pairs-" + Guid.NewGuid().ToString("N"));
    private string KilnRoot => Path.Combine(_root, "kiln");
    private string State => Path.Combine(KilnRoot, "state");
    private const int Pid = 4242;
    private static readonly DateTime Start = DateTime.UtcNow.AddMinutes(-30);  // files written now are of this start
    private static long ReportMs => new DateTimeOffset(Start).ToUnixTimeMilliseconds() + 60_000;

    public ModPairsTests() => Directory.CreateDirectory(State);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private void Write(string file, object o) => File.WriteAllText(Path.Combine(State, file), JsonSerializer.Serialize(o));

    private string Dir(params string[] parts)
    {
        var p = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(p);
        return p;
    }

    // The profile and what the GreenEye engine reports for it: the gameplay part "radiance" 2.1.0, its settings part beside it.
    private void Profile(bool gameplayOn = true, bool settingsOn = true, string gameplayState = "loaded", string reason = "")
    {
        var game = Dir("library", "greeneye", "radiance");
        var settings = Dir("library", "kiln", "radiance-controls");
        var file = Path.Combine(KilnRoot, "profile.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            format = 1, id = "p", name = "Test", generation = 1, dropins = false,
            mods = new
            {
                kiln = new[] { new { id = "radiance-controls", version = "1.0.0", path = settings, enabled = settingsOn } },
                greeneye = new[] { new { id = "radiance", version = "2.1.0", path = game, enabled = gameplayOn } },
            },
        }));
        Write("boot.json", new { format = 1, pid = Pid, side = "client", profile = new { mode = "active", id = "p", name = "Test", file, missing = Array.Empty<object>() }, plugins = Array.Empty<object>(), chain = Array.Empty<object>() });
        var reported = gameplayOn
            ? new object[] { new { id = "radiance", name = "Radiance", version = "2.1.0", status = gameplayState, reason, folder = game } }
            : [];
        Write("greeneye.json", new { format = 1, updatedUnixMs = ReportMs, mods = reported });
    }

    // Kiln's report of a settings mod; by default the one that declares greeneye:radiance.
    private KilnModInput Settings(ModState state = ModState.Loaded, string? error = null, string id = "radiance-controls",
        string name = "Radiance", (string, string)? target = null) =>
        new(id, name, "1.0.0", Path.Combine(_root, "library", "kiln", id), ModSide.Client, state, error, [], 0)
        {
            SettingsFor = target ?? ("greeneye", "radiance"),
        };

    private CatalogSnapshot Read(params KilnModInput[] kiln) => ModCatalog.Read(new CatalogSources
    {
        KilnRoot = KilnRoot, Pid = Pid, ProcessStartUtc = Start, KilnMods = () => kiln, Side = "client",
    });

    private static ModsLibrary Library(CatalogSnapshot s, string search = "", ModsEngine engine = ModsEngine.All)
    {
        var lib = new ModsLibrary();
        lib.SetFilters(search, engine, ModsStateTab.All);
        lib.Update(s, new PageModsTests.FakeFacts());
        return lib;
    }

    private static CatalogMod Row(CatalogSnapshot s, string id) => Assert.Single(s.Mods, m => m.Id == id);

    private static readonly JsonElement Table = JsonDocument.Parse(File.ReadAllText(Fixture())).RootElement;

    private static string Fixture([CallerFilePath] string self = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "../../../schema/fixtures/mod-pairs.json"));

    public static IEnumerable<object[]> Cases() => Table.GetProperty("cases").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_page_pairs_what_the_launchers_mods_list_pairs(string name)
    {
        var c = Table.GetProperty("cases").EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);
        var kiln = new List<KilnModInput>();
        var listed = new Dictionary<string, List<object>>();
        var reports = new Dictionary<string, List<object>>();
        var missing = new List<object>();
        foreach (var m in c.GetProperty("mods").EnumerateArray())
        {
            bool Is(string flag) => m.TryGetProperty(flag, out var v) && v.GetBoolean();
            var key = m.GetProperty("id").GetString()!.Split('/');
            var (engine, id) = (key[0], key[1]);
            var folder = !Is("folder") ? Path.Combine(_root, "library", engine, id)
                : engine == "kiln" ? Path.Combine(KilnRoot, "mods", id) : Path.Combine(_root, engine, id);
            if (Is("gone")) missing.Add(new { path = folder });
            else Directory.CreateDirectory(folder);
            if (!Is("folder"))
            {
                if (!listed.TryGetValue(engine, out var entries)) listed[engine] = entries = [];
                entries.Add(new { id, version = "1.0.0", path = folder, enabled = !Is("off") });
            }
            if (Is("gone")) continue;
            if (engine == "kiln")
            {
                (string, string)? target = m.TryGetProperty("settingsFor", out var t) ? t.GetString() == "?" ? ("", "") : (t.GetString()!.Split('/')[0], t.GetString()!.Split('/')[1]) : null;
                kiln.Add(new KilnModInput(id, id, "1.0.0", folder, ModSide.Client, Is("off") ? ModState.Skipped : ModState.Loaded,
                    Is("off") ? "disabled in profile" : null, [], kiln.Count) { SettingsFor = target });
            }
            else if (!Is("off"))
            {
                if (!reports.TryGetValue(engine, out var mods)) reports[engine] = mods = [];
                mods.Add(new { id = m.TryGetProperty("reported", out var own) ? own.GetString() : id, version = "1.0.0", status = "loaded", folder });
            }
        }
        var file = Path.Combine(KilnRoot, "profile.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new { format = 1, id = "p", name = "Test", generation = 1, dropins = true, mods = listed }));
        Write("boot.json", new { format = 1, pid = Pid, side = "client", profile = new { mode = "active", id = "p", name = "Test", file, missing }, plugins = Array.Empty<object>(), chain = Array.Empty<object>() });
        foreach (var (engine, mods) in reports) Write(engine + ".json", new { format = 1, updatedUnixMs = ReportMs, mods });

        var s = Read([.. kiln]);
        var pairs = s.Mods.Where(m => m.Companion is not null)
            .Select(m => $"{m.Engine}/{ModCatalog.IdFromName(m.Id)} + kiln/{m.Companion!.Id}").Order(StringComparer.Ordinal);
        Assert.Equal(c.GetProperty("pairs").EnumerateArray().Select(p => p.GetString()!).Order(StringComparer.Ordinal), pairs);
        // no mod is lost, none is there twice
        Assert.Equal(c.GetProperty("mods").GetArrayLength(), s.AllParts().Count());
        if (!c.TryGetProperty("alone", out var alone)) return;
        Assert.Equal(alone.EnumerateArray().Select(p => p.GetString()!).Order(StringComparer.Ordinal),
            s.Mods.Where(m => m.Reason?.StartsWith("Settings only.", StringComparison.Ordinal) == true).Select(m => $"{m.Engine}/{m.Id}").Order(StringComparer.Ordinal));
    }

    // The launcher lists an EML package that needs ShroudForge's runtime under both engines (profile.rs render_routed); the
    // page shows ShroudForge's row for it, and the settings part is for the EML mod.
    [Fact]
    public void Settings_for_an_eml_mod_that_ShroudForge_runs_find_its_row()
    {
        var (lamp, settings) = (Dir("library", "eml", "lamp"), Dir("library", "kiln", "lamp-controls"));
        var file = Path.Combine(KilnRoot, "profile.json");
        var entry = new[] { new { id = "lamp", version = "1.0.0", path = lamp, enabled = true } };
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            format = 1, id = "p", name = "Test", generation = 1, dropins = false,
            mods = new { kiln = new[] { new { id = "lamp-controls", version = "1.0.0", path = settings, enabled = true } }, eml = entry, shroudforge = entry },
        }));
        Write("boot.json", new { format = 1, pid = Pid, side = "client", profile = new { mode = "active", id = "p", name = "Test", file, missing = Array.Empty<object>() }, plugins = Array.Empty<object>(), chain = Array.Empty<object>() });
        var m = Assert.Single(Read(Settings(id: "lamp-controls", target: ("eml", "lamp"))).Mods);
        Assert.Equal(("shroudforge", "lamp", "lamp-controls"), (m.Engine, m.Id, m.Companion?.Id));
    }

    [Fact]
    public void A_mod_and_its_kiln_settings_are_one_row_that_either_engine_finds()
    {
        Profile();
        var s = Read(Settings());
        var m = Assert.Single(s.Mods);
        Assert.Equal(("greeneye", "radiance", "Radiance", "2.1.0", ModRunState.Loaded), (m.Engine, m.Id, m.Name, m.Version, m.State));
        Assert.Equal(1, MainMenuFooter.Loaded(s));
        foreach (var engine in new[] { "greeneye", "kiln" })
        {
            Assert.Equal(1, s.Engines.Single(e => e.Kind == engine).Count);
            Assert.Equal("radiance", Assert.Single(ModManagerLogic.Rows(s, new EngineFilter(engine), "")).Mod.Id);
        }
        foreach (var search in new[] { "kiln", "greeneye", "radiance-controls" })
        {
            Assert.Single(ModManagerLogic.Rows(s, EngineFilter.All, search));
            Assert.Single(Library(s, search).Rows);
        }
        Assert.Single(Library(s, engine: ModsEngine.Kiln).Rows);
        Assert.Single(Library(s, engine: ModsEngine.Other).Rows);
        Assert.Equal(1, Library(s).Total);
    }

    [Fact]
    public void The_detail_names_both_engines_and_settings_opens_the_kiln_parts_form()
    {
        Profile();
        var s = Read(Settings());
        var row = Assert.Single(Library(s).Rows);
        var page = new PageMods { HasSettings = id => id == "radiance-controls" };
        Assert.Equal("radiance-controls", page.SettingsOf(row));

        var d = ModDetail.For(row, null, new ModDetailFacts("client", s, [], true, null, false));
        Assert.Equal("Greeneye + Kiln mod", d.Caption);
        Assert.Contains("2.1.0", d.Byline);
        Assert.Contains(d.Pairs, p => p.Key == "Settings" && p.Value.StartsWith("Kiln", StringComparison.Ordinal) && p.Value.Contains("1.0.0"));
        Assert.Contains(d.Raw, p => p.Value == "radiance");
        Assert.Contains(d.Raw, p => p.Value == "radiance-controls");
    }

    [Fact]
    public void A_failed_half_fails_the_row_and_the_row_says_which()
    {
        Profile();
        var s = Read(Settings(ModState.Failed, "boom"));
        var m = Assert.Single(s.Mods);
        Assert.Equal((ModRunState.Failed, "greeneye", "2.1.0", "Kiln: Boom"), (m.State, m.Engine, m.Version, m.Reason));
        Assert.Equal(1, s.Problems);
        Assert.Equal((1, 0), (s.Engines.Single(e => e.Kind == "kiln").Problems, s.Engines.Single(e => e.Kind == "greeneye").Problems));
        var row = Assert.Single(Library(s).Rows);
        Assert.Equal(ModPackageState.Error, row.State);
        Assert.Contains("Kiln: Failed", row.Subtitle);
        Assert.Single(ModManagerLogic.Rows(s, EngineFilter.Attention, ""));

        Profile(gameplayState: "rejected", reason: "needs a newer game");
        s = Read(Settings());
        m = Assert.Single(s.Mods);
        Assert.Equal((ModRunState.Failed, "Greeneye: Needs a newer game"), (m.State, m.Reason));
        Assert.Contains("Greeneye: Failed", Assert.Single(Library(s).Rows).Subtitle);
    }

    [Fact]
    public void What_both_halves_say_stays()
    {
        Profile(gameplayState: "rejected", reason: "needs a newer game");
        var s = Read(Settings(ModState.Failed, "boom"));
        Assert.Equal("Greeneye: Needs a newer game\nKiln: Boom", Assert.Single(s.Mods).Reason);
        var row = Assert.Single(Library(s).Rows);
        Assert.Contains("Greeneye + Kiln: Failed", row.Subtitle);
        // the raw details give each part its own engine's word
        var raw = ModDetail.For(row, null, new ModDetailFacts("client", s, [], true, null, true)).Raw.Select(p => p.Value).ToArray();
        Assert.Contains("Greeneye · rejected", raw);
        Assert.Contains("Kiln · failed", raw);

        Profile();
        raw = ModDetail.For(Assert.Single(Library(Read(Settings(ModState.Failed, "boom"))).Rows), null, new ModDetailFacts("client", s, [], true, null, true))
            .Raw.Select(p => p.Value).ToArray();
        Assert.Contains("Greeneye · loaded", raw);

        // the mod did not start and its settings are off
        Profile(gameplayState: "rejected", reason: "needs a newer game", settingsOn: false);
        s = Read(Settings(ModState.Skipped, "disabled in profile"));
        Assert.Equal("Greeneye: Needs a newer game\nKiln: Disabled in profile", Assert.Single(s.Mods).Reason);

        // both off: once is enough
        Profile(gameplayOn: false, settingsOn: false);
        s = Read(Settings(ModState.Skipped, "disabled in profile"));
        Assert.Equal("Switched off in the profile.", Assert.Single(s.Mods).Reason);
    }

    [Fact]
    public void A_refused_package_of_the_settings_part_gives_its_reason_at_the_start()
    {
        Profile();
        var s = Read(Settings(ModState.Failed, "invalid zip") with { Directory = "/mods/radiance-controls.kiln" });
        Assert.Contains("Radiance — Invalid zip", Assert.Single(ModStartNotice.Texts(s.Mods)));
    }

    // An EMF mod's switch is the detail's main button, also when its Kiln settings have entries in the game's menu.
    [Fact]
    public void Menu_entries_of_the_settings_part_stay_beside_an_emf_mods_switch()
    {
        var emf = new CatalogMod { Engine = "emf", Id = "lamp", Name = "Lamp", State = ModRunState.Loaded, Emf = new EmfFacts("/config", true, false, []) };
        var settings = new CatalogMod { Engine = "kiln", Id = "lamp-controls", Name = "Lamp", State = ModRunState.Loaded, SettingsFor = ("emf", "lamp") };
        var snapshot = new CatalogSnapshot { Mods = [emf with { Pair = [emf, settings] }] };
        var entries = new[] { new GameMenuRow(1, MenuLocation.PauseMenu, "First", "Lamp", true, false), new GameMenuRow(2, MenuLocation.PauseMenu, "Second", "Lamp", true, false) };
        var d = ModDetail.For(Assert.Single(Library(snapshot).Rows), null, new ModDetailFacts("client", snapshot, entries, true, true, false));
        Assert.Equal(ModPrimaryAction.Disable, d.Primary);
        Assert.Null(d.PrimaryEntry);
        Assert.Equal(entries, d.MoreEntries);
    }

    [Fact]
    public void A_part_the_crash_guard_skips_says_so_on_the_row_and_can_be_tried_again()
    {
        CatalogMod Row(string kind, string id, bool settingsOn = true, string engine = "greeneye")
        {
            var rows = new Dictionary<string, List<CatalogMod>>
            {
                [engine] = [new() { Engine = engine, Id = "lamp", Name = "Lamp", State = ModRunState.Loaded, Emf = engine == "emf" ? new EmfFacts("/config", true, false, []) : null }],
                ["kiln"] = [new() { Engine = "kiln", Id = "lamp-controls", Name = "Lamp", State = ModRunState.Loaded, SettingsFor = (engine, "lamp") }],
            };
            ModCatalog.CrashSkipped(rows, [(kind, id, true)]);
            return Assert.Single(ModPairs.Fold([.. rows["kiln"], .. rows[engine]],
                m => new ModPairs.Listing(m.Engine != "kiln" || settingsOn, [ModPairs.Key(m.Engine, m.Id)])));
        }
        ModDetail Detail(CatalogMod m, params GameMenuRow[] entries)
        {
            var snapshot = new CatalogSnapshot { Mods = [m] };
            return ModDetail.For(Assert.Single(Library(snapshot).Rows), null, new ModDetailFacts("client", snapshot, entries, true, true, false));
        }

        // the settings part: the row needs attention, says which part, and Try again is for that part
        var row = Row("kiln", "lamp-controls");
        Assert.True(row.CrashSkipped && row.NeedsAttention);
        Assert.StartsWith("Kiln: ", row.Reason);
        Assert.Equal(["lamp-controls"], row.Parts().Select(p => p.SkippedStartId).OfType<string>());
        Assert.Equal(ModPrimaryAction.TryAgain, Detail(row).Primary);
        Assert.Equal(ModPrimaryAction.TryAgain, Detail(Row("kiln", "lamp-controls", engine: "emf")).Primary);  // not the EMF mod's switch

        // the mod itself: the menu entries of its settings stay below Try again
        row = Row("greeneye", "lamp");
        Assert.StartsWith("Greeneye: ", row.Reason);
        var entry = new GameMenuRow(1, MenuLocation.PauseMenu, "First", "Lamp", true, false);
        var d = Detail(row, entry);
        Assert.Equal(ModPrimaryAction.TryAgain, d.Primary);
        Assert.Equal(entry, Assert.Single(d.MoreEntries));

        // settings the player has switched off are off, nothing more
        row = Row("kiln", "lamp-controls", settingsOn: false);
        Assert.Equal((false, ModRunState.Loaded), (row.NeedsAttention, row.State));
        Assert.Equal("Kiln: " + KilnText.T("catalog.profile.off"), row.Reason);
    }

    [Fact]
    public void A_settings_part_switched_off_leaves_the_mod_on()
    {
        Profile(settingsOn: false);
        var s = Read(Settings(ModState.Skipped, "disabled in profile"));
        var m = Assert.Single(s.Mods);
        Assert.Equal(("greeneye", ModRunState.Loaded, "Kiln: Disabled in profile"), (m.Engine, m.State, m.Reason));
        Assert.Equal(ModPackageState.On, Assert.Single(Library(s).Rows).State);
    }

    [Fact]
    public void Settings_whose_mod_is_switched_off_or_not_there_stay_their_own_row_and_say_so()
    {
        Profile(gameplayOn: false);
        var s = Read(Settings());
        Assert.Equal(2, s.Mods.Count);
        Assert.Equal("Settings only. Import or enable greeneye:radiance for gameplay.", Row(s, "radiance-controls").Reason);

        Profile();
        s = Read(Settings(target: ("greeneye", "lamp")));
        Assert.Equal(2, s.Mods.Count);
        Assert.Equal("Settings only. Import or enable greeneye:lamp for gameplay.", Row(s, "radiance-controls").Reason);
        Assert.Null(Row(s, "radiance").Reason);
    }

    [Fact]
    public void Only_a_declared_pair_counts_never_the_same_name()
    {
        Profile();
        Assert.Equal(2, Read(Settings() with { SettingsFor = null }).Mods.Count);
        // a declaration Kiln cannot read
        Assert.Equal(2, Read(Settings() with { SettingsFor = ("", "") }).Mods.Count);
    }

    [Fact]
    public void A_kiln_mod_and_its_settings_mod_are_one_row_too()
    {
        var game = new KilnModInput("glide", "Glide", "3.0.0", Dir("library", "kiln", "glide"), ModSide.Both, ModState.Loaded, null, [], 0);
        var s = Read(game, Settings(id: "glide-controls", name: "Glide", target: ("kiln", "glide")) with { LoadIndex = 1 });
        var m = Assert.Single(s.Mods);
        Assert.Equal(("glide", "3.0.0", 0), (m.Id, m.Version, m.LoadIndex));
        Assert.Equal(1, s.Engines.Single(e => e.Kind == "kiln").Count);
        var page = new PageMods { HasSettings = id => id == "glide-controls" };
        Assert.Equal("glide-controls", page.SettingsOf(Assert.Single(Library(s).Rows)));

        // the engine's name would not say which of the two failed
        s = Read(game, Settings(ModState.Failed, "boom", id: "glide-controls", name: "Glide", target: ("kiln", "glide")));
        Assert.Equal("Settings: Boom", Assert.Single(s.Mods).Reason);
        Assert.Contains("Settings: Failed", Assert.Single(Library(s).Rows).Subtitle);
        s = Read(game with { State = ModState.Failed, Error = "bang" }, Settings(id: "glide-controls", name: "Glide", target: ("kiln", "glide")));
        Assert.Equal("Bang", Assert.Single(s.Mods).Reason);
        Assert.Contains("Kiln: Failed", Assert.Single(Library(s).Rows).Subtitle);
    }

    [Fact]
    public void A_dependency_on_the_settings_part_is_not_missing()
    {
        Profile();
        var hud = new KilnModInput("hud", "HUD", "1.0.0", Dir("library", "kiln", "hud"), ModSide.Client, ModState.Loaded, null,
            [new("radiance-controls", "*", false)], 1);
        var s = Read(Settings(), hud);
        var row = Library(s).Rows.Single(r => r.Mod.Id == "hud");
        var d = ModDetail.For(row, null, new ModDetailFacts("client", s, [], false, null, false));
        Assert.Single(d.Needs);
        Assert.DoesNotContain(d.Needs, n => n.Tone == UiTone.Bad);
    }

    [Fact]
    public void A_skipped_copy_of_the_settings_part_is_no_row_of_its_own()
    {
        Profile();
        var copy = Dir("kiln", "mods", "radiance-controls");
        // the host's own words for a kiln/mods copy the profile wins over (DropinReasons.ProfileWins)
        var skipped = Settings(ModState.Skipped, "the profile lists radiance-controls too (the profile wins over kiln/mods)")
            with { Directory = copy };
        var lib = Library(Read(Settings(), skipped));
        var row = Assert.Single(lib.Rows);
        Assert.Equal(("radiance", copy), (row.Mod.Id, Assert.Single(row.Duplicates).Folder));
        Assert.Equal(1, lib.Total);
    }
}
