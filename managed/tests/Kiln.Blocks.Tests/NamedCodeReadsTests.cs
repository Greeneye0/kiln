// SPDX-License-Identifier: MIT
// The read-back of the named-code registrations of Kiln.Blocks (Kiln 1.0, contract section 5; lane do-get L9):
// Blocks.FindBrain/Brains, FindTarget/Targets, FindAttackPicker/AttackPickers (NpcRuntime.Named) and
// Blocks.FindSenseFilter/SenseFilters (AiRuntime.RegisterFilter). Whose a name is, never the code; another mod reads it
// too; the owner reads Mine; it goes at the owner's unload; a late call reads nothing; a mod's own thread reads its own.
using System.Reflection;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace NamedCodeReads;

[CollectionDefinition("named code reads", DisableParallelization = true)]
public sealed class NamedCodeReadsCollection;

// NpcRuntime's tables and AiRuntime.Filters are process-wide; NpcFixtureScope restores Filters without the lock the read
// takes: never at once with the other classes.
[Collection("named code reads")]
public sealed class NamedCodeReadsTests : IDisposable
{
    private const string P = "l9-reads.";

    private readonly ModContext? _outer = ModContext.CurrentMod;
    private readonly ModContext _ada = NewLoad("l9-ada", "Ada's Pack", 9701);
    private readonly ModContext _bo = NewLoad("l9-bo", "", 9702);

    public void Dispose()
    {
        _ada.Retire();
        _bo.Retire();
        foreach (var id in new[] { "l9-ada", "l9-bo", "l9-gone" }) AiRuntime.Retire(id);
        ModContext.CurrentMod = _outer;
        // Kiln's own entries (no mod to retire them); this collection runs alone, so no lock
        foreach (var table in new System.Collections.IDictionary[] { NpcRuntime.Brains, NpcRuntime.Targets, NpcRuntime.AttackPicks, AiRuntime.Filters })
            foreach (var key in table.Keys.Cast<string>().Where(k => k.Contains(P, StringComparison.Ordinal)).ToList())
                table.Remove(key);
    }

    private static ModContext NewLoad(string id, string name, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, name, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private static T As<T>(ModContext? mod, Func<T> call)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally { ModContext.CurrentMod = previous; }
    }

    private static void As(ModContext? mod, Action call) => As(mod, () => { call(); return 0; });

    [Fact]
    public void ABrainReadsBackByNameWithWhoseItIsAndNoCode()
    {
        As(_ada, () => Blocks.Brain(P + "pack", () => null!));

        var own = As(_ada, () => Blocks.FindBrain(P + "pack"))!;
        Assert.Equal((P + "pack", "l9-ada", true), (own.Name, own.Mod, own.Mine));
        Assert.Equal("Ada's Pack: " + P + "pack", own.DisplayName);

        var seenByBo = As(_bo, () => Blocks.FindBrain(P + "pack"))!;        // another mod: whose, not its code
        Assert.Equal(("l9-ada", false), (seenByBo.Mod, seenByBo.Mine));
        Assert.False(As(null, () => Blocks.FindBrain(P + "pack"))!.Mine);    // Kiln's own call
        Assert.Null(As(_ada, () => Blocks.FindBrain(P + "nothing")));
        Assert.Null(As(_ada, () => Blocks.FindBrain(P + "PACK")));            // ordinal, as data files name it

        Assert.Contains(As(_bo, () => Blocks.Brains), b => b.Name == P + "pack" && b.Mod == "l9-ada" && !b.Mine);
        Assert.Contains(As(_ada, () => Blocks.Brains), b => b.Name == P + "pack" && b.Mine);
    }

    [Fact]
    public void TargetAndAttackPickersReadBackTheSameWay()
    {
        As(_bo, () => Blocks.Target(P + "weakest", _ => EntityId.None));
        As(_ada, () => Blocks.AttackPicker(P + "bite", _ => "bite"));

        var target = As(_bo, () => Blocks.FindTarget(P + "weakest"))!;
        Assert.Equal(("l9-bo", true), (target.Mod, target.Mine));
        Assert.Equal("l9-bo: " + P + "weakest", As(_ada, () => Blocks.FindTarget(P + "weakest"))!.DisplayName);  // no name: the id
        Assert.Null(As(_ada, () => Blocks.FindTarget(P + "bite")));                                                // each kind its own table
        Assert.True(As(_ada, () => Blocks.FindAttackPicker(P + "bite"))!.Mine);
        Assert.Contains(As(_bo, () => Blocks.Targets), t => t.Name == P + "weakest" && t.Mine);
        Assert.Contains(As(_bo, () => Blocks.AttackPickers), t => t.Name == P + "bite" && !t.Mine);

        // names are shared: the last registration of a name is the one kept, and the read says whose that is
        As(_bo, () => Blocks.AttackPicker(P + "bite", _ => "claw"));
        var picker = As(_ada, () => Blocks.FindAttackPicker(P + "bite"))!;
        Assert.Equal(("l9-bo", false), (picker.Mod, picker.Mine));

        As(null, () => Blocks.Brain(P + "kiln", () => null!));                 // Kiln's own: no mod
        var kiln = As(_ada, () => Blocks.FindBrain(P + "kiln"))!;
        Assert.Equal(((string?)null, false, "Kiln: " + P + "kiln"), (kiln.Mod, kiln.Mine, kiln.DisplayName));
    }

