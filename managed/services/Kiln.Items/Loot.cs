// SPDX-License-Identifier: MIT
// Loot (1.0, kiln.items): what a player's automatic collecting leaves, what was left and why, and what taking a thing
// teaches. The game's loot pass runs on job workers and cannot ask C#, so a filter is data the native side holds.
// The methods of leaving things and of the knowledge read are Greeneye0's Auto Loot's (MIT, Copyright (c) 2026
// Greeneye0).
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>Where loot is taken from. Since 1.0.0.</summary>
[Flags]
public enum LootSources
{
    /// <summary>Items lying loose in the world.</summary>
    Ground = 1,
    /// <summary>Corpses of creatures.</summary>
    Corpses = 2,
    /// <summary>Chests and other lootable containers.</summary>
    Chests = 4,
    /// <summary>Plants. The game hands out all a plant gives or nothing, so a filter leaves one only when it leaves
    /// everything the plant gives.</summary>
    Plants = 8,
    /// <summary>All of them.</summary>
    All = Ground | Corpses | Chests | Plants,
}

/// <summary>Which things a rule looks at by whether a quest, a collection or the map notes their taking. Since 1.0.0.</summary>
public enum LootCounted
{
    /// <summary>Every thing.</summary>
    Any = 0,
    /// <summary>Only things whose taking a quest, a collection or the map notes (see <see cref="Loot.KnowledgeOf"/>).</summary>
    Only = 1,
    /// <summary>Only things nothing notes.</summary>
    Never = 2,
}

/// <summary>Why a thing was left. Since 1.0.0.</summary>
public enum LootLeftReason
{
    /// <summary>A rule says to leave it.</summary>
    Filter = 1,
    /// <summary>The player carries as many as a rule's <see cref="LootRule.TakeUpTo"/> says.</summary>
    Limit = 2,
    /// <summary>A rule leaves what a quest or a collection counts.</summary>
    Counted = 3,
}

/// <summary>One rule of a loot filter: which things it matches, and what happens to them. A thing matches when it matches
/// every list given (an empty list matches everything); within a list one entry is enough. Since 1.0.0.</summary>
public sealed record LootRule
{
    /// <summary>These items only. Empty: any item.</summary>
    public IReadOnlyList<ItemId> Items { get; init; } = [];
    /// <summary>Never these items, whatever else the rule says. A rule with nothing but this matches everything else
    /// (<see cref="LeaveAllBut"/>). Empty: none.</summary>
    public IReadOnlyList<ItemId> ExceptItems { get; init; } = [];
    /// <summary>These categories only. Empty: any.</summary>
    public IReadOnlyList<ItemCategory> Categories { get; init; } = [];
    /// <summary>These rarities only: the rarity of the piece offered, which may differ from the item's usual one.
    /// Empty: any.</summary>
    public IReadOnlyList<ItemRarity> Rarities { get; init; } = [];
    /// <summary>Above 0: gear of a lower level than this only, by the level of the piece offered. What has no level (wood, a
    /// potion) does not match. 0: any thing.</summary>
    public int BelowLevel { get; init; }
    /// <summary>Things of these loot nodes only (the ids of the game's scene loot nodes). Empty: any.</summary>
    public IReadOnlyList<uint> LootNodes { get; init; } = [];
    /// <summary>Where the rule applies: <see cref="LootSources.All"/> unless said.</summary>
    public LootSources Sources { get; init; } = LootSources.All;
    /// <summary>Whether the rule looks at what quests and collections count.</summary>
    public LootCounted Counted { get; init; } = LootCounted.Any;
    /// <summary>0: leave matching things. Above 0: take a matching thing only while the player carries fewer than this many
    /// of the item. Whole stacks: a stack is taken or left, never split.</summary>
    public int TakeUpTo { get; init; }

    /// <summary>A rule that leaves these items; with no item, one that leaves everything its other fields match.</summary>
    public static LootRule Leave(params ItemId[] items) => new() { Items = items };

    /// <summary>A rule that leaves everything except these items.</summary>
    public static LootRule LeaveAllBut(params ItemId[] items) => new() { ExceptItems = items };

