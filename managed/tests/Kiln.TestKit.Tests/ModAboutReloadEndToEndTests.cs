// SPDX-License-Identifier: MIT
// End-to-end regression for kiln#308 with a real loaded mod in KilnHarness:
// verifies changed authors/descriptions appear on reload (same folder, same size, coarse timestamp),
// transient invalid manifests preserve last good details and show a failure, removed mods drop their entries,
// and the mod runs only once per load/reload (metadata refreshes never re-run the mod).
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using TkLifeBase;
using Xunit;

#pragma warning disable KILNX033 // Kiln.Ui internal experimental types used in ModsRow/ModDetail

namespace Kiln.TestKit.Tests;

[Collection("ModAboutReloadEndToEnd")]
public sealed class ModAboutReloadEndToEndTests
{
    private static CatalogSnapshot ReadCatalog(string kilnRoot) => ModCatalog.Read(new CatalogSources
    {
        KilnRoot = kilnRoot,
        Side = "client",
        KilnMods = () => Mods.All.Select(m => new KilnModInput(
            m.Id, m.Name, m.Version, m.Directory, m.Side, m.State, m.Error, m.Dependencies, m.LoadIndex)
        {
            Changelog = m.Info?.Changelog ?? [],
        }).ToArray(),
    });

    private static ModDetail DetailOf(CatalogSnapshot snap, CatalogMod mod)
    {
        var about = PageMods.About.Get(mod);
        var row = new ModsRow(mod, ModManagerLogic.KeyOf(mod), ModPackageState.On, ModsRules.DisplayName(mod),
            ModsRules.Subtitle(mod, about), "On", UiTone.Ok, null, ModsRules.VersionText(mod));
        return ModDetail.For(row, about, new ModDetailFacts("client", snap, [], false, null, false, false, PageMods.About.Failure(mod)));
    }

    [Fact]
    public async Task Explicit_metadata_reads_leave_the_running_mod_alone()
    {
        using var kiln = new KilnHarness();
        var handle = kiln.Load<TkLifeBaseMod>(new ModManifest("tk-base") { Name = "Life Base", Version = "1.0.0" });
        kiln.Step();
        Assert.True(handle.IsLoaded);
        var running = Assert.Single(Mods.All, m => m.Id == "tk-base");
        var path = Path.Combine(running.Directory, "kiln.mod.json");
        var manifest = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
        var stamp = DateTime.UtcNow.AddHours(-1);
        var previous = ModCatalog.Sources;
        PageMods.About.ResetForTests();
        try
        {
            ModCatalog.Sources = ModCatalog.DefaultSources;
            // The control reply type is private to Kiln.Api's friends. Bind the real command
            // as a Task so the harness can check the mod's lifecycle without exposing that type.
            var refresh = typeof(PageMods).GetMethod("RefreshMetadata", BindingFlags.Static | BindingFlags.NonPublic)!
                .CreateDelegate<Func<string?, Task>>();
            async Task Refresh(string? target, string text)
            {
                manifest["description"] = text;
                File.WriteAllText(path, manifest.ToJsonString());
                File.SetLastWriteTimeUtc(path, stamp);
                await refresh(target);
                var snapshot = ModCatalog.WaitForSnapshot();
                var row = Assert.Single(snapshot.Mods, m => m.Id == "tk-base");
                Assert.Equal(text, DetailOf(snapshot, row).Description);
                Assert.Equal(running.LoadIndex, row.LoadIndex);
                Assert.Equal(ModRunState.Loaded, row.State);
                Assert.True(handle.IsLoaded);
                Assert.Single(kiln.Lines("tk-base", "life: OnLoad"));
                Assert.Empty(kiln.Lines("tk-base", "life: OnUnload"));
            }
            await Refresh("tk-base", "First");
            await Refresh(null, "Other");
        }
        finally
        {
            PageMods.About.ResetForTests();
            ModCatalog.Sources = previous;
        }
    }

