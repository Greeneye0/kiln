// SPDX-License-Identifier: MIT
// The kit's kiln.gate (INT3): Kiln.Gate's calls of the mod under test answered in memory, so Gate.Write, Hold, Release, Read
// and Result run under dotnet test as on a server. A one-time write is applied at the next step (the Gate's next turn), in
// the order it was asked, the relative ops on the value beneath; holds (pin, min, max, range) are applied over it at every
// step, in the order they were taken, and a write a hold changes is Clamped. As in kiln.gate, a hold's ticket is Applied at its
// first step, and a mod's new hold of a field and key replaces its earlier one there (one hold per mod per field and key; an
// earlier ticket not answered yet is Dropped, replaced). A hold that goes (released, or its mod unloaded) gives its field back
// the value beneath the holds at the next step, unless it keeps its value (GateRemoval.Keep); a range with its max below its min
// is refused. Values are the test's (HarnessGate.Set) or a write's; a key the test never set reads as unavailable. Not
// modelled: actions, transactions, raw memory, frames, the report and the journal (refused, as kiln.gate does without them),
// an unload's revert of one-time writes, client requests.
using System.Collections.Concurrent;

namespace Kiln.TestKit;

internal sealed class GateFake : IKitFake
{
    public string Service => "kiln.gate";
    public void Register() { }
    public void Start(KilnHarness harness) { }
    public void BeforeStep(KilnHarness harness, ulong step) => harness.GateIfUsed?.Turn(step);
    public void End(KilnHarness harness) => harness.GateIfUsed?.End();

    public void AddCoverage(List<CoverageRow> rows) => rows.Add(new CoverageRow("Kiln.Gate (KilnHarness.Gate)", CoverageKind.RecordingFake,
        ["kiln.gate"],
        "writes applied at the next step in order (set, add, mul), holds (pin, min, max, range) at every step (one per mod per field and key, Applied at the first; given back on a release or an unload), results and reads over the test's values; declarations (DeclareInPlace) accepted; no actions, transactions, raw memory, frames, report or journal (refused), no revert of one-time writes at an unload"));
}

/// <summary>kiln.gate in memory: one value per (field, key), the writes waiting for the next step, the holds.</summary>
internal sealed class KitGate : IGateBackend
{
    internal sealed record WriteRec(ulong Owner, string Field, GateNative.Key Key, GateOp Op, GateNative.Value Value, ulong Ticket);
    internal sealed record HoldRec(ulong Owner, string Field, GateNative.Key Key, GateHoldKind Kind, GateNative.Value Lo, GateNative.Value Hi, ulong Handle, ulong Ticket, uint Removal);

    private const int Ok = 0, NotFound = 2, Unavailable = 3;  // KilnResult

    private readonly object _lock = new();
    private readonly Dictionary<string, uint> _handles = new(StringComparer.Ordinal);     // "registry.field" -> handle
    private readonly Dictionary<uint, string> _names = [];
    private readonly Dictionary<string, ulong> _ids = new(StringComparer.Ordinal);       // a text key (a Kiln id) -> its number
    private readonly Dictionary<(uint, uint, ulong, ulong), GateNative.Value> _values = [];
    private readonly List<WriteRec> _waiting = [];
    private readonly List<HoldRec> _holds = [];
    private readonly HashSet<ulong> _armed = [];  // holds a step took already (the others were asked since the last step)
    // the value beneath the holds of each held cell, and the holds that went since the last step (released, or their mod
    // unloaded) with what becomes of their field
    private readonly Dictionary<(uint, uint, ulong, ulong), GateNative.Value> _beneath = [];
    private readonly List<(HoldRec Hold, uint Removal)> _gone = [];
    private readonly ConcurrentDictionary<ulong, GateResult> _results = new();
    private readonly Dictionary<string, string> _refusals = new(StringComparer.Ordinal); // "registry.field" -> reason
    private ulong _next = 1;
    private readonly List<WriteRec> Written = [];

    internal IReadOnlyList<WriteRec> WrittenNow
    {
        get { lock (_lock) return [.. Written]; }
    }

