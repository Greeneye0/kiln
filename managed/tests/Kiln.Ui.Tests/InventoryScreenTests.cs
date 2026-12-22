// SPDX-License-Identifier: MIT
// Ui.Inventory's screens (0.2.0-dev.30, slice 2): which backpack or chest screen is open with the chest's entity
// (GameScreen.Target, InventoryScreen.Of), the ScreenChanged events, AddPanel's rules (the row, kiln.ui.inventory v2, the
// screens a panel shows on, When) and where a panel docks beside the slots. The native screen view's rules are the host
// test's: native/core/tests/ui_values_test.cpp (S5c).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.FakeUi;
using UiValuesTestSuite;
using Xunit;

namespace UiInventoryTestSuite;

[Collection(UiSerial.Name)]
public sealed unsafe class InventoryScreenTests : IDisposable
{
    private readonly IKilnBackend _previous;
    private static readonly HashSet<string> Rows = ["ui.slots.inspect", "ui.slots.click", "ui.inventory.panels"];
    private static UiInventoryNative.ScreenView _view;
    private static int _viewCalls;

    public InventoryScreenTests()
    {
        _previous = Backend.Current;
        FakeUiValues.Install();
        FakeInventory.Install();
        UpgradeToV2();
        Use(new FakeInventory.Backend(Rows));
        UiNative.ScreenTargetOverride = () => 4242;
        _view = default;
        _viewCalls = 0;
    }

