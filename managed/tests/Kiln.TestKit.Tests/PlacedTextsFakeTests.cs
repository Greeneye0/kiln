// SPDX-License-Identifier: MIT
// KilnHarness.PlacedTexts (since 1.0): a mod's signs under Kiln's own rules, with no game.
using System.Numerics;
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class PlacedTextsFakeTests
{
    public sealed class SignMod : Mod
    {
        [Subscribe]
        public void OnWriting(PlacedTextChangingEvent e)
        {
            if (!e.Text.Contains("http", StringComparison.Ordinal)) return;
            e.Reason = "No links.";
            e.Cancel();
        }

        [Subscribe]
        public void OnWritten(PlacedTextChangedEvent e) => Log.Info($"written by {e.Player}: \"{e.Old}\" to \"{e.Text}\"");
    }

    private static TextPlace Board(string name = "text") => new() { Name = name, At = new Vector3(0, 0.3f, 0.04f), Width = 0.8f, Height = 0.35f, MaxLetters = 20, Lines = 2 };

    [Fact]
    public void A_player_types_on_a_sign_and_the_mod_hears_of_it()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<SignMod>(new ModManifest("signs"));
        var ada = kiln.Players.Join("Ada", 76561198000000401, position: new WorldPosition(10, 0, 10));
        kiln.Step(2);
        Assert.True(mod.IsLoaded, mod.Error);
        var sign = kiln.PlacedTexts.Place(mod, new WorldPosition(11, 1, 10), Board());
        Assert.Null(kiln.As(mod, () => PlacedTexts.Get(sign)));
        Assert.True(kiln.As(mod, () => PlacedTexts.Ask(ada.Entity, sign, options: new TextWriteOptions { Title = "Your shop" })).Ok);
        var window = Assert.Single(kiln.PlacedTexts.Windows);
        Assert.Equal(("Your shop", "", 20, 2), (window.Title, window.Text, window.MaxLetters, window.Lines));

        Assert.NotNull(kiln.PlacedTexts.Type(ada, "http://x"));  // refused: the window stays
        Assert.Null(kiln.PlacedTexts.Type(ada, "Smithy"));
        kiln.Step(2);
        Assert.Equal("Smithy", kiln.As(mod, () => PlacedTexts.Get(sign)));
        Assert.Single(kiln.FindLogs($"written by {ada.Entity}: \"\" to \"Smithy\"", "signs"));
        Assert.Throws<InvalidOperationException>(() => kiln.PlacedTexts.Type(ada, "again"));  // it closed
    }

    [Fact]
    public void Tags_are_kept_read_without_them_and_do_not_count_as_letters()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<SignMod>(new ModManifest("signs"));
        var ada = kiln.Players.Join("Ada", 76561198000000401, position: new WorldPosition(10, 0, 10));
        kiln.Step(2);
        var sign = kiln.PlacedTexts.Place(mod, new WorldPosition(11, 1, 10), Board(), new TextPlace { Name = "raw", At = default, Width = 1, Height = 1, MaxLetters = 20, Formatting = false });
        Assert.True(kiln.As(mod, () => PlacedTexts.Ask(ada.Entity, sign)).Ok);
        Assert.True(Assert.Single(kiln.PlacedTexts.Windows).Formatting);
        const string menu = "[center][b]Exactly twenty here![/b]";
        Assert.Null(kiln.PlacedTexts.Type(ada, menu));
        Assert.Equal((menu, "Exactly twenty here!"), kiln.As(mod, () => (PlacedTexts.Get(sign), PlacedTexts.GetPlain(sign))));
        Assert.True(kiln.As(mod, () => PlacedTexts.Set(sign, "[b]a[/b]", "raw")).Ok);
        Assert.Equal("[b]a[/b]", kiln.As(mod, () => PlacedTexts.GetPlain(sign, "raw")));
        Assert.Equal(["Exactly twenty here!", "[b]a[/b]"], kiln.As(mod, () => PlacedTexts.All().Select(t => t.Plain).Order(StringComparer.Ordinal)));
    }

    [Fact]
    public void Who_may_not_write_and_who_has_no_window_reads_why()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<SignMod>(new ModManifest("signs"));
        var ada = kiln.Players.Join("Ada", 76561198000000401, position: new WorldPosition(10, 0, 10));
        kiln.Step(2);
        var sign = kiln.PlacedTexts.Place(mod, new WorldPosition(11, 1, 10), Board());
        kiln.PlacedTexts.MayBuild = false;
        Assert.Equal(PlacedTextOutcome.NotAllowed, kiln.As(mod, () => PlacedTexts.Ask(ada.Entity, sign)).Outcome);
        kiln.PlacedTexts.MayBuild = true;
        kiln.PlacedTexts.HasKiln = false;
        Assert.Equal(PlacedTextOutcome.NoWindow, kiln.As(mod, () => PlacedTexts.Ask(ada.Entity, sign)).Outcome);
        Assert.Equal(2, kiln.PlacedTexts.Told.Count);
        Assert.Empty(kiln.PlacedTexts.Windows);
        Assert.True(kiln.As(mod, () => PlacedTexts.Set(sign, "from the mod")).Ok);  // a mod's own text needs neither
    }

    [Fact]
    public void One_harness_leaves_nothing_for_the_next_and_a_wrong_place_is_refused()
    {
        for (var i = 0; i < 2; i++)
        {
            using var kiln = new KilnHarness();
            var mod = kiln.Load<SignMod>(new ModManifest("signs"));
            kiln.Step(2);
            Assert.Empty(kiln.As(mod, () => PlacedTexts.All()));
            var sign = kiln.PlacedTexts.Place(mod, default, Board("front"), Board("back"));
            Assert.Equal(["front", "back"], kiln.As(mod, () => PlacedTexts.PlacesOf(sign)).Select(p => p.Name));
            Assert.True(kiln.As(mod, () => PlacedTexts.Set(sign, "Inn", "back")).Ok);
            Assert.Equal("Inn", Assert.Single(kiln.As(mod, () => PlacedTexts.All())).Text);
            Assert.Throws<ArgumentException>(() => kiln.PlacedTexts.Place(mod, default, Board() with { Width = 0 }));
            Assert.Throws<ArgumentException>(() => kiln.PlacedTexts.Place(mod, default, Board(), Board()));
        }
    }
}
