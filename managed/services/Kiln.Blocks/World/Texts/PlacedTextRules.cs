// SPDX-License-Identifier: MIT
// The text on placed things (since 1.0), the server's side: which places a block has, what stands on each placed thing, who may
// write, and what the players' games are told.
//
// Kept: kiln.saves' entity data (scope kiln:texts), as containers' settings: a thing is known again by its template and place, its
// record goes with it when it is demolished, and waits while it cannot be matched. The record is JSON
// { "mod", "item", "texts": { "<place>": ".." } }. A place its block no longer has stays in the record and is not drawn, and so
// does everything of a mod that is not loaded. "item" is the item that placed it: a piece the game restored under another template
// is then found by place and item (Adopt).
//
// Player text is untrusted: every text, whoever sets it, goes through PlainText with its place's limits. Whether a player may write
// is asked when the window opens and again when the text comes.
//
// Nothing runs before the first block with a text place, or the first record of a world: no tick, no search.
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>Where a placed thing stands: what turns a <see cref="TextPlace"/> into a rectangle in the world.</summary>
internal readonly record struct TextPose(WorldPosition Position, Quaternion Rotation, Vector3 Scale);

/// <summary>The game as PlacedTextRules sees it.</summary>
internal interface ITextWorld
{
    /// <summary>The server's world runs in this process.</summary>
    bool Running { get; }
    /// <summary>Another number for another world.</summary>
    long Session { get; }
    bool Exists(EntityId entity);
    uint Incarnation(EntityId entity);
    Guid? Template(EntityId entity);
    /// <summary>The item that placed it; 0 for none.</summary>
    uint PlacedBy(EntityId entity);
    TextPose? Pose(EntityId entity);
    /// <summary>Everything placed by one of these items: what a record that lost its template is looked for among.</summary>
    IReadOnlyList<(uint Item, EntityId Entity, WorldPosition At)> PlacedWith(IReadOnlySet<uint> items);
    WorldPosition? PlayerAt(EntityId player);
    /// <summary>The player may build there. Null: that cannot be told now.</summary>
    bool? MayBuild(EntityId player, WorldPosition at);
    string? Language(EntityId player);
    string? ItemName(uint item, string? language);
    /// <summary>The player's game can show the text window.</summary>
    bool CanType(EntityId player);
    bool Ask(EntityId player, TextAsk ask);
    void Answer(EntityId player, TextAnswer answer);
    /// <summary>One line for a player whose game shows no window.</summary>
    void Tell(EntityId player, string text);
    void Post(KilnEvent e);
    void Log(LogLevel level, string text);
    long NowMs { get; }
}

/// <summary>What the players' games are told of.</summary>
internal interface ITextSink
{
    /// <summary>A place blocks have now, under a number of this session.</summary>
    void Style(TextStyleRow style);
    void Set(PlacedTextRow row);
    void Clear(uint entity, uint style);
    /// <summary>The world changed: everything goes.</summary>
    void Reset();
    void Step();
}

internal static class PlacedTextRules
{
    internal const string Scope = "kiln:texts", Key = "text";
    internal const int LooksPerStep = 64, AdoptEvery = 60, AdoptLooks = 30, Tried = 500;
    internal static readonly TimeSpan WindowLife = TimeSpan.FromMinutes(15);

    /// <summary>A block's places.</summary>
    internal sealed record Kind(string Mod, string Block, Guid Template, uint Item, IReadOnlyList<TextPlace> Places);

    private sealed class Piece
    {
        public required string Mod;
        public uint Item, Life;
        public Guid? Template;
        public TextPose? Pose;
        public readonly SortedDictionary<string, string> Texts = new(StringComparer.Ordinal);
        public readonly HashSet<uint> Shown = [];
    }

    private sealed record Window(uint Token, EntityId Entity, uint Life, Kind Kind, string Place, double Range, Func<Player, bool>? MayWrite, string? Mod, long Until, long Session);
    private sealed record Copy(EntityId To, Guid? Template, WorldPosition? Position, uint Life, IReadOnlyDictionary<string, string> Texts,
        EntityId Actor, long Session) { public int Tries; }

