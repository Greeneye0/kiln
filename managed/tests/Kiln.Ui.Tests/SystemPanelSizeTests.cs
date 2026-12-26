// SPDX-License-Identifier: MIT
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033

namespace Kiln.KeysPageClashTests;

public sealed partial class KeysPageClashTests
{
    [Fact]
    public void Server_dialog_measures_its_foot_at_the_buttons_text_size()
    {
        _textScale = 1.4f;
        _scale = 1.5f;
        var ui = new UiDraw();
        const string title = "Save the greeting";
        var width = ServerDialogLook.ButtonWidth(ui, title + "###save");
        Assert.True(width >= ui.MeasureStyledText(title, GameTextStyle.UiButton).Width + 38 * _scale);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_short_inspector_keeps_its_content_above_the_button(bool tools)
    {
        var log = new PageTools();
        log.SetLogForTests([]);
        var conflicts = new PageConflicts();
        conflicts.SetForTests([new GateRecord("Building limits", "Altar build radius",
            [new GateChange("First", "first", "120 m", false), new GateChange("Second", "second", "160 m", true)],
            "160 m", "Second applies last.", "world.altar_build_radius", false)]);
        IKilnPage page = tools ? log : conflicts;
        var bodies = new List<(string Id, float Top, float H)>();
        FakeUiTable.OnBeginChild = (id, _, h) => bodies.Add((id, _cursorAt.Y, h));
        try
        {
            var drawn = DrawPageAt(page, 1920, 1080, 1.5f, 1.4f, 0);
            // The fixture has one button. Its recorded label is the visible part, without the ImGui ID.
            var button = Assert.Single(ButtonPlaces);
            var panel = SystemSplit.Of(ShellLayout.Compute(1920, 1080, _scale, UiGameLook.Tokens).Content, _scale).Info;
            var text = drawn.Texts.Where(t => t.X >= panel.X).ToArray();
            Assert.NotEmpty(text);
            var body = bodies.SingleOrDefault(b => b.Id == (tools ? "##kiln.tools.services" : "##kiln.conflicts.history"));
            if (body.H > 0) Assert.InRange(body.Top + body.H, panel.Y + 40 * _scale, button.Y - _scale);
            else Assert.All(text, t => Assert.True(t.Y + t.Size * _scale <= button.Y, $"{t.Text} went under the button"));
        }
        finally { FakeUiTable.OnBeginChild = null; }
    }
}
