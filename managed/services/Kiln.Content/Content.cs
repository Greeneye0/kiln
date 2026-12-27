// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Kiln;

/// <summary>
/// The game's content registries (Forge: registries + data packs): read and change items, recipes, random loot and
/// drop tables at run time. Managed face of the native service kiln.content
/// (native/core/abi/services/kiln_content.h; usage: docs/kiln/services/content.md).
/// </summary>
/// <remarks>
/// <para>Every change belongs to the mod that made it and is a layer over the game's original value: the newest layer
/// wins (data packs in mod load order, then code changes in call order), and when a mod unloads (or hot-reloads) its
/// layers come off again. Nothing is saved; after a restart the data packs apply again at world load, and code
/// changes made in <see cref="OnReady"/> / <see cref="ContentReadyEvent"/> run again.</para>
/// <para>Data packs: a mod ships <c>content/*.json</c> in its folder; kiln.content applies them when the world's
/// registries have loaded (before the save is read and players can join), in mod load order, reports conflicts, and
/// re-applies them when a file changes or the mod is loaded, unloaded or reloaded.</para>
/// <para>Call registry APIs on the tick thread (mod code runs there). Before <see cref="Ready"/> the registries are
/// empty. <see cref="OnRoll"/> registration is any-thread; its synchronous callback runs on a game job thread and must
/// not call tick-thread APIs.</para>
/// </remarks>
public static unsafe partial class Content
{
    private static ContentNative.Table* _table;
    private static readonly object Lock = new();
    private static readonly List<(ModContext Mod, Action<ContentReadyEvent> Handler)> ReadyHandlers = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static bool _initialized;
    private static string? _lastModList;  // the list kiln.content was last sent (JSON), null before the first
    private static string[] _lastModIds = [];  // and its ids
    internal static PackModLoads Loads = new();  // replaced by tests
    private static EventSubscription? _reloads;
    private static bool _syncSoon;
    private static ulong _dispatches;  // ready dispatches so far (tick thread): a handler added before one has run in it

    internal static ContentNative.Table* T
    {
        get
        {
            if (_table == null)
            {
                _table = ContentNative.FromService((nint)Backend.Current.Service(ContentNative.Service, ContentNative.Version));
                if (_table != null) Init();
            }
            return _table;
        }
    }

    // The service's start (ServiceTick.AutoStart runs this at the first service tick): the table, then the rows.
    static Content()
    {
        _ = T;
        ContentCaps.Rows.Ensure();
        ContentRegistryNames.Register();  // the names of the recipes, perks, buffs and materials registries' entries (dev.32)
        BuffSlotCommand.Ensure();         // /kiln.buffs [player|entityId] (since 0.2.0-dev.33.38)
    }

    /// <summary>The native service is loaded (capability <c>kiln.content</c>).</summary>
    public static bool Available => T != null;

    /// <summary>The registries are loaded and the data packs applied: the question for the row <c>content.ready</c>, true
    /// only when <c>kiln.content</c> is here.</summary>
    [AnyThread]
    public static bool Ready => Status()?.Ready == true;

    // One key per field (or document) one mod wrote: a handler that writes again waits for the next step. A field's key is
    // what was written, not how: a Set and a Reset of one field by one mod are one key, so the newer replaces the older.
    // A document and a revert (no entry) keep the kind of change apart.
    internal static readonly ChangeNotices<ContentChangedEvent, (ContentChange, ContentKind?, uint, string, string)> Notices =
        new("kiln.content");

    /// <summary>Posts <see cref="ContentChangedEvent"/> for a change made from code that took. Built only while someone
    /// subscribes; a write made while one is being dispatched posts at the next step (<see cref="ChangeNotices{TEvent,TKey}"/>).</summary>
    internal static void Changed(ContentChange change, ContentEntry? entry, string path)
    {
        if (!Events.HasSubscribers<ContentChangedEvent>()) return;
        var origin = ModContext.CurrentMod?.Info.Id ?? "";
        Notices.Post((entry is null ? change : ContentChange.Set, entry?.Kind, entry?.Id ?? 0, path, origin),
            new ContentChangedEvent(change, entry?.Kind, entry?.Id ?? 0, entry?.Name ?? "", path, origin));
    }

    /// <summary>Items (<c>keen::ItemInfo</c>): id = ItemId, name = debug name (<c>Material_T1_Wood_Logs</c>).</summary>
    public static ContentRegistry Items { get; } = new(ContentKind.Items);

    /// <summary>Recipes (<c>keen::RecipeInfo</c>): id = RecipeId, name = the recipe's debug name.</summary>
    public static ContentRegistry Recipes { get; } = new(ContentKind.Recipes);

    /// <summary>Random loot per item (<c>keen::LootableItemInfo</c>): id = the item's ItemId.</summary>
    public static ContentRegistry Loot { get; } = new(ContentKind.Loot);

    /// <summary>Drop tables (default inventories of enemies and fixed chests), as the game has used them so far.</summary>
    public static ContentRegistry Drops { get; } = new(ContentKind.Drops);

    /// <summary>The registry of <paramref name="kind"/>: <see cref="Items"/>, <see cref="Recipes"/>,
    /// <see cref="Loot"/> or <see cref="Drops"/>. Throws <see cref="ArgumentOutOfRangeException"/> for another
    /// value.</summary>
    public static ContentRegistry Registry(ContentKind kind) => kind switch
    {
        ContentKind.Items => Items,
        ContentKind.Recipes => Recipes,
        ContentKind.Loot => Loot,
        ContentKind.Drops => Drops,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The service's state, or null when it is not loaded.</summary>
    public static ContentStatus? Status()
    {
        var t = T;
        if (t == null || t->GetStatus == null) return null;  // no status function: a test's partial table
        ContentNative.Status s = default;
        s.Size = (uint)sizeof(ContentNative.Status);
        if (t->GetStatus(&s) != ContentNative.Ok) return null;
        return new ContentStatus(s.Ready != 0, (s.Registries & 1) != 0, (s.Registries & 2) != 0, (s.Registries & 4) != 0,
            (s.Registries & 8) != 0, s.StackGuard != 0, (int)s.Items, (int)s.Recipes, (int)s.Loot, (int)s.Drops,
            (int)s.Packs, (int)s.PackErrors, (int)s.Conflicts, (int)s.Changed, s.Generation,
            ContentNative.Text(s.Detail, 160)) { CountedBy = NewContent.Counts };
    }

    /// <summary>
    /// Runs <paramref name="handler"/> as the calling mod every time the registries are (re)applied: at world load
    /// after the data packs, and after each data-pack reload. If the world has already loaded, it runs at the next
    /// tick. Code changes made there are owned by the mod and come off when it unloads. Dropped when the mod unloads.
    /// Since 0.2.0-dev.32.37 every loaded mod's <c>blocks/*.json</c> is compiled before the handlers run, so <c>Blocks.Find</c>
    /// finds the mod's own blocks there.
    /// </summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public static void OnReady(Action<ContentReadyEvent> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        // a late call of an unloaded mod keeps nothing of it (nor subscribes on the retired mod). The unloading instance's own
        // call (Kiln running its code as it unloads) meets 0.2.0-dev.33.23's checks, then keeps nothing either
        if (!ModContext.TryCallerOrRetired("Content.OnReady", out var caller)) return;
        var mod = caller ?? throw new InvalidOperationException("Content.OnReady must be called from mod code");
        var t = Require("Content.OnReady");
        if (ModContext.LateCall("Content.OnReady", mod)) return;
        if (!Track(mod)) return;
        if (!mod.TryRegister(() => { lock (Lock) ReadyHandlers.Add((mod, handler)); },
                () => { lock (Lock) ReadyHandlers.RemoveAll(h => ReferenceEquals(h.Mod, mod)); })) return;
        if (Ready) RunAtNextTick(mod, handler, _dispatches);
    }

