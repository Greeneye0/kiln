// SPDX-License-Identifier: MIT
// kiln.gameplay.grapple v1 (native/core/abi/services/kiln_grapple.h): the managed mirror, the one decider Kiln sets
// while a mod subscribes (GrappleTargets), and the game side GrappleTargets reads (IGrappleWorld; tests replace it).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The game side of <see cref="GrappleTargets"/>: the native link's state, the decider, the session role and
/// the local player. <see cref="NativeGrappleWorld"/> in a game; Kiln.TestKit and the tests set their own.</summary>
internal interface IGrappleWorld
{
    /// <summary>A <c>GrappleNative.State*</c> value.</summary>
    int State { get; }

    // A real dispatch is already inside the installed link. Avoid the locking status query on an ECS worker.
    bool DispatchEnabled => State is GrappleNative.StateReady or GrappleNative.StateInstalled;

    /// <summary>Why the state is what it is (never empty).</summary>
    string Reason { get; }

    /// <summary>Sets Kiln's decider (idempotent). False with <paramref name="why"/> when the link is refused.</summary>
    bool SetDecider(out string why);

    /// <summary>Removes Kiln's decider (idempotent).</summary>
    void ClearDecider();

    /// <summary>What runs here now. Any thread.</summary>
    ClientState Role { get; }

    /// <summary>This client's own player (none on a dedicated server or without one). Any thread.</summary>
    EntityId LocalPlayer { get; }

    /// <summary>What the peers declared (an immutable snapshot). Any thread.</summary>
    GrapplePeers Peers { get; }
}

internal static unsafe class GrappleNative
{
    public const string Name = "kiln.gameplay.grapple";
    public const uint Version = 1;
    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, BufferTooSmall = 5, Revoked = 6;  // KilnResult
    public const int Busy = 200;  // KILN_GAMEPLAY_GRAPPLE_ERR_BUSY

    /// <summary>KILN_GRAPPLE_STATE_*; <see cref="StateNoTable"/>: kiln.gameplay.grapple is not here.</summary>
    public const int StateNoTable = -1, StateUnbound = 0, StateReady = 1, StateInstalled = 2, StateFailed = 3;

    /// <summary>KILN_GRAPPLE_ORIGINAL / _ACCEPT / _REJECT.</summary>
    public const uint Original = 0, Accept = 1, Reject = 2, Abort = 3;

    /// <summary>KilnGrappleCandidate (20 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Candidate
    {
        public uint Size, Player, Target, Anchor;
        public byte Original, FlyingEnemy, Reserved0, Reserved1;
    }

    /// <summary>KilnGameplayGrappleStatus (304 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size, State, Deciders, Reserved;
        public ulong Asked, Accepted, Rejected, Faults;
        public fixed byte Reason[256];
    }

    /// <summary>KilnGameplayGrappleApi (32 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<Candidate*, void*, uint>, void*, ulong*, int> SetDecider;
        public delegate* unmanaged[Cdecl]<ulong, int> Clear;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    // The table found under a backend (a test swaps backends; a game has one): asked once per backend while it is there.
    private sealed record Found(IKilnBackend Backend, nint Address);
    private static volatile Found? _found;

    /// <summary>The table (header.size of at least 32), or null.</summary>
    public static Table* T
    {
        get
        {
            var backend = Backend.Current;
            if (_found is { } found && ReferenceEquals(found.Backend, backend)) return (Table*)found.Address;
            var t = Services.Get<Table>(Name, Version);
            if (t == null || t->Header.Version < Version || t->SetDecider == null || t->Clear == null || t->GetStatus == null)
                return null;
            _found = new Found(backend, (nint)t);
            return t;
        }
    }

    /// <summary>A copy of the native status, or null without the table.</summary>
    public static Status? Read()
    {
        var t = T;
        if (t == null) return null;
        var s = new Status { Size = (uint)sizeof(Status) };
        return t->GetStatus(&s) == Ok && s.Size >= (uint)sizeof(Status) ? s : null;
    }

    public static string ReasonOf(in Status s)
    {
        fixed (byte* p = s.Reason)
        {
            var n = 0;
            while (n < 256 && p[n] != 0) n++;
            return System.Text.Encoding.UTF8.GetString(p, n);
        }
    }

    /// <summary>The native link's question about one candidate (a game worker thread). Never throws.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static uint Dispatch(Candidate* c, void* user)
    {
        try
        {
            if (c == null || c->Size < (uint)sizeof(Candidate) || c->Anchor == 0 || c->FlyingEnemy > 1 || c->Original > 1) return Original;
            var answer = GrappleTargets.Decide(new EntityId(c->Player), new EntityId(c->Target), c->Original != 0, c->FlyingEnemy != 0, out var fault,
                nativeLink: (nint)user);
            if (fault) return Abort;
            return answer switch
            {
                GrappleDecision.Accept => Accept,
                GrappleDecision.Reject => Reject,
                _ => Original,
            };
        }
        catch (Exception)
        {
            return Abort;  // Decide catches a subscriber's exception itself; this is the last guard before native code
        }
    }
}

