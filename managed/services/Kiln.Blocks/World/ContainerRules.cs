// SPDX-License-Identifier: MIT
// What containers are set to (since 1.0), one entry point for every kind of container: a ContainerBlock's template, one placed
// container of any kind (Containers), and a piece of the game's furniture that got storage. Everything about a placed one is
// asked and set by its ENTITY, never by its template or its block.
//
// Which setting counts, for each value on its own: the newest one kept with the container, then the one its block gave this
// entity (Put with keep: false), then its template's.
//
// Kept: kiln.saves' entity data (scope kiln:containers), as loot chests' policies: a container is known again by its template
// and place, its record goes with it when it is picked up or destroyed, and waits while it cannot be matched. The record is JSON
// { "<mod>": { "accepts": { "is", "seq" }, "stock": .., "deposit": .., "item" } }; a mod's part counts while that mod is loaded,
// and of two mods' values the one with the higher seq (set later). "item" is the item that placed the
// container (UsedItem): a piece of furniture whose storage is a box of the game's in the save can stand there under another
// template than the one its record names, and is then found by place and item (Adopt).
//
// Filters: an ItemSelector is worked out off the tick thread (ItemSelectors) and handed to kiln-items as a list of items; it is
// worked out again when the game's item list changes. Until it is there the container takes everything.
//
// Crafting stock and area deposits: kiln-items applies them to each base's own list (basestock.cpp), before the kind's.
//
// Nothing runs before the first setting: no tick, no search. Server side only.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>The game as ContainerRules sees it.</summary>
internal interface IContainerWorld
{
    /// <summary>The server's world runs in this process.</summary>
    bool Running { get; }
    bool ModLoaded(string mod);
    /// <summary>Null: a container; else why it is none.</summary>
    string? NoContainer(EntityId entity);
    bool Exists(EntityId entity);
    uint Incarnation(EntityId entity);
    WorldPosition? Position(EntityId entity);
    Guid? Template(EntityId entity);
    /// <summary>It stands in a base; null: not known now.</summary>
    bool? InBase(EntityId entity);
    /// <summary>Its base counts it as crafting stock now.</summary>
    bool InStock(EntityId entity);
    /// <summary>The item that placed it; 0 for none.</summary>
    uint PlacedBy(EntityId entity);
    /// <summary>The unique container placed by this item within one centimetre, or none.</summary>
    EntityId At(uint item, WorldPosition place);
    /// <summary>Changes when the game's item list does.</summary>
    object? ItemList { get; }
    Task<ItemSelectorItems> Resolve(ItemSelector selector);
    /// <summary>A container of this template takes another's place here: it comes with that one's items, not with a first fill.</summary>
    void WillStand(Guid template, WorldPosition at);
    void Tell(EntityId player, Func<string?, string> text);
    void Post(KilnEvent e);
    void Log(LogLevel level, string text);
}

internal static class ContainerRules
{
    internal const string Scope = "kiln:containers", Key = "rules";
    private const int CheckEvery = 60, AdoptLooks = 30;  // about once a second; the first half minute of a world

    /// <summary>One value and when it was set.</summary>
    internal sealed record Value<T>(T Is, long Seq);

    /// <summary>One owner's settings of one placed container.</summary>
    internal sealed record Rule(string Mod, bool Keep)
    {
        public Value<ItemSelector>? Accepts { get; init; }
        public Value<bool>? Stock { get; init; }
        public Value<bool>? Deposit { get; init; }
        public bool Empty => Accepts is null && Stock is null && Deposit is null;
    }

    private sealed record Kind(string Mod, string Block, ItemSelector Accepts);

    /// <summary>A selector's items: worked out once for all who use it.</summary>
    private sealed class Sel
    {
        public Task<ItemSelectorItems>? Task;
        public uint[]? Items;
        public object? List;
        public ulong RetryAt;
        public bool Told;
    }

