// SPDX-License-Identifier: MIT
// The data pass of blocks/*.json (BlocksStartup.CompileLoaded) and progress.json's step "content": counting the blocks changes
// nothing of what is compiled, marked done or logged (a mod whose files are malformed costs only what it cost before), and the
// step ends, with "game" after it, also when a mod's files stop the pass.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace DataPassProgress;

public sealed unsafe class DataPassProgressTests : IDisposable
{
    private readonly List<string> _dirs = [];
    private readonly IModsBackend? _previous = ModsBackend.Current;
    private readonly bool _previousModsLoaded = Lifecycle.ModsLoaded;
    private static readonly List<(string Id, string Label, string Detail, ulong Done, ulong Total)> Calls = [];
    private StartProgress.Table* _table;
    private static readonly Func<ModEntry, ulong> Real = BlocksStartup.Counter;
    private static readonly Func<string, bool> RealFolders = Directory.Exists;  // ModFolders.DirectoryExists' default

    // An explicit static constructor (no beforefieldinit): the fields above are read before any test of this class runs.
    // Without it the runtime could first read RealFolders inside the hook below, after the test had put that hook in, so
    // RealFolders was the hook itself and it called itself until the stack overflowed (12-11: the Windows test host,
    // with its smaller stacks, stopped part way through Kiln.Blocks.Tests with 0xC00000FD).
    static DataPassProgressTests() { }

    private const string Keen = """{ "name": "Keen", "stat": "crit-chance", "stacks": false, "group": "edge", "tiers": [ { "min": 0.02, "max": 0.05 } ] }""";

    public void Dispose()
    {
        BlocksStartup.Counter = Real;
        ModFolders.DirectoryExists = RealFolders;
        BlocksStartup.ResetStartForTests();
        ModsBackend.Current = _previous;
        Lifecycle.ModsLoaded = _previousModsLoaded;
        StartProgress.Use(0);
        if (_table != null) NativeMemory.Free(_table);
        foreach (var d in _dirs)
            try { Directory.Delete(d, recursive: true); }
            catch (IOException) { }
    }

    // The core's rules (native/core/src/progress_file.h, Model): only the running step or the next one of the plan; ready once "game"
    // has begun and the side's mark has come (a mark that came first is remembered); nothing after ready.
    private static readonly string[] Plan = ["mods", "content", "game"];
    private static string _running = "mods";
    private static bool _marked, _ready;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnStep(StartProgress.Str id, StartProgress.Str label, StartProgress.Str detail, ulong done, ulong total)
    {
        if (_ready) return StartProgress.Unavailable;
        var s = Text(id);
        if (s != _running && Array.IndexOf(Plan, s) != Array.IndexOf(Plan, _running) + 1) return StartProgress.Refused;
        _running = s;
        Calls.Add((s, Text(label), Text(detail), done, total));
        if (_running == "game" && _marked) _ready = true;
        return StartProgress.Ok;
    }

    private static string Text(StartProgress.Str s) => s.Ptr == null ? "" : System.Text.Encoding.UTF8.GetString(s.Ptr, (int)s.Len);

    private void FakeCore(bool marked = false)
    {
        (_running, _marked, _ready) = ("mods", marked, false);
        BlocksStartup.ResetStartForTests();
        _table = (StartProgress.Table*)NativeMemory.AllocZeroed((nuint)sizeof(StartProgress.Table));
        _table->Size = (uint)sizeof(StartProgress.Table);
        _table->Version = 2;
        _table->Step = &OnStep;
        StartProgress.Use((nint)_table);
        Calls.Clear();
    }

