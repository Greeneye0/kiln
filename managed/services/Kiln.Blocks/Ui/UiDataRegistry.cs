// SPDX-License-Identifier: MIT
// A mod's own data for its UI blocks (dossier 09 §4.2): BlockUi.Bindings.Define declares a source (a scalar, rows or a
// tree, with typed fields) before the blocks that bind it as mod.<id> compile; Publish copies a snapshot at once (checked
// whole: a bad tree keeps the previous one) and queues it; UiRuntime.Pump commits it, advances the source's version and
// posts UiBindingValueChangedEvent. A renderer only ever reads the last committed immutable value: no publisher callback
// runs from a frame. Own-mod only: mod.<id> names the binding mod's sources.
using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace Kiln;

internal static partial class UiDataRegistry
{
    private static readonly HashSet<string> RowBuiltIns = new(StringComparer.Ordinal) { "key" };
    private static readonly HashSet<string> NodeBuiltIns = new(StringComparer.Ordinal) { "key", "parent", "label", "depth" };

    [GeneratedRegex("^[A-Za-z0-9._:-]{1,128}$", RegexOptions.CultureInvariant)]
    internal static partial Regex KeyPattern();

    private sealed class Source(string mod, string id, UiDataSchema schema)
    {
        public readonly string Mod = mod, Id = id;
        public readonly UiDataSchema Schema = schema;
        public object? Latest;
        public ulong Version;
        public (object Value, TaskCompletionSource<UiDataPublishResult> Done)? Pending;
        public bool Removed;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<(string Mod, string Id), Source> Sources = new();

    public static UiDataSchema? SchemaOf(string mod, string id)
    {
        lock (Gate) return Sources.TryGetValue((mod, id), out var s) ? s.Schema : null;
    }

    /// <summary>The last committed value: a scalar box, a <see cref="UiRowsValue"/> or a <see cref="UiTreeValue"/>; null
    /// before the first publication.</summary>
    public static object? Latest(string mod, string id)
    {
        lock (Gate) return Sources.TryGetValue((mod, id), out var s) ? s.Latest : null;
    }

    public static ulong VersionOf(string mod, string id)
    {
        lock (Gate) return Sources.TryGetValue((mod, id), out var s) ? s.Version : 0;
    }

    /// <summary>The ids of a mod's sources now, in ordinal order (BlockUi.Bindings.Defined).</summary>
    public static IReadOnlyList<string> IdsOf(string mod)
    {
        lock (Gate) return [.. Sources.Keys.Where(k => k.Mod == mod).Select(k => k.Id).Order(StringComparer.Ordinal)];
    }

    /// <summary>The last committed publication of a source in the terms Publish took (BlockUi.Bindings.Current), with the
    /// version it was committed at; null before the first commit or when there is no such source. Rebuilt from the
    /// committed immutable value, so a publication costs nothing more for it.</summary>
    public static UiDataPublication? PublicationOf(string mod, string id)
    {
        UiDataSchema schema;
        object? latest;
        ulong version;
        lock (Gate)
        {
            if (!Sources.TryGetValue((mod, id), out var s) || s.Latest == null) return null;
            (schema, latest, version) = (s.Schema, s.Latest, s.Version);
        }
        UiDataSnapshot snapshot = latest switch
        {
            UiRowsValue rows => new UiDataSnapshot.Rows([.. rows.Rows.Select(r => new UiDataRow(r.Key, Unbox(schema.Fields ?? [], r.Values)))]),
            UiTreeValue tree => new UiDataSnapshot.Tree([.. tree.Nodes.Select(n => new UiTreeDataNode(n.Key, n.Parent, n.Label, Unbox(schema.Fields ?? [], n.Values)))]),
            var value => new UiDataSnapshot.Scalar(Unbox(value, schema.ScalarType ?? UiScalarType.String)),
        };
        return new UiDataPublication { Snapshot = snapshot, Version = version };
    }

    // a row's or node's field values as Publish took them: the schema's fields only (a row's built-in "key" is its Key)
    private static IReadOnlyDictionary<string, UiScalar> Unbox(IReadOnlyList<UiField> fields, ImmutableDictionary<string, object> values)
    {
        var b = ImmutableDictionary.CreateBuilder<string, UiScalar>(StringComparer.Ordinal);
        foreach (var f in fields)
            if (values.TryGetValue(f.Id, out var v)) b[f.Id] = Unbox(v, f.Type);
        return b.ToImmutable();
    }

