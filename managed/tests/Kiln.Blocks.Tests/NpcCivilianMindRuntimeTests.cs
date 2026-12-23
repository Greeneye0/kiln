// SPDX-License-Identifier: MIT
// The mind of a villager without a combat body at run time (VillagerMinds.Civilian.cs) against the fake game of VillagerMindRuntimeTests:
// his values and side for as long as his mind has him, and a brain of the mod's whenever nothing before it wants him.
using Xunit;

namespace Kiln.BlockTests;

public sealed partial class VillagerMindRuntimeTests
{
    private static VillagerMind Civilian(PartRef<AIBlock>? ai = null, bool brain = false) =>
        ((NpcHandle)Compiler.Lower(new ModBlocks("village", 1) { ManifestClients = "mod" }, "tobin", new NpcBlock
        {
            Name = "Tobin", Body = Bodies.Fisher, AI = ai, Behaviour = brain ? (PartRef<BehaviourBlock>)new BehaviourBlock { Brain = () => new Idle() } : null,
        }).Handle).Mind!;

    private VillagerMind Lives(VillagerMind m, EntityId e)
    {
        _game.Villagers[m.Clone] = e;  // and no combat body
        VillagerMinds.Register(m.Mod, m.Key, m);
        return m;
    }

    private string[] Took()
    {
        var calls = _game.Calls.ToArray();
        _game.Calls.Clear();
        return calls;
    }

    [Fact]
    public void A_civilians_values_and_side_go_on_at_once_and_stay_until_his_mind_goes()
    {
        var m = Lives(Civilian(AIs.Still with { Faction = Faction.PlayerAlly }), Him);
        Steps(1);
        Assert.Equal(["civilian 40 PlayerAlly " + string.Join(",", m.Values.Select(x => $"{x.Key}={x.Value}"))], Took());
        Steps(100);
        Fight(Him, VillagerCombatMode.Fighting);  // not his mind's matter
        Steps(100);
        Assert.Empty(_game.Calls);
        Assert.Empty(_game.Logs);                 // no word of a combat body
        VillagerMinds.Register(m.Mod, m.Key, null);
        Steps(1);
        Assert.Equal(["clear 40"], Took());
        // another body: again
        Lives(m, Him);
        Steps(1);
        Took();
        _game.Life++;
        Steps(1);
        Assert.Single(Took(), c => c.StartsWith("civilian 40", StringComparison.Ordinal));
    }

    [Fact]
    public void A_roaming_range_saved_with_him_goes_before_the_blocks_and_the_log_says_so_once()
    {
        _game.Saved = 7.5;
        Lives(Civilian(new AIBlock { Roam = new RoamBlock { FromHome = 25 } }), Him);
        Steps(100);
        var line = Assert.Single(_game.Logs);
        Assert.Contains("ai.roam.fromHome (25 m)", line);
        Assert.Contains("a roaming range of 7.5 m is saved with him", line);
        // another body: his values go on again, and the line is not said again
        _game.Life++;
        Steps(2);
        Assert.Single(_game.Logs);
        // a block that asks for no range, then one that does on a villager with none saved: nothing to say
        Lives(Civilian(AIs.Still), Again);
        Steps(2);
        _game.Saved = null;
        Lives(Civilian(new AIBlock { Roam = new RoamBlock { FromHome = 25 } }), Him);
        Steps(2);
        Assert.Single(_game.Logs);
    }

    [Fact]
    public void A_mind_with_nothing_to_say_touches_nothing()
    {
        Lives(Civilian(new AIBlock { Fights = false }), Him);
        Steps(60);
        Assert.Empty(_game.Calls);
    }

    [Fact]
    public void His_brain_drives_him_whenever_he_is_its_and_a_new_one_starts_each_time()
    {
        Lives(Civilian(brain: true), Him);
        Steps(3);
        Assert.Equal(["hold 40"], Took());  // his worker is not at rest yet
        _game.Has = true;
        Steps(1);
        Assert.Equal(["brain+ 40"], Took());
        var first = _game.BrainCurrent!;
        Assert.True(first());
        Steps(50);
        Assert.Empty(_game.Calls);
        _game.NowMs += VillagerMinds.SoonMs;  // it had him for a while: the next one waits for nothing (the ones that end soon: below)
        Steps(1);
        // a command, a Follow, a fight, a routine: the first step he is another's, and in that step already the brain may do nothing
        _game.Has = false;
        Assert.False(first());
        Steps(1);
        Assert.Equal(["brain- 40"], Took());
        Steps(1);
        _game.Has = true;
        Steps(1);
        Assert.Contains("brain+ 40", Took());
        Assert.False(first());              // the control of the one before
        Assert.True(_game.BrainCurrent!());
    }

