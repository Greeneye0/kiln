// SPDX-License-Identifier: MIT
// Tests for held-weapon mesh glows (kiln#325, since 0.2.0-dev.33.10): ABI layout pin, kiln:visuals_glow v1 wire
// codec & fuzz validation, server priority layering, auto-clear on unequip / weapon swap, late-joiner snapshots,
// vanilla-client safety, hosted dedup, local preview precedence, disconnect/despawn/mod-unload cleanup.
using System.Reflection;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed unsafe class VisualsGlowTests : IDisposable
{
    internal sealed class MockGlowHost : IGlowHost
    {
        private ulong _nextOwner = 7000;
        public bool IsClient { get; set; }
        public bool IsHosting { get; set; }
        public bool InGame { get; set; } = true;
        public bool ServerAvailable { get; set; } = true;
        public uint ClientWorldSession { get; set; } = 1;
        public uint ServerWorldSession { get; set; } = 1;
        public EntityId LocalPlayer { get; set; } = new(10);
        public bool WorldAvailable { get; set; } = true;
        public HashSet<uint> AliveEntities { get; } = [10, 20, 30];

        public bool NativeRenderGlowAvailable { get; set; } = true;
        public string NativeRenderGlowDetail { get; set; } = string.Empty;

        public bool HeldReadable { get; set; } = true;
        public Dictionary<uint, ItemInstanceRef> HeldItems { get; } = new();

        public Dictionary<(ulong Owner, uint Entity), VisualsGlowNative.GlowEntry> NativeGlows { get; } = new();
        public int NativeSetCalls { get; private set; }
        public int NativeClearCalls { get; private set; }
        public int NativeClearOwnerCalls { get; private set; }

        public int MaxWireMessageBytes { get; set; } = VisualsWire.MaxMessageBytes;
        public bool HasReadyGlowPeers { get; set; } = true;
        public List<(object Peer, ushort MessageId, byte[] Body)> PeerMessages { get; } = [];
        public List<(ushort MessageId, byte[] Body)> BroadcastMessages { get; } = [];
        public List<string> Logs { get; } = [];

        public bool WorldExists(EntityId entity) => AliveEntities.Contains(entity.Value);
        public Dictionary<uint, uint> Generations { get; } = [];
        public uint Generation(EntityId entity) => AliveEntities.Contains(entity.Value) ? Generations.GetValueOrDefault(entity.Value) : 0;

        public bool TryGetHeldItem(EntityId entity, out ItemInstanceRef held)
        {
            if (!HeldReadable)
            {
                held = ItemInstanceRef.None;
                return false;
            }
            held = HeldItems.TryGetValue(entity.Value, out var item) ? item : ItemInstanceRef.None;
            return true;
        }

        public int NativeGlowSet(ulong owner, in VisualsGlowNative.GlowEntry entry)
        {
            if (!NativeRenderGlowAvailable) return VisualsNative.ErrUnavailable;
            NativeSetCalls++;
            NativeGlows[(owner, entry.Entity)] = entry;
            return VisualsNative.Ok;
        }

        public int NativeGlowClear(ulong owner, uint entityId)
        {
            NativeClearCalls++;
            NativeGlows.Remove((owner, entityId));
            return VisualsNative.Ok;
        }

        public int NativeGlowClearOwner(ulong owner)
        {
            NativeClearOwnerCalls++;
            foreach (var k in NativeGlows.Keys.Where(k => k.Owner == owner).ToList())
                NativeGlows.Remove(k);
            return VisualsNative.Ok;
        }

        public ulong CreateGlowOwner() => _nextOwner++;

        public void SendGlowToPeer(object peer, ushort messageId, byte[] body) =>
            PeerMessages.Add((peer, messageId, body));

        public void BroadcastGlowToReadyNonHostPeers(ushort messageId, byte[] body) =>
            BroadcastMessages.Add((messageId, body));

        public void Log(LogLevel level, string message) => Logs.Add($"{level}: {message}");
    }

    private readonly VisualsRuntimeTests.MockVisualsHost _vHost = new();
    private readonly MockGlowHost _gHost = new();
    private ulong _callerOwner = 101;

    public VisualsGlowTests()
    {
        VisualsRuntime.Reset(_vHost);
        VisualsRuntime.ResetGlows(_gHost);
        VisualsRuntime.TickThreadCheckOverride = () => true;
        VisualsRuntime.CallerOwnerOverride = () => _callerOwner;
    }

    public void Dispose()
    {
        VisualsRuntime.Reset();
        VisualsRuntime.ResetGlows();
    }

    private static ItemInstanceRef MakeItem(uint entityId, ulong serial, uint itemId) =>
        new(new EntityRef(new EntityId(entityId), serial), new ItemId(itemId));

    private static readonly Color FireOrange = new(255, 110, 20);
    private static readonly Color IceBlue = new(80, 190, 255);
    private static readonly Color LightningViolet = new(170, 80, 255);
    private static readonly Color PoisonGreen = new(60, 230, 80);
    private static readonly Color ShroudPink = new(255, 70, 200);

    // ---- 1. ABI Layout Pin ----

    [Fact]
    public void Glow_abi_structs_match_kiln_render_header()
    {
        var repo = typeof(VisualsGlowTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "KilnRepository").Value!;
        var header = File.ReadAllText(Path.Combine(repo, "native", "core", "abi", "services", "kiln_render.h"));

        Assert.Contains("offsetof(KilnRenderApi, glow_set) == 352", header);
        Assert.Contains("offsetof(KilnRenderApi, glow_status) == 376", header);
        Assert.Contains("offsetof(KilnRenderApi, overlay_image_create) == 384", header);  // the glow tail ends there
        Assert.Contains("offsetof(KilnRenderApi, model_colors_set) == 424", header);  // the model colours follow the overlays
        Assert.Contains("sizeof(KilnRenderGlow) == 32", header);
        Assert.Contains("sizeof(KilnRenderGlowStatus) == 192", header);

        Assert.Equal(32, sizeof(VisualsGlowNative.GlowEntry));
        Assert.Equal(192, sizeof(VisualsGlowNative.GlowStatusData));
        Assert.Equal(32, sizeof(VisualsGlowNative.GlowTail));
        Assert.Equal(352u, VisualsGlowNative.GlowTailOffset);
        Assert.Equal(384u, VisualsGlowNative.GlowTableSize);
        Assert.Equal(12, (int)Marshal.OffsetOf<VisualsGlowNative.GlowEntry>(nameof(VisualsGlowNative.GlowEntry.Intensity)));
        Assert.Equal(24, (int)Marshal.OffsetOf<VisualsGlowNative.GlowStatusData>(nameof(VisualsGlowNative.GlowStatusData.Uploads)));
        Assert.Equal(40, (int)Marshal.OffsetOf<VisualsGlowNative.GlowStatusData>(nameof(VisualsGlowNative.GlowStatusData.Detail)));
    }

    // ---- 2. Wire Codec Round-Trip & Fuzz Validation ----

    [Fact]
    public void Wire_snapshot_and_delta_round_trip_and_chunking()
    {
        // Empty snapshot produces single reset header
        var emptyChunks = VisualsGlowWire.EncodeSnapshotChunks([], VisualsWire.MaxMessageBytes);
        Assert.Single(emptyChunks);
        Assert.True(VisualsGlowWire.TryDecodeSnapshot(emptyChunks[0], VisualsWire.MaxMessageBytes, out var reset0, out var recs0));
        Assert.True(reset0);
        Assert.Empty(recs0!);

        // Multi-chunk snapshot with small MTU: reset on chunk 0 only
        var items = new List<GlowWireRecord>
        {
            GlowWireRecord.FromGlow(10, WeaponGlow.Steady(FireOrange, 2.0f)),
            GlowWireRecord.FromGlow(20, WeaponGlow.Pulsing(IceBlue, 3.0f, 0.75f, 0.35f)),
            GlowWireRecord.FromGlow(30, WeaponGlow.Steady(ShroudPink, 4.5f)),
        };
        var chunks = VisualsGlowWire.EncodeSnapshotChunks(items, 50);  // 6 + 2*20 = 46 fits 2 records/chunk
        Assert.Equal(2, chunks.Count);
        Assert.True(VisualsGlowWire.TryDecodeSnapshot(chunks[0], 50, out var r0, out var c0));
        Assert.True(r0);
        Assert.Equal(2, c0!.Count);
        Assert.True(VisualsGlowWire.TryDecodeSnapshot(chunks[1], 50, out var r1, out var c1));
        Assert.False(r1);
        Assert.Single(c1!);
        Assert.Equal(items, c0!.Concat(c1!).ToList());

        // Delta with set + clear
        var deltas = new List<GlowWireRecord>
        {
            GlowWireRecord.FromGlow(10, WeaponGlow.Pulsing(LightningViolet, 2.5f, 1.2f, 0.5f)),
            GlowWireRecord.Clear(20),
        };
        var dChunks = VisualsGlowWire.EncodeDeltaChunks(deltas, VisualsWire.MaxMessageBytes);
        Assert.Single(dChunks);
        Assert.True(VisualsGlowWire.TryDecodeDelta(dChunks[0], VisualsWire.MaxMessageBytes, out var decoded));
        Assert.Equal(deltas, decoded);
    }

    [Fact]
    public void Wire_rejects_malformed_truncated_and_invalid_frames()
    {
        var goodSnap = VisualsGlowWire.EncodeSnapshotChunks([GlowWireRecord.FromGlow(10, WeaponGlow.Steady(PoisonGreen))], VisualsWire.MaxMessageBytes)[0];
        // Truncated
        Assert.False(VisualsGlowWire.TryDecodeSnapshot(goodSnap.AsSpan(0, 5), VisualsWire.MaxMessageBytes, out _, out _));
        Assert.False(VisualsGlowWire.TryDecodeSnapshot(goodSnap.AsSpan(0, goodSnap.Length - 1), VisualsWire.MaxMessageBytes, out _, out _));
        // Extra byte
        Assert.False(VisualsGlowWire.TryDecodeSnapshot([.. goodSnap, 0], VisualsWire.MaxMessageBytes, out _, out _));
        // Bad version
        var badVer = (byte[])goodSnap.Clone(); badVer[0] = 2;
        Assert.False(VisualsGlowWire.TryDecodeSnapshot(badVer, VisualsWire.MaxMessageBytes, out _, out _));
        // Unknown flag
        var badFlag = (byte[])goodSnap.Clone(); badFlag[1] = 2;
        Assert.False(VisualsGlowWire.TryDecodeSnapshot(badFlag, VisualsWire.MaxMessageBytes, out _, out _));
        // Non-zero reserved header
        var badRes = (byte[])goodSnap.Clone(); badRes[4] = 1;
        Assert.False(VisualsGlowWire.TryDecodeSnapshot(badRes, VisualsWire.MaxMessageBytes, out _, out _));
        // EntityId == 0
        var badEnt = (byte[])goodSnap.Clone(); badEnt[6] = badEnt[7] = badEnt[8] = badEnt[9] = 0;
        Assert.False(VisualsGlowWire.TryDecodeSnapshot(badEnt, VisualsWire.MaxMessageBytes, out _, out _));
        // Top byte of RGB non-zero
        var badRgb = (byte[])goodSnap.Clone(); badRgb[13] = 0xFF;
        Assert.False(VisualsGlowWire.TryDecodeSnapshot(badRgb, VisualsWire.MaxMessageBytes, out _, out _));
        // NaN intensity
        var badNan = (byte[])goodSnap.Clone();
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(badNan.AsSpan(14), float.NaN);
        Assert.False(VisualsGlowWire.TryDecodeSnapshot(badNan, VisualsWire.MaxMessageBytes, out _, out _));
        // Clear record (intensity == 0) rejected in snapshot
        var clearInSnap = (byte[])goodSnap.Clone();
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(clearInSnap.AsSpan(14), 0f);
        Assert.False(VisualsGlowWire.TryDecodeSnapshot(clearInSnap, VisualsWire.MaxMessageBytes, out _, out _));
        // Clear delta with non-zero RGB rejected
        var clearDelta = VisualsGlowWire.EncodeDeltaChunks([GlowWireRecord.Clear(10)], VisualsWire.MaxMessageBytes)[0];
        clearDelta[10] = 0x11;
        Assert.False(VisualsGlowWire.TryDecodeDelta(clearDelta, VisualsWire.MaxMessageBytes, out _));
    }

    [Fact]
    public void Wire_accepts_4byte_zero_padded_kiln_net_frames_and_chunks_within_padded_mtu()
    {
        // kiln.net pads every payload to a 4-byte multiple with trailing zeros; glow frames are 6 + 20*N (== 2 mod 4).
        static byte[] PadTo4(byte[] raw)
        {
            var pad = (4 - (raw.Length & 3)) & 3;
            var padded = new byte[raw.Length + pad];
            Buffer.BlockCopy(raw, 0, padded, 0, raw.Length);
            return padded;
        }

        // Empty snapshot: 6 bytes -> 8 bytes padded
        var emptyRaw = VisualsGlowWire.EncodeSnapshotChunks([], VisualsWire.MaxMessageBytes)[0];
        Assert.Equal(6, emptyRaw.Length);
        var emptyPadded = PadTo4(emptyRaw);
        Assert.Equal(8, emptyPadded.Length);
        Assert.True(VisualsGlowWire.TryDecodeSnapshot(emptyPadded, VisualsWire.MaxMessageBytes, out var reset0, out var recs0));
        Assert.True(reset0);
        Assert.Empty(recs0!);

        // 1-record snapshot: 26 bytes -> 28 bytes padded
        var snapRec = GlowWireRecord.FromGlow(10, WeaponGlow.Steady(FireOrange, 2.2f));
        var snapRaw = VisualsGlowWire.EncodeSnapshotChunks([snapRec], VisualsWire.MaxMessageBytes)[0];
        Assert.Equal(26, snapRaw.Length);
        var snapPadded = PadTo4(snapRaw);
        Assert.Equal(28, snapPadded.Length);
        Assert.True(VisualsGlowWire.TryDecodeSnapshot(snapPadded, VisualsWire.MaxMessageBytes, out var reset1, out var recs1));
        Assert.True(reset1);
        Assert.Equal([snapRec], recs1);

        // 2-record delta: 46 bytes -> 48 bytes padded
        var deltaRecs = new List<GlowWireRecord>
        {
            GlowWireRecord.FromGlow(10, WeaponGlow.Pulsing(IceBlue, 1.8f, 0.9f, 0.4f)),
            GlowWireRecord.Clear(20),
        };
        var deltaRaw = VisualsGlowWire.EncodeDeltaChunks(deltaRecs, VisualsWire.MaxMessageBytes)[0];
        Assert.Equal(46, deltaRaw.Length);
        var deltaPadded = PadTo4(deltaRaw);
        Assert.Equal(48, deltaPadded.Length);
        Assert.True(VisualsGlowWire.TryDecodeDelta(deltaPadded, VisualsWire.MaxMessageBytes, out var decodedDelta));
        Assert.Equal(deltaRecs, decodedDelta);

        // Non-zero byte in pad trailer MUST be rejected
        var badPad = (byte[])snapPadded.Clone();
        badPad[^1] = 0x01;
        Assert.False(VisualsGlowWire.TryDecodeSnapshot(badPad, VisualsWire.MaxMessageBytes, out _, out _));
        var badDeltaPad = (byte[])deltaPadded.Clone();
        badDeltaPad[^2] = 0xFF;
        Assert.False(VisualsGlowWire.TryDecodeDelta(badDeltaPad, VisualsWire.MaxMessageBytes, out _));

        // Wrong pad lengths (+1, +3, +4 zero bytes) MUST be rejected
        Assert.False(VisualsGlowWire.TryDecodeSnapshot([.. snapRaw, 0], VisualsWire.MaxMessageBytes, out _, out _));
        Assert.False(VisualsGlowWire.TryDecodeSnapshot([.. snapRaw, 0, 0, 0], VisualsWire.MaxMessageBytes, out _, out _));
        Assert.False(VisualsGlowWire.TryDecodeSnapshot([.. snapRaw, 0, 0, 0, 0], VisualsWire.MaxMessageBytes, out _, out _));

        // Non-multiple-of-4 MTU (46): 2 records = 46 B raw -> pads to 48 B > 46 B, so chunker must cap at 44 B (1 rec/chunk)!
        var chunks46 = VisualsGlowWire.EncodeSnapshotChunks(
            [GlowWireRecord.FromGlow(10, WeaponGlow.Steady(FireOrange)), GlowWireRecord.FromGlow(20, WeaponGlow.Steady(IceBlue))],
            46);
        Assert.Equal(2, chunks46.Count);
        foreach (var ch in chunks46) Assert.True(PadTo4(ch).Length <= 46);

        var dChunks46 = VisualsGlowWire.EncodeDeltaChunks(deltaRecs, 46);
        Assert.Equal(2, dChunks46.Count);
        foreach (var ch in dChunks46) Assert.True(PadTo4(ch).Length <= 46);

        // End-to-end remote client apply of 4-byte-padded snapshot + delta
        var clientHost = new MockGlowHost { IsClient = true, IsHosting = false, InGame = true, LocalPlayer = new EntityId(99) };
        VisualsRuntime.ResetGlows(clientHost);
        Assert.True(VisualsRuntime.OnGlowWireMessage(toServer: false, VisualsGlowWire.MsgSnapshot, snapPadded));
        Assert.Equal(FireOrange, Visuals.EffectiveHeldGlow(new EntityId(10))!.Value.Color);
        Assert.True(VisualsRuntime.OnGlowWireMessage(toServer: false, VisualsGlowWire.MsgDelta, deltaPadded));
        Assert.Equal(IceBlue, Visuals.EffectiveHeldGlow(new EntityId(10))!.Value.Color);
    }

    // ---- 3. Validation & Availability ----

    [Fact]
    public void Validation_rejects_bad_arguments_and_respects_availability()
    {
        Assert.Throws<ArgumentException>(() => Visuals.SetHeldGlow(EntityId.None, WeaponGlow.Steady(FireOrange)));
        Assert.Throws<ArgumentException>(() => Visuals.ClearHeldGlow(EntityId.None));
        Assert.Throws<ArgumentOutOfRangeException>(() => Visuals.SetHeldGlow(new EntityId(10), new WeaponGlow(FireOrange, Intensity: 0f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Visuals.SetHeldGlow(new EntityId(10), new WeaponGlow(FireOrange, Intensity: -2f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Visuals.SetHeldGlow(new EntityId(10), new WeaponGlow(FireOrange, Intensity: float.NaN)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Visuals.SetHeldGlow(new EntityId(10), new WeaponGlow(FireOrange, Intensity: float.PositiveInfinity)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Visuals.SetHeldGlow(new EntityId(10), new WeaponGlow(FireOrange, 1.5f, PulseSpeed: -0.5f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Visuals.SetHeldGlow(new EntityId(10), new WeaponGlow(FireOrange, 1.5f, 1f, PulseMinFactor: -0.1f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Visuals.SetHeldGlow(new EntityId(10), new WeaponGlow(FireOrange, 1.5f, 1f, PulseMinFactor: 1.1f)));

        // Dedicated server: available when server runtime is loaded even when NativeRenderGlowAvailable == false,
        // and unavailable when no game runtime is loaded (ConformanceTests / ServiceStartTests).
        _gHost.IsClient = false;
        _gHost.ServerAvailable = true;
        _gHost.NativeRenderGlowAvailable = false;
        Assert.True(Visuals.HeldGlowAvailable);
        _gHost.ServerAvailable = false;
        Assert.False(Visuals.HeldGlowAvailable);
        _gHost.ServerAvailable = true;

        // Hosted client with native renderer glow off -> unavailable
        _gHost.IsClient = true;
        _gHost.IsHosting = true;
        _gHost.NativeRenderGlowAvailable = false;
        Assert.False(Visuals.HeldGlowAvailable);
        Assert.Throws<KilnUnavailableException>(() => Visuals.SetHeldGlow(new EntityId(10), WeaponGlow.Steady(FireOrange)));
    }

    // ---- 4. Multi-Player Isolation, Priority Layering & Events ----

    [Fact]
    public void Multi_player_isolation_and_multi_mod_priority_layering()
    {
        var events = new List<(EntityId Entity, WeaponGlow? Glow)>();
        Action<EntityId, WeaponGlow?> handler = (e, g) => events.Add((e, g));
        Visuals.HeldGlowChanged += handler;
        try
        {
            var p1 = new EntityId(10);
            var p2 = new EntityId(20);
            var fire = WeaponGlow.Steady(FireOrange, 2.0f, clearOnUnequip: false, priority: 10);
            var ice = WeaponGlow.Pulsing(IceBlue, 1.5f, 0.8f, 0.4f, clearOnUnequip: false, priority: 5);
            var lower = WeaponGlow.Steady(PoisonGreen, 1.0f, clearOnUnequip: false, priority: 1);

            _callerOwner = 101;
            Visuals.SetHeldGlow(p1, fire);
            Visuals.SetHeldGlow(p2, ice);
            Assert.Equal(fire, Visuals.EffectiveHeldGlow(p1));
            Assert.Equal(ice, Visuals.EffectiveHeldGlow(p2));
            Assert.Equal(2, _gHost.BroadcastMessages.Count);
            Assert.Equal(2, events.Count);

            // Lower-priority mod on p1 does NOT override fire, sends NO delta, raises NO event
            _callerOwner = 102;
            Visuals.SetHeldGlow(p1, lower);
            Assert.Equal(fire, Visuals.EffectiveHeldGlow(p1));
            Assert.Equal(2, _gHost.BroadcastMessages.Count);
            Assert.Equal(2, events.Count);

            // Clearing higher-priority mod on p1 falls back to lower-priority mod and broadcasts delta; p2 untouched
            _callerOwner = 101;
            Visuals.ClearHeldGlow(p1);
            Assert.Equal(lower, Visuals.EffectiveHeldGlow(p1));
            Assert.Equal(ice, Visuals.EffectiveHeldGlow(p2));
            Assert.Equal(3, _gHost.BroadcastMessages.Count);
            Assert.Equal((p1, (WeaponGlow?)lower), events[^1]);

            // Unloading mod 102 clears p1 completely and sends clear delta
            VisualsRuntime.OnOwnerUnloaded(102);
            Assert.Null(Visuals.EffectiveHeldGlow(p1));
            Assert.Equal(ice, Visuals.EffectiveHeldGlow(p2));
            Assert.Equal((p1, (WeaponGlow?)null), events[^1]);
        }
        finally
        {
            Visuals.HeldGlowChanged -= handler;
        }
    }

    // ---- 5. Auto-Clear on Unequip / Weapon Switch ----

    [Fact]
    public void Auto_clears_on_unequip_and_weapon_switch_including_same_item_id_different_instance()
    {
        var p1 = new EntityId(10);
        var swordA = MakeItem(500, 1, 0xAABBCCDDu);
        var swordB = MakeItem(501, 1, 0xAABBCCDDu);  // same ItemId, different item instance!
        _gHost.HeldItems[10] = swordA;

        var events = new List<(EntityId, WeaponGlow?)>();
        Action<EntityId, WeaponGlow?> handler = (e, g) => events.Add((e, g));
        Visuals.HeldGlowChanged += handler;
        try
        {
            // Default ClearOnUnequip = true binds swordA
            var fire = new WeaponGlow(FireOrange, Intensity: 2.2f);
            Assert.True(fire.ClearOnUnequip);
            Visuals.SetHeldGlow(p1, fire);
            Assert.Equal(fire, Visuals.EffectiveHeldGlow(p1));

            // Holding same swordA across ticks keeps glow active
            VisualsRuntime.PumpGlows();
            VisualsRuntime.PumpGlows();
            Assert.Equal(fire, Visuals.EffectiveHeldGlow(p1));

            // Switching to swordB (even same ItemId!) auto-clears immediately
            _gHost.HeldItems[10] = swordB;
            _gHost.BroadcastMessages.Clear();
            VisualsRuntime.PumpGlows();
            Assert.Null(Visuals.EffectiveHeldGlow(p1));
            Assert.Single(_gHost.BroadcastMessages);
            Assert.True(VisualsGlowWire.TryDecodeDelta(_gHost.BroadcastMessages[0].Body, VisualsWire.MaxMessageBytes, out var clearMsg));
            Assert.True(clearMsg![0].IsClear && clearMsg[0].EntityId == 10);
            Assert.Equal((p1, (WeaponGlow?)null), events[^1]);

            // Unequipping to empty hand auto-clears too; lower-priority ClearOnUnequip=false survives as fallback!
            var persistent = WeaponGlow.Steady(IceBlue, 1.0f, clearOnUnequip: false, priority: 1);
            var transient = WeaponGlow.Steady(ShroudPink, 3.0f, clearOnUnequip: true, priority: 10);
            _callerOwner = 201;
            Visuals.SetHeldGlow(p1, persistent);
            _callerOwner = 202;
            Visuals.SetHeldGlow(p1, transient);
            Assert.Equal(transient, Visuals.EffectiveHeldGlow(p1));

            _gHost.HeldItems.Remove(10);  // unequipped (bare hands)
            VisualsRuntime.PumpGlows();
            Assert.Equal(persistent, Visuals.EffectiveHeldGlow(p1));
            Assert.Equal((p1, (WeaponGlow?)persistent), events[^1]);

            // Lazy bind: SetHeldGlow while unarmed binds when weapon arrives, then clears when removed
            _callerOwner = 203;
            var lazy = WeaponGlow.Steady(LightningViolet, 2.0f, clearOnUnequip: true, priority: 20);
            Visuals.SetHeldGlow(p1, lazy);
            VisualsRuntime.PumpGlows();  // still unarmed -> stays
            Assert.Equal(lazy, Visuals.EffectiveHeldGlow(p1));
            _gHost.HeldItems[10] = swordA;
            VisualsRuntime.PumpGlows();  // binds swordA -> stays
            Assert.Equal(lazy, Visuals.EffectiveHeldGlow(p1));
            _gHost.HeldItems.Remove(10);
            VisualsRuntime.PumpGlows();  // unequipped swordA -> auto-cleared back to persistent!
            Assert.Equal(persistent, Visuals.EffectiveHeldGlow(p1));
        }
        finally
        {
            Visuals.HeldGlowChanged -= handler;
        }
    }

    // ---- 6. Late-Joiner Snapshot, Remote Client Apply, Vanilla Safety, Hosted Dedup ----

    [Fact]
    public void Late_joiner_snapshot_sync_and_remote_client_application()
    {
        // Server sets glows on two players (with no ready Kiln peers yet -> vanilla client safety)
        _gHost.HasReadyGlowPeers = false;
        Visuals.SetHeldGlow(new EntityId(10), WeaponGlow.Steady(FireOrange, 2.0f, clearOnUnequip: false));
        Visuals.SetHeldGlow(new EntityId(20), WeaponGlow.Pulsing(IceBlue, 3.0f, 1.0f, 0.5f, clearOnUnequip: false));
        Assert.Empty(_gHost.BroadcastMessages);  // zero frames sent to vanilla-only peers

        // Late-joining Kiln peer connects and receives snapshot
        var peer = new object();
        VisualsRuntime.SendGlowSnapshotToPeer(peer);
        Assert.Single(_gHost.PeerMessages);
        var (_, msgId, snapBody) = _gHost.PeerMessages[0];
        Assert.Equal(VisualsGlowWire.MsgSnapshot, msgId);

        // Simulate remote Kiln client receiving snapshot + subsequent delta + spoofed client->server drop
        var clientHost = new MockGlowHost { IsClient = true, IsHosting = false, InGame = true, LocalPlayer = new EntityId(99) };
        VisualsRuntime.ResetGlows(clientHost);
        Assert.False(VisualsRuntime.OnGlowWireMessage(toServer: true, msgId, snapBody));
        Assert.True(VisualsRuntime.OnGlowWireMessage(toServer: false, msgId, snapBody));

        Assert.Equal(2, clientHost.NativeGlows.Count);
        Assert.Equal(FireOrange, Visuals.EffectiveHeldGlow(new EntityId(10))!.Value.Color);
        Assert.Equal(IceBlue, Visuals.EffectiveHeldGlow(new EntityId(20))!.Value.Color);

        // Delta clear removes entity 10 from native renderer
        var clearBytes = VisualsGlowWire.EncodeDeltaChunks([GlowWireRecord.Clear(10)], VisualsWire.MaxMessageBytes)[0];
        Assert.True(VisualsRuntime.OnGlowWireMessage(toServer: false, VisualsGlowWire.MsgDelta, clearBytes));
        Assert.Null(Visuals.EffectiveHeldGlow(new EntityId(10)));
        Assert.Single(clientHost.NativeGlows);

        // Client disconnect clears all synced native glows
        VisualsRuntime.OnGlowClientDisconnected();
        Assert.Empty(clientHost.NativeGlows);
        Assert.Null(Visuals.EffectiveHeldGlow(new EntityId(20)));
    }

    [Fact]
    public void Hosted_client_pushes_directly_and_local_preview_takes_precedence()
    {
        _gHost.IsClient = true;
        _gHost.IsHosting = true;
        _gHost.LocalPlayer = new EntityId(10);
        var serverGlow = WeaponGlow.Steady(FireOrange, 2.0f, clearOnUnequip: false);
        var previewGlow = WeaponGlow.Steady(ShroudPink, 4.0f, clearOnUnequip: false);

        Visuals.SetHeldGlow(new EntityId(10), serverGlow);
        Assert.Single(_gHost.NativeGlows);
        Assert.Equal(serverGlow.Rgb24, _gHost.NativeGlows.Values.Single().Rgb);

        // Loopback wire frame is ignored on hosting client (no duplicate set)
        var callsBefore = _gHost.NativeSetCalls;
        var deltaBytes = VisualsGlowWire.EncodeDeltaChunks([GlowWireRecord.FromGlow(10, serverGlow)], VisualsWire.MaxMessageBytes)[0];
        Assert.True(VisualsRuntime.OnGlowWireMessage(toServer: false, VisualsGlowWire.MsgDelta, deltaBytes));
        Assert.Equal(callsBefore, _gHost.NativeSetCalls);

        // Local preview overrides locally without broadcasting over the network
        _gHost.BroadcastMessages.Clear();
        Visuals.SetLocalHeldGlowPreview(previewGlow);
        Assert.Empty(_gHost.BroadcastMessages);
        Assert.Equal(previewGlow, Visuals.EffectiveHeldGlow(new EntityId(10)));
        Assert.Equal(previewGlow.Rgb24, _gHost.NativeGlows.Values.Single().Rgb);

        // Clearing local preview restores underlying server glow
        Visuals.ClearLocalHeldGlowPreview();
        Assert.Equal(serverGlow, Visuals.EffectiveHeldGlow(new EntityId(10)));
        Assert.Equal(serverGlow.Rgb24, _gHost.NativeGlows.Values.Single().Rgb);
    }

    // ---- 7. Disconnect, Despawn, World Session Reset & Server Stop ----

    [Fact]
    public void Disconnect_despawn_and_world_reset_clean_up_glows()
    {
        var p1 = new EntityId(10);
        var p2 = new EntityId(20);
        Visuals.SetHeldGlow(p1, WeaponGlow.Steady(FireOrange, clearOnUnequip: false));
        Visuals.SetHeldGlow(p2, WeaponGlow.Steady(PoisonGreen, clearOnUnequip: false));

        // Player disconnect purges p1 and broadcasts clear
        _gHost.BroadcastMessages.Clear();
        VisualsRuntime.PurgeGlowEntity(p1);
        Assert.Null(Visuals.EffectiveHeldGlow(p1));
        Assert.NotNull(Visuals.EffectiveHeldGlow(p2));
        Assert.Single(_gHost.BroadcastMessages);

        // Despawn poll clears p2 once absent from world
        _gHost.AliveEntities.Remove(20);
        for (var i = 0; i < 16; i++) VisualsRuntime.PumpGlows();
        Assert.Null(Visuals.EffectiveHeldGlow(p2));

        // Server stop clears remaining glows cleanly
        Visuals.SetHeldGlow(new EntityId(30), WeaponGlow.Steady(IceBlue, clearOnUnequip: false));
        VisualsRuntime.OnGlowServerStopping();
        Assert.Null(Visuals.EffectiveHeldGlow(new EntityId(30)));
    }

    [Fact]
    public void A_mod_retired_by_the_purge_cannot_set_a_new_glow()
    {
        var npc = new EntityId(20);
        _gHost.Generations[npc.Value] = 5;
        Visuals.SetHeldGlow(npc, WeaponGlow.Steady(PoisonGreen, clearOnUnequip: false));
        _gHost.Generations[npc.Value]++;
        var mod = HostAccess.CreateContext(new ModInfo("new", "new", "1.0.0", "."), 102, ".");
        var previous = HostAccess.Current;
        Action<EntityId, WeaponGlow?> retire = (_, _) => mod.Retire();
        Visuals.HeldGlowChanged += retire;
        try
        {
            _callerOwner = 102;
            HostAccess.Current = mod;
            // The purge retired the mod mid-call. A late call leaves the replacement alone.
            Visuals.SetHeldGlow(npc, WeaponGlow.Steady(IceBlue, clearOnUnequip: false));
            Assert.False(mod.Alive);
            Assert.Null(Visuals.EffectiveHeldGlow(npc));
        }
        finally
        {
            HostAccess.Current = previous;
            Visuals.HeldGlowChanged -= retire;
            mod.Retire();
        }
    }

    [Fact]
    public void A_glow_for_the_new_entity_before_the_poll_survives_it()
    {
        var npc = new EntityId(20);
        _gHost.Generations[npc.Value] = 5;
        Visuals.SetHeldGlow(npc, WeaponGlow.Steady(PoisonGreen, clearOnUnequip: false));
        _gHost.Generations[npc.Value]++;
        Visuals.SetHeldGlow(npc, WeaponGlow.Steady(PoisonGreen, clearOnUnequip: false));
        for (var i = 0; i < 16; i++) VisualsRuntime.PumpGlows();
        Assert.NotNull(Visuals.EffectiveHeldGlow(npc));
    }

    [Fact]
    public void An_entity_that_gets_a_despawned_ones_id_before_the_poll_has_none_of_its_glow()
    {
        var npc = new EntityId(20);
        _gHost.Generations[npc.Value] = 5;
        Visuals.SetHeldGlow(npc, WeaponGlow.Steady(PoisonGreen, clearOnUnequip: false));
        for (var i = 0; i < 16; i++) VisualsRuntime.PumpGlows();
        Assert.NotNull(Visuals.EffectiveHeldGlow(npc));  // the same one: kept
        _gHost.Generations[npc.Value] = 6;  // it despawned and another one has the id
        for (var i = 0; i < 16; i++) VisualsRuntime.PumpGlows();
        Assert.Null(Visuals.EffectiveHeldGlow(npc));
    }

    [Fact]
    public void Client_reconciles_synced_glows_after_transient_native_unavailable_recovery()
    {
        var snapBytes = VisualsGlowWire.EncodeSnapshotChunks(
        [
            GlowWireRecord.FromGlow(10, WeaponGlow.Steady(FireOrange, 2.0f)),
            GlowWireRecord.FromGlow(20, WeaponGlow.Pulsing(IceBlue, 3.0f, 0.9f, 0.4f)),
        ], VisualsWire.MaxMessageBytes)[0];

        // Remote client receives snapshot while native mesh glow is transiently unavailable (e.g. >600 presents before
        // first Model_GBuffer compile); synced glows are retained and reconciled once native recovers.
        var clientHost = new MockGlowHost
        {
            IsClient = true,
            IsHosting = false,
            InGame = true,
            ClientWorldSession = 5,
            LocalPlayer = new EntityId(99),
            NativeRenderGlowAvailable = false,
        };
        VisualsRuntime.ResetGlows(clientHost);
        Assert.True(VisualsRuntime.OnGlowWireMessage(toServer: false, VisualsGlowWire.MsgSnapshot, snapBytes));
        Assert.Empty(clientHost.NativeGlows);
        Assert.Equal(FireOrange, Visuals.EffectiveHeldGlow(new EntityId(10))!.Value.Color);

        // Pump while still unavailable: remains pending without pushing
        VisualsRuntime.PumpGlowClient();
        Assert.Empty(clientHost.NativeGlows);

        // Native shader patcher recovers: PumpGlowClient pushes all pending synced glows once
        clientHost.NativeRenderGlowAvailable = true;
        VisualsRuntime.PumpGlowClient();
        Assert.Equal(2, clientHost.NativeGlows.Count);
        Assert.Equal(2, clientHost.NativeSetCalls);

        // Subsequent steady-state ticks do not re-push
        VisualsRuntime.PumpGlowClient();
        Assert.Equal(2, clientHost.NativeSetCalls);
    }
}
