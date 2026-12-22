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
        public bool Ready { get; set; } = true;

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
        public PlayerGearVisibilityRuntime.IBackend? ForwardTo { get; set; }
        public bool DeferDelivery { get; set; }
        public bool DeferResult { get; set; }
        public bool? NextKept { get; set; } = true;
        public bool? NextSaveTracked { get; set; } = false;
        public bool? NextReplicationTracked { get; set; } = true;
        public bool NextHeld { get; set; } = true;
        public PlayerGearVisibilityStatus? ForceStatus { get; set; }
        public string? ForceReason { get; set; }
        public int SubmitReturnCode { get; set; } = PlayerStates.Native.Ok;
        public int SubmitCalls { get; private set; }
        public int ReleaseReturnCode { get; set; } = PlayerStates.Native.Ok;
        public PlayerGearSlots Released { get; private set; }
        public int ReleaseCalls { get; private set; }
        public readonly List<Action> Deferred = [];

        public static uint HideMaskToRaw(PlayerGearSlots slots) => ((uint)slots & 0x1Fu) << 20;
        public static PlayerGearSlots RawToHideMask(uint raw) => (PlayerGearSlots)((raw >> 20) & 0x1Fu);

        public PlayerGearVisibility? Read(EntityId entity)
        {
            if (!RawMasks.TryGetValue(entity.Value, out var raw)) return null;
            return new PlayerGearVisibility(PlayerGearSlots.All, RawToHideMask(raw), PlayerStateOrigin.Server);
        }

        public int Submit(ulong owner, EntityId entity, PlayerGearSlots slots, PlayerGearSlots hidden,
            long id)
        {
            SubmitCalls++;
            if (ForwardTo is not null) return ForwardTo.Submit(owner, entity, slots, hidden, id);
            if (SubmitReturnCode != PlayerStates.Native.Ok) return SubmitReturnCode;
            void Finish(PlayerGearVisibilityRuntime.RawWriteOutcome result)
            {
                if (DeferResult) Deferred.Add(() => PlayerGearVisibilityRuntime.CompletePending(id, result));
                else PlayerGearVisibilityRuntime.CompletePending(id, result);
            }
            void Deliver()
            {
                if (ForceStatus is { } forced)
                {
                    Finish(new PlayerGearVisibilityRuntime.RawWriteOutcome(
                        entity, slots, hidden & slots, null, null, forced, ForceReason ?? "forced failure",
                        null, NextSaveTracked, NextReplicationTracked));
                    return;
                }
                if (!RawMasks.TryGetValue(entity.Value, out var beforeRaw))
                {
                    Finish(new PlayerGearVisibilityRuntime.RawWriteOutcome(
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
                    Finish(new PlayerGearVisibilityRuntime.RawWriteOutcome(
                        entity, slots, hidden & slots, beforeHidden, afterHidden, PlayerGearVisibilityStatus.Unchanged,
                        null, NextKept, NextSaveTracked, NextReplicationTracked, NextHeld));
                    return;
                }
                RawMasks[entity.Value] = afterRaw;
                Finish(new PlayerGearVisibilityRuntime.RawWriteOutcome(
                    entity, slots, hidden & slots, beforeHidden, afterHidden, PlayerGearVisibilityStatus.Written,
                    null, NextKept, NextSaveTracked, NextReplicationTracked, NextHeld));
            }
            if (DeferDelivery) Deferred.Add(Deliver);
            else Deliver();
            return PlayerStates.Native.Ok;
        }

        public int Release(ulong owner, EntityId entity, PlayerGearSlots slots)
        {
            ReleaseCalls++;
            if (ForwardTo is not null) return ForwardTo.Release(owner, entity, slots);
            if (ReleaseReturnCode != PlayerStates.Native.Ok) return ReleaseReturnCode;
            Released |= slots;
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
    public async Task A_write_the_game_put_back_says_whether_Kiln_could_hold_it_against_the_players_own_settings()
    {
        // V-Astra, 33.1: on a hosted world HideGear on a real player was undone within a step because the game copies the
        // player's own Hide settings back into PlayerState. Kiln now holds the slot in the server's copy of those settings
        // (native hold); the result carries whether it did, so a failure explains itself.
        var player = AddPlayer(1, 0x101, Guid.NewGuid(), handle: 0x40, joinedStep: 10);

        // Held: Kept at readback, Ok, saved for the next world save.
        _gear.NextKept = true;
        _gear.NextHeld = true;
        var held = await player.HideGear(PlayerGearSlots.Helmet);
        Assert.True(held.Ok);
        Assert.True(held.Kept);
        Assert.Null(held.Reason);
        Assert.True(held.Persisted);

        // Not held on this build and the game put it back: not Ok, never persisted, and the reason names the cause.
        _gear.NextKept = false;
        _gear.NextHeld = false;
        var unheld = await player.HideGear(PlayerGearSlots.Gloves);
        Assert.False(unheld.Ok);
        Assert.False(unheld.Kept ?? true);
        Assert.Equal(PlayerGearVisibilityRuntime.NotHeldReason, unheld.Reason);
        Assert.Contains("Hide settings", unheld.Reason);
        Assert.False(unheld.Persisted);
        Assert.StartsWith("Written: ", unheld.DisplayName);

        // Held but still not kept: something else wrote the flags; the old wording, not the hold's.
        _gear.NextHeld = true;
        var other = await player.HideGear(PlayerGearSlots.Feet);
        Assert.False(other.Ok);
        Assert.Equal("the requested gear flags no longer matched at server readback", other.Reason);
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
        var pending = p.HideGear(PlayerGearSlots.Feet | PlayerGearSlots.Gloves);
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
        Assert.False(overwritten.Ok);
        Assert.True(overwritten.Changed);
        Assert.False(string.IsNullOrEmpty(overwritten.Reason));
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

    // Late calls (since 1.0).
    private static ModContext GearMod(string id) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1", Path.GetTempPath()), 78, Path.GetTempPath());

    private static T As<T>(ModContext mod, Func<T> call)
    {
        var outer = ModContext.CurrentMod;
        try
        {
            ModContext.CurrentMod = mod;
            return call();
        }
        finally { ModContext.CurrentMod = outer; }
    }

    [Fact]
    public async Task A_late_call_writes_and_releases_nothing()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        await p.HideGear(Head);
        var writes = new List<Task<PlayerGearVisibilityResult>>();
        var releases = new List<bool>();
        var person = new PlayerRef(p.SteamId, _roster.CharacterOf(p), EntityRef.None);
        Kiln.TestKit.LateCalls.LateCall(GearMod("gear-late"), () =>
        {
            writes.Add(p.ShowGear(Head));
            writes.Add(PlayerStates.SetGearVisibility(p, Boots, true));
            writes.Add(PlayerStates.SetGearVisibility(p.Entity, Boots, true));
            writes.Add(PlayerStates.SetGearVisibility(person, Boots, true));
            releases.Add(p.ReleaseGear(Head));
            releases.Add(PlayerStates.ReleaseGear(p.Entity, Head));
        }, () => (_gear.SubmitCalls, _gear.ReleaseCalls, Saved(p)!.Hidden), Kiln.TestKit.LateCallShapes.NullUnderFlow);
        Assert.Equal(4, writes.Count);
        foreach (var write in writes) Assert.Equal(PlayerGearVisibilityStatus.Dropped, (await write).Status);
        Assert.Equal([false, false], releases);
    }

    [Fact]
    public async Task The_retired_instance_still_saves_the_players_choice()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        await p.HideGear(Head | Boots);
        var mod = GearMod("gear-retiring");
        mod.Retire();
        var handlers = mod.RetiringHandlers;
        Assert.True((await As(mod, () => p.ShowGear(Head))).Persisted);
        Assert.Equal((uint)Boots, Saved(p)!.Hidden);
        Assert.True(As(mod, () => p.ReleaseGear(Boots)));
        Assert.Equal(0u, Saved(p)!.Specified & (uint)Boots);
        Assert.Equal(handlers, mod.RetiringHandlers);
    }

    [Fact]
    public async Task The_retired_instance_gives_way_to_a_newer_one()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        await p.HideGear(Head);
        var old = GearMod("gear-reloaded");
        old.Retire();
        var next = GearMod("gear-reloaded");
        Assert.Equal(PlayerGearVisibilityStatus.Dropped, (await As(old, () => p.ShowGear(Head))).Status);
        Assert.False(As(old, () => p.ReleaseGear(Head)));
        Assert.Equal((uint)Head, Saved(p)!.Hidden);
        // the refusals a live call gets still come first
        Assert.Throws<ArgumentOutOfRangeException>(() => As(old, () => p.ReleaseGear(PlayerGearSlots.None)));
        GC.KeepAlive(next);
    }

    [Fact]
    public void A_write_after_the_unload_keeps_nothing_of_the_mod()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        _gear.DeferResult = true;  // the game has not answered yet
        var left = Kiln.TestKit.LateCalls.FromModCode(() => GearMod("gear-kept"), typeof(LateGearCode), nameof(LateGearCode.Call),
            Kiln.TestKit.LateCallShapes.All, p);
        Assert.True(Kiln.TestKit.LateCalls.Collected(left));
    }

    private static readonly PlayerGearSlots Head = PlayerGearSlots.Helmet;
    private static readonly PlayerGearSlots Boots = PlayerGearSlots.Feet;
    private const string Service = PlayerGearVisibilityRuntime.PersistService;

    private void Seed(Player p, PlayerGearSlots slots) =>
        _store.Set(Service, p.AccountId, _roster.CharacterOf(p),
            PlayerGearVisibilityRuntime.Serialize(new(1, (uint)slots, (uint)slots)));

    private PlayerGearVisibilityRuntime.PersistedRecord? Saved(Player p) =>
        PlayerGearVisibilityRuntime.Parse(_store.Get(Service, p.AccountId, _roster.CharacterOf(p)));

    [Fact]
    public async Task A_join_edit_only_claims_its_slots_and_staging_cannot_erase_unreplayed_slots()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        Seed(p, Head);
        Assert.True((await p.HideGear(Boots)).Persisted);
        PlayerGearVisibilityRuntime.OnStaging();
        Assert.Equal((uint)(Head | Boots), Saved(p)!.Hidden);
        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        Assert.Equal(Head | Boots, p.GearVisibility!.Value.Hidden);
    }

    [Fact]
    public async Task Replay_does_not_run_over_an_earlier_inflight_join_edit()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        Seed(p, Head | Boots);
        _gear.DeferDelivery = true;
        var edit = p.ShowGear(Head);
        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        _gear.Flush();
        Assert.True((await edit).Ok);
        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        _gear.Flush();
        Assert.Equal(Boots, p.GearVisibility!.Value.Hidden);
        Assert.Equal((uint)Boots, Saved(p)!.Hidden);
    }

    [Fact]
    public async Task Same_generation_and_join_step_do_not_mix_different_slots()
    {
        var a = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        var b = AddPlayer(2, 2, Guid.NewGuid(), 65, 1);
        Assert.Equal(PlayerIdentity.StampOf(a), PlayerIdentity.StampOf(b));
        Seed(b, Boots);
        await a.HideGear(Head);
        PlayerGearVisibilityRuntime.OnStaging();
        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        Assert.Equal(Boots, b.GearVisibility!.Value.Hidden);
        Assert.Equal((uint)Boots, Saved(b)!.Hidden);
    }

    [Fact]
    public async Task A_late_result_cannot_enter_a_replacement_world_or_block_its_replay()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        _gear.DeferResult = true;
        var edit = p.HideGear(Head);
        PlayerGearVisibilityRuntime.OnWorldChanged();
        Assert.True(edit.IsCompleted);
        Assert.False((await edit).Ok);
        _store.Data.Clear();
        _gear.RawMasks[1] = 0;
        Seed(p, Boots);
        _gear.Flush();
        Assert.Equal((uint)Boots, Saved(p)!.Hidden);
        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        _gear.Flush();
        Assert.Equal(Boots, p.GearVisibility!.Value.Hidden);
    }

    [Fact]
    public async Task Superseded_batch_only_saves_the_slots_still_owned_when_callbacks_arrive_in_reverse()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        _gear.DeferResult = true;
        var first = p.HideGear(Head | Boots);
        var second = p.ShowGear(Head);
        _gear.Deferred.Reverse();
        _gear.Flush();
        Assert.True((await second).Persisted);
        Assert.False((await first).Persisted);
        Assert.Equal((uint)(Head | Boots), Saved(p)!.Specified);
        Assert.Equal((uint)Boots, Saved(p)!.Hidden);
    }

    [Fact]
    public async Task Unknown_schema_and_incomplete_records_are_never_replaced_by_an_older_writer()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        const string future = """{"v":2,"specified":32,"hidden":32,"other":"keep"}""";
        _store.Set(Service, 1, _roster.CharacterOf(p), future);
        Assert.False((await p.HideGear(Head)).Persisted);
        Assert.Equal(future, _store.Get(Service, 1, _roster.CharacterOf(p)));
        Assert.Null(PlayerGearVisibilityRuntime.Parse("""{"v":1,"specified":1}"""));
    }

    [Fact]
    public void Transient_failure_retries_without_a_tight_loop_or_a_permanent_replay_latch()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        Seed(p, Boots);
        _gear.SubmitReturnCode = PlayerStates.Native.BufferTooSmall;
        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        Assert.Equal(1, _gear.SubmitCalls);
        _gear.SubmitReturnCode = PlayerStates.Native.Ok;
        _gear.ForceStatus = PlayerGearVisibilityStatus.NoComponent;
        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        _gear.ForceStatus = null;
        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        Assert.Equal(Boots, p.GearVisibility!.Value.Hidden);
    }

    [Fact]
    public async Task A_known_character_ref_cannot_fall_back_to_an_account_while_the_character_is_unknown()
    {
        var p = AddPlayer(1, 1, Guid.Empty, 64, 1);
        var person = new PlayerRef(p.SteamId, Guid.NewGuid(), EntityRef.None);
        Assert.False((await PlayerStates.SetGearVisibility(person, Head, true)).Ok);
        Assert.False((await PlayerStates.SetGearVisibility(person with { Entity = PlayerIdentity.EntityOf(p) }, Head, true)).Ok);
        Assert.Equal(0, _gear.SubmitCalls);
    }

    [Fact]
    public async Task A_late_unchecked_write_and_a_replaced_connection_do_not_become_persistent()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        _gear.NextKept = null;
        Assert.False((await p.HideGear(Head)).Persisted);
        _gear.NextKept = true;
        _gear.DeferResult = true;
        var edit = p.HideGear(Boots);
        AddPlayer(1, 1, _roster.CharacterOf(p), 128, 20);
        _gear.Flush();
        Assert.False((await edit).Ok);
        Assert.Equal(0, _store.Writes);
    }

    [Fact]
    public void Replay_waits_for_data_and_gameplay_then_retries_a_settings_overwrite_only_once()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        Seed(p, Head);
        _store.Ready = false;
        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        _store.Ready = true;
        _roster.ByEntity[1] = p with { IsInGameplayKnown = true, IsInGameplay = false };
        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        Assert.Equal(0, _gear.SubmitCalls);
        _roster.ByEntity[1] = p with { IsInGameplayKnown = true, IsInGameplay = true };
        _gear.NextKept = false;
        for (var i = 0; i < 5; ++i)
        {
            PlayerGearVisibilityRuntime.ReplayPendingJoins();
            _gear.RawMasks[1] = 0;
            PlayerGearVisibilityRuntime.OnStaging();
        }
        Assert.Equal(2, _gear.SubmitCalls);
        Assert.Equal((uint)Head, Saved(p)!.Hidden);
        _gear.NextKept = true;
        var rejoined = AddPlayer(1, 1, _roster.CharacterOf(p), 128, 30);
        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        Assert.Equal(Head, rejoined.GearVisibility!.Value.Hidden);
    }

    [Fact]
    public void A_permanent_replay_refusal_cannot_resubmit_forever()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        Seed(p, Head);
        _gear.ForceStatus = PlayerGearVisibilityStatus.OutOfRange;
        for (var i = 0; i < 4; ++i) PlayerGearVisibilityRuntime.ReplayPendingJoins();
        Assert.Equal(1, _gear.SubmitCalls);
        Assert.Equal((uint)Head, Saved(p)!.Hidden);
    }

    [Fact]
    public async Task Retirement_cancels_a_pending_call_and_late_delivery_cannot_change_the_sidecar()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        _gear.DeferResult = true;
        var mod = HostAccess.CreateContext(new ModInfo("gear", "Gear", "1", Path.GetTempPath()), 77, Path.GetTempPath());
        var outer = ModContext.CurrentMod;
        Task<PlayerGearVisibilityResult> task;
        try
        {
            ModContext.CurrentMod = mod;
            task = p.HideGear(Head);
        }
        finally
        {
            ModContext.CurrentMod = outer;
            mod.Retire();
        }
        Assert.True(task.IsCanceled);
        _gear.Flush();
        Assert.Null(Saved(p));
        _gear.DeferResult = false;
        Assert.True((await p.HideGear(Boots)).Persisted);
        Assert.Equal((uint)Boots, Saved(p)!.Hidden);
    }

    [Fact]
    public async Task An_unrelated_live_slot_can_be_captured_while_an_edit_is_pending()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        await p.HideGear(Head | Boots);
        _gear.DeferDelivery = true;
        var edit = p.ShowGear(Head);
        _gear.RawMasks[1] = 0;
        PlayerGearVisibilityRuntime.OnStaging();
        Assert.Equal((uint)Head, Saved(p)!.Hidden);
        _gear.Flush();
        Assert.True((await edit).Persisted);
        Assert.Equal(0u, Saved(p)!.Hidden);
    }

    [Fact]
    public async Task An_unavailable_world_or_missing_account_cannot_accept_a_persistence_claim()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        _store.Ready = false;
        Assert.False((await p.HideGear(Head)).Persisted);
        _store.Ready = true;
        var q = AddPlayer(2, 0, Guid.NewGuid(), 65, 1);
        Assert.False((await q.HideGear(Head)).Persisted);
        Assert.Empty(_store.Data);
    }

    [Fact]
    public async Task A_stale_player_snapshot_cannot_read_or_write_a_different_account_with_reused_numbers()
    {
        var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
        AddPlayer(1, 2, Guid.NewGuid(), 64, 1);
        Assert.Null(p.GearVisibility);
        Assert.False((await p.HideGear(Head)).Ok);
        Assert.Equal(0, _gear.SubmitCalls);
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
    private static int s_nativeReleaseCalls;
    private static uint s_lastReleaseMask;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int FakeNativeRelease(ulong owner, uint entity, PlayerStates.Native.InputSessionData* session, uint mask)
    {
        s_nativeReleaseCalls++;
        s_lastOwner = owner;
        s_lastReleaseMask = mask;
        return entity == 1 ? PlayerStates.Native.Ok : PlayerStates.Native.NotFound;
    }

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
            oldTable->GetStatus = &PlayerStateTestTable.GetStatus;
            _tick.Tables["kiln.playerstate"] = (nint)oldTable;
            PlayerStateTestTable.ResetCaches();

            Assert.True(PlayerStates.Available);
            Assert.Null(PlayerStates.GearVisibilityOf(new EntityId(1)));
            Assert.True(Services.Get<PlayerStates.Native.Table>("kiln.playerstate", 1) == oldTable);
            var ex = Assert.Throws<KilnUnavailableException>(() => { _ = PlayerStates.SetGearVisibility(new EntityId(1), PlayerGearSlots.Helmet, true); });
            Assert.Equal(PlayerStates.GearVisibilityCapability, ex.Capability);
        }
        finally
        {
            _tick.Tables.Remove("kiln.playerstate");
            PlayerStateTestTable.ResetCaches();
            NativeMemory.Free(oldTable);
        }
        Assert.False(PlayerStates.TableHere);
        Assert.False(PlayerGearVisibilityRuntime.CurrentBackend.TablePresent);
    }

    [Fact]
    public async Task Native_table_read_and_write_round_trip_through_unmanaged_callback()
    {
        var captured = await WriteThroughFakeTable();
        Assert.Equal(1, s_nativeWriteCalls);
        Assert.Equal(77UL, s_lastOwner);
        Assert.Equal(PlayerGearVisibilityStatus.Written, captured.Status);
        Assert.Equal(PlayerGearSlots.Helmet | PlayerGearSlots.Gloves, captured.AfterHidden);
        Assert.True(captured.Kept);
        Assert.True(captured.ReplicationTracked);
        Assert.False(captured.SaveTracked);
        // Unrelated bits 0..19 and 25..31 preserved intact.
        Assert.Equal(0xFE0FFFFFu, s_nativeRawMask & ~(0x1Fu << 20));
    }

    private unsafe Task<PlayerGearVisibilityResult> WriteThroughFakeTable()
    {
        var table = (PlayerGearVisibilityRuntime.NativeGearTable*)NativeMemory.AllocZeroed((nuint)sizeof(PlayerGearVisibilityRuntime.NativeGearTable));
        try
        {
            table->Base.Header = new ServiceHeader { Size = (uint)sizeof(PlayerGearVisibilityRuntime.NativeGearTable), Version = 1 };
            table->Base.GetStatus = &PlayerStateTestTable.GetStatus;
            table->GearVisibility = &FakeNativeRead;
            table->SetGearVisibility = &FakeNativeWrite;
            _tick.Tables["kiln.playerstate"] = (nint)table;
            s_nativeRawMask = 0xFE0FFFFFu;
            s_nativeWriteCalls = 0;
            PlayerStateTestTable.ResetCaches();

            Assert.True(Services.Get<PlayerStates.Native.Table>("kiln.playerstate", 1) == &table->Base);
            var vis = PlayerStates.GearVisibilityOf(new EntityId(1));
            Assert.NotNull(vis);
            Assert.Equal(PlayerGearSlots.All, vis.Value.Known);
            Assert.Equal(PlayerGearSlots.None, vis.Value.Hidden);
            Assert.Equal(PlayerStateOrigin.Server, vis.Value.Source);
            Assert.Null(PlayerStates.GearVisibilityOf(new EntityId(9)));

            _gear.ForwardTo = PlayerGearVisibilityRuntime.CurrentBackend;
            PlayerGearVisibilityRuntime.CurrentBackend = _gear;
            var p = AddPlayer(1, 1, Guid.NewGuid(), 64, 1);
            var mod = HostAccess.CreateContext(new ModInfo("gear", "Gear", "1", Path.GetTempPath()), 77, Path.GetTempPath());
            var outer = ModContext.CurrentMod;
            Task<PlayerGearVisibilityResult> task;
            try
            {
                ModContext.CurrentMod = mod;
                task = p.HideGear(PlayerGearSlots.Helmet | PlayerGearSlots.Gloves);
            }
            finally
            {
                ModContext.CurrentMod = outer;
                mod.Retire();
            }
            Assert.True(task.IsCompletedSuccessfully);
            return task;
        }
        finally
        {
            _tick.Tables.Remove("kiln.playerstate");
            PlayerStateTestTable.ResetCaches();
            NativeMemory.Free(table);
        }
    }

    [Fact]
    public unsafe void Native_release_reaches_a_newer_table_and_an_older_table_holds_nothing_to_hand_back()
    {
        Assert.Equal(sizeof(PlayerGearVisibilityRuntime.NativeGearTable) + sizeof(nint),
            sizeof(PlayerGearVisibilityRuntime.NativeGearReleaseTable));
        var table = (PlayerGearVisibilityRuntime.NativeGearReleaseTable*)NativeMemory.AllocZeroed(
            (nuint)sizeof(PlayerGearVisibilityRuntime.NativeGearReleaseTable));
        try
        {
            table->Gear.Base.Header = new ServiceHeader { Size = (uint)sizeof(PlayerGearVisibilityRuntime.NativeGearReleaseTable), Version = 1 };
            table->Gear.Base.GetStatus = &PlayerStateTestTable.GetStatus;
            table->Gear.GearVisibility = &FakeNativeRead;
            table->Gear.SetGearVisibility = &FakeNativeWrite;
            table->ReleaseGearVisibility = &FakeNativeRelease;
            _tick.Tables["kiln.playerstate"] = (nint)table;
            PlayerStateTestTable.ResetCaches();
            var native = PlayerGearVisibilityRuntime.CurrentBackend;
            s_nativeReleaseCalls = 0;

            Assert.Equal(PlayerStates.Native.Ok, native.Release(5, new EntityId(1), PlayerGearSlots.Helmet | PlayerGearSlots.Feet));
            Assert.Equal(1, s_nativeReleaseCalls);
            Assert.Equal(5UL, s_lastOwner);
            Assert.Equal((uint)(PlayerGearSlots.Helmet | PlayerGearSlots.Feet), s_lastReleaseMask);
            Assert.Equal(PlayerStates.Native.NotFound, native.Release(5, new EntityId(2), PlayerGearSlots.Helmet));

            // A 0.2.0-dev.33.4-before table (no release_gear_visibility) held nothing: OK, and nothing past its end is read.
            table->Gear.Base.Header.Size = (uint)sizeof(PlayerGearVisibilityRuntime.NativeGearTable);
            PlayerStateTestTable.ResetCaches();
            native = PlayerGearVisibilityRuntime.CurrentBackend;
            Assert.True(native.TablePresent);
            Assert.Equal(PlayerStates.Native.Ok, native.Release(5, new EntityId(1), PlayerGearSlots.Helmet));
            Assert.Equal(2, s_nativeReleaseCalls);
        }
        finally
        {
            _tick.Tables.Remove("kiln.playerstate");
            PlayerStateTestTable.ResetCaches();
            NativeMemory.Free(table);
        }
    }

    [Fact]
    public async Task ReleaseGear_hands_slots_back_and_the_next_join_does_not_restore_them()
    {
        var charId = Guid.NewGuid();
        var p = AddPlayer(1, 0x101, charId, handle: 0x40, joinedStep: 10, rawMask: 0u);
        var hid = await p.HideGear(PlayerGearSlots.Helmet | PlayerGearSlots.Gloves);
        Assert.True(hid.Persisted);

        Assert.True(p.ReleaseGear(PlayerGearSlots.Helmet));
        Assert.Equal(PlayerGearSlots.Helmet, _gear.Released);
        var saved = PlayerGearVisibilityRuntime.Parse(_store.Get(PlayerGearVisibilityRuntime.PersistService, 0x101, charId));
        Assert.Equal((uint)PlayerGearSlots.Gloves, saved!.Specified);
        Assert.Equal((uint)PlayerGearSlots.Gloves, saved.Hidden);

        // The player's own menu shows the helmet again; staging does not save the handed-back slot.
        _gear.RawMasks[1] = FakeGearBackend.HideMaskToRaw(PlayerGearSlots.Gloves);
        PlayerGearVisibilityRuntime.OnStaging();
        _gear.RawMasks[1] = FakeGearBackend.HideMaskToRaw(PlayerGearSlots.Helmet | PlayerGearSlots.Gloves);
        PlayerGearVisibilityRuntime.OnStaging();
        saved = PlayerGearVisibilityRuntime.Parse(_store.Get(PlayerGearVisibilityRuntime.PersistService, 0x101, charId));
        Assert.Equal((uint)PlayerGearSlots.Gloves, saved!.Specified);

        // Next join: only the slot still chosen is restored.
        PlayerGearVisibilityRuntime.OnWorldChanged();
        _roster.ByEntity.Clear();
        _gear.RawMasks.Clear();
        var back = AddPlayer(3, 0x101, charId, handle: 0x80, joinedStep: 90, rawMask: 0u);
        var calls = _gear.SubmitCalls;
        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        Assert.Equal(calls + 1, _gear.SubmitCalls);
        Assert.Equal(PlayerGearSlots.Gloves, back.GearVisibility!.Value.Hidden);

        // Handing everything back: nothing is restored any more, and a slot never written is fine.
        Assert.True(PlayerStates.ReleaseGear(back.Entity, PlayerGearSlots.All));
        saved = PlayerGearVisibilityRuntime.Parse(_store.Get(PlayerGearVisibilityRuntime.PersistService, 0x101, charId));
        Assert.Equal(0u, saved!.Specified);
        Assert.Equal(0u, saved.Hidden);
        PlayerGearVisibilityRuntime.OnWorldChanged();
        _roster.ByEntity.Clear();
        _gear.RawMasks.Clear();
        AddPlayer(2, 0x101, charId, handle: 0x81, joinedStep: 120, rawMask: 0u);
        calls = _gear.SubmitCalls;
        PlayerGearVisibilityRuntime.ReplayPendingJoins();
        Assert.Equal(calls, _gear.SubmitCalls);
    }

    [Fact]
    public async Task ReleaseGear_during_an_inflight_write_keeps_that_write_from_saving_the_slot()
    {
        var charId = Guid.NewGuid();
        var p = AddPlayer(1, 0x202, charId, handle: 0x40, joinedStep: 10, rawMask: 0u);
        _gear.DeferDelivery = true;
        var pending = p.HideGear(PlayerGearSlots.Feet | PlayerGearSlots.Gloves);
        Assert.True(PlayerStates.ReleaseGear(p, PlayerGearSlots.Feet));
        _gear.Flush();
        var done = await pending;
        Assert.Equal(PlayerGearVisibilityStatus.Written, done.Status);
        Assert.False(done.Ok);  // it says so: a slot was handed back before its result came
        Assert.Contains("ReleaseGear", done.Reason);
        Assert.False(done.Persisted);
        var saved = PlayerGearVisibilityRuntime.Parse(_store.Get(PlayerGearVisibilityRuntime.PersistService, 0x202, charId));
        Assert.Equal((uint)PlayerGearSlots.Gloves, saved!.Specified);
    }

    [Fact]
    public void ReleaseGear_refuses_stale_sessions_and_keeps_a_saved_choice_it_cannot_read()
    {
        var charId = Guid.NewGuid();
        var p = AddPlayer(1, 0x303, charId, handle: 0x40, joinedStep: 10);

        Assert.Throws<ArgumentException>(() => PlayerStates.ReleaseGear(EntityId.None, PlayerGearSlots.Helmet));
        Assert.Throws<ArgumentNullException>(() => PlayerStates.ReleaseGear((Player)null!, PlayerGearSlots.Helmet));
        Assert.Throws<ArgumentOutOfRangeException>(() => p.ReleaseGear(PlayerGearSlots.None));
        Assert.Throws<ArgumentOutOfRangeException>(() => p.ReleaseGear((PlayerGearSlots)(1u << 5)));
        _tick.TickThread = false;
        Assert.Throws<InvalidOperationException>(() => p.ReleaseGear(PlayerGearSlots.Helmet));
        _tick.TickThread = true;
        _gear.CapabilityAvailable = false;
        Assert.Equal(PlayerStates.GearVisibilityCapability,
            Assert.Throws<KilnUnavailableException>(() => p.ReleaseGear(PlayerGearSlots.Helmet)).Capability);
        _gear.CapabilityAvailable = true;
        _gear.ServerWorldLive = false;
        Assert.Throws<InvalidOperationException>(() => p.ReleaseGear(PlayerGearSlots.Helmet));
        _gear.ServerWorldLive = true;
        _gear.ReleaseReturnCode = PlayerStates.Native.WrongThread;
        Assert.Throws<InvalidOperationException>(() => p.ReleaseGear(PlayerGearSlots.Helmet));
        _gear.ReleaseReturnCode = PlayerStates.Native.Unavailable;
        Assert.Throws<KilnUnavailableException>(() => p.ReleaseGear(PlayerGearSlots.Helmet));
        _gear.ReleaseReturnCode = PlayerStates.Native.NotFound;
        Assert.False(p.ReleaseGear(PlayerGearSlots.Helmet));
        _gear.ReleaseReturnCode = PlayerStates.Native.Ok;
        Assert.Equal(0, _store.Writes);

        // A saved choice in an unknown form is kept; the slots are still handed back for this session.
        const string unknown = "{\"v\":2,\"specified\":1,\"hidden\":1}";
        _store.Data[(PlayerGearVisibilityRuntime.PersistService, 0x303, charId)] = unknown;
        Assert.False(p.ReleaseGear(PlayerGearSlots.Helmet));
        Assert.Equal(PlayerGearSlots.Helmet, _gear.Released);
        Assert.Equal(unknown, _store.Get(PlayerGearVisibilityRuntime.PersistService, 0x303, charId));
        _store.Ready = false;
        Assert.False(p.ReleaseGear(PlayerGearSlots.Helmet));
        _store.Ready = true;

        // A snapshot of a session that ended, or not in game: false, and nothing is handed back.
        var calls = _gear.ReleaseCalls;
        var replaced = AddPlayer(1, 0x404, Guid.NewGuid(), handle: 0x80, joinedStep: 50);
        Assert.False(p.ReleaseGear(PlayerGearSlots.Helmet));
        Assert.False(PlayerStates.ReleaseGear(new EntityId(7), PlayerGearSlots.Helmet));
        Assert.Equal(calls, _gear.ReleaseCalls);
        Assert.True(replaced.ReleaseGear(PlayerGearSlots.Helmet));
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
        var releaseMethods = typeof(PlayerStates).GetMethods().Where(m => m.Name == nameof(PlayerStates.ReleaseGear))
            .Concat(typeof(Player).GetMethods().Where(m => m.Name == nameof(Player.ReleaseGear)))
            .ToArray();
        Assert.Equal(3, releaseMethods.Length);
        writeMethods = [.. writeMethods, .. releaseMethods];
        foreach (var m in writeMethods)
        {
            Assert.NotNull(m.GetCustomAttributes(typeof(ServerOnlyAttribute), false).SingleOrDefault());
            Assert.NotNull(m.GetCustomAttributes(typeof(TickThreadOnlyAttribute), false).SingleOrDefault());
            var req = Assert.Single(m.GetCustomAttributes(typeof(RequiresCapabilityAttribute), false).Cast<RequiresCapabilityAttribute>());
            Assert.Equal(PlayerStates.GearVisibilityCapability, req.Name);
        }
    }
}

internal static class LateGearCode
{
    public static void Call(Player player)
    {
        _ = player.HideGear(PlayerGearSlots.Feet);
        _ = player.ReleaseGear(PlayerGearSlots.Feet);
    }
}
