// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.PlayerTests;

/// <summary>Verifies kiln.playerstate v1 prefix compatibility across pre-dev.33 and dev.33 table sizes.</summary>
public sealed unsafe class PlayerStateTablePrefixTests : IDisposable
{
    private sealed class FakeBackend : IKilnBackend
    {
        public Dictionary<string, nint> Tables { get; } = new(StringComparer.Ordinal);
        public string Version => "test";
        public bool IsTickThread => true;
        public bool OnServerWorldThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => Tables.TryGetValue(name, out var p) ? p : 0;
    }

    private readonly IKilnBackend _savedBackend = Backend.Current;
    private readonly FakeBackend _backend = new();

    public PlayerStateTablePrefixTests()
    {
        Backend.Current = _backend;
        PlayerStateTestTable.ResetCaches();
    }

    public void Dispose()
    {
        PlayerStateTestTable.ResetCaches();
        Backend.Current = _savedBackend;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeInputFields() => (uint)(PlayerInputFields.Move | PlayerInputFields.Look);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeInputSession(uint entity, PlayerStates.Native.InputSessionData* session)
    {
        if (session == null || entity == 0) return 2;
        *session = new PlayerStates.Native.InputSessionData { WorldSession = 9, JoinedStep = 4, Entity = entity, Connection = 64, Peer = 7 };
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpellTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint, uint, PlayerStates.Native.Equipment*, int> Read;
    }

    private static int _fullReads, _fastReads;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Full(uint entity, PlayerStates.Native.Equipment* q)
    {
        ++_fullReads;
        q->Count = entity == 2 ? 12u : 16u;
        q->Items[0] = 71;
        q->Items[9] = 18;
        q->Items[15] = 10;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Selected(uint entity, uint mask, PlayerStates.Native.Equipment* q)
    {
        ++_fastReads;
        if (mask != ((1u << 12) | (1u << 15)) || q->Size != sizeof(PlayerStates.Native.Equipment)) return 1;
        q->Count = 16;
        q->Items[15] = 20;
        q->Items[12] = 21;
        q->HeldItem = 22;
        return 0;
    }

    [Fact]
    public void Spell_reads_resolve_only_the_requested_slots_and_fall_back_on_older_hosts()
    {
        var table = new PlayerStates.Native.Table
        {
            Header = new ServiceHeader { Version = 1, Size = (uint)sizeof(PlayerStates.Native.Table) },
            GetStatus = &PlayerStateTestTable.GetStatus,
            GetEquipment = &Full,
        };
        var selected = new SpellTable
        {
            Header = new ServiceHeader { Version = 1, Size = (uint)sizeof(SpellTable) },
            Read = &Selected,
        };
        _backend.Tables["kiln.playerstate"] = (nint)(&table);
        _backend.Tables["kiln.internal.spell_equipment"] = (nint)(&selected);
        _fastReads = _fullReads = 0;
        var who = new EntityId(1);
        Assert.True(PlayerStates.TryGetSpellEquipment(who, out var spell, out var ranged, out var held, out _));
        Assert.Equal((1, 0, 20u, 21u, 22u), (_fastReads, _fullReads, spell, ranged, held));
        Assert.Equal(10u, PlayerStates.EquipmentOf(who)![PlayerEquipSlot.Spell].Id);
        selected.Header.Size = 8;
        PlayerStateTestTable.ResetCaches();
        Assert.True(PlayerStates.TryGetSpellEquipment(who, out spell, out _, out _, out _));
        Assert.Equal(10u, spell);
        Assert.Equal((1, 2), (_fastReads, _fullReads));
        // A shorter reflected slot list cannot say that this player has no spell equipped.
        Assert.False(PlayerStates.TryGetSpellEquipment(new EntityId(2), out _, out _, out _, out var unavailable));
        Assert.True(unavailable);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int WornState(uint* entities, uint count, uint want, PlayerStates.Native.Snapshot* snapshot)
    {
        if (count != 1 || want != (PlayerStates.Native.WantActor | PlayerStates.Native.WantVitals)) return 1;
        if (*entities == 1) snapshot->HasVitals = 1;  // zero health, even with the actor flags missing
        return 0;
    }

    [Fact]
    public void Worn_reads_need_no_full_snapshot_and_distinguish_zero_health_from_unknown()
    {
        var table = new PlayerStates.Native.Table
        {
            Header = new ServiceHeader { Version = 1, Size = (uint)sizeof(PlayerStates.Native.Table) },
            GetStatus = &PlayerStateTestTable.GetStatus, GetEquipment = &Full, Scan = &WornState,
        };
        _backend.Tables["kiln.playerstate"] = (nint)(&table);
        var who = new EntityId(1);
        Span<uint> slots = stackalloc uint[10];
        Assert.True(PlayerStates.TryGetWornItems(who, slots));
        Assert.Equal(71u, slots[0]);
        Assert.Equal(18u, slots[9]);
        Assert.False(PlayerStates.CanShowWorn(who));
        Assert.Null(PlayerStates.CanShowWorn(new EntityId(2)));
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (var n = 0; n < 100; n++)
        {
            PlayerStates.TryGetWornItems(who, slots);
            PlayerStates.CanShowWorn(who);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static uint _handle, _gameplay;
    private static ulong _joined;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ListPlayers(uint flags, Players.NativePlayer* rows, uint capacity, uint* count)
    {
        *count = 16;
        if (capacity < *count) return 5;
        for (uint i = 0; i < *count; ++i)
            rows[i] = new Players.NativePlayer
            {
                Entity = i + 1, Slot = i, State = (uint)PlayerState.InGame, AccountId = i + 1,
                Flags = _gameplay, Handle = i == 15 ? _handle : i + 1, JoinedStep = i == 15 ? _joined : 1,
            };
        return 0;
    }

    [Fact]
    public void Sixteen_unchanged_aim_identities_allocate_nothing_and_rejoining_replaces_the_snapshot()
    {
        var field = typeof(Players).GetField("_table", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var saved = field.GetValue(null);
        nint* table = stackalloc nint[14];
        table[2] = (nint)(delegate* unmanaged[Cdecl]<uint, Players.NativePlayer*, uint, uint*, int>)&ListPlayers;
        try
        {
            field.SetValue(null, System.Reflection.Pointer.Box(table, field.FieldType));
            _gameplay = 0;
            _handle = 16;
            _joined = 1;
            var first = Players.InGameIdentities();
            for (var i = 0; i < 20; ++i) Players.InGameIdentities();
            var start = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 200; ++i) Players.InGameIdentities();
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - start);
            Assert.Same(first, Players.InGameIdentities());
            _joined = 100;
            var again = Players.InGameIdentities();
            Assert.NotSame(first, again);
            Assert.Equal(1ul, first[15].JoinedStep);
            Assert.Equal(100ul, again[15].JoinedStep);
            _handle = 80;
            Assert.Equal(80u, Players.InGameIdentities()[15].Handle);
            Assert.Equal(16u, again[15].Handle);
            _gameplay = 0x40;  // the roster now knows that this body is still loading
            Assert.True(Players.InGameIdentities()[15].IsInGameplayKnown);
            Assert.False(Players.InGameIdentities()[15].IsInGameplay);
            _gameplay |= 0x80;
            Assert.True(Players.InGameIdentities()[15].IsInGameplay);
        }
        finally { field.SetValue(null, saved); }
    }

    [Fact]
    public void Older_v1_playerstate_tables_stay_usable_while_absent_tail_members_fail_closed()
    {
        var table = new PlayerStates.Native.Table
        {
            Header = new ServiceHeader { Version = 1 },
            GetStatus = &PlayerStateTestTable.GetStatus,
            InputFields = &FakeInputFields,
            InputSession = &FakeInputSession,
        };
        var baseSize = (uint)Marshal.OffsetOf<PlayerStates.Native.Table>(nameof(PlayerStates.Native.Table.ClientActionHold));
        var dev3238Size = (uint)Marshal.OffsetOf<PlayerStates.Native.Table>(nameof(PlayerStates.Native.Table.InputFields));
        var dev33PreGearSize = (uint)sizeof(PlayerStates.Native.Table);

        _backend.Tables["kiln.playerstate"] = (nint)(&table);

        // 136-byte original v1 table (before ClientActionHold/Aim/Attributes/Input/Gear) stays usable.
        table.Header.Size = baseSize;
        PlayerStateTestTable.ResetCaches();
        Assert.True(PlayerStates.TableHere);
        Assert.True(PlayerStates.Available);
        Assert.Equal(PlayerInputFields.None, PlayerStates.InputFields);
        Assert.Null(PlayerStates.InputSessionOf(new EntityId(1)));
        Assert.Equal(default, PlayerStates.InputOf(default));
        Assert.False(PlayerGearVisibilityRuntime.CurrentBackend.TablePresent);
        Assert.Equal("this kiln-players.dll does not expose per-slot gear visibility",
            PlayerGearVisibilityRuntime.CurrentBackend.UnavailableReason);

        // 192-byte dev.32.38 table (through AttributesBytes, before InputFields) stays usable.
        table.Header.Size = dev3238Size;
        PlayerStateTestTable.ResetCaches();
        Assert.True(PlayerStates.TableHere);
        Assert.True(PlayerStates.Available);
        Assert.True(PlayerStates.Native.Has(PlayerStates.T, &PlayerStates.T->AttributesBytes));
        Assert.False(PlayerStates.Native.Has(PlayerStates.T, &PlayerStates.T->InputFields));
        Assert.Equal(PlayerInputFields.None, PlayerStates.InputFields);
        Assert.Null(PlayerStates.InputSessionOf(new EntityId(1)));
        Assert.Equal("this kiln-players.dll does not expose per-slot gear visibility",
            PlayerGearVisibilityRuntime.CurrentBackend.UnavailableReason);

        // 216-byte dev.33 pre-gear table exposes InputFields/InputSession while gear visibility still refuses.
        table.Header.Size = dev33PreGearSize;
        PlayerStateTestTable.ResetCaches();
        Assert.True(PlayerStates.TableHere);
        Assert.Equal(PlayerInputFields.Move | PlayerInputFields.Look, PlayerStates.InputFields);
        Assert.Equal(new EntityId(1), PlayerStates.InputSessionOf(new EntityId(1))?.Entity);
        Assert.False(PlayerGearVisibilityRuntime.CurrentBackend.TablePresent);
        Assert.Equal("this kiln-players.dll does not expose per-slot gear visibility",
            PlayerGearVisibilityRuntime.CurrentBackend.UnavailableReason);

        // Truncated table shorter than the original v1 prefix is refused.
        table.Header.Size = baseSize - 1;
        PlayerStateTestTable.ResetCaches();
        Assert.False(PlayerStates.TableHere);
        Assert.False(PlayerStates.Available);
        Assert.Equal("needs kiln.playerstate", PlayerGearVisibilityRuntime.CurrentBackend.UnavailableReason);
    }
}
