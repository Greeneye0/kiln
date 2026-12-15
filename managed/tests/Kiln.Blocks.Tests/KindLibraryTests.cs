// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace Kiln.BlockTests;

[Collection("block kinds")]
public sealed class KindLibraryTests
{
    private sealed class RecordProbe(Action visit) : JsonConverter<LanternBlock>
    {
        public override LanternBlock Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            visit();
            reader.Skip();
            return new LanternBlock { Name = "Camp", Seconds = 30 };
        }

        public override void Write(Utf8JsonWriter writer, LanternBlock value, JsonSerializerOptions options)
        {
            visit();
            writer.WriteStartObject();
            writer.WriteString("name", value.Name);
            writer.WriteNumber("seconds", value.Seconds);
            writer.WriteEndObject();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ReadingProviderRecordsCannotBorrowOrChangeTheConsumersContext(bool suppress, bool fail)
    {
        using var world = new KindWorld();
        var (entry, compiler, _) = KindKit.Lantern();
        var mod = new ModContext(new ModInfo("camp", "Camp", "1.0.0", Path.GetTempPath()), new Logger(42), Path.GetTempPath()) { Owner = 42 };
        var sync = new SynchronizationContext();
        var before = (LibraryExecution.Verified, ModContext.CurrentMod, Flow: ModAttribution.Enter(mod), SynchronizationContext.Current);
        var local = new AsyncLocal<string> { Value = "consumer" };
        using var doc = JsonDocument.Parse("""{"format":1,"name":"Camp","seconds":30}""");
        int visits = 0;
        void Probe()
        {
            ++visits;
            Assert.False(LibraryExecution.Verified);
            Assert.Null(ModContext.CurrentMod);
            Assert.Null(ModAttribution.FlowedMod);
            Assert.Null(SynchronizationContext.Current);
            Assert.Equal(suppress, ExecutionContext.IsFlowSuppressed());
            Assert.Throws<BlockError>(() => KindCompiler.RefuseInsideCompile("Blocks.Define"));
            local.Value = "provider";
            if (fail) throw new JsonException("converter failed");
        }
        entry.Options!.Converters.Insert(0, new RecordProbe(Probe));
        compiler.Body = (context, record) => { Probe(); return LanternKind.Default(context, record); };
        var suppression = suppress ? ExecutionContext.SuppressFlow() : default;
        try
        {
            LibraryExecution.Verified = true;
            ModContext.CurrentMod = mod;
            SynchronizationContext.SetSynchronizationContext(sync);
            IBlock Read() => KindJson.ReadRecord(entry, "camp", doc.RootElement);
            if (fail) Assert.Throws<BlockError>(Read);
            else
            {
                var record = Read();
                Assert.Equal("consumer", local.Value);
                Assert.Single(KindCompiler.Compile(KindKit.Owner("camp"), entry, "lamp", record).Products);
            }
            Assert.Equal(fail ? 1 : 5, visits);
            Assert.Equal("consumer", local.Value);
            Assert.Equal(suppress, ExecutionContext.IsFlowSuppressed());
            Assert.True(LibraryExecution.Verified);
            Assert.Same(mod, ModContext.CurrentMod);
            Assert.Same(mod, ModAttribution.FlowedMod);
            Assert.Same(sync, SynchronizationContext.Current);
            Assert.False(KindCompiler.InCompile);
        }
        finally
        {
            if (suppress) suppression.Undo();
            SynchronizationContext.SetSynchronizationContext(before.Current);
            ModAttribution.Restore(before.Flow);
            ModContext.CurrentMod = before.CurrentMod;
            LibraryExecution.Verified = before.Verified;
        }
    }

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
    [InlineData(12, "\"major\":1", "\"major\":1.0")]
    [InlineData(12, "\"min\":\"1\",\"type\":\"i32\"", "\"type\":\"i32\"")]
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompilerCannotWriteBlocksOrBorrowConsumerContextOrAttribution(bool fail)
    {
        using var world = new KindWorld();
        var (entry, compiler, _) = KindKit.Lantern();
        var defineBuiltIn = typeof(IBlock).Assembly.GetType("Kiln.Blocks", true)!
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Single(m => m.Name == "Define" && m.IsGenericMethodDefinition)
            .MakeGenericMethod(typeof(ItemBlock))
            .CreateDelegate<Func<string, ItemBlock, BlockHandle<ItemBlock>>>();
        var query = typeof(IBlock).Assembly.GetType("Kiln.Blocks", true)!.GetMethod("Query")!
            .CreateDelegate<Func<BlockHandle, LibraryBinding<int, int>, LibraryWorld, LibraryResult<int>>>();
        var existing = Submit(KindKit.Owner("camp"), entry, "existing");

        var mod = new ModContext(new ModInfo("camp", "Camp", "1.0.0", Path.GetTempPath()), new Logger(42), Path.GetTempPath()) { Owner = 42 };
        var sync = new SynchronizationContext();
        var previousVerified = LibraryExecution.Verified;
        var previousMod = ModContext.CurrentMod;
        var previousFlow = ModAttribution.Enter(mod);
        var previousSync = SynchronizationContext.Current;
        LibraryExecution.Verified = true;
        ModContext.CurrentMod = mod;
        SynchronizationContext.SetSynchronizationContext(sync);
        bool sawVerified = true;
        ModContext? sawMod = mod, sawFlow = mod;
        SynchronizationContext? sawSync = sync;
        LibraryStatus sawQuery = LibraryStatus.Success;
        try
        {
            compiler.Body = (ctx, lamp) =>
            {
                sawVerified = LibraryExecution.Verified;
                sawMod = ModContext.CurrentMod;
                sawFlow = ModAttribution.FlowedMod;
                sawSync = SynchronizationContext.Current;
                Assert.Contains("inside a block kind's Compile",
                    Assert.Throws<BlockError>(() => defineBuiltIn("rogue", LanternKind.Torch(lamp))).Message);
                sawQuery = query(existing.Handle, default, default).Status;
                if (fail) throw new InvalidOperationException("control");
                return LanternKind.Default(ctx, lamp);
            };
            BlockPlan Run() => KindCompiler.Compile(KindKit.Owner("camp"), entry, "light",
                new LanternBlock { Name = "Camp", Seconds = 30 });
            if (fail) Assert.Throws<InvalidOperationException>(Run);
            else Assert.Single(Run().Products);
            Assert.False(sawVerified);
            Assert.Null(sawMod);
            Assert.Null(sawFlow);
            Assert.Null(sawSync);
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, sawQuery);
            Assert.True(LibraryExecution.Verified);
            Assert.Same(mod, ModContext.CurrentMod);
            Assert.Same(mod, ModAttribution.FlowedMod);
            Assert.Same(sync, SynchronizationContext.Current);
            Assert.Single(world.Created); // only "existing" before compile; zero writes during compile
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousSync);
            ModAttribution.Restore(previousFlow);
            ModContext.CurrentMod = previousMod;
            LibraryExecution.Verified = previousVerified;
        }
    }

    [Fact]
    public void QueryRefusesObservationPhaseCapabilityLossAndDoesNotRootRetiredApplication()
    {
        using var world = new KindWorld();
        var provider = KindKit.Owner("provider");
        var compiler = new LanternKind
        {
            Body = (ctx, lamp) => ctx.PlanQuery("light", [ctx.Item("light", LanternKind.Torch(lamp))], Duration, 6),
        };
        var descriptor = KindKit.Descriptor() with { Requires = ["lantern.fuel"] };
        Assert.True(KindRegistry.Register(provider, descriptor, compiler).Ok);
        var entry = KindRegistry.FindId("provider:lantern")!;
        var owner = KindKit.Owner("camp");
        var app = Submit(owner, entry, "lamp");
        var call = typeof(IBlock).Assembly.GetType("Kiln.Blocks", true)!.GetMethod("Query")!
            .CreateDelegate<Func<BlockHandle, LibraryBinding<int, int>, LibraryWorld, LibraryResult<int>>>();

        Assert.Equal(LibraryStatus.Success, KindApply.AppliedQuery(app.Handle, owner.Token, out _, out var proof));
        Assert.True(proof!.Current);

        // Observation phase refuses query and invalidates proof.
        using (new LibraryExecution.Observation())
        {
            Assert.Equal(LibraryStatus.WrongThread, call(app.Handle, default, default).Status);
            Assert.False(proof.Current);
        }
        Assert.True(proof.Current);

        // Losing a kind's required capability invalidates proof and refuses new queries.
        world.Off.Add("lantern.fuel");
        Assert.False(proof.Current);
        Assert.Equal(LibraryStatus.Unavailable, KindApply.AppliedQuery(app.Handle, owner.Token, out _, out _));
        world.Off.Remove("lantern.fuel");
        Assert.True(proof.Current);

        // Losing owner revocation (blocks.apply) or BlocksAvailable invalidates proof and refuses queries.
        var revoke = KindApply.RevokeOwner;
        KindApply.RevokeOwner = null;
        KindCapabilities.Rearm();
        Assert.False(proof.Current);
        Assert.Equal(LibraryStatus.Unavailable, KindApply.AppliedQuery(app.Handle, owner.Token, out _, out _));
        KindApply.RevokeOwner = revoke;
        KindCapabilities.Rearm();
        Assert.True(proof.Current);

        KindCapabilities.BlocksAvailable = () => false;
        KindCapabilities.Rearm();
        Assert.False(proof.Current);
        Assert.Equal(LibraryStatus.Unavailable, KindApply.AppliedQuery(app.Handle, owner.Token, out _, out _));
        KindCapabilities.BlocksAvailable = () => true;
        KindCapabilities.Rearm();
        Assert.True(proof.Current);

        // ProductProof holds only weak references to retired applications.
        var (weak, retained) = CreateAndRetireProof(entry);
        for (int i = 0; i < 6 && weak.IsAlive; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive);
        Assert.False(retained.Current);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (WeakReference WeakApp, ILibraryProduct Proof) CreateAndRetireProof(KindEntry entry)
    {
        var tempOwner = KindKit.Owner("temp-camp");
        var tempApp = Submit(tempOwner, entry, "temp");
        Assert.Equal(LibraryStatus.Success, KindApply.AppliedQuery(tempApp.Handle, tempOwner.Token, out _, out var proof));
        var weak = new WeakReference(tempApp);
        KindApply.RetireConsumer(tempOwner.Token);
        return (weak, proof!);
    }
}
