// SPDX-License-Identifier: MIT
// The Keys tab's "press a key..." (UiEngine.Key on the window thread): kiln.ui closes the Kiln menu on Escape before any
// subscriber sees the key, so a rebind armed in the Keys tab must not outlive the menu (or the tab) and take the next key
// pressed in play. No game: a fake kiln.ui table.
using System.Reflection;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.KeyRemapTests;

[Collection(UiSerial.Name)]
public sealed class KeyRemapTests : IDisposable
{
    private readonly IKilnBackend _previous;
    private readonly KeyBinding _binding;
    private static readonly FieldInfo Remapping = typeof(UiEngine).GetField("_remapping", BindingFlags.NonPublic | BindingFlags.Static)!;

    public KeyRemapTests()
    {
        _previous = Backend.Current;
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        _binding = KeyBindings.Register("test.remap." + Guid.NewGuid().ToString("N"), "F2", null, "a test binding", "Tests");
    }

    public void Dispose()
    {
        UiEngine.ResetCaptureForTests();
        _binding.Dispose();
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
    }

    // The row as the tab draws it, with "button" clicked in it; what the row says
    private string[] Row(string? button = null)
    {
        lock (FakeUiTable.Texts) FakeUiTable.Texts.Clear();
        FakeUiTable.Click = button;
        UiEngine.KeyLine(new UiDraw(), _binding.Id, "test", _binding.Keys, _binding.Default);
        Assert.Null(FakeUiTable.Click);  // the button was there
        lock (FakeUiTable.Texts) return [.. FakeUiTable.Texts];
    }

    private static bool Press(uint vk)
    {
        var down = new UiNative.Key { Size = 24, Vk = vk, Down = 1 };
        var consumed = UiEngine.Key(down);
        UiEngine.Key(down with { Down = 0 });
        return consumed;
    }

    [Fact]
    public void A_rebind_armed_in_the_keys_tab_does_not_take_a_key_after_the_menu_closed()
    {
        // the player clicked the binding in Keys, then pressed Escape: kiln.ui closed the menu and kept the key to itself
        Remapping.SetValue(null, _binding.Id);
        FakeUiTable.MenuOpen = false;
        Assert.False(Press(0x57));  // W, in play: the game's
        Assert.Equal("F2", _binding.Key.ToString());
        Assert.Null(Remapping.GetValue(null));
        Assert.False(Press(0x57));  // and later presses too
    }

    [Fact]
    public void While_the_menu_shows_the_keys_tab_the_next_key_is_the_binding_once_the_player_confirms_it()
    {
        Remapping.SetValue(null, _binding.Id);
        FakeUiTable.MenuOpen = true;
        Assert.True(Press(0x4B));  // K
        Assert.Null(Remapping.GetValue(null));
        Assert.Equal("F2", _binding.Key.ToString());  // it asks first, as the Keys page does
        var row = Row();
        Assert.Contains("Change F2 to K?", row);
        Assert.DoesNotContain("Unbind", row);         // one question at a time
        UiEngine.ForgetCaptureEndForTests();          // the moment the captured press itself counts for has passed
        Row("Confirm");
        Assert.Equal("K", _binding.Key.ToString());
        row = Row();
        Assert.DoesNotContain("Confirm", row);
        Assert.Contains("Unbind", row);
    }

    [Fact]
    public void Cancel_and_everything_but_Confirm_leaves_the_key_as_it_was()
    {
        FakeUiTable.MenuOpen = true;
        void Ask(uint vk)
        {
            Remapping.SetValue(null, _binding.Id);
            Assert.True(Press(vk));
        }
        void Gone(string how)
        {
            Assert.False(Row().Contains("Confirm"), how);
            Assert.Equal("F2", _binding.Key.ToString());
        }
        Ask(0x4B);
        UiEngine.ForgetCaptureEndForTests();
        Row("Cancel");
        Gone("Cancel");
        Ask(0x4B);
        UiEngine.EndMenuFrame();  // another section, or the menu closed: a frame without the tab
        Gone("a frame without the tab");
        UiEngine.KeysTab(new UiDraw());
        Ask(0x4B);
        Thread.Sleep(300);        // Escape: the menu is closed, nothing is drawn
        UiEngine.KeysTab(new UiDraw());
        Gone("the menu closed and opened again");
        Ask(0x71);                // F2, the key it has: nothing to ask
        Gone("the same key again");
        Ask(0x4B);
        UiEngine.ForgetCaptureEndForTests();
        Row("F2###key");          // the cell again: it listens again, and the old question is gone
        Assert.Equal(_binding.Id, Remapping.GetValue(null));
        Gone("the cell clicked again");
    }

