// SPDX-License-Identifier: MIT
// Server-authoritative state, unequip auto-clear, client local preview, and kiln:visuals_glow v1 replication for
// held-weapon mesh glows (kiln#325, since 0.2.0-dev.33.10).
using System.Reflection;

namespace Kiln;

internal interface IGlowHost
{
    bool IsClient { get; }
    bool IsHosting { get; }
    bool InGame { get; }
    bool ServerAvailable { get; }
    uint ClientWorldSession { get; }
    uint ServerWorldSession { get; }
    EntityId LocalPlayer { get; }
    bool WorldAvailable { get; }
    bool WorldExists(EntityId entity);
    /// <summary>The entity's incarnation in the server's world (kiln.world); 0 when it isn't there or this game can't say.</summary>
    uint Generation(EntityId entity) => 0;

    bool NativeRenderGlowAvailable { get; }
    string NativeRenderGlowDetail { get; }

    /// <summary>Reads the entity's currently held item on the server tick thread. Returns false when items.instances
    /// is unavailable or the entity is not a player with readable held-item state.</summary>
    bool TryGetHeldItem(EntityId entity, out ItemInstanceRef held);

    int NativeGlowSet(ulong owner, in VisualsGlowNative.GlowEntry entry);
    int NativeGlowClear(ulong owner, uint entityId);
    int NativeGlowClearOwner(ulong owner);
    ulong CreateGlowOwner();

    int MaxWireMessageBytes { get; }
    bool HasReadyGlowPeers { get; }
    void SendGlowToPeer(object peer, ushort messageId, byte[] body);
    void BroadcastGlowToReadyNonHostPeers(ushort messageId, byte[] body);

    void Log(LogLevel level, string message);
}

internal sealed unsafe class LiveGlowHost : IGlowHost
{
    public static readonly LiveGlowHost Instance = new();

    public bool IsClient => Client.Available && Client.IsClient;
    public bool IsHosting => Client.Available && Client.IsHosting;
    public bool InGame => Client.Available && Client.InGame;
    public bool ServerAvailable => VisualsNative.T != null || Network.Available;
    public uint ClientWorldSession => Client.Available ? Client.ClientWorldSession : 0u;
    public uint ServerWorldSession => Client.Available ? Client.ServerWorldSession : 0u;
    public EntityId LocalPlayer => VisualsRuntime.LocalPlayerOverride ?? (Client.Available && Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None);
    public bool WorldAvailable => World.Available;
    public bool WorldExists(EntityId entity) => World.Available && World.Exists(entity);
    public uint Generation(EntityId entity) =>
        LiveModelColorsHost.Instance.Look(entity, out var generation) == ModelColorsLook.Alive ? generation : 0;

    public bool NativeRenderGlowAvailable =>
        VisualsGlowNative.TryStatus(out var st) && st.Available != 0;

    public string NativeRenderGlowDetail =>
        VisualsGlowNative.TryStatus(out var st)
            ? VisualsGlowNative.DetailText(in st)
            : (VisualsGlowNative.Tail == null ? "kiln.render is missing or older than 0.2.0-dev.33.10" : "kiln.render glow status failed");

