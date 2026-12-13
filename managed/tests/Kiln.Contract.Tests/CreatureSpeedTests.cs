// SPDX-License-Identifier: MIT
// Kiln.CreatureAttackSpeed (kiln.combat.speed's creature members, since 0.2.0-dev.33) on a fake table: the mirror of the
// header, each mod's value and their product, bodies (the lifetime ledger's incarnation), unload, refused values, missing
// parts, worlds, the capability rows, and the kiln:speed CreatureInstances relay (snapshot, ordered changes, sessions, a
// host's own copy, menu -> host A -> menu -> join -> host B -> A in one process).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>kiln.combat.speed as a fake: the players' eleven members (only get_status, with no player part) and the
/// creature members after them, answering as action_speed.cpp does.</summary>
internal static unsafe class CreatureSpeedFake
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public SpeedNative.Table Players;
        public CreatureSpeedNative.Members Creatures;
    }

    public static uint Parts;
    public static string Detail = "";
    public static readonly Dictionary<uint, uint> Bodies = new();  // entity -> the ledger's incarnation now
    public static int IncarnationRc;                                // != 0: the ledger answers this (busy 103, unavailable 3)
    public static int SetRc;                                        // != 0: set_creature_rates refuses with this
    public static readonly List<(uint Entity, uint Incarnation, float Rate)[]> Pushed = [];
    public static CreatureSpeedNative.Instance[] Instances = [];
    public static readonly List<(uint Entity, uint Sequence, long Trigger, float Rate)[]> Remote = [];

    public static uint LastLocalIncarnation;

    public static void Reset()
    {
        LastLocalIncarnation = 0;
        Parts = CreatureSpeedNative.Authority | CreatureSpeedNative.Ledger;
        Detail = "";
        Bodies.Clear();
        IncarnationRc = 0;
        SetRc = 0;
        Pushed.Clear();
        Instances = [];
        Remote.Clear();
    }

    /// <summary>The last table pushed, or none.</summary>
    public static (uint Entity, uint Incarnation, float Rate)[] Last => Pushed.Count == 0 ? [] : Pushed[^1];

    /// <summary>The fake table, as the wrapper's pointer type (its header's size covers the creature members or not).</summary>
    public static SpeedNative.Table* Make(bool creatures = true)
    {
        var t = (Table*)NativeMemory.AllocZeroed((nuint)sizeof(Table));  // left allocated: a wrapper may keep the pointer
        t->Players.Header = new ServiceHeader { Size = creatures ? (uint)sizeof(Table) : (uint)sizeof(SpeedNative.Table), Version = 1 };
        t->Players.GetStatus = &PlayerStatus;
        if (creatures)
        {
            t->Creatures.SetCreatureRates = &SetCreatureRates;
            t->Creatures.CreatureIncarnation = &CreatureIncarnation;
            t->Creatures.CreatureInstances = &CreatureInstances;
            t->Creatures.SetRemoteCreatureInstances = &SetRemote;
            t->Creatures.CreatureStatus = &Status;
        }
        return (SpeedNative.Table*)t;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PlayerStatus(SpeedNative.Status* s)
    {
        s->Parts = 0;  // no player part: the players' rows are not what these tests read
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetCreatureRates(CreatureSpeedNative.Rate* rows, uint count)
    {
        if (count > CreatureSpeedNative.MaxRows || (count > 0 && rows == null)) return CreatureSpeedNative.ErrInvalidArgument;
        if (SetRc != 0) return SetRc;
        var list = new (uint, uint, float)[count];
        var seen = new HashSet<uint>();
        for (var i = 0; i < count; i++)
        {
            var r = rows[i];
            // what native refuses: no entity, a player, no body, bad arithmetic, two rows of one creature
            if (r.Entity == 0 || r.Entity <= 1023 || r.Incarnation == 0 || !float.IsFinite(r.Value) || r.Value <= 0 || !seen.Add(r.Entity))
                return CreatureSpeedNative.ErrInvalidArgument;
            list[i] = (r.Entity, r.Incarnation, r.Value);
        }
        if ((Parts & CreatureSpeedNative.Authority) == 0 && count > 0) return CreatureSpeedNative.ErrUnavailable;
        Pushed.Add(list);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CreatureIncarnation(uint entity, uint* incarnation)
    {
        if (incarnation == null) return CreatureSpeedNative.ErrInvalidArgument;
        *incarnation = 0;
        if (entity == 0 || entity <= 1023) return CreatureSpeedNative.ErrInvalidArgument;
        if (IncarnationRc != 0) return IncarnationRc;
        if (!Bodies.TryGetValue(entity, out var inc)) return CreatureSpeedNative.ErrNotFound;
        *incarnation = inc;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CreatureInstances(CreatureSpeedNative.Instance* out_, uint capacity, uint* count)
    {
        if (count == null || (capacity > 0 && out_ == null)) return CreatureSpeedNative.ErrInvalidArgument;
        *count = (uint)Instances.Length;
        for (var i = 0; i < capacity && i < Instances.Length; i++) out_[i] = Instances[i];
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetRemote(CreatureSpeedNative.Instance* rows, uint count)
    {
        if ((count > 0 && rows == null) || count > CreatureSpeedNative.MaxInstances) return CreatureSpeedNative.ErrInvalidArgument;
        if (count > 0 && (Parts & CreatureSpeedNative.Presentation) == 0) return CreatureSpeedNative.ErrUnavailable;
        var list = new (uint, uint, long, float)[count];
        for (var i = 0; i < count; i++) list[i] = (rows[i].Entity, rows[i].Sequence, rows[i].TriggerTime, rows[i].Rate);
        LastLocalIncarnation = count != 0 ? rows[0].LocalIncarnation : 0;
        Remote.Add(list);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(CreatureSpeedNative.Status* s)
    {
        if (s == null || s->Size < (uint)sizeof(CreatureSpeedNative.Status)) return CreatureSpeedNative.ErrInvalidArgument;
        s->Parts = Parts;
        s->Rows = (uint)Last.Length;
        var text = System.Text.Encoding.UTF8.GetBytes(Detail);
        for (var i = 0; i < text.Length && i < 255; i++) s->Detail[i] = text[i];
        return 0;
    }
}

/// <summary>The managed mirrors of kiln_action_speed.h's creature structs and members (sizes and offsets the header's
/// static_asserts pin).</summary>
public sealed unsafe class CreatureSpeedLayoutTests
{
    [Fact]
    public void The_mirrors_match_the_header()
    {
        Assert.Equal(16, sizeof(CreatureSpeedNative.Rate));
        Assert.Equal(24, sizeof(CreatureSpeedNative.Instance));
        var i = new CreatureSpeedNative.Instance();
        Assert.Equal(8, (int)((byte*)&i.TriggerTime - (byte*)&i));
        Assert.Equal(16, (int)((byte*)&i.Rate - (byte*)&i));
        Assert.Equal(344, sizeof(CreatureSpeedNative.Status));
        var s = new CreatureSpeedNative.Status();
        Assert.Equal(32, (int)((byte*)&s.AuthorityScaled - (byte*)&s));
        Assert.Equal(88, (int)((byte*)s.Detail - (byte*)&s));
        Assert.Equal(5 * sizeof(nint), sizeof(CreatureSpeedNative.Members));
        // the creature members start right after the players' eleven: SpeedNative.Table keeps its shipped size
        Assert.Equal(sizeof(ServiceHeader) + CreatureSpeedNative.PlayerMembers * sizeof(nint), sizeof(SpeedNative.Table));
        var t = new CreatureSpeedFake.Table();
        Assert.Equal(sizeof(SpeedNative.Table), (int)((byte*)&t.Creatures - (byte*)&t));
        Assert.Equal((1u, 2u, 4u), (CreatureSpeedNative.Authority, CreatureSpeedNative.Presentation, CreatureSpeedNative.Ledger));
        Assert.Equal((1024, 4096), (CreatureSpeedNative.MaxRows, CreatureSpeedNative.MaxInstances));
    }

    [Fact]
    public void The_public_surface_has_a_display_name_and_its_capabilities()
    {
        Assert.Equal("Creature attack speed", CreatureAttackSpeed.DisplayName);
        Assert.Equal("combat.creature_speed", CreatureAttackSpeedState.Capability);
        Assert.Equal("combat.creature_speed.client", CreatureAttackSpeedState.ClientCapability);
        Assert.True(Capabilities.ValidName(CreatureAttackSpeedState.Capability));
        Assert.True(Capabilities.ValidName(CreatureAttackSpeedState.ClientCapability));
        var set = typeof(CreatureAttackSpeed).GetMethod(nameof(CreatureAttackSpeed.Set))!;
        Assert.Contains(set.GetCustomAttributes(typeof(RequiresCapabilityAttribute), false).Cast<RequiresCapabilityAttribute>(),
            a => a.Name == "combat.creature_speed");
    }
}

/// <summary>The values, their product and their lifetime, on a server (or a host's server world).</summary>
public sealed unsafe class CreatureSpeedStateTests : FakeTableTest
{
    private const uint Wolf = 5000, Troll = 0x80000005;  // creature ids: above the players' 1..1023
    private readonly ModContext _other;
    private bool _joined;
    private long _session = 1;

    public CreatureSpeedStateTests()
    {
        CreatureSpeedFake.Reset();
        CreatureSpeedFake.Bodies[Wolf] = 3;
        CreatureSpeedFake.Bodies[Troll] = 9;
        Serve("kiln.combat.speed", CreatureSpeedFake.Make(), typeof(SpeedNative), "_t");
        CreatureAttackSpeedState.Reset();
        Swap(typeof(CreatureAttackSpeedState), nameof(CreatureAttackSpeedState.Session), (Func<long>)(() => _session));
        Swap(typeof(CreatureAttackSpeedState), nameof(CreatureAttackSpeedState.IsJoinedClient), (Func<bool>)(() => _joined));
        Swap(typeof(CreatureAttackSpeedRelay), nameof(CreatureAttackSpeedRelay.IsServerSide), (Func<bool>)(() => !_joined));
        Swap(typeof(CreatureAttackSpeedRelay), nameof(CreatureAttackSpeedRelay.IsOwnCopy), (Func<bool>)(() => false));
        Swap(typeof(CreatureAttackSpeedRelay), nameof(CreatureAttackSpeedRelay.SendToAllHook), (Func<CreatureAttackSpeedRelay.CreatureMsg, int>)(_ => 0));
        _other = HostAccess.CreateContext(new ModInfo("other", "Other", "1.0.0", "."), 78, ".");
    }

    public override void Dispose()
    {
        CreatureAttackSpeedState.Reset();
        base.Dispose();
    }

    private void As(ModContext mod) => HostAccess.Current = mod;
    private static EntityRef C(uint id) => new(new EntityId(id), 0);

    [Fact]
    public void A_client_world_callback_cannot_clear_host_authority()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2);
        Backend.ServerWorldThread = false;
        Assert.Throws<InvalidOperationException>(() => CreatureAttackSpeed.Clear(C(Wolf)));
        Assert.Equal(2, CreatureAttackSpeed.Get(C(Wolf)));
        Assert.Equal(2f, Assert.Single(CreatureSpeedFake.Last).Rate);
    }

    [Fact]
    public void A_refused_off_thread_stop_cannot_suppress_a_matching_first_write_in_the_next_world()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2);
        CreatureSpeedFake.SetRc = CreatureSpeedNative.ErrWrongThread;
        CreatureAttackSpeedState.WorldStopping();
        CreatureSpeedFake.Pushed.Clear();  // the native world boundary independently retired the table
        _session++;
        // No artificial empty publication is needed in a fresh world.
        CreatureSpeedFake.SetRc = CreatureSpeedNative.ErrUnavailable;
        AssertUnavailable("combat.creature_speed", () => CreatureAttackSpeed.Set(C(Wolf), 2));
        Assert.Equal(1, CreatureAttackSpeed.Get(C(Wolf)));
        CreatureSpeedFake.SetRc = 0;
        CreatureAttackSpeed.Set(C(Wolf), 2);
        Assert.Equal(2f, Assert.Single(CreatureSpeedFake.Last).Rate);
    }

    [Fact]
    public void The_first_owner_cannot_take_the_service_stop_handler_with_it()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2.0);
        As(_other);
        CreatureAttackSpeed.Set(C(Wolf), 3.0);
        Mod.Retire();
        Events.Post(new ServerStoppingEvent(0, "test"));
        Assert.Empty(CreatureSpeedFake.Last);
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Wolf)));
    }

    [Fact]
    public void A_retired_owner_cannot_publish_more_values()
    {
        CreatureAttackSpeed.Set(C(Wolf), 1.0);
        Mod.Retire();
        As(Mod);
        Assert.Throws<InvalidOperationException>(() => CreatureAttackSpeed.Set(C(Wolf), 3));
        Assert.Empty(CreatureSpeedFake.Last);
    }

    [Theory]
    [InlineData(600)]
    [InlineData(-600)]
    public void Only_the_final_product_saturates(int exponent)
    {
        CreatureAttackSpeed.Set(C(Wolf), Math.ScaleB(1, exponent));
        As(_other);
        CreatureAttackSpeed.Set(C(Wolf), Math.ScaleB(1, exponent));
        As(HostAccess.CreateContext(new ModInfo("third", "Third", "1.0.0", "."), 79, "."));
        CreatureAttackSpeed.Set(C(Wolf), Math.ScaleB(1, -exponent));
        As(HostAccess.CreateContext(new ModInfo("fourth", "Fourth", "1.0.0", "."), 80, "."));
        CreatureAttackSpeed.Set(C(Wolf), Math.ScaleB(2, -exponent));
        Assert.Equal(2.0, CreatureAttackSpeed.Get(C(Wolf)));
        Assert.Equal([(Wolf, 3u, 2f)], CreatureSpeedFake.Last);
    }

    private sealed class SpawnSource : IEntitySerialSource
    {
        public bool TryGetSerial(EntityId entity, out ulong serial)
        {
            serial = 22;
            return true;
        }
    }

    [Fact]
    public void A_stale_serial_cannot_clear_or_read_a_new_bodys_rate()
    {
        var previous = IdentitySources.Entities;
        try
        {
            IdentitySources.Entities = new SpawnSource();
            var stale = new EntityRef(new EntityId(Wolf), 21);
            var current = new EntityRef(new EntityId(Wolf), 22);
            CreatureAttackSpeed.Set(current, 2.0);
            Assert.Equal(1.0, CreatureAttackSpeed.Get(stale));
            CreatureAttackSpeed.Clear(stale);
            Assert.Equal(2.0, CreatureAttackSpeed.Get(current));
            Assert.Equal([(Wolf, 3u, 2f)], CreatureSpeedFake.Last);
        }
        finally { IdentitySources.Entities = previous; }
    }

    [Fact]
    public void A_stamped_read_requires_a_matching_stamp_even_when_the_source_was_absent()
    {
        var previous = IdentitySources.Entities;
        try
        {
            IdentitySources.Entities = null;
            CreatureAttackSpeed.Set(C(Wolf), 2);
            var unverified = new EntityRef(new EntityId(Wolf), 21);
            Assert.Equal(1.0, CreatureAttackSpeed.Get(unverified));
            CreatureAttackSpeed.Clear(unverified);
            Assert.Equal(2.0, CreatureAttackSpeed.Get(C(Wolf)));
        }
        finally { IdentitySources.Entities = previous; }
    }

    [Fact]
    public void The_menu_and_the_client_world_cannot_publish_authority()
    {
        CreatureSpeedFake.Parts = CreatureSpeedNative.Authority;
        Assert.False(CreatureAttackSpeed.Available);
        CreatureSpeedFake.Parts |= CreatureSpeedNative.Ledger;
        Backend.ServerWorldThread = false;
        Assert.Throws<InvalidOperationException>(() => CreatureAttackSpeed.Set(C(Wolf), 3));
        Assert.Empty(CreatureSpeedFake.Last);
    }

    [Fact]
    public void A_refused_last_clear_is_retried_even_without_an_owner()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2.0);
        CreatureSpeedFake.SetRc = CreatureSpeedNative.ErrWrongThread;
        Mod.Retire();
        CreatureSpeedFake.SetRc = 0;
        Step(7);
        Assert.Empty(CreatureSpeedFake.Last);
    }

    [Fact]
    public void Failed_replacement_then_unload_clears_the_previous_native_table()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2.0);
        CreatureSpeedFake.SetRc = CreatureSpeedNative.ErrUnavailable;
        AssertUnavailable("combat.creature_speed", () => CreatureAttackSpeed.Set(C(Wolf), 3.0));
        Assert.Equal(2.0, CreatureAttackSpeed.Get(C(Wolf)));
        CreatureSpeedFake.SetRc = 0;
        Mod.Retire();
        Assert.Empty(CreatureSpeedFake.Last);
    }

    [Fact]
    public void An_incomplete_v1_extension_leaves_the_player_prefix_intact()
    {
        var t = CreatureSpeedFake.Make();
        Serve("kiln.combat.speed", t, typeof(SpeedNative), "_t");
        var m = (CreatureSpeedNative.Members*)((byte*)t + sizeof(SpeedNative.Table));
        t->Header.Size--;
        Assert.False(CreatureAttackSpeed.Available);
        t->Header.Size++;
        m->SetCreatureRates = null;
        Assert.False(CreatureAttackSpeed.Available);
        AssertUnavailable("combat.creature_speed", () => CreatureAttackSpeed.Set(C(Wolf), 2));
        var s = new SpeedNative.Status { Size = (uint)sizeof(SpeedNative.Status) };
        Assert.Equal(0, t->GetStatus(&s));
        Assert.Equal(0u, s.Parts);
    }

    [Fact]
    public void A_full_table_refuses_an_addition_without_displacing_an_existing_owner()
    {
        for (uint i = 0; i < CreatureSpeedNative.MaxRows; ++i)
        {
            var id = 10000 + i;
            CreatureSpeedFake.Bodies[id] = i + 1;
            CreatureAttackSpeed.Set(C(id), 2);
        }
        As(_other);
        AssertUnavailable("combat.creature_speed", () => CreatureAttackSpeed.Set(C(Wolf), 3));
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Wolf)));
        Assert.Equal(10000u, CreatureSpeedFake.Last[0].Entity);
        Assert.Equal(2.0, CreatureAttackSpeed.Get(C(10000)));
    }

    [Fact]
    public void Two_mods_values_multiply_and_each_replaces_only_its_own()
    {
        Assert.True(CreatureAttackSpeed.Available);
        CreatureAttackSpeed.Set(C(Wolf), 2.0);
        As(_other);
        CreatureAttackSpeed.Set(C(Wolf), 1.5);
        Assert.Equal(3.0, CreatureAttackSpeed.Get(C(Wolf)), 6);
        Assert.Equal([(Wolf, 3u, 3.0f)], CreatureSpeedFake.Last);

        As(Mod);
        CreatureAttackSpeed.Set(C(Wolf), 4.0);  // replaces this mod's 2.0
        Assert.Equal(6.0, CreatureAttackSpeed.Get(C(Wolf)), 6);
        Assert.Equal([(Wolf, 3u, 6.0f)], CreatureSpeedFake.Last);

        CreatureAttackSpeed.Clear(C(Wolf));      // this mod's only
        Assert.Equal(1.5, CreatureAttackSpeed.Get(C(Wolf)), 6);
        Assert.Equal([(Wolf, 3u, 1.5f)], CreatureSpeedFake.Last);
        CreatureAttackSpeed.Clear(C(Troll));     // nothing to clear: fine, nothing pushed
        Assert.Equal(4, CreatureSpeedFake.Pushed.Count);  // 2.0, then 3.0, 6.0, 1.5: none for the troll
    }

    [Fact]
    public void Values_that_multiply_to_one_leave_no_row_and_the_arithmetic_saturates()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2.0);
        As(_other);
        CreatureAttackSpeed.Set(C(Wolf), 0.5);
        Assert.Empty(CreatureSpeedFake.Last);  // 2.0 x 0.5: the game's timing, no row
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Wolf)));

        CreatureAttackSpeed.Set(C(Troll), 1e5);
        As(Mod);
        CreatureAttackSpeed.Set(C(Troll), 1e5);
        Assert.Equal(CreatureSpeedNative.RateCeil, CreatureAttackSpeed.Get(C(Troll)));
        Assert.Equal([(Troll, 9u, 1e6f)], CreatureSpeedFake.Last);
        CreatureAttackSpeed.Set(C(Troll), 1e-5);
        As(_other);
        CreatureAttackSpeed.Set(C(Troll), 1e-5);
        Assert.Equal(CreatureSpeedNative.RateFloor, CreatureAttackSpeed.Get(C(Troll)));
        Assert.All(CreatureSpeedFake.Last, r => Assert.True(float.IsFinite(r.Rate) && r.Rate > 0));
    }

    [Fact]
    public void A_mod_that_unloads_takes_its_values_along()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2.0);
        As(_other);
        CreatureAttackSpeed.Set(C(Wolf), 3.0);
        CreatureAttackSpeed.Set(C(Troll), 0.25);
        _other.Retire();
        Assert.Equal([(Wolf, 3u, 2.0f)], CreatureSpeedFake.Last);
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Troll)));
        Mod.Retire();
        Assert.Empty(CreatureSpeedFake.Last);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void A_bad_multiplier_is_refused_and_changes_nothing(double bad)
    {
        CreatureAttackSpeed.Set(C(Wolf), 2.0);
        var pushes = CreatureSpeedFake.Pushed.Count;
        Assert.Throws<ArgumentOutOfRangeException>(() => CreatureAttackSpeed.Set(C(Wolf), bad));
        Assert.Equal(pushes, CreatureSpeedFake.Pushed.Count);
        Assert.Equal(2.0, CreatureAttackSpeed.Get(C(Wolf)));
    }

    [Fact]
    public void Negative_zero_is_also_refused() => A_bad_multiplier_is_refused_and_changes_nothing(-0.0);

    [Fact]
    public void Players_and_no_creature_are_refused_and_read_one()
    {
        Assert.Throws<ArgumentException>(() => CreatureAttackSpeed.Set(EntityRef.None, 2.0));
        Assert.Throws<ArgumentException>(() => CreatureAttackSpeed.Set(C(1), 2.0));     // a player: ActionSpeed's
        Assert.Throws<ArgumentException>(() => CreatureAttackSpeed.Set(C(1023), 2.0));
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(1)));
        Assert.Equal(1.0, CreatureAttackSpeed.Get(EntityRef.None));
        CreatureAttackSpeed.Clear(C(1));  // nothing: fine
        Assert.Empty(CreatureSpeedFake.Pushed);
    }

    [Fact]
    public void A_value_belongs_to_the_body_and_an_id_reused_by_another_body_has_none()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2.0);
        Assert.Equal([(Wolf, 3u, 2.0f)], CreatureSpeedFake.Last);
        CreatureSpeedFake.Bodies[Wolf] = 4;  // the wolf died; its id came back for another creature
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Wolf)));
        Step(7);                             // the body check (every 30 steps, at 7)
        Assert.Empty(CreatureSpeedFake.Last);
        Assert.Empty(CreatureAttackSpeedState.Applied);
        CreatureSpeedFake.IncarnationRc = CreatureSpeedNative.ErrBusy;  // the old body's value is gone, not only unplayed:
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Wolf)));             // no old value can be confirmed
        CreatureSpeedFake.IncarnationRc = 0;
        CreatureAttackSpeed.Set(C(Wolf), 0.5);  // the new body's own value
        Assert.Equal([(Wolf, 4u, 0.5f)], CreatureSpeedFake.Last);

        CreatureSpeedFake.Bodies.Remove(Wolf);  // gone
        Step(30);
        Assert.Empty(CreatureSpeedFake.Last);
    }

    [Fact]
    public void An_id_the_ledger_does_not_know_is_ignored_and_a_busy_ledger_throws()
    {
        CreatureAttackSpeed.Set(C(777777), 2.0);  // no body: ignored, no throw
        Assert.Empty(CreatureSpeedFake.Pushed);
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(777777)));

        CreatureAttackSpeed.Set(C(Wolf), 2.0);
        CreatureSpeedFake.IncarnationRc = CreatureSpeedNative.ErrBusy;
        var e = Assert.Throws<KilnUnavailableException>(() => CreatureAttackSpeed.Set(C(Troll), 2.0));
        Assert.Contains("combat.creature_speed", e.Message);
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Wolf)));  // busy: keep the override but never assume the old body
        CreatureSpeedFake.IncarnationRc = 0;
        CreatureAttackSpeed.Set(C(Troll), 2.0);
        Assert.Equal(2, CreatureSpeedFake.Last.Length);
    }

    [Fact]
    public void A_joined_client_cannot_set_and_reads_one()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2.0);
        _joined = true;
        Assert.False(CreatureAttackSpeed.Available);
        Assert.Throws<InvalidOperationException>(() => CreatureAttackSpeed.Set(C(Wolf), 2.0));
        var pushes = CreatureSpeedFake.Pushed.Count;
        CreatureAttackSpeed.Clear(C(Wolf));  // nothing of this mod's here: a quiet no-op (cleanup code runs on clients too)
        Assert.Equal(pushes, CreatureSpeedFake.Pushed.Count);
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Wolf)));
        Assert.StartsWith("a joined client", CreatureAttackSpeed.Reason);
    }

    [Fact]
    public void Off_the_tick_thread_is_refused()
    {
        Backend.TickThread = false;
        Assert.Throws<InvalidOperationException>(() => CreatureAttackSpeed.Set(C(Wolf), 2.0));
        Assert.Empty(CreatureSpeedFake.Pushed);
    }

    [Fact]
    public void Without_the_authority_part_or_a_server_world_a_set_throws_naming_the_row()
    {
        CreatureSpeedFake.Parts = CreatureSpeedNative.Presentation;
        CreatureSpeedFake.Detail = "kiln.creatures: no arsenals (older kiln-creatures.dll)";
        Assert.False(CreatureAttackSpeed.Available);
        AssertUnavailable("combat.creature_speed", () => CreatureAttackSpeed.Set(C(Wolf), 2.0));
        Assert.Contains("kiln.creatures", CreatureAttackSpeed.Reason);

        CreatureSpeedFake.Parts = CreatureSpeedNative.Authority;  // no server world: the ledger has nothing
        CreatureSpeedFake.Detail = "";
        CreatureSpeedFake.IncarnationRc = CreatureSpeedNative.ErrUnavailable;
        Assert.False(CreatureAttackSpeed.Available);
        var e = AssertUnavailable("combat.creature_speed", () => CreatureAttackSpeed.Set(C(Wolf), 2.0));
        Assert.Contains("no server world", e.Message);
        Assert.Contains("no server world", CreatureAttackSpeed.Reason);
        Assert.Empty(CreatureSpeedFake.Pushed);
    }

    [Fact]
    public void An_older_kiln_combat_without_the_members_is_a_missing_dependency()
    {
        Serve("kiln.combat.speed", CreatureSpeedFake.Make(creatures: false), typeof(SpeedNative), "_t");
        Assert.False(CreatureAttackSpeed.Available);
        Assert.False(CreatureAttackSpeed.PresentationAvailable);
        Assert.Contains("update Kiln", CreatureAttackSpeed.Reason);
        AssertUnavailable("combat.creature_speed", () => CreatureAttackSpeed.Set(C(Wolf), 2.0));
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Wolf)));
        CreatureAttackSpeed.Clear(C(Wolf));  // nothing to clear

        Serve("kiln.combat.speed", (SpeedNative.Table*)null, typeof(SpeedNative), "_t");
        Backend.Tables.Remove("kiln.combat.speed");
        Assert.False(CreatureAttackSpeed.Available);
        Assert.Contains("not loaded", CreatureAttackSpeed.Reason);
        AssertUnavailable("combat.creature_speed", () => CreatureAttackSpeed.Set(C(Wolf), 2.0));
    }

    [Fact]
    public void A_refused_first_install_never_activates_later()
    {
        CreatureSpeedFake.SetRc = CreatureSpeedNative.ErrUnavailable;
        AssertUnavailable("combat.creature_speed", () => CreatureAttackSpeed.Set(C(Wolf), 2.0));
        Assert.Empty(CreatureSpeedFake.Pushed);
        Assert.Empty(CreatureAttackSpeedState.Applied);
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Wolf)));
        CreatureSpeedFake.SetRc = 0;
        Step(7);
        Mod.Retire();
        Assert.Empty(CreatureSpeedFake.Pushed);
    }

    [Fact]
    public void Another_server_world_starts_without_the_last_ones_values()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2.0);
        As(_other);
        CreatureAttackSpeed.Set(C(Troll), 3.0);
        _session = 2;            // the world stopped unseen and another one booted: the same ids and incarnations come back
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Wolf)));  // at once, before Kiln's tick drops them
        Step(1);
        Assert.Empty(CreatureSpeedFake.Last);
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Troll)));

        CreatureAttackSpeed.Set(C(Troll), 3.0);
        _session = 3;
        As(Mod);
        CreatureAttackSpeed.Set(C(Wolf), 0.5);  // a set in the new session drops the old session's values first
        Assert.Equal([(Wolf, 3u, 0.5f)], CreatureSpeedFake.Last);
    }

    [Fact]
    public void The_world_stopping_clears_every_value()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2.0);
        As(_other);
        CreatureAttackSpeed.Set(C(Troll), 3.0);
        Events.Post(new ServerStoppingEvent(0, "test"));
        Assert.Empty(CreatureSpeedFake.Last);
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Wolf)));
    }

    [Fact]
    public void The_capability_rows_follow_the_parts_and_the_side()
    {
        CreatureSpeedCaps.Rows.Ensure();
        CreatureSpeedCaps.Rows.Refresh();
        Assert.True(Capabilities.Is("combat.creature_speed"));
        // a dedicated server (the tests' side) shows nothing
        Assert.Equal(CapabilityReason.WrongSide, Capabilities.Get("combat.creature_speed.client").Reason);

        CreatureSpeedFake.Parts = CreatureSpeedNative.Authority;  // no server world
        CreatureSpeedCaps.Rows.Refresh();
        Assert.Equal((CapabilityState.Pending, CapabilityReason.Session),
            (Capabilities.Get("combat.creature_speed").State, Capabilities.Get("combat.creature_speed").Reason));

        CreatureSpeedFake.Parts = 0;
        CreatureSpeedFake.Detail = "the sequence site is missing";
        CreatureSpeedCaps.Rows.Refresh();
        Assert.Equal(CapabilityReason.Faulted, Capabilities.Get("combat.creature_speed").Reason);
        Assert.Contains("the sequence site is missing", Capabilities.Why("combat.creature_speed"));

        CreatureSpeedFake.Parts = CreatureSpeedNative.Authority | CreatureSpeedNative.Ledger;
        _joined = true;
        CreatureSpeedCaps.Rows.Refresh();
        Assert.Equal(CapabilityReason.WrongSide, Capabilities.Get("combat.creature_speed").Reason);
    }
}

