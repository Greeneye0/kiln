// SPDX-License-Identifier: MIT
// Abilities.RunImpact with Configs (RunProgram has the same code; the kit can't spawn its impact, no spawn.components): when the game refuses the values, the impact entity is gone again and the
// call fails. It stayed and ran with the template's own values (a fireball at full damage) while the caller saw a failure.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class ImpactOverridesRefusedTests
{
    // the kit's kiln.abilities refuses every override: a config id needs no program variables to be sent
    private static ImpactOptions Options() => new() { Configs = new ImpactConfigs { ["0xa19409b2"] = 5f } };

    [Fact]
    public void An_impact_whose_values_are_refused_is_removed_again()
    {
        using var kiln = new KilnHarness();
        kiln.Spawned.AddTemplate("Fx_Test_Impact", TemplateKind.Unknown, "Test impact");
        kiln.Step(2);
        var t = kiln.Run(() => Abilities.RunImpact("Fx_Test_Impact", new WorldPosition(1, 2, 3), Options()));
        Assert.True(t.IsFaulted, t.Status.ToString());
        Assert.Contains("overrides refused", t.Exception!.InnerException!.Message);
        Assert.Empty(kiln.Spawned.All);
    }
}
