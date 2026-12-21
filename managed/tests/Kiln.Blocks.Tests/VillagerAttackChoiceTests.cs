// SPDX-License-Identifier: MIT
// Villager attack choices (since 0.2.0-dev.33.3, ask S2) against a fake game: the pick is on only for villager arsenals fighting
// villagers use while a chooser is registered; each ask is answered once, in the documented order; the brain's own attack,
// a chosen sequence or ability (held while it runs, at most MaxHold), a Handled hold and a choice that cannot start (skipped)
// each end by dropping Kiln's override, which re-arms the pick for the next attack. What the game does with it is the
// real-client list in out/api-ranged/REPORT.md.
using Kiln;
using Xunit;

namespace Kiln.Blocks.Tests;

[Collection("VillagerAttackChoices")]
public sealed class VillagerAttackChoiceTests : IDisposable
{
    private static readonly Guid Sword = Guid.Parse("00000000-0000-0000-0000-00000000a001"), Game = Guid.Parse("00000000-0000-0000-0000-00000000b001");
    private static readonly Guid BowShot = new("ca6fdde3-8890-42d5-bf3f-1e216a87ceec");
    private static readonly EntityId Archer = new(200), Mage = new(201);
    private readonly IVillagerAttackGame _game = VillagerAttackChoices.Game;
    private readonly ModContext? _outer = ModContext.CurrentMod;
    private readonly Fake _fake = new();

    private sealed class Fake : IVillagerAttackGame
    {
        public long Now;
        public readonly Dictionary<EntityId, (Guid Arsenal, ModInfo? Owner)> Fighting = [];
        public readonly List<string> Calls = [];
        public int PickRc;
        public bool PlayOk = true;
        public string? CastWhy;
        public Exception? PlayThrows;
        public ModContext? PlayedAs;
        public readonly Dictionary<EntityId, (uint, long)?> Run = [];

        public long NowMs => Now;
        public IEnumerable<EntityId> Fighters() => Fighting.Keys.ToList();

        public Exception? FightThrows;

        public VillagerCombatSnapshot? Fight(EntityId v) => FightThrows is { } x ? throw x : Fighting.TryGetValue(v, out var f)
            ? new VillagerCombatSnapshot(null!, VillagerCombatMode.Fighting, null, new EntityId(900), 100, 100, 10,
                VillagerFightStyle.SwordAndShield, f.Owner)
            : null;

        public Guid? ArsenalOf(EntityId v) => Fighting.TryGetValue(v, out var f) ? f.Arsenal : null;
        public bool IsVillagerArsenal(Guid a) => a == Sword;

        public int Pick(Guid a, bool on)
        {
            Calls.Add($"pick {(a == Sword ? "sword" : a)} {on}");
            return PickRc;
        }

        public void Allow(EntityId v, bool all) => Calls.Add($"allow {v.Value} {(all ? "all" : "none")}");
        public void Clear(EntityId v) => Calls.Add($"clear {v.Value}");

        public bool PlaySequence(EntityId v, Guid s)
        {
            PlayedAs = ModContext.CurrentMod;
            Calls.Add($"play {v.Value} {(s == BowShot ? "bow" : s)}");
            OnPlay?.Invoke();  // a SequenceCostEvent handler (mod code)
            if (PlayThrows is { } x) throw x;
            if (PlayOk) Run[v] = (77u, Now * 1000);
            return PlayOk;
        }

        public string? CastAbility(EntityId v, string id)
        {
            Calls.Add($"cast {v.Value} {id}");
            OnPlay?.Invoke();  // an AbilityCastEvent handler (mod code)
            return CastWhy;
        }

        public (uint Sequence, long TriggerTime)? Running(EntityId v) => Run.TryGetValue(v, out var r) ? r : (0u, 0L);

        // his fight order's generation: one per order while he fights (Reissue: a Fight or Order, even with the same order)
        public readonly Dictionary<EntityId, object> Gens = [];
        public Action? OnPlay;
        public object? Generation(EntityId v) => !Fighting.ContainsKey(v) ? null : Gens.TryGetValue(v, out var g) ? g : Gens[v] = new object();
        public void Reissue(EntityId v) => Gens[v] = new object();
    }