    // UiTypedNames.Box undone: the field's type says which scalar the box was
    private static UiScalar Unbox(object value, UiScalarType type) => type switch
    {
        UiScalarType.Bool => new UiScalar.Bool((bool)value),
        UiScalarType.Int64 => new UiScalar.Int64((long)value),
        UiScalarType.UInt64 => new UiScalar.UInt64((ulong)value),
        UiScalarType.Decimal => new UiScalar.Decimal((decimal)value),
        UiScalarType.Float64 => new UiScalar.Float64((double)value),
        _ => new UiScalar.String((string)value),
    };

    /// <summary>Declares a source. <paramref name="caller"/>: the mod instance that calls (BlockUi.Bindings.Define); one that
    /// already unloaded is refused Unloaded.</summary>
    public static UiDataRegistration Define(string mod, string id, UiDataSchema schema, ModContext? caller = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (!UiTypedNames.IsId(id)) throw new ArgumentException($"\"{id}\" is not a data source id: [a-z][a-z0-9_-]{{0,63}}", nameof(id));
        CheckSchema(schema);
        lock (Gate)
        {
            // A late call of a mod that already unloaded: its sources went with it (Forget runs in its Retiring handler, after
            // it stopped being alive, and takes this lock), and a source added now would stay for the same mod loaded again,
            // whose Define of the id it would refuse.
            if (caller is { Alive: false }) return new UiDataRegistration(false, $"{UiStateReasons.Unloaded}: mod {mod} unloaded", id, null);
            if (Sources.ContainsKey((mod, id))) return new UiDataRegistration(false, $"AlreadyDefined: mod {mod} already defined data source \"{id}\"", id, null);
            var source = new Source(mod, id, schema);
            Sources[(mod, id)] = source;
            return new UiDataRegistration(true, null, id, () => Remove(source));
        }
    }

    private static void Remove(Source s)
    {
        TaskCompletionSource<UiDataPublishResult>? pending;
        lock (Gate)
        {
            if (Sources.TryGetValue((s.Mod, s.Id), out var cur) && ReferenceEquals(cur, s)) Sources.Remove((s.Mod, s.Id));
            s.Removed = true;
            pending = s.Pending?.Done;
            s.Pending = null;
        }
        pending?.TrySetResult(new UiDataPublishResult(false, $"{UiStateReasons.Unloaded}: the data source was removed", 0));
    }

    private static void CheckSchema(UiDataSchema schema)
    {
        if (!Enum.IsDefined(schema.Shape)) throw new ArgumentException($"{schema.Shape} is not a data shape", nameof(schema));
        if (schema.Shape == UiDataShape.Scalar)
        {
            if (schema.ScalarType is not { } t || !Enum.IsDefined(t)) throw new ArgumentException("a scalar source needs its ScalarType", nameof(schema));
            if (schema.Fields is { Count: > 0 }) throw new ArgumentException("a scalar source has no fields", nameof(schema));
            return;
        }
        if (schema.ScalarType != null) throw new ArgumentException("rows and trees have fields, not a ScalarType", nameof(schema));
        CheckFields(schema.Shape, schema.Fields ?? []);
    }

    /// <summary>Fields of rows or tree nodes: ids unique, none of the built-in names.</summary>
    internal static void CheckFields(UiDataShape shape, IReadOnlyList<UiField> fields)
    {
        var reserved = shape == UiDataShape.Rows ? RowBuiltIns : NodeBuiltIns;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in fields)
        {
            if (f == null || !UiTypedNames.IsId(f.Id)) throw new ArgumentException($"\"{f?.Id}\" is not a field id: [a-z][a-z0-9_-]{{0,63}}", nameof(fields));
            if (reserved.Contains(f.Id)) throw new ArgumentException($"\"{f.Id}\" is a built-in field of every {(shape == UiDataShape.Rows ? "row" : "node")}", nameof(fields));
            if (!Enum.IsDefined(f.Type)) throw new ArgumentException($"field {f.Id}: {f.Type} is not a type", nameof(fields));
            if (!seen.Add(f.Id)) throw new ArgumentException($"field \"{f.Id}\" twice", nameof(fields));
        }
    }

