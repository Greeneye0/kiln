// SPDX-License-Identifier: MIT
// Placed pieces of GameFurnitureBlocks on the server world (a dedicated server, or the hosting player's game).
//  - Which pieces: a block's names resolve to items (the selector rarity rolls use), an item to the template it places. A piece is one a player placed, which its
//    UsedItem says: the world's own scenery has none and is left alone.
//  - Finding them: one look over the world when the blocks resolve, and a second one ten seconds' steps later to be sure; from then on the entities
//    kiln.gameplay reports as they come and go (EntitySeen: every path that makes one, the save's load too). No search per step. On a build without those reports
//    the look is repeated about every ten seconds.
//  - What a piece gets, a few pieces a step: the place to sit (GameFurnitureParts) and the prompt (Offers, as the block's mod). Both live on the entity only: the
//    save never has them, players' games get them from the server as they do for the game's own pieces, and a mod that unloads takes them off again.
//  - A piece with a prompt of the game's own is never changed.
//  - Storage: GameFurnitureStorage.cs.
// Nothing here runs, listens or is asked for before a mod defines such a block.
namespace Kiln;

/// <summary>A block compiled: what its pieces get and what a use does.</summary>
internal sealed class GameFurniturePlan(string id, string mod, string name, GameFurnitureBlock block, InteractBlock? interaction)
{
    public readonly string Id = id, Mod = mod, Name = name;
    public readonly GameFurnitureBlock Block = block;
    public readonly InteractBlock? Interaction = interaction;
    public string? Prompt, NeedsItem;
    public uint Verb, Sequence;
    public Guid? Effects, Refused;
    public PlayerStateId[]? When, Unless;
    public UpgradeStations.Station? Upgrade;
    public long Order;
    /// <summary>What its pieces hold, in whole rows; null: they hold nothing.</summary>
    public int? Slots;
    public string? Title;
    public IReadOnlyList<LookRule>? Looks;
    /// <summary>The mod's running instance: the prompts are its own, and go with it.</summary>
    public ModContext? Live;

    /// <summary>Whose the prompt is. A chest's is Kiln's: it stays on a piece that holds something when the mod goes, or nobody could reach what is in it.</summary>
    public ModContext? Prompts => Slots != null ? null : Live;
}

/// <summary>What the runtime asks of the game, beside Offers (whose own seam is <see cref="IOfferWorld"/>).</summary>
internal interface IFurnitureWorld
{
    /// <summary>A server world runs here, and its items are known.</summary>
    bool Running { get; }
    /// <summary>Prompts can go on: kiln.gameplay takes part a few steps after it is first asked.</summary>
    bool Ready { get; }
    long Session { get; }
    int ItemCount { get; }
    IReadOnlyList<(uint Id, string Name)> Catalog();
    uint? ItemOf(string name);
    Guid? TemplateOf(uint item);
    EntityCategories CategoryOf(Guid template);
    /// <summary><see cref="EntitySeen.Hears"/>.</summary>
    bool? Hears(EntityCategories categories);
    /// <summary>Everything that was placed by an item: one pass over the world.</summary>
    IReadOnlyList<EntityId> Placed();
    /// <summary>The item that placed it, or null.</summary>
    uint? ItemOn(EntityId piece);
    Guid? Template(EntityId piece);
    byte[]? Seat(SpotBlock spot, out string why);
    /// <summary>A player other than <paramref name="except"/> sits there or uses it now.</summary>
    bool Taken(EntityId piece, EntityId except);
    int Carries(EntityId player, uint item);
    bool? IsDay { get; }

    // ---- storage (GameFurnitureStorage.cs)

