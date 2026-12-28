// SPDX-License-Identifier: MIT
// Runtime tests for Kiln.Visuals: priority layering, tie-break, EffectiveChanged filtering, local preview precedence,
// kiln:visuals v1 snapshot/delta/clear sync, host-skip, player leave / entity despawn, and mod unload fallback.
using Kiln;
using Xunit;

namespace VisualsTests;

[CollectionDefinition("VisualsRuntime", DisableParallelization = true)]
public sealed class VisualsRuntimeCollection : ICollectionFixture<PlainBackend>;

/// <summary>The backend these tests run on, taken before the first test. The test kit puts its own in as soon as the runtime
/// prepares code that names a harness, so a test class with a harness cannot read it itself; it gives this one back.</summary>
public sealed class PlainBackend
{
    private readonly IKilnBackend _backend = Backend.Current;

    internal void Restore() => Backend.Current = _backend;
}

[Collection("VisualsRuntime")]
public sealed class VisualsRuntimeTests : IDisposable
{
    [Fact]
    public void A_waiting_cloak_preview_cannot_follow_the_player_to_another_world()
    {
        _host.IsClient = true;
        _currentOwner = 100;
        _host.LocalPlayer = EntityId.None;
        var write = BodyPlacesClient.Write;
        BodyPlacesClient.Write = (_, _) => { };
        try
        {
            Visuals.SetLocalPreview(VisualOverride.Hide(VisualSlot.Cloak));
            _host.ClientWorldSession++;
            _host.LocalPlayer = new(10);
            VisualsRuntime.ClientPump();
            Assert.False(BodyPlacesClient.TriedAt(10, CloakSlots.Number, out _));
        }
        finally
        {
            BodyPlacesClient.Reset();
            BodyPlacesClient.Write = write;
        }
    }

    /// <summary>In-memory faithful mirror of native kiln.visuals Store + captured network frames.</summary>
    internal sealed class MockVisualsHost : IVisualsHost
    {
        private readonly record struct RawKey(ulong Owner, uint EntityId, uint Slot, bool LocalPreview);

        private readonly Dictionary<RawKey, VisualsNative.OverrideEntry> _entries = new();
        private readonly Dictionary<RawKey, VisualsNative.ColorsData> _colors = new();
        private readonly HashSet<ulong> _revoked = [];
        private ulong _nextSyncOwner = 9000;

        public bool NativeAvailable { get; set; } = true;
        public bool EquipmentAvailable { get; set; } = true;
        public bool GliderAvailable { get; set; } = true;
        public bool SyncAvailable { get; set; } = true;
        public bool ColorsAvailable { get; set; } = true;
        public bool NativeColors { get; set; } = true;

        public bool IsHosting { get; set; }
        public bool IsClient { get; set; }
        public bool IsDedicatedServer { get; set; }
        public bool InGame { get; set; } = true;
        public EntityId LocalPlayer { get; set; } = new(10);
        public uint ClientWorldSession { get; set; } = 1;
        public uint ServerWorldSession { get; set; } = 1;
        public bool WorldAvailable { get; set; } = true;
        public HashSet<uint> AliveEntities { get; } = [10, 20, 30];
        public int MaxWireMessageBytes { get; set; } = VisualsWire.MaxMessageBytes;

        public List<(object Peer, ushort MessageId, byte[] Body)> PeerMessages { get; } = [];
        public List<byte> PeerMessageVersions { get; } = [];
        /// <summary>Format 1 frames (kiln:visuals peers).</summary>
        public List<(ushort MessageId, byte[] Body)> BroadcastMessages { get; } = [];
        /// <summary>Format 2 frames (kiln:visuals2 peers).</summary>
        public List<(ushort MessageId, byte[] Body)> BroadcastMessagesV2 { get; } = [];
        /// <summary>Format 3 frames (kiln:visuals3 peers: body slots).</summary>
        public List<(ushort MessageId, byte[] Body)> BroadcastMessagesV3 { get; } = [];
        /// <summary>Format 4 frames (kiln:visuals4 peers: 13 extra body-part slots).</summary>
        public List<(ushort MessageId, byte[] Body)> BroadcastMessagesV4 { get; } = [];
        public Dictionary<object, byte> PeerVersions { get; } = new();
        public bool V1Peers { get; set; } = true;
        public bool V2Peers { get; set; } = true;
        public bool V3Peers { get; set; }
        public bool V4Peers { get; set; }
        public bool BodyAvailable { get; set; } = true;
        public bool BodyPartsAvailable { get; set; } = true;
        public List<string> Logs { get; } = [];

        public int EntryCount => _entries.Count;
        public bool WorldExists(EntityId entity) => AliveEntities.Contains(entity.Value);
        public Dictionary<uint, uint> Generations { get; } = [];
        public uint Generation(EntityId entity) => AliveEntities.Contains(entity.Value) ? Generations.GetValueOrDefault(entity.Value) : 0;
        public ulong CreateSyncOwner() => _nextSyncOwner++;
        public byte PeerWireVersion(object peer) => PeerVersions.TryGetValue(peer, out var v) ? v : VisualsWire.FormatVersion;
        public bool HasReadyPeers(byte wireVersion) => wireVersion switch
        {
            VisualsWire.FormatVersionV4 => V4Peers,
            VisualsWire.FormatVersionV3 => V3Peers,
            VisualsWire.FormatVersionV2 => V2Peers,
            _ => V1Peers,
        };
        public void SendToPeer(object peer, byte wireVersion, ushort messageId, ReadOnlySpan<byte> body)
        {
            PeerMessages.Add((peer, messageId, body.ToArray()));
            PeerMessageVersions.Add(wireVersion);
        }
        public void BroadcastToReadyNonHostPeers(byte wireVersion, ushort messageId, ReadOnlySpan<byte> body) =>
            (wireVersion switch
            {
                VisualsWire.FormatVersionV4 => BroadcastMessagesV4,
                VisualsWire.FormatVersionV3 => BroadcastMessagesV3,
                VisualsWire.FormatVersionV2 => BroadcastMessagesV2,
                _ => BroadcastMessages,
            }).Add((messageId, body.ToArray()));
        public void Log(LogLevel level, string text) => Logs.Add($"{level}: {text}");

        private static bool WinsOver(ulong ownerA, in VisualsNative.OverrideEntry a, ulong ownerB, in VisualsNative.OverrideEntry b)
        {
            var ap = (a.Flags & VisualsNative.FlagLocalPreview) != 0;
            var bp = (b.Flags & VisualsNative.FlagLocalPreview) != 0;
            if (ap != bp) return ap;
            var abase = (a.Flags & VisualsNative.FlagBaseLayer) != 0;
            var bbase = (b.Flags & VisualsNative.FlagBaseLayer) != 0;
            if (abase != bbase) return bbase;
            if (a.Priority != b.Priority) return a.Priority > b.Priority;
            return ownerA > ownerB;
        }

        /// <summary>Calls that carried colours (set_ex / set_batch_ex).</summary>
        public int ExCalls { get; private set; }
        public bool FailSet { get; set; }

