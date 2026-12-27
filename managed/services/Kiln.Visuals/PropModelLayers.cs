// SPDX-License-Identifier: MIT
// PropModels.Set on the server (since 1.0.0): each mod's choice for one placed piece (the newest shows), under them the look
// its contents give it (SetLook, not kept: worked out again at every start), and what is kept beside the save.
// A choice is kept in kiln.saves' entity attachments under "kiln:visuals", found again by template and place like a mod's
// EntityData. It also says which item the piece was placed with (UsedItem): pieces that share a template are told apart by
// it, and a piece that came back with another template at the same place (a filled cabinet is one of the game's boxes in the
// save) is found by place and item (Adopt). Choices of a mod that is not loaded stay recorded and do not show.
using System.Reflection;
using System.Reflection.Metadata;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>The placed pieces' <see cref="ModelSync"/>.</summary>
internal static class PropModelSync
{
    internal const string Channel = "kiln:prop-models";
    internal const int MaxRows = 8192;  // native's (creature_model_core.h kPieces)

    internal static readonly ModelSync Sync = new(new ModelSyncKind
    {
        Channel = Channel,
        Owner = "kiln.visuals.prop-models",
        Capability = PropModels.Capability,
        Log = "prop model",
        Thing = "piece",
        Things = "placed pieces",
        MaxRows = MaxRows,
        NativeFlags = VisualsNative.CreatureModelsFixed,
        Batched = true,
        PollAtOnce = 128,
        PruneAtOnce = 256,
        TemplateName = static t => SpawnLink.Template(t).name,
        Changed = static (host, piece, before, now) => host.Raise(new PropModelChangedEvent(piece, before, now)),
    });
}

internal static class PropModelLayers
{
    internal const string Scope = ServiceEntityData.PropScope, Key = "prop-model";
    private const string UsedItem = "UsedItem";
    private const int WakeEverySteps = 25;
    // steps after the world's records were read: the pieces of the save are there within seconds
    private static readonly int[] AdoptAt = [100, 750, 3000];

    /// <summary>One mod's choice as it is kept.</summary>
    internal sealed record Choice([property: JsonPropertyName("mod")] string Mod, [property: JsonPropertyName("model")] string Model);

    /// <summary>What is kept for one piece: the item it was placed with (0: none known), and the choices, oldest first.</summary>
    internal sealed record Saved([property: JsonPropertyName("item")] uint Item,
        [property: JsonPropertyName("models")] IReadOnlyList<Choice> Models)
    {
        [JsonPropertyName("version")] public int Version { get; init; } = 1;
    }

    private sealed class Piece
    {
        public Guid Template;
        public ulong Serial;
        public readonly List<Choice> Choices = [];  // oldest first
        public Guid Look;  // what its contents say; Empty: nothing
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<uint, Piece> Pieces = new();
    private static readonly HashSet<EntityId> Unconfirmed = [];  // waiting for a saved UsedItem
    private static readonly Dictionary<string, ModContext?> Awake = new(StringComparer.Ordinal);  // mods whose choices show
    private static readonly HashSet<string> Asleep = new(StringComparer.Ordinal);  // mods with choices that aren't loaded
    private static readonly HashSet<string> Retired = new(StringComparer.Ordinal);
    private static bool _registered, _looked, _needsStore, _fullTold;
    private static int _sinceRead = -1;  // steps since the world's records were read; -1: nothing waits to be adopted

    static PropModelLayers()
    {
        PropModelSync.Sync.ServerReset += Clear;
        PropModelSync.Sync.Gone += static (piece, template) =>
        {
            lock (Gate)
                if (Pieces.TryGetValue(piece.Value, out var p) && p.Template == template) Pieces.Remove(piece.Value);
        };
    }

    /// <summary>The running mod with this id (tests replace it).</summary>
    internal static Func<string, ModContext?> LiveMod { get; set; } = LiveModNow;

    private static ModContext? LiveModNow(string id) => Mods.Get(id)?.Info is { } info ? ModContext.FindLive(info) : null;

