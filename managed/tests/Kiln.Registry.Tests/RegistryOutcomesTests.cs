// SPDX-License-Identifier: MIT
// EMBER Q3 (dev.32 jace-b1): a mod reads, from C#, who won each registry field it edited: Registries.Outcomes() over kiln.registry's
// report (registry.json's body, report_json): per field the calling mod's writers name, the winning mod (null: none of the mods'
// values stands), whether it is this mod, this mod's own value, the value applied, and the entry's name; this mod's refused
// edits with their reason. Rows of other mods only are left out; the raw tier is reported as it is.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Kiln;
using Kiln.Registry;
using Xunit;

namespace Kiln.RegistryTests;

/// <summary>Code loaded again in a test load context, standing in for a mod that reads its outcomes (review of jace-b1).</summary>
internal static class OutcomesMod
{
    /// <summary>The calling mod's outcomes through a backend, read on a thread pool thread (no mod context there).</summary>
    public static int CountOffThread(IKilnBackend backend) => Task.Run(() => Registries.OutcomesThrough(backend).Count).GetAwaiter().GetResult();

    /// <summary>Only the call: what an optimized build turns into a jump when the member does not keep its caller.</summary>
    public static IReadOnlyList<RegistryFieldOutcome> Tail(IKilnBackend backend) => Registries.OutcomesThrough(backend);
}

[Collection("registry views")]
public sealed unsafe class RegistryOutcomesTests : IDisposable
{
    private sealed class FakeBackend(nint table) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => name == "kiln.registry" ? table : 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private static string _report = "";
    private static int _rc;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReportJson(byte* buf, nuint cap, nuint* len)
    {
        if (_rc != 0) return _rc;
        var bytes = Encoding.UTF8.GetBytes(_report);
        *len = (nuint)bytes.Length;
        if ((nuint)bytes.Length + 1 > cap) return 5;  // KILN_ERR_BUFFER_TOO_SMALL
        bytes.CopyTo(new Span<byte>(buf, (int)cap));
        buf[bytes.Length] = 0;
        return 0;
    }

    private readonly nint _table;
    private readonly IKilnBackend _backend;

    public RegistryOutcomesTests()
    {
        DisplayNames.ResetForTests();
        DisplayNames.EnglishOverride = _ => null;
        DisplayNames.EntryProvidersEnabled = false;
        _table = (nint)NativeMemory.AllocZeroed(96);
        var t = (RegistryReportNames.Table*)_table;
        t->Header = new ServiceHeader { Size = 96, Version = 1 };
        t->ReportJson = (nint)(delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int>)&ReportJson;
        _backend = new FakeBackend(_table);  // passed in, never set as the process-wide backend (other test classes run beside this one)
        _rc = 0;
    }

    public void Dispose()
    {
        NativeMemory.Free((void*)_table);
        DisplayNames.ResetForTests();
    }

