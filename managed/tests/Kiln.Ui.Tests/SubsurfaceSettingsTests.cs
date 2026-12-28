// SPDX-License-Identifier: MIT
using Kiln.FakeUi;
using Xunit;

namespace Kiln.KilnMenuEntryTests;

[Collection(UiSerial.Name)]
public sealed class SubsurfaceSettingsTests : KilnMenuEntryFixture
{
    [Fact]
    public void Graphics_saves_only_the_preference_until_the_next_start()
    {
        var listed = SettingsOwners.GraphicsListed;
        try
        {
            SettingsOwners.GraphicsListed = true;
            File.WriteAllText(PlayerLook.KilnJson, "{ // mine\n \"ui\": {\"chatHistory\":true}, \"graphics\":{\"fpsCap\":72} }");
            var source = SettingsOwners.Source("graphics")!;
            SettingField Field() => source.Owner().Fields.Single(f => f.Key == "gfx.subsurface");
            Assert.Equal("Light under the skin", Field().Label);
            Assert.Contains("Changes at the next start.", Field().Description);
            Assert.Equal("kiln.json · ui.subsurface", Field().RawId);
            Assert.Equal(true, Field().Value);
            Assert.Equal(true, Field().Default);
            Assert.True(Field().RequiresRestart);
            Assert.False(source.Set("gfx.subsurface", "false"));
            Assert.True(source.Set("gfx.subsurface", false));
            Assert.True(Field().RestartPending);
            PlayerLook.FlushSave();
            var saved = File.ReadAllText(PlayerLook.KilnJson);
            Assert.False(PlayerLook.Parse(saved).Subsurface);
            Assert.Contains("// mine", saved);
            Assert.Contains("\"chatHistory\":true", saved);
            Assert.Contains("\"fpsCap\":72", saved);
            Assert.True(source.Set("gfx.subsurface", true));
            PlayerLook.FlushSave();
            Assert.True(PlayerLook.Parse(File.ReadAllText(PlayerLook.KilnJson)).Subsurface);
            Assert.False(Field().RestartPending);
        }
        finally { SettingsOwners.GraphicsListed = listed; }
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("{\"subsurface\":false}", true)]
    [InlineData("{\"ui\":{\"subsurface\":\"false\"}}", true)]
    [InlineData("{\"ui\":{\"subsurface\":false}}", false)]
    public void Only_a_boolean_false_in_ui_turns_it_off(string json, bool expected)
        => Assert.Equal(expected, PlayerLook.Parse(json).Subsurface);
}
