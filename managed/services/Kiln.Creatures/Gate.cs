// SPDX-License-Identifier: MIT
namespace Kiln;

internal static class CreaturesGate
{
    public static ModContext RequireMod(string api) =>
        ModContext.CurrentMod ?? throw new InvalidOperationException($"{api} must be called from a mod (on the tick thread or in OnLoad)");
}