    /// <summary>A world runs here, or will: a dedicated server, or a player who hosts.</summary>
    bool Hosts { get; }
    /// <summary>A dedicated server, which knows its save long before it reads it; a hosted game reads it in the step it chooses it.</summary>
    bool Dedicated { get; }
    /// <summary>The save that was chosen and that the game has not read yet.</summary>
    LoadingSave? Reading { get; }
    /// <summary>The names of every item and what each one places are known. True before a dedicated server reads its world.</summary>
    bool NamesReady { get; }
    int NameCount { get; }
    IReadOnlyList<(uint Id, string Name)> Names();
    /// <summary>Why a template can't get storage of a mod's, or null.</summary>
    string? Unfit(Guid template);
    GameFurnitureParts.Storage? Chest(int slots, out string why);
    /// <summary>These pieces are saved with what they hold from now on. Null, or why none may hold anything.</summary>
    string? Keep(IReadOnlyList<SavedFurniture> pieces);
    /// <summary>Why no further piece may get storage although it was promised (kiln.saves failed in a save since), or null.</summary>
    string? Stopped { get; }
    /// <summary>The game has set the piece's inventory up.</summary>
    bool StorageReady(EntityId piece);
    /// <summary>It holds nothing; null: not known.</summary>
    bool? Empty(EntityId piece);
    /// <summary>The game's undo leaves the piece while it holds something.</summary>
    bool Watch(EntityId piece, bool on);
    /// <summary>What the block says about its storage: the filter, the crafting stock, the title. <paramref name="before"/>: the block it had its storage
    /// from until now.</summary>
    void Set(EntityId piece, GameFurniturePlan plan, GameFurniturePlan? before);
    void Look(string mod, Guid template, string block, IReadOnlyList<LookRule>? looks);
}

internal static partial class GameFurnitureRuntime
{
    private enum Phase { None, Seat, Store, Prompt, Landing, Leaving, Clearing }

    private sealed class Piece(uint entity, uint item)
    {
        public readonly uint Entity = entity, Item = item;
        public GameFurniturePlan? Want, On;     // what counts for it, and what it has (or is getting)
        public Phase Phase;
        public bool Queued, Settled, SeatOurs, Watched;
        public int Tries, Waited, Asked;        // Asked: which parts of an inventory were asked for
        public ulong Due;
        public string? Why;                     // settled without it: the reason
    }

    private sealed class Use(string block, ModContext? owner, Action<GameFurnitureUse> handler) : IDisposable
    {
        public readonly string Block = block;
        public readonly ModContext? Owner = owner;
        public readonly Action<GameFurnitureUse> Handler = handler;
        public void Dispose()
        {
            lock (Gate) _uses = [.. _uses.Where(u => u != this)];
        }
    }

    private sealed class Nothing : IDisposable
    {
        public void Dispose() { }
    }

    // One change queue for the whole server takes 256 changes a step, and a seat is four: this many pieces a step leaves room for everybody else.
    internal const int PerStep = 40;
    private const int ResolveEvery = 48, RetrySteps = 30, MaxTries = 3, LandSteps = 10;
    private const int HooksWait = 600, LookAgain = 600;
    private const int QueueFull = 5;            // KILN_ERR_BUFFER_TOO_SMALL
    internal const string OwnPrompt = "it has a prompt of its own from the game";
    internal const string OtherPrompt = "another mod's prompt is on it";

    internal static readonly IDisposable NoUse = new Nothing();

    private static readonly object Gate = new();
    private static readonly Dictionary<string, GameFurniturePlan> Plans = new(StringComparer.Ordinal);
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<string> Noted = new(StringComparer.Ordinal);
    private static Use[] _uses = [];
    private static long _order;
    private static volatile bool _dirty;
    private static IDisposable? _tick, _seen;

    // the tick thread's
    private static readonly Dictionary<uint, Piece> Pieces = new();
    private static readonly Queue<Piece> Work = new();
    private static Dictionary<uint, GameFurniturePlan> _rules = new();      // by item
    private static HashSet<Guid> _templates = new();
    private static EntityCategories _categories;
    private static long _session = -1;
    private static int _itemCount = -1;
    private static ulong _step, _hooksBy;
    private static ulong? _lookAt;
    private static bool _sure, _ready;
    private static IFurnitureWorld? _world;

    internal static IFurnitureWorld World { get => _world ??= new GameFurnitureWorld(); set => _world = value; }

    /// <summary>Looks over the whole world so far (tests: there is none per step).</summary>
    internal static int Looks { get; private set; }
    internal static bool Listening => _tick != null || _seen != null || _listening;

    // ---- blocks --------------------------------------------------------------------------------------------------------

    /// <summary>A block compiled: the mod's from now on. The same name again replaces it, and is the latest.</summary>
    internal static void Register(GameFurniturePlan plan)
    {
        if (!ModContext.TryCaller("Blocks.Define", out var caller)) return;
        plan.Live = caller?.Info.Id == plan.Mod ? caller : Mods.Get(plan.Mod)?.Info is { } info ? ModContext.FindLive(info) : null;
        if (plan.Upgrade is { } upgrade) plan.Upgrade = upgrade with { Context = plan.Live };
        lock (Gate)
        {
            if (plan.Live is { } live && !Watch(live, plan.Mod)) return;
            plan.Order = ++_order;
            Plans[plan.Id] = plan;
            _dirty = true;
        }
        if (plan.Slots != null || _listening) StorageAsked();  // a later seat or prompt can displace storage
        EnsureStarted();
    }

