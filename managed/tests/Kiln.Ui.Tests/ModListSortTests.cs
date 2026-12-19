// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln;

public sealed class ModListSortTests
{
    [Theory]
    [InlineData(0, "BAC")]
    [InlineData(1, "ABC")]
    [InlineData(2, "CBA")]
    [InlineData(3, "BCA")]
    [InlineData(4, "CBA")]
    [InlineData(5, "ACB")]
    [InlineData(6, "CAB")]
    public void Both_directories_sort_by_the_owner_and_keep_the_menu_and_actions_in_place(int mode, string expected)
    {
        var sort = new ModListSort((ModsSort)mode);
        var today = DateTimeOffset.UnixEpoch;
        sort.Update([
            new CatalogMod { Engine = "kiln", Id = "b", Name = "Second" },
            new CatalogMod { Engine = "kiln", Id = "a", Name = "First", Imported = today },
            new CatalogMod { Engine = "emf", Id = "c", Name = "Third", Imported = today.AddDays(-1) }
        ], m => m.Id switch { "b" => "Amy", "c" => "Zed", _ => "" });
        var owners = new[] { "A", "B", "C" }.Select(name =>
            new SettingsOwner("owner:" + name, name, SettingsOwnerKind.Mod, [], ModId: name.ToLowerInvariant())).ToArray();
        var (_, mods) = SettingsDirectory.Filter(owners, "");
        Assert.Equal(expected, string.Concat(sort.Sort(mods, o => o.Name, o => o.ModId).Select(o => o.Name)));

        KeyAction Action(string id, string? owner) =>
            new(id, id, "Group", KeyChord.None, KeyChord.None, owner is null, true) { OwnerId = owner };
        var menu = new KeyGroup("Kiln", [Action("menu", null)]);
        var groups = owners.Select(o => new KeyGroup(o.Name,
            [Action("z" + o.Name, o.ModId), Action("a" + o.Name, o.ModId)])).ToArray();
        var sorted = PageKeys.SortGroups([menu, .. groups], sort);
        Assert.Same(menu, sorted[0]);
        Assert.Equal(expected, string.Concat(sorted.Skip(1).Select(g => g.Name)));
        Assert.All(sorted.Skip(1), g => Assert.Equal("z" + g.Name, g.Actions[0].Id));
        Assert.Equal(expected.Replace("B", ""), string.Concat(PageKeys.SortGroups([groups[0], groups[2]], sort).Select(g => g.Name)));
        Assert.Equal("ABC", string.Concat(groups.Select(g => g.Name)));
    }

    // Rows equal in the order go by their owner's id, in both directions. An owner the catalog does not list as a Kiln or an EMF
    // mod (a ShroudForge mod of the same id, or no mod at all) has no facts: after the known ones in load order, as it came,
    // and last by author or by date (then by name).
    [Theory]
    [InlineData((int)ModsSort.LoadOrder, "k,e,s,n")]
    [InlineData((int)ModsSort.NameAz, "n,k,s,e")]
    [InlineData((int)ModsSort.NameZa, "e,k,s,n")]
    [InlineData((int)ModsSort.AuthorAz, "e,k,n,s")]
    [InlineData((int)ModsSort.AuthorZa, "k,e,n,s")]
    [InlineData((int)ModsSort.AddedNew, "k,e,n,s")]
    [InlineData((int)ModsSort.AddedOld, "e,k,n,s")]
    public void Ties_go_by_the_owner_and_owners_the_catalog_does_not_list_come_after_the_known_ones(int mode, string expected)
    {
        var day = DateTimeOffset.UnixEpoch;
        var sort = new ModListSort((ModsSort)mode);
        sort.Update([
            new CatalogMod { Engine = "kiln", Id = "k", Name = "Same", Imported = day },
            new CatalogMod { Engine = "emf", Id = "e", Name = "Zed", Imported = day.AddDays(-1) },
            new CatalogMod { Engine = "shroudforge", Id = "s", Name = "Same", Imported = day.AddDays(1) },
        ], m => m.Id switch { "k" => "Kay", "e" => "Eve", _ => "Sam" });
        // in the directory's order
        SettingsOwner[] owners =
        [
            new("s", "Same", SettingsOwnerKind.Mod, [], ModId: "s"), new("k", "Same", SettingsOwnerKind.Mod, [], ModId: "k"),
            new("n", "Alpha", SettingsOwnerKind.Mod, [], ModId: "n"), new("e", "Zed", SettingsOwnerKind.Mod, [], ModId: "e"),
        ];
        Assert.Equal(expected, string.Join(",", sort.Sort(owners, o => o.Name, o => o.ModId).Select(o => o.ModId)));
    }

