// SPDX-License-Identifier: MIT
// The rules of loot chests (LootChests.cs), with no game: what a policy may say, what is kept with the chest, when a chest
// fills, and how a lock is paid exactly once. The game is behind two seams: ILootChestWorld (inventories, transactions, the
// lock's refusal, messages) and ILootChestStore (the record kept with the chest: kiln.saves' entity data in production).
//
// What is kept: one JSON record per chest (LootChestRecord) under Kiln's own entity-data scope kiln:lootchests. It holds the
// policy, the fill count and timer, the lock's state and a fill in progress (the stacks rolled and how far giving them got).
// It is written at every change and refreshed at every save staging (Staging): a fill's give or a lock's take that the
// game has committed (kiln.items' result peek) is recorded in that same staging, so the save holds the inventory and the
// record of the same moment (a crash gives back both or neither), as ContainerRuntime does for a block's default loot.
//
// The lock: while a chest is locked its object protection refuses every press and item move natively; a refused press
// whose refusal is this protection's (InteractEvent.DeniedByObject) comes here. One payment at a time per chest: the
// player's count is read, and one all-or-nothing take (Items.Take) of the amount is submitted; its result is applied once.
// Done: the chest is unlocked (the protection goes) and the next press opens it. Anything else: still locked.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>A chest as the world shows it to the rules.</summary>
/// <param name="IsChest">A container that is there.</param>
/// <param name="Ready">Its inventory is set up (the game initialised it).</param>
/// <param name="Empty">It holds nothing.</param>
/// <param name="Why">Why it is no chest (when <paramref name="IsChest"/> is false).</param>
internal readonly record struct LootChestProbe(bool IsChest, bool Ready, bool Empty, string? Why = null)
{
    public static LootChestProbe NotAChest(string why) => new(false, false, false, why);
}

/// <summary>One stack a roll gave, resolved to the game's item.</summary>
internal readonly record struct LootChestRolled(ItemId Item, string Name, int Count, bool Gear);

/// <summary>The game behind the rules (LootChestRuntime's in production, a fake in tests). Tick thread.</summary>
internal interface ILootChestWorld
{
    /// <summary>Now, in Unix seconds.</summary>
    long Now { get; }
    /// <summary>The mod is loaded ("" = no mod: always).</summary>
    bool OwnerLoaded(string mod);
    LootChestProbe Probe(EntityId chest);
    /// <summary>The entity is in the world now (a chest whose inventory is not set up yet included).</summary>
    bool Exists(EntityId chest) => Probe(chest).IsChest;
    /// <summary>The chest's name as players see it.</summary>
    string ChestName(EntityId chest);
    /// <summary>The item exists in the game's catalog.</summary>
    bool ItemKnown(ItemId item);
    /// <summary>The item's name as players see it.</summary>
    string ItemName(ItemId item);
    /// <summary>How many of the item the player holds.</summary>
    int Count(EntityId player, ItemId item);
    ulong SteamOf(EntityId player);
    /// <summary>One all-or-nothing take from the player's inventory.</summary>
    Task<ItemsResult> Take(EntityId player, ItemId item, int count);
    /// <summary>Gives one planned stack into the chest.</summary>
    Task<ItemsResult> Give(EntityId chest, LootChestRecord.StackData stack);
    /// <summary>A transaction's result once the game committed it (never waits).</summary>
    bool TryResult(Task<ItemsResult> transaction, out ItemsResult result);
    /// <summary>Rolls the policy's loot; null with <paramref name="why"/> when it cannot now.</summary>
    IReadOnlyList<LootChestRolled>? Roll(LootChestRecord.PolicyData policy, Random random, out string? why);
    /// <summary>Holds the chest shut for everyone; the protection's id, 0 when it cannot (said in the log).</summary>
    uint Protect(EntityId chest);
    void Unprotect(uint protection);
    /// <summary>The protection is still registered (a mod's unload removes the ones made in its calls).</summary>
    bool Holding(uint protection);
    /// <summary>A line on the player's screen (game chat without Kiln); <paramref name="ok"/>: good news.</summary>
    void Tell(EntityId player, string text, bool ok);
    void Post(KilnEvent e);
    void Log(LogLevel level, string text);
}

/// <summary>Where a chest's record is kept (kiln.saves' entity data under <see cref="LootChestCore.Scope"/> in production).</summary>
internal interface ILootChestStore
{
    /// <summary>Records the JSON (null: removes it). False when the chest has no identity a save keeps.</summary>
    bool Set(EntityId chest, string? json);
    string? Get(EntityId chest);
    /// <summary>The live record is still the chest's (the same template there; not destroyed).</summary>
    bool Holds(EntityId chest);
    /// <summary>Live chests with a record.</summary>
    IReadOnlyList<EntityId> Entities();
    /// <summary>Saved records not matched to a loaded chest yet.</summary>
    int Waiting { get; }
}

/// <summary>What is kept with a chest (JSON, format 1).</summary>
internal sealed class LootChestRecord
{
    public const int CurrentFormat = 1;

