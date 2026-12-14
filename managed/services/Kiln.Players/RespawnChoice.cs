// SPDX-License-Identifier: MIT
// Players.PreferredRespawnAltar and Players.SetRespawnAltar (dev.33 api-movement Q2): the world's preferred spawn altar, the
// one the Flame Altar menu's "Set as preferred spawn altar" picks.
//
// Static evidence (server 27235125, client 27234833; docs/kiln/services/villager-walk-and-travel.md "Respawn altar"):
// base_player_action's SetAsPreferredSpawnAltar branch reads the altar's BaseIdComponent.baseId (16 bytes) and writes it at
// offset 0 of DynamicServerProgress on the world's progress entity (sigdb players.preferred_altar,
// sigdb/symbols/{server,client}.d/respawn-choice.json). home_base marks the altar whose baseId equals that value
// (ClientBaseIdComponent.isPreferredSpawnAltar). The game keeps ONE such value per world, not one per player; the game's own
// check is the user group's CanExtendBase only.
//
// The per-character respawn record (KnownCharacter base and scene) is a different thing: the game updates it when a player
// walks into a spawn point's trigger (player_update_important_locations' PlayerSpawnInfoChangeEvent). Players.RespawnPointOf
// reads that record (PlayerRespawn.cs). Nothing here writes it.
//
// The change uses kiln.world's tracked write under
// kiln.players' declared name (native/services/players/players.cpp), after the game's own check and the gameplay veto
// (RespawnChoiceVeto, connected by Kiln.Gameplay: AltarActionEvent, zones, protected objects). Confirmed by reading the value
// back after the write completed in the same server session.
namespace Kiln;

/// <summary>A Flame Altar picked as the world's preferred spawn altar (<see cref="Players.PreferredRespawnAltar"/>). Since
/// 0.2.0-dev.33.3.</summary>
/// <param name="BaseId">The stable identifier of the base. The altar's entity ID can change between sessions.</param>
/// <param name="Altar">The altar entity in the server world now; <see cref="EntityId.None"/> when no loaded altar carries
/// that base id (its area is not loaded, or the altar is gone).</param>
/// <param name="Position">Where the altar stands; null when it is not in the world now.</param>
public sealed record RespawnAltar(Guid BaseId, EntityId Altar, WorldPosition? Position)
{
    /// <summary>True when the altar is in the server world now (<see cref="Altar"/> is set).</summary>
    public bool InWorld => !Altar.IsNone;

    /// <summary>In words, never null or empty: "Flame Altar", or "Flame Altar (not in the world now)".</summary>
    public string DisplayName => InWorld ? "Flame Altar" : "Flame Altar (not in the world now)";
}

/// <summary>Outcome of <see cref="Players.SetRespawnAltar"/>. Since 0.2.0-dev.33.3.</summary>
/// <param name="Ok">True when the world's preferred spawn altar is the requested altar now (read back after the write, or
/// it already was).</param>
/// <param name="Current">The world's preferred spawn altar as read last; null when none is set or it could not be read.</param>
/// <param name="Reason">Why it was refused or is not confirmed; null when <paramref name="Ok"/>.</param>
public sealed record RespawnChoiceResult(bool Ok, RespawnAltar? Current, string? Reason) : IKilnResult
{
    /// <summary>True when the write was asked for but its effect could not be confirmed (the world changed, another change
    /// replaced it, or the read back failed): the altar may or may not be the preferred one. Do not repeat blindly: read
    /// <see cref="Players.PreferredRespawnAltar"/>.</summary>
    public bool Uncertain { get; init; }

    /// <summary>In words, never null or empty: "Respawn altar set", "Respawn altar change unconfirmed" or "Respawn altar not
    /// set".</summary>
    public string DisplayName => Ok ? "Respawn altar set" : Uncertain ? "Respawn altar change unconfirmed" : "Respawn altar not set";

    /// <summary>A one-line description.</summary>
    public override string ToString() => Reason is null ? DisplayName : $"{DisplayName}: {Reason}";
}