    [Fact]
    public void Brains_that_keep_ending_soon_are_started_less_and_less_often_and_the_log_says_so_once()
    {
        Lives(Civilian(brain: true), Him);
        _game.Has = true;
        Steps(2);
        Assert.Equal(["hold 40", "brain+ 40"], Took());
        long Next()  // he is the brain's no more, and nobody is found who wanted him: how long until his next brain
        {
            _game.Has = false;
            Steps(1);
            Assert.Equal(["brain- 40"], Took());
            _game.Has = true;
            var ended = _game.NowMs;
            while (!_game.Calls.Contains("brain+ 40") && _game.NowMs < ended + 600_000)
            {
                _game.NowMs += 100;
                Steps(2);
            }
            var waited = _game.NowMs - ended;
            // the first only waits for somebody to show; after another his worker is free, and he goes on with his day meanwhile
            Assert.Equal(waited == 1000 ? ["brain+ 40"] : ["free 40", "hold 40", "brain+ 40"], Took());
            return waited;
        }
        Assert.Equal(1000, Next());
        Assert.Empty(_game.Logs);  // once is nothing to speak of
        Assert.Equal([2000L, 4000, 8000, 16000, 32000, 60000, 60000, 60000], Enumerable.Range(0, 8).Select(_ => Next()).ToArray());
        Assert.Contains("nobody who wanted him", Assert.Single(_game.Logs), StringComparison.Ordinal);
        // one that has him for a while: the next begins as soon as he is a brain's again, and the waits begin anew
        _game.NowMs += VillagerMinds.SoonMs;
        _game.Has = false;
        Steps(1);
        _game.Has = true;
        Steps(1);
        Assert.Equal(["brain- 40", "brain+ 40"], Took());
        _game.NowMs += VillagerMinds.SoonMs - 1;
        Assert.Equal(1000, Next());
        Assert.Equal(2000, Next());
        Assert.Single(_game.Logs);
    }

    // A player who talks to him again and again, or a mod that sends him about, is no fault of his brain's: it has him right after, every time.
    [Fact]
    public void A_brain_that_ends_for_somebody_who_wanted_him_never_waits_longer()
    {
        Lives(Civilian(brain: true), Him);
        _game.Has = true;
        Steps(2);
        Took();
        for (var i = 0; i < 20; i++)
        {
            _game.NowMs += 1000;
            Steps(1);
            _game.Has = false;
            if (i % 2 == 0) _game.Wants = true;  // a talk, a Follow, a GoTo of a mod's: seen at once
            Steps(1);
            Assert.Equal(["brain- 40"], Took());
            _game.Wants = false;
            _game.NowMs += 300;
            _game.OnCommand = i % 2 == 1;        // a player's summon: only once his worker has it
            Steps(1);
            _game.OnCommand = false;
            Steps(1);
            Assert.DoesNotContain("free 40", Took());
            _game.Has = true;                    // it is over
            Steps(1);
            Assert.Equal(["brain+ 40"], Took());
        }
        Assert.Empty(_game.Logs);
        // and it takes nothing from the wait of those that end for nobody
        for (var i = 0; i < 2; i++)
        {
            _game.Has = false;
            Steps(1);
            _game.Has = true;
            _game.NowMs += VillagerMinds.AskMs;
            Steps(1);
        }
        Assert.Contains("nobody who wanted him", Assert.Single(_game.Logs), StringComparison.Ordinal);
    }

