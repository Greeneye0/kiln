// SPDX-License-Identifier: MIT
// ModContext.DataDirectory is "created on first use" (since 0.2.0-dev.33.35).
using Xunit;

namespace Kiln.Api.Tests;

public sealed class DataDirectoryTests : KilnTest
{
    private string Folder(string id) => Path.Combine(Root, "data", id);

    [Fact]
    public void The_first_read_makes_the_folder_once_so_a_mod_can_write_there()
    {
        var mod = NewMod("dd-first");
        Assert.False(Directory.Exists(Folder("dd-first")));
        File.WriteAllText(Path.Combine(mod.DataDirectory, "state.json"), "{}");  // no CreateDirectory of its own
        Assert.True(File.Exists(Path.Combine(Folder("dd-first"), "state.json")));
        // once: a later read only returns the path
        Directory.Delete(Folder("dd-first"), recursive: true);
        Assert.Equal(Folder("dd-first"), mod.DataDirectory);
        Assert.False(Directory.Exists(Folder("dd-first")));
    }

    [Fact]
    public void Kilns_own_read_and_a_read_in_OnBoot_make_no_folder()
    {
        var mod = NewMod("dd-quiet");
        Assert.Equal(Folder("dd-quiet"), mod.DataDirectoryPath);
        Assert.False(Directory.Exists(Folder("dd-quiet")));

        var author = NewMod("dd-boot");
        author.MakesDataDirectory = false;  // what Kiln.Host sets for OnBoot's instance
        Assert.Equal(Folder("dd-boot"), author.DataDirectory);
        Assert.False(Directory.Exists(Folder("dd-boot")));
    }

    [Fact]
    public void A_folder_that_cant_be_made_is_one_warning_and_the_path_still_comes_back()
    {
        var mod = NewMod("dd-blocked");
        File.WriteAllText(Path.Combine(Root, "data"), "a file where the data folder belongs");
        Assert.Equal(Folder("dd-blocked"), mod.DataDirectory);
        Assert.Equal(Folder("dd-blocked"), mod.DataDirectory);
        var warning = Assert.Single(Backend.Lines, l => l.Contains("dd-blocked", StringComparison.Ordinal));
        Assert.StartsWith("Warn: ", warning);
        Assert.Contains("can't be made", warning);
    }
}
