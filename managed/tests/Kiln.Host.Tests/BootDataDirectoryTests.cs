// SPDX-License-Identifier: MIT
// Context.DataDirectory inside a real OnBoot (Kiln.Host's RunBootAuthor): the mod is told its folder's path and nothing is written
// into the game folder; the same mod's run-time context makes the folder on the first read (since 0.2.0-dev.33.35).
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>A boot mod that only asks where its data folder is. It runs in the author's own load context, so what it was told comes
/// back as process-wide data.</summary>
public sealed class DataFolderBootMod : Kiln.Mod
{
    public const string Told = "kiln.tests.boot-data-directory.told";

    public override void OnBoot(BootContext boot) => AppDomain.CurrentDomain.SetData(Told, Context.DataDirectory);
}

[Collection("boot generation")]
public sealed class BootDataDirectoryTests : ModsFixture
{
    private const string Manifest = """
        { "id": "boot-folder", "name": "Boot Folder", "version": "1.0.0", "apiVersion": "0.2", "side": "server", "boot": true,
          "entryAssembly": "Kiln.Host.Tests.dll", "entryType": "Kiln.Host.Tests.DataFolderBootMod" }
        """;

    [Fact]
    public void Reading_it_in_OnBoot_makes_no_folder_and_the_runtime_context_makes_it()
    {
        var folder = Path.Combine(DataDir, "boot-folder");
        AppDomain.CurrentDomain.SetData(DataFolderBootMod.Told, null);
        try
        {
            var dir = WriteManifest("boot-folder", Manifest);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Kiln.Host.Tests.dll"), Path.Combine(dir, "Kiln.Host.Tests.dll"));
            using var mods = NewManager(new FakeHost());
            var boot = new BootContext("boot-folder", 1, BootRoles.DedicatedServer, new UnavailableGameData());
            Assert.True(mods.RunBootAuthor(Kiln.Host.Manifest.Read(dir), dir, 77, boot, out var why), why);
            Assert.Equal(folder, (string?)AppDomain.CurrentDomain.GetData(DataFolderBootMod.Told));  // OnBoot ran and was told the path
            Assert.False(Directory.Exists(folder));

            var runtime = HostAccess.CreateContext(new ModInfo("boot-folder", "Boot Folder", "1.0.0", dir), 78, folder);
            Assert.Equal(folder, runtime.DataDirectory);
            Assert.True(Directory.Exists(folder));
            runtime.Retire();
        }
        finally
        {
            AppDomain.CurrentDomain.SetData(DataFolderBootMod.Told, null);
        }
    }
}
