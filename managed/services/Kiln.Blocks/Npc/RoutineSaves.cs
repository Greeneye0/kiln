// SPDX-License-Identifier: MIT
// Villager routines across a restart (chapter 16g §4.4): the world's saved assignments (RoutineBook, Kiln.Blocks' own
// bundle of the world's data, written with every world save) follow every assignment event, and when a world is ready
// after the mods loaded (checked every step from the world's start: its data is there and no mod's data files wait for
// their pass) each saved row is decided against the plans the mods defined (RoutineStore.Restore) and bound again
// through kiln.routines' restore: the same revision for a plain rebind, a new one for a migration, the manual suspension
// kept. Removed and refused rows say so with an event. A row whose mod is not loaded waits in the book, without one, and is
// bound once the mod is there again; meanwhile it holds the villager for nobody. A Routines call made before that runs the restore first (or is
// refused "WorldLoading" while it cannot), so no change of a mod lands under the saved floor or is undone by it.
// A mod's routines come with its live owner (its code's context; a data-only mod: its blocks' owner), named to
// kiln.routines with claim_mod; after a mod's reload its saved rows are bound again under its new owner.
// Server side only. Tick thread.
namespace Kiln;

internal static unsafe class RoutineSaves
{
    private static ModContext? _data;
    // the world whose book this session restored, and the book itself: a new world, or the same world loaded again (a new
    // book object), restores again
    private static string? _restored;
    private static RoutineBook? _book;
    private static bool _warned, _toldOff, _toldNoBook, _toldSaving;
    private static IDisposable? _tick;
    // mods whose owner went while the world ran (a reload or an unload): their saved rows are bound again once they are
    // back with their plans
    private static readonly HashSet<string> Rebind = new(StringComparer.Ordinal);
    // villagers whose saved routine was refused at the restore (VersionMismatch), by owner mod: Routines.Remove clears them
    private static readonly Dictionary<uint, string> Mismatch = new();
    // villagers whose saved routine cannot run because its mod or its plan is not here: an NPC block's routine is given to
    // them as to a villager without one, and replaces the saved one
    private static readonly HashSet<uint> Idle = [];

    // A travel row refused before enqueue owns no seat. Keep its original migration announcement for the retry.
    // A null announcement denotes an NPC block's first assignment, which has no saved row yet.
    private static readonly Dictionary<uint, (string Mod, string Key, string? Announcement)> Deferred = new();
    internal static bool WaitingForTravel(uint npcId) => Deferred.ContainsKey(npcId);

    /// <summary>Set by tests that run without a game: where the assignments are kept, instead of the world's data.</summary>
    internal static RoutineBook? TestBook;
    /// <summary>Set by tests: the world's id instead of Saves.WorldId.</summary>
    internal static string? TestWorld;
    /// <summary>Whether a mod is loaded now, and the owner its calls use (tests set both).</summary>
    internal static Func<string, bool> OwnerLoaded = Mods.IsLoaded;
    internal static Func<string, ulong> OwnerOf = DefaultOwnerOf;

    private static bool ServerSide => Client.IsDedicatedServer || Client.IsHosting;

    /// <summary>Kiln.Blocks' data tick: from then on the restore is looked at every step (its own service tick).</summary>
    public static void Tick()
    {
        if (TestBook == null) _tick ??= BlocksBridge.AddTick("kiln blocks routines", _ => Ensure());
        Ensure();
    }

    /// <summary>Whether a Routines call may go to kiln.routines now: null yes (restored, or nothing to restore here), else
    /// the reason it must wait ("WorldLoading": the world's data or a mod's data files are not there yet).</summary>
    public static string? Ensure()
    {
        if (TestBook == null && (!ServerSide || !Spawn.WorldRunning)) return null;
        var t = RoutineNative.T;
        if (t == null || !RoutineNative.HasRestore(t) || !Capabilities.Is(BlockCapabilities.RoutineDecisions))
        {
            if (!_toldOff && t != null)
                BlocksBridge.Log(LogLevel.Info, $"routines: saved routines wait: {(RoutineNative.HasRestore(t) ? "routines.decisions is off" : "kiln.routines has no restore")}");
            _toldOff = true;
            return null;
        }
        if (!Book(out var book, out var world)) return TestBook == null ? "WorldLoading" : null;
        if (_restored == world && ReferenceEquals(_book, book))
        {
            if (Deferred.Count > 0 && RoutineTravelDriver.Flags() != 0) RetryTravel(t, book);
            if (AnyBack()) RebindReloaded(t, book);
            return null;
        }
        // the plans of data files compile at the data pass: restore once none is due, so no saved plan reads as missing
        if (TestBook == null && BlocksStartup.PassDue) return "WorldLoading";
        _restored = world;
        _book = book;
        Mismatch.Clear();
        Deferred.Clear();
        Rebind.Clear();
        Idle.Clear();
        Restore(t, book, world);
        BindNpcBlocks(t, book);
        RoutineTravelDriver.Restored(book);
        return null;
    }

