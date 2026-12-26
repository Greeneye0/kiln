// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class OfferGeometryTests
{
    private static readonly NpcCompiler.Graph Graph = new("model", Guid.Empty, Guid.Empty, [], [], false,
        Joints: ["nose"], JointRest: [(new(0, .5f, 3), Quaternion.Identity)]);
    private static readonly EntityTransform Frame = new(new(0, 1, 0),
        Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), new(2));

    [Fact]
    public void Cooked_bounds_accept_both_formats_and_turn_and_scale_with_the_root()
    {
        var box = JsonNode.Parse("""{"min":[-0.3,0,-2],"max":{"x":0.3,"y":1,"z":3}}""");
        var body = new OfferGeometry(new(), Graph, box);
        var skin = body.Measure(new(4), OfferOrigin.Skin, Frame)!.Value;
        Assert.Equal(6, skin.Extent);
        Assert.Equal(1.5, skin.Pose!.Value.Distance(new(7.5f, 2, 0)), 4);
    }

    [Fact]
    public void A_joint_without_a_slot_stands_at_its_place_in_the_model_and_no_other_joint_matches()
    {
        var body = new OfferGeometry(new(), Graph, null);
        var rest = body.Measure(new(4), OfferOrigin.Joint("nose"), Frame);
        Assert.Equal(0, rest!.Value.Pose!.Value.Distance(new(6, 2, 0)), 4);
        Assert.True(rest.Value.AtRest);
        Assert.Null(body.Measure(new(4), OfferOrigin.Joint("tail"), Frame));
        Assert.Null(body.Measure(new(4), OfferOrigin.Skin, Frame));  // no box and no VisualBounds: nothing to measure from
    }

    [Fact]
    public void A_creature_cooked_before_the_joints_were_written_has_no_such_joint()
    {
        var body = new OfferGeometry(new(), Graph with { Joints = null, JointRest = null }, null);
        Assert.Null(body.Measure(new(4), OfferOrigin.Joint("nose"), Frame));
    }
}
