// SPDX-License-Identifier: MIT
// Kiln.Gameplay's held client actions (since 0.2.0-dev.32.18; ProtectHolds) on a fake kiln.gameplay.protect table: one
// named filter per input held_input can judge, on while the input is wanted and Kiln.Players can hold it alone; the held
// copy handed to held_decide and its verdict returned; the row gameplay.held_inputs for an older table, an input that
// cannot be read, and no Kiln.Players.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.Contract.Tests;

[Collection("gameplay protect")]
public sealed unsafe class GameplayHeldInputsTests : FakeTableTest
{
    private static readonly string[] Names =
        ["inventoryTransferAction", "sortInventoryAction", "areaDepositPermissionAction", "upgradeStorageAction", "flameAltarAction", "itemAction"];
    private static readonly List<string> Calls = [];
    private static uint _wanted, _unreadable, _cancel;
    private static int _decideRc;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeHeldInput(uint index, ProtectNative.HeldInput* o)
    {
        if (o == null || o->Size < (uint)sizeof(ProtectNative.HeldInput)) return ProtectNative.ErrInvalidArgument;
        if (index >= Names.Length) return ProtectNative.ErrNotFound;
        var bad = (_unreadable & (1u << (int)index)) != 0;
        o->Index = index;
        o->State = bad ? ProtectNative.HeldUnreadable : ProtectNative.HeldReady;
        o->Wanted = !bad && (_wanted & (1u << (int)index)) != 0 ? 1u : 0u;
        o->Bytes = 12;
        Write(o->Action, 48, Names[index]);
        Write(o->Reason, 128, bad ? "kiln.types puts its version elsewhere" : "");
        return ProtectNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeHeldDecide(uint player, uint index, uint version, byte* payload, uint bytes, uint* cancel)
    {
        Calls.Add($"decide {player} {Names[index]} {version} {bytes} {payload[0]}");
        *cancel = _cancel;
        return _decideRc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(ProtectNative.Status* s)
    {
        s->Transfer = s->ContainerOps = s->AltarActions = s->Kinds = s->Objects = s->RankedZones = 1;
        s->HeldInputs = (byte)(_unreadable == 0 ? 1 : 0);
        return 0;
    }

    private static void Write(byte* dst, int capacity, string text)
    {
        var b = System.Text.Encoding.UTF8.GetBytes(text);
        var n = Math.Min(b.Length, capacity - 1);
        for (var i = 0; i < n; i++) dst[i] = b[i];
        dst[n] = 0;
    }

    private sealed class Intake(string? selective = null, string? held = null) : ClientActionDecisions.IIntake
    {
        public void Start() { }
        public string? WhyNotSelective() => selective;
        public string? WhyNotHeld(string action) => selective ?? (held is null ? null : $"{held}: {action}");
    }

    private readonly ClientActionDecisions.IIntake? _intake = ClientActionDecisions.Intake;
    private readonly ProtectNative.Table* _table;

    public GameplayHeldInputsTests()
    {
        Calls.Clear();
        _wanted = _unreadable = _cancel = 0;
        _decideRc = 0;
        _table = Alloc<ProtectNative.Table>();
        _table->Header = new ServiceHeader { Size = (uint)sizeof(ProtectNative.Table), Version = 1 };
        _table->GetStatus = &FakeStatus;
        _table->HeldInputInfo = &FakeHeldInput;
        _table->HeldDecide = &FakeHeldDecide;
        Serve("kiln.gameplay.protect", _table, typeof(ProtectNative), "_t");
        ProtectHolds.ResetForTests();
        ClientActionFilters.ResetForTests();
        ClientActionDecisions.SetIntake(new Intake());
    }

    public override void Dispose()
    {
        ProtectHolds.ResetForTests();
        ClientActionFilters.ResetForTests();
        ClientActionDecisions.SetIntake(_intake);
        base.Dispose();
    }

    private static Capability Row => Capabilities.Get(Gameplay.Caps.HeldInputs);

    [Fact]
    public void Each_input_gets_a_named_filter_that_is_on_while_the_input_is_wanted()
    {
        ProtectHolds.Start();
        Assert.Equal(Names, ProtectHolds.Filters.Select(f => f.Action));
        Assert.Equal(Enumerable.Range(0, Names.Length).Select(i => (uint)i), ProtectHolds.Filters.Select(f => f.Index));
        Assert.All(ProtectHolds.Filters, f => Assert.Contains(f, ClientActionFilters.All));
        Assert.Empty(ClientActionFilters.Wanted());  // nothing judges: nothing is held
        _wanted = 1u << 0 | 1u << 4;
        Assert.Equal(["inventoryTransferAction", "flameAltarAction"], ClientActionFilters.Wanted());
        _wanted = 1u << 5;
        Assert.Equal(["itemAction"], ClientActionFilters.Wanted());
        // Kiln.Players cannot hold one action alone here: none is on
        ClientActionDecisions.SetIntake(new Intake(selective: "no client_action_interest"));
        Assert.Empty(ClientActionFilters.Wanted());
        ClientActionDecisions.SetIntake(null);
        Assert.Empty(ClientActionFilters.Wanted());
        // a second start registers nothing twice
        ProtectHolds.Start();
        Assert.Equal(Names.Length, ClientActionFilters.All.Length);
    }

    [Fact]
    public void A_held_action_goes_to_held_decide_with_its_copy_and_gets_its_verdict()
    {
        ProtectHolds.Start();
        _wanted = 0x3f;
        var payload = new byte[] { 9, 0, 0, 0, 7, 0, 0, 0, 0, 0, 0, 0 };
        _cancel = 1;
        Assert.True(ClientActionFilters.Decide("sortInventoryAction", 2, 7, payload, false));
        Assert.Equal(["decide 2 sortInventoryAction 7 12 9"], Calls);
        _cancel = 0;
        Assert.False(ClientActionFilters.Decide("flameAltarAction", 3, 8, payload, false));
        Assert.Equal("decide 3 flameAltarAction 8 12 9", Calls[^1]);
        // canceled by the generic event already: the game never runs it, nothing more is asked
        Assert.True(ClientActionFilters.Decide("itemAction", 2, 9, payload, true));
        Assert.Equal(2, Calls.Count);
        // another action's name: not this filter's
        Assert.False(ClientActionFilters.Decide("changeEquipmentAction", 2, 10, payload, false));
        Assert.Equal(2, Calls.Count);
        // held_decide cannot judge it: it runs as the game sends it, logged once
        _decideRc = ProtectNative.ErrUnavailable;
        _cancel = 1;
        Assert.False(ClientActionFilters.Decide("inventoryTransferAction", 2, 11, payload, false));
        Assert.False(ClientActionFilters.Decide("inventoryTransferAction", 2, 12, payload, false));
        Assert.Single(Backend.Lines, l => l.Contains("could not be judged", StringComparison.Ordinal));
    }

    [Fact]
    public void The_row_is_available_when_every_input_can_be_held_and_judged()
    {
        ProtectHolds.Start();
        Assert.Equal(CapabilityState.Available, Row.State);
        // an input Kiln.Players cannot hold alone on this build
        ClientActionDecisions.SetIntake(new Intake(held: "kiln.playerstate cannot hold"));
        Step();
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.ServiceOlder), (Row.State, Row.Reason));
        Assert.Contains("inventoryTransferAction", Row.ReasonText, StringComparison.Ordinal);
        ClientActionDecisions.SetIntake(null);
        Step();
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.ServiceMissing), (Row.State, Row.Reason));
        Assert.Contains("Kiln.Players", Row.ReasonText, StringComparison.Ordinal);
        ClientActionDecisions.SetIntake(new Intake());
        Step();
        Assert.Equal(CapabilityState.Available, Row.State);
    }

    [Fact]
    public void A_held_action_that_held_decide_cannot_judge_turns_the_row_off_and_names_it()
    {
        ProtectHolds.Start();
        _wanted = 0x3f;
        Assert.Equal(CapabilityState.Available, Row.State);
        _decideRc = ProtectNative.ErrInvalidArgument;
        Assert.False(ClientActionFilters.Decide("flameAltarAction", 2, 7, new byte[12], false));  // it runs as sent
        Step();
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.Faulted), (Row.State, Row.Reason));
        Assert.Contains("flameAltarAction", Row.ReasonText, StringComparison.Ordinal);
        Assert.Single(Backend.Lines, l => l.Contains("could not be judged", StringComparison.Ordinal));
    }

    [Fact]
    public void An_input_that_cannot_be_read_gets_no_filter_and_turns_the_row_off_with_its_reason()
    {
        _unreadable = 1u << 4;
        ProtectHolds.Start();
        Assert.DoesNotContain("flameAltarAction", ProtectHolds.Filters.Select(f => f.Action));
        Assert.Equal(Names.Length - 1, ProtectHolds.Filters.Count);
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.Faulted), (Row.State, Row.Reason));
        Assert.Contains("flameAltarAction: kiln.types puts its version elsewhere", Row.ReasonText, StringComparison.Ordinal);
    }

    [Fact]
    public void An_older_table_or_none_registers_nothing_and_the_row_says_why()
    {
        // a table that ends at denies_any (0.2.0-dev.32.17); read first at full size, as GameplayProtectTests does
        // (Services.Get refuses a table smaller than the struct)
        var t = ProtectNative.T;
        Assert.True(t == _table);
        t->Header.Size = (uint)(sizeof(ProtectNative.Table) - 2 * sizeof(nint));
        ProtectHolds.Start();
        Assert.Empty(ProtectHolds.Filters);
        Assert.Empty(ClientActionFilters.All);
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.ServiceOlder), (Row.State, Row.Reason));
        Assert.Contains("0.2.0-dev.32.18", Row.ReasonText, StringComparison.Ordinal);
        ProtectHolds.ResetForTests();
        Swap(typeof(ProtectNative), "_t", Box<ProtectNative.Table>(null));
        Backend.Tables.Remove("kiln.gameplay.protect");
        ProtectHolds.Start();
        Assert.Empty(ProtectHolds.Filters);
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.ServiceMissing), (Row.State, Row.Reason));
        // no table: a filter asks nothing, is never on, and lets the action run
        var f = new ProtectHolds.Filter(0, "inventoryTransferAction");
        Assert.False(f.On);
        Assert.False(f.Decide(2, 7, new byte[12], false));
        Assert.Empty(Calls);
    }

    // 0.2.0-dev.33.22: the client's locked prompt is not built, so its row is "not in this version", not an older service.
    [Fact]
    public void The_client_prompt_row_is_not_in_this_version()
    {
        Gameplay.Rows.Refresh();
        var row = Capabilities.Get(Gameplay.Caps.ObjectsClient);
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.Reserved), (row.State, row.Reason));
        Assert.StartsWith("not in this version:", row.ReasonText, StringComparison.Ordinal);
        Assert.False(Capabilities.IsHeld(Gameplay.Caps.ObjectsClient));
    }
}
