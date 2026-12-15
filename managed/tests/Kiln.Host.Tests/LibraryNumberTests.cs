// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;
using static Kiln.Host.Tests.LibraryVectorTests;

namespace Kiln.Host.Tests;

public sealed class LibraryNumberTests : LibraryHarness
{
    private sealed class Source : ILibraryNumberSource, ILibraryNumberWatch
    {
        internal AppliedNumber State = new(1, 100, SemVersion.Parse("0.3.2"), 1, 1000, 100, "number", "now", 0, false, false);
        internal bool Missing;
        internal int Reads, Attached;

        public ILibraryNumberWatch? Attach(LibraryNumber input, string digest)
        {
            Assert.Equal("market:prices", input.Registry);
            Assert.Equal(64, digest.Length);
            Attached++;
            return Missing ? null : this;
        }
        public bool Current(ulong revision) => revision != 0 && revision == State.Revision;
        public AppliedNumber? Read() { Reads++; return State; }
    }

    private const string Query = "market:api.quote";
    private readonly Source _source;
    private LibraryBinding<(string, long), long> _binding;
    private int _reached;
    private Action<ModLibraries>? _during;
    private bool _decline;
    public LibraryNumberTests() : this(new Source()) { }
    private LibraryNumberTests(Source source) : base(null, source) => _source = source;

    private ModCandidate Market()
    {
        var folder = Install("MarketPrices", "market");
        Directory.CreateDirectory(Path.Combine(folder, "registries"));
        File.WriteAllText(Path.Combine(folder, "registries/prices.json"),
            Fixture("../../../mods/samples/Community/MarketPrices/registries/prices"));
        var c = ModCandidate.Read(folder);
        Assert.Null(c.Error);
        return c;
    }

    private LibraryCall<(string, long), long> Quote => new(Query, Shape(Query));

    private void Open(string phase = "now", bool edit = true, bool effective = true, bool present = true)
    {
        var market = Market();
        // These are unit controls on the parsed pins. The packaged proof uses the unchanged
        // on-disk contract and actual native declaration.
        var fields = market.Manifest!.Libraries!.Numbers;
        var pin = fields[Query];
        fields[Query] = pin with { Applies = phase, Contributor = edit ? pin.Contributor : null,
            Key = edit ? pin.Key : null, Effective = effective };
        _source.State = _source.State with { Applies = phase };
        var shop = LibraryManifestTests.Candidate(Fixture("shop"));
        if (present)
        {
            Plan(Package("rates", "supply"), market, shop);
            var contributor = Stage("rates", lib => lib.Provide(Key("rates:api.supply"), x => LibraryAnswer<int>.Accept(x)));
            _source.State = _source.State with { Contributor = contributor.Mod.Owner, Accepted = true, Effective = true, Revision = 2 };
        }
        else Plan(market, shop);
        Stage("market", lib =>
        {
            lib.Define(new LibraryModifier<string, long>("market:api.discount", Shape("market:api.discount")));
            lib.Define(new LibraryNotice<long>("market:api.quoted", Shape("market:api.quoted")));
            lib.ProvideFromNumber(Quote, (request, percent) =>
            {
                _reached++;
                _during?.Invoke(lib);
                if (_decline) return LibraryAnswer<long>.Reject();
                return LibraryAnswer<long>.Accept(request.Item2 * percent / 100);
            });
        });
        Stage("shop", lib => _binding = lib.Bind(Quote));
        Publish();
    }

    private LibraryResult<long> Call()
    {
        LibraryResult<long> result = default;
        Step("shop", lib => result = _binding.TryCall(lib.World, ("market:gold", 100L)));
        Assert.Empty(Faults);
        return result;
    }

    [Fact]
    public void ARefusedPriceStillRequiresItsOriginalAppliedInputs()
    {
        Open();
        _decline = true;
        Assert.Equal(LibraryStatus.Rejected, Call().Status);
        _during = _ => _source.State = _source.State with { Revision = 3, Accepted = false, Effective = false };
        var result = Call();
        Assert.Equal(LibraryStatus.Unavailable, result.Status);
        Assert.Equal(LibraryOutcome.Uncertain, result.Outcome);
        Assert.Equal(2, _reached);
    }

    [Fact]
    public void OnlyIdenticalColdInputBytesCanRemainInTheSameStage()
    {
        var market = Market();
        var path = Path.Combine(market.Directory, "registries/prices.json");
        var schema = File.ReadAllText(path);
        File.WriteAllText(path, schema.Replace("100}", "101}").Replace("\"default\":101", "\"default\":100"));
        var revised = ModCandidate.Read(market.Directory);
        Assert.Null(revised.Error);
        Assert.NotEqual(market.LibraryDigest, revised.LibraryDigest);
        File.WriteAllText(path, schema.Replace("price\"", "cost\""));
        Assert.Contains("price", ModCandidate.Read(market.Directory).Error);
        File.Delete(path);
        Assert.Contains("missing registries/prices.json", ModCandidate.Read(market.Directory).Error);
    }