/// <summary>The kiln:speed CreatureInstances message: the wire, a server's changes and snapshots, a client's ordering,
/// sessions and linger, a host's own copy.</summary>
public sealed unsafe class CreatureSpeedRelayTests : FakeTableTest
{
    private const uint Wolf = 5000, Bat = 1024, Seq1 = 0x9E3779B9, Seq2 = 0x12345678;
    private bool _joined, _hosting;
    private long _session = 1, _now = 100_000;
    private readonly List<CreatureAttackSpeedRelay.CreatureMsg> _sent = [];

    public CreatureSpeedRelayTests()
    {
        CreatureSpeedFake.Reset();
        CreatureSpeedFake.Parts |= CreatureSpeedNative.Presentation;
        CreatureSpeedFake.Bodies[Wolf] = 3;
        CreatureSpeedFake.Bodies[Bat] = 1;
        Serve("kiln.combat.speed", CreatureSpeedFake.Make(), typeof(SpeedNative), "_t");
        CreatureAttackSpeedState.Reset();
        Swap(typeof(CreatureAttackSpeedState), nameof(CreatureAttackSpeedState.Session), (Func<long>)(() => _session));
        Swap(typeof(CreatureAttackSpeedState), nameof(CreatureAttackSpeedState.IsJoinedClient), (Func<bool>)(() => _joined));
        Swap(typeof(CreatureAttackSpeedRelay), nameof(CreatureAttackSpeedRelay.IsServerSide), (Func<bool>)(() => !_joined));
        Swap(typeof(CreatureAttackSpeedRelay), nameof(CreatureAttackSpeedRelay.IsOwnCopy), (Func<bool>)(() => _hosting));
        Replica(Wolf, 42);
        Replica(Bat, 42);
        Swap(typeof(CreatureAttackSpeedRelay), nameof(CreatureAttackSpeedRelay.Now), (Func<long>)(() => _now));
        Swap(typeof(CreatureAttackSpeedRelay), nameof(CreatureAttackSpeedRelay.SendToAllHook),
            (Func<CreatureAttackSpeedRelay.CreatureMsg, int>)(m =>
            {
                _sent.Add(m);
                return 1;
            }));
    }

