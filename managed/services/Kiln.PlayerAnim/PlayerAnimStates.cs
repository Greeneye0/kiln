// SPDX-License-Identifier: MIT
// Kiln.PlayerAnim: the managed face of kiln.playeranim (native/core/abi/services/kiln_playeranim.h). Mods' states in the
// player's animation graph, merged from every enabled mod's assets/player-states.json and the states mods define in their
// OnBoot, once, at boot. The record a state is written as, the lookup (game states, mod states, the served graph's state and
// hash) and a definition from code.
// Both sides, any thread. Capability: anim.player_states.
using System.Buffers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kiln;

/// <summary>A state a mod adds to the player's animation graph: the C# form of one entry of
/// <c>assets/player-states.json</c>. The mod id is the defining mod's; the file has no <c>mod</c> key.</summary>
/// <param name="Name">The state's name: 1 to 64 characters, no <c>/</c>, case-sensitive, unique in the mod. Its GUID is
/// <see cref="PlayerAnimStates.GuidOf"/>(mod, name).</param>
/// <param name="Clip">A clip of this mod's cook by name, or a GUID written out (a clip the game or another mod serves).</param>
/// <param name="Like">A state of the player's graph by its debug name (<c>State</c>, or <c>Machine/State</c> when several
/// machines have the name). The new state sits where it sits, is entered and left as it is, and plays its clip as it
/// does.</param>
[AnyThread]
public sealed record PlayerAnimState(string Name, string Clip, string Like)
{
    /// <summary>Blend-in time in seconds, 0 or more (known to work up to 5); null: the neighbour's.</summary>
    public float? BlendIn { get; init; }

    /// <summary>Whether the clip loops; null: the clip's own flag.</summary>
    public bool? Loop { get; init; }

    /// <summary>Play speed, above 0; null: 1.</summary>
    public float? Speed { get; init; }

    /// <summary>The state is for the villagers too: Kiln adds it to the villagers' animation graph (the game's villagers on
    /// the player's skeleton) as well, and <see cref="Like"/> is looked up there on its own. There a state may be like a state
    /// of the player's melee machines (unarmed, sword and shield, greatsword, hammer, dual daggers) or like
    /// <c>Block_FullBody</c>, and a pose like <c>Parry_FullBody</c> goes beside their hit state.
    /// <see cref="PlayerAnimStateInfo.VillagerStatus"/> says what became of it. The code form of <c>"villagers": true</c>.
    /// Since 0.2.0-dev.33.33.</summary>
    public bool Villagers { get; init; }
}

/// <summary>How a sequence enters a state.</summary>
public enum PlayerAnimStateKind
{
    /// <summary><c>SetAnimationEvent.animationName</c> = the state's GUID (full-body machines).</summary>
    State = 0,
    /// <summary><c>SetAnimationOverlayEvent.overlayName</c> = the state's GUID (overlay machines).</summary>
    Overlay = 1,
    /// <summary>A looping whole-body pose entered by its animation sequence.</summary>
    Pose = 2,
}

/// <summary>Where a mod's state stands.</summary>
public enum PlayerAnimStateStatus
{
    /// <summary>In the graph this process serves: a sequence that names it enters it.</summary>
    Live = 0,
    /// <summary>Not merged; the reason says why. The mod's other states are not affected.</summary>
    Refused = 1,
    /// <summary>Defined from code in the mod's OnBoot and staged for this start's boot merge: not in the graph until that
    /// merge has run. The game reads the player's graph once per process, so a definition after the merge is refused
    /// and a state changed in code takes effect at the next start, on every side that has the mod.</summary>
    Pending = 2,
    /// <summary>The merge is off on this game build; the reason is the service's.</summary>
    Unavailable = 3,
}

/// <summary>What the player's graph is.</summary>
public enum PlayerAnimGraphState
{
    /// <summary>The service is missing or turned off, or the merge cannot be proven on this game build: the game's own
    /// graph is served.</summary>
    Off = 0,
    /// <summary>The game's resource service is not up yet: nothing is merged yet.</summary>
    Waiting = 1,
    /// <summary>No state to merge (none defined, or every one refused): the game's own graph.</summary>
    Untouched = 2,
    /// <summary>The merged graph is served.</summary>
    Merged = 3,
}

/// <summary>A state of the game's own player graph. The graph holds ids, never GUIDs.</summary>
/// <param name="Machine">The debug name of the machine it is in.</param>
/// <param name="Name">Its debug name.</param>
/// <param name="Kind">How a sequence enters it.</param>
/// <param name="Ids">What enters it: one id for most states, four for a jump-attack state (one per weapon family), none
/// for a state no id enters (such as <c>Idle_Block</c>).</param>
[AnyThread]
public sealed record PlayerAnimGameState(string Machine, string Name, PlayerAnimStateKind Kind, IReadOnlyList<uint> Ids);