    internal ulong StepNow;

    private uint HandleOf(string field)
    {
        if (_handles.TryGetValue(field, out var h)) return h;
        h = (uint)_handles.Count + 1;
        _handles[field] = h;
        _names[h] = field;
        return h;
    }

    internal GateNative.Key BinaryOf(GateKey key)
    {
        lock (_lock)
        {
            if (key.Text is { } text && key.Kind is GateKeyKind.Id or GateKeyKind.None)
            {
                if (!_ids.TryGetValue(text, out var n)) _ids[text] = n = (ulong)_ids.Count + 1;
                return new GateNative.Key { Size = 24, Kind = (uint)GateKeyKind.Id, A = n, B = 0 };
            }
            return new GateNative.Key { Size = 24, Kind = (uint)key.Kind, A = key.A, B = key.B };
        }
    }

    private static (string Field, string Key)? Split(string text)
    {
        var open = text.IndexOf('[');
        var close = text.LastIndexOf(']');
        if (open <= 0 || close < open || close + 2 > text.Length || text[close + 1] != '.') return null;
        return (text[..open] + "." + text[(close + 2)..], text[(open + 1)..close]);
    }

    // ---- what the test scripts and reads (HarnessGate) ----

    internal void Set(string field, GateKey key, GateNative.Value value)
    {
        var k = BinaryOf(key);
        lock (_lock)
        {
            var slot = (HandleOf(field), k.Kind, k.A, k.B);
            _values[slot] = value;
            if (_beneath.ContainsKey(slot)) _beneath[slot] = value;  // the game's own value: the holds compose over it
        }
    }

    internal GateNative.Value? Get(string field, GateKey key)
    {
        var k = BinaryOf(key);
        lock (_lock) return _values.TryGetValue((HandleOf(field), k.Kind, k.A, k.B), out var v) ? v : null;
    }

    internal void Refuse(string field, string? reason)
    {
        lock (_lock)
        {
            if (reason is null) _refusals.Remove(field);
            else _refusals[field] = reason;
        }
    }

    internal IReadOnlyList<HoldRec> Holds
    {
        get { lock (_lock) return [.. _holds]; }
    }

    // ---- the step: writes in order, then the holds ----

