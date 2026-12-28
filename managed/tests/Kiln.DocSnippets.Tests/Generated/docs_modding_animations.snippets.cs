// Made by tools/docs-site/snippets.py from docs/kiln/modding/animations.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_animations_1
{
    public sealed partial class Snippet : Mod
    {
#line 487 "docs/kiln/modding/animations.md"
public static LayerBlock Legs { get; } = new()
{
    Name = "legs", Mode = "override", Bones = ["leg_r"],
    States = new Dictionary<AnimState, Clip>
    {
        ["glide"] = new Clip("legs_still") { Loop = true },
        ["dive"] = "legs_tucked",
    },
};
#line default
    }
}

namespace DocSnippets.docs_modding_animations_2
{
#line 664 "docs/kiln/modding/animations.md"
public sealed class Leaning : Mod
{
    private sealed class Lean { public required AnimationLease Lease; public double Yaw; }

    private readonly Dictionary<EntityId, Lean> _leaning = new();
    private uint _turn;

    public override void OnLoad()
    {
        _turn = ActorAnimations.GraphInputId("turn");
        Context.Tick.Pre += (in TickInfo tick) => Step(tick.ClockDeltaTime.TotalSeconds);
    }

    // On the server tick, once for each creature that should lean.
    private void Start(EntityId creature)
    {
        if (World.Transform(creature) is not { } at) return;
        var held = ActorAnimations.HoldGraphInput(creature, _turn, 0);
        if (held.Lease is { } lease) _leaning[creature] = new() { Lease = lease, Yaw = at.YawDegrees };
        else Log.Warn($"It turns without leaning: {held.Reason}");
    }

    private void Step(double seconds)
    {
        if (seconds <= 0) return;
        foreach (var (creature, lean) in _leaning)
        {
            if (lean.Lease.Status == AnimationPlaybackStatus.Unavailable || World.Transform(creature) is not { } at)
            {
                ActorAnimations.Release(lean.Lease);
                _leaning.Remove(creature);
                continue;
            }
            // degrees per second, the shorter way round; full lean at a quarter turn a second
            var turning = Math.IEEERemainder(at.YawDegrees - lean.Yaw, 360) / seconds;
            lean.Yaw = at.YawDegrees;
            ActorAnimations.SetGraphInput(lean.Lease, (float)Math.Clamp(turning / 90, -1, 1));
        }
    }
}
#line default
}

namespace DocSnippets.docs_modding_animations_3
{
#line 739 "docs/kiln/modding/animations.md"
public sealed class Watching : Mod
{
    // What the outer clips hold, and how fast the head moves.
    private const double MostAside = 70, MostUp = 30, DegreesASecond = 120;

    private sealed class Head { public required AnimationLease Aside; public required AnimationLease Up; public double NowAside, NowUp; }

    private readonly Dictionary<EntityId, Head> _heads = new();
    private uint _aside, _up;

    public override void OnLoad()
    {
        _aside = ActorAnimations.GraphInputId("watchYaw");
        _up = ActorAnimations.GraphInputId("watchPitch");
        Context.Tick.Pre += (in TickInfo tick) => Step(tick.ClockDeltaTime.TotalSeconds);
    }

    // On the server tick, once for each creature that should watch people.
    private void Start(EntityId creature)
    {
        if (ActorAnimations.HoldGraphInput(creature, _aside, 0).Lease is not { } aside) return;
        if (ActorAnimations.HoldGraphInput(creature, _up, 0).Lease is { } up) _heads[creature] = new() { Aside = aside, Up = up };
        else ActorAnimations.Release(aside);
    }

    private void Step(double seconds)
    {
        foreach (var (creature, head) in _heads)
        {
            if (head.Aside.Status == AnimationPlaybackStatus.Unavailable || World.Transform(creature) is not { } at)
            {
                ActorAnimations.Release(head.Aside);
                ActorAnimations.Release(head.Up);
                _heads.Remove(creature);
                continue;
            }
            var (aside, up) = Toward(at, Nearest(at.Position));
            head.NowAside = Closer(head.NowAside, aside, DegreesASecond * seconds);
            head.NowUp = Closer(head.NowUp, up, DegreesASecond * seconds);
            ActorAnimations.SetGraphInput(head.Aside, (float)(head.NowAside / MostAside));
            ActorAnimations.SetGraphInput(head.Up, (float)(head.NowUp / MostUp));
        }
    }

