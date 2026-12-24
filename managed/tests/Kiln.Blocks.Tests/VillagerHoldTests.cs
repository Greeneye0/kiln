// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Blocks.Tests;

/// <summary>Villager.GoTo with a hold and a Follow's hold (Kiln.Creatures' VillagerHolds) without a game: the spot, the
/// GoTo it sends and sends again, the end of a hold, kiln.routines' hold per villager (a spot, a Follow, or both), and
/// which states a Follow's first look wakes. What the hold does at the villager's decisions is kiln.routines' (its host
/// tests: native/services/routines/tests).</summary>
public sealed class VillagerHoldTests
{
    private sealed class Game
    {
        public long Now = 1_000_000;
        public readonly Dictionary<EntityId, WorldPosition> Positions = [];
        public readonly Dictionary<EntityId, VillagerState> States = [];
        public readonly List<(uint Npc, WorldPosition At)> GoTos = [];
        public readonly List<uint> Held = [], Released = [];
        public bool HoldTakes = true, Available = true;
        // the game's leash (since review): a home, the leash the villager reads, HoldAt's layer
        public long Session = 1;
        public WorldPosition? Home;
        public double TemplateLeash = 51;
        public double? Layer;                      // HoldAt's layer (bed radius) while on
        public double? ModOnTop;                   // a mod's SetRanges(bed) written over it
        public bool CopiesWork = true;
        public readonly List<double> Widens = [];
        public int Narrows, NarrowAlls;
        public readonly List<string> Warnings = [];
        // since 0.2.0-dev.32 (Living Legends #44): the game's teleports, Kiln's teleport back, the event
        public readonly Dictionary<EntityId, int> Teleports = [];      // TeleportCount.counter
        public bool CanTeleport = true;
        public readonly List<WorldPosition> Returns = [];             // Kiln's own teleports (the engine's)
        public TaskCompletionSource<TeleportResult>? Returning;
        public readonly List<VillagerHoldMovedEvent> Moved = [];
        public Action<VillagerHoldMovedEvent>? OnMoved;
        public readonly List<VillagerHoldUnreachableEvent> Unreachable = [];
        public Action<VillagerHoldUnreachableEvent>? OnUnreachable;
        public int StateReads;
        public VoxelRayResult Ray = new(false, "NotLoaded", null);
        public Func<VoxelRayResult>? RayAnswer;
        public readonly List<(WorldPosition From, double Down)> Rays = [];

        /// <summary>The game's teleport (its unstuck step, its leash): he is there, his counter goes up.</summary>
        public void GameTeleports(WorldPosition to)
        {
            Positions[E] = to;
            Teleports[E] = Teleports.GetValueOrDefault(E) + 1;
        }

        /// <summary>Kiln's teleport back lands at <paramref name="at"/> (the ground search's choice).</summary>
        public void Lands(WorldPosition at)
        {
            GameTeleports(at);
            Returning!.SetResult(new TeleportResult(TeleportStatus.Moved, E, at, Returns[^1], at.DistanceTo(Returns[^1]),
                TeleportFlags.None, 3, ""));
        }

        public VillagerHolds Holds() => new()
        {
            GroundBelow = (from, down) =>
            {
                Rays.Add((from, down));
                return RayAnswer?.Invoke() ?? Ray;
            },
            TeleportsOf = e => Teleports.TryGetValue(e, out var c) ? c : null,
            MoveTo = (_, at) =>
            {
                if (!CanTeleport) return null;
                Returns.Add(at);
                Returning = new TaskCompletionSource<TeleportResult>();
                return Returning.Task;
            },
            Post = ev =>
            {
                if (ev is VillagerHoldMovedEvent m)
                {
                    Moved.Add(m);
                    OnMoved?.Invoke(m);
                }
                if (ev is VillagerHoldUnreachableEvent u)
                {
                    Unreachable.Add(u);
                    OnUnreachable?.Invoke(u);
                }
            },
            Clock = () => Now,
            PositionOf = e => Positions.TryGetValue(e, out var p) ? p : null,
            StateOf = e =>
            {
                StateReads++;
                return States.TryGetValue(e, out var s) ? s : VillagerState.Invalid;
            },
            SendGoTo = (npc, at) => GoTos.Add((npc, at)),
            NativeHold = npc =>
            {
                if (HoldTakes) Held.Add(npc);
                return HoldTakes;
            },
            NativeRelease = npc => Released.Add(npc),
            Available = () => Available,
            CurrentMod = () => null,
            Session = () => Session,
            HomeOf = _ => Home,
            LeashOf = _ => ModOnTop is { } m ? Math.Max(8, m) + 1 : Layer is { } l ? Math.Max(TemplateLeash, l + 1) : TemplateLeash,
            Widen = (_, r) =>
            {
                Widens.Add(r);
                if (!CopiesWork) return false;
                Layer = r;
                ModOnTop = null;  // Kiln's layer is the one written last now
                return true;
            },
            Narrow = _ =>
            {
                Narrows++;
                Layer = null;
                return true;
            },
            NarrowAll = () =>
            {
                NarrowAlls++;
                Layer = null;
            },
            Warn = Warnings.Add,
        };
    }

    private static readonly EntityId E = new(42);
    private const uint Npc = 0x672da6c9;
    private static readonly WorldPosition Spot = new(100, 20, 100);

    private static Villager V() => new(E, Npc);

    [Fact]
    public void AHoldWalksToItsSpotOnceAndHoldsTheVillagerInKilnRoutines()
    {
        var g = new Game();
        var h = g.Holds();
        h.Start(V(), Spot, TimeSpan.FromSeconds(60));
        Assert.Equal([(Npc, Spot)], g.GoTos);
        Assert.Equal([Npc], g.Held);
        Assert.True(h.IsHeld(E));
        Assert.True(h.NativeOn(E));
    }

    [Fact]
    public void OffItsSpotItIsSentBackAtMostEveryFewSecondsAndNeverMovedOtherwise()
    {
        var g = new Game();
        var h = g.Holds();
        h.Start(V(), Spot, TimeSpan.FromMinutes(5));
        g.GoTos.Clear();
        // the game's walk ends about 3 m short: that is on the spot
        g.Positions[E] = new WorldPosition(102.5, 20, 101.5);
        g.States[E] = VillagerState.Idle;
        for (var i = 0; i < 10; i++)
        {
            g.Now += VillagerHolds.PumpMs;
            h.Pump();
        }
        Assert.Empty(g.GoTos);
        // a neighbour called it over (12 m away): the GoTo again, then not before ResendMs has passed
        g.Positions[E] = new WorldPosition(112, 20, 100);
        g.Now += VillagerHolds.PumpMs;
        h.Pump();
        Assert.Equal([(Npc, Spot)], g.GoTos);
        g.Now += VillagerHolds.PumpMs;
        h.Pump();
        Assert.Single(g.GoTos);
        g.Now += VillagerHolds.ResendMs;
        h.Pump();
        Assert.Equal(2, g.GoTos.Count);
        // on another floor (4.5 m up) counts as off the spot too
        g.Positions[E] = new WorldPosition(100, 24.5, 100);
        g.Now += VillagerHolds.ResendMs;
        h.Pump();
        Assert.Equal(3, g.GoTos.Count);
        Assert.Single(g.Held);  // one hold all along
    }

