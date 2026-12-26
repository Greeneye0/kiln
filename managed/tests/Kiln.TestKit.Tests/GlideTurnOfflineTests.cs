// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class GlideTurnOfflineTests
{
    [Fact]
    public void TurnPresetsWorkOfflineAndNeitherHookIsAdvertised()
    {
        using var kiln = new KilnHarness();
        var rules = new PlayerRules { GlideTurn = new() { FactorWhileBack = 3, DiveOnHeldForward = true } };
        Assert.Equal(rules, PlayerRules.FromJson(rules.ToJson()));
        Assert.Null(kiln.Run(Rules.Status));
        foreach (var name in new[] { "rules.glide_turn", "rules.glide_dive" })
        {
            Assert.False(kiln.Capabilities.Is(name));
            Assert.Equal(CoverageKind.Unavailable, Assert.Single(Coverage.All, r => r.Capabilities.Contains(name)).Kind);
        }
    }
}