    [Fact]
    public void What_the_brains_own_Stop_asks_of_him_does_not_say_who_ended_it()
    {
        Lives(Civilian(brain: true), Him);
        _game.Has = true;
        Steps(2);
        Took();
        _game.Stopping = () => _game.Wants = true;
        _game.Has = false;
        Steps(1);
        _game.Has = true;
        Steps(1);
        Assert.Equal(["brain- 40"], Took());  // still looked for
        _game.NowMs += VillagerMinds.AskMs;
        Steps(1);
        Assert.Equal(["brain+ 40"], Took());
    }

    [Fact]
    public void A_hold_that_cannot_rest_him_any_more_is_let_go()
    {
        Lives(Civilian(brain: true), Him);
        _game.Has = true;
        Steps(2);
        Took();
        _game.Has = false;                  // kiln.routines turned resting off while he was driven
        _game.HoldWhy = "routines.rest_worker is off";
        _game.NowMs += VillagerMinds.SoonMs;
        Steps(1);
        _game.NowMs += VillagerMinds.AskMs;
        Steps(1);
        Assert.Equal(["brain- 40", "free 40"], Took());  // not left standing in a hold nobody ends
        Assert.Contains("goes on with his day", Assert.Single(_game.Logs), StringComparison.Ordinal);
    }

    // As it was on a server: being driven by the brain took him from the brain, so it started and stopped four times a second, each time with a
    // movement lease of its own, until no lease was left. Whatever does that again: a few starts in ten minutes, and he lives his day between them.
    [Fact]
    public void A_brain_that_loses_him_by_driving_him_does_not_start_over_and_over()
    {
        Lives(Civilian(brain: true), Him);
        _game.Has = _game.LostWhenDriven = true;
        for (var i = 0; i < 10 * 60 * 24; i++)
        {
            _game.NowMs += 42;
            Steps(1);
        }
        Assert.InRange(_game.Calls.Count(c => c == "brain+ 40"), 6, 18);
        Assert.Single(_game.Logs);
    }

    [Fact]
    public void A_lease_that_ends_soon_again_and_again_is_asked_for_less_often_too()
    {
        Lives(Civilian(brain: true), Him);
        _game.Has = true;
        for (var i = 0; i < 10 * 60 * 24; i++)
        {
            _game.NowMs += 42;
            _game.Lease = _game.Calls.LastOrDefault() != "brain+ 40";  // granted, and gone in the next step
            Steps(1);
        }
        Assert.InRange(_game.Calls.Count(c => c == "brain+ 40"), 6, 18);
        Assert.Contains("its movement lease ended", Assert.Single(_game.Logs), StringComparison.Ordinal);
    }

    [Fact]
    public void His_hold_is_asked_for_again_while_he_is_not_the_brains()
    {
        Lives(Civilian(brain: true), Him);
        Steps(10);
        Assert.Equal(["hold 40"], Took());
        _game.NowMs += VillagerMinds.AskMs;
        Steps(10);
        Assert.Equal(["hold 40"], Took());  // the same hold: nothing changes, and one the world dropped is back
    }

    [Fact]
    public void Without_a_lease_he_goes_on_with_his_day_and_the_brain_is_tried_again()
    {
        Lives(Civilian(brain: true), Him);
        _game.Has = true;
        _game.Lease = false;
        Steps(2);
        Assert.Equal(["hold 40", "brain+ 40", "brain- 40", "free 40"], Took());
        Steps(100);
        _game.NowMs += VillagerMinds.RetryMs - 1;
        Steps(100);
        Assert.Empty(_game.Calls);
        _game.NowMs++;
        _game.Lease = true;
        Steps(2);
        Assert.Equal(["hold 40", "brain+ 40"], Took());
        var control = _game.BrainCurrent!;
        Assert.True(control());
        _game.Lease = false;                // it fails while he is driven
        Steps(1);
        Assert.Equal(["brain- 40", "free 40"], Took());
        Assert.False(control());            // it is over for that brain, though nothing else wants him
        _game.NowMs += VillagerMinds.RetryMs;
        Steps(2);
        Assert.Equal(["hold 40", "brain+ 40", "brain- 40", "free 40"], Took());
        Assert.Single(_game.Logs);
        Assert.Contains("goes on with his day", _game.Logs[0], StringComparison.Ordinal);
    }

