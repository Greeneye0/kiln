// SPDX-License-Identifier: MIT
// The Keys page's two filters (#334 "Conflicts only", #336 "Non-default only"), the model's half: which rows they leave under
// which heading, together with the search, what counts as changed, and where the focus goes when a row leaves the list. The
// drawing is KeysPageClashTests' (its fake kiln.ui).
using Xunit;

namespace Kiln.KeysPageFilterTests;

public sealed class KeysPageFilterTests
{
    private static KeyChord K(string s) => KeyChord.Parse(s);

    private static KeyAssignment Slot(string id, string def, string? now = null) => new(id, K(def), K(now ?? def), now is not null);

    // an action with its slots: (slot id, default, the player's choice or null)
    private static KeyAction Row(string group, string name, params KeyAssignment[] slots)
    {
        var keyboard = slots.Where(s => !s.IsController).ToArray();
        var pad = slots.Where(s => s.IsController).ToArray();
        return new KeyAction(group + "." + name, name, group, keyboard.Length > 0 ? keyboard[0].Key : KeyChord.None,
            keyboard.Length > 0 ? keyboard[0].Default : KeyChord.None, false, true)
        {
            Pad = pad.Length > 0 ? pad[0].Key : KeyChord.None,
            KeyboardSlots = keyboard,
            ControllerSlots = pad,
        };
    }

    private static IReadOnlyList<KeyGroup> Groups(params KeyAction[] rows) =>
        rows.GroupBy(r => r.Group).Select(g => new KeyGroup(g.Key, g.ToArray())).ToArray();

    private static string[] Left(IReadOnlyList<KeyGroup> groups, string term = "", bool conflicts = false, bool changed = false) =>
        KeysModel.Filter(groups, term, conflicts, changed, KeysModel.Clashes(groups))
            .Select(g => g.Name + ": " + string.Join(", ", g.Actions.Select(a => a.Name))).ToArray();

    private static readonly IReadOnlyList<KeyGroup> Mods = Groups(
        Row("Air", "Loop", Slot("keyboard", "Mouse3"), Slot("controller", "None")),
        Row("Air", "Boost", Slot("keyboard", "F5"), Slot("controller", "Pad:LS")),
        Row("Air", "Land", Slot("keyboard", "F6"), Slot("controller", "None")),
        Row("Map", "Copy", Slot("keyboard", "Mouse3"), Slot("controller", "None")),
        Row("Map", "Recenter", Slot("keyboard", "F7", "F8"), Slot("controller", "Pad:LS")),
        Row("Quiet", "Hum", Slot("keyboard", "F9", "F10"), Slot("controller", "None")));

    [Fact]
    public void Conflicts_only_leaves_the_clashing_actions_under_their_mods_headings()
    {
        // a mouse button and a controller button; a mod without a clash goes with its heading
        Assert.Equal(["Air: Loop, Boost", "Map: Copy, Recenter"], Left(Mods, conflicts: true));
    }

    [Fact]
    public void Conflicts_only_works_with_the_search_and_knows_the_clashes_with_mods_the_search_hides()
    {
        Assert.Equal(["Map: Copy, Recenter"], Left(Mods, "map", conflicts: true));
        Assert.Empty(Left(Mods, "quiet", conflicts: true));
    }

    [Fact]
    public void An_action_found_by_its_name_goes_through_the_filters_too()
    {
        Assert.Equal(["Air: Loop, Boost", "Map: Copy"], Left(Mods, "o"));
        Assert.Equal(["Air: Boost"], Left(Mods, "boost", conflicts: true));
        Assert.Empty(Left(Mods, "land", conflicts: true));
        Assert.Equal(["Quiet: Hum"], Left(Mods, "HUM", changed: true));
    }

    [Fact]
    public void Without_a_filter_or_a_term_the_list_is_the_same_one()
    {
        Assert.Same(Mods, KeysModel.Filter(Mods, " ", false, false, KeysModel.Clashes(Mods)));
    }

    [Fact]
    public void Non_default_only_leaves_the_actions_with_a_key_that_is_not_the_default()
    {
        Assert.Equal(["Map: Recenter", "Quiet: Hum"], Left(Mods, changed: true));
        Assert.Equal(["Quiet: Hum"], Left(Mods, "quiet", changed: true));
    }

    [Fact]
    public void Both_filters_leave_the_actions_that_clash_and_are_changed()
    {
        Assert.Equal(["Map: Recenter"], Left(Mods, conflicts: true, changed: true));
    }

    [Fact]
    public void Only_the_slot_that_changed_differs()
    {
        var a = Row("M", "Zoom", Slot("keyboard", "F2"), Slot("keyboard.num", "NumpadAdd"), Slot("controller", "None", "Pad:A"));
        Assert.False(a.Differs(KeyDevice.Keyboard, 0));
        Assert.False(a.Differs(KeyDevice.Keyboard, 1));
        Assert.True(a.Differs(KeyDevice.Controller, 0));  // a slot that was Unbound got a button
        Assert.True(Row("M", "Second", Slot("keyboard", "F2"), Slot("keyboard.num", "NumpadAdd", "None")).Differs(KeyDevice.Keyboard, 1));  // cleared
    }

    [Fact]
    public void The_default_key_chosen_by_hand_is_no_change()
    {
        // keybinds.json has the player's choice (Reset to default takes it back), but the key is the default
        var a = Row("M", "Same", Slot("keyboard", "F2", "F2"), Slot("controller", "None"));
        Assert.True(a.Changed);
        Assert.False(a.Differs(KeyDevice.Keyboard));
        Assert.Empty(Left(Groups(a), changed: true));
    }

    [Fact]
    public void The_menus_own_key_differs_as_any_other()
    {
        KeyAction Menu(string key) => KeysModel.Build(Array.Empty<KeyBinding>(), K(key), "Kiln", "Open Kiln menu")[0].Actions[0];
        Assert.False(Menu(KeyBindings.MenuDefault.ToString()).Differs(KeyDevice.Keyboard));
        Assert.True(Menu("F11").Differs(KeyDevice.Keyboard));
        Assert.False(Menu("F11").Differs(KeyDevice.Controller));  // the pause menu's: nothing to change
    }

    [Fact]
    public void A_row_that_leaves_the_list_hands_the_focus_to_the_next_one_still_there()
    {
        IReadOnlyList<KeyGroup> Without(params string[] gone) =>
            Mods.Select(g => new KeyGroup(g.Name, g.Actions.Where(a => !gone.Contains(a.Name)).ToArray())).Where(g => g.Actions.Count > 0).ToArray();
        Assert.Equal("Air.Land", KeysModel.NextShown(Mods, Without("Boost"), "Air.Boost"));
        Assert.Equal("Map.Copy", KeysModel.NextShown(Mods, Without("Boost", "Land"), "Air.Boost"));  // the next mod's first
        Assert.Equal("Map.Recenter", KeysModel.NextShown(Mods, Without("Hum"), "Quiet.Hum"));        // the last row: the one before
        Assert.Null(KeysModel.NextShown(Mods, [], "Air.Boost"));
    }
}
