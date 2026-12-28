// SPDX-License-Identifier: MIT
// Furniture of the game that holds items (GameFurnitureBlock.Holds), the part GameFurnitureRuntime has beside seats and prompts.
//  - In the world a piece gets an inventory's three parts (GameFurnitureParts.Chest) and a chest's prompt. The parts never come off again while the world runs:
//    the inventory's pages would be left behind with everything in them.
//  - In the save a piece that holds something is one of the game's own storage boxes, with the item that placed the piece (kiln.saves, SavesFurnitureNative;
//    docs/re/saves.md). Without the mod, without Kiln and on an older one it is that chest. With the mod it is the piece again as the world is read. An empty
//    piece is saved as the game always saved it.
//  - So kiln.saves has to know the pieces BEFORE the world is read, and only by what the save has: the item's id and the template it places. The names in a
//    block are looked up in kiln.content's item registry, which a dedicated server has some 240 steps before it reads the world. kiln.items' catalog comes a
//    second or two after the read, so nothing here may ask it.
//  - No piece gets an inventory unless kiln.saves has said that it keeps it: what a player puts in can never be more than what the save takes.
//  - A mod that goes while the world runs: its empty pieces lose their prompt, the filled ones stay the chests they are until the world is read again, and are
//    boxes then.
namespace Kiln;

internal static partial class GameFurnitureRuntime
{
    internal const string ABox = "it stands there as one of the game's storage boxes: it held items while no mod gave it storage. It is itself again when the world is loaded the next time";
    internal const string StillFull = "it still holds items: take them out, or load the world again";
    internal const string NotKept = "what it holds could not be kept yet: it gets its storage when the world is loaded the next time";
    private const int LookAgainFull = 300, ReadySteps = 60;

    private static volatile bool _storeDirty;
    private static bool _storeUsed, _listening;
    private static int _storeNames = -1;
    private static string? _storeOff;
    private static LoadingSave? _unready;  // the save a dedicated server will read, chosen before the registries were there
    private static Dictionary<uint, Guid> _stored = new();  // exact item/template pairs accepted by the save
    private static readonly Dictionary<uint, string> _notStored = new();  // and the ones it can't, with the reason
    private static readonly Dictionary<(string Mod, string Block), HashSet<Guid>> _looks = new();

    // A block with storage was defined: from now on Kiln wants to know before a world is read.
    private static void StorageAsked()
    {
        _storeDirty = true;
        if (_listening) return;
        _listening = true;
        SavesRuntime.Loading += BeforeRead;
    }

    /// <summary>The game is about to read a world: the last moment to say which pieces hold items for a hosted game, which reads it in the step it chooses it.
    /// A dedicated server knows its save before its registries are there and reads it some 240 steps later: <see cref="StepStorage"/> says it in between.</summary>
    internal static void BeforeRead(LoadingSave save)
    {
        if (!_storeDirty) return;
        if (World.NamesReady || ClearingStorage()) StoreRules(World);
        else if (World.Dedicated) _unready = save;
        else TooEarly(save);
    }

    private static void TooEarly(LoadingSave save) => BlocksBridge.Log(LogLevel.Warn, "game furniture: the registries were not ready as the game read world " +
        $"{save.World}: furniture that held items stays a storage box, with everything in it, until the world is loaded again");

    // On a server, each step: when a block came or went, and when another mod brought items.
    private static void StepStorage(IFurnitureWorld w, ulong step)
    {
        if (!_storeDirty && !(_storeUsed && step % ResolveEvery == 0 && w.NamesReady && w.NameCount != _storeNames)) return;
        if (_unready is { } save && !ReferenceEquals(w.Reading, save))
        {
            _unready = null;
            TooEarly(save);
        }
        if (w.Hosts && (w.NamesReady || ClearingStorage())) StoreRules(w);
    }

    private static bool ClearingStorage()
    {
        lock (Gate) return _storeUsed && !Plans.Values.Any(p => p.Slots != null);
    }

    /// <summary>Tells kiln.saves which pieces hold items: all of them, each time.</summary>
    private static void StoreRules(IFurnitureWorld w)
    {
        GameFurniturePlan[] plans;
        lock (Gate)
        {
            _storeDirty = false;
            plans = [.. Plans.Values.OrderBy(p => p.Order)];
        }
        _unready = null;
        _storeNames = w.NamesReady ? w.NameCount : -1;
        _notStored.Clear();
        _stored.Clear();  // a refused update must never authorize storage from the preceding rules
        var pieces = new List<SavedFurniture>();
        string? off = null;
        if (plans.Any(p => p.Block.Holds != null))
        {
            var names = w.Names();
            var made = new Dictionary<int, GameFurnitureParts.Storage?>();
            foreach (var (item, (plan, template)) in Named(plans, names, w, tell: false))
            {
                if (plan.Slots is not { } slots) continue;  // a later block makes it something else
                if (w.Unfit(template) is { } no)
                {
                    _notStored[item] = no;
                    continue;
                }
                if (!made.TryGetValue(slots, out var parts))
                {
                    made[slots] = parts = w.Chest(slots, out var why);
                    if (parts == null) off = why;
                }
                if (parts != null) pieces.Add(parts.Saved(template, item, slots, plan.Title));
            }
        }
        if (pieces.Count == 0 && !_storeUsed)
        {
            _storeOff = off;
            return;
        }
        off ??= w.Keep(pieces);
        _storeOff = off;
        if (off != null)
        {
            Note($"store|{off}", $"game furniture: no piece gets storage here, so none can lose what it holds: {off}");
            return;
        }
        _storeUsed = true;
        _stored = pieces.ToDictionary(p => p.Item, p => p.Template);
    }