    // kiln.ui.inventory v2: the v1 fake with screen_view appended
    private static void UpgradeToV2()
    {
        var v2 = (UiInventoryNative.TableV2*)NativeMemory.AllocZeroed((nuint)sizeof(UiInventoryNative.TableV2));
        v2->Base = *FakeInventory.Table;
        v2->Base.Header = new ServiceHeader { Size = (uint)sizeof(UiInventoryNative.TableV2), Version = 2 };
        v2->GetScreenView = &ScreenView;
        NativeMemory.Free(FakeInventory.Table);
        FakeInventory.Table = (UiInventoryNative.Table*)v2;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ScreenView(ulong owner, float w, float h, UiInventoryNative.ScreenView* o)
    {
        _viewCalls++;
        var size = o->Size;
        *o = _view;
        o->Size = size;
        return 0;
    }

    private static void Use(IKilnBackend b)
    {
        Backend.Current = b;
        UiValuesNative.ResetForTests();
        UiInventoryBridge.ResetForTests();
        UiInventoryScreens.ResetForTests();
        Events.Reset();
    }

    public void Dispose()
    {
        UiInventoryScreens.ResetForTests();
        UiInventoryBridge.ResetForTests();
        UiNative.ScreenTargetOverride = null;
        Backend.Current = _previous;
        UiValuesNative.ResetForTests();
        FakeInventory.Free();
        FakeUiValues.Free();
        Events.Reset();
    }

    private static UiNative.Screen Native(HudScreen hud, byte crafting = 0, GameUiState state = GameUiState.Play) => new()
    {
        Size = (uint)Unsafe.SizeOf<UiNative.Screen>(), UiState = (byte)state, HudScreen = (byte)hud, Crafting = crafting, Available = 1,
    };

    private static GameScreen Screen(HudScreen hud, byte crafting = 0, GameUiState state = GameUiState.Play) =>
        GameScreen.From(Native(hud, crafting, state));

    [Fact]
    public void AChestScreenNamesItsEntityOtherScreensDoNot()
    {
        Assert.Equal(new EntityId(4242), Screen(HudScreen.StorageChest).Target);
        Assert.Equal(new EntityId(4242), Screen(HudScreen.CommerceProductChest).Target);
        Assert.Equal(new EntityId(4242), Screen(HudScreen.FactoryCrafting).Target);
        Assert.Equal(new EntityId(4242), Screen(HudScreen.FactoryCrafting).Crafting!.Value.Station);  // one read, both places
        Assert.Equal(EntityId.None, Screen(HudScreen.Backpack).Target);
        Assert.Equal(EntityId.None, Screen(HudScreen.InGame).Target);
        Assert.Equal(EntityId.None, Screen(HudScreen.StorageChest, state: GameUiState.PreGame).Target);
        UiNative.ScreenTargetOverride = () => 0;
        Assert.Equal(EntityId.None, Screen(HudScreen.StorageChest).Target);  // not named yet / not read on this build
    }

    [Fact]
    public void InventoryScreensAreTheBackpackAndChests()
    {
        Assert.Equal(new InventoryScreen(InventoryScreenKind.Backpack, HudScreen.Backpack, EntityId.None),
            InventoryScreen.Of(Screen(HudScreen.Backpack)));
        Assert.Equal(InventoryScreenKind.Backpack, InventoryScreen.Of(Screen(HudScreen.InGameMenu))?.Kind);
        Assert.Null(InventoryScreen.Of(Screen(HudScreen.InGameMenu, crafting: 1)));  // its crafting tab: Ui.Crafting
        Assert.Equal(new InventoryScreen(InventoryScreenKind.Chest, HudScreen.StorageChest, new EntityId(4242)),
            InventoryScreen.Of(Screen(HudScreen.StorageChest)));
        Assert.Equal(InventoryScreenKind.Chest, InventoryScreen.Of(Screen(HudScreen.CommerceProductChest))?.Kind);
        foreach (var other in new[] { HudScreen.InGame, HudScreen.FactoryCrafting, HudScreen.StationBasedCrafting,
                     HudScreen.ReadOnlyLootChest, HudScreen.Map, HudScreen.ShroudForge })
            Assert.Null(InventoryScreen.Of(Screen(other)));
        Assert.Null(InventoryScreen.Of(Screen(HudScreen.Backpack, state: GameUiState.PreGame)));
        Assert.Null(InventoryScreen.Of(GameScreen.None));
    }

    [Fact]
    public void ScreenChangedSaysOpenChangeAndClose()
    {
        var seen = new List<(InventoryScreen? Prev, InventoryScreen? Cur)>();
        Ui.Inventory.ScreenChanged += (p, c) => seen.Add((p, c));
        UiInventoryScreens.ScreenChanged(Screen(HudScreen.InGame));
        Assert.Empty(seen);                                                     // no inventory screen before or after
        UiNative.ScreenTargetOverride = () => 0;
        UiInventoryScreens.ScreenChanged(Screen(HudScreen.StorageChest));       // the chest opens, its entity not named yet
        UiNative.ScreenTargetOverride = () => 777;
        UiInventoryScreens.ScreenChanged(Screen(HudScreen.StorageChest));       // the game names it a frame later
        UiInventoryScreens.ScreenChanged(Screen(HudScreen.StorageChest));       // the same: no event
        UiInventoryScreens.ScreenChanged(Screen(HudScreen.InGame));             // closed
        Assert.Equal(3, seen.Count);
        Assert.Null(seen[0].Prev);
        Assert.Equal(new InventoryScreen(InventoryScreenKind.Chest, HudScreen.StorageChest, EntityId.None), seen[0].Cur);
        Assert.Equal(new EntityId(777), seen[1].Cur?.Container);
        Assert.Equal(EntityId.None, seen[1].Prev?.Container);
        Assert.Equal(new EntityId(777), seen[2].Prev?.Container);
        Assert.Null(seen[2].Cur);
        Assert.Null(Ui.Inventory.Screen);  // no kiln.ui here: Ui.Screens.Current is None
    }

    [Fact]
    public void ScreenChangedIsPostedOnTheBus()
    {
        var got = new List<InventoryScreenChangedEvent>();
        Events.On<InventoryScreenChangedEvent>(got.Add);
        UiInventoryScreens.ScreenChanged(Screen(HudScreen.Backpack));
        Events.DrainQueued();
        Assert.Single(got);
        Assert.Equal(InventoryScreenKind.Backpack, got[0].Current?.Kind);
        Assert.Null(got[0].Previous);
    }

    [Theory]
    [InlineData(-0.5f, 10, "-50% Healing Received")]
    [InlineData(0.25f, 25, "+25% Healing Received")]
    public void SharedHealingReceivedAloneLeavesTheBackpackPanelClosed(float share, int expectedHeal, string tooltip)
    {
        using var panel = ModAttributePanel.AddPanel();
        UiInventoryScreens.ScreenChanged(Screen(HudScreen.Backpack));
        var player = new EntityId(1);
        var mod = HostAccess.CreateContext(new ModInfo("spells", "Spells", "1.0", "."), 93, ".");
        var previous = HostAccess.Current;
        var joined = ModAttributeRegistry.IsJoinedClient;
        var subscribes = HealingReceivedRuntime.Subscribes;
        IReadOnlyList<string> afterRetire;
        ResetAttributes();
        try
        {
            ModAttributeRegistry.IsJoinedClient = static () => true;
            HealingReceivedRuntime.Subscribes = false;
            HostAccess.Current = mod;
            var shared = Attributes.HealingReceived;
            Assert.Same(shared, Attributes.FindMod("kiln:healing-received"));
            Assert.True(shared.Replicated);
            Assert.Empty(UiInventoryScreens.Showing());
            Assert.Empty(ModAttributePanel.Rows(player));

            // A status still changes healing without opening a window.
            ModAttributeRegistry.ApplyRemote([(player.Value, shared.Id.Value, share)]);
            var heal = new EntityHealEvent(new CombatNative.Event
            {
                Kind = CombatNative.Heal, Target = player.Value, Amount = 20, HealthBefore = 10, HealthMax = 500, Cause = (byte)HealCause.Hit,
            });
            HealingReceivedRuntime.Apply(heal);
            Assert.Equal(expectedHeal, heal.Amount);

            // An item granting the same bonus still names it on its tooltip.
            var item = new ItemId(1);
            ModAttributeItems.ApplyRemote(1, 1, 0, [(item.Value, shared.Id.Value, share)]);
            Assert.Equal(tooltip, Assert.Single(ModAttributeItemLines.LinesFor(item).Lines).Text.ToString());
            Assert.Empty(UiInventoryScreens.Showing());
            Assert.Empty(ModAttributePanel.Rows(player));

            // A mod can still opt in with the same name, even at its default value.
            Attributes.Define("healing-received", new() { Shown = true, Format = AttributeFormat.Share });
            Assert.Equal([ModAttributePanel.Title], UiInventoryScreens.Showing());
            var row = Assert.Single(ModAttributePanel.Rows(player));
            Assert.Equal("Healing Received", row.Name);
            Assert.Equal("+0%", row.Value);
            Assert.Equal("(spells)", row.Hover);
        }
        finally
        {
            HostAccess.Current = previous;
            mod.Retire();
            afterRetire = UiInventoryScreens.Showing();
            HealingReceivedRuntime.Subscribes = subscribes;
            ModAttributeRegistry.IsJoinedClient = joined;
            ResetAttributes();
        }
        Assert.Empty(afterRetire);

        static void ResetAttributes()
        {
            HealingReceivedRuntime.ResetDefinitionForTests();
            ModAttributeRegistry.ResetForTests();
            ModAttributeRelay.ResetForTests();
            ModAttributeItems.ForgetRemote();
            ModAttributeItemLines.ResetForTests();
        }
    }

    // A late call is code of a mod that already unloaded (its thread, a timer, an await) that still calls Kiln. Its dead
    // instance is refused exactly as before ("the mod is unloading"); with no mod on its thread it used to add Kiln's own
    // panel: now it adds nothing and throws nothing.
    [Fact]
    public void A_late_call_of_an_unloaded_mod_adds_no_panel_not_even_as_kiln()
    {
        var mod = HostAccess.CreateContext(new ModInfo("panel-late", "Late", "1.0", "."), 94, ".");
        UiInventoryScreens.ScreenChanged(Screen(HudScreen.Backpack));
        UiLateExact.KeepsItsThrow(mod, () => Ui.Inventory.AddPanel("late", (_, _) => { }), () => UiInventoryScreens.Showing().Count);
        Assert.Empty(UiInventoryScreens.Showing());
    }

    [Fact]
    public void AddPanelNeedsTheRowAndScreenViewAndShowsOnItsScreens()
    {
        Use(new FakeInventory.Backend(["ui.slots.inspect", "ui.slots.click"]));
        Assert.Throws<KilnUnavailableException>(() => Ui.Inventory.AddPanel("x", (_, _) => { }));
        Use(new FakeInventory.Backend(Rows));
        Assert.Throws<ArgumentException>(() => Ui.Inventory.AddPanel("x", (_, _) => { }, new InventoryPanelOptions { Width = 0 }));
        Assert.Throws<ArgumentException>(() => Ui.Inventory.AddPanel("x", (_, _) => { }, new InventoryPanelOptions { Screens = 0 }));

        using var both = Ui.Inventory.AddPanel("both", (_, _) => { });
        using var chests = Ui.Inventory.AddPanel("chests", (_, _) => { }, new InventoryPanelOptions { Screens = InventoryScreens.Chest, Interactive = false });
        using var known = Ui.Inventory.AddPanel("known chest", (_, _) => { },
            new InventoryPanelOptions { Screens = InventoryScreens.Chest, When = s => s.Container.Value != 0 });
        Assert.Equal(0, UiInventoryScreens.VisiblePanels);                     // no inventory screen open
        UiInventoryScreens.ScreenChanged(Screen(HudScreen.Backpack));
        Assert.Equal(["both"], UiInventoryScreens.Showing());
        Assert.Equal(1, UiInventoryScreens.InteractivePanels);
        UiNative.ScreenTargetOverride = () => 0;
        UiInventoryScreens.ScreenChanged(Screen(HudScreen.StorageChest));
        Assert.Equal(["both", "chests"], UiInventoryScreens.Showing());
        Assert.Equal(3, UiInventoryScreens.VisiblePanels);                     // the overlay draws for every candidate
        Assert.Equal(2, UiInventoryScreens.InteractivePanels);
        UiNative.ScreenTargetOverride = () => 31;
        UiInventoryScreens.ScreenChanged(Screen(HudScreen.StorageChest));
        Assert.Equal(["both", "chests", "known chest"], UiInventoryScreens.Showing());
        chests.Dispose();
        Assert.Equal(["both", "known chest"], UiInventoryScreens.Showing());
        UiInventoryScreens.ScreenChanged(Screen(HudScreen.FactoryCrafting));   // a factory: Ui.Crafting's panels, not these
        Assert.Empty(UiInventoryScreens.Showing());
        Assert.Equal(0, UiInventoryScreens.VisiblePanels);
    }

    [Fact]
    public void AnOlderKilnCoreWithoutScreenViewRefusesPanels()
    {
        // a v1 table (40 bytes): T2 is null, AddPanel says why
        var v1 = (UiInventoryNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(UiInventoryNative.Table));
        *v1 = *FakeInventory.Table;
        v1->Header = new ServiceHeader { Size = (uint)sizeof(UiInventoryNative.Table), Version = 1 };
        NativeMemory.Free(FakeInventory.Table);
        FakeInventory.Table = v1;
        Use(new FakeInventory.Backend(Rows));
        Assert.True(UiInventoryNative.T != null);
        Assert.True(UiInventoryNative.T2 == null);
        var e = Assert.Throws<KilnUnavailableException>(() => Ui.Inventory.AddPanel("x", (_, _) => { }));
        Assert.Contains("v2", e.Message);
    }

    [Fact]
    public void APanelDocksBesideTheSlots()
    {
        var all = new UiInventoryScreens.Box(400, 200, 900, 500);       // both grids: x 400..1300
        var chest = new UiInventoryScreens.Box(900, 260, 400, 300);     // the chest's grid on the right
        // right of every slot, level with the chest's top
        Assert.Equal((1316f, 260f), UiInventoryScreens.Dock(InventoryPanelSide.Right, all, chest, 300, 0, 1920, 1080, 1));
        // a second panel on that side goes under the first
        Assert.Equal((1316f, 400f), UiInventoryScreens.Dock(InventoryPanelSide.Right, all, chest, 300, 140, 1920, 1080, 1));
        // scale 2: the gap doubles
        Assert.Equal(1332f, UiInventoryScreens.Dock(InventoryPanelSide.Right, all, chest, 300, 0, 1920, 1080, 2).X);
        // no room on the right: left of the slots
        Assert.Equal(84f, UiInventoryScreens.Dock(InventoryPanelSide.Right, all, chest, 300, 0, 1500, 1080, 1).X);
        // room on neither side: kept on the screen at its right edge
        var wide = new UiInventoryScreens.Box(100, 200, 1700, 500);
        Assert.Equal(1612f, UiInventoryScreens.Dock(InventoryPanelSide.Right, wide, wide, 300, 0, 1920, 1080, 1).X);
        // Left: left of the slots, else right of them, else the left margin
        Assert.Equal(84f, UiInventoryScreens.Dock(InventoryPanelSide.Left, all, chest, 300, 0, 1920, 1080, 1).X);
        Assert.Equal(1116f, UiInventoryScreens.Dock(InventoryPanelSide.Left, all with { X = 200, W = 900 }, chest, 300, 0, 1920, 1080, 1).X);
        Assert.Equal(8f, UiInventoryScreens.Dock(InventoryPanelSide.Left, wide, wide, 300, 0, 1920, 1080, 1).X);
        // Below: under every slot, at the chest's left edge
        Assert.Equal((900f, 716f), UiInventoryScreens.Dock(InventoryPanelSide.Below, all, chest, 300, 0, 1920, 1080, 1));
        // never off the screen
        var (bx, by) = UiInventoryScreens.Dock(InventoryPanelSide.Below, all with { H = 2000 }, chest, 300, 0, 1920, 1080, 1);
        Assert.True(bx >= 8 && by <= 1072);
    }

    private static readonly List<(float X, float Y, float W)> Placed = [];
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void NextPos(float x, float y, uint cond, float px, float py) => Placed.Add((x, y, 0));
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void NextSize(float w, float h, uint cond) => Placed[^1] = Placed[^1] with { W = w };
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte BeginOpen(NativeStr title, byte* open, uint flags) => 1;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void WindowRect(float* x, float* y, float* w, float* h) => (*x, *y, *w, *h) = (0, 0, 0, 100);

    // The whole draw with the game's menu opened on another tab (it keeps that HUD screen on every tab): on Character the
    // slots drawn are the worn gear, from 567 units left of the middle to 428 right (kiln#408).
    [Theory]
    [InlineData(HudScreen.InGameMenu)]
    [InlineData(HudScreen.Backpack)]
    public void OnTheCharacterTabPanelsStandBesideThePageNotOnItsStats(HudScreen opener)
    {
        var (reader, screens) = (EquipmentPanel.CharacterTab, EquipmentPanel.CurrentScreen);
        FakeUiTable.Install();
        UiNative.ResetForTests();
        try
        {
            ref var t = ref FakeUiTable.Table->Base.Base.Base;
            t.Begin = &BeginOpen;
            t.SetNextWindowPos = &NextPos;
            t.SetNextWindowSize = &NextSize;
            t.WindowRect = &WindowRect;
            var screen = Screen(opener) with { Frame = 41 };
            EquipmentPanel.CurrentScreen = () => screen;
            using var attributes = Ui.Inventory.AddPanel("Attributes", (_, _) => { }, new InventoryPanelOptions { Screens = InventoryScreens.Backpack, Width = 260 });
            using var left = Ui.Inventory.AddPanel("left", (_, _) => { }, new InventoryPanelOptions { Side = InventoryPanelSide.Left });
            using var below = Ui.Inventory.AddPanel("below", (_, _) => { }, new InventoryPanelOptions { Side = InventoryPanelSide.Below });
            UiInventoryScreens.ScreenChanged(screen);

            (float X, float Y, float W)[] At(float w)
            {
                var slots = new UiValuesNative.Rect { X = w / 2 - 567, Y = 138, Width = 995, Height = 818 };
                _view = new() { Ok = 1, Kind = UiInventoryNative.ViewBackpack, SlotCount = 14, PlayerSlots = 14, AllPx = slots, PlayerPx = slots };
                Placed.Clear();
                UiInventoryScreens.Draw(new UiDraw { Frame = new UiNative.Frame { Width = w, Height = 1080, DpiScale = 1, Number = 1 } });
                return [.. Placed];
            }

            // not on Character (or the tab is not known): beside the slots, as always
            EquipmentPanel.CharacterTab = null;
            var before = At(1920);
            Assert.Equal([(1404f, 138f, 260f), (77f, 138f, 300f), (393f, 972f, 300f)], before);
            EquipmentPanel.CharacterTab = () => default;
            Assert.Equal(before, At(1920));

            // on Character, 16:9: no room right of the stats box; both in the strip left of the labels (344), one under the
            // other. Below keeps its place. A frame between the menu's state and the screen's changes nothing.
            foreach (var menuFrame in new ulong[] { 40, 41, 42 })
            {
                EquipmentPanel.CharacterTab = () => (7, menuFrame);
                Assert.Equal([(68f, 138f, 260f), (28f, 248f, 300f), (393f, 972f, 300f)], At(1920));
            }
            // 32:9: room right of the stats box, which ends 889 right of the middle
            var wide = At(3840);
            Assert.Equal((1920f + 889 + 16, 138f), (wide[0].X, wide[0].Y));
            Assert.Equal((1920f - 616 - 16 - 300, 138f), (wide[1].X, wide[1].Y));
            // a menu state that stopped long ago says nothing
            EquipmentPanel.CharacterTab = () => (7, 20);
            Assert.Equal(before, At(1920));
        }
        finally
        {
            (EquipmentPanel.CharacterTab, EquipmentPanel.CurrentScreen) = (reader, screens);
            FakeUiTable.Free();
            UiNative.ResetForTests();
        }
    }

    [Fact]
    public void OnTheCharacterTabPanelsKeepClearOfTheEquipmentPanel()
    {
        static (float X, float Y) At(float w, float used, float screenW, EquipmentPanel.Box? equipment) =>
            UiInventoryScreens.DockCharacter(InventoryPanelSide.Left, 138, w, used, screenW, 1080, 1, screenW / 2 - 616, screenW / 2 + 889, equipment);
        var equipment = new EquipmentPanel.Box(8, 330, 312, 420);
        Assert.Equal((68f, 138f), At(260, 0, 1920, null));
        Assert.Equal((8f, 766f), At(260, 0, 1920, equipment));      // the strip holds one: under it
        Assert.Equal((8f, 876f), At(260, 110, 1920, equipment));    // and the next under that
        Assert.Equal((1028f, 138f), At(260, 0, 3840, equipment));   // a wide screen: between it and the page
        // wider than the strip: at the screen's edge, over labels at most, never over the stats box
        Assert.Equal((8f, 138f), At(400, 0, 1920, null));
        // right only where the stats box leaves room
        Assert.Equal(InventoryPanelSide.Left, UiInventoryScreens.CharacterSide(InventoryPanelSide.Right, 260, 1920, 1, 1849));
        Assert.Equal(InventoryPanelSide.Right, UiInventoryScreens.CharacterSide(InventoryPanelSide.Right, 260, 2580, 1, 2179));
        Assert.Equal(InventoryPanelSide.Left, UiInventoryScreens.CharacterSide(InventoryPanelSide.Left, 260, 3840, 1, 2809));
    }
}
