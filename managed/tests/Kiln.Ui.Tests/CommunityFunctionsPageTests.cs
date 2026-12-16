// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.SystemPagesTests;

public sealed class CommunityFunctionsPageTests
{
    private static string? Name(string id) => id switch { "discount" => "Loyalty", "gift" => "Free samples", _ => null };

    [Fact]
    public void Live_overrides_are_visible_when_there_is_no_native_report()
    {
        var rows = new CommunityFunction[]
        {
            new("orchard:api.harvest", "hooked", 5, ["discount", "gift", "discount", "gift"]),
            new("orchard:api.inspect", "hooked", 1, ["gift"]),
            new("orchard:api.buy", "hooked", 2, ["discount", "discount"]),
            new("orchard:api.sell", "resolved", 0, [])
        };
        var conflict = Assert.Single(ConflictsModel.Read(null, Name, rows)!);
        Assert.Equal("gameFunctions[orchard:api.harvest]", conflict.Raw);
        Assert.Equal("orchard:api.harvest", conflict.Title);
        Assert.Equal(["Loyalty", "Free samples"], conflict.Changes.Select(c => c.Who));
        Assert.Equal("mod:gift", conflict.Winner?.WhoId);
        Assert.Null(ConflictsModel.Read(null, Name, []));
        Assert.Empty(ConflictsModel.Read(null, Name, rows[1..])!);
    }

    [Fact]
    public void A_new_snapshot_drops_a_retired_library_and_keeps_builtins()
    {
        const string native = """
            {"gameFunctions":{"conflicts":[{"function":"game.time","winner":"mod:alpha","losers":["mod:beta"]}]}}
            """;
        CommunityFunction[] snapshot = [new("orchard:api.harvest", "hooked", 2, ["gift", "discount"])];
        var both = ConflictsModel.Read(native, Name, snapshot)!;
        Assert.Equal(["gameFunctions[game.time]", "gameFunctions[orchard:api.harvest]"], both.Select(r => r.Raw));
        Assert.Equal("Loyalty", both[1].Winner?.Who);
        Assert.Equal("gameFunctions[game.time]", Assert.Single(ConflictsModel.Read(native, Name, [])!).Raw);
        Assert.Equal("gameFunctions[orchard:api.harvest]", Assert.Single(ConflictsModel.Read("{", Name, snapshot)!).Raw);
    }

    [Fact]
    public void A_large_library_obeys_the_same_record_bound_as_native_overrides()
    {
        var rows = Enumerable.Range(0, ConflictsModel.MaxRecords + 25).Select(i =>
            new CommunityFunction($"orchard:api.harvest{i}", "hooked", 3, ["gift", "discount"])).ToArray();
        Assert.Equal(ConflictsModel.MaxRecords, ConflictsModel.Read("{}", Name, rows)!.Count);
    }
}