    /// <summary>A mod's blocks were reset (it reloads, or unloaded): its pieces go back to what the game made.</summary>
    internal static void Forget(string mod)
    {
        lock (Gate)
        {
            var gone = Plans.Where(p => p.Value.Mod == mod).Select(p => p.Key).ToList();
            foreach (var id in gone) Plans.Remove(id);
            if (gone.Count > 0) _dirty = _storeDirty = true;
        }
    }

    private static bool Watch(ModContext live, string mod)
    {
        if (live.Gone) return false;
        if (Watched.Contains(live)) return true;
        if (!live.TryOnRetiring(() =>
        {
            lock (Gate)
            {
                Watched.Remove(live);
                _uses = [.. _uses.Where(u => u.Owner != live)];
                // the plans of this instance: a reload's next instance may have made its own by now
                foreach (var id in Plans.Where(p => p.Value.Mod == mod && ReferenceEquals(p.Value.Live, live)).Select(p => p.Key).ToList()) Plans.Remove(id);
                _dirty = _storeDirty = true;
            }
        })) return false;
        return Watched.Add(live);
    }

    internal static IDisposable AddUse(ModContext? owner, string block, Action<GameFurnitureUse> handler)
    {
        var use = new Use(block, owner, handler);
        lock (Gate)
        {
            if (owner is { } live && !Watch(live, live.Info.Id)) return NoUse;
            _uses = [.. _uses, use];
        }
        return use;
    }

