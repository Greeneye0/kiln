// SPDX-License-Identifier: MIT
// PlayerRules.LootReach and InstantPickup (1.0): a player's reach and instant pickup go to kiln.items' loot pass, and the
// corpses, the world's chests and the wild plants within the player's reach are collected by Kiln, on the tick thread. Ported
// from Greeneye0's Auto Loot (MIT, Copyright (c) 2026 Greeneye0): the offer is accepted first (the scene's things appear
// only then), half a second to fill, then the game's own loot request with its interaction and lock checks on, so the
// game's locks and permissions stand and nothing is duplicated. What the filters leave is judged before anything is
// touched: a container with nothing in it for the player is not even opened. One whose random loot the game has yet to roll
// shows only what it always holds (an enemy's materials), so that says nothing about the rest: it is opened and judged after
// the roll (Greeneye0's Auto Loot 1.5.1, roll_rule.h). Kiln takes nothing a quest, a collection or the
// map notes (its request carries no note, so the game would count nothing), nothing from player-built storage or a lost
// backpack, opens no locked chest and pulls up no planted crop.
namespace Kiln;

/// <summary>What the collector reads of one entity's interaction offer.</summary>
internal readonly record struct LootOffer(bool Active, uint Id, uint Verb, uint AcceptedId, uint AcceptedBy);

/// <summary>What the collector needs of the game, so tests stand in for it.</summary>
internal interface ILootCollectWorld
{
    /// <summary>Null when Kiln can collect here, else why not.</summary>
    string? Unavailable();
    /// <summary>A new pass: what was read for the last one is stale.</summary>
    void NewPass();
    /// <summary>Whether the player may collect now: in the game, alive, may edit the world.</summary>
    bool MayCollect(EntityId player);
    /// <summary>The player runs an action (a swing, a grappling hook) that accepting an offer would interrupt.</summary>
    bool Busy(EntityId player);
    /// <summary>The entities the source may collect from, within the radius of the player, nearest first.</summary>
    IReadOnlyList<EntityId> Near(EntityId player, LootSources source, double radius);
    /// <summary>Whether the entity is still loot of this source that Kiln may take (not a lost backpack, not locked, not
    /// planted, not taken already).</summary>
    bool Takeable(EntityId entity, LootSources source);
    LootOffer? Offer(EntityId entity);
    /// <summary>The entity's stacks as a number that changes when they change; 0 when it holds none.</summary>
    ulong Contents(EntityId entity);
    Task<IReadOnlyList<LootKnowledge>?> Knowledge(EntityId entity, EntityId player);
    void Accept(EntityId player, EntityId entity, uint offerId);
    void Loot(EntityId player, EntityId entity, uint offerId);
    /// <summary>Whether the filters leave this player anything in the entity (true when it is not known what it holds). With
    /// <paramref name="take"/> the player's next loot of it, sent now, takes only that.</summary>
    bool Wants(EntityId player, EntityId entity, LootSources source, bool take);
    /// <summary>The game still has random loot to put into it: it does so when somebody opens it.</summary>
    bool ToRoll(EntityId entity);
    /// <summary>Whether the filters could let this player have anything at all from this source.</summary>
    bool WantsAny(EntityId player, LootSources source);
    /// <summary>The game has given its loot out already and it is about to go.</summary>
    bool Taken(EntityId entity);
    /// <summary>Asks <see cref="LootCollector.Refuse"/> about every loot request before the game sees it, the players' own
    /// included, until disposed. Null: this build cannot.</summary>
    IDisposable? AskAboutLoot();
    /// <summary>What the player carries as a number that changes when it changes.</summary>
    ulong Carries(EntityId player);
    /// <summary>A number that changes when a filter is set or taken away.</summary>
    ulong Filters { get; }
    IDisposable? AddTick(Action<ulong> step);
    long Millis { get; }
}