    [Fact]
    public void TheOwnersUnloadTakesItsNamesAndLeavesTheOthers()
    {
        var gone = NewLoad("l9-gone", "Gone", 9703);
        As(gone, () => Blocks.Brain(P + "gone", () => null!));
        As(gone, () => Blocks.Target(P + "gone", _ => EntityId.None));
        As(_bo, () => Blocks.Brain(P + "stays", () => null!));
        Assert.NotNull(As(_bo, () => Blocks.FindBrain(P + "gone")));

        gone.Retire();
        Assert.Null(As(_bo, () => Blocks.FindBrain(P + "gone")));
        Assert.Null(As(_bo, () => Blocks.FindTarget(P + "gone")));
        Assert.DoesNotContain(As(_bo, () => Blocks.Brains), b => b.Mod == "l9-gone");
        Assert.True(As(_bo, () => Blocks.FindBrain(P + "stays"))!.Mine);
    }

    [Fact]
    public void ALateCallReadsNothingAndChangesNothing()
    {
        As(_bo, () => Blocks.Brain(P + "late", () => null!));
        As(_bo, () => Blocks.SenseFilter(P + "late", (_, _) => true));
        var seen = new List<object?>();
        LateCalls.LateCall(_ada, () =>
        {
            lock (seen)
            {
                seen.Add(Blocks.FindBrain(P + "late"));
                seen.Add(Blocks.Brains.Count == 0 ? null : "listed");
                seen.Add(Blocks.FindTarget(P + "late"));
                seen.Add(Blocks.Targets.Count == 0 ? null : "listed");
                seen.Add(Blocks.FindAttackPicker(P + "late"));
                seen.Add(Blocks.AttackPickers.Count == 0 ? null : "listed");
                seen.Add(Blocks.FindSenseFilter("l9-bo:" + P + "late"));
                seen.Add(Blocks.SenseFilters.Count == 0 ? null : "listed");
            }
        }, () => (NpcRuntime.Brains.Count, AiRuntime.Filters.Count));

        Assert.Equal(3 * 8, seen.Count);                                    // on the tick, on a worker, under its flow
        Assert.All(seen, Assert.Null);
        Assert.True(As(_bo, () => Blocks.FindBrain(P + "late"))!.Mine);     // the live mod still reads its own
    }

    [Fact]
    public void ASenseFilterIsFoundAsTheCallersDataFilesFindIt()
    {
        As(_ada, () => Blocks.SenseFilter(P + "sight", (_, _) => true));
        As(_bo, () => Blocks.SenseFilter(P + "sight", (_, _) => false));    // the same name, its own key
        As(null, () => Blocks.SenseFilter(P + "kiln-sight", (_, _) => true));

        var adas = As(_ada, () => Blocks.FindSenseFilter(P + "sight"))!;   // a plain name: the caller's own first
        Assert.Equal(("l9-ada:" + P + "sight", "l9-ada", true), (adas.Name, adas.Mod, adas.Mine));
        Assert.Equal("Ada's Pack: l9-ada:" + P + "sight", adas.DisplayName);
        var bos = As(_ada, () => Blocks.FindSenseFilter("l9-bo:" + P + "sight"))!;  // another mod's, by its key
        Assert.Equal(("l9-bo", false), (bos.Mod, bos.Mine));
        var kilns = As(_ada, () => Blocks.FindSenseFilter(P + "kiln-sight"))!;      // no own one: the name as kept
        Assert.Equal((P + "kiln-sight", (string?)null, false), (kilns.Name, kilns.Mod, kilns.Mine));
        Assert.Null(As(_ada, () => Blocks.FindSenseFilter(P + "none")));

        var all = As(_bo, () => Blocks.SenseFilters).Where(f => f.Name.Contains(P, StringComparison.Ordinal)).ToList();
        Assert.Equal(new[] { "l9-ada:" + P + "sight", "l9-bo:" + P + "sight", P + "kiln-sight" }, all.Select(f => f.Name));
        Assert.Equal(new[] { false, true, false }, all.Select(f => f.Mine));

        _ada.Retire();                                                      // gone at once, before AiRuntime's tick retires it
        Assert.Null(As(_bo, () => Blocks.FindSenseFilter("l9-ada:" + P + "sight")));
        Assert.DoesNotContain(As(_bo, () => Blocks.SenseFilters), f => f.Mod == "l9-ada");
    }

