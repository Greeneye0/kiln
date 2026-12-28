// SPDX-License-Identifier: MIT
using Xunit;


namespace Kiln.SystemPagesTests;

public sealed class GameFunctionsUiModelTests
{
    private static string? Names(string id) => id switch
    {
        "alpha" => "Alpha Combat",
        "beta" => "Beta Balance",
        "gamma" => "Gamma Tweaks",
        _ => null,
    };

    [Fact]
    public void ConflictsModelReadsGameFunctionsOverrideConflicts()
    {
        const string json = """
        {
          "format": 1,
          "fields": [],
          "instance": [],
          "gameFunctions": {
            "format": 1,
            "counts": { "registered": 12, "resolved": 12, "hooked": 2, "subscribers": 3, "overrides": 2, "conflicts": 1, "calls": 50, "faults": 0 },
            "conflicts": [
              {
                "function": "combat.applyDamage",
                "displayName": "Apply Damage",
                "symbol": "game.combat.apply_damage",
                "kind": "override",
                "winner": "mod:beta",
                "winnerLabel": "beta-override",
                "losers": [
                  { "owner": "mod:alpha", "label": "alpha-override" },
                  "mod:gamma"
                ]
              },
              {
                "function": "world.tickWeather",
                "symbol": "game.world.tick_weather",
                "kind": "override",
                "winner": "mod:alpha",
                "losers": [
                  { "owner": "mod:beta", "label": "" }
                ]
              },
              {
                "function": "combat.noLoser",
                "displayName": "Single Override",
                "winner": "mod:alpha",
                "losers": []
              }
            ]
          }
        }
        """;

        var records = ConflictsModel.Read(json, Names)!;
        Assert.Equal(2, records.Count);

        var first = records[0];
        Assert.Equal("Game functions", first.Area);
        Assert.Equal("Apply Damage", first.Title);
        Assert.False(first.Live);
        Assert.Equal(["Alpha Combat", "Gamma Tweaks", "Beta Balance"], first.Changes.Select(c => c.Who));
        Assert.Equal(["mod:alpha", "mod:gamma", "mod:beta"], first.Changes.Select(c => c.WhoId));
        Assert.Equal([false, false, true], first.Changes.Select(c => c.Effective));
        Assert.Equal("Beta Balance", first.Winner?.Who);
        Assert.Contains("Beta Balance", first.Why, StringComparison.Ordinal);
        Assert.Equal("gameFunctions[combat.applyDamage]", first.Raw);
        Assert.DoesNotContain("game.combat.apply_damage", first.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("game.combat.apply_damage", first.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("game.combat.apply_damage", first.Raw, StringComparison.Ordinal);

        var second = records[1];
        Assert.Equal("Game functions", second.Area);
        Assert.Equal("Tick weather", second.Title);
        Assert.Equal(["Beta Balance", "Alpha Combat"], second.Changes.Select(c => c.Who));
        Assert.Equal("Alpha Combat", second.Winner?.Who);
        Assert.Equal("gameFunctions[world.tickWeather]", second.Raw);
    }

    [Fact]
    public void ConflictsModelHidesAddressesInGameFunctionDisplayNamesAndIgnoresMissingSection()
    {
        const string withAddress = """
        {
          "format": 1,
          "fields": [],
          "gameFunctions": {
            "conflicts": [
              {
                "function": "combat.hit",
                "displayName": "Combat Hit at 0x7ff6deadbeef",
                "symbol": "game.secret.symbol",
                "winner": "mod:beta",
                "losers": [{ "owner": "mod:alpha" }]
              }
            ]
          }
        }
        """;

        var rec = Assert.Single(ConflictsModel.Read(withAddress, Names)!);
        Assert.DoesNotContain("0x7ff6", rec.Title, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("game.secret.symbol", rec.Detail, StringComparison.Ordinal);

        const string older = """{ "format": 1, "fields": [], "instance": [] }""";
        Assert.Empty(ConflictsModel.Read(older, Names)!);

        const string emptyOwnerWithSymbolLabel = """
        {
          "format": 1,
          "fields": [],
          "gameFunctions": {
            "conflicts": [
              {
                "function": "combat.hit",
                "displayName": "Combat Hit",
                "winner": "mod:beta",
                "losers": [
                  { "owner": "", "label": "combat/SecretSigdbSymbol" },
                  { "owner": "mod:alpha", "label": "combat/OtherSymbol" }
                ]
              }
            ]
          }
        }
        """;
        var cleaned = Assert.Single(ConflictsModel.Read(emptyOwnerWithSymbolLabel, Names)!);
        Assert.Equal(["Alpha Combat", "Beta Balance"], cleaned.Changes.Select(c => c.Who));
        Assert.DoesNotContain("SecretSigdbSymbol", cleaned.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void HooksSummaryReadsOptionalGameFunctionsCountsAndTargetNames()
    {
        const string json = """
        {
          "targets": [
            { "gameFunction": "combat.applyDamage", "links": [ { "owner": "mod:alpha" }, { "owner": "mod:beta" } ] },
            { "gameFunction": "combat.applyDamage#postArmor", "links": [ { "owner": "kiln" } ] },
            { "gameFunction": "combat.applyDamage", "links": [ { "owner": "kiln" } ] },
            { "links": [ { "owner": "service:kiln-markers.dll" } ] }
          ],
          "foreign": [],
          "overlaps": [],
          "codePatches": { "total": 12 },
          "gameFunctions": {
            "format": 1,
            "counts": {
              "registered": 40,
              "resolved": 38,
              "hooked": 5,
              "subscribers": 9,
              "overrides": 2,
              "conflicts": 1,
              "faults": 0
            }
          }
        }
        """;

        var h = HooksSummary.Read(json, Names)!;
        Assert.Equal(4, h.Targets);
        Assert.Equal(5, h.Links);
        Assert.NotNull(h.GameFunctions);
        Assert.Equal(new GameFunctionsSummary(40, 38, 5, 9, 2, 1, 0), h.GameFunctions);
        Assert.Equal(["combat.applyDamage", "combat.applyDamage#postArmor"], h.TargetGameFunctions);
    }

    [Fact]
    public void HooksSummaryRemainsBackwardsCompatibleWhenGameFunctionsAbsent()
    {
        const string legacy = """
        {
          "targets": [ { "links": [ { "owner": "kiln" } ] } ],
          "foreign": [],
          "overlaps": [],
          "codePatches": { "total": 3 }
        }
        """;

        var h = HooksSummary.Read(legacy, Names)!;
        Assert.Null(h.GameFunctions);
        Assert.Empty(h.TargetGameFunctions);
    }
}