        public int NativeSet(ulong owner, in VisualsNative.OverrideEntry entry, in VisualsNative.ColorsData colors)
        {
            if (FailSet) throw new KeyNotFoundException("test row unavailable");
            if (!NativeAvailable) return VisualsNative.ErrUnavailable;
            if (_revoked.Contains(owner)) return VisualsNative.ErrRevoked;
            var needsEx = (entry.Flags & VisualsNative.FlagColors) != 0 || entry.Mode == VisualsNative.ModeKeep;
            if (needsEx && !NativeColors) return VisualsNative.ErrUnavailable;
            if (needsEx) ExCalls++;
            var local = (entry.Flags & VisualsNative.FlagLocalPreview) != 0;
            var key = new RawKey(owner, entry.EntityId, entry.Slot, local);
            if (entry.Mode == VisualsNative.ModeNone)
            {
                _entries.Remove(key);
                _colors.Remove(key);
            }
            else
            {
                _entries[key] = entry;
                if ((entry.Flags & VisualsNative.FlagColors) != 0) _colors[key] = colors;
                else _colors.Remove(key);
            }
            return VisualsNative.Ok;
        }

        public int NativeSetBatch(ulong owner, ReadOnlySpan<VisualsNative.OverrideEntry> entries, ReadOnlySpan<VisualsNative.ColorsData> colors)
        {
            if (!NativeAvailable) return VisualsNative.ErrUnavailable;
            if (_revoked.Contains(owner)) return VisualsNative.ErrRevoked;
            if (!colors.IsEmpty && colors.Length != entries.Length) return VisualsNative.ErrInvalidArgument;
            for (var i = 0; i < entries.Length; i++)
            {
                var needsEx = (entries[i].Flags & VisualsNative.FlagColors) != 0 || entries[i].Mode == VisualsNative.ModeKeep;
                if (needsEx && (colors.IsEmpty && (entries[i].Flags & VisualsNative.FlagColors) != 0 || !NativeColors))
                    return VisualsNative.ErrInvalidArgument;
            }
            for (var i = 0; i < entries.Length; i++)
                NativeSet(owner, in entries[i], colors.IsEmpty ? default : colors[i]);
            return VisualsNative.Ok;
        }

        public VisualsNative.ColorsData? ColorsOf(ulong owner, uint entityId, VisualSlot slot, bool localPreview = false) =>
            _colors.TryGetValue(new RawKey(owner, entityId, (uint)slot, localPreview), out var c) ? c : null;

        public VisualsNative.OverrideEntry? EntryOf(ulong owner, uint entityId, VisualSlot slot, bool localPreview = false) =>
            _entries.TryGetValue(new RawKey(owner, entityId, (uint)slot, localPreview), out var e) ? e : null;

        public int NativeClearSlot(ulong owner, uint entityId, uint slot, uint flags)
        {
            if (!NativeAvailable) return VisualsNative.ErrUnavailable;
            var local = (flags & VisualsNative.FlagLocalPreview) != 0;
            _entries.Remove(new RawKey(owner, entityId, slot, local));
            _colors.Remove(new RawKey(owner, entityId, slot, local));
            return VisualsNative.Ok;
        }

        public int NativeClearEntity(ulong owner, uint entityId, uint flags)
        {
            if (!NativeAvailable) return VisualsNative.ErrUnavailable;
            var local = (flags & VisualsNative.FlagLocalPreview) != 0;
            foreach (var k in _entries.Keys.Where(k => k.Owner == owner && k.EntityId == entityId && k.LocalPreview == local).ToList())
            {
                _entries.Remove(k);
                _colors.Remove(k);
            }
            return VisualsNative.Ok;
        }

        public int NativeClearOwner(ulong owner)
        {
            if (!NativeAvailable) return VisualsNative.ErrUnavailable;
            foreach (var k in _entries.Keys.Where(k => k.Owner == owner).ToList())
            {
                _entries.Remove(k);
                _colors.Remove(k);
            }
            return VisualsNative.Ok;
        }

        public int NativeGetEffective(uint entityId, uint slot, out VisualsNative.OverrideEntry entry, out VisualsNative.ColorsData colors)
        {
            entry = default;
            colors = default;
            if (!NativeAvailable) return VisualsNative.ErrUnavailable;
            var found = false;
            ulong bestOwner = 0;
            RawKey bestKey = default;
            foreach (var (k, v) in _entries)
            {
                if (k.EntityId != entityId || k.Slot != slot) continue;
                if (!found || WinsOver(k.Owner, in v, bestOwner, in entry))
                {
                    found = true;
                    bestOwner = k.Owner;
                    bestKey = k;
                    entry = v;
                }
            }
            if (found && NativeColors) colors = _colors.GetValueOrDefault(bestKey);
            return found ? VisualsNative.Ok : VisualsNative.ErrNotFound;
        }
    }

    private readonly MockVisualsHost _host = new();
    private ulong _currentOwner = 100;
    private bool _onTickThread = true;

    public VisualsRuntimeTests()
    {
        VisualsRuntime.Reset(_host);
        VisualsRuntime.TickThreadCheckOverride = () => _onTickThread;
        VisualsRuntime.CallerOwnerOverride = () => _currentOwner;
    }

    public void Dispose() => VisualsRuntime.Reset();

    [Fact]
    public void Priority_layering_tiebreak_show_hide_clear_and_effective_changed_filtering()
    {
        var player = new EntityId(10);
        var helmA = new ItemId(1001);
        var helmB = new ItemId(1002);
        var helmC = new ItemId(1003);
        var dyeRed = new ItemId(2001);

        var events = new List<(EntityId Entity, VisualSlot Slot)>();
        Action<EntityId, VisualSlot> sub = (e, s) => events.Add((e, s));
        Visuals.EffectiveChanged += sub;
        try
        {
            // Mod 1 (owner 100) sets Head at priority 0
            _currentOwner = 100;
            Visuals.Set(player, VisualOverride.Show(VisualSlot.Head, helmA, dyeRed, VisualOverrideFlags.ApplyWhenEmpty, priority: 0));
            var eff = Visuals.Effective(player, VisualSlot.Head);
            Assert.NotNull(eff);
            Assert.Equal(helmA, eff!.Value.Item);
            Assert.Equal(dyeRed, eff.Value.Dye);
            Assert.Equal(VisualOverrideFlags.ApplyWhenEmpty, eff.Value.Flags);
            Assert.Equal(0, eff.Value.Priority);
            Assert.Single(events);
            Assert.Single(_host.BroadcastMessages);

            // Setting the exact same override again does NOT fire EffectiveChanged or broadcast
            Visuals.Set(player, VisualOverride.Show(VisualSlot.Head, helmA, dyeRed, VisualOverrideFlags.ApplyWhenEmpty, priority: 0));
            Assert.Single(events);
            Assert.Single(_host.BroadcastMessages);

            // Mod 2 (owner 50, lower owner) at priority -1 loses -> NO EffectiveChanged, NO broadcast
            _currentOwner = 50;
            Visuals.Set(player, VisualOverride.Show(VisualSlot.Head, helmC, priority: -1));
            Assert.Equal(helmA, Visuals.Effective(player, VisualSlot.Head)!.Value.Item);
            Assert.Single(events);
            Assert.Single(_host.BroadcastMessages);

            // Mod 3 (owner 200, higher owner) at equal priority 0 wins deterministic tiebreak!
            _currentOwner = 200;
            Visuals.Set(player, VisualOverride.Show(VisualSlot.Head, helmB, priority: 0));
            Assert.Equal(helmB, Visuals.Effective(player, VisualSlot.Head)!.Value.Item);
            Assert.Equal(2, events.Count);
            Assert.Equal(2, _host.BroadcastMessages.Count);

            // Mod 1 raises priority to 10 with Hide -> wins over Mod 3
            _currentOwner = 100;
            Visuals.Set(player, VisualOverride.Hide(VisualSlot.Head, priority: 10));
            var hidden = Visuals.Effective(player, VisualSlot.Head);
            Assert.NotNull(hidden);
            Assert.True(hidden!.Value.Hidden);
            Assert.Null(hidden.Value.Item);
            Assert.Equal(10, hidden.Value.Priority);
            Assert.Equal(3, events.Count);

            // Mod 1 clears Head via VisualOverride.Clear -> falls back to Mod 3 (helmB)
            Visuals.Set(player, VisualOverride.Clear(VisualSlot.Head));
            Assert.Equal(helmB, Visuals.Effective(player, VisualSlot.Head)!.Value.Item);
            Assert.Equal(4, events.Count);

            // Mod 3 calls Clear -> falls back to Mod 2 (helmC)
            _currentOwner = 200;
            Visuals.Clear(player, VisualSlot.Head);
            Assert.Equal(helmC, Visuals.Effective(player, VisualSlot.Head)!.Value.Item);
            Assert.Equal(5, events.Count);

            // Mod 2 calls ClearAll -> entity empties completely -> broadcasts ClearEntity!
            _currentOwner = 50;
            _host.BroadcastMessages.Clear();
            Visuals.ClearAll(player);
            Assert.Null(Visuals.Effective(player, VisualSlot.Head));
            Assert.Equal(6, events.Count);
            var clearMsg = Assert.Single(_host.BroadcastMessages);
            Assert.Equal(VisualsWire.MsgClearEntity, clearMsg.MessageId);
        }
        finally
        {
            Visuals.EffectiveChanged -= sub;
        }
    }