internal static class LootCollector
{
    internal const ulong PassSteps = 6;  // about a quarter of a second
    internal const long KnowledgeMs = 6000, AcceptMs = 2000, SettleMs = 500, SentMs = 2000, PlantAgainMs = 120_000;
    internal const long RollMs = 2000;            // an opened container whose random loot is still to come is given this long
    internal const long CountedAgainMs = 60_000;  // a quest moves on: what it counts is asked again
    internal const long TurnMs = 5000;            // a player who walked off in the middle keeps nobody else waiting longer
    internal const long TheirsMs = 60_000;        // a chest another player opened by hand is theirs this long
    internal const long BagsAgainMs = 5000;       // what stayed behind is tried again when the bags changed, not more often
    internal const long NoPlantMs = 2000;         // what a player can use and is no ripe wild plant is looked at again then
    internal const int MaxTries = 4;
    internal const int MaxAsking = 32;            // knowledge reads waiting at once; kiln.items holds 64 for every mod together

    internal enum Phase { Asking, Ready, Accepting, Settling, Sent, Done, Counted }

    internal sealed class Attempt
    {
        public required LootSources Source;
        public Phase Phase;
        public Task<IReadOnlyList<LootKnowledge>?>? Knowledge;
        public long Since;
        public uint OfferId;
        public ulong Contents, Bags, Filters;  // when it was last left: another try waits for one of them to change
        public long Theirs;  // since when another player has it open by hand; 0: nobody
        public int Tries;
        public bool Opened;  // the game let this player in once: what it had to roll is asked for no second time
        public long Seen;
    }

    private static readonly Dictionary<EntityId, LootReachRule> Reaches = new();
    internal static readonly Dictionary<(EntityId Player, EntityId Entity), Attempt> Attempts = new();
    private static IDisposable? _tick;
    private static ulong _next;
    private static readonly HashSet<EntityId> NoPlants = [];              // doors, stations, crops: most of what has an offer
    private static long _noPlantsUntil;
    private static int _asking;                                           // this pass: knowledge reads waiting
    private static readonly Dictionary<EntityId, EntityId> Turns = new();  // this pass: whose request is under way, by entity
    // The plants Kiln asked for, and the last request the game was let see for each (By None: not yet one).
    internal static readonly Dictionary<EntityId, (long At, ulong Step, EntityId By)> Given = new();
    private static IDisposable? _loots;
    internal static ILootCollectWorld World = new KilnLootCollectWorld();

    /// <summary>Why <c>lootCollectUnavailable</c>: null when Kiln can collect here.</summary>
    internal static bool Available => World.Unavailable() is null;

    /// <summary>The player's collecting reach in force; null or without a corpse, chest or plant number ends it.</summary>
    internal static void Set(EntityId player, LootReachRule? reach)
    {
        if (reach is { Collects: true }) Reaches[player] = reach;
        else
        {
            Reaches.Remove(player);
            foreach (var key in Attempts.Keys.Where(k => k.Player == player).ToArray()) Attempts.Remove(key);
        }
        if (Reaches.Count > 0) _tick ??= World.AddTick(Step);
        else
        {
            _tick?.Dispose();
            _tick = null;
            Attempts.Clear();
        }
        if (Reaches.Values.Any(static r => r.Plants is not null)) _loots ??= World.AskAboutLoot();
        else
        {
            _loots?.Dispose();
            _loots = null;
            Given.Clear();
        }
    }

    // The game moves a container's stacks, but it makes a plant's yield anew for every request that reaches it before it is
    // gone, and a player's own key press can meet Kiln's request (their screen still shows the plant). Of the requests for a
    // plant Kiln asked for, one goes through.
    internal static bool Refuse(EntityId entity, EntityId player, ulong step)
    {
        if (!Given.TryGetValue(entity, out var last)) return false;
        var now = World.Millis;
        if (World.Taken(entity) || last.By != EntityId.None && (last.Step == step || last.By == player && now - last.At < SentMs)) return true;
        Given[entity] = (now, step, player);
        return false;
    }

    internal static bool Ticking => _tick is not null;

    /// <summary>A new world: entity ids start again.</summary>
    internal static void Forget()
    {
        Reaches.Clear();
        Attempts.Clear();
        NoPlants.Clear();
        _noPlantsUntil = 0;
        Given.Clear();
        _tick?.Dispose();
        _tick = null;
        _loots?.Dispose();
        _loots = null;
        _next = 0;
    }

