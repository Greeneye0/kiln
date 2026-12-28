// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Network.Tests;

/// <summary>What a refused player reads when the building-material ids differ.</summary>
public class WorldTablesGateTests
{
    private static readonly List<(int Id, string Guid, string Label)> Server =
    [
        (213, "041e7974e9d05097", "brick-first (mod first)"),
        (214, "0bc0dd6153c25d22", "brick-a (mod a)"),
    ];

    [Fact]
    public void NamesAMovedId() =>
        Assert.Contains("brick-a (mod a) is id 214 here and 213 on your game", WorldTablesGate.Describe(Server, "213=0bc0dd6153c25d22"));

    [Fact]
    public void NamesWhatTheClientLacks()
    {
        var text = WorldTablesGate.Describe(Server, "214=0bc0dd6153c25d22");
        Assert.Contains("you don't have brick-first (mod first)", text);
        Assert.DoesNotContain("brick-a", text);
    }

    [Fact]
    public void NamesWhatOnlyTheClientHas() =>
        Assert.Contains("your game has material ffff (id 215), and this server doesn't",
            WorldTablesGate.Describe(Server, "213=041e7974e9d05097,214=0bc0dd6153c25d22,215=ffff"));

    [Fact]
    public void ANoKilnClientLacksAll()
    {
        var text = WorldTablesGate.Describe(Server, "");
        Assert.StartsWith("This server's building and terrain materials don't match your game's:", text);
        Assert.Contains("you don't have brick-first", text);
        Assert.Contains("you don't have brick-a", text);
    }

    // dev.29: the custom material pools by name, when the client sent its own (an older peer sends none).
    private const string SameIds = "213=041e7974e9d05097,214=0bc0dd6153c25d22";
    private static readonly Dictionary<string, string> ServerPools = new() { ["mp-fixture:four"] = "aaaa", ["mp-fixture:roof"] = "bbbb" };

    [Fact]
    public void NamesAPoolTheClientLacks() =>
        Assert.Contains("you don't have the material pool mp-fixture:four (mod mp-fixture is missing, another version, or your Kiln refused the pool",
            WorldTablesGate.Describe(Server, SameIds, ServerPools, "mp-fixture:roof=bbbb"));

    [Fact]
    public void NamesAPoolThatDiffers()
    {
        var text = WorldTablesGate.Describe(Server, SameIds, ServerPools, "mp-fixture:four=cccc,mp-fixture:roof=bbbb");
        Assert.Contains("the material pool mp-fixture:four differs between this server and your game (another version of mod mp-fixture", text);
        Assert.DoesNotContain("mp-fixture:roof", text);
        Assert.DoesNotContain("the lists differ", text);
    }

    [Fact]
    public void NamesAPoolOnlyTheClientHas() =>
        Assert.Contains("your game has the material pool old-mod:walls, and this server doesn't (another version of mod old-mod, or a pool your game kept",
            WorldTablesGate.Describe(Server, SameIds, ServerPools, "mp-fixture:four=aaaa,mp-fixture:roof=bbbb,old-mod:walls=dddd"));

    [Fact]
    public void AnOlderPeerKeepsTodaysText()
    {
        var text = WorldTablesGate.Describe(Server, SameIds, ServerPools, null);
        Assert.Equal(WorldTablesGate.Describe(Server, SameIds), text);
        Assert.Contains("the lists differ", text);
    }

    [Fact]
    public void ACurrentPeerWithoutPoolsStillNamesTheServersMissingPools()
    {
        var properties = WorldTablesGate.Properties(); // no native worldtables service in this test
        Assert.True(properties.ContainsKey(WorldTablesGate.KeyPools));
        Assert.Equal("", properties[WorldTablesGate.KeyPools]);
        Assert.Contains("you don't have the material pool mp-fixture:four",
            WorldTablesGate.Describe(Server, SameIds, ServerPools, properties[WorldTablesGate.KeyPools]));
    }

    [Fact]
    public void APoolDigestFollowsOrderRoofAndBinding()
    {
        var g = "d484d837-f2d9-5cef-a617-196245f5db4c";
        var one = WorldTablesGate.PoolDigest(g, false, [1u, 2u], []);
        Assert.Equal(one, WorldTablesGate.PoolDigest(g, false, [1u, 2u], []));
        Assert.NotEqual(one, WorldTablesGate.PoolDigest(g, false, [2u, 1u], []));
        Assert.NotEqual(one, WorldTablesGate.PoolDigest(g, true, [1u, 2u], []));
        Assert.NotEqual(one, WorldTablesGate.PoolDigest(g, false, [1u, 2u], ["41a460a5-d463-5c2d-bf26-1a072d6e84b1"]));
        // the lab runner (mods/tests/material-pools-test/run.py) computes the same digest for an old client's pools
        Assert.Equal("1eb0229c3b458816", WorldTablesGate.PoolDigest(g, false, [1u, 2u], ["41a460a5-d463-5c2d-bf26-1a072d6e84b1"]));
    }