    [Fact]
    public void Batch_set_emits_single_delta_and_only_changed_slots()
    {
        var player = new EntityId(20);
        var events = new List<(EntityId Entity, VisualSlot Slot)>();
        Action<EntityId, VisualSlot> sub = (e, s) => events.Add((e, s));
        Visuals.EffectiveChanged += sub;
        try
        {
            _currentOwner = 100;
            ReadOnlySpan<VisualOverride> batch =
            [
                VisualOverride.Show(VisualSlot.Head, new ItemId(11), flags: VisualOverrideFlags.ClearDye),
                VisualOverride.Show(VisualSlot.MainHand, new ItemId(22), flags: VisualOverrideFlags.PreserveAnimationSets),
                VisualOverride.Hide(VisualSlot.Shield),
                VisualOverride.Show(VisualSlot.Glider, new ItemId(33)),
            ];
            Visuals.Set(player, batch);

            Assert.Equal(4, events.Count);
            var msg = Assert.Single(_host.BroadcastMessages);
            Assert.Equal(VisualsWire.MsgDelta, msg.MessageId);
            Assert.True(VisualsWire.TryDecodeDelta(msg.Body, VisualsWire.MaxMessageBytes, out var decoded));
            Assert.Equal(4, decoded!.Count);

            Assert.Equal(new ItemId(11), Visuals.Effective(player, VisualSlot.Head)!.Value.Item);
            Assert.Equal(VisualOverrideFlags.ClearDye, Visuals.Effective(player, VisualSlot.Head)!.Value.Flags);
            Assert.True(Visuals.Effective(player, VisualSlot.Shield)!.Value.Hidden);
            Assert.Equal(new ItemId(22), Visuals.Effective(player, VisualSlot.MainHand)!.Value.Item);
            Assert.Equal(new ItemId(33), Visuals.Effective(player, VisualSlot.Glider)!.Value.Item);
        }
        finally
        {
            Visuals.EffectiveChanged -= sub;
        }
    }

    [Fact]
    public void A_local_try_on_cannot_choose_the_hosts_or_joined_players_shared_wing()
    {
        _host.IsClient = _host.IsHosting = true;
        var player = _host.LocalPlayer;
        var server = new ItemId(500);
        var preview = new ItemId(501);
        Visuals.Set(player, VisualOverride.Show(VisualSlot.Glider, server));
        Visuals.SetLocalPreview(VisualOverride.Show(VisualSlot.Glider, preview));
        Assert.Equal(preview, Visuals.Effective(player, VisualSlot.Glider)!.Value.Item);
        Assert.Equal(server, VisualsRuntime.ServerGlider(player));
        Visuals.Clear(player, VisualSlot.Glider);
        Assert.Null(VisualsRuntime.ServerGlider(player));
        _host.IsHosting = false;
        var snap = Assert.Single(VisualsWire.EncodeSnapshotChunks([
            new VisualsWireEntity(player.Value, 1 << (int)VisualSlot.Glider,
                [new((byte)VisualSlot.Glider, (byte)VisualsNative.ModeItem, 0, server.Value, 0)]),
        ]));
        Assert.True(VisualsRuntime.OnWireMessage(false, VisualsWire.MsgSnapshot, snap));
        Assert.Equal(server, VisualsRuntime.ServerGlider(player));
        try
        {
            StandInItems.Add(server.Value);
            VisualsRuntime.ClientPump();
            Assert.Null(VisualsRuntime.ServerGlider(player));
            Assert.Equal(preview, Visuals.Effective(player, VisualSlot.Glider)!.Value.Item);
        }
        finally { StandInItems.Set([]); }
        VisualsRuntime.ClientPump();
        Assert.Equal(server, VisualsRuntime.ServerGlider(player));
        VisualsRuntime.OnClientDisconnected();
        Assert.Null(VisualsRuntime.ServerGlider(player));
    }

