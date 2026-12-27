// SPDX-License-Identifier: MIT
// Per-entity state that another Kiln service keeps (a loot chest's policy: LootChests.SetPolicy/ClearPolicy), recorded in
// Build's history beside cells and props. Since 0.2.0-dev.32.17.
//
// A state patch is one entity's before/after. A reversal puts "before" back only where the entity still has what the edit
// left, and records the inverse of what it actually changed, so redo follows the same rules as cells. Order within an
// entry: state patches go back newest first, before the entry's props are removed (a chest's policy goes before the chest).
// A patch whose entity is not there waits until the entry's removed props are put back, then applies to the identity the
// prop came back as. The first patch on a prop this reversal put back meets it fresh (no state yet); the older ones
// compare as usual. The journal's other patch kinds (cells, props, water) are not changed by this file.
//
// Identities: a prop that undo/redo puts back is a new entity. History remembers which (old id -> current id, chains
// followed) while an entry still names the old id, so a later reversal of any entry (a placement, a state patch) finds
// the prop under its new identity. An entry's own id comes first: it is used whenever that entity is still there.
//
// State that goes with a prop (since 0.2.0-dev.32.18): a service whose state on an entity is lost with the entity (a loot
// chest's policy) registers a snapshot (OnRemoval). A journaled removal reads it before the game destroys the prop and
// records it as a patch from the state to none, so undo puts it on the prop it recreates and redo takes it off again
// before it removes the prop. A prop placed and removed in one entry records neither (ForgetPlaced).
//
// Open transactions: a prop an open transaction placed and that is then removed outside it (Journal=false, another entry,
// a paste that clears props) is forgotten by that transaction, with its state patches, so a failed setup (place,
// configure, remove on failure) leaves no empty history entry. Committed history is never changed by this.
namespace Kiln;

/// <summary>What reversing one state patch did: <paramref name="Why"/> null = done (with the <paramref name="Inverse"/>
/// of what changed, or none when nothing needed to change); otherwise left alone, in plain words. <paramref name="Gone"/>:
/// the entity is not there (it may be put back later in the same reversal).</summary>
internal readonly record struct JournalStateOutcome(JournalStatePatch? Inverse, bool Gone, string? Why)
{
    public static JournalStateOutcome Done(JournalStatePatch? inverse) => new(inverse, false, null);
    public static JournalStateOutcome Missing(string why) => new(null, true, why);
    public static JournalStateOutcome Kept(string why) => new(null, false, why);
}

/// <summary>One entity's state before and after an edit, kept by the service that owns that state.</summary>
internal abstract class JournalStatePatch(EntityId entity)
{
    /// <summary>The entity the edit changed.</summary>
    public EntityId Entity { get; } = entity;

    /// <summary>Puts the state from before the edit back on <paramref name="entity"/> when it still has what the edit
    /// left. <paramref name="fresh"/>: this reversal just put the prop back under that new identity and no patch has been
    /// applied to it yet, so it has no state of the service. Tick thread; must not call into mods.</summary>
    public abstract JournalStateOutcome Reverse(EntityId entity, bool fresh);
}

internal sealed partial class JournalEntry
{
    /// <summary>State patches in the order they were made.</summary>
    public readonly List<JournalStatePatch> States = new();

    /// <summary>Forgets a prop this entry placed (and the state patches on it): the prop is gone again. False when this
    /// entry did not place it.</summary>
    internal bool ForgetPlaced(EntityId id)
    {
        if (!Placed.Remove(id)) return false;
        _placedAt?.Remove(id);
        _boundsStale = true;
        PlacedState.Remove(id);
        PlacedItems.Remove(id);
        States.RemoveAll(s => s.Entity == id);
        return true;
    }
}

// The state phase of one reversal (JournalReversal's prop step): Before() runs ahead of the props, PutBack() is told each
// removed prop it recreated, After() runs the patches that waited for one.
internal sealed class JournalStateReversal(JournalEntry entry, JournalEntry inverse, Action<string> incomplete)
{
    private readonly HashSet<EntityId> _fresh = new();  // put back by this reversal, no patch applied to it yet
    private readonly List<JournalStatePatch> _waiting = new();

    public void Before(IReadOnlySet<EntityId>? kept = null)
    {
        for (var i = entry.States.Count - 1; i >= 0; i--)
        {
            var patch = entry.States[i];
            if (kept is not null && (kept.Contains(patch.Entity) || JournalStates.AliasOf(patch.Entity) is { } now && kept.Contains(now))) continue;
            if (!Apply(patch, last: false)) _waiting.Add(patch);
        }
    }

    public void PutBack(EntityId was, EntityId now)
    {
        JournalStates.Alias(was, now);
        _fresh.Add(now);
    }

