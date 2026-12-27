// SPDX-License-Identifier: MIT
// PlayerGlideEvent tells the glider a player wears and the one whose wing is seen (1.0): a fake kiln.playerstate table with
// one player who starts and ends a glide, and the seam Kiln.Visuals answers.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.Contract.Tests;

[Collection("gameplay protect")]
public sealed unsafe class GlideShownTests : FakeTableTest
{
    private const uint Worn = 1001, Shown = 1002, Later = 1003;
    private const int GlidingBit = 5;
    private static bool _gliding;
    private static uint _worn;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(PlayerStates.Native.Status* s) => PlayerStates.Native.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSourceInfo(uint source, PlayerStates.Native.SourceInfo* info)
    {
        if (source != 1) return PlayerStates.Native.NotFound;
        info->Kind = 1;
        info->Count = 1;
        info->Resolved = 1;
        return PlayerStates.Native.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeEnumEntry(uint source, uint index, ulong* value, byte* name, uint size, uint* length)
    {
        var text = "HangGliding"u8;
        text.CopyTo(new Span<byte>(name, (int)size));
        *value = GlidingBit;
        *length = (uint)text.Length;
        return PlayerStates.Native.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeScan(uint* ids, uint n, uint want, PlayerStates.Native.Snapshot* cur)
    {
        for (var i = 0; i < n; i++)
        {
            cur[i].Entity = ids[i];
            cur[i].Known = 1 | 2;
            cur[i].Values[1] = _gliding ? 1ul << GlidingBit : 0;
        }
        return PlayerStates.Native.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeEquipment(uint player, PlayerStates.Native.Equipment* q)
    {
        q->Count = (uint)PlayerEquipSlot.Glider + 1;
        q->Items[(int)PlayerEquipSlot.Glider] = _worn;
        return PlayerStates.Native.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeLocalPlayer() => 2;

    private static readonly System.Collections.IList Slots =
        (System.Collections.IList)typeof(PlayerStateWatch).GetField("Slots", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    public GlideShownTests()
    {
        _worn = Worn;
        _gliding = false;
        var t = Alloc<PlayerStates.Native.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(PlayerStates.Native.Table), Version = 1 };
        t->GetStatus = &FakeStatus;
        t->GetSourceInfo = &FakeSourceInfo;
        t->EnumEntry = &FakeEnumEntry;
        t->Scan = &FakeScan;
        t->GetEquipment = &FakeEquipment;
        t->LocalPlayer = &FakeLocalPlayer;
        Serve("kiln.playerstate", t, typeof(PlayerStates), "_table");
        Swap(typeof(PlayerStates), "_looked", false);
        foreach (var f in new[] { "_all", "_byId", "_rawOf", "_idOf", "_kinds" }) Swap(typeof(PlayerStates), f, null);  // read again from this table
        Swap(typeof(PlayerStateWatch), "_tick", null);
        Swap(typeof(PlayerStateWatch), "_rosterSeq", ulong.MaxValue);
        Swap(typeof(PlayerStateWatch), "ShownGlider", null);
        Slots.Clear();
    }

    public override void Dispose()
    {
        Slots.Clear();
        base.Dispose();
    }

    private List<PlayerGlideEvent> Glide(Action? during = null)
    {
        var seen = new List<PlayerGlideEvent>();
        using var sub = Events.On<PlayerGlideEvent>(seen.Add);
        PlayerStateWatch.Start();
        Step();  // the player's first state
        _gliding = true;
        Step();
        during?.Invoke();
        _gliding = false;
        Step();
        Assert.Equal([true, false], seen.Select(e => e.Started));
        return seen;
    }

    [Fact]
    public void With_nothing_else_shown_both_are_the_worn_glider() =>
        Assert.All(Glide(), e => Assert.Equal((Worn, Worn), (e.Glider.Id, e.ShownGlider.Id)));

    [Fact]
    public void A_failed_look_read_does_not_swallow_the_glide_event()
    {
        PlayerStateWatch.ShownGlider = _ => throw new KeyNotFoundException("wing unavailable");
        Assert.All(Glide(), e => Assert.Equal((Worn, Worn), (e.Glider.Id, e.ShownGlider.Id)));
    }

    [Fact]
    public void The_worn_wing_is_remembered_even_if_equipment_changes_in_the_air()
    {
        var seen = Glide(during: () => _worn = Later);
        Assert.Equal(Later, seen[1].Glider.Id);
        Assert.Equal(Worn, seen[1].ShownGlider.Id);
    }

    [Fact]
    public void The_shown_glider_is_the_one_the_glide_began_with()
    {
        PlayerStateWatch.ShownGlider = _ => Shown;
        var seen = Glide(during: () => PlayerStateWatch.ShownGlider = _ => Later);  // changed in the air: seen from the next glide on
        Assert.All(seen, e => Assert.Equal((Worn, Shown), (e.Glider.Id, e.ShownGlider.Id)));
    }

    [Fact]
    public void A_look_taken_off_in_the_air_stays_till_the_glide_ends()
    {
        PlayerStateWatch.ShownGlider = _ => Shown;
        var seen = Glide(during: () => PlayerStateWatch.ShownGlider = _ => null);
        Assert.Equal(Shown, seen[1].ShownGlider.Id);
        // and the next one opens with the worn glider's own wing
        Assert.All(Glide(), e => Assert.Equal(Worn, e.ShownGlider.Id));
    }
}