    [Fact]
    public void TheHoldEndsWithItsTimeAndWithTheVillagersDespawn()
    {
        var g = new Game();
        var h = g.Holds();
        g.Positions[E] = Spot;
        h.Start(V(), Spot, TimeSpan.FromSeconds(10));
        g.Now += 9_000;
        h.Pump();
        Assert.True(h.IsHeld(E));
        g.Now += 2_000;
        h.Pump();
        Assert.False(h.IsHeld(E));
        Assert.Equal([Npc], g.Released);
        Assert.Equal(0, h.Count);
        // gone from the world
        var k = g.Holds();
        g.Released.Clear();
        k.Start(V(), Spot, Timeout.InfiniteTimeSpan);
        g.Positions.Remove(E);
        g.Now += VillagerHolds.PumpMs;
        k.Pump();
        Assert.False(k.IsHeld(E));
        Assert.Equal([Npc], g.Released);
    }

    [Fact]
    public void AnInfiniteHoldLastsUntilItIsEnded()
    {
        var g = new Game();
        var h = g.Holds();
        g.Positions[E] = Spot;
        h.Start(V(), Spot, Timeout.InfiniteTimeSpan);
        g.Now += (long)TimeSpan.FromDays(30).TotalMilliseconds;
        h.Pump();
        Assert.True(h.IsHeld(E));
        h.End(E);
        Assert.False(h.IsHeld(E));
        Assert.Equal([Npc], g.Released);
        h.End(E);  // again: nothing
        Assert.Single(g.Released);
    }

    [Fact]
    public void AFollowAndASpotShareTheVillagersOneHold()
    {
        var g = new Game();
        var h = g.Holds();
        h.Retain(E, Npc, VillagerHolds.ForFollow);
        Assert.Equal([Npc], g.Held);
        Assert.False(h.IsHeld(E));  // IsHeld of the spot; Villager.IsHeld adds IsFollowing
        Assert.True(h.NativeOn(E));
        h.Retain(E, Npc, VillagerHolds.ForSpot);
        Assert.Single(g.Held);
        h.Drop(E, VillagerHolds.ForSpot);
        Assert.Empty(g.Released);  // the Follow still holds it
        h.Drop(E, VillagerHolds.ForFollow);
        Assert.Equal([Npc], g.Released);
        // a hold kiln.routines did not take is not released either
        g.HoldTakes = false;
        g.Released.Clear();
        h.Retain(E, Npc, VillagerHolds.ForFollow);
        h.Drop(E, VillagerHolds.ForFollow);
        Assert.Empty(g.Released);
    }