    internal void Turn(ulong step)
    {
        lock (_lock)
        {
            StepNow = step;
            // the holds that went: their fields get back the value beneath (Keep: what they hold stays, as plain data)
            foreach (var (gone, removal) in _gone)
            {
                var slot = SlotOf(gone);
                if (!_beneath.TryGetValue(slot, out var under)) continue;
                if (removal == (uint)GateRemoval.Keep) _beneath[slot] = under = _values.GetValueOrDefault(slot);
                var held = _holds.Any(h => SlotOf(h) == slot);
                if (held || under.Type != GateNative.CvNone) _values[slot] = Held(gone.Field, gone.Key, under);
                else _values.Remove(slot);  // the test never set it: unavailable again
                if (!held) _beneath.Remove(slot);
            }
            _gone.Clear();
            // the holds asked since the last step, in order: each replaces the same mod's hold of its field and key (kiln.gate's
            // arm_hold: one hold per mod per field and key; an earlier ticket not answered yet is Dropped), before this step's
            // writes and holds apply
            var fresh = new List<HoldRec>();
            foreach (var n in _holds.Where(h => !_armed.Contains(h.Handle)).ToList())
            {
                if (!_holds.Contains(n)) continue;
                // the mod's holds taken before this one (the list is in the order they were taken)
                foreach (var old in _holds.TakeWhile(o => !ReferenceEquals(o, n)).Where(o => o.Owner == n.Owner && o.Field == n.Field && SameKey(o.Key, n.Key)).ToList())
                {
                    _holds.Remove(old);
                    _armed.Remove(old.Handle);
                    fresh.Remove(old);
                    if (_results.TryGetValue(old.Ticket, out var r) && r.Outcome == GateOutcome.Queued)
                        _results[old.Ticket] = new GateResult(GateOutcome.Dropped, old.Ticket, step, default, default, "gate:no_hold: replaced");
                }
                _armed.Add(n.Handle);
                fresh.Add(n);
            }
            foreach (var n in fresh) _beneath.TryAdd(SlotOf(n), _values.GetValueOrDefault(SlotOf(n)));
            foreach (var w in _waiting)
            {
                var h = HandleOf(w.Field);
                var k = w.Key;
                var slot = (h, k.Kind, k.A, k.B);
                _values.TryGetValue(slot, out var before);
                // under a hold a relative write computes on the value beneath, and lands there (kiln.gate, generation 1)
                var under = _beneath.TryGetValue(slot, out var beneath);
                var after = Apply(under ? beneath : before, w.Op, w.Value);
                if (under) _beneath[slot] = after;
                var held = Held(w.Field, k, after);
                _values[slot] = held;
                var clamped = !Same(held, after);
                _results[w.Ticket] = new GateResult(clamped ? GateOutcome.Clamped : GateOutcome.Applied, w.Ticket, step,
                    GateValues.Public(before), GateValues.Public(held), clamped ? "gate:range: held by a hold of the kit" : "");
            }
            _waiting.Clear();
            var befores = fresh.Select(n => _values.TryGetValue((HandleOf(n.Field), n.Key.Kind, n.Key.A, n.Key.B), out var v) ? v : default).ToList();
            foreach (var hold in _holds)
            {
                var slot = SlotOf(hold);
                _values[slot] = Held(hold.Field, hold.Key, _beneath.GetValueOrDefault(slot));
            }
            // a new hold's ticket: Applied with the value it leaves (kiln.gate answers its first application)
            for (var i = 0; i < fresh.Count; ++i)
            {
                var n = fresh[i];
                _values.TryGetValue((HandleOf(n.Field), n.Key.Kind, n.Key.A, n.Key.B), out var after);
                _results[n.Ticket] = new GateResult(GateOutcome.Applied, n.Ticket, step, GateValues.Public(befores[i]), GateValues.Public(after), "");
            }
        }
    }

    private static bool SameKey(GateNative.Key a, GateNative.Key b) => a.Kind == b.Kind && a.A == b.A && a.B == b.B;

    private (uint, uint, ulong, ulong) SlotOf(HoldRec h) => (HandleOf(h.Field), h.Key.Kind, h.Key.A, h.Key.B);

    // a hold that leaves the list: a step took it, so the next one gives its field back
    private void Went(HoldRec h, uint removal)
    {
        if (_armed.Remove(h.Handle)) _gone.Add((h, removal));
        _holds.Remove(h);
    }

    // the owner is gone (a mod unloading): its holds go with their removal, its waiting writes and unanswered holds drop
    internal void Revoke(ulong owner)
    {
        const string why = "gate:revoked: its owner was revoked";
        lock (_lock)
        {
            foreach (var h in _holds.Where(h => h.Owner == owner).ToList())
            {
                if (_results.TryGetValue(h.Ticket, out var r) && r.Outcome == GateOutcome.Queued)
                    _results[h.Ticket] = new GateResult(GateOutcome.Dropped, h.Ticket, StepNow, default, default, why);
                Went(h, h.Removal);
            }
            foreach (var w in _waiting.Where(w => w.Owner == owner))
                _results[w.Ticket] = new GateResult(GateOutcome.Dropped, w.Ticket, StepNow, default, default, why);
            _waiting.RemoveAll(w => w.Owner == owner);
        }
    }

    internal void End()
    {
        lock (_lock)
        {
            _waiting.Clear();
            _holds.Clear();
            _armed.Clear();
            _beneath.Clear();
            _gone.Clear();
            _values.Clear();
            _results.Clear();
        }
    }

    private static bool Real(GateNative.Value v) => v.Type is GateNative.CvFloat or GateNative.CvTime;
    private static double D(GateNative.Value v) => Real(v) ? v.F : v.I;

