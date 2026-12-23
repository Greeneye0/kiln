// SPDX-License-Identifier: MIT
// From how far the game offers a placed block's interaction (CheckPlayerInRange.distanceInMeter), with no game: a look without the
// component gets the distance the game's own chests and doors have once content is ready, a look that has one keeps it.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class OfferDistanceTests : IDisposable
{
    private const string Field = "CheckPlayerInRange.distanceInMeter", Vase = "Prop_Decoration_T2_Vase_Clay_01";
    private readonly IReadyHost _host = BlockRuntime.Host;
    private readonly Func<string, long?> _distance = Compiler.PlacedOfferDistance;
    private readonly FakeReadyHost _ready = new() { Deferred = true };
    private readonly Dictionary<string, long> _templates = [];   // the distance each template holds before any rule
    private readonly JsonObject _rules = [];                      // what the game's templates were given
    private readonly ModBlocks _mod = new("offer-distance", 1) { ManifestClients = "mod" };

    public OfferDistanceTests()
    {
        BlockRuntime.Host = _ready;
        Compiler.PlacedOfferDistance = t => _templates.TryGetValue(t, out var d) ? d : null;
        _ready.RuleErrors = json =>
        {
            foreach (var (template, fields) in JsonNode.Parse(json)!["templates"]?.AsObject() ?? [])
                _rules[template] = fields!.DeepClone();
            return [];
        };
    }

    public void Dispose()
    {
        BlockRuntime.Host = _host;
        Compiler.PlacedOfferDistance = _distance;
    }

    // defines the block, puts its template in the game with this distance (null: it has no such component), and content is ready
    private JsonNode? Given<T>(string name, T block, long? distance) where T : class, IBlock
    {
        var (handle, low, _) = Compiler.Lower(_mod, name, block);
        _mod.Handles[name] = handle;
        var template = $"{_mod.Id}.{name}.{(block is StationBlock ? "station" : "prop")}";
        if (distance is { } d) _templates[template] = d;
        low.RunAfterCommitForTests();
        _ready.RunReady();
        _ready.Tick();
        Assert.Empty(_ready.Thrown);
        return _rules[template]?[Field];
    }

    private static PropBlock Vessel(FieldValues? tweak = null) => new()
    {
        Name = "Vase",
        Visual = new VisualBlock { Like = Vase },
        OnInteract = new InteractBlock { Verb = InteractVerb.Use, Plays = InteractPlay.Toggle },
        TweakPlaced = tweak ?? new(),
    };

    [Fact]
    public void A_look_with_no_offer_of_its_own_is_offered_from_as_far_as_the_games_chests() =>
        Assert.Equal(32, (int?)Given("vase", Vessel(), 0));

    [Theory]
    [InlineData(4)]
    [InlineData(32)]
    [InlineData(100)]
    [InlineData(255)]
    public void A_look_that_has_a_distance_keeps_it(long distance) => Assert.Null(Given("vase", Vessel(), distance));

    [Fact]
    public void The_distance_a_block_says_itself_stays()
    {
        Assert.Null(Given("near", Vessel(new FieldValues { { new Field<int>("templates", Field), 5 } }), 0));
        Assert.Null(Given("never", Vessel(new FieldValues { { new Field<int>("templates", Field), 0 } }), 0));
    }

    [Fact]
    public void A_block_that_looks_like_such_a_block_gets_it_too()
    {
        Assert.Equal(32, (int?)Given("vase", Vessel(), 0));
        // it starts from the other block's template, which had its 0 before that block's rule
        Assert.Equal(32, (int?)Given("tall-vase", new PropBlock { Name = "Tall", Visual = new VisualBlock { Like = "vase" } }, 0));
    }

    [Fact]
    public void A_block_with_no_interaction_is_left_alone()
    {
        Assert.Null(Given("plain", new PropBlock { Name = "Plain", Visual = new VisualBlock { Like = Vase } }, null));
        Assert.Null(Given("plain-0", new PropBlock { Name = "Plain", Visual = new VisualBlock { Like = Vase } }, 0));
    }

    [Fact]
    public void Furniture_and_stations_get_it_the_same_way()
    {
        var use = new InteractBlock { Prompt = "Look inside", Plays = InteractPlay.Read };
        Assert.Equal(32, (int?)Given("chest", new ContainerBlock { Name = "Chest", Visual = new VisualBlock { Like = Vase }, OnInteract = use }, 0));
        Assert.Equal(32, (int?)Given("forge", new StationBlock { Name = "Forge", OnInteract = use }, 0));
        Assert.Null(Given("door", new DoorBlock { Name = "Door", OnInteract = use }, 32));
    }
}