    [Fact]
    public void AWorldStopForgetsEveryHoldWithoutReleasing()
    {
        var g = new Game();
        var h = g.Holds();
        h.Start(V(), Spot, TimeSpan.FromSeconds(30));
        h.Clear();
        Assert.False(h.IsHeld(E));
        Assert.Empty(g.Released);  // kiln.routines forgets its own holds when the world stops
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void AHoldNotPositiveIsABadArgument(int seconds)
    {
        var g = new Game();
        var h = g.Holds();
        Assert.Throws<ArgumentOutOfRangeException>(() => h.Start(V(), Spot, TimeSpan.FromSeconds(seconds)));
        Assert.Throws<ArgumentOutOfRangeException>(() => h.Start(V(), new WorldPosition(double.NaN, 0, 0), TimeSpan.FromSeconds(5)));
        Assert.Empty(g.GoTos);
        Assert.Empty(g.Held);
    }

    [Fact]
    public void AHoldLongerThanADayIsTakenWithAWarning()
    {
        var g = new Game();
        var h = g.Holds();
        h.Start(V(), Spot, TimeSpan.FromSeconds(90_000));
        Assert.True(h.IsHeld(E));
        Assert.NotEmpty(g.Warnings);
    }

    [Fact]
    public void WithoutKilnRoutinesHoldsTheCallThrowsNamingTheCapability()
    {
        var g = new Game { Available = false };
        var h = g.Holds();
        var x = Assert.Throws<KilnUnavailableException>(() => h.Start(V(), Spot, TimeSpan.FromSeconds(5)));
        Assert.Equal(Villagers.HoldCapability, x.Capability);
        Assert.Empty(g.GoTos);
    }

    [Theory]
    [InlineData(VillagerState.Sleep, false, true)]
    [InlineData(VillagerState.FindBed, false, true)]
    [InlineData(VillagerState.Sleep, true, true)]
    [InlineData(VillagerState.Sitting, true, true)]
    [InlineData(VillagerState.Interacting, true, true)]
    [InlineData(VillagerState.NpcSocializing, true, true)]
    [InlineData(VillagerState.GoToTarget, true, true)]
    [InlineData(VillagerState.Sitting, false, false)]
    [InlineData(VillagerState.Idle, true, false)]
    [InlineData(VillagerState.Roam, true, false)]
    [InlineData(VillagerState.Start, true, false)]       // the game ignores a GoTo there
    [InlineData(VillagerState.AvoidWater, true, false)]  // the game's safety states stay the game's
    [InlineData(VillagerState.WaitingCloseToPlayer, true, false)]
    public void AFollowWakesASleeperAlwaysAndABusyVillagerAtItsFirstLook(VillagerState state, bool first, bool wakes) =>
        Assert.Equal(wakes, VillagerHolds.WantsWaking(state, first));

    // ---- review (0.2.0-dev.31.33): HoldAt widens the game's leash for a far spot, as Stay does ----

    private static readonly WorldPosition Home = new(0, 20, 0);

    [Fact]
    public void ASpotFartherThanTheLeashWidensHoldAtsOwnLayerAndTheEndNarrowsIt()
    {
        var g = new Game { Home = Home };
        var h = g.Holds();
        h.Start(V(), Spot, TimeSpan.FromMinutes(5));  // 141 m from home: beyond the game's 51 m
        Assert.Equal([256.0], g.Widens);
        Assert.Equal(256.0, h.Widened(E));
        g.Positions[E] = Spot;
        g.Now += VillagerHolds.PumpMs;
        h.Pump();
        Assert.Single(g.Widens);  // read, not written again
        h.End(E);
        Assert.Equal(1, g.Narrows);
        Assert.Null(g.Layer);
    }

    // Villager.SetHome (since 0.2.0-dev.31.33, ll-api2): a home set during a hold is the one its layer has to reach from.
    [Fact]
    public void AHomeSetFartherFromTheSpotDuringAHoldWidensItsLayerAgain()
    {
        var g = new Game { Home = Home };
        var h = g.Holds();
        h.Start(V(), Spot, TimeSpan.FromMinutes(5));  // 141 m from home: 256
        g.Positions[E] = Spot;
        g.Home = Spot with { X = Spot.X + 400 };       // SetHome's write landed: 400 m from the spot
        g.Now += VillagerHolds.PumpMs;
        h.Pump();
        Assert.Equal([256.0, 512.0], g.Widens);
        Assert.Equal(512.0, h.Widened(E));
        g.Home = Spot with { X = Spot.X - 20 };        // back near the spot: the wider layer stays until the hold ends
        g.Now += VillagerHolds.PumpMs;
        h.Pump();
        Assert.Equal(2, g.Widens.Count);
    }

    [Fact]
    public void ASpotNearHomeWidensNothing()
    {
        var g = new Game { Home = Spot with { X = Spot.X - 20 } };
        var h = g.Holds();
        h.Start(V(), Spot, TimeSpan.FromMinutes(5));
        g.Positions[E] = Spot;
        g.Now += VillagerHolds.PumpMs;
        h.Pump();
        h.End(E);
        Assert.Empty(g.Widens);
        Assert.Equal(0, g.Narrows);
    }

    [Fact]
    public void AModsSetRangesWrittenOverHoldAtsLayerIsUndoneAtTheNextPump()
    {
        var g = new Game { Home = Home };
        var h = g.Holds();
        h.Start(V(), Spot, Timeout.InfiniteTimeSpan);
        g.Positions[E] = Spot;
        g.ModOnTop = 120;  // the layer written last is the one the game reads: 121 m, and he stands 141 m out
        g.Now += VillagerHolds.PumpMs;
        h.Pump();
        Assert.Equal([256.0, 256.0], g.Widens);
        Assert.Null(g.ModOnTop);
    }

    [Fact]
    public void ARefusedCopyIsAskedOnceAndSaidOnce()
    {
        var g = new Game { Home = Home, CopiesWork = false };
        var h = g.Holds();
        h.Start(V(), Spot, Timeout.InfiniteTimeSpan);
        g.Positions[E] = Spot;
        for (var i = 0; i < 3; i++)
        {
            g.Now += VillagerHolds.PumpMs;
            h.Pump();
        }
        Assert.Single(g.Widens);
        Assert.Single(g.Warnings);
        Assert.True(h.IsHeld(E));  // held anyway: the game's way home may take it, which the docs say
    }

    [Fact]
    public void ItIsNotSentAgainWhileItWalksThere()
    {
        var g = new Game();
        var h = g.Holds();
        h.Start(V(), Spot, Timeout.InfiniteTimeSpan);
        g.GoTos.Clear();
        g.Positions[E] = new WorldPosition(60, 20, 60);
        g.States[E] = VillagerState.Roam;  // the game's GoTo walks in Roam
        for (var i = 0; i < 10; i++)
        {
            g.Now += VillagerHolds.PumpMs;
            h.Pump();
        }
        Assert.Empty(g.GoTos);
        g.States[E] = VillagerState.Idle;  // the walk ended short of the spot
        g.Now += VillagerHolds.PumpMs;
        h.Pump();
        Assert.Equal([(Npc, Spot)], g.GoTos);
    }

    [Fact]
    public void AnOlderWorldsHoldsAreForgottenUnreleasedAndTheirLayersGoBeforeTheNextWorldHolds()
    {
        var g = new Game { Home = Home };
        var h = g.Holds();
        h.Start(V(), Spot, Timeout.InfiniteTimeSpan);
        Assert.NotNull(h.Widened(E));
        // a hosted world loaded again: the same entity id names the same villager, kiln.routines forgot its holds
        g.Session++;
        Assert.False(h.IsHeld(E));
        h.Retain(E, Npc, VillagerHolds.ForFollow);   // a Follow in the next world, before Kiln's first pump there
        Assert.Equal([Npc, Npc], g.Held);            // held again in kiln.routines
        Assert.Empty(g.Released);                    // the older world's hold was not "released" in this one
        g.Now += VillagerHolds.PumpMs;
        h.Pump();
        Assert.Equal(1, g.NarrowAlls);               // the older world's layer went
        Assert.True(h.NativeOn(E));
        // and an older world's entry alone goes at the next world's first pump
        var k = g.Holds();
        k.Start(V(), Spot, Timeout.InfiniteTimeSpan);
        g.Session++;
        g.Now += VillagerHolds.PumpMs;
        k.Pump();
        Assert.Equal(0, k.Count);
        Assert.Equal(2, g.NarrowAlls);
        Assert.Empty(g.Released);
    }

    [Fact]
    public void AWorldStopTakesHoldAtsLayersWithTheHolds()
    {
        var g = new Game { Home = Home };
        var h = g.Holds();
        h.Start(V(), Spot, Timeout.InfiniteTimeSpan);
        h.Clear();
        Assert.Equal(1, g.NarrowAlls);
        Assert.Empty(g.Released);
    }

    // ---- Living Legends #44 (0.2.0-dev.32): the game's unstuck step teleports a held villager home ----

    // alchemist01 at a spot 38 m from his home, inside the game's 51 m leash
    private static readonly WorldPosition Basement = new(3229.4, 829.0, 2063.9), HisHome = new(3196.8, 833.4, 2083.6);

    private static (Game G, VillagerHolds H) Held(WorldPosition spot)
    {
        var g = new Game { Home = HisHome };
        g.Positions[E] = spot;
        g.States[E] = VillagerState.Idle;
        g.Teleports[E] = 7;
        var h = g.Holds();
        h.Start(V(), spot, TimeSpan.FromMinutes(10));
        g.GoTos.Clear();
        return (g, h);
    }

    private static void Look(Game g, VillagerHolds h, int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            g.Now += VillagerHolds.PumpMs;
            h.Pump();
        }
    }

    [Fact]
    public void ASpotInsideTheGamesLeashButNearItsEdgeWidensItAnyway()
    {
        // the issue's first question: 38 m + HoldRadius is within LeashTrigger of the 51 m leash, so it widens (guard test)
        var (g, h) = Held(Basement);
        Assert.Equal([256.0], g.Widens);
        Assert.Equal(256.0, h.Widened(E));
    }