    private static readonly object Gate = new();  // Kinds: a mod's blocks compile off the tick thread
    private static readonly Dictionary<Guid, Kind> Kinds = [];
    private static readonly HashSet<string> Unloaded = [];
    private static readonly Dictionary<uint, List<Rule>> Placed = [];
    private static readonly Dictionary<uint, uint> Lives = [];
    private static readonly Dictionary<ItemSelector, Sel> Selectors = [];
    private static readonly Dictionary<Guid, uint[]> KindsSet = [];
    private static readonly Dictionary<uint, uint[]> PlacedSet = [];
    private static readonly Dictionary<uint, (bool? Stock, bool? Deposit)> StockSet = [];
    private static IDisposable? _tick;
    private static bool _booted, _running, _offTold, _stockTold;
    private static volatile bool _dirty;
    private static int _adoptLooks;
    private static long _seq;

    internal static IContainerWorld World = new ContainerGame();
    internal static IContainerFilters Filters = new ContainersNative();
    internal static IContainerStock Stock = new ContainersNative();

    internal static bool FiltersAvailable => Filters.Off() is null;

    internal static PlacedStockLists Lists() => StockSet.Count == 0 ? PlacedStockLists.None : Stock.Lists();

    // ---- start ----

    /// <summary>Kiln.Blocks' start: the records of a world are taken up when it loads, also when no mod has asked for anything
    /// yet in this session. Costs a registration; the tick starts with the first record or setting.</summary>
    internal static void Boot()
    {
        if (_booted) return;
        _booted = true;
        ServiceEntityData.UseStrict(Scope);  // a record is one container's, never a look-alike's
        ServiceEntityData.Register(Scope, new ServiceEntityData.Consumer
        {
            ExactPosition = true,
            Waiting = EnsureTick,
            Staging = ContainerUpgrades.Stage,
            Loaded = static (entity, values) =>
            {
                if (values.TryGetValue(Key, out var json) && ServiceEntityData.Store?.Holds(entity, Scope, Key) == true) Load(entity, json);
            },
            WorldChanged = static () => Close(),
        });
        if (ServiceEntityData.Store?.Replays(Scope, Key).Any(r => r.Entity.IsNone && !r.Refused) == true) EnsureTick();
    }

    internal static void EnsureTick()
    {
        lock (Gate) _tick ??= BlocksBridge.AddTick("kiln blocks container rules", OnTick);
    }

    // ---- settings ----

    /// <summary>A container block's filter: every container of its template. Null takes it off.</summary>
    internal static void SetKind(string mod, Guid template, string block, ItemSelector? accepts)
    {
        lock (Gate)
        {
            if (accepts is null)
            {
                if (!Kinds.Remove(template)) return;
            }
            else Kinds[template] = new Kind(mod, block, accepts);
            _dirty = true;
        }
        EnsureTick();
    }

    /// <summary>A mod unloads: its blocks' filters go, and what it set on placed containers rests until it is back.</summary>
    internal static void Forget(string mod)
    {
        lock (Gate)
        {
            foreach (var t in Kinds.Where(x => x.Value.Mod == mod).Select(x => x.Key).ToList()) Kinds.Remove(t);
            if (_tick is not null) Unloaded.Add(mod);
            _dirty = true;
        }
    }

    private static void ForgetSessions()
    {
        string[] gone;
        lock (Gate)
        {
            if (Unloaded.Count == 0) return;
            gone = [.. Unloaded];
            Unloaded.Clear();
        }
        // A block must supply its session settings again on reload. Only explicit, saved overrides can come back.
        foreach (var (id, rules) in Placed.ToList())
        {
            rules.RemoveAll(r => !r.Keep && gone.Contains(r.Mod));
            if (rules.Count == 0) Remove(id);
        }
        _dirty = true;
    }

    /// <summary>The one way in for a placed container's filter, by entity. <paramref name="keep"/>: with the world (a mod's call);
    /// false: for this session, by a block that says it again at every start.</summary>
    internal static ContainerChange SetAccepts(EntityId entity, ItemSelector? accepts, string mod, bool keep)
    {
        if (!World.Running) return new(false, false, "no server world runs here");
        if (World.NoContainer(entity) is { } no) return new(false, false, no);
        if (accepts is not null && Filters.Off() is { } off) return new(false, false, $"containers cannot filter items here: {off}");
        var kept = Put(entity, mod, keep, (r, seq) => r with { Accepts = accepts is null ? null : new(accepts, seq) });
        return new(true, kept, accepts is null ? "its own filter is off" : Set(keep, kept));
    }

