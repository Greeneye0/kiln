// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class InstanceSnapshotTests : IDisposable
{
    private readonly InstanceHarness _h = new();
    private readonly Action? _encoding = InstanceStore.EncodingHook;
    private readonly ManualResetEventSlim _encode = new(false);

    public void Dispose()
    {
        _encode.Set();
        InstanceStore.EncodingHook = _encoding;
        _h.Dispose();
        _encode.Dispose();
    }

    [Fact]
    public void AStagingCopiesEachHolderTemplateOnceRatherThanSearchingTheWorldForEveryChest()
    {
        using var native = new FakeSavesTable();
        var w = _h.World;
        for (var i = 0; i < 48; i++)
        {
            var chest = w.Chest(ChestTemplate, new WorldPosition(i * 3, 0, 10));
            _h.Tag(w.Give(chest, 0, Rec.Of(Rec.Sword)), i);
        }
        w.FindCalls = 0;
        Store.Stage(1, SaveReason.Autosave, late: false, snapshot: true);
        Written();
        Assert.True(w.FindCalls <= 1, $"error staging scanned the world {w.FindCalls} times for one holder template");
    }

    [Theory]
    [InlineData(0.05, true)]
    [InlineData(0.0501, false)]
    public void CrowdingKeepsTheNativeInclusiveRadius(double distance, bool crowded)
    {
        var w = _h.World;
        var origin = new WorldPosition(0, 0, 0);
        var a = w.Chest(ChestTemplate, origin);
        w.Chest(ChestTemplate, new WorldPosition(distance, 0, 0));
        _h.Tag(w.Give(a, 0, Rec.Of(Rec.Sword)), 1);
        _h.Save(1);
        Assert.Equal(crowded, _h.Bundle(1, "instances/sword-mod")!["holders"]![0]!["crowded"]?.GetValue<bool>() ?? false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SceneCaptureFollowsAllItemReadsIncludingSynchronousCallbacks(bool moveExisting)
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        var b = w.Chest(ChestTemplate, B);
        var candidate = moveExisting ? w.Chest(ChestTemplate, new WorldPosition(100, 0, 10)) : EntityId.None;
        _h.Tag(w.Give(a, 0, Rec.Of(Rec.Sword)), 1);
        _h.Tag(w.Give(b, 0, Rec.Of(Rec.Sword)), 2);
        w.BeforeReadHolder = holder =>
        {
            if (holder != b) return;
            w.BeforeReadHolder = null;
            var near = new WorldPosition(A.X + 0.02, A.Y, A.Z);
            if (moveExisting) w.Holders[candidate.Value].Identity = w.Holders[candidate.Value].Identity with { Position = near };
            else w.Chest(ChestTemplate, near);
        };
        // Exactly one staging: a second staging would conceal an early scene capture by finding the new neighbor.
        Store.Stage(1, SaveReason.Autosave, late: false, snapshot: true);
        Written();
        Assert.True(_h.Bundle(1, "instances/sword-mod")!["holders"]![0]!["crowded"]?.GetValue<bool>() ?? false,
            "error the one staging missed a neighbor created or moved during the last holder read");
    }

    [Fact]
    public void AnUnavailableSceneDoesNotClearCrowdingOrGiveAFreshWitness()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        var b = w.Chest(ChestTemplate, new WorldPosition(A.X + 0.02, A.Y, A.Z));
        _h.Tag(w.Give(a, 0, Rec.Of(Rec.Sword)), 1);
        _h.Save(1);
        w.Holders[b.Value].Identity = w.Holders[b.Value].Identity with { Position = B };
        w.FindOff = true;
        _h.Save(2);
        var holder = _h.Bundle(2, "instances/sword-mod")!["holders"]![0]!;
        Assert.True(holder["crowded"]!.GetValue<bool>());
        Assert.Equal(1u, holder["records"]![0]!["seen"]!.GetValue<uint>());
    }

    [Fact]
    public void InstanceJsonIsBuiltOnTheWriterFromTheCapturedGenerationNotLaterLiveObjects()
    {
        using var native = new FakeSavesTable();
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        var b = w.Chest(ChestTemplate, B);
        var item = w.Give(a, 0, Rec.Of(Rec.Sword));
        _h.Tag(item, 11);
        var value = _h.Get(item);
        var firstGame = w.SaveGame();
        var tick = Environment.CurrentManagedThreadId;
        var threads = new ConcurrentQueue<int>();
        InstanceStore.EncodingHook = () =>
        {
            var thread = Environment.CurrentManagedThreadId;
            threads.Enqueue(thread);
            if (thread != tick) Assert.True(_encode.Wait(TimeSpan.FromSeconds(30)), "error snapshot encoding was not released");
        };
        Store.Stage(1, SaveReason.Autosave, late: false, snapshot: true);
        value.Count = 22;
        w.Move(item, b, 3);
        var secondGame = w.SaveGame();
        _encode.Set();
        FakeSavesTable.WaitLikeTheWorldWrite(TimeSpan.FromSeconds(30));
        Store.Commit(1, 1001, SaveReason.Autosave);
        Written();
        _h.Save(2);
        Assert.NotEmpty(threads);
        Assert.DoesNotContain(tick, threads);
        Assert.Equal(DataMatch.Exact, _h.Restart(1, FakeInstanceWorld.Load(firstGame)));
        Assert.Equal(11, _h.Count(_h.World.At(_h.World.HolderAt(ChestTemplate, A), 0)));
        Assert.Equal(DataMatch.Exact, _h.Restart(2, FakeInstanceWorld.Load(secondGame)));
        Assert.Equal(22, _h.Count(_h.World.At(_h.World.HolderAt(ChestTemplate, B), 3)));
    }
}
