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
