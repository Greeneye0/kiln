// SPDX-License-Identifier: MIT
// Focused regression tests for per-slot gear visibility (PlayerGearSlots, PlayerGearVisibility,
// PlayerStates.GearVisibilityOf / SetGearVisibility, Player.HideGear / ShowGear / SetGearVisibility,
// native table marshaling, older-table graceful refusal, session identity, bit preservation, and persistence).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.PlayerTests;

[Collection("gear visibility")]
public sealed class PlayerGearVisibilityTests : IDisposable
{
    private sealed class FakeRoster : IPlayerDirectory
    {
        public bool Available { get; set; } = true;
        public Dictionary<uint, Player> ByEntity { get; } = new();
        public Dictionary<uint, Guid> Characters { get; } = new();

        public Player? Find(EntityId entity) => ByEntity.TryGetValue(entity.Value, out var p) ? p : null;
        public IReadOnlyList<Player> InGame => ByEntity.Values.Where(p => p.InGame).ToList();
        public Guid CharacterOf(Player player) => Characters.TryGetValue(player.Entity.Value, out var g) ? g : Guid.Empty;
    }

    private sealed class FakeCharacterStore : ServiceCharacterData.IStore
    {
        public readonly Dictionary<(string Service, ulong Account, Guid Id), string> Data = new();
        public int Writes { get; private set; }

        public string? Get(string service, ulong account, Guid characterId) =>
            Data.TryGetValue((service, account, characterId), out var v) ? v : null;

        public bool Set(string service, ulong account, Guid characterId, string json)
        {
            Writes++;
            Data[(service, account, characterId)] = json;
            return true;
        }

        public bool Remove(string service, ulong account, Guid characterId) =>
            Data.Remove((service, account, characterId));
    }

    private sealed class FakeGearBackend : PlayerGearVisibilityRuntime.IBackend
    {
        public bool TablePresent { get; set; } = true;
        public bool CapabilityAvailable { get; set; } = true;
        public bool ServerWorldLive { get; set; } = true;
        public string? UnavailableReason { get; set; }

        // Full 32-bit raw PlayerState.playerStateMask per entity (bits 20..24 are Hide*; 0..19 and 25..31 unrelated).
        public readonly Dictionary<uint, uint> RawMasks = new();
        public bool DeferDelivery { get; set; }
        public bool? NextKept { get; set; } = true;
        public bool? NextSaveTracked { get; set; } = false;
        public bool? NextReplicationTracked { get; set; } = true;
        public PlayerGearVisibilityStatus? ForceStatus { get; set; }
        public string? ForceReason { get; set; }
        public int SubmitReturnCode { get; set; } = PlayerStates.Native.Ok;
        public int SubmitCalls { get; private set; }
        public readonly List<Action> Deferred = [];

        public static uint HideMaskToRaw(PlayerGearSlots slots) => ((uint)slots & 0x1Fu) << 20;
        public static PlayerGearSlots RawToHideMask(uint raw) => (PlayerGearSlots)((raw >> 20) & 0x1Fu);

        public PlayerGearVisibility? Read(EntityId entity)
        {
            if (!RawMasks.TryGetValue(entity.Value, out var raw)) return null;
            return new PlayerGearVisibility(PlayerGearSlots.All, RawToHideMask(raw), PlayerStateOrigin.Server);
        }