    /// <summary>A rule that takes these items only while the player carries fewer than <paramref name="count"/>.</summary>
    public static LootRule UpTo(int count, params ItemId[] items) => new() { Items = items, TakeUpTo = count };
}

/// <summary>A loot filter that is set. Dispose it to take it away; it goes by itself when the mod unloads. A filter for one
/// player also goes when the server world closes. Since 1.0.0.</summary>
public sealed class LootFilter : IDisposable
{
    internal LootFilter(IReadOnlyList<LootRule> rules, EntityId player, ulong handle, ModContext? mod, ulong owner)
    {
        Rules = rules;
        Player = player;
        Handle = handle;
        Mod = mod;
        Owner = owner;
    }

    /// <summary>The rules, as they were when the filter was set.</summary>
    public IReadOnlyList<LootRule> Rules { get; }
    /// <summary>Whose loot it filters; <see cref="EntityId.None"/> for every player's.</summary>
    public EntityId Player { get; }
    internal ulong Handle { get; }
    internal ModContext? Mod { get; }
    internal ulong Owner { get; }
    internal bool Gone { get; set; }
    /// <summary>It was set with no mod on the thread (the rest of an await), so it may be taken away from the same place.</summary>
    internal bool SetOffMod { get; set; }
    internal Action? Detach { get; set; }

    /// <summary>Takes the filter away. The mod that set it does this, on the tick thread; another mod's call throws.</summary>
    /// <exception cref="InvalidOperationException">Another mod set this filter, or the call is not on the tick thread.</exception>
    [ServerOnly, TickThreadOnly]
    public void Dispose() => Loot.Remove(this, fromOwner: true);
}

/// <summary>One filter in force, of any mod. Since 1.0.0.</summary>
/// <param name="Player">Whose loot it filters; <see cref="EntityId.None"/> for every player's.</param>
/// <param name="ModId">Whose it is; "kiln" when no loaded mod's.</param>
/// <param name="Rules">Its rules.</param>
public sealed record LootFilterInfo(EntityId Player, string ModId, IReadOnlyList<LootRule> Rules);

/// <summary>Something a filter left for a player. Since 1.0.0.</summary>
/// <param name="Item">The item left.</param>
/// <param name="Source">Where it was.</param>
/// <param name="Reason">Why.</param>
/// <param name="ModId">The mod whose filter left it; null when that filter is gone by now.</param>
/// <param name="Rule">The rule that left it; null when its filter is gone by now.</param>
/// <param name="Millis">When it was last left, in milliseconds since the computer started (<see cref="Environment.TickCount64"/>).</param>
public sealed record LootLeft(ItemId Item, LootSources Source, LootLeftReason Reason, string? ModId, LootRule? Rule, long Millis)
{
    /// <summary>The item's name for players, as <see cref="ItemInfo.DisplayName"/> gives it. Never null or empty.</summary>
    public string DisplayName => ItemNames.Of(Item).Name;
}

/// <summary>One thing the game notes for whoever takes something: a quest step, a piece of a collection, a map piece.
/// Since 1.0.0.</summary>
/// <param name="Id">The knowledge id.</param>
/// <param name="Type">The knowledge's type, as Kiln.Quests' <c>KnowledgeType</c> numbers it.</param>
/// <param name="Value">The value the game would set.</param>
public sealed record LootKnowledge(uint Id, byte Type, uint Value);

/// <summary>What players collect: a filter for what automatic collecting leaves (the game's pickup of loose items and, with
/// <c>PlayerRules.LootReach</c>, Kiln's collecting of corpses, chests and plants), what was left and why, and what taking a
/// thing teaches. Since 1.0.0.</summary>
/// <remarks>
/// A filter never takes anything away from a player and never removes anything from the world: what it leaves stays on the
/// ground or in the corpse or chest, and the player can take it by hand (the E key, or opening the container). Several
/// filters stack: a rule that leaves wins over a rule that takes up to an amount, and the smallest amount wins.
/// <para>A chest whose contents are rolled when it is opened may not hold its quest item for the first 500 ms after the
/// game accepted the opening. Kiln's own collecting waits for that; a mod that empties chests itself should too.</para>
/// </remarks>
/// <example><code>
/// // Leave stone and wood once a player carries a stack of them, and never pick up fish.
/// Loot.SetFilter(
/// [
///     LootRule.UpTo(100, stone, wood),
///     new LootRule { Categories = [ItemCategory.AnimalFood] },
/// ]);
/// </code></example>
public static unsafe class Loot
{
    internal const string FilterCapability = "items.loot.filter";
    internal const string ReachCapability = "items.loot.reach";
    internal const string InstantCapability = "items.loot.instant";
    internal const string KnowledgeCapability = "items.loot.knowledge";

