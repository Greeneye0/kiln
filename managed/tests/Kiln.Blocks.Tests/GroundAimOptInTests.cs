// SPDX-License-Identifier: MIT
// The same assembly and automatic JSON run on .37 and .38. Only .38 has the optional method.
using Kiln;
using Kiln.BlockTests;
using Xunit;

namespace GroundAimRegistration;

public sealed class GroundAimOptInTests : IDisposable
{
    private const string Zone = """
        { "type": "zone", "at": "aim", "ahead": 4, "aimRange": 40, "radius": 3,
          "seconds": 5, "effects": [ { "heal": 1 } ] }
        """;
    private static string Spell(string delivery = Zone) => $$"""{"name":"Moonbeam","cast":{},"delivery":{{delivery}}}""";
    private static string Data => $$"""
        { "format":1, "spells": { "moonbeam": {{Spell()}}, "other": {{Spell()}} },
          "abilities": { "balm": { "name":"Balm", "delivery": {{Zone}} } } }
        """;

    private readonly IModsBackend? _priorMods = ModsBackend.Current;
    private readonly IKilnBackend _priorBackend = Backend.Current;
    private readonly TestBackend _backend = new();
    private readonly Lowered.ILoweredSink? _priorSink = Lowered._sinkOverride;
    private readonly List<ModEntry> _mods = [];
    private readonly List<ModContext> _contexts = [];

    public GroundAimOptInTests()
    {
        ModsBackend.Current = new ListedMods(_mods);
        Backend.Current = _backend;
        Lowered._sinkOverride = new NullSink();
    }

    public void Dispose()
    {
        HostAccess.Current = null;
        foreach (var mod in _contexts)
        {
            mod.Retire();
            if (Blocks.AllMods.FirstOrDefault(m => m.Id == mod.Info.Id) is { } ledger) BlockJson.Unloaded(ledger);
            Directory.Delete(mod.Info.Directory, true);
        }
        Lowered._sinkOverride = _priorSink;
        Backend.Current = _priorBackend;
        ModsBackend.Current = _priorMods;
        BlocksStartup.ResetStartForTests();
    }

