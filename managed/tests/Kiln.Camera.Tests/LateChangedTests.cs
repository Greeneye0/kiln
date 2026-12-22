// SPDX-License-Identifier: MIT
// Late calls into Camera.Changed (since 1.0): a mod that already unloaded subscribes nothing, and a handler a live mod adds
// from its own thread goes when that mod unloads.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace CameraTests;

public sealed class LateChangedTests
{
    private static int Handlers() =>
        ((Array)typeof(Camera).GetField("_handlers", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!).Length;

    private static ModContext Mod(string id) => HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "."), 0x73, ".");

    internal static class ModCode
    {
        public static void Subscribe() => Camera.Changed += OnChanged;

        private static void OnChanged(CameraChange change) { }
    }

    [Fact]
    public void A_late_Changed_subscription_adds_nothing()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        Action<CameraChange> handler = static _ => { };
        LateCalls.LateCall(Mod("late-changed"), () => Camera.Changed += handler, Handlers, refused: LateCalls.IsUnloadingRefusal);
    }

    [Fact]
    public void A_live_mods_own_thread_Changed_handler_goes_with_it()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var before = Handlers();
        var left = LiveThenUnloaded(() => Assert.Equal(before + 1, Handlers()));
        Assert.Equal(before, Handlers());
        Assert.True(LateCalls.Collected(left));
    }

    // The mod's code from a second copy of this assembly, on a thread of its own with no mod on it; then its unload.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] LiveThenUnloaded(Action whileLoaded)
    {
        var mod = Mod("own-changed");
        var context = new AssemblyLoadContext("own-changed", isCollectible: true);
        var copy = context.LoadFromAssemblyPath(typeof(ModCode).Assembly.Location);
        ModContext.Remember(copy, mod);
        var call = copy.GetType(typeof(ModCode).FullName!)!.GetMethod(nameof(ModCode.Subscribe))!;
        var thread = new Thread(() => call.Invoke(null, null));
        thread.Start();
        thread.Join();
        whileLoaded();
        mod.Retire();
        context.Unload();
        return [new WeakReference(context), new WeakReference(mod)];
    }
}