        public int Submit(ulong owner, EntityId entity, PlayerGearSlots slots, PlayerGearSlots hidden,
            Action<PlayerGearVisibilityRuntime.RawWriteOutcome> onDone)
        {
            SubmitCalls++;
            if (SubmitReturnCode != PlayerStates.Native.Ok) return SubmitReturnCode;
            void Deliver()
            {
                if (ForceStatus is { } forced)
                {
                    onDone(new PlayerGearVisibilityRuntime.RawWriteOutcome(
                        entity, slots, hidden & slots, null, null, forced, ForceReason ?? "forced failure",
                        null, NextSaveTracked, NextReplicationTracked));
                    return;
                }
                if (!RawMasks.TryGetValue(entity.Value, out var beforeRaw))
                {
                    onDone(new PlayerGearVisibilityRuntime.RawWriteOutcome(
                        entity, slots, hidden & slots, null, null, PlayerGearVisibilityStatus.NoComponent,
                        "entity has no PlayerState", null, NextSaveTracked, NextReplicationTracked));
                    return;
                }
                var clearRaw = HideMaskToRaw(slots);
                var setRaw = HideMaskToRaw(hidden & slots);
                var afterRaw = (beforeRaw & ~clearRaw) | setRaw;
                var beforeHidden = RawToHideMask(beforeRaw);
                var afterHidden = RawToHideMask(afterRaw);
                if (afterRaw == beforeRaw)
                {
                    onDone(new PlayerGearVisibilityRuntime.RawWriteOutcome(
                        entity, slots, hidden & slots, beforeHidden, afterHidden, PlayerGearVisibilityStatus.Unchanged,
                        null, null, NextSaveTracked, NextReplicationTracked));
                    return;
                }
                RawMasks[entity.Value] = afterRaw;
                onDone(new PlayerGearVisibilityRuntime.RawWriteOutcome(
                    entity, slots, hidden & slots, beforeHidden, afterHidden, PlayerGearVisibilityStatus.Written,
                    null, NextKept, NextSaveTracked, NextReplicationTracked));
            }
            if (DeferDelivery) Deferred.Add(Deliver);
            else Deliver();
            return PlayerStates.Native.Ok;
        }

        public void Flush()
        {
            var batch = Deferred.ToList();
            Deferred.Clear();
            foreach (var action in batch) action();
        }
    }

    private sealed class TickBackend : IKilnBackend
    {
        public bool TickThread { get; set; } = true;
        public bool ServerWorldThread { get; set; } = true;
        public Dictionary<string, nint> Tables { get; } = new(StringComparer.Ordinal);
        public string Version => "test";
        public bool IsTickThread => TickThread;
        public bool OnServerWorldThread => ServerWorldThread;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => Tables.TryGetValue(name, out var p) ? p : 0;
    }

    private readonly IKilnBackend _savedBackend;
    private readonly IPlayerDirectory _savedRoster;
    private readonly ServiceCharacterData.IStore? _savedStore;
    private readonly TickBackend _tick;
    private readonly FakeRoster _roster;
    private readonly FakeCharacterStore _store;
    private readonly FakeGearBackend _gear;

    public PlayerGearVisibilityTests()
    {
        _savedBackend = Backend.Current;
        _savedRoster = PlayerIdentity.Roster;
        _savedStore = ServiceCharacterData.Store;
        _tick = new TickBackend();
        _roster = new FakeRoster();
        _store = new FakeCharacterStore();
        _gear = new FakeGearBackend();
        Backend.Current = _tick;
        PlayerIdentity.Roster = _roster;
        ServiceCharacterData.Store = _store;
        PlayerGearVisibilityRuntime.ResetForTests();
        PlayerGearVisibilityRuntime.CurrentBackend = _gear;
    }

    public void Dispose()
    {
        PlayerGearVisibilityRuntime.ResetForTests();
        ServiceCharacterData.Store = _savedStore;
        ServiceCharacterData.ResetForTests();
        PlayerIdentity.Roster = _savedRoster;
        Backend.Current = _savedBackend;
    }

    private Player AddPlayer(uint entity, ulong account, Guid characterId, uint handle, ulong joinedStep, uint rawMask = 0xFE0FFFFFu)
    {
        var p = new Player
        {
            Entity = new EntityId(entity),
            Slot = (int)(entity - 1),
            Name = $"Tester{entity}",
            State = PlayerState.InGame,
            AccountId = account,
            SteamId = 76561198000000000UL + account,
            Handle = handle,
            JoinedStep = joinedStep,
        };
        _roster.ByEntity[entity] = p;
        if (characterId != Guid.Empty) _roster.Characters[entity] = characterId;
        else _roster.Characters.Remove(entity);
        _gear.RawMasks[entity] = rawMask;
        return p;
    }

