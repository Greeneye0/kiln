// SPDX-License-Identifier: MIT
// Lane chat-pad (#44 phase 5): the completion list's hint names the controller's buttons (RB completes, B closes the
// list: native/services/ui/chat_keys.h Router::pad) when a controller was used last, the keys otherwise.
using Xunit;

namespace Kiln.UiTests;

public sealed class ChatPadHintTests
{
    private static UiWidgetInput Input(UiInputDevice device, UiGlyphFamily glyphs) =>
        new(device, glyphs, UiGlyphFamily.Auto, true, device == UiInputDevice.Gamepad, false, true, 0, 0, default,
            PadButtons.None, 1, 1);

    [Fact]
    public void KeyboardKeepsTheKeys()
    {
        Assert.Equal(KilnText.T("chat.completion.hint"),
            ChatPadHints.Completion(Input(UiInputDevice.KeyboardMouse, UiGlyphFamily.Xbox)));
    }

    [Theory]
    [InlineData(UiGlyphFamily.Xbox, "RB", "B")]
    [InlineData(UiGlyphFamily.PlayStation, "R1", "Circle")]
    [InlineData(UiGlyphFamily.Switch, "R", "A")]  // the east button (XInput's B) is the Switch's A
    public void ControllerNamesItsButtons(UiGlyphFamily family, string next, string back)
    {
        Assert.Equal((next, back), ChatPadHints.Buttons(family));
        var hint = ChatPadHints.Completion(Input(UiInputDevice.Gamepad, family), padEnabled: true);
        Assert.Equal(KilnText.T("chat.completion.hint_pad", ("next", next), ("back", back)), hint);
        Assert.StartsWith(next + ":", hint);
        Assert.DoesNotContain("Tab", hint);
        Assert.DoesNotContain("{", hint);
    }
}
