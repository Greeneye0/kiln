// SPDX-License-Identifier: MIT
// Late calls into Kiln.Assets (since 1.0): a mod that already unloaded registers nothing, and nothing is kept for it.
using Kiln.TestKit;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class AssetsLateCallTests : KilnTest
{
    private readonly AssetsState _state = new();
    private readonly FakeServiceRegistration _service;

    public AssetsLateCallTests()
    {
        AssetsFake.Unit = _state;
        _service = new(Backend.Tables, "kiln.assets", AssetsTable.Create());
        ResetAssets();
    }

    public override void Dispose()
    {
        try { base.Dispose(); }
        finally
        {
            ResetAssets();
            _service.Dispose();
            AssetsFake.Unit = null;
        }
    }

    private static void ResetAssets() =>
        typeof(Assets).GetField("_table", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.SetValue(null, null);

    internal static class ModCode
    {
        // every member that works on what its caller registered: the fake table answers most of these "unavailable", so a
        // call that reaches it throws
        public static void CallAll()
        {
            var key = new AssetKey(Guid.NewGuid(), 1u, 0);
            Assets.RegisterIcon(Guid.NewGuid(), new byte[4]);
            Assets.RegisterIcon(Guid.NewGuid(), "icon.png");
            Assets.RemoveIcon(Guid.NewGuid());
            Assets.Register(key, new byte[4]);
            Assets.Override(key, new byte[4]);
            Assets.RemoveResource(key);
            Assets.AddBlob(new byte[4]);
            Assets.OverrideBlob(new ContentHash(4, 1, 2, 3), new byte[4]);
            Assets.RemoveBlob(new ContentHash(4, 1, 2, 3));
            Assets.ListBlobs();
            Assets.OverrideTexture(key, new byte[4]);
            Assets.LoadManifest(".");
            using var opened = Assets.OpenBlobCatalog().Snapshot;
        }
    }

    private (int, int, int) Held() => (_state.Ledger.Count, _state.Handles.Count, Assets.ListAllBlobs().Count);

    [Fact]
    public void A_late_call_registers_nothing_and_throws_nothing()
    {
        LateCalls.LateCall(NewMod("late-assets"), ModCode.CallAll, Held);
    }

    [Fact]
    public void A_late_call_keeps_nothing_of_the_mod()
    {
        var left = LateCalls.FromModCode(() => HostAccess.CreateContext(new ModInfo("kept-assets", "kept-assets", "1.0.0", Root), 0x71, Root),
            typeof(ModCode), nameof(ModCode.CallAll));
        Assert.True(LateCalls.Collected(left));
    }

    [Fact]
    public void A_late_call_answers_nothing_done()
    {
        var mod = NewMod("late-answers");
        mod.Retire();
        As(mod, () =>
        {
            Assert.Equal(default, Assets.AddBlob(new byte[4]));
            Assert.Empty(Assets.ListBlobs());
            Assert.Equal("", Assets.LoadManifest("."));
            var opened = Assets.OpenBlobCatalog();
            Assert.False(opened.Ok);
            Assert.Null(opened.Snapshot);
            return 0;
        });
    }

    // the refusals a live mod's call gets still come first for the retired instance
    [Fact]
    public void The_retired_instance_keeps_the_argument_refusals()
    {
        var mod = NewMod("late-refusals");
        mod.Retire();
        As(mod, () =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => Assets.OpenBlobCatalog((BlobCatalogMode)7));
            Assert.Throws<ArgumentNullException>(() => Assets.OverrideWaterTexture(WaterTextureSlot.Caustics, null!));
            return 0;
        });
    }
}