    /// <summary>The most filters Kiln holds at once, of all mods together.</summary>
    public const int MaxFilters = 64;

    private static readonly object Gate = new();
    private static readonly Dictionary<ulong, LootFilter> Filtering = new();
    private static readonly List<(ulong Ticket, TaskCompletionSource<IReadOnlyList<LootKnowledge>?> Done)> Asking = new();
    private static IDisposable? _askTick;

    /// <summary>The table (tests set it). Null: kiln.items has no loot functions here.</summary>
    internal static ILootTable? Table;
    private static bool _looked;
    /// <summary>Whether a capability row is on (tests set it).</summary>
    internal static Func<string, bool> CapabilityOn = name => Capabilities.Is(name);
    /// <summary>How the knowledge reads get their tick (tests set it).</summary>
    internal static Func<string, Action<ulong>, IDisposable?> AddTick = (name, step) => ServiceTickAccess.Add(name, step);

    /// <summary>True when filters work here: capability <c>items.loot.filter</c> (<see cref="Capabilities.Why"/> says why
    /// not). Read live: false before the game's type data is loaded.</summary>
    public static bool FiltersAvailable => CapabilityOn(FilterCapability) && Current is { } t &&
        (t.Status() & (ItemLootNative.CanFilterGround | ItemLootNative.CanFilterContainers)) != 0;