    /// <summary>Loaded after the world: first make sure this mod's own data packs are in (the mod list changed), then run the
    /// handler. When a pack re-application is queued, Dispatch calls the handler right after it. That queue also holds a
    /// mod loaded again that has no packs, which kiln.content drops at its next Pre without applying or dispatching anything:
    /// the handler has not run then, so the check goes on at the next tick (<paramref name="seen"/>: the dispatches made
    /// before the handler was added, as every later one ran it).</summary>
    private static void RunAtNextTick(ModContext mod, Action<ContentReadyEvent> handler, ulong seen) =>
        mod.Scheduler.Post(() =>
        {
            SyncMods();
            if (_dispatches != seen) return;  // a re-application ran every handler, this one too
            var st = Native();
            if (st.Ready == 0) return;  // the world went away: the next world's load runs every handler, this one too
            if (st.ReloadPending != 0)
            {
                RunAtNextTick(mod, handler, seen);  // not yet known whether Dispatch comes
                return;
            }
            lock (Lock)
                if (!ReadyHandlers.Contains((mod, handler))) return;
            RunBeforeReady();
            using var admission = ModAttribution.Admit(mod);
            if (admission.Refused) return;
            var outer = ModAttribution.Capture();
            try
            {
                outer.SwitchToScheduled(mod);
                handler(new ContentReadyEvent(st.Generation, false));
            }
            finally { outer.Restore(); }
        });

    // ------------------------------------------------------------------------------------------- data packs ----

    /// <summary>Applies a data-pack document (the <c>content/*.json</c> format) as the calling mod's layers.</summary>
    /// <remarks>A late call (code of a mod that already unloaded: its thread, a timer, an await that resumed after the
    /// unload; logged once) applies nothing, not even as Kiln: the report has one <see cref="ContentReport.Errors"/> line,
    /// <see cref="LateApplyError"/>, and nothing else.</remarks>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public static ContentReport Apply(string json, string? source = null)
    {
        // before any native write; the unloading instance's own call meets 33.23's checks first (Require), then applies nothing
        if (!TryOwner("Content.Apply", out var owner, out var mod, retired: static () => Require("Content.Apply"))) return LateReport;
        return ApplyAs(owner, json, source ?? $"mod {mod.Info.Id}");
    }

    /// <summary>The one error of a late <see cref="Apply"/> or <see cref="ApplyFile"/>.</summary>
    internal const string LateApplyError = "the calling mod has unloaded (a late call): nothing was applied";

    private static ContentReport LateReport => new(0, [LateApplyError], [], []);

    /// <summary>Applies a data-pack document as a given owner's layers (Kiln.Blocks: a data-only mod's blocks).</summary>
    internal static ContentReport ApplyAs(ulong owner, string json, string src) => ApplyAs(owner, json, src, notify: true);

