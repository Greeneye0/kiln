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
