// SPDX-License-Identifier: MIT
using System.Numerics;
using Xunit;

namespace Kiln.PlayerTests;

/// <summary>The aim's entity stop without a game (aim-entities, 0.2.0-dev.32.37; owner's live test: ground spells landed behind
/// the creature under the reticle): the ray against a creature's capsule, which body along the ray is first, and how the ground
/// ring and a ground-aimed spell pick the point.</summary>
public sealed class PlayerAimEntitiesTests
{
    private static readonly Vector3 PlusZ = new(0, 0, 1);
    private static readonly WorldPosition Start = new(0, 1.5, 0);
    private static readonly AimBody Vukah = new(0.5, 2);

    private static PlayerAim Aim(Vector3 direction) =>
        new(new WorldPosition(0, 2.5, -4), Vector3.Normalize(direction), Quaternion.Identity, 3.5f, 1.1f, PlayerStateOrigin.Server);

    [Fact]
    public void A_level_ray_enters_the_body_at_its_side()
    {
        var t = AimEntities.Enter(Start, PlusZ, 50, new WorldPosition(0, 0, 10), Vukah);
        Assert.Equal(9.5, t!.Value, 6);
        // a ray that passes 0.4 m to its side still meets it (radius 0.5), one 0.6 m off does not
        Assert.NotNull(AimEntities.Enter(Start with { X = 0.4 }, PlusZ, 50, new WorldPosition(0, 0, 10), Vukah));
        Assert.Null(AimEntities.Enter(Start with { X = 0.6 }, PlusZ, 50, new WorldPosition(0, 0, 10), Vukah));
        // beyond the length: not met
        Assert.Null(AimEntities.Enter(Start, PlusZ, 9, new WorldPosition(0, 0, 10), Vukah));
        // over its head (2 m tall) and under its feet: not met
        Assert.Null(AimEntities.Enter(Start with { Y = 2.2 }, PlusZ, 50, new WorldPosition(0, 0, 10), Vukah));
        Assert.Null(AimEntities.Enter(Start with { Y = -0.2 }, PlusZ, 50, new WorldPosition(0, 0, 10), Vukah));
    }

    [Fact]
    public void A_ray_from_above_enters_the_round_top()
    {
        // straight down onto a creature at the origin: the top of its capsule, 2 m up
        var t = AimEntities.Enter(new WorldPosition(0, 10, 0), new Vector3(0, -1, 0), 50, new WorldPosition(0, 0, 0), Vukah);
        Assert.Equal(8, t!.Value, 6);
        // looking down from 5 m up and 5 m back at a creature's chest: met on its near side, on its body
        var from = new WorldPosition(0, 5, -5);
        var dir = Vector3.Normalize(new Vector3(0, -4, 5));
        var down = AimEntities.Enter(from, dir, 50, new WorldPosition(0, 0, 0), Vukah);
        Assert.NotNull(down);
        var hit = AimMath.Along(from, dir, down!.Value);
        Assert.True(AimEntities.Near(hit, new WorldPosition(0, 0, 0), Vukah, 1e-6), $"{hit}");
        Assert.True(hit.Z < 0 && hit.Y > 0.5, $"{hit}");
    }

    [Fact]
    public void A_body_wider_than_it_is_tall_is_a_ball_wherever_it_stands()
    {
        // its capsule's two ends are one point, and adding and taking away a radius must not put the lower above the upper
        // (Math.Clamp threw, through the aim cache's refresh and Players.AimPoint)
        var flat = new AimBody(2, 1.3);
        for (var i = -2000; i <= 2000; i++)
        {
            var feet = new WorldPosition(0, i * 0.137, 10);
            var t = AimEntities.Enter(new WorldPosition(0, feet.Y + 0.65, 0), PlusZ, 50, feet, flat);
            Assert.Equal(9.35, t!.Value, 3);
            Assert.True(AimEntities.Near(feet with { Y = feet.Y + 0.65 }, feet, flat));
        }
    }

    [Fact]
    public void A_ray_that_starts_inside_a_body_never_stops_there()
    {
        // a mount under its rider: the chest is inside its capsule
        var mount = new AimBody(1.5, 3);
        Assert.Null(AimEntities.Enter(Start, PlusZ, 50, new WorldPosition(0, 0, 0.5), mount));
        Assert.Null(AimEntities.First(Start, PlusZ, 50, [(new EntityId(9), new WorldPosition(0, 0, 0.5))], _ => mount));
    }

