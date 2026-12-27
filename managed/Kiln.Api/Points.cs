// SPDX-License-Identifier: MIT
// Extension points: a rule one mod lets other mods observe, advise or override. The model follows Enshwick's
// extension points (enshwick crate `points`, MIT): the owner names a point "<owner id>:<name>" with a mode, answers
// first, and each linked mod's link follows in a stable order; a link that throws is switched off alone.

namespace Kiln;

/// <summary>How links act on a point's answer, as the owning mod chooses.</summary>
public enum PointMode
{
    /// <summary>Links see the answer and change nothing.</summary>
    Observe,
    /// <summary>Links may change the answer; the owner may ignore the change.</summary>
    Advise,
    /// <summary>Links may change the answer, and the owner takes it.</summary>
    Override,
}

/// <summary>What a link does with the answer it is shown.</summary>
public enum PointVerdict
{
    /// <summary>The answer stays as it was.</summary>
    Pass,
    /// <summary>The answer becomes the link's value (points of mode Advise or Override).</summary>
    Set,
    /// <summary>Stop the chain: the owner gets <see cref="PointOutcome.Refused"/> (points that allow refusing).</summary>
    Refuse,
}

/// <summary>What asking a point came to.</summary>
public enum PointOutcome
{
    /// <summary>No link changed the owner's answer.</summary>
    Kept,
    /// <summary>Links changed the answer.</summary>
    Changed,
    /// <summary>A link refused.</summary>
    Refused,
}

/// <summary>The answer of <see cref="Point{TIn,TOut}.Decide"/>.</summary>
/// <param name="Outcome">What the links did to the owner's answer.</param>
/// <param name="Value">The answer after the links; when a link refused, the answer at that moment.</param>
/// <param name="DecidedBy">The id of the mod whose link last changed the answer, or refused; null when no link
/// did.</param>
public readonly record struct PointDecision<TOut>(PointOutcome Outcome, TOut Value, string? DecidedBy)
{
    /// <summary>The answer, or <paramref name="refused"/> when a link refused.</summary>
    public TOut ValueOr(TOut refused) => Outcome == PointOutcome.Refused ? refused : Value;

    /// <summary>True when <see cref="PointDecision{TOut}.Outcome"/> is <see cref="PointOutcome.Refused"/>.</summary>
    public bool IsRefused => Outcome == PointOutcome.Refused;
}

/// <summary>Where a link runs among the other links of a point: lower <see cref="Priority"/> first, then before or
/// after the links of the named mods. Ties go by mod id, so every start orders links the same way.</summary>
public sealed record PointOrder
{
    /// <summary>Lower runs first. Default 0.</summary>
    public int Priority { get; init; }

    /// <summary>Mods whose links run after this one.</summary>
    public IReadOnlyList<string> Before { get; init; } = [];

    /// <summary>Mods whose links run before this one.</summary>
    public IReadOnlyList<string> After { get; init; } = [];

    /// <summary>The default order: priority 0, no before or after constraints.</summary>
    public static PointOrder Default { get; } = new();
}

/// <summary>One link on a point, for diagnostics and for switching it off.</summary>
public sealed class PointLink : IDisposable
{
    internal PointLink(PointRegistry registry, string point, string owner, bool observer, PointOrder order, Delegate run,
        Type input, Type output, long serial)
    {
        Registry = registry;
        Point = point;
        Owner = owner;
        Observer = observer;
        Order = order;
        Run = run;
        Input = input;
        Output = output;
        Serial = serial;
    }

    internal PointRegistry Registry { get; }
    internal Delegate Run { get; }
    internal Type Input { get; }
    internal Type Output { get; }
    internal long Serial { get; }
    internal ModContext? Context { get; init; }

    /// <summary>The point's full name.</summary>
    public string Point { get; }

    /// <summary>The mod that attached the link.</summary>
    public string Owner { get; }

    /// <summary>True for a link attached with Observe: it never changes the answer.</summary>
    public bool Observer { get; }

