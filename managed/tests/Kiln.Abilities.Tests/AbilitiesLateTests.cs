// SPDX-License-Identifier: MIT
// A late call into Abilities.Programs.Register (Kiln 1.0, the late-call plan's R3): code of a mod that already unloaded (its thread, a timer,
// an await). The member answers a program id, so it keeps its refusal (decision 1 for 1.0); with no mod on its thread it threw "must be called
// from a mod" before 1.0, and now says that the mod has unloaded.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class AbilitiesLateTests
{
    [Fact]
    public void A_late_call_of_an_unloaded_mod_with_no_mod_on_its_thread_is_refused_saying_so()
    {
        var old = HostAccess.CreateContext(new ModInfo("late-programs", "late-programs", "1", ""), 0x5101, "");
        // The old "must be called from a mod (on the tick thread or in OnLoad)" passes the default kept-refusal check (it names the
        // tick thread), so this test asks for the 1.0 wording.
        static bool SaysUnloaded(Exception e) => e is InvalidOperationException && e.Message.Contains("has unloaded", StringComparison.Ordinal);
        LateCalls.LateCall(old, () => Abilities.Programs.Register([1, 2, 3]), shapes: LateCallShapes.NullUnderFlow, refused: SaysUnloaded);
        LateCalls.LateCall(old, () => Abilities.Programs.Register([1, 2, 3], out _), shapes: LateCallShapes.NullUnderFlow, refused: SaysUnloaded);
    }
}