    [Fact]
    public async Task Hide_and_show_each_slot_individually_and_batch_preserving_unrelated_bits()
    {
        const uint unrelated = 0xFE0FFFFFu;  // bits 0..19 and 25..31 all set
        var charId = Guid.NewGuid();
        var player = AddPlayer(1, 0x101, charId, handle: 0x40, joinedStep: 10, rawMask: unrelated);

        foreach (var slot in new[] { PlayerGearSlots.Helmet, PlayerGearSlots.UpperBody, PlayerGearSlots.LowerBody, PlayerGearSlots.Feet, PlayerGearSlots.Gloves })
        {
            var hide = await player.HideGear(slot);
            Assert.True(hide.Ok);
            Assert.True(hide.Changed);
            Assert.Null(hide.Reason);
            Assert.Equal(PlayerGearVisibilityStatus.Written, hide.Status);
            Assert.Equal(slot, hide.AfterHidden);
            Assert.True(hide.Kept);
            Assert.True(hide.ReplicationTracked);
            Assert.True(hide.Persisted);
            Assert.Equal(unrelated, _gear.RawMasks[1] & ~(0x1Fu << 20));
            Assert.True(player.GearVisibility!.Value.IsHidden(slot));
            Assert.Equal(true, player.GearVisibility!.Value.CheckHidden(slot));

            var show = await player.ShowGear(slot);
            Assert.True(show.Ok);
            Assert.True(show.Changed);
            Assert.Equal(PlayerGearSlots.None, show.AfterHidden);
            Assert.Equal(unrelated, _gear.RawMasks[1]);
            Assert.True(player.GearVisibility!.Value.IsShown(slot));
            Assert.Equal(false, player.GearVisibility!.Value.CheckHidden(slot));
        }

        // Atomic batch update: hide Helmet & Gloves, show UpperBody; leave LowerBody & Feet untouched.
        _gear.RawMasks[1] = unrelated | FakeGearBackend.HideMaskToRaw(PlayerGearSlots.UpperBody | PlayerGearSlots.LowerBody);
        var batch = await player.SetGearVisibility(
            PlayerGearSlots.Helmet | PlayerGearSlots.UpperBody | PlayerGearSlots.Gloves,
            PlayerGearSlots.Helmet | PlayerGearSlots.Gloves);
        Assert.True(batch.Ok);
        Assert.True(batch.Changed);
        Assert.Equal(PlayerGearSlots.UpperBody | PlayerGearSlots.LowerBody, batch.BeforeHidden);
        Assert.Equal(PlayerGearSlots.Helmet | PlayerGearSlots.LowerBody | PlayerGearSlots.Gloves, batch.AfterHidden);
        Assert.Equal(unrelated, _gear.RawMasks[1] & ~(0x1Fu << 20));

        // Idempotent repeat returns Unchanged with Changed == false and Ok == true.
        var again = await player.HideGear(PlayerGearSlots.Helmet | PlayerGearSlots.Gloves);
        Assert.True(again.Ok);
        Assert.False(again.Changed);
        Assert.Equal(PlayerGearVisibilityStatus.Unchanged, again.Status);
        Assert.Null(again.Reason);
    }

    [Fact]
    public async Task Stale_player_snapshot_and_slot_reuse_are_rejected_without_touching_new_occupant()
    {
        const uint unrelated = 0x00001234u;
        var charA = Guid.NewGuid();
        var charB = Guid.NewGuid();
        var playerA = AddPlayer(1, 0x101, charA, handle: 0x40, joinedStep: 10, rawMask: unrelated);
        var refA = (PlayerRef)playerA;

        // Player A leaves and Player B takes the exact same entity slot (EntityId 1).
        var playerB = AddPlayer(1, 0x202, charB, handle: 0x80, joinedStep: 50, rawMask: unrelated);

        var rSnap = await playerA.HideGear(PlayerGearSlots.Helmet);
        Assert.False(rSnap.Ok);
        Assert.Equal(PlayerGearVisibilityStatus.StaleSession, rSnap.Status);
        Assert.NotNull(rSnap.Reason);
        Assert.Null(rSnap.Persisted);
        Assert.Equal(0, _gear.SubmitCalls);
        Assert.Equal(unrelated, _gear.RawMasks[1]);  // Player B untouched!

        var rRef = await PlayerStates.SetGearVisibility(refA, PlayerGearSlots.Helmet, hidden: true);
        Assert.False(rRef.Ok);
        Assert.Equal(PlayerGearVisibilityStatus.StaleSession, rRef.Status);
        Assert.Equal(0, _gear.SubmitCalls);
        Assert.Equal(unrelated, _gear.RawMasks[1]);

        // Player B's own live snapshot works cleanly.
        var rB = await playerB.HideGear(PlayerGearSlots.Gloves);
        Assert.True(rB.Ok);
        Assert.Equal(PlayerGearSlots.Gloves, playerB.GearVisibility!.Value.Hidden);
        Assert.Null(_store.Get(PlayerGearVisibilityRuntime.PersistService, 0x101, charA));
        Assert.NotNull(_store.Get(PlayerGearVisibilityRuntime.PersistService, 0x202, charB));
    }