    [Fact]
    public void TheGamesTeleportHomeOfAHeldVillagerIsToldAndKilnTakesHimBack()
    {
        var (g, h) = Held(Basement);
        Look(g, h, 3);
        Assert.Empty(g.Moved);
        g.GameTeleports(HisHome);           // the unstuck step's second teleport: home
        Look(g, h);
        var m = Assert.Single(g.Moved);
        Assert.Equal(VillagerHoldMove.Home, m.Reason);
        Assert.Equal(Basement, m.Spot);
        Assert.Equal(Basement, m.From);
        Assert.Equal(HisHome, m.To);
        Assert.True(m.Return);
        Assert.Equal([Basement], g.Returns);  // the engine's teleport, at once
        Assert.True(h.IsHeld(E));
        Assert.Empty(g.GoTos);               // no walk while the teleport is on its way
        Look(g, h, 2);
        Assert.Single(g.Returns);
        Assert.Empty(g.GoTos);
        g.Lands(Basement);                   // Kiln's own teleport counts up too: no move of the game's
        Look(g, h, 5);
        Assert.Single(g.Moved);
        Assert.Single(g.Returns);
        Assert.Empty(g.GoTos);
        Assert.Empty(g.Released);
    }

    [Fact]
    public void TheUnstucksOtherTeleportsAreMovesElsewhere()
    {
        var (g, h) = Held(Basement);
        var bed = HisHome with { X = HisHome.X - 9 };
        g.GameTeleports(bed);
        Look(g, h);
        Assert.Equal(VillagerHoldMove.Elsewhere, Assert.Single(g.Moved).Reason);
        Assert.Equal([Basement], g.Returns);
    }

    [Fact]
    public void ATeleportThatLeavesHimOnTheSpotOrBarelyMovesHimIsNoMove()
    {
        var (g, h) = Held(Basement);
        g.GameTeleports(Basement with { X = Basement.X + 1 });   // on the spot
        Look(g, h);
        // walking back after a chat, 20 m off: the unstuck step's first teleport, where he stands
        var stuck = Basement with { X = Basement.X - 20 };
        g.Positions[E] = stuck;
        Look(g, h);
        g.GameTeleports(stuck with { Z = stuck.Z + 0.5 });
        Look(g, h);
        Assert.Empty(g.Moved);
        Assert.Empty(g.Returns);
    }

    [Fact]
    public void AModThatSaysNoReturnGetsTheHoldsWalkBack()
    {
        var (g, h) = Held(Basement);
        g.OnMoved = m => m.Return = false;
        g.GameTeleports(HisHome);
        Look(g, h);
        Assert.Single(g.Moved);
        Assert.Empty(g.Returns);
        Assert.Equal([(Npc, Basement)], g.GoTos);
        Assert.True(h.IsHeld(E));
    }

    [Fact]
    public void AModThatReleasesHimInTheEventGetsNothingMore()
    {
        var (g, h) = Held(Basement);
        g.OnMoved = m => h.End(m.Villager.Entity);
        g.GameTeleports(HisHome);
        Look(g, h);
        Assert.Single(g.Moved);
        Assert.Empty(g.Returns);
        Assert.Empty(g.GoTos);
        Assert.False(h.IsHeld(E));
        Assert.Equal([Npc], g.Released);
    }

    [Fact]
    public void WithoutTheEnginesTeleportTheHoldWalksHimBack()
    {
        var (g, h) = Held(Basement);
        g.CanTeleport = false;
        g.GameTeleports(HisHome);
        Look(g, h);
        Assert.Single(g.Moved);
        Assert.Equal([(Npc, Basement)], g.GoTos);
    }

    [Fact]
    public void KilnTakesHimBackAtMostOnceInTenSeconds()
    {
        var (g, h) = Held(Basement);
        g.GameTeleports(HisHome);
        Look(g, h);
        g.Lands(Basement);
        Look(g, h);
        g.GameTeleports(HisHome);            // again, 2 s later
        Look(g, h);
        Assert.Equal(2, g.Moved.Count);
        Assert.Single(g.Returns);            // not yet: the hold's GoTo meanwhile
        Assert.Equal([(Npc, Basement)], g.GoTos);
        Look(g, h, 7);
        Assert.Single(g.Returns);
        Look(g, h);                          // 10 s after the first
        Assert.Equal(2, g.Returns.Count);
        // he walked back meanwhile: nothing is due any more
        var (g2, h2) = Held(Basement);
        g2.GameTeleports(HisHome);
        Look(g2, h2);
        g2.Lands(Basement);
        Look(g2, h2);
        g2.GameTeleports(HisHome);
        Look(g2, h2);
        g2.Positions[E] = Basement;
        Look(g2, h2, 12);
        Assert.Single(g2.Returns);
    }

    [Fact]
    public void RenewingTheSameHoldKeepsTheReturnInFlightAndTheNextReturnDue()
    {
        var (g, h) = Held(Basement);
        g.GameTeleports(HisHome);
        Look(g, h);
        h.Start(V(), Basement, TimeSpan.FromMinutes(10));
        Assert.Empty(g.GoTos);
        g.Lands(Basement);
        Look(g, h);

        g.GameTeleports(HisHome);
        Look(g, h);
        Assert.Single(g.Returns);
        h.Start(V(), Basement, TimeSpan.FromMinutes(10));
        Look(g, h, 8);
        Assert.Equal([Basement, Basement], g.Returns);
    }

    [Fact]
    public void FrequentRenewalDoesNotPostponeTheRecoveryPoll()
    {
        var (g, h) = Held(Basement);
        g.GameTeleports(HisHome);
        Look(g, h);
        g.Lands(Basement);
        Look(g, h);

        g.GameTeleports(HisHome);
        Look(g, h);
        Assert.Single(g.Returns);
        for (var i = 0; i < 20; i++)
        {
            g.Now += VillagerHolds.PumpMs / 2;
            h.Start(V(), Basement, TimeSpan.FromMinutes(10));
            h.Pump();
        }
        Assert.Equal([Basement, Basement], g.Returns);
    }

    [Fact]
    public void ARenewalThatSendsItsGoToStartsTheResendPaceAgain()
    {
        // off the spot by a chat: the hold's GoTo 4 s after the start, then every 4 s
        var (g, h) = Held(Basement);
        g.Positions[E] = Basement with { X = Basement.X + 12 };
        Look(g, h, 4);
        Assert.Single(g.GoTos);
        Look(g, h, 3);
        // the same spot again (Living Legends' next station cycle) sends its GoTo: the next one waits the full 4 s, as
        // a first hold's does, not the second left of the hold it renews
        h.Start(V(), Basement, TimeSpan.FromMinutes(10));
        Assert.Equal(2, g.GoTos.Count);
        Look(g, h, 3);
        Assert.Equal(2, g.GoTos.Count);
        Look(g, h);
        Assert.Equal(3, g.GoTos.Count);
    }

