// SPDX-License-Identifier: MIT
using Kiln;
using Xunit;

namespace UiInventoryTestSuite;

public sealed class EquipmentPanelTests
{
    [Fact]
    public void OnlyTheActualCharacterScreenOrTabTakesInput()
    {
        var screen = GameScreen.None with { State = GameUiState.Play, Hud = HudScreen.Character };
        Assert.True(EquipmentPanel.Shows(screen, null));
        Assert.False(EquipmentPanel.Shows(screen with { PopupOpen = true }, true));
        Assert.False(EquipmentPanel.Shows(GameScreen.None, true));
        Assert.False(EquipmentPanel.Shows(screen with { Hud = HudScreen.Backpack }, null));
        screen = screen with { Hud = HudScreen.InGameMenu };
        Assert.False(EquipmentPanel.Shows(screen, false));
        Assert.False(EquipmentPanel.Shows(screen, null));
        Assert.True(EquipmentPanel.Shows(screen, true));
    }

    // GitHub kiln#294: the game keeps the screen its key opened while the player changes tabs
    [Theory]
    [InlineData(HudScreen.Character)]
    [InlineData(HudScreen.Backpack)]
    [InlineData(HudScreen.SkillTree)]
    [InlineData(HudScreen.Journal)]
    [InlineData(HudScreen.Map)]
    [InlineData(HudScreen.InGameMenu)]
    public void TheSelectedTabDecidesWhicheverKeyOpenedTheMenu(HudScreen opened)
    {
        var screen = GameScreen.None with { State = GameUiState.Play, Hud = opened };
        Assert.True(EquipmentPanel.Shows(screen, true));
        Assert.False(EquipmentPanel.Shows(screen, false));
        Assert.False(EquipmentPanel.Shows(screen with { PopupOpen = true }, true));
    }

    [Fact]
    public void AScreenOutsideTheTabbedMenuNeverShowsThePanel()
    {
        var screen = GameScreen.None with { State = GameUiState.Play };
        foreach (var hud in new[] { HudScreen.InGame, HudScreen.SystemMenu, HudScreen.StorageChest, HudScreen.NpcDialog, HudScreen.FlameAltar })
            Assert.False(EquipmentPanel.Shows(screen with { Hud = hud }, true));
    }

    [Fact]
    public void ClickAndDragUseTheSameEmptySlotRulesAndARevisionBoundPayload()
    {
        static ExtraEquipmentSlotView Slot(string id, bool worn = false) =>
            new(id, id, "Group", new(11), worn ? new(12) : default, worn ? 1 : 0, 0);
        var sheet = new EquipmentSheet(8, 12, [Slot("test:a", true), Slot("test:b"), Slot("test:c")],
            [new(new(12), 1, 0, 7), new(new(13), 1, 0, 1)], ItemsStatus.Done);
        Assert.Equal(1, EquipmentPanel.Destination(sheet, 0, null));
        Assert.Equal(2, EquipmentPanel.Destination(sheet, 0, "test:c"));
        Assert.Equal(-1, EquipmentPanel.Destination(sheet, 1, "test:b"));
        Assert.True(sheet.Allows(0, -1));
        Assert.False(sheet.Allows(1, -1));
        Assert.False(sheet.Allows(-1, 0));
        Assert.False(sheet.Allows(1, int.MaxValue));
        var kind = EquipmentPanel.DragKind(sheet, true);
        Assert.NotEqual(kind, EquipmentPanel.DragKind(sheet, false));
        Assert.NotEqual(kind, EquipmentPanel.DragKind(sheet with { Seq = 13 }, true));
        Assert.NotEqual(kind, EquipmentPanel.DragKind(sheet with { View = 2 }, true));
    }
}
