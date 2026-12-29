// SPDX-License-Identifier: MIT
// CreatureRef.Circle, FlyTo, StopCircling and Circling (since 0.2.0-dev.33.42) over a fake kiln.creatures table matching the native
// ABI (native/core/abi/services/kiln_creatures.h, offsets 592 to 616).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreaturesTests;

[Collection("UnreadableValue")]
public sealed unsafe class CircleTests
{
    private sealed record Sent(ulong Owner, uint Entity, uint Flags, uint Around, double X, double Y, double Z, float Radius, float Height, uint Direction);

    private static readonly List<Sent> Orders = [];
    private static readonly List<(ulong Owner, uint Entity)> Stops = [];
    private static ulong _owner;
    private static int _setAnswer, _stopAnswer, _getAnswer;
    private static byte* _reason;
    private static int _reasonLength;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSet(ulong owner, uint e, CircleNative.Order* o, NativeStr* reason)
    {
        if (o == null || o->Size != 56) return CreaturesNative.InvalidArgument;
        Orders.Add(new(owner, e, o->Flags, o->Around, o->X, o->Y, o->Z, o->Radius, o->Height, o->Direction));
        if (_setAnswer != CreaturesNative.Ok)
        {
            reason->Ptr = _reason;
            reason->Len = (nuint)_reasonLength;
        }
        return _setAnswer;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStop(ulong owner, uint e)
    {
        Stops.Add((owner, e));
        return _stopAnswer;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGet(uint e, CircleNative.State* s)
    {
        if (_getAnswer != CreaturesNative.Ok) return _getAnswer;
        if (s == null || s->Size != 160) return CreaturesNative.InvalidArgument;
        s->Flags = CircleNative.IsOrdered | CircleNative.IsCircling | CircleNative.IsFlying | CircleNative.FightUses | CircleNative.Holding;
        s->Phase = 3;
        s->Direction = 1;
        s->Around = 6;
        s->Radius = 20;
        s->Height = 15;
        s->X = 1; s->Y = 2; s->Z = 3;
        s->AiState = 26;
        s->Owner = _owner;
        var text = "it is on the ground: it circles once it flies"u8;
        for (var i = 0; i < text.Length; i++) s->Detail[i] = text[i];
        return CreaturesNative.Ok;
    }

    private static void WithFakeTable(Action<KilnHarness> run, bool older = false)
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step(1);
        var table = (CircleNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(CircleNative.Table));
        table->Header.Size = (uint)(older ? 592 : sizeof(CircleNative.Table));
        table->Header.Version = 1;
        table->Set = &FakeSet;
        table->Stop = &FakeStop;
        table->Get = &FakeGet;
        var restore = new List<(FieldInfo Field, object? Was)>();
        void Swap(Type type, string field, object? value)
        {
            var f = type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingFieldException(type.Name, field);
            restore.Add((f, f.GetValue(null)));
            f.SetValue(null, value);
        }
        Orders.Clear();
        Stops.Clear();
        _setAnswer = _stopAnswer = _getAnswer = CreaturesNative.Ok;
        var why = Encoding.UTF8.GetBytes("it has no enemy AI");
        _reason = (byte*)NativeMemory.Alloc((nuint)why.Length);
        _reasonLength = why.Length;
        why.CopyTo(new Span<byte>(_reason, why.Length));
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

    private static CreatureRef Creature(uint id) => new(new EntityId(id), Creatures.OwnerKey.Named("circle-tests"));

    [Fact]
    public void Native_ABI_sizes_and_offsets_match_header()
    {
        Assert.Equal(56, sizeof(CircleNative.Order));
        Assert.Equal(160, sizeof(CircleNative.State));
        Assert.Equal(616, sizeof(CircleNative.Table));
        Assert.Equal(16, (int)Marshal.OffsetOf<CircleNative.Order>(nameof(CircleNative.Order.X)));
        Assert.Equal(40, (int)Marshal.OffsetOf<CircleNative.Order>(nameof(CircleNative.Order.Radius)));
        Assert.Equal(16, (int)Marshal.OffsetOf<CircleNative.State>(nameof(CircleNative.State.Owner)));
        Assert.Equal(64 - 4, (int)Marshal.OffsetOf<CircleNative.State>(nameof(CircleNative.State.AiState)));
        Assert.Equal(592, (int)Marshal.OffsetOf<CircleNative.Table>(nameof(CircleNative.Table.Set)));
    }

    [Fact]
    public void An_order_passes_what_it_gives_and_marks_the_rest_as_the_creatures_own() => WithFakeTable(kiln =>
    {
        var plain = kiln.Run(() => Creature(5).Circle(CircleOrder.Of(new WorldPosition(10, 20, 30))));
        Assert.True(plain.Ok);
        Assert.Null(plain.Reason);
        var all = kiln.Run(() => Creature(5).Circle(CircleOrder.Of(new EntityId(9)) with
        {
            Radius = 12, Height = -3, Direction = CircleDirection.Right, HoldFire = true,
        }));
        Assert.True(all.Ok);
        Assert.Collection(Orders,
            o => Assert.Equal((5u, 0u, 0u, 10d, 20d, 30d), (o.Entity, o.Flags, o.Around, o.X, o.Y, o.Z)),
            o => Assert.Equal((15u, 9u, 12f, -3f, 1u), (o.Flags, o.Around, o.Radius, o.Height, o.Direction)));
    });

    [Fact]
    public void Only_a_successful_circle_from_the_same_mod_replaces_a_move() => WithFakeTable(kiln =>
    {
        var saved = MovingGame.Moves;
        var game = new MovingTests.Game();
        MovingGame.Moves = new Moves(game);
        try
        {
            var e = new EntityId(2000);
            var owner = Creatures.OwnerKey.Named("circle-tests");
            var m = MovingGame.Moves.Begin(e, [new WorldPosition(20, 0, 0)], MoveAlongOptions.Default, owner).Move!;
            Assert.False(kiln.Run(() => new CreatureRef(e, Creatures.OwnerKey.Named("other")).FlyTo(default)).Ok);
            Assert.Empty(Orders);
            _setAnswer = CreaturesNative.Unavailable;
            Assert.False(kiln.Run(() => Creature(e.Value).FlyTo(default)).Ok);
            Assert.False(m.Ended);
            _setAnswer = CreaturesNative.Ok;
            Assert.True(kiln.Run(() => Creature(e.Value).FlyTo(default)).Ok);
            Assert.True(m.Ended);
            Assert.Equal(MoveEnd.Cancelled, m.Completion.Result);
            Assert.Equal(1, game.Released);
        }
        finally { MovingGame.Moves = saved; }
    });

    [Fact]
    public void FlyTo_is_a_small_level_circle_that_holds_fire_unless_asked() => WithFakeTable(kiln =>
    {
        Assert.True(kiln.Run(() => Creature(5).FlyTo(new WorldPosition(1, 2, 3))).Ok);
        Assert.True(kiln.Run(() => Creature(5).FlyTo(new WorldPosition(1, 2, 3), holdFire: false)).Ok);
        Assert.Collection(Orders,
            o => Assert.Equal((11u, 0.5f, 0f), (o.Flags, o.Radius, o.Height)),
            o => Assert.Equal((3u, 0.5f, 0f), (o.Flags, o.Radius, o.Height)));
    });

    [Fact]
    public void A_refusal_comes_back_with_its_words_and_other_errors_throw() => WithFakeTable(kiln =>
    {
        CircleResult Order() => kiln.Run(() => Creature(5).Circle(CircleOrder.Of(default(WorldPosition))));
        _setAnswer = CreaturesNative.Unavailable;
        var refused = Order();
        Assert.False(refused.Ok);
        Assert.Equal("it has no enemy AI", refused.Reason);
        _setAnswer = CreaturesNative.NotFound;
        Assert.Contains("it has no enemy AI", Assert.Throws<KeyNotFoundException>(() => Order()).Message);
        _setAnswer = CreaturesNative.InvalidArgument;
        Assert.Throws<ArgumentException>(() => Order());
        Assert.Throws<ArgumentNullException>(() => kiln.Run(() => Creature(5).Circle(null!)));
        Assert.Throws<InvalidOperationException>(() => Creature(5).StopCircling());  // off the tick thread
    });

    [Fact]
    public void Stop_says_whether_there_was_an_order() => WithFakeTable(kiln =>
    {
        Assert.True(kiln.Run(() => Creature(5).StopCircling()));
        _stopAnswer = CreaturesNative.NotFound;
        Assert.False(kiln.Run(() => Creature(5).StopCircling()));
        Assert.Equal(2, Stops.Count);
    });

    [Fact]
    public void The_read_gives_every_value_and_null_without_an_enemy_AI() => WithFakeTable(kiln =>
    {
        var s = kiln.Run(() => Creature(5).Circling)!;
        Assert.Equal(CirclePhase.Waiting, s.Phase);
        Assert.True(s.CirclingNow && s.Flying && s.FightUsesCircle && s.HoldingFire);
        Assert.False(s.TargetLost);
        Assert.Equal(new WorldPosition(1, 2, 3), s.Center);
        Assert.Equal(new EntityId(6), s.Around);
        Assert.Equal((20f, 15f, CircleDirection.Right, EnemyState.Circling), (s.Radius, s.Height, s.Direction, s.State));
        Assert.Equal("it is on the ground: it circles once it flies", s.Detail);
        Assert.Contains("20 m from the centre", s.DisplayName);
        Assert.False(s.Mine);  // another mod's order replaced this one's
        Assert.True(kiln.Run(() => Creature(5).StopCircling()));
        _owner = Stops[^1].Owner;
        Assert.True(kiln.Run(() => Creature(5).Circling)!.Mine);
        _owner = 0;
        _getAnswer = CreaturesNative.Unavailable;
        Assert.Null(kiln.Run(() => Creature(5).Circling));
        _getAnswer = CreaturesNative.NotFound;
        Assert.Null(kiln.Run(() => Creature(5).Circling));
    });

    [Fact]
    public void An_older_kiln_creatures_is_named_not_crashed_into() => WithFakeTable(kiln =>
    {
        Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Creature(5).Circle(CircleOrder.Of(default(WorldPosition)))));
        Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Creature(5).StopCircling()));
        Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Creature(5).Circling));
        Assert.Empty(Orders);
    }, older: true);
}
