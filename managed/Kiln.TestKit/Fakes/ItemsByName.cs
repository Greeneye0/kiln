// SPDX-License-Identifier: MIT
// Items by name on every side of the kit (since 1.0): Kiln's own Items.IdsOf, ItemId.Is, Items.NameOf and Items.ClassOf run on the
// items the test added. A joined client has no item list of a world (Items.All is empty there, as in the game), so what it knows
// comes from its game's data: GameItemCatalog, the internal names and the classes, here the same items.
namespace Kiln.TestKit;

internal static class ItemsByName
{
    public static void Start(KilnHarness harness)
    {
        Reset();
        var client = harness.Options.Side != HarnessSide.DedicatedServer;
        ItemMatcher.ClientOverride = client;
        if (client) ItemCatalog.ShippedOverride = id => harness.ItemsFake?.Item(id) is { } i ? (i.Name, "", "") : null;
        DefinedNames.ChangesOverride = static () => (ContentNames.Changes() << 16) + (ulong)Mods.All.Count;  // a mod that loads names its items
        DefinedNames.CalledOverride = (text, shown) => Called(harness, text, shown);
        ItemClassReads.DataOverride = id => harness.ItemsFake?.Item(id) is { } i ? (ItemClass)i.Class : null;
        if (!client) return;
        GameItemCatalog.Synchronous = true;
        GameItemCatalog.IdsOverride = () => ([.. (harness.ItemsFake?.Catalog ?? []).Select(static i => i.Id)], Array.Empty<uint>());
    }

    /// <summary>The test added or changed an item.</summary>
    public static void Changed() => GameItemCatalog.Invalidate();

    public static void Reset()
    {
        ItemCatalog.ShippedOverride = null;
        DefinedNames.ChangesOverride = null;
        DefinedNames.CalledOverride = null;
        ItemClassReads.ResetForTests();
        GameItemCatalog.ResetForTests();
        ItemMatcher.ResetForTests();
    }

    // what kiln.content knows, and the test's items named after a loaded mod, as an item block names its item ("my-mod.frost_crown")
    private static uint[] Called(KilnHarness harness, string text, bool shown)
    {
        var defined = ContentNames.ItemsCalled(text, shown);
        if (shown) return defined;
        var mods = Mods.All.Select(static m => m.Id).ToArray();
        var own = (harness.ItemsFake?.Catalog ?? []).Where(i => mods.Any(m => i.Name.StartsWith(m + ".", StringComparison.OrdinalIgnoreCase) &&
            ContentNames.IsCalled(new ContentNames.Def(i.Id, i.Guid, null, null, null, new Dictionary<string, string>(), false) { Mod = m, Name = i.Name }, text)));
        return [.. defined.Concat(own.Select(static i => i.Id)).Distinct().Order()];
    }
}
