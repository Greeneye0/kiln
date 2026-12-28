// SPDX-License-Identifier: MIT
// Managed runtime for Kiln.Visuals: server priority layering, EffectiveChanged dispatch, kiln:visuals v1, kiln:visuals2
// and kiln:visuals3 replication (v2 frames carry colours and KEEP entries, v3 frames the body slots, each to Kiln clients
// that have the channel; older clients get the newest format they read without what it cannot say), client local preview
// tracking, player leave / entity despawn cleanup, and mod unload cleanup.
using System.Reflection;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Started by Kiln (ServiceTick.AutoStart) at the first service tick so kiln:visuals is opened before anyone
/// joins and capability rows are reported from startup.</summary>
internal static class VisualsStartup
{
    static VisualsStartup() => VisualsRuntime.EnsureStarted();
}

internal interface IVisualsHost
{
    bool NativeAvailable { get; }
    bool EquipmentAvailable { get; }
    bool GliderAvailable { get; }
    /// <summary>Hair and beard items and hiding (<c>visuals.body</c>); test hosts follow equipment.</summary>
    bool BodyAvailable => EquipmentAvailable;
    /// <summary>Humanoid body-part overrides (<c>visuals.body_parts</c>); test hosts follow equipment.</summary>
    bool BodyPartsAvailable => EquipmentAvailable;
    bool SyncAvailable { get; }
    /// <summary>kiln.visuals takes colour entries (its v2 table) and reports <c>visuals.colors</c>.</summary>
    bool ColorsAvailable { get; }
    /// <summary>kiln.visuals has its v2 table (set_ex and friends), whatever the capability row says.</summary>
    bool NativeColors { get; }

    /// <summary>Sets one entry; <paramref name="colors"/> is read when the entry has <see cref="VisualsNative.FlagColors"/>.</summary>
    int NativeSet(ulong owner, in VisualsNative.OverrideEntry entry, in VisualsNative.ColorsData colors);
    /// <summary>Sets a batch; <paramref name="colors"/> is empty or parallel to <paramref name="entries"/>.</summary>
    int NativeSetBatch(ulong owner, ReadOnlySpan<VisualsNative.OverrideEntry> entries, ReadOnlySpan<VisualsNative.ColorsData> colors);
    int NativeClearSlot(ulong owner, uint entityId, uint slot, uint flags);
    int NativeClearEntity(ulong owner, uint entityId, uint flags);
    int NativeClearOwner(ulong owner);
    int NativeGetEffective(uint entityId, uint slot, out VisualsNative.OverrideEntry entry, out VisualsNative.ColorsData colors);

    bool IsHosting { get; }
    bool IsClient { get; }
    bool IsDedicatedServer { get; }
    bool InGame { get; }
    EntityId LocalPlayer { get; }
    uint ClientWorldSession { get; }
    uint ServerWorldSession { get; }
    bool WorldAvailable { get; }
    bool WorldExists(EntityId entity);
    /// <summary>The entity's incarnation in the server's world (kiln.world); 0 when it isn't there or this game can't say.</summary>
    uint Generation(EntityId entity) => 0;

    int MaxWireMessageBytes { get; }
    ulong CreateSyncOwner();
    /// <summary>The frame version a peer reads: 3 when it has kiln:visuals3, 2 when it has kiln:visuals2, else 1.</summary>
    byte PeerWireVersion(object peer);
    /// <summary>Whether any ready non-host peer reads <paramref name="wireVersion"/> frames (encoding is skipped when not).</summary>
    bool HasReadyPeers(byte wireVersion);
    /// <summary>Sends a frame of <paramref name="wireVersion"/> on that version's channel.</summary>
    void SendToPeer(object peer, byte wireVersion, ushort messageId, ReadOnlySpan<byte> body);
    /// <summary>Sends a frame of <paramref name="wireVersion"/> to every ready non-host peer that reads that version.</summary>
    void BroadcastToReadyNonHostPeers(byte wireVersion, ushort messageId, ReadOnlySpan<byte> body);
    void Log(LogLevel level, string text);
}

internal static unsafe partial class VisualsRuntime
{
    private readonly record struct ServerEntryVal(byte Mode, byte SyncFlags, uint ItemId, uint DyeItemId, int Priority,
        bool BaseLayer = false, VisualsNative.ColorsData Colors = default, bool Missing = false);

    private readonly record struct EffectiveSlot(
        bool Active,
        byte Mode,
        byte SyncFlags,
        uint ItemId,
        uint DyeItemId,
        int Priority,
        ulong Owner,
        VisualsNative.ColorsData Colors = default)
    {
        public bool SameEffective(in EffectiveSlot other) =>
            Active == other.Active &&
            Mode == other.Mode &&
            SyncFlags == other.SyncFlags &&
            ItemId == other.ItemId &&
            DyeItemId == other.DyeItemId &&
            Priority == other.Priority &&
            Colors == other.Colors;

        public bool SameWire(in EffectiveSlot other) =>
            Active == other.Active &&
            Mode == other.Mode &&
            SyncFlags == other.SyncFlags &&
            ItemId == other.ItemId &&
            DyeItemId == other.DyeItemId &&
            Colors == other.Colors;
    }

    private sealed class EntitySlots
    {
        public readonly EffectiveSlot[] Slots = new EffectiveSlot[ManagedSlotCount];
        public uint Mask;                 // bit per VisualSlot; VisualSlot.Cloak is the only one native and kiln:visuals don't have
        public bool SeenAlive;
        public uint Generation;           // the entity's incarnation when first seen alive; 0: not known
    }

    private sealed class ChangedHandler(Action<EntityId, VisualSlot> fn, ModContext? mod)
    {
        public readonly Action<EntityId, VisualSlot> Fn = fn;
        public readonly ModContext? Mod = mod;
    }

    private sealed class LiveVisualsHost : IVisualsHost
    {
        public static readonly LiveVisualsHost Instance = new();

        public bool NativeAvailable => VisualsNative.T != null;
        public bool EquipmentAvailable => VisualsNative.T != null && Capabilities.Is(VisualsCaps.Equipment);
        public bool GliderAvailable => VisualsNative.T != null && Capabilities.Is(VisualsCaps.Glider);
        public bool BodyAvailable => VisualsNative.T != null && Capabilities.Is(VisualsCaps.Body);
        public bool BodyPartsAvailable => VisualsNative.T != null && Capabilities.Is(VisualsCaps.BodyParts);
        public bool SyncAvailable => VisualsNative.T != null && Network.Available && Capabilities.Is(VisualsCaps.Sync);
        public bool ColorsAvailable => VisualsNative.T2 != null && Capabilities.Is(VisualsCaps.Colors);
        public bool NativeColors => VisualsNative.T2 != null;

        public int NativeSet(ulong owner, in VisualsNative.OverrideEntry entry, in VisualsNative.ColorsData colors)
        {
            var copy = entry;
            CharacterEditorParts.Overrides(new(in entry));
            if ((entry.Flags & VisualsNative.FlagColors) != 0 || entry.Mode == VisualsNative.ModeKeep)
            {
                var t2 = VisualsNative.T2;
                if (t2 == null || t2->SetEx == null) return VisualsNative.ErrUnavailable;
                var c = colors;
                return t2->SetEx(owner, &copy, &c);
            }
            var t = VisualsNative.T;
            if (t == null || t->Set == null) return VisualsNative.ErrUnavailable;
            return t->Set(owner, &copy);
        }

        public int NativeSetBatch(ulong owner, ReadOnlySpan<VisualsNative.OverrideEntry> entries, ReadOnlySpan<VisualsNative.ColorsData> colors)
        {
            if (entries.IsEmpty) return VisualsNative.Ok;
            CharacterEditorParts.Overrides(entries);
            if (!colors.IsEmpty)
            {
                if (colors.Length != entries.Length) return VisualsNative.ErrInvalidArgument;
                var t2 = VisualsNative.T2;
                if (t2 == null || t2->SetBatchEx == null) return VisualsNative.ErrUnavailable;
                fixed (VisualsNative.OverrideEntry* p = entries)
                fixed (VisualsNative.ColorsData* c = colors)
                    return t2->SetBatchEx(owner, p, c, (uint)entries.Length);
            }
            var t = VisualsNative.T;
            if (t == null || t->SetBatch == null) return VisualsNative.ErrUnavailable;
            fixed (VisualsNative.OverrideEntry* p = entries)
                return t->SetBatch(owner, p, (uint)entries.Length);
        }

        public int NativeClearSlot(ulong owner, uint entityId, uint slot, uint flags)
        {
            var t = VisualsNative.T;
            if (t == null || t->ClearSlot == null) return VisualsNative.ErrUnavailable;
            CharacterEditorParts.WornMayHaveChanged(any: false);
            return t->ClearSlot(owner, entityId, slot, flags);
        }

        public int NativeClearEntity(ulong owner, uint entityId, uint flags)
        {
            var t = VisualsNative.T;
            if (t == null || t->ClearEntity == null) return VisualsNative.ErrUnavailable;
            CharacterEditorParts.WornMayHaveChanged(any: false);
            return t->ClearEntity(owner, entityId, flags);
        }

        public int NativeClearOwner(ulong owner)
        {
            var t = VisualsNative.T;
            if (t == null || t->ClearOwner == null) return VisualsNative.ErrUnavailable;
            CharacterEditorParts.WornMayHaveChanged(any: false);
            return t->ClearOwner(owner);
        }

        public int NativeGetEffective(uint entityId, uint slot, out VisualsNative.OverrideEntry entry, out VisualsNative.ColorsData colors)
        {
            entry = new VisualsNative.OverrideEntry { Size = (uint)sizeof(VisualsNative.OverrideEntry) };
            colors = default;
            var t2 = VisualsNative.T2;
            if (t2 != null && t2->GetEffectiveEx != null)
            {
                fixed (VisualsNative.OverrideEntry* p = &entry)
                fixed (VisualsNative.ColorsData* c = &colors)
                    return t2->GetEffectiveEx(entityId, slot, p, c);
            }
            var t = VisualsNative.T;
            if (t == null || t->GetEffective == null) return VisualsNative.ErrUnavailable;
            fixed (VisualsNative.OverrideEntry* p = &entry)
                return t->GetEffective(entityId, slot, p);
        }

        public bool IsHosting => Client.Available && Client.IsHosting;
        public bool IsClient => Client.Available && Client.IsClient;
        public bool IsDedicatedServer => Client.Available && !Client.IsClient && LocalPlayerOverride is null;
        public bool InGame => Client.Available && Client.InGame;
        public EntityId LocalPlayer => LocalPlayerOverride ?? (Client.Available && Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None);
        public uint ClientWorldSession => Client.Available ? Client.ClientWorldSession : 0u;
        public uint ServerWorldSession => !Client.Available ? 1u : Client.IsClient && !Client.IsHosting ? 0u : Client.ServerWorldSession;
        public bool WorldAvailable => World.Available;
        public bool WorldExists(EntityId entity) => World.Available && World.Exists(entity);
        public uint Generation(EntityId entity) =>
            LiveModelColorsHost.Instance.Look(entity, out var generation) == ModelColorsLook.Alive ? generation : 0;

        public int MaxWireMessageBytes => _channel is { } ch ? Math.Min(ch.MaxMessageBytes, VisualsWire.MaxMessageBytes) : VisualsWire.MaxMessageBytes;

        public ulong CreateSyncOwner() => Backend.Current.OwnerCreate("kiln.visuals.sync");

        public byte PeerWireVersion(object peer) => peer is NetPeer p ? WireVersionOf(p) : VisualsWire.FormatVersion;

        private static byte WireVersionOf(NetPeer p) =>
            p.HasChannel(VisualsWire.ChannelNameV4) ? VisualsWire.FormatVersionV4
            : p.HasChannel(VisualsWire.ChannelNameV3) ? VisualsWire.FormatVersionV3
            : p.HasChannel(VisualsWire.ChannelNameV2) ? VisualsWire.FormatVersionV2
            : VisualsWire.FormatVersion;

        private static NetChannel? ChannelOf(byte wireVersion) => wireVersion switch
        {
            VisualsWire.FormatVersionV4 => _channelV4,
            VisualsWire.FormatVersionV3 => _channelV3,
            VisualsWire.FormatVersionV2 => _channelV2,
            _ => _channel,
        };

        public bool HasReadyPeers(byte wireVersion)
        {
            if (ChannelOf(wireVersion) is null) return false;
            var hosting = IsHosting;
            var localPlayer = hosting ? LocalPlayer : EntityId.None;
            foreach (var p in Network.Peers)
            {
                if (ReadsVersion(p, wireVersion) && !IsLocalHostPeer(p, hosting, localPlayer)) return true;
            }
            return false;
        }

