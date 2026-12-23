// SPDX-License-Identifier: MIT
// Kiln.Capabilities against a fake kiln.caps table (the header's rules over a managed model) and without one.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.Api.Tests;

/// <summary>A kiln.caps v1 table (native/core/abi/services/kiln_caps.h) over a managed model: one report per owner and
/// name, the worst one shown (core first among equals, then the oldest), a sticky session flag, core names refused as
/// pending, subscribers called after the change. Counts every call.</summary>
internal sealed unsafe class FakeCaps : IDisposable
{
    private static FakeCaps? _current;

    private sealed record Report(ulong Owner, uint State, uint Reason, string Text, string Source, long Order);

    private readonly Dictionary<string, List<Report>> _reports = new(StringComparer.Ordinal);
    private readonly HashSet<string> _session = new(StringComparer.Ordinal);
    private readonly HashSet<string> _coreNames = new(StringComparer.Ordinal);
    private readonly List<(nint Fn, nint User)> _subscribers = [];
    private readonly List<nint> _strings = [];
    private readonly Capabilities.CapsTable* _table;
    private readonly FakeServiceRegistration _registration;
    private readonly object _mu = new();
    private long _order;

    public ulong Generation = 1;
    public int Calls;
    public int Walks;  // count() calls
    public ulong SubscribedOwner;

    /// <summary>Runs once inside the next at() (a change on another thread whose callback has not come yet).</summary>
    public Action? DuringAt;

    /// <summary>Runs once after the next report was stored, before report() returns (a reentrant subscriber).</summary>
    public Action? AfterReport;

    /// <summary>Keep change callbacks until <see cref="Deliver"/> (a core that calls back from its own thread, later).</summary>
    public bool Defer;
    private readonly List<(Capabilities.CapRow Row, uint Change)> _deferred = [];

    public void Deliver()
    {
        (Capabilities.CapRow Row, uint Change)[] calls;
        lock (_mu)
        {
            calls = _deferred.ToArray();
            _deferred.Clear();
        }
        foreach (var (row, change) in calls) Call(row, change);
    }