    [Fact]
    public void WhereKilnsTeleportLandedCountsAsTheSpot()
    {
        var (g, h) = Held(Basement);
        g.GameTeleports(HisHome);
        Look(g, h);
        var landing = Basement with { Y = Basement.Y + 5.5 };  // the ground search found the floor above
        g.Lands(landing);
        Look(g, h, 10);
        Assert.Empty(g.GoTos);               // no walk that would get stuck again
        Assert.Single(g.Moved);
        // the same spot again (Living Legends' next station cycle): the landing still counts
        h.Start(V(), Basement, TimeSpan.FromMinutes(10));
        Assert.Empty(g.GoTos);
        Look(g, h, 10);
        Assert.Empty(g.GoTos);
        // off it by a chat: walked back to the spot itself
        g.Positions[E] = landing with { X = landing.X + 12 };
        Look(g, h);
        Assert.Equal([(Npc, Basement)], g.GoTos);
    }

    [Fact]
    public void WithoutATeleportCountAJumpCountsAsATeleport()
    {
        var (g, h) = Held(Basement);
        g.Teleports.Clear();
        h.Start(V(), Basement, TimeSpan.FromMinutes(10));  // no counter from the start
        g.Positions[E] = Basement with { X = Basement.X + 6 };  // walked a little: no move
        Look(g, h);
        Assert.Empty(g.Moved);
        g.Positions[E] = HisHome;            // 38 m in a second
        Look(g, h);
        Assert.Equal(VillagerHoldMove.Home, Assert.Single(g.Moved).Reason);
    }

    [Fact]
    public void BeyondALeashKilnCannotWidenTheReturnIsOffByDefault()
    {
        // the game's way home would take him straight back: no teleport back and forth every 10 s
        var g = new Game { Home = Home, CopiesWork = false };
        g.Positions[E] = Spot;                   // 141 m from home, the leash 51 m
        g.Teleports[E] = 1;
        var h = g.Holds();
        h.Start(V(), Spot, Timeout.InfiniteTimeSpan);
        g.GameTeleports(Home);
        Look(g, h);
        var m = Assert.Single(g.Moved);
        Assert.False(m.Return);
        Assert.Empty(g.Returns);
        // a handler that wants it anyway gets it
        var (g2, h2) = (new Game { Home = Home, CopiesWork = false }, (VillagerHolds?)null);
        g2.Positions[E] = Spot;
        g2.Teleports[E] = 1;
        g2.OnMoved = e => e.Return = true;
        h2 = g2.Holds();
        h2.Start(V(), Spot, Timeout.InfiniteTimeSpan);
        g2.GameTeleports(Home);
        Look(g2, h2);
        Assert.Equal([Spot], g2.Returns);
    }

    // ---- fix-hold-walk (dev.32): INT3g's lab saw a HoldAt villager idle at home, 7 m from his spot, for 2 min. Its cause was
    // the lab's set-up (the spot 46 m up in the air in a new world; out/fix-hold-walk); these pin Kiln's side of it, and
    // the unstuck step near a home, which shows the same symptom in a real game ----

    // INT3g's lab: his home, the spot 7 m off it (home + 5, 0, +5), a second villager of the same pump held by a Follow
    private static readonly WorldPosition LabHome = new(3806, 835, 1504), LabSpot = new(3811, 835, 1509);
    private static readonly EntityId Follower = new(43);
    private const uint FollowerNpc = 0xe66c53b5;

    private static (Game G, VillagerHolds H) HeldAtTheLabSpot()
    {
        var g = new Game { Home = LabHome };
        g.Positions[E] = LabHome;
        g.States[E] = VillagerState.Idle;
        g.Teleports[E] = 3;
        g.Positions[Follower] = LabHome with { X = LabHome.X + 2 };
        g.States[Follower] = VillagerState.Idle;
        var h = g.Holds();
        h.Start(V(), LabSpot, TimeSpan.FromMinutes(10));
        h.Retain(Follower, FollowerNpc, VillagerHolds.ForFollow);
        return (g, h);
    }

    [Fact]
    public void IdleOffHisSpotHeGetsTheGoToEveryFourSecondsForTheWholeHold()
    {
        // guard (the managed half of INT3g's lab, pumped every server step for its 125 s): the GoTo at HoldAt, then one every
        // ResendMs while he stands Idle off the spot; nothing else (no teleport moved him, so no event and no return)
        var (g, h) = HeldAtTheLabSpot();
        var start = g.Now;
        while (g.Now - start < 125_000)
        {
            g.Now += 16;
            h.Pump();
        }
        Assert.All(g.GoTos, x => Assert.Equal((Npc, LabSpot), x));
        Assert.Equal(1 + 125_000 / (int)VillagerHolds.ResendMs, g.GoTos.Count);
        Assert.Empty(g.Moved);
        Assert.Empty(g.Returns);
        Assert.True(h.IsHeld(E));
        // and while the game's GoTo walks him (Roam) nothing is sent
        g.GoTos.Clear();
        g.States[E] = VillagerState.Roam;
        Look(g, h, 20);
        Assert.Empty(g.GoTos);
    }

    [Fact]
    public void TheUnstuckStepsTeleportsNearHisHomeTakeHimToHisSpotToo()
    {
        // his walk to a spot 7 m from home makes no headway from the start: the game's unstuck step teleports him where he
        // stands, then home, then to his bed, each a few centimetres or metres off. No teleport moved him 4 m, so Kiln saw
        // none, sent the GoTo again every 4 s (each one continues the steps) and he stood at home for the whole hold
        var (g, h) = HeldAtTheLabSpot();
        g.GoTos.Clear();
        Look(g, h, 2);
        g.GameTeleports(LabHome with { X = LabHome.X + 0.2 });  // the first: where he stands
        Look(g, h);
        Assert.Empty(g.Moved);                                   // one alone is no move: a walk held up a moment goes on
        Assert.Empty(g.Returns);
        g.GameTeleports(LabHome);                                // the second: home, 0.2 m off
        Look(g, h);
        var m = Assert.Single(g.Moved);
        Assert.Equal(VillagerHoldMove.Home, m.Reason);
        Assert.Equal(LabSpot, m.Spot);
        Assert.Equal(LabHome, m.To);
        Assert.True(m.Return);
        Assert.Equal([LabSpot], g.Returns);                      // the engine's teleport to his spot
        g.Lands(LabSpot);
        Look(g, h, 10);
        Assert.Single(g.Moved);
        Assert.Single(g.Returns);
        Assert.True(h.IsHeld(E));
        Assert.Empty(g.Released);
    }

