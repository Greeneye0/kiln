// SPDX-License-Identifier: MIT
extern alias kbuild;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// Exact 1/256-cell sampling through the production BuildWaterWorld.Sample -> Queries.WaterDepth seam, backed by the
// game's WaterInside float32/32.32 rule and water_level's 8-halving lower-bound search. Actors 94050-94059.
public sealed partial class WaterTests
{
    private sealed class ExactWaterBackend(IKilnBackend inner, nint table) : IKilnBackend
    {
        public string Version => inner.Version;
        public bool IsTickThread => inner.IsTickThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint version) => name == QueriesNative.Service ? table : inner.Service(name, version);
    }

    private sealed class ExactWaterWorld(Fake fake) : IWaterWorld
    {
        private readonly BuildWaterWorld _real = new();
        public VoxelGrid Grid => _real.Grid;
        public bool IsLoaded(CellBox box) => fake.IsLoaded(box);
        public Voxel[] Read(CellBox box) => fake.Read(box);
        public void Keep(CellBox box) => fake.Keep(box);
        public Task NextTick() => fake.NextTick();
        public string Check(CellBox box, WaterOptions options) => fake.Check(box, options);
        public (ushort[]? Units, string Reason) Sample(CellBox box)
        {
            if (fake.SampleRefusal?.Invoke(box) is { } refused) return (null, refused);
            if (fake.ReadBackFails && fake.Calls.Count > 0) return (null, "water could not be sampled after the write");
            return _real.Sample(box);
        }
    }

    private static Fake? _exactFake;
    private static bool _exactOvershotCellTop;
    private static int _exactOriginY;

    // Mirrors queries/WaterInside (server 27410843 0x8c8f40 / 0x8b90f0) and kq::water_level (0.25 m step, 8 halvings,
    // lower bound).
    private static bool GameWaterInside(double worldX, double worldY, double worldZ)
    {
        var fake = _exactFake!;
        var cx = (int)Math.Floor(worldX * 2.0);
        var cz = (int)Math.Floor(worldZ * 2.0);
        var posY = (long)Math.Round(worldY * 4294967296.0);
        var origY = (long)((float)_exactOriginY * 0.5f * 4294967296.0f);
        var relY = (float)(posY + origY) * (1.0f / 4294967296.0f);
        if (!(relY >= 0.0f)) return false;
        var simCellY = (int)(relY * 2.0f);
        var worldCellY = simCellY - _exactOriginY;
        var units = fake.Wet.GetValueOrDefault(new CellPos(cx, worldCellY, cz));
        var waterH = (units * (1.0f / 256.0f)) * 0.5f;
        var offset = relY - simCellY * 0.5f;
        return waterH > offset;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int ExactWaterQuery(ulong owner, QueriesNative.WaterRequest* req, QueriesNative.WaterResult* res)
    {
        const double step = 0.25;
        const int halvings = 8;
        var cellTop = (Math.Floor(req->At.Y * 2.0) + 1.0) * 0.5;
        if (req->At.Y + req->MaxRise >= cellTop) _exactOvershotCellTop = true;

        uint probes = 0;
        bool Ask(double rise)
        {
            probes++;
            return GameWaterInside(req->At.X, req->At.Y + rise, req->At.Z);
        }

        res->Ok = 1;
        res->Reason = default;
        if (!Ask(0))
        {
            res->Wet = res->Surface = 0;
            res->Depth = 0;
            res->Probes = probes;
            return QueriesNative.Ok;
        }
        res->Wet = 1;
        if (!(req->MaxRise > 0))
        {
            res->Surface = 0;
            res->Depth = 0;
            res->Probes = probes;
            return QueriesNative.Ok;
        }
        double wet = 0, dry = -1;
        while (wet < req->MaxRise)
        {
            var next = Math.Min(wet + step, req->MaxRise);
            if (!Ask(next)) { dry = next; break; }
            wet = next;
        }
        if (dry < 0)
        {
            res->Surface = 0;
            res->Depth = req->MaxRise;
            res->Probes = probes;
            return QueriesNative.Ok;
        }
        for (var i = 0; i < halvings; i++)
        {
            var mid = 0.5 * (wet + dry);
            if (Ask(mid)) wet = mid; else dry = mid;
        }
        res->Surface = 1;
        res->Depth = wet;
        res->Probes = probes;
        return QueriesNative.Ok;
    }

    private sealed unsafe class ExactWaterScope : IDisposable
    {
        private readonly IKilnBackend _previous;
        private readonly QueriesNative.TableWater* _table;
        internal readonly KilnHarness Kiln;
        internal readonly Fake Fake;

        internal ExactWaterScope(int originY = 0)
        {
            Kiln = Start(out Fake);
            Fake.ColumnRemove = true;
            _exactFake = Fake;
            _exactOvershotCellTop = false;
            _exactOriginY = originY;
            _table = (QueriesNative.TableWater*)NativeMemory.AllocZeroed((nuint)sizeof(QueriesNative.TableWater));
            _table->Base.Base.Header = new ServiceHeader { Size = (uint)sizeof(QueriesNative.TableWater), Version = QueriesNative.Version };
            _table->Water = &ExactWaterQuery;
            _previous = Backend.Current;
            Backend.Current = new ExactWaterBackend(_previous, (nint)_table);
            QueriesNative.Forget();
            Kiln.Run(() => Capabilities.Report(QueriesCaps.Water, CapabilityState.Available));
            Water.World = new ExactWaterWorld(Fake);
        }

        public void Dispose()
        {
            Backend.Current = _previous;
            QueriesNative.Forget();
            _exactFake = null;
            NativeMemory.Free(_table);
            Kiln.Dispose();
        }
    }

    [Fact]
    public async Task Column_reads_exact_units_from_1_to_256_and_stacked_cells_without_overshooting()
    {
        using var scope = new ExactWaterScope();
        var (kiln, f) = (scope.Kiln, scope.Fake);

        // Single cell across every amount 0..256 at both low (104) and high (1733, ~866.5 m) cells.
        foreach (var cellY in new[] { 104, 1733 })
        {
            for (var u = 0; u <= 256; u++)
            {
                f.Wet.Clear();
                if (u > 0) f.Wet[new(64, cellY, 64)] = (ushort)u;
                var col = kiln.Run(() => Water.Column(64, 64, cellY, cellY + 1));
                Assert.True(col.Ok, col.Reason);
                Assert.Equal((ushort)u, col.Units[0]);
            }
        }
        Assert.False(_exactOvershotCellTop, "BuildWaterWorld.Sample probed past the cell top");

        // Stacked cells [256, u] for every u in 0..256, plus non-full layers under wet cells above.
        for (var u = 0; u <= 256; u++)
        {
            f.Wet.Clear();
            f.Wet[new(64, 1733, 64)] = 256;
            if (u > 0) f.Wet[new(64, 1734, 64)] = (ushort)u;
            var col = kiln.Run(() => Water.Column(64, 64, 1733, 1735));
            Assert.True(col.Ok, col.Reason);
            Assert.Equal((ushort)256, col.Units[0]);
            Assert.Equal((ushort)u, col.Units[1]);
        }
        f.Wet.Clear();
        f.Wet[new(64, 1733, 64)] = 200;
        f.Wet[new(64, 1734, 64)] = 40;
        f.Wet[new(64, 1735, 64)] = 10;
        var falling = kiln.Run(() => Water.Column(64, 64, 1733, 1736));
        Assert.True(falling.Ok, falling.Reason);
        Assert.Equal([(ushort)200, (ushort)40, (ushort)10], falling.Units);

        // Pour -> Column round-trip for 1-unit film, tricky mid-values, 249, 255, 256, and stacked 2-cell pours.
        foreach (var units in new[] { 1, 2, 7, 128, 129, 193, 194, 249, 255, 256, 257, 449, 512 })
        {
            f.Wet.Clear();
            var pour = await kiln.Run(() => Water.Pour(new(32.25, 52.25, 32.25), units / 256.0, .25, new() { Journal = false, ColumnsPerStep = 1000 }));
            Assert.True(pour.Ok, pour.Reason);
            var col = kiln.Run(() => Water.Column(64, 64, 104, 106));
            Assert.True(col.Ok, col.Reason);
            Assert.Equal(units, col.Units[0] + col.Units[1]);
        }
    }

    [Fact]
    public async Task Pour_read_clear_and_repour_does_not_drift_over_ten_rounds()
    {
        using var scope = new ExactWaterScope();
        var (kiln, f) = (scope.Kiln, scope.Fake);
        var cellBox = new CellBox(64, 104, 64, 1, 2, 1);
        var pourAt = new WorldPosition(32.25, 52.25, 32.25);
        var opts = new WaterOptions { Journal = false, ColumnsPerStep = 1000 };

        foreach (var startUnits in new[] { 1, 2, 7, 128, 129, 193, 249, 255, 256, 257, 449, 512 })
        {
            f.Wet.Clear();
            var first = await kiln.Run(() => Water.Pour(pourAt, startUnits / 256.0, .25, opts));
            Assert.True(first.Ok, first.Reason);
            for (var round = 0; round < 10; round++)
            {
                var read = kiln.Run(() => Water.Column(64, 64, 104, 106));
                Assert.True(read.Ok, read.Reason);
                Assert.Equal(startUnits, read.Units[0] + read.Units[1]);
                var clear = await kiln.Run(() => Water.Clear(cellBox, opts));
                Assert.True(clear.Ok, clear.Reason);
                Assert.Equal(0, f.Wet.Values.Sum(v => (int)v));
                var repour = await kiln.Run(() => Water.Pour(pourAt, read.Cells, .25, opts));
                Assert.True(repour.Ok, repour.Reason);
            }
            var finalRead = kiln.Run(() => Water.Column(64, 64, 104, 106));
            Assert.True(finalRead.Ok, finalRead.Reason);
            Assert.Equal(startUnits, finalRead.Units[0] + finalRead.Units[1]);
        }
    }

    [Theory]
    [InlineData(1, 94051u)]
    [InlineData(2, 94052u)]
    public async Task Small_fills_2x2x1_and_2x2x2_have_zero_unknown_units_and_complete_undo(int height, uint actor)
    {
        using var scope = new ExactWaterScope();
        var (kiln, f) = (scope.Kiln, scope.Fake);
        var box = new CellBox(64, 1733, 64, 2, height, 2);
        var owner = $"player:{actor}";
        var expectedCells = 4.0 * height;

        var fill = await kiln.Run(() => Water.Fill(box, new() { Actor = new(actor), ColumnsPerStep = 16 }));
        Assert.True(fill.Ok, fill.Reason);
        Assert.Equal(expectedCells, fill.CellsAdded);
        Assert.False(_exactOvershotCellTop, "BuildWaterWorld.Sample probed past the cell top");
        var entry = kbuild::Kiln.Journal.Last(owner)!;
        Assert.Equal(0, entry.WaterUnknownUnits);

        var undo = (await kiln.Run(() => Build.Undo(owner)))!;
        Assert.True(undo.Complete, undo.Reason);
        Assert.Equal("", undo.Reason);
        Assert.Equal(expectedCells, undo.WaterRestored);
        Assert.Equal(0, undo.WaterMissing);
        Assert.Equal(0, f.Wet.Values.Sum(v => (int)v));

        var redo = (await kiln.Run(() => Build.Redo(owner)))!;
        Assert.True(redo.Complete, redo.Reason);
        Assert.Equal(expectedCells, redo.WaterRestored);
        Assert.Equal(0, redo.WaterMissing);
        for (var x = box.X; x < box.X + box.SizeX; x++)
        for (var z = box.Z; z < box.Z + box.SizeZ; z++)
        {
            var col = kiln.Run(() => Water.Column(x, z, box.Y, box.Y + box.SizeY));
            Assert.True(col.Ok, col.Reason);
            Assert.All(col.Units, u => Assert.Equal((ushort)256, u));
        }
    }

    [Fact]
    public async Task Small_fill_keeps_1_unit_film_and_still_flags_real_missing_or_unverified_water()
    {
        using var scope = new ExactWaterScope();
        var (kiln, f) = (scope.Kiln, scope.Fake);
        var box = new CellBox(64, 1733, 64, 2, 1, 2);

        // Pre-existing 1-unit film: Fill reads 1 (not 0), pours 255 per cell, zero unknown units, undo leaves exact 1.
        for (var x = box.X; x < box.X + 2; x++)
        for (var z = box.Z; z < box.Z + 2; z++) f.Wet[new(x, box.Y, z)] = 1;
        var filmFill = await kiln.Run(() => Water.Fill(box, new() { Actor = new(94053), ColumnsPerStep = 16 }));
        Assert.True(filmFill.Ok, filmFill.Reason);
        Assert.Equal(4 * 255 / 256.0, filmFill.CellsAdded);
        Assert.Equal(0, kbuild::Kiln.Journal.Last("player:94053")!.WaterUnknownUnits);
        var filmUndo = (await kiln.Run(() => Build.Undo("player:94053")))!;
        Assert.True(filmUndo.Complete, filmUndo.Reason);
        Assert.Equal(0, filmUndo.WaterMissing);
        for (var x = box.X; x < box.X + 2; x++)
        for (var z = box.Z; z < box.Z + 2; z++) Assert.Equal((ushort)1, f.Wet[new(x, box.Y, z)]);

        // Real water loss after a 2x2x1 fill: Complete must stay false.
        f.Wet.Clear();
        var fill = await kiln.Run(() => Water.Fill(box, new() { Actor = new(94054), ColumnsPerStep = 16 }));
        Assert.True(fill.Ok, fill.Reason);
        f.Wet[box.Min] = 0; // 1 full cell genuinely drained away
        var lostUndo = (await kiln.Run(() => Build.Undo("player:94054")))!;
        Assert.False(lostUndo.Complete);
        Assert.Equal(3.0, lostUndo.WaterRestored);
        Assert.Equal(1.0, lostUndo.WaterMissing);
        Assert.Contains("water", lostUndo.Reason);

        // Unverified after-sample still populates WaterUnknownUnits.
        f.Wet.Clear();
        f.Calls.Clear();
        f.ReadBackFails = true;
        var bad = await kiln.Run(() => Water.Fill(box with { SizeX = 1, SizeZ = 1 }, new() { Actor = new(94055) }));
        Assert.False(bad.Ok);
        Assert.Equal(256, kbuild::Kiln.Journal.Last("player:94055")!.WaterUnknownUnits);
        f.ReadBackFails = false;
        var badUndo = (await kiln.Run(() => Build.Undo("player:94055")))!;
        Assert.False(badUndo.Complete);
        Assert.Equal(1.0, badUndo.WaterMissing);
    }

    [Fact]
    public async Task Old_undo_records_made_with_lower_readings_still_undo_and_redo_cleanly()
    {
        using var scope = new ExactWaterScope();
        var (kiln, f) = (scope.Kiln, scope.Fake);
        var box = new CellBox(64, 1733, 64, 2, 1, 2);

        // 1) Old Clear record made when full cells sampled as 249 of 256: undo pours 249, redo draws all 249 without drift.
        kiln.Run(() =>
        {
            var oldClear = new JournalEntry(BuildEditKind.Water, "player:94056");
            for (var x = box.X; x < box.X + 2; x++)
            for (var z = box.Z; z < box.Z + 2; z++)
            {
                var p = new WaterPatch(new(x, box.Y, z, 1, 1, 1), [249], [0]) { Rules = [WaterRules.Default] };
                p.Credits[0] = -249;
                oldClear.AddWater(p);
            }
            kbuild::Kiln.Journal.Commit(oldClear, "old-clear");
        });
        var undoClear = (await kiln.Run(() => Build.Undo("player:94056")))!;
        Assert.True(undoClear.Complete, undoClear.Reason);
        Assert.Equal(4 * 249 / 256.0, undoClear.WaterRestored);
        Assert.Equal(0, undoClear.WaterMissing);
        for (var x = box.X; x < box.X + 2; x++)
        for (var z = box.Z; z < box.Z + 2; z++)
        {
            Assert.Equal((ushort)249, f.Wet[new(x, box.Y, z)]);
            Assert.Equal((ushort)249, kiln.Run(() => Water.Column(x, z, box.Y, box.Y + 1)).Units[0]);
        }
        var redoClear = (await kiln.Run(() => Build.Redo("player:94056")))!;
        Assert.True(redoClear.Complete, redoClear.Reason);
        Assert.Equal(4 * 249 / 256.0, redoClear.WaterRestored);
        Assert.Equal(0, redoClear.WaterMissing);
        Assert.Equal(0, f.Wet.Values.Sum(v => (int)v));

        // 2) Old Fill record made when full 256 cells sampled as 249 with 7 unknown units per column (28 total):
        // undo safely draws the 249 recorded units per cell, leaves 7, reports the recorded 28 unknown units, and redo puts 249 back.
        for (var x = box.X; x < box.X + 2; x++)
        for (var z = box.Z; z < box.Z + 2; z++) f.Wet[new(x, box.Y, z)] = 256;
        kiln.Run(() =>
        {
            var oldFill = new JournalEntry(BuildEditKind.Water, "player:94057") { WaterUnknownUnits = 28 };
            for (var x = box.X; x < box.X + 2; x++)
            for (var z = box.Z; z < box.Z + 2; z++)
            {
                var p = new WaterPatch(new(x, box.Y, z, 1, 1, 1), [0], [249]) { Rules = [WaterRules.Default] };
                p.Credits[0] = 249;
                oldFill.AddWater(p);
            }
            kbuild::Kiln.Journal.Commit(oldFill, "old-fill");
        });
        var undoFill = (await kiln.Run(() => Build.Undo("player:94057")))!;
        Assert.False(undoFill.Complete);
        Assert.Equal(4 * 249 / 256.0, undoFill.WaterRestored);
        Assert.Equal(28 / 256.0, undoFill.WaterMissing);
        for (var x = box.X; x < box.X + 2; x++)
        for (var z = box.Z; z < box.Z + 2; z++)
        {
            Assert.Equal((ushort)7, f.Wet[new(x, box.Y, z)]);
            Assert.Equal((ushort)7, kiln.Run(() => Water.Column(x, z, box.Y, box.Y + 1)).Units[0]);
        }
        var redoFill = (await kiln.Run(() => Build.Redo("player:94057")))!;
        Assert.True(redoFill.Complete, redoFill.Reason);
        Assert.Equal(4 * 249 / 256.0, redoFill.WaterRestored);
        for (var x = box.X; x < box.X + 2; x++)
        for (var z = box.Z; z < box.Z + 2; z++) Assert.Equal((ushort)256, f.Wet[new(x, box.Y, z)]);
    }
}
