// SPDX-License-Identifier: MIT
// The Taming facade's capability rules (review of dev.32 TAME): a definition is data a mod declares when it loads; the
// attempts need a running server world.
using Kiln;
using Xunit;

namespace Kiln.TamingTests;

[Collection("TamingCaps")]   // Backend.Current and the runtimes' seams are process-wide: never two such test classes at once
public sealed class TamingFacadeTests : IDisposable
{
    private sealed class Backend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private readonly Func<string, bool> _caps = TamingCaps.Is;

    public TamingFacadeTests()
    {
        Kiln.Backend.Current = new Backend();
        TamingRuntime.Reset();
        TamingCaps.Is = name => name == TamingCaps.Service;   // Kiln.Taming is loaded; no server world runs (a mod's OnLoad)
    }

    public void Dispose()
    {
        TamingCaps.Is = _caps;
        TamingRuntime.Reset();
        Kiln.Backend.Current = _was;
    }

    // ---- finding: a mod could not define its tamings when it loads ------------------------------------------------------
    // Taming.Define, DefineJson, Definition and Definitions required taming.steps, a session row that is on only while a
    // server world runs, so a mod's OnLoad (and a TamingBlock, compiled there) got KilnUnavailableException; the sample
    // worked around it by polling the tick until a world ran.

    [Fact]
    public void A_mod_defines_its_tamings_at_load_before_any_world_runs()
    {
        var d = TamingFixture.Def(new WeakenStep(0.5)) with { Id = "kiln:wolf" };
        Taming.Define(d);
        Assert.True(TamingEngine.Same(d, Taming.Definition("kiln:wolf")!));   // Kiln's copy of it
        Assert.Single(Taming.Definitions);
        var json = Taming.DefineJson("""{ "id": "kiln:pup", "creatures": ["game:animal_wildlife_dog_*"], "steps": [ { "kind": "native" } ] }""");
        Assert.Equal("kiln:pup", Assert.Single(json).Definition!.Id);
        // the attempts need the world: Begin names taming.steps
        var e = Assert.Throws<KilnUnavailableException>(() => { _ = Taming.Begin(new PlayerRef(1, Guid.NewGuid(), new EntityRef(new EntityId(10), 1)),
            new EntityRef(new EntityId(500), 7), "kiln:wolf", TamingRequest.New()); });
        Assert.Equal(Taming.Capability, e.Capability);
    }

    // ---- Kiln 1.0, late calls -------------------------------------------------------------------------------------------
    // A late call is code of a mod that already unloaded (its thread, a timer, an await) that still calls Kiln. It defines
    // nothing, and it leaves no watch behind: the watch was by mod id, so a late call that subscribed on the retired instance
    // kept the id watched for good and the mod's next load never had its definitions removed at its own unload.

    private static ModContext Mod(string id) => new(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath());

    private static void As(ModContext mod, Action body)
    {
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { body(); }
        finally { ModContext.CurrentMod = outer; }
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_defines_nothing_and_leaves_the_next_load_its_cleanup()
    {
        var wolf = TamingFixture.Def(new WeakenStep(0.5)) with { Id = "tame-late:wolf" };
        var old = Mod("tame-late");
        Kiln.TestKit.LateCalls.LateCall(old, () => Taming.Define(wolf), () => Taming.Definitions.Count);
        var next = Mod("tame-late");
        As(next, () => Assert.True(Taming.Define(wolf).Ok));
        Assert.Single(Taming.Definitions);
        next.Retire();
        Assert.Empty(Taming.Definitions);
    }

    // R6 (DECISIONS "Late calls R6", rule (b); For R6 C21): code Kiln runs for a mod as it unloads (the retired instance on
    // the thread) gets Define's 0.2.0-dev.33.23 checks and their throws (an id outside the mod's prefix, a definition out of
    // range), then defines nothing, logged once: DefinitionGone. 33.23 defined it for good.
    [Fact]
    public void The_retired_instances_Define_gets_33_23s_checks_and_then_defines_nothing()
    {
        var old = Mod("tame-retired");
        var thrown = new List<string>();
        var reasons = new List<TamingRefusal>();
        void Try(TamingDefinition d)
        {
            try { reasons.Add(Taming.Define(d).Refusal); }
            catch (ArgumentException e) { lock (thrown) thrown.Add(e.Message); }
        }
        var wolf = TamingFixture.Def(new WeakenStep(0.5)) with { Id = "tame-retired:wolf" };
        Kiln.TestKit.LateCalls.LateCall(old, () =>
        {
            Try(wolf with { Id = "someone-else:wolf" });
            Try(wolf with { RangeMeters = 20 });
            Try(wolf);
        }, () => Taming.Definitions.Count, Kiln.TestKit.LateCallShapes.OnTick);
        Assert.Equal(2, thrown.Count);
        Assert.Contains("start with \"tame-retired:\"", thrown[0]);
        Assert.Contains("rangeMeters is 1 to 8", thrown[1]);
        Assert.Equal([TamingRefusal.DefinitionGone], reasons);
        Assert.Empty(Taming.Definitions);
    }

    // The late answer keeps the result's contract: its reason's first word is the refusal (DefinitionGone, not Other).
    [Fact]
    public void A_late_call_of_an_unloaded_mod_is_refused_DefinitionGone()
    {
        var wolf = TamingFixture.Def(new WeakenStep(0.5)) with { Id = "tame-gone:wolf" };
        var old = Mod("tame-gone");
        TamingDefinitionResult? r = null;
        Kiln.TestKit.LateCalls.LateCall(old, () => r = Taming.Define(wolf), () => Taming.Definitions.Count, Kiln.TestKit.LateCallShapes.OnTick);
        Assert.NotNull(r);
        Assert.Equal((false, TamingRefusal.DefinitionGone, (TamingDefinition?)null), (r.Ok, r.Refusal, r.Definition));
    }

    [Fact]
    public void Without_Kiln_Taming_a_definition_names_kiln_taming()
    {
        TamingCaps.Is = _ => false;
        var e = Assert.Throws<KilnUnavailableException>(() => Taming.Define(TamingFixture.Def(new WeakenStep(0.5)) with { Id = "kiln:wolf" }));
        Assert.Equal(TamingCaps.Service, e.Capability);
    }
}
