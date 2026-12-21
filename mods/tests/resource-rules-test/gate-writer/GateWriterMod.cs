// SPDX-License-Identifier: MIT
using Kiln;

namespace ResourceRulesGate;

/// <summary>
/// Lab 11 of resource-rules-test: a mod built for the Gate. Its Content writes wait and land in one registry turn at the end
/// of the step. It sends its mod context to resource-rules-test, which makes those writes as this mod (Kiln's ModInvoke) between
/// its own ReflectedResource.Set calls in the same tick, and counts the landings in kiln.log.
/// </summary>
public sealed class GateWriterMod : Mod
{
    private volatile bool _stop;

    public override void OnLoad() => _ = Hand();

    public override void OnUnload() => _stop = true;

    // resource-rules-test may load after this mod: Mods.Send is false until it is loaded.
    private async Task Hand()
    {
        for (var i = 0; i < 6000 && !_stop; i++)
        {
            if (Mods.Send("resource-rules-test", "rr-gate", Context))
            {
                Log.Info($"resource-rules-gate: sent its context to resource-rules-test (after {i} tick(s))");
                return;
            }
            await Context.Scheduler.NextTick();
        }
        Log.Info("resource-rules-gate: resource-rules-test is not loaded: lab 11 cannot run");
    }
}
