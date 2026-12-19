// SPDX-License-Identifier: MIT
using Kiln.PageModsTests;
using Xunit;

namespace Kiln;

public sealed class DuplicateInstallTests
{
    [Fact]
    public void One_loaded_owner_keeps_its_state_and_all_distinct_skipped_folders()
    {
        var active = Fixture.Mod("kiln", "map", "Map", folder: "library/map");
        var other = active with { Folder = "mods/map", State = ModRunState.NotLoaded, Key = "second" };
        var third = other with { Folder = "mods/map2", Key = "third" };
        var lib = new ModsLibrary();
        lib.Update(Fixture.Snap(other, active, third), new FakeFacts());
        Assert.Equal(1, lib.Total);
        var row = Assert.Single(lib.Rows);
        Assert.Same(active, row.Mod);
        Assert.Equal(new[] { other, third }, row.Duplicates);
    }

    [Fact]
    public void No_guessing_by_name_or_when_another_copy_failed_or_is_also_active()
    {
        var a = Fixture.Mod("kiln", "map", "Map", folder: "library/map");
        var b = a with { Folder = "mods/map", State = ModRunState.NotLoaded };
        foreach (var other in new[] { b with { Engine = "greeneye" }, b with { Id = "another" },
            b with { Folder = "Library/MAP/" }, b with { State = ModRunState.Failed }, b with { State = ModRunState.Loaded } })
            Assert.Empty(DuplicateInstalls.Group([a, other]));
    }

    [Fact]
    public void Archive_rechecks_identity_and_location_and_preserves_every_file()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var dir = root.CreateSubdirectory("mods/map");
            var manifest = Path.Combine(dir.FullName, "kiln.mod.json");
            File.WriteAllText(manifest, """{"id":"map","version":"1.0.0"}""");
            File.WriteAllText(Path.Combine(dir.FullName, "settings.txt"), "kept");
            var copy = Fixture.Mod("kiln", "map", "Map", ModRunState.NotLoaded, folder: dir.FullName) with { SkippedDropIn = true };
            Assert.Null(DuplicateInstalls.Archive(root.FullName, copy, () => false));
            Assert.Null(DuplicateInstalls.Archive(root.FullName, copy with { Id = "other" }, () => true));
            Assert.Null(DuplicateInstalls.Archive(root.FullName, copy with { State = ModRunState.Loaded }, () => true));
            Assert.Null(DuplicateInstalls.Archive(root.FullName, copy with { SkippedDropIn = false }, () => true));
            Assert.Null(DuplicateInstalls.Archive(root.FullName, copy with { Version = "2" }, () => true));
            Assert.Null(DuplicateInstalls.Archive(dir.FullName, copy, () => true));
            var path = DuplicateInstalls.Archive(root.FullName, copy, () => true);
            Assert.NotNull(path);
            Assert.False(File.Exists(manifest));
            Assert.Equal("kept", File.ReadAllText(Path.Combine(path, "settings.txt")));
        }
        finally { root.Delete(true); }
    }
}
