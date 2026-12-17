// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>P4 (htr-1217-qbe3): <see cref="GameDataMissing"/>'s 100-step tick used to call
/// <see cref="Content.GameDataDefinitions"/> (serializing and JSON-parsing every perk and buff clone) unconditionally
/// every ~1.7 s. Now it gates on content status, perk/buff counts, export revision and runtime dirty marks, skipping
/// re-parsing when nothing changed while still catching new clones, reloads and world switches.</summary>
public sealed unsafe class GameDataMissingTests : FakeTableTest
{
    private readonly string _root;
    private readonly ContentNative.Table* _content;
    private readonly GameDataNative.Table* _gd;
    private readonly SavesNative.Table* _saves;
    private readonly ContentSync.BalanceRevisionTable* _registry;

    private static string _definitions = "[]";
    private static int _definitionsCalls;
    private static int _definitionsRc = ContentNative.Ok;
    private static Action? _onDefinitions;
    private static byte _ready = 1;
    private static ulong _generation = 1;
    private static uint _packs = 1, _changed;
    private static uint _perkCount, _buffCount;
    private static ulong _exportRevision = 1;
    private static Guid _worldGuid = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static string _dataDir = "";
    private static string _saveDir = "";
    private static readonly List<string> AppliedPlaceholders = [];
    private static string _defineReply = "{}";