    /// <summary>Copies and checks a publication, then queues it for the next Pump. A replaced queued publication answers Superseded.
    /// <paramref name="caller"/>: the mod instance that calls (BlockUi.Bindings.Publish); one that already unloaded publishes
    /// nothing (the source of its id may be the same mod's next load's): Kiln running its code as it unloads (a Retiring
    /// handler) still meets 0.2.0-dev.33.23's checks of the snapshot (null, its fit to the source's schema), then gets
    /// Unloaded, logged once.</summary>
    public static Task<UiDataPublishResult> Publish(string mod, string id, UiDataSnapshot snapshot, ModContext? caller = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Source? s;
        lock (Gate) Sources.TryGetValue((mod, id), out s);
        // the unloading instance's own call: 33.23 checked its snapshot against the schema (ArgumentException; a refusal was an
        // answer) and queued it; 1.0 makes the check and publishes nothing (DECISIONS "Late calls R6", rule (b))
        if (caller is { Alive: false } && s != null)
            try { _ = Build(s.Schema, snapshot); } catch (UiDataRefusal) { }
        if (caller is not null && ModContext.LateCall("BlockUi.Bindings.Publish", caller))
            return Task.FromResult(new UiDataPublishResult(false, $"{UiStateReasons.Unloaded}: mod {mod} unloaded", 0));
        if (s == null) return Task.FromResult(new UiDataPublishResult(false, $"{UiStateReasons.UnknownKey}: mod {mod} has no data source \"{id}\"", 0));
        object value;
        try { value = Build(s.Schema, snapshot); }
        catch (UiDataRefusal r) { return Task.FromResult(new UiDataPublishResult(false, r.Message, s.Version)); }
        var done = new TaskCompletionSource<UiDataPublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<UiDataPublishResult>? replaced;
        lock (Gate)
        {
            if (s.Removed) return Task.FromResult(new UiDataPublishResult(false, $"{UiStateReasons.Unloaded}: the data source was removed", 0));
            replaced = s.Pending?.Done;
            s.Pending = (value, done);
        }
        replaced?.TrySetResult(new UiDataPublishResult(false, $"{UiStateReasons.Superseded}: a newer publication replaced it before it was committed", 0));
        UiRuntime.WakeForData();
        return done.Task;
    }

    /// <summary>Commits the queued publications. Pump.</summary>
    public static void Commit()
    {
        List<(Source S, ulong Old, ulong New, TaskCompletionSource<UiDataPublishResult> Done)>? committed = null;
        lock (Gate)
            foreach (var s in Sources.Values)
                if (s.Pending is { } p)
                {
                    s.Pending = null;
                    var old = s.Version;
                    s.Version = old + 1;
                    s.Latest = p.Value switch
                    {
                        UiRowsValue r => r with { Version = s.Version },
                        UiTreeValue t => t with { Version = s.Version },
                        var x => x,
                    };
                    (committed ??= new()).Add((s, old, s.Version, p.Done));
                }
        if (committed == null) return;
        foreach (var (s, old, now, done) in committed)
        {
            done.TrySetResult(new UiDataPublishResult(true, null, now));
            if (Events.HasSubscribers<UiBindingValueChangedEvent>()) UiRuntime.PostEvent(new UiBindingValueChangedEvent(s.Mod, s.Id, old, now));
        }
    }

    public static void Forget(string mod)
    {
        Source[] gone;
        lock (Gate) gone = [.. Sources.Values.Where(s => s.Mod == mod)];
        foreach (var s in gone) Remove(s);
    }

    internal static void ResetForTests()
    {
        Source[] all;
        lock (Gate) all = [.. Sources.Values];
        foreach (var s in all) Remove(s);
    }

    // ---- building immutable values -------------------------------------------------------------------------------

    internal sealed class UiDataRefusal(string message) : Exception(message);

    private static object Build(UiDataSchema schema, UiDataSnapshot snapshot)
    {
        switch (schema.Shape, snapshot)
        {
            case (UiDataShape.Scalar, UiDataSnapshot.Scalar s):
                if (s.Value == null || s.Value.Type != schema.ScalarType) throw new ArgumentException($"the source holds a {schema.ScalarType}, not a {s.Value?.Type}");
                Check(s.Value, "the value");
                return UiTypedNames.Box(s.Value);
            case (UiDataShape.Rows, UiDataSnapshot.Rows r):
                return Rows(schema.Fields ?? [], r.Values ?? throw new ArgumentException("rows: Values is null"));
            case (UiDataShape.Tree, UiDataSnapshot.Tree t):
                var nodes = t.Values ?? throw new ArgumentException("tree: Values is null");
                return Tree(schema.Fields ?? [], nodes.Select(n => n == null ? throw new ArgumentException("a null node") : (n.Key, (string?)n.ParentKey, n.Label, (IReadOnlyDictionary<string, UiScalar>?)n.Values)).ToList());
            default:
                throw new ArgumentException($"the source is a {schema.Shape} source; a {snapshot.GetType().Name} publication does not fit it");
        }
    }

