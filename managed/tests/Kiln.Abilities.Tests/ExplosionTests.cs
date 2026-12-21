// SPDX-License-Identifier: MIT
// Explosions.Explode and Terrain.Damage (0.2.0-dev.32.37) on a fake game (IExplosionWorld): the carrier chosen for a look
// and a radius, the configs written (Damage1 always: the no-item trap; the vanilla crater off; the friend filter; the
// look-only wait), the exact program's variables, the per-mod per-step budget and its queue, the zone check over the
// crater's sphere (the actor a player or unowned), and the game's answers mapped to refusals.
using Kiln;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class ExplosionTests
{
    [Fact]
    public void TerrainObservationFailureDoesNotDisableFutureWorlds()
    {
        long session = 1;
        var attempts = 0;
        var tracker = new TerrainAnswerTracker(() => session, () => ++attempts > 1);
        Assert.True(tracker.Arm());  // unobserved, do not delay
        Assert.True(tracker.Wait(new EntityId(50), TimeSpan.FromSeconds(10)).IsCompletedSuccessfully);
        session++;
        Assert.False(tracker.Arm());
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task TerrainInterestAndRepliesCannotCrossHostedWorlds()
    {
        long session = 1;
        var tracker = new TerrainAnswerTracker(() => session, () => true);
        Assert.False(tracker.Arm());
        tracker.NoteInterest(true);
        Assert.True(tracker.Arm());
        var impact = new EntityId(50);
        var old = tracker.Wait(impact, TimeSpan.FromSeconds(10));
        session++;
        Assert.False(tracker.Wants);
        Assert.False(tracker.Arm());
        tracker.NoteInterest(true);
        var current = tracker.Wait(impact, TimeSpan.FromSeconds(10));
        tracker.Deliver(impact, 0, 1);
        Assert.Equal(new TerrainAnswer(0, 1), await current);
        Assert.False(old.IsCompleted);
        tracker.Tick();
        Assert.True(old.IsCompleted);
        Assert.Null(await old);
    }

    [Fact]
    public async Task ReusedImpactNeverOrphansAWaiterOrAttributesAnAmbiguousAnswer()
    {
        var tracker = new TerrainAnswerTracker(() => 1, () => true);
        var impact = new EntityId(50);
        var first = tracker.Wait(impact, TimeSpan.FromSeconds(10));
        var second = tracker.Wait(impact, TimeSpan.FromSeconds(10));
        tracker.Deliver(impact, 0, 1);
        Assert.True(first.IsCompleted && second.IsCompleted);
        Assert.Null(await first);
        Assert.Null(await second);
    }

    [Fact]
    public async Task RetiringOneModReleasesOnlyItsTerrainConfirmations()
    {
        var tracker = new TerrainAnswerTracker(() => 1, () => true);
        var owner = new object();
        var other = new object();
        var timeout = TimeSpan.FromSeconds(10);
        var first = tracker.Wait(new EntityId(50), timeout, owner);
        var second = tracker.Wait(new EntityId(51), timeout, other);
        tracker.Forget(owner);
        Assert.True(first.IsCompleted);
        Assert.Null(await first);
        Assert.False(second.IsCompleted);
        var replacement = tracker.Wait(new EntityId(50), timeout, other);
        tracker.Deliver(new EntityId(50), 0, 1);
        tracker.Deliver(new EntityId(51), 0, 1);
        Assert.Null(await replacement);
        Assert.Equal(new TerrainAnswer(0, 1), await second);
    }

    internal sealed class FakeWorld : IExplosionWorld
    {
        public long Session { get; set; } = 1;
        public ulong Serial = 10;
        public ulong OwnerSerial(EntityId owner) => Serial;
        public Task<bool?>? Loading;
        public ulong StepNow = 100;
        public string? Off;
        public readonly List<TaskCompletionSource> Ticks = [];
        public readonly Dictionary<string, Guid> Templates = new(StringComparer.Ordinal);
        public readonly List<(Guid Template, WorldPosition At, EntityId Root, ImpactConfigs Configs)> Impacts = [];
        public readonly List<(Guid Program, WorldPosition At, EntityId Root, ImpactConfigs Configs)> Programs = [];
        public readonly List<(EntityId Actor, WorldPosition Center, double Radius)> ZoneAsks = [];
        public readonly List<(EntityId Impact, int Steps)> Exempts = [];
        public readonly List<(WorldPosition Center, double Radius)> Kept = [];
        public readonly List<(WorldPosition Center, double Radius)> Loads = [];
        public readonly List<string> Log = [];  // the order of the world's steps
        public uint DenyingZone;
        public bool ZonesOn = true;
        public bool? Loaded = true;
        public TerrainAnswer? Answer = new(0, 1);
        public string? ProgramMissing;
        public bool MapsEnums = true;
        private uint _next = 5000;

        public FakeWorld()
        {
            foreach (var c in ExplosionCore.Carriers) Templates[c.Name] = Guid.NewGuid();
            Templates[ExplosionCore.TerraformTemplate] = Guid.NewGuid();
        }

        public string? Unavailable() => Off;
        public ulong Step => StepNow;

        public Task NextTick()
        {
            var t = new TaskCompletionSource(TaskCreationOptions.None);
            Ticks.Add(t);
            return t.Task;
        }

        /// <summary>The next server step: every waiter continues (synchronously, in order).</summary>
        public void Advance()
        {
            StepNow++;
            var ticks = Ticks.ToArray();
            Ticks.Clear();
            foreach (var t in ticks) t.SetResult();
        }

        public Guid? Template(string name) => Templates.TryGetValue(name, out var g) ? g : null;
        public int Registrations;
        public string? EnsureProgram(bool guarded) { Registrations++; return ProgramMissing; }

        // ExplosionSpec.Blockable (33.x): why the path's guard input is missing (null: there)
        public string? GuardExactMissing, GuardCarrierMissing, LookMissing;
        public readonly List<(ExplosionPath Path, string? Carrier)> GuardAsks = [];

        public string? GuardInput(ExplosionPath path, Guid? template, bool crater = false)
        {
            GuardAsks.Add((path, template is null ? null : Templates.Single(t => t.Value == template).Key));
            Log.Add("guard");
            return path == ExplosionPath.Exact ? GuardExactMissing ?? (template is null ? null : LookMissing) : GuardCarrierMissing;
        }

        public (EntityId Entity, string? Error) RunImpact(Guid template, WorldPosition at, EntityId root, ImpactConfigs configs)
        {
            Impacts.Add((template, at, root, configs));
            Log.Add("impact");
            return (new EntityId(_next++), null);
        }

        public (EntityId Entity, string? Error) RunProgram(Guid program, WorldPosition at, EntityId root, ImpactConfigs configs)
        {
            Programs.Add((program, at, root, configs));
            return (new EntityId(_next++), null);
        }

        // invented numbers: the engine must write what the world maps, never its own
        public uint? PushBackRaw(PushBack value) => MapsEnums ? 40u + (uint)value : null;
        public uint? ReactionRaw(HitReaction value) => MapsEnums ? 60u + (uint)value : null;
        public uint? EditRaw(TerrainEdit value) => MapsEnums ? 80u + (uint)value : null;

        public bool ZonesHere => ZonesOn;

        public uint ZoneDenies(EntityId actor, WorldPosition center, double radius)
        {
            ZoneAsks.Add((actor, center, radius));
            Log.Add("zones");
            return DenyingZone;
        }

        public string? Exempt(EntityId impact, int steps)
        {
            Exempts.Add((impact, steps));
            Log.Add(steps > 0 ? "exempt" : "exempt end");
            return null;
        }

        public Task<bool?> Load(WorldPosition center, double radius, TimeSpan timeout)
        {
            Loads.Add((center, radius));
            Log.Add("load");
            return Loading ?? Task.FromResult(Loaded);
        }

        public string? Keep(WorldPosition center, double radius)
        {
            Kept.Add((center, radius));
            Log.Add("keep");
            return null;
        }

        public bool AnswersOn = true;
        public bool ArmAnswers()
        {
            var was = AnswersOn;
            AnswersOn = true;
            return was;
        }

        Task<TerrainAnswer?> IExplosionWorld.Answer(object owner, EntityId impact, TimeSpan timeout)
        {
            Log.Add("answer");
            return Task.FromResult(Answer);
        }
    }

    [Theory]
    [InlineData(null, 0UL)]
    [InlineData(false, 20UL)]
    [InlineData(true, 20UL)]
    public async Task AQueuedBlastCannotUseTheNextOccupantOfAPlayerSlot(bool? choice, ulong next)
    {
        var core = Core();
        for (var i = 0; i < Explosions.ExplosionsPerTick; ++i)
            await core.Explode("mod", At, new ExplosionSpec());
        var queued = core.Explode("mod", At, new ExplosionSpec { ExactRadius = true, Blockable = choice, Owner = new EntityId(7) });
        _w.Serial = next;
        _w.Advance();
        Assert.Equal(TerrainRefusal.Failed, (await queued).Refusal);
        Assert.Empty(_w.Programs);
        Assert.Equal(Explosions.ExplosionsPerTick, _w.Impacts.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACraterCannotBorrowANewPlayersPermissionsDuringAWait(bool loading)
    {
        var core = Core();
        var loaded = new TaskCompletionSource<bool?>();
        if (loading) _w.Loading = loaded.Task;
        else _w.AnswersOn = false;
        var spec = new ExplosionSpec { Blockable = true, Terrain = new TerrainBlast(1, TerrainStrength.Tnt), Owner = new EntityId(7) };
        var pending = core.Explode("mod", At, spec);
        Assert.Single(_w.Impacts);
        _w.Serial++;
        if (loading) loaded.SetResult(true);
        else _w.Advance();
        var result = await pending;
        Assert.True(result.Exploded);
        Assert.Equal(TerrainRefusal.Failed, result.Terrain!.Refusal);
        Assert.Single(_w.Impacts);
        Assert.Empty(_w.Kept);
    }

    private sealed class OwnerSerials : IEntitySerialSource
    {
        public readonly Dictionary<uint, ulong> Live = [];
        public bool TryGetSerial(EntityId entity, out ulong serial) => Live.TryGetValue(entity.Value, out serial);
    }

    // An entity loaded from the save that Kiln did not spawn exists without a spawn stamp (EntityRef serial 0). Waiting
    // must check that it still exists, as EntityRef.IsAlive does, not refuse every queued, loading or arming blast it owns.
    [Fact]
    public void AnOwnerWithoutASpawnStampIsCheckedForExistenceAfterAWait()
    {
        using var kiln = new Kiln.TestKit.KilnHarness();
        var old = IdentitySources.Entities;
        var serials = new OwnerSerials();
        IdentitySources.Entities = serials;
        try
        {
            var world = ExplosionWorld.Instance;
            var owner = new EntityId(0x9000);
            serials.Live[owner.Value] = 0;
            var unstamped = kiln.Run(() => world.OwnerSerial(owner));
            Assert.NotEqual(0UL, unstamped);
            Assert.Equal(unstamped, kiln.Run(() => world.OwnerSerial(owner)));
            serials.Live[owner.Value] = IdentitySources.Stamp(EntitySourceOrder.Spawn, 77);  // the id now holds a stamped spawn
            Assert.NotEqual(unstamped, kiln.Run(() => world.OwnerSerial(owner)));
            serials.Live.Remove(owner.Value);
            Assert.Equal(0UL, kiln.Run(() => world.OwnerSerial(owner)));
        }
        finally
        {
            IdentitySources.Entities = old;
        }
    }

    [Theory]
    [InlineData(ExplosionCore.Unstamped, true)]
    [InlineData(0UL, false)]
    public async Task AnUnstampedOwnerKeepsItsQueuedBlastAndArmedCrater(ulong serial, bool runs)
    {
        var core = Core();
        _w.Serial = serial;
        for (var i = 0; i < Explosions.ExplosionsPerTick; ++i)
            await core.Explode("mod", At, new ExplosionSpec());
        var queued = core.Explode("mod", At, new ExplosionSpec { ExactRadius = true, Owner = new EntityId(0x9000) });
        _w.Advance();
        Assert.Equal(runs, (await queued).Exploded);
        _w.AnswersOn = false;
        var crater = core.Damage("other", At, 1, TerrainStrength.Tnt, new TerrainDamageOptions { Owner = new EntityId(0x9000) });
        _w.Advance();
        Assert.Equal(runs, (await crater).Ran);
    }

    private const ulong Incarnation41 = 0x4000_0007_0000_0029, Incarnation42 = 0x4000_0007_0000_002A, Spawned = 0x3000_0000_0000_004D;

    // 1.0 review (v1-entityref-alive R1): an owner the save loaded is known by kiln.world's incarnation (its EntityRef serial).
    // When kiln.world has no answer at one of the two looks (its ledger busy through every try, or it forgot the id), the
    // owner reads Unstamped there: that tells nothing, as EntityRef.IsAlive answers then, so the queued blast and the crater
    // still run (before, both were refused as "the original owner could not be verified"). Another incarnation, a spawn
    // stamp, or no owner at all still refuse.
    [Theory]
    [InlineData(Incarnation41, ExplosionCore.Unstamped, true)]
    [InlineData(ExplosionCore.Unstamped, Incarnation41, true)]
    [InlineData(Incarnation41, Incarnation41, true)]
    [InlineData(Incarnation41, Incarnation42, false)]
    [InlineData(Incarnation41, Spawned, false)]
    [InlineData(Spawned, ExplosionCore.Unstamped, false)]
    [InlineData(Incarnation41, 0UL, false)]
    public async Task AWaitingBlastOfAnOwnerKnownByItsIncarnationRunsWhileKilnWorldHasNoAnswer(ulong captured, ulong after, bool runs)
    {
        var core = Core();
        for (var i = 0; i < Explosions.ExplosionsPerTick; ++i)
            await core.Explode("mod", At, new ExplosionSpec());
        _w.Serial = captured;
        var queued = core.Explode("mod", At, new ExplosionSpec { ExactRadius = true, Owner = new EntityId(0x9000) });
        _w.Serial = after;
        _w.Advance();
        Assert.Equal(runs, (await queued).Exploded);
        _w.AnswersOn = false;
        _w.Serial = captured;
        var crater = core.Damage("other", At, 1, TerrainStrength.Tnt, new TerrainDamageOptions { Owner = new EntityId(0x9000) });
        _w.Serial = after;
        _w.Advance();
        Assert.Equal(runs, (await crater).Ran);
    }

    [Theory]
    [InlineData(10UL, true)]
    [InlineData(11UL, false)]
    [InlineData(0UL, false)]
    public async Task AQueuedTerrainBlastChecksTheOwnerBeforeAskingZones(ulong next, bool same)
    {
        var core = Core();
        for (var i = 0; i < Explosions.TerrainBlastsPerTick; ++i)
            await core.Damage("mod", At, 1, TerrainStrength.Tnt, new TerrainDamageOptions());
        _w.ZoneAsks.Clear();
        var pending = core.Damage("mod", At, 1, TerrainStrength.Tnt, new TerrainDamageOptions { Owner = new EntityId(7) });
        _w.Serial = next;
        _w.Advance();
        Assert.Equal(same, (await pending).Ran);
        Assert.Equal(same ? 1 : 0, _w.ZoneAsks.Count);
    }

    private static readonly WorldPosition At = new(100, 50, -20);
    private readonly FakeWorld _w = new();
    private ExplosionCore Core() => new(_w) { Budget = new ExplosionBudget() };

    // ------------------------------------------------------------------------------------ carriers and paths --------

    [Fact]
    public void EveryLookButNoneHasACarrierAndAName()
    {
        foreach (var look in Enum.GetValues<ExplosionLook>())
        {
            Assert.False(string.IsNullOrWhiteSpace(look.DisplayName()));
            if (look == ExplosionLook.None) Assert.Null(ExplosionCore.Pick(look, 3f));
            else Assert.NotNull(ExplosionCore.Pick(look, 3f));
        }
        Assert.All(ExplosionCore.Carriers, c => Assert.StartsWith("Explosion_", c.Name));
    }

    [Theory]
    [InlineData(ExplosionLook.Tnt, 0.5f, "Explosion_Player_Tool_TNT_T1", 2.5f)]
    [InlineData(ExplosionLook.Tnt, 2.9f, "Explosion_Player_Tool_TNT_T3", 3.0f)]
    [InlineData(ExplosionLook.Tnt, 8f, "Explosion_Player_Tool_TNT_T4", 3.5f)]
    [InlineData(ExplosionLook.Fireball, 4.0f, "Explosion_Player_Spell_Fireball_3", 3.8f)]
    [InlineData(ExplosionLook.Fireball, 6f, "Explosion_Player_Spell_Fireball_7", 6.2f)]
    [InlineData(ExplosionLook.IceBolt, 2.0f, "Explosion_Player_Spell_IceBolt_4", 1.9f)]
    [InlineData(ExplosionLook.Barrel, 1f, "Explosion_Prop_Explosive_Barrel_Explosion", 5f)]
    [InlineData(ExplosionLook.BombCrate, 8f, "Explosion_Player_SmallBombCrate_StartcaveOnly", 8f)]
    public void TheClosestCarrierOfTheLookIsPicked(ExplosionLook look, float radius, string template, float hit)
    {
        var c = ExplosionCore.Pick(look, radius)!;
        Assert.Equal(template, c.Name);
        Assert.Equal(hit, c.Radius);
        Assert.Equal((template, hit), Explosions.CarrierFor(look, radius));
    }

    [Fact]
    public void ExactRadiusHittingTheOwnerOrNoLookMakeAnExactBlast()
    {
        Assert.Equal(ExplosionPath.Carrier, ExplosionCore.PathOf(new ExplosionSpec()));
        Assert.Equal(ExplosionPath.Exact, ExplosionCore.PathOf(new ExplosionSpec { ExactRadius = true }));
        Assert.Equal(ExplosionPath.Exact, ExplosionCore.PathOf(new ExplosionSpec { HitsOwner = true }));
        Assert.Equal(ExplosionPath.Exact, ExplosionCore.PathOf(new ExplosionSpec { Look = ExplosionLook.None }));
    }

    // ------------------------------------------------------------------------------------ configs -------------------

    [Fact]
    public void ACarrierAlwaysGetsDamageAndLosesItsOwnCrater()
    {
        var core = Core();
        var tnt = ExplosionCore.Pick(ExplosionLook.Tnt, 2.5f)!;
        var cfg = core.CarrierConfigs(new ExplosionSpec(), tnt);
        // the no-item trap: the game's TNT template has no damage of its own, so Kiln always writes one
        Assert.Equal(ExplosionSpec.DefaultDamage, Assert.IsType<DamageSetup>(cfg["Damage1"]));
        Assert.True(ExplosionSpec.DefaultDamage.Total > 0);
        Assert.Equal(Guid.Empty, cfg["SpawnTemplate_Pre"]);
        Assert.Equal(35f, cfg["NoiseRange"]);
        Assert.Equal(40 + (int)PushBack.Small, cfg["PushBackStrength"]);
        Assert.Equal(60 + (int)HitReaction.Medium, cfg["hitReactionType"]);
        // no owner, no faction: the game's friend filter would let nothing through (lab 12-11), so it is off
        Assert.Equal(false, cfg[ExplosionCore.FriendFilterKey]);
        // with an owner, TNT spares the owner's friends by itself
        Assert.False(core.CarrierConfigs(new ExplosionSpec { Owner = new EntityId(3) }, tnt).ContainsKey(ExplosionCore.FriendFilterKey));
        Assert.False(cfg.ContainsKey("DebuffType"));
        // a harmless blast is said explicitly
        var none = core.CarrierConfigs(new ExplosionSpec { Damage = default }, tnt);
        Assert.Equal(default(DamageSetup), none["Damage1"]);
        // a Fireball has no crater child to switch off
        Assert.False(core.CarrierConfigs(new ExplosionSpec(), ExplosionCore.Pick(ExplosionLook.Fireball, 3f)!).ContainsKey("SpawnTemplate_Pre"));
    }

    [Fact]
    public void TheFriendFilterFollowsTargets()
    {
        var core = Core();
        var tnt = ExplosionCore.Pick(ExplosionLook.Tnt, 2.5f)!;
        var barrel = ExplosionCore.Pick(ExplosionLook.Barrel, 5f)!;
        var owner = new EntityId(3);
        Assert.Equal(false, core.CarrierConfigs(new ExplosionSpec { Owner = owner, Targets = ExplosionTargets.Everyone }, tnt)[ExplosionCore.FriendFilterKey]);
        // a barrel's own data hits friends: an owner's NotFriends turns the filter back on
        Assert.Equal(true, core.CarrierConfigs(new ExplosionSpec { Owner = owner }, barrel)[ExplosionCore.FriendFilterKey]);
        Assert.Equal(false, core.CarrierConfigs(new ExplosionSpec { Owner = owner, Targets = ExplosionTargets.Everyone }, barrel)[ExplosionCore.FriendFilterKey]);
        Assert.Equal(false, core.CarrierConfigs(new ExplosionSpec(), barrel)[ExplosionCore.FriendFilterKey]);  // unowned: no friends
    }

    [Fact]
    public void A_debuff_by_the_games_buff_id_is_its_hashed_reference()
    {
        // GameBuffs.Ids.Burning_25e2886a: the game's applyBuff hashes the reference back to the id (as ApplyBuffById)
        BuffId burning = 0x25e2886au;
        var tnt = ExplosionCore.Pick(ExplosionLook.Tnt, 2.5f)!;
        var spec = new ExplosionSpec { DebuffId = burning, DebuffDuration = TimeSpan.FromSeconds(3) };
        var cfg = Core().CarrierConfigs(spec, tnt);
        Assert.Equal(Abilities.BuffRefOf(burning.Value), cfg["DebuffType"]);
        Assert.Equal(burning, BuffId.Of((Guid)cfg["DebuffType"]!));
        Assert.Equal(true, Core().ProgramConfigs(spec)["HasDebuff"]);
        Assert.Equal(TimeSpan.FromSeconds(3), Core().ProgramConfigs(spec)["DebuffDuration"]);
        try
        {
            GameBuffTypes.Override = id => new GameBuffTypes.Facts(id == burning.Value, false);
            ExplosionCore.Validate(spec);
            var unknown = Assert.Throws<ArgumentException>(() => ExplosionCore.Validate(new ExplosionSpec { DebuffId = new BuffId(0x12345678) }));
            Assert.Contains("0x12345678 is not in the game's buff table", unknown.Message);
            Assert.Throws<ArgumentException>(() => ExplosionCore.Validate(new ExplosionSpec { DebuffId = BuffId.None }));
            Assert.Throws<ArgumentException>(() => ExplosionCore.Validate(spec with { Debuff = Guid.NewGuid() }));
            GameBuffTypes.Override = _ => null;  // the table can't be read: the game decides
            ExplosionCore.Validate(new ExplosionSpec { DebuffId = new BuffId(0x12345678) });
        }
        finally
        {
            GameBuffTypes.Override = null;
        }
    }

    [Fact]
    public void DebuffAndUnmappedEnums()
    {
        var buff = Guid.NewGuid();
        var tnt = ExplosionCore.Pick(ExplosionLook.Tnt, 2.5f)!;
        var cfg = Core().CarrierConfigs(new ExplosionSpec { Debuff = buff, DebuffDuration = TimeSpan.FromSeconds(4) }, tnt);
        Assert.Equal(buff, cfg["DebuffType"]);
        Assert.Equal(TimeSpan.FromSeconds(4), cfg["DebuffDuration"]);
        Assert.False(Core().CarrierConfigs(new ExplosionSpec { Debuff = buff }, tnt).ContainsKey("DebuffDuration"));
        _w.MapsEnums = false;  // a build whose kiln.types cannot name them: the template's own values stay
        var kept = Core().CarrierConfigs(new ExplosionSpec(), tnt);
        Assert.False(kept.ContainsKey("PushBackStrength"));
        Assert.False(kept.ContainsKey("hitReactionType"));
    }

    [Fact]
    public void ALookOnlyCarrierNeverReachesItsHits()
    {
        var cfg = Core().LookConfigs(ExplosionCore.Pick(ExplosionLook.Barrel, 5f)!);
        Assert.Equal(ExplosionCore.LookOnlyWait, cfg["WaitTime"]);
        Assert.True(ExplosionCore.LookOnlyWait > TimeSpan.FromSeconds(3));  // past every carrier's life
        Assert.Equal(default(DamageSetup), cfg["Damage1"]);
        Assert.Equal(0f, cfg["NoiseRange"]);
        Assert.Equal(40 + (int)PushBack.None, cfg["PushBackStrength"]);
        Assert.Equal(Guid.Empty, cfg["SpawnTemplate_Pre"]);
    }

    [Fact]
    public void TheExactProgramGetsEveryValueByName()
    {
        var owner = new EntityId(3);
        var cfg = Core().ProgramConfigs(new ExplosionSpec { Radius = 4.25f, Owner = owner, Targets = ExplosionTargets.Everyone, HitsOwner = true });
        Assert.Equal(4.25f, cfg["Radius"]);
        Assert.Equal(true, cfg["HasOwner"]);
        Assert.Equal(false, cfg["SkipFriends"]);
        Assert.Equal(true, cfg["HitsOwner"]);
        Assert.Equal(false, cfg["HasDebuff"]);
        Assert.Equal(ExplosionSpec.DefaultDamage, cfg["Damage1"]);
        var unowned = Core().ProgramConfigs(new ExplosionSpec());
        Assert.Equal(false, unowned["HasOwner"]);
        Assert.Equal(true, unowned["SkipFriends"]);
    }

    [Fact]
    public void TheTerrainBlastWritesRadiusStrengthAndKind()
    {
        var cfg = ExplosionCore.TerrainConfigs(3.5f, TerrainStrength.Barrel, 81);
        Assert.Equal(3.5f, cfg["RangeTerraforming"]);
        Assert.Equal(81, cfg["TerraformingType"]);
        var bytes = Assert.IsType<byte[]>(cfg["DamageTerraformingSetup"]);
        Assert.Equal(20, bytes.Length);
        Assert.Equal(6000, BitConverter.ToInt32(bytes, 0));
        Assert.Equal(5500, BitConverter.ToInt32(bytes, 4));
        Assert.Equal(5000, BitConverter.ToInt32(bytes, 8));
        Assert.Equal(4500, BitConverter.ToInt32(bytes, 12));
        Assert.Equal(100, BitConverter.ToInt32(bytes, 16));
        Assert.Equal(new TerrainStrength(1500, 1250, 1000, 750, 13), TerrainStrength.Tnt.Scaled(0.5));
        Assert.False(new TerrainStrength(1, 1, 1, 1, -1).IsValid);
    }

    [Fact]
    public void DamageSetupWritesTheGamesWholeNumbers()
    {
        // keen::impact::DamageSetup: nine float32, then wood, stone, metal and explosion as sint32 (lab 12-11: written as
        // floats, an Explosion of 20 reached the game as 1101004800 and killed every Vukah in one hit)
        var d = new DamageSetup { Fire = 40.5f, Wood = 7, Stone = 8.4f, Metal = -2, Explosion = 20 };
        var b = d.ToBytes();
        Assert.Equal(52, b.Length);
        Assert.Equal(40.5f, BitConverter.ToSingle(b, 12));
        Assert.Equal(7, BitConverter.ToInt32(b, 36));
        Assert.Equal(8, BitConverter.ToInt32(b, 40));
        Assert.Equal(-2, BitConverter.ToInt32(b, 44));
        Assert.Equal(20, BitConverter.ToInt32(b, 48));
        Assert.Equal(d with { Stone = 8 }, DamageSetup.From(b));
        Assert.Equal(150, BitConverter.ToInt32(ExplosionSpec.DefaultDamage.ToBytes(), 48));
        // no number, or past the game's range: 0, or held to the sint32's range (never a wrapped negative)
        Assert.Equal(0, BitConverter.ToInt32(new DamageSetup { Explosion = float.NaN }.ToBytes(), 48));
        Assert.Equal(int.MaxValue, BitConverter.ToInt32(new DamageSetup { Explosion = 1e12f }.ToBytes(), 48));
        Assert.Equal(3, BitConverter.ToInt32(new DamageSetup { Wood = 2.5f }.ToBytes(), 36));  // half away from zero
        // what the game wrote reads back as its numbers (ImpactDamageEvent.Damage, DamageCall.Damage, GetDamage)
        var game = new byte[52];
        BitConverter.TryWriteBytes(game.AsSpan(48), 1500);
        BitConverter.TryWriteBytes(game.AsSpan(0), 12.5f);
        Assert.Equal(new DamageSetup { Cut = 12.5f, Explosion = 1500 }, DamageSetup.From(game));
    }

    // ------------------------------------------------------------------------------------ validation ----------------

    [Fact]
    public void TheRadiusIsHeldToItsLimits()
    {
        Assert.Throws<ArgumentException>(() => ExplosionCore.Validate(new ExplosionSpec { Radius = 8.5f }));
        Assert.Throws<ArgumentException>(() => ExplosionCore.Validate(new ExplosionSpec { Radius = 0.2f }));
        Assert.Throws<ArgumentException>(() => ExplosionCore.Validate(new ExplosionSpec { Radius = float.NaN }));
        ExplosionCore.Validate(new ExplosionSpec { Radius = 12f, AllowLargeRadius = true });
        Assert.Throws<ArgumentException>(() => ExplosionCore.Validate(new ExplosionSpec { Radius = 16.5f, AllowLargeRadius = true }));
        Assert.Throws<ArgumentException>(() => ExplosionCore.Validate(new ExplosionSpec { Terrain = new TerrainBlast(9f, TerrainStrength.Tnt) }));
        Assert.Throws<ArgumentException>(() => ExplosionCore.Validate(new ExplosionSpec { Terrain = new TerrainBlast(2f, new TerrainStrength(-1, 0, 0, 0, 0)) }));
        Assert.Throws<ArgumentException>(() => ExplosionCore.Validate(new ExplosionSpec { NoiseRange = -1 }));
        Assert.Throws<ArgumentException>(() => ExplosionCore.Validate(new ExplosionSpec { Look = (ExplosionLook)99 }));
        Assert.Throws<ArgumentNullException>(() => ExplosionCore.Validate(null!));
        // a crater with no damage at all can never dig: a default strength is a mistake, said at the call
        Assert.Throws<ArgumentException>(() => ExplosionCore.Validate(new ExplosionSpec { Terrain = new TerrainBlast(2f, default) }));
        ExplosionCore.Validate(new ExplosionSpec { Terrain = new TerrainBlast(2f, TerrainStrength.SoftOnly) });
    }

    [Fact]
    public void TerrainDamageWithNoDamageIsRefusedForRemoveOnly()
    {
        Explosions.WorldOverride = _w;
        try
        {
            Assert.Throws<ArgumentException>(() => { _ = Explosions.Damage(At, 2f, default, null); });
            Assert.Throws<ArgumentException>(() => { _ = Explosions.Damage(At, 2f, default, new TerrainDamageOptions { Edit = TerrainEdit.Remove }); });
            // paint and flatten may carry no damage
            Assert.True(Explosions.Damage(At, 2f, default, new TerrainDamageOptions { Edit = TerrainEdit.Flatten }).IsCompleted);
            Assert.True(Explosions.Damage(At, 2f, default, new TerrainDamageOptions { Edit = TerrainEdit.DecayAdd }).IsCompleted);
        }
        finally
        {
            Explosions.WorldOverride = null;
        }
    }

    [Fact]
    public async Task ACraterAsksTheZonesThenLoadsTheGroundBeforeItsImpact()
    {
        // never a blast into ground that is not there yet, never a load for a blast a zone refuses
        var r = await Core().Damage("mod", At, 2f, TerrainStrength.Tnt, new TerrainDamageOptions { Keep = true });
        Assert.True(r.Ran);
        Assert.Equal(["zones", "load", "impact", "keep", "answer"], _w.Log);
        _w.Log.Clear();
        await Core().Damage("mod", At, 2f, TerrainStrength.Tnt, new TerrainDamageOptions { RespectKilnZones = false });
        Assert.Equal(["load", "impact", "exempt", "answer", "exempt end"], _w.Log);
        // an unseen answer: the exemption is left to run out by itself (the impact may still call)
        _w.Log.Clear();
        _w.Answer = null;
        await Core().Damage("mod", At, 2f, TerrainStrength.Tnt, new TerrainDamageOptions { RespectKilnZones = false });
        Assert.Equal(["load", "impact", "exempt", "answer"], _w.Log);
    }

    [Fact]
    public async Task OneModsFullQueueNeverHoldsUpAnothersCraters()
    {
        _w.Answer = null;
        var core = Core();
        var flood = new List<Task<TerrainDamageResult>>();
        for (var i = 0; i < Explosions.TerrainBlastsPerTick + Explosions.QueueLimit + 1; i++)
            flood.Add(core.Damage("greedy", At, 1f, TerrainStrength.Tnt, new TerrainDamageOptions()));
        var completed = await Task.WhenAll(flood.Where(t => t.IsCompleted));
        Assert.Equal(TerrainRefusal.Budget, Assert.Single(completed, r => !r.Ran).Refusal);
        // the other mod's blast starts in this very step
        var other = core.Damage("polite", At, 1f, TerrainStrength.Tnt, new TerrainDamageOptions());
        Assert.True(other.IsCompleted);
        Assert.True((await other).Ran);
    }

    [Fact]
    public async Task ExplodeThroughTheFacadeValidatesFirst()
    {
        Explosions.WorldOverride = _w;
        try
        {
            // thrown at the call, before any task: a wrong value is the caller's mistake, not a refusal
            Assert.Throws<ArgumentException>(() => { _ = Explosions.Explode(At, new ExplosionSpec { Radius = 20f }); });
            Assert.Throws<ArgumentException>(() => { _ = Explosions.Explode(new WorldPosition(double.NaN, 0, 0), new ExplosionSpec()); });
            Assert.Throws<ArgumentException>(() => { _ = Explosions.Damage(At, 2f, TerrainStrength.Tnt, new TerrainDamageOptions { Edit = (TerrainEdit)42 }); });
            var r = await Explosions.Explode(At, new ExplosionSpec());
            Assert.True(r.Exploded);
        }
        finally
        {
            Explosions.WorldOverride = null;
        }
    }

    // ------------------------------------------------------------------------------------ explode -------------------

    [Fact]
    public async Task ACarrierBlastRunsTheVanillaTemplateBoundToTheOwner()
    {
        var owner = new EntityId(2);
        var r = await Core().Explode("mod", At, new ExplosionSpec { Radius = 3f, Owner = owner });
        Assert.True(r.Exploded);
        Assert.Equal(ExplosionPath.Carrier, r.Path);
        Assert.Equal("Explosion_Player_Tool_TNT_T3", r.Carrier);
        Assert.Equal(3f, r.HitRadius);
        Assert.Equal("TNT blast", r.DisplayName);
        Assert.Null(r.Terrain);
        var call = Assert.Single(_w.Impacts);
        Assert.Equal(_w.Templates["Explosion_Player_Tool_TNT_T3"], call.Template);
        Assert.Equal(owner, call.Root);
        Assert.Equal(At, call.At);
        Assert.Equal(r.Entity, new EntityId(5000));
        Assert.Empty(_w.Programs);
    }

    [Fact]
    public async Task AnExactBlastRunsKilnsProgramAndTheLookAsAShow()
    {
        var r = await Core().Explode("mod", At, new ExplosionSpec { Radius = 4f, Look = ExplosionLook.Barrel, ExactRadius = true });
        Assert.Equal(ExplosionPath.Exact, r.Path);
        Assert.Equal(4f, r.HitRadius);
        var p = Assert.Single(_w.Programs);
        Assert.Equal(ExplosionCore.Program, p.Program);
        Assert.Equal(4f, p.Configs["Radius"]);
        var look = Assert.Single(_w.Impacts);
        Assert.Equal(ExplosionCore.LookOnlyWait, look.Configs["WaitTime"]);
        Assert.NotEqual(EntityId.None, r.LookEntity);
        // no look: only the program
        _w.Impacts.Clear();
        var bare = await Core().Explode("mod", At, new ExplosionSpec { Look = ExplosionLook.None });
        Assert.Equal(ExplosionPath.Exact, bare.Path);
        Assert.Empty(_w.Impacts);
        Assert.Equal("", bare.Carrier);
    }

    [Fact]
    public async Task ARefusedOrMissingPieceIsAResultNotAnException()
    {
        _w.Off = "kiln.abilities is not loaded";
        var off = await Core().Explode("mod", At, new ExplosionSpec());
        Assert.False(off.Exploded);
        Assert.Equal(TerrainRefusal.Failed, off.Refusal);
        Assert.Contains("kiln.abilities", off.Reason);
        _w.Off = null;
        _w.ProgramMissing = "the game's ImpactRegistry is not loaded yet";
        var exact = await Core().Explode("mod", At, new ExplosionSpec { ExactRadius = true });
        Assert.False(exact.Exploded);
        Assert.Contains("ImpactRegistry", exact.Reason);
        _w.Templates.Remove("Explosion_Player_Tool_TNT_T1");
        var missing = await Core().Explode("mod", At, new ExplosionSpec());
        Assert.False(missing.Exploded);
        Assert.Contains("Explosion_Player_Tool_TNT_T1", missing.Reason);
    }

    [Fact]
    public async Task AnExplosionWithACraterDigsAtItsCentreForItsOwner()
    {
        var owner = new EntityId(4);
        var r = await Core().Explode("mod", At, new ExplosionSpec
        {
            Owner = owner, Terrain = new TerrainBlast(3f, TerrainStrength.TntT3) { Keep = true },
        });
        Assert.True(r.Exploded);
        Assert.NotNull(r.Terrain);
        Assert.True(r.Terrain!.Ran);
        Assert.True(r.Terrain.Confirmed);
        Assert.Equal(2, _w.Impacts.Count);
        var crater = _w.Impacts[1];
        Assert.Equal(_w.Templates[ExplosionCore.TerraformTemplate], crater.Template);
        Assert.Equal(owner, crater.Root);  // the game checks the owner's base rights through the impact's hierarchy
        Assert.Equal(3f, crater.Configs["RangeTerraforming"]);
        Assert.Equal((owner, At, 3.0), Assert.Single(_w.ZoneAsks));
        Assert.Equal((At, 3.0), Assert.Single(_w.Kept));
        Assert.Equal((At, 3.0), Assert.Single(_w.Loads));
    }

    // ------------------------------------------------------------------------------------ budget --------------------

    [Fact]
    public void TheBudgetAdmitsInOrderAndPerStep()
    {
        var b = new ExplosionBudget();
        var tickets = new List<long>();
        for (var i = 0; i < 4; i++)
        {
            Assert.True(b.TryEnter("a", 0, 4, out var t));
            tickets.Add(t);
        }
        Assert.False(b.TryEnter("a", 0, 4, out _));          // the queue is full
        Assert.True(b.TryEnter("b", 0, 4, out var other));   // another mod's lane is its own
        Assert.False(b.TryAdmit("a", 0, tickets[1], 1, 2));  // not its turn
        Assert.True(b.TryAdmit("a", 0, tickets[0], 1, 2));
        Assert.True(b.TryAdmit("a", 0, tickets[1], 1, 2));
        Assert.False(b.TryAdmit("a", 0, tickets[2], 1, 2));  // this step's two are used
        Assert.True(b.TryAdmit("a", 0, tickets[2], 2, 2));   // the next step
        Assert.True(b.TryAdmit("b", 0, other, 2, 2));
        Assert.Equal(1, b.Waiting("a", 0));
        b.Forget("a");
        Assert.Equal(0, b.Waiting("a", 0));
    }

    [Fact]
    public async Task OverTheStepsBudgetExplosionsWaitTheirTurn()
    {
        var core = Core();
        var tasks = new List<Task<ExplosionResult>>();
        for (var i = 0; i < Explosions.ExplosionsPerTick + 4; i++) tasks.Add(core.Explode("mod", At, new ExplosionSpec { Look = ExplosionLook.Fireball }));
        Assert.Equal(Explosions.ExplosionsPerTick, _w.Impacts.Count);  // this step
        Assert.Equal(Explosions.ExplosionsPerTick, tasks.Count(t => t.IsCompleted));
        // another mod is not held up by this one's queue
        Assert.True((await core.Explode("other", At, new ExplosionSpec { Look = ExplosionLook.Fireball })).Exploded);
        _w.Advance();
        Assert.Equal(Explosions.ExplosionsPerTick + 5, _w.Impacts.Count);
        Assert.All(await Task.WhenAll(tasks), r => Assert.True(r.Exploded));
    }

    [Fact]
    public async Task AFullQueueIsRefusedAsBudget()
    {
        var core = Core();
        var tasks = new List<Task<ExplosionResult>>();
        for (var i = 0; i < Explosions.ExplosionsPerTick + Explosions.QueueLimit + 1; i++)
            tasks.Add(core.Explode("mod", At, new ExplosionSpec { Look = ExplosionLook.Fireball }));
        var completed = await Task.WhenAll(tasks.Where(t => t.IsCompleted));
        Assert.Equal(TerrainRefusal.Budget, Assert.Single(completed, r => !r.Exploded).Refusal);
    }

    // ------------------------------------------------------------------------------------ terrain -------------------

    [Fact]
    public async Task TheZonesAreAskedOverTheWholeSphereForAPlayerOrAnUnownedActor()
    {
        var player = new EntityId(9);
        await Core().Damage("mod", At, 2.5f, TerrainStrength.Tnt, new TerrainDamageOptions { Owner = player });
        await Core().Damage("mod", At, 2.5f, TerrainStrength.Tnt, new TerrainDamageOptions());
        await Core().Damage("mod", At, 2.5f, TerrainStrength.Tnt, new TerrainDamageOptions { Owner = new EntityId(70000) });  // a creature
        Assert.Equal([(player, At, 2.5), (ExplosionCore.Unowned, At, 2.5), (ExplosionCore.Unowned, At, 2.5)], _w.ZoneAsks);
        Assert.Equal(Gameplay.Unowned, ExplosionCore.Unowned);
    }

    [Fact]
    public async Task AZoneRefusesBeforeAnythingSpawns()
    {
        _w.DenyingZone = 12;
        var r = await Core().Damage("mod", At, 3f, TerrainStrength.Tnt, new TerrainDamageOptions());
        Assert.False(r.Ran);
        Assert.Equal(TerrainRefusal.KilnZone, r.Refusal);
        Assert.Equal(12u, r.ZoneId);
        Assert.Empty(_w.Impacts);
        Assert.Empty(_w.Loads);
        // RespectKilnZones off: not asked, and the impact is let through kiln.gameplay's own check
        var through = await Core().Damage("mod", At, 3f, TerrainStrength.Tnt, new TerrainDamageOptions { RespectKilnZones = false });
        Assert.True(through.Ran);
        Assert.Single(_w.ZoneAsks);
        // the exemption ends with the game's answer (the impact's one call is done; its entity id may be reused)
        Assert.Equal([(through.Impact, ExplosionCore.ExemptSteps), (through.Impact, 0)], _w.Exempts);
        // no kiln.gameplay: no zones to ask
        _w.ZonesOn = false;
        Assert.True((await Core().Damage("mod", At, 3f, TerrainStrength.Tnt, new TerrainDamageOptions())).Ran);
        Assert.Single(_w.ZoneAsks);
    }

    [Theory]
    [InlineData((byte)0, true, TerrainRefusal.None)]
    [InlineData((byte)6, false, TerrainRefusal.GamePermission)]
    [InlineData((byte)0x18, false, TerrainRefusal.KilnZone)]
    [InlineData((byte)3, false, TerrainRefusal.Failed)]
    public async Task TheGamesAnswerDecides(byte error, bool ran, TerrainRefusal refusal)
    {
        _w.Answer = new TerrainAnswer(error, 0);
        var r = await Core().Damage("mod", At, 2f, TerrainStrength.Tnt, new TerrainDamageOptions { Owner = new EntityId(1) });
        Assert.Equal(ran, r.Ran);
        Assert.Equal(refusal, r.Refusal);
        Assert.True(r.Confirmed);
        Assert.False(string.IsNullOrEmpty(r.Reason));
    }

    [Fact]
    public async Task TheReasonSaysWhetherTheGameChangedAnything()
    {
        // the answer's value byte: 1 when the kernel changed cells (every crater that dug in the lab), 0 when it did not
        // (a Flatten that found nothing to level)
        _w.Answer = new TerrainAnswer(0, 1);
        var done = await Core().Damage("mod", At, 2f, TerrainStrength.Tnt, new TerrainDamageOptions());
        Assert.StartsWith("Remove done at", done.Reason);
        _w.Answer = new TerrainAnswer(0, 0);
        var nothing = await Core().Damage("mod", At, 2f, TerrainStrength.Tnt, new TerrainDamageOptions { Edit = TerrainEdit.Flatten });
        Assert.True(nothing.Ran);
        Assert.True(nothing.Confirmed);
        Assert.Contains("changed nothing", nothing.Reason);
    }

    [Fact]
    public async Task UnloadedGroundUnseenAnswersAndKeep()
    {
        _w.Loaded = false;
        var r = await Core().Damage("mod", At, 2f, TerrainStrength.Tnt, new TerrainDamageOptions());
        Assert.Equal(TerrainRefusal.NotLoaded, r.Refusal);
        Assert.Empty(_w.Impacts);
        _w.Loaded = null;  // no kiln.build: nothing to wait for
        _w.Answer = null;  // the answer was not seen in time
        var unseen = await Core().Damage("mod", At, 2f, TerrainStrength.Tnt, new TerrainDamageOptions { Keep = true, Edit = TerrainEdit.Flatten });
        Assert.True(unseen.Ran);
        Assert.False(unseen.Confirmed);
        Assert.Equal(80 + (int)TerrainEdit.Flatten, _w.Impacts[^1].Configs["TerraformingType"]);
        Assert.Single(_w.Kept);
    }

    [Fact]
    public async Task ABlastWaitsAStepWhenTheGamesAnswersAreNotOnYet()
    {
        // kiln.abilities records native calls only in steps whose interest asked for them before the step
        _w.AnswersOn = false;
        var task = Core().Damage("mod", At, 2f, TerrainStrength.Tnt, new TerrainDamageOptions());
        Assert.False(task.IsCompleted);
        Assert.Empty(_w.Impacts);
        _w.Advance();
        Assert.True((await task).Ran);
        Assert.Single(_w.Impacts);
        // on from then: the next blast starts at once
        Assert.True((await Core().Damage("mod", At, 2f, TerrainStrength.Tnt, new TerrainDamageOptions())).Ran);
        Assert.Equal(2, _w.Impacts.Count);
    }

    [Fact]
    public async Task TerrainBlastsHaveTheirOwnBudget()
    {
        _w.Answer = null;
        var core = Core();
        var tasks = new List<Task<TerrainDamageResult>>();
        for (var i = 0; i < Explosions.TerrainBlastsPerTick + 2; i++) tasks.Add(core.Damage("mod", At, 1f, TerrainStrength.Tnt, new TerrainDamageOptions()));
        Assert.Equal(Explosions.TerrainBlastsPerTick, _w.Impacts.Count);
        _w.Advance();
        Assert.Equal(Explosions.TerrainBlastsPerTick + 2, _w.Impacts.Count);
        Assert.All(await Task.WhenAll(tasks), r => Assert.True(r.Ran));
    }
}