    // The nearest player within 12 metres.
    private static WorldPosition? Nearest(WorldPosition from)
    {
        if (!Capabilities.Is("kiln.players")) return null;
        WorldPosition? best = null;
        var bestSquared = 12.0 * 12.0;
        foreach (var player in Players.All)
        {
            if (player.Position is not { } at) continue;
            double x = at.X - from.X, z = at.Z - from.Z;
            if (x * x + z * z < bestSquared) (best, bestSquared) = (at, x * x + z * z);
        }
        return best;
    }

    // Degrees aside and up from where the body faces. Straight ahead with nobody there, or with somebody far behind.
    private static (double Aside, double Up) Toward(EntityTransform body, WorldPosition? target)
    {
        if (target is not { } to) return (0, 0);
        double x = to.X - body.Position.X, z = to.Z - body.Position.Z;
        var aside = Math.IEEERemainder(Math.Atan2(x, z) * 180 / Math.PI - body.YawDegrees, 360);
        if (Math.Abs(aside) > 120) return (0, 0);
        // positions are at the feet: the player's eyes against the creature's head
        var up = Math.Atan2(to.Y + 1.7 - (body.Position.Y + 1.8), Math.Sqrt(x * x + z * z)) * 180 / Math.PI;
        return (Math.Clamp(aside, -MostAside, MostAside), Math.Clamp(up, -MostUp, MostUp));
    }

    private static double Closer(double now, double to, double most) => now + Math.Clamp(to - now, -most, most);
}
#line default
}

namespace DocSnippets.docs_modding_animations_4
{
#line 830 "docs/kiln/modding/animations.md"
public static class Beats
{
    // On the server tick, when the second beat of two begins.
    public static bool Again(EntityId flyer) => ActorAnimations.Restart(flyer);
}
#line default
}

namespace DocSnippets.docs_modding_animations_5
{
#line 859 "docs/kiln/modding/animations.md"
public static class Shivers
{
    // From client code: this player sees their mount shiver, and nobody is sent anything.
    public static void Cold(EntityId mount, bool cold)
    {
        var shiver = ActorAnimations.GraphInputId("shiver");
        if (cold) ActorAnimations.ShowGraphInput(mount, shiver, 1);
        else ActorAnimations.HideGraphInput(mount, shiver);
    }

    // When the player gets on: Kiln watches a creature from the first call on, and that call only answers Waiting.
    public static void Mounted(EntityId mount) => _ = ActorAnimations.ScreenGraphOf(mount);

    // Later, how far into its state's clip the mount is on this screen, in seconds. Null: not known.
    public static double? Into(EntityId mount) =>
        ActorAnimations.ScreenGraphOf(mount) is { Waiting: false } graph ? graph.Seconds : null;
}
#line default
}

namespace DocSnippets.docs_modding_animations_6
{
#line 904 "docs/kiln/modding/animations.md"
public sealed class Paddling : Mod
{
    // The swim state's GUID, from your cooked/<name>.graph.json: states["swim"].guid.
    private static readonly uint Swim = PlayerAnimStates.IdOf(new Guid("6f1c2a52-9d0e-4f8b-9c2e-1a7b4e0d5c31"));

    // Each swimmer's place in the stroke at the last tick.
    private readonly Dictionary<EntityId, float> _swimmers = new();

    public override void OnLoad() => Context.Tick.Pre += (in TickInfo _) => Step();

    // On the server tick, once for each creature that should push itself along while it swims.
    private void Start(EntityId mount) => _swimmers[mount] = 0;