    private static string Set(bool keep, bool kept) => kept || !keep ? "set" : "set until the world closes: the world keeps no data for it";

    /// <summary>The one way in for a placed container's crafting stock, by entity: true and false go before what its kind says;
    /// null is its kind's again. <paramref name="keep"/> as <see cref="SetAccepts"/>'s.</summary>
    internal static ContainerChange SetStock(EntityId entity, bool? stock, string mod, bool keep)
    {
        if (!World.Running) return new(false, false, "no server world runs here");
        if (World.NoContainer(entity) is { } no) return new(false, false, no);
        if (stock is { } adds && Stock.Off(adds) is { } off) return new(false, false, $"a container's crafting stock cannot be set here: {off}");
        var kept = Put(entity, mod, keep, (r, seq) => r with { Stock = stock is { } v ? new(v, seq) : null });
        return new(true, kept, stock is null ? "its kind counts again" : Set(keep, kept) + (World.InBase(entity) == false ? NoBase : ""));
    }

    private const string NoBase = "; it stands in no base, so nothing happens until a base covers it";

    /// <summary>The same for the area deposit. It reaches crafting stock only.</summary>
    internal static ContainerChange SetDeposit(EntityId entity, bool? deposit, string mod, bool keep)
    {
        if (!World.Running) return new(false, false, "no server world runs here");
        if (World.NoContainer(entity) is { } no) return new(false, false, no);
        if (deposit is not null && Stock.DepositsOff() is { } off) return new(false, false, $"a container's area deposit cannot be set here: {off}");
        var kept = Put(entity, mod, keep, (r, seq) => r with { Deposit = deposit is { } v ? new(v, seq) : null });
        if (deposit is null) return new(true, kept, "its kind counts again");
        var none = deposit is not true ? "" : World.InBase(entity) == false ? NoBase
            : (Pick(entity.Value, r => r.Stock)?.Value.Is ?? World.InStock(entity)) ? "" : "; it is no crafting stock, so the area deposit passes it by until it is";
        return new(true, kept, Set(keep, kept) + none);
    }

    /// <summary>What the area deposit does with it by its own setting; null: as its kind.</summary>
    internal static bool? Deposit(EntityId entity) => Placed.Count == 0 ? null : Pick(entity.Value, r => r.Deposit)?.Value.Is;

    private static bool Put(EntityId entity, string mod, bool keep, Func<Rule, long, Rule> change)
    {
        Boot();
        EnsureTick();
        ForgetSessions();
        CheckLife(entity);
        if (!Placed.TryGetValue(entity.Value, out var rules)) Placed[entity.Value] = rules = [];
        var at = rules.FindIndex(r => r.Mod == mod && r.Keep == keep);
        var now = change(at >= 0 ? rules[at] : new Rule(mod, keep), ++_seq);
        if (at >= 0) rules.RemoveAt(at);
        if (!now.Empty) rules.Add(now);
        if (rules.Count == 0) Remove(entity.Value);
        _dirty = true;
        return keep && Save(entity, rules);
    }

    private static void Remove(uint id)
    {
        Lives.Remove(id);
        if (!Placed.Remove(id)) return;
        if (PlacedSet.Remove(id)) Filters.DropPlaced(id);
        if (StockSet.Remove(id)) Stock.Set(id, null, null);
        _dirty = true;
    }

    private static void CheckLife(EntityId entity, bool writing = true)
    {
        var life = World.Incarnation(entity);
        if (life == 0) return;
        if (Lives.TryGetValue(entity.Value, out var was) && was != life) Remove(entity.Value);
        if (writing || Placed.ContainsKey(entity.Value)) Lives[entity.Value] = life;
    }

    /// <summary>Detach once, when the old container goes. Defaults belong to the old block.</summary>
    internal static List<Rule> Detach(EntityId old, uint life)
    {
        if (!Placed.TryGetValue(old.Value, out var rules) ||
            (life != 0 && Lives.TryGetValue(old.Value, out var was) && was != life)) return [];
        Remove(old.Value);
        return rules.FindAll(r => r.Keep);
    }

