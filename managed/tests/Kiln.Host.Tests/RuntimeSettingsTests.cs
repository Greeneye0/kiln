// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>The .NET settings Kiln starts with: no heap limit, and a region range the GC can reserve anywhere. The library
/// checker keeps the 2.5 GB of 0.2.0-dev.33.28: it has no native host that looks for a smaller one first.</summary>
public sealed class RuntimeSettingsTests : ModsFixture
{
    private const long HostRange = 16L << 30, CheckerRange = 5L << 29;

    private static Dictionary<string, string> Options(string project, [CallerFilePath] string self = "") =>
        XDocument.Load(Path.Combine(Path.GetDirectoryName(self)!, "..", "..", project, project + ".csproj"))
            .Descendants("RuntimeHostConfigurationOption")
            .ToDictionary(o => o.Attribute("Include")!.Value, o => o.Attribute("Value")!.Value);

    private static void NoLimit(Dictionary<string, string> options, long range)
    {
        Assert.DoesNotContain(options.Keys, k => k.StartsWith("System.GC.HeapHardLimit", StringComparison.Ordinal));
        Assert.Equal(range, long.Parse(options["System.GC.RegionRange"]));
    }

    [Theory]
    [InlineData("Kiln.Host", HostRange)]
    [InlineData("Kiln.LibraryCheck", CheckerRange)]
    public void No_heap_limit_and_a_fixed_region_range(string project, long range) => NoLimit(Options(project), range);

    [Fact]
    public void The_built_checker_starts_with_the_same()
    {
        var directory = SampleOutput("Kiln.LibraryCheck");
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "Kiln.LibraryCheck.runtimeconfig.json")));
        NoLimit(config.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.ToString()), CheckerRange);
    }
}
