// SPDX-License-Identifier: MIT
using System.Text.Json;
using Kiln.Registry;
using Xunit;

namespace Kiln.RegistryTests;

[CollectionDefinition("kiln.registry gameFunctions", DisableParallelization = true)]
public sealed class GameFunctionsRegistryCollection;

[Collection("kiln.registry gameFunctions")]
public sealed unsafe class GameFunctionsRegistryTests : IDisposable
{
    private sealed class FakeBackend : GameFunctionsView.IBackend
    {
        public readonly List<GameFunctionsView.EntryRaw> Entries = [];
        public string? Report;

        public int Count() => Entries.Count;

        public bool TryAt(uint index, out GameFunctionsView.EntryRaw entry)
        {
            if (index >= (uint)Entries.Count) { entry = default; return false; }
            entry = Entries[(int)index];
            return true;
        }

        public bool TryFind(string id, out GameFunctionsView.EntryRaw entry)
        {
            foreach (var e in Entries)
            {
                if (e.Id == id) { entry = e; return true; }
            }
            entry = default;
            return false;
        }

        public string? ReportJson() => Report;
    }

    public GameFunctionsRegistryTests() => GameFunctionsView.Override = null;

    public void Dispose() => GameFunctionsView.Override = null;

    [Fact]
    public void NativeStructSizesMatchKilnGateFunctionsAbi()
    {
        Assert.Equal(416, sizeof(GameFunctionsView.NativeInfo));
        Assert.Equal(152, sizeof(GameFunctionsView.NativeTable));
    }

    [Fact]
    public void UnavailableWhenNoBackendInstalled()
    {
        Assert.False(Registries.GameFunctions.Available);
        Assert.Empty(Registries.GameFunctions.All());
        Assert.Null(Registries.GameFunctions.Find("combat.applyDamage"));
        Assert.Empty(Registries.GameFunctions.Conflicts());
    }

    [Fact]
    public void AllAndFindExposeServiceAndAdvancedAndHideInternalEntries()
    {
        var fake = new FakeBackend();
        fake.Entries.Add(new GameFunctionsView.EntryRaw(
            "engine.internalLoop", "Internal Loop", Stability: 1, Side: 3, State: 2,
            Capability: "", SubscriberCount: 1, OverrideCount: 0, ConflictCount: 0));
        fake.Entries.Add(new GameFunctionsView.EntryRaw(
            "ui.gameUiFrame", "Game UI Frame", Stability: 2, Side: 2, State: 2,
            Capability: "ui.screens", SubscriberCount: 2, OverrideCount: 0, ConflictCount: 0));
        fake.Entries.Add(new GameFunctionsView.EntryRaw(
            "combat.applyDamage", "", Stability: 3, Side: 1, State: 1,
            Capability: "combat.damage", SubscriberCount: 3, OverrideCount: 2, ConflictCount: 1));
        fake.Entries.Add(new GameFunctionsView.EntryRaw(
            "world.missingFn", "Missing Fn", Stability: 3, Side: 1, State: 0,
            Capability: "world.sim", SubscriberCount: 0, OverrideCount: 0, ConflictCount: 0));
        GameFunctionsView.Override = fake;

        Assert.True(Registries.GameFunctions.Available);

        var all = Registries.GameFunctions.All();
        Assert.Equal(3, all.Count);
        Assert.DoesNotContain(all, f => f.Id == "engine.internalLoop");
        Assert.Null(Registries.GameFunctions.Find("engine.internalLoop"));

        var ui = Registries.GameFunctions.Find("ui.gameUiFrame");
        Assert.NotNull(ui);
        Assert.Equal("Game UI Frame", ui.DisplayName);
        Assert.Equal("service", ui.Stability);
        Assert.Equal("client", ui.Side);
        Assert.Equal("hooked", ui.State);
        Assert.Equal("ui.screens", ui.Capability);
        Assert.Equal(2, ui.SubscriberCount);
        Assert.True(ui.Available);

        var dmg = Registries.GameFunctions.Find("combat.applyDamage");
        Assert.NotNull(dmg);
        Assert.False(string.IsNullOrWhiteSpace(dmg.DisplayName));
        Assert.Equal("advanced", dmg.Stability);
        Assert.Equal("server", dmg.Side);
        Assert.Equal("resolved", dmg.State);
        Assert.Equal(2, dmg.OverrideCount);
        Assert.Equal(1, dmg.ConflictCount);
        Assert.True(dmg.Available);

        var missing = Registries.GameFunctions.Find("world.missingFn");
        Assert.NotNull(missing);
        Assert.Equal("unresolved", missing.State);
        Assert.False(missing.Available);
    }