    private static readonly object Gate = new();  // Kinds: a mod's blocks compile off the tick thread
    private static readonly Dictionary<Guid, Kind> Kinds = [];
    private static volatile bool _kindsChanged;
    private static readonly Dictionary<uint, Piece> Pieces = [];
    private static readonly Dictionary<(Guid Template, string Place), TextStyleRow> Styles = [];
    private static readonly Dictionary<(uint Entity, uint Style), PlacedTextRow> Shown = [];
    private static readonly Dictionary<uint, Window> Windows = [];
    private static readonly Queue<PlacedTextChangedEvent> Changed = [];
    private static readonly List<Copy> Copies = [];
    private static uint[] _round = [];
    private static int _roundAt, _adoptLooks;
    private static uint _style;
    private static long _session;
    private static IDisposable? _tick, _history, _values;
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> GoneMods = [];
    private static bool _booted, _running;

    internal static ITextWorld World = new TextGame();
    internal static ITextSink Sink = new PlacedTextSync(new TextNet());

    // ---- start ----

    /// <summary>Kiln.Blocks' start: a world's records are taken up when it loads. A registration; the tick starts with the first
    /// place, record or text.</summary>
    internal static void Boot()
    {
        if (_booted) return;
        _booted = true;
        ServiceEntityData.UseStrict(Scope);  // a record is one sign's, never its neighbour's
        ServiceEntityData.Register(Scope, new ServiceEntityData.Consumer
        {
            ExactPosition = true,
            Waiting = EnsureTick,
            Loaded = static (entity, values) =>
            {
                if (values.TryGetValue(Key, out var json) && ServiceEntityData.Store?.Holds(entity, Scope, Key) == true) Load(entity, json);
            },
            WorldChanged = static () => Close(),
        });
        if (ServiceEntityData.Store?.Replays(Scope, Key).Any(r => r.Entity.IsNone && !r.Refused) == true) EnsureTick();
    }

    private static void EnsureTick()
    {
        lock (Gate)
        {
            if (_tick is not null) return;
            _tick = BlocksBridge.AddTick("kiln blocks placed texts", OnTick);
            _history = JournalStates.OnRemoval(PlacedTextHistory.Removing);
            _values = PropValues.Add(Scope, Capture, Apply);
        }
    }

    /// <summary>The tick runs (tests: a game without such a block has none).</summary>
    internal static bool Ticking { get { lock (Gate) return _tick is not null; } }

    /// <summary>A block's places: every placed thing of its template. Null or none: it has none.</summary>
    internal static void SetKind(string mod, Guid template, uint item, string block, IReadOnlyList<TextPlace>? places)
    {
        lock (Gate)
        {
            if (places is not { Count: > 0 })
            {
                if (!Kinds.Remove(template)) return;
            }
            else Kinds[template] = new Kind(mod, block, template, item, [.. places]);
            _kindsChanged = true;
        }
        EnsureTick();
    }

    /// <summary>A mod unloads or makes its blocks again: its texts go off the screens and stay in the save.</summary>
    internal static void Forget(string mod)
    {
        lock (Gate)
            foreach (var t in Kinds.Where(k => k.Value.Mod == mod).Select(k => k.Key).ToList())
            {
                Kinds.Remove(t);
                _kindsChanged = true;
            }
        if (Ticking) GoneMods.Enqueue(mod);
    }

    /// <summary>Before anything that reads or writes: another world than last time starts with nothing, and the windows whose check
    /// was code of a mod that has gone take nothing more.</summary>
    private static void Enter()
    {
        while (GoneMods.TryDequeue(out var mod))
            foreach (var w in Windows.Where(w => w.Value.Mod == mod || w.Value.Kind.Mod == mod).Select(w => w.Key).ToList()) Windows.Remove(w);
        if (World.Session is var now && now == _session) return;
        if (_session != 0) Close();
        _session = now;
    }

    private static Kind? KindOf(Guid? template, uint item)
    {
        lock (Gate)
        {
            if (Kinds.Count == 0) return null;
            if (template is { } t && Kinds.TryGetValue(t, out var kind)) return kind;
            return item == 0 ? null : Kinds.Values.FirstOrDefault(k => k.Item == item);
        }
    }

    internal static Kind? KindOf(EntityId entity)
    {
        lock (Gate) if (Kinds.Count == 0) return null;
        return KindOf(World.Template(entity), World.PlacedBy(entity));
    }

    private static TextPlace? PlaceOf(Kind? kind, string place) => kind?.Places.FirstOrDefault(p => p.Name == place);

    // ---- reading ----

    internal static IReadOnlyList<TextPlace> PlacesOf(EntityId entity) =>
        World.Running && World.Exists(entity) && KindOf(entity) is { } kind ? kind.Places : [];