    /// <summary>Sets a filter for what a player's (or every player's) automatic collecting leaves. It is the calling mod's,
    /// stacks with every other filter and stays until disposed or the mod unloads.</summary>
    /// <param name="rules">At least one rule.</param>
    /// <param name="player">Only this player's loot; none: every player's.</param>
    /// <exception cref="ArgumentException">No rule, a rule with no source or an unknown category, rarity or source, a
    /// negative <see cref="LootRule.TakeUpTo"/> or <see cref="LootRule.BelowLevel"/>, or <see cref="ItemId.None"/> among the
    /// items.</exception>
    /// <exception cref="KilnUnavailableException"><c>items.loot.filter</c> is off here, or <see cref="MaxFilters"/> filters
    /// are set.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(FilterCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static LootFilter SetFilter(IReadOnlyList<LootRule> rules, EntityId player = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (!ModContext.TryCallerOrRetired("Loot.SetFilter", Assembly.GetCallingAssembly(), out var mod))
            return new LootFilter(rules, player, 0, null, 0) { Gone = true };  // a gone mod's late call: nothing is set
        Services.RequireTickThread("Loot.SetFilter");
        if (mod is { Alive: false }) throw new InvalidOperationException("the mod is unloading");
        var own = Checked(rules);
        var table = Require("Loot.SetFilter", FilterCapability);
        if (mod is not null && ModContext.LateCall("Loot.SetFilter", mod))
            return new LootFilter(own, player, 0, null, 0) { Gone = true };  // the retired instance's own call
        var owner = mod?.Owner ?? 0;
        var rc = table.FilterAdd(owner, player.Value, own, out var handle);
        if (rc == ItemsNative.InvalidArgument) throw new ArgumentException("kiln.items refused the filter (see kiln.log)", nameof(rules));
        if (rc != ItemsNative.Ok)
            throw ServiceCaps.Unavailable(FilterCapability, $"Loot.SetFilter: kiln.items cannot filter loot here, or {MaxFilters} filters are set ({rc})");
        var set = new LootFilter(own, player, handle, mod, owner);
        if (ModContext.FiledAsKilns(mod)) set.SetOffMod = true;
        lock (Gate)
        {
            Filtering[handle] = set;
            FilterChanges++;
        }
        if (player != EntityId.None) WatchWorld();
        if (mod != null)
        {
            Action retire = () => Remove(set, fromOwner: false);
            if (mod.TryOnRetiring(retire)) set.Detach = () => mod.Retiring -= retire;
            else Remove(set, fromOwner: false);  // it unloaded meanwhile
        }
        return set;
    }

    /// <summary>Every filter in force, of every mod. Any thread.</summary>
    [ServerOnly, AnyThread]
    public static IReadOnlyList<LootFilterInfo> Filters()
    {
        var mods = new ItemsReceived.ModNames();
        lock (Gate)
            return Filtering.Values.OrderBy(f => f.Handle).Select(f => new LootFilterInfo(f.Player, mods.Of(f.Owner), f.Rules)).ToArray();
    }

    /// <summary>What filters left of a player's loot lately, newest last, one entry per item, source and reason, at most 32.
    /// Any thread.</summary>
    /// <exception cref="KilnUnavailableException">kiln.items has no loot functions here (another side, or an older Kiln).</exception>
    [ServerOnly, AnyThread]
    public static IReadOnlyList<LootLeft> LeftOf(EntityId player)
    {
        var table = Current ?? throw ServiceCaps.Unavailable(FilterCapability, "Loot.LeftOf: this Kiln has no loot functions here");
        Span<ItemLootNative.Left> rows = stackalloc ItemLootNative.Left[ItemLootNative.LeftKept];
        var n = (int)Math.Min(table.LeftOf(player.Value, rows), (uint)rows.Length);
        if (n == 0) return [];
        var mods = new ItemsReceived.ModNames();
        var result = new LootLeft[n];
        lock (Gate)
        {
            for (var i = 0; i < n; i++)
            {
                var row = rows[i];
                Filtering.TryGetValue(row.Filter, out var filter);
                result[i] = new LootLeft(new ItemId(row.Item), (LootSources)row.Source, (LootLeftReason)row.Why,
                    filter is null ? null : mods.Of(filter.Owner),
                    filter is not null && row.Rule < filter.Rules.Count ? filter.Rules[(int)row.Rule] : null, (long)row.Step);
            }
        }
        return result;
    }

    /// <summary>What the game would note for <paramref name="player"/> for taking <paramref name="entity"/> (a loose item,
    /// a corpse, a chest, a plant): quest steps, collections and map pieces. The game answers it on the player's own loot
    /// pass, so the task completes on the tick thread a step or two later. Null when the player ran no pass within 5 seconds
    /// (not in the world, or dead). An empty list: nothing is noted.</summary>
    /// <exception cref="KilnUnavailableException"><c>items.loot.knowledge</c> is off here, or too many reads are waiting.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(KnowledgeCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<IReadOnlyList<LootKnowledge>?> KnowledgeOf(EntityId entity, EntityId player)
    {
        if (!ModContext.TryCallerOrRetired("Loot.KnowledgeOf", Assembly.GetCallingAssembly(), out var mod))
            return Task.FromResult<IReadOnlyList<LootKnowledge>?>(null);
        Services.RequireTickThread("Loot.KnowledgeOf");
        if (entity == EntityId.None) throw new ArgumentException("no entity", nameof(entity));
        if (player == EntityId.None) throw new ArgumentException("no player", nameof(player));
        if (mod is not null && ModContext.LateCall("Loot.KnowledgeOf", mod)) return Task.FromResult<IReadOnlyList<LootKnowledge>?>(null);
        return Ask(mod?.Owner ?? 0, entity, player);
    }

    internal static Task<IReadOnlyList<LootKnowledge>?> Ask(ulong owner, EntityId entity, EntityId player)
    {
        var table = Require("Loot.KnowledgeOf", KnowledgeCapability);
        var rc = table.KnowledgeAsk(owner, player.Value, entity.Value, out var ticket);
        if (rc == ItemsNative.InvalidArgument) throw new ArgumentException($"{entity} or {player} is not an entity kiln.items can read");
        if (rc != ItemsNative.Ok)
            throw ServiceCaps.Unavailable(KnowledgeCapability, $"Loot.KnowledgeOf: kiln.items cannot read it here, or too many reads are waiting ({rc})");
        var done = new TaskCompletionSource<IReadOnlyList<LootKnowledge>?>();
        lock (Gate)
        {
            Asking.Add((ticket, done));
            _askTick ??= AddTick("kiln.items loot knowledge", _ => AnswerAsks());
        }
        return done.Task;
    }

    private static void AnswerAsks()
    {
        List<(TaskCompletionSource<IReadOnlyList<LootKnowledge>?> Done, IReadOnlyList<LootKnowledge>? Answer)>? answered = null;
        lock (Gate)
        {
            Span<ItemLootNative.Knowledge> rows = stackalloc ItemLootNative.Knowledge[ItemLootNative.KnowledgeRoom];
            for (var i = Asking.Count - 1; i >= 0; i--)
            {
                var (ticket, done) = Asking[i];
                var rc = Current!.KnowledgeTake(ticket, rows, out var count);
                if (rc == ItemsNative.Ok && count == ItemLootNative.Pending) continue;
                IReadOnlyList<LootKnowledge>? answer = null;
                if (rc == ItemsNative.Ok)
                {
                    var list = new LootKnowledge[Math.Min(count, (uint)rows.Length)];
                    for (var k = 0; k < list.Length; k++) list[k] = new LootKnowledge(rows[k].Id, (byte)rows[k].Type, rows[k].Value);
                    answer = list;
                }
                Asking.RemoveAt(i);
                (answered ??= []).Add((done, answer));
            }
            if (Asking.Count == 0)
            {
                _askTick?.Dispose();
                _askTick = null;
            }
        }
        if (answered is null) return;
        for (var i = answered.Count - 1; i >= 0; i--) answered[i].Done.TrySetResult(answered[i].Answer);  // oldest first
    }

    private static bool _watchingWorld;

    // A player's filter names an entity of this world: it goes with the world (the native side drops its copy too).
    private static void WatchWorld()
    {
        if (_watchingWorld) return;
        _watchingWorld = true;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's own subscription, not the mod's whose filter started it
        try
        {
            Events.On<ServerStoppingEvent>(static _ => WorldClosed(), EventPriority.Lowest);
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    internal static void Remove(LootFilter filter, bool fromOwner)
    {
        if (fromOwner)
        {
            if (!ModContext.TryCaller("LootFilter.Dispose", out var caller)) return;  // late: the revoke took the filter
            Services.RequireTickThread("LootFilter.Dispose");
            if (!ReferenceEquals(caller, filter.Mod) && !(caller is null && filter.SetOffMod))
                throw new InvalidOperationException("this loot filter is another mod's: the mod that set it takes it away");
        }
        if (filter.Gone) return;
        filter.Gone = true;
        filter.Detach?.Invoke();
        lock (Gate)
        {
            Filtering.Remove(filter.Handle);
            FilterChanges++;
        }
        Current?.FilterEnd(filter.Owner, filter.Handle);  // not found: the native side took it when the owner or the world went
    }

    // A copy of the rules (so a list the mod changes later does not change what Filters() says), checked.
    private static LootRule[] Checked(IReadOnlyList<LootRule> rules)
    {
        if (rules.Count == 0) throw new ArgumentException("a filter has at least one rule", nameof(rules));
        var copy = new LootRule[rules.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            var r = rules[i] ?? throw new ArgumentException($"rule {i} is null", nameof(rules));
            if (r.Sources == 0 || (r.Sources & ~LootSources.All) != 0)
                throw new ArgumentException($"rule {i}: its sources are one or more of LootSources, not {(int)r.Sources}", nameof(rules));
            if (r.Counted is < LootCounted.Any or > LootCounted.Never)
                throw new ArgumentException($"rule {i}: unknown Counted {(int)r.Counted}", nameof(rules));
            if (r.TakeUpTo < 0) throw new ArgumentException($"rule {i}: TakeUpTo is 0 or more, not {r.TakeUpTo}", nameof(rules));
            if (r.BelowLevel < 0) throw new ArgumentException($"rule {i}: BelowLevel is 0 or more, not {r.BelowLevel}", nameof(rules));
            if (r.Items.Contains(ItemId.None) || r.ExceptItems.Contains(ItemId.None)) throw new ArgumentException($"rule {i}: ItemId.None is no item", nameof(rules));
            if (r.Categories.Any(c => !Enum.IsDefined(c))) throw new ArgumentException($"rule {i}: unknown item category", nameof(rules));
            if (r.Rarities.Any(x => !Enum.IsDefined(x))) throw new ArgumentException($"rule {i}: unknown rarity", nameof(rules));
            copy[i] = r with
            {
                Items = r.Items.ToArray(), ExceptItems = r.ExceptItems.ToArray(), Categories = r.Categories.ToArray(),
                Rarities = r.Rarities.ToArray(), LootNodes = r.LootNodes.ToArray(),
            };
        }
        return copy;
    }

    // ---- what Kiln.Rules uses (PlayerRules.LootReach and InstantPickup, and its own collecting) ----

    /// <summary>One player's reach (metres, 0: the game's) and instant pickup; all zero and false clears them.</summary>
    internal static bool SetPlayer(EntityId player, float loose, float corpses, float chests, float plants, bool instant) =>
        Current is { } t && t.PlayerSet(0, player.Value, loose, corpses, chests, plants, instant) == ItemsNative.Ok;

    /// <summary>True while any filter is set (Kiln's collector asks what is wanted only then).</summary>
    internal static bool HasFilters
    {
        get { lock (Gate) return Filtering.Count > 0; }
    }

    /// <summary>Goes up when a filter is set or taken away.</summary>
    internal static ulong FilterChanges { get; private set; }

    /// <summary>Whether the filters leave the player anything in this container; true when it holds nothing that can be judged
    /// (it is not filled yet). With <paramref name="take"/> the player's next loot of it, within half a second, takes only what
    /// they let through. A plant holds nothing and gives all or nothing: <paramref name="yield"/> names what it gives.</summary>
    internal static bool Wants(EntityId container, EntityId player, LootSources source, bool take, uint[]? yield = null) =>
        Current is not { } t || t.JudgeContainer(0, container.Value, player.Value, (uint)source, take, yield, out var wanted, out var left) != ItemsNative.Ok ||
        wanted > 0 || left == 0;

    /// <summary>True when a rule in force leaves everything this player could get from the source, whatever it is.</summary>
    internal static bool LeavesAll(EntityId player, LootSources source)
    {
        lock (Gate)
            return Filtering.Values.Any(f => (f.Player == EntityId.None || f.Player == player) && f.Rules.Any(r => (r.Sources & source) != 0 &&
                r is { TakeUpTo: 0, BelowLevel: 0, Counted: LootCounted.Any, Items.Count: 0, ExceptItems.Count: 0, Categories.Count: 0, Rarities.Count: 0, LootNodes.Count: 0 }));
    }

    /// <summary>Drops the player filters of a world that went (the native side dropped them with the world).</summary>
    internal static void WorldClosed()
    {
        LootFilter[] gone;
        lock (Gate) gone = Filtering.Values.Where(f => f.Player != EntityId.None).ToArray();
        foreach (var f in gone) Remove(f, fromOwner: false);
    }

    internal static ILootTable? Current
    {
        get
        {
            if (Table != null || _looked) return Table;
            var t = Services.Get<ItemsNative.Table>(ItemsNative.Service, ItemsNative.Version);
            if (t == null) return null;  // not loaded yet: asked again
            _looked = true;
            var loot = ItemLootNative.Get(t);
            if (loot != null) Table = new NativeLootTable(loot);
            return Table;
        }
    }

    private static ILootTable Require(string api, string capability)
    {
        if (!CapabilityOn(capability) || Current is not { } table)
            throw ServiceCaps.Unavailable(capability, $"{api}: not available here");
        return table;
    }

    /// <summary>Forgets every filter and waiting read (tests).</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            Filtering.Clear();
            Asking.Clear();
            _askTick?.Dispose();
            _askTick = null;
        }
        Table = null;
        _looked = false;
        _watchingWorld = false;
    }
}

