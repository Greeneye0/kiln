// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;
using static Kiln.Host.LibraryActionMode;
using static Kiln.Host.LibrarySiteCatalog;

namespace Kiln.Host.Tests;

public sealed partial class LibraryActionTests : LibraryHarness
{
    private const string Entry = "orchard:api.amount";
    private readonly LibrarySiteCatalogTests.Source _source = new();
    private readonly LibraryActionShape _shape = new(LibraryActionShape.All);
    private readonly LibrarySiteCatalog _catalog;
    private readonly Request _request;
    private readonly LibraryRuntime.Member _anchor;
    private readonly Grant _grant;
    private LibraryBinding<int, int> _amount;
    private Action<ModLibraries>? _duringAmount;
    private LibraryRuntime.ActionOffer Offer(string owner, LibraryActionMode allowed = LibraryActionShape.All) =>
        new(Owner(owner), _anchor, _grant, allowed);

    public LibraryActionTests()
    {
        _catalog = new(_source, 1, syntheticActions: true);
        Plan(Package("orchard", "amount/call/mutation", advanced: true),
             Package("shop", uses: "orchard:amount/call/mutation", advanced: true),
             Package("auditor", uses: "orchard:amount/call/mutation", advanced: true),
             Package("tax", uses: "orchard:amount/call/mutation", advanced: true),
             Package("ordinary", uses: "orchard:amount/call/mutation"));
        var provider = Stage("orchard", a =>
        {
            Assert.Throws<InvalidOperationException>(() => a.Provide(Key(Entry), LibraryAnswer<int>.Accept));
            a.Provide(Key(Entry), value =>
            {
                _duringAmount?.Invoke(a);
                return LibraryAnswer<int>.Accept(value);
            });
        });
        _anchor = provider.Members[Entry];
        Stage("shop", a => _amount = a.Bind(Key(Entry)));
        foreach (var name in new[] { "auditor", "tax", "ordinary" }) Stage(name, _ => { });
        Publish();
        var alias = LibrarySiteCatalogTests.Alias("orchard", provider.Generation, tap: true);
        _request = alias with
        {
            Version = provider.Mod.Manifest.Version, Entry = alias.Entry with { Id = Entry }, Action = _shape,
        };
        _source.Override = request => _source.Verify(request) with
        {
            Abi = LibraryActionShape.Abi, Modes = _shape.Canonical,
            Taps = [new("orchard/tap", "sig/orchard/tap", new(200, 3), "amount:u32:write")],
        };
        _grant = Assert.Single(_catalog.Reserve([_request]).Accepted.Values);
        Assert.True(_catalog.Publish([_grant]));
    }

    [Fact]
    public void ANewPhysicalCallRequiresALiveOriginEvenInsideAnAdmittedContinuation()
    {
        using var lease = Runtime.BindAction(Offer("orchard"), Call, () => { });
        Assert.NotNull(lease);
        Assert.True(lease.AcquireContext());
        var results = new List<bool>();
        void Enter()
        {
            bool admitted = lease.Enter();
            results.Add(admitted);
            if (admitted) lease.Exit();
        }
        LibraryStatus posted = default;
        _duringAmount = api => posted = api.Post(api.World, _ =>
        {
            Enter();
            Owner("shop").Close();
            Enter();
        });
        Step("shop", api => Assert.Equal(2, _amount.TryCall(api.World, 2).Value));
        Assert.Equal(LibraryStatus.Success, posted);
        Step("orchard", _ => Enter());
        lease.Released();
        Assert.Equal([true, false, true], results);
        Assert.Empty(Faults);
    }

    [Fact]
    public void APhysicalEntryChecksTheLiveCallStackBeforeTheProviderReturns()
    {
        using var lease = Runtime.BindAction(Offer("orchard"), Call, () => { });
        Assert.NotNull(lease);
        Assert.True(lease.AcquireContext());
        var results = new List<bool>();
        void Enter()
        {
            bool admitted = lease.Enter();
            results.Add(admitted);
            if (admitted) lease.Exit();
        }
        _duringAmount = _ =>
        {
            Enter();
            Owner("shop").Close();
            Enter();
        };
        Step("shop", api => Assert.Equal(2, _amount.TryCall(api.World, 2).Value));
        Step("orchard", _ => Enter());
        lease.Released();
        Assert.Equal([true, false, true], results);
        Assert.Empty(Faults);
    }

