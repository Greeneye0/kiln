// SPDX-License-Identifier: MIT
// The read-back of Quests.RegisterAction and Quests.RegisterPredicate (Kiln 1.0, contract section 5; lane do-get L10):
// Quests.FindAction/Actions and FindPredicate/Predicates say whose a name is (NamedCodeInfo), never its code. Another mod
// reads it too; the owner reads Mine; it goes at the owner's unload (and only the owner's: another mod's later registration
// of the name stays); a late call reads nothing on any thread; a mod's own thread reads its own Mine; DisplayName.
using System.Reflection;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class QuestsNamedCodeReadsTests : ContractTest
{
    private const string P = "l10-quests:";
    private readonly ModContext _ada = NewMod("l10-ada", "Ada's Quests", 1101);
    private readonly ModContext _bo = NewMod("l10-bo", "", 1102);

    public QuestsNamedCodeReadsTests() => ModAttribution.ForgetLogged();

    public override void Dispose()
    {
        _ada.Retire();
        _bo.Retire();
        HostAccess.Current = null;
        base.Dispose();
    }

    private static ModContext NewMod(string id, string name, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, name, "1.0.0", "/mods/" + id), owner, ".");

    private static T As<T>(ModContext? mod, Func<T> call)
    {
        var outer = HostAccess.Current;
        HostAccess.Current = mod;
        try { return call(); }
        finally { HostAccess.Current = outer; }
    }

    private static void As(ModContext? mod, Action call) => As(mod, () => { call(); return 0; });

    private static Task Reward(QuestActionContext _) => Task.CompletedTask;

    [Fact]
    public void An_action_and_a_predicate_read_back_by_name_with_whose_they_are_and_no_code()
    {
        As(_ada, () => Quests.RegisterAction(P + "reward", Reward));
        As(_bo, () => Quests.RegisterPredicate(P + "ready", _ => true));
        As(null, () => Quests.RegisterAction(P + "kiln", Reward));                      // Kiln's own: no mod

        var own = As(_ada, () => Quests.FindAction(P + "reward"))!;
        Assert.Equal((P + "reward", "l10-ada", true, "Ada's Quests: " + P + "reward"), (own.Name, own.Mod, own.Mine, own.DisplayName));
        var seenByBo = As(_bo, () => Quests.FindAction(P + "reward"))!;                  // another mod: whose, not its code
        Assert.Equal(("l10-ada", false), (seenByBo.Mod, seenByBo.Mine));
        Assert.False(As(null, () => Quests.FindAction(P + "reward"))!.Mine);              // Kiln's own call
        var pred = As(_bo, () => Quests.FindPredicate(P + "ready"))!;
        Assert.Equal(("l10-bo", true, "l10-bo: " + P + "ready"), (pred.Mod, pred.Mine, pred.DisplayName));  // no name: the id
        var kiln = As(_ada, () => Quests.FindAction(P + "kiln"))!;
        Assert.Equal(((string?)null, false, "Kiln: " + P + "kiln"), (kiln.Mod, kiln.Mine, kiln.DisplayName));

        Assert.Null(As(_ada, () => Quests.FindAction(P + "nothing")));
        Assert.Null(As(_ada, () => Quests.FindPredicate(P + "reward")));                // actions and predicates are apart
        Assert.Null(As(_ada, () => Quests.FindAction(P + "ready")));

        var actions = As(_bo, () => Quests.Actions).Where(a => a.Name.StartsWith(P, StringComparison.Ordinal)).ToList();
        Assert.Equal(new[] { P + "kiln", P + "reward" }, actions.Select(a => a.Name));    // by name, ordinal
        Assert.Contains(actions, a => a.Mod == "l10-ada" && !a.Mine);
        Assert.Contains(As(_bo, () => Quests.Predicates), p => p.Name == P + "ready" && p.Mine);
        Assert.All(As(_bo, () => Quests.Actions.Concat(Quests.Predicates).ToList()), c => Assert.False(string.IsNullOrEmpty(c.DisplayName)));
    }

    [Fact]
    public void The_owners_unload_takes_its_names_and_only_its_own()
    {
        var gone = NewMod("l10-gone", "Gone", 1103);
        As(gone, () => Quests.RegisterAction(P + "gone", Reward));
        As(gone, () => Quests.RegisterPredicate(P + "gone", _ => true));
        As(gone, () => Quests.RegisterAction(P + "taken", Reward));
        As(_bo, () => Quests.RegisterAction(P + "taken", Reward));                     // a later registration replaces it
        Assert.Equal("l10-bo", As(_ada, () => Quests.FindAction(P + "taken"))!.Mod);

        gone.Retire();
        Assert.Null(As(_bo, () => Quests.FindAction(P + "gone")));
        Assert.Null(As(_bo, () => Quests.FindPredicate(P + "gone")));
        Assert.DoesNotContain(As(_bo, () => Quests.Actions), a => a.Mod == "l10-gone");
        Assert.DoesNotContain(As(_bo, () => Quests.Predicates), a => a.Mod == "l10-gone");
        // the gone mod's unload did not take the name another mod registered after it (it used to: removed by name)
        Assert.True(As(_bo, () => Quests.FindAction(P + "taken"))!.Mine);
        Assert.NotNull(Quests.NamedAction(P + "taken"));

        As(_ada, () => Quests.RegisterPredicate(P + "gone", _ => false));               // the next mod can take the name
        Assert.True(As(_ada, () => Quests.FindPredicate(P + "gone"))!.Mine);
    }

    [Fact]
    public void A_late_call_reads_nothing_on_any_thread()
    {
        As(_bo, () => Quests.RegisterAction(P + "late", Reward));
        As(_bo, () => Quests.RegisterPredicate(P + "late", _ => true));
        var seen = new List<object?>();
        LateCalls.LateCall(_ada, () =>
        {
            lock (seen)
            {
                seen.Add(Quests.FindAction(P + "late"));
                seen.Add(Quests.Actions.Count == 0 ? null : "listed");
                seen.Add(Quests.FindPredicate(P + "late"));
                seen.Add(Quests.Predicates.Count == 0 ? null : "listed");
            }
        }, () => As(_bo, () => Quests.Actions.Concat(Quests.Predicates).Count(c => c.Name == P + "late" && c.Mine)), refused: static _ => false);

        Assert.Equal(3 * 4, seen.Count);                                               // on the tick, on a worker, under its flow
        Assert.All(seen, Assert.Null);
        Assert.True(As(_bo, () => Quests.FindAction(P + "late"))!.Mine);
    }

    // [AnyThread]: a mod's own code on a thread of its own (no mod on it, nothing flowed) reads its names Mine.
    [Fact]
    public void A_mods_own_thread_reads_its_own_names_mine()
    {
        As(_ada, () => Quests.RegisterPredicate(P + "own", _ => true));
        var alc = new System.Runtime.Loader.AssemblyLoadContext("quests-named-reads-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(QuestsBareThreadReads).Assembly.Location);
            ModContext.Remember(code, _ada);
            var read = code.GetType(typeof(QuestsBareThreadReads).FullName!)!.GetMethod(nameof(QuestsBareThreadReads.Predicate))!;
            Assert.True(((NamedCodeInfo?)read.Invoke(null, [P + "own"]))!.Mine);
            Assert.False(QuestsBareThreadReads.Predicate(P + "own")!.Mine);              // the same code in no mod's load context

            _ada.Retire();                                                               // its thread outlives it: a late call
            As(_bo, () => Quests.RegisterPredicate(P + "own", _ => true));
            Assert.Null(read.Invoke(null, [P + "own"]));
        }
        finally { alc.Unload(); }
    }

    [Fact]
    public void The_reads_take_a_name_and_are_not_inlined()
    {
        Assert.Throws<ArgumentNullException>(() => Quests.FindAction(null!));
        Assert.Throws<ArgumentNullException>(() => Quests.FindPredicate(null!));
        foreach (var name in new[] { "FindAction", "get_Actions", "FindPredicate", "get_Predicates" })
        {
            var method = typeof(Quests).GetMethod(name, BindingFlags.Public | BindingFlags.Static)!;
            Assert.True(method.MethodImplementationFlags.HasFlag(MethodImplAttributes.NoInlining), name);
        }
    }
}

/// <summary>Quests.FindPredicate on a thread of its own with nothing flowed to it. <see cref="QuestsNamedCodeReadsTests"/> also
/// loads this assembly again in a collectible load context that names a mod, and calls it there.</summary>
public static class QuestsBareThreadReads
{
    public static NamedCodeInfo? Predicate(string name)
    {
        NamedCodeInfo? seen = null;
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() => seen = Quests.FindPredicate(name));
            thread.Start();
        }
        thread.Join();
        return seen;
    }
}
