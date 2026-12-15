// SPDX-License-Identifier: MIT
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class LibraryReceiptBoundaryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWorldMatchAloneCannotConfirmAnOlderOrStagedReceipt(bool staged)
    {
        using var harness = new InstanceHarness();
        const string scope = "world/market";
        const string prior = """{"balance":100,"receipt":null}""";
        const string next = """{"balance":90,"receipt":"sale-42"}""";
        Store.GetBundleRaw(scope, "market").Keys["wallet"] = new WorldStore.Slot { Json = prior };
        harness.Save(41);
        Store.GetBundleRaw(scope, "market").Keys["wallet"].Json = next;
        if (staged) harness.StageOnly(42);
        // Simulate a world write with no matching confirmation. No provider is loaded on restart.
        Assert.Equal(staged ? DataMatch.Staged : DataMatch.Older, harness.Restart(42, new FakeInstanceWorld(), tick: false));
        Assert.Equal(staged ? next : prior, Store.FindBundle(scope)!.Keys["wallet"].Json);
        harness.Save(43);
        Assert.Equal(DataMatch.Exact, harness.Restart(43, new FakeInstanceWorld(), tick: false));
        // The envelope changed. Those bytes are still from before reconciliation. A purchase must remain closed.
        Assert.Equal(staged ? next : prior, Store.FindBundle(scope)!.Keys["wallet"].Json);
    }
}
