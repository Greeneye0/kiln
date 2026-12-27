// SPDX-License-Identifier: MIT
// Kiln.Skills (1.0, kiln#393): named point pools for game-tree nodes, built on kiln.skills' cost-ledger machinery.
// Mods define named pools with code-computed per-player totals (e.g. by character level) and assign game-tree or shadow
// nodes to pools via skills/*.json ("pool": "utility"), GameNodeDefinition.Pool, GameNodeEdit.Pool, or
// GameTree.SetNodePool. Each pool is tracked and refunded independently across unlock, unlearn, respec, and join checks.
//
// Save safety: every pool-paid level's game-point discount and pool charge is persisted in Kiln.Saves
// ("skillPoolPaid:<characterId>", owner "kiln-skills"). At startup Kiln.Skills enables pool_wait even when 0 pools are
// defined, so removing a pool mod never triggers the game's LoginCheck tree reset; learned skills remain learned and
// discounted until unlearned or respecced.
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>Definition of a named point pool for game-tree nodes (<see cref="GameTree.DefinePool"/>). Since 1.0
/// (kiln#393).</summary>
public sealed class GameSkillPool
{
    private readonly string _displayName = "";

    /// <summary>Unique pool identifier (1..63 ASCII bytes: letters, digits, <c>.</c>, <c>_</c>, <c>-</c>, <c>:</c>),
    /// referenced by <c>"pool"</c> in <c>skills/*.json</c>, <see cref="GameNodeDefinition.Pool"/>,
    /// <see cref="GameNodeEdit.Pool"/>, or <see cref="GameTree.SetNodePool"/>.</summary>
    public required string Id { get; init; }

    /// <summary>Player-facing name shown on the SKILLS page and in refusal notices. Never null or empty (defaults to
    /// <see cref="Id"/>).</summary>
    public string DisplayName
    {
        get => string.IsNullOrWhiteSpace(_displayName) ? (Id ?? "") : _displayName;
        init => _displayName = string.IsNullOrWhiteSpace(value) ? "" : value.Trim();
    }

    /// <summary>Optional accent colour used for this pool on the SKILLS page and hovered node badge.</summary>
    public Color? Color { get; init; }

    /// <summary>Computes a player's total point budget in this pool (for example, based on character level or mod
    /// progression). Values below 0 are clamped to 0. Called on the server tick thread.</summary>
    public required Func<EntityId, int> TotalFor { get; init; }
}

/// <summary>A player's budget and spent points in one named game-tree point pool. Since 1.0 (kiln#393).</summary>
/// <param name="PoolId">The pool's identifier.</param>
/// <param name="DisplayName">The player-facing pool name (never null or empty).</param>
/// <param name="Total">Total points granted to this player in this pool.</param>
/// <param name="Spent">Points currently spent on unlocked levels paid from this pool.</param>
/// <param name="Color">Optional accent colour for UI display.</param>
public readonly record struct GamePoolPoints(string PoolId, string DisplayName, int Total, int Spent, Color? Color)
{
    private readonly string _poolId = PoolId ?? "";
    private readonly string _displayName = DisplayName ?? "";

    /// <summary>The pool's identifier (never null).</summary>
    public string PoolId
    {
        get => _poolId ?? "";
        init => _poolId = value ?? "";
    }

    /// <summary>The player-facing pool name (never null; falls back to <see cref="PoolId"/>).</summary>
    public string DisplayName
    {
        get => string.IsNullOrWhiteSpace(_displayName) ? PoolId : _displayName;
        init => _displayName = value ?? "";
    }

    /// <summary>Points still free to spend in this pool (<c>Math.Max(0, Total - Spent)</c>).</summary>
    public int Available => Math.Max(0, Total - Spent);

    /// <summary>True when <see cref="Spent"/> exceeds <see cref="Total"/> (for example after a mod reduced the budget).
    /// Learned skills stay learned; further unlocks in this pool are refused until under budget or respecced.</summary>
    public bool OverBudget => Spent > Total;

    /// <summary>Short summary for logs and tooltips.</summary>
    public override string ToString() => $"{DisplayName}: {Spent}/{Total} ({Available} left)";
}

/// <summary>One pool entry sent from server to Kiln 1.0 clients on <c>kiln:skills</c> v1. Since 1.0 (kiln#393).</summary>
/// <param name="PoolId">The pool's identifier (never null).</param>
/// <param name="DisplayName">The player-facing pool name (never null; falls back to the pool's identifier).</param>
/// <param name="Total">The points the player has in this pool, spent ones included.</param>
/// <param name="Spent">The points of this pool the player has spent.</param>
/// <param name="ColorHex">The pool's colour as text (<c>#RRGGBB</c> or <c>#RRGGBBAA</c>), or null: the pool has none.</param>
public sealed record GamePoolClientEntry(string PoolId, string DisplayName, int Total, int Spent, string? ColorHex)
{
    private readonly string _poolId = PoolId ?? "";
    private readonly string _displayName = DisplayName ?? "";

    /// <summary>The pool's identifier (never null).</summary>
    public string PoolId
    {
        get => _poolId ?? "";
        init => _poolId = value ?? "";
    }

    /// <summary>The player-facing pool name (never null; falls back to <see cref="PoolId"/>).</summary>
    public string DisplayName
    {
        get => string.IsNullOrWhiteSpace(_displayName) ? PoolId : _displayName;
        init => _displayName = value ?? "";
    }
}

/// <summary>Server to client on <c>kiln:skills</c> v1: active named point pools, their per-player budgets/spent counts,
/// node-to-pool assignments, and the total game-point discount of pool-paid levels for client prediction. Kiln 33.x
/// clients silently ignore this unknown message id; vanilla clients rely on the server's authoritative check. Since 1.0
/// (kiln#393).</summary>
/// <param name="Pools">Every active pool with this player's points.</param>
/// <param name="NodePools">Which pool pays for a skill node: the node's key to the pool's identifier. A node that isn't in it costs
/// the game's own points.</param>
/// <param name="TotalDiscount">How many of the game's points this player saves because pools paid for levels.</param>
public sealed record GamePoolsStateMessage(List<GamePoolClientEntry> Pools, Dictionary<string, string> NodePools, int TotalDiscount);