    /// <summary>Merge by field. The new container may have been given a value before we found it.</summary>
    internal static bool TakeOver(EntityId now, List<Rule> rules)
    {
        CheckLife(now);
        if (!Placed.TryGetValue(now.Value, out var have)) Placed[now.Value] = have = [];
        foreach (var old in rules)
        {
            var i = have.FindIndex(r => r.Keep && r.Mod == old.Mod);
            if (i < 0) have.Add(old);
            else have[i] = old with { Accepts = have[i].Accepts ?? old.Accepts, Stock = have[i].Stock ?? old.Stock, Deposit = have[i].Deposit ?? old.Deposit };
        }
        _dirty = true;
        return Save(now, have);
    }

    /// <summary>Its own crafting stock setting; null: as its kind.</summary>
    internal static bool? OwnStock(EntityId entity) => Pick(entity.Value, r => r.Stock)?.Value.Is;

    /// <summary>Of a placed container's settings of one kind the one that counts now; null: its kind's does.</summary>
    private static (Value<T> Value, bool Own)? Pick<T>(uint entity, Func<Rule, Value<T>?> of)
    {
        if (!Placed.TryGetValue(entity, out var rules)) return null;
        CheckLife(new EntityId(entity), writing: false);
        if (!Placed.ContainsKey(entity)) return null;
        (Value<T> Value, bool Own)? best = null;
        foreach (var r in rules)
            if (of(r) is { } v && (r.Mod.Length == 0 || World.ModLoaded(r.Mod)) &&
                (best is not { } b || (r.Keep, v.Seq).CompareTo((b.Own, b.Value.Seq)) > 0)) best = (v, r.Keep);
        return best;
    }

    /// <summary>The filter that counts for a placed container now, and whether it is its own.</summary>
    private static (ItemSelector? Accepts, bool Own) Now(uint entity)
    {
        if (Pick(entity, r => r.Accepts) is { } best) return (best.Value.Is, best.Own);
        lock (Gate)
            if (Kinds.Count > 0 && World.Template(new EntityId(entity)) is { } t && Kinds.TryGetValue(t, out var kind)) return (kind.Accepts, false);
        return (null, false);
    }

    internal static ContainerSettings? Of(EntityId entity)
    {
        if (!World.Running || World.NoContainer(entity) is not null) return null;
        ForgetSessions();
        var (accepts, own) = Now(entity.Value);
        var (bigger, stock) = ContainerUpgrades.Offers(entity);
        return new(entity, accepts, own, OwnStock(entity), Pick(entity.Value, r => r.Deposit)?.Value.Is, bigger, stock);
    }

    internal static bool Accepts(EntityId entity, ItemId item)
    {
        if (item.Value == 0 || !World.Running) return true;
        if (_dirty) Apply();  // a filter set a moment ago in this step
        return Filters.Accepts(entity.Value, item.Value) ?? true;
    }

    // ---- the record ----

    private static bool Save(EntityId entity, List<Rule> rules)
    {
        if (ServiceEntityData.Ensure() is not { } store) return false;
        var o = new JsonObject();
        var item = World.PlacedBy(entity);
        foreach (var r in rules.Where(r => r.Keep))
        {
            var part = new JsonObject();
            if (r.Accepts is { } a) part["accepts"] = new JsonObject { ["is"] = JsonNode.Parse(a.Is.ToJson()), ["seq"] = a.Seq };
            if (r.Stock is { } s) part["stock"] = new JsonObject { ["is"] = s.Is, ["seq"] = s.Seq };
            if (r.Deposit is { } d) part["deposit"] = new JsonObject { ["is"] = d.Is, ["seq"] = d.Seq };
            if (item != 0) part["item"] = item.ToString("x8", CultureInfo.InvariantCulture);
            o[r.Mod] = part;
        }
        return store.Set(entity, Scope, Key, o.Count > 0 ? o.ToJsonString() : null) || o.Count == 0;
    }

