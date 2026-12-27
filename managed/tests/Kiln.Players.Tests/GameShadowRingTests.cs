// SPDX-License-Identifier: MIT
// kiln.skills keeps its last 256 shadow changes; GameShadow names the ones the ring dropped before a tick read them (more than
// 256 changes between two reads), which it cannot apply, instead of passing over them without a word.
using Xunit;

namespace Kiln.PlayerTests;

public sealed class GameShadowRingTests
{
    [Fact]
    public void Changes_the_ring_dropped_before_they_were_read_are_named()
    {
        Assert.Null(GameShadow.Lost(0, 1));       // the first change of the run
        Assert.Null(GameShadow.Lost(44, 45));     // the next one
        Assert.Equal((45ul, 300ul), GameShadow.Lost(44, 301));
        Assert.Equal((1ul, 43ul), GameShadow.Lost(0, 44));
    }
}