internal static unsafe class GameSkillPoolsRuntime
{
    internal const string DataKey = "skillPoolPaid";
    internal const string EverUsedKey = "skillPoolEverUsed";
    private const uint ServerWorld = 0;
    internal const int PendingSteps = 500;

    internal sealed class PoolMarker
    {
        public bool Any { get; set; }
    }

    private sealed class PoolRegistration
    {
        public required GameSkillPool Pool;
        public ModContext? Owner;
    }

    internal sealed class SavedPoolRow
    {
        public int Discount { get; set; }
        public int PoolPaid { get; set; }
        public string PoolId { get; set; } = "";
    }

    internal sealed class SavedPoolRecord
    {
        public Dictionary<string, List<SavedPoolRow>> Nodes { get; set; } = new(StringComparer.Ordinal);
    }

    private static readonly object Gate = new();
    private static readonly List<PoolRegistration> PoolOrder = [];
    private static readonly Dictionary<string, PoolRegistration> PoolById = new(StringComparer.Ordinal);
    private static readonly Dictionary<uint, string> CodeNodePools = new();
    private static readonly Dictionary<uint, ModContext?> CodeNodePoolOwners = new();
    private static readonly HashSet<ModContext> WatchedMods = [];

    // Persistence & server player tracking (mirrors RulesSkillCost.cs).
    private static readonly Dictionary<uint, (ulong Account, string Key)> Owners = new();
    private static readonly HashSet<uint> OwnersWithPaid = [];
    private static readonly Dictionary<uint, (Player Player, string Key, int Steps)> Pending = new();
    private static readonly Dictionary<uint, Dictionary<string, int>> LastTotals = new();
    private static readonly Dictionary<uint, string> LastClientSyncHash = new();
    private static readonly HashSet<(uint Entity, string PoolId)> OverBudgetLogged = [];
    private static ulong _savedSeq;
    private static int _ticks;
    private static bool _started;
    private static bool _poolWaitOn;
    private static bool _everUsedMarked;
    private static bool _checkedWorldMarker;
    private static int _codePoolsVersion;
    private static (int Builds, int Defined, int CodeVersion) _nodePoolsCacheKey = (-1, -1, -1);
    private static Dictionary<string, string> _nodePoolsCache = new(StringComparer.Ordinal);
    private static volatile bool _syncDirty;

    // Client-side view synced from server (joined clients) or read directly (host).
    private static volatile GamePoolPoints[] _clientPools = [];
    private static volatile Dictionary<uint, string> _clientNodePools = new();

    // Test seams for unit tests without a native host.
    internal static Func<EntityId, string, int>? SpentOverrideForTests;
    internal static Action<EntityId, GamePoolsStateMessage>? SendPoolsOverrideForTests;

    private static SkillsNative.Table10Pools* PoolsTable()
    {
        var t = SkillsNative.T;
        return t != null && t->Size >= (uint)sizeof(SkillsNative.Table10Guard) + 13u * (uint)sizeof(nint)
            ? (SkillsNative.Table10Pools*)t
            : null;
    }

    private static bool HasExtendedPoolsTable(SkillsNative.Table10Pools* pt) =>
        pt != null && ((SkillsNative.Table*)pt)->Size >= (uint)sizeof(SkillsNative.Table10Pools);

    internal static bool HasAnyActiveState
    {
        get
        {
            lock (Gate)
                return PoolOrder.Count > 0 || CodeNodePools.Count > 0 || OwnersWithPaid.Count > 0 ||
                       Pending.Count > 0 || LastClientSyncHash.Count > 0;
        }
    }

    private static string PoolFlagPath() =>
        Path.Combine(SkillsInternals.DataOwner.DataDirectoryPath, "pool-records.flag");  // a look for it makes no folder

    private static void EnsurePoolWaitOn()
    {
        if (_poolWaitOn) return;
        var pt = PoolsTable();
        if (pt == null || pt->PoolWait == null) return;
        if (pt->PoolWait(1) == SkillsNative.Ok) _poolWaitOn = true;
    }

    private static bool HasSavedPoolMarker()
    {
        try
        {
            if (Saves.WorldDataReady)
            {
                _checkedWorldMarker = true;
                var used = SkillsInternals.RunAs(SkillsInternals.DataOwner, () =>
                    WorldData.TryGet<PoolMarker>(EverUsedKey, out var m) && m.Any);
                if (used) return true;
            }
            else if (File.Exists(PoolFlagPath()))
            {
                return true;
            }
        }
        catch (Exception)
        {
            // kiln.saves unavailable or early hosted startup: stay lazy until ready
        }
        return false;
    }

    private static void MarkPoolEverUsed()
    {
        if (_everUsedMarked) return;
        _everUsedMarked = true;
        try
        {
            if (Saves.WorldDataReady)
                SkillsInternals.RunAs(SkillsInternals.DataOwner, () => WorldData.Set(EverUsedKey, new PoolMarker { Any = true }));
        }
        catch (Exception) { }
        try
        {
            var flag = PoolFlagPath();
            var dir = Path.GetDirectoryName(flag);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (!File.Exists(flag)) File.WriteAllText(flag, "1");
        }
        catch (Exception) { }
    }

    internal static void Start()
    {
        if (_started) return;
        _started = true;
        GameNodeUnlockingHost.PoolLookup = PoolOf;
        var pt = PoolsTable();
        if (pt == null) return;
        _savedSeq = pt->PoolSeq != null ? pt->PoolSeq() : 0;
        try
        {
            if (!Players.Available) return;
            // Kiln's own subscriptions, whoever's call starts the service: a mod's unload must not take the handlers away from
            // the other mods' pools.
            SkillsInternals.RunAs(null, static () =>
            {
                Events.On<PlayerJoinedEvent>(static e => Joined(e.Player));
                Events.On<PlayerLeftEvent>(static e => Left(e.Player));
                Events.On<WorldSavingEvent>(static e => Saving(e));
            });
            // Only arm pool_wait when pools are defined, skills/*.json uses "pool", or this world/install has saved
            // skillPoolPaid records (so worlds that never use pools incur zero hook/scan/login-wait overhead, while
            // removing a previously used pool mod still holds LoginCheck until saved discounts load).
            if (HasAnyActiveState || CollectNodePoolsSnapshot().Count > 0 || HasSavedPoolMarker())
                EnsurePoolWaitOn();
        }
        catch (Exception ex)
        {
            SkillsInternals.Info($"skill pool persistence off here: {ex.Message}");
        }
    }