    private static GateNative.Value Num(GateNative.Value like, double d)
    {
        var r = new GateNative.Value { Type = like.Type == GateNative.CvNone ? GateNative.CvFloat : like.Type };
        if (Real(r))
        {
            r.F = d;
        }
        else
        {
            r.I = (long)Math.Round(d);
            r.F = r.I;
        }
        return r;
    }

    private static bool Same(GateNative.Value a, GateNative.Value b) => a.Type == b.Type && a.I == b.I && a.F.Equals(b.F);

    private static GateNative.Value Apply(GateNative.Value beneath, GateOp op, GateNative.Value v) => op switch
    {
        GateOp.Add => Num(beneath.Type == GateNative.CvNone ? v : beneath, D(beneath) + D(v)),
        GateOp.Mul => Num(beneath.Type == GateNative.CvNone ? v : beneath, D(beneath) * D(v)),
        _ => v,
    };

    private GateNative.Value Held(string field, GateNative.Key k, GateNative.Value v)
    {
        foreach (var h in _holds)
        {
            if (h.Field != field) continue;
            var hk = h.Key;
            if (hk.Kind != k.Kind || hk.A != k.A || hk.B != k.B) continue;
            v = h.Kind switch
            {
                GateHoldKind.Pin => h.Lo,
                GateHoldKind.Min => D(v) < D(h.Lo) || v.Type == GateNative.CvNone ? Num(h.Lo, D(h.Lo)) : v,
                GateHoldKind.Max => D(v) > D(h.Hi) ? Num(h.Hi, D(h.Hi)) : v,  // a max carries its value as the upper bound (Gate.Hold)
                GateHoldKind.Range => Num(h.Lo, Math.Clamp(D(v), D(h.Lo), Math.Max(D(h.Lo), D(h.Hi)))),
                _ => v,
            };
        }
        return v;
    }

    // ---- IGateBackend ----

    public int Resolve(string text, out GateFieldInfo? field, out GateNative.Key key, out string reason)
    {
        field = null;
        key = default;
        reason = "";
        if (Split(text) is not { } parts)
        {
            reason = $"gate:unmapped: {text} is not a field ref (registry[key].field)";
            return NotFound;
        }
        lock (_lock)
        {
            if (_refusals.TryGetValue(parts.Field, out var why))
            {
                reason = why;
                return NotFound;
            }
            var space = parts.Field.Contains(':') ? GateSpace.Definitions : GateSpace.Instance;
            field = new GateFieldInfo(HandleOf(parts.Field), space, GateNative.CvFloat, 0x1e, 0, GateKeyKind.Entity, "");
        }
        // a key the Gate names by words (an entity, a character, an item, a holder, a pet, the world): key.Size 0, the caller's
        // words; a Kiln id ("game:wood") gets the kit's number for it, as kiln.gate gives a definitions id its own
        if (!Worded(parts.Key)) key = BinaryOf(GateKey.Id(parts.Key));
        return Ok;
    }

    private static bool Worded(string key) =>
        key == "world" || System.Text.RegularExpressions.Regex.IsMatch(key, "^(e|c|i|ie|h|pet):[0-9a-fA-F]");

    // a write's key as the Gate names it in a ref (a text key: its Kiln id)
    internal string KeyText(GateNative.Key k)
    {
        lock (_lock)
        {
            if (k.Kind == (uint)GateKeyKind.Id)
                foreach (var (text, id) in _ids)
                    if (id == k.A) return text;
            return $"{(GateKeyKind)k.Kind}:{k.A}.{k.B}";
        }
    }

    private static GateNative.Key Normal(GateNative.Key k) => new() { Size = 24, Kind = k.Kind, A = k.A, B = k.B };

    public int Read(ulong owner, uint field, in GateNative.Key key, out GateNative.Value value)
    {
        lock (_lock)
            if (_values.TryGetValue((field, key.Kind, key.A, key.B), out value)) return Ok;
        value = default;
        return Unavailable;
    }

    public int ReadJson(ulong owner, string text, out string json)
    {
        json = "gate:unmapped: the kit's kiln.gate reads JSON values of no field (HarnessGate)";
        return Unavailable;
    }