    [Fact]
    public async Task Person_only_PlayerRef_resolves_current_session_and_rejects_offline_ref()
    {
        var charId = Guid.NewGuid();
        var player = AddPlayer(3, 0x303, charId, handle: 0x42, joinedStep: 20);
        var personRef = new PlayerRef(player.SteamId, charId, EntityRef.None);

        var ok = await PlayerStates.SetGearVisibility(personRef, PlayerGearSlots.Feet, hidden: true);
        Assert.True(ok.Ok);
        Assert.Equal(new EntityId(3), ok.Entity);
        Assert.True(player.GearVisibility!.Value.IsHidden(PlayerGearSlots.Feet));

        // Offline person ref fails cleanly with StaleSession.
        var offlineRef = new PlayerRef(76561198999999999UL, Guid.NewGuid(), EntityRef.None);
        var off = await PlayerStates.SetGearVisibility(offlineRef, PlayerGearSlots.Feet, hidden: true);
        Assert.False(off.Ok);
        Assert.Equal(PlayerGearVisibilityStatus.StaleSession, off.Status);
        Assert.Equal(EntityId.None, off.Entity);

        // PlayerRef.None fails cleanly with StaleSession.
        var none = await PlayerStates.SetGearVisibility(PlayerRef.None, PlayerGearSlots.Feet, hidden: true);
        Assert.False(none.Ok);
        Assert.Equal(PlayerGearVisibilityStatus.StaleSession, none.Status);
    }

    [Fact]
    public void Arguments_thread_capability_and_server_authority_are_enforced_synchronously()
    {
        var p = AddPlayer(1, 0x101, Guid.NewGuid(), handle: 0x40, joinedStep: 10);

        Assert.Throws<ArgumentException>(() => { _ = PlayerStates.SetGearVisibility(EntityId.None, PlayerGearSlots.Helmet, true); });
        Assert.Throws<ArgumentException>(() => { _ = PlayerStates.SetGearVisibility(new EntityId(2048), PlayerGearSlots.Helmet, true); });
        Assert.Throws<ArgumentNullException>(() => { _ = PlayerStates.SetGearVisibility((Player)null!, PlayerGearSlots.Helmet, true); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = p.SetGearVisibility(PlayerGearSlots.None, true); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = p.SetGearVisibility((PlayerGearSlots)(1u << 5), true); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = p.SetGearVisibility(PlayerGearSlots.Helmet, (PlayerGearSlots)(1u << 6)); });

        // Off tick thread -> InvalidOperationException (both read and write).
        _tick.TickThread = false;
        Assert.Throws<InvalidOperationException>(() => _ = PlayerStates.GearVisibilityOf(p.Entity));
        Assert.Throws<InvalidOperationException>(() => { _ = p.HideGear(PlayerGearSlots.Helmet); });
        _tick.TickThread = true;

        // Capability off -> KilnUnavailableException naming players.gear_visibility.
        _gear.CapabilityAvailable = false;
        var unavail = Assert.Throws<KilnUnavailableException>(() => { _ = p.HideGear(PlayerGearSlots.Helmet); });
        Assert.Equal(PlayerStates.GearVisibilityCapability, unavail.Capability);
        _gear.CapabilityAvailable = true;

        // Joined client / no live server world -> InvalidOperationException.
        _gear.ServerWorldLive = false;
        Assert.Throws<InvalidOperationException>(() => { _ = p.HideGear(PlayerGearSlots.Helmet); });
    }

