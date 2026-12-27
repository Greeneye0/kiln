// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Blocks.Tests;

/// <summary>Villager combat's rules (Kiln.Creatures' VillagerFights, since 0.2.0-dev.31.33) without a game: one brain at a
/// time, orders, refusals, Watch's alarm and calm, the downing's outcomes, a mod's unload, a new world; and the fight's hold
/// in VillagerHolds (kiln.routines' worker skip). What the brains do natively is kiln.routines' and kiln.creatures' host
/// tests (native/services/routines/tests, native/services/creatures/tests/brains_test.cpp).</summary>
public sealed partial class VillagerFightTests
{
    private sealed class Game : IVillagerCombatGame
    {
        public long Now = 1_000_000, World = 1;
        public string? Off;
        public readonly HashSet<EntityId> Bodies = [];
        public readonly Dictionary<EntityId, VillagerState> States = [];
        public readonly Dictionary<EntityId, WorldPosition> Positions = [];
        public readonly HashSet<EntityId> Players = [], Dead = [];
        public readonly Dictionary<EntityId, int> PlayerLevels = [];
        public readonly List<(EntityId, WorldPosition)> Foes = [];
        public readonly Dictionary<EntityId, (int Current, int Max)> Healths = [];
        public readonly Dictionary<EntityId, EntityId> Targets = [];
        public readonly List<string> Calls = [];
        public readonly List<KilnEvent> Events = [];
        public readonly Dictionary<ModContext, Action> Retired = [];
        public bool BrainTakes = true, WorkerTakes = true;
        public bool DownedInDriver;
        public readonly Dictionary<VillagerFightStyle, string> StylesOff = [];
        public Func<string>? CombatThrows;  // the game refuses the Combat feature (a native refusal throws)
        public static Guid ArsenalOf(VillagerFightStyle s) => new($"00000000-0000-0000-0000-00000000000{(int)s}");

        public long NowMs => Now;
        public long Session => World;
        public string? Unavailable() => Off;
        public bool HasBody(EntityId v) => Bodies.Contains(v);
        public VillagerState StateOf(EntityId v) => States.TryGetValue(v, out var s) ? s : VillagerState.Idle;
        public int PositionReads;
        public readonly HashSet<EntityId> Unplaced = [];  // there and alive, but its place cannot be read
        public bool TryGetPosition(EntityId e, out WorldPosition p)
        {
            PositionReads++;
            if (Unplaced.Contains(e))
            {
                p = default;
                return false;
            }
            return Positions.TryGetValue(e, out p);
        }
        public bool IsPlayerHere(EntityId p) => Players.Contains(p);
        public int? PlayerLevel(EntityId p) => PlayerLevels.TryGetValue(p, out var l) ? l : null;
        public bool Alive(EntityId e) => Positions.ContainsKey(e) && !Dead.Contains(e);
        public IReadOnlyList<(EntityId Entity, WorldPosition At)> Hostiles() => Foes.ToList();
        public void EndKilnCommands(Villager v) => Calls.Add("end-kiln-commands");
        public void GoTo(Villager v, WorldPosition at) => Calls.Add($"goto {at}");
        public bool Worker(Villager v, bool run)
        {
            Calls.Add(run ? "worker on" : "worker skipped");
            return run || WorkerTakes;
        }
        public bool Brain(EntityId v, bool on)
        {
            Calls.Add(on ? "brain on" : "brain off");
            return !on || BrainTakes;
        }
        public bool GuardTakesFighting = true;
        public bool Guard(EntityId v, VillagerCombatMode mode, bool targetable)
        {
            Calls.Add($"guard {mode}{(targetable ? " targetable" : "")}");
            return mode != VillagerCombatMode.Fighting || GuardTakesFighting;
        }
        public void Downing(EntityId v, VillagerDownedPolicy policy, bool targetable) => Calls.Add($"downing {policy.Then}");
        public bool ReleaseDowning(EntityId v)
        {
            Calls.Add("release downing");
            var was = DownedInDriver;
            DownedInDriver = false;
            if (was) Fights!.OnUp(v, VillagerDownedOutcome.StayDown);  // the driver's Release calls its Ended at once
            return was;
        }
        public void ForgetDowning(EntityId v) => Calls.Add("forget downing");
        public string? Moves(EntityId villager, VillagerFightStyle style, out Guid arsenal)
        {
            Calls.Add($"moves {style}");
            arsenal = StylesOff.ContainsKey(style) ? Guid.Empty : ArsenalOf(style);
            return StylesOff.GetValueOrDefault(style);
        }
        public void Values(EntityId v, int level, double health, double damage, VillagerFightStyle style, Guid arsenal) =>
            Calls.Add($"values level {level} health x{health} damage x{damage} {style}{(arsenal == ArsenalOf(style) ? "" : " arsenal " + arsenal)}");
        public readonly List<(EntityId V, VillagerFightStyle Style, Guid Arsenal, VillagerFightRange? Range)> Ranges = [];  // ask S
        public void Range(EntityId v, VillagerFightStyle style, Guid arsenal, VillagerFightRange? range)
        {
            Ranges.Add((v, style, arsenal, range));
            Sets.Add("range");
        }
        public readonly List<(EntityId V, VillagerFightStyle Style, Guid Arsenal, VillagerFightRange? Range)> Arsenals = [];  // VillagerArsenals
        public readonly List<string> Sets = [];
        public Exception? ArsenalRefuses;
        public void Arsenal(EntityId v, VillagerFightStyle style, Guid arsenal, VillagerFightRange? range)
        {
            Arsenals.Add((v, style, arsenal, range));
            Sets.Add("arsenal");
            if (ArsenalRefuses != null) throw ArsenalRefuses;
        }
        public void Combat(EntityId v, bool on)
        {
            Calls.Add(on ? "combat on" : "combat off");
            if (on && CombatThrows != null) throw new NotSupportedException(CombatThrows());
        }
        public void Escort(EntityId v, EntityId player, double distance, double catchUp) => Calls.Add($"escort {player} {distance} {catchUp}");
        public void Post(EntityId v, WorldPosition post, double radius, double leash) => Calls.Add($"post {post} {radius} {leash}");
        public void ReturnToPost(EntityId v, WorldPosition post) => Calls.Add($"return to post {post}");
        // a Hold's leash (VillagerFightTests.Leash.cs): the marks as kiln.npcai has them, one guard's answer about one enemy
        public readonly HashSet<(EntityId Guard, EntityId Enemy)> Marks = [];
        public bool MarksHere = true;
        public void Leash(EntityId v, double leash) => Calls.Add($"leash {v} {leash}");
        public bool Ignore(EntityId v, EntityId enemy, bool on)
        {
            if (!MarksHere) return false;
            Calls.Add($"{(on ? "ignore" : "see")} {v} {enemy}");
            if (on) Marks.Add((v, enemy));
            else Marks.Remove((v, enemy));
            return true;
        }
        public void IgnoreNone(EntityId v)
        {
            Calls.Add($"ignore none {v}");
            Marks.RemoveWhere(m => m.Guard == v);
        }
        public void Leave(EntityId v, EntityId target)
        {
            Calls.Add($"leave {v} {target}");
            if (Targets.GetValueOrDefault(v) == target) Targets.Remove(v);
        }
        public string? WalkerWord = "path walker TargetNotReachable, last path result NoPathFound";
        public string? Walker(EntityId v) => WalkerWord;
        public readonly HashSet<EntityId> InvestigatingSet = [];
        public bool Investigating(EntityId v) => InvestigatingSet.Contains(v);
        public readonly List<string> Notes = [];
        public void Note(string text) => Notes.Add(text);
        public void Attack(EntityId v, EntityId target) => Calls.Add($"attack {target}");
        public void StopOrders(EntityId v) => Calls.Add("stop orders");
        public void DownedPose(EntityId v, VillagerDownedPose pose) => Calls.Add($"downed pose {pose}");
        public void Clear(EntityId v) => Calls.Add("clear");
        public (int Current, int Max)? Health(EntityId v) => Healths.TryGetValue(v, out var h) ? h : null;
        public void SetHealth(EntityId v, int value)
        {
            Calls.Add($"health {value}");
            Healths[v] = (value, Healths.TryGetValue(v, out var h) ? h.Max : value);
        }
        public int TargetReads;
        public EntityId Target(EntityId v)
        {
            TargetReads++;
            return Targets.TryGetValue(v, out var t) ? t : EntityId.None;
        }
        public bool Listen;  // a handler of VillagerTargetChangedEvent exists (the look at his target is made only then)
        public bool Listening(Type eventType) => Listen && eventType == typeof(VillagerTargetChangedEvent);
        public Exception? ForgetRefuses;  // what the game side throws when kiln.creatures refuses (Creatures.Check)
        public void Forget(EntityId v, EntityId target)
        {
            Calls.Add($"forget {v} {target}");
            if (ForgetRefuses != null) throw ForgetRefuses;
        }
        public int Level(EntityId v) => 1;
        public bool TryWhenRetired(ModContext mod, Action retired) { Retired[mod] = retired; return true; }
        public Action<KilnEvent>? OnPost;
        public void Post(KilnEvent e)
        {
            Events.Add(e);
            OnPost?.Invoke(e);
        }
        public void Warn(string text) => Calls.Add("warn " + text);

        public VillagerFights? Fights;
        public VillagerFights Make() => Fights = new VillagerFights(this);
        public T Last<T>() where T : KilnEvent => Events.OfType<T>().Last();
        public bool Had(string call) => Calls.Contains(call);
    }