    public int Write(ulong owner, in GateWriteArgs w, out ulong ticket)
    {
        ticket = 0;
        if (w.Kind != GateNative.Once) return Unavailable;  // actions and raw memory: not modelled
        lock (_lock)
        {
            if (!_names.TryGetValue(w.Field, out var name)) return NotFound;
            ticket = ++_next;
            var write = new WriteRec(owner, name, Normal(w.Key), (GateOp)w.Op, w.Value, ticket);
            if (_refusals.TryGetValue(name, out var why))
            {
                _results[ticket] = new GateResult(GateOutcome.Refused, ticket, StepNow, default, default, why);
                return Ok;
            }
            _waiting.Add(write);
            Written.Add(write);
            _results[ticket] = new GateResult(GateOutcome.Queued, ticket, StepNow, default, default, "");
        }
        return Ok;
    }

    public int Hold(ulong owner, in GateHoldArgs h, out ulong handle, out ulong ticket)
    {
        lock (_lock)
        {
            handle = ticket = 0;
            if (!_names.TryGetValue(h.Field, out var name)) return NotFound;
            if ((GateHoldKind)h.Kind == GateHoldKind.Range && D(h.Lo) > D(h.Hi))
            {
                ticket = ++_next;
                _results[ticket] = new GateResult(GateOutcome.Refused, ticket, StepNow, default, default, "gate:range: a range hold needs lo <= hi");
                return Unavailable;
            }
            handle = ++_next;
            ticket = ++_next;
            _holds.Add(new HoldRec(owner, name, Normal(h.Key), (GateHoldKind)h.Kind, h.Lo, h.Hi, handle, ticket, h.Removal));
            _results[ticket] = new GateResult(GateOutcome.Queued, ticket, StepNow, default, default, "");
        }
        return Ok;
    }

    public int Release(ulong owner, ulong handle, uint removal)
    {
        lock (_lock)
        {
            if (_holds.FirstOrDefault(h => h.Handle == handle && h.Owner == owner) is not { } hold) return NotFound;
            Went(hold, removal == (uint)GateRemoval.Default ? hold.Removal : removal);
            return Ok;
        }
    }

    public int HoldStatus(ulong owner, ulong handle)
    {
        lock (_lock) return _holds.Any(h => h.Handle == handle && h.Owner == owner) ? Ok : NotFound;
    }

    // Gate.DeclareInPlace: a field ref with its key, with the key left open, or without brackets is taken; no report names it here
    public int DeclareInPlace(ulong owner, string reference) =>
        Split(reference) != null || System.Text.RegularExpressions.Regex.IsMatch(reference, @"^\w+\.[\w.]+$") ? Ok : NotFound;

    public int Result(ulong ticket, out GateResult? result) =>
        _results.TryGetValue(ticket, out result) ? Ok : NotFound;

    public int TxnBegin(ulong owner, out ulong txn)
    {
        txn = 0;
        return Unavailable;
    }

    public int TxnCommit(ulong owner, ulong txn, out ulong ticket)
    {
        ticket = 0;
        return Unavailable;
    }

    public int TxnAbort(ulong owner, ulong txn) => Unavailable;

    public int ReportJson(out string json)
    {
        json = "";
        return Unavailable;
    }

    public int JournalJson(string text, out string json)
    {
        json = "";
        return Unavailable;
    }

    public int RawRead(ulong owner, string text, nuint address, Span<byte> into) => Unavailable;
    public int DeclareGeneration(ulong owner, uint generation) => GateNative.Ok;
    public bool Subscribe(ulong owner) => false;  // results are polled
    public unsafe int FrameOpen(ulong owner, uint worldKind, GateNative.Frame* frame) => Unavailable;

    public unsafe int FrameComponent(GateNative.Frame* frame, uint entity, uint componentHash, out void* data, out uint size)
    {
        data = null;
        size = 0;
        return Unavailable;
    }

    public unsafe void FrameClose(GateNative.Frame* frame) { }
}