    // kiln#507: materials kept for the server's next start. The player's own game is fine: the server has to start again.
    private static readonly WorldTablesGate.Waiting New = new("05aa", null, "moss (mod pack)", "pack");
    private const string Restart = "This server has new building or terrain materials from pack that come in when it starts again. The server needs one more restart";

    [Fact]
    public void SaysThatTheServerNeedsARestartWhenWhatWaitsExplainsIt()
    {
        // the new one's GUID sorts between the server's, so it also moves brick-a's id: the restart settles both
        Assert.Equal(Restart + "; restarting your game doesn't help.",
            WorldTablesGate.Describe(Server, "213=041e7974e9d05097,214=05aa,215=0bc0dd6153c25d22", null, null, [New]));
        Assert.Equal(Restart + "; restarting your game doesn't help.", WorldTablesGate.Describe([], "213=05aa", new Dictionary<string, string>(), "", [New]));
    }

    [Theory]
    [InlineData("213=0bc0dd6153c25d22")]
    [InlineData("213=041e7974e9d05097,214=0bc0dd6153c25d22,215=ffff")]
    [InlineData("")]
    [InlineData(null)]
    public void WhatWaitsAndExplainsNothingChangesNoText(string? ids)
    {
        var today = WorldTablesGate.Describe(Server, ids, ServerPools, "mp-fixture:four=aaaa");
        Assert.StartsWith("This server's building and terrain materials don't match your game's: ", today);
        Assert.EndsWith(". Join with the same mods, and restart if you just changed them.", today);
        Assert.Equal(today, WorldTablesGate.Describe(Server, ids, ServerPools, "mp-fixture:four=aaaa", [New]));
        Assert.Equal(today, WorldTablesGate.Describe(Server, ids, ServerPools, "mp-fixture:four=aaaa", []));
    }

    [Fact]
    public void NamesWhatTheRestartDoesNotSettleAfterIt()
    {
        var other = new WorldTablesGate.Waiting("06bb", null, "clay (mod pack)", "pack");
        Assert.Equal(Restart + ". Apart from that: This server's building and terrain materials don't match your game's: " +
            "your game has material ffff (id 216), and this server doesn't; you don't have clay (mod pack). " +
            "Join with the same mods, and restart if you just changed them.",
            WorldTablesGate.Describe(Server, "213=041e7974e9d05097,214=0bc0dd6153c25d22,215=05aa,216=ffff", null, null, [New, other]));
        // a new terrain material (below 128) moves no building material
        Assert.Contains("brick-a (mod a) is id 214 here and 215 on your game",
            WorldTablesGate.Describe(Server, "20=05aa,213=041e7974e9d05097,215=0bc0dd6153c25d22", null, null, [New]));
    }

    [Fact]
    public void ACutListNeverSaysThatTheGameIsFine()
    {
        Assert.Equal(Restart + ".", WorldTablesGate.Describe(Server, "213=05aa,214=041e7974e9d05097,+", null, null, [New]));
        Assert.Equal(Restart + ".", WorldTablesGate.Describe([], "213=05aa", new Dictionary<string, string>(), "+", [New]));
        // an older client says nothing of its pools
        Assert.Equal(Restart + ".", WorldTablesGate.Describe([], "213=05aa", ServerPools, null, [New]));
    }

    [Theory]
    [InlineData("mp-fixture:four=aaaa,mp-fixture:roof=bbbb,pack:walls=dddd", "pack:walls", "pack")]  // new
    [InlineData("mp-fixture:four=cccc,mp-fixture:roof=bbbb", "mp-fixture:four", "mp-fixture")]       // changed
    public void SaysItForAWaitingPoolToo(string client, string pool, string mod) =>
        Assert.Equal($"This server has new building material choices from {mod} that come in when it starts again. The server needs one more restart.",
            WorldTablesGate.Describe(Server, SameIds, ServerPools, client, [new("", pool, $"the material pool {pool}", mod)]));

    [Fact]
    public void TheServersLogLineCountsWhatWaits()
    {
        var pool = new WorldTablesGate.Waiting("", "deco:walls", "the material pool deco:walls", "deco");
        Assert.Equal("restart needed: 1 new material (from pack) waits for the server's next start; until then nobody with these mods can join",
            WorldTablesGate.RestartLine([New], true));
        Assert.Equal("restart needed: 2 new materials and 1 new or changed material pool (from deco, pack) wait for the server's next start",
            WorldTablesGate.RestartLine([New, New with { Guid = "06bb" }, pool], false));
    }

    [Fact]
    public void TheServersLogLineComesOnceAndAgainWhenTheNumberChanges()
    {
        int Said(int count, int looks) => Enumerable.Range(0, looks).Count(_ => WorldTablesGate.RestartLineDue(count));
        Assert.Equal(0, Said(0, 10));
        Assert.Equal(0, Said(1, 3) + Said(2, 3));  // mods still define theirs
        Assert.Equal(1, Said(3, 50));
        Assert.Equal(1, Said(4, 50));
        Assert.Equal(0, Said(0, 10));
    }
}
