// SPDX-License-Identifier: MIT
// Data-pack structures (K13, since 0.2.0-dev.32.16) without a game: the "structures" section of a mod's content/*.json
// (StructureRules), the book of every pack's rules (StructureBook) and the runner that places them (StructureRunner)
// against a fake world. The game side (placing through Build.PlaceOnce and Schematic.Paste as the pack's mod) is a lab's.
using Kiln;
using Xunit;

namespace TerrainTests;

public sealed class StructureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-structures-" + Guid.NewGuid().ToString("N"));

    public StructureTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "pack-mod", "structures"));
        Directory.CreateDirectory(Path.Combine(_root, "other", "structures"));
        Kschem("pack-mod", "tower.kschem", 3, 4, 3);
        Kschem("pack-mod", "camp.kschem", 5, 2, 5);
        Kschem("other", "well.kschem", 2, 2, 2);
        File.WriteAllText(Path.Combine(_root, "pack-mod", "structures", "broken.kschem"), "not a schematic");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private void Kschem(string mod, string file, int sx, int sy, int sz)
    {
        var cells = Enumerable.Repeat(Voxel.Of(155), sx * sy * sz).ToArray();
        new Schematic(sx, sy, sz, cells) { Name = Path.GetFileNameWithoutExtension(file) }
            .Save(Path.Combine(_root, mod, "structures", file));
    }

    private string? Dir(string mod) => Directory.Exists(Path.Combine(_root, mod)) ? Path.Combine(_root, mod) : null;

    private StructureParse Parse(string json, string owner = "pack:pack-mod", string source = "pack-mod/content/structures.json") =>
        StructureRules.Parse(json, owner, source, Dir, Schematic.Load);

    // ------------------------------------------------------------------------------------------------ the section ----

    [Fact]
    public void A_complete_rule_reads_into_one_structure()
    {
        var p = Parse("""
            { "tower": { "place": "once", "at": [3024, 902.5, 1552], "rotation": 90, "mode": "merge", "clearProps": true,
                         "flags": ["inBases", "respectZones", "allowAltars"], "displayName": "Old Tower" } }
            """);
        Assert.Empty(p.Errors);
        Assert.Empty(p.Warnings);
        var r = Assert.Single(p.Rules);
        Assert.Equal("pack-mod:tower", r.Id);
        Assert.Equal("pack-mod", r.Mod);
        Assert.Equal("tower", r.Name);
        Assert.Equal("structure:tower", r.Key);
        Assert.Equal("structures/tower.kschem", r.File);
        Assert.Equal("Old Tower", r.DisplayName);
        Assert.Equal(StructurePlacement.Once, r.Placement);
        Assert.Equal(new WorldPosition(3024, 902.5, 1552), r.At);
        Assert.Equal(1, r.Rotation);  // quarter turns
        Assert.Equal(PasteMode.Merge, r.Mode);
        Assert.True(r.ClearProps);
        Assert.Equal(BuildFlags.InBases | BuildFlags.RespectZones | BuildFlags.AllowAltars, r.Flags);
        Assert.False(r.Repeat);
        Assert.Equal((3, 4, 3), (r.Schematic.SizeX, r.Schematic.SizeY, r.Schematic.SizeZ));
        Assert.Equal("pack:pack-mod", r.Owner);
        Assert.Equal("pack-mod/content/structures.json", r.Source);
    }

    [Fact]
    public void Defaults_are_once_replace_no_flags_and_the_schematic_named_like_the_structure()
    {
        var p = Parse("""{ "tower": { "at": [1, 2, 3] }, "big-camp": { "schematic": "camp", "place": "command" } }""");
        Assert.Empty(p.Errors);
        var tower = p.Rules.Single(r => r.Name == "tower");
        Assert.Equal(StructurePlacement.Once, tower.Placement);
        Assert.Equal(PasteMode.Replace, tower.Mode);
        Assert.Equal(BuildFlags.None, tower.Flags);
        Assert.Equal(0, tower.Rotation);
        Assert.Equal("tower", tower.DisplayName);  // the schematic's own name, which is the file's here
        var camp = p.Rules.Single(r => r.Name == "big-camp");
        Assert.Equal("structures/camp.kschem", camp.File);  // ".kschem" added
        Assert.Null(camp.At);
        Assert.Equal(StructurePlacement.Command, camp.Placement);
        Assert.False(string.IsNullOrEmpty(camp.DisplayName));
    }

    [Fact]
    public void Each_bad_rule_is_refused_with_its_reason_and_the_good_ones_still_read()
    {
        var p = Parse("""
            {
              "good": { "schematic": "tower.kschem", "at": [0, 0, 0] },
              "no-at": { "schematic": "tower.kschem", "place": "once" },
              "turned": { "schematic": "tower.kschem", "at": [0, 0, 0], "rotation": 45 },
              "how": { "schematic": "tower.kschem", "place": "sometimes", "at": [0, 0, 0] },
              "flagged": { "schematic": "tower.kschem", "at": [0, 0, 0], "flags": ["dryRun"] },
              "gone-later": { "schematic": "tower.kschem", "at": [0, 0, 0], "flags": ["transient"] },
              "both": { "schematic": "tower.kschem", "place": "command", "repeat": true, "flags": ["transient", "gameSave"] },
              "again": { "schematic": "tower.kschem", "at": [0, 0, 0], "repeat": true },
              "nameless-event": { "schematic": "tower.kschem", "place": "event" },
              "escape": { "schematic": "../../evil.kschem", "place": "command" },
              "missing": { "schematic": "nothing.kschem", "place": "command" },
              "broken": { "place": "command" },
              "bad name!": { "schematic": "tower.kschem", "place": "command" },
              "far": { "schematic": "tower.kschem", "at": [0, "up", 0] },
              "listed": [1, 2]
            }
            """);
        Assert.Equal("good", Assert.Single(p.Rules).Name);
        void Has(string name, string words) =>
            Assert.Contains(p.Errors, e => e.Contains($"'{name}'", StringComparison.Ordinal) && e.Contains(words, StringComparison.Ordinal));
        Has("no-at", "\"at\"");
        Has("turned", "0, 90, 180 or 270");
        Has("how", "\"once\", \"command\" or \"event\"");
        Has("flagged", "dryRun");
        Has("gone-later", "transient");
        Has("both", "gameSave");
        Has("again", "repeat");
        Has("nameless-event", "\"event\"");
        Has("escape", "structures/ folder");
        Has("missing", "structures/nothing.kschem");
        Has("broken", "structures/broken.kschem");
        Has("bad name!", "letters, digits");
        Has("far", "\"at\"");
        Has("listed", "an object");
        Assert.Equal(14, p.Errors.Count);
    }

    [Fact]
    public void Unknown_keys_and_an_event_name_without_event_placement_are_warnings()
    {
        var p = Parse("""{ "tower": { "at": [0, 0, 0], "colour": "red", "event": "dawn", "comment": "ok" } }""");
        Assert.Empty(p.Errors);
        Assert.Single(p.Rules);
        Assert.Contains(p.Warnings, w => w.Contains("'colour'", StringComparison.Ordinal));
        Assert.Contains(p.Warnings, w => w.Contains("\"event\"", StringComparison.Ordinal));
        Assert.Equal(2, p.Warnings.Count);
    }

    [Fact]
    public void A_section_that_is_no_object_or_no_json_is_one_error()
    {
        Assert.Contains("an object", Assert.Single(Parse("[1]").Errors), StringComparison.Ordinal);
        Assert.Single(Parse("{ nope").Errors);
        var noted = Parse("""{ "comment": "the camp's huts", "@fields": 1, "camp": { "place": "command" } }""");
        Assert.Equal("pack-mod:camp", Assert.Single(noted.Rules).Id);
        Assert.Empty(noted.Errors);
    }

    [Fact]
    public void The_owner_names_the_mod_and_the_content_sync_layer_is_not_read()
    {
        var code = Parse("""{ "well": { "place": "event", "event": "rain" } }""", "mod:other", "other: Content.Apply");
        Assert.Equal("other:well", Assert.Single(code.Rules).Id);
        var sync = Parse("""{ "well": { "place": "event", "event": "rain" } }""", "sync", "sync");
        Assert.Empty(sync.Rules);
        Assert.Empty(sync.Errors);
        var nowhere = Parse("""{ "well": { "place": "command" } }""", "pack:not-here", "not-here/content/x.json");
        Assert.Contains("not-here", Assert.Single(nowhere.Errors), StringComparison.Ordinal);
    }

    // --------------------------------------------------------------------------------------------------- the book ----

    [Fact]
    public void The_book_keeps_each_pack_file_and_a_later_file_of_the_mod_replaces_a_structure_of_the_same_name()
    {
        var book = new StructureBook();
        Assert.Empty(book.Apply("pack:pack-mod", "pack-mod/content/a.json",
            Parse("""{ "tower": { "at": [1, 1, 1] }, "camp": { "place": "command" } }""", source: "pack-mod/content/a.json").Rules));
        var warnings = book.Apply("pack:pack-mod", "pack-mod/content/b.json",
            Parse("""{ "tower": { "at": [2, 2, 2] } }""", source: "pack-mod/content/b.json").Rules);
        Assert.Contains("pack-mod/content/a.json", Assert.Single(warnings), StringComparison.Ordinal);
        book.Apply("pack:other", "other/content/x.json", Parse("""{ "well": { "place": "event", "event": "rain" } }""", "pack:other", "other/content/x.json").Rules);
        Assert.Equal(new[] { "pack-mod:tower", "pack-mod:camp", "other:well" }, book.All().Select(r => r.Id));
        Assert.Equal(new WorldPosition(2, 2, 2), book.Find("PACK-MOD:Tower")!.At);  // ids are found ignoring case
        Assert.Equal(new[] { "other", "pack-mod" }, book.Mods.Order());

        book.Revert("pack:pack-mod", "pack-mod/content/b.json");
        Assert.Equal(new WorldPosition(1, 1, 1), book.Find("pack-mod:tower")!.At);
        book.Revert("pack:pack-mod", null);
        Assert.Equal(new[] { "other:well" }, book.All().Select(r => r.Id));
        book.Revert("", null);
        Assert.Empty(book.All());
    }

    // ------------------------------------------------------------------------------------------------- the runner ----

    private sealed class FakeWorld : IStructureWorld
    {
        public bool Ready { get; set; }
        public bool On { get; set; } = true;
        public string? WorldId { get; set; } = "world-a";
        public long Session { get; set; } = 1;
        public HashSet<string> Loaded { get; } = ["pack-mod", "other"];
        public Dictionary<(string World, string Id), PlaceOnceRecord> Records { get; } = new();
        public List<(string Id, WorldPosition At, int Rotation, EntityId Actor)> Pastes { get; } = [];
        public List<(LogLevel Level, string Text)> Lines { get; } = [];
        public TaskCompletionSource<StructureResult>? Hold;
        public string? Refuse;

        public bool ModLoaded(string mod) => Loaded.Contains(mod);

        public Task<StructureResult> Place(StructureRule rule, WorldPosition at, int rotation, EntityId actor)
        {
            if (Hold is { } hold) return hold.Task;
            if (Refuse is { } why) return Task.FromResult(StructureResult.Failed(rule, StructureRefusal.PasteFailed, why));
            if (!rule.Repeat && Records.TryGetValue((WorldId!, rule.Id), out var had))
                return Task.FromResult(StructureResult.Done(rule, false, true, had, null));
            Pastes.Add((rule.Id, at, rotation, actor));
            var record = new PlaceOnceRecord { Key = rule.Key, At = [at.X, at.Y, at.Z], Rotation = rotation, Schematic = rule.Schematic.Name };
            if (!rule.Repeat) Records[(WorldId!, rule.Id)] = record;
            return Task.FromResult(StructureResult.Done(rule, true, false, rule.Repeat ? null : record, null));
        }

        public PlaceOnceRecord? Record(StructureRule rule) => Records.GetValueOrDefault((WorldId!, rule.Id));

        public bool Forget(StructureRule rule) => Records.Remove((WorldId!, rule.Id));

        public void Log(LogLevel level, string text) => Lines.Add((level, text));
    }

    private (StructureBook Book, FakeWorld World, StructureRunner Runner) Runner(string json = """
        {
          "tower": { "at": [10, 20, 30], "rotation": 180 },
          "camp": { "place": "command", "flags": ["inBases"] },
          "fort": { "schematic": "camp", "place": "event", "event": "Flame-3", "at": [5, 5, 5] },
          "tent": { "schematic": "camp", "place": "event", "event": "flame-3", "repeat": true },
          "hut": { "schematic": "camp", "place": "event", "event": "rain", "at": [1, 1, 1] }
        }
        """)
    {
        var book = new StructureBook();
        book.Apply("pack:pack-mod", "pack-mod/content/s.json", Parse(json).Rules);
        var world = new FakeWorld();
        return (book, world, new StructureRunner(book, world));
    }

    [Fact]
    public void A_once_structure_is_placed_when_the_world_runs_and_once_per_world()
    {
        var (book, world, runner) = Runner();
        runner.Tick();
        Assert.Empty(world.Pastes);  // the world does not run yet
        world.Ready = true;
        runner.Tick();
        Assert.Equal(("pack-mod:tower", new WorldPosition(10, 20, 30), 2), (world.Pastes[0].Id, world.Pastes[0].At, world.Pastes[0].Rotation));
        Assert.Single(world.Pastes);  // command and event structures wait to be asked
        runner.Tick();
        Assert.Single(world.Pastes);  // tried once in this world

        // the packs applied again (a file edited, a reload): tried again, and the world's record says it is there
        book.Apply("pack:pack-mod", "pack-mod/content/s.json", Parse("""{ "tower": { "at": [10, 20, 30] } }""").Rules);
        runner.Tick();
        Assert.Single(world.Pastes);

        // another world (a hosted game that loaded another save): placed there too
        world.WorldId = "world-b";
        runner.Tick();
        Assert.Equal(2, world.Pastes.Count);
    }

    // A world loaded again in the same process, and the next of two new worlds that have no id until their first save, are
    // other server sessions: the runner kept what it had tried by world id alone, so a "once" structure that failed was
    // never tried again (List kept the old failure) and the second unsaved world got no "once" structures at all.
    [Fact]
    public void An_unfinished_placement_cannot_block_or_finish_in_the_next_session()
    {
        var (_, world, runner) = Runner();
        world.Ready = true;
        var old = world.Hold = new TaskCompletionSource<StructureResult>();
        runner.Tick();
        world.Hold = null;
        world.Session++;
        runner.Tick();
        Assert.Single(world.Pastes);
        old.SetCanceled();
        Assert.Null(runner.List().Single(s => s.Id == "pack-mod:tower").LastFailure);
    }

    [Fact]
    public void A_once_structure_that_failed_is_tried_again_when_the_world_loads_again()
    {
        var (_, world, runner) = Runner();
        world.Ready = true;
        world.Refuse = "the tiles did not load in time";
        runner.Tick();
        world.Refuse = null;
        runner.Tick();
        Assert.Empty(world.Pastes);  // tried once in this session
        world.Session++;
        runner.Tick();
        Assert.Single(world.Pastes);
    }

    [Fact]
    public void Nothing_is_placed_at_the_start_while_the_row_is_off()
    {
        // build.structures needs build.persist: a "once" structure pasted without Kiln's save regions would be gone after a
        // restart while its once-per-world record stays, so it would never come back
        var (_, world, runner) = Runner();
        world.Ready = true;
        world.On = false;
        runner.Tick();
        Assert.Empty(world.Pastes);
        world.On = true;
        runner.Tick();
        Assert.Single(world.Pastes);
    }

    [Fact]
    public void A_schematic_whose_lengths_claim_more_than_the_file_holds_is_an_error_not_a_huge_allocation()
    {
        var good = File.ReadAllBytes(Path.Combine(_root, "pack-mod", "structures", "tower.kschem"));
        var jlen = BitConverter.ToInt32(good, 12);
        var at = 16 + jlen;
        foreach (var (offset, claim) in new[] { (at, 0x7FFFFFFF), (at, 1 << 30), (12, (64 << 20) - 1) })
        {
            var bad = good[..(offset + 4)];
            BitConverter.GetBytes(claim).CopyTo(bad, offset);
            File.WriteAllBytes(Path.Combine(_root, "pack-mod", "structures", "liar.kschem"), bad);
            var before = GC.GetAllocatedBytesForCurrentThread();
            var p = Parse("""{ "liar": { "place": "command" } }""");
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 16 << 20, $"claim {claim:x} at {offset} allocated its length");
            Assert.Contains("structures/liar.kschem", Assert.Single(p.Errors), StringComparison.Ordinal);
            Assert.Empty(p.Rules);
        }
    }

    // A pack's schematics are kept by path so that a re-application reads only changed files. A file renamed or removed
    // while the pack was edited (castle_v1 .. castle_v20, a few MB each) stayed held for the rest of the game.
    [Fact]
    public void A_schematic_whose_file_was_renamed_is_not_kept()
    {
        var dir = Path.Combine(_root, "pack-mod", "structures");
        var first = Path.Combine(dir, "castle_v1.kschem");
        var second = Path.Combine(dir, "castle_v2.kschem");
        File.Copy(Path.Combine(dir, "tower.kschem"), first);
        BuildStructures.LoadSchematic(first);
        Assert.True(BuildStructures.HoldsSchematic(first));
        File.Move(first, second);
        BuildStructures.LoadSchematic(second);
        Assert.True(BuildStructures.HoldsSchematic(second));
        Assert.False(BuildStructures.HoldsSchematic(first));
    }

    [Fact]
    public void A_structure_of_a_mod_that_is_not_loaded_waits()
    {
        var (_, world, runner) = Runner();
        world.Ready = true;
        world.Loaded.Clear();
        runner.Tick();
        Assert.Empty(world.Pastes);
        world.Loaded.Add("pack-mod");
        runner.Tick();
        Assert.Single(world.Pastes);
    }

    [Fact]
    public async Task Asking_for_a_structure_gives_a_defined_refusal_or_places_it()
    {
        var (_, world, runner) = Runner();

        var early = await runner.Place("pack-mod:camp", new PlaceStructureOptions { At = new WorldPosition(1, 2, 3) });
        Assert.Equal(StructureRefusal.WorldNotRunning, early.Refusal);
        Assert.False(early.Ok);
        Assert.False(string.IsNullOrEmpty(early.Reason));

        world.Ready = true;
        var unknown = await runner.Place("pack-mod:nothing", null);
        Assert.Equal(StructureRefusal.UnknownStructure, unknown.Refusal);
        Assert.Equal("pack-mod:nothing", unknown.DisplayName);  // never null, also for an unknown id

        var nowhere = await runner.Place("pack-mod:camp", null);
        Assert.Equal(StructureRefusal.NoPosition, nowhere.Refusal);

        var placed = await runner.Place("pack-mod:camp", new PlaceStructureOptions { At = new WorldPosition(7, 8, 9), Rotation = 3, Actor = new EntityId(42) });
        Assert.True(placed.Ok);
        Assert.True(placed.Placed);
        Assert.Null(placed.Reason);
        Assert.Equal(StructureRefusal.None, placed.Refusal);
        Assert.Equal(("pack-mod:camp", new WorldPosition(7, 8, 9), 3, new EntityId(42)), world.Pastes[^1]);

        var again = await runner.Place("pack-mod:camp", new PlaceStructureOptions { At = new WorldPosition(7, 8, 9) });
        Assert.True(again.Ok);
        Assert.True(again.AlreadyPlaced);  // once per world unless its rule says repeat

        world.Loaded.Remove("pack-mod");
        Assert.Equal(StructureRefusal.ModNotLoaded, (await runner.Place("pack-mod:tower", null)).Refusal);
    }

    [Fact]
    public async Task A_structure_being_placed_is_busy_and_finishes_as_not_loaded_when_its_mod_goes_meanwhile()
    {
        var (_, world, runner) = Runner();
        world.Ready = true;
        world.Hold = new TaskCompletionSource<StructureResult>();
        var first = runner.Place("pack-mod:camp", new PlaceStructureOptions { At = new WorldPosition(1, 1, 1) });
        Assert.False(first.IsCompleted);
        Assert.Equal(StructureRefusal.Busy, (await runner.Place("pack-mod:camp", new PlaceStructureOptions { At = new WorldPosition(1, 1, 1) })).Refusal);

        world.Loaded.Remove("pack-mod");  // its scheduler drops the placement's continuations: it would never finish
        runner.Tick();
        var r = await first;
        Assert.Equal(StructureRefusal.ModNotLoaded, r.Refusal);

        world.Loaded.Add("pack-mod");
        world.Hold = null;
        Assert.True((await runner.Place("pack-mod:camp", new PlaceStructureOptions { At = new WorldPosition(1, 1, 1) })).Ok);
    }

    [Fact]
    public async Task A_structure_event_places_every_structure_that_waits_for_it()
    {
        var (_, world, runner) = Runner();
        world.Ready = true;
        var results = await runner.Raise("FLAME-3", new PlaceStructureOptions { At = new WorldPosition(4, 4, 4) });
        Assert.Equal(new[] { "pack-mod:fort", "pack-mod:tent" }, results.Select(r => r.Id));
        Assert.All(results, r => Assert.True(r.Ok));
        Assert.Contains(world.Pastes, p => p.Id == "pack-mod:fort" && p.At == new WorldPosition(5, 5, 5));  // its own point wins
        Assert.Contains(world.Pastes, p => p.Id == "pack-mod:tent" && p.At == new WorldPosition(4, 4, 4));  // it has none
        Assert.DoesNotContain(world.Pastes, p => p.Id == "pack-mod:hut");

        // fort is once per world; tent repeats; without a position a rule's own point is used, and tent has none
        var second = await runner.Raise("flame-3", null);
        Assert.True(second.Single(r => r.Id == "pack-mod:fort").AlreadyPlaced);
        Assert.Equal(StructureRefusal.NoPosition, second.Single(r => r.Id == "pack-mod:tent").Refusal);

        Assert.Empty(await runner.Raise("nobody-listens", null));
    }

    [Fact]
    public async Task The_list_says_what_is_placed_and_why_the_last_try_failed()
    {
        var (_, world, runner) = Runner();
        world.Ready = true;
        world.Refuse = "paste: Base, 0 prop(s) failed";
        runner.Tick();
        var tower = runner.List().Single(s => s.Id == "pack-mod:tower");
        Assert.Null(tower.Placed);
        Assert.Equal("paste: Base, 0 prop(s) failed", tower.LastFailure);
        Assert.Contains(world.Lines, l => l.Level == LogLevel.Warn && l.Text.Contains("pack-mod:tower", StringComparison.Ordinal));

        world.Refuse = null;
        Assert.True((await runner.Place("pack-mod:tower", null)).Ok);
        tower = runner.List().Single(s => s.Id == "pack-mod:tower");
        Assert.NotNull(tower.Placed);
        Assert.Null(tower.LastFailure);
        Assert.Equal(new WorldPosition(10, 20, 30), tower.At);
        Assert.Equal(StructurePlacement.Once, tower.Placement);
        Assert.All(runner.List(), s => Assert.False(string.IsNullOrEmpty(s.DisplayName)));
        Assert.Equal("flame-3", runner.List().Single(s => s.Id == "pack-mod:tent").Event);
        Assert.True(runner.List().Single(s => s.Id == "pack-mod:tent").Repeat);

        Assert.True(runner.Forget("pack-mod:tower"));
        Assert.Null(runner.List().Single(s => s.Id == "pack-mod:tower").Placed);
        Assert.False(runner.Forget("pack-mod:nothing"));
    }

    [Fact]
    public void The_row_waits_while_an_input_is_pending_or_not_reported_and_is_decided_once_every_input_is()
    {
        string[] needs = ["kiln.build", "build.write", "build.persist", "kiln.saves", "kiln.gamedata"];
        var rows = needs.ToDictionary(n => n, n => new Capability(n, CapabilityState.Available, CapabilityReason.None, "", "core"));
        Capability Get(string n) => rows.TryGetValue(n, out var c) ? c : new Capability(n, CapabilityState.Unavailable, CapabilityReason.Unknown, "no row", "");

        Assert.Equal(StructureRowState.On, StructureRow.Decide(needs, Get));

        // the first service tick can come before an input is decided: that is no reason to stay off for the session
        rows["build.persist"] = new Capability("build.persist", CapabilityState.Pending, CapabilityReason.Session, "", "sigdb");
        Assert.Equal(StructureRowState.Waiting, StructureRow.Decide(needs, Get));
        rows.Remove("build.persist");  // not reported yet
        Assert.Equal(StructureRowState.Waiting, StructureRow.Decide(needs, Get));
        rows["build.persist"] = new Capability("build.persist", CapabilityState.Available, CapabilityReason.None, "", "sigdb");
        Assert.Equal(StructureRowState.On, StructureRow.Decide(needs, Get));  // decided on a later tick

        // an input that is off for good decides it off, also while another still waits
        rows["kiln.saves"] = new Capability("kiln.saves", CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "", "core");
        rows["kiln.gamedata"] = new Capability("kiln.gamedata", CapabilityState.Pending, CapabilityReason.Session, "", "core");
        Assert.Equal(StructureRowState.Off, StructureRow.Decide(needs, Get));
    }

    [Fact]
    public void The_api_is_off_by_its_row_and_a_blank_id_or_event_is_a_bad_argument_first()
    {
        using var kiln = new Kiln.TestKit.KilnHarness();
        kiln.Step(2);
        kiln.Capabilities.Override("build.structures", false, "switched off by the test");
        Assert.False(kiln.Run(() => Build.StructuresAvailable));
        Assert.Equal("build.structures", Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Build.Structures)).Capability);
        Assert.Equal("build.structures", Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => (object)Build.PlaceStructure("pack-mod:tower"))).Capability);
        Assert.Equal("build.structures", Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => (object)Build.RaiseStructureEvent("rain"))).Capability);
        Assert.Equal("build.structures", Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Build.ForgetStructure("pack-mod:tower"))).Capability);
        Assert.Throws<ArgumentException>(() => kiln.Run(() => (object)Build.PlaceStructure(" ")));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => (object)Build.RaiseStructureEvent("")));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Build.ForgetStructure(" ")));
    }
}
