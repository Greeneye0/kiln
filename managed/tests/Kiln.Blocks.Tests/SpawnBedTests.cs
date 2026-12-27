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
}
