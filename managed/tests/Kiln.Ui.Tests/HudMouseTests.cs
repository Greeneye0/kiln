// SPDX-License-Identifier: MIT
using Kiln.FakeUi;
using Xunit;

namespace Kiln.HudMouseTests;

[Collection(UiSerial.Name)]
public sealed class HudMouseTests
{
    [Fact]
    public void NoPanelsByDefaultAndNoInputTaken()
    {
        Assert.False(UiEngine.Key(new UiNative.Key { Vk = 0x71, Down = 1 }));
        Assert.False(new UiWindowOptions().HudMouse);
        Assert.False(Hud.MouseActive);
    }

    [Fact]
    public void TheKeysPageOffersAPressToToggleChoiceForHudMouseOnly()
    {
        var row = new KeyAction("kiln.hudMouse", "Use HUD panels", "Kiln", KeyChord.Parse("F2"), default, false, true);
        static bool Mode(KeyAction a) => KeysModel.InfoButtons(a, KeyDevice.Keyboard, null, false, false)
            .Contains(KeysButton.HudMouseMode);
        Assert.True(Mode(row));
        Assert.False(Mode(row with { Id = "other" }));
    }

    [Fact]
    public void BothDevicesHaveDefaultsAndClashesShowOnTheKeysPage()
    {
        using var binding = HudMouseKey.Register();
        using var other = KeyBindings.Register("test.panel", "F2", null, "Open a panel");
        Assert.Equal("F2", KeyLayout.Show(binding.KeyboardKey));
        Assert.False(KeyLayout.Moves(binding.KeyboardKey.VirtualKey)); // no dependence on Y/Z, punctuation or dead keys
        Assert.Equal("Pad:LS+RS", binding.PadKey.ToString());
        Assert.True(binding.Matches(PadKeys.RS, 0, KeyMods.PadLS, true));
        Assert.False(binding.Matches(PadKeys.RS, 0, KeyMods.None, true));
        var groups = KeysModel.Build([binding, other], KeyBindings.MenuDefault, "Kiln", "Menu");
        Assert.Equal([binding.Id, other.Id], KeysModel.Clashes(groups)[binding.KeyboardKey].Select(a => a.Id));
        Assert.True(KeyBindings.Refuses(binding.Id, KeyChord.Parse("WheelUp")));
    }
}