    /// <summary>The item the piece was placed with, 0 when it says none (tests replace it).</summary>
    internal static Func<EntityId, uint> ItemOf { get; set; } = ItemNow;

    private static uint ItemNow(EntityId piece)
    {
        try { return World.TryRead<uint>(piece, UsedItem, out var item) ? item : 0; }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { return 0; }
    }

    /// <summary>Every live piece that says which item it was placed with, and where it is (tests replace it).</summary>
    internal static Func<IEnumerable<(EntityId Piece, WorldPosition Place)>> Placed { get; set; } = PlacedNow;

    private static IEnumerable<(EntityId, WorldPosition)> PlacedNow()
    {
        foreach (var e in World.Find(UsedItem))
            if (World.TryGetPosition(e, out var p)) yield return (e, p);
    }

    internal static void Reset()
    {
        lock (Gate)
        {
            Pieces.Clear();
            Unconfirmed.Clear();
            Awake.Clear();
            Asleep.Clear();
            Retired.Clear();
            _registered = _looked = _needsStore = _fullTold = false;
            _wake = 0;
            _sinceRead = -1;
        }
        LiveMod = LiveModNow;
        ItemOf = ItemNow;
        Placed = PlacedNow;
    }

    /// <summary>Kiln.Visuals' start: the choices kept beside the save are wanted from the start only when a loaded mod can have
    /// made some (its code names PropModels).</summary>
    internal static void EnsureStarted()
    {
        _tick?.Dispose();
        _tick = ServiceTick.Add("kiln prop model choices", static (in TickInfo _) => Tick());
    }

    internal static void Tick()
    {
        if (!_looked && Lifecycle.ModsLoaded)
        {
            _looked = true;
            _needsStore = !_registered && AModUsesIt();
        }
        if (_needsStore && !_registered && PropModelSync.Sync.IsServer) Register();
        if (_registered && _sinceRead >= 0)
        {
            _sinceRead++;
            if (AdoptAt.Contains(_sinceRead) && !Adopt() || _sinceRead > AdoptAt[^1]) _sinceRead = -1;
        }
        lock (Gate)
        {
            foreach (var id in Retired) ShowAgain(id);
            Retired.Clear();
            if (Asleep.Count != 0 && ++_wake % WakeEverySteps == 0) WakeMods();
        }
    }

    private static int _wake;
    private static IDisposable? _tick;

    private static bool AModUsesIt()
    {
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            if (!a.IsDynamic && ModContext.OwnerOfAssembly(a) is not null && Names(a, nameof(PropModels))) return true;
        return false;
    }

    /// <summary>Whether the assembly's code names the Kiln type.</summary>
    internal static unsafe bool Names(Assembly assembly, string type)
    {
        if (!assembly.TryGetRawMetadata(out var blob, out var length)) return false;
        var m = new MetadataReader(blob, length);
        foreach (var h in m.TypeReferences)
        {
            var t = m.GetTypeReference(h);
            if (m.StringComparer.Equals(t.Name, type) && m.StringComparer.Equals(t.Namespace, nameof(Kiln))) return true;
        }
        return false;
    }

    private static ServiceEntityData.IStore? Register()
    {
        var store = ServiceEntityData.Ensure();
        if (store is null || _registered) return store;
        _registered = true;
        _sinceRead = 0;
        ServiceEntityData.Register(Scope, new ServiceEntityData.Consumer
        {
            Loaded = OnLoaded,
            WorldChanged = static () =>
            {
                Clear();
                _sinceRead = 0;
            },
        });
        return store;
    }

    private static void Clear()
    {
        lock (Gate)
        {
            Pieces.Clear();
            Unconfirmed.Clear();
            Asleep.Clear();
            Retired.Clear();
            _fullTold = false;
        }
    }

    // ---- choosing ----