    [JsonPropertyName("v")] public int Format { get; set; } = CurrentFormat;
    [JsonPropertyName("owner")] public string Owner { get; set; } = "";
    [JsonPropertyName("policy")] public PolicyData Policy { get; set; } = new();
    [JsonPropertyName("unlocked")] public bool Unlocked { get; set; }
    [JsonPropertyName("unlockedBy")] public ulong UnlockedBy { get; set; }
    [JsonPropertyName("unlockedAt")] public long UnlockedAt { get; set; }
    [JsonPropertyName("unlocks")] public int Unlocks { get; set; }
    [JsonPropertyName("fills")] public int Fills { get; set; }
    [JsonPropertyName("lastFill")] public long LastFill { get; set; }
    /// <summary>When the chest was seen empty after a fill (0: not counting).</summary>
    [JsonPropertyName("emptySince")] public long EmptySince { get; set; }
    /// <summary>When the next fill is due (0: none).</summary>
    [JsonPropertyName("due")] public long Due { get; set; }
    /// <summary>RefillNow asked for a fill at the next check.</summary>
    [JsonPropertyName("force")] public bool Force { get; set; }
    /// <summary>A fill being given.</summary>
    [JsonPropertyName("fill")] public FillData? Fill { get; set; }

    internal sealed class PolicyData
    {
        [JsonPropertyName("entries")] public List<EntryData>? Entries { get; set; }
        [JsonPropertyName("table")] public string? Table { get; set; }
        [JsonPropertyName("rolls")] public int Rolls { get; set; } = 1;
        [JsonPropertyName("pickOne")] public bool PickOne { get; set; }
        [JsonPropertyName("slots")] public int Slots { get; set; }
        /// <summary>The rarest gear rarity, -1 for none.</summary>
        [JsonPropertyName("maxRarity")] public int MaxRarity { get; set; } = -1;
        [JsonPropertyName("gearLevel")] public int GearLevel { get; set; }
        [JsonPropertyName("refill")] public int Refill { get; set; }
        [JsonPropertyName("lock")] public LockData? Lock { get; set; }

        [JsonIgnore] public bool HasLoot => Entries is { Count: > 0 } || !string.IsNullOrEmpty(Table);
    }

    internal sealed class EntryData
    {
        [JsonPropertyName("item")] public uint Item { get; set; }
        [JsonPropertyName("min")] public int Min { get; set; } = 1;
        [JsonPropertyName("max")] public int Max { get; set; } = 1;
        [JsonPropertyName("chance")] public double Chance { get; set; } = 1;
        [JsonPropertyName("weight")] public double Weight { get; set; } = 1;
    }

    internal sealed class LockData
    {
        [JsonPropertyName("item")] public uint Item { get; set; }
        [JsonPropertyName("amount")] public int Amount { get; set; } = 1;
        [JsonPropertyName("repeating")] public bool Repeating { get; set; }
        [JsonPropertyName("hint")] public string? Hint { get; set; }
    }

    internal sealed class FillData
    {
        [JsonPropertyName("stacks")] public List<StackData> Stacks { get; set; } = [];
        /// <summary>The next stack to give; those before it are in.</summary>
        [JsonPropertyName("next")] public int Next { get; set; }
        /// <summary>Items that did not fit.</summary>
        [JsonPropertyName("lost")] public long Lost { get; set; }
    }

    internal sealed class StackData
    {
        [JsonPropertyName("item")] public uint Item { get; set; }
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("count")] public int Count { get; set; }
        /// <summary>Gear: its level (0: the item's own lowest). 0 for a plain stack.</summary>
        [JsonPropertyName("level")] public int Level { get; set; }
        /// <summary>Gear: its rarity, -1: as Items.Give makes it.</summary>
        [JsonPropertyName("rarity")] public int Rarity { get; set; } = -1;
        [JsonPropertyName("gear")] public bool Gear { get; set; }
    }

    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    /// <summary>The record in <paramref name="json"/>, or null when it does not read (or is of a newer format).</summary>
    public static LootChestRecord? Parse(string? json, out string? why)
    {
        why = null;
        if (string.IsNullOrEmpty(json)) { why = "no record"; return null; }
        try
        {
            var r = JsonSerializer.Deserialize<LootChestRecord>(json, Options);
            if (r is null) { why = "an empty record"; return null; }
            if (r.Format != CurrentFormat) { why = $"record format {r.Format} (this Kiln reads {CurrentFormat})"; return null; }
            r.Policy ??= new PolicyData();
            return r;
        }
        catch (JsonException e)
        {
            why = e.Message;
            return null;
        }
    }

    // ---- the public policy <-> what is kept ----

    internal static PolicyData FromPolicy(LootChestPolicy p) => new()
    {
        Entries = p.Entries?.Select(e => new EntryData
        {
            Item = e.Item.Value, Min = e.CountMin, Max = e.CountMax ?? e.CountMin, Chance = e.Chance, Weight = e.Weight,
        }).ToList(),
        Table = string.IsNullOrWhiteSpace(p.Table) ? null : p.Table.Trim(),
        Rolls = p.Rolls,
        PickOne = p.Pick == LootPick.One,
        Slots = p.Slots,
        MaxRarity = p.MaxRarity is { } m ? (int)m : -1,
        GearLevel = p.GearLevel,
        Refill = p.RefillSeconds,
        Lock = p.Lock is { } l ? new LockData { Item = l.Item.Value, Amount = l.Amount, Repeating = l.Mode == LootChestLockMode.Repeating, Hint = l.Hint } : null,
    };

    internal static LootChestPolicy ToPolicy(PolicyData d) => new()
    {
        Entries = d.Entries?.Select(e => new LootChestEntry
        {
            Item = new ItemId(e.Item), CountMin = e.Min, CountMax = e.Max == e.Min ? null : e.Max, Chance = e.Chance, Weight = e.Weight,
        }).ToList(),
        Table = d.Table,
        Rolls = d.Rolls,
        Pick = d.PickOne ? LootPick.One : LootPick.Each,
        Slots = d.Slots,
        MaxRarity = d.MaxRarity >= 0 ? (ItemRarity)d.MaxRarity : null,
        GearLevel = d.GearLevel,
        RefillSeconds = d.Refill,
        Lock = d.Lock is { } l ? new LootChestLock
        {
            Item = new ItemId(l.Item), Amount = l.Amount, Mode = l.Repeating ? LootChestLockMode.Repeating : LootChestLockMode.OneShot, Hint = l.Hint,
        } : null,
    };
}

