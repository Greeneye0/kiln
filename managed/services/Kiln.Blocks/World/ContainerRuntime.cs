// SPDX-License-Identifier: MIT
// What a container block holds when it is placed (ContainerBlock.DefaultLoot): Kiln rolls the loot table and gives the stacks into the container, once for each container.
//
// The game's own DefaultInventory is no help: it puts its stacks in at placement, twice, and sets the inventory back to them at every load (docs/kiln/world-blocks-plan.md), which would
// eat what a player put in. So Kiln keeps the memory: a container is known by its template and where it stands, and a record of each one filled is kept in the world's own data
// (Kiln.Saves, a bundle of Kiln.Blocks'), so it reaches the disk with the world save that holds the container and its stacks, and a crash gives back both or neither.
//
// Finding the containers: every few steps the world is searched for the templates that have a default loot. This sees a container placed by a player, by code or by the world's
// build, and one that came back from the save, in the same way; it needs no event the game may or may not raise for a prop. A container that is not ready to take items yet is tried again
// at the next search. Server side only (a dedicated server, or a game client's own hosted world).
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>The containers of a world that were given their default loot: its template and spot. Kept in the world's data by Kiln.Blocks.</summary>
public sealed class FilledContainers : IJsonOnSerializing
{
    /// <summary>"template/x/y/z" (the position in 1/16 m cells) -> the step counter's time, for the record only.</summary>
    [JsonInclude] public Dictionary<string, long> Filled { get; set; } = new();

    /// <summary>A roll in progress. Completed stacks are recorded with the inventory in each world save, so a restart gives only the remaining stacks.</summary>
    [JsonInclude] public Dictionary<string, FillProgress> Pending { get; set; } = new();

    // "template/x/y/z" -> the step counter's time: containers Kiln gave their block's window title (ContainerBlock.WindowTitle, opt-in),
    // or found already named. Never titled again, so a name a player or a mod clears later stays cleared (ContainerRuntime.StepTitles).
    [JsonInclude] internal Dictionary<string, long> Titled { get; set; } = new();

    // The shutdown WorldSavingEvent is announced before mods unload; its actual snapshot comes later, after service ticks stop. Drain again
    // when WorldData serializes this bundle, so a last native inventory completion cannot land between that early announcement and the snapshot.
    internal Action? BeforeSnapshot;
    void IJsonOnSerializing.OnSerializing() => BeforeSnapshot?.Invoke();

    /// <summary>A fill in progress for one container: the stacks a loot table rolled and how far giving them has got.</summary>
    public sealed class FillProgress
    {
        /// <summary>The stacks the loot table rolled for this container.</summary>
        public List<LootStack> Stacks { get; set; } = new();
        /// <summary>Canonical item identities captured before a grant or save. Labels stay readable; a block's Was rename keeps the GUID.</summary>
        public Dictionary<string, Guid> ItemGuids { get; set; } = new(StringComparer.Ordinal);
        /// <summary>The index in <see cref="Stacks"/> of the next stack to give. Those before it are done.</summary>
        public int Next { get; set; }
        /// <summary>How many items did not fit in the container.</summary>
        public int Lost { get; set; }
    }
}

internal static class ContainerRuntime
{
    private sealed record Plan(string Mod, string Block, Guid Template, LootPlan Loot);
    private sealed record TitlePlan(string Mod, string Block, Guid Template, string Title);
    private sealed class Work(Plan plan, EntityId entity, FilledContainers.FillProgress progress)
    {
        public readonly Plan Plan = plan;
        public readonly EntityId Entity = entity;
        public readonly FilledContainers.FillProgress Progress = progress;
        public Task<ItemsResult>? Transaction;
    }
    private sealed class TitleWork(TitlePlan plan, EntityId entity, string spot, Task<bool> task)
    {
        public readonly TitlePlan Plan = plan;
        public readonly EntityId Entity = entity;
        public readonly string Spot = spot;
        public readonly Task<bool> Task = task;
    }

    private const string Key = "containers-filled";
    // TitleEveryStep: one title search a second at 60 steps a second (each one walks every entity of the world, StepTitles)
    private const int EveryStep = 20, TitleEveryStep = 60, MaxPerSearch = 4096, MaxSearch = 1 << 20, MaxActive = 256, MaxTries = 12;

