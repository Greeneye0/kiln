// Made by tools/docs-site/snippets.py from agent/skills/kiln-modding/references/api-world.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.skill_api_world_1
{
    using static DocSnippets.skill_api_world_1.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
        public static EntityId reviver => default!;
        public static EntityId target => default!;
        public static EntityId attacker => default!;
        public static EntityId creature => default!;
        public static WorldPosition position => default!;
        public static WorldPosition from => default!;
        public static WorldPosition to => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 92 "agent/skills/kiln-modding/references/api-world.md"
// A downed player waits for a revive (dev.33.23+): PlayerDownedEvent, PlayerRevivedEvent, PlayerGaveUpEvent.
if (Capabilities.Is("players.revive") && Players.IsDowned(player))
{
    var revive = await Players.Revive(player, 0.5f, reviver);
    if (!revive.Ok) Log.Warn($"revive refused: {revive.Reason}");
}
// A hit of one element (33.23+). A creature's own health maximum (33.28+).
if (Combat.Available && Capabilities.Is("abilities.programs"))
{
    // Set Blockable to false only when the blow should pass a guard.
    var hit = await Combat.DamageOfKind(target, 40, DamageType.Fire, attacker, new DamageOptions { Blockable = false });
    if (!hit.Ok) Log.Warn($"hit refused: {hit.Reason}");
}
if (Capabilities.Is("combat.max_health"))
{
    var health = Combat.SetMaxHealth(creature, 500);
    if (!health.Ok) Log.Warn($"health change refused: {health.Reason}");
}
// Ground, terrain and buildings, and Shroud (33.28+). Keep from and to within 64 m. Check Ok before using a reading.
if (Capabilities.Is("queries.cells"))
{
    var ground = Queries.GroundHeight(WorldKind.Server, position);
    if (!ground.Ok) Log.Warn($"ground: {ground.Reason}");
    var cast = Queries.ShapeCast(WorldKind.Server, from, to, CastShape.Ball(0.5));
    if (!cast.Ok) Log.Warn($"cast: {cast.Reason}");
}
if (Capabilities.Is("queries.shroud"))
{
    var shroud = Queries.ShroudAt(position);
    if (!shroud.Ok) Log.Warn($"Shroud: {shroud.Reason}");
}
// A 40 metre updraft for gliders (33.37+). Ceiling is a world height.
if (Capabilities.Is("rules.air_currents"))
{
    var air = AirCurrents.Create(new AirColumn(position, position.Y + 40, Radius: 6, Speed: 8, Duration: 30));
    if (!air.Active) Log.Warn("The updraft did not start.");
}
#line default
        }
    }
}

namespace DocSnippets.skill_api_world_2
{
    using System.Numerics;
    using static DocSnippets.skill_api_world_2.Stubs;
    internal static class Stubs
    {
        public static EntityId creature => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 146 "agent/skills/kiln-modding/references/api-world.md"


// Server tick thread. creature is the EntityId of a live creature of your mod.
if (!Offers.Available || !Capabilities.Is("attachments.player")) return;
if (!Offers.TryAdd(creature, "Ride", OfferVerbs.Sit, accepted =>
{
    if (Attachments.Capture(EntityRef.Of(creature)) is not { } body) return;
    var saddle = new AttachmentOffset(new Vector3(0, 1.6f, 0), Quaternion.Identity);
    var ride = RideSeats.Board(new RideSeat(body, saddle, BoardingRange: 3, InheritScale: true), accepted.Player);
    if (ride.Status == RideStatus.Refused) Log.Info($"no ride: {ride.Reason}");   // a new body: try again a few steps later
}, out var reason)) Log.Warn($"ride offer refused: {reason}");
#line default
        }
    }
}