    /// <summary>As <see cref="ApplyAs(ulong, string, string)"/>; <paramref name="notify"/> false: no <see cref="ContentChangedEvent"/> now
    /// (an open <see cref="ContentTransaction"/> posts one when it commits).</summary>
    internal static ContentReport ApplyAs(ulong owner, string json, string src, bool notify)
    {
        var t = Require("Content.Apply");
        // Applying twice is not the same as applying once, so the report gets one chance: room for a thousand errors. Most reports are short, and the buffer is shared.
        const int cap = 1 << 21;
        var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(cap);
        nuint len = 0;
        int rc;
        string text;
        try
        {
            using (var j = new ContentNative.Utf8(json))
            using (var s = new ContentNative.Utf8(src))
                fixed (byte* b = buf)
                    rc = t->ApplyJson(owner, j.Str, s.Str, b, cap, &len);
            text = System.Text.Encoding.UTF8.GetString(buf, 0, (int)Math.Min(len, (nuint)(cap - 1)));
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buf);
        }
        if (rc != ContentNative.Ok && rc != ContentNative.InvalidArgument) throw Failure("Content.Apply", rc);
        if (rc == ContentNative.Ok) GameDataMissing.MarkDirty();
        var report = ParseReport(text, rc == ContentNative.InvalidArgument ? "not a data-pack document (JSON object)" : null,
            cut: len >= cap);
        // native says Ok also for a document whose every section was refused: an event only when something changed
        if (notify && rc == ContentNative.Ok && report.Applied > 0) Changed(ContentChange.Applied, null, src);
        return report;
    }

    /// <summary>Applies a JSON file (relative paths: from the calling mod's folder).</summary>
    /// <remarks>A late call (code of a mod that already unloaded) reads no file and applies nothing: as <see cref="Apply"/>.</remarks>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public static ContentReport ApplyFile(string path)
    {
        // a late call reads no file; the unloading instance's own call reads it as 33.23 did (its throws), then Apply's checks
        if (!ModContext.TryCallerOrRetired("Content.ApplyFile", out var caller)) return LateReport;
        var mod = caller ?? throw new InvalidOperationException("Content.ApplyFile must be called from mod code");
        var full = Path.IsPathRooted(path) ? path : Path.Combine(ModFiles.ContentDirectory(mod.Info.Directory), path);
        return Apply(File.ReadAllText(full), $"mod {mod.Info.Id}: {Path.GetFileName(full)}");
    }

    /// <summary>Takes every layer of the calling mod off (data packs of its folder stay; they follow the mod's load
    /// state). Returns how many fields were put back. Also happens automatically when the mod unloads.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public static int Revert()
    {
        var t = Require("Content.Revert");
        if (!TryOwner("Content.Revert", out var owner)) return 0;  // a late call of an unloaded mod: its changes went with it
        var n = (int)t->RevertOwner(owner);
        if (n > 0) Changed(ContentChange.Reverted, null, "");
        return n;
    }

    /// <summary>Re-reads every mod's <c>content/*.json</c> now.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public static void ReloadPacks()
    {
        var t = Require("Content.ReloadPacks");
        var rc = t->ReloadPacks();
        if (rc != ContentNative.Ok) throw Failure("Content.ReloadPacks", rc);
    }

    /// <summary>The last data-pack application as JSON: <c>{generation, packs:[{file, applied, errors, warnings}],
    /// skipped, conflicts:[...]}</c>.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public static string PackReport()
    {
        var t = Require("Content.PackReport");
        return ContentNative.ReadText(t->Report);
    }

    /// <summary>Writes every registry (schema, entries with their non-zero fields, recipe lists, drop stacks, what
    /// changed and its original) as JSON. Default: <c>kiln/data/content/dump.json</c>. Returns the path. Takes about a
    /// second for the whole item registry (the server step waits).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public static string Dump(string? path = null)
    {
        var t = Require("Content.Dump");
        var buf = stackalloc byte[1024];
        nuint len = 0;
        using var p = new ContentNative.Utf8(path ?? "");
        var rc = t->Dump(p.Str, buf, 1024, &len);
        if (rc != ContentNative.Ok) throw Failure("Content.Dump", rc);
        return ContentNative.Text(buf, 1024);
    }

    /// <summary>
    /// The stack guard: while on, the game no longer cuts stacks down to their item's max stack size (its
    /// "Deleted N items from stack" check). kiln.content switches it on by itself as soon as a max stack size is raised,
    /// so taking the raise back (unload, reload) does not delete items; it stays on until the server restarts.
    /// </summary>
    [RequiresCapability("kiln.content")]
    public static bool StackGuard
    {
        get
        {
            var t = T;
            if (t == null) return false;
            byte on = 0;
            t->StackGuard(-1, &on);
            return on != 0;
        }
        [TickThreadOnly] set
        {
            var t = Require("Content.StackGuard");
            byte on = 0;
            var rc = t->StackGuard(value ? 1 : 0, &on);
            if (rc != ContentNative.Ok) throw Failure("Content.StackGuard", rc);
        }
    }

    // ------------------------------------------------------------------------------------------- internals -----

    private static ContentNative.Status Native()
    {
        ContentNative.Status s = default;
        s.Size = (uint)sizeof(ContentNative.Status);
        if (T != null) T->GetStatus(&s);
        return s;
    }

    internal static ContentNative.Table* Require(string api)
    {
        Services.RequireTickThread(api);
        var t = T;
        if (t == null) throw ContentCaps.Off(ContentCaps.Service, "kiln.content is not available on this server");
        return t;
    }

    internal static Exception Failure(string api, int rc) =>
        rc == ContentNative.InvalidArgument ? new ArgumentException($"{api}: {ContentNative.Message(rc)}")
        : rc == ContentNative.NotFound ? new KeyNotFoundException($"{api}: {ContentNative.Message(rc)}")
        : new InvalidOperationException($"{api}: {ContentNative.Message(rc)}");

    /// <summary>The calling mod's owner (changes are attributed to it and reverted when it unloads). A late call (code of a
    /// mod that already unloaded) gets its revoked owner, untracked: kiln.content takes a revoked owner's layers off at its
    /// next probe; members that can answer "nothing" ask <see cref="TryOwner(string, out ulong)"/> instead and change
    /// nothing at all (every public member of this assembly does; Blocks.Define's ledger is the one caller left). Kiln's
    /// own call outside a mod throws, as before.</summary>
    internal static ulong Owner(string api) => Owner(api, out _);

    internal static ulong Owner(string api, out ModContext mod, string outside = "content changes must be made from mod code")
    {
        var late = !ModContext.TryCaller(api, out var caller);
        mod = caller ?? throw new InvalidOperationException(outside);
        if (!late) Track(mod);  // late: its owner is revoked and nothing tracks it; kiln.content drops what it adds
        return mod.Owner;
    }

    /// <summary>The calling mod's owner, tracked, for a member that changes content: false for a late call (code of a mod
    /// that already unloaded; logged once per mod and <paramref name="api"/>), and the member does nothing. Kiln's own call
    /// outside a mod throws, as before.</summary>
    internal static bool TryOwner(string api, out ulong owner) => TryOwner(api, out owner, out _);

    /// <inheritdoc cref="TryOwner(string, out ulong)"/>
    /// <param name="api">The member, for the log line.</param>
    /// <param name="owner">The owner; 0 when false.</param>
    /// <param name="mod">The calling mod when true.</param>
    /// <param name="outside">The message of the throw for Kiln's own call outside a mod.</param>
    /// <param name="retired">For a member that keeps 0.2.0-dev.33.23's checks for the unloading instance's own call (Kiln
    /// running the mod's code as it unloads, the instance on the thread): those checks (the tick thread, the service, the
    /// arguments), run for that instance in 33.23's order and throwing as they did; then false, logged once, and the member
    /// does nothing. Null: that call is late, as every other.</param>
    internal static bool TryOwner(string api, out ulong owner, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ModContext? mod,
        string outside = "content changes must be made from mod code", Action? retired = null)
    {
        owner = 0;
        if (!(retired is null ? ModContext.TryCaller(api, out mod) : ModContext.TryCallerOrRetired(api, out mod))) return false;
        if (mod is null) throw new InvalidOperationException(outside);
        if (!mod.Alive) retired?.Invoke();  // the unloading instance's own call: 33.23's checks, throwing as they did
        if (ModContext.LateCall(api, mod)) return false;
        if (!Track(mod))
        {
            ModContext.LateCall(api, mod);  // it went meanwhile
            return false;
        }
        owner = mod.Owner;
        return true;
    }

    // Subscribes the mod's cleanup once per instance. False when the mod is gone: nothing is subscribed (it would never
    // run) and the caller backs out. Checked and subscribed under one lock.
    private static bool Track(ModContext mod)
    {
        lock (Lock)
        {
            if (Watched.Contains(mod)) return true;
            if (!mod.TryOnRetiring(() => Untrack(mod))) return false;
            Watched.Add(mod);
        }
        var t = T;
        if (t != null)
        {
            var label = $"mod {mod.Info.Id}";
            using var s = new ContentNative.Utf8(label);
            t->LabelOwner(mod.Owner, s.Str);
        }
        return true;
    }

    private static void Untrack(ModContext mod)
    {
        lock (Lock)
        {
            Watched.Remove(mod);
            ReadyHandlers.RemoveAll(h => ReferenceEquals(h.Mod, mod));
        }
        NewContent.ForgetLooks(mod.Owner);
        var tt = T;
        if (tt != null) tt->RevertOwner(mod.Owner);  // Retire runs on the tick thread
    }

    private static void Init()
    {
        if (_initialized) return;
        _initialized = true;
        if (ContentNative.HasGameItemText(_table)) GameItemTexts.StockLabel = GameItemTextSync.Label;
        ulong h = 0;
        _table->SubscribeReady(0, &OnNativeReady, null, &h);
        ServiceTick.Add("kiln content packs", static (in TickInfo tick) =>
        {
            // from the service's own tick, so the subscription is the service's (a mod's would end with the mod)
            _reloads ??= Events.On<ModReloadedEvent>(OnModReloaded);
            // each periodic check on a step of its own, so that they do not all land in one
            if (tick.Step % 25 == 2 || _lastModList == null || _syncSoon) SyncMods();
            MissingContent.Tick(tick.Step);
            if (tick.Step % 25 == 12) DefinitionsExport.Tick(tick.Step);  // kiln/state/content-definitions.json (launcher)
        });
        ContentSync.Start();  // server -> client content sync (ContentSync.cs, docs/kiln/sync.md)
        StationMenuSync.Start();  // station menus with tabs of their own: channel kiln:station-menu (StationMenuSync.cs)
    }

    internal static void OnModReloaded(ModReloadedEvent e)
    {
        Loads.Reloaded(e.Id, null);
        foreach (var dependent in e.Cascade) Loads.Reloaded(dependent, e.Id);
        _syncSoon = true;  // at the next tick, not within 25 steps
    }

    private static bool SameIds(ModEntry[] loaded, string[] ids)
    {
        if (loaded.Length != ids.Length) return false;
        for (var i = 0; i < ids.Length; i++)
            if (!string.Equals(loaded[i].Id, ids[i], StringComparison.Ordinal)) return false;
        return true;
    }

    /// <summary>Tells the native service which mods are loaded, in the data-pack order (the load order, each mod keeping the place it
    /// first had: PackModLoads.InPackOrder): their data packs apply, others not; and which of them were loaded again under the same
    /// id (a reload, or an unload and a load since the last sync): their packs come off and apply again from their current files,
    /// as after an unload and a load.</summary>
    internal static void SyncMods()
    {
        _syncSoon = false;
        if (ModsBackend.Current is null || _table == null) return;
        // in the data-pack order: each mod in the place it first had (a reloaded mod keeps the start's), not by load index
        var loaded = Loads.InPackOrder(Kiln.Mods.All.Where(m => m.State == ModState.Loaded).OrderBy(m => m.LoadIndex), m => m.Id).ToArray();
        var loads = new List<(string, ulong, string)>(loaded.Length);
        foreach (var entry in loaded)
        {
            var context = entry.Info is { } info ? ModContext.FindLive(info) : null;
            if (context is not null) Track(context);
            loads.Add((entry.Id, context?.Owner ?? 0, entry.Version));
        }
        var again = Loads.Next(loads);
        var listChanged = _lastModList is null || !SameIds(loaded, _lastModIds);  // a new load or version alone is `again`
        if (listChanged)
        {
            _lastModIds = Array.ConvertAll(loaded, m => m.Id);
            _lastModList = JsonSerializer.Serialize(_lastModIds);
            using var s = new ContentNative.Utf8(_lastModList);
            _table->PackMods(s.Str);
        }
        if (again.Count == 0) return;
        if (ContentNative.HasPackModReloaded(_table))
        {
            foreach (var (id, reason) in again)
            {
                using var m = new ContentNative.Utf8(id);
                using var r = new ContentNative.Utf8(reason);
                _table->PackModReloaded(m.Str, r.Str);
            }
            return;
        }
        // An older kiln.content: one re-application of every pack covers every mod loaded again (the tick thread of its
        // world, else it refuses and nothing changes). A changed list re-applies them at its next Pre already.
        foreach (var (id, reason) in again)
            try { Backend.Current.Log(0, LogLevel.Info, $"Kiln.Content: mod {id} {reason}: re-applying data packs"); } catch { }
        if (!listChanged && _table->ReloadPacks != null) _table->ReloadPacks();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeReady(ulong generation, uint reason, void* user)
    {
        try
        {
            Dispatch(generation, reason == 1);
        }
        catch (Exception e)
        {
            try { Backend.Current.Log(0, LogLevel.Error, $"Kiln.Content: ready dispatch failed: {e}"); } catch { }
        }
    }

    /// <summary>Runs on the tick thread before every ready dispatch's handlers (and before a late handler's first run): Kiln.Blocks compiles
    /// the loaded mods' blocks/*.json there, so a mod's handler finds its own blocks and their items count as defined below.</summary>
    internal static event Action? BeforeReady;

    private static void RunBeforeReady()
    {
        GameDataSectionStarter.StartBlocks();  // a data-only mod's blocks/ folder: Kiln.Blocks may not have started yet
        var outer = ModAttribution.Capture();
        outer.SwitchTo(null);  // Kiln's own work, as the data pass on its service tick: no mod is the caller
        try { BeforeReady?.Invoke(); }
        catch (Exception e)
        {
            try { Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Content: before the ready handlers: {e.Message}"); } catch { }
        }
        finally
        {
            outer.Restore();
        }
    }

    /// <summary>A Content.OnReady handler (or combined dispatch across handlers) at or above this logs a warning
    /// naming its owner, matching native kiln.content's 250 ms Pre warning threshold (pre_parts.h).</summary>
    internal const double SlowReadyWarnMs = 250;

    /// <summary>Tests: a clock in <see cref="Stopwatch"/> ticks in place of <see cref="Stopwatch.GetTimestamp"/>.</summary>
    internal static Func<long>? ReadyTimingClock;

    private static long ReadyNow() => ReadyTimingClock is null ? Stopwatch.GetTimestamp() : ReadyTimingClock();

    internal static long ReadyTicksOf(double ms) => (long)(ms * Stopwatch.Frequency / 1000.0);

    private static double ReadyMsOf(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    internal static void Dispatch(ulong generation, bool reload)
    {
        _dispatches++;
        RunBeforeReady();
        MissingContent.OnReady(reload);  // placeholders for recorded items nobody defines, before the save is read
        (ModContext Mod, Action<ContentReadyEvent> Handler)[] handlers;
        lock (Lock) handlers = ReadyHandlers.ToArray();
        var ev = new ContentReadyEvent(generation, reload);
        var outer = ModAttribution.Capture();
        var warnTicks = ReadyTicksOf(SlowReadyWarnMs);
        Span<long> durations = handlers.Length <= 64 ? stackalloc long[handlers.Length] : new long[handlers.Length];
        Span<byte> flags = handlers.Length <= 64 ? stackalloc byte[handlers.Length] : new byte[handlers.Length];
        long totalTicks = 0;
        try
        {
            for (var i = 0; i < handlers.Length; i++)
            {
                var (mod, handler) = handlers[i];
                // Both retirement and a refused library callback leave an empty timing slot.
                durations[i] = 0;
                flags[i] = 0;
                if (!mod.Alive) continue;
                using var admission = ModAttribution.Admit(mod);
                if (admission.Refused) continue;
                outer.SwitchToScheduled(mod);
                var start = ReadyNow();
                long elapsed;
                var threw = false;
                try
                {
                    handler(ev);
                    elapsed = ReadyNow() - start;
                }
                catch (Exception e)
                {
                    elapsed = ReadyNow() - start;
                    threw = true;
                    try { mod.Log.Error(e, "Content.OnReady handler threw"); } catch { }
                }
                if (elapsed < 0) elapsed = 0;
                durations[i] = elapsed;
                byte state = 1;
                if (threw) state |= 2;
                totalTicks += elapsed;
                if (elapsed >= warnTicks)
                {
                    state |= 4;
                    WarnSlowReady(mod.Owner, FormatSlowReadyHandler(mod.Info.Id, ReadyMsOf(elapsed), threw));
                }
                flags[i] = state;
            }
        }
        finally
        {
            outer.Restore();
        }
        if (totalTicks >= warnTicks) WarnSlowReadyTotals(handlers, durations, flags, totalTicks, warnTicks);
        if (Events.HasSubscribers<ContentReadyEvent>()) Events.Post(ev);
    }

    private static void WarnSlowReady(ulong owner, string message)
    {
        try { Backend.Current.Log(owner, LogLevel.Warn, message); } catch { }
    }

    private static string FormatSlowReadyHandler(string modId, double ms, bool threw) =>
        threw
            ? string.Create(CultureInfo.InvariantCulture, $"Kiln.Content: Content.OnReady handler for mod '{modId}' took {ms:F0} ms before throwing")
            : string.Create(CultureInfo.InvariantCulture, $"Kiln.Content: Content.OnReady handler for mod '{modId}' took {ms:F0} ms");

    private static string FormatSlowReadyModHandlers(string modId, double ms, int count, int threwCount) =>
        threwCount > 0
            ? string.Create(CultureInfo.InvariantCulture, $"Kiln.Content: Content.OnReady handlers for mod '{modId}' took {ms:F0} ms across {count} handlers ({threwCount} threw)")
            : string.Create(CultureInfo.InvariantCulture, $"Kiln.Content: Content.OnReady handlers for mod '{modId}' took {ms:F0} ms across {count} handlers");

    private static void WarnSlowReadyTotals((ModContext Mod, Action<ContentReadyEvent> Handler)[] handlers,
        ReadOnlySpan<long> durations, ReadOnlySpan<byte> flags, long totalTicks, long warnTicks)
    {
        var totals = new List<(ModContext Mod, long Ticks, long UnwarnedTicks, int Ran, int Threw, int Order)>();
        var indexByMod = new Dictionary<ModContext, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < handlers.Length; i++)
        {
            var state = flags[i];
            if ((state & 1) == 0) continue;
            var mod = handlers[i].Mod;
            var threw = (state & 2) != 0 ? 1 : 0;
            var unwarned = (state & 4) != 0 ? 0L : durations[i];
            if (indexByMod.TryGetValue(mod, out var idx))
            {
                var cur = totals[idx];
                totals[idx] = (cur.Mod, cur.Ticks + durations[i], cur.UnwarnedTicks + unwarned, cur.Ran + 1, cur.Threw + threw, cur.Order);
            }
            else
            {
                indexByMod[mod] = totals.Count;
                totals.Add((mod, durations[i], unwarned, 1, threw, totals.Count));
            }
        }
        long remainingUnwarnedTicks = 0;
        foreach (var entry in totals)
        {
            if (entry.UnwarnedTicks >= warnTicks)
            {
                WarnSlowReady(entry.Mod.Owner, FormatSlowReadyModHandlers(entry.Mod.Info.Id, ReadyMsOf(entry.Ticks), entry.Ran, entry.Threw));
                continue;
            }
            remainingUnwarnedTicks += entry.UnwarnedTicks;
        }
        if (remainingUnwarnedTicks < warnTicks || totals.Count == 0) return;
        totals.Sort(static (a, b) =>
        {
            var cmp = b.Ticks.CompareTo(a.Ticks);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });
        var parts = new List<string>(Math.Min(5, totals.Count));
        foreach (var entry in totals)
        {
            if (parts.Count >= 5) break;
            if (entry.Ticks <= 0 && parts.Count > 0) break;
            var ms = ReadyMsOf(entry.Ticks);
            parts.Add(entry.Threw > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{entry.Mod.Info.Id} {ms:F0} ms (threw)")
                : string.Create(CultureInfo.InvariantCulture, $"{entry.Mod.Info.Id} {ms:F0} ms"));
        }
        WarnSlowReady(0, string.Create(CultureInfo.InvariantCulture,
            $"Kiln.Content: Content.OnReady callbacks took {ReadyMsOf(totalTicks):F0} ms across {totals.Count} mods (slowest: {string.Join(", ", parts)})"));
    }

    // cut: native wrote only the first cap - 1 bytes of a longer report. The document was applied all the same, so its
    // count is read from the start of the text ("applied" is the report's first key), and the report says it was cut.
    private static ContentReport ParseReport(string text, string? fallbackError, bool cut = false)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var conflicts = new List<ContentConflict>();
        var applied = 0;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrEmpty(text) ? "{}" : text);
            var r = doc.RootElement;
            if (r.TryGetProperty("applied", out var a)) applied = a.GetInt32();
            if (r.TryGetProperty("errors", out var e)) errors.AddRange(e.EnumerateArray().Select(x => x.GetString() ?? ""));
            if (r.TryGetProperty("warnings", out var w)) warnings.AddRange(w.EnumerateArray().Select(x => x.GetString() ?? ""));
            if (r.TryGetProperty("conflicts", out var c))
                foreach (var x in c.EnumerateArray())
                    conflicts.Add(new ContentConflict(x.GetProperty("field").GetString() ?? "", x.GetProperty("winner").GetString() ?? "",
                        x.GetProperty("winnerValue").GetString() ?? "", x.GetProperty("loser").GetString() ?? "",
                        x.GetProperty("loserValue").GetString() ?? ""));
        }
        catch (JsonException)
        {
            if (cut) applied = LeadingApplied(text);
            errors.Add(cut ? "the report could not be read (longer than 2 MiB, cut)" : "the report could not be read");
        }
        if (fallbackError != null && errors.Count == 0) errors.Add(fallbackError);
        return new ContentReport(applied, errors, warnings, conflicts);
    }

    // The top-level "applied" of a report cut short, read as far as the text goes; 0 when it is not there.
    private static int LeadingApplied(string text)
    {
        var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(text), isFinalBlock: false, state: default);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return 0;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 0) return 0;
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
                var name = reader.ValueTextEquals("applied"u8);
                if (!reader.Read()) return 0;
                if (name) return reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var n) ? n : 0;
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray && !reader.TrySkip()) return 0;
            }
        }
        catch (JsonException)
        {
            // not a report at all
        }
        return 0;
    }
}

