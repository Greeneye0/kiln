// SPDX-License-Identifier: MIT
// Late calls R6 (DECISIONS 12-21 "the retired instance keeps its 33.23 throw everywhere" and "Late calls R6: the retired
// instance keeps 33.23's checks and throws, then does nothing"; review3 For R6 B16, C19): the unloading instance's own call
// (Kiln running the mod's code as it unloads, the instance on the thread: on the tick, T; on a worker, Tw) reaches every check
// 0.2.0-dev.33.23 made before it acted, in that order, each throwing as it did (the tick-thread refusal, the arguments, the
// capability rows), then changes nothing. Its own thread, a timer or an await (W: no mod on the thread, its flow) and a boot
// author's code after OnBoot do nothing and throw nothing. A live mod off the tick still gets the tick refusal.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace ReplicationTests;

[Collection("sidecars")]
public sealed class ReplicationRetiredTests : IDisposable
{
    private sealed class ReplMod : Mod;

    private readonly ModContext? _outer = ModContext.CurrentMod;

    public ReplicationRetiredTests() => ModAttribution.ForgetLogged();

    public void Dispose()
    {
        Sidecars.TestCaps = null;
        ModContext.CurrentMod = _outer;
        ModAttribution.ForgetLogged();
    }

    private static string Try(Func<string> call)
    {
        try { return call(); }
        catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
    }

    // The call with mod on this thread and its flow.
    private static T Under<T>(ModContext mod, Func<T> call)
    {
        var outer = ModContext.CurrentMod;
        var previous = ModAttribution.Enter(mod);
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally
        {
            ModContext.CurrentMod = outer;
            ModAttribution.Restore(previous);
        }
    }

    private static string Tick(string api) => $"InvalidOperationException: {api} must be called on the tick thread (use Scheduler.Post)";

    // A server with one peer and a mod that loaded and unloaded; the retired instance (what its Retiring handlers run as).
    private static (KilnHarness Kiln, ModContext Dead) Unloaded(string id)
    {
        var kiln = new KilnHarness();
        kiln.Repl.Connect(3, 0x0001_0003);
        var handle = kiln.Load<ReplMod>(new ModManifest(id));
        kiln.Step(2);
        var dead = kiln.As(handle, () => ModContext.CurrentMod)!;
        kiln.Unload(handle, checkCollected: false);
        return (kiln, dead);
    }

    // The answers of T, Tw and W, in that order, each through the kit's check (nothing changed, nothing subscribed on the
    // retired mod).
    private static string[] Shapes(KilnHarness kiln, ModContext dead, Func<string> call)
    {
        var state = () => (kiln.Repl.StatsCalls.Count, kiln.Repl.Counting, kiln.Repl.WatchSlots, kiln.ReplNet.Touches.Count);
        return kiln.Run(() =>
        {
            var answers = new List<string>();
            foreach (var shape in new[] { LateCallShapes.OnTick, LateCallShapes.DeadOnWorker, LateCallShapes.NullUnderFlow })
            {
                string? answer = null;
                LateCalls.LateCall(dead, () => answer = Try(call), state, shape);
                answers.Add(answer!);
            }
            return answers.ToArray();
        });
    }

    private static string Handle(IDisposable d) => ReferenceEquals(d, Replication.NoHandle) ? "no handle" : "a handle";