    private static void EnsureStarted()
    {
        lock (Gate)
        {
            if (_tick != null) return;
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;  // Kiln's own tick, not the calling mod's
            try
            {
                using var noModFlow = ModAttribution.WithoutModFlow();
                _seen = EntitySeen.Listen("game furniture", static () => _categories, Joined, Left);
                _tick = ServiceTick.Add("kiln game furniture", static (in TickInfo t) => Step(t.Step));
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
        }
    }

    // ---- the step ------------------------------------------------------------------------------------------------------

    internal static void Step(ulong step)
    {
        _step = step;
        if (!_dirty && _rules.Count == 0 && Pieces.Count == 0 && Plans.Count == 0 && !Listening) return;
        var w = World;
        if (_listening) StepStorage(w, step);
        if (!w.Running)
        {
            if (_session != -1) Leave();
            SleepIfIdle();
            return;
        }
        if (_session != w.Session)
        {
            Leave();
            _session = w.Session;
            _dirty = true;
        }
        if (_dirty || (step % ResolveEvery == 0 && w.ItemCount != _itemCount)) Resolve(w);
        if (_lookAt is { } at && step >= at) Look(w);
        if (!_ready && !(_ready = w.Ready) && step < _hooksBy) return;  // on a build without prompts each piece says so after that
        for (var n = Math.Min(Work.Count, PerStep); n > 0; n--)
        {
            var p = Work.Dequeue();
            p.Queued = false;
            if (!ReferenceEquals(Pieces.GetValueOrDefault(p.Entity), p)) continue;  // it left the world
            if (p.Due > step || !Advance(w, p)) Queue(p);
        }
        if (_rules.Count == 0 && Pieces.Count == 0) SleepIfIdle();
    }

    private static void SleepIfIdle()
    {
        lock (Gate)
        {
            if (Plans.Count != 0 || Pieces.Count != 0 || (_storeUsed && _storeDirty)) return;
            _tick?.Dispose();
            _seen?.Dispose();
            _tick = _seen = null;
            Leave();
            ResetStorage();
            _dirty = false;
        }
    }

    // The world went (or another one came): its entities and what was on them went with it.
    private static void Leave()
    {
        foreach (var p in Pieces.Values) Unwatch(p);
        Pieces.Clear();
        Work.Clear();
        _rules = new();
        _templates = new();
        _categories = EntityCategories.None;
        _session = -1;
        _itemCount = -1;
        _lookAt = null;
        _ready = false;
    }

    private static void Resolve(IFurnitureWorld w)
    {
        GameFurniturePlan[] plans;
        lock (Gate)
        {
            _dirty = false;
            plans = [.. Plans.Values.OrderBy(p => p.Order)];
        }
        _itemCount = w.ItemCount;
        var named = Named(plans, plans.Length > 0 ? w.Catalog() : [], w, tell: true);
        var rules = named.ToDictionary(r => r.Key, r => r.Value.Plan);
        var templates = named.Values.Select(r => r.Template).ToHashSet();
        var categories = templates.Aggregate(EntityCategories.None, (all, t) => all | w.CategoryOf(t));
        if (_looks.Count > 0 || plans.Any(p => p.Looks != null)) SetLooks(w, named);
        var more = rules.Keys.Any(item => !_rules.ContainsKey(item));
        (_rules, _templates, _categories) = (rules, templates, categories);
        foreach (var p in Pieces.Values) Want(p, rules.GetValueOrDefault(p.Item));
        if (!more) return;
        (_lookAt, _hooksBy, _sure) = (_step, _step + HooksWait, false);
    }

    // The whole world once. After the reports have begun, so that no piece comes between the look and them.
    private static void Look(IFurnitureWorld w)
    {
        var hears = w.Hears(_categories);
        if (hears == null && _step < _hooksBy)
        {
            _lookAt = _step + 10;
            return;
        }
        Looks++;
        foreach (var e in w.Placed())
            if (w.ItemOn(e) is { } item && _rules.ContainsKey(item)) Track(e.Value, item);
        // a second look proves the first; without the reports it is how pieces are found
        _lookAt = hears == true && _sure ? null : _step + LookAgain;
        _sure = hears == true;
    }

    private static void Joined(EntityId entity, Guid? template)
    {
        if (template is not { } t || !_templates.Contains(t) || _session == -1) return;
        if (World.ItemOn(entity) is { } item && _rules.ContainsKey(item)) Track(entity.Value, item);
    }

    private static void Left(EntityId entity)
    {
        if (Pieces.Remove(entity.Value, out var p)) Unwatch(p);
    }

    private static void Track(uint entity, uint item)
    {
        if (Pieces.TryGetValue(entity, out var p) && p.Item == item)
        {
            // seen again: put back what it lost (the entity's number may be another piece's by now)
            if (p is { Settled: true, On: { } on } && Offers.StatusAs(on.Prompts, new EntityId(entity)) == OfferStatus.None)
            {
                (p.On, p.Phase, p.SeatOurs, p.Settled, p.Tries, p.Asked) = (null, Phase.None, false, false, 0, 0);
                Queue(p);
            }
            return;
        }
        if (p != null) Unwatch(p);
        Pieces[entity] = p = new Piece(entity, item);
        Want(p, _rules.GetValueOrDefault(item));
    }

    private static void Want(Piece p, GameFurniturePlan? plan)
    {
        if (ReferenceEquals(p.Want, plan) && (p.Queued || p.Settled)) return;
        p.Want = plan;
        (p.Settled, p.Tries, p.Why, p.Due) = (false, 0, null, 0);
        Queue(p);
    }

    private static void Queue(Piece p)
    {
        if (p.Queued) return;
        p.Queued = true;
        Work.Enqueue(p);
    }

    // ---- one piece -----------------------------------------------------------------------------------------------------

    // True: nothing more to do for it until something changes.
    private static bool Advance(IFurnitureWorld w, Piece p)
    {
        var entity = new EntityId(p.Entity);
        if (!Offers.World.Exists(p.Entity)) return Drop(p);
        // A box that stayed a box has the cabinet's UsedItem too. Only its actual template
        // decides which writer runs. Verify that pair even for pieces found by the world scan.
        if (!p.Watched && _stored.TryGetValue(p.Item, out var saved) && Offers.World.Has(p.Entity, GameFurnitureParts.Inventory) &&
            w.Template(entity) == saved) Watch(w, p);
        if (p.On is { } on && !ReferenceEquals(on, p.Want)) return TakeOff(w, p, on, entity);
        if (p.Want is not { } want) return Drop(p);
        if (p.Settled) return true;
        if (p.On == null)
        {
            if (Offers.HasOtherOffer(p.Entity, want.Prompts)) return Settle(p, OtherPrompt);
            if (Offers.World.Has(p.Entity, Offers.InteractionOfferRuntime))
                return want.Slots != null ? Settle(p, Offers.World.Has(p.Entity, GameFurnitureParts.Inventory) ? ABox : OwnPrompt)
                    : Settle(p, Offers.StatusAs(want.Live, entity) != OfferStatus.None ? "your mod has a prompt of its own on it (Offers)" : OwnPrompt);
            (p.On, p.Phase, p.Waited) = (want, want.Slots != null ? Phase.Store : want.Block.Sits != null ? Phase.Seat : Phase.Prompt, 0);
        }
        if (p.Phase == Phase.Store)
        {
            if (Store(w, p, want, entity) is { } answer) return answer;
            p.Phase = Phase.Prompt;
        }
        if (p.Phase == Phase.Seat)
        {
            // the place first: a player who can press can also sit
            if (Offers.World.Has(p.Entity, GameFurnitureParts.Place)) p.Phase = Phase.Prompt;
            else if (p.SeatOurs) return ++p.Waited > LandSteps ? Refuse(p, "the place to sit did not land: the game did not take it") : Later(p, 1);
            else
            {
                if (w.Seat(want.Block.Sits!, out var why) is not { } bytes) return Refuse(p, why);
                var rc = Offers.World.Change(0, p.Entity, GameFurnitureParts.Place, bytes, true);
                if (rc == QueueFull) return Later(p, RetrySteps);
                if (rc != 0) return Refuse(p, $"the place to sit was refused (kiln error {rc})");
                p.SeatOurs = true;
                return Later(p, 1);
            }
        }
        if (p.Phase == Phase.Prompt)
        {
            if (!Offers.TryAddAs(want.Prompts, entity, want.Prompt, want.Verb, a => Used(p.On ?? want, p.Item, a), out var why,
                    new OfferOptions { Sequence = want.Sequence }, guest => Allows(want, entity, guest)))
            {
                if (why == Offers.NoRoom) return Later(p, RetrySteps);  // everybody's queue: it empties
                return ++p.Tries < MaxTries ? Later(p, RetrySteps) : Refuse(p, why);
            }
            p.Phase = Phase.Landing;
            return Later(p, 1);
        }
        switch (Offers.StatusAs(want.Prompts, entity))
        {
            case OfferStatus.Active: return Settle(p, null);
            case OfferStatus.None:
                p.Phase = Phase.Prompt;
                return ++p.Tries < MaxTries ? Later(p, RetrySteps) : Refuse(p, "its prompt did not land (the mod's log says why)");
            default: return Later(p, 1);
        }
    }

    private static bool TakeOff(IFurnitureWorld w, Piece p, GameFurniturePlan on, EntityId entity)
    {
        if (on.Slots != null && LeaveStorage(w, p, entity) is { } answer) return answer;
        if (p.Phase is not (Phase.Leaving or Phase.Clearing))
        {
            Offers.RemoveAs(p.Entity, on.Prompts);  // a mod that is gone took its own off already
            p.Phase = Phase.Leaving;
        }
        if (p.Phase == Phase.Leaving)
        {
            if (Offers.StatusAs(on.Prompts, entity) != OfferStatus.None) return Later(p, 1);
            (p.Phase, p.Waited) = (Phase.Clearing, 0);
        }
        if (p.SeatOurs && Offers.World.Has(p.Entity, GameFurnitureParts.Place))
        {
            if (w.Taken(entity, EntityId.None)) return Later(p, RetrySteps);  // never from under somebody who sits
            if (p.Waited++ % LandSteps != 0) return Later(p, 1);              // on its way off
            if (p.Waited <= MaxTries * LandSteps)
            {
                if (Offers.World.Change(0, p.Entity, GameFurnitureParts.Place, null, false) != 0) p.Waited = 0;
                return Later(p, p.Waited == 0 ? RetrySteps : 1);
            }
        }
        (p.On, p.Phase, p.SeatOurs, p.Asked, p.Why) = (null, Phase.None, false, 0, null);
        return p.Want == null ? Drop(p) : Later(p, 1);
    }

    private static bool Drop(Piece p)
    {
        Pieces.Remove(p.Entity);
        Unwatch(p);
        return true;
    }

    private static bool Later(Piece p, int steps)
    {
        p.Due = _step + (ulong)steps;
        return false;
    }

    private static bool Settle(Piece p, string? why)
    {
        (p.Settled, p.Why) = (true, why);
        return true;
    }

    // It stays as the game made it: a place to sit without a prompt goes again.
    private static bool Refuse(Piece p, string why)
    {
        if (p.Watched && !Offers.World.Has(p.Entity, GameFurnitureParts.Inventory)) Unwatch(p);
        if (p.SeatOurs && Offers.World.Has(p.Entity, GameFurnitureParts.Place)) Offers.World.Change(0, p.Entity, GameFurnitureParts.Place, null, false);
        if (p.On is { } on) Note($"refused|{on.Id}|{p.Item}|{why}", $"game furniture: {on.Id}: {DisplayNames.Item(p.Item, null).Name}: {why}");
        (p.On, p.Phase, p.SeatOurs) = (null, Phase.None, false);
        return Settle(p, why);
    }

    // ---- a use ---------------------------------------------------------------------------------------------------------

    // Asked by the server for every press, before the game accepts it.
    private static bool Allows(GameFurniturePlan plan, EntityId piece, EntityId guest)
    {
        if (plan.Block.Sits != null && World.Taken(piece, guest)) return false;  // one place, and somebody has it
        if (Meets(plan, guest)) return true;
        InteractRuntime.Run(plan.Refused, guest, plan.Id);
        return false;
    }

    /// <summary>Whether a player has what a use takes.</summary>
    internal static bool Meets(GameFurniturePlan plan, EntityId guest)
    {
        if (plan.Interaction?.Requires is not { } r) return true;
        if (plan.NeedsItem is { } name && (World.ItemOf(name) is not { } item || World.Carries(guest, item) < r.Count)) return false;
        if (r.Time is { } time && World.IsDay != (time == DayPart.Day)) return false;
        if (plan.When is { } when && !when.Any(s => PlayerStates.Is(guest, s))) return false;
        if (plan.Unless is { } unless && unless.Any(s => PlayerStates.Is(guest, s))) return false;
        if (r.If is not { } check) return true;
        var allowed = false;
        ModInvoke.Run(plan.Live, () => allowed = check((Players.Available ? Players.Find(guest) : null) ?? new Player { Entity = guest }), "a furniture check");
        return allowed;  // one that throws lets nobody through, and its mod's log says so
    }

    // The game has accepted it. Offers calls this as the block's mod.
    private static void Used(GameFurniturePlan plan, uint item, OfferAccepted a)
    {
        InteractRuntime.Run(plan.Effects, a.Player, plan.Id);
        if (plan.Upgrade is { } upgrade) _ = UpgradeStations.Use(a.Player, a.Entity, upgrade);
        var use = new GameFurnitureUse(a.Player, a.Entity, plan.Id, new ItemId(item));
        foreach (var u in _uses)
            if (u.Block == plan.Id) ModInvoke.Run(u.Owner, () => u.Handler(use), "a GameFurniture.OnUse handler");
    }

    // ---- what there is -------------------------------------------------------------------------------------------------

    internal static GameFurnitureInfo? Of(EntityId entity) =>
        _session == World.Session && Pieces.TryGetValue(entity.Value, out var p) && p.Want != null && Offers.World.Exists(p.Entity) ? InfoOf(p) : null;

    internal static IReadOnlyList<GameFurnitureInfo> Placed(string block) => _session != World.Session ? [] :
        [.. Pieces.Values.Where(p => p.Want?.Id == block && Offers.World.Exists(p.Entity)).OrderBy(p => p.Entity).Select(InfoOf)];

    private static GameFurnitureInfo InfoOf(Piece p)
    {
        var want = p.Want!;
        var (status, why) = p.Why is { } no ? (GameFurnitureStatus.Refused, no) : !p.Settled ? (GameFurnitureStatus.Waiting, null) :
            Offers.StatusAs(want.Prompts, new EntityId(p.Entity)) == OfferStatus.Active ? (GameFurnitureStatus.Ready, (string?)null) :
            (GameFurnitureStatus.Refused, "its prompt was taken off again");
        return new GameFurnitureInfo(new EntityId(p.Entity), want.Id, new ItemId(p.Item), want.Block, want.Interaction, status, why);
    }

    internal static void Note(string key, string text)
    {
        lock (Gate)
            if (!Noted.Add(key)) return;
        BlocksBridge.Log(LogLevel.Warn, text);
    }

    // ---- the capability row --------------------------------------------------------------------------------------------

    /// <summary>The row, from whether prompts can go on a live entity here. Pure.</summary>
    internal static BlockCapabilities.Row RowOf(bool gameplay, string? why) => gameplay
        ? new BlockCapabilities.Row(CapabilityState.Available, CapabilityReason.None, null)
        : new BlockCapabilities.Row(CapabilityState.Unavailable, CapabilityReason.ServiceMissing, $"needs kiln.gameplay{(string.IsNullOrEmpty(why) ? "" : $" ({why})")}");

    internal static void ReportRow()
    {
        try
        {
            var here = Capabilities.Is("kiln.gameplay");
            var row = RowOf(here, here ? null : Capabilities.Get("kiln.gameplay").ReasonText);
            Capabilities.Report(GameFurniture.Capability, row.State, row.Reason, row.Text);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            // no capability table in this process (a tool, a test without a harness)
        }
    }

    /// <summary>Tests: as in a new process.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            Plans.Clear();
            Watched.Clear();
            Noted.Clear();
            _uses = [];
            _dirty = false;
            _tick?.Dispose();
            _seen?.Dispose();
            (_tick, _seen) = (null, null);
        }
        Leave();
        ResetStorage();
        Looks = 0;
        _world = null;
    }
}

