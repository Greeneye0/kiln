// SPDX-License-Identifier: MIT
// Looks by contents (since 1.0): another model for a placed container while its contents meet a condition, worked out on the
// server and shown by PropModels' lower layer (PropModelLayers.SetLook), so a mod's own PropModels.Set always wins over it.
//
// One way in for every kind of container, SetKind: a ContainerBlock's template (DefineContainerLooks), or a piece of the game's
// that a mod gave an inventory. What counts is always the placed ENTITY: its template says which looks it has, its inventory
// (never its template's) says which one shows.
//
// How a container is found: once a second everything with an inventory is listed in one pass, however many kinds there are, and
// what is new is looked at. A change of the contents comes from ContainerContentsEvent; where the game's inventory commit can't
// be read, the search looks at every known container again instead. A few known ones are looked at again with every search
// anyway, so nothing that slipped by (an entity id used again within the second) stays wrong.
//
// Few changes of the picture: a container is looked at when its contents have been still for Quiet steps, or MaxWait steps after
// the first change, and never twice within Between steps. Nothing is kept: a restart works it out again.
//
// Nothing runs before the first looks: no tick, no search, no subscription. Server side only.
namespace Kiln;

/// <summary>One compiled look. The model is <see cref="Model"/>, or the item named <see cref="Item"/> (its id is known once the
/// item is in the game).</summary>
internal sealed record LookRule(GameModelRef Model, string? Item, double? AtLeast, double? AtMost, ItemSelector? Holds)
{
    // A share written with two digits still means the slots it is about: a third is "at least 0.33" and "at most 0.33".
    // Empty and full are exact.
    private const double Slack = 0.005;

    public bool Fits(double full)
    {
        if (AtLeast is { } low && (full < low - Slack || low > 0 && full <= 0 || low >= 1 && full < 1)) return false;
        return AtMost is not { } high || full <= high + Slack && (high > 0 || full <= 0) && (high >= 1 || full < 1);
    }
}

/// <summary>The game as ContainerLooks sees it.</summary>
internal interface ILookWorld
{
    /// <summary>The server's world runs in this process.</summary>
    bool Running { get; }
    /// <summary>Null: a placed piece can be given another model here; else why not.</summary>
    string? Off { get; }
    /// <summary>ContainerContentsEvent is posted here.</summary>
    bool Events { get; }
    /// <summary>Everything with an inventory that is no player. Null when the search itself failed.</summary>
    IReadOnlyList<EntityId>? Containers();
    Guid? Template(EntityId entity);
    /// <summary>Null: gone, or it has no inventory now.</summary>
    InventoryContents? Read(EntityId entity);
    /// <summary>False: this model can't be shown on it.</summary>
    bool Show(EntityId entity, GameModelRef model);
    uint? ItemNamed(string name);
    /// <summary>Changes when the game's item list does.</summary>
    object? ItemList { get; }
    Task<ItemSelectorItems> Resolve(ItemSelector selector);
    /// <summary>On: <see cref="ContainerLooks.OnContents"/> is told of each container whose contents changed.</summary>
    void Listen(bool on);
    void Log(LogLevel level, string text);
}

internal static class ContainerLooks
{
    // in sim steps, 60 a second
    internal const int SearchEvery = 60, Quiet = 24, MaxWait = 120, Between = 60, Again = 600;
    internal const int LooksAStep = 16, NewAStep = 256, AgainASearch = 16, SearchesToForget = 30;

    private sealed record Kind(string Mod, string Block, IReadOnlyList<LookRule> Looks);

    private sealed class Piece(Guid template)
    {
        public readonly Guid Template = template;
        public ulong First, Due, Last;  // the first change not looked at yet, when to look, when it was looked at last
        public bool Looked, Missing;
    }

    private sealed class Sel
    {
        public Task<ItemSelectorItems>? Task;
        public HashSet<uint>? Items;
        public object? List;
        public ulong RetryAt;
        public ulong? MissingSince;
        public bool Failed, Told;
    }