/// <summary>One registry (items, recipes, loot, drops). Entries are looked up by debug name (exact, then ignoring
/// case), <c>"0x1234abcd"</c> / decimal id, or (drops) the table GUID.</summary>
public sealed unsafe class ContentRegistry : IReadOnlyList<ContentEntry>
{
    private IReadOnlyList<ContentField>? _fields;
    private Dictionary<string, ContentField>? _byPath;

    internal ContentRegistry(ContentKind kind) => Kind = kind;

    /// <summary>Which registry this is.</summary>
    public ContentKind Kind { get; }

    /// <summary>Entries in the registry (0 until <see cref="Content.Ready"/>).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public int Count
    {
        get
        {
            var t = Content.Require("ContentRegistry.Count");
            return (int)t->Count((uint)Kind);
        }
    }

    /// <summary>The entry at <paramref name="index"/>, 0 to <see cref="Count"/> - 1. Throws
    /// <see cref="ArgumentOutOfRangeException"/> for an index outside the registry.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public ContentEntry this[int index]
    {
        get
        {
            var t = Content.Require("ContentRegistry[]");
            ContentNative.Entry e = default;
            e.Size = (uint)sizeof(ContentNative.Entry);
            var rc = t->EntryAt((uint)Kind, (uint)index, &e);
            if (rc != ContentNative.Ok) throw new ArgumentOutOfRangeException(nameof(index), ContentNative.Message(rc));
            return new ContentEntry(this, e);
        }
    }