/// <summary>The running game.</summary>
internal sealed class GameFurnitureWorld : IFurnitureWorld
{
    public bool Running => Lifecycle.IsServerRunning && Items.Available && Build.Available;
    public bool Ready => Offers.Available;
    public long Session => Lifecycle.ServerSession;
    public int ItemCount => Items.All.Count;
    public IReadOnlyList<(uint Id, string Name)> Catalog() => [.. Items.All.Select(i => (i.Id.Value, i.Name))];
    public uint? ItemOf(string name) => LootRuntime.IdOf(name);
    // kiln.build has the item table from the world's start on; kiln.content's copy is there before the world is read
    public Guid? TemplateOf(uint item)
    {
        if (Build.Available && Build.TemplateOf(item) is { } placed) return placed;
        try
        {
            return NamesReady && Content.ItemData.Get(item) is { } data && data.Get("equipment.placedEntity").Guid is var g && g != Guid.Empty ? g : null;
        }
        catch (Exception e) when (e is KeyNotFoundException or ArgumentException or NotSupportedException or InvalidOperationException) { return null; }
    }

    // as kiln.gameplay sorts them (native/services/gameplay/entities.cpp): by the template's kind
    public EntityCategories CategoryOf(Guid template) => Spawn.Template(template)?.Kind switch
    {
        TemplateKind.Prop => EntityCategories.Prop,
        TemplateKind.Creature => EntityCategories.Creature,
        TemplateKind.Npc => EntityCategories.Npc,
        TemplateKind.Pickup => EntityCategories.Pickup,
        _ => EntityCategories.Other,
    };