    /// <summary>Where the link runs among the point's links.</summary>
    public PointOrder Order { get; }

    /// <summary>False when the link was switched off, threw, or does not match the point's types.</summary>
    public bool Enabled => OffReason == null;

    private string? _offReason;

    /// <summary>Why the link does not run, or null.</summary>
    public string? OffReason { get => Volatile.Read(ref _offReason); internal set => Volatile.Write(ref _offReason, value); }

    /// <summary>Detaches the link.</summary>
    public void Dispose() => Registry.Detach(this);

    /// <summary>The owner and the point, marked when it only observes or is off, for logs.</summary>
    public override string ToString() => $"{Owner} -> {Point}{(Observer ? " (observe)" : "")}{(OffReason is { } r ? $" [off: {r}]" : "")}";
}

/// <summary>A point a mod defined: it asks it with <see cref="Decide"/> whenever its rule applies.</summary>
public sealed class Point<TIn, TOut>
{
    internal Point(PointRegistry registry, string name, string owner, PointMode mode, bool allowRefuse)
    {
        Registry = registry;
        Name = name;
        Owner = owner;
        Mode = mode;
        AllowRefuse = allowRefuse;
    }

    internal PointRegistry Registry { get; }

    /// <summary>"&lt;owner id&gt;:&lt;name&gt;".</summary>
    public string Name { get; }

    /// <summary>The id of the mod that defined the point.</summary>
    public string Owner { get; }
    /// <summary>How links act on the answer.</summary>
    public PointMode Mode { get; }
    /// <summary>Whether a link may refuse: a <see cref="PointVerdict.Refuse"/> then ends the chain with
    /// <see cref="PointOutcome.Refused"/>.</summary>
    public bool AllowRefuse { get; }

    internal PointRegistry.PublishedChain Chain { get; } = new();

    /// <summary>The links that run, in order.</summary>
    public IReadOnlyList<PointLink> Links => Array.AsReadOnly(Chain.Links);

    /// <summary>Asks the point: <paramref name="answer"/> is the owner's own answer; each link follows in order and sees
    /// the answer as the links before it left it. Reads one immutable snapshot for this definition.</summary>
    public PointDecision<TOut> Decide(TIn input, TOut answer)
    {
        var chain = Chain.Links;
        if (chain.Length == 0) return new(PointOutcome.Kept, answer, null);
        return LibraryExecution.Verified ? DecideSuspended(chain, input, answer) : DecideLinks(chain, input, answer);
    }

    // Public Points have no authority to start a library action. Keep the
    // extra restore scope off the ordinary path where none was present.
    private PointDecision<TOut> DecideSuspended(PointLink[] chain, TIn input, TOut answer)
    {
        using var restricted = new LibraryExecution.Suspension();
        return DecideLinks(chain, input, answer);
    }

    private PointDecision<TOut> DecideLinks(PointLink[] chain, TIn input, TOut answer)
    {
        var value = answer;
        var changed = false;
        string? by = null;
        foreach (var link in chain)
        {
            if (link.OffReason != null || link.Context is { Alive: false }) continue;
            var previous = ModAttribution.Capture();
            try
            {
                previous.SwitchTo(link.Context);
                if (link.Observer)
                {
                    ((Action<TIn, TOut>)link.Run)(input, value);
                    continue;
                }
                var (verdict, proposed) = ((Func<TIn, TOut, (PointVerdict, TOut)>)link.Run)(input, value);
                switch (verdict)
                {
                    case PointVerdict.Set when Mode != PointMode.Observe:
                        value = proposed;
                        changed = true;
                        by = link.Owner;
                        break;
                    case PointVerdict.Refuse when AllowRefuse:
                        return new(PointOutcome.Refused, value, link.Owner);
                    case PointVerdict.Refuse:
                        Registry.Note($"points: {link.Owner} refused {Name}, which does not allow refusing; ignored");
                        break;
                    case PointVerdict.Set:
                        Registry.Note($"points: {link.Owner} set an answer on {Name}, an observe-only point; ignored");
                        break;
                }
            }
            catch (Exception e)
            {
                Registry.TurnOff(link, $"threw {e.GetType().Name}: {e.Message}");
            }
            finally { previous.Restore(); }
        }
        return new(changed ? PointOutcome.Changed : PointOutcome.Kept, value, by);
    }
}

