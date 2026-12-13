// SPDX-License-Identifier: MIT
// Creature attachments (since 0.2.0-dev.33, api-geometry): a creature's existing rigid visual children (a held weapon, a
// lantern) listed by kiln.visuals (native/services/visuals/attachment_visibility.cpp) and hidden by owner-composed leases.
// A lease writes Hide.isHidden with a tracked write under kiln.visuals' own declared name (kiln.world write_declare), from
// Kiln.Visuals' service tick, never inside a mod's context, so a mod's unload restores what it hid. The child entity is
// never despawned, moved or changed otherwise; combat, drops and the creature itself are untouched.
using System.Runtime.CompilerServices;
using System.Text;

namespace Kiln;

/// <summary>One existing rigid visual attachment of a creature (since 0.2.0-dev.33): a child entity the game attached to a
/// slot of the creature's rig, with a model of its own (a weapon, a lantern). Hit zones, weak spots, VFX links and parts of the
/// creature's own skinned model are never listed. An attachment names exactly the child incarnation it was listed with: after
/// that child is despawned or replaced (even under the same id), <see cref="Hide"/> refuses and its leases end.</summary>
public sealed class CreatureAttachment
{
    internal readonly VisualsNative.AttachmentData Row;

    internal CreatureAttachment(EntityRef parent, in VisualsNative.AttachmentData row, string point, string templateName)
    {
        Row = row;
        Parent = parent;
        Point = point;
        TemplateName = templateName;
        var shown = templateName.Length > 0 ? templateName : $"attachment {row.Child}";
        DisplayName = $"{shown} on {point}";
        Model = GameModelRef.Live(new EntityRef(new EntityId(row.Child), row.Incarnation), row.Session, clientWorld: false,
            displayName: shown);
    }

    /// <summary>The creature the attachment hangs on (the reference <see cref="CreatureAttachments.List"/> was given).</summary>
    public EntityRef Parent { get; }

    /// <summary>The slot on the creature's rig, as the game build's own slot catalog names it (keen::AttachmentSlot: "HandR",
    /// "HandL", "Generic03" ...). For display and grouping; it never selects another child.</summary>
    public string Point { get; }

    /// <summary>The attachment's look: a live model reference bound to this child incarnation (not portable, never saved).
    /// It stops resolving when the child ends.</summary>
    public GameModelRef Model { get; }

    /// <summary>"Visuals_Sword_01 on HandR": the child's template and its slot. Never null.</summary>
    public string DisplayName { get; }

    /// <summary>The child's template name ("" when kiln.spawn did not name it).</summary>
    internal string TemplateName { get; }

    /// <summary>The child's server entity id (Kiln-internal: a mod holds the attachment, not the id).</summary>
    internal EntityId Child => new(Row.Child);

    /// <summary>Hides this attachment (only it: the creature, its other attachments and its combat stay as they are) until
    /// the returned lease is disposed. Leases compose by owner: the attachment stays hidden while any mod holds one, and the
    /// last release restores the visibility that is in effect without the leases (the game's own value, also when the game
    /// changed it while hidden). A lease ends by itself, without writing, when the child or the creature ends, the child
    /// leaves its slot, or the world session changes; a mod's leases are released when it unloads. Server (a dedicated
    /// server or the host), tick thread.</summary>
    /// <exception cref="KilnUnavailableException">visuals.attachment_visibility is off here (no tracked writes of Hide,
    /// a joined client, an older kiln.visuals).</exception>
    /// <exception cref="InvalidOperationException">The attachment has no Hide component, or it is no longer this child on
    /// this creature's slot.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(CreatureAttachments.VisibilityCapability)]
    public IDisposable Hide() => AttachmentLeases.Hide(this);

    /// <inheritdoc/>
    public override string ToString() => DisplayName;
}

/// <summary>Lists a creature's existing rigid visual attachments (since 0.2.0-dev.33). See
/// docs/kiln/modding/prop-geometry-and-attachments.md.</summary>
public static class CreatureAttachments
{
    /// <summary>The capability row of <see cref="List"/>.</summary>
    public const string ListCapability = "visuals.creature_attachments";

    /// <summary>The capability row of <see cref="CreatureAttachment.Hide"/>.</summary>
    public const string VisibilityCapability = "visuals.attachment_visibility";

