// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.SystemsTests;

// Each world session cached every wrapped program's descriptor lists (up to 8 x 64 names and two lookups), and nothing
// dropped those of a session that had ended: a client that joins or hosts many worlds in one game kept them all.
[Collection("kiln.world fake")]
public sealed unsafe class ProgramListsTests
{
    [Fact]
    public void The_lists_of_a_world_session_that_ended_are_not_kept()
    {
        using var w = new FakeWorld();
        ProgramLists.Of(SystemsNative.T, WorldKind.Server, "fuel_setup", 0);
        Assert.Equal(1, ProgramLists.CachedCount);
        w.Session = 2;
        ProgramLists.Of(SystemsNative.T, WorldKind.Server, "fuel_setup", 0);
        Assert.Equal(1, ProgramLists.CachedCount);
    }
}