/// <summary>A state a mod defines, in its <c>assets/player-states.json</c> or from code.</summary>
/// <param name="Mod">The defining mod's id.</param>
/// <param name="Name">The state's name.</param>
/// <param name="Guid"><see cref="PlayerAnimStates.GuidOf"/>(Mod, Name): what a sequence event names.</param>
/// <param name="Id"><see cref="PlayerAnimStates.IdOf"/>(Guid): what the graph compares.</param>
/// <param name="Kind">How a sequence enters it (follows from the neighbour's machine).</param>
/// <param name="Status">Live, Refused or Unavailable. (Pending is what <see cref="PlayerAnimStates.Define"/> and
/// <see cref="PlayerAnimStates.DefinePose"/> answer before the merge; the lookup does not report it.)</param>
/// <param name="Like">The game state it is like, as written.</param>
/// <param name="Machine">The debug name of the machine it is in; empty when it was not placed.</param>
/// <param name="Reason">Why it is not live; empty when it is.</param>
[AnyThread]
public sealed record PlayerAnimStateInfo(string Mod, string Name, Guid Guid, uint Id, PlayerAnimStateKind Kind,
    PlayerAnimStateStatus Status, string Like, string Machine, string Reason)
{
    /// <summary>A pose that begins as far through its clip as the pose before it (<see cref="PlayerAnimPose.Sync"/>, or
    /// <c>"sync"</c> in the file). Since 0.2.0-dev.33.31.</summary>
    public bool Sync { get; init; }

    /// <summary>The mod asked for the state in the villagers' graph too (<see cref="PlayerAnimState.Villagers"/>,
    /// <see cref="PlayerAnimPose.Villagers"/>, or <c>"villagers"</c> in the file). Since 0.2.0-dev.33.33.</summary>
    public bool Villagers { get; init; }

    /// <summary>What became of it in the villagers' graph, beside <see cref="Status"/> for the player's; null when the mod
    /// did not ask for it there. Since 0.2.0-dev.33.33.</summary>
    public PlayerAnimStateStatus? VillagerStatus { get; init; }

    /// <summary>Why it is not in the villagers' graph; empty when it is, or when it was not asked for. Since
    /// 0.2.0-dev.33.33.</summary>
    public string VillagerReason { get; init; } = "";

    /// <summary>First second in the original clip. Zero for a whole clip. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public float From { get; init; }

    /// <summary>Last second of the selected part, after fitting it to the served clip. Null without a part. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public float? To { get; init; }

    /// <summary>Clip seconds per second of playback. One at the cooked pace. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public float Speed { get; init; } = 1;

    /// <summary>This pose uses the server clock. Includes parts and poses that play once. False on an older service. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public bool Timed { get; init; }

    /// <summary>Whether the pose repeats. Null for an older service or a state that leaves this to the clip. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public bool? Loop { get; init; }
}

/// <summary>Whose animation graph a graph resource is, as this side serves it (<see cref="AnimationGraphInfo.Source"/>).
/// Since 0.2.0-dev.33.33.</summary>
public enum AnimationGraphSource
{
    /// <summary>The game's own graph.</summary>
    Game = 0,
    /// <summary>Kiln's merge: the game's graph (or a mod's, <see cref="AnimationGraphInfo.Mod"/>) with states added.</summary>
    Kiln = 1,
    /// <summary>A mod's own graph, in place of the game's or beside it.</summary>
    Mod = 2,
}

/// <summary>An animation graph as this side serves it: which one, whose, its hash, and what it can be asked to play.
/// <see cref="PlayerAnimStates.AnimationGraph"/> gives one for a graph's GUID, <c>Villager.AnimationGraph</c> for a
/// villager. Since 0.2.0-dev.33.33.</summary>
/// <param name="Graph">The graph resource's GUID.</param>
/// <param name="Source">Whose it is.</param>
/// <param name="Mod">For <see cref="AnimationGraphSource.Mod"/>, the mod whose graph it is; for
/// <see cref="AnimationGraphSource.Kiln"/>, the mod whose graph Kiln added to, empty when it is the game's; otherwise
/// empty.</param>
/// <param name="Hash">16 hex digits of the served graph, as <see cref="PlayerAnimStates.GraphHash"/>; all zero when it is
/// the game's own.</param>
[AnyThread]
public sealed record AnimationGraphInfo(Guid Graph, AnimationGraphSource Source, string Mod, string Hash)
{
    /// <summary>The graph in words, for a log line or a message; never empty.</summary>
    public string DisplayName
    {
        get
        {
            var what = Graph == PlayerAnimStates.VillagerGraphId ? "villager graph"
                : Graph == PlayerAnimStates.PlayerGraphId ? "player graph"
                : $"animation graph {Graph:D}";
            return Source switch
            {
                AnimationGraphSource.Mod => $"{(string.IsNullOrEmpty(Mod) ? "a mod" : Mod)}'s {what}",
                AnimationGraphSource.Kiln when string.IsNullOrEmpty(Mod) => $"Kiln's merged {what}",
                AnimationGraphSource.Kiln => $"Kiln's merge into {Mod}'s {what}",
                _ => $"the game's {what}",
            };
        }
    }