    public bool? Hears(EntityCategories categories) => EntitySeen.Hears(categories);
    public IReadOnlyList<EntityId> Placed() => Kiln.World.Find("UsedItem");
    public uint? ItemOn(EntityId piece) => Kiln.World.TryRead<uint>(piece, "UsedItem", out var item) && item is not 0 and not uint.MaxValue ? item : null;
    public Guid? Template(EntityId piece) => ContainerRules.World.Template(piece);
    public byte[]? Seat(SpotBlock spot, out string why) => GameFurnitureParts.Seat(spot, out why);

    public bool Taken(EntityId piece, EntityId except) => Players.Available && Players.All.Any(p => p.InGame && !p.Entity.IsNone && p.Entity != except &&
        PlayerStates.Read(p.Entity)?.Action is { Host: var host } && host == piece);

    public int Carries(EntityId player, uint item) => Items.Read(player)?.Count(new ItemId(item)) ?? 0;
    public bool? IsDay => Time.Available && Time.TryGetState(out var t) ? t.IsDay : null;

    // ---- storage

    public bool Hosts => Client.IsDedicatedServer || Client.IsHosting;
    public bool Dedicated => Client.IsDedicatedServer;
    public LoadingSave? Reading => SavesRuntime.Reading;
    public bool NamesReady => Content.Ready && Content.GameDataAvailable;
    public int NameCount => Content.Items.Count;
    public IReadOnlyList<(uint Id, string Name)> Names() => [.. Content.Items.Select(i => (i.Id, i.Name))];

