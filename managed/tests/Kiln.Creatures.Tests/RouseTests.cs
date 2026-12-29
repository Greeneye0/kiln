// SPDX-License-Identifier: MIT
// CreatureRef.Rouse, Settle, HoldThreat and ReleaseThreat (kiln#511) over a fake kiln.creatures table matching the native ABI
// (native/core/abi/services/kiln_creatures.h, offsets 632 to 664).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreaturesTests;

[Collection("UnreadableValue")]
public sealed unsafe class RouseTests
{
    private static readonly List<(string What, ulong Owner, uint Entity, uint Target, uint Mode)> Calls = [];
    private static int _answer;
    private static uint _changed, _held;
    private static byte* _reason;
    private static int _reasonLength;

    private static NativeStr Why() => new() { Ptr = _reason, Len = (nuint)_reasonLength };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRouse(ulong owner, uint e, uint mode, RouseNative.RouseOut* o)
    {
        if (o == null || o->Size != 32) return CreaturesNative.InvalidArgument;
        Calls.Add(("rouse", owner, e, 0, mode));
        o->Changed = _changed;
        o->Before = (uint)EnemyState.Sleep;
        o->After = _changed != 0 ? (uint)EnemyState.Combat : (uint)EnemyState.Sleep;
        if (_changed == 0) o->Reason = Why();
        return _answer;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeHold(ulong owner, uint e, uint target, uint mode, RouseNative.HoldOut* o)
    {
        if (o == null || o->Size != 32) return CreaturesNative.InvalidArgument;
        Calls.Add(("hold", owner, e, target, mode));
        o->Changed = _changed;
        o->Held = _held;
        if (_changed == 0) o->Reason = Why();
        return _answer;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakePrefer(ulong owner, uint entity, uint target, float seconds)
    {
        Calls.Add(("prefer", owner, entity, target, 0));
        return CreaturesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSend(CreaturesNative.Command* command) => CreaturesNative.Ok;

    private static void WithFakeTable(Action<KilnHarness> run, uint size = 664, string why = "it holds no target")
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step(1);
        var table = (RouseNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(RouseNative.Table));
        table->Header.Size = size;
        table->Header.Version = 1;
        table->Rouse = &FakeRouse;
        table->Hold = &FakeHold;
        ((CreaturesNative.Table*)table)->TargetPrefer = &FakePrefer;
        ((CreaturesNative.Table*)table)->SendCommand = &FakeSend;
        var restore = new List<(FieldInfo Field, object? Was)>();
        void Swap(Type type, string field, object? value)
        {
            var f = type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingFieldException(type.Name, field);
            restore.Add((f, f.GetValue(null)));
            f.SetValue(null, value);
        }
        Calls.Clear();
        _answer = CreaturesNative.Ok;
        _changed = 1;
        _held = 1;
        var text = Encoding.UTF8.GetBytes(why);
        _reason = (byte*)NativeMemory.Alloc((nuint)Math.Max(1, text.Length));
        _reasonLength = text.Length;
        text.CopyTo(new Span<byte>(_reason, text.Length));
        try
        {
            Swap(typeof(CreaturesNative), "_t", Pointer.Box(table, typeof(CreaturesNative.Table*)));
            Swap(typeof(Creatures), "_listening", 1);
            run(kiln);
        }
        finally
        {
            for (var i = restore.Count - 1; i >= 0; i--) restore[i].Field.SetValue(null, restore[i].Was);
            NativeMemory.Free(table);
            NativeMemory.Free(_reason);
        }
    }

    private static CreatureRef Creature(uint id) => new(new EntityId(id), Creatures.OwnerKey.Named("rouse-tests"));

    [Fact]
    public void Native_ABI_sizes_and_offsets_match_header()
    {
        Assert.Equal(32, sizeof(RouseNative.RouseOut));
        Assert.Equal(32, sizeof(RouseNative.HoldOut));
        Assert.Equal(16, (int)Marshal.OffsetOf<RouseNative.RouseOut>(nameof(RouseNative.RouseOut.Reason)));
        Assert.Equal(16, (int)Marshal.OffsetOf<RouseNative.HoldOut>(nameof(RouseNative.HoldOut.Reason)));
        Assert.Equal(632, (int)Marshal.OffsetOf<RouseNative.Table>(nameof(RouseNative.Table.Rouse)));
        Assert.Equal(648, (int)Marshal.OffsetOf<RouseNative.Table>(nameof(RouseNative.Table.Hold)));
        Assert.Equal(664, sizeof(RouseNative.Table));
    }

    [Fact]
    public void Rouse_and_Settle_ask_for_their_own_mode_and_tell_both_states() => WithFakeTable(kiln =>
    {
        var r = kiln.Run(() => Creature(5).Rouse());
        Assert.Equal(new RouseResult(true, true, EnemyState.Sleep, EnemyState.Combat, null), r);
        kiln.Run(() => Creature(5).Settle());
        Assert.Collection(Calls,
            c => Assert.Equal(("rouse", 5u, 0u), (c.What, c.Entity, c.Mode)),
            c => Assert.Equal(("rouse", 5u, 1u), (c.What, c.Entity, c.Mode)));
        Assert.NotEqual(0ul, Calls[0].Owner);
    });

    [Fact]
    public void A_state_left_as_it_was_is_no_failure_and_says_why() => WithFakeTable(kiln =>
    {
        _changed = 0;
        var r = kiln.Run(() => Creature(5).Rouse());
        Assert.Equal(new RouseResult(true, false, EnemyState.Sleep, EnemyState.Sleep, "it holds no target"), r);
        Assert.Contains("it holds no target", r.DisplayName);
    });

    [Fact]
    public void A_refusal_comes_back_with_its_words_and_a_missing_creature_throws() => WithFakeTable(kiln =>
    {
        _changed = 0;
        _held = 0;
        _answer = CreaturesNative.Unavailable;
        var rouse = kiln.Run(() => Creature(5).Rouse());
        Assert.Equal((false, "it has no enemy AI"), (rouse.Ok, rouse.Reason));
        var hold = kiln.Run(() => Creature(5).HoldThreat(new EntityId(9)));
        Assert.Equal((false, false, "it has no enemy AI"), (hold.Ok, hold.Held, hold.Reason));
        _answer = CreaturesNative.NotFound;
        Assert.Throws<KeyNotFoundException>(() => kiln.Run(() => Creature(5).Rouse()));
        Assert.Throws<KeyNotFoundException>(() => kiln.Run(() => Creature(5).HoldThreat(new EntityId(9))));
    }, why: "it has no enemy AI");

    [Fact]
    public void A_refusal_without_words_still_has_a_reason() => WithFakeTable(kiln =>
    {
        _changed = 0;
        _answer = CreaturesNative.Unavailable;
        Assert.False(string.IsNullOrEmpty(kiln.Run(() => Creature(5).Rouse()).Reason));
        Assert.False(string.IsNullOrEmpty(kiln.Run(() => Creature(5).HoldThreat(new EntityId(9))).Reason));
    }, why: "");

    [Fact]
    public void The_threat_hold_passes_target_and_mode_and_keeps_a_half_done_write_visible() => WithFakeTable(kiln =>
    {
        Assert.Equal(new ThreatHoldResult(true, true, true, null), kiln.Run(() => Creature(5).HoldThreat(new EntityId(9))));
        _held = 0;
        Assert.Equal(new ThreatHoldResult(true, false, true, null), kiln.Run(() => Creature(5).ReleaseThreat(new EntityId(9))));
        Assert.Equal([0u, 1u], Calls.Select(c => c.Mode));
        Assert.All(Calls, c => Assert.Equal((5u, 9u), (c.Entity, c.Target)));
        // refused half way: still held, so the caller knows to release it
        _held = 1;
        _changed = 0;
        _answer = CreaturesNative.Unavailable;
        var half = kiln.Run(() => Creature(5).HoldThreat(new EntityId(9)));
        Assert.Equal((false, true), (half.Ok, half.Held));
    });

    [Fact]
    public void Resume_releases_only_its_own_threat_and_preference() => WithFakeTable(kiln =>
    {
        var game = new MovingGame();
        var owner = Creatures.OwnerKey.Named("rouse-tests");
        var m = new CreatureMove(new Moves(game), new EntityId(5), [default], MoveAlongOptions.Default, owner);
        var target = new EntityId(9);
        kiln.Run(() =>
        {
            Creature(5).HoldThreat(target);
            game.Attack(m, target);
            game.Remember(m, target);
            game.Forget(m, target);
        });
        Assert.Equal(["hold", "prefer", "hold", "hold", "prefer"], Calls.Select(c => c.What));
        Assert.Equal(owner.Native, Calls[0].Owner);
        Assert.NotEqual(owner.Native, Calls[1].Owner);
        Assert.All(Calls.Skip(1), c => Assert.Equal(Calls[1].Owner, c.Owner));
        Assert.Equal(1u, Calls[3].Mode);
        Assert.Equal(0u, Calls[4].Target);
    });

    [Fact]
    public void No_target_or_itself_is_refused_before_anything_is_asked() => WithFakeTable(kiln =>
    {
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Creature(5).HoldThreat(EntityId.None)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Creature(5).HoldThreat(new EntityId(5))));
        Assert.Empty(Calls);
    });