    [Fact]
    public void Local_preview_wins_over_synced_server_overrides_and_clears_on_disconnect_and_world_change()
    {
        var localPlayer = new EntityId(10);
        var serverHelm = new ItemId(500);
        var previewHelm = new ItemId(600);
        var serverChest = new ItemId(501);

        // Simulate remote client receiving server snapshot on kiln:visuals
        _host.IsClient = true;
        _host.IsHosting = false;
        _host.LocalPlayer = localPlayer;
        _host.ClientWorldSession = 1;

        var snap = Assert.Single(VisualsWire.EncodeSnapshotChunks([
            new VisualsWireEntity(localPlayer.Value, (byte)((1 << (int)VisualSlot.Head) | (1 << (int)VisualSlot.UpperBody)),
            [
                new((byte)VisualSlot.Head, (byte)VisualsNative.ModeItem, 0, serverHelm.Value, 0),
                new((byte)VisualSlot.UpperBody, (byte)VisualsNative.ModeItem, 0, serverChest.Value, 0),
            ]),
        ]));
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, VisualsWire.MsgSnapshot, snap));
        Assert.Equal(serverHelm, Visuals.Effective(localPlayer, VisualSlot.Head)!.Value.Item);
        Assert.Equal(serverChest, Visuals.Effective(localPlayer, VisualSlot.UpperBody)!.Value.Item);

        // Local preview overrides Head even at negative priority, never broadcasts to server!
        _currentOwner = 100;
        Visuals.SetLocalPreview(VisualOverride.Show(VisualSlot.Head, previewHelm, priority: -50));
        Assert.Equal(previewHelm, Visuals.Effective(localPlayer, VisualSlot.Head)!.Value.Item);
        Assert.Equal(serverChest, Visuals.Effective(localPlayer, VisualSlot.UpperBody)!.Value.Item);
        Assert.Empty(_host.BroadcastMessages);

        // ClearLocalPreview reveals underlying synced server helm
        Visuals.ClearLocalPreview(VisualSlot.Head);
        Assert.Equal(serverHelm, Visuals.Effective(localPlayer, VisualSlot.Head)!.Value.Item);

        // Batch local preview + ClearAllLocalPreview
        ReadOnlySpan<VisualOverride> tryOn =
        [
            VisualOverride.Show(VisualSlot.Head, previewHelm),
            VisualOverride.Hide(VisualSlot.UpperBody),
        ];
        Visuals.SetLocalPreview(tryOn);
        Assert.Equal(previewHelm, Visuals.Effective(localPlayer, VisualSlot.Head)!.Value.Item);
        Assert.True(Visuals.Effective(localPlayer, VisualSlot.UpperBody)!.Value.Hidden);

        Visuals.ClearAllLocalPreview();
        Assert.Equal(serverHelm, Visuals.Effective(localPlayer, VisualSlot.Head)!.Value.Item);
        Assert.Equal(serverChest, Visuals.Effective(localPlayer, VisualSlot.UpperBody)!.Value.Item);

        // Set local preview again, then simulate disconnect -> clears BOTH synced and preview!
        Visuals.SetLocalPreview(VisualOverride.Show(VisualSlot.Head, previewHelm));
        VisualsRuntime.OnClientDisconnected();
        Assert.Null(Visuals.Effective(localPlayer, VisualSlot.Head));
        Assert.Null(Visuals.Effective(localPlayer, VisualSlot.UpperBody));
        Assert.Equal(0, _host.EntryCount);

        // Re-apply local preview in session 2, then switch to session 3 -> ClientPump clears stale preview
        _host.ClientWorldSession = 2;
        Visuals.SetLocalPreview(VisualOverride.Show(VisualSlot.Head, previewHelm));
        Assert.Equal(previewHelm, Visuals.Effective(localPlayer, VisualSlot.Head)!.Value.Item);
        _host.ClientWorldSession = 3;
        VisualsRuntime.ClientPump();
        Assert.Null(Visuals.Effective(localPlayer, VisualSlot.Head));
    }

    [Fact]
    public void Sync_snapshot_delta_clear_entity_and_host_skip_and_malformed_packet_isolation()
    {
        var p1 = new EntityId(10);
        var p2 = new EntityId(20);

        // Server populates overrides
        _currentOwner = 100;
        Visuals.Set(p1, VisualOverride.Show(VisualSlot.Head, new ItemId(701)));
        Visuals.Set(p2, VisualOverride.Hide(VisualSlot.Shield));

        // Server sends full snapshot on Ready to remote peer
        var peer = new object();
        VisualsRuntime.SendSnapshotToPeer(peer);
        var snapMsg = Assert.Single(_host.PeerMessages);
        Assert.Equal(VisualsWire.MsgSnapshot, snapMsg.MessageId);

        // Apply that snapshot on a fresh remote client host
        var clientHost = new MockVisualsHost { IsClient = true, IsHosting = false };
        VisualsRuntime.Reset(clientHost);
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, snapMsg.MessageId, snapMsg.Body));
        Assert.Equal(new ItemId(701), Visuals.Effective(p1, VisualSlot.Head)!.Value.Item);
        Assert.True(Visuals.Effective(p2, VisualSlot.Shield)!.Value.Hidden);

        // Malformed / client->server / unknown-id packets are rejected with zero mutations!
        Assert.False(VisualsRuntime.OnWireMessage(toServer: true, snapMsg.MessageId, snapMsg.Body));
        Assert.False(VisualsRuntime.OnWireMessage(toServer: false, VisualsWire.MsgDelta, [1, 0, 1, 0, 10, 0, 0, 0, 99, 1, 0]));
        Assert.False(VisualsRuntime.OnWireMessage(toServer: false, 99, [1, 2, 3, 4]));
        Assert.Equal(new ItemId(701), Visuals.Effective(p1, VisualSlot.Head)!.Value.Item);
        Assert.True(Visuals.Effective(p2, VisualSlot.Shield)!.Value.Hidden);

        // ClearEntity clears p2 without disturbing p1
        var clearP2 = Assert.Single(VisualsWire.EncodeClearEntityChunks([p2.Value]));
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, VisualsWire.MsgClearEntity, clearP2));
        Assert.Equal(new ItemId(701), Visuals.Effective(p1, VisualSlot.Head)!.Value.Item);
        Assert.Null(Visuals.Effective(p2, VisualSlot.Shield));

        // On local host (IsHosting == true), OnWireMessage is a no-op (never duplicates sync owner entries)
        var hostClient = new MockVisualsHost { IsClient = true, IsHosting = true };
        VisualsRuntime.Reset(hostClient);
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, snapMsg.MessageId, snapMsg.Body));
        Assert.Equal(0, hostClient.EntryCount);

        // Local host peer check skips local host peer (low 7 bits == 0 or matching local player) but never skips lab or remote peers
        Assert.True(VisualsRuntime.IsLocalHostPeerId(0x100, isServer: false, isLab: false, peerPlayer: p1, hosting: true, localPlayer: p1));
        Assert.False(VisualsRuntime.IsLocalHostPeerId(0x101, isServer: false, isLab: false, peerPlayer: p2, hosting: true, localPlayer: p1));
        Assert.False(VisualsRuntime.IsLocalHostPeerId(0x4000_0000, isServer: false, isLab: true, peerPlayer: p1, hosting: true, localPlayer: p1));
        Assert.False(VisualsRuntime.IsLocalHostPeerId(0x100, isServer: false, isLab: false, peerPlayer: p1, hosting: false, localPlayer: EntityId.None));
    }

    [Fact]
    public void Mod_unload_recomputes_fallback_owner_broadcasts_delta_and_fires_effective_changed()
    {
        var p1 = new EntityId(10);
        var p2 = new EntityId(20);
        var events = new List<(EntityId Entity, VisualSlot Slot)>();
        Action<EntityId, VisualSlot> sub = (e, s) => events.Add((e, s));
        Visuals.EffectiveChanged += sub;
        try
        {
            _currentOwner = 100; // Mod A (lower priority)
            Visuals.Set(p1, VisualOverride.Show(VisualSlot.Head, new ItemId(101), priority: 0));

            _currentOwner = 200; // Mod B (higher priority on p1, sole owner on p2)
            Visuals.Set(p1, VisualOverride.Show(VisualSlot.Head, new ItemId(202), priority: 10));
            Visuals.Set(p2, VisualOverride.Show(VisualSlot.Glider, new ItemId(303), priority: 0));

            events.Clear();
            _host.BroadcastMessages.Clear();

            // Mod B unloads!
            VisualsRuntime.OnOwnerUnloaded(200);

            // p1 falls back to Mod A; p2 is completely empty
            Assert.Equal(new ItemId(101), Visuals.Effective(p1, VisualSlot.Head)!.Value.Item);
            Assert.Null(Visuals.Effective(p2, VisualSlot.Glider));

            // EffectiveChanged fired for both (p1, Head) and (p2, Glider)
            Assert.Contains((p1, VisualSlot.Head), events);
            Assert.Contains((p2, VisualSlot.Glider), events);
            Assert.Equal(2, events.Count);

            // Broadcasted ClearEntity for p2 AND Delta fallback for p1
            Assert.Contains(_host.BroadcastMessages, m => m.MessageId == VisualsWire.MsgClearEntity);
            var deltaMsg = Assert.Single(_host.BroadcastMessages, m => m.MessageId == VisualsWire.MsgDelta);
            Assert.True(VisualsWire.TryDecodeDelta(deltaMsg.Body, VisualsWire.MaxMessageBytes, out var changes));
            var c = Assert.Single(changes!);
            Assert.Equal(p1.Value, c.EntityId);
            Assert.Equal(101u, c.ItemId);
        }
        finally
        {
            Visuals.EffectiveChanged -= sub;
        }
    }

    [Fact]
    public void Player_leave_and_entity_despawn_purge_overrides_and_broadcast_clear_entity()
    {
        var p1 = new EntityId(10);
        var npc = new EntityId(20);

        _currentOwner = 100;
        Visuals.Set(p1, VisualOverride.Show(VisualSlot.Head, new ItemId(101)));
        Visuals.Set(npc, VisualOverride.Show(VisualSlot.MainHand, new ItemId(202)));

        // Player leave purges p1 immediately
        _host.BroadcastMessages.Clear();
        VisualsRuntime.PurgeEntity(p1);
        Assert.Null(Visuals.Effective(p1, VisualSlot.Head));
        Assert.Equal(new ItemId(202), Visuals.Effective(npc, VisualSlot.MainHand)!.Value.Item);
        var leaveMsg = Assert.Single(_host.BroadcastMessages);
        Assert.Equal(VisualsWire.MsgClearEntity, leaveMsg.MessageId);
        Assert.True(VisualsWire.TryDecodeClearEntity(leaveMsg.Body, VisualsWire.MaxMessageBytes, out var leaveIds));
        Assert.Equal([p1.Value], leaveIds!);

        // NPC despawns -> ServerPump detects !WorldExists on poll interval and purges npc
        _host.BroadcastMessages.Clear();
        _host.AliveEntities.Remove(npc.Value);
        for (var i = 0; i < 20; i++) VisualsRuntime.ServerPump();
        Assert.Null(Visuals.Effective(npc, VisualSlot.MainHand));
        var despawnMsg = Assert.Single(_host.BroadcastMessages);
        Assert.Equal(VisualsWire.MsgClearEntity, despawnMsg.MessageId);
        Assert.True(VisualsWire.TryDecodeClearEntity(despawnMsg.Body, VisualsWire.MaxMessageBytes, out var despawnIds));
        Assert.Equal([npc.Value], despawnIds!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_mod_retired_by_the_purge_cannot_set_a_new_override(bool batch)
    {
        var npc = new EntityId(20);
        _host.Generations[npc.Value] = 5;
        Visuals.Set(npc, VisualOverride.Hide(VisualSlot.Head));
        _host.Generations[npc.Value]++;
        var mod = HostAccess.CreateContext(new ModInfo("new", "new", "1.0.0", "."), 101, ".");
        var previous = HostAccess.Current;
        Action<EntityId, VisualSlot> retire = (_, _) => mod.Retire();
        Visuals.EffectiveChanged += retire;
        try
        {
            _currentOwner = 101;
            HostAccess.Current = mod;
            var entry = VisualOverride.Hide(VisualSlot.MainHand);
            // the mod unloaded in the middle of its call: a late call, which sets nothing
            if (batch) Visuals.Set(npc, [entry]);
            else Visuals.Set(npc, entry);
            Assert.False(mod.Alive);
            Assert.Null(Visuals.Effective(npc, VisualSlot.MainHand));
        }
        finally
        {
            HostAccess.Current = previous;
            Visuals.EffectiveChanged -= retire;
            mod.Retire();
        }
    }

    [Fact]
    public void An_override_for_the_new_entity_before_the_poll_survives_it()
    {
        var npc = new EntityId(20);
        _host.Generations[npc.Value] = 5;
        _currentOwner = 100;
        Visuals.Set(npc, VisualOverride.Show(VisualSlot.MainHand, new ItemId(202)));
        _host.Generations[npc.Value]++;
        Visuals.Set(npc, VisualOverride.Show(VisualSlot.MainHand, new ItemId(203)));
        for (var i = 0; i < 20; i++) VisualsRuntime.ServerPump();
        Assert.NotNull(Visuals.Effective(npc, VisualSlot.MainHand));
    }

    [Fact]
    public void An_entity_that_gets_a_despawned_ones_id_before_the_poll_has_none_of_its_overrides()
    {
        // the poll only asked whether something has the id: one spawned in between got the overrides, sent to every client
        var npc = new EntityId(20);
        _host.Generations[npc.Value] = 5;
        _currentOwner = 100;
        Visuals.Set(npc, VisualOverride.Show(VisualSlot.MainHand, new ItemId(202)));
        for (var i = 0; i < 20; i++) VisualsRuntime.ServerPump();
        Assert.NotNull(Visuals.Effective(npc, VisualSlot.MainHand));  // the same one: kept
        _host.BroadcastMessages.Clear();
        _host.Generations[npc.Value] = 6;  // it despawned and another one has the id
        for (var i = 0; i < 20; i++) VisualsRuntime.ServerPump();
        Assert.Null(Visuals.Effective(npc, VisualSlot.MainHand));
        Assert.Equal(VisualsWire.MsgClearEntity, Assert.Single(_host.BroadcastMessages).MessageId);
    }

    [Fact]
    public void Validation_threading_owner_and_capability_guards_throw_expected_exceptions()
    {
        var p = new EntityId(10);

        // Invalid arguments
        Assert.Throws<ArgumentException>(() => Visuals.Set(EntityId.None, VisualOverride.Show(VisualSlot.Head, new ItemId(1))));
        Assert.Throws<ArgumentException>(() => Visuals.Set(p, VisualOverride.Show((VisualSlot)99, new ItemId(1))));
        Assert.Throws<ArgumentException>(() => Visuals.Set(p, VisualOverride.Show(VisualSlot.Head, ItemId.None)));
        Assert.Throws<ArgumentException>(() => Visuals.Set(p, VisualOverride.Show(VisualSlot.Head, new ItemId(1), dye: ItemId.None)));
        Assert.Throws<ArgumentException>(() => Visuals.Set(p, new VisualOverride(VisualSlot.Head, new ItemId(1), Hidden: true)));
        Assert.Throws<ArgumentException>(() => Visuals.Set(p, VisualOverride.Show(VisualSlot.Head, new ItemId(1), flags: (VisualOverrideFlags)(1 << 4))));
        Assert.Throws<ArgumentException>(() => Visuals.Clear(EntityId.None, VisualSlot.Head));
        Assert.Throws<ArgumentException>(() => Visuals.Clear(p, (VisualSlot)99));
        Assert.Throws<ArgumentException>(() => Visuals.ClearAll(EntityId.None));
        Assert.Throws<ArgumentException>(() => Visuals.Effective(p, (VisualSlot)99));
        Assert.Null(Visuals.Effective(EntityId.None, VisualSlot.Head));

        // Off tick thread
        _onTickThread = false;
        Assert.Throws<InvalidOperationException>(() => Visuals.Set(p, VisualOverride.Hide(VisualSlot.Head)));
        Assert.Throws<InvalidOperationException>(() => Visuals.Clear(p, VisualSlot.Head));
        Assert.Throws<InvalidOperationException>(() => Visuals.ClearAll(p));
        _onTickThread = true;

        // Outside mod code (owner 0)
        _currentOwner = 0;
        Assert.Throws<InvalidOperationException>(() => Visuals.Set(p, VisualOverride.Hide(VisualSlot.Head)));
        Assert.Throws<InvalidOperationException>(() => Visuals.SetLocalPreview(VisualOverride.Hide(VisualSlot.Head)));
        _currentOwner = 100;

        // Capability guards
        _host.EquipmentAvailable = false;
        var eqEx = Assert.Throws<KilnUnavailableException>(() => Visuals.Set(p, VisualOverride.Hide(VisualSlot.Head)));
        Assert.Equal(Visuals.EquipmentCapability, eqEx.Capability);
        // Glider still works while equipment is off!
        Visuals.Set(p, VisualOverride.Show(VisualSlot.Glider, new ItemId(77)));
        Assert.Equal(new ItemId(77), Visuals.Effective(p, VisualSlot.Glider)!.Value.Item);

        _host.GliderAvailable = false;
        var glEx = Assert.Throws<KilnUnavailableException>(() => Visuals.Set(p, VisualOverride.Show(VisualSlot.Glider, new ItemId(78))));
        Assert.Equal(Visuals.GliderCapability, glEx.Capability);

        // Side enforcement: joined client cannot call [ServerOnly] Set/Clear/ClearAll
        _host.EquipmentAvailable = true;
        _host.GliderAvailable = true;
        _host.IsClient = true;
        _host.IsHosting = false;
        Assert.Throws<InvalidOperationException>(() => Visuals.Set(p, VisualOverride.Hide(VisualSlot.Head)));
        Assert.Throws<InvalidOperationException>(() => Visuals.Set(p, [VisualOverride.Hide(VisualSlot.Head)]));
        Assert.Throws<InvalidOperationException>(() => Visuals.Clear(p, VisualSlot.Head));
        Assert.Throws<InvalidOperationException>(() => Visuals.ClearAll(p));
        _host.IsClient = false;

        // Side enforcement: dedicated server cannot call [ClientOnly] local preview APIs
        _host.IsDedicatedServer = true;
        Assert.Throws<InvalidOperationException>(() => Visuals.SetLocalPreview(VisualOverride.Hide(VisualSlot.Head)));
        Assert.Throws<InvalidOperationException>(() => Visuals.SetLocalPreview([VisualOverride.Hide(VisualSlot.Head)]));
        Assert.Throws<InvalidOperationException>(() => Visuals.ClearLocalPreview(VisualSlot.Head));
        Assert.Throws<InvalidOperationException>(() => Visuals.ClearAllLocalPreview());
        _host.IsDedicatedServer = false;
    }

    [Fact]
    public void Batch_set_dedupes_same_slot_and_rejects_partial_failures_atomically()
    {
        var p = new EntityId(10);
        var events = new List<(EntityId Entity, VisualSlot Slot)>();
        Action<EntityId, VisualSlot> sub = (e, s) => events.Add((e, s));
        Visuals.EffectiveChanged += sub;
        try
        {
            _currentOwner = 100;

            // Duplicate slots in one span apply in order and emit a single EffectiveChanged / delta entry
            // Hide(Shield) followed by Clear(Shield) when Shield was unset produces zero change/delta.
            ReadOnlySpan<VisualOverride> dupes =
            [
                VisualOverride.Show(VisualSlot.Head, new ItemId(11)),
                VisualOverride.Show(VisualSlot.Head, new ItemId(12)),
                VisualOverride.Hide(VisualSlot.Shield),
                VisualOverride.Clear(VisualSlot.Shield),
            ];
            Visuals.Set(p, dupes);
            Assert.Equal(new ItemId(12), Visuals.Effective(p, VisualSlot.Head)!.Value.Item);
            Assert.Null(Visuals.Effective(p, VisualSlot.Shield));
            var ev = Assert.Single(events);
            Assert.Equal((p, VisualSlot.Head), ev);
            var deltaMsg = Assert.Single(_host.BroadcastMessages);
            Assert.True(VisualsWire.TryDecodeDelta(deltaMsg.Body, VisualsWire.MaxMessageBytes, out var decoded));
            var headEntry = Assert.Single(decoded!);
            Assert.Equal((uint)VisualSlot.Head, headEntry.Slot);
            Assert.Equal(VisualsNative.ModeItem, headEntry.Mode);
            Assert.Equal(12u, headEntry.ItemId);

            // Clearing an existing slot via [Hide, Clear] dedupes to a single ModeNone delta.
            Visuals.Set(p, VisualOverride.Show(VisualSlot.LowerBody, new ItemId(22)));
            events.Clear();
            _host.BroadcastMessages.Clear();
            Visuals.Set(p, [
                VisualOverride.Hide(VisualSlot.LowerBody),
                VisualOverride.Clear(VisualSlot.LowerBody),
            ]);
            Assert.Null(Visuals.Effective(p, VisualSlot.LowerBody));
            var clearedEv = Assert.Single(events);
            Assert.Equal((p, VisualSlot.LowerBody), clearedEv);
            var clearedMsg = Assert.Single(_host.BroadcastMessages);
            Assert.True(VisualsWire.TryDecodeDelta(clearedMsg.Body, VisualsWire.MaxMessageBytes, out var clearedDecoded));
            var lowerCleared = Assert.Single(clearedDecoded!);
            Assert.Equal((uint)VisualSlot.LowerBody, lowerCleared.Slot);
            Assert.Equal(VisualsNative.ModeNone, lowerCleared.Mode);

            // Partial failure when GliderAvailable is false must NOT write Head!
            events.Clear();
            _host.BroadcastMessages.Clear();
            _host.GliderAvailable = false;
            Assert.Throws<KilnUnavailableException>(() => Visuals.Set(p, [
                VisualOverride.Show(VisualSlot.Head, new ItemId(99)),
                VisualOverride.Show(VisualSlot.Glider, new ItemId(88)),
            ]));
            Assert.Equal(new ItemId(12), Visuals.Effective(p, VisualSlot.Head)!.Value.Item);
            Assert.Null(Visuals.Effective(p, VisualSlot.Glider));
            Assert.Empty(events);
            Assert.Empty(_host.BroadcastMessages);

            // Invalid entry later in span must NOT write earlier valid entries!
            _host.GliderAvailable = true;
            Assert.Throws<ArgumentException>(() => Visuals.Set(p, [
                VisualOverride.Show(VisualSlot.UpperBody, new ItemId(77)),
                new VisualOverride(VisualSlot.Arms, Item: new ItemId(55), Hidden: true),
            ]));
            Assert.Null(Visuals.Effective(p, VisualSlot.UpperBody));
            Assert.Empty(events);
            Assert.Empty(_host.BroadcastMessages);
        }
        finally
        {
            Visuals.EffectiveChanged -= sub;
        }
    }

    [Fact]
    public void EffectiveChanged_supports_reentrancy_and_isolates_throwing_handlers()
    {
        var p = new EntityId(10);
        var seenBySecond = new List<(EntityId Entity, VisualSlot Slot, ItemId? EffectiveHead, ItemId? EffectiveChest)>();
        var reentered = false;

        Action<EntityId, VisualSlot> first = (e, s) =>
        {
            // Query Effective inside handler (no lock held!)
            var cur = Visuals.Effective(e, s);
            Assert.NotNull(cur);

            if (s == VisualSlot.Head && !reentered)
            {
                reentered = true;
                // Re-entrant Set from inside EffectiveChanged
                Visuals.Set(e, VisualOverride.Show(VisualSlot.UpperBody, new ItemId(200)));
            }
            throw new InvalidOperationException("boom in subscriber 1");
        };

        Action<EntityId, VisualSlot> second = (e, s) =>
        {
            seenBySecond.Add((
                e,
                s,
                Visuals.Effective(e, VisualSlot.Head)?.Item,
                Visuals.Effective(e, VisualSlot.UpperBody)?.Item));
        };

        Visuals.EffectiveChanged += first;
        Visuals.EffectiveChanged += second;
        try
        {
            _currentOwner = 100;
            Visuals.Set(p, VisualOverride.Show(VisualSlot.Head, new ItemId(100)));

            // State, broadcasts, and second subscriber all survived the exception and re-entrant Set!
            Assert.Equal(new ItemId(100), Visuals.Effective(p, VisualSlot.Head)!.Value.Item);
            Assert.Equal(new ItemId(200), Visuals.Effective(p, VisualSlot.UpperBody)!.Value.Item);
            Assert.Equal(2, _host.BroadcastMessages.Count);
            Assert.Equal(2, seenBySecond.Count);
            Assert.Contains(seenBySecond, x => x.Slot == VisualSlot.UpperBody && x.EffectiveChest == new ItemId(200));
            Assert.Contains(seenBySecond, x => x.Slot == VisualSlot.Head && x.EffectiveHead == new ItemId(100));
        }
        finally
        {
            Visuals.EffectiveChanged -= first;
            Visuals.EffectiveChanged -= second;
        }
    }

    [Fact]
    public void Local_preview_tracks_late_spawn_entity_change_menu_and_owner_unload_without_leaks()
    {
        var helmA = new ItemId(601);
        var helmB = new ItemId(602);
        var chestA = new ItemId(603);

        _host.IsClient = true;
        _host.IsHosting = false;
        _host.InGame = false;
        _host.ClientWorldSession = 0;
        _host.LocalPlayer = EntityId.None;

        // Calling SetLocalPreview in main menu does not persist into a subsequent world
        _currentOwner = 100;
        Visuals.SetLocalPreview(VisualOverride.Show(VisualSlot.Head, helmA));
        _host.InGame = true;
        _host.ClientWorldSession = 1;
        _host.LocalPlayer = new EntityId(10);
        VisualsRuntime.ClientPump();
        Assert.Null(Visuals.Effective(new EntityId(10), VisualSlot.Head));

        // SetLocalPreview while in-game BEFORE local player spawns defers cleanly and applies on spawn!
        _host.LocalPlayer = EntityId.None;
        Visuals.SetLocalPreview(VisualOverride.Show(VisualSlot.Head, helmA));
        Visuals.SetLocalPreview([
            VisualOverride.Show(VisualSlot.UpperBody, chestA),
            VisualOverride.Hide(VisualSlot.Arms),
        ]);
        Visuals.ClearLocalPreview(VisualSlot.Arms);
        Assert.Equal(0, _host.EntryCount);

        _host.LocalPlayer = new EntityId(10);
        VisualsRuntime.ClientPump();
        Assert.Equal(helmA, Visuals.Effective(new EntityId(10), VisualSlot.Head)!.Value.Item);
        Assert.Equal(chestA, Visuals.Effective(new EntityId(10), VisualSlot.UpperBody)!.Value.Item);
        Assert.Null(Visuals.Effective(new EntityId(10), VisualSlot.Arms));

        // Second mod adds higher-priority preview on same local player; unloading Mod 2 leaves Mod 1 intact
        _currentOwner = 200;
        Visuals.SetLocalPreview(VisualOverride.Show(VisualSlot.Head, helmB, priority: 5));
        Assert.Equal(helmB, Visuals.Effective(new EntityId(10), VisualSlot.Head)!.Value.Item);
        VisualsRuntime.OnOwnerUnloaded(200);
        Assert.Equal(helmA, Visuals.Effective(new EntityId(10), VisualSlot.Head)!.Value.Item);

        // Local player entity ID changes (10 -> 20) or despawns -> entity 10 is cleared so another player at 10 is never overwritten!
        _host.LocalPlayer = EntityId.None;
        VisualsRuntime.ClientPump();
        Assert.Null(Visuals.Effective(new EntityId(10), VisualSlot.Head));
        Assert.Null(Visuals.Effective(new EntityId(10), VisualSlot.UpperBody));
        Assert.Equal(0, _host.EntryCount);

        // Re-apply on entity 20, then direct change 20 -> 30 clears 20 immediately
        _host.LocalPlayer = new EntityId(20);
        _currentOwner = 100;
        Visuals.SetLocalPreview(VisualOverride.Show(VisualSlot.Head, helmA));
        Assert.Equal(helmA, Visuals.Effective(new EntityId(20), VisualSlot.Head)!.Value.Item);
        _host.LocalPlayer = new EntityId(30);
        VisualsRuntime.ClientPump();
        Assert.Null(Visuals.Effective(new EntityId(20), VisualSlot.Head));
        Assert.Equal(0, _host.EntryCount);
    }

    [Fact]
    public void Chunked_120_entity_snapshot_and_mid_snapshot_disconnect_reset_cleanly()
    {
        var serverHost = new MockVisualsHost { MaxWireMessageBytes = 400 };
        VisualsRuntime.Reset(serverHost);
        VisualsRuntime.TickThreadCheckOverride = () => _onTickThread;
        VisualsRuntime.CallerOwnerOverride = () => _currentOwner;
        _currentOwner = 100;
        for (uint id = 1; id <= 120; id++)
            Visuals.Set(new EntityId(id), VisualOverride.Show(VisualSlot.Head, new ItemId(5000 + id)));

        var peer = new object();
        VisualsRuntime.SendSnapshotToPeer(peer);
        Assert.True(serverHost.PeerMessages.Count >= 3);

        // Remote client receives all chunks (while still connecting: ClientWorldSession == 0, InGame == false)
        var clientHost = new MockVisualsHost
        {
            IsClient = true,
            IsHosting = false,
            InGame = false,
            ClientWorldSession = 0,
            MaxWireMessageBytes = 400,
        };
        VisualsRuntime.Reset(clientHost);
        foreach (var (_, msgId, body) in serverHost.PeerMessages)
            Assert.True(VisualsRuntime.OnWireMessage(toServer: false, msgId, body));

        // Transitioning from connecting (0) to world session 1 preserves the pre-world snapshot!
        clientHost.InGame = true;
        clientHost.ClientWorldSession = 1;
        VisualsRuntime.ClientPump();
        for (uint id = 1; id <= 120; id++)
            Assert.Equal(new ItemId(5000 + id), Visuals.Effective(new EntityId(id), VisualSlot.Head)!.Value.Item);

        // Now simulate a new server starting a chunked snapshot (chunk 0 resets previous 120 entities),
        // then disconnecting mid-snapshot before chunk 1 arrives -> zero stale entities left!
        var partialResetChunk = serverHost.PeerMessages[0];
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, partialResetChunk.MessageId, partialResetChunk.Body));
        Assert.True(clientHost.EntryCount < 120);
        VisualsRuntime.OnClientDisconnected();
        Assert.Equal(0, clientHost.EntryCount);
        for (uint id = 1; id <= 120; id++)
            Assert.Null(Visuals.Effective(new EntityId(id), VisualSlot.Head));
    }

    [Fact]
    public void Hosted_server_session_drop_without_stopping_event_clears_server_entities()
    {
        var p = new EntityId(10);
        _host.IsClient = true;
        _host.IsHosting = true;
        _host.ServerWorldSession = 1;
        _currentOwner = 100;

        Visuals.Set(p, VisualOverride.Show(VisualSlot.Head, new ItemId(111)));
        VisualsRuntime.ServerPump();
        Assert.Equal(new ItemId(111), Visuals.Effective(p, VisualSlot.Head)!.Value.Item);

        // Hosted server stops without ServerStoppingEvent (session drops 1 -> 0)
        _host.IsHosting = false;
        _host.ServerWorldSession = 0;
        VisualsRuntime.ServerPump();
        Assert.Null(Visuals.Effective(p, VisualSlot.Head));
        Assert.Equal(0, _host.EntryCount);
    }

    [Fact]
    public void Second_world_join_retaining_previous_client_session_keeps_pre_world_snapshot()
    {
        var p = new EntityId(10);
        var helmA = new ItemId(8101);
        var helmB = new ItemId(8102);

        var snapA = VisualsWire.EncodeSnapshotChunks([
            new VisualsWireEntity(p.Value, 1 << (int)VisualSlot.Head,
                [new VisualsWireSlot((byte)VisualSlot.Head, (byte)VisualsNative.ModeItem, 0, helmA.Value, 0)])
        ])[0];
        var snapB = VisualsWire.EncodeSnapshotChunks([
            new VisualsWireEntity(p.Value, 1 << (int)VisualSlot.Head,
                [new VisualsWireSlot((byte)VisualSlot.Head, (byte)VisualsNative.ModeItem, 0, helmB.Value, 0)])
        ])[0];

        var clientHost = new MockVisualsHost
        {
            IsClient = true,
            IsHosting = false,
            InGame = true,
            ClientWorldSession = 1,
        };
        VisualsRuntime.Reset(clientHost);

        // World 1 active
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, VisualsWire.MsgSnapshot, snapA));
        VisualsRuntime.ClientPump();
        Assert.Equal(helmA, Visuals.Effective(p, VisualSlot.Head)!.Value.Item);

        // Disconnect back to main menu: kiln.client retains ClientWorldSession == 1 while InGame == false
        clientHost.InGame = false;
        VisualsRuntime.OnClientDisconnected();
        Assert.Null(Visuals.Effective(p, VisualSlot.Head));

        // Join Server B: initial snapshot arrives during handshake while still InGame == false and ClientWorldSession == 1
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, VisualsWire.MsgSnapshot, snapB));

        // Pumping while loading must not wipe Server B's pre-world snapshot
        VisualsRuntime.ClientPump();
        Assert.Equal(helmB, Visuals.Effective(p, VisualSlot.Head)!.Value.Item);

        // Entering World 2 (ClientWorldSession increments 1 -> 2) must keep Server B's snapshot and latch session 2
        clientHost.InGame = true;
        clientHost.ClientWorldSession = 2;
        VisualsRuntime.ClientPump();
        Assert.Equal(helmB, Visuals.Effective(p, VisualSlot.Head)!.Value.Item);

        // Leaving World 2 without an explicit disconnect event clears the latched session 2 snapshot
        clientHost.InGame = false;
        VisualsRuntime.ClientPump();
        Assert.Null(Visuals.Effective(p, VisualSlot.Head));
        Assert.Equal(0, clientHost.EntryCount);
    }

    [Fact]
    public void Villager_main_hand_and_shield_overrides_apply_layer_and_cleanup_on_unload_and_despawn()
    {
        var villager = new EntityId(2022);
        var dragonSword = new ItemId(3101);
        var axe = new ItemId(3102);
        var buckler = new ItemId(3201);
        _host.AliveEntities.Add(villager.Value);

        var events = new List<(EntityId Entity, VisualSlot Slot)>();
        Action<EntityId, VisualSlot> handler = (e, s) => events.Add((e, s));
        Visuals.EffectiveChanged += handler;
        try
        {
            // Mod 1 equips a villager with MainHand + Shield using ApplyWhenEmpty (villagers have empty slots).
            _currentOwner = 100;
            Visuals.Set(villager, [
                VisualOverride.Show(VisualSlot.MainHand, dragonSword, flags: VisualOverrideFlags.ApplyWhenEmpty),
                VisualOverride.Show(VisualSlot.Shield, buckler, flags: VisualOverrideFlags.ApplyWhenEmpty),
            ]);

            var effMain = Visuals.Effective(villager, VisualSlot.MainHand);
            var effShield = Visuals.Effective(villager, VisualSlot.Shield);
            Assert.NotNull(effMain);
            Assert.Equal(dragonSword, effMain!.Value.Item);
            Assert.Equal(VisualOverrideFlags.ApplyWhenEmpty, effMain.Value.Flags);
            Assert.NotNull(effShield);
            Assert.Equal(buckler, effShield!.Value.Item);
            Assert.Equal(VisualOverrideFlags.ApplyWhenEmpty, effShield.Value.Flags);
            Assert.Equal(2, events.Count);
            Assert.Single(_host.BroadcastMessages);
            Assert.Equal(VisualsWire.MsgDelta, _host.BroadcastMessages[0].MessageId);

            // Higher-priority Mod 2 swaps the villager's weapon; unloading Mod 2 falls back to Mod 1's sword.
            _currentOwner = 200;
            Visuals.Set(villager, VisualOverride.Show(VisualSlot.MainHand, axe,
                flags: VisualOverrideFlags.ApplyWhenEmpty, priority: 10));
            Assert.Equal(axe, Visuals.Effective(villager, VisualSlot.MainHand)!.Value.Item);

            VisualsRuntime.OnOwnerUnloaded(200);
            Assert.Equal(dragonSword, Visuals.Effective(villager, VisualSlot.MainHand)!.Value.Item);
            Assert.Equal(buckler, Visuals.Effective(villager, VisualSlot.Shield)!.Value.Item);

            // Clearing MainHand leaves Shield intact.
            _currentOwner = 100;
            Visuals.Clear(villager, VisualSlot.MainHand);
            Assert.Null(Visuals.Effective(villager, VisualSlot.MainHand));
            Assert.Equal(buckler, Visuals.Effective(villager, VisualSlot.Shield)!.Value.Item);

            // Despawning the villager cleans up remaining overrides on the despawn poll interval.
            _host.BroadcastMessages.Clear();
            events.Clear();
            VisualsRuntime.ServerPump(); // marks villager SeenAlive
            _host.AliveEntities.Remove(villager.Value);
            for (var i = 0; i < 20; i++)
                VisualsRuntime.ServerPump();

            Assert.Null(Visuals.Effective(villager, VisualSlot.Shield));
            Assert.Equal(0, _host.EntryCount);
            Assert.Single(events);
            Assert.Equal((villager, VisualSlot.Shield), events[0]);
            Assert.Contains(_host.BroadcastMessages, m => m.MessageId == VisualsWire.MsgClearEntity);
        }
        finally
        {
            Visuals.EffectiveChanged -= handler;
        }
    }
}