    [Fact]
    public void The_nearest_body_along_the_ray_is_first_and_non_bodies_are_passed()
    {
        var wolf = (new EntityId(2), new WorldPosition(0, 0, 12));
        var vukah = (new EntityId(3), new WorldPosition(0.2, 0, 6));
        var chest = (new EntityId(4), new WorldPosition(0, 0, 3));      // no body (a prop with a faction): passed
        var aside = (new EntityId(5), new WorldPosition(8, 0, 4));      // far off the ray
        AimBody? Of(EntityId e) => e.Value == 4 ? null : Vukah;
        var first = AimEntities.First(Start, PlusZ, 50, [wolf, vukah, chest, aside], Of);
        Assert.Equal(new EntityId(3), first!.Value.Entity);
        Assert.Equal(new WorldPosition(0.2, 0, 6), first.Value.Feet);
        Assert.Equal(1.5, first.Value.Hit.Y, 6);
        Assert.InRange(first.Value.Distance, 5.5, 6);
        // within a shorter length (a wall at 5 m): none
        Assert.Null(AimEntities.First(Start, PlusZ, 5, [wolf, vukah, chest, aside], Of));
        // the body is the template's: a wide one is met further off the ray
        var big = (new EntityId(6), new WorldPosition(1.8, 0, 20));
        Assert.Null(AimEntities.First(Start, PlusZ, 50, [big], _ => Vukah));
        Assert.Equal(new EntityId(6), AimEntities.First(Start, PlusZ, 50, [big], _ => new AimBody(2, 4))!.Value.Entity);
    }

    [Fact]
    public void At_most_twelve_bodies_are_read_per_ray()
    {
        var reads = 0;
        var many = Enumerable.Range(1, 40).Select(i => (new EntityId((uint)i), new WorldPosition(0, 0, i))).ToList();
        Assert.Null(AimEntities.First(Start, PlusZ, 50, many, _ => { reads++; return null; }));
        Assert.Equal(AimEntities.MaxBodies, reads);
        // with bodies, reading stops at the first: nothing further can be nearer
        reads = 0;
        Assert.Equal(new EntityId(1), AimEntities.First(Start, PlusZ, 50, many, _ => { reads++; return Vukah; })!.Value.Entity);
        Assert.True(reads <= 3, $"{reads} bodies read");
    }

    [Fact]
    public void A_view_aim_is_where_the_ray_met_the_body_and_a_ground_spell_is_where_it_stands()
    {
        var aim = Aim(PlusZ);
        var met = new AimEntityHit(new EntityId(3), 5.5, new WorldPosition(0, 1.5, 5.5), new WorldPosition(0, 0, 6), Vukah);
        var view = AimMath.OnEntity(met, ground: false, aim, Start);
        Assert.Equal((AimTargetKind.Entity, new WorldPosition(0, 1.5, 5.5), new EntityId(3)), (view.Kind, view.Position, view.Entity));
        Assert.Equal(new WorldPosition(0, 0, 6), view.EntityFeet);
        Assert.True(view.OnGround);
        Assert.Equal("Creature, 5.5 m away", view.DisplayName);
        var ground = AimMath.OnEntity(met, ground: true, aim, Start);
        Assert.Equal(new WorldPosition(0, 0, 6), ground.Position);
        Assert.Equal(new WorldPosition(0, 1.5, 5.5), ground.EntityHit);
        Assert.Equal(Math.Sqrt(1.5 * 1.5 + 36), ground.Distance, 6);
        // nothing met: no entity on an ordinary target
        Assert.True(new AimTarget(Start, AimTargetKind.Surface, 0, aim, Start).Entity.IsNone);
    }

    [Fact]
    public void A_ring_behind_the_creature_gives_way_to_it_and_a_ring_on_it_stays()
    {
        var aim = Aim(PlusZ);
        var met = new AimEntityHit(new EntityId(3), 9.5, new WorldPosition(0, 1.5, 9.5), new WorldPosition(0, 0, 10), Vukah);
        // the owner's report: the ring (the game's cursor) went through to the ground 6 m behind the creature
        var behind = AimMath.WithRing(new WorldPosition(0, 0, 16), met, Start, aim, Start);
        Assert.Equal((AimTargetKind.Entity, new WorldPosition(0, 0, 10), new EntityId(3)), (behind.Kind, behind.Position, behind.Entity));
        // the ring on the creature (its feet, or its body): the ring's point, unchanged, and who it is on
        foreach (var on in new[] { new WorldPosition(0.3, 0, 10.4), new WorldPosition(0, 1.2, 9.6) })
        {
            var t = AimMath.WithRing(on, met, Start, aim, Start);
            Assert.Equal((AimTargetKind.Reticle, on, new EntityId(3)), (t.Kind, t.Position, t.Entity));
        }
        // the ring before the creature (the ground in front of it): the ring, on no one
        var before = AimMath.WithRing(new WorldPosition(0, 0, 6), met, Start, aim, Start);
        Assert.Equal((AimTargetKind.Reticle, new WorldPosition(0, 0, 6)), (before.Kind, before.Position));
        Assert.True(before.Entity.IsNone);
        // no creature: the ring as before
        Assert.Equal(AimTargetKind.Reticle, AimMath.WithRing(new WorldPosition(0, 0, 16), null, Start, aim, Start).Kind);
    }
}