    internal static void ValidatePoolId(string id, string paramName)
    {
        if (string.IsNullOrWhiteSpace(id) || Encoding.UTF8.GetByteCount(id) >= 64)
            throw new ArgumentException("pool id must be 1..63 UTF-8 bytes", paramName);
        foreach (var c in id)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':'))
                throw new ArgumentException($"pool id \"{id}\" may only use ASCII letters, digits, '.', '_', '-', ':'", paramName);
    }

    internal static void DefinePool(GameSkillPool pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ValidatePoolId(pool.Id, nameof(pool));
        ArgumentNullException.ThrowIfNull(pool.TotalFor);
        if (!SkillsInternals.TryCaller("GameTree.DefinePool", out var mod)) return;

        lock (Gate)
        {
            if (mod is not null && WatchedMods.Add(mod))
            {
                if (!SkillsInternals.TryOnRetiring(mod, () => RetireMod(mod)))
                {
                    WatchedMods.Remove(mod);
                    return;
                }
            }
            if (PoolById.TryGetValue(pool.Id, out var existing))
            {
                existing.Pool = pool;
                existing.Owner = mod;
            }
            else
            {
                var reg = new PoolRegistration { Pool = pool, Owner = mod };
                PoolById[pool.Id] = reg;
                PoolOrder.Add(reg);
            }
            _syncDirty = true;
        }
        PushPoolDefineNative(pool);
        EnsurePoolWaitOn();
        if (Kiln.Client.Available && Kiln.Client.IsClient) SkillTreeCanvas.EnsureDrawing();
    }

    internal static bool RemovePool(string poolId)
    {
        if (string.IsNullOrWhiteSpace(poolId)) return false;
        if (!SkillsInternals.TryCaller("GameTree.RemovePool", out _)) return false;
        bool removed;
        lock (Gate)
        {
            if (PoolById.Remove(poolId, out var reg))
            {
                PoolOrder.Remove(reg);
                removed = true;
                _syncDirty = true;
            }
            else removed = false;
        }
        if (removed) PushPoolRemoveNative(poolId);
        return removed;
    }

    internal static IReadOnlyList<GameSkillPool> Pools
    {
        get
        {
            lock (Gate) return PoolOrder.Select(r => r.Pool).ToArray();
        }
    }

    internal static GameSkillPool? GetPool(string poolId)
    {
        if (string.IsNullOrWhiteSpace(poolId)) return null;
        lock (Gate) return PoolById.TryGetValue(poolId, out var reg) ? reg.Pool : null;
    }

    internal static void SetNodePool(uint nodeId, string? poolId)
    {
        if (nodeId == 0) throw new ArgumentException("nodeId must be non-zero", nameof(nodeId));
        var normalized = string.IsNullOrWhiteSpace(poolId) ? "" : poolId.Trim();
        if (normalized.Length > 0) ValidatePoolId(normalized, nameof(poolId));
        if (!SkillsInternals.TryCaller("GameTree.SetNodePool", out var mod)) return;

        lock (Gate)
        {
            if (mod is not null && WatchedMods.Add(mod))
            {
                if (!SkillsInternals.TryOnRetiring(mod, () => RetireMod(mod)))
                {
                    WatchedMods.Remove(mod);
                    return;
                }
            }
            CodeNodePools[nodeId] = normalized;
            CodeNodePoolOwners[nodeId] = mod;
            _codePoolsVersion++;
            _syncDirty = true;
        }
        PushNodePoolNative(nodeId, normalized);
        if (normalized.Length > 0) EnsurePoolWaitOn();
    }

    internal static string? PoolOf(uint nodeId)
    {
        if (nodeId == 0) return null;
        lock (Gate)
        {
            if (CodeNodePools.TryGetValue(nodeId, out var code))
                return code.Length > 0 ? code : null;
        }
        var pt = PoolsTable();
        if (pt != null && pt->PoolNodeOf != null)
        {
            var buf = stackalloc byte[64];
            nuint len = 0;
            if (pt->PoolNodeOf(nodeId, buf, 64, &len) == SkillsNative.Ok && len > 0)
                return Encoding.UTF8.GetString(buf, (int)Math.Min(len, 63));
        }
        if (_clientNodePools.TryGetValue(nodeId, out var synced) && synced.Length > 0)
            return synced;
        return null;
    }

    private static int ReadTotal(GameSkillPool pool, EntityId player)
    {
        // On a live native non-tick thread (e.g. inside [AnyThread] GameNodeUnlockingEvent), read the tick thread's
        // cached total rather than invoking pool.TotalFor (which may call [TickThreadOnly] APIs like Progression.Get).
        if (SkillsNative.T != null && !Backend.Current.IsTickThread)
        {
            lock (Gate)
                if (LastTotals.TryGetValue(player.Value, out var map) && map.TryGetValue(pool.Id, out var cached))
                    return cached;
            return 0;
        }
        return SafeTotal(pool, player);
    }

    internal static GamePoolPoints? PoolPoints(EntityId player, string poolId)
    {
        if (string.IsNullOrWhiteSpace(poolId)) return null;
        if (!TalentNet.ServerSide)
        {
            foreach (var p in _clientPools)
                if (string.Equals(p.PoolId, poolId, StringComparison.Ordinal)) return p;
            return null;
        }
        var pool = GetPool(poolId);
        if (pool is null) return null;
        var total = ReadTotal(pool, player);
        var spent = ReadSpent(player, pool.Id);
        return new GamePoolPoints(pool.Id, pool.DisplayName, total, spent, pool.Color);
    }

    internal static IReadOnlyList<GamePoolPoints> AllPoolPoints(EntityId player)
    {
        if (!TalentNet.ServerSide) return _clientPools;
        GameSkillPool[] pools;
        lock (Gate) pools = PoolOrder.Select(r => r.Pool).ToArray();
        if (pools.Length == 0) return [];
        var list = new GamePoolPoints[pools.Length];
        for (var i = 0; i < pools.Length; ++i)
        {
            var pool = pools[i];
            list[i] = new GamePoolPoints(pool.Id, pool.DisplayName, ReadTotal(pool, player), ReadSpent(player, pool.Id), pool.Color);
        }
        return list;
    }

    internal static void RefreshPools(EntityId player = default)
    {
        if (!SkillsInternals.TryCaller("GameTree.RefreshPools", out _)) return;
        _syncDirty = true;
        if (!TalentNet.ServerSide) return;
        if (!player.IsNone)
        {
            UpdateTotalsForPlayer(player);
            SyncClientForPlayer(player, force: true);
            return;
        }
        if (!Players.Available) return;
        foreach (var p in Players.All)
        {
            if (!p.InGame || p.Entity.IsNone) continue;
            UpdateTotalsForPlayer(p.Entity);
            SyncClientForPlayer(p.Entity, force: true);
        }
    }

    // ---- client UI queries (used by SkillTreeCanvas in Step 7) ----

    internal static IReadOnlyList<GamePoolPoints> ClientPoolsSnapshot()
    {
        if (Kiln.Client.Available && Kiln.Client.IsHosting)
        {
            var host = TalentNet.HostEntity();
            return host.IsNone ? [] : AllPoolPoints(host);
        }
        return _clientPools;
    }

    internal static GamePoolPoints? ClientPoolForNode(uint nodeId)
    {
        var pid = PoolOf(nodeId);
        if (pid is null) return null;
        foreach (var p in ClientPoolsSnapshot())
            if (string.Equals(p.PoolId, pid, StringComparison.Ordinal)) return p;
        return null;
    }

    internal static (uint NodeId, long AgeMs) ReadHoveredNode()
    {
        var pt = PoolsTable();
        if (pt == null || pt->HoveredNode == null) return (0, -1);
        uint id = 0;
        long age = -1;
        return pt->HoveredNode(&id, &age) == SkillsNative.Ok ? (id, age) : (0, -1);
    }

    // ---- native bridge helpers ----

    private static void PushPoolDefineNative(GameSkillPool pool)
    {
        var pt = PoolsTable();
        if (pt == null || pt->PoolDefine == null) return;
        var idBytes = Encoding.UTF8.GetBytes(pool.Id);
        var nameBytes = Encoding.UTF8.GetBytes(pool.DisplayName);
        fixed (byte* ip = idBytes)
        fixed (byte* np = nameBytes)
        {
            var idStr = new SkillsNative.NativeText { Ptr = ip, Len = (nuint)idBytes.Length };
            var nameStr = new SkillsNative.NativeText { Ptr = np, Len = (nuint)nameBytes.Length };
            pt->PoolDefine(idStr, nameStr);
        }
    }

    private static void PushPoolRemoveNative(string poolId)
    {
        var pt = PoolsTable();
        if (pt == null || pt->PoolRemove == null) return;
        var idBytes = Encoding.UTF8.GetBytes(poolId);
        fixed (byte* ip = idBytes)
            pt->PoolRemove(new SkillsNative.NativeText { Ptr = ip, Len = (nuint)idBytes.Length });
    }

    private static void PushNodePoolNative(uint nodeId, string poolId)
    {
        var pt = PoolsTable();
        if (pt == null || pt->PoolSetNode == null) return;
        var idBytes = Encoding.UTF8.GetBytes(poolId);
        fixed (byte* ip = idBytes)
            pt->PoolSetNode(nodeId, new SkillsNative.NativeText { Ptr = idBytes.Length > 0 ? ip : null, Len = (nuint)idBytes.Length });
    }

    private static void PushTotalNative(EntityId player, string poolId, int total)
    {
        var pt = PoolsTable();
        if (pt == null || pt->PoolSetTotal == null || player.IsNone) return;
        var idBytes = Encoding.UTF8.GetBytes(poolId);
        fixed (byte* ip = idBytes)
            pt->PoolSetTotal(ServerWorld, player.Value, new SkillsNative.NativeText { Ptr = ip, Len = (nuint)idBytes.Length }, Math.Max(0, total));
    }

    private static int ReadSpent(EntityId player, string poolId)
    {
        if (SpentOverrideForTests is { } ov) return ov(player, poolId);
        var pt = PoolsTable();
        if (pt == null || pt->PoolSpent == null || player.IsNone) return 0;
        var idBytes = Encoding.UTF8.GetBytes(poolId);
        int spent = 0;
        fixed (byte* ip = idBytes)
            return pt->PoolSpent(ServerWorld, player.Value, new SkillsNative.NativeText { Ptr = ip, Len = (nuint)idBytes.Length }, &spent) == SkillsNative.Ok
                ? spent
                : 0;
    }

    private static int SafeTotal(GameSkillPool pool, EntityId player)
    {
        try
        {
            return Math.Max(0, pool.TotalFor(player));
        }
        catch (Exception ex)
        {
            SkillsInternals.Warn($"pool \"{pool.Id}\" TotalFor({player}) failed: {ex.Message}");
            return 0;
        }
    }

    private static void RetireMod(ModContext mod)
    {
        List<string> toRemove = [];
        List<uint> nodesToClear = [];
        lock (Gate)
        {
            WatchedMods.Remove(mod);
            foreach (var r in PoolOrder.ToArray())
            {
                if (r.Owner != mod) continue;
                PoolOrder.Remove(r);
                PoolById.Remove(r.Pool.Id);
                toRemove.Add(r.Pool.Id);
            }
            foreach (var (nodeId, owner) in CodeNodePoolOwners.ToArray())
            {
                if (owner != mod) continue;
                CodeNodePoolOwners.Remove(nodeId);
                CodeNodePools.Remove(nodeId);
                nodesToClear.Add(nodeId);
            }
            if (nodesToClear.Count > 0) _codePoolsVersion++;
            if (toRemove.Count > 0 || nodesToClear.Count > 0) _syncDirty = true;
        }
        foreach (var id in toRemove) PushPoolRemoveNative(id);
        foreach (var nodeId in nodesToClear) PushNodePoolNative(nodeId, "");
    }

    // ---- persistence (Kiln.Saves skillPoolPaid:<characterId>) ----

    internal static string DataKeyOf(Guid character) => character == Guid.Empty ? DataKey : $"{DataKey}:{character:N}";

    private static Guid CharacterOf(Player p)
    {
        try { return p.CharacterId; }
        catch { return Guid.Empty; }
    }

    internal static SavedPoolRecord ToRecord(IEnumerable<SkillsNative.PoolPaid> rows)
    {
        var rec = new SavedPoolRecord();
        foreach (var row in rows)
        {
            var copy = row;
            var key = $"0x{copy.Node:x8}";
            if (!rec.Nodes.TryGetValue(key, out var list)) rec.Nodes[key] = list = [];
            var pid = ReadUtf8(copy.PoolId, 64);
            list.Add(new SavedPoolRow { Discount = copy.Discount, PoolPaid = copy.PoolPaidPoints, PoolId = pid });
        }
        return rec;
    }

    internal static SkillsNative.PoolPaid[] FromRecord(SavedPoolRecord rec)
    {
        var list = new List<SkillsNative.PoolPaid>();
        foreach (var (k, rows) in rec.Nodes)
        {
            var node = GameTree.ParseHex(k);
            if (node == 0) continue;
            foreach (var r in rows.Take(16))
            {
                var item = new SkillsNative.PoolPaid
                {
                    Node = node,
                    Discount = r.Discount is > 0 and <= ushort.MaxValue ? (ushort)r.Discount : (ushort)0,
                    PoolPaidPoints = r.PoolPaid is > 0 and <= ushort.MaxValue ? (ushort)r.PoolPaid : (ushort)0,
                };
                WriteUtf8(r.PoolId ?? "", item.PoolId, 64);
                list.Add(item);
            }
        }
        return list.ToArray();
    }

    private static SkillsNative.PoolPaid[] ReadPaidNative(uint entity)
    {
        var pt = PoolsTable();
        if (pt == null || pt->PoolPaidGet == null) return [];
        uint n = 0;
        pt->PoolPaidGet(ServerWorld, entity, null, 0, &n);
        if (n == 0) return [];
        var buf = new SkillsNative.PoolPaid[n];
        fixed (SkillsNative.PoolPaid* p = buf) pt->PoolPaidGet(ServerWorld, entity, p, n, &n);
        return n < buf.Length ? buf[..(int)n] : buf;
    }

    private static void WritePaidNative(uint entity, SkillsNative.PoolPaid[] rows)
    {
        var pt = PoolsTable();
        if (pt == null || pt->PoolPaidSet == null) return;
        var empty = default(SkillsNative.PoolPaid);
        fixed (SkillsNative.PoolPaid* p = rows)
            pt->PoolPaidSet(ServerWorld, entity, rows.Length > 0 ? p : &empty, (uint)rows.Length);
    }

    private static void Save(ulong accountId, string key, SkillsNative.PoolPaid[] rows)
    {
        if (accountId == 0) return;
        if (rows.Length > 0) MarkPoolEverUsed();
        try
        {
            SkillsInternals.RunAs(SkillsInternals.DataOwner, () =>
            {
                if (rows.Length > 0) PlayerData.Set(accountId, key, ToRecord(rows));
                else if (PlayerData.Contains(accountId, key)) PlayerData.Remove(accountId, key);
            });
        }
        catch (Exception ex)
        {
            SkillsInternals.Warn($"skill pool record of account {accountId} not saved: {ex.Message}");
        }
    }

    private static bool TryLoad(Player p, string key, bool last, out SkillsNative.PoolPaid[] rows)
    {
        rows = [];
        var accountId = Skills.AccountOf(p);
        try
        {
            rows = SkillsInternals.RunAs(SkillsInternals.DataOwner, () =>
                accountId != 0 && PlayerData.TryGet<SavedPoolRecord>(accountId, key, out var rec) ? FromRecord(rec) : []);
            return true;
        }
        catch (Exception ex) when (!last && ex is InvalidOperationException or KilnUnavailableException)
        {
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or KilnUnavailableException or ArgumentException or InvalidDataException)
        {
            SkillsInternals.Warn($"skill pool record of {p.Name}: {ex.Message}; counting nodes as game points");
            return true;
        }
    }

    private static void Joined(Player p)
    {
        if (!_poolWaitOn && !HasAnyActiveState && CollectNodePoolsSnapshot().Count == 0 && !HasSavedPoolMarker())
            return;
        var key = DataKeyOf(CharacterOf(p));
        var accountId = Skills.AccountOf(p);
        (ulong Account, string Key) before;
        bool stale;
        lock (Gate) stale = Owners.TryGetValue(p.Entity.Value, out before) && before != (accountId, key);
        if (stale) Save(before.Account, before.Key, ReadPaidNative(p.Entity.Value));
        lock (Gate) Pending.Remove(p.Entity.Value);
        if (!TryLoad(p, key, last: false, out var rows))
        {
            lock (Gate) Pending[p.Entity.Value] = (p, key, 0);
            return;
        }
        Give(p, key, rows);
    }

    private static void Give(Player p, string key, SkillsNative.PoolPaid[] rows)
    {
        WritePaidNative(p.Entity.Value, rows);
        var accountId = Skills.AccountOf(p);
        lock (Gate)
        {
            Owners[p.Entity.Value] = (accountId, key);
            if (rows.Length > 0) OwnersWithPaid.Add(p.Entity.Value);
            else OwnersWithPaid.Remove(p.Entity.Value);
            LastClientSyncHash.Remove(p.Entity.Value);
        }
        if (rows.Length > 0) MarkPoolEverUsed();
        UpdateTotalsForPlayer(p.Entity);
        if (rows.Length > 0)
            SkillsInternals.Info($"player {p.Name} ({p.Entity}): loaded {rows.Length} named-pool skill level(s) ({rows.Sum(r => r.Discount)} vanilla point(s) discounted)");
    }

    private static void Left(Player p)
    {
        var accountId = Skills.AccountOf(p);
        (ulong Account, string Key) owner;
        lock (Gate)
        {
            Pending.Remove(p.Entity.Value);
            LastTotals.Remove(p.Entity.Value);
            LastClientSyncHash.Remove(p.Entity.Value);
            OwnersWithPaid.Remove(p.Entity.Value);
            OverBudgetLogged.RemoveWhere(x => x.Entity == p.Entity.Value);
            if (!Owners.TryGetValue(p.Entity.Value, out owner) || owner.Account != accountId) return;
            Owners.Remove(p.Entity.Value);
        }
        Save(owner.Account, owner.Key, ReadPaidNative(p.Entity.Value));
        ForgetNative(p.Entity.Value);
    }

    private static void ForgetNative(uint entity)
    {
        var pt = PoolsTable();
        if (pt != null && pt->PoolForget != null) pt->PoolForget(ServerWorld, entity);
    }

    private static void SaveAll()
    {
        KeyValuePair<uint, (ulong Account, string Key)>[] owners;
        lock (Gate) owners = Owners.ToArray();
        foreach (var (entity, o) in owners)
        {
            var rows = ReadPaidNative(entity);
            lock (Gate)
            {
                if (rows.Length > 0) OwnersWithPaid.Add(entity);
                else OwnersWithPaid.Remove(entity);
            }
            Save(o.Account, o.Key, rows);
        }
    }

    private static void Saving(WorldSavingEvent e)
    {
        if (HasAnyActiveState || _poolWaitOn) SaveAll();
        if (e.Reason != SaveReason.Shutdown) return;
        uint[] entities;
        lock (Gate)
        {
            entities = [.. Owners.Keys];
            Owners.Clear();
            OwnersWithPaid.Clear();
            Pending.Clear();
            LastTotals.Clear();
            LastClientSyncHash.Clear();
            OverBudgetLogged.Clear();
        }
        _checkedWorldMarker = false;
        foreach (var entity in entities) ForgetNative(entity);
    }

    // ---- server tick ----

    internal static void TickServer()
    {
        if (!_checkedWorldMarker && !_poolWaitOn && Saves.WorldDataReady)
        {
            if (HasSavedPoolMarker()) EnsurePoolWaitOn();
        }
        if (Pending.Count > 0) RetryPending();
        var dirty = _syncDirty;
        _syncDirty = false;
        var active = HasAnyActiveState;
        if (!dirty && !active && !_poolWaitOn) return;
        var pt = PoolsTable();
        var seqChanged = false;
        if (pt != null && pt->PoolSeq != null)
        {
            var seq = pt->PoolSeq();
            if (seq != _savedSeq)
            {
                _savedSeq = seq;
                seqChanged = true;
                SaveAll();
            }
        }
        if (!dirty && !seqChanged && !HasAnyActiveState) return;
        if (++_ticks % 25 != 0 && !dirty && !seqChanged) return;
        if (!Players.Available) return;
        foreach (var p in Players.All)
        {
            if (!p.InGame || p.Entity.IsNone) continue;
            var changed = UpdateTotalsForPlayer(p.Entity);
            SyncClientForPlayer(p.Entity, force: dirty || seqChanged || changed);
        }
    }

    private static void RetryPending()
    {
        KeyValuePair<uint, (Player Player, string Key, int Steps)>[] pending;
        lock (Gate) pending = Pending.ToArray();
        foreach (var (entity, (p, key, steps)) in pending)
        {
            var last = steps + 1 >= PendingSteps;
            if (!TryLoad(p, key, last, out var rows))
            {
                lock (Gate) Pending[entity] = (p, key, steps + 1);
                continue;
            }
            lock (Gate) Pending.Remove(entity);
            Give(p, key, rows);
        }
    }

    private static bool UpdateTotalsForPlayer(EntityId player)
    {
        GameSkillPool[] pools;
        lock (Gate) pools = PoolOrder.Select(r => r.Pool).ToArray();
        if (pools.Length == 0) return false;
        var anyChanged = false;
        Dictionary<string, int> prev;
        lock (Gate)
        {
            if (!LastTotals.TryGetValue(player.Value, out prev!))
                LastTotals[player.Value] = prev = new(StringComparer.Ordinal);
        }
        foreach (var pool in pools)
        {
            var total = SafeTotal(pool, player);
            bool changed;
            lock (Gate)
            {
                changed = !prev.TryGetValue(pool.Id, out var old) || old != total;
                if (changed) prev[pool.Id] = total;
            }
            if (changed)
            {
                PushTotalNative(player, pool.Id, total);
                anyChanged = true;
            }
            var spent = ReadSpent(player, pool.Id);
            if (spent > total)
            {
                bool shouldLog;
                lock (Gate) shouldLog = OverBudgetLogged.Add((player.Value, pool.Id));
                if (shouldLog)
                    SkillsInternals.Warn($"player entity {player} spends {spent} of {total} points in pool \"{pool.Id}\" ({pool.DisplayName}); " +
                                         "existing skills stay learned and further unlocks in this pool are blocked until points increase or the tree is respecced");
            }
            else
            {
                lock (Gate) OverBudgetLogged.Remove((player.Value, pool.Id));
            }
        }
        return anyChanged;
    }

    private static Dictionary<string, string> CollectNodePoolsSnapshot()
    {
        var st = GameTree.Status;
        int codeVer;
        lock (Gate) codeVer = _codePoolsVersion;
        var key = (st?.Builds ?? -1, st?.Defined ?? -1, codeVer);
        lock (Gate)
        {
            if (key == _nodePoolsCacheKey && _nodePoolsCacheKey.CodeVersion >= 0)
                return _nodePoolsCache;
        }
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var t = SkillsNative.T;
        if (t != null)
        {
            var text = SkillsNative.Text((b, c, l) => t->Definitions((byte*)b, c, (nuint*)l), out _);
            if (JsonNode.Parse(text) is JsonArray arr)
            {
                foreach (var item in arr.OfType<JsonObject>())
                {
                    if (item["pool"]?.GetValue<string>() is not { } p) continue;
                    var idHex = (item["edit"] ?? item["id"])?.GetValue<string>();
                    if (string.IsNullOrEmpty(idHex)) continue;
                    if (p.Length == 0) map.Remove(idHex);
                    else map[idHex] = p;
                }
            }
        }
        lock (Gate)
        {
            foreach (var (nodeId, pid) in CodeNodePools)
            {
                var k = $"0x{nodeId:x8}";
                if (pid.Length == 0) map.Remove(k);
                else map[k] = pid;
            }
            _nodePoolsCache = map;
            _nodePoolsCacheKey = key;
        }
        return map;
    }

    private static int ReadDiscountNative(uint entity)
    {
        var pt = PoolsTable();
        if (HasExtendedPoolsTable(pt) && pt->PoolDiscount != null)
        {
            int d = 0;
            if (pt->PoolDiscount(ServerWorld, entity, &d) == SkillsNative.Ok) return Math.Max(0, d);
        }
        var paid = ReadPaidNative(entity);
        var sum = 0;
        foreach (var row in paid) sum += row.Discount;
        return sum;
    }

    internal static void SyncClientForPlayer(EntityId player, bool force)
    {
        var points = AllPoolPoints(player);
        var nodePools = CollectNodePoolsSnapshot();
        var totalDiscount = ReadDiscountNative(player.Value);
        var isEmpty = points.Count == 0 && nodePools.Count == 0 && totalDiscount == 0;

        if (isEmpty)
        {
            bool hadSent;
            lock (Gate) hadSent = LastClientSyncHash.Remove(player.Value);
            if (!hadSent) return;  // zero bytes sent when no pools or pool discounts exist
        }

        if (SendPoolsOverrideForTests is not null)
        {
            var testEntries = new List<GamePoolClientEntry>(points.Count);
            foreach (var pt in points)
                testEntries.Add(new GamePoolClientEntry(pt.PoolId, pt.DisplayName, pt.Total, pt.Spent,
                    pt.Color is { } c ? GameNodeDefinition.ColorJson(c) : null));
            if (!isEmpty) lock (Gate) LastClientSyncHash[player.Value] = $"{totalDiscount}|{points.Count}|{nodePools.Count}";
            SendPoolsOverrideForTests(player, new GamePoolsStateMessage(testEntries, new Dictionary<string, string>(nodePools, StringComparer.Ordinal), totalDiscount));
            return;
        }

        if (!Network.Available) return;
        if (Network.PeerOf(player) is not { State: NetPeerState.Ready } peer ||
            !peer.HasChannel(TalentNet.ChannelName) ||
            !peer.Properties.TryGetValue(GameTreeGate.KeyPools, out var pv) || pv != "1")
            return;

        var entries = new List<GamePoolClientEntry>(points.Count);
        var sig = new StringBuilder();
        sig.Append(totalDiscount).Append('|');
        foreach (var pt in points)
        {
            var hex = pt.Color is { } c ? GameNodeDefinition.ColorJson(c) : null;
            entries.Add(new GamePoolClientEntry(pt.PoolId, pt.DisplayName, pt.Total, pt.Spent, hex));
            sig.Append(pt.PoolId).Append('=').Append(pt.Spent).Append('/').Append(pt.Total).Append(';');
        }
        sig.Append('|').Append(nodePools.Count);
        var sigText = sig.ToString();
        if (!isEmpty)
        {
            lock (Gate)
            {
                if (!force && LastClientSyncHash.TryGetValue(player.Value, out var old) && old == sigText) return;
                LastClientSyncHash[player.Value] = sigText;
            }
        }
        TalentNet.SendPools(player, new GamePoolsStateMessage(entries, new Dictionary<string, string>(nodePools, StringComparer.Ordinal), totalDiscount));
    }

    // ---- remote client ----

    internal static void OnClientMessage(GamePoolsStateMessage m)
    {
        if (Kiln.Client.Available && Kiln.Client.IsHosting) return;
        var list = new GamePoolPoints[m.Pools.Count];
        var nativeRows = new SkillsNative.ClientPool[m.Pools.Count];
        for (var i = 0; i < m.Pools.Count; ++i)
        {
            var e = m.Pools[i];
            list[i] = new GamePoolPoints(e.PoolId, string.IsNullOrWhiteSpace(e.DisplayName) ? e.PoolId : e.DisplayName,
                e.Total, e.Spent, ParseColorHex(e.ColorHex));
            var nr = new SkillsNative.ClientPool { Total = e.Total, Spent = e.Spent };
            WriteUtf8(e.PoolId, nr.PoolId, 64);
            WriteUtf8(list[i].DisplayName, nr.DisplayName, 64);
            nativeRows[i] = nr;
        }
        var nodeMap = new Dictionary<uint, string>();
        var nativeNodes = new List<SkillsNative.ClientNodePool>(m.NodePools.Count);
        foreach (var (k, v) in m.NodePools)
        {
            var id = GameTree.ParseHex(k);
            if (id != 0 && !string.IsNullOrWhiteSpace(v))
            {
                nodeMap[id] = v;
                var row = new SkillsNative.ClientNodePool { Node = id };
                WriteUtf8(v, row.PoolId, 64);
                nativeNodes.Add(row);
            }
        }
        _clientPools = list;
        _clientNodePools = nodeMap;
        if (list.Length > 0) SkillTreeCanvas.EnsureDrawing();
        var pt = PoolsTable();
        if (pt != null && pt->PoolClientSet != null)
        {
            var empty = default(SkillsNative.ClientPool);
            fixed (SkillsNative.ClientPool* p = nativeRows)
                pt->PoolClientSet(nativeRows.Length > 0 ? p : &empty, (uint)nativeRows.Length, Math.Max(0, m.TotalDiscount));
        }
        if (HasExtendedPoolsTable(pt) && pt->PoolClientNodes != null)
        {
            var arr = nativeNodes.ToArray();
            var emptyNode = default(SkillsNative.ClientNodePool);
            fixed (SkillsNative.ClientNodePool* np = arr)
                pt->PoolClientNodes(arr.Length > 0 ? np : &emptyNode, (uint)arr.Length);
        }
    }

    internal static void ForgetClientSide()
    {
        _clientPools = [];
        _clientNodePools = new();
        GameSkillPoolsUi.ClearCache();
        var pt = PoolsTable();
        if (HasExtendedPoolsTable(pt) && pt->PoolClientNodes != null) pt->PoolClientNodes(null, 0);
        if (pt != null && pt->PoolClientSet != null) pt->PoolClientSet(null, 0, 0);
    }

    internal static Color? ParseColorHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex[0] != '#') return null;
        if (hex.Length == 7 &&
            byte.TryParse(hex.AsSpan(1, 2), System.Globalization.NumberStyles.HexNumber, null, out var r) &&
            byte.TryParse(hex.AsSpan(3, 2), System.Globalization.NumberStyles.HexNumber, null, out var g) &&
            byte.TryParse(hex.AsSpan(5, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
            return new Color(r, g, b);
        if (hex.Length == 9 &&
            byte.TryParse(hex.AsSpan(1, 2), System.Globalization.NumberStyles.HexNumber, null, out r) &&
            byte.TryParse(hex.AsSpan(3, 2), System.Globalization.NumberStyles.HexNumber, null, out g) &&
            byte.TryParse(hex.AsSpan(5, 2), System.Globalization.NumberStyles.HexNumber, null, out b) &&
            byte.TryParse(hex.AsSpan(7, 2), System.Globalization.NumberStyles.HexNumber, null, out var a))
            return new Color(r, g, b, a);
        return null;
    }

    private static string ReadUtf8(byte* p, int max)
    {
        var n = 0;
        while (n < max && p[n] != 0) n++;
        return Encoding.UTF8.GetString(p, n);
    }

    private static void WriteUtf8(string text, byte* dst, int cap)
    {
        if (dst == null || cap <= 0) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        var n = Math.Min(bytes.Length, cap - 1);
        while (n > 0 && n < bytes.Length && (bytes[n] & 0xC0) == 0x80) n--;
        for (var i = 0; i < n; ++i) dst[i] = bytes[i];
        dst[n] = 0;
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            PoolOrder.Clear();
            PoolById.Clear();
            CodeNodePools.Clear();
            CodeNodePoolOwners.Clear();
            WatchedMods.Clear();
            Owners.Clear();
            OwnersWithPaid.Clear();
            Pending.Clear();
            LastTotals.Clear();
            LastClientSyncHash.Clear();
            OverBudgetLogged.Clear();
            _nodePoolsCache = new(StringComparer.Ordinal);
            _nodePoolsCacheKey = (-1, -1, -1);
            _codePoolsVersion = 0;
        }
        _clientPools = [];
        _clientNodePools = new();
        _savedSeq = 0;
        _ticks = 0;
        _started = false;
        _poolWaitOn = false;
        _everUsedMarked = false;
        _checkedWorldMarker = false;
        _syncDirty = false;
        SpentOverrideForTests = null;
        SendPoolsOverrideForTests = null;
        GameSkillPoolsUi.ClearCache();
    }
}