    private static readonly object Gate = new();  // Said: a mod's blocks compile off the tick thread
    private static readonly Dictionary<Guid, List<Kind>> Said = [];  // by template, the newest last: that one counts
    private static volatile bool _changed;

    // the tick thread's
    private static Dictionary<Guid, Kind> _kinds = [];
    private static readonly Dictionary<uint, Piece> Known = [];
    private static readonly HashSet<uint> Others = [];  // containers of kinds without looks
    private static readonly HashSet<uint> Here = [];    // the search's
    private static readonly HashSet<uint> Dirty = [];
    private static readonly Queue<EntityId> New = new();
    private static readonly Dictionary<ItemSelector, Sel> Selectors = [];
    private static readonly HashSet<string> Told = new(StringComparer.Ordinal);
    private static IDisposable? _tick;
    private static bool _listening, _running, _offTold;
    private static ulong _step, _searchAt, _tryAt;
    private static int _searches, _againFrom, _offTries;

    internal static ILookWorld World = new LookGame();

    /// <summary>The looks of a kind of container: everything placed with this template that has an inventory, a block's own or a
    /// piece of the game's. Null or empty takes this block's off. Two blocks on one template: the newer one counts.</summary>
    /// <param name="block">The block, as messages name it.</param>
    internal static void SetKind(string mod, Guid template, string block, IReadOnlyList<LookRule>? looks)
    {
        lock (Gate)
        {
            var had = Said.TryGetValue(template, out var kinds) && kinds.RemoveAll(k => k.Mod == mod && k.Block == block) > 0;
            if (looks is { Count: > 0 })
            {
                if (kinds is null) Said[template] = kinds = [];
                kinds.Add(new Kind(mod, block, looks));
            }
            else if (!had) return;
            if (kinds!.Count == 0) Said.Remove(template);
            _changed = true;
            _tick ??= BlocksBridge.AddTick("kiln blocks container looks", OnTick);
        }
    }

    /// <summary>A mod unloads or makes its blocks again: containers it gave looks show their own a second later, unless the looks
    /// are back by then.</summary>
    internal static void Forget(string mod)
    {
        lock (Gate)
        {
            foreach (var (template, kinds) in Said.ToList())
            {
                if (kinds.RemoveAll(k => k.Mod == mod) == 0) continue;
                if (kinds.Count == 0) Said.Remove(template);
                _changed = true;
            }
        }
    }

    // ---- the tick ----

    internal static void OnTick(ulong step)
    {
        _step = step;
        if (_changed) TakeKinds();
        if (_kinds.Count == 0 && Known.Count == 0)
        {
            if (_running || _listening) Close();
            lock (Gate)
            {
                if (!_changed)
                {
                    _tick?.Dispose();
                    _tick = null;
                }
            }
            return;
        }
        if (!World.Running)
        {
            if (_running) Close();
            return;
        }
        _running = true;
        if (step < _tryAt) return;
        if (World.Off is { } off)
        {
            _tryAt = step + SearchEvery;
            if (++_offTries < 10 || _offTold) return;  // the network and the capabilities may still be starting
            _offTold = true;
            World.Log(LogLevel.Warn, $"looks by contents: containers keep their own look here: {off}");
            return;
        }
        _offTries = 0;
        if (!_listening)
        {
            _listening = true;
            World.Listen(true);
        }
        if (Selectors.Count > 0) Resolve();
        if (step >= _searchAt) Search();
        for (var n = 0; n < NewAStep && New.TryDequeue(out var entity); n++) Meet(entity);
        if (Dirty.Count > 0) Look();
    }

    // The world closed or another one runs: nothing of the old one's counts.
    internal static void Close()
    {
        if (_listening) World.Listen(false);
        _running = _listening = false;
        Known.Clear();
        Others.Clear();
        Here.Clear();
        Dirty.Clear();
        New.Clear();
        foreach (var selector in Selectors.Keys.ToArray()) Selectors[selector] = new Sel();
        _searchAt = _tryAt = 0;
        _offTries = 0;
    }