/// <summary>kiln.gameplay.grapple and kiln.client in a game.</summary>
internal sealed unsafe class NativeGrappleWorld : IGrappleWorld
{
    public static readonly NativeGrappleWorld Instance = new();

    private readonly object _gate = new();
    private ulong _handle, _owner;
    private nint _nextLink, _activeLink;
    private IKilnBackend? _backend;

    internal bool CurrentLink(nint link) => link != 0 && link == Volatile.Read(ref _activeLink);

    public bool DispatchEnabled => true;

    public int State => GrappleNative.Read() is { } s ? (int)s.State : GrappleNative.StateNoTable;

    public string Reason
    {
        get
        {
            if (GrappleNative.Read() is not { } s)
                return "kiln.gameplay.grapple is not loaded (kiln-gameplay is missing, or older than 0.2.0-dev.33.3)";
            var text = GrappleNative.ReasonOf(s);
            if (text.Length > 0) return text;
            return s.State switch
            {
                (uint)GrappleNative.StateUnbound => "sigdb gameplay.grapple_pull_check does not resolve on this game build",
                (uint)GrappleNative.StateFailed => "linking the Grounding Hook's pull-target check failed (see kiln.log)",
                _ => "the Grounding Hook's pull-target check resolves on this build",
            };
        }
    }

    public bool SetDecider(out string why)
    {
        why = "";
        lock (_gate)
        {
            var t = GrappleNative.T;
            if (t == null)
            {
                why = Reason;
                return false;
            }
            var backend = Backend.Current;
            if (!ReferenceEquals(_backend, backend))
            {
                _backend = backend;
                Volatile.Write(ref _activeLink, 0);
                _owner = _handle = 0;
            }
            if (_handle != 0) return true;
            if (_owner == 0) _owner = backend.OwnerCreate("kiln.gameplay.grapple");
            ulong handle = 0;
            // An admitted callback can arrive after a BUSY clear and a new installation.
            // Use a generation as the opaque cookie. It holds no pointer to reclaim on clear.
            var link = ++_nextLink;
            if (link == 0) link = ++_nextLink;
            var rc = t->SetDecider(_owner, &GrappleNative.Dispatch, (void*)link, &handle);
            if (rc != GrappleNative.Ok || handle == 0)
            {
                why = $"{Reason} (kiln.gameplay.grapple set_decider: {rc})";
                return false;
            }
            _handle = handle;
            Volatile.Write(ref _activeLink, link);
            return true;
        }
    }

    public void ClearDecider()
    {
        lock (_gate)
        {
            if (_handle == 0) return;
            Volatile.Write(ref _activeLink, 0);
            var t = ReferenceEquals(_backend, Backend.Current) ? GrappleNative.T : null;
            if (t != null) _ = t->Clear(_handle);  // BUSY: it is removed, a call inside it still returns
            _handle = 0;
        }
    }

    public ClientState Role => Client.Available ? Client.State : ClientState.Menu;

    public EntityId LocalPlayer => Client.Available && Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None;

    public GrapplePeers Peers
    {
        get
        {
            var role = Role;
            var peers = GrappleTargets.Published.ForWorld(role, Client.ServerWorldSession, Client.ClientWorldSession);
            return role == ClientState.Remote ? peers.ForServer(Network.Server) : peers;
        }
    }
}