    private ModContext Load(string? json = null, string? id = null)
    {
        id ??= $"test-{Guid.NewGuid():N}"[..17];
        var dir = Path.Combine(Path.GetTempPath(), $"kiln-ground-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(dir, "blocks"));
        File.WriteAllText(Path.Combine(dir, "blocks", "zones.json"), json ?? Data);
        var info = new ModInfo(id, id, "1", dir);
        var context = HostAccess.CreateContext(info, (ulong)(6300 + _contexts.Count), ".");
        _contexts.Add(context);
        _mods.RemoveAll(m => m.Id == id);
        _mods.Add(new ModEntry(id, id, "1", dir, ModSide.Server, ModState.Loaded, null, [], 0, info));
        HostAccess.Current = context;
        return context;
    }

    private static ModEntry Pending(ModContext owner) => new(owner.Info.Id, "Pending", "1", owner.Info.Directory,
        ModSide.Server, ModState.Pending, null, [], -1, new ModInfo(owner.Info.Id, "Pending", "1", owner.Info.Directory));

    private sealed class CompatibleMod : Mod
    {
        public override void OnLoad()
        {
            Assert.True(typeof(Blocks).GetMethod("UseGroundAim", [typeof(string)])?.Invoke(null, ["moonbeam"]) is true);
        }
    }

    private static ZoneBlock Delivery(BlockHandle? handle) =>
        Assert.IsType<ZoneBlock>(Assert.IsType<SpellHandle>(handle).Block.Delivery);

    [Fact]
    public void Reflected_OnLoad_selects_one_pending_spell_before_Find_and_the_data_pass()
    {
        var owner = Load();
        // The host publishes a Pending snapshot *before* invoking OnLoad. Its metadata is a separate object.
        var published = _mods[0];
        _mods[0] = Pending(owner);
        var instance = new CompatibleMod();
        HostAccess.Bind(instance, owner);
        instance.OnLoad();
        Assert.True(Blocks.UseGroundAim("moonbeam")); // same registration again
        Assert.Empty(Blocks.Report()[owner.Info.Id].Blocks);
        var first = Blocks.Find("moonbeam");
        Assert.True(Delivery(first).GroundAim);
        Assert.Equal(4, Delivery(first).Ahead);
        Assert.False(Blocks.UseGroundAim("moonbeam")); // too late, even for the same request
        Assert.False(Delivery(Blocks.Find("other")).GroundAim);
        Assert.False(Blocks.UseGroundAim("other"));
        _mods[0] = published;
        HostAccess.Current = null;
        BlocksStartup.CompileLoaded();
        Assert.Same(first, Blocks.Find("moonbeam", owner.Info.Id));
        Assert.Empty(Blocks.Report()[owner.Info.Id].Errors);
    }

    [Fact]
    public void A_later_mod_can_trigger_the_data_pass_but_cannot_change_the_selection()
    {
        var first = Load().Info.Id;
        Assert.True(Blocks.UseGroundAim("moonbeam"));
        Assert.True(Blocks.UseGroundAim("balm"));
        Load();
        Assert.False(Blocks.UseGroundAim($"{first}:other"));
        Assert.True(Delivery(Blocks.Find("moonbeam", first)).GroundAim);
        var ability = Assert.IsType<BlockHandle<AbilityBlock>>(Blocks.Find("balm", first));
        Assert.True(Assert.IsType<ZoneBlock>(ability.Block.Delivery).GroundAim);
        Assert.False(Delivery(Blocks.Find("other", first)).GroundAim);
        Assert.False(Delivery(Blocks.Find("moonbeam")).GroundAim);
        Assert.Empty(Blocks.Report()[first].Errors);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reload_without_another_opt_in_keeps_neither_pending_nor_cached_overrides(bool finishPass)
    {
        var old = Load();
        Assert.True(Blocks.UseGroundAim("moonbeam"));
        Assert.True(Blocks.UseGroundAim("other"));
        var selected = Blocks.Find("moonbeam");
        Assert.True(Delivery(selected).GroundAim);
        HostAccess.Current = null;
        if (finishPass) BlocksStartup.CompileLoaded();
        old.Retire();

        var next = Load(id: old.Info.Id);
        _mods[0] = Pending(next);
        var fresh = Blocks.Find("moonbeam");
        Assert.NotSame(selected, fresh);
        Assert.False(Delivery(fresh).GroundAim);
        Assert.False(Delivery(Blocks.Find("other")).GroundAim);
    }

    [Fact]
    public void A_late_call_preserves_a_service_owner_and_a_new_load_can_opt_in_before_publication()
    {
        var old = Load();
        HostAccess.Current = null;
        var mod = Blocks.ModFor(old.Info.Id, () => 9000);
        BlocksStartup.CompileLoaded();
        var cached = Blocks.Find("moonbeam", old.Info.Id);
        Assert.False(Delivery(cached).GroundAim);
        HostAccess.Current = old;
        Assert.False(Blocks.UseGroundAim("moonbeam"));
        Assert.Same(cached, Blocks.Find("moonbeam"));
        Assert.Equal(9000ul, mod.Owner);
        Assert.False(mod.OwnedByMod);
        old.Retire();
        var next = Load(id: old.Info.Id);
        _mods[0] = Pending(next);
        Assert.True(Blocks.UseGroundAim("moonbeam"));
        Assert.True(Delivery(Blocks.Find("moonbeam")).GroundAim);
        Assert.Equal(next.Owner, mod.Owner);
    }

    [Fact]
    public void Only_unique_local_stationary_aim_deliveries_qualify_and_bad_data_still_reports()
    {
        var owner = Load($$"""
            { "spells": {
                "here": {{Spell(Zone.Replace("\"aim\"", "\"here\""))}},
                "follow": {{Spell(Zone.Replace("\"ahead\": 4", "\"followsCaster\": true"))}},
                "moving": {{Spell(Zone.Replace("\"ahead\": 4", "\"moves\": {}"))}},
                "self": {"name":"Self","cast":{},"delivery":{"type":"self","effects":[] } },
                "bad": {{Spell(Zone.Replace("\"ahead\": 4", "\"groundAim\": \"yes\""))}},
                "duplicate": {{Spell()}},
                "off": {{Spell(Zone.Replace("\"ahead\": 4", "\"groundAim\": false"))}},
                "on": {{Spell(Zone.Replace("\"ahead\": 4", "\"groundAim\": true"))}}
              },
              "effects": { "duplicate": {"heal":1}, "good": {"heal":1} }
            }
            """);
        foreach (var name in new[] { "", "off ", "OFF", "missing", "here", "follow", "moving", "self", "duplicate", "good", "bad" })
            Assert.False(Blocks.UseGroundAim(name), name);
        Assert.True(Blocks.UseGroundAim("off"));
        Assert.True(Blocks.UseGroundAim("on"));
        HostAccess.Current = null;
        BlocksStartup.BeforeReady();
        Assert.True(Delivery(Blocks.Find("off", owner.Info.Id)).GroundAim);
        Assert.True(Delivery(Blocks.Find("on", owner.Info.Id)).GroundAim);
        Assert.NotNull(Blocks.Find("good", owner.Info.Id));
        Assert.Contains(Blocks.Report()[owner.Info.Id].Errors, e => e.Contains("spells.bad") && e.Contains("groundAim"));
    }

    [Fact]
    public void An_older_context_cannot_select_for_a_replacement_with_the_same_id()
    {
        var earlier = Load();
        var current = Load(id: earlier.Info.Id);
        HostAccess.Current = earlier;
        Assert.False(Blocks.UseGroundAim("moonbeam"));
        HostAccess.Current = current;
        Assert.False(Delivery(Blocks.Find("moonbeam")).GroundAim);
    }

    [Fact]
    public void Registration_skips_an_unrelated_bad_file_and_reports_the_file()
    {
        var owner = Load();
        File.WriteAllText(Path.Combine(owner.Info.Directory, "blocks", "a-bad.json"), "[]");
        Assert.False(Blocks.UseGroundAim("missing"));
        Assert.True(Blocks.UseGroundAim("moonbeam"));
        Assert.True(Delivery(Blocks.Find("moonbeam")).GroundAim);
        Assert.Contains(Blocks.Report()[owner.Info.Id].Errors, message => message.Contains("a-bad.json"));
    }

    [Fact]
    public void Registration_reads_the_pending_source_even_when_an_old_record_lists_the_same_id_first()
    {
        var old = Load(Data.Replace("\"radius\": 3", "\"radius\": 9"));
        var id = old.Info.Id;
        old.Retire();
        var current = Load(id: id);
        _mods[0] = Pending(current);
        _mods.Insert(0, new ModEntry(id, id, "1", old.Info.Directory, ModSide.Server, ModState.Failed, null, [], -1, old.Info));
        Assert.True(Blocks.UseGroundAim("moonbeam"));
        Assert.Equal(3, Delivery(Blocks.Find("moonbeam")).Radius);
    }

    [Fact]
    public void Registration_does_not_take_a_service_ledger_with_active_definitions_before_the_data_pass()
    {
        var owner = Load();
        var ledger = Blocks.ModFor(owner.Info.Id, () => 9000);
        var existing = Compiler.Define(ledger, "active", new EffectBlock { Heal = 1 });
        Assert.False(Blocks.UseGroundAim("active"));
        Assert.Equal(9000ul, ledger.Owner);
        Assert.False(ledger.OwnedByMod);
        Assert.Same(existing, Blocks.Find("active"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Registration_does_not_leave_cached_handles_after_a_failed_or_successful_probe(bool accepted)
    {
        var old = Load();
        Assert.Equal(accepted, Blocks.UseGroundAim(accepted ? "moonbeam" : "missing"));
        var cached = Blocks.Find("other");
        Assert.NotNull(cached);
        old.Retire();
        var current = Load(id: old.Info.Id);
        _mods[0] = Pending(current);
        var fresh = Blocks.Find("other");
        Assert.NotNull(fresh);
        Assert.NotSame(cached, fresh);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Registration_survives_a_dependent_compiling_the_new_load_before_the_reload_event(bool renew)
    {
        var old = Load();
        var id = old.Info.Id;
        Assert.True(Blocks.UseGroundAim("moonbeam"));
        HostAccess.Current = null;
        BlocksStartup.CompileLoaded();
        old.Retire();

        Load(id: id);
        if (renew) Assert.True(Blocks.UseGroundAim("moonbeam"));
        else Assert.NotNull(Blocks.Find("other"));
        var dependent = Load();
        var fresh = Blocks.Find("moonbeam", id);
        Assert.Equal(renew, Delivery(fresh).GroundAim);
        HostAccess.Current = null;
        BlocksStartup.Reloaded(new ModReloadedEvent(id, "1", true, [dependent.Info.Id]));
        Assert.Same(fresh, Blocks.Find("moonbeam", id));
    }

    [Fact]
    public void Registration_keeps_a_rolled_back_plans_nested_values_separate_from_the_real_handle()
    {
        var owner = Load();
        Assert.True(Blocks.UseGroundAim("moonbeam"));
        var ledger = Blocks.AllMods.Single(m => m.Id == owner.Info.Id);
        using (var tx = KindTransaction.Begin(ledger))
        {
            var staged = Delivery(ledger.Pending["moonbeam"]());
            Assert.True(staged.GroundAim);
            var effects = Assert.IsAssignableFrom<IList<EffectRef>>(staged.Effects);
            effects[0] = new EffectBlock { Heal = 99 };
        }
        Assert.Empty(ledger.Handles);
        var real = Delivery(Blocks.Find("moonbeam"));
        Assert.True(real.GroundAim);
        Assert.Equal(1, real.Effects[0].Inline!.Heal);
    }

    [Fact]
    public void Registration_guard_keeps_the_selected_handle_when_an_inactive_source_shares_the_id()
    {
        var owner = Load();
        var id = owner.Info.Id;
        _mods.Add(new ModEntry(id, id, "0", "retired", ModSide.Server, ModState.Failed, null, [], -1, null));
        Assert.True(Blocks.UseGroundAim("moonbeam"));
        var first = Blocks.Find("moonbeam");
        Assert.True(Delivery(first).GroundAim);
        HostAccess.Current = null;
        BlocksStartup.FollowMods();
        BlocksStartup.CompileLoaded();
        Assert.Same(first, Blocks.Find("moonbeam", id));
    }

    [Fact]
    public void Registration_guard_refuses_a_program_wrap_on_the_tick_thread()
    {
        var owner = Load();
        SliceGuard.Depth++;
        try { Assert.Throws<InvalidOperationException>(() => Blocks.UseGroundAim("moonbeam")); }
        finally { SliceGuard.Depth--; }
        Assert.DoesNotContain(owner.Info.Id, Blocks.Report().Keys);
    }

    [Fact]
    public void Committed_boot_definitions_and_staging_cannot_be_rewritten()
    {
        var owner = Load();
        var id = owner.Info.Id;
        try
        {
            BootGeneration.Record(1, [new BootModReport(id, 1, BootModState.Committed, ["spell/moonbeam"], [])],
                new Dictionary<string, IReadOnlyList<BootStaged>> { [id] = [new BootStaged("spells", "moonbeam", Spell())] });
            Assert.False(Blocks.UseGroundAim("moonbeam"));
            Assert.DoesNotContain(id, Blocks.Report().Keys);
            var target = Blocks.ModFor(id, () => owner.Owner);
            using var tx = KindTransaction.Begin(target);
            Assert.Throws<InvalidOperationException>(() => Blocks.UseGroundAim("other"));
            Assert.Null(target.Data);
        }
        finally { BootGeneration.Record(0, [], new Dictionary<string, IReadOnlyList<BootStaged>>()); }
    }

    [Fact]
    public void Missing_or_unloading_context_and_wrong_thread_cannot_register()
    {
        Assert.Throws<ArgumentNullException>(() => Blocks.UseGroundAim(null!));
        Assert.Throws<InvalidOperationException>(() => Blocks.UseGroundAim("moonbeam"));
        var owner = Load();
        _backend.IsTickThread = false;
        Assert.Throws<InvalidOperationException>(() => Blocks.UseGroundAim("moonbeam"));
        _backend.IsTickThread = true;
        owner.BeginUnload();
        Assert.Throws<InvalidOperationException>(() => Blocks.UseGroundAim("moonbeam"));
        Assert.DoesNotContain(owner.Info.Id, Blocks.Report().Keys);
    }

    private sealed class TestBackend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread { get; set; } = true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private sealed class ListedMods(List<ModEntry> entries) : IModsBackend
    {
        public IReadOnlyList<ModEntry> All => entries;
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => entries.Find(e => e.Id == id);
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }
}
