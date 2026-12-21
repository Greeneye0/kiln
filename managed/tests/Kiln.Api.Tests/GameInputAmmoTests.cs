// SPDX-License-Identifier: MIT
// GameInput.Ammo, GameInput.AmmoOf, play.Ammo and play.SelectAmmoItem(ItemId) (Kiln.Ui's GameInputAmmo, 0.2.0-dev.33.23) on a
// fake kiln.ui.ammo v2 list and the fake kiln.client.game_input: the binding byte for byte, the list as native copies it
// (list[i] is the place SelectAmmo(i) picks), the read every frame without a new object, the pick by item finding the place
// and refusing an item the list does not have. What native copies is native/services/tools/tests/ammo_listing.cpp.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Api.Tests;

public sealed unsafe class GameInputAmmoTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly BuildingInputTests.FakeBackend _backend = new();
    private readonly ModContext _mod;
    private readonly ModContext? _outerMod = ModContext.CurrentMod;

    public GameInputAmmoTests()
    {
        Backend.Current = _backend;
        FakeBuildingTable.Reset();
        FakeGameInputTable.Reset();
        FakeAmmoList.Reset();
        _backend.Tables["kiln.client"] = FakeBuildingTable.Create(80);
        _backend.Tables[GameInputNative.Service] = FakeGameInputTable.Create();
        _backend.Tables[UiAmmoNative.Service] = FakeAmmoList.Create();
        _backend.Features.Add(GameInput.Capability);
        _backend.Features.Add(Ui.AmmoList.ListCapability);
        FakeKilnClient.Forget();
        UiAmmoNative.ResetForTests();
        GameInputAmmo.ResetForTests();
        _mod = HostAccess.CreateContext(new ModInfo("gia-test", "gia-test", "1.0.0", Path.GetTempPath()), 4344, Path.GetTempPath());
        FakeBuildingTable.InGame(player: 17, session: 3);
        ModContext.CurrentMod = _mod;
    }

    public void Dispose()
    {
        UiAmmoNative.ResetForTests();
        GameInputAmmo.ResetForTests();
        FakeKilnClient.Forget();
        ModContext.CurrentMod = _outerMod;
        Backend.Current = _previous;
    }

    private static GameInputResult Done(Task<GameInputResult> t)
    {
        Assert.True(t.IsCompletedSuccessfully);
        return t.Result;
    }

    [Fact]
    public void The_binding_is_kiln_ui_ammo_h_v2_byte_for_byte()
    {
        Assert.Equal(16, sizeof(UiAmmoNative.ListRow));
        Assert.Equal(8, (int)Marshal.OffsetOf<UiAmmoNative.ListRow>(nameof(UiAmmoNative.ListRow.Count)));
        Assert.Equal(64 + 128 * 16, sizeof(UiAmmoNative.List));
        Assert.Equal(UiAmmoNative.ListHeadSize, (int)Marshal.OffsetOf<UiAmmoNative.List>(nameof(UiAmmoNative.List.Rows)));
        Assert.Equal(48, (int)Marshal.OffsetOf<UiAmmoNative.List>(nameof(UiAmmoNative.List.Revision)));
        Assert.Equal(56, (int)Marshal.OffsetOf<UiAmmoNative.List>(nameof(UiAmmoNative.List.Step)));
        Assert.Equal(40, sizeof(UiAmmoNative.Table));
        Assert.Equal(32, (int)Marshal.OffsetOf<UiAmmoNative.Table>(nameof(UiAmmoNative.Table.List)));
        Assert.Equal(12, (int)GameInputRefusal.NotListed);
    }

    [Fact]
    public void The_list_of_the_item_in_hand_is_the_games_in_its_order()
    {
        FakeAmmoList.Set(UiAmmoNative.StockArrow, held: 0x50, selected: 1, (101, 20), (102, 5), (103, 1));
        var ammo = GameInput.Ammo;
        Assert.True(ammo.Known);
        Assert.Equal((AmmoKinds.Arrow, new ItemId(0x50), 3, 1, false), (ammo.Kind, ammo.Held, ammo.Count, ammo.SelectedIndex, ammo.Truncated));
        Assert.Equal(new AmmoEntry(0, new ItemId(101), 20), ammo[0]);
        Assert.Equal(new AmmoEntry(1, new ItemId(102), 5), ammo.Selected);
        Assert.Equal(new[] { 101u, 102u, 103u }, ammo.Select(a => a.Item.Value).ToArray());
        Assert.Equal(new[] { 0, 1, 2 }, ammo.Select(a => a.Index).ToArray());
        Assert.Equal(2, ammo.IndexOf(new ItemId(103)));
        Assert.Equal(-1, ammo.IndexOf(new ItemId(999)));
        Assert.Equal(-1, ammo.IndexOf(default));
        Assert.True(ammo.Contains(new ItemId(101)));
        Assert.False(string.IsNullOrEmpty(ammo[0].DisplayName));
        Assert.StartsWith("[0] ", ammo[0].ToString());
        Assert.Throws<ArgumentOutOfRangeException>(() => ammo[3]);
        Assert.Throws<ArgumentOutOfRangeException>(() => ammo[-1]);
        Assert.Equal(UiAmmoNative.StockActive, FakeAmmoList.Asked[^1]);
        // the player's own list is the same read
        using var play = GameInput.Play();
        Assert.Same(ammo, play.Ammo);
    }

    [Fact]
    public void Each_stock_is_its_kind_and_AmmoOf_asks_that_list()
    {
        var kinds = new (uint Stock, AmmoKinds Kind)[]
        {
            (UiAmmoNative.StockArrow, AmmoKinds.Arrow), (UiAmmoNative.StockSpell, AmmoKinds.Spell),
            (UiAmmoNative.StockTerrain, AmmoKinds.TerrainMaterial), (UiAmmoNative.StockBlueprint, AmmoKinds.BuildingMaterial),
            (UiAmmoNative.StockRoof, AmmoKinds.RoofMaterial), (UiAmmoNative.StockOvergrowth, AmmoKinds.OvergrowthMaterial),
            (UiAmmoNative.StockBait, AmmoKinds.FishingBait),
        };
        foreach (var (stock, kind) in kinds)
        {
            FakeAmmoList.Set(stock, held: 0x60, selected: 0, (500 + stock, 3));
            var list = GameInput.AmmoOf(kind);
            Assert.Equal(stock, FakeAmmoList.Asked[^1]);
            Assert.Equal((kind, 500 + stock), (list.Kind, list[0].Item.Value));
        }
        Assert.Throws<ArgumentException>(() => GameInput.AmmoOf(AmmoKinds.None));
        Assert.Throws<ArgumentException>(() => GameInput.AmmoOf(AmmoKinds.Arrow | AmmoKinds.Spell));
        Assert.Throws<ArgumentException>(() => GameInput.AmmoOf((AmmoKinds)128));
    }

    [Fact]
    public void A_read_every_frame_is_the_same_object_until_the_revision_changes()
    {
        FakeAmmoList.Set(UiAmmoNative.StockSpell, held: 0x70, selected: 0, (201, 1), (202, 1));
        var first = GameInput.Ammo;
        var fulls = FakeAmmoList.FullReads;
        Assert.Same(first, GameInput.Ammo);
        Assert.Same(first, GameInput.Ammo);
        Assert.Equal(fulls, FakeAmmoList.FullReads);  // the head alone while nothing changed
        FakeAmmoList.Set(UiAmmoNative.StockSpell, held: 0x70, selected: 1, (201, 1), (202, 1));
        var next = GameInput.Ammo;
        Assert.NotSame(first, next);
        Assert.True(next.Revision > first.Revision);
        Assert.Equal(1, next.SelectedIndex);
    }

    [Fact]
    public void Nothing_to_read_is_an_empty_list_never_a_throw()
    {
        // the item in hand takes no list: known, none
        FakeAmmoList.Set(UiAmmoNative.StockNone, held: 0x80, selected: 0);
        var none = GameInput.Ammo;
        Assert.Equal((true, AmmoKinds.None, 0, -1, (AmmoEntry?)null), (none.Known, none.Kind, none.Count, none.SelectedIndex, none.Selected));
        // a selection past the rows or not valid: none selected
        FakeAmmoList.Set(UiAmmoNative.StockArrow, held: 0x50, selected: 7, (101, 1));
        Assert.Equal(-1, GameInput.Ammo.SelectedIndex);
        FakeAmmoList.Set(UiAmmoNative.StockArrow, held: 0x50, selected: -1, (101, 1));
        Assert.Null(GameInput.Ammo.Selected);
        // more rows than SelectAmmo reaches
        FakeAmmoList.Set(UiAmmoNative.StockArrow, held: 0x50, selected: 0, (101, 1));
        FakeAmmoList.Total = 130;
        FakeAmmoList.Revision++;
        Assert.True(GameInput.Ammo.Truncated);
        // no build yet (NOT_FOUND), the row off, an older kiln-tools (v1), no kiln.ui.ammo: not known
        FakeAmmoList.Rc = 2;
        Assert.Equal((false, AmmoKinds.None, 0, 0ul), (GameInput.Ammo.Known, GameInput.Ammo.Kind, GameInput.Ammo.Count, GameInput.Ammo.Revision));
        FakeAmmoList.Rc = 0;
        _backend.Features.Remove(Ui.AmmoList.ListCapability);
        Assert.False(GameInput.Ammo.Known);
        _backend.Features.Add(Ui.AmmoList.ListCapability);
        FakeAmmoList.V1 = true;
        _backend.Tables[UiAmmoNative.Service] = FakeAmmoList.Create();
        UiAmmoNative.ResetForTests();
        Assert.False(GameInput.Ammo.Known);
        _backend.Tables.Remove(UiAmmoNative.Service);
        UiAmmoNative.ResetForTests();
        Assert.False(GameInput.Ammo.Known);
        Assert.Equal("ammo: not known", GameInput.Ammo.ToString());
    }

    [Fact]
    public void SelectAmmoItem_plays_the_items_place_and_refuses_one_not_listed()
    {
        FakeAmmoList.Set(UiAmmoNative.StockSpell, held: 0x70, selected: 0, (201, 1), (202, 1), (203, 1));
        using var play = GameInput.Play();
        _ = play.SelectAmmoItem(new ItemId(203));
        var step = FakeGameInputTable.Steps[^1].Step;
        Assert.Equal((GameInputNative.StepSelectAmmo, 0u, 2), (step.Kind, step.Flags, step.Slot));  // place 2, absolute
        // the instance SelectAmmo(int) is untouched by the item overload
        _ = play.SelectAmmo(1);
        Assert.Equal(1, FakeGameInputTable.Steps[^1].Step.Slot);
        var steps = FakeGameInputTable.Steps.Count;
        // not in the list: refused at once, nothing sent
        var r = Done(play.SelectAmmoItem(new ItemId(999)));
        Assert.Equal((false, GameInputRefusal.NotListed), (r.Ok, r.Refusal));
        Assert.Equal("the item is not in the list the game shows for the item in hand", r.Reason);
        Assert.Equal(GameInputRefusal.NotListed, Done(play.SelectAmmoItem(default)).Refusal);  // item 0: none
        // no list read yet: not listed either
        FakeAmmoList.Rc = 2;
        Assert.Equal(GameInputRefusal.NotListed, Done(play.SelectAmmoItem(new ItemId(201))).Refusal);
        FakeAmmoList.Rc = 0;
        // the read is off on this build: unsupported, as SelectAmmo(int) where the input is missing
        _backend.Features.Remove(Ui.AmmoList.ListCapability);
        Assert.Equal(GameInputRefusal.Unsupported, Done(play.SelectAmmoItem(new ItemId(201))).Refusal);
        _backend.Features.Add(Ui.AmmoList.ListCapability);
        Assert.Equal(steps, FakeGameInputTable.Steps.Count);
        play.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = play.SelectAmmoItem(new ItemId(201)); });
    }
}

