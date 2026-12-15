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
