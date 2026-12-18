// SPDX-License-Identifier: MIT
// The store against the fake game: saves, loads, kill -9, a restored generation, an older generation, holders that are never
// found or not certain, a mod that is not loaded, the caps, a mod's unload and reload, destroyed items, players leaving and
// coming back, and the end of a session.
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class InstanceStoreTests : IDisposable
{
    private readonly InstanceHarness _h = new();
    private static readonly InstanceFields Sword = Rec.Of(Rec.Sword, level: 5);
    private static readonly InstanceFields Ring = Rec.Of(Rec.Ring, level: 2, perksAvailable: 2);

    public void Dispose() => _h.Dispose();

    // ---- the dev.20 case: two identical swords ----

    [Fact]
    public void TwoIdenticalSwordsKeepTheirOwnValuesThroughSwapsMovesSaveAndRestart()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        var b = w.Chest(ChestTemplate, B);
        var s1 = w.Give(a, 3, Sword);
        var s2 = w.Give(a, 5, Sword);
        _h.Tag(s1, 111);
        _h.Tag(s2, 222);
        w.Swap(s1, s2);                 // in the same chest
        w.Move(s1, b, 0);               // to another chest
        w.Move(s1, a, 7);               // and back, to another slot
        _h.Save(1);
        Assert.Equal(DataMatch.Exact, _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame())));
        var na = _h.World.HolderAt(ChestTemplate, A);
        Assert.Equal(222, _h.Count(_h.World.At(na, 3)));   // s2 was swapped into slot 3
        Assert.Equal(111, _h.Count(_h.World.At(na, 7)));   // s1 went to B and came back to slot 7
        Assert.Equal(2, _h.Of<InstanceDataRestoredEvent>().Count(e => e.Match == InstanceMatch.Exact));
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
    }

    [Fact]
    public void TwoIdenticalSwordsMovedToAnotherChestAndBackAcrossTwoRestarts()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        w.Chest(ChestTemplate, B);
        _h.Tag(w.Give(a, 3, Sword), 1);
        _h.Tag(w.Give(a, 5, Sword), 2);
        _h.Save(1);
        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()));
        w = _h.World;
        var na = w.HolderAt(ChestTemplate, A);
        var nb = w.HolderAt(ChestTemplate, B);
        var x = w.At(na, 3);
        var y = w.At(na, 5);
        w.Move(x, nb, 1);
        w.Move(y, nb, 2);
        _h.Save(2);
        _h.Restart(2, FakeInstanceWorld.Load(w.SaveGame()));
        w = _h.World;
        nb = w.HolderAt(ChestTemplate, B);
        na = w.HolderAt(ChestTemplate, A);
        Assert.Equal(1, _h.Count(w.At(nb, 1)));
        Assert.Equal(2, _h.Count(w.At(nb, 2)));
        w.Move(w.At(nb, 2), na, 0);
        w.Move(w.At(nb, 1), na, 4);
        _h.Save(3);
        _h.Restart(3, FakeInstanceWorld.Load(w.SaveGame()));
        na = _h.World.HolderAt(ChestTemplate, A);
        Assert.Equal(2, _h.Count(_h.World.At(na, 0)));
        Assert.Equal(1, _h.Count(_h.World.At(na, 4)));
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
    }

    [Fact]
    public void KillNineBeforeTheWorldWriteGivesTheOldGenerationAndItsOwnItems()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        var s1 = w.Give(a, 3, Sword);
        var s2 = w.Give(a, 5, Sword);
        _h.Tag(s1, 10);
        _h.Tag(s2, 20);
        _h.Save(1);
        var file = w.SaveGame();                 // the world file of revision 1
        w.Swap(s1, s2);
        _h.Get(s1).Count = 11;
        _h.StageOnly(2);                         // kill -9 after staging generation 2, before the world write
        Assert.Equal(DataMatch.Exact, _h.Restart(1, FakeInstanceWorld.Load(file)));
        var na = _h.World.HolderAt(ChestTemplate, A);
        Assert.Equal(10, _h.Count(_h.World.At(na, 3)));
        Assert.Equal(20, _h.Count(_h.World.At(na, 5)));
    }

    [Fact]
    public void KillNineAfterTheWorldWriteGivesTheStagedGenerationTrusted()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        var s1 = w.Give(a, 3, Sword);
        var s2 = w.Give(a, 5, Sword);
        _h.Tag(s1, 10);
        _h.Tag(s2, 20);
        _h.Save(1);
        w.Swap(s1, s2);
        _h.StageOnly(2);                         // the world file of revision 2 is written, Kiln never confirms it
        Assert.Equal(DataMatch.Staged, _h.Restart(2, FakeInstanceWorld.Load(w.SaveGame()), unix: 9999));
        var na = _h.World.HolderAt(ChestTemplate, A);
        Assert.Equal(20, _h.Count(_h.World.At(na, 3)));
        Assert.Equal(10, _h.Count(_h.World.At(na, 5)));
    }

    [Fact]
    public void ARestoredOlderGenerationBringsBackItsOwnValuesOnItsOwnItems()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        var s1 = w.Give(a, 3, Sword);
        var s2 = w.Give(a, 5, Sword);
        _h.Tag(s1, 1);
        _h.Tag(s2, 2);
        _h.Save(1);
        var backup = w.SaveGame();
        w.Swap(s1, s2);
        _h.Get(s1).Count = 100;
        _h.Save(2);
        Assert.Equal(DataMatch.Exact, _h.Restart(1, FakeInstanceWorld.Load(backup)));   // the backup of revision 1 is restored
        var na = _h.World.HolderAt(ChestTemplate, A);
        Assert.Equal(1, _h.Count(_h.World.At(na, 3)));
        Assert.Equal(2, _h.Count(_h.World.At(na, 5)));
    }

    [Fact]
    public void UnderAnOlderGenerationTwinsAreSetAsideAndStaySetAsideLater()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        var s1 = w.Give(a, 3, Sword);
        var s2 = w.Give(a, 5, Sword);
        _h.Tag(s1, 1);
        _h.Tag(s2, 2);
        _h.Save(1);
        w.Swap(s1, s2, seen: false);             // played without Kiln: the world file is newer than any generation
        w.Give(a, 9, Ring);
        Assert.Equal(DataMatch.Older, _h.Restart(4, FakeInstanceWorld.Load(w.SaveGame())));
        var na = _h.World.HolderAt(ChestTemplate, A);
        Assert.Null(_h.Count(_h.World.At(na, 3)));
        Assert.Null(_h.Count(_h.World.At(na, 5)));
        var lost = _h.Of<InstanceDataLostEvent>();
        Assert.Equal(2, lost.Count);
        Assert.All(lost, e => Assert.Equal(InstanceLossReason.Ambiguous, e.Reason));
        Assert.All(_h.Parked(), p => Assert.Equal(ParkedState.SetAside, p.State));
        Assert.Equal([1, 2], _h.Parked().Select(p => p.Value!.Count).Order());
        // saved as set aside; the next load, now with the world file's own generation, does not attach them either
        _h.Save(5);
        _h.Events.Clear();
        Assert.Equal(DataMatch.Exact, _h.Restart(5, FakeInstanceWorld.Load(_h.World.SaveGame())));
        na = _h.World.HolderAt(ChestTemplate, A);
        Assert.Null(_h.Count(_h.World.At(na, 3)));
        Assert.Null(_h.Count(_h.World.At(na, 5)));
        Assert.Empty(_h.Of<InstanceDataRestoredEvent>());
        Assert.Equal(2, _h.Parked().Count(p => p.State == ParkedState.SetAside));
    }

    [Fact]
    public void UnderAnOlderGenerationTheOneItemThatFitsGetsItsValueMoved()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        var ring = w.Give(a, 3, Ring);
        w.Give(a, 4, Sword);
        _h.Tag(ring, 7);
        _h.Save(1);
        w.Move(ring, a, 12, seen: false);
        Assert.Equal(DataMatch.Older, _h.Restart(3, FakeInstanceWorld.Load(w.SaveGame())));
        var na = _h.World.HolderAt(ChestTemplate, A);
        Assert.Equal(7, _h.Count(_h.World.At(na, 12)));
        Assert.Equal(InstanceMatch.Moved, Assert.Single(_h.Of<InstanceDataRestoredEvent>()).Match);
    }

    [Fact]
    public void AnItemMovedUnseenIsSavedWhereItIsNow()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        var ring = w.Give(a, 3, Ring);
        _h.Tag(ring, 7);
        w.Move(ring, a, 6, seen: false);         // the tracker missed it: the save reads it fresh
        _h.Save(1);
        var rec = _h.Bundle(1, "instances/sword-mod")!["holders"]![0]!["records"]![0]!;
        Assert.Equal(6, rec["slot"]!.GetValue<int>());
        Assert.Equal(1, rec["seen"]!.GetValue<int>());
    }

    // ---- holders ----

    [Fact]
    public void AHolderNeverFoundKeepsItsRecordsWaitingEverySessionUntilAnAdminDropsThem()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        _h.Tag(w.Give(a, 3, Ring), 5);
        _h.Save(1);
        var gone = new FakeInstanceWorld.Snapshot([], []);       // the chest is not in the world any more
        for (uint s = 1; s <= 5; s++)
        {
            _h.Events.Clear();
            _h.Restart(s, FakeInstanceWorld.Load(gone));
            _h.EndWindow();
            Assert.Equal(InstanceParkReason.HolderAway, Assert.Single(_h.Of<InstanceDataParkedEvent>()).Reason);
            Assert.Empty(_h.Of<InstanceDataLostEvent>());      // never dropped by Kiln: an admin decides
            var parked = Assert.Single(_h.Parked());
            Assert.Equal(ParkedState.Waiting, parked.State);
            Assert.Equal((int)s, parked.SessionsMissed);
            Assert.Equal(5, parked.Value!.Count);
            _h.Save(s + 1);
            Assert.Equal((int)s, _h.Bundle(s + 1, "instances/sword-mod")!["holders"]![0]!["missed"]!.GetValue<int>());
        }
        // still claimable: the chest's ring turns up somewhere else and an admin's claim puts the record on it
        var holder = _h.World.Chest(ChestTemplate, B);
        var ring = _h.World.Give(holder, 0, Ring);
        var waiting = Assert.Single(_h.Parked());
        Assert.True(TestMods.As(_h.Mod, () => InstanceData.Claim(waiting, ring)).Ok);
        Assert.Equal(5, _h.Count(ring));
        Assert.Empty(_h.Parked());
    }

    [Fact]
    public void ARecordWaitingSessionsForAGoneHolderCanStillBeDiscarded()
    {
        var w = _h.World;
        _h.Tag(w.Give(w.Chest(ChestTemplate, A), 3, Ring), 5);
        _h.Save(1);
        var gone = new FakeInstanceWorld.Snapshot([], []);
        for (uint s = 1; s <= 4; s++)
        {
            _h.Restart(s, FakeInstanceWorld.Load(gone));
            _h.EndWindow();
            _h.Save(s + 1);
        }
        var waiting = Assert.Single(_h.Parked());
        Assert.Equal(4, waiting.SessionsMissed);
        Assert.True(TestMods.As(_h.Mod, () => InstanceData.Discard(waiting)));
        Assert.Empty(_h.Parked());
        _h.Save(6);
        Assert.Null(_h.Bundle(6, "instances/sword-mod"));
    }

    [Fact]
    public void ACharactersRecordWhoseItemIsMissingKeepsWaitingEverySessionUntilClaimed()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        _h.Tag(w.Give(p, 12, Ring), 3);
        _h.Save(1);
        for (uint s = 1; s <= 5; s++)
        {
            _h.Events.Clear();
            var world = new FakeInstanceWorld(9000 + 100 * s);       // the character comes back without the ring
            _h.Restart(s, world);
            world.Join(Hero);
            _h.Tick();
            Assert.Equal(InstanceParkReason.NoCandidate, Assert.Single(_h.Of<InstanceDataParkedEvent>()).Reason);
            Assert.Empty(_h.Of<InstanceDataLostEvent>());           // never dropped for missed sessions
            var parked = Assert.Single(_h.Parked());
            Assert.Equal((ParkedState.Waiting, (int)s, 3), (parked.State, parked.SessionsMissed, parked.Value!.Count));
            _h.Save(s + 1);
            var saved = _h.Bundle(s + 1, $"character-instances/{Hero.Text}/sword-mod")!["holders"]![0]!["records"]![0]!;
            Assert.Equal((int)s, saved["missed"]!.GetValue<int>());
        }
        // the ring turns up: a claim puts the record on it
        var ring = _h.World.Give(_h.World.PlayerOf(Hero), 12, Ring);
        Assert.True(TestMods.As(_h.Mod, () => InstanceData.Claim(Assert.Single(_h.Parked()), ring)).Ok);
        Assert.Equal(3, _h.Count(ring));
        Assert.Empty(_h.Parked());
    }

    [Fact]
    public void AHolderFoundAgainStartsItsMissedSessionsOver()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        _h.Tag(w.Give(a, 3, Ring), 5);
        _h.Save(1);
        var away = new FakeInstanceWorld.Snapshot([], []);
        for (uint s = 1; s <= 2; s++)
        {
            _h.Restart(s, FakeInstanceWorld.Load(away));
            _h.EndWindow();
            _h.Save(s + 1);
        }
        Assert.Equal(2, _h.Parked()[0].SessionsMissed);
        // the chest is back, but the ring is not in it: the holder is found, the record waits for its item
        var back = new FakeInstanceWorld.Snapshot([(HolderIdentity.OfWorld(ChestTemplate, A, false, "Chest"), [(0, Rec.Of(Rec.Sword))])], []);
        _h.Restart(3, FakeInstanceWorld.Load(back));
        Assert.Equal(InstanceParkReason.NoCandidate, _h.Of<InstanceDataParkedEvent>().Last().Reason);
        _h.Save(4);
        Assert.Null(_h.Bundle(4, "instances/sword-mod")!["holders"]![0]!["missed"]);
        _h.Events.Clear();
        _h.Restart(4, FakeInstanceWorld.Load(away));
        _h.EndWindow();
        Assert.Empty(_h.Of<InstanceDataLostEvent>());           // not dropped: the holder missed one session since it was found
        Assert.Equal(1, Assert.Single(_h.Parked()).SessionsMissed);
    }

    [Fact]
    public void AHolderThatStreamsInLateIsMatchedWithinTheWindow()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        _h.Tag(w.Give(a, 3, Ring), 5);
        _h.Save(1);
        var loaded = FakeInstanceWorld.Load(w.SaveGame(), streamed: false);
        _h.Restart(1, loaded);
        Assert.Empty(_h.Of<InstanceDataRestoredEvent>());   // the inventory is not initialized yet
        var na = loaded.HolderAt(ChestTemplate, A);
        loaded.Holders[na.Value].Initialized = true;
        loaded.Step += 25;
        _h.Tick();
        Assert.Equal(5, _h.Count(loaded.At(na, 3)));
    }

    [Fact]
    public void TwoEntitiesOfTheTemplateInTheRadiusSetTheHoldersRecordsAside()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        _h.Tag(w.Give(a, 3, Ring), 5);
        _h.Save(1);
        var loaded = FakeInstanceWorld.Load(w.SaveGame(), streamed: false);   // not matched before the second one is there
        var twin = loaded.Chest(ChestTemplate, new WorldPosition(A.X + 0.03, A.Y, A.Z));
        loaded.Give(twin, 3, Ring);
        _h.Restart(1, loaded);
        Assert.Equal(InstanceLossReason.Ambiguous, Assert.Single(_h.Of<InstanceDataLostEvent>()).Reason);
        Assert.Equal(ParkedState.SetAside, Assert.Single(_h.Parked()).State);
        Assert.Null(_h.Count(loaded.At(twin, 3)));
    }

    [Fact]
    public void AHolderCrowdedAtTheSaveIsSetAsideEvenIfOnlyOneIsThereAtTheLoad()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        w.Chest(ChestTemplate, new WorldPosition(A.X + 0.03, A.Y, A.Z));
        _h.Tag(w.Give(a, 3, Ring), 5);
        _h.Save(1);
        Assert.True(_h.Bundle(1, "instances/sword-mod")!["holders"]![0]!["crowded"]!.GetValue<bool>());
        var snap = w.SaveGame();
        var only = new FakeInstanceWorld.Snapshot(snap.World.Where(x => x.Holder.Position == A).ToList(), []);
        _h.Restart(1, FakeInstanceWorld.Load(only));
        Assert.Equal(ParkedState.SetAside, Assert.Single(_h.Parked()).State);
    }

    [Fact]
    public void AModTouchingAnItemMatchesItsHolderAtOnce()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        _h.Tag(w.Give(a, 3, Ring), 5);
        _h.Save(1);
        var loaded = FakeInstanceWorld.Load(w.SaveGame());
        _h.Restart(1, loaded, tick: false);                // no tick yet: the mod reads first
        var na = loaded.HolderAt(ChestTemplate, A);
        Assert.Equal(5, _h.Get(loaded.At(na, 3)).Count);
    }

    // ---- a mod that is not loaded ----

    [Fact]
    public void AModNotLoadedKeepsItsDataOnTheItemThroughMovesAndRestartsUntilTheItemIsDestroyed()
    {
        var other = TestMods.Create("engraver");
        var engraving = _h.Declare<Note>("text", mod: other);
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        var b = w.Chest(ChestTemplate, B);
        var ring = w.Give(a, 3, Ring);
        TestMods.As(other, () => ring.Set(engraving, new Note { Text = "for Ada" }));
        TestMods.Retire(other);                                 // the engraver unloads; its value is kept as JSON
        _h.Save(1);
        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()));    // a session without the engraver
        w = _h.World;
        var nring = w.At(w.HolderAt(ChestTemplate, A), 3);
        Assert.NotNull(Store.Instances.LiveOf(nring));          // the record attached to the item anyway
        w.Move(nring, w.HolderAt(ChestTemplate, B), 6);
        _h.Save(2);
        Assert.Contains("for Ada", _h.Bundle(2, "instances/engraver")!.ToJsonString());
        _h.Restart(2, FakeInstanceWorld.Load(w.SaveGame()));
        var back = TestMods.Create("engraver");                 // the engraver is installed again
        var key = _h.Declare<Note>("text", mod: back);
        var moved = _h.World.At(_h.World.HolderAt(ChestTemplate, B), 6);
        Assert.Equal("for Ada", TestMods.As(back, () => moved.Get(key).Text));
        TestMods.Retire(back);
        _h.World.Destroy(moved);                                // dropped only with the item
        var lost = Assert.Single(_h.Of<InstanceDataLostEvent>());
        Assert.Equal((InstanceLossReason.Destroyed, "engraver"), (lost.Reason, lost.Mod));
        _h.Save(3);
        Assert.Null(_h.Bundle(3, "instances/engraver"));
    }

    // ---- caps ----

    [Fact]
    public void AHolderKeepsAtMost256RecordsPerModTheOldestWaitingGoFirst()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        for (var i = 0; i < 200; i++) _h.Tag(w.Give(a, i, Rec.Of(Rec.Ring, gem: (uint)i + 1)), i);
        _h.Save(1);
        Assert.Equal(200, _h.Bundle(1, "instances/sword-mod")!["holders"]![0]!["records"]!.AsArray().Count);
        // the chest comes back with 100 other items: the 200 records wait (no candidate), the 100 new items get data
        var other = new FakeInstanceWorld.Snapshot([(HolderIdentity.OfWorld(ChestTemplate, A, false, "Chest"),
            Enumerable.Range(0, 100).Select(i => (i, Rec.Of(Rec.Ring, gem: 1000u + (uint)i))).ToList())], []);
        _h.Restart(1, FakeInstanceWorld.Load(other));
        Assert.Equal(200, _h.Parked().Count);
        var na = _h.World.HolderAt(ChestTemplate, A);
        for (var i = 0; i < 100; i++) _h.Tag(_h.World.At(na, i), 1000 + i);
        _h.Save(2);
        Assert.Equal(256, _h.Bundle(2, "instances/sword-mod")!["holders"]![0]!["records"]!.AsArray().Count);
        Assert.Equal(44, _h.Of<InstanceDataLostEvent>().Count(e => e.Reason == InstanceLossReason.Capped));
        Assert.Equal(156, _h.Parked().Count);
        Assert.Equal(100, TestMods.As(_h.Mod, () => InstanceData.All(_h.Kills)).Count);
    }

    [Fact]
    public void AValueOver64KBIsRefusedAtSetAndAGrownObjectKeepsItsLastFormThatFit()
    {
        var w = _h.World;
        var ring = w.Give(w.Chest(ChestTemplate, A), 3, Ring);
        var huge = new Kills { Tag = new string('x', 70 * 1024) };
        Assert.Throws<ArgumentException>(() => TestMods.As(_h.Mod, () => ring.Set(_h.Kills, huge)));
        var k = _h.Get(ring);
        k.Tag = "small";
        _h.Save(1);
        k.Tag = new string('y', 70 * 1024);                    // the live object grows past the cap
        k.Count = 9;
        _h.Save(2);
        var saved = _h.Bundle(2, "instances/sword-mod")!["holders"]![0]!["records"]![0]!["keys"]!["kills"]!;
        Assert.Equal("small", saved["Tag"]!.GetValue<string>());
        Assert.Contains(Store.Instances.Listing(), l => l.Contains("too big") && l.Contains("kills"));
    }

    // ---- mod lifetime ----

    [Fact]
    public void AModsUnloadFreezesItsValuesAndAReloadReadsThemIntoTheNewTypes()
    {
        var w = _h.World;
        var ring = w.Give(w.Chest(ChestTemplate, A), 3, Ring);
        _h.Get(ring).Count = 41;
        _h.Get(ring).Count++;
        var oldKey = _h.Kills;
        TestMods.Retire(_h.Mod);
        Assert.All(Store.Instances.Live.SelectMany(l => l.Values.ByMod.Values.SelectMany(k => k.Values)), s => Assert.Null(s.Value));
        Assert.Throws<InvalidOperationException>(() => TestMods.As(_h.Mod, () => ring.Get(oldKey)));
        var again = TestMods.Create("sword-mod");
        var key = _h.Declare<Kills>("kills", mod: again);
        Assert.NotSame(oldKey, key);
        Assert.Equal(42, TestMods.As(again, () => ring.Get(key).Count));
    }

    // ---- destroyed items, players ----

    // review of G8p (owner 11-29: for every mod): an item that leaves the game together with its holder (the chest's area
    // unloads) is not destroyed: its record waits with the holder and comes back when the holder streams in again
    [Fact]
    public void AChestsItemsWaitWhileItsAreaIsUnloadedAndComeBackWithIt()
    {
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        var ring = w.Give(chest, 3, Ring);
        _h.Tag(ring, 3);
        _h.Save(1);
        var area = w.Unload(chest);
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
        Assert.Equal(InstanceParkReason.HolderAway, Assert.Single(_h.Of<InstanceDataParkedEvent>()).Reason);
        Assert.Equal(ParkedState.Waiting, Assert.Single(_h.Parked()).State);
        _h.Save(2);
        Assert.Equal("waiting", Assert.Single(_h.Bundle(2, "instances/sword-mod")!["holders"]![0]!["records"]!.AsArray())!["state"]!.GetValue<string>());

        var back = w.Reload(area);
        _h.Tick();  // the all-session holder search finds it again
        var now = w.At(back, 3);
        Assert.Equal(3, _h.Count(now));
        Assert.Equal(now, Assert.Single(_h.Of<InstanceDataRestoredEvent>()).Item);
        Assert.Empty(_h.Parked());
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
    }

    [Fact]
    public void AChestTakenDownWithItsItemsKeepsThemWaitingPastThreeSessions()
    {
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        _h.Tag(w.Give(chest, 3, Ring), 5);
        _h.Save(1);
        w.Unload(chest);  // never back
        Assert.Equal(InstanceParkReason.HolderAway, Assert.Single(_h.Of<InstanceDataParkedEvent>()).Reason);
        _h.Save(2);
        var gone = new FakeInstanceWorld.Snapshot([], []);
        for (uint s = 2; s <= 6; s++)
        {
            _h.Events.Clear();
            _h.Restart(s, FakeInstanceWorld.Load(gone));
            _h.EndWindow();
            var parked = Assert.Single(_h.Parked());
            Assert.Equal(ParkedState.Waiting, parked.State);
            Assert.Equal((int)s - 1, parked.SessionsMissed);
            Assert.Empty(_h.Of<InstanceDataLostEvent>());
            _h.Save(s + 1);
        }
        Assert.NotNull(_h.Bundle(7, "instances/sword-mod"));
    }

    [Fact]
    public void AnItemDestroyedInAChestLosesItsDataAtOnce()
    {
        var w = _h.World;
        var ring = w.Give(w.Chest(ChestTemplate, A), 3, Ring);
        _h.Tag(ring, 3);
        Assert.True(w.IsFollowed(ring));
        w.Destroy(ring);
        var lost = Assert.Single(_h.Of<InstanceDataLostEvent>());
        Assert.Equal(InstanceLossReason.Destroyed, lost.Reason);
        Assert.Equal(ring, lost.LastRef);
        Assert.Throws<ArgumentException>(() => _h.Get(ring));
        Assert.Null(_h.Count(ring));
        _h.Save(1);
        Assert.Null(_h.Bundle(1, "instances/sword-mod"));
    }

    [Fact]
    public void ARefWhoseIdNowBelongsToAnotherItemIsStale()
    {
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        var ring = w.Give(chest, 3, Ring);
        _h.Tag(ring, 3);
        w.Destroy(ring, seen: false);                           // not noticed yet
        var reused = w.Give(chest, 3, Ring, reuseId: ring.Entity.Id.Value);
        Assert.NotEqual(ring.Entity.Serial, reused.Entity.Serial);
        Assert.Null(_h.Count(reused));                          // the new item does not get the old one's data
        Assert.False(TestMods.As(_h.Mod, () => ring.Has(_h.Kills)));
        Assert.False(TestMods.As(_h.Mod, () => ring.Remove(_h.Kills)));
        Assert.Throws<ArgumentException>(() => _h.Get(ring));
    }

    [Fact]
    public void APlayerWhoLeavesTakesTheRecordAlongAndGetsItBackOnRejoining()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        var s1 = w.Give(p, 10, Sword);
        var s2 = w.Give(p, 11, Sword);
        _h.Tag(s1, 1);
        _h.Tag(s2, 2);
        _h.Save(1);                                             // the player's witness
        w.Move(s1, p, 14);                                      // seen: the record follows
        _h.Save(2);                                             // the leave save (a menu leave always has one)
        w.Leave(p);                                             // its file goes to the client; the entities go
        _h.Tick();
        var parked = _h.Of<InstanceDataParkedEvent>();
        Assert.Equal(2, parked.Count);
        Assert.All(parked, e => Assert.Equal((InstanceParkReason.PlayerLeft, Hero), (e.Reason, e.Character)));
        var back = w.Join(Hero);
        _h.Tick();
        Assert.Equal(1, _h.Count(w.At(back, 14)));
        Assert.Equal(2, _h.Count(w.At(back, 11)));
    }

    [Fact]
    public void APlayersItemsGoWithTheCharacterAcrossARestart()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        var s1 = w.Give(p, 10, Sword);
        _h.Tag(s1, 1);
        _h.Tag(w.Give(p, 11, Sword), 2);
        _h.Save(1);
        Assert.Contains($"character-instances/{Hero.Text}/sword-mod", _h.Scopes(1));
        Assert.DoesNotContain("instances/sword-mod", _h.Scopes(1));
        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()));
        Assert.Empty(_h.Of<InstanceDataRestoredEvent>());       // not in game yet: nothing is decided
        var back = _h.World.Join(Hero);
        _h.Tick();
        Assert.Equal(1, _h.Count(_h.World.At(back, 10)));
        Assert.Equal(2, _h.Count(_h.World.At(back, 11)));
    }

    [Fact]
    public void ACharacterThatComesBackChangedGetsOnlyCertainRecords()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        _h.Tag(w.Give(p, 10, Sword), 1);
        _h.Tag(w.Give(p, 11, Sword), 2);
        _h.Tag(w.Give(p, 12, Ring), 3);
        _h.Save(1);
        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()));
        var file = _h.World.CharacterFiles[Hero];                // played elsewhere: the swords swapped, the ring moved
        file[0] = (11, file[0].Fields);
        file[1] = (10, file[1].Fields);
        file[2] = (20, file[2].Fields);
        var back = _h.World.Join(Hero);
        _h.Tick();
        Assert.Null(_h.Count(_h.World.At(back, 10)));
        Assert.Null(_h.Count(_h.World.At(back, 11)));
        Assert.Equal(3, _h.Count(_h.World.At(back, 20)));
        Assert.Equal(2, _h.Parked().Count(x => x.State == ParkedState.SetAside));
    }

    [Fact]
    public void AnItemTrashedByAPlayerWhoStaysIsDestroyedAfterTheWindow()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        var ring = w.Give(p, 10, Ring);
        _h.Tag(ring, 3);
        w.Destroy(ring);
        _h.Tick();
        Assert.Empty(_h.Of<InstanceDataLostEvent>());           // not decided in that step
        w.Step += InstanceStore.LeaveWindowSteps;
        _h.Tick();
        Assert.Equal(InstanceLossReason.Destroyed, Assert.Single(_h.Of<InstanceDataLostEvent>()).Reason);
        Assert.Empty(_h.Of<InstanceDataParkedEvent>());
    }

    [Fact]
    public void AnItemTrashedJustBeforeThePlayerLeavesIsNotParked()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        var ring = w.Give(p, 10, Ring);
        var twin = w.Give(p, 11, Ring);
        _h.Tag(ring, 3);
        w.Destroy(ring);                                        // trashed: the inventory is still there
        w.Step += 5;
        w.Leave(p);                                             // and the player leaves within the window
        _h.Tick();
        Assert.Equal(InstanceLossReason.Destroyed, Assert.Single(_h.Of<InstanceDataLostEvent>()).Reason);
        Assert.Empty(_h.Of<InstanceDataParkedEvent>());
        var back = w.Join(Hero);
        _h.Tick();
        Assert.Null(_h.Count(w.At(back, 11)));                   // the twin never gets the trashed ring's data
        _ = twin;
    }

    [Fact]
    public void AnItemMovedFromAChestToAPlayerMovesItsRecordNothingIsCopied()
    {
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        var ring = w.Give(chest, 3, Ring);
        _h.Tag(ring, 9);
        _h.Save(1);
        Assert.NotNull(_h.Bundle(1, "instances/sword-mod"));
        var p = w.Join(Hero);
        w.Move(ring, p, 14);
        _h.Save(2);
        Assert.Null(_h.Bundle(2, "instances/sword-mod"));
        var rec = _h.Bundle(2, $"character-instances/{Hero.Text}/sword-mod")!["holders"]![0]!["records"]!.AsArray();
        Assert.Equal(14, Assert.Single(rec)!["slot"]!.GetValue<int>());
    }

    [Fact]
    public void SessionKeysAreNeverWritten()
    {
        var w = _h.World;
        var temp = _h.Declare<Note>("scratch", new InstanceKeyOptions { Persist = Persist.Session });
        var ring = w.Give(w.Chest(ChestTemplate, A), 3, Ring);
        TestMods.As(_h.Mod, () => ring.Get(temp).Text = "only now");
        w.Move(ring, w.Chest(ChestTemplate, B), 1);
        Assert.Equal("only now", TestMods.As(_h.Mod, () => ring.Get(temp).Text));
        _h.Save(1);
        Assert.Null(_h.Bundle(1, "instances/sword-mod"));
    }

    [Fact]
    public void WithoutItemReadsTheSavedRecordsRideIntoTheNextGenerationUnchanged()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        _h.Tag(w.Give(a, 3, Ring), 5);
        _h.Save(1);
        var off = FakeInstanceWorld.Load(w.SaveGame());
        off.Off = true;                                         // kiln.items has no item instances in this session
        _h.Restart(1, off);
        _h.EndWindow();
        _h.Save(2);
        var holder = _h.Bundle(2, "instances/sword-mod")!["holders"]![0]!;
        Assert.Null(holder["missed"]);                          // a session without reads is not a missed session
        Assert.Equal(5, holder["records"]![0]!["keys"]!["kills"]!["Count"]!.GetValue<int>());
        off.Off = false;
        _h.Restart(2, FakeInstanceWorld.Load(w.SaveGame()));
        Assert.Equal(5, _h.Count(_h.World.At(_h.World.HolderAt(ChestTemplate, A), 3)));
    }

    [Fact]
    public void TheBundleFormatIsWrittenDown()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A, name: "PropChest");
        w.Give(a, 2, Sword);
        _h.Tag(w.Give(a, 3, Rec.Of(Rec.Can, fuel: 3200, fuelMax: 6400)), 5);
        _h.Save(1);
        var doc = _h.Bundle(1, "instances/sword-mod")!;
        Assert.Equal(1, doc["format"]!.GetValue<int>());
        Assert.Equal("instances/sword-mod", doc["scope"]!.GetValue<string>());
        var holder = doc["holders"]![0]!;
        Assert.Equal("world", holder["holder"]!["kind"]!.GetValue<string>());
        Assert.Equal(ChestTemplate.ToString(), holder["holder"]!["template"]!.GetValue<string>());
        Assert.Equal("PropChest", holder["holder"]!["name"]!.GetValue<string>());
        Assert.Equal(2, holder["witness"]!["1"]!["items"]!.AsArray().Count);  // the holder's whole list, with the sword that has no data
        Assert.True(holder["witness"]!["1"]!["settled"]!.GetValue<bool>());     // read at the snapshot staging
        var rec = holder["records"]![0]!;
        Assert.Equal(12, rec["rec"]!.AsArray().Count);
        Assert.Equal("live", rec["state"]!.GetValue<string>());
        Assert.Equal(16, rec["id"]!.GetValue<string>().Length);
    }
}

