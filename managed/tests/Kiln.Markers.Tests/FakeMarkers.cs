// SPDX-License-Identifier: MIT
// A fake kiln.markers table for Kiln.Markers' own code: it records what the wrapper passes, answers from a small keyed
// store with the native service's result shapes (or a scripted answer), and delivers queued changes through the callback
// the wrapper subscribed with when the test runs a "client step" (Dispatch). It is not the store under test: the store's
// rules are tested natively (native/services/markers/tests/store_test.cpp).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace MarkersTests;

internal sealed record FakeSpec(ulong Owner, uint Size, uint Surfaces, string Key, double X, double Y, double Z, ulong Follow, float Height,
    float MaxDistance, uint Icon, uint Rgba, int Priority, uint MapLabel, string Text, uint TextStyle = 0, byte ShowIcon = 1);

internal static unsafe class FakeMarkers
{
    public static MarkersNative.Table* Table;
    public static MarkersNative.SpecEx LastAppearance;
    public static readonly List<string> Calls = new();
    public static readonly List<FakeSpec> Specs = new();
    public static readonly Dictionary<(ulong Owner, string Key), FakeSpec> Records = new();
    public static readonly Dictionary<ulong, string> Bound = new();
    public static readonly List<ulong> Released = new();
    public static int BindAnswer;           // KilnResult bind_owner gives
    public static (int Rc, uint Status, string Reason)? Next;  // the next mutation's scripted answer
    public static nint ChangeFn;
    public static nint ChangeUser;
    public static nint VisibilityFn;
    public static ulong SubscribedOwner;
    public static int Subscribes;
    // anchors: kiln.markers' world epochs, the captures asked for, a scripted next capture, work done during a capture
    public static ulong ServerEpoch, ClientEpoch;
    public static readonly List<(ulong Owner, uint Kind, ulong Epoch, uint Entity)> Captures = new();
    public static readonly HashSet<uint> Missing = new();
    public static (int Rc, uint Status, string Reason)? NextCapture;
    public static Action? DuringCapture;
    private static ulong _handles;
    // the next server send's answer: (status, committed, queued, refused, affected, reason); null: accepted, 1 affected
    public static (uint Status, uint Committed, uint Queued, uint Refused, uint Affected, string Reason)? SendAnswer;
    private static readonly List<MarkersNative.Change> Queue = new();
    private static ulong _sequence;
    // since 1.0, the reads: each local key's appearance tail (set_local_ex), each lease's (incarnation, entity), the
    // received records list_client adds after the local ones, and the sent layers' rows list_sent answers (a null spec:
    // a suppression). The layers' rules are tested natively (tests/link_test.cpp); here only what the wrapper makes of them.
    public static readonly Dictionary<(ulong Owner, string Key), (uint Appearance, float Bar, uint Shape)> Looks = new();
    public static readonly Dictionary<ulong, (ulong Incarnation, uint Entity)> Leases = new();
    public static readonly List<(string Ns, FakeSpec Spec, bool Follows)> Received = new();
    public static readonly List<(ulong Owner, uint Player, string Key, FakeSpec? Spec)> SentRows = new();
    public static readonly List<string> Reads = new();
    // runs at the start of each list_client, before its snapshot: a list that changes between two reads
    public static Action? BeforeListClient;

    /// <summary>A kiln.markers of 1.0: the appearance tail and the reads (header.size 184). <paramref name="announce"/>
    /// false fills the read slots but leaves header.size at 160, as a 0.2.x table whose memory happens to go on.</summary>
    public static void EnableReads(bool announce = true)
    {
        EnableAppearance();
        var rt = (MarkersNative.ReadTable*)Table;
        if (announce) rt->Prefix.Prefix.Header.Size = (uint)sizeof(MarkersNative.ReadTable);
        rt->GetLocal = &GetLocal;
        rt->ListClient = &ListClient;
        rt->ListSent = &ListSent;
    }