    public override void Dispose()
    {
        CreatureAttackSpeedState.Reset();
        base.Dispose();
    }

    private static EntityRef C(uint id) => new(new EntityId(id), 0);
    private static CreatureSpeedNative.Instance I(uint e, uint s, long t, float r) => new() { Entity = e, Sequence = s, TriggerTime = t, Rate = r };
    private static CreatureAttackSpeedRelay.CreatureMsg Msg(uint session, uint seq, bool snapshot, params CreatureAttackSpeedRelay.Row[] rows) =>
        new(ActionSpeedRelay.WireVersion, session, seq, snapshot, rows);
    private CreatureAttackSpeedRelay.Row R(uint e, uint s, long t, float r) => new(e, s, t, r, _joined ? 42u : 0u);

    private static void Replica(uint entity, uint generation, uint peer = 0, byte kind = 1) =>
        CreatureAttackSpeedRelay.TrackBatch(peer != 0, [new() { Peer = peer, Entity = entity, Tick = generation, Kind = kind }]);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint TrackCaps() => 3;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeTrack(ulong owner, uint direction,
        delegate* unmanaged[Cdecl]<CreatureAttackSpeedRelay.TrackEvent*, uint, void*, void> callback,
        void* user, ulong* handle)
    {
        if (owner != 19 || direction != (nuint)user) return CreatureSpeedNative.ErrInvalidArgument;
        *handle = direction;
        var e = new CreatureAttackSpeedRelay.TrackEvent { Peer = direction == 1 ? 7u : 0u, Entity = Wolf, Tick = 99, Kind = 1 };
        callback(&e, 1, user);
        return CreatureSpeedNative.Ok;
    }

