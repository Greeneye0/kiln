// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Kiln.Saves' engine room: the native pump, event dispatch, pending requests.</summary>
/// <remarks>Started by the module initializer (any first use of this assembly: a mod subscribing to one of its events,
/// or calling one of its classes), so mods that only use <c>[Subscribe]</c> need nothing else.</remarks>
internal static unsafe partial class SavesRuntime
{
    private const uint PumpEverySteps = 25;  // ~1 s: EntityData's destroy checks and re-matching
    private static readonly object Gate = new();
    private static int _state;  // 0 not tried, 1 active, 2 unavailable
    private static ulong _lastSeq;
    private static string? _worldFile;
    private static bool _loadedEventSeen, _boundFromSave, _labHosted;
    internal static bool NewWorldSession { get; private set; }
    internal static bool TerrainPersistenceAvailable(uint features) =>
        (features & (SavesNative.CanLoad | SavesNative.CanWrite)) == (SavesNative.CanLoad | SavesNative.CanWrite);
    internal static string? TerrainPersistenceFailure => Ensure() && SavesNative.ReadStatus() is { } status && TerrainPersistenceAvailable(status.Features)
        ? null : "persistent terrain overlays require kiln.saves to observe world loads and world writes; the sidecar cannot otherwise be bound to this world";
    private static readonly List<Pending> Requests = [];
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);

    internal static readonly WorldStore Store = new();

    private sealed class Pending
    {
        public required SaveReason Reason;
        public required ulong AfterSeq;
        public required ModContext? Mod;
        public TaskCompletionSource<SaveResult>? Save;
        public TaskCompletionSource<BackupInfo>? Backup;
        public string? BackupName;
    }

    [ModuleInitializer]
    internal static void ModuleInit()
    {
        try
        {
            // per-world configs (Kiln.Api's WorldConfig) keep their files in this world's sidecar folder, and follow it
            WorldConfigs.DirectoryProvider = OpenWorldDirectory;
            // Kiln services' own values on saved entities (Kiln.World's transform scale) live in the entity attachments
            ServiceEntityData.Store ??= new ServiceEntities();
            // Kiln services' own per-character records (Kiln.Players' gear visibility) ride ServiceCharacters
            ServiceCharacterData.Store ??= new ServiceCharacterBridge();
            // the Gate's saved records keep creatures' keys there, matched strictly (one candidate or none: never a guess)
            ServiceEntityData.UseStrict(GateKeys.Scope);
            GateNet.Identity = new GateIdentity();  // kiln:gate's interest sets see every saved entity and players' characters
            PaidChanges.Wire();  // item costs' receipts ride the world's save; paid changes (kiln#248)
            Ensure();
            SavesCaps.Rows.Ensure();
        }
        catch
        {
            // never fail a type load; Ensure is retried on first use
            _state = 0;
        }
    }

    /// <summary>The refresh found kiln.saves after all: the next use starts Kiln.Saves (ServiceCaps.WhenFound).</summary>
    internal static void LookAgain()
    {
        SavesNative.LookAgain();
        lock (Gate)
            if (_state == 2)
                _state = 0;
    }

    internal static bool Ensure()
    {
        if (_state != 0) return _state == 1;
        lock (Gate)
        {
            if (_state != 0) return _state == 1;
            var t = SavesNative.T;
            if (t == null)
            {
                _state = 2;
                // the rows exist from the start, also when kiln.saves is not there (once, unavailable)
                InstanceCapabilities.Refresh();
                InstanceCapabilities.ReportCarried();
                return false;
            }
            ulong last = 0;
            t->SetPump(0, &OnPump, null, &last);
            t->SetPumpInterval(PumpEverySteps);
            _lastSeq = last;
            _state = 1;
            // The host unloads mods on a stop signal before the game makes its shutdown save: announce that save to
            // mods while they still run. A service subscription (no mod context), so it outlives whichever mod
            // triggered this start.
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;
            try
            {
                Events.On<ServerStoppingEvent>(OnServerStopping, EventPriority.Lowest);
                // an entity Kiln itself destroys is gone for good, also a world object with no player near
                Events.On<EntityDestroyedEvent>(e => Store.Entities.Destroyed(e.Entity), EventPriority.Lowest);
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
            var st = SavesNative.ReadStatus();
            Log(LogLevel.Info, $"Kiln.Saves: started (native events from seq {last + 1}; state {StateText(st?.State ?? 0)}, " +
                               $"world {GuidOf(st)?.ToString() ?? "unknown"} revision {st?.Revision ?? 0})");
            AttachItems();
            if (!PlayerStorageNative.Attach()) Store.Storage.ReportCapability();
            InstanceCapabilities.Refresh();
            InstanceCapabilities.ReportCarried();
            if (st is { } s0 && (s0.Features & SavesNative.CanSnapshotStage) == 0)
                Log(LogLevel.Warn, "Kiln.Saves: this build has no snapshot staging: instance data is read one simulation step before the " +
                                   "game's snapshot, so identical items (twins) cannot be told apart after a restart (they are set aside)");
            return true;
        }
    }

    internal static void Log(LogLevel level, string text) => Backend.Current.Log(0, level, text);

    /// <summary>Instance data reads the game's items through Kiln.Items (kiln.items v4). Set once at the start; whether item
    /// instances are on is asked at every call, so a server without them has InstanceData off, naming items.instances.</summary>
    private static void AttachItems()
    {
        try
        {
            Store.Instances.World ??= new StorageInstanceWorld(new InstanceGame(), Store.Storage.NormalizeInstance,
                Store.Storage.InstanceParts, Store.Storage.InstancesReady);
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or MissingMethodException)
        {
            Log(LogLevel.Warn, $"Kiln.Saves: Kiln.Items could not be loaded ({e.Message}); instance data is off (items.instances)");
        }
    }

    /// <summary>The sidecar folder of the world that is open (opened now if nothing used it yet, as WorldData does); null
    /// before a new world's first save, while a hosted world is closed, or without the native service.</summary>
    private static string? OpenWorldDirectory()
    {
        if (!Ensure()) return null;
        Store.EnsureOpen();
        return Store.Root;
    }

    private static bool _shutdownAnnounced, _closingHosted;
    private static ulong _savingSeq, _snapshotSeq, _hostLoadSeq;

    /// <summary>The game's load was reported while the world's mod data could not be read yet (a deferred load): its
    /// WorldLoadedEvent goes when the data is read (the pump), so a mod never takes "no data" for the world's data.</summary>
    private static (uint Revision, bool NewWorld)? _loadedEventDeferred;
    private static uint _savingRevision;

    /// <summary>Tick thread, after the mods' own ServerStopping handlers and before they unload. The game's shutdown
    /// save comes a few steps later; what mods write now (and what they hold when they unload) goes into it.</summary>
    private static void OnServerStopping(ServerStoppingEvent e)
    {
        // A game client closing a hosted world: the game's own shutdown save has already run (its Saving/Saved events
        // went out then) and the world is going; the next hosted world is a new session with its own load.
        if (e.Reason == "world-stopping")
        {
            CharacterSync.OnWorldClosing();
            CarriedSync.OnWorldClosing();
            CloseHostedWorld();
            return;
        }
        if (_shutdownAnnounced) return;
        _shutdownAnnounced = true;
        var st = SavesNative.ReadStatus();
        var next = st is { } s ? s.Revision + 1 : 0;
        Log(LogLevel.Info, $"Kiln.Saves: server stopping ({e.Reason}): WorldSavingEvent(Shutdown) for the final save " +
                           $"(expected revision {next}) goes to mods now, before they unload");
        Store.EnsureOpen();
        GateRecords.ServerStopping();  // the mods' unload that follows ends the session for the Gate, not their removal
        if (Events.HasSubscribers<WorldSavingEvent>())
            Events.Post(new WorldSavingEvent(SaveReason.Shutdown, next, Store.WorldId, WorldFile, true, e.Step));
        CharacterSync.OnWorldSaving(SaveReason.Shutdown);
    }

    /// <summary>Drain the closed world's last events before detaching its store and completing its requests.</summary>
    private static void CloseHostedWorld()
    {
        lock (Gate) _closingHosted = true;
        try
        {
            DrainEvents();
            // The native queue coalesces backup and save callers. It drops the request at
            // world stop, even if no failure event reaches this pump before the close.
            CompleteRequests(default, false, "the hosted world closed before the save completed", closing: true);
            _savingSeq = _snapshotSeq = _hostLoadSeq = 0;
            _savingRevision = 0;
            DetachHostedWorld();
        }
        finally { lock (Gate) _closingHosted = false; }
    }

    private static void DetachHostedWorld()
    {
        ClearStop();
        NewWorldSession = false;
        _worldFile = null;
        var closed = Store.WorldId;
        _loadedEventDeferred = null;
        Store.CloseWorld();
        _loadedEventSeen = _boundFromSave = false;
        NewWorldSession = false;
        InstanceCapabilities.Refresh();
        Log(LogLevel.Info, $"Kiln.Saves: hosted world {closed ?? "(no id yet)"} closed after its shutdown save; the next world opens its own mod data when the game loads it");
    }

    /// <summary>Lab: what a hosted game's close does to the mod data, on a dedicated server (no second world exists there).</summary>
    internal static void LabCloseWorld()
    {
        CloseHostedWorld();
        _labHosted = true;
        InstanceCapabilities.Refresh();
    }

    /// <summary>Lab: what the next world's load does, for a world id and revision the test chooses.</summary>
    internal static void LabWorldLoaded(string? id, uint revision, uint unix, bool newWorld)
    {
        _worldFile = null;
        _loadedEventSeen = true;
        Reading = null;
        NewWorldSession = newWorld;
        Store.OnWorldLoaded(id, revision, unix, newWorld);
        InstanceCapabilities.Refresh();
        if (Events.HasSubscribers<WorldLoadedEvent>())
            Events.Post(new WorldLoadedEvent(Store.WorldId ?? id, revision, newWorld, WorldFile, Store.Match));
    }

    /// <summary>Test kit: the session of the open world ends, so the next one starts as a fresh process does. The world's
    /// data closes (instance data included) and the store can open the next world; the save sequence, the shutdown
    /// announcement, the cached world file and the pending requests go. The native table and its event sequence
    /// (<c>_state</c>, <c>_lastSeq</c>) live for the process and stay.</summary>
    internal static void EndSession()
    {
        ClearStop();
        Store.CloseWorld();
        Store.Reopenable();
        _shutdownAnnounced = false;
        _loadedEventSeen = _boundFromSave = false;
        NewWorldSession = false;
        _labHosted = false;
        _worldFile = null;
        _savingSeq = _snapshotSeq = _hostLoadSeq = 0;
        _savingRevision = 0;
        _loadedEventDeferred = null;
        _loading = null;
        Reading = null;
        lock (Gate)
        {
            Requests.Clear();
            Watched.Clear();
        }
        InstanceCapabilities.Forget();
        InstanceCapabilities.Refresh();
        CarriedSync.ResetForTests();
    }

    /// <summary>The world's own data can be read: always on a dedicated server (its one world's data opens before the game loads
    /// it), and on a game client once the game has loaded the hosted world.</summary>
    internal static bool WorldDataReady
    {
        get
        {
            if (!Ensure()) return true;
            if (Store.LoadDeferred) return false;  // the world's folder could not be read yet
            if (_loadedEventSeen) return true;     // the usual case, asked for every player at every tick: no call into native
            var st = SavesNative.ReadStatus();
            var hosted = _labHosted || (st is { } h && (h.Features & SavesNative.ClientHosted) != 0);
            // a lab's hosted close without the native status (the offline tests) waits for its load as a hosted game does
            return !hosted || (_boundFromSave && Store.WorldId != null);
        }
    }

    // SetPump starts at the current sequence. A late binding misses LOADED even on
    // builds that support it. Never adopt an existing hosted world as an empty one.
    private static bool NeedsHostedLoad => !_loadedEventSeen && Store.WorldId == null &&
        SavesNative.ReadStatus() is { } st && (st.Features & SavesNative.ClientHosted) != 0;

    // The items service delivers its capture on a separate queue. Check its
    // originating SAVING before it can displace the current frozen storage.
    internal static bool BindStorageBatch(Guid world, ulong seq, uint revision)
    {
        if ((_hostLoadSeq != 0 && seq <= _hostLoadSeq) ||
            (_savingSeq != 0 && (seq < _savingSeq || (seq == _savingSeq && revision != _savingRevision))))
            return false;
        var id = world == Guid.Empty ? null : world.ToString();
        if (id != null && Store.WorldId is { } current && !string.Equals(current, id, StringComparison.OrdinalIgnoreCase))
            return false;
        if (NeedsHostedLoad)
        {
            if (id == null && revision != 1) return false;
            OpenBeforeSave(id, revision);
        }
        else if (id != null) Store.AdoptWorld(id);
        return true;
    }

    private static void OpenBeforeSave(string? id, uint revision)
    {
        if (Store.ProvisionalWorld == Guid.Empty)
        {
            var prior = revision - 1;
            uint unix = 0;
            if (prior != 0 && Guid.TryParse(id, out var world) &&
                WorldStore.ReadHeader(WorldFile) is { } header && header.Guid == world && header.Revision == prior)
                unix = header.Unix;
            Store.OnWorldLoaded(prior == 0 ? null : id, prior, unix, prior == 0);
        }
        if (id != null) Store.AdoptWorld(id);
        _boundFromSave = true;
        if (_loadedEventDeferred != null) _loadedEventSeen = true;
        if (Store.LoadDeferred) InstanceCapabilities.Refresh();
        else LoadedAfterAll();
    }

    internal static string? WorldId => Store.WorldId ?? GuidOf(SavesNative.ReadStatus())?.ToString();

    internal static string? WorldFile => _worldFile ??= SavesNative.GetPath(SavesNative.PathWorldFile);

    private static Guid? GuidOf(SavesNative.Status? s)
    {
        if (s is not { HasGuid: not 0 } v) return null;
        var g = SavesNative.ToGuid(v.Guid);
        return g == Guid.Empty ? null : g;
    }

    private static string StateText(uint s) => s switch { 1 => "loading", 2 => "running", 3 => "saving", _ => "none" };

    internal static SaveStatus? ReadStatus()
    {
        if (SavesNative.ReadStatus() is not { } s) return null;
        return new SaveStatus(StateText(s.State), WorldId,
            s.LastWrittenUnixMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(s.LastWrittenUnixMs) : null, s.Revision,
            s.AutosaveIntervalNs > 0 ? TimeSpan.FromTicks(s.AutosaveIntervalNs / 100) : null, (SaveReason)s.LastReason,
            TimeSpan.FromMilliseconds(s.LastDurationMs), (long)s.Accepted, (long)s.Written, (long)s.Failed, (long)s.Refused,
            s.PendingRequest != 0, s.Slot, Store.Generation, Store.Match, (s.Features & SavesNative.CanRequest) != 0,
            (s.Features & SavesNative.CanWrite) != 0);
    }

    // ---- requests ----
    internal static Task<SaveResult> Request(SaveReason reason)
    {
        if (!Ensure()) throw SavesCaps.Off(SavesCaps.Service, "kiln.saves is unavailable");
        var p = Enqueue(reason, out var error);
        if (p == null) return Task.FromResult(new SaveResult(false, reason, 0, TimeSpan.Zero, error));
        return p.Save!.Task;
    }

    internal static Task<BackupInfo> Backup(string name)
    {
        if (!Ensure()) throw SavesCaps.Off(SavesCaps.Service, "kiln.saves is unavailable");
        SavesBackups.CheckName(name);
        var p = Enqueue(SaveReason.Backup, out var error, name);
        if (p == null) return Task.FromException<BackupInfo>(new InvalidOperationException($"backup '{name}' not started: {error}"));
        return p.Backup!.Task;
    }

    private static Pending? Enqueue(SaveReason reason, out string? error, string? name = null)
    {
        lock (Gate)
        {
            if (_closingHosted)
            {
                error = "the hosted world is closing";
                return null;
            }
            return EnqueueLocked(reason, name, out error);
        }
    }

    private static Pending? EnqueueLocked(SaveReason reason, string? name, out string? error)
    {
        var t = SavesNative.T!;
        var st = SavesNative.ReadStatus();
        error = null;
        if (st is not { } s || (s.Features & SavesNative.CanRequest) == 0)
        {
            error = "the game's save request was not found on this build";
            return null;
        }
        var mod = ModContext.CurrentMod;
        if (mod != null && !mod.TryWatchRetirement(Watched, RetireRequests))
        {
            error = "the mod has unloaded";
            return null;
        }
        var rc = t->Request((uint)reason);
        if (rc != SavesNative.Ok)
        {
            error = $"kiln.saves refused the request (rc {rc})";
            return null;
        }
        var p = new Pending { Reason = reason, AfterSeq = s.LastSeq, Mod = mod };
        if (name == null) p.Save = new TaskCompletionSource<SaveResult>();
        else
        {
            p.BackupName = name;
            p.Backup = new TaskCompletionSource<BackupInfo>();
        }
        Requests.Add(p);
        return p;
    }

    private static void RetireRequests(ModContext mod)
    {
        lock (Gate)
        {
            Requests.RemoveAll(r => ReferenceEquals(r.Mod, mod));
            Watched.Remove(mod);
        }
    }

    // ---- pump (tick thread) ----
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnPump(uint kind, void* user)
    {
        try
        {
            if (kind == SavesNative.EvLoading) PumpLoading();
            else Pump();
        }
        catch (Exception e)
        {
            try
            {
                Log(LogLevel.Error, $"Kiln.Saves: pump failed: {e}");
            }
            catch
            {
                // nothing may unwind into native code
            }
        }
    }

    private static void Pump()
    {
        if (SavesNative.T == null) return;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // service context; Events.Post sets each handler's mod
        try
        {
            DrainEvents();
            HandleLoading();  // a LOADING that waited for the previous world's close
            _warning?.Pump();
            if (Store.LoadDeferred && Store.RetryLoad()) LoadedAfterAll();
            Store.Entities.Tick();
            Store.Entities.HandOverServiceValues();
            GateRecords.Pump();
            PlayerStorageNative.Attach();
            Store.Storage.PollWrites();
            Store.Carried.PollWrites();
            Store.Instances.Tick();
            PaidChanges.Flush();
            OwnedEntityRuntime.Tick();
            InstanceCapabilities.Refresh();
            InstanceCapabilities.ReportCarried();
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    private static void DrainEvents()
    {
        var t = SavesNative.T;
        if (t == null) return;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            SavesNative.Event ev;
            while (t->NextEvent(_lastSeq, &ev) == SavesNative.Ok)
            {
                _lastSeq = ev.Seq;
                try
                {
                    Dispatch(ev);
                }
                catch (Exception e)
                {
                    Log(LogLevel.Error, $"Kiln.Saves: handling native event {ev.Seq} (kind {ev.Kind}) failed: {e}");
                    if (MemoryWarning.IsOutOfMemory(e)) SaveFailures.Failed(e);  // a world save's staging runs from here
                }
            }
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    private static void Dispatch(in SavesNative.Event ev)
    {
        var reason = (SaveReason)ev.Reason;
        Guid? guid = null;
        if ((ev.Flags & SavesNative.FlagHasGuid) != 0)
            fixed (byte* g = ev.Guid) guid = SavesNative.ToGuid(g);
        var id = guid is { } x && x != Guid.Empty ? x.ToString() : null;
        // A delayed completion must not confirm another world's staging, including
        // its storage and owned records, even if the revisions happen to coincide.
        if (ev.Kind is SavesNative.EvSaving or SavesNative.EvSnapshot or SavesNative.EvWritten &&
            id != null && Store.WorldId is { } current && !string.Equals(current, id, StringComparison.OrdinalIgnoreCase))
            return;
        switch (ev.Kind)
        {
            case SavesNative.EvStopped:
                StopSaving(DateTimeOffset.FromUnixTimeMilliseconds(ev.UnixMs), ev.Result);
                break;
            case SavesNative.EvLoading: QueueLoading(ev, id); break;
            case SavesNative.EvSaving:
            {
                _savingSeq = ev.Seq;
                _savingRevision = ev.Revision;
                _snapshotSeq = 0;
                if (reason == SaveReason.Autosave) PredictionHistory.Add(HistoryKind.Autosave);
                // Without the load event, native SAVING is the first proof of which
                // world is open. Its revision is the upcoming one, not the loaded one.
                if (NeedsHostedLoad)
                {
                    if (ev.Revision == 0 || (id == null && ev.Revision != 1)) break;
                    OpenBeforeSave(id, ev.Revision);
                }
                Store.EnsureOpen();
                if (id != null) Store.AdoptWorld(id);
                var sync = (ev.Flags & SavesNative.FlagSync) != 0;
                var announced = reason == SaveReason.Shutdown && _shutdownAnnounced;  // mods had it at ServerStopping
                if (!announced && Events.HasSubscribers<WorldSavingEvent>())
                    Events.Post(new WorldSavingEvent(reason, ev.Revision, Store.WorldId ?? id, WorldFile, sync, ev.Step));
                CharacterSync.OnWorldSaving(reason);
                CarriedSync.OnWorldSaving();
                Store.Stage(ev.Revision, reason, late: false, queued: !sync);
                break;
            }
            case SavesNative.EvSnapshot:
            {
                // Only final serialization: do not repeat WorldSaving handlers or overwrite a target after its snapshot.
                if (ev.SaveSeq == 0 || ev.SaveSeq != _savingSeq || ev.SaveSeq == _snapshotSeq || ev.Revision != _savingRevision) break;
                _snapshotSeq = ev.SaveSeq;
                Store.Stage(ev.Revision, reason, late: false, snapshot: true);
                break;
            }
            case SavesNative.EvWritten:
            {
                // Reopening the same GUID cannot make a previous visit's write current.
                // drop_world can clear the native request sequence before the callback.
                if (_hostLoadSeq != 0 && ev.SaveSeq <= _hostLoadSeq) break;
                if (_savingSeq != 0 && ev.SaveSeq != 0 &&
                    (ev.SaveSeq < _savingSeq || (ev.SaveSeq == _savingSeq && _savingRevision != 0 && ev.Revision != _savingRevision))) break;
                _worldFile = null;
                if (NeedsHostedLoad)
                {
                    if (id == null || ev.Revision == 0 || ev.SaveSeq == 0 || ev.SaveSeq != _savingSeq) break;
                    OpenBeforeSave(id, ev.Revision);
                }
                if (id != null) Store.AdoptWorld(id);
                var matchingSave = ev.SaveSeq != 0 && ev.SaveSeq == _savingSeq && ev.Revision == _savingRevision &&
                    id is not null && string.Equals(Store.WorldId, id, StringComparison.OrdinalIgnoreCase);
                Store.Commit(ev.Revision, ev.WorldUnix, reason, confirmOwnedRecords: matchingSave, carriedSequence: matchingSave ? ev.SaveSeq : 0);
                CharacterSync.OnWorldSaving(reason);  // storage is published only by the matching world-written event
                if (reason == SaveReason.Shutdown)
                {
                    // Publish any staging that finished after the world, including the host's final carried copy.
                    Store.DrainFinalWrites("the shutdown save and character sidecars");
                    Store.Writer.Release();
                }
                var dur = TimeSpan.FromMilliseconds(ev.DurationMs);
                CompleteRequests(ev, true, null);
                if (Events.HasSubscribers<WorldSavedEvent>())
                    Events.Post(new WorldSavedEvent(reason, true, ev.Revision, Store.WorldId, WorldFile, dur, 0, false));
                break;
            }
            case SavesNative.EvFailed:
            {
                var timeout = (ev.Flags & SavesNative.FlagTimeout) != 0;
                // The game retries a failed write and snapshots the world again, with no new SAVING event: that snapshot of
                // the same save is staged again.
                if (!timeout && ev.SaveSeq != 0 && ev.SaveSeq == _savingSeq) _snapshotSeq = 0;
                CompleteRequests(ev, false, timeout ? "the game did not accept the save request within 60 s" :
                    $"the game could not write the save (result {ev.Result})");
                Log(LogLevel.Warn, $"Kiln.Saves: save {(timeout ? "request timed out" : $"write failed (result {ev.Result})")} ({Saves.Text(reason)})");
                if (Events.HasSubscribers<WorldSavedEvent>())
                    Events.Post(new WorldSavedEvent(reason, false, ev.Revision, Store.WorldId, WorldFile,
                        TimeSpan.FromMilliseconds(ev.DurationMs), (int)ev.Result, timeout));
                break;
            }
            case SavesNative.EvLoaded:
            {
                _loading = null;  // the game has read the save
                Reading = null;
                _worldFile = null;
                const uint observed = SavesNative.ClientHosted | SavesNative.CanRequest;
                _hostLoadSeq = SavesNative.ReadStatus() is { } status && (status.Features & observed) == observed ? ev.Seq : 0;
                var newWorld = (ev.Flags & SavesNative.FlagNewWorld) != 0;
                NewWorldSession = newWorld;
                // The slot or account may be ambiguous before native can provide
                // the identity. Only NEW_WORLD authorizes a fresh provisional store.
                if (!newWorld && id == null && NeedsHostedLoad)
                {
                    _loadedEventDeferred = (ev.Revision, false);
                    break;
                }
                _loadedEventSeen = true;
                Store.OnWorldLoaded(id, ev.Revision, ev.WorldUnix, newWorld);
                InstanceCapabilities.Refresh();
                if (Store.LoadDeferred) _loadedEventDeferred = (ev.Revision, newWorld);
                else if (Events.HasSubscribers<WorldLoadedEvent>())
                    Events.Post(new WorldLoadedEvent(Store.WorldId ?? id, ev.Revision, newWorld, WorldFile, Store.Match));
                break;
            }
        }
    }

    internal static bool WorldLoaded => _loadedEventSeen;

    /// <summary>A deferred load was read now: the capabilities follow, and the game's load is told to mods if it came meanwhile.</summary>
    private static void LoadedAfterAll()
    {
        InstanceCapabilities.Refresh();
        if (_loadedEventDeferred is not { } e) return;
        _loadedEventDeferred = null;
        if (Events.HasSubscribers<WorldLoadedEvent>())
            Events.Post(new WorldLoadedEvent(Store.WorldId, e.Revision, e.NewWorld, WorldFile, Store.Match));
    }

    private static void CompleteRequests(in SavesNative.Event ev, bool success, string? error, bool closing = false)
    {
        List<Pending> done;
        // A failure before acceptance (timeout or world stop) has only its event sequence.
        // Later requests must survive an older write's delayed failure.
        var cutoff = !success && ev.SaveSeq == 0 ? ev.Seq : ev.SaveSeq;
        lock (Gate)
        {
            done = Requests.Where(p => closing || cutoff > p.AfterSeq).ToList();
            foreach (var p in done) Requests.Remove(p);
        }
        foreach (var p in done)
        {
            var outer = ModAttribution.Capture();
            outer.SwitchTo(p.Mod);
            try
            {
                if (p.Save != null)
                    p.Save.TrySetResult(new SaveResult(success, closing ? p.Reason : (SaveReason)ev.Reason, ev.Revision, TimeSpan.FromMilliseconds(ev.DurationMs), error));
                if (p.Backup != null)
                {
                    if (!success) p.Backup.TrySetException(new InvalidOperationException($"backup '{p.BackupName}' failed: {error}"));
                    else
                    {
                        try
                        {
                            p.Backup.TrySetResult(SavesBackups.Create(p.BackupName!, ev.Revision, ev.WorldUnix, (SaveReason)ev.Reason));
                        }
                        catch (Exception e)
                        {
                            Log(LogLevel.Error, $"Kiln.Saves: backup '{p.BackupName}' failed: {e.Message}");
                            p.Backup.TrySetException(e);
                        }
                    }
                }
            }
            finally
            {
                outer.Restore();
            }
        }
    }
}
