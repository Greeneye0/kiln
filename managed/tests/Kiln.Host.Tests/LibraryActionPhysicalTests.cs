// SPDX-License-Identifier: MIT
#if KILN_OBSERVATION_FIXTURE
#pragma warning disable KILNX036
using Xunit;
using static Kiln.Host.LibraryActionMode;
using static Kiln.Host.Tests.LibraryActionBridge;

namespace Kiln.Host.Tests;

public sealed partial class LibraryActionTests
{
    private (Code, uint) Run(LibraryActionBridge site, Link link, uint operation = 0, string user = "shop")
    {
        (Code, uint)? result = null;
        Step(user, _ => result = site.Run(link, operation));
        Assert.NotNull(result);
        return result.Value;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManagedFailureOrInvalidLaterEditReachesOneNativeFaultAndPublishesOnlyValidChanges(bool throws)
    {
        using var site = new LibraryActionBridge();
        Assert.Equal(0ul, site.Stage(Offer("shop"), Call, shortTable: true).Ticket);
        Assert.Equal(0, site.Live);
        var right = site.Stage(Offer("shop"), Call);
        var order = new List<string>();
        var first = site.Stage(Offer("auditor"), Before | Edit, 5, (ref Packet p) =>
        {
            order.Add($"{ModContext.CurrentMod?.Info.Id}/{Owner("auditor").Caller}/{Game.IsTickThread}/{p.Amount}");
            p.Amount += 3;
        });
        var bad = site.Stage(Offer("tax"), Before | Edit, 3, (ref Packet p) =>
        {
            order.Add($"bad/{p.Amount}");
            p.Item = 999;
            if (throws) throw new InvalidOperationException("private error");
            p.Amount = 0;
        });
        var sibling = site.Stage(Offer("tax"), Before | Edit, 1, (ref Packet p) => p.Amount++);
        var seen = site.Stage(Offer("orchard"), Observe, 0, (ref Packet p) =>
        {
            order.Add($"observe/{p.Item}/{p.Amount}/{p.Value}");
            p.Value = 8000;
        });
        Assert.False(site.Ready(right));
        Assert.Equal((Code.Closed, 0u), Run(site, right));
        site.Publish();
        Assert.True(site.Ready(right) && site.Ready(first) && site.Ready(bad) && site.Ready(seen));
        Assert.Equal((Code.Denied, 0u), Run(site, right, user: "auditor"));
        Assert.Equal((Code.Ok, 22u), Run(site, right));
        Assert.Equal(["auditor/shop/False/7", "bad/10", "observe/12/10/22"], order);
        Assert.False(site.Ready(bad) || site.Ready(sibling));
        Assert.True(site.Ready(first) && site.Ready(seen));
        Assert.Equal(1u, site.Faults);
        Assert.Equal(2, site.Notices);
        Assert.Equal(("tax", Entry, LibraryStatus.ProviderFault), Assert.Single(Faults));
        order.Clear();
        Assert.Equal((Code.Ok, 22u), Run(site, right));
        Assert.Equal(["auditor/shop/False/7", "observe/12/10/22"], order);
        Assert.Equal(2u, site.Originals);
        _grant.Proof.Hold();
        Assert.Equal((Code.Denied, 0u), Run(site, right));
        Assert.Equal(2u, site.Originals);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AManagedReplacementCannotRepeatOrSwallowAnOriginal(bool enter, bool unwind)
    {
        using var site = new LibraryActionBridge();
        var right = site.Stage(Offer("shop"), Call);
        Code? first = null, again = null;
        uint afterFlags = 0, observed = 0;
        ulong token = 0;
        Link? handler = null;
        handler = site.Stage(Offer("tax"), Override, 1, (ref Packet p) =>
        {
            token = p.Original;
            if (enter)
            {
                first = site.Run(handler!, 1, token).Item1;
                again = site.Run(handler!, 1, token).Item1;
            }
            p.Value = 99;
            throw new ApplicationException("not part of the result");
        });
        site.Stage(Offer("auditor"), After, 0, (ref Packet p) => afterFlags = p.Flags);
        site.Stage(Offer("auditor"), Observe, 0, (ref Packet p) => observed++);
        site.Publish();
        Assert.Equal(unwind ? (Code.Unwind, 0u) : (Code.Ok, 19u), Run(site, right, unwind ? 3u : 0u));
        Assert.NotEqual(0ul, token);
        if (enter)
        {
            Assert.Equal(unwind ? Code.Interrupted : Code.Ok, first);
            Assert.Equal(Code.Closed, again);
        }
        Assert.Equal((Code.Closed, 0u), site.Run(handler, 1, token));
        Assert.Equal(1u, site.Originals);
        Assert.Equal(unwind, (afterFlags & 8) != 0);
        Assert.Equal(unwind ? 0u : 1u, observed);
        Assert.Equal(1u, site.Faults);
        Assert.False(site.Ready(handler));
        Assert.Equal("tax", Assert.Single(Faults).Owner);
    }

    [Fact]
    public void AManagedCancellationDoesNotCleanUpASecondUnenteredPair()
    {
        using var site = new LibraryActionBridge();
        var order = new List<string>();
        var right = site.Stage(Offer("shop"), Call);
        site.Stage(Offer("tax"), Before, 30, (ref Packet _) => order.Add("in"),
            (ref Packet p) => order.Add($"cleanup/{p.Flags}/{p.Value}"));
        site.Stage(Offer("tax"), Before, 10, (ref Packet _) => order.Add("miss"),
            (ref Packet _) => order.Add("bad-cleanup"));
        site.Stage(Offer("auditor"), Before | Cancel, 20, (ref Packet p) =>
        {
            order.Add("deny");
            p.Cancel = 1;
            p.Value = 31;
        });
        site.Stage(Offer("orchard"), Observe, 0, (ref Packet p) => order.Add($"final/{p.Value}"));
        site.Publish();
        Assert.Equal((Code.Cancelled, 31u), Run(site, right));
        Assert.Equal(["in", "deny", "cleanup/1/31", "final/31"], order);
        Assert.Equal(0u, site.Originals);
        Assert.Empty(Faults);
    }

    [Fact]
    public void TheDeclaredTapOnlyChangesTheAmountAndDoesNotReenterAReplacementWorld()
    {
        using var site = new LibraryActionBridge();
        var links = new List<uint>();
        var write = site.Stage(Offer("tax"), Tap | EditTap, 10, (ref Packet p) => p.Amount += 10);
        site.Stage(Offer("auditor"), Tap, 5, (ref Packet p) => { links.Add(p.Amount); p.Amount = 99; });
        site.Publish();
        Assert.Equal((Code.Ok, 17u), Run(site, write, 2));
        Assert.Equal([17u], links);
        Assert.Null(Owner("tax").Close());
        Assert.False(site.Ready(write));
        Assert.Equal((Code.Ok, 7u), Run(site, write, 2));
        Assert.Equal([17u, 7u], links);
        Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
        Assert.Equal((Code.Ok, 7u), Run(site, write, 2));
        Assert.Equal([17u, 7u], links);
        Assert.Empty(Faults);
    }
}
#endif
