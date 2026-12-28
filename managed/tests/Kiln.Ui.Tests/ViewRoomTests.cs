// SPDX-License-Identifier: MIT
// Room for a second view of the world in C# (1.0): Render.ViewRoom over a fake kiln.render table, the ABI's layout, a table
// without the tail and a call that fails.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;
using Kiln;
using FakeUi = Kiln.FakeUi;

namespace ViewRoomTestSuite;

[Collection(FakeUi.UiSerial.Name)]
public sealed unsafe class ViewRoomTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private static RenderNative.TableViewRoom* _table;
    private static RenderNative.Views _answer;
    private static int _result;

    private sealed class RoomBackend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => name == RenderNative.Service ? (nint)_table : 0;
        public ulong OwnerCreate(string id) => 99;
    }

    private static ref RenderNative.Table Head => ref *(RenderNative.Table*)_table;

    public ViewRoomTests()
    {
        _table = (RenderNative.TableViewRoom*)NativeMemory.AllocZeroed((nuint)sizeof(RenderNative.TableViewRoom));
        Head.Header = new() { Size = (uint)sizeof(RenderNative.TableViewRoom), Version = 9 };
        _table->ViewRoom = &Answer;
        _result = 0;
        _answer = default;
        Backend.Current = new RoomBackend();
        RenderNative.ResetForTests();
        UiNative.ResetForTests();
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        RenderNative.ResetForTests();
        UiNative.ResetForTests();
        NativeMemory.Free(_table);
        _table = null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Answer(RenderNative.Views* o)
    {
        if (o->Size < (uint)sizeof(RenderNative.Views)) return 1;
        if (_result != 0) return _result;
        *o = _answer;
        o->Size = (uint)sizeof(RenderNative.Views);
        return 0;
    }

    [Fact]
    public void TheLayoutsMatchKilnRenderH()
    {
        Assert.Equal(288, sizeof(RenderNative.Views));
        Assert.Equal(256, (int)Marshal.OffsetOf<RenderNative.Views>(nameof(RenderNative.Views.TerrainBytes)));
        Assert.Equal(56, (int)Marshal.OffsetOf<RenderNative.Views>(nameof(RenderNative.Views.Detail)));
        Assert.Equal(576, sizeof(RenderNative.TableViewRoom));
        Assert.Equal(568, (int)((byte*)&_table->ViewRoom - (byte*)_table));
    }

    [Fact]
    public void ReadsWhatTheGameHasRoomFor()
    {
        _answer = new()
        {
            State = 2, Requested = 1, NextStart = 1, Room = 1, Held = 1, Previews = 2, Scenes = 5, Queues = 48, QueuesUsed = 29,
            DrawnLimit = 4, Fog = 1, TerrainBytes = 5ul << 30, MovedBytes = 3000, TerrainBlocks = 12, Moved = 2, Empty = 1, Holds = 1,
        };
        var r = Render.ViewRoom;
        Assert.Equal((ViewRoomState.Ready, ViewRoomReason.None, ""), (r.State, r.Reason, r.Detail));
        Assert.Equal((1, 1, 1, 1, 2, 5), (r.Requested, r.NextStart, r.Room, r.Views, r.Previews, r.Scenes));
        Assert.Equal((48, 29, 5, true), (r.TaskQueues, r.TaskQueuesInUse, r.ViewsPerFrame, r.FogRoom));
        Assert.Equal((5L << 30, 3000L, 2, 1), (r.TerrainBytes, r.MovedBytes, r.MovedRequests, r.FailedRequests));
        Assert.Equal("Ready", r.DisplayName);
    }

    [Fact]
    public void SaysWhyThereIsNone()
    {
        _answer = new() { State = 3, Reason = 7, Requested = 1, NextStart = 1 };
        var text = "the game draws no further view"u8;
        fixed (RenderNative.Views* a = &_answer)
            for (var i = 0; i < text.Length; ++i) a->Detail[i] = text[i];
        var r = Render.ViewRoom;
        Assert.Equal((ViewRoomState.Off, ViewRoomReason.DrawLimit, 0), (r.State, r.Reason, r.ViewsPerFrame));
        Assert.Equal("the game draws no further view", r.Detail);
        Assert.Equal("Off (DrawLimit)", r.DisplayName);
    }

    [Theory]
    [InlineData(false, 568u, 0)]  // a kiln.render without the tail
    [InlineData(true, 576u, 0)]   // the tail is empty
    [InlineData(false, 576u, 1)]  // the call fails
    public void NeverThrowsWithoutIt(bool empty, uint size, int result)
    {
        Head.Header.Size = size;
        if (empty) _table->ViewRoom = null;
        _result = result;
        var r = Render.ViewRoom;
        Assert.Equal((ViewRoomState.Off, ViewRoomReason.Unsupported, 0), (r.State, r.Reason, r.Room));
        Assert.NotEmpty(r.Detail);
    }
}
