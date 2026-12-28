// SPDX-License-Identifier: MIT
// 0.2.0-dev.33.30: reading the game's lore notes (LoreNotes): what shows now, the game's own texts and which mod changed them.
// kiln.registry's answer is a script here (ReadOverride), the game's language tables a fake source.
using System.Runtime.InteropServices;
using Kiln;
using Kiln.Registry;
using Xunit;
namespace Kiln.RegistryTests;

[Collection("registry views")]
public sealed class LoreNotesTests : IDisposable
{
    private const string Page = "game:lore_1a2b3c4d", Plaque = "game:lore_loretext_plaque_01";

    private sealed class Tables : IGameTextSource
    {
        public string? Unavailable => null;
        public IReadOnlyList<string> Languages => ["en-us", "de-de"];
        public Dictionary<uint, string>? Read(string language, out string reason)
        {
            reason = "";
            var p = language == "de-de" ? "DE " : "";
            return new Dictionary<uint, string>
            {
                [1] = p + "<b>Old Title</b>", [2] = p + "Old text.", [3] = p + "Stories of the Flame", [4] = p + "A Plaque", [5] = p + "Here lies nobody.",
            };
        }
    }

    // kiln.registry's answer: the journal page has a mod's title in English and another mod's text in German
    private static string Row(string id, bool journal, int title, int text, string extra = "") =>
        $$"""{"id":"{{id}}","journal":{{(journal ? "true" : "false")}},"collectionId":7,"categoryId":1,"pageIndex":0,"collectionTag":{{(journal ? 3 : 0)}},"titleTag":{{title}},"textTag":{{text}}{{extra}}}""";

    private static readonly string Changed = ""","title":{"en":"<i>New Title</i>"},"titleBy":{"en":"mod-a"},"text":{"de":"Neuer Text."},"textBy":{"de":"mod-b"}""";

    public LoreNotesTests()
    {
        GameTextStore.UseSource(new Tables());
        LoreNotes.ReadOverride = id => id switch
        {
            "" => (0, $$"""{"available":true,"reason":"","notes":[{{Row(Page, true, 1, 2, Changed)}},{{Row(Plaque, false, 4, 5)}}]}"""),
            Page => (0, $$"""{"available":true,"reason":"","notes":[{{Row(Page, true, 1, 2, Changed)}}]}"""),
            Plaque => (0, $$"""{"available":true,"reason":"","notes":[{{Row(Plaque, false, 4, 5)}}]}"""),
            _ => (2, ""),
        };
    }

    public void Dispose()
    {
        LoreNotes.ReadOverride = null;
        GameTextStore.ResetForTests();
    }

    [Fact]
    public async Task ANoteReadsWhatShowsTheGamesOwnAndWhoChangedIt()
    {
        await LoreNotes.LoadAsync("de-de");
        var page = LoreNotes.Get(RegistryId.Game("lore_1a2b3c4d"), "de-de");
        Assert.Equal("<i>New Title</i>", page.Title);        // no German title was given: the mod's English one shows
        Assert.Equal("Neuer Text.", page.Text);
        Assert.Equal("DE <b>Old Title</b>", page.OriginalTitle);
        Assert.Equal("DE Old text.", page.OriginalText);
        Assert.Equal("mod-a", page.TitleChangedBy);
        Assert.Equal("mod-b", page.TextChangedBy);
        Assert.True(page.IsChanged);
        Assert.Equal("New Title", page.DisplayName);
        Assert.Equal(DisplayNameSource.Mod, page.DisplayNameSource);
        Assert.Equal("DE Stories of the Flame", page.Collection);
        Assert.Equal(1u, page.CategoryId);
        Assert.True(page.InJournal);
    }

    [Fact]
    public async Task ALanguageNoModGaveShowsTheGamesOwn()
    {
        await LoreNotes.LoadAsync("en-us");
        var page = LoreNotes.Get(new RegistryId(Page), "en-us");
        Assert.Equal("<i>New Title</i>", page.Title);
        Assert.Equal("Old text.", page.Text);  // the mod's text is German alone
        Assert.Null(page.TextChangedBy);
        var plaque = LoreNotes.Get(new RegistryId(Plaque), "en-us");
        Assert.False(plaque.InJournal);
        Assert.False(plaque.IsChanged);
        Assert.Equal("A Plaque", plaque.Title);
        Assert.Equal(DisplayNameSource.Game, plaque.DisplayNameSource);
        Assert.Equal("", plaque.Collection);
    }

    [Fact]
    public async Task NotesAreListedAndFoundByTitleTextOrCollection()
    {
        await LoreNotes.LoadAsync("en-us");
        Assert.Equal([Page, Plaque], LoreNotes.All("en-us").Select(n => n.Id.Value));
        Assert.Equal(Plaque, Assert.Single(LoreNotes.Find("lies NOBODY", "en-us")).Id.Value);
        Assert.Equal(Page, Assert.Single(LoreNotes.Find("Stories of", "en-us")).Id.Value);
        Assert.Equal(Page, Assert.Single(LoreNotes.Find("Old Title", "en-us")).Id.Value);  // found by the game's own title too
        Assert.Equal("New Title", DisplayNames.Entry("lore", Page).Name);                 // the registry entry's DisplayName
    }

    [Fact]
    public void AnUnknownNoteNamesTheOnesLikeIt()
    {
        var error = Assert.Throws<KeyNotFoundException>(() => LoreNotes.Get(RegistryId.Game("lore_1a2b3c4e")));
        Assert.Contains(Page, error.Message);
        Assert.False(LoreNotes.TryGet(RegistryId.Game("lore_nothing"), out _));
        Assert.False(LoreNotes.TryGet(default, out _));
    }

    [Fact]
    public void WhereTheNotesCannotBeReadTheListIsEmptyWithItsReason()
    {
        LoreNotes.ReadOverride = _ => (3, "");
        Assert.Empty(LoreNotes.All());
        Assert.NotNull(LoreNotes.UnavailableReason);
        Assert.Throws<KilnUnavailableException>(() => LoreNotes.Get(new RegistryId(Page)));
    }

    [Fact]
    public void TheNativeTableIsKilnRegistryUpToLoreNotes()
    {
        Assert.Equal(104, Marshal.SizeOf<LoreNotes.Table>());
        Assert.Equal(96, (int)Marshal.OffsetOf<LoreNotes.Table>(nameof(LoreNotes.Table.LoreNotes)));
    }
}
