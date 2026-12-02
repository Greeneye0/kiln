// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.PlayerAnimTests;

public sealed class LocomotionLayerTests
{
    [Fact]
    public void ReplacesAndRestoresEachFieldIndependently()
    {
        var layer = new LocomotionLayer();
        Assert.Equal(new LocomotionStates(10, 11), layer.Apply(new(1, 2), new(10, 11)));
        Assert.Equal(new LocomotionStates(12, 11), layer.Apply(new(10, 11), new(12, 11)));
        Assert.Equal(new LocomotionStates(4, 2), layer.Apply(new(4, 11), default));
    }

    [Fact]
    public void RestoresTheMostRecentNativeValue()
    {
        var layer = new LocomotionLayer();
        Assert.Equal(new LocomotionStates(10, 2), layer.Apply(new(1, 2), new(10, null)));
        Assert.Equal(new LocomotionStates(10, 3), layer.Apply(new(4, 3), new(10, null)));
        Assert.Equal(new LocomotionStates(4, 3), layer.Apply(new(10, 3), default));
    }
}