    [Fact]
    public void Replica_tracking_checks_the_v1_prefix_and_uses_both_native_directions()
    {
        _joined = true;
        Assert.Equal(16, sizeof(CreatureAttackSpeedRelay.TrackEvent));
        Assert.Equal(sizeof(ServiceHeader) + 3 * sizeof(nint), sizeof(CreatureAttackSpeedRelay.TrackApi));
        Swap(typeof(CreatureAttackSpeedRelay), "_trackOwner", 19ul);
        Swap(typeof(CreatureAttackSpeedRelay), "_sendTrack", 0ul);
        Swap(typeof(CreatureAttackSpeedRelay), "_receiveTrack", 0ul);
        var table = Alloc<CreatureAttackSpeedRelay.TrackApi>();
        table->Header = new ServiceHeader { Version = 1, Size = (uint)sizeof(CreatureAttackSpeedRelay.TrackApi) - 1 };
        table->Capabilities = &TrackCaps;
        table->Track = &FakeTrack;
        Backend.Tables["kiln.repl.net"] = (nint)table;
        CreatureAttackSpeedRelay.BeginTrack(false);
        Assert.False(CreatureAttackSpeed.PresentationAvailable);
        table->Header.Size++;
        CreatureAttackSpeedRelay.BeginTrack(true);
        CreatureAttackSpeedRelay.BeginTrack(false);
        Assert.True(CreatureAttackSpeed.PresentationAvailable);
        var view = CreatureAttackSpeedRelay.ForPeer(Msg(77, 1, true, R(Wolf, Seq1, 1000, 2)), 7);
        Assert.Equal(99u, Assert.Single(view.Rows).CreateTick);
        CreatureAttackSpeedRelay.Receive(view);
        Assert.Single(LastRemote);
    }

