// Made by tools/docs-site/snippets.py from docs/kiln/modding/animations.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_animations_1
{
#line 356 "docs/kiln/modding/animations.md"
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
