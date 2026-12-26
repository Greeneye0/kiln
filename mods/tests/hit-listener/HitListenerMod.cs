// SPDX-License-Identifier: MIT
using Kiln;

namespace HitListener;

/// <summary>Listens to every hit and leaves it as it is, from its load on. A lab gives the same blows with and without a
/// listener, and both must land: the command <c>listen off</c> ends the listening and <c>listen on</c> takes it up again,
/// so one server does both.</summary>
public sealed class HitListenerMod : Mod
{
    private EventSubscription? _hits;

    public override void OnLoad()
    {
        Listen(true);
        Commands.Register("listen", ctx =>
        {
            if (ctx.Count != 1 || ctx.Args[0] is not ("on" or "off")) throw new ArgumentException("listen on, or listen off");
            Listen(ctx.Args[0] == "on");
            Mods.Send("lab-agent", "event", $$"""{"event": "listening", "on": {{(_hits is null ? "false" : "true")}}}""");
            ctx.Reply(ctx.Args[0]);
        }, CommandPermission.Everyone, "on|off", "lab: whether a mod listens to every hit");
    }

    private void Listen(bool on)
    {
        if (on == (_hits is not null)) return;
        _hits?.Dispose();
        _hits = on ? Events.On<EntityHurtEvent>(Heard) : null;
    }

    private static void Heard(EntityHurtEvent e) =>
        Mods.Send("lab-agent", "event", $$"""{"event": "heard", "by": {{e.Attacker.Value}}, "target": {{e.Target.Value}}, "impact": {{e.ImpactId}}}""");
}