    private static Kind? Owner(Piece piece) =>
        KindOf(piece.Template, piece.Item) is { } kind && (piece.Mod.Length == 0 || piece.Mod == kind.Mod) ? kind : null;

    internal static string? Get(EntityId entity, string place)
    {
        if (!World.Running) return null;
        Enter();
        return Find(entity) is { } piece && World.Exists(entity) && PlaceOf(Owner(piece), place) is not null
            ? piece.Texts.GetValueOrDefault(place) : null;
    }

    internal static string? GetPlain(EntityId entity, string place) =>
        Get(entity, place) is { } text ? TextMarks.Plain(text, PlaceOf(KindOf(entity), place)?.Formatting ?? false) : null;

    internal static IReadOnlyList<PlacedText> All()
    {
        if (!World.Running) return [];
        Enter();
        var all = new List<PlacedText>();
        foreach (var id in Pieces.Keys.ToArray())
            if (Find(new(id)) is { } piece && World.Exists(new(id)) && Owner(piece) is { } kind)
                foreach (var place in kind.Places)
                    if (piece.Texts.TryGetValue(place.Name, out var text)) all.Add(new PlacedText(new EntityId(id), place.Name, text, TextMarks.Plain(text, place.Formatting)));
        return all;
    }

    // The piece of this entity as it is now: another one that got its id has none of its texts.
    private static Piece? Find(EntityId entity)
    {
        if (!Pieces.TryGetValue(entity.Value, out var piece)) return null;
        var life = World.Incarnation(entity);
        if (life != 0 && life == piece.Life) return piece;
        if (life == 0 || piece.Life == 0)
        {
            // Loaded props can lack a generation. Never carry their text to a different template or placing item.
            if (!(piece.Template is { } before && World.Template(entity) is { } now && before != now) &&
                !(piece.Item != 0 && World.PlacedBy(entity) is var item && item != 0 && piece.Item != item))
            {
                if (life != 0) piece.Life = life;
                return piece;
            }
        }
        Drop(entity.Value);
        return null;
    }

    // ---- writing ----

    /// <summary>The one way in. <paramref name="by"/>: the player who wrote it, or none.</summary>
    internal static PlacedTextChange Set(EntityId entity, string place, string? text, EntityId by)
    {
        if (!World.Running) return new(PlacedTextOutcome.NoWorld, null, false, "no server world runs here");
        Enter();
        if (entity.IsNone || !World.Exists(entity)) return new(PlacedTextOutcome.Gone, null, false, $"no entity {entity} in the world now");
        var kind = KindOf(entity);
        if (PlaceOf(kind, place) is not { } at)
            return new(PlacedTextOutcome.NoPlace, null, false, kind is null ? $"entity {entity} is no block with texts" : $"{kind.Mod}:{kind.Block} has no text place \"{place}\"");
        var old = Find(entity)?.Texts.GetValueOrDefault(place) ?? "";
        var now = PlainText.Of(text, at.MaxLetters, at.Lines, at.Formatting);
        if (now == old) return new(PlacedTextOutcome.Done, old, true, "it says that already");
        var session = _session;
        var life = World.Incarnation(entity);
        var ask = new PlacedTextChangingEvent(entity, by, place, old, now, at.Formatting);
        World.Post(ask);
        if (ask.Canceled) return new(PlacedTextOutcome.Canceled, old, false, ask.Reason ?? "a mod did not take it");
        now = PlainText.Of(ask.Text, at.MaxLetters, at.Lines, at.Formatting);  // a handler may have changed it, or the world
        if (!World.Running || session != World.Session || !World.Exists(entity) ||
            life != 0 && World.Incarnation(entity) != life || !ReferenceEquals(kind, KindOf(entity)))
            return new(PlacedTextOutcome.Gone, null, false, $"the placed thing {entity} changed while writing");
        old = Find(entity)?.Texts.GetValueOrDefault(place) ?? "";
        if (now == old) return new(PlacedTextOutcome.Done, old, true, "it says that already");
        var kept = Put(entity, kind!, new Dictionary<string, string> { [place] = now });
        Changed.Enqueue(new PlacedTextChangedEvent(entity, by, place, old, now, at.Formatting));
        return new(PlacedTextOutcome.Done, now, kept, kept ? "set" : "set until the world closes: the world keeps no data for it");
    }

