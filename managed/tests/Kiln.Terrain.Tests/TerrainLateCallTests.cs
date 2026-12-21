// SPDX-License-Identifier: MIT
// Late calls into Kiln.Terrain (Kiln 1.0, the late-call plan's R2 and R4): its per-mod tracker (Terrain.Watch, behind
// Terrain.Changed and the plan members) and its Changed dispatcher (Terrain.Raise). A late call is code of a mod that already
// unloaded (its thread, a timer, an await) that still calls Kiln: it subscribes nothing, on the retired mod or as Kiln's own.
using System.Reflection;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

public sealed class TerrainLateCallTests
{
    private static ModContext NewMod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private static void Raise(TerrainChangedEvent e) =>
        typeof(Terrain).GetMethod("Raise", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [e]);

    [Fact]
    public void A_late_call_of_an_unloaded_mod_subscribes_no_terrain_change_handler()
    {
        var mod = NewMod("terrain-late", 0x7101);
        var seen = 0;
        LateCalls.LateCall(mod, () => Terrain.Changed += _ => seen++, () => Terrain.ChangedHandlers);
        Raise(new TerrainChangedEvent("terrain-late", "plan", 1, default, 1, 0, 1, true));
        Assert.Equal(0, seen);
    }

    [Fact]
    public void A_terrain_change_handler_of_a_mod_that_is_gone_runs_none_of_its_code()
    {
        // a boot mod's OnBoot returned: it is gone, and its registrations stay (no unload removes them)
        var boot = NewMod("terrain-boot", 0x7102);
        var live = NewMod("terrain-live", 0x7103);
        int bootSeen = 0, liveSeen = 0, kilnSeen = 0;
        void Kiln(TerrainChangedEvent _) => kilnSeen++;
        void Boot(TerrainChangedEvent _) => bootSeen++;
        var outer = ModContext.CurrentMod;
        try
        {
            ModContext.CurrentMod = boot;
            Terrain.Changed += Boot;
            ModContext.CurrentMod = live;
            Terrain.Changed += _ => liveSeen++;
            ModContext.CurrentMod = null;
            Terrain.Changed += Kiln;
        }
        finally { ModContext.CurrentMod = outer; }
        boot.EndBoot();
        Raise(new TerrainChangedEvent("terrain-live", "plan", 1, default, 1, 0, 1, true));
        Assert.Equal((0, 1, 1), (bootSeen, liveSeen, kilnSeen));
        live.Retire();
        Terrain.Changed -= Kiln;
        Terrain.Changed -= Boot;
    }
}