    [Fact]
    public async Task Persistence_survives_rejoin_in_different_slot_restart_and_separates_characters_on_same_account()
    {
        const ulong account = 0xABCDEF01UL;
        var char1 = Guid.NewGuid();
        var char2 = Guid.NewGuid();

        // Character 1 hides Helmet and UpperBody.
        var p1 = AddPlayer(1, account, char1, handle: 0x40, joinedStep: 10, rawMask: 0x00000005u);
        var w1 = await p1.HideGear(PlayerGearSlots.Helmet | PlayerGearSlots.UpperBody);
        Assert.True(w1.Ok);
        Assert.True(w1.Persisted);

        // Character 1 disconnects. Character 2 (SAME account!) joins in slot 1 with default flags (0 hidden).
        _roster.ByEntity.Clear();
        _roster.Characters.Clear();
        _gear.RawMasks.Clear();
        var p2 = AddPlayer(1, account, char2, handle: 0x80, joinedStep: 30, rawMask: 0x00000007u);
        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        Assert.Equal(PlayerGearSlots.None, p2.GearVisibility!.Value.Hidden);  // char2 never inherits char1!

        // Simulate server restart: world changed clears all in-memory session state, store retains sidecar JSON.
        PlayerGearVisibilityRuntime.OnWorldChanged();
        _roster.ByEntity.Clear();
        _roster.Characters.Clear();
        _gear.RawMasks.Clear();

        // Character 1 rejoins in a DIFFERENT entity slot (EntityId 4) with stock game reset flags (0 hidden, unrelated bits set).
        var p1Back = AddPlayer(4, account, char1, handle: 0xC3, joinedStep: 100, rawMask: 0xAA000009u);
        Assert.Equal(PlayerGearSlots.None, p1Back.GearVisibility!.Value.Hidden);

        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        Assert.Equal(PlayerGearSlots.Helmet | PlayerGearSlots.UpperBody, p1Back.GearVisibility!.Value.Hidden);
        Assert.Equal(0xAA000009u, _gear.RawMasks[4] & ~(0x1Fu << 20));  // unrelated bits preserved on replay!

        // Calling ReplayPendingJoins again in the same session does not spam redundant writes.
        var callsAfterReplay = _gear.SubmitCalls;
        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        Assert.Equal(callsAfterReplay, _gear.SubmitCalls);
    }

    [Fact]
    public async Task External_in_game_toggle_updates_persisted_state_at_staging_without_clobbering_inflight_writes()
    {
        var charId = Guid.NewGuid();
        var p = AddPlayer(2, 0x555, charId, handle: 0x41, joinedStep: 15, rawMask: 0u);
        var res = await p.HideGear(PlayerGearSlots.Helmet | PlayerGearSlots.Gloves);
        Assert.True(res.Persisted);

        // Player manually un-hides Helmet in the stock game UI while online -> live PlayerState now has only Gloves hidden.
        _gear.RawMasks[2] = FakeGearBackend.HideMaskToRaw(PlayerGearSlots.Gloves);
        PlayerGearVisibilityRuntime.OnStaging();

        var saved = PlayerGearVisibilityRuntime.Parse(_store.Get(PlayerGearVisibilityRuntime.PersistService, 0x555, charId));
        Assert.NotNull(saved);
        Assert.Equal((uint)(PlayerGearSlots.Helmet | PlayerGearSlots.Gloves), saved.Specified);
        Assert.Equal((uint)PlayerGearSlots.Gloves, saved.Hidden);

        // While a write is in-flight, staging must NOT overwrite persisted state with the pre-write live bits.
        _gear.DeferDelivery = true;
        var pending = p.HideGear(PlayerGearSlots.Feet);
        _gear.RawMasks[2] = 0u;  // pre-write state
        PlayerGearVisibilityRuntime.OnStaging();
        var duringFlight = PlayerGearVisibilityRuntime.Parse(_store.Get(PlayerGearVisibilityRuntime.PersistService, 0x555, charId));
        Assert.Equal((uint)PlayerGearSlots.Gloves, duringFlight!.Hidden);  // untouched during flight
        _gear.Flush();
        var done = await pending;
        Assert.True(done.Ok);
        Assert.True(done.Persisted);
    }