    [Fact]
    public void TheProfileAndEveryIndividualRightAreSeparatelyRequired()
    {
        var standard = new LibrarySiteCatalog(_source, 1);
        Assert.False(standard.Publish(standard.Reserve([_request]).Accepted.Values));
        Assert.Null(Runtime.BindAction(Offer("ordinary"), Call, () => { }));
        Assert.Null(Runtime.BindAction(Offer("shop", Observe), Call, () => { }));
        Assert.Null(Runtime.BindAction(Offer("shop"), Edit, () => { }));
        Assert.Null(Runtime.BindAction(Offer("shop"), Cancel, () => { }));
        Assert.Null(Runtime.BindAction(Offer("shop"), EditTap, () => { }));
        Assert.Null(Runtime.BindAction(Offer("shop"), Call | Before, () => { }));
        Assert.Null(Runtime.BindAction(Offer("shop"), (LibraryActionMode)512, () => { }));
        var baseline = _source.Resolve(_request)!;
        Assert.False(_shape.Accepts(baseline with { Modes = "observe" }));
        Assert.False(_shape.Accepts(baseline with { Taps = [] }));
        Assert.False(_shape.Accepts(baseline with { Taps = [baseline.Taps[0] with { Prerequisite = "amount:u32:read" }] }));
        Assert.False(_shape.Accepts(baseline with { Abi = "win64(u32):void" }));
        Assert.False(_shape.Accepts(baseline with { Thread = "worker" }));
        Assert.False(_shape.Accepts(baseline with { Guard = "trusted" }));
        Assert.False(_shape.Accepts(baseline with { Side = "client" }));
        _grant.Proof.Hold();
        Assert.Null(Runtime.BindAction(Offer("shop"), Call, () => { }));
    }

    [Fact]
    public void DirectEntryRequiresARealTickAndReturningToTheSameWorldCannotReviveIt()
    {
        int closed = 0;
        using var lease = Runtime.BindAction(Offer("shop"), Call, () => closed++);
        Assert.NotNull(lease);
        Assert.True(lease.AcquireContext());
        Assert.False(lease.Enter());
        bool foreign = true, active = false, blocked = false;
        Step("auditor", _ => foreign = lease.Enter());
        Assert.False(foreign);
        Step("shop", _ =>
        {
            active = lease.Enter();
            if (!active) return;
            blocked = !_catalog.FindCore(new(200, 1));
            lease.Exit();
        });
        Assert.True(active && blocked);
        Assert.True(_catalog.FindCore(new(200, 1)));
        Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
        Step("shop", _ => active = lease.Enter());
        Assert.False(active);
        Assert.NotNull(Owner("shop").Close());
        Assert.Equal(1, closed);
        lease.Released();
        Assert.Null(Owner("shop").Close());
    }

    [Fact]
    public void APhysicalFailureCannotReuseTheCallerOrLeakItsLogicalContext()
    {
        using var lease = Runtime.BindAction(Offer("auditor"), Before | Edit, () => { });
        Assert.NotNull(lease);
        Assert.True(lease.AcquireContext());
        var local = new AsyncLocal<string?>();
        LibraryStatus nested = default, posted = default;
        string? origin = null;
        Step("shop", api =>
        {
            local.Value = "caller";
            ReportingFault = () =>
            {
                origin = api.Origin;
                nested = _amount.TryCall(api.World, 1).Status;
                posted = api.Post(api.World, _ => { });
                throw new IOException("report unavailable");
            };
            Assert.True(lease.Enter());
            try
            {
                Assert.False(lease.Visit(() =>
                {
                    local.Value = "failed observer";
                    throw new InvalidOperationException("observer failed");
                }));
                Assert.Equal("caller", local.Value);
                Assert.Equal("shop", api.Origin);
                Assert.True(_amount.TryCall(api.World, 2).Succeeded);
            }
            finally { lease.Exit(); }
        });
        lease.Released();
        Assert.True(lease.Failed);
        Assert.Equal("auditor", Assert.Single(Faults).Owner);
        Assert.Null(origin);
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, nested);
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, posted);
    }

    [Fact]
    public void ACallbackHasTheExecutingOwnersContextAndNoTickAuthority()
    {
        using var lease = Runtime.BindAction(Offer("auditor"), Before | Edit, () => { });
        Assert.NotNull(lease);
        Assert.True(lease.AcquireContext());
        bool observed = false, restored = false;
        LibraryStatus scheduled = default;
        Step("shop", _ =>
        {
            Assert.True(lease.Enter());
            try
            {
                observed = lease.Visit(() =>
                {
                    Assert.Equal("auditor", ModContext.CurrentMod?.Info.Id);
                    Assert.Equal("shop", Owner("auditor").Caller);
                    scheduled = Owner("auditor").Post(Owner("auditor").Capture(), _ => { });
                    Assert.False(Game.IsTickThread);
                    Assert.Null(SynchronizationContext.Current);
                });
                restored = ModContext.CurrentMod?.Info.Id == "shop" && Game.IsTickThread;
            }
            finally { lease.Exit(); }
        });
        Assert.True(observed && restored);
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, scheduled);
        Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
        Runtime.WorldChanged(LibraryRole.Authority, 3, "world-a");
        Step("shop", _ => observed = lease.Enter());
        Assert.False(observed);
        lease.Released();
    }
}
