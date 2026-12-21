// SPDX-License-Identifier: MIT
namespace Kiln;

internal static class CreaturesGate
{
    /// <summary>The calling mod of a member that needs one (<c>Is.Job</c>, <c>Act.Job</c>). A late call (code of a mod that
    /// already unloaded) is logged once: with the dead instance on the thread it is answered as before (the member makes a
    /// value and changes nothing), and with no mod on the thread (its thread, a timer, an await) it gets the existing
    /// refusal, saying that the mod has unloaded.</summary>
    public static ModContext RequireMod(string api)
    {
        if (!ModContext.TryCaller(api, out var mod))
            return mod ?? throw new InvalidOperationException($"{api}: the mod has unloaded; it is called by code of the mod that outlived it (a thread, a timer or an await)");
        return mod ?? throw new InvalidOperationException($"{api} must be called from a mod (on the tick thread or in OnLoad)");
    }
}
