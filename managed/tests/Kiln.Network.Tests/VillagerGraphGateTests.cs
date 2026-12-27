// SPDX-License-Identifier: MIT
// The villager graph's join check (VillagerGraphGate): the same hash passes; a server with the merge refuses a client without it or
// with another one, with the difference in words; a server without it lets a client with it in.
using Kiln;
using Xunit;

namespace Kiln.Network.Tests;

public sealed class VillagerGraphGateTests
{
    private const string Game = VillagerGraphGate.GameHash;

    [Fact]
    public void TheSameGraphPasses()
    {
        Assert.Null(VillagerGraphGate.Describe("879f3c947c7cb635", "879f3c947c7cb635"));
        Assert.Null(VillagerGraphGate.Describe(Game, Game));
    }

    [Fact]
    public void AClientWithoutTheMovesIsRefused()
    {
        var text = VillagerGraphGate.Describe("879f3c947c7cb635", Game);
        Assert.Contains("the server's villagers fight with the player's moves, yours have the game's own", text);
        Assert.Contains("Join with the same mods", text);
    }

    [Fact]
    public void AClientWithMovesIsLetOntoAServerWithoutVillagerCombat()
    {
        // the server never sends a villager a combat state id, and the villager's own states are the same bytes in both graphs: a
        // player who has a villager combat mod for his own worlds is not kept off a server without one
        Assert.Null(VillagerGraphGate.Describe(Game, "879f3c947c7cb635"));
        Assert.Contains("villager combat's moves", VillagerGraphGate.Note(Game, "879f3c947c7cb635"));
        Assert.Null(VillagerGraphGate.Note(Game, Game));
        Assert.Null(VillagerGraphGate.Note("879f3c947c7cb635", "879f3c947c7cb635"));
        Assert.Null(VillagerGraphGate.Note("879f3c947c7cb635", Game));
    }

    [Fact]
    public void OnlyTheMatchingOlderGraphIsAcceptedInEitherDirection()
    {
        const string old = "123456780000abcd", current = "123456780000abce", other = "9876543210abcdef";
        var outgoing = VillagerGraphGate.Properties(current, old);
        // The previous server compares only the original HELLO key.
        Assert.Null(VillagerGraphGate.Describe(old, outgoing[VillagerGraphGate.KeyHash]));
        Assert.NotNull(VillagerGraphGate.Describe(other, outgoing[VillagerGraphGate.KeyHash]));
        var previous = new Dictionary<string, string> { [VillagerGraphGate.KeyHash] = old };
        foreach (var version in new[] { "0.2.0-dev.33.33", "0.2.0-dev.33.34", "0.2.0-dev.33.35", "0.2.0-dev.33.36" })
        {
            Assert.Null(VillagerGraphGate.Compare(current, old, previous, version));
            Assert.NotNull(VillagerGraphGate.Compare(current, other, previous, version));
            Assert.NotNull(VillagerGraphGate.Compare(current, Game, previous, version));
        }
        Assert.NotNull(VillagerGraphGate.Compare(current, old, previous, "1.0.0"));
        Assert.Null(VillagerGraphGate.Compare(current, old, outgoing, "1.0.0"));
        outgoing[VillagerGraphGate.FullHash] = other;
        Assert.NotNull(VillagerGraphGate.Compare(current, old, outgoing, "1.0.0"));
        Assert.NotNull(VillagerGraphGate.Compare(current, old, outgoing, "0.2.0-dev.33.36"));
        outgoing[VillagerGraphGate.FullHash] = "broken";
        Assert.NotNull(VillagerGraphGate.Compare(current, old, outgoing, "1.0.0"));
        Assert.Single(VillagerGraphGate.Properties(Game, Game));
    }

    [Fact]
    public void CombatCraftersNeedTheSameConvertedResources()
    {
        const string full = "0000000000000001", prior = "0000000000000002", rigs = "0000000000000003";
        var peer = VillagerGraphGate.Properties(full, prior, rigs);
        Assert.Null(VillagerGraphGate.Compare(full, prior, peer, "1.0.0", rigs));
        Assert.Contains("crafter", VillagerGraphGate.Compare(full, prior, peer, "1.0.0", prior));
        peer.Remove(VillagerGraphGate.Crafters);
        Assert.Contains("crafter", VillagerGraphGate.Compare(full, prior, peer, "1.0.0", rigs));
        Assert.Null(VillagerGraphGate.Compare(full, prior, peer, "1.0.0"));
    }

    [Fact]
    public void TwoMergesThatDifferAreRefused() =>
        Assert.Contains("yours have them merged differently", VillagerGraphGate.Describe("879f3c947c7cb635", "1111111111111111"));

    [Fact]
    public void AnOlderPeerCountsAsTheGamesOwn()
    {
        // no key in the handshake (an older Kiln, a client without Kiln) is the game's own graph; this side has no service in the tests
        Assert.Equal(Game, VillagerGraphGate.OwnHash());
        Assert.Null(VillagerGraphGate.Difference(new Dictionary<string, string>()));
        Assert.Null(VillagerGraphGate.Difference(new Dictionary<string, string> { [VillagerGraphGate.KeyHash] = "not a hash" }));
        // this side (no service: the game's own graph) lets a client with the moves in, and says so in the log
        Assert.Null(VillagerGraphGate.Difference(new Dictionary<string, string> { [VillagerGraphGate.KeyHash] = "879f3c947c7cb635" }));
        Assert.NotNull(VillagerGraphGate.Note(new Dictionary<string, string> { [VillagerGraphGate.KeyHash] = "879f3c947c7cb635" }));
        Assert.Null(VillagerGraphGate.Note(new Dictionary<string, string>()));
        Assert.Equal(Game, VillagerGraphGate.Properties()[VillagerGraphGate.KeyHash]);
    }

    [Fact]
    public void Mods_villager_states_change_the_hash_and_the_join_is_refused()
    {
        // the merge without and with a mod's state for villagers (native/services/playeranim/tests): two different graphs
        const string combatOnly = "5df66bcf97328fa8", withStates = "d1b2b3b5eec641e1";
        Assert.Null(VillagerGraphGate.Describe(withStates, withStates));
        foreach (var client in new[] { Game, combatOnly })
            Assert.Contains("or villager animations", VillagerGraphGate.Describe(withStates, client));
        Assert.Contains("yours have them merged differently", VillagerGraphGate.Describe(combatOnly, withStates));
        Assert.Contains("a mod's villager animations", VillagerGraphGate.Note(Game, withStates));
    }
}
