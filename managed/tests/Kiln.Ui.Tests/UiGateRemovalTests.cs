// SPDX-License-Identifier: MIT
// localUi.provider's managed half (UiGateRemoval) against a fake kiln.internal.ui.values.host table and the fake
// kiln.ui.values table: Kiln.Ui binds its disposer once, only to the exact table, and the disposer the core calls at the
// Gate turn removes the requester's own registration as its Dispose does (the bridge drops it, kiln.ui.values unsubscribes
// it, ProviderChanged says Removed once), answers 2 with nothing changed for another mod's and 0 for a handle none of the
// bridges keeps (an observer, a retired or already removed one). The native half (owner check, liveness before and after
// the call, no locks held, the Gate refusals) is native/core/tests/ui_values_gate_remove_test.inc's and ui_gate_local_test.cpp's.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.FakeUi;
using Xunit;

namespace UiValuesTestSuite;

internal static unsafe class FakeUiHost
{
    public static UiGateRemoval.HostTable* Table;
    public static int Binds;
    public static int BindRc;
    public static nint Fn;
    public static nint User;

    public static void Install()
    {
        Free();
        Table = (UiGateRemoval.HostTable*)NativeMemory.AllocZeroed((nuint)sizeof(UiGateRemoval.HostTable));
        Table->Size = (uint)sizeof(UiGateRemoval.HostTable);
        Table->Version = UiGateRemoval.Version;
        Table->BindGateDisposer = &Bind;
        Binds = BindRc = 0;
        Fn = User = 0;
    }

    public static void Free()
    {
        if (Table != null) NativeMemory.Free(Table);
        Table = null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Bind(delegate* unmanaged[Cdecl]<ulong, ulong, void*, int> fn, void* user)
    {
        Binds++;
        Fn = (nint)fn;
        User = (nint)user;
        return BindRc;
    }

    /// <summary>The core's call at the Gate turn, through the pointer Kiln.Ui bound.</summary>
    public static int Dispose(ulong requester, ulong handle)
    {
        Assert.NotEqual(0, Fn);
        return ((delegate* unmanaged[Cdecl]<ulong, ulong, void*, int>)Fn)(requester, handle, (void*)User);
    }

    // The fake kiln.ui.values backend plus the private host table (absent when Hidden: a server, safe idle, an older core).
    public sealed class Backend(FakeUiValues.Backend inner) : IKilnBackend
    {
        public bool Hidden;
        public readonly List<(string Name, uint Version)> Asked = [];
        public string Version => inner.Version;
        public bool IsTickThread => inner.IsTickThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint minVersion)
        {
            if (name != UiGateRemoval.Service) return inner.Service(name, minVersion);
            Asked.Add((name, minVersion));
            return Hidden ? 0 : (nint)Table;
        }
        public ulong OwnerCreate(string id) => inner.OwnerCreate(id);
        public List<string> Logs => inner.Logs;
    }
}

[Collection(UiSerial.Name)]
public sealed unsafe class UiGateRemovalTests : IDisposable
{
    private readonly IKilnBackend _previous;
    private readonly FakeUiHost.Backend _backend;
    private readonly List<(UiValueProviderChange Change, string Mod)> _changes = [];
    private static readonly string[] Rows =
        ["ui.values.detail", "ui.values.slot", "ui.values.held", "ui.values.hud", "ui.values.tooltip_lines", "ui.slots.inspect",
         "ui.tooltip.lines", "ui.tooltip.values"];

    public UiGateRemovalTests()
    {
        _previous = Backend.Current;
        FakeUiValues.Install();
        FakeUiValues.Table->Header.Size = (uint)sizeof(UiValuesNative.TooltipTable);
        FakeUiHost.Install();
        _backend = new FakeUiHost.Backend(new FakeUiValues.Backend(new HashSet<string>(Rows)));
        Backend.Current = _backend;
        UiValuesNative.ResetForTests();
        UiValueBridge.ResetForTests();
        UiValueEvents.ResetForTests();
        UiSlotsBridge.ResetForTests();
        UiTooltipBridge.ResetForTests();
        UiTooltipNative.ResetForTests();
        UiGateRemoval.ResetForTests();
        Events.Reset();
        Events.On<UiValueProviderChangedEvent>(e => _changes.Add((e.Change, e.Mod)));
    }