    [Fact]
    public void Only_the_peer_specific_create_matches_even_when_a_new_body_repeats_the_runtime_key()
    {
        _joined = true;
        Replica(Wolf, 42, peer: 7);
        Replica(Wolf, 98, peer: 8);
        var view = Msg(77, 2, true, R(Wolf, Seq1, 1000, 2));
        var old = CreatureAttackSpeedRelay.ForPeer(view, 7);
        Assert.Empty(CreatureAttackSpeedRelay.ForPeer(view, 9).Rows);
        Assert.Equal(98u, CreatureAttackSpeedRelay.ForPeer(view, 8).Rows.Single().CreateTick);
        CreatureAttackSpeedRelay.Receive(old);
        Assert.Single(LastRemote);
        Assert.Equal(0u, CreatureSpeedFake.LastLocalIncarnation);
        Replica(Wolf, 0, kind: 2);
        Assert.Empty(LastRemote);
        Replica(Wolf, 43);
        CreatureAttackSpeedRelay.Receive(old);
        Assert.Empty(LastRemote);
        Replica(Wolf, 43, peer: 7);
        CreatureAttackSpeedRelay.Receive(CreatureAttackSpeedRelay.ForPeer(view with { Seq = 3 }, 7));
        Assert.Single(LastRemote);
        Replica(0, 0, kind: 5);
        Assert.Empty(LastRemote);
        _session++;
        Assert.Empty(CreatureAttackSpeedRelay.ForPeer(view, 7).Rows);
        Replica(Wolf, 76, peer: 7);
        CreatureAttackSpeedRelay.ServerReset();  // lazy session reset after the new world's create
        Assert.Equal(76u, CreatureAttackSpeedRelay.ForPeer(view, 7).Rows.Single().CreateTick);
        Replica(0, 0, peer: 7, kind: 4);
        Assert.Empty(CreatureAttackSpeedRelay.ForPeer(view, 7).Rows);
    }

