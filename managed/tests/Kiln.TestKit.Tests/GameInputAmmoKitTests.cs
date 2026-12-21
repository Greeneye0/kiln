// SPDX-License-Identifier: MIT
// The kit's fake kiln.ui.ammo v2 (Fakes/UiAmmo/): Kiln.Ui's GameInput.Ammo and GameInput.AmmoOf read the lists the HUD
// shows from it, as the game's selection input reads them: the game's rows or the rows a mod composed, in order, the
// selection, the item in hand, any kind a test holds, and the list's row switched off.
using Xunit;

namespace Kiln.TestKit.Tests;

[Collection("UiAmmoFake")]
public sealed class GameInputAmmoKitTests
{
    private static readonly ItemId Bow = new(0xB0), Staff = new(0x5A), Hammer = new(0x4A);
    private static AmmoListRow R(uint item, int count) => new(new ItemId(item), count);
    private static (uint, int)[] Rows(PlayerAmmo a) => a.Select(e => (e.Item.Value, e.Count)).ToArray();

    [Fact]
    public void TheListOfTheItemInHandIsTheGamesInItsOrderWithTheSelection()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var none = kiln.Run(() => GameInput.Ammo);
        Assert.True(none.Known);
        Assert.Equal(AmmoKinds.None, none.Kind);
        Assert.Empty(none);
        kiln.AmmoList.Hold(AmmoListKind.Arrow, Bow, R(0x10, 20), R(0x11, 3));
        var a = kiln.Run(() => GameInput.Ammo);
        Assert.Equal((AmmoKinds.Arrow, Bow), (a.Kind, a.Held));
        Assert.Equal([(0x10u, 20), (0x11u, 3)], Rows(a));
        Assert.Equal([0, 1], a.Select(e => e.Index));
        Assert.Equal(0, a.SelectedIndex);  // the selection rests on the first row
        kiln.AmmoList.Select(AmmoListKind.Arrow, new ItemId(0x11));
        var b = kiln.Run(() => GameInput.Ammo);
        Assert.Equal(1, b.SelectedIndex);
        Assert.Equal(new ItemId(0x11), b.Selected?.Item);
        Assert.NotEqual(a.Revision, b.Revision);
        Assert.Same(b, kiln.Run(() => GameInput.Ammo));  // nothing changed: the same list
        kiln.AmmoList.SetGameRows(AmmoListKind.Arrow, R(0x11, 2));
        var c = kiln.Run(() => GameInput.Ammo);
        Assert.Equal([(0x11u, 2)], Rows(c));
        Assert.Equal(0, c.SelectedIndex);  // still on its item
        kiln.AmmoList.Unhold(AmmoListKind.Arrow);
        var d = kiln.Run(() => GameInput.Ammo);
        Assert.Equal((AmmoKinds.None, 0), (d.Kind, d.Count));
    }

    [Fact]
    public void TheListIsTheOneAModComposedAndAmmoOfReadsAListNotInHand()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        kiln.AmmoList.Hold(AmmoListKind.Arrow, Bow, R(0x10, 20));
        using var p = kiln.Run(() => Ui.AmmoList.Provide(AmmoListKind.Arrow, c => [R(0x30, 12), R(0x31, 1)],
            new AmmoListOptions { Mode = AmmoListMode.Replace }));
        Assert.Equal([(0x10u, 20)], Rows(kiln.Run(() => GameInput.Ammo)));  // until the next UI frame
        kiln.Step();
        Assert.Equal([(0x30u, 12), (0x31u, 1)], Rows(kiln.Run(() => GameInput.Ammo)));  // place i: what SelectAmmo(i) picks
        kiln.AmmoList.Hold(AmmoListKind.Spell, Staff, R(0x40, 2));
        var spells = kiln.Run(() => GameInput.Ammo);
        Assert.Equal((AmmoKinds.Spell, Staff), (spells.Kind, spells.Held));
        var arrows = kiln.Run(() => GameInput.AmmoOf(AmmoKinds.Arrow));
        Assert.Equal((AmmoKinds.Arrow, Staff), (arrows.Kind, arrows.Held));  // Held: the item in hand
        Assert.Equal([(0x30u, 12), (0x31u, 1)], Rows(arrows));
        Assert.Empty(kiln.Run(() => GameInput.AmmoOf(AmmoKinds.FishingBait)));
    }

    [Fact]
    public void AnyKindATestHoldsIsListedUpTo128RowsAndTheListRowOffLeavesItUnknown()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        kiln.AmmoList.Hold(AmmoKinds.BuildingMaterial, Hammer, R(0x60, 50), R(0x61, 7));
        var m = kiln.Run(() => GameInput.Ammo);
        Assert.Equal((AmmoKinds.BuildingMaterial, Hammer), (m.Kind, m.Held));
        Assert.Equal([(0x60u, 50), (0x61u, 7)], Rows(m));
        kiln.AmmoList.Select(AmmoKinds.BuildingMaterial, new ItemId(0x61));
        Assert.Equal(1, kiln.Run(() => GameInput.Ammo).SelectedIndex);
        Assert.Throws<ArgumentException>(() => kiln.AmmoList.Hold(AmmoKinds.Arrow | AmmoKinds.Spell, Bow));
        Assert.Throws<ArgumentException>(() => kiln.AmmoList.Select(AmmoKinds.BuildingMaterial, new ItemId(0x99)));
        kiln.AmmoList.Unhold(AmmoKinds.BuildingMaterial);
        Assert.Equal(AmmoKinds.None, kiln.Run(() => GameInput.Ammo).Kind);
        kiln.AmmoList.Hold(AmmoKinds.Arrow, Bow, Enumerable.Range(1, 130).Select(i => R((uint)i, i)).ToArray());
        var many = kiln.Run(() => GameInput.Ammo);
        Assert.Equal((AmmoKinds.Arrow, 128, true), (many.Kind, many.Count, many.Truncated));
        Assert.Equal(new ItemId(128), many[127].Item);
        kiln.Capabilities.Override(Ui.AmmoList.ListCapability, false);
        Assert.False(kiln.Run(() => GameInput.Ammo).Known);
        kiln.Capabilities.ClearOverride(Ui.AmmoList.ListCapability);
        Assert.True(kiln.Run(() => GameInput.Ammo).Known);
    }
}
