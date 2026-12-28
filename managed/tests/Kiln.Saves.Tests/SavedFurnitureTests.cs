// SPDX-License-Identifier: MIT
// What Kiln.Saves hands kiln.saves about furniture that holds items (kiln.internal.saves.furniture v1), over a stand-in of the native table. What kiln.saves
// does with it is native/services/saves/tests.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln;

[Collection("instance data")]  // the process-wide table
public sealed unsafe class SavedFurnitureTests
{
    private static readonly Guid Cabinet = Guid.NewGuid(), Box = Guid.NewGuid();
    private static readonly SavedFurniture Pantry = new(Cabinet, 7, 48, [(1, [9]), (2, []), (3, [48, 0, 5])], 2, 1, 0, 0, "Pantry");

    [Fact]
    public void The_layout_is_the_native_one()
    {
        // saves_furniture_internal.h asserts the same sizes
        Assert.Equal((16, 64, 20, 48, 48), (sizeof(SavesFurnitureNative.Part), sizeof(SavesFurnitureNative.Piece), sizeof(SavesFurnitureNative.Box),
            sizeof(SavesFurnitureNative.Status), sizeof(SavesFurnitureNative.Api)));
        Assert.Equal(56, (int)Marshal.OffsetOf<SavesFurnitureNative.Piece>(nameof(SavesFurnitureNative.Piece.Title)));
    }

    [Fact]
    public void Every_piece_goes_over_with_its_parts_and_the_boxes()
    {
        using var table = new FakeSavesTable(furniture: true);
        Assert.Null(SavesFurnitureNative.Set([Pantry, Pantry with { Item = 8, Title = null }], [(Box, 56)]));
        Assert.Equal(["7 48 2.1 0.0 name parts 1:09 2: 3:300005", "8 48 2.1 0.0 - parts 1:09 2: 3:300005"], FakeSavesTable.Furniture);
        Assert.Equal((Cabinet, Box, 56), FakeSavesTable.FurnitureBox);
        SavesFurnitureNative.Track(2000, true);
        SavesFurnitureNative.Track(2001, true);
        SavesFurnitureNative.Track(2000, false);
        Assert.Equal([2001u], FakeSavesTable.FurnitureTracked);
        Assert.Equal(new SavedFurnitureStatus(1, 2, 3, 4, 5, 6), SavesFurnitureNative.Read());
        Assert.Null(SavesFurnitureNative.Off());
    }

    [Fact]
    public void A_refused_watch_is_reported_to_the_caller()
    {
        using var table = new FakeSavesTable(furniture: true);
        FakeSavesTable.FurnitureWhy = "stopped";
        Assert.False(SavesFurnitureNative.Track(2000, true));
    }

    [Fact]
    public void A_refusal_is_said_in_words()
    {
        using var table = new FakeSavesTable(furniture: true);
        FakeSavesTable.FurnitureWhy = "this game build's save code is another one";
        Assert.Equal(FakeSavesTable.FurnitureWhy, SavesFurnitureNative.Set([Pantry], [(Box, 56)]));
        Assert.Equal(FakeSavesTable.FurnitureWhy, SavesFurnitureNative.Off());
        Assert.Empty(FakeSavesTable.Furniture);
    }

    [Fact]
    public void A_kiln_saves_without_the_table_keeps_nothing_and_says_so()
    {
        using var table = new FakeSavesTable();
        Assert.Equal(SavesFurnitureNative.TooOld, SavesFurnitureNative.Set([Pantry], [(Box, 56)]));
        Assert.Null(SavesFurnitureNative.Set([], []));  // nothing to keep: nothing is missing
        Assert.Equal(SavesFurnitureNative.TooOld, SavesFurnitureNative.Off());
        Assert.Null(SavesFurnitureNative.Read());
        SavesFurnitureNative.Track(2000, true);
    }

    [Theory]
    [InlineData(null, 0ul)]
    [InlineData("", 0ul)]
    [InlineData("Kiln Lab Ores", 0x6b14f1f1dc987e89ul)]  // as the game had it in a lab (docs/re/items.md, 14)
    public void A_name_is_known_by_the_games_own_hash(string? name, ulong id) => Assert.Equal(id, SavesFurnitureNative.NameId(name));
}
