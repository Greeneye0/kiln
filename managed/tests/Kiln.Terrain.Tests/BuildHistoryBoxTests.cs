// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// Since 1.0 a history entry says which boxes it covers (JournalInfo.Box / Boxes), and an undo or redo event names the
// entry it reversed (BuildEditEvent.ReversedId) with a box round all it wrote.
[Collection(nameof(BuildGuardTests))]
public sealed class BuildHistoryBoxTests
{
    // actors 95300-95399: Build's history lives for the process
    private static BuildOptions As(uint actor) => new() { Actor = new EntityId(actor) };

    private static readonly CellBox A = new(64, 104, 64, 4, 2, 2);
    private static readonly CellBox B = new(96, 104, 64, 2, 1, 1);
    private static readonly WorldPosition Placed = new(60.25, 52.25, 60.25), Taken = new(70.25, 52.25, 70.25);
    private static readonly CellBox PlacedCell = new(120, 104, 120, 1, 1, 1), TakenCell = new(140, 104, 140, 1, 1, 1);

    private static KilnHarness Start()
    {
        FakeBuildTable.Use();
        var kiln = new KilnHarness();
        kiln.Step(2);
        FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { MinimumTicksPerSecond = 0 }));
        return kiln;
    }

    private static Voxel[] Of(CellBox box, byte material) => Enumerable.Repeat(Voxel.Of(material), (int)box.Count).ToArray();

    private static JournalInfo Newest(uint actor) => Build.History($"player:{actor}")[0];

    private static CellBox Round(params CellBox[] boxes) => boxes.Aggregate(BoxSet.Join);

    private static IEnumerable<CellBox> InOrder(IEnumerable<CellBox> boxes) => boxes.OrderBy(b => b.X).ThenBy(b => b.Y).ThenBy(b => b.Z);

    // One entry of the actor: cells at A and B, a prop placed at Placed and a prop removed from Taken.
    private static long Entry(KilnHarness kiln, uint actor)
    {
        var taken = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), Taken, options: new BuildOptions { Journal = false }));
        return kiln.Run(() =>
        {
            using var tx = Build.BeginTransaction(As(actor));
            Build.Write(A, Of(A, 2), tx.Options);
            Build.Write(B, Of(B, 3), tx.Options);
            Build.PlaceProp(Guid.NewGuid(), Placed, options: tx.Options);
            Assert.True(Build.RemoveProp(taken, tx.Options));
            return tx.Commit();
        });
    }

    [Fact]
    public void An_entry_covers_its_cells_and_the_cell_of_each_prop_and_nothing_between()
    {
        using var kiln = Start();
        Entry(kiln, 95301);
        var info = Newest(95301);
        Assert.Equal(InOrder([A, B, PlacedCell, TakenCell]), InOrder(info.Boxes));
        Assert.Equal(Round(A, B, PlacedCell, TakenCell), info.Box);
        Assert.Equal(info, Newest(95301));  // the list is kept with the entry, not made anew at each look
    }

    [Fact]
    public void Only_the_cells_an_edit_changed_are_covered()
    {
        using var kiln = Start();
        kiln.Run(() => Build.Write(A, Of(A, 2), As(95302)));
        var cells = Of(A, 2);
        cells[A.Index(1, 0, 0)] = Voxel.Of(5);
        cells[A.Index(2, 0, 0)] = Voxel.Of(5);
        kiln.Run(() => Build.Write(A, cells, As(95303)));
        var two = new CellBox(A.X + 1, A.Y, A.Z, 2, 1, 1);
        Assert.Equal([two], Newest(95303).Boxes);
        Assert.Equal(two, Newest(95303).Box);
    }

    [Fact]
    public void An_entry_with_no_place_in_the_world_has_no_box()
    {
        using var kiln = Start();
        var prop = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), Placed, options: new BuildOptions { Journal = false }));
        kiln.Run(() =>
        {
            var options = As(95304);
            JournalStates.Record(options, JournalStates.Begin(options), new MemStatePatch(prop, null, "locked", false), "state only");
        });
        var info = Newest(95304);
        Assert.Null(info.Box);
        Assert.Empty(info.Boxes);
    }

    [Fact]
    public void Many_scattered_parts_are_joined_into_a_bounded_list_that_still_covers_them_all()
    {
        using var kiln = Start();
        kiln.Run(() =>
        {
            using var tx = Build.BeginTransaction(As(95305));
            for (var i = 0; i < 200; i++) Build.Write(new CellBox(64 + 2 * i, 104, 64, 1, 1, 1), [Voxel.Of(2)], tx.Options);
        });
        var info = Newest(95305);
        Assert.InRange(info.Boxes.Count, 2, 64);
        for (var i = 0; i < 200; i++)
            Assert.Contains(info.Boxes, b => b.Contains(new CellPos(64 + 2 * i, 104, 64)));
        Assert.Equal(new CellBox(64, 104, 64, 399, 1, 1), info.Box);
        Assert.All(info.Boxes, b => Assert.True(b.SizeY == 1 && b.SizeZ == 1));
    }

    [Fact]
    public async Task An_undo_and_a_redo_name_their_entry_and_cover_what_they_wrote()
    {
        using var kiln = Start();
        var edits = new List<BuildEditEvent>();
        using var listener = kiln.Run(() => Events.On<BuildEditEvent>(edits.Add));
        var id = Entry(kiln, 95306);
        Assert.All(edits, e => Assert.Equal(0, e.ReversedId));
        // changed since: the undo leaves B alone, and covers only what it wrote
        kiln.Run(() => Build.Write(B, Of(B, 7), new BuildOptions { Journal = false }));
        edits.Clear();

        var undo = (await kiln.Run(() => Build.Undo("player:95306")))!;

        Assert.Equal(2, undo.CellsKept);
        var reversed = Assert.Single(edits, e => e.Kind == BuildEditKind.Undo);
        Assert.Equal((id, 0L), (reversed.ReversedId, reversed.JournalId));
        Assert.Equal(Round(A, PlacedCell, TakenCell), reversed.Box);
        var redone = Build.RedoHistory("player:95306")[0];
        Assert.Equal(id, redone.Id);
        Assert.Equal(InOrder([A, PlacedCell, TakenCell]), InOrder(redone.Boxes));
        edits.Clear();

        await kiln.Run(() => Build.Redo("player:95306"));

        var again = Assert.Single(edits, e => e.Kind == BuildEditKind.Redo);
        Assert.Equal((id, 0L), (again.ReversedId, again.JournalId));
        Assert.Equal(Round(A, PlacedCell, TakenCell), again.Box);
        Assert.Equal(InOrder([A, PlacedCell, TakenCell]), InOrder(Newest(95306).Boxes));
    }

    [Fact]
    public void A_placed_prop_the_entry_forgot_is_not_covered()
    {
        using var kiln = Start();
        kiln.Run(() =>
        {
            using var tx = Build.BeginTransaction(As(95307));
            Build.Write(A, Of(A, 2), tx.Options);
            var prop = Build.PlaceProp(Guid.NewGuid(), Placed, options: tx.Options);
            Assert.True(Build.RemoveProp(prop, new BuildOptions { Journal = false }));
        });
        Assert.Equal([A], Newest(95307).Boxes);
    }
}