    /// <summary>The world's routine book now (the travel driver reads its assignments and keeps its jobs there); null
    /// while the world's data is not there.</summary>
    public static RoutineBook? CurrentBook() => Book(out var book, out _) ? book : null;

    /// <summary>The owner a mod's Routines calls come with, named to kiln.routines (claim_mod).</summary>
    public static void Claim(RoutineNative.Table* t, ulong owner, string mod) => RoutineNative.Claim(t, owner, mod);

    /// <summary>Routines.Remove of a villager whose saved routine the restore refused or deferred: the saved row
    /// goes, with its event. Returns the revision, or 0 when there was none of this mod's.</summary>
    public static ulong RemoveMismatch(uint npcId, string mod)
    {
        var pending = Deferred.GetValueOrDefault(npcId);
        if (Mismatch.GetValueOrDefault(npcId) != mod && pending.Mod != mod) return 0;
        if (!Book(out var book, out _)) return 0;
        if (book.Find(npcId) is not { } row || row.Owner != mod) return 0;
        Mismatch.Remove(npcId);
        Idle.Remove(npcId);
        Deferred.Remove(npcId);
        var revision = book.NextRevision();
        book.Remove(npcId, revision);
        // A later native assignment must advance beyond the local removal tombstone.
        var t = RoutineNative.T;
        if (RoutineNative.HasRestore(t)) t->SetRevisionFloor(revision);
        MarkRemoved(book, npcId);
        Post(row, RoutineAssignmentState.Removed, revision, "Removed");
        return revision;
    }

    // An owner's new order may be in the queue before its event reaches the book. Do not enqueue
    // a deferred NPC default behind it. A refused order leaves the retry untouched.
    internal static void Queued(uint npcId, string mod, bool remove)
    {
        if (!Deferred.TryGetValue(npcId, out var pending) || pending.Mod != mod) return;
        Deferred.Remove(npcId);
        if (remove && pending.Announcement == null && _book != null) MarkRemoved(_book, npcId);
    }

    // NpcBlock.Routine: a villager an NPC block makes gets the block's routine at a world start when the world has none
    // saved for it that can run (Idle) and its owner did not remove one (RoutineBook.RemovedByOwner: the owner's removal sticks). The owner is
    // the mod's live owner (OwnerOf).
    private static void BindNpcBlocks(RoutineNative.Table* t, RoutineBook book)
    {
        foreach (var (mod, key, npcId) in RoutineRegistry.NpcBindings)
        {
            if (npcId == 0 || Kept(book, npcId) || book.RemovedByOwner.Contains(npcId)) continue;
            BindNpc(t, mod, key, npcId);
        }
    }

    // Whether the villager's saved routine keeps an NPC block's away: there is one, and its mod and plan are here.
    private static bool Kept(RoutineBook book, uint npcId) => book.Find(npcId) != null && !Idle.Contains(npcId);

    private static void BindNpc(RoutineNative.Table* t, string mod, string key, uint npcId)
    {
        var owner = OwnerOf(mod);
        Claim(t, owner, mod);
        var plan = RoutineRegistry.Find(key)?.Plan;
        if (owner == 0 || plan == null) return;
        var wire = System.Text.Encoding.UTF8.GetBytes(plan.Wire);
        ulong ticket = 0;
        int rc;
        fixed (byte* p = wire) rc = t->Assign(owner, npcId, new NativeStr { Ptr = p, Len = (nuint)wire.Length }, &Done, null, &ticket);
        var retry = Deferred.Remove(npcId);
        if (rc == RoutineNative.Ok)
        {
            Mismatch.Remove(npcId);  // it is in kiln.routines now: the owner's Remove goes there, not to the saved row it replaces
            if (Idle.Contains(npcId) && _book?.Find(npcId) is { } saved)
                BlocksBridge.Log(LogLevel.Warn, $"routines: villager 0x{npcId:x8}: its saved routine {saved.Key} of {saved.Owner} cannot run now (its mod or its plan is missing); {mod}'s NPC block's routine {key} replaces it");
            return;
        }
        if (TransientTravel(plan, rc)) Deferred[npcId] = (mod, key, null);
        if (!retry || !Deferred.ContainsKey(npcId))
            BlocksBridge.Log(LogLevel.Warn, $"routines: {mod}: the NPC block's routine {key} was not given to villager 0x{npcId:x8} (kiln.routines answered {rc})");
    }