    private static void TakeKinds()
    {
        lock (Gate)
        {
            _changed = false;
            _kinds = Said.ToDictionary(x => x.Key, x => x.Value[^1]);
        }
        Others.Clear();  // one of them may have looks now
        foreach (var (entity, p) in Known)
        {
            p.Looked = false;
            p.First = _step;
            p.Due = _step + Between;  // a mod that makes its blocks again: they are back by then
            Dirty.Add(entity);
        }
        var used = _kinds.Values.SelectMany(k => k.Looks).Select(l => l.Holds).OfType<ItemSelector>().ToHashSet();
        foreach (var idle in Selectors.Keys.Where(s => !used.Contains(s)).ToList()) Selectors.Remove(idle);
        foreach (var s in used)
            if (!Selectors.ContainsKey(s)) Selectors[s] = new Sel();
        _searchAt = 0;
    }

    private static void Search()
    {
        _searchAt = _step + SearchEvery;
        if (New.Count > 0) return;  // still at the last search's
        if (World.Containers() is not { } containers) return;
        if (++_searches % SearchesToForget == 0) Others.Clear();
        Here.Clear();
        foreach (var e in containers)
        {
            Here.Add(e.Value);
            if (!Known.ContainsKey(e.Value) && !Others.Contains(e.Value)) New.Enqueue(e);
        }
        Others.IntersectWith(Here);
        // A piece can outlive the inventory a mod gave it. Clear just the contents layer,
        // within the usual per-step budget, after checking the entity still has this template.
        foreach (var (id, p) in Known)
        {
            var missing = !Here.Contains(id);
            if (missing == p.Missing) continue;
            p.Missing = missing;
            p.Due = _step;
            Dirty.Add(id);
        }
        if (!World.Events)
        {
            foreach (var (entity, p) in Known) Mark(entity, p);
            return;
        }
        if (_againFrom >= Known.Count) _againFrom = 0;
        foreach (var (entity, p) in Known.Skip(_againFrom).Take(AgainASearch)) Mark(entity, p);
        _againFrom += AgainASearch;
    }

    private static Piece? Meet(EntityId entity)
    {
        if (World.Template(entity) is not { } t) return null;
        if (!_kinds.ContainsKey(t))
        {
            Others.Add(entity.Value);
            return null;
        }
        if (Known.TryGetValue(entity.Value, out var had) && had.Template == t) return had;
        var p = Known[entity.Value] = new Piece(t) { First = _step, Due = _step };  // new here: at once
        Dirty.Add(entity.Value);
        return p;
    }

    private static void Drop(uint entity)
    {
        Known.Remove(entity);
        Dirty.Remove(entity);
    }

    internal static void OnContents(EntityId container)
    {
        if (!_running || Others.Contains(container.Value)) return;
        if ((Known.GetValueOrDefault(container.Value) ?? Meet(container)) is { } p)
        {
            p.Missing = false;
            Mark(container.Value, p);
        }
    }

    private static void Mark(uint entity, Piece p)
    {
        if (p.Missing) return;
        if (Dirty.Add(entity)) p.First = _step;
        else if (!p.Looked && p.Due <= _step) return;  // new: it is looked at in this step anyway
        p.Due = Math.Min(_step + Quiet, p.First + MaxWait);
        if (p.Looked) p.Due = Math.Max(p.Due, p.Last + Between);
    }

    private static void Look()
    {
        List<uint>? due = null;
        foreach (var e in Dirty)
        {
            if (Known[e].Due > _step) continue;
            (due ??= []).Add(e);
            if (due.Count == LooksAStep) break;
        }
        if (due is null) return;
        foreach (var e in due) LookAt(new EntityId(e), Known[e]);
    }

