// SPDX-License-Identifier: MIT
#if KILN_PRODUCT_FIXTURE
#pragma warning disable KILNX036
using Kiln.TestKit;
using Xunit;

namespace Kiln.BlockTests;

[Collection("block kinds")]
public sealed class AppliedQueryEvidenceTests
{
    private const string Shape = """{"effect":"query","id":"wick:api.duration","input":{"max":"90","min":"1","type":"i32"},"kind":"call","major":1,"output":{"min":"1","type":"i32"},"role":"authority","scope":"world","thread":"serverTick","units":"seconds"}""";

    [Fact]
    public void WarmQueryReusesTheSameAppliedEvidenceUntilAnInputReplays()
    {
        using var kiln = new KilnHarness(new() { CommunityLibraries = true, CommunityBlockQueries = true });
        kiln.Run(() =>
        {
            using var world = new KindWorld();
            var source = KindKit.Owner("fuel");
            var caller = KindKit.Owner("camp");
            var compiler = new LanternKind();
            Assert.True(KindRegistry.Register(KindKit.Owner("provider"),
                KindKit.Descriptor() with { Requires = ["lantern.fuel"] }, compiler).Ok);
            var entry = KindRegistry.FindId("provider:lantern")!;
            KindApplication Submit(KindOwner owner, string name)
            {
                var target = KindKit.Mod(owner.ModId);
                var plan = KindCompiler.Compile(owner, entry, name, new LanternBlock { Name = name, Seconds = 30 });
                return KindApply.Submit(target, owner, plan, stage => KindDefine.HandleOf(target.Id, plan, stage));
            }
            var fuel = Submit(source, "wood");
            compiler.Body = (ctx, lamp) =>
            {
                ctx.Resolve(new BlockRef<LanternBlock>("fuel:wood"));
                return ctx.PlanQuery("light", [ctx.Item("light", LanternKind.Torch(lamp))],
                    new LibraryCall<int, int>("wick:api.duration", Shape), 6);
            };
            var app = Submit(caller, "lamp");
            LibraryStatus Read(out ILibraryProduct? proof) =>
                KindApply.AppliedQuery(app.Handle, caller.Token, out _, out proof);
            void Run(int n)
            {
                for (int i = 0; i < n; i++)
                    if (Read(out var current) != LibraryStatus.Success || !current!.Current)
                        throw new InvalidOperationException("Lost an applied input");
            }

            Assert.Equal(LibraryStatus.Success, Read(out var first));
            Run(1024);
            long begin = GC.GetAllocatedBytesForCurrentThread();
            Run(4096);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - begin;
            Assert.Equal(LibraryStatus.Success, Read(out var warm));
            Assert.Equal(0, allocated);
            Assert.Same(first, warm);
            world.Off.Add("lantern.fuel");
            Assert.False(first!.Current);
            Assert.Equal(LibraryStatus.Unavailable, Read(out var held));
            Assert.Null(held);
            world.Off.Remove("lantern.fuel");
            Assert.True(first.Current);

            // A dependency changes generation while the root keeps its handle,
            // query, content ID, and consumer. Its previous proof stays retired.
            fuel.Generation++;
            Assert.False(first.Current);
            Assert.Equal(LibraryStatus.Success, Read(out var fresh));
            Assert.NotSame(first, fresh);
            Assert.True(fresh!.Current);
            Assert.False(first.Current);
            KindApply.RetireConsumer(source.Token);
            Assert.False(fresh.Current);
            Assert.Equal(LibraryStatus.StaleGeneration, Read(out var retired));
            Assert.Null(retired);
        });
    }
}
#endif