    public VillagerAttackChoiceTests()
    {
        VillagerAttackChoices.Reset();
        VillagerAttackChoices.Game = _fake;
    }

    public void Dispose()
    {
        VillagerAttackChoices.Reset();
        VillagerAttackChoices.Game = _game;
        ModContext.CurrentMod = _outer;
    }

    private static ModContext Mod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private IDisposable Choose(VillagerAttackChooser c, ModContext? mod = null)
    {
        ModContext.CurrentMod = mod;
        try { return VillagerAttacks.Choose(c); }
        finally { ModContext.CurrentMod = _outer; }
    }

    // A late call is code of a mod that already unloaded (its thread, a timer, an await) that still calls Kiln: its chooser
    // used to be listed for good (as Kiln's when no mod was on the thread), with a cleanup on the retired mod that never ran.
    [Fact]
    public void A_late_call_of_an_unloaded_mod_lists_no_chooser()
    {
        var old = Mod("choose-late", 0x7a01);
        Kiln.TestKit.LateCalls.LateCall(old, () => _ = VillagerAttacks.Choose(_ => VillagerAttackChoice.Default), () => VillagerAttackChoices.Count);
    }

    // The dispatcher (the late-call plan's R4): a chooser whose mod is gone with its registration still listed (a boot
    // author's OnBoot returned: nothing unregisters what it registered) never runs again, and Kiln's own chooser and a live
    // mod's are asked as before, in their order.
    [Fact]
    public void A_gone_mods_chooser_is_never_asked_and_the_others_keep_their_order()
    {
        var boot = Mod("choose-boot", 0x7a02);
        var live = Mod("choose-live", 0x7a03);
        var asked = new List<string>();
        using var a = Choose(_ =>
        {
            asked.Add("kiln");
            return null;
        });
        using var b = Choose(_ =>
        {
            asked.Add("boot");
            return VillagerAttackChoice.Handled(TimeSpan.FromSeconds(1));
        }, boot);
        using var c = Choose(_ =>
        {
            asked.Add("live");
            return null;
        }, live);
        boot.EndBoot();
        Assert.Equal(3, VillagerAttackChoices.Count);  // still listed: only its code is skipped
        Fighting(Archer, Sword);
        Tick(1000);
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        Assert.Equal(["kiln", "live"], asked);
        Assert.Equal("allow 200 all", _fake.Calls[^1]);  // nobody chose: his own attack, not the gone mod's Handled
        live.Retire();
    }

    private void Fighting(EntityId v, Guid arsenal, ModInfo? owner = null) => _fake.Fighting[v] = (arsenal, owner);

    private void Tick(long ms)
    {
        _fake.Now += ms;
        VillagerAttackChoices.Pump();
    }

    [Fact]
    public void ChoicesSayWhatTheyStartAndHaveNames()
    {
        Assert.Equal(VillagerAttackChoiceKind.Default, VillagerAttackChoice.Default.Kind);
        var s = VillagerAttackChoice.Sequence(BowShot);
        Assert.Equal((VillagerAttackChoiceKind.Sequence, BowShot), (s.Kind, s.SequenceId));
        Assert.Equal("fireball", VillagerAttackChoice.Ability("fireball").AbilityId);
        Assert.Equal(TimeSpan.FromSeconds(1.5), VillagerAttackChoice.Handled(TimeSpan.FromSeconds(1.5)).Hold);
        foreach (var c in new[] { VillagerAttackChoice.Default, s, VillagerAttackChoice.Ability("fireball"), VillagerAttackChoice.Handled(TimeSpan.Zero) })
            Assert.False(string.IsNullOrEmpty(c.DisplayName));
        Assert.Contains(BowShot.ToString(), s.DisplayName);  // no game data here: the GUID
        Assert.Throws<ArgumentException>(() => VillagerAttackChoice.Sequence(Guid.Empty));
        Assert.Throws<ArgumentException>(() => VillagerAttackChoice.Ability(" "));
        Assert.Throws<ArgumentOutOfRangeException>(() => VillagerAttackChoice.Handled(TimeSpan.FromSeconds(-1)));
        // a Handled hold is the mod's own length (a long channel): no Kiln-side limit
        Assert.Equal(TimeSpan.FromMinutes(5), VillagerAttackChoice.Handled(TimeSpan.FromMinutes(5)).Hold);
        Assert.Equal(TimeSpan.MaxValue, VillagerAttackChoice.Handled(TimeSpan.MaxValue).Hold);
        Assert.Throws<ArgumentNullException>(() => VillagerAttacks.Choose(null!));
    }