/// <summary>What <see cref="LootChestCore.Restore"/> did.</summary>
internal enum LootChestRestore { Ok, Gone, Changed, Busy, NotPersistent, Unreadable }

/// <summary>The loot chests of one world. Tick thread.</summary>
internal sealed class LootChestCore(ILootChestWorld world, ILootChestStore store, Random? random = null)
{
    /// <summary>Kiln's entity-data scope of the records (kiln.saves' ServiceEntityData).</summary>
    internal const string Scope = "kiln:lootchests";
    /// <summary>The record's key in that scope.</summary>
    internal const string Key = "chest";

    internal const int MaxCount = 65535, MaxLevel = 255;

    private sealed class Live(EntityId chest, LootChestRecord rec)
    {
        public readonly EntityId Chest = chest;
        public LootChestRecord Rec = rec;
        public uint Protection;
        // the lock's payment in flight: one per chest
        public Task<ItemsResult>? Debit;
        public EntityId DebitPlayer;
        public ulong DebitSteam;
        // the fill's give in flight
        public Task<ItemsResult>? Give;
        public int GiveFailures;
        public bool HoldGives;      // after a failed give: the next try waits for the next check
        public string? RollWhy;     // the last reason a roll could not run (said once)
        public bool ProtectWarned;
    }

    private readonly Dictionary<uint, Live> _live = new();
    private readonly Random _random = random ?? new Random();
    // what tells players and mods (messages, events): run after the step's bookkeeping, never inside a save's staging
    private readonly List<Action> _later = new();

    /// <summary>Fills that went in and payments taken since start (tests and the log).</summary>
    internal int FillsDone, Payments;

    internal int LiveCount => _live.Count;

    /// <summary>A chest's lock is held now (the interaction events are needed).</summary>
    internal bool Locks => _live.Values.Any(l => l.Protection != 0);

    internal int Waiting => store.Waiting;

    // ---- the API ----

    public LootChestResult Set(EntityId chest, LootChestPolicy policy, string owner)
    {
        var data = Validate(policy);
        if (chest.IsNone || chest.IsPlayer) return Refuse(chest, LootChestStatus.NotAChest, "a player or no entity is no chest");
        var probe = world.Probe(chest);
        if (!probe.IsChest) return Refuse(chest, LootChestStatus.NotAChest, probe.Why ?? "no container there");
        var live = Find(chest);
        if (live?.Debit is not null) return Refuse(chest, LootChestStatus.Busy, "a player's payment for its lock is being committed");
        if (live?.Give is not null) return Refuse(chest, LootChestStatus.Busy, "a fill is being given into it");
        var rec = new LootChestRecord { Owner = owner, Policy = data };
        if (!store.Set(chest, rec.ToJson()))
            return Refuse(chest, LootChestStatus.NotPersistent, "the game does not save this chest by its place, so its policy could not be found again after a restart");
        if (live is null) _live[chest.Value] = live = new Live(chest, rec);
        else live.Rec = rec;
        live.RollWhy = null;
        live.HoldGives = false;
        live.GiveFailures = 0;
        Sync(live);
        world.Log(LogLevel.Info, $"loot chests: {Describe(live)}: policy set by {(owner.Length > 0 ? owner : "Kiln")} ({Summary(data)})");
        return Ok(chest);
    }

    public LootChestInfo? Get(EntityId chest) => Find(chest) is { } live ? Info(live) : null;

    public IReadOnlyList<LootChestInfo> All()
    {
        Adopt();
        return _live.Values.Select(Info).ToList();
    }

