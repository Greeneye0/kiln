// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln;

public sealed class ServerCharacterSkillTests
{
    [Fact]
    public void PreflightChecksTheCompletedTreeAndUsesTheGamesCost()
    {
        var levels = new Dictionary<uint, byte> { [1] = 2, [2] = 0, [3] = 1 };
        var reported = Progression.ServerCharacterSkillCost(levels, steps =>
        {
            Assert.Equal([1u, 1u, 3u], steps.Select(s => s.Node));
            Assert.All(steps, s => Assert.Equal(1u, s.Op));
            return [new() { Ok = 1 }, new() { Ok = 1 }, new() { Ok = 1, Connected = 1, Spent = 6 }];
        });
        Assert.Equal(6, reported);
    }

    [Fact]
    public void RejectsDisconnectedOrUnrepresentableBuildsBeforeLogin()
    {
        var levels = new Dictionary<uint, byte> { [1] = 1 };
        Assert.Throws<InvalidDataException>(() =>
            Progression.ServerCharacterSkillCost(levels, _ => [new() { Ok = 1, Connected = 0 }]));
        Assert.Throws<NotSupportedException>(() =>
            Progression.ServerCharacterSkillCost(levels, _ => [new() { Ok = 0 }]));
        Assert.Equal(0, Progression.ServerCharacterSkillCost(new Dictionary<uint, byte> { [1] = 0 },
            _ => throw new Exception("All nodes are inactive.")));
    }
}