    // Writes what is given and leaves the other places alone. An empty text takes one off.
    private static bool Put(EntityId entity, Kind kind, IEnumerable<KeyValuePair<string, string>> texts)
    {
        Boot();
        EnsureTick();
        Enter();
        var piece = Find(entity);
        if (piece is null)
        {
            piece = new Piece { Mod = kind.Mod };
            Pieces[entity.Value] = piece;
        }
        if (kind.Mod.Length > 0) piece.Mod = kind.Mod;
        piece.Life = World.Incarnation(entity);
        piece.Template = World.Template(entity);
        piece.Item = World.PlacedBy(entity);
        piece.Pose = World.Pose(entity) ?? piece.Pose;
        foreach (var (place, text) in texts)
            if (text.Length == 0) piece.Texts.Remove(place);
            else piece.Texts[place] = text;
        var kept = Save(entity, piece);
        Show(entity.Value, piece);
        if (piece.Texts.Count == 0) Pieces.Remove(entity.Value);
        return kept;
    }

    private static bool Save(EntityId entity, Piece piece)
    {
        if (ServiceEntityData.Ensure() is not { } store) return false;
        return store.Set(entity, Scope, Key, piece.Texts.Count == 0 ? null : Json(piece).ToJsonString()) || piece.Texts.Count == 0;
    }

    private static JsonObject Json(Piece piece)
    {
        var o = new JsonObject { ["mod"] = piece.Mod };
        if (piece.Item != 0) o["item"] = piece.Item.ToString("x8", CultureInfo.InvariantCulture);
        o["texts"] = TextsJson(piece.Texts);
        return o;
    }

    internal static JsonObject TextsJson(IEnumerable<KeyValuePair<string, string>> texts) =>
        new(texts.Select(t => KeyValuePair.Create(t.Key, (JsonNode?)JsonValue.Create(t.Value))));

    // ---- the record ----