    public void Dispose()
    {
        UiGateRemoval.ResetForTests();
        UiTooltipNative.ResetForTests();
        UiTooltipBridge.ResetForTests();
        UiSlotsBridge.ResetForTests();
        Events.Reset();
        UiValueBridge.ResetForTests();
        UiValueEvents.ResetForTests();
        Backend.Current = _previous;
        UiValuesNative.ResetForTests();
        FakeUiHost.Free();
        FakeUiValues.Free();
    }

    private static UiProviderDecision Pass(in UiValueContext c, in UiItemView v, UiBarValue a) => UiProviderDecision.Pass;

    private static ModContext Mod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private static T As<T>(ModContext mod, Func<T> register)
    {
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try { return register(); }
        finally { HostAccess.Current = previous; }
    }

    private List<(UiValueProviderChange, string)> Changes()
    {
        Events.DrainQueued();
        return [.. _changes];
    }

    [Fact]
    public void Kiln_Ui_binds_its_disposer_once_at_its_first_provider()
    {
        Assert.Equal(0, FakeUiHost.Binds);  // nothing asked before a provider is accepted
        Assert.Empty(_backend.Asked);
        var first = Ui.Values.Hud(HudValue.Health, Pass);
        Assert.True(first.Ok);
        Assert.Equal(1, FakeUiHost.Binds);
        Assert.NotEqual(0, FakeUiHost.Fn);
        Assert.Equal(0, FakeUiHost.User);
        Assert.Equal([(UiGateRemoval.Service, UiGateRemoval.Version)], _backend.Asked);
        Ui.Values.Hud(HudValue.Mana, Pass);
        Ui.Tooltip.AddLines((in UiValueContext c, in UiItemView v) => UiTooltipLines.None);
        Assert.Equal(1, FakeUiHost.Binds);  // once per process
        Assert.Single(_backend.Asked);  // cheap afterwards: not even asked
    }

    [Fact]
    public void A_missing_or_inexact_table_is_not_bound_and_asked_again_at_the_next_provider()
    {
        _backend.Hidden = true;
        Assert.True(Ui.Values.Hud(HudValue.Health, Pass).Ok);  // the provider itself is unaffected
        Assert.Equal(0, FakeUiHost.Binds);
        _backend.Hidden = false;
        FakeUiHost.Table->Size = (uint)sizeof(UiGateRemoval.HostTable) + 8;  // a different table: exact size only
        Ui.Values.Hud(HudValue.Mana, Pass);
        Assert.Equal(0, FakeUiHost.Binds);
        FakeUiHost.Table->Size = (uint)sizeof(UiGateRemoval.HostTable);
        FakeUiHost.Table->Version = 2;  // exact version only
        Ui.Values.Hud(HudValue.Health, Pass);
        Assert.Equal(0, FakeUiHost.Binds);
        FakeUiHost.Table->Version = UiGateRemoval.Version;
        Ui.Values.Hud(HudValue.Mana, Pass);
        Assert.Equal(1, FakeUiHost.Binds);
        Assert.Equal(4, _backend.Asked.Count);
        Assert.Equal(4, UiValueBridge.Count);
    }

    [Fact]
    public void A_refused_bind_is_logged_once_and_never_retried()
    {
        FakeUiHost.BindRc = 2;
        Ui.Values.Hud(HudValue.Health, Pass);
        Ui.Values.Hud(HudValue.Mana, Pass);
        Assert.Equal(1, FakeUiHost.Binds);
        Assert.Single(_backend.Logs, l => l.Contains("refused Kiln.Ui's Gate disposer (2)"));
    }

