// SPDX-License-Identifier: MIT
// Leaving a world whose saves can come after the player's entity is gone while kiln.players' list still shows the player
// in game: single player and a hosting client quitting from the pause menu (the pause menu stops a world hosted offline, so
// the leave save and the shutdown save run at one step and kiln.players never scans in between: a player's log, 2026-12-04,
// "save #225 accepted (player left ... step 149740" and "save #227 accepted (shutdown ... step 149740", "players: left" only
// after the world stopped), and a dedicated server's crash leave saved before the next scan. Such a save must not add a state
// "the client may come back as" (nothing is sent for an entity that is gone), and must not move the player's items to a bag
// the player wore (its own inventory holds its pages until the next step). Records set aside before 0.2.0-dev.32.18 only
// because of such a state come back when certain.
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class InstanceHostedQuitTests : IDisposable
{
    private readonly InstanceHarness _h = new();
    private static readonly InstanceFields Sword = Rec.Of(Rec.Sword, level: 5);
    private static readonly InstanceFields Ring = Rec.Of(Rec.Ring, level: 2, perksAvailable: 2);
    private static readonly InstanceFields Bow = Rec.Of(Rec.Bow, level: 9);
    private static readonly CharacterKey Guest = new(0x99, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-000000000002"));

    /// <summary>The text 0.2.0-dev.32.17 and earlier set such records aside with (kept in their saved records).</summary>
    private const string LegacyUnreadReason = "one of the states the character may come back as was not read (a save that could not read the inventory)";

    public void Dispose() => _h.Dispose();

    private void SaveAndSend(uint revision, params EntityId[] players)
    {
        _h.Save(revision);
        foreach (var p in players) _h.World.SendCharacter(p);
    }

    /// <summary>Quit from the pause menu of a world hosted offline (single player), in the order of the player's log. The world
    /// does not step from here on: no tick, no snapshot staging, no kiln.players scan.</summary>
    private void PausedQuit(EntityId player, uint leave, uint shutdown, Action? afterDestroy = null)
    {
        var w = _h.World;
        _h.SaveFirstStagingOnly(leave, SaveReason.PlayerLeft);     // the leave save: the entity is there and reads
        w.SendCharacter(player);                                    // the final save, acknowledged
        w.DestroyPlayerEntityListed(player);                        // Remove Entity for Player; the list still shows it
        afterDestroy?.Invoke();
        _h.SaveFirstStagingOnly(shutdown, SaveReason.Shutdown);    // the shutdown save, at the same step
    }

    private EntityId Reload(uint revision)
    {
        _h.Restart(revision, FakeInstanceWorld.Load(_h.World.SaveGame()));
        var back = _h.World.Join(Hero);
        _h.Tick();
        return back;
    }

    private List<HolderEntry> PlayerEntries() => Store.Instances.Holders.Where(h => h.Key.Kind == HolderKind.Player).ToList();

    // ---- single player ----

    [Fact]
    public void ASinglePlayerQuitFromThePauseMenuGivesTheItemsBack()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        var sword = w.Give(p, 10, Sword);
        var ring = w.Give(p, 257, Ring);                            // worn
        _h.Tag(sword, 1);
        _h.Tag(ring, 2);
        _h.Tick();
        SaveAndSend(1, p);                                          // an autosave while playing
        PausedQuit(p, 2, 3);
        var back = Reload(3);
        Assert.Equal(1, _h.Count(_h.World.At(back, 10)));
        Assert.Equal(2, _h.Count(_h.World.At(back, 257)));
        Assert.DoesNotContain(_h.Of<InstanceDataLostEvent>(), e => e.Reason == InstanceLossReason.Ambiguous);
        Assert.Empty(_h.Parked());
    }

    [Fact]
    public void TheShutdownSaveAfterTheEntityIsGoneAddsNoStateTheClientMayComeBackAs()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        var sword = w.Give(p, 10, Sword);
        _h.Tag(sword, 1);
        _h.Tick();
        SaveAndSend(1, p);
        PausedQuit(p, 2, 3);
        var record = _h.Bundle(3, $"character-instances/{Hero.Text}/sword-mod")!["holders"]![0]!["records"]![0]!;
        Assert.Equal(2, record["seen"]!.GetValue<int>());           // read last at the leave save
        var alt = record["alt"]?.AsArray().Select(a => (a![0]!.GetValue<uint>(), a[1]!.GetValue<int>())).ToList() ?? [];
        Assert.DoesNotContain(alt, a => a.Item2 < -1);               // no state nobody read
        Assert.DoesNotContain(alt, a => a.Item1 == 3);              // the shutdown save sent nothing
    }

    [Fact]
    public void AnItemInABagThePlayerWoreStaysWithTheCharacterAtTheQuit()
    {
        // At the teardown the bag's own inventory setup still holds its pages for a step, so the item reads as in the bag
        // (the player's log: "instance data of 1 item(s) in entity 8452: the holder has no persistent identity ... kept for
        // this session only" at the shutdown save; 8452 is in the player's worn links at the join).
        var w = _h.World;
        var p = w.Join(Hero);
        var sword = w.Give(p, 10, Sword);
        var bow = w.Give(p, 30, Bow);
        _h.Tag(sword, 1);
        _h.Tag(bow, 3);
        _h.Tick();
        SaveAndSend(1, p);
        PausedQuit(p, 2, 3, afterDestroy: () => w.Move(bow, w.Bag(), 0, seen: false));
        var back = Reload(3);
        Assert.Equal(1, _h.Count(_h.World.At(back, 10)));
        Assert.Equal(3, _h.Count(_h.World.At(back, 30)));
    }

    [Fact]
    public void ARealMoveToAHolderWithoutIdentityStillKeepsTheValueForTheSessionOnly()
    {
        // The bag rule is for a player whose entity is gone. A player in game who puts the item somewhere without a
        // persistent identity: the value stays for the session only, as before.
        var w = _h.World;
        var p = w.Join(Hero);
        var sword = w.Give(p, 10, Sword);
        _h.Tag(sword, 1);
        _h.Tick();
        SaveAndSend(1, p);
        var box = w.Bag();
        w.Move(sword, box, 0);
        _h.Save(2);
        Assert.Null(_h.Bundle(2, $"character-instances/{Hero.Text}/sword-mod"));
        Assert.Equal(1, _h.Count(sword));
    }

    [Fact]
    public void TwinsAtASinglePlayerQuitComeBackOnTheirOwnCopies()
    {
        // The leave save of a paused world is read once, at the request (no simulation step, so no snapshot staging). The
        // shutdown save comes at the same step, so nothing ran in between: that one read vouches (0.2.0-dev.33.25; before,
        // two identical items were set aside at every such quit).
        var w = _h.World;
        var p = w.Join(Hero);
        var s1 = w.Give(p, 10, Sword);
        var s2 = w.Give(p, 11, Sword);
        _h.Tag(s1, 1);
        _h.Tag(s2, 2);
        _h.Tick();
        SaveAndSend(1, p);
        PausedQuit(p, 2, 3);
        var back = Reload(3);
        Assert.Equal(1, _h.Count(_h.World.At(back, 10)));
        Assert.Equal(2, _h.Count(_h.World.At(back, 11)));
        Assert.Empty(_h.Parked());
    }

    [Fact]
    public void ASinglePlayerQuitBackToTheMenuAndHostingAgainInTheSameProcessGivesTheItemsBack()
    {
        // The next world's load can find its world file a revision ahead of Kiln's data (the player's log: "file revision
        // 10449: mod data generation 10448 (Older"); the one item of its kind still comes back.
        var w = _h.World;
        var p = w.Join(Hero);
        var ring = w.Give(p, 257, Ring);
        _h.Tag(ring, 2);
        _h.Tick();
        SaveAndSend(1, p);
        PausedQuit(p, 2, 3);
        Assert.Equal(DataMatch.Older, _h.Restart(4, FakeInstanceWorld.Load(w.SaveGame())));
        var back = _h.World.Join(Hero);
        _h.Tick();
        Assert.Equal(2, _h.Count(_h.World.At(back, 257)));
    }

    // ---- a hosting client with a guest ----

    [Fact]
    public void AHostQuittingWithAGuestOnGivesBothTheirItemsBack()
    {
        var w = _h.World;
        var host = w.Join(Hero, "host");
        var guest = w.Join(Guest, "guest");
        var hs = w.Give(host, 10, Sword);
        var gr = w.Give(guest, 12, Ring);
        _h.Tag(hs, 1);
        _h.Tag(gr, 2);
        _h.Tick();
        SaveAndSend(1, host, guest);
        _h.SaveFirstStagingOnly(2, SaveReason.PlayerLeft);         // the host's leave save
        w.SendCharacter(host);
        w.DestroyPlayerEntityListed(host);
        _h.SaveFirstStagingOnly(3, SaveReason.Shutdown);           // the guest is still there and reads
        w.SendCharacter(guest);
        w.DestroyPlayerEntity(guest);                               // the shutdown takes the guest down after the request
        _h.Restart(3, FakeInstanceWorld.Load(w.SaveGame()));
        var hostBack = _h.World.Join(Hero, "host");
        var guestBack = _h.World.Join(Guest, "guest");
        _h.Tick();
        Assert.Equal(1, _h.Count(_h.World.At(hostBack, 10)));
        Assert.Equal(2, _h.Count(_h.World.At(guestBack, 12)));
        Assert.DoesNotContain(_h.Of<InstanceDataLostEvent>(), e => e.Reason == InstanceLossReason.Ambiguous);
    }

    // ---- a dedicated server ----

    [Fact]
    public void ACrashLeaveSavedBeforeTheNextPlayerScanGivesTheItemsBackAtTheRejoin()
    {
        // A crash or a lost connection destroys the player entity in one call; kiln.players sees it at its next scan. A save
        // in that step finds the player listed with no entity.
        var w = _h.World;
        var p = w.Join(Hero);
        var sword = w.Give(p, 10, Sword);
        var ring = w.Give(p, 12, Ring);
        _h.Tag(sword, 1);
        _h.Tag(ring, 2);
        _h.Tick();
        SaveAndSend(1, p);
        w.DestroyPlayerEntityListed(p);
        _h.Save(2);
        w.StaleInGame.Clear();                                      // the scan: Left
        w.TearDown(p);                                              // the items, one step later
        _h.Tick();
        var back = w.Join(Hero);
        _h.Tick();
        Assert.Equal(1, _h.Count(w.At(back, 10)));
        Assert.Equal(2, _h.Count(w.At(back, 12)));
        Assert.Empty(_h.Parked());
    }

    [Fact]
    public void AWornBagItemOfACrashLeaveKeepsTheOtherStatesTheClientMayComeBackAs()
    {
        // A crash on a dedicated server: the player entity goes, kiln.items sees the item in the worn bag's own inventory
        // (it reports that move), and the item goes a step later, last seen there. The record waits with the character and
        // keeps the join, a state the client may come back as when it never got the last save: there a look-alike stood
        // where the item was not. Before, the record kept only its last observation and the look-alike got the value.
        var w = _h.World;
        w.CharacterFiles[Hero] = [(11, Sword)];
        var p = w.Join(Hero);
        _h.Tick();                                                  // the join: a sword in slot 11, without data
        w.Destroy(w.At(p, 11));                                     // gone; another sword comes into a worn bag
        var sword = w.Give(p, 300, Sword);
        _h.Tag(sword, 1);
        _h.Save(1);                                                 // read by Kiln; the client never got it
        w.DestroyPlayerEntity(p);
        w.Move(sword, w.Bag(), 0);                                  // seen in the bag's own inventory
        w.Destroy(sword);                                           // the next step: gone, last seen in the bag
        _h.Tick();
        var back = w.Join(Hero);                                    // with the file of the join
        _h.Tick();
        Assert.Null(_h.Count(w.At(back, 11)));                       // never the look-alike's
        Assert.Equal(ParkedState.Waiting, Assert.Single(_h.Parked()).State);
    }

    [Fact]
    public void ADisconnectAndRejoinAfterARestartOfADedicatedServerGivesTheItemsBack()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        var sword = w.Give(p, 10, Sword);
        _h.Tag(sword, 1);
        _h.Tick();
        SaveAndSend(1, p);
        w.DestroyPlayerEntityListed(p);
        _h.Save(2);
        w.StaleInGame.Clear();
        w.TearDown(p);
        _h.Tick();
        _h.Save(3);
        var back = Reload(3);
        Assert.Equal(1, _h.Count(_h.World.At(back, 10)));
    }

    // ---- a save that cannot read an inventory that is there ----

    [Fact]
    public void AStateWhoseListWasNotReadStillCountsButTheOneItemOfItsKindComesBack()
    {
        // The player is there and the save cannot read the inventory's list: the client may come back with that file. The
        // item was read in this inventory at that save, so it is in that file; the one item of its kind is it.
        var w = _h.World;
        var p = w.Join(Hero);
        var sword = w.Give(p, 10, Sword);
        _h.Tag(sword, 1);
        _h.Tick();
        SaveAndSend(1, p);
        w.Unreadable.Add(p.Value);
        SaveAndSend(2, p);
        w.Unreadable.Clear();
        var holder = _h.Bundle(2, $"character-instances/{Hero.Text}/sword-mod")!["holders"]![0]!;
        var record = holder["records"]![0]!;
        // kept as a state the client may come back as: the item's slot in it, and no list
        Assert.Contains(record["alt"]!.AsArray(), a => a![0]!.GetValue<uint>() == 2 && a[1]!.GetValue<int>() == 10);
        Assert.Null(holder["witness"]!["2"]);
        w.Crash(p);
        _h.Tick();
        var back = w.Join(Hero);
        _h.Tick();
        var restored = Assert.Single(_h.Of<InstanceDataRestoredEvent>());
        Assert.Equal(1, _h.Count(w.At(back, 10)));
        Assert.Contains("was not read", restored.Detail);
    }

    [Fact]
    public void TwinsWithAStateNobodyCouldReadAreSetAside()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        var s1 = w.Give(p, 10, Sword);
        var s2 = w.Give(p, 11, Sword);
        _h.Tag(s1, 1);
        _h.Tag(s2, 2);
        _h.Tick();
        SaveAndSend(1, p);
        w.Unreadable.Add(p.Value);
        SaveAndSend(2, p);
        w.Unreadable.Clear();
        w.Crash(p);
        _h.Tick();
        var back = w.Join(Hero);
        _h.Tick();
        Assert.Null(_h.Count(w.At(back, 10)));
        Assert.Null(_h.Count(w.At(back, 11)));
    }

    // ---- a save before kiln.saves restored the player's extra storage ----

    /// <summary>As in the game: the player's inventory answers as not ready while <paramref name="ready"/> says so.</summary>
    private void WithStorage(Func<bool> ready) =>
        Store.Instances.World = new StorageInstanceWorld(_h.World, p => p, p => [p], _ => ready());

    // A brand-new character's storage joins at its first world save (since 0.2.0-dev.33.26) and is restored later, or not before
    // it leaves. A save in between (an autosave, another player leaves) read the item, not the list: the value stays the item's.
    [Theory]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(2, false)]
    public void AValueStaysOnItsItemWhenTheWorldSavesBeforeTheStorageIsRestored(int saves, bool restored)
    {
        var ready = true;
        WithStorage(() => ready);
        var w = _h.World;
        var p = w.Join(Hero);
        _h.Tag(w.Give(p, 10, Sword), 7);
        _h.Tick();
        uint revision = 1;
        SaveAndSend(revision, p);
        ready = false;
        for (var i = 0; i < saves; i++) SaveAndSend(++revision, p);
        ready = restored;
        _h.Tick();
        SaveAndSend(++revision, p);
        w.Leave(p);
        _h.Tick();
        ready = true;
        var back = w.Join(Hero);
        _h.Tick();
        Assert.Equal(7, _h.Count(w.At(back, 10)));
        Assert.Empty(_h.Parked());
    }

    // The same for a character that came back: its storage waits for the client's answer, up to 15 s.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void AReturningCharactersValueStaysOnItsItemWhenTheWorldSavesBeforeTheStorageIsRestored(int saves)
    {
        var ready = true;
        WithStorage(() => ready);
        var w = _h.World;
        var p = w.Join(Hero);
        _h.Tag(w.Give(p, 10, Sword), 7);
        _h.Tick();
        uint revision = 1;
        SaveAndSend(revision, p);
        w.Leave(p);
        _h.Tick();
        ready = false;
        p = w.Join(Hero);
        for (var i = 0; i < saves; i++) SaveAndSend(++revision, p);
        ready = true;
        _h.Tick();
        Assert.Equal(7, _h.Count(w.At(p, 10)));
        SaveAndSend(++revision, p);
        w.Leave(p);
        _h.Tick();
        p = w.Join(Hero);
        _h.Tick();
        Assert.Equal(7, _h.Count(w.At(p, 10)));
        Assert.Empty(_h.Parked());
    }

    // An item the player gets after such a save: that save read their own inventory whole, and nothing like the item was in it.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void AValueOnAnItemGotAfterASaveBeforeTheStorageIsRestoredStays(int saves)
    {
        var ready = false;
        WithStorage(() => ready);
        var w = _h.World;
        var p = w.Join(Hero);
        w.Give(p, 11, Ring);
        uint revision = 0;
        for (var i = 0; i < saves; i++) SaveAndSend(++revision, p);
        ready = true;
        _h.Tick();
        _h.Tag(w.Give(p, 10, Sword), 7);
        _h.Tick();
        SaveAndSend(++revision, p);
        w.Leave(p);
        _h.Tick();
        var back = w.Join(Hero);
        _h.Tick();
        Assert.Equal(7, _h.Count(w.At(back, 10)));
        Assert.Empty(_h.Parked());
    }

    // A look-alike was there at that save: the player may be back with that file, so the one item now may be the look-alike.
    [Fact]
    public void AValueOnAnItemGotAfterSuchASaveIsSetAsideWhenALookAlikeWasThere()
    {
        var ready = false;
        WithStorage(() => ready);
        var w = _h.World;
        var p = w.Join(Hero);
        var old = w.Give(p, 10, Sword);
        SaveAndSend(1, p);
        ready = true;
        _h.Tick();
        w.Move(old, w.Chest(ChestTemplate, A), 0);
        _h.Tag(w.Give(p, 10, Sword), 7);
        _h.Tick();
        _h.Save(2);                                                 // this file never reached the client
        w.Crash(p);
        _h.Tick();
        var back = w.Join(Hero);
        _h.Tick();
        Assert.Null(_h.Count(w.At(back, 10)));
        Assert.Equal(ParkedState.SetAside, Assert.Single(_h.Parked()).State);
    }

    // A save before the extra storage is ready saw only the backpack. The client may still bring that file,
    // with an older sword the game makes indistinguishable from a later one by cutting its level at the join.
    [Theory]
    [InlineData(55, 57)]
    [InlineData(57, 55)]
    public void APartialSaveCannotVouchForDifferentSwordsAtTheLevelCap(int earlier, int later)
    {
        var ready = false;
        WithStorage(() => ready);
        var w = _h.World;
        w.HighestLevel = 55;
        var p = w.Join(Hero);
        var sword = Sword with { PerksAvailable = 4, PerksUnlocked = 2 };
        var old = w.Give(p, 10, sword with { Level = earlier });
        SaveAndSend(1, p);
        w.Move(old, w.Chest(ChestTemplate, A), 0);
        ready = true;
        _h.Tick();
        _h.Tag(w.Give(p, 10, sword with { Level = later }), 7);
        _h.Tick();
        _h.Save(2); // the new file never reached the client
        w.Crash(p);
        _h.Tick();
        var back = w.Join(Hero);
        w.SetFields(w.At(back, 10), sword with { Level = 55 });
        _h.Tick();
        Assert.Null(_h.Count(w.At(back, 10)));
        Assert.Equal(7, Assert.Single(_h.Parked()).Value!.Count);
        Assert.Empty(_h.Of<InstanceDataRestoredEvent>());
    }

    [Theory]
    [InlineData(55, 55, true)]
    [InlineData(55, 60, true)]
    [InlineData(60, 55, false)]
    [InlineData(int.MaxValue, 55, false)] // a record saved without any cap evidence, as in 33.40
    public void APartialSaveCanOnlyExcludeLookAlikesAtTheCapItChecked(int savedCap, int loadedCap, bool certain)
    {
        var ready = false;
        WithStorage(() => ready);
        var w = _h.World;
        w.HighestLevel = savedCap;
        var p = w.Join(Hero);
        w.Give(p, 11, Ring);
        SaveAndSend(1, p);
        ready = true;
        _h.Tick();
        _h.Tag(w.Give(p, 10, Sword with { Level = 57 }), 7);
        SaveAndSend(2, p);
        var world = FakeInstanceWorld.Load(w.SaveGame());
        world.HighestLevel = loadedCap;
        _h.Restart(2, world);
        var back = world.Join(Hero);
        var item = world.At(back, 10);
        world.SetFields(item, Sword with { Level = Math.Min(57, loadedCap) });
        _h.Tick();
        Assert.Equal(certain ? 7 : (int?)null, _h.Count(item));
        Assert.Equal(certain ? 0 : 1, _h.Parked().Count);
    }

    // The item was of another kind at that save (a lower level), and a look-alike of what it is now stood beside it: the file of
    // that save holds the look-alike.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AValueOnAnItemThatChangedAfterSuchASaveNeverGoesToALookAlikeThatWasThere(bool taggedBefore)
    {
        var ready = false;
        WithStorage(() => ready);
        var w = _h.World;
        var p = w.Join(Hero);
        var item = w.Give(p, 10, Sword with { Level = 4 });
        var other = w.Give(p, 11, Sword);
        if (taggedBefore) _h.Tag(item, 7);
        _h.Tick();
        SaveAndSend(1, p);
        ready = true;
        _h.Tick();
        w.Move(other, w.Chest(ChestTemplate, A), 0);
        w.SetFields(item, Sword);
        if (!taggedBefore) _h.Tag(item, 7);
        _h.Tick();
        _h.Save(2);                                                 // this file never reached the client
        w.Crash(p);
        _h.Tick();
        var back = w.Join(Hero);
        _h.Tick();
        Assert.Null(_h.Count(w.At(back, 10)));
        Assert.Null(_h.Count(w.At(back, 11)));
        Assert.Equal(ParkedState.SetAside, Assert.Single(_h.Parked()).State);
    }

    // Twins at that save, and the one with the value is dropped at the next join before the storage, and with it the values,
    // are back: the other one is not it.
    [Fact]
    public void AValueNeverGoesToATwinWhenItsItemIsDroppedBeforeTheStorageIsRestored()
    {
        var ready = false;
        WithStorage(() => ready);
        var w = _h.World;
        var p = w.Join(Hero);
        _h.Tag(w.Give(p, 10, Sword), 7);
        w.Give(p, 11, Sword);
        _h.Tick();
        SaveAndSend(1, p);
        w.Leave(p);
        _h.Tick();
        p = w.Join(Hero);
        _h.Tick();
        w.Destroy(w.At(p, 10));
        ready = true;
        _h.Tick();
        Assert.Null(_h.Count(w.At(p, 11)));
        Assert.Equal(ParkedState.SetAside, Assert.Single(_h.Parked()).State);
    }

    // They leave before their storage is restored at all: the values wait for the next join.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void AReturningCharacterThatLeavesBeforeTheStorageIsRestoredKeepsItsValues(int saves)
    {
        var ready = true;
        WithStorage(() => ready);
        var w = _h.World;
        var p = w.Join(Hero);
        _h.Tag(w.Give(p, 10, Sword), 7);
        _h.Tick();
        uint revision = 1;
        SaveAndSend(revision, p);
        w.Leave(p);
        _h.Tick();
        ready = false;
        p = w.Join(Hero);
        for (var i = 0; i < saves; i++) SaveAndSend(++revision, p);
        w.Leave(p);
        _h.Tick();
        ready = true;
        p = w.Join(Hero);
        _h.Tick();
        Assert.Equal(7, _h.Count(w.At(p, 10)));
        Assert.Empty(_h.Parked());
    }

    // The other direction: a save that could not read the item either. The character may come back with a file Kiln never saw,
    // so the value goes on no item by itself, at no later join either; the mod can claim it.
    [Fact]
    public void AValueIsSetAsideWhenASaveBeforeTheStorageIsRestoredReadNothing()
    {
        var ready = true;
        WithStorage(() => ready);
        var w = _h.World;
        var p = w.Join(Hero);
        _h.Tag(w.Give(p, 10, Sword), 7);
        _h.Tick();
        SaveAndSend(1, p);
        ready = false;
        w.Off = true;
        SaveAndSend(2, p);
        w.Off = false;
        ready = true;
        _h.Tick();
        SaveAndSend(3, p);
        for (uint join = 0; join < 2; join++)
        {
            w.Leave(p);
            _h.Tick();
            p = w.Join(Hero);
            _h.Tick();
            Assert.Null(_h.Count(w.At(p, 10)));
            Assert.Equal(ParkedState.SetAside, Assert.Single(_h.Parked()).State);
            SaveAndSend(4 + join, p);
        }
        Assert.True(TestMods.As(_h.Mod, () => InstanceData.Claim(_h.Parked().Single(), w.At(p, 10))).Ok);
        Assert.Equal(7, _h.Count(w.At(p, 10)));
        Assert.Empty(_h.Parked());
    }

    // Nor does a look-alike get the value of an item that had left the inventory by that save.
    [Fact]
    public void ALookAlikeGetsNoValueWhenTheItemLeftBeforeTheStorageIsRestored()
    {
        var ready = true;
        WithStorage(() => ready);
        var w = _h.World;
        var p = w.Join(Hero);
        var sword = w.Give(p, 10, Sword);
        _h.Tag(sword, 7);
        _h.Tick();
        SaveAndSend(1, p);
        ready = false;
        var chest = w.Chest(ChestTemplate, A);
        w.Move(sword, chest, 0);
        w.Give(p, 10, Sword);
        SaveAndSend(2, p);
        ready = true;
        w.Crash(p);                                                 // back with that save's file
        _h.Tick();
        var back = w.Join(Hero);
        _h.Tick();
        Assert.Equal(7, _h.Count(w.At(chest, 0)));
        Assert.Null(_h.Count(w.At(back, 10)));
    }

    // ---- records set aside before 0.2.0-dev.32.18 ----

    /// <summary>A save as 0.2.0-dev.32.17 left it after a single player quit and the next join: the character's records
    /// set aside only because of a state with no list in which the item was not read either (-2), as the shutdown save
    /// after the teardown left one. <paramref name="aside"/> false: as that quit left them, before any join matched them
    /// (the last session before the update).</summary>
    private void LegacyAside(string reason = LegacyUnreadReason, bool aside = true)
    {
        var w = _h.World;
        var p = w.PlayerOf(Hero);
        SaveAndSend(1, p);
        w.Unreadable.Add(p.Value);                                  // a state whose list is not read
        _h.SaveFirstStagingOnly(2, SaveReason.PlayerLeft);
        w.Unreadable.Clear();
        w.Crash(p);
        _h.Tick();
        foreach (var r in PlayerEntries().SelectMany(h => h.Records))
        {
            r.Alt = r.Alt.Select(a => a.Seen == 2 ? (a.Seen, InstanceMatcher.LegacyNotReadSlot) : a).ToList();   // 32.17 wrote no slot for it
            if (!aside) continue;
            r.Aside = true;                                         // what 32.17's join did with them
            r.Reason = reason;
        }
        _h.Save(3);
    }

    [Fact]
    public void ARecordSavedBy3217WithAStateNotReadComesBackAtItsFirstMatch()
    {
        // The last session before the update: 32.17's quit saved every record with the state nobody read, and the first
        // join comes on this Kiln. Before, those records were set aside at that join, never to be checked again.
        var w = _h.World;
        var p = w.Join(Hero);
        var sword = w.Give(p, 10, Sword);
        var ring = w.Give(p, 257, Ring);
        _h.Tag(sword, 1);
        _h.Tag(ring, 2);
        _h.Tick();
        LegacyAside(aside: false);
        var saved = _h.Bundle(3, $"character-instances/{Hero.Text}/sword-mod")!["holders"]![0]!["records"]!.AsArray();
        Assert.All(saved, r => Assert.NotEqual("aside", r!["state"]!.GetValue<string>()));
        var back = Reload(3);
        Assert.Equal(1, _h.Count(_h.World.At(back, 10)));
        Assert.Equal(2, _h.Count(_h.World.At(back, 257)));
        Assert.Empty(_h.Parked());
        Assert.DoesNotContain(_h.Of<InstanceDataLostEvent>(), e => e.Reason == InstanceLossReason.Ambiguous);
    }

    [Fact]
    public void TwinsSavedBy3217WithAStateNotReadAreSetAsideAndNotCheckedAgain()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        var s1 = w.Give(p, 10, Sword);
        var s2 = w.Give(p, 11, Sword);
        _h.Tag(s1, 1);
        _h.Tag(s2, 2);
        _h.Tick();
        LegacyAside(aside: false);
        var back = Reload(3);
        Assert.Null(_h.Count(_h.World.At(back, 10)));
        Assert.Null(_h.Count(_h.World.At(back, 11)));
        Assert.Equal(2, _h.Parked().Count(x => x.State == ParkedState.SetAside));
        Assert.All(PlayerEntries().SelectMany(h => h.Records), r => Assert.StartsWith(InstanceMatcher.LegacyCheckedPrefix, r.Reason));
    }

    [Fact]
    public void ARecordSetAsideBefore3218OnlyBecauseAStateWasNotReadComesBack()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        var sword = w.Give(p, 10, Sword);
        var ring = w.Give(p, 257, Ring);
        _h.Tag(sword, 1);
        _h.Tag(ring, 2);
        _h.Tick();
        LegacyAside();
        var saved = _h.Bundle(3, $"character-instances/{Hero.Text}/sword-mod")!["holders"]![0]!["records"]!.AsArray();
        Assert.All(saved, r => Assert.Equal("aside", r!["state"]!.GetValue<string>()));
        var back = Reload(3);
        Assert.Equal(1, _h.Count(_h.World.At(back, 10)));
        Assert.Equal(2, _h.Count(_h.World.At(back, 257)));
        Assert.Empty(_h.Parked());
        Assert.All(_h.Of<InstanceDataRestoredEvent>(), e => Assert.Contains("set aside", e.Detail));
    }

    [Fact]
    public void ALegacyRecordWhoseItemHasALookAlikeNowStaysAside()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        var sword = w.Give(p, 10, Sword);
        _h.Tag(sword, 1);
        _h.Tick();
        LegacyAside();
        _h.Restart(3, FakeInstanceWorld.Load(w.SaveGame()));
        _h.World.CharacterFiles[Hero] = [(10, Sword), (14, Sword)];   // the character came back with a second sword
        var back = _h.World.Join(Hero);
        _h.Tick();
        Assert.Null(_h.Count(_h.World.At(back, 10)));
        Assert.Null(_h.Count(_h.World.At(back, 14)));
        Assert.Equal(ParkedState.SetAside, Assert.Single(_h.Parked()).State);
        Assert.DoesNotContain(_h.Of<InstanceDataLostEvent>(), e => e.Reason == InstanceLossReason.Ambiguous);   // nothing new to tell
        // checked once: when the look-alike is gone at a later join, which sword is left is a guess, so it stays aside
        _h.World.SendCharacter(back);
        _h.Save(4);
        _h.Restart(4, FakeInstanceWorld.Load(_h.World.SaveGame()));
        _h.World.CharacterFiles[Hero] = [(10, Sword)];
        var again = _h.World.Join(Hero);
        _h.Tick();
        Assert.Null(_h.Count(_h.World.At(again, 10)));
        Assert.Equal(ParkedState.SetAside, Assert.Single(_h.Parked()).State);
    }

    [Fact]
    public void ALegacyRecordWithALookAlikeAtASaveStaysAside()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        var sword = w.Give(p, 10, Sword);
        var spare = w.Give(p, 11, Sword);
        _h.Tag(sword, 1);
        _h.Tick();                                                  // the join: two swords
        w.Destroy(spare);                                           // the look-alike goes before the quit
        LegacyAside();
        var back = Reload(3);
        Assert.Null(_h.Count(_h.World.At(back, 10)));
        Assert.Equal(ParkedState.SetAside, Assert.Single(_h.Parked()).State);
    }

    [Fact]
    public void ARecordSetAsideForAnotherReasonStaysAside()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        var sword = w.Give(p, 10, Sword);
        _h.Tag(sword, 1);
        _h.Tick();
        LegacyAside(reason: "2 items and 2 records Sword in a holder that changed since the save");
        var back = Reload(3);
        Assert.Null(_h.Count(_h.World.At(back, 10)));
        Assert.Equal(ParkedState.SetAside, Assert.Single(_h.Parked()).State);
    }

    [Fact]
    public void ALegacyRecordThatWantsTheSameItemAsAnotherRecordStaysAside()
    {
        var w = _h.World;
        var p = w.Join(Hero);
        var sword = w.Give(p, 10, Sword);
        var twin = w.Give(p, 11, Sword);
        _h.Tag(sword, 1);
        _h.Tag(twin, 2);
        _h.Tick();
        LegacyAside();
        _h.Restart(3, FakeInstanceWorld.Load(w.SaveGame()));
        _h.World.CharacterFiles[Hero] = [(10, Sword)];             // one sword came back
        var back = _h.World.Join(Hero);
        _h.Tick();
        Assert.Null(_h.Count(_h.World.At(back, 10)));
        Assert.Equal(2, _h.Parked().Count(x => x.State == ParkedState.SetAside));
    }
}