/// <summary>What the respawn-altar change reads and writes; the game's world in production (<see cref="GameRespawnChoiceWorld"/>),
/// a script in tests.</summary>
internal interface IRespawnChoiceWorld
{
    /// <summary>The server world's session (changes with each world start and stop).</summary>
    long Session { get; }
    /// <summary>True on the server tick thread.</summary>
    bool OnTickThread { get; }
    /// <summary>The live server entity generation, or zero when identity is unverified.</summary>
    uint IncarnationOf(EntityId entity);
    /// <summary>The player's live record; null when no player in game has that entity.</summary>
    RespawnChoicePlayer? Player(EntityId player);
    /// <summary>The altar's base id, spawn kind and position; null when the entity has no base id (not a Flame Altar).</summary>
    RespawnChoiceAltarFacts? Altar(EntityId altar);
    /// <summary>The world's progress entity and its preferred base id.</summary>
    RespawnChoiceProgress Progress();
    /// <summary>The loaded altar with that base id, or none.</summary>
    RespawnAltar Resolve(Guid baseId);
    /// <summary>The gameplay veto (zones, protected objects, AltarActionEvent): null to go ahead, else why it is refused.</summary>
    string? Veto(EntityId player, EntityId altar, WorldPosition? at);
    /// <summary>The tracked write of the preferred base id.</summary>
    Task<RespawnChoiceWrite> Write(EntityId progress, Guid baseId);
}

internal readonly record struct RespawnChoicePlayer(bool InGame, bool PermissionsKnown, PlayerPermissions Permissions,
    uint Handle, ulong JoinedStep, Guid Character);

internal readonly record struct RespawnChoiceAltarFacts(Guid BaseId, RespawnKind? Kind, WorldPosition? Position);

internal readonly record struct RespawnChoiceProgress(bool Ok, EntityId Entity, Guid BaseId, string? Why);

internal readonly record struct RespawnChoiceWrite(bool Ok, bool Uncertain, string? Why);

/// <summary>The decision and confirmation logic of <see cref="Players.SetRespawnAltar"/>, over a world interface. Pure.</summary>
internal static class RespawnChoiceCore
{
    [ThreadStatic] private static bool _posting;

    internal static RespawnChoiceResult Refused(string why, RespawnAltar? current = null) => new(false, current, why);

    internal static RespawnChoiceResult Unconfirmed(string why, RespawnAltar? current = null) =>
        new(false, current, why) { Uncertain = true };

    /// <summary>The world's preferred altar now; null when none is set or it cannot be read.</summary>
    internal static RespawnAltar? Current(IRespawnChoiceWorld w)
    {
        if (!w.OnTickThread) return null;
        var p = w.Progress();
        return p.Ok && p.BaseId != Guid.Empty ? w.Resolve(p.BaseId) : null;
    }

