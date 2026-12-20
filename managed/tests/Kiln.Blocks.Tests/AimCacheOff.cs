// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;

namespace Kiln.Blocks.Tests;

/// <summary>kiln.AimPoint's cache keeps its service tick off in this test process (0.2.0-dev.32.37 review): AimEffectsTests
/// compile blocks that place at the aim, and the tick would then register the native and cast rays through whatever native
/// tables another test installed at that moment, on whatever thread steps a mod. The summons' tick too: a summon block registers its
/// rule while it compiles. And kiln.ZoneLine's (0.2.0-dev.33.23): a level or ground-following zone wants its native while it compiles.
/// And kiln.MaxHealthShare's registration: a block with a share of maximum health asks for it while it compiles;
/// with no game here, its natives count as on (MaxHealthShares.NativesOff), so the share compiles.</summary>
internal static class AimCacheOff
{
    [ModuleInitializer]
    internal static void Off()
    {
        AimCache.AutoStart = false;
        SummonRuntime.AutoStart = false;
        ZoneLineRuntime.AutoStart = false;
        MaxHealthShares.AutoStart = false;
        MaxHealthShares.NativesOff = static () => false;
    }
}