/// <summary>The points and links of one set of mods. <see cref="Points"/> is the shared registry every mod uses; a
/// registry of one's own is for tests and for tools.</summary>
public sealed class PointRegistry
{
    private readonly object _lock = new();
    // One publication per definition. A retained point can never see a
    // subsequent definition with the same name, even while a reader races unload.
    internal sealed class PublishedChain
    {
        internal volatile PointLink[] Links = [];
    }

    private readonly Dictionary<string, (string Owner, PointMode Mode, bool AllowRefuse, Type In, Type Out, PublishedChain Chain)> _points = new(StringComparer.Ordinal);
    private readonly List<PointLink> _links = [];
    private readonly HashSet<(string Point, string Owner)> _switchedOff = [];
    private long _serial;

    /// <summary>Where notes go (a link turned off, a cycle in the order). Default: dropped.</summary>
    public Action<string>? Log { get; set; }

    internal void Note(string line)
    {
        try { Log?.Invoke(line); } catch { /* diagnostics cannot stop a point or unload cleanup */ }
    }

    internal void Emit(string? line)
    {
        if (line != null) Note(line);
    }

    internal void Emit(List<string>? lines)
    {
        if (lines == null) return;
        foreach (var line in lines) Note(line);
    }

    /// <summary>Defines the point <c>&lt;owner&gt;:&lt;name&gt;</c>. A second definition of one name throws.</summary>
    public Point<TIn, TOut> Define<TIn, TOut>(string owner, string name, PointMode mode, bool allowRefuse = false)
    {
        var p = DefineInternal<TIn, TOut>(owner, name, mode, allowRefuse, out var note);
        Emit(note);
        return p;
    }

    internal Point<TIn, TOut> DefineInternal<TIn, TOut>(string owner, string name, PointMode mode, bool allowRefuse, out string? note)
    {
        Check(owner, nameof(owner));
        if (owner.Contains(':')) throw new ArgumentException("owner ids cannot contain ':'", nameof(owner));
        Check(name, nameof(name));
        if (name.Contains(':')) throw new ArgumentException("give the point's own name; the owner's id is added", nameof(name));
        var full = owner + ":" + name;
        lock (_lock)
        {
            if (_points.ContainsKey(full)) throw new InvalidOperationException($"point {full} is already defined");
            var p = new Point<TIn, TOut>(this, full, owner, mode, allowRefuse);
            _points[full] = (owner, mode, allowRefuse, typeof(TIn), typeof(TOut), p.Chain);
            note = Rebuild(full);
            return p;
        }
    }

    /// <summary>Attaches a link that may change the answer of <paramref name="point"/> (a full name). The point may be
    /// defined later; a link whose types differ from the point's stays attached but off, with the reason.</summary>
    public PointLink Extend<TIn, TOut>(string owner, string point, Func<TIn, TOut, (PointVerdict, TOut)> link, PointOrder? order = null)
        => Attach<TIn, TOut>(owner, point, false, link, order);

    /// <summary>Attaches a link that sees each answer and never changes it.</summary>
    public PointLink Observe<TIn, TOut>(string owner, string point, Action<TIn, TOut> observer, PointOrder? order = null)
        => Attach<TIn, TOut>(owner, point, true, observer, order);

    /// <summary>Switches the links of <paramref name="owner"/> on <paramref name="point"/> off or back on (a player's
    /// choice; Enshwick keeps it in mods.toml).</summary>
    public void SetEnabled(string point, string owner, bool enabled)
    {
        string? note;
        lock (_lock)
        {
            if (enabled) _switchedOff.Remove((point, owner));
            else _switchedOff.Add((point, owner));
            note = Rebuild(point);
        }
        Emit(note);
    }