    public void After()
    {
        foreach (var s in _waiting) Apply(s, last: true);
        _waiting.Clear();
    }

    // The patch's own entity, else the identity an undo/redo put it back as. False: not there yet; it waits for After().
    private bool Apply(JournalStatePatch patch, bool last)
    {
        var o = Reverse(patch, patch.Entity);
        if (o.Gone && JournalStates.AliasOf(patch.Entity) is { } now) o = Reverse(patch, now);
        if (o.Gone && !last) return false;
        if (o.Why is { } why) incomplete(why);
        else if (o.Inverse is { } inv) inverse.States.Add(inv);
        return true;
    }

    private JournalStateOutcome Reverse(JournalStatePatch patch, EntityId target)
    {
        var o = patch.Reverse(target, _fresh.Contains(target));
        if (o.Why is null) _fresh.Remove(target);  // it has this patch's state now: the next one compares
        return o;
    }
}

internal static class JournalStates
{
    // The services whose state goes with a removed prop (OnRemoval); copied on change, read without the lock.
    private static Func<EntityId, JournalStatePatch?>[] _removal = [];
    private static readonly object RemovalLock = new();

    /// <summary>Registers a service's state that is lost with its entity: <paramref name="snapshot"/> returns the patch
    /// from the entity's state to none (null: it has none), read by a journaled prop removal right before the game
    /// destroys the prop. Registering the same delegate again does nothing; disposing the result unregisters it. Any
    /// thread. Since 0.2.0-dev.32.18.</summary>
    internal static IDisposable OnRemoval(Func<EntityId, JournalStatePatch?> snapshot)
    {
        lock (RemovalLock)
            if (!_removal.Contains(snapshot)) _removal = [.. _removal, snapshot];
        return new Unregister(snapshot);
    }

    private sealed class Unregister(Func<EntityId, JournalStatePatch?> snapshot) : IDisposable
    {
        public void Dispose()
        {
            lock (RemovalLock) _removal = _removal.Where(f => f != snapshot).ToArray();
        }
    }

    /// <summary>The state patches of every registered service for <paramref name="entity"/>, which is about to be removed;
    /// null when none has state on it. Tick thread.</summary>
    internal static List<JournalStatePatch>? Removing(EntityId entity)
    {
        List<JournalStatePatch>? patches = null;
        foreach (var snapshot in _removal)
            if (snapshot(entity) is { } patch) (patches ??= new()).Add(patch);
        return patches;
    }

    // Weak: a transaction dropped without Commit/Dispose (and with no mod whose unload closes it) is not kept alive here.
    private static readonly List<WeakReference<BuildTransaction>> _open = new();
    // (the journal's world gate first: what a world change clears is cleared before anything of the new world is added)
    private static List<WeakReference<BuildTransaction>> Open { get { Journal.SameWorld(); return _open; } }
    // Old id -> the identity undo/redo put that prop back as, flattened (every key points at the newest identity).
    private static readonly Dictionary<EntityId, EntityRef> _aliases = new();
    private static Dictionary<EntityId, EntityRef> Aliases { get { Journal.SameWorld(); return _aliases; } }

    internal static void Opened(BuildTransaction transaction)
    {
        Sweep(null);
        Open.Add(new WeakReference<BuildTransaction>(transaction));
    }

    internal static void Closed(BuildTransaction transaction) => Sweep(transaction);

    private static void Sweep(BuildTransaction? closed) =>
        Open.RemoveAll(w => !w.TryGetTarget(out var t) || ReferenceEquals(t, closed));

    private static IEnumerable<BuildTransaction> Live()
    {
        foreach (var w in Open.ToArray())
            if (w.TryGetTarget(out var t)) yield return t;
    }

    /// <summary>A prop was removed by a call that is not recorded in <paramref name="into"/>'s group: every other open
    /// transaction that placed it forgets it (an entry left empty then commits nothing).</summary>
    internal static void Removed(EntityId id, BuildTransaction? into)
    {
        foreach (var t in Live())
            if (!ReferenceEquals(t, into)) t.Entry.ForgetPlaced(id);
    }

    /// <summary>Undo/redo put the prop <paramref name="was"/> back as <paramref name="now"/>.</summary>
    internal static void Alias(EntityId was, EntityId now)
    {
        if (was == now) return;
        var target = new EntityRef(now, 0);
        foreach (var k in Aliases.Where(a => a.Value.Id == was).Select(a => a.Key).ToList()) Aliases[k] = target;
        Aliases[was] = target;
        Aliases.Remove(now);  // no loop back (an identity the game hands out again)
    }

