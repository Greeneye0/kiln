// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    /// <summary>Script the hands visible on this client. Since 1.0.</summary>
    public HarnessRangedWeapons RangedWeapons => new(this);
}

/// <summary>Client observations before the next step, including the local player. Since 1.0.</summary>
public sealed class HarnessRangedWeapons(KilnHarness harness)
{
    private RangedState State => KitFakes.State<RangedState>(harness);

    /// <summary>Number of single reads and whole roster reads so far.</summary>
    public int Reads { get { var state = State; lock (state) return state.Reads; } }

    /// <summary>Set a hand now. Change occupant for a reused id or travel for a teleport.
    /// The getter sees the change immediately. Step the harness to deliver events.</summary>
    public void Set(EntityId player, RangedWeapon weapon, ulong occupant = 1, uint travel = 0)
    {
        if (player.IsNone) throw new ArgumentException("Supply a player.", nameof(player));
        var state = State;
        lock (state)
        {
            var i = Array.FindIndex(state.Rows, row => row.Entity == player.Value);
            if (i < 0) i = Array.FindIndex(state.Rows, row => row.Entity == 0);
            if (i < 0) throw new InvalidOperationException("The client already has sixteen players.");
            state.Rows[i] = new RangedNative.Row
            {
                Entity = player.Value, Step = (uint)weapon.Step, Kind = (uint)weapon.Kind, Item = weapon.Item.Value,
                Slot = (uint)i, Account = occupant, Travel = travel,
            };
        }
    }

    /// <summary>Unload a player.</summary>
    public void Remove(EntityId player)
    {
        var state = State;
        lock (state)
        {
            var i = Array.FindIndex(state.Rows, row => row.Entity == player.Value);
            if (i >= 0) state.Rows[i] = default;
        }
    }

    /// <summary>Start a fresh client world with no players.</summary>
    public void ChangeWorld()
    {
        var state = State;
        lock (state)
        {
            state.Session++;
            Array.Clear(state.Rows);
        }
    }
}

internal sealed class RangedState
{
    internal uint Session = 1;
    internal int Reads;
    internal readonly RangedNative.Row[] Rows = new RangedNative.Row[16];
}

internal sealed unsafe class RangedWeaponsFake : IKitFake
{
    private static RangedNative.Table* _table;
    private static nint _callback;
    public string Service => RangedNative.Service;

    public void Register()
    {
        if (_table == null)
        {
            _table = (RangedNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(RangedNative.Table));
            _table->Header = new() { Size = (uint)sizeof(RangedNative.Table), Version = 1 };
            _table->Read = &Read;
            _table->Watch = &Watch;
        }
        KitBackend.Instance.RegisterTable(Service, (nint)_table);
        FakeTables.Features([Client.RangedWeaponCapability]);
    }

    public void Start(KilnHarness harness) { }
    public void BeforeStep(KilnHarness harness, ulong step) => Frame(0);
    public void End(KilnHarness harness) => Frame(1);
    private static void Frame(uint stopping)
    {
        var fn = (delegate* unmanaged[Cdecl]<uint, void>)Volatile.Read(ref _callback);
        if (fn != null) fn(stopping);
    }

    public void AddCoverage(List<CoverageRow> rows) => rows.Add(new("Ranged weapons", CoverageKind.RecordingFake,
        [Service, Client.RangedWeaponCapability],
        "KilnHarness.RangedWeapons scripts the hands on this client, including travel, reused ids and world changes. " +
        "Step delivers changes. The game supplies prediction and replication only in play."));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Watch(delegate* unmanaged[Cdecl]<uint, void> frame)
    {
        Volatile.Write(ref _callback, (nint)frame);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(uint entity, RangedNative.Row* rows, uint capacity, uint* count, uint* session)
    {
        if (rows == null || count == null || session == null || capacity < (entity == 0 ? 16u : 1u))
            return FakeTables.InvalidArgument;
        *count = *session = 0;
        if (FakeTables.Active(RangedNative.Service) is not { } harness || FakeTables.Off(Client.RangedWeaponCapability))
            return FakeTables.Unavailable;
        var state = KitFakes.State<RangedState>(harness);
        lock (state)
        {
            state.Reads++;
            *session = state.Session;
            foreach (var row in state.Rows)
                if (row.Step != 0 && (entity == 0 || row.Entity == entity)) rows[(*count)++] = row;
        }
        return 0;
    }
}