    internal static async Task<RespawnChoiceResult> Set(IRespawnChoiceWorld w, EntityId player, EntityId altar,
        RespawnChoiceReplies? replies = null)
    {
        if (!w.OnTickThread) return Refused("requires a live server world on its simulation thread");
        var caller = ModContext.CurrentMod;
        if (caller is { Alive: false } or { Unloading: true }) return Refused("the calling mod is unloading");
        if (_posting) return Refused("a preferred altar change is already delivering its altar action");
        if (player.IsNone) return Refused("no player given");
        if (altar.IsNone) return Refused("no altar given");
        var session = w.Session;
        if (w.Player(player) is not { InGame: true } p) return Refused($"no player in game has entity {player}");
        // the game's own check (base_player_action): the user group's CanExtendBase, its only test
        if (!p.PermissionsKnown) return Refused("the player's user group rights are not known (the game asks for ExtendBase)");
        if ((p.Permissions & PlayerPermissions.ExtendBase) == 0)
            return Refused("the player's user group may not extend bases (the game's own check for this altar action)");
        if (p.Character == Guid.Empty) return Refused("the player's character identity could not be confirmed");
        if (w.Altar(altar) is not { } a || a.BaseId == Guid.Empty)
            return Refused($"entity {altar} is not a Flame Altar (no base id)");
        if (a.Kind is not RespawnKind.Base)
            return Refused($"entity {altar} is not a base spawn point (a Flame Altar's PlayerSpawnPoint is Base)");
        if (a.Position is not { } at || !double.IsFinite(at.X) || !double.IsFinite(at.Y) || !double.IsFinite(at.Z))
            return Refused("the altar's position is unavailable for the protection check");
        var before = w.Progress();
        if (!before.Ok) return Refused(before.Why ?? "the world's progress entity was not found");
        var actor = w.IncarnationOf(player);
        var baseEntity = w.IncarnationOf(altar);
        var progress = w.IncarnationOf(before.Entity);
        if (actor == 0 || baseEntity == 0 || progress == 0)
            return Refused("the player, altar or progress entity could not be identified");
        string? veto;
        _posting = true;
        try { veto = w.Veto(player, altar, a.Position); }
        finally { _posting = false; }
        // The event invokes arbitrary mod code, even for an already preferred altar.
        if (!w.OnTickThread || w.Session != session) return Refused("the server world changed during the altar action");
        if (caller is { Alive: false } or { Unloading: true } || !ReferenceEquals(caller, ModContext.CurrentMod))
            return Refused("the calling mod changed or unloaded during the altar action");
        if (veto != null) return Refused(veto, Current(w));
        if (w.IncarnationOf(player) != actor || w.IncarnationOf(altar) != baseEntity ||
            w.IncarnationOf(before.Entity) != progress || w.Player(player) != p || w.Altar(altar) != a || w.Progress() != before)
            return Refused("the player, altar or world preference changed during the altar action");
        // Only an immediate backend can skip the write. A retired reply does not establish
        // native cancellation. Serialize every real choice (even A after B) through the writer,
        // which reports Unchanged when the field still matches at execution.
        if (replies == null && before.BaseId == a.BaseId)
            return new RespawnChoiceResult(true, new RespawnAltar(a.BaseId, altar, a.Position), null);

        try
        {
            var pending = w.Write(before.Entity, a.BaseId);
            if (replies != null && !pending.IsCompleted)
                return await replies.Track(session, pending, Confirm).ConfigureAwait(false);
            return Confirm(await pending);
        }
        catch (OperationCanceledException)
        {
            return Unconfirmed("the write was cancelled before it completed (the mod unloaded or the world stopped)");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NotSupportedException or KeyNotFoundException)
        {
            return Unconfirmed($"the altar change could not be confirmed: {ex.Message}");
        }

        RespawnChoiceResult Confirm(RespawnChoiceWrite written)
        {
            if (w.Session != session) return Unconfirmed("the server world changed before the change was confirmed");
            if (!written.Ok)
                return written.Uncertain ? Unconfirmed(written.Why ?? "the write did not confirm")
                    : Refused(written.Why ?? "the write was refused");
            if (!w.OnTickThread) return Unconfirmed("the write completed off the server tick thread, where the value cannot be read back");
            var after = w.Progress();
            if (!after.Ok) return Unconfirmed(after.Why ?? "the world's progress entity could not be read back");
            if (after.Entity != before.Entity || w.IncarnationOf(after.Entity) != progress ||
                w.IncarnationOf(altar) != baseEntity || w.Altar(altar) is not { Kind: RespawnKind.Base } live || live.BaseId != a.BaseId)
                return Unconfirmed("the progress entity or altar changed before confirmation", CurrentOf(w, after));
            if (after.BaseId != a.BaseId)
                return Unconfirmed("another change replaced the preferred altar before it was read back", CurrentOf(w, after));
            return new RespawnChoiceResult(true, new RespawnAltar(live.BaseId, altar, live.Position), null);
        }
    }

    private static RespawnAltar? CurrentOf(IRespawnChoiceWorld w, RespawnChoiceProgress p) =>
        p.Ok && p.BaseId != Guid.Empty ? w.Resolve(p.BaseId) : null;
}

/// <summary>The game's world behind <see cref="IRespawnChoiceWorld"/>: kiln.world reads, the player list and the tracked
/// write under kiln.players' declared name.</summary>
internal sealed class GameRespawnChoiceWorld : IRespawnChoiceWorld
{
    internal static readonly GameRespawnChoiceWorld Instance = new();
    internal readonly Lazy<RespawnChoiceReplies> Replies = new(RespawnChoiceReplies.Start);

    private ulong _identityOwner;

    public uint IncarnationOf(EntityId entity)
    {
        if (!Capabilities.Is("world.entity_incarnation")) return 0;
        if (_identityOwner == 0) _identityOwner = Backend.Current.OwnerCreate("kiln.players.respawn");
        var live = WorldConcurrent.OpenForService(_identityOwner, entity);
        return live.IsOk ? live.Value.Generation : 0;
    }

    public long Session => Lifecycle.ServerSession;
    public bool OnTickThread => Game.IsTickThread && Backend.Current.OnServerWorldThread &&
        Lifecycle.Phase is (ServerPhase.Starting or ServerPhase.Running) && World.Available && World.Status.WorldLive;

    public RespawnChoicePlayer? Player(EntityId player) =>
        Players.Find(player) is { } p ? new RespawnChoicePlayer(p.InGame, p.PermissionsKnown, p.Permissions,
            p.Handle, p.JoinedStep, p.CharacterId) : null;

