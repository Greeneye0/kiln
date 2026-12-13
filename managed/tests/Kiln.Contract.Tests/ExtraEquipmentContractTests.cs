// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class ExtraEquipmentContractTests : ContractTest
{
    [Fact]
    public void OfflineRegistrationNamesTheStorageServiceAndThereIsNoStaleClientCopy()
    {
        AssertUnavailable("items.storage", () => Items.RegisterEquipmentSlot("ring", "Ring", new ItemId(5)));
        Assert.Empty(Items.LocalExtraEquipment);
    }

    [Fact]
    public void EquipmentViewsCarryOnlyTheOwnerChoicesAndRejectBadFitMasksAndDuplicateSlots()
    {
        var slot = new ExtraEquipmentSlotView("mod:ring", "Extra ring", "Accessories", new(1), default, 0, 0);
        var choice = new EquipmentChoice(new(2), 1, 5, 1);
        var sheet = new EquipmentSheet(3, 1, [slot], [choice], ItemsStatus.Done);
        static EquipmentSheet Copy(EquipmentSheet m)
        {
            var w = new NetWriter();
            EquipmentSheet.Encode(m, w);
            Assert.True(w.Length <= EquipmentSheet.MaxBytes);
            var r = new NetReader(w.WrittenSpan);
            return EquipmentSheet.Decode(ref r);
        }

        var copy = Copy(sheet);
        Assert.Equal("Extra ring", Assert.Single(copy.Slots).DisplayName);
        Assert.Equal(choice, Assert.Single(copy.Pack));
        Assert.True(copy.Allows(0, 0));
        Assert.False(copy.Allows(0, -1));
        Assert.False(copy.Allows(1, 0));
        Assert.Throws<NetFormatException>(() => Copy(sheet with { Slots = [slot, slot] }));
        Assert.Throws<NetFormatException>(() => Copy(sheet with { Pack = [choice with { Fits = 2 }] }));
        Assert.Throws<NetFormatException>(() => Copy(sheet with { View = 0 }));
        Assert.Throws<NetFormatException>(() => Copy(sheet with { Slots = [] }));
    }

    [Fact]
    public void EquipmentPickCarriesOnlyTheDisplayedRevisionAndIndices()
    {
        static EquipmentPick Copy(EquipmentPick m)
        {
            var w = new NetWriter();
            EquipmentPick.Encode(m, w);
            Assert.Equal(13, w.Length);
            var r = new NetReader(w.WrittenSpan);
            return EquipmentPick.Decode(ref r);
        }
        var pick = new EquipmentPick(5, 13, 0, -1);
        Assert.Equal(pick, Copy(pick));
        Assert.Throws<NetFormatException>(() => Copy(pick with { Seq = 0 }));
        Assert.Throws<NetFormatException>(() => Copy(pick with { Slot = EquipmentSheet.MaxSlots }));
        Assert.Throws<NetFormatException>(() => Copy(pick with { Choice = -2 }));
        Assert.Throws<NetFormatException>(() => Copy(pick with { Choice = EquipmentSheet.MaxPack }));
    }
}