    // [AnyThread]: a mod's own code on a thread of its own (no tick frame, nothing flowed) reads its entries Mine: the calling
    // code's load context names the mod (ModContext.OwnerOfAssembly), through the extension members' NoInlining frames.
    [Fact]
    public void AModsOwnThreadReadsItsOwnEntriesMine()
    {
        As(_ada, () => Blocks.Brain(P + "own-thread", () => null!));
        As(_ada, () => Blocks.SenseFilter(P + "own-thread", (_, _) => true));
        var alc = new System.Runtime.Loader.AssemblyLoadContext("named-code-reads-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(NamedCodeBareThreadReads).Assembly.Location);
            ModContext.Remember(code, _ada);
            var type = code.GetType(typeof(NamedCodeBareThreadReads).FullName!)!;
            object? Run(string method, string name) => type.GetMethod(method)!.Invoke(null, [name]);

            Assert.True(((NamedCodeInfo?)Run(nameof(NamedCodeBareThreadReads.Brain), P + "own-thread"))?.Mine);
            Assert.True(((NamedCodeInfo?)Run(nameof(NamedCodeBareThreadReads.Filter), P + "own-thread"))?.Mine);
            Assert.Contains((IReadOnlyList<NamedCodeInfo>)Run(nameof(NamedCodeBareThreadReads.AllBrains), "")!, b => b.Name == P + "own-thread" && b.Mine);
            Assert.False(NamedCodeBareThreadReads.Brain(P + "own-thread")!.Mine);  // the same code in no mod's load context

            _ada.Retire();                                                    // its thread outlives it: a late call
            As(_bo, () => Blocks.Brain(P + "bo-thread", () => null!));
            Assert.Null(Run(nameof(NamedCodeBareThreadReads.Brain), P + "bo-thread"));
        }
        finally { alc.Unload(); }
    }

    // A live mod's SenseFilter from its own thread (no mod on it: a thread, a timer, an await) is the mod's, by its code's load
    // context (1.0, decision 3; L9): filed under "kiln" before, it outlived the mod's unload. The retired instance's own call
    // (Kiln running the mod's code as it unloads) makes 0.2.0-dev.33.23's argument checks and registers nothing; a boot
    // author's after its OnBoot registers nothing (DECISIONS "Late calls R6", rule (b)).
    [Fact]
    public void A_live_mods_SenseFilter_from_its_own_thread_is_the_mods_and_a_gone_ones_registers_nothing()
    {
        var alc = new System.Runtime.Loader.AssemblyLoadContext("named-code-filter-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(NamedCodeBareThreadReads).Assembly.Location);
            ModContext.Remember(code, _ada);
            code.GetType(typeof(NamedCodeBareThreadReads).FullName!)!.GetMethod(nameof(NamedCodeBareThreadReads.RegisterFilter))!
                .Invoke(null, [P + "thread-filter"]);
            var own = As(_ada, () => Blocks.FindSenseFilter(P + "thread-filter"))!;
            Assert.Equal(("l9-ada:" + P + "thread-filter", "l9-ada", true), (own.Name, own.Mod, own.Mine));
            Assert.False(AiRuntime.Filters.ContainsKey(P + "thread-filter"));                         // not Kiln's
            _ada.Retire();
            Assert.Null(As(_bo, () => Blocks.FindSenseFilter("l9-ada:" + P + "thread-filter")));   // its unload took it
        }
        finally { alc.Unload(); }

        var gone = NewLoad("l9-gone", "Gone", 9704);
        gone.Retire();
        string Try(Action call)
        {
            try
            {
                As(gone, call);
                return "done";
            }
            catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
        }
        Action[] calls =
        [
            () => Blocks.SenseFilter(P + "retired", (_, _) => true),
            () => Blocks.SenseFilter(" ", (_, _) => true),
            () => Blocks.SenseFilter(P + "retired", null!),
        ];
        Assert.Equal(
        [
            "done",
            "ArgumentException: The value cannot be an empty string or composed entirely of whitespace. (Parameter 'name')",
            "ArgumentNullException: Value cannot be null. (Parameter 'filter')",
        ], calls.Select(Try));
        var boot = NewLoad("l9-boot", "Boot", 9705);
        boot.EndBoot();
        As(boot, () => Blocks.SenseFilter(P + "boot", (_, _) => true));
        Assert.DoesNotContain(AiRuntime.Filters.Keys, k => k.Contains(P + "retired", StringComparison.Ordinal) || k.Contains(P + "boot", StringComparison.Ordinal));
        boot.Retire();
    }

