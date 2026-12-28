// SPDX-License-Identifier: MIT
// Where a player comes back: the last spawn bed they slept in, in each world its own (kiln/data/blocks/spawn-beds.json), with no game.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

[Collection("InteractRuntime spawn beds")]
public sealed class SpawnBedTests : IDisposable
{
    private const string One = "11111111-2222-4333-8444-555555555555", Two = "22222222-2222-4333-8444-555555555555", Player = "steam:1", Other = "steam:2";
    private static readonly Guid Cot = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly WorldPosition AtOne = new(100, 20, 100), AtTwo = new(500, 30, 500), AtThree = new(700, 40, 700);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kiln-spawn-beds-" + Guid.NewGuid().ToString("N"));
    private readonly string _file;
    // the beds that stand in the world that is open now
    private readonly HashSet<WorldPosition> _beds = [];
    private string? _world = One;

    public SpawnBedTests()
    {
        Directory.CreateDirectory(_dir);
        _file = Path.Combine(_dir, "spawn-beds.json");
        Start();
    }

    // the server starts: nothing is held from before, the file is read again
    private void Start() => InteractRuntime.UseForTests(_file, () => _world, (template, at) => template == Cot && _beds.Contains(at));

    public void Dispose()
    {
        InteractRuntime.UseForTests(null, null, null);
        Directory.Delete(_dir, true);
    }

    private void Open(string? world, params WorldPosition[] beds)
    {
        _world = world;
        _beds.Clear();
        _beds.UnionWith(beds);
        InteractRuntime.SettleNewWorld();
    }

    private static void Sleep(string player, WorldPosition at) => InteractRuntime.Remember(player, at, Cot, 7);
    private static double? X(string player) => InteractRuntime.SpawnOf(player)?.X;
    private JsonObject Written() => JsonNode.Parse(File.ReadAllText(_file))!.AsObject();

    private static JsonObject OldEntry(WorldPosition at) => new() { ["x"] = at.X, ["y"] = at.Y, ["z"] = at.Z, ["template"] = Cot.ToString(), ["entity"] = 7 };

    [Fact]
    public void Each_world_keeps_its_own_bed_of_a_player()
    {
        Open(One, AtOne);
        Sleep(Player, AtOne);
        Open(Two, AtTwo);
        Assert.Null(X(Player));
        Sleep(Player, AtTwo);
        Assert.Equal(500, X(Player));
        Start();
        Open(One, AtOne);
        Assert.Equal(100, X(Player));
        Open(Two, AtTwo);
        Assert.Equal(500, X(Player));
    }

    [Fact]
    public void A_bed_that_is_gone_says_nothing_in_the_other_world()
    {
        Open(One, AtOne);
        Sleep(Player, AtOne);
        Open(Two, AtTwo);
        Sleep(Player, AtTwo);
        Open(Two);
        Assert.Null(X(Player));
        Open(One, AtOne);
        Assert.Equal(100, X(Player));
    }

    [Fact]
    public void An_old_file_counts_in_the_world_where_the_bed_stands_and_stays()
    {
        File.WriteAllText(_file, new JsonObject { [Player] = OldEntry(AtOne), [Other] = OldEntry(AtTwo) }.ToJsonString());
        Start();
        // the world that is open first is not the one of the player's bed: it is no spawn point here, and not lost
        Open(Two, AtTwo, AtThree);
        Assert.Null(X(Player));
        Assert.Equal(500, X(Other));
        Sleep(Player, AtThree);
        Assert.Equal(700, X(Player));
        Start();
        Open(One, AtOne);
        Assert.Equal(100, X(Player));
        Assert.Null(X(Other));
        Open(Two, AtTwo, AtThree);
        Assert.Equal(700, X(Player));
        Assert.Equal(500, X(Other));
    }

    [Fact]
    public void A_bed_of_this_world_wins_over_an_old_entry_even_when_it_is_gone()
    {
        File.WriteAllText(_file, new JsonObject { [Player] = OldEntry(AtOne) }.ToJsonString());
        Start();
        Open(One, AtOne, AtThree);
        Sleep(Player, AtThree);
        Open(One, AtOne);
        Assert.Null(X(Player));
    }