    private ModEntry Mod(string id, params (string Name, string Json)[] files)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kiln-data-pass-{Guid.NewGuid():N}");
        _dirs.Add(dir);
        Directory.CreateDirectory(Path.Combine(dir, "blocks"));
        foreach (var (name, json) in files) File.WriteAllText(Path.Combine(dir, "blocks", name), json);
        return new ModEntry(id, id, "1", dir, ModSide.Server, ModState.Loaded, null, [], 0, new ModInfo(id, id, "1", dir));
    }

    private static void Pass()
    {
        try { BlocksStartup.CompileLoaded(); }
        catch (InvalidOperationException) { }  // a malformed mod stops the pass where it stands, as it always did
    }

    private static string Uid(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..20];

    [Fact]
    public void A_mod_with_a_blocks_file_of_the_wrong_shape_does_not_stop_the_mods_before_it()
    {
        var a = Uid("pass-a");
        var b = Uid("pass-b");
        ModsBackend.Current = new ListedMods(Mod(a, ("a.json", $$"""{ "format": 1, "affixes": { "keen": {{Keen}} } }""")), Mod(b, ("b.json", "[]")));
        Pass();
        Assert.NotNull(Blocks.Find("keen", a));
    }

    /// <summary>The live server's data-pack report (0.2.0-dev.31.10) has the same shape here: a mod unloaded and loaded again
    /// between two passes (no ModReloadedEvent) keeps its id, so the pass took it as done. Its new load's files compile, and
    /// what the last load compiled goes.</summary>
    [Fact]
    public void An_unload_and_a_load_between_two_passes_compile_the_new_files()
    {
        var id = Uid("again");
        var entry = Mod(id, ("a.json", $$"""{ "format": 1, "affixes": { "keen": {{Keen}} } }"""));
        var contexts = new List<ModContext>();
        ModEntry Loaded()
        {
            var info = new ModInfo(id, id, "1", entry.Directory);
            contexts.Add(HostAccess.CreateContext(info, (ulong)(700 + contexts.Count), "."));
            return new ModEntry(id, id, "1", entry.Directory, ModSide.Server, ModState.Loaded, null, [], 0, info);
        }
        var first = Loaded();
        ModsBackend.Current = new ListedMods(first);
        Pass();
        Assert.NotNull(Blocks.Find("keen", id));
        File.WriteAllText(Path.Combine(entry.Directory, "blocks", "a.json"), $$"""{ "format": 1, "affixes": { "edge": {{Keen.Replace("Keen", "Edge")}} } }""");
        BlocksStartup.FollowLoad(first);  // the same load: nothing again
        Pass();
        Assert.NotNull(Blocks.Find("keen", id));
        var second = Loaded();  // `unload`, then `load`, since the last pass
        ModsBackend.Current = new ListedMods(second);
        BlocksStartup.FollowLoad(second);
        Pass();
        Assert.NotNull(Blocks.Find("edge", id));
        Assert.Null(Blocks.Find("keen", id));
        foreach (var c in contexts) c.Retire();
    }

    /// <summary>HTR, 2026-12-10: "kiln blocks data took 366 ms in Pre". A loaded mod without a blocks/ folder is never done,
    /// so every data pass (every 10th step, in the server's Pre) asked the disk about it again. It is asked once per load.</summary>
    [Fact]
    public void A_mod_without_a_blocks_folder_is_looked_up_once_per_load_not_at_every_pass()
    {
        var id = Uid("plain");
        var dir = Path.Combine(Path.GetTempPath(), $"kiln-data-pass-{Guid.NewGuid():N}");
        _dirs.Add(dir);
        Directory.CreateDirectory(dir);
        var asked = 0;
        ModFolders.DirectoryExists = d =>
        {
            if (Path.GetFileName(d) == "blocks") asked++;
            return RealFolders(d);
        };
        var contexts = new List<ModContext>();
        ModEntry Loaded()
        {
            var info = new ModInfo(id, id, "1", dir);
            contexts.Add(HostAccess.CreateContext(info, (ulong)(900 + contexts.Count), "."));
            return new ModEntry(id, id, "1", dir, ModSide.Server, ModState.Loaded, null, [], 0, info);
        }
        var first = Loaded();
        ModsBackend.Current = new ListedMods(first);
        for (var i = 0; i < 600; i++)  // 6000 steps of a 60 Hz world: 100 s
        {
            Pass();
            Assert.False(BlocksStartup.PassDue);
        }
        Assert.Equal(1, asked);

        // a new load of the mod (unload and load, a reload) looks again, and finds the folder it brought
        Directory.CreateDirectory(Path.Combine(dir, "blocks"));
        File.WriteAllText(Path.Combine(dir, "blocks", "a.json"), $$"""{ "format": 1, "affixes": { "keen": {{Keen}} } }""");
        Pass();
        Assert.Null(Blocks.Find("keen", id));  // a folder added while the mod stays loaded counts from its next load (a reload)
        Assert.Equal(1, asked);
        var second = Loaded();
        ModsBackend.Current = new ListedMods(second);
        Pass();
        Assert.Equal(2, asked);
        Assert.NotNull(Blocks.Find("keen", id));
        for (var i = 0; i < 100; i++) Pass();
        Assert.Equal(2, asked);  // done: not asked again
        foreach (var c in contexts) c.Retire();
    }

    [Fact]
    public void Counting_survives_every_kind_of_bad_file_and_counts_only_blocks()
    {
        var good = Mod(Uid("count"), ("a.json", $$"""{ "format": 1, "comment": "x", "affixes": { "keen": {{Keen}}, "keen2": {{Keen}} } }"""),
            ("b.json", "[]"), ("c.json", "{ not json"), ("d.json", """{ "affixes": [] }"""), ("e.json", """{ "affixes": { "k": {}, "k": {} } }"""));
        Assert.Equal(4UL, BlockJson.CountEntries(good.Directory));  // a: 2, e: 2 (a duplicate key is read twice by the compile too)
        Assert.Equal(0UL, BlockJson.CountEntries(Path.Combine(good.Directory, "missing")));
    }

    [Fact]
    public void The_content_step_counts_up_to_its_total_then_game_begins()
    {
        FakeCore();
        var a = Uid("prog");
        ModsBackend.Current = new ListedMods(Mod(a, ("a.json", $$"""{ "format": 1, "affixes": { "keen": {{Keen}}, "edge": {{Keen.Replace("Keen", "Edge")}} } }""")));
        Pass();
        var content = Calls.Where(c => c.Id == "content").ToList();
        Assert.Equal([(0UL, 2UL), (1UL, 2UL), (2UL, 2UL)], content.Select(c => (c.Done, c.Total)));
        Assert.Equal("game", Calls[^1].Id);
    }

    [Fact]
    public void A_pass_a_malformed_mod_stops_still_ends_the_content_step()
    {
        FakeCore();
        ModsBackend.Current = new ListedMods(Mod(Uid("bad"), ("b.json", "[]")));
        Pass();
        Assert.Equal("game", Calls[^1].Id);
    }

    [Fact]
    public void A_section_the_compiler_does_not_know_is_not_counted()
    {
        var m = Mod(Uid("typo"), ("a.json", """{ "format": 1, "typo": { "x": {} }, "affixes": { "keen": {} } }"""));
        Assert.Equal(1UL, BlockJson.CountEntries(m.Directory));
    }

    [Fact]
    public void A_count_that_runs_out_of_memory_leaves_no_total_and_the_mods_still_compile()
    {
        FakeCore();
        BlocksStartup.Counter = _ => throw new OutOfMemoryException();
        var a = Uid("oom");
        ModsBackend.Current = new ListedMods(Mod(a, ("a.json", $$"""{ "format": 1, "affixes": { "keen": {{Keen}} } }""")));
        Pass();
        Assert.NotNull(Blocks.Find("keen", a));
        Assert.All(Calls.Where(c => c.Id == "content"), c => Assert.Equal(0UL, c.Total));  // no total
        Assert.Equal("game", _running);
    }

    [Fact]
    public void A_mod_whose_code_read_its_data_files_is_counted_from_them_not_read_again()
    {
        FakeCore();
        var a = Uid("cached");
        var entry = Mod(a, ("a.json", $$"""{ "format": 1, "affixes": { "keen": {{Keen}}, "edge": {{Keen.Replace("Keen", "Edge")}} } }"""));
        var blocks = Blocks.ModFor(a, () => 0);
        BlockJson.Read(blocks, entry.Directory);  // what a mod's OnLoad does when its code names a data block
        File.WriteAllText(Path.Combine(entry.Directory, "blocks", "a.json"), "{ \"format\": 1 }");  // the files no longer say so
        ModsBackend.Current = new ListedMods(entry);
        Pass();
        Assert.Equal(2UL, Calls.First(c => c.Id == "content").Total);  // from the cached entries
    }

    [Fact]
    public void Game_begins_only_after_every_mod_of_the_start_was_attempted_also_the_one_after_a_failing_mod()
    {
        FakeCore(marked: true);  // the menu (or ServerStarted) came first: ready at the moment "game" begins
        string a = Uid("abc-a"), b = Uid("abc-b"), c = Uid("abc-c");
        ModsBackend.Current = new ListedMods(Mod(a, ("a.json", $$"""{ "format": 1, "affixes": { "keen": {{Keen}} } }""")), Mod(b, ("b.json", "[]")),
            Mod(c, ("c.json", $$"""{ "format": 1, "affixes": { "keen": {{Keen}} } }""")));
        StartProgress.Step("content");  // Kiln.Host, after the mods loaded
        Pass();  // a compiles, b throws: c waits for the next pass, as it always did
        Assert.NotNull(Blocks.Find("keen", a));
        Assert.Null(Blocks.Find("keen", c));
        Assert.Equal("content", _running);
        Assert.False(_ready);
        Pass();  // the next service tick
        Assert.NotNull(Blocks.Find("keen", c));
        Assert.Equal("game", _running);
        Assert.True(_ready);
        Assert.Equal(2UL, Calls.Last(x => x.Id == "content").Done);  // a's and c's block, inside the recorded content
    }

    [Fact]
    public void A_compile_from_inside_a_mods_OnLoad_ends_no_step_before_the_later_mods_loaded()
    {
        FakeCore(marked: true);  // the menu is drawn already: "game" would say ready at once
        string a = Uid("onload-a"), b = Uid("onload-b"), c = Uid("onload-c");
        var modA = Mod(a, ("a.json", $$"""{ "format": 1, "affixes": { "keen": {{Keen}} } }"""));
        var modC = Mod(c, ("c.json", $$"""{ "format": 1, "affixes": { "edge": {{Keen.Replace("Keen", "Edge")}} } }"""));
        // a is loaded, b is in OnLoad and names a block (Blocks.Find), c has not loaded yet
        ModsBackend.Current = new ListedMods(modA);
        Lifecycle.ModsLoaded = false;
        BlocksStartup.CompileLoaded(except: b);
        Assert.Equal("mods", _running);
        Assert.False(_ready);
        Assert.NotNull(Blocks.Find("keen", a));

        ModsBackend.Current = new ListedMods(modA, modC);
        StartProgress.Step("content");  // Kiln.Host, after the mods loaded
        Lifecycle.ModsLoaded = true;
        Pass();
        Assert.NotNull(Blocks.Find("edge", c));
        Assert.Equal("game", _running);
        Assert.True(_ready);
    }

    [Fact]
    public void The_content_step_ends_though_a_compile_from_inside_OnLoad_left_the_pass_nothing_to_do()
    {
        FakeCore(marked: true);
        string a = Uid("early-a"), b = Uid("early-b");
        ModsBackend.Current = new ListedMods(Mod(a, ("a.json", $$"""{ "format": 1, "affixes": { "keen": {{Keen}} } }""")));
        Lifecycle.ModsLoaded = false;
        BlocksStartup.CompileLoaded(except: b);  // b has no blocks of its own: everything is compiled here
        Assert.Equal("mods", _running);

        StartProgress.Step("content");
        Lifecycle.ModsLoaded = true;
        Pass();
        Assert.Equal("game", _running);
        Assert.True(_ready);
    }

    [Fact]
    public void The_third_main_menu_tick_reaches_ready_when_the_menu_is_drawn()
    {
        const ulong menuStep = (1UL << 40) + 2;  // 8, 9 and 0 in step % 10: it must not wait for 3
        FakeCore(marked: true);  // main menu already drew (KILN_PROGRESS_MARK_MENU)
        var id = Uid("menu-ready");
        // Mod with only a native-only resourcePatches.json in blocks/ (0 Kiln.Blocks entries)
        ModsBackend.Current = new ListedMods(Mod(id, ("resourcePatches.json", """{ "format": 1, "resourcePatches": [] }""")));
        StartProgress.Step("content", "", $"the blocks of {id}");
        BlocksStartup.TickForTests(menuStep - 1);  // mods still load: not counted
        Lifecycle.ModsLoaded = true;

        BlocksStartup.TickForTests(menuStep);
        BlocksStartup.TickForTests(menuStep + 1);
        Assert.Equal("content", _running);  // a mod's first ticks may still define what its data names
        BlocksStartup.TickForTests(menuStep + 2);

        Assert.Equal("game", _running);
        Assert.True(_ready);
    }

    [Fact]
    public void A_servers_first_data_pass_leaves_two_ticks_for_what_a_mod_defines_in_its_first()
    {
        FakeCore(marked: true);
        var id = Uid("server-start");
        ModsBackend.Current = new ListedMods(Mod(id, ("a.json", $$"""{ "format": 1, "affixes": { "keen": {{Keen}} } }""")));
        StartProgress.Step("content", "", $"the blocks of {id}");
        Lifecycle.ModsLoaded = true;

        BlocksStartup.TickForTests(1);
        BlocksStartup.TickForTests(2);
        Assert.Equal("content", _running);
        BlocksStartup.TickForTests(3);

        Assert.Equal("game", _running);
        Assert.NotNull(Blocks.Find("keen", id));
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
