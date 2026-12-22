// SPDX-License-Identifier: MIT
// /instances for the entity data that waits: an admin lists it (mod, template, place, keys, sessions missed) and discards a
// record or all of one mod's.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class EntityWaitingCommandTests : IDisposable
{
    private static readonly Guid Chest = Guid.Parse("00000002-0000-0000-0000-000000000002");
    private readonly InstanceHarness _h = new();

    public EntityWaitingCommandTests()
    {
        _ = typeof(Commands).Assembly;
        Commands.Unregister(InstanceCommand.Name);
        InstanceCommand.ResetForTests();
        Assert.True(InstanceCommand.TryRegister(final: true));
    }

    public void Dispose() => _h.Dispose();

    private static void Waiting(string mod, int missed, params double[] at) => Store.Entities.Absorb(mod, JsonNode.Parse(
        "{\"entities\":[" + string.Join(",", at.Select(x =>
            $"{{\"template\":\"{Chest}\",\"name\":\"PropChest\",\"pos\":[{x},0,0],\"missed\":{missed},\"keys\":{{\"owner\":1,\"title\":2}}}}")) +
        "]}")!.AsObject());

    private static CommandResult Run(string line) => Commands.Execute(CommandSource.Console, line);

    private static string[] Ids(CommandResult listing) =>
        listing.Output.Select(l => Regex.Match(l, @"\be-[0-9a-f]{16}\b").Value).Where(id => id.Length > 0).ToArray();

    [Fact]
    public void AnAdminListsAndDiscardsWaitingEntityData()
    {
        Waiting("statue-mod", 4, 10, 20);
        Waiting("sign-mod", 0, 30);
        var listing = Run("/instances entities");
        Assert.True(listing.Ok, listing.Error);
        var text = string.Join("\n", listing.Output);
        foreach (var part in new[] { "statue-mod:", "sign-mod:", "PropChest", "(10.0, 0.0, 0.0)", "[owner, title]", "not found in the last 4 sessions", "not found yet since the last start",
                     "3 records waiting", "page 1 of 1", "/instances discard <record>", "/instances discard entities <mod>", "cannot be undone" })
            Assert.Contains(part, text);
        Assert.Equal(3, Ids(listing).Distinct().Count());

        var one = Run("/instances entities statue-mod");
        Assert.Equal(2, Ids(one).Length);
        Assert.DoesNotContain("sign-mod:", string.Join("\n", one.Output));

        var discard = Run($"/instances discard {Ids(one)[0]}");
        Assert.True(discard.Ok, discard.Error);
        Assert.Contains("statue-mod [owner, title]", discard.Output[0]);
        Assert.Contains("cannot be undone", discard.Output[0]);
        Assert.Equal(1, Store.Entities.UnresolvedFor("statue-mod"));
        Assert.False(Run($"/instances discard {Ids(one)[0]}").Ok);

        var all = Run("/instances discard entities statue-mod");
        Assert.True(all.Ok, all.Error);
        Assert.Contains("deleted 1 record of statue-mod", all.Output[0]);
        Assert.Contains("cannot be undone", all.Output[0]);
        Assert.Equal(0, Store.Entities.UnresolvedFor("statue-mod"));
        Assert.Equal(1, Store.Entities.UnresolvedFor("sign-mod"));
        Assert.Equal(1, Store.Entities.UnresolvedCount);
        Assert.False(Run("/instances discard entities nobody").Ok);
        Assert.True(Commands.Execute(CommandSource.ForSteamId(76561198000000001, "Guest"), "/instances discard entities sign-mod").Denied);
    }

    [Fact]
    public void ALongListingComesInPages()
    {
        Waiting("statue-mod", 1, Enumerable.Range(1, 45).Select(i => (double)i).ToArray());
        var first = Run("/instances entities");
        Assert.Contains("page 1 of 3", first.Output[0]);
        Assert.Equal(20, Ids(first).Length);
        Assert.Contains("next page: /instances entities 2", first.Output);
        Assert.Contains("next page: /instances entities statue-mod 3", Run("/instances entities statue-mod 2").Output);
        var last = Run("/instances entities statue-mod 3");
        Assert.Contains("page 3 of 3", last.Output[0]);
        Assert.Equal(5, Ids(last).Length);
        Assert.DoesNotContain(last.Output, l => l.StartsWith("next page", StringComparison.Ordinal));
        Assert.Empty(Ids(first).Intersect(Ids(last)));
        Assert.Contains("45 records waiting for their entity (/instances entities)", string.Join("\n", Run("/instances").Output));
        Assert.Contains("deleted 45 records of statue-mod", Run("/instances discard entities statue-mod").Output[0]);
    }

    [Fact]
    public void TwoRecordsOfOnePlaceHaveNamesOfTheirOwn()
    {
        Waiting("statue-mod", 5, 10);  // what stood there once
        Waiting("statue-mod", 0, 10);  // and what stands there now
        var ids = Ids(Run("/instances entities"));
        Assert.Equal(2, ids.Distinct().Count());
        var old = Store.Entities.Waiting.Single(r => r.Missed == 5);
        Assert.True(Run($"/instances discard {EntityTable.RecordId(old)}").Ok);
        Assert.Equal(0, Assert.Single(Store.Entities.Waiting).Missed);
    }
}