    [Fact]
    public async Task Overwritten_by_game_or_missing_character_id_reports_honest_persistence_false()
    {
        // Case 1: Game program overwrote our bits next step (Kept == false) -> Persisted must be false, nothing written to store.
        var charId = Guid.NewGuid();
        var p1 = AddPlayer(1, 0x701, charId, handle: 0x40, joinedStep: 10, rawMask: 0u);
        _gear.NextKept = false;
        var overwritten = await p1.HideGear(PlayerGearSlots.Helmet);
        Assert.True(overwritten.Ok);
        Assert.Equal(false, overwritten.Kept);
        Assert.Equal(false, overwritten.Persisted);
        Assert.Null(_store.Get(PlayerGearVisibilityRuntime.PersistService, 0x701, charId));

        // Case 2: Character without a stable CharacterId (Guid.Empty) -> live write succeeds, Persisted == false.
        _gear.NextKept = true;
        var pNoId = AddPlayer(2, 0x702, Guid.Empty, handle: 0x41, joinedStep: 11, rawMask: 0u);
        var sessionOnly = await pNoId.HideGear(PlayerGearSlots.Gloves);
        Assert.True(sessionOnly.Ok);
        Assert.Equal(false, sessionOnly.Persisted);
        Assert.Equal(0, _store.Writes);

        // Case 3: Guarded native fault -> Ok == false, Persisted == null, non-empty Reason.
        _gear.ForceStatus = PlayerGearVisibilityStatus.Faulted;
        _gear.ForceReason = "reading PlayerState faulted";
        var faulted = await p1.HideGear(PlayerGearSlots.Helmet);
        Assert.False(faulted.Ok);
        Assert.Equal(PlayerGearVisibilityStatus.Faulted, faulted.Status);
        Assert.Equal("reading PlayerState faulted", faulted.Reason);
        Assert.Null(faulted.Persisted);
        Assert.Contains("Faulted", faulted.DisplayName);
    }

    [Fact]
    public void Snapshot_helpers_and_DisplayName_are_never_null_and_validate_slots()
    {
        var unknown = new PlayerGearVisibility(PlayerGearSlots.None, PlayerGearSlots.None, PlayerStateOrigin.Server);
        Assert.Equal("Unknown", unknown.DisplayName);
        Assert.Null(unknown.CheckHidden(PlayerGearSlots.Helmet));
        Assert.False(unknown.IsHidden(PlayerGearSlots.Helmet));
        Assert.False(unknown.IsShown(PlayerGearSlots.Helmet));

        var shown = new PlayerGearVisibility(PlayerGearSlots.All, PlayerGearSlots.None, PlayerStateOrigin.Server);
        Assert.Equal("All shown", shown.DisplayName);
        Assert.Equal(PlayerGearSlots.All, shown.Shown);

        var partial = new PlayerGearVisibility(PlayerGearSlots.All, PlayerGearSlots.Helmet | PlayerGearSlots.Gloves, PlayerStateOrigin.Replicated);
        Assert.Equal("Hidden: Helmet, Gloves", partial.DisplayName);
        Assert.True(partial.IsHidden(PlayerGearSlots.Helmet | PlayerGearSlots.Gloves));
        Assert.True(partial.IsShown(PlayerGearSlots.UpperBody | PlayerGearSlots.LowerBody | PlayerGearSlots.Feet));
        Assert.Throws<ArgumentOutOfRangeException>(() => partial.CheckHidden(PlayerGearSlots.Helmet | PlayerGearSlots.Gloves));
        Assert.Throws<ArgumentOutOfRangeException>(() => partial.CheckHidden(PlayerGearSlots.None));
        Assert.Throws<ArgumentOutOfRangeException>(() => partial.IsHidden((PlayerGearSlots)(1u << 7)));
    }

    // ---- Real unmanaged native-table marshaling & older-DLL header.size test ----

