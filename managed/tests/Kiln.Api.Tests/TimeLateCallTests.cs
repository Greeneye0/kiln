// SPDX-License-Identifier: MIT
// Late calls into Kiln.Time's clock speed (Kiln 1.0): code of a mod that already unloaded (its thread, a timer, an await) takes
// no hold, which nobody would end, and ends no other mod's.
using Kiln.TestKit;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class TimeLateCallTests
{
    [Fact]
    public void A_late_call_of_an_unloaded_mod_changes_no_clock_speed()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step(2);
        kiln.Run(() => Time.SetSpeed(2));
        var calls = kiln.Time.Calls.Count;
        foreach (var (name, call) in new (string, Action)[]
                 {
                     ("hold", () => Time.SetSpeed(0)), ("release", () => Time.SetSpeed(null)), ("release-all", Time.ReleaseAllSpeed),
                 })
        {
            var mod = HostAccess.CreateContext(new ModInfo($"late-{name}", $"late-{name}", "1.0.0", "."), 0x61, ".");
            kiln.Run(() => LateCalls.LateCall(mod, call, () => (kiln.Time.Speed, kiln.Time.Calls.Count), LateCallShapes.OnTick));
            // its thread or timer: not from inside kiln.Run, whose tick thread a call that waits for it would wait on
            LateCalls.LateCall(mod, call, () => (kiln.Time.Speed, kiln.Time.Calls.Count), LateCallShapes.NullUnderFlow);
        }
        Assert.Equal((2, calls), (kiln.Time.Speed, kiln.Time.Calls.Count));
    }
}