    /// <summary>Whether the graph, as served now, enters a state on <paramref name="stateId"/>
    /// (<see cref="PlayerAnimStates.IdOf"/> of the state GUID a sequence's <c>SetAnimationEvent</c> names). False also when
    /// the graph cannot be read. An overlay's id is not such an id. Any thread.</summary>
    public bool Enters(uint stateId) => PlayerAnimStates.GraphEnters(Graph, stateId);
}

/// <summary>The answer to <see cref="PlayerAnimStates.Define"/> and <see cref="PlayerAnimStates.DefinePose"/>.
/// <see cref="Ok"/> is true only when the state is <see cref="PlayerAnimStateStatus.Live"/>.
/// <see cref="PlayerAnimStateStatus.Pending"/> means the definition is staged in the mod's OnBoot for this start's boot
/// merge and is not in the graph yet: whether the merge takes it is <see cref="PlayerAnimStates.Find"/>'s answer after
/// the merge (live, or refused with its reason). If the caller has no bound author, Define refuses the call
/// with an empty Mod and Guid and a zero Id.</summary>
/// <param name="Mod">The defining mod's id.</param>
/// <param name="Name">The state's name.</param>
/// <param name="Guid">The state's GUID (<see cref="PlayerAnimStates.GuidOf"/>).</param>
/// <param name="Id">The state's id in the graph (<see cref="PlayerAnimStates.IdOf"/>).</param>
/// <param name="Status">Live, Pending or Refused.</param>
/// <param name="Reason">Null when live; "staged for this boot's graph merge" when pending; the reason when refused.</param>
[AnyThread]
public sealed record PlayerAnimDefineResult(string Mod, string Name, Guid Guid, uint Id, PlayerAnimStateStatus Status, string? Reason)
    : IKilnResult
{
    /// <summary>True only for <see cref="PlayerAnimStateStatus.Live"/>.</summary>
    public bool Ok => Status == PlayerAnimStateStatus.Live;
}

/// <summary>Mods' states in the player's animation graph (<c>kiln.playeranim</c>). Kiln merges every enabled mod's
/// <c>assets/player-states.json</c> and the states mods define in their OnBoot (<see cref="Define"/>) into the player's
/// graph once, at boot, on the server and on each client with the same mods, and serves the result for the whole process; the join handshake refuses a client whose graph differs.
/// Both sides, any thread. Without the service (an older native side) <see cref="Available"/> is false, the graph is
/// <see cref="PlayerAnimGraphState.Off"/> and the lookups answer empty; asking never throws.
/// Capability: <c>anim.player_states</c>. Guide: <c>docs/kiln/services/playeranim.md</c>.</summary>
/// <remarks>Every type of this library starts with <c>PlayerAnim</c>: Kiln.Players' <c>PlayerState…</c> family
/// (<c>PlayerStates</c>, <c>PlayerState</c>, <c>PlayerStateInfo</c>, <c>PlayerStateId</c> and more: the game's player state
/// flags and the join state) means something else. These are states of the player's animation graph.</remarks>
public static unsafe partial class PlayerAnimStates
{
    /// <summary>The capability this class answers for.</summary>
    internal const string Capability = "anim.player_states";

    /// <summary>What <see cref="GraphHash"/> is for the game's own graph, and on a side without the service.</summary>
    internal const string NoHash = "0000000000000000";

    internal const string StagedForMerge = "staged for this boot's graph merge";
    internal const string OnlyInOnBoot =
        "definitions from code are not available outside the mod's OnBoot: call PlayerAnimStates.Define in OnBoot " +
        "(\"boot\": true in kiln.mod.json), or write the state in assets/player-states.json";
    internal const string NoLongerTakes =
        "the service no longer takes definitions for this start: the player's graph is merged once, when the game's resources come up";

    private static readonly Guid Namespace = new("6f6d2a44-53c1-5c52-9d51-0a3c6e1f2b77");
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static PlayerAnimNative.Table* _table;
    private static PlayerAnimNative.Table* T => _table != null ? _table : (_table = PlayerAnimNative.Get());

    /// <summary>True when the native service <c>kiln.playeranim</c> is here.</summary>
    [AnyThread]
    public static bool Available => T != null;