    private static readonly EntityId Gunther = new(2001), Hannah = new(2002), Player = new(3), Vukah = new(4001);
    private static readonly WorldPosition Home = new(1000, 50, 1000);
    private static Villager V(EntityId e) => new(e, 0x672da6c9u + e.Value);
    private static ModContext NewMod(string id) => HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "no-such-folder"), 0, "no-such-folder");

    private static (Game G, VillagerFights F, ModContext Mod) Setup()
    {
        var g = new Game();
        g.Bodies.Add(Gunther);
        g.Bodies.Add(Hannah);
        g.Positions[Gunther] = Home;
        g.Positions[Hannah] = Home with { X = 1010 };
        g.Positions[Player] = Home with { X = 1003 };
        g.Players.Add(Player);
        g.PlayerLevels[Player] = 25;
        g.Healths[Gunther] = (2000, 2000);
        return (g, g.Make(), NewMod("living-legends"));
    }

    [Fact]
    public void AFightSkipsHisWorkerThenTurnsHisEnemyBrainOn()
    {
        var (g, f, mod) = Setup();
        var r = f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), new VillagerFightOptions(), mod);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(VillagerCombatRefusal.None, r.Refusal);
        // his Follow/Stay/HoldAt end, the worker is skipped before the enemy brain is on, then the guard, the order
        Assert.True(g.Calls.IndexOf("end-kiln-commands") < g.Calls.IndexOf("worker skipped"));
        Assert.True(g.Calls.IndexOf("worker skipped") < g.Calls.IndexOf("brain on"));
        Assert.Contains("guard Fighting targetable", g.Calls);
        Assert.Contains("combat on", g.Calls);
        Assert.Contains($"escort {Player} 4 40", g.Calls);
        Assert.Contains("values level 25 health x1 damage x1 SwordAndShield", g.Calls);  // the escorted player's level
        var s = f.Get(Gunther)!;
        Assert.Equal(VillagerCombatMode.Fighting, s.Mode);
        Assert.Equal("living-legends", s.Owner!.Id);
        var e = g.Last<VillagerCombatChangedEvent>();
        Assert.Equal((VillagerCombatMode.Civilian, VillagerCombatMode.Fighting, VillagerCombatChange.Order), (e.From, e.To, e.Reason));
        Assert.DoesNotContain(g.Calls, c => c.StartsWith("goto"));  // no wake-up for a villager on his feet
    }

    [Fact]
    public void StandGivesHisWorkerBackAndHisBodysOwnValues()
    {
        var (g, f, mod) = Setup();
        f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod);
        g.Calls.Clear();
        Assert.True(f.Stand(Gunther, mod).Ok);
        Assert.True(g.Calls.IndexOf("brain off") < g.Calls.IndexOf("worker on"));  // never both brains on a step
        Assert.Contains("guard Civilian", g.Calls);
        Assert.Contains("clear", g.Calls);
        Assert.Null(f.Get(Gunther));
        Assert.Equal(VillagerCombatChange.Stand, g.Last<VillagerCombatChangedEvent>().Reason);
        // again, and for a villager no one ordered: nothing to do
        Assert.True(f.Stand(Gunther, mod).Ok);
        Assert.True(f.Stand(Hannah, null).Ok);
    }

    [Fact]
    public void RefusalsSayWhy()
    {
        var (g, f, mod) = Setup();
        var other = NewMod("other-mod");
        g.Off = "the villager death guard is off";
        Assert.Equal(VillagerCombatRefusal.Unavailable, f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod).Refusal);
        g.Off = null;
        Assert.Equal(VillagerCombatRefusal.NotCombatReady, f.Fight(V(new EntityId(9999)), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod).Refusal);
        Assert.Equal(VillagerCombatRefusal.PlayerOffline, f.Fight(V(Gunther), new VillagerFightOrder.Escort(new EntityId(7)), new VillagerFightOptions(), mod).Refusal);
        Assert.Equal(VillagerCombatRefusal.Other, f.Fight(V(Gunther), new VillagerFightOrder.Attack(new EntityId(4999)), new VillagerFightOptions(), mod).Refusal);
        g.States[Gunther] = VillagerState.WaitingCloseToPlayer;
        Assert.Equal(VillagerCombatRefusal.Busy, f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod).Refusal);
        g.States.Remove(Gunther);
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod).Ok);
        // one mod owns him
        Assert.Equal(VillagerCombatRefusal.OrderedByAnotherMod, f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), other).Refusal);
        Assert.Equal(VillagerCombatRefusal.OrderedByAnotherMod, f.Order(V(Gunther), new VillagerFightOrder.Hold(Home), other).Refusal);
        Assert.Equal(VillagerCombatRefusal.OrderedByAnotherMod, f.Stand(Gunther, other).Refusal);
        Assert.Equal(VillagerCombatRefusal.Other, f.Order(V(Hannah), new VillagerFightOrder.Hold(Home), mod).Refusal);  // no order to change
        // a fighter's villager state is his worker's (frozen while it is skipped): a player's talk does not refuse an order
        g.States[Gunther] = VillagerState.WaitingCloseToPlayer;
        Assert.True(f.Order(V(Gunther), new VillagerFightOrder.Hold(Home, 20, 40), mod).Ok);
    }

    [Fact]
    public void BadOrdersAndOptionsThrow()
    {
        var (g, f, mod) = Setup();
        var v = V(Gunther);
        Assert.Throws<ArgumentOutOfRangeException>(() => f.Fight(v, new VillagerFightOrder.Escort(Player, Distance: 0), new VillagerFightOptions(), mod));
        Assert.Throws<ArgumentOutOfRangeException>(() => f.Fight(v, new VillagerFightOrder.Escort(Player, CatchUp: -1), new VillagerFightOptions(), mod));
        Assert.Throws<ArgumentOutOfRangeException>(() => f.Fight(v, new VillagerFightOrder.Hold(Home, 20, 10), new VillagerFightOptions(), mod));
        Assert.Throws<ArgumentOutOfRangeException>(() => f.Fight(v, new VillagerFightOrder.Hold(new WorldPosition(double.NaN, 0, 0)), new VillagerFightOptions(), mod));
        Assert.Throws<ArgumentOutOfRangeException>(() => f.Fight(v, new VillagerFightOrder.Hold(new WorldPosition(0, -1e100, 0)), new VillagerFightOptions(), mod));
        Assert.Throws<ArgumentOutOfRangeException>(() => f.Fight(v, new VillagerFightOrder.Watch(new WorldPosition(0, 0, double.MaxValue)), new VillagerFightOptions(), mod));
        Assert.Throws<ArgumentOutOfRangeException>(() => f.Fight(v, new VillagerFightOrder.Watch(Home, CalmAfter: TimeSpan.FromSeconds(-1)), new VillagerFightOptions(), mod));
        Assert.Throws<ArgumentOutOfRangeException>(() => f.Fight(v, new VillagerFightOrder.Attack(Gunther), new VillagerFightOptions(), mod));
        Assert.Throws<ArgumentOutOfRangeException>(() => f.Fight(v, new VillagerFightOrder.Hold(Home), new VillagerFightOptions { Level = 0 }, mod));
        Assert.Throws<ArgumentOutOfRangeException>(() => f.Fight(v, new VillagerFightOrder.Hold(Home), new VillagerFightOptions { HealthFactor = 0 }, mod));
        Assert.Throws<ArgumentOutOfRangeException>(() => f.Fight(v, new VillagerFightOrder.Hold(Home), new VillagerFightOptions { DamageFactor = -0.1 }, mod));
        Assert.Throws<ArgumentOutOfRangeException>(() => f.Fight(v, new VillagerFightOrder.Hold(Home), new VillagerFightOptions { Style = (VillagerFightStyle)99 }, mod));
        Assert.Throws<ArgumentException>(() => f.Fight(v, new VillagerFightOrder.Hold(Home),
            new VillagerFightOptions { Downed = VillagerDownedPolicy.Default with { RecoverHealth = 0 } }, mod));
        Assert.Throws<ArgumentException>(() => f.Fight(v, new VillagerFightOrder.Hold(Home),
            new VillagerFightOptions { Downed = VillagerDownedPolicy.Default with { Duration = TimeSpan.Zero } }, mod));
        Assert.Null(f.Get(Gunther));  // nothing of a refused order stays

        // Values beyond the tested ranges succeed and warn once per mod and check (W25, W26, W27).
        Assert.True(f.Fight(v, new VillagerFightOrder.Escort(Player, Distance: 0.5, CatchUp: 5),
            new VillagerFightOptions
            {
                Level = 80, HealthFactor = 20, DamageFactor = 20,
                Downed = new VillagerDownedPolicy { Duration = TimeSpan.FromMilliseconds(500), RecoverHealth = 1.5 },
            }, mod).Ok);
        Assert.True(f.Order(v, new VillagerFightOrder.Hold(Home, Radius: 1, Leash: 1), mod).Ok);
        Assert.True(f.Order(v, new VillagerFightOrder.Watch(Home, AlertRadius: 200, CalmAfter: TimeSpan.FromHours(2)), mod).Ok);
        Assert.Contains(g.Calls, c => c.StartsWith("warn ", StringComparison.Ordinal));
    }

    [Fact]
    public void ASleeperIsWokenBeforeHisWorkerIsSkipped()
    {
        var (g, f, mod) = Setup();
        g.States[Gunther] = VillagerState.Sleep;
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod).Ok);
        Assert.Contains($"goto {Home}", g.Calls);  // the game's GoTo takes him out of bed
        Assert.DoesNotContain("worker skipped", g.Calls);
        f.Pump();
        Assert.DoesNotContain("worker skipped", g.Calls);  // still in bed
        g.States[Gunther] = VillagerState.Roam;
        g.Now += VillagerFights.PumpMs;
        f.Pump();
        Assert.Contains("worker skipped", g.Calls);
        Assert.Contains("brain on", g.Calls);
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);
    }

    // Living Legends #39: an order Kiln took and then had to drop (the deferred switch refused) ends with a change event
    [Fact]
    public void AnEscortWhoseDeferredSwitchIsRefusedEndsWithARefusedChange()
    {
        var (g, f, mod) = Setup();
        g.States[Gunther] = VillagerState.Sleep;
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), new VillagerFightOptions(), mod).Ok);
        Assert.Equal(VillagerCombatChange.Order, g.Last<VillagerCombatChangedEvent>().Reason);
        g.BrainTakes = false;  // kiln.creatures refuses the brain once he is up
        g.States[Gunther] = VillagerState.Roam;
        g.Now += VillagerFights.PumpMs;
        f.Pump();
        Assert.Null(f.Get(Gunther));
        Assert.Contains("worker on", g.Calls);  // the worker's half undone
        var e = g.Last<VillagerCombatChangedEvent>();
        Assert.Equal((VillagerCombatMode.Fighting, VillagerCombatMode.Civilian, VillagerCombatChange.Refused), (e.From, e.To, e.Reason));
        Assert.Null(e.Order);
        Assert.Equal(VillagerCombatRefusal.Unavailable, e.Refusal);
        Assert.False(string.IsNullOrEmpty(e.RefusalReason));
        Assert.Equal("living-legends", e.Owner!.Id);
    }

    [Fact]
    public void AWatchWhoseAlarmSwitchIsRefusedLaterKeepsWatchingAsACivilian()
    {
        var (g, f, mod) = Setup();
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Watch(Home, 25), new VillagerFightOptions(), mod).Ok);
        g.States[Gunther] = VillagerState.Sleep;
        g.Foes.Add((Vukah, Home with { X = 1010 }));
        g.Now += VillagerFights.WatchMs;
        f.Pump();  // the alarm: a GoTo wakes him, the switch waits
        Assert.Equal(VillagerCombatChange.Alarm, g.Last<VillagerCombatChangedEvent>().Reason);
        g.WorkerTakes = false;  // kiln.routines refuses the worker skip once he is up
        g.States[Gunther] = VillagerState.Roam;
        g.Now += VillagerFights.PumpMs;
        f.Pump();
        var s = f.Get(Gunther)!;
        Assert.Equal(VillagerCombatMode.Civilian, s.Mode);
        Assert.IsType<VillagerFightOrder.Watch>(s.Order);  // still watching
        var e = g.Last<VillagerCombatChangedEvent>();
        Assert.Equal((VillagerCombatMode.Fighting, VillagerCombatMode.Civilian, VillagerCombatChange.Refused), (e.From, e.To, e.Reason));
        Assert.IsType<VillagerFightOrder.Watch>(e.Order);
        Assert.NotEqual(VillagerCombatRefusal.None, e.Refusal);
        Assert.NotNull(e.RefusalReason);
    }

    [Fact]
    public void ARecoveryWhoseSwitchIsRefusedEndsWithARefusedChange()
    {
        var (g, f, mod) = Setup();
        var policy = new VillagerDownedPolicy { Then = VillagerDownedOutcome.Recover };
        f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), new VillagerFightOptions { Downed = policy }, mod);
        f.OnDowned(Gunther, Vukah);
        g.BrainTakes = false;
        f.OnUp(Gunther, VillagerDownedOutcome.Recover);
        Assert.Null(f.Get(Gunther));
        var e = g.Last<VillagerCombatChangedEvent>();
        Assert.Equal((VillagerCombatMode.Downed, VillagerCombatMode.Civilian, VillagerCombatChange.Refused), (e.From, e.To, e.Reason));
        Assert.Null(e.Order);
        Assert.NotNull(e.RefusalReason);
    }

    [Fact]
    public void ANewOrderRefusedByTheGameEndsTheOldOneWithARefusedChange()
    {
        var (g, f, mod) = Setup();
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod).Ok);
        var before = g.Events.OfType<VillagerCombatChangedEvent>().Count();
        g.Calls.Clear();
        // a guard that refuses now: the new order is refused and the old one is gone with it
        g.GuardTakesFighting = false;
        var r = f.Order(V(Gunther), new VillagerFightOrder.Hold(Home, 20, 40), mod);
        Assert.False(r.Ok);
        Assert.Null(f.Get(Gunther));
        var changes = g.Events.OfType<VillagerCombatChangedEvent>().ToList();
        Assert.Equal(before + 1, changes.Count);
        var e = changes[^1];
        Assert.Equal((VillagerCombatMode.Fighting, VillagerCombatMode.Civilian, VillagerCombatChange.Refused), (e.From, e.To, e.Reason));
        Assert.Equal(r.Refusal, e.Refusal);
        Assert.Equal(r.Reason, e.RefusalReason);
    }

    // A villager who stays down and is ordered again gets up first (his recover health); when the game then refuses the new
    // order, he is up all the same: the Recovered (StayDown) comes as for an order that is taken, then the Refused change
    [Fact]
    public void ADownedVillagerWhoseNewOrderIsRefusedIsUpWithARecoveredThenARefusedChange()
    {
        var (g, f, mod) = Setup();
        var policy = new VillagerDownedPolicy { Then = VillagerDownedOutcome.StayDown };
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions { Downed = policy }, mod).Ok);
        f.OnDowned(Gunther, Vukah);
        g.Healths[Gunther] = (1, 2000);
        var before = g.Events.Count;
        g.BrainTakes = false;
        var r = f.Order(V(Gunther), new VillagerFightOrder.Hold(Home, 20, 40), mod);
        Assert.False(r.Ok);
        Assert.Null(f.Get(Gunther));
        Assert.Contains("health 500", g.Calls);  // he got up at his recover health
        var after = g.Events.Skip(before).ToList();
        Assert.Equal(2, after.Count);
        var up = Assert.IsType<VillagerRecoveredEvent>(after[0]);
        Assert.Equal((VillagerDownedOutcome.StayDown, 500), (up.Outcome, up.Health));
        var e = Assert.IsType<VillagerCombatChangedEvent>(after[1]);
        Assert.Equal((VillagerCombatMode.Downed, VillagerCombatMode.Civilian, VillagerCombatChange.Refused), (e.From, e.To, e.Reason));
    }

    [Fact]
    public void AFirstOrderRefusedByTheGamePostsNoChange()
    {
        var (g, f, mod) = Setup();
        g.BrainTakes = false;
        Assert.False(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod).Ok);
        Assert.Empty(g.Events.OfType<VillagerCombatChangedEvent>());  // the result says it: no order was ever his
    }

    [Fact]
    public void AWatchIsACivilianUntilAHostileComesNearThenCalmsDown()
    {
        var (g, f, mod) = Setup();
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Watch(Home, 25, TimeSpan.FromSeconds(5)), new VillagerFightOptions(), mod).Ok);
        Assert.Equal(VillagerCombatMode.Civilian, f.Get(Gunther)!.Mode);
        Assert.DoesNotContain("worker skipped", g.Calls);
        Assert.DoesNotContain("brain on", g.Calls);
        g.Foes.Add((Vukah, Home with { X = 1040 }));  // 40 m: not near
        g.Now += VillagerFights.WatchMs;
        f.Pump();
        Assert.Equal(VillagerCombatMode.Civilian, f.Get(Gunther)!.Mode);
        g.Foes[0] = (Vukah, Home with { X = 1020 });  // 20 m: the alarm
        g.Now += VillagerFights.WatchMs;
        f.Pump();
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);
        Assert.Equal(VillagerCombatChange.Alarm, g.Last<VillagerCombatChangedEvent>().Reason);
        Assert.Contains($"post {Home} 25 {double.PositiveInfinity}", g.Calls);  // a Watch has no leash
        // the Vukah is gone: calm after 5 s without a hostile near
        g.Foes.Clear();
        for (var i = 0; i < 5; i++)
        {
            g.Now += VillagerFights.WatchMs;
            f.Pump();
        }
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);
        g.Now += VillagerFights.WatchMs;
        f.Pump();
        Assert.Equal(VillagerCombatMode.Civilian, f.Get(Gunther)!.Mode);
        Assert.Equal(VillagerCombatChange.Calm, g.Last<VillagerCombatChangedEvent>().Reason);
        Assert.True(g.Calls.LastIndexOf("brain off") < g.Calls.LastIndexOf("worker on"));
        Assert.NotNull(f.Get(Gunther)!.Order);  // still his mod's watch
    }

    [Fact]
    public void AnEscortEndsWhenThePlayerLeavesAndAnAttackWhenItsTargetIsGone()
    {
        var (g, f, mod) = Setup();
        g.Positions[Vukah] = Home with { X = 1015 };
        f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), new VillagerFightOptions(), mod);
        f.Fight(V(Hannah), new VillagerFightOrder.Attack(Vukah), new VillagerFightOptions(), mod);
        Assert.Contains($"attack {Vukah}", g.Calls);
        g.Calls.Clear();
        g.Now += VillagerFights.AttackRefreshMs;
        f.Pump();
        Assert.Contains($"attack {Vukah}", g.Calls);  // the held target is held again
        g.Players.Remove(Player);
        g.Dead.Add(Vukah);
        g.Now += VillagerFights.PumpMs;
        f.Pump();
        Assert.Null(f.Get(Gunther));
        Assert.Null(f.Get(Hannah));
        var reasons = g.Events.OfType<VillagerCombatChangedEvent>().TakeLast(2).Select(e => e.Reason).ToList();
        Assert.Contains(VillagerCombatChange.PlayerLeft, reasons);
        Assert.Contains(VillagerCombatChange.TargetGone, reasons);
    }

    [Fact]
    public void AModsUnloadStandsItsFightersDown()
    {
        var (g, f, mod) = Setup();
        var other = NewMod("other-mod");
        f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod);
        f.Fight(V(Hannah), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), other);
        g.Retired[mod]();
        Assert.Null(f.Get(Gunther));
        Assert.NotNull(f.Get(Hannah));
        Assert.Equal(VillagerCombatChange.ModUnloaded, g.Last<VillagerCombatChangedEvent>().Reason);
    }

    [Fact]
    public void ADowningTurnsTheBrainOffAndGoHomeMakesACivilian()
    {
        var (g, f, mod) = Setup();
        f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), new VillagerFightOptions(), mod);
        g.Calls.Clear();
        f.OnDowned(Gunther, Vukah);
        Assert.Equal(VillagerCombatMode.Downed, f.Get(Gunther)!.Mode);
        Assert.Contains("brain off", g.Calls);
        Assert.DoesNotContain("worker on", g.Calls);  // he lies where he fell
        var down = g.Last<VillagerDowningEvent>();
        Assert.Equal((Vukah, VillagerDownedOutcome.GoHome), (down.Attacker, down.Then));
        Assert.Equal(VillagerCombatChange.Downed, g.Last<VillagerCombatChangedEvent>().Reason);
        // a timed downing: an order waits for it
        Assert.Equal(VillagerCombatRefusal.Downed, f.Order(V(Gunther), new VillagerFightOrder.Hold(Home), mod).Refusal);
        // the driver gets him up: a civilian going home
        g.Healths[Gunther] = (500, 2000);
        f.OnUp(Gunther, VillagerDownedOutcome.GoHome);
        Assert.Null(f.Get(Gunther));
        Assert.Contains("worker on", g.Calls);
        Assert.Equal(VillagerDownedOutcome.GoHome, g.Last<VillagerRecoveredEvent>().Outcome);
        Assert.Equal(VillagerCombatChange.Recovered, g.Last<VillagerCombatChangedEvent>().Reason);
    }

    [Fact]
    public void RecoverFightsOn()
    {
        var (g, f, mod) = Setup();
        var policy = new VillagerDownedPolicy { Then = VillagerDownedOutcome.Recover };
        f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), new VillagerFightOptions { Downed = policy }, mod);
        f.OnDowned(Gunther, Vukah);
        g.Calls.Clear();
        f.OnUp(Gunther, VillagerDownedOutcome.Recover);
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);
        Assert.Contains("brain on", g.Calls);
        Assert.DoesNotContain("worker skipped", g.Calls);  // it never ran meanwhile
        Assert.Contains($"escort {Player} 4 40", g.Calls);
    }

    [Fact]
    public void TheDowningEventPicksAnotherOutcomeAndAnOrderGetsHimUp()
    {
        var (g, _, mod) = Setup();
        g.DownedInDriver = true;
        var picker = new PickingGame(g, VillagerDownedOutcome.StayDown);  // the mod's handler: this one stays down
        var f = new VillagerFights(picker);
        picker.Fights = f;
        f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod);
        f.OnDowned(Gunther, Vukah);
        Assert.Equal(VillagerDownedOutcome.StayDown, g.Last<VillagerDowningEvent>().Then);
        Assert.Contains("release downing", g.Calls);  // the driver let go; Kiln's own outcome
        Assert.Equal(VillagerCombatMode.Downed, f.Get(Gunther)!.Mode);
        g.Now += 60_000;  // far past the policy's 20 s
        f.Pump();
        Assert.Equal(VillagerCombatMode.Downed, f.Get(Gunther)!.Mode);
        Assert.Empty(g.Events.OfType<VillagerRecoveredEvent>());
        // his mod orders him: he gets up at his recover health and fights
        g.Healths[Gunther] = (1, 2000);
        Assert.True(f.Order(V(Gunther), new VillagerFightOrder.Hold(Home), mod).Ok);
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);
        Assert.Contains("health 500", g.Calls);
        Assert.Equal(VillagerDownedOutcome.StayDown, g.Last<VillagerRecoveredEvent>().Outcome);
    }

    [Fact]
    public void AnOutcomeOfKilnsOwnTimerGetsHimUpAfterThePolicysTime()
    {
        var (g, _, mod) = Setup();
        g.DownedInDriver = true;
        var picker = new PickingGame(g, VillagerDownedOutcome.Recover);
        var f = new VillagerFights(picker);
        picker.Fights = f;
        f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod);
        f.OnDowned(Gunther, Vukah);
        g.Healths[Gunther] = (1, 2000);
        g.Now += 19_000;
        f.Pump();
        Assert.Equal(VillagerCombatMode.Downed, f.Get(Gunther)!.Mode);
        g.Now += 2_000;
        f.Pump();
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);
        Assert.Contains("health 500", g.Calls);
        Assert.Equal(VillagerDownedOutcome.Recover, g.Last<VillagerRecoveredEvent>().Outcome);
    }

    // The fake game whose Post plays a mod's handler for VillagerDowningEvent
    private sealed class PickingGame(Game inner, VillagerDownedOutcome pick) : IVillagerCombatGame
    {
        public VillagerFights? Fights { get => inner.Fights; set => inner.Fights = value; }
        public long NowMs => inner.NowMs;
        public long Session => inner.Session;
        public string? Unavailable() => inner.Unavailable();
        public bool HasBody(EntityId v) => inner.HasBody(v);
        public VillagerState StateOf(EntityId v) => inner.StateOf(v);
        public bool TryGetPosition(EntityId e, out WorldPosition p) => inner.TryGetPosition(e, out p);
        public bool IsPlayerHere(EntityId p) => inner.IsPlayerHere(p);
        public int? PlayerLevel(EntityId p) => inner.PlayerLevel(p);
        public bool Alive(EntityId e) => inner.Alive(e);
        public IReadOnlyList<(EntityId Entity, WorldPosition At)> Hostiles() => inner.Hostiles();
        public void EndKilnCommands(Villager v) => inner.EndKilnCommands(v);
        public void GoTo(Villager v, WorldPosition at) => inner.GoTo(v, at);
        public bool Worker(Villager v, bool run) => inner.Worker(v, run);
        public bool Brain(EntityId v, bool on) => inner.Brain(v, on);
        public bool Guard(EntityId v, VillagerCombatMode mode, bool targetable) => inner.Guard(v, mode, targetable);
        public void Downing(EntityId v, VillagerDownedPolicy policy, bool targetable) => inner.Downing(v, policy, targetable);
        public bool ReleaseDowning(EntityId v) => inner.ReleaseDowning(v);
        public void ForgetDowning(EntityId v) => inner.ForgetDowning(v);
        public string? Moves(EntityId villager, VillagerFightStyle style, out Guid arsenal) => inner.Moves(villager, style, out arsenal);
        public void Values(EntityId v, int level, double health, double damage, VillagerFightStyle style, Guid arsenal) =>
            inner.Values(v, level, health, damage, style, arsenal);
        public void Combat(EntityId v, bool on) => inner.Combat(v, on);
        public void Escort(EntityId v, EntityId player, double distance, double catchUp) => inner.Escort(v, player, distance, catchUp);
        public void Post(EntityId v, WorldPosition post, double radius, double leash) => inner.Post(v, post, radius, leash);
        public void ReturnToPost(EntityId v, WorldPosition post) => inner.ReturnToPost(v, post);
        public string? Walker(EntityId v) => inner.Walker(v);
        public void Note(string text) => inner.Note(text);
        public void Attack(EntityId v, EntityId target) => inner.Attack(v, target);
        public void StopOrders(EntityId v) => inner.StopOrders(v);
        public void DownedPose(EntityId v, VillagerDownedPose pose) => inner.DownedPose(v, pose);
        public void Clear(EntityId v) => inner.Clear(v);
        public (int Current, int Max)? Health(EntityId v) => inner.Health(v);
        public void SetHealth(EntityId v, int value) => inner.SetHealth(v, value);
        public EntityId Target(EntityId v) => inner.Target(v);
        public void Forget(EntityId v, EntityId target) => inner.Forget(v, target);
        public bool Listening(Type eventType) => inner.Listening(eventType);
        public int Level(EntityId v) => inner.Level(v);
        public bool TryWhenRetired(ModContext mod, Action retired) => inner.TryWhenRetired(mod, retired);
        public void Warn(string text) => inner.Warn(text);
        public void Post(KilnEvent e)
        {
            if (e is VillagerDowningEvent d) d.Then = pick;  // the mod's handler
            inner.Post(e);
        }
    }

    [Fact]
    public void ANewWorldForgetsTheLastOnesFights()
    {
        var (g, f, mod) = Setup();
        f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod);
        Assert.Single(f.All());
        g.World = 2;
        Assert.Empty(f.All());
        Assert.Null(f.Get(Gunther));
    }

    [Fact]
    public void ARefusedBrainLeavesACivilian()
    {
        var (g, f, mod) = Setup();
        g.BrainTakes = false;
        var r = f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod);
        Assert.Equal(VillagerCombatRefusal.Unavailable, r.Refusal);
        Assert.Null(f.Get(Gunther));
        Assert.Contains("worker on", g.Calls);  // the worker's half undone
    }

    [Fact]
    public void LevelsAreTheOptionsTheEscortedPlayersOrOne()
    {
        var (g, f, mod) = Setup();
        f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod);
        Assert.Contains("values level 1 health x1 damage x1 SwordAndShield", g.Calls);
        f.Fight(V(Hannah), new VillagerFightOrder.Escort(Player), new VillagerFightOptions { Level = 40, HealthFactor = 2, Style = VillagerFightStyle.Hammer }, mod);
        Assert.Contains("values level 40 health x2 damage x1 Hammer", g.Calls);
    }

    [Fact]
    public void ReorderingOrStandingThenFightingAtTheSameLevelAppliesTheNewHealthFactor()
    {
        var (g, f, mod) = Setup();
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions { Level = 4, HealthFactor = 2 }, mod).Ok);
        Assert.Contains("values level 4 health x2 damage x1 SwordAndShield", g.Calls);

        // Same level, new HealthFactor without Stand
        g.Calls.Clear();
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions { Level = 4, HealthFactor = 6.04 }, mod).Ok);
        Assert.Contains("values level 4 health x6.04 damage x1 SwordAndShield", g.Calls);

        // Same level, HealthFactor returned to 1
        g.Calls.Clear();
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions { Level = 4, HealthFactor = 1 }, mod).Ok);
        Assert.Contains("values level 4 health x1 damage x1 SwordAndShield", g.Calls);

        // Stand clears layers, then a new Fight at the same level applies the new factor
        g.Calls.Clear();
        Assert.True(f.Stand(Gunther, mod).Ok);
        Assert.Contains("clear", g.Calls);
        g.Calls.Clear();
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions { Level = 4, HealthFactor = 6.04 }, mod).Ok);
        Assert.Contains("values level 4 health x6.04 damage x1 SwordAndShield", g.Calls);
    }

    [Fact]
    public void AStyleWhoseMovesCannotPlayIsRefusedBeforeAnythingChanges()
    {
        // VillagerMoves.WhyNot's reason (greatsword and hammer in this build: their hits need a weapon tag): NotCombatReady,
        // and he keeps what he had; never the body's own arsenal
        var (g, f, mod) = Setup();
        g.StylesOff[VillagerFightStyle.Hammer] = "hammer's moves cannot land on a villager in this build";
        var r = f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions { Style = VillagerFightStyle.Hammer }, mod);
        Assert.Equal(VillagerCombatRefusal.NotCombatReady, r.Refusal);
        Assert.Contains("hammer's moves cannot land", r.Reason);
        Assert.Null(f.Get(Gunther));
        Assert.Equal(["moves Hammer"], g.Calls);  // no Follow ended, no worker, no brain, no values
        Assert.Empty(g.Events);
        // a fighter: a new order with such a style is refused, his fight goes on as it was
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod).Ok);
        g.Calls.Clear();
        g.Events.Clear();
        r = f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), new VillagerFightOptions { Style = VillagerFightStyle.Hammer }, mod);
        Assert.Equal(VillagerCombatRefusal.NotCombatReady, r.Refusal);
        var s = f.Get(Gunther)!;
        Assert.Equal((VillagerCombatMode.Fighting, VillagerFightStyle.SwordAndShield), (s.Mode, s.Style));
        Assert.IsType<VillagerFightOrder.Hold>(s.Order);
        Assert.Equal(["moves Hammer"], g.Calls);
        // Order checks his style again
        g.StylesOff[VillagerFightStyle.SwordAndShield] = "the villager graph has no combat moves";
        Assert.Equal(VillagerCombatRefusal.NotCombatReady, f.Order(V(Gunther), new VillagerFightOrder.Hold(Home, 20, 40), mod).Refusal);
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);
        Assert.Empty(g.Events);
    }

    [Fact]
    public void HisStylesArsenalIsSetWithHisValues()
    {
        // the style's arsenal (VillagerMoves.Arsenal) goes on him with every order, before his brain goes on
        var (g, f, mod) = Setup();
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions { Style = VillagerFightStyle.DualDaggers }, mod).Ok);
        Assert.Contains("values level 1 health x1 damage x1 DualDaggers", g.Calls);  // ArsenalOf(DualDaggers), the one Moves gave
        Assert.True(g.Calls.IndexOf("moves DualDaggers") < g.Calls.IndexOf("values level 1 health x1 damage x1 DualDaggers"));
        Assert.True(g.Calls.IndexOf("values level 1 health x1 damage x1 DualDaggers") < g.Calls.IndexOf("brain on"));
        Assert.Equal(VillagerFightStyle.DualDaggers, f.Get(Gunther)!.Style);
        g.Calls.Clear();
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions { Style = VillagerFightStyle.Unarmed }, mod).Ok);
        Assert.Contains("values level 1 health x1 damage x1 Unarmed", g.Calls);
    }

    [Fact]
    public void AGameRefusalInTheSwitchLeavesACivilianNotAHalfSwitchedFighter()
    {
        // a native refusal throws from the game side (Creatures.Check): the order is refused, his worker runs again and his
        // enemy brain is off, nothing of the order stays
        var (g, f, mod) = Setup();
        g.CombatThrows = () => "entity 2001: features: unavailable";
        var r = f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), new VillagerFightOptions(), mod);
        Assert.False(r.Ok);
        Assert.Equal(VillagerCombatRefusal.Unavailable, r.Refusal);
        Assert.Contains("features: unavailable", r.Reason);
        Assert.Null(f.Get(Gunther));
        Assert.True(g.Calls.IndexOf("brain on") < g.Calls.LastIndexOf("brain off"));
        Assert.True(g.Calls.LastIndexOf("brain off") < g.Calls.LastIndexOf("worker on"));
        Assert.Contains("guard Civilian", g.Calls);
        // a Watch's alarm that the game refuses: a civilian who keeps watching
        g.CombatThrows = null;
        Assert.True(f.Fight(V(Hannah), new VillagerFightOrder.Watch(Home), new VillagerFightOptions(), mod).Ok);
        g.CombatThrows = () => "entity 2002: features: unavailable";
        g.Foes.Add((Vukah, Home with { X = 1005 }));
        g.Calls.Clear();
        g.Now += VillagerFights.WatchMs;
        f.Pump();
        Assert.Equal(VillagerCombatMode.Civilian, f.Get(Hannah)!.Mode);
        Assert.True(g.Calls.LastIndexOf("brain off") < g.Calls.LastIndexOf("worker on"));
        var refused = g.Last<VillagerCombatChangedEvent>();
        Assert.Equal((VillagerCombatMode.Civilian, VillagerCombatMode.Civilian, VillagerCombatChange.Refused),
            (refused.From, refused.To, refused.Reason));
        Assert.IsType<VillagerFightOrder.Watch>(refused.Order);
        Assert.Contains("features: unavailable", refused.RefusalReason);
    }

    [Fact]
    public void AGuardThatRefusesFightingRefusesTheOrder()
    {
        // kiln.combat's set_mode refuses FIGHTING without its death backstop (vc-body): he must not fight as a civilian of the
        // guard (no hit would land on him, his own hits dropped), so the order is refused and he is a civilian again
        var (g, f, mod) = Setup();
        g.GuardTakesFighting = false;
        var r = f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod);
        Assert.Equal(VillagerCombatRefusal.Unavailable, r.Refusal);
        Assert.Contains("guard", r.Reason);
        Assert.Null(f.Get(Gunther));
        Assert.True(g.Calls.LastIndexOf("brain off") < g.Calls.LastIndexOf("worker on"));
        Assert.DoesNotContain("combat on", g.Calls);
    }

    // ---- the fight's hold (VillagerHolds) ----

    [Fact]
    public void AFightsHoldSkipsTheWorkerAndAFollowsHoldOutlivesIt()
    {
        var held = new List<(uint Npc, uint Flags)>();
        var released = new List<uint>();
        var h = new VillagerHolds
        {
            NativeHold = n => { held.Add((n, 0)); return true; },
            NativeHoldWith = (n, flags) => { held.Add((n, flags)); return true; },
            NativeRelease = n => released.Add(n),
            Available = () => true,
            CurrentMod = () => null,
        };
        var e = new EntityId(42);
        const uint npc = 0x672da6c9;
        h.Retain(e, npc, VillagerHolds.ForFollow);
        h.Retain(e, npc, VillagerHolds.ForFight);
        Assert.Equal([(npc, 0u), (npc, VillagerHolds.SkipWorker)], held);
        Assert.True(h.SkipsWorker(e));
        h.Drop(e, VillagerHolds.ForFight);  // the fight ends; the Follow's hold goes on, the worker runs again
        Assert.Equal((npc, 0u), held[^1]);
        Assert.False(h.SkipsWorker(e));
        Assert.Empty(released);
        h.Drop(e, VillagerHolds.ForFollow);
        Assert.Equal([npc], released);
        // a fight alone, on an older kiln.routines that refuses the flag: no skip
        var old = new VillagerHolds { NativeHold = _ => true, NativeHoldWith = (_, _) => false, NativeRelease = _ => { }, Available = () => true };
        old.Retain(e, npc, VillagerHolds.ForFight);
        Assert.False(old.SkipsWorker(e));
    }

    [Fact]
    public void DownedPlaysFallThenIdleAndClearsOnEveryExit()
    {
        var (g, f, mod) = Setup();
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player),
            new VillagerFightOptions { Downed = new VillagerDownedPolicy { Duration = TimeSpan.FromSeconds(10), Then = VillagerDownedOutcome.Recover } }, mod).Ok);
        g.Calls.Clear();

        // Entering Downed plays Fall right after stopping brain/orders
        g.DownedInDriver = true;
        f.OnDowned(Gunther, Vukah);
        Assert.Contains("downed pose Fall", g.Calls);
        Assert.True(g.Calls.IndexOf("brain off") < g.Calls.IndexOf("downed pose Fall"));
        Assert.DoesNotContain("downed pose Idle", g.Calls);

        // Before DownedIdleAfterMs (2.4 s), stays on Fall
        g.Now += VillagerFights.DownedIdleAfterMs - 100;
        f.Pump();
        Assert.DoesNotContain("downed pose Idle", g.Calls);

        // At/after DownedIdleAfterMs, switches once to looping Idle
        g.Now += VillagerFights.PumpMs;
        f.Pump();
        Assert.Equal(1, g.Calls.Count(c => c == "downed pose Idle"));
        g.Now += VillagerFights.PumpMs;
        f.Pump();
        Assert.Equal(1, g.Calls.Count(c => c == "downed pose Idle"));

        // Recovering clears the downed pose before resuming fight
        g.DownedInDriver = false;
        f.OnUp(Gunther, VillagerDownedOutcome.Recover);
        Assert.Contains("downed pose None", g.Calls);
        Assert.True(g.Calls.LastIndexOf("downed pose None") < g.Calls.LastIndexOf("brain on"));

        // Second downing plays Fall again; Stand clears it cleanly
        g.Calls.Clear();
        g.DownedInDriver = true;
        f.OnDowned(Gunther, Vukah);
        Assert.Contains("downed pose Fall", g.Calls);
        Assert.True(f.Stand(Gunther, mod).Ok);
        Assert.Contains("downed pose None", g.Calls);
    }

    [Fact]
    public void DownedPoseClearsOnStayDownFightGoHomeModUnloadAndDespawn()
    {
        // StayDown -> Fight clears pose
        var (g, f, mod) = Setup();
        var stay = new VillagerFightOptions { Downed = new VillagerDownedPolicy { Then = VillagerDownedOutcome.StayDown } };
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), stay, mod).Ok);
        g.Calls.Clear();
        g.DownedInDriver = true;
        f.OnDowned(Gunther, Vukah);
        Assert.Contains("downed pose Fall", g.Calls);
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), stay, mod).Ok);
        Assert.Contains("downed pose None", g.Calls);

        // Mod unload while downed clears pose
        g.Calls.Clear();
        g.DownedInDriver = true;
        f.OnDowned(Gunther, Vukah);
        g.Retired[mod]();
        Assert.Contains("downed pose None", g.Calls);

        // Short OwnThen recovery (< DownedIdleAfterMs) clears pose without switching to Idle
        var (g2, _, mod2) = Setup();
        var pg = new PickingGame(g2, VillagerDownedOutcome.GoHome);
        var f2 = new VillagerFights(pg);
        pg.Fights = f2;
        Assert.True(f2.Fight(V(Gunther), new VillagerFightOrder.Hold(Home),
            new VillagerFightOptions { Downed = new VillagerDownedPolicy { Duration = TimeSpan.FromSeconds(1), Then = VillagerDownedOutcome.StayDown } }, mod2).Ok);
        g2.Calls.Clear();
        g2.DownedInDriver = true;
        f2.OnDowned(Gunther, Vukah);
        Assert.Contains("downed pose Fall", g2.Calls);
        g2.Now += 1_100;
        f2.Pump();
        Assert.Contains("downed pose None", g2.Calls);
        Assert.DoesNotContain("downed pose Idle", g2.Calls);

        // Despawn while downed clears pose
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), stay, mod).Ok);
        g.Calls.Clear();
        f.OnDowned(Gunther, Vukah);
        g.Positions.Remove(Gunther);
        g.Now += VillagerFights.PumpMs;
        f.Pump();
        Assert.Contains("downed pose None", g.Calls);
    }

    [Fact]
    public unsafe void AnimStateNativeLayoutMatchesHeader()
    {
        // Mirrors static_asserts in native/core/abi/services/kiln_creatures.h
        Assert.Equal(200, sizeof(VillagerAnimStateNative.Status));
        Assert.Equal(416, sizeof(VillagerAnimStateNative.Table));
        Assert.Equal(392, (int)System.Runtime.InteropServices.Marshal.OffsetOf<VillagerAnimStateNative.Table>(nameof(VillagerAnimStateNative.Table.AnimStateSet)));
        Assert.Equal(400, (int)System.Runtime.InteropServices.Marshal.OffsetOf<VillagerAnimStateNative.Table>(nameof(VillagerAnimStateNative.Table.AnimStateGet)));
        Assert.Equal(408, (int)System.Runtime.InteropServices.Marshal.OffsetOf<VillagerAnimStateNative.Table>(nameof(VillagerAnimStateNative.Table.AnimStateStatus)));
        Assert.Equal(424, sizeof(VillagerPostNative.Table));
        Assert.Equal(416, (int)System.Runtime.InteropServices.Marshal.OffsetOf<VillagerPostNative.Table>(nameof(VillagerPostNative.Table.VillagerReturnToPost)));
    }

    [Fact]
    public void AWalkToThePostThatGetsNowhereIsInKilnLogWithThePathWalkersWord()
    {
        // The report (dev.33.1): Hold with a target 16-20 m away, his brain Idle -> ReturnHome -> Idle a few times and he
        // never moved, and kiln.log said nothing of it. Now it says, with his path walker's state and last path result.
        var (g, f, mod) = Setup();
        var post = Home with { X = Home.X + 18 };
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(post, Radius: 2, Leash: 4), new VillagerFightOptions(), mod).Ok);
        Assert.Empty(g.Notes);  // the first walk: nothing to say yet

        g.Now += VillagerFights.PostReturnRetryMs;
        f.Pump();  // he stood still: the 1st such walk
        var line = Assert.Single(g.Notes);
        Assert.StartsWith($"villagers.combat: villager {Gunther}: the walk to his post {post} got him 0.0 m nearer in 3 s, 18.0 m from it", line);
        Assert.Contains("(path walker TargetNotReachable, last path result NoPathFound)", line);
        Assert.EndsWith("next walk in 6 s", line);

        // the 2nd, 4th and 8th in a row say it again, the others not (a post he never reaches costs a few lines)
        for (var i = 2; i <= 9; i++)
        {
            g.Now += VillagerFights.PostReturnMaxRetryMs;
            f.Pump();
        }
        Assert.Equal(4, g.Notes.Count);
        Assert.EndsWith("next walk in 12 s (2 such walks in a row)", g.Notes[1]);
        Assert.EndsWith("next walk in 24 s (8 such walks in a row)", g.Notes[3]);

        // a walk that gets him somewhere starts the count again; a build that does not name the walker's state says so
        g.Positions[Gunther] = Home with { X = Home.X + 8 };
        g.Now += VillagerFights.PostReturnMaxRetryMs;
        f.Pump();
        Assert.Equal(4, g.Notes.Count);
        g.WalkerWord = null;
        g.Positions[Gunther] = Home with { X = Home.X + 7.5 };  // half a metre farther from the post
        g.Now += VillagerFights.PostReturnMaxRetryMs;
        f.Pump();
        Assert.Equal(5, g.Notes.Count);
        Assert.Contains("left him 0.5 m farther", g.Notes[4]);
        Assert.Contains("(his path walker's state is not readable on this build)", g.Notes[4]);
        Assert.DoesNotContain("in a row", g.Notes[4]);
    }

    [Fact]
    public void AModThatSendsItsHoldAgainEveryFewSecondsCostsAStallLineAMinuteNotOnePerSend()
    {
        // each send starts a new run of walks that get him nowhere; without a floor that was a kiln.log line per send
        var (g, f, mod) = Setup();
        var hold = new VillagerFightOrder.Hold(Home with { X = Home.X + 18 }, Radius: 2, Leash: 4);
        var start = g.Now;
        for (var i = 0; i < 30; i++)  // two minutes, a send every 4 s
        {
            Assert.True(f.Fight(V(Gunther), hold, new VillagerFightOptions(), mod).Ok);
            g.Now += VillagerFights.PostReturnRetryMs;
            f.Pump();  // the walk got him nowhere: a run's 1st
            g.Now += 1000;
            f.Pump();
        }
        Assert.Equal(120_000, g.Now - start);
        Assert.Equal(2, g.Notes.Count);  // at 0:03 and at the first run past 1:03
        Assert.All(g.Notes, n => Assert.Contains("the walk to his post", n));
    }

    [Fact]
    public void InvestigatingAwayFromPostDoesNotCountAsAStalledReturnWalk()
    {
        var (g, f, mod) = Setup();
        var post = Home;
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(post, Radius: 10, Leash: 20), new VillagerFightOptions(), mod).Ok);
        g.Calls.Clear();
        // Guard walks away from post while investigating a hit from behind (no target yet).
        g.InvestigatingSet.Add(Gunther);
        g.Positions[Gunther] = Home with { X = Home.X + 6 };
        g.Now += VillagerFights.PostReturnRetryMs;
        f.Pump();
        g.Positions[Gunther] = Home with { X = Home.X + 12 };
        g.Now += VillagerFights.PostReturnRetryMs;
        f.Pump();
        Assert.DoesNotContain(g.Calls, c => c.StartsWith("return to post "));
        Assert.Empty(g.Notes);
        // Once Investigate finishes and he sits in Idle away from post, ReturnToPost runs at the base retry wait (no backoff).
        g.InvestigatingSet.Remove(Gunther);
        g.Now += VillagerFights.PostReturnRetryMs;
        f.Pump();
        Assert.Contains($"return to post {post}", g.Calls);
        Assert.Empty(g.Notes);
    }

    [Fact]
    public void HoldWalksToAFarPostWithNoHostileNearAndStaysThere()
    {
        // The report (32.38): Hold(pos, 2, 4) with no hostile near never walked him to the post.
        var (g, f, mod) = Setup();
        var post = Home with { X = Home.X + 25 };
        int Walks() => g.Calls.Count(c => c == $"return to post {post}");

        var r = f.Fight(V(Gunther), new VillagerFightOrder.Hold(post, Radius: 2, Leash: 4), new VillagerFightOptions(), mod);
        Assert.True(r.Ok, r.Reason);
        Assert.Contains("worker skipped", g.Calls);
        Assert.True(g.Calls.IndexOf("worker skipped") < g.Calls.IndexOf("brain on"));
        Assert.Contains($"post {post} 2 4", g.Calls);
        Assert.True(g.Calls.IndexOf($"post {post} 2 4") < g.Calls.IndexOf($"return to post {post}"));
        Assert.Equal(1, Walks());  // the game's walk home starts with the order

        // Check his position every pump, retry the walk only after the wait.
        g.Now += VillagerFights.PumpMs;
        f.Pump();
        Assert.Equal(1, Walks());
        // under way (10 m nearer): asked again after 3 s (kiln.creatures leaves a walk to the same post alone)
        g.Positions[Gunther] = Home with { X = Home.X + 10 };
        g.Now += VillagerFights.PostReturnRetryMs;
        f.Pump();
        Assert.Equal(2, Walks());
        // no headway: the wait doubles (3 s, then 6 s)
        g.Now += VillagerFights.PostReturnRetryMs;
        f.Pump();
        Assert.Equal(3, Walks());
        g.Now += VillagerFights.PostReturnRetryMs;
        f.Pump();
        Assert.Equal(3, Walks());
        g.Now += VillagerFights.PostReturnRetryMs;
        f.Pump();
        Assert.Equal(4, Walks());

        // there: 1.5 m across and 1.7 m below the post is at the post; nothing more for as long as he stays
        g.Positions[Gunther] = post with { X = post.X - 1.5, Y = post.Y - 1.7 };
        for (var i = 0; i < 4; i++)
        {
            g.Now += VillagerFights.PostReturnMaxRetryMs;
            f.Pump();
        }
        Assert.Equal(4, Walks());
        Assert.DoesNotContain("worker on", g.Calls);  // never his worker (and its way home to his bed) while he holds
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);

        // pushed off it: back on the next pump, with the first wait again
        g.Positions[Gunther] = post with { X = post.X - 5 };
        g.Now += VillagerFights.PumpMs;
        f.Pump();
        Assert.Equal(5, Walks());

        // a new post: the walk there starts with the order
        var other = Home with { Z = Home.Z + 40 };
        g.Calls.Clear();
        Assert.True(f.Order(V(Gunther), new VillagerFightOrder.Hold(other, Radius: 15, Leash: 30), mod).Ok);
        Assert.Contains("stop orders", g.Calls);
        Assert.True(g.Calls.LastIndexOf("stop orders") < g.Calls.IndexOf($"return to post {other}"));
    }

    [Fact]
    public void AtThePostIsTwoMetresAcrossAndThreeUpOrDown()
    {
        var post = new WorldPosition(100, 20, 100);
        Assert.True(VillagerFights.AtPost(post, post));
        Assert.True(VillagerFights.AtPost(post with { X = 101.9 }, post));
        Assert.True(VillagerFights.AtPost(post with { X = 101.2, Z = 101.2, Y = 17.1 }, post));
        Assert.False(VillagerFights.AtPost(post with { X = 101.5, Z = 101.5 }, post));  // 2.12 m across
        Assert.False(VillagerFights.AtPost(post with { Y = 23.5 }, post));               // a floor above
        // above the 1.5 m the game's walk home stops at, so an arrived villager is not sent again
        Assert.True(GameVillagerCombat.PostArriveRadius < VillagerFights.PostReturnDistance);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ShortFightOrArrivalEndsThePreviousWalkBackoff(bool fight)
    {
        var (g, f, mod) = Setup();
        var post = Home with { X = Home.X + 30 };
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(post, Radius: 2, Leash: 4), new VillagerFightOptions(), mod).Ok);
        Assert.Contains($"return to post {post}", g.Calls);
        g.Calls.Clear();
        if (fight) g.Targets[Gunther] = Vukah;
        else g.Positions[Gunther] = post;
        g.Now += VillagerFights.PumpMs;
        f.Pump();
        Assert.DoesNotContain(g.Calls, c => c.StartsWith("return to post "));
        g.Targets.Remove(Gunther);
        g.Positions[Gunther] = Home;
        g.Now += VillagerFights.PumpMs;
        f.Pump();
        Assert.Contains($"return to post {post}", g.Calls);
    }

    [Fact]
    public void HoldStillFightsWhenAHostileShowsUpAndWalksBackAfterward()
    {
        var (g, f, mod) = Setup();
        var post = Home with { X = Home.X + 30 };
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(post, Radius: 2, Leash: 4), new VillagerFightOptions(), mod).Ok);
        g.Calls.Clear();

        // a hostile on his way there: his brain has a target, Kiln starts no walk and the order stays
        g.Positions[Gunther] = Home with { X = Home.X + 12 };
        g.Targets[Gunther] = Vukah;
        for (var i = 0; i < 3; i++)
        {
            g.Now += VillagerFights.PostReturnRetryMs;
            f.Pump();
        }
        Assert.DoesNotContain(g.Calls, c => c.StartsWith("return to post "));
        Assert.DoesNotContain("stop orders", g.Calls);
        Assert.DoesNotContain("worker on", g.Calls);
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);
        Assert.Equal(Vukah, f.Get(Gunther)!.Target);

        // the fight is over, still far from the post: the walk starts on the next pump
        g.Targets.Remove(Gunther);
        g.Now += VillagerFights.PumpMs;
        f.Pump();
        Assert.Contains($"return to post {post}", g.Calls);

        // up again after a downing (which ends the walk with his order's parts): the walk starts with the order
        var recover = new VillagerFightOptions { Downed = VillagerDownedPolicy.Default with { Duration = TimeSpan.FromSeconds(5), Then = VillagerDownedOutcome.Recover } };
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(post, Radius: 2, Leash: 4), recover, mod).Ok);
        g.Calls.Clear();
        f.OnDowned(Gunther, Vukah);
        Assert.Contains("stop orders", g.Calls);
        g.Calls.Clear();
        f.OnUp(Gunther, VillagerDownedOutcome.Recover);
        Assert.Contains($"return to post {post}", g.Calls);
    }

    [Fact]
    public void ASleeperWalksToHisPostOnceUpAndAWatchOnlyWhileAlarmed()
    {
        var (g, f, mod) = Setup();
        var post = Home with { X = Home.X + 20 };

        // in bed: the game's GoTo wakes him first; the walk starts with the switch
        g.States[Gunther] = VillagerState.Sleep;
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(post, Radius: 2, Leash: 4), new VillagerFightOptions(), mod).Ok);
        Assert.DoesNotContain(g.Calls, c => c.StartsWith("return to post "));
        g.States[Gunther] = VillagerState.Roam;
        g.Now += VillagerFights.PumpMs;
        f.Pump();
        Assert.Contains($"return to post {post}", g.Calls);

        // a Watch: no walk while calm (his own life), the walk while alarmed, none once calm again
        Assert.True(f.Stand(Gunther, mod).Ok);  // his walks would be counted too
        g.Calls.Clear();
        Assert.True(f.Fight(V(Hannah), new VillagerFightOrder.Watch(post, AlertRadius: 25, CalmAfter: TimeSpan.FromSeconds(2)), new VillagerFightOptions(), mod).Ok);
        g.Now += VillagerFights.WatchMs;
        f.Pump();
        Assert.DoesNotContain(g.Calls, c => c.StartsWith("return to post "));
        g.Foes.Add((Vukah, post));
        g.Now += VillagerFights.WatchMs;
        f.Pump();
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Hannah)!.Mode);
        Assert.Contains($"return to post {post}", g.Calls);
        g.Foes.Clear();
        g.Calls.Clear();
        g.Now += VillagerFights.WatchMs;
        f.Pump();  // calm from now
        g.Now += 2_500;
        f.Pump();  // a civilian again
        Assert.Equal(VillagerCombatMode.Civilian, f.Get(Hannah)!.Mode);
        Assert.Contains("stop orders", g.Calls);  // which ends a walk to the post
        Assert.DoesNotContain(g.Calls, c => c.StartsWith("return to post "));
    }

    [Fact]
    public void RecoverCompletesSwitchBeforePostingRecoveredEventAndAllowsReentrantOrderOrStand()
    {
        var (g, f, mod) = Setup();
        var recover = new VillagerFightOptions { Downed = VillagerDownedPolicy.Default with { Duration = TimeSpan.FromSeconds(10), Then = VillagerDownedOutcome.Recover } };
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), recover, mod).Ok);

        // 1. Escort -> Downed -> Recover: inside VillagerRecoveredEvent, Mode is already Fighting and brain/combat/escort are applied.
        f.OnDowned(Gunther, Vukah);
        g.Calls.Clear();
        var eventsBefore = g.Events.Count;
        VillagerCombatMode? modeInRecovered = null;
        bool brainAlreadyOn = false, escortAlreadyApplied = false;
        g.OnPost = ev =>
        {
            if (ev is VillagerRecoveredEvent)
            {
                modeInRecovered = f.Get(Gunther)?.Mode;
                brainAlreadyOn = g.Calls.Contains("brain on");
                escortAlreadyApplied = g.Calls.Contains($"escort {Player} 4 40");
            }
        };
        f.OnUp(Gunther, VillagerDownedOutcome.Recover);
        Assert.Equal(VillagerCombatMode.Fighting, modeInRecovered);
        Assert.True(brainAlreadyOn);
        Assert.True(escortAlreadyApplied);
        Assert.True(g.Calls.IndexOf("downed pose None") < g.Calls.IndexOf("brain on"));
        Assert.True(g.Calls.IndexOf("brain on") < g.Calls.IndexOf($"escort {Player} 4 40"));
        var emitted = g.Events.Skip(eventsBefore).ToList();
        Assert.Equal(2, emitted.Count);
        Assert.IsType<VillagerRecoveredEvent>(emitted[0]);
        var ch = Assert.IsType<VillagerCombatChangedEvent>(emitted[1]);
        Assert.Equal((VillagerCombatMode.Downed, VillagerCombatMode.Fighting, VillagerCombatChange.Recovered), (ch.From, ch.To, ch.Reason));

        // 2. Re-entrant Fight (style swap / re-escort) inside VillagerRecoveredEvent succeeds instead of being refused as Downed.
        f.OnDowned(Gunther, Vukah);
        VillagerCombatResult? reentrantFight = null;
        g.OnPost = ev =>
        {
            if (ev is VillagerRecoveredEvent)
                reentrantFight = f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), recover with { Style = VillagerFightStyle.DualDaggers }, mod);
        };
        f.OnUp(Gunther, VillagerDownedOutcome.Recover);
        Assert.True(reentrantFight?.Ok, reentrantFight?.Reason);
        Assert.Equal(VillagerFightStyle.DualDaggers, f.Get(Gunther)!.Style);
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);

        // 3. Re-entrant Stand inside VillagerRecoveredEvent cleanly leaves villager Civilian without turning brain back on or posting a stale Recovered change.
        f.OnDowned(Gunther, Vukah);
        g.Calls.Clear();
        eventsBefore = g.Events.Count;
        g.OnPost = ev =>
        {
            if (ev is VillagerRecoveredEvent)
                Assert.True(f.Stand(Gunther, mod).Ok);
        };
        f.OnUp(Gunther, VillagerDownedOutcome.Recover);
        Assert.Null(f.Get(Gunther));
        Assert.True(g.Calls.LastIndexOf("brain off") > g.Calls.LastIndexOf("brain on"));
        Assert.Contains("worker on", g.Calls);
        emitted = g.Events.Skip(eventsBefore).ToList();
        Assert.DoesNotContain(emitted.OfType<VillagerCombatChangedEvent>(), c => c.Reason == VillagerCombatChange.Recovered);
        Assert.Contains(emitted.OfType<VillagerCombatChangedEvent>(), c => c.Reason == VillagerCombatChange.Stand);

        // 4. Stand -> Fight after recovery re-engages brain and escort cleanly.
        g.OnPost = null;
        g.Calls.Clear();
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), recover, mod).Ok);
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);
        Assert.Contains("brain on", g.Calls);
        Assert.Contains($"escort {Player} 4 40", g.Calls);

        // 5. GoHome completes Forget before VillagerRecoveredEvent, so re-enlisting inside the handler succeeds.
        f.OnDowned(Gunther, Vukah);
        eventsBefore = g.Events.Count;
        VillagerCombatResult? reEnlist = null;
        g.OnPost = ev =>
        {
            if (ev is VillagerRecoveredEvent r && r.Outcome == VillagerDownedOutcome.GoHome)
            {
                Assert.Null(f.Get(Gunther));
                reEnlist = f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), recover, mod);
            }
        };
        f.OnUp(Gunther, VillagerDownedOutcome.GoHome);
        Assert.True(reEnlist?.Ok, reEnlist?.Reason);
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);
        // no stale Downed -> Civilian change after the handler's new order: the last change says he is fighting
        var changes = g.Events.Skip(eventsBefore).OfType<VillagerCombatChangedEvent>().ToList();
        Assert.DoesNotContain(changes, c => c.Reason == VillagerCombatChange.Recovered);
        Assert.Equal((VillagerCombatMode.Fighting, VillagerCombatChange.Order), (changes[^1].To, changes[^1].Reason));
    }

    // ---- a handler's own call ends the change that was about to follow (since 0.2.0-dev.33.4, b334-villager-downed) ----
    // A handler of VillagerDowningEvent or VillagerRecoveredEvent may call Stand, Fight or Order for him (the change is complete
    // before the event is posted). The call posts its own change; the change of the call that posted the event is then stale
    // (it names a mode he left, or an order that is gone) and is left out, so a mod's last change says where he is.

    private static List<VillagerCombatChangedEvent> ChangesSince(Game g, int mark) =>
        g.Events.Skip(mark).OfType<VillagerCombatChangedEvent>().ToList();

    private static VillagerFightOptions DownedFor(VillagerDownedOutcome then) =>
        new() { Downed = VillagerDownedPolicy.Default with { Then = then } };

    [Fact]
    public void AStandInTheRecoveredHandlerOfAnOrderForADownedVillagerLeavesNoLaterOrderChange()
    {
        var (g, f, mod) = Setup();
        var options = DownedFor(VillagerDownedOutcome.StayDown);
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), options, mod).Ok);
        f.OnDowned(Gunther, Vukah);
        var mark = g.Events.Count;
        VillagerCombatResult? stood = null;
        g.OnPost = ev => { if (ev is VillagerRecoveredEvent) stood = f.Stand(Gunther, mod); };
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), options, mod).Ok);  // gets him up, then fights
        Assert.True(stood?.Ok, stood?.Reason);
        Assert.Null(f.Get(Gunther));
        var changes = ChangesSince(g, mark);
        var last = changes[^1];
        Assert.Equal((VillagerCombatMode.Fighting, VillagerCombatMode.Civilian, VillagerCombatChange.Stand), (last.From, last.To, last.Reason));
        Assert.DoesNotContain(changes, c => c.Reason == VillagerCombatChange.Order);  // not an Order change for an order that is gone
    }

    [Fact]
    public void ANewOrderInTheRecoveredHandlerOfAnOrderForADownedVillagerIsTheOnlyChange()
    {
        var (g, f, mod) = Setup();
        var options = DownedFor(VillagerDownedOutcome.StayDown);
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), options, mod).Ok);
        f.OnDowned(Gunther, Vukah);
        var mark = g.Events.Count;
        VillagerCombatResult? again = null;
        g.OnPost = ev =>
        {
            if (ev is VillagerRecoveredEvent) again = f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home, 20, 40), options, mod);
        };
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), options, mod).Ok);
        Assert.True(again?.Ok, again?.Reason);
        var change = Assert.Single(ChangesSince(g, mark));  // the handler's own: no second Downed -> Fighting change after it
        Assert.Equal((VillagerCombatMode.Fighting, VillagerCombatMode.Fighting, VillagerCombatChange.Order), (change.From, change.To, change.Reason));
        Assert.IsType<VillagerFightOrder.Hold>(change.Order);
        Assert.IsType<VillagerFightOrder.Hold>(f.Get(Gunther)!.Order);
    }

    [Fact]
    public void ANewOrderInTheRecoveredHandlerOfAStandForADownedVillagerLeavesNoLaterStandChange()
    {
        var (g, f, mod) = Setup();
        var options = DownedFor(VillagerDownedOutcome.StayDown);
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), options, mod).Ok);
        f.OnDowned(Gunther, Vukah);
        var mark = g.Events.Count;
        VillagerCombatResult? again = null;
        g.OnPost = ev =>
        {
            if (ev is VillagerRecoveredEvent) again = f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), options, mod);
        };
        Assert.True(f.Stand(Gunther, mod).Ok);
        Assert.True(again?.Ok, again?.Reason);
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);
        var change = Assert.Single(ChangesSince(g, mark));  // Civilian -> Fighting: not followed by a Downed -> Civilian Stand
        Assert.Equal((VillagerCombatMode.Civilian, VillagerCombatMode.Fighting, VillagerCombatChange.Order), (change.From, change.To, change.Reason));
    }

    [Fact]
    public void AStandOfADownedVillagerWithNoHandlerStillPostsItsChange()
    {
        var (g, f, mod) = Setup();
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), DownedFor(VillagerDownedOutcome.StayDown), mod).Ok);
        f.OnDowned(Gunther, Vukah);
        var mark = g.Events.Count;
        Assert.True(f.Stand(Gunther, mod).Ok);
        var change = Assert.Single(ChangesSince(g, mark));
        Assert.Equal((VillagerCombatMode.Downed, VillagerCombatMode.Civilian, VillagerCombatChange.Stand), (change.From, change.To, change.Reason));
        Assert.IsType<VillagerRecoveredEvent>(g.Events[mark]);
    }

    [Fact]
    public void ANewOrderInTheRecoveredHandlerOfARecoveryIsTheOnlyChange()
    {
        var (g, f, mod) = Setup();
        var options = DownedFor(VillagerDownedOutcome.Recover);
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), options, mod).Ok);
        f.OnDowned(Gunther, Vukah);
        var mark = g.Events.Count;
        VillagerCombatResult? again = null;
        g.OnPost = ev =>
        {
            if (ev is VillagerRecoveredEvent) again = f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), options, mod);
        };
        f.OnUp(Gunther, VillagerDownedOutcome.Recover);
        Assert.True(again?.Ok, again?.Reason);
        var change = Assert.Single(ChangesSince(g, mark));  // the handler's Fighting -> Fighting Order; no Downed -> Fighting Recovered after it
        Assert.Equal((VillagerCombatMode.Fighting, VillagerCombatMode.Fighting, VillagerCombatChange.Order), (change.From, change.To, change.Reason));
        Assert.IsType<VillagerFightOrder.Hold>(change.Order);
    }

    [Fact]
    public void ANewWatchInTheRecoveredHandlerOfARefusedRecoveryLeavesNoLaterRefusedChange()
    {
        var (g, f, mod) = Setup();
        var options = DownedFor(VillagerDownedOutcome.Recover);
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Watch(Home, 25), options, mod).Ok);
        g.Foes.Add((Vukah, Home with { X = 1010 }));
        g.Now += VillagerFights.WatchMs;
        f.Pump();  // the alarm
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);
        f.OnDowned(Gunther, Vukah);
        g.BrainTakes = false;  // the recovery's switch is refused: a Watch stays his, as a civilian
        var mark = g.Events.Count;
        VillagerCombatResult? again = null;
        g.OnPost = ev =>
        {
            if (ev is VillagerRecoveredEvent) again = f.Fight(V(Gunther), new VillagerFightOrder.Watch(Home, 30), options, mod);
        };
        f.OnUp(Gunther, VillagerDownedOutcome.Recover);
        Assert.True(again?.Ok, again?.Reason);
        var changes = ChangesSince(g, mark);
        Assert.DoesNotContain(changes, c => c.Reason == VillagerCombatChange.Refused);  // his new watch is the last word
        var last = changes[^1];
        Assert.Equal(VillagerCombatChange.Order, last.Reason);
        Assert.Equal(30, Assert.IsType<VillagerFightOrder.Watch>(last.Order).AlertRadius);
    }

    [Fact]
    public void ARefusedRecoveryOfAWatchWithNoHandlerStillPostsItsRefusedChange()
    {
        var (g, f, mod) = Setup();
        var options = DownedFor(VillagerDownedOutcome.Recover);
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Watch(Home, 25), options, mod).Ok);
        g.Foes.Add((Vukah, Home with { X = 1010 }));
        g.Now += VillagerFights.WatchMs;
        f.Pump();
        f.OnDowned(Gunther, Vukah);
        g.BrainTakes = false;
        var mark = g.Events.Count;
        f.OnUp(Gunther, VillagerDownedOutcome.Recover);
        var changes = ChangesSince(g, mark);
        var last = changes[^1];
        Assert.Equal((VillagerCombatMode.Downed, VillagerCombatMode.Civilian, VillagerCombatChange.Refused), (last.From, last.To, last.Reason));
        Assert.IsType<VillagerFightOrder.Watch>(last.Order);
    }

    [Fact]
    public void AStandInTheDowningHandlerLeavesNoLaterDownedChange()
    {
        var (g, f, mod) = Setup();
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod).Ok);
        var mark = g.Events.Count;
        g.Calls.Clear();
        g.OnPost = ev =>
        {
            if (ev is not VillagerDowningEvent d) return;
            d.Then = VillagerDownedOutcome.Recover;  // he is no longer downed: this outcome is for nobody
            Assert.True(f.Stand(Gunther, mod).Ok);
        };
        f.OnDowned(Gunther, Vukah);
        Assert.Null(f.Get(Gunther));
        var changes = ChangesSince(g, mark);
        Assert.DoesNotContain(changes, c => c.Reason == VillagerCombatChange.Downed);  // a Downed change after the Stand says he is down
        Assert.Equal(VillagerCombatChange.Stand, changes[^1].Reason);
        Assert.Equal(1, g.Calls.Count(c => c == "release downing"));  // the Stand's own: no release for an outcome of a gone entry
    }

    [Fact]
    public void ANewOrderInTheDowningHandlerLeavesNoLaterDownedChange()
    {
        var (g, f, mod) = Setup();
        var options = DownedFor(VillagerDownedOutcome.StayDown);
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), options, mod).Ok);
        var mark = g.Events.Count;
        VillagerCombatResult? again = null;
        g.OnPost = ev =>
        {
            if (ev is VillagerDowningEvent) again = f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), options, mod);
        };
        f.OnDowned(Gunther, Vukah);
        Assert.True(again?.Ok, again?.Reason);  // a villager who stays down takes an order and gets up
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);
        var changes = ChangesSince(g, mark);
        Assert.DoesNotContain(changes, c => c.Reason == VillagerCombatChange.Downed);
        var last = changes[^1];
        Assert.Equal((VillagerCombatMode.Downed, VillagerCombatMode.Fighting, VillagerCombatChange.Order), (last.From, last.To, last.Reason));
    }

    [Fact]
    public void ADowningWithNoHandlerStillPostsItsDownedChange()
    {
        var (g, f, mod) = Setup();
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod).Ok);
        var mark = g.Events.Count;
        f.OnDowned(Gunther, Vukah);
        var change = Assert.Single(ChangesSince(g, mark));
        Assert.Equal((VillagerCombatMode.Fighting, VillagerCombatMode.Downed, VillagerCombatChange.Downed), (change.From, change.To, change.Reason));
        Assert.IsType<VillagerDowningEvent>(g.Events[mark]);
    }

    // ---- VillagerTargetChangedEvent and ClearTarget (since 0.2.0-dev.33.2) ----

    private static readonly EntityId Deer = new(5001), Hophare = new(5002);

    private static List<VillagerTargetChangedEvent> TargetEvents(Game g) => g.Events.OfType<VillagerTargetChangedEvent>().ToList();

    [Fact]
    public void ATargetChangePostsOneEventWithTheOldAndTheNewTarget()
    {
        var (g, f, mod) = Setup();
        g.Listen = true;
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod).Ok);
        void Look() { g.Now += VillagerFights.PumpMs; f.Pump(); }
        Look();
        Assert.Empty(TargetEvents(g));  // none at the order, none now
        g.Targets[Gunther] = Deer;
        Look();
        var e = Assert.Single(TargetEvents(g));
        Assert.Equal((Gunther, EntityId.None, Deer), (e.Villager.Entity, e.Previous, e.Target));
        Assert.Equal("living-legends", e.Owner!.Id);
        Assert.True(e.Acquired);
        Assert.False(e.Lost);
        // it stays the same over later looks: no second event
        Look();
        Look();
        Assert.Single(TargetEvents(g));
        // another target: one event from the old to the new
        g.Targets[Gunther] = Hophare;
        Look();
        Assert.Equal(2, TargetEvents(g).Count);
        e = TargetEvents(g)[1];
        Assert.Equal((Deer, Hophare, false, false), (e.Previous, e.Target, e.Acquired, e.Lost));
        // two changes inside one look are one event, from the first to the last
        g.Targets[Gunther] = Deer;
        g.Targets[Gunther] = Vukah;
        Look();
        Assert.Equal(3, TargetEvents(g).Count);
        e = TargetEvents(g)[2];
        Assert.Equal((Hophare, Vukah), (e.Previous, e.Target));
        // a change and back inside one look is none
        g.Targets[Gunther] = Deer;
        g.Targets[Gunther] = Vukah;
        Look();
        Assert.Equal(3, TargetEvents(g).Count);
        // no target now: he lost it
        g.Targets.Remove(Gunther);
        Look();
        e = TargetEvents(g)[3];
        Assert.Equal((Vukah, EntityId.None, true), (e.Previous, e.Target, e.Lost));
        Assert.Equal(4, TargetEvents(g).Count);
        Assert.Contains("target", e.ToString());
    }

    [Fact]
    public void TheTargetIsReadOnlyWhileAHandlerListensAndTheFirstLookOnlyTakesIt()
    {
        var (g, f, mod) = Setup();
        // without a leash: a Hold with one reads his target for that (VillagerFightTests.Leash.cs)
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home, Leash: double.PositiveInfinity), new VillagerFightOptions(), mod).Ok);
        void Look() { g.Now += VillagerFights.PumpMs; f.Pump(); }
        g.Targets[Gunther] = Deer;
        Look();
        Look();
        Assert.Empty(TargetEvents(g));
        Assert.Equal(0, g.TargetReads);  // nobody listens: not one native read for the event
        // a handler arrives while he holds the deer: the first look takes the baseline and posts nothing
        g.Listen = true;
        Look();
        Assert.Empty(TargetEvents(g));
        g.Targets[Gunther] = Hophare;
        Look();
        var e = Assert.Single(TargetEvents(g));
        Assert.Equal((Deer, Hophare), (e.Previous, e.Target));
        // the handler leaves and comes back: no event for what changed meanwhile
        g.Listen = false;
        g.Targets.Remove(Gunther);
        Look();
        g.Listen = true;
        Look();
        Assert.Single(TargetEvents(g));
    }

    [Fact]
    public void AnAttackOrdersTargetIsTheFirstChangeAndAVillagerNoModOrderedIsNotLooked()
    {
        var (g, f, mod) = Setup();
        g.Listen = true;
        g.Positions[Deer] = Home with { X = 1008 };
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Attack(Deer), new VillagerFightOptions(), mod).Ok);
        g.Targets[Gunther] = Deer;  // the held target the order set
        g.Targets[Hannah] = Hophare;  // a civilian no mod ordered
        g.Now += VillagerFights.PumpMs;
        f.Pump();
        var e = Assert.Single(TargetEvents(g));
        Assert.Equal((Gunther, EntityId.None, Deer), (e.Villager.Entity, e.Previous, e.Target));
    }

    [Fact]
    public void AHandlerThatStandsHimDownEndsThatLook()
    {
        var (g, f, mod) = Setup();
        g.Listen = true;
        // a post 100 m away: with no target and his fight going on, the look would start his walk there
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home with { X = 1100 }), new VillagerFightOptions(), mod).Ok);
        void Look() { g.Now += VillagerFights.PumpMs; f.Pump(); }
        g.Targets[Gunther] = Deer;
        Look();
        Assert.Single(TargetEvents(g));
        g.Calls.Clear();
        g.OnPost = ev =>
        {
            if (ev is VillagerTargetChangedEvent) Assert.True(f.Stand(Gunther, mod).Ok);
        };
        g.Targets.Remove(Gunther);
        Look();
        Assert.Equal(2, TargetEvents(g).Count);
        Assert.Null(f.Get(Gunther));
        // the look went no further: no walk to his post for a fight that is over
        Assert.DoesNotContain(g.Calls, c => c.StartsWith("return to post"));
    }

    [Fact]
    public void ClearTargetForgetsHisCurrentTargetAndRefusesWhyNot()
    {
        var (g, f, mod) = Setup();
        // no target: nothing to forget, and no call to the game
        var r = f.ClearTarget(V(Gunther));
        Assert.True(r.Ok, r.Reason);
        Assert.DoesNotContain(g.Calls, c => c.StartsWith("forget"));
        g.Targets[Gunther] = Deer;
        r = f.ClearTarget(V(Gunther));
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(VillagerCombatRefusal.None, r.Refusal);
        Assert.Equal([$"forget {Gunther} {Deer}"], g.Calls.Where(c => c.StartsWith("forget")));
        // whichever mod's order holds him: the call is not an order (mechanism, no policy)
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod).Ok);
        Assert.True(f.ClearTarget(V(Gunther)).Ok);
        Assert.Equal(2, g.Calls.Count(c => c.StartsWith("forget")));
        // a villager with no combat body in this start
        r = f.ClearTarget(V(new EntityId(9999)));
        Assert.Equal(VillagerCombatRefusal.NotCombatReady, r.Refusal);
        Assert.False(r.Ok);
        // the capability is off
        g.Off = "the villager death guard is off";
        r = f.ClearTarget(V(Gunther));
        Assert.Equal((VillagerCombatRefusal.Unavailable, "the villager death guard is off"), (r.Refusal, r.Reason));
        g.Off = null;
        // what kiln.creatures refuses, in the words of its exceptions
        g.ForgetRefuses = new KeyNotFoundException("entity 2001: forget 5001: no such entity (or name)");
        r = f.ClearTarget(V(Gunther));
        Assert.Equal(VillagerCombatRefusal.Other, r.Refusal);
        Assert.Contains("gone", r.Reason);
        g.ForgetRefuses = new NotSupportedException("forget 5001: unavailable (the entity lacks that component, or this build/world does not support it)");
        r = f.ClearTarget(V(Gunther));
        Assert.Equal(VillagerCombatRefusal.Unavailable, r.Refusal);
        Assert.Contains("unavailable", r.Reason);
        g.ForgetRefuses = new KilnUnavailableException("kiln.creatures", "no server world");
        Assert.Equal(VillagerCombatRefusal.Unavailable, f.ClearTarget(V(Gunther)).Refusal);
        g.ForgetRefuses = new InvalidOperationException("CreatureRef.ForgetTarget: call it from mod code (changes belong to a mod)");
        r = f.ClearTarget(V(Gunther));
        Assert.Equal(VillagerCombatRefusal.Other, r.Refusal);
        Assert.Contains("mod code", r.Reason);
        g.ForgetRefuses = new ArgumentException("a target");
        Assert.Equal(VillagerCombatRefusal.Other, f.ClearTarget(V(Gunther)).Refusal);
        // a refusal is never thrown
        g.ForgetRefuses = null;
        Assert.True(f.ClearTarget(V(Gunther)).Ok);
    }

    [Fact]
    public unsafe void TargetForgetNativeLayoutMatchesHeader()
    {
        // Mirrors the static_assert in native/core/abi/services/kiln_creatures.h (target_forget, after villager_return_to_post)
        Assert.Equal(432, sizeof(TargetForgetNative.Table));
        Assert.Equal(424, (int)System.Runtime.InteropServices.Marshal.OffsetOf<TargetForgetNative.Table>(nameof(TargetForgetNative.Table.TargetForget)));
    }

    // ask S (api-ranged): a fight's range goes to the game after his values, with his style and its arsenal; none is null
    [Fact]
    public void AFightsRangeGoesToTheGameAfterHisValues()
    {
        var (g, f, mod) = Setup();
        var archer = VillagerFightRange.Ranger(10, 2) with { AttackFrom = 6, AttackTo = 14 };
        var r = f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), new VillagerFightOptions { Range = archer }, mod);
        Assert.True(r.Ok, r.Reason);
        var (v, style, arsenal, range) = Assert.Single(g.Ranges);
        Assert.Equal((Gunther, VillagerFightStyle.SwordAndShield, Game.ArsenalOf(VillagerFightStyle.SwordAndShield)), (v, style, arsenal));
        Assert.Same(archer, range);

        // a new order of the same mod keeps the options and sends them again; a fight without a range sends null
        Assert.True(f.Order(V(Gunther), new VillagerFightOrder.Hold(Home), mod).Ok);
        Assert.Same(archer, g.Ranges[^1].Range);
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), new VillagerFightOptions(), mod).Ok);
        Assert.Null(g.Ranges[^1].Range);
    }

    [Fact]
    public void ARangeFarBeyondTheGamesOwnBandsIsTheModsChoice()
    {
        // owner: no arbitrary limits on Kiln's side; a 120 m sniper band is set as given
        var (g, f, mod) = Setup();
        var sniper = VillagerFightRange.Ranger(120, 10) with { AttackFrom = 80, AttackTo = 150 };
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), new VillagerFightOptions { Range = sniper }, mod).Ok);
        Assert.Equal(sniper, Assert.Single(g.Ranges).Range);
    }

    [Fact]
    public void ARangeOutsideItsLimitsIsRefusedBeforeAnythingChanges()
    {
        var (g, f, mod) = Setup();
        foreach (var bad in new[]
                 {
                     new VillagerFightRange { Preferred = 1e39 }, new VillagerFightRange { Variation = double.NaN },
                     new VillagerFightRange { Engaged = -1 }, new VillagerFightRange { EngagedVariation = double.PositiveInfinity },
                     new VillagerFightRange { Class = (VillagerFightClass)7 }, new VillagerFightRange { AttackTo = 0 },
                     new VillagerFightRange { AttackTo = 1e39 }, new VillagerFightRange { AttackFrom = 5, AttackTo = 4 },
                     new VillagerFightRange { AttackFrom = 2 }, new VillagerFightRange { Preferred = -0.5 },
                 })
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), new VillagerFightOptions { Range = bad }, mod));
        Assert.Empty(g.Calls);
        Assert.Empty(g.Ranges);
        Assert.Null(f.Get(Gunther));
    }

    // his order's arsenal (his style's, its reach variant, his NPC block's own on it: VillagerArsenals) goes to the game after his
    // range, and again alone when his own attacks are bound or unbound (Rearm)
    [Fact]
    public void HisOrdersArsenalIsSetAfterHisRangeAndAgainWhenHisOwnAttacksComeOrGo()
    {
        var (g, f, mod) = Setup();
        Assert.False(f.Rearm(Gunther));   // no fight order: nothing to set
        Assert.Empty(g.Arsenals);
        var archer = VillagerFightRange.Ranger(10, 2) with { AttackFrom = 6, AttackTo = 14 };
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), new VillagerFightOptions { Range = archer }, mod).Ok);
        Assert.Equal(["range", "arsenal"], g.Sets);
        Assert.Equal((Gunther, VillagerFightStyle.SwordAndShield, Game.ArsenalOf(VillagerFightStyle.SwordAndShield), archer), g.Arsenals[^1]);
        g.Sets.Clear();
        g.Calls.Clear();
        Assert.True(f.Rearm(Gunther));
        Assert.Equal(["arsenal"], g.Sets);   // his values, range and order stand
        Assert.Same(archer, g.Arsenals[^1].Range);
        Assert.Equal(["moves SwordAndShield"], g.Calls);
        // the writer refuses: said once per try, and his order stands
        g.ArsenalRefuses = new ArgumentException("arsenal x: more than 32 attacks");
        Assert.False(f.Rearm(Gunther));
        Assert.Contains(g.Calls, c => c.StartsWith("warn villager", StringComparison.Ordinal) && c.Contains("more than 32 attacks", StringComparison.Ordinal));
        Assert.Equal(VillagerCombatMode.Fighting, f.Get(Gunther)!.Mode);
        // a refusal while the order is given refuses the order, as the reach variant's always did
        var r = f.Fight(V(Hannah), new VillagerFightOrder.Escort(Player), new VillagerFightOptions(), mod);
        Assert.False(r.Ok);
        Assert.Contains("more than 32 attacks", r.Reason);
        Assert.Null(f.Get(Hannah));
        g.ArsenalRefuses = null;
        // stood down: no order, nothing to set
        Assert.True(f.Stand(Gunther, mod).Ok);
        g.Sets.Clear();
        Assert.False(f.Rearm(Gunther));
        Assert.Empty(g.Sets);
    }
}