    internal static void Load(EntityId entity, string json)
    {
        List<Rule> read = [];
        try
        {
            foreach (var (mod, node) in JsonNode.Parse(json) as JsonObject ?? [])
            {
                if (node is not JsonObject o) continue;
                if ((string?)o["item"] is { } hex && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var item)
                    && item != 0 && World.PlacedBy(entity) != item) return;
                var rule = new Rule(mod, true)
                {
                    Accepts = Read(o["accepts"], n => ItemSelector.From(n.DeepClone())),
                    Stock = Read(o["stock"], n => (bool)n),
                    Deposit = Read(o["deposit"], n => (bool)n),
                };
                if (!rule.Empty) read.Add(rule);
            }
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
        {
            World.Log(LogLevel.Warn, $"containers: container {entity}: its kept settings cannot be read ({e.Message}); it is an ordinary one");
            return;
        }
        if (read.Count == 0) return;
        CheckLife(entity);
        if (Placed.TryGetValue(entity.Value, out var have)) read.AddRange(have.Where(h => !h.Keep || read.All(r => r.Mod != h.Mod)));
        Placed[entity.Value] = read;
        _dirty = true;
        EnsureTick();
    }

    private static Value<T>? Read<T>(JsonNode? node, Func<JsonNode, T> read)
    {
        if (node?["is"] is not { } value) return null;
        var seq = (long?)node["seq"] ?? 0;
        _seq = Math.Max(_seq, seq);
        return new(read(value), seq);
    }

    // Records that wait for their container: a piece that stands there under another template than it was saved with is known by
    // its place and the item that placed it.
    private static void Adopt()
    {
        if (ServiceEntityData.Store is not { } store) return;
        foreach (var r in store.Replays(Scope, Key))
        {
            if (!r.Entity.IsNone || r.Refused) continue;
            uint item = 0;
            try
            {
                foreach (var (_, node) in JsonNode.Parse(r.Json) as JsonObject ?? [])
                    if ((string?)node?["item"] is { } hex) uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out item);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { continue; }
            if (item == 0) continue;
            var entity = World.At(item, r.Position);
            if (entity.IsNone || World.Template(entity) == r.Template || store.Get(entity, Scope, Key) is not null) continue;
            if (store.Adopt(entity, Scope, Key, r)) Load(entity, r.Json);
        }
    }

    // ---- the tick ----

    private static void Close()
    {
        Placed.Clear();
        Lives.Clear();
        PlacedSet.Clear();  // kiln-items drops them with the world
        StockSet.Clear();
        ContainerUpgrades.Close();
        _adoptLooks = 0;
        _dirty = true;
    }

    internal static void OnTick(ulong step)
    {
        if (!World.Running)
        {
            if (_running) Close();
            _running = false;
            return;
        }
        _running = true;
        ContainerUpgrades.Step();  // before what no longer stands is let go: an upgraded container's settings move on
        if (step % CheckEvery == 13)
        {
            if (_adoptLooks < AdoptLooks)
            {
                _adoptLooks++;
                Adopt();
            }
            foreach (var gone in Placed.Keys.Where(e => !World.Exists(new EntityId(e))).ToList()) Remove(gone);
            _dirty = true;  // a mod came or went
        }
        Resolve(step);
        if (_dirty) Apply();
        if (KindsSet.Count + PlacedSet.Count > 0) Refused();
    }

    // Works the selectors in use out, off this thread; an answer is taken here.
    private static void Resolve(ulong step)
    {
        if (Selectors.Count == 0) return;
        var list = World.ItemList;
        foreach (var (selector, s) in Selectors)
        {
            if (s.Task is { IsCompleted: true } done)
            {
                s.Task = null;
                var got = done.IsCompletedSuccessfully ? done.Result
                    : new ItemSelectorItems([], [done.Exception?.GetBaseException().Message ?? "canceled"], false);
                if (got.Ready)
                {
                    s.Items = got.Items;
                    _dirty = true;
                }
                else s.RetryAt = step + 600;
                if (got.Problems.Count > 0 && !s.Told)
                {
                    s.Told = true;
                    World.Log(LogLevel.Warn, $"containers: a filter's items: {string.Join("; ", got.Problems)}{(got.Ready ? "" : " (its containers take everything until it can be read; tried again)")}");
                }
            }
            if (s.Task is null && step >= s.RetryAt && (s.Items is null || !ReferenceEquals(s.List, list)))
            {
                s.List = list;
                s.Task = World.Resolve(selector);
            }
        }
    }

