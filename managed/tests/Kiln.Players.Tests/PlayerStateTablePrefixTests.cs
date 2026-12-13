// SPDX-License-Identifier: MIT
using System.Reflection;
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

    private static readonly FieldInfo TableField =
        typeof(PlayerStates).GetField("_table", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly FieldInfo LookedField =
        typeof(PlayerStates).GetField("_looked", BindingFlags.NonPublic | BindingFlags.Static)!;

    private readonly IKilnBackend _savedBackend = Backend.Current;
    private readonly FakeBackend _backend = new();

    public PlayerStateTablePrefixTests()
    {
        Backend.Current = _backend;
        ResetCaches();
    }

    public void Dispose()
    {
        ResetCaches();
        Backend.Current = _savedBackend;
    }

    private static void ResetCaches()
    {
        TableField.SetValue(null, Pointer.Box(null, typeof(PlayerStates.Native.Table*)));
        LookedField.SetValue(null, false);
        PlayerGearVisibilityRuntime.ResetForTests();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(PlayerStates.Native.Status* s)
    {
        if (s == null || s->Size < (uint)sizeof(PlayerStates.Native.Status)) return 1;
        s->Reflection = 1;
        s->Sources = 1;
        return 0;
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

    [Fact]
    public void Older_v1_playerstate_tables_stay_usable_while_absent_tail_members_fail_closed()
    {
        var table = new PlayerStates.Native.Table
        {
            Header = new ServiceHeader { Version = 1 },
            GetStatus = &FakeStatus,
            InputFields = &FakeInputFields,
            InputSession = &FakeInputSession,
        };
        var baseSize = (uint)Marshal.OffsetOf<PlayerStates.Native.Table>(nameof(PlayerStates.Native.Table.ClientActionHold));
        var dev3238Size = (uint)Marshal.OffsetOf<PlayerStates.Native.Table>(nameof(PlayerStates.Native.Table.InputFields));
        var dev33PreGearSize = (uint)sizeof(PlayerStates.Native.Table);

        _backend.Tables["kiln.playerstate"] = (nint)(&table);

        // 136-byte original v1 table (before ClientActionHold/Aim/Attributes/Input/Gear) stays usable.
        table.Header.Size = baseSize;
        ResetCaches();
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
        ResetCaches();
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
        ResetCaches();
        Assert.True(PlayerStates.TableHere);
        Assert.Equal(PlayerInputFields.Move | PlayerInputFields.Look, PlayerStates.InputFields);
        Assert.Equal(new EntityId(1), PlayerStates.InputSessionOf(new EntityId(1))?.Entity);
        Assert.False(PlayerGearVisibilityRuntime.CurrentBackend.TablePresent);
        Assert.Equal("this kiln-players.dll does not expose per-slot gear visibility",
            PlayerGearVisibilityRuntime.CurrentBackend.UnavailableReason);

        // Truncated table shorter than the original v1 prefix is refused.
        table.Header.Size = baseSize - 1;
        ResetCaches();
        Assert.False(PlayerStates.TableHere);
        Assert.False(PlayerStates.Available);
        Assert.Equal("needs kiln.playerstate", PlayerGearVisibilityRuntime.CurrentBackend.UnavailableReason);
    }
}