    /// <summary>"Creature attachments". Never null.</summary>
    public static string DisplayName => "Creature attachments";

    /// <summary>The creature's rigid visual attachments now, ascending by child (an empty list: it has none: its weapon,
    /// if any, is part of its own model). Server (a dedicated server or the host), tick thread.</summary>
    /// <exception cref="ArgumentException">No creature: none, a stale reference, not loaded, or not a creature or NPC
    /// (players and props have no creature attachments).</exception>
    /// <exception cref="KilnUnavailableException">Kiln cannot list attachments here now (the reason says why: no server
    /// world, no entity incarnation ledger on this build, a layout or model resolver that is missing): never an empty
    /// list.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(ListCapability)]
    public static IReadOnlyList<CreatureAttachment> List(EntityRef creature)
    {
        var result = Read(creature, "CreatureAttachments.List");
        if (result.Error is { } error) throw error;
        return result.List!;
    }

    /// <summary><see cref="List"/> without exceptions for an unsupported or absent creature: false with the reason instead
    /// (an empty list and true is a valid answer: no attachments).</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability(ListCapability)]
    public static bool TryList(EntityRef creature, out IReadOnlyList<CreatureAttachment> attachments, out string reason)
    {
        var result = Read(creature, "CreatureAttachments.TryList");
        attachments = result.List ?? [];
        reason = result.Error?.Message ?? "";
        return result.Error is null;
    }

    private readonly record struct Answer(IReadOnlyList<CreatureAttachment>? List, Exception? Error);

    private static unsafe Answer Read(EntityRef creature, string api)
    {
        Services.RequireTickThread(api);
        if (creature.IsNone) return new(null, new ArgumentException("EntityRef.None names no creature", nameof(creature)));
        if (creature.HasSerial && !creature.IsAlive)
            return new(null, new ArgumentException($"{creature} is gone: the reference names an earlier creature", nameof(creature)));
        var t = VisualsNative.TAttach;
        if (t == null || t->CreatureAttachments == null)
            return new(null, VisualsCaps.Off(ListCapability, VisualsNative.T == null
                ? "kiln.visuals is not loaded"
                : "kiln.visuals is older than 0.2.0-dev.33: no creature attachments"));
        var capacity = 16u;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var rows = new VisualsNative.AttachmentData[capacity];
            for (var i = 0; i < rows.Length; i++) rows[i].Size = (uint)sizeof(VisualsNative.AttachmentData);
            var list = new VisualsNative.AttachmentList { Size = (uint)sizeof(VisualsNative.AttachmentList) };
            int rc;
            fixed (VisualsNative.AttachmentData* p = rows)
                rc = t->CreatureAttachments(creature.Id.Value, p, capacity, &list);
            if (rc == VisualsNative.ErrWrongThread)
                return new(null, new InvalidOperationException($"{api} runs on the tick thread"));
            if (rc != VisualsNative.Ok)
                return new(null, ServiceCaps.Unavailable(ListCapability, $"kiln.visuals refused the list ({rc})"));
            if (list.Ok == 0)
            {
                var why = VisualsNative.AttachReasonText(list.Reason);
                return list.Reason is VisualsNative.AttachNotFound or VisualsNative.AttachNotACreature
                    ? new(null, new ArgumentException($"{creature}: {why}", nameof(creature)))
                    : new(null, ServiceCaps.Unavailable(ListCapability, why));
            }
            if (list.Total > capacity)
            {
                capacity = list.Total;  // more children than rows: ask again with room for all of them
                continue;
            }
            var found = new CreatureAttachment[list.Total];
            for (var i = 0; i < found.Length; i++)
            {
                var row = rows[i];
                found[i] = new CreatureAttachment(creature, row, Text(row.Point, 32), Text(row.TemplateName, 128));
            }
            return new(found, null);
        }
        return new(null, ServiceCaps.Unavailable(ListCapability, "the creature's children kept changing while they were listed"));
    }

    internal static unsafe string Text(byte* p, int cap)
    {
        var n = 0;
        while (n < cap && p[n] != 0) n++;
        return n == 0 ? "" : Encoding.UTF8.GetString(p, n);
    }
}

