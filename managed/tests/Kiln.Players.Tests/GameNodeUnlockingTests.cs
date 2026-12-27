// SPDX-License-Identifier: MIT
// kiln#393: cancelable GameNodeUnlockingEvent and player refusal delivery.
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.PlayerTests;

public sealed class GameNodeUnlockingTests : IDisposable
{
    // A class that ran before may have started the skills service, which registers this event with a capability that no
    // test has. Which class runs first depends on the checkout's path.
    public GameNodeUnlockingTests() => Reset();

    public void Dispose() => Reset();

    private static unsafe void Reset()
    {
        GameNodeUnlockingHost.ResetForTests();
        SkillsNative.UseForTests(null);
    }

    [Fact]
    public void EventAllowsByDefaultAndCancelsWithCustomOrDefaultReason()
    {
        GameNodeUnlockingHost.PoolLookup = id => id == 0xdeadbeefu ? "utility" : null;
        var seen = new List<GameNodeUnlockingEvent>();
        using var sub = Events.On<GameNodeUnlockingEvent>(ev =>
        {
            seen.Add(ev);
            if (ev.NodeId == 0xdeadbeefu)
            {
                ev.Reason = "Need Utility mastery";
                ev.Cancel();
            }
            else if (ev.NodeId == 0x11112222u)
            {
                ev.Reason = "   ";
                ev.Cancel();
            }
        });

        var ok = GameNodeUnlockingHost.Evaluate(new EntityId(7), 0xaaaa0001u, 0, 0, 2, isShadow: false);
        Assert.True(ok.Allow);
        Assert.Equal("", ok.Reason);

        var veto = GameNodeUnlockingHost.Evaluate(new EntityId(7), 0xdeadbeefu, 1, 3, 2, isShadow: true);
        Assert.False(veto.Allow);
        Assert.Equal("Need Utility mastery", veto.Reason);

        var blank = GameNodeUnlockingHost.Evaluate(new EntityId(7), 0x11112222u, 0, 0, 1, isShadow: false);
        Assert.False(blank.Allow);
        Assert.Equal("refused", blank.Reason);

        Assert.Equal(3, seen.Count);
        Assert.Equal(2, seen[1].NextLevel);
        Assert.Equal("utility", seen[1].Pool);
        Assert.True(seen[1].IsShadow);
        Assert.False(string.IsNullOrWhiteSpace(seen[1].DisplayName));
        Assert.Null(seen[0].Pool);
    }

    [Fact]
    public unsafe void WriteUtf8RespectsCapacityAndMultibyteBoundary()
    {
        var buf = new byte[10];
        fixed (byte* p = buf)
        {
            // "é" is 2 UTF-8 bytes; 5 of them = 10 bytes, cap 10 allows at most 9 bytes -> must stop at 8 bytes (4 chars)
            GameNodeUnlockingHost.WriteUtf8("ééééé", p, 10);
            var len = 0;
            while (len < buf.Length && buf[len] != 0) len++;
            Assert.Equal(8, len);
            Assert.Equal("éééé", Encoding.UTF8.GetString(buf, 0, len));
        }
    }

    [Fact]
    public unsafe void UnlockRefusalStructLayoutMatchesNativeAbi()
    {
        // uint64 seq (8) + uint32 world (4) + uint32 entity (4) + uint32 node (4) + char[192] (192) = 212 -> padded to 216
        Assert.Equal(216, sizeof(SkillsNative.UnlockRefusal));
        Assert.Equal(272, sizeof(SkillsNative.Table10));
        Assert.Equal(304, sizeof(SkillsNative.Table10Guard));
    }

    [Fact]
    public void NotifyPlayerDeliversReasonThroughOverrideAndTriggersRemoteResyncForNonZeroNode()
    {
        var delivered = new List<(EntityId Player, uint Node, string Reason)>();
        var resynced = new List<(EntityId Player, uint Node)>();
        GameNodeUnlockingHost.NotifyOverride = (p, n, r) => delivered.Add((p, n, r));
        GameNodeUnlockingHost.ResyncOverrideForTests = (p, n) => resynced.Add((p, n));

        GameNodeUnlockingHost.NotifyPlayer(new EntityId(42), 0x12345678u, "Not enough Utility points");
        // node == 0 is a login-reset notice: still delivered to player, does not trigger per-node unlock resync.
        GameNodeUnlockingHost.NotifyPlayer(new EntityId(42), 0u, "Tree reset for free");

        Assert.Equal(2, delivered.Count);
        Assert.Equal((new EntityId(42), 0x12345678u, "Not enough Utility points"), delivered[0]);
        Assert.Equal((new EntityId(42), 0u, "Tree reset for free"), delivered[1]);
        Assert.Single(resynced);
        Assert.Equal((new EntityId(42), 0x12345678u), resynced[0]);
    }

    [Fact]
    public void The_login_guards_trim_reason_is_put_into_words_and_any_other_reason_stays()
    {
        KilnText.ResetForTests();
        Assert.Equal("Your skills now cost more than your skill points, so 1 skill level was given back. The rest stays as it is.",
            GameNodeUnlockingHost.Words("@talents.trimmed:1"));
        Assert.Equal("Your skills now cost more than your skill points, so 12 skill levels were given back. The rest stays as it is.",
            GameNodeUnlockingHost.Words("@talents.trimmed:12"));
        Assert.Equal("Not enough Utility points", GameNodeUnlockingHost.Words("Not enough Utility points"));
        Assert.Equal("@talents.trimmed:many", GameNodeUnlockingHost.Words("@talents.trimmed:many"));
    }

    [Fact]
    public void ThrowingHandlerIsIsolatedAndLaterHandlerCanStillCancel()
    {
        using var sub1 = Events.On<GameNodeUnlockingEvent>(_ => throw new InvalidOperationException("bad handler"));
        using var sub2 = Events.On<GameNodeUnlockingEvent>(ev =>
        {
            ev.Reason = "blocked by second handler";
            ev.Cancel();
        });

        var result = GameNodeUnlockingHost.Evaluate(new EntityId(9), 0x55550001u, 0, 1, 2, isShadow: true);
        Assert.False(result.Allow);
        Assert.Equal("blocked by second handler", result.Reason);
    }

    [Fact]
    public void SoleThrowingHandlerAllowsUnlockWithoutCrashing()
    {
        using var sub = Events.On<GameNodeUnlockingEvent>(_ => throw new InvalidOperationException("boom"));

        var result = GameNodeUnlockingHost.Evaluate(new EntityId(9), 0x55550002u, 0, 0, 1, isShadow: false);
        Assert.True(result.Allow);
        Assert.Equal("", result.Reason);
    }
}
