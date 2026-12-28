// SPDX-License-Identifier: MIT
// Gem wave G4 offline: Kiln.Items' part of sockets on any gear (ItemSockets): the kinds as kiln.items' createPide hook
// classifies them, the allowance per mod, the re-creating request of Gems.AddSocket and the v7 mirrors' sizes. What the
// game does is the lab test (mods/tests/gems-sockets-test); the native logic is native/services/items/tests (pide_test,
// move_test replace).
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.ItemsTests;

public sealed unsafe class ItemSocketsTests
{
    [Fact]
    public void TheV7MirrorsMatchTheHeader()
    {
        Assert.Equal(40, sizeof(ItemsNative.Request));
        Assert.Equal(56, sizeof(ItemsNative.RequestEx));
        Assert.Equal(40, (int)Marshal.OffsetOf<ItemsNative.RequestEx>(nameof(ItemsNative.RequestEx.DyeItem)));
        Assert.Equal(44, (int)Marshal.OffsetOf<ItemsNative.RequestEx>(nameof(ItemsNative.RequestEx.Durability)));
        Assert.Equal(24, sizeof(ItemsNative.SocketRoll));
        Assert.Equal(sizeof(ItemsNative.TableV6) + 8, sizeof(ItemsNative.TableV7));
        Assert.Equal((0x400u, 0x800u, 0x1000u, 0x2000u),
            (ItemsNative.GemSlotAny, ItemsNative.Replace, ItemsNative.Dye, ItemsNative.DurabilityFlag));
    }

    [Theory]
    [InlineData(ItemCategory.Equipment, 37, ItemSockets.Rings)]
    [InlineData(ItemCategory.Equipment, 13, ItemSockets.Armour)]
    [InlineData(ItemCategory.Equipment, 17, ItemSockets.Armour)]
    [InlineData(ItemCategory.Equipment, 18, ItemSockets.Shields)]
    [InlineData(ItemCategory.Equipment, 38, ItemSockets.Other)]   // backpacks
    [InlineData(ItemCategory.Tools, 2, ItemSockets.Other)]
    [InlineData(ItemCategory.Weapons, 1, 0u)]                     // the game's own sockets
    [InlineData(ItemCategory.WeaponGem, 0, 0u)]
    [InlineData(ItemCategory.ColorPalette, 0, 0u)]
    [InlineData(ItemCategory.Customization, 19, 0u)]
    public void KindsAreTheNativeHooksKinds(ItemCategory category, byte slot, uint kind) =>
        Assert.Equal(kind, ItemSockets.KindOf(category, slot));

    [Fact]
    public void KilnsOwnAllowanceIsTheUnionAndEnds()
    {
        try
        {
            ItemSockets.SetAllowed(null, ItemSockets.Rings | ItemSockets.Shields);
            Assert.Equal(ItemSockets.Rings | ItemSockets.Shields, ItemSockets.AllowedKinds);
            ItemSockets.SetAllowed(null, 0);
            Assert.Equal(0u, ItemSockets.AllowedKinds);
            ItemSockets.SetAllowed(null, 0xFF);
            Assert.Equal(ItemSockets.AllKinds, ItemSockets.AllowedKinds);  // unknown bits never reach the union
        }
        finally { ItemSockets.SetAllowed(null, 0); }
    }

    // G11b: kiln:gemSockets is one more owner: its allowed kinds are OR'd with the mods' own calls; its values decode per kind
    // (the defaults allow nothing and roll nothing); a Gate mod's AllowSockets edits each kind's allowed and an at-least chance
    [Fact]
    public void TheRegistrysKindsAreOneMoreOwnerOfTheUnion()
    {
        try
        {
            ItemSockets.SetRegistryAllowed(ItemSockets.Rings);
            ItemSockets.SetAllowed(null, ItemSockets.Shields);
            Assert.Equal(ItemSockets.Rings | ItemSockets.Shields, ItemSockets.AllowedKinds);
            ItemSockets.SetRegistryAllowed(0);
            Assert.Equal(ItemSockets.Shields, ItemSockets.AllowedKinds);
            ItemSockets.SetRegistryAllowed(0xFF);
            Assert.Equal(ItemSockets.AllKinds, ItemSockets.AllowedKinds);
        }
        finally
        {
            ItemSockets.SetRegistryAllowed(0);
            ItemSockets.SetAllowed(null, 0);
        }
    }

