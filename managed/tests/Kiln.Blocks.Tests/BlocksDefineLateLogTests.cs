// SPDX-License-Identifier: MIT
// The late-call log line names the member a mod author would search for. Blocks.Define's owner read (BlocksBridge.CallerOwner)
// logged a late call (a boot-time author's code after its OnBoot) as StationMenus.Define; it says Blocks.Define now.
using Kiln;
using Xunit;

namespace Kiln.BlockTests;

public sealed class BlocksDefineLateLogTests
{
    private sealed class LogBackend(List<string> lines) : IKilnBackend
    {
        public string Version => "0.2.0-dev.33";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { lock (lines) lines.Add(text); }
        public nint Service(string name, uint minVersion) => 0;
    }

    [Fact]
    public void A_late_Blocks_Define_is_logged_under_its_own_name()
    {
        var lines = new List<string>();
        var previous = Backend.Current;
        var outer = ModContext.CurrentMod;
        var boot = HostAccess.CreateContext(new ModInfo("late-define-log", "late-define-log", "1", ""), 0x9b01, "");
        boot.EndBoot();
        Backend.Current = new LogBackend(lines);
        ModContext.CurrentMod = boot;
        try
        {
            Assert.Equal(0x9b01ul, BlocksBridge.CallerOwner());  // its revoked owner, untracked (unchanged)
        }
        finally
        {
            ModContext.CurrentMod = outer;
            Backend.Current = previous;
        }
        Assert.Contains(lines, l => l.StartsWith("late-define-log: Blocks.Define was called after its OnBoot returned", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("StationMenus.Define", StringComparison.Ordinal));
        Assert.Equal(0, boot.RetiringHandlers);
    }
}