/// <summary>The hide leases of every attachment: what each holds, the visibility it restores, and when it ends (pure: no
/// game; <see cref="AttachmentLeases"/> feeds it what kiln.visuals sees and carries out its steps).</summary>
internal sealed class AttachmentLeaseBook
{
    /// <summary>What the runtime does for an attachment after a <see cref="Step"/>.</summary>
    internal enum Act
    {
        None,   // nothing now
        Hide,   // write Hide.isHidden = 1 (then Written)
        Show,   // write Hide.isHidden = 0: the last lease went and the hide was ours (then Written)
        Forget, // the attachment's record is gone (released and settled, or the child ended: no write)
    }

    internal const int MaxFailures = 3;

    internal readonly record struct Key(uint Child, uint Incarnation);

    internal sealed class Entry(VisualsNative.AttachmentData row)
    {
        public readonly VisualsNative.AttachmentData Row = row;
        public readonly HashSet<long> Leases = [];
        public byte? Baseline;   // Hide.isHidden without the leases (seen before the first hide, or the game's later value)
        public bool Ours;        // the hide in effect is Kiln's write
        public bool Pending;     // a write was submitted and has not answered
        public int Failures;
        public string? LastError;
    }

    private readonly object _gate = new();
    private readonly Dictionary<Key, Entry> _entries = [];
    private readonly Dictionary<long, (Key Key, object? Owner)> _leases = [];
    private long _next;

    internal int Count { get { lock (_gate) return _entries.Count; } }

    internal int LeaseCount { get { lock (_gate) return _leases.Count; } }

    internal Key[] Keys() { lock (_gate) return [.. _entries.Keys]; }

    internal bool TryGet(Key key, out VisualsNative.AttachmentData row, out string? lastError)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var e))
            {
                row = e.Row;
                lastError = e.LastError;
                return true;
            }
            row = default;
            lastError = null;
            return false;
        }
    }

    /// <summary>A new lease on the attachment for <paramref name="owner"/> (a mod's context, or null for Kiln's own).</summary>
    internal long Acquire(in VisualsNative.AttachmentData row, object? owner)
    {
        var key = new Key(row.Child, row.Incarnation);
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var e)) _entries[key] = e = new Entry(row);
            var id = ++_next;
            e.Leases.Add(id);
            _leases[id] = (key, owner);
            return id;
        }
    }

    /// <summary>Ends a lease; false when it had ended already (released, or retired with its attachment).</summary>
    internal bool Release(long lease)
    {
        lock (_gate)
        {
            if (!_leases.Remove(lease, out var held)) return false;
            if (_entries.TryGetValue(held.Key, out var e)) e.Leases.Remove(lease);
            return true;
        }
    }

    /// <summary>Ends every lease of <paramref name="owner"/> (its unload).</summary>
    internal int ReleaseOwner(object owner)
    {
        lock (_gate)
        {
            var gone = _leases.Where(l => ReferenceEquals(l.Value.Owner, owner)).Select(l => l.Key).ToList();
            foreach (var id in gone) Release(id);
            return gone.Count;
        }
    }

    internal bool IsHeld(long lease) { lock (_gate) return _leases.ContainsKey(lease); }

    /// <summary>One look at the attachment: <paramref name="same"/> is kiln.visuals' attachment_check (still this child,
    /// incarnation, creature, slot and session), <paramref name="hidden"/> its Hide.isHidden now (null: no Hide). Called on the
    /// tick thread while no write of it is pending; the answer is what to do now.</summary>
    internal Act Step(Key key, bool same, bool? hidden)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var e)) return Act.None;
            if (e.Pending) return Act.None;
            if (!same || hidden is null)
            {
                Retire(key, e);  // despawned, replaced, left its slot, its creature ended, or another session: nothing to restore
                return Act.Forget;
            }
            var h = hidden.Value;
            if (e.Leases.Count > 0)
            {
                if (e.Failures >= MaxFailures) return Act.None;
                if (e.Baseline is null)
                {
                    e.Baseline = h ? (byte)1 : (byte)0;
                    if (h) return Act.None;  // hidden already (by the game): nothing to write, nothing to restore
                }
                else if (h) return Act.None;
                else e.Baseline = 0;  // shown since (the game's own value now): hide again, restore that later
                e.Ours = false;
                e.Pending = true;
                return Act.Hide;
            }
            if (e.Ours && h && e.Baseline == 0 && e.Failures < MaxFailures)
            {
                e.Pending = true;
                return Act.Show;
            }
            Retire(key, e);  // released: shown already, hidden by the game before the leases, or the game hid it since
            return Act.Forget;
        }
    }

    /// <summary>The answer of a write <see cref="Step"/> asked for.</summary>
    internal void Written(Key key, byte value, bool ok, string? why)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var e)) return;
            e.Pending = false;
            if (!ok)
            {
                e.Failures++;
                e.LastError = why;
                if (value == 0 && e.Failures >= MaxFailures && e.Leases.Count == 0) Retire(key, e);
                return;
            }
            e.Failures = 0;
            e.LastError = null;
            if (value == 1)
            {
                e.Ours = true;
                return;
            }
            e.Ours = false;
            if (e.Leases.Count == 0) Retire(key, e);  // restored; a lease taken meanwhile hides it again next step
        }
    }

    /// <summary>Forgets everything (kiln.visuals went away): no writes.</summary>
    internal void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _leases.Clear();
        }
    }

    private void Retire(Key key, Entry e)
    {
        foreach (var id in e.Leases) _leases.Remove(id);
        _entries.Remove(key);
    }
}