    [Fact]
    public void WithoutAChooserNothingIsAskedOrChanged()
    {
        Fighting(Archer, Sword);
        Tick(1000);
        Assert.Empty(_fake.Calls);
        Assert.False(VillagerAttackChoices.Asked(Archer.Value, Sword));
    }

    [Fact]
    public void ThePickIsOnOnlyForVillagerArsenalsInUseWhileAChooserIsThere()
    {
        Fighting(Archer, Sword);
        Fighting(Mage, Game);  // a game arsenal other creatures share: never
        var c = Choose(_ => null);
        Tick(1000);
        Assert.Equal(["pick sword True"], _fake.Calls);
        Assert.True(VillagerAttackChoices.Asked(Archer.Value, Sword));
        Assert.False(VillagerAttackChoices.Asked(Mage.Value, Game));
        _fake.Calls.Clear();
        c.Dispose();
        Tick(1000);
        Assert.Equal(["pick sword False", "clear 200"], _fake.Calls);  // and his hold goes: his own attacks again
        Assert.Equal(0, VillagerAttacks.Count);
    }

    [Fact]
    public void APickTheGameRefusesLeavesHimOnHisOwnAttacks()
    {
        Fighting(Archer, Sword);
        _fake.PickRc = CreaturesNative.BufferTooSmall;
        using var c = Choose(_ => VillagerAttackChoice.Sequence(BowShot));
        Tick(1000);
        Tick(1000);
        Assert.Equal(["pick sword True", "pick sword True"], _fake.Calls);
        Assert.False(VillagerAttackChoices.Asked(Archer.Value, Sword));
    }

    [Fact]
    public void HisOwnAttackForAWhileThenTheNextIsAskedAgain()
    {
        Fighting(Archer, Sword);
        using var c = Choose(_ => VillagerAttackChoice.Default);
        Tick(1000);
        _fake.Calls.Clear();
        Assert.True(VillagerAttackChoices.Asked(Archer.Value, Sword));
        Assert.Equal(["allow 200 all"], _fake.Calls);
        Assert.True(VillagerAttackChoices.Busy);
        Tick(VillagerAttackChoices.NaturalMs - 1);
        Assert.Equal(["allow 200 all"], _fake.Calls);
        Tick(1);
        Assert.Equal(["allow 200 all", "clear 200"], _fake.Calls);
        Assert.False(VillagerAttackChoices.Busy);
    }

    [Fact]
    public void AChosenSequencePlaysAndHoldsHisOwnAttacksUntilItEnds()
    {
        var mod = Mod("alicerce", 41);
        Fighting(Archer, Sword, mod.Info);
        using var c = Choose(_ => VillagerAttackChoice.Sequence(BowShot), mod);
        Tick(1000);
        _fake.Calls.Clear();
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        Assert.Equal(["play 200 bow", "allow 200 none"], _fake.Calls);
        Assert.Same(mod, _fake.PlayedAs);  // as the chooser's mod (its SequenceCostEvent, its log lines)
        Tick(VillagerAttackChoices.MinHoldMs);
        Assert.Equal(2, _fake.Calls.Count);  // still shooting
        _fake.Run[Archer] = (0u, 0L);         // the shot ended
        Tick(16);
        Assert.Equal("clear 200", _fake.Calls[^1]);
    }

    [Fact]
    public void ASequenceThatNeverEndsIsLetGoAtMaxHold()
    {
        Fighting(Archer, Sword);
        using var c = Choose(_ => VillagerAttackChoice.Sequence(BowShot));
        Tick(1000);
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        _fake.Calls.Clear();
        for (var i = 1; i < VillagerAttackChoices.MaxHoldMs / 100; i++) Tick(100);  // the sync looks at him every 500 ms
        Assert.DoesNotContain("clear 200", _fake.Calls);
        Tick(100);
        Assert.Contains("clear 200", _fake.Calls);
    }

