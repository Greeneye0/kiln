// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class OfferLifecycleTests : ContractTest
{
    private static readonly EntityId Target = new(2048);
    private readonly ServerPhaseScope _lifecycle = new();
    private readonly OfferWorld _world = new();

    public OfferLifecycleTests()
    {
        Lifecycle.Phase = ServerPhase.Booting;
        Lifecycle.Phase = ServerPhase.Running;
        Offers.Reset();
        Offers.World = _world;
    }

    public override void Dispose()
    {
        _lifecycle.Dispose();
        Offers.Reset();
        OfferTextFixture.ForgetServed();
        base.Dispose();
    }

    private sealed class OfferWorld : IOfferWorld
    {
        private readonly List<(uint Hash, byte[]? Data)> _changes = [];
        internal readonly Dictionary<uint, byte[]> Components = [];
        internal int Capacity = 256;

        public bool Available => true;
        public bool Exists(uint entity) => entity == Target.Value;
        public bool Has(uint entity, uint hash) => Exists(entity) && Components.ContainsKey(hash);
        public bool IsPlayer(uint entity) => false;
        internal WorldPosition? HostPosition = default(WorldPosition);
        public WorldPosition? Position(uint entity) => entity == Target.Value ? HostPosition : default(WorldPosition);
        public EntityRef Reference(uint entity) => new(new EntityId(entity), 0);
        public (uint Sequence, uint Verb)? ReadRuntime(uint entity) =>
            Components.TryGetValue(Offers.InteractionOfferRuntime, out var bytes)
                ? (BitConverter.ToUInt32(bytes, 8), BitConverter.ToUInt32(bytes, 16)) : null;

        public int Change(ulong owner, uint entity, uint hash, byte[]? data, bool add)
        {
            if (_changes.Count >= Capacity) return 5; // KILN_ERR_BUFFER_TOO_SMALL
            _changes.Add((hash, data));
            return 0;
        }

        internal void Apply()
        {
            foreach (var (hash, data) in _changes)
                if (data is null) Components.Remove(hash);
                else Components.Add(hash, data);
            _changes.Clear();
        }
    }

    private void Advance()
    {
        _world.Apply();
        Step();
    }

    private static string JoinSnapshot()
    {
        var peer = new NetPeer(123) { Properties = new Dictionary<string, string> { [OfferTextSync.Property] = "1" } };
        Assert.True(OfferTextSync.PeerReady(peer));
        return OfferTextSync.WithDefinitions("{}");
    }

    [Fact]
    public void Returning_to_the_menu_forgets_unstamped_offers_before_the_next_server_boot()
    {
        Offers.Add(Target, "Inspect", 0, _ => { });
        Advance();
        Assert.Equal(OfferStatus.Active, Offers.Status(Target));

        Assert.Contains("Inspect", JoinSnapshot());

        // Hosting stopped. The mod is still loaded and ServerSession advances only at the next boot.
        Lifecycle.Phase = ServerPhase.Idle;
        Backend.ServerWorldThread = false;
        _world.Components.Clear();
        Step();
        Assert.Equal(OfferStatus.None, Offers.Status(Target));
        Assert.Empty(Offers.List());
        Assert.False(Offers.Wanted);
        Assert.False(Offers.Available);
        Assert.DoesNotContain("Inspect", JoinSnapshot());
        Assert.False(Offers.TryAdd(Target, "Inspect", 0, _ => { }, out _));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Partially_queued_offers_are_refused_and_cleaned_up(int room)
    {
        _world.Capacity = room;
        var accepted = Offers.TryAdd(Target, "Inspect", 0, _ => { }, out var reason);
        _world.Capacity = 256;
        Advance();
        Advance();
        Assert.False(accepted);
        Assert.Contains("5", reason);
        Assert.Empty(_world.Components);
        Assert.False(Offers.Wanted);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Removal_retries_components_that_did_not_fit_in_the_native_queue(int room)
    {
        Offers.Add(Target, "Inspect", 0, _ => { });
        Advance();
        Assert.Equal(3, _world.Components.Count);
        _world.Capacity = room;
        Assert.True(Offers.Remove(Target));
        _world.Capacity = 256;
        Advance();
        Advance();
        Assert.Empty(_world.Components);
        Assert.False(Offers.Wanted);
    }

    [Fact]
    public void Sit_rechecks_the_current_distance_after_each_ride()
    {
        var accepts = 0;
        Offers.Add(Target, null, OfferVerbs.Sit, _ => accepts++, new OfferOptions { RangeMeters = 10 });
        Advance();
        for (var i = 0; i < 3; i++)
        {
            var entry = Offers.CurrentOffer(Target.Value);
            Assert.NotNull(entry);
            _world.HostPosition = null;
            Assert.True(Offers.RejectRequest(7, entry));
            _world.HostPosition = new(10.01, 0, 0);
            Assert.True(Offers.RejectRequest(7, entry));
            _world.HostPosition = new(0, 0, 4.4);
            Assert.False(Offers.RejectRequest(7, entry));
            Offers.OnAccepted(7, Target.Value);
            Advance();
        }
        Assert.Equal(3, accepts);
    }

    [Fact]
    public void An_offer_waiting_for_verification_cannot_accept_a_request()
    {
        Offers.Add(Target, "Inspect", 0, _ => { });
        _world.Apply();
        var entry = Offers.CurrentOffer(Target.Value);
        Assert.NotNull(entry);
        Assert.True(Offers.RejectRequest(7, entry));
        Step();
        Assert.False(Offers.RejectRequest(7, entry));
    }

    [Theory]
    [InlineData(Offers.InteractionOfferRuntime)]
    [InlineData(Offers.ClientInteractionOffer)]
    [InlineData(Offers.CheckPlayerInRange)]
    public void An_active_offer_losing_a_component_stops_accepting_and_retires_the_other_components(uint missing)
    {
        var count = 0;
        Offers.Add(Target, "Inspect", 0, _ => count++);
        Advance();
        Assert.Equal(OfferStatus.Active, Offers.Status(Target));
        Assert.Contains("Inspect", JoinSnapshot());
        _world.Components.Remove(missing);

        Offers.OnAccepted(7, Target.Value);
        Assert.Equal(0, count);
        if (missing != Offers.InteractionOfferRuntime)
            Assert.True(Offers.RejectRequest(7, Offers.CurrentOffer(Target.Value)));
        Assert.Equal(OfferStatus.None, Offers.Status(Target));
        Assert.Empty(Offers.List());
        for (var i = 0; i <= Offers.UpkeepSteps; i++) Advance();
        Assert.False(Offers.Wanted);
        Assert.Empty(_world.Components);
        Assert.DoesNotContain("Inspect", JoinSnapshot());
    }

    [Fact]
    public void Upkeep_preserves_the_games_replacement_and_its_components()
    {
        Offers.Add(Target, "Inspect", 0, _ => { });
        Advance();
        BitConverter.TryWriteBytes(_world.Components[Offers.InteractionOfferRuntime].AsSpan(16), OfferVerbs.Open);
        Assert.Null(Offers.CurrentOffer(Target.Value));
        Assert.Equal(OfferStatus.None, Offers.Status(Target));
        for (var i = 0; i <= Offers.UpkeepSteps; i++) Advance();
        Assert.False(Offers.Wanted);
        Assert.Equal(3, _world.Components.Count);
        Assert.DoesNotContain("Inspect", JoinSnapshot());
    }

    [Fact]
    public void Verification_rolls_back_when_an_existing_range_check_disappears()
    {
        _world.Components.Add(Offers.CheckPlayerInRange, [32]);
        Offers.Add(Target, "Inspect", 0, _ => { });
        _world.Components.Remove(Offers.CheckPlayerInRange);
        Advance();
        Assert.Equal(OfferStatus.None, Offers.Status(Target));
        Advance();
        Assert.Empty(_world.Components);
        Assert.False(Offers.Wanted);
    }

    [Fact]
    public void Verification_does_not_activate_the_games_replacement_offer()
    {
        Offers.Add(Target, "Inspect", 0, _ => { });
        _world.Apply();
        BitConverter.TryWriteBytes(_world.Components[Offers.InteractionOfferRuntime].AsSpan(16), OfferVerbs.Open);
        Step();
        Assert.Equal(OfferStatus.None, Offers.Status(Target));
        Assert.Empty(Offers.List());
        Assert.False(Offers.Wanted);
        Advance();
        Assert.Equal(3, _world.Components.Count);
        Assert.Equal(OfferVerbs.Open, _world.ReadRuntime(Target.Value)!.Value.Verb);
    }

    [Fact]
    public void Removal_does_not_retry_over_the_games_replacement_offer()
    {
        Offers.Add(Target, "Inspect", 0, _ => { });
        Advance();
        _world.Capacity = 0;
        Assert.True(Offers.Remove(Target));
        BitConverter.TryWriteBytes(_world.Components[Offers.InteractionOfferRuntime].AsSpan(16), OfferVerbs.Open);
        _world.Capacity = 256;
        Advance();
        Advance();
        Assert.Equal(3, _world.Components.Count);
        Assert.False(Offers.Wanted);
    }
}
