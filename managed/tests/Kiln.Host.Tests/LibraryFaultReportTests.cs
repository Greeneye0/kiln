// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("mod guild threw in library market:api.quoted")]
    [InlineData("mod guild: its disable waits")]
    [InlineData("mod guild disabled after")]
    [InlineData("libraries: guild 1.0.0 uses market:api.quoted")]
    [InlineData("mod guild: what its disable waited for is over")]
    public void ALoggingFailureCannotDisableTheProviderOrBypassTheListenerFaultLimit(string? failAt)
    {
        foreach (var name in new[] { "Market", "Guild", "Shop", "Loyalty", "Ledger" }) Sample(name, true);
        var host = new FakeHost();
        using var manager = NewManager(host, new()
        {
            Libraries = LibraryTarget.Fixture, Faults = new FaultPolicy { Limit = 1 },
        });
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        var reports = 0;
        var errors = 0;
        var disabled = new List<ModDisabledEvent>();
        using var observer = Events.On<ModDisabledEvent>(disabled.Add);
        host.OnLine = text =>
        {
            if (text.Contains("Guild saw 85 gold")) throw new InvalidOperationException("listener failed");
            if (text.Contains("mod guild threw in library market:api.quoted")) reports++;
            if (failAt != null && errors == 0 && text.Contains(failAt))
            {
                errors++;
                throw new IOException("log failed");
            }
        };
        try
        {
            manager.Pre(Tick(1), []);
            manager.Pre(Tick(2), []);
        }
        finally { host.OnLine = null; }
        Assert.Equal(1, reports);
        Assert.Equal(failAt == null ? 0 : 1, errors);
        var guild = manager.Find("guild")!;
        Assert.True(guild.Disabled, host.Dump());
        Assert.Equal(1, guild.Faults);
        Assert.Equal(ModState.Disabled, Assert.Single(manager.Records, r => r.Key == "guild").State);
        var notice = Assert.Single(disabled);
        Assert.Equal(("guild", 1), (notice.Id, notice.Faults));
        Assert.All(manager.Mods.Where(m => m != guild), mod => Assert.Equal(0, mod.Faults));
        Assert.True(host.Has("Shop quote = 85 gold"), host.Dump());
        Assert.True(host.Has("Ledger saw 85 gold"), host.Dump());
        Assert.Contains(guild.Owner, host.Revoked);
        Assert.True(host.Has("Shop quote = 90 gold"), host.Dump());
        Assert.True(host.Has("Ledger saw 90 gold"), host.Dump());
        Assert.Contains("listener", notice.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("listener failed", notice.Reason);
        Assert.DoesNotContain("log failed", notice.Reason);
        Assert.Contains("market:api.quoted", notice.Reason);
        manager.UnloadAll("done");
    }
}

public sealed class LibraryFaultReportTests : LibraryHarness
{
    [Theory]
    [InlineData("notice", false)]
    [InlineData("notice", true)]
    [InlineData("call", false)]
    [InlineData("call", true)]
    [InlineData("invalid", false)]
    [InlineData("invalid", true)]
    [InlineData("post", false)]
    [InlineData("post", true)]
    public void ReportingAFailureHasNoCallRightsAndCannotAbortTheNextEntry(string kind, bool throwOnReport)
    {
        Plan(Package("station", "arrived/notice"), Package("archive", "read"),
            Package("board", "display", "station:arrived/notice archive:read"), Package("traveler", uses: "board:display"));
        var read = Key("archive:api.read");
        var display = Key("board:api.display");
        var arrived = Notice("station:api.arrived");
        LibraryNoticeSource<int> send = default;
        LibraryBinding<int, int> screen = default, data = default;
        int reads = 0, others = 0;
        LibraryStatus result = default, nested = default, posted = default;
        string? origin = null;
        Stage("station", api => send = api.Define(arrived));
        Stage("archive", api => api.Provide(read, value => { reads++; return LibraryAnswer<int>.Accept(value); }));
        Stage("board", api =>
        {
            data = api.Bind(read);
            api.Provide(display, _ => kind == "invalid" ? LibraryAnswer<int>.Accept(-1) : throw new InvalidOperationException());
            api.Subscribe(arrived, _ => throw new InvalidOperationException());
            api.Subscribe(arrived, _ => others++);
            ReportingFault = () =>
            {
                origin = api.Origin;
                nested = data.TryCall(api.World, 9).Status;
                posted = api.Post(api.World, _ => reads++);
                if (throwOnReport) throw new IOException("diagnostic unavailable");
            };
        });
        Stage("traveler", api => screen = api.Bind(display));
        Publish();

        if (kind == "notice")
        {
            Step("station", api => result = send.Publish(api.World, 1));
            Assert.Equal(LibraryStatus.Success, result);
            Assert.Equal(1, others);
        }
        else if (kind == "post")
        {
            Step("board", api =>
            {
                Assert.Equal(LibraryStatus.Success, api.Post(api.World, _ => throw new InvalidOperationException()));
                Assert.Equal(LibraryStatus.Success, api.Post(api.World, _ => others++));
            });
            Step("board", _ => others++);
            Assert.Equal(2, others);
        }
        else
        {
            Step("traveler", api => result = screen.TryCall(api.World, 1).Status);
            Assert.Equal(kind == "invalid" ? LibraryStatus.InvalidResponse : LibraryStatus.ProviderFault, result);
        }

        var charge = Assert.Single(Faults);
        Assert.Equal("board", charge.Owner);
        Assert.Equal(kind == "invalid" ? LibraryStatus.InvalidResponse : LibraryStatus.ProviderFault, charge.Status);
        Assert.Null(origin);
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, nested);
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, posted);
        Assert.Empty(Owner("board").Pending);
        Assert.Equal(0, reads);
        Step("board", api => Assert.Equal(3, data.TryCall(api.World, 3).Value));
        Assert.Equal(1, reads);
    }
}