    /// <summary>The entry for a name, id or GUID, or null.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public ContentEntry? Get(string key)
    {
        var t = Content.Require("ContentRegistry.Get");
        ContentNative.Entry e = default;
        e.Size = (uint)sizeof(ContentNative.Entry);
        using var k = new ContentNative.Utf8(key);
        var rc = t->Find((uint)Kind, k.Str, &e);
        return rc == ContentNative.Ok ? new ContentEntry(this, e) : null;
    }

    /// <summary>The entry with this id (an item's id, a recipe's id), or null.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public ContentEntry? Get(uint id) => Get("0x" + id.ToString("x8"));

    /// <summary>The entry of this item, or null.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public ContentEntry? Get(ItemId item) => Get(item.Value);

    /// <summary>Every field of the registry's struct, from the game's reflection.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public IReadOnlyList<ContentField> Fields
    {
        get
        {
            if (_fields != null) return _fields;
            var t = Content.Require("ContentRegistry.Fields");
            var n = t->FieldCount((uint)Kind);
            if (n == 0) return [];
            var list = new List<ContentField>((int)n);
            for (uint i = 0; i < n; i++)
            {
                ContentNative.Field f = default;
                f.Size = (uint)sizeof(ContentNative.Field);
                if (t->FieldAt((uint)Kind, i, &f) != ContentNative.Ok) continue;
                var values = new List<(string, long)>((int)f.EnumCount);
                for (uint k = 0; k < f.EnumCount; k++)
                {
                    NativeStr name;
                    long v = 0;
                    if (t->EnumName((uint)Kind, i, k, &name, &v) == ContentNative.Ok) values.Add((name.ToString(), v));
                }
                list.Add(new ContentField((int)i, f.Path.ToString(), f.TypeName.ToString(), (int)f.Offset, f.Bytes,
                    (ContentValueType)f.ValueType, f.IsSigned != 0, f.Writable != 0, (ContentEnumKind)f.EnumKind, values)
                {
                    IsReference = (f.FieldFlags & ContentNative.FieldRef) != 0 ||
                                  (t->Header.Version < 4 && f.ValueType == (byte)ContentValueType.Guid && f.TypeName.ToString() != "keen::Guid"),
                });
            }
            _byPath = list.GroupBy(x => x.Path).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            return _fields = list;
        }
    }