/// <summary>VillagerCombat's style hooks are lane vc-anim's VillagerMoves (docs/kiln/services/villager-moves.md, "The internal
/// contract"): GameVillagerCombat.Moves refuses with WhyNot's words and gives VillagerMoves.Arsenal's id, which Values sets on
/// the fighter (CreatureRef.Arsenal). Through VillagerMoves' seams; no native table.</summary>
[Collection("VillagerMoves")]
public sealed class VillagerCombatStyleTests : IDisposable
{
    private readonly Func<PlayerAnimGraphState> _graph = VillagerMoves.Graph;
    private readonly Func<uint, bool> _enters = VillagerMoves.Enters;
    private readonly Func<string> _why = VillagerMoves.GraphWhy;
    private readonly Func<Guid, ArsenalSpec, string, Guid> _write = VillagerMoves.Write;
    private readonly Func<EntityId, (bool Known, Guid? Graph)> _graphOf = VillagerMoves.TemplateGraph;
    private readonly Func<Guid, AnimationGraphInfo?> _graphInfo = VillagerMoves.GraphInfo;
    private readonly Func<AnimationGraphInfo, uint, bool?> _entersIn = VillagerMoves.EntersIn;
    private readonly Action<string> _say = VillagerMoves.Say;
    private readonly List<string> _said = [];
    private readonly List<(Guid Id, string Source)> _written = [];
    private static readonly EntityId Him = new(4660);