    private void Step()
    {
        foreach (var (mount, before) in _swimmers)
        {
            var stroke = ActorAnimations.TimeOf(mount);
            if (stroke.Status == ActorAnimationTimeStatus.NoCreature) _swimmers.Remove(mount);
            if (!stroke.Known || stroke.State != Swim) continue; // stroke.Status says why there is no number
            // the legs push 40% into the clip: once in every stroke, however long the clip is
            if (before < 0.4f && stroke.Share >= 0.4f) Log.Info($"{mount} pushes");
            _swimmers[mount] = stroke.Share;
        }
    }
}
#line default
}

namespace DocSnippets.docs_modding_animations_7
{
    public sealed partial class Snippet : Mod
    {
#line 1018 "docs/kiln/modding/animations.md"
// The state's guid, from cooked/thrower.graph.json: states["rock-throw"].guid.
private static readonly Guid RockThrowState = new("00000000-0000-0000-0000-000000000000");

public override void OnBoot(BootContext boot)
{
    if (!ActorAnimations.DefineSequence(boot, "rock-throw", RockThrowState, TimeSpan.FromSeconds(1.4)))
        Log.Warn("Could not declare the throw");
}

// On the server tick. The lease says how the sequence is doing.
public AnimationLease? Throw(EntityId creature)
{
    var request = ActorAnimations.Play(creature, "rock-throw");
    if (!request.Ok) Log.Warn($"The throw was refused: {request.Reason}");
    return request.Lease;
}
#line default
    }
}

namespace DocSnippets.docs_modding_animations_8
{
#line 1268 "docs/kiln/modding/animations.md"
public sealed class VillagerMovesMod : Mod
{
    private const string Id = "my-mod";

    // How long each one lasts when nobody ends it before: the shout as long as its clip, the others up to an hour.
    public override void OnBoot(BootContext boot)
    {
        ActorAnimations.DefineSequence(boot, "war-shout", PlayerAnimStates.GuidOf(Id, "war-shout"), TimeSpan.FromSeconds(1.4));
        ActorAnimations.DefineSequence(boot, "high-guard", PlayerAnimStates.GuidOf(Id, "high-guard"), TimeSpan.FromMinutes(5));
        ActorAnimations.DefineSequence(boot, "kneel", PlayerAnimStates.GuidOf(Id, "kneel"), TimeSpan.FromHours(1));
    }

    // On the server tick. The lease ends the guard or the pose (ActorAnimations.Release); without one, Reason says why.
    public static AnimationRequest Show(Villager villager, string name)
    {
        if (PlayerAnimStates.Find(Id, name) is not { } state) return new(null, $"{name} is no state of {Id}");
        if (state.VillagerStatus != PlayerAnimStateStatus.Live) return new(null, state.VillagerReason);
        // a data rule can give a villager another graph: ask the one he uses
        if (villager.AnimationGraph is { } graph && !graph.Enters(state.Id)) return new(null, $"{graph.DisplayName} does not have {name}");
        return ActorAnimations.Play(villager.Entity, name);
    }
}
#line default
}

namespace DocSnippets.docs_modding_animations_9
{
    public sealed partial class Snippet : Mod
    {
#line 1530 "docs/kiln/modding/animations.md"
[Command("bodies", Description = "Room for animated bodies on this server")]
public void Bodies(CommandContext ctx)
{
    if (AnimatedBodies.Read(WorldKind.Server) is not { } store)
    {
        ctx.Reply(AnimatedBodies.Room == AnimatedBodyRoom.Off
            ? $"Kiln adds no room here: {AnimatedBodies.OffReason}"
            : "The game's own room, unread: no mod here needs more");
        return;
    }
    ctx.Reply($"{store.Bodies} of {store.Places} bodies, {store.UsedBytes >> 20} of {store.RoomBytes >> 20} MiB " +
              $"(the game's own {store.GameBytes >> 20}), at most {store.PeakBytes >> 20}, {store.Refused} refused");
    foreach (var kind in AnimatedBodies.Kinds(WorldKind.Server))
        ctx.Reply($"{kind.Count} on graph {kind.Graph}: {kind.BytesEach >> 10} KiB each");
    foreach (var source in AnimatedBodies.Sources())
        ctx.Reply($"{source.Mod} brings {source.What}");
}
#line default
    }
}
