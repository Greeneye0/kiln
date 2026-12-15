// SPDX-License-Identifier: MIT
// #307: Content.Dispatch per-mod callback timing: slow callbacks are attributed to their owner (including on exceptions),
// handler order and error handling are unchanged, and fast dispatches stay quiet.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class ContentReadyTimingTests : FakeTableTest
{
    private sealed class RecordingBackend(IKilnBackend inner) : IKilnBackend
    {
        public readonly List<(ulong Owner, LogLevel Level, string Text)> Entries = [];
        public Action<ulong, LogLevel, string>? OnLog;

        public string Version => inner.Version;
        public bool IsTickThread => inner.IsTickThread;
        public bool OnServerWorldThread => inner.OnServerWorldThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);

        public void Log(ulong owner, LogLevel level, string text)
        {
            lock (Entries) Entries.Add((owner, level, text));
            OnLog?.Invoke(owner, level, text);
            inner.Log(owner, level, text);
        }
    }

    private readonly RecordingBackend _recording;
    private readonly List<ModContext> _mods = [];
    private ulong _owner = 900;
    private long _now = 1_000_000;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(ContentNative.Status* s)
    {
        s->Ready = 0;
        s->ReloadPending = 0;
        s->Generation = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeLabel(ulong owner, NativeStr label) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeRevert(ulong owner) => 0;

    public ContentReadyTimingTests()
    {
        _recording = new RecordingBackend(Backend);
        Kiln.Backend.Current = _recording;
        var t = Alloc<ContentNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(ContentNative.Table), Version = 4 };
        t->GetStatus = &FakeStatus;
        t->LabelOwner = &FakeLabel;
        t->RevertOwner = &FakeRevert;
        Swap(typeof(Content), "_table", Box(t));
        Content.ReadyTimingClock = () => _now;
    }

    public override void Dispose()
    {
        Content.ReadyTimingClock = null;
        foreach (var mod in _mods) mod.Retire();
        Kiln.Backend.Current = Backend;
        base.Dispose();
    }

    private void Spend(double ms) => _now += Content.ReadyTicksOf(ms);

    private ModContext AddMod(string id)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "/mods/" + id), _owner++, ".");
        _mods.Add(mod);
        return mod;
    }

    private static void RegisterReady(ModContext mod, Action<ContentReadyEvent> handler)
    {
        var prev = HostAccess.Current;
        HostAccess.Current = mod;
        try { Content.OnReady(handler); }
        finally { HostAccess.Current = prev; }
    }

    [Fact]
    public void Fast_callbacks_stay_quiet_and_preserve_order_and_context()
    {
        var outer = ModContext.CurrentMod;
        var a = AddMod("fast-a");
        var b = AddMod("fast-b");
        var seen = new List<string>();
        RegisterReady(a, e => { Spend(5); seen.Add($"a:{e.Generation}:{e.Reload}:{ModContext.CurrentMod?.Info.Id}"); });
        RegisterReady(b, e => { Spend(10); seen.Add($"b:{e.Generation}:{e.Reload}:{ModContext.CurrentMod?.Info.Id}"); });

        Content.Dispatch(42, reload: true);

        Assert.Equal(["a:42:True:fast-a", "b:42:True:fast-b"], seen);
        Assert.Same(outer, ModContext.CurrentMod);
        Assert.DoesNotContain(_recording.Entries, e => e.Level is LogLevel.Warn or LogLevel.Error);
    }

    [Fact]
    public void Just_under_threshold_stays_quiet_and_at_threshold_warns_for_the_slow_owner()
    {
        var mod = AddMod("edge-mod");
        RegisterReady(mod, _ => Spend(249));
        Content.Dispatch(1, reload: false);
        Assert.DoesNotContain(_recording.Entries, e => e.Level == LogLevel.Warn);

        var slow = AddMod("slow-mod");
        var fast = AddMod("fast-mod");
        mod.Retire();
        RegisterReady(slow, _ => Spend(250));
        RegisterReady(fast, _ => Spend(2));
        Content.Dispatch(2, reload: false);

        var warns = _recording.Entries.Where(e => e.Level == LogLevel.Warn).ToList();
        var w = Assert.Single(warns);
        Assert.Equal(slow.Owner, w.Owner);
        Assert.Contains("slow-mod", w.Text);
        Assert.Contains("250 ms", w.Text);
        Assert.DoesNotContain("fast-mod", w.Text);
    }

    [Fact]
    public void Slow_throwing_callback_is_attributed_to_its_owner_without_affecting_order_or_later_handlers()
    {
        var outer = ModContext.CurrentMod;
        var first = AddMod("before-mod");
        var bad = AddMod("throwing-slow");
        var after = AddMod("after-mod");
        var order = new List<string>();

        RegisterReady(first, _ => { Spend(3); order.Add("first"); });
        RegisterReady(bad, _ =>
        {
            order.Add("bad");
            Spend(420);
            throw new InvalidOperationException("callback boom");
        });
        RegisterReady(after, _ => { Spend(4); order.Add("after"); });

        // Slow logging must not be charged to the next handler
        _recording.OnLog = (_, _, _) => Spend(800);

        Content.Dispatch(7, reload: false);

        Assert.Equal(["first", "bad", "after"], order);
        Assert.Same(outer, ModContext.CurrentMod);

        var errors = _recording.Entries.Where(e => e.Level == LogLevel.Error).ToList();
        var err = Assert.Single(errors);
        Assert.Equal(bad.Owner, err.Owner);
        Assert.Contains("Content.OnReady handler threw", err.Text);
        Assert.Contains("callback boom", err.Text);

        var warns = _recording.Entries.Where(e => e.Level == LogLevel.Warn).ToList();
        var warn = Assert.Single(warns);
        Assert.Equal(bad.Owner, warn.Owner);
        Assert.Contains("throwing-slow", warn.Text);
        Assert.Contains("420 ms", warn.Text);
        Assert.Contains("before throwing", warn.Text);
        Assert.DoesNotContain("after-mod", warn.Text);
    }

    [Fact]
    public void Fast_throwing_callback_logs_error_only_without_slow_warning()
    {
        var bad = AddMod("fast-thrower");
        var after = AddMod("survivor");
        var ranAfter = false;
        RegisterReady(bad, _ => { Spend(2); throw new InvalidOperationException("quick boom"); });
        RegisterReady(after, _ => { Spend(1); ranAfter = true; });

        Content.Dispatch(3, reload: false);

        Assert.True(ranAfter);
        Assert.Single(_recording.Entries, e => e.Level == LogLevel.Error && e.Owner == bad.Owner);
        Assert.DoesNotContain(_recording.Entries, e => e.Level == LogLevel.Warn);
    }

    [Fact]
    public void Multiple_handlers_from_one_mod_summing_over_threshold_attribute_to_that_owner()
    {
        var split = AddMod("two-handlers");
        var fast = AddMod("tiny");
        RegisterReady(split, _ => Spend(150));
        RegisterReady(split, _ => Spend(150));
        RegisterReady(fast, _ => Spend(1));

        Content.Dispatch(4, reload: false);

        var warns = _recording.Entries.Where(e => e.Level == LogLevel.Warn).ToList();
        var warn = Assert.Single(warns);
        Assert.Equal(split.Owner, warn.Owner);
        Assert.Contains("two-handlers", warn.Text);
        Assert.Contains("300 ms", warn.Text);
        Assert.Contains("2 handlers", warn.Text);
    }

    [Fact]
    public void Combined_slow_dispatch_across_subthreshold_mods_names_slowest_mods_in_order()
    {
        var a = AddMod("mod-a");
        var b = AddMod("mod-b");
        var c = AddMod("mod-c");
        RegisterReady(a, _ => Spend(120));
        RegisterReady(b, _ => Spend(160));
        RegisterReady(c, _ => Spend(5));

        Content.Dispatch(5, reload: false);

        var warns = _recording.Entries.Where(e => e.Level == LogLevel.Warn).ToList();
        var warn = Assert.Single(warns);
        Assert.Equal(0UL, warn.Owner);
        Assert.Contains("285 ms", warn.Text);
        var posB = warn.Text.IndexOf("mod-b 160 ms", StringComparison.Ordinal);
        var posA = warn.Text.IndexOf("mod-a 120 ms", StringComparison.Ordinal);
        var posC = warn.Text.IndexOf("mod-c 5 ms", StringComparison.Ordinal);
        Assert.True(posB >= 0 && posA > posB && posC > posA, $"unexpected order in: {warn.Text}");
    }

    [Fact]
    public void Slow_mod_plus_heavy_subthreshold_mods_still_attributes_remaining_stall()
    {
        var a = AddMod("mod-a");
        var b = AddMod("mod-b");
        var c = AddMod("mod-c");
        RegisterReady(a, _ => Spend(260));
        RegisterReady(b, _ => Spend(200));
        RegisterReady(c, _ => Spend(200));

        Content.Dispatch(6, reload: false);

        var warns = _recording.Entries.Where(e => e.Level == LogLevel.Warn).ToList();
        Assert.Equal(2, warns.Count);
        Assert.Equal(a.Owner, warns[0].Owner);
        Assert.Contains("mod-a", warns[0].Text);
        Assert.Contains("260 ms", warns[0].Text);
        Assert.Equal(0UL, warns[1].Owner);
        Assert.Contains("660 ms", warns[1].Text);
        Assert.Contains("mod-a 260 ms", warns[1].Text);
        Assert.Contains("mod-b 200 ms", warns[1].Text);
        Assert.Contains("mod-c 200 ms", warns[1].Text);

        // One mod with an individually-slow handler plus additional sub-threshold handlers summing >= 250 ms
        a.Retire();
        b.Retire();
        c.Retire();
        _recording.Entries.Clear();

        var multi = AddMod("multi-heavy");
        RegisterReady(multi, _ => Spend(260));
        RegisterReady(multi, _ => Spend(180));
        RegisterReady(multi, _ => Spend(180));

        Content.Dispatch(7, reload: false);

        var multiWarns = _recording.Entries.Where(e => e.Level == LogLevel.Warn).ToList();
        Assert.Equal(2, multiWarns.Count);
        Assert.All(multiWarns, w => Assert.Equal(multi.Owner, w.Owner));
        Assert.Contains("260 ms", multiWarns[0].Text);
        Assert.Contains("620 ms", multiWarns[1].Text);
        Assert.Contains("3 handlers", multiWarns[1].Text);
    }

    [Fact]
    public void Throwing_logger_retired_mod_and_outer_contexts_preserve_order_attribution_and_restoration()
    {
        var outerMod = AddMod("outer-mod");
        var outerSync = new SynchronizationContext();
        var prevMod = HostAccess.Current;
        var prevSync = SynchronizationContext.Current;
        var first = AddMod("first-mod");
        var retired = AddMod("retired-mod");
        var bad = AddMod("bad-mod");
        var after = AddMod("after-mod");
        var seen = new List<string>();

        RegisterReady(first, _ => { Spend(2); seen.Add($"first:{ModContext.CurrentMod?.Info.Id}"); });
        RegisterReady(retired, _ => { Spend(500); seen.Add("retired"); });
        RegisterReady(bad, _ => { seen.Add("bad"); Spend(300); throw new InvalidOperationException("handler boom"); });
        RegisterReady(after, _ =>
        {
            Spend(2);
            seen.Add($"after:{ModContext.CurrentMod?.Info.Id}:{ReferenceEquals(SynchronizationContext.Current, after.Scheduler.SynchronizationContext)}");
        });
        retired.Retire();

        _recording.OnLog = (_, level, _) =>
        {
            if (level == LogLevel.Error) throw new InvalidOperationException("logger boom");
        };

        HostAccess.Current = outerMod;
        SynchronizationContext.SetSynchronizationContext(outerSync);
        try
        {
            Content.Dispatch(8, reload: false);
            Assert.Same(outerMod, ModContext.CurrentMod);
            Assert.Same(outerSync, SynchronizationContext.Current);
        }
        finally
        {
            _recording.OnLog = null;
            HostAccess.Current = prevMod;
            SynchronizationContext.SetSynchronizationContext(prevSync);
        }

        Assert.Equal(["first:first-mod", "bad", "after:after-mod:True"], seen);
        var warns = _recording.Entries.Where(e => e.Level == LogLevel.Warn).ToList();
        var warn = Assert.Single(warns);
        Assert.Equal(bad.Owner, warn.Owner);
        Assert.Contains("bad-mod", warn.Text);
        Assert.Contains("300 ms", warn.Text);
        Assert.Contains("before throwing", warn.Text);
    }
}