    internal static void Step(ulong step)
    {
        if (step < _next) return;
        _next = step + PassSteps;
        var now = World.Millis;
        World.NewPass();
        Turns.Clear();
        if (now >= _noPlantsUntil)
        {
            NoPlants.Clear();
            _noPlantsUntil = now + NoPlantMs;
        }
        _asking = 0;
        foreach (var (key, a) in Attempts)
        {
            if (a.Phase == Phase.Asking && a.Knowledge is { IsCompleted: false }) _asking++;
            if (a.Phase is Phase.Accepting or Phase.Settling or Phase.Sent && now - a.Since < TurnMs) Turns[key.Entity] = key.Player;
        }
        foreach (var (player, reach) in Reaches.ToArray())
        {
            if (!World.MayCollect(player)) continue;
            var busy = World.Busy(player);
            if (reach.Corpses is { } c) Around(player, LootSources.Corpses, c, busy, now);
            if (reach.Chests is { } h) Around(player, LootSources.Chests, h, busy, now);
            if (reach.Plants is { } p && _loots is not null) Around(player, LootSources.Plants, p, busy, now);
        }
        // what a player walked away from, or what is gone, is forgotten after a while
        foreach (var (key, a) in Attempts.ToArray())
            if (now - a.Seen > (a.Source == LootSources.Plants ? PlantAgainMs : PlantAgainMs * 5)) Attempts.Remove(key);
        foreach (var (plant, last) in Given.ToArray())
            if (now - last.At > PlantAgainMs) Given.Remove(plant);
    }

    private static void Around(EntityId player, LootSources source, double radius, bool busy, long now)
    {
        foreach (var entity in World.Near(player, source, radius))
        {
            var key = (player, entity);
            if (!Attempts.TryGetValue(key, out var a))
            {
                if (_asking >= MaxAsking) continue;  // the nearest first, the rest next time
                if (source == LootSources.Plants && NoPlants.Contains(entity)) continue;
                if (!World.Takeable(entity, source))
                {
                    if (source == LootSources.Plants) NoPlants.Add(entity);
                    continue;
                }
                _asking++;
                Attempts[key] = new Attempt { Source = source, Phase = Phase.Asking, Knowledge = World.Knowledge(entity, player), Since = now, Seen = now };
                continue;
            }
            // a plant that grew back is a new one
            if (source == LootSources.Plants && a.Phase == Phase.Done && now - a.Since > PlantAgainMs)
            {
                Attempts.Remove(key);
                continue;
            }
            a.Seen = now;
            Advance(player, entity, a, busy, now);
        }
    }

    private static void Advance(EntityId player, EntityId entity, Attempt a, bool busy, long now)
    {
        switch (a.Phase)
        {
            case Phase.Asking:
                if (!a.Knowledge!.IsCompleted)
                {
                    if (now - a.Since > KnowledgeMs) Attempts.Remove((player, entity));
                    return;
                }
                var known = a.Knowledge.IsCompletedSuccessfully ? a.Knowledge.Result : null;
                a.Knowledge = null;
                if (known is null) Attempts.Remove((player, entity));  // asked again on a later pass
                // left for the player: the game notes it when they take it themselves, a request of Kiln's carries no note
                else (a.Phase, a.Since) = (known.Count > 0 ? Phase.Counted : Phase.Ready, now);
                return;

            case Phase.Counted:
                if (now - a.Since > CountedAgainMs) Attempts.Remove((player, entity));
                return;

            case Phase.Ready:
                if (busy || OthersTurn(player, entity) || !World.Takeable(entity, a.Source)) return;
                if (!World.Wants(player, entity, a.Source, take: false) && !Unrolled(player, entity, a))
                {
                    Leave(player, entity, a, now);  // nothing in it for this player: not even opened
                    return;
                }
                if (World.Offer(entity) is not { Active: true } offer || TheirsByHand(player, entity, a, offer, now)) return;
                World.Accept(player, entity, offer.Id);
                Turns[entity] = player;
                (a.Phase, a.OfferId, a.Since) = (Phase.Accepting, offer.Id, now);
                return;

            case Phase.Accepting:
                if (Ours(player, entity, a)) (a.Phase, a.Since, a.Opened) = (Phase.Settling, now, true);
                else if (now - a.Since > AcceptMs) Again(player, entity, a, now);
                return;

            case Phase.Settling:
                if (now - a.Since < SettleMs) return;  // a chest's loot, a quest's item: put in only once accepted
                if (a.Source != LootSources.Plants && now - a.Since < RollMs && World.ToRoll(entity)) return;
                // empty for now, or nothing in it for this player: no request, so the game never takes it for looted
                if (!World.Takeable(entity, a.Source) || (a.Source != LootSources.Plants && World.Contents(entity) == 0) ||
                    !World.Wants(player, entity, a.Source, take: true))
                {
                    Leave(player, entity, a, now);
                    return;
                }
                if (!Ours(player, entity, a))  // somebody opened it since: it is theirs now
                {
                    Again(player, entity, a, now);
                    return;
                }
                a.Contents = World.Contents(entity);
                if (a.Source == LootSources.Plants && !Given.ContainsKey(entity)) Given[entity] = (now, 0, EntityId.None);
                World.Loot(player, entity, a.OfferId);
                (a.Phase, a.Since) = (Phase.Sent, now);
                return;

            case Phase.Sent:
                if (now - a.Since < SentMs) return;
                var left = World.Contents(entity);
                // nothing moved (full bags): wait for a change; something moved: it may take the rest
                if (left == 0 || left == a.Contents) Leave(player, entity, a, now);
                else Again(player, entity, a, now);
                return;

            case Phase.Done:
                if (a.Source == LootSources.Plants) return;
                var holds = World.Contents(entity);
                if (holds == 0) a.Contents = 0;
                else if (holds != a.Contents || World.Filters != a.Filters ||
                         (now - a.Since > BagsAgainMs && World.Carries(player) != a.Bags))
                    (a.Phase, a.Tries) = (Phase.Ready, 0);
                return;
        }
    }

