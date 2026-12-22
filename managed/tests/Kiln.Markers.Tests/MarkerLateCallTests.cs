// SPDX-License-Identifier: MIT
// Kiln 1.0's late calls in Kiln.Markers: what a mod that already unloaded calls (its own thread, a timer, an await) sets,
// sends, captures and subscribes nothing; a live mod's own thread is that mod's, so what it files goes when the mod
// unloads; the retired instance's own call keeps 0.2.0-dev.33.23's "is unloading" throw.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace MarkersTests;

public sealed class MarkerLateCallTests() : MarkersFixture
{
    private static readonly MarkerSpec Gate = new("gate", new WorldPosition(3670, 820, 1500), "Raid entrance", MarkerIcon.None,
        MarkerSurface.Compass | MarkerSurface.World);

    [Fact]
    public void A_late_call_files_nothing()
    {
        var mod = Mod("late.mod", 11);
        foreach (var row in new[] { "markers.anchors.client", "markers.anchors.server" })
            Capabilities.Report(row, CapabilityState.Available, CapabilityReason.None, null);
        FakeMarkers.ClientEpoch = 5;  // both worlds are up: only the lateness refuses
        FakeMarkers.ServerEpoch = 3;
        var answers = new List<bool>();
        var calls = new (string Name, Action Call)[]
        {
            ("Set", () => answers.Add(Markers.Set(Gate).Ok)),
            ("Remove", () => answers.Add(Markers.Remove("gate").Ok)),
            ("Clear", () => answers.Add(Markers.Clear().Ok)),
            ("Send", () => answers.Add(Markers.Send(EntityId.None, Gate).Ok)),
            ("Unsend", () => answers.Add(Markers.Unsend(EntityId.None, "gate").Ok)),
            ("SuppressSent", () => answers.Add(Markers.SuppressSent(new EntityId(7), "gate").Ok)),
            ("ClearSent", () => answers.Add(Markers.ClearSent().Ok)),
            ("CaptureAnchorAsync", () => answers.Add(Markers.CaptureAnchorAsync(new EntityId(7)).Result.Ok)),
            ("CaptureServerAnchor", () => answers.Add(Markers.CaptureServerAnchor(new EntityId(7)).Ok)),
            ("SetNameplate", () => answers.Add(Markers.SetNameplate("name", new EntityId(7), "Guard").Result.Ok)),
        };
        var kept = new List<string>();
        foreach (var (name, call) in calls)
        {
            try { LateCalls.LateCall(mod, call, () => FakeMarkers.Calls.Count, refused: LateCalls.IsUnloadingRefusal); }
            catch (LateCallException e) { kept.Add($"{name}: {e.Message}"); }
        }
        Assert.True(kept.Count == 0, string.Join("\n", kept));
        Assert.Equal(calls.Length, answers.Count);  // the no-mod shape answered each; the retired instance's two shapes threw
        Assert.DoesNotContain(true, answers);
    }

    [Fact]
    public void A_late_subscription_adds_no_handler()
    {
        var mod = Mod("late.events", 11);
        var kept = new List<string>();
        foreach (var (name, call) in new (string, Action)[]
                 {
                     ("Changed", () => Markers.Changed += OnChanged),
                     ("CatalogChanged", () => Markers.CatalogChanged += OnCatalog),
                     ("VisibilityChanged", () => Markers.VisibilityChanged += OnVisibility),
                 })
        {
            try { LateCalls.LateCall(mod, call, Handlers); }
            catch (LateCallException e) { kept.Add($"{name}: {e.Message}"); }
        }
        Assert.True(kept.Count == 0, string.Join("\n", kept));
    }

    // The mod unloads between the caller's lookup and the check, on a thread of its own (no mod on it): a late call by then,
    // answered as one. With the retired instance on the thread it keeps "is unloading".
    [Fact]
    public void A_mod_that_unloads_during_its_own_threads_call_is_a_late_call()
    {
        var mod = Mod("mid.mod", 13);
        mod.Retire();
        Assert.Null(ModContext.CurrentMod);
        Assert.Null(Markers.Usable("Set", mod));
        ModContext.CurrentMod = mod;
        try
        {
            Assert.Equal("Markers.Set: the mod mid.mod is unloading",
                Assert.Throws<InvalidOperationException>(() => Markers.Usable("Set", mod)).Message);
        }
        finally { ModContext.CurrentMod = null; }
    }

    [Fact]
    public void What_a_live_mods_own_thread_files_is_that_mods_and_goes_when_it_unloads()
    {
        var mod = Mod("live.mod", 12);
        Backend.TickThreadId = Environment.CurrentManagedThreadId;  // the mod's own thread is not the tick thread
        var before = Handlers();
        Exception? error = null;
        MarkerResult? set = null;
        var flow = ModAttribution.Enter(mod);  // the thread is started by the mod: it carries its flow and no CurrentMod
        var thread = new Thread(() =>
        {
            try
            {
                set = Markers.Set(Gate);
                Markers.Changed += OnChanged;
            }
            catch (Exception e) { error = e; }
        });
        thread.Start();
        ModAttribution.Restore(flow);
        thread.Join();
        Assert.Null(error);
        Assert.True(set!.Ok);
        Assert.Contains("bind 12 live.mod", FakeMarkers.Calls);
        Assert.Contains("set 12 gate", FakeMarkers.Calls);
        Assert.NotEqual(before, Handlers());

        mod.Retire();
        Assert.Contains("release 12", FakeMarkers.Calls);
        Assert.Equal(before, Handlers());
    }

    private static (int, int, int) Handlers() =>
        (Markers.ChangedHandlers.Count, Markers.CatalogHandlers.Count, Markers.VisibilityHandlers.Count);

    private static void OnChanged(MarkerChangedEvent e) { }

    private static void OnCatalog(MarkerCatalogChangedEvent e) { }

    private static void OnVisibility(MarkerVisibilityChangedEvent e) { }
}
