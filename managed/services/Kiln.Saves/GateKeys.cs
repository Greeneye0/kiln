// SPDX-License-Identifier: MIT
// Kiln.Saves' answers to the Gate's saved records (GateRecords; DESIGN 2.2 and 2.5): the persistent form of a live key and
// back, and the state of a managed mod. The Gate never invents an identity: every persistent key is one kiln.saves already
// matches.
//  - A creature or another world entity: EntityData's positional identity (template and position at the save), through a
//    Kiln service attachment of the strict scope kiln:gate (one value per entity: its key text). So it is saved, matched
//    after a restart, kept waiting while it is not found and dropped with a destroyed entity exactly as Kiln.World's transform scales
//    are, and an uncertain match (two candidates) is refused, never guessed (R4). Text "t:<template>@x,y,z".
//  - A player's entity, or a character: CharacterKey, "c:<account hex>.<character id>". Never a miss while the character is
//    not in game ("away").
//  - The world: "world". A pet: its roster id, "pet:<id>".
//  - An item (G8p): its instance record, "i:<record id>": InstanceData's own identity of the item, found again after a load
//    by its holder, slot and fingerprint (InstanceStore.Gate.cs: the record carries Kiln's mark, owner kiln:gate). A waiting
//    record is Waiting (Away for a player not in game), one set aside Ambiguous, none Unmatched.
//  - An inventory's holder (G8p): "h:" and a world entity's place as above ("h:t:<template>@x,y,z", the same kiln:gate
//    attachment) or a player's character ("h:c:<character key>", away while not in game).
// Tick thread.
using System.Text.Json;

namespace Kiln;

internal sealed class GateKeys
{
    /// <summary>The EntityData service scope that carries creatures' keys.</summary>
    internal const string Scope = "kiln:gate";

    internal const string ValueKey = "key";

    // The Gate's key kinds (KILN_GATE_KEY_* in kiln_gate.h, G1a; provisional values until its header lands).
    internal const uint Entity = 1, Character = 2, Item = 3, Holder = 4, World = 5, Pet = 6;

    // kiln.internal.gate.save's answers (gate_save_abi.h)
    internal const uint Matched = 1, Waiting = 2, Away = 3, Ambiguous = 4, Unmatched = 5, NoMatcher = 6;

    // KilnGateKindDesc.key_alive's answers (gate_internal.h): KeyAway's
    internal const int KeyGone = 0, KeyAlive = 1, KeyAway = 2;
    internal const uint OwnerUnknown = 0, OwnerLoaded = 1, OwnerInstalled = 2, OwnerAbsent = 3;

    /// <summary>What the keys are made of: the game's entities and players, and the mod list.</summary>
    internal interface IWorld
    {
        /// <summary>Kiln.Saves' entity attachments (ServiceEntities over the world's table).</summary>
        ServiceEntityData.IStore? Entities { get; }

        /// <summary>The world's instance data (items' records); null: item keys have no saved identity here.</summary>
        InstanceStore? Instances { get; }

        /// <summary>The saved world template and position of an entity; null when it has none a save keeps.</summary>
        (Guid Template, WorldPosition Position)? Identity(EntityId entity);

        /// <summary>A player's character; None when the entity is not a player with a known character.</summary>
        CharacterKey CharacterOf(EntityId entity);

        /// <summary>The character's player entity while it is in game; None otherwise.</summary>
        EntityId EntityOf(CharacterKey character);

        /// <summary>The in-game character with this id (None when no player in game has it).</summary>
        CharacterKey CharacterById(Guid id);

        /// <summary>The item entity with this id and serial now, with its item type; None when it is gone or another item
        /// now, or when the item reads cannot answer.</summary>
        ItemInstanceRef ItemAt(EntityId entity, ulong serial);

        /// <summary>The mod with this id (Mods.Get), null when the managed host never saw it.</summary>
        ModEntry? Mod(string id);

        /// <summary>A native mod's state as kiln-core wrote it (kiln/state/native.json: loaded, failed, disabled, skipped,
        /// policy, unsupported, pending); null when kiln-core lists no native mod of that id.</summary>
        string? NativeModState(string id);
    }

