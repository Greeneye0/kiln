// SPDX-License-Identifier: MIT
// Mod-declared registries on the managed side (RegistryDeclared.cs, RegistryDeclaredSchema.cs; lane G13): Registry.Declare and
// the binder's entries go to kiln.registry.declared under the calling mod's owner, a declared registry is reached through
// RegistryStage.Entries("<mod>:<name>") with the same typed checks as the game's registries and the same IR, and the resolved
// values read back as a snapshot.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Kiln;
using Kiln.Registry;
using DataRegistry = Kiln.Registry.Registries;
using Xunit;
namespace Kiln.RegistryTests;

// One collection with RegistryContextTests: both put their own backend in the process-wide Backend.Current for a test.
// Run beside each other, one found the other's there (the 33.25 full check: a set off the tick thread did not throw)
[Collection("registry views")]
public sealed class RegistryDeclaredTests : IDisposable
{
    private const string List = """
        {"declared": [{"registry": "busy-hands:workshops", "declaredBy": "busy-hands", "source": "registries/workshops.json", "backend": "kiln",
          "schema": {"registrySchema": 1, "registry": "busy-hands:workshops", "declaredBy": "busy-hands", "version": "0.1.0", "doc": "x", "applies": "now",
            "fields": {"speed": {"type": "float", "min": 0.1, "max": 100, "ops": "number"},
                       "kind": {"type": "enum", "values": ["saw", "forge"], "ops": "set"},
                       "cost": {"type": "struct", "fields": {"fuel": {"type": "float", "min": 0, "max": 1000, "ops": "number"}}},
                       "inputs": {"type": "list", "ops": "list", "of": {"type": "struct", "fields": {"count": {"type": "int", "min": 1, "max": 99, "ops": "number"}}}},
                       "id": {"type": "int", "min": 0, "max": 9, "readOnly": true}}}}]}
        """;

    private sealed class Fake : DeclaredNative.IBackend
    {
        public readonly List<(string What, ulong Owner, string Text)> Calls = [];
        public string Values = """{"registry": "busy-hands:workshops", "generation": 4, "staged": true, "entries": {"busy-hands:sawmill": {"speed": 4.0, "kind": "saw", "cost.fuel": 2.0}}}""";
        public (int Rc, string Text) Declare(ulong owner, string schema) { Calls.Add(("declare", owner, schema)); return (schema.Contains("bad") ? 1 : 0, schema.Contains("bad") ? """{"ok": false, "errors": ["busy-hands:x: fields must be a non-empty object"]}""" : """{"ok": true, "errors": []}"""); }
        public (int Rc, string Text) Entries(ulong owner, string registry, string entries) { Calls.Add(("entries", owner, registry + " " + entries)); return (0, """{"ok": true}"""); }
        public (int Rc, string Text) Resolved(string registry) => registry == "busy-hands:workshops" ? (0, Values) : (2, "");
        public (int Rc, ulong Handle, string Text) Change(ulong owner, string ir) { Calls.Add(("change", owner, ir)); return (0, 9, """{"accepted": 1, "refused": [{"n": 1, "reason": "too fast"}], "handle": 9}"""); }
        public int Revert(ulong owner, ulong handle) { Calls.Add(("revert", owner, handle.ToString())); return 0; }
        public bool SubscribeAll(Action<string, string> fn) => true;
        public (int Rc, string Text) List() => (0, RegistryDeclaredTests.List);
    }

    private readonly Fake _fake = new();
    public RegistryDeclaredTests()
    {
        DeclaredNative.TestBackend = _fake;
        DeclaredSchemas.TestList = List;
        DeclaredSchemas.Reset();
    }
    public void Dispose()
    {
        DeclaredNative.TestBackend = null;
        DeclaredSchemas.TestList = null;
        DeclaredSchemas.Reset();
    }

