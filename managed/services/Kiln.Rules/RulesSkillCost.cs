// SPDX-License-Identifier: MIT
// PlayerRules.SkillCost (mod API 0.2.30) on kiln.skills' cost members (native/services/skills/kiln_skills.h "skill unlock
// cost", cost_ledger.h). The server gives each player's factor to kiln.skills, whose PointsSpent hook makes the game's
// unlock check, join check and respec count what was paid. What each level taken under a factor was paid (the record) is
// saved per character in the world (Kiln.Saves player data "skillCostPaid:<character id>", Kiln.Rules' own data owner),
// given to kiln.skills when the player joins (the game's join check waits for it: cost_wait), saved again at every change
// and before every world save, and taken off the entity when they leave (entity ids are reused). A Kiln client gets the
// factor and the record's sum through the rules channel (RulesNet), so its own skill screen and prediction count the same.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class RulesSkillCost
{
    public const string Capability = "rules.skill_cost";
    public const string ClientCapability = "rules.skill_cost.client";
    internal const string DataKey = "skillCostPaid";
    private const uint ServerWorld = 0;  // KILN_WORLD_SERVER: kiln.skills keys the server world's players by it

    [StructLayout(LayoutKind.Sequential)]
    internal struct Paid
    {
        public uint Node;
        public ushort Discount, Reserved;
    }

    // KilnSkillsApi: the header, 20 earlier members Kiln.Rules does not call (but shadow_on, the 9th), then the cost ones.
    // cost_wait and cost_forget came with the review of 0.2.0-dev.31.33, before it shipped: the size check needs them.
    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public uint Size, Version;
        public nint Status, Define, UndefineOwner, Definitions, Tree, Simulate, Strips, Resource;
        public delegate* unmanaged[Cdecl]<uint> ShadowOn;
        public nint ShadowNodes, ShadowGet, ShadowSet, ShadowChanges, Spent, IsUnlocked, GameRequest, ShadowScope, ShadowLevel,
            ShadowReset, ShadowLinked;
        public delegate* unmanaged[Cdecl]<uint, uint, float, int> CostSet;
        public delegate* unmanaged[Cdecl]<uint, uint, Paid*, uint, uint*, int> CostPaid;
        public delegate* unmanaged[Cdecl]<uint, uint, Paid*, uint, int> CostPaidSet;
        public delegate* unmanaged[Cdecl]<uint, uint, int*, int> CostDiscount;
        public delegate* unmanaged[Cdecl]<float, int, int> CostClient;
        public delegate* unmanaged[Cdecl]<ulong> CostSeq;
        public delegate* unmanaged[Cdecl]<int, int> CostWait;
        public delegate* unmanaged[Cdecl]<uint, uint, int> CostForget;
    }

    private static Table* _t;
    private static bool _looked;

    /// <summary>kiln.skills with the cost members (0.2.0-dev.31.33 and later), or null.</summary>
    internal static Table* T
    {
        get
        {
            if (_t == null && !_looked)
            {
                _looked = true;
                try
                {
                    var p = (Table*)Backend.Current.Service("kiln.skills", 1);
                    if (p != null && p->Size >= (uint)sizeof(Table)) _t = p;
                }
                catch (Exception)
                {
                    // no native host (unit tests)
                }
            }
            return _t;
        }
    }

    /// <summary>Test seam: a fake table (null: look again).</summary>
    internal static void UseTable(Table* t)
    {
        _t = t;
        _looked = t != null;
        lock (Gate)
        {
            Owners.Clear();
            Factors.Clear();
        }
        _seq = ulong.MaxValue;
    }

    /// <summary>The server half works here: kiln.skills has the cost members and its hooks are in.</summary>
    internal static bool Available => T is var t && t != null && t->ShadowOn() != 0;

    private static readonly object Gate = new();
    // entity -> whose record kiln.skills holds: the SteamID64 and the key of the character's record
    private static readonly Dictionary<uint, (ulong Steam, string Key)> Owners = new();
    private static readonly Dictionary<uint, float> Factors = new();  // entity -> the factor last given
    // joined players whose saved record could not be read yet (a hosted world's data comes after its host joined): their
    // join check keeps waiting while this retries every step, up to PendingSteps
    private static readonly Dictionary<uint, (Player Player, string Key, int Steps)> Pending = new();
    internal const int PendingSteps = 500;  // ~20 s; kiln.skills judges the tree after 10 s anyway
    private static ulong _seq = ulong.MaxValue;
    private static bool _started;
    private static int _ticks;
    private static ModContext? _data;

    /// <summary>Gives kiln.skills a player's factor (1 = the game's price). Tick thread, server.</summary>
    internal static void Set(EntityId player, double factor)
    {
        var t = T;
        if (t == null || player.IsNone) return;
        var f = (float)Math.Clamp(double.IsFinite(factor) ? factor : 1, 0, 1);
        lock (Gate)
        {
            if (Factors.TryGetValue(player.Value, out var was) ? was == f : f == 1f) return;
            if (f == 1f) Factors.Remove(player.Value);
            else Factors[player.Value] = f;
        }
        var rc = t->CostSet(ServerWorld, player.Value, f);
        if (rc != 0) RulesRuntime.Log(LogLevel.Warn, $"skill cost of {player}: kiln.skills answered {rc}");
    }

    /// <summary>The record's sum for a player (what their client is told); 0 without kiln.skills.</summary>
    internal static int Discount(EntityId player)
    {
        var t = T;
        if (t == null) return 0;
        int d = 0;
        return t->CostDiscount(ServerWorld, player.Value, &d) == 0 ? d : 0;
    }

    /// <summary>A player whose record is not empty (Kiln.Rules keeps a state for them, so their client hears the sum).</summary>
    internal static bool HasRecord(EntityId player) => Discount(player) > 0;

    /// <summary>Client: the local player's factor and the server's sum, from the rules channel.</summary>
    internal static void Client(float factor, int discount)
    {
        var t = T;
        if (t == null) return;
        var f = float.IsFinite(factor) ? Math.Clamp(factor, 0f, 1f) : 1f;
        t->CostClient(f, Math.Max(0, discount));
    }

    // ------------------------------------------------------------------------------------------------ the record ---

    /// <summary>Server, once (Kiln.Rules' first service tick): loads a joining player's record, saves what changed,
    /// takes a leaving player's record off their entity.</summary>
    internal static void Start()
    {
        if (_started) return;
        _started = true;
        if (T == null) return;
        try
        {
            if (!Players.Available) return;
            Events.On<PlayerJoinedEvent>(e => Joined(e.Player));
            Events.On<PlayerLeftEvent>(e => Left(e.Player));
            Events.On<WorldSavingEvent>(e => Saving(e));
            ServiceTick.Add("kiln rules skill cost", static (in TickInfo _) => Tick());
            // every player's join check waits for their record (Joined), a step or two: without it, a tree taken under a
            // factor would be judged at the game's prices before the record is in, and the game resets it whole
            T->CostWait(1);
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or KilnUnavailableException)
        {
            RulesRuntime.Log(LogLevel.Info, $"skill cost records are off here: {e.Message}");
        }
    }

    // The records' owner in Kiln.Saves ("kiln-rules"), the same whichever mod applied the rules, as Kiln.Skills' data owner.
    private static ModContext DataOwner => _data ??= HostAccess.CreateContext(
        new ModInfo("kiln-rules", "Kiln rules", "1.0.0", Path.Combine(KilnDir(), "host")), 0, Path.Combine(KilnDir(), "data", "kiln-rules"));

    private static string KilnDir()
    {
        var host = Path.GetDirectoryName(typeof(RulesSkillCost).Assembly.Location) ?? ".";
        return Path.GetDirectoryName(host) ?? host;
    }

    private static T2? AsData<T2>(Func<T2> f)
    {
        var outer = ModAttribution.Capture();
        outer.SwitchTo(DataOwner);
        try
        {
            return f();
        }
        finally
        {
            outer.Restore();
        }
    }

    /// <summary>The key of a character's record: one per character, as the game keeps a tree per character (an account's
    /// characters never share one); <see cref="DataKey"/> alone when the character id can't be read on this build.</summary>
    internal static string DataKeyOf(Guid character) => character == Guid.Empty ? DataKey : $"{DataKey}:{character:N}";

    private static Guid CharacterOf(Player p)
    {
        try
        {
            return p.CharacterId;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or TypeLoadException or MissingMethodException)
        {
            return Guid.Empty;
        }
    }

    /// <summary>The saved form: "0x&lt;node&gt;" -> each level's discount, lowest first.</summary>
    internal sealed class Record
    {
        public Dictionary<string, List<int>> Nodes { get; set; } = new(StringComparer.Ordinal);
    }

    internal static Record ToRecord(IEnumerable<Paid> rows)
    {
        var r = new Record();
        foreach (var p in rows)
        {
            var k = $"0x{p.Node:x8}";
            if (!r.Nodes.TryGetValue(k, out var l)) r.Nodes[k] = l = new();
            l.Add(p.Discount);
        }
        return r;
    }

    internal static Paid[] FromRecord(Record r)
    {
        var rows = new List<Paid>();
        foreach (var (k, l) in r.Nodes)
        {
            if (!k.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                !uint.TryParse(k.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out var node) || node == 0) continue;
            // a row per level: a value that can't be a discount counts as the game's price (0), keeping the levels in line
            foreach (var d in l.Take(16))
                rows.Add(new Paid { Node = node, Discount = d is > 0 and <= ushort.MaxValue ? (ushort)d : (ushort)0 });
        }
        return rows.ToArray();
    }

    /// <summary>Tests: the record saved for a player's character (empty: none).</summary>
    internal static Paid[] Saved(ulong steamId, Guid character) =>
        AsData(() => PlayerData.TryGet<Record>(steamId, DataKeyOf(character), out var r) ? FromRecord(r) : []) ?? [];

    private static Paid[] Read(uint entity)
    {
        var t = T;
        if (t == null) return [];
        uint n = 0;
        t->CostPaid(ServerWorld, entity, null, 0, &n);
        if (n == 0) return [];
        var buf = new Paid[n];
        fixed (Paid* p = buf) t->CostPaid(ServerWorld, entity, p, n, &n);
        return n < buf.Length ? buf[..(int)n] : buf;
    }

    // The player's record, given: kiln.skills lets their join check judge the tree from now on (an empty one too).
    private static void Write(uint entity, Paid[] rows)
    {
        var t = T;
        if (t == null) return;
        var none = default(Paid);
        fixed (Paid* p = rows) t->CostPaidSet(ServerWorld, entity, rows.Length > 0 ? p : &none, (uint)rows.Length);
    }

    private static void Save(ulong steamId, string key, Paid[] rows)
    {
        if (steamId == 0) return;
        try
        {
            AsData<object?>(() =>
            {
                if (rows.Length > 0) PlayerData.Set(steamId, key, ToRecord(rows));
                else if (PlayerData.Contains(steamId, key)) PlayerData.Remove(steamId, key);
                return null;
            });
        }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException or ArgumentException or InvalidDataException)
        {
            RulesRuntime.Log(LogLevel.Warn, $"skill cost record of steam {steamId} not saved: {e.Message}");
        }
    }

    private static void Joined(Player p)
    {
        var key = DataKeyOf(CharacterOf(p));
        (ulong Steam, string Key) before;
        bool stale;
        lock (Gate) stale = Owners.TryGetValue(p.Entity.Value, out before) && before != (p.SteamId, key);
        if (stale) Save(before.Steam, before.Key, Read(p.Entity.Value));  // a leave not heard yet: the last player's record is theirs
        lock (Gate) Pending.Remove(p.Entity.Value);
        if (!TryLoad(p, key, last: false, out var rows))
        {
            lock (Gate) Pending[p.Entity.Value] = (p, key, 0);
            return;
        }
        Give(p, key, rows);
    }

    // The saved record. False: the world's data can't be read yet (try again); a record that doesn't read is the game's
    // prices (rows empty, true), and so is one still unreadable at the last try.
    private static bool TryLoad(Player p, string key, bool last, out Paid[] rows)
    {
        rows = [];
        try
        {
            rows = AsData(() => p.SteamId != 0 && PlayerData.TryGet<Record>(p.SteamId, key, out var r) ? FromRecord(r) : []) ?? [];
            return true;
        }
        catch (Exception e) when (!last && e is InvalidOperationException or KilnUnavailableException)
        {
            return false;
        }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException or ArgumentException or InvalidDataException)
        {
            RulesRuntime.Log(LogLevel.Warn, $"skill cost record of {p.Name}: {e.Message}; the game's prices count for what they took before");
            return true;
        }
    }

    private static void Give(Player p, string key, Paid[] rows)
    {
        Write(p.Entity.Value, rows);
        lock (Gate) Owners[p.Entity.Value] = (p.SteamId, key);
        if (rows.Length > 0)
        {
            RulesRuntime.Log(LogLevel.Info, $"player {p.Name} ({p.Entity}): {rows.Length} skill level(s) paid under a skill cost rule, " +
                                            $"{rows.Sum(r => r.Discount)} point(s) less than the game's prices");
            RulesRuntime.Dirty();  // their client hears the sum
        }
    }

    private static void Left(Player p)
    {
        (ulong Steam, string Key) owner;
        lock (Gate)
        {
            Pending.Remove(p.Entity.Value);
            if (!Owners.TryGetValue(p.Entity.Value, out owner) || owner.Steam != p.SteamId) return;
            Owners.Remove(p.Entity.Value);
            Factors.Remove(p.Entity.Value);
        }
        Save(owner.Steam, owner.Key, Read(p.Entity.Value));
        Forget(p.Entity.Value);
    }

    // The record and factor off the entity; the next player with it waits for their own record at their join check.
    private static void Forget(uint entity)
    {
        var t = T;
        if (t == null) return;
        var rc = t->CostForget(ServerWorld, entity);
        if (rc != 0) RulesRuntime.Log(LogLevel.Warn, $"skill cost record of entity {entity}: kiln.skills answered {rc} to the leave");
    }

    // Every ~1 s: the records that changed are saved (an unlock, an unlearn, a respec).
    private static void Tick()
    {
        if (Pending.Count > 0) RetryPending();
        if (++_ticks % 25 != 0) return;
        var t = T;
        if (t == null) return;
        var seq = t->CostSeq();
        if (seq == _seq) return;
        _seq = seq;
        SaveAll();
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

    private static void SaveAll()
    {
        KeyValuePair<uint, (ulong Steam, string Key)>[] owners;
        lock (Gate) owners = Owners.ToArray();
        foreach (var (entity, o) in owners) Save(o.Steam, o.Key, Read(entity));
    }

    // Before every world save: what was paid goes into the same save as the tree it belongs to (the character file is
    // written at the world's saves too), never a second later. The last save of a world also ends its records here:
    // the next world's players are other entities.
    private static void Saving(WorldSavingEvent e)
    {
        if (T == null) return;
        SaveAll();
        if (e.Reason != SaveReason.Shutdown) return;
        uint[] entities;
        lock (Gate)
        {
            entities = [.. Owners.Keys];
            Owners.Clear();
            Factors.Clear();
            Pending.Clear();
        }
        foreach (var entity in entities) Forget(entity);
    }
}