    public string? Unfit(Guid template) => Content.Templates.Get(template) is not { } t ? "its template can't be read"
        : Compiler.HasComponent(t, "InventorySetup") ? "it has an inventory of its own from the game"
        : Compiler.HasComponent(t, "InteractionOfferRuntime") ? GameFurnitureRuntime.OwnPrompt : null;

    public GameFurnitureParts.Storage? Chest(int slots, out string why) => GameFurnitureParts.Chest(slots, out why);

    public string? Keep(IReadOnlyList<SavedFurniture> pieces)
    {
        if (pieces.Count == 0) return SavesFurnitureNative.Set(pieces, []);  // forget the rules even when registries are gone
        var boxes = new List<(Guid, int)>();
        foreach (var (item, slots) in GameFurnitureParts.Boxes)
            if (ItemOf(item) is { } id && TemplateOf(id) is { } template) boxes.Add((template, slots));
        // one is not enough: what doesn't fit the largest box would be a chest with too few slots
        return boxes.Count == GameFurnitureParts.Boxes.Length ? SavesFurnitureNative.Set(pieces, boxes)
            : $"{GameFurnitureParts.Boxes.Length - boxes.Count} of the game's storage boxes are not in this game build";
    }

    public bool StorageReady(EntityId piece) => Flag(piece, "InventorySetup", static p => p.ReadyAt) == true && Items.Read(piece) is { AvailableSlots: > 0 };
    public bool? Empty(EntityId piece) => Flag(piece, "InventoryEmptyState", static p => p.EmptyAt);
    public string? Stopped => SavesFurnitureNative.Off();
    public bool Watch(EntityId piece, bool on) => SavesFurnitureNative.Track(piece.Value, on);

