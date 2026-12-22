// SPDX-License-Identifier: MIT
// Late calls into Client.Tick, Client.Post and Client.NextTick (since 1.0): a mod that already unloaded subscribes and
// queues nothing, and nothing a live mod posted stays behind its unload (where no client world steps, the queue is never
// read).
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class ClientLateCallTests : KilnTest
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;

    private static int Handlers() => ((Array)typeof(Client).GetField("_handlers", Hidden)!.GetValue(null)!).Length;

    private static int Queued() => ((ICollection)typeof(Client).GetField("Queue", Hidden)!.GetValue(null)!).Count;

    internal static class ModCode
    {
        public static void Subscribe() => Client.Tick += OnTick;

        public static void Post()
        {
            Client.Post(static () => { });
            Client.NextTick().GetAwaiter().OnCompleted(static () => { });
        }

        private static void OnTick(in TickInfo tick) { }
    }

    private ModContext Loose(string id) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Root), 0x72, Root);

    [Fact]
    public void A_late_Tick_subscription_adds_nothing()
    {
        TickHandler handler = static (in TickInfo _) => { };
        LateCalls.LateCall(NewMod("late-tick"), () => Client.Tick += handler, Handlers, refused: LateCalls.IsUnloadingRefusal);
    }

    /// <summary>The event's own step after it read whose handler it is, for a mod that unloaded in between.</summary>
    private static void AddFor(ModContext mod) =>
        typeof(Client).GetMethod("AddHandler", Hidden)!.Invoke(null, BindingFlags.DoNotWrapExceptions, null,
            [(TickHandler)(static (in TickInfo _) => { }), mod], null);

    [Fact]
    public void A_mod_that_unloads_while_its_own_thread_subscribes_is_not_thrown_at()
    {
        var mod = NewMod("midcall-tick");
        mod.Retire();
        var before = Handlers();
        // on a thread, a timer or after an await nobody catches it and the process ends (0.2.0-dev.33.23 did not throw there)
        LateCalls.LateCall(mod, () => AddFor(mod), Handlers, LateCallShapes.NullUnderFlow, static _ => false);
        Assert.True(Backend.Logged("midcall-tick: Client.Tick was called after the mod unloaded, so it did nothing"));
        // with the instance on the thread: 0.2.0-dev.33.23's refusal
        Assert.Equal("the mod is unloading", Assert.Throws<InvalidOperationException>(() => As(mod, () => { AddFor(mod); return 0; })).Message);
        Assert.Equal(before, Handlers());
    }

    [Fact]
    public void A_late_post_queues_nothing_and_keeps_nothing()
    {
        var queued = Queued();
        var left = LateCalls.FromModCode(() => Loose("late-post"), typeof(ModCode), nameof(ModCode.Post));
        Assert.Equal(queued, Queued());
        Assert.True(LateCalls.Collected(left));
    }

    [Fact]
    public void A_live_mods_own_thread_Tick_handler_goes_with_it()
    {
        var before = Handlers();
        var left = LiveThenUnloaded("own-tick", nameof(ModCode.Subscribe), () => Assert.Equal(before + 1, Handlers()));
        Assert.Equal(before, Handlers());
        Assert.True(LateCalls.Collected(left));
    }

    [Fact]
    public void Work_a_mod_posted_does_not_outlive_it()
    {
        var before = Queued();
        var left = LiveThenUnloaded("own-post", nameof(ModCode.Post), () => Assert.Equal(before + 2, Queued()));
        // where no client world steps, the queue is never read: the unload dropped the work in place
        Assert.True(LateCalls.Collected(left));
    }

    // The mod's code from a second copy of this assembly, called on a thread of its own with no mod on it; then its unload.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference[] LiveThenUnloaded(string id, string method, Action whileLoaded)
    {
        var mod = Loose(id);
        var context = new AssemblyLoadContext(id, isCollectible: true);
        var copy = context.LoadFromAssemblyPath(typeof(ModCode).Assembly.Location);
        ModContext.Remember(copy, mod);
        var call = copy.GetType(typeof(ModCode).FullName!)!.GetMethod(method)!;
        var thread = new Thread(() => call.Invoke(null, null));
        thread.Start();
        thread.Join();
        whileLoaded();
        mod.Retire();
        context.Unload();
        return [new WeakReference(context), new WeakReference(mod)];
    }
}
