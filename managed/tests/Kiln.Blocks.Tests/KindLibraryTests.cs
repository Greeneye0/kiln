// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.BlockTests;

[Collection("block kinds")]
public sealed class KindLibraryTests
{
    private const string Shape = """{"effect":"query","id":"wick:api.duration","input":{"max":"90","min":"1","type":"i32"},"kind":"call","major":1,"output":{"min":"1","type":"i32"},"role":"authority","scope":"world","thread":"serverTick","units":"seconds"}""";
    private static readonly LibraryCall<int, int> Duration = new("wick:api.duration", Shape);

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