    public GameDataMissingTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "kiln-gd-missing-" + Guid.NewGuid().ToString("N"));
        _dataDir = Directory.CreateDirectory(Path.Combine(_root, "data")).FullName;
        _saveDir = Directory.CreateDirectory(Path.Combine(_root, "saves")).FullName;

        _definitions = "[]";
        _definitionsCalls = 0;
        _definitionsRc = ContentNative.Ok;
        _onDefinitions = null;
        _ready = 1;
        _generation = 1;
        _packs = 1;
        _changed = 0;
        _perkCount = 0;
        _buffCount = 0;
        _exportRevision = 1;
        _worldGuid = Guid.Parse("11111111-2222-4333-8444-555555555555");
        AppliedPlaceholders.Clear();
        _defineReply = "{}";

        _content = Alloc<ContentNative.Table>();
        _content->Header = new ServiceHeader { Size = (uint)sizeof(ContentNative.Table), Version = 4 };
        _content->GetStatus = &FakeContentStatus;
        _content->SubscribeReady = &FakeSubscribeReady;
        _content->LabelOwner = &FakeLabelOwner;
        _content->ApplyJson = &FakeApplyJson;

        _gd = Alloc<GameDataNative.Table>();
        _gd->Header = new ServiceHeader { Size = (uint)sizeof(GameDataNative.Table), Version = GameDataNative.Version };
        _gd->Count = &FakeSectionCount;
        _gd->Definitions = &FakeDefinitions;
        _gd->Define = &FakeDefine;

        _saves = Alloc<SavesNative.Table>();
        _saves->Header = new ServiceHeader { Size = (uint)sizeof(SavesNative.Table), Version = 1 };
        _saves->GetStatus = &FakeSavesStatus;
        _saves->NextEvent = &FakeSavesNextEvent;
        _saves->SetPump = &FakeSavesSetPump;
        _saves->Path = &FakeSavesPath;
        _saves->SetPumpInterval = &FakeSavesSetPumpInterval;

        _registry = Alloc<ContentSync.BalanceRevisionTable>();
        _registry->Size = ContentSync.BalanceRevisionTable.SizeV6;
        _registry->Version = ContentSync.BalanceRevisionTable.Version6;
        _registry->ExportRevision = &FakeExportRevision;

        Serve(ContentNative.Service, _content, typeof(Content), "_table");
        Serve(GameDataNative.Service, _gd, typeof(Content), "_gd");
        Swap(typeof(Content), "_gdTried", false);

        Swap(typeof(SavesNative), "_table", Box(_saves));
        Swap(typeof(SavesNative), "_looked", true);
        Swap(typeof(SavesRuntime), "_state", 0);
        SavesRuntime.Store.CloseWorld();

        Backend.Tables[ContentSync.BalanceRevisionTable.Name] = (nint)_registry;
        GameDataMissing.ResetForTests();
    }

    public override void Dispose()
    {
        _definitionsRc = ContentNative.Ok;
        _onDefinitions = null;
        GameDataMissing.ResetForTests();
        SavesRuntime.Store.CloseWorld();
        base.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeContentStatus(ContentNative.Status* s)
    {
        s->Size = (uint)sizeof(ContentNative.Status);
        s->Ready = _ready;
        s->Generation = _generation;
        s->Packs = _packs;
        s->Changed = _changed;
        return ContentNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSubscribeReady(ulong owner, delegate* unmanaged[Cdecl]<ulong, uint, void*, void> fn, void* user, ulong* handle)
    {
        if (handle != null) *handle = 1;
        return ContentNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeLabelOwner(ulong owner, NativeStr label) => ContentNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeApplyJson(ulong owner, NativeStr doc, NativeStr src, byte* report, nuint cap, nuint* len)
    {
        AppliedPlaceholders.Add(doc.ToString());
        return CopyJson("{\"applied\":1,\"errors\":[]}", report, cap, len);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeSectionCount(uint section) => section switch
    {
        (uint)GameDataSection.Perks => _perkCount,
        (uint)GameDataSection.Buffs => _buffCount,
        _ => 0u,
    };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefinitions(byte* buf, nuint cap, nuint* len)
    {
        _definitionsCalls++;
        _onDefinitions?.Invoke();
        if (_definitionsRc != ContentNative.Ok)
        {
            *len = 0;
            return _definitionsRc;
        }
        return CopyJson(_definitions, buf, cap, len);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefine(ulong owner, uint section, NativeStr json, byte* report, nuint cap, nuint* len) =>
        CopyJson(_defineReply, report, cap, len);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong FakeExportRevision() => _exportRevision;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSavesStatus(SavesNative.Status* s)
    {
        *s = new SavesNative.Status
        {
            Size = (uint)sizeof(SavesNative.Status),
            Features = SavesNative.CanLoad | SavesNative.CanWrite,
            State = 2,
            HasGuid = 1,
        };
        _worldGuid.TryWriteBytes(new Span<byte>(s->Guid, 16));
        return SavesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSavesNextEvent(ulong after, SavesNative.Event* ev) => SavesNative.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSavesSetPump(ulong owner, delegate* unmanaged[Cdecl]<uint, void*, void> fn, void* user, ulong* last)
    {
        if (last != null) *last = 0;
        return SavesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSavesPath(int kind, byte* buf, nuint cap, nuint* len)
    {
        var path = kind switch
        {
            SavesNative.PathSaveDir => _saveDir,
            SavesNative.PathData => _dataDir,
            _ => null,
        };
        if (path is null) return SavesNative.NotFound;
        var bytes = Encoding.UTF8.GetBytes(path);
        *len = (nuint)bytes.Length;
        if (buf == null || cap < (nuint)bytes.Length) return SavesNative.BufferTooSmall;
        bytes.CopyTo(new Span<byte>(buf, bytes.Length));
        return SavesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSavesSetPumpInterval(uint steps) => SavesNative.Ok;

    private static int CopyJson(string json, byte* buf, nuint cap, nuint* len)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        *len = (nuint)bytes.Length;
        if (cap <= *len) return ContentNative.BufferTooSmall;
        bytes.CopyTo(new Span<byte>(buf, (int)cap));
        buf[bytes.Length] = 0;
        return ContentNative.Ok;
    }

    private static string DefJson(string section, Guid guid, uint id, string name, string mod = "testmod") =>
        $$$"""{"section":"{{{section}}}","guid":"{{{guid:D}}}","id":"0x{{{id:x8}}}","name":"{{{name}}}","base":"Base_Entry","state":"registered","owner":"mod:{{{mod}}}","mod":"{{{mod}}}","placeholder":false,"definition":{"displayName":"{{{name}}}"}}""";

    [Fact]
    public void Unchanged_gamedata_does_not_reparse_clones_on_the_100_step_tick()
    {
        var perk = Guid.Parse("aaaaaaaa-1111-4111-8111-111111111111");
        _definitions = "[" + DefJson("perks", perk, 1, "perk_one") + "]";
        _perkCount = 1;

        GameDataMissing.OnReady(reload: false);
        var afterReady = _definitionsCalls;
        Assert.True(afterReady > 0);

        for (ulong step = 7; step <= 6007; step += 100)
            GameDataMissing.Tick(step);

        Assert.Equal(afterReady, _definitionsCalls);
    }

    [Fact]
    public void Clone_counter_or_runtime_define_changes_trigger_reparse_once_and_record_new_clones()
    {
        var perk = Guid.Parse("aaaaaaaa-2222-4222-8222-222222222222");
        var buff = Guid.Parse("bbbbbbbb-2222-4222-8222-222222222222");
        var perk2 = Guid.Parse("cccccccc-2222-4222-8222-222222222222");
        _definitions = "[" + DefJson("perks", perk, 1, "perk_one") + "]";
        _perkCount = 1;

        GameDataMissing.OnReady(reload: false);
        var baseline = _definitionsCalls;

        // Unchanged tick skips completely.
        GameDataMissing.Tick(107);
        Assert.Equal(baseline, _definitionsCalls);

        // New buff clone appears (buff count + export revision move): reparses once and records it.
        _definitions = "[" + DefJson("perks", perk, 1, "perk_one") + "," + DefJson("buffs", buff, 2, "buff_one") + "]";
        _buffCount = 1;
        _exportRevision++;
        GameDataMissing.Tick(207);
        Assert.Equal(baseline + 1, _definitionsCalls);
        Assert.Contains(Backend.Lines, l => l.Contains("1 new perk / buff clone(s) recorded (2 in all)", StringComparison.Ordinal));

        // Subsequent unchanged ticks skip again.
        GameDataMissing.Tick(307);
        GameDataMissing.Tick(407);
        Assert.Equal(baseline + 1, _definitionsCalls);

        // Runtime Content.Perks.Define marks GameDataMissing dirty even if native counters did not move.
        _definitions = "[" + DefJson("perks", perk, 1, "perk_one") + "," + DefJson("buffs", buff, 2, "buff_one") + "," + DefJson("perks", perk2, 3, "perk_two") + "]";
        _defineReply = "{\"ok\":true,\"state\":\"registered\",\"entry\":" + DefJson("perks", perk2, 3, "perk_two") + "}";
        Content.Perks.Define(new JsonObject { ["guid"] = perk2.ToString("D"), ["name"] = "perk_two", ["base"] = "Base_Entry" });

        GameDataMissing.Tick(507);
        Assert.Equal(baseline + 2, _definitionsCalls);
        Assert.Contains(Backend.Lines, l => l.Contains("1 new perk / buff clone(s) recorded (3 in all)", StringComparison.Ordinal));

        // Steady ticks skip again after the dirty update.
        GameDataMissing.Tick(607);
        Assert.Equal(baseline + 2, _definitionsCalls);
    }

    [Fact]
    public void Without_export_revision_gates_on_status_and_runs_slow_safety_pass()
    {
        Backend.Tables.Remove(ContentSync.BalanceRevisionTable.Name);
        GameDataMissing.ResetForTests();

        var perk = Guid.Parse("aaaaaaaa-3333-4333-8333-333333333333");
        _definitions = "[" + DefJson("perks", perk, 1, "perk_one") + "]";
        _perkCount = 1;

        GameDataMissing.OnReady(reload: false);
        var baseline = _definitionsCalls;

        // Steps 7..2907 skip while Status + Counts are unchanged.
        for (ulong step = 7; step < GameDataMissing.SafetyPassEverySteps; step += 100)
            GameDataMissing.Tick(step);
        Assert.Equal(baseline, _definitionsCalls);

        // Conservative safety pass at 3007 runs once when export_revision is unavailable.
        GameDataMissing.Tick(GameDataMissing.SafetyPassEverySteps + 7);
        Assert.Equal(baseline + 1, _definitionsCalls);

        // ContentNative.Status generation bump triggers immediate re-parse on the next 100-step tick.
        _generation++;
        GameDataMissing.Tick(GameDataMissing.SafetyPassEverySteps + 107);
        Assert.Equal(baseline + 2, _definitionsCalls);

        // Unchanged again: skips.
        GameDataMissing.Tick(GameDataMissing.SafetyPassEverySteps + 207);
        Assert.Equal(baseline + 2, _definitionsCalls);
    }

    [Fact]
    public void World_switch_and_reload_reparse_and_place_missing_placeholders()
    {
        var perkA = Guid.Parse("aaaaaaaa-4444-4444-8444-444444444444");
        var perkB = Guid.Parse("bbbbbbbb-4444-4444-8444-444444444444");
        _definitions = "[" + DefJson("perks", perkA, 1, "perk_a") + "]";
        _perkCount = 1;

        GameDataMissing.OnReady(reload: false);
        var afterA = _definitionsCalls;
        GameDataMissing.Tick(107);
        Assert.Equal(afterA, _definitionsCalls);

        // Reload on same world refreshes definitions and resumes skipping when unchanged.
        GameDataMissing.OnReady(reload: true);
        var afterReload = _definitionsCalls;
        Assert.True(afterReload > afterA);
        GameDataMissing.Tick(207);
        Assert.Equal(afterReload, _definitionsCalls);

        // Switch to world B: Tick notices Saves.WorldId != _world even with unchanged probe counters.
        SavesRuntime.Store.CloseWorld();
        _worldGuid = Guid.Parse("22222222-2222-4333-8444-555555555555");
        _definitions = "[" + DefJson("perks", perkB, 2, "perk_b") + "]";
        GameDataMissing.Tick(307);
        var afterB = _definitionsCalls;
        Assert.True(afterB > afterReload);
        GameDataMissing.Tick(407);
        Assert.Equal(afterB, _definitionsCalls);

        // Reload world B after perk_b's mod was removed: placeholder is placed and recorded.
        _definitions = "[]";
        _perkCount = 0;
        AppliedPlaceholders.Clear();
        GameDataMissing.OnReady(reload: false);
        Assert.Single(AppliedPlaceholders);
        Assert.Contains("perk_b", AppliedPlaceholders[0], StringComparison.Ordinal);
        Assert.Contains("perks testmod:perk_b (0x00000002)", GameDataMissing.Placed);

        // Steady ticks after placeholder placement skip re-parsing.
        var afterMissing = _definitionsCalls;
        GameDataMissing.Tick(507);
        GameDataMissing.Tick(607);
        Assert.Equal(afterMissing, _definitionsCalls);
    }

    [Fact]
    public void Transient_definitions_error_does_not_poison_probe_or_place_bogus_placeholders()
    {
        var perkA = Guid.Parse("aaaaaaaa-5555-4555-8555-555555555555");
        var perkB = Guid.Parse("bbbbbbbb-5555-4555-8555-555555555555");
        _definitions = "[" + DefJson("perks", perkA, 1, "perk_a") + "]";
        _perkCount = 1;

        GameDataMissing.OnReady(reload: false);
        var baseline = _definitionsCalls;

        // New clone arrives and dirty is marked, but Definitions() transiently fails.
        _definitions = "[" + DefJson("perks", perkA, 1, "perk_a") + "," + DefJson("perks", perkB, 2, "perk_b") + "]";
        _perkCount = 2;
        _exportRevision++;
        GameDataMissing.MarkDirty();
        _definitionsRc = ContentNative.Unavailable;

        GameDataMissing.Tick(107);
        Assert.Equal(baseline + 1, _definitionsCalls);
        Assert.DoesNotContain(Backend.Lines, l => l.Contains("(2 in all)", StringComparison.Ordinal));

        // Once Definitions() recovers, the next 100-step tick retries (probe was NOT poisoned) and records perk_b.
        _definitionsRc = ContentNative.Ok;
        GameDataMissing.Tick(207);
        Assert.Equal(baseline + 2, _definitionsCalls);
        Assert.Contains(Backend.Lines, l => l.Contains("1 new perk / buff clone(s) recorded (2 in all)", StringComparison.Ordinal));

        // Steady ticks skip again after recovery.
        GameDataMissing.Tick(307);
        Assert.Equal(baseline + 2, _definitionsCalls);

        // A transient Definitions() failure in OnReady must NOT place bogus placeholders for live clones.
        AppliedPlaceholders.Clear();
        _definitionsRc = ContentNative.Unavailable;
        GameDataMissing.OnReady(reload: false);
        Assert.Empty(AppliedPlaceholders);
        _definitionsRc = ContentNative.Ok;
        GameDataMissing.Tick(407);
        Assert.Equal(baseline + 4, _definitionsCalls);
        GameDataMissing.Tick(507);
        Assert.Equal(baseline + 4, _definitionsCalls);
    }

    [Fact]
    public void Ready_false_to_true_transition_and_mid_scan_dirty_mark_trigger_rescan()
    {
        var perk = Guid.Parse("aaaaaaaa-6666-4666-8666-666666666666");
        _definitions = "[" + DefJson("perks", perk, 1, "perk_one") + "]";
        _perkCount = 1;

        GameDataMissing.OnReady(reload: false);
        var baseline = _definitionsCalls;

        // Ready drops to 0 then returns to 1 without OnReady or counter bumps: must rescan once.
        _ready = 0;
        GameDataMissing.Tick(107);
        Assert.Equal(baseline, _definitionsCalls);
        _ready = 1;
        GameDataMissing.Tick(207);
        Assert.Equal(baseline + 1, _definitionsCalls);
        GameDataMissing.Tick(307);
        Assert.Equal(baseline + 1, _definitionsCalls);

        // Concurrent MarkDirty() arriving mid-scan must not be lost.
        var marked = false;
        _onDefinitions = () =>
        {
            if (marked) return;
            marked = true;
            GameDataMissing.MarkDirty();
        };
        GameDataMissing.MarkDirty();
        GameDataMissing.Tick(407);
        Assert.Equal(baseline + 2, _definitionsCalls);
        _onDefinitions = null;
        GameDataMissing.Tick(507);
        Assert.Equal(baseline + 3, _definitionsCalls);
        GameDataMissing.Tick(607);
        Assert.Equal(baseline + 3, _definitionsCalls);
    }

    [Fact]
    public void Redefined_or_swapped_clone_with_unchanged_count_is_recorded()
    {
        var perkA = Guid.Parse("aaaaaaaa-7777-4777-8777-777777777777");
        var perkB = Guid.Parse("bbbbbbbb-7777-4777-8777-777777777777");
        _definitions = "[" + DefJson("perks", perkA, 1, "perk_a") + "]";
        _perkCount = 1;

        GameDataMissing.OnReady(reload: false);
        var baseline = _definitionsCalls;

        // 1-for-1 swap: perk_a gone, perk_b registered -> recordable count is still 1, but signature changes.
        _definitions = "[" + DefJson("perks", perkB, 2, "perk_b") + "]";
        _exportRevision++;
        GameDataMissing.Tick(107);
        Assert.Equal(baseline + 1, _definitionsCalls);
        Assert.Contains(Backend.Lines, l => l.Contains("1 new perk / buff clone(s) recorded (2 in all)", StringComparison.Ordinal));

        // In-place redefine: same GUID and count, changed displayName in definition JSON -> signature changes and updates record.
        _definitions = "[" + DefJson("perks", perkB, 2, "perk_b").Replace("\"displayName\":\"perk_b\"", "\"displayName\":\"Perk B Renamed\"", StringComparison.Ordinal) + "]";
        _exportRevision++;
        GameDataMissing.Tick(207);
        Assert.Equal(baseline + 2, _definitionsCalls);

        // Reload with no clones defined: both perk_a and updated perk_b get placeholders with latest metadata.
        _definitions = "[]";
        _perkCount = 0;
        AppliedPlaceholders.Clear();
        GameDataMissing.OnReady(reload: false);
        Assert.Single(AppliedPlaceholders);
        Assert.Contains("perk_a", AppliedPlaceholders[0], StringComparison.Ordinal);
        Assert.Contains("perk_b", AppliedPlaceholders[0], StringComparison.Ordinal);
        Assert.Contains("Perk B Renamed", AppliedPlaceholders[0], StringComparison.Ordinal);
    }

    [Fact]
    public void World_switch_with_identical_clones_recovers_after_post_placement_definitions_failure()
    {
        var perk = Guid.Parse("aaaaaaaa-9999-4999-8999-999999999999");
        _definitions = "[" + DefJson("perks", perk, 1, "perk_same") + "]";
        _perkCount = 1;

        // World A loads and records perk_same (_lastCount = 1, _lastSignature = sig(perk_same)).
        GameDataMissing.OnReady(reload: false);
        Assert.Contains(Backend.Lines, l => l.Contains($"world {_worldGuid:D}: 1 new perk / buff clone(s) recorded (1 in all)", StringComparison.Ordinal));

        // Switch to fresh World B with the exact same clone set; fail the post-placement Definitions() call in OnReady.
        SavesRuntime.Store.CloseWorld();
        var worldB = Guid.Parse("33333333-2222-4333-8444-555555555555");
        _worldGuid = worldB;
        var callsDuringSwitch = 0;
        _onDefinitions = () =>
        {
            if (++callsDuringSwitch == 2) _definitionsRc = ContentNative.Unavailable;
        };
        GameDataMissing.Tick(107);
        _onDefinitions = null;
        _definitionsRc = ContentNative.Ok;
        Assert.DoesNotContain(Backend.Lines, l => l.Contains($"world {worldB:D}: 1 new perk / buff clone(s) recorded", StringComparison.Ordinal));

        // Next tick must NOT skip Update() due to World A's stale _lastCount/_lastSignature: World B records perk_same.
        GameDataMissing.Tick(207);
        Assert.Contains(Backend.Lines, l => l.Contains($"world {worldB:D}: 1 new perk / buff clone(s) recorded (1 in all)", StringComparison.Ordinal));

        // Reload World B without the mod: perk_same is kept as a placeholder.
        _definitions = "[]";
        _perkCount = 0;
        AppliedPlaceholders.Clear();
        GameDataMissing.OnReady(reload: false);
        Assert.Single(AppliedPlaceholders);
        Assert.Contains("perk_same", AppliedPlaceholders[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Skipped_100_step_tick_allocates_zero_bytes_in_steady_state()
    {
        var perk = Guid.Parse("aaaaaaaa-8888-4888-8888-888888888888");
        _definitions = "[" + DefJson("perks", perk, 1, "perk_one") + "]";
        _perkCount = 1;
        // Bind Store.WorldId as a real loaded world does so Saves.WorldId returns the cached string.
        SavesRuntime.Store.OnWorldLoaded(_worldGuid.ToString("D"), 1, 0, false);

        GameDataMissing.OnReady(reload: false);
        GameDataMissing.Tick(107); // warm up probe & registry cache
        var calls = _definitionsCalls;

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (ulong step = 207; step <= 5107; step += 100)
            GameDataMissing.Tick(step);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(calls, _definitionsCalls);
        Assert.Equal(0, allocated);
    }
}