    // The row without a question has Reset and Unbind in its last column: a double-click on an answer that stood there
    // unbound the key it had just confirmed, and one on Cancel reset the old key (seen in the game)
    [Fact]
    public void The_answers_stand_under_the_question_where_a_second_click_presses_nothing()
    {
        FakeUiTable.MenuOpen = true;
        Remapping.SetValue(null, _binding.Id);
        Assert.True(Press(0x4B));
        const string def = "F2";  // the default, in the third column
        Assert.Equal(["Change F2 to K?", "Cancel", "Confirm", def], Row()[^4..]);
        UiEngine.ForgetCaptureEndForTests();
        Row("Confirm");
        Assert.Equal([def, "Reset", "Unbind"], Row()[^3..]);
    }

    // The press ends its rebind on the window thread; the player may click a key in the tab on the render thread just before
    // it does (UiEngine.TabStepForTests: the same key again ends the rebind, another action's key listens for that one). The
    // press then asks nothing, and the click stands as the player left it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_press_ends_only_its_own_rebind(bool another)
    {
        var other = KeyBindings.Register("test.remap.other." + Guid.NewGuid().ToString("N"), "F8", null, "another binding", "Tests");
        try
        {
            FakeUiTable.MenuOpen = true;
            Remapping.SetValue(null, _binding.Id);
            UiEngine.TabStepForTests = () =>
            {
                UiEngine.TabStepForTests = null;
                var (id, keys, def) = another ? (other.Id, other.Keys, other.Default) : (_binding.Id, _binding.Keys, _binding.Default);
                FakeUiTable.Click = (another ? "F8" : KilnText.T("keys.press")) + "###key";
                UiEngine.KeyLine(new UiDraw(), id, "test", keys, def);
                Assert.Null(FakeUiTable.Click);  // clicked
            };
            Assert.True(Press(0x4B));  // K
            Assert.Equal(another ? other.Id : null, Remapping.GetValue(null));
            Assert.DoesNotContain("Change F2 to K?", Row());
            Assert.Equal("F2", _binding.Key.ToString());
        }
        finally
        {
            other.Dispose();
        }
    }

    [Fact]
    public void A_question_goes_when_its_binding_got_another_key_meanwhile()
    {
        FakeUiTable.MenuOpen = true;
        Remapping.SetValue(null, _binding.Id);
        Assert.True(Press(0x4B));
        KeyBindings.Rebind(_binding.Id, "F7");  // from a mod's code, or an edit of keybinds.json
        Assert.DoesNotContain("Confirm", Row());
        Assert.Equal("F7", _binding.Key.ToString());
        KeyBindings.Reset(_binding.Id);
        Assert.DoesNotContain("Confirm", Row());
    }

    [Fact]
    public void An_action_without_a_key_on_that_device_is_asked_to_be_bound()
    {
        FakeUiTable.MenuOpen = true;
        KeyBindings.Rebind(_binding.Id, "None");
        Remapping.SetValue(null, _binding.Id);
        Assert.True(Press(0x4B));
        Assert.Contains("Bind it to K? Nothing is bound there now.", Row());
        UiEngine.ForgetCaptureEndForTests();
        Row("Confirm");
        Assert.Equal("K", _binding.Key.ToString());
        KeyBindings.Reset(_binding.Id);
    }

    [Fact]
    public void A_key_the_menu_cannot_have_is_refused_at_once_not_asked()
    {
        FakeUiTable.MenuOpen = true;
        var before = KeyBindings.MenuKey;
        Remapping.SetValue(null, KeyBindings.MenuId);
        Press(KeyChord.Parse("WheelUp").VirtualKey);
        lock (FakeUiTable.Texts) FakeUiTable.Texts.Clear();
        UiEngine.KeyLine(new UiDraw(), KeyBindings.MenuId, "menu", KeyBindings.MenuKey, KeyBindings.MenuDefault);
        lock (FakeUiTable.Texts) Assert.DoesNotContain("Confirm", FakeUiTable.Texts);
        Assert.Equal(before, KeyBindings.MenuKey);
    }