    /// <summary>The live world (production).</summary>
    private sealed class LiveWorld : IWorld
    {
        public ServiceEntityData.IStore? Entities => ServiceEntityData.Store;

        public InstanceStore? Instances => SavesRuntime.Store.Instances;

        public (Guid Template, WorldPosition Position)? Identity(EntityId entity) =>
            EntityData.IsPersistent(entity) && SpawnLink.Inspect(entity) is { Template: { } t } info ? (t, info.Position) : null;

        public CharacterKey CharacterOf(EntityId entity) => CharacterStore.KeyOf(entity);

        public EntityId EntityOf(CharacterKey character)
        {
            if (character.IsNone || !Players.Available) return EntityId.None;
            foreach (var p in Players.All)
                if (p.InGame && CharacterStore.KeyOf(p) == character) return p.Entity;
            return EntityId.None;
        }

        public CharacterKey CharacterById(Guid id)
        {
            if (id == Guid.Empty || !Players.Available) return default;
            foreach (var p in Players.All)
                if (p.InGame && CharacterStore.KeyOf(p) is { } c && c.Id == id) return c;
            return default;
        }

        public ItemInstanceRef ItemAt(EntityId entity, ulong serial)
        {
            if (entity.IsNone || IdentitySources.PlaceOf(serial) != EntitySourceOrder.Items) return ItemInstanceRef.None;
            try
            {
                ItemInstances.Require();
                Span<ItemsNative.Instance> one = stackalloc ItemsNative.Instance[1];
                one[0].Entity = entity.Value;
                ItemInstances.ReadRaw(one, 0, "the Gate's item keys");
                var r = ItemInstances.RefOf(in one[0]);
                return !r.IsNone && r.Entity == new EntityRef(entity, serial) ? r : ItemInstanceRef.None;
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
            {
                return ItemInstanceRef.None;
            }
        }

        public ModEntry? Mod(string id) => Mods.Get(id);

        private Dictionary<string, string>? _native;

        public string? NativeModState(string id)
        {
            _native ??= ReadNative();
            return _native.GetValueOrDefault(id);
        }

        // kiln-core writes kiln/state/native.json at its start (native mods load then and never later); <kiln>/data/worlds
        // is kiln.saves' data path, so the state folder is two up
        private static Dictionary<string, string> ReadNative()
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                if (SavesNative.GetPath(SavesNative.PathData) is not { } data || Path.GetDirectoryName(Path.GetDirectoryName(data)) is not { } kiln)
                    return map;
                var file = Path.Combine(kiln, "state", "native.json");
                if (!File.Exists(file) || new FileInfo(file).Length > 4 << 20) return map;
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (!doc.RootElement.TryGetProperty("mods", out var mods) || mods.ValueKind != JsonValueKind.Array) return map;
                foreach (var m in mods.EnumerateArray())
                    if (m.ValueKind == JsonValueKind.Object && m.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String &&
                        m.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String)
                        map[i.GetString()!] = st.GetString()!;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: the native mods' states were not read ({e.Message}); the Gate's records of native mods stay set aside");
            }
            return map;
        }
    }

    internal static GateKeys Shared { get; set; } = new(new LiveWorld());

    private readonly IWorld _world;
    private readonly Dictionary<string, EntityId> _used = new(StringComparer.Ordinal);     // this staging: text -> entity
    private readonly Dictionary<EntityId, string> _textOf = [];                            // this staging: entity -> text
    private HashSet<EntityId> _attached = [];                                              // entities given a key at the last staging
    private readonly HashSet<EntityId> _matched = [];                                      // entities a saved key was matched to at this load
    private readonly Dictionary<Guid, CharacterKey> _characters = [];                      // characters seen (id -> key)
    private Dictionary<string, ServiceEntityData.Replay>? _replays;
    private Dictionary<string, InstanceStore.GatePlace>? _items;                           // record id -> where it is now
    private readonly HashSet<string> _persisted = new(StringComparer.OrdinalIgnoreCase);   // this staging: items' record ids
    private readonly HashSet<string> _named = new(StringComparer.OrdinalIgnoreCase);       // this load: record ids its gate/ bundles name

    internal GateKeys(IWorld world) => _world = world;

    /// <summary>The key kind of each instance registry (DESIGN 2.2). A registry not listed takes the kind its key text says.</summary>
    internal static uint KindOf(string registry) => registry switch
    {
        "creatureState" => Entity,
        "playerState" => Character,
        "itemState" => Item,
        "inventoryState" => Holder,
        "worldState" => World,
        "petState" => Pet,
        _ => 0,
    };

    // A character id (a GUID) in the key's two words (kiln_gate.h KILN_GATE_KEY_CHARACTER, Kiln.Gate's GateKey.Character); an
    // account-only key (no character id on this build): the account in `a`, 0 in `b`.
    internal static (ulong A, ulong B) Words(CharacterKey c)
    {
        if (c.Id == Guid.Empty) return (c.Account, 0);
        Span<byte> g = stackalloc byte[16];
        c.Id.TryWriteBytes(g);
        return (BitConverter.ToUInt64(g[..8]), BitConverter.ToUInt64(g[8..]));
    }

    private CharacterKey CharacterOf(ulong a, ulong b)
    {
        if (b == 0) return a == 0 ? default : new CharacterKey(a, Guid.Empty);
        Span<byte> g = stackalloc byte[16];
        BitConverter.TryWriteBytes(g[..8], a);
        BitConverter.TryWriteBytes(g[8..], b);
        var id = new Guid(g);
        if (_characters.TryGetValue(id, out var known)) return known;
        var now = _world.CharacterById(id);  // a character this session has not matched yet, in game now
        Remember(now);
        return now;
    }

    private void Remember(CharacterKey c)
    {
        if (!c.IsNone && c.Id != Guid.Empty) _characters[c.Id] = c;
    }

    internal static string F1(double v) => v.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A world load is about to be decided: what was matched before means nothing now. <paramref name="bundles"/>:
    /// the load's gate/ bundles, whose item keys keep their marks for the session (EndStage), whatever the core does with
    /// their records (adopted, set aside, a bundle this build cannot read written back as it is).</summary>
    internal void BeginLoad(IEnumerable<(string Scope, string Text)>? bundles = null)
    {
        _replays = null;
        _items = null;
        _matched.Clear();
        _named.Clear();
        foreach (var (_, text) in bundles ?? []) ItemsNamed(text, _named);
    }

    /// <summary>The record ids of every item key ("i:&lt;record id&gt;") a bundle's text names, in any format: its JSON strings
    /// that start with i:.</summary>
    internal static void ItemsNamed(string text, HashSet<string> into)
    {
        for (var at = text.IndexOf("\"i:", StringComparison.Ordinal); at >= 0; at = text.IndexOf("\"i:", at, StringComparison.Ordinal))
        {
            var end = text.IndexOf('"', at + 3);
            if (end < 0) return;
            if (end > at + 3) into.Add(text[(at + 3)..end]);
            at = end + 1;
        }
    }

    /// <summary>The pump: EntityData may have found entities since, and InstanceData items.</summary>
    internal void Refresh()
    {
        _replays = null;
        _items = null;
    }

    internal void Clear()
    {
        _used.Clear();
        _textOf.Clear();
        _attached = [];
        _replays = null;
        _items = null;
        _matched.Clear();
        _named.Clear();
        _persisted.Clear();
    }

    internal void BeginStage()
    {
        _used.Clear();
        _textOf.Clear();
        _persisted.Clear();
        _items = null;
        _world.Instances?.BeginGateStage();
    }

    /// <summary>The staging is over: entities that had a key at the last staging and have no live record now lose it, but
    /// not one a saved record was matched to at this load: a record the Gate carries (set aside: its mod failed to load, Q2)
    /// still names it, and the saves keep that record. Items the same way: a mark whose record id the Gate neither staged now
    /// nor loaded at this load (a record it carries may name it) goes.</summary>
    internal void EndStage()
    {
        try
        {
            var now = new HashSet<EntityId>(_textOf.Keys);
            if (_world.Entities is { } store)
                foreach (var e in _attached)
                    if (!now.Contains(e) && !_matched.Contains(e)) store.Set(e, Scope, ValueKey, null);
            _attached = now;
        }
        finally
        {
            _world.Instances?.EndGateStage(new HashSet<string>(_persisted.Concat(_named), StringComparer.OrdinalIgnoreCase));
        }
    }

    /// <summary>The key an entity carries already (loaded with it, or given at an earlier staging); null when none.</summary>
    private static string? CarriedText(ServiceEntityData.IStore store, EntityId e)
    {
        if (store.Get(e, Scope, ValueKey) is not { } json) return null;
        try
        {
            return JsonSerializer.Deserialize<string>(json) is { } t && t.StartsWith("t:", StringComparison.Ordinal) ? t : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Another entity carries this key text (an attachment loaded with the world).</summary>
    private bool TakenElsewhere(string text, EntityId e)
    {
        _replays ??= Replays();
        return _replays.TryGetValue(text, out var r) && r.Entity != e;
    }

    /// <summary>The persistent key of a live key; null: it has no saved identity (the record is session only).</summary>
    internal string? Persist(string registry, uint kind, ulong a, ulong b)
    {
        switch (kind)
        {
            case World:
                return "world";
            case Pet:
                return a == 0 ? null : $"pet:{a}";
            case Character:
            {
                var c = CharacterOf(a, b);
                if (c.IsNone) return null;
                return "c:" + c.Text;
            }
            case Holder:
            case Entity when KindOf(registry) == Holder:  // an inventory named by its entity (GateKey.Of(EntityId))
            {
                var e = new EntityId((uint)a);
                if (e.IsNone) return null;
                var c = _world.CharacterOf(e);
                if (!c.IsNone)
                {
                    Remember(c);
                    return "h:c:" + c.Text;
                }
                return PlaceText(e) is { } place ? "h:" + place : null;
            }
            case Entity:
            {
                var e = new EntityId((uint)a);
                if (e.IsNone) return null;
                var c = _world.CharacterOf(e);
                if (!c.IsNone)
                {
                    Remember(c);
                    return "c:" + c.Text;
                }
                return PlaceText(e);
            }
            case Item:
            {
                // the binder's live key: the item entity and its serial (Kiln.Items' stamp in the Items place)
                if (_world.Instances is not { } items) return null;
                var e = new EntityId((uint)a);
                // an item its player carried away (review of G8p): the record that waits for it
                if (items.GateRecordAway(ItemRef(a, b)) is { } away)
                {
                    _persisted.Add(away);
                    return "i:" + away;
                }
                var item = items.LiveOf(ItemRef(a, b))?.Ref ?? _world.ItemAt(e, b);
                if (items.GateRecordOf(item) is not { } record) return null;
                _persisted.Add(record);
                return "i:" + record;
            }
            default:
                return null;
        }
    }

    /// <summary>A world entity's kiln:gate place key ("t:&lt;template&gt;@x,y,z"): the one it carries, or a new one, made unique;
    /// null when it has no positional identity a save keeps.</summary>
    private string? PlaceText(EntityId e)
    {
        if (_textOf.TryGetValue(e, out var have)) return have;
        if (_world.Identity(e) is not { } id || _world.Entities is not { } store) return null;
        // the key the entity carries already stays its key (review of G1b): every record that names it, a set-aside one in
        // the saves included, still does after the creature moved. A new key: its place, made unique
        var text = CarriedText(store, e);
        if (text is null || _used.ContainsKey(text))
        {
            var place = $"t:{id.Template:D}@{F1(id.Position.X)},{F1(id.Position.Y)},{F1(id.Position.Z)}";
            text = place;
            for (var n = 2; _used.ContainsKey(text) || TakenElsewhere(text, e); n++) text = $"{place}#{n}";
        }
        if (!store.Set(e, Scope, ValueKey, JsonSerializer.Serialize(text))) return null;
        _used[text] = e;
        _textOf[e] = text;
        return text;
    }

    /// <summary>A saved key now: one of the Matched .. NoMatcher answers, with the live key.</summary>
    internal uint Match(string registry, string text, out uint kind, out ulong a, out ulong b)
    {
        kind = 0;
        a = b = 0;
        if (text == "world")
        {
            kind = World;
            return Matched;
        }
        if (text.StartsWith("pet:", StringComparison.Ordinal))
        {
            if (!ulong.TryParse(text.AsSpan(4), out a) || a == 0) return Unmatched;
            kind = Pet;
            return Matched;
        }
        if (text.StartsWith("c:", StringComparison.Ordinal))
        {
            if (!CharacterKey.TryParse(text[2..], out var c) || c.IsNone) return Unmatched;
            Remember(c);
            if (KindOf(registry) == Entity)
            {
                var e = _world.EntityOf(c);
                if (e.IsNone) return Away;
                kind = Entity;
                a = e.Value;
                return Matched;
            }
            kind = Character;
            (a, b) = Words(c);
            return Matched;
        }
        if (text.StartsWith("t:", StringComparison.Ordinal))
        {
            var m = MatchPlace(text, out var e);
            if (m == Matched) (kind, a) = (Entity, e.Value);
            return m;
        }
        if (text.StartsWith("i:", StringComparison.Ordinal)) return MatchItem(text[2..], out kind, out a, out b);
        if (text.StartsWith("h:", StringComparison.Ordinal))
        {
            var rest = text[2..];
            if (rest.StartsWith("c:", StringComparison.Ordinal))
            {
                if (!CharacterKey.TryParse(rest[2..], out var c) || c.IsNone) return Unmatched;
                Remember(c);
                var e = _world.EntityOf(c);
                if (e.IsNone) return Away;
                (kind, a) = (Holder, e.Value);
                return Matched;
            }
            if (!rest.StartsWith("t:", StringComparison.Ordinal)) return Unmatched;
            var m = MatchPlace(rest, out var at);
            if (m == Matched) (kind, a) = (Holder, at.Value);
            return m;
        }
        return NoMatcher;
    }

    /// <summary>A kiln:gate place key ("t:...") now: the entity EntityData matched it to (one candidate), never a guess.</summary>
    private uint MatchPlace(string text, out EntityId entity)
    {
        entity = EntityId.None;
        _replays ??= Replays();
        if (!_replays.TryGetValue(text, out var r)) return Unmatched;
        if (r.Refused) return Ambiguous;
        if (r.Reason is not null || r.Entity.IsNone) return Waiting;
        entity = r.Entity;
        _matched.Add(r.Entity);  // a record the Gate may carry names it: its key stays on it (EndStage)
        return Matched;
    }

    /// <summary>An item's instance record now: the live item that carries it (Matched, its entity and serial); a record that
    /// waits for its item (Waiting; Away while its player is not in game or the items cannot be looked at now: never a
    /// miss); one set aside (Ambiguous: which item it is was not certain); none (Unmatched).</summary>
    private uint MatchItem(string record, out uint kind, out ulong a, out ulong b)
    {
        kind = 0;
        a = b = 0;
        if (_world.Instances is not { } items) return NoMatcher;  // no instance data here: kept, never applied
        if (record.Length == 0) return Unmatched;
        _items ??= items.GateIndex();
        if (!_items.TryGetValue(record, out var at)) return Unmatched;
        switch (at.Found)
        {
            case InstanceStore.GateFound.Live:
                kind = Item;
                a = at.Item.Entity.Id.Value;
                b = at.Item.Entity.Serial;
                return Matched;
            case InstanceStore.GateFound.Aside:
                return Ambiguous;
            case InstanceStore.GateFound.Waiting when at.Holder.Kind == HolderKind.Player:
                return at.CannotLook || _world.EntityOf(at.Holder.Character).IsNone ? Away : Waiting;
            case InstanceStore.GateFound.Waiting:
                return at.CannotLook ? Away : Waiting;
            default:
                return Waiting;  // being decided this step (destroyed, or its player leaving)
        }
    }

    private Dictionary<string, ServiceEntityData.Replay> Replays()
    {
        var map = new Dictionary<string, ServiceEntityData.Replay>(StringComparer.Ordinal);
        if (_world.Entities is not { } store) return map;
        foreach (var r in store.Replays(Scope, ValueKey))
        {
            string? text;
            try
            {
                text = JsonSerializer.Deserialize<string>(r.Json);
            }
            catch (JsonException)
            {
                continue;
            }
            if (text is null) continue;
            // two attachments with one text (cannot be written by this class): never a guess
            map[text] = map.ContainsKey(text) ? r with { Refused = true } : r;
        }
        return map;
    }

    /// <summary>The world's instance data (null: none here).</summary>
    internal InstanceStore? Instances => _world.Instances;

    /// <summary>A live key whose binder says it names nothing now (review of G8p, gate_host.h set_away): <see cref="KeyAway"/>
    /// for an item whose instance record Kiln.Saves keeps waiting for it (its player left with it), so the Gate keeps its
    /// holds armed and saved; <see cref="KeyGone"/> for anything else (an item destroyed, a key of another kind).</summary>
    internal int KeyState(string registry, uint kind, ulong a, ulong b) =>
        kind == Item && a != 0 && _world.Instances is { } items && items.GateAway(ItemRef(a, b)) ? KeyAway : KeyGone;

    private static ItemInstanceRef ItemRef(ulong a, ulong b) => new(new EntityRef(new EntityId((uint)a), b), ItemId.None);

    /// <summary>A managed mod's state for the Gate's load rules (DESIGN 2.5; Q2: installed but not loaded is set aside).</summary>
    internal uint OwnerState(string mod)
    {
        if (_world.Mod(mod) is not { } m)
            return _world.NativeModState(mod) switch
            {
                null => OwnerUnknown,  // in no list of this side: the core's order rows, or nobody (uninstalled)
                "loaded" => OwnerLoaded,
                "disabled" or "skipped" => OwnerAbsent,  // switched off, or not for this side
                _ => OwnerInstalled,  // failed, pending, refused by policy, unsupported: installed, set aside (Q2)
            };
        return m.State switch
        {
            ModState.Loaded => OwnerLoaded,
            ModState.Failed or ModState.Pending or ModState.Disabled or ModState.Unloaded => OwnerInstalled,
            // side "server" on a client: off by kiln.json or waiting for a hosted world: installed, not removed
            ModState.Skipped when m.Error == HostedReasons.Waiting || m.Error == HostedReasons.Off => OwnerInstalled,
            ModState.Skipped => OwnerAbsent,  // a .disabled file (or not for this side): not in the order
            _ => OwnerUnknown,
        };
    }
}

/// <summary>kiln:gate's view of who and where (GateNet.Identity, set when Kiln.Saves starts): any saved entity's position
/// (kiln.spawn's inspection), not only players', and players' characters, for the interest sets of the Gate's views and
/// <see cref="GateRequestEvent.TargetsSender"/>.</summary>
internal sealed class GateIdentity : IGateIdentity
{
    public WorldPosition? PositionOf(EntityId entity)
    {
        if (entity.IsNone) return null;
        try
        {
            if (Players.Available && Players.IsPlayer(entity)) return Players.PositionOf(entity);
            return SpawnLink.Available ? SpawnLink.Inspect(entity)?.Position : null;
        }
        catch (KilnUnavailableException)
        {
            return null;
        }
    }

    public IReadOnlyDictionary<EntityRef, EntityId>? HoldersOf(IReadOnlyList<EntityId> items)
    {
        try
        {
            ItemInstances.Require();
            var rows = new ItemsNative.Instance[items.Count];
            for (int i = 0; i < rows.Length; i++) rows[i].Entity = items[i].Value;
            ItemInstances.ReadRaw(rows, ItemsNative.ReadLocation, "the Gate's item interest");
            var holders = new Dictionary<EntityRef, EntityId>();
            foreach (ref readonly var row in rows.AsSpan())
            {
                var item = ItemInstances.RefOf(in row);
                var location = ItemInstances.LocationOf(in row);
                if (!item.IsNone && location.IsPlaced) holders[item.Entity] = location.Holder;
            }
            return holders;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return null;
        }
    }

    public (ulong A, ulong B)? CharacterWordsOf(EntityId player) =>
        CharacterStore.KeyOf(player) is { IsNone: false } c ? GateKeys.Words(c) : null;

    public string? CharacterTextOf(EntityId player) => CharacterStore.KeyOf(player) is { IsNone: false } c ? c.Text : null;

    public ulong SteamIdOf(EntityId player) => Players.Available && Players.Find(player) is { } p ? p.SteamId : 0;
}