    public LootChestResult Clear(EntityId chest)
    {
        if (Find(chest) is not { } live) return Refuse(chest, LootChestStatus.NoPolicy, "the chest has no loot chest policy");
        if (live.Debit is not null) return Refuse(chest, LootChestStatus.Busy, "a player's payment for its lock is being committed");
        Drop(live, "policy cleared", forget: true);
        return Ok(chest);
    }

    public LootChestResult RefillNow(EntityId chest)
    {
        if (Find(chest) is not { } live) return Refuse(chest, LootChestStatus.NoPolicy, "the chest has no loot chest policy");
        if (!live.Rec.Policy.HasLoot) return Refuse(chest, LootChestStatus.NoPolicy, "its policy names no loot (a lock only)");
        if (live.Rec.Fill is not null) return Refuse(chest, LootChestStatus.Busy, "a fill is being given into it");
        live.Rec.Force = true;
        Write(live);
        return Ok(chest);
    }

    public LootChestResult SetLocked(EntityId chest, bool locked)
    {
        if (Find(chest) is not { } live) return Refuse(chest, LootChestStatus.NoPolicy, "the chest has no loot chest policy");
        if (live.Rec.Policy.Lock is null) return Refuse(chest, LootChestStatus.NoLock, "its policy has no lock");
        if (live.Debit is not null) return Refuse(chest, LootChestStatus.Busy, "a player's payment for its lock is being committed");
        live.Rec.Unlocked = !locked;
        if (!locked)
        {
            live.Rec.UnlockedBy = 0;
            live.Rec.UnlockedAt = world.Now;
        }
        Write(live);
        Sync(live);
        return Ok(chest);
    }

    // ---- Build's history (LootChests.SetPolicy/ClearPolicy, since 0.2.0-dev.32.17) ----

    /// <summary>The record kept for the chest now (JSON); null when it has no policy.</summary>
    internal string? Snapshot(EntityId chest) => Find(chest)?.Rec.ToJson();

    /// <summary>Puts <paramref name="target"/> (a record kept before; null: no policy) back on the chest while its owner
    /// and policy are still <paramref name="expected"/>'s. What the chest did since (fills, timers, its lock opened) is no
    /// change of policy. <paramref name="fresh"/>: the chest was just put back under this identity, so it has no policy
    /// yet. <paramref name="was"/>: the record it had (for the inverse).</summary>
    internal LootChestRestore Restore(EntityId chest, string? expected, string? target, bool fresh, out string? was)
    {
        was = null;
        if (chest.IsNone || chest.IsPlayer || !world.Exists(chest)) return LootChestRestore.Gone;
        var live = Find(chest);
        was = live?.Rec.ToJson();
        if (fresh ? live is not null : Setting(live?.Rec) != Setting(expected)) return LootChestRestore.Changed;
        if (live is not null && (live.Debit is not null || live.Give is not null)) return LootChestRestore.Busy;
        if (target is null)
        {
            if (live is not null) Drop(live, "policy taken off by Build's history (undo or redo)", forget: true);
            return LootChestRestore.Ok;
        }
        if (LootChestRecord.Parse(target, out _) is not { } rec) return LootChestRestore.Unreadable;
        rec.Fill = null;  // a fill under way when the record was taken is not resumed: what it gave then may be gone
        if (!store.Set(chest, rec.ToJson())) return LootChestRestore.NotPersistent;
        if (live is null) _live[chest.Value] = live = new Live(chest, rec);
        else live.Rec = rec;
        live.RollWhy = null;
        live.HoldGives = false;
        live.GiveFailures = 0;
        Sync(live);
        world.Log(LogLevel.Info, $"loot chests: {Describe(live)}: policy put back by Build's history (undo or redo)");
        return LootChestRestore.Ok;
    }

    // The part of a record an edit sets: the owner and the policy.
    private static string? Setting(string? json) => json is null ? null : Setting(LootChestRecord.Parse(json, out _));
    private static string? Setting(LootChestRecord? rec) =>
        rec is null ? null : new LootChestRecord { Owner = rec.Owner, Policy = rec.Policy }.ToJson();

    // ---- kiln.saves ----

    /// <summary>A saved record came back with its chest (after a restart, once kiln.saves matched it).</summary>
    public void Loaded(EntityId chest, string? json)
    {
        if (_live.ContainsKey(chest.Value)) return;
        if (LootChestRecord.Parse(json, out var why) is not { } rec)
        {
            world.Log(LogLevel.Warn, $"loot chests: the record kept for chest {chest} does not read ({why}); the chest is left as the game loaded it");
            return;
        }
        var live = _live[chest.Value] = new Live(chest, rec);
        Sync(live);
    }

    /// <summary>The world's data was let go: the chests of before mean nothing now.</summary>
    public void WorldChanged()
    {
        foreach (var live in _live.Values)
            if (live.Protection != 0) world.Unprotect(live.Protection);
        _live.Clear();
    }

    /// <summary>Right before kiln.saves stages its data: what the game committed goes into the records now; nothing is
    /// submitted.</summary>
    public void Staging()
    {
        foreach (var live in _live.Values.ToList())
        {
            PumpDebit(live);
            PumpFill(live, submit: false);
        }
    }

