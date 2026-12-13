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
    public void TheLargestSheetFitsItsBoundAndMalformedSheetsAndAcksAreRefused()
    {
        static byte[] Bytes(EquipmentSheet m, params byte[] tail)
        {
            var w = new NetWriter();
            EquipmentSheet.Encode(m, w);
            return [.. w.WrittenSpan, .. tail];
        }
        static EquipmentSheet Read(byte[] b)
        {
            var r = new NetReader(b);
            return EquipmentSheet.Decode(ref r);
        }

        // 32 slots with the longest key and two 255-byte labels, and 256 choices.
        var label = new string('€', EquipmentText.MaxBytes / 3);
        var big = new EquipmentSheet(uint.MaxValue, uint.MaxValue,
            [.. Enumerable.Range(0, EquipmentSheet.MaxSlots).Select(i =>
                new ExtraEquipmentSlotView($"{new string('m', 64)}:{i:d2}{new string('s', 30)}", label, label, new(1), new(2), int.MaxValue, int.MaxValue))],
            [.. Enumerable.Range(0, EquipmentSheet.MaxPack).Select(i => new EquipmentChoice(new(3), int.MaxValue, int.MaxValue, uint.MaxValue))],
            ItemsStatus.Done);
        var bytes = Bytes(big);
        Assert.True(bytes.Length <= EquipmentSheet.MaxBytes, $"{bytes.Length} > {EquipmentSheet.MaxBytes}");
        Assert.Equal(EquipmentSheet.MaxSlots, Read(bytes).Slots.Length);

        var slot = new ExtraEquipmentSlotView("mod:ring", "Extra ring", "Accessories", new(1), default, 0, 0);
        var sheet = new EquipmentSheet(3, 1, [slot], [new EquipmentChoice(new(2), 1, 5, 1)], ItemsStatus.Done);
        Assert.Single(Read(Bytes(sheet, 0, 0, 0)).Slots);
        Assert.Throws<NetFormatException>(() => Read(Bytes(sheet, 0, 0, 0, 0)));
        Assert.Throws<NetFormatException>(() => Read(Bytes(sheet, 1)));
        Assert.Throws<NetFormatException>(() => Read(Bytes(sheet)[..^1]));
        var badResult = Bytes(sheet);
        badResult[8] = 0xff;
        Assert.Throws<NetFormatException>(() => Read(badResult));
        Assert.Throws<NetFormatException>(() => Read(Bytes(sheet with { Seq = 0 })));
        Assert.Throws<NetFormatException>(() => Read(Bytes(sheet with { Slots = [new("mod:ring", "Extra ring", "Accessories", new(1), default, 1, 0)] })));
        Assert.Throws<NetFormatException>(() => Read(Bytes(sheet with { Slots = [new("mod:ring", "Extra ring", "Accessories", new(1), new(2), 0, 0)] })));
        Assert.Throws<NetFormatException>(() => Read(Bytes(sheet with { Slots = [new("mod:ring", "Extra\nring", "Accessories", new(1), default, 0, 0)] })));
        Assert.Throws<NetFormatException>(() => Read(Bytes(sheet with { Slots = [new("mod:ring", "Extra ring", " ", new(1), default, 0, 0)] })));
        Assert.Throws<NetFormatException>(() => Read(Bytes(sheet with { Slots = [new("mod:ring\n", "Extra ring", "Accessories", new(1), default, 0, 0)] })));
        Assert.Throws<NetFormatException>(() => Read(Bytes(sheet with { Slots = [new("Mod:Ring", "Extra ring", "Accessories", new(1), default, 0, 0)] })));
        Assert.Throws<NetFormatException>(() => Read(Bytes(sheet with { Slots = [new("mod:ring", "Extra ring", "Accessories", default, default, 0, 0)] })));
        Assert.Throws<NetFormatException>(() => Read(Bytes(sheet with { Pack = [new(new(2), 0, 5, 1)] })));
        Assert.Throws<NetFormatException>(() => Read(Bytes(sheet with { Pack = [new(new(2), 1, 5, 0)] })));
        Assert.Throws<NetFormatException>(() => Read(Bytes(sheet with { Pack = [new(default, 1, 5, 1)] })));
        Assert.Throws<NetFormatException>(() => Read(Bytes(sheet with { Pack = [new(new(2), 1, -1, 1)] })));

        static EquipmentAck Ack(params byte[] b)
        {
            var r = new NetReader(b);
            return EquipmentAck.Decode(ref r);
        }
        Assert.Equal(new EquipmentAck(1, 2), Ack(1, 0, 0, 0, 2, 0, 0, 0));
        Assert.Throws<NetFormatException>(() => Ack(1, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0));
        Assert.Throws<NetFormatException>(() => Ack(1, 0, 0, 0, 2, 0, 0));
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