    private static uint[]? ItemsOf(ItemSelector selector, HashSet<ItemSelector> used)
    {
        used.Add(selector);
        if (!Selectors.TryGetValue(selector, out var s)) Selectors[selector] = s = new Sel();
        return s.Items;
    }

    // Brings kiln-items to what counts now.
    private static void Apply()
    {
        ForgetSessions();
        _dirty = false;
        ApplyStock();
        ApplyFilters();
    }

    private static void ApplyStock()
    {
        if (Placed.Count + StockSet.Count == 0) return;
        foreach (var entity in Placed.Keys)
        {
            var now = (Stock: Pick(entity, r => r.Stock)?.Value.Is, Deposit: Pick(entity, r => r.Deposit)?.Value.Is);
            if (now == StockSet.GetValueOrDefault(entity)) continue;
            if (Stock.Set(entity, now.Stock, now.Deposit) == ContainersNative.Ok)
            {
                if (now == default) StockSet.Remove(entity);
                else StockSet[entity] = now;
            }
            else if (!_stockTold)
            {
                _stockTold = true;  // said once: it is tried again every second
                World.Log(LogLevel.Warn, $"containers: container {entity}: its own crafting stock setting does not apply ({Stock.Off(now.Stock is true) ?? Stock.DepositsOff() ?? "too many containers have one"}); it is what its kind says");
            }
        }
        foreach (var gone in StockSet.Keys.Where(e => !Placed.ContainsKey(e)).ToList())
        {
            Stock.Set(gone, null, null);
            StockSet.Remove(gone);
        }
    }

    // A list not worked out yet leaves what was there.
    private static void ApplyFilters()
    {
        if (Filters.Off() is { } off)
        {
            bool any;
            lock (Gate) any = Kinds.Count > 0 || Placed.Values.Any(rules => rules.Exists(r => r.Accepts is not null));
            if (any && !_offTold) World.Log(LogLevel.Warn, $"containers: no filter applies here, every container takes everything: {off}");
            _offTold |= any;
            return;
        }
        var used = new HashSet<ItemSelector>();
        KeyValuePair<Guid, Kind>[] kinds;
        lock (Gate) kinds = [.. Kinds];
        foreach (var (template, kind) in kinds)
            if (ItemsOf(kind.Accepts, used) is { } items && !(KindsSet.TryGetValue(template, out var had) && ReferenceEquals(had, items)))
                if (Done(Filters.SetKind(template, items), $"{kind.Mod}: container {kind.Block}")) KindsSet[template] = items;
        foreach (var gone in KindsSet.Keys.Where(t => kinds.All(k => k.Key != t)).ToList())
        {
            Filters.DropKind(gone);
            KindsSet.Remove(gone);
        }
        var placed = new HashSet<uint>();
        foreach (var entity in Placed.Keys)
        {
            // nothing of its own counts now (its mod is not loaded): its kind's filter does, in kiln-items as here
            if (Pick(entity, r => r.Accepts) is not { } own) continue;
            placed.Add(entity);
            if (ItemsOf(own.Value.Is, used) is { } items && !(PlacedSet.TryGetValue(entity, out var had) && ReferenceEquals(had, items)))
                if (Done(Filters.SetPlaced(entity, items), $"container {entity}")) PlacedSet[entity] = items;
        }
        foreach (var gone in PlacedSet.Keys.Where(e => !placed.Contains(e)).ToList())
        {
            Filters.DropPlaced(gone);
            PlacedSet.Remove(gone);
        }
        foreach (var idle in Selectors.Keys.Where(s => !used.Contains(s)).ToList()) Selectors.Remove(idle);
    }

    private static bool Done(int rc, string what)
    {
        if (rc == ContainersNative.Ok) return true;
        World.Log(LogLevel.Warn, $"containers: {what}: its filter could not be set ({Filters.Off() ?? $"kiln-items answered {rc}"}); it takes everything");
        return false;
    }

    private static void Refused()
    {
        foreach (var r in Filters.TakeRefusals())
        {
            var (container, player, item) = (new EntityId(r.Container), new EntityId(r.Player), new ItemId(r.Item));
            var kinds = (int)Math.Max(r.Kinds, 1);
            if (!player.IsNone) World.Tell(player, language => ContainerTexts.Refused(item, kinds, language));
            World.Post(new ContainerRefusedEvent(container, player, item, kinds));
        }
    }

