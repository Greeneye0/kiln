// SPDX-License-Identifier: MIT
// A mod's own page in its details (kiln#298, PR #313) beyond DetailTests.AManifestsUrlIsTheModsPageInItsDetail: which
// manifest keys name it and in which order (the launcher's readHomepage), the Nexus Mods listing an "updates" names, which
// links are offered at all, which are called Nexus Mods, folders and .kiln packages, and a link kept when a later read fails.
using System.IO.Compression;
using System.Text;
using Kiln.FakeUi;
using Kiln.PageModsTests;
using Xunit;

#pragma warning disable KILNX033 // the redesign's own experimental surface

namespace Kiln.PageModsHomepageTests;

[Collection(UiSerial.Name)]
public sealed class PageModsHomepageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("kiln-homepage-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private static string UrlOf(string json) => ModAboutCache.Parse(Encoding.UTF8.GetBytes(json)).Url;

    /// <summary>The launcher's rule (launcher/src/pages/mods/details.ts, readHomepage): "url", "homepage", "website",
    /// "website_url", the first that is a link. Other engines' manifests use the later names.</summary>
    [Fact]
    public void The_page_is_the_first_link_of_the_launchers_four_keys()
    {
        Assert.Equal("https://a.example/1", UrlOf("""{"website_url": "https://d.example/4", "website": "https://c.example/3", "homepage": "https://b.example/2", "url": "https://a.example/1"}"""));
        Assert.Equal("https://b.example/2", UrlOf("""{"website": "https://c.example/3", "homepage": "https://b.example/2"}"""));
        Assert.Equal("https://c.example/3", UrlOf("""{"website_url": "https://d.example/4", "website": "https://c.example/3"}"""));
        Assert.Equal("https://d.example/4", UrlOf("""{"website_url": "https://d.example/4"}"""));
        // one that is no link does not hide the next one
        Assert.Equal("https://c.example/3", UrlOf("""{"url": "http://a.example/1", "homepage": 7, "website": "https://c.example/3"}"""));
        Assert.Equal("https://b.example/2", UrlOf("""{"url": null, "homepage": " HTTPS://b.example/2 "}"""));
        Assert.Equal("", UrlOf("""{"URL": "https://a.example/1", "site": "https://b.example/2"}"""));
    }

    /// <summary>Without a page of its own a mod whose "updates" name a Nexus Mods page has that one: the launcher's rule for
    /// its link (an Enshrouded page or no game named, a positive number), whatever else is missing for an update check.</summary>
    [Theory]
    [InlineData("""{"provider": "nexus", "gameId": 5811, "modId": 220, "fileChainId": "90310"}""", "220")]
    [InlineData("""{"provider": "nexus", "modId": 220}""", "220")]
    [InlineData("""{"provider": "Nexus", "gameId": "5811", "modId": " 999999999 "}""", "999999999")]
    [InlineData("""{"provider": "nexus", "gameId": null, "modId": 1}""", "1")]
    [InlineData("""{"provider": "nexus", "gameId": 1704, "modId": 220}""", null)]  // another game's page
    [InlineData("""{"provider": "nexus", "gameId": "skyrim", "modId": 220}""", null)]
    [InlineData("""{"provider": "nexus", "gameId": true, "modId": 220}""", null)]
    [InlineData("""{"provider": "nexus", "gameId": 5811}""", null)]
    [InlineData("""{"provider": "nexus", "modId": 0}""", null)]
    [InlineData("""{"provider": "nexus", "modId": -4}""", null)]
    [InlineData("""{"provider": "nexus", "modId": 2.5}""", null)]
    [InlineData("""{"provider": "nexus", "modId": 1000000000}""", null)]
    [InlineData("""{"provider": "nexus", "modId": "0220"}""", null)]
    [InlineData("""{"provider": "nexus", "modId": "220/../1"}""", null)]
    [InlineData("""{"provider": "github", "repository": "me/my-mod"}""", null)]  // where releases are, not the mod's page
    [InlineData("""{"modId": 220}""", null)]
    [InlineData("\"nexus\"", null)]
    public void Without_a_page_the_updates_nexus_listing_is_it(string updates, string? mod)
    {
        var expected = mod is null ? "" : "https://www.nexusmods.com/enshrouded/mods/" + mod;
        Assert.Equal(expected, UrlOf("{\"author\": \"A\", \"updates\": " + updates + "}"));
        // the page a manifest names comes first; a broken one falls back
        Assert.Equal("https://example.org/mod", UrlOf("{\"url\": \"https://example.org/mod\", \"updates\": " + updates + "}"));
        Assert.Equal(expected, UrlOf("{\"url\": \"ftp://example.org/mod\", \"updates\": " + updates + "}"));
    }

    /// <summary>The line is never dead and never differs from the launcher's Homepage: a link the launcher refuses
    /// (isSafeHttpsUrl) or Client.OpenUrl would refuse is not offered, the author and the description stay.</summary>
    [Theory]
    [InlineData("https://localhost/mod")]
    [InlineData("https://127.0.0.1/mod")]
    [InlineData("https://[::1]/mod")]
    [InlineData("https://0x7f.1/mod")]
    [InlineData("https://example/mod")]
    [InlineData("https://nas.local/mod")]
    [InlineData("https://router.lan/")]
    [InlineData("https://pc.home/")]
    [InlineData("https://db.internal/")]
    [InlineData("https://a.localhost/")]
    [InlineData("https://a.localdomain/")]
    [InlineData("https://example.org:8443/mod")]
    [InlineData("https://.example.org/mod")]
    [InlineData("https://example.org./mod")]
    [InlineData("https://@example.org/mod")]
    [InlineData("https://exämple.org/mod")]
    [InlineData("https://example.org/модуль")]
    [InlineData("https:///mod")]
    [InlineData("https:example.org")]
    public void A_link_the_launcher_or_the_opener_refuses_is_not_offered(string url)
    {
        var about = ModAboutCache.Parse(Encoding.UTF8.GetBytes("{\"author\": \"A\", \"description\": \"D\", \"url\": \"" + url + "\"}"));
        Assert.Equal(new ModAbout("A", "D"), about);
    }

    [Theory]
    [InlineData("https://example.org:443/mod")]
    [InlineData("https://xn--exmple-cua.org/mod")]
    [InlineData("https://example.org/a%20b?c=d&e=%22#f")]
    [InlineData("https://github.com/someone/a-mod/tree/main/a(b)")]
    public void Every_link_offered_is_one_the_opener_takes(string url)
    {
        Assert.Equal(url, UrlOf("{\"url\": \"" + url + "\"}"));
        Assert.NotNull(UrlRules.Canonical(url));
    }

    /// <summary>"View on Nexus Mods" is for a mod's page there; any other page is named by the site it is on, as the
    /// link's dialog names it, also one of Nexus Mods' other sites.</summary>
    [Fact]
    public void Only_a_mods_page_on_nexus_mods_is_called_that()
    {
        foreach (var listing in new[] { "https://www.nexusmods.com/enshrouded/mods/220", "https://nexusmods.com/enshrouded/mods/220/", "https://www.nexusmods.com/enshrouded/mods/220?tab=files",
            "https://www.nexusmods.com/games/enshrouded/mods/220#x", "https://WWW.NexusMods.com/Enshrouded/Mods/220" })
            Assert.Equal("View on Nexus Mods", ModHomepage.Words(listing));
        foreach (var (url, host) in new[]
        {
            ("https://www.nexusmods.com/", "www.nexusmods.com"), ("https://www.nexusmods.com/enshrouded", "www.nexusmods.com"),
            ("https://www.nexusmods.com/profile/someone/mods", "www.nexusmods.com"), ("https://www.nexusmods.com/enshrouded/mods/0", "www.nexusmods.com"),
            ("https://forums.nexusmods.com/topic/1", "forums.nexusmods.com"), ("https://evil.nexusmods.com/enshrouded/mods/220", "evil.nexusmods.com"),
            ("https://nexusmods.com.example.org/enshrouded/mods/220", "nexusmods.com.example.org"), ("https://GitHub.com/someone/a-mod", "github.com"),
        })
            Assert.Equal("Open " + host, ModHomepage.Words(url));
    }

    private static void Package(string file, string manifest)
    {
        File.Delete(file);
        using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
        using var w = new StreamWriter(zip.CreateEntry("kiln.mod.json").Open());
        w.Write(manifest);
    }

    /// <summary>A folder's manifest and a .kiln package's are read alike, and a link alone is a detail worth keeping: when a
    /// later read fails the page stays, and the warning says the last readable details are shown (#308, #310).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_link_alone_is_read_from_folders_and_packages_and_kept_when_a_read_fails(bool packed)
    {
        var place = Path.Combine(_root, packed ? "pins.kiln" : "pins");
        if (!packed) Directory.CreateDirectory(place);
        void Write(string manifest)
        {
            if (packed) Package(place, manifest);
            else File.WriteAllText(Path.Combine(place, "kiln.mod.json"), manifest);
        }
        var mod = Fixture.Mod("kiln", "pins", "Pins", folder: place);
        var cache = new ModAboutCache();
        Write("""{"id": "pins", "updates": {"provider": "nexus", "gameId": 5811, "modId": 220}}""");
        Assert.Equal(["pins"], (await cache.RefreshForCommand([mod], "pins")).Changed);
        Assert.Equal("https://www.nexusmods.com/enshrouded/mods/220", cache.Get(mod)!.Url);

        Write("{ broken");
        await cache.RefreshForCommand([mod], "pins");
        Assert.Equal("https://www.nexusmods.com/enshrouded/mods/220", cache.Get(mod)!.Url);
        Assert.Equal((ModAboutFailureKind.InvalidJson, true), (cache.Failure(mod)!.Kind, cache.Failure(mod)!.HasPrevious));

        Write("""{"id": "pins", "homepage": "https://example.org/pins"}""");
        Assert.Equal(["pins"], (await cache.RefreshForCommand([mod], "pins")).Changed);
        Assert.Equal("https://example.org/pins", cache.Get(mod)!.Url);
        Assert.Null(cache.Failure(mod));
        Write("""{"id": "pins"}""");
        await cache.RefreshForCommand([mod], "pins");
        Assert.Equal("", cache.Get(mod)!.Url);
    }

    /// <summary>The whole way with a fake browser: choosing the line asks with the real host, Copy and Cancel open nothing,
    /// Open opens the manifest's page once.</summary>
    [Theory]
    [InlineData("Cancel", 0, 0)]
    [InlineData("Copy", 0, 1)]
    [InlineData("Open", 1, 0)]
    public async Task Choosing_the_line_asks_first_and_only_open_opens_the_browser(string answer, int opens, int copies)
    {
        const string url = "https://example.org/pins?tab=files";
        var (prompt, client, focus, launch, copy) = (UrlOpener.Prompt, UrlOpener.IsGameClient, UrlOpener.HasFocus, UrlOpener.Launch, UrlOpener.Copy);
        List<string> opened = [], copied = [], hosts = [];
        var asked = new TaskCompletionSource<UrlPromptAnswer>();
        try
        {
            UrlOpener.Prompt = (_, host) => { hosts.Add(host); return asked.Task; };
            UrlOpener.IsGameClient = () => true;
            UrlOpener.HasFocus = () => true;
            UrlOpener.Launch = u => { opened.Add(u); return true; };
            UrlOpener.Copy = u => { copied.Add(u); return true; };
            Task<UrlOpenResult>? open = null;
            var page = new PageMods { OpenUrl = u => { open = Client.OpenUrl(u); return true; } };
            var mod = Fixture.Mod("kiln", "pins", "Pins");
            var lib = new ModsLibrary();
            lib.Update(Fixture.Snap(mod), new FakeFacts());
            var detail = ModDetail.For(lib.Rows[0], new ModAbout("", "", url), new ModDetailFacts("client", Fixture.Snap(mod), [], false, null, false));
            Assert.True(page.OpenHomepage(detail));
            Assert.Equal(["example.org"], hosts);
            Assert.Empty(opened);
            asked.SetResult(Enum.Parse<UrlPromptAnswer>(answer));
            await open!;
            Assert.Equal((opens, copies), (opened.Count, copied.Count));
            Assert.All(opened.Concat(copied), u => Assert.Equal(url, u));
        }
        finally
        {
            (UrlOpener.Prompt, UrlOpener.IsGameClient, UrlOpener.HasFocus, UrlOpener.Launch, UrlOpener.Copy) = (prompt, client, focus, launch, copy);
        }
    }
}
