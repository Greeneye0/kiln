// SPDX-License-Identifier: MIT
// Ops.Knowledge.cs: whose knowledge a request changes. The world only by its name: 0 (a field never filled) is no target.
using System.Reflection;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Admin.Tests;

public sealed class KnowledgeTargetTests
{
    private static EntityId Target(JsonObject req)
    {
        var m = typeof(Ops).GetMethod("KnowTarget", BindingFlags.Static | BindingFlags.NonPublic)!;
        try { return (EntityId)m.Invoke(null, [req])!; }
        catch (TargetInvocationException e) { throw e.InnerException!; }
    }

    /// <summary>A target of 0, or a number no player entity has, is refused: 0 is EntityId.None, which grants, revokes or sets
    /// the knowledge of everyone on the server.</summary>
    [Theory]
    [InlineData("""{"target":0}""")]
    [InlineData("""{"target":"0"}""")]
    [InlineData("""{"entity":"5000"}""")]
    public void A_target_of_0_or_past_the_players_is_refused_not_read_as_the_world(string json) =>
        Assert.Throws<AdminError>(() => Target(J.O(json)));

    [Fact]
    public void The_world_by_name_and_player_entities_are_targets()
    {
        Assert.True(Target(J.O("""{"target":"world"}""")).IsNone);
        Assert.Equal(5u, Target(J.O("""{"target":5}""")).Value);
        Assert.Equal(5u, Target(J.O("""{"target":"5"}""")).Value);
        Assert.Equal(1023u, Target(J.O("""{"entity":1023}""")).Value);
    }
}
