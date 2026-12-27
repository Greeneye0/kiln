// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class ElapsedTimeTests
{
    private static string Services([CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "services");

    [Theory]
    [InlineData("Kiln.Build/Build.cs")]
    [InlineData("Kiln.Build/Jobs.cs")]
    [InlineData("Kiln.Build/Journal.cs")]
    [InlineData("Kiln.Build/JournalItems.cs")]
    [InlineData("Kiln.Build/PlaceOnce.cs")]
    [InlineData("Kiln.Build/Surface.cs")]
    [InlineData("Kiln.Build/Water.cs")]
    [InlineData("Kiln.Content/StationMenuSync.cs")]
    [InlineData("Kiln.Abilities/Explosions/Explosions.cs")]
    public void Waits_do_not_depend_on_the_system_date(string file)
    {
        // Persisted timestamps use DateTimeOffset. A wall clock adjustment must never move a deadline.
        Assert.DoesNotContain("DateTime.UtcNow", File.ReadAllText(Path.Combine(Services(), file)));
    }
}