    // ---- the tick ----

    /// <summary>Every step: results of the payments and gives; <paramref name="check"/> (about once a second): records
    /// still there, protections, and which chests fill.</summary>
    public void Tick(bool check)
    {
        if (check) Adopt();
        foreach (var live in _live.Values.ToList())
        {
            if (check && !store.Holds(live.Chest))
            {
                if (live.Debit is not null || live.Give is not null)
                {
                    // a payment or give in flight is applied first, once, and the lock stays held meanwhile: a check that
                    // cannot vouch for the chest for a moment never loses a taken payment or a given stack
                    PumpDebit(live);
                    PumpFill(live, submit: false);
                    continue;
                }
                Drop(live, "the chest is gone", forget: false);
                continue;
            }
            PumpDebit(live);
            if (check) live.HoldGives = false;
            PumpFill(live, submit: true);
            if (!check) continue;
            Sync(live);
            if (live.Rec.Fill is null) Plan(live);
            PumpFill(live, submit: true);
        }
        Flush();
    }

    /// <summary>A press refused by an object protection. True when it was this chest's lock (handled here).</summary>
    public bool Press(EntityId chest, EntityId player, uint deniedBy)
    {
        if (deniedBy == 0 || !_live.TryGetValue(chest.Value, out var live) || live.Protection != deniedBy) return false;
        var lk = live.Rec.Policy.Lock;
        if (!player.IsPlayer || lk is null || live.Rec.Unlocked || !Active(live.Rec)) return true;
        if (live.Debit is not null) return true;  // one payment at a time: this press pays nothing
        var item = new ItemId(lk.Item);
        var have = world.Count(player, item);
        if (have < lk.Amount) Refused(live, player, lk, have);
        else
        {
            live.Debit = world.Take(player, item, lk.Amount);
            live.DebitPlayer = player;
            live.DebitSteam = world.SteamOf(player);
            PumpDebit(live);  // a transaction already answered (a refusal before the game) is applied at once
        }
        Flush();
        return true;
    }

    // ---- inside ----

    private Live? Find(EntityId chest)
    {
        if (chest.IsNone || chest.IsPlayer) return null;
        if (_live.TryGetValue(chest.Value, out var live)) return live;
        if (store.Get(chest) is not { } json || !store.Holds(chest)) return null;
        Loaded(chest, json);  // kept but not handed over yet (the store matched it at this lookup)
        return _live.GetValueOrDefault(chest.Value);
    }

    // Records the store holds for live chests that are not here yet (handed over before this core listened). Only those the
    // store still vouches for: a chest that is gone (its record not let go yet) is never taken up again.
    private void Adopt()
    {
        foreach (var e in store.Entities())
            if (!_live.ContainsKey(e.Value) && store.Holds(e))
                Loaded(e, store.Get(e));
    }

    private bool Active(LootChestRecord rec) => world.OwnerLoaded(rec.Owner);

    private static bool Locked(LootChestRecord rec) => rec.Policy.Lock is not null && !rec.Unlocked;

    // The protection follows the lock: on while it is shut and its mod is loaded.
    private void Sync(Live live)
    {
        var want = Locked(live.Rec) && Active(live.Rec);
        if (live.Protection != 0 && !world.Holding(live.Protection)) live.Protection = 0;  // removed elsewhere (its mod unloaded)
        if (want && live.Protection == 0)
        {
            live.Protection = world.Protect(live.Chest);
            if (live.Protection == 0 && !live.ProtectWarned)
            {
                live.ProtectWarned = true;
                world.Log(LogLevel.Warn, $"loot chests: {Describe(live)}: its lock cannot be held here; Kiln does not fill it while it should be locked");
            }
            else if (live.Protection != 0) live.ProtectWarned = false;
        }
        else if (!want && live.Protection != 0)
        {
            world.Unprotect(live.Protection);
            live.Protection = 0;
        }
    }

    private void Drop(Live live, string why, bool forget)
    {
        if (live.Protection != 0) world.Unprotect(live.Protection);
        live.Protection = 0;
        _live.Remove(live.Chest.Value);
        if (forget) store.Set(live.Chest, null);
        world.Log(LogLevel.Info, $"loot chests: {Describe(live)}: {why}");
    }

    // Whether the chest fills now, and the roll when it does.
    private void Plan(Live live)
    {
        var rec = live.Rec;
        var p = rec.Policy;
        if (!p.HasLoot || !Active(rec)) return;
        if (Locked(rec) && live.Protection == 0) return;  // fail closed: never fill a chest whose lock is not held
        var probe = world.Probe(live.Chest);
        if (!probe.IsChest || !probe.Ready) return;
        var now = world.Now;
        var start = rec.Force;
        if (!start && probe.Empty)
        {
            if (rec.Fills == 0) start = true;
            else if (p.Refill > 0)
            {
                if (rec.EmptySince == 0)
                {
                    rec.EmptySince = now;
                    rec.Due = now + p.Refill;
                    Write(live);
                }
                else if (now >= rec.Due) start = true;
            }
        }
        else if (!start && rec.EmptySince != 0)
        {
            // something went back in before the timer ran out: it starts again at the next empty
            rec.EmptySince = 0;
            rec.Due = 0;
            Write(live);
        }
        if (!start) return;
        var rolled = world.Roll(p, _random, out var why);
        if (rolled is null)
        {
            if (live.RollWhy != why) world.Log(LogLevel.Warn, $"loot chests: {Describe(live)}: no fill now ({why})");
            live.RollWhy = why;
            return;
        }
        live.RollWhy = null;
        rec.Fill = new LootChestRecord.FillData { Stacks = Choose(p, rolled, _random) };
        rec.Force = false;
        Write(live);
    }