    /// <summary>The texts in a record or a schematic; null when it is damaged. Only plain letters: the save and a schematic are files.</summary>
    internal static (string Mod, uint Item, Dictionary<string, string> Texts)? Read(string json)
    {
        try
        {
            if (JsonNode.Parse(json, documentOptions: new() { AllowDuplicateProperties = false }) is not JsonObject o) return null;
            var item = (string?)o["item"] is { } hex && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var i) ? i : 0;
            var texts = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (place, text) in o["texts"] as JsonObject ?? [])
                if (PlainText.Of((string?)text, PlainText.Longest, ushort.MaxValue) is { Length: > 0 } plain) texts[place] = plain;
            return ((string?)o["mod"] ?? "", item, texts);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return null; }
    }

    internal static void Load(EntityId entity, string json)
    {
        if (Read(json) is not { } r)
        {
            World.Log(LogLevel.Warn, $"placed texts: entity {entity}: its kept text cannot be read; the record is left alone");
            return;
        }
        if (r.Item != 0 && World.PlacedBy(entity) != r.Item || r.Texts.Count == 0 ||
            r.Mod.Length != 0 && KindOf(entity) is { } owner && owner.Mod != r.Mod) return;
        EnsureTick();
        Enter();
        // written before its record was matched: what was written now counts
        if (Find(entity) is { } have)
        {
            foreach (var (place, text) in r.Texts) have.Texts.TryAdd(place, text);
            Save(entity, have);
            Show(entity.Value, have);
            return;
        }
        var piece = new Piece
        {
            Mod = r.Mod, Item = r.Item, Life = World.Incarnation(entity), Template = World.Template(entity), Pose = World.Pose(entity),
        };
        foreach (var (place, text) in r.Texts) piece.Texts[place] = text;
        Pieces[entity.Value] = piece;
        Show(entity.Value, piece);
    }

    // Records that wait for their thing: one that stands there under another template is known by its place and its item.
    private static void Adopt()
    {
        if (ServiceEntityData.Store is not { } store) return;
        var waiting = new List<(ServiceEntityData.Replay Record, uint Item)>();
        foreach (var r in store.Replays(Scope, Key))
            if (r.Entity.IsNone && !r.Refused && Read(r.Json) is { Item: not 0 } read) waiting.Add((r, read.Item));
        if (waiting.Count == 0) return;
        var there = World.PlacedWith(waiting.Select(w => w.Item).ToHashSet());
        foreach (var (r, item) in waiting)
        {
            var near = there.Where(t => t.Item == item && t.At.DistanceTo(r.Position) <= ServiceEntityData.PropRadius).Take(2).ToList();
            if (near.Count != 1) continue;
            var entity = near[0].Entity;
            if (World.Template(entity) == r.Template || store.Get(entity, Scope, Key) is not null) continue;
            if (store.Adopt(entity, Scope, Key, r)) Load(entity, r.Json);
        }
    }

    // ---- what the players' games are told ----

    private static void Show(uint id, Piece piece)
    {
        var kind = Owner(piece);
        // Walk only the previous faces of this sign. A replay of N signs should not scan N squared rows.
        var old = piece.Shown.ToArray();
        piece.Shown.Clear();
        if (kind is not null && piece.Pose is { } pose)
            foreach (var place in kind.Places)
            {
                if (!piece.Texts.TryGetValue(place.Name, out var text)) continue;
                var style = StyleOf(kind, place);
                piece.Shown.Add(style.Id);
                // the place's limits can have become smaller with an update of its mod: the record keeps the whole text
                var row = new PlacedTextRow(id, style.Id, pose, PlainText.Of(text, place.MaxLetters, place.Lines, place.Formatting));
                if (Shown.TryGetValue((id, style.Id), out var was) && was == row) continue;
                Shown[(id, style.Id)] = row;
                Sink.Set(row);
            }
        foreach (var style in old)
            if (!piece.Shown.Contains(style)) Hide((id, style));
    }

    private static void Hide((uint Entity, uint Style) key)
    {
        if (Shown.Remove(key)) Sink.Clear(key.Entity, key.Style);
    }

    private static TextStyleRow StyleOf(Kind kind, TextPlace place)
    {
        var key = (kind.Template, place.Name);
        if (Styles.TryGetValue(key, out var style) && style.Same(place)) return style;
        style = TextStyleRow.Of(++_style, place);
        Styles[key] = style;
        Sink.Style(style);
        return style;
    }

    private static void Drop(uint id)
    {
        if (Pieces.Remove(id, out var piece))
            foreach (var style in piece.Shown) Hide((id, style));
    }

    // ---- typing ----

    /// <summary>Whether the player may write there now; else why not, for a log and for the player.</summary>
    private static (PlacedTextOutcome Outcome, UiText? Told, string Why)? Refusal(EntityId player, EntityId entity, TextPlace place,
        double range, Func<Player, bool>? mayWrite)
    {
        if (World.Pose(entity) is not { } pose) return (PlacedTextOutcome.Gone, TextTexts.Gone, "it is gone");
        if (World.PlayerAt(player) is not { } at || !(at.DistanceTo(pose.Position) <= range))
            return (PlacedTextOutcome.TooFar, TextTexts.TooFar, $"farther than {range} m from it");
        if (mayWrite is not null)
        {
            bool may;
            try { may = mayWrite(TextGame.PlayerOf(player)); }
            catch (Exception e)
            {
                World.Log(LogLevel.Warn, $"placed texts: a mod's MayWrite threw: {e.Message}");
                may = false;
            }
            return may ? null : (PlacedTextOutcome.NotAllowed, TextTexts.NotAllowed, "the mod does not let this player write");
        }
        if (place.Writers == TextWriters.Everyone) return null;
        return World.MayBuild(player, pose.Position) switch
        {
            true => null,
            false => (PlacedTextOutcome.NotAllowed, TextTexts.NotAllowed, "the player may not build there"),
            null => (PlacedTextOutcome.NotAllowed, TextTexts.Unknown, "whether the player may build there cannot be told now"),
        };
    }

    internal static PlacedTextChange CanWrite(EntityId player, EntityId entity, string place, TextWriteOptions options) =>
        Check(player, entity, place, options, out _);

    private static PlacedTextChange Check(EntityId player, EntityId entity, string place, TextWriteOptions options, out UiText? refusal)
    {
        refusal = null;
        if (!World.Running) return new(PlacedTextOutcome.NoWorld, null, false, "no server world runs here");
        Enter();
        if (entity.IsNone || !World.Exists(entity)) return new(PlacedTextOutcome.Gone, null, false, $"no entity {entity} in the world now");
        if (PlaceOf(KindOf(entity), place) is not { } at) return new(PlacedTextOutcome.NoPlace, null, false, $"entity {entity} has no text place \"{place}\"");
        if (Refusal(player, entity, at, options.Range, options.MayWrite) is { } no)
        {
            refusal = no.Told;
            return new(no.Outcome, null, false, no.Why);
        }
        return new(PlacedTextOutcome.Done, Get(entity, place) ?? "", false, "may write");
    }

    /// <summary>Opens the text window for a player. The player reads why when they may not.</summary>
    internal static PlacedTextChange Ask(EntityId player, EntityId entity, string place, TextWriteOptions options, string? mod)
    {
        var can = Check(player, entity, place, options, out var refusal);
        if (can.Outcome != PlacedTextOutcome.Done)
        {
            if (refusal is not null) Say(player, refusal);
            return can;
        }
        if (!World.CanType(player))
        {
            World.Tell(player, TextTexts.NeedsKiln.For(World.Language(player) ?? "en"));
            return new(PlacedTextOutcome.NoWindow, can.Text, false, "the player's game has no Kiln 1.0 with its overlay");
        }
        if (KindOf(entity) is not { } kind || PlaceOf(kind, place) is not { } at)
            return new(PlacedTextOutcome.NoPlace, null, false, "the text place is gone");
        var token = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        var title = string.IsNullOrWhiteSpace(options.Title) ? World.ItemName(World.PlacedBy(entity), World.Language(player)) ?? kind.Block : options.Title!;
        foreach (var old in Windows.Where(w => w.Value.Until < World.NowMs).Select(w => w.Key).ToList()) Windows.Remove(old);
        Windows[player.Value] = new Window(token, entity, World.Incarnation(entity), kind, place, options.Range, options.MayWrite, mod,
            World.NowMs + (long)WindowLife.TotalMilliseconds, _session);
        EnsureTick();
        if (World.Ask(player, new TextAsk(token, PlainText.Of(title, 100, 1), can.Text ?? "", at.MaxLetters, at.Lines, TextStyleRow.Of(0, at))))
            return new(PlacedTextOutcome.Done, can.Text, false, "the window is open");
        Windows.Remove(player.Value);
        return new(PlacedTextOutcome.NoWindow, can.Text, false, "the window did not go out to the player");
    }

    /// <summary>What a player confirmed. The window closes only when it was taken: nobody types twice for nothing.</summary>
    internal static PlacedTextChange Written(EntityId player, TextWrite m)
    {
        Enter();
        if (!World.Running || !Windows.TryGetValue(player.Value, out var w) || w.Token != m.Token || w.Until < World.NowMs || w.Session != _session ||
            !World.Exists(w.Entity) || w.Life != 0 && World.Incarnation(w.Entity) != w.Life || !ReferenceEquals(w.Kind, KindOf(w.Entity)))
            return Refuse(new(PlacedTextOutcome.Gone, null, false, "that window is no longer open"), TextTexts.Closed);
        if (PlaceOf(w.Kind, w.Place) is not { } place)
            return Refuse(new(PlacedTextOutcome.NoPlace, null, false, "its mod has unloaded"), TextTexts.Gone);
        if (Refusal(player, w.Entity, place, w.Range, w.MayWrite) is { } no)
            return Refuse(new(no.Outcome, null, false, no.Why), no.Told);
        var r = Set(w.Entity, w.Place, m.Text, player);
        if (r.Outcome != PlacedTextOutcome.Done) return Refuse(r, r.Outcome == PlacedTextOutcome.Canceled ? TextTexts.Canceled : TextTexts.Gone);
        Windows.Remove(player.Value);
        World.Answer(player, new TextAnswer(m.Token, true, ""));
        return r;

        PlacedTextChange Refuse(PlacedTextChange change, UiText? told)
        {
            World.Answer(player, new TextAnswer(m.Token, false, (told ?? TextTexts.NotAllowed).For(World.Language(player) ?? "en")));
            return change;
        }
    }

    private static void Say(EntityId player, UiText text)
    {
        var words = text.For(World.Language(player) ?? "en");
        if (World.CanType(player)) World.Answer(player, new TextAnswer(0, false, words));
        else World.Tell(player, words);
    }

    // ---- copying, history ----

    /// <summary>Every kept text of it, also of places its block has no more; null: none.</summary>
    internal static IReadOnlyDictionary<string, string>? TextsOf(EntityId entity)
    {
        if (Pieces.Count == 0 || !World.Running) return null;
        Enter();
        return Find(entity) is { Texts.Count: > 0 } piece && (KindOf(entity) is not { } kind || piece.Mod.Length == 0 || kind.Mod == piece.Mod)
            ? new Dictionary<string, string>(piece.Texts) : null;
    }

    internal static PlacedTextChange CopyTo(EntityId from, EntityId to, EntityId by)
    {
        if (!World.Running) return new(PlacedTextOutcome.NoWorld, null, false, "no server world runs here");
        if (TextsOf(from) is not { } texts) return new(PlacedTextOutcome.Done, null, true, $"entity {from} has no text");
        if (to.IsNone || !World.Exists(to)) return new(PlacedTextOutcome.Gone, null, false, $"no entity {to} in the world now");
        if (KindOf(to) is not { } kind) return new(PlacedTextOutcome.NoPlace, null, false, $"entity {to} is no block with texts");
        PlacedTextChange? last = null;
        foreach (var (place, text) in texts)
            if (PlaceOf(kind, place) is not null && Set(to, place, text, by) is var r && (last is null || r.Outcome != PlacedTextOutcome.Done)) last = r;
        return last ?? new(PlacedTextOutcome.NoPlace, null, false, $"{kind.Mod}:{kind.Block} has none of those text places");
    }

    // Kiln.Build's blueprints: the texts a captured thing has, and those a pasted one gets once it stands there.
    private static JsonNode? Capture(EntityId entity) => TextsOf(entity) is { } texts ? TextsJson(texts) : null;

    private static void Apply(EntityId entity, JsonNode value, EntityId actor, Guid? template, WorldPosition? position)
    {
        if (value is not JsonObject o || !World.Running) return;
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, text) in o)
            if (name.Length is > 0 and <= 32 && text is JsonValue v && v.TryGetValue<string>(out var raw) &&
                PlainText.Of(raw, PlainText.Longest, ushort.MaxValue) is { Length: > 0 } plain) texts[name] = plain;
        if (texts.Count == 0) return;
        EnsureTick();
        Enter();
        Copies.Add(new Copy(entity, template ?? World.Template(entity), position, World.Incarnation(entity), texts, actor, _session));
    }

    private static void StepCopies()
    {
        for (var i = Copies.Count - 1; i >= 0; i--)
        {
            var c = Copies[i];
            // the game shows a new thing a step or more after it was asked for it
            if (c.Session == _session && !World.Exists(c.To) && ++c.Tries < 600) continue;
            Copies.RemoveAt(i);
            if (c.Session != _session || c.Template is { } expected && World.Template(c.To) != expected ||
                c.Life != 0 && World.Incarnation(c.To) != c.Life ||
                c.Position is { } at && !(World.Pose(c.To)?.Position.DistanceTo(at) <= ServiceEntityData.PropRadius) ||
                KindOf(c.To) is not { } kind) continue;
            foreach (var (place, text) in c.Texts)
                if (PlaceOf(kind, place) is not null) Set(c.To, place, text, c.Actor);
        }
    }

    /// <summary>Kiln.Build's history: puts the texts back as they were without asking any mod (it must not be called there); they
    /// are told afterwards. Null: the thing is gone; false: its text changed meanwhile.</summary>
    internal static bool? Restore(EntityId entity, IReadOnlyDictionary<string, string>? expected, IReadOnlyDictionary<string, string>? texts, bool fresh)
    {
        if (!World.Running || !World.Exists(entity)) return null;
        var now = TextsOf(entity);
        if (!fresh && !Same(now, expected)) return false;
        if (Same(now, texts)) return true;
        var kind = KindOf(entity) ?? new Kind("", "", Guid.Empty, 0, []);
        var next = new Dictionary<string, string>(texts ?? new Dictionary<string, string>());
        foreach (var place in now?.Keys ?? []) next.TryAdd(place, "");
        Put(entity, kind, next);
        foreach (var (place, text) in next)
            if ((now?.GetValueOrDefault(place) ?? "") is var old && old != text) Changed.Enqueue(new PlacedTextChangedEvent(entity, EntityId.None, place, old, text, PlaceOf(kind, place)?.Formatting == true));
        return true;
    }

    internal static bool Same(IReadOnlyDictionary<string, string>? a, IReadOnlyDictionary<string, string>? b) =>
        (a?.Count ?? 0) == (b?.Count ?? 0) && (a is null || a.All(x => b!.TryGetValue(x.Key, out var y) && x.Value == y));

    /// <summary>A container was upgraded into another that took its place: its texts go along.</summary>
    internal static void TakeOver(EntityId now, IReadOnlyDictionary<string, string>? texts)
    {
        if (texts is { Count: > 0 } && KindOf(now) is { } kind) Put(now, kind, texts);
    }

    // ---- the tick ----

    private static void Close()
    {
        TextNet.Clear();
        Pieces.Clear();
        Shown.Clear();
        Windows.Clear();
        Copies.Clear();
        Changed.Clear();
        _round = [];
        _roundAt = _adoptLooks = 0;
        Sink.Reset();
        Styles.Clear();
    }

    internal static void OnTick(ulong step)
    {
        if (!World.Running)
        {
            if (_running) Close();
            _running = false;
            _session = 0;
            Sink.Step();
            return;
        }
        Enter();
        _running = true;
        TextNet.Pump();
        if (_kindsChanged)
        {
            _kindsChanged = false;
            foreach (var (id, piece) in Pieces) Show(id, piece);
            lock (Gate)
                foreach (var gone in Styles.Keys.Where(k => !Kinds.TryGetValue(k.Template, out var kind) || PlaceOf(kind, k.Place) is null).ToList()) Styles.Remove(gone);
        }
        if (step % AdoptEvery == 17 && _adoptLooks < AdoptLooks)
        {
            _adoptLooks++;
            Adopt();
        }
        if (Copies.Count > 0) StepCopies();
        Look();
        while (Changed.TryDequeue(out var e)) World.Post(e);
        Sink.Step();
    }

    // A few at a time: is it still there, does it still stand where it stood? A demolished sign loses its text at once.
    private static void Look()
    {
        if (Pieces.Count == 0) return;
        if (_roundAt >= _round.Length)
        {
            _round = [.. Pieces.Keys];
            _roundAt = 0;
        }
        for (var n = 0; n < LooksPerStep && _roundAt < _round.Length; n++)
        {
            var id = _round[_roundAt++];
            var entity = new EntityId(id);
            if (!Pieces.ContainsKey(id) || Find(entity) is not { } piece) continue;
            if (!World.Exists(entity))
            {
                Drop(id);
                continue;
            }
            if (World.Pose(entity) is { } pose && pose != piece.Pose)
            {
                piece.Pose = pose;
                Show(id, piece);
            }
        }
    }

    /// <summary>What the players' games were told (tests, and a player who joins).</summary>
    internal static IReadOnlyCollection<PlacedTextRow> Rows => Shown.Values;
    internal static IReadOnlyCollection<TextStyleRow> StyleRows => Styles.Values;

    /// <summary>Tests: everything back to the start, over a world of the test's.</summary>
    /// <summary>The test kit: another world behind the rules (null: the game's), and nothing left of the last.</summary>
    internal static void Use(ITextWorld? world)
    {
        lock (Gate) Kinds.Clear();
        Close();
        GoneMods.Clear();
        _session = 0;
        World = world ?? new TextGame();
    }

    internal static void ResetForTests(ITextWorld? world = null, ITextSink? sink = null)
    {
        TextNet.Clear();
        lock (Gate)
        {
            Kinds.Clear();
            _tick?.Dispose();
            _history?.Dispose();
            _values?.Dispose();
            _tick = _history = _values = null;
        }
        Sink = sink ?? new PlacedTextSync(new TextNet());
        World = world ?? new TextGame();
        Pieces.Clear();
        Shown.Clear();
        Styles.Clear();
        Windows.Clear();
        Copies.Clear();
        Changed.Clear();
        GoneMods.Clear();
        _round = [];
        _roundAt = _adoptLooks = 0;
        _style = 0;
        _session = 0;
        _booted = _running = _kindsChanged = false;
    }
}

/// <summary>Kiln.Build's history: a sign that undo puts back has its text again.</summary>
internal static class PlacedTextHistory
{
    internal static JournalStatePatch? Removing(EntityId entity) =>
        PlacedTextRules.TextsOf(entity) is { } texts ? new PlacedTextPatch(entity, texts, null) : null;
}

/// <summary>One placed thing's texts before and after an edit (null: none).</summary>
internal sealed class PlacedTextPatch(EntityId entity, IReadOnlyDictionary<string, string>? before, IReadOnlyDictionary<string, string>? after) : JournalStatePatch(entity)
{
    public override JournalStateOutcome Reverse(EntityId entity, bool fresh)
    {
        var was = PlacedTextRules.TextsOf(entity);
        return PlacedTextRules.Restore(entity, after, before, fresh) switch
        {
            null => JournalStateOutcome.Missing("a sign is gone, so its text was not put back"),
            false => JournalStateOutcome.Kept("a sign's text changed since and was left alone"),
            _ => JournalStateOutcome.Done(PlacedTextRules.Same(was, before) ? null : new PlacedTextPatch(entity, was, before)),
        };
    }
}