    private static void As(string mod, Action f)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = HostAccess.CreateContext(new ModInfo(mod, mod, "1", "."), 91, ".");
        try { f(); } finally { ModContext.CurrentMod = previous; }
    }

    // a report: EMBER's stack size lost to a later mod; its rarity won; its level cap refused (unproven); another mod's field alone
    private const string Report = """
    {"generation": 3, "fields": [
      {"registry": "items", "id": "game:material_t1_wood_logs", "field": "maxStack", "applies": "worldLoad",
       "base": {"origin": "archive", "value": 50},
       "writers": [{"kind": "registry", "mod": "ember", "stage": "alter", "n": 0, "op": 500, "value": 500},
                   {"kind": "registry", "mod": "bigger-stacks", "stage": "alter", "n": 3, "op": {"mul": 4}, "value": 2000}],
       "result": 2000, "winner": "bigger-stacks"},
      {"registry": "items", "id": "game:sword_t1", "field": "rarity", "applies": "now", "base": {"origin": "archive", "value": "common"},
       "writers": [{"kind": "registry", "mod": "other", "stage": "alter", "n": 1, "op": "rare", "value": "rare"},
                   {"kind": "registry", "mod": "ember", "stage": "final", "n": 2, "op": "epic", "value": "epic"}],
       "result": "epic", "winner": "ember"},
      {"registry": "balance", "id": "game:balance", "field": "skillPointsPerLevel", "applies": "restart", "base": {"origin": "archive", "value": 2},
       "writers": [{"kind": "oldPatch", "mod": "ember", "who": "ember/more-points", "value": 3},
                   {"kind": "registry", "mod": "points", "stage": "alter", "n": 0, "op": 5, "value": 5}],
       "result": 5, "winner": "points"},
      {"registry": "items", "id": "game:axe_t1", "field": "speed", "applies": "now", "base": {"origin": "archive", "value": 1.0},
       "writers": [{"kind": "registry", "mod": "other", "stage": "alter", "n": 0, "op": 2.0, "value": 2.0}], "result": 2.0, "winner": "other"}
    ],
    "refused": [{"mod": "ember", "source": "content/levels.json", "stage": "alter", "n": 4, "registry": "balance", "id": "game:balance",
                 "field": "levelCap", "reason": "Unproven: balance.levelCap is not proven for this game build"},
                {"mod": "other", "source": "x", "stage": "alter", "n": 0, "reason": "not mine"}]}
    """;

    [Fact]
    public void OutcomesNameWhoWonEachFieldOfTheCallingModsEdits()
    {
        _report = Report;
        As("ember", () =>
        {
            var all = Registries.OutcomesThrough(_backend);
            Assert.Equal(4, all.Count);  // three fields it wrote, one refused edit; the axe's speed is another mod's alone
            var stack = all.Single(o => o.Field == "maxStack");
            Assert.Equal(("items", "game:material_t1_wood_logs", "bigger-stacks", false), (stack.Registry, stack.Id?.Value, stack.Winner, stack.Won));
            Assert.Equal(500, stack.Mine!.GetValue<int>());
            Assert.Equal(2000, stack.Applied!.GetValue<int>());
            Assert.Equal(RegistryApplies.WorldLoad, stack.Applies);
            Assert.False(string.IsNullOrEmpty(stack.DisplayName));
            Assert.NotEqual("game:material_t1_wood_logs", stack.DisplayName);  // a name players read, never the id
            var rarity = all.Single(o => o.Field == "rarity");
            Assert.True(rarity.Won);
            Assert.Equal(("ember", "epic", "epic"), (rarity.Winner, rarity.Mine!.GetValue<string>(), rarity.Applied!.GetValue<string>()));
            var points = all.Single(o => o.Field == "skillPointsPerLevel");
            Assert.Equal(("points", false, 3, 5), (points.Winner, points.Won, points.Mine!.GetValue<int>(), points.Applied!.GetValue<int>()));
            Assert.Equal(RegistryApplies.Restart, points.Applies);
            var refused = all.Single(o => o.Refused is not null);
            Assert.Equal(("balance", "game:balance", "levelCap"), (refused.Registry, refused.Id?.Value, refused.Field));
            Assert.StartsWith("Unproven: ", refused.Refused);
            Assert.Null(refused.Applied);
            Assert.False(refused.Won);
        });
        As("nobody", () => Assert.Empty(Registries.OutcomesThrough(_backend)));
    }

    [Fact]
    public void OutcomesAreEmptyWithoutAReportAndOutsideAMod()
    {
        _report = Report;
        _rc = 3;  // KILN_ERR_UNAVAILABLE: before the stage
        As("ember", () => Assert.Empty(Registries.OutcomesThrough(_backend)));
        _rc = 0;
        _report = "not json";
        As("ember", () => Assert.Empty(Registries.OutcomesThrough(_backend)));
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try { Assert.Throws<InvalidOperationException>(() => Registries.OutcomesThrough(_backend)); }
        finally { ModContext.CurrentMod = previous; }
    }

    // review of jace-b1: Outcomes() is [AnyThread] (report_json is), but the mod context it read the calling mod from is the tick
    // thread's alone, so a mod's worker thread got InvalidOperationException. Off the tick thread the calling code's own load
    // context names the mod, as ModContext.OwnerOf does for work handed over from a background thread.
    [Fact]
    public void OutcomesOffTheTickThreadNameTheCallingModByItsCode()
    {
        _report = Report;
        var alc = new System.Runtime.Loader.AssemblyLoadContext("outcomes-mod", isCollectible: true);
        var code = alc.LoadFromAssemblyPath(typeof(OutcomesMod).Assembly.Location);
        ModContext.Remember(code, HostAccess.CreateContext(new ModInfo("ember", "ember", "1", "."), 93, "."));
        var count = (int)code.GetType(typeof(OutcomesMod).FullName!)!.GetMethod(nameof(OutcomesMod.CountOffThread))!.Invoke(null, [_backend])!;
        Assert.Equal(4, count);  // ember's three fields and its refused edit, as on the tick thread
        Assert.Throws<InvalidOperationException>(() => OutcomesMod.CountOffThread(_backend));  // code of no mod: still refused
    }

    // 0.2.0-dev.33.4: a mod method that is only the call is what an optimized build turns into a jump, with no frame of its own. Since
    // 1.0 the member keeps that frame; under it is still the mod whose entry started the worker (ModAttribution).
    [Fact]
    public void OutcomesFromAWorkerStartedInAModsEntryNameItWhateverTheJitDidToItsFrame()
    {
        _report = Report;
        var alc = new System.Runtime.Loader.AssemblyLoadContext("outcomes-tail", isCollectible: true);
        var mod = HostAccess.CreateContext(new ModInfo("ember", "ember", "1", "."), 94, ".");
        var code = alc.LoadFromAssemblyPath(typeof(OutcomesMod).Assembly.Location);
        ModContext.Remember(code, mod);
        var tail = code.GetType(typeof(OutcomesMod).FullName!)!.GetMethod(nameof(OutcomesMod.Tail))!;
        var previous = HostAccess.Current;
        Task<int> work;
        HostAccess.Current = mod;  // the host enters the mod's OnLoad, which starts its worker
        try { work = Task.Run(() => ((System.Collections.IEnumerable)tail.Invoke(null, [_backend])!).Cast<object>().Count()); }
        finally { HostAccess.Current = previous; }
#pragma warning disable xUnit1031  // this class is unsafe: no await here
        Assert.Equal(4, work.GetAwaiter().GetResult());  // ember's three fields and its refused edit, as on the tick thread
#pragma warning restore xUnit1031
    }

    [Fact]
    public void ALargeReportIsReadWhole()
    {
        var rows = string.Join(",", Enumerable.Range(0, 3000).Select(i =>
            $$"""{"registry": "items", "id": "game:item_{{i:x8}}", "field": "maxStack", "applies": "worldLoad", "writers": [{"kind": "registry", "mod": "ember", "value": {{i}}}], "result": {{i}}, "winner": "ember"}"""));
        _report = "{\"fields\": [" + rows + "], \"refused\": []}";
        As("ember", () =>
        {
            var all = Registries.OutcomesThrough(_backend);
            Assert.Equal(3000, all.Count);
            Assert.True(all.All(o => o.Won));
        });
    }

    [Fact]
    public void OutcomesCarrySaveNotesForMappedAndRawFieldsAndNullWithoutSaves()
    {
        // Older native side: report has no "saves" member at all -> SaveNote is null everywhere.
        _report = Report;
        As("ember", () =>
        {
            var older = Registries.OutcomesThrough(_backend);
            Assert.Equal(4, older.Count);
            Assert.All(older, o => Assert.Null(o.SaveNote));
        });

        // Report with "saves" notes on both a mapped field and an unmapped start-time raw path.
        _report = """
        {"generation": 4,
         "saves": [
           {"field": "balance[game:balance].levelCap", "registry": "balance", "id": "game:balance",
            "class": "progressionCap", "decision": "warn",
            "text": "lowers the level cap 50 -> 40: characters in saves above it keep their level"},
           {"field": "balance[game:balance].flameLevelMax", "registry": "balance", "id": "game:balance",
            "class": "rawStart", "decision": "warn",
            "text": "raw path written at game start without a mapped Kiln field: worlds or characters saved with it can keep what it allowed after the mod is removed; back up saves first"}
         ],
         "fields": [
           {"registry": "balance", "id": "game:balance", "field": "levelCap", "applies": "restart",
            "writers": [{"kind": "registry", "mod": "ember", "value": 40}], "result": 40, "winner": "ember"},
           {"registry": "balance", "id": "game:balance", "field": "flameLevelMax", "raw": true, "applies": "restart",
            "writers": [{"kind": "registry", "mod": "ember", "value": 12}], "result": 12, "winner": "ember"},
           {"registry": "items", "id": "game:sword_t1", "field": "rarity", "applies": "now",
            "writers": [{"kind": "registry", "mod": "ember", "value": "epic"}], "result": "epic", "winner": "ember"}
         ],
         "refused": [
           {"mod": "ember", "source": "content/a.json", "stage": "alter", "n": 0, "registry": "balance",
            "id": "game:balance", "field": "badRaw", "raw": true, "reason": "no such member"}
         ]}
        """;
        As("ember", () =>
        {
            var all = Registries.OutcomesThrough(_backend);
            Assert.Equal(4, all.Count);
            var mapped = all.Single(o => o.Field == "levelCap");
            Assert.Contains("lowers the level cap 50 -> 40", mapped.SaveNote);
            var raw = all.Single(o => o.Field == "flameLevelMax");
            Assert.Contains("back up saves first", raw.SaveNote);
            var plain = all.Single(o => o.Field == "rarity");
            Assert.Null(plain.SaveNote);
            var refused = all.Single(o => o.Refused is not null);
            Assert.Null(refused.SaveNote);
        });
    }
}