    private static UiRowsValue Rows(IReadOnlyList<UiField> fields, IReadOnlyList<UiDataRow> rows)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var b = ImmutableArray.CreateBuilder<UiRowEntry>(rows.Count);
        foreach (var row in rows)
        {
            if (row == null) throw new ArgumentException("a null row");
            if (row.Key == null || !KeyPattern().IsMatch(row.Key)) throw new UiDataRefusal($"InvalidData: row key \"{row.Key}\" is not [A-Za-z0-9._:-]{{1,128}}");
            if (!keys.Add(row.Key)) throw new UiDataRefusal($"InvalidData: row key \"{row.Key}\" twice");
            var values = Values(fields, row.Values, $"row {row.Key}");
            b.Add(new UiRowEntry(row.Key, values.Add("key", row.Key)));
        }
        return new UiRowsValue(b.MoveToImmutable(), 0);
    }

    /// <summary>Checks and orders a tree (each node before its children, children in the given order); refuses it whole when a
    /// key repeats, a parent is missing or the parents loop.</summary>
    internal static UiTreeValue Tree(IReadOnlyList<UiField> fields, IReadOnlyList<(string Key, string? Parent, UiText Label, IReadOnlyDictionary<string, UiScalar>? Values)> nodes)
    {
        var byKey = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < nodes.Count; i++)
        {
            var k = nodes[i].Key;
            if (k == null || !KeyPattern().IsMatch(k)) throw new UiDataRefusal($"InvalidData: node key \"{k}\" is not [A-Za-z0-9._:-]{{1,128}}");
            if (!byKey.TryAdd(k, i)) throw new UiDataRefusal($"InvalidData: node key \"{k}\" twice in the tree");
            if (nodes[i].Label == null) throw new ArgumentException($"node {k} has no label");
        }
        var children = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var roots = new List<int>();
        for (var i = 0; i < nodes.Count; i++)
        {
            var p = nodes[i].Parent;
            if (p == null) { roots.Add(i); continue; }
            if (!byKey.ContainsKey(p)) throw new UiDataRefusal($"InvalidData: node \"{nodes[i].Key}\" names a parent \"{p}\" that is not in the tree");
            if (!children.TryGetValue(p, out var list)) children[p] = list = new();
            list.Add(i);
        }
        var order = ImmutableArray.CreateBuilder<UiTreeEntry>(nodes.Count);
        var pending = new Stack<(int Index, int Depth)>();
        for (var i = roots.Count - 1; i >= 0; i--) pending.Push((roots[i], 0));
        while (pending.TryPop(out var next))
        {
            var (i, depth) = next;
            var n = nodes[i];
            var values = Values(fields, n.Values, $"node {n.Key}");
            var kids = children.TryGetValue(n.Key, out var c) ? c : null;
            order.Add(new UiTreeEntry(n.Key, n.Parent, n.Label, depth, kids is { Count: > 0 }, values));
            if (kids != null)
                for (var k = kids.Count - 1; k >= 0; k--) pending.Push((kids[k], depth + 1));
        }
        // a node not reached from a root sits on a loop of parents
        if (order.Count != nodes.Count)
        {
            var reached = order.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
            throw new UiDataRefusal($"InvalidData: the parents of \"{nodes.First(n => !reached.Contains(n.Key)).Key}\" make a loop");
        }
        return new UiTreeValue(order.MoveToImmutable(), 0);
    }

    private static ImmutableDictionary<string, object> Values(IReadOnlyList<UiField> fields, IReadOnlyDictionary<string, UiScalar>? given, string where)
    {
        given ??= ImmutableDictionary<string, UiScalar>.Empty;
        var b = ImmutableDictionary.CreateBuilder<string, object>(StringComparer.Ordinal);
        foreach (var f in fields)
        {
            if (!given.TryGetValue(f.Id, out var v) || v == null) throw new ArgumentException($"{where}: field \"{f.Id}\" is missing");
            if (v.Type != f.Type) throw new ArgumentException($"{where}: field \"{f.Id}\" is a {f.Type}, not a {v.Type}");
            Check(v, $"{where}: field {f.Id}");
            b[f.Id] = UiTypedNames.Box(v);
        }
        foreach (var k in given.Keys)
            if (!b.ContainsKey(k)) throw new ArgumentException($"{where}: \"{k}\" is not a field of the source");
        return b.ToImmutable();
    }

    private static void Check(UiScalar v, string where)
    {
        if (v is UiScalar.Float64 { Value: var d } && !double.IsFinite(d)) throw new ArgumentException($"{where}: {d} is not a finite number");
        if (v is UiScalar.String { Value: null }) throw new ArgumentException($"{where}: a null text");
    }

}
