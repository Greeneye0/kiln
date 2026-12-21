// SPDX-License-Identifier: MIT
// Late calls into Kiln.Players' invisibility (Kiln 1.0, the late-call plan's R2): Players.SetInvisible's per-mod tracker. A
// late call is code of a mod that already unloaded (its thread, a timer, an await) that still calls Kiln: it takes no hold
// (one would keep the player invisible for good) and subscribes nothing on the retired mod.
using System.Reflection;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class PlayersLateCallTests
{
    // the game's layout for the invisible state, as kiln.types would give it: the harness has no reflection of the game
    private static void WithInvisibleLayout(Action body)
    {
        var players = typeof(Players);
        var layoutType = players.GetNestedType("InvisibleLayout", BindingFlags.NonPublic)!;
        var resolved = players.GetField("_invisibleResolved", BindingFlags.Static | BindingFlags.NonPublic)!;
        var layout = players.GetField("_invisibleLayout", BindingFlags.Static | BindingFlags.NonPublic)!;
        var (wasResolved, wasLayout) = (resolved.GetValue(null), layout.GetValue(null));
        resolved.SetValue(null, true);
        layout.SetValue(null, Activator.CreateInstance(layoutType, 0, 8, 3));
        try { body(); }
        finally
        {
            resolved.SetValue(null, wasResolved);
            layout.SetValue(null, wasLayout);
        }
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_holds_no_player_invisible()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var ada = kiln.Players.Join("Ada", 76561198000000501);
        kiln.Step(1);
        var mod = HostAccess.CreateContext(new ModInfo("late-hide", "late-hide", "1.0.0", "."), 0x51, ".");
        WithInvisibleLayout(() =>
        {
            // the hold is real while the mod is loaded, and its unload ends it
            var live = HostAccess.CreateContext(new ModInfo("live-hide", "live-hide", "1.0.0", "."), 0x52, ".");
            kiln.Run(() =>
            {
                var outer = ModContext.CurrentMod;
                ModContext.CurrentMod = live;
                try { Players.SetInvisible(ada.Entity, true); }
                finally { ModContext.CurrentMod = outer; }
            });
            Assert.True(Players.IsInvisible(ada.Entity));
            live.Retire();
            Assert.False(Players.IsInvisible(ada.Entity));

            kiln.Run(() => LateCalls.LateCall(mod, () => Players.SetInvisible(ada.Entity, true), () => Players.IsInvisible(ada.Entity),
                LateCallShapes.OnTick));
            // its thread or timer: not from inside kiln.Run, whose tick thread a call that waits for it would wait on
            LateCalls.LateCall(mod, () => Players.SetInvisible(ada.Entity, true), () => Players.IsInvisible(ada.Entity),
                LateCallShapes.DeadOnWorker | LateCallShapes.NullUnderFlow);
            Assert.False(Players.IsInvisible(ada.Entity));
        });
    }
}
