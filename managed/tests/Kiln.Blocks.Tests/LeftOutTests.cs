// SPDX-License-Identifier: MIT
// One bad block doesn't take the mod with it (0.2.0-dev.33.31): a data block that fails costs what needs it and nothing
// else, code that names such a block gets a handle that says it was left out instead of an exception out of OnLoad, and
// kiln.log has one line for the broken block and everything that went with it.
using Kiln;
using Xunit;

namespace LeftOutOfAMod;

public sealed class LeftOutTests : IDisposable
{
    private readonly List<string> _dirs = [];
    private readonly List<ModContext> _contexts = [];
    private readonly IModsBackend? _mods = ModsBackend.Current;
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly Lowered.ILoweredSink? _sink = Lowered._sinkOverride;
    private readonly Kiln.BlockTests.NpcFixtureScope _npc = new(pets: true);
    private readonly Capture _log = new();

    public LeftOutTests()
    {
        Backend.Current = _log;
        Lowered._sinkOverride = new Sink();
        NpcServerSide.OnTickThread = () => false;
        NpcServerSide.IsClient = () => true;
        NpcServerSide.ServerRunning = () => false;
    }

    public void Dispose()
    {
        ModContext.CurrentMod = null;
        Blocks.TickThreadForTests = null;
        ModsBackend.Current = _mods;
        Backend.Current = _backend;
        Lowered._sinkOverride = _sink;
        BlocksStartup.ResetStartForTests();
        _npc.Dispose();
        foreach (var c in _contexts) c.Retire();
        foreach (var d in _dirs)
            try { Directory.Delete(d, recursive: true); }
            catch (IOException) { }
    }