    public VillagerCombatStyleTests()
    {
        VillagerMoves.Reset();
        VillagerMoves.Graph = () => PlayerAnimGraphState.Merged;
        VillagerMoves.Enters = _ => true;
        VillagerMoves.TemplateGraph = _ => (false, null);
        VillagerMoves.Say = _said.Add;
        VillagerMoves.Write = (id, _, source) =>
        {
            _written.Add((id, source));
            return id;
        };
    }

    public void Dispose()
    {
        VillagerMoves.Graph = _graph;
        VillagerMoves.Enters = _enters;
        VillagerMoves.GraphWhy = _why;
        VillagerMoves.Write = _write;
        VillagerMoves.TemplateGraph = _graphOf;
        VillagerMoves.GraphInfo = _graphInfo;
        VillagerMoves.EntersIn = _entersIn;
        VillagerMoves.Say = _say;
        VillagerMoves.Reset();
    }

    [Fact]
    public void AVillagerIsJudgedByTheGraphHeReallyUses()
    {
        var game = new GameVillagerCombat();
        var mods = new AnimationGraphInfo(new Guid("0d8e1b7a-1111-2222-3333-444455556666"), AnimationGraphSource.Mod, "othermod", "879f3c947c7cb635");
        var daggers = VillagerMoves.Find("dualDaggers")!;
        VillagerMoves.TemplateGraph = _ => (true, mods.Graph);
        VillagerMoves.GraphInfo = g => g == mods.Graph ? mods : null;
        VillagerMoves.EntersIn = (_, id) => id != daggers.Moves[1].StateId;
        var why = game.Moves(Him, VillagerFightStyle.DualDaggers, out var none);
        Assert.Equal(Guid.Empty, none);
        Assert.Contains("othermod's animation graph", why);
        Assert.Contains("Attack_Dual_Daggers_02", why);
        Assert.DoesNotContain("Attack_Dual_Daggers_01", why);
        Assert.Empty(_written);
        // his own graph has the moves: Kiln's merge being off says nothing about him
        VillagerMoves.Graph = () => PlayerAnimGraphState.Off;
        VillagerMoves.EntersIn = (_, _) => true;
        Assert.Null(game.Moves(Him, VillagerFightStyle.DualDaggers, out var arsenal));
        Assert.Equal(daggers.Arsenal, arsenal);
    }