    private static void LookAt(EntityId entity, Piece p)
    {
        if (World.Template(entity) is not { } template || template != p.Template)
        {
            Drop(entity.Value);  // gone, or the id is another's now: the next search meets that one
            return;
        }
        if (p.Missing || !_kinds.TryGetValue(template, out var kind))
        {
            if (World.Show(entity, GameModelRef.None)) Drop(entity.Value);
            else p.Due = _step + Between;
            return;
        }
        if (World.Read(entity) is not { Initialized: true } contents)
        {
            p.Due = _step + Between;
            return;
        }
        var (look, wait) = Choose(kind.Looks, contents);
        if (wait)
        {
            p.Due = _step + Quiet;  // the items a look asks for are being worked out: what shows stays
            return;
        }
        p.Last = _step;
        p.Looked = true;
        var model = look < 0 ? GameModelRef.None : ModelOf(kind.Looks[look]);
        if (model is { } m && World.Show(entity, m))
        {
            Dirty.Remove(entity.Value);
            return;
        }
        World.Show(entity, GameModelRef.None);
        p.First = _step;
        p.Due = _step + Again;  // its item or model may still come
        var said = $"{kind.Mod}: container {kind.Block}, looks[{look}]";
        if (look >= 0 && Told.Add(said))
            World.Log(LogLevel.Warn, $"looks by contents: {said}: {kind.Looks[look].Item ?? kind.Looks[look].Model.Key} can't be shown here (no such model, or too many pieces have another one); its containers keep their own look");
    }

    private static GameModelRef? ModelOf(LookRule look) =>
        look.Item is not { } name ? look.Model : World.ItemNamed(name) is { } id and not 0 ? GameModelRef.Item(new ItemId(id)) : null;

    /// <summary>The first look whose conditions these contents meet, -1 for none; Wait when that hangs on items not worked out yet.</summary>
    private static (int Look, bool Wait) Choose(IReadOnlyList<LookRule> looks, InventoryContents contents)
    {
        var full = FullOf(contents);
        for (var i = 0; i < looks.Count; i++)
        {
            if (!looks[i].Fits(full)) continue;
            if (looks[i].Holds is not { } holds) return (i, false);
            if (contents.UsedSlots == 0) continue;
            var sel = Selectors[holds];
            if (sel.Items is null)
            {
                if (sel.Failed) continue;
                return (-1, true);
            }
            foreach (var s in contents.Slots)
                if (!s.IsEmpty && sel.Items.Contains(s.Item.Value)) return (i, false);
        }
        return (-1, false);
    }

    /// <summary>The share of the slots in use, 0 to 1. The slots come in inventories of 8, so a container of 20 lists 24: what it
    /// has is the game's count.</summary>
    internal static double FullOf(InventoryContents contents)
    {
        var slots = contents.AvailableSlots > 0 ? Math.Min(contents.AvailableSlots, contents.Slots.Count) : contents.Slots.Count;
        return slots == 0 ? 0 : Math.Min(1.0, contents.UsedSlots / (double)slots);
    }

    // Works the selectors out off this thread, again when the game's item list changes; an answer is taken here.
    private static void Resolve()
    {
        var list = World.ItemList;
        foreach (var (selector, s) in Selectors)
        {
            if (list is null)
            {
                s.MissingSince ??= _step;
                if (_step - s.MissingSince.Value >= Again && !s.Failed)
                {
                    s.Items = null;
                    s.Failed = true;
                    s.RetryAt = 0;
                    Changed(selector);
                    if (!s.Told) World.Log(LogLevel.Warn, "looks by contents: the item list is unavailable. Looks that need it will resume when it returns.");
                    s.Told = true;
                }
                continue;
            }
            s.MissingSince = null;
            if (s.Task is { IsCompleted: true } done)
            {
                s.Task = null;
                var got = done.IsCompletedSuccessfully ? done.Result
                    : new ItemSelectorItems([], [done.Exception?.GetBaseException().Message ?? "canceled"], false);
                if (ReferenceEquals(s.List, list))
                {
                    s.Failed = !got.Ready;
                    if (!got.Ready)
                    {
                        s.RetryAt = _step + Again;
                        if (s.Items is not null) Changed(selector);
                        s.Items = null;
                    }
                    else if (s.Items is null || !s.Items.SetEquals(got.Items))
                    {
                        s.Items = [.. got.Items];
                        Changed(selector);
                    }
                    if (got.Problems.Count > 0 && !s.Told)
                    {
                        s.Told = true;
                        World.Log(LogLevel.Warn, $"looks by contents: the items of a look: {string.Join("; ", got.Problems)}{(got.Ready ? "" : " (that look is left out until they can be read; tried again)")}");
                    }
                }
            }
            if (s.Task is null && (!ReferenceEquals(s.List, list) || s.Items is null && _step >= s.RetryAt))
            {
                s.List = list;
                s.Task = World.Resolve(selector);
            }
        }

        static void Changed(ItemSelector selector)
        {
            foreach (var (entity, p) in Known)
                if (_kinds.TryGetValue(p.Template, out var kind) && kind.Looks.Any(l => l.Holds == selector)) Mark(entity, p);
        }
    }