    [Fact]
    public void TheRegistrysValuesDecodePerKind()
    {
        var v = Kiln.Registry.DeclaredRegistryValues.Parse("""
            {"registry": "kiln:gemSockets", "generation": 2, "staged": true, "entries": {"kiln:sockets": {
              "rings.allowed": true, "rings.rollChance": 0.25, "armour.allowed": false, "armour.rollChance": 0,
              "shields.allowed": false, "shields.rollChance": 0.5, "otherGear.allowed": true, "otherGear.rollChance": 0}}}
            """)!;
        var (allowed, chances) = GemSocketRegistry.Decode(v);
        Assert.Equal(ItemSockets.Rings | ItemSockets.Other, allowed);
        Assert.Equal(new[] { 0.25f, 0f, 0.5f, 0f }, chances);
        var none = Kiln.Registry.DeclaredRegistryValues.Parse("""
            {"registry": "kiln:gemSockets", "staged": true, "entries": {"kiln:sockets": {"rings.allowed": false, "rings.rollChance": 0}}}
            """)!;
        var (noneAllowed, noneChances) = GemSocketRegistry.Decode(none);
        Assert.Equal(0u, noneAllowed);
        Assert.Equal(new[] { 0f, 0f, 0f, 0f }, noneChances);
    }

    [Fact]
    public void AGateModsCallIsEachKindsAllowedAndAnAtLeastChance()
    {
        var e = GemSocketRegistry.Edits(ItemSockets.Rings | ItemSockets.Shields, 0.25f);
        Assert.Equal(4, e.Count);
        Assert.Equal("""{"registry":"kiln:gemSockets","select":{"id":"kiln:sockets"},"field":"rings.allowed","op":true}""", e[0]!.ToJsonString());
        Assert.Equal("""{"registry":"kiln:gemSockets","select":{"id":"kiln:sockets"},"field":"rings.rollChance","op":{"min":0.25}}""", e[1]!.ToJsonString());
        Assert.Equal("shields.rollChance", (string?)e[3]!["field"]);
        Assert.Single(GemSocketRegistry.Edits(ItemSockets.Armour, 0));  // no chance: the allowance alone
        Assert.Empty(GemSocketRegistry.Edits(0, 0.5f));
    }

    private sealed class FakeDeclared : Kiln.Registry.DeclaredNative.IBackend
    {
        public readonly List<string> Calls = [];
        public (int Rc, string Text) Declare(ulong owner, string schema) => (0, "{}");
        public (int Rc, string Text) Entries(ulong owner, string registry, string entries) => (0, "{}");
        public (int Rc, string Text) Resolved(string registry) => (2, "");
        public (int Rc, ulong Handle, string Text) Change(ulong owner, string ir) { Calls.Add($"change {owner} {ir}"); return (0, 9, """{"accepted": 2, "refused": [], "handle": 9}"""); }
        public int Revert(ulong owner, ulong handle) { Calls.Add($"revert {owner} {handle}"); return 0; }
        public bool SubscribeAll(Action<string, string> fn) => true;
        public (int Rc, string Text) List() => (0, "[]");
    }