    [Fact]
    public void AVillagerWithoutAGraphIsRefusedAndTheVillagersOwnGraphIsJudgedByTheMerge()
    {
        var game = new GameVillagerCombat();
        VillagerMoves.GraphInfo = _ => null;
        VillagerMoves.TemplateGraph = _ => (true, null);
        Assert.Contains("has no animation graph", game.Moves(Him, VillagerFightStyle.Unarmed, out var none));
        Assert.Equal(Guid.Empty, none);
        Assert.Null(VillagerMoves.GraphOfVillager(Him));
        // a style that has no moves here keeps its own reason
        Assert.Equal(VillagerMoves.WhyNot("hammer"), game.Moves(Him, VillagerFightStyle.Hammer, out _));
        Assert.Empty(_written);
        // the villagers' own graph is judged by the merge
        VillagerMoves.TemplateGraph = _ => (true, PlayerAnimStates.VillagerGraphId);
        Assert.Null(game.Moves(Him, VillagerFightStyle.Unarmed, out _));
        VillagerMoves.Graph = () => PlayerAnimGraphState.Off;
        Assert.Equal(VillagerMoves.WhyNot("unarmed"), game.Moves(Him, VillagerFightStyle.Unarmed, out _));
        Assert.Empty(_said);
    }

    [Fact]
    public void AGraphThatCannotBeToldOrReadTakesTheOrderAndSaysSo()
    {
        var game = new GameVillagerCombat();
        // a data rule's graph that is not served here, or that this kiln.playeranim cannot be asked about
        var other = new Guid("0d8e1b7a-1111-2222-3333-444455556666");
        VillagerMoves.GraphInfo = _ => null;
        VillagerMoves.TemplateGraph = _ => (true, other);
        Assert.Null(game.Moves(Him, VillagerFightStyle.Unarmed, out var arsenal));
        Assert.Equal(VillagerMoves.Find("unarmed")!.Arsenal, arsenal);
        Assert.Null(game.Moves(Him, VillagerFightStyle.Unarmed, out _));
        Assert.Contains($"{other:D}", Assert.Single(_said.Distinct()));
        // he whose graph cannot be told, while the villagers' graph has no moves: taken too, and said
        _said.Clear();
        VillagerMoves.TemplateGraph = _ => (false, null);
        VillagerMoves.Graph = () => PlayerAnimGraphState.Off;
        Assert.Null(game.Moves(Him, VillagerFightStyle.Unarmed, out _));
        Assert.Contains("cannot tell", Assert.Single(_said));
        // served, and its bytes do not decode: what it enters cannot be told either
        _said.Clear();
        VillagerMoves.TemplateGraph = _ => (true, other);
        VillagerMoves.GraphInfo = g => new AnimationGraphInfo(g, AnimationGraphSource.Mod, "othermod", "879f3c947c7cb635");
        VillagerMoves.EntersIn = (_, _) => null;
        Assert.Null(game.Moves(Him, VillagerFightStyle.Unarmed, out _));
        Assert.Contains($"{other:D}", Assert.Single(_said));
        VillagerMoves.Graph = () => PlayerAnimGraphState.Merged;
        Assert.True(VillagerMoves.EnteredBy(Him)!(0x5e840c07u));  // his downed poses go by the villagers' graph
        // a style whose hits cannot land is refused whatever the graph
        Assert.NotNull(game.Moves(Him, VillagerFightStyle.Hammer, out _));
    }