    [Theory]
    [InlineData("now")]
    [InlineData("worldLoad")]
    [InlineData("restart")]
    public void ReapplicationRequiresItsOwnBoundary(string phase)
    {
        Open(phase, edit: false, present: false);
        if (phase == "worldLoad")
        {
            Assert.Equal(LibraryStatus.Pending, Call().Status);
            Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
        }
        Assert.Equal(100, Call().Value);
        Assert.Equal(100, Call().Value);
        Assert.Equal(1, _source.Reads);
        _source.State = _source.State with { Revision = 3, Value = 120 };
        Assert.Equal(LibraryStatus.Pending, _binding.Status);
        if (phase == "now") Assert.Equal(120, Call().Value);
        else
        {
            Runtime.WorldChanged(LibraryRole.Client, 3, "client");
            Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
            Assert.Equal(LibraryStatus.Pending, Call().Status);
            Runtime.WorldChanged(LibraryRole.Authority, 3, "world-c");
            if (phase == "worldLoad") Assert.Equal(120, Call().Value);
            else
            {
                Assert.Equal(LibraryStatus.Pending, Call().Status);
                Assert.Equal(1, _source.Reads);
            }
        }
        Assert.Equal(1, _source.Attached);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EqualOverrideAndRevertAreIndependentOfPriceAndOrdinaryListeners(bool effective)
    {
        Open(effective: effective);
        Assert.Equal(100, Call().Value);
        _source.State = _source.State with { Revision = 3, Effective = false };
        Assert.Equal(effective ? LibraryStatus.Unavailable : LibraryStatus.Success, Call().Status);
        _source.State = _source.State with { Revision = 4, Accepted = false };
        Assert.Equal(LibraryStatus.Unavailable, Call().Status);
        var before = _reached;
        _source.State = _source.State with { Revision = 5, Contributor = 999, Accepted = true, Effective = true };
        Assert.Equal(LibraryStatus.Unavailable, Call().Status);
        Assert.Equal(before, _reached);
        _source.State = _source.State with { Revision = 6, Contributor = Owner("rates").Mod.Owner };
        Assert.Equal(100, Call().Value);
        Owner("rates").Close();
        Assert.Equal(LibraryStatus.Unavailable, Call().Status);
    }

    [Fact]
    public void RefuseReturnAndNestedWorkOnLossIncludingSameValueReinstall()
    {
        Open();
        int runs = 0;
        LibraryStatus first = default, second = default;
        _during = lib =>
        {
            first = lib.Post(lib.World, _ => runs++);
            _source.State = _source.State with { Revision = 3, Accepted = false, Effective = false };
            second = lib.Post(lib.World, _ => runs++);
        };
        var interrupted = Call();
        Assert.Equal(LibraryStatus.Unavailable, interrupted.Status);
        Assert.Equal(LibraryOutcome.Uncertain, interrupted.Outcome);
        Assert.Contains("Do not replay", interrupted.Remedy);
        Assert.Throws<InvalidOperationException>(() => interrupted.Value);
        var refused = Call();
        Assert.Equal(LibraryStatus.Unavailable, refused.Status);
        Assert.Equal(LibraryOutcome.NeverEntered, refused.Outcome);
        Assert.Equal(1, _reached);
        Assert.Equal(LibraryStatus.Success, first);
        Assert.Equal(LibraryStatus.Unavailable, second);
        _source.State = _source.State with { Revision = 4, Accepted = true, Effective = true };
        Step("market", _ => { });
        Assert.Equal(0, runs);
        _during = lib => lib.Post(lib.World, _ => runs++);
        Assert.Equal(100, Call().Value);
        Step("market", _ => { });
        Assert.Equal(1, runs);
        Assert.Empty(Faults);
    }

    [Fact]
    public void LosingProofBetweenTwoCallsCannotWaitForTickApplication()
    {
        Open();
        var statuses = new List<LibraryStatus>();
        Step("shop", lib =>
        {
            LibraryStatus Use() => _binding.TryCall(lib.World, ("market:gold", 100L)).Status;
            statuses.Add(Use());
            _source.State = _source.State with { Revision = 3, Accepted = false, Effective = false };
            statuses.Add(Use());
            _source.State = _source.State with { Revision = 4, Accepted = true, Effective = true };
            statuses.Add(Use());
        });
        Assert.Equal([LibraryStatus.Success, LibraryStatus.Pending, LibraryStatus.Pending], statuses);
        Assert.Equal(1, _reached);
        Assert.Equal(100, Call().Value);
        Assert.Equal(2, _reached);
    }

    [Fact]
    public void ActiveSchemaIsCheckedIndependentlyFromThePackage()
    {
        Open();
        var original = _source.State;
        ulong rev = 2;
        foreach (var bad in new[] { original with { Version = SemVersion.Parse("0.4.0") },
            original with { Version = SemVersion.Parse("0.3.1") }, original with { Minimum = 0 },
            original with { Maximum = 999 }, original with { Fallback = 99 }, original with { Value = 1001 },
            original with { Ops = "set" }, original with { Applies = "restart" } })
        {
            _source.State = bad with { Revision = ++rev };
            Assert.Equal(LibraryStatus.Unavailable, Call().Status);
        }
        Assert.Equal(0, _reached);
        _source.State = original with { Revision = ++rev, Version = SemVersion.Parse("0.3.4") };
        Assert.Equal(100, Call().Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NeitherMissingDataNorAnAbsentContributorCanUseAFormallyValidDefault(bool missing)
    {
        _source.Missing = missing;
        Open(present: missing);
        _source.State = _source.State with { Contributor = 5678, Accepted = true, Effective = true, Revision = 3 };
        Assert.Equal(LibraryStatus.Unavailable, Call().Status);
        Assert.Equal(0, _reached);
        Assert.True(Owner("market").Ready);
        Assert.Null(Owner("market").Members["market:api.quoted"].Number);
    }

    [Fact]
    public void AProviderCannotRegisterAnOrdinaryHandlerForADataBackedQuery()
    {
        Plan(Market());
        var exception = Assert.Throws<InvalidDataException>(() =>
            Stage("market", lib => lib.Provide(Quote, _ => LibraryAnswer<long>.Accept(0))));
        Assert.Contains("ProvideFromNumber", exception.Message);
    }
}
