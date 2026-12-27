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
        var skin = body.Measure(new(4), OfferOrigin.Skin, Frame, [], _ => null)!.Value;
        Assert.Equal(6, skin.Extent);
        Assert.Equal(1.5, skin.Pose!.Value.Distance(new(7.5f, 2, 0)), 4);
    }

    [Fact]
    public void Live_joint_takes_precedence_over_the_cooked_joint_and_no_other_joint_matches()
    {
        var body = new OfferGeometry(new(), Graph, null);
        LiveHitShape[] parts = [new(new(12), 0, "nose", null, 1, true, true)];
        var joint = OfferOrigin.Joint("nose");
        var live = body.Measure(new(4), joint, Frame, parts, _ => new(new(3, .1, 0), Quaternion.Identity, Vector3.One));
        Assert.Equal(new(3, .1f, 0), live!.Value.Pose!.Value.Center);
        Assert.False(live.Value.AtRest);
        var rest = body.Measure(new(4), joint, Frame, parts, _ => null);
        Assert.Equal(0, rest!.Value.Pose!.Value.Distance(new(6, 2, 0)), 4);
        Assert.True(rest.Value.AtRest);  // a grapple point says so (GrappleAnchor.Live)
        Assert.Null(body.Measure(new(4), OfferOrigin.Joint("tail"), Frame, parts, _ => Frame));
    }

    [Fact]
    public void A_lowered_head_moves_the_skin_even_if_the_body_root_does_not_turn()
    {
        var geometry = new OfferGeometry(new(), Graph, null);
        LiveHitShape[] live = [new(new(33), 0, "nose", null, 1, true, true)];
        BodyHitShape shape = new("nose", 0, HitShapeKind.Sphere, default, default, .3f, 0, Quaternion.Identity, null, 1, true);
        HitShapeGroup[] groups = [new(Guid.Empty, "head", 0, "nose", null, 1, true,
            default, Quaternion.Identity, HitShapeKind.Sphere, [shape])];
        OfferReach.BoxPose Measure(double y) => geometry.Measure(new(5), OfferOrigin.Skin, Frame, live,
            _ => new(new(3, y, 0), Quaternion.Identity, new(2)), groups)!.Value.Pose!.Value;
        Assert.Equal(1.4, Measure(2).Distance(new(3, 0, 0)), 4);
        Assert.Equal(0, Measure(.3).Distance(new(3, 0, 0)), 4);
    }

    [Fact]
    public void A_creature_cooked_before_the_joints_were_written_has_no_such_joint()
    {
        var body = new OfferGeometry(new(), Graph with { Joints = null, JointRest = null }, null);
        Assert.Null(body.Measure(new(4), OfferOrigin.Joint("nose"), Frame, [], _ => null));
        Assert.Null(body.Measure(new(4), OfferOrigin.Skin, Frame, [], _ => null));  // no box, no VisualBounds, no parts: nothing to measure from
    }
}