    public RespawnChoiceAltarFacts? Altar(EntityId altar)
    {
        if (Players.RespawnChoiceLayoutNow() is not { } l) return null;
        Span<byte> id = stackalloc byte[16];
        if (!World.TryReadAt(altar, "BaseIdComponent", l.BaseIdOffset, id)) return null;
        RespawnKind? kind = World.TryRead<byte>(altar, "PlayerSpawnPoint", out var target) &&
                            Players.SpawnTypeOf(target) is { } k ? k : null;
        return new RespawnChoiceAltarFacts(new Guid(id), kind, World.Position(altar));
    }

    public RespawnChoiceProgress Progress()
    {
        var found = World.Find(Players.ProgressComponent);
        if (found.Count != 1)
            return new RespawnChoiceProgress(false, EntityId.None, Guid.Empty, found.Count == 0
                ? "the world has no progress entity (DynamicServerProgress) now"
                : $"the world has {found.Count} entities with DynamicServerProgress (one expected)");
        Span<byte> id = stackalloc byte[16];
        return World.TryReadAt(found[0], Players.ProgressComponent, 0, id)
            ? new RespawnChoiceProgress(true, found[0], new Guid(id), null)
            : new RespawnChoiceProgress(false, found[0], Guid.Empty, "the world's DynamicServerProgress could not be read");
    }

    public RespawnAltar Resolve(Guid baseId)
    {
        if (Players.RespawnChoiceLayoutNow() is { } l)
        {
            Span<byte> id = stackalloc byte[16];
            foreach (var e in World.Find("BaseIdComponent"))
                if (World.TryReadAt(e, "BaseIdComponent", l.BaseIdOffset, id) && new Guid(id) == baseId &&
                    World.TryRead<byte>(e, "PlayerSpawnPoint", out var target) && Players.SpawnTypeOf(target) == RespawnKind.Base)
                    return new RespawnAltar(baseId, e, World.Position(e));
        }
        return new RespawnAltar(baseId, EntityId.None, null);
    }

    public string? Veto(EntityId player, EntityId altar, WorldPosition? at)
    {
        if (Players.RespawnChoiceVeto is not { } veto || Players.RespawnProtectionReady?.Invoke() != true)
            return "the gameplay veto or its altar protections are unavailable";
        return veto(player, altar, at);
    }

    public async Task<RespawnChoiceWrite> Write(EntityId progress, Guid baseId)
    {
        if (Submit(progress, baseId, out var why) is not { } pending) return new RespawnChoiceWrite(false, false, why);
        var r = await pending.ConfigureAwait(false);
        // every status but Written and Unchanged leaves the component as it was (or never ran): a refusal, not a doubt
        return r.Ok ? new RespawnChoiceWrite(true, false, null) : new RespawnChoiceWrite(false, false, $"{r.Status}: {r.Reason}");
    }

    private static unsafe Task<WorldWriteResult>? Submit(EntityId progress, Guid baseId, out string? why)
    {
        try
        {
            var t = WorldWrites.Use("Players.SetRespawnAltar", progress);
            why = null;
            return WorldWrites.Submit(t, progress, Players.ProgressComponent, 0, baseId.ToByteArray(), whole: false,
                change: null, who: Players.RespawnChoiceWho);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            why = e.Message;
            return null;
        }
    }
}

public static partial class Players
{
    /// <summary>The sigdb feature for the field (static evidence: base_player_action's write of the preferred base id).</summary>
    internal const string PreferredAltarCapability = "players.preferred_altar";

    internal static IRespawnChoiceWorld? ScriptedRespawnWorld;  // TestKit's one active harness

    /// <summary>The change: the field, the player records, the altar action's layout and kiln.players' tracked write.</summary>
    internal const string RespawnChoiceCapability = "players.respawn_choice";

    /// <summary>The component that holds the world's preferred base id at offset 0 (kiln.world's name for it).</summary>
    internal const string ProgressComponent = "DynamicServerProgress";

    /// <summary>kiln.players' declared name for its tracked writes (native/services/players/players.cpp).</summary>
    internal const string RespawnChoiceWho = "kiln.players";

    /// <summary>The gameplay veto, connected by Kiln.Gameplay (RespawnChoiceVeto.cs there): null to go ahead, else why it is
    /// refused. Arguments: player, altar, the altar's position.</summary>
    internal static volatile Func<EntityId, EntityId, WorldPosition?, string?>? RespawnChoiceVeto;
    internal static volatile Func<bool>? RespawnProtectionReady;

