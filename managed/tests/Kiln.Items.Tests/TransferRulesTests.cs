// SPDX-License-Identifier: MIT
// Items.Transfers over a made-up kiln.items v3 table (EMBER #1): Available follows kiln.items' live answer (a server-world
// transaction that did not check out turns the hooks off until a restart, and Available said true all the same), the
// sort's keep (SortKeepsAvailable, TransferKinds.Sort) and what the rules hand kiln.items. The hooks themselves are
// native/services/items/tests/move_test.cpp (the fake inventory world) and xfer_logic_test.cpp (the decisions).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.ItemsTests;

// swaps Items' table for a made-up one: never at the same time as another test that does
[Collection("items table")]
public sealed unsafe class TransferRulesTests : IDisposable
{
    private sealed class Backend(params string[] features) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => features.Contains(name);
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private static byte _hooks = 1;
    private static uint _reserved = 1;
    private static string _detail = "";
    private static readonly List<ItemsNative.TransferRule> Rules = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Move(ulong owner, ItemsNative.MoveRequest* request,
        delegate* unmanaged[Cdecl]<ItemsNative.MoveResult*, void*, void> callback, void* user, ulong* ticket) => ItemsNative.InvalidArgument;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status2(ItemsNative.Status2* s)
    {
        s->TransferHooks = _hooks;
        s->Reserved = _reserved;
        var bytes = System.Text.Encoding.UTF8.GetBytes(_detail);
        for (var i = 0; i < bytes.Length && i < 159; i++) s->Detail[i] = bytes[i];
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RuleAdd(ulong owner, ItemsNative.TransferRule* rule, ulong* handle)
    {
        Rules.Add(*rule);
        *handle = (ulong)Rules.Count;
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int End(ulong handle) => ItemsNative.Ok;

    private static readonly BindingFlags Statics = BindingFlags.Static | BindingFlags.NonPublic;
    private readonly FieldInfo[] _fields = new[] { "_table", "_v3" }.Select(n => typeof(Items).GetField(n, Statics)!).ToArray();
    private readonly object?[] _previous;
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private readonly ItemsNative.TableV3* _t;

    private static readonly SlotId Locked = SlotId.Of(new EntityId(4001), 5);
    private static readonly EntityId Chest = new(5000);

    public TransferRulesTests()
    {
        _previous = _fields.Select(f => f.GetValue(null)).ToArray();
        _t = (ItemsNative.TableV3*)NativeMemory.AllocZeroed((nuint)sizeof(StationUse.Table));
        _t->V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(ItemsNative.TableV3), Version = 3 };
        _t->Move = &Move;
        _t->GetStatus2 = &Status2;
        _t->TransferRuleAdd = &RuleAdd;
        _t->TransferEnd = &End;
        _fields[0].SetValue(null, Pointer.Box(_t, typeof(ItemsNative.Table*)));
        _fields[1].SetValue(null, null);
        Kiln.Backend.Current = new Backend("items.transfer", "items.transaction");
        (_hooks, _reserved, _detail) = (1, ItemsNative.HasCheckedMove | ItemsNative.HasSortKeep, "");
        Rules.Clear();
    }

    public void Dispose()
    {
        Kiln.Backend.Current = _was;
        for (var i = 0; i < _fields.Length; i++) _fields[i].SetValue(null, _previous[i]);
        NativeMemory.Free(_t);
    }

    private static bool _ready;
    private static ulong _canceled;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CancelDeposit(ulong ticket)
    {
        _canceled = ticket;
        return ItemsNative.Ok;
    }
    private static delegate* unmanaged[Cdecl]<uint, uint, byte*, byte> _station;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Listen(delegate* unmanaged[Cdecl]<uint, uint, byte*, byte> handler)
    {
        _station = handler;
        return ItemsNative.Ok;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Listening() => _station == null ? (byte)0 : (byte)1;

    [Fact]
    public void Station_use_dispatches_only_to_exact_live_handlers_and_releases_the_bridge()
    {
        Assert.Equal(576, sizeof(StationUse.Table));
        Assert.False(Items.StationUseListening);
        _t->V2.V1.Header = new() { Size = (uint)sizeof(StationUse.Table), Version = 9 };
        var table = (StationUse.Table*)_t;
        table->Listen = &Listen;
        table->Listening = &Listening;
        Kiln.Backend.Current = new Backend("items.station_use");
        var old = StationUse.AddTick;
        Action<ulong>? tick = null;
        StationUse.AddTick = (_, fn) => { tick = fn; return new Cleanup(() => tick = null); };
        try
        {
            int general = 0, seen = 0;
            using var all = Events.On<KilnEvent>(_ => ++general);
            Assert.False(Items.StationUseListening);
            using var bad = Events.On<StationUsedEvent>(e => { e.Cancel(); throw new Exception("test"); });
            Assert.True(Items.StationUseListening);
            Assert.Equal(0, _station(2, Chest.Value, null));
            using var sub = Events.On<StationUsedEvent>(e =>
            {
                Assert.Equal(new EntityId(2), e.Player);
                Assert.True(e.Involves(Chest));
                Assert.False(e.Involves(default));
                Assert.Equal("Quick Stack Station", e.DisplayName);
                ++seen;
                e.Cancel();
            });
            Assert.Equal(1, _station(2, Chest.Value, null));
            Assert.Equal(1, seen);
            Assert.Equal(0, general);
            Assert.Equal("Large Quick Stack Station", StationUse.Name(new TemplateInfo(Guid.NewGuid(),
                "Prop_Storage_Loot_Drop_Station_24x24", "", default, true, true)));
            Assert.Equal("Store supplies", StationUse.Name(new TemplateInfo(Guid.NewGuid(), "custom",
                "Store supplies", default, false, true)));
            sub.Dispose();
            bad.Dispose();
            Assert.Equal(0, _station(2, Chest.Value, null));
            tick!(1);
            Assert.Null(tick);
            Assert.False(Items.StationUseListening);
        }
        finally { StationUse.AddTick = old; }
    }
    private static int _asked;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Targets(uint player, int index, uint station, uint* outIds, uint capacity, uint* n)
    {
        *n = 1;
        if (capacity == 0) return ItemsNative.BufferTooSmall;
        *outIds = 5000;
        return ItemsNative.Ok;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Area(ulong owner, uint player, int index, uint station, uint maxChests, ulong* ticket)
    {
        _asked++;
        *ticket = 1;
        return player == 2 && index == -1 && station == 4001 && maxChests == 3 ? ItemsNative.Ok : ItemsNative.NotFound;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Take(ulong ticket, uint* state, AreaDepositNative.Row* rows, uint capacity, uint* n)
    {
        if (ticket == _canceled) return ItemsNative.NotFound;
        if (!_ready) return ItemsNative.Ok;
        *state = 1;
        *n = 2;
        if (capacity < *n) return ItemsNative.BufferTooSmall;
        rows[0] = new() { Item = 111, Count = 7, Chest = 5000 };
        rows[1] = new() { Item = 111, Count = 4, Reason = 1 };
        return ItemsNative.Ok;
    }
    private sealed class Cleanup(Action onDispose) : IDisposable { public void Dispose() => onDispose(); }

    [Fact]
    public void Deposit_reads_before_writing_and_posts_one_receipt_after_commit()
    {
        Assert.Equal(560, sizeof(AreaDepositNative.Table));
        Assert.Equal(24, sizeof(AreaDepositNative.Row));
        Assert.False(Items.DepositAreaAvailable);
        var table = (AreaDepositNative.Table*)_t;
        _t->V2.V1.Header = new() { Size = (uint)sizeof(AreaDepositNative.Table), Version = 9 };
        table->Targets = &Targets;
        table->Area = &Area;
        table->Take = &Take;
        _t->V2.V1.Cancel = &CancelDeposit;
        _canceled = 0;
        Kiln.Backend.Current = new Backend("items.deposit");
        var old = Items.AddDepositTick;
        Action<ulong>? tick = null;
        _ready = false;
        _asked = 0;
        Items.AddDepositTick = (_, fn) => { tick = fn; return new Cleanup(() => tick = null); };
        try
        {
            var player = new EntityId(2);
            var station = new EntityId(4001);
            var target = DepositTarget.ForStation(station);
            Assert.Equal(0, DepositTarget.ForBase(0).BaseIndex);
            Assert.Throws<ArgumentException>(() => DepositTarget.ForStation(default));
            Assert.Equal(Chest, Assert.Single(Items.DepositTargets(player, target)));
            Assert.Equal(0, _asked);
            Assert.Null(tick);
            List<AreaDepositedEvent> seen = [];
            using var sub = Events.On<AreaDepositedEvent>(seen.Add);
            var task = Items.DepositArea(player, target, new() { MaxChests = 3 });
            Assert.Equal(1, _asked);
            tick!(1);
            Assert.False(task.IsCompleted);
            Assert.Empty(seen);
            _ready = true;
            tick!(2);
            Assert.Null(tick);
            var result = task.GetAwaiter().GetResult();
            var ev = Assert.Single(seen);
            Assert.Same(result, ev.Result);
            Assert.True(ev.Involves(player) && ev.Involves(Chest) && ev.Involves(station));
            Assert.False(ev.Involves(default));
            Assert.Equal(DepositOutcome.Done, result.Outcome);
            Assert.Equal(7UL, result.Entries[0].Count);
            Assert.Equal(Chest, result.Entries[0].Chest);
            Assert.Equal(DepositReason.Kept, result.Entries[1].Reason);
            Assert.Equal(4UL, result.Entries[1].Count);
            var mod = HostAccess.CreateContext(new ModInfo("deposit", "deposit", "1.0.0", "."), 953, ".");
            var previous = HostAccess.Current;
            Task<AreaDepositResult> pending;
            try
            {
                HostAccess.Current = mod;
                pending = Items.DepositArea(player, target, new() { MaxChests = 3 });
            }
            finally { HostAccess.Current = previous; }
            mod.Retire();
            Assert.Equal(1UL, _canceled);
            tick!(3);
            Assert.Equal(DepositOutcome.NotRun, pending.GetAwaiter().GetResult().Outcome);
            Assert.Single(seen);
        }
        finally { Items.AddDepositTick = old; }
    }

    [Fact]
    public void Available_is_false_once_kiln_items_turned_the_hooks_off_and_the_status_says_why()
    {
        Assert.True(Items.Transfers.Available);
        // EMBER #1: kiln.items turned its hooks off (a server-world transaction that did not check out); Available said
        // true all the same, and Keep went on returning rules that did nothing
        (_hooks, _detail) = (0, "the transfer hooks pass through until a restart: a server-world transaction did not check out (its Inventory accessor is not the world's Inventory component type)");
        Assert.False(Items.Transfers.Available);
        Assert.False(Items.Transfers.SortKeepsAvailable);
        Assert.Contains("Inventory accessor", Items.Transfers.Status()!.Detail);
    }

    [Fact]
    public void SortKeepsAvailable_reads_kiln_items_sort_bit()
    {
        Assert.True(Items.Transfers.SortKeepsAvailable);
        _reserved = ItemsNative.HasCheckedMove;  // a build without the sort's hook points, or a Kiln before 0.2.0-dev.32.1
        Assert.False(Items.Transfers.SortKeepsAvailable);
        Assert.True(Items.Transfers.Available);  // quick stack and move all still keep
    }

    [Fact]
    public void A_keep_rule_covers_the_sort_by_default_and_the_sort_kind_is_its_own_bit()
    {
        // native: KILN_TRANSFER_SORT 4, KILN_ITEMS_HAS_SORT_KEEP 0x02
        Assert.Equal((4, 4u, 2u), ((int)TransferKinds.Sort, ItemsNative.TransferSort, ItemsNative.HasSortKeep));
        using var any = Items.Transfers.Keep(Locked);
        using var sort = Items.Transfers.Keep(Locked, TransferKinds.Sort);
        using var item = Items.Transfers.KeepItem(new ItemId(0x1111), Chest, TransferKinds.QuickStack | TransferKinds.Sort);
        Assert.Equal(new uint[] { 3, 4, 5 }, Rules.Select(r => r.Kinds).ToArray());
        Assert.Equal((ItemsNative.RuleKeepSlot, Locked.Value), (Rules[1].Type, Rules[1].Slot));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Kept(uint owner, uint item, uint kinds) =>
        owner == Chest.Value && item == 17 && kinds == 1 ? 9u : 0;

    [Fact]
    public void Amounts_need_the_new_tail_and_the_read_names_the_same_item_owner_and_kind()
    {
        ItemId item = new(17);
        Assert.Equal(0u, Items.Transfers.KeptAmount(item, Chest));
        Assert.Throws<KilnUnavailableException>(() => Items.Transfers.KeepAmount(item, 9, Chest));
        Assert.Empty(Rules);
        Assert.Equal(536, sizeof(ItemsNative.WithKeptAmount));
        _t->V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(ItemsNative.WithKeptAmount), Version = 9 };
        ((ItemsNative.WithKeptAmount*)_t)->KeptAmount = &Kept;
        Assert.Throws<ArgumentOutOfRangeException>(() => Items.Transfers.KeepAmount(item, 0));
        Assert.Throws<ArgumentException>(() => Items.Transfers.KeepAmount(item, 1, Chest, TransferKinds.Sort));
        using var keep = Items.Transfers.KeepAmount(item, 9, Chest, TransferKinds.QuickStack);
        var rule = Assert.Single(Rules);
        Assert.Equal((4u, 17u, Chest.Value, 9u, 1u), (rule.Type, rule.Item, rule.Entity, rule.Reserved, rule.Kinds));
        Assert.Equal(9u, Items.Transfers.KeptAmount(item, Chest, TransferKinds.QuickStack));
    }

    [Fact]
    public void A_deny_of_the_sort_alone_is_refused_at_the_call()
    {
        var e = Assert.Throws<ArgumentException>(() => Items.Transfers.Deny(Chest, TransferKinds.Sort));
        Assert.Equal("kinds", e.ParamName);
        Assert.Empty(Rules);
        using var deny = Items.Transfers.Deny(Chest, TransferKinds.QuickStack | TransferKinds.Sort);  // the sort's bit is ignored by a deny
        Assert.Single(Rules);
    }
}
