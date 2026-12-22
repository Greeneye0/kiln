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
        listing.Output.Select(l => Regex.Match(l, @"\be-[0-9a-f]{8}\b").Value).Where(id => id.Length > 0).ToArray();

    [Fact]
    public void AnAdminListsAndDiscardsWaitingEntityData()
    {
        Waiting("statue-mod", 4, 10, 20);
        Waiting("sign-mod", 0, 30);
        var listing = Run("/instances entities");
        Assert.True(listing.Ok, listing.Error);
        var text = string.Join("\n", listing.Output);
        foreach (var part in new[] { "statue-mod:", "sign-mod:", "PropChest", "(10.0, 0.0, 0.0)", "[owner, title]", "missed 4 session(s)" })
            Assert.Contains(part, text);
        Assert.Equal(3, Ids(listing).Distinct().Count());

        var one = Run("/instances entities statue-mod");
        Assert.Equal(2, Ids(one).Length);
        Assert.DoesNotContain("sign-mod:", string.Join("\n", one.Output));

        var discard = Run($"/instances discard {Ids(one)[0]}");
        Assert.True(discard.Ok, discard.Error);
        Assert.Contains("statue-mod [owner, title]", discard.Output[0]);
        Assert.Equal(1, Store.Entities.UnresolvedFor("statue-mod"));
        Assert.False(Run($"/instances discard {Ids(one)[0]}").Ok);

        var all = Run("/instances discard entities statue-mod");
        Assert.True(all.Ok, all.Error);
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
        var last = Run("/instances entities statue-mod 3");
        Assert.Contains("page 3 of 3", last.Output[0]);
        Assert.Equal(5, Ids(last).Length);
        Assert.Empty(Ids(first).Intersect(Ids(last)));
        Assert.Contains("45 waiting for their entity (/instances entities)", string.Join("\n", Run("/instances").Output));
    }
}