    private static Dictionary<uint, (GameFurniturePlan Plan, Guid Template)> Named(GameFurniturePlan[] plans, IReadOnlyList<(uint Id, string Name)> names, IFurnitureWorld w, bool tell)
    {
        var rules = new Dictionary<uint, (GameFurniturePlan Plan, Guid Template)>();
        foreach (var plan in plans)
            foreach (var named in plan.Block.Pieces)
            {
                var places = 0;
                foreach (var item in RarityRollRuntime.Match(plan.Mod, named.Value, names, w.ItemOf))
                {
                    if (w.TemplateOf(item) is not { } template) continue;  // an item that places nothing
                    places++;
                    if (tell && rules.TryGetValue(item, out var held) && held.Plan.Mod != plan.Mod)
                        Note($"both|{item}|{held.Plan.Id}|{plan.Id}", $"game furniture: {DisplayNames.Item(item, null).Name} is named by {held.Plan.Id} and {plan.Id}; {plan.Id}, defined later, counts");
                    rules[item] = (plan, template);
                }
                if (tell && places == 0 && names.Count > 0) Note($"none|{plan.Id}|{named.Value}", $"game furniture: {plan.Id}: \"{named.Value}\" names no piece of furniture the game has (yet)");
            }
        return rules;
    }

    // ---- one piece -----------------------------------------------------------------------------------------------------

    // The inventory on a piece that has none, then what it is set to. Null: it is there, on to the prompt; else what Advance answers.
    private static bool? Store(IFurnitureWorld w, Piece p, GameFurniturePlan want, EntityId entity)
    {
        if (!_stored.TryGetValue(p.Item, out var saved)) return Refuse(p, _storeOff ?? _notStored.GetValueOrDefault(p.Item) ?? NotKept);
        if (w.Template(entity) != saved) return Refuse(p, "the piece has a different template from the one its item places");
        if (w.Stopped is { } stopped) return Refuse(p, stopped);
        if (!Watch(w, p)) return Refuse(p, "the game could not protect this piece from undo");
        if (!Offers.World.Has(p.Entity, GameFurnitureParts.Inventory))
        {
            if (p.Asked == AllParts)
            {
                if (++p.Waited <= LandSteps) return Later(p, 1);
                if (++p.Tries >= MaxTries) return Refuse(p, "its storage did not land: the game did not take it");
            }
            if (w.Chest(want.Slots!.Value, out var why) is not { } parts) return Refuse(p, why);
            // A queued change may still fail in the game's command buffer. At a retry, check
            // each prerequisite on the actual piece again before asking for the setup.
            p.Asked = 0;
            for (var i = 0; i < parts.Parts.Count; i++)
            {
                var (kind, bytes) = parts.Parts[i];
                if (!Offers.World.Has(p.Entity, kind))
                {
                    var rc = Offers.World.Change(0, p.Entity, kind, bytes, true);
                    if (rc == QueueFull) return Later(p, RetrySteps);
                    if (rc != 0) return Refuse(p, $"its storage was refused (kiln error {rc})");
                }
                p.Asked |= 1 << i;
            }
            p.Waited = 0;
            return Later(p, 1);
        }
        if (!w.StorageReady(entity)) return ++p.Waited > ReadySteps ? Refuse(p, "the game did not set its storage up") : Later(p, 1);
        w.Set(entity, want, null);
        return null;
    }

    private const int AllParts = 0b111;

    // Another block, or none, counts for a piece that has storage. Null: it is as the rest of TakeOff wants it.
    private static bool? LeaveStorage(IFurnitureWorld w, Piece p, EntityId entity)
    {
        if (p.Phase is Phase.Leaving or Phase.Clearing) return null;
        if (p.Want is { Slots: not null } next)
        {
            // the same piece with new settings: its slots stay what they are until the world is read again
            if (p.Phase != Phase.Store) w.Set(entity, next, p.On);
            (p.On, p.Settled, p.Why) = (next, false, null);
            return Later(p, 1);
        }
        if (Offers.World.Has(p.Entity, GameFurnitureParts.Inventory) && w.Empty(entity) != true)
        {
            if (p.Want != null) p.Why = StillFull;
            return Later(p, LookAgainFull);
        }
        return null;
    }

    private static bool Watch(IFurnitureWorld w, Piece p)
    {
        return p.Watched || (p.Watched = w.Watch(new EntityId(p.Entity), true));
    }

    private static void Unwatch(Piece p)
    {
        if (!p.Watched) return;
        p.Watched = false;
        World.Watch(new EntityId(p.Entity), false);
    }

    /// <summary>The looks by contents of every template a block gives storage, and off the ones it no longer does.</summary>
    private static void SetLooks(IFurnitureWorld w, Dictionary<uint, (GameFurniturePlan Plan, Guid Template)> rules)
    {
        var now = new Dictionary<(string, string), HashSet<Guid>>();
        foreach (var (plan, template) in rules.Values)
        {
            if (plan.Looks is not { Count: > 0 } looks) continue;
            if (!now.TryGetValue((plan.Mod, plan.Id), out var on)) now[(plan.Mod, plan.Id)] = on = [];
            if (on.Add(template)) w.Look(plan.Mod, template, plan.Id, looks);
        }
        foreach (var (block, templates) in _looks)
            foreach (var t in templates)
                if (!now.TryGetValue(block, out var on) || !on.Contains(t)) w.Look(block.Mod, t, block.Block, null);
        _looks.Clear();
        foreach (var (block, templates) in now) _looks[block] = templates;
    }

    private static void ResetStorage()
    {
        if (_listening) SavesRuntime.Loading -= BeforeRead;
        (_listening, _storeDirty, _storeUsed, _storeNames, _storeOff, _unready) = (false, false, false, -1, null, null);
        _stored = new();
        _notStored.Clear();
        _looks.Clear();
    }
}
