// SPDX-License-Identifier: MIT
#pragma warning disable KILNX031
using System.Text.Json.Nodes;
using TestMods;
using Xunit;

namespace Kiln.TestKit.Tests;

// 0.2.0-dev.33.3 F through the public TestKit: a mod's OnRegistry gives one game entry its own texts; the recorded IR opts in
// with "gameTexts" and the exact id, and nothing claims the native back-end.
public sealed class RegistryGameTextKitTests
{
    [Fact]
    public void AModsOwnTextForOneGameItemIsRecordedWithTheOptIn()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkGameTextMod>(new ModManifest("tk-game-text")); kiln.Boot();
        var edit = JsonNode.Parse(kiln.Registry.Author(mod)!)!["edits"]![0]!;
        Assert.Equal("items", edit["registry"]!.GetValue<string>());
        Assert.Equal("game:ammo_t1_spell_ice_bolt_lvl5", edit["select"]!.GetValue<string>());
        Assert.True(edit["gameTexts"]!.GetValue<bool>());
        Assert.Equal("Frostlanze", edit["name"]!["de"]!.GetValue<string>());
        Assert.False(Capabilities.Is("registry.items.game_texts"));
        Assert.False(string.IsNullOrWhiteSpace(TkGameTextMod.FuelStatus()));
    }
}