/// <summary>The loot members of the kiln.items table, so tests can stand in for them.</summary>
internal interface ILootTable
{
    uint Status();
    int FilterAdd(ulong owner, uint player, IReadOnlyList<LootRule> rules, out ulong handle);
    int FilterEnd(ulong owner, ulong handle);
    int PlayerSet(ulong owner, uint player, float loose, float corpses, float chests, float plants, bool instant);
    uint LeftOf(uint player, Span<ItemLootNative.Left> rows);
    int JudgeContainer(ulong owner, uint container, uint player, uint source, bool take, ReadOnlySpan<uint> yield, out uint wanted, out uint left);
    int KnowledgeAsk(ulong owner, uint player, uint entity, out ulong ticket);
    int KnowledgeTake(ulong ticket, Span<ItemLootNative.Knowledge> rows, out uint count);
}

internal sealed unsafe class NativeLootTable(ItemLootNative.Table* table) : ILootTable
{
    private readonly ItemLootNative.Table* _t = table;

    public uint Status() => _t->Status();

    public int FilterAdd(ulong owner, uint player, IReadOnlyList<LootRule> rules, out ulong handle)
    {
        var ids = 0;
        foreach (var r in rules) ids += r.Items.Count + r.LootNodes.Count + r.ExceptItems.Count;
        var listed = new uint[Math.Max(ids, 1)];
        var native = new ItemLootNative.Rule[rules.Count];
        ulong h = 0;
        fixed (uint* list = listed)
        {
            var at = 0;
            for (var i = 0; i < native.Length; i++)
            {
                var r = rules[i];
                uint categories = 0, rarities = 0;
                foreach (var c in r.Categories) categories |= 1u << (int)c;
                foreach (var x in r.Rarities) rarities |= 1u << (int)x;
                native[i] = new ItemLootNative.Rule
                {
                    Size = (uint)sizeof(ItemLootNative.Rule), Sources = (uint)r.Sources, Categories = categories, Rarities = rarities,
                    Counted = (uint)r.Counted, TakeUpTo = (uint)r.TakeUpTo, ItemCount = (uint)r.Items.Count, NodeCount = (uint)r.LootNodes.Count,
                    ExceptCount = (uint)r.ExceptItems.Count, BelowLevel = (uint)r.BelowLevel, Items = list + at,
                };
                foreach (var item in r.Items) list[at++] = item.Value;
                native[i].Nodes = list + at;
                foreach (var node in r.LootNodes) list[at++] = node;
                native[i].Except = list + at;
                foreach (var item in r.ExceptItems) list[at++] = item.Value;
            }
            fixed (ItemLootNative.Rule* first = native)
            {
                var rc = _t->FilterAdd(owner, player, first, (uint)native.Length, &h);
                handle = h;
                return rc;
            }
        }
    }