    internal static void Set(ModContext mod, EntityId piece, GameModelRef model)
    {
        if (mod.Gone) return;
        var sync = PropModelSync.Sync;
        if (!sync.IsServer) throw new InvalidOperationException("PropModels.Set: the server chooses, not a joined player's game");
        if (piece.IsNone || sync.Identity(piece) is not { } now)
            throw new KeyNotFoundException($"no placed piece {piece}: it is gone or has no template");
        if (!model.IsNone)
        {
            sync.Require();
            if (piece.IsPlayer || SpawnLink.IsMobile(now.Template))
                throw new ArgumentException($"{piece} is a living thing: CreatureRef.Model chooses its model", nameof(piece));
            _ = sync.ModelOf(model);  // throws when it names nothing here
        }
        // Register and claim before editing. The first Set can run before Saves' first handover, and
        // registration itself can deliver choices from earlier sessions.
        var store = Register();
        bool first;
        lock (Gate) first = Live(piece, now) is not { Choices.Count: > 0 };
        if (store?.Get(piece, Scope, Key) is { } json)
        {
            if (Parse(json) is not { } saved) store = null;  // leave unknown formats intact
            else if (first || saved.Item != 0 && ItemOf(piece) == 0)
            {
                if (!Restore(piece, now, saved)) store = null;
            }
        }
        var id = mod.Info.Id;
        lock (Gate)
        {
            var p = Live(piece, now);
            var at = p?.Choices.FindIndex(c => c.Mod == id) ?? -1;
            if (model.IsNone && at < 0) return;
            if (at >= 0 && at == p!.Choices.Count - 1 && p.Choices[at].Model == model.Key &&
                ReferenceEquals(Awake.GetValueOrDefault(id), mod)) return;
            var waking = Asleep.Contains(id);
            if (!Wake(mod)) return;
            if (waking) ShowAgain(id);
            p ??= Pieces[piece.Value] = new Piece { Template = now.Template, Serial = now.Serial };
            var was = p.Choices.ToArray();
            if (at >= 0) p.Choices.RemoveAt(at);
            if (!model.IsNone) p.Choices.Add(new Choice(id, model.Key));
            if (Show(piece, p) is { } full)
            {
                p.Choices.Clear();
                p.Choices.AddRange(was);
                Forget(piece, p);
                throw new InvalidOperationException($"PropModels.Set: {full}");
            }
            store?.Set(piece, Scope, Key, p.Choices.Count == 0 ? null : JsonSerializer.Serialize(new Saved(ItemOf(piece), p.Choices)));
            Forget(piece, p);
        }
    }

    /// <summary>What the piece's contents say it looks like (<see cref="GameModelRef.None"/>: nothing), under every mod's own
    /// choice. Not kept. False when it can't be shown: the piece is gone, the model names nothing here, or the list is full
    /// (logged once per world). Server tick thread.</summary>
    internal static bool SetLook(EntityId piece, GameModelRef model)
    {
        var sync = PropModelSync.Sync;
        if (!sync.IsServer || !sync.Available || sync.Identity(piece) is not { } now) return false;
        var guid = Guid.Empty;
        if (!model.IsNone)
            try { guid = sync.ModelOf(model); }
            catch (ArgumentException) { return false; }
        lock (Gate)
        {
            var p = Live(piece, now);
            if ((p?.Look ?? Guid.Empty) == guid) return true;
            p ??= Pieces[piece.Value] = new Piece { Template = now.Template, Serial = now.Serial };
            var was = p.Look;
            p.Look = guid;
            var full = Show(piece, p);
            if (full is not null) p.Look = was;
            Forget(piece, p);
            if (full is null) return true;
            if (!_fullTold) Log(LogLevel.Warn, $"a piece keeps its own look: {full}");
            _fullTold = true;
            return false;
        }
    }

    /// <summary>The piece's entry while the id is still the piece's; another's is dropped (under Gate).</summary>
    private static Piece? Live(EntityId piece, (Guid Template, ulong Serial) now)
    {
        if (!Pieces.TryGetValue(piece.Value, out var p)) return null;
        if (p.Serial == 0) p.Serial = PropModelSync.Sync.HeldSerial(piece);
        if (p.Template == now.Template && (p.Serial == 0 || now.Serial == 0 || p.Serial == now.Serial))
        {
            if (p.Serial == 0) p.Serial = now.Serial;
            return p;
        }
        Pieces.Remove(piece.Value);
        return null;
    }