    [Fact]
    public void AGateModsLayerIsItsLiveChangeReplacedAtItsNextCall()
    {
        var fake = new FakeDeclared();
        Kiln.Registry.DeclaredNative.TestBackend = fake;
        var mod = HostAccess.CreateContext(new ModInfo("gate-rings", "gate-rings", "1.0.0", Path.GetTempPath()), 41, Path.GetTempPath());
        var was = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try
        {
            Assert.Null(GemSocketRegistry.Allow(mod, ItemSockets.Rings, 0.25f));
            Assert.Single(fake.Calls);
            Assert.StartsWith("change 41 ", fake.Calls[0]);
            Assert.Contains("\"field\":\"rings.rollChance\",\"op\":{\"min\":0.25}", fake.Calls[0]);
            Assert.Contains("\"mod\":\"gate-rings\"", fake.Calls[0]);
            // the next call replaces it; None takes it back alone
            Assert.Null(GemSocketRegistry.Allow(mod, ItemSockets.Shields, 0));
            Assert.Equal(["revert 41 9"], fake.Calls.Skip(1).Take(1));
            Assert.Null(GemSocketRegistry.Allow(mod, 0, 0));
            Assert.Equal("revert 41 9", fake.Calls[^1]);
            Assert.Equal(4, fake.Calls.Count);
        }
        finally
        {
            ModContext.CurrentMod = was;
            Kiln.Registry.DeclaredNative.TestBackend = null;
            GemSocketRegistry.ResetForTests();
        }
    }

    // Review: Gear.GemSlot on an allowed kind asks kiln.items for GEM_SLOT_ANY only when the server part works here. Else
    // (gems.sockets off on this build, an older kiln.items) the flag would make the whole give Unavailable / Invalid, where
    // the guide promises "otherwise it is unchanged" (the item is given without a socket, as before v7).
    [Theory]
    [InlineData(ItemSockets.Rings, ItemSockets.Rings, true, true)]
    [InlineData(ItemSockets.Rings, ItemSockets.Rings, false, false)]
    [InlineData(ItemSockets.Armour, ItemSockets.Rings, true, false)]
    [InlineData(0u, ItemSockets.AllKinds, true, false)]
    public void AGiveAsksForASocketOnOtherGearOnlyWhenItsKindIsAllowedAndTheServerPartWorks(uint kind, uint allowed, bool serverOn,
        bool want)
    {
        var asked = false;
        Assert.Equal(want, ItemSockets.GivesAnySlot(kind, allowed, () => { asked = true; return serverOn; }));
        Assert.Equal(kind != 0 && (allowed & kind) != 0, asked);  // the native probe runs only for an allowed kind
    }

    [Fact]
    public void WithoutKilnItemsV7AGiveNeverAsksForASocketOnOtherGear()
    {
        try
        {
            ItemSockets.SetAllowed(null, ItemSockets.AllKinds);
            Assert.False(ItemSockets.ServerSocketsOn);  // no kiln.items here (unit tests)
        }
        finally { ItemSockets.SetAllowed(null, 0); }
    }

    private static ItemSockets.GearState Ring(int level = 34, int unlocked = 4, int dur = 300, int durMax = 1200, uint dye = 0) =>
        new(Found: true, Placed: true, Equipped: false, Item: new ItemId(18908173), Holder: new EntityId(2), Slot: new SlotId(0x3_0000_1234),
            HasSocket: false, Gem: ItemId.None, GemLevel: 0, Level: level, HasDurability: durMax > 0, Durability: dur,
            DurabilityMax: durMax, Dye: new ItemId(dye), PerksAvailable: 4, PerksUnlocked: unlocked);