    private static readonly object Gate = new();
    private static readonly Dictionary<Guid, Plan> Plans = new();
    private static readonly Dictionary<Guid, TitlePlan> TitlePlans = new();
    private static readonly Dictionary<string, Work> Active = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, int> Tries = new(StringComparer.Ordinal);
    private static readonly Dictionary<Guid, int> SearchLimits = new();
    private static readonly HashSet<Guid> SearchWarnings = new();
    private static readonly Dictionary<EntityId, TitleWork> TitleActive = new();
    private static readonly Dictionary<(Guid Template, EntityId Entity), int> TitleTries = new();
    private static readonly Dictionary<Guid, HashSet<EntityId>> Titled = new();
    private static readonly Dictionary<Guid, int> TitleSearchLimits = new();
    private static readonly HashSet<Guid> TitleSearchWarnings = new();
    private static Dictionary<string, Guid>? _legacyAliases;
    private static long _aliasVersion;
    private const int MaxAliasHandles = 65536;
    private static IDisposable? _tick, _saving;
    private static ModContext? _data;
    private static string? _world;
    private static bool _wasRunning;
    private static int _titleNext = -1;
    private static FilledContainers? _book;
    private static bool _peekWarned;

    /// <summary>Containers given their loot since start, and the ones that could not be (for tests and the lab).</summary>
    internal static long Filled, Failed;

    /// <summary>Containers given their default open-window title since start, and the ones that could not be (for tests).</summary>
    internal static long TitledCount, TitleFailed;

    /// <summary>Set by tests that run without a game: where the records are kept, instead of the world's data.</summary>
    internal static FilledContainers? TestBook;

    /// <summary>Test seams for default container titles (used by unit tests without a running game).</summary>
    internal static Func<Guid, int, IReadOnlyList<EntityId>>? TestFindTitles;
    internal static Func<EntityId, bool>? TestReadyForTitle;
    internal static Func<EntityId, string?>? TestReadTitle;
    internal static Func<EntityId, string, Task<bool>>? TestSetTitle;
    internal static Func<EntityId, WorldPosition?>? TestTitlePosition;

    // Older clients can still send an upgrade without the server template offering one. The game would charge the
    // player and replace the chest with the client's target. Stop just these upgrades before inventory_actions.
    private static readonly Dictionary<Guid, string> KeptChests = new();
    private static IDisposable? _upgradeTick, _upgrades;

    internal static void KeepChest(string mod, Guid template)
    {
        lock (Gate)
        {
            KeptChests[template] = mod;
            if (_upgrades == null) _upgradeTick ??= BlocksBridge.AddTick("kiln blocks storage upgrades", WatchUpgrades);
        }
    }

    // Subscribe from the service's own tick, including when a game client starts hosting later.
    private static void WatchUpgrades(ulong step)
    {
        if (!ServerSide || Capabilities.Get(Gameplay.Caps.ContainerOps).State == CapabilityState.Pending) return;
        lock (Gate)
        {
            if (_upgradeTick == null) return;
            _upgradeTick.Dispose();
            _upgradeTick = null;
            try { _upgrades = Events.On<ContainerActionEvent>(static e => CheckUpgrade(e, static entity => Spawn.Inspect(entity)?.Template)); }
            catch (KilnUnavailableException x)
            {
                BlocksBridge.Log(LogLevel.Warn, $"blocks: a player with an older Kiln may still replace a mod's chest with a game chest. Kiln cannot stop the upgrade here. {x.Message}");
            }
        }
    }

    internal static void CheckUpgrade(ContainerActionEvent e, Func<EntityId, Guid?> templateOf)
    {
        if (e.Canceled || e.Action != ContainerActionKind.Upgrade || templateOf(e.Container) is not { } template) return;
        // Its own upgrades pass here: kiln-items lets only the block's offers through (container_upgrade.cpp), before anything is paid.
        if (ContainerUpgrades.HasOffers(template)) return;
        lock (Gate)
            if (KeptChests.ContainsKey(template)) e.Cancel();
    }

    private static bool ServerSide => Client.IsDedicatedServer || Client.IsHosting;

    /// <summary>A container block with a default loot: containers of this template are filled once. A mod that makes its blocks again replaces it.</summary>
    internal static void Register(ModBlocks mod, Guid template, string block, LootPlan loot)
    {
        lock (Gate)
        {
            Plans[template] = new Plan(mod.Id, block, template, loot);
            _legacyAliases = null;
            _aliasVersion++;
            _tick ??= BlocksBridge.AddTick("kiln blocks containers", OnTick);
        }
    }

