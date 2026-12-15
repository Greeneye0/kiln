// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.BlockTests;

[Collection("block kinds")]
public sealed class KindLibraryTests
{
    private const string Shape = """{"effect":"query","id":"wick:api.duration","input":{"max":"90","min":"1","type":"i32"},"kind":"call","major":1,"output":{"min":"1","type":"i32"},"role":"authority","scope":"world","thread":"serverTick","units":"seconds"}""";
    private static readonly LibraryCall<int, int> Duration = new("wick:api.duration", Shape);

    private static KindApplication Submit(KindOwner owner, KindEntry entry, string name)
    {
        var target = KindKit.Mod(owner.ModId);
        var plan = KindCompiler.Compile(owner, entry, name, new LanternBlock { Name = name, Seconds = 30 });
        return KindApply.Submit(target, owner, plan, stage => KindDefine.HandleOf(target.Id, plan, stage));
    }

    [Fact]
    public void OnlyTheExactConsumerCanReadAnAppliedQueryAndReplayInvalidatesItsProof()
    {
        using var w = new KindWorld { Generation = null };
        var (entry, compiler, _) = KindKit.Lantern();
        bool alive = true;
        var owner = KindKit.Owner("camp", () => alive);
        compiler.Body = (ctx, lamp) => ctx.PlanQuery("light", [ctx.Item("light", LanternKind.Torch(lamp))], Duration, 6);
        var app = Submit(owner, entry, "lamp");
        LibraryStatus Read(out ILibraryProduct? proof) => KindApply.AppliedQuery(app.Handle, owner.Token, out _, out proof);
        Assert.Equal(LibraryStatus.Pending, Read(out var waiting));
        Assert.Null(waiting);
        w.Generation = 1;
        KindApply.PumpAll();
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, KindApply.AppliedQuery(app.Handle, KindKit.Owner("camp").Token, out _, out _));
        Assert.Equal(LibraryStatus.Success, KindApply.AppliedQuery(app.Handle, owner.Token, out var query, out var first));
        Assert.Equal(6, query!.Request);
        Assert.True(first!.Current);
        w.Generation = 2;
        Assert.False(first.Current);
        Assert.Equal(LibraryStatus.Pending, Read(out _));
        KindApply.PumpAll();
        Assert.Equal(2ul, app.Replay);
        Assert.Equal(LibraryStatus.Pending, Read(out _));
        w.Ready.Tick();
        Assert.Equal(LibraryStatus.Success, Read(out var second));
        Assert.True(second!.Current);
        Assert.False(first.Current);
        alive = false;
        Assert.False(second.Current);
        Assert.Equal(LibraryStatus.StaleGeneration, Read(out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RetiringEitherTheCompilerOrATransitiveInputClosesTheQueryButLeavesTheProducts(bool compilerRetired)
    {
        using var w = new KindWorld();
        var (entry, compiler, _) = KindKit.Lantern();
        var fuel = KindKit.Owner("fuel");
        var source = Submit(fuel, entry, "wood");
        Assert.Equal(LibraryStatus.Unavailable, KindApply.AppliedQuery(source.Handle, fuel.Token, out _, out _));
        compiler.Body = (ctx, lamp) =>
        {
            ctx.Resolve(new BlockRef<LanternBlock>("fuel:wood"));
            return LanternKind.Default(ctx, lamp);
        };
        var middle = Submit(KindKit.Owner("supplier"), entry, "bundle");
        Assert.Equal(BlockApplyState.Applied, middle.State);
        compiler.Body = (ctx, lamp) =>
        {
            ctx.Resolve(new BlockRef<LanternBlock>("supplier:bundle"));
            return ctx.PlanQuery("light", [ctx.Item("light", LanternKind.Torch(lamp))], Duration, 6);
        };
        var owner = KindKit.Owner("camp");
        var app = Submit(owner, entry, "lamp");
        Assert.Equal(LibraryStatus.Success, KindApply.AppliedQuery(app.Handle, owner.Token, out _, out var proof));
        Assert.True(proof!.Current);
        if (compilerRetired) KindRegistry.Retire(entry);
        else KindApply.RetireConsumer(fuel.Token);
        Assert.False(proof.Current);
        Assert.Equal(LibraryStatus.StaleGeneration, KindApply.AppliedQuery(app.Handle, owner.Token, out _, out _));
        Assert.Equal(BlockApplyState.Applied, app.State);
        Assert.Same(app.Handle, app.Target.Handles["lamp"]);
    }

    [Fact]
    public void CannotQueryFromAnUnverifiedCallbackOrWrongThread()
    {
        using var w = new KindWorld();
        var (entry, _, _) = KindKit.Lantern();
        var app = Submit(KindKit.Owner("camp"), entry, "lamp");
        // This test assembly also declares the Kiln.Blocks namespace.
        var call = typeof(IBlock).Assembly.GetType("Kiln.Blocks", true)!.GetMethod("Query")!
            .CreateDelegate<Func<BlockHandle, LibraryBinding<int, int>, LibraryWorld, LibraryResult<int>>>();
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, call(app.Handle, default, default).Status);
        KindApply.OnTickThread = () => false;
        Assert.Equal(LibraryStatus.WrongThread, call(app.Handle, default, default).Status);
    }

    [Fact]
    public void AQueryIsPartOfTheFrozenInputAndCannotMoveTheItemIdentity()
    {
        using var world = new KindWorld();
        var (entry, compiler, _) = KindKit.Lantern();
        var owner = KindKit.Owner("camp");
        var target = KindKit.Mod("camp");
        BlockPlan Plan() => KindCompiler.Compile(owner, entry, "lamp", new LanternBlock { Name = "Camp", Seconds = 30 });
        var legacy = Plan();
        Assert.Null(legacy.QueryId);
        var amount = 6;
        compiler.Body = (ctx, lamp) => ctx.PlanQuery("light", [ctx.Item("light", LanternKind.Torch(lamp))], Duration, amount);
        var first = Plan();
        Assert.Equal("wick:api.duration", first.QueryId);
        Assert.Equal(first.InputHash, Plan().InputHash);
        Assert.NotEqual(legacy.InputHash, first.InputHash);
        Assert.Equal(legacy.Primary.CanonicalJson, first.Primary.CanonicalJson);
        amount = 12;
        var second = Plan();
        Assert.NotEqual(first.InputHash, second.InputHash);
        Assert.Equal(6, first.Query!.Request);
        Assert.Equal(12, second.Query!.Request);
        KindApplication Apply(BlockPlan plan) => KindApply.Submit(target, owner, plan, stage => KindDefine.HandleOf(target.Id, plan, stage));
        var published = Apply(first);
        Assert.Equal(BlockApplyState.Applied, published.State);
        Assert.Equal(BlockApplyState.Refused, Apply(second).State);
        Assert.Equal("camp.kind-lamp.light", published.Handle.GameName);
    }

    [Theory]
    [InlineData(0, "query", "query")]
    [InlineData(91, "query", "query")]
    [InlineData(12, "query", "mutation")]
    [InlineData(12, "authority", "client")]
    [InlineData(12, "call", "modifier")]
    [InlineData(12, "wick:api.duration", "lamp:api.duration")]
    [InlineData(12, "i32", "i64")]
    [InlineData(12, "max", "min")]
    public void CompileRejectsUncheckedInputsAndNonQueries(int request, string from, string to)
    {
        using var world = new KindWorld();
        var (entry, compiler, _) = KindKit.Lantern();
        var key = Duration with { Contract = Shape.Replace(from, to) };
        compiler.Body = (ctx, lamp) => ctx.PlanQuery("light", [ctx.Item("light", LanternKind.Torch(lamp))], key, request);
        Assert.Throws<BlockError>(() => KindCompiler.Compile(KindKit.Owner("camp"), entry, "lamp",
            new LanternBlock { Name = "Camp", Seconds = 30 }));
        Assert.Empty(world.Created);
        Assert.Empty(world.Sink.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACompilerCannotBorrowTheConsumersLibraryFrame(bool fail)
    {
        using var world = new KindWorld();
        var (entry, compiler, _) = KindKit.Lantern();
        var active = false;
        compiler.Body = (context, lantern) =>
        {
            active = LibraryExecution.Verified;
            if (fail) throw new InvalidOperationException("control");
            return LanternKind.Default(context, lantern);
        };
        var previous = LibraryExecution.Verified;
        LibraryExecution.Verified = true;
        try
        {
            BlockPlan Compile() => KindCompiler.Compile(KindKit.Owner("camp"), entry, "light",
                new LanternBlock { Name = "Camp", Seconds = 30 });
            if (fail) Assert.Throws<InvalidOperationException>(Compile);
            else Assert.Single(Compile().Products);
            Assert.False(active);
            Assert.True(LibraryExecution.Verified);
        }
        finally { LibraryExecution.Verified = previous; }
    }
}
