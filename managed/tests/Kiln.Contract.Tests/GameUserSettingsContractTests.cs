// SPDX-License-Identifier: MIT
// GameUserSettings (1.0): the game's own key and pad bindings and volumes from its settings file, unknown where this client
// cannot tell, and the change event.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class GameUserSettingsContractTests : FakeTableTest
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), "kiln-user-settings-" + Guid.NewGuid().ToString("N") + ".json");
    private static uint _side;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeState(uint* state)
    {
        state[1] = _side;
        return 0;
    }

    public GameUserSettingsContractTests()
    {
        _side = 1;  // a game client
        var field = typeof(Client).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Client), "_table", Pointer.Box(null, field.FieldType));
        var client = (byte*)NativeMemory.AllocZeroed(64);  // left allocated, as Alloc's blocks
        *(ServiceHeader*)client = new ServiceHeader { Size = 64, Version = 1 };
        *(delegate* unmanaged[Cdecl]<uint*, int>*)(client + sizeof(ServiceHeader)) = &FakeState;
        Backend.Tables["kiln.client"] = (nint)client;
        GameUserSettings.PathForTests = () => _file;
    }

    public override void Dispose()
    {
        GameUserSettings.PathForTests = null;
        File.Delete(_file);
        base.Dispose();
    }

    private void Write(string json) => File.WriteAllText(_file, json);

    private static string Entry(string id, string action) => $$"""{ "id": "{{id}}", "action": {{action}} }""";

    private static string Key(string type, string id) => $$"""{ "operation": { "type": "{{type}}", "id": "{{id}}" } }""";

    private static string Settings(string keys = "", string pad = "", string preset = "", string rest = "") => $$"""
        { "input": { "keyboardMouse": { "bindings": { "gameplay": [ {{keys}} ] } },
                     "gamepad": { {{preset}} "bindings": { "gameplay": [ {{pad}} ] } } } {{rest}} }
        """;

    private static GameBinding Binding(GameAction action)
    {
        Assert.True(GameUserSettings.TryGetBinding(action, out var binding));
        return binding;
    }

    [Fact]
    public void What_the_player_never_changed_is_the_default_or_unknown()
    {
        Write("{}");
        Assert.Equal("E", Binding(GameAction.Interact).DisplayName);
        Assert.Equal(PadButtons.Y, Binding(GameAction.Interact).Pad);
        Assert.Equal("Space", Binding(GameAction.Jump).DisplayName);
        Assert.Equal("Left mouse button", Binding(GameAction.PrimaryAttack).DisplayName);
        Assert.Equal("Right mouse button", Binding(GameAction.SecondaryAttack).DisplayName);
        Assert.Equal("Right mouse button", Binding(GameAction.Block).DisplayName);
        Assert.Equal("Right mouse button", Binding(GameAction.SecondaryButton).DisplayName);
        var dodge = Binding(GameAction.Dodge);
        Assert.Null(dodge.Keys);  // unknown, not "no key"
        Assert.Null(dodge.Pad);
        Assert.Equal("unknown", dodge.DisplayName);
        Assert.True(GameUserSettings.TryGetVolumes(out var volumes));
        Assert.Equal(new GameVolumes(1, 1, 1), volumes);
    }

    [Fact]
    public void Rebound_keys_buttons_and_volumes_are_the_players()
    {
        Write(Settings(
            keys: Entry("ContextualAction", $$"""{ "primary": {{Key("Key", "F")}}, "secondary": {{Key("MouseButton", "Button4")}} }""")
                + "," + Entry("Evade", $$"""{ "primary": {{Key("Key", "LeftControl")}} }""")
                + "," + Entry("Jump", """{ "primary": null }"""),
            pad: Entry("Jump", """{ "primary": { "operation": { "type": "Button", "id": "FaceBottom" } } }""")
                + "," + Entry("Evade", """{ "primary": { "operation": { "id": "ShoulderRightLower" } } }"""),
            rest: """, "audio": { "masterVolume": "3e9bacf9", "gameVolume": "0", "voiceVolume": "1" }"""));
        var interact = Binding(GameAction.Interact);
        Assert.Equal([new KeyChord('F', KeyMods.None), new KeyChord(5, KeyMods.None)], interact.Keys);
        Assert.Equal(PadButtons.Y, interact.Pad);
        Assert.Equal([new KeyChord(0xA2, KeyMods.None)], Binding(GameAction.Dodge).Keys);
        Assert.Equal(PadButtons.RT, Binding(GameAction.Dodge).Pad);
        Assert.Equal("not bound", Binding(GameAction.Jump).DisplayName);
        Assert.Equal(PadButtons.A, Binding(GameAction.Jump).Pad);
        Assert.True(GameUserSettings.TryGetVolumes(out var volumes));
        Assert.InRange(volumes.Master, 0.303f, 0.305f);
        Assert.Equal((0f, 1f), (volumes.Game, volumes.Voice));
    }

    // Aiming: the game's Block with keyboard and mouse (RangedCombatArm is another key there, Q), RangedCombatArm on a pad
    [Fact]
    public void The_aim_is_the_key_or_button_the_game_aims_with()
    {
        Write(Settings(
            keys: Entry("Block", $$"""{ "primary": {{Key("Key", "V")}} }""") + ","
                + Entry("RangedCombatArm", $$"""{ "primary": {{Key("Key", "Z")}} }"""),
            pad: Entry("Block", """{ "primary": { "operation": { "id": "ShoulderLeftUpper" } } }""") + ","
                + Entry("RangedCombatArm", """{ "primary": { "operation": { "id": "ShoulderLeftLower" } } }""")));
        Assert.Equal([new KeyChord('V', KeyMods.None)], Binding(GameAction.SecondaryAttack).Keys);
        Assert.Equal([new KeyChord('V', KeyMods.None)], Binding(GameAction.Block).Keys);
        Assert.Equal([new KeyChord('V', KeyMods.None)], Binding(GameAction.SecondaryButton).Keys);
        Assert.Equal(PadButtons.LT, Binding(GameAction.SecondaryAttack).Pad);
        Assert.Equal(PadButtons.LB, Binding(GameAction.Block).Pad);
    }

    [Fact]
    public void An_input_Kiln_has_no_key_for_is_unknown_never_not_bound()
    {
        Write(Settings(keys: Entry("Jump", $$"""{ "primary": {{Key("MouseWheel", "Up")}}, "secondary": {{Key("None", "")}} }""") + ","
            + Entry("Evade", $$"""{ "primary": {{Key("MouseWheel", "Up")}}, "secondary": {{Key("Key", "G")}} }""") + ","
            + Entry("Glider", $$"""{ "primary": {{Key("Invalid", "")}}, "secondary": {{Key("None", "")}} }""")));
        Assert.Null(Binding(GameAction.Jump).Keys);
        Assert.Equal("unknown", Binding(GameAction.Jump).DisplayName);
        Assert.Equal([new KeyChord('G', KeyMods.None)], Binding(GameAction.Dodge).Keys);
        Assert.Equal("not bound", Binding(GameAction.Glide).DisplayName);
    }

    [Fact]
    public void The_file_is_the_signed_in_accounts_and_the_newest_only_where_Steam_names_none()
    {
        var users = Directory.CreateTempSubdirectory("kiln-userdata-");
        try
        {
            string Settle(string account, int year)
            {
                var folder = users.CreateSubdirectory(Path.Combine(account, "1203620", "remote"));
                var file = Path.Combine(folder.FullName, "user_settings.json");
                File.WriteAllText(file, "{}");
                File.SetLastWriteTimeUtc(file, new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                return file;
            }
            var mine = Settle("111", 2020);
            var newest = Settle("222", 2024);
            users.CreateSubdirectory("333");  // an account that never played
            Assert.Equal(mine, GameUserSettings.FileOf(users.FullName, 111));
            Assert.Null(GameUserSettings.FileOf(users.FullName, 333));
            Assert.Equal(newest, GameUserSettings.FileOf(users.FullName, 0));
            Assert.Null(GameUserSettings.FileOf(Path.Combine(users.FullName, "none"), 0));
        }
        finally { users.Delete(recursive: true); }
    }

    [Fact]
    public void Under_Proton_the_file_is_looked_for_in_Steams_own_folder_first()
    {
        Assert.Equal([@"Z:\home\a\.local\share\Steam\userdata", @"C:\Program Files (x86)\Steam\userdata"],
            GameUserSettings.UserFolders("/home/a/.local/share/Steam", @"C:\Program Files (x86)\Steam").ToArray());
        Assert.Equal([@"c:/steam\userdata"], GameUserSettings.UserFolders(null, "c:/steam").ToArray());
        Assert.Empty(GameUserSettings.UserFolders("", null));
    }

    // On Windows an open that does not share writing fails while the game has the file open, and the game's own would fail
    // while Kiln reads.
    [Fact]
    public void The_file_is_read_while_the_game_has_it_open_to_write()
    {
        Assert.False(GameUserSettings.TryGetVolumes(out _));  // no file: nothing is left of the look before
        Write(Settings());
        using var game = new FileStream(_file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        Assert.True(GameUserSettings.TryGetVolumes(out _));
    }

    [Fact]
    public void A_text_that_is_no_text_is_an_unreadable_file_not_an_exception()
    {
        Assert.False(GameUserSettings.TryGetVolumes(out _));  // no file: nothing is left of the look before
        Write("""{ "input": { "gamepad": { "selectedPresetId": "\ud800" } } }""");
        Assert.False(GameUserSettings.TryGetVolumes(out _));
    }

    [Fact]
    public void A_controller_preset_is_the_games_list_not_the_files()
    {
        Write(Settings(pad: Entry("ContextualAction", """{ "primary": { "operation": { "id": "DpadUp" } } }"""),
            preset: "\"selectedPresetId\": \"PresetB\","));
        Assert.Equal(PadButtons.X, Binding(GameAction.Interact).Pad);
        Assert.Null(Binding(GameAction.Jump).Pad);
    }

    [Fact]
    public void Without_a_readable_file_it_is_unknown()
    {
        Assert.False(GameUserSettings.TryGetBinding(GameAction.Interact, out var binding));
        Assert.Null(binding.Keys);
        Assert.False(GameUserSettings.TryGetVolumes(out _));
        Write(Settings());
        Assert.True(GameUserSettings.TryGetVolumes(out _));
        Write("{ half a fi");  // the game is writing it: the look before stands
        Assert.True(GameUserSettings.TryGetVolumes(out _));
        File.Delete(_file);
        Assert.False(GameUserSettings.TryGetVolumes(out _));
        Write(Settings());
        _side = 2;  // a dedicated server has no player's settings
        Assert.False(GameUserSettings.TryGetVolumes(out _));
    }

    private static int TickHandlers() =>
        ((Array)typeof(Client).GetField("_handlers", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!).Length;

    [Fact]
    public void Listening_is_one_tick_handler_from_OnChanged_to_Dispose()
    {
        Write(Settings());
        Swap(typeof(Client), "_subscribed", 1);  // the host's tick is there already
        var before = TickHandlers();
        var watch = GameUserSettings.OnChanged(() => { });
        Assert.Equal(before + 1, TickHandlers());
        watch.Dispose();
        Assert.Equal(before, TickHandlers());
    }

    [Fact]
    public void A_change_of_a_binding_or_a_volume_is_told_once()
    {
        Write(Settings());
        var told = 0;
        var watch = new GameUserSettings.Watch(() => told++);
        watch.Step(10_000);
        Assert.Equal(0, told);  // the first read is not a change
        Write(Settings(rest: ", \"graphics\": { \"quality\": 3 }"));
        watch.Step(20_000);
        Assert.Equal(0, told);  // another setting
        Write(Settings(keys: Entry("Jump", $$"""{ "primary": {{Key("Key", "G")}} }""")));
        watch.Step(20_500);
        Assert.Equal(0, told);  // not due yet
        watch.Step(30_000);
        watch.Step(40_000);
        Assert.Equal(1, told);
    }
}
