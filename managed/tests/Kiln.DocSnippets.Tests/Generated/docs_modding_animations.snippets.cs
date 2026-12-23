// Made by tools/docs-site/snippets.py from docs/kiln/modding/animations.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_animations_1
{
    public sealed partial class Snippet : Mod
    {
#line 418 "docs/kiln/modding/animations.md"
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
#line 587 "docs/kiln/modding/animations.md"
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
#line 662 "docs/kiln/modding/animations.md"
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
#line 753 "docs/kiln/modding/animations.md"
public static class Beats
{
    // On the server tick, when the second beat of two begins.
    public static bool Again(EntityId pegasus) => ActorAnimations.Restart(pegasus);
}
#line default
}

namespace DocSnippets.docs_modding_animations_5
{
#line 782 "docs/kiln/modding/animations.md"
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