    // 0.2.0-dev.33 kept a filter registered with no mod on the thread under its plain name, so another mod's data file that
    // gave the plain name had it. It is kept as the mod's own now, and the plain name still finds it (DECISIONS "Late calls
    // R6: a call from a mod's own thread is the mod's now", B); the last registration of a plain name has it, as before.
    [Fact]
    public void ASenseFilterFromAModsOwnThreadIsStillFoundByItsPlainNameFromEveryModsData()
    {
        const string name = P + "plain";
        var alc = new System.Runtime.Loader.AssemblyLoadContext("named-code-plain-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(NamedCodeBareThreadReads).Assembly.Location);
            ModContext.Remember(code, _ada);
            void AdasThread() => code.GetType(typeof(NamedCodeBareThreadReads).FullName!)!
                .GetMethod(nameof(NamedCodeBareThreadReads.RegisterFilter))!.Invoke(null, [name]);
            AdasThread();

            var adas = AiRuntime.Filters["l9-ada:" + name];
            Assert.Same(adas, AiRuntime.FindFilter("l9-ada", name));
            Assert.Same(adas, AiRuntime.FindFilter("l9-bo", name, out var owner));                // another mod's data file
            Assert.Same(_ada, owner);
            var seen = As(_bo, () => Blocks.FindSenseFilter(name))!;
            Assert.Equal(("l9-ada:" + name, "l9-ada", false), (seen.Name, seen.Mod, seen.Mine));  // shown by its new name
            Assert.Equal(["l9-ada:" + name], As(_bo, () => Blocks.SenseFilters).Select(f => f.Name).Where(n => n.Contains(name, StringComparison.Ordinal)));

            Func<NpcView, EntityId, bool> bos = (_, _) => false, kilns = (_, _) => true;
            As(_bo, () => Blocks.SenseFilter(name, bos));                                         // on the tick: its own only
            Assert.Same(bos, AiRuntime.FindFilter("l9-bo", name));
            Assert.Same(adas, AiRuntime.FindFilter("l9-other", name));

            As(null, () => Blocks.SenseFilter(name, kilns));                                      // the last one has the plain name
            Assert.Same(kilns, AiRuntime.FindFilter("l9-other", name));
            Assert.Same(adas, AiRuntime.FindFilter("l9-ada", name));
            AdasThread();
            Assert.Same(AiRuntime.Filters["l9-ada:" + name], AiRuntime.FindFilter("l9-other", name));

            _ada.Retire();
            AiRuntime.Retire("l9-ada");                                                            // its unload takes both names
            Assert.Null(AiRuntime.FindFilter("l9-other", "l9-ada:" + name));
            Assert.Same(kilns, AiRuntime.FindFilter("l9-other", name));
        }
        finally { alc.Unload(); }
    }

    // Brain, Target and AttackPicker from a mod's own thread are the mod's (1.0, decision 3): the name is as given, so data
    // finds it as before, and its unload takes it. A gone mod's late call replaced the next load's code with its own for good;
    // the unloading instance's own call gets 33.23's argument checks, then names nothing.
    [Fact]
    public void NamedCodeFromAModsOwnThreadIsTheModsAndAGoneModsCallNamesNothing()
    {
        const string name = P + "thread-brain";
        var alc = new System.Runtime.Loader.AssemblyLoadContext("named-code-brain-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(NamedCodeBareThreadReads).Assembly.Location);
            ModContext.Remember(code, _ada);
            code.GetType(typeof(NamedCodeBareThreadReads).FullName!)!.GetMethod(nameof(NamedCodeBareThreadReads.RegisterNamed))!.Invoke(null, [name]);
            Assert.Equal((name, "l9-ada", false), As(_bo, () => Blocks.FindBrain(name)) is { } b ? (b.Name, b.Mod, b.Mine) : default);
            Assert.True(As(_ada, () => Blocks.FindTarget(name))!.Mine);
            Assert.True(As(_ada, () => Blocks.FindAttackPicker(name))!.Mine);
            _ada.Retire();
            Assert.False(NpcRuntime.Brains.ContainsKey(name) || NpcRuntime.Targets.ContainsKey(name) || NpcRuntime.AttackPicks.ContainsKey(name));
        }
        finally { alc.Unload(); }

        Func<NpcBrain> bos = () => null!;
        As(_bo, () => Blocks.Brain(name, bos));
        var gone = NewLoad("l9-gone", "Gone", 9706);
        LateCalls.LateCall(gone, () =>
        {
            Blocks.Brain(name, () => null!);
            Blocks.Target(name, _ => EntityId.None);
            Blocks.AttackPicker(name, _ => null);
        }, () => (ReferenceEquals(bos, NpcRuntime.Brains[name]), NpcRuntime.Targets.Count, NpcRuntime.AttackPicks.Count));
        Assert.True(As(_bo, () => Blocks.FindBrain(name))!.Mine);
        Assert.Throws<ArgumentException>(() => As(gone, () => Blocks.Brain(" ", bos)));
        Assert.Throws<ArgumentNullException>(() => As(gone, () => Blocks.Target(name, null!)));
    }