    private GameFurnitureParts.Storage? _layout;

    private bool? Flag(EntityId piece, string component, Func<GameFurnitureParts.Storage, int> at)
    {
        if ((_layout ??= GameFurnitureParts.Chest(8, out _)) is not { } layout) return null;
        Span<byte> value = stackalloc byte[1];
        return Kiln.World.TryReadAt(piece, component, at(layout), value) ? value[0] != 0 : null;
    }

    public void Set(EntityId piece, GameFurniturePlan plan, GameFurniturePlan? before)
    {
        FurnitureStorage holds = plan.Block.Holds!, had = before?.Block.Holds ?? new();
        if (before != null && before.Mod != plan.Mod)  // the other mod's settings go with it
        {
            if (had.Accepts != null) Said(ContainerRules.SetAccepts(piece, null, before.Mod, keep: false));
            if (had.Stock) Said(ContainerRules.SetStock(piece, null, before.Mod, keep: false));
            if (had.AreaDeposit) Said(ContainerRules.SetDeposit(piece, null, before.Mod, keep: false));
            had = new();
        }
        if ((holds.Accepts ?? had.Accepts) != null) Said(ContainerRules.SetAccepts(piece, holds.Accepts, plan.Mod, keep: false));
        if (holds.Stock || had.Stock) Said(ContainerRules.SetStock(piece, holds.Stock ? true : null, plan.Mod, keep: false));
        if (holds.AreaDeposit || had.AreaDeposit) Said(ContainerRules.SetDeposit(piece, holds.AreaDeposit ? true : null, plan.Mod, keep: false));
        if (plan.Title is { } title) Name(piece, plan, title, before?.Title);

        void Said(ContainerChange c)
        {
            if (!c.Done) GameFurnitureRuntime.Note($"rule|{plan.Id}|{c.Message}", $"game furniture: {plan.Id}: {c.Message}");
        }
    }

    // The window's title is the piece's name, as with a container's (ContainerRuntime). There is no record of who had it before: the save keeps this name for a
    // piece that holds something and forgets it for an empty one (SavedFurniture.Title), so one without a name gets it each time it comes.
    private static void Name(EntityId piece, GameFurniturePlan plan, string title, string? before)
    {
        if (!Items.ContainerNamesAvailable || !Items.ContainerRenameAvailable) return;
        try
        {
            if (Items.ContainerName(piece) is { Length: > 0 } now && (now != before || now == title)) return;  // a player's, or another mod's
            Items.SetContainerName(piece, title).ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully || !t.Result) Unnamed(t.Exception?.GetBaseException().Message ?? "the game did not take it");
            }, TaskScheduler.Default);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or KeyNotFoundException) { Unnamed(e.Message); }

        void Unnamed(string why) => GameFurnitureRuntime.Note($"title|{plan.Id}", $"game furniture: {plan.Id}: a piece did not get its title \"{title}\": {why}");
    }

    public void Look(string mod, Guid template, string block, IReadOnlyList<LookRule>? looks) => ContainerLooks.SetKind(mod, template, block, looks);
}