    [Fact]
    public void TwoOfTheStepsTeleportsBetweenTwoLooksCountAsTwo()
    {
        var (g, h) = HeldAtTheLabSpot();
        Look(g, h);
        g.GameTeleports(LabHome with { X = LabHome.X + 0.1 });   // in place, then home within one second
        g.GameTeleports(LabHome);
        Look(g, h);
        Assert.Equal(VillagerHoldMove.Home, Assert.Single(g.Moved).Reason);
        Assert.Equal([LabSpot], g.Returns);
        // the counter is a byte: 255 -> 1 is two more as well
        var (g2, h2) = HeldAtTheLabSpot();
        g2.Teleports[E] = 255;
        h2.Start(V(), new WorldPosition(3830, 835, 1509), TimeSpan.FromMinutes(10));  // another spot: read afresh
        Look(g2, h2);
        g2.Positions[E] = LabHome with { Z = LabHome.Z + 0.3 };
        g2.Teleports[E] = 1;
        Look(g2, h2);
        Assert.Single(g2.Moved);
    }

    [Fact]
    public void AStepTeleportThenHisArrivalStartsTheCountAgain()
    {
        // the game's steps go back to 0 when a walk reaches its target: so does Kiln's count
        var (g, h) = HeldAtTheLabSpot();
        var onTheWay = LabHome with { X = LabHome.X + 2 };
        g.Positions[E] = onTheWay;
        Look(g, h);
        g.GameTeleports(onTheWay with { Z = onTheWay.Z + 0.3 });  // held up a moment
        Look(g, h);
        g.Positions[E] = LabSpot with { X = LabSpot.X - 1 };       // walked on and arrived
        Look(g, h, 3);
        g.Positions[E] = onTheWay;                                 // a neighbour's call took him off it again
        Look(g, h);
        g.GameTeleports(onTheWay with { Z = onTheWay.Z - 0.3 });  // the first of a new run
        Look(g, h);
        Assert.Empty(g.Moved);
        Assert.Empty(g.Returns);
        // a teleport on the spot is none of them
        var (g2, h2) = HeldAtTheLabSpot();
        g2.Positions[E] = LabSpot;
        Look(g2, h2);
        g2.GameTeleports(LabSpot with { X = LabSpot.X + 0.5 });
        Look(g2, h2);
        g2.Positions[E] = onTheWay;
        Look(g2, h2);
        g2.GameTeleports(onTheWay with { Z = onTheWay.Z + 0.2 });
        Look(g2, h2);
        Assert.Empty(g2.Moved);
    }

    [Fact]
    public void RenewingTheSameHoldKeepsTheStepsCounted()
    {
        // R5-04's renewal (Living Legends' next station cycle) carries the count over, as the game's steps carry over
        var (g, h) = HeldAtTheLabSpot();
        Look(g, h);
        g.GameTeleports(LabHome with { X = LabHome.X + 0.2 });
        Look(g, h);
        h.Start(V(), LabSpot, TimeSpan.FromMinutes(10));
        g.GameTeleports(LabHome);
        Look(g, h);
        Assert.Single(g.Moved);
        Assert.Equal([LabSpot], g.Returns);
    }

    // ---- dev.32.2: failed walks with no unstuck teleport, then one ground ray for the reason ----

    private static (Game G, VillagerHolds H) CannotWalk(WorldPosition target)
    {
        var g = new Game { Ray = new VoxelRayResult(true, null, null) };
        g.Positions[E] = LabHome;
        g.States[E] = VillagerState.Idle;
        g.Teleports[E] = 3;
        var h = g.Holds();
        h.Start(V(), target, Timeout.InfiniteTimeSpan);
        return (g, h);
    }

    [Fact]
    public void ASpotInTheAirPostsOnceAfterThreeStallsAndTheHoldStays()
    {
        var target = LabSpot with { Y = LabSpot.Y + 46 };
        var (g, h) = CannotWalk(target);
        Look(g, h, 11);
        Assert.Empty(g.Unreachable);
        Assert.Empty(g.Rays);  // never queried per tick or resend
        Look(g, h);
        var ev = Assert.Single(g.Unreachable);
        Assert.Equal(E, ev.Villager.Entity);
        Assert.Equal(target, ev.Spot);
        Assert.Equal(LabHome, ev.At);
        Assert.Equal(VillagerHoldUnreachableReason.NoGround, ev.Reason);
        Assert.Equal(3, ev.Attempts);
        Assert.Null(ev.Owner);
        Assert.Equal((target with { Y = target.Y + 2 }, 6.0), Assert.Single(g.Rays));
        Assert.True(h.IsHeld(E));
        Assert.Empty(g.Returns);
        Assert.Empty(g.Moved);
        Assert.Empty(g.Released);
        Look(g, h, 40);
        Assert.Single(g.Unreachable);
        Assert.Single(g.Rays);
        Assert.Equal(14, g.GoTos.Count);  // the existing send pace is unchanged
    }

    [Fact]
    public void AReachableSpotAndAWalkStillInRoamGiveNoEventOrGroundRay()
    {
        var (g, h) = CannotWalk(LabSpot);
        g.States[E] = VillagerState.Roam;
        Look(g, h, 60);  // a long walk is not a failed walk
        Assert.Empty(g.Unreachable);
        Assert.Single(g.GoTos);
        g.Positions[E] = LabSpot;
        g.States[E] = VillagerState.Idle;
        Look(g, h, 20);
        Assert.Empty(g.Unreachable);
        Assert.Empty(g.Rays);
    }

    [Fact]
    public void RenewingTheSameSpotFrequentlyDoesNotRepeatOrPreventTheEvent()
    {
        var (g, h) = CannotWalk(LabSpot);
        for (var i = 0; i < 100; i++)
        {
            g.Now += 500;
            h.Start(V(), LabSpot, TimeSpan.FromMinutes(1));
            h.Pump();
        }
        Assert.Equal(3, Assert.Single(g.Unreachable).Attempts);
        Assert.Single(g.Rays);
        h.Start(V(), LabSpot with { X = LabSpot.X + 0.2 }, Timeout.InfiniteTimeSpan);
        Look(g, h, 20);  // within the same-spot renewal tolerance too
        Assert.Single(g.Unreachable);
        Assert.Single(g.Rays);
    }

    [Fact]
    public void ANewSpotCanPostANewEvent()
    {
        var (g, h) = CannotWalk(LabSpot);
        Look(g, h, 12);
        Assert.Single(g.Unreachable);
        var another = LabSpot with { X = LabSpot.X + 10 };
        h.Start(V(), another, Timeout.InfiniteTimeSpan);
        Look(g, h, 12);
        Assert.Equal(2, g.Unreachable.Count);
        Assert.Equal(another, g.Unreachable[1].Spot);
        Assert.Equal(2, g.Rays.Count);
    }

