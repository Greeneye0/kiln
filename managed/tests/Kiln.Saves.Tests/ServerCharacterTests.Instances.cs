// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

public sealed partial class ServerCharacterTests
{
    // Real generations, fake game. The same item fields deliberately appear in different saves.
    private static readonly InstanceFields Twin = Rec.Of(Rec.Sword, level: 7, perksAvailable: 5, perksUnlocked: 3);

    [Fact]
    public void LocalCharacterServerCharacterAndAccountBundlesSurviveSwitchingWithoutBleedingIntoEachOther()
    {
        State.SetValue(null, new ServerCharactersStatus(false, false, null));
        var w = _world.World;
        var player = w.Join(Hero);
        _world.Tag(w.Give(player, 4, Twin), 10);
        _world.Tick();
        _world.Save(1);
        var snapshot = w.SaveGame();
        var revision = 1u;

        foreach (var (mode, expected, write) in new (string?, int?, int?)[]
        {
            ("character", null, 20), ("account", null, 30), (null, 10, null),
            ("character", 20, null), ("account", 30, null), (null, 10, null),
        })
        {
            State.SetValue(null, new ServerCharactersStatus(mode != null, mode != null, null));
            var manager = mode == null ? null : Open(mode);
            w = FakeInstanceWorld.Load(snapshot);
            _world.Restart(revision, w);
            manager?.Join(1, Hero, "Hero", null, [8, 2, 1]);
            player = w.Join(Hero);
            _world.Tick();
            var item = w.At(player, 4);
            Assert.Equal(expected, _world.Count(item));
            if (write is int value) _world.Tag(item, value);
            _world.Save(++revision);
            snapshot = w.SaveGame();
        }
        Assert.Equal(3, _world.Scopes(revision).Count(s => s.StartsWith("character-instances/", StringComparison.Ordinal)));
    }

    [Fact]
    public void AccountSwitchKeepsTheTwoIdenticalCopiesDistinctAcrossRestarts()
    {
        var manager = Open("account");
        manager.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var player = w.Join(Hero);
        _world.Tag(w.Give(player, 4, Twin), 10);
        _world.Tag(w.Give(player, 8, Twin), 20);
        _world.Tick();
        _world.Save(1);
        manager.Save(1, Hero, [8, 2, 1], true);
        foreach (var (revision, from, to) in new[] { (1u, Hero, Other), (2u, Other, Hero) })
        {
            w = FakeInstanceWorld.Load(w.SaveGame());
            w.CharacterFiles[to] = w.CharacterFiles[from];
            _world.Restart(revision, w);
            Open("account").Join(2, to, "Other", null, [3, 0, 2]);
            player = w.Join(to);
            _world.Tick();
            Assert.Equal(10, _world.Count(w.At(player, 4)));
            Assert.Equal(20, _world.Count(w.At(player, 8)));
            _world.Save(revision + 1);
        }
    }

    [Theory]
    [InlineData(CharacterPart.Inventory)]
    [InlineData(CharacterPart.Equipment)]
    [InlineData(CharacterPart.Level)]
    public void ResetOnlyReplacesTheSelectedItemsEvenIfTheWorldStillHoldsTheEarlierSave(CharacterPart part)
    {
        var first = Open();
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var player = w.Join(Hero);
        _world.Tag(w.Give(player, 256, Rec.Of(Rec.Ring, level: 7)), 20);
        _world.Tag(w.Give(player, 4, Twin), 10);
        _world.Tick();
        _world.Save(1);
        var oldSnapshot = w.SaveGame();
        first.Schedule(Hero, null, [part]);
        for (var i = 0; i < 2; i++)
        {
            // The second pass simulates a crash after the new .ksc but before another world save.
            w = FakeInstanceWorld.Load(oldSnapshot);
            _world.Restart(1, w);
            Open().Join(1, Hero, "Hero", null, [8, 2, 1]);
            player = w.Join(Hero);
            _world.Tick();
            Assert.Equal(part == CharacterPart.Inventory ? null : (int?)10, _world.Count(w.At(player, 4)));
            Assert.Equal(part == CharacterPart.Equipment ? null : (int?)20, _world.Count(w.At(player, 256)));
        }
    }