    [Fact]
    public void ADownedVillagerPlaysWhatTheGraphOnHisTemplateEnters()
    {
        var copy = new AnimationGraphInfo(new Guid("0d8e1b7a-1111-2222-3333-444455556666"), AnimationGraphSource.Mod, "othermod", "879f3c947c7cb635");
        var find = VillagerDownedPoses.Find;
        try
        {
            VillagerDownedPoses.Find = name => name switch
            {
                "SM_Main/Die_FullBody" => [new PlayerAnimGameState("SM_Main", "Die_FullBody", PlayerAnimStateKind.State, [0x5e840c07u])],
                "SM_Die_Idle_Fullbody/Death_Loop" => [new PlayerAnimGameState("SM_Die_Idle_Fullbody", "Death_Loop", PlayerAnimStateKind.State, [0x7af03811u])],
                _ => [],
            };
            VillagerMoves.TemplateGraph = _ => (true, copy.Graph);
            VillagerMoves.GraphInfo = g => g == copy.Graph ? copy : null;
            // the merge is off and his own copy has the fall only: he falls, without the lying loop
            VillagerMoves.Graph = () => PlayerAnimGraphState.Off;
            VillagerMoves.EntersIn = (_, id) => id == 0x5e840c07u;
            Assert.Equal((0x5e840c07u, 0u), VillagerDownedPoses.Resolve(Him));
            // the merge is on and his own graph has neither: nothing is asked of him
            VillagerMoves.Graph = () => PlayerAnimGraphState.Merged;
            VillagerMoves.EntersIn = (_, _) => false;
            Assert.Equal((0u, 0u), VillagerDownedPoses.Resolve(Him));
            // his template names no graph
            VillagerMoves.TemplateGraph = _ => (true, null);
            Assert.Equal((0u, 0u), VillagerDownedPoses.Resolve(Him));
            // the villagers' own graph: the merge
            VillagerMoves.TemplateGraph = _ => (true, PlayerAnimStates.VillagerGraphId);
            Assert.Equal((0x5e840c07u, 0x7af03811u), VillagerDownedPoses.Resolve(Him));
            VillagerMoves.Graph = () => PlayerAnimGraphState.Untouched;
            Assert.Equal((0u, 0u), VillagerDownedPoses.Resolve(Him));
        }
        finally
        {
            VillagerDownedPoses.Find = find;
        }
    }