    /// <summary>What goes in from a roll: at most <c>Slots</c> stacks (a random pick, kept in roll order), gear with its level
    /// and a rarity up to <c>MaxRarity</c>.</summary>
    internal static List<LootChestRecord.StackData> Choose(LootChestRecord.PolicyData p, IReadOnlyList<LootChestRolled> rolled, Random random)
    {
        IEnumerable<int> order = Enumerable.Range(0, rolled.Count);
        if (p.Slots > 0 && rolled.Count > p.Slots)
        {
            var idx = Enumerable.Range(0, rolled.Count).ToArray();
            for (var i = idx.Length - 1; i > 0; i--)
            {
                var j = random.Next(i + 1);
                (idx[i], idx[j]) = (idx[j], idx[i]);
            }
            order = idx.Take(p.Slots).OrderBy(i => i);
        }
        var list = new List<LootChestRecord.StackData>();
        foreach (var i in order)
        {
            var s = rolled[i];
            list.Add(new LootChestRecord.StackData
            {
                Item = s.Item.Value, Name = s.Name, Count = s.Count, Gear = s.Gear,
                Level = s.Gear ? p.GearLevel : 0,
                Rarity = s.Gear && p.MaxRarity >= 0 ? random.Next(p.MaxRarity + 1) : -1,
            });
        }
        return list;
    }

    private void PumpFill(Live live, bool submit)
    {
        var fill = live.Rec.Fill;
        if (fill is null) return;
        if (live.Give is { } give)
        {
            if (!world.TryResult(give, out var r)) return;
            live.Give = null;
            if (r.Status is ItemsStatus.Done or ItemsStatus.Partial or ItemsStatus.NoRoom)
            {
                fill.Lost += Math.Max(0, r.Requested - r.Done);
                fill.Next++;
                live.GiveFailures = 0;
                Write(live);
            }
            else if (r.Status is ItemsStatus.UnknownItem or ItemsStatus.Invalid)
            {
                // never given, whatever the retries: the item left the game (a mod's item) or the stack is no longer valid
                world.Log(LogLevel.Warn, $"loot chests: {Describe(live)}: a stack of its fill cannot be given ({r.Status}: {r.Message}); skipped");
                fill.Lost += fill.Stacks[fill.Next].Count;
                fill.Next++;
                live.GiveFailures = 0;
                Write(live);
            }
            else
            {
                // a temporary failure keeps this exact roll: the same stack is given again at the next check
                live.HoldGives = true;
                if (live.GiveFailures++ % 12 == 0)
                    world.Log(LogLevel.Warn, $"loot chests: {Describe(live)}: a stack of its fill was not given ({r.Status}: {r.Message}); it is tried again");
            }
        }
        if (fill.Next >= fill.Stacks.Count)
        {
            Complete(live, fill);
            return;
        }
        if (!submit || live.HoldGives || !Active(live.Rec)) return;
        live.Give = world.Give(live.Chest, fill.Stacks[fill.Next]);
        if (live.Give.IsCompleted) PumpFill(live, submit: false);  // refused before the game: recorded now
    }

    private void Complete(Live live, LootChestRecord.FillData fill)
    {
        var rec = live.Rec;
        rec.Fill = null;
        rec.Fills++;
        rec.LastFill = world.Now;
        rec.EmptySince = 0;
        rec.Due = 0;
        if (rec.Policy.Lock is { Repeating: true }) rec.Unlocked = false;
        FillsDone++;
        Write(live);
        Sync(live);
        var stacks = fill.Stacks.Select(s => new LootStack(s.Name, s.Count)).ToList();
        world.Log(LogLevel.Info, $"loot chests: {Describe(live)}: fill {rec.Fills}: {(stacks.Count == 0 ? "nothing came up" : string.Join(", ", stacks.Select(s => $"{s.Item} x{s.Count}")))}" +
                                 $"{(fill.Lost > 0 ? $" ({fill.Lost} did not fit)" : "")}{(Locked(rec) && rec.Unlocks > 0 ? "; locked again" : "")}");
        var filled = new LootChestFilledEvent(live.Chest, stacks, (int)Math.Min(fill.Lost, int.MaxValue), rec.Fills);
        Later(() => world.Post(filled));
    }