    private static bool TransientTravel(RoutinePlan plan, int rc)
    {
        if (rc is RoutineNative.Unavailable or RoutineNative.BufferTooSmall)
            foreach (var window in plan.Windows)
                if (RoutineKinds.Travels(window.Task)) return true;
        return false;
    }

    /// <summary>An assignment event, as Kiln.Blocks posts it: the book follows. The world's teardown leaves the book as it
    /// is (the next world, or this one loaded again, restores from it).</summary>
    public static void Observe(RoutineAssignmentChangedEvent e)
    {
        if (e.Teardown)
        {
            _restored = null;
            _book = null;
            Rebind.Clear();
            Mismatch.Clear();
            Idle.Clear();
            Deferred.Clear();
            return;
        }
        if (!Book(out var book, out _))
        {
            if (!_toldNoBook) BlocksBridge.Log(LogLevel.Info, "routines: an assignment changed before the world's data is ready: not saved yet");
            _toldNoBook = true;
            return;
        }
        var after = e.After;
        if (after.Assignment == RoutineAssignmentState.Removed)
        {
            // An owner that unloads is not the owner removing its routine: the server's shutdown unloads every mod before
            // the world's last save, and a mod switched off comes back with the next start. The saved row stays; the next
            // world start binds it again when the mod and its plan are there, else it waits in the book.
            if (e.Reason == "OwnerUnloaded")
            {
                book.LastRevision = Math.Max(book.LastRevision, after.Revision);
                Rebind.Add(RoutineIdentity.ModOf(after.Key));  // bound again when the mod is back (a reload)
            }
            else if (book.Remove(after.NpcId, after.Revision))
            {
                Deferred.Remove(after.NpcId);
                Mismatch.Remove(after.NpcId);
                Idle.Remove(after.NpcId);
                MarkRemoved(book, after.NpcId);
            }
            return;
        }
        var plan = RoutineRegistry.Find(after.Key)?.Plan;
        if (plan == null || plan.Version != after.PlanVersion) return;  // not this process's plan: the saved row stays as it was
        if (!book.Record(after.NpcId, after.Owner, plan, after.Assignment == RoutineAssignmentState.ManualSuspended, after.Revision)) return;
        Deferred.Remove(after.NpcId);
        book.RemovedByOwner.Remove(after.NpcId);
        Mismatch.Remove(after.NpcId);
        Idle.Remove(after.NpcId);
        if (!_toldSaving) BlocksBridge.Log(LogLevel.Info, $"routines: the world's saved routines follow the assignments ({book.Assignments.Count} now)");
        _toldSaving = true;
    }

    internal static void Forget()
    {
        _restored = null;
        _book = null;
        _data = null;
        TestBook = null;
        TestWorld = null;
        OwnerLoaded = Mods.IsLoaded;
        OwnerOf = DefaultOwnerOf;
        Rebind.Clear();
        Mismatch.Clear();
        Idle.Clear();
        Deferred.Clear();
        _tick?.Dispose();
        _tick = null;
    }

    private static void MarkRemoved(RoutineBook book, uint npcId)
    {
        foreach (var (_, _, id) in RoutineRegistry.NpcBindings)
            if (id == npcId && !book.RemovedByOwner.Contains(npcId)) book.RemovedByOwner.Add(npcId);
    }

