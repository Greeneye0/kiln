// SPDX-License-Identifier: MIT
// Kiln.CreatureAttackSpeed (kiln.combat.speed's creature members, since 0.2.0-dev.33.3) on a fake table: the mirror of the
// header, each mod's value and their product, bodies (the lifetime ledger's incarnation), unload, refused values, missing
// parts, worlds, the capability rows and refusal of unverified joined playback.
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
    public static int RemoteCalls;

    public static void Reset()
    {
        RemoteCalls = 0;
        Parts = CreatureSpeedNative.Authority | CreatureSpeedNative.Ledger;
        Detail = "";
        Bodies.Clear();
        IncarnationRc = 0;
        SetRc = 0;
        Pushed.Clear();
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
        *count = 0;  // no simulated attack is playing in this fake
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetRemote(CreatureSpeedNative.Instance* rows, uint count)
    {
        if ((count > 0 && rows == null) || count > CreatureSpeedNative.MaxInstances) return CreatureSpeedNative.ErrInvalidArgument;
        RemoteCalls++;
        return count == 0 ? CreatureSpeedNative.Ok : CreatureSpeedNative.ErrUnavailable;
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
        Assert.Equal(20, (int)((byte*)&i.LocalIncarnation - (byte*)&i));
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
        _other = HostAccess.CreateContext(new ModInfo("other", "Other", "1.0.0", "."), 78, ".");
    }

    public override void Dispose()
    {
        CreatureAttackSpeedState.Reset();
        base.Dispose();
    }

    private void As(ModContext mod) => HostAccess.Current = mod;
    private static EntityRef C(uint id) => new(new EntityId(id), 0);

    // 1.0: a gone mod changes no creature from a continuation; the retired instance keeps its "is unloading" refusal
    [Fact]
    public void A_mod_that_unloaded_sets_no_creature_speed()
    {
        var old = HostAccess.CreateContext(new ModInfo("late-speed", "late-speed", "1.0.0", "."), 81, ".");
        HostAccess.Current = null;
        Kiln.TestKit.LateCalls.LateCall(old, () => CreatureAttackSpeed.Set(C(Wolf), 2), () => CreatureSpeedFake.Pushed.Count,
            refused: Kiln.TestKit.LateCalls.IsUnloadingRefusal);
        Assert.Empty(CreatureSpeedFake.Last);
    }

    [Fact]
    public void Retiring_before_the_first_new_world_tick_cannot_republish_an_old_owner()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2);
        As(_other);
        CreatureAttackSpeed.Set(C(Troll), 3);
        _session++;
        CreatureSpeedFake.Pushed.Clear();
        Mod.Retire();
        Assert.Empty(CreatureSpeedFake.Last);
    }

    [Fact]
    public void Stop_is_terminal_even_if_a_later_stopping_handler_tries_to_set()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2);
        Events.Post(new ServerStoppingEvent(0, "test"));
        Assert.False(CreatureAttackSpeed.Available);
        AssertUnavailable("combat.creature_speed", () => CreatureAttackSpeed.Set(C(Wolf), 2));
        Assert.Empty(CreatureSpeedFake.Last);
        _session++;
        CreatureAttackSpeed.Set(C(Wolf), 2);
        Assert.Single(CreatureSpeedFake.Last);
    }

    [Fact]
    public void Cleanup_after_host_stop_is_quiet_on_the_menu_thread()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2);
        Events.Post(new ServerStoppingEvent(0, "menu"));
        Backend.ServerWorldThread = false;
        var pushes = CreatureSpeedFake.Pushed.Count;
        CreatureAttackSpeed.Clear(C(Wolf));
        Assert.Equal(pushes, CreatureSpeedFake.Pushed.Count);
        Assert.Empty(CreatureSpeedFake.Last);
    }

    [Fact]
    public void A_deferred_install_refusal_retires_the_product()
    {
        CreatureAttackSpeed.Set(C(Wolf), 2);
        CreatureSpeedFake.Parts = CreatureSpeedNative.Ledger;
        CreatureSpeedFake.Detail = "the graph wrap failed";
        CreatureSpeedFake.Pushed.Clear(); // native refusal retires its table
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Wolf)));
        Step(7);
        Assert.Empty(CreatureAttackSpeedState.Applied);
        Assert.Contains("graph wrap", CreatureAttackSpeed.Reason);
        CreatureSpeedFake.Parts |= CreatureSpeedNative.Authority;
        CreatureAttackSpeed.Set(C(Wolf), 2);
        Assert.Single(CreatureSpeedFake.Last);
    }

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
        var refused = Assert.Throws<InvalidOperationException>(() => CreatureAttackSpeed.Set(C(Wolf), 3));
        Assert.StartsWith("CreatureAttackSpeed.Set: ", refused.Message);  // a mod's log names the API like every other refusal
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

    /// <summary>kiln.spawn without a stamp for any creature (one the save loaded) and kiln.world's incarnations, whose ledger can
    /// have no answer for a moment (busy through every try).</summary>
    private sealed class LoadedCreatures : IEntityStampSource, IEntityIncarnationSource
    {
        public bool Busy;
        public uint Incarnation = 3;
        public ulong WorldSession = 7;

        public EntitySerialAnswer Query(EntityId entity, out ulong stamp)
        {
            stamp = 0;
            return EntitySerialAnswer.Alive;
        }

        public ulong StampOf(EntityId entity) => Busy ? 0 : IdentitySources.IncarnationStamp(WorldSession, Incarnation);
        public ulong Session() => WorldSession;
    }

    private static void WithLoadedCreatures(Action<LoadedCreatures> body)
    {
        EntitySourceOrder[] places = [EntitySourceOrder.Players, EntitySourceOrder.Items, EntitySourceOrder.Spawn];
        var entities = IdentitySources.Entities;
        var sources = places.Select(IdentitySources.EntitySource).ToArray();
        var incarnations = IdentitySources.Incarnations;
        var world = new LoadedCreatures();
        try
        {
            IdentitySources.Entities = null;
            foreach (var p in places) IdentitySources.SetEntitySource(p, null);
            IdentitySources.SetEntitySource(EntitySourceOrder.Spawn, world);
            IdentitySources.Incarnations = world;
            body(world);
        }
        finally
        {
            IdentitySources.Entities = entities;
            for (var i = 0; i < places.Length; i++) IdentitySources.SetEntitySource(places[i], sources[i]);
            IdentitySources.Incarnations = incarnations;
        }
    }

    // 1.0 review (v1-entityref-alive R1): a creature the save loaded is known by kiln.world's incarnation. A Set or Clear with
    // its ref while kiln.world has no answer for EntityRef.Of (that tells nothing, as IsAlive answers then) still sets and
    // clears; before, both were dropped without a word. A rate set from a ref without a serial reads back with the stamped one.
    [Fact]
    public void A_loaded_creatures_rate_is_set_read_and_cleared_while_kiln_world_has_no_answer() => WithLoadedCreatures(world =>
    {
        var wolf = EntityRef.Of(new EntityId(Wolf));
        Assert.True(IdentitySources.IsIncarnationStamp(wolf.Serial));
        world.Busy = true;
        CreatureAttackSpeed.Set(wolf, 2.0);
        Assert.Equal([(Wolf, 3u, 2f)], CreatureSpeedFake.Last);
        Assert.Equal(2.0, CreatureAttackSpeed.Get(wolf));
        CreatureAttackSpeed.Clear(wolf);
        Assert.Empty(CreatureSpeedFake.Last);

        CreatureAttackSpeed.Set(C(Wolf), 1.5);  // no serial in the ref, and none from kiln.world now
        world.Busy = false;
        Assert.Equal(1.5, CreatureAttackSpeed.Get(wolf));
        Assert.Equal(1.5, CreatureAttackSpeed.Get(C(Wolf)));
        world.Incarnation = 4;  // another creature has the id now: its stamp is another
        Assert.Equal(1.0, CreatureAttackSpeed.Get(EntityRef.Of(new EntityId(Wolf))));
    });

    // 1.0 review (v1-entityref-alive R2): a ref kept from an earlier server world (a hosted game's next world, where the id is
    // a creature again) names another creature, also while kiln.world has no answer for EntityRef.Of in the new world
    // (IsAlive's rule, IdentitySources.SameEntity): Set and Clear change nothing there. Before, the rate went onto whatever
    // creature had the id in the new world.
    [Fact]
    public void A_loaded_creatures_ref_of_an_earlier_world_sets_nothing_while_kiln_world_has_no_answer() => WithLoadedCreatures(world =>
    {
        var wolf = EntityRef.Of(new EntityId(Wolf));
        world.WorldSession = 8;
        world.Busy = true;
        CreatureAttackSpeed.Set(wolf, 2.0);
        Assert.Empty(CreatureSpeedFake.Last);
        world.Busy = false;  // kiln.world answers: another world's stamp, another creature
        CreatureAttackSpeed.Set(wolf, 2.0);
        Assert.Empty(CreatureSpeedFake.Last);
        CreatureAttackSpeed.Set(EntityRef.Of(new EntityId(Wolf)), 1.5);  // a ref of this world
        Assert.Equal([(Wolf, 3u, 1.5f)], CreatureSpeedFake.Last);
    });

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
    public void The_remote_slot_rejects_nonempty_lists_even_on_a_host()
    {
        CreatureSpeedFake.Parts |= CreatureSpeedNative.Presentation;
        var row = new CreatureSpeedNative.Instance { Entity = Wolf, Sequence = 1, TriggerTime = 5, Rate = 2 };
        var remote = CreatureSpeedNative.M->SetRemoteCreatureInstances;
        Assert.Equal(CreatureSpeedNative.ErrUnavailable, remote(&row, 1));
        Assert.Equal(CreatureSpeedNative.Ok, remote(null, 0));
    }

    [Fact]
    public void Only_a_host_with_a_live_authority_can_present_a_matching_swing()
    {
        CreatureSpeedFake.Parts |= CreatureSpeedNative.Presentation;
        Assert.True(CreatureAttackSpeed.PresentationAvailable);
        CreatureAttackSpeed.Set(C(Wolf), 2);
        Events.Post(new ServerStoppingEvent(0, "test"));
        CreatureSpeedFake.Parts &= ~CreatureSpeedNative.Ledger;
        Assert.False(CreatureAttackSpeed.PresentationAvailable);

        // Even a matching CREATE tick and sequence could belong to the previous
        // body. No message from the former world can authorize playback here.
        _joined = true;
        Assert.False(CreatureAttackSpeed.PresentationAvailable);
        Assert.Contains("body at creation", CreatureAttackSpeed.Reason);
        Assert.Equal(0, CreatureSpeedFake.RemoteCalls);
        _joined = false;
        _session++;
        CreatureSpeedFake.Parts |= CreatureSpeedNative.Ledger;
        Assert.True(CreatureAttackSpeed.PresentationAvailable);
        Assert.Equal(1.0, CreatureAttackSpeed.Get(C(Wolf)));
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
