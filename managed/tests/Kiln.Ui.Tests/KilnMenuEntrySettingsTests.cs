// SPDX-License-Identifier: MIT
// The player's switch "Show Kiln in the game's menus and notices" in the game, Settings > Kiln (KilnSettingsPage.cs): a toggle in
// "Kiln's menus"; showing Kiln again applies at once, hiding it asks first (ConfirmPanel) and says what goes quiet, what still
// shows, what still opens Kiln's menu and where it comes back, Reset to defaults shows it again without asking. No game.
using Kiln;
using Kiln.FakeUi;
using Xunit;


namespace Kiln.KilnMenuEntryTests;

[Collection(UiSerial.Name)]
public sealed class KilnMenuEntrySettingsTests : KilnMenuEntryFixture
{
    [Fact]
    public void Settings_Kiln_has_the_switch_and_making_Kiln_quiet_asks_first_and_says_what_stays_and_how_to_get_it_back()
    {
        ConfirmPanel.Observe(ConfirmHost.Shell, shellOpen: true);
        var src = SettingsOwners.Source("kiln")!;
        var field = src.Owner().Fields.Single(f => f.Key == "menu.kiln_shown");
        Assert.Equal(("Show Kiln in the game's menus and notices", SettingControl.Toggle), (field.Label, field.Kind));
        Assert.Equal(true, field.Value);
        Assert.Equal(true, field.Default);
        Assert.Equal("kiln.json · ui.kilnMenusAndNotices", field.RawId);
        Assert.Contains("Mods entry", field.Description);                 // what goes quiet, in plain words
        Assert.Contains("footer", field.Description);
        Assert.Contains("What's new", field.Description);
        Assert.Contains("still show", field.Description);                  // what does not
        Assert.Contains("did not start", field.Description);
        Assert.Contains("Insert", field.Description);                      // what still opens Kiln's menu

        Assert.True(src.Set("menu.kiln_shown", false));
        var q = ConfirmPanel.Current!.Question;                  // asked: nothing changed yet
        Assert.True(PlayerLook.Current.KilnMenusAndNotices);
        Assert.Contains("Insert", q.Body);                        // the key that opens Kiln's menu without the entry
        Assert.Contains("launcher", q.Body);                      // and the way back in
        Assert.Contains("Game & Kiln", q.Body);
        Assert.Contains("Settings > Kiln", q.Body);
        Assert.Contains("mods keep working", q.Body);
        Assert.Contains("footer", q.Body);                        // what goes quiet
        Assert.Contains("What's new", q.Body);
        Assert.Contains("Mods entry", q.Body);
        Assert.Contains("still shows", q.Body);                   // what does not, said as plainly
        Assert.Contains("did not start", q.Body);
        Assert.Contains("\"Show Kiln in the game's menus and notices\"", q.Body);  // the switch's own name
        ConfirmPanel.Choose(false);                               // keep it shown
        Assert.True(PlayerLook.Current.KilnMenusAndNotices);
        Assert.True((bool)src.Owner().Fields.Single(f => f.Key == "menu.kiln_shown").Value!);

        Assert.True(src.Set("menu.kiln_shown", false));
        Assert.NotNull(ConfirmPanel.Current);                     // the panel shows it (as its frame does), then the player answers
        ConfirmPanel.Choose(true);                                // hide it
        Assert.False(PlayerLook.Current.KilnMenusAndNotices);
        Assert.Equal(Hidden, Told());
        Assert.False((bool)src.Owner().Fields.Single(f => f.Key == "menu.kiln_shown").Value!);
        Assert.Equal(SettingsMarker.Modified, src.Owner().Marker);

        Assert.True(src.Set("menu.kiln_shown", false));           // already hidden: nothing to ask
        Assert.Null(ConfirmPanel.Current);
        Assert.True(src.Set("menu.kiln_shown", true));            // showing it again asks nothing
        Assert.Null(ConfirmPanel.Current);
        Assert.True(PlayerLook.Current.KilnMenusAndNotices);
        Assert.Equal(0u, Told());
    }

    [Fact]
    public void Without_a_Kiln_surface_to_ask_in_the_entry_stays_shown()
    {
        var src = SettingsOwners.Source("kiln")!;
        Assert.False(ConfirmPanel.SurfaceOpen);
        Assert.False(src.Set("menu.kiln_shown", false));
        Assert.True(PlayerLook.Current.KilnMenusAndNotices);
        Assert.False(src.Set("menu.kiln_shown", "no"));           // not a switch's value
    }

    [Fact]
    public void Reset_to_defaults_shows_the_entry_again_without_asking()
    {
        ConfirmPanel.Observe(ConfirmHost.Shell, shellOpen: true);
        PlayerLook.Use(LookSettings.Default with { KilnMenusAndNotices = false });
        var src = SettingsOwners.Source("kiln")!;
        var fields = src.Owner().Fields;
        Assert.Contains(SettingsEditor.ResetPlan(fields), f => f.Key == "menu.kiln_shown");
        new SettingsEditor().Reset(new SettingsOwners.Target(), "kiln", fields, 0);
        Assert.Null(ConfirmPanel.Current);
        Assert.True(PlayerLook.Current.KilnMenusAndNotices);
        Assert.Equal(0u, Told());
    }
}