    // The inventory restore can learn the stamp several ticks after placement. Update every older
    // reference to the new chest together, once per reversal, including those of other owners.
    internal static void StampAliases(JournalEntry inverse)
    {
        if (inverse.PlacedItems.Count == 0 || inverse.Session != Lifecycle.ServerSession) return;
        var aliases = Aliases;
        foreach (var (was, now) in aliases)
            if (!now.HasSerial && inverse.PlacedItems.TryGetValue(now.Id, out var items) && items.Serial != 0)
                aliases[was] = new EntityRef(now.Id, items.Serial);
    }

    /// <summary>The identity undo/redo last put the prop <paramref name="id"/> back as; null when it never did (or no entry
    /// names <paramref name="id"/> any more).</summary>
    internal static EntityId? AliasOf(EntityId id) => Aliases.TryGetValue(id, out var now) ? now.Id : null;

    /// <summary>The prop an entry placed as <paramref name="id"/>, as it is now: itself, else the prop undo/redo put it back
    /// as, when that one is still what was placed (<paramref name="placed"/>: same template, same place). Null when it is
    /// gone (nothing to remove), or with <paramref name="why"/> when the put-back prop is not the one placed and is left
    /// alone.</summary>
    internal static PlacedProp? PlacedNow(EntityId id, PlacedProp? placed, out string? why)
    {
        why = null;
        if (Build.Prop(id) is { } p) return p;
        if (!Aliases.TryGetValue(id, out var now) || Build.Prop(now.Id) is not { } q) return null;
        if (JournalItems.IdentityConflict(now.Id, now.Serial) is { } conflict) why = conflict;
        else if (placed is null) why = "a placed prop that undo or redo put back could not be checked and was left alone";
        else if (q.Template != placed.Template || Far(q.Position, placed.Position)) why = "a placed prop changed since and was left alone";
        return why is null ? q : null;
    }

    private static bool Far(WorldPosition a, WorldPosition b) =>
        Math.Abs(a.X - b.X) > 0.05 || Math.Abs(a.Y - b.Y) > 0.05 || Math.Abs(a.Z - b.Z) > 0.05;

    /// <summary>Keeps only the identities that <paramref name="history"/> (and the open transactions) still name: called
    /// whenever the journal trims.</summary>
    internal static void Prune(IEnumerable<JournalEntry> history)
    {
        if (Aliases.Count == 0) return;
        var named = new HashSet<EntityId>();
        foreach (var e in history.Concat(Live().Select(t => t.Entry)))
        {
            foreach (var id in e.Placed) if (Aliases.ContainsKey(id)) named.Add(id);
            foreach (var p in e.Removed) if (Aliases.ContainsKey(p.Entity)) named.Add(p.Entity);
            foreach (var s in e.States) if (Aliases.ContainsKey(s.Entity)) named.Add(s.Entity);
        }
        foreach (var k in Aliases.Keys.Where(k => !named.Contains(k)).ToList()) Aliases.Remove(k);
    }

    /// <summary>Starts recording a state edit: checks the options' transaction first (a wrong one throws before anything
    /// changes). Null when the options do not journal.</summary>
    internal static JournalEntry? Begin(BuildOptions options)
    {
        var entry = Journal.Begin(BuildEditKind.State, options);
        return options.Journal ? entry : null;
    }

    /// <summary>Records <paramref name="patch"/> (an edit that changed state) in the options' transaction, or as its own
    /// history entry labelled <paramref name="label"/>, and posts a <see cref="BuildEditEvent"/> of kind
    /// <see cref="BuildEditKind.State"/> as Build does for its own edits. Returns the new entry's id (0 inside a
    /// transaction or unjournaled).</summary>
    internal static long Record(BuildOptions options, JournalEntry? entry, JournalStatePatch patch, string label)
    {
        if (entry is null)
        {
            Journal.Edited(Journal.OwnerOf(options));  // as an unjournaled Build edit: the owner's redo no longer applies
            return 0;
        }
        entry.States.Add(patch);
        long id = 0;
        // A late call's transaction records nothing: a change that was made all the same keeps its own history entry.
        if (options.Transaction is { IsInert: false } transaction)
        {
            transaction.Append(entry);
            Journal.Edited(entry.Owner);
        }
        else id = Journal.Commit(entry, options.Label ?? label);
        if (Events.HasSubscribers<BuildEditEvent>())
            Events.Post(new BuildEditEvent(BuildEditKind.State, default, options.Actor, Build.Caller, options.Label, null, [], [], id,
                historyChanged: true));
        return id;
    }

    /// <summary>Forgets every open transaction and identity (the journal was cleared).</summary>
    internal static void Clear()
    {
        _open.Clear();
        _aliases.Clear();
    }
}
