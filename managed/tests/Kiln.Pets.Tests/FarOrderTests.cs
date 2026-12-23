// SPDX-License-Identifier: MIT
// An order to a pet nobody is near (the owner's game, 2026-12-22: a horse told to stay was told to follow from 470 m away,
// lost its new lease as BodyNotReady after 5 s and was retired as fallen). The roster, the follower and the pet's real
// leases on the kit's broker: a body with no player near it is not ready for gameplay (the broker's entries wait for it and
// fail after 5 s, and kiln.creatures says so).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.PetsTests;

public sealed unsafe partial class FarOrderTests : IDisposable
{
    public sealed class RiderMod : Mod { }

    // ---- kiln.creatures: the calls a readiness reading makes (the kit has no such table) ----

    private static readonly HashSet<uint> Sleeping = [];
    private static bool _readyBit = true;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(CreaturesNative.Status* s)
    {
        s->Ready = _readyBit ? (byte)1 : (byte)0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeTemplateCount() => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeInspect(uint e, CreaturesNative.Info* i)
    {
        *i = new CreaturesNative.Info { Size = (uint)sizeof(CreaturesNative.Info), Flags = Sleeping.Contains(e) ? 0u : 4u };
        return 0;
    }

    private const double NearMeters = 100;   // a body with its owner farther off than this has nobody near

    private readonly KilnHarness _kiln = new();
    private readonly FakeWorld _w = new();
    private readonly FakeStore _store = new();
    private readonly FakeMover _m = new();
    private readonly LeasedWorld _world;
    private readonly PetRoster _roster;
    private readonly List<KilnEvent> _events = [];
    private readonly List<(FieldInfo Field, object? Was)> _restore = [];
    private readonly CreaturesNative.Table* _creatures;
    private readonly CharacterKey _a = new(0xA, new Guid("aaaaaaaa-0000-0000-0000-00000000000a"));
    private bool? _asleep;   // null: by the owner's distance (nobody is near once the owner left)
    private PetId _pet;
    private uint _entity;
    private readonly List<ControlLeaseSnapshot> _changed = [];   // what PetControlChangedEvent would report

    public FarOrderTests()
    {
        _kiln.Boot();
        _kiln.Step(2);
        Sleeping.Clear();
        _readyBit = true;
        _creatures = (CreaturesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(CreaturesNative.Table));
        _creatures->GetStatus = &FakeStatus;
        _creatures->TemplateCount = &FakeTemplateCount;
        _creatures->Inspect = &FakeInspect;
        PetsRuntime.ResetForTests();
        PetCreatures.ResetForTests();
        PetClearance.ResetForTests();
        PetFollower.ResetForTests();
        Swap(typeof(CreaturesNative), "_t", Pointer.Box(_creatures, typeof(CreaturesNative.Table*)));
        Swap(typeof(Creatures), "_listening", 1);
        Swap(typeof(Creatures), "_templates", null);
        Swap(typeof(Creatures), "_byId", null);
        PetCreatures.Source = new FakeCreatures();
        Pets.DefineAs(new PetDefinition { Id = "mod-a:wolf", Creature = "game:enemy_wildbeast_wolf" }, "mod-a");
        PetClearance.SetForTests("game:enemy_wildbeast_wolf", 1, new PetClearanceProfile(1, 2));
        PetsRuntime.UseForTests(new FakeWorld(), new FakeStore());   // the harness's pets tick drives an empty one
        _kiln.Run(PetsRuntime.Start);                                 // and its clock runs
        _world = new LeasedWorld(this);
        _roster = new PetRoster(_world, _store) { Post = _events.Add, Mover = _m, TargetCheck = (_, _) => null };
        _w.NewEntity = at => _kiln.Entities.Create(at).Value;
        _m.Driver = b => _world.Controls[b.Entity.Id.Value].CanDrive;
        _m.Putter = b => _world.Controls[b.Entity.Id.Value].CanPut;
        _m.Fighter = b => _world.Controls[b.Entity.Id.Value].Fighting;
    }

    public void Dispose()
    {
        _roster.Detach();
        PetsRuntime.ResetForTests();
        PetCreatures.ResetForTests();
        PetClearance.ResetForTests();
        PetFollower.ResetForTests();
        foreach (var (f, was) in Enumerable.Reverse(_restore)) f.SetValue(null, was);
        NativeMemory.Free(_creatures);
        _kiln.Dispose();
    }

    private void Swap(Type owner, string field, object? value)
    {
        var f = owner.GetField(field, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingFieldException(owner.Name, field);
        _restore.Add((f, f.GetValue(null)));
        f.SetValue(null, value);
    }

    /// <summary>The roster's world with the pet's leases as GamePetWorld takes them (PetControl on the kit's broker); the
    /// rest is the fake.</summary>
    private sealed class LeasedWorld(FarOrderTests t) : IPetWorld
    {
        public readonly Dictionary<uint, PetControl> Controls = [];
        private readonly FakeWorld _w = t._w;

        public ulong WorldEpoch => _w.WorldEpoch;
        public ulong Step => _w.Step;
        public double Now => GamePetWorld.Clock;
        public bool CanMakeBodies(out string reason) => _w.CanMakeBodies(out reason);
        public PetOwner? Owner(PlayerRef who, out string? reason) => _w.Owner(who, out reason);
        public PetOwner? OnlineOwner(CharacterKey key) => _w.OnlineOwner(key);
        public IReadOnlyList<PetOwner> OnlineOwners() => _w.OnlineOwners();
        public WorldPosition? SafeGround(WorldPosition near, double min, double max, PetDefinition d, PetCreatureInfo? c, EntityId owner, PlacementSearch? s = null) =>
            _w.SafeGround(near, min, max, d, c, owner, s);

        public PetBody? CreateBody(PetBodyRequest request, out string? reason)
        {
            var body = _w.CreateBody(request, out reason);
            if (body is null) return null;
            var id = body.Entity.Id.Value;
            t._entity = id;
            t._m.At[id] = request.Position;
            t.Nap();
            var control = PetControl.Prepare(new EntityRef(body.Entity.Id, 0), out reason, request.Pet);
            if (control is null) return null;
            Controls[id] = control;
            return body;
        }

        public PetBodyPoll Poll(PetBody body, double since, out string? reason)
        {
            var poll = Controls[body.Entity.Id.Value].PollPreparation(ControlRole.PetFollow, out reason);
            if (poll != PetBodyPoll.Pending || Now - since < 5) return poll;
            reason = "BodyNotReady: the body was not ready within 5 s (no player near it?)";
            return PetBodyPoll.Failed;
        }

        public bool Activate(PetBody body, out string? reason) => _w.Activate(body, out reason);

        public PetBodyReading Read(PetBody body)
        {
            var r = _w.Read(body);
            if (!r.Exists) return r;
            var control = Controls[body.Entity.Id.Value];
            foreach (var (_, after) in control.Changes()) t._changed.Add(after);   // as GamePetWorld posts them
            return r with { Position = t._m.At[body.Entity.Id.Value], ControlLost = control.Lost() };
        }

        public int Refuse;   // so many orders are refused, as by a full queue

        public bool Order(PetBody body, PetOrder order, EntityRef target, out string? reason)
        {
            reason = "ControlRefused: QueueFull";
            return Refuse-- <= 0 && Controls[body.Entity.Id.Value].SetOrder(order, ControlRole.PetFollow, out reason);
        }

        public PetOrderState OrderState(PetBody body) => Controls[body.Entity.Id.Value].OrderState;

        public bool Retire(PetBody body, PetChangeCause cause)
        {
            var id = body.Entity.Id.Value;
            if (body.WorldEpoch == _w.WorldEpoch && Controls.TryGetValue(id, out var control))
            {
                control.Quarantine(PetControl.CauseOf(cause));
                t._kiln.Entities.Destroy(body.Entity.Id);
            }
            return _w.Retire(body, cause);
        }

        public bool CanSetMaxHealth(out string? reason) => _w.CanSetMaxHealth(out reason);
        public bool SetMaxHealth(PetBody body, int maximum, double share, out string? reason) => _w.SetMaxHealth(body, maximum, share, out reason);
        public int? OwnerHealth(PetOwner owner) => _w.OwnerHealth(owner);
        public PetTargetInfo Classify(EntityRef target) => _w.Classify(target);
        public void SyncHostility(IReadOnlyCollection<(CharacterKey A, CharacterKey B)> pairs) => _w.SyncHostility(pairs);
        public PetBody? CreateDecor(PetBodyRequest request, out string? reason) => _w.CreateDecor(request, out reason);
        public bool HoldDecor(PetBody decor) => _w.HoldDecor(decor);
        public PetSourceReading? ReadSource(EntityRef creature) => _w.ReadSource(creature);
        public bool RemoveSource(EntityRef creature) => _w.RemoveSource(creature);
        public PetHeld? HoldCreature(EntityRef creature, PetId pet, out string? reason) => _w.HoldCreature(creature, pet, out reason);
        public PetBodyPoll PollHeld(PetHeld held, double since, out string? reason) => _w.PollHeld(held, since, out reason);
        public void FreeCreature(PetHeld held) => _w.FreeCreature(held);
        public PetBody? TakeBody(PetHeld held, PetBodyRequest request, out string? reason) => _w.TakeBody(held, request, out reason);
        public bool TurnLoose(PetBody body, out string? reason) => _w.TurnLoose(body, out reason);
    }

    // ---- driving ----

    // nobody is near the body: the broker's fake and kiln.creatures' both say so
    private void Nap()
    {
        if (_entity == 0 || !_kiln.Entities.Exists(new EntityId(_entity))) return;
        var asleep = _asleep ?? !(_w.Online.TryGetValue(_a, out var o) && o.Position.DistanceTo(_m.At[_entity]) <= NearMeters);
        if (asleep) Sleeping.Add(_entity);
        else Sleeping.Remove(_entity);
        _kiln.CreatureControl.SetAsleep(new EntityId(_entity), asleep);
    }

    private void Step(int n = 1)
    {
        for (var i = 0; i < n; i++)
        {
            Nap();
            _kiln.Step();   // the broker's Pre, and the pets' clock
            _kiln.Run(() => _roster.Step());
        }
    }

    private void Seconds(double seconds)
    {
        var end = GamePetWorld.Clock + seconds;
        for (var i = 0; i < 20_000 && GamePetWorld.Clock < end; i++) Step();
        Assert.True(GamePetWorld.Clock >= end, "the pets' clock does not run");
    }

    private PetResult Run(Task<PetResult> t)
    {
        for (var i = 0; i < 600 && !t.IsCompleted; i++) Step();
        Assert.True(t.IsCompleted, "the request did not complete");
        return t.Result;
    }

    private PetRoster.Op Op(PetRoster.Kind kind, PetOrder order = PetOrder.Follow, EntityRef target = default) => new()
    {
        Kind = kind, OperationId = Guid.NewGuid(), OwnerKey = _a, Who = _w.Online.TryGetValue(_a, out var o) ? new PlayerRef(0, _a.Id, o.Entity) : default,
        Pet = _pet, Order = order, Target = target, Definition = "mod-a:wolf", Payload = $"{kind}|{order}|{target}|{Guid.NewGuid()}",
    };

    private PetSnapshot Pet() => _roster.Get(_pet)!;
    private PetControl Control => _world.Controls[_entity];

    // the owner stands at (10,0,10); the pet is granted and summoned beside them, following
    private PetResult TrySummon()
    {
        _w.Join(_a, new WorldPosition(10, 0, 10));
        var granted = Run(_roster.Submit(Op(PetRoster.Kind.Grant)));
        Assert.True(granted.Ok, granted.Reason);
        _pet = granted.Pet!.Id;
        return Run(_roster.Submit(Op(PetRoster.Kind.Summon)));
    }

    private void Summon()
    {
        var r = TrySummon();
        Assert.True(r.Ok, r.Reason);
        Seconds(1);
        _events.Clear();
        _changed.Clear();
    }

    private void Command(PetOrder order, EntityRef target = default)
    {
        var r = Run(_roster.Submit(Op(PetRoster.Kind.Command, order, target)));
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(order, r.Pet!.RequestedOrder);
    }

    private void OwnerAt(double x) => _w.Move(_a, new WorldPosition(x, 0, 10));

    private int Acquired => _kiln.CreatureControl.Calls.Count(c => c.Function == "acquire_control");

    // the body as another mod names it (the fake world's serial is its own)
    private EntityRef Raw => new(new EntityId(_entity), 0);

    private EntityRef Target()
    {
        var e = _kiln.Entities.Create(new WorldPosition(14, 0, 10));
        return new EntityRef(e, 1);
    }

    private void Unhurt(EntityRef body)
    {
        var p = Pet();
        Assert.Equal((PetLife.Ready, PetPresence.Live, PetTransition.None), (p.Life, p.Presence, p.Transition));
        Assert.Equal(body, p.Body);
        Assert.Empty(_events.OfType<PetDownedEvent>());
        Assert.DoesNotContain(_w.Log, l => l.StartsWith("retire", StringComparison.Ordinal));
        // held by a lease of the pet's: the broker's hold (a base role), or its PetCombat lease while it fights (AI on there)
        Assert.True(_kiln.CreatureControl.IsControlled(body.Id) || _kiln.Run(() => Control.Fighting), "the body is back with the game's own AI");
    }

    // ---- the order waits ----

    [Fact]
    public void Stay_then_follow_with_a_sleeping_body_waits_and_follows_once_it_wakes()
    {
        Summon();
        Command(PetOrder.Stay);
        Seconds(1);
        var body = Pet().Body;
        var held = Control.Base;
        _m.Ground = false;   // no validated spot near the owner: no catch-up, the pet stays where it sleeps
        OwnerAt(480);
        Seconds(1);
        var asked = Acquired;
        Command(PetOrder.Follow);
        Seconds(60);
        Unhurt(body);
        Assert.Equal(PetOrder.Follow, Pet().RequestedOrder);
        Assert.Equal((held, asked), (Control.Base, Acquired));   // the old lease holds it; nothing was asked, no retry
        Assert.Single(_kiln.FindLogs("order waits"));
        Assert.Empty(_kiln.FindLogs("order is carried out"));

        _m.Writes.Clear();
        OwnerAt(30);   // the owner is back: 18 m from the pet
        Seconds(2);
        Unhurt(body);
        Assert.Equal(ControlRole.PetFollow, Control.BaseRole);
        Assert.True(_kiln.Run(() => Control.CanDrive));
        Assert.Contains(_m.Writes, w => w.Speed == PetFollower.Run);
        Assert.Single(_kiln.FindLogs("order is carried out"));
    }

    [Fact]
    public void Follow_given_from_far_away_catches_the_pet_up_and_is_then_carried_out()
    {
        Summon();
        Command(PetOrder.Stay);
        Seconds(1);
        var body = Pet().Body;
        OwnerAt(480);
        Seconds(1);
        Command(PetOrder.Follow);
        Seconds(3);
        Unhurt(body);
        Assert.Single(_m.Teleports);
        Assert.True(_m.At[_entity].DistanceTo(_w.Online[_a].Position) < 5);
        Assert.Equal(ControlRole.PetFollow, Control.BaseRole);
        Assert.True(_kiln.Run(() => Control.CanDrive));
        Assert.Single(_kiln.FindLogs("order is carried out"));
    }

    [Fact]
    public void Two_orders_while_asleep_only_the_last_counts()
    {
        Summon();
        Command(PetOrder.Stay);
        Seconds(1);
        var body = Pet().Body;
        var held = Control.Base;
        _m.Ground = false;
        OwnerAt(480);
        Seconds(1);
        var asked = Acquired;
        Command(PetOrder.Follow);
        Seconds(10);
        Command(PetOrder.Stay);   // back to what holds it
        Seconds(10);
        OwnerAt(30);
        Seconds(3);
        Unhurt(body);
        Assert.Equal((held, asked), (Control.Base, Acquired));
        Assert.Equal(PetOrder.Stay, Pet().RequestedOrder);
    }

    [Fact]
    public void An_attack_given_while_asleep_replaces_the_stay_before_it_and_starts_once_it_wakes()
    {
        Summon();
        var target = Target();
        var body = Pet().Body;
        _m.Ground = false;
        OwnerAt(480);
        Seconds(1);
        var asked = Acquired;
        Command(PetOrder.Stay);
        Command(PetOrder.Attack, target);
        Seconds(20);
        Unhurt(body);
        Assert.Equal(asked, Acquired);
        Assert.Empty(_m.Attacks);
        OwnerAt(30);
        Seconds(3);
        Unhurt(body);
        Assert.Equal(asked + 1, Acquired);   // the PetCombat lease, never the Stay between
        Assert.True(_kiln.Run(() => Control.Fighting));
        Assert.Equal([target.Id], _m.Attacks);
    }

    [Fact]
    public void An_attack_whose_target_dies_while_it_waits_ends_on_follow()
    {
        Summon();
        var target = Target();
        var body = Pet().Body;
        _m.Ground = false;
        OwnerAt(480);
        Seconds(1);
        var asked = Acquired;
        Command(PetOrder.Attack, target);
        Seconds(2);
        _m.TargetAlive = false;
        Seconds(10);
        Unhurt(body);
        Assert.Equal((PetOrder.Follow, EntityRef.None), (Pet().RequestedOrder, Pet().RequestedTarget));
        OwnerAt(30);
        Seconds(3);
        Unhurt(body);
        Assert.Equal(asked, Acquired);   // no combat lease for a dead target
        Assert.Empty(_m.Attacks);
        Assert.True(_kiln.Run(() => Control.CanDrive));
    }

    [Fact]
    public void A_fight_whose_target_dies_with_nobody_near_ends_without_costing_the_body()
    {
        Summon();
        var target = Target();
        var body = Pet().Body;
        Command(PetOrder.Attack, target);
        Seconds(1);
        Assert.True(_kiln.Run(() => Control.Fighting));
        _m.Ground = false;
        OwnerAt(480);
        Seconds(1);
        var asked = Acquired;
        _m.TargetAlive = false;
        Seconds(20);
        Unhurt(body);
        Assert.Equal(PetOrder.Follow, Pet().RequestedOrder);
        Assert.Equal(asked, Acquired);
        Assert.True(_kiln.CreatureControl.IsControlled(body.Id), "the game's AI goes on after the fight");
        OwnerAt(30);
        Seconds(3);
        Unhurt(body);
        Assert.False(_kiln.Run(() => Control.Fighting));
        Assert.True(_kiln.Run(() => Control.CanDrive));
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]   // a build without the readiness bit: ready, and the broker decides
    public void The_body_is_ready_as_kiln_creatures_reads_its_bit(bool asleep, bool bit, bool ready)
    {
        var e = _kiln.Entities.Create(new WorldPosition(10, 0, 10));
        if (asleep) Sleeping.Add(e.Value);
        _readyBit = bit;
        Assert.Equal(ready, _kiln.Run(() => GamePetWorld.BodyReady(e)));
    }

    // ---- what goes on as before ----

    [Theory]
    [InlineData("dismiss")]
    [InlineData("release")]
    [InlineData("logout")]
    [InlineData("death")]
    [InlineData("world end")]
    [InlineData("unload")]
    public void What_ends_a_body_ends_it_at_once_while_an_order_waits(string how)
    {
        Summon();
        Command(PetOrder.Stay);
        Seconds(1);
        _m.Ground = false;
        OwnerAt(480);
        Seconds(1);
        Command(PetOrder.Follow);
        Seconds(2);
        Assert.Equal(PetOrderState.WaitingForBody, Doing);
        _events.Clear();
        var entity = _entity;
        switch (how)
        {
            case "dismiss": Assert.True(Run(_roster.Submit(Op(PetRoster.Kind.Dismiss))).Ok); break;
            case "release": Assert.True(Run(_roster.Submit(Op(PetRoster.Kind.Release))).Ok); break;
            case "logout": _w.Leave(_a); break;
            case "death": _w.Bodies[entity].Dead = true; break;
            case "world end": _w.WorldEpoch = 2; break;
            case "unload": _kiln.Run(() => _roster.Unload(["mod-a:wolf"])); break;
        }
        Step(3);
        Assert.False(_w.Bodies.ContainsKey(entity));
        // no body, nothing carried out; the removal's own events carry that, no event of the order's state after it
        Assert.Equal(PetOrderState.None, _roster.Get(_pet)?.OrderState ?? PetOrderState.None);
        Assert.All(_events.OfType<PetBodyRetiredEvent>(), e => Assert.Equal(PetOrderState.None, e.Change.After.OrderState));
        Assert.Empty(Told);
        Assert.Equal(how == "death" ? 1 : 0, _events.OfType<PetDownedEvent>().Count());
        Assert.Empty(_kiln.FindLogs("order is carried out"));
    }

    [Fact]
    public void A_summon_with_nobody_near_fails_and_the_pet_is_not_fallen()
    {
        _asleep = true;
        var r = TrySummon();
        Assert.False(r.Ok);
        Assert.Contains("BodyNotReady", r.Reason, StringComparison.Ordinal);
        Assert.Equal((PetLife.Ready, PetPresence.Absent, PetTransition.None), (r.Pet!.Life, r.Pet.Presence, r.Pet.Transition));
        Assert.Empty(_events.OfType<PetDownedEvent>());
        Assert.Empty(_w.Bodies);
    }

    // ---- an order that left just before the body slept, and a ride that ends with nobody near ----

    [Fact]
    public void An_order_taken_just_before_the_body_slept_is_asked_again_not_lost()
    {
        Summon();
        var body = Pet().Body;
        _m.Ground = false;
        var order = _roster.Submit(Op(PetRoster.Kind.Command, PetOrder.Stay));
        Step();   // taken while the body is awake: the new lease is admitted and Pending
        Assert.True(order.IsCompleted && order.Result.Ok);
        Assert.Equal(ControlLeaseState.Pending, _kiln.Run(() => CreatureControl.Inspect(Control.Base))!.State);
        OwnerAt(480);
        var (asked, lease) = (Acquired, Control.Base);
        _changed.Clear();
        for (var i = 0; i < 1800; i++)
        {
            Step();
            Assert.True(_kiln.CreatureControl.IsControlled(body.Id), $"step {i}: the body is back with the game's own AI");
        }
        Unhurt(body);
        // one lease for as long as it takes: an ended one every 5 s would stay 10 minutes in the broker's 2048 slots, and
        // the mods would hear Failed each time
        Assert.Equal((asked, lease), (Acquired, Control.Base));
        Assert.DoesNotContain(_changed, s => s.IsTerminal);
        Assert.True(_changed.Count <= 1, $"{_changed.Count} changes while it sleeps");
        Assert.Single(_kiln.FindLogs("order waits"));
        OwnerAt(30);
        Seconds(8);
        Unhurt(body);
        Assert.Equal(ControlLeaseState.Active, _kiln.Run(() => CreatureControl.Inspect(Control.Base))!.State);
        Assert.Equal(ControlRole.PetStay, Control.BaseRole);
        Assert.Single(_kiln.FindLogs("order is carried out"));
    }

    [Fact]
    public void A_ride_that_ends_with_nobody_near_is_no_loss()
    {
        Summon();
        var body = Pet().Body;
        var rider = _kiln.Load<RiderMod>(new ModManifest("mounts-far"));
        var ride = _kiln.As(rider, () => CreatureControl.Acquire(Raw, ControlRole.Ridden, CreatureControl.NewRequestId()));
        Assert.True(ride.Ok, ride.Reason);
        Seconds(1);
        _asleep = true;
        _kiln.As(rider, () => CreatureControl.Release(ride.Lease));
        var asked = Acquired;
        _changed.Clear();
        Seconds(20);
        Unhurt(body);
        Assert.Equal(asked, Acquired);
        Assert.DoesNotContain(_changed, s => s.IsTerminal);
        Assert.Equal(PetOrderState.WaitingForBody, Doing);
        _asleep = false;
        Seconds(8);
        Unhurt(body);
        Assert.True(_kiln.Run(() => Control.CanDrive));
        Assert.Equal(PetOrderState.CarriedOut, Doing);
    }

    // docs/kiln/services/creature-control.md, "Flying without a rider": a mod flies a pet under a Ridden lease of its own
    [Fact]
    public void A_mod_that_holds_the_pet_moves_it_alone_and_it_follows_again_afterwards()
    {
        Summon();
        var body = Pet().Body;
        var mod = _kiln.Load<RiderMod>(new ModManifest("pet-flyer"));
        var held = _kiln.As(mod, () => CreatureControl.Acquire(Raw, ControlRole.Ridden, CreatureControl.NewRequestId()));
        Assert.True(held.Ok, held.Reason);
        Seconds(1);
        Assert.True(_kiln.Run(() => CreatureControl.Inspect(held.Lease))!.CanDrive);
        _m.Writes.Clear();
        _m.Teleports.Clear();
        // it flies up and away: past the follow distance, then past the catch-up distance
        foreach (var x in new double[] { 30, 95 })
        {
            _m.At[_entity] = new WorldPosition(x, 40, 10);
            Seconds(10);
            Assert.Equal(new WorldPosition(x, 40, 10), _m.At[_entity]);
        }
        Assert.Empty(_m.Writes);
        Assert.Empty(_m.Teleports);
        Unhurt(body);
        // down again near its owner, and given back
        _m.At[_entity] = new WorldPosition(30, 0, 10);
        _ = _kiln.As(mod, () => CreatureControl.Release(held.Lease));
        Seconds(3);
        Assert.Contains(_m.Writes, w => w.Move != System.Numerics.Vector3.Zero);
        Assert.Empty(_m.Teleports);
        Unhurt(body);
    }

    [Fact]
    public void Nobody_else_gets_the_body_while_it_waits()
    {
        Summon();
        var body = Pet().Body;
        var other = _kiln.Load<RiderMod>(new ModManifest("taker-far"));
        _m.Ground = false;
        Assert.True(_roster.Submit(Op(PetRoster.Kind.Command, PetOrder.Stay)) is not null);
        Step();
        _asleep = true;
        Seconds(20);
        var taken = _kiln.As(other, () => CreatureControl.Acquire(Raw, ControlRole.PetStay, CreatureControl.NewRequestId()));
        Assert.False(taken.Ok);
        Assert.Contains("Busy", taken.Reason, StringComparison.Ordinal);
        Seconds(2);
        Unhurt(body);
    }

    [Fact]
    public void A_body_that_is_gone_while_its_lease_waits_is_a_loss()
    {
        Summon();
        _m.Ground = false;
        Assert.True(_roster.Submit(Op(PetRoster.Kind.Command, PetOrder.Stay)) is not null);
        Step();
        _asleep = true;
        Seconds(20);
        Assert.Equal(PetLife.Ready, Pet().Life);
        _w.Bodies.Remove(_entity);
        Step(2);
        Assert.Equal(PetLife.Downed, Pet().Life);
        Assert.Equal(PetChangeCause.BodyLost, Assert.Single(_events.OfType<PetDownedEvent>()).Change.Cause);
    }

    // ---- the review's cases ----

    [Fact]
    public void A_fight_that_ends_with_nobody_near_brings_the_pet_back_to_its_owner()
    {
        Summon();
        var body = Pet().Body;
        Command(PetOrder.Attack, Target());
        Seconds(1);
        Assert.True(_kiln.Run(() => Control.Fighting));
        OwnerAt(480);
        Seconds(1);
        _m.TargetAlive = false;
        Seconds(4);
        Unhurt(body);
        Assert.Single(_m.Teleports);
        Assert.True(_m.At[_entity].DistanceTo(_w.Online[_a].Position) < 5);
        Assert.True(_kiln.Run(() => Control.CanDrive));
    }

    [Fact]
    public void A_follow_given_while_the_pet_fights_far_away_ends_the_fight_and_brings_it()
    {
        Summon();
        var body = Pet().Body;
        Command(PetOrder.Attack, Target());
        Seconds(1);
        _m.Ground = false;
        OwnerAt(480);
        Seconds(1);
        Command(PetOrder.Follow);
        Seconds(2);
        Assert.False(_kiln.Run(() => Control.Fighting));
        Assert.True(_kiln.CreatureControl.IsControlled(body.Id), "the game's AI goes on after the fight");
        Assert.Empty(_m.Teleports);
        _m.Ground = true;
        Seconds(4);
        Unhurt(body);
        Assert.Single(_m.Teleports);
        Assert.True(_kiln.Run(() => Control.CanDrive));
    }

    [Fact]
    public void A_pet_told_to_stay_after_a_far_fight_is_not_brought()
    {
        Summon();
        var body = Pet().Body;
        Command(PetOrder.Attack, Target());
        Seconds(1);
        OwnerAt(480);
        Seconds(1);
        Command(PetOrder.Stay);
        Seconds(30);
        Unhurt(body);
        Assert.Empty(_m.Teleports);
        Assert.True(_kiln.CreatureControl.IsControlled(body.Id));
        OwnerAt(30);
        Seconds(3);
        Assert.Equal((ControlRole.PetStay, true), (Control.BaseRole, _kiln.Run(() => Control.CanDrive)));
    }

    [Fact]
    public void An_attack_that_waited_does_not_start_on_a_target_that_is_protected_by_then()
    {
        Summon();
        var body = Pet().Body;
        _m.Ground = false;
        OwnerAt(480);
        Seconds(1);
        Command(PetOrder.Attack, Target());
        Seconds(5);
        _roster.TargetCheck = (_, _) => "TargetProtected: players are protected from pets (PvP off, or no pair declared)";
        OwnerAt(30);
        Seconds(4);
        Unhurt(body);
        Assert.Empty(_m.Attacks);
        Assert.Equal(PetOrder.Follow, Pet().RequestedOrder);
        Assert.False(_kiln.Run(() => Control.Fighting));
    }

    [Fact]
    public void An_attack_that_ended_never_starts_later_when_the_order_back_was_refused_first()
    {
        Summon();
        Command(PetOrder.Stay);
        Seconds(1);
        var body = Pet().Body;
        _m.Ground = false;
        OwnerAt(480);
        Seconds(1);
        Command(PetOrder.Attack, Target());
        _m.TargetAlive = false;
        _world.Refuse = 3;   // the broker's queue is full for some steps
        Seconds(1);
        OwnerAt(30);
        Seconds(4);
        Unhurt(body);
        Assert.Equal(PetOrder.Follow, Pet().RequestedOrder);
        Assert.False(_kiln.Run(() => Control.Fighting));
        Assert.Equal(ControlRole.PetFollow, Control.BaseRole);
    }

    [Fact]
    public void An_order_that_waits_for_long_says_so_again_and_less_and_less()
    {
        Summon();
        Command(PetOrder.Stay);
        Seconds(1);
        _m.Ground = false;
        OwnerAt(480);
        Seconds(1);
        Command(PetOrder.Follow);
        Seconds(50);
        Assert.Empty(_kiln.FindLogs("still waits"));
        Seconds(100);   // after 1 and 2 minutes, next after 4
        Assert.Equal(2, _kiln.FindLogs("still waits").Count());
    }

    [Fact]
    public void An_entry_that_fails_for_another_reason_is_still_a_loss()
    {
        Summon();
        _m.Ground = false;
        OwnerAt(480);
        Seconds(1);
        Command(PetOrder.Stay);
        _kiln.CreatureControl.SetBusy(new EntityId(_entity));   // its action never ends
        OwnerAt(30);
        Seconds(8);
        Assert.Equal(PetLife.Downed, Pet().Life);
        Assert.Contains(_kiln.FindLogs("its body is retired"), l => l.Text.Contains("Quiescence", StringComparison.Ordinal));
    }
}