    [Fact]
    public void The_requesters_own_bar_is_disposed_as_its_Dispose_does_and_said_once()
    {
        var mod = Mod("gate-remove-own", 70);
        var reg = As(mod, () => Ui.Values.ItemBar(new ItemId(5), Pass));
        var keep = As(mod, () => Ui.Values.Hud(HudValue.Health, Pass));
        Assert.True(reg.Ok);
        Assert.Equal(2, UiValueBridge.Count);
        Assert.Equal(UiGateRemoval.Disposed, FakeUiHost.Dispose(70, reg.Handle));
        Assert.Equal([reg.Handle], FakeUiValues.Unsubscribed);
        Assert.Equal(1, UiValueBridge.Count);  // only that one
        Assert.Equal(UiGateRemoval.NoneHere, FakeUiHost.Dispose(70, reg.Handle));  // a stale handle: none of Kiln.Ui's
        reg.Dispose();  // the mod's own Dispose afterwards does nothing more
        Assert.Equal([reg.Handle], FakeUiValues.Unsubscribed);
        Assert.Equal(
            [(UiValueProviderChange.Added, "gate-remove-own"), (UiValueProviderChange.Added, "gate-remove-own"),
             (UiValueProviderChange.Removed, "gate-remove-own")],
            Changes());
        keep.Dispose();
        Assert.Equal(0, UiValueBridge.Count);
    }

    [Fact]
    public void Another_mods_registration_is_refused_with_nothing_changed()
    {
        var reg = As(Mod("gate-remove-a", 70), () => Ui.Values.Hud(HudValue.Health, Pass));
        Assert.Equal(UiGateRemoval.AnotherMod, FakeUiHost.Dispose(71, reg.Handle));
        Assert.Equal(UiGateRemoval.AnotherMod, FakeUiHost.Dispose(99, reg.Handle));  // Kiln.Ui's own owner is not this mod's either
        Assert.Equal(1, UiValueBridge.Count);
        Assert.Empty(FakeUiValues.Unsubscribed);
        Assert.Equal([(UiValueProviderChange.Added, "gate-remove-a")], Changes());
        Assert.Equal(UiGateRemoval.Disposed, FakeUiHost.Dispose(70, reg.Handle));
    }

    [Fact]
    public void Kilns_own_registration_belongs_to_its_own_owner()
    {
        var reg = Ui.Values.Hud(HudValue.Health, Pass);  // no mod: OwnerOf(null), the backend's owner 99
        Assert.Equal(UiGateRemoval.AnotherMod, FakeUiHost.Dispose(70, reg.Handle));
        Assert.Equal(UiGateRemoval.Disposed, FakeUiHost.Dispose(99, reg.Handle));
        Assert.Equal(0, UiValueBridge.Count);
    }

    [Fact]
    public void Handles_none_of_the_bridges_keep_are_left_alone()
    {
        var mod = Mod("gate-remove-observer", 70);
        var slots = As(mod, () => Ui.Values.SubscribeSlots(_ => { }));  // an observer: not a provider Kiln.Ui disposes here
        Assert.True(slots.Ok);
        Assert.Equal(0, FakeUiHost.Binds);  // an observer binds nothing: the core refuses NoDisposer until a provider came
        var bar = As(mod, () => Ui.Values.Hud(HudValue.Health, Pass));  // the mod's first provider binds the disposer
        Assert.Equal(1, FakeUiHost.Binds);
        Assert.Equal(UiGateRemoval.NoneHere, FakeUiHost.Dispose(70, slots.Handle));
        Assert.Equal(UiGateRemoval.NoneHere, FakeUiHost.Dispose(70, 0));
        Assert.Equal(UiGateRemoval.NoneHere, FakeUiHost.Dispose(70, 0x5576_0000_0000_0001));
        Assert.Equal(UiGateRemoval.NoneHere, FakeUiHost.Dispose(70, ulong.MaxValue));
        Assert.Empty(FakeUiValues.Unsubscribed);
        Assert.Equal(1, UiValueBridge.Count);
        slots.Dispose();
        Assert.Equal([slots.Handle], FakeUiValues.Unsubscribed);
        Assert.Equal(UiGateRemoval.Disposed, FakeUiHost.Dispose(70, bar.Handle));
    }

    [Fact]
    public void A_retired_mods_registration_is_gone_already()
    {
        var mod = Mod("gate-remove-retired", 70);
        var reg = As(mod, () => Ui.Values.Hud(HudValue.Health, Pass));
        mod.Retire();
        Assert.Equal(0, UiValueBridge.Count);
        Assert.Equal(UiGateRemoval.NoneHere, FakeUiHost.Dispose(70, reg.Handle));
        Assert.Equal([reg.Handle], FakeUiValues.Unsubscribed);  // once, by the retirement
    }

