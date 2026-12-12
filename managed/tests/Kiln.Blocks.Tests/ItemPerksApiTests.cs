// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.BlocksTests;

public sealed class ItemPerksApiTests
{
    // This is a consumer of the two public assemblies. All four expressions must compile with the
    // existing PerkRef, including nullable lifting and the BlockHandle<PerkBlock> conversion.
    private static async Task<GearResult> Consumer(ItemInstanceRef item, BlockHandle<PerkBlock> handle)
    {
        GearResult one = await Items.SetPerk(item, slot: 2, "mymod:sharpness-t5");
        if (!one.Ok) return one;
        GearResult many = await Items.SetPerks(item, ["mymod:sharpness-t5", null, handle, "game:perk_damage_ice", "none"]);
        if (!many.Ok) return many;
        PerkRef? p = Items.GearOf(item)?.Perks[2].Perk;
        if (p == null) return await Items.SetPerk(item, 2, handle);
        return await Items.SetPerk(item, 2, null);
    }

    [Fact]
    public void PerkSlotExposesTheExistingNullablePerkType()
    {
        Func<ItemInstanceRef, BlockHandle<PerkBlock>, Task<GearResult>> consumer = Consumer;
        Assert.NotNull(consumer);
        var slot = new PerkSlot(2, true, false, true);
        Assert.Null(slot.Perk);
        PerkRef? p = (slot with { PerkName = "mymod:sharpness-t5", IsOverridden = true }).Perk;
        Assert.Equal("mymod:sharpness-t5", p?.Value);
        Assert.False(string.IsNullOrWhiteSpace(p?.DisplayName));
        Assert.Equal("None", new PerkRef("none").DisplayName);
        Assert.False(string.IsNullOrWhiteSpace(default(PerkRef).DisplayName));
        Assert.True(PerkNames.TryResolve("none", out var id, out var display));
        Assert.Equal(0u, id);
        Assert.Equal("None", display);
    }

    [Fact]
    public void DottedModAndBlockNamesRoundTripByIdentity()
    {
        const string name = "my.mod.sharpness.t5";
        Assert.Equal("my.mod:sharpness.t5", PerkNames.Catalog.CloneName(name, BlockIds.Derive("my.mod", "perk", "sharpness.t5")));
        Assert.Equal("my:mod.sharpness.t5", PerkNames.Catalog.CloneName(name, BlockIds.Derive("my", "perk", "mod.sharpness.t5")));
    }

    [Fact]
    public async Task InvalidSlotOrPartialArrayFailsBeforeTouchingGear()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Items.SetPerk(default, -1, "none"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Items.SetPerk(default, 5, null));
        await Assert.ThrowsAsync<ArgumentException>(() => Items.SetPerks(default, [null, null]));
        await Assert.ThrowsAsync<ArgumentException>(() => Items.SetPerks(default, [null, null, null, null, null, null]));
    }
}