    private void PumpDebit(Live live)
    {
        if (live.Debit is not { } debit || !world.TryResult(debit, out var r)) return;
        live.Debit = null;  // applied once, here
        var player = live.DebitPlayer;
        var lk = live.Rec.Policy.Lock;
        if (lk is null) return;
        var item = new ItemId(lk.Item);
        if (r.Status == ItemsStatus.Done)
        {
            var rec = live.Rec;
            rec.Unlocked = true;
            rec.UnlockedBy = live.DebitSteam;
            rec.UnlockedAt = world.Now;
            rec.Unlocks++;
            Payments++;
            Write(live);
            Sync(live);
            if (r.Done != lk.Amount) world.Log(LogLevel.Warn, $"loot chests: {Describe(live)}: the lock's take answered {r.Done} of {lk.Amount}");
            world.Log(LogLevel.Info, $"loot chests: {Describe(live)}: unlocked by player {player} ({lk.Amount} x {world.ItemName(item)} taken)");
            var text = lk.Hint is "" ? "" : $"Unlocked: {lk.Amount} x {world.ItemName(item)} used";
            var unlocked = new LootChestUnlockedEvent(live.Chest, player, item, lk.Amount);
            Later(() =>
            {
                if (text.Length > 0) world.Tell(player, text, ok: true);
                world.Post(unlocked);
            });
            return;
        }
        Refused(live, player, lk, world.Count(player, item));
    }

    private void Refused(Live live, EntityId player, LootChestRecord.LockData lk, int have)
    {
        var item = new ItemId(lk.Item);
        var text = lk.Hint ?? $"Locked: needs {lk.Amount} x {world.ItemName(item)} (you have {have})";
        var refused = new LootChestRefusedEvent(live.Chest, player, item, lk.Amount, have);
        Later(() =>
        {
            if (text.Length > 0) world.Tell(player, text, ok: false);
            world.Post(refused);
        });
    }

    private void Later(Action action) => _later.Add(action);

    private void Flush()
    {
        if (_later.Count == 0) return;
        var now = _later.ToArray();
        _later.Clear();
        foreach (var a in now) a();
    }

    private void Write(Live live)
    {
        if (!store.Set(live.Chest, live.Rec.ToJson()))
            world.Log(LogLevel.Warn, $"loot chests: {Describe(live)}: its record could not be kept (kiln.saves cannot keep data now)");
    }

    private LootChestInfo Info(Live live)
    {
        var r = live.Rec;
        static DateTimeOffset? At(long unix) => unix > 0 ? DateTimeOffset.FromUnixTimeSeconds(unix) : null;
        var name = world.ChestName(live.Chest);
        return new LootChestInfo
        {
            Chest = live.Chest,
            DisplayName = string.IsNullOrWhiteSpace(name) ? $"Chest {live.Chest.Value}" : name,
            Policy = LootChestRecord.ToPolicy(r.Policy),
            Owner = r.Owner,
            Active = Active(r),
            Locked = Locked(r),
            Unlocking = live.Debit is not null,
            LockItemDisplayName = r.Policy.Lock is { } l ? world.ItemName(new ItemId(l.Item)) : "",
            UnlockedBy = r.UnlockedBy,
            UnlockedAt = At(r.UnlockedAt),
            Unlocks = r.Unlocks,
            Fills = r.Fills,
            Filling = r.Fill is not null,
            LastFill = At(r.LastFill),
            EmptySince = At(r.EmptySince),
            RefillDue = r.Due > 0 ? At(r.Due) : r.Force || (r.Fills == 0 && r.Policy.HasLoot) ? At(world.Now) : null,
        };
    }

    private string Describe(Live live) => $"chest {live.Chest}";

    private static string Summary(LootChestRecord.PolicyData p)
    {
        var loot = p.Table is { } t ? $"table {t}" : p.Entries is { Count: > 0 } e ? $"{e.Count} entr{(e.Count == 1 ? "y" : "ies")}" : "no loot";
        var refill = p.Refill > 0 ? $", refills {p.Refill} s after empty" : "";
        var lk = p.Lock is { } l ? $", lock {l.Amount} x 0x{l.Item:x8}{(l.Repeating ? " (again every refill)" : "")}" : "";
        return loot + refill + lk;
    }

    private static LootChestResult Ok(EntityId chest) => new(chest, LootChestStatus.Ok, null);

    private static LootChestResult Refuse(EntityId chest, LootChestStatus status, string why) => new(chest, status, why);

