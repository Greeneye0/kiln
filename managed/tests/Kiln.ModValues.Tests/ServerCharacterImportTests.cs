// SPDX-License-Identifier: MIT
using System.Text.Json;
using Kiln;
using Xunit;

namespace ModValuesTests;

public sealed class ServerCharacterImportTests
{
    [Fact]
    public void OldHellosRemainUnchangedAndFreshAndResumedHellosSkipTheSidecar()
    {
        var info = ModValuesWire.Info<ModValuesWire.Hello>();
        var hello = new ModValuesWire.Hello("a", "b", "c", ModValuesWire.Ready, 20, 10);
        var json = JsonSerializer.Serialize(hello, info);
        Assert.Equal("""{"nonce":"a","world":"b","character":"c","status":"ready","maxStateBytes":20,"partBytes":10}""", json);
        Assert.Null(JsonSerializer.Deserialize(json, info)!.ImportMods);
        Assert.Null(ServerModData.OfferMods(new(PartMode.Keep)));
        foreach (var rule in new PartRule?[] { null, new(PartMode.Reset) })
        {
            var restricted = hello with { ImportMods = ServerModData.OfferMods(rule) };
            Assert.Empty(JsonSerializer.Deserialize(JsonSerializer.Serialize(restricted, info), info)!.ImportMods!);
        }
    }

    [Fact]
    public void ProfileFiltersEvenALegacyClientsUnrestrictedOffer()
    {
        var profile = new PartRule(PartMode.Set, JsonSerializer.SerializeToElement(new { fish = "keep", hunt = "reset", mine = new { xp = 42 } }));
        Assert.Equal(["fish"], ServerModData.OfferMods(profile));
        static List<OfferEntry> Local() => new[] { "fish", "hunt", "mine", "build" }
            .Select(mod => new OfferEntry(mod + ":xp", 100, ModValueKind.Experience, 0, 1, 1)).ToList();
        Assert.Equal(4, ModValuesStream.FilterOffer(Local(), null));
        Assert.Equal(4, ModValuesStream.FilterOffer(Local(), new(PartMode.Reset)));
        Assert.Equal(0, ModValuesStream.FilterOffer(Local(), new(PartMode.Keep)));
        var entries = Local();
        Assert.Equal(3, ModValuesStream.FilterOffer(entries, profile));
        Assert.Equal("fish:xp", Assert.Single(entries).Key);
    }
}
