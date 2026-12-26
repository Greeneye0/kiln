// SPDX-License-Identifier: MIT
using Xunit;
namespace Kiln;

public class EquipmentOverlaySettingsTests
{
    [Fact]
    public void OptInSurvivesRestartAndResetRestoresStock()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{}");
            var stock = PlayerLook.Read(path);
            Assert.False(stock.EquipmentManager);
            Assert.Null(PlayerLook.Save(path, stock with { EquipmentManager = true }));
            Assert.True(PlayerLook.Read(path).EquipmentManager);
            Assert.Null(PlayerLook.Save(path, stock));
            Assert.False(PlayerLook.Read(path).EquipmentManager);
        }
        finally { File.Delete(path); }
    }

    // kiln.json held by another program for a moment, or half saved by a hand edit: the look and the language went back to
    // the defaults in the middle of a game, and the player's next look change wrote those defaults over every ui key the
    // file had. The look in use stays, as Kiln's graphics settings do.
    [Fact]
    public void A_kiln_json_that_cannot_be_read_or_parsed_keeps_the_look_in_use()
    {
        var path = Path.GetTempFileName();
        try
        {
            var mine = LookSettings.Default with { Scale = 1.4f, Sounds = false, Language = "de" };
            File.WriteAllText(path, "{\"ui\": {\"scale\": 1.4, ");
            Assert.Equal(mine, PlayerLook.Read(path, keep: mine));
            File.WriteAllText(path, "{\"ui\": {\"scale\": 1.4}}");
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Equal(mine, PlayerLook.Read(path, keep: mine));
        }
        finally { File.Delete(path); }
    }
}