    private static void As(ModContext mod, Action f)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { f(); } finally { ModContext.CurrentMod = previous; }
    }

    private static ModContext Mod() => HostAccess.CreateContext(new ModInfo("faster-saws", "Faster Saws", "1", "."), 77, ".");

    private sealed class Server : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread { get; set; } = true;
        public bool OnServerWorldThread { get; set; } = true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    [Fact]
    public void ANamedEditIsAvailableToAnOrdinaryExperimentalRegistryMod()
    {
        var method = typeof(DataRegistry).GetMethod(nameof(DataRegistry.SetDeclaredNumber))!;
        var marker = Assert.Single(method.GetCustomAttributes(typeof(System.Diagnostics.CodeAnalysis.ExperimentalAttribute), false));
        Assert.Equal("KILNX031", ((System.Diagnostics.CodeAnalysis.ExperimentalAttribute)marker).DiagnosticId);
    }

    [Fact]
    public void NamedSetPinsOneContributorAndRequiresAnIndependentAuthorityAction()
    {
        var previous = Backend.Current;
        var mod = Mod();
        var server = new Server();
        var priorReadOnly = LibraryExecution.ReadOnly;
        Backend.Current = server;
        try
        {
            As(mod, () =>
            {
                var field = new DeclaredNumberField("busy-hands:workshops", "busy-hands:sawmill", "slots", "0.1.0",
                    1, 9, 3, false, RegistryApplies.WorldLoad);
                DeclaredChange Set() => DataRegistry.SetDeclaredNumber("extra", field, 4);
                LibraryExecution.ReadOnly = true;
                Assert.Throws<InvalidOperationException>(Set);
                LibraryExecution.ReadOnly = false;
                using (new LibraryExecution.Observation()) Assert.Throws<InvalidOperationException>(Set);
                server.IsTickThread = false;
                Assert.Throws<InvalidOperationException>(Set);
                server.IsTickThread = true;
                server.OnServerWorldThread = false;
                Assert.Throws<InvalidOperationException>(Set);
                server.OnServerWorldThread = true;
                Assert.Throws<ArgumentException>(() => DataRegistry.SetDeclaredNumber("bad:key", field, 4));
                Assert.Throws<ArgumentOutOfRangeException>(() => DataRegistry.SetDeclaredNumber("extra", field, 0));
                Assert.Empty(_fake.Calls);
                Assert.Equal(9ul, Set().Handle);
                var actual = Assert.Single(_fake.Calls);
                Assert.Equal(("change", 77ul), (actual.What, actual.Owner));
                var document = JsonNode.Parse(actual.Text)!;
                Assert.Null(document["ir"]);
                Assert.Equal("extra", document["key"]!.GetValue<string>());
                Assert.Equal("faster-saws", document["batch"]!["mod"]!.GetValue<string>());
                Assert.Equal(4, document["batch"]!["edits"]![0]!["op"]!.GetValue<int>());
                var pin = document["requires"]!;
                Assert.Equal("worldLoad", pin["applies"]!.GetValue<string>());
                Assert.Equal("set", pin["ops"]!.GetValue<string>());
                Assert.Equal("0.1.0", pin["version"]!.GetValue<string>());
                Assert.Equal(3, pin["default"]!.GetValue<int>());
            });
        }
        finally { LibraryExecution.ReadOnly = priorReadOnly; Backend.Current = previous; mod.Retire(); }
    }

    [Fact]
    public void DeclareGoesUnderTheCallingModsOwnerAndNamesEveryRefusal()
    {
        var mod = HostAccess.CreateContext(new ModInfo("busy-hands", "Busy Hands", "1", "."), 41, ".");
        As(mod, () =>
        {
            var ok = DataRegistry.Declare("""{"registry": "busy-hands:workshops"}""");
            Assert.True(ok.Ok);
            var bad = DataRegistry.Declare("""{"registry": "busy-hands:x", "bad": 1}""");
            Assert.False(bad.Ok);
            Assert.Contains("fields must be a non-empty object", bad.Errors.Single());
            Assert.True(DataRegistry.SetDeclaredEntries("busy-hands:workshops", new JsonObject { ["busy-hands:sawmill"] = new JsonObject { ["speed"] = 2 } }).Ok);
        });
        Assert.All(_fake.Calls, c => Assert.Equal(41ul, c.Owner));
        Assert.Equal("busy-hands:workshops {\"busy-hands:sawmill\":{\"speed\":2}}", _fake.Calls.Last().Text);
    }

    [Fact]
    public void ADeclaredRegistryIsASchemaRegistryWithTypedChecks()
    {
        Assert.True(RegistrySchema.Knows("busy-hands:workshops"));
        Assert.False(RegistrySchema.Knows("busy-hands:nothing"));
        var speed = RegistrySchema.Find("busy-hands:workshops.speed");
        Assert.NotNull(speed);
        Assert.Equal(("busy-hands:workshops", "speed", RegistryFieldType.Float, RegistryOps.Number, RegistryApplies.Now),
            (speed!.Registry, speed.Path, speed.Type, speed.Ops, speed.Applies));
        Assert.True(speed.Id < 0);  // a process-local id: declared fields have no permanent ones
        Assert.Equal(RegistryFieldType.Float, RegistrySchema.Find("busy-hands:workshops.cost.fuel")!.Type);
        Assert.Equal(RegistryFieldType.Int, RegistrySchema.Find("busy-hands:workshops.inputs[2].count")!.Type);
        Assert.True(RegistrySchema.Find("busy-hands:workshops.id")!.ReadOnly);
        // a mod id with a dot: the registry is everything before the first dot after the colon
        Assert.Equal("items", RegistrySchema.Find("items.maxStack")!.Registry);
    }

    [Fact]
    public void AnotherModEditsADeclaredRegistryThroughTheStageWithTheSameIr()
    {
        var context = new RegistryContext(Mod(), RegistryEntryPoint.GameStart, RegistryPhase.Alter, null, "declared",
            (_, _, field) => field switch { "speed" => "1.5", "kind" => "\"saw\"", "cost.fuel" => "2.0", "id" => "7", _ => "null" }, (_, _) => ["busy-hands:sawmill"]);
        using var scope = context.Enter();
        var view = DataRegistry.For(context);
        view.Alter(stage =>
        {
            var saw = stage.Entries("busy-hands:workshops")["busy-hands:sawmill"];
            Assert.Equal(1.5, saw.Get<double>("speed"));
            saw.Set("speed", 3.0);
            saw.Set("kind", "forge");
            saw.Set("cost.fuel", 5);
            Assert.Throws<ArgumentException>(() => saw.Set("kind", "loom"));
            Assert.Throws<ArgumentException>(() => saw.Set("id", 3L));
            Assert.Throws<ArgumentException>(() => saw.Set("colour", 1));
        });
        Assert.Throws<ArgumentException>(() => view.Entries("busy-hands:nothing"));
        var edits = JsonNode.Parse(context.CaptureIr()!)!["edits"]!.AsArray();
        Assert.Equal(3, edits.Count);
        Assert.Equal(("busy-hands:workshops", "busy-hands:sawmill", "speed", 3.0),
            (edits[0]!["registry"]!.GetValue<string>(), edits[0]!["select"]!.GetValue<string>(), edits[0]!["field"]!.GetValue<string>(), edits[0]!["op"]!.GetValue<double>()));
        Assert.Equal("cost.fuel", edits[2]!["field"]!.GetValue<string>());
        context.Close();
    }

    [Fact]
    public void ResolvedValuesAndLiveChangesReadBack()
    {
        var values = DataRegistry.Declared("busy-hands:workshops")!;
        Assert.Equal(4ul, values.Generation);
        Assert.Equal(["busy-hands:sawmill"], values.Ids);
        Assert.Equal(4.0, values.Get<double>("busy-hands:sawmill", "speed"));
        Assert.Equal("saw", values.Get<string>("busy-hands:sawmill", "kind"));
        Assert.Equal(7, values.Get("busy-hands:sawmill", "slots", 7));
        Assert.Throws<KeyNotFoundException>(() => values.Value("busy-hands:nope", "speed"));
        Assert.Null(DataRegistry.Declared("busy-hands:nothing"));
        As(Mod(), () =>
        {
            var change = DataRegistry.ChangeDeclared([new JsonObject { ["registry"] = "busy-hands:workshops", ["select"] = new JsonObject { ["id"] = "*" }, ["field"] = "speed", ["op"] = new JsonObject { ["mul"] = 2 } }]);
            Assert.Equal((9ul, 1), (change.Handle, change.Accepted));
            Assert.Equal(["too fast"], change.Refused);
            Assert.True(DataRegistry.RevertDeclared(change.Handle));
        });
        var ir = JsonNode.Parse(_fake.Calls.Single(c => c.What == "change").Text)!;
        Assert.Equal(("faster-saws", "alter"), (ir["mod"]!.GetValue<string>(), ir["stage"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData(9007199254740993L)]
    [InlineData(long.MaxValue)]
    public void ResolvedInt64ValuesReadBackExactly(long value)
    {
        const string id = "busy-hands:sawmill";
        _fake.Values = FormattableString.Invariant($$"""
            {
              "registry": "busy-hands:workshops",
              "entries": { "{{id}}": { "count": {{value}} } }
            }
            """);
        Assert.Equal(value, DataRegistry.Declared("busy-hands:workshops")!.Get<long>(id, "count"));
    }

    // review-gate-g13 R11: a live change runs once though its report is longer than the managed buffer. A changing member's
    // report is never BUFFER_TOO_SMALL (kiln_registry_declared.h): the buffer loop called change again, so the change was made
    // twice (a second layer, a relative op applied twice, the first handle lost to RevertDeclared).
    private static int s_nativeChanges;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int FakeNativeChange(ulong owner, NativeStr ir, ulong* handle, byte* buf, nuint cap, nuint* len)
    {
        s_nativeChanges++;
        var rows = string.Join(",", Enumerable.Range(0, 2000).Select(i => $"{{\"n\":{i},\"reason\":\"busy-hands:workshops.speed: 500 is above the maximum 100\"}}"));
        var bytes = Encoding.UTF8.GetBytes("{\"accepted\":3,\"handle\":5,\"refused\":[" + rows + "]}");
        if (handle != null) *handle = 5;
        if (len != null) *len = (nuint)bytes.Length;
        if (buf != null && cap > 0)
        {
            var n = Math.Min(bytes.Length, (int)cap - 1);
            Marshal.Copy(bytes, 0, (nint)buf, n);
            buf[n] = 0;
        }
        return 0;
    }

    [Fact]
    public unsafe void ALiveChangeWithALongReportIsMadeOnce()
    {
        var table = (DeclaredNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(DeclaredNative.Table));
        try
        {
            table->Header.Size = (uint)sizeof(DeclaredNative.Table);
            table->Header.Version = 1;
            table->Change = &FakeNativeChange;
            DeclaredNative.TestBackend = new DeclaredNative.NativeBackend(table);
            s_nativeChanges = 0;
            DeclaredChange? change = null;
            As(Mod(), () => change = DataRegistry.ChangeDeclared([new JsonObject { ["registry"] = "busy-hands:workshops", ["select"] = new JsonObject { ["id"] = "*" }, ["field"] = "speed", ["op"] = new JsonObject { ["add"] = 1 } }]));
            Assert.Equal(1, s_nativeChanges);
            Assert.Equal((5ul, 3), (change!.Handle, change.Accepted));
            Assert.NotEmpty(change.Refused);
        }
        finally
        {
            DeclaredNative.TestBackend = _fake;
            NativeMemory.Free(table);
        }
    }

    // 1.0: a late call (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it; a
    // boot-time author's code after its OnBoot) declares, sets, watches, changes and reverts nothing and reaches no back-end,
    // and throws nothing: Declare and SetDeclaredEntries answer not Ok, ChangeDeclared and SetDeclaredNumber a change with
    // handle 0, RevertDeclared false, WatchDeclared a watch that never calls ("the mod has unloaded"). The retired instance's
    // own call (Kiln running the mod's code as it unloads) keeps its 33.23 answer: RegistryContextException, the mod retired
    // (DECISIONS 1.0, 12-21 1:53 PM).
    private static int Watchers() => ((System.Collections.ICollection)typeof(DataRegistry).Assembly.GetType("Kiln.Registry.DeclaredWatchers")!
        .GetField("Handlers", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!).Count;

    private static readonly DeclaredNumberField Slots = new("busy-hands:workshops", "busy-hands:sawmill", "slots", "0.1.0", 1, 9, 3, false, RegistryApplies.WorldLoad);
    private static readonly JsonObject Doubled = new() { ["registry"] = "busy-hands:workshops", ["select"] = new JsonObject { ["id"] = "*" }, ["field"] = "speed", ["op"] = new JsonObject { ["mul"] = 2 } };

    private static IEnumerable<(string Name, Func<string> Call)> DeclaredCalls(Action<DeclaredRegistryValues> watched) =>
    [
        ("declare", () => DataRegistry.Declare("""{"registrySchema": 1, "registry": "faster-saws:x"}""").ToString()),
        ("entries", () => DataRegistry.SetDeclaredEntries("busy-hands:workshops", new JsonObject()).ToString()),
        ("watch", () => { DataRegistry.WatchDeclared("busy-hands:workshops", watched).Dispose(); return "watched"; }),
        ("change", () => { var c = DataRegistry.ChangeDeclared([Doubled.DeepClone()]); return $"{c.Handle} {c.Accepted} {string.Join(";", c.Refused)}"; }),
        ("number", () => { var c = DataRegistry.SetDeclaredNumber("extra", Slots, 4); return $"{c.Handle} {c.Accepted} {string.Join(";", c.Refused)}"; }),
        ("revert", () => DataRegistry.RevertDeclared(9).ToString()),
    ];

    private static readonly Dictionary<string, string> LateAnswers = new()
    {
        ["declare"] = "the mod has unloaded", ["entries"] = "the mod has unloaded", ["watch"] = "watched",
        ["change"] = "0 0 the mod has unloaded", ["number"] = "0 0 the mod has unloaded", ["revert"] = "False",
    };

    [Fact]
    public void ALateCallDeclaresWatchesChangesAndRevertsNothing()
    {
        var old = Mod();
        var seen = 0;
        var watchers = Watchers();
        const string Retired = "RegistryContextException: the mod retired";
        // T and Tw (the retired instance on the tick and on a worker), W and Wt (no mod on a worker and on the tick, its flow)
        foreach (var (name, call) in DeclaredCalls(_ => Interlocked.Increment(ref seen)))
            Assert.Equal([Retired, Retired, LateAnswers[name], LateAnswers[name]],
                LateShapes.Retired(old, call, () => (_fake.Calls.Count, Watchers(), Volatile.Read(ref seen))));
        Assert.Empty(_fake.Calls);
        Assert.Equal(watchers, Watchers());
        Assert.Equal(0, seen);
    }

    [Fact]
    public void ABootAuthorsCallAfterItsOnBootDeclaresWatchesChangesAndRevertsNothing()
    {
        var previous = Backend.Current;
        Backend.Current = new Server();
        var boot = Mod();
        boot.EndBoot();
        var seen = 0;
        var watchers = Watchers();
        try
        {
            As(boot, () =>
            {
                foreach (var (name, call) in DeclaredCalls(_ => seen++)) Assert.Equal(LateAnswers[name], call());
            });
            // the same on a worker (Bw)
            foreach (var (name, call) in DeclaredCalls(_ => Interlocked.Increment(ref seen))) Assert.Equal(LateAnswers[name], LateShapes.OnWorker(boot, call));
            Assert.Empty(_fake.Calls);
            Assert.Equal(watchers, Watchers());
            Assert.Equal(0, seen);
            Assert.Equal(0, boot.RetiringHandlers);
        }
        finally { Backend.Current = previous; }
    }

    // a live mod's watch: called with the current values, stopped by Dispose and by its unload (TryRegister's cleanup)
    [Fact]
    public void ALiveWatchIsRemovedByItsModsUnload()
    {
        var mod = Mod();
        var watchers = Watchers();
        IDisposable? watch = null;
        As(mod, () => watch = DataRegistry.WatchDeclared("busy-hands:workshops", _ => { }));
        Assert.Equal(watchers + 1, Watchers());
        Assert.Equal(1, mod.RetiringHandlers);
        As(mod, () => DataRegistry.WatchDeclared("busy-hands:workshops", _ => { }).Dispose());
        Assert.Equal(watchers + 1, Watchers());
        mod.Retire();
        Assert.Equal(watchers, Watchers());
        watch!.Dispose();
        Assert.Equal(watchers, Watchers());
    }
}