    // Retry only the rows refused before they reached the native queue. A reload can change the plan or owner.
    private static void RetryTravel(RoutineNative.Table* t, RoutineBook book)
    {
        if (TestBook == null && BlocksStartup.PassDue) return;
        foreach (var npc in Deferred.Keys.ToList())
        {
            if (!Deferred.TryGetValue(npc, out var pending) || Rebind.Contains(pending.Mod) || !OwnerLoaded(pending.Mod)) continue;
            var owner = OwnerOf(pending.Mod);
            if (owner == 0) continue;
            var row = book.Find(npc);
            if (pending.Announcement == null)
            {
                if (!Kept(book, npc) && !book.RemovedByOwner.Contains(npc) && RoutineRegistry.NpcBindings.Contains((pending.Mod, pending.Key, npc)))
                    BindNpc(t, pending.Mod, pending.Key, npc);
                else Deferred.Remove(npc);
                continue;
            }
            if (row == null || row.Owner != pending.Mod || row.Key != pending.Key) { Deferred.Remove(npc); continue; }
            Claim(t, owner, row.Owner);
            Apply(t, book, row, RoutineStore.Decide(row, true, RoutineRegistry.Find(row.Key)?.Plan), owner, live: true);
        }
    }

    // Whether a mod whose saved rows wait is here again. Looked at every step, for as long as a mod is missing.
    private static bool AnyBack()
    {
        foreach (var mod in Rebind)
            if (OwnerLoaded(mod)) return true;
        return false;
    }

    // A mod whose owner went while the world ran, or that was not there at the world's start, is back: its saved rows that are
    // not bound now are decided and bound again under its new owner, as at a world start.
    private static void RebindReloaded(RoutineNative.Table* t, RoutineBook book)
    {
        if (TestBook == null && BlocksStartup.PassDue) return;
        foreach (var mod in Rebind.ToList())
        {
            if (!OwnerLoaded(mod) || OwnerOf(mod) == 0) continue;
            Rebind.Remove(mod);
            var owner = OwnerOf(mod);
            Claim(t, owner, mod);
            foreach (var row in book.Assignments.Where(a => a.Owner == mod).ToList())
                Apply(t, book, row, RoutineStore.Decide(row, true, RoutineRegistry.Find(row.Key)?.Plan), owner, live: true);
        }
    }