    // A Keys group is a category: one may hold Kiln's own actions and a mod's. It goes at the place of the first mod that
    // registered one of its actions, whole and in its own order; Kiln's group (the menu's key) stays first in every order.
    [Theory]
    [InlineData((int)ModsSort.LoadOrder, "Alpha,Combat")]
    [InlineData((int)ModsSort.AddedOld, "Combat,Alpha")]
    [InlineData((int)ModsSort.NameZa, "Combat,Alpha")]
    public void A_group_of_several_owners_goes_by_its_first_mod_and_Kilns_group_stays_first(int mode, string expected)
    {
        var sort = new ModListSort((ModsSort)mode);
        sort.Update([
            new CatalogMod { Engine = "kiln", Id = "k", Name = "Alpha", Imported = DateTimeOffset.UnixEpoch },
            new CatalogMod { Engine = "emf", Id = "e", Name = "Combat", Imported = DateTimeOffset.UnixEpoch.AddDays(-1) },
        ], _ => "");
        KeyAction Action(string id, string? owner, bool menu = false) =>
            new(id, id, "Group", KeyChord.None, KeyChord.None, menu, true) { OwnerId = owner };
        var kiln = new KeyGroup("Kiln", [Action("menu", null, menu: true), Action("kiln.own", null)]);
        var combat = new KeyGroup("Combat", [Action("kiln.dodge", null), Action("e.block", "e")]);
        var alpha = new KeyGroup("Alpha", [Action("k.a", "k")]);
        var sorted = PageKeys.SortGroups([kiln, combat, alpha], sort);
        Assert.Same(kiln, sorted[0]);
        Assert.Equal(expected, string.Join(",", sorted.Skip(1).Select(g => g.Name)));
        Assert.Same(combat, sorted.Single(g => g.Name == "Combat"));
    }

    // The Settings directory is built anew each frame (new instances of the same owners): the last order is taken for the
    // same rows, and worked out again when the catalog, a name or the choice changed.
    [Fact]
    public void The_same_rows_take_the_last_order_and_a_change_sorts_again()
    {
        var sort = new ModListSort(ModsSort.LoadOrder);
        sort.Update([new CatalogMod { Engine = "kiln", Id = "b", Name = "Beta" }, new CatalogMod { Engine = "kiln", Id = "a", Name = "Alpha" }], _ => "");
        SettingsOwner[] Owners(string a = "Alpha") =>
            [new("a", a, SettingsOwnerKind.Mod, [], ModId: "a"), new("b", "Beta", SettingsOwnerKind.Mod, [], ModId: "b")];
        var into = new List<SettingsOwner>();
        string Order(SettingsOwner[] rows) => string.Concat(sort.Sort(rows, o => o.Name, o => o.ModId, into).Select(o => o.ModId));

        Assert.Equal("ba", Order(Owners()));
        var again = Owners();
        var sorted = sort.Sort(again, o => o.Name, o => o.ModId, into);
        Assert.Same(into, sorted);
        Assert.Same(again[1], sorted[0]);  // this frame's instances, in the last order
        Assert.Same(again[0], sorted[1]);

        sort.Update([new CatalogMod { Engine = "kiln", Id = "a", Name = "Alpha" }, new CatalogMod { Engine = "kiln", Id = "b", Name = "Beta" }], _ => "");
        Assert.Equal("ab", Order(Owners()));  // the load order changed
        Assert.True(sort.Choose(ModsSort.NameZa));
        Assert.False(sort.Choose(ModsSort.NameZa));
        Assert.Equal("ba", Order(Owners()));
        Assert.Equal("ab", Order(Owners(a: "Zeta")));  // a name changed
        Assert.Equal(2, sort.Sort(Owners(), o => o.Name, o => o.ModId).Count);  // without a list of the caller's: a new array
        Assert.False(sort.Choose((ModsSort)99));
        Assert.Equal(ModsSort.NameZa, sort.Mode);
    }
}