/// <summary>Carries out the lease book: checks each leased attachment with kiln.visuals every service tick and writes its
/// Hide with kiln.world's tracked writes under "kiln.visuals".</summary>
internal static unsafe class AttachmentLeases
{
    internal const string Who = "kiln.visuals";

    internal static readonly AttachmentLeaseBook Book = new();

    /// <summary>kiln.visuals' attachment_check: (same, Hide.isHidden or null). Replaced by tests.</summary>
    internal static Func<VisualsNative.AttachmentData, (bool Same, bool? Hidden)> Check = NativeCheck;

    /// <summary>The tracked write of Hide.isHidden; its answer (ok, why). Replaced by tests.</summary>
    internal static Func<EntityId, byte, Task<(bool Ok, string? Why)>> Write = TrackedWrite;

    /// <summary>The checks a Hide() makes before it takes a lease (capability, Hide layout). Replaced by tests.</summary>
    internal static Func<CreatureAttachment, string?> Refusal = NativeRefusal;

    private static readonly object TickGate = new();
    private static IDisposable? _tick;
    private static readonly ConditionalWeakTable<ModContext, object> Watched = new();

    internal static IDisposable Hide(CreatureAttachment a)
    {
        Services.RequireTickThread("CreatureAttachment.Hide");
        if (Refusal(a) is { } off) throw ServiceCaps.Unavailable(CreatureAttachments.VisibilityCapability, off);
        if ((a.Row.Flags & VisualsNative.AttachHasHide) == 0)
            throw new InvalidOperationException($"{a.DisplayName} has no Hide component: the game cannot hide it");
        var (same, hidden) = Check(a.Row);
        if (!same || hidden is null)
            throw new InvalidOperationException($"{a.DisplayName} is no longer this child on its creature's slot (list the creature's attachments again)");
        var owner = ModContext.CurrentMod;
        if (owner is not null && !Watched.TryGetValue(owner, out _))
        {
            Watched.Add(owner, owner);
            owner.Retiring += () => Book.ReleaseOwner(owner);
        }
        var id = Book.Acquire(a.Row, owner);
        EnsureTick();
        Pump(new AttachmentLeaseBook.Key(a.Row.Child, a.Row.Incarnation));  // hide in this step, not the next
        return new Lease(id);
    }

    private sealed class Lease(long id) : IDisposable
    {
        private long _id = id;

        public void Dispose()
        {
            var id = Interlocked.Exchange(ref _id, 0);
            if (id != 0) Book.Release(id);  // the restoring write follows in the next service tick (any thread may dispose)
        }
    }

    private static void EnsureTick()
    {
        lock (TickGate) _tick ??= ServiceTick.Add("kiln.visuals attachments", Tick);
    }

    private static void Tick(in TickInfo tick) => PumpAll();