    private static void Restore(RoutineNative.Table* t, RoutineBook book, string? world)
    {
        var rows = RoutineStore.Restore(book, world, OwnerLoaded, key => RoutineRegistry.Find(key)?.Plan);
        if (book.LastRevision > 0) t->SetRevisionFloor(book.LastRevision);
        int bound = 0, refused = 0, removed = 0;
        var waiting = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var mod in rows.Select(r => r.Saved.Owner).Distinct()) Claim(t, OwnerOf(mod), mod);
        foreach (var (saved, d) in rows)
            switch (Apply(t, book, saved, d, OwnerOf(saved.Owner), live: false))
            {
                case 1: bound++; break;
                case 2: removed++; break;
                case 3: waiting[saved.Owner] = waiting.GetValueOrDefault(saved.Owner) + 1; break;
                default: refused++; break;
            }
        BlocksBridge.Log(LogLevel.Info, $"routines: world {world}: {bound} saved routine(s) bound again, {removed} removed, {refused} refused (last revision {book.LastRevision})");
        if (waiting.Count > 0)
            BlocksBridge.Log(LogLevel.Warn, $"routines: world {world}: {waiting.Values.Sum()} saved routine(s) wait for a mod that is not loaded and stay in the save: " +
                                            string.Join(", ", waiting.Select(w => $"{w.Key} ({w.Value})")));
    }

    // One decided row: 1 bound, 2 removed, 3 waits for its mod, 0 refused. `live`: decided now (a reload), so the book still has to change
    // (RoutineStore.Restore already changed it for a world start).
    private static int Apply(RoutineNative.Table* t, RoutineBook book, SavedRoutine saved, RoutineRestoreDecision d, ulong owner, bool live)
    {
        var retry = Deferred.Remove(saved.NpcId, out var pending);
        Idle.Remove(saved.NpcId);
        switch (d.Action)
        {
            case RoutineRestore.Rebind:
            case RoutineRestore.Migrate:
            {
                var row = book.Find(saved.NpcId)!;
                if (live && d.Action == RoutineRestore.Migrate)
                    (row.PlanVersion, row.ContentHash, row.Revision) = (d.Plan!.Version, d.Plan.ContentHash, book.NextRevision());
                var reason = d.Action == RoutineRestore.Migrate ? RoutineStore.ReasonMigrated : pending.Announcement ?? "";
                var rc = owner == 0 ? RoutineNative.Unavailable : Bind(t, owner, row, d.Plan!, reason);
                if (rc == RoutineNative.Ok)
                {
                    Mismatch.Remove(row.NpcId);  // refused earlier in this world, bound now (a plain rebind sends no event): Remove goes to kiln.routines
                    return 1;
                }
                if (TransientTravel(d.Plan!, rc)) Deferred[row.NpcId] = (row.Owner, row.Key, reason);
                if (!retry || !Deferred.ContainsKey(row.NpcId))
                    BlocksBridge.Log(LogLevel.Warn, $"routines: the saved routine {saved.Key} of villager 0x{saved.NpcId:x8} was not bound again: kiln.routines refused it ({rc})");
                return 0;
            }
            case RoutineRestore.Remove:
            {
                if (live)
                {
                    book.Assignments.Remove(saved);
                    book.NextRevision();
                }
                Post(saved, RoutineAssignmentState.Removed, book.LastRevision, d.Reason!);
                return 2;
            }
            case RoutineRestore.Wait:
                Rebind.Add(saved.Owner);
                Idle.Add(saved.NpcId);
                return 3;
            default:
                if (d.Action == RoutineRestore.NotDefined) Idle.Add(saved.NpcId);
                Mismatch[saved.NpcId] = saved.Owner;
                Post(saved, RoutineAssignmentState.VersionMismatch, saved.Revision, d.Reason!);
                return 0;
        }
    }

    private static int Bind(RoutineNative.Table* t, ulong owner, SavedRoutine row, RoutinePlan plan, string reason)
    {
        var wire = System.Text.Encoding.UTF8.GetBytes(plan.Wire);
        var why = System.Text.Encoding.UTF8.GetBytes(reason);
        ulong ticket = 0;
        fixed (byte* p = wire)
        fixed (byte* r = why)
        {
            return t->Restore(owner, row.NpcId, new NativeStr { Ptr = p, Len = (nuint)wire.Length }, row.Revision,
                row.ManualSuspended ? RoutineNative.RestoreSuspended : 0, new NativeStr { Ptr = r, Len = (nuint)why.Length }, &Done, null, &ticket);
        }
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void Done(RoutineNative.Result* r, void* user)
    {
        // a refusal at the commit (another mod assigned the villager before the world was ready): that mod's routine holds
        if (r != null && r->Ok == 0)
            BlocksBridge.Log(LogLevel.Warn, $"routines: a saved routine of villager 0x{r->NpcId:x8} was not bound again: {r->Reason}");
    }

    // The owner the mod's own Routines calls come with: a mod with code, its live context's owner (Routines.* use
    // ModContext.Owner); a data-only mod, the owner Kiln made for its blocks. 0 when the mod has none in this process.
    private static ulong DefaultOwnerOf(string mod)
    {
        if (Mods.Get(mod)?.Info is { } info && ModContext.FindLive(info) is { Owner: not 0 } live) return live.Owner;
        foreach (var m in Blocks.AllMods)
            if (m.Id == mod) return m.Owner;
        return 0;
    }

    private static void Post(SavedRoutine saved, RoutineAssignmentState state, ulong revision, string reason)
    {
        var before = new RoutineSnapshot(saved.NpcId, saved.Owner, saved.Key, saved.PlanVersion, saved.Revision,
            saved.ManualSuspended ? RoutineAssignmentState.ManualSuspended : RoutineAssignmentState.PendingSpawn, -1, 0, null, RoutineTaskState.None, VillagerState.Invalid, null);
        var after = before with { Assignment = state, Revision = revision, LastReason = reason };
        Events.Post(new RoutineAssignmentChangedEvent(before, after, reason, false));
    }

    private static bool Book(out RoutineBook book, out string? world)
    {
        world = TestWorld;
        if (TestBook != null)
        {
            book = TestBook;
            return true;
        }
        book = null!;
        if (!BlocksBridge.WorldDataReady) return false;
        world = Saves.WorldId;
        try
        {
            book = BlocksBridge.AsData(ref _data, "kiln.blocks", () => WorldData.Get<RoutineBook>(RoutineStore.WorldKey));
            return true;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or InvalidDataException)
        {
            if (!_warned) BlocksBridge.Log(LogLevel.Warn, $"routines: the world's data is not usable, routines are not kept across a restart: {e.Message}");
            _warned = true;
            return false;
        }
    }
}