    public bool TryGetHeldItem(EntityId entity, out ItemInstanceRef held)
    {
        held = ItemInstanceRef.None;
        if (!Capabilities.Is("items.instances")) return false;
        try
        {
            held = Items.Held(entity);
            return true;
        }
        catch (Exception e) when (e is KilnUnavailableException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    public int NativeGlowSet(ulong owner, in VisualsGlowNative.GlowEntry entry)
    {
        var tail = VisualsGlowNative.Tail;
        if (tail == null) return VisualsNative.ErrUnavailable;
        fixed (VisualsGlowNative.GlowEntry* p = &entry)
            return tail->Set(owner, p);
    }

    public int NativeGlowClear(ulong owner, uint entityId)
    {
        var tail = VisualsGlowNative.Tail;
        return tail == null ? VisualsNative.ErrUnavailable : tail->Clear(owner, entityId);
    }

    public int NativeGlowClearOwner(ulong owner)
    {
        var tail = VisualsGlowNative.Tail;
        return tail == null ? VisualsNative.ErrUnavailable : tail->ClearOwner(owner);
    }

    public ulong CreateGlowOwner() => Backend.Current.OwnerCreate("kiln.visuals.glow");

    public int MaxWireMessageBytes => VisualsRuntime.GlowChannel?.MaxMessageBytes ?? VisualsWire.MaxMessageBytes;

    public bool HasReadyGlowPeers
    {
        get
        {
            var ch = VisualsRuntime.GlowChannel;
            if (ch is null || !Network.Available) return false;
            var hosting = IsHosting;
            var local = LocalPlayer;
            foreach (var peer in Network.Peers)
            {
                if (peer.IsServer || peer.State != NetPeerState.Ready) continue;
                if (VisualsRuntime.IsLocalHostPeer(peer, hosting, local)) continue;
                if (peer.HasChannel(VisualsGlowWire.ChannelName)) return true;
            }
            return false;
        }
    }

    public void SendGlowToPeer(object peer, ushort messageId, byte[] body)
    {
        if (peer is NetPeer netPeer && VisualsRuntime.GlowChannel is { } ch)
            ch.SendRaw(netPeer, messageId, body);
    }

    public void BroadcastGlowToReadyNonHostPeers(ushort messageId, byte[] body)
    {
        var ch = VisualsRuntime.GlowChannel;
        if (ch is null || !Network.Available) return;
        var hosting = IsHosting;
        var local = LocalPlayer;
        foreach (var peer in Network.Peers)
        {
            if (peer.IsServer || peer.State != NetPeerState.Ready) continue;
            if (VisualsRuntime.IsLocalHostPeer(peer, hosting, local)) continue;
            if (peer.HasChannel(VisualsGlowWire.ChannelName))
                ch.SendRaw(peer, messageId, body);
        }
    }

    public void Log(LogLevel level, string message) => Backend.Current.Log(0, level, "visuals: " + message);
}

internal static unsafe partial class VisualsRuntime
{
    private sealed class ServerGlowEntry
    {
        public WeaponGlow Glow;
        public bool HasBoundItem;
        public ItemInstanceRef BoundItem;
    }

    private sealed class ServerGlowWinner
    {
        public WeaponGlow Glow;
        public ulong Owner;
        public bool SeenAlive;
        public uint Generation;  // the entity's incarnation when first seen alive; 0: not known
    }

    private readonly record struct GlowChangedHandler(Action<EntityId, WeaponGlow?> Fn, ModContext? Mod);

    private static IGlowHost _glowHost = LiveGlowHost.Instance;
    internal static NetChannel? GlowChannel;
    private static ulong _glowClientOwner;
    private static int _glowBadPackets;

    // Server authoritative glow layer
    private static readonly Dictionary<uint, Dictionary<ulong, ServerGlowEntry>> GlowOwners = new();
    private static readonly Dictionary<ulong, HashSet<uint>> OwnerGlowEntities = new();
    private static readonly Dictionary<uint, ServerGlowWinner> ServerGlowWinners = new();
    private static uint _glowLastServerSession;
    private static ulong _glowDespawnPollCounter;
    private static GlowChangedHandler[] _heldGlowChanged = [];

    // Client synced server glow layer (remote clients)
    private static readonly Dictionary<uint, WeaponGlow> SyncedClientGlows = new();
    private static uint _glowSyncClientSession;

    // Client local preview glow layer (local player only)
    private static readonly Dictionary<ulong, WeaponGlow> GlowPreviewOwners = new();
    private static uint _glowPreviewEntityId;
    private static uint _glowPreviewClientSession;

    // Currently pushed effective presentation state in native kiln.render (client only)
    private static readonly Dictionary<uint, WeaponGlow> AppliedNativeGlows = new();
    private static bool _glowNativeSyncPending;

    internal static bool IsHeldGlowAvailable()
    {
        // Dedicated servers have no local GPU/renderer; they store, track unequip, and replicate glows to Kiln clients
        // whenever Kiln's server runtime (kiln.visuals or kiln.net) is loaded.
        if (!_glowHost.IsClient) return _glowHost.ServerAvailable;
        return _glowHost.NativeRenderGlowAvailable;
    }

    internal static void ResetGlows(IGlowHost? host = null)
    {
        lock (StateLock)
        {
            try { GlowChannel?.Dispose(); } catch { /* closing on reset */ }
            GlowChannel = null;
            GlowOwners.Clear();
            OwnerGlowEntities.Clear();
            ServerGlowWinners.Clear();
            SyncedClientGlows.Clear();
            GlowPreviewOwners.Clear();
            AppliedNativeGlows.Clear();
            _glowNativeSyncPending = false;
            _heldGlowChanged = [];
            _glowClientOwner = 0;
            _glowBadPackets = 0;
            _glowLastServerSession = 0;
            _glowDespawnPollCounter = 0;
            _glowSyncClientSession = 0;
            _glowPreviewEntityId = 0;
            _glowPreviewClientSession = 0;
            _glowHost = host ?? LiveGlowHost.Instance;
        }
        VisualsGlowNative.Reset();
    }

    private static void OpenGlowChannel()
    {
        if (GlowChannel is not null) return;
        var ch = Network.Channel(VisualsGlowWire.ChannelName, VisualsGlowWire.ChannelVersion, required: false,
            maxMessageBytes: VisualsWire.MaxMessageBytes);
        ch.OnRaw(OnRawGlowMessage);
        ch.Ready += OnGlowChannelReady;
        GlowChannel = ch;
    }

    // ---- HeldGlowChanged event ----

    internal static void AddHeldGlowChanged(Action<EntityId, WeaponGlow?>? handler, Assembly callerAssembly)
    {
        if (handler is null) return;
        EnsureStarted();
        var mod = ModContext.CurrentMod ?? ModContext.OwnerOf(handler) ?? ModAttribution.Calling("Visuals.HeldGlowChanged", callerAssembly);
        if (mod is { Alive: false })
            throw new InvalidOperationException("the mod is unloading");
        if (Unloaded("Visuals.HeldGlowChanged", mod) || !WatchMod(mod)) return;
        lock (StateLock)
        {
            if (mod is { Gone: true }) return;
            _heldGlowChanged = [.. _heldGlowChanged, new GlowChangedHandler(handler, mod)];
        }
    }

    internal static void RemoveHeldGlowChanged(Action<EntityId, WeaponGlow?>? handler)
    {
        if (handler is null) return;
        lock (StateLock)
        {
            for (var i = _heldGlowChanged.Length - 1; i >= 0; i--)
            {
                if (_heldGlowChanged[i].Fn != handler) continue;
                var next = new GlowChangedHandler[_heldGlowChanged.Length - 1];
                if (i > 0) Array.Copy(_heldGlowChanged, 0, next, 0, i);
                if (i < next.Length) Array.Copy(_heldGlowChanged, i + 1, next, i, next.Length - i);
                _heldGlowChanged = next;
                return;
            }
        }
    }

    private static void RaiseHeldGlowChanged(List<(EntityId Entity, WeaponGlow? Glow)>? events)
    {
        if (events is null || events.Count == 0) return;
        GlowChangedHandler[] snapshot;
        lock (StateLock) snapshot = _heldGlowChanged;
        if (snapshot.Length == 0) return;

        var outer = ModAttribution.Capture();
        try
        {
            for (var i = 0; i < events.Count; i++)
            {
                var (entity, glow) = events[i];
                for (var h = 0; h < snapshot.Length; h++)
                {
                    var sub = snapshot[h];
                    if (sub.Mod is { Alive: false }) continue;
                    using var admission = ModAttribution.Admit(sub.Mod);
                    if (admission.Refused) continue;
                    outer.SwitchTo(sub.Mod);
                    try
                    {
                        sub.Fn(entity, glow);
                    }
                    catch (Exception e)
                    {
                        try
                        {
                            if (sub.Mod is not null)
                                sub.Mod.Log.Error(e, $"Visuals.HeldGlowChanged handler {sub.Fn.Method.DeclaringType?.Name}.{sub.Fn.Method.Name} threw");
                            else
                                _glowHost.Log(LogLevel.Error, $"Visuals.HeldGlowChanged handler threw: {e.Message}");
                        }
                        catch
                        {
                            // logging must never break other handlers
                        }
                    }
                }
            }
        }
        finally
        {
            outer.Restore();
        }
    }

    // ---- Server Authoritative Held Glow API ----

    internal static void SetHeldGlow(EntityId entity, WeaponGlow glow)
    {
        const string api = "Visuals.SetHeldGlow";
        RequireServerTick(api);
        if (entity.IsNone)
            throw new ArgumentException($"{api}: entity must not be EntityId.None", nameof(entity));
        WeaponGlow.Validate(in glow, api);
        EnsureStarted();
        VisualsCaps.Require(VisualsCaps.HeldGlow);
        var owner = RequireOwner(api, null, out var mod);
        if (mod is { Alive: false })
            throw new InvalidOperationException("the mod is unloading");

        uint previous;
        lock (StateLock) previous = ServerGlowWinners.GetValueOrDefault(entity.Value)?.Generation ?? 0;
        if (previous != 0 && _glowHost.WorldAvailable)
        {
            var current = _glowHost.Generation(entity);
            if (current != 0 && current != previous) PurgeGlowEntity(entity);
        }
        var hasBound = false;
        var boundItem = ItemInstanceRef.None;
        if (glow.ClearOnUnequip && _glowHost.TryGetHeldItem(entity, out var held) && !held.IsNone)
        {
            hasBound = true;
            boundItem = held;
        }

        if (Unloaded(api, mod) || !WatchMod(mod)) return;
        List<(EntityId, WeaponGlow?)>? changedEvents = null;
        GlowWireRecord? delta = null;

        lock (StateLock)
        {
            var before = ServerGlowWinners.TryGetValue(entity.Value, out var prev) ? prev.Glow : (WeaponGlow?)null;
            if (!GlowOwners.TryGetValue(entity.Value, out var byOwner))
                GlowOwners[entity.Value] = byOwner = new Dictionary<ulong, ServerGlowEntry>(2);
            byOwner[owner] = new ServerGlowEntry { Glow = glow, HasBoundItem = hasBound, BoundItem = boundItem };

            if (!OwnerGlowEntities.TryGetValue(owner, out var owned))
                OwnerGlowEntities[owner] = owned = [];
            owned.Add(entity.Value);

            var after = RecomputeGlowWinnerLocked(entity.Value);
            if (!Nullable.Equals(before, after))
                changedEvents = [(entity, after)];
            if (!SameWireGlow(before, after) && after is { } g)
                delta = GlowWireRecord.FromGlow(entity.Value, in g);

            SyncNativeGlowForEntityLocked(entity.Value);
        }

        if (delta is { } d) BroadcastGlowDeltas([d]);
        RaiseHeldGlowChanged(changedEvents);
    }

    internal static void ClearHeldGlow(EntityId entity)
    {
        const string api = "Visuals.ClearHeldGlow";
        if (!ModContext.TryCallerOrRetired(api, out _)) return;
        RequireServerTick(api);
        if (entity.IsNone)
            throw new ArgumentException($"{api}: entity must not be EntityId.None", nameof(entity));
        EnsureStarted();
        var owner = RequireOwner(api, null, out var mod);
        if (Unloaded(api, mod) || !WatchMod(mod)) return;

        List<(EntityId, WeaponGlow?)>? changedEvents = null;
        GlowWireRecord? delta = null;

        lock (StateLock)
        {
            if (!RemoveRawGlowEntryLocked(owner, entity.Value)) return;
            var before = ServerGlowWinners.TryGetValue(entity.Value, out var prev) ? prev.Glow : (WeaponGlow?)null;
            var after = RecomputeGlowWinnerLocked(entity.Value);
            if (!Nullable.Equals(before, after))
                changedEvents = [(entity, after)];
            if (!SameWireGlow(before, after))
                delta = after is { } g ? GlowWireRecord.FromGlow(entity.Value, in g) : GlowWireRecord.Clear(entity.Value);

            SyncNativeGlowForEntityLocked(entity.Value);
        }

        if (delta is { } d) BroadcastGlowDeltas([d]);
        RaiseHeldGlowChanged(changedEvents);
    }

    internal static WeaponGlow? EffectiveHeldGlow(EntityId entity)
    {
        if (entity.IsNone) return null;
        lock (StateLock)
        {
            // On a client, local preview takes precedence on the local player.
            if (GlowPreviewOwners.Count > 0)
            {
                var local = _glowPreviewEntityId != 0 ? _glowPreviewEntityId : _glowHost.LocalPlayer.Value;
                if (local == entity.Value && TryGetWinningPreviewGlowLocked(out var preview))
                    return preview;
            }
            if (_glowHost.IsClient && !_glowHost.IsHosting)
                return SyncedClientGlows.TryGetValue(entity.Value, out var synced) ? synced : null;
            return ServerGlowWinners.TryGetValue(entity.Value, out var winner) ? winner.Glow : null;
        }
    }

    // ---- Client Local Preview Glow API ----

    internal static void SetLocalHeldGlowPreview(WeaponGlow glow, Assembly callerAssembly)
    {
        const string api = "Visuals.SetLocalHeldGlowPreview";
        RequireClientSideGlow(api);
        WeaponGlow.Validate(in glow, api);
        EnsureStarted();
        VisualsCaps.Require(VisualsCaps.HeldGlow);
        var owner = RequireOwner(api, callerAssembly, out var mod);
        if (mod is { Alive: false })
            throw new InvalidOperationException("the mod is unloading");

        if (Unloaded(api, mod) || !WatchMod(mod)) return;
        lock (StateLock)
        {
            if (!SyncGlowPreviewSessionLocked(out var session, out var local))
                return;
            GlowPreviewOwners[owner] = glow;
            _glowPreviewClientSession = session;
            if (!local.IsNone)
            {
                _glowPreviewEntityId = local.Value;
                SyncNativeGlowForEntityLocked(local.Value);
            }
        }
    }

    internal static void ClearLocalHeldGlowPreview(Assembly callerAssembly)
    {
        const string api = "Visuals.ClearLocalHeldGlowPreview";
        if (!ModContext.TryCallerOrRetired(api, out _)) return;
        RequireClientSideGlow(api);
        EnsureStarted();
        var owner = RequireOwner(api, callerAssembly, out var mod);
        if (Unloaded(api, mod) || !WatchMod(mod)) return;

        lock (StateLock)
        {
            _ = SyncGlowPreviewSessionLocked(out _, out var local);
            if (!GlowPreviewOwners.Remove(owner)) return;
            var target = _glowPreviewEntityId != 0 ? _glowPreviewEntityId : local.Value;
            if (GlowPreviewOwners.Count == 0)
            {
                _glowPreviewEntityId = 0;
                _glowPreviewClientSession = 0;
            }
            if (target != 0) SyncNativeGlowForEntityLocked(target);
        }
    }

    private static void RequireClientSideGlow(string api)
    {
        if (!_glowHost.IsClient && LocalPlayerOverride is null)
            throw new InvalidOperationException($"{api} is client-only");
    }

    // ---- Replication (kiln:visuals_glow v1) ----

    internal static void OnGlowChannelReady(NetPeer peer)
    {
        if (peer.IsServer) return;
        if (IsLocalHostPeer(peer, _glowHost.IsHosting, _glowHost.LocalPlayer)) return;
        SendGlowSnapshotToPeer(peer);
    }

    internal static void SendGlowSnapshotToPeer(object peer)
    {
        List<GlowWireRecord> snapshot;
        lock (StateLock)
        {
            if (ServerGlowWinners.Count == 0)
            {
                snapshot = [];
            }
            else
            {
                snapshot = new List<GlowWireRecord>(ServerGlowWinners.Count);
                foreach (var (entityId, w) in ServerGlowWinners)
                    snapshot.Add(GlowWireRecord.FromGlow(entityId, in w.Glow));
                snapshot.Sort(static (a, b) => a.EntityId.CompareTo(b.EntityId));
            }
        }
        var chunks = VisualsGlowWire.EncodeSnapshotChunks(snapshot, _glowHost.MaxWireMessageBytes);
        for (var i = 0; i < chunks.Count; i++)
            _glowHost.SendGlowToPeer(peer, VisualsGlowWire.MsgSnapshot, chunks[i]);
    }

    private static void OnRawGlowMessage(NetContext ctx, ushort messageId, ReadOnlySpan<byte> body) =>
        OnGlowWireMessage(ctx.Direction == NetDirection.ToServer || !ctx.Sender.IsServer, messageId, body);

    internal static bool OnGlowWireMessage(bool toServer, ushort messageId, ReadOnlySpan<byte> body)
    {
        if (toServer) return false;
        if (_glowHost.IsHosting) return true;

        var limit = _glowHost.MaxWireMessageBytes;
        try
        {
            switch (messageId)
            {
                case VisualsGlowWire.MsgSnapshot:
                    if (!VisualsGlowWire.TryDecodeSnapshot(body, limit, out var reset, out var recs))
                    {
                        LogGlowBadPacket("rejected malformed snapshot");
                        return false;
                    }
                    lock (StateLock)
                    {
                        List<uint>? affected = null;
                        if (reset)
                        {
                            if (SyncedClientGlows.Count > 0) affected = [.. SyncedClientGlows.Keys];
                            SyncedClientGlows.Clear();
                            _glowSyncClientSession = _glowHost.InGame ? _glowHost.ClientWorldSession : 0u;
                        }
                        if (recs is { Count: > 0 })
                        {
                            if (_glowHost.InGame && _glowSyncClientSession == 0)
                                _glowSyncClientSession = _glowHost.ClientWorldSession;
                            for (var i = 0; i < recs.Count; i++)
                            {
                                SyncedClientGlows[recs[i].EntityId] = recs[i].ToGlow();
                                affected ??= new List<uint>(recs.Count);
                                affected.Add(recs[i].EntityId);
                            }
                        }
                        if (affected is not null)
                        {
                            for (var i = 0; i < affected.Count; i++)
                                SyncNativeGlowForEntityLocked(affected[i]);
                        }
                    }
                    return true;

                case VisualsGlowWire.MsgDelta:
                    if (!VisualsGlowWire.TryDecodeDelta(body, limit, out var changes))
                    {
                        LogGlowBadPacket("rejected malformed delta");
                        return false;
                    }
                    if (changes is { Count: > 0 })
                    {
                        lock (StateLock)
                        {
                            if (_glowHost.InGame && _glowSyncClientSession == 0)
                                _glowSyncClientSession = _glowHost.ClientWorldSession;
                            for (var i = 0; i < changes.Count; i++)
                            {
                                var c = changes[i];
                                if (c.IsClear) SyncedClientGlows.Remove(c.EntityId);
                                else SyncedClientGlows[c.EntityId] = c.ToGlow();
                                SyncNativeGlowForEntityLocked(c.EntityId);
                            }
                        }
                    }
                    return true;

                default:
                    LogGlowBadPacket($"ignored unknown message id {messageId}");
                    return false;
            }
        }
        catch (Exception e)
        {
            LogGlowBadPacket($"failed to process message {messageId}: {e.Message}");
            return false;
        }
    }

    private static void BroadcastGlowDeltas(IReadOnlyList<GlowWireRecord> deltas)
    {
        if (deltas.Count == 0 || !_glowHost.HasReadyGlowPeers) return;
        var chunks = VisualsGlowWire.EncodeDeltaChunks(deltas, _glowHost.MaxWireMessageBytes);
        for (var i = 0; i < chunks.Count; i++)
            _glowHost.BroadcastGlowToReadyNonHostPeers(VisualsGlowWire.MsgDelta, chunks[i]);
    }

    private static void LogGlowBadPacket(string detail)
    {
        if (Interlocked.Increment(ref _glowBadPackets) <= MaxBadPacketLogs)
            _glowHost.Log(LogLevel.Warn, $"kiln:visuals_glow: {detail}");
    }

    // ---- Server & Client Tick Pumps, Auto-Unequip Clear, and Lifecycle Cleanup ----

    internal static void PumpGlows()
    {
        var serverSession = _glowHost.ServerWorldSession;
        List<uint>? allOnSessionReset = null;
        List<uint>? despawned = null;
        List<(uint EntityId, ulong Owner)>? unequipped = null;

        lock (StateLock)
        {
            if (serverSession != _glowLastServerSession)
            {
                if (_glowLastServerSession != 0 && ServerGlowWinners.Count > 0)
                    allOnSessionReset = [.. ServerGlowWinners.Keys];
                _glowLastServerSession = serverSession;
            }
        }

        if (allOnSessionReset is not null)
        {
            PurgeGlowEntities(allOnSessionReset, broadcast: false);
            return;
        }

        // Snapshot entities with ClearOnUnequip entries so we never call Items.Held under StateLock.
        List<uint>? unequipCandidates = null;
        lock (StateLock)
        {
            if (ServerGlowWinners.Count == 0) return;
            if (_glowHost.IsClient && !_glowHost.IsHosting) return;

            foreach (var (entityId, byOwner) in GlowOwners)
            {
                foreach (var entry in byOwner.Values)
                {
                    if (entry.Glow.ClearOnUnequip)
                    {
                        unequipCandidates ??= new List<uint>(GlowOwners.Count);
                        unequipCandidates.Add(entityId);
                        break;
                    }
                }
            }

            _glowDespawnPollCounter++;
            if (_glowDespawnPollCounter % DespawnCheckIntervalSteps == 0 && _glowHost.WorldAvailable)
            {
                foreach (var (entityId, w) in ServerGlowWinners)
                {
                    if (_glowHost.WorldExists(new EntityId(entityId)))
                    {
                        // the id has another incarnation: the glowing one despawned and another got the id since the last look
                        var generation = _glowHost.Generation(new EntityId(entityId));
                        if (w.SeenAlive && w.Generation != 0 && generation != 0 && generation != w.Generation)
                        {
                            despawned ??= [];
                            despawned.Add(entityId);
                            continue;
                        }
                        w.SeenAlive = true;
                        if (w.Generation == 0) w.Generation = generation;
                    }
                    else if (w.SeenAlive)
                    {
                        despawned ??= [];
                        despawned.Add(entityId);
                    }
                }
            }
        }

        // Check held items outside StateLock.
        if (unequipCandidates is not null)
        {
            var heldSnapshots = new List<(uint EntityId, ItemInstanceRef Held)>(unequipCandidates.Count);
            for (var i = 0; i < unequipCandidates.Count; i++)
            {
                var eid = unequipCandidates[i];
                if (_glowHost.TryGetHeldItem(new EntityId(eid), out var held))
                    heldSnapshots.Add((eid, held));
            }

            if (heldSnapshots.Count > 0)
            {
                lock (StateLock)
                {
                    for (var i = 0; i < heldSnapshots.Count; i++)
                    {
                        var (eid, held) = heldSnapshots[i];
                        if (!GlowOwners.TryGetValue(eid, out var byOwner)) continue;
                        foreach (var (owner, entry) in byOwner)
                        {
                            if (!entry.Glow.ClearOnUnequip) continue;
                            if (!entry.HasBoundItem)
                            {
                                if (!held.IsNone)
                                {
                                    entry.HasBoundItem = true;
                                    entry.BoundItem = held;
                                }
                            }
                            else if (held != entry.BoundItem)
                            {
                                unequipped ??= [];
                                unequipped.Add((eid, owner));
                            }
                        }
                    }
                }
            }
        }

        if (unequipped is not null)
            ApplyAutoUnequipClears(unequipped);
        if (despawned is not null)
            PurgeGlowEntities(despawned, broadcast: true);
    }

    private static void ApplyAutoUnequipClears(List<(uint EntityId, ulong Owner)> cleared)
    {
        List<(EntityId, WeaponGlow?)>? changedEvents = null;
        List<GlowWireRecord>? deltas = null;

        lock (StateLock)
        {
            var touched = new HashSet<uint>();
            var beforeMap = new Dictionary<uint, WeaponGlow?>();
            for (var i = 0; i < cleared.Count; i++)
            {
                var (eid, owner) = cleared[i];
                if (!beforeMap.ContainsKey(eid))
                    beforeMap[eid] = ServerGlowWinners.TryGetValue(eid, out var prev) ? prev.Glow : null;
                if (RemoveRawGlowEntryLocked(owner, eid))
                    touched.Add(eid);
            }
            foreach (var eid in touched)
            {
                var before = beforeMap[eid];
                var after = RecomputeGlowWinnerLocked(eid);
                if (!Nullable.Equals(before, after))
                {
                    changedEvents ??= [];
                    changedEvents.Add((new EntityId(eid), after));
                }
                if (!SameWireGlow(before, after))
                {
                    deltas ??= [];
                    deltas.Add(after is { } g ? GlowWireRecord.FromGlow(eid, in g) : GlowWireRecord.Clear(eid));
                }
                SyncNativeGlowForEntityLocked(eid);
            }
        }

        if (deltas is { Count: > 0 }) BroadcastGlowDeltas(deltas);
        RaiseHeldGlowChanged(changedEvents);
    }

    internal static void PurgeGlowEntity(EntityId entity)
    {
        if (entity.IsNone) return;
        PurgeGlowEntities([entity.Value], broadcast: true);
    }

    private static void PurgeGlowEntities(List<uint> entityIds, bool broadcast)
    {
        if (entityIds.Count == 0) return;
        List<(EntityId, WeaponGlow?)>? changedEvents = null;
        List<GlowWireRecord>? deltas = null;

        lock (StateLock)
        {
            for (var i = 0; i < entityIds.Count; i++)
            {
                var eid = entityIds[i];
                var hadWinner = ServerGlowWinners.Remove(eid);
                if (GlowOwners.Remove(eid, out var byOwner))
                {
                    foreach (var owner in byOwner.Keys)
                    {
                        if (OwnerGlowEntities.TryGetValue(owner, out var set))
                        {
                            set.Remove(eid);
                            if (set.Count == 0) OwnerGlowEntities.Remove(owner);
                        }
                    }
                }
                if (!hadWinner) continue;
                changedEvents ??= [];
                changedEvents.Add((new EntityId(eid), null));
                if (broadcast)
                {
                    deltas ??= [];
                    deltas.Add(GlowWireRecord.Clear(eid));
                }
                SyncNativeGlowForEntityLocked(eid);
            }
        }

        if (deltas is { Count: > 0 }) BroadcastGlowDeltas(deltas);
        RaiseHeldGlowChanged(changedEvents);
    }

    internal static void OnGlowServerStopping()
    {
        List<uint>? all = null;
        lock (StateLock)
        {
            if (ServerGlowWinners.Count > 0)
                all = [.. ServerGlowWinners.Keys];
        }
        if (all is not null) PurgeGlowEntities(all, broadcast: false);
    }

    internal static void OnGlowClientDisconnected()
    {
        lock (StateLock)
        {
            SyncedClientGlows.Clear();
            _glowSyncClientSession = 0;
            GlowPreviewOwners.Clear();
            _glowPreviewEntityId = 0;
            _glowPreviewClientSession = 0;
            _glowNativeSyncPending = false;
            ClearAllNativeGlowsLocked();
        }
    }

    private static bool HasGlowClientStateLocked() =>
        GlowPreviewOwners.Count > 0 || SyncedClientGlows.Count > 0 || AppliedNativeGlows.Count > 0 ||
        _glowNativeSyncPending;

    internal static void PumpGlowClient()
    {
        var inGame = _glowHost.InGame;
        var session = _glowHost.ClientWorldSession;
        var local = _glowHost.LocalPlayer;
        var hosting = _glowHost.IsHosting;
        bool needRetry;
        lock (StateLock) needRetry = _glowNativeSyncPending;
        var nativeReady = needRetry && _glowHost.IsClient && _glowHost.NativeRenderGlowAvailable;

        lock (StateLock)
        {
            if (GlowPreviewOwners.Count > 0)
                _ = SyncGlowPreviewSessionWithValuesLocked(inGame, session, local);

            if (SyncedClientGlows.Count > 0 && !hosting)
            {
                if (_glowSyncClientSession == 0 && inGame && session != 0)
                    _glowSyncClientSession = session;
                else if (_glowSyncClientSession != 0 && (!inGame || (session != 0 && session != _glowSyncClientSession)))
                {
                    var old = new List<uint>(SyncedClientGlows.Keys);
                    SyncedClientGlows.Clear();
                    _glowSyncClientSession = 0;
                    for (var i = 0; i < old.Count; i++)
                        SyncNativeGlowForEntityLocked(old[i]);
                }
            }

            if (_glowNativeSyncPending)
            {
                var anyDesired = GlowPreviewOwners.Count > 0 ||
                    (hosting ? ServerGlowWinners.Count > 0 : SyncedClientGlows.Count > 0);
                if (!anyDesired)
                    _glowNativeSyncPending = false;
                else if (nativeReady)
                    ReconcilePendingNativeGlowsLocked(hosting, local);
            }
        }
    }

    private static void ReconcilePendingNativeGlowsLocked(bool hosting, EntityId local)
    {
        _glowNativeSyncPending = false;
        if (hosting)
        {
            foreach (var eid in ServerGlowWinners.Keys)
                SyncNativeGlowForEntityLocked(eid);
        }
        else
        {
            foreach (var eid in SyncedClientGlows.Keys)
                SyncNativeGlowForEntityLocked(eid);
        }
        if (GlowPreviewOwners.Count > 0)
        {
            var previewId = _glowPreviewEntityId != 0 ? _glowPreviewEntityId : local.Value;
            if (previewId != 0) SyncNativeGlowForEntityLocked(previewId);
        }
    }

    private static void OnGlowModUnloadedLocked(ModContext mod)
    {
        _heldGlowChanged = Array.FindAll(_heldGlowChanged, h => !ReferenceEquals(h.Mod, mod));
    }

    private static void OnGlowOwnerUnloaded(ulong owner)
    {
        if (owner == 0) return;
        List<(EntityId, WeaponGlow?)>? changedEvents = null;
        List<GlowWireRecord>? deltas = null;

        lock (StateLock)
        {
            if (GlowPreviewOwners.Remove(owner))
            {
                var target = _glowPreviewEntityId != 0 ? _glowPreviewEntityId : _glowHost.LocalPlayer.Value;
                if (GlowPreviewOwners.Count == 0)
                {
                    _glowPreviewEntityId = 0;
                    _glowPreviewClientSession = 0;
                }
                if (target != 0) SyncNativeGlowForEntityLocked(target);
            }

            if (OwnerGlowEntities.Remove(owner, out var owned) && owned.Count > 0)
            {
                foreach (var eid in owned)
                {
                    var before = ServerGlowWinners.TryGetValue(eid, out var prev) ? prev.Glow : (WeaponGlow?)null;
                    if (GlowOwners.TryGetValue(eid, out var byOwner))
                    {
                        byOwner.Remove(owner);
                        if (byOwner.Count == 0) GlowOwners.Remove(eid);
                    }
                    var after = RecomputeGlowWinnerLocked(eid);
                    if (!Nullable.Equals(before, after))
                    {
                        changedEvents ??= [];
                        changedEvents.Add((new EntityId(eid), after));
                    }
                    if (!SameWireGlow(before, after))
                    {
                        deltas ??= [];
                        deltas.Add(after is { } g ? GlowWireRecord.FromGlow(eid, in g) : GlowWireRecord.Clear(eid));
                    }
                    SyncNativeGlowForEntityLocked(eid);
                }
            }
        }

        if (deltas is { Count: > 0 }) BroadcastGlowDeltas(deltas);
        RaiseHeldGlowChanged(changedEvents);
    }

    // ---- Internal Helpers (StateLock held) ----

    private static bool RemoveRawGlowEntryLocked(ulong owner, uint entityId)
    {
        var removed = false;
        if (GlowOwners.TryGetValue(entityId, out var byOwner))
        {
            removed = byOwner.Remove(owner);
            if (byOwner.Count == 0) GlowOwners.Remove(entityId);
        }
        if (OwnerGlowEntities.TryGetValue(owner, out var owned))
        {
            owned.Remove(entityId);
            if (owned.Count == 0) OwnerGlowEntities.Remove(owner);
        }
        return removed;
    }

    private static WeaponGlow? RecomputeGlowWinnerLocked(uint entityId)
    {
        if (GlowOwners.TryGetValue(entityId, out var byOwner) && byOwner.Count > 0)
        {
            var hasBest = false;
            ulong bestOwner = 0;
            WeaponGlow bestGlow = default;
            foreach (var (owner, entry) in byOwner)
            {
                if (!hasBest || WinsOver(owner, entry.Glow.Priority, bestOwner, bestGlow.Priority))
                {
                    hasBest = true;
                    bestOwner = owner;
                    bestGlow = entry.Glow;
                }
            }
            if (hasBest)
            {
                if (!ServerGlowWinners.TryGetValue(entityId, out var w))
                {
                    var alive = _glowHost.WorldAvailable && _glowHost.WorldExists(new EntityId(entityId));
                    w = new ServerGlowWinner
                    {
                        SeenAlive = alive,
                        Generation = alive ? _glowHost.Generation(new EntityId(entityId)) : 0,
                    };
                    ServerGlowWinners[entityId] = w;
                }
                w.Glow = bestGlow;
                w.Owner = bestOwner;
                return bestGlow;
            }
        }
        ServerGlowWinners.Remove(entityId);
        return null;
    }

    private static bool TryGetWinningPreviewGlowLocked(out WeaponGlow winner)
    {
        winner = default;
        if (GlowPreviewOwners.Count == 0) return false;
        var hasBest = false;
        ulong bestOwner = 0;
        foreach (var (owner, glow) in GlowPreviewOwners)
        {
            if (!hasBest || WinsOver(owner, glow.Priority, bestOwner, winner.Priority))
            {
                hasBest = true;
                bestOwner = owner;
                winner = glow;
            }
        }
        return hasBest;
    }

    private static bool SyncGlowPreviewSessionLocked(out uint session, out EntityId local)
    {
        var inGame = _glowHost.InGame;
        session = _glowHost.ClientWorldSession;
        local = _glowHost.LocalPlayer;
        return SyncGlowPreviewSessionWithValuesLocked(inGame, session, local);
    }

    private static bool SyncGlowPreviewSessionWithValuesLocked(bool inGame, uint session, EntityId local)
    {
        var worldActive = inGame || LocalPlayerOverride is { IsNone: false };
        var oldEntity = _glowPreviewEntityId;
        if (!worldActive ||
            (_glowPreviewClientSession != 0 && session != _glowPreviewClientSession) ||
            (oldEntity != 0 && (local.IsNone || local.Value != oldEntity)))
        {
            GlowPreviewOwners.Clear();
            _glowPreviewEntityId = 0;
            _glowPreviewClientSession = 0;
            if (oldEntity != 0) SyncNativeGlowForEntityLocked(oldEntity);
        }
        if (!worldActive) return false;
        if (GlowPreviewOwners.Count > 0 && !local.IsNone && _glowPreviewEntityId != local.Value)
        {
            _glowPreviewEntityId = local.Value;
            _glowPreviewClientSession = session;
            SyncNativeGlowForEntityLocked(local.Value);
        }
        return true;
    }

    private static WeaponGlow? DesiredClientPresentationLocked(uint entityId)
    {
        if (GlowPreviewOwners.Count > 0)
        {
            var local = _glowPreviewEntityId != 0 ? _glowPreviewEntityId : _glowHost.LocalPlayer.Value;
            if (local == entityId && TryGetWinningPreviewGlowLocked(out var preview))
                return preview;
        }
        if (_glowHost.IsHosting)
            return ServerGlowWinners.TryGetValue(entityId, out var sw) ? sw.Glow : null;
        return SyncedClientGlows.TryGetValue(entityId, out var sc) ? sc : null;
    }

    private static void SyncNativeGlowForEntityLocked(uint entityId)
    {
        if (!_glowHost.IsClient) return;
        var desired = DesiredClientPresentationLocked(entityId);
        if (desired is { } g)
        {
            if (AppliedNativeGlows.TryGetValue(entityId, out var cur) && SameWireGlow(cur, g))
                return;
            var owner = EnsureGlowClientOwnerLocked();
            if (owner == 0)
            {
                _glowNativeSyncPending = true;
                return;
            }
            var native = VisualsGlowNative.ToNative(entityId, in g);
            if (_glowHost.NativeGlowSet(owner, in native) == VisualsNative.Ok)
                AppliedNativeGlows[entityId] = g;
            else
                _glowNativeSyncPending = true;
        }
        else if (AppliedNativeGlows.Remove(entityId))
        {
            if (_glowClientOwner != 0)
                _glowHost.NativeGlowClear(_glowClientOwner, entityId);
        }
    }

    private static void ClearAllNativeGlowsLocked()
    {
        AppliedNativeGlows.Clear();
        if (_glowClientOwner != 0 && _glowHost.IsClient)
            _glowHost.NativeGlowClearOwner(_glowClientOwner);
    }

    private static ulong EnsureGlowClientOwnerLocked()
    {
        if (_glowClientOwner == 0) _glowClientOwner = _glowHost.CreateGlowOwner();
        return _glowClientOwner;
    }

    private static bool SameWireGlow(WeaponGlow? a, WeaponGlow? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        var x = a.Value;
        var y = b.Value;
        var xMin = x.PulseSpeed > 0f ? x.PulseMinFactor : 1f;
        var yMin = y.PulseSpeed > 0f ? y.PulseMinFactor : 1f;
        return x.Rgb24 == y.Rgb24 &&
               x.Intensity.Equals(y.Intensity) &&
               x.PulseSpeed.Equals(y.PulseSpeed) &&
               xMin.Equals(yMin);
    }
}