    [Fact]
    public void TheReadsAreAnyThreadAndNotInlined()
    {
        foreach (var name in new[] { "Brain", "Target", "AttackPicker", "FindBrain", "get_Brains", "FindTarget", "get_Targets", "FindAttackPicker", "get_AttackPickers" })
            Assert.True(typeof(NpcBlocksApi).GetMethod(name, BindingFlags.Public | BindingFlags.Static)!.MethodImplementationFlags.HasFlag(MethodImplAttributes.NoInlining), name);
        foreach (var name in new[] { "FindSenseFilter", "get_SenseFilters" })
            Assert.True(typeof(AiRulesApi).GetMethod(name, BindingFlags.Public | BindingFlags.Static)!.MethodImplementationFlags.HasFlag(MethodImplAttributes.NoInlining), name);
        Assert.Throws<ArgumentNullException>(() => Blocks.FindBrain(null!));
        Assert.Throws<ArgumentNullException>(() => Blocks.FindSenseFilter(null!));
    }

    [Fact]
    public void TheRecordHoldsNoCodeAndItsDisplayNameIsNeverEmpty()
    {
        Assert.All(typeof(NamedCodeInfo).GetProperties(), p => Assert.False(typeof(Delegate).IsAssignableFrom(p.PropertyType) || p.PropertyType == typeof(ModContext), p.Name));
        Assert.Equal("Kiln", new NamedCodeInfo { Name = "n" }.DisplayName);
        Assert.Equal("Kiln", new NamedCodeInfo { Name = "n", DisplayName = "" }.DisplayName);
        Assert.Equal("Kiln", new NamedCodeInfo { Name = "n", DisplayName = null! }.DisplayName);
        As(_bo, () => Blocks.Brain(P + "named", () => null!));
        Assert.All(As(_ada, () => Blocks.Brains), b => Assert.False(string.IsNullOrEmpty(b.DisplayName)));
    }
}

/// <summary>Blocks' reads on a thread of its own with nothing flowed to it. <see cref="NamedCodeReadsTests"/> also loads
/// this assembly again in a collectible load context that names a mod, and calls these there: that copy's read is the
/// mod's own code.</summary>
public static class NamedCodeBareThreadReads
{
    public static NamedCodeInfo? Brain(string name) => OnBareThread(() => Blocks.FindBrain(name));

    public static NamedCodeInfo? Filter(string name) => OnBareThread(() => Blocks.FindSenseFilter(name));

    public static IReadOnlyList<NamedCodeInfo> AllBrains(string _) => OnBareThread(() => Blocks.Brains);

    /// <summary>Registers a sense filter named <paramref name="name"/> from a thread of its own (no mod on it, nothing flowed).</summary>
    public static object? RegisterFilter(string name) => OnBareThread<object?>(() =>
    {
        Blocks.SenseFilter(name, (_, _) => true);
        return null;
    });

    /// <summary>Registers a brain, a target picker and an attack picker named <paramref name="name"/> the same way.</summary>
    public static object? RegisterNamed(string name) => OnBareThread<object?>(() =>
    {
        Blocks.Brain(name, () => null!);
        Blocks.Target(name, _ => EntityId.None);
        Blocks.AttackPicker(name, _ => null);
        return null;
    });

    private static T OnBareThread<T>(Func<T> read)
    {
        T seen = default!;
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() => seen = read());
            thread.Start();
        }
        thread.Join();
        return seen;
    }
}
