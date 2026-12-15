// SPDX-License-Identifier: MIT
using System.Numerics;
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class PropBoundsConsumerTests
{
    private static PropGeometry Prop(uint id, PropFlags flags, bool known = true)
    {
        var placed = new PlacedProp(new(id), Guid.Empty, "Landmark", new(900, 0, 0), Quaternion.Identity,
            Vector3.One, 0, TemplateKind.Prop, flags);
        return known ? new(placed, new(new(10, 0, 0), new(920, 2, 2)), true, "") : new(placed, null, null, "unknown");
    }

    [Fact]
    public void PropBounds_UsesExtentsAndKeepsPartialMatchesInOrder()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step();
        kiln.SetPropBounds([Prop(4005, PropFlags.Placed), Prop(4000, PropFlags.Saved), Prop(4004, PropFlags.Placed),
            Prop(4003, PropFlags.Placed, false)]);
        var hits = kiln.Run(() => Build.PropsOverlapping(new(10, 1, 1), default));
        Assert.Equal(new uint[] { 4004, 4005 }, hits.Matches.Select(p => p.Prop.Entity.Value));
        Assert.False(hits.Complete);
        Assert.Equal(1, hits.Undecided);
        Assert.True(kiln.Run(() => Build.PropBounds(new(4004)))!.HasVisibleModel);
        hits = kiln.Run(() => Build.PropsOverlapping(default, new(10, 1, 1), filter: PropFilter.Saved));
        Assert.True(hits.Complete);
        Assert.Equal(4000u, Assert.Single(hits.Matches).Prop.Entity.Value);
        kiln.SetPropBounds([], resident: false);
        Assert.False(kiln.Run(() => Build.PropsOverlapping(default, default)).Complete);
        kiln.SetPropBounds([]);
        Assert.True(kiln.Run(() => Build.PropsOverlapping(default, default)).Complete);
        kiln.Capabilities.Override("build.prop_model_bounds", false);
        Assert.False(kiln.Run(() => Build.PropsOverlapping(default, default)).Complete);
    }

    [Fact]
    public void PropBounds_InvalidScriptedExtentsStayUndecided()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step();
        var prop = Prop(4000, PropFlags.Placed);
        foreach (var bad in new[]
        {
            prop with { Model = new(new(double.NaN, 0, 0), default) },
            prop with { Model = new(default, new(1, double.PositiveInfinity, 1)) },
            prop with { Model = new(new(1, 0, 0), default) },
            prop with { Model = null },
            prop with { ModelKnown = false },
        })
        {
            kiln.SetPropBounds([bad, Prop(4001, PropFlags.Placed)]);
            var hits = kiln.Run(() => Build.PropsOverlapping(default, new(10, 1, 1)));
            Assert.False(hits.Complete);
            Assert.Equal(1, hits.Undecided);
            Assert.Equal(4001u, Assert.Single(hits.Matches).Prop.Entity.Value);
            var bounds = kiln.Run(() => Build.PropBounds(new(4000)))!;
            Assert.False(bounds.ModelKnown);
            Assert.Null(bounds.Model);
            Assert.Null(bounds.HasVisibleModel);
            Assert.NotEmpty(bounds.Reason);
        }
    }

    [Fact]
    public void PropBounds_InvalidBoxesCannotProveOverlapOrContainment()
    {
        var full = new WorldAabb(default, new(2, 2, 2));
        var inverted = new WorldAabb(new(1, 0, 0), default);
        Assert.False(full.Intersects(inverted));
        Assert.False(inverted.Intersects(full));
        Assert.False(new WorldAabb(default, new(1, 1, double.PositiveInfinity)).Contains(default));
    }

    [Fact]
    public void AuthoredShapesWorkWithoutRenderedModelsAndPreserveIncompleteHits()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step();
        var landmark = Prop(4001, PropFlags.Placed, false) with
        {
            ColliderKnown = true, Collider = new WorldAabb(new(-1, 0, 0), new(1, 2, 3)),
        };
        var empty = Prop(4002, PropFlags.Placed) with { ColliderKnown = true };
        var missing = Prop(4003, PropFlags.Placed);
        kiln.SetPropBounds([missing, empty, landmark]);
        kiln.Capabilities.Override("build.prop_model_bounds", false);
        var query = () => kiln.Run(() => Build.PropsOverlapping(new(2, 2, 3), new(1, 0, 0), PropExtent.Collider));
        var partial = query();
        Assert.False(partial.Complete);
        Assert.Equal(1, partial.Undecided);
        var hit = Assert.Single(partial.Matches);
        Assert.Equal(PropExtent.Collider, hit.MatchedBy);
        Assert.Equal(landmark.Collider, hit.Collider);
        Assert.Null(hit.HasVisibleModel);
        Assert.False(hit.ModelKnown);
        Assert.True(kiln.Run(() => Build.PropColliderBounds(new(4002)))!.ColliderKnown);
        Assert.Null(kiln.Run(() => Build.PropBounds(new(4001)))!.Model);
        kiln.SetPropBounds([landmark, empty]);
        Assert.True(query().Complete);
        kiln.SetPropBounds([landmark, empty], resident: false);
        Assert.False(query().Complete);
        Assert.Single(query().Matches);
        kiln.SetPropBounds([landmark, empty]);
        kiln.Capabilities.Override("build.props_overlap_collider", false);
        var noCoverage = query();
        Assert.False(noCoverage.Complete);
        Assert.Single(noCoverage.Matches);
        kiln.Capabilities.Override("build.props_overlap_collider", true);
        Assert.True(query().Complete);
        kiln.Capabilities.Override("build.prop_collider_bounds", false);
        Assert.Empty(query().Matches);
        Assert.False(kiln.Run(() => Build.PropColliderBounds(new(4001)))!.ColliderKnown);
        kiln.Capabilities.Override("build.prop_collider_bounds", true);
        // Invalid scripted collider boxes stay undecided and never pollute valid matches.
        foreach (var bad in new[]
        {
            landmark with { Collider = new(new(double.NaN, 0, 0), new(1, 1, 1)) },
            landmark with { Collider = new(default, new(1, double.PositiveInfinity, 1)) },
            landmark with { Collider = new(new(2, 0, 0), new(1, 1, 1)) },
            landmark with { ColliderKnown = false },
        })
        {
            kiln.SetPropBounds([bad with { Prop = bad.Prop with { Entity = new(4010) } }, landmark]);
            var res = query();
            Assert.False(res.Complete);
            Assert.Equal(1, res.Undecided);
            Assert.Equal(4001u, Assert.Single(res.Matches).Prop.Entity.Value);
            var single = kiln.Run(() => Build.PropColliderBounds(new(4010)))!;
            Assert.False(single.ColliderKnown);
            Assert.Null(single.Collider);
            Assert.NotEmpty(single.Reason);
        }
        // Living/player/pickup exclusion applies to collider queries too.
        var creature = landmark with { Prop = landmark.Prop with { Entity = new(4020), Kind = TemplateKind.Creature } };
        var npc = landmark with { Prop = landmark.Prop with { Entity = new(4021), Kind = TemplateKind.Npc } };
        var pickup = landmark with { Prop = landmark.Prop with { Entity = new(4022), Kind = TemplateKind.Pickup } };
        var player = landmark with { Prop = landmark.Prop with { Entity = new(1023) } };
        kiln.SetPropBounds([creature, npc, pickup, player, landmark]);
        Assert.Null(kiln.Run(() => Build.PropColliderBounds(new(4020))));
        Assert.Null(kiln.Run(() => Build.PropColliderBounds(new(4021))));
        Assert.Null(kiln.Run(() => Build.PropColliderBounds(new(1023))));
        Assert.Null(kiln.Run(() => Build.PropColliderBounds(default)));
        var filtered = query();
        Assert.True(filtered.Complete);
        Assert.Equal(4001u, Assert.Single(filtered.Matches).Prop.Entity.Value);
        Assert.Equal(1, filtered.Scanned);
    }

    [Fact]
    public void PropBounds_ExcludesPlayerAndMissingIds()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step();
        kiln.SetPropBounds([Prop(0, PropFlags.Placed), Prop(1023, PropFlags.Placed), Prop(1024, PropFlags.Placed)]);
        Assert.Null(kiln.Run(() => Build.PropBounds(new(1023))));
        Assert.Null(kiln.Run(() => Build.PropBounds(default)));
        var hits = kiln.Run(() => Build.PropsOverlapping(default, new(10, 1, 1)));
        Assert.Equal(1024u, Assert.Single(hits.Matches).Prop.Entity.Value);
        Assert.Equal(1, hits.Scanned);
    }

    [Fact]
    public void VisualAttachment_HideComposesAndStopsOnDisposeExpiryReplacementAndUnload()
    {
        using var kiln = new KilnHarness();
        var a = kiln.Load<VisualsFakeModA>(new ModManifest("attachment-a"));
        var b = kiln.Load<VisualsFakeModB>(new ModManifest("attachment-b"));
        kiln.Boot();
        kiln.Step();
        var creature = new EntityRef(new(5000), 7);
        kiln.SetCreatureAttachments(creature, 7, (new(new(6000), 3), "HandR", "Lantern"));
        var hand = Assert.Single(kiln.Run(() => CreatureAttachments.ListForHiding(creature)));
        Assert.True(kiln.Run(() => Capabilities.Is(CreatureAttachments.VisibilityCapability)));
        Assert.Throws<ArgumentOutOfRangeException>(() => kiln.As(a, () => hand.Hide(TimeSpan.Zero)));
        IDisposable? first = null;
        kiln.As(a, () => first = hand.Hide(TimeSpan.FromSeconds(5)));
        kiln.As(b, () => hand.Hide(TimeSpan.FromMilliseconds(100)));
        first!.Dispose();
        first.Dispose();
        Assert.True(kiln.IsAttachmentHidden(hand));
        kiln.Step(3);
        Assert.False(kiln.IsAttachmentHidden(hand));
        kiln.As(a, () => hand.Hide(TimeSpan.MaxValue));
        Assert.True(kiln.IsAttachmentHidden(hand));
        kiln.Unload(a);
        Assert.False(kiln.IsAttachmentHidden(hand));
        kiln.As(b, () => hand.Hide(TimeSpan.FromSeconds(5)));
        kiln.SetCreatureAttachments(creature, 7, (new(new(6000), 4), "HandR", "Lantern"));
        Assert.False(kiln.IsAttachmentHidden(hand));
        Assert.Throws<InvalidOperationException>(() => kiln.As(b, () => hand.Hide(TimeSpan.FromSeconds(5))));
        Assert.False(kiln.IsAttachmentHidden(Assert.Single(kiln.Run(() => CreatureAttachments.ListForHiding(creature)))));
    }

    [Fact]
    public void VisualAttachment_MultipleModsIdentityParentChangeAndCapabilityRefusal()
    {
        using var kiln = new KilnHarness();
        var a = kiln.Load<VisualsFakeModA>(new ModManifest("attachment-multi-a"));
        var b = kiln.Load<VisualsFakeModB>(new ModManifest("attachment-multi-b"));
        kiln.Boot();
        kiln.Step();
        var creature = new EntityRef(new(5000), 7);
        var swordId = new EntityRef(new(6000), 3);
        var shieldId = new EntityRef(new(6001), 5);
        kiln.SetCreatureAttachments(creature, 7, (swordId, "HandR", "Sword"));
        var handA = Assert.Single(kiln.Run(() => CreatureAttachments.ListForHiding(creature)));
        kiln.As(a, () => handA.Hide(TimeSpan.FromSeconds(5)));

        // Adding another attachment on the same creature in the same session preserves the existing child's identity.
        kiln.SetCreatureAttachments(creature, 7, (swordId, "HandR", "Sword"), (shieldId, "HandL", "Shield"));
        var listedAgain = kiln.Run(() => CreatureAttachments.ListForHiding(creature));
        var handB = Assert.Single(listedAgain, x => x.Point == "HandR");
        Assert.True(kiln.IsAttachmentHidden(handA));
        Assert.True(kiln.IsAttachmentHidden(handB));
        kiln.As(b, () => handB.Hide(TimeSpan.FromSeconds(2)));
        kiln.Unload(a);
        Assert.True(kiln.IsAttachmentHidden(handB));

        // Slot change or parent incarnation change invalidates the earlier attachment.
        kiln.SetCreatureAttachments(creature, 7, (swordId, "HandL", "Sword"));
        Assert.False(kiln.IsAttachmentHidden(handB));
        var moved = Assert.Single(kiln.Run(() => CreatureAttachments.ListForHiding(creature)));
        kiln.As(b, () => moved.Hide(TimeSpan.FromSeconds(5)));
        Assert.True(kiln.IsAttachmentHidden(moved));
        var replacedParent = new EntityRef(new(5000), 8);
        kiln.SetCreatureAttachments(replacedParent, 7, (swordId, "HandL", "Sword"));
        Assert.False(kiln.IsAttachmentHidden(moved));

        // Overriding VisibilityCapability off causes Hide to throw KilnUnavailableException.
        var fresh = Assert.Single(kiln.Run(() => CreatureAttachments.ListForHiding(replacedParent)));
        kiln.Capabilities.Override(CreatureAttachments.VisibilityCapability, false);
        var ex = Assert.Throws<KilnUnavailableException>(() => kiln.As(b, () => fresh.Hide(TimeSpan.FromSeconds(2))));
        Assert.Equal(CreatureAttachments.VisibilityCapability, ex.Capability);
    }

    [Fact]
    public void VisualAttachment_SessionReplacementAndHarnessDisposalDiscardEarlierChildren()
    {
        var creature = new EntityRef(new(5000), 7);
        var child = new EntityRef(new(6000), 3);
        using (var kiln = new KilnHarness())
        {
            kiln.Boot();
            kiln.Step();
            kiln.SetCreatureAttachments(creature, 7, (child, "HandR", "Lantern"));
            Assert.Throws<ArgumentException>(() => kiln.SetCreatureAttachments(new(new(1), 7), 7));
            Assert.Throws<ArgumentException>(() => kiln.SetCreatureAttachments(creature, 7, (new(new(1), 1), "HandR", "Player")));
            Assert.True(kiln.Run(() => Capabilities.Is(CreatureAttachments.ListCapability)));
            kiln.Step(301);
            Assert.True(kiln.Run(() => Capabilities.Is(CreatureAttachments.ListCapability)));
            var first = Assert.Single(kiln.Run(() => CreatureAttachments.List(creature)));
            kiln.SetCreatureAttachments(creature, 8, (child, "HandR", "Lantern"));
            var second = Assert.Single(kiln.Run(() => CreatureAttachments.List(creature)));
            Assert.NotEqual(first.Model, second.Model);
            Assert.False(second.Model.IsPortable);
            kiln.SetCreatureAttachments(creature, 8);
            Assert.Empty(kiln.Run(() => CreatureAttachments.List(creature)));
            kiln.Capabilities.Override(CreatureAttachments.ListCapability, false);
            Assert.False(kiln.Run(() => CreatureAttachments.TryList(creature, out _, out _)));
        }
        using var fresh = new KilnHarness();
        fresh.Boot();
        fresh.Step();
        Assert.False(fresh.Run(() => CreatureAttachments.TryList(new(creature.Id, 0), out _, out _)));
    }
}