    [Fact]
    public void RecreateAndDeleteClearPendingLeaveDataBeforeItCanReattach()
    {
        var manager = Open();
        manager.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var player = w.Join(Hero);
        _world.Tag(w.Give(player, 4, Twin), 10);
        _world.Tick();
        _world.Save(1);
        w.Leave(player);
        Open(mode: "everyJoin").Join(2, Hero, "Hero", null, [8, 2, 1]);
        player = w.Join(Hero);
        _world.Tick();
        Assert.Null(_world.Count(w.At(player, 4)));
        _world.Tag(w.At(player, 4), 20);
        _world.Save(2);
        w.Leave(player);
        Assert.True(Open().Delete(Hero));
        _world.Tick();
        Assert.Empty(_world.Parked());
        Open().Join(3, Hero, "Hero", null, [8, 2, 1]);
        player = w.Join(Hero);
        _world.Tick();
        Assert.Null(_world.Count(w.At(player, 4)));
    }

    [Fact]
    public void HeadersBeforeItemOriginsStillResume()
    {
        var server = Open();
        var upload = server.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var path = server.Store.FileName(Hero);
        var bytes = File.ReadAllBytes(path);
        var newline = Array.IndexOf(bytes, (byte)'\n');
        var json = JsonNode.Parse(bytes.AsSpan(0, newline))!.AsObject();
        Assert.True(json.Remove("origins"));
        File.WriteAllBytes(path, [.. System.Text.Encoding.UTF8.GetBytes(json.ToJsonString()), .. bytes[newline..]]);
        Assert.Equal(upload, Open().Join(2, Hero, "Hero", null, [4, 1, 3]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Review_RapidReconnectRetiresFollowersBeforeThePreviousVisitsGoneEvent(bool switchCharacter)
    {
        var first = Open("account");
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var player = w.Join(Hero);
        var old = w.Give(player, 4, Twin);
        _world.Tag(old, 10);
        _world.Tick();
        _world.Save(1);
        w.SendCharacter(player);
        w.DestroyPlayerEntityListed(player);
        var next = switchCharacter ? Other : Hero;
        w.CharacterFiles[next] = w.CharacterFiles[Hero];
        Open("account").Join(2, next, "Next", null, [8, 2, 1]);
        Assert.False(w.IsFollowed(old));
        var now = w.Join(next, reuseId: player);
        _world.Tick();
        Assert.Equal(10, _world.Count(w.At(now, 4)));
        w.TearDown(player);
        _world.Tick();
        Assert.Empty(_world.Parked());
        Assert.Single(w.Followed);
        _world.Save(2);
        w = FakeInstanceWorld.Load(w.SaveGame());
        _world.Restart(2, w);
        Open("account").Join(3, next, "Next", null, [8, 2, 1]);
        now = w.Join(next);
        _world.Tick();
        Assert.Equal(10, _world.Count(w.At(now, 4)));
        Assert.Empty(_world.Parked());
    }

    [Theory]
    [InlineData(CharacterPart.Inventory, 256, 257, 4)]
    [InlineData(CharacterPart.Equipment, 4, 8, 256)]
    public void Review_SelectiveResetPreservesWitnessesForTwinsInTheUntouchedPart(
        CharacterPart reset, int left, int right, int changed)
    {
        var first = Open();
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var player = w.Join(Hero);
        _world.Tag(w.Give(player, left, Twin), 10);
        _world.Tag(w.Give(player, right, Twin), 20);
        _world.Tag(w.Give(player, changed, Rec.Of(Rec.Ring)), 30);
        _world.Tick();
        _world.Save(1);
        first.Schedule(Hero, null, [reset]);
        w = FakeInstanceWorld.Load(w.SaveGame());
        _world.Restart(1, w);
        Open().Join(2, Hero, "Hero", null, [8, 2, 1]);
        w.CharacterFiles[Hero].RemoveAll(i => i.Slot == changed);
        player = w.Join(Hero);
        _world.Tick();
        Assert.Equal(10, _world.Count(w.At(player, left)));
        Assert.Equal(20, _world.Count(w.At(player, right)));
        Assert.Empty(_world.Parked());
    }

    [Theory]
    [InlineData(CharacterPart.Inventory, 256, 4)]
    [InlineData(CharacterPart.Equipment, 4, 256)]
    public void Review_AnAbsentItemCannotMatchItsTwinInAResetPartEvenAfterAnotherSave(
        CharacterPart reset, int original, int changed)
    {
        var first = Open("account");
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var player = w.Join(Hero);
        _world.Tag(w.Give(player, original, Twin), 10);
        _world.Tick();
        _world.Save(1);
        first.Schedule(Hero, null, [reset]);
        w.Leave(player);
        Open("account").Join(2, Other, "Other", null, [8, 2, 1]);
        // The upload can commit before another world snapshot, and the player might never finish joining.
        _world.Save(2);
        w = FakeInstanceWorld.Load(w.SaveGame());
        _world.Restart(2, w);
        Open("account").Join(3, Other, "Other", null, [8, 2, 1]);
        w.CharacterFiles[Other] = [(changed, Twin)];
        player = w.Join(Other);
        _world.Tick();
        Assert.Null(_world.Count(w.At(player, changed)));
        var parked = Assert.Single(_world.Parked());
        Assert.Equal(10, parked.Value!.Count);
        Assert.Equal(ParkedState.SetAside, parked.State);
        // Moving that replacement back across the boundary must not make the ambiguity go away.
        w.Move(w.At(player, changed), player, original);
        _world.Save(3);
        w = FakeInstanceWorld.Load(w.SaveGame());
        _world.Restart(3, w);
        Open("account").Join(4, Other, "Other", null, [8, 2, 1]);
        player = w.Join(Other);
        _world.Tick();
        Assert.Null(_world.Count(w.At(player, original)));
        Assert.Equal(ParkedState.SetAside, Assert.Single(_world.Parked()).State);
    }

    [Theory]
    [InlineData(CharacterPart.Inventory, 256, 4)]
    [InlineData(CharacterPart.Equipment, 4, 256)]
    public void Review_SelectiveResetUsesTheLastKnownPartEvenAfterParkingAnItemThatChangedLinks(
        CharacterPart reset, int original, int changed)
    {
        var first = Open();
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var player = w.Join(Hero);
        var item = w.Give(player, original, Twin);
        _world.Tag(item, 10);
        _world.Tick();
        _world.Save(1);
        w.Move(item, player, changed);
        w.Leave(player);
        _world.Tick();
        _world.Save(2);
        first.Schedule(Hero, null, [reset]);
        w = FakeInstanceWorld.Load(w.SaveGame());
        _world.Restart(2, w);
        Open().Join(2, Hero, "Hero", null, [8, 2, 1]);
        player = w.Join(Hero); // A replacement with exactly the same fields in the same slot.
        _world.Tick();
        Assert.Null(_world.Count(w.At(player, changed)));
        Assert.Empty(_world.Parked());
    }

    [Fact]
    public void Review_LateReadCannotRebindOrRetagAnItemOnTheRetiredVisit()
    {
        var first = Open();
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var player = w.Join(Hero);
        var old = w.Give(player, 4, Twin);
        _world.Tag(old, 10);
        _world.Tick();
        _world.Save(1);
        w.SendCharacter(player);
        // The visit has ended, but both the player list and the holder still answer for it.
        Open().Join(2, Hero, "Hero", null, [8, 2, 1]);
        _world.Tick();
        Assert.Null(_world.Count(old));
        Assert.Throws<ArgumentException>(() => _world.Tag(old, 20));
        w.DestroyPlayerEntity(player);
        var next = w.Join(Hero, reuseId: player);
        _world.Tick();
        Assert.Equal(10, _world.Count(w.At(next, 4)));
        Assert.Empty(_world.Parked());
    }

    [Fact]
    public void Review_LastTransferToChestWinsEvenWhenTheTrackerHasNotSeenItBeforeTheReset()
    {
        var first = Open("account");
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var player = w.Join(Hero);
        var chest = w.Chest(InstanceHarness.ChestTemplate, InstanceHarness.A);
        var item = w.Give(player, 4, Twin);
        _world.Tag(item, 10);
        _world.Tick();
        _world.Save(1);
        w.Move(item, chest, 0, seen: false);
        w.Leave(player);
        first.Schedule(Hero, null, [CharacterPart.Inventory]);
        Open("account").Join(2, Other, "Other", null, [8, 2, 1]);
        Assert.True(w.IsFollowed(item));
        Assert.Equal(10, _world.Count(item));
        Assert.Empty(_world.Parked());
        _world.Save(2);
        w = FakeInstanceWorld.Load(w.SaveGame());
        _world.Restart(2, w);
        Assert.Equal(10, _world.Count(w.At(w.HolderAt(InstanceHarness.ChestTemplate, InstanceHarness.A), 0)));
    }

    [Theory]
    [InlineData(CharacterPart.Inventory, 256, 4)]
    [InlineData(CharacterPart.Equipment, 4, 256)]
    public void Review_NewTwinInTheReplacedPartCannotMakeACrossLinkSwapCertain(CharacterPart reset, int kept, int replaced)
    {
        var first = Open();
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var player = w.Join(Hero);
        _world.Tag(w.Give(player, kept, Twin), 10);
        _world.Tick();
        _world.Save(1);
        w.Leave(player);
        first.Schedule(Hero, null, [reset]);
        Open().Join(2, Hero, "Hero", null, [8, 2, 1]);
        w.CharacterFiles[Hero].Add((replaced, Twin));
        player = w.Join(Hero);
        _world.Tick();
        Assert.Null(_world.Count(w.At(player, kept)));
        Assert.Null(_world.Count(w.At(player, replaced)));
        Assert.Equal(ParkedState.SetAside, Assert.Single(_world.Parked()).State);
    }

    [Fact]
    public void Review_StorageParkingKeepsTheLastPartWhenTheFullInventoryCannotBeRead()
    {
        var first = Open();
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var player = w.Join(Hero);
        var item = w.Give(player, 256, Twin);
        _world.Tag(item, 10);
        _world.Tick();
        _world.Save(1);
        var storage = w.Bag();
        w.Move(item, storage, 0, seen: false);
        // The storage itself can still be read when the inventory is tearing down.
        w.Unreadable.Add(player.Value);
        InstanceHarness.Store.Instances.StorageParked(Hero, player, storage, PlayerStorageStore.BandBase, "mod:bag");
        w.Destroy(item);
        w.Unreadable.Clear();
        w.Leave(player);
        _world.Tick();
        Assert.Single(_world.Parked());
        _world.Save(2);
        first.Schedule(Hero, null, [CharacterPart.Inventory]);
        _world.Restart(2, FakeInstanceWorld.Load(w.SaveGame()));
        Open().Join(2, Hero, "Hero", null, [8, 2, 1]);
        Assert.Empty(_world.Parked());
    }

    [Fact]
    public void Review_OverlappingSelectiveResetsCannotBringBackEitherParkedCopy()
    {
        var first = Open("account");
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var player = w.Join(Hero);
        _world.Tag(w.Give(player, 4, Twin), 10);
        _world.Tag(w.Give(player, 256, Twin), 20);
        _world.Tick();
        _world.Save(1);
        w.Leave(player);
        first.Schedule(Hero, null, [CharacterPart.Inventory]);
        var second = Open("account");
        second.Join(2, Other, "Other", null, [8, 2, 1]);
        Assert.Equal(20, Assert.Single(_world.Parked()).Value!.Count);
        // No new inventory was instantiated before the next part was replaced.
        second.Schedule(Other, null, [CharacterPart.Equipment]);
        _world.Save(2);
        w = FakeInstanceWorld.Load(w.SaveGame());
        _world.Restart(2, w);
        Open("account").Join(3, Hero, "Hero", null, [8, 2, 1]);
        player = w.Join(Hero);
        _world.Tick();
        Assert.Null(_world.Count(w.At(player, 4)));
        Assert.Null(_world.Count(w.At(player, 256)));
        Assert.Empty(_world.Parked());
    }

    [Fact]
    public void Review_CrossPartSwapBeforeJoinMatchNeverAttachesAfterSelectiveResetToEmpty()
    {
        // Case G defense: Visit 1 joins with identical Twin in Equipment (256) and Inventory (10). Before TryBindPlayer,
        // the two swap across parts; then slot 256 is tagged (Seen = join1) alongside unrelated twin rings (266, 267).
        // Visit 1 crashes (client keeps pre-Visit-1 Equipment), Inventory is selectively reset to empty -> Visit 2
        // brings back the UNTAGGED copy at 256. That record must be set aside, while unrelated twin rings still attach.
        var ring = Rec.Of(Rec.Ring, level: 2, perksAvailable: 2);
        var first = Open();
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        w.PlayerLoaderWornFirst = true;
        w.CharacterFiles[Hero] = [(10, Twin), (256, Twin), (266, ring), (267, ring)];
        var p1 = w.Join(Hero);
        // Unobserved swap across parts before TryBindPlayer runs on Visit 1:
        w.Swap(w.At(p1, 256), w.At(p1, 10), seen: false);
        _world.Tick(); // TryBindPlayer records join1 witness
        _world.Tag(w.At(p1, 256), 99);
        _world.Tag(w.At(p1, 266), 11);
        _world.Tag(w.At(p1, 267), 22);
        _world.Save(1);
        // Simulate crash before client received Save 1 (Equipment still holds pre-Visit-1 file) + Inventory reset to empty.
        w.Crash(p1);
        _world.Tick();
        first.Schedule(Hero, null, [CharacterPart.Inventory]);
        w = FakeInstanceWorld.Load(w.SaveGame());
        w.PlayerLoaderWornFirst = true;
        _world.Restart(1, w);
        Open().Join(2, Hero, "Hero", null, [8, 2, 1]);
        w.CharacterFiles[Hero] = [(256, Twin), (266, ring), (267, ring)]; // Inventory reset to empty, Equipment retained!
        var p2 = w.Join(Hero);
        _world.Tick();

        Assert.Null(_world.Count(w.At(p2, 256)));
        Assert.Equal(11, _world.Count(w.At(p2, 266)));
        Assert.Equal(22, _world.Count(w.At(p2, 267)));
        var aside = Assert.Single(_world.Parked());
        Assert.Equal(ParkedState.SetAside, aside.State);
        Assert.Equal(99, aside.Value!.Count);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public void Review_CrossLinkBothInReplacedPartAtPreviousJoinNeverAttachesAfterSelectiveReset(int liveSlot)
    {
        // Both cross-group copies stood in the replaced part (Equipment link 0 slot 256 & link 1 slot 264) at join1,
        // while Inventory (kept) held unrelated twin rings (4 & 5) and a unique bow (3). Projecting join1 to Inventory
        // must not turn an unsettled cross-group join witness into an empty settled witness.
        var ring = Rec.Of(Rec.Ring, level: 2, perksAvailable: 2);
        var bow = Rec.Of(Rec.Bow, level: 4);
        var first = Open();
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        w.PlayerLoaderWornFirst = true;
        w.CharacterFiles[Hero] = [(3, bow), (4, ring), (5, ring), (256, Twin), (264, Twin)];
        var p1 = w.Join(Hero);
        w.Swap(w.At(p1, 256), w.At(p1, 264), seen: false);
        _world.Tick(); // join1 records Twin in Equipment link 0 & link 1
        var moved = w.At(p1, 256);
        w.Move(moved, p1, 10);
        _world.Tag(moved, 99);
        _world.Tag(w.At(p1, 3), 33);
        _world.Tag(w.At(p1, 4), 11);
        _world.Tag(w.At(p1, 5), 22);
        _world.Save(1);
        w.Crash(p1);
        _world.Tick();
        first.Schedule(Hero, null, [CharacterPart.Equipment]);
        w = FakeInstanceWorld.Load(w.SaveGame());
        w.PlayerLoaderWornFirst = true;
        _world.Restart(1, w);
        Open().Join(2, Hero, "Hero", null, [8, 2, 1]);
        w.CharacterFiles[Hero] = [(3, bow), (4, ring), (5, ring), (liveSlot, Twin)];
        var p2 = w.Join(Hero);
        _world.Tick();

        Assert.Null(_world.Count(w.At(p2, liveSlot)));
        Assert.Equal(33, _world.Count(w.At(p2, 3)));
        if (liveSlot == 10)
        {
            Assert.Equal(11, _world.Count(w.At(p2, 4)));
            Assert.Equal(22, _world.Count(w.At(p2, 5)));
            var aside = Assert.Single(_world.Parked());
            Assert.Equal(ParkedState.SetAside, aside.State);
            Assert.Equal(99, aside.Value!.Count);
        }
        else
        {
            Assert.Contains(_world.Parked(), p => p.State == ParkedState.SetAside && p.Value!.Count == 99);
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public void Review_LookAlikeInReplacedPartAtNormalSaveNeverAttachesAfterUploadDriftAndReset(int liveSlot)
    {
        // Save 1 (normal settled save) had tagged Twin in Inventory (10) and untagged look-alike in Equipment (256).
        // Between Save 1 and the separate server-character upload, the untagged copy moved into Inventory (swapped to 10
        // or unequipped to 11 after dropping 10); then Equipment was reset to empty. Projecting Save 1 to Inventory must
        // not erase the Equipment look-alike and attach tagged data onto the untagged copy.
        var ring = Rec.Of(Rec.Ring, level: 2, perksAvailable: 2);
        var bow = Rec.Of(Rec.Bow, level: 4);
        var first = Open();
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        w.PlayerLoaderWornFirst = true;
        var p1 = w.Join(Hero);
        _world.Tag(w.Give(p1, 3, bow), 33);
        _world.Tag(w.Give(p1, 4, ring), 11);
        _world.Tag(w.Give(p1, 5, ring), 22);
        _world.Tag(w.Give(p1, 10, Twin), 99);
        w.Give(p1, 256, Twin);
        _world.Tick();
        _world.Save(1);
        w.Crash(p1);
        _world.Tick();
        first.Schedule(Hero, null, [CharacterPart.Equipment]);
        w = FakeInstanceWorld.Load(w.SaveGame());
        w.PlayerLoaderWornFirst = true;
        _world.Restart(1, w);
        Open().Join(2, Hero, "Hero", null, [8, 2, 1]);
        w.CharacterFiles[Hero] = [(3, bow), (4, ring), (5, ring), (liveSlot, Twin)];
        var p2 = w.Join(Hero);
        _world.Tick();

        Assert.Null(_world.Count(w.At(p2, liveSlot)));
        Assert.Equal(33, _world.Count(w.At(p2, 3)));
        if (liveSlot == 10)
        {
            Assert.Equal(11, _world.Count(w.At(p2, 4)));
            Assert.Equal(22, _world.Count(w.At(p2, 5)));
            var aside = Assert.Single(_world.Parked());
            Assert.Equal(ParkedState.SetAside, aside.State);
            Assert.Equal(99, aside.Value!.Count);
        }
        else
        {
            Assert.Contains(_world.Parked(), p => p.State == ParkedState.SetAside && p.Value!.Count == 99);
        }
    }

    [Fact]
    public void Review_UnsettledSaveLookAlikesInReplacedPartNeverAttachAfterSelectiveReset()
    {
        // Unsettled Save 1 had tagged Twin (256) and untagged look-alike (264) both in Equipment, Inventory empty.
        // Between staging 1 and snapshot, the untagged copy moved to Inventory slot 10; Save 2 later recorded the
        // tagged copy in slot 10. If the character upload kept Save 1's Inventory (untagged @ 10) and Equipment is
        // reset to empty, projecting Save 1 must not hide the Equipment look-alike from Rule 2.
        var first = Open();
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        w.PlayerLoaderWornFirst = true;
        var p1 = w.Join(Hero);
        var tagged = w.Give(p1, 256, Twin);
        w.Give(p1, 264, Twin);
        _world.Tag(tagged, 99);
        _world.Tick();
        _world.SaveFirstStagingOnly(1);
        w.Move(tagged, p1, 10);
        _world.Save(2);
        w.Crash(p1);
        _world.Tick();
        first.Schedule(Hero, null, [CharacterPart.Equipment]);
        w = FakeInstanceWorld.Load(w.SaveGame());
        w.PlayerLoaderWornFirst = true;
        _world.Restart(2, w);
        Open().Join(2, Hero, "Hero", null, [8, 2, 1]);
        w.CharacterFiles[Hero] = [(10, Twin)];
        var p2 = w.Join(Hero);
        _world.Tick();

        Assert.Null(_world.Count(w.At(p2, 10)));
        var aside = Assert.Single(_world.Parked());
        Assert.Equal(ParkedState.SetAside, aside.State);
        Assert.Equal(99, aside.Value!.Count);
    }

    [Fact]
    public void Review_SingleItemMovedFromReplacedPartBeforeResetStillAttaches()
    {
        // A lone item (no look-alike anywhere) that moved from Equipment (256) to Inventory (10) before Equipment
        // was reset to empty must still attach cleanly.
        var first = Open();
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        w.PlayerLoaderWornFirst = true;
        var p1 = w.Join(Hero);
        var lone = w.Give(p1, 256, Twin);
        _world.Tag(lone, 77);
        _world.Tick();
        _world.Save(1);
        w.Move(lone, p1, 10);
        _world.Save(2);
        w.SendCharacter(p1);
        w.Leave(p1);
        _world.Tick();
        first.Schedule(Hero, null, [CharacterPart.Equipment]);
        w = FakeInstanceWorld.Load(w.SaveGame());
        w.PlayerLoaderWornFirst = true;
        _world.Restart(2, w);
        Open().Join(2, Hero, "Hero", null, [8, 2, 1]);
        w.CharacterFiles[Hero] = [(10, Twin)];
        var p2 = w.Join(Hero);
        _world.Tick();

        Assert.Equal(77, _world.Count(w.At(p2, 10)));
        Assert.Empty(_world.Parked());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Review_MovedFromReplacedPartWithLookAlikeInRetainedPartNeverAttachesAfterCrashAndReset(bool uploadDrift)
    {
        // Save 1 had tagged Twin A in Equipment (256) and untagged Twin B in Inventory (10) alongside an extra item (1).
        // Before Save 2, Twin B and slot 1 were dropped and Twin A moved from Equipment (256) to Inventory (11).
        // After a crash (or upload drift where Twin B moved to 11 before Equipment was reset to empty), Equipment reset
        // wipes Twin A; projecting Save 1 must not hide the Save 1 cross-part twin either immediately (uploadDrift) or by
        // parking Twin A until Visit 3 when Twin B moves to slot 11 (!uploadDrift).
        var can = Rec.Of(Rec.Can, level: 3);
        var bow = Rec.Of(Rec.Bow, level: 4);
        var ring = Rec.Of(Rec.Ring, level: 2, perksAvailable: 2);
        var first = Open();
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        w.PlayerLoaderWornFirst = true;
        var p1 = w.Join(Hero);
        var extra = w.Give(p1, 1, can);
        _world.Tag(w.Give(p1, 3, bow), 33);
        _world.Tag(w.Give(p1, 4, ring), 11);
        _world.Tag(w.Give(p1, 5, ring), 22);
        var untagged = w.Give(p1, 10, Twin);
        var tagged = w.Give(p1, 256, Twin);
        _world.Tag(tagged, 99);
        _world.Tick();
        _world.Save(1);
        w.SendCharacter(p1);
        w.Destroy(extra);
        w.Destroy(untagged);
        w.Move(tagged, p1, 11);
        _world.Save(2);
        w.Crash(p1);
        _world.Tick();
        first.Schedule(Hero, null, [CharacterPart.Equipment]);
        w = FakeInstanceWorld.Load(w.SaveGame());
        w.PlayerLoaderWornFirst = true;
        _world.Restart(2, w);
        Open().Join(2, Hero, "Hero", null, [8, 2, 1]);
        w.CharacterFiles[Hero] = uploadDrift
            ? [(3, bow), (4, ring), (5, ring), (11, Twin)]
            : [(1, can), (3, bow), (4, ring), (5, ring), (10, Twin)];
        var p2 = w.Join(Hero);
        _world.Tick();

        Assert.Equal(33, _world.Count(w.At(p2, 3)));
        Assert.Equal(11, _world.Count(w.At(p2, 4)));
        Assert.Equal(22, _world.Count(w.At(p2, 5)));
        Assert.Null(_world.Count(w.At(p2, uploadDrift ? 11 : 10)));
        var aside = Assert.Single(_world.Parked());
        Assert.Equal(ParkedState.SetAside, aside.State);
        Assert.Equal(99, aside.Value!.Count);

        if (!uploadDrift)
        {
            // Normal gameplay on Visit 2: drop slot 1 and move untagged Twin B from 10 to 11.
            // On Visit 3, Twin A must remain set aside and never attach to Twin B at slot 11.
            w.Destroy(w.At(p2, 1));
            w.Move(w.At(p2, 10), p2, 11);
            _world.Save(3);
            w.SendCharacter(p2);
            w.Leave(p2);
            _world.Tick();
            w = FakeInstanceWorld.Load(w.SaveGame());
            w.PlayerLoaderWornFirst = true;
            _world.Restart(3, w);
            Open().Join(3, Hero, "Hero", null, [8, 2, 1]);
            var p3 = w.Join(Hero);
            _world.Tick();

            Assert.Null(_world.Count(w.At(p3, 11)));
            Assert.Equal(33, _world.Count(w.At(p3, 3)));
            Assert.Equal(11, _world.Count(w.At(p3, 4)));
            Assert.Equal(22, _world.Count(w.At(p3, 5)));
            var stillAside = Assert.Single(_world.Parked());
            Assert.Equal(ParkedState.SetAside, stillAside.State);
            Assert.Equal(99, stillAside.Value!.Count);
        }
    }

    [Fact]
    public void Review_BlindSaveBeforeSelectiveResetNeverAttachesLookAlike()
    {
        // Save 1 had tagged Twin A in Inventory (10) alone. Before blind Save 2 (inventory list unreadable while item
        // was read at 10), an untagged Twin B stood in Equipment (256); between Save 2 and reset, Twin B swapped into
        // Inventory (10) in the character upload and Equipment was reset to empty. Without a witness for Save 2,
        // MatchRetainedPart cannot prove no look-alike stood in the replaced part and must set Twin A aside.
        var first = Open();
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        w.PlayerLoaderWornFirst = true;
        var p1 = w.Join(Hero);
        _world.Tag(w.Give(p1, 10, Twin), 99);
        _world.Tick();
        _world.Save(1);
        w.Give(p1, 256, Twin);
        w.Unreadable.Add(p1.Value);
        _world.Save(2);
        w.Unreadable.Clear();
        w.Crash(p1);
        _world.Tick();
        first.Schedule(Hero, null, [CharacterPart.Equipment]);
        w = FakeInstanceWorld.Load(w.SaveGame());
        w.PlayerLoaderWornFirst = true;
        _world.Restart(2, w);
        Open().Join(2, Hero, "Hero", null, [8, 2, 1]);
        w.CharacterFiles[Hero] = [(10, Twin)];
        var p2 = w.Join(Hero);
        _world.Tick();

        Assert.Null(_world.Count(w.At(p2, 10)));
        var aside = Assert.Single(_world.Parked());
        Assert.Equal(ParkedState.SetAside, aside.State);
        Assert.Equal(99, aside.Value!.Count);
    }

    [Fact]
    public void Review_StorageParkedOnRetiredVisitIsNoOpAndDoesNotRecreateEntry()
    {
        var manager = Open();
        manager.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var p1 = w.Join(Hero);
        var band1 = w.Chest(Guid.NewGuid(), default);
        var stored1 = w.Give(band1, 0, Twin);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(w,
            p => p.Holder == band1 ? new(p1, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p1 ? [p1, band1] : [p], _ => true);
        _world.Tag(stored1, 42);
        _world.Tick();
        Assert.Single(InstanceHarness.Store.Instances.Holders, h => h.Key.Character == Hero);

        // Full reset retires p1's visit and deletes the character's HolderEntry.
        // A late StorageParked callback while w.Holder(p1) still reports the retired visit must be a complete no-op.
        InstanceHarness.Store.Instances.EnterServerCharacter(Hero, null);
        Assert.DoesNotContain(InstanceHarness.Store.Instances.Holders, h => h.Key.Character == Hero);

        InstanceHarness.Store.Instances.StorageParked(Hero, p1, band1, PlayerStorageStore.BandBase, "mod:bag");
        Assert.DoesNotContain(InstanceHarness.Store.Instances.Holders, h => h.Key.Character == Hero);

        // Even once the retired player's Visit reads as 0, an empty late StorageParked must not recreate HolderEntry.
        w.Holders[p1.Value].Identity = w.Holders[p1.Value].Identity with { Visit = 0 };
        InstanceHarness.Store.Instances.StorageParked(Hero, p1, band1, PlayerStorageStore.BandBase, "mod:bag");
        Assert.DoesNotContain(InstanceHarness.Store.Instances.Holders, h => h.Key.Character == Hero);
    }
}