[Collection("instance data")]
public sealed class InstanceHardeningTests : IDisposable
{
    private readonly InstanceHarness _h = new();
    private static readonly InstanceFields Sword = Rec.Of(Rec.Sword, level: 5);
    private static readonly InstanceFields Ring = Rec.Of(Rec.Ring, level: 2, perksAvailable: 2);

    public void Dispose() => _h.Dispose();

    /// <summary>A chest with twin swords 10 (slot 3) and 20 (slot 5) and a ring 7 (slot 6), saved as revision 1.</summary>
    private FakeInstanceWorld.Snapshot TwinsSaved()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        _h.Tag(w.Give(a, 3, Sword), 10);
        _h.Tag(w.Give(a, 5, Sword), 20);
        _h.Tag(w.Give(a, 6, Ring), 7);
        _h.Save(1);
        return w.SaveGame();
    }

    // ---- H1: world holders are looked for all session, with a budget ----

    [Fact]
    public void AChestThatStreamsInAfterTheWindowIsMatchedByTheTickBeforeAnyModTouchesIt()
    {
        var loaded = FakeInstanceWorld.Load(TwinsSaved(), streamed: false);
        _h.Restart(1, loaded);
        _h.EndWindow();                                          // not there in the window: one missed session
        Assert.Equal(1, _h.Parked()[0].SessionsMissed);
        var chest = loaded.HolderAt(ChestTemplate, A);
        loaded.Holders[chest.Value].Initialized = true;          // it streams in at minute 30
        loaded.Step += 25;
        _h.Tick();
        var s3 = loaded.At(chest, 3);
        var s5 = loaded.At(chest, 5);
        Assert.NotNull(Store.Instances.LiveOf(s3));              // matched by the tick, before anyone touched it
        loaded.Swap(s3, s5);                                     // the player swaps the twins: seen, the values follow
        Assert.Equal(10, _h.Count(loaded.At(chest, 5)));
        Assert.Equal(20, _h.Count(loaded.At(chest, 3)));
        _h.Save(2);
        Assert.Null(_h.Bundle(2, "instances/sword-mod")!["holders"]![0]!["missed"]);   // found later: the missed session is undone
    }

    [Fact]
    public void ATaggedSwordTakenOutLateKeepsItsValue()
    {
        var loaded = FakeInstanceWorld.Load(TwinsSaved(), streamed: false);
        _h.Restart(1, loaded);
        _h.EndWindow();
        var chest = loaded.HolderAt(ChestTemplate, A);
        loaded.Holders[chest.Value].Initialized = true;
        loaded.Step += 25;
        _h.Tick();
        var p = loaded.Join(Hero);
        loaded.Move(loaded.At(chest, 6), p, 12);                 // the player takes the ring out
        Assert.Equal(7, _h.Count(loaded.At(p, 12)));
        Assert.Empty(_h.Parked());
    }

    [Fact]
    public void TheSearchForHoldersHasABudgetPerTickAndGoesRoundRobin()
    {
        var w = _h.World;
        for (var i = 0; i < 40; i++) _h.Tag(w.Give(w.Chest(ChestTemplate, new WorldPosition(10 * i, 0, 0)), 0, Ring), i);
        _h.Save(1);
        var loaded = FakeInstanceWorld.Load(w.SaveGame());
        _h.Restart(1, loaded, tick: false);
        _h.Tick();
        Assert.Equal(1, loaded.FindCalls);                       // one capture of the template answers the 16 searches
        Assert.Equal(40 - InstanceStore.ResolvePerTick, Store.Instances.Holders.Count(h => !h.IsBound));
        _h.Tick();
        _h.Tick();
        Assert.Equal(0, Store.Instances.Holders.Count(h => !h.IsBound));
        Assert.Equal(3, loaded.FindCalls);
    }

    // ---- H2: rule 1 needs the items as the loader made them ----

    [Fact]
    public void TwinsSwappedBetweenTheLoadAndTheMatchAreSetAsideNotSwapped()
    {
        var loaded = FakeInstanceWorld.Load(TwinsSaved());
        _h.Restart(1, loaded, tick: false);
        var chest = loaded.HolderAt(ChestTemplate, A);
        loaded.Swap(loaded.At(chest, 3), loaded.At(chest, 5), seen: false);   // before the store matched the chest
        _h.Tick();
        Assert.Null(_h.Count(loaded.At(chest, 3)));
        Assert.Null(_h.Count(loaded.At(chest, 5)));
        Assert.Equal(7, _h.Count(loaded.At(chest, 6)));           // the single fit still attaches
        Assert.Equal(2, _h.Of<InstanceDataLostEvent>().Count(e => e.Reason == InstanceLossReason.Ambiguous));
    }

    [Fact]
    public void ATwinMadeAfterTheLoadInTheLastSlotGetsNothing()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        _h.Tag(w.Give(a, 3, Sword), 10);
        _h.Tag(w.Give(a, 5, Sword), 20);
        _h.Save(1);
        var loaded = FakeInstanceWorld.Load(w.SaveGame());
        _h.Restart(1, loaded, tick: false);
        var chest = loaded.HolderAt(ChestTemplate, A);
        loaded.Destroy(loaded.At(chest, 5), seen: false);         // the sword in slot 5 is crafted away
        var made = loaded.Give(chest, 5, Sword);                  // and a new twin is put there
        _h.Tick();
        Assert.Null(_h.Count(made));
        Assert.Null(_h.Count(loaded.At(chest, 3)));               // not certain which sword is gone
    }

    [Fact]
    public void ALoaderThatMakesItemsOutOfSlotOrderLeavesTwinsAside()
    {
        var loaded = FakeInstanceWorld.Load(TwinsSaved(), outOfSlotOrder: true);
        _h.Restart(1, loaded);
        var chest = loaded.HolderAt(ChestTemplate, A);
        Assert.Null(_h.Count(loaded.At(chest, 3)));
        Assert.Null(_h.Count(loaded.At(chest, 5)));
        Assert.Equal(7, _h.Count(loaded.At(chest, 6)));
    }

    // ---- H3: no witness, no attachment ----

    [Fact]
    public void APlayerWhoLeavesBeforeAnySaveHasNoWitnessAndTheRecordIsSetAside()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        _h.Tag(w.Give(p, 10, Ring), 3);
        w.Leave(p);                                               // no save while the player was in game
        _h.Tick();
        Assert.Equal(InstanceParkReason.PlayerLeft, Assert.Single(_h.Of<InstanceDataParkedEvent>()).Reason);
        var back = w.Join(Hero);
        _h.Tick();
        Assert.Null(_h.Count(w.At(back, 10)));
        var aside = Assert.Single(_h.Parked());
        Assert.Equal(ParkedState.SetAside, aside.State);
        Assert.Contains("without the holder's list", aside.Reason);
    }

    // ---- H4: only a settled observation vouches for the holder ----

    [Fact]
    public void ASwapInTheStepBeforeTheSnapshotIsNotTrustedWithoutTheSnapshotStaging()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        var s1 = w.Give(a, 3, Sword);
        var s2 = w.Give(a, 5, Sword);
        _h.Tag(s1, 10);
        _h.Tag(s2, 20);
        FakeInstanceWorld.Snapshot? file = null;
        // the first staging reads 10 in slot 3; in the next simulation step the player swaps them; the game saves that
        _h.SaveFirstStagingOnly(1, between: () =>
        {
            w.Swap(s1, s2, seen: false);                          // the tracker has not reported it before the snapshot
            file = w.SaveGame();
        });
        Assert.False(_h.Bundle(1, "instances/sword-mod")!["holders"]![0]!["witness"]!["1"]!["settled"]!.GetValue<bool>());
        Assert.Equal(DataMatch.Exact, _h.Restart(1, FakeInstanceWorld.Load(file!)));
        var chest = _h.World.HolderAt(ChestTemplate, A);
        Assert.Null(_h.Count(_h.World.At(chest, 3)));             // never 10 on the sword that was 20
        Assert.Null(_h.Count(_h.World.At(chest, 5)));
        Assert.Equal(2, _h.Parked().Count(x => x.State == ParkedState.SetAside));
    }

    [Fact]
    public void AShutdownSavesFirstStagingIsSettled()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        _h.Tag(w.Give(a, 3, Sword), 10);
        _h.Tag(w.Give(a, 5, Sword), 20);
        _h.SaveFirstStagingOnly(1, SaveReason.Shutdown);
        Assert.True(_h.Bundle(1, "instances/sword-mod")!["holders"]![0]!["witness"]!["1"]!["settled"]!.GetValue<bool>());
        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()));
        var chest = _h.World.HolderAt(ChestTemplate, A);
        Assert.Equal(10, _h.Count(_h.World.At(chest, 3)));
        Assert.Equal(20, _h.Count(_h.World.At(chest, 5)));
    }

    // ---- phase 2b: a world holder needs the generation and an equal list ----

    [Fact]
    public void AWorldFileEditedOfflineWithItsHeaderKeptDoesNotSwapTheValues()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        _h.Tag(w.Give(a, 3, Rec.Of(Rec.Sword, durability: 50)), 10);
        _h.Tag(w.Give(a, 5, Rec.Of(Rec.Sword, durability: 90)), 20);
        _h.Save(1);
        var file = w.SaveGame();
        var items = file.World[0].Items;                         // a save editor swaps the two swords, keeping the header
        file.World[0] = (file.World[0].Holder, [(3, items[1].Fields), (5, items[0].Fields)]);
        Assert.Equal(DataMatch.Exact, _h.Restart(1, FakeInstanceWorld.Load(file)));
        var chest = _h.World.HolderAt(ChestTemplate, A);
        Assert.Null(_h.Count(_h.World.At(chest, 3)));            // never 10 on the sword that was 20
        Assert.Null(_h.Count(_h.World.At(chest, 5)));
        Assert.Equal(2, _h.Parked().Count(x => x.State == ParkedState.SetAside));
    }

    [Fact]
    public void AnEarlierWitnessWithoutTheSettledFlagReadsAsUnsettled()
    {
        var doc = System.Text.Json.Nodes.JsonNode.Parse("{\"format\":1,\"scope\":\"instances/sword-mod\",\"holders\":[{\"holder\":{\"kind\":\"world\",\"template\":\"" + ChestTemplate + "\",\"pos\":[10,0,10],\"mobile\":false},\"witness\":{\"1\":[[3," + Rec.Sword.Value + ",1,5,100,100,0,0,0,0,0,0,0],[5," + Rec.Sword.Value + ",1,5,100,100,0,0,0,0,0,0,0]]},\"records\":[{\"id\":\"00000000000000a1\",\"slot\":3,\"rec\":[" + Rec.Sword.Value + ",1,5,100,100,0,0,0,0,0,0,0],\"seen\":1,\"state\":\"live\",\"keys\":{\"kills\":{\"Count\":10}}},{\"id\":\"00000000000000a2\",\"slot\":5,\"rec\":[" + Rec.Sword.Value + ",1,5,100,100,0,0,0,0,0,0,0],\"seen\":1,\"state\":\"live\",\"keys\":{\"kills\":{\"Count\":20}}}]}]}")!.AsObject();
        Store.Instances.Absorb("instances/sword-mod", doc);
        Assert.False(Store.Instances.Holders.Single().Witness[1].Settled);
    }

    // ---- 0.2.0-dev.33.11: tight static holder radius & legacy 0.5 m crowding recovery ----

    private static readonly Guid WallStandTemplate = Guid.Parse("0000c4e5-0000-0000-0000-000000000099");

    private void LoadRawWorldBundle(System.Text.Json.Nodes.JsonObject doc, FakeInstanceWorld world, uint loadedGen, DataMatch match = DataMatch.Exact, bool tick = true)
    {
        InstanceStore.ValidateHolders("instances/sword-mod", doc);
        _h.World = world;
        Store.Instances.Clear();
        Store.Instances.World = world;
        Store.Instances.Absorb("instances/sword-mod", doc);
        Store.Instances.OnLoaded(loadedGen, match, newerOnDisk: false);
        Store.Instances.StartMatching();
        if (tick) _h.Tick();
    }

    [Fact]
    public void TightlyPlacedStaticWeaponWallStandsAtZeroPointFourMetresResolveUniquely()
    {
        // Exact coordinate geometry from Bug 1B (stands 2 and 3 are 0.4 m apart on X).
        var p1 = new WorldPosition(4217.8, 891.2, 2451.5);
        var p2 = new WorldPosition(4218.2, 893.2, 2451.5);
        var p3 = new WorldPosition(4217.8, 893.2, 2451.5);
        var w = _h.World;
        var s1 = w.Chest(WallStandTemplate, p1, name: "Prop_Collection_WeaponStand_Wall_1Hander_01_melee");
        var s2 = w.Chest(WallStandTemplate, p2, name: "Prop_Collection_WeaponStand_Wall_1Hander_01_melee");
        var s3 = w.Chest(WallStandTemplate, p3, name: "Prop_Collection_WeaponStand_Wall_1Hander_01_melee");
        _h.Tag(w.Give(s1, 0, Sword), 11);
        _h.Tag(w.Give(s2, 0, Sword), 22);
        _h.Tag(w.Give(s3, 0, Sword), 33);
        _h.Save(1);

        var bundle = _h.Bundle(1, "instances/sword-mod")!;
        Assert.Equal(3, bundle["holders"]!.AsArray().Count);
        Assert.All(bundle["holders"]!.AsArray(), h => Assert.Null(h!["crowded"]));

        Assert.Equal(DataMatch.Exact, _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame())));
        var lw = _h.World;
        Assert.Equal(11, _h.Count(lw.At(lw.HolderAt(WallStandTemplate, p1), 0)));
        Assert.Equal(22, _h.Count(lw.At(lw.HolderAt(WallStandTemplate, p2), 0)));
        Assert.Equal(33, _h.Count(lw.At(lw.HolderAt(WallStandTemplate, p3), 0)));
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
        Assert.Empty(_h.Parked());
    }

    [Fact]
    public void OverlappingStaticHoldersWithinFiveCentimetresAreStillCrowdedAndSetAside()
    {
        var w = _h.World;
        var a = w.Chest(WallStandTemplate, A);
        w.Chest(WallStandTemplate, new WorldPosition(A.X + 0.03, A.Y, A.Z));
        _h.Tag(w.Give(a, 0, Sword), 11);
        _h.Save(1);

        var holder = _h.Bundle(1, "instances/sword-mod")!["holders"]![0]!;
        Assert.True(holder["crowded"]!.GetValue<bool>());
        Assert.Equal(HolderKey.StaticRadius, holder["crowdRadius"]!.GetValue<double>());

        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()));
        Assert.Equal(ParkedState.SetAside, Assert.Single(_h.Parked()).State);
        Assert.Equal(InstanceLossReason.Ambiguous, Assert.Single(_h.Of<InstanceDataLostEvent>()).Reason);
    }

    [Theory]
    [InlineData(null, false)]                                                                        // State alpha: saved in 33.10 with crowded:true, not restarted yet
    [InlineData("another entity of its template stood within 0.5 m of it at the save", true)]       // State beta: already set aside in 33.10
    [InlineData("another entity of its template stood within 0,5 m of it at the save", true)]       // State beta (comma decimal locale)
    [InlineData("2 entities of its template within 0.5 m: not certain which one it is", false)]     // State gamma: uncrowded at save, multi-entity within 0.5 m at load
    public void LegacyHalfMetreCrowdedStaticHolderRecoversOnUpgradeWhenTightRadiusIsUnique(string? legacyAside, bool legacyCrowded)
    {
        var p2 = new WorldPosition(4218.2, 893.2, 2451.5);
        var p3 = new WorldPosition(4217.8, 893.2, 2451.5);                                          // 0.4 m away
        var w = _h.World;
        var s2 = w.Chest(WallStandTemplate, p2);
        var s3 = w.Chest(WallStandTemplate, p3);
        _h.Tag(w.Give(s2, 0, Sword), 22);
        _h.Tag(w.Give(s3, 0, Ring), 33);
        _h.Save(1);
        var snap = w.SaveGame();

        // Rewrite the saved bundle as Kiln 33.10 would have persisted it (no crowdRadius, legacy 0.5 m crowding/aside).
        var doc = _h.Bundle(1, "instances/sword-mod")!;
        foreach (var hn in doc["holders"]!.AsArray())
        {
            var ho = hn!.AsObject();
            ho.Remove("crowdRadius");
            if (legacyAside is null || legacyCrowded) ho["crowded"] = true;
            else ho.Remove("crowded");
            if (legacyAside is not null)
            {
                ho["aside"] = legacyAside;
                foreach (var rn in ho["records"]!.AsArray())
                {
                    var ro = rn!.AsObject();
                    ro["state"] = "aside";
                    ro["why"] = "holder: " + legacyAside;
                }
            }
        }

        var loadedGen = legacyAside is null ? 1u : 2u;                                              // State beta/gamma saved in a later session
        _h.Events.Clear();
        LoadRawWorldBundle(doc, FakeInstanceWorld.Load(snap), loadedGen);

        var lw = _h.World;
        Assert.Equal(22, _h.Count(lw.At(lw.HolderAt(WallStandTemplate, p2), 0)));
        Assert.Equal(33, _h.Count(lw.At(lw.HolderAt(WallStandTemplate, p3), 0)));
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
        Assert.Empty(_h.Parked());

        // Next save clears legacy crowding/aside cleanly.
        _h.Save(loadedGen + 1);
        var saved = _h.Bundle(loadedGen + 1, "instances/sword-mod")!;
        Assert.All(saved["holders"]!.AsArray(), h =>
        {
            Assert.Null(h!["crowded"]);
            Assert.Null(h["aside"]);
        });
    }

    [Fact]
    public void LegacyHalfMetreCrowdedStaticHolderDoesNotOverwriteLiveData()
    {
        var p2 = new WorldPosition(4218.2, 893.2, 2451.5);
        var p3 = new WorldPosition(4217.8, 893.2, 2451.5);
        var w = _h.World;
        var s2 = w.Chest(WallStandTemplate, p2);
        w.Chest(WallStandTemplate, p3);
        _h.Tag(w.Give(s2, 0, Sword), 22);
        _h.Save(1);
        var snap = w.SaveGame();

        var doc = _h.Bundle(1, "instances/sword-mod")!;
        var ho = doc["holders"]![0]!.AsObject();
        ho.Remove("crowdRadius");
        ho["crowded"] = true;
        ho["aside"] = InstanceMatcher.LegacyStaticCrowdedReason;
        var ro = ho["records"]![0]!.AsObject();
        ro["state"] = "aside";
        ro["why"] = "holder: " + InstanceMatcher.LegacyStaticCrowdedReason;

        var loaded = FakeInstanceWorld.Load(snap);
        LoadRawWorldBundle(doc, loaded, loadedGen: 2, tick: false);
        // Before the legacy holder resolves, put live data of this session directly on the weapon.
        var liveWeapon = loaded.At(loaded.HolderAt(WallStandTemplate, p2), 0);
        // Bypass MatchHolderOf by tagging while the holder's inventory is not initialized yet, then initialize and tick.
        loaded.Holders[loaded.HolderAt(WallStandTemplate, p2).Value].Initialized = false;
        _h.Tag(liveWeapon, 99);
        loaded.Holders[loaded.HolderAt(WallStandTemplate, p2).Value].Initialized = true;
        _h.Events.Clear();
        _h.Tick();

        Assert.Equal(99, _h.Count(liveWeapon));                                                     // live data never overwritten
        Assert.Empty(_h.Of<InstanceDataLostEvent>());                                               // stays aside unannounced
        var parked = Assert.Single(_h.Parked());
        Assert.Equal(ParkedState.SetAside, parked.State);
        Assert.StartsWith(InstanceMatcher.RetriedStaticPrefix, parked.Reason);
    }

    [Fact]
    public void LegacyHalfMetreCrowdedStaticHolderRefusesTwinsOverlapsAndUnexplainedSingle()
    {
        var p2 = new WorldPosition(4218.2, 893.2, 2451.5);
        var p3 = new WorldPosition(4217.8, 893.2, 2451.5);

        // 1. State beta with twin items inside the holder: Rule 2 retry refuses to guess between twins.
        var w = _h.World;
        var stand = w.Chest(WallStandTemplate, p2);
        w.Chest(WallStandTemplate, p3);
        _h.Tag(w.Give(stand, 0, Sword), 10);
        _h.Tag(w.Give(stand, 1, Sword), 20);
        _h.Save(1);
        var twinsSnap = w.SaveGame();
        var twinsDoc = _h.Bundle(1, "instances/sword-mod")!;
        var tho = twinsDoc["holders"]![0]!.AsObject();
        tho.Remove("crowdRadius");
        tho["crowded"] = true;
        tho["aside"] = InstanceMatcher.LegacyStaticCrowdedReason;
        foreach (var rn in tho["records"]!.AsArray())
        {
            rn!.AsObject()["state"] = "aside";
            rn.AsObject()["why"] = "holder: " + InstanceMatcher.LegacyStaticCrowdedReason;
        }
        _h.Events.Clear();
        LoadRawWorldBundle(twinsDoc, FakeInstanceWorld.Load(twinsSnap), loadedGen: 2);
        var tw = _h.World;
        Assert.Null(_h.Count(tw.At(tw.HolderAt(WallStandTemplate, p2), 0)));
        Assert.Null(_h.Count(tw.At(tw.HolderAt(WallStandTemplate, p2), 1)));
        Assert.Equal(2, _h.Parked().Count(p => p.State == ParkedState.SetAside));
        Assert.All(_h.Parked(), p => Assert.StartsWith(InstanceMatcher.RetriedStaticPrefix, p.Reason));
        Assert.Empty(_h.Of<InstanceDataLostEvent>());

        // 2. Unexplained single entity in legacy crowded:true (the second entity at the exact spot may have been deleted).
        var onlyOne = new FakeInstanceWorld.Snapshot(twinsSnap.World.Where(x => x.Holder.Position == p2).Select(x => (x.Holder, x.Items.Take(1).ToList())).ToList(), []);
        var singleDoc = System.Text.Json.Nodes.JsonNode.Parse(twinsDoc.ToJsonString())!.AsObject();
        singleDoc["holders"]![0]!["records"]!.AsArray().RemoveAt(1);
        singleDoc["holders"]![0]!["witness"]!["1"]!["items"]!.AsArray().RemoveAt(1);
        LoadRawWorldBundle(singleDoc, FakeInstanceWorld.Load(onlyOne), loadedGen: 2);
        Assert.Null(_h.Count(_h.World.At(_h.World.HolderAt(WallStandTemplate, p2), 0)));
        Assert.StartsWith(InstanceMatcher.RetriedStaticPrefix, Assert.Single(_h.Parked()).Reason);

        // 3. Entity shifted 0.02 m from saved static position (e.g. A deleted, overlapping B at +0.02 m + C at +0.4 m): refused.
        var shifted = new FakeInstanceWorld.Snapshot([
            (HolderIdentity.OfWorld(WallStandTemplate, p2 with { X = p2.X + 0.02 }, false), [(0, Sword)]),
            (HolderIdentity.OfWorld(WallStandTemplate, p3, false), []),
        ], []);
        LoadRawWorldBundle(System.Text.Json.Nodes.JsonNode.Parse(singleDoc.ToJsonString())!.AsObject(), FakeInstanceWorld.Load(shifted), loadedGen: 2);
        Assert.Null(_h.Count(_h.World.At(_h.World.HolderAt(WallStandTemplate, p2 with { X = p2.X + 0.02 }), 0)));
        Assert.StartsWith(InstanceMatcher.RetriedStaticPrefix, Assert.Single(_h.Parked()).Reason);

        // 4. Genuinely overlapping legacy entities (0.03 m apart): still crowded under 0.05 m -> refused.
        var overlap = new FakeInstanceWorld.Snapshot([
            (HolderIdentity.OfWorld(WallStandTemplate, p2, false), [(0, Sword)]),
            (HolderIdentity.OfWorld(WallStandTemplate, p2 with { X = p2.X + 0.03 }, false), []),
        ], []);
        LoadRawWorldBundle(System.Text.Json.Nodes.JsonNode.Parse(singleDoc.ToJsonString())!.AsObject(), FakeInstanceWorld.Load(overlap), loadedGen: 2);
        Assert.Null(_h.Count(_h.World.At(_h.World.HolderAt(WallStandTemplate, p2), 0)));
        Assert.StartsWith(InstanceMatcher.RetriedStaticPrefix, Assert.Single(_h.Parked()).Reason);
    }

    [Fact]
    public void UnloadedLegacyHalfMetreCrowdedHolderKeepsItsRecoveryChanceAcrossAnIntermediateSave()
    {
        var p2 = new WorldPosition(4218.2, 893.2, 2451.5);
        var p3 = new WorldPosition(4217.8, 893.2, 2451.5);
        var w = _h.World;
        var s2 = w.Chest(WallStandTemplate, p2);
        w.Chest(WallStandTemplate, p3);
        _h.Tag(w.Give(s2, 0, Sword), 22);
        _h.Save(1);
        var snap = w.SaveGame();

        var doc = _h.Bundle(1, "instances/sword-mod")!;
        var ho = doc["holders"]![0]!.AsObject();
        ho.Remove("crowdRadius");
        ho["crowded"] = true;
        ho["aside"] = InstanceMatcher.LegacyStaticCrowdedReason;
        ho["records"]![0]!["state"] = "aside";
        ho["records"]![0]!["why"] = "holder: " + InstanceMatcher.LegacyStaticCrowdedReason;

        // Session 1 on 33.11: distant base never streams in, world saves gen 2.
        LoadRawWorldBundle(doc, new FakeInstanceWorld(6000), loadedGen: 1);
        _h.Save(2);
        Assert.Null(_h.Bundle(2, "instances/sword-mod")!["holders"]![0]!["crowdRadius"]);          // still marked legacy

        // Session 2 on 33.11: distant base is loaded -> recovers cleanly!
        _h.Restart(2, FakeInstanceWorld.Load(snap));
        Assert.Equal(22, _h.Count(_h.World.At(_h.World.HolderAt(WallStandTemplate, p2), 0)));
        Assert.Empty(_h.Parked());
    }

    [Fact]
    public void AlreadyAsidePlayerTwinRecordsAreNeverAutoRecovered()
    {
        // Question 1C.2: player twin records set aside in an earlier session (e.g. by Bug 1A) cannot safely be
        // auto-recovered because the twins could have been swapped while unfollowed during that session.
        var w = _h.World;
        var p = w.Join(Hero);
        var r1 = w.Give(p, 257, Ring);
        var r2 = w.Give(p, 258, Ring);
        _h.Tag(r1, 11);
        _h.Tag(r2, 22);
        _h.Tick();
        _h.Save(1);
        w.SendCharacter(p);
        w.Crash(p);
        _h.Tick();
        foreach (var r in Store.Instances.Holders.Single(x => x.Key.Kind == HolderKind.Player).Records)
        {
            r.Aside = true;
            r.Reason = $"2 items and 2 records {Ring.Stable} in a holder that changed since the save";
        }
        _h.Save(2);

        _h.Restart(2, FakeInstanceWorld.Load(w.SaveGame()));
        var back = _h.World.Join(Hero);
        _h.Events.Clear();
        _h.Tick();

        Assert.Null(_h.Count(_h.World.At(back, 257)));
        Assert.Null(_h.Count(_h.World.At(back, 258)));
        Assert.Equal(2, _h.Parked().Count(x => x.State == ParkedState.SetAside));
        Assert.Empty(_h.Of<InstanceDataRestoredEvent>());
    }

    [Fact]
    public void InvalidCrowdRadiusIsRejectedByValidationAndAbsorb()
    {
        var w = _h.World;
        var a = w.Chest(WallStandTemplate, A);
        w.Chest(WallStandTemplate, new WorldPosition(A.X + 0.03, A.Y, A.Z));
        _h.Tag(w.Give(a, 0, Sword), 11);
        _h.Save(1);
        var templateJson = _h.Bundle(1, "instances/sword-mod")!.ToJsonString();

        foreach (var bad in new[] { 0.0, -0.5, double.NaN, double.PositiveInfinity })
        {
            var doc = System.Text.Json.Nodes.JsonNode.Parse(templateJson)!.AsObject();
            doc["holders"]![0]!["crowdRadius"] = bad;
            Assert.Throws<InvalidDataException>(() => InstanceStore.ValidateHolders("instances/sword-mod", doc));

            Store.Instances.Clear();
            Store.Instances.Absorb("instances/sword-mod", doc);
            Assert.Empty(Store.Instances.Holders);
        }

        var badType = System.Text.Json.Nodes.JsonNode.Parse(templateJson)!.AsObject();
        badType["holders"]![0]!["crowdRadius"] = "0.05";
        Assert.Throws<InvalidOperationException>(() => InstanceStore.ValidateHolders("instances/sword-mod", badType));
    }

    [Fact]
    public void FailedLegacyStaticHolderCheckNeverRetriggersOnSubsequentSession()
    {
        var p2 = new WorldPosition(4218.2, 893.2, 2451.5);
        var p3 = new WorldPosition(4217.8, 893.2, 2451.5);
        var w = _h.World;
        var stand = w.Chest(WallStandTemplate, p2);
        _h.Tag(w.Give(stand, 0, Sword), 22);
        _h.Save(1);
        var onlyOneSnap = w.SaveGame();

        // State alpha (saved crowded:true in 33.10, no crowdRadius, no aside) where only 1 entity remains within 0.5 m.
        var doc = _h.Bundle(1, "instances/sword-mod")!;
        var ho = doc["holders"]![0]!.AsObject();
        ho.Remove("crowdRadius");
        ho["crowded"] = true;
        ho.Remove("aside");

        _h.Events.Clear();
        LoadRawWorldBundle(doc, FakeInstanceWorld.Load(onlyOneSnap), loadedGen: 1);
        Assert.Null(_h.Count(_h.World.At(_h.World.HolderAt(WallStandTemplate, p2), 0)));
        Assert.Equal(InstanceLossReason.Ambiguous, Assert.Single(_h.Of<InstanceDataLostEvent>()).Reason);
        var asideRec = Assert.Single(_h.Parked());
        Assert.Equal(ParkedState.SetAside, asideRec.State);
        Assert.False(InstanceMatcher.IsLegacyStaticRecordReason(asideRec.Reason));
        _h.Save(2);
        var saved2 = _h.Bundle(2, "instances/sword-mod")!;
        Assert.Equal(HolderKey.LegacyStaticRadius, saved2["holders"]![0]!["crowdRadius"]!.GetValue<double>());
        Assert.False(InstanceMatcher.IsLegacyStaticHolderReason(saved2["holders"]![0]!["aside"]!.GetValue<string>()));

        // Even if another prop is later placed 0.4 m away in a subsequent session, the failed holder is NOT retried!
        var withSecondProp = new FakeInstanceWorld.Snapshot([
            (HolderIdentity.OfWorld(WallStandTemplate, p2, false), [(0, Sword)]),
            (HolderIdentity.OfWorld(WallStandTemplate, p3, false), []),
        ], []);
        _h.Events.Clear();
        _h.Restart(2, FakeInstanceWorld.Load(withSecondProp));
        Assert.Null(_h.Count(_h.World.At(_h.World.HolderAt(WallStandTemplate, p2), 0)));
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
        Assert.Empty(_h.Of<InstanceDataRestoredEvent>());
        Assert.Equal(ParkedState.SetAside, Assert.Single(_h.Parked()).State);
    }

    [Fact]
    public void TwinRingsReattachAcrossRejoinsWhenUnrelatedCrossLinkDuplicatesAreIdentical()
    {
        // RuinousRaccoon's exact case end-to-end across multiple rejoins: twin rings in worn Link 1 (slots 266 & 267)
        // plus identical consumables/full-durability items across worn/hotbar (256, 257) and backpack (10, 11).
        var consumable = Rec.Of(Rec.Can, level: 1, durability: 0, durabilityMax: 0);
        var fullSword = Rec.Of(Rec.Sword, level: 10, durability: 200, durabilityMax: 200);
        var w = _h.World;
        w.PlayerLoaderWornFirst = true;
        var p = w.Join(Hero);
        w.Give(p, 256, consumable);
        w.Give(p, 257, fullSword);
        var r1 = w.Give(p, 266, Ring);
        var r2 = w.Give(p, 267, Ring);
        w.Give(p, 10, consumable);
        w.Give(p, 11, fullSword);
        _h.Tag(r1, 101);
        _h.Tag(r2, 202);
        _h.Tick();
        _h.Save(1);
        w.SendCharacter(p);
        w.Crash(p);
        _h.Tick();

        // Rejoin #1 (same server session) and Rejoin #2 (after restart, exercising JoinIdBase per-fingerprint settledness).
        var p2 = w.Join(Hero);
        _h.Events.Clear();
        _h.Tick();
        Assert.Equal(101, _h.Count(w.At(p2, 266)));
        Assert.Equal(202, _h.Count(w.At(p2, 267)));
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
        Assert.Empty(_h.Parked());

        _h.Save(2);
        w.SendCharacter(p2);
        var snap = w.SaveGame();
        var nextWorld = FakeInstanceWorld.Load(snap);
        nextWorld.PlayerLoaderWornFirst = true;
        _h.Restart(2, nextWorld);
        var p3 = nextWorld.Join(Hero);
        _h.Events.Clear();
        _h.Tick();
        Assert.Equal(101, _h.Count(nextWorld.At(p3, 266)));
        Assert.Equal(202, _h.Count(nextWorld.At(p3, 267)));
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
        Assert.Empty(_h.Parked());
    }

    [Fact]
    public void CrossLinkLookAlikesThemselvesStayProtectedWhileUnrelatedTwinsAttach()
    {
        // Two tagged identical swords split across worn (256) and backpack (10) alongside two tagged twin rings in
        // worn Link 1 (266, 267). Even if the two swords swap between load and match, neither gets the other's data
        // (both swords are set aside), while both twin rings still attach cleanly via Rule 1.
        var fullSword = Rec.Of(Rec.Sword, level: 10, durability: 200, durabilityMax: 200);
        var w = _h.World;
        w.PlayerLoaderWornFirst = true;
        var p = w.Join(Hero);
        var sWorn = w.Give(p, 256, fullSword);
        var r1 = w.Give(p, 266, Ring);
        var r2 = w.Give(p, 267, Ring);
        var sBag = w.Give(p, 10, fullSword);
        _h.Tag(sWorn, 11);
        _h.Tag(sBag, 22);
        _h.Tag(r1, 33);
        _h.Tag(r2, 44);
        _h.Tick();
        _h.Save(1);
        w.SendCharacter(p);
        w.Crash(p);
        _h.Tick();

        var back = w.Join(Hero);
        // Unobserved swap of the two 1-item link groups (link 0 slot 256 <-> backpack slot 10) before match!
        w.Swap(w.At(back, 256), w.At(back, 10), seen: false);
        _h.Events.Clear();
        _h.Tick();

        Assert.Equal(33, _h.Count(w.At(back, 266)));
        Assert.Equal(44, _h.Count(w.At(back, 267)));
        Assert.Null(_h.Count(w.At(back, 256)));
        Assert.Null(_h.Count(w.At(back, 10)));
        Assert.Equal(2, _h.Parked().Count(x => x.State == ParkedState.SetAside && x.Item == Rec.Sword));
    }

    [Fact]
    public void CrossLinkLookAlikesWithDifferingDurabilityPreventWitnessAliasingSwapAttack()
    {
        // Witness-aliasing counterexample end-to-end:
        // Save 1: (256: Sword dur 100, 10: Sword dur 50, 266: RingA=111, 267: RingB=222).
        // Save 2: player swaps both the swords and the rings -> (256: Sword dur 50, 10: Sword dur 100, 266: RingB=222, 267: RingA=111).
        // Client crashes without receiving Save 2 (keeps Save 1's file), rejoins, and swaps the two swords before match
        // so the live inventory matches Save 2! Whole-holder AsMadeByLinks MUST return false so neither ring swaps data.
        var fullSword = Rec.Of(Rec.Sword, level: 10, durability: 100, durabilityMax: 100);
        var wornSword = Rec.Of(Rec.Sword, level: 10, durability: 50, durabilityMax: 100);
        var w = _h.World;
        w.PlayerLoaderWornFirst = true;
        var p = w.Join(Hero);
        var sFull = w.Give(p, 256, fullSword);
        var rA = w.Give(p, 266, Ring);
        var rB = w.Give(p, 267, Ring);
        var sWorn = w.Give(p, 10, wornSword);
        _h.Tag(rA, 111);
        _h.Tag(rB, 222);
        _h.Tick();
        _h.Save(1);
        w.SendCharacter(p); // Client receives Save 1

        w.Swap(sFull, sWorn);
        w.Swap(rA, rB);
        _h.Save(2);         // Server saves Save 2, client crashes before receiving it!
        w.Crash(p);
        _h.Tick();

        var back = w.Join(Hero); // Loads Save 1: 256=full, 10=worn, 266=RingA, 267=RingB
        // Swap the two swords before match -> live inventory aliases Save 2 while rings are still in Save 1 positions!
        w.Swap(w.At(back, 256), w.At(back, 10), seen: false);
        _h.Events.Clear();
        _h.Tick();

        Assert.Null(_h.Count(w.At(back, 266)));
        Assert.Null(_h.Count(w.At(back, 267)));
        Assert.Equal(2, _h.Parked().Count(x => x.State == ParkedState.SetAside && x.Item == Rec.Ring));
    }

    [Theory]
    [InlineData(256, 10)]   // a lit torch in a worn link, the spare in the backpack: two of the character's links
    [InlineData(2, 10)]     // both in the backpack: one link
    public void TorchesWithDifferentFuelBesideTwinRingsDoNotStopTheRingsAttachingOnRejoin(int litSlot, int spareSlot)
    {
        // 0.2.0-dev.33.16 review: two torches of one kind with different fuel and no data turned rule 1 off for the whole
        // character when they sat in two of its links, so imprinted twin rings were set aside at every rejoin. No saved state
        // has the torches the other way round, so no unseen swap of them can make the inventory look like one it is not.
        var lit = Rec.Of(Rec.Can, level: 1, durability: 0, durabilityMax: 0, fuel: 60, fuelMax: 100);
        var spare = Rec.Of(Rec.Can, level: 1, durability: 0, durabilityMax: 0, fuel: 100, fuelMax: 100);
        var w = _h.World;
        w.PlayerLoaderWornFirst = true;
        var p = w.Join(Hero);
        // given in the loader's order (worn links first, then the backpack), so the first join's state is settled too
        var r1 = w.Give(p, 266, Ring);
        var r2 = w.Give(p, 267, Ring);
        foreach (var (slot, torch) in new[] { (litSlot, lit), (spareSlot, spare) }.OrderBy(x => x.Item1 < 256 ? 1 : 0).ThenBy(x => x.Item1))
            w.Give(p, slot, torch);
        _h.Tag(r1, 101);
        _h.Tag(r2, 202);
        _h.Tick();
        _h.Save(1);
        w.SendCharacter(p);
        w.Crash(p);
        _h.Tick();

        var back = w.Join(Hero);
        _h.Events.Clear();
        _h.Tick();

        Assert.Equal(101, _h.Count(w.At(back, 266)));
        Assert.Equal(202, _h.Count(w.At(back, 267)));
        Assert.Equal(2, _h.Of<InstanceDataRestoredEvent>().Count(e => e.Match == InstanceMatch.Exact));
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
        Assert.Empty(_h.Parked());
    }

    [Fact]
    public void TorchesSavedTheOtherWayRoundStillStopTwinRingsAttachingAfterAnUnseenSwap()
    {
        // The witness-aliasing case with a lit torch and a spare: Save 1 has the lit torch worn and the spare in the backpack,
        // Save 2 has them the other way round and the twin rings swapped. The client keeps Save 1's file, rejoins, and the
        // torches change places before the match: the inventory looks like Save 2 while the rings are where Save 1 had them.
        var lit = Rec.Of(Rec.Can, level: 1, durability: 0, durabilityMax: 0, fuel: 60, fuelMax: 100);
        var spare = Rec.Of(Rec.Can, level: 1, durability: 0, durabilityMax: 0, fuel: 100, fuelMax: 100);
        var w = _h.World;
        w.PlayerLoaderWornFirst = true;
        var p = w.Join(Hero);
        var worn = w.Give(p, 256, lit);
        var rA = w.Give(p, 266, Ring);
        var rB = w.Give(p, 267, Ring);
        var bag = w.Give(p, 10, spare);
        _h.Tag(rA, 111);
        _h.Tag(rB, 222);
        _h.Tick();
        _h.Save(1);
        w.SendCharacter(p);

        w.Swap(worn, bag);
        w.Swap(rA, rB);
        _h.Save(2);
        w.Crash(p);
        _h.Tick();

        var back = w.Join(Hero);
        w.Swap(w.At(back, 256), w.At(back, 10), seen: false);
        _h.Events.Clear();
        _h.Tick();

        Assert.Null(_h.Count(w.At(back, 266)));
        Assert.Null(_h.Count(w.At(back, 267)));
        Assert.Equal(2, _h.Parked().Count(x => x.State == ParkedState.SetAside && x.Item == Rec.Ring));
    }

    [Fact]
    public void TwinRingsPlayerStorageAndCrossLinkDuplicatesAllAttachOnRejoin()
    {
        // Combined end-to-end case: twin rings in worn Link 1 (266, 267) + Kiln player storage (link 96, slot 1024,
        // restored >350 entity ids later) + identical consumables across backpack (10) & worn Link 0 (256).
        var consumable = Rec.Of(Rec.Can, level: 1, durability: 0, durabilityMax: 0);
        var lantern = Rec.Of(Rec.Can, level: 7, fuel: 80, fuelMax: 100);
        var w = _h.World;
        w.PlayerLoaderWornFirst = true;
        var p = w.Join(Hero);
        w.Give(p, 256, consumable);
        var r1 = w.Give(p, 266, Ring);
        var r2 = w.Give(p, 267, Ring);
        w.Give(p, 10, consumable);
        var storageHolder = w.Chest(Guid.NewGuid(), default);
        var storedLantern = w.Give(storageHolder, 0, lantern);
        Store.Instances.World = new StorageInstanceWorld(w,
            place => place.Holder == storageHolder ? new(p, PlayerStorageStore.BandBase + place.FlatSlot) : place,
            player => player == p ? [p, storageHolder] : [player], _ => true);
        _h.Tag(r1, 101);
        _h.Tag(r2, 202);
        _h.Tag(storedLantern, 303);
        _h.Tick();
        _h.Save(1);
        w.SendCharacter(p);
        var snap = w.SaveGame();

        // Rejoin in a fresh world where the storage holder restores >400 entity ids after the player's vanilla items.
        var w2 = new FakeInstanceWorld(12550) { PlayerLoaderWornFirst = true };
        w2.CharacterFiles[Hero] = snap.Characters[Hero].ToList();
        _h.Restart(1, w2, tick: false);
        var p2 = w2.Join(Hero);
        for (var i = 0; i < 400; i++) w2.Bag(); // Advance entity counter past PlayerSpanSlack
        var storageHolder2 = w2.Chest(Guid.NewGuid(), default);
        var storedLantern2 = w2.Give(storageHolder2, 0, lantern);
        Store.Instances.World = new StorageInstanceWorld(w2,
            place => place.Holder == storageHolder2 ? new(p2, PlayerStorageStore.BandBase + place.FlatSlot) : place,
            player => player == p2 ? [p2, storageHolder2] : [player], _ => true);
        _h.Events.Clear();
        Store.Instances.StorageRestored(Hero, p2);
        _h.Tick();

        Assert.Equal(101, _h.Count(w2.At(p2, 266)));
        Assert.Equal(202, _h.Count(w2.At(p2, 267)));
        Assert.Equal(303, _h.Count(storedLantern2));
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
        Assert.Empty(_h.Parked());
    }

    [Fact]
    public void WitnessOrderValidationReloadAndLegacyCompat()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        _h.Tag(w.Give(p, 10, Sword), 7);
        _h.Tick();
        _h.Save(1);
        var scope = $"character-instances/{Hero.Text}/sword-mod";
        var templateJson = _h.Bundle(1, scope)!.ToJsonString();

        // 1. Corrupt/negative/overflow/type-mismatch witness "order" values are rejected by both ValidateHolders and Absorb
        //    without leaving a partial HolderEntry behind.
        string[] badOrders = ["-1", "18446744073709551615", "9223372036854775808", "18446744073709551616", "1.5", "\"42\""];
        foreach (var bad in badOrders)
        {
            var doc = System.Text.Json.Nodes.JsonNode.Parse(templateJson)!.AsObject();
            doc["holders"]![0]!["witness"]!["1"]!["order"] = System.Text.Json.Nodes.JsonNode.Parse(bad);
            Assert.ThrowsAny<Exception>(() => InstanceStore.ValidateHolders(scope, doc));

            Store.Instances.Clear();
            Store.Instances.Absorb(scope, doc);
            Assert.Empty(Store.Instances.Holders);
        }

        // 2. Legacy pre-33.11 save files without "order" load cleanly with Order == 0.
        var legacyDoc = System.Text.Json.Nodes.JsonNode.Parse(templateJson)!.AsObject();
        foreach (var (_, wit) in legacyDoc["holders"]![0]!["witness"]!.AsObject())
            wit!.AsObject().Remove("order");
        InstanceStore.ValidateHolders(scope, legacyDoc);
        Store.Instances.Clear();
        Store.Instances.Absorb(scope, legacyDoc);
        var legacyEntry = Assert.Single(Store.Instances.Holders);
        Assert.Equal(0UL, legacyEntry.WitnessOrder);
        Assert.All(legacyEntry.Witness.Values, wit => Assert.Equal(0UL, wit.Order));

        // 3. Reloading persisted Order initializes WitnessOrder >= max(Order) and advances Joins past any JoinIdBase witness
        //    even when "joins" is omitted, so new witnesses after restart never reuse smaller Order or colliding join ids.
        var persistedDoc = System.Text.Json.Nodes.JsonNode.Parse(templateJson)!.AsObject();
        var holderObj = persistedDoc["holders"]![0]!.AsObject();
        holderObj.Remove("joins");
        var witObj = holderObj["witness"]!.AsObject();
        witObj["1"]!["order"] = 42UL;
        var join5Key = (InstanceStore.JoinIdBase | 5u).ToString(System.Globalization.CultureInfo.InvariantCulture);
        witObj[join5Key] = System.Text.Json.Nodes.JsonNode.Parse(witObj["1"]!.ToJsonString());
        witObj[join5Key]!["order"] = 40UL;
        InstanceStore.ValidateHolders(scope, persistedDoc);

        Store.Instances.Clear();
        Store.Instances.Absorb(scope, persistedDoc);
        var reloaded = Assert.Single(Store.Instances.Holders);
        Assert.Equal(42UL, reloaded.WitnessOrder);
        Assert.Equal(5u, reloaded.Joins);
        _h.Tick();
        Assert.Equal(43UL, reloaded.WitnessOrder);
        Assert.Equal(6u, reloaded.Joins);
        Assert.Equal(43UL, reloaded.Witness[InstanceStore.JoinIdBase | 6u].Order);
    }

    [Fact]
    public void LampsWithDifferentFuelInTheBackpackAndPlayerStorageDoNotStopTwinRingsAttaching()
    {
        // RuinousRaccoon's 33.15 report (0.2.0-dev.33.16): two lamps of one kind with different fuel and no data, one in the
        // backpack and one in Kiln player storage, turned rule 1 off for the whole character, so imprinted twin rings were
        // set aside at every join. Character items and storage items cannot change places unseen (every storage id is above
        // every character id), so the lamps' fuel says nothing about the rings.
        var lowLamp = Rec.Of(Rec.Can, level: 1, fuel: 20, fuelMax: 100);
        var highLamp = Rec.Of(Rec.Can, level: 1, fuel: 80, fuelMax: 100);
        var w = _h.World;
        w.PlayerLoaderWornFirst = true;
        var p = w.Join(Hero);
        w.Give(p, 2, lowLamp);
        var r1 = w.Give(p, 266, Ring);
        var r2 = w.Give(p, 267, Ring);
        var storageHolder = w.Chest(Guid.NewGuid(), default);
        w.Give(storageHolder, 0, highLamp);
        Store.Instances.World = new StorageInstanceWorld(w,
            place => place.Holder == storageHolder ? new(p, PlayerStorageStore.BandBase + place.FlatSlot) : place,
            player => player == p ? [p, storageHolder] : [player], _ => true);
        _h.Tag(r1, 101);
        _h.Tag(r2, 202);
        _h.Tick();
        _h.Save(1);
        w.SendCharacter(p);
        var snap = w.SaveGame();

        var w2 = new FakeInstanceWorld(12550) { PlayerLoaderWornFirst = true };
        w2.CharacterFiles[Hero] = snap.Characters[Hero].ToList();
        _h.Restart(1, w2, tick: false);
        var p2 = w2.Join(Hero);
        var storageHolder2 = w2.Chest(Guid.NewGuid(), default);
        w2.Give(storageHolder2, 0, highLamp);
        Store.Instances.World = new StorageInstanceWorld(w2,
            place => place.Holder == storageHolder2 ? new(p2, PlayerStorageStore.BandBase + place.FlatSlot) : place,
            player => player == p2 ? [p2, storageHolder2] : [player], _ => true);
        _h.Events.Clear();
        Store.Instances.StorageRestored(Hero, p2);
        _h.Tick();

        Assert.Equal(101, _h.Count(w2.At(p2, 266)));
        Assert.Equal(202, _h.Count(w2.At(p2, 267)));
        Assert.Equal(2, _h.Of<InstanceDataRestoredEvent>().Count(e => e.Match == InstanceMatch.Exact));
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
        Assert.Empty(_h.Parked());
    }

    // ---- B1 (0.2.0-dev.33.16): a stand set aside in an earlier session never traps items put on it later ----

    private const string StandsAside = "2 entities of its template within 0.05 m: not certain which one it is";
    private static readonly WorldPosition StandAt = new(4218.2, 893.2, 2451.5);

    /// <summary>A wall stand whose saved entry was set aside in an earlier session (its ring record with it), loaded into a
    /// world where the stand stands alone with the ring, without data, in slot 0.</summary>
    private (FakeInstanceWorld World, EntityId Stand) StandSetAsideEarlier()
    {
        var w = _h.World;
        _h.Tag(w.Give(w.Chest(WallStandTemplate, StandAt), 0, Ring), 33);
        _h.Save(1);
        var doc = _h.Bundle(1, "instances/sword-mod")!;
        var ho = doc["holders"]![0]!.AsObject();
        ho["aside"] = StandsAside;
        var ro = ho["records"]![0]!.AsObject();
        ro["state"] = "aside";
        ro["why"] = "holder: " + StandsAside;
        var loaded = FakeInstanceWorld.Load(w.SaveGame());
        LoadRawWorldBundle(doc, loaded, loadedGen: 2);
        var entry = Assert.Single(Store.Instances.Holders);
        Assert.Equal(StandsAside, entry.Aside);
        Assert.False(entry.IsBound);
        return (loaded, loaded.HolderAt(WallStandTemplate, StandAt));
    }

    [Fact]
    public void AnItemPutOnAStandSetAsideEarlierAttachesAfterASaveAndReloadWhileTheOldRecordStaysAside()
    {
        var (w, stand) = StandSetAsideEarlier();
        _h.Tag(w.Give(stand, 1, Sword), 44);
        _h.Save(3);
        var saved = Assert.Single(_h.Bundle(3, "instances/sword-mod")!["holders"]!.AsArray())!;  // one entry of the spot
        Assert.Null(saved["aside"]);
        Assert.Equal(2, saved["records"]!.AsArray().Count);

        var back = FakeInstanceWorld.Load(w.SaveGame());
        _h.Events.Clear();
        _h.Restart(3, back);
        var standBack = back.HolderAt(WallStandTemplate, StandAt);
        Assert.Equal(44, _h.Count(back.At(standBack, 1)));
        Assert.Null(_h.Count(back.At(standBack, 0)));
        var aside = Assert.Single(_h.Parked());
        Assert.Equal((ParkedState.SetAside, 33), (aside.State, aside.Value!.Count));
        Assert.Null(Assert.Single(Store.Instances.Holders).Aside);
    }

    [Fact]
    public void ASaveWithASecondEntryBesideASetAsideOneNoLongerTrapsTheNewerItemOnLoad()
    {
        // Written by Kiln before 0.2.0-dev.33.16: the stand's entry set aside in an earlier session, and a second entry of
        // the same spot (bound to the stand) with the item put on it later. The load merges them: only the old record
        // stays aside.
        var w = _h.World;
        var stand = w.Chest(WallStandTemplate, StandAt);
        _h.Tag(w.Give(stand, 0, Ring), 33);
        _h.Tag(w.Give(stand, 1, Sword), 44);
        _h.Save(1);
        var doc = _h.Bundle(1, "instances/sword-mod")!;
        var holders = doc["holders"]!.AsArray();
        var clean = holders[0]!.AsObject();
        var old = (JsonObject)clean.DeepClone();
        old["aside"] = StandsAside;
        var oldRecords = old["records"]!.AsArray();
        foreach (var rn in oldRecords.Where(r => r!["slot"]!.GetValue<int>() != 0).ToList()) oldRecords.Remove(rn);
        var ring = Assert.Single(oldRecords)!.AsObject();
        ring["state"] = "aside";
        ring["why"] = "holder: " + StandsAside;
        var cleanRecords = clean["records"]!.AsArray();
        foreach (var rn in cleanRecords.Where(r => r!["slot"]!.GetValue<int>() == 0).ToList()) cleanRecords.Remove(rn);
        holders.Insert(0, old);                                                     // the old entry first, as in the store's list

        var loaded = FakeInstanceWorld.Load(w.SaveGame());
        LoadRawWorldBundle(doc, loaded, loadedGen: 2);
        var standBack = loaded.HolderAt(WallStandTemplate, StandAt);
        Assert.Equal(44, _h.Count(loaded.At(standBack, 1)));
        Assert.Null(_h.Count(loaded.At(standBack, 0)));
        var aside = Assert.Single(_h.Parked());
        Assert.Equal((ParkedState.SetAside, 33), (aside.State, aside.Value!.Count));
        Assert.Null(Assert.Single(Store.Instances.Holders).Aside);
    }

    [Fact]
    public void AnItemThatLeavesWithAStandSetAsideEarlierWaitsForItInsteadOfBeingTrappedAside()
    {
        var (w, stand) = StandSetAsideEarlier();
        _h.Tag(w.Give(stand, 1, Sword), 44);
        _h.Events.Clear();
        var (identity, items) = w.Unload(stand);                                   // its area unloads before a save read it
        Assert.Equal(InstanceParkReason.HolderAway, Assert.Single(_h.Of<InstanceDataParkedEvent>()).Reason);
        Assert.Null(Assert.Single(Store.Instances.Holders).Aside);                 // looked for again
        var parked = _h.Parked();
        Assert.Equal(ParkedState.Waiting, parked.Single(x => x.Value!.Count == 44).State);
        Assert.Equal(ParkedState.SetAside, parked.Single(x => x.Value!.Count == 33).State);
        _h.Save(3);

        // B7: no save read the stand's list with the sword on it, so whether a look-alike stood beside it is not known;
        // the record is set aside when the stand is back, for /instances claim
        _h.Restart(3, FakeInstanceWorld.Load(new FakeInstanceWorld.Snapshot([(identity, items)], [])));
        var sword = _h.Parked().Single(x => x.Value!.Count == 44);
        Assert.Equal((ParkedState.SetAside, InstanceMatcher.NoListReason), (sword.State, sword.Reason));
    }

    [Theory]
    [InlineData(0.0)]    // two stands at one spot (one holder key)
    [InlineData(0.03)]   // overlapping, inside the 0.05 m static radius
    public void AStandSetAsideEarlierThatTakesANewItemBesideAnotherStandStaysCrowdedAndNeverAttachesIt(double offset)
    {
        // B1 lets an entity at a set-aside stand's spot take its entry over, but its crowding is this save's own check: with
        // a second stand inside the radius the new record is set aside at the next load like the old one, never swapped.
        var (w, stand) = StandSetAsideEarlier();
        w.Chest(WallStandTemplate, new WorldPosition(StandAt.X + offset, StandAt.Y, StandAt.Z));
        _h.Tag(w.Give(stand, 1, Sword), 44);
        _h.Save(3);
        var saved = Assert.Single(_h.Bundle(3, "instances/sword-mod")!["holders"]!.AsArray())!;
        Assert.True(saved["crowded"]!.GetValue<bool>());

        _h.Events.Clear();
        _h.Restart(3, FakeInstanceWorld.Load(w.SaveGame()));
        Assert.Empty(_h.Of<InstanceDataRestoredEvent>());
        var parked = _h.Parked();
        Assert.Equal(2, parked.Count);
        Assert.All(parked, x => Assert.Equal(ParkedState.SetAside, x.State));
        Assert.Contains(parked, x => x.Value!.Count == 44);
        Assert.Contains(parked, x => x.Value!.Count == 33);
    }

    [Fact]
    public void PreInitBlindSaveIsDroppedOnJoinButUnreadableInitializedSaveBeforeFirstTickIsKept()
    {
        // 1. Pre-init (!Initialized) blind save before the inventory exists is safely dropped when TryBindPlayer runs.
        var w = _h.World;
        var p1 = w.Join(Hero);
        w.Give(p1, 10, Sword);
        w.Holders[p1.Value].Initialized = false;
        _h.Save(1);
        var entry = Assert.Single(Store.Instances.Holders, x => x.Key.Character == Hero);
        Assert.Contains(entry.States, st => st.Id == 1 && st.SlotOf is null && st.PreInit);
        w.Holders[p1.Value].Initialized = true;
        _h.Tick();
        Assert.DoesNotContain(entry.States, st => st.Id == 1);

        // 2. Real unreadable (KilnUnavailableException) save while inventory IS initialized before first Tick() must
        //    NOT be dropped by TryBindPlayer, so twins swapped during that blind save are set aside instead of swapped.
        w.SendCharacter(p1);
        w.Leave(p1);
        _h.Tick();

        var p2 = w.Join(Hero);
        var s1 = w.At(p2, 10);
        var s2 = w.Give(p2, 11, Sword);
        _h.Tag(s1, 11);
        _h.Tag(s2, 22);
        w.Swap(s1, s2);
        w.Unreadable.Add(p2.Value);
        _h.Save(2);
        w.SendCharacter(p2); // Client holds Save 2's swapped twins
        w.Unreadable.Clear();
        w.Swap(s1, s2);      // Swapped back before first Tick()

        _h.Tick();           // First TryBindPlayer of Visit 2 must KEEP Save 2 (PreInit == false)!
        Assert.Contains(entry.States, st => st.Id == 2 && st.SlotOf is null && !st.PreInit);

        w.Crash(p2);
        _h.Tick();
        var p3 = w.Join(Hero);
        _h.Tick();
        Assert.Null(_h.Count(w.At(p3, 10)));
        Assert.Null(_h.Count(w.At(p3, 11)));
        Assert.Equal(2, _h.Parked().Count(x => x.State == ParkedState.SetAside));
    }
}

