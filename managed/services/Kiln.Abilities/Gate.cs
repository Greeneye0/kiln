// SPDX-License-Identifier: MIT
namespace Kiln;

internal static class AbilitiesGate
{
    /// <summary>The calling mod. A late call (code of a mod that already unloaded: its thread, a timer, an await; logged once)
    /// whose thread names the gone mod gets it, and the member's own refusal of an unloaded mod answers; with no mod on its
    /// thread it is refused, saying that the mod has unloaded (it threw "must be called from a mod" before 1.0).</summary>
    public static ModContext RequireMod(string api)
    {
        if (!ModContext.TryCaller(api, out var mod))
            return mod ?? throw new InvalidOperationException($"{api}: the mod has unloaded; it is called by code of the mod that outlived it (a thread, a timer or an await)");
        return mod ?? throw new InvalidOperationException($"{api} must be called from a mod (on the tick thread or in OnLoad)");
    }
}
