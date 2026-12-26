// SPDX-License-Identifier: MIT
// Vfx.ScreenSlotOf and the named body points over a fake of kiln.world's kiln.internal.drawn_slots.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class VfxScreenSlotTests : FakeTableTest
{
    private static void* _type;
    private static NativeStr _typeName;
    private static (NativeStr Name, long Value)[] _values = [];
    private static int _answer;
    private static uint _body, _slot;
    private static Vector3 _offset;

    public VfxScreenSlotTests()
    {
        _answer = (int)ScreenSlotState.Drawn;
        _body = _slot = 0;
        _offset = default;
    }

    private static NativeStr Text(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var p = (byte*)NativeMemory.Alloc((nuint)bytes.Length);
        bytes.CopyTo(new Span<byte>(p, bytes.Length));
        return new NativeStr { Ptr = p, Len = (nuint)bytes.Length };
    }

    private void Reflect(params (string Name, long Value)[] values)
    {
        _type = Alloc<byte>();
        _typeName = Text(VfxSlots.Type);
        _values = values.Select(v => (Text(v.Name), v.Value)).ToArray();
        var t = Alloc<TypesNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(TypesNative.Table), Version = 1 };
        t->TypeByName = &ByName;
        t->TypeInfo = &Info;
        t->TypeEnum = &EnumValue;
        Backend.Tables["kiln.types"] = (nint)t;
    }

    private void Slots()
    {
        var t = Alloc<ScreenSlotsNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(ScreenSlotsNative.Table), Version = 1 };
        t->Read = &Read;
        Backend.Tables[ScreenSlotsNative.Service] = (nint)t;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* ByName(NativeStr name) => name.ToString() == VfxSlots.Type ? _type : null;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Info(void* type, TypesNative.TypeInfo* info)
    {
        info->Name = info->QualifiedName = _typeName;
        info->TypeSize = 1;
        info->Kind = (byte)GameTypeKind.Enum;
        info->FieldCount = (uint)_values.Length;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int EnumValue(void* type, uint index, NativeStr* name, long* value)
    {
        if (index >= _values.Length) return 2;
        (*name, *value) = _values[index];
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(uint body, uint slot, float* offset, ScreenSlotsNative.Answer* a)
    {
        _body = body;
        _slot = slot;
        _offset = *(Vector3*)offset;
        if (a->Size != sizeof(ScreenSlotsNative.Answer)) return 1;
        a->State = _answer;
        if (_answer != 0) return 0;
        (a->X, a->Y, a->Z) = (100.5, 7, -19);
        a->Turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
        a->Velocity = new Vector3(0, 0, 12);
        a->Age = 0.016f;
        return 0;
    }

    private static void Near(Vector3 expected, Vector3 actual) => Assert.True(Vector3.Distance(expected, actual) < 1e-5f, $"{actual}, not {expected}");

    [Fact]
    public void A_line_ends_where_this_screen_draws_the_slot()
    {
        Slots();
        try
        {
            GrappleLines.Heard(new(new(3), true, new(7), true, 20, new Vector3(1, 2, 3), new(50, 7, -19), new Vector3(24, 0, 0)));
            var line = GrappleLines.Of(new(3));
            Assert.NotNull(line);
            Assert.True(line.Value.Drawn);
            Assert.Equal((7u, 20u, Vector3.Zero), (_body, _slot, _offset));  // the offset has metres, not the body's own size
            Assert.InRange(line.Value.Point.DistanceTo(new(103.5, 9, -20)), 0, 1e-5);  // the joint's turn
            _answer = (int)ScreenSlotState.Waiting;
            line = GrappleLines.Of(new(3));
            Assert.False(line!.Value.Drawn);
            Assert.InRange(line.Value.Point.X, 50, 62);  // the server's last word, going on
        }
        finally
        {
            _answer = 0;
            GrappleLines.Clear();
        }
    }

    [Fact]
    public void A_drawn_slot_is_read_with_its_axes_and_speed()
    {
        Reflect(("Head", 1), ("Generic00", 20));
        Slots();
        var at = Vfx.ScreenSlotOf(new EntityId(7), Slot.Generic00, out var state, new Vector3(1, 2, 3));
        Assert.Equal(ScreenSlotState.Drawn, state);
        Assert.NotNull(at);
        Assert.Equal((7u, 20u, new Vector3(1, 2, 3)), (_body, _slot, _offset));   // the game's number for the slot, not Kiln's
        Assert.Equal(new WorldPosition(100.5, 7, -19), at.Value.Position);
        Near(-Vector3.UnitZ, at.Value.Right);
        Near(Vector3.UnitY, at.Value.Up);
        Near(Vector3.UnitX, at.Value.Forward);
        Assert.Equal(new Vector3(0, 0, 12), at.Value.Velocity);
        Assert.Equal(16, at.Value.Age.TotalMilliseconds, 0.5);
    }

    [Theory]
    [InlineData(ScreenSlotState.Waiting)]
    [InlineData(ScreenSlotState.NotOnScreen)]
    [InlineData(ScreenSlotState.NoSuchSlot)]
    public void No_answer_says_why(ScreenSlotState why)
    {
        Reflect(("Head", 1));
        Slots();
        _answer = (int)why;
        Assert.Null(Vfx.ScreenSlotOf(new EntityId(7), Slot.Head, out var state));
        Assert.Equal(why, state);
    }

    [Fact]
    public void Without_the_table_the_slot_or_a_body_nothing_is_asked()
    {
        Reflect(("Head", 1));
        Assert.Null(Vfx.ScreenSlotOf(new EntityId(7), Slot.Head, out var state));
        Assert.Equal(ScreenSlotState.Unavailable, state);
        Slots();
        Assert.Null(Vfx.ScreenSlotOf(new EntityId(7), Slot.Chest, out state));
        Assert.Equal(ScreenSlotState.NoSuchSlot, state);
        Assert.Null(Vfx.ScreenSlotOf(EntityId.None, Slot.Head, out state));
        Assert.Equal(ScreenSlotState.NotOnScreen, state);
        Assert.Equal(0u, _body);
        Assert.Throws<ArgumentException>(() => Vfx.ScreenSlotOf(new EntityId(7), Slot.Head, out _, new Vector3(float.NaN, 0, 0)));
    }

    // 1.0's late calls: a gone mod's timer would keep a body watched, in the place of one another mod asks about
    [Fact]
    public void A_late_call_of_an_unloaded_mod_asks_about_no_body()
    {
        Reflect(("Head", 1));
        Slots();
        LateCalls.LateCall(Mod, () =>
        {
            Assert.Null(Vfx.ScreenSlotOf(new EntityId(7), Slot.Head, out var state));
            Assert.Equal(ScreenSlotState.Unavailable, state);
        }, () => (_body, _slot));
        Assert.Equal((0u, 0u), (_body, _slot));
    }

    [Fact]
    public void A_named_point_reads_its_slot_and_offset_and_an_unknown_name_lists_the_names()
    {
        Reflect(("Generic00", 20), ("Generic01", 21));
        Slots();
        var graph = Guid.NewGuid();
        var points = new Dictionary<string, BodyAttachmentPoint>(StringComparer.Ordinal)
        {
            ["wing.tip.L"] = new(Slot.Generic01, graph, graph, "wing_l", 4, new Vector3(0, 0, 0.25f)),
            ["hoof.FL"] = new(Slot.Generic00, graph, graph, "hoof_fl", 3, Vector3.Zero),
        };
        Assert.NotNull(points.ScreenSlotOf("wing.tip.L", new EntityId(9), out var state));
        Assert.Equal(ScreenSlotState.Drawn, state);
        Assert.Equal((9u, 21u, new Vector3(0, 0, 0.25f)), (_body, _slot, _offset));
        var refused = Assert.Throws<ArgumentException>(() => points.ScreenSlotOf("Wing.tip.L", new EntityId(9), out _));
        Assert.Contains("no point \"Wing.tip.L\"; it has hoof.FL, wing.tip.L", refused.Message);
        refused = Assert.Throws<ArgumentException>(() => points.PlayOn("tail", new VfxId(Guid.NewGuid()), new EntityId(9)));
        Assert.Contains("it has hoof.FL, wing.tip.L", refused.Message);
        refused = Assert.Throws<ArgumentException>(() => new Dictionary<string, BodyAttachmentPoint>().PlayOn("tail", new VfxId(Guid.NewGuid()), new EntityId(9)));
        Assert.Contains("declares no attachmentPoints", refused.Message);
    }
}
