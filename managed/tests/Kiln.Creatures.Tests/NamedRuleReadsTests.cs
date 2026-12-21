// SPDX-License-Identifier: MIT
// The read-back of Arsenals.Condition and Arsenals.Action (and Blocks.Condition/Action, which register through them): Kiln 1.0,
// contract section 5, lane do-get L9. Arsenals.FindCondition/Conditions and FindAction/Actions say whose a name is, never its
// code; another mod reads it too; the owner reads Mine; it goes at the owner's unload; a late call reads nothing; tick only.
using System.Reflection;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreaturesTests;

[CollectionDefinition("named rule reads", DisableParallelization = true)]
public sealed class NamedRuleReadsCollection;

// RulePump's tables are the tick's (no lock) and Backend.Current is process-wide: never at once with the other classes.
[Collection("named rule reads")]
public sealed class NamedRuleReadsTests : IDisposable
{
    private sealed class TestThreadTicks(int thread) : IKilnBackend
    {
        public bool On = true;
        public string Version => "test";
        public bool IsTickThread => On && Environment.CurrentManagedThreadId == thread;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    private const string P = "l9-rules:";
    private static ulong _owner = 0x7900;

    private readonly IKilnBackend _was = Backend.Current;
    private readonly ModContext? _outer = ModContext.CurrentMod;
    private readonly TestThreadTicks _ticks = new(Environment.CurrentManagedThreadId);
    private readonly ModContext _ada = TestMod("l9-ada", "Ada's Rules");
    private readonly ModContext _bo = TestMod("l9-bo", "");

    public NamedRuleReadsTests() => Backend.Current = _ticks;

    public void Dispose()
    {
        _ada.Retire();
        _bo.Retire();
        ModContext.CurrentMod = _outer;
        Backend.Current = _was;
    }

