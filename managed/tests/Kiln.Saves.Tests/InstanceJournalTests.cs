// SPDX-License-Identifier: MIT
// Build history's explicit item-data transfer, with the real store, save writer and restart matcher.
using System.Text.Json;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class InstanceJournalTests : IDisposable
{
    private readonly InstanceHarness _h = new();
    public void Dispose() => _h.Dispose();

    [Fact]
    public void RemovalBeforeTheFirstMatchTickCapturesTheLoadedItemsData()
    {
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        var socketed = Rec.Of(Rec.Sword) with { Gem = new ItemId(0xa011), GemLevel = 5 };
        _h.Tag(w.Give(chest, 1, socketed), 11);
        _h.Tag(w.Give(chest, 3, socketed), 22);
        _h.Save(1);
        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()), tick: false);
        w = _h.World;
        chest = w.HolderAt(ChestTemplate, A);
        Assert.Equal(0, Store.Instances.LiveCount);

        var first = Store.Instances.CaptureJournal(w.At(chest, 1));
        var second = Store.Instances.CaptureJournal(w.At(chest, 3));
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Contains(first.Values, v => v.Mod == "sword-mod" && v.Key == "kills" && v.Json!.Contains("\"Count\":11"));
        Assert.Contains(second.Values, v => v.Mod == "sword-mod" && v.Key == "kills" && v.Json!.Contains("\"Count\":22"));
        w.Unload(chest);
        var restoredChest = w.Chest(ChestTemplate, A);
        // Build recreates a socketed gem beside its gear, so these new fingerprints cannot recover the old data by
        // save matching alone. The removal must capture it while the old, matching items still exist.
        var x = w.Give(restoredChest, 1, Rec.Of(Rec.Sword));
        var y = w.Give(restoredChest, 3, Rec.Of(Rec.Sword));
        Assert.Null(Store.Instances.RestoreJournal(first, x));
        Assert.Null(Store.Instances.RestoreJournal(second, y));
        _h.Save(2);
        Assert.Equal(DataMatch.Exact, _h.Restart(2, FakeInstanceWorld.Load(w.SaveGame())));
        w = _h.World;
        restoredChest = w.HolderAt(ChestTemplate, A);
        Assert.Equal(11, _h.Count(w.At(restoredChest, 1)));
        Assert.Equal(22, _h.Count(w.At(restoredChest, 3)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CaptureDoesNotRequireGameReadsForTrackedDataOrAnEmptyStore(bool tracked)
    {
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        var item = w.Give(chest, 1, Rec.Of(Rec.Sword));
        if (tracked) _h.Tag(item, 11);
        w.Off = true;
        var data = Store.Instances.CaptureJournal(item);
        if (tracked) Assert.NotNull(data);
        else Assert.Null(data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATransferKeepsTwinRecordsAndSessionKeysAndSurvivesSaveAndRestart(bool parked)
    {
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        var refs = new[] { w.Give(chest, 1, Rec.Of(Rec.Sword)), w.Give(chest, 3, Rec.Of(Rec.Sword)) };
        var session = _h.Declare<Note>("session", new InstanceKeyOptions { Persist = Persist.Session });
        for (var i = 0; i < refs.Length; i++)
        {
            _h.Tag(refs[i], i + 11);
            _h.Get(refs[i], session).Text = $"session {i}";
        }
        _h.Save(1);
        var data = refs.Select(r => Store.Instances.CaptureJournal(r)!).ToArray();
        if (parked) w.Unload(chest);
        else
        {
            w.Holders.Remove(chest.Value);
            foreach (var r in refs) w.Destroy(r, seen: false);
        }
        var restoredChest = w.Chest(ChestTemplate, A);
        // Same template, different slots and reverse give order: the explicit target, not a template guess, decides.
        var targets = new[] { w.Give(restoredChest, 5, Rec.Of(Rec.Sword)), w.Give(restoredChest, 0, Rec.Of(Rec.Sword)) };
        for (var i = targets.Length - 1; i >= 0; i--)
        {
            Assert.Null(Store.Instances.RestoreJournal(data[i], targets[i]));
            Assert.Equal(data[i].RecordId, Store.Instances.LiveOf(targets[i])!.RecordId);
            Assert.Equal(i + 11, _h.Count(targets[i]));
            Assert.Equal($"session {i}", _h.Get(targets[i], session).Text);
        }
        Assert.Equal(2, Store.Instances.LiveCount);
        Assert.All(Store.Instances.Holders, h => Assert.Empty(h.Records));
        Assert.All(refs, r => Assert.False(w.IsFollowed(r)));
        _h.Save(2);
        var game = w.SaveGame();
        Assert.Equal(DataMatch.Exact, _h.Restart(2, FakeInstanceWorld.Load(game)));
        w = _h.World;
        var again = w.HolderAt(ChestTemplate, A);
        Assert.Equal(11, _h.Count(w.At(again, 5)));
        Assert.Equal(12, _h.Count(w.At(again, 0)));
        Assert.Equal(data[0].RecordId, Store.Instances.LiveOf(w.At(again, 5))!.RecordId);
        Assert.Equal(data[1].RecordId, Store.Instances.LiveOf(w.At(again, 0))!.RecordId);
        Assert.All(Store.Instances.Live, l => Assert.DoesNotContain(l.Values.ByMod["sword-mod"], k => k.Key == "session"));
    }

    [Fact]
    public async Task EncodingAnEarlierSaveCannotSeeOrUndoATransfer()
    {
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        var source = w.Give(chest, 1, Rec.Of(Rec.Sword));
        _h.Tag(source, 11);
        var data = Store.Instances.CaptureJournal(source)!;
        var encode = Store.Instances.CaptureStage(1, new Dictionary<string, JsonSerializerOptions>(), settled: true);
        var oldGame = w.SaveGame();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var previous = InstanceStore.EncodingHook;
        InstanceStore.EncodingHook = () =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(30)), "encoding was not released");
        };
        var encoding = Task.Run(encode, TestContext.Current.CancellationToken);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)), "encoding did not start");
            w.Unload(chest);
            var targetChest = w.Chest(ChestTemplate, B);
            var target = w.Give(targetChest, 4, Rec.Of(Rec.Sword));
            Assert.Null(Store.Instances.RestoreJournal(data, target));
            _h.Tag(target, 22);
            release.Set();
            var encoded = await encoding;
            // The captured encoder owns no live dictionaries or slots, even when transfer emptied the parked record.
            var after = await Task.Run(encode, TestContext.Current.CancellationToken);
            Assert.Equal(encoded.Single().Data, after.Single().Data);
            Assert.Equal(22, _h.Count(target));
            _h.Save(2);
            Assert.Equal(DataMatch.Exact, _h.Restart(2, FakeInstanceWorld.Load(w.SaveGame())));
            Assert.Equal(22, _h.Count(_h.World.At(_h.World.HolderAt(ChestTemplate, B), 4)));
            Store.Instances.Clear();
            w = FakeInstanceWorld.Load(oldGame);
            Store.Instances.World = w;
            foreach (var (scope, bytes) in after) Store.Instances.Absorb(scope, System.Text.Json.Nodes.JsonNode.Parse(bytes)!.AsObject());
            Store.Instances.StartMatching();
            Store.Instances.Tick();
            Assert.Equal(11, _h.Count(w.At(w.HolderAt(ChestTemplate, A), 1)));
        }
        finally
        {
            release.Set();
            try { await encoding; }
            finally { InstanceStore.EncodingHook = previous; }
        }
    }

    [Fact]
    public void ATransferRemovesTheOldPendingLeaveCopyAsWellAsItsTracking()
    {
        var w = _h.World;
        var player = w.Join(Hero);
        var source = w.Give(player, 1, Rec.Of(Rec.Sword));
        _h.Tag(source, 11);
        var data = Store.Instances.CaptureJournal(source)!;
        w.Leave(player);
        Assert.Single(Store.Instances.ParkedOf(_h.Kills.Info));
        var chest = w.Chest(ChestTemplate, A);
        var target = w.Give(chest, 1, Rec.Of(Rec.Sword));
        Assert.Null(Store.Instances.RestoreJournal(data, target));
        Assert.Empty(Store.Instances.ParkedOf(_h.Kills.Info));
        Assert.False(w.IsFollowed(source));
        Assert.Equal(11, _h.Count(target));
        _h.Save(1);
        Assert.DoesNotContain(_h.Scopes(1), scope => scope.StartsWith(InstanceStore.CharacterPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public void ARefusedSecondTransferKeepsItsParkedRecordAndCanBeRetriedWithoutDuplicatingTheFirst()
    {
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        var first = w.Give(chest, 1, Rec.Of(Rec.Sword));
        var second = w.Give(chest, 3, Rec.Of(Rec.Sword));
        _h.Tag(first, 11); _h.Tag(second, 22);
        var a = Store.Instances.CaptureJournal(first)!;
        var b = Store.Instances.CaptureJournal(second)!;
        w.Unload(chest);
        var targetChest = w.Chest(ChestTemplate, B);
        var x = w.Give(targetChest, 1, Rec.Of(Rec.Sword));
        var y = w.Give(targetChest, 3, Rec.Of(Rec.Sword));
        Assert.Null(Store.Instances.RestoreJournal(a, x));
        _h.Tag(y, 99);  // a mod has already put newer data on the second target
        Assert.NotNull(Store.Instances.RestoreJournal(b, y));
        Assert.Equal(99, _h.Count(y));
        Assert.Equal(b.RecordId, Assert.Single(Store.Instances.Holders.SelectMany(h => h.Records)).Id);
        var z = w.Give(targetChest, 5, Rec.Of(Rec.Sword));
        Assert.NotNull(Store.Instances.RestoreJournal(a, z)); // the first record must not be duplicated
        Assert.Null(Store.Instances.RestoreJournal(b, z));
        Assert.Equal(11, _h.Count(x));
        Assert.Equal(22, _h.Count(z));
        Assert.All(Store.Instances.Holders, h => Assert.Empty(h.Records));
        Assert.Equal(3, Store.Instances.LiveCount);
    }

    [Fact]
    public void VisualsColorPresenceAndVersionTrackRestoreAbsorbAndAttach()
    {
        var w = _h.World;
        var visualsMod = HostAccess.CreateContext(
            new ModInfo(InstanceStore.VisualsOwner, "Kiln Visuals", "1", AppContext.BaseDirectory), 0, AppContext.BaseDirectory);
        var colorKey = Store.Instances.Declare<Kills>(visualsMod, "colors", new InstanceKeyOptions()).Info;
        var v0 = Store.Instances.VisualsVersion;
        Assert.False(Store.Instances.HasLive(colorKey));
        Assert.False(Store.Instances.HasParked(colorKey));

        // Non-visuals mod journal restore does NOT bump VisualsVersion.
        var chest = w.Chest(ChestTemplate, A);
        var plain = w.Give(chest, 0, Rec.Of(Rec.Sword));
        _h.Tag(plain, 7);
        var plainData = Store.Instances.CaptureJournal(plain)!;
        w.Destroy(plain);
        var plainBack = w.Give(chest, 0, Rec.Of(Rec.Sword));
        Assert.Null(Store.Instances.RestoreJournal(plainData, plainBack));
        Assert.Equal(v0, Store.Instances.VisualsVersion);
        Assert.False(Store.Instances.HasLive(colorKey));

        // Colored item: HasLive flips true, Destroy clears it, RestoreJournal bumps VisualsVersion and restores HasLive.
        var colored = w.Give(chest, 2, Rec.Of(Rec.Sword));
        var live = Store.Instances.Lookup(colored, colorKey, create: true)!;
        InstanceStore.SlotOf(live, colorKey, create: true)!.Json = "{\"Color0\":1,\"Color1\":2,\"Color2\":3}";
        Assert.True(Store.Instances.HasLive(colorKey));
        var colorData = Store.Instances.CaptureJournal(colored)!;
        w.Destroy(colored);
        Assert.False(Store.Instances.HasLive(colorKey));
        Assert.False(Store.Instances.HasParked(colorKey));

        var vBeforeRestore = Store.Instances.VisualsVersion;
        var coloredBack = w.Give(chest, 2, Rec.Of(Rec.Sword));
        Assert.Null(Store.Instances.RestoreJournal(colorData, coloredBack));
        Assert.True(Store.Instances.VisualsVersion > vBeforeRestore);
        Assert.True(Store.Instances.HasLive(colorKey));

        // Save + restart (without matching yet): Absorb bumps VisualsVersion and HasParked is true; matching Attach bumps again and flips HasLive.
        _h.Save(1);
        var vBeforeRestart = Store.Instances.VisualsVersion;
        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()), tick: false);
        Assert.True(Store.Instances.VisualsVersion > vBeforeRestart);
        var typedColorKey = Store.Instances.Declare<Kills>(visualsMod, "colors", new InstanceKeyOptions());
        colorKey = typedColorKey.Info;
        Assert.False(Store.Instances.HasLive(colorKey));
        Assert.True(Store.Instances.HasParked(colorKey));
        var vBeforeAttach = Store.Instances.VisualsVersion;
        Store.Instances.Tick();
        Assert.True(Store.Instances.VisualsVersion > vBeforeAttach);
        Assert.True(Store.Instances.HasLive(colorKey));
        Assert.False(Store.Instances.HasParked(colorKey));

        // Direct InstanceData Set and Remove on kiln:visuals also bump VisualsVersion.
        w = _h.World;
        chest = w.HolderAt(ChestTemplate, A);
        var extra = w.Give(chest, 4, Rec.Of(Rec.Sword));
        var vBeforeSet = Store.Instances.VisualsVersion;
        extra.Set(typedColorKey, new Kills { Count = 5 });
        Assert.True(Store.Instances.VisualsVersion > vBeforeSet);
        var vBeforeRemove = Store.Instances.VisualsVersion;
        Assert.True(extra.Remove(typedColorKey));
        Assert.True(Store.Instances.VisualsVersion > vBeforeRemove);

        // ClaimRecord moving kiln:visuals from a parked record bumps VisualsVersion.
        _h.Save(2);
        _h.Restart(2, FakeInstanceWorld.Load(w.SaveGame()), tick: false);
        w = _h.World;
        chest = w.HolderAt(ChestTemplate, A);
        typedColorKey = Store.Instances.Declare<Kills>(visualsMod, "colors", new InstanceKeyOptions());
        colorKey = typedColorKey.Info;
        var parkedHolder = Store.Instances.Holders.First(h => h.Records.Any(r => r.Values.ByMod.ContainsKey(InstanceStore.VisualsOwner)));
        var parkedRecord = parkedHolder.Records.First(r => r.Values.ByMod.ContainsKey(InstanceStore.VisualsOwner));
        var claimTarget = w.Give(chest, 5, Rec.Of(Rec.Sword));
        var vBeforeClaim = Store.Instances.VisualsVersion;
        var claimed = Store.Instances.ClaimRecord(parkedHolder, parkedRecord, InstanceStore.VisualsOwner, claimTarget, colorKey, "test");
        Assert.True(claimed.Ok);
        Assert.True(Store.Instances.VisualsVersion > vBeforeClaim);
        Assert.True(Store.Instances.HasLive(colorKey));

        // Clear() bumps VisualsVersion when visuals data was present, and does not bump when already empty.
        var vBeforeClear = Store.Instances.VisualsVersion;
        Store.Instances.Clear();
        Assert.True(Store.Instances.VisualsVersion > vBeforeClear);
        Assert.False(Store.Instances.HasLive(colorKey));
        Assert.False(Store.Instances.HasParked(colorKey));
        var vEmpty = Store.Instances.VisualsVersion;
        Store.Instances.Clear();
        Assert.Equal(vEmpty, Store.Instances.VisualsVersion);
    }
}
