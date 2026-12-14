// SPDX-License-Identifier: MIT
// SequenceCostEvent (since 0.2.0-dev.33.3, ask S: usage costs for actors that are not players) offline: no handler leaves the
// caller's options; a handler that refuses plays nothing; a handler that pays from its own source changes the items the
// next handler and the play see; players never get it; the event filters by actor; options a handler leaves are checked
// as a caller's are.
using Kiln;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class SequenceCostTests : IDisposable
{
    private readonly IKilnBackend _backend = Backend.Current;
    private static readonly Guid BowShot = new("ca6fdde3-8890-42d5-bf3f-1e216a87ceec");
    private static readonly EntityId Villager = new(200), Player = new(3);
    private static readonly SequenceItem Bow = new(SlotId.Of(Villager, 0), new ItemId(0xb0b));
    private static readonly SequenceItem Arrows = new(SlotId.Of(Villager, 1), new ItemId(0xa770));
    private static readonly SequenceItem ArrowsMovedIn = new(SlotId.Of(Villager, 5), new ItemId(0xa770));
    private static readonly SequenceOptions Shot = SequenceOptions.Default with { UsedItem = Bow, Ammunition = Arrows };

    private sealed class TickBackend : IKilnBackend  // this thread is the tick thread; no native service
    {
        public string Version => "0.0.0";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    private readonly Func<EntityId, bool> _isPlayer = SequenceCost.IsPlayer;
    private readonly Func<ItemId, (string? Category, string? AmmunitionType)?> _facts = Abilities.ItemFacts;

    public SequenceCostTests()
    {
        Backend.Current = new TickBackend();
        Events.Reset();
        SequenceCost.IsPlayer = IsPlayer;
        // the game's data for the bow and its arrows (kiln.gamedata is not here: unknown items are refused)
        Abilities.ItemFacts = item => item == Bow.Item ? ("Weapons", "Arrow") : item == Arrows.Item ? ("Ammunition", "Arrow") : null;
    }

    public void Dispose()
    {
        Abilities.ItemFacts = _facts;
        SequenceCost.IsPlayer = _isPlayer;
        Events.Reset();
        Backend.Current = _backend;
    }

    private static bool IsPlayer(EntityId e) => e == Player;
    private static bool Pays(Guid _) => false;

    private static SequenceOptions? After(EntityId actor, SequenceOptions o, bool consumes = true) =>
        Abilities.AfterCost(actor, BowShot, consumes, o, IsPlayer, Pays);

    [Fact]
    public void NoHandlerPlaysTheCallersOptions()
    {
        Assert.Same(Shot, After(Villager, Shot));
        Assert.Same(SequenceOptions.Default, After(Villager, SequenceOptions.Default, consumes: false));
    }

    [Fact]
    public void AHandlerThatRefusesPlaysNothing()
    {
        SequenceCostEvent? seen = null;
        using var sub = Events.On<SequenceCostEvent>(e =>
        {
            seen = e;
            e.Cancel();
        });
        Assert.Null(After(Villager, Shot));
        Assert.NotNull(seen);
        Assert.Equal((Villager, BowShot, true, false), (seen!.Actor, seen.Sequence, seen.Consumes, seen.PaysUsageCost));
        Assert.Same(Shot, seen.Options);
        Assert.False(string.IsNullOrEmpty(seen.DisplayName));  // no game data here: the GUID
        Assert.Equal(BowShot.ToString(), seen.DisplayName);
    }

    [Fact]
    public void AHandlerPaysFromItsOwnSourceAndTheNextSeesIt()
    {
        // the first moved an arrow from a chest into slot 5 and shoots that one; the second paid the bow's costs itself
        using var a = Events.On<SequenceCostEvent>(e => e.Options = e.Options with { Ammunition = ArrowsMovedIn }, EventPriority.High);
        SequenceOptions? second = null;
        using var b = Events.On<SequenceCostEvent>(e =>
        {
            second = e.Options;
            e.Options = e.Options with { UsedItemPaysCost = false };
        }, EventPriority.Low);
        var paid = After(Villager, Shot with { UsedItemPaysCost = true });
        Assert.Equal(ArrowsMovedIn, second!.Ammunition);
        Assert.Equal(Shot with { Ammunition = ArrowsMovedIn, UsedItemPaysCost = false }, paid);
        Assert.Throws<ArgumentNullException>(() => Events.Post(new SequenceCostEvent(Villager, BowShot, true, false, Shot)).Options = null!);
    }

    [Fact]
    public void PlayersPayTheGamesWay()
    {
        var n = 0;
        using var sub = Events.On<SequenceCostEvent>(e =>
        {
            n++;
            e.Cancel();
        });
        Assert.Same(Shot, After(Player, Shot));
        Assert.Equal(0, n);
    }

    [Fact]
    public void AHandlerSeesOnlyTheVillagersItAskedFor()
    {
        var other = new EntityId(201);
        using var sub = Events.On<SequenceCostEvent>(e => e.Cancel(), EventFilter.ForEntity(other));
        Assert.Same(Shot, After(Villager, Shot));
        Assert.Null(After(other, Shot));
        var ev = new SequenceCostEvent(Villager, BowShot, true, false, Shot);
        Assert.True(ev.Involves(Villager));
        Assert.False(ev.Involves(other));
    }

    // a fake kiln.abilities: what TryPlaySequence starts, and its answer
    private sealed class Starter(SequencePlayResult answer) : ISequenceStarter
    {
        public readonly List<SequenceOptions> Started = [];
        public void Ready() { }

        public SequencePlayResult Start(EntityId actor, Guid sequence, SequenceOptions options)
        {
            Started.Add(options);
            return answer;
        }
    }

    [Fact]
    public void ARegisteredAbilitysCastSequenceGetsNoCostEvent()
    {
        // AbilityCastEvent settled the cast's cost (and its mod paid there): a SequenceCostEvent handler that refuses every
        // villager sequence must not take a paid cast's animation away, nor be asked twice for one cast
        var n = 0;
        using var sub = Events.On<SequenceCostEvent>(e =>
        {
            n++;
            e.Cancel();
        });
        var game = new Starter(SequencePlayResult.Started);
        var castSequence = new Guid("deff43ba-0000-0000-0000-000000000001");
        Assert.Equal(SequencePlayResult.Started, Abilities.PlayCastSequence(Villager, castSequence, game));
        Assert.Equal(0, n);
        Assert.Single(game.Started);
        // the same sequence through TryPlaySequence's path still asks
        Assert.Equal(SequencePlayResult.CostRefused, Abilities.TryPlay(Villager, castSequence, SequenceOptions.Default, true, game));
        Assert.Equal(1, n);
        Assert.Single(game.Started);
    }

    private sealed class FailingStarter : ISequenceStarter
    {
        public void Ready() { }
        public SequencePlayResult Start(EntityId actor, Guid sequence, SequenceOptions options) =>
            throw new InvalidOperationException("kiln.abilities answered an error");
    }

    [Fact]
    public void APaymentInWhenStartedIsTakenOnlyForASequenceThatStarted()
    {
        // the handler checks it can pay and pays once the shot is out: never for a shot that did not play
        var paid = 0;
        using var sub = Events.On<SequenceCostEvent>(e => e.WhenStarted(() => paid++), EventPriority.High);
        foreach (var r in new[] { SequencePlayResult.Busy, SequencePlayResult.Dead, SequencePlayResult.AmmunitionEmptySlot,
                     SequencePlayResult.OtherItem, SequencePlayResult.NotPlayed, SequencePlayResult.ServerOnly })
            Assert.Equal(r, Abilities.TryPlay(Villager, BowShot, Shot, true, new Starter(r)));
        Assert.Equal(0, paid);
        Assert.Throws<InvalidOperationException>(() => Abilities.TryPlay(Villager, BowShot, Shot, true, new FailingStarter()));
        Assert.Equal(0, paid);
        // a later handler refuses, or leaves options that are refused
        using (Events.On<SequenceCostEvent>(e => e.Cancel(), EventPriority.Low))
            Assert.Equal(SequencePlayResult.CostRefused, Abilities.TryPlay(Villager, BowShot, Shot, true, new Starter(SequencePlayResult.Started)));
        using (Events.On<SequenceCostEvent>(e => e.Options = SequenceOptions.Default with { Ammunition = Arrows }, EventPriority.Low))
            Assert.Equal(SequencePlayResult.Refused, Abilities.TryPlay(Villager, BowShot, Shot, true, new Starter(SequencePlayResult.Started)));
        Assert.Equal(0, paid);
        // started: paid once, after the start
        var game = new Starter(SequencePlayResult.Started);
        Assert.Equal(SequencePlayResult.Started, Abilities.TryPlay(Villager, BowShot, Shot, true, game));
        Assert.Equal(1, paid);
        Assert.Single(game.Started);
    }

    [Fact]
    public void AWhenStartedThatThrowsIsLoggedAndTheOthersStillRun()
    {
        var ran = new List<string>();
        using var a = Events.On<SequenceCostEvent>(e =>
        {
            e.WhenStarted(() => throw new InvalidOperationException("the chest is gone"));
            e.WhenStarted(() => ran.Add("second"));
        });
        Assert.Equal(SequencePlayResult.Started, Abilities.TryPlay(Villager, BowShot, Shot, true, new Starter(SequencePlayResult.Started)));
        Assert.Equal(new[] { "second" }, ran);
        Assert.Throws<ArgumentNullException>(() => new SequenceCostEvent(Villager, BowShot, true, false, Shot).WhenStarted(null!));
    }

    [Fact]
    public void OptionsAHandlerLeavesAreCheckedAsACallersAre()
    {
        Assert.Null(Abilities.ItemsMalformed(Shot));
        Assert.Null(Abilities.ItemsMalformed(SequenceOptions.Default));
        Assert.NotNull(Abilities.ItemsMalformed(SequenceOptions.Default with { Ammunition = Arrows }));
        Assert.NotNull(Abilities.ItemsMalformed(Shot with { Ammunition = new SequenceItem(default, new ItemId(0xa770)) }));
        Assert.NotNull(Abilities.ItemsMalformed(Shot with { UsedItem = new SequenceItem(SlotId.Of(Villager, 0), ItemId.None) }));
    }
}
