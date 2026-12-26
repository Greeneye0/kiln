// Made by tools/docs-site/snippets.py from docs/kiln/services/gate.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_gate_1
{
    using static DocSnippets.docs_services_gate_1.Stubs;
    internal static class Stubs
    {
        public static EntityId wolf => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 20 "docs/kiln/services/gate.md"
// write once: the game carries on from the value
var ticket = Gate.Write(CreatureState.Health, GateKey.Of(wolf), 250);
if (!ticket.Ok) Log.Warn($"not written: {ticket.Reason}");

// hold: the Gate applies it again and again until the mod releases it or unloads
var hold = Gate.HoldRange(CreatureState.Attributes.Stamina, GateKey.Of(wolf), 100, 400);
if (!hold.Ok) Log.Warn($"not held: {hold.Reason}");
Log.Info($"{hold.Field} of {hold.Key}: {hold.Value} to {hold.Max}, active: {hold.Active}");
if (!hold.Release()) Log.Info(hold.Reason ?? "the hold was gone already");   // the creature went, or a newer hold replaced it
#line default
        }
    }
}

namespace DocSnippets.docs_services_gate_2
{
    using static DocSnippets.docs_services_gate_2.Stubs;
    internal static class Stubs
    {
        public static PlayerRef player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 221 "docs/kiln/services/gate.md"
// while the mod's effect is on: stamina never under 20, and falls no faster than about 4 m/s, inside the game's own step
var key = PlayerKeys.Of(player);
GateHold? stamina = null, falling = null;
if (Gate.CanHoldInStep(CharacterState.Attributes.Stamina, key))
    stamina = Gate.Hold(CharacterState.Attributes.Stamina, key, GateHoldKind.Min, 20, cadence: GateCadence.Inline);
if (Gate.CanHoldInStep(CharacterState.Velocity.Y, key))
    falling = Gate.Hold(CharacterState.Velocity.Y, key, GateHoldKind.Min, -4, cadence: GateCadence.Inline);

// when the effect ends: the game's own values again
stamina?.Dispose();
falling?.Dispose();

// the mod's own code writes the countdown inside the step: it says so, once
GateDeclaration said = Gate.DeclareInPlace(CharacterState.OutsideCountdown);
if (!said.Ok) throw new InvalidOperationException(said.Reason);
#line default
        }
    }
}

namespace DocSnippets.docs_services_gate_3
{
    using static DocSnippets.docs_services_gate_3.Stubs;
    internal static class Stubs
    {
        public static PlayerRef player => default!;
        public static System.Numerics.Vector3 forward => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 267 "docs/kiln/services/gate.md"
// a lunge of a quarter second; `forward` is the way it goes, along the ground
var key = PlayerKeys.Of(player);
if (Capabilities.Is("tasks.pool")) Context.Tasks.Run("lunge", async ctx =>
{
    // nothing animates the body: 12 m/s that way
    using GateHold x = Gate.Hold(CharacterState.Velocity.X, key, GateHoldKind.Pin, 12 * forward.X, cadence: GateCadence.Inline);
    using GateHold z = Gate.Hold(CharacterState.Velocity.Z, key, GateHoldKind.Pin, 12 * forward.Z, cadence: GateCadence.Inline);

    // an attack's animation carries the body, and the velocity hold does nothing then: it goes twice as far ahead
    using GateHold ahead = Gate.Hold(CharacterState.RootMotionScale.Z, key, GateHoldKind.Pin, 2, cadence: GateCadence.Inline);

    foreach (GateHold hold in new[] { x, z, ahead })
        if (!hold.Ok) Log.Warn($"lunge: {hold.Reason}");
    await Task.Delay(TimeSpan.FromMilliseconds(250), ctx.Cancellation);
});   // the holds end with the task's block: the game's own numbers again
#line default
        }
    }
}

namespace DocSnippets.docs_services_gate_4
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 741 "docs/kiln/services/gate.md"
var key = GateKey.World;
var start = Gate.Read(LocalRender.Lights.Reach.Min, key);
var end = Gate.Read(LocalRender.Lights.Reach.Max, key);
var change = await Gate.Act(LocalRender.SetLightReach(key, start, end + 100)).ResultWithReceipt();
if (!change.Ok) Log.Info($"Could not set light reach. {change.Reason}");
// When your view ends, release your hold with LocalRender.ClearLightReach(key).
#line default
        }
    }
}