[Collection("instance data")]
public sealed class EndSessionTests
{
    [Fact]
    public void AfterEndSessionNothingOfTheFirstWorldIsReadOrWritten()
    {
        using var h = new InstanceHarness("world-one");
        var w = h.World;
        var ring = w.Give(w.Chest(ChestTemplate, A), 3, Rec.Of(Rec.Ring));
        h.Tag(ring, 1);
        var bundle = Store.GetBundleRaw("world/sword-mod", "sword-mod");
        bundle.Keys["state"] = new WorldStore.Slot { Json = "\"of world one\"" };
        h.Save(1);
        var firstFiles = Directory.EnumerateFiles(h.Root, "*", SearchOption.AllDirectories).Order().ToList();

        SavesRuntime.EndSession();
        Assert.Null(Store.WorldId);
        Assert.Null(Store.Root);
        Assert.Equal(0, Store.Instances.LiveCount);
        Assert.Equal(0, Store.Instances.HolderCount);
        Assert.Null(Store.FindBundle("world/sword-mod"));
        Assert.False((bool)typeof(WorldStore).GetField("_closed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(Store)!);
        Assert.Throws<InvalidOperationException>(() => h.Get(ring));   // the first session's key went with it

        var second = Path.Combine(AppContext.BaseDirectory, "instance-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(second, "manifests"));
        Directory.CreateDirectory(Path.Combine(second, "blobs"));
        try
        {
            InstanceHarness.OpenFolder(second, "world-two");
            typeof(WorldStore).GetMethod("Load", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(Store, [1u, 1001u]);
            Assert.Equal(DataMatch.None, Store.Match);
            Assert.Null(Store.FindBundle("world/sword-mod"));
            Assert.Equal(0, Store.Instances.HolderCount);
            var mod = TestMods.Create("sword-mod");
            var key = TestMods.As(mod, () => InstanceData.Key<Kills>("kills"));
            var w2 = new FakeInstanceWorld();
            Store.Instances.World = w2;
            var other = w2.Give(w2.Chest(ChestTemplate, A), 3, Rec.Of(Rec.Ring));
            TestMods.As(mod, () => other.Get(key).Count = 2);
            Store.Stage(1, SaveReason.Request, late: false);
            Store.Commit(1, 1001, SaveReason.Request);
            InstanceHarness.Written();  // the confirmation is written off the tick thread
            Assert.Equal(firstFiles, Directory.EnumerateFiles(h.Root, "*", SearchOption.AllDirectories).Order().ToList());  // world one untouched
            var manifest = JsonNode.Parse(File.ReadAllText(Directory.EnumerateFiles(Path.Combine(second, "manifests")).Single()))!;
            Assert.Equal("world-two", manifest["world"]!.GetValue<string>());
            Assert.Equal(["instances/sword-mod"], ((JsonObject)manifest["bundles"]!).Select(kv => kv.Key));
        }
        finally
        {
            Directory.Delete(second, recursive: true);
        }
    }
}