    public int FilterEnd(ulong owner, ulong handle) => _t->FilterEnd(owner, handle);

    public int PlayerSet(ulong owner, uint player, float loose, float corpses, float chests, float plants, bool instant)
    {
        var s = new ItemLootNative.Player
        {
            Size = (uint)sizeof(ItemLootNative.Player), Instant = instant ? 1u : 0u,
            Loose = loose, Corpses = corpses, Chests = chests, Plants = plants,
        };
        return _t->PlayerSet(owner, player, &s);
    }

    public uint LeftOf(uint player, Span<ItemLootNative.Left> rows)
    {
        fixed (ItemLootNative.Left* r = rows) return _t->LeftOf(player, r, (uint)rows.Length);
    }

    public int JudgeContainer(ulong owner, uint container, uint player, uint source, bool take, ReadOnlySpan<uint> yield, out uint wanted, out uint left)
    {
        uint w = 0, l = 0;
        fixed (uint* items = yield)
        {
            var rc = _t->JudgeContainer(owner, container, player, source, take ? 1u : 0u, items, (uint)yield.Length, &w, &l);
            (wanted, left) = (w, l);
            return rc;
        }
    }

    public int KnowledgeAsk(ulong owner, uint player, uint entity, out ulong ticket)
    {
        ulong t = 0;
        var rc = _t->KnowledgeAsk(owner, player, entity, &t);
        ticket = t;
        return rc;
    }

    public int KnowledgeTake(ulong ticket, Span<ItemLootNative.Knowledge> rows, out uint count)
    {
        uint n = 0;
        fixed (ItemLootNative.Knowledge* r = rows)
        {
            var rc = _t->KnowledgeTake(ticket, r, (uint)rows.Length, &n);
            count = n;
            return rc;
        }
    }
}