    private sealed class Capture : IKilnBackend
    {
        public readonly List<(LogLevel Level, string Text)> Lines = [];
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text)
        {
            lock (Lines) Lines.Add((level, text));
        }
    }

    private sealed class Sink : Lowered.ILoweredSink
    {
        public void Program(ulong owner, Guid guid, byte[] blob) { }
        public void Clone(ulong owner, string section, System.Text.Json.Nodes.JsonObject def) { }
        public void Item(ulong owner, ItemDefinition d) { }
        public void Recipe(ulong owner, RecipeDefinition d) { }
    }

    private (string Id, ModContext Context) Mod(string data)
    {
        var id = $"left-{Guid.NewGuid():N}"[..20];
        var dir = Path.Combine(Path.GetTempPath(), $"kiln-left-out-{Guid.NewGuid():N}");
        _dirs.Add(dir);
        Directory.CreateDirectory(Path.Combine(dir, "blocks"));
        File.WriteAllText(Path.Combine(dir, "blocks", "a.json"), data);
        Directory.CreateDirectory(Path.Combine(dir, "models"));
        File.WriteAllText(Path.Combine(dir, "models", "fox.gltf"), "{}");  // there, and not cooked
        File.WriteAllText(Path.Combine(dir, "kiln.mod.json"), $$"""{ "id": "{{id}}", "version": "1.0.0", "clients": "mod" }""");
        var info = new ModInfo(id, id, "1", dir);
        var context = HostAccess.CreateContext(info, (ulong)(5200 + _contexts.Count), ".");
        _contexts.Add(context);
        ModsBackend.Current = new ListedMods(new ModEntry(id, id, "1", dir, ModSide.Server, ModState.Loaded, null, [], 0, info));
        Blocks.TickThreadForTests = true;
        return (id, context);
    }

    private static T In<T>(ModContext mod, Func<T> code)
    {
        ModContext.CurrentMod = mod;
        try { return code(); }
        finally { ModContext.CurrentMod = null; }
    }

    private List<string> ErrorLines(string id) => _log.Lines.Where(l => l.Level == LogLevel.Error && l.Text.Contains(id, StringComparison.Ordinal)).Select(l => l.Text).ToList();

    private const string Chain = """
        { "format": 1, "effects": {
            "good": { "heal": 1 },
            "uses": { "then": [ "bad" ] },
            "bad": { "nope": 1 },
            "twice": { "then": [ "uses" ] },
            "fine": { "heal": 2 } } }
        """;

    [Fact]
    public void One_bad_data_block_costs_what_needs_it_and_one_line_says_so()
    {
        var (id, _) = Mod(Chain);

        BlocksStartup.CompileLoaded();

        Assert.NotNull(Blocks.Find("good", id));
        Assert.NotNull(Blocks.Find("fine", id));
        foreach (var gone in new[] { "bad", "uses", "twice" }) Assert.Null(Blocks.Find(gone, id));
        var errors = Blocks.Report()[id].Errors;
        Assert.Equal(3, errors.Count);
        Assert.Contains(errors, e => e.Contains("effect uses", StringComparison.Ordinal) && e.Contains("needs \"bad\"", StringComparison.Ordinal));
        var line = Assert.Single(ErrorLines(id));  // the broken block, once, with everything that went with it
        Assert.Contains("effects.bad", line);
        Assert.Contains("left out with it: effect twice, effect uses", line);
    }

    [Fact]
    public void Code_that_names_a_left_out_block_goes_on_and_its_handle_says_why()
    {
        var (id, context) = Mod("""{ "format": 1, "effects": { "good": { "heal": 1 }, "bad": { "nope": 1 } } }""");

        var mine = In(context, () => Blocks.Define("mine", new EffectBlock { Then = ["bad"] }));
        var again = In(context, () => Blocks.Define("again", new EffectBlock { Then = [mine] }));  // by the handle it just got
        var fine = In(context, () => Blocks.Define("fine", new EffectBlock { Then = ["good"] }));

        Assert.Contains("needs \"bad\"", mine.LeftOut);
        Assert.Equal((BlockIds.Derive(id, "effect", "mine"), "mine"), (mine.Guid, mine.GameName));  // as when it is there
        Assert.NotEqual(again.Id, mine.Id);  // and no 0, which every empty slot has and two of them would share
        Assert.Contains("needs \"mine\"", again.LeftOut);
        Assert.Null(fine.LeftOut);
        Assert.Null(Blocks.Find("mine", id));
        Assert.Same(fine, Blocks.Find("fine", id));

        BlocksStartup.CompileLoaded();

        var line = Assert.Single(ErrorLines(id));
        Assert.Contains("effect again, effect mine", line);
    }

    [Fact]
    public void A_second_definition_that_fails_leaves_the_first_one_in_the_game()
    {
        var (id, context) = Mod("""{ "format": 1, "effects": { "bad": { "nope": 1 } } }""");

        var first = In(context, () => Blocks.Define("mine", new EffectBlock { Heal = 1 }));
        var second = In(context, () => Blocks.Define("mine", new EffectBlock { Then = ["bad"] }));
        var uses = In(context, () => Blocks.Define("uses", new EffectBlock { Then = ["mine"] }));

        Assert.Contains("needs \"bad\"", second.LeftOut);
        Assert.Same(first, Blocks.Find("mine", id));
        Assert.Null(uses.LeftOut);
        Assert.Contains(_log.Lines, l => l.Text.Contains("the one before it stays", StringComparison.Ordinal));
    }

    [Fact]
    public void Code_can_put_a_block_of_its_own_in_the_place_of_a_left_out_one()
    {
        var (id, context) = Mod("""{ "format": 1, "effects": { "bad": { "nope": 1 } } }""");

        var mine = In(context, () =>
        {
            var h = Blocks.Define("mine", new EffectBlock { Then = ["bad"] });
            return h.LeftOut == null ? h : Blocks.Define("mine", new EffectBlock { Heal = 1 });
        });
        var uses = In(context, () => Blocks.Define("uses", new EffectBlock { Then = ["mine"] }));

        Assert.Null(mine.LeftOut);
        Assert.Null(uses.LeftOut);
        Assert.Same(mine, Blocks.Find("mine", id));
        BlocksStartup.CompileLoaded();
        Assert.DoesNotContain("effect mine", Assert.Single(ErrorLines(id)));  // the broken block's line names what is still left out
    }

    [Fact]
    public async Task What_takes_a_handle_names_the_left_out_block_and_does_nothing()
    {
        var (id, context) = Mod(Animals);
        var fox = In(context, () => Blocks.Define("fox-in-code", new CreatureBlock { Body = "fox-body", Animation = "fox-moves" }));
        var spawn = await Assert.ThrowsAsync<ArgumentException>(() => ((CreatureHandle)fox).Spawn(default));
        Assert.Contains($"{id}:fox-in-code was left out", spawn.Message);
        Assert.Contains("is not cooked", spawn.Message);

        // hair with id 0 would be "none": the character keeps what it wears, and the log says once which look is missing
        var hair = LeftOutBlocks.StandIn(Blocks.AllMods.Single(m => m.Id == id), "mohawk", new HairBlock { Name = "M", Look = new WornLook() }, "needs \"base\"")!;
        Assert.False(Barber.Wear(new EntityId(7), hair));
        Assert.False(BodyParts.Wear(new EntityId(7), hair));
        Assert.Single(_log.Lines, l => l.Level == LogLevel.Warn && l.Text.Contains($"{id}:mohawk was left out", StringComparison.Ordinal));

        var routine = LeftOutBlocks.StandIn(Blocks.AllMods.Single(m => m.Id == id), "day", new RoutineBlock(), "needs \"base\"")!;
        Assert.Null(RoutineRegistry.Find(routine));
    }

    [Fact]
    public void What_is_wrong_in_the_codes_own_block_still_throws()
    {
        var (_, context) = Mod("""{ "format": 1, "effects": { "good": { "heal": 1 } } }""");

        Assert.Throws<BlockError>(() => In(context, () => Blocks.Define("own", new EffectBlock { Then = ["no-such-block"] })));
    }

    private const string Animals = """
        { "format": 1,
          "bodies": { "fox-body": { "model": "models/fox.gltf", "size": { "radius": 0.5, "height": 1 } } },
          "animations": { "fox-moves": { "clips": "models/fox.gltf", "idle": "Idle" } },
          "creatures": {
            "boar": { "body": "vukah" },
            "elk": { "body": "vukah" },
            "fox": { "body": "fox-body", "animation": "fox-moves" } } }
        """;

    [Fact]
    public void A_creature_that_is_not_cooked_costs_its_pet_and_no_other()
    {
        var (id, context) = Mod(Animals);
        PetBlock Pet(string creature) => new() { Creature = creature };

        var boar = In(context, () => Blocks.Define("boar-pet", Pet("boar")));
        var fox = In(context, () => Blocks.Define("fox-pet", Pet("fox")));
        var elk = In(context, () => Blocks.Define("elk-pet", Pet("elk")));

        Assert.Null(boar.LeftOut);
        Assert.Null(elk.LeftOut);
        Assert.Contains("needs \"fox\"", fox.LeftOut);
        Assert.True(fox.LeftOut!.Contains("is not cooked", StringComparison.Ordinal), fox.LeftOut);

        // a creature block written in code whose cooked files are not there is left out too, as the handle type it promises
        var own = In(context, () => Blocks.Define("fox-in-code", new CreatureBlock { Body = "fox-body", Animation = "fox-moves" }));
        Assert.Contains("is not cooked", own.LeftOut);
        Assert.IsType<CreatureHandle>(own);

        BlocksStartup.CompileLoaded();

        Assert.NotNull(Blocks.Find("boar", id));
        Assert.NotNull(Blocks.Find("elk", id));
        Assert.Null(Blocks.Find("fox", id));
        var line = Assert.Single(ErrorLines(id), l => l.Contains("blocks/a.json: block creature fox", StringComparison.Ordinal));
        // the code's own block is a cause of its own: an error line of its own
        Assert.Single(ErrorLines(id), l => l.Contains("block creature fox-in-code", StringComparison.Ordinal));
        Assert.Contains("is not cooked", line);
        Assert.Contains("left out with it: pet fox-pet", line);
    }

    [Fact]
    public void A_pet_keeps_working_without_a_creature_it_only_takes_over()
    {
        var (id, context) = Mod(Animals);

        var boar = In(context, () => Blocks.Define("boar-pet", new PetBlock { Creature = "boar", AlsoTakes = ["fox", "elk"] }));

        Assert.Null(boar.LeftOut);
        Assert.NotNull(Blocks.Find("boar-pet", id));
        var warning = Assert.Single(Blocks.AllMods.Single(m => m.Id == id).Warnings, w => w.Contains("alsoTakes[0]", StringComparison.Ordinal));
        Assert.Contains("fox", warning);
    }

    [Fact]
    public void What_the_players_cook_left_out_is_said_with_its_reason()
    {
        var (id, context) = Mod(Animals);
        var cooked = Path.Combine(_dirs[^1], "assets", "cooked");
        Directory.CreateDirectory(cooked);
        File.WriteAllText(Path.Combine(cooked, "left-out.json"), """{ "animation fox-moves": "clip vukah.Wlak: no animation Wlak" }""");

        var fox = In(context, () => Blocks.Define("fox-pet", new PetBlock { Creature = "fox" }));

        Assert.Contains("the cook on this computer left out animation fox-moves: clip vukah.Wlak: no animation Wlak", fox.LeftOut);
        Assert.DoesNotContain("when the mod builds", fox.LeftOut);  // the advice for an author is not the player's
        Assert.NotNull(id);
    }

    private sealed class ListedMods(params ModEntry[] entries) : IModsBackend
    {
        public IReadOnlyList<ModEntry> All => entries;
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => Array.Find(entries, e => e.Id == id);
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }
}