    /// <summary>Tests: everything back to the start, over a world of the test's.</summary>
    internal static void ResetForTests(IContainerWorld? world = null, IContainerFilters? filters = null, IContainerStock? stock = null, IContainerUpgrades? upgrades = null)
    {
        ContainerUpgrades.ResetForTests(upgrades);
        lock (Gate)
        {
            Kinds.Clear();
            Unloaded.Clear();
            _tick?.Dispose();
            _tick = null;
        }
        Placed.Clear();
        Lives.Clear();
        Selectors.Clear();
        KindsSet.Clear();
        PlacedSet.Clear();
        StockSet.Clear();
        _booted = _dirty = _running = _offTold = _stockTold = false;
        _adoptLooks = 0;
        _seq = 0;
        World = world ?? new ContainerGame();
        Filters = filters ?? new ContainersNative();
        Stock = stock ?? new ContainersNative();
    }
}

/// <summary>What a refused player reads, in the languages the game ships.</summary>
internal static class ContainerTexts
{
    // {0}: the item
    internal static readonly UiText One = UiText.Of(
        ("en", "This container doesn't take {0}."),
        ("de", "In diesen Behälter passt {0} nicht."),
        ("fr", "Ce conteneur n'accepte pas : {0}."),
        ("es", "Este contenedor no admite {0}."),
        ("pt", "Este recipiente não aceita {0}."),
        ("it", "Questo contenitore non accetta {0}."),
        ("pl", "Ten pojemnik nie przyjmuje: {0}."),
        ("ru", "Сюда нельзя положить: {0}."),
        ("ja", "この容器に{0}は入れられません。"),
        ("ko", "이 보관함에는 {0}을(를) 넣을 수 없습니다."),
        ("zh", "此容器不能存放{0}。"),
        ("zh-tw", "此容器不能存放{0}。"),
        ("uk", "Сюди не можна покласти: {0}."),
        ("tr", "Bu kap {0} kabul etmiyor."),
        ("th", "ภาชนะนี้ใส่ {0} ไม่ได้"));

    // {0}: the first item, {1}: how many other kinds
    internal static readonly UiText More = UiText.Of(
        ("en", "This container doesn't take {0} and {1} more of your items."),
        ("de", "In diesen Behälter passen {0} und {1} weitere Gegenstände nicht."),
        ("fr", "Ce conteneur n'accepte pas : {0} (et {1} autres objets)."),
        ("es", "Este contenedor no admite {0} ni otros {1} objetos."),
        ("pt", "Este recipiente não aceita {0} nem outros {1} itens."),
        ("it", "Questo contenitore non accetta {0} e altri {1} oggetti."),
        ("pl", "Ten pojemnik nie przyjmuje: {0} (i {1} innych)."),
        ("ru", "Сюда нельзя положить: {0} (и ещё {1})."),
        ("ja", "この容器に{0}と他{1}種類は入れられません。"),
        ("ko", "이 보관함에는 {0} 외 {1}종류를 넣을 수 없습니다."),
        ("zh", "此容器不能存放{0}和另外{1}种物品。"),
        ("zh-tw", "此容器不能存放{0}和另外{1}種物品。"),
        ("uk", "Сюди не можна покласти: {0} (і ще {1})."),
        ("tr", "Bu kap {0} ve {1} başka eşyayı kabul etmiyor."),
        ("th", "ภาชนะนี้ใส่ {0} และของอีก {1} ชนิดไม่ได้"));

    internal static string Refused(ItemId item, int kinds, string? language)
    {
        var key = language is { Length: > 0 } ? language : "en";
        var name = Items.DisplayNameIn(item, key) ?? Items.DisplayName(item) ?? $"item {item}";
        return string.Format(CultureInfo.InvariantCulture, (kinds > 1 ? More : One).For(key), name, kinds - 1);
    }
}