    [Fact]
    public void Stats_Watch_Filter_and_RemapItems_give_the_retired_instance_33_23s_checks_then_nothing()
    {
        var (kiln, dead) = Unloaded("repl-retired");
        using var _ = kiln;
        Assert.Equal(["stats 0", Tick("Replication.Stats"), "stats 0"], Shapes(kiln, dead, () => $"stats {Replication.Stats().Count}"));
        Assert.Equal(["watch False", Tick("Replication.Watch"), "watch False"],
            Shapes(kiln, dead, () => $"watch {Replication.Watch(new EntityId(4242)).IsActive}"));
        // its argument check comes after the tick check, as in 33.23
        Assert.Equal(["ArgumentException: no entity (Parameter 'entity')", Tick("Replication.Watch"), "watch False"],
            Shapes(kiln, dead, () => $"watch {Replication.Watch(EntityId.None).IsActive}"));
        Assert.Equal(["no handle", Tick("Replication.Filter"), "no handle"],
            Shapes(kiln, dead, () => Handle(Replication.Filter<FakeFuel>(Peers.All, (ref FakeFuel _, in FilterContext _) => { }))));
        Assert.Equal(["ArgumentNullException: Value cannot be null. (Parameter 'filter')", Tick("Replication.Filter"), "no handle"],
            Shapes(kiln, dead, () => Handle(Replication.Filter<FakeFuel>(Peers.All, null!))));
        Assert.Equal(["ArgumentException: at most 8 sources (Parameter 'options')", Tick("Replication.Filter"), "no handle"],
            Shapes(kiln, dead, () => Handle(Replication.Filter<FakeFuel>(Peers.All, (ref FakeFuel _, in FilterContext _) => { },
                new FilterOptions { Sources = Enumerable.Range(0, 9).Select(i => "kiln:s" + i).ToList() }))));
        Assert.Equal(["remap", Tick("Replication.RemapItems"), "remap"], Shapes(kiln, dead, () =>
        {
            Replication.RemapItems(Peers.All).Dispose();
            return "remap";
        }));
        // no peers: 33.23 looked at them after the tick check, so off the tick the tick refusal is the answer
        Assert.Equal(["ArgumentNullException: Value cannot be null. (Parameter 'peers')", Tick("Replication.RemapItems"), "remap"], Shapes(kiln, dead, () =>
        {
            Replication.RemapItems(null!).Dispose();
            return "remap";
        }));
        Assert.NotEmpty(kiln.FindLogs("Replication.Stats was called after the mod unloaded, so it did nothing"));
    }

    [Fact]
    public void ReceivedStats_WatchReceived_and_OnMessage_give_the_retired_instance_33_23s_checks_then_nothing()
    {
        var (kiln, dead) = Unloaded("repl-retired-receive");
        using var _ = kiln;
        // a dedicated server: repl.client is off, which 33.23 told the retired instance on any thread (the registry's reason
        // for the row follows the member's words)
        var client = "KilnUnavailableException: " + kiln.Run(() => ReplicationCaps.Off(ReplicationCaps.Client, "the receive side runs on a game client").Message);
        Assert.StartsWith("KilnUnavailableException: repl.client is not available: the receive side runs on a game client (", client);
        Assert.Equal([client, client, "received 0"], Shapes(kiln, dead, () => $"received {Replication.ReceivedStats().Count}"));
        Assert.Equal([client, client, "watch False"], Shapes(kiln, dead, () => $"watch {Replication.WatchReceived(new EntityId(4242)).IsActive}"));
        Assert.Equal(["ArgumentException: no entity (Parameter 'entity')", "ArgumentException: no entity (Parameter 'entity')", "watch False"],
            Shapes(kiln, dead, () => $"watch {Replication.WatchReceived(EntityId.None).IsActive}"));
        // OnMessage has no tick check of its own: its argument checks on any thread, then nothing is hooked
        var ran = 0;
        MessageHandler pass = (NetPeer? _, ReadOnlySpan<byte> _, ref MessageRewrite _) =>
        {
            Interlocked.Increment(ref ran);
            return MessageAction.Pass;
        };
        Assert.Equal(["no handle", "no handle", "no handle"], Shapes(kiln, dead, () => Handle(Replication.OnMessage(GameChannel.ChatMessages, MessageDirection.Send, pass))));
        const string channel = "ArgumentException: channel Debug cannot be hooked (Parameter 'channel')";
        Assert.Equal([channel, channel, "no handle"], Shapes(kiln, dead, () => Handle(Replication.OnMessage(GameChannel.Debug, MessageDirection.Send, pass))));
        kiln.ReplNet.DriveMessage(0x0001_0003, GameChannel.ChatMessages, MessageDirection.Send, [1, 2, 3]);
        Assert.Equal(0, Volatile.Read(ref ran));  // nothing was hooked
    }

