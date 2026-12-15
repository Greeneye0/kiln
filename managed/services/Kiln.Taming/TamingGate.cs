// SPDX-License-Identifier: MIT
// Kiln.Taming's calls into the Gate (Kiln.Gate): a taming mod's held refunds as petState taming.heldRefunds, written under
// that mod's owner (Kiln acting for the mod, DESIGN 1.3) with removal Keep, read back as JSON (lane G7).
#pragma warning disable KILNX032 // the Gate's instance registries are experimental in this release
namespace Kiln;

internal static class TamingGate
{

    internal static bool Write(ModContext mod, string modId, string listOps)
    {
        var previous = ModAttribution.Capture();
        previous.SwitchTo(mod);  // the mod's owner: the Gate journals and saves the list as that mod's
        try
        {
            var key = GateKey.Pet(TamingGateStore.KeyOf(TamingGateStore.RecordOf(modId)));
            var t = Gate.Write(PetState.Taming.HeldRefunds, key, listOps, GateOp.Set, GateRemoval.Keep, "Kiln.Taming held refunds");
            return t.Ok;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            previous.Restore();
        }
    }

    /// <summary>An attempt's row in petState (Kiln.Pets' publisher, kiln.pets state_publish): its steps while it runs, gone
    /// once it is over (Committed, Canceled, Expired, Failed).</summary>
    internal static void Attempt(TamingChangedEvent ev)
    {
        var a = ev.After;
        var ended = a.State is TamingState.Committed or TamingState.Canceled or TamingState.Expired or TamingState.Failed;
        try { PetsGate.Attempt(a.Id.Value, a.CompletedSteps, a.TotalSteps, ended); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { }
    }

    internal static string? Read(string modId)
    {
        try { return Gate.ReadJson(TamingGateStore.RefOf(modId)); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { return null; }
    }
}
