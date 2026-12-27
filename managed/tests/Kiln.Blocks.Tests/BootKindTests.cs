// SPDX-License-Identifier: MIT
using System.Text.RegularExpressions;
using Kiln.Blocks;
using Xunit;

namespace Kiln.BlockTests;

/// <summary>What <see cref="BootDefinitions"/> stages against the kinds kiln.boot takes (native/core/src/services/boot_service.cpp): one
/// that is missing there is refused in the game, whatever the block holds.</summary>
public sealed class BootKindTests
{
    [Fact]
    public void Kiln_boot_takes_every_kind_a_mod_can_stage()
    {
        var source = File.ReadAllText(Path.Combine(BlockRangeTests.Repo(), "native/core/src/services/boot_service.cpp"));
        var list = Regex.Match(source, @"constexpr const char\* kKinds\[\] = \{(.*?)\};", RegexOptions.Singleline).Groups[1].Value;
        var taken = Regex.Matches(Regex.Replace(list, "//.*", ""), "\"([A-Za-z]+)\"").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Contains("statuses", taken);
        Assert.Empty(BootDefinitions.Kinds.Values.Except(taken));
        Assert.Empty(BootDefinitions.NotYet.Except(taken));
    }
}