/// <summary>A fake kiln.ui.ammo v2 whose list function answers one list (any stock asked: the set one, or none).</summary>
internal static unsafe class FakeAmmoList
{
    public static uint Stock;
    public static uint Held;
    public static int Selected;
    public static (uint Item, ulong Count)[] Rows = [];
    public static uint? Total;
    public static ulong Revision;
    public static int Rc;
    public static bool V1;
    public static int FullReads;
    public static readonly List<uint> Asked = [];
    private static UiAmmoNative.Table* _table;

    public static void Reset()
    {
        Stock = UiAmmoNative.StockNone;
        Held = 0;
        Selected = -1;
        Rows = [];
        Total = null;
        Rc = 0;
        V1 = false;
        FullReads = 0;
        Asked.Clear();
    }

    public static void Set(uint stock, uint held, int selected, params (uint Item, ulong Count)[] rows)
    {
        Stock = stock;
        Held = held;
        Selected = selected;
        Rows = rows;
        Total = null;
        Revision++;
    }

    public static nint Create()
    {
        if (_table == null) _table = (UiAmmoNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(UiAmmoNative.Table));  // process lifetime
        _table->Header = V1 ? new ServiceHeader { Size = 32, Version = 1 } : new ServiceHeader { Size = (uint)sizeof(UiAmmoNative.Table), Version = 2 };
        _table->Publish = &Publish;
        _table->GetContext = &GetContext;
        _table->TakePicks = &TakePicks;
        _table->List = &List;
        return (nint)_table;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Publish(ulong owner, UiAmmoNative.Publish* p) => 3;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetContext(ulong owner, uint kind, UiAmmoNative.Context* o) => 2;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TakePicks(ulong owner, UiAmmoNative.Pick* o, uint capacity, uint* written)
    {
        *written = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int List(uint stock, UiAmmoNative.List* o)
    {
        if (o == null || o->Size < UiAmmoNative.ListHeadSize) return 1;
        var rows = o->Size >= (uint)sizeof(UiAmmoNative.List);
        Asked.Add(stock);
        if (rows) FullReads++;
        var size = rows ? (uint)sizeof(UiAmmoNative.List) : (uint)UiAmmoNative.ListHeadSize;
        new Span<byte>(o, (int)size).Clear();
        o->Size = size;
        o->Stock = stock;
        if (Rc != 0) return Rc;
        o->Stock = stock == UiAmmoNative.StockActive ? Stock : stock;
        o->Active = Stock;
        o->HeldItem = Held;
        o->Session = 3;
        o->LocalPlayer = 17;
        o->Revision = Revision;
        if (o->Stock >= UiAmmoNative.StockCount) return 0;
        o->Count = (uint)Rows.Length;
        o->Total = Total ?? (uint)Rows.Length;
        o->Selected = Selected < 0 ? 0u : (uint)Selected;
        o->Valid = Selected < 0 ? 0u : 1u;
        if (rows)
            for (var i = 0; i < Rows.Length; i++) o->Rows[i] = new UiAmmoNative.ListRow { Item = Rows[i].Item, Count = Rows[i].Count };
        return 0;
    }
}