    // What shows is not all of it, and the filters may want some of the rest: worth opening, once.
    private static bool Unrolled(EntityId player, EntityId entity, Attempt a) =>
        a.Source != LootSources.Plants && !a.Opened && World.ToRoll(entity) && World.WantsAny(player, a.Source);

    // What is still in it stays until it, the player's bags or the filters change.
    private static void Leave(EntityId player, EntityId entity, Attempt a, long now)
    {
        (a.Phase, a.Since, a.Contents, a.Filters) = (Phase.Done, now, World.Contents(entity), World.Filters);
        a.Bags = a.Contents == 0 ? 0 : World.Carries(player);
    }

    private static void Again(EntityId player, EntityId entity, Attempt a, long now)
    {
        if (++a.Tries >= MaxTries) Leave(player, entity, a, now);
        else (a.Phase, a.Since) = (Phase.Ready, now);
    }

    // The offer this attempt accepted is still the one the game let in last, and for this player.
    private static bool Ours(EntityId player, EntityId entity, Attempt a) =>
        World.Offer(entity) is { } o && o.AcceptedId == a.OfferId && o.AcceptedBy == player.Value;

    // A chest another player opened with their own hands is not emptied in front of them.
    private static bool TheirsByHand(EntityId player, EntityId entity, Attempt a, LootOffer offer, long now)
    {
        var by = new EntityId(offer.AcceptedBy);
        if (a.Source != LootSources.Chests || by == EntityId.None || by == player ||
            (Attempts.TryGetValue((by, entity), out var other) && other.OfferId == offer.AcceptedId))
        {
            a.Theirs = 0;
            return false;
        }
        if (a.Theirs == 0) a.Theirs = now;
        return now - a.Theirs < TheirsMs;
    }

    // Another player is at it: the game gives a container to whoever accepted it last, so nobody else accepts until the
    // first one's loot request has been answered (their filters apply to that request).
    private static bool OthersTurn(EntityId player, EntityId entity) => Turns.TryGetValue(entity, out var who) && who != player;
}

/// <summary>What the collector reads and asks of the running game.</summary>
internal sealed class KilnLootCollectWorld : ILootCollectWorld
{
    private const uint Harvest = 0x5e09f8d2, Pick = 0x02e92eeb;  // offer verb ids (Collect is OfferVerbs.Collect)
    // kiln-game-value: kept: keen::ecs::Inventory is 8 stacks of 12 bytes, as kiln.items reads it (items.cpp); the component's size is checked before a read (1.0 loot lane)
    private const int Stacks = 8, StackBytes = 12;               // keen::ecs::Inventory