    /// <summary>What the player's graph is on this side: <see cref="PlayerAnimGraphState.Off"/> without the service.</summary>
    [AnyThread]
    public static PlayerAnimGraphState Graph
    {
        get
        {
            var t = T;
            if (t == null) return PlayerAnimGraphState.Off;
            var s = t->State();
            return s is >= 0 and <= (int)PlayerAnimGraphState.Merged ? (PlayerAnimGraphState)s : PlayerAnimGraphState.Off;
        }
    }

    /// <summary>Which graph this side serves: 16 hex digits (the first 8 bytes of SHA-256 over the served graph), all
    /// zero when it is the game's own (untouched, off, waiting) or the service is missing. Server and client must have
    /// the same to play the same states.</summary>
    [AnyThread]
    public static string GraphHash
    {
        get
        {
            var t = T;
            if (t == null) return NoHash;
            var h = t->GraphHash().ToString();
            return IsHash(h) ? h : NoHash;
        }
    }

    internal static bool IsHash(string h) => h.Length == 16 && h.All(Uri.IsHexDigit);

    // ---- the villager graph (since 0.2.0-dev.31.33; public since 0.2.0-dev.33.33; docs/kiln/services/playeranim.md) ----

    /// <summary>The capability of the villager graph's merge.</summary>
    internal const string VillagerCapability = "anim.villager_states";

    /// <summary>What Kiln did to the villagers' graph (the one the game's villagers on the player's skeleton use) on this
    /// side: <see cref="PlayerAnimGraphState.Merged"/> when it serves a graph with the player's combat machines or mods'
    /// villager states, <see cref="PlayerAnimGraphState.Untouched"/> when there was nothing to add in this start,
    /// <see cref="PlayerAnimGraphState.Off"/> when the merge cannot be proven, without the service or on an older one. For the
    /// graph one villager really uses, see <c>Villager.AnimationGraph</c>. Since 0.2.0-dev.33.33. Any thread.</summary>
    [AnyThread]
    public static PlayerAnimGraphState VillagerGraph
    {
        get
        {
            var t = T;
            if (t == null || !PlayerAnimNative.HasVillager(t)) return PlayerAnimGraphState.Off;
            var s = t->VillagerState();
            return s is >= 0 and <= (int)PlayerAnimGraphState.Merged ? (PlayerAnimGraphState)s : PlayerAnimGraphState.Off;
        }
    }

    /// <summary>Which villager graph Kiln serves on this side (as <see cref="GraphHash"/>): all zero when it is not Kiln's
    /// merge. Server and client must have the same. Since 0.2.0-dev.33.33. Any thread.</summary>
    [AnyThread]
    public static string VillagerGraphHash
    {
        get
        {
            var t = T;
            if (t == null || !PlayerAnimNative.HasVillager(t)) return NoHash;
            var h = t->VillagerGraphHash().ToString();
            return IsHash(h) ? h : NoHash;
        }
    }

    /// <summary>Whether Kiln's merged villager graph enters a state on <paramref name="stateId"/> (<see cref="IdOf"/> of the
    /// state GUID a sequence names). False when Kiln serves no merge of it; <see cref="AnimationGraphInfo.Enters"/> asks a
    /// graph itself, whoever's it is. Since 0.2.0-dev.33.33. Any thread.</summary>
    [AnyThread]
    public static bool VillagerEnters(uint stateId)
    {
        var t = T;
        return t != null && PlayerAnimNative.HasVillager(t) && t->VillagerEnters(stateId) == 1;
    }

    // ---- any animation graph (since 0.2.0-dev.33.33) ----

    internal static readonly Guid PlayerGraphId = new("21319e83-5087-4fff-8795-22997843649e");
    internal static readonly Guid VillagerGraphId = new("402df515-5965-4b01-a17b-17d482a91af4");

    /// <summary>The animation graph resource <paramref name="graph"/> as this side serves it: whose it is, its hash, and
    /// whether it enters a state. Null: there is no such graph, it cannot be asked yet (the game's resources are not up), or
    /// the service is missing or older. Since 0.2.0-dev.33.33. Any thread.</summary>
    /// <param name="graph">The graph resource's GUID.</param>
    [AnyThread]
    public static AnimationGraphInfo? AnimationGraph(Guid graph)
    {
        var t = T;
        if (!PlayerAnimNative.HasGraphs(t)) return null;
        var guid = stackalloc byte[16];
        graph.TryWriteBytes(new Span<byte>(guid, 16));
        PlayerAnimNative.GraphInfo info = default;
        info.Size = (uint)sizeof(PlayerAnimNative.GraphInfo);
        if (t->GraphInfo(guid, &info) != PlayerAnimNative.Ok || info.Source > (uint)AnimationGraphSource.Mod) return null;
        var hash = info.Hash.ToString();
        return new AnimationGraphInfo(graph, (AnimationGraphSource)info.Source, info.Mod.ToString(), IsHash(hash) ? hash : NoHash);
    }

    internal static bool GraphEnters(Guid graph, uint stateId) => GraphEntersOrUnknown(graph, stateId) == true;

