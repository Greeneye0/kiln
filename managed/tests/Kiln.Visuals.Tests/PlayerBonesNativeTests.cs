// SPDX-License-Identifier: MIT
// PlayerBonesNative against a fake kiln.internal.bone_layer table: the layouts of kiln_bone_layer.h, and which files and
// rows reach native.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed unsafe class PlayerBonesNativeTests : IDisposable
{
    // what the fake native side was given
    private static readonly List<(uint Clip, uint Set, string Bytes, string Name)[]> ClipCalls = [];
    private static readonly List<PlayerBonesNative.ClipRow> Playing = [];
    private static readonly List<PlayerBonesNative.TurnRow> Turns = [];
    private static readonly List<PlayerBonesNative.SizeRow> Sizes = [];
    private static readonly List<(float Height, int Bones)> Shown = [];
    private static uint _entity;

    private readonly PlayerBonesNative.Table* _table;
    private readonly FakeBoneHost _host = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("kiln-player-bones").FullName;

    public PlayerBonesNativeTests()
    {
        BoneRuntime.Reset(_host);
        ClipCalls.Clear();
        Playing.Clear();
        Turns.Clear();
        Sizes.Clear();
        Shown.Clear();
        _entity = 0;
        _table = (PlayerBonesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(PlayerBonesNative.Table));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(PlayerBonesNative.Table), Version = PlayerBonesNative.Version };
        _table->Clips = &SetClips;
        _table->Playing = &SetPlaying;
        _table->Turns = &SetTurns;
        _table->Drawn = &DrawnOf;
        _table->Proportions = &SetSizes;
        _table->Preview = &ShowPreview;
    }

    public void Dispose()
    {
        BoneRuntime.Reset();
        NativeMemory.Free(_table);
        Directory.Delete(_folder, recursive: true);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetClips(ulong owner, PlayerBonesNative.FileRow* files, uint count, uint rowSize)
    {
        var given = new (uint, uint, string, string)[count];
        for (var i = 0; i < count; i++)
        {
            var f = (PlayerBonesNative.FileRow*)((byte*)files + i * rowSize);
            given[i] = (f->Clip, f->Set, System.Text.Encoding.UTF8.GetString(f->Bytes, (int)f->Size),
                System.Text.Encoding.UTF8.GetString(f->Name, (int)f->NameLength));
        }
        ClipCalls.Add(given);
        return PlayerBonesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetPlaying(ulong owner, uint entity, PlayerBonesNative.ClipRow* rows, uint count, uint rowSize)
    {
        _entity = entity;
        Playing.Clear();
        for (var i = 0; i < count; i++) Playing.Add(*(PlayerBonesNative.ClipRow*)((byte*)rows + i * rowSize));
        return PlayerBonesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetTurns(ulong owner, uint entity, PlayerBonesNative.TurnRow* rows, uint count, uint rowSize)
    {
        _entity = entity;
        Turns.Clear();
        for (var i = 0; i < count; i++) Turns.Add(*(PlayerBonesNative.TurnRow*)((byte*)rows + i * rowSize));
        return Turns.Any(r => r.Offset.X > 1000) ? 1 : PlayerBonesNative.Ok;  // KILN_ERR_INVALID_ARGUMENT
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetSizes(ulong owner, uint entity, PlayerBonesNative.SizeRow* rows, uint count, uint rowSize)
    {
        _entity = entity;
        Sizes.Clear();
        for (var i = 0; i < count; i++) Sizes.Add(*(PlayerBonesNative.SizeRow*)((byte*)rows + i * rowSize));
        return PlayerBonesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ShowPreview(ulong owner, float height, PlayerBonesNative.SizeRow* rows, uint count, uint rowSize)
    {
        Sizes.Clear();
        for (var i = 0; i < count; i++) Sizes.Add(*(PlayerBonesNative.SizeRow*)((byte*)rows + i * rowSize));
        Shown.Add((height, (int)count));
        return PlayerBonesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DrawnOf(uint entity, uint joint, PlayerBonesNative.DrawnRow* row)
    {
        if (joint != 20) return -1;
        row->X = 1000.5;
        row->Y = entity;
        row->Z = -2;
        row->Rotation = new Quaternion(0, 0, 0, 1);
        row->LocalPosition = new Vector3(1, 2, 3);
        row->LocalRotation = new Quaternion(1, 0, 0, 0);
        row->LocalScale = new Vector3(4, 5, 6);
        return PlayerBonesNative.Ok;
    }

    private string File(string name, string content)
    {
        var path = Path.Combine(_folder, name);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void LayoutsAreTheAbis()
    {
        Assert.Equal(40, sizeof(PlayerBonesNative.FileRow));
        Assert.Equal(24, (int)Marshal.OffsetOf<PlayerBonesNative.FileRow>(nameof(PlayerBonesNative.FileRow.Name)));
        Assert.Equal(48, sizeof(PlayerBonesNative.ClipRow));
        Assert.Equal(56, sizeof(PlayerBonesNative.TurnRow));
        Assert.Equal(12, sizeof(PlayerBonesNative.SizeRow));
        Assert.Equal(80, sizeof(PlayerBonesNative.DrawnRow));
        Assert.Equal(72, sizeof(PlayerBonesNative.Table));
        Assert.Equal(56, (int)Marshal.OffsetOf<PlayerBonesNative.Table>(nameof(PlayerBonesNative.Table.Silhouette)));
        Assert.Equal(64, (int)Marshal.OffsetOf<PlayerBonesNative.Table>(nameof(PlayerBonesNative.Table.Preview)));
        Assert.Equal(8, (int)Marshal.OffsetOf<PlayerBonesNative.FileRow>(nameof(PlayerBonesNative.FileRow.Bytes)));
        Assert.Equal(32, (int)Marshal.OffsetOf<PlayerBonesNative.ClipRow>(nameof(PlayerBonesNative.ClipRow.StartMs)));
        Assert.Equal(16, (int)Marshal.OffsetOf<PlayerBonesNative.TurnRow>(nameof(PlayerBonesNative.TurnRow.Turn)));
        Assert.Equal(24, (int)Marshal.OffsetOf<PlayerBonesNative.DrawnRow>(nameof(PlayerBonesNative.DrawnRow.Rotation)));
    }

    [Fact]
    public void ClipsOfEverySetReachNativeAndUnreadableOnesDoNot()
    {
        var sink = new PlayerBonesNative(_table);
        sink.Clips([new(7, 0, File("a", "one")), new(8, 3, File("b", "two")), new(9, 0, Path.Combine(_folder, "missing")),
            new(10, 0, File("c", "")), new(0, 0, File("d", "no number"))]);
        Assert.Equal([(7u, 0u, "one", "a"), (8u, 3u, "two", "b")], Assert.Single(ClipCalls));
        sink.Clips([]);
        Assert.Empty(ClipCalls[^1]);
    }

    [Fact]
    public void RowsReachNativeAsGiven()
    {
        var sink = new PlayerBonesNative(_table);
        sink.Playing(5, [new(7, 2, 0.5f, 1.5f, float.NaN, 0.1f, 0.2f, 1000, 2000)]);
        var c = Assert.Single(Playing);
        Assert.Equal((5u, 7u, 2, 0.5f, 1.5f, 0.1f, 0.2f, 0u, 1000L, 2000L),
            (_entity, c.Clip, c.Order, c.Weight, c.Speed, c.FadeIn, c.FadeOut, c.Reserved, c.StartMs, c.EndMs));
        Assert.True(float.IsNaN(c.Place));

        var turn = new Quaternion(0, 0, 0.6f, 0.8f);
        sink.Turns(6, [new(0, 20, 9, 4, 0.25f, turn, new(1, 2, 3), new(2, 2, 2)), new(1, 102, 1, 0, 1, turn, default, Vector3.One)]);
        var t = Assert.Single(Turns);  // another set is a mod's own bone: not this sink's
        Assert.Equal((6u, 0u, (ushort)20, (ushort)9, 4, 0.25f, turn, new Vector3(1, 2, 3), new Vector3(2, 2, 2)),
            (_entity, t.Set, t.Joint, t.Flags, t.Order, t.Weight, t.Turn, t.Offset, t.Scale));

        // however many there are
        sink.Playing(5, [.. Enumerable.Range(0, 3000).Select(i => new BoneClipRow((uint)i + 1, i, 1, 1, float.NaN, 0, 0, 0, 0))]);
        Assert.Equal(3000, Playing.Count);
        sink.Turns(5, [.. Enumerable.Range(0, 3000).Select(i => new BoneTurnRow(0, 20, 1, i, 1, turn, default, Vector3.One))]);
        Assert.Equal(3000, Turns.Count);
        Assert.Empty(_host.Logs);
    }

    [Fact]
    public void AListNativeRefusesIsSaidOnce()
    {
        var sink = new PlayerBonesNative(_table);
        for (var i = 0; i < 2; i++) sink.Turns(5, [new(0, 20, 2, 0, 1, Quaternion.Identity, new(5000, 0, 0), Vector3.One)]);
        Assert.Contains("the turned bones of character 5 are not drawn, a number in them can't be used: bone 20", Assert.Single(_host.Logs));
    }

    [Fact]
    public void ProportionsReachNativeWithoutTheRowsItWouldRefuse()
    {
        var sink = new PlayerBonesNative(_table);
        sink.Proportions(5, [new(17, 1.2f, 1.1f), new(0, 2, 2), new(102, 2, 2), new(2, 0, 1), new(3, 1, float.NaN),
            new(101, 1, 0.5f), new(4, 2000, 1)]);
        Assert.Equal(5u, _entity);
        Assert.Equal([((ushort)17, 1.2f, 1.1f), ((ushort)101, 1f, 0.5f)], Sizes.Select(r => (r.Joint, r.Length, r.Thickness)));
        // and the ones left out are said
        Assert.Contains("bone 0 (2 long, 2 thick), bone 102 (2 long, 2 thick), bone 2 (0 long, 1 thick), bone 3 (1 long, NaN thick), bone 4 (2000 long, 1 thick)",
            Assert.Single(_host.Logs));
        sink.Proportions(5, []);
        Assert.Empty(Sizes);
    }

    [Fact]
    public void ThePreviewsShapeReachesNativeWithoutTheRowsItWouldRefuse()
    {
        var sink = new PlayerBonesNative(_table);
        Assert.True(sink.Preview(1.2f, [new(17, 1.2f, 1.1f), new(4, 2000, 1)]));
        Assert.True(sink.Preview(1f, []));
        Assert.Equal([(1.2f, 1), (1f, 0)], Shown);
        Assert.Contains("bone 4", Assert.Single(_host.Logs));

        // a native half from before it: the rest of the table goes on
        _table->Header.Size = PlayerBonesNative.OldBytes;
        Assert.False(sink.Preview(1.2f, []));
        sink.Proportions(5, [new(17, 1.2f, 1.1f)]);
        Assert.Single(Sizes);
    }

    [Fact]
    public void WhereABoneIs()
    {
        var sink = new PlayerBonesNative(_table);
        Assert.False(sink.Drawn(5, 9, 20, out _));  // a mod's own bones are the other sink's
        Assert.False(sink.Drawn(5, 0, 102, out _));
        Assert.False(sink.Drawn(5, 0, 21, out _));
        Assert.True(sink.Drawn(5, 0, 20, out var bone));
        Assert.Equal(new WorldPosition(1000.5, 5, -2), bone.Position);
        Assert.Equal((new Vector3(1, 2, 3), new Quaternion(1, 0, 0, 0), new Vector3(4, 5, 6)),
            (bone.LocalPosition, bone.LocalRotation, bone.LocalScale));
    }
}