    [Theory]
    [InlineData(2.0, VillagerHoldUnreachableReason.InsideGround)]  // solid rock above the spot
    [InlineData(0.51, VillagerHoldUnreachableReason.InsideGround)]
    [InlineData(0.5, VillagerHoldUnreachableReason.NoPath)]
    [InlineData(0, VillagerHoldUnreachableReason.NoPath)]        // ground, but his walk cannot get there
    public void TheGroundRayClassifiesRockAndAnOtherwiseBlockedRoute(double hitAboveSpot, VillagerHoldUnreachableReason reason)
    {
        var (g, h) = CannotWalk(LabSpot);
        g.Ray = new VoxelRayResult(true, null, new VoxelRayHit(LabSpot with { Y = LabSpot.Y + hitAboveSpot }, 1, 0, 0));
        Look(g, h, 12);
        Assert.Equal(reason, Assert.Single(g.Unreachable).Reason);
        Assert.Single(g.Rays);
    }

    [Theory]
    [InlineData("BudgetExceeded")]
    [InlineData("FrameBudget")]
    public void ABudgetRefusalRetriesAtTheNextLookBeforePosting(string refusal)
    {
        var (g, h) = CannotWalk(LabSpot);
        g.Ray = new VoxelRayResult(false, refusal, null);
        Look(g, h, 12);
        Assert.Empty(g.Unreachable);
        Assert.Single(g.Rays);
        g.Ray = new VoxelRayResult(true, null, null);
        Look(g, h);
        Assert.Equal(VillagerHoldUnreachableReason.NoGround, Assert.Single(g.Unreachable).Reason);
        Assert.Equal(3, g.Unreachable[0].Attempts);
        Assert.Equal(2, g.Rays.Count);
    }

    [Theory]
    [InlineData("BudgetExceeded")]
    [InlineData("FrameBudget")]
    public void ThreeBudgetRefusalsFallBackToNoPathAndDoNotQueryAgain(string refusal)
    {
        var (g, h) = CannotWalk(LabSpot);
        g.Ray = new VoxelRayResult(false, refusal, null);
        Look(g, h, 14);
        Assert.Equal(VillagerHoldUnreachableReason.NoPath, Assert.Single(g.Unreachable).Reason);
        Assert.Equal(3, g.Rays.Count);
        Look(g, h, 20);
        Assert.Equal(3, g.Rays.Count);
    }