    [Theory]
    [InlineData(false, null)]   // the sequence was refused (the guard, a cost refused)
    [InlineData(true, "cooldown")]  // the ability was refused
    public void AChoiceThatCannotStartSkipsTheAttack(bool ability, string? why)
    {
        Fighting(Archer, Sword);
        _fake.PlayOk = false;
        _fake.CastWhy = why;
        using var c = Choose(_ => ability ? VillagerAttackChoice.Ability("arrow-rain") : VillagerAttackChoice.Sequence(BowShot));
        Tick(1000);
        _fake.Calls.Clear();
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        Assert.Equal("allow 200 none", _fake.Calls[^1]);
        Tick(VillagerAttackChoices.SkipMs);
        Assert.Equal("clear 200", _fake.Calls[^1]);
    }

    [Fact]
    public void AnAbilityThatCastHoldsLikeASequence()
    {
        Fighting(Archer, Sword);
        using var c = Choose(_ => VillagerAttackChoice.Ability("arrow-rain"));
        Tick(1000);
        _fake.Calls.Clear();
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        Assert.Equal(["cast 200 arrow-rain", "allow 200 none"], _fake.Calls);
        Tick(VillagerAttackChoices.MinHoldMs);  // no sequence of its own: let go once the short wait is over
        Assert.Equal("clear 200", _fake.Calls[^1]);
    }

    [Fact]
    public void ACrashingPlayIsASkipNotAnError()
    {
        Fighting(Archer, Sword);
        _fake.PlayThrows = new KilnUnavailableException("kiln.abilities", "not here");
        using var c = Choose(_ => VillagerAttackChoice.Sequence(BowShot));
        Tick(1000);
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        Assert.Equal("allow 200 none", _fake.Calls[^1]);
        Assert.True(((VillagerAttackChoices.Reg)c).Warned);
    }

    [Fact]
    public void AHandledAttackHoldsForItsTime()
    {
        Fighting(Archer, Sword);
        using var c = Choose(_ => VillagerAttackChoice.Handled(TimeSpan.FromMilliseconds(800)));
        Tick(1000);
        _fake.Calls.Clear();
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        Assert.Equal(["allow 200 none"], _fake.Calls);
        Tick(799);
        Assert.Single(_fake.Calls);
        Tick(1);
        Assert.Equal("clear 200", _fake.Calls[^1]);
    }

    [Fact]
    public void ALongHandledHoldLastsUntilItsChooserGoes()
    {
        Fighting(Archer, Sword);
        var mod = Mod("alicerce", 41);
        var channel = Choose(_ => VillagerAttackChoice.Handled(TimeSpan.FromMinutes(5)), mod);
        using var keep = Choose(_ => null);  // another mod's chooser stays: the fight is still asked about
        Tick(1000);
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        Assert.Equal("allow 200 none", _fake.Calls[^1]);
        Tick(60_000);
        Assert.Equal("allow 200 none", _fake.Calls[^1]);  // a minute in: still the mod's hold
        Assert.True(VillagerAttackChoices.Busy);
        mod.Retire();  // its mod unloads (Dispose does the same): no hold of a chooser that is gone stays
        Tick(VillagerAttackChoices.SyncMs);
        Assert.Equal("clear 200", _fake.Calls[^1]);
        Assert.False(VillagerAttackChoices.Busy);
        Assert.True(((VillagerAttackChoices.Reg)channel).Gone);
        // the hold of a Handled answer far longer than a long's milliseconds does not wrap around
        using var forever = Choose(_ => VillagerAttackChoice.Handled(TimeSpan.MaxValue));
        Tick(1000);
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        Tick(1000);
        Assert.True(VillagerAttackChoices.Busy);
    }

    [Fact]
    public void TheOrdersModAsksFirstThenTheRestAsAddedAndTheFirstAnswerWins()
    {
        var owner = Mod("alicerce", 41);
        var other = Mod("other", 42);
        var asked = new List<string>();
        using var a = Choose(_ =>
        {
            asked.Add("other-1");
            return null;
        }, other);
        using var b = Choose(_ =>
        {
            asked.Add("owner");
            return VillagerAttackChoice.Default;
        }, owner);
        using var c = Choose(_ =>
        {
            asked.Add("other-2");
            return VillagerAttackChoice.Handled(TimeSpan.FromSeconds(1));
        }, other);
        using var d = Choose(_ =>
        {
            asked.Add("other-3");
            return VillagerAttackChoice.Sequence(BowShot);
        }, other);
        Fighting(Archer, Sword, owner.Info);
        Tick(1000);
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        Assert.Equal(["owner", "other-1", "other-2"], asked);
        Assert.Equal("allow 200 none", _fake.Calls[^1]);  // other-2's Handled; other-3 was not asked
    }