    [Fact]
    public void ARecreationAsksForTheSameItemAtItsBaseLevelWithItsUpgradesDyeAndDurability()
    {
        var rx = ItemSockets.RecreateRequest(new EntityId(2), Ring(dye: 0x1234), ItemRarity.Epic, socket: true);
        Assert.Equal((uint)sizeof(ItemsNative.RequestEx), rx.Base.Size);
        Assert.Equal(2u, rx.Base.Entity);
        Assert.Equal(18908173u, rx.Base.Item);
        Assert.Equal(1u, rx.Base.Count);
        Assert.Equal(0x3_0000_1234ul, rx.Base.Slot);
        Assert.Equal(30u, rx.Base.Level);       // 34 with 4 upgrades: the give unlocks them again and adds 4
        Assert.Equal(4, rx.Base.Unlock);
        Assert.Equal((byte)ItemRarity.Epic, rx.Base.Rarity);
        Assert.Equal(0x1234u, rx.DyeItem);
        Assert.Equal(0.25f, rx.Durability);
        const uint want = ItemsNative.Replace | ItemsNative.AllOrNothing | ItemsNative.Level | ItemsNative.Rarity | ItemsNative.Unlock |
                          ItemsNative.GemSlot | ItemsNative.GemSlotAny | ItemsNative.Dye | ItemsNative.DurabilityFlag;
        Assert.Equal(want, rx.Base.Flags);
        Assert.Equal(0u, rx.R0 | rx.R1);
    }

    [Fact]
    public void ARecreationLeavesOutWhatTheItemDoesNotHave()
    {
        var rx = ItemSockets.RecreateRequest(new EntityId(2), Ring(level: 12, unlocked: 0, durMax: 0), null, socket: true);
        Assert.Equal(ItemsNative.Replace | ItemsNative.AllOrNothing | ItemsNative.Level | ItemsNative.GemSlot | ItemsNative.GemSlotAny,
            rx.Base.Flags);
        Assert.Equal(12u, rx.Base.Level);
        Assert.Equal(0, rx.Base.Unlock);
        var all = ItemSockets.RecreateRequest(new EntityId(2), Ring(level: 55, unlocked: 5), ItemRarity.Legendary, socket: false);
        Assert.Equal(255, all.Base.Unlock);     // 5 upgrades: "all of them"
        Assert.Equal(50u, all.Base.Level);
        Assert.Equal(0u, all.Base.Flags & (ItemsNative.GemSlot | ItemsNative.GemSlotAny));
        var broken = ItemSockets.RecreateRequest(new EntityId(2), Ring(dur: 0), null, socket: true);
        Assert.Equal(0f, broken.Durability);    // a broken item stays broken (no free repair)
    }

    // Kiln.Build's undo of a container's removal (since 0.2.0-dev.32.18) gives each piece of gear back like it was: the
    // re-creation's request without the take, never merged, into the slot it was in, with a gem slot when it had one.
    [Fact]
    public void AGiveLikeAnItemIsTheRecreationWithoutTheTakeIntoItsSlotNeverMerged()
    {
        var slot = new SlotId(0x5_0000_0777);
        var rx = ItemSockets.GiveLikeRequest(new EntityId(9), Ring(dye: 0x1234) with { HasSocket = true }, ItemRarity.Epic, slot);
        Assert.Equal(9u, rx.Base.Entity);
        Assert.Equal(slot.Value, rx.Base.Slot);
        Assert.Equal(30u, rx.Base.Level);
        Assert.Equal(4, rx.Base.Unlock);
        Assert.Equal(0x1234u, rx.DyeItem);
        Assert.Equal(0.25f, rx.Durability);
        const uint want = ItemsNative.NoMerge | ItemsNative.AllOrNothing | ItemsNative.Level | ItemsNative.Rarity | ItemsNative.Unlock |
                          ItemsNative.GemSlot | ItemsNative.GemSlotAny | ItemsNative.Dye | ItemsNative.DurabilityFlag;
        Assert.Equal(want, rx.Base.Flags);
        var plain = ItemSockets.GiveLikeRequest(new EntityId(9), Ring(), null, default);
        Assert.Equal(0u, plain.Base.Flags & (ItemsNative.Replace | ItemsNative.GemSlot | ItemsNative.GemSlotAny));
        Assert.Equal(0ul, plain.Base.Slot);                              // no slot: anywhere
    }
}
