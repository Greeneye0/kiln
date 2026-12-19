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
}