    private static readonly ReflectedShape OfferShape = new("keen::ecs::InteractionOfferRuntime", ("isOffered", 1), ("isDisabled", 1),
        ("defaultVerbId.value", 4), ("overrideVerbLocaId.value", 4), ("offerId", 4), ("lastAcceptData.offerId", 4), ("lastAcceptData.guestId.id", 4));
    private static readonly ReflectedShape LockShape = new("keen::ecs::InteractionLock", ("requiredItem.value", 4), ("enableWaterLock", 1),
        ("enableToggleLock", 1), ("enableBuffLock", 1), ("enableDaytimeLock", 1));
    private static readonly ReflectedShape UsedShape = new("keen::ecs::DynamicInteractionLock", ("itemUsed", 1));
    private static readonly ReflectedShape TakenShape = new("keen::ecs::DestroyOnLoot", ("shouldDestroy", 1));
    private static readonly ReflectedShape NodeShape = new("keen::ecs::SceneLootNodeId", ("id.value", 4));

    private readonly Dictionary<LootSources, List<(EntityId Id, WorldPosition At)>> _found = new();

    private readonly Dictionary<EntityId, ulong> _bags = new();

    public void NewPass()
    {
        _found.Clear();
        _bags.Clear();
        _yields.Clear();
    }

    public long Millis => Environment.TickCount64;

    public IDisposable? AddTick(Action<ulong> step) => ServiceTick.Add("kiln.rules loot", (in TickInfo t) => step(t.Step));

    public string? Unavailable()
    {
        if (!Capabilities.Is("gameplay.emit")) return "gameplay.emit is off";
        if (!Capabilities.Is(EntitySet.Capability)) return "world.find is off";
        if (!Capabilities.Is(Kiln.Loot.KnowledgeCapability)) return "items.loot.knowledge is off";
        if (!Kiln.World.HasTemplateReads) return "kiln.world has no template reads";
        foreach (var shape in (ReflectedShape[])[OfferShape, LockShape, UsedShape, TakenShape, NodeShape])
            if (shape.Get().Why is { } why) return why;
        return null;
    }

    public bool MayCollect(EntityId player)
    {
        var p = Players.Find(player);
        return p is not null && (!p.PermissionsKnown || (p.Permissions & PlayerPermissions.EditWorld) != 0) &&
            !PlayerStates.Is(player, PlayerStateId.Dead);
    }

    public bool Busy(EntityId player)
    {
        // keen::ecs::Actor starts with its current action; 0 there: none
        Span<byte> action = stackalloc byte[4];
        return Kiln.World.TryReadAt(player, "Actor", 0, action) && BitConverter.ToUInt32(action) != 0;
    }

    public IReadOnlyList<EntityId> Near(EntityId player, LootSources source, double radius)
    {
        var component = source switch
        {
            LootSources.Corpses => "DestroyOnLoot",
            LootSources.Chests => "RandomLoot",
            _ => "InteractionOfferRuntime",
        };
        // one pass over the entity map and one read of each position for each source, shared by every player of this pass
        if (!_found.TryGetValue(source, out var all))
        {
            _found[source] = all = [];
            foreach (var e in Kiln.World.Find(component))
                if (Kiln.World.TryGetPosition(e, out var at)) all.Add((e, at));
        }
        if (!Kiln.World.TryGetPosition(player, out var me)) return [];
        var near = new List<(EntityId Id, double Metres)>();
        foreach (var (id, at) in all)
            if (id != player && at.DistanceTo(me) is var metres && metres <= radius) near.Add((id, metres));
        near.Sort(static (a, b) => a.Metres.CompareTo(b.Metres));
        return near.ConvertAll(static n => n.Id);
    }

    public bool Takeable(EntityId e, LootSources source)
    {
        if (Kiln.World.Has(e, "Actor") || Taken(e) || Locked(e)) return false;
        switch (source)
        {
            case LootSources.Corpses:
                return Kiln.World.Has(e, "DestroyOnLoot") && Kiln.World.Has(e, "Inventory") && !LostBackpack(e);
            case LootSources.Chests:
                return Kiln.World.Has(e, "RandomLoot") && Kiln.World.Has(e, "Inventory") && !Kiln.World.Has(e, "DestroyOnLoot") &&
                    Read(e, "SceneLootNodeId", NodeShape, 0) is > 0;
            default:
                if (Offer(e) is not { } offer || (offer.Verb != Harvest && offer.Verb != Pick && offer.Verb != OfferVerbs.Collect)) return false;
                // a planted crop (any stage of it) is the player's to harvest: the game pulls a young one up
                return !Kiln.World.Has(e, "DynamicGrowth") && !Kiln.World.Has(e, "DynamicUpgrade") && !Kiln.World.Has(e, "DespawnLink") &&
                    !Kiln.World.Has(e, "OwnerRelationship") && !Kiln.World.Has(e, "RandomLoot") &&
                    !(Kiln.World.Has(e, "InteractionToggle") && Kiln.World.Has(e, "DestroyOnState"));  // a switch that breaks
        }
    }

