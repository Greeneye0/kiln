// SPDX-License-Identifier: MIT
// Identical copies keep their own data through a relog of a world hosted offline (GitHub #394, 0.2.0-dev.33.25). The
// character loader makes the items in its own link order (FakeInstanceWorld.RealLoaderOrder), and the world is left in one
// of the two ways real logs show: from the pause menu, which stops the world, or with the world stepping.
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class InstanceTwinRelogTests : IDisposable
{
    private readonly InstanceHarness _h = new();
    private static readonly InstanceFields Sword = Rec.Of(Rec.Sword, level: 5);
    private static readonly InstanceFields Chest = Rec.Of(Rec.Sword, level: 20, perksAvailable: 5);
    private uint _revision = 1;

    public void Dispose() => _h.Dispose();

    public enum Exit
    {
        /// <summary>The leave save and the shutdown save run with no simulation step between them, so the leave is read once.</summary>
        PauseMenu,
        /// <summary>The world steps: the leave gets its snapshot staging while the player entity is still there.</summary>
        Stepping,
        /// <summary>The same, and the shutdown save comes in the step the items go: it cannot tell yet that the player left
        /// with them.</summary>
        SteppingGoneAtTheShutdownSave,
    }

    private FakeInstanceWorld W => _h.World;

    private EntityId JoinWith(params (int Slot, InstanceFields Fields)[] file)
    {
        W.CharacterFiles[Hero] = [.. file];
        W.RealLoaderOrder = true;
        var p = W.Join(Hero);
        _h.Tick();
        return p;
    }

    private void Autosave(EntityId p)
    {
        _h.Save(_revision++);
        W.SendCharacter(p);
    }

    private void Leave(EntityId p, Exit exit, Action? afterLeaveSave = null)
    {
        var leave = _revision++;
        if (exit == Exit.PauseMenu)
        {
            _h.SaveFirstStagingOnly(leave, SaveReason.PlayerLeft);
            afterLeaveSave?.Invoke();
            W.SendCharacter(p);
            W.DestroyPlayerEntityListed(p);
        }
        else
        {
            Store.Stage(leave, SaveReason.PlayerLeft, late: false);
            afterLeaveSave?.Invoke();
            W.BeginLeave(p);
            W.Step += 1;
            _h.Tick();
            Store.Stage(leave, SaveReason.PlayerLeft, late: false, snapshot: true);
            Store.Commit(leave, 1000 + leave, SaveReason.PlayerLeft);
            W.SendCharacter(p);
            W.DestroyPlayerEntity(p);
            W.Step += 1;
            _h.Tick();
            W.TearDown(p);
            if (exit == Exit.Stepping) _h.Tick();
        }
        _h.SaveFirstStagingOnly(_revision++, SaveReason.Shutdown);
    }

    /// <summary>The world loaded again, the player joined, nothing matched yet.</summary>
    private EntityId Load()
    {
        _h.Restart(_revision - 1, FakeInstanceWorld.Load(W.SaveGame()));
        W.RealLoaderOrder = true;
        return W.Join(Hero);
    }

    private EntityId Relog(EntityId p, Exit exit)
    {
        Leave(p, exit);
        var back = Load();
        _h.Tick();
        return back;
    }

    private int? CountAt(EntityId p, int slot) => _h.Count(W.At(p, slot));

    private void AssertBothAside(EntityId back)
    {
        Assert.Null(CountAt(back, 10));
        Assert.Null(CountAt(back, 11));
        Assert.Equal(2, _h.Parked().Count(x => x.State == ParkedState.SetAside));
    }

    // ---- the report's inventory ----

    [Theory]
    [InlineData(Exit.PauseMenu)]
    [InlineData(Exit.Stepping)]
    public void TheReportsCopiesKeepTheirOwnDataAtEveryRelog(Exit exit)
    {
        // 28 copies of one chest piece: links 7, 8 and 9 full, four in link 10; a few other items around them
        var p = JoinWith((256, Rec.Of(Rec.Ring, level: 2)), (264, Rec.Of(Rec.Can, level: 1)), (3, Rec.Of(Rec.Bow, level: 9)));
        var copies = Enumerable.Range(312, 28).ToArray();
        foreach (var slot in copies) _h.Tag(W.Give(p, slot, Chest), slot);
        _h.Tick();
        Autosave(p);
        for (var relog = 1; relog <= 2; relog++)  // the second one joins with the copies already in the file
        {
            p = Relog(p, exit);
            Assert.All(copies, slot => Assert.Equal(slot, CountAt(p, slot)));
            Assert.Empty(_h.Parked());
        }
    }

    // ---- two identical items ----

    [Theory]
    [InlineData(false, Exit.PauseMenu)]
    [InlineData(true, Exit.PauseMenu)]
    [InlineData(false, Exit.Stepping)]
    [InlineData(true, Exit.Stepping)]
    public void TwinsInOneLinkKeepTheirOwnData(bool both, Exit exit)
    {
        var p = JoinWith((10, Sword), (11, Sword));
        _h.Tag(W.At(p, 10), 1);
        if (both) _h.Tag(W.At(p, 11), 2);
        _h.Tick();
        Autosave(p);
        for (var relog = 1; relog <= 2; relog++)
        {
            p = Relog(p, exit);
            Assert.Equal(1, CountAt(p, 10));
            Assert.Equal(both ? 2 : null, CountAt(p, 11));
            Assert.Empty(_h.Parked());
        }
    }

    [Theory]
    [InlineData(false, Exit.PauseMenu)]
    [InlineData(true, Exit.PauseMenu)]
    [InlineData(false, Exit.Stepping)]
    [InlineData(true, Exit.Stepping)]
    public void AWornItemAndItsTwinInTheBackpackKeepTheirOwnData(bool both, Exit exit)
    {
        var p = JoinWith((256, Sword), (10, Sword));
        _h.Tag(W.At(p, 256), 1);
        if (both) _h.Tag(W.At(p, 10), 2);
        _h.Tick();
        Autosave(p);
        for (var relog = 1; relog <= 2; relog++)
        {
            p = Relog(p, exit);
            Assert.Equal(1, CountAt(p, 256));
            Assert.Equal(both ? 2 : null, CountAt(p, 10));
            Assert.Empty(_h.Parked());
        }
    }

    // ---- what stays set aside ----

    [Fact]
    public void ALeaveWithAStepBeforeTheShutdownSaveAndNoSecondReadKeepsTwinsAside()
    {
        var p = JoinWith((10, Sword), (11, Sword));
        _h.Tag(W.At(p, 10), 1);
        _h.Tag(W.At(p, 11), 2);
        _h.Tick();
        Autosave(p);
        var leave = _revision++;
        _h.SaveFirstStagingOnly(leave, SaveReason.PlayerLeft);
        W.SendCharacter(p);
        W.DestroyPlayerEntityListed(p);
        W.Step += 1;                                       // the world ran on: the one read may not be what was written
        _h.SaveFirstStagingOnly(_revision++, SaveReason.Shutdown);
        var back = Load();
        _h.Tick();
        AssertBothAside(back);
    }

    [Fact]
    public void ACrashBetweenTheLeaveSaveAndTheShutdownSaveKeepsTwinsAside()
    {
        var p = JoinWith((10, Sword), (11, Sword));
        _h.Tag(W.At(p, 10), 1);
        _h.Tag(W.At(p, 11), 2);
        _h.Tick();
        Autosave(p);
        _h.SaveFirstStagingOnly(_revision++, SaveReason.PlayerLeft);
        W.SendCharacter(p);
        var back = Load();
        _h.Tick();
        AssertBothAside(back);
    }

    [Theory]
    [InlineData(SaveReason.Request)]
    [InlineData(SaveReason.Backup)]
    [InlineData(SaveReason.Unknown)]
    public void ASaveReadBeforeTheStepNeverVouchesForTwinsSwappedInThatStep(SaveReason reason)
    {
        // A mod's Saves.Request and Saves.Backup run before the step's simulation (kiln.saves issues them in Pre), so the
        // step comes after their read and before a shutdown save that carries the same step number.
        var p = JoinWith((10, Sword), (11, Sword));
        var a = W.At(p, 10);
        var b = W.At(p, 11);
        _h.Tag(a, 1);
        _h.Tag(b, 2);
        _h.Tick();
        Autosave(p);
        W.Step += 1;
        _h.SaveFirstStagingOnly(_revision++, reason);
        W.Swap(a, b, seen: false);                          // the simulation of this step
        W.SendCharacter(p);
        W.DestroyPlayerEntityListed(p);
        _h.SaveFirstStagingOnly(_revision++, SaveReason.Shutdown);
        var back = Load();
        _h.Tick();
        AssertBothAside(back);
    }

    [Fact]
    public void ALeaveSaveQueuedIntoTheNextStepNeverVouchesForTwinsSwappedInThatStep()
    {
        // accepted off the tick thread: Kiln reads it at the start of the next step, before that step's simulation
        var p = JoinWith((10, Sword), (11, Sword));
        var a = W.At(p, 10);
        var b = W.At(p, 11);
        _h.Tag(a, 1);
        _h.Tag(b, 2);
        _h.Tick();
        Autosave(p);
        W.Step += 1;
        var leave = _revision++;
        Store.Stage(leave, SaveReason.PlayerLeft, late: false, queued: true);
        W.Swap(a, b, seen: false);
        Store.Commit(leave, 1000 + leave, SaveReason.PlayerLeft);
        W.SendCharacter(p);
        W.DestroyPlayerEntityListed(p);
        _h.SaveFirstStagingOnly(_revision++, SaveReason.Shutdown);
        var back = Load();
        _h.Tick();
        AssertBothAside(back);
    }

    // ---- records that waited through a visit ----

    /// <summary>The character comes back from another world with one more item, so its records keep waiting.</summary>
    private EntityId VisitWithAnotherItem(EntityId p)
    {
        Leave(p, Exit.SteppingGoneAtTheShutdownSave);
        var world = FakeInstanceWorld.Load(W.SaveGame());
        world.CharacterFiles[Hero].Add((20, Rec.Of(Rec.Ring, level: 2)));
        _h.Restart(_revision - 1, world);
        W.RealLoaderOrder = true;
        var back = W.Join(Hero);
        _h.Tick();
        return back;
    }

    [Theory]
    [InlineData(11)]    // both in the backpack
    [InlineData(256)]   // one worn
    public void TwinsThatTradePlacesWhileTheirDataWaitsNeverGetEachOthers(int other)
    {
        var p = JoinWith((10, Sword), (other, Sword));
        _h.Tag(W.At(p, 10), 1);
        _h.Tag(W.At(p, other), 2);
        _h.Tick();
        Autosave(p);
        p = VisitWithAnotherItem(p);
        Assert.Null(CountAt(p, 10));
        Assert.Null(CountAt(p, other));
        Assert.Equal(2, _h.Parked().Count);
        W.Swap(W.At(p, 10), W.At(p, other));                // nobody can follow them: they carry no data now
        W.Destroy(W.At(p, 20));                             // and the inventory looks as it did
        Autosave(p);
        for (var relog = 0; relog < 2; relog++)
        {
            p = Relog(p, Exit.SteppingGoneAtTheShutdownSave);
            Assert.Null(CountAt(p, 10));
            Assert.Null(CountAt(p, other));
            Assert.Equal(2, _h.Parked().Count);             // kept, for a mod or an admin to give back
        }
    }

    [Fact]
    public void AnItemWithNoLookAlikeStillComesBackAfterAVisitItWaitedThrough()
    {
        var p = JoinWith((10, Sword), (11, Rec.Of(Rec.Bow, level: 9)));
        _h.Tag(W.At(p, 10), 1);
        _h.Tick();
        Autosave(p);
        p = VisitWithAnotherItem(p);
        Assert.Null(CountAt(p, 10));
        W.Destroy(W.At(p, 20));
        Autosave(p);
        p = Relog(p, Exit.SteppingGoneAtTheShutdownSave);
        Assert.Equal(1, CountAt(p, 10));
        Assert.Empty(_h.Parked());
    }

    [Fact]
    public void ATwinTaggedInTheVisitTheOldDataWaitedThroughKeepsItsNewData()
    {
        var p = JoinWith((10, Sword), (11, Sword));
        _h.Tag(W.At(p, 10), 1);
        _h.Tick();
        Autosave(p);
        p = VisitWithAnotherItem(p);
        _h.Tag(W.At(p, 10), 3);                             // a mod starts over on the item
        W.Destroy(W.At(p, 20));
        _h.Tick();
        Autosave(p);
        p = Relog(p, Exit.SteppingGoneAtTheShutdownSave);
        Assert.Equal(3, CountAt(p, 10));
        Assert.Null(CountAt(p, 11));
        Assert.Equal(1, Assert.Single(_h.Parked()).Value!.Count);
    }

    [Fact]
    public void TwinsThatTradePlacesInAVisitKilnCouldNotReadNeverGetEachOthersData()
    {
        var p = JoinWith((10, Sword), (11, Sword));
        _h.Tag(W.At(p, 10), 1);
        _h.Tag(W.At(p, 11), 2);
        _h.Tick();
        Autosave(p);
        Leave(p, Exit.Stepping);
        _h.Restart(_revision - 1, FakeInstanceWorld.Load(W.SaveGame()));
        W.RealLoaderOrder = true;
        W.Off = true;                                       // items.instances is off for this whole session
        p = W.Join(Hero);
        _h.Tick();
        W.Swap(W.At(p, 10), W.At(p, 11));
        W.Step += 1;
        Autosave(p);
        W.Crash(p);
        p = Load();
        _h.Tick();
        Assert.Null(CountAt(p, 10));
        Assert.Null(CountAt(p, 11));
        Assert.Equal(2, _h.Parked().Count);
    }

    [Fact]
    public void AJoinNeverTakesTheWitnessIdOfAnEarlierJoinThatIsStillKept()
    {
        // Only 16 bits of the join counter are in the id: after 65536 joins it comes round again.
        var p = JoinWith((10, Sword), (11, Sword));
        _h.Tag(W.At(p, 10), 1);
        _h.Tick();
        Autosave(p);
        var hero = Store.Instances.Holders.Single(x => x.Key.Kind == HolderKind.Player);
        var first = Assert.Single(hero.Witness.Keys, id => id >= InstanceMatcher.JoinIdBase);
        var kept = hero.Witness[first];
        hero.Joins += InstanceMatcher.JoinCountMask;        // the next count is the first join's again
        hero.Matched = false;
        _h.Tick();
        Assert.Same(kept, hero.Witness[first]);
        Assert.Equal(2, hero.Witness.Keys.Count(id => id >= InstanceMatcher.JoinIdBase));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACrashAfterTwinsMovedSinceTheLastSaveNeverTradesTheirData(bool both)
    {
        var p = JoinWith((10, Sword), (11, Sword));
        var a = W.At(p, 10);
        var b = W.At(p, 11);
        _h.Tag(a, 1);
        if (both) _h.Tag(b, 2);
        _h.Tick();
        Autosave(p);                                        // the client's file from here on
        W.Swap(a, b);
        _h.Tick();
        W.Crash(p);
        _h.Tick();
        Autosave(W.Chest(ChestTemplate, A));                // the world saves on
        var back = Load();
        _h.Tick();
        Assert.True(CountAt(back, 10) is null or 1);
        Assert.True(CountAt(back, 11) is null || (both && CountAt(back, 11) == 2));
    }

    [Theory]
    [InlineData(false, Exit.PauseMenu)]
    [InlineData(true, Exit.PauseMenu)]
    [InlineData(false, Exit.Stepping)]
    [InlineData(true, Exit.Stepping)]
    public void TwinsSwappedWhileAnOlderSaveDisagreesAreSetAsideNeverTraded(bool both, Exit exit)
    {
        var p = JoinWith((10, Sword), (11, Sword));
        var a = W.At(p, 10);
        var b = W.At(p, 11);
        _h.Tag(a, 1);
        if (both) _h.Tag(b, 2);
        _h.Tick();
        Autosave(p);
        W.Swap(a, b);                                       // after the autosave, before the leave
        _h.Tick();
        var back = Relog(p, exit);
        Assert.Null(CountAt(back, 10));
        Assert.Null(CountAt(back, 11));
        Assert.Equal(both ? 2 : 1, _h.Parked().Count(x => x.State == ParkedState.SetAside));
    }

    [Theory]
    [InlineData(false, Exit.PauseMenu)]
    [InlineData(true, Exit.PauseMenu)]
    [InlineData(false, Exit.Stepping)]
    [InlineData(true, Exit.Stepping)]
    public void TwinsSwappedBeforeTheKeptSavesCarryTheirDataWithThem(bool both, Exit exit)
    {
        var p = JoinWith((10, Sword), (11, Sword));
        var a = W.At(p, 10);
        var b = W.At(p, 11);
        _h.Tag(a, 1);
        if (both) _h.Tag(b, 2);
        _h.Tick();
        Autosave(p);
        W.Swap(a, b);
        _h.Tick();
        for (var i = 0; i < 4; i++) Autosave(p);            // the join and the first autosave are no longer kept
        var back = Relog(p, exit);
        Assert.Equal(1, CountAt(back, 11));
        Assert.Equal(both ? 2 : null, CountAt(back, 10));
    }

    // ---- places traded between the load and the match ----

    [Theory]
    [InlineData("inside one link")]
    [InlineData("one item between two links")]
    [InlineData("two one-item links")]
    [InlineData("two whole links")]
    [InlineData("worn and backpack")]
    [InlineData("an item removed")]
    [InlineData("an item added")]
    public void NothingThatMovesBetweenTheLoadAndTheMatchGetsAnotherCopysData(string what)
    {
        // identical copies: one worn, two in the backpack, two links of three, two links of one
        int[] slots = [256, 10, 11, 312, 313, 314, 320, 321, 322, 328, 336];
        var p = JoinWith([.. slots.Select(s => (s, Sword))]);
        foreach (var slot in slots) _h.Tag(W.At(p, slot), slot);
        _h.Tick();
        Autosave(p);
        Leave(p, Exit.PauseMenu);
        var back = Load();
        var loaded = slots.ToDictionary(s => s, s => W.At(back, s));  // the item each saved value belongs to
        void Swap(int x, int y) => W.Swap(loaded[x], loaded[y], seen: false);
        ItemInstanceRef added = default;
        switch (what)
        {
            case "inside one link": Swap(312, 313); break;
            case "one item between two links": Swap(314, 320); break;
            case "two one-item links": Swap(328, 336); break;
            case "two whole links": Swap(312, 320); Swap(313, 321); Swap(314, 322); break;
            case "worn and backpack": Swap(256, 10); break;
            case "an item removed": W.Destroy(loaded[313], seen: false); break;
            case "an item added": added = W.Give(back, 315, Sword); break;
        }
        _h.Tick();
        foreach (var (slot, item) in loaded.Where(x => what != "an item removed" || x.Key != 313))
            Assert.True(_h.Count(item) is null || _h.Count(item) == slot, $"{what}: the item saved at {slot} has {_h.Count(item)}");
        if (what == "an item added") Assert.Null(_h.Count(added));
    }
}