    /// <summary>Removes every point and link of <paramref name="owner"/> (a mod that unloads), and foreign links to
    /// its points so their delegates and types cannot retain an unloaded assembly.</summary>
    public void RemoveOwner(string owner)
    {
        var notes = RemoveOwnerCore(owner);
        Emit(notes);
    }

    internal List<string>? RemoveOwnerCore(string owner)
    {
        List<string>? notes = null;
        lock (_lock)
        {
            var touched = new HashSet<string>(StringComparer.Ordinal);
            // Foreign delegates/types attached to this owner's points must not keep its collectible assembly alive,
            // including links registered before a definition. They can register again when the provider reloads.
            foreach (var l in _links.Where(l => l.Owner == owner || l.Point.StartsWith(owner + ":", StringComparison.Ordinal)).ToList())
            {
                l.OffReason = "owner unloaded";
                _links.Remove(l);
                touched.Add(l.Point);
            }
            foreach (var name in _points.Where(kv => kv.Value.Owner == owner).Select(kv => kv.Key).ToList())
            {
                _points[name].Chain.Links = [];
                _points.Remove(name);
                touched.Add(name);
            }
            foreach (var t in touched)
                if (Rebuild(t) is { } line) (notes ??= []).Add(line);
        }
        return notes;
    }

    /// <summary>Every defined point's name, owner and mode.</summary>
    public IReadOnlyList<(string Name, string Owner, PointMode Mode)> Defined
    {
        get
        {
            lock (_lock) return _points.Select(kv => (kv.Key, kv.Value.Owner, kv.Value.Mode)).OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>Every link, including those that are off.</summary>
    public IReadOnlyList<PointLink> AllLinks
    {
        get
        {
            lock (_lock) return _links.ToList();
        }
    }

    internal void Detach(PointLink link)
    {
        string? note = null;
        lock (_lock)
        {
            if (_links.Remove(link))
            {
                link.OffReason = "detached";
                note = Rebuild(link.Point);
            }
        }
        Emit(note);
    }

    internal void TurnOff(PointLink link, string reason)
    {
        string? note;
        lock (_lock)
        {
            if (link.OffReason != null) return;
            link.OffReason = reason;
            note = Rebuild(link.Point);
        }
        Emit(note);
        Note($"points: the link of {link.Owner} on {link.Point} is off: {reason}");
    }

    // Adapt opted-in listeners at registration. Legacy and ownerless points keep
    // their ordinary dispatch path, including when they have no listeners.
    private static Delegate LibraryListener<TIn, TOut>(ModContext owner, bool observer, Delegate handler)
    {
        (PointVerdict, TOut) Invoke(TIn input, TOut value)
        {
            using var admission = new ModLibraries.EventAdmission(owner.Libraries);
            if (admission.Refused) return (PointVerdict.Pass, value);
            var previous = SynchronizationContext.Current;
            var flow = ModAttribution.Enter(owner);
            try
            {
                SynchronizationContext.SetSynchronizationContext(LibraryExecution.InObservation ? null : owner.Scheduler.SynchronizationContext);
                if (!observer) return ((Func<TIn, TOut, (PointVerdict, TOut)>)handler)(input, value);
                ((Action<TIn, TOut>)handler)(input, value);
                return (PointVerdict.Pass, value);
            }
            finally
            {
                ModAttribution.Restore(flow);
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }
        if (observer) return new Action<TIn, TOut>((input, value) => Invoke(input, value));
        return new Func<TIn, TOut, (PointVerdict, TOut)>(Invoke);
    }

    internal static void ValidateAttachArgs(string point, Delegate run)
    {
        Check(point, nameof(point));
        ArgumentNullException.ThrowIfNull(run);
        var split = point.IndexOf(':');
        if (split <= 0 || split == point.Length - 1 || point.LastIndexOf(':') != split ||
            string.IsNullOrWhiteSpace(point[..split]) || string.IsNullOrWhiteSpace(point[(split + 1)..]))
            throw new ArgumentException("name the point in full, \"<owner id>:<name>\"", nameof(point));
    }

    internal static PointOrder SnapshotOrder(PointOrder? order)
    {
        order ??= PointOrder.Default;
        return order with { Before = Array.AsReadOnly(order.Before.ToArray()), After = Array.AsReadOnly(order.After.ToArray()) };
    }

    private PointLink Attach<TIn, TOut>(string owner, string point, bool observer, Delegate run, PointOrder? order)
    {
        Check(owner, nameof(owner));
        if (owner.Contains(':')) throw new ArgumentException("owner ids cannot contain ':'", nameof(owner));
        ValidateAttachArgs(point, run);
        var copied = SnapshotOrder(order);
        var link = AttachInternal<TIn, TOut>(owner, point, observer, run, copied, out var note);
        Emit(note);
        return link;
    }

    internal PointLink AttachInternal<TIn, TOut>(string owner, string point, bool observer, Delegate run, PointOrder copiedOrder, out string? note)
    {
        Check(owner, nameof(owner));
        if (owner.Contains(':')) throw new ArgumentException("owner ids cannot contain ':'", nameof(owner));
        ValidateAttachArgs(point, run);
        lock (_lock)
        {
            var context = ModContext.CurrentMod ?? ModContext.OwnerOf(run);
            if (context?.Info.Id != owner) context = null;
            if (context is not null && context.Libraries != ModLibraries.None)
                run = LibraryListener<TIn, TOut>(context, observer, run);
            var link = new PointLink(this, point, owner, observer, copiedOrder, run, typeof(TIn), typeof(TOut), ++_serial)
                { Context = context };
            _links.Add(link);
            note = Rebuild(point);
            return link;
        }
    }

    // Recomputes the running chain of one point (under _lock): matching, switched-on links in a stable order.
    // Returns any diagnostic line to emit after locks are released.
    private string? Rebuild(string point)
    {
        if (!_points.TryGetValue(point, out var def)) return null;
        var links = _links.Where(l => l.Point == point).ToList();
        var live = new List<PointLink>();
        foreach (var l in links)
        {
            if (l.OffReason != null && !l.OffReason.StartsWith("does not match", StringComparison.Ordinal) &&
                l.OffReason != "switched off") continue;  // threw: stays off
            if (l.Input != def.In || l.Output != def.Out)
                l.OffReason = $"does not match the point: it takes ({l.Input.Name}, {l.Output.Name}), the point ({def.In.Name}, {def.Out.Name})";
            else if (_switchedOff.Contains((point, l.Owner)))
                l.OffReason = "switched off";
            else
            {
                l.OffReason = null;
                live.Add(l);
            }
        }
        // Publish before diagnostics. A user log may synchronously remove the
        // definition or register a replacement, including a different shape.
        def.Chain.Links = OrderLinks(live, l => l.Order, l => l.Owner, l => l.Serial, out var cycle);
        return cycle ? $"points: the links on {point} name each other in before/after; they run by priority" : null;
    }

    internal static T[] OrderLinks<T>(List<T> links, Func<T, PointOrder> order, Func<T, string> owner,
        Func<T, long> serial, out bool cycle) where T : class
    {
        cycle = false;
        var baseOrder = links.OrderBy(l => order(l).Priority).ThenBy(owner, StringComparer.Ordinal).ThenBy(serial).ToList();
        var after = baseOrder.ToDictionary(l => l, _ => new HashSet<T>());  // l runs after each of these
        foreach (var l in baseOrder)
        {
            foreach (var m in baseOrder.Where(m => m != l && order(l).Before.Contains(owner(m)))) after[m].Add(l);
            foreach (var m in baseOrder.Where(m => m != l && order(l).After.Contains(owner(m)))) after[l].Add(m);
        }
        var result = new List<T>();
        var placed = new HashSet<T>();
        while (result.Count < baseOrder.Count)
        {
            var next = baseOrder.FirstOrDefault(l => !placed.Contains(l) && after[l].All(placed.Contains));
            if (next == null)
            {
                cycle = true;
                return baseOrder.ToArray();
            }
            result.Add(next);
            placed.Add(next);
        }
        return result.ToArray();
    }

    private static void Check(string s, string what)
    {
        if (string.IsNullOrWhiteSpace(s)) throw new ArgumentException($"{what} is empty", what);
    }
}

/// <summary>Extension points between mods (see <see cref="PointRegistry"/>): the calling mod owns what it defines and
/// attaches, and its points and links go when it unloads.</summary>
public static class Points
{
    /// <summary>The registry every mod shares.</summary>
    public static PointRegistry Shared { get; } = new() { Log = line => Backend.Current.Log(0, LogLevel.Warn, line) };

    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);

    private delegate T RegisterFn<T>(string owner, out string? note);

    /// <summary>Defines the point "&lt;this mod's id&gt;:<paramref name="name"/>".</summary>
    public static Point<TIn, TOut> Define<TIn, TOut>(string name, PointMode mode, bool allowRefuse = false)
        => Register(ModContext.CurrentMod, (string owner, out string? note) => Shared.DefineInternal<TIn, TOut>(owner, name, mode, allowRefuse, out note));

    /// <summary>Attaches this mod's link to another mod's point, "&lt;owner id&gt;:&lt;name&gt;".</summary>
    public static PointLink Extend<TIn, TOut>(string point, Func<TIn, TOut, (PointVerdict, TOut)> link, PointOrder? order = null)
        => AttachShared<TIn, TOut>(point, false, link, order);

    /// <summary>Attaches this mod's observer to a point.</summary>
    public static PointLink Observe<TIn, TOut>(string point, Action<TIn, TOut> observer, PointOrder? order = null)
        => AttachShared<TIn, TOut>(point, true, observer, order);

    private static PointLink AttachShared<TIn, TOut>(string point, bool observer, Delegate work, PointOrder? order)
    {
        var mod = ModContext.CurrentMod ?? (work == null ? null : ModContext.OwnerOf(work));
        if (mod is { Alive: false }) throw new InvalidOperationException("the mod has unloaded");
        PointRegistry.ValidateAttachArgs(point, work);
        var copied = PointRegistry.SnapshotOrder(order);
        return Register(mod, (string owner, out string? note) => Shared.AttachInternal<TIn, TOut>(owner, point, observer, work, copied, out note));
    }

    private static T Register<T>(ModContext? mod, RegisterFn<T> register)
    {
        if (mod == null)
        {
            var r = register("kiln", out var kilnNote);
            Shared.Emit(kilnNote);
            return r;
        }
        string? note = null;
        List<string>? cleanupNotes = null;
        try
        {
            lock (Watched)
            {
                if (!mod.Alive) throw new InvalidOperationException("the mod has unloaded");
                Action? cleanup = null;
                if (Watched.Add(mod))
                {
                    var id = mod.Info.Id;
                    cleanup = () =>
                    {
                        List<string>? retireNotes;
                        lock (Watched)
                        {
                            retireNotes = Shared.RemoveOwnerCore(id);
                            Watched.Remove(mod);
                        }
                        Shared.Emit(retireNotes);
                    };
                    if (!mod.TryOnRetiring(cleanup))
                    {
                        Watched.Remove(mod);
                        throw new InvalidOperationException("the mod has unloaded");
                    }
                }
                try { return register(mod.Info.Id, out note); }
                finally
                {
                    // A registration may itself have triggered retirement.
                    if (!mod.Alive)
                    {
                        cleanupNotes = Shared.RemoveOwnerCore(mod.Info.Id);
                        Watched.Remove(mod);
                        if (cleanup != null) mod.Retiring -= cleanup;
                    }
                }
            }
        }
        finally
        {
            Shared.Emit(note);
            Shared.Emit(cleanupNotes);
        }
    }
}
