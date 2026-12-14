// SPDX-License-Identifier: MIT
// GrappleTargets through the public test kit (KilnHarness.Grapple), as a mod's own tests use it: the public
// GrappleTargets.Subscribe and Readiness on the kit's scripted world, a host's own player, matched and unmatched clients,
// a joined client's server, a link that is off, and a fresh harness after another.
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class GrappleHarnessTests
{
    private static readonly EntityId Host = new(1), Guest = new(2), Stranger = new(3), Wolf = new(0x4100), Bat = new(0x4200);

    // "pull wolves, never bats": a decision a mod might make from the game's facts
    private static GrappleDecision WolvesNotBats(GrappleCandidate c) =>
        c.FlyingEnemy == false ? GrappleDecision.Accept : GrappleDecision.Reject;

    [Fact]
    public void AHostsOwnPlayerIsAskedWithoutAPeer()
    {
        using var kiln = new KilnHarness();
        using var sub = kiln.Run(() => GrappleTargets.Subscribe("wolves", "1", GrappleFacts.FlyingEnemy, WolvesNotBats));
        Assert.True(kiln.Run(() => GrappleTargets.Available));
        Assert.Equal(GrappleDecision.Accept, kiln.Grapple.Offer(Host, Wolf));
        Assert.True(kiln.Grapple.Eligible(Host, Wolf, original: false));
        Assert.False(kiln.Grapple.Eligible(Host, Bat, original: true, flyingEnemy: true));
        Assert.Equal(3, kiln.Grapple.Offers);
        var ready = kiln.Run(() => GrappleTargets.Readiness("wolves"));
        Assert.True(ready.Ready);
        Assert.Equal(GrappleFacts.FlyingEnemy, ready.Matched);
        Assert.False(string.IsNullOrWhiteSpace(ready.Reason));
        Assert.False(string.IsNullOrWhiteSpace(kiln.Grapple.DisplayName));
    }

    [Fact]
    public void OtherPlayersAreAskedOnlyWhenTheirClientsMatch()
    {
        using var kiln = new KilnHarness();
        using var sub = kiln.Run(() => GrappleTargets.Subscribe("wolves", "1", GrappleFacts.FlyingEnemy, WolvesNotBats));
        kiln.Grapple.ConnectClient(Guest);
        kiln.Grapple.ConnectClient(Stranger, sameMods: false);
        Assert.Equal(GrappleDecision.Accept, kiln.Grapple.Offer(Guest, Wolf));
        Assert.Equal(GrappleDecision.Original, kiln.Grapple.Offer(Stranger, Wolf));  // a vanilla client keeps the game's answer
        Assert.True(kiln.Grapple.DisconnectClient(Guest));
        Assert.Equal(GrappleDecision.Original, kiln.Grapple.Offer(Guest, Wolf));
        kiln.Grapple.Role = ClientState.DedicatedServer;
        Assert.Equal(GrappleDecision.Original, kiln.Grapple.Offer(Host, Wolf));       // no own player on a dedicated server
    }

    [Fact]
    public void AJoinedClientPredictsOnlyWithAMatchingServer()
    {
        using var kiln = new KilnHarness();
        kiln.Grapple.Role = ClientState.Remote;
        kiln.Grapple.LocalPlayer = Guest;
        using var sub = kiln.Run(() => GrappleTargets.Subscribe("wolves", "1", GrappleFacts.FlyingEnemy, WolvesNotBats));
        Assert.Equal(GrappleDecision.Original, kiln.Grapple.Offer(Guest, Bat, original: true, flyingEnemy: true));
        Assert.False(kiln.Run(() => GrappleTargets.Readiness("wolves")).Ready);
        kiln.Grapple.ServerMatches = true;
        Assert.Equal(GrappleDecision.Reject, kiln.Grapple.Offer(Guest, Bat, original: true, flyingEnemy: true));
        Assert.True(kiln.Run(() => GrappleTargets.Readiness("wolves")).Ready);
    }

    [Fact]
    public void AThrowingSubscriberCancelsAnEarlierOverride()
    {
        using var kiln = new KilnHarness();
        using var first = kiln.Run(() => GrappleTargets.Subscribe("first", "1", GrappleFacts.None, _ => GrappleDecision.Reject));
        using var faulty = kiln.Run(() => GrappleTargets.Subscribe("faulty", "1", GrappleFacts.None, _ => throw new InvalidOperationException("boom")));
        Assert.Equal(GrappleDecision.Original, kiln.Grapple.Offer(Host, Wolf, original: true));
    }

    [Fact]
    public void ReusingPlayerSlotsAcrossWorldsRequiresFreshMatches()
    {
        using var kiln = new KilnHarness();
        using var sub = kiln.Run(() => GrappleTargets.Subscribe("x", "1", GrappleFacts.None, _ => GrappleDecision.Accept));
        kiln.Grapple.ConnectClient(Guest);
        kiln.Grapple.Role = ClientState.Menu;
        kiln.Grapple.Role = ClientState.Remote;
        kiln.Grapple.ServerMatches = true;
        Assert.Equal(GrappleDecision.Accept, kiln.Grapple.Offer(Host, Wolf));
        kiln.Grapple.Role = ClientState.Hosting;
        Assert.Equal(GrappleDecision.Original, kiln.Grapple.Offer(Guest, Wolf));
        Assert.Equal(GrappleDecision.Accept, kiln.Grapple.Offer(Host, Wolf));
        kiln.Grapple.Role = ClientState.Remote;
        Assert.Equal(GrappleDecision.Original, kiln.Grapple.Offer(Host, Wolf));
    }

    [Fact]
    public void LocalPlayerReassignmentDropsTheJoinedMatch()
    {
        using var kiln = new KilnHarness();
        kiln.Grapple.Role = ClientState.Remote;
        using var rule = kiln.Run(() => GrappleTargets.Subscribe("x", "1", GrappleFacts.None, _ => GrappleDecision.Accept));
        kiln.Grapple.ServerMatches = true;
        Assert.Equal(GrappleDecision.Accept, kiln.Grapple.Offer(Host, Wolf));
        kiln.Grapple.LocalPlayer = Guest;
        Assert.False(kiln.Grapple.ServerMatches);
        Assert.Equal(GrappleDecision.Original, kiln.Grapple.Offer(Guest, Wolf));
        kiln.Grapple.ServerMatches = true;
        Assert.Equal(GrappleDecision.Accept, kiln.Grapple.Offer(Guest, Wolf));
    }

    [Fact]
    public void ALinkThatIsOffRefusesSubscribing()
    {
        using var kiln = new KilnHarness();
        kiln.Grapple.Linked = false;
        Assert.False(kiln.Run(() => GrappleTargets.Available));
        Assert.Throws<KilnUnavailableException>(() =>
            kiln.Run(() => GrappleTargets.Subscribe("wolves", "1", GrappleFacts.None, _ => GrappleDecision.Accept)));
    }

    [Fact]
    public void OnlyAPlayerCanDeclareAGrappleMatch()
    {
        using var kiln = new KilnHarness();
        Assert.Throws<ArgumentException>(() => kiln.Grapple.ConnectClient(new EntityId(1024)));
        Assert.Throws<ArgumentException>(() => kiln.Grapple.ConnectClient(EntityId.None));
    }

    [Fact]
    public void GrappleCapabilitiesFollowTheScriptedLink()
    {
        using var kiln = new KilnHarness();
        Assert.True(kiln.Run(() => Capabilities.Is(GrappleTargets.EligibilityCapability)));
        kiln.Grapple.Linked = false;
        Assert.False(kiln.Run(() => Capabilities.Is(GrappleTargets.EligibilityCapability)));
        Assert.False(kiln.Run(() => Capabilities.Is(GrappleTargets.FlyingEnemyCapability)));
        kiln.Grapple.Linked = true;
        Assert.True(kiln.Run(() => Capabilities.Is(GrappleTargets.FlyingEnemyCapability)));
    }

    [Fact]
    public void ADisposedHarnessCannotOfferCandidatesToTheNextHarness()
    {
        var first = new KilnHarness();
        var stale = first.Grapple;
        first.Dispose();
        using var second = new KilnHarness();
        using var sub = second.Run(() => GrappleTargets.Subscribe("x", "1", GrappleFacts.None, _ => GrappleDecision.Accept));
        Assert.Throws<ObjectDisposedException>(() => stale.Offer(Host, Wolf));
        Assert.Equal(0, second.Grapple.Offers);
    }

    [Fact]
    public void AFreshHarnessStartsWithoutTheLastOnesSubscriptions()
    {
        using (var first = new KilnHarness())
        {
            first.Run(() => GrappleTargets.Subscribe("wolves", "1", GrappleFacts.None, _ => GrappleDecision.Reject));
            Assert.Equal(GrappleDecision.Reject, first.Grapple.Offer(Host, Wolf, original: true));
        }
        using var second = new KilnHarness();
        Assert.Equal(GrappleDecision.Original, second.Grapple.Offer(Host, Wolf, original: true));
        Assert.Equal(1, second.Grapple.Offers);
        // the same id can be subscribed again
        using var sub = second.Run(() => GrappleTargets.Subscribe("wolves", "1", GrappleFacts.None, _ => GrappleDecision.Accept));
        Assert.Equal(GrappleDecision.Accept, second.Grapple.Offer(Host, Wolf));
    }
}
