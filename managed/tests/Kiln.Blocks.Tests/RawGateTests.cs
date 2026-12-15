// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Blocks.Tests;

[CollectionDefinition("raw gates", DisableParallelization = true)]
public sealed class RawGatesCollection;

[Collection("raw gates")]
public sealed class RawGateTests
{
    internal static readonly ModContext Plain =
        HostAccess.CreateContext(new ModInfo("plain-mod", "Plain", "1.0.0", "no-such-folder"), 0, "no-such-folder");
    internal static readonly ModContext Coremod =
        HostAccess.CreateContext(new ModInfo("coremod", "Coremod", "1.0.0", "no-such-folder") { Advanced = true }, 0, "no-such-folder");

    internal static T As<T>(ModContext? mod, Func<T> f)
    {
        var outer = HostAccess.Current;
        HostAccess.Current = mod;
        try { return f(); }
        finally { HostAccess.Current = outer; }
    }

    internal static void As(ModContext? mod, Action f) => As<object?>(mod, () => { f(); return null; });

    [Fact]
    public void JobsRequireAModAndKeepCapabilityChecks()
    {
        foreach (var mod in new[] { Plain, Coremod })
        {
            var e = Assert.Throws<KilnUnavailableException>(() => As(mod, () => Arsenals.JobHandler(7, 0)));
            Assert.Equal("kiln.creatures", e.Capability);
            As(mod, () =>
            {
                Assert.NotNull(Is.Job(7, 1));
                Assert.NotNull(Act.Job(7));
            });
        }
        Assert.Throws<InvalidOperationException>(() => As(null, () => Arsenals.JobHandler(7, 0)));
        Assert.Throws<InvalidOperationException>(() => As(null, () => Is.Job(7)));
        // the other kinds stay open to every mod
        As(Plain, () => Assert.NotNull(Is.Named("x")));
    }
}
