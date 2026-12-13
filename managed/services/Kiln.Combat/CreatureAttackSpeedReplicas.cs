// SPDX-License-Identifier: MIT
// A runtime sequence key can recur on a different body. Only kiln.repl.net's create tick is shared by
// the authority and that particular viewer. A host uses its in-process authority records instead.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe partial class CreatureAttackSpeedRelay
{
    // Private prefix of KilnReplNetApi v1 (kiln_repl.h). No dependency on a mod's replication setup.
    [StructLayout(LayoutKind.Sequential)]
    internal struct TrackApi
    {
        internal ServiceHeader Header;
        internal delegate* unmanaged[Cdecl]<uint> Capabilities;
        internal delegate* unmanaged[Cdecl]<ulong, int> Remove;
        internal delegate* unmanaged[Cdecl]<ulong, uint, delegate* unmanaged[Cdecl]<TrackEvent*, uint, void*, void>, void*, ulong*, int> Track;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TrackEvent
    {
        internal uint Peer, Entity, Tick;
        internal byte Kind, PeerFlags, Machine, Pad;
    }

    private const uint Send = 1, ReceiveTrack = 2;
    private const byte Created = 1, Destroyed = 2, Left = 3, PeerGone = 4, Gap = 5;
    private static ulong _trackOwner, _sendTrack, _receiveTrack;
    private static readonly Dictionary<uint, Dictionary<uint, (uint Tick, uint Incarnation)>> Generations = new();
    private static bool _replicaChanged;
    private static long _trackSession = -1;
    private static readonly HashSet<uint> SentEntities = new();
    // Includes swings awaiting their first CREATE, not just those already published.
    private static readonly HashSet<uint> ViewedEntities = new();

    internal static bool TrackingViewer => Volatile.Read(ref _receiveTrack) != 0;

    // Service-owned like the speed channel. Install on the direction's first world tick with a network peer.
    // A missing or refused track leaves remote presentation at game timing. Authority remains independent.
    private static void TrackReplicas()
    {
        if (ActionSpeedRelay.Channel is null || CreatureSpeedNative.M == null) return;
        var send = ServerWorldLinks.Here;
        if (send ? _sendTrack != 0 || Network.Peers.Count == 0 : TrackingViewer || Network.Server is null) return;
        BeginTrack(send);
    }

    internal static void BeginTrack(bool send)
    {
        var api = Services.Get<TrackApi>("kiln.repl.net", 1);
        if (api == null || api->Header.Size < sizeof(TrackApi) || api->Capabilities == null || api->Track == null) return;
        var direction = send ? Send : ReceiveTrack;
        if ((api->Capabilities() & direction) == 0) return;
        lock (Lock)
        {
            if (send ? _sendTrack != 0 : TrackingViewer) return;
            if (_trackOwner == 0) _trackOwner = Backend.Current.OwnerCreate("kiln.combat.speed");
            if (_trackOwner == 0) return;
            ulong handle = 0;
            if (api->Track(_trackOwner, direction, &OnTrack, (void*)direction, &handle) != CreatureSpeedNative.Ok) return;
            if (send) _sendTrack = handle;
            else Volatile.Write(ref _receiveTrack, handle);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnTrack(TrackEvent* events, uint count, void* user)
    {
        try
        {
            TrackBatch((nuint)user == Send, new ReadOnlySpan<TrackEvent>(events, checked((int)count)));
        }
        catch (Exception e)
        {
            SpeedLog.Warn($"tracking creature replicas failed: {e.Message}");
        }
    }

    // Pre delivers a batch before programs. A gap has lost the proof for all bodies of that peer.
    internal static void TrackBatch(bool send, ReadOnlySpan<TrackEvent> events)
    {
        lock (Lock)
        {
            if (send && _trackSession != CreatureAttackSpeedState.Session())
            {
                // A hosted process can also receive client-world callbacks. Their server has peer zero.
                foreach (var peer in Generations.Keys.Where(p => p != 0).ToArray()) Generations.Remove(peer);
                _trackSession = CreatureAttackSpeedState.Session();
            }
            foreach (var e in events)
            {
                if (send && e.Peer == 0) continue;
                var peer = send ? e.Peer : 0u;
                if (e.Kind is PeerGone or Gap)
                {
                    // A server-side tracking gap can leave a client holding a rate
                    // even if its own decoder did not lose the CREATE.
                    if (send && e.Kind == Gap && (SentEntities.Count != 0 || Ended.Count != 0)) _replicaChanged = true;
                    if (Generations.Remove(peer) && !send && ViewedEntities.Count > 0) _dirty = true;
                    if (!send && e.Kind == PeerGone && !_ownView && _haveSession)
                    {
                        // The client world stopped. Its disconnect callback can lag a new
                        // world's CREATE, whose tick and sequence key can both repeat.
                        Kept.Clear();
                        _gap = _dirty = true;
                    }
                    continue;
                }
                if (e.Entity <= 1023) continue;
                if (e.Kind == Created && e.Tick != 0)
                {
                    if (!Generations.TryGetValue(peer, out var bodies)) Generations[peer] = bodies = new();
                    // A new authority body can attack before the peer receives its replacement
                    // CREATE. A peer generation belongs only to the body seen at that CREATE.
                    uint incarnation = 0;
                    if (send && CreatureAttackSpeedState.Incarnation(e.Entity, out incarnation) != CreatureSpeedNative.Ok)
                    {
                        if (bodies.Remove(e.Entity) && (SentEntities.Contains(e.Entity) || Ended.ContainsKey(e.Entity)))
                            _replicaChanged = true;
                        continue;
                    }
                    if (bodies.TryGetValue(e.Entity, out var existing) && existing == (e.Tick, incarnation)) continue;
                    bodies[e.Entity] = (e.Tick, incarnation);
                    if (!send && ViewedEntities.Contains(e.Entity)) _dirty = true;
                    // A create can trail the Kiln handshake or arrive during a swing.
                    if (send && SentEntities.Contains(e.Entity)) _replicaChanged = true;
                }
                else if ((e.Kind is Destroyed or Left or Created) && Generations.TryGetValue(peer, out var known) &&
                         known.Remove(e.Entity))
                {
                    if (send && (SentEntities.Contains(e.Entity) || Ended.ContainsKey(e.Entity))) _replicaChanged = true;
                    if (!send && ViewedEntities.Contains(e.Entity)) _dirty = true;
                }
            }
        }
        if (!send) PushIfDirty();
    }

    private static uint Generation(uint peer, uint entity)
    {
        if (!Generations.TryGetValue(peer, out var bodies) || !bodies.TryGetValue(entity, out var create)) return 0;
        if (peer == 0) return create.Tick;
        return _trackSession == CreatureAttackSpeedState.Session() &&
            CreatureAttackSpeedState.Incarnation(entity, out var current) == CreatureSpeedNative.Ok &&
            current == create.Incarnation ? create.Tick : 0;
    }

    internal static CreatureMsg ForPeer(CreatureMsg message, uint peer)
    {
        lock (Lock)
            return message with
            {
                Rows = message.Rows.Select(r => r with { CreateTick = Generation(peer, r.Entity) })
                    .Where(r => r.CreateTick != 0).ToArray(),
            };
    }
}