    /// <summary>A container block that opted into a window title (ContainerBlock.WindowTitle): unnamed placed containers of this template receive the title once; existing player or mod names are never overwritten. A block without one registers nothing, so it costs no search.</summary>
    internal static void RegisterTitle(ModBlocks mod, Guid template, string block, string title)
    {
        lock (Gate)
        {
            TitlePlans[template] = new TitlePlan(mod.Id, block, template, title);
            _tick ??= BlocksBridge.AddTick("kiln blocks containers", OnTick);
        }
    }

    /// <summary>A mod reloads or unloads (<see cref="ModBlocks.Reset"/>): its containers are filled or titled by nothing until its blocks are made again.</summary>
    internal static void Forget(string mod)
    {
        lock (Gate)
        {
            foreach (var t in KeptChests.Where(x => x.Value == mod).Select(x => x.Key).ToList()) KeptChests.Remove(t);
            if (KeptChests.Count == 0)
            {
                _upgradeTick?.Dispose();
                _upgrades?.Dispose();
                _upgradeTick = _upgrades = null;
            }
            _legacyAliases = null;
            _aliasVersion++;
            foreach (var t in Plans.Where(x => x.Value.Mod == mod).Select(x => x.Key).ToList())
                Plans.Remove(t);
            foreach (var t in TitlePlans.Where(x => x.Value.Mod == mod).Select(x => x.Key).ToList())
                TitlePlans.Remove(t);
        }
    }

    /// <summary>Clears in-memory title tracking state (used on world close/switch and by unit tests).</summary>
    internal static void ClearTitleSession()
    {
        _titleNext = -1;
        TitleActive.Clear();
        TitleTries.Clear();
        Titled.Clear();
        TitleSearchLimits.Clear();
        TitleSearchWarnings.Clear();
    }

    /// <summary>The key of a container in the record: its template and where it stands (1/16 m cells: a prop never moves, and a position read back from a save is the same to far less).</summary>
    internal static string Spot(Guid template, WorldPosition at) =>
        $"{template:N}/{(long)Math.Round(at.X * 16)}/{(long)Math.Round(at.Y * 16)}/{(long)Math.Round(at.Z * 16)}";

    /// <summary>A container of this template that comes to stand here brings its items with it (an upgrade): it gets no first fill.</summary>
    internal static void MarkFilled(Guid template, WorldPosition at)
    {
        if (!Book(out var book)) return;
        var spot = Spot(template, at);
        book.Filled.TryAdd(spot, 0);
        // The first-fill search can run earlier in this tick. Retract its roll before Pump submits a give.
        if (Active.TryGetValue(spot, out var work) && work.Transaction != null) return;
        Active.Remove(spot);
        book.Pending.Remove(spot);
    }