    [Fact]
    public void Reload_updates_installed_mods_metadata_preserves_last_good_on_bad_file_and_runs_mod_once()
    {
        PageMods.About.ResetForTests();
        PageMods.StartReloadWatch();
        try
        {
            using var kiln = new KilnHarness();
            var manifest = new ModManifest("tk-base")
            {
                Name = "Life Base",
                Version = "1.0.0",
            };
            var handle = kiln.Load<TkLifeBaseMod>(manifest);
            var modDir = Mods.Get("tk-base")?.Directory ?? Path.Combine(kiln.KilnDirectory, "mods", "tk-base");
            var manifestPath = Path.Combine(modDir, "kiln.mod.json");

            // Patch initial authors + description into the staged kiln.mod.json before first step/load.
            var coarse = new DateTime(2026, 12, 15, 18, 0, 0, DateTimeKind.Utc);
            var doc = (JsonObject)JsonNode.Parse(File.ReadAllText(manifestPath))!;
            doc["authors"] = new JsonArray("Alpha Author");
            doc["description"] = "Initial mod description.";
            var v1Text = doc.ToJsonString();
            File.WriteAllText(manifestPath, v1Text, new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(manifestPath, coarse);

            kiln.Step();
            Assert.True(handle.IsLoaded);
            Assert.Equal(1, kiln.Lines("tk-base", "life: OnLoad").Count);

            var snap1 = ReadCatalog(kiln.KilnDirectory);
            var row1 = Assert.Single(snap1.Mods, m => m.Engine == "kiln" && m.Id == "tk-base");
            PageMods.About.Want(snap1.Mods);
            PageMods.About.WaitForReads();
            Assert.Equal(new ModAbout("Alpha Author", "Initial mod description."), PageMods.About.Get(row1));
            Assert.Null(PageMods.About.Failure(row1));

            // Repeated metadata reads never re-run the mod.
            PageMods.About.Want(snap1.Mods);
            PageMods.About.WaitForReads();
            Assert.Equal(1, kiln.Lines("tk-base", "life: OnLoad").Count);

            // Overwrite kiln.mod.json in the SAME folder with the EXACT SAME byte size and SAME coarse timestamp.
            doc["authors"] = new JsonArray("Bravo Author");
            doc["description"] = "Updated mod description.";
            var v2Text = doc.ToJsonString();
            Assert.Equal(v1Text.Length, v2Text.Length);
            File.WriteAllText(manifestPath, v2Text, new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(manifestPath, coarse);

            // Real reload: fires ModReloadedEvent -> PageMods.OnModReloaded invalidates PageMods.About & ModCatalog.
            var stampBeforeReload = PageMods.About.Stamp;
            kiln.Reload(handle);
            kiln.Step();
            Assert.True(handle.IsLoaded);

            // Verify the mod ran exactly once for the initial load and once for this reload (2 total, 1 unload, 1 loaded instance).
            Assert.Equal(2, kiln.Lines("tk-base", "life: OnLoad").Count);
            Assert.Equal(1, kiln.Lines("tk-base", "life: OnUnload").Count);
            Assert.Single(Mods.All, m => m.Id == "tk-base" && m.IsLoaded);

            PageMods.About.WaitForReads();
            var snap2 = ReadCatalog(kiln.KilnDirectory);
            var row2 = Assert.Single(snap2.Mods, m => m.Engine == "kiln" && m.Id == "tk-base");
            PageMods.About.Want(snap2.Mods);
            PageMods.About.WaitForReads();
            Assert.Equal(new ModAbout("Bravo Author", "Updated mod description."), PageMods.About.Get(row2));
            Assert.Null(PageMods.About.Failure(row2));
            Assert.True(PageMods.About.Stamp > stampBeforeReload);
            var detail2 = DetailOf(snap2, row2);
            Assert.Contains("Bravo Author", detail2.Byline);
            Assert.Equal("Updated mod description.", detail2.Description);
            Assert.Null(detail2.MetadataError);

            // Transient invalid manifest on disk: preserves last good details, shows failure, never re-runs mod.
            File.WriteAllText(manifestPath, "{ broken manifest", new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(manifestPath, coarse);
            PageMods.About.Refresh();  // the open page's look
            PageMods.About.WaitForReads();
            Assert.Equal(new ModAbout("Bravo Author", "Updated mod description."), PageMods.About.Get(row2));
            var badDetail = DetailOf(snap2, row2);
            Assert.Contains("Bravo Author", badDetail.Byline);
            Assert.Equal("Updated mod description.", badDetail.Description);
            Assert.NotNull(badDetail.MetadataError);
            Assert.Contains("kiln.mod.json", badDetail.MetadataError);
            Assert.Equal(2, kiln.Lines("tk-base", "life: OnLoad").Count);

            // Valid manifest restored (same size + coarse timestamp): recovers cleanly, clears failure, still no extra load.
            doc["authors"] = new JsonArray("Carol Author");
            doc["description"] = "Healed  mod description.";
            var v3Text = doc.ToJsonString();
            Assert.Equal(v1Text.Length, v3Text.Length);
            File.WriteAllText(manifestPath, v3Text, new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(manifestPath, coarse);
            PageMods.About.Refresh();  // the open page's look
            PageMods.About.WaitForReads();
            Assert.Equal(new ModAbout("Carol Author", "Healed mod description."), PageMods.About.Get(row2));
            Assert.Null(PageMods.About.Failure(row2));
            Assert.Null(DetailOf(snap2, row2).MetadataError);
            Assert.Equal(2, kiln.Lines("tk-base", "life: OnLoad").Count);

            // Unload and drop from catalog: cache drops the removed mod's entry.
            kiln.Unload(handle);
            PageMods.About.Want([]);
            Assert.Equal(0, PageMods.About.Count);
            Assert.Null(PageMods.About.Get(row2));
        }
        finally
        {
            PageMods.StopReloadWatchForTests();
            PageMods.About.ResetForTests();
            ModCatalog.ClearManifestCacheForTests();
        }
    }
}