    /// <summary>One pass over every leased attachment (the service tick; tests call it directly).</summary>
    internal static void PumpAll()
    {
        foreach (var key in Book.Keys()) Pump(key);
        lock (TickGate)
        {
            if (Book.Count == 0 && _tick is { } t)
            {
                _tick = null;
                t.Dispose();
            }
        }
    }

    private static void Pump(AttachmentLeaseBook.Key key)
    {
        if (!Book.TryGet(key, out var row, out _)) return;
        (bool Same, bool? Hidden) seen;
        try
        {
            seen = Check(row);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            seen = (false, null);
        }
        var act = Book.Step(key, seen.Same, seen.Hidden);
        if (act is not (AttachmentLeaseBook.Act.Hide or AttachmentLeaseBook.Act.Show)) return;
        var value = act == AttachmentLeaseBook.Act.Hide ? (byte)1 : (byte)0;
        Task<(bool Ok, string? Why)> answer;
        try
        {
            answer = Write(new EntityId(key.Child), value);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            answer = Task.FromResult<(bool, string?)>((false, e.Message));
        }
        answer.ContinueWith(r =>
        {
            var (ok, why) = r.IsCompletedSuccessfully ? r.Result : (false, r.IsCanceled ? "the write was cancelled" : r.Exception?.GetBaseException().Message);
            Book.Written(key, value, ok, why);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // ---- the game side ----

    private static (bool, bool?) NativeCheck(VisualsNative.AttachmentData row)
    {
        var t = VisualsNative.TAttach;
        if (t == null || t->AttachmentCheck == null) return (false, null);
        var state = new VisualsNative.AttachmentState { Size = (uint)sizeof(VisualsNative.AttachmentState) };
        row.Size = (uint)sizeof(VisualsNative.AttachmentData);
        var rc = t->AttachmentCheck(&row, &state);
        if (rc != VisualsNative.Ok || state.Same == 0) return (false, null);
        return (true, (state.Flags & VisualsNative.AttachHasHide) == 0 ? null : (state.Flags & VisualsNative.AttachHidden) != 0);
    }

    private static int? _hiddenOffset;

    private static int? HiddenOffset()
    {
        if (_hiddenOffset is { } known) return known;
        if (GameTypes.Find("keen::ecs::Hide") is { Kind: GameTypeKind.Struct } hide && hide.Field("isHidden") is { } f &&
            f.Type.Size == 1)
            return _hiddenOffset = f.Offset;
        return null;
    }

    private static string? NativeRefusal(CreatureAttachment a)
    {
        if (VisualsNative.TAttach == null) return "kiln.visuals is older than 0.2.0-dev.33: no creature attachments";
        if (!Capabilities.Is(CreatureAttachments.VisibilityCapability))
            return Capabilities.Get(CreatureAttachments.VisibilityCapability).ReasonText;
        if (HiddenOffset() is null) return "the game's reflection has no one-byte keen::ecs::Hide.isHidden";
        return null;
    }

    // The tracked write, outside any mod's context: the write belongs to kiln.visuals, so a mod's unload never cancels the
    // restoring write of its own lease.
    private static Task<(bool, string?)> TrackedWrite(EntityId child, byte value)
    {
        var offset = HiddenOffset() ?? throw new InvalidOperationException("the game's reflection has no keen::ecs::Hide.isHidden");
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            var t = WorldWrites.Use("CreatureAttachment.Hide", child);
            ReadOnlySpan<byte> bytes = [value];
            return WorldWrites.Submit(t, child, "Hide", offset, bytes, whole: false, change: null, who: Who)
                .ContinueWith(r => r.Result.Ok ? (true, (string?)null) : (false, $"{r.Result.Status}: {r.Result.Reason}"),
                    TaskScheduler.Default);
        }
        finally
        {
            ModContext.CurrentMod = previous;
        }
    }

    /// <summary>Tests: forget every lease and stop the tick, with the native check and write back.</summary>
    internal static void ResetForTests()
    {
        Book.Clear();
        lock (TickGate)
        {
            _tick?.Dispose();
            _tick = null;
        }
        Check = NativeCheck;
        Write = TrackedWrite;
        Refusal = NativeRefusal;
        _hiddenOffset = null;
    }
}