    private static void OnTick(ulong step)
    {
        if (!ServerSide || !Spawn.Available || !Spawn.WorldRunning)
        {
            if (_wasRunning)
            {
                _wasRunning = false;
                ClearTitleSession();
            }
            return;
        }
        _wasRunning = true;
        var world = Saves.WorldId;
        if (_world != world)
        {
            Active.Clear();
            Tries.Clear();
            SearchLimits.Clear();
            SearchWarnings.Clear();
            ClearTitleSession();
            _world = world;
        }
        StepTitles(search: step % TitleEveryStep == 6, step);
        bool anyLoot;
        lock (Gate) anyLoot = Plans.Count > 0 || Active.Count > 0;
        if (!anyLoot) return;
        if (!Items.ResultPeekAvailable || !Saves.SnapshotStagingAvailable)
        {
            if (!_peekWarned) BlocksBridge.Log(LogLevel.Warn, "blocks: containers: default loot needs kiln.items' committed-result peek and kiln.saves' final Post staging to save safely; no loot is given on this runtime");
            _peekWarned = true;
            return;
        }
        // A service tick has no mod SynchronizationContext: never await an inventory transaction here. Poll on the tick thread instead.
        _saving ??= Events.On<WorldSavingEvent>(_ => { if (_world == Saves.WorldId && Book(out var records)) Pump(records, submit: false); }, EventPriority.Lowest);
        if (!Book(out var book)) return;
        Pump(book, submit: true);
        if (step % EveryStep != 11) return;
        Plan[] plans;
        lock (Gate) plans = [.. Plans.Values];
        foreach (var plan in plans)
        {
            if (Active.Count >= MaxActive) break;
            IReadOnlyList<EntityId> found;
            try { found = Find(plan.Template, (template, max) => Spawn.Find(template, null, 0, max)); }
            catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { continue; }
            foreach (var entity in found)
            {
                if (Active.Count >= MaxActive) break;
                if (World.Position(entity) is not { } at) continue;
                var spot = Spot(plan.Template, at);
                bool known;
                lock (Gate) known = book.Filled.ContainsKey(spot) || Active.ContainsKey(spot) || Tries.GetValueOrDefault(spot) >= MaxTries;
                if (known) continue;
                try
                {
                    if (Items.Read(entity) is not { AvailableSlots: > 0 }) { Retry(spot, plan, "its inventory is not there yet"); continue; }
                    if (!book.Pending.TryGetValue(spot, out var progress))
                        book.Pending[spot] = progress = new FilledContainers.FillProgress { Stacks = [.. plan.Loot.Roll(Random.Shared)] };
                    Active[spot] = new Work(plan, entity, progress);
                }
                catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or KeyNotFoundException) { Retry(spot, plan, e.Message); }
            }
        }
    }

    // Drains completed rename requests and (on search ticks) finds unnamed placed containers to apply their default open-window title.
    // Tick thread only: never awaits on a service tick; never overwrites an existing player or mod name.
    // Each container is titled (or found named) once: its spot goes into the world's data (FilledContainers.Titled), so a name a
    // player or a mod later clears stays cleared after a reload or when the container streams back in. No world data: no titles.
    // A search walks the world's whole entity list (Spawn.Find), so each search looks at one title plan, in turn: however many
    // container blocks there are, titles cost one walk per TitleEveryStep steps.
    internal static void StepTitles(bool search, ulong step = 0)
    {
        if (TitleActive.Count == 0 && !search) return;
        TitlePlan[] plans = [];
        if (search)
        {
            lock (Gate) plans = [.. TitlePlans.Values];
            if (plans.Length == 0)
            {
                Titled.Clear();
                TitleTries.Clear();
                if (TitleActive.Count == 0) return;
            }
        }
        if (!Book(out var book)) return;
        foreach (var (entity, work) in TitleActive.ToArray())
        {
            if (!work.Task.IsCompleted) continue;
            TitleActive.Remove(entity);
            bool ok = false;
            string? why = null;
            if (work.Task.IsCompletedSuccessfully)
            {
                ok = work.Task.Result;
                if (!ok) why = "rename did not complete (entity gone, string table full, or world closed)";
            }
            else
            {
                why = work.Task.Exception?.GetBaseException().Message ?? "canceled";
            }
            if (ok)
            {
                TitleTries.Remove((work.Plan.Template, entity));
                book.Titled[work.Spot] = (long)step;
                bool stillRegistered;
                lock (Gate) stillRegistered = TitlePlans.ContainsKey(work.Plan.Template);
                if (stillRegistered) MarkTitled(work.Plan.Template, entity);
                Interlocked.Increment(ref TitledCount);
            }
            else
            {
                RetryTitle(entity, work.Plan, why ?? "rename failed");
            }
        }
        if (!search || plans.Length == 0) return;
        // Drop tracking for unloaded/reloaded templates that no longer have a title plan.
        if (Titled.Count > plans.Length)
        {
            var activeTemplates = plans.Select(p => p.Template).ToHashSet();
            foreach (var t in Titled.Keys.Where(t => !activeTemplates.Contains(t)).ToList()) Titled.Remove(t);
            foreach (var k in TitleTries.Keys.Where(k => !activeTemplates.Contains(k.Template)).ToList()) TitleTries.Remove(k);
        }
        var hasTestHooks = TestFindTitles != null && TestReadyForTitle != null && TestReadTitle != null && TestSetTitle != null;
        if (!hasTestHooks && (!Items.ContainerNamesAvailable || !Items.ContainerRenameAvailable)) return;
        if (TitleActive.Count >= MaxActive) return;
        var findFn = TestFindTitles ?? ((template, max) => Spawn.Find(template, null, 0, max));
        var positionFn = TestTitlePosition ?? (e => World.Position(e));
        _titleNext = (_titleNext + 1) % plans.Length;
        var plan = plans[_titleNext];
        IReadOnlyList<EntityId> found;
        bool truncated;
        try { (found, truncated) = FindTitles(plan.Template, findFn); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { return; }
        if (!truncated)
        {
            // Prune destroyed entities so session memory stays bounded and recycled EntityIds (if any) are handled freshly.
            HashSet<EntityId>? live = null;
            if (Titled.TryGetValue(plan.Template, out var seen) && seen.Count > 0)
            {
                live = found.ToHashSet();
                seen.IntersectWith(live);
            }
            if (TitleTries.Count > 0)
            {
                live ??= found.ToHashSet();
                foreach (var k in TitleTries.Keys.Where(k => k.Template == plan.Template && !live.Contains(k.Entity)).ToList())
                    TitleTries.Remove(k);
            }
        }
        foreach (var entity in found)
        {
            if (TitleActive.Count >= MaxActive) break;
            if (IsTitled(plan.Template, entity) || TitleActive.ContainsKey(entity)) continue;
            if (TitleTries.GetValueOrDefault((plan.Template, entity)) >= MaxTries) continue;
            try
            {
                if (positionFn(entity) is not { } at) continue;
                var spot = Spot(plan.Template, at);
                if (book.Titled.ContainsKey(spot))
                {
                    // titled (or found named) before, in this session or an earlier one: whatever its name is now is the players' or a mod's
                    TitleTries.Remove((plan.Template, entity));
                    MarkTitled(plan.Template, entity);
                    continue;
                }
                var ready = TestReadyForTitle != null ? TestReadyForTitle(entity) : Items.Read(entity) is { AvailableSlots: > 0 };
                if (!ready)
                {
                    RetryTitle(entity, plan, "its inventory is not there yet");
                    continue;
                }
                var existing = TestReadTitle != null ? TestReadTitle(entity) : Items.ContainerName(entity);
                if (existing != null)
                {
                    // Existing player rename, saved name, or mod Items.SetContainerName: record handled and never overwrite.
                    book.Titled[spot] = (long)step;
                    TitleTries.Remove((plan.Template, entity));
                    MarkTitled(plan.Template, entity);
                    continue;
                }
                var task = TestSetTitle != null ? TestSetTitle(entity, plan.Title) : Items.SetContainerName(entity, plan.Title);
                TitleActive[entity] = new TitleWork(plan, entity, spot, task);
            }
            catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or KeyNotFoundException)
            {
                RetryTitle(entity, plan, e.Message);
            }
        }
    }

    private static (IReadOnlyList<EntityId> Found, bool Truncated) FindTitles(Guid template, Func<Guid, int, IReadOnlyList<EntityId>> find)
    {
        var limit = TitleSearchLimits.GetValueOrDefault(template, MaxPerSearch);
        var found = find(template, limit);
        var truncated = found.Count >= limit;
        if (truncated)
        {
            if (limit < MaxSearch) TitleSearchLimits[template] = Math.Min(MaxSearch, limit * 2);
            else if (TitleSearchWarnings.Add(template))
                BlocksBridge.Log(LogLevel.Warn, $"blocks: containers: template {template}: title discovery reached {MaxSearch} containers; later entities cannot be discovered until that count falls");
        }
        return (found, truncated);
    }

    private static bool IsTitled(Guid template, EntityId entity) => Titled.TryGetValue(template, out var set) && set.Contains(entity);

    private static void MarkTitled(Guid template, EntityId entity)
    {
        if (!Titled.TryGetValue(template, out var set)) Titled[template] = set = new HashSet<EntityId>();
        set.Add(entity);
    }

    private static void RetryTitle(EntityId entity, TitlePlan plan, string why)
    {
        var key = (plan.Template, entity);
        var n = TitleTries.GetValueOrDefault(key) + 1;
        TitleTries[key] = n;
        if (n < MaxTries) return;
        Interlocked.Increment(ref TitleFailed);
        BlocksBridge.Log(LogLevel.Warn, $"blocks: {plan.Mod}: container {plan.Block} {entity}: default window title \"{plan.Title}\" not set after {n} tries ({why}); leaving unnamed");
    }

    // One bounded query per search. The fixed native order must not let already-filled entries hide every later one.
    // Spawn.Find's own maximum is 2^20; grow only on later searches, and diagnose that explicit ceiling.
    internal static IReadOnlyList<EntityId> Find(Guid template, Func<Guid, int, IReadOnlyList<EntityId>> find)
    {
        var limit = SearchLimits.GetValueOrDefault(template, MaxPerSearch);
        var found = find(template, limit);
        if (found.Count >= limit)
        {
            if (limit < MaxSearch) SearchLimits[template] = Math.Min(MaxSearch, limit * 2);
            else if (SearchWarnings.Add(template))
                BlocksBridge.Log(LogLevel.Warn, $"blocks: containers: template {template}: discovery reached {MaxSearch} containers; later entities cannot be discovered until that count falls");
        }
        return found;
    }

    private static void BindBook(FilledContainers book)
    {
        if (ReferenceEquals(_book, book)) return;
        // A close/reopen of the same world keeps its GUID but detaches and deserializes its WorldData objects.
        Active.Clear();
        Tries.Clear();
        SearchLimits.Clear();
        SearchWarnings.Clear();
        ClearTitleSession();
        _book = book;
    }

    // The world's data, as Kiln.Blocks' own bundle: the keys of a mod's own are the mod's, and a service has no mod, so this has a context of its own, as Kiln.Content's missing-content record does.
    private static bool Book(out FilledContainers book)
    {
        if (TestBook != null)
        {
            book = TestBook;
            BindBook(book);
            return true;
        }
        book = null!;
        if (!BlocksBridge.WorldDataReady) return false;
        try
        {
            var records = BlocksBridge.AsData(ref _data, "kiln.blocks", () => WorldData.Get<FilledContainers>(Key));
            records.BeforeSnapshot ??= () => Pump(records, submit: false);
            BindBook(records);
            book = records;
            return true;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or InvalidDataException)
        {
            BlocksBridge.Log(LogLevel.Warn, $"blocks: containers: the world's data is not usable: {e.Message}");
            return false;
        }
    }

    // Both normal ticks and WorldSavingEvent drain completed transactions. The save handler only records results: it starts no transaction inside a snapshot.
    private static void Pump(FilledContainers book, bool submit)
    {
        foreach (var (spot, work) in Active.ToArray())
        {
            // Only the bundle that owns this roll may harvest it (also when an old world's data is serialized during a world switch).
            if (!book.Pending.TryGetValue(spot, out var progress) || !ReferenceEquals(progress, work.Progress)) continue;
            try
            {
                bool live;
                lock (Gate) live = Plans.TryGetValue(work.Plan.Template, out var plan) && ReferenceEquals(plan, work.Plan);
                // A rolled but not yet submitted stack can be saved too: capture its stable identity before names change.
                if (!submit && work.Transaction == null) CaptureItemGuids(work.Progress);
                var complete = Advance(book, spot, work.Progress, ref work.Transaction,
                    stack => Give(work.Entity, work.Progress, stack), submit && live, out var retry);
                if (!submit && !complete && retry == null && work.Transaction == null) CaptureItemGuids(work.Progress);
                if (retry != null) Retry(spot, work.Plan, retry);
                if (complete)
                {
                    Interlocked.Increment(ref Filled);
                    var text = work.Progress.Stacks.Count == 0 ? "nothing" : string.Join(", ", work.Progress.Stacks.Select(s => $"{s.Item} x{s.Count}"));
                    BlocksBridge.Log(LogLevel.Info, $"blocks: {work.Plan.Mod}: container {work.Plan.Block} {work.Entity} at {spot[(spot.IndexOf('/') + 1)..]}: default loot {text}{(work.Progress.Lost > 0 ? $" ({work.Progress.Lost} did not fit)" : "")}");
                }
                if (complete || retry != null || (!live && work.Transaction == null)) Active.Remove(spot);
            }
            catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or KeyNotFoundException or OperationCanceledException)
            {
                Retry(spot, work.Plan, e.Message);
                Active.Remove(spot);
            }
        }
    }

    internal static void CaptureItemGuids(FilledContainers.FillProgress progress)
    {
        for (var i = progress.Next; i < progress.Stacks.Count; i++)
        {
            var label = progress.Stacks[i].Item;
            if (progress.ItemGuids.ContainsKey(label)) continue;
            var item = Items.Lookup(label);
            if (item == null && LegacyAlias(label) is { } alias && alias != Guid.Empty)
                item = Items.Get(new ItemId(BlockIds.Fnv(alias))) is { } candidate && candidate.Guid == alias ? candidate : null;
            if (item == null || item.Guid == Guid.Empty || item.Id.Value == 0 || BlockIds.Fnv(item.Guid) != item.Id.Value)
                throw new InvalidOperationException($"pending default loot item '{label}' has no unambiguous native GUID; its roll is kept unchanged");
            progress.ItemGuids[label] = item.Guid;
        }
    }

    private static Task<ItemsResult> Give(EntityId entity, FilledContainers.FillProgress progress, LootStack stack)
    {
        CaptureItemGuids(progress);
        var guid = progress.ItemGuids[stack.Item];
        var id = new ItemId(BlockIds.Fnv(guid));
        if (guid == Guid.Empty || id.Value == 0 || Items.Get(id) is not { } current || current.Guid != guid)
            throw new InvalidOperationException($"pending default loot item '{stack.Item}' GUID {guid} is not in the native item registry; its roll is kept unchanged");
        return Items.Give(entity, id, stack.Count, options: GiveOptions.None);
    }

    // Legacy records had only debug names. Build one bounded index per mod generation, not a scan for every missing stack
    // on every tick. Only explicit Was aliases qualify; two different canonical GUIDs for one old name are refused.
    private static Guid? LegacyAlias(string label)
    {
        Dictionary<string, Guid>? aliases;
        long version;
        lock (Gate) { aliases = _legacyAliases; version = _aliasVersion; }
        if (aliases == null)
        {
            aliases = new(StringComparer.Ordinal);
            var count = 0;
            foreach (var handle in Blocks.AllMods.SelectMany(mod => mod.Handles.Values))
            {
                if (++count > MaxAliasHandles)
                {
                    aliases.Clear();
                    BlocksBridge.Log(LogLevel.Warn, "blocks: containers: too many block handles for legacy loot aliases; unresolved pending rolls are kept unchanged");
                    break;
                }
                var block = handle.GetType().GetProperty("Block")?.GetValue(handle);
                if (block?.GetType().GetProperty("Was")?.GetValue(block) is not string { Length: > 0 } was) continue;
                var name = handle.Mod + "." + was;
                if (aliases.TryGetValue(name, out var previous) && previous != handle.Guid) aliases[name] = Guid.Empty;
                else aliases.TryAdd(name, handle.Guid);
            }
            lock (Gate)
            {
                if (version != _aliasVersion) return null; // a concurrent reload changed what the names mean; retry next search
                _legacyAliases = aliases;
            }
        }
        return aliases.TryGetValue(label, out var guid) ? guid : null;
    }

    /// <summary>Advances one persisted roll on the calling tick. No continuation touches game state. Tests use completed/delayed transactions to exercise save boundaries.</summary>
    internal static bool Advance(FilledContainers book, string spot, FilledContainers.FillProgress progress, ref Task<ItemsResult>? transaction,
        Func<LootStack, Task<ItemsResult>> give, bool submit, out string? retry)
    {
        retry = null;
        if (transaction != null)
        {
            if (!Items.TryGetResult(transaction, out var result)) return false; // observes committed native work even before its callback; never blocks
            transaction = null;
            // NoRoom deliberately loses this stack; temporary failures retain this exact roll and retry only this stack.
            if (result.Status is not (ItemsStatus.Done or ItemsStatus.Partial or ItemsStatus.NoRoom))
            {
                retry = result.Message.Length > 0 ? result.Message : result.Status.ToString();
                return false;
            }
            progress.Lost += Math.Max(0, result.Requested - result.Done);
            progress.Next++;
        }
        if (progress.Next >= progress.Stacks.Count)
        {
            book.Filled[spot] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            book.Pending.Remove(spot);
            return true;
        }
        if (submit) transaction = give(progress.Stacks[progress.Next]);
        return false;
    }

    private static void Retry(string spot, Plan plan, string why)
    {
        int n;
        lock (Gate) Tries[spot] = n = Tries.GetValueOrDefault(spot) + 1;
        if (n < MaxTries) return;
        Interlocked.Increment(ref Failed);
        BlocksBridge.Log(LogLevel.Warn, $"blocks: {plan.Mod}: container {plan.Block}: no default loot given after {n} tries ({why}); it is left alone until the next start");
    }
}
