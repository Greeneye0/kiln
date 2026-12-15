// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Hooks.Tests;

/// <summary>Every mod reaches the same capability checks, with or without legacy flags.</summary>
[Collection("kiln.hooks state")]
public sealed class GateTests
{
    static readonly ModContext Plain = TestMods.Make("plain-mod", advanced: false);
    static readonly ModContext Advanced = TestMods.Make("advanced-mod", advanced: true);

    public GateTests() => FakeRegistry.Uninstall();

    [Fact]
    public void BothManifestStylesReachTheSameCapabilityCheck()
    {
        foreach (var mod in new[] { Plain, Advanced })
        {
            var e = Assert.Throws<KilnUnavailableException>(() => TestMods.As(mod, () => Memory.Read<int>(0x1000)));
            Assert.Equal("kiln.hooks", e.Capability);
        }
    }

    [Fact]
    public void OutsideAnyModTheGateAsksForAMod()
    {
        var e = Assert.Throws<InvalidOperationException>(() => TestMods.As(null, () => Memory.Read<int>(0x1000)));
        Assert.Equal("Memory.Read must be called from a mod (on the tick thread or in OnLoad)", e.Message);
    }

    [Theory]
    [InlineData(typeof(OriginalCode), "Read")]
    [InlineData(typeof(OriginalCode), "FindUnique")]
    [InlineData(typeof(OriginalCode), "TryFindUnique")]
    [InlineData(typeof(Keep), "Block")]
    [InlineData(typeof(Keep), "Span")]
    public void BuildSpecificMembersRetainTheirApiClassification(Type type, string member)
    {
        var method = type.GetMethod(member)!;
        Assert.True(method.IsDefined(typeof(AdvancedApiAttribute), inherit: false), $"{type.Name}.{member} lacks AdvancedApi");
    }

    [Fact]
    public void OriginalCodeNeedsAModButNoOptIn()
    {
        foreach (var mod in new[] { Plain, Advanced })
            TestMods.As(mod, () =>
            {
                if (OperatingSystem.IsWindows())
                {
                    // past the gate: the Windows test host is a real PE process that ASLR relocated, so the exe view is
                    // available (a mapped ImageBase the loader rewrote is not a different build); 0x1000 is outside it
                    Assert.True(OriginalCode.Available);
                    Assert.Throws<ArgumentOutOfRangeException>(() => OriginalCode.Read(0x1000, 4));
                    Assert.Throws<KeyNotFoundException>(() => OriginalCode.FindUnique("48 8B"));
                    Assert.False(OriginalCode.TryFindUnique("48 8B", out _, out var many));
                    Assert.EndsWith("matches; narrow it", many);
                    return;
                }
                // past the gate: this test host is no Windows process, so the exe view is unavailable (not the gate's text)
                var read = Assert.Throws<InvalidOperationException>(() => OriginalCode.Read(0x1000, 4));
                Assert.StartsWith("OriginalCode: the exe could not be read", read.Message);
                Assert.Throws<KeyNotFoundException>(() => OriginalCode.FindUnique("48 8B"));
                Assert.False(OriginalCode.TryFindUnique("48 8B", out _, out var why));
                Assert.StartsWith("the exe could not be read", why);
            });
        Assert.Throws<InvalidOperationException>(() => TestMods.As(null, () => OriginalCode.Read(0x1000, 4)));
    }

    [Fact]
    public void KeepNeedsAModButNoOptIn()
    {
        var key = "tests.gate." + Guid.NewGuid();
        foreach (var mod in new[] { Plain, Advanced })
            TestMods.As(mod, () =>
            {
                Assert.NotEqual(0, Keep.Block(key, 8));
                Assert.Equal(2, Keep.Span<int>(key, 2).Length);
            });
        Assert.Throws<InvalidOperationException>(() => TestMods.As(null, () => Keep.Block(key, 8)));
    }
}