        private bool ReadsVersion(NetPeer p, byte wireVersion)
        {
            if (p.State != NetPeerState.Ready || p.IsServer) return false;
            if (wireVersion == VisualsWire.FormatVersion && !p.HasChannel(VisualsWire.ChannelName)) return false;
            return WireVersionOf(p) == wireVersion;
        }

        public void SendToPeer(object peer, byte wireVersion, ushort messageId, ReadOnlySpan<byte> body)
        {
            if (ChannelOf(wireVersion) is { } ch && peer is NetPeer p)
                ch.SendRaw(p, messageId, body);
        }

        public void BroadcastToReadyNonHostPeers(byte wireVersion, ushort messageId, ReadOnlySpan<byte> body)
        {
            var ch = ChannelOf(wireVersion);
            if (ch is null) return;
            var hosting = IsHosting;
            var localPlayer = hosting ? LocalPlayer : EntityId.None;
            foreach (var p in Network.Peers)
            {
                if (!ReadsVersion(p, wireVersion)) continue;
                if (IsLocalHostPeer(p, hosting, localPlayer)) continue;
                ch.SendRaw(p, messageId, body);
            }
        }

        public void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "visuals: " + text);
    }

    private static readonly object StateLock = new();

    private static IVisualsHost _host = LiveVisualsHost.Instance;
    internal static IVisualsHost ModelHost => _host;
    private static bool _started;
    private static int _startGeneration = -1;
    private static NetChannel? _channel;
    private static NetChannel? _channelV2;
    private static NetChannel? _channelV3;
    private static NetChannel? _channelV4;
    private static IDisposable? _serverTickSub;
    private static IDisposable? _playerJoinedSub;
    private static IDisposable? _playerLeftSub;
    private static IDisposable? _peerLeftSub;
    private static IDisposable? _serverStoppingSub;
    private static bool _clientTickHooked;
    private static bool _netDisconnectedHooked;
    private static ulong _syncOwner;
    private static int _badPacketLogs;

    // TestKit seam for simulating the local client player offline.
    internal static EntityId? LocalPlayerOverride;
    // Unit-test seam for bypassing RequireTickThread or injecting custom owner when testing VisualsRuntime directly.
    internal static Func<bool>? TickThreadCheckOverride;
    internal static Func<ulong>? CallerOwnerOverride;

    // Server authoritative layer:
    // (entityId, slot) -> (owner -> entry), owner -> set of (entityId, slot), entityId -> EntitySlots
    private static readonly Dictionary<(uint EntityId, int Slot), Dictionary<ulong, ServerEntryVal>> SlotOwners = new();
    private static readonly Dictionary<ulong, HashSet<(uint EntityId, int Slot)>> OwnerSlots = new();
    private static readonly Dictionary<uint, EntitySlots> ServerEntities = new();
    private static uint _lastServerWorldSession;
    private static int _serverStandIns;
    private static ulong _despawnPollCounter;

    // Client local preview layer: owner -> active slot bitmask on _previewEntityId, plus pending entries queued while
    // in-game before the local player spawns.
    private static readonly Dictionary<ulong, uint> PreviewOwnerMasks = new();
    private static readonly Dictionary<(ulong Owner, int Slot), (VisualsNative.OverrideEntry Entry, VisualsNative.ColorsData Colors)> PendingPreviews = new();
    private static uint _previewEntityId;
    private static uint _previewClientSession;

    // Client synced server layer tracking (entities written under _syncOwner)
    private static readonly HashSet<uint> SyncedClientEntities = new();
    /// <summary>The items the server sent, as it sent them: which of them this client only has a stand-in for changes (the
    /// server's definitions come after its looks).</summary>
    private static readonly Dictionary<(uint Entity, uint Slot), (VisualsNative.OverrideEntry Entry, VisualsNative.ColorsData Colors, bool Missing)> SyncedItems = new();
    private static int _syncedStandIns;  // StandInItems.Version the synced items were last looked at with
    private static uint _syncClientSession;

    // Mod lifecycle & EffectiveChanged subscribers
    private static readonly HashSet<ModContext> WatchedMods = new(ReferenceEqualityComparer.Instance);
    private static ChangedHandler[] _effectiveChanged = [];

    private const int DespawnCheckIntervalSteps = 15;
    private const int MaxBadPacketLogs = 8;

    internal static bool IsEquipmentAvailable() => _host.EquipmentAvailable;
    internal static bool IsGliderAvailable() => _host.GliderAvailable;
    internal static bool JoinedClient => _host.IsClient && _host.InGame && !_host.IsHosting;
    internal static bool IsBodyAvailable() => _host.BodyAvailable;
    internal static bool IsBodyPartsAvailable() => _host.BodyPartsAvailable;
    internal static bool IsSyncAvailable() => _host.SyncAvailable;
    internal static bool IsColorsAvailable() => _host.ColorsAvailable;

    internal static bool IsLocalHostPeer(NetPeer peer, bool hosting, EntityId localPlayer) =>
        IsLocalHostPeerId(peer.Id, peer.IsServer, peer.IsLab, peer.Player, hosting, localPlayer);

    internal static bool IsLocalHostPeerId(uint peerId, bool isServer, bool isLab, EntityId peerPlayer, bool hosting, EntityId localPlayer) =>
        hosting && !isServer && !isLab &&
        ((peerId & 0x7F) == 0 || (!localPlayer.IsNone && peerPlayer == localPlayer));

    internal static bool WinsOver(ulong ownerA, int priorityA, ulong ownerB, int priorityB) =>
        priorityA != priorityB ? priorityA > priorityB : ownerA > ownerB;

    /// <summary>The server layer's order, as native kiln.visuals: an entry without <see cref="VisualsNative.FlagBaseLayer"/>
    /// beats every base entry; then priority, then owner.</summary>
    internal static bool WinsOver(ulong ownerA, int priorityA, bool baseA, ulong ownerB, int priorityB, bool baseB) =>
        baseA != baseB ? baseB : WinsOver(ownerA, priorityA, ownerB, priorityB);

    internal static void EnsureStarted()
    {
        var gen = ServiceTick.Generation;
        lock (StateLock)
        {
            if (_started && _startGeneration == gen) return;
            _started = true;
            _startGeneration = gen;
        }

        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            VisualsCaps.Rows.Ensure();
            if (ReferenceEquals(_host, LiveVisualsHost.Instance))
            {
                StartLiveInfrastructure();
                CharacterEditorRuntime.EnsureStarted();
            }
        }
        catch (Exception e)
        {
            _host.Log(LogLevel.Warn, $"startup hookup failed: {e.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    private static void StartLiveInfrastructure()
    {
        lock (StateLock)
        {
            _serverTickSub?.Dispose();
            _serverTickSub = ServiceTick.Add("kiln visuals", OnServiceTick);
            PlayerStateWatch.ShownGlider = ShownGlider;

            _serverStoppingSub?.Dispose();
            _serverStoppingSub = Events.On<ServerStoppingEvent>(_ => OnServerStopping());

            if (Players.Available)
            {
                _playerJoinedSub?.Dispose();
                _playerJoinedSub = Events.On<PlayerJoinedEvent>(_ => VisualsItemColors.NotifyPlayerJoined(), EventPriority.Monitor);
                _playerLeftSub?.Dispose();
                _playerLeftSub = Events.On<PlayerLeftEvent>(OnPlayerLeft, EventPriority.Monitor);
            }

            if (Network.Available)
            {
                if (_channel is null)
                {
                    var ch = Network.Channel(VisualsWire.ChannelName, VisualsWire.ChannelVersion, required: false,
                        maxMessageBytes: VisualsWire.MaxMessageBytes);
                    ch.OnRaw(OnRawNetworkMessage);
                    ch.Ready += OnChannelReady;
                    _channel = ch;
                }
                if (_channelV2 is null)
                {
                    var ch = Network.Channel(VisualsWire.ChannelNameV2, VisualsWire.ChannelVersion, required: false,
                        maxMessageBytes: VisualsWire.MaxMessageBytes);
                    ch.OnRaw(OnRawNetworkMessage);
                    ch.Ready += OnChannelReadyV2;
                    _channelV2 = ch;
                }
                if (_channelV3 is null)
                {
                    var ch = Network.Channel(VisualsWire.ChannelNameV3, VisualsWire.ChannelVersion, required: false,
                        maxMessageBytes: VisualsWire.MaxMessageBytes);
                    ch.OnRaw(OnRawNetworkMessage);
                    ch.Ready += OnChannelReadyV3;
                    _channelV3 = ch;
                }
                if (_channelV4 is null)
                {
                    var ch = Network.Channel(VisualsWire.ChannelNameV4, VisualsWire.ChannelVersion, required: false,
                        maxMessageBytes: VisualsWire.MaxMessageBytes);
                    ch.OnRaw(OnRawNetworkMessage);
                    ch.Ready += OnChannelReadyV4;
                    _channelV4 = ch;
                }
                try { OpenAttachmentChannel(); }
                catch (InvalidOperationException ex) { _host.Log(LogLevel.Warn, $"attachment sync unavailable ({ex.Message})"); }
                try { OpenGlowChannel(); }
                catch (InvalidOperationException ex) { _host.Log(LogLevel.Warn, $"held-glow sync unavailable ({ex.Message})"); }
                try { VisualsOverlayRuntime.OpenChannel(); }
                catch (InvalidOperationException ex) { _host.Log(LogLevel.Warn, $"overlay sync unavailable ({ex.Message})"); }
                try { InvisibleOutlines.Open(); }
                catch (InvalidOperationException ex) { _host.Log(LogLevel.Warn, $"local outline sync unavailable ({ex.Message})"); }
                try { CharacterEditorOpenNet.OpenChannel(); }
                catch (InvalidOperationException ex) { _host.Log(LogLevel.Warn, $"opening the barber screen from the server is unavailable ({ex.Message})"); }
                try { HeldTints.Open(); }
                catch (InvalidOperationException ex) { _host.Log(LogLevel.Warn, $"held item tint sync unavailable ({ex.Message})"); }
                try { PlayerModels.Open(); }
                catch (InvalidOperationException ex) { _host.Log(LogLevel.Warn, $"player model sync unavailable ({ex.Message})"); }
                try { OpenModelColorsChannel(); }
                catch (InvalidOperationException ex) { _host.Log(LogLevel.Warn, $"model colour sync unavailable ({ex.Message})"); }
                BodyShapeSync.EnsureStarted();   // kiln:bodies (char-1b-body): opened before anyone joins, as kiln:visuals
                BodyPartSync.EnsureStarted();    // kiln:body-parts (33.34), the same
                CreatureModelSync.EnsureStarted();  // kiln:models (33.28), the same
                PropModelSync.Sync.EnsureStarted(); // kiln:prop-models (1.0.0), the same
                PropModelLayers.EnsureStarted();    // what mods chose, kept beside the save
                BoneSync.EnsureStarted();           // kiln:bones (33.34), the same
                ProportionSync.EnsureStarted();     // kiln:body-proportions (33.34), the same
                OwnBonesNative.EnsureStarted();     // mods' own bones (own_pose.cpp): the sink native takes them by
                PlayerBonesNative.EnsureStarted();  // the player's bones and proportions (bone_layer.cpp): their sinks
                _peerLeftSub?.Dispose();
                _peerLeftSub = Events.On<NetPeerLeftEvent>(OnNetPeerLeft, EventPriority.Monitor);
                if (!_netDisconnectedHooked && Client.Available && Client.IsClient)
                {
                    Network.Disconnected += OnNetworkDisconnected;
                    _netDisconnectedHooked = true;
                }
            }

            if (!_clientTickHooked && Client.Available && Client.IsClient)
            {
                Client.Tick += OnClientTick;
                _clientTickHooked = true;
            }
        }
    }

    /// <summary>Resets all managed state (TestKit between harnesses, and unit tests).</summary>
    internal static void Reset(IVisualsHost? host = null)
    {
        lock (StateLock)
        {
            _serverTickSub?.Dispose();
            _serverTickSub = null;
            _playerJoinedSub?.Dispose();
            _playerJoinedSub = null;
            _playerLeftSub?.Dispose();
            _playerLeftSub = null;
            _peerLeftSub?.Dispose();
            _peerLeftSub = null;
            _serverStoppingSub?.Dispose();
            _serverStoppingSub = null;
            try { _channel?.Dispose(); } catch { /* closing on reset */ }
            _channel = null;
            try { _channelV2?.Dispose(); } catch { /* closing on reset */ }
            _channelV2 = null;
            try { _channelV3?.Dispose(); } catch { /* closing on reset */ }
            _channelV3 = null;
            try { _channelV4?.Dispose(); } catch { /* closing on reset */ }
            _channelV4 = null;
            ResetAttachmentsLocked();

            SlotOwners.Clear();
            _serverStandIns = StandInItems.Version;
            OwnerSlots.Clear();
            ServerEntities.Clear();
            PreviewOwnerMasks.Clear();
            PendingPreviews.Clear();
            PendingCloaks.Clear();
            SyncedClientEntities.Clear();
            SyncedItems.Clear();
            _syncedStandIns = StandInItems.Version;
            WatchedMods.Clear();
            _effectiveChanged = [];

            _previewEntityId = 0;
            _previewClientSession = 0;
            _syncClientSession = 0;
            _lastServerWorldSession = 0;
            _despawnPollCounter = 0;
            _syncOwner = 0;
            _badPacketLogs = 0;
            _started = false;
            _startGeneration = -1;

            LocalPlayerOverride = null;
            TickThreadCheckOverride = null;
            CallerOwnerOverride = null;
            _host = host ?? LiveVisualsHost.Instance;
        }
        BodyPlacesClient.Reset();
        PlayerModels.Reset();
        lock (TargetGate) _targetOwner = 0;
        VisualsItemColors.Reset();
        SlotLooksRuntime.Reset();
        GliderSlots.Reset();
        CloakSlots.Reset();
        BodyPartSync.ForgetCloaks();
        AppearanceRuntime.Reset();
        BoneRuntime.Reset();
        ResetGlows();
        VisualsOverlayRuntime.Reset();
        InvisibleOutlines.StopServer();
        CharacterEditorOpenNet.Reset();
        HeldTints.Stop();
        SeenGearWatch.Reset();
        ResetModelColors();
    }

    // ---- EffectiveChanged subscription ----

    internal static void AddEffectiveChanged(Action<EntityId, VisualSlot>? handler, Assembly callerAssembly)
    {
        if (handler is null) return;
        EnsureStarted();
        var mod = ModContext.CurrentMod ?? ModContext.OwnerOf(handler) ?? ModAttribution.Calling("Visuals.EffectiveChanged", callerAssembly);
        if (mod is { Alive: false })
            throw new InvalidOperationException("the mod is unloading");
        // a boot author after its OnBoot, or a mod that went since the check above: nothing is added (and never kept)
        if (Unloaded("Visuals.EffectiveChanged", mod) || !WatchMod(mod)) return;
        lock (StateLock)
        {
            if (mod is { Gone: true }) return;
            _effectiveChanged = [.. _effectiveChanged, new ChangedHandler(handler, mod)];
        }
    }

    internal static void RemoveEffectiveChanged(Action<EntityId, VisualSlot>? handler)
    {
        if (handler is null) return;
        lock (StateLock)
        {
            for (var i = _effectiveChanged.Length - 1; i >= 0; i--)
            {
                if (_effectiveChanged[i].Fn != handler) continue;
                var next = new ChangedHandler[_effectiveChanged.Length - 1];
                if (i > 0) Array.Copy(_effectiveChanged, 0, next, 0, i);
                if (i < next.Length) Array.Copy(_effectiveChanged, i + 1, next, i, next.Length - i);
                _effectiveChanged = next;
                return;
            }
        }
    }

    // ---- Server Authoritative API ----

    internal static void Set(EntityId entity, VisualOverride entry)
    {
        const string api = "Visuals.Set";
        if (!ModContext.TryCallerOrRetired(api, out _)) return;
        RequireServerTick(api);
        EnsureStarted();
        var owner = RequireOwner(api, null, out var mod);
        SetCore(owner, mod, entity, entry, api, extraFlags: 0);
    }

    /// <summary>Kiln's own server entry (per-item colours): <paramref name="owner"/> is a Kiln owner, not a mod's;
    /// <paramref name="extraFlags"/> adds <see cref="VisualsNative.FlagBaseLayer"/>.</summary>
    internal static void SetOwned(ulong owner, EntityId entity, VisualOverride entry, uint extraFlags, string api)
    {
        EnsureStarted();
        SetCore(owner, null, entity, entry, api, extraFlags);
    }

    /// <summary>The glider a player is seen with in place of the worn one, or null: what kiln.visuals puts at the start of a
    /// glide (Store::apply_glider_spawn): the winning entry of the glider slot, when its item has a wing. The try-on of this
    /// client is left out, as the wing is the server's. For <c>PlayerGlideEvent.ShownGlider</c>.</summary>
    private static uint? ShownGlider(EntityId player)
    {
        if (ServerGlider(player) is not { } item) return null;
        return PlayerModels.HasWing(item) ? item.Value : null;
    }

    // The host's server shares the native table with its local previews. If a preview won the local
    // read, use the server's winner underneath (on a remote client, the last one sent by that server).
    internal static ItemId? ServerGlider(EntityId player)
    {
        if (!_host.GliderAvailable ||
            _host.NativeGetEffective(player.Value, (uint)VisualSlot.Glider, out var entry, out _) != VisualsNative.Ok) return null;
        if ((entry.Flags & VisualsNative.FlagLocalPreview) == 0)
            return entry.Mode == VisualsNative.ModeItem && entry.ItemId != 0 ? new ItemId(entry.ItemId) : null;
        lock (StateLock)
        {
            if (JoinedClient)
                return SyncedItems.TryGetValue((player.Value, (uint)VisualSlot.Glider), out var glider) && !glider.Missing
                    ? new ItemId(glider.Entry.ItemId) : null;
            var winner = ServerEntities.GetValueOrDefault(player.Value)?.Slots[(int)VisualSlot.Glider];
            return winner is { Mode: (byte)VisualsNative.ModeItem, ItemId: > 0 } w ? new ItemId(w.ItemId) : null;
        }
    }

    /// <summary>Clears Kiln's own server entry (see <see cref="SetOwned"/>).</summary>
    internal static void ClearOwned(ulong owner, EntityId entity, VisualSlot slot, string api)
    {
        EnsureStarted();
        ClearSlotCore(owner, null, entity, slot, api);
    }

    // A mod can dress a replacement before the next despawn poll. Clear the old owners first,
    // before the native write, so the purge cannot erase the new entry.
    private static bool PurgeReplacedOverride(EntityId entity)
    {
        uint previous;
        lock (StateLock) previous = ServerEntities.GetValueOrDefault(entity.Value)?.Generation ?? 0;
        if (previous == 0 || !_host.WorldAvailable) return false;
        var current = _host.Generation(entity);
        if (current == 0 || current == previous) return false;
        PurgeEntity(entity);
        return true;
    }

    private static void SetCore(ulong owner, ModContext? mod, EntityId entity, VisualOverride entry, string api, uint extraFlags)
    {
        var nativeEntry = VisualsNative.ToNative(entity, entry, localPreview: false, api, out var colors);

        if (nativeEntry.Mode == VisualsNative.ModeNone)
        {
            ClearSlotCore(owner, mod, entity, entry.Slot, api);
            return;
        }
        nativeEntry.Flags |= extraFlags;

        RequireSlotCapability(entry.Slot, nativeEntry.Mode);
        if (NeedsColors(in nativeEntry)) RequireColors();
        if (Unloaded(api, mod)) return;
        if (PurgeReplacedOverride(entity) && Unloaded(api, mod)) return;

        var missing = MissingGear(in nativeEntry);
        if (entry.Slot != VisualSlot.Cloak)
        {
            var shown = missing ? WithoutStandIn(nativeEntry) : nativeEntry;
            var rc = _host.NativeSet(owner, in shown, in colors);
            CheckNativeResult(rc, entry.Slot, api);
        }

        if (!WatchMod(mod)) return;
        List<(EntityId Entity, VisualSlot Slot)>? changedEvents = null;
        VisualsWireChange? delta = null;
        var entityEmptied = false;

        lock (StateLock)
        {
            ApplyServerEntryLocked(owner, in nativeEntry, in colors, missing, out var before, out var after, out entityEmptied);
            if (!before.SameEffective(in after))
                changedEvents = [(entity, entry.Slot)];
            if (!before.SameWire(in after) && !entityEmptied)
                delta = ToWireChange(entity.Value, (byte)entry.Slot, in after);
        }

        if (entityEmptied)
            BroadcastClearEntities([entity.Value]);
        else if (delta is { } d)
            BroadcastDeltas([d]);

        RaiseEffectiveChanged(changedEvents);
    }

    internal static void SetBatch(EntityId entity, ReadOnlySpan<VisualOverride> entries)
    {
        const string api = "Visuals.Set";
        if (!ModContext.TryCallerOrRetired(api, out _)) return;
        RequireServerTick(api);
        EnsureStarted();
        var owner = RequireOwner(api, null, out var mod);
        if (entity.IsNone)
            throw new ArgumentException($"{api}: entity must not be EntityId.None", nameof(entity));
        if (entries.IsEmpty) return;

        var nativeBatch = new VisualsNative.OverrideEntry[entries.Length];
        var batchColors = new VisualsNative.ColorsData[entries.Length];
        var needs = new SlotNeeds();
        var needsColors = false;
        var hasAnyNonClear = false;
        for (var i = 0; i < entries.Length; i++)
        {
            var ne = VisualsNative.ToNative(entity, entries[i], localPreview: false, api, out batchColors[i]);
            nativeBatch[i] = ne;
            if (ne.Mode != VisualsNative.ModeNone)
            {
                hasAnyNonClear = true;
                needs.Add(entries[i].Slot, ne.Mode);
                needsColors |= NeedsColors(in ne);
            }
        }

        needs.Require();
        if (needsColors) RequireColors();
        if (Unloaded(api, mod)) return;
        if (hasAnyNonClear && PurgeReplacedOverride(entity) && Unloaded(api, mod)) return;

        // Store the requests, but withdraw a missing glider from native in the same atomic batch.
        VisualsNative.OverrideEntry[]? filtered = null;
        for (var i = 0; i < nativeBatch.Length; i++)
            if (MissingGear(in nativeBatch[i]))
                (filtered ??= [.. nativeBatch])[i] = WithoutStandIn(nativeBatch[i]);
        var (forNative, forNativeColors) = WithoutCloak(filtered ?? nativeBatch, batchColors);
        if (forNative.Length != 0 && (hasAnyNonClear || _host.NativeAvailable))
        {
            var rc = _host.NativeSetBatch(owner, forNative, needsColors ? forNativeColors : default);
            if (hasAnyNonClear)
                CheckNativeResult(rc, needs.ReportSlot, api);
            else if (rc == VisualsNative.ErrRevoked)
                throw new InvalidOperationException("the mod is unloading");
        }

        if (!WatchMod(mod)) return;
        List<(EntityId Entity, VisualSlot Slot)>? changedEvents = null;
        List<VisualsWireChange>? deltas = null;
        var entityEmptied = false;

        lock (StateLock)
        {
            // Snapshot effective state of every touched slot before applying batch in order.
            uint touchedMask = 0;
            Span<EffectiveSlot> beforeSlots = stackalloc EffectiveSlot[ManagedSlotCount];
            ServerEntities.TryGetValue(entity.Value, out var existing);
            var hadEntityBefore = existing is not null;

            for (var i = 0; i < nativeBatch.Length; i++)
            {
                var s = (int)nativeBatch[i].Slot;
                if ((touchedMask & (1u << s)) == 0)
                {
                    touchedMask |= 1u << s;
                    beforeSlots[s] = existing is not null ? existing.Slots[s] : default;
                }
                StoreRawServerEntryLocked(owner, in nativeBatch[i], in batchColors[i],
                    filtered is not null && filtered[i].Mode != nativeBatch[i].Mode);
            }

            for (var s = 0; s < ManagedSlotCount; s++)
            {
                if ((touchedMask & (1u << s)) == 0) continue;
                var after = RecomputeSlotWinnerLocked(entity.Value, s, out _);
                var before = beforeSlots[s];
                if (!before.SameEffective(in after))
                {
                    changedEvents ??= new List<(EntityId, VisualSlot)>(4);
                    changedEvents.Add((entity, (VisualSlot)s));
                }
                if (!before.SameWire(in after))
                {
                    deltas ??= new List<VisualsWireChange>(4);
                    deltas.Add(ToWireChange(entity.Value, (byte)s, in after));
                }
            }

            entityEmptied = hadEntityBefore && !ServerEntities.ContainsKey(entity.Value);
        }

        if (entityEmptied)
            BroadcastClearEntities([entity.Value]);
        else if (deltas is { Count: > 0 })
            BroadcastDeltas(deltas);

        RaiseEffectiveChanged(changedEvents);
    }

    internal static void Clear(EntityId entity, VisualSlot slot)
    {
        const string api = "Visuals.Clear";
        if (!ModContext.TryCallerOrRetired(api, out _)) return;
        RequireServerTick(api);
        EnsureStarted();
        var owner = RequireOwner(api, null, out var mod);
        if (entity.IsNone)
            throw new ArgumentException($"{api}: entity must not be EntityId.None", nameof(entity));
        if (!Enum.IsDefined(slot))
            throw new ArgumentException($"{api}: slot {(int)slot} is not a valid VisualSlot", nameof(slot));

        ClearSlotCore(owner, mod, entity, slot, api);
    }

    private static void ClearSlotCore(ulong owner, ModContext? mod, EntityId entity, VisualSlot slot, string api)
    {
        if (Unloaded(api, mod)) return;
        if (_host.NativeAvailable && slot != VisualSlot.Cloak)
        {
            var rc = _host.NativeClearSlot(owner, entity.Value, (uint)slot, VisualsNative.FlagNone);
            if (rc == VisualsNative.ErrRevoked)
                throw new InvalidOperationException("the mod is unloading");
        }

        if (!WatchMod(mod)) return;
        List<(EntityId Entity, VisualSlot Slot)>? changedEvents = null;
        VisualsWireChange? delta = null;
        var entityEmptied = false;

        lock (StateLock)
        {
            if (!RemoveRawServerEntryLocked(owner, entity.Value, (int)slot))
                return;
            var before = ServerEntities.TryGetValue(entity.Value, out var es) ? es.Slots[(int)slot] : default;
            var after = RecomputeSlotWinnerLocked(entity.Value, (int)slot, out entityEmptied);
            if (!before.SameEffective(in after))
                changedEvents = [(entity, slot)];
            if (!before.SameWire(in after) && !entityEmptied)
                delta = ToWireChange(entity.Value, (byte)slot, in after);
        }

        if (entityEmptied)
            BroadcastClearEntities([entity.Value]);
        else if (delta is { } d)
            BroadcastDeltas([d]);

        RaiseEffectiveChanged(changedEvents);
    }

    internal static void ClearAll(EntityId entity)
    {
        const string api = "Visuals.ClearAll";
        if (!ModContext.TryCallerOrRetired(api, out _)) return;
        RequireServerTick(api);
        EnsureStarted();
        var owner = RequireOwner(api, null, out var mod);
        if (entity.IsNone)
            throw new ArgumentException($"{api}: entity must not be EntityId.None", nameof(entity));
        if (Unloaded(api, mod)) return;

        if (_host.NativeAvailable)
        {
            var rc = _host.NativeClearEntity(owner, entity.Value, VisualsNative.FlagNone);
            if (rc == VisualsNative.ErrRevoked)
                throw new InvalidOperationException("the mod is unloading");
        }

        if (!WatchMod(mod)) return;
        List<(EntityId Entity, VisualSlot Slot)>? changedEvents = null;
        List<VisualsWireChange>? deltas = null;
        var entityEmptied = false;

        lock (StateLock)
        {
            if (!OwnerSlots.TryGetValue(owner, out var owned) || owned.Count == 0)
                return;

            Span<int> affected = stackalloc int[ManagedSlotCount];
            var affectedCount = 0;
            for (var s = 0; s < ManagedSlotCount; s++)
            {
                if (RemoveRawServerEntryLocked(owner, entity.Value, s))
                    affected[affectedCount++] = s;
            }
            if (affectedCount == 0) return;

            var hadEntityBefore = ServerEntities.ContainsKey(entity.Value);
            for (var i = 0; i < affectedCount; i++)
            {
                var s = affected[i];
                var before = ServerEntities.TryGetValue(entity.Value, out var es) ? es.Slots[s] : default;
                var after = RecomputeSlotWinnerLocked(entity.Value, s, out _);
                if (!before.SameEffective(in after))
                {
                    changedEvents ??= new List<(EntityId, VisualSlot)>(affectedCount);
                    changedEvents.Add((entity, (VisualSlot)s));
                }
                if (!before.SameWire(in after))
                {
                    deltas ??= new List<VisualsWireChange>(affectedCount);
                    deltas.Add(ToWireChange(entity.Value, (byte)s, in after));
                }
            }
            entityEmptied = hadEntityBefore && !ServerEntities.ContainsKey(entity.Value);
        }

        if (entityEmptied)
            BroadcastClearEntities([entity.Value]);
        else if (deltas is { Count: > 0 })
            BroadcastDeltas(deltas);

        RaiseEffectiveChanged(changedEvents);
    }

    /// <summary>The items in a character's body slots on this client, by slot number (0: hidden): what native draws there.</summary>
    internal static IReadOnlyDictionary<uint, uint> BodyItemsOn(EntityId character)
    {
        var items = new Dictionary<uint, uint>();
        for (var slot = (uint)VisualSlot.Hair; slot <= (uint)VisualSlot.BodyFeet; slot++)
        {
            if (_host.NativeGetEffective(character.Value, slot, out var row, out _) != VisualsNative.Ok) continue;
            if (row.Mode == VisualsNative.ModeHide) items[slot] = 0;
            else if (row.Mode == VisualsNative.ModeItem && row.ItemId != 0) items[slot] = row.ItemId;
        }
        return items;
    }

    internal static VisualOverride? Effective(EntityId entity, VisualSlot slot)
    {
        if (!Enum.IsDefined(slot))
            throw new ArgumentException($"Visuals.Effective: slot {(int)slot} is not a valid VisualSlot", nameof(slot));
        if (entity.IsNone) return null;
        if (slot == VisualSlot.Cloak) return EffectiveCloak(entity);
        if (!_host.NativeAvailable) return null;
        var rc = _host.NativeGetEffective(entity.Value, (uint)slot, out var raw, out var colors);
        return rc == VisualsNative.Ok ? VisualsNative.FromNative(in raw, in colors) : null;
    }

    // ---- Client Local Preview API ----

    internal static void SetLocalPreview(VisualOverride entry, Assembly callerAssembly)
    {
        const string api = "Visuals.SetLocalPreview";
        if (!ModContext.TryCallerOrRetired(api, out _)) return;
        RequireClientSide(api);
        EnsureStarted();
        var owner = RequireOwner(api, callerAssembly, out var mod);
        if (!Enum.IsDefined(entry.Slot))
            throw new ArgumentException($"{api}: slot {(int)entry.Slot} is not a valid VisualSlot", nameof(entry));

        if (!entry.Hidden && entry.Item is null && entry.Colors is null)
        {
            // Validate flags even on Clear so invalid flag bits fail consistently.
            if (((uint)entry.Flags & ~VisualsNative.PublicFlagsMask) != 0)
                throw new ArgumentException($"{api}: flags 0x{(uint)entry.Flags:x} contain unsupported VisualOverrideFlags bits", nameof(entry));
            ClearLocalPreviewCore(owner, mod, entry.Slot, api);
            return;
        }

        // Validate entry against a placeholder non-zero entity id first so invalid entries always throw ArgumentException.
        var placeholder = VisualsNative.ToNative(new EntityId(1), entry, localPreview: true, api, out var placeholderColors);
        RequireSlotCapability(entry.Slot, placeholder.Mode);
        if (NeedsColors(in placeholder)) RequireColors();
        RefuseRetiredPendingPreview(mod);
        if (Unloaded(api, mod)) return;

        if (!WatchMod(mod)) return;
        if (entry.Slot == VisualSlot.Cloak)
        {
            PreviewCloak(owner, mod, entry);
            return;
        }
        if (CharacterEditorRuntime.IsBodySlot(entry.Slot))
            CharacterEditorRuntime.SyncVisualsLocalPreview(owner, entry);
        lock (StateLock)
        {
            if (!SyncPreviewSessionLocked(out var session, out var local))
                return;

            if (local.IsNone)
            {
                if (mod is { Alive: false })
                    throw new InvalidOperationException("the mod is unloading");
                _previewClientSession = session;
                PendingPreviews[(owner, (int)entry.Slot)] = (placeholder, placeholderColors);
                return;
            }

            var nativeEntry = VisualsNative.ToNative(local, entry, localPreview: true, api, out var colors);
            var rc = _host.NativeSet(owner, in nativeEntry, in colors);
            CheckNativeResult(rc, entry.Slot, api);

            _previewEntityId = local.Value;
            _previewClientSession = session;
            PreviewOwnerMasks.TryGetValue(owner, out var mask);
            PreviewOwnerMasks[owner] = mask | (1u << (int)entry.Slot);
        }
    }

    internal static void SetLocalPreviewBatch(ReadOnlySpan<VisualOverride> entries, Assembly callerAssembly)
    {
        const string api = "Visuals.SetLocalPreview";
        if (!ModContext.TryCallerOrRetired(api, out _)) return;
        RequireClientSide(api);
        EnsureStarted();
        var owner = RequireOwner(api, callerAssembly, out var mod);
        if (entries.IsEmpty) return;

        var needs = new SlotNeeds();
        var needsColors = false;
        var validated = new VisualsNative.OverrideEntry[entries.Length];
        var validatedColors = new VisualsNative.ColorsData[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            var ne = VisualsNative.ToNative(new EntityId(1), e, localPreview: true, api, out validatedColors[i]);
            validated[i] = ne;
            if (ne.Mode != VisualsNative.ModeNone)
            {
                needs.Add(e.Slot, ne.Mode);
                needsColors |= NeedsColors(in ne);
            }
        }

        needs.Require();
        if (needsColors) RequireColors();
        RefuseRetiredPendingPreview(mod);
        if (Unloaded(api, mod)) return;

        if (!WatchMod(mod)) return;
        if (TakeCloakPreviews(owner, mod, ref entries, ref validated, ref validatedColors) && entries.IsEmpty) return;
        for (var i = 0; i < entries.Length; i++)
        {
            if (CharacterEditorRuntime.IsBodySlot(entries[i].Slot))
                CharacterEditorRuntime.SyncVisualsLocalPreview(owner, entries[i]);
        }
        lock (StateLock)
        {
            if (!SyncPreviewSessionLocked(out var session, out var local))
                return;

            if (local.IsNone)
            {
                if (mod is { Alive: false })
                    throw new InvalidOperationException("the mod is unloading");
                for (var i = 0; i < validated.Length; i++)
                {
                    var key = (owner, (int)validated[i].Slot);
                    if (validated[i].Mode == VisualsNative.ModeNone) PendingPreviews.Remove(key);
                    else PendingPreviews[key] = (validated[i], validatedColors[i]);
                }
                if (PendingPreviews.Count > 0 || PreviewOwnerMasks.Count > 0)
                    _previewClientSession = session;
                else
                    _previewClientSession = 0;
                return;
            }

            var nativeBatch = new VisualsNative.OverrideEntry[entries.Length];
            for (var i = 0; i < entries.Length; i++)
                nativeBatch[i] = VisualsNative.ToNative(local, entries[i], localPreview: true, api, out validatedColors[i]);

            var rc = _host.NativeSetBatch(owner, nativeBatch, needsColors ? validatedColors : default);
            if (needs.Any || needsColors)
                CheckNativeResult(rc, needs.ReportSlot, api);
            else if (rc == VisualsNative.ErrRevoked)
                throw new InvalidOperationException("the mod is unloading");

            _previewEntityId = local.Value;
            _previewClientSession = session;
            PreviewOwnerMasks.TryGetValue(owner, out var mask);
            for (var i = 0; i < nativeBatch.Length; i++)
            {
                var bit = 1u << (int)nativeBatch[i].Slot;
                if (nativeBatch[i].Mode == VisualsNative.ModeNone) mask &= ~bit;
                else mask |= bit;
            }
            if (mask == 0) PreviewOwnerMasks.Remove(owner);
            else PreviewOwnerMasks[owner] = mask;
            if (PreviewOwnerMasks.Count == 0 && PendingPreviews.Count == 0)
            {
                _previewEntityId = 0;
                _previewClientSession = 0;
            }
        }
    }

    /// <summary>33.23's one managed refusal of a retired mod's preview, for its own call before it does nothing: with a world
    /// up and no local character yet, the preview would be kept for later, which a mod that is unloading could not ask for.
    /// Reads only, as the session sync it stands in for also decides "no world".</summary>
    private static void RefuseRetiredPendingPreview(ModContext? mod)
    {
        if (mod is not { Alive: false }) return;
        var worldActive = _host.InGame || LocalPlayerOverride is { IsNone: false };
        if (worldActive && _host.LocalPlayer.IsNone)
            throw new InvalidOperationException("the mod is unloading");
    }

    internal static void ClearLocalPreview(VisualSlot slot, Assembly callerAssembly)
    {
        const string api = "Visuals.ClearLocalPreview";
        if (!ModContext.TryCallerOrRetired(api, out _)) return;
        RequireClientSide(api);
        EnsureStarted();
        var owner = RequireOwner(api, callerAssembly, out var mod);
        if (!Enum.IsDefined(slot))
            throw new ArgumentException($"{api}: slot {(int)slot} is not a valid VisualSlot", nameof(slot));

        ClearLocalPreviewCore(owner, mod, slot, api);
    }

    private static void ClearLocalPreviewCore(ulong owner, ModContext? mod, VisualSlot slot, string api)
    {
        if (Unloaded(api, mod) || !WatchMod(mod)) return;
        if (slot == VisualSlot.Cloak)
        {
            EndCloakPreview(owner, mod);
            return;
        }
        if (CharacterEditorRuntime.IsBodySlot(slot))
            CharacterEditorRuntime.SyncVisualsLocalPreviewClearSlot(owner, slot);
        lock (StateLock)
        {
            _ = SyncPreviewSessionLocked(out _, out var local);
            PendingPreviews.Remove((owner, (int)slot));

            var targetEntity = _previewEntityId != 0 ? _previewEntityId : local.Value;
            if (PreviewOwnerMasks.TryGetValue(owner, out var mask))
            {
                mask &= ~(1u << (int)slot);
                if (mask == 0) PreviewOwnerMasks.Remove(owner);
                else PreviewOwnerMasks[owner] = mask;
                if (PreviewOwnerMasks.Count == 0)
                {
                    _previewEntityId = 0;
                    if (PendingPreviews.Count == 0) _previewClientSession = 0;
                }
            }
            else if (PendingPreviews.Count == 0 && PreviewOwnerMasks.Count == 0)
            {
                _previewClientSession = 0;
            }

            if (targetEntity != 0 && _host.NativeAvailable)
            {
                var rc = _host.NativeClearSlot(owner, targetEntity, (uint)slot, VisualsNative.FlagLocalPreview);
                if (rc == VisualsNative.ErrRevoked)
                    throw new InvalidOperationException("the mod is unloading");
            }
        }
    }

    internal static void ClearAllLocalPreview(Assembly callerAssembly)
    {
        const string api = "Visuals.ClearAllLocalPreview";
        if (!ModContext.TryCallerOrRetired(api, out _)) return;
        RequireClientSide(api);
        EnsureStarted();
        var owner = RequireOwner(api, callerAssembly, out var mod);

        if (Unloaded(api, mod) || !WatchMod(mod)) return;
        EndCloakPreview(owner, mod);
        CharacterEditorRuntime.SyncVisualsLocalPreviewClearOwner(owner);
        lock (StateLock)
        {
            _ = SyncPreviewSessionLocked(out _, out var local);
            RemovePendingPreviewsForOwnerLocked(owner);

            var targetEntity = _previewEntityId != 0 ? _previewEntityId : local.Value;
            PreviewOwnerMasks.Remove(owner);
            if (PreviewOwnerMasks.Count == 0)
            {
                _previewEntityId = 0;
                if (PendingPreviews.Count == 0) _previewClientSession = 0;
            }

            if (targetEntity != 0 && _host.NativeAvailable)
            {
                var rc = _host.NativeClearEntity(owner, targetEntity, VisualsNative.FlagLocalPreview);
                if (rc == VisualsNative.ErrRevoked)
                    throw new InvalidOperationException("the mod is unloading");
            }
        }
    }

    private static bool SyncPreviewSessionLocked(out uint session, out EntityId local)
    {
        var inGame = _host.InGame;
        session = _host.ClientWorldSession;
        local = _host.LocalPlayer;
        return SyncPreviewSessionWithValuesLocked(inGame, session, local);
    }

    private static bool SyncPreviewSessionWithValuesLocked(bool inGame, uint session, EntityId local)
    {
        var worldActive = inGame || LocalPlayerOverride is { IsNone: false };
        if (!worldActive ||
            (_previewClientSession != 0 && session != _previewClientSession) ||
            (_previewEntityId != 0 && (local.IsNone || local.Value != _previewEntityId)))
        {
            ClearAllClientLocalPreviewsLocked();
        }

        if (!worldActive) return false;

        if (PendingPreviews.Count > 0 && !local.IsNone)
            FlushPendingPreviewsLocked(session, local);

        return true;
    }

    private static void FlushPendingPreviewsLocked(uint session, EntityId local)
    {
        if (PendingPreviews.Count == 0 || local.IsNone) return;

        // Group pending entries per owner so each owner gets one atomic NativeSetBatch call.
        Dictionary<ulong, (List<VisualsNative.OverrideEntry> Entries, List<VisualsNative.ColorsData> Colors)>? byOwner = null;
        foreach (var ((owner, _), template) in PendingPreviews)
        {
            var entry = template.Entry;
            entry.EntityId = local.Value;
            byOwner ??= new Dictionary<ulong, (List<VisualsNative.OverrideEntry>, List<VisualsNative.ColorsData>)>();
            if (!byOwner.TryGetValue(owner, out var lists))
                byOwner[owner] = lists = (new List<VisualsNative.OverrideEntry>(4), new List<VisualsNative.ColorsData>(4));
            lists.Entries.Add(entry);
            lists.Colors.Add(template.Colors);
        }
        PendingPreviews.Clear();

        if (byOwner is null || !_host.NativeAvailable)
        {
            if (PreviewOwnerMasks.Count == 0) _previewClientSession = 0;
            return;
        }

        foreach (var (owner, (list, colorList)) in byOwner)
        {
            var anyColors = false;
            for (var i = 0; i < list.Count; i++) anyColors |= NeedsColors(list[i]);
            var rc = _host.NativeSetBatch(owner, CollectionsMarshal.AsSpan(list),
                anyColors ? CollectionsMarshal.AsSpan(colorList) : default);
            if (rc != VisualsNative.Ok) continue;
            PreviewOwnerMasks.TryGetValue(owner, out var mask);
            for (var i = 0; i < list.Count; i++)
                mask |= 1u << (int)list[i].Slot;
            PreviewOwnerMasks[owner] = mask;
            _previewEntityId = local.Value;
            _previewClientSession = session;
        }

        if (PreviewOwnerMasks.Count == 0)
        {
            _previewEntityId = 0;
            _previewClientSession = 0;
        }
    }

    private static void RemovePendingPreviewsForOwnerLocked(ulong owner)
    {
        if (PendingPreviews.Count == 0) return;
        List<(ulong Owner, int Slot)>? keys = null;
        foreach (var key in PendingPreviews.Keys)
        {
            if (key.Owner == owner)
            {
                keys ??= [];
                keys.Add(key);
            }
        }
        if (keys is not null)
        {
            for (var i = 0; i < keys.Count; i++)
                PendingPreviews.Remove(keys[i]);
        }
    }

    // ---- Internal Sync Channel Handlers (kiln:visuals v1, kiln:visuals2, kiln:visuals3) ----

    // Each channel's Ready sends the snapshot only to a peer whose newest channel it is (that one Ready sends it).
    internal static void OnChannelReady(NetPeer peer) => OnChannelReadyFor(peer, VisualsWire.FormatVersion);

    internal static void OnChannelReadyV2(NetPeer peer) => OnChannelReadyFor(peer, VisualsWire.FormatVersionV2);

    internal static void OnChannelReadyV3(NetPeer peer) => OnChannelReadyFor(peer, VisualsWire.FormatVersionV3);

    internal static void OnChannelReadyV4(NetPeer peer) => OnChannelReadyFor(peer, VisualsWire.FormatVersionV4);

    private static void OnChannelReadyFor(NetPeer peer, byte version)
    {
        if (peer.IsServer) return;
        if (IsLocalHostPeer(peer, _host.IsHosting, _host.LocalPlayer)) return;
        if (_host.PeerWireVersion(peer) != version) return;
        SendSnapshotToPeer(peer);
    }

    internal static void SendSnapshotToPeer(object peer)
    {
        List<VisualsWireEntity> snapshot;
        lock (StateLock)
        {
            if (ServerEntities.Count == 0)
            {
                snapshot = [];
            }
            else
            {
                snapshot = new List<VisualsWireEntity>(ServerEntities.Count);
                foreach (var (entityId, es) in ServerEntities)
                {
                    var mask = es.Mask & NativeMask;   // a cloak goes with kiln:body-parts
                    if (mask == 0) continue;
                    var count = System.Numerics.BitOperations.PopCount(mask);
                    var slots = new VisualsWireSlot[count];
                    var idx = 0;
                    for (var s = 0; s < VisualsNative.SlotCount; s++)
                    {
                        if ((mask & (1u << s)) == 0) continue;
                        var eff = es.Slots[s];
                        slots[idx++] = new VisualsWireSlot((byte)s, eff.Mode, eff.SyncFlags, eff.ItemId, eff.DyeItemId, eff.Colors);
                    }
                    snapshot.Add(new VisualsWireEntity(entityId, mask, slots));
                }
                snapshot.Sort(static (a, b) => a.EntityId.CompareTo(b.EntityId));
            }
        }

        var version = _host.PeerWireVersion(peer);
        var chunks = VisualsWire.EncodeSnapshotChunks(snapshot, _host.MaxWireMessageBytes, version);
        for (var i = 0; i < chunks.Count; i++)
            _host.SendToPeer(peer, version, VisualsWire.MsgSnapshot, chunks[i]);
    }

    private static void OnRawNetworkMessage(NetContext ctx, ushort messageId, ReadOnlySpan<byte> body) =>
        OnWireMessage(ctx.Direction == NetDirection.ToServer || !ctx.Sender.IsServer, messageId, body);


    internal static bool OnWireMessage(bool toServer, ushort messageId, ReadOnlySpan<byte> body)
    {
        // kiln:visuals and kiln:visuals2..4 (v1..v4 frames) are strictly server -> client; drop any client -> server
        // message cleanly. The decoders take either frame version, each by its own rules.
        if (toServer) return false;
        // Local host client shares the server's native kiln.visuals table: never duplicate sync entries.
        if (_host.IsHosting) return true;
        if (!_host.NativeAvailable) return false;

        var syncOwner = EnsureSyncOwner();
        if (syncOwner == 0) return false;

        var limit = _host.MaxWireMessageBytes;
        try
        {
            switch (messageId)
            {
                case VisualsWire.MsgSnapshot:
                    if (!VisualsWire.TryDecodeSnapshot(body, limit, out var reset, out var snapEntries, out var snapColors))
                    {
                        LogBadPacket("rejected malformed snapshot");
                        return false;
                    }
                    if (reset)
                    {
                        _host.NativeClearOwner(syncOwner);
                        lock (StateLock)
                        {
                            SyncedClientEntities.Clear();
                            SyncedItems.Clear();
                            _syncClientSession = _host.InGame ? _host.ClientWorldSession : 0u;
                        }
                    }
                    if (snapEntries is { Count: > 0 })
                        ApplySyncedBatch(syncOwner, snapEntries, snapColors);
                    return true;

                case VisualsWire.MsgDelta:
                    if (!VisualsWire.TryDecodeDelta(body, limit, out var deltaEntries, out var deltaColors))
                    {
                        LogBadPacket("rejected malformed delta");
                        return false;
                    }
                    if (deltaEntries is { Count: > 0 })
                        ApplySyncedBatch(syncOwner, deltaEntries, deltaColors);
                    return true;

                case VisualsWire.MsgClearEntity:
                    if (!VisualsWire.TryDecodeClearEntity(body, limit, out var entityIds))
                    {
                        LogBadPacket("rejected malformed clear-entity message");
                        return false;
                    }
                    if (entityIds is not null)
                    {
                        for (var i = 0; i < entityIds.Length; i++)
                            _host.NativeClearEntity(syncOwner, entityIds[i], VisualsNative.FlagNone);
                        lock (StateLock)
                        {
                            for (var i = 0; i < entityIds.Length; i++)
                            {
                                SyncedClientEntities.Remove(entityIds[i]);
                                for (var s = 0u; SyncedItems.Count > 0 && s < VisualsNative.SlotCount; s++)
                                    SyncedItems.Remove((entityIds[i], s));
                            }
                        }
                    }
                    return true;

                default:
                    LogBadPacket($"ignored unknown message id {messageId}");
                    return false;
            }
        }
        catch (Exception e)
        {
            LogBadPacket($"failed to process message {messageId}: {e.Message}");
            return false;
        }
    }

    /// <summary>A decoded frame into the sync owner's native entries. Without kiln.visuals v2 here (an older native core
    /// beside this managed one) colours are dropped: a KEEP entry clears the slot, an ITEM entry keeps its item.</summary>
    private static void ApplySyncedBatch(ulong syncOwner, List<VisualsNative.OverrideEntry> entries, List<VisualsNative.ColorsData>? colors)
    {
        // Joined games deliver frames, disconnects and both pumps on the client main thread. Track the server's
        // entries before drawing: the very first delta can turn into NONE here while we wait for its item.
        lock (StateLock)
        {
            if (_host.InGame && _syncClientSession == 0) _syncClientSession = _host.ClientWorldSession;
            for (var i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (e.Mode != VisualsNative.ModeNone) SyncedClientEntities.Add(e.EntityId);
                if (e.Mode == VisualsNative.ModeItem)
                {
                    var missing = StandInItems.Has(e.ItemId);
                    SyncedItems[(e.EntityId, e.Slot)] = (e, colors is null ? default : colors[i], missing);
                    if (missing) entries[i] = WithoutStandIn(e);
                }
                else SyncedItems.Remove((e.EntityId, e.Slot));
            }
        }
        DrawSyncedBatch(syncOwner, entries, colors);
    }

    /// <summary>An item this client only has a stand-in for (of a world of its own) is not drawn: the entity keeps what it has
    /// there, a hair or beard with the entry's colour.</summary>
    private static VisualsNative.OverrideEntry WithoutStandIn(VisualsNative.OverrideEntry e)
    {
        var tint = VisualsNative.IsBodyStyleSlot(e.Slot) && (e.Flags & VisualsNative.FlagColors) != 0;
        e.Mode = tint ? VisualsNative.ModeKeep : VisualsNative.ModeNone;
        e.Flags = tint ? VisualsNative.FlagColors : 0;
        e.ItemId = e.DyeItemId = 0;
        return e;
    }

    private static void DrawSyncedBatch(ulong syncOwner, List<VisualsNative.OverrideEntry> entries, List<VisualsNative.ColorsData>? colors)
    {
        if (colors is null)
        {
            _host.NativeSetBatch(syncOwner, CollectionsMarshal.AsSpan(entries), default);
            return;
        }
        if (_host.NativeColors)
        {
            _host.NativeSetBatch(syncOwner, CollectionsMarshal.AsSpan(entries), CollectionsMarshal.AsSpan(colors));
            return;
        }
        var plain = new VisualsNative.OverrideEntry[entries.Count];
        for (var i = 0; i < plain.Length; i++)
        {
            var e = entries[i];
            e.Flags &= ~VisualsNative.FlagColors;
            if (e.Mode == VisualsNative.ModeKeep)
            {
                e.Mode = VisualsNative.ModeNone;
                e.DyeItemId = 0;
                e.Flags = 0;
            }
            plain[i] = e;
        }
        _host.NativeSetBatch(syncOwner, plain, default);
    }

    private static ulong EnsureSyncOwner()
    {
        var owner = Volatile.Read(ref _syncOwner);
        if (owner != 0) return owner;
        lock (StateLock)
        {
            if (_syncOwner != 0) return _syncOwner;
            _syncOwner = _host.CreateSyncOwner();
            return _syncOwner;
        }
    }

    private static void LogBadPacket(string detail)
    {
        if (Interlocked.Increment(ref _badPacketLogs) <= MaxBadPacketLogs)
            _host.Log(LogLevel.Warn, $"kiln:visuals: {detail}");
    }

    // ---- Lifecycle Cleanup (PlayerLeave, Entity Despawn, Client Disconnect/World Transition, Mod Unload) ----

    private static void OnPlayerLeft(PlayerLeftEvent e)
    {
        MarkVisualBoundary(ReplNetNative.TrackDestroyed, e.Player.Entity.Value);
        PurgeEntity(e.Player.Entity);
        PurgeGlowEntity(e.Player.Entity);
        VisualsOverlayRuntime.Purge(e.Player.Entity);
        InvisibleOutlines.Purge(e.Player.Entity);
        PlayerModels.Purge(e.Player.Entity);
    }

    internal static void PurgeEntity(EntityId entity)
    {
        if (entity.IsNone) return;
        PurgeEntities([entity.Value], broadcast: true);
    }

    private static void PurgeEntities(List<uint> entityIds, bool broadcast)
    {
        if (entityIds.Count == 0) return;

        List<(ulong Owner, uint EntityId)>? nativeClears = null;
        List<(EntityId Entity, VisualSlot Slot)>? changedEvents = null;
        List<uint>? actuallyPurged = null;

        lock (StateLock)
        {
            for (var i = 0; i < entityIds.Count; i++)
            {
                var entityId = entityIds[i];
                if (!ServerEntities.TryGetValue(entityId, out var es)) continue;

                actuallyPurged ??= new List<uint>(entityIds.Count);
                actuallyPurged.Add(entityId);

                HashSet<ulong>? entityOwners = null;
                for (var s = 0; s < ManagedSlotCount; s++)
                {
                    if (es.Slots[s].Active)
                    {
                        changedEvents ??= new List<(EntityId, VisualSlot)>();
                        changedEvents.Add((new EntityId(entityId), (VisualSlot)s));
                    }
                    var key = (entityId, s);
                    if (SlotOwners.Remove(key, out var byOwner))
                    {
                        foreach (var owner in byOwner.Keys)
                        {
                            entityOwners ??= [];
                            entityOwners.Add(owner);
                            if (OwnerSlots.TryGetValue(owner, out var set))
                            {
                                set.Remove(key);
                                if (set.Count == 0) OwnerSlots.Remove(owner);
                            }
                        }
                    }
                }
                ServerEntities.Remove(entityId);

                if (entityOwners is not null)
                {
                    nativeClears ??= [];
                    foreach (var owner in entityOwners)
                        nativeClears.Add((owner, entityId));
                }
            }
        }

        if (nativeClears is not null && _host.NativeAvailable)
        {
            foreach (var (owner, entityId) in nativeClears)
                _host.NativeClearEntity(owner, entityId, VisualsNative.FlagNone);
        }
        if (actuallyPurged is { Count: > 0 })
        {
            VisualsItemColors.Forget(actuallyPurged);
            SlotLooksRuntime.Forget(actuallyPurged);
        }

        if (broadcast && actuallyPurged is { Count: > 0 })
            BroadcastClearEntities(CollectionsMarshal.AsSpan(actuallyPurged));

        RaiseEffectiveChanged(changedEvents);
    }

    internal static void OnServerTick(in TickInfo _) => ServerPump();

    private static void OnServiceTick(in TickInfo _)
    {
        ServerPump();
        if (!_host.IsClient || _host.IsHosting)
        {
            if (Game.IsTickThread)
            {
                GliderSlots.Pump();
                CloakSlots.Pump();
            }
            VisualsItemColors.Pump(_host.ServerWorldSession);
            SlotLooksRuntime.Pump(_host.ServerWorldSession);
            HeldTints.Send();
        }
        // A joined client sees session zero. Retire a previous host even if the stop event was unavailable.
        AppearanceRuntime.Pump(_host.ServerWorldSession);
        if (_host.IsClient || HasClientTrackingState())
            ClientPump();
        CharacterEditorParts.StartIfWanted();
    }

    private static bool HasClientTrackingState()
    {
        lock (StateLock)
            return PreviewOwnerMasks.Count > 0 || PendingPreviews.Count > 0 || PendingCloaks.Count > 0 || SyncedClientEntities.Count > 0 ||
                   HasAttachmentClientStateLocked() || HasGlowClientStateLocked() || HasModelColorsClientStateLocked() ||
                   VisualsOverlayRuntime.HasClientState();
    }

    internal static void ServerPump()
    {
        var serverSession = _host.ServerWorldSession;
        List<uint>? allOnSessionReset = null;
        List<uint>? despawned = null;

        lock (StateLock)
        {
            if (serverSession != _lastServerWorldSession)
            {
                if (_lastServerWorldSession != 0)
                {
                    OnAttachmentWorldResetLocked();
                    if (ServerEntities.Count > 0)
                        allOnSessionReset = [.. ServerEntities.Keys];
                }
                _lastServerWorldSession = serverSession;
            }
        }

        PumpAttachments();
        PumpGlows();
        VisualsOverlayRuntime.ServerPump();
        InvisibleOutlines.Pump(serverSession);
        PlayerModels.Pump(serverSession);
        PumpModelColors();
        if (allOnSessionReset is null && serverSession != 0 && !JoinedClient)
            FollowServerGear();

        lock (StateLock)
        {
            if (allOnSessionReset is null)
            {
                if (ServerEntities.Count == 0) return;
                if (_host.IsClient && !_host.IsHosting) return;
                _despawnPollCounter++;
                if (_despawnPollCounter % DespawnCheckIntervalSteps != 0 || !_host.WorldAvailable)
                    return;

                foreach (var (entityId, es) in ServerEntities)
                {
                    if (_host.WorldExists(new EntityId(entityId)))
                    {
                        // something has the id: the entity the overrides were set on, unless its incarnation is another
                        // (one spawned since the last look would get them, and every client with it)
                        var generation = _host.Generation(new EntityId(entityId));
                        if (es.SeenAlive && es.Generation != 0 && generation != 0 && generation != es.Generation)
                        {
                            despawned ??= [];
                            despawned.Add(entityId);
                            continue;
                        }
                        es.SeenAlive = true;
                        if (es.Generation == 0) es.Generation = generation;
                    }
                    else if (es.SeenAlive)
                    {
                        despawned ??= [];
                        despawned.Add(entityId);
                    }
                }
            }
        }

        if (allOnSessionReset is not null)
            PurgeEntities(allOnSessionReset, broadcast: false);
        else if (despawned is not null)
            PurgeEntities(despawned, broadcast: true);
    }

    internal static void OnServerStopping()
    {
        CreatureModelSync.ServerStopping();
        PropModelSync.Sync.ServerStopping();
        List<uint>? all = null;
        lock (StateLock)
        {
            StopAttachmentsLocked();
            if (ServerEntities.Count > 0)
                all = [.. ServerEntities.Keys];
        }
        if (all is not null)
            PurgeEntities(all, broadcast: false);
        OnGlowServerStopping();
        VisualsOverlayRuntime.OnServerStopping();
        InvisibleOutlines.StopServer();
        CharacterEditorOpenNet.OnServerStopping();
        PlayerModels.StopServer();
        HeldTints.Stop();
        OnModelColorsServerStopping();
        // A host can join a remote world next, with no more server ticks to retire its physics rows.
        AppearanceRuntime.Pump(0);
    }

    private static void OnNetPeerLeft(NetPeerLeftEvent e)
    {
        CharacterEditorOpenNet.OnPeerLeft(e.Peer);
        if (!e.Peer.IsServer && !e.Peer.Player.IsNone)
        {
            PurgeEntity(e.Peer.Player);
            PurgeGlowEntity(e.Peer.Player);
            VisualsOverlayRuntime.Purge(e.Peer.Player);
            InvisibleOutlines.Purge(e.Peer.Player);
            PlayerModels.Purge(e.Peer.Player);
        }
    }

    private static void OnNetworkDisconnected(NetPeer _) => OnClientDisconnected();

    internal static void OnClientDisconnected()
    {
        CharacterEditorDraftNet.OnClientDisconnected();
        CharacterEditorOpening.OnClientDisconnected();
        lock (StateLock) ResetAttachmentClientLocked();
        ClearClientSyncedOverrides();
        ClearAllClientLocalPreviews();
        OnGlowClientDisconnected();
        VisualsOverlayRuntime.OnClientDisconnected();
        InvisibleOutlines.Disconnect();
        PlayerModels.Disconnect();
        HeldTints.Disconnect();
        OnModelColorsClientDisconnected();
    }

    private static void OnClientTick(in TickInfo _) => ClientPump();

    internal static void ClientPump()
    {
        PumpLocalVisuals();
        PumpGlowClient();
        VisualsOverlayRuntime.ClientPump();
        InvisibleOutlines.ClientPump();
        HeldTints.ClientPump();
        PumpModelColorsClient();
        PumpCloakPreviews();
        lock (StateLock)
        {
            PumpAttachmentClientLocked();
            if (PreviewOwnerMasks.Count == 0 && PendingPreviews.Count == 0 && SyncedClientEntities.Count == 0)
                return;
        }

        var inGame = _host.InGame;
        var session = _host.ClientWorldSession;
        var local = _host.LocalPlayer;
        var hosting = _host.IsHosting;

        var clearSynced = false;

        lock (StateLock)
        {
            if (PreviewOwnerMasks.Count > 0 || PendingPreviews.Count > 0)
                _ = SyncPreviewSessionWithValuesLocked(inGame, session, local);

            if (SyncedClientEntities.Count > 0)
            {
                if (hosting) clearSynced = true;  // the sync owner belongs solely to the previous remote server
                else if (_syncClientSession == 0 && inGame && session != 0)
                    _syncClientSession = session;
                else if (_syncClientSession != 0 && (!inGame || (session != 0 && session != _syncClientSession)))
                    clearSynced = true;
            }
        }

        if (clearSynced) ClearClientSyncedOverrides();
        else if (!hosting) FollowStandIns();
    }

    /// <summary>Reapply only items that changed between missing and present. A native write, even of the
    /// same item, rebuilds the table for every character and refreshes the editor figure.</summary>
    private static void FollowStandIns()
    {
        var version = StandInItems.Version;
        if (version == _syncedStandIns) return;
        List<VisualsNative.OverrideEntry>? entries = null;
        List<VisualsNative.ColorsData>? colors = null;
        ulong syncOwner;
        lock (StateLock)
        {
            _syncedStandIns = version;
            syncOwner = _syncOwner;
            foreach (var (entry, color, missing) in SyncedItems.Values)
            {
                if (StandInItems.Has(entry.ItemId) == missing) continue;
                (entries ??= []).Add(entry);
                (colors ??= []).Add(color);
            }
        }
        if (entries is not null && syncOwner != 0 && _host.NativeAvailable) ApplySyncedBatch(syncOwner, entries, colors);
    }

    private static void ClearClientSyncedOverrides()
    {
        ulong syncOwner;
        lock (StateLock)
        {
            SyncedClientEntities.Clear();
            SyncedItems.Clear();
            _syncClientSession = 0;
            syncOwner = _syncOwner;
        }
        if (syncOwner != 0 && _host.NativeAvailable)
            _host.NativeClearOwner(syncOwner);
    }

    private static void ClearAllClientLocalPreviews()
    {
        lock (StateLock)
            ClearAllClientLocalPreviewsLocked();
    }

    private static void ClearAllClientLocalPreviewsLocked()
    {
        PendingPreviews.Clear();
        PendingCloaks.Clear();
        var previewEntity = _previewEntityId;
        List<ulong>? owners = null;
        if (PreviewOwnerMasks.Count > 0)
            owners = [.. PreviewOwnerMasks.Keys];
        PreviewOwnerMasks.Clear();
        _previewEntityId = 0;
        _previewClientSession = 0;
        if (owners is not null && previewEntity != 0 && _host.NativeAvailable)
        {
            foreach (var owner in owners)
                _host.NativeClearEntity(owner, previewEntity, VisualsNative.FlagLocalPreview);
        }
    }

    /// <summary>The mod's cleanup at its unload, subscribed once. False for a mod that is already gone (nothing is kept for
    /// it, and the caller backs out): a cleanup subscribed on it would never run, and the set would hold it for good.</summary>
    private static bool WatchMod(ModContext? mod)
    {
        if (mod is null) return true;
        lock (StateLock)
        {
            if (WatchedMods.Contains(mod)) return true;
            if (!mod.TryOnRetiring(() => OnModUnloaded(mod))) return false;
            WatchedMods.Add(mod);
            return true;
        }
    }

    /// <summary>A late call since 1.0 (code of a mod that unloaded, and Kiln running the retired instance's code as it
    /// unloads): asked after every check 0.2.0-dev.33.23 made, it does nothing and is logged once. Kiln's own entries pass no
    /// mod and are never late, whatever thread they run on.</summary>
    private static bool Unloaded(string api, ModContext? mod) => mod is not null && ModContext.LateCall(api, mod);

    internal static void OnModUnloaded(ModContext mod)
    {
        lock (StateLock)
        {
            WatchedMods.Remove(mod);
            _effectiveChanged = Array.FindAll(_effectiveChanged, h => !ReferenceEquals(h.Mod, mod));
            OnGlowModUnloadedLocked(mod);
        }
        OnOwnerUnloaded(mod.Owner);
    }

    internal static void OnOwnerUnloaded(ulong owner)
    {
        if (owner == 0) return;
        OnGlowOwnerUnloaded(owner);
        OnModelColorsOwnerUnloaded(owner);
        CharacterEditorRuntime.SyncVisualsLocalPreviewClearOwner(owner);
        lock (StateLock)
            OnAttachmentOwnerRetiredLocked(owner);

        if (_host.NativeAvailable)
            _host.NativeClearOwner(owner);

        List<(EntityId Entity, VisualSlot Slot)>? changedEvents = null;
        List<VisualsWireChange>? deltas = null;
        List<uint>? emptiedEntities = null;

        lock (StateLock)
        {
            PendingCloaks.Remove(owner);
            RemovePendingPreviewsForOwnerLocked(owner);
            if (PreviewOwnerMasks.Remove(owner) && PreviewOwnerMasks.Count == 0)
            {
                _previewEntityId = 0;
                if (PendingPreviews.Count == 0) _previewClientSession = 0;
            }
            else if (PreviewOwnerMasks.Count == 0 && PendingPreviews.Count == 0)
            {
                _previewClientSession = 0;
            }

            if (OwnerSlots.Remove(owner, out var owned) && owned.Count > 0)
            {
                // Track which entities existed before recomputing so we know which emptied completely.
                var touchedEntities = new HashSet<uint>();
                var affected = new List<(uint EntityId, int Slot)>(owned.Count);
                foreach (var key in owned)
                {
                    if (SlotOwners.TryGetValue(key, out var byOwner))
                    {
                        byOwner.Remove(owner);
                        if (byOwner.Count == 0) SlotOwners.Remove(key);
                    }
                    affected.Add(key);
                    if (ServerEntities.ContainsKey(key.EntityId))
                        touchedEntities.Add(key.EntityId);
                }

                // Recompute each affected (entity, slot) and gather changes.
                var pendingDeltas = new List<VisualsWireChange>(affected.Count);
                for (var i = 0; i < affected.Count; i++)
                {
                    var (entityId, slot) = affected[i];
                    var before = ServerEntities.TryGetValue(entityId, out var es) ? es.Slots[slot] : default;
                    var after = RecomputeSlotWinnerLocked(entityId, slot, out _);
                    if (!before.SameEffective(in after))
                    {
                        changedEvents ??= new List<(EntityId, VisualSlot)>();
                        changedEvents.Add((new EntityId(entityId), (VisualSlot)slot));
                    }
                    if (!before.SameWire(in after))
                        pendingDeltas.Add(ToWireChange(entityId, (byte)slot, in after));
                }

                foreach (var entityId in touchedEntities)
                {
                    if (!ServerEntities.ContainsKey(entityId))
                    {
                        emptiedEntities ??= [];
                        emptiedEntities.Add(entityId);
                    }
                }

                if (pendingDeltas.Count > 0)
                {
                    if (emptiedEntities is null)
                    {
                        deltas = pendingDeltas;
                    }
                    else
                    {
                        var emptiedSet = new HashSet<uint>(emptiedEntities);
                        deltas = new List<VisualsWireChange>(pendingDeltas.Count);
                        for (var i = 0; i < pendingDeltas.Count; i++)
                        {
                            if (!emptiedSet.Contains(pendingDeltas[i].EntityId))
                                deltas.Add(pendingDeltas[i]);
                        }
                    }
                }
            }
        }

        if (emptiedEntities is { Count: > 0 })
            BroadcastClearEntities(CollectionsMarshal.AsSpan(emptiedEntities));
        if (deltas is { Count: > 0 })
            BroadcastDeltas(deltas);

        RaiseEffectiveChanged(changedEvents);
    }

    // ---- Helpers ----

    private static bool MissingGear(in VisualsNative.OverrideEntry e) =>
        e.Slot is (uint)VisualSlot.Glider or (uint)VisualSlot.Cloak && e.Mode == VisualsNative.ModeItem && StandInItems.Has(e.ItemId);

    // Direct mod overrides can outlive a definition. Keep the owner's request and priority, but
    // only send drawable winners. Never restore a request after a clear, unload or entity reuse.
    private static void FollowServerGear()
    {
        var version = StandInItems.Version;
        if (version == _serverStandIns) return;
        List<(uint EntityId, int Slot)>? changes = null;
        lock (StateLock)
        {
            _serverStandIns = version;
            foreach (var (key, owners) in SlotOwners)
            {
                if (key.Slot is not (CloakIndex or (int)VisualSlot.Glider)) continue;
                foreach (var val in owners.Values)
                {
                    if (val.Mode != VisualsNative.ModeItem || val.Missing == StandInItems.Has(val.ItemId)) continue;
                    (changes ??= []).Add(key);
                    break;
                }
            }
        }
        if (changes is null) return;
        foreach (var (id, slot) in changes)
        {
            var entity = new EntityId(id);
            if (PurgeReplacedOverride(entity)) continue;
            List<(ulong Owner, ServerEntryVal Val)> stale = [];
            lock (StateLock)
            {
                if (!SlotOwners.TryGetValue((id, slot), out var owners)) continue;
                foreach (var (owner, val) in owners)
                    if (val.Mode == VisualsNative.ModeItem && val.Missing != StandInItems.Has(val.ItemId)) stale.Add((owner, val));
            }
            // Native first and outside the lock, like Set and Clear: it may take a hook off and wait for a call that is
            // still in it. An owner that is going away is refused there.
            if (slot == (int)VisualSlot.Glider)
            {
                for (var i = stale.Count - 1; i >= 0; i--)
                {
                    var val = stale[i].Val;
                    var raw = new VisualsNative.OverrideEntry
                    {
                        Size = (uint)sizeof(VisualsNative.OverrideEntry), EntityId = id, Slot = (uint)slot,
                        Mode = val.Mode, ItemId = val.ItemId, DyeItemId = val.DyeItemId, Priority = val.Priority,
                        Flags = val.SyncFlags | (val.BaseLayer ? VisualsNative.FlagBaseLayer : 0),
                    };
                    if (!val.Missing) raw = WithoutStandIn(raw);
                    if (_host.NativeSet(stale[i].Owner, in raw, val.Colors) == VisualsNative.Ok) continue;
                    _serverStandIns = unchecked(version - 1); // retry on the next tick
                    stale.RemoveAt(i);
                }
            }
            EffectiveSlot before, after;
            lock (StateLock)
            {
                if (!SlotOwners.TryGetValue((id, slot), out var owners)) continue;
                before = ServerEntities[id].Slots[slot];
                foreach (var (owner, val) in stale)
                    if (owners.TryGetValue(owner, out var now) && now == val) owners[owner] = val with { Missing = !val.Missing };
                after = RecomputeSlotWinnerLocked(id, slot, out _);
            }
            if (!before.SameWire(in after)) BroadcastDeltas([ToWireChange(id, (byte)slot, in after)]);
            if (!before.SameEffective(in after)) RaiseEffectiveChanged([(entity, (VisualSlot)slot)]);
        }
    }

    private static void ApplyServerEntryLocked(ulong owner, in VisualsNative.OverrideEntry ne, in VisualsNative.ColorsData colors,
        bool missing, out EffectiveSlot before, out EffectiveSlot after, out bool entityEmptied)
    {
        var slot = (int)ne.Slot;
        before = ServerEntities.TryGetValue(ne.EntityId, out var existing) ? existing.Slots[slot] : default;
        StoreRawServerEntryLocked(owner, in ne, in colors, missing);
        after = RecomputeSlotWinnerLocked(ne.EntityId, slot, out entityEmptied);
    }

    private static void StoreRawServerEntryLocked(ulong owner, in VisualsNative.OverrideEntry ne, in VisualsNative.ColorsData colors, bool missing)
    {
        var key = (ne.EntityId, (int)ne.Slot);
        if (ne.Mode == VisualsNative.ModeNone)
        {
            RemoveRawServerEntryLocked(owner, ne.EntityId, (int)ne.Slot);
            return;
        }

        var syncFlags = (byte)(ne.Flags & VisualsNative.SyncFlagsMaskV2);
        var hasColors = (ne.Flags & VisualsNative.FlagColors) != 0;
        var val = new ServerEntryVal((byte)ne.Mode, syncFlags, ne.ItemId, ne.DyeItemId, ne.Priority,
            (ne.Flags & VisualsNative.FlagBaseLayer) != 0, hasColors ? colors with { Reserved = 0 } : default, missing);
        if (!SlotOwners.TryGetValue(key, out var byOwner))
            SlotOwners[key] = byOwner = new Dictionary<ulong, ServerEntryVal>(2);
        byOwner[owner] = val;

        if (!OwnerSlots.TryGetValue(owner, out var owned))
            OwnerSlots[owner] = owned = [];
        owned.Add(key);
    }

    private static bool RemoveRawServerEntryLocked(ulong owner, uint entityId, int slot)
    {
        var key = (entityId, slot);
        var removed = false;
        if (SlotOwners.TryGetValue(key, out var byOwner))
        {
            removed = byOwner.Remove(owner);
            if (byOwner.Count == 0) SlotOwners.Remove(key);
        }
        if (OwnerSlots.TryGetValue(owner, out var owned))
        {
            owned.Remove(key);
            if (owned.Count == 0) OwnerSlots.Remove(owner);
        }
        return removed;
    }

    private static EffectiveSlot RecomputeSlotWinnerLocked(uint entityId, int slot, out bool entityEmptied)
    {
        entityEmptied = false;
        var key = (entityId, slot);
        EffectiveSlot winner = default;

        if (SlotOwners.TryGetValue(key, out var byOwner) && byOwner.Count > 0)
        {
            var hasBest = false;
            ulong bestOwner = 0;
            ServerEntryVal bestVal = default;
            // Hair and beard (since 0.2.0-dev.33.17) layer their style and colour apart, as native kiln.visuals does: the best
            // entry with an item or hiding gives the style, the best entry with colours the colour.
            // A cloak too: a mod can give the worn cloak other colours without naming it.
            var styleSlot = VisualsNative.IsBodyStyleSlot((uint)slot) || slot == CloakIndex;
            bool hasStyle = false, hasColor = false;
            ulong styleOwner = 0, colorOwner = 0;
            ServerEntryVal styleVal = default, colorVal = default;
            foreach (var (owner, val) in byOwner)
            {
                if (val.Missing) continue;
                if (!hasBest || WinsOver(owner, val.Priority, val.BaseLayer, bestOwner, bestVal.Priority, bestVal.BaseLayer))
                {
                    hasBest = true;
                    bestOwner = owner;
                    bestVal = val;
                }
                if (!styleSlot) continue;
                if (val.Mode is (byte)VisualsNative.ModeItem or (byte)VisualsNative.ModeHide &&
                    (!hasStyle || WinsOver(owner, val.Priority, val.BaseLayer, styleOwner, styleVal.Priority, styleVal.BaseLayer)))
                {
                    hasStyle = true;
                    styleOwner = owner;
                    styleVal = val;
                }
                if (val.Mode != VisualsNative.ModeHide && (val.SyncFlags & VisualsNative.FlagColors) != 0 &&
                    (!hasColor || WinsOver(owner, val.Priority, val.BaseLayer, colorOwner, colorVal.Priority, colorVal.BaseLayer)))
                {
                    hasColor = true;
                    colorOwner = owner;
                    colorVal = val;
                }
            }
            // a mod's own cloak doesn't take the colours of the one below it
            if (slot == CloakIndex && hasStyle && hasColor && colorOwner != styleOwner &&
                !WinsOver(colorOwner, colorVal.Priority, colorVal.BaseLayer, styleOwner, styleVal.Priority, styleVal.BaseLayer))
                hasColor = false;
            if (hasStyle)
            {
                (bestOwner, bestVal) = (styleOwner, styleVal);
                if (styleVal.Mode == VisualsNative.ModeItem)
                {
                    var flags = (byte)(styleVal.SyncFlags & ~VisualsNative.FlagColors);
                    bestVal = hasColor
                        ? styleVal with { SyncFlags = (byte)(flags | VisualsNative.FlagColors), Colors = colorVal.Colors }
                        : styleVal with { SyncFlags = flags, Colors = default };
                }
            }
            else if (hasColor)
            {
                (bestOwner, bestVal) = (colorOwner, colorVal);
            }
            if (hasBest)
            {
                winner = new EffectiveSlot(true, bestVal.Mode, bestVal.SyncFlags, bestVal.ItemId, bestVal.DyeItemId,
                    bestVal.Priority, bestOwner, bestVal.Colors);
            }
        }

        // A waiting item owns no visible bit. Keep the incarnation for purge and owner cleanup
        // even when the last visible slot is cleared before the item's definition arrives.
        if (winner.Active || SlotOwners.ContainsKey((entityId, CloakIndex)) ||
            SlotOwners.ContainsKey((entityId, (int)VisualSlot.Glider)))
        {
            if (!ServerEntities.TryGetValue(entityId, out var es))
            {
                var alive = _host.WorldAvailable && _host.WorldExists(new EntityId(entityId));
                es = new EntitySlots
                {
                    SeenAlive = alive,
                    Generation = alive ? _host.Generation(new EntityId(entityId)) : 0,
                };
                ServerEntities[entityId] = es;
            }
            es.Slots[slot] = winner;
            if (winner.Active) es.Mask |= 1u << slot;
            else es.Mask &= ~(1u << slot);
        }
        else if (ServerEntities.TryGetValue(entityId, out var es))
        {
            es.Slots[slot] = default;
            es.Mask &= ~(1u << slot);
            if (es.Mask == 0)
            {
                ServerEntities.Remove(entityId);
                entityEmptied = true;
            }
        }

        return winner;
    }

    private static VisualsWireChange ToWireChange(uint entityId, byte slot, in EffectiveSlot eff) =>
        eff.Active
            ? new VisualsWireChange(entityId, slot, eff.Mode, eff.SyncFlags, eff.ItemId, eff.DyeItemId, eff.Colors)
            : new VisualsWireChange(entityId, slot, (byte)VisualsNative.ModeNone, 0, 0, 0);

    private static readonly byte[] WireVersions =
        [VisualsWire.FormatVersion, VisualsWire.FormatVersionV2, VisualsWire.FormatVersionV3, VisualsWire.FormatVersionV4];

    private static void BroadcastDeltas(IReadOnlyList<VisualsWireChange> deltas)
    {
        for (var i = 0; i < deltas.Count; i++)
            if (deltas[i].Slot == CloakIndex)
            {
                deltas = [.. deltas.Where(static d => d.Slot != CloakIndex)];   // it goes with kiln:body-parts (DrawCloak)
                break;
            }
        if (deltas.Count == 0) return;
        foreach (var version in WireVersions)
        {
            if (!_host.HasReadyPeers(version)) continue;
            var chunks = VisualsWire.EncodeDeltaChunks(deltas, _host.MaxWireMessageBytes, version);
            for (var i = 0; i < chunks.Count; i++)
                _host.BroadcastToReadyNonHostPeers(version, VisualsWire.MsgDelta, chunks[i]);
        }
    }

    private static void BroadcastClearEntities(ReadOnlySpan<uint> entityIds)
    {
        if (entityIds.IsEmpty) return;
        foreach (var version in WireVersions)
        {
            if (!_host.HasReadyPeers(version)) continue;
            var chunks = VisualsWire.EncodeClearEntityChunks(entityIds, _host.MaxWireMessageBytes, version);
            for (var i = 0; i < chunks.Count; i++)
                _host.BroadcastToReadyNonHostPeers(version, VisualsWire.MsgClearEntity, chunks[i]);
        }
    }

    private static bool NeedsColors(in VisualsNative.OverrideEntry e) =>
        e.Slot != CloakIndex && ((e.Flags & VisualsNative.FlagColors) != 0 || e.Mode == VisualsNative.ModeKeep);

    private static void RequireColors() => VisualsCaps.Require(VisualsCaps.Colors);

    private static void RaiseEffectiveChanged(List<(EntityId Entity, VisualSlot Slot)>? changes)
    {
        if (changes is null || changes.Count == 0) return;
        for (var i = 0; i < changes.Count; i++)
            if (changes[i].Slot == VisualSlot.Cloak) DrawCloak(changes[i].Entity);
        SeenGearWatch.Hurry();
        ChangedHandler[] handlers;
        lock (StateLock) handlers = _effectiveChanged;
        if (handlers.Length == 0) return;

        var outer = ModAttribution.Capture();
        try
        {
            for (var c = 0; c < changes.Count; c++)
            {
                var (entity, slot) = changes[c];
                for (var h = 0; h < handlers.Length; h++)
                {
                    var sub = handlers[h];
                    if (sub.Mod is { Alive: false }) continue;
                    using var admission = ModAttribution.Admit(sub.Mod);
                    if (admission.Refused) continue;
                    outer.SwitchTo(sub.Mod);
                    try
                    {
                        sub.Fn(entity, slot);
                    }
                    catch (Exception e)
                    {
                        try
                        {
                            if (sub.Mod is not null)
                                sub.Mod.Log.Error(e, $"Visuals.EffectiveChanged handler {sub.Fn.Method.DeclaringType?.Name}.{sub.Fn.Method.Name} threw");
                            else
                                _host.Log(LogLevel.Error, $"Visuals.EffectiveChanged handler threw: {e.Message}");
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

    internal static void RequireServerTick(string api)
    {
        if (TickThreadCheckOverride is { } check)
        {
            if (!check())
                throw new InvalidOperationException($"{api} must be called on the tick thread (use Scheduler.Post)");
        }
        else
        {
            Services.RequireTickThread(api);
        }

        if (_host.IsClient && !_host.IsHosting)
            throw new InvalidOperationException($"{api} is server-only and cannot be called on a joined client or without a hosted server world");
    }

    private static void RequireClientSide(string api)
    {
        if (_host.IsDedicatedServer)
            throw new InvalidOperationException($"{api} is client-only and cannot be called on a dedicated server");
    }

    private static ulong RequireOwner(string api, Assembly? callerAssembly, out ModContext? mod)
    {
        if (CallerOwnerOverride is { } getOwner)
        {
            mod = ModContext.CurrentMod;
            var testOwner = getOwner();
            if (testOwner == 0)
                throw new InvalidOperationException($"{api}: call it from mod code (a visual override belongs to a mod)");
            return testOwner;
        }

        mod = ModContext.CurrentMod ?? (callerAssembly is not null ? ModAttribution.Calling(api, callerAssembly) : null);
        var owner = mod?.Owner ?? 0;
        if (owner == 0)
            throw new InvalidOperationException($"{api}: call it from mod code (a visual override belongs to a mod)");
        return owner;
    }

    /// <summary>The capability an entry of <paramref name="mode"/> on <paramref name="slot"/> needs beyond colours: gliders
    /// theirs, a cloak none (each client draws it if it can), equipment slots visuals.equipment, a hair or beard item or hiding visuals.body, the 13 humanoid body-part slots
    /// visuals.body_parts; null for body colours (only <see cref="VisualsCaps.Colors"/>, checked apart).</summary>
    private static string? SlotCapability(VisualSlot slot, uint mode)
    {
        var s = (uint)slot;
        if (slot == VisualSlot.Glider) return VisualsCaps.Glider;
        if (slot == VisualSlot.Cloak || VisualsNative.IsBodyColorSlot(s)) return null;
        if (VisualsNative.IsBodyStyleSlot(s))
            return mode is VisualsNative.ModeItem or VisualsNative.ModeHide ? VisualsCaps.Body : null;
        if (VisualsNative.IsBodyPartSlot(s)) return VisualsCaps.BodyParts;
        return VisualsCaps.Equipment;
    }

    private static void RequireSlotCapability(VisualSlot slot, uint mode = VisualsNative.ModeItem)
    {
        if (SlotCapability(slot, mode) is { } cap) VisualsCaps.Require(cap);
    }

    /// <summary>What a batch's entries need (<see cref="SlotCapability"/>), and the slot an "unavailable" answer is
    /// reported for.</summary>
    private struct SlotNeeds
    {
        private bool _equipment, _glider, _body, _bodyParts, _bodyColors;

        public readonly bool Any => _equipment || _glider || _body || _bodyParts || _bodyColors;

        public void Add(VisualSlot slot, uint mode)
        {
            switch (SlotCapability(slot, mode))
            {
                case VisualsCaps.Glider: _glider = true; break;
                case VisualsCaps.Equipment: _equipment = true; break;
                case VisualsCaps.Body: _body = true; break;
                case VisualsCaps.BodyParts: _bodyParts = true; break;
                default: _bodyColors = true; break;
            }
        }

        public readonly void Require()
        {
            if (_equipment) VisualsCaps.Require(VisualsCaps.Equipment);
            if (_glider) VisualsCaps.Require(VisualsCaps.Glider);
            if (_body) VisualsCaps.Require(VisualsCaps.Body);
            if (_bodyParts) VisualsCaps.Require(VisualsCaps.BodyParts);
        }

        public readonly VisualSlot ReportSlot =>
            _equipment ? VisualSlot.Head : _glider ? VisualSlot.Glider : _body ? VisualSlot.Hair : _bodyParts ? VisualSlot.BodyHead : VisualSlot.Skin;
    }

    private static void CheckNativeResult(int rc, VisualSlot slot, string api)
    {
        if (rc == VisualsNative.Ok) return;
        switch (rc)
        {
            case VisualsNative.ErrRevoked:
                throw new InvalidOperationException("the mod is unloading");
            case VisualsNative.ErrUnavailable:
                var cap = SlotCapability(slot, VisualsNative.ModeItem) ?? VisualsCaps.Colors;
                throw VisualsCaps.Off(cap, "kiln.visuals answered that the requested visual hook is unavailable");
            case VisualsNative.ErrInvalidArgument:
                throw new ArgumentException($"{api}: kiln.visuals rejected the override entry as invalid");
            default:
                throw new InvalidOperationException($"{api}: kiln.visuals failed ({rc})");
        }
    }
}
