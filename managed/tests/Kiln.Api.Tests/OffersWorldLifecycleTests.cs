// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Api.Tests;

/// <summary>Verifies Offers clears stale entries immediately on world changes and entity-ID reuse.</summary>
public sealed class OffersWorldLifecycleTests : KilnTest
{
    private readonly FakeOfferWorld _w = new();
    private const uint Mount = 500;

    public OffersWorldLifecycleTests()
    {
        Offers.Reset();
        Offers.World = _w;
    }

    public override void Dispose()
    {
        base.Dispose();
        Offers.Reset();
    }

    private void Run(int steps = 1)
    {
        for (var i = 0; i < steps; i++)
        {
            Step();
            _w.EndStep();
        }
    }

    [Fact]
    public void World_change_evicts_previous_world_offers_immediately_and_readding_same_id_writes_components()
    {
        Lifecycle.Phase = ServerPhase.Booting;
        Lifecycle.Phase = ServerPhase.Running;
        _w.Spawn(Mount);
        _w.Serials[Mount] = 101;
        var modA = NewMod("warhorse");
        var modB = NewMod("other");
        var firstCalls = 0;
        var secondCalls = 0;

        As(modA, () => Offers.Add(new EntityId(Mount), "Mount", 0, _ => firstCalls++));
        _w.EndStep();
        Run();
        Assert.Equal(OfferStatus.Active, As(modA, () => Offers.Status(new EntityId(Mount))));
        Assert.Single(Offers.List());

        // Start a fresh server world (new Lifecycle.ServerSession) without waiting UpkeepSteps.
        Lifecycle.Phase = ServerPhase.Booting;
        Lifecycle.Phase = ServerPhase.Running;
        _w.Entities.Clear();
        _w.Queue.Clear();
        _w.Spawn(Mount);
        _w.Serials[Mount] = 202;

        Assert.Equal(OfferStatus.None, As(modA, () => Offers.Status(new EntityId(Mount))));
        Assert.False(As(modA, () => Offers.IsActive(new EntityId(Mount))));
        Assert.Empty(Offers.List());
        Assert.False(As(modA, () => Offers.Remove(new EntityId(Mount))));

        // Re-adding the exact same spec on the reused entity ID must queue fresh components in the new world.
        Assert.True(As(modA, () => Offers.TryAdd(new EntityId(Mount), "Mount", 0, _ => secondCalls++, out var why)));
        Assert.Equal(3, _w.Queue.Count);
        Assert.Equal(OfferStatus.Pending, As(modA, () => Offers.Status(new EntityId(Mount))));
        _w.EndStep();
        Run();
        Assert.Equal(OfferStatus.Active, As(modA, () => Offers.Status(new EntityId(Mount))));
        Offers.OnAccepted(7, Mount);
        Assert.Equal(0, firstCalls);
        Assert.Equal(1, secondCalls);

        // And another world change lets a different mod claim the same ID immediately.
        Lifecycle.Phase = ServerPhase.Booting;
        Lifecycle.Phase = ServerPhase.Running;
        _w.Entities.Clear();
        _w.Queue.Clear();
        _w.Spawn(Mount);
        _w.Serials[Mount] = 303;
        Assert.True(As(modB, () => Offers.TryAdd(new EntityId(Mount), "Inspect", 0, _ => { }, out _)));
        Assert.Equal(3, _w.Queue.Count);
    }

    [Fact]
    public void Entity_id_reuse_before_upkeep_evicts_dead_offer_and_installs_fresh_components()
    {
        Lifecycle.Phase = ServerPhase.Booting;
        Lifecycle.Phase = ServerPhase.Running;
        _w.Spawn(Mount);
        _w.Serials[Mount] = 11;
        var modA = NewMod("warhorse");
        var modB = NewMod("other");
        var secondCalls = 0;

        As(modA, () => Offers.Add(new EntityId(Mount), "Mount", 0, _ => { }));
        _w.EndStep();
        Run();
        Assert.Equal(OfferStatus.Active, As(modA, () => Offers.Status(new EntityId(Mount))));

        // Entity 500 dies and a fresh entity immediately reuses ID 500 with a new serial, before UpkeepSteps.
        _w.Entities.Remove(Mount);
        _w.Spawn(Mount);
        _w.Serials[Mount] = 12;
        _w.Queue.Clear();

        Assert.Equal(OfferStatus.None, As(modA, () => Offers.Status(new EntityId(Mount))));
        Assert.Empty(Offers.List());

        // Same mod + same spec must install fresh components rather than silently replacing only the handler.
        Assert.True(As(modA, () => Offers.TryAdd(new EntityId(Mount), "Mount", 0, _ => secondCalls++, out _)));
        Assert.Equal(3, _w.Queue.Count);
        _w.EndStep();
        Run();
        Offers.OnAccepted(7, Mount);
        Assert.Equal(1, secondCalls);

        // Another replacement lets a different mod claim the reused ID immediately.
        _w.Entities.Remove(Mount);
        _w.Spawn(Mount);
        _w.Serials[Mount] = 13;
        _w.Queue.Clear();
        Assert.True(As(modB, () => Offers.TryAdd(new EntityId(Mount), "Pet", 0, _ => { }, out _)));
        Assert.Equal(3, _w.Queue.Count);
    }
}
