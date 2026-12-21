// SPDX-License-Identifier: MIT
// Affixes without a game: definitions and their refusals, rolls, the item calls on Kiln.Saves' real instance store (over
// its tests' fake game), a save and a restart, and the pass that keeps what is held on a wearer equal to what the wearer's
// worn and held items say, against a fake of the game (who wears what; stat changes started and ended). That a stat
// change moves the game's attribute is the lab's part (mods/tests/affix-test).
#define AFFIX_TEARDOWN
#define AFFIX_IDENTITY
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed partial class AffixTests : IDisposable
{
    /// <summary>A stat change running in the fake game: whom its program aims at (the bare id, as the real program's
    /// target), the session it was started for, and its entity's spawn stamp.</summary>
    private sealed record Run(EntityId Wearer, ulong Session, Stat Stat, double Value, ulong Serial);

    private sealed class FakeGame : AffixRuntime.IAffixGame
    {
        public readonly List<EntityId> In = [];
        public readonly Dictionary<uint, List<ItemInstanceRef>> Bags = new(), Worn = new();
        public readonly Dictionary<uint, Run> Running = new();

        /// <summary>The session of the player who has an id now (1 unless set): a player who leaves and one who gets the
        /// same entity id have different ones.</summary>
        public readonly Dictionary<uint, ulong> Sessions = new();

        /// <summary>Entities that are no stat change of Kiln's: an id the game gave to something else.</summary>
        public readonly Dictionary<uint, ulong> Others = new();

        public readonly List<string> Log = [];

        /// <summary>A revert that took a value from a session other than the one it was added to.</summary>
        public readonly List<string> RevertHits = [];

        public bool Refuse;
        public int EndCalls, DestroyedOthers;
        private uint _next = 90_000;
        private ulong _serial = 7_000;

        /// <summary>kiln.spawn's destruction is on (false: a stat change could not be ended here).</summary>
        public bool Ends = true;

        /// <summary>Ending fails now (kiln.spawn refuses the destruction): the entity stays, and its value still counts.</summary>
        public bool EndFails;

        public ulong SessionOf(EntityId e) => Sessions.GetValueOrDefault(e.Value, 1UL);

        public IReadOnlyList<ItemInstanceRef>? Carried(EntityId wearer) => Bags.GetValueOrDefault(wearer.Value);
        public IReadOnlyList<ItemInstanceRef> Acting(EntityId wearer) => Worn.GetValueOrDefault(wearer.Value) ?? [];

        private EntityId Begin(EntityId wearer, ulong session, Stat stat, double value, out ulong serial)
        {
            var e = new EntityId(_next++);
            serial = _serial++;
            Running[e.Value] = new Run(wearer, session, stat, value, serial);
            Log.Add($"start {stat.Key} {value} on {wearer}");
            return e;
        }

        /// <summary>Destroys whatever has the id now: a stat change runs its revert on whoever has its target id now.</summary>
        private bool Destroy(EntityId id)
        {
            EndCalls++;
            if ((EndFails || !Ends) && (Running.ContainsKey(id.Value) || Others.ContainsKey(id.Value)))
            {
                Log.Add("end failed");
                return false;
            }
            if (Running.Remove(id.Value, out var r))
            {
                if (In.Contains(r.Wearer) && SessionOf(r.Wearer) != r.Session)
                    RevertHits.Add($"{r.Stat.Key} {r.Value} of session {r.Session} taken from {r.Wearer} session {SessionOf(r.Wearer)}");
                Log.Add($"end {r.Stat.Key} {r.Value} on {r.Wearer}");
            }
            else if (Others.Remove(id.Value)) DestroyedOthers++;
            return true;
        }

#if AFFIX_IDENTITY
        public IReadOnlyList<EntityRef> Wearers() => In.Select(e => new EntityRef(e, SessionOf(e))).ToList();
        public bool IsAlive(EntityRef e) => In.Contains(e.Id) && SessionOf(e.Id) == e.Serial;
        public bool Exists(EntityId id) => In.Contains(id) || Running.ContainsKey(id.Value) || Others.ContainsKey(id.Value);
        public bool IsHelper(EntityRef h) => Running.TryGetValue(h.Id.Value, out var r) && r.Serial == h.Serial;
        public bool CanEnd => Ends;

        public EntityRef? Start(EntityRef wearer, Stat stat, double value)
        {
            if (Refuse) return null;
            var e = Begin(wearer.Id, wearer.Serial, stat, value, out var serial);
            return new EntityRef(e, serial);
        }

        public bool End(EntityRef helper) => Destroy(helper.Id);
#else
        public IReadOnlyList<EntityId> Wearers() => In;
        public bool Exists(EntityId helper) => Running.ContainsKey(helper.Value) || Others.ContainsKey(helper.Value);
        public bool CanEnd => Ends;

        public EntityId? Start(EntityId wearer, Stat stat, double value) => Refuse ? null : Begin(wearer, SessionOf(wearer), stat, value, out _);

        public bool End(EntityId helper) => Destroy(helper);
#endif

        /// <summary>What the game would add up to for a stat on the session that has the id now.</summary>
        public double Sum(EntityId wearer, Stat stat) =>
            Running.Values.Where(r => r.Wearer == wearer && r.Session == SessionOf(wearer) && ReferenceEquals(r.Stat, stat)).Sum(r => r.Value);
    }

    private static readonly InstanceFields Sword = Rec.Of(Rec.Sword, level: 7), Ring = Rec.Of(Rec.Ring, level: 2);
    private readonly InstanceHarness _h = new();
    private readonly FakeGame _game = new();
    private readonly EntityId _hero;
    private readonly AffixHandle _bear, _keen, _fleet;
    private readonly Func<ItemInstanceRef, int> _levelOf;

    public AffixTests()
    {
        AffixRuntime.ResetForTests();
        _levelOf = AffixRuntime.LevelOf;
        AffixRuntime.LevelOf = item => _h.World.Items.TryGetValue(item.Entity.Id.Value, out var i) ? i.Fields.Level : 0;  // no kiln.items here: the fake game's level
        _hero = _h.World.Join(Hero);
        _game.In.Add(_hero);
        _bear = Define("bear", new AffixBlock { Name = "of the Bear", Stat = Stat.Strength, Tiers = [new AffixTier { Min = 1, Max = 3 }, new AffixTier { Min = 4, Max = 8, Weight = 0.5 }] });
        _keen = Define("keen", new AffixBlock { Name = "Keen", Stat = Stat.CritChance, Stacks = false, Group = "edge", Tiers = [new AffixTier { Min = 0.02, Max = 0.05 }] });
        _fleet = Define("fleet", new AffixBlock { Name = "Fleet", Stat = Stat.MoveSpeed, Group = "edge", Tiers = [new AffixTier { Min = 0.05, Max = 0.15, Step = 0.05 }] });
    }

    public void Dispose()
    {
        AffixRuntime.LevelOf = _levelOf;
        AffixRuntime.ResetForTests();
        _h.Dispose();
        DeleteBlockFolders();  // AffixBlockTests.cs
    }

    // ---- late calls (1.0) ----
    // Each shape of out/v1-late-r3c-review/REVIEW.md, with the exact answer. The retired instance's own call (Kiln running the
    // mod's code as it unloads: T on the tick, Tw on a worker) keeps its 33.23 answer, the tick check and then Blocks.Define's
    // "must be called from live mod code" (DECISIONS 1.0, 12-21 1:53 PM). Its own thread, a timer or an await (no mod on the
    // thread under its flow: W on a worker, Wt on the tick) throws that the mod has unloaded, as it threw in 33.23 (the tick
    // check or "from a mod's code"). A boot-time author's code after its OnBoot (B on the tick, Bw on a worker) defined in
    // 33.23, so it gets handles of nothing defined and never a throw. Kiln's own call (K: no mod, no gone mod's flow) is
    // refused as before. A backend whose tick is this test's thread makes the tick checks answer as on a server.
    private const string LateFile = """{ "format": 1, "affixes": { "grim": { "name": "Grim", "stat": "strength", "tiers": [ { "min": 1, "max": 2 } ] } } }""";
    private static readonly AffixBlock Grim = new() { Name = "Grim", Stat = Stat.Strength, Tiers = [new AffixTier { Min = 1, Max = 2 }] };

    private sealed class TickBackend(IKilnBackend inner, Thread tick) : IKilnBackend
    {
        public readonly List<string> Lines = [];
        public string Version => inner.Version;
        public bool IsTickThread => Thread.CurrentThread == tick;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) { lock (Lines) Lines.Add(text); }
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);
        public int Count(string start) { lock (Lines) return Lines.Count(l => l.StartsWith(start, StringComparison.Ordinal)); }
    }

    private static T WithTick<T>(Func<TickBackend, T> body)
    {
        var previous = Backend.Current;
        var tick = new TickBackend(previous, Thread.CurrentThread);
        Backend.Current = tick;
        ModAttribution.ForgetLogged();
        try { return body(tick); }
        finally { Backend.Current = previous; }
    }

    /// <summary>What a call answered, or the exception it threw ("InvalidOperationException: ...").</summary>
    private static string Try(Func<string> call)
    {
        try { return call(); }
        catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
    }

    /// <summary>The answers of T, Tw and W, each through the kit's late-call check (nothing changed, nothing subscribed on the
    /// retired mod), and of Wt: no mod on the tick under the retired mod's flow.</summary>
    private static List<string> Retired<TState>(ModContext old, Func<string> call, Func<TState> state)
    {
        var answers = new List<string>();
        foreach (var shape in new[] { Kiln.TestKit.LateCallShapes.OnTick, Kiln.TestKit.LateCallShapes.DeadOnWorker, Kiln.TestKit.LateCallShapes.NullUnderFlow })
        {
            string? answer = null;
            Kiln.TestKit.LateCalls.LateCall(old, () => answer = Try(call), state, shape);
            answers.Add(answer!);
        }
        var before = state();
        answers.Add(Under(old, null, call));
        Assert.Equal(before, state());
        return answers;
    }

    /// <summary>The call with <paramref name="mod"/> on this thread (null: none) and <paramref name="flow"/>'s flow.</summary>
    private static string Under(ModContext? flow, ModContext? mod, Func<string> call)
    {
        var outer = TestMods.CurrentMod;
        var previous = ModAttribution.Enter(flow);
        TestMods.CurrentMod = mod;
        try { return Try(call); }
        finally
        {
            TestMods.CurrentMod = outer;
            ModAttribution.Restore(previous);
        }
    }

    /// <summary>The call on a worker thread of its own, with <paramref name="mod"/> on it (null: none) and its flow.</summary>
    private static string OnWorker(ModContext? mod, Func<string> call)
    {
        string? answer = null;
        var worker = new Thread(() => answer = Under(mod, mod, call));
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
        return answer!;
    }

    private static string Tick(string api) => $"InvalidOperationException: {api} must be called on the tick thread (use Scheduler.Post)";
    private static string HasUnloaded(string api) => $"InvalidOperationException: {api}: the mod has unloaded; it is called by code of the mod that outlived it (a thread, a timer or an await)";
    private const string NotLive = "InvalidOperationException: Blocks.Define must be called from live mod code";

    [Fact]
    public void Affixes_Define_DefinePool_and_Load_answer_each_late_shape_exactly()
    {
        WithTick(tick =>
        {
            var old = TestMods.Create("late-affix");
            var state = () => (Affixes.Find("late-affix:grim") is null, Affixes.FindPool("late-affix:grims") is null);
            var pool = new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "late-affix:grim" }] };
            Func<string> define = () => $"affix {Affixes.Define("grim", Grim).Id}";
            Func<string> definePool = () => $"pool {Affixes.DefinePool("grims", pool).Id}";
            Func<string> load = () => { var f = Affixes.Load(LateFile); return $"file {f.Affixes.Count} {f.Pools.Count}"; };
            // T, Tw, W, Wt
            Assert.Equal([NotLive, Tick("Affixes.Define"), HasUnloaded("Affixes.Define"), HasUnloaded("Affixes.Define")], Retired(old, define, state));
            Assert.Equal([NotLive, Tick("Affixes.DefinePool"), HasUnloaded("Affixes.DefinePool"), HasUnloaded("Affixes.DefinePool")], Retired(old, definePool, state));
            Assert.Equal([NotLive, Tick("Affixes.Load"), HasUnloaded("Affixes.Load"), HasUnloaded("Affixes.Load")], Retired(old, load, state));
            // the retired instance's empty file defines nothing and needs no Blocks.Define: an empty file, as in 33.23
            Assert.Equal("file 0 0", Under(old, old, () => { var f = Affixes.Load("""{ "format": 1 }"""); return $"file {f.Affixes.Count} {f.Pools.Count}"; }));
            Assert.Equal((true, true), state());
            Assert.Equal(0, old.RetiringHandlers);

            // B, Bw: handles of nothing defined, no throw, logged once per member
            var boot = TestMods.Create("boot-affix");
            boot.EndBoot();
            var bootPool = new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "boot-affix:grim" }] };
            Func<string> bootDefine = () => $"affix {Affixes.Define("grim", Grim).Id}";
            Func<string> bootDefinePool = () => $"pool {Affixes.DefinePool("grims", bootPool).Id}";
            foreach (var answer in new[] { Under(boot, boot, bootDefine), OnWorker(boot, bootDefine) }) Assert.Equal("affix boot-affix:grim", answer);
            foreach (var answer in new[] { Under(boot, boot, bootDefinePool), OnWorker(boot, bootDefinePool) }) Assert.Equal("pool boot-affix:grims", answer);
            foreach (var answer in new[] { Under(boot, boot, load), OnWorker(boot, load) }) Assert.Equal("file 0 0", answer);
            Assert.Null(Affixes.Find("boot-affix:grim"));
            Assert.Null(Affixes.FindPool("boot-affix:grims"));
            Assert.Equal(0, boot.RetiringHandlers);
            foreach (var api in new[] { "Affixes.Define", "Affixes.DefinePool", "Affixes.Load" })
                Assert.Equal(1, tick.Count($"boot-affix: {api} was called after its OnBoot returned, so it did nothing"));

            // K: Kiln's own call, refused as in 33.23 (on a worker, the tick check first)
            Assert.Equal("InvalidOperationException: Affixes.Define must be called from a mod's code (OnLoad or its handlers)", Under(null, null, define));
            Assert.Equal(Tick("Affixes.Define"), OnWorker(null, define));
            // a live mod defines, as always
            var live = TestMods.Create("live-affix");
            Assert.Equal("affix live-affix:grim", Under(live, live, () => $"affix {Affixes.Define("grim", Grim).Id}"));
            Assert.NotNull(Affixes.Find("live-affix:grim"));
            return 0;
        });
    }

    // Two routes to one affix answer the same (DECISIONS 1.0, 12-21 1:53 PM): a boot-time author's late Blocks.Define of an
    // affix or a pool defines nothing, not even in the mod's blocks, as Affixes.Define does for that caller. In 33.23 (and
    // R3c) it defined the affix. Every other shape keeps Blocks.Define's 33.23 answer: "must be called from live mod code".
    [Fact]
    public void Blocks_Define_of_an_affix_answers_each_late_shape_as_Affixes_Define()
    {
        WithTick(tick =>
        {
            var boot = TestMods.Create("boot-block-affix");
            boot.EndBoot();
            var pool = new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "boot-block-affix:grim" }] };
            Func<string> define = () => { var h = AffixBlockFace.TheBlocks.Define("grim", Grim); return $"affix {h.Id} {h.GetType().Name}"; };
            Func<string> definePool = () => { var h = AffixBlockFace.TheBlocks.Define("grims", pool); return $"pool {h.Id} {h.GetType().Name}"; };
            Func<string> generic = () => $"generic {AffixBlockFace.TheBlocks.Define<AffixBlock>("grim2", Grim).GetType().Name}";
            foreach (var answer in new[] { Under(boot, boot, define), OnWorker(boot, define) }) Assert.Equal("affix boot-block-affix:grim AffixHandle", answer);
            foreach (var answer in new[] { Under(boot, boot, definePool), OnWorker(boot, definePool) }) Assert.Equal("pool boot-block-affix:grims AffixPoolHandle", answer);
            Assert.Equal("generic AffixHandle", Under(boot, boot, generic));
            Assert.Null(Affixes.Find("boot-block-affix:grim"));
            Assert.Null(Affixes.Find("boot-block-affix:grim2"));
            Assert.Null(Affixes.FindPool("boot-block-affix:grims"));
            Assert.Null(AffixBlockFace.TheBlocks.Find("grim", "boot-block-affix"));
            Assert.Null(AffixBlockFace.TheBlocks.Find("grims", "boot-block-affix"));
            Assert.Equal(0, boot.RetiringHandlers);
            Assert.Equal(1, tick.Count("boot-block-affix: Blocks.Define was called after its OnBoot returned, so it did nothing"));
            // its pool rolls nothing and throws nothing, as Affixes.DefinePool's does
            var sword = Give(7, Sword, worn: false);
            var handle = TestMods.As(boot, () => AffixBlockFace.TheBlocks.Define("grims", pool));
            var r = As(() => handle.Roll(sword));
            Assert.Equal((false, 0), (r.Ok, r.Affixes.Count));

            // T, Tw, W, Wt and K: Blocks.Define's own refusal, as in 33.23 (it has no tick check of its own)
            var old = TestMods.Create("late-block-affix");
            var state = () => (Affixes.Find("late-block-affix:grim") is null, AffixBlockFace.TheBlocks.Find("grim", "late-block-affix") is null);
            Assert.Equal([NotLive, NotLive, NotLive, NotLive], Retired(old, define, state));
            Assert.Equal([NotLive, NotLive, NotLive, NotLive], Retired(old, definePool, state));
            Assert.Equal(NotLive, Under(null, null, define));
            return 0;
        });
    }

    // An inert handle never throws (DECISIONS 1.0, 12-21 1:53 PM): a boot-time author's late DefinePool answers a pool of
    // nothing defined, and its Roll answers not Ok, logged once, for every caller on every thread, where 33.23 rolled and R3c
    // threw "belongs to a mod instance that has unloaded" on the thread. A live mod's call on a pool whose mod really unloaded
    // keeps that documented throw.
    [Fact]
    public void A_late_pools_Roll_answers_not_Ok_and_never_throws_while_an_unloaded_mods_pool_keeps_its_throw()
    {
        WithTick(tick =>
        {
            var sword = Give(5, Sword, worn: false);
            Assert.True(As(() => Affixes.Add(sword, "bear", 1, 2)).Ok);
            var had = As(() => Affixes.Of(sword));
            var boot = TestMods.Create("boot-roll");
            boot.EndBoot();
            var late = TestMods.As(boot, () => Affixes.DefinePool("grims", new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "sword-mod:bear" }] }));
            const string why = "affix pool boot-roll:grims was not defined: the mod has unloaded (a late DefinePool defines nothing)";
            string Roll() { var r = late.Roll(sword, new Random(1), replace: true); return $"{r.Ok} {r.Affixes.Count} {r.Reason}"; }
            string RollStatic() { var r = Affixes.Roll(sword, late, new Random(1), replace: true); return $"{r.Ok} {r.Affixes.Count} {r.Reason}"; }
            var expected = $"False 0 {why}";
            Assert.Equal(expected, Under(boot, boot, Roll));      // B
            Assert.Equal(expected, OnWorker(boot, Roll));         // Bw: not even the tick check
            Assert.Equal(expected, Under(boot, null, RollStatic));   // Wt: no mod on the tick under its flow
            Assert.Equal(expected, OnWorker(null, RollStatic));   // a worker with no mod
            Assert.Equal(expected, As(Roll));                     // a live mod handed the pool
            Assert.Equal(expected, Under(null, null, Roll));      // Kiln's own
            Assert.Equal(had, As(() => Affixes.Of(sword)));       // nothing rolled, nothing written
            Assert.Equal(1, tick.Count("boot-roll: Affixes.Roll was called after its OnBoot returned, so it did nothing"));

            // a pool whose mod really unloaded: a live mod's roll keeps its 33.23 throw
            var other = TestMods.Create("roll-mod");
            var real = TestMods.As(other, () => Affixes.DefinePool("blades", new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "sword-mod:bear" }] }));
            TestMods.Retire(other);
            var e = Assert.Throws<ArgumentException>(() => As(() => real.Roll(sword, replace: true)));
            Assert.StartsWith("affix pool roll-mod:blades belongs to a mod instance that has unloaded; define it again", e.Message);
            Assert.Equal(had, As(() => Affixes.Of(sword)));
            return 0;
        });
    }

    private AffixHandle Define(string name, AffixBlock block) => TestMods.As(_h.Mod, () => Affixes.Define(name, block));
    private AffixPoolHandle Pool(string name, AffixPoolBlock block, Action? define = null)
    {
        define?.Invoke();
        return TestMods.As(_h.Mod, () => Affixes.DefinePool(name, block));
    }
    private T As<T>(Func<T> body) => TestMods.As(_h.Mod, body);

    private void Pass()
    {
        var affixed = new Dictionary<uint, (ItemInstanceRef, IReadOnlyList<RolledAffix>)>();
        foreach (var item in _h.World.Items.Values)
            if (Affixes.Of(item.Ref) is { Count: > 0 } rolls) affixed[item.Ref.Entity.Id.Value] = (item.Ref, rolls);
        AffixRuntime.Pass(_game, affixed);
    }

    private ItemInstanceRef Give(int slot, InstanceFields fields, bool worn)
    {
        var r = _h.World.Give(_hero, slot, fields);
        if (!_game.Bags.TryGetValue(_hero.Value, out var bag)) _game.Bags[_hero.Value] = bag = [];
        bag.Add(r);
        if (worn) Wear(r);
        return r;
    }

    private void Wear(ItemInstanceRef r)
    {
        if (!_game.Worn.TryGetValue(_hero.Value, out var worn)) _game.Worn[_hero.Value] = worn = [];
        if (!worn.Contains(r)) worn.Add(r);
    }

    private void TakeOff(ItemInstanceRef r) => _game.Worn.GetValueOrDefault(_hero.Value)?.Remove(r);

    /// <summary>Passes until <paramref name="done"/> holds (a retry that backs off comes within 64 passes).</summary>
    private void PassUntil(Func<bool> done, int max = 80)
    {
        for (var i = 0; i < max && !done(); i++) Pass();
    }

    // ---- definitions ----

    [Fact]
    public void DefinitionsSayWhatIsWrongByField()
    {
        static AffixTier T(double min, double max) => new() { Min = min, Max = max };
        BlockError Bad(string name, AffixBlock b) => Assert.Throws<BlockError>(() => Define(name, b));
        Assert.Null(Bad("Bad Name", new AffixBlock { Name = "x", Stat = Stat.Strength, Tiers = [T(1, 2)] }).Field);
        Assert.Equal("name", Bad("a", new AffixBlock { Name = "", Stat = Stat.Strength, Tiers = [T(1, 2)] }).Field);
        Assert.Equal("tiers", Bad("a", new AffixBlock { Name = "x", Stat = Stat.Strength, Tiers = [] }).Field);
        Assert.Equal("tiers[0]", Bad("a", new AffixBlock { Name = "x", Stat = Stat.Strength, Tiers = [T(0, 2)] }).Field);
        Assert.Equal("tiers[0]", Bad("a", new AffixBlock { Name = "x", Stat = Stat.Strength, Tiers = [T(-1, 2)] }).Field);
        Assert.Equal("tiers[1]", Bad("a", new AffixBlock { Name = "x", Stat = Stat.Strength, Tiers = [T(1, 2), T(1.5, 2)] }).Field);
        Assert.Equal("tiers[0].max", Bad("a", new AffixBlock { Name = "x", Stat = Stat.MoveSpeed, Tiers = [T(0.2, 0.1)] }).Field);
        Assert.Equal("tiers[0].step", Bad("a", new AffixBlock { Name = "x", Stat = Stat.MoveSpeed, Tiers = [new AffixTier { Min = 0.1, Max = 0.2, Step = 0 }] }).Field);
        Assert.Equal("tiers[0].weight", Bad("a", new AffixBlock { Name = "x", Stat = Stat.MoveSpeed, Tiers = [new AffixTier { Min = 0.1, Max = 0.2, Weight = -1 }] }).Field);
        Assert.Equal("tiers", Bad("a", new AffixBlock { Name = "x", Stat = Stat.MoveSpeed, Tiers = [new AffixTier { Min = 0.1, Max = 0.2, Weight = 0 }] }).Field);
        Assert.Equal("tiers", Bad("a", new AffixBlock { Name = "x", Stat = Stat.MoveSpeed, Tiers = [new AffixTier { Min = 0.1, Max = 0.2, MinItemLevel = 5 }] }).Field);
        Assert.Equal("group", Bad("a", new AffixBlock { Name = "x", Stat = Stat.Strength, Group = "", Tiers = [T(1, 2)] }).Field);
        // a curse: negative ranges are fine
        Assert.Equal("sword-mod:curse", Define("curse", new AffixBlock { Name = "Cursed", Stat = Stat.Strength, Tiers = [T(-5, -1)] }).Id);

        BlockError BadPool(AffixPoolBlock b) => Assert.Throws<BlockError>(() => Pool("p", b));
        Assert.Equal("affixes", BadPool(new AffixPoolBlock { Affixes = [] }).Field);
        Assert.Equal("affixes[0].affix", BadPool(new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "nope" }] }).Field);
        Assert.Equal("affixes[1].affix", BadPool(new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "bear" }, new AffixEntry { Affix = "sword-mod:bear" }] }).Field);
        Assert.Equal("max", BadPool(new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "bear" }], Min = 2, Max = 1 }).Field);
        Assert.Equal("max", BadPool(new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "bear" }], Max = 9 }).Field);
        Assert.Equal("items", BadPool(new AffixPoolBlock { Items = [], Affixes = [new AffixEntry { Affix = "bear" }] }).Field);
        Assert.Throws<InvalidOperationException>(() => Affixes.Define("no-mod", new AffixBlock { Name = "x", Stat = Stat.Strength, Tiers = [T(1, 2)] }));
    }

    [Fact]
    public void ADataFileDefinesTheSameShapes()
    {
        var file = As(() => Affixes.Load("""
            { "format": 1,
              "affixes": { "json-bear": { "name": "of the Bear", "stat": "strength", "tiers": [ { "min": 2, "max": 4 }, { "min": 5, "max": 9, "weight": 0.5, "minItemLevel": 20 } ], "group": "suffix" },
                           "json-ward": { "name": "Ember Ward", "stat": "resist-fire", "stacks": false, "tiers": [ { "min": 0.05, "max": 0.1, "step": 0.05 } ] } },
              "pools": { "json-blades": { "items": [ "Weapon_T1_1H_SwordEpic_01" ], "affixes": [ { "affix": "json-bear" }, { "affix": "json-ward", "weight": 2 } ], "min": 1, "max": 2 } } }
            """));
        Assert.Equal(["sword-mod:json-bear", "sword-mod:json-ward"], file.Affixes.Select(a => a.Id));
        var bear = Affixes.Find("sword-mod:json-bear")!.Block;
        Assert.Same(Stat.Strength, bear.Stat);
        Assert.Equal((2, "suffix", 20, 0.5), (bear.Tiers.Count, bear.Group, bear.Tiers[1].MinItemLevel, bear.Tiers[1].Weight));
        var ward = Affixes.Find("sword-mod:json-ward")!.Block;
        Assert.False(ward.Stacks);
        Assert.Equal(0.05, ward.Tiers[0].Step);
        var pool = Assert.Single(file.Pools).Block;
        Assert.Equal((1, 2, "Weapon_T1_1H_SwordEpic_01", 2.0), (pool.Min, pool.Max, pool.Items![0].Value, pool.Affixes[1].Weight));
        Assert.Contains("not a stat", Assert.Throws<BlockError>(() => As(() => Affixes.Load("""{ "format": 1, "affixes": { "x": { "name": "x", "stat": "strenght", "tiers": [ { "min": 1, "max": 2 } ] } } }"""))).Message);
        Assert.Equal("format", Assert.Throws<BlockError>(() => As(() => Affixes.Load("""{ "format": 2 }"""))).Field);
        Assert.Throws<BlockError>(() => As(() => Affixes.Load("""{ "format": 1, "affixs": {} }""")));  // a misspelt section is not silently nothing
    }

    [Fact]
    public void AModsUnloadTakesItsDefinitionsAndLeavesTheRolls()
    {
        var other = TestMods.Create("ring-mod");
        TestMods.As(other, () => Affixes.Define("glow", new AffixBlock { Name = "Glowing", Stat = Stat.MaxMana, Tiers = [new AffixTier { Min = 5, Max = 5 }] }));
        var ring = Give(4, Ring, worn: true);
        Assert.True(As(() => Affixes.Add(ring, "ring-mod:glow")).Ok);
        Pass();
        Assert.Equal(5, _game.Sum(_hero, Stat.MaxMana));
        TestMods.Retire(other);
        Assert.Null(Affixes.Find("ring-mod:glow"));
        Pass();
        Assert.Equal(0, _game.Sum(_hero, Stat.MaxMana));            // it does nothing while its mod is away
        Assert.Equal("ring-mod:glow", Assert.Single(Affixes.Of(ring)).Affix);   // and stays on the item
        var back = TestMods.Create("ring-mod");
        TestMods.As(back, () => Affixes.Define("glow", new AffixBlock { Name = "Glowing", Stat = Stat.MaxMana, Tiers = [new AffixTier { Min = 5, Max = 5 }] }));
        Pass();
        Assert.Equal(5, _game.Sum(_hero, Stat.MaxMana));            // the mod is back: so is the effect
    }

    // ---- one item ----

    [Fact]
    public void RollsStayInTheirRangesAndRepeatWithASeed()
    {
        var pool = Pool("blades", new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "bear" }, new AffixEntry { Affix = "keen" }, new AffixEntry { Affix = "fleet", Weight = 2 }] });
        var sword = Give(3, Sword, worn: false);
        var seen = new Dictionary<string, int>();
        for (var i = 0; i < 300; i++)
        {
            var r = As(() => Affixes.Roll(sword, pool, new Random(i), replace: true));
            var a = Assert.Single(r.Affixes);
            seen[a.Affix] = seen.GetValueOrDefault(a.Affix) + 1;
            switch (a.Affix)
            {
                case "sword-mod:bear":
                    Assert.True(a.Tier == 1 ? a.Value is >= 1 and <= 3 : a.Value is >= 4 and <= 8, a.ToString());
                    Assert.Equal(Math.Floor(a.Value), a.Value);
                    break;
                case "sword-mod:keen":
                    Assert.InRange(a.Value, 0.02, 0.05);
                    Assert.Equal(Math.Round(a.Value, 2), a.Value);
                    break;
                default:
                    Assert.Contains(a.Value, new[] { 0.05, 0.1, 0.15 });
                    break;
            }
        }
        Assert.Equal(3, seen.Count);
        Assert.True(seen["sword-mod:fleet"] > seen["sword-mod:bear"] && seen["sword-mod:fleet"] > seen["sword-mod:keen"], string.Join(", ", seen));
        Assert.Equal(As(() => Affixes.Roll(sword, pool, new Random(5), true)).Affixes, As(() => Affixes.Roll(sword, pool, new Random(5), true)).Affixes);
    }

    [Fact]
    public void ARollObeysThePoolsCountItsGroupsAndTheItemsLevel()
    {
        var sword = Give(3, Sword, worn: false);
        var two = Pool("two", new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "bear" }, new AffixEntry { Affix = "keen" }, new AffixEntry { Affix = "fleet" }], Min = 2, Max = 3 });
        for (var i = 0; i < 50; i++)
        {
            var r = As(() => Affixes.Roll(sword, two, new Random(i), replace: true));
            Assert.Equal(2, r.Affixes.Count);                                              // keen and fleet share a group: never both
            Assert.Single(r.Affixes, a => a.Affix is "sword-mod:keen" or "sword-mod:fleet");
        }
        // the sword's item level is 7: a tier that asks level 8 never rolls, however heavy; one that asks 7 does
        Define("late", new AffixBlock { Name = "Late", Stat = Stat.MaxHealth, Tiers = [new AffixTier { Min = 1, Max = 1 }, new AffixTier { Min = 100, Max = 100, MinItemLevel = 8, Weight = 1000 }] });
        var late = Pool("late-pool", new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "late" }] });
        for (var i = 0; i < 20; i++) Assert.Equal(1, Assert.Single(As(() => Affixes.Roll(sword, late, new Random(i), true)).Affixes).Value);
        Define("due", new AffixBlock { Name = "Due", Stat = Stat.MaxHealth, Tiers = [new AffixTier { Min = 1, Max = 1 }, new AffixTier { Min = 100, Max = 100, MinItemLevel = 7, Weight = 1000 }] });
        var due = Pool("due-pool", new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "due" }] });
        Assert.Contains(Enumerable.Range(0, 20), i => As(() => Affixes.Roll(sword, due, new Random(i), true)).Affixes[0] is { Tier: 2, Value: 100 });
        var none = Pool("none", new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "bear" }], Min = 0, Max = 0 });
        Assert.True(As(() => Affixes.Clear(sword)));
        var empty = As(() => Affixes.Roll(sword, none));
        Assert.True(empty.Ok);
        Assert.Empty(empty.Affixes);
    }

    [Fact]
    public void TheRulesRefuseAndBadArgumentsThrow()
    {
        var sword = Give(3, Sword, worn: false);
        var pool = Pool("blades", new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "bear" }] });
        var changes = new List<AffixesChangedEvent>();
        using var sub = Events.On<AffixesChangedEvent>(changes.Add);
        var first = As(() => pool.Roll(sword, new Random(1)));
        Assert.True(first.Ok);
        Assert.Null(first.Reason);
        var again = As(() => pool.Roll(sword));
        Assert.False(again.Ok);
        Assert.Contains("already has affixes", again.Reason);
        Assert.Equal(first.Affixes, again.Affixes);
        Assert.False(As(() => Affixes.Add(sword, "bear", 2)).Ok);                          // the same affix twice
        Assert.True(As(() => Affixes.Add(sword, "keen", 1, 0.03)).Ok);
        var group = As(() => Affixes.Add(sword, "fleet"));
        Assert.False(group.Ok);
        Assert.Contains("same group \"edge\"", group.Reason);
        Assert.Equal(2, changes.Count);                                                    // only the two that changed something
        Assert.Equal((1, 2), (changes[1].Before.Count, changes[1].Now.Count));
        Assert.Equal("+3% Crit Chance (Keen)", As(() => Affixes.Of(sword))[1].Text);

        Assert.Throws<ArgumentException>(() => As(() => Affixes.Add(sword, "no-such")));
        Assert.Throws<ArgumentException>(() => As(() => Affixes.Add(sword, "bear", 0)));
        Assert.Throws<ArgumentException>(() => As(() => Affixes.Add(sword, "bear", 3)));
        Assert.Throws<ArgumentException>(() => As(() => Affixes.Add(Give(9, Ring, false), "bear", 1, 1.5)));   // a fraction for a whole-number stat
        Assert.Throws<ArgumentException>(() => As(() => Affixes.Add(Give(10, Ring, false), "fleet", 1, 0)));
        Assert.Throws<ArgumentException>(() => As(() => Affixes.Of(ItemInstanceRef.None)));
        Assert.Throws<ArgumentException>(() => As(() => Affixes.Roll(ItemInstanceRef.None, pool)));
        Assert.Throws<ArgumentNullException>(() => Affixes.Roll(sword, null!));
        Assert.Throws<ArgumentException>(() => As(() => Affixes.Set(sword, [new RolledAffix("no-colon", "x", "strength", 1, 1)])));
        Assert.Throws<ArgumentException>(() => As(() => Affixes.Set(sword, Enumerable.Range(0, 9).Select(i => new RolledAffix($"m:a{i}", "x", "strength", 1, 1)).ToList())));
        Assert.Throws<ArgumentException>(() => As(() => Affixes.Set(sword, [new RolledAffix("m:a", "x", "strength", 1, 1), new RolledAffix("m:a", "x", "strength", 1, 2)])));

        var ring = Give(4, Ring, false);
        for (var i = 0; i < Affixes.MaxPerItem; i++)
        {
            Define($"n{i}", new AffixBlock { Name = $"N{i}", Stat = Stat.MaxMana, Tiers = [new AffixTier { Min = 1, Max = 1 }] });
            Assert.True(As(() => Affixes.Add(ring, $"n{i}")).Ok);
        }
        var full = As(() => Affixes.Add(ring, "bear"));
        Assert.False(full.Ok);
        Assert.Contains("at most 8", full.Reason);

        // a stale ref: reads say "none", writes throw (the item is gone)
        _h.World.Destroy(ring);
        Assert.Empty(As(() => Affixes.Of(ring)));
        Assert.False(As(() => Affixes.Remove(ring, "bear")));
        Assert.Throws<ArgumentException>(() => As(() => Affixes.Add(ring, "bear")));

        var gone = Pool("gone", new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "bear" }] });
        Pool("gone", new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "keen" }] });   // defined again: the old handle is not the pool any more
        Assert.Throws<ArgumentException>(() => As(() => gone.Roll(sword, replace: true)));
    }

    [Fact]
    public void TheTextSaysWhatAPlayerReads()
    {
        Assert.Equal("+5 Strength (of the Bear)", new RolledAffix("m:bear", "of the Bear", "strength", 1, 5).Text);
        Assert.Equal("-3 Max Health (Frail)", new RolledAffix("m:frail", "Frail", "max-health", 1, -3).Text);
        Assert.Equal("+5% Move Speed (Fleet)", new RolledAffix("m:fleet", "Fleet", "move-speed", 1, 0.05).Text);
        Assert.Equal("+12.5% Resist Fire (Ember Ward)", new RolledAffix("m:ward", "Ember Ward", "resist-fire", 1, 0.125).Text);
        // Stat.SprintSpeed adds metres per second (Movement_Sprint): the text says so instead of "-10%" (since 0.2.0-dev.32.37)
        Assert.Equal("-0.1 m/s Sprint Speed (Heavy)", new RolledAffix("m:heavy", "Heavy", "sprint-speed", 1, -0.1).Text);
        // the premades since 0.2.0-dev.32.37 and the game's attributes by name carry the attribute's display name and unit
        Assert.Equal("+5% Melee Critical Strike Chance (Keen)", new RolledAffix("m:keen", "Keen", "crit-chance-melee", 1, 0.05).Text);
        Assert.Equal("+1 m/s Swim Speed (Finned)", new RolledAffix("m:fin", "Finned", "Movement_SwimRun", 1, 1).Text);
        Assert.Equal("-0.2 s Mana Regeneration Delay (Eager)", new RolledAffix("m:eager", "Eager", "mana-regen-delay", 1, -200).Text);
        Assert.Equal("+3% Frost Ward (Warm)", new RolledAffix("m:warm", "Warm", "frost-ward", 1, 0.03).Text);  // a mod's own key
    }

    [Fact]
    public void TheRollsAreItemDataOfKilnsOwnAndComeBackAfterARestart()
    {
        var chest = _h.World.Chest(ChestTemplate, A);
        var sword = _h.World.Give(chest, 2, Sword);
        Assert.True(As(() => Affixes.Set(sword, [new RolledAffix("sword-mod:bear", "of the Bear", "strength", 2, 6), new RolledAffix("sword-mod:fleet", "Fleet", "move-speed", 1, 0.1)])).Ok);
        _h.Save(1);
        var bundle = _h.Bundle(1, InstanceStore.WorldPrefix + Affixes.DataMod)!;        // kept under Kiln's own owner, not a mod's
        var stored = bundle["holders"]![0]!["records"]![0]!["keys"]![Affixes.DataKey]!.ToJsonString();
        Assert.Equal("{\"Rolls\":[{\"Id\":\"sword-mod:bear\",\"Name\":\"of the Bear\",\"Stat\":\"strength\",\"Tier\":2,\"Value\":6},{\"Id\":\"sword-mod:fleet\",\"Name\":\"Fleet\",\"Stat\":\"move-speed\",\"Tier\":1,\"Value\":0.1}]}", stored);
        // what a player's game gets is that JSON: it reads back as the same affixes
        Assert.Equal(As(() => Affixes.Of(sword)), AffixRuntime.Parse(stored));
        Assert.Null(AffixRuntime.Parse("{ not json"));
        Assert.Equal(InstanceSync.Nearby, Store.Instances.KeyOf(Affixes.DataMod, Affixes.DataKey)!.Sync);   // it travels to players near the item

        _h.Restart(1, FakeInstanceWorld.Load(_h.World.SaveGame()));
        var back = _h.World.At(_h.World.HolderAt(ChestTemplate, A), 2);
        Assert.NotEqual(sword, back);
        Assert.Equal([("sword-mod:bear", 2, 6.0), ("sword-mod:fleet", 1, 0.1)], As(() => Affixes.Of(back)).Select(a => (a.Affix, a.Tier, a.Value)));
    }

    // ---- the pass ----

    [Fact]
    public void WhatIsWornActsAndWhatIsOnlyCarriedDoesNot()
    {
        var applied = new List<AffixesAppliedEvent>();
        using var sub = Events.On<AffixesAppliedEvent>(applied.Add);
        var sword = Give(3, Sword, worn: false);
        As(() => Affixes.Add(sword, "bear", 1, 3));
        Pass();
        Assert.Empty(_game.Running);                                       // in the bag
        Assert.Empty(As(() => Affixes.Active(_hero)));
        Wear(sword);
        Pass();
        Assert.Equal(3, _game.Sum(_hero, Stat.Strength));
        Assert.Equal(new ActiveAffix("sword-mod:bear", "strength", 3, sword.Entity.Id), Assert.Single(As(() => Affixes.Active(_hero))));
        Pass();
        Pass();
        Assert.Equal(["start strength 3 on " + _hero], _game.Log);          // nothing is started twice
        TakeOff(sword);
        Pass();
        Assert.Empty(_game.Running);
        Assert.Equal(["start strength 3 on " + _hero, "end strength 3 on " + _hero], _game.Log);
        Assert.Equal([1, 0], applied.Select(e => e.Now.Count));
        Assert.Equal(_hero, applied[0].Wearer);
    }

    [Fact]
    public void TwoWornItemsAddUpUnlessTheAffixDoesNotStack()
    {
        var a = Give(3, Sword, worn: true);
        var b = Give(4, Sword, worn: true);
        As(() => Affixes.Add(a, "bear", 1, 3));
        As(() => Affixes.Add(b, "bear", 2, 5));
        As(() => Affixes.Add(a, "keen", 1, 0.03));
        As(() => Affixes.Add(b, "keen", 1, 0.05));
        Pass();
        Assert.Equal(8, _game.Sum(_hero, Stat.Strength));                   // stacks: 3 + 5
        Assert.Equal(0.05, _game.Sum(_hero, Stat.CritChance), 6);           // does not: the highest
        TakeOff(b);
        Pass();
        Assert.Equal(3, _game.Sum(_hero, Stat.Strength));
        Assert.Equal(0.03, _game.Sum(_hero, Stat.CritChance), 6);           // the highest of what is still worn
    }

    [Fact]
    public void AChangedRollTheItemGoneAndTheWearerGoneAllEndWhatWasHeld()
    {
        var sword = Give(3, Sword, worn: true);
        As(() => Affixes.Add(sword, "bear", 1, 3));
        Pass();
        As(() => Affixes.Set(sword, [new RolledAffix("sword-mod:bear", "of the Bear", "strength", 2, 6)]));   // upgraded
        Pass();
        Assert.Equal(6, _game.Sum(_hero, Stat.Strength));                   // the old value ended, the new one started: never both
        Assert.Single(_game.Running);

        _h.World.Destroy(sword);                                            // trashed while worn
        _game.Bags[_hero.Value].Remove(sword);
        TakeOff(sword);
        Pass();
        Assert.Empty(_game.Running);

        var ring = Give(5, Ring, worn: true);
        As(() => Affixes.Add(ring, "bear", 1, 2));
        Pass();
        Assert.Single(_game.Running);
        _game.In.Clear();                                                   // the player left
        Pass();
        Assert.Empty(_game.Running);
        Assert.Empty(As(() => Affixes.Active(_hero)));
        Assert.Equal("end strength 2 on " + _hero, _game.Log[^1]);
    }

    [Fact]
    public void AStatChangeTheGameEndedIsStartedAgainAndOneThatCouldNotStartIsTriedAgain()
    {
        var sword = Give(3, Sword, worn: true);
        As(() => Affixes.Add(sword, "bear", 1, 3));
        _game.Refuse = true;                                                // the wearer is not in the world yet
        Pass();
        Assert.Empty(_game.Running);
        Assert.Empty(As(() => Affixes.Active(_hero)));
        _game.Refuse = false;
        Pass();
        Assert.Equal(3, _game.Sum(_hero, Stat.Strength));
        _game.Running.Clear();                                              // the game ended the entity by itself (and with it took the value back)
        Pass();
        Assert.Equal(3, _game.Sum(_hero, Stat.Strength));                   // it is held again, once
        Assert.Single(_game.Running);
        Assert.Contains(" 1 found ended by the game", AffixRuntime.Describe());
    }

    [Fact]
    public void AnUnreadableInventoryHoldsNothingAndAnotherPlayersItemIsNotMine()
    {
        var friend = _h.World.Join(new CharacterKey(0x2233445566778899, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-000000000002")));
        _game.In.Add(friend);
        var sword = Give(3, Sword, worn: true);
        As(() => Affixes.Add(sword, "bear", 1, 3));
        _game.Bags[friend.Value] = [];
        _game.Worn[friend.Value] = [sword];                                 // the game says it acts for the friend, who does not carry it
        Pass();
        Assert.Equal(3, _game.Sum(_hero, Stat.Strength));
        Assert.Equal(0, _game.Sum(friend, Stat.Strength));
        _game.Bags.Remove(_hero.Value);                                     // the hero's inventory cannot be read now (not initialized)
        Pass();
        Assert.Equal(0, _game.Sum(_hero, Stat.Strength));
    }

    // ---- review of b30f339d: teardown, a redefined affix, a pool's minimum ----

    [Fact]
    public void AStatChangeThatCouldNotBeEndedIsKeptTriedAgainAndNeverDoubled()
    {
        var sword = Give(3, Sword, worn: true);
        As(() => Affixes.Add(sword, "bear", 1, 3));
        Pass();
        Assert.Equal(3, _game.Sum(_hero, Stat.Strength));
        _game.EndFails = true;                                              // kiln.spawn refuses the destruction now
        TakeOff(sword);
        Pass();
        Assert.Equal(3, _game.Sum(_hero, Stat.Strength));                   // it still acts: the game could not end it
        Assert.Single(As(() => Affixes.Active(_hero)));                     // and Kiln says so
        Wear(sword);
        Pass();
        Assert.Equal(3, _game.Sum(_hero, Stat.Strength));                   // put on again: that change is held again, never a second one
        Assert.Single(_game.Running);
        TakeOff(sword);
        Pass();
        Pass();
        Assert.Equal(3, _game.Sum(_hero, Stat.Strength));
        _game.EndFails = false;                                             // a later try works (they come less often each time)
        PassUntil(() => _game.Running.Count == 0);
        Assert.Equal(0, _game.Sum(_hero, Stat.Strength));
        Assert.Empty(_game.Running);
        Assert.Empty(As(() => Affixes.Active(_hero)));

        // a changed roll while the old change cannot end: the new one waits, so the two never add up
        Wear(sword);
        Pass();
        _game.EndFails = true;
        As(() => Affixes.Set(sword, [new RolledAffix("sword-mod:bear", "of the Bear", "strength", 2, 6)]));
        Pass();
        Assert.Equal(3, _game.Sum(_hero, Stat.Strength));
        _game.EndFails = false;
        PassUntil(() => _game.Sum(_hero, Stat.Strength) == 6);
        Assert.Equal(6, _game.Sum(_hero, Stat.Strength));
        Assert.Single(_game.Running);

        // the wearer leaves while its change cannot end: it is still tried, until it is gone
        _game.EndFails = true;
        _game.In.Clear();
        Pass();
        Assert.Single(_game.Running);
        _game.EndFails = false;
        PassUntil(() => _game.Running.Count == 0);
        Assert.Empty(_game.Running);
    }

    [Fact]
    public void NothingStartsWhereAStatChangeCouldNotBeEnded()
    {
        _game.Ends = false;                                                 // spawn.destroy is off on this build
        var sword = Give(3, Sword, worn: true);
        As(() => Affixes.Add(sword, "bear", 1, 3));
        Pass();
        Pass();
        Assert.Empty(_game.Running);
        Assert.Empty(As(() => Affixes.Active(_hero)));
        _game.Ends = true;
        Pass();
        Assert.Equal(3, _game.Sum(_hero, Stat.Strength));
    }

    [Fact]
    public void ARollKeepsTheStatItWasRolledWithWhenItsAffixIsDefinedAgain()
    {
        var sword = Give(3, Sword, worn: true);
        As(() => Affixes.Add(sword, "bear", 1, 3));                         // +3 Strength
        Define("bear", new AffixBlock { Name = "of the Bear", Stat = Stat.MoveSpeed, Tiers = [new AffixTier { Min = 0.05, Max = 0.1 }] });   // now Move Speed
        Pass();
        Assert.Equal("+3 Strength (of the Bear)", As(() => Affixes.Of(sword))[0].Text);   // what players' games show
        Assert.Equal(3, _game.Sum(_hero, Stat.Strength));                   // is what acts
        Assert.Equal(0, _game.Sum(_hero, Stat.MoveSpeed));
        Assert.Equal("strength", Assert.Single(As(() => Affixes.Active(_hero))).Stat);

        var ring = Give(4, Ring, worn: true);
        As(() => Affixes.Add(ring, "bear", 1, 0.05));                       // a new roll takes the new meaning
        Pass();
        Assert.Equal(0.05, _game.Sum(_hero, Stat.MoveSpeed), 6);
        Assert.Equal(3, _game.Sum(_hero, Stat.Strength));

        var odd = Give(5, Ring, worn: true);                                // a stat Kiln cannot name does nothing
        As(() => Affixes.Set(odd, [new RolledAffix("sword-mod:bear", "of the Bear", "my-own-stat", 1, 2)]));
        Pass();
        Assert.Equal(2, _game.Running.Count);
    }

    [Fact]
    public void APoolThatCanNeverGiveItsMinimumIsRefusedAndOneThatCannotNowSaysWhy()
    {
        // keen and fleet share the group "edge": these three give at most two
        Assert.Equal("min", Assert.Throws<BlockError>(() => Pool("three", new AffixPoolBlock
            { Affixes = [new AffixEntry { Affix = "bear" }, new AffixEntry { Affix = "keen" }, new AffixEntry { Affix = "fleet" }], Min = 3, Max = 3 })).Field);
        Assert.Equal("min", Assert.Throws<BlockError>(() => Pool("lonely", new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "bear" }], Min = 2, Max = 2 })).Field);
        Assert.Equal("min", Assert.Throws<BlockError>(() => Pool("weightless", new AffixPoolBlock
            { Affixes = [new AffixEntry { Affix = "bear" }, new AffixEntry { Affix = "keen", Weight = 0 }], Min = 2, Max = 2 })).Field);
        // an affix whose only tier for every item level never comes up is refused where it is defined
        Assert.Equal("tiers", Assert.Throws<BlockError>(() => Define("late-only", new AffixBlock
            { Name = "x", Stat = Stat.MaxHealth, Tiers = [new AffixTier { Min = 1, Max = 1, Weight = 0 }, new AffixTier { Min = 5, Max = 5, MinItemLevel = 3 }] })).Field);

        // a pool of two that can, until one of its affixes leaves with its mod
        var other = TestMods.Create("ring-mod");
        TestMods.As(other, () => Affixes.Define("glow", new AffixBlock { Name = "Glowing", Stat = Stat.MaxMana, Tiers = [new AffixTier { Min = 5, Max = 5 }] }));
        var pair = Pool("pair", new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "bear" }, new AffixEntry { Affix = "ring-mod:glow" }], Min = 2, Max = 2 });
        var sword = Give(3, Sword, worn: false);
        var first = As(() => pair.Roll(sword, new Random(1)));
        Assert.True(first.Ok, first.Reason);
        Assert.Equal(2, first.Affixes.Count);
        TestMods.Retire(other);
        var changes = new List<AffixesChangedEvent>();
        using var sub = Events.On<AffixesChangedEvent>(changes.Add);
        var again = As(() => pair.Roll(sword, new Random(2), replace: true));
        Assert.False(again.Ok);
        Assert.Contains("at least 2", again.Reason);
        Assert.Contains("ring-mod:glow", again.Reason);
        Assert.Equal(first.Affixes, again.Affixes);                          // the item keeps what it had
        Assert.Equal(first.Affixes, As(() => Affixes.Of(sword)));
        Assert.Empty(changes);

        // two affixes defined again into one group: the pool asks two, one can roll
        var plain = Give(4, Ring, worn: false);
        var duo = Pool("duo", new AffixPoolBlock { Affixes = [new AffixEntry { Affix = "bear" }, new AffixEntry { Affix = "solo" }], Min = 2, Max = 2 },
            define: () => Define("solo", new AffixBlock { Name = "Solo", Stat = Stat.MaxHealth, Tiers = [new AffixTier { Min = 1, Max = 1 }] }));
        Define("bear", new AffixBlock { Name = "of the Bear", Stat = Stat.Strength, Group = "g", Tiers = [new AffixTier { Min = 1, Max = 3 }] });
        Define("solo", new AffixBlock { Name = "Solo", Stat = Stat.MaxHealth, Group = "g", Tiers = [new AffixTier { Min = 1, Max = 1 }] });
        var grouped = As(() => duo.Roll(plain, new Random(3)));
        Assert.False(grouped.Ok);
        Assert.Contains("share a group", grouped.Reason);
        Assert.Empty(As(() => Affixes.Of(plain)));
    }

    // ---- confirm review of b24463a4: a wearer with a stuck change, bounded cleanup, sessions and stamps ----

    [Fact]
    public void AWearerWithAChangeThatCouldNotEndGetsNoNewOneWhateverItPutsOn()
    {
        var first = Give(3, Sword, worn: true);
        As(() => Affixes.Add(first, "bear", 1, 3));
        Pass();
        _game.EndFails = true;                                              // kiln.spawn keeps refusing, though destruction is on
        TakeOff(first);
        Pass();
        for (var i = 0; i < 6; i++)                                         // distinct stacking items, one after another
        {
            var ring = Give(10 + i, Ring, worn: true);
            As(() => Affixes.Add(ring, "bear", 1, 2));
            Pass();
            TakeOff(ring);
            Pass();
        }
        var last = Give(20, Ring, worn: true);
        As(() => Affixes.Add(last, "bear", 1, 2));
        Pass();
        Assert.Equal(3, _game.Sum(_hero, Stat.Strength));                   // only the change that could not end: no new bonus
        Assert.Single(_game.Running);
#if AFFIX_IDENTITY
        Assert.Equal(1, AffixRuntime.BlockedNotes);                         // said once in kiln.log
#endif
        _game.EndFails = false;                                             // the cleanup works: then the worn ring acts
        PassUntil(() => _game.Sum(_hero, Stat.Strength) == 2);
        Assert.Equal(2, _game.Sum(_hero, Stat.Strength));
        Assert.Single(_game.Running);
    }

    [Fact]
    public void TheRetriesOfAChangeThatCouldNotEndBackOff()
    {
        var first = Give(3, Sword, worn: true);
        As(() => Affixes.Add(first, "bear", 1, 3));
        Pass();
        _game.EndFails = true;
        TakeOff(first);
        for (var i = 0; i < 200; i++)                                       // 200 passes, a new item worn at each
        {
            var ring = Give(100 + i, Ring, worn: true);
            As(() => Affixes.Add(ring, "bear", 1, 2));
            Pass();
            TakeOff(ring);
        }
        Assert.True(_game.Running.Count <= 1, $"{_game.Running.Count} stat changes running");
        Assert.True(_game.EndCalls <= 12, $"{_game.EndCalls} tries to end in 200 passes");   // after 2, 4, ... 64 passes
    }

    [Fact]
    public void TooManyChangesThatCouldNotEndStopNewOnesForEveryone()
    {
        var wearers = new List<EntityId>();
        for (var k = 0; k < 70; k++)
        {
            var w = new EntityId(500 + (uint)k);
            var item = _h.World.Give(_hero, 200 + k, Ring);
            As(() => Affixes.Add(item, "bear", 1, 1));
            _game.In.Add(w);
            _game.Bags[w.Value] = [item];
            _game.Worn[w.Value] = [item];
            wearers.Add(w);
        }
        Pass();
        Assert.Equal(70, _game.Running.Count);
        _game.EndFails = true;
        foreach (var w in wearers) _game.Worn[w.Value] = [];               // all take theirs off; none can be ended
        Pass();
        var late = new EntityId(900);
        var latest = _h.World.Give(_hero, 300, Ring);
        As(() => Affixes.Add(latest, "bear", 1, 4));
        _game.In.Add(late);
        _game.Bags[late.Value] = [latest];
        _game.Worn[late.Value] = [latest];
        Pass();
        Pass();
        Assert.Equal(0, _game.Sum(late, Stat.Strength));                    // 70 could not end: nobody gets a new one
        Assert.Equal(70, _game.Running.Count);
#if AFFIX_IDENTITY
        Assert.Equal(1, AffixRuntime.CapNotes);                             // one error line
#endif
        _game.EndFails = false;
        PassUntil(() => _game.Sum(late, Stat.Strength) == 4);
        Assert.Equal(4, _game.Sum(late, Stat.Strength));
        Assert.Single(_game.Running);
    }

    [Fact]
    public void AChangeOfAWearerWhoLeftNeverReachesWhoeverHasItsIdNow()
    {
        var ring = Give(4, Ring, worn: true);
        As(() => Affixes.Add(ring, "keen", 1, 0.05));                       // does not stack
        Pass();
        Assert.Equal(0.05, _game.Sum(_hero, Stat.CritChance), 6);
        _game.EndFails = true;
        // the player leaves, and before the next pass another one gets the same entity id, wearing the same affix and value
        _game.Sessions[_hero.Value] = 2;
        var theirs = _h.World.Give(_hero, 5, Ring);
        As(() => Affixes.Add(theirs, "keen", 1, 0.05));
        _game.Bags[_hero.Value] = [theirs];
        _game.Worn[_hero.Value] = [theirs];
        Pass();
        Assert.Equal(0.05, _game.Sum(_hero, Stat.CritChance), 6);           // the newcomer's own change acts on the newcomer
        Assert.Contains(_game.Running.Values, r => r.Session == 2);
        _game.EndFails = false;
        for (var i = 0; i < 100; i++) Pass();
        Assert.Empty(_game.RevertHits);                                     // the first one's change never took its value from the newcomer
        Assert.Contains(_game.Running.Values, r => r.Session == 1);         // it waits while the id is the newcomer's
        _game.In.Clear();                                                   // the newcomer leaves too: the id is free
        PassUntil(() => _game.Running.Count == 0);
        Assert.Empty(_game.Running);
        Assert.Empty(_game.RevertHits);
    }

    [Fact]
    public void AnIdTheGameGaveToSomethingElseIsNeverTakenForAStatChange()
    {
        var sword = Give(3, Sword, worn: true);
        As(() => Affixes.Add(sword, "bear", 1, 3));
        Pass();
        var helper = Assert.Single(_game.Running.Keys);
        _game.EndFails = true;
        TakeOff(sword);
        Pass();                                                             // it could not be ended
        _game.Running.Remove(helper);                                       // then the game ended it by itself,
        _game.Others[helper] = 777;                                         // and an unrelated entity got its id
        _game.EndFails = false;
        for (var i = 0; i < 100; i++) Pass();
        Assert.Equal(0, _game.DestroyedOthers);
        Assert.Empty(As(() => Affixes.Active(_hero)));

        Wear(sword);                                                        // a held change whose id goes to something else
        Pass();
        var second = Assert.Single(_game.Running.Keys);
        _game.Running.Remove(second);
        _game.Others[second] = 778;
        Pass();
        Assert.Equal(0, _game.DestroyedOthers);
        Assert.Equal(3, _game.Sum(_hero, Stat.Strength));                   // counted as ended by the game: started again, once
        Assert.Single(_game.Running);
        TakeOff(sword);
        Pass();
        Assert.Equal(0, _game.DestroyedOthers);
        Assert.Empty(_game.Running);
    }
}