    [Fact]
    public void A_faulted_provider_and_its_late_callback_cannot_remove_a_replacement()
    {
        var old = Mod("gate-fault", 70);
        FakeUiValues.NextHandle = (0x5576ul << 48) | 1;
        var reg = As(old, () => Ui.Values.Hud(HudValue.Health,
            (in UiValueContext c, in UiItemView v, UiBarValue a) => throw new InvalidOperationException("provider")));
        var id = (long)Assert.Single(FakeUiValues.Subscribed).User;
        UiValuesNative.ProviderContext context = new() { Kind = (uint)UiValueKind.Health };
        UiValuesNative.ItemView item = default;
        UiValuesNative.BarValue bar = default;
        UiValuesNative.BarEdit edit = default;
        for (var i = 0; i < UiValueBridge.FaultLimit; i++)
            Assert.Equal(UiValuesNative.Internal, UiValueBridge.Call(&context, &item, &bar, &edit, id));
        old.Retire();
        var replacement = As(Mod("gate-fault", 71), () => Ui.Values.Hud(HudValue.Health, Pass));
        Assert.Equal(UiValuesNative.Ok, UiValueBridge.Call(&context, &item, &bar, &edit, id));
        Assert.Equal(UiGateRemoval.NoneHere, FakeUiHost.Dispose(70, reg.Handle));
        Assert.Equal(UiGateRemoval.AnotherMod, FakeUiHost.Dispose(70, replacement.Handle));
        Assert.Equal([reg.Handle], FakeUiValues.Unsubscribed);
        Assert.Equal(UiGateRemoval.Disposed, FakeUiHost.Dispose(71, replacement.Handle));
        Assert.Equal([reg.Handle, replacement.Handle], FakeUiValues.Unsubscribed);
        Assert.Equal([UiValueProviderChange.Added, UiValueProviderChange.Faulted,
                      UiValueProviderChange.Added, UiValueProviderChange.Removed],
                     Changes().Select(c => c.Item1));
    }

    [Fact]
    public void Tooltip_lines_values_and_details_are_removed_the_same_way()
    {
        var mod = Mod("gate-remove-tooltip", 70);
        FakeUiValues.NextHandle = (0x5576ul << 48) | 1;
        var bar = As(mod, () => Ui.Values.Hud(HudValue.Health, Pass));
        var lines = As(mod, () => Ui.Tooltip.AddLines((in UiValueContext c, in UiItemView v) => UiTooltipLines.None));
        var values = As(mod, () => Ui.Tooltip.AddValues((in UiValueContext c, in UiItemView v) => UiTooltipScale.None));
        var details = As(mod, () => Ui.Values.TooltipLines(default, (in UiValueContext c, in UiItemView v) => UiTooltipDecision.None));
        Assert.True(lines.Ok && values.Ok && details.Ok);
        Assert.Equal(UiGateRemoval.AnotherMod, FakeUiHost.Dispose(71, lines.Handle));
        Assert.Equal(UiGateRemoval.Disposed, FakeUiHost.Dispose(70, lines.Handle));
        Assert.Equal(UiGateRemoval.Disposed, FakeUiHost.Dispose(70, values.Handle));
        Assert.Equal(UiGateRemoval.Disposed, FakeUiHost.Dispose(70, details.Handle));
        Assert.Equal([lines.Handle, values.Handle, details.Handle], FakeUiValues.Unsubscribed);
        Assert.Equal(1, UiValueBridge.Count);  // the value bridge still owns its separate registration
        Assert.Equal(UiGateRemoval.Disposed, FakeUiHost.Dispose(70, bar.Handle));
        foreach (var h in new[] { lines.Handle, values.Handle, details.Handle })
            Assert.Equal(UiGateRemoval.NoneHere, FakeUiHost.Dispose(70, h));
        var changes = Changes();
        Assert.Equal(4, changes.Count(c => c.Item1 == UiValueProviderChange.Removed));
        Assert.All(changes, c => Assert.Equal("gate-remove-tooltip", c.Item2));
    }
}