    /// <summary>Tells every game what shows now: the newest choice of a loaded mod, else what the contents say, else its own.
    /// Returns why it can't be (the list is full), else null.</summary>
    private static string? Show(EntityId piece, Piece p)
    {
        var model = p.Look;
        for (var i = p.Choices.Count - 1; i >= 0; i--)
        {
            if (!Awake.ContainsKey(p.Choices[i].Mod) || Resolve(p.Choices[i].Model) is not { } chosen) continue;
            model = chosen;
            break;
        }
        return PropModelSync.Sync.Publish(piece, p.Template, model, null, p.Serial);
    }

    // A kept key may name nothing any more (the mod dropped that model): then the choice below it shows.
    private static Guid? Resolve(string key)
    {
        if (!GameModelRef.TryParse(key, out var model)) return null;
        try { return PropModelSync.Sync.ModelOf(model); }
        catch (ArgumentException) { return null; }
    }

    private static void Forget(EntityId piece, Piece p)
    {
        if (p.Choices.Count == 0 && p.Look == Guid.Empty) Pieces.Remove(piece.Value);
    }

    // ---- mods that come and go ----

    private static bool Wake(ModContext mod)
    {
        var id = mod.Info.Id;
        if (mod.Gone) return false;
        if (Awake.TryGetValue(id, out var had) && ReferenceEquals(had, mod)) return true;
        if (!mod.TryOnRetiring(() => Sleep(id, mod))) return false;
        Awake[id] = mod;
        Asleep.Remove(id);
        return true;
    }

    private static void Sleep(string id, ModContext mod)
    {
        lock (Gate)
        {
            if (!Awake.TryGetValue(id, out var now) || !ReferenceEquals(now, mod)) return;  // a newer load of it runs
            Awake.Remove(id);
            if (Backend.Current.IsTickThread) ShowAgain(id);
            else Retired.Add(id);  // template and model lookups must run on the tick
        }
    }

    private static void WakeMods()
    {
        foreach (var id in Asleep.ToList())
            if (LiveMod(id) is { } mod && Wake(mod)) ShowAgain(id);
    }

    private static void ShowAgain(string id)
    {
        var sync = PropModelSync.Sync;
        foreach (var (entity, p) in Pieces.ToArray())
        {
            if (!p.Choices.Exists(c => c.Mod == id)) continue;
            var piece = new EntityId(entity);
            if (sync.Identity(piece) is not { } now || Live(piece, now) is null)
            {
                Pieces.Remove(entity);
                sync.Publish(piece, p.Template, Guid.Empty, null);
                continue;
            }
            if (!Awake.ContainsKey(id)) Asleep.Add(id);
            Show(piece, p);
        }
    }

    // ---- after a restart ----

    private static void OnLoaded(EntityId piece, IReadOnlyDictionary<string, string> values)
    {
        if (!values.TryGetValue(Key, out var json) || PropModelSync.Sync.Identity(piece) is not { } now) return;
        if (Parse(json) is not { } saved)
        {
            Log(LogLevel.Warn, $"the saved model choices for piece {piece} are unreadable or newer than this version and were left intact");
            return;
        }
        Restore(piece, now, saved);
    }

