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

    private static unsafe GameDataEntry Entry(uint id, string name, Guid guid, bool clone = false)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(name);
        fixed (byte* p = bytes)
        {
            var data = new GameDataNative.Entry
            {
                Id = id, Name = new NativeStr { Ptr = p, Len = (nuint)bytes.Length },
                Flags = clone ? GameDataNative.Clone : 0u,
            };
            guid.TryWriteBytes(new Span<byte>(data.Guid, 16));
            return new GameDataEntry(GameDataSection.Perks, in data);
        }
    }

    [Fact]
    public void CatalogResolvesRealNamesAndInvalidatesOnSameSizeReload()
    {
        var guid = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000000");
        var other = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000000");
        var entries = new List<GameDataEntry>();
        ulong generation = 1;
        var catalog = new PerkNames.Catalog(() => (generation, entries),
            key => entries.SingleOrDefault(e => e.Guid.ToString() == key));
        Assert.False(catalog.Available);
        entries.Add(Entry(10, "Perk_Damage_Ice", guid));
        entries.Add(Entry(11, "Perk_Damage_Ice", other));
        Assert.True(catalog.Available);
        Assert.Equal(10u, catalog.Find("Perk_Damage_Ice")?.Id);
        Assert.Equal("game:perk_damage_ice~aaaaaaaa", catalog.Find(10)?.Name);
        Assert.Equal(11u, catalog.Find("game:perk_damage_ice~bbbbbbbb")?.Id);
        Assert.Equal("game:perk_damage_ice~bbbbbbbb", catalog.Find(other.ToString())?.Name);
        entries[1] = Entry(20, "Perk_Damage_Fire", Guid.NewGuid());
        generation++;
        Assert.Null(catalog.Find(11));
        Assert.Null(catalog.Find("game:perk_damage_ice~bbbbbbbb"));
        Assert.Equal(20u, catalog.Find("game:perk_damage_fire")?.Id);
        entries.Clear();
        Assert.False(catalog.Available);
        Assert.Null(catalog.Find(20));
        var unavailable = new PerkNames.Catalog(() => throw new InvalidOperationException(), _ => null);
        Assert.False(unavailable.Available);
        Assert.Null(unavailable.Find("game:perk_damage_fire"));
        Assert.Null(unavailable.Find(20));
    }

    [Fact]
    public void CatalogChecksTheBlockIdentityEvenWhenFlattenedNamesCollide()
    {
        var handle = new BlockHandle<PerkBlock>("my.mod", "sharpness.t5",
            BlockIds.Derive("my.mod", "perk", "sharpness.t5"), "my.mod.sharpness.t5", new() { Name = "Sharpness" });
        PerkRef perk = handle;
        var entry = Entry(handle.Id, handle.GameName, handle.Guid, clone: true);
        var catalog = new PerkNames.Catalog(() => (1UL, new[] { entry }),
            key => key == entry.Guid.ToString() || key == entry.Name || key == $"0x{entry.Id:x8}" ? entry : null);
        Assert.Equal(handle.Id, catalog.Find(perk.Value!)?.Id);
        Assert.Equal(perk.Value, catalog.Find(handle.Id)?.Name);
        Assert.Null(catalog.Find("my:mod.sharpness.t5"));
        Assert.Null(catalog.Find("my.mod:sharpness:t5"));
        // A saved key still resolves after the block was renamed with Was.
        entry = Entry(handle.Id, "my.mod.new-name", handle.Guid, clone: true);
        Assert.Equal(handle.Id, catalog.Find(perk.Value!)?.Id);
        Assert.Equal(handle.Id, catalog.Find(catalog.Find(handle.Id)!.Value.Name)?.Id);
    }
}