    /// <summary>The field with this path (ignoring case), or null.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public ContentField? Field(string path)
    {
        _ = Fields;
        return _byPath != null && _byPath.TryGetValue(path, out var f) ? f : null;
    }

    /// <summary>Every entry of the registry, in order. It reads each one from the game as you go.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public IEnumerator<ContentEntry> GetEnumerator()
    {
        var n = Count;
        for (var i = 0; i < n; i++) yield return this[i];
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>One entry of a registry: an item, a recipe, an item's random-loot data, or a drop table. A handle: values
/// are read from the game each time.</summary>
public sealed unsafe class ContentEntry
{
    private readonly ContentRegistry _registry;

    // Last live output observed for this handle. A worker can name an edited recipe without reading game memory.
    private long _recipeOutput = -1;

    internal ContentEntry(ContentRegistry registry, in ContentNative.Entry e)
    {
        _registry = registry;
        Id = e.Id;
        Name = e.Name.ToString();
        Modified = (e.Flags & 1) != 0;
        fixed (byte* g = e.Guid) Guid = new Guid(new ReadOnlySpan<byte>(g, 16));
        if (registry.Kind == ContentKind.Recipes && Modified) _ = FirstRecipeOutput();
    }

    internal ItemId? FirstRecipeOutput()
    {
        if (Game.IsTickThread)
        {
            var t = Content.T;
            if (t != null && t->Stacks != null)
            {
                ContentNative.Stack first = default;
                uint count = 0;
                var rc = t->Stacks((uint)Kind, Id, ContentNative.Outputs, &first, 1, &count);
                if (rc is ContentNative.Ok or ContentNative.BufferTooSmall)
                    Volatile.Write(ref _recipeOutput, count == 0 ? 0 : first.Item);
            }
        }
        var seen = Volatile.Read(ref _recipeOutput);
        return seen < 0 ? null : new ItemId((uint)seen);
    }

    /// <summary>The registry the entry belongs to.</summary>
    public ContentKind Kind => _registry.Kind;
    /// <summary>The entry's id: the item's id for items and loot, the recipe's id for recipes.</summary>
    public uint Id { get; }
    /// <summary>The entry's debug name.</summary>
    public string Name { get; }
    /// <summary>The entry's GUID.</summary>
    public Guid Guid { get; }

    /// <summary>At least one field differed from the game's original when this handle was made.</summary>
    public bool Modified { get; }

    /// <summary>The kind, the name and the id, for logs.</summary>
    public override string ToString() => $"{Kind} {Name} (0x{Id:x8})";

    /// <summary>
    /// What players call the entry, never null or empty (since 0.2.0-dev.31.35). An item and its loot data: the item's
    /// name (<see cref="ItemInfo.DisplayName"/>: the game's text, Kiln's shipped name, the mod's name). A recipe: its first
    /// result's name, else the recipe's own name text. A drop table: a name made from <see cref="Name"/>
    /// (<see cref="DisplayNames.FromDebugName"/>), as for anything nobody names. <see cref="DisplayNameSource"/> says which.
    /// </summary>
    /// <remarks>Any thread; never waits.</remarks>
    public string DisplayName => ContentDisplayNames.Of(this).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from. Since 0.2.0-dev.31.35.</summary>
    public DisplayNameSource DisplayNameSource => ContentDisplayNames.Of(this).Source;

    // ---- values ----

    /// <summary>The current value of a field (drops: <c>"[3].countMin"</c> addresses stack 3).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public ContentValue Get(string path) => Read(path, original: false);

    /// <summary>The game's original value of a field (before any mod changed it).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public ContentValue Original(string path) => Read(path, original: true);

    /// <summary>The current value of a field as a number: <see cref="Get(string)"/> read as
    /// <see cref="ContentValue.AsDouble"/>.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public double GetNumber(string path) => Get(path).AsDouble;

    /// <summary>Sets a field as the calling mod (a layer over the original; reverted when the mod unloads). Integers
    /// are rounded and range-checked against the field's type; times are seconds.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public void Set(string path, double value) =>
        Write(path, new ContentNative.Value { Type = (uint)ContentValueType.Float, F = value, I = (long)value });

    /// <summary>As <see cref="Set(string, double)"/>, with an integer value.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public void Set(string path, long value) =>
        Write(path, new ContentNative.Value { Type = (uint)ContentValueType.Int, I = value, F = value });

    /// <summary>As <see cref="Set(string, double)"/>, with an integer value.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public void Set(string path, int value) => Set(path, (long)value);

    /// <summary>As <see cref="Set(string, double)"/>, with a boolean value.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public void Set(string path, bool value) =>
        Write(path, new ContentNative.Value { Type = (uint)ContentValueType.Bool, I = value ? 1 : 0, F = value ? 1 : 0 });

    /// <summary>As <see cref="Set(string, double)"/>, with a time (written in seconds).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public void Set(string path, TimeSpan value) =>
        Write(path, new ContentNative.Value { Type = (uint)ContentValueType.Time, F = value.TotalSeconds, I = value.Ticks * 100 });

    /// <summary>Sets an enum field by name (<c>"Epic"</c>), a flag set by names (<c>"A,B"</c>), or a number in text.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public void Set(string path, string value)
    {
        var f = _registry.Field(PathOf(path)) ?? throw new KeyNotFoundException($"{Kind} has no field {path}");
        if (f.EnumKind != ContentEnumKind.Plain)
        {
            long bits = 0;
            foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var hit = f.Values.FirstOrDefault(v => string.Equals(v.Name, part, StringComparison.OrdinalIgnoreCase));
                if (hit.Name == null) throw new ArgumentException($"{part} is not a value of {f.TypeName}");
                bits = f.EnumKind == ContentEnumKind.Flags ? bits | (1L << (int)hit.Value) : hit.Value;
            }
            Set(path, bits);
            return;
        }
        Set(path, double.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Takes the calling mod's layer of a field off. False when the mod had none.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public bool Reset(string path)
    {
        var t = Content.Require("ContentEntry.Reset");
        if (!Content.TryOwner("ContentEntry.Reset", out var owner)) return false;  // a late call of an unloaded mod: nothing
        using var p = new ContentNative.Utf8(path);
        var rc = t->Reset(owner, (uint)Kind, Id, p.Str);
        if (rc == ContentNative.Ok) Content.Changed(ContentChange.Reset, this, path);
        return rc == ContentNative.Ok;
    }

    // Review of G4: GearStats' typed key as a Gate mod's registry edit ("@gear.<key>": kiln.content answers NOT_FOUND for every other
    // mod, which then writes the members as before). power and armour are whole tooltip numbers; socket is on or off.
    internal bool TryGearKey(string key, string member, double value)
    {
        var t = Content.Require("ContentEntry.Set");
        if (!Content.TryOwner("GearStats", out var owner)) return true;  // a late call: nothing, and no member write after it
        using var p = new ContentNative.Utf8("@gear." + key);
        var v = key == "socket"
            ? new ContentNative.Value { Type = (uint)ContentValueType.Bool, I = value != 0 ? 1 : 0, F = value != 0 ? 1 : 0 }
            : new ContentNative.Value { Type = (uint)ContentValueType.Int, I = (long)Math.Round(value), F = Math.Round(value) };
        if (t->Set(owner, (uint)Kind, Id, p.Str, &v) != ContentNative.Ok) return false;
        Content.Changed(ContentChange.Set, this, member);
        return true;
    }

    // Review of G4: takes a Gate mod's typed gear edits of this item off ("@gear"); false for every other mod, or none.
    internal bool TryResetGearKeys()
    {
        var t = Content.Require("ContentEntry.Reset");
        if (!Content.TryOwner("GearStats.Reset", out var owner)) return false;
        using var p = new ContentNative.Utf8("@gear");
        return t->Reset(owner, (uint)Kind, Id, p.Str) == ContentNative.Ok;
    }

    // ---- references (kitbash) ----

    /// <summary>
    /// Points a reference of this item at a resource the game already loaded, as the calling mod's layer (reverted
    /// with the mod, or by <see cref="Reset"/> of the field). <paramref name="key"/>: <c>model</c> (a bundle: visual
    /// entity, models, model setup, hide mask, collection model), <c>visual</c>, <c>weaponType</c>, <c>impact</c>,
    /// <c>program</c>, <c>animation</c>, <c>collectionModel</c>, <c>iconModel</c>, or the path of a reference field
    /// (<c>equipment.visualEntity</c>). <paramref name="value"/>: <c>item:&lt;name&gt;</c> (that item's value),
    /// <c>item:&lt;name&gt;.&lt;path&gt;</c>, a GUID some loaded item uses in a field of the same type (or a loaded
    /// template), or <c>none</c>. New items (definitions) take it as is; a game item needs
    /// <paramref name="allowGameItem"/> (the opt-in).
    /// </summary>
    /// <exception cref="ArgumentException">Nothing was applied (the message lists the problems).</exception>
    [TickThreadOnly]
    [RequiresCapability("content.references")]
    public IReadOnlyList<string> SetRef(string key, string value, bool allowGameItem = false) =>
        SetRefJson(key, System.Text.Json.JsonSerializer.Serialize(value), allowGameItem);

    /// <summary>Items: sets perk slots (up to 5: a perk GUID, <c>item:&lt;name&gt;</c> = that item's perk in the same
    /// slot, <c>none</c>, null = keep the slot); the perk ids follow the game data.</summary>
    [TickThreadOnly]
    [RequiresCapability("content.references")]
    public IReadOnlyList<string> SetPerks(IReadOnlyList<string?> perks, bool allowGameItem = false) =>
        SetRefJson("perks", System.Text.Json.JsonSerializer.Serialize(perks), allowGameItem);

    /// <summary><see cref="SetRef(string, string, bool)"/> with any JSON value (the data-pack form). Returns the problems of
    /// parts that were skipped.</summary>
    [TickThreadOnly]
    [RequiresCapability("content.references")]
    public IReadOnlyList<string> SetRefJson(string key, string valueJson, bool allowGameItem = false)
    {
        var t = Content.Require("ContentEntry.SetRef");
        if (!ContentNative.Has(t, 4) || t->SetRef == null) throw ContentCaps.Off(ContentCaps.References, "kiln.content has no reference support (v4)");
        if (!Content.TryOwner("ContentEntry.SetRef", out var owner)) return [];  // a late call of an unloaded mod: nothing
        const int cap = 8192;
        var buf = stackalloc byte[cap];
        nuint len = 0;
        int rc;
        using (var k = new ContentNative.Utf8(key))
        using (var v = new ContentNative.Utf8(valueJson))
            rc = t->SetRef(owner, (uint)Kind, Id, k.Str, v.Str, allowGameItem ? ContentNative.RefAllowGame : 0, buf, cap, &len);
        var problems = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(ContentNative.Text(buf, cap) is { Length: > 0 } x ? x : "{}");
            if (doc.RootElement.TryGetProperty("problems", out var p)) problems.AddRange(p.EnumerateArray().Select(e => e.GetString() ?? ""));
        }
        catch (JsonException) { }
        if (rc == ContentNative.InvalidArgument) throw new ArgumentException($"{Name}.{key}: {string.Join("; ", problems)}");
        if (rc != ContentNative.Ok) throw Content.Failure($"{Name}.{key}", rc);
        Content.Changed(ContentChange.Set, this, key);
        return problems;
    }

    /// <summary>The GUID a reference field holds now (<see cref="Guid.Empty"/> = none).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public Guid GetRef(string path) => Get(path).Guid;

    // ---- typed shortcuts ----

    /// <summary>Items: the max stack size (<c>maxStackSize</c>, 1..65535).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public int MaxStack
    {
        get => (int)Get("maxStackSize").Integer;
        set => Set("maxStackSize", (long)value);
    }

    /// <summary>Recipes: the crafting duration (<c>craftingDuration</c>; used by timed stations such as kilns).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public TimeSpan CraftingDuration
    {
        get => TimeSpan.FromSeconds(Get("craftingDuration").Number);
        set => Set("craftingDuration", value);
    }

    /// <summary>
    /// Recipes: the tank water a craft takes, in water charges (<c>waterCharges</c>; one charge is 64 of the game's water
    /// units), the recipe screen's "Water" row. At one of the six stations with a tank (Seedbed, Oven, Cooking Station,
    /// Laboratory, Coffee Brewer, Beehive) it comes from the station's tank; in a crafting menu (the player's own, the
    /// Workbench, the Kitchen, an NPC's) from the player and the base (the crafter's water containers, then the base's wells
    /// and barrels). 0: none. Setting it changes the game's recipe like <c>Set("waterCharges", value)</c>: 0..1023, as
    /// <see cref="RecipeDefinition.Water"/> takes; <see cref="Reset(string)"/> with <c>"waterCharges"</c> puts the game's back.
    /// Since 0.2.0-dev.30.3 (mod API 0.2.13).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A value below 0 or above 1023.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public int CraftingWater
    {
        get => (int)Get("waterCharges").Number;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, NewContent.MaxWater);
            Set("waterCharges", value);
        }
    }

