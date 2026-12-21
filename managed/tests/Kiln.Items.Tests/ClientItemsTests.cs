// SPDX-License-Identifier: MIT
// ClientItems (0.2.0-dev.32.13) offline, over a made-up kiln.items.client table: the mirrors' layouts against
// kiln_items_client.h, what each move shape hands kiln.items.client, and how its answers become refusals. The queue, the
// pacing, the command a move becomes and the move's rules are native/services/items/tests/client_items_test.cpp; the
// game's side is unverified in a game (docs/kiln/services/items.md, "From a joined client").
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.ItemsTests;

// swaps ClientItems' table for a made-up one: never at the same time as another test that does
[Collection("items table")]
public sealed unsafe class ClientItemsTests : IDisposable
{
    private sealed class Backend(params string[] features) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => features.Contains(name);
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private static int _calls, _equipCalls, _rc, _statusRc;
    private static ulong _owner;
    private static ClientItemsNative.Move _last;
    private static ClientItemsNative.Equip _lastEquip;
    private static byte _equipsFlag = 1;
    private static uint _equipCommand = 0x33;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Submit(ulong owner, ulong session, ClientItemsNative.Move* move, uint* id)
    {
        _calls++;
        _owner = owner;
        _last = *move;
        if (_rc == ClientItemsNative.Ok) *id = 7;
        return _rc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SubmitEquip(ulong owner, ulong session, ClientItemsNative.Equip* equip, uint* id)
    {
        _equipCalls++;
        _owner = owner;
        _lastEquip = *equip;
        if (_rc == ClientItemsNative.Ok) *id = 8;
        return _rc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetStatus(ClientItemsNative.Status* s)
    {
        s->Reads = 1;
        s->Moves = 1;
        return ClientItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetStatus2(ClientItemsNative.Status2* s)
    {
        if (_statusRc != ClientItemsNative.Ok) return _statusRc;
        s->Equips = _equipsFlag;
        s->EquipCommand = _equipCommand;
        s->EquipQueued = 2;
        s->EquipsSent = 5;
        return ClientItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int MoveStatus(ulong owner, uint id, ClientItemsNative.MoveStatus* s)
    {
        if (owner != 11 || id != 7) return ClientItemsNative.NotFound;
        s->State = 2;  // KILN_ITEMS_CLIENT_MOVE_SENT
        s->Step = 99;
        return ClientItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int EquipStatus(ulong owner, uint id, ClientItemsNative.EquipStatus* s)
    {
        if (owner != 11 || id != 8) return ClientItemsNative.NotFound;
        s->State = 2;  // KILN_ITEMS_CLIENT_MOVE_SENT
        s->Step = 104;
        s->Equip = _lastEquip;
        return ClientItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Cancel(ulong owner, uint id, uint* cancelled)
    {
        *cancelled = owner == 11 && id is 7 or 8 ? 1u : 0u;
        return ClientItemsNative.Ok;
    }

    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private readonly ModContext? _caller = ModContext.CurrentMod;
    private readonly ClientItemsNative.Table* _t;
    private readonly ClientItemsNative.TableV2* _t2;

    private static readonly EntityId Chest = new(5000), Player = new(3);
    private static readonly SlotId From = SlotId.Of(new EntityId(3), 4), To = SlotId.Of(new EntityId(5001), 2);

    public ClientItemsTests()
    {
        _t = (ClientItemsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ClientItemsNative.Table));
        _t->Header = new ServiceHeader { Size = (uint)sizeof(ClientItemsNative.Table), Version = 1 };
        _t->GetStatus = &GetStatus;
        _t->Submit = &Submit;
        _t->GetMoveStatus = &MoveStatus;
        _t->CancelFn = &Cancel;

        _t2 = (ClientItemsNative.TableV2*)NativeMemory.AllocZeroed((nuint)sizeof(ClientItemsNative.TableV2));
        _t2->V1 = *_t;
        _t2->V1.Header = new ServiceHeader { Size = (uint)sizeof(ClientItemsNative.TableV2), Version = ClientItemsNative.Version2 };
        _t2->GetStatus2 = &GetStatus2;
        _t2->SubmitEquip = &SubmitEquip;
        _t2->GetEquipStatus = &EquipStatus;

        ClientItemsNative.UseForTests(&_t2->V1);
        Kiln.Backend.Current = new Backend(ClientItems.ReadCapability, ClientItems.MoveCapability, ClientItems.EquipCapability);
        ModContext.CurrentMod = HostAccess.CreateContext(new ModInfo("mod-a", "mod-a", "1", ""), 11, "");
        (_calls, _equipCalls, _rc, _statusRc, _owner, _last, _lastEquip) = (0, 0, ClientItemsNative.Ok, ClientItemsNative.Ok, 0, default, default);
        (_equipsFlag, _equipCommand) = (1, 0x33);
    }

    public void Dispose()
    {
        ModContext.CurrentMod = _caller;
        Kiln.Backend.Current = _was;
        ClientItemsNative.ResetForTests();
        NativeMemory.Free(_t);
        NativeMemory.Free(_t2);
    }

    [Fact]
    public void The_mirrors_have_the_headers_layouts()
    {
        // kiln_items_client.h: KilnItemsClientMove 40 bytes, KilnItemsClientStatus 184, KilnItemsClientMoveStatus 64, the
        // table 72 on x64
        Assert.True(ClientItemsNative.LayoutOk);
        // v3 (GitHub #186): KilnItemsClientStorageCell 16 bytes {slot, item, equipment_slot, reserved[3]}, the table 104
        Assert.Equal((16, 104), (sizeof(ClientItemsNative.StorageCell), sizeof(ClientItemsNative.TableV3)));
        Assert.Equal(12, (int)Marshal.OffsetOf<ClientItemsNative.StorageCell>(nameof(ClientItemsNative.StorageCell.EquipmentSlot)));
        Assert.Equal(96, (int)Marshal.OffsetOf<ClientItemsNative.TableV3>(nameof(ClientItemsNative.TableV3.StorageCells)));
        Assert.Equal((40, 184, 64, 72), (sizeof(ClientItemsNative.Move), sizeof(ClientItemsNative.Status),
            sizeof(ClientItemsNative.MoveStatus), sizeof(ClientItemsNative.Table)));
        Assert.Equal(8, (int)Marshal.OffsetOf<ClientItemsNative.Move>(nameof(ClientItemsNative.Move.SourceSlot)));
        Assert.Equal(24, (int)Marshal.OffsetOf<ClientItemsNative.Move>(nameof(ClientItemsNative.Move.Source)));
        Assert.Equal(36, (int)Marshal.OffsetOf<ClientItemsNative.Move>(nameof(ClientItemsNative.Move.Flag)));
        Assert.Equal(24, (int)Marshal.OffsetOf<ClientItemsNative.Status>("Detail"));
        Assert.Equal(24, (int)Marshal.OffsetOf<ClientItemsNative.MoveStatus>(nameof(ClientItemsNative.MoveStatus.Move)));
        Assert.Equal(48, (int)Marshal.OffsetOf<ClientItemsNative.Table>(nameof(ClientItemsNative.Table.Submit)));

        Assert.Equal((24, 48, 184, 96), (sizeof(ClientItemsNative.Equip), sizeof(ClientItemsNative.EquipStatus),
            sizeof(ClientItemsNative.Status2), sizeof(ClientItemsNative.TableV2)));
        Assert.Equal(8, (int)Marshal.OffsetOf<ClientItemsNative.Equip>(nameof(ClientItemsNative.Equip.From)));
        Assert.Equal(16, (int)Marshal.OffsetOf<ClientItemsNative.Equip>(nameof(ClientItemsNative.Equip.Slot)));
        Assert.Equal(24, (int)Marshal.OffsetOf<ClientItemsNative.EquipStatus>(nameof(ClientItemsNative.EquipStatus.Equip)));
        Assert.Equal(8, (int)Marshal.OffsetOf<ClientItemsNative.Status2>(nameof(ClientItemsNative.Status2.EquipCommand)));
        Assert.Equal(16, (int)Marshal.OffsetOf<ClientItemsNative.Status2>(nameof(ClientItemsNative.Status2.EquipsSent)));
        Assert.Equal(24, (int)Marshal.OffsetOf<ClientItemsNative.Status2>("Detail"));
        Assert.Equal(80, (int)Marshal.OffsetOf<ClientItemsNative.TableV2>(nameof(ClientItemsNative.TableV2.SubmitEquip)));
    }

    // A late call (code of a mod that already unloaded: its thread, a timer, an await) queued a move or an equip under the gone mod's owner
    // where kiln.items.client had not revoked it, and with no mod on its thread threw "must be called from mod code".
    [Fact]
    public void A_late_call_of_an_unloaded_mod_queues_nothing_and_answers_ModUnloaded()
    {
        var old = HostAccess.CreateContext(new ModInfo("mod-late", "mod-late", "1", ""), 12, "");
        var answers = new System.Collections.Concurrent.ConcurrentQueue<(bool, ClientMoveRefusal)>();
        var calls = () => (_calls, _equipCalls);
        LateCalls.LateCall(old, () => { var r = ClientItems.Move(From, To); answers.Enqueue((r.Ok, r.Refusal)); }, calls);
        LateCalls.LateCall(old, () => { var r = ClientItems.Transfer(new ClientTransfer { SourceSlot = From, TargetSlot = To }); answers.Enqueue((r.Ok, r.Refusal)); }, calls);
        LateCalls.LateCall(old, () => { var r = ClientItems.Equip(From, EquipmentSlot.Spell); answers.Enqueue((r.Ok, r.Refusal)); }, calls);
        Assert.Equal(9, answers.Count);
        Assert.All(answers, a => Assert.Equal((false, ClientMoveRefusal.ModUnloaded), a));
        Assert.Equal((0, 0), (_calls, _equipCalls));
    }

    // R6 (DECISIONS "Late calls R6", rule (b); For R6 C25): code Kiln runs for a mod as it unloads (the retired instance on
    // the thread) gets Move's, Transfer's and Equip's 0.2.0-dev.33.23 capability check and its throw, then queues nothing,
    // logged once: ModUnloaded (before R6 it skipped the check). Code of the gone mod with no mod on the thread (its own
    // thread, a timer, an await) makes no check: ModUnloaded.
    [Fact]
    public void The_retired_instance_gets_33_23s_capability_throw_and_then_queues_nothing()
    {
        var old = HostAccess.CreateContext(new ModInfo("mod-retired", "mod-retired", "1", ""), 13, "");
        Kiln.Backend.Current = new Backend(ClientItems.ReadCapability);  // the client's moves and equips are off here
        var answers = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Answer(Func<ClientMoveRefusal> call)
        {
            try { answers.Enqueue(call().ToString()); }
            catch (KilnUnavailableException e) { answers.Enqueue(e.Capability); }
        }
        LateCalls.LateCall(old, () =>
        {
            Answer(() => ClientItems.Move(From, To).Refusal);
            Answer(() => ClientItems.Transfer(new ClientTransfer { SourceSlot = From, TargetSlot = To }).Refusal);
            Answer(() => ClientItems.Equip(From, EquipmentSlot.Spell).Refusal);
        }, () => (_calls, _equipCalls));
        string[] off = [ClientItems.MoveCapability, ClientItems.MoveCapability, ClientItems.EquipCapability];
        string[] late = [.. Enumerable.Repeat(nameof(ClientMoveRefusal.ModUnloaded), 3)];
        Assert.Equal([.. off, .. off, .. late], answers);  // on the tick, on a worker, no mod on the thread
        Assert.Equal((0, 0), (_calls, _equipCalls));
    }

    [Fact]
    public void Move_sends_the_slots_and_the_amount()
    {
        var r = ClientItems.Move(From, To);
        Assert.True(r.Ok);
        Assert.Equal(ClientMoveRefusal.None, r.Refusal);
        Assert.Equal((1, 11ul), (_calls, _owner));
        Assert.Equal((From.Value, To.Value, 0u, 0u), (_last.SourceSlot, _last.TargetSlot, _last.Source, _last.Target));
        Assert.Equal((2u, 0u, 0u, 40u), (_last.Amount, _last.Count, _last.Flag, _last.Size));  // All, no count, no flag
        Assert.Equal(7u, r.Move!.Id);
        Assert.Equal((ClientMoveState.Sent, true, 99ul), (r.Move.State, r.Move.IsFinal, r.Move.Step));
        Assert.True(r.Move.Cancel());
        Assert.Equal(ClientTransferAmount.All, r.Move.Request.Amount);

        Assert.True(ClientItems.Move(From, To, 5).Ok);
        Assert.Equal((3u, 5u), (_last.Amount, _last.Count));  // CustomAmount 5: a split
        Assert.Throws<ArgumentOutOfRangeException>(() => ClientItems.Move(From, To, 70000));
        Assert.Throws<ArgumentException>(() => ClientItems.Move(default, To));
        Assert.Equal(2, _calls);
    }

    [Fact]
    public void Transfer_sends_the_games_fields_with_one_flag()
    {
        var quick = new ClientTransfer { Source = Player, Target = Chest, Amount = ClientTransferAmount.All, RefillStacks = true };
        Assert.True(ClientItems.Transfer(quick).Ok);
        Assert.Equal((Player.Value, Chest.Value, 2u, 1u), (_last.Source, _last.Target, _last.Amount, _last.Flag));
        Assert.True(ClientItems.Transfer(quick with { RefillStacks = false, MoveAllStacks = true }).Ok);
        Assert.Equal(2u, _last.Flag);
        Assert.True(ClientItems.Transfer(quick with { RefillStacks = false, Gifting = true }).Ok);
        Assert.Equal(5u, _last.Flag);  // KILN_ITEMS_CLIENT_FLAG_GIFTING
        Assert.True(ClientItems.Transfer(new ClientTransfer { SourceSlot = From, Target = Chest, Amount = ClientTransferAmount.Destroy }).Ok);
        Assert.Equal((4u, 0u), (_last.Amount, _last.Flag));
        // a custom amount out of range goes to kiln.items.client as no count, which refuses it
        Assert.True(ClientItems.Transfer(quick with { RefillStacks = false, Amount = ClientTransferAmount.CustomAmount, CustomAmount = -1 }).Ok);
        Assert.Equal(uint.MaxValue, _last.Count);
        Assert.Equal(5, _calls);
        // two flags: the game's command carries one
        Assert.Throws<ArgumentException>(() => ClientItems.Transfer(quick with { MoveAllStacks = true }));
        Assert.Equal(5, _calls);
    }

    [Fact]
    public void Refusals_say_why_and_an_off_row_throws()
    {
        (int Rc, ClientMoveRefusal Refusal)[] cases =
        [
            (ClientItemsNative.ErrBusy, ClientMoveRefusal.Busy), (ClientItemsNative.ErrStale, ClientMoveRefusal.Stale),
            (ClientItemsNative.Revoked, ClientMoveRefusal.ModUnloaded), (ClientItemsNative.InvalidArgument, ClientMoveRefusal.Rejected),
        ];
        foreach (var (rc, refusal) in cases)
        {
            _rc = rc;
            var r = ClientItems.Move(From, To);
            Assert.False(r.Ok);
            Assert.Equal(refusal, r.Refusal);
            Assert.False(string.IsNullOrEmpty(r.Reason));
            Assert.Null(r.Move);
        }
        _rc = ClientItemsNative.Unavailable;
        Assert.Throws<KilnUnavailableException>(() => ClientItems.Move(From, To));
        // no local player here: quick stack is refused stale, never sent
        _rc = ClientItemsNative.Ok;
        var calls = _calls;
        Assert.Equal(ClientMoveRefusal.Stale, ClientItems.QuickStack(Chest).Refusal);
        Assert.Equal(calls, _calls);
        // the row off (this game build), or no kiln.items.client (an older Kiln): unavailable, never sent
        Kiln.Backend.Current = new Backend(ClientItems.ReadCapability);
        Assert.Throws<KilnUnavailableException>(() => ClientItems.Move(From, To));
        Kiln.Backend.Current = new Backend(ClientItems.ReadCapability, ClientItems.MoveCapability);
        ClientItemsNative.UseForTests(null);
        Assert.Throws<KilnUnavailableException>(() => ClientItems.MoveAll(Chest));
        Assert.False(ClientItems.MovesAvailable);
        Assert.False(ClientItems.EquipAvailable);
        Assert.Null(ClientItems.Status);
        Assert.Equal(calls, _calls);
    }

    [Fact]
    public void Equip_sends_slot_and_equipment_slot_and_tracks_state()
    {
        var r = ClientItems.Equip(From, EquipmentSlot.Spell);
        Assert.True(r.Ok);
        Assert.Equal(ClientMoveRefusal.None, r.Refusal);
        Assert.Equal((1, 11ul), (_equipCalls, _owner));
        Assert.Equal((24u, From.Value, (uint)EquipmentSlot.Spell), (_lastEquip.Size, _lastEquip.From, _lastEquip.Slot));
        Assert.Equal(8u, r.Equip!.Id);
        Assert.Equal((From, EquipmentSlot.Spell), (r.Equip.From, r.Equip.Slot));
        Assert.Equal((ClientMoveState.Sent, true, 104ul), (r.Equip.State, r.Equip.IsFinal, r.Equip.Step));
        Assert.True(r.Equip.Cancel());
        Assert.Contains("Spell", r.Equip.ToString());

        Assert.Equal(20, Enum.GetValues<EquipmentSlot>().Length);
        foreach (var eqSlot in Enum.GetValues<EquipmentSlot>())
        {
            Assert.True(ClientItems.Equip(From, eqSlot).Ok);
            Assert.Equal((uint)eqSlot, _lastEquip.Slot);
        }

        Assert.Throws<ArgumentException>(() => ClientItems.Equip(default, EquipmentSlot.Spell));
        Assert.Throws<ArgumentException>(() => ClientItems.Equip(From, (EquipmentSlot)(-1)));
        Assert.Throws<ArgumentException>(() => ClientItems.Equip(From, (EquipmentSlot)20));
        Assert.Throws<ArgumentException>(() => ClientItems.Equip(From, (EquipmentSlot)99));
        Assert.Equal(21, _equipCalls);

        var st = ClientItems.Status;
        Assert.NotNull(st);
        Assert.True(st!.Value.Equips);
        Assert.Equal((0x33, 2, 5ul, ""), (st.Value.EquipCommand, st.Value.EquipQueued, st.Value.EquipsSent, st.Value.EquipDetail));

        _equipsFlag = 0;
        _equipCommand = 0;
        Assert.False(ClientItems.EquipAvailable);
        Assert.True(ClientItems.MovesAvailable);
        Assert.False(ClientItems.Status!.Value.Equips);
        Assert.Equal(0, ClientItems.Status!.Value.EquipCommand);
    }

    [Fact]
    public void Equip_refusals_and_independent_degradation()
    {
        (int Rc, ClientMoveRefusal Refusal)[] cases =
        [
            (ClientItemsNative.ErrBusy, ClientMoveRefusal.Busy), (ClientItemsNative.ErrStale, ClientMoveRefusal.Stale),
            (ClientItemsNative.Revoked, ClientMoveRefusal.ModUnloaded), (ClientItemsNative.InvalidArgument, ClientMoveRefusal.Rejected),
        ];
        foreach (var (rc, refusal) in cases)
        {
            _rc = rc;
            var r = ClientItems.Equip(From, EquipmentSlot.Arrow);
            Assert.False(r.Ok);
            Assert.Equal(refusal, r.Refusal);
            Assert.False(string.IsNullOrEmpty(r.Reason));
            Assert.Null(r.Equip);
        }
        _rc = ClientItemsNative.Unavailable;
        Assert.Equal(ClientItems.EquipCapability, Assert.Throws<KilnUnavailableException>(() => ClientItems.Equip(From, EquipmentSlot.Spell)).Capability);
        _rc = ClientItemsNative.Ok;

        // Moves off does not turn off equips
        Kiln.Backend.Current = new Backend(ClientItems.ReadCapability, ClientItems.EquipCapability);
        Assert.False(ClientItems.MovesAvailable);
        Assert.True(ClientItems.EquipAvailable);
        Assert.True(ClientItems.Equip(From, EquipmentSlot.Spell).Ok);

        // Equips off does not turn off moves
        Kiln.Backend.Current = new Backend(ClientItems.ReadCapability, ClientItems.MoveCapability);
        Assert.True(ClientItems.MovesAvailable);
        Assert.False(ClientItems.EquipAvailable);
        Assert.Equal(ClientItems.EquipCapability, Assert.Throws<KilnUnavailableException>(() => ClientItems.Equip(From, EquipmentSlot.Spell)).Capability);
        Assert.True(ClientItems.Move(From, To).Ok);

        // Older v1 table keeps moves working while equips say unavailable cleanly
        Kiln.Backend.Current = new Backend(ClientItems.ReadCapability, ClientItems.MoveCapability, ClientItems.EquipCapability);
        ClientItemsNative.UseForTests(_t);
        Assert.True(ClientItems.MovesAvailable);
        Assert.False(ClientItems.EquipAvailable);
        Assert.False(ClientItems.Status!.Value.Equips);
        Assert.Equal(0, ClientItems.Status!.Value.EquipCommand);
        Assert.True(ClientItems.Move(From, To).Ok);
        var ex = Assert.Throws<KilnUnavailableException>(() => ClientItems.Equip(From, EquipmentSlot.Spell));
        Assert.Equal(ClientItems.EquipCapability, ex.Capability);
        Assert.Contains("no equips", ex.Message);

        // Table sized for v2 but reporting v1 Header.Version is treated as v1 (not v2)
        _t2->V1.Header.Version = ClientItemsNative.Version;
        ClientItemsNative.UseForTests(&_t2->V1);
        Assert.Null(ClientItemsNative.T2);
        Assert.False(ClientItems.EquipAvailable);
        Assert.Throws<KilnUnavailableException>(() => ClientItems.Equip(From, EquipmentSlot.Spell));
    }
}