    [Fact]
    public void AThrowingChooserCountsAsDefaultAndIsLoggedOnce()
    {
        Fighting(Archer, Sword);
        using var c = Choose(_ => throw new InvalidOperationException("boom"));
        Tick(1000);
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        Assert.Equal("allow 200 all", _fake.Calls[^1]);
        Assert.True(((VillagerAttackChoices.Reg)c).Warned);
    }

    [Fact]
    public void AnEndedFightLetsHimGo()
    {
        Fighting(Archer, Sword);
        using var c = Choose(_ => VillagerAttackChoice.Handled(VillagerAttackChoice.MaxHold));
        Tick(1000);
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        _fake.Fighting.Remove(Archer);  // stood down, downed, gone
        _fake.Calls.Clear();
        Tick(VillagerAttackChoices.SyncMs);
        Assert.Equal(["pick sword False", "clear 200"], _fake.Calls);
        Assert.False(VillagerAttackChoices.Busy);
    }

    [Fact]
    public void AnAskThatFailsStillAnswersSoHeIsNeverLeftWithoutAttacks()
    {
        // the pick posts him once and waits for an override: an ask that throws (his fight's snapshot, a seam) must still
        // answer, else he would start no attack for the rest of the fight, and the rule pump's step would end there
        Fighting(Archer, Sword);
        using var c = Choose(_ => VillagerAttackChoice.Sequence(BowShot));
        Tick(1000);
        _fake.FightThrows = new KilnUnavailableException("kiln.combat", "health is not readable now");
        _fake.Calls.Clear();
        Assert.True(VillagerAttackChoices.Asked(Archer.Value, Sword));
        Assert.Equal(["allow 200 all"], _fake.Calls);  // his own attack
        Assert.True(VillagerAttackChoices.Busy);
        _fake.FightThrows = null;
        Tick(VillagerAttackChoices.NaturalMs);
        Assert.Equal("clear 200", _fake.Calls[^1]);  // the next attack asks again
        Assert.False(VillagerAttackChoices.Busy);
    }

    [Theory]
    [InlineData("reissue")]  // a Fight or Order with the very same order object
    [InlineData("stand")]
    public void AChooserThatChangesHisOrderEndsTheAskAndTheNextAttackAsksAgain(string change)
    {
        var mod = Mod("alicerce", 41);
        Fighting(Archer, Sword, mod.Info);
        var asked = new List<string>();
        object? seen = null;
        using var first = Choose(ask =>
        {
            asked.Add("owner");
            seen = ask.Generation;
            if (change == "reissue") _fake.Reissue(Archer);
            else _fake.Fighting.Remove(Archer);
            return VillagerAttackChoice.Default;  // its answer was for the order he had: it is not his now
        }, mod);
        using var later = Choose(_ =>
        {
            asked.Add("later");
            return VillagerAttackChoice.Sequence(BowShot);
        });
        Tick(1000);
        _fake.Calls.Clear();
        Assert.True(VillagerAttackChoices.Asked(Archer.Value, Sword));
        Assert.NotNull(seen);
        Assert.Equal(["owner"], asked);           // the rest are not asked under a stale order
        Assert.Equal(["clear 200"], _fake.Calls);  // no answer: the pick is armed again, nothing allowed, nothing played
        Assert.False(VillagerAttackChoices.Busy);
    }

    [Fact]
    public void ACostHandlerThatChangesHisOrderDropsAChoiceThatDidNotStart()
    {
        Fighting(Archer, Sword);
        var results = new List<VillagerAttackResult>();
        VillagerAttackChoices.Add(_ => VillagerAttackChoice.Sequence(BowShot), null, results.Add);
        Tick(1000);
        _fake.PlayOk = false;
        _fake.OnPlay = () => _fake.Reissue(Archer);
        _fake.Calls.Clear();
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        Assert.Equal(["play 200 bow", "clear 200"], _fake.Calls);  // no skip hold: asked again under the new order
        Assert.False(VillagerAttackChoices.Busy);
        Assert.False(Assert.Single(results).Started);
    }