    public FakeCaps(FakeBackend backend)
    {
        _current = this;
        _table = (Capabilities.CapsTable*)NativeMemory.AllocZeroed((nuint)sizeof(Capabilities.CapsTable));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(Capabilities.CapsTable), Version = 1 };
        _table->Count = &Count;
        _table->At = &At;
        _table->Find = &Find;
        _table->Report = &ReportFn;
        _table->Subscribe = &Subscribe;
        _table->Unsubscribe = &Unsubscribe;
        _table->Generation = &Gen;
        _registration = new FakeServiceRegistration(backend.Tables, "kiln.caps", (nint)_table);
    }

    public void Dispose()
    {
        _registration.Dispose();
        if (ReferenceEquals(_current, this)) _current = null;
        NativeMemory.Free(_table);
        foreach (var s in _strings) Marshal.FreeHGlobal(s);
    }

    /// <summary>The core's own report (owner 0): a sigdb feature or a service row.</summary>
    public void Core(string name, CapabilityState state, CapabilityReason reason = CapabilityReason.None, string text = "",
        string source = "sigdb", bool notify = true)
    {
        lock (_mu) _coreNames.Add(name);
        Set(0, name, (uint)state, (uint)reason, text, source, notify);
    }

    /// <summary>Every report of <paramref name="name"/> goes (its owners were revoked).</summary>
    public void Remove(string name)
    {
        Capabilities.CapRow row;
        lock (_mu)
        {
            var before = Visible(name);
            if (before is null || !_reports.Remove(name)) return;
            Generation++;
            row = Fill(before, name);
        }
        Notify(row, 2);
    }

    public int Subscribers
    {
        get { lock (_mu) return _subscribers.Count; }
    }

    private void Set(ulong owner, string name, uint state, uint reason, string text, string source, bool notify)
    {
        Capabilities.CapRow row;
        lock (_mu)
        {
            var before = Visible(name);
            if (!_reports.TryGetValue(name, out var list)) _reports[name] = list = [];
            var i = list.FindIndex(r => r.Owner == owner);
            var order = i >= 0 ? list[i].Order : ++_order;
            var report = new Report(owner, state, reason, text, source, order);
            if (i >= 0) list[i] = report;
            else list.Add(report);
            var flagged = state == 2 && _session.Add(name);
            var after = Visible(name)!;
            if (!flagged && before is not null && Same(before, after)) return;
            Generation++;
            if (!notify) return;
            row = Fill(after, name);
        }
        Notify(row, 1);
    }

    private static bool Same(Report a, Report b) =>
        a.State == b.State && a.Reason == b.Reason && a.Text == b.Text && a.Source == b.Source;

    private static int Rank(uint state) => state switch { 0 => 0, 2 => 1, _ => 2 };

    private Report? Visible(string name) =>
        _reports.TryGetValue(name, out var list) && list.Count > 0
            ? list.OrderBy(r => Rank(r.State)).ThenBy(r => r.Owner == 0 ? 0 : 1).ThenBy(r => r.Order).First()
            : null;

    // After the model's lock is released, on the thread that made the change (as the header says).
    private void Notify(Capabilities.CapRow row, uint change)
    {
        lock (_mu)
            if (Defer)
            {
                _deferred.Add((row, change));
                return;
            }
        Call(row, change);
    }

    private void Call(Capabilities.CapRow row, uint change)
    {
        (nint Fn, nint User)[] subscribers;
        lock (_mu) subscribers = _subscribers.ToArray();
        foreach (var (fn, user) in subscribers)
            ((delegate* unmanaged[Cdecl]<Capabilities.CapRow*, uint, void*, void>)fn)(&row, change, (void*)user);
    }

    private Capabilities.CapRow Fill(Report r, string name) => new()
    {
        Size = (uint)sizeof(Capabilities.CapRow),
        State = r.State,
        Reason = r.Reason,
        Flags = _session.Contains(name) ? 1u : 0u,
        Name = Str(name),
        Text = Str(r.Text),
        Source = Str(r.Source),
    };

    private NativeStr Str(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        var p = Marshal.AllocHGlobal(Math.Max(bytes.Length, 1));
        Marshal.Copy(bytes, 0, p, bytes.Length);
        lock (_mu) _strings.Add(p);
        return new NativeStr { Ptr = (byte*)p, Len = (nuint)bytes.Length };
    }

    private string[] SortedNames() => _reports.Where(kv => kv.Value.Count > 0).Select(kv => kv.Key).Order(StringComparer.Ordinal).ToArray();

    // ---- the table ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Count()
    {
        var f = _current!;
        Interlocked.Increment(ref f.Calls);
        Interlocked.Increment(ref f.Walks);
        lock (f._mu) return (uint)f.SortedNames().Length;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int At(uint index, Capabilities.CapRow* out_)
    {
        var f = _current!;
        Interlocked.Increment(ref f.Calls);
        if (Interlocked.Exchange(ref f.DuringAt, null) is { } during) during();
        if (out_ == null || out_->Size < (uint)sizeof(Capabilities.CapRow)) return 1;
        lock (f._mu)
        {
            var names = f.SortedNames();
            if (index >= names.Length) return 2;
            *out_ = f.Fill(f.Visible(names[index])!, names[index]);
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Find(NativeStr name, Capabilities.CapRow* out_)
    {
        var f = _current!;
        Interlocked.Increment(ref f.Calls);
        var n = name.ToString();
        lock (f._mu)
        {
            if (f.Visible(n) is not { } row) return 2;
            *out_ = f.Fill(row, n);
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReportFn(ulong owner, NativeStr name, uint state, uint reason, NativeStr text)
    {
        var f = _current!;
        Interlocked.Increment(ref f.Calls);
        var n = name.ToString();
        if (owner == 0 || !Capabilities.ValidName(n) || state > 2 || reason == (uint)CapabilityReason.Unknown || (state == 1) != (reason == 0)) return 1;
        lock (f._mu)
            if (state == 2 && f._coreNames.Contains(n)) return 1;
        f.Set(owner, n, state, reason, text.ToString(), owner == 777 ? Capabilities.OwnerId : $"owner:{owner}", true);
        Interlocked.Exchange(ref f.AfterReport, null)?.Invoke();
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe(ulong owner, delegate* unmanaged[Cdecl]<Capabilities.CapRow*, uint, void*, void> fn, void* user, ulong* handle)
    {
        var f = _current!;
        Interlocked.Increment(ref f.Calls);
        lock (f._mu)
        {
            f.SubscribedOwner = owner;
            f._subscribers.Add(((nint)fn, (nint)user));
            *handle = (ulong)f._subscribers.Count;
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unsubscribe(ulong handle)
    {
        Interlocked.Increment(ref _current!.Calls);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong Gen()
    {
        var f = _current!;
        Interlocked.Increment(ref f.Calls);
        lock (f._mu) return f.Generation;
    }
}

public sealed class CapabilitiesTests : KilnTest
{
    private readonly List<CapabilityChangedEvent> _changes = [];

    public CapabilitiesTests()
    {
        Capabilities.Reset();
        Events.On<CapabilityChangedEvent>(_changes.Add);
    }

    public override void Dispose()
    {
        Capabilities.Reset();
        base.Dispose();
    }

    private FakeCaps Native()
    {
        var caps = new FakeCaps(Backend);
        caps.Core("items.fuel", CapabilityState.Unavailable, CapabilityReason.SymbolMissing, "symbol items/FuelTick: find[0]: 0 matches");
        caps.Core("kiln.items", CapabilityState.Available, text: "v3", source: "core");
        caps.Core("net.kick", CapabilityState.Available);
        return caps;
    }

    // ------------------------------------------------------------------------------- reads --------------------

    [Fact]
    public void Is_Get_Why_and_All_read_the_native_rows()
    {
        using var caps = Native();
        Assert.False(Capabilities.Is("items.fuel"));
        Assert.True(Capabilities.Is("net.kick"));
        Assert.True(Game.HasFeature("kiln.items"));
        var fuel = Capabilities.Get("items.fuel");
        Assert.Equal(new Capability("items.fuel", CapabilityState.Unavailable, CapabilityReason.SymbolMissing,
            "symbol items/FuelTick: find[0]: 0 matches", "sigdb"), fuel);
        Assert.False(fuel.IsAvailable);
        Assert.Equal("items.fuel is unavailable: symbol items/FuelTick: find[0]: 0 matches (symbol-missing, from sigdb).",
            Capabilities.Why("items.fuel"));
        Assert.Equal("net.kick is available.", Capabilities.Why("net.kick"));
        Assert.Equal("kiln.items is available: v3.", Capabilities.Why("kiln.items"));
        Assert.Equal(["items.fuel", "kiln.items", "net.kick"], Capabilities.All.Select(r => r.Name));
        Assert.Equal(777ul, caps.SubscribedOwner);  // Kiln's own owner (FakeBackend.OwnerCreate)
    }

    [Fact]
    public void An_unknown_name_is_unavailable_with_reason_unknown_and_no_fallback_with_a_native_table()
    {
        using var caps = Native();
        Assert.False(Capabilities.Is("no.such"));
        Assert.Equal(new Capability("no.such", CapabilityState.Unavailable, CapabilityReason.Unknown,
            "no capability of this name is registered", ""), Capabilities.Get("no.such"));
        // a managed service's row (visuals.held_glow in OnLoad) is not there before the service's first use: Why says so
        Assert.Equal("no.such is unavailable: no capability of this name is registered (unknown). If one of Kiln's managed services " +
            "has it, it is reported at that service's first use: ask again then.", Capabilities.Why("no.such"));
        Assert.Equal("kiln.such is unavailable: no capability of this name is registered (unknown).", Capabilities.Why("kiln.such"));
        Assert.Throws<ArgumentNullException>(() => Capabilities.Is(null!));
    }

    [Fact]
    public void A_row_held_for_its_game_test_is_unavailable_and_says_which_checks_open_it()
    {
        using var caps = Native();
        caps.Core("camera.fov", CapabilityState.Unavailable, CapabilityReason.Policy, "game test pending: 03-c11, 03-c12", "core");
        caps.Core("net.ban", CapabilityState.Unavailable, CapabilityReason.Policy, "switched off in kiln.json", "core");
        Assert.False(Capabilities.Is("camera.fov"));
        Assert.True(Capabilities.IsHeld("camera.fov"));
        Assert.True(Capabilities.Get("camera.fov").IsHeld);
        Assert.Equal("camera.fov is unavailable: game test pending: 03-c11, 03-c12 (policy, from core).", Capabilities.Why("camera.fov"));
        Assert.False(Capabilities.IsHeld("net.ban"));      // off by policy for another reason
        Assert.False(Capabilities.IsHeld("items.fuel"));   // off because a symbol is missing
        Assert.False(Capabilities.IsHeld("net.kick"));     // available
        Assert.False(Capabilities.IsHeld("no.such"));      // no row
        Assert.False(default(Capability).IsHeld);
        Assert.Throws<ArgumentNullException>(() => Capabilities.IsHeld(null!));
        caps.Core("camera.fov", CapabilityState.Available);  // "preview" lifted it, or the gate entry was removed
        Assert.False(Capabilities.IsHeld("camera.fov"));
        Assert.True(Capabilities.Is("camera.fov"));
    }

    [Fact]
    public void Is_does_not_call_the_native_table_once_the_snapshot_exists()
    {
        using var caps = Native();
        Assert.True(Capabilities.Is("net.kick"));
        var calls = caps.Calls;
        for (var i = 0; i < 1000; i++)
        {
            Assert.True(Capabilities.Is("net.kick"));
            Assert.False(Capabilities.Is("no.such"));
            _ = Capabilities.Get("items.fuel");
        }
        Assert.Equal(calls, caps.Calls);
    }

    [Fact]
    public void Is_allocates_nothing()
    {
        using var caps = Native();
        for (var i = 0; i < 1000; i++) Capabilities.Is("net.kick");
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) Capabilities.Is("net.kick");
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }

    // ------------------------------------------------------------------------------- changes ------------------

    [Fact]
    public void The_snapshot_follows_native_changes_and_posts_one_event_per_row()
    {
        using var caps = Native();
        Assert.True(Capabilities.Is("net.kick"));
        caps.Core("tick", CapabilityState.Available);                                            // new
        caps.Core("net.kick", CapabilityState.Unavailable, CapabilityReason.Policy, "kiln.json"); // changed
        caps.Remove("items.fuel");                                                               // removed
        Assert.True(Capabilities.Is("tick"));
        Assert.False(Capabilities.Is("net.kick"));
        Assert.Equal(CapabilityReason.Unknown, Capabilities.Get("items.fuel").Reason);
        Assert.Empty(_changes);  // the bus delivers them on the tick thread
        Step();
        Assert.Equal(3, _changes.Count);
        var added = Assert.Single(_changes, e => e.Name == "tick");
        Assert.Equal(CapabilityReason.Unknown, added.Previous.Reason);
        Assert.True(added.Current.IsAvailable);
        var changed = Assert.Single(_changes, e => e.Name == "net.kick");
        Assert.True(changed.Previous.IsAvailable);
        Assert.Equal(CapabilityReason.Policy, changed.Current.Reason);
        var removed = Assert.Single(_changes, e => e.Name == "items.fuel");
        Assert.Equal(CapabilityReason.SymbolMissing, removed.Previous.Reason);
        Assert.Equal(CapabilityReason.Unknown, removed.Current.Reason);
    }

    [Fact]
    public void A_report_that_changes_nothing_posts_nothing()
    {
        using var caps = Native();
        Assert.True(Capabilities.Is("net.kick"));
        caps.Core("net.kick", CapabilityState.Available);
        Step();
        Assert.Empty(_changes);
    }

    [Fact]
    public void A_walk_that_sees_the_generation_move_walks_again()
    {
        using var caps = Native();
        caps.DuringAt = () => caps.Core("tick", CapabilityState.Available, notify: false);
        Assert.True(Capabilities.Is("tick"));
        Assert.Equal(2, caps.Walks);
        Assert.Equal(4, Capabilities.All.Count);
    }

    [Fact]
    public void A_change_the_core_delivers_inside_a_walk_is_posted_once()
    {
        // The real core delivers a change it notices during at() or generation() (an owner that went, a tick hook that
        // faulted) on the calling thread, inside that call: the change callback runs within the walk it interrupts.
        using var caps = Native();
        Assert.True(Capabilities.Is("net.kick"));
        caps.DuringAt = () => caps.Core("world.lifecycle", CapabilityState.Unavailable, CapabilityReason.Faulted, "the hook faulted");
        caps.Core("tick", CapabilityState.Available);
        Assert.True(Capabilities.Is("tick"));
        Assert.False(Capabilities.Is("world.lifecycle"));
        Step();
        Assert.Single(_changes, e => e.Name == "world.lifecycle");
        Assert.Single(_changes, e => e.Name == "tick");
        Assert.Equal(2, _changes.Count);
    }

    [Fact]
    public void Callbacks_from_other_threads_at_once_leave_the_last_state()
    {
        using var caps = Native();
        Assert.True(Capabilities.Is("net.kick"));
        // Four threads change rows at once; each change calls back on its own thread, outside the fake's lock.
        var threads = Enumerable.Range(0, 4).Select(i => new Thread(() =>
        {
            for (var n = 0; n < 50; n++)
                caps.Core($"t{i}.row{n % 5}", n % 2 == 0 ? CapabilityState.Available : CapabilityState.Unavailable,
                    n % 2 == 0 ? CapabilityReason.None : CapabilityReason.Faulted);
        })).ToArray();
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();
        Assert.Equal(3 + 20, Capabilities.All.Count);
        for (var i = 0; i < 4; i++)
        {
            Assert.True(Capabilities.Is($"t{i}.row3"));   // last written by n = 48: available
            Assert.False(Capabilities.Is($"t{i}.row4"));  // last written by n = 49: unavailable
        }
    }

    // ------------------------------------------------------------------------------- identity rows ------------

    private sealed class NoPlayers : IPlayerRefSource
    {
        public PlayerRef FromEntity(EntityId player) => PlayerRef.None;
        public PlayerRef Current(ulong steamId, Guid characterId) => PlayerRef.None;
    }

    private sealed class NoEntities : IEntitySerialSource
    {
        public bool TryGetSerial(EntityId entity, out ulong serial)
        {
            serial = 0;
            return false;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_identity_rows_follow_their_sources_as_session_rows(bool native)
    {
        // every source the rows look at: a service an earlier test of this process started leaves its entity source for good
        var (players, entities) = (IdentitySources.Players, IdentitySources.Entities);
        var places = Enum.GetValues<EntitySourceOrder>().Select(p => (Place: p, Source: IdentitySources.EntitySource(p))).ToArray();
        using var caps = native ? Native() : null;
        try
        {
            IdentitySources.Players = null;
            IdentitySources.Entities = null;
            foreach (var (place, _) in places) IdentitySources.SetEntitySource(place, null);
            Assert.Equal(CapabilityReason.Unknown, Capabilities.Get("identity.players").Reason);  // nothing before Start
            Capabilities.Start();
            var row = Capabilities.Get("identity.players");
            Assert.Equal(CapabilityState.Pending, row.State);
            Assert.Equal(CapabilityReason.Session, row.Reason);
            Assert.True(row.SessionDependent);
            Assert.Equal(CapabilityState.Pending, Capabilities.Get("identity.entities").State);
            Assert.False(Capabilities.Is("identity.players"));

            IdentitySources.Players = new NoPlayers();
            Assert.False(Capabilities.Is("identity.players"));  // followed on the service tick, not in the getter
            Step();
            Assert.True(Capabilities.Is("identity.players"));
            Assert.True(Capabilities.Get("identity.players").SessionDependent);  // a manifest may still not require it
            Assert.False(Capabilities.Is("identity.entities"));

            IdentitySources.Entities = new NoEntities();
            Step();
            Assert.True(Capabilities.Is("identity.entities"));

            IdentitySources.Players = null;
            Step();
            Assert.Equal(CapabilityState.Pending, Capabilities.Get("identity.players").State);
            Assert.True(Capabilities.Is("identity.entities"));
        }
        finally
        {
            IdentitySources.Players = players;
            IdentitySources.Entities = entities;
            foreach (var (place, source) in places) IdentitySources.SetEntitySource(place, source);
        }
    }

    // ------------------------------------------------------------------------------- reports ------------------

    [Fact]
    public void Report_goes_to_the_native_table_with_Kilns_owner_and_is_read_back_at_once()
    {
        using var caps = Native();
        var mod = NewMod("reporter");
        As(mod, () => Capabilities.Report("items.moves", CapabilityState.Pending, CapabilityReason.Session, "no world is loaded yet"));
        var row = Capabilities.Get("items.moves");
        Assert.Equal(CapabilityState.Pending, row.State);
        Assert.True(row.SessionDependent);
        Assert.Equal(Capabilities.OwnerId, row.Source);  // Kiln's owner (777 in the fake backend), not the mod's
        Assert.Equal("items.moves is pending: no world is loaded yet (session, from capabilities).", Capabilities.Why("items.moves"));
        Capabilities.Report("items.moves", CapabilityState.Available);
        Assert.True(Capabilities.Is("items.moves"));
        Assert.True(Capabilities.Get("items.moves").SessionDependent);  // sticky
    }

    [Fact]
    public void Report_reads_back_its_own_row_before_the_change_callback_comes()
    {
        using var caps = Native();
        Assert.True(Capabilities.Is("net.kick"));
        caps.Defer = true;
        Capabilities.Report("items.result_peek", CapabilityState.Available);
        Assert.True(Capabilities.Is("items.result_peek"));
        caps.Core("tick", CapabilityState.Available);
        Assert.False(Capabilities.Is("tick"));  // no callback yet: the snapshot is the last one Kiln saw
        caps.Deliver();
        Assert.True(Capabilities.Is("tick"));
    }

    [Fact]
    public void A_report_cannot_turn_on_what_the_core_says_is_missing_but_can_turn_off()
    {
        using var caps = Native();
        Capabilities.Report("items.fuel", CapabilityState.Available);
        Assert.False(Capabilities.Is("items.fuel"));
        Assert.Equal("sigdb", Capabilities.Get("items.fuel").Source);
        Capabilities.Report("net.kick", CapabilityState.Unavailable, CapabilityReason.Faulted, "its hook could not be installed");
        Assert.Equal(CapabilityReason.Faulted, Capabilities.Get("net.kick").Reason);
    }

    [Fact]
    public void CapabilityReason_not_applicable_is_reported_read_and_explained()
    {
        using var caps = Native();
        const string text = "no reader of movement.slide.lateralAcceleration on this game build";
        Capabilities.Report("registry.movement.slide.lateralAcceleration", CapabilityState.Unavailable, CapabilityReason.NotApplicable, text);
        var row = Capabilities.Get("registry.movement.slide.lateralAcceleration");
        Assert.Equal(CapabilityReason.NotApplicable, row.Reason);
        Assert.Equal(CapabilityState.Unavailable, row.State);
        Assert.False(Capabilities.Is("registry.movement.slide.lateralAcceleration"));
        Assert.Contains($"unavailable: {text} (not-applicable", Capabilities.Why("registry.movement.slide.lateralAcceleration"));
        // an available row never carries it, and the older codes keep their values
        Assert.Contains("reason None", Assert.Throws<ArgumentException>(() =>
            Capabilities.Report("registry.x", CapabilityState.Available, CapabilityReason.NotApplicable)).Message);
        Assert.Throws<ArgumentException>(() =>
            Capabilities.Report("registry.x", CapabilityState.Pending, CapabilityReason.NotApplicable));
        Assert.Equal(1, (int)CapabilityReason.SymbolMissing);
        Assert.Equal(11, (int)CapabilityReason.Conflict);
    }

    [Fact]
    public void CapabilityReason_reserved_is_reported_read_and_explained_and_is_no_hold()
    {
        using var caps = Native();
        const string text = "managed terraform cancel is not built in this version";
        Capabilities.Report("events.build.terraform", CapabilityState.Unavailable, CapabilityReason.Reserved, text);
        var row = Capabilities.Get("events.build.terraform");
        Assert.Equal(CapabilityReason.Reserved, row.Reason);
        Assert.Equal(CapabilityState.Unavailable, row.State);
        Assert.False(row.IsAvailable);
        Assert.False(row.IsHeld);
        Assert.False(Capabilities.Is("events.build.terraform"));
        Assert.False(Capabilities.IsHeld("events.build.terraform"));
        Assert.Contains($"unavailable: {text} (reserved", Capabilities.Why("events.build.terraform"));
        // only an unavailable row carries it
        Assert.Contains("reason None", Assert.Throws<ArgumentException>(() =>
            Capabilities.Report("events.x", CapabilityState.Available, CapabilityReason.Reserved)).Message);
        Assert.Contains("Reserved requires an unavailable capability", Assert.Throws<ArgumentException>(() =>
            Capabilities.Report("events.x", CapabilityState.Pending, CapabilityReason.Reserved)).Message);
        Assert.Equal(CapabilityReason.Unknown, Capabilities.Get("events.x").Reason);
        // the core's own report (a gate hold, safe idle) is read as it is; a reserved row from the core reads reserved
        caps.Core("camera.resource_profile", CapabilityState.Unavailable, CapabilityReason.Reserved, "not in kiln.camera v1", "core");
        Assert.Equal(CapabilityReason.Reserved, Capabilities.Get("camera.resource_profile").Reason);
        Assert.False(Capabilities.IsHeld("camera.resource_profile"));
        caps.Core("camera.fov", CapabilityState.Unavailable, CapabilityReason.Policy, "game test pending: 03-c11", "core");
        Assert.True(Capabilities.IsHeld("camera.fov"));
        Assert.Equal(12, (int)CapabilityReason.NotApplicable);
        Assert.Equal(13, (int)CapabilityReason.Reserved);
    }

    [Fact]
    public void A_reason_code_newer_than_this_Kiln_reads_unavailable_with_its_number()
    {
        using var caps = Native();
        caps.Core("future.row", CapabilityState.Unavailable, (CapabilityReason)14, "a newer core's reason", "core");
        var row = Capabilities.Get("future.row");
        Assert.Equal(14, (int)row.Reason);
        Assert.False(Capabilities.Is("future.row"));
        Assert.False(row.IsHeld);
        Assert.Equal("Other reason (14)", row.Reason.DisplayName());
        Assert.Equal("other-14", Capabilities.CodeName(row.Reason));
        Assert.Contains("(other-14", Capabilities.Why("future.row"));
    }

    [Fact]
    public void CapabilityReason_display_names_are_never_empty()
    {
        for (var i = 0; i <= 15; i++)
            Assert.False(string.IsNullOrWhiteSpace(((CapabilityReason)i).DisplayName()));
        Assert.Equal("Not applicable", CapabilityReason.NotApplicable.DisplayName());
        Assert.Equal("Not in this version", CapabilityReason.Reserved.DisplayName());
        Assert.Equal("Symbol missing", CapabilityReason.SymbolMissing.DisplayName());
        Assert.Equal("Other reason (14)", ((CapabilityReason)14).DisplayName());
    }

    [Fact]
    public void A_conflict_can_be_reported_and_read_back_with_its_module()
    {
        using var caps = Native();
        const string text = "symbol tools/MaterialPreview: changed by find.dll";
        Capabilities.Report("tools.preview", CapabilityState.Unavailable, CapabilityReason.Conflict, text);
        Assert.Equal(CapabilityReason.Conflict, Capabilities.Get("tools.preview").Reason);
        Assert.Contains($"unavailable: {text} (conflict", Capabilities.Why("tools.preview"));
    }

    [Fact]
    public void Report_refusals_say_which_rule()
    {
        using var caps = Native();
        Assert.Contains("1 to 96", Assert.Throws<ArgumentException>(() => Capabilities.Report("bad name", CapabilityState.Available)).Message);
        Assert.Contains("1 to 96", Assert.Throws<ArgumentException>(() => Capabilities.Report(new string('a', 97), CapabilityState.Available)).Message);
        Assert.Contains("1 to 96", Assert.Throws<ArgumentException>(() => Capabilities.Report("", CapabilityState.Available)).Message);
        Assert.Contains("never reported", Assert.Throws<ArgumentException>(() =>
            Capabilities.Report("items.x", CapabilityState.Unavailable, CapabilityReason.Unknown)).Message);
        Assert.Contains("not a capability reason", Assert.Throws<ArgumentException>(() =>
            Capabilities.Report("items.x", CapabilityState.Unavailable, (CapabilityReason)14)).Message);
        Assert.Contains("reason None", Assert.Throws<ArgumentException>(() =>
            Capabilities.Report("items.x", CapabilityState.Available, CapabilityReason.Policy)).Message);
        Assert.Contains("needs a reason", Assert.Throws<ArgumentException>(() => Capabilities.Report("items.x", CapabilityState.Unavailable)).Message);
        Assert.Contains("not a capability state", Assert.Throws<ArgumentException>(() =>
            Capabilities.Report("items.x", (CapabilityState)7, CapabilityReason.Policy)).Message);
        // the core refuses pending for a name it reports itself
        var e = Assert.Throws<ArgumentException>(() => Capabilities.Report("items.fuel", CapabilityState.Pending, CapabilityReason.Session));
        Assert.Contains("items.fuel is a name the core reports itself", e.Message);
        Assert.Throws<ArgumentNullException>(() => Capabilities.Report(null!, CapabilityState.Available));
    }

    [Fact]
    public void A_long_text_is_cut_at_512_bytes_on_a_character_boundary()
    {
        Capabilities.Report("x.long", CapabilityState.Unavailable, CapabilityReason.Policy, new string('a', 511) + "é" + "tail");
        var text = Capabilities.Get("x.long").ReasonText;
        Assert.Equal(new string('a', 511), text);
    }

    // ------------------------------------------------------------------------------- no native table ----------

    [Fact]
    public void Without_a_table_rows_live_in_memory_with_the_same_rules()
    {
        Assert.False(Capabilities.Is("items.moves"));
        Capabilities.Report("items.moves", CapabilityState.Pending, CapabilityReason.Session, "no world is loaded yet");
        Assert.Equal("items.moves is pending: no world is loaded yet (session, from capabilities).", Capabilities.Why("items.moves"));
        Assert.True(Capabilities.Get("items.moves").SessionDependent);
        Capabilities.Report("items.moves", CapabilityState.Available);
        Assert.True(Capabilities.Is("items.moves"));
        Assert.True(Capabilities.Get("items.moves").SessionDependent);
        Assert.Contains("core reports itself", Assert.Throws<ArgumentException>(() =>
            Capabilities.Report("kiln.items", CapabilityState.Pending, CapabilityReason.Session)).Message);
        Step();
        // The row's own events, each by what it says. Without a table each report posts one event, for its own row, under
        // the registry's lock; the bus is the process's, and once (hz1, 12-21) a third event came in here: another row,
        // reported meanwhile by code that is not this test's. A second event of items.moves would still fail, by name.
        Assert.Equal(["items.moves: Unavailable/Unknown -> Pending/Session (capabilities)", "items.moves: Pending/Session -> Available/None (capabilities)"],
            _changes.Where(c => c.Name == "items.moves").Select(Shown));
        // and the refused report posted nothing (what the count of 2 also said)
        Assert.DoesNotContain(_changes, c => c.Name == "kiln.items");
    }

    private static string Shown(CapabilityChangedEvent c) =>
        $"{c.Name}: {c.Previous.State}/{c.Previous.Reason} -> {c.Current.State}/{c.Current.Reason} ({c.Current.Source})";

    [Fact]
    public void Without_a_table_a_name_with_no_row_asks_the_backend()
    {
        var backend = new FeatureBackend();
        Kiln.Backend.Current = backend;
        try
        {
            Assert.True(Capabilities.Is("tick"));
            Assert.True(Game.HasFeature("tick"));
            Assert.Equal(new Capability("tick", CapabilityState.Available, CapabilityReason.None, "", "backend"), Capabilities.Get("tick"));
            Assert.False(Capabilities.Is("items.fuel"));
            Assert.Equal(CapabilityReason.Unknown, Capabilities.Get("items.fuel").Reason);
            Assert.Empty(Capabilities.All);  // the fallback makes no rows
            Capabilities.Report("tick", CapabilityState.Unavailable, CapabilityReason.Policy, "off in kiln.json");
            Assert.False(Capabilities.Is("tick"));  // a row wins over the backend
        }
        finally
        {
            Kiln.Backend.Current = Backend;
        }
    }

    [Fact]
    public void Reset_drops_the_rows_and_the_native_state()
    {
        Capabilities.Report("x.mine", CapabilityState.Available);
        Assert.True(Capabilities.Is("x.mine"));
        using (var caps = Native())
        {
            Assert.False(Capabilities.Is("net.kick"));  // still the in-memory state: the table came after the first read
            Assert.True(Capabilities.Is("x.mine"));
            Capabilities.Reset();
            Assert.False(Capabilities.Is("x.mine"));
            Assert.True(Capabilities.Is("net.kick"));
            Assert.Equal(1, caps.Subscribers);
            Capabilities.Reset();
            Assert.True(Capabilities.Is("net.kick"));
            Assert.Equal(2, caps.Subscribers);
            caps.Core("tick", CapabilityState.Available);  // the first subscription's call is ignored, the second's walks
            Assert.True(Capabilities.Is("tick"));
        }
        Capabilities.Reset();
        Assert.False(Capabilities.Is("net.kick"));
    }

    [Fact]
    public void A_new_backend_starts_a_new_registry()
    {
        Capabilities.Report("x.mine", CapabilityState.Available);
        var other = new FakeBackend();
        Kiln.Backend.Current = other;
        try
        {
            Assert.False(Capabilities.Is("x.mine"));
        }
        finally
        {
            Kiln.Backend.Current = Backend;
        }
    }

    // ------------------------------------------------------------------------------- Services.Get<T> ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct Small { public ServiceHeader Header; public nint A; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Big { public ServiceHeader Header; public nint A, B, C, D; }

    private sealed unsafe class FakeTable : IDisposable
    {
        public readonly nint Pointer;
        private readonly FakeServiceRegistration _registration;

        public FakeTable(FakeBackend backend, string name, uint size, uint version)
        {
            Pointer = (nint)NativeMemory.AllocZeroed(64);
            *(ServiceHeader*)Pointer = new ServiceHeader { Size = size, Version = version };
            _registration = new FakeServiceRegistration(backend.Tables, name, Pointer);
        }

        public void Dispose()
        {
            _registration.Dispose();
            NativeMemory.Free((void*)Pointer);
        }
    }

    [Fact]
    public unsafe void A_table_smaller_than_the_callers_records_service_older_once()
    {
        using var caps = Native();
        caps.Core("kiln.ui", CapabilityState.Available, text: "v4", source: "core");
        using var table = new FakeTable(Backend, "kiln.ui", 16, 4);
        Assert.True(Capabilities.Is("kiln.ui"));
        var reports = caps.Calls;
        Assert.True(Services.Get<Big>("kiln.ui", 4) == null);
        var row = Capabilities.Get("kiln.ui");
        Assert.Equal(CapabilityReason.ServiceOlder, row.Reason);
        Assert.Equal($"kiln.ui v4 has a 16-byte table; this Kiln.Api needs {sizeof(Big)} bytes", row.ReasonText);
        var after = caps.Calls;
        for (var i = 0; i < 10; i++) Assert.True(Services.Get<Big>("kiln.ui", 4) == null);
        Assert.Equal(after, caps.Calls);  // recorded once, not on every call
        Assert.True(after > reports);
    }

    [Fact]
    public unsafe void A_null_with_an_available_row_is_a_version_below_the_minimum()
    {
        using var caps = Native();
        Assert.True(Services.Get<Small>("kiln.items", 4) == null);  // the fake backend has no kiln.items table
        Assert.Equal(new Capability("kiln.items", CapabilityState.Unavailable, CapabilityReason.ServiceOlder,
            "kiln.items is v3; this Kiln.Api needs v4", Capabilities.OwnerId), Capabilities.Get("kiln.items"));
    }

    [Fact]
    public unsafe void A_null_with_an_unavailable_row_adds_nothing()
    {
        using var caps = Native();
        caps.Core("kiln.net", CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "kiln-net.dll is not installed", "core");
        Assert.True(Capabilities.Is("net.kick"));
        var calls = caps.Calls;
        Assert.True(Services.Get<Small>("kiln.net", 1) == null);
        Assert.Equal(calls, caps.Calls);
        Assert.Equal("kiln-net.dll is not installed", Capabilities.Get("kiln.net").ReasonText);
    }

    [Fact]
    public unsafe void A_null_with_no_row_is_service_missing_with_a_registry_and_offline_without()
    {
        using (var caps = Native())
        {
            Assert.True(Services.Get<Small>("kiln.gone", 2) == null);
            Assert.Equal(CapabilityReason.ServiceMissing, Capabilities.Get("kiln.gone").Reason);
            Assert.Equal("kiln.gone is not here (Kiln.Api needs v2)", Capabilities.Get("kiln.gone").ReasonText);
        }
        Capabilities.Reset();
        Assert.True(Services.Get<Small>("kiln.gone", 2) == null);
        Assert.Equal(new Capability("kiln.gone", CapabilityState.Unavailable, CapabilityReason.Offline,
            "no Kiln core in this process", Capabilities.OwnerId), Capabilities.Get("kiln.gone"));
        Capabilities.Report("kiln.gone", CapabilityState.Unavailable, CapabilityReason.Policy, "mine");
        Assert.True(Services.Get<Small>("kiln.gone", 2) == null);
        Assert.Equal("mine", Capabilities.Get("kiln.gone").ReasonText);  // once per name and cause; a row that is off stands
    }

    [Fact]
    public unsafe void A_failed_big_probe_first_does_not_poison_the_row_once_the_base_table_works()
    {
        using var caps = Native();
        caps.Core("kiln.ui", CapabilityState.Available, text: "v4", source: "core");
        using var table = new FakeTable(Backend, "kiln.ui", (uint)sizeof(Small), 4);
        Assert.True(Services.Get<Big>("kiln.ui", 1) == null);
        Assert.False(Capabilities.Is("kiln.ui"));
        Assert.True(Services.Get<Small>("kiln.ui", 1) != null);
        Assert.True(Capabilities.Is("kiln.ui"));
        Assert.Equal("core", Capabilities.Get("kiln.ui").Source);  // the report was taken back
        Assert.True(Services.Get<Big>("kiln.ui", 1) == null);
        Assert.True(Capabilities.Is("kiln.ui"));                    // and never lowered again
    }

    [Fact]
    public unsafe void A_base_table_found_during_a_failed_probes_report_does_not_leave_the_row_poisoned()
    {
        using var caps = Native();
        caps.Core("kiln.ui", CapabilityState.Available, text: "v4", source: "core");
        using var table = new FakeTable(Backend, "kiln.ui", (uint)sizeof(Small), 4);
        Assert.True(Capabilities.Is("kiln.ui"));
        var found = false;
        // A native change subscriber may reenter a service wrapper before the failed probe's report returns.
        caps.AfterReport = () => found = Services.Get<Small>("kiln.ui", 1) != null;
        Assert.True(Services.Get<Big>("kiln.ui", 1) == null);
        Assert.True(found);
        Assert.True(Capabilities.Is("kiln.ui"));
        Assert.Equal("core", Capabilities.Get("kiln.ui").Source);
        Assert.True(Services.Get<Small>("kiln.ui", 1) != null);
        Assert.True(Services.Get<Big>("kiln.ui", 1) == null);
        Assert.True(Capabilities.Is("kiln.ui"));
    }

    [Fact]
    public unsafe void A_failed_big_probe_after_the_base_table_changes_nothing()
    {
        using var caps = Native();
        caps.Core("kiln.ui", CapabilityState.Available, text: "v4", source: "core");
        using var table = new FakeTable(Backend, "kiln.ui", (uint)sizeof(Small), 4);
        Assert.True(Services.Get<Small>("kiln.ui", 1) != null);
        var calls = caps.Calls;
        Assert.True(Services.Get<Big>("kiln.ui", 1) == null);
        Assert.True(Capabilities.Is("kiln.ui"));
        Assert.Equal(calls, caps.Calls);
    }

    [Fact]
    public unsafe void Offline_the_probe_order_problem_is_the_same()
    {
        using var table = new FakeTable(Backend, "kiln.ui", (uint)sizeof(Small), 4);
        Assert.True(Services.Get<Big>("kiln.ui", 1) == null);
        Assert.Equal(CapabilityReason.ServiceOlder, Capabilities.Get("kiln.ui").Reason);
        Assert.True(Services.Get<Small>("kiln.ui", 1) != null);
        Assert.Equal(new Capability("kiln.ui", CapabilityState.Available, CapabilityReason.None, "v4", Capabilities.OwnerId),
            Capabilities.Get("kiln.ui"));
        Assert.True(Services.Get<Big>("kiln.ui", 1) == null);
        Assert.True(Capabilities.Is("kiln.ui"));
    }

    [Fact]
    public unsafe void Taking_a_report_back_never_undoes_a_services_own_report()
    {
        using var table = new FakeTable(Backend, "kiln.ui", (uint)sizeof(Small), 4);
        Capabilities.Report("kiln.ui", CapabilityState.Unavailable, CapabilityReason.Policy, "off in its config");
        Assert.True(Services.Get<Small>("kiln.ui", 1) != null);
        Assert.Equal("off in its config", Capabilities.Get("kiln.ui").ReasonText);
    }

    [Fact]
    public void Reason_codes_have_the_headers_names()
    {
        string[] names = ["none", "symbol-missing", "service-missing", "service-older", "wrong-side", "needs-kiln-client",
            "policy", "faulted", "offline", "session", "unknown", "conflict", "not-applicable", "reserved"];
        for (var i = 0; i < names.Length; i++) Assert.Equal(names[i], Capabilities.CodeName((CapabilityReason)i));
        Assert.Equal(11, (int)CapabilityReason.Conflict);  // kiln_caps.h KILN_CAP_REASON_CONFLICT, appended after unknown (10, never stored)
        Assert.Equal(12, (int)CapabilityReason.NotApplicable);  // kiln_caps.h KILN_CAP_REASON_NOT_APPLICABLE, appended after conflict
        Assert.Equal(13, (int)CapabilityReason.Reserved);  // kiln_caps.h KILN_CAP_REASON_RESERVED, appended after not-applicable
        Assert.Equal("other-42", Capabilities.CodeName((CapabilityReason)42));
    }

    [Fact]
    public void The_attribute_keeps_its_name()
    {
        var attrs = typeof(Marked).GetMethod(nameof(Marked.Run))!.GetCustomAttributes(typeof(RequiresCapabilityAttribute), false)
            .Cast<RequiresCapabilityAttribute>().Select(a => a.Name).ToArray();
        Assert.Equal(["items.fuel", "kiln.items"], attrs.Order(StringComparer.Ordinal));
    }

    private static class Marked
    {
        [RequiresCapability("items.fuel")]
        [RequiresCapability("kiln.items")]
        public static void Run() { }
    }

    private sealed class FeatureBackend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => name == "tick";
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    // Since 0.2.0-dev.32.17 the core reports a client-only service wrong-side on a dedicated server (its own side data). A row
    // that needs that service follows: Cause and Static carry the needs row's reason, and Missing turns a state check's own
    // "is not here" into wrong-side. A service missing for any other reason stays service-missing.
    [Fact]
    public void A_row_that_needs_a_service_of_the_other_side_is_wrong_side_too()
    {
        using var caps = Native();
        const string side = "kiln.render comes from kiln-ui.dll, which serves the game client only: not here on a dedicated server";
        caps.Core("kiln.render", CapabilityState.Unavailable, CapabilityReason.WrongSide, side, "core");
        caps.Core("kiln.ui", CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "kiln-ui.dll is not loaded", "core");
        Assert.Equal((CapabilityReason.WrongSide, "needs kiln.render: " + side), ServiceCaps.MissingService("kiln.render", "kiln.render is not here"));
        Assert.Equal((CapabilityReason.ServiceMissing, "kiln.ui is not here"), ServiceCaps.MissingService("kiln.ui", "kiln.ui is not here"));
        Assert.Equal((CapabilityReason.ServiceMissing, "kiln.none is not here"), ServiceCaps.MissingService("kiln.none", "kiln.none is not here"));
        Assert.Equal((CapabilityReason.ServiceMissing, "v3 is here"), ServiceCaps.MissingService("kiln.items", "v3 is here"));  // available: not the other side
        ServiceCaps.Static("test.needs_render", false, CapabilityReason.ServiceMissing, "kiln.render is not here", "kiln.render");
        var row = Capabilities.Get("test.needs_render");
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.WrongSide, "needs kiln.render: " + side), (row.State, row.Reason, row.ReasonText));
        ServiceCaps.Static("test.needs_ui", false, CapabilityReason.ServiceMissing, "kiln.ui is not here", "kiln.ui");
        Assert.Equal(CapabilityReason.ServiceMissing, Capabilities.Get("test.needs_ui").Reason);
    }

    [Fact]
    public unsafe void A_service_published_late_takes_back_the_features_lowered_for_it_at_the_refresh()
    {
        using var caps = Native();
        caps.Core("kiln.late", CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "kiln-late.dll is not loaded yet", "core");
        caps.Core("late.feature", CapabilityState.Available);  // sigdb resolved it; no service serves it yet
        var found = 0;
        ServiceCaps.WhenFound("kiln.late", () => found++);
        ServiceCaps.LowerFeatures("kiln.late", "late.feature");
        Assert.False(Capabilities.Is("late.feature"));
        Step(25);
        Assert.False(Capabilities.Is("late.feature"));  // still missing: nothing changes
        Assert.Equal(0, found);
        var table = (ServiceHeader*)NativeMemory.AllocZeroed((nuint)sizeof(ServiceHeader));
        try
        {
            *table = new ServiceHeader { Size = (uint)sizeof(ServiceHeader), Version = 1 };
            using var late = new FakeServiceRegistration(Backend.Tables, "kiln.late", (nint)table);
            caps.Core("kiln.late", CapabilityState.Available, text: "v1", source: "core");
            Step(25);  // the refresh comes once in 25 steps
            Assert.True(Capabilities.Is("late.feature"), Capabilities.Why("late.feature"));
            Assert.Equal(1, found);
            Step(25);
            Assert.Equal(1, found);  // found once
        }
        finally
        {
            NativeMemory.Free(table);
        }
    }
}