    private static uint s_nativeRawMask;
    private static int s_nativeWriteCalls;
    private static ulong s_lastOwner;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int FakeNativeRead(uint entity, PlayerGearVisibilityRuntime.NativeVisibility* out_)
    {
        if (out_ == null || out_->Size < (uint)sizeof(PlayerGearVisibilityRuntime.NativeVisibility)) return 1;
        if (entity != 1) return PlayerStates.Native.NotFound;
        out_->World = 0;  // Server
        out_->Known = (uint)PlayerGearSlots.All;
        out_->Hidden = (s_nativeRawMask >> 20) & (uint)PlayerGearSlots.All;
        return PlayerStates.Native.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int FakeNativeWrite(ulong owner, uint entity, PlayerStates.Native.InputSessionData* session,
        uint mask, uint hidden, delegate* unmanaged[Cdecl]<PlayerGearVisibilityRuntime.NativeWriteResult*, void*, void> cb,
        void* user, ulong* ticket)
    {
        s_nativeWriteCalls++;
        s_lastOwner = owner;
        if (ticket != null) *ticket = 42;
        if (entity != 1) return PlayerStates.Native.NotFound;
        var before = (s_nativeRawMask >> 20) & (uint)PlayerGearSlots.All;
        var clearRaw = (mask & (uint)PlayerGearSlots.All) << 20;
        var setRaw = (hidden & mask & (uint)PlayerGearSlots.All) << 20;
        var next = (s_nativeRawMask & ~clearRaw) | setRaw;
        var changed = next != s_nativeRawMask;
        s_nativeRawMask = next;
        var after = (next >> 20) & (uint)PlayerGearSlots.All;
        if (cb != null)
        {
            var r = new PlayerGearVisibilityRuntime.NativeWriteResult
            {
                Size = (uint)sizeof(PlayerGearVisibilityRuntime.NativeWriteResult),
                Status = changed ? (uint)PlayerGearVisibilityStatus.Written : (uint)PlayerGearVisibilityStatus.Unchanged,
                Entity = entity,
                Mask = mask,
                Requested = hidden & mask,
                BeforeHidden = before,
                AfterHidden = after,
                Flags = (1u << 0) | (1u << 2) | (1u << 3) | (1u << 4) | (1u << 5),  // BITS_KNOWN | REPLICATED | CHECKED | KEPT | READ
                Steps = 2,
            };
            cb(&r, user);
        }
        return PlayerStates.Native.Ok;
    }

    [Fact]
    public unsafe void Native_abi_structs_match_header_sizes_and_older_table_size_is_refused_gracefully()
    {
        Assert.Equal(16, sizeof(PlayerGearVisibilityRuntime.NativeVisibility));
        Assert.Equal(56, sizeof(PlayerGearVisibilityRuntime.NativeWriteResult));
        Assert.Equal(sizeof(PlayerStates.Native.Table) + 2 * sizeof(nint), sizeof(PlayerGearVisibilityRuntime.NativeGearTable));

        // Publish an older kiln.playerstate table whose header.size stops at ReadInput (no gear visibility slots).
        var oldTable = (PlayerStates.Native.Table*)NativeMemory.AllocZeroed((nuint)sizeof(PlayerStates.Native.Table));
        try
        {
            oldTable->Header = new ServiceHeader { Size = (uint)sizeof(PlayerStates.Native.Table), Version = 1 };
            _tick.Tables["kiln.playerstate"] = (nint)oldTable;
            PlayerGearVisibilityRuntime.ResetForTests();

            Assert.Null(PlayerStates.GearVisibilityOf(new EntityId(1)));
            var ex = Assert.Throws<KilnUnavailableException>(() => { _ = PlayerStates.SetGearVisibility(new EntityId(1), PlayerGearSlots.Helmet, true); });
            Assert.Equal(PlayerStates.GearVisibilityCapability, ex.Capability);
        }
        finally
        {
            NativeMemory.Free(oldTable);
        }
    }

    [Fact]
    public unsafe void Native_table_read_and_write_round_trip_through_unmanaged_callback()
    {
        var table = (PlayerGearVisibilityRuntime.NativeGearTable*)NativeMemory.AllocZeroed((nuint)sizeof(PlayerGearVisibilityRuntime.NativeGearTable));
        try
        {
            table->Base.Header = new ServiceHeader { Size = (uint)sizeof(PlayerGearVisibilityRuntime.NativeGearTable), Version = 1 };
            table->GearVisibility = &FakeNativeRead;
            table->SetGearVisibility = &FakeNativeWrite;
            _tick.Tables["kiln.playerstate"] = (nint)table;
            s_nativeRawMask = 0xFE0FFFFFu;
            s_nativeWriteCalls = 0;
            PlayerGearVisibilityRuntime.ResetForTests();

            var vis = PlayerStates.GearVisibilityOf(new EntityId(1));
            Assert.NotNull(vis);
            Assert.Equal(PlayerGearSlots.All, vis.Value.Known);
            Assert.Equal(PlayerGearSlots.None, vis.Value.Hidden);
            Assert.Equal(PlayerStateOrigin.Server, vis.Value.Source);
            Assert.Null(PlayerStates.GearVisibilityOf(new EntityId(9)));

            PlayerGearVisibilityRuntime.RawWriteOutcome? captured = null;
            var rc = PlayerGearVisibilityRuntime.CurrentBackend.Submit(
                77, new EntityId(1), PlayerGearSlots.Helmet | PlayerGearSlots.Gloves,
                PlayerGearSlots.Helmet | PlayerGearSlots.Gloves, r => captured = r);
            Assert.Equal(PlayerStates.Native.Ok, rc);
            Assert.Equal(1, s_nativeWriteCalls);
            Assert.Equal(77UL, s_lastOwner);
            Assert.NotNull(captured);
            Assert.Equal(PlayerGearVisibilityStatus.Written, captured.Value.Status);
            Assert.Equal(PlayerGearSlots.None, captured.Value.BeforeHidden);
            Assert.Equal(PlayerGearSlots.Helmet | PlayerGearSlots.Gloves, captured.Value.AfterHidden);
            Assert.Equal(true, captured.Value.Kept);
            Assert.Equal(true, captured.Value.ReplicationTracked);
            Assert.Equal(false, captured.Value.SaveTracked);
            // Unrelated bits 0..19 and 25..31 preserved intact.
            Assert.Equal(0xFE0FFFFFu, s_nativeRawMask & ~(0x1Fu << 20));
        }
        finally
        {
            NativeMemory.Free(table);
        }
    }

    [Fact]
    public async Task Person_only_PlayerRef_does_not_write_wrong_character_on_same_account()
    {
        var charA = Guid.NewGuid();
        var charB = Guid.NewGuid();
        var live = AddPlayer(1, 9001, charB, handle: 0x100, joinedStep: 10);

        var wantedCharA = new PlayerRef(live.SteamId, charA, EntityRef.None);
        var res = await PlayerStates.SetGearVisibility(wantedCharA, PlayerGearSlots.Helmet, hidden: true);
        Assert.Equal(PlayerGearVisibilityStatus.StaleSession, res.Status);
        Assert.False(res.Ok);
        Assert.Equal(0, _gear.SubmitCalls);
        Assert.Equal(0xFE0FFFFFu, _gear.RawMasks[live.Entity.Value]);

        var wantedCharB = new PlayerRef(live.SteamId, charB, EntityRef.None);
        var ok = await PlayerStates.SetGearVisibility(wantedCharB, PlayerGearSlots.Helmet, hidden: true);
        Assert.True(ok.Ok);
        Assert.Equal(PlayerGearVisibilityStatus.Written, ok.Status);
        Assert.Equal(1, _gear.SubmitCalls);
    }

    [Fact]
    public void Public_surface_carries_required_server_thread_and_capability_attributes()
    {
        Assert.True(typeof(IKilnResult).IsAssignableFrom(typeof(PlayerGearVisibilityResult)));
        Assert.NotNull(typeof(PlayerGearVisibilityResult).GetCustomAttributes(typeof(ServerOnlyAttribute), false).SingleOrDefault());

        var readMethod = typeof(PlayerStates).GetMethod(nameof(PlayerStates.GearVisibilityOf))!;
        Assert.NotNull(readMethod.GetCustomAttributes(typeof(TickThreadOnlyAttribute), false).SingleOrDefault());

        var readProp = typeof(Player).GetProperty(nameof(Player.GearVisibility))!;
        Assert.NotNull(readProp.GetCustomAttributes(typeof(TickThreadOnlyAttribute), false).SingleOrDefault());

        var writeMethods = typeof(PlayerStates).GetMethods()
            .Where(m => m.Name == nameof(PlayerStates.SetGearVisibility))
            .Concat(typeof(Player).GetMethods().Where(m => m.Name is nameof(Player.SetGearVisibility) or nameof(Player.HideGear) or nameof(Player.ShowGear)))
            .ToArray();
        Assert.Equal(10, writeMethods.Length);
        foreach (var m in writeMethods)
        {
            Assert.NotNull(m.GetCustomAttributes(typeof(ServerOnlyAttribute), false).SingleOrDefault());
            Assert.NotNull(m.GetCustomAttributes(typeof(TickThreadOnlyAttribute), false).SingleOrDefault());
            var req = Assert.Single(m.GetCustomAttributes(typeof(RequiresCapabilityAttribute), false).Cast<RequiresCapabilityAttribute>());
            Assert.Equal(PlayerStates.GearVisibilityCapability, req.Name);
        }
    }
}
