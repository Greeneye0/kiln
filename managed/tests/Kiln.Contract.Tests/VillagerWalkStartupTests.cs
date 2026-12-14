// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class VillagerWalkStartupTests
{
    [Fact]
    public void The_first_service_tick_publishes_both_walk_rows_without_a_creature_call()
    {
        var kiln = new IsolatedKiln(["Kiln.Creatures"]);
        kiln.Step();
        foreach (var name in new[] { "villagers.walk", "villagers.walk.fighting" })
        {
            var row = kiln.Row(name);
            Assert.Equal("Unavailable", row.State);
            Assert.NotEqual("Unknown", row.Reason);
            Assert.NotEmpty(row.Text);
        }
    }
}