    [Fact]
    public void ASequenceThatStartedRunsOnHeldWhenACostHandlerChangedHisOrder()
    {
        Fighting(Archer, Sword);
        VillagerAttackChoices.Add(_ => VillagerAttackChoice.Sequence(BowShot), null);
        Tick(1000);
        _fake.OnPlay = () => _fake.Reissue(Archer);
        _fake.Calls.Clear();
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        Assert.Equal(["play 200 bow", "allow 200 none"], _fake.Calls);  // it plays: his own attacks wait for its end
        Assert.True(VillagerAttackChoices.Busy);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void KilnsOwnChoosersHearWhetherTheirChoiceStarted(bool plays, bool ability)
    {
        Fighting(Archer, Sword);
        var results = new List<VillagerAttackResult>();
        var choice = ability ? VillagerAttackChoice.Ability("arrow-rain") : VillagerAttackChoice.Sequence(BowShot);
        VillagerAttackChoices.Add(_ => choice, null, results.Add);
        Tick(1000);
        _fake.PlayOk = plays;
        _fake.CastWhy = plays ? null : "cooldown";
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        var r = Assert.Single(results);
        Assert.Equal((Archer, choice, plays), (r.Villager, r.Choice, r.Started));
        Assert.Same(_fake.Generation(Archer), r.Generation);
        // a Default or Handled answer starts nothing of Kiln's: nothing to hear
        results.Clear();
        choice = VillagerAttackChoice.Handled(TimeSpan.Zero);
        Tick(VillagerAttackChoices.MaxHoldMs);
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        Assert.Empty(results);
    }

    [Fact]
    public void AnAskFromInsideHisOwnAskIsAnsweredOnceByTheOuterOne()
    {
        Fighting(Archer, Sword);
        var inner = true;
        using var c = Choose(_ =>
        {
            if (inner)
            {
                inner = false;
                Assert.True(VillagerAttackChoices.Asked(Archer.Value, Sword));
            }
            return VillagerAttackChoice.Handled(TimeSpan.FromSeconds(1));
        });
        Tick(1000);
        _fake.Calls.Clear();
        VillagerAttackChoices.Asked(Archer.Value, Sword);
        Assert.Equal(["allow 200 none"], _fake.Calls);
    }

    [Fact]
    public void AnAskForSomeoneNotFightingIsHisOwnAttack()
    {
        Fighting(Archer, Sword);
        var n = 0;
        using var c = Choose(_ =>
        {
            n++;
            return VillagerAttackChoice.Sequence(BowShot);
        });
        Tick(1000);
        VillagerAttackChoices.Asked(Mage.Value, Sword);  // on a villager arsenal, but no fight (it just ended)
        Assert.Equal(0, n);
        Assert.Equal("allow 201 all", _fake.Calls[^1]);
    }

    [Fact]
    public void AnUnloadedModsChoosersGo()
    {
        var mod = Mod("alicerce", 41);
        Choose(_ => null, mod);
        Choose(_ => null, mod);
        using var keep = Choose(_ => null);
        Assert.Equal(3, VillagerAttacks.Count);
        mod.Retire();
        Assert.Equal(1, VillagerAttacks.Count);
    }

    [Fact]
    public void KilnAbilitiesFillsTheSeams()
    {
        var (s, a, r) = (AttackChoicePlays.Sequence, AttackChoicePlays.Ability, AttackChoicePlays.Running);
        try
        {
            (AttackChoicePlays.Sequence, AttackChoicePlays.Ability, AttackChoicePlays.Running) = (null, null, null);
            VillagerAttackChoicePlays.Install();
            Assert.NotNull(AttackChoicePlays.Sequence);
            Assert.NotNull(AttackChoicePlays.Ability);
            Assert.NotNull(AttackChoicePlays.Running);
        }
        finally
        {
            (AttackChoicePlays.Sequence, AttackChoicePlays.Ability, AttackChoicePlays.Running) = (s, a, r);
        }
    }
}