    // False while an item the save identified is unreadable. Do not overwrite that record in the meantime.
    private static bool Restore(EntityId piece, (Guid Template, ulong Serial) now, Saved saved)
    {
        if (saved.Item != 0 && ItemOf(piece) is var item && item != saved.Item)
        {
            if (item == 0)
            {
                lock (Gate) Unconfirmed.Add(piece);
                if (_sinceRead < 0) _sinceRead = 0;
                return false;
            }
            // the same template at the same place, but another piece was put there
            ServiceEntityData.Store?.Set(piece, Scope, Key, null);
            return true;
        }
        lock (Gate)
        {
            var p = Live(piece, now) ?? (Pieces[piece.Value] = new Piece { Template = now.Template, Serial = now.Serial });
            // chosen since the start: newer than what was kept
            p.Choices.InsertRange(0, saved.Models.Where(k => !p.Choices.Exists(c => c.Mod == k.Mod)));
            foreach (var c in p.Choices)
            {
                if (Awake.ContainsKey(c.Mod)) continue;
                if (LiveMod(c.Mod) is { } mod) Wake(mod);
                if (!Awake.ContainsKey(c.Mod)) Asleep.Add(c.Mod);
            }
            if (Show(piece, p) is { } full && !_fullTold)
            {
                _fullTold = true;
                Log(LogLevel.Warn, $"a piece keeps its own look: {full}");
            }
        }
        return true;
    }

    internal static Saved? Parse(string json)
    {
        try
        {
            if (JsonSerializer.Deserialize<Saved>(json) is not { Version: 1, Models: { } models } saved) return null;
            HashSet<string> mods = new(StringComparer.Ordinal);
            foreach (var c in models)
                if (c is not { Mod.Length: > 0 } || !mods.Add(c.Mod) || !GameModelRef.TryParse(c.Model, out var model) || model.IsNone)
                    return null;
            return saved;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Records that found no piece of their template: one that was placed with the same item stands exactly there, so
    /// it is the piece under another template. False when none waits any more.</summary>
    internal static bool Adopt()
    {
        if (ServiceEntityData.Store is not { } store) return false;
        EntityId[] check;
        lock (Gate)
        {
            check = [.. Unconfirmed];
            Unconfirmed.Clear();
        }
        // Get rechecks the live record's generation, including after an id was reused.
        foreach (var piece in check)
            if (store.Get(piece, Scope, Key) is { } json && Parse(json) is { } saved &&
                PropModelSync.Sync.Identity(piece) is { } now) Restore(piece, now, saved);
        var waiting = store.Replays(Scope, Key).Where(static r => r.Entity.IsNone && !r.Refused && r.Template is not null)
            .Select(static r => (Record: r, Saved: Parse(r.Json))).Where(static r => r.Saved is { Item: not 0 }).ToList();
        if (waiting.Count == 0)
        {
            lock (Gate) return Unconfirmed.Count > 0;
        }
        var byCell = new Dictionary<(long, long), List<(EntityId Piece, WorldPosition Place)>>();
        foreach (var at in Placed())
        {
            if (!byCell.TryGetValue(Cell(at.Place), out var here)) byCell[Cell(at.Place)] = here = [];
            here.Add(at);
        }
        foreach (var (record, saved) in waiting)
        {
            var (cx, cz) = Cell(record.Position);
            var found = EntityId.None;
            var ambiguous = false;
            for (var dx = -1; dx <= 1; dx++)
                for (var dz = -1; dz <= 1; dz++)
                    foreach (var (piece, place) in byCell.GetValueOrDefault((cx + dx, cz + dz)) ?? [])
                        if (place.DistanceTo(record.Position) <= ServiceEntityData.PropRadius && ItemOf(piece) == saved!.Item)
                        {
                            if (!found.IsNone && found != piece) ambiguous = true;
                            found = piece;
                        }
            if (ambiguous || found.IsNone || !store.Adopt(Scope, Key, record, found)) continue;
            OnLoaded(found, new Dictionary<string, string> { [Key] = record.Json });
        }
        return true;

        static (long, long) Cell(WorldPosition p) => ((long)Math.Floor(p.X), (long)Math.Floor(p.Z));
    }

    /// <summary>What is held (tests and diagnostics): pieces, and mods with choices that aren't loaded.</summary>
    internal static (int Pieces, int Asleep) Counts
    {
        get { lock (Gate) return (Pieces.Count, Asleep.Count); }
    }

    private static void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "prop model: " + text);
}