public static unsafe partial class GameTree
{
    /// <summary>Defines or updates a named point pool for game-tree nodes (e.g. a second skill-point currency whose
    /// per-player total is computed from code). Nodes assigned to this pool via <c>skills/*.json</c> (<c>"pool"</c>),
    /// <see cref="GameNodeDefinition.Pool"/>, <see cref="GameNodeEdit.Pool"/>, or <see cref="SetNodePool"/> spend and
    /// refund points in this pool independently from vanilla skill points. Automatically removed when the calling mod
    /// unloads (existing learned skills stay learned and discounted so players never lose skills). Since 1.0
    /// (kiln#393).</summary>
    public static void DefinePool(GameSkillPool pool) => GameSkillPoolsRuntime.DefinePool(pool);

    /// <summary>Removes a named point pool definition. Existing player unlocks paid from this pool remain learned and
    /// discounted at join checks so removing a pool never resets a character's tree. Since 1.0 (kiln#393).</summary>
    public static bool RemovePool(string poolId) => GameSkillPoolsRuntime.RemovePool(poolId);

    /// <summary>All currently defined named game-tree point pools. Since 1.0 (kiln#393).</summary>
    public static IReadOnlyList<GameSkillPool> Pools => GameSkillPoolsRuntime.Pools;

    /// <summary>Looks up a defined named point pool by <paramref name="poolId"/>, or null if absent. Since 1.0
    /// (kiln#393).</summary>
    public static GameSkillPool? GetPool(string poolId) => GameSkillPoolsRuntime.GetPool(poolId);