    [Fact]
    public void TheStylesArsenalIsVillagerMovesAndAStyleThatCannotPlayIsRefused()
    {
        var game = new GameVillagerCombat();
        // the moves that land: their arsenal, written once
        Assert.Null(game.Moves(Him, VillagerFightStyle.SwordAndShield, out var sword));
        Assert.Equal(VillagerMoves.Find("swordAndShield")!.Arsenal, sword);
        Assert.Null(game.Moves(Him, VillagerFightStyle.SwordAndShield, out _));
        Assert.Null(game.Moves(Him, VillagerFightStyle.Unarmed, out var fists));
        Assert.Null(game.Moves(Him, VillagerFightStyle.DualDaggers, out var daggers));
        Assert.Equal([(sword, "kiln:villager-moves/swordAndShield"), (fists, "kiln:villager-moves/unarmed"),
            (daggers, "kiln:villager-moves/dualDaggers")], _written);
        Assert.Equal(sword, VillagerCombat.StyleArsenal(VillagerFightStyle.SwordAndShield));
        // greatsword and hammer: refused with VillagerMoves' words, nothing written, no arsenal
        Assert.Equal(VillagerMoves.WhyNot("greatsword"), game.Moves(Him, VillagerFightStyle.Greatsword, out var none));
        Assert.Equal(Guid.Empty, none);
        Assert.NotNull(game.Moves(Him, VillagerFightStyle.Hammer, out _));
        Assert.Equal(3, _written.Count);
        // the villager graph without the merge: every style is refused with the merge's reason
        VillagerMoves.Reset();
        VillagerMoves.TemplateGraph = _ => (true, PlayerAnimStates.VillagerGraphId);
        VillagerMoves.Graph = () => PlayerAnimGraphState.Untouched;
        Assert.Equal(VillagerMoves.WhyNot("unarmed"), game.Moves(Him, VillagerFightStyle.Unarmed, out _));
        // the arsenal writer's refusal is the order's
        VillagerMoves.Graph = () => PlayerAnimGraphState.Merged;
        VillagerMoves.Write = (_, _, _) => throw new ArgumentException("arsenal villager-dualDaggers: no such sequence");
        Assert.Equal("arsenal villager-dualDaggers: no such sequence", game.Moves(Him, VillagerFightStyle.DualDaggers, out _));
    }