    internal readonly record struct RespawnChoiceLayout(int BaseIdOffset);

    private static RespawnChoiceLayout? _respawnChoiceLayout;
    private static string _respawnChoiceWhy = "kiln.types has not read the game's reflection yet";
    private static bool _respawnChoiceLowered;

    internal static RespawnKind? SpawnTypeOf(byte target) => SpawnTypes.TryFrom(target, out var kind, out _) ? kind : null;

    /// <summary>BaseIdComponent.baseId's place from the game's reflection (16 bytes); null when it is not there.</summary>
    internal static RespawnChoiceLayout? RespawnChoiceLayoutNow()
    {
        lock (RespawnGate)
        {
            if (_respawnChoiceLayout is { } l) return l;
            if (!GameTypes.Available) return null;
            _respawnChoiceLayout = ResolveRespawnChoiceLayout(ReflectedField, out _respawnChoiceWhy);
            return _respawnChoiceLayout;
        }
    }

    /// <summary>A struct field's offset and size from the game's reflection; null when the type or field is not there.</summary>
    private static (int Offset, int Size)? ReflectedField(string type, string field) =>
        GameTypes.Find(type) is { Kind: GameTypeKind.Struct } t && t.Field(field) is { } f ? (f.Offset, f.Type.Size) : null;

    /// <summary>The layout from a field lookup (type, field) → (offset, size). Pure.</summary>
    internal static RespawnChoiceLayout? ResolveRespawnChoiceLayout(Func<string, string, (int Offset, int Size)?> field, out string why)
    {
        if (field("keen::ecs::BaseIdComponent", "baseId") is not { Offset: >= 0 and <= int.MaxValue - 16, Size: 16 } id)
        {
            why = "the game's reflection has no 16-byte keen::ecs::BaseIdComponent.baseId on this build";
            return null;
        }
        if (field("keen::ecs::PlayerSpawnPoint", "target") is not { Offset: 0, Size: 1 })
        {
            why = "the game's reflection has no one-byte keen::ecs::PlayerSpawnPoint.target at offset 0 on this build";
            return null;
        }
        why = "";
        return new RespawnChoiceLayout(id.Offset);
    }

    /// <summary>The world's preferred spawn altar (since 0.2.0-dev.33.3): the Flame Altar the altar menu's "Set as preferred spawn
    /// altar" picked, marked as preferred on every altar's menu. The game keeps one per world, shared by every player; a
    /// player's own respawn point (the last spawn point they walked into) is <see cref="RespawnPointOf"/>. Server, tick
    /// thread; a host reads its server world.</summary>
    /// <returns>The altar, or null without a live server step, a readable progress entity or a preference. When the base id is set
    /// but no loaded altar carries it, <see cref="RespawnAltar.Altar"/> is <see cref="EntityId.None"/>.</returns>
    /// <exception cref="KilnUnavailableException"><c>players.preferred_altar</c> is off (no static evidence for this game
    /// build, kiln.world or the game's reflection missing).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(PreferredAltarCapability)]
    public static RespawnAltar? PreferredRespawnAltar()
    {
        Services.RequireTickThread("Players.PreferredRespawnAltar");
        ServiceCaps.Require(PreferredAltarCapability);
        return RespawnChoiceCore.Current(ScriptedRespawnWorld ?? GameRespawnChoiceWorld.Instance);
    }

    /// <summary>Makes <paramref name="altar"/> the world's preferred spawn altar on behalf of <paramref name="player"/>, as the
    /// altar menu's "Set as preferred spawn altar" does (since 0.2.0-dev.33.3). The player's group must be allowed to extend bases.
    /// Object and zone rules can cancel the injected <c>AltarActionEvent</c> for <c>SetAsSpawn</c>. Handlers that receive
    /// canceled events can change that decision. A canceled action leaves the choice unchanged.
    /// The preference is shared by the world. The player's own last respawn
    /// point (<see cref="RespawnPointOf"/>) is unchanged. A tracked write is confirmed by reading the server value
    /// back in the same session with the original progress entity and altar. Confirmation covers the server value only. Server tick thread, including a host's
    /// server world. A joined client has no authority.</summary>
    /// <param name="player">The in-game player making the choice. Their character identity must be available.</param>
    /// <param name="altar">A Flame Altar in the server world now (an entity with the game's base id and a Base spawn point).</param>
    /// <returns>Ok with <see cref="RespawnChoiceResult.Current"/> the altar, refused with a reason, or
    /// <see cref="RespawnChoiceResult.Uncertain"/> when the write was asked for and its effect could not be confirmed.</returns>
    /// <exception cref="KilnUnavailableException"><c>players.respawn_choice</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(RespawnChoiceCapability)]
    public static Task<RespawnChoiceResult> SetRespawnAltar(EntityId player, EntityId altar)
    {
        Services.RequireTickThread("Players.SetRespawnAltar");
        ServiceCaps.Require(RespawnChoiceCapability);
        if (ScriptedRespawnWorld is { } fake) return RespawnChoiceCore.Set(fake, player, altar);
        var world = GameRespawnChoiceWorld.Instance;
        return RespawnChoiceCore.Set(world, player, altar, world.OnTickThread ? world.Replies.Value : null);
    }

