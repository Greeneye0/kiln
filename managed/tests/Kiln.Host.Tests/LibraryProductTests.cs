// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryProductTests : LibraryHarness
{
    private sealed class Proof(ModContext owner, LibraryCall<int, int> key) : ILibraryProduct
    {
        public bool Current { get; set; } = true;
        public bool Matches(ModContext consumer, string id, string contract) =>
            ReferenceEquals(consumer, owner) && key.Id == id && key.Contract == contract;
    }

    [Fact]
    public void WarmProductQueriesReuseEvidenceAndStillCheckEveryRevision()
    {
        Plan(Package("wick", "duration"), Package("camp", uses: "wick:duration"));
        var key = Key("wick:api.duration");
        LibraryBinding<int, int> duration = default;
        int calls = 0;
        Stage("wick", a => a.Provide(key, value =>
        {
            calls++;
            return LibraryAnswer<int>.Accept(value);
        }));
        var camp = Stage("camp", a => duration = a.Bind(key));
        Publish();
        var first = new Proof(camp.Mod.ModContext, key);
        var second = new Proof(camp.Mod.ModContext, key);
        Step("camp", a =>
        {
            var world = a.World;
            int Run(int n)
            {
                int sum = 0;
                for (int i = 0; i < n; i++)
                {
                    var result = duration.QueryProduct(world, 5, (i & 1) == 0 ? first : second);
                    if (!result.Succeeded) throw new InvalidOperationException(result.Reason);
                    sum += result.Value;
                }
                return sum;
            }
            Assert.Equal(5120, Run(1024));
            long before = GC.GetAllocatedBytesForCurrentThread();
            int total = Run(4096);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(20480, total);
            first.Current = false;
            Assert.Equal(LibraryStatus.Unavailable, duration.QueryProduct(world, 5, first).Status);
            Assert.Equal(6, duration.QueryProduct(world, 6, second).Value);
            Assert.Equal(5121, calls);
            Assert.Equal(0, bytes);
        });
        Assert.Empty(Faults);
    }

    [Fact]
    public void ReusingAProductInsideAnotherQueryDoesNotLoseTheOuterGeneration()
    {
        Plan(Package("flame", "duration"), Package("wick", "duration", uses: "flame:duration"),
            Package("camp", uses: "wick:duration"));
        var outer = Key("wick:api.duration");
        var inner = Key("flame:api.duration");
        LibraryBinding<int, int> wick = default, flame = default;
        Proof? innerProof = null;
        int calls = 0, posts = 0;
        Stage("flame", a => a.Provide(inner, value =>
        {
            calls++;
            if (a.Post(a.World, _ => posts++) != LibraryStatus.Success) throw new InvalidOperationException();
            return LibraryAnswer<int>.Accept(value);
        }));
        var provider = Stage("wick", a =>
        {
            flame = a.Bind(inner);
            a.Provide(outer, value => LibraryAnswer<int>.Accept(flame.QueryProduct(a.World, value, innerProof!).Value));
        });
        var camp = Stage("camp", a => wick = a.Bind(outer));
        Publish();
        innerProof = new Proof(provider.Mod.ModContext, inner);
        var outerProof = new Proof(camp.Mod.ModContext, outer);
        Step("wick", a => Assert.Equal(2, flame.QueryProduct(a.World, 2, innerProof).Value));
        Step("flame", _ => { });
        Assert.Equal(1, posts);
        Step("camp", a => Assert.Equal(3, wick.QueryProduct(a.World, 3, outerProof).Value));
        outerProof.Current = false;
        Step("flame", _ => { });
        Assert.Equal(2, calls);
        Assert.Equal(1, posts);
        Assert.True(innerProof.Current);
        Assert.Empty(Faults);
    }

    [Fact]
    public void OnlyTheAuthorMayUseTheExactAppliedQueryAndItsResults()
    {
        Plan(Package("wick", "duration other"), Package("camp", uses: "wick:duration wick:other"));
        var duration = Key("wick:api.duration");
        var other = Key("wick:api.other");
        int calls = 0, posts = 0;
        Proof? revoke = null;
        LibraryBinding<int, int> binding = default;
        Stage("wick", a =>
        {
            a.Provide(duration, value =>
            {
                calls++;
                if (a.Post(a.World, _ => posts++) != LibraryStatus.Success) throw new InvalidOperationException();
                if (revoke is not null) revoke.Current = false;
                return LibraryAnswer<int>.Accept(value * 5);
            });
            a.Provide(other, v => LibraryAnswer<int>.Accept(v));
        });
        var user = Stage("camp", a => { binding = a.Bind(duration); _ = a.Bind(other); });
        Publish();
        var owner = user.Mod.ModContext;
        var proof = new Proof(owner, duration);
        Step("camp", a =>
        {
            Assert.Equal(LibraryStatus.ContractMismatch, binding.QueryProduct(a.World, 7, new Proof(owner, other)).Status);
            Assert.Equal(LibraryStatus.ContractMismatch, binding.QueryProduct(a.World, 7, new Proof(owner, duration with { Contract = "other" })).Status);
            Assert.Equal(LibraryStatus.ContractMismatch, binding.QueryProduct(a.World, 7, new Proof(Owner("wick").Mod.ModContext, duration)).Status);
            proof.Current = false;
            Assert.Equal(LibraryOutcome.NeverEntered, binding.QueryProduct(a.World, 7, proof).Outcome);
            Assert.Equal(0, calls);
            proof.Current = true;
            Assert.Equal(35, binding.QueryProduct(a.World, 7, proof).Value);
        });
        proof.Current = false;
        Step("wick", _ => { });
        Assert.Equal(0, posts);
        Step("camp", a =>
        {
            revoke = new(owner, duration);
            var result = binding.QueryProduct(a.World, 7, revoke);
            Assert.Equal(LibraryStatus.Unavailable, result.Status);
            Assert.Equal(LibraryOutcome.Uncertain, result.Outcome);
            Assert.False(result.Succeeded);
            revoke = null;
            Assert.Equal(45, binding.QueryProduct(a.World, 9, new Proof(owner, duration)).Value);
        });
        Step("wick", _ => { });
        Assert.Equal(1, posts);
        Assert.Equal(3, calls);
        Assert.Empty(Faults);
    }
}