    [Fact]
    public void Extension_gives_the_retired_instance_33_23s_name_checks_then_registers_nothing()
    {
        Sidecars.TestCaps = ReplNetNative.CapTrack;
        var (kiln, dead) = Unloaded("repl-retired-ext");
        using var _ = kiln;
        using var held = kiln.Run(() => Replication.Extension<Water>("test:retired-held", 1));  // Kiln's own
        const string taken = "ArgumentException: extension name test:retired-held is taken by kiln (Parameter 'name')";
        static string Registered(string name) => $"registered {Replication.Extension<Water>(name, 1).IsRegistered}";
        // no tick check of its own, so the worker shape gets the same; the thread of its own (W) gets no new throw
        Assert.Equal([taken, taken, "registered False"], Shapes(kiln, dead, () => Registered("test:retired-held")));
        Assert.Equal(["registered False", "registered False", "registered False"], Shapes(kiln, dead, () => Registered("test:retired-free")));
        Assert.Null(Sidecars.ByName("test:retired-free"));
        Assert.Single(kiln.FindLogs("Replication.Extension was called after the mod unloaded, so it did nothing"));

        // On of the extension it got: the capability refusal 33.23 gave it, and nothing where the capability is on
        var got = kiln.Run(() => Under(dead, () => Replication.Extension<Water>("test:retired-free", 1)));
        string Provide() => Handle(got.On<FakeFuel>((EntityId _, ref Water _) => true));
        Assert.Equal(["no handle", "no handle", "no handle"], Shapes(kiln, dead, Provide));
        Sidecars.TestCaps = 0;
        var off = "KilnUnavailableException: " + new KilnUnavailableException(ReplicationCaps.Sidecar, "off in this test").Message;
        Assert.Equal([off, off, "no handle"], Shapes(kiln, dead, Provide));
        Assert.Empty(got.Providers);
    }

    [Fact]
    public void A_live_mod_off_the_tick_gets_the_tick_refusal_and_a_boot_author_after_OnBoot_gets_nothing()
    {
        using var kiln = new KilnHarness();
        kiln.Repl.Connect(3, 0x0001_0003);
        var handle = kiln.Load<ReplMod>(new ModManifest("repl-live"));
        kiln.Step(1);
        var live = kiln.As(handle, () => ModContext.CurrentMod)!;
        string OffTick(ModContext mod, Func<string> call)
        {
            string? answer = null;
            var worker = new Thread(() =>
            {
                var previous = ModAttribution.Enter(mod);
                ModContext.CurrentMod = mod;
                try { answer = Try(call); }
                finally
                {
                    ModContext.CurrentMod = null;
                    ModAttribution.Restore(previous);
                }
            });
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
            return answer!;
        }
        Assert.Equal(Tick("Replication.Stats"), OffTick(live, () => $"stats {Replication.Stats().Count}"));
        Assert.Equal(Tick("Replication.RemapItems"), OffTick(live, () => $"remap {Replication.RemapItems(null!)}"));
        Assert.Equal(Tick("Replication.Filter"), OffTick(live, () => Handle(Replication.Filter<FakeFuel>(Peers.All, (ref FakeFuel _, in FilterContext _) => { }))));

        var boot = HostAccess.CreateContext(new ModInfo("repl-boot", "repl-boot", "1.0.0", Path.GetTempPath()), 7390, Path.GetTempPath());
        boot.EndBoot();
        Assert.Equal("no handle", kiln.Run(() => Under(boot, () => Handle(Replication.Filter<FakeFuel>(Peers.All, (ref FakeFuel _, in FilterContext _) => { })))));
        Assert.Equal("stats 0", OffTick(boot, () => $"stats {Replication.Stats().Count}"));  // no new throw on its thread
        Assert.Equal("watch False", kiln.Run(() => Under(boot, () => $"watch {Replication.Watch(new EntityId(4242)).IsActive}")));
        Assert.NotEmpty(kiln.FindLogs("Replication.Filter was called after its OnBoot returned, so it did nothing"));
    }
}