    /// <summary>The policy as kept, or an <see cref="ArgumentException"/> naming the field out of range.</summary>
    internal LootChestRecord.PolicyData Validate(LootChestPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        static ArgumentException Bad(string field, string why) => new($"LootChestPolicy.{field}: {why}", "policy");
        var hasEntries = policy.Entries is { Count: > 0 };
        if (hasEntries && !string.IsNullOrWhiteSpace(policy.Table)) throw Bad("Table", "a policy takes Entries or a Table, not both");
        if (policy.Entries is { } entries)
        {
            for (var i = 0; i < entries.Count; i++)
            {
                var e = entries[i] ?? throw Bad($"Entries[{i}]", "an entry that is null");
                var f = $"Entries[{i}]";
                if (e.Item.IsNone) throw Bad($"{f}.Item", "no item");
                if (!world.ItemKnown(e.Item)) throw Bad($"{f}.Item", RunningGame.NoNamed("item", e.Item.ToString()));  // b-332
                var max = e.CountMax ?? e.CountMin;
                if (e.CountMin is < 1 or > MaxCount) throw Bad($"{f}.CountMin", $"{e.CountMin} is outside 1..{MaxCount}");
                if (max < e.CountMin || max > MaxCount) throw Bad($"{f}.CountMax", $"{max} is outside {e.CountMin}..{MaxCount}");
                if (!double.IsFinite(e.Chance) || e.Chance is < 0 or > 1) throw Bad($"{f}.Chance", $"{e.Chance} is outside 0..1");
                if (!double.IsFinite(e.Weight) || e.Weight < 0) throw Bad($"{f}.Weight", $"{e.Weight} is less than 0");
            }
            if (hasEntries && policy.Pick == LootPick.One && entries.All(e => e.Weight <= 0)) throw Bad("Entries", "Pick One chooses by weight, and every weight is 0");
        }
        if (policy.Table is { } table && !string.IsNullOrWhiteSpace(table))
        {
            var parts = table.Trim().Split(':');
            if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0) throw Bad("Table", $"\"{table}\" is not \"mod:name\"");
        }
        if (policy.Rolls < 1) throw Bad("Rolls", "must be at least 1");
        if (!Enum.IsDefined(policy.Pick)) throw Bad("Pick", $"{(int)policy.Pick} is not Each or One");
        if (policy.Slots < 0) throw Bad("Slots", "must be nonnegative");
        if (policy.MaxRarity is { } rarity && !Enum.IsDefined(rarity)) throw Bad("MaxRarity", $"{(int)rarity} is no rarity");
        if (policy.GearLevel is < 0 or > MaxLevel) throw Bad("GearLevel", $"{policy.GearLevel} is outside 0..{MaxLevel}");
        if (policy.RefillSeconds < 0) throw Bad("RefillSeconds", "must be nonnegative");
        if (policy.Lock is { } lk)
        {
            if (lk.Item.IsNone) throw Bad("Lock.Item", "no item");
            if (!world.ItemKnown(lk.Item)) throw Bad("Lock.Item", RunningGame.NoNamed("item", lk.Item.ToString()));
            if (lk.Amount is < 1 or > MaxCount) throw Bad("Lock.Amount", $"{lk.Amount} is outside 1..{MaxCount}");
            if (!Enum.IsDefined(lk.Mode)) throw Bad("Lock.Mode", $"{(int)lk.Mode} is not OneShot or Repeating");
        }
        return LootChestRecord.FromPolicy(policy);
    }
}

/// <summary>A policy's roll, by Kiln's loot table plans (<see cref="LootPlan"/>: the same rolls, picks, chances and weights
/// as a loot table block), resolved to the game's items.</summary>
internal static class LootChestRolls
{
    /// <summary>The plan of a policy's own entries (their items by id).</summary>
    internal static LootPlan EntriesPlan(LootChestRecord.PolicyData p) => new()
    {
        Label = "loot chest",
        Entries = (p.Entries ?? []).Select(e => new LootPlan.Entry(e.Item.ToString(CultureInfo.InvariantCulture), e.Min, e.Max, e.Chance, e.Weight)).ToList(),
        Rolls = p.Rolls,
        Pick = p.PickOne ? LootPick.One : LootPick.Each,
    };

    /// <summary>One roll of the policy; null with <paramref name="why"/> when it cannot roll now (its table is not loaded, an
    /// item is not in the game).</summary>
    internal static IReadOnlyList<LootChestRolled>? Roll(LootChestRecord.PolicyData p, Random random, Func<string, LootPlan?> table,
        Func<ItemId, ItemInfo?> byId, Func<string, ItemInfo?> byName, out string? why)
    {
        why = null;
        IReadOnlyList<LootStack> stacks;
        var ids = p.Entries is { Count: > 0 };
        if (ids) stacks = EntriesPlan(p).Roll(random);
        else if (p.Table is { Length: > 0 } name)
        {
            if (table(name) is not { } plan)
            {
                why = $"no loaded mod has the loot table {name}";
                return null;
            }
            stacks = plan.Roll(random);
        }
        else
        {
            why = "the policy names no loot";
            return null;
        }
        var list = new List<LootChestRolled>(stacks.Count);
        foreach (var s in stacks)
        {
            var info = ids
                ? uint.TryParse(s.Item, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? byId(new ItemId(v)) : null
                : byName(s.Item);
            if (info is null)
            {
                // b-332: an entry's item as the policy gave it (0x... ids), a table's by name
                why = RunningGame.NoNamed("item", ids && uint.TryParse(s.Item, NumberStyles.None, CultureInfo.InvariantCulture, out var raw) ? new ItemId(raw).ToString() : s.Item);
                return null;
            }
            list.Add(new LootChestRolled(info.Id, info.Name, s.Count, info.IsGear));
        }
        return list;
    }
}
