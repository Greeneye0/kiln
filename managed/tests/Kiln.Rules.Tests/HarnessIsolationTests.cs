// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>A KilnHarness made in this test assembly's own load context installs the kit's backend as Backend.Current for the
/// rest of the run, and with no harness attached that backend answers "not the tick thread": every later test here without a
/// harness that needs the tick then fails, and only in some orders (2026-12-21: 64 Creative tests in a full Windows run, one on
/// Linux, after Rules.Apply's late tests). So every file here that makes a harness runs it in fresh Kiln assemblies.</summary>
public sealed class HarnessIsolationTests
{
    [Fact]
    public void Every_harness_here_runs_in_fresh_Kiln_assemblies()
    {
        var unisolated = Directory.EnumerateFiles(Here(), "*.cs")
            .Where(static f => File.ReadAllText(f) is var s && s.Contains("new KilnHarness", StringComparison.Ordinal) &&
                               !s.Contains("AssemblyLoadContext", StringComparison.Ordinal) && !s.Contains("InIsolation(", StringComparison.Ordinal))
            .Select(static f => Path.GetFileName(f))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.True(unisolated.Count == 0,
            "these make a KilnHarness in the test assembly's own load context, which leaves the kit's backend in Backend.Current " +
            "and tells every later test without a harness that it is not on the tick thread: " + string.Join(", ", unisolated) +
            ". Run the harness in fresh Kiln assemblies: a collectible AssemblyLoadContext of the test's own (as " +
            "ProtectedTeleportAvailabilityTests and RulesApplyLateCallTests do) or CreativePauseTests.InIsolation.");
    }

    private static string Here([CallerFilePath] string self = "") => Path.GetDirectoryName(self)!;
}