    /// <summary><see cref="GraphEnters"/>, or null when the graph cannot be read (nothing serves it, or its bytes do not decode).</summary>
    internal static bool? GraphEntersOrUnknown(Guid graph, uint stateId)
    {
        var t = T;
        if (!PlayerAnimNative.HasGraphs(t)) return null;
        var guid = stackalloc byte[16];
        graph.TryWriteBytes(new Span<byte>(guid, 16));
        uint enters = 0;
        return t->GraphEnters(guid, stateId, &enters) == PlayerAnimNative.Ok ? enters == 1 : null;
    }

    /// <summary>The game's own states with this name, <c>State</c> or <c>Machine/State</c>. Empty: the game's graph has
    /// no such state (or it cannot be read on this build, or the service is missing). One entry: that state. Several:
    /// the bare name is in several machines, one entry each, in the graph's order; name it as <c>Machine/State</c>.
    /// An older service table without <c>game_state_at</c> describes only the first of several in full: there the others
    /// have an empty <see cref="PlayerAnimGameState.Machine"/> and no ids.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    [AnyThread]
    public static IReadOnlyList<PlayerAnimGameState> FindGameStates(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var t = T;
        if (t == null || name.Length == 0) return [];
        var bytes = Encoding.UTF8.GetBytes(name);
        PlayerAnimNative.GameState g = default;
        g.Size = (uint)sizeof(PlayerAnimNative.GameState);
        uint matches = 0;
        fixed (byte* p = bytes)
        {
            var s = new NativeStr { Ptr = p, Len = (nuint)bytes.Length };
            if (t->GameState(s, &g, &matches) != PlayerAnimNative.Ok || matches == 0) return [];
            var count = (int)Math.Min(matches, 64u);
            var list = new List<PlayerAnimGameState>(count) { Game(&g, GameIds(t, s, g.IdCount, null)) };
            var full = PlayerAnimNative.HasAt(t);
            for (uint i = 1; i < count; i++)
            {
                PlayerAnimNative.GameState gi = default;
                gi.Size = (uint)sizeof(PlayerAnimNative.GameState);
                if (full && t->GameStateAt(s, i, &gi) == PlayerAnimNative.Ok) list.Add(Game(&gi, GameIds(t, s, gi.IdCount, i)));
                else list.Add(new PlayerAnimGameState("", g.Name.ToString(), (PlayerAnimStateKind)g.Kind, []));
            }
            return list;
        }
    }

    private static PlayerAnimGameState Game(PlayerAnimNative.GameState* g, uint[] ids) =>
        new(g->Machine.ToString(), g->Name.ToString(), (PlayerAnimStateKind)g->Kind, ids);