    [Fact]
    public void A_new_world_has_no_name_before_its_first_save()
    {
        Open(One, AtOne);
        Sleep(Player, AtOne);
        Open(null, AtTwo);
        Assert.Null(X(Player));
        Sleep(Player, AtTwo);
        Assert.Equal(500, X(Player));
        // the first save names it
        Open(Two, AtTwo);
        Assert.Equal(500, X(Player));
        Assert.NotNull(Written()["worlds"]![Two]![Player]);
        // a second new world takes nothing from it
        Open(null, AtThree);
        Assert.Null(X(Player));
        Sleep(Player, AtThree);
        Open(Two, AtTwo);
        Assert.Equal(500, X(Player));
        Open(One, AtOne);
        Assert.Equal(100, X(Player));
    }

    [Fact]
    public void A_new_world_that_was_named_while_nobody_looked_still_has_its_bed()
    {
        Open(null, AtTwo);
        Sleep(Player, AtTwo);
        Start();
        Open(One, AtOne);
        Assert.Null(X(Player));
        Open(Two, AtTwo);
        Assert.Equal(500, X(Player));
    }

    [Fact]
    public void An_older_kiln_reads_the_file_and_keeps_what_is_in_it()
    {
        File.WriteAllText(_file, new JsonObject { [Player] = OldEntry(AtOne) }.ToJsonString());
        Start();
        Open(Two, AtTwo);
        Sleep(Player, AtTwo);
        // it takes each object at the top as a player's bed
        Assert.All(Written(), x => Assert.IsType<JsonObject>(x.Value));
        Assert.Equal(100.0, (double)Written()[Player]!["x"]!);
    }

    [Fact]
    public void A_file_that_cannot_be_read_is_put_aside_not_written_over()
    {
        File.WriteAllText(_file, "{ not json");
        Start();
        Open(One, AtOne);
        Assert.Null(X(Player));
        Sleep(Player, AtOne);
        Assert.Equal(100, X(Player));
        Assert.Contains(Directory.GetFiles(_dir), f => File.ReadAllText(f) == "{ not json");
    }

    [Fact]
    public void An_old_bed_is_claimed_only_once_even_if_two_worlds_have_identical_beds()
    {
        File.WriteAllText(_file, new JsonObject { [Player] = OldEntry(AtOne), [Other] = OldEntry(AtTwo) }.ToJsonString());
        Open(One, AtOne);
        Assert.Equal(100, X(Player));
        var saved = Written();
        Assert.NotNull(saved["worlds"]?[One]?[Player]);
        Assert.NotNull(saved[Other]);
        Start();
        Open(Two, AtOne, AtTwo);
        Assert.Null(X(Player));
        Assert.Equal(500, X(Other));
        Open(One, AtOne, AtTwo);
        Assert.Null(X(Other));
    }

    [Fact]
    public void A_removed_bed_does_not_come_back_if_someone_builds_another_on_its_spot()
    {
        Open(One, AtOne);
        Sleep(Player, AtOne);
        Open(Two, AtOne, AtTwo);
        Sleep(Player, AtOne);
        Sleep(Other, AtTwo);
        Open(Two, AtTwo);
        Assert.Null(X(Player));
        Assert.Null(Written()["worlds"]![Two]![Player]);
        Start();
        Open(Two, AtOne, AtTwo);
        Assert.Null(X(Player));
        Assert.Equal(500, X(Other));
        Open(One, AtOne);
        Assert.Equal(100, X(Player));
    }