    [Fact]
    public void A_kept_guard_sends_no_attack_while_on_a_move() => WithFakeTable(kiln =>
    {
        var saved = MovingGame.Moves;
        var guard = new EntityId(2000);
        var owner = Creatures.OwnerKey.Named("rouse-tests");
        var order = new GuardOrder(guard, new EntityId(1), GuardOptions.Default, owner.Name);
        var game = new MovingTests.Game();
        game.At[1] = default;
        MovingGame.Moves = new Moves(game);
        Guarding.Orders[guard] = new Guarding.Order { Owner = owner, Public = order };
        try
        {
            var hit = new EntityDamagedEvent(new CombatNative.Event { Target = 1, Attacker = 2002, Amount = 1 });
            var m = MovingGame.Moves.Begin(guard, [default], MoveAlongOptions.Default, owner).Move!;
            kiln.Run(() => Guarding.OnDamaged(hit));
            Assert.Equal(0, order.ThreatsSent);
            MovingGame.Moves.Cancel(m);
            kiln.Run(() => Guarding.OnDamaged(hit));
            Assert.Equal(1, order.ThreatsSent);
        }
        finally { Guarding.Orders.Remove(guard); MovingGame.Moves = saved; }
    });

    [Fact]
    public void Without_a_server_world_nothing_gets_as_far_as_the_native_rows() => WithFakeTable(kiln =>
    {
        var phase = Lifecycle.Phase;
        Lifecycle.Phase = ServerPhase.Idle;  // the host sets Idle while joined to another server
        try
        {
            Assert.Contains("server world", Assert.Throws<InvalidOperationException>(() => kiln.Run(() => Creature(5).Rouse())).Message);
            Assert.Contains("server world", Assert.Throws<InvalidOperationException>(() => kiln.Run(() => Creature(5).HoldThreat(new EntityId(1)))).Message);
            Assert.Contains("server world", kiln.Run(() => Creature(5).MoveAlong([default])).Reason);
            Assert.Empty(Calls);
        }
        finally { Lifecycle.Phase = phase; }
    });

    [Fact]
    public void An_older_service_is_named_and_33_41_has_rouse_without_the_hold()
    {
        WithFakeTable(kiln =>
        {
            Assert.True(kiln.Run(() => Creature(5).Rouse()).Ok);
            Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Creature(5).HoldThreat(new EntityId(9))));
        }, size: 648);
        WithFakeTable(kiln => Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Creature(5).Rouse())), size: 632);
    }
}