    // ---- recipe lists, drop stacks ----

    /// <summary>Recipes: the ingredients as the game sees them now.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public IReadOnlyList<RecipeStack> Inputs => ReadStacks(ContentNative.Inputs).Select(s => new RecipeStack(new ItemId(s.Item), (int)s.Count, s.Category)).ToList();

    /// <summary>Recipes: the results.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public IReadOnlyList<RecipeStack> Outputs => ReadStacks(ContentNative.Outputs).Select(s => new RecipeStack(new ItemId(s.Item), (int)s.Count, s.Category)).ToList();

    /// <summary>Recipes: replaces the ingredients (1..32; a category input keeps its category id).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public void SetInputs(IEnumerable<RecipeStack> stacks) => WriteRecipe(ContentNative.Inputs, stacks);

    /// <summary>Recipes: replaces the results (1..32).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public void SetOutputs(IEnumerable<RecipeStack> stacks) => WriteRecipe(ContentNative.Outputs, stacks);

    /// <summary>Drops: every stack of the table, depth first over its groups.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public IReadOnlyList<DropStack> Stacks => ReadStacks(ContentNative.DropStacks)
        .Select(s => new DropStack(new ItemId(s.Item), (int)s.Count, (int)s.CountMax, s.Chance, s.Weight, (int)s.Group)).ToList();