    /// <summary>players.preferred_altar (sigdb, lowered here when its runtime inputs are missing) and players.respawn_choice
    /// (the change) in the capability registry (from PlayersCaps.Report).</summary>
    internal static void ReportRespawnChoiceCapability()
    {
        if (ScriptedRespawnWorld != null) return;  // the kit owns its two capability rows
        if (!World.Available)
        {
            ServiceCaps.LowerOff(PreferredAltarCapability, CapabilityReason.ServiceMissing, "kiln.world is not loaded");
            ServiceCaps.Static(RespawnChoiceCapability, false, CapabilityReason.ServiceMissing, "kiln.world is not loaded", "kiln.world");
            _respawnChoiceLowered = true;
            return;
        }
        if (RespawnChoiceLayoutNow() is null)
        {
            if (!GameTypes.Available)
            {
                ServiceCaps.LowerOff(PreferredAltarCapability, CapabilityReason.ServiceMissing,
                    "waits for the reflected altar and spawn point layouts");
                _respawnChoiceLowered = true;
                ServiceCaps.Session(RespawnChoiceCapability, false, "waits for kiln.types (the game's reflection)", "kiln.world",
                    PreferredAltarCapability);
                return;
            }
            ServiceCaps.LowerOff(PreferredAltarCapability, CapabilityReason.SymbolMissing, _respawnChoiceWhy);
            ServiceCaps.Static(RespawnChoiceCapability, false, CapabilityReason.SymbolMissing, _respawnChoiceWhy, PreferredAltarCapability);
            _respawnChoiceLowered = true;
            return;
        }
        if (_respawnChoiceLowered) ServiceCaps.TakeBackOff(PreferredAltarCapability);
        _respawnChoiceLowered = false;
        string[] needs = [PreferredAltarCapability, "players.records", "characters.id", "gameplay.altar_actions",
            World.TrackedWritesCapability, WorldConcurrent.Capability, "world.entity_incarnation"];
        if (RespawnChoiceVeto == null || RespawnProtectionReady?.Invoke() != true ||
            !TableHere || !PlayerCharacters.Available)
        {
            ServiceCaps.Static(RespawnChoiceCapability, false, CapabilityReason.ServiceMissing,
                "requires live player records, character identity and the gameplay altar protections", needs);
            return;
        }
        var info = WorldWrites.Info(ProgressComponent, RespawnChoiceWho);
        if (info.State == WorldWriteState.Pending || (info.State == WorldWriteState.Ready && !info.FactsKnown))
        {
            ServiceCaps.Session(RespawnChoiceCapability, false, "waits for a server world (the tracked write program)", needs);
            return;
        }
        var why = RespawnChoiceOff(info.State, info.Reason, info.ComponentSize, needs.FirstOrDefault(n => !Capabilities.Is(n)));
        ServiceCaps.Static(RespawnChoiceCapability, why is null,
            info.State == WorldWriteState.NotDeclared ? CapabilityReason.ServiceMissing : CapabilityReason.SymbolMissing,
            why ?? "", needs);
    }

    /// <summary>Why players.respawn_choice is off; null when it is on. Pure.</summary>
    internal static string? RespawnChoiceOff(WorldWriteState state, string? reason, int componentSize, string? missingInput)
    {
        if (state != WorldWriteState.Ready)
            return $"kiln.players' tracked write of {ProgressComponent} is not ready ({state})" + (reason is null ? "" : $": {reason}");
        if (componentSize < 16)
            return $"{ProgressComponent} is {componentSize} bytes on this build (16 expected at least)";
        return missingInput is null ? null : $"needs {missingInput}: {Capabilities.Why(missingInput)}";
    }
}
