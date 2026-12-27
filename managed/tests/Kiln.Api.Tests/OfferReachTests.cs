// SPDX-License-Identifier: MIT
using System.Numerics;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class OfferReachTests : KilnTest
{
    [Fact]
    public void Default_offers_have_no_override_and_Replace_compares_both_fields()
    {
        var plain = Offers.SpecOf(null, 0, null);
        Assert.Null(plain.Reach);
        Assert.Equal(34, Offers.PressReach(plain));
        var skin = new OfferOptions { RangeMeters = 1, Reach = 1.5 };
        var first = Offers.SpecOf(null, 0, skin);
        Assert.Equal(3, Offers.PressReach(first));
        Assert.Equal(OfferOrigin.Skin, first.From);
        Assert.False(first.SameAs(Offers.SpecOf(null, 0, skin with { Reach = 1.51 })));
        Assert.False(first.SameAs(Offers.SpecOf(null, 0, skin with { From = OfferOrigin.Joint("nose") })));
        Assert.True(first.SameAs(Offers.SpecOf(null, 0, skin with { })));
    }

    [Fact]
    public void Oversized_requests_warn_but_survive_and_invalid_inputs_do_not_replace()
    {
        var s = Offers.SpecOf(null, 0, new() { Reach = 24.5 });
        Assert.Equal(24.5, s.Reach);
        Assert.Contains("24.5", OfferReach.Warning(s, 0, 0));
        Assert.Contains("Reach", OfferReach.Warning(Offers.SpecOf(null, 0, null), 3, .7));
        Assert.Null(OfferReach.Warning(Offers.SpecOf(null, 0, null), 1, .7));
        foreach (var value in new[] { -1, 0, double.NaN, double.PositiveInfinity })
            Assert.Throws<ArgumentOutOfRangeException>(() => Offers.SpecOf(null, 0, new() { Reach = value }));
        Assert.Throws<ArgumentException>(() => OfferOrigin.Joint(" "));
    }

    [Fact]
    public void Reads_the_interaction_root_not_the_subshape_or_another_target()
    {
        byte[] selected = new byte[2184];
        BitConverter.TryWriteBytes(selected.AsSpan(96), 32u);
        BitConverter.TryWriteBytes(selected.AsSpan(368), 7u);
        BitConverter.TryWriteBytes(selected.AsSpan(372), 8u);
        Assert.Equal(7u, OfferReach.Pick(selected, 0, 2176, 136, 96, 4, 2).Value);
        Assert.Equal(EntityId.None, OfferReach.Pick(selected[..200], 0, 2176, 136, 96, 4, 2));
        Assert.Equal(EntityId.None, OfferReach.Pick(selected, 0, 2176, 136, 137, 4, 2));
    }

    // The game's creatures have no AI state of their own: their box is in the template (seen on a server on the bandit and
    // the sabertooth, where no skin was ever found).
    [Fact]
    public void A_stock_creatures_box_is_its_templates_and_one_of_its_own_comes_first()
    {
        Vector3 low = new(-.7f, 0, -.2f), high = new(.7f, 1.9f, 1.2f);
        var all = new byte[64];
        System.Runtime.InteropServices.MemoryMarshal.Write(all.AsSpan(20), low);
        System.Runtime.InteropServices.MemoryMarshal.Write(all.AsSpan(40), high);
        (Vector3, Vector3)? known = null;
        var reads = 0;
        byte[]? Template() { ++reads; return all; }
        OfferReach.ReadOwn none = (_, _) => false;
        Assert.Equal((low, high), OfferReach.Bounds(20, 40, none, Template, ref known));
        Assert.Equal((low, high), OfferReach.Bounds(20, 40, none, Template, ref known));
        Assert.Equal(1, reads);
        OfferReach.ReadOwn own = (at, into) =>
        {
            System.Runtime.InteropServices.MemoryMarshal.Write(into, at == 20 ? -Vector3.One : Vector3.One);
            return true;
        };
        Assert.Equal((-Vector3.One, Vector3.One), OfferReach.Bounds(20, 40, own, Template, ref known));
        known = null;
        Assert.Null(OfferReach.Bounds(20, 40, none, () => null, ref known));
        Assert.Null(OfferReach.Bounds(20, 53, none, Template, ref known));  // past the template's bytes
        Assert.Null(known);
    }

    [Fact]
    public void Skin_and_joint_follow_rotation_scale_and_lying_down()
    {
        var frame = new EntityTransform(new(1, 2, 3), Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2), new(2));
        var body = OfferReach.Box(frame, new(-.5f, 0, -1), new(.5f, 1, 3));
        Assert.Equal(0, body.Distance(new(1, -4, 4)), 4);
        Assert.Equal(1.5, body.Distance(new(1, -5.5f, 4)), 4);
        var joint = OfferReach.Box(frame, new(0, .5f, 3), new(0, .5f, 3));
        Assert.Equal(1.5, joint.Distance(new(1, -5.5f, 4)), 4);
    }

    [Fact]
    public void An_unreachable_skin_warns_once_for_the_mod_without_changing_the_stock_picker()
    {
        var old = OfferReach.Geometry;
        var w = new FakeOfferWorld();
        var owner = NewMod("rider");
        Offers.Reset();
        Offers.World = w;
        OfferReach.Geometry = (_, _) => new(null, 3, .7);
        OfferReachSync.ApplyForTests = (_, _) => throw new Exception("a default offer installed a hook");
        try
        {
            foreach (uint id in new uint[] { 500, 501 })
            {
                w.Spawn(id);
                As(owner, () => Offers.Add(new(id), null, 0, _ => { }));
            }
            w.EndStep();
            Offers.Step();
            Offers.Step();
            Assert.Single(Backend.Lines.Where(s => s.Contains("0.7 m collision post") && s.Contains("OfferOptions.Reach")));
        }
        finally
        {
            Offers.Reset();
            OfferReachSync.ApplyForTests = null;
            OfferReach.Geometry = old;
        }
    }

    [Fact]
    public void A_joined_client_publishes_only_a_complete_set_from_one_link()
    {
        var inbox = new OfferReachSync.Inbox();
        var link = new object();
        OfferReach.Shape a = new(42, 7, 1.5, new(default, default, Vector3.One, Quaternion.Identity));
        var b = a with { Entity = 43 };
        Assert.Null(inbox.Accept(link, new(1, 0, false, [a])));
        Assert.Null(inbox.Accept(new object(), new(1, 1, true, [b])));
        Assert.Null(inbox.Accept(link, new(2, 1, true, [b])));
        Assert.Null(inbox.Accept(link, new(1, 2, true, [b])));
        Assert.Equal(new[] { a, b }, inbox.Accept(link, new(1, 1, true, [b])));
        Assert.Empty(inbox.Accept(link, new(2, 0, true, []))!);
        Assert.Null(inbox.Accept(link, new(3, 0, true, [a with { Reach = double.NaN }])));
        Assert.True(inbox.Clear());
        Assert.False(inbox.Clear());
    }

    [Fact]
    public void Host_and_joined_picker_receive_identical_boxes()
    {
        Assert.Equal(72, System.Runtime.InteropServices.Marshal.SizeOf<OfferReach.Shape>());
        var pose = OfferReach.Box(new(new(100, 0, 2), Quaternion.CreateFromYawPitchRoll(.7f, .6f, .5f), new(1.5f)),
            new(-1, 0, -2), new(1, 1, 3));
        var shape = new OfferReach.Shape(33, 7, 1.5, pose);
        var writer = new NetWriter();
        new OfferReachSync.Batch(7, 0, true, [shape]).Encode(writer);
        var reader = new NetReader(writer.ToArray());
        var message = OfferReachSync.Batch.Decode(ref reader);
        Assert.True(message.Last);
        Assert.Equal(7u, message.Sequence);
        Assert.Equal(shape, Assert.Single(message.Rows));
    }

    [Fact]
    public void Picker_applies_to_the_active_owner_only_and_drops_the_old_geometry_at_replace_and_retire()
    {
        var old = OfferReach.Geometry;
        var w = new FakeOfferWorld();
        var owner = NewMod("rider");
        var other = NewMod("other");
        EntityId target = new(505);
        w.Spawn(target.Value);
        w.Spawn(4);
        w.Positions[target.Value] = new(0, 0, 0);
        w.Positions[4] = new(0, 0, 4.5);
        Offers.Reset();
        Offers.World = w;
        var sent = new List<OfferReach.Shape[]>();
        OfferReachSync.ApplyForTests = (rows, server) => { Assert.True(server); sent.Add(rows); return true; };
        OfferReach.Geometry = (_, origin) => new(new(Vector3.Zero, new(0, 0, 3), Vector3.Zero, Quaternion.Identity), 3, .7);
        try
        {
            var opts = new OfferOptions { Reach = 1.5, From = OfferOrigin.Joint("head") };
            As(owner, () => Offers.Add(target, null, 0, _ => { }, opts));
            Assert.Null(As(other, () => Offers.Get(target)));
            Assert.Equal(opts.From, As(owner, () => Offers.Get(target))!.From);
            Offers.Step();
            Assert.Empty(sent);
            w.EndStep();
            Offers.Step();
            Assert.Equal(target.Value, Assert.Single(Assert.Single(sent)).Entity);
            Assert.False(Offers.RejectRequest(4, Offers.CurrentOffer(target.Value)));
            w.Positions[4] = new(0, 0, 5.2);  // 0.7 m past the reach: the creature ran on while the press was under way
            Assert.False(Offers.RejectRequest(4, Offers.CurrentOffer(target.Value)));
            Assert.DoesNotContain(Backend.Lines, s => s.Contains("turned down a press"));
            w.Positions[4] = new(0, 0, 5.3);
            Assert.True(Offers.RejectRequest(4, Offers.CurrentOffer(target.Value)));
            Assert.True(Offers.RejectRequest(4, Offers.CurrentOffer(target.Value)));
            Assert.Single(Backend.Lines.Where(s => s.Contains("turned down a press from 2.3 m off head")));
            Offers.Step();
            Assert.Single(sent);
            As(owner, () => Offers.Replace(target, null, 0, _ => { }, opts with { Reach = 2 }));
            Assert.Equal(2, As(owner, () => Offers.Get(target))!.Reach);
            w.EndStep();
            Offers.Step();
            Assert.Empty(sent[^1]);
            w.EndStep();
            Offers.Step();
            Assert.Equal(2, Assert.Single(sent[^1]).Reach);
            owner.Retire();
            w.EndStep();
            Offers.Step();
            Assert.Empty(sent[^1]);
        }
        finally
        {
            Offers.Reset();
            OfferReachSync.ApplyForTests = null;
            OfferReach.Geometry = old;
        }
    }
}
