// SPDX-License-Identifier: MIT
using System.Reflection;
using Xunit;

namespace Kiln.PlayerTests;

/// <summary>Verifies hosted world-stopping saves stage live gear visibility before sessions clear.</summary>
public sealed class PlayerGearVisibilityWorldStopTests : IDisposable
{
    private sealed class FakeBackend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool OnServerWorldThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    private sealed class FakeStore : ServiceCharacterData.IStore
    {
        public readonly Dictionary<(string Service, ulong Account, Guid Character), string> Data = [];
        public bool Ready => true;
        public string? Get(string service, ulong account, Guid characterId) =>
            Data.TryGetValue((service, account, characterId), out var json) ? json : null;
        public bool Set(string service, ulong account, Guid characterId, string json)
        {
            Data[(service, account, characterId)] = json;
            return true;
        }
        public bool Remove(string service, ulong account, Guid characterId) =>
            Data.Remove((service, account, characterId));
    }

    private sealed class FakeRoster : IPlayerDirectory
    {
        public readonly List<Player> Players = [];
        public readonly Dictionary<EntityId, Guid> Characters = [];
        public bool Available => true;
        public IReadOnlyList<Player> All => Players;
        public IReadOnlyList<Player> InGame => Players.Where(p => p.InGame).ToList();
        public Player? Find(EntityId entity) => Players.FirstOrDefault(p => p.Entity == entity);
        public Guid CharacterOf(Player player) => Characters.GetValueOrDefault(player.Entity);
    }

    private sealed class FakeGearBackend : PlayerGearVisibilityRuntime.IBackend
    {
        public PlayerGearSlots LiveHidden;
        public long LastId;
        public bool TablePresent => true;
        public bool CapabilityAvailable => true;
        public bool ServerWorldLive => true;
        public string? UnavailableReason => null;
        public PlayerGearVisibility? Read(EntityId entity) =>
            new(PlayerGearSlots.All, LiveHidden, PlayerStateOrigin.Server);
        public int Submit(ulong owner, EntityId entity, PlayerGearSlots slots, PlayerGearSlots hidden, long id)
        {
            LastId = id;
            LiveHidden = (LiveHidden & ~slots) | (hidden & slots);
            return PlayerStates.Native.Ok;
        }
    }

    private static readonly FieldInfo StartedField =
        typeof(PlayerGearVisibilityRuntime).GetField("_started", BindingFlags.NonPublic | BindingFlags.Static)!;

    private readonly IKilnBackend _savedBackend = Backend.Current;
    private readonly IPlayerDirectory _savedRoster = PlayerIdentity.Roster;
    private readonly ServiceCharacterData.IStore? _savedStore = ServiceCharacterData.Store;
    private readonly FakeStore _store = new();
    private readonly FakeRoster _roster = new();
    private readonly FakeGearBackend _gear = new();

    public PlayerGearVisibilityWorldStopTests()
    {
        Backend.Current = new FakeBackend();
        Events.Reset();
        ServiceTick.Reset();
        ServiceTick.AutoStartEnabled = false;
        ServiceCharacterData.ResetForTests();
        PlayerGearVisibilityRuntime.ResetForTests();
        StartedField.SetValue(null, false);
        PlayerIdentity.Roster = _roster;
        ServiceCharacterData.Store = _store;
        PlayerGearVisibilityRuntime.Start();
        PlayerGearVisibilityRuntime.CurrentBackend = _gear;
    }

    public void Dispose()
    {
        Events.Reset();
        ServiceTick.Reset();
        PlayerGearVisibilityRuntime.ResetForTests();
        StartedField.SetValue(null, false);
        ServiceCharacterData.Store = _savedStore;
        ServiceCharacterData.ResetForTests();
        PlayerIdentity.Roster = _savedRoster;
        Backend.Current = _savedBackend;
    }

    [Fact]
    public async Task Hosted_world_stopping_stages_live_gear_before_clearing_sessions()
    {
        var character = Guid.NewGuid();
        var player = new Player
        {
            Entity = new EntityId(1),
            Slot = 0,
            Name = "Host",
            State = PlayerState.InGame,
            Handle = 64,
            JoinedStep = 10,
            AccountId = 777,
            SteamId = 777,
            IsInGameplayKnown = true,
            IsInGameplay = true,
        };
        _roster.Players.Add(player);
        _roster.Characters[player.Entity] = character;

        // 1. Confirm Helmet hidden so the slot is tracked and persisted.
        var initial = player.HideGear(PlayerGearSlots.Helmet);
        PlayerGearVisibilityRuntime.CompletePending(_gear.LastId, new(
            player.Entity, PlayerGearSlots.Helmet, PlayerGearSlots.Helmet,
            PlayerGearSlots.None, PlayerGearSlots.Helmet,
            PlayerGearVisibilityStatus.Written, null, Kept: true, SaveTracked: true, ReplicationTracked: true));
        Assert.True((await initial).Ok);
        var beforeStop = PlayerGearVisibilityRuntime.Parse(_store.Get(PlayerGearVisibilityRuntime.PersistService, 777, character));
        Assert.Equal((uint)PlayerGearSlots.Helmet, beforeStop?.Hidden);

        // 2. Live Helmet state flips to shown before hosted shutdown save drains.
        _gear.LiveHidden = PlayerGearSlots.None;
        var stagedBeforeClear = false;
        // Submit an in-flight write on another slot to verify Monitor still cancels it after Lowest finishes.
        var inflight = player.HideGear(PlayerGearSlots.Gloves);

        // Kiln.Saves registers ServerStoppingEvent at EventPriority.Lowest and drains shutdown saves -> RaiseStaging().
        using var savesSub = Events.On<ServerStoppingEvent>(e =>
        {
            if (e.Reason != "world-stopping") return;
            ServiceCharacterData.RaiseStaging();
            var parsed = PlayerGearVisibilityRuntime.Parse(_store.Get(PlayerGearVisibilityRuntime.PersistService, 777, character));
            stagedBeforeClear = parsed is { Specified: (uint)PlayerGearSlots.Helmet, Hidden: 0u };
        }, EventPriority.Lowest);

        var stopping = (ServerStoppingEvent)Activator.CreateInstance(
            typeof(ServerStoppingEvent),
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            args: [100UL, "world-stopping"],
            culture: null)!;
        Events.Post(stopping);

        Assert.True(stagedBeforeClear);
        var pendingOutcome = await inflight;
        Assert.Equal(PlayerGearVisibilityStatus.StaleSession, pendingOutcome.Status);
    }
}