    [Fact]
    public void A_brain_that_throws_is_not_started_again_on_him()
    {
        var m = Lives(Civilian(brain: true), Him);
        _game.Has = true;
        Steps(2);
        Took();
        _game.Threw!();
        _game.Lease = false;                // NpcRuntime let him go
        _game.NowMs += 60_000;
        Steps(200);
        Assert.Equal(["brain- 40", "free 40"], Took());
        _game.Lease = true;
        VillagerMinds.Register(m.Mod, m.Key, Civilian(brain: true));  // its mod defined him anew
        Steps(2);
        Assert.Contains("brain+ 40", Took());
        // one that cannot even be made
        _game.Starting = () => _game.Threw!();
        _game.Life++;
        Steps(2);
        Assert.Equal(["brain- 40", "free 40", "hold 40", "brain+ 40", "brain- 40", "free 40"], Took());
        _game.NowMs += 60_000;
        Steps(200);
        Assert.Empty(_game.Calls);
    }

    [Fact]
    public void A_build_that_cannot_rest_his_worker_is_named_once_and_his_values_stay()
    {
        Lives(Civilian(AIs.Still, brain: true), Him);
        _game.HoldWhy = "routines.rest_worker is off";
        for (var i = 0; i < 20; i++)
        {
            _game.NowMs += VillagerMinds.AskMs;
            Steps(1);
        }
        Assert.DoesNotContain(_game.Calls, c => c.StartsWith("brain", StringComparison.Ordinal));
        Assert.Single(_game.Calls, c => c.StartsWith("civilian", StringComparison.Ordinal));
        Assert.Contains("routines.rest_worker is off", Assert.Single(_game.Logs), StringComparison.Ordinal);
    }

    [Fact]
    public void His_brain_and_his_hold_go_with_his_mind_his_body_and_his_world()
    {
        _game.Has = true;
        var m = Lives(Civilian(AIs.Still, brain: true), Him);
        Steps(2);
        Took();
        _game.Dead.Add(m.Mod);              // the mod unloads
        Steps(1);
        Assert.Equal(["brain- 40", "free 40", "clear 40"], Took());

        _game.Dead.Clear();
        Lives(m, Him);
        Steps(2);
        Took();
        _game.Gone.Add(Him);                // he is gone: nothing of his is written to the id
        _game.Villagers.Clear();
        Steps(1);
        Assert.Equal(["brain- 40", "free 40"], Took());

        _game.Gone.Clear();
        _game.Villagers[m.Clone] = Him;
        Steps(2);
        Took();
        _game.Session++;                    // the next world: the holds of the last went with it, and the id is another's now
        _game.Villagers[m.Clone] = Again;
        Steps(1);
        Assert.Equal("brain- 40", _game.Calls[0]);
        Assert.DoesNotContain("free 40", Took());
    }

    private sealed partial class FakeGame
    {
        public bool Has, Lease = true, LostWhenDriven, Wants, OnCommand;
        public double? Saved;
        public string? HoldWhy;
        public Action? Threw;

        public Villager? Of(EntityId e) => Exists(e) ? new Villager(e, 7) : null;
        public void ApplyCivilian(VillagerMind m, EntityId e) =>
            Calls.Add($"civilian {e.Value} {m.Faction?.ToString() ?? "-"} {string.Join(",", m.Values.Select(x => $"{x.Key}={x.Value}"))}");
        public double? SavedRange(EntityId e) => Saved;
        public string? Hold(VillagerMind m, Villager v)
        {
            if (HoldWhy == null) Calls.Add($"hold {v.Entity.Value}");
            return HoldWhy;
        }
        public void EndHold(Villager v) => Calls.Add($"free {v.Entity.Value}");
        public bool BrainHas(EntityId e) => Has && !(LostWhenDriven && Calls.LastOrDefault() == $"brain+ {e.Value}");
        public bool Wanted(EntityId e) => Wants || OnCommand;
        public bool TookCommand(EntityId e) => OnCommand;
        public bool Drive(VillagerMind m, EntityId e, Func<bool> current, Func<bool> sameBody, Action threw)
        {
            Threw = threw;
            StartBrain(m, e, current, sameBody);
            return Lease;
        }
        public bool Drives(VillagerMind m, EntityId e) => Lease;
    }
}