    public LootOffer? Offer(EntityId e)
    {
        var shape = OfferShape.Get();
        if (shape.Why is not null) return null;
        Span<byte> bytes = stackalloc byte[shape.Size];
        if (!Kiln.World.TryReadAt(e, "InteractionOfferRuntime", 0, bytes)) return null;
        var o = shape.Offsets;
        var own = BitConverter.ToUInt32(bytes[o[3]..]);
        return new LootOffer(bytes[o[0]] != 0 && bytes[o[1]] == 0, BitConverter.ToUInt32(bytes[o[4]..]),
            own != 0 ? own : BitConverter.ToUInt32(bytes[o[2]..]), BitConverter.ToUInt32(bytes[o[5]..]), BitConverter.ToUInt32(bytes[o[6]..]));
    }

    public ulong Contents(EntityId e)
    {
        Span<byte> bytes = stackalloc byte[Stacks * StackBytes];
        if (!Kiln.World.TryReadAt(e, "Inventory", 0, bytes)) return 0;
        ulong hash = 0;
        for (var i = 0; i < Stacks; i++)
        {
            var item = BitConverter.ToUInt32(bytes[(i * StackBytes)..]);
            var count = BitConverter.ToUInt32(bytes[(i * StackBytes + 4)..]);
            if (item != 0 && count != 0) hash = unchecked((hash ^ ((ulong)item << 32 | count)) * 0x100000001b3UL) | 1;
        }
        return hash;
    }

    public Task<IReadOnlyList<LootKnowledge>?> Knowledge(EntityId entity, EntityId player)
    {
        try { return Kiln.Loot.Ask(0, entity, player); }
        catch (Exception x) when (x is KilnUnavailableException or ArgumentException)
        {
            return Task.FromResult<IReadOnlyList<LootKnowledge>?>(null);  // asked again later
        }
    }

    public void Accept(EntityId player, EntityId entity, uint offerId) => Gameplay.Inject.Interact(player, entity, offerId);

    // without the bypass: the game's lock and interaction checks stand, so it goes only to whoever it let in
    public void Loot(EntityId player, EntityId entity, uint offerId) =>
        Gameplay.Inject.Loot(player, entity, offerId, lootAll: true, bypassInteraction: false);

    public bool Wants(EntityId player, EntityId entity, LootSources source, bool take)
    {
        if (!Kiln.Loot.HasFilters) return true;
        if (source != LootSources.Plants) return Kiln.Loot.Wants(entity, player, source, take);
        return Yield(entity) is not { Length: > 0 } items || Kiln.Loot.Wants(entity, player, source, take, items);
    }

    // As the game decides it when somebody opens the container (random_loot_on_interaction): it rolls, then marks it.
    public bool ToRoll(EntityId e) => Kiln.World.Has(e, "RandomLootContainer") && !Kiln.World.Has(e, "RandomLootLock");

    public bool WantsAny(EntityId player, LootSources source) => !Kiln.Loot.LeavesAll(player, source);

    private readonly Dictionary<Guid, uint[]?> _yields = new();