    [Fact]
    public void An_unreadable_file_is_retried_before_any_write()
    {
        File.WriteAllText(_file, new JsonObject { [Other] = OldEntry(AtTwo) }.ToJsonString());
        using (File.Open(_file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Open(One, AtOne, AtTwo);
            Assert.Null(X(Other));
        }
        Sleep(Player, AtOne);
        Start();
        Open(One, AtOne, AtTwo);
        Assert.Equal(500, X(Other));
        Assert.Equal(100, X(Player));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"worlds\":7}")]
    [InlineData("{\"worlds\":{},\"worlds\":{}}")]
    [InlineData("{\"steam:1\":")]
    public void A_damaged_file_and_any_earlier_copy_both_survive(string damaged)
    {
        File.WriteAllText(_file + ".unreadable", "earlier");
        File.WriteAllText(_file, damaged);
        Open(One, AtOne);
        Sleep(Player, AtOne);
        Assert.Equal(100, X(Player));
        Assert.Equal("earlier", File.ReadAllText(_file + ".unreadable"));
        Assert.Contains(Directory.GetFiles(_dir), f => File.ReadAllText(f) == damaged);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"x\":1,\"y\":2,\"z\":3,\"template\":\"not a guid\"}")]
    [InlineData("{\"x\":\"100\",\"y\":20,\"z\":100}")]
    public void A_bad_record_does_not_break_respawn_or_lose_another_players_bed(string bad)
    {
        var beds = new JsonObject { [Player] = JsonNode.Parse(bad), [Other] = OldEntry(AtTwo) };
        File.WriteAllText(_file, new JsonObject { ["worlds"] = new JsonObject { [One] = beds } }.ToJsonString());
        Open(One, AtTwo);
        Assert.Null(X(Player));
        Assert.Equal(500, X(Other));
        Sleep(Player, AtThree);
        Start();
        Open(One, AtTwo, AtThree);
        Assert.Equal(700, X(Player));
        Assert.Equal(500, X(Other));
    }

    [Fact]
    public void The_first_save_claims_a_bed_even_if_it_is_not_visible_that_step()
    {
        Open(null, AtOne);
        Sleep(Player, AtOne);
        Open(One);
        Open(Two, AtOne);
        Assert.Null(X(Player));
        Open(One, AtOne);
        Assert.Equal(100, X(Player));
    }

    [Fact]
    public void A_later_sleep_cannot_leave_an_earlier_bed_for_another_world()
    {
        Open(null, AtOne);
        Sleep(Player, AtOne);
        _world = One; // between two ticks, the first save and then another sleep
        Sleep(Player, AtTwo);
        Open(One, AtOne, AtTwo);
        Assert.Equal(500, X(Player));
        Open(Two, AtOne);
        Assert.Null(X(Player));
    }

    [Fact]
    public void A_world_without_an_id_does_not_take_an_earlier_sessions_pending_bed()
    {
        Open(null, AtOne);
        Sleep(Player, AtOne);
        Start();
        Open(null, AtOne, AtTwo);
        Assert.Null(X(Player));
        Sleep(Player, AtTwo);
        Open(Two, AtOne, AtTwo);
        Assert.Equal(500, X(Player));
        Open(One, AtOne);
        Assert.Equal(100, X(Player));
    }

    [Fact]
    public void A_world_object_that_streamed_out_can_still_be_used_when_its_area_returns()
    {
        Open(One, AtOne);
        InteractRuntime.Remember(Player, AtOne, Cot, 0x80000007);
        Open(One);
        Assert.Null(X(Player));
        Start();
        Open(One, AtOne);
        Assert.Equal(100, X(Player));
    }

    [Fact]
    public void Closing_a_world_before_its_first_save_does_not_share_its_provisional_record()
    {
        Open(null, AtOne);
        Sleep(Player, AtOne);
        SavesRuntime.EndSession();
        Open(null, AtOne, AtTwo);
        Assert.Null(X(Player));
        Sleep(Player, AtTwo);
        Open(Two, AtOne, AtTwo);
        Assert.Equal(500, X(Player));
        Open(One, AtOne);
        Assert.Equal(100, X(Player));
    }

    [Fact]
    public void A_bad_map_for_one_world_does_not_discard_the_other_worlds_or_legacy_beds()
    {
        var worlds = new JsonObject { [One] = 37, [Two] = new JsonObject { [Player] = OldEntry(AtTwo) } };
        var original = new JsonObject { ["worlds"] = worlds, [Other] = OldEntry(AtThree) }.ToJsonString();
        File.WriteAllText(_file, original);
        Open(One, AtOne);
        Sleep(Player, AtOne);
        Start();
        Open(Two, AtTwo, AtThree);
        Assert.Equal(500, X(Player));
        Assert.Equal(700, X(Other));
        Assert.Contains(Directory.GetFiles(_dir), f => File.ReadAllText(f) == original);
    }
}
