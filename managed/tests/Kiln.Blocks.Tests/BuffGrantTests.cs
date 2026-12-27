// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Blocks.Tests;

/// <summary>Source-owned buff grants (Kiln.Abilities' BuffGrants, since 0.2.0-dev.31.35; Living Legends #31) over a fake
/// game: the game keeps one buff per id on an entity, so a grant is a share of it, and ending one share never takes the buff
/// from another (another mod's grant, or the buff the game gave). What RenewBuff and RemoveBuff do natively is
/// RenewBuffTests' and the labs'.</summary>
public sealed class BuffGrantTests
{
    private sealed class Game : IBuffGrantGame
    {
        public long Now = 1_000_000, World = 1;
        public readonly HashSet<EntityId> Here = [];
        public readonly Dictionary<(EntityId, uint), long> Ends = [];  // the one buff per id: its end (Forever: no time given)
        public readonly List<string> Calls = [];
        public readonly Dictionary<ModContext, Action> Retired = [];
        public bool Pending;  // Renew's impact has not applied the buff yet
        public bool RefuseRenew;
        public bool RefuseRemove;
        public TaskCompletionSource<BuffRemoveResult>? PendingRemoval;
        public TaskCompletionSource<EntityId>? PendingRenew;
        public bool Tick = true;  // on the tick thread
        public readonly HashSet<uint> Unknown = [];  // ids the game's buff table does not have
        public bool TableReadable = true;            // false: kiln.gamedata cannot say (not loaded, not ready)
        public readonly HashSet<uint> NotSaved = []; // buff types the game does not save with a character
        public readonly Dictionary<EntityId, Guid> Characters = [];  // players in game: their character (Empty: unknown)
        public List<RejoinNote> Stored = [];         // kiln/data's notes, as last saved (or there at the start)
        public int Saves;

        public long NowMs => Now;
        public long Session => World;
        public bool InWorld(EntityId e) => Here.Contains(e);
        public (bool Has, TimeSpan? Remaining) Buff(EntityId t, uint id) =>
            Ends.TryGetValue((t, id), out var end)
                ? (true, end == BuffGrants.Forever ? null : TimeSpan.FromMilliseconds(Math.Max(0, end - Now)))
                : (false, null);
        public Task<EntityId> Renew(EntityId t, uint id, TimeSpan d, EntityId source)
        {
            Calls.Add($"renew {(long)d.TotalMilliseconds / 1000} s");
            if (RefuseRenew) return Task.FromException<EntityId>(new InvalidOperationException("impact refused"));
            if (!Pending) Ends[(t, id)] = Now + (long)d.TotalMilliseconds;
            if (PendingRenew != null) return PendingRenew.Task;
            return Task.FromResult(new EntityId(9000));
        }
        public Task<BuffRemoveResult> Remove(EntityId t, uint id)
        {
            Calls.Add("remove");
            if (PendingRemoval != null) return PendingRemoval.Task;
            if (RefuseRemove) return Task.FromResult(new BuffRemoveResult(t, id, false, "removal refused"));
            var had = Ends.Remove((t, id));
            return Task.FromResult(new BuffRemoveResult(t, id, had, had ? null : Abilities.NotRemovedText));
        }
        public bool TryWhenRetired(ModContext mod, Action retired) { Retired[mod] = retired; return true; }
        public void Warn(string text) => Calls.Add("warn " + text);
        public void AssertTickThread()
        {
            if (!Tick) throw new InvalidOperationException("This must run on the tick thread; use Scheduler.Post.");
        }
        public long? EndOf(EntityId t, uint id) => Ends.TryGetValue((t, id), out var e) ? e : null;
        public bool? KnownBuff(uint id) => TableReadable ? !Unknown.Contains(id) : null;
        public bool? SavedBuff(uint id) => TableReadable ? !Unknown.Contains(id) && !NotSaved.Contains(id) : null;
        public Guid? CharacterOf(EntityId e) => Characters.TryGetValue(e, out var c) ? c : null;
        public IReadOnlyList<(EntityId Player, Guid Character)> PlayersInWorld() =>
            [.. Characters.Where(kv => Here.Contains(kv.Key) && kv.Value != Guid.Empty).Select(kv => (kv.Key, kv.Value))];
        public IReadOnlyList<RejoinNote> LoadRejoins() => [.. Stored];
        public void SaveRejoins(IReadOnlyList<RejoinNote> notes)
        {
            Stored = [.. notes];
            Saves++;
        }
    }

