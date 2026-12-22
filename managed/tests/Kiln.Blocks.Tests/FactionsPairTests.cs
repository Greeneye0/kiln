// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Blocks.Tests;

/// <summary>Factions.RelatePair(who, other, relation, seconds) and Factions.ResetPairs(who) (since 0.2.0-dev.33.2, the Alicerce ask: a
/// villager who should leave a peaceful animal alone): what reaches kiln.npcai's pair_set / pair_clear, under the calling mod's
/// owner, and the refusals at the call. Over a fake kiln.npcai table; the pair's answer in the game's checks is kiln.npcai's host
/// tests (native/services/npcai/tests) and the lab.</summary>
public sealed unsafe class FactionsPairTests : IDisposable
{
    private static readonly FieldInfo TableField = typeof(AiNative).GetField("_t", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly FieldInfo LookedField = typeof(AiNative).GetField("_looked", BindingFlags.Static | BindingFlags.NonPublic)!;
    private readonly object? _table = TableField.GetValue(null), _looked = LookedField.GetValue(null);
    private AiNative.Table* _fake;
    private readonly List<ModContext> _contexts = [];
    private readonly List<string> _dirs = [];

    private static readonly List<string> Calls = [];
    private static int _answer;

    [UnmanagedCallersOnly]
    private static uint OwnerOpen(AiNative.Str name)
    {
        Calls.Add($"open {Marshal.PtrToStringUTF8((nint)name.Ptr, (int)name.Len)}");
        return 7;
    }

    [UnmanagedCallersOnly]
    private static int PairSet(uint owner, uint e, uint other, uint relation, float seconds)
    {
        Calls.Add($"pair_set {owner} {e} {other} {relation} {seconds}");
        return _answer;
    }

    [UnmanagedCallersOnly]
    private static int RelationSet(uint owner, byte a, byte b, uint relation)
    {
        Calls.Add($"relation_set {owner} {a} {b} {relation}");
        return _answer;
    }

    [UnmanagedCallersOnly]
    private static int OwnerRelease(uint owner)
    {
        Calls.Add($"owner_release {owner}");
        return _answer;
    }

    [UnmanagedCallersOnly]
    private static int PairClear(uint owner, uint e)
    {
        Calls.Add($"pair_clear {owner} {e}");
        return _answer;
    }

    private void Install()
    {
        Calls.Clear();
        _answer = AiNative.Ok;
        _fake = (AiNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(AiNative.Table));
        _fake->HeaderSize = (uint)sizeof(AiNative.Table);
        _fake->HeaderVersion = AiNative.Version;
        _fake->OwnerOpen = &OwnerOpen;
        _fake->PairSet = &PairSet;
        _fake->PairClear = &PairClear;
        _fake->RelationSet = &RelationSet;
        _fake->OwnerRelease = &OwnerRelease;
        TableField.SetValue(null, Pointer.Box(_fake, typeof(AiNative.Table*)));
        LookedField.SetValue(null, true);
    }

    private ModContext Mod()
    {
        var id = $"pairs-{Guid.NewGuid():N}"[..18];
        var dir = Path.Combine(Path.GetTempPath(), $"kiln-pairs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        var context = HostAccess.CreateContext(new ModInfo(id, id, "1", dir), (ulong)(6900 + _contexts.Count), ".");
        _contexts.Add(context);
        return context;
    }

    public void Dispose()
    {
        ModContext.CurrentMod = null;
        TableField.SetValue(null, _table);
        LookedField.SetValue(null, _looked);
        if (_fake != null) NativeMemory.Free(_fake);
        foreach (var c in _contexts) c.Retire();
        foreach (var d in _dirs)
            try { Directory.Delete(d, recursive: true); }
            catch (IOException) { }
    }

    [Fact]
    public void APairGoesToKilnNpcaiUnderTheCallingModsOwner()
    {
        Install();
        var mod = Mod();
        ModContext.CurrentMod = mod;
        Factions.RelatePair(new EntityId(10), new EntityId(20), Relation.Neutral, 30);
        Factions.RelatePair(new EntityId(10), new EntityId(21), Relation.Hostile);
        Factions.RelatePair(new EntityId(10), new EntityId(20), Relation.Game);
        Factions.ResetPairs(new EntityId(10));
        Assert.Equal($"open mod:{mod.Info.Id}", Calls[0]);
        Assert.Equal(["pair_set 7 10 20 3 30", "pair_set 7 10 21 1 0", "pair_set 7 10 20 0 0", "pair_clear 7 10"], Calls.Skip(1));
    }

    [Fact]
    public void TheCallRefusesWhatKilnNpcaiWouldAndSaysWhy()
    {
        Install();
        ModContext.CurrentMod = Mod();
        var a = new EntityId(10);
        Assert.Throws<ArgumentException>(() => Factions.RelatePair(EntityId.None, a, Relation.Neutral));
        Assert.Throws<ArgumentException>(() => Factions.RelatePair(a, EntityId.None, Relation.Neutral));
        Assert.Throws<ArgumentException>(() => Factions.RelatePair(a, a, Relation.Neutral));
        Assert.Throws<ArgumentOutOfRangeException>(() => Factions.RelatePair(a, new EntityId(20), (Relation)9));
        Assert.Throws<ArgumentOutOfRangeException>(() => Factions.RelatePair(a, new EntityId(20), Relation.Neutral, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Factions.RelatePair(a, new EntityId(20), Relation.Neutral, 86401));
        Assert.Throws<ArgumentOutOfRangeException>(() => Factions.RelatePair(a, new EntityId(20), Relation.Neutral, double.NaN));
        Assert.DoesNotContain(Calls, c => c.StartsWith("pair_set", StringComparison.Ordinal));
        // kiln.npcai's own answers: an entity not in the world, hooks off on this build
        _answer = AiNative.NotFound;
        Assert.Throws<KeyNotFoundException>(() => Factions.RelatePair(a, new EntityId(20), Relation.Neutral));
        _answer = AiNative.Unavailable;
        Assert.Throws<NotSupportedException>(() => Factions.RelatePair(a, new EntityId(20), Relation.Neutral));
        // ResetPairs of None does nothing
        Calls.Clear();
        Factions.ResetPairs(EntityId.None);
        Assert.Empty(Calls);
    }

    [Fact]
    public void APairNeedsModCodeAndKilnNpcai()
    {
        Install();
        ModContext.CurrentMod = null;
        Assert.Throws<InvalidOperationException>(() => Factions.RelatePair(new EntityId(10), new EntityId(20), Relation.Neutral));
        Assert.Throws<InvalidOperationException>(() => Factions.ResetPairs(new EntityId(10)));
        TableField.SetValue(null, Pointer.Box(null, typeof(AiNative.Table*)));
        ModContext.CurrentMod = Mod();
        Assert.ThrowsAny<NotSupportedException>(() => Factions.RelatePair(new EntityId(10), new EntityId(20), Relation.Neutral));
    }

    // A loaded mod's own thread (no mod on it) is told what 0.2.0-dev.33.23 told it: that kiln.npcai is missing, else that it is
    // off the tick; "call it from mod code" is only for code on the tick that is no mod's.
    [Fact]
    public void A_live_mods_own_thread_is_told_that_kiln_npcai_is_missing_or_that_it_is_off_the_tick()
    {
        Install();
        var live = Mod();
        var previous = Backend.Current;
        Backend.Current = new TickBackend(previous, Thread.CurrentThread);
        try
        {
            (string Api, Action Call)[] members =
            [
                ("Factions.RelatePair", () => Factions.RelatePair(new EntityId(10), new EntityId(20), Relation.Neutral, 30)),
                ("Factions.ResetPairs", () => Factions.ResetPairs(new EntityId(10))),
                ("Factions.Relate", () => Factions.Relate(Faction.Fogger, Faction.Vukah, Relation.Hostile)),
                ("Factions.Reset", () => Factions.Reset()),
            ];
            static Exception Thrown(Action call) => Record.Exception(call) ?? throw new InvalidOperationException("it did not throw");
            List<Exception> OwnThread()
            {
                var thrown = new List<Exception>();
                var flow = ModAttribution.Enter(live);
                var worker = new Thread(() => thrown.AddRange(members.Select(m => Record.Exception(m.Call)!)));
                try { worker.Start(); }
                finally { ModAttribution.Restore(flow); }
                Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
                return thrown;
            }
            Assert.All(OwnThread(), e => Assert.Equal("This must run on the tick thread; use Scheduler.Post.", Assert.IsType<InvalidOperationException>(e).Message));
            ModContext.CurrentMod = null;
            Assert.All(members, m => Assert.Equal($"{m.Api}: call it from mod code (relations belong to a mod)",
                Assert.IsType<InvalidOperationException>(Thrown(m.Call)).Message));
            TableField.SetValue(null, Pointer.Box(null, typeof(AiNative.Table*)));
            Assert.All(OwnThread(), e => Assert.Equal("kiln.npcai", Assert.IsType<KilnUnavailableException>(e).Capability));
            Assert.All(members, m => Assert.Equal("kiln.npcai", Assert.IsType<KilnUnavailableException>(Thrown(m.Call)).Capability));
            Assert.Empty(Calls);
        }
        finally { Backend.Current = previous; }
    }

    // A late call (code of a mod that already unloaded: its thread, a timer, an await) used to set and give back relations under the gone
    // mod's id (the owner a reload of the same mod gets), or, with no mod on its thread, to throw "call it from mod code".
    [Fact]
    public void A_late_call_of_an_unloaded_mod_sets_and_gives_back_nothing()
    {
        Install();
        var old = Mod();
        var calls = () => string.Join("|", Calls);
        Kiln.TestKit.LateCalls.LateCall(old, () => Factions.RelatePair(new EntityId(10), new EntityId(20), Relation.Neutral, 30), calls, refused: static _ => false);
        Kiln.TestKit.LateCalls.LateCall(old, () => Factions.ResetPairs(new EntityId(10)), calls, refused: static _ => false);
        Kiln.TestKit.LateCalls.LateCall(old, () => Factions.Relate(Faction.Fogger, Faction.Vukah, Relation.Hostile), calls, refused: static _ => false);
        Kiln.TestKit.LateCalls.LateCall(old, () => Factions.Reset(), calls, refused: static _ => false);
        Assert.Empty(Calls);
    }

    // The retired instance's own call (Kiln running the mod's code as it unloads, the instance on the thread; review3 For R6
    // B5): 0.2.0-dev.33.23 made these members' checks (the arguments, kiln.npcai loaded, the tick assertion) and then set or
    // gave back relations under the mod's id. 1.0 makes the same checks, each throwing as there, and then sets and gives back
    // nothing, logged once per member: the unload gives back the mod's relations (DECISIONS "Late calls R6", rule (b)).
    [Fact]
    public void The_retired_instances_relations_get_33_23s_checks_and_throws_and_then_set_and_give_back_nothing()
    {
        Install();
        var old = Mod();
        var previous = Backend.Current;
        var tick = new TickBackend(previous, Thread.CurrentThread);
        Backend.Current = tick;
        ModAttribution.ForgetLogged();
        try
        {
            Action[] members =
            [
                () => Factions.RelatePair(new EntityId(10), new EntityId(20), Relation.Neutral, 30),
                () => Factions.RelatePair(new EntityId(10), new EntityId(10), Relation.Neutral),
                () => Factions.ResetPairs(new EntityId(10)),
                () => Factions.Relate(Faction.Fogger, Faction.Vukah, Relation.Hostile),
                () => Factions.Relate(Faction.None, Faction.Vukah, Relation.Hostile),
                () => Factions.Reset(),
            ];
            old.Retire();
            string Try(Action call)
            {
                var outer = ModContext.CurrentMod;
                ModContext.CurrentMod = old;
                try
                {
                    call();
                    return "done";
                }
                catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
                finally { ModContext.CurrentMod = outer; }
            }
            var onTick = members.Select(Try).ToList();
            var onWorker = new List<string>();
            var worker = new Thread(() => onWorker.AddRange(members.Select(Try)));
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
            var self = $"ArgumentException: Factions.RelatePair: {new EntityId(10)} toward itself";
            const string None = "ArgumentException: Faction.None is not a faction";
            const string OffTick = "InvalidOperationException: This must run on the tick thread; use Scheduler.Post.";
            Assert.Equal(["done", self, "done", "done", None, "done"], onTick);
            Assert.Equal([OffTick, self, OffTick, OffTick, None, OffTick], onWorker);
            Assert.Empty(Calls);
            foreach (var api in new[] { "RelatePair", "ResetPairs", "Relate", "Reset" })
                Assert.Equal(1, tick.Count($"{old.Info.Id}: Factions.{api} was called after the mod unloaded, so it did nothing"));
        }
        finally { Backend.Current = previous; }
    }

    // A backend whose tick thread is the test's: Factions' tick assertion answers as on a server.
    private sealed class TickBackend(IKilnBackend inner, Thread tick) : IKilnBackend
    {
        private readonly List<string> _lines = [];
        public string Version => inner.Version;
        public bool IsTickThread => Thread.CurrentThread == tick;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) { lock (_lines) _lines.Add(text); }
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);
        public int Count(string start) { lock (_lines) return _lines.Count(l => l.StartsWith(start, StringComparison.Ordinal)); }
    }
}