    [Fact]
    public void A_late_create_gets_a_numbered_view_and_a_stale_join_poll_cannot_relabel_a_gone_body()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2);
        CreatureSpeedFake.Instances = [I(Wolf, Seq1, 1000, 2)];
        CreatureAttackSpeedRelay.Tick(1);
        Replica(Wolf, 42, peer: 7);
        CreatureAttackSpeedRelay.Tick(2);
        Assert.True(_sent[^1].Snapshot);
        Assert.Equal(2u, _sent[^1].Seq);
        Assert.Equal(42u, CreatureAttackSpeedRelay.ForPeer(_sent[^1], 7).Rows.Single().CreateTick);
        CreatureSpeedFake.Instances = [];
        Replica(Wolf, 43, peer: 7);
        Assert.Empty(CreatureAttackSpeedRelay.InitialFor()!.Rows);
    }

    private static (uint, uint, long, float)[] LastRemote => CreatureSpeedFake.Remote.Count == 0 ? [] : CreatureSpeedFake.Remote[^1];

    [Fact]
    public void A_join_snapshot_without_a_replica_identity_cannot_scale_a_reused_body()
    {
        _joined = true;
        // This body can play the identical runtime key. The snapshot names no replica generation.
        CreatureAttackSpeedRelay.Receive(Msg(77, 1, true, new CreatureAttackSpeedRelay.Row(Wolf, Seq1, 1000, 2)));
        Assert.Empty(LastRemote);
    }

    [Fact]
    public void A_late_snapshot_cannot_restore_an_old_session()
    {
        _joined = true;
        var old = Msg(77, 9, true, R(Wolf, Seq1, 1000, 2));
        CreatureAttackSpeedRelay.Receive(old);
        CreatureAttackSpeedRelay.Receive(Msg(78, 1, true, R(Bat, Seq2, 500, 3)));
        CreatureAttackSpeedRelay.Receive(old);
        Assert.Equal([(Bat, Seq2, 500L, 3f)], LastRemote);
        CreatureAttackSpeedRelay.Receive(Msg(79, 4, false, R(Wolf, Seq1, 1000, 2)));
        Assert.Empty(LastRemote);
    }

    [Fact]
    public void A_new_world_never_labels_the_previous_worlds_rows_with_its_session()
    {
        _hosting = true;
        CreatureAttackSpeed.Set(C(Wolf), 2);
        CreatureSpeedFake.Instances = [I(Wolf, Seq1, 1000, 2)];
        CreatureAttackSpeedRelay.Tick(1);
        _session++;
        Assert.Empty(CreatureAttackSpeedRelay.InitialFor()?.Rows ?? []);
        CreatureAttackSpeedRelay.Tick(2);
        Assert.Empty(LastRemote);
        Assert.Single(_sent);
    }

    [Fact]
    public void Stop_forgets_the_host_copy_even_after_the_client_has_left_host_mode()
    {
        _hosting = true;
        CreatureAttackSpeed.Set(C(Wolf), 2);
        CreatureSpeedFake.Instances = [I(Wolf, Seq1, 1000, 2)];
        CreatureAttackSpeedRelay.Tick(1);
        _hosting = false;
        Events.Post(new ServerStoppingEvent(0, "test"));
        Assert.Empty(LastRemote);
    }

    [Fact]
    public void A_poll_that_finishes_after_world_stop_cannot_republish_the_host_view()
    {
        _hosting = true;
        CreatureAttackSpeed.Set(C(Wolf), 2);
        Swap(typeof(CreatureAttackSpeedRelay), nameof(CreatureAttackSpeedRelay.Poll),
            (Func<CreatureAttackSpeedRelay.Row[]>)(() =>
            {
                CreatureAttackSpeedState.WorldStopping();
                return [R(Wolf, Seq1, 1000, 2)];
            }));
        CreatureAttackSpeedRelay.Tick(1);
        Assert.Empty(LastRemote);
        Assert.Empty(CreatureAttackSpeedRelay.Playing);
        Assert.Empty(_sent);
    }

    [Fact]
    public void A_gap_on_the_authority_withdraws_the_unprovable_view()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2);
        Replica(Wolf, 42, peer: 7);
        CreatureSpeedFake.Instances = [I(Wolf, Seq1, 1000, 2)];
        CreatureAttackSpeedRelay.Tick(1);
        Assert.Single(CreatureAttackSpeedRelay.ForPeer(_sent.Single(), 7).Rows);
        Replica(0, 0, peer: 7, kind: 5);
        CreatureAttackSpeedRelay.Tick(2);
        Assert.True(_sent[^1].Snapshot);
        Assert.Empty(CreatureAttackSpeedRelay.ForPeer(_sent[^1], 7).Rows);
    }

    [Fact]
    public void Unrelated_replica_churn_does_not_rewrite_an_unchanged_graph_generation()
    {
        _joined = true;
        CreatureAttackSpeedRelay.Receive(Msg(77, 1, true, R(Wolf, Seq1, 1000, 2)));
        Assert.Single(LastRemote);
        var pushes = CreatureSpeedFake.Remote.Count;
        Replica(Bat, 63);
        Replica(Bat, 0, kind: 3);
        Replica(Wolf, 42);
        Assert.Equal(pushes, CreatureSpeedFake.Remote.Count);
        Replica(Wolf, 52);
        Assert.Empty(LastRemote);
    }

    [Fact]
    public void A_failed_idle_recovery_snapshot_is_retried()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2);
        CreatureSpeedFake.Instances = [I(Wolf, Seq1, 1, 2)];
        CreatureAttackSpeedRelay.Tick(1);
        CreatureAttackSpeed.Clear(C(Wolf));
        CreatureSpeedFake.Instances = [];
        CreatureAttackSpeedRelay.Tick(2);
        CreatureAttackSpeedRelay.SendToAllHook = _ => throw new InvalidOperationException("send refused");
        CreatureAttackSpeedRelay.Tick(17);
        CreatureAttackSpeedRelay.SendToAllHook = m => { _sent.Add(m); return 1; };
        CreatureAttackSpeedRelay.Tick(67);
        Assert.True(_sent[^1].Snapshot);
        Assert.Empty(_sent[^1].Rows);
    }

    [Fact]
    public void The_server_cannot_stamp_a_new_bodys_swing_with_the_old_peers_create()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2);
        Replica(Wolf, 42, peer: 7);
        CreatureSpeedFake.Instances = [I(Wolf, Seq1, 1000, 2)];
        CreatureAttackSpeedRelay.Tick(1);
        Assert.Single(CreatureAttackSpeedRelay.ForPeer(_sent.Single(), 7).Rows);
        CreatureSpeedFake.Bodies[Wolf]++;
        CreatureAttackSpeed.Set(C(Wolf), 3);
        CreatureSpeedFake.Instances = [I(Wolf, Seq1, 1000, 3)];
        CreatureAttackSpeedRelay.Tick(2);
        Assert.Empty(CreatureAttackSpeedRelay.ForPeer(_sent[^1], 7).Rows);
        Assert.Empty(CreatureAttackSpeedRelay.ForPeer(CreatureAttackSpeedRelay.InitialFor()!, 7).Rows);
        Replica(Wolf, 43, peer: 7);
        CreatureAttackSpeedRelay.Tick(3);
        Assert.Equal(43u, Assert.Single(CreatureAttackSpeedRelay.ForPeer(_sent[^1], 7).Rows).CreateTick);
    }

    [Fact]
    public void Clear_revokes_even_a_swing_already_ended_on_the_server()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2);
        Replica(Wolf, 42, peer: 7);
        CreatureSpeedFake.Instances = [I(Wolf, Seq1, 1000, 2)];
        CreatureAttackSpeedRelay.Tick(1);
        CreatureAttackSpeedRelay.Receive(CreatureAttackSpeedRelay.ForPeer(_sent.Single(), 7));
        Assert.Single(LastRemote);
        CreatureSpeedFake.Instances = [];
        CreatureAttackSpeedRelay.Tick(2);
        CreatureAttackSpeedRelay.Receive(CreatureAttackSpeedRelay.ForPeer(_sent[^1], 7));
        Assert.Single(LastRemote);
        CreatureAttackSpeed.Clear(C(Wolf));
        CreatureAttackSpeedRelay.Tick(3);
        CreatureAttackSpeedRelay.Receive(CreatureAttackSpeedRelay.ForPeer(_sent[^1], 7));
        Assert.Empty(LastRemote);
    }

    [Fact]
    public void Clear_revokes_an_active_swing_instead_of_keeping_it_for_a_lagging_viewer()
    {
        _hosting = true;
        CreatureAttackSpeed.Set(C(Wolf), 2);
        CreatureSpeedFake.Instances = [I(Wolf, Seq1, 1000, 2)];
        CreatureAttackSpeedRelay.Tick(1);
        Assert.Single(LastRemote);
        CreatureAttackSpeed.Clear(C(Wolf));
        CreatureAttackSpeedRelay.Tick(2);
        Assert.Empty(LastRemote);
        Assert.Empty(CreatureAttackSpeedRelay.Playing);
    }

    [Fact]
    public void Losing_the_final_removal_still_gets_an_empty_snapshot()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2);
        CreatureSpeedFake.Instances = [I(Wolf, Seq1, 1000, 2)];
        Replica(Wolf, 42, peer: 7);
        CreatureAttackSpeedRelay.Tick(1);
        CreatureAttackSpeedRelay.Receive(CreatureAttackSpeedRelay.ForPeer(_sent.Single(), 7));
        Assert.Single(LastRemote);
        CreatureSpeedFake.Instances = [];
        CreatureAttackSpeed.Clear(C(Wolf));
        CreatureAttackSpeedRelay.Tick(2);  // lost
        CreatureAttackSpeedRelay.Tick(17);
        Assert.True(_sent[^1].Snapshot);
        Assert.Empty(_sent[^1].Rows);
        CreatureAttackSpeedRelay.Receive(_sent[^1]);
        Assert.Empty(LastRemote);
        _now += CreatureAttackSpeedRelay.LingerMs + 1;
        CreatureAttackSpeedRelay.Expire();
        Assert.Empty(LastRemote);
    }

    [Fact]
    public void A_gap_cannot_be_healed_by_a_snapshot_older_than_the_missed_change()
    {
        _joined = true;
        CreatureAttackSpeedRelay.Receive(Msg(77, 1, true, R(Wolf, Seq1, 1000, 2)));
        CreatureAttackSpeedRelay.Receive(Msg(77, 3, false, R(Wolf, Seq1, 1000, 1)));
        Assert.Empty(LastRemote);
        CreatureAttackSpeedRelay.Receive(Msg(77, 1, true, R(Wolf, Seq1, 1000, 2)));
        Assert.Empty(LastRemote);
        CreatureAttackSpeedRelay.Receive(Msg(77, 3, true, R(Bat, Seq2, 1000, 2)));
        Assert.Equal([(Bat, Seq2, 1000L, 2f)], LastRemote);
    }

    [Fact]
    public void Current_attacks_have_priority_over_lingering_ones_at_capacity()
    {
        _joined = true;
        var full = Enumerable.Range(0, CreatureAttackSpeedRelay.MaxRows)
            .Select(i => R(Bat, Seq1, i, 2)).ToArray();
        CreatureAttackSpeedRelay.Receive(Msg(51, 1, true, full));
        CreatureAttackSpeedRelay.Receive(Msg(51, 2, false, full.Select(r => r with { Rate = 1 }).ToArray()));
        CreatureAttackSpeedRelay.Receive(Msg(51, 3, false, R(Wolf, Seq1, 2000, 3)));
        Assert.Contains((Wolf, Seq1, 2000L, 3f), LastRemote);
        Assert.True(CreatureAttackSpeedRelay.Playing.Count <= CreatureAttackSpeedRelay.MaxRows);
    }

    [Fact]
    public void A_transient_native_refusal_retries_the_latest_view()
    {
        _joined = true;
        CreatureSpeedFake.Parts &= ~CreatureSpeedNative.Presentation;
        CreatureAttackSpeedRelay.Receive(Msg(51, 1, true, R(Wolf, Seq1, 2000, 3)));
        Assert.Empty(LastRemote);
        CreatureSpeedFake.Parts |= CreatureSpeedNative.Presentation;
        CreatureAttackSpeedRelay.Tick(2);
        Assert.Equal([(Wolf, Seq1, 2000L, 3f)], LastRemote);
    }

    [Fact]
    public void The_message_round_trips_and_bad_input_is_refused()
    {
        _joined = true;
        var m = Msg(0xA1B2C3D4, 42, false, R(Wolf, Seq1, 123456789012, 0.5f), R(Bat, Seq2, -5, 1.0f));
        var w = new NetWriter();
        CreatureAttackSpeedRelay.Encode(w, m);
        var bytes = w.WrittenSpan.ToArray();
        Assert.Equal(1 + 4 + 4 + 1 + 2 + 2 * 24, bytes.Length);
        var r = new NetReader(bytes);
        var back = CreatureAttackSpeedRelay.Decode(ref r);
        Assert.Equal((m.Version, m.Session, m.Seq, m.Snapshot), (back.Version, back.Session, back.Seq, back.Snapshot));
        Assert.Equal(m.Rows, back.Rows);

        var bad = (byte[])bytes.Clone();
        bad[0] = 9;  // another version
        Assert.Throws<NetFormatException>(() =>
        {
            var br = new NetReader(bad);
            CreatureAttackSpeedRelay.Decode(ref br);
        });
        bad = (byte[])bytes.Clone();
        bad[9] = 2;  // a kind that is neither snapshot nor changes
        Assert.Throws<NetFormatException>(() =>
        {
            var br = new NetReader(bad);
            CreatureAttackSpeedRelay.Decode(ref br);
        });
        bad = (byte[])bytes.Clone();
        BitConverter.TryWriteBytes(bad.AsSpan(10), (ushort)(CreatureSpeedNative.MaxInstances + 1));
        Assert.Throws<NetFormatException>(() =>
        {
            var br = new NetReader(bad);
            CreatureAttackSpeedRelay.Decode(ref br);
        });
    }

    [Fact]
    public void A_server_sends_numbered_changes_and_snapshots_that_take_no_number()
    {
        CreatureAttackSpeed.Set(C(Wolf), 0.5);
        CreatureSpeedFake.Instances = [I(Wolf, Seq1, 1000, 0.5f)];
        CreatureAttackSpeedRelay.Tick(1);
        var first = Assert.Single(_sent);
        Assert.False(first.Snapshot);
        Assert.Equal(1u, first.Seq);
        Assert.Equal([R(Wolf, Seq1, 1000, 0.5f)], first.Rows);

        CreatureAttackSpeedRelay.Tick(2);  // nothing changed: nothing sent
        Assert.Single(_sent);

        CreatureSpeedFake.Instances = [I(Wolf, Seq2, 2000, 0.5f)];  // the first swing ended, the next began
        CreatureAttackSpeedRelay.Tick(3);
        Assert.Equal(2u, _sent[^1].Seq);
        Assert.Equal([R(Wolf, Seq2, 2000, 0.5f), R(Wolf, Seq1, 1000, 1.0f)], _sent[^1].Rows);

        CreatureAttackSpeedRelay.Tick(17);  // the snapshot step: the last change's number, none of its own
        var snap = _sent[^1];
        Assert.True(snap.Snapshot);
        Assert.Equal(2u, snap.Seq);
        Assert.Equal([R(Wolf, Seq2, 2000, 0.5f)], snap.Rows);

        var initial = CreatureAttackSpeedRelay.InitialFor()!;  // a client's handshake: the same view, the same number
        Assert.Equal((true, 2u), (initial.Snapshot, initial.Seq));
        Assert.Equal(snap.Rows, initial.Rows);
        CreatureSpeedFake.Instances = [];
        CreatureAttackSpeedRelay.Tick(18);
        Assert.Equal(3u, _sent[^1].Seq);  // numbering stays whole for the other clients
    }

    [Fact]
    public void A_server_with_no_rates_sends_only_an_empty_join_snapshot()
    {
        CreatureSpeedFake.Instances = [I(Wolf, Seq1, 1000, 0.5f)];  // (not this process's: nothing set)
        for (ulong s = 1; s <= 60; s++) CreatureAttackSpeedRelay.Tick(s);
        Assert.Empty(_sent);
        var initial = CreatureAttackSpeedRelay.InitialFor()!;
        Assert.True(initial.Snapshot);
        Assert.Empty(initial.Rows);
        Assert.Equal(0u, initial.Seq);
    }

    [Fact]
    public void A_client_world_stop_cannot_rebind_a_kept_attack_before_the_next_handshake()
    {
        _joined = true;
        CreatureAttackSpeedRelay.Receive(Msg(77, 4, true, R(Wolf, Seq1, 1000, 2)));
        Assert.Single(LastRemote);
        // The native client world can stop before the network disconnect callback.
        Replica(0, 0, kind: 4);
        Replica(Wolf, 42);
        Assert.Empty(LastRemote);
        Assert.Empty(CreatureAttackSpeedRelay.Playing);
        CreatureAttackSpeedRelay.Receive(Msg(78, 0, true, R(Wolf, Seq1, 1000, 3)));
        Assert.Equal(3f, Assert.Single(LastRemote).Item4);
    }

    [Fact]
    public void A_handshake_before_the_player_keeps_the_snapshot_for_the_replica()
    {
        _joined = true;
        Replica(0, 0, kind: 4);
        // the client's Kiln handshake is done while it still loads (no player, no creature replica yet)
        CreatureAttackSpeedRelay.Receive(Msg(77, 4, true, R(Wolf, Seq1, 1000, 0.5f), R(Bat, Seq2, 50, 2.0f)));
        Assert.Equal(2, CreatureAttackSpeedRelay.Playing.Count);
        Assert.Empty(LastRemote);
        Replica(Bat, 42);
        Replica(Wolf, 42);
        Assert.Equal([(Bat, Seq2, 50L, 2.0f), (Wolf, Seq1, 1000L, 0.5f)], LastRemote);
        // the next change continues the snapshot's numbering
        CreatureAttackSpeedRelay.Receive(Msg(77, 5, false, R(Bat, Seq2, 50, 1.0f)));
        Assert.Equal(0L, CreatureAttackSpeedRelay.Playing[(Wolf, Seq1, 1000)].EndedAt);
        Assert.NotEqual(0L, CreatureAttackSpeedRelay.Playing[(Bat, Seq2, 50)].EndedAt);  // ended, kept a while
    }

    [Fact]
    public void A_change_out_of_order_waits_for_the_next_snapshot_and_a_reordered_clear_leaves_nothing_stale()
    {
        _joined = true;
        CreatureAttackSpeedRelay.Receive(Msg(77, 1, true));                                  // the join: nothing yet
        CreatureAttackSpeedRelay.Receive(Msg(77, 3, false, R(Wolf, Seq1, 1000, 1.0f)));      // the clear came first
        CreatureAttackSpeedRelay.Receive(Msg(77, 2, false, R(Wolf, Seq1, 1000, 0.5f)));      // then the set: a gap, ignored
        Assert.Empty(CreatureAttackSpeedRelay.Playing);
        CreatureAttackSpeedRelay.Receive(Msg(77, 3, true));                                  // the snapshot heals it
        Assert.Empty(CreatureAttackSpeedRelay.Playing);
        CreatureAttackSpeedRelay.Receive(Msg(77, 4, false, R(Wolf, Seq2, 2000, 0.5f)));
        Assert.Single(CreatureAttackSpeedRelay.Playing);
        CreatureAttackSpeedRelay.Receive(Msg(77, 2, true, R(Wolf, Seq1, 1000, 0.5f)));       // an older snapshot: ignored
        Assert.False(CreatureAttackSpeedRelay.Playing.ContainsKey((Wolf, Seq1, 1000)));
    }

    [Fact]
    public void Another_session_drops_what_was_kept_and_leaving_the_server_clears()
    {
        _joined = true;
        CreatureAttackSpeedRelay.Receive(Msg(77, 9, true, R(Wolf, Seq1, 1000, 0.5f)));
        CreatureAttackSpeedRelay.Receive(Msg(78, 1, false, R(Bat, Seq2, 50, 2.0f)));  // a restarted server: numbering anew
        Assert.Equal([(Bat, Seq2, 50L)], CreatureAttackSpeedRelay.Playing.Keys);
        CreatureAttackSpeedRelay.ClearRemote();
        Assert.Empty(CreatureAttackSpeedRelay.Playing);
        Assert.Empty(LastRemote);
    }

    [Fact]
    public void An_ended_instance_lingers_then_goes()
    {
        _joined = true;
        CreatureAttackSpeedRelay.Receive(Msg(77, 1, false, R(Wolf, Seq1, 1000, 0.5f)));
        CreatureAttackSpeedRelay.Receive(Msg(77, 2, false, R(Wolf, Seq1, 1000, 1.0f)));
        _now += CreatureAttackSpeedRelay.LingerMs;
        CreatureAttackSpeedRelay.Tick(5);
        Assert.Single(CreatureAttackSpeedRelay.Playing);  // its own playback is behind the server's
        _now += 1;
        CreatureAttackSpeedRelay.Tick(6);
        Assert.Empty(CreatureAttackSpeedRelay.Playing);
        Assert.Empty(LastRemote);
    }

    [Fact]
    public void Bad_rows_are_never_played()
    {
        _joined = true;
        CreatureAttackSpeedRelay.Receive(Msg(77, 1, true,
            R(0, Seq1, 1, 0.5f), R(1023, Seq1, 1, 2f), R(Wolf, 0, 1, 0.5f), R(Wolf, Seq1, 1, float.NaN), R(Wolf, Seq1, 2, 0f), R(Wolf, Seq1, 3, -1f),
            R(Wolf, Seq1, 4, float.PositiveInfinity), R(Wolf, Seq1, 5, 1.0f), R(Wolf, Seq1, 6, 0.5f)));
        Assert.Equal([(Wolf, Seq1, 6L)], CreatureAttackSpeedRelay.Playing.Keys);
    }

    [Fact]
    public void A_host_plays_its_authority_once_and_ignores_its_own_copies()
    {
        _hosting = true;
        CreatureAttackSpeed.Set(C(Wolf), 0.5);
        CreatureSpeedFake.Instances = [I(Wolf, Seq1, 1000, 0.5f)];
        CreatureAttackSpeedRelay.Tick(1);
        Assert.Single(_sent);  // its joined clients get it
        Assert.Equal([(Wolf, Seq1, 1000L, 0.5f)], LastRemote);  // its own client world: in process
        Assert.Equal(3u, CreatureSpeedFake.LastLocalIncarnation);
        var pushes = CreatureSpeedFake.Remote.Count;
        CreatureAttackSpeedRelay.Receive(_sent[^1]);  // the copy kiln.net would echo: ignored
        CreatureAttackSpeedRelay.Receive(CreatureAttackSpeedRelay.InitialFor()!);  // an echoed snapshot too
        Assert.Equal(pushes, CreatureSpeedFake.Remote.Count);
        // a late copy from the world this host ran before (another session number) must not empty its list
        CreatureAttackSpeedRelay.Receive(Msg(_sent[^1].Session + 1, 9, false, R(Bat, Seq2, 50, 2.0f)));
        Assert.Equal(pushes, CreatureSpeedFake.Remote.Count);
        Assert.Equal([(Wolf, Seq1, 1000L, 0.5f)], LastRemote);
        Assert.Single(CreatureAttackSpeedRelay.Playing);
        Assert.Equal(1, CreatureAttackSpeedRelay.Playing.Count(p => p.Value.Rate == 0.5f));
    }

    [Fact]
    public void Menu_host_A_menu_join_host_B_and_A_again_in_one_process()
    {
        // host A
        _hosting = true;
        _session = 1;
        CreatureAttackSpeed.Set(C(Wolf), 0.5);
        CreatureSpeedFake.Instances = [I(Wolf, Seq1, 1000, 0.5f)];
        CreatureAttackSpeedRelay.Tick(1);
        Assert.Equal(1u, _sent[^1].Seq);
        Assert.Single(CreatureAttackSpeedRelay.Playing);

        // back to the menu: A's world stops
        Events.Post(new ServerStoppingEvent(0, "test"));
        CreatureSpeedFake.Instances = [];
        Assert.Empty(CreatureSpeedFake.Last);
        Assert.Empty(CreatureAttackSpeedRelay.Playing);
        _hosting = false;

        // join someone's server
        _joined = true;
        Assert.Throws<InvalidOperationException>(() => CreatureAttackSpeed.Set(C(Wolf), 2.0));
        CreatureAttackSpeed.Clear(C(Wolf));
        CreatureAttackSpeedRelay.Receive(Msg(0xBEEF, 5, true, R(Bat, Seq2, 50, 2.0f)));
        Assert.Equal([(Bat, Seq2, 50L)], CreatureAttackSpeedRelay.Playing.Keys);
        CreatureAttackSpeedRelay.ClearRemote();  // leaving it (kiln.net's Disconnected)
        _joined = false;

        // host B: a new server world session
        _hosting = true;
        _session = 2;
        CreatureSpeedFake.Bodies[Wolf] = 3;  // the same id and incarnation as in A
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Wolf)));
        CreatureAttackSpeed.Set(C(Bat), 4.0);
        CreatureSpeedFake.Instances = [I(Bat, Seq2, 70, 4.0f)];
        CreatureAttackSpeedRelay.Tick(2);
        Assert.Equal(1u, _sent[^1].Seq);  // numbering anew
        Assert.Equal([(Bat, Seq2, 70L)], CreatureAttackSpeedRelay.Playing.Keys);
        Assert.Equal([(Bat, 1u, 4.0f)], CreatureSpeedFake.Last);
        Events.Post(new ServerStoppingEvent(0, "test"));
        CreatureSpeedFake.Instances = [];

        // A again
        _session = 3;
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Wolf)));
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Bat)));
        CreatureAttackSpeed.Set(C(Wolf), 0.5);
        CreatureSpeedFake.Instances = [I(Wolf, Seq1, 9000, 0.5f)];
        CreatureAttackSpeedRelay.Tick(3);
        Assert.Equal(1u, _sent[^1].Seq);
        Assert.Equal([(Wolf, Seq1, 9000L)], CreatureAttackSpeedRelay.Playing.Keys);
        Assert.Equal([(Wolf, 3u, 0.5f)], CreatureSpeedFake.Last);
    }
}