    [Fact]
    public void A_frame_without_the_keys_tab_drops_the_pending_rebind()
    {
        Remapping.SetValue(null, _binding.Id);
        // the Keys tab was not drawn this frame (another section, or the menu closed)
        var end = typeof(UiEngine).GetMethod("EndMenuFrame", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(end);
        end.Invoke(null, null);
        Assert.Null(Remapping.GetValue(null));
        FakeUiTable.MenuOpen = true;
        Assert.False(Press(0x4B));
        Assert.Equal("F2", _binding.Key.ToString());
    }
    /// <summary>Escape closes the menu inside kiln.ui and no frame is built while it is closed, so the Keys tab is the
    /// first to see that time passed: reopened later, it no longer waits for a key.</summary>
    [Fact]
    public void A_rebind_armed_before_the_menu_closed_is_gone_when_it_opens_again()
    {
        var ui = new UiDraw();
        UiEngine.KeysTab(ui);  // the tab on screen; the player clicks the binding
        Remapping.SetValue(null, _binding.Id);
        UiEngine.KeysTab(ui);  // "press a key..." on screen
        UiEngine.KeysTab(ui);  // the next frame: still waiting
        Assert.Equal(_binding.Id, Remapping.GetValue(null));
        Thread.Sleep(300);      // Escape: the menu is closed, nothing is drawn
        FakeUiTable.MenuOpen = true;
        UiEngine.KeysTab(ui);  // opened again on Keys
        Assert.Null(Remapping.GetValue(null));
        Assert.False(Press(0x09));  // Tab, to change section: not taken as the binding
        Assert.Equal("F2", _binding.Key.ToString());
    }

    /// <summary>The Keys page's button keeps one ImGui id while its label changes ("###key", 0.2.0-dev.31.18): ImGui's
    /// keyboard navigation presses the focused button with the Enter or Space that ended the rebind, which must not arm it
    /// again (the next key would replace the binding).</summary>
    [Fact]
    public void Enter_that_ends_a_rebind_does_not_arm_it_again_nor_confirm_it()
    {
        FakeUiTable.MenuOpen = true;
        Remapping.SetValue(null, _binding.Id);
        Assert.True(Press(0x0D));  // Enter: the new key
        Row("F2###key");           // the same frame's ImGui navigation presses the focused button with it
        Assert.Null(Remapping.GetValue(null));  // the rebind does not wait again
        Row("Confirm");            // nor is it an answer
        Row("Cancel");             // either one
        Assert.Contains("Change F2 to Enter?", Row());
        Assert.Equal("F2", _binding.Key.ToString());
        Assert.False(Press(0x28));  // Down, to move on: not the binding
        UiEngine.ForgetCaptureEndForTests();  // the moment that press counts for has passed
        Row("Confirm");
        Assert.Equal("Enter", _binding.Key.ToString());
    }

    /// <summary>Inbox 40: the Keys page had no way to unbind a key (only "None" in keybinds.json). A binding's row has an
    /// Unbind button that sets it to None; the menu's own key has none (it would lock the menu away).</summary>
    [Fact]
    public void Unbind_sets_a_binding_to_None_and_the_menu_key_cannot_be_unbound()
    {
        var ui = new UiDraw();
        FakeUiTable.Click = "Unbind";
        UiEngine.KeyLine(ui, _binding.Id, "test", _binding.Key, _binding.Default);
        Assert.True(_binding.Key.IsNone);
        Assert.Equal("None", _binding.Key.ToString());
        lock (FakeUiTable.Texts) FakeUiTable.Texts.Clear();
        FakeUiTable.Click = "Unbind";
        UiEngine.KeyLine(ui, KeyBindings.MenuId, "menu", KeyBindings.MenuKey, KeyBindings.MenuDefault);
        FakeUiTable.Click = null;
        lock (FakeUiTable.Texts) Assert.DoesNotContain("Unbind", FakeUiTable.Texts);
        Assert.False(KeyBindings.MenuKey.IsNone);
        KeyBindings.Reset(_binding.Id);
        Assert.Equal("F2", _binding.Key.ToString());
    }
}