    [Fact]
    public void PublicTypesNeverExposeAddressesRvasOrSigdbSymbols()
    {
        var forbidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Address", "Rva", "Symbol", "Pointer", "Offset" };
        foreach (var type in new[] { typeof(GameFunctionStatus), typeof(GameFunctionConflictInfo) })
        {
            foreach (var prop in type.GetProperties())
                Assert.DoesNotContain(prop.Name, forbidden);
        }

        var fake = new FakeBackend();
        fake.Entries.Add(new GameFunctionsView.EntryRaw(
            "combat.applyDamage", "Apply Damage", Stability: 3, Side: 1, State: 2,
            Capability: "combat.damage", SubscriberCount: 2, OverrideCount: 2, ConflictCount: 1));
        fake.Entries.Add(new GameFunctionsView.EntryRaw(
            "engine.secretInternal", "Secret Internal", Stability: 1, Side: 1, State: 2,
            Capability: "", SubscriberCount: 2, OverrideCount: 2, ConflictCount: 1));
        fake.Report = JsonSerializer.Serialize(new
        {
            format = 1,
            counts = new { registered = 2, conflicts = 2 },
            functions = Array.Empty<object>(),
            conflicts = new object[]
            {
                new
                {
                    function = "combat.applyDamage",
                    displayName = "Apply Damage",
                    symbol = "combat/SecretSigdbSymbol",
                    kind = "override",
                    winner = "mod:beta",
                    winnerLabel = "combat/SecretSigdbSymbol",
                    losers = new[] { new { owner = "mod:alpha", label = "0xDEADBEEF" } },
                },
                new
                {
                    function = "engine.secretInternal",
                    displayName = "Secret Internal",
                    symbol = "engine/InternalSym",
                    kind = "override",
                    winner = "service:a",
                    losers = new[] { new { owner = "service:b", label = "b" } },
                },
            },
        });
        GameFunctionsView.Override = fake;

        var conflicts = Registries.GameFunctions.Conflicts();
        var c = Assert.Single(conflicts);
        Assert.Equal("combat.applyDamage", c.FunctionId);
        Assert.Equal("Apply Damage", c.DisplayName);
        Assert.Equal("mod:beta", c.Winner);
        Assert.Equal(["mod:alpha"], c.Losers);
        Assert.Contains("Apply Damage", c.Summary);
        Assert.Contains("mod:beta", c.Summary);
        Assert.Contains("mod:alpha", c.Summary);

        var serialized = JsonSerializer.Serialize(conflicts);
        Assert.DoesNotContain("SecretSigdbSymbol", serialized);
        Assert.DoesNotContain("DEADBEEF", serialized);
        Assert.DoesNotContain("secretInternal", serialized);
    }

    [Fact]
    public void ConflictsHandlesMalformedTruncatedAndEmptyWinnerJsonGracefully()
    {
        var fake = new FakeBackend();
        GameFunctionsView.Override = fake;

        foreach (var bad in new[] { "", "{", "{\"conflicts\": \"not-an-array\"}", "{\"conflicts\": [{\"function\": \"combat.hit\", \"winner\": \"\", \"losers\": [\"mod:a\"]}, {\"function\": \"engine.hidden\", \"stability\": \"internal\", \"winner\": \"mod:b\", \"losers\": [\"mod:a\"]}]}" })
        {
            fake.Report = bad;
            Assert.Empty(Registries.GameFunctions.Conflicts());
        }
    }
}