    /// <summary>Drops: changes counts / chances / weights of the table's stacks (same stacks, same order, same items).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.content")]
    public void SetStacks(IEnumerable<DropStack> stacks)
    {
        var t = Content.Require("ContentEntry.SetStacks");
        var list = stacks.Select(s => new ContentNative.Stack
        {
            Item = s.Item.Value, Count = (uint)s.CountMin, CountMax = (uint)s.CountMax, Chance = s.Chance, Weight = s.Weight,
            Group = (uint)s.Group,
        }).ToArray();
        if (!Content.TryOwner("ContentEntry.SetStacks", out var owner)) return;  // a late call of an unloaded mod: nothing
        int rc;
        fixed (ContentNative.Stack* p = list) rc = t->SetStacks(owner, (uint)Kind, Id, ContentNative.DropStacks, p, (uint)list.Length);
        if (rc != ContentNative.Ok) throw Content.Failure("ContentEntry.SetStacks", rc);
        Content.Changed(ContentChange.Set, this, "stacks");
    }

    // ---- internals ----

    private static string PathOf(string path)
    {
        // drops: "[3].countMin" -> "countMin"
        if (path.StartsWith('[') && path.IndexOf("].", StringComparison.Ordinal) is var i and > 0) return path[(i + 2)..];
        return path;
    }

    private ContentValue Read(string path, bool original)
    {
        var t = Content.Require("ContentEntry.Get");
        ContentNative.Value cur = default, orig = default;
        using var p = new ContentNative.Utf8(path);
        var rc = t->Get((uint)Kind, Id, p.Str, &cur, &orig);
        if (rc != ContentNative.Ok) throw Content.Failure($"{Name}.{path}", rc);
        var v = original ? orig : cur;
        var iv = v.I;
        var f = _registry.Field(PathOf(path));
        string? name = null;
        if (f is { EnumKind: ContentEnumKind.Enum }) name = f.Values.FirstOrDefault(x => x.Value == iv).Name;
        else if (f is { EnumKind: ContentEnumKind.Flags })
            name = string.Join(",", f.Values.Where(x => x.Value is >= 0 and < 64 && ((iv >> (int)x.Value) & 1) != 0).Select(x => x.Name));
        var g = new Guid(new ReadOnlySpan<byte>(v.Guid, 16));
        return new ContentValue((ContentValueType)v.Type, iv, v.F, g, name);
    }

    private void Write(string path, ContentNative.Value v)
    {
        var t = Content.Require("ContentEntry.Set");
        if (!Content.TryOwner("ContentEntry.Set", out var owner)) return;  // a late call of an unloaded mod: nothing
        using var p = new ContentNative.Utf8(path);
        var rc = t->Set(owner, (uint)Kind, Id, p.Str, &v);
        if (rc != ContentNative.Ok)
        {
            var f = _registry.Field(PathOf(path));
            var hint = f == null ? "no such field" : !f.Writable ? "read-only" : $"{f.TypeName}, {f.Bytes * 8}-bit";
            throw Content.Failure($"{Name}.{path} ({hint})", rc);
        }
        Content.Changed(ContentChange.Set, this, path);
    }

    private ContentNative.Stack[] ReadStacks(uint which)
    {
        var t = Content.Require("ContentEntry.Stacks");
        const int cap = 256;
        var buf = stackalloc ContentNative.Stack[cap];
        uint n = 0;
        var rc = t->Stacks((uint)Kind, Id, which, buf, cap, &n);
        if (rc != ContentNative.Ok && rc != ContentNative.BufferTooSmall) throw Content.Failure($"{Name}.stacks", rc);
        var arr = new ContentNative.Stack[Math.Min(n, cap)];
        for (var i = 0; i < arr.Length; i++) arr[i] = buf[i];
        return arr;
    }

    private void WriteRecipe(uint which, IEnumerable<RecipeStack> stacks)
    {
        var t = Content.Require("ContentEntry.SetInputs");
        var list = stacks.Select(s => new ContentNative.Stack
        {
            Item = s.Category != 0 ? 0 : s.Item.Value, Category = s.Category, Count = (uint)s.Count, CountMax = (uint)s.Count,
            Chance = 1,
        }).ToArray();
        if (!Content.TryOwner("ContentEntry.SetInputs", out var owner)) return;  // a late call of an unloaded mod: nothing
        int rc;
        fixed (ContentNative.Stack* p = list) rc = t->SetStacks(owner, (uint)Kind, Id, which, p, (uint)list.Length);
        if (rc != ContentNative.Ok) throw Content.Failure($"{Name}.{(which == 0 ? "inputs" : "outputs")}", rc);
        Content.Changed(ContentChange.Set, this, which == 0 ? "inputs" : "outputs");
    }
}