    /// <summary>Tests: everything back to the start, over a world of the test's.</summary>
    internal static void ResetForTests(ILookWorld? world = null)
    {
        lock (Gate)
        {
            Said.Clear();
            _changed = false;
            _tick?.Dispose();
            _tick = null;
        }
        Close();
        _kinds = [];
        Selectors.Clear();
        Told.Clear();
        _listening = _running = _offTold = false;
        _searches = _againFrom = 0;
        World = world ?? new LookGame();
    }
}

/// <summary>The game behind ContainerLooks.</summary>
internal sealed class LookGame : ILookWorld
{
    private EventSubscription? _contents;
    private bool _resets;

    public bool Running
    {
        get
        {
            try { return (Client.IsDedicatedServer || Client.IsHosting) && Spawn.Available && Spawn.WorldRunning; }
            catch (Exception e) when (Expected(e)) { return false; }
        }
    }

    private static bool Expected(Exception e) => e is InvalidOperationException or KilnUnavailableException or NotSupportedException or ArgumentException;

    public string? Off => !Items.Available ? "kiln.items is not here" : PropModelSync.Sync.Available ? null
        : Capabilities.Is(PropModels.Capability) ? "the server can't tell the players' games" : $"{PropModels.Capability} is off: {Capabilities.Why(PropModels.Capability)}";

    public bool Events => Items.ContentsEventsAvailable;

    public IReadOnlyList<EntityId>? Containers()
    {
        try { return Items.FindInventories(); }
        catch (Exception e) when (Expected(e)) { return null; }
    }

    public Guid? Template(EntityId entity)
    {
        try { return Spawn.Inspect(entity)?.Template; }
        catch (Exception e) when (Expected(e)) { return null; }
    }

    public InventoryContents? Read(EntityId entity)
    {
        try { return Items.Read(entity); }
        catch (Exception e) when (Expected(e)) { return null; }
    }

    public bool Show(EntityId entity, GameModelRef model) => PropModelLayers.SetLook(entity, model);

    public uint? ItemNamed(string name) => LootRuntime.IdOf(name);

    public object? ItemList
    {
        get
        {
            try { return Items.All is { Count: > 0 } all ? all : null; }
            catch (Exception e) when (Expected(e)) { return null; }
        }
    }

    public Task<ItemSelectorItems> Resolve(ItemSelector selector) => ModAttribution.WithoutModFlow(() => Task.Run(() => ItemSelectors.Resolve(selector)));

    public void Listen(bool on)
    {
        _contents?.Dispose();
        // the subscription is Kiln's own: only the tick gets here, which runs with no mod
        _contents = on ? Kiln.Events.On<ContainerContentsEvent>(static e => ContainerLooks.OnContents(e.Container)) : null;
        if (!_resets) PropModelSync.Sync.ServerReset += ContainerLooks.Close;  // the looks went with it: all are worked out again
        _resets = true;
    }

    public void Log(LogLevel level, string text) => BlocksBridge.Log(level, text);
}