    /// <summary>Assigns a game-tree node (game's own or Kiln/shadow) to a named point pool from code, overriding any
    /// file-level <c>"pool"</c>. Pass <c>null</c> or <c>""</c> to return the node to vanilla game skill points. Since
    /// 1.0 (kiln#393).</summary>
    public static void SetNodePool(uint nodeId, string? poolId) => GameSkillPoolsRuntime.SetNodePool(nodeId, poolId);

    /// <summary>Returns the named point pool id assigned to <paramref name="nodeId"/>, or null when it uses vanilla
    /// game skill points. Since 1.0 (kiln#393).</summary>
    public static string? PoolOf(uint nodeId) => GameSkillPoolsRuntime.PoolOf(nodeId);

    /// <summary>Returns <paramref name="player"/>'s current budget and spent points in <paramref name="poolId"/>, or
    /// null when that pool is not defined. Since 1.0 (kiln#393).</summary>
    public static GamePoolPoints? PoolPoints(EntityId player, string poolId) => GameSkillPoolsRuntime.PoolPoints(player, poolId);

    /// <summary>Returns <paramref name="player"/>'s current budget and spent points across every defined named pool.
    /// Since 1.0 (kiln#393).</summary>
    public static IReadOnlyList<GamePoolPoints> AllPoolPoints(EntityId player) => GameSkillPoolsRuntime.AllPoolPoints(player);

    /// <summary>Recomputes named pool totals for <paramref name="player"/> (or every in-game player when
    /// <see cref="EntityId.None"/>) and pushes updated totals to Kiln 1.0 clients right away. Since 1.0
    /// (kiln#393).</summary>
    public static void RefreshPools(EntityId player = default) => GameSkillPoolsRuntime.RefreshPools(player);
}