    [Fact]
    public void DownedPosesResolveFromLiveGraphAndVerifyVillagerEntry()
    {
        var find = VillagerDownedPoses.Find;
        VillagerMoves.TemplateGraph = _ => (true, PlayerAnimStates.VillagerGraphId);
        VillagerMoves.GraphInfo = _ => null;
        try
        {
            VillagerMoves.Graph = () => PlayerAnimGraphState.Untouched;
            VillagerDownedPoses.Find = _ => [new PlayerAnimGameState("SM_Main", "Die_FullBody", PlayerAnimStateKind.State, [0x5e840c07u])];
            VillagerMoves.Enters = _ => true;
            Assert.Equal((0u, 0u), VillagerDownedPoses.Resolve(Him));

            VillagerMoves.Graph = () => PlayerAnimGraphState.Merged;
            VillagerDownedPoses.Find = name => name switch
            {
                "SM_Main/Die_FullBody" => [new PlayerAnimGameState("SM_Main", "Die_FullBody", PlayerAnimStateKind.State, [0x5e840c07u])],
                "SM_Die_Idle_Fullbody/Death_Loop" => [new PlayerAnimGameState("SM_Die_Idle_Fullbody", "Death_Loop", PlayerAnimStateKind.State, [0x7af03811u])],
                _ => [],
            };
            VillagerMoves.Enters = id => id is 0x5e840c07u or 0x7af03811u;
            Assert.Equal((0x5e840c07u, 0x7af03811u), VillagerDownedPoses.Resolve(Him));

            // Fallback to SM_Main/Die_Idle_Fullbody when Death_Loop is absent
            VillagerDownedPoses.Find = name => name switch
            {
                "SM_Main/Die_FullBody" => [new PlayerAnimGameState("SM_Main", "Die_FullBody", PlayerAnimStateKind.State, [0x5e840c07u])],
                "SM_Main/Die_Idle_Fullbody" => [new PlayerAnimGameState("SM_Main", "Die_Idle_Fullbody", PlayerAnimStateKind.State, [0x7af03811u, 0x0ec76e67u])],
                _ => [],
            };
            Assert.Equal((0x5e840c07u, 0x7af03811u), VillagerDownedPoses.Resolve(Him));
        }
        finally
        {
            VillagerDownedPoses.Find = find;
        }
    }
}