    // a loaded mod has a native owner: with none, Kiln.Creatures takes its calls for no mod's
    private static ModContext TestMod(string id, string name) =>
        new(new ModInfo(id, name, "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath()) { Owner = Interlocked.Increment(ref _owner) };

    private static T As<T>(ModContext? mod, Func<T> call)
    {
        var outer = ModContext.CurrentMod;
        var flow = mod is null ? default : ModAttribution.Enter(mod);
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally
        {
            ModContext.CurrentMod = outer;
            if (mod is not null) ModAttribution.Restore(flow);
        }
    }

    private static void As(ModContext? mod, Action call) => As(mod, () => { call(); return 0; });

    [Fact]
    public void AConditionReadsBackByNameWithWhoseItIsAndNoCode()
    {
        As(_ada, () => Arsenals.Condition(P + "ready", _ => true));

        var own = As(_ada, () => Arsenals.FindCondition(P + "ready"))!;
        Assert.Equal((P + "ready", "l9-ada", true), (own.Name, own.Mod, own.Mine));
        Assert.Equal("Ada's Rules: " + P + "ready", own.DisplayName);
        var seenByBo = As(_bo, () => Arsenals.FindCondition(P + "ready"))!;     // another mod: whose, not its code
        Assert.Equal(("l9-ada", false), (seenByBo.Mod, seenByBo.Mine));
        Assert.False(As(null, () => Arsenals.FindCondition(P + "ready"))!.Mine); // Kiln's own call
        Assert.Null(As(_ada, () => Arsenals.FindCondition(P + "nothing")));
        Assert.Null(As(_ada, () => Arsenals.FindAction(P + "ready")));           // conditions and actions are apart

        Assert.Contains(As(_bo, () => Arsenals.Conditions), c => c.Name == P + "ready" && c.Mod == "l9-ada" && !c.Mine);
        Assert.Contains(As(_ada, () => Arsenals.Conditions), c => c.Name == P + "ready" && c.Mine);
        Assert.All(As(_bo, () => Arsenals.Conditions), c => Assert.False(string.IsNullOrEmpty(c.DisplayName)));
    }

    [Fact]
    public void AnActionReadsBackTheSameWay()
    {
        As(_bo, () => Arsenals.Action(P + "shout", _ => { }));

        var own = As(_bo, () => Arsenals.FindAction(P + "shout"))!;
        Assert.Equal(("l9-bo", true, "l9-bo: " + P + "shout"), (own.Mod, own.Mine, own.DisplayName));  // no name: the id
        Assert.False(As(_ada, () => Arsenals.FindAction(P + "shout"))!.Mine);
        Assert.Contains(As(_ada, () => Arsenals.Actions), a => a.Name == P + "shout" && a.Mod == "l9-bo" && !a.Mine);

        // a name is one mod's while its code is there: the read and the refusal say the same owner
        Assert.Throws<InvalidOperationException>(() => As(_ada, () => Arsenals.Action(P + "shout", _ => { })));
        Assert.Equal("l9-bo", As(_ada, () => Arsenals.FindAction(P + "shout"))!.Mod);
    }

    [Fact]
    public void TheOwnersUnloadTakesItsNamesAndTheNextModCanTakeThem()
    {
        var gone = TestMod("l9-gone", "Gone");
        As(gone, () => Arsenals.Condition(P + "gone", _ => true));
        As(gone, () => Arsenals.Action(P + "gone", _ => { }));
        As(_bo, () => Arsenals.Condition(P + "stays", _ => true));
        Assert.NotNull(As(_bo, () => Arsenals.FindCondition(P + "gone")));

        gone.Retire();
        Assert.Null(As(_bo, () => Arsenals.FindCondition(P + "gone")));
        Assert.Null(As(_bo, () => Arsenals.FindAction(P + "gone")));
        Assert.DoesNotContain(As(_bo, () => Arsenals.Conditions), c => c.Mod == "l9-gone");
        Assert.DoesNotContain(As(_bo, () => Arsenals.Actions), c => c.Mod == "l9-gone");
        Assert.True(As(_bo, () => Arsenals.FindCondition(P + "stays"))!.Mine);

        As(_ada, () => Arsenals.Condition(P + "gone", _ => false));
        Assert.True(As(_ada, () => Arsenals.FindCondition(P + "gone"))!.Mine);
    }

    [Fact]
    public void ALateCallReadsNothing()
    {
        As(_bo, () => Arsenals.Condition(P + "late", _ => true));
        As(_bo, () => Arsenals.Action(P + "late", _ => { }));
        var seen = new List<object?>();
        // on the tick, on a worker and under its flow: nothing, and no throw at all. A late call answers before the tick
        // check (as OwnedEntityRecords.Body): its own thread or timer never gets a throw that nobody catches.
        LateCalls.LateCall(_ada, () =>
        {
            lock (seen)
            {
                seen.Add(Arsenals.FindCondition(P + "late"));
                seen.Add(Arsenals.Conditions.Count == 0 ? null : "listed");
                seen.Add(Arsenals.FindAction(P + "late"));
                seen.Add(Arsenals.Actions.Count == 0 ? null : "listed");
            }
        }, () => As(_bo, () => Arsenals.Conditions.Count + Arsenals.Actions.Count), refused: static _ => false);

        Assert.Equal(3 * 4, seen.Count);
        Assert.All(seen, Assert.Null);
        Assert.True(As(_bo, () => Arsenals.FindCondition(P + "late"))!.Mine);
    }

    [Fact]
    public void TheReadsAreTheTickThreads()
    {
        As(_ada, () => Arsenals.Condition(P + "tick", _ => true));
        _ticks.On = false;
        try
        {
            Assert.Contains("tick thread", Assert.Throws<InvalidOperationException>(() => As(_ada, () => Arsenals.FindCondition(P + "tick"))).Message);
            Assert.Throws<InvalidOperationException>(() => As(_ada, () => Arsenals.Conditions));
            Assert.Throws<InvalidOperationException>(() => As(_ada, () => Arsenals.FindAction(P + "tick")));
            Assert.Throws<InvalidOperationException>(() => As(_ada, () => Arsenals.Actions));
        }
        finally { _ticks.On = true; }
        Assert.Throws<ArgumentNullException>(() => Arsenals.FindCondition(null!));
        Assert.Throws<ArgumentNullException>(() => Arsenals.FindAction(null!));
        foreach (var name in new[] { "FindCondition", "get_Conditions", "FindAction", "get_Actions" })
        {
            var method = typeof(Arsenals).GetMethod(name, BindingFlags.Public | BindingFlags.Static)!;
            Assert.True(method.MethodImplementationFlags.HasFlag(MethodImplAttributes.NoInlining), name);
        }
    }
}
