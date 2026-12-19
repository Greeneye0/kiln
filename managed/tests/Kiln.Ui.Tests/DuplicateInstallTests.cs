// SPDX-License-Identifier: MIT
// Duplicate installations on the in-game Mods page (kiln#352; DuplicateInstalls.cs): the grouping, and "Move to backup":
// every refusal (not a host-skipped Kiln drop-in, "..", not a direct child of kiln/mods, links, Kiln's own folders, another
// manifest, the loaded or only copy, a host that changed its mind) leaves the folder where it is; a move keeps every file.
using Kiln.PageModsTests;
using Xunit;

namespace Kiln;

public sealed class DuplicateInstallTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("kiln-dup-");

    public void Dispose()
    {
        try { _root.Delete(true); }
        catch (IOException) { }
    }

    [Fact]
    public void One_loaded_owner_keeps_its_state_and_all_distinct_skipped_folders()
    {
        var active = Fixture.Mod("kiln", "map", "Map", folder: "library/map");
        // as the catalog shows Kiln.Host's reason: a sentence
        var other = active with { Folder = "mods/map", State = ModRunState.NotLoaded, Key = "second", Reason = ProfileWinsMap };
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
        var b = a with { Folder = "mods/map", State = ModRunState.NotLoaded, Reason = ProfileWinsMap };
        Assert.NotEmpty(DuplicateInstalls.Group([a, b]));
        foreach (var other in new[] { b with { Engine = "greeneye" }, b with { Id = "another" },
            b with { Folder = "Library/MAP/" }, b with { State = ModRunState.Failed }, b with { State = ModRunState.Loaded },
            b with { Missing = true }, b with { Warn = true }, b with { State = ModRunState.Waiting } })
            Assert.Empty(DuplicateInstalls.Group([a, other]));
    }

    private const string ProfileWinsMap = "The profile lists map too (the profile wins over kiln/mods)";

    [Fact]
    public void A_kiln_copy_skipped_for_another_reason_keeps_its_own_row_and_reason()
    {
        // a .kiln package a folder wins over (Kiln.Host PackageConflict), an unloaded mod, a Kiln copy without a reason
        var a = Fixture.Mod("kiln", "packed", "Packed", folder: "/mods/dev");
        var package = a with { Folder = "/mods/packed.kiln", State = ModRunState.NotLoaded,
            Reason = "A folder also provides mod 'packed' (the folder wins over the .kiln package)" };
        foreach (var other in new[] { package, package with { Reason = "Unloaded" }, package with { Reason = null },
            package with { Reason = "The profile lists other too (the profile wins over kiln/mods)" } })
            Assert.Empty(DuplicateInstalls.Group([a, other]));
        var lib = new ModsLibrary();
        lib.Update(Fixture.Snap(a, package), new FakeFacts());
        Assert.Equal(2, lib.Total);
        Assert.Equal(2, lib.Rows.Count);
        Assert.All(lib.Rows, r => Assert.Empty(r.Duplicates));
        // another engine's skipped copy still folds as before
        var ge = Fixture.Mod("greeneye", "hd-map", "HD Map", folder: "library/hd-map");
        Assert.NotEmpty(DuplicateInstalls.Group([ge, ge with { Folder = "greeneye/hd-map", State = ModRunState.NotLoaded }]));
    }

    // kiln/mods/map with a manifest and a settings file, a loaded Library copy beside it, and the host's skipped copy.
    private (string Kiln, DirectoryInfo Dir, string Loaded, CatalogMod Copy) Setup(string folder = "map")
    {
        var kiln = _root.CreateSubdirectory("kiln").FullName;
        var dir = _root.CreateSubdirectory(Path.Combine("kiln", "mods", folder));
        File.WriteAllText(Path.Combine(dir.FullName, "kiln.mod.json"), """{"id":"map","version":"1.0.0"}""");
        File.WriteAllText(Path.Combine(dir.FullName, "settings.txt"), "kept");
        var loaded = _root.CreateSubdirectory(Path.Combine("library", "map")).FullName;
        var copy = Fixture.Mod("kiln", "map", "Map", ModRunState.NotLoaded, folder: dir.FullName) with { SkippedDropIn = true };
        return (kiln, dir, loaded, copy);
    }

    private static void Untouched(DirectoryInfo dir)
    {
        Assert.Equal("kept", File.ReadAllText(Path.Combine(dir.FullName, "settings.txt")));
        Assert.True(File.Exists(Path.Combine(dir.FullName, "kiln.mod.json")));
    }

    [Fact]
    public void Archive_moves_the_whole_folder_into_kiln_backups_under_a_name_that_says_which()
    {
        var (kiln, dir, loaded, copy) = Setup();
        var path = DuplicateInstalls.Archive(kiln, copy, loaded, () => true);
        Assert.NotNull(path);
        Assert.False(Directory.Exists(dir.FullName));
        Assert.Equal(Path.Combine(kiln, "backups"), Path.GetDirectoryName(path));
        Assert.StartsWith("duplicate-map-", Path.GetFileName(path));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(path, "settings.txt")));
        Assert.True(File.Exists(Path.Combine(path, "kiln.mod.json")));
        Assert.True(Directory.Exists(loaded));  // the loaded copy is never touched
    }

    [Fact]
    public void Archive_refuses_what_is_not_a_host_skipped_kiln_drop_in()
    {
        var (kiln, dir, loaded, copy) = Setup();
        Assert.Null(DuplicateInstalls.Archive(kiln, copy with { Id = "other" }, loaded, () => true));
        Assert.Null(DuplicateInstalls.Archive(kiln, copy with { Version = "2" }, loaded, () => true));
        Assert.Null(DuplicateInstalls.Archive(kiln, copy with { State = ModRunState.Loaded }, loaded, () => true));
        Assert.Null(DuplicateInstalls.Archive(kiln, copy with { SkippedDropIn = false }, loaded, () => true));
        Assert.Null(DuplicateInstalls.Archive(kiln, copy with { Engine = "greeneye" }, loaded, () => true));
        Assert.Null(DuplicateInstalls.Archive(kiln, copy with { Folder = "kiln/mods/map" }, loaded, () => true));  // not absolute
        Assert.Null(DuplicateInstalls.Archive(kiln, copy, loaded, () => false));  // the host no longer says so
        Untouched(dir);
    }

    [Fact]
    public void Archive_refuses_the_loaded_copy_and_never_leaves_none()
    {
        var (kiln, dir, loaded, copy) = Setup();
        Assert.Null(DuplicateInstalls.Archive(kiln, copy, null, () => true));  // no loaded copy known
        Assert.Null(DuplicateInstalls.Archive(kiln, copy, dir.FullName, () => true));  // it is the loaded one
        Assert.Null(DuplicateInstalls.Archive(kiln, copy, dir.FullName.ToUpperInvariant() + "/", () => true));  // as Windows compares
        Directory.Delete(loaded);
        Assert.Null(DuplicateInstalls.Archive(kiln, copy, loaded, () => true));  // the loaded copy is gone: this is the only one
        Untouched(dir);
    }

    [Fact]
    public void Archive_refuses_paths_outside_kiln_mods_and_dot_dot()
    {
        var (kiln, dir, loaded, copy) = Setup();
        Assert.Null(DuplicateInstalls.Archive(dir.FullName, copy, loaded, () => true));  // another root
        var dotted = Path.Combine(kiln, "mods", "x", "..", "map");
        Assert.Null(DuplicateInstalls.Archive(kiln, copy with { Folder = dotted }, loaded, () => true));
        var nested = _root.CreateSubdirectory(Path.Combine("kiln", "mods", "pack", "map"));
        File.WriteAllText(Path.Combine(nested.FullName, "kiln.mod.json"), """{"id":"map","version":"1.0.0"}""");
        Assert.Null(DuplicateInstalls.Archive(kiln, copy with { Folder = nested.FullName }, loaded, () => true));  // a grandchild
        var outside = _root.CreateSubdirectory(Path.Combine("library", "other"));
        File.WriteAllText(Path.Combine(outside.FullName, "kiln.mod.json"), """{"id":"map","version":"1.0.0"}""");
        Assert.Null(DuplicateInstalls.Archive(kiln, copy with { Folder = outside.FullName }, loaded, () => true));
        Untouched(dir);
        Assert.True(Directory.Exists(nested.FullName) && Directory.Exists(outside.FullName));
    }

    [Fact]
    public void Archive_refuses_links_and_never_follows_one()
    {
        var (kiln, dir, loaded, copy) = Setup();
        var target = _root.CreateSubdirectory("elsewhere");
        File.WriteAllText(Path.Combine(target.FullName, "kiln.mod.json"), """{"id":"map","version":"1.0.0"}""");
        var link = Path.Combine(kiln, "mods", "linked");
        Directory.CreateSymbolicLink(link, target.FullName);
        Assert.Null(DuplicateInstalls.Archive(kiln, copy with { Folder = link }, loaded, () => true));
        Assert.True(File.Exists(Path.Combine(target.FullName, "kiln.mod.json")));
        // a manifest that is a link
        File.Delete(Path.Combine(dir.FullName, "kiln.mod.json"));
        File.CreateSymbolicLink(Path.Combine(dir.FullName, "kiln.mod.json"), Path.Combine(target.FullName, "kiln.mod.json"));
        Assert.Null(DuplicateInstalls.Archive(kiln, copy, loaded, () => true));
        Assert.True(Directory.Exists(dir.FullName));
    }

    [Fact]
    public void Archive_refuses_when_kiln_backups_is_a_link()
    {
        var (kiln, dir, loaded, copy) = Setup();
        var away = _root.CreateSubdirectory("away");
        Directory.CreateSymbolicLink(Path.Combine(kiln, "backups"), away.FullName);
        Assert.Null(DuplicateInstalls.Archive(kiln, copy, loaded, () => true));
        Untouched(dir);
        Assert.Empty(away.EnumerateFileSystemInfos());
    }

    [Fact]
    public void Archive_refuses_kilns_own_folders()
    {
        var (kiln, dir, loaded, copy) = Setup();
        // a runtime part's folder, listed in Kiln's install receipt
        File.WriteAllText(Path.Combine(kiln, ".install.json"), """{"files":[{"path":"kiln/mods/MAP/kiln.mod.json"}]}""");
        Assert.True(DuplicateInstalls.RuntimeOwned(kiln, dir.FullName));
        Assert.Null(DuplicateInstalls.Archive(kiln, copy, loaded, () => true));
        File.Delete(Path.Combine(kiln, ".install.json"));
        // a folder Kiln placed or deployed (its marker)
        foreach (var marker in new[] { ".kiln-library.json", ".kiln-source.json", ".kiln-managed" })
        {
            File.WriteAllText(Path.Combine(dir.FullName, marker), "{}");
            Assert.True(DuplicateInstalls.KilnMarked(dir.FullName));
            Assert.Null(DuplicateInstalls.Archive(kiln, copy, loaded, () => true));
            File.Delete(Path.Combine(dir.FullName, marker));
        }
        Untouched(dir);
        Assert.NotNull(DuplicateInstalls.Archive(kiln, copy, loaded, () => true));  // the same folder without them moves
    }

    [Fact]
    public void Archive_asks_the_host_last_and_only_once_every_file_check_passed()
    {
        var (kiln, dir, loaded, copy) = Setup();
        var asked = 0;
        Assert.Null(DuplicateInstalls.Archive(kiln, copy with { Version = "2" }, loaded, () => { asked++; return true; }));
        Assert.Equal(0, asked);
        Assert.NotNull(DuplicateInstalls.Archive(kiln, copy, loaded, () => { asked++; return true; }));
        Assert.Equal(1, asked);
        Assert.False(Directory.Exists(dir.FullName));
    }
}