    // What gathering a plant gives: the stacks of its template's drop table, which the game hands out whole. Null when it
    // cannot be read (a plant that breaks into loose items has none): such a plant is taken, and the filters judge the items.
    private uint[]? Yield(EntityId plant)
    {
        if (GameTypes.Find("keen::ecs::DefaultInventory")?.Field("defaultInventory") is not { Type.Size: 16 } table ||
            Kiln.World.ReadTemplateBytes(plant, "DefaultInventory") is not { } b || b.Length < table.Offset + 16)
            return null;
        var id = new Guid(b.AsSpan(table.Offset, 16));
        return _yields.TryGetValue(id, out var known) ? known : _yields[id] = Stacks(id);

        static uint[]? Stacks(Guid table)
        {
            if (GameTypes.Find("keen::ecs::DefaultInventoryResource") is not { } type || type.Field("rootGroup") is not { } root ||
                GameTypes.Find("keen::ecs::DefaultInventoryGroupResource")?.Field("stacks") is not { } stacks ||
                GameTypes.Find("keen::ecs::ItemStackInfoResource") is not { } stack || stack.Field("item") is not { Type.Size: 4 } item ||
                stack.Field("countMax") is not { Type.Size: 4 } most || ReflectedResources.Get(table, type) is not { } resource)
                return null;
            var d = resource.Bytes;
            if (!GameTextData.BlobArray(d, root.Offset + stacks.Offset, stack.Size, out var start, out var count)) return null;
            var items = new List<uint>();
            for (var i = 0; i < count; i++)
            {
                var at = start + i * stack.Size;
                var id = BitConverter.ToUInt32(d, at + item.Offset);
                if (id != 0 && BitConverter.ToUInt32(d, at + most.Offset) != 0) items.Add(id);
            }
            return items.ToArray();
        }
    }

    public ulong Filters => Kiln.Loot.FilterChanges;

    public ulong Carries(EntityId player)
    {
        if (_bags.TryGetValue(player, out var known)) return known;
        ulong hash = 0;
        if (Items.Read(player) is { } bags)
            foreach (var slot in bags.Slots)
                hash = unchecked((hash ^ ((ulong)slot.Item.Value << 32 | (uint)slot.Count)) * 0x100000001b3UL) + 1;
        return _bags[player] = hash;
    }

    private static uint? Read(EntityId e, string component, ReflectedShape shape, int field)
    {
        var l = shape.Get();
        if (l.Why is not null) return null;
        Span<byte> bytes = stackalloc byte[4];
        var size = component == "SceneLootNodeId" ? 4 : 1;
        if (!Kiln.World.TryReadAt(e, component, l.Offsets[field], bytes[..size])) return null;
        return size == 4 ? BitConverter.ToUInt32(bytes) : bytes[0];
    }

    // taken already and waiting to despawn: asking again would hand its loot out a second time
    public bool Taken(EntityId e) => Read(e, "DestroyOnLoot", TakenShape, 0) is > 0;

    public IDisposable? AskAboutLoot()
    {
        IDisposable? on = null;
        RuleZoneRuntime.Neutral(() =>
        {
            try
            {
                // Lowest: what another mod refused is no request the game sees
                on = Events.On<LootEvent>(static e =>
                {
                    if (LootCollector.Refuse(e.Host, e.Guest, e.Step)) e.Cancel();
                }, EventPriority.Lowest);
            }
            catch (KilnUnavailableException x)
            {
                RulesRuntime.Log(LogLevel.Warn, $"loot reach: the loot events are off here ({x.Message}): wild plants are left to the players");
            }
        });
        return on;
    }

    // Locked: needs an item (Kiln never spends one), water, a switch, a buff or a time of day. A chest once opened is filled.
    private static bool Locked(EntityId e)
    {
        if (Kiln.World.Has(e, "RandomLootLock")) return false;
        var l = LockShape.Get();
        if (l.Why is not null) return true;
        if (Kiln.World.ReadTemplateBytes(e, "InteractionLock") is not { } b) return false;  // no lock on its template
        if (b.Length < l.Size) return true;
        var o = l.Offsets;
        if (b[o[1]] != 0 || b[o[2]] != 0 || b[o[3]] != 0 || b[o[4]] != 0) return true;
        return BitConverter.ToUInt32(b, o[0]) != 0 && Read(e, "DynamicInteractionLock", UsedShape, 0) is not > 0;
    }

    // what a player lost by dying is loot only to its owner's hands (Base_LootContainer_Player_LootCorpse_Tombstone)
    private static bool LostBackpack(EntityId e)
    {
        string? name = null;
        try { name = Spawn.Inspect(e)?.TemplateName; }
        catch (Exception x) when (x is KilnUnavailableException or InvalidOperationException or NotSupportedException) { }
        return name is null || name.Contains("tombstone", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("player", StringComparison.OrdinalIgnoreCase);
    }
}