    /// <summary>The ids of the first match (<paramref name="index"/> null: game_state_ids) or of match
    /// <paramref name="index"/> (game_state_ids_at).</summary>
    private static uint[] GameIds(PlayerAnimNative.Table* t, NativeStr name, uint hint, uint? index)
    {
        var capacity = Math.Max(hint, 4u);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var ids = new uint[capacity];
            nuint count = 0;
            int rc;
            fixed (uint* p = ids)
                rc = index is { } i ? t->GameStateIdsAt(name, i, p, capacity, &count) : t->GameStateIds(name, p, capacity, &count);
            if (rc == PlayerAnimNative.BufferTooSmall || (rc == PlayerAnimNative.Ok && count > capacity))
            {
                capacity = (uint)Math.Min((ulong)count, 4096);
                continue;
            }
            if (rc != PlayerAnimNative.Ok) return [];
            return count == capacity ? ids : ids[..(int)count];
        }
        return [];
    }

    /// <summary>Mod <paramref name="mod"/>'s state <paramref name="name"/>, from its <c>assets/player-states.json</c> or
    /// from code, with its status. Null: the mod defines no such state, or the service is missing.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="mod"/> or <paramref name="name"/> is null.</exception>
    [AnyThread]
    public static PlayerAnimStateInfo? Find(string mod, string name)
    {
        ArgumentNullException.ThrowIfNull(mod);
        ArgumentNullException.ThrowIfNull(name);
        var t = T;
        if (t == null || mod.Length == 0 || name.Length == 0) return null;
        var m = Encoding.UTF8.GetBytes(mod);
        var n = Encoding.UTF8.GetBytes(name);
        PlayerAnimNative.State s = default;
        s.Size = (uint)sizeof(PlayerAnimNative.State);
        int rc;
        fixed (byte* pm = m)
        fixed (byte* pn = n)
            rc = t->ModState(new NativeStr { Ptr = pm, Len = (nuint)m.Length }, new NativeStr { Ptr = pn, Len = (nuint)n.Length }, &s);
        return rc == PlayerAnimNative.Ok ? Info(&s) : null;
    }

    /// <summary>Every state mods define, by mod id, then name. A malformed file exposes the names read before the error as
    /// Refused with the file's reason; when none can be read, one Refused entry named <c>&lt;file&gt;</c> represents the file.
    /// An unreadable manifest uses its folder name as the mod identity. Empty while waiting, or without the service.</summary>
    [AnyThread]
    public static IReadOnlyList<PlayerAnimStateInfo> All
    {
        get
        {
            var t = T;
            if (t == null) return [];
            var n = t->StateCount();
            var list = new List<PlayerAnimStateInfo>((int)Math.Min(n, 4096u));
            for (uint i = 0; i < n; i++)
            {
                PlayerAnimNative.State s = default;
                s.Size = (uint)sizeof(PlayerAnimNative.State);
                if (t->StateAt(i, &s) == PlayerAnimNative.Ok) list.Add(Info(&s));
            }
            return list;
        }
    }

    private static PlayerAnimStateInfo Info(PlayerAnimNative.State* s) => new(
        s->Mod.ToString(), s->Name.ToString(), new Guid(new ReadOnlySpan<byte>(s->Guid, 16)), s->Id, (PlayerAnimStateKind)s->Kind,
        s->Status <= (uint)PlayerAnimStateStatus.Unavailable ? (PlayerAnimStateStatus)s->Status : PlayerAnimStateStatus.Unavailable,
        s->Like.ToString(), s->Machine.ToString(), s->Reason.ToString())
    {
        Sync = s->Sync != 0,
        From = s->ClipFrom,
        To = s->ClipSpeed > 0 && s->ClipTo >= 0 ? s->ClipTo : null,
        Speed = s->ClipSpeed > 0 ? s->ClipSpeed : 1,
        Timed = (s->PlaybackFlags & 1) != 0,
        Loop = (s->PlaybackFlags & 2) == 0 ? null : (s->PlaybackFlags & 4) != 0,
        Villagers = s->Villagers != 0,
        VillagerStatus = s->Villagers == 0 ? null
            : s->VillagerStatus <= (uint)PlayerAnimStateStatus.Unavailable ? (PlayerAnimStateStatus)s->VillagerStatus : PlayerAnimStateStatus.Unavailable,
        VillagerReason = s->VillagerReason.ToString(),
    };

    /// <summary>The GUID of mod <paramref name="mod"/>'s state <paramref name="name"/>, by the rule alone (no lookup):
    /// UUIDv5 of <c>&lt;mod&gt;:state:&lt;name&gt;</c> in Kiln's id namespace, as <c>BlockIds.Derive(mod, "state", name)</c>
    /// and animcook's <c>derive</c>. Game byte order is <see cref="Guid.ToByteArray()"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="mod"/> or <paramref name="name"/> is null.</exception>
    [AnyThread]
    public static Guid GuidOf(string mod, string name)
    {
        ArgumentNullException.ThrowIfNull(mod);
        ArgumentNullException.ThrowIfNull(name);
        return Derive(mod, "state", name);
    }

    // UUIDv5 of <mod>:<kind>:<name> in Kiln's id namespace (BlockIds.Derive and animcook's derive).
    internal static Guid Derive(string mod, string kind, string name)
    {
        Span<byte> ns = stackalloc byte[16];
        Namespace.TryWriteBytes(ns, bigEndian: true, out _);
        var text = Encoding.UTF8.GetBytes($"{mod}:{kind}:{name}");
        var all = new byte[16 + text.Length];
        ns.CopyTo(all);
        text.CopyTo(all, 16);
        var h = SHA1.HashData(all);
        h[6] = (byte)((h[6] & 0x0f) | 0x50);
        h[8] = (byte)((h[8] & 0x3f) | 0x80);
        return new Guid(h.AsSpan(0, 16), bigEndian: true);
    }

    /// <summary>A state's id in the graph: FNV-1a-32 of its GUID's 16 bytes in the game's order
    /// (<see cref="Guid.ToByteArray()"/>), as <c>BlockIds.Fnv</c>.</summary>
    [AnyThread]
    public static uint IdOf(Guid state)
    {
        Span<byte> b = stackalloc byte[16];
        state.TryWriteBytes(b);
        uint h = 0x811c9dc5u;
        foreach (var x in b) h = (h ^ x) * 0x01000193u;
        return h;
    }

    /// <summary>Defines a player state in the calling mod's own <c>OnBoot</c>, for this start's boot merge. The definition
    /// is one entry of <c>assets/player-states.json</c> as the file writes it. It is checked at once, as the file's reader
    /// checks it, and staged for the boot merge, which merges it with the files' states when the game's resources come up
    /// if the mod's boot generation commits. The answer is then <see cref="PlayerAnimStateStatus.Pending"/>, never
    /// <see cref="PlayerAnimStateStatus.Live"/>: <see cref="Find"/> after the merge says whether the state is live, or why it
    /// is refused (a neighbour the graph lacks, a clip the game does not serve, no room in the machine). A wrong definition,
    /// a name this mod already declared in this OnBoot with another definition, or a call once the merge ran answers
    /// <see cref="PlayerAnimStateStatus.Refused"/> with the reason. A state of the same name in the mod's
    /// <c>player-states.json</c> wins. Outside the mod's own open OnBoot (OnLoad, a tick) the answer is Refused and nothing
    /// reaches the service: the game reads the player's graph once per process, and replacing it while a player's graph
    /// is live can end the game.</summary>
    /// <remarks>Call it from the mod's <c>OnBoot</c> (<c>"boot": true</c> in kiln.mod.json): that frame is how the defining
    /// mod and its boot generation are found. Like the file, the mod must be on the server and every player's game
    /// (<c>"side": "both"</c>, <c>"clients": "mod"</c>) for the merge to take the state.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="state"/> or one of its texts is null.</exception>
    /// <exception cref="ArgumentException">The name is empty, longer than 64 characters or has a <c>/</c>; the clip or
    /// <c>like</c> is empty; <see cref="PlayerAnimState.BlendIn"/> is outside 0 to 5 or <see cref="PlayerAnimState.Speed"/> is
    /// not above 0.</exception>
    /// <exception cref="KilnUnavailableException"><c>anim.player_states</c> is off: the service is missing, or the merge
    /// is off on this game build.</exception>
    /// <exception cref="InvalidOperationException">Not called from a mod's code.</exception>
    [AnyThread]
    [RequiresCapability("anim.player_states")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod] // GetCallingAssembly needs the caller of Define.
    public static PlayerAnimDefineResult Define(PlayerAnimState state)
    {
        Validate(state);
        var t = T;
        if (t == null) throw new KilnUnavailableException(Capability, "the kiln.playeranim service is not loaded on this side");
        if (Graph == PlayerAnimGraphState.Off) throw new KilnUnavailableException(Capability, Capabilities.Why(Capability));
        var active = ModContext.CurrentMod
            ?? throw new InvalidOperationException("PlayerAnimStates.Define must be called from a mod's code (its OnBoot)");
        // A callback can run on the next author's thread, even without flowing its ExecutionContext.
        // Use the host's existing attribution for the calling assembly and for framework invokers.
        var boot = BootFrame.Current;
        var caller = boot == null ? active : ModAttribution.BoundCaller(Assembly.GetCallingAssembly());
        if (caller is null)
            return new("", state.Name, Guid.Empty, 0, PlayerAnimStateStatus.Refused, "the calling code has no bound OnBoot author");
        var mod = caller.Info;
        var guid = GuidOf(mod.Id, state.Name);
        var id = IdOf(guid);
        PlayerAnimDefineResult Result(PlayerAnimStateStatus status, string? reason) => new(mod.Id, state.Name, guid, id, status, reason);

        // Only the calling mod's own open OnBoot frame (Kiln.Host's boot authoring) has a boot generation to stage for.
        if (boot == null) return Result(PlayerAnimStateStatus.Refused, OnlyInOnBoot);
        if (boot.ModId != mod.Id)
            return Result(PlayerAnimStateStatus.Refused,
                $"a definition from code is taken only in the defining mod's own OnBoot: this thread is in {boot.ModId}'s OnBoot, not {mod.Id}'s");
        if (!boot.Open) return Result(PlayerAnimStateStatus.Refused, "this mod's OnBoot frame is closed: define the state before OnBoot returns");
        if (!boot.BootOn)
            return Result(PlayerAnimStateStatus.Refused,
                "mods.boot is off: no boot generation takes definitions from code; write the state in assets/player-states.json");
        if (boot.Generation == 0) return Result(PlayerAnimStateStatus.Refused, "the OnBoot frame has no boot generation");

        // RunBootAuthor installs one transient context. A stale logical flow or instance cannot use it.
        if (!ReferenceEquals(active, caller) || !ReferenceEquals(ModAttribution.FlowedMod, active))
            return Result(PlayerAnimStateStatus.Refused, "the callback does not belong to this mod's open OnBoot");

        // Utf8JsonWriter replaces lone surrogates with U+FFFD. That could claim a different name or clip.
        try
        {
            StrictUtf8.GetByteCount(state.Name);
            StrictUtf8.GetByteCount(state.Clip);
            StrictUtf8.GetByteCount(state.Like);
        }
        catch (EncoderFallbackException)
        {
            return Result(PlayerAnimStateStatus.Refused, "the state name, clip and neighbour must be valid Unicode text");
        }

        // The service's rc decides: OK staged it (pending until the merge), anything else refused it. The report only
        // carries the reason, so a missing or malformed report never turns into an accepted or live state.
        var (rc, report) = CallDefine(t, BootDefinitionJson(mod.Id, boot.Generation, state));
        if (rc == PlayerAnimNative.Ok) return Result(PlayerAnimStateStatus.Pending, StagedForMerge);
        var (_, reason) = ReportEntry(report, state.Name);
        if (string.IsNullOrEmpty(reason))
            reason = rc == PlayerAnimNative.Unavailable ? NoLongerTakes : $"the service refused the definition (error {rc})";
        return Result(PlayerAnimStateStatus.Refused, reason);
    }

    internal static void Validate(PlayerAnimState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(state.Name, nameof(state) + ".Name");
        ArgumentNullException.ThrowIfNull(state.Clip, nameof(state) + ".Clip");
        ArgumentNullException.ThrowIfNull(state.Like, nameof(state) + ".Like");
        if (state.Name.Length is 0 or > 64 || state.Name.Contains('/'))
            throw new ArgumentException($"a player state's name is 1 to 64 characters without '/': \"{state.Name}\"", nameof(state));
        if (state.Clip.Length == 0) throw new ArgumentException($"player state {state.Name}: the clip is empty", nameof(state));
        if (state.Like.Length == 0) throw new ArgumentException($"player state {state.Name}: like is empty", nameof(state));
        if (state.BlendIn is { } b && !(b >= 0 && float.IsFinite(b)))
            throw new ArgumentOutOfRangeException(nameof(state), b, $"player state {state.Name}: blendIn must be 0 or more (a finite float)");
        if (state.Speed is { } s && !(s > 0 && float.IsFinite(s)))
            throw new ArgumentOutOfRangeException(nameof(state), s, $"player state {state.Name}: speed must be above 0");
    }

    /// <summary>The table's define_json input from OnBoot: {"mod", "generation", "name", "playerState": {...}}, the state as
    /// player-states.json writes it (unset properties left out: the neighbour's).</summary>
    internal static byte[] BootDefinitionJson(string mod, ulong generation, PlayerAnimState state)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("mod", mod);
            w.WriteNumber("generation", generation);
            w.WriteString("name", state.Name);
            w.WriteStartObject("playerState");
            w.WriteString("clip", state.Clip);
            w.WriteString("like", state.Like);
            if (state.BlendIn is { } b) w.WriteNumber("blendIn", b);
            if (state.Loop is { } l) w.WriteBoolean("loop", l);
            if (state.Speed is { } s) w.WriteNumber("speed", s);
            if (state.Villagers) w.WriteBoolean("villagers", true);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static (int Rc, string Report) CallDefine(PlayerAnimNative.Table* t, byte[] json)
    {
        nuint capacity = 4096;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var report = new byte[(int)capacity];
            nuint len = 0;
            int rc;
            fixed (byte* pj = json)
            fixed (byte* pr = report)
                rc = t->DefineJson(new NativeStr { Ptr = pj, Len = (nuint)json.Length }, pr, capacity, &len);
            if (rc == PlayerAnimNative.BufferTooSmall && len > capacity && len < 16u << 20)
            {
                capacity = len;
                continue;
            }
            var n = (int)Math.Min(len, capacity);
            return (rc, Encoding.UTF8.GetString(report, 0, n));
        }
        return (PlayerAnimNative.BufferTooSmall, "");
    }

    /// <summary>The status and reason the service's report gives the state <paramref name="name"/>: under "states", an
    /// object keyed by name or an array of objects with "name"; a bare array of such objects; or a top-level
    /// "reason"/"error" for the whole call. Nulls when the report says nothing about it.</summary>
    internal static (string? Status, string? Reason) ReportEntry(string report, string name)
    {
        if (string.IsNullOrWhiteSpace(report)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(report);
            var root = doc.RootElement;
            JsonElement? entry = null;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("states", out var states)) entry = Pick(states, name);
            else if (root.ValueKind == JsonValueKind.Array) entry = Pick(root, name);
            if (entry is { ValueKind: JsonValueKind.Object } e)
                return (Text(e, "status")?.ToLowerInvariant(), Text(e, "reason"));
            if (root.ValueKind == JsonValueKind.Object) return (Text(root, "status")?.ToLowerInvariant(), Text(root, "reason") ?? Text(root, "error"));
        }
        catch (JsonException) { }
        catch (InvalidOperationException) { } // GetString rejects a lone escaped surrogate even if Parse accepted the JSON.
        return (null, null);

        static JsonElement? Pick(JsonElement list, string name)
        {
            if (list.ValueKind == JsonValueKind.Object) return list.TryGetProperty(name, out var v) ? v : null;
            if (list.ValueKind != JsonValueKind.Array) return null;
            foreach (var item in list.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object && Text(item, "name") == name) return item;
            return null;
        }

        static string? Text(JsonElement o, string key) =>
            o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}
