// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

#pragma warning disable KILNX037 // the experimental glider turn is under test

/// <summary>A glider item with a wing of its own (item-blocks.md, "A glider's wing") over a made-up kiln.gamedata: GliderWing turns the wing the item
/// places, so it follows a mod's wing with nothing said about it. (What VisualOverride.Show(VisualSlot.Glider, item) spawns is the item's placed entity too:
/// native/services/visuals/tests/visuals_core_test.cpp, test_glider_spawn_simulation.) And a removed mod's glider is no placed thing that got lost.</summary>
public sealed unsafe class GliderWingFollowsItemTests : FakeTableTest
{
    private const uint Glider = 0x00c0ffee;
    private static readonly Guid Wing = new("7a1e0c55-3b52-5d0e-9d6e-0f4b8f2f9a01");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeFind(uint section, NativeStr key, GameDataNative.Entry* e)
    {
        if (key.ToString() != $"0x{Glider:x8}") return ContentNative.NotFound;
        *e = default;
        e->Size = (uint)sizeof(GameDataNative.Entry);
        e->Section = section;
        e->Id = Glider;
        return ContentNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGet(uint section, uint id, NativeStr path, ContentNative.Value* cur, ContentNative.Value* orig)
    {
        if (id != Glider || path.ToString() != "equipment.placedEntity") return ContentNative.NotFound;
        *cur = default;
        cur->Type = (uint)ContentValueType.Guid;
        Wing.TryWriteBytes(new Span<byte>(cur->Guid, 16));
        *orig = default;
        return ContentNative.Ok;
    }

    [Fact]
    public void GliderWing_turns_the_wing_the_item_places()
    {
        var gd = Alloc<GameDataNative.Table>();
        gd->Header = new ServiceHeader { Size = (uint)sizeof(GameDataNative.Table), Version = GameDataNative.Version };
        gd->Find = &FakeFind;
        gd->Get = &FakeGet;
        Serve(GameDataNative.Service, gd, typeof(Content), "_gd");
        Swap(typeof(Content), "_gdTried", false);

        var models = typeof(GliderWing).Assembly.GetType("Kiln.PlayerModels", throwOnError: true)!;
        var rowType = typeof(GliderWing).Assembly.GetType("Kiln.PlayerModelRow", throwOnError: true)!;
        var row = Activator.CreateInstance(rowType)!;   // place 0: the wing
        rowType.GetProperty("Item")!.SetValue(row, Glider);
        Assert.Equal(Wing, models.GetMethod("Model", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [row]));
    }

    [Theory]
    [InlineData("Tool_Glider_T1", false)]
    [InlineData("Tool_Glider_T4_REWARD", false)]
    [InlineData("Tool_Glider_Hangar", true)]
    [InlineData("Base_Item", true)]
    public void A_gliders_wing_is_not_a_placed_thing_that_gets_lost(string starter, bool placed)
    {
        var definition = $$$"""{"base":"{{{starter}}}","refs":{"equipment.placedEntity":"{{{Wing:D}}}"},"displayName":"Drake"}""";
        Assert.Equal(placed ? (Guid?)Wing : null, GameDataMissing.PlacedEntity(definition));
    }
}