/// <summary>The game behind ContainerRules.</summary>
internal sealed class ContainerGame : IContainerWorld
{
    public bool Running
    {
        get
        {
            try { return (Client.IsDedicatedServer || Client.IsHosting) && Spawn.Available && Spawn.WorldRunning; }
            catch (Exception e) when (Expected(e)) { return false; }
        }
    }

    private static bool Expected(Exception e) => e is InvalidOperationException or KilnUnavailableException or NotSupportedException or ArgumentException;

    public bool ModLoaded(string mod) => Mods.Get(mod)?.Info is { } info && ModContext.FindLive(info) is not null;

    public string? NoContainer(EntityId entity)
    {
        try
        {
            if (entity.IsNone || !Spawn.Exists(entity)) return $"no entity {entity} in the world now";
            if (Items.Read(entity) is not { } inventory) return "it has no inventory";
            return inventory.IsPlayer || inventory.IsNpc ? "a player's or a villager's inventory is no container" : null;
        }
        catch (Exception e) when (Expected(e)) { return $"its inventory cannot be read now ({e.Message})"; }
    }

    public bool Exists(EntityId entity)
    {
        try { return Spawn.Exists(entity); }
        catch (Exception e) when (Expected(e)) { return true; }  // not known now: nothing is let go
    }

    public uint Incarnation(EntityId entity) => unchecked((uint)(IdentitySources.Incarnations?.StampOf(entity) ?? 0));

    public WorldPosition? Position(EntityId entity)
    {
        try { return Kiln.World.Position(entity); }
        catch (Exception e) when (Expected(e)) { return null; }
    }

    public Guid? Template(EntityId entity)
    {
        try { return Spawn.Inspect(entity)?.Template; }
        catch (Exception e) when (Expected(e)) { return null; }
    }

    public bool? InBase(EntityId entity)
    {
        try { return Bases.Of(entity) is not null; }
        catch (Exception e) when (Expected(e)) { return null; }
    }

    public bool InStock(EntityId entity)
    {
        try { return Bases.Of(entity) is { } b && Bases.Storage(b.Id).Contains(entity); }
        catch (Exception e) when (Expected(e)) { return false; }
    }

    public uint PlacedBy(EntityId entity)
    {
        try { return Kiln.World.TryRead<uint>(entity, "UsedItem", out var item) ? item : 0; }
        catch (Exception e) when (Expected(e)) { return 0; }
    }

    public EntityId At(uint item, WorldPosition place)
    {
        try
        {
            var found = EntityId.None;
            foreach (var e in Kiln.World.Find("UsedItem"))
                if (Kiln.World.TryRead<uint>(e, "UsedItem", out var by) && by == item && Kiln.World.Position(e) is { } at &&
                    at.DistanceTo(place) <= 0.01 && NoContainer(e) is null)
                {
                    if (!found.IsNone) return EntityId.None;
                    found = e;
                }
            return found;
        }
        catch (Exception e) when (Expected(e)) { /* looked for again at the next check */ }
        return EntityId.None;
    }

    public object? ItemList
    {
        get
        {
            try { return Items.All is { Count: > 0 } all ? all : null; }
            catch (Exception e) when (Expected(e)) { return null; }
        }
    }

    public Task<ItemSelectorItems> Resolve(ItemSelector selector) => ModAttribution.WithoutModFlow(() => Task.Run(() => ItemSelectors.Resolve(selector)));

    public void WillStand(Guid template, WorldPosition at) => ContainerRuntime.MarkFilled(template, at);

    public void Tell(EntityId player, Func<string?, string> text)
    {
        try
        {
            var words = text(Players.LanguageOf(player));
            if (Capabilities.Is(Notices.Capability)) Notices.Show(player, words, ToastKind.Warning, 4);
            else Chat.Tell(player, words);
        }
        catch (Exception e) when (Expected(e)) { Log(LogLevel.Info, $"containers: player {player} was not told ({e.Message})"); }
    }

    public void Post(KilnEvent e) => Events.Post(e);

    public void Log(LogLevel level, string text) => BlocksBridge.Log(level, text);
}

/// <summary>Kiln.Blocks' first service tick: a world's kept settings are taken up when it loads.</summary>
internal static class ContainerRulesStartup
{
    static ContainerRulesStartup() => ContainerRules.Boot();
}
