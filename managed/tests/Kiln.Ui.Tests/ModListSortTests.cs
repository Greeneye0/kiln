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