    private static readonly EntityId Player = new(3), Other = new(4);
    private static readonly Guid Hero = new("6b696c6e-0000-4000-8000-000000000001"), Second = new("6b696c6e-0000-4000-8000-000000000002");
    private const uint Aura = 0xcdbe9c80u;
    private static ModContext NewMod(string id) => HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "no-such-folder"), 0, "no-such-folder");
    private static TimeSpan S(double s) => TimeSpan.FromSeconds(s);

    private static (Game G, BuffGrants L, ModContext A, ModContext B) Setup()
    {
        var g = new Game();
        g.Here.Add(Player);
        g.Here.Add(Other);
        g.Characters[Player] = Hero;
        g.Characters[Other] = Second;
        return (g, new BuffGrants(g), NewMod("living-legends"), NewMod("other-mod"));
    }

    private static T Done<T>(Task<T> t)
    {
        Assert.True(t.IsCompleted);
        return t.GetAwaiter().GetResult();
    }

    [Fact]
    public void TwoModsShareOneBuffAndRemovingOneKeepsTheOthers()
    {
        var (g, l, a, b) = Setup();
        var ours = Done(l.Grant(Player, Aura, S(60), Player, a));
        var theirs = Done(l.Grant(Player, Aura, S(120), Player, b));
        Assert.Equal(g.Now + 120_000, g.EndOf(Player, Aura));
        Assert.Equal("living-legends", ours.Owner!.Id);
        Assert.Equal(2, l.Of(Player).Count);
        g.Now += 1000;
        Assert.True(Done(ours.Remove()).Ok);
        Assert.False(ours.Active);
        Assert.DoesNotContain("remove", g.Calls);
        Assert.NotNull(g.EndOf(Player, Aura));  // the other mod's share keeps it
        Assert.True(theirs.Active);
        Assert.True(Done(theirs.Remove()).Ok);
        Assert.Contains("remove", g.Calls);  // the last share: off
        Assert.Null(g.EndOf(Player, Aura));
        Assert.Empty(l.Of(Player));
    }

    [Fact]
    public void EndingTheLatestShareShortensTheBuffToTheNext()
    {
        var (g, l, a, b) = Setup();
        var longer = Done(l.Grant(Player, Aura, S(600), Player, a));
        Done(l.Grant(Player, Aura, S(60), Player, b));
        Assert.Equal(g.Now + 600_000, g.EndOf(Player, Aura));  // the latest end: never cut short by the shorter grant
        g.Calls.Clear();
        Done(longer.Remove());
        Assert.Equal(["renew 60 s"], g.Calls);
        Assert.Equal(g.Now + 60_000, g.EndOf(Player, Aura));
    }

    [Fact]
    public void TheGamesOwnBuffIsNeverTakenOffOrCutShortByAGrant()
    {
        var (g, l, a, _) = Setup();
        g.Ends[(Player, Aura)] = g.Now + 300_000;  // the game (or a plain ApplyBuffById) gave it first
        var ours = Done(l.Grant(Player, Aura, S(60), Player, a));
        Assert.Empty(g.Calls);  // 300 s cover our 60 s
        Assert.Equal(g.Now + 300_000, g.EndOf(Player, Aura));
        Done(ours.Remove());
        Assert.Empty(g.Calls);
        Assert.Equal(g.Now + 300_000, g.EndOf(Player, Aura));
        // a longer grant lengthens it, and its end goes back to the game's when the grant ends
        var longer = Done(l.Grant(Player, Aura, S(900), Player, a));
        Assert.Equal(g.Now + 900_000, g.EndOf(Player, Aura));
        g.Now += 10_000;
        Done(longer.Remove());
        Assert.Equal(g.Now + 290_000, g.EndOf(Player, Aura));
        Assert.DoesNotContain("remove", g.Calls);
    }

    [Fact]
    public void ABuffWithNoTimeLeftGivenIsPermanentForTheGrants()
    {
        var (g, l, a, _) = Setup();
        g.Ends[(Player, Aura)] = BuffGrants.Forever;
        var ours = Done(l.Grant(Player, Aura, S(60), Player, a));
        Done(ours.Remove());
        Assert.Empty(g.Calls);
        Assert.Equal(BuffGrants.Forever, g.EndOf(Player, Aura));
    }

    [Fact]
    public void ARenewalBySomeoneElsePastKilnsEndIsTheirShare()
    {
        var (g, l, a, _) = Setup();
        var ours = Done(l.Grant(Player, Aura, S(60), Player, a));
        g.Now += 5000;
        g.Ends[(Player, Aura)] = g.Now + 600_000;  // the game or a plain RenewBuff moved its end past ours
        Assert.True(Done(ours.Remove()).Ok);
        Assert.DoesNotContain("remove", g.Calls);
        Assert.Equal(g.Now + 600_000, g.EndOf(Player, Aura));
    }

    [Fact]
    public void RenewMovesOnlyThisGrantsEndAndAnEndedGrantIsNotRenewed()
    {
        var (g, l, a, _) = Setup();
        var ours = Done(l.Grant(Player, Aura, S(10), Player, a));
        g.Now += 8000;
        Assert.Equal(new EntityId(9000), Done(ours.Renew(S(600))));
        Assert.Equal(g.Now + 600_000, g.EndOf(Player, Aura));
        Assert.Equal(S(600), ours.Remaining);
        g.Now += 600_001;
        Assert.False(ours.Active);
        Assert.Equal(TimeSpan.Zero, ours.Remaining);
        var t = ours.Renew(S(60));
        Assert.True(t.IsFaulted);
        Assert.IsType<InvalidOperationException>(t.Exception!.GetBaseException());
        Assert.True(Done(ours.Remove()).Ok);  // harmless
    }

    // A renewal that moves the end by less than a second is written too: the buff never ends before the grant does, and a
    // short grant renewed often has no gap (the buff is read a step late, so only a quarter second is let go)
    [Fact]
    public void ARenewalThatMovesTheEndALittleIsWrittenToo()
    {
        var (g, l, a, _) = Setup();
        var ours = Done(l.Grant(Player, Aura, S(10), Player, a));
        g.Now += 5000;
        g.Calls.Clear();
        Done(ours.Renew(S(5.6)));
        Assert.Equal(["renew 5 s"], g.Calls);
        Assert.Equal(g.Now + 5600, g.EndOf(Player, Aura));
        // the game's end a step later than Kiln's is the same end: nothing is written
        g.Ends[(Player, Aura)] = g.Now + 5600 + 80;
        g.Calls.Clear();
        g.Now += 100;
        Done(ours.Renew(S(5.5)));
        Assert.Empty(g.Calls);
    }

    // [TickThreadOnly]: off the tick thread a grant's Renew and Remove fault and change nothing (the ledger and the game's
    // buff are the tick thread's)
    [Fact]
    public void RenewAndRemoveOffTheTickThreadFaultAndChangeNothing()
    {
        var (g, l, a, _) = Setup();
        var ours = Done(l.Grant(Player, Aura, S(60), Player, a));
        var end = g.EndOf(Player, Aura);
        g.Calls.Clear();
        g.Tick = false;
        var remove = ours.Remove();
        var renew = ours.Renew(S(600));
        Assert.IsType<InvalidOperationException>(remove.Exception!.GetBaseException());
        Assert.IsType<InvalidOperationException>(renew.Exception!.GetBaseException());
        g.Tick = true;
        Assert.True(ours.Active);
        Assert.Empty(g.Calls);
        Assert.Equal(end, g.EndOf(Player, Aura));
        Assert.Single(l.Of(Player));
    }

    [Fact]
    public void AModsUnloadEndsItsGrantsAndOnlyThose()
    {
        var (g, l, a, b) = Setup();
        var ours = Done(l.Grant(Player, Aura, S(60), Player, a));
        var mine2 = Done(l.Grant(Other, Aura, S(60), Other, a));
        var theirs = Done(l.Grant(Other, Aura, S(30), Other, b));
        g.Retired[a]();
        Assert.False(ours.Active);
        Assert.False(mine2.Active);
        Assert.True(theirs.Active);
        Assert.Null(g.EndOf(Player, Aura));  // ours was the only share there
        Assert.Equal(g.Now + 30_000, g.EndOf(Other, Aura));  // shortened to the other mod's share
    }

    [Fact]
    public void AGrantEndsWhenItsTargetLeavesOrSomeoneTakesTheBuffOff()
    {
        var (g, l, a, _) = Setup();
        var ours = Done(l.Grant(Player, Aura, S(60), Player, a));
        var other = Done(l.Grant(Other, Aura, S(60), Other, a));
        g.Here.Remove(Player);  // the player disconnected
        g.Now += BuffGrants.SettleMs;
        g.Ends.Remove((Other, Aura));  // a plain RemoveBuff (any mod's) or the game's cleanse
        l.Sweep();
        Assert.False(ours.Active);
        Assert.False(other.Active);
        Assert.Empty(l.Of(Other));
        Assert.DoesNotContain("remove", g.Calls);
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public void ABuffKilnJustWroteIsNotTakenForGoneBeforeItIsOn()
    {
        var (g, l, a, _) = Setup();
        g.Pending = true;
        var ours = Done(l.Grant(Player, Aura, S(60), Player, a));
        l.Sweep();
        Assert.True(ours.Active);  // the impact applies it a step or two later
        Done(ours.Remove());
        Assert.Contains("remove", g.Calls);  // asked to go although not seen yet: never left on
    }

    [Fact]
    public void ANewWorldEndsTheLastOnesGrants()
    {
        var (g, l, a, _) = Setup();
        var ours = Done(l.Grant(Player, Aura, S(60), Player, a));
        g.World = 2;
        Assert.False(ours.Active);
        Assert.Empty(l.Of(Player));
        Assert.True(Done(ours.Remove()).Ok);
        Assert.Empty(g.Calls.Where(c => c == "remove"));
        var again = Done(l.Grant(Player, Aura, S(60), Player, a));
        l.EndAll();  // the world stops
        Assert.False(again.Active);
    }

    [Fact]
    public void ARefusedShorteningReturnsTheGameFailure()
    {
        var (game, ledger, a, b) = Setup();
        var first = Done(ledger.Grant(Player, Aura, S(120), Player, a));
        var second = Done(ledger.Grant(Player, Aura, S(60), Player, b));
        game.RefuseRenew = true;
        var result = Done(first.Remove());
        Assert.False(result.Ok);
        Assert.Contains("impact refused", result.Reason);
        Assert.True(second.Active);
    }

    [Fact]
    public void AFaultedRenewalKeepsTheOriginalGrantDeadline()
    {
        var (game, ledger, mod, _) = Setup();
        var grant = Done(ledger.Grant(Player, Aura, S(60), Player, mod));
        game.RefuseRenew = true;
        Assert.True(grant.Renew(S(600)).IsFaulted);
        Assert.Equal(S(60), grant.Remaining);
    }

    [Fact]
    public void DelayedReadbackOfAShorteningDoesNotInventAForeignShare()
    {
        var (game, ledger, a, b) = Setup();
        var first = Done(ledger.Grant(Player, Aura, S(120), Player, a));
        var second = Done(ledger.Grant(Player, Aura, S(60), Player, b));
        game.Pending = true; // the old 120 s is still visible until the shortening impact runs
        Assert.True(Done(first.Remove()).Ok);
        Assert.True(Done(second.Remove()).Ok);
        Assert.Contains("remove", game.Calls);
    }

    [Fact]
    public void AForeignRenewalAfterShorteningIsStillProtected()
    {
        var (game, ledger, a, b) = Setup();
        var longGrant = Done(ledger.Grant(Player, Aura, S(600), Player, a));
        var shortGrant = Done(ledger.Grant(Player, Aura, S(60), Player, b));
        Done(longGrant.Remove());
        game.Ends[(Player, Aura)] = game.Now + 300_000; // neither the prior 600 s nor the requested 60 s
        Done(shortGrant.Remove());
        Assert.Equal(game.Now + 300_000, game.EndOf(Player, Aura));
    }

    [Fact]
    public void ReadingBeforeAnExtensionAppliesKeepsItsPendingDeadline()
    {
        var (game, ledger, a, b) = Setup();
        var first = Done(ledger.Grant(Player, Aura, S(60), Player, a));
        game.Pending = true;
        Done(first.Renew(S(600)));
        var second = Done(ledger.Grant(Player, Aura, S(120), Player, b));
        Assert.Equal(["renew 60 s", "renew 600 s"], game.Calls);
        game.Ends[(Player, Aura)] = game.Now + 600_000;
        Done(second.Remove());
        Done(first.Remove());
        Assert.Contains("remove", game.Calls);
    }

    [Fact]
    public void ACleanseEndsOldGrantsBeforeTheNextSweep()
    {
        var (game, ledger, a, b) = Setup();
        var old = Done(ledger.Grant(Player, Aura, S(600), Player, a));
        game.Now += BuffGrants.SettleMs;
        game.Ends.Remove((Player, Aura));
        Assert.True(old.Renew(S(600)).IsFaulted);
        Assert.False(old.Active);
        var again = Done(ledger.Grant(Player, Aura, S(60), Player, b));
        Assert.True(again.Active);
        Assert.Equal(game.Now + 60_000, game.EndOf(Player, Aura));
    }

    [Fact]
    public void ANewGrantCannotBeAcceptedWhileTheLastRemovalIsInFlight()
    {
        var (game, ledger, a, b) = Setup();
        var last = Done(ledger.Grant(Player, Aura, S(120), Player, a));
        game.PendingRemoval = new();
        var removing = last.Remove();
        ledger.Sweep();
        Assert.False(removing.IsCompleted);
        Assert.True(ledger.Grant(Player, Aura, S(60), Player, b).IsFaulted);
        game.Ends.Remove((Player, Aura));
        game.PendingRemoval.SetResult(new BuffRemoveResult(Player, Aura, true, null));
        var again = Done(ledger.Grant(Player, Aura, S(60), Player, b));
        Assert.True(again.Active);
        Assert.Equal(game.Now + 60_000, game.EndOf(Player, Aura));
    }

    // Living Legends' ask (PR #47 review): a buff type the game saves with the character comes back with the player at the
    // next join (the server sends the character back to the player's game every 30 s and at the leave, with the buff and its
    // time left). GrantOptions.EndAtRejoin notes the grant when the player leaves while it holds, and the next join takes
    // the leftover off again: so a mod can grant a saved buff for hours, not 30 s renewed every 10 s.
    [Fact]
    public void ASavedGrantThatEndsAtRejoinIsTakenOffAtThePlayersNextJoin()
    {
        var (g, l, a, _) = Setup();
        var ours = Done(l.Grant(Player, Aura, TimeSpan.FromHours(2), Player, a, endAtRejoin: true));
        g.Now += 60_000;
        var left = g.EndOf(Player, Aura)!.Value - g.Now;
        g.Here.Remove(Player);  // the player leaves: his game keeps the character with the buff
        g.Ends.Remove((Player, Aura));
        l.Sweep();
        Assert.Equal(BuffGrantEnd.TargetGone, EndOf(ours));
        var note = Assert.Single(g.Stored);
        Assert.Equal((Hero, Aura, 0L, "living-legends"), (note.Character, note.BuffId, note.KeepMs, note.Mod));
        // the next join, in another slot, an hour later: the buff is back with the time it had left
        var back = new EntityId(7);
        g.Now += 3_600_000;
        g.Here.Add(back);
        g.Characters[back] = Hero;
        g.Ends[(back, Aura)] = g.Now + left;
        g.Calls.Clear();
        l.Sweep();
        Assert.Equal(["remove"], g.Calls);
        Assert.Null(g.EndOf(back, Aura));
        Assert.Empty(g.Stored);
        l.Sweep();
        Assert.Equal(["remove"], g.Calls);  // once
    }

    [Fact]
    public void AtTheNextJoinTheBuffKeepsWhatAnotherSourceStillHad()
    {
        var (g, l, a, b) = Setup();
        g.Ends[(Player, Aura)] = g.Now + 600_000;  // the game (or a plain ApplyBuffById) gave 10 min first
        Done(l.Grant(Player, Aura, TimeSpan.FromHours(2), Player, a, endAtRejoin: true));
        Done(l.Grant(Player, Aura, S(300), Player, b));  // another mod's grant without the option: 5 min
        g.Now += 60_000;
        g.Here.Remove(Player);
        l.Sweep();
        Assert.Equal(540_000, Assert.Single(g.Stored).KeepMs);  // the game's 10 min, 9 left
        var back = new EntityId(7);
        g.Here.Add(back);
        g.Characters[back] = Hero;
        g.Ends[(back, Aura)] = g.Now + 7_140_000;
        g.Calls.Clear();
        l.Sweep();
        Assert.Equal(["renew 540 s"], g.Calls);
        Assert.Equal(g.Now + 540_000, g.EndOf(back, Aura));
        Assert.Empty(g.Stored);
    }

    [Fact]
    public void ANewGrantWaitsUntilThePendingRejoinRemovalHasFinished()
    {
        var (g, l, a, _) = Setup();
        g.Stored = [new RejoinNote(Hero, Aura, 0, "living-legends", DateTime.UtcNow)];
        g.Ends[(Player, Aura)] = g.Now + 7_000_000;
        g.PendingRemoval = new(TaskCreationOptions.RunContinuationsAsynchronously);
        l.Sweep();
        Assert.False(g.PendingRemoval.Task.IsCompleted);
        var granting = l.Grant(Player, Aura, S(600), Player, a);
        var refused = Assert.IsType<InvalidOperationException>(granting.Exception?.GetBaseException());
        Assert.Contains("removal", refused.Message);
        Assert.Equal(0, l.Count);
        g.Ends.Remove((Player, Aura));
        g.PendingRemoval.SetResult(new BuffRemoveResult(Player, Aura, true, null));
        g.PendingRemoval = null;
        var ours = Done(l.Grant(Player, Aura, S(600), Player, a));
        l.Sweep();
        Assert.True(ours.Active);
        Assert.Equal(g.Now + 600_000, g.EndOf(Player, Aura));
        Assert.Empty(g.Stored);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void FailedRejoinCleanupKeepsTheNoteAndRetries(bool shorten, bool pending)
    {
        var (g, l, _, _) = Setup();
        var keep = shorten ? 540_000 : 0;
        g.Stored = [new RejoinNote(Hero, Aura, keep, "living-legends", DateTime.UtcNow)];
        g.Ends[(Player, Aura)] = g.Now + 7_000_000;
        g.RefuseRenew = shorten;
        g.RefuseRemove = !shorten;
        if (pending) g.PendingRemoval = new(TaskCreationOptions.RunContinuationsAsynchronously);
        l.Sweep();
        if (pending)
        {
            g.PendingRemoval!.SetResult(new BuffRemoveResult(Player, Aura, false, "removal refused"));
            l.Sweep();
        }
        Assert.Single(g.Stored);
        Assert.Contains(g.Calls, c => c.StartsWith("warn ", StringComparison.Ordinal));
        g.RefuseRemove = g.RefuseRenew = false;
        g.PendingRemoval = null;
        l.Sweep();
        Assert.Empty(g.Stored);
        Assert.Equal(shorten ? g.Now + keep : null, g.EndOf(Player, Aura));
    }

    [Fact]
    public void WithoutTheOptionOrForABuffTheGameDoesNotSaveNothingIsNoted()
    {
        var (g, l, a, _) = Setup();
        const uint Unsaved = 0x0e0e0001u;
        g.NotSaved.Add(Unsaved);
        Done(l.Grant(Player, Aura, TimeSpan.FromHours(2), Player, a));
        Done(l.Grant(Player, Unsaved, TimeSpan.FromHours(2), Player, a, endAtRejoin: true));
        g.Here.Remove(Player);
        l.Sweep();
        Assert.Empty(g.Stored);
        Assert.Equal(0, g.Saves);
    }

    // the mod grants again at the join, before Kiln's look: the leftover is not a share, so the buff gets the new grant's end
    [Fact]
    public void AGrantAtTheNextJoinCutsTheLeftoverToTheShares()
    {
        var (g, l, a, _) = Setup();
        Done(l.Grant(Player, Aura, TimeSpan.FromHours(2), Player, a, endAtRejoin: true));
        g.Here.Remove(Player);
        l.Sweep();
        var back = new EntityId(7);
        g.Here.Add(back);
        g.Characters[back] = Hero;
        g.Ends[(back, Aura)] = g.Now + 7_000_000;
        g.Calls.Clear();
        var again = Done(l.Grant(back, Aura, S(600), back, a));
        Assert.Equal(["renew 600 s"], g.Calls);
        Assert.Equal(g.Now + 600_000, g.EndOf(back, Aura));
        Assert.Empty(g.Stored);
        l.Sweep();
        Assert.Equal(["renew 600 s"], g.Calls);
        Done(again.Remove());
        Assert.Null(g.EndOf(back, Aura));  // the last share: off, the leftover with it
    }

    // the server stops with the player in game, and starts again: the note is in kiln/data, so the next join still finds it
    [Fact]
    public void TheNoteOutlivesTheWorldAndARestart()
    {
        var (g, l, a, _) = Setup();
        Done(l.Grant(Player, Aura, TimeSpan.FromHours(2), Player, a, endAtRejoin: true));
        l.EndAll();
        Assert.Single(g.Stored);
        var g2 = new Game { Stored = g.Stored };
        var l2 = new BuffGrants(g2);
        var back = new EntityId(2);
        g2.Here.Add(back);
        g2.Characters[back] = Hero;
        g2.Ends[(back, Aura)] = g2.Now + 7_000_000;
        l2.Sweep();
        Assert.Equal(["remove"], g2.Calls);
        Assert.Empty(g2.Stored);
    }

    [Fact]
    public void ANoteWhoseBuffDidNotComeBackGoesAfterAWhile()
    {
        var (g, l, a, _) = Setup();
        Done(l.Grant(Player, Aura, TimeSpan.FromHours(2), Player, a, endAtRejoin: true));
        g.Here.Remove(Player);
        l.Sweep();
        var back = new EntityId(7);
        g.Here.Add(back);
        g.Characters[back] = Hero;  // back without it (it ran out on another server)
        l.Sweep();
        Assert.Single(g.Stored);
        g.Now += BuffGrants.RejoinWindowMs + 1;
        l.Sweep();
        Assert.Empty(g.Stored);
        Assert.DoesNotContain("remove", g.Calls);
    }

    [Fact]
    public void EndAtRejoinIsForAPlayersCharacter()
    {
        var (g, l, a, _) = Setup();
        var creature = new EntityId(900);
        g.Here.Add(creature);
        var e = Assert.IsType<ArgumentException>(l.Grant(creature, Aura, S(60), creature, a, endAtRejoin: true).Exception!.GetBaseException());
        Assert.Equal("target", e.ParamName);
        g.Characters[Player] = Guid.Empty;  // kiln.characters cannot read his character
        var off = Assert.IsType<KilnUnavailableException>(l.Grant(Player, Aura, S(60), Player, a, endAtRejoin: true).Exception!.GetBaseException());
        Assert.Equal("kiln.characters", off.Capability);
        Assert.Equal(0, l.Count);
        Assert.Empty(g.Calls);
    }

    [Fact]
    public void TheNotesFileKeepsWhatTheNextStartNeeds()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kiln-rejoin-" + Guid.NewGuid().ToString("N"));
        var path = RejoinFile.PathOf(dir);
        try
        {
            Assert.EndsWith(Path.Combine("data", "abilities", "buff-rejoins.json"), path);
            Assert.Empty(RejoinFile.Load(path));
            var note = new RejoinNote(Hero, Aura, 540_000, "living-legends", new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc));
            RejoinFile.Save(path, [note]);
            Assert.Contains("\"buff\": \"0xcdbe9c80\"", File.ReadAllText(path));
            Assert.Equal(note, Assert.Single(RejoinFile.Load(path)));
            RejoinFile.Save(path, []);
            Assert.False(File.Exists(path));  // nothing to keep: no file, so the next start starts no watch
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TheNotesFileSkipsCorruptEntriesWithoutLosingValidNotes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kiln-rejoin-" + Guid.NewGuid().ToString("N"));
        var path = RejoinFile.PathOf(dir);
        try
        {
            var note = new RejoinNote(Hero, Aura, 540_000, "living-legends", DateTime.UtcNow);
            RejoinFile.Save(path, [note]);
            File.WriteAllText(path, File.ReadAllText(path).Replace("\"notes\": [", "\"notes\": [null, {} ,"));
            Assert.Equal(note, Assert.Single(RejoinFile.Load(path)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void LoadingOversizedNotesKeepsOnlyTheNewest4096()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kiln-rejoin-" + Guid.NewGuid().ToString("N"));
        var path = RejoinFile.PathOf(dir);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var notes = Enumerable.Range(1, BuffGrants.MaxRejoinNotes + 1).Select(i => new
            {
                character = Hero, buff = $"0x{i:x8}", keepMs = 0, mod = "living-legends", noted = DateTime.UnixEpoch.AddSeconds(i),
            });
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new { format = 1, notes }));
            var loaded = RejoinFile.Load(path);
            Assert.Equal(BuffGrants.MaxRejoinNotes, loaded.Count);
            Assert.DoesNotContain(loaded, n => n.BuffId == 1);
            Assert.Contains(loaded, n => n.BuffId == BuffGrants.MaxRejoinNotes + 1);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void IsBuffSavedReadsTheGamesBuffTable()
    {
        var saved = new Dictionary<uint, bool> { [Aura] = true, [0x0e0e0001u] = false };
        GameBuffTypes.Override = id => new GameBuffTypes.Facts(saved.ContainsKey(id), saved.TryGetValue(id, out var x) && x);
        try
        {
            Assert.True(Abilities.IsBuffSaved(Aura));
            Assert.False(Abilities.IsBuffSaved(0x0e0e0001u));
            var e = Assert.Throws<ArgumentException>(() => Abilities.IsBuffSaved(0x12345678u));
            Assert.Equal("buffId", e.ParamName);
            Assert.Contains("0x12345678", e.Message);
            Assert.Throws<ArgumentException>(() => Abilities.IsBuffSaved(0));
            GameBuffTypes.Override = _ => null;  // kiln.gamedata cannot say
            Assert.Equal("kiln.gamedata", Assert.Throws<KilnUnavailableException>(() => Abilities.IsBuffSaved(Aura)).Capability);
        }
        finally
        {
            GameBuffTypes.Override = null;
        }
    }

    [Fact]
    public void GrantBuffWithNoOptionsFaultsTheTask()
    {
        var t = Abilities.GrantBuffWith(Player, Aura, S(60), null!);
        Assert.IsType<ArgumentNullException>(t.Exception!.GetBaseException());
    }

    // Living Legends' ask (PR #47 review): a grant's end as a Task, so a mod needs no look at Active each tick. It completes
    // once, with why, where Kiln notices the end; its continuations never run inside Kiln's code (the sweep, a Remove).
    private static BuffGrantEnd? EndOf(BuffGrant g) => g.Ended.IsCompletedSuccessfully ? g.Ended.Result : null;

    [Fact]
    public void EndedSaysWhyAGrantEnded()
    {
        var (g, l, a, b) = Setup();
        var removed = Done(l.Grant(Player, Aura, S(60), Player, a));
        var expired = Done(l.Grant(Player, 0x0e0e0001u, S(5), Player, a));
        var gone = Done(l.Grant(Other, Aura, S(60), Other, a));
        var unloaded = Done(l.Grant(Player, 0x0e0e0002u, S(60), Player, b));
        Assert.All(new[] { removed, expired, gone, unloaded }, x => Assert.False(x.Ended.IsCompleted));
        Done(removed.Remove());
        Assert.Equal(BuffGrantEnd.Removed, EndOf(removed));
        g.Retired[b]();
        Assert.Equal(BuffGrantEnd.OwnerUnloaded, EndOf(unloaded));
        g.Here.Remove(Other);  // the player disconnected
        g.Now += 6000;
        g.Ends.Remove((Player, 0x0e0e0001u));  // the game's buff ran out with the grant
        l.Sweep();
        Assert.Equal(BuffGrantEnd.Expired, EndOf(expired));
        Assert.Equal(BuffGrantEnd.TargetGone, EndOf(gone));
        // once: a later Remove does not change it
        Done(removed.Remove());
        Done(expired.Remove());
        Assert.Equal(BuffGrantEnd.Removed, EndOf(removed));
        Assert.Equal(BuffGrantEnd.Expired, EndOf(expired));
    }

    [Fact]
    public void EndedSaysWhenSomeoneElseTookTheBuffOffOrTheWorldEnded()
    {
        var (g, l, a, b) = Setup();
        var ours = Done(l.Grant(Player, Aura, S(60), Player, a));
        var theirs = Done(l.Grant(Player, Aura, S(90), Player, b));
        g.Now += BuffGrants.SettleMs;
        g.Ends.Remove((Player, Aura));  // a plain RemoveBuff or the game's cleanse: the one buff is gone for both
        l.Sweep();
        Assert.Equal(BuffGrantEnd.TakenOff, EndOf(ours));
        Assert.Equal(BuffGrantEnd.TakenOff, EndOf(theirs));
        var stop = Done(l.Grant(Player, Aura, S(60), Player, a));
        l.EndAll();  // the world stops
        Assert.Equal(BuffGrantEnd.WorldEnded, EndOf(stop));
        var next = Done(l.Grant(Player, Aura, S(60), Player, a));
        g.World = 2;  // a new world
        l.Sweep();
        Assert.Equal(BuffGrantEnd.WorldEnded, EndOf(next));
    }

    [Fact]
    public void RemovingAfterTheTargetLeftReportsTargetGoneForEveryShare()
    {
        var (g, l, a, b) = Setup();
        var ours = Done(l.Grant(Player, Aura, S(60), Player, a));
        var theirs = Done(l.Grant(Player, Aura, S(90), Player, b));
        g.Here.Remove(Player);
        Done(ours.Remove());
        Assert.Equal(BuffGrantEnd.TargetGone, EndOf(ours));
        Assert.Equal(BuffGrantEnd.TargetGone, EndOf(theirs));
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public void RemovingAfterACleanseReportsTakenOffForEveryShare()
    {
        var (g, l, a, b) = Setup();
        var ours = Done(l.Grant(Player, Aura, S(60), Player, a));
        var theirs = Done(l.Grant(Player, Aura, S(90), Player, b));
        g.Now += BuffGrants.SettleMs;
        g.Ends.Remove((Player, Aura));
        Done(ours.Remove());
        Assert.Equal(BuffGrantEnd.TakenOff, EndOf(ours));
        Assert.Equal(BuffGrantEnd.TakenOff, EndOf(theirs));
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task ExplicitlySavedCloneEndAtRejoinAndAsyncRegrantNeverBecomeForeignShare()
    {
        const uint ExplicitClone = 0xcafe0001u;
        const uint InheritedClone = 0xcafe0002u;
        var (g, l, a, _) = Setup();
        g.NotSaved.Add(InheritedClone);  // inherited-only clone: effective IsBuffSaved == false

        // Inherited-only clone with EndAtRejoin does NOT write a rejoin note (it will not save).
        Done(l.Grant(Player, InheritedClone, S(600), Player, a, endAtRejoin: true));
        // Explicitly saved clone with EndAtRejoin DOES write a rejoin note.
        Done(l.Grant(Player, ExplicitClone, S(600), Player, a, endAtRejoin: true));
        g.Here.Remove(Player);
        l.Sweep();
        var note = Assert.Single(g.Stored);
        Assert.Equal(ExplicitClone, note.BuffId);
        Assert.Equal(0, note.KeepMs);

        // Player rejoins with the explicitly saved clone returning (550 s left); mod re-grants 60 s BEFORE sweep
        // with an asynchronously completing Renew task: leftover must not become a foreign share and note is forgotten.
        var back = new EntityId(9);
        g.Here.Add(back);
        g.Characters[back] = Hero;
        g.Ends[(back, ExplicitClone)] = g.Now + 550_000;
        g.PendingRenew = new TaskCompletionSource<EntityId>(TaskCreationOptions.RunContinuationsAsynchronously);
        g.Calls.Clear();

        var granting = l.Grant(back, ExplicitClone, S(60), back, a);
        Assert.False(granting.IsCompleted);
        Assert.Single(g.Stored);  // note stays until the async renew completes
        g.PendingRenew.SetResult(new EntityId(9001));
        var again = await granting;
        g.PendingRenew = null;

        Assert.Empty(g.Stored);  // forgotten once async renew succeeded
        Assert.Equal(["renew 60 s"], g.Calls);
        Assert.Equal(g.Now + 60_000, g.EndOf(back, ExplicitClone));
        Done(again.Remove());
        Assert.Null(g.EndOf(back, ExplicitClone));  // no leftover foreign share survived
    }

    [Fact]
    public async Task DelayedGrantCannotForgetTheNextDeparturesNote()
    {
        var (g, l, a, _) = Setup();
        g.Stored = [new RejoinNote(Hero, Aura, 0, "old", DateTime.UtcNow)];
        g.Ends[(Player, Aura)] = g.Now + 550_000;
        g.PendingRenew = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = l.Grant(Player, Aura, S(60), Player, a, endAtRejoin: true);
        Assert.False(pending.IsCompleted);
        l.EndAll();
        var next = Assert.Single(g.Stored);
        Assert.Equal(a.Info.Id, next.Mod);
        g.PendingRenew.SetResult(new EntityId(9001));
        await pending;
        Assert.Equal(next, Assert.Single(g.Stored));
    }

    [Fact]
    public async Task PlaceholderBuffCleanupRemovesOnlyPlaceholderBuffsIncludingPermanentOnes()
    {
        const uint GameBuff = 0x11000001u;
        const uint ActiveClone = 0xcafe0010u;
        const uint PermPlaceholder = 0xcafe0020u;
        const uint TimedPlaceholder = 0xcafe0021u;
        var placeholders = new HashSet<uint> { PermPlaceholder, TimedPlaceholder };
        IReadOnlyList<EntityBuff> live =
        [
            new(GameBuff, "Buff", S(300)),
            new(ActiveClone, "Debuff", S(600)),
            new(PermPlaceholder, "Debuff", null),        // permanent saved buff from removed mod
            new(TimedPlaceholder, "Buff", S(1200)),
            new(TimedPlaceholder, "Buff", S(300)),  // only request one removal per ID
        ];
        var removed = new List<uint>();
        var results = await PlaceholderBuffCleanup.Clean(Player, placeholders, _ => live, (t, id) =>
        {
            removed.Add(id);
            return Task.FromResult(new BuffRemoveResult(t, id, id == PermPlaceholder, "target left"));
        });
        Assert.Equal([true, false], results.Select(r => r.Ok).ToArray());
        Assert.Equal([PermPlaceholder, TimedPlaceholder], removed);
    }

    [Fact]
    public void EndedRunsNoContinuationInsideKilnsCode()
    {
        var (g, l, a, _) = Setup();
        var ours = Done(l.Grant(Player, Aura, S(60), Player, a));
        var thread = Environment.CurrentManagedThreadId;
        var inline = false;
        var ran = new ManualResetEventSlim();
        ours.Ended.ContinueWith(_ =>
        {
            inline = Environment.CurrentManagedThreadId == thread && !ran.IsSet;
            ran.Set();
        }, TaskContinuationOptions.ExecuteSynchronously);
        Done(ours.Remove());
        Assert.True(ran.Wait(TimeSpan.FromSeconds(5)));
        Assert.False(inline);
    }

    // Living Legends' ask (PR #47 review): a typo in a chapter's buff id used to be granted, the game logged "Unknown Buff"
    // and the sweep ended the grant about 3 s later, so the mod granted it again and again. The game's buff table says
    // which ids exist: an id it does not have is a bad argument, refused before anything is written.
    [Fact]
    public void ABuffIdTheGameDoesNotKnowIsRefusedBeforeAnythingIsWritten()
    {
        var (g, l, a, _) = Setup();
        const uint Typo = 0x12345678u;
        g.Unknown.Add(Typo);
        var t = l.Grant(Player, Typo, S(60), Player, a);
        var e = Assert.IsType<ArgumentException>(t.Exception!.GetBaseException());
        Assert.Equal("buffId", e.ParamName);
        Assert.Contains("0x12345678", e.Message);
        Assert.Contains("buff table", e.Message);
        Assert.Empty(g.Calls);
        Assert.Equal(0, l.Count);
        Assert.Null(g.EndOf(Player, Typo));
        // a known id on the same target is granted as before
        Assert.True(Done(l.Grant(Player, Aura, S(60), Player, a)).Active);
    }

    // kiln.gamedata not loaded or not ready: the table says nothing, so nothing is refused (the game's own answer stays:
    // it logs "Unknown Buff" and Kiln's look ends the grant)
    [Fact]
    public void ABuffTableKilnCannotReadRefusesNothing()
    {
        var (g, l, a, _) = Setup();
        g.Unknown.Add(0x12345678u);
        g.TableReadable = false;
        Assert.True(Done(l.Grant(Player, 0x12345678u, S(60), Player, a)).Active);
    }

    [Fact]
    public void BadArgumentsFaultTheGrant()
    {
        var (_, l, a, _) = Setup();
        Assert.IsType<ArgumentException>(l.Grant(Player, 0, S(60), Player, a).Exception!.GetBaseException());
        Assert.IsType<ArgumentException>(l.Grant(EntityId.None, Aura, S(60), Player, a).Exception!.GetBaseException());
        Assert.IsType<ArgumentOutOfRangeException>(l.Grant(Player, Aura, TimeSpan.Zero, Player, a).Exception!.GetBaseException());
        Assert.IsType<ArgumentOutOfRangeException>(l.Grant(Player, Aura, TimeSpan.FromDays(8), Player, a).Exception!.GetBaseException());
        Assert.IsType<ArgumentException>(l.Grant(new EntityId(77), Aura, S(60), Player, a).Exception!.GetBaseException());  // not in the world
        Assert.Equal(0, l.Count);
    }
}