    public static void EnableAppearance()
    {
        var ex = (MarkersNative.AppearanceTable*)Table;
        ex->Prefix.Header.Size = (uint)sizeof(MarkersNative.AppearanceTable);
        ex->SetLocalEx = &SetLocalEx;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetLocalEx(ulong owner, MarkersNative.SpecEx* s, MarkersNative.Result* r)
    {
        LastAppearance = *s;
        delegate* unmanaged[Cdecl]<ulong, MarkersNative.Spec*, MarkersNative.Result*, int> set = &SetLocal;
        var rc = set(owner, &s->Base, r);
        if (rc == 0 && r->Committed != 0) Looks[(owner, Str(s->Base.Key))] = (s->Appearance, s->Bar, s->Shape);
        return rc;
    }

    public static void Install(uint size = 0)
    {
        Free();
        Table = (MarkersNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(MarkersNative.ReadTable));
        Table->Header.Size = size != 0 ? size : (uint)sizeof(MarkersNative.Table);
        Table->Header.Version = 1;
        Table->BindOwner = &BindOwner;
        Table->ReleaseOwner = &ReleaseOwner;
        Table->SetLocal = &SetLocal;
        Table->RemoveLocal = &RemoveLocal;
        Table->ClearLocal = &ClearLocal;
        Table->Subscribe = &Subscribe;
        Table->Unsubscribe = &Unsubscribe;
        Table->ReleaseAnchor = &ReleaseAnchor;
        Table->WorldEpoch = &WorldEpoch;
        Table->CaptureAnchor = &CaptureAnchor;
        ServerEpoch = ClientEpoch = 0;
        Captures.Clear();
        Missing.Clear();
        NextCapture = null;
        DuringCapture = null;
        _handles = 0x100;
        Table->Send = &Send;
        Table->Unsend = &Unsend;
        Table->ClearSent = &ClearSent;
        Table->SuppressSent = &SuppressSent;
        SendAnswer = null;
        Looks.Clear();
        Leases.Clear();
        Received.Clear();
        SentRows.Clear();
        Reads.Clear();
        BeforeListClient = null;
        Calls.Clear();
        Specs.Clear();
        Records.Clear();
        Bound.Clear();
        Released.Clear();
        Queue.Clear();
        BindAnswer = 0;
        Next = null;
        ChangeFn = ChangeUser = VisibilityFn = 0;
        SubscribedOwner = 0;
        Subscribes = 0;
        _sequence = 0;
    }

    public static void Free()
    {
        if (Table != null) NativeMemory.Free(Table);
        Table = null;
    }

    /// <summary>The client step: delivers the queued changes, in order, through the subscribed callback. A change made by
    /// a handler waits for the next step.</summary>
    public static void Dispatch()
    {
        var batch = Queue.ToArray();
        Queue.Clear();
        if (ChangeFn == 0) return;
        var fn = (delegate* unmanaged[Cdecl]<MarkersNative.Change*, void*, void>)ChangeFn;
        foreach (var c in batch)
        {
            var copy = c;
            fn(&copy, (void*)ChangeUser);
        }
    }

    private static string Str(NativeStr s) => s.Ptr == null ? "" : Encoding.UTF8.GetString(s.Ptr, checked((int)s.Len));

    private static void Say(MarkersNative.Result* r, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var n = Math.Min(bytes.Length, 255);
        for (var i = 0; i < n; i++) r->Reason[i] = bytes[i];
        r->Reason[n] = 0;
    }

    private static int Answer(MarkersNative.Result* r, uint status, uint committed, uint affected, string reason = "")
    {
        r->Status = status;
        r->Committed = committed;
        r->Affected = affected;
        Say(r, reason);
        return 0;
    }

    private static bool Scripted(MarkersNative.Result* r, out int rc)
    {
        rc = 0;
        if (Next is not { } n) return false;
        Next = null;
        r->Status = n.Status;
        Say(r, n.Reason);
        rc = n.Rc;
        return true;
    }

    /// <summary>The player removes a local marker with the game's own map Remove (issue 163): the native store's note.</summary>
    public static void PlayerDeletes(ulong owner, string key, uint player)
    {
        Records.Remove((owner, key));
        Enqueue(owner, 2, key, 1, MarkersNative.CausePlayerDeleted, player);
    }

    private static void Enqueue(ulong owner, uint kind, string key, uint affected, uint cause = 0, uint recipient = 0)
    {
        var c = new MarkersNative.Change
        {
            Size = (uint)sizeof(MarkersNative.Change), Kind = kind, Audience = 0, Recipient = recipient, WorldEpoch = 7,
            PublisherGeneration = owner, Sequence = ++_sequence, Affected = affected, Cause = cause,
        };
        var o = Encoding.UTF8.GetBytes(Bound.TryGetValue(owner, out var ns) ? ns : "?");
        for (var i = 0; i < Math.Min(o.Length, 64); i++) c.Owner[i] = o[i];
        var k = Encoding.UTF8.GetBytes(key);
        for (var i = 0; i < Math.Min(k.Length, 64); i++) c.Key[i] = k[i];
        Queue.Add(c);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int BindOwner(ulong owner, NativeStr ns)
    {
        Calls.Add($"bind {owner} {Str(ns)}");
        if (BindAnswer != 0) return BindAnswer;
        Bound[owner] = Str(ns);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReleaseOwner(ulong owner)
    {
        Calls.Add($"release {owner}");
        Released.Add(owner);
        var mine = Records.Keys.Where(k => k.Owner == owner).ToList();
        foreach (var k in mine) Records.Remove(k);
        if (mine.Count > 0) Enqueue(owner, 3, "", (uint)mine.Count, cause: 1);
        Bound.Remove(owner);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetLocal(ulong owner, MarkersNative.Spec* s, MarkersNative.Result* r)
    {
        if (r == null || r->Size < (uint)sizeof(MarkersNative.Result)) return 1;
        var spec = new FakeSpec(owner, s->Size, s->Surfaces, Str(s->Key), s->Position.X, s->Position.Y, s->Position.Z, s->Follow, s->Height,
            s->MaxDistance, s->IconType, s->Rgba, s->Priority, s->MapLabelMode, Str(s->Text), s->TextStyle, s->ShowIcon);
        Specs.Add(spec);
        Calls.Add($"set {owner} {spec.Key}");
        if (Scripted(r, out var rc)) return rc;
        if (!Bound.ContainsKey(owner)) return 1;
        var key = (owner, spec.Key);
        Looks.Remove(key);  // a plain set has no appearance tail (set_local_ex puts its own back)
        if (Records.TryGetValue(key, out var old) && old with { Owner = owner } == spec) return Answer(r, 0, 1, 0);
        var added = !Records.ContainsKey(key);
        Records[key] = spec;
        Enqueue(owner, added ? 0u : 1u, spec.Key, 1);
        return Answer(r, 0, 1, 1);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RemoveLocal(ulong owner, NativeStr k, MarkersNative.Result* r)
    {
        var key = Str(k);
        Calls.Add($"remove {owner} {key}");
        if (Scripted(r, out var rc)) return rc;
        if (!Records.Remove((owner, key))) return Answer(r, 1, 0, 0, $"NotFound: no local marker '{key}'");
        Enqueue(owner, 2, key, 1);
        return Answer(r, 0, 1, 1);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ClearLocal(ulong owner, MarkersNative.Result* r)
    {
        Calls.Add($"clear {owner}");
        if (Scripted(r, out var rc)) return rc;
        var mine = Records.Keys.Where(x => x.Owner == owner).ToList();
        foreach (var x in mine) Records.Remove(x);
        if (mine.Count > 0) Enqueue(owner, 3, "", (uint)mine.Count);
        return Answer(r, 0, 1, (uint)mine.Count);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe(ulong owner, delegate* unmanaged[Cdecl]<MarkersNative.Change*, void*, void> changed,
        delegate* unmanaged[Cdecl]<MarkersNative.Visibility*, void*, void> visibility, delegate* unmanaged[Cdecl]<MarkersNative.CatalogChange*, void*, void> catalog,
        void* user, ulong* h)
    {
        Subscribes++;
        SubscribedOwner = owner;
        ChangeFn = (nint)changed;
        ChangeUser = (nint)user;
        VisibilityFn = (nint)visibility;
        *h = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unsubscribe(ulong h) => 0;

    // ---- the server layers (what the wrapper passes; the layers' rules are tested natively, tests/link_test.cpp) ----

    private static int SentAnswer(MarkersNative.Result* r)
    {
        if (Scripted(r, out var rc)) return rc;
        var a = SendAnswer ?? (0u, 1u, 0u, 0u, 1u, "");
        SendAnswer = null;
        r->Queued = a.Queued;
        r->Refused = a.Refused;
        return Answer(r, a.Status, a.Committed, a.Affected, a.Reason);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Send(ulong owner, uint player, MarkersNative.Spec* s, MarkersNative.Result* r)
    {
        if (r == null || r->Size < (uint)sizeof(MarkersNative.Result)) return 1;
        var spec = new FakeSpec(owner, s->Size, s->Surfaces, Str(s->Key), s->Position.X, s->Position.Y, s->Position.Z, s->Follow, s->Height,
            s->MaxDistance, s->IconType, s->Rgba, s->Priority, s->MapLabelMode, Str(s->Text), s->TextStyle, s->ShowIcon);
        Specs.Add(spec);
        Calls.Add($"send {owner} {player} {spec.Key}");
        return SentAnswer(r);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unsend(ulong owner, uint player, NativeStr k, MarkersNative.Result* r)
    {
        Calls.Add($"unsend {owner} {player} {Str(k)}");
        return SentAnswer(r);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SuppressSent(ulong owner, uint player, NativeStr k, MarkersNative.Result* r)
    {
        Calls.Add($"suppress {owner} {player} {Str(k)}");
        return SentAnswer(r);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ClearSent(ulong owner, uint player, MarkersNative.Result* r)
    {
        Calls.Add($"clear_sent {owner} {player}");
        return SentAnswer(r);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int WorldEpoch(uint kind, ulong* epoch)
    {
        if (epoch == null || (kind != 0 && kind != 2)) return 1;
        *epoch = kind == 0 ? ServerEpoch : ClientEpoch;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReleaseAnchor(ulong owner, ulong anchor)
    {
        Calls.Add($"release_anchor {owner} {anchor}");
        return 0;
    }

    // capture_anchor as the service answers it: the epoch first, then the entity; a lease handle per accepted capture.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CaptureAnchor(ulong owner, uint kind, ulong epoch, uint entity, MarkersNative.AnchorResult* r)
    {
        Captures.Add((owner, kind, epoch, entity));
        DuringCapture?.Invoke();
        var size = r->Size;
        *r = default;
        r->Size = size;
        r->WorldKind = kind;
        r->Entity = entity;
        if (NextCapture is { } n)
        {
            NextCapture = null;
            r->Status = n.Status;
            var bytes = Encoding.UTF8.GetBytes(n.Reason);
            for (var i = 0; i < Math.Min(bytes.Length, 255); i++) r->Reason[i] = bytes[i];
            return n.Rc;
        }
        var current = kind == 2 ? ClientEpoch : ServerEpoch;
        r->WorldEpoch = current;
        if (current == 0 || current != epoch)
        {
            r->Status = 4;
            return 0;
        }
        if (Missing.Contains(entity))
        {
            r->Status = 1;
            var bytes = Encoding.UTF8.GetBytes($"NotFound: no entity {entity}");
            for (var i = 0; i < bytes.Length; i++) r->Reason[i] = bytes[i];
            return 0;
        }
        r->Anchor = ++_handles;
        r->Incarnation = entity * 10ul;
        Leases[r->Anchor] = (r->Incarnation, entity);
        r->Position = new MarkersNative.Vec3 { X = 1, Y = 2, Z = 3 };
        return 0;
    }

    // ---- since 1.0: the reads, as kiln.markers answers them ----

    private static void Put(byte* to, int cap, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var n = Math.Min(bytes.Length, cap - 1);
        for (var i = 0; i < n; i++) to[i] = bytes[i];
        to[n] = 0;
    }

    // One record (its size: the caller's) as the service fills it: a followed local record keeps its incarnation and that
    // incarnation's entity, its position the origin.
    private static void Fill(byte* to, uint size, uint source, uint recipient, ulong owner, string ns, FakeSpec s, bool suppressed, bool follows)
    {
        var r = default(MarkersNative.Record);
        r.Size = size;
        r.Source = source;
        r.Recipient = recipient;
        r.Owner = source == 3 ? 0 : owner;
        r.PublisherGeneration = owner;
        Put(r.Ns, 65, ns);
        Put(r.Key, 65, s.Key);
        if (suppressed)
            r.Flags = MarkersNative.RecordSuppressed;
        else
        {
            if (s.Follow != 0 && Leases.TryGetValue(s.Follow, out var lease))
            {
                r.Flags = MarkersNative.RecordFollows;
                r.Follow = lease.Incarnation;
                r.FollowEntity = lease.Entity;
            }
            else if (follows)
            {
                r.Flags = MarkersNative.RecordFollows;
            }
            var followed = (r.Flags & MarkersNative.RecordFollows) != 0 && source != 3;
            r.Surfaces = s.Surfaces;
            r.Position = followed ? default : new MarkersNative.Vec3 { X = s.X + 0.0, Y = s.Y + 0.0, Z = s.Z + 0.0 };
            r.Height = s.Height;
            r.MaxDistance = s.MaxDistance;
            r.IconType = s.Icon;
            r.Rgba = s.Rgba;
            r.Priority = s.Priority;
            r.MapLabelMode = s.MapLabel;
            r.TextStyle = s.TextStyle;
            r.ShowIcon = s.ShowIcon;
            if (source == 0 && Looks.TryGetValue((owner, s.Key), out var look))
            {
                r.Appearance = look.Appearance;
                r.Bar = (look.Appearance & 2) != 0 ? look.Bar : 0;
                r.Shape = (look.Appearance & 4) != 0 ? look.Shape : 0;
            }
            Put(r.Text, 129, s.Text);
        }
        Buffer.MemoryCopy(&r, to, sizeof(MarkersNative.Record), sizeof(MarkersNative.Record));  // the caller's tail stays
    }

    private static int Copy(List<(uint Source, uint Recipient, ulong Owner, string Ns, FakeSpec Spec, bool Suppressed, bool Follows)> rows,
        MarkersNative.Record* out_, uint capacity, uint* count)
    {
        if (count == null || (capacity != 0 && (out_ == null || out_->Size < (uint)sizeof(MarkersNative.Record)))) return 1;
        *count = (uint)rows.Count;
        if (capacity == 0) return 0;
        var stride = out_->Size;
        for (var i = 0; i < Math.Min(rows.Count, (int)capacity); i++)
        {
            var x = rows[i];
            Fill((byte*)out_ + (long)i * stride, stride, x.Source, x.Recipient, x.Owner, x.Ns, x.Spec, x.Suppressed, x.Follows);
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetLocal(ulong owner, NativeStr k, MarkersNative.Record* r)
    {
        var key = Str(k);
        Reads.Add($"get_local {owner} {key}");
        if (owner == 0 || r == null || r->Size < (uint)sizeof(MarkersNative.Record) || key.Length == 0) return 1;
        if (!Records.TryGetValue((owner, key), out var spec)) return 2;
        Fill((byte*)r, r->Size, 0, 0, owner, Bound.TryGetValue(owner, out var ns) ? ns : "?", spec, false, false);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ListClient(MarkersNative.Record* out_, uint capacity, uint* count)
    {
        Reads.Add($"list_client {capacity}");
        BeforeListClient?.Invoke();
        var rows = Records
            .Select(e => (Source: 0u, Recipient: 0u, Owner: e.Key.Owner, Ns: Bound.TryGetValue(e.Key.Owner, out var ns) ? ns : "?", Spec: e.Value,
                Suppressed: false, Follows: false))
            .OrderBy(x => x.Ns, StringComparer.Ordinal).ThenBy(x => x.Spec.Key, StringComparer.Ordinal).ToList();
        rows.AddRange(Received.Select(x => (Source: 3u, Recipient: 0u, Owner: 0ul, x.Ns, x.Spec, Suppressed: false, x.Follows)));
        return Copy(rows, out_, capacity, count);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ListSent(ulong owner, uint player, MarkersNative.Record* out_, uint capacity, uint* count)
    {
        Reads.Add($"list_sent {owner} {player} {capacity}");
        if (owner == 0) return 1;
        var ns = Bound.TryGetValue(owner, out var n) ? n : "?";
        var rows = SentRows.Where(x => x.Owner == owner && x.Player == player).OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => (Source: player == 0 ? 1u : 2u, Recipient: player, Owner: owner, Ns: ns,
                Spec: x.Spec ?? new FakeSpec(owner, 0, 0, x.Key, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, ""), Suppressed: x.Spec is null, Follows: false))
            .ToList();
        return Copy(rows, out_, capacity, count);
    }
}

internal sealed class FakeBackend : IKilnBackend
{
    public readonly List<string> Lines = new();
    public string Version => "test";
    /// <summary>The tick thread's managed id; 0 (the default): every thread is the tick thread.</summary>
    public int TickThreadId;
    public bool IsTickThread => TickThreadId == 0 || Environment.CurrentManagedThreadId == TickThreadId;
    public bool HasFeature(string name) => false;
    public Action? DuringLog;
    public void Log(ulong owner, LogLevel level, string text)
    {
        Lines.Add($"{level}: {text}");
        DuringLog?.Invoke();
    }
    public Action<string>? DuringService;
    public unsafe nint Service(string name, uint minVersion)
    {
        DuringService?.Invoke(name);
        return
        name == MarkersNative.Service && FakeMarkers.Table != null && FakeMarkers.Table->Header.Version >= minVersion ? (nint)FakeMarkers.Table
        : name == MarkersNative.BridgeService && FakeBridge.Table != null ? (nint)FakeBridge.Table
        : name == PinsNative.Service && FakePins.Table != null ? (nint)FakePins.Table : 0;
    }
    public ulong OwnerCreate(string id) => 4242;
}

/// <summary>Each test: a fresh fake backend and table, registry and Kiln.Markers caches; a mod context to call as.</summary>
public abstract class MarkersFixture : IDisposable
{
    private readonly IKilnBackend _previous;
    internal readonly FakeBackend Backend;
    private readonly string _dir;
    private readonly List<ModContext> _mods = new();

    protected MarkersFixture(bool table = true)
    {
        _previous = Kiln.Backend.Current;
        Backend = new FakeBackend();
        Kiln.Backend.Current = Backend;
        ServiceTick.AutoStartEnabled = false;
        Capabilities.Reset();
        if (table) FakeMarkers.Install();
        else FakeMarkers.Free();
        MarkersNative.Forget();
        Markers.ForgetSubscription();
        MarkerAnchors.ForgetAll();
        FakePins.Free();  // a pins test installs its own
        PinsNative.Forget();
        PinEvents.Forget();
        PinRequests.ForgetAll();
        _dir = Path.Combine(Path.GetTempPath(), "kiln-markers-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    internal ModContext Mod(string id, ulong owner)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", _dir), owner, _dir);
        _mods.Add(mod);
        return mod;
    }

    internal static T As<T>(ModContext? mod, Func<T> f)
    {
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try
        {
            return f();
        }
        finally
        {
            HostAccess.Current = previous;
        }
    }

    internal static void As(ModContext? mod, Action f) => As(mod, () =>
    {
        f();
        return 0;
    });

    public void Dispose()
    {
        foreach (var m in _mods) m.Retire();
        MarkerAnchors.ForgetAll();
        FakeMarkers.Free();
        MarkersNative.Forget();
        Markers.ForgetSubscription();
        FakePins.Free();
        PinsNative.Forget();
        PinEvents.Forget();
        PinRequests.ForgetAll();
        Capabilities.Reset();
        Kiln.Backend.Current = _previous;
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
    }
}