    [Theory]
    [InlineData("BudgetExceeded")]
    [InlineData("FrameBudget")]
    public void ATeleportAndSameSpotRenewalDoNotRefillTheThreeRayBudget(string refusal)
    {
        var (g, h) = CannotWalk(LabSpot);
        g.Ray = new VoxelRayResult(false, refusal, null);
        Look(g, h, 13);
        Assert.Equal(2, g.Rays.Count);
        Assert.Empty(g.Unreachable);
        g.GameTeleports(LabHome);  // the first in-place unstuck teleport, not an arrival or a return
        Look(g, h);
        h.Start(V(), LabSpot, Timeout.InfiniteTimeSpan);
        Look(g, h, 20);
        Assert.Equal(3, g.Rays.Count);
        Assert.Equal(VillagerHoldUnreachableReason.NoPath, Assert.Single(g.Unreachable).Reason);
        Assert.Empty(g.Moved);
        Assert.Empty(g.Returns);
        // An actual arrival, unlike a teleport off the spot, starts a fresh notification and ray budget.
        g.Positions[E] = LabSpot;
        Look(g, h);
        g.Positions[E] = LabHome;
        Look(g, h, 20);
        Assert.Equal(2, g.Unreachable.Count);
        Assert.Equal(6, g.Rays.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnavailableRayOrAnExceptionStillGivesTheEventWithNoPath(bool throws)
    {
        var (g, h) = CannotWalk(LabSpot);
        g.Ray = new VoxelRayResult(false, "NotLoaded", null);
        if (throws) g.RayAnswer = () => throw new InvalidOperationException("query unavailable");
        Look(g, h, 12);
        Assert.Equal(VillagerHoldUnreachableReason.NoPath, Assert.Single(g.Unreachable).Reason);
        Assert.Single(g.Rays);
    }

    [Fact]
    public void ReachingTheSpotArmsAnotherEventWhenHeCannotGetBack()
    {
        var (g, h) = CannotWalk(LabSpot);
        Look(g, h, 12);
        Assert.Single(g.Unreachable);
        g.Positions[E] = LabSpot;
        Look(g, h);
        g.Positions[E] = LabHome;
        Look(g, h, 16);
        Assert.Equal(2, g.Unreachable.Count);
    }

    [Fact]
    public void ProgressBreaksTwoStallsBeforeAnotherThreeCanTriggerTheEvent()
    {
        var (g, h) = CannotWalk(LabSpot with { X = LabSpot.X + 50 });
        Look(g, h, 8);
        g.Positions[E] = LabHome with { X = LabHome.X + 1 };  // exactly the progress threshold
        Look(g, h, 12);  // one progress attempt, then only two stalls
        Assert.Empty(g.Unreachable);
        Look(g, h, 4);
        Assert.Single(g.Unreachable);
    }

    [Theory]
    [InlineData(VillagerState.Invalid)]
    [InlineData(VillagerState.Start)]
    [InlineData(VillagerState.WaitingCloseToPlayer)]
    [InlineData(VillagerState.AvoidBuildingCursor)]
    [InlineData(VillagerState.AvoidWater)]
    [InlineData(VillagerState.InsideWater)]
    public void AGoToSentDuringAnInterruptionDoesNotOpenAnAttempt(VillagerState state)
    {
        var g = new Game();
        g.Positions[E] = LabHome;
        g.States[E] = state;
        var h = g.Holds();
        h.Start(V(), LabSpot, Timeout.InfiniteTimeSpan);
        Look(g, h, 20);
        Assert.Empty(g.Unreachable);
        Assert.Empty(g.Rays);
    }

    [Fact]
    public void ADialogueAtJudgementDropsTheAttemptWithoutCountingIt()
    {
        var (g, h) = CannotWalk(LabSpot);
        Look(g, h, 8);  // two stalls
        g.States[E] = VillagerState.WaitingCloseToPlayer;
        Look(g, h, 4);
        Assert.Empty(g.Unreachable);
        g.States[E] = VillagerState.Idle;
        Look(g, h, 7);  // no newly completed attempt yet
        Assert.Empty(g.Unreachable);
        Look(g, h);
        Assert.Single(g.Unreachable);  // the third completed failed attempt, not the dialogue
    }

    [Theory]
    [InlineData(VillagerState.Sleep)]
    [InlineData(VillagerState.Sitting)]
    [InlineData(VillagerState.WaitingCloseToPlayer)]
    public void AnInterruptionBeforeJudgementCannotBecomeAStallAfterItEnds(VillagerState interruption)
    {
        var (g, h) = CannotWalk(LabSpot);
        for (var i = 0; i < 3; i++)
        {
            g.States[E] = interruption;
            Look(g, h);  // Kiln sees that something took this GoTo, before the four-second judgement
            g.States[E] = VillagerState.Idle;
            Look(g, h, 3);
        }
        Assert.Empty(g.Unreachable);
        Assert.Empty(g.Rays);
        Assert.Equal(4, g.GoTos.Count);  // observing an interruption does not change the old resend pace
    }

    [Fact]
    public void AnUnstuckTeleportResetsTheStallsEvenWhenItBarelyMovesHim()
    {
        var (g, h) = CannotWalk(LabSpot);
        Look(g, h, 8);
        g.GameTeleports(LabHome with { X = LabHome.X + 0.1 });
        Look(g, h, 11);
        Assert.Empty(g.Unreachable);
        Assert.Empty(g.Moved);
        Look(g, h, 5);
        Assert.Single(g.Unreachable);
    }

    [Fact]
    public void AnUnreachableHandlerCanReleaseWithoutAnotherSend()
    {
        var (g, h) = CannotWalk(LabSpot);
        g.OnUnreachable = ev => h.End(ev.Villager.Entity);
        Look(g, h, 12);
        Assert.Single(g.Unreachable);
        Assert.False(h.IsHeld(E));
        Assert.Equal(3, g.GoTos.Count);
        Look(g, h, 20);
        Assert.Single(g.Unreachable);
        Assert.Equal(3, g.GoTos.Count);
    }

    [Fact]
    public void AnUnreachableHandlerCanReplaceTheHoldWithoutASendToTheOldSpot()
    {
        var (g, h) = CannotWalk(LabSpot);
        var another = LabSpot with { X = LabSpot.X + 20 };
        g.OnUnreachable = _ => h.Start(V(), another, Timeout.InfiniteTimeSpan);
        Look(g, h, 12);
        Assert.Single(g.Unreachable);
        Assert.Equal([LabSpot, LabSpot, LabSpot, another], g.GoTos.Select(x => x.At));
        Assert.True(h.IsHeld(E));
        g.Positions[E] = another;
        Look(g, h, 20);
        Assert.Single(g.Unreachable);
    }

    [Fact]
    public void ReturnsInFlightAndPendingDoNotBecomeUnreachableAttempts()
    {
        var (g, h) = CannotWalk(LabSpot);
        Look(g, h, 8);  // two stalls precede the game's move
        var away = LabHome with { X = LabHome.X - 20 };
        g.GameTeleports(away);
        Look(g, h);
        Assert.Single(g.Returns);
        h.Start(V(), LabSpot, Timeout.InfiniteTimeSpan);  // keep the return in flight
        Look(g, h, 2);
        g.Lands(LabSpot);
        Look(g, h);
        g.GameTeleports(away);
        Look(g, h);
        Assert.Single(g.Returns);  // next return is pending the ten-second cooldown
        Assert.Equal(2, g.Moved.Count);
        h.Start(V(), LabSpot, Timeout.InfiniteTimeSpan);
        Look(g, h, 5);
        Assert.Single(g.Returns);
        Look(g, h);
        Assert.Equal(2, g.Returns.Count);
        var sends = g.GoTos.Count;
        Look(g, h, 20);  // even a long return in flight is not a stalled walk
        Assert.Equal(sends, g.GoTos.Count);
        g.Lands(LabSpot with { Y = LabSpot.Y + 6 });  // accepted ground-search landing, off the requested spot
        Look(g, h, 20);
        Assert.Equal(2, g.Moved.Count);  // Kiln's teleport is not a new game move
        Assert.Equal(2, g.Returns.Count);
        Assert.Equal(sends, g.GoTos.Count);
        Assert.Empty(g.Unreachable);
        Assert.Empty(g.Rays);
    }

    [Fact]
    public void AttemptObservationReadsStateOncePerLookAndAnEmptyPumpReadsNothing()
    {
        var (g, h) = CannotWalk(LabSpot);
        Assert.Equal(1, g.StateReads);
        for (var i = 0; i < 11; i++)
        {
            Look(g, h);
            for (var tick = 0; tick < 60; tick++) h.Pump();  // no further look due
        }
        Assert.Equal(12, g.StateReads);
        Assert.Empty(g.Rays);
        Look(g, h);
        Assert.Equal(13, g.StateReads);
        Assert.Single(g.Rays);
        h.End(E);
        h.Clock = () => throw new InvalidOperationException("empty pump read the clock");
        h.Session = () => throw new InvalidOperationException("empty pump read the session");
        h.PositionOf = _ => throw new InvalidOperationException("empty pump read the world");
        h.StateOf = _ => throw new InvalidOperationException("empty pump read a state");
        h.GroundBelow = (_, _) => throw new InvalidOperationException("empty pump cast a ray");
        for (var tick = 0; tick < 60; tick++) h.Pump();
        Assert.Equal(13, g.StateReads);
        Assert.Single(g.Rays);
    }

    [Fact]
    public void AnArrivalEntirelyBetweenLooksCannotResetTheSampledStalls()
    {
        // This pins the sampling limit, not a path-query guarantee: the pump never observes the brief arrival.
        var (g, h) = CannotWalk(LabSpot);
        Look(g, h, 11);
        g.Now += 500;
        g.Positions[E] = LabSpot;
        h.Pump();  // next look is not due
        g.Now += 500;
        g.Positions[E] = LabHome;
        h.Pump();
        Assert.Equal(3, Assert.Single(g.Unreachable).Attempts);
    }

    [Fact]
    public void TheEventNamesTheHoldingModAndUnloadEndsItsObservation()
    {
        var (g, h) = CannotWalk(LabSpot);
        var mod = HostAccess.CreateContext(new ModInfo("test.holder", "Holder", "1.0.0", "no-such-folder"), 0, "no-such-folder");
        try
        {
            h.CurrentMod = () => mod;
            h.Start(V(), LabSpot, Timeout.InfiniteTimeSpan);
            Look(g, h, 12);
            Assert.Same(mod.Info, Assert.Single(g.Unreachable).Owner);
            h.Start(V(), LabSpot with { X = LabSpot.X + 20 }, Timeout.InfiniteTimeSpan);
            Look(g, h, 8);
            mod.Retire();
            Look(g, h, 20);
            Assert.Single(g.Unreachable);
            Assert.False(h.IsHeld(E));
        }
        finally { mod.Retire(); }
    }
}
