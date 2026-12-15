// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace TerrainTests;

public sealed partial class WaterTests
{
    private sealed class LakeBackend(IKilnBackend inner, nint table) : IKilnBackend
    {
        public string Version => inner.Version;
        public bool IsTickThread => inner.IsTickThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint version) => name == QueriesNative.Service ? table : inner.Service(name, version);
    }

    private static int lakeCalls, listCalls;
    private static uint lakeCount;
    private static bool shrinkLakeList, duplicateId17, corruptLakeRow;
    private static int listReturnCode, setReturnCode;
    private static QueriesNative.Lake changedLake;
    private static QueriesNative.LakeRequest lastLakeRequest;
    private static unsafe QueriesNative.Lake LakeRow(uint id) => new()
    {
        Size = (uint)sizeof(QueriesNative.Lake), Id = id, Columns = 10, AverageY = 52.5,
        Min = new(new(32, 51, 32)), Max = new(new(35, 53, 36)),
    };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int ReadLakeRows(ulong owner, QueriesNative.Lake* rows, uint capacity, QueriesNative.LakeListResult* result)
    {
        ++listCalls;
        if (listReturnCode != QueriesNative.Ok) return listReturnCode;
        if (result->Size != sizeof(QueriesNative.LakeListResult)) return QueriesNative.InvalidArgument;
        result->Ok = 1;
        result->Written = Math.Min(lakeCount, capacity);
        result->Total = lakeCount;
        if (shrinkLakeList) --lakeCount;
        for (var i = 0u; i < result->Written; ++i)
        {
            if (duplicateId17 && i == 0)
            {
                var other = LakeRow(17);
                other.Columns = 99;
                rows[i] = other;
            }
            else
            {
                rows[i] = changedLake.Id == i + 1 ? changedLake : LakeRow(i + 1);
            }
        }
        if (corruptLakeRow && result->Written > 0) rows[0].Min = new(new(double.NaN, 51, 32));
        return QueriesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int ChangeLake(ulong owner, QueriesNative.LakeRequest* request, QueriesNative.LakeSetResult* result)
    {
        ++lakeCalls;
        lastLakeRequest = *request;
        if (setReturnCode != QueriesNative.Ok) return setReturnCode;
        if (result->Size != sizeof(QueriesNative.LakeSetResult) || request->Size != sizeof(QueriesNative.LakeRequest))
            return QueriesNative.InvalidArgument;
        result->Ok = 1;
        result->Lake = LakeRow(request->Id);
        result->Lake.Keep = request->Flags;
        result->Lake.TargetY = request->SurfaceY;
        changedLake = result->Lake;
        return QueriesNative.Ok;
    }

    [Fact]
    public unsafe void Lake_slots_are_optional_and_edits_recheck_the_current_tick_and_full_protected_box()
    {
        Assert.Equal(216, sizeof(QueriesNative.LakeTail));
        Assert.Equal(88, sizeof(QueriesNative.Lake));
        Assert.Equal(40, sizeof(QueriesNative.LakeListResult));
        Assert.Equal(24, sizeof(QueriesNative.LakeRequest));
        Assert.Equal(120, sizeof(QueriesNative.LakeSetResult));
        Assert.Equal(200, Marshal.OffsetOf<QueriesNative.LakeTail>("List").ToInt32());
        Assert.Equal(208, Marshal.OffsetOf<QueriesNative.LakeTail>("Set").ToInt32());
        using var kiln = Start(out var world);
        var previous = Backend.Current;
        var table = new QueriesNative.LakeTail { List = &ReadLakeRows, Set = &ChangeLake };
        var prefix = (QueriesNative.Table*)&table;
        prefix->Header = new() { Size = 200, Version = QueriesNative.Version };
        lakeCalls = listCalls = 0;
        changedLake = default;
        shrinkLakeList = duplicateId17 = corruptLakeRow = false;
        listReturnCode = setReturnCode = QueriesNative.Ok;
        try
        {
            Backend.Current = new LakeBackend(previous, (nint)prefix);
            QueriesNative.Forget();
            kiln.Run(() => Capabilities.Report("queries.water_lakes", CapabilityState.Available));
            Assert.False(kiln.Run(() => Water.LakesAvailable));
            Assert.False(kiln.Run(Water.Lakes).Ok);
            prefix->Header.Size = 216;
            table.Set = null;
            Assert.False(kiln.Run(() => Water.LakesAvailable));
            table.Set = &ChangeLake;
            Assert.True(kiln.Run(() => Water.LakesAvailable));
            lakeCount = 17;
            var list = kiln.Run(Water.Lakes);
            Assert.True(list.Ok, list.Reason);
            Assert.Equal(2, listCalls);
            Assert.Equal(17, list.Lakes.Count);
            var lake = list.Lakes[^1];
            Assert.Equal(17u, lake.Id);
            Assert.Equal(52.5, lake.AverageSurfaceY);
            Assert.Null(lake.KeepHeightY);
            Assert.NotEmpty(lake.DisplayName);
            Assert.Throws<ArgumentOutOfRangeException>(() => kiln.Run(() => Water.SetLakeLevel(lake, double.NaN)));
            Assert.Throws<ArgumentOutOfRangeException>(() => kiln.Run(() => Water.ReleaseLakeLevel(lake, BuildFlags.GameSave)));
            Assert.False(kiln.Run(() => Water.SetLakeLevel(lake, 51)).Ok);
            world.CheckWith = (box, options) =>
            {
                Assert.Equal(new CellBox(64, 102, 64, 6, 10, 8), box);
                Assert.Equal(BuildFlags.RespectZones, options.Flags);
                Assert.Equal(new EntityId(502), options.Actor);
                return "protected";
            };
            Assert.Equal("protected", kiln.Run(() => Water.SetLakeLevel(lake, 55.75, BuildFlags.RespectZones, new(502))).Reason);
            Assert.Equal(0, lakeCalls);
            world.CheckWith = null;
            var change = kiln.Run(() => Water.SetLakeLevel(lake, 55.75));
            Assert.True(change.Ok, change.Reason);
            Assert.Equal(55.75, change.Lake!.KeepHeightY);
            Assert.Equal((17u, 1u, 55.75), (lastLakeRequest.Id, lastLakeRequest.Flags, lastLakeRequest.SurfaceY));
            // The original snapshot no longer spans the current target, even within this tick.
            Assert.Equal("StaleLake", kiln.Run(() => Water.ReleaseLakeLevel(lake)).Reason);
            Assert.Equal(1, lakeCalls);
            var released = kiln.Run(() => Water.ReleaseLakeLevel(change.Lake!));
            Assert.True(released.Ok, released.Reason);
            Assert.Null(released.Lake!.KeepHeightY);
            Assert.Equal(0u, lastLakeRequest.Flags);
            Assert.Equal(0, world.Keeps);
            kiln.Step(1);
            Assert.Equal("StaleLake", kiln.Run(() => Water.SetLakeLevel(lake, 52)).Reason);
            Assert.Equal(2, lakeCalls);
            lakeCount = 0;
            var empty = kiln.Run(Water.Lakes);
            Assert.True(empty.Ok, empty.Reason);
            Assert.Empty(empty.Lakes);
            lakeCount = 17;
            shrinkLakeList = true;
            Assert.Equal("IncompleteLakeList", kiln.Run(Water.Lakes).Reason);
            shrinkLakeList = false;
            lakeCount = uint.MaxValue;
            Assert.Equal("IncompleteLakeList", kiln.Run(Water.Lakes).Reason);

            // Red-to-green regressions:
            // 1. Corrupt native row (NaN bounds) refused as InvalidLakeRecord
            lakeCount = 1;
            corruptLakeRow = true;
            Assert.Equal("InvalidLakeRecord", kiln.Run(Water.Lakes).Reason);
            corruptLakeRow = false;

            // 2. Duplicate lake id with another first match reports AmbiguousLake, not StaleLake
            lakeCount = 17;
            changedLake = default;
            var fresh = kiln.Run(Water.Lakes);
            Assert.True(fresh.Ok, fresh.Reason);
            var fresh17 = fresh.Lakes[^1];
            duplicateId17 = true;
            Assert.Equal("AmbiguousLake", kiln.Run(() => Water.SetLakeLevel(fresh17, 55.0)).Reason);
            duplicateId17 = false;

            // 3. InvalidArgument on list or release reports InvalidLakeRequest, not InvalidLakeHeight
            listReturnCode = QueriesNative.InvalidArgument;
            Assert.Equal("InvalidLakeRequest", kiln.Run(Water.Lakes).Reason);
            listReturnCode = QueriesNative.Ok;
            setReturnCode = QueriesNative.InvalidArgument;
            Assert.Equal("InvalidLakeRequest", kiln.Run(() => Water.ReleaseLakeLevel(fresh17)).Reason);
            setReturnCode = QueriesNative.Ok;

            // 4. Server stopping phase refuses lake reads and writes even within the same tick/session
            var savedPhase = Lifecycle.Phase;
            try
            {
                Lifecycle.Phase = ServerPhase.Stopping;
                var beforeStopCalls = lakeCalls;
                Assert.Equal("WorldNotReady", kiln.Run(Water.Lakes).Reason);
                Assert.Equal("WorldNotReady", kiln.Run(() => Water.SetLakeLevel(fresh17, 55.0)).Reason);
                Assert.Equal(beforeStopCalls, lakeCalls);
            }
            finally { Lifecycle.Phase = savedPhase; }
        }
        finally
        {
            duplicateId17 = corruptLakeRow = shrinkLakeList = false;
            listReturnCode = setReturnCode = QueriesNative.Ok;
            Backend.Current = previous; QueriesNative.Forget();
        }
    }
}
