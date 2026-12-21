// SPDX-License-Identifier: MIT
// Held taming refunds through the Gate save (owner 11-27; lane G7, docs/kiln/services/gate.md): the refunds Kiln holds for an
// owner who was away when an attempt ended live in the Gate's petState, field taming.heldRefunds, one list per taming mod
// (the mod whose definition the attempt ran), written under that mod's owner with removal Keep. The Gate saves the list with
// the world (G1b's gate/ bundles) and hands it back to kiln.pets' binder at the next load; Kiln.Taming reads it back when the
// new world session starts and goes on with each hold: the time it had left, the same owner, the same items. A restart is
// another world session and another kiln.item_costs ledger, so a restored receipt is given back as new items (Items.Give):
// stacks only; a gear durability cost has no way back after a restart (it is refused, NothingToRefund, and reported).
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>One taming mod's held refunds as the Gate keeps them (petState[pet:&lt;the mod's hold record&gt;].taming.heldRefunds).</summary>
internal sealed class TamingGateStore : ITamingHeldStore
{
    /// <summary>Writes a mod's list (list ops JSON) under the mod's owner; false: the Gate did not take it.</summary>
    internal Func<string, string, bool> Write { get; init; } = static (_, _) => false;
    /// <summary>Reads a mod's list (a JSON array), null when the Gate has none to give.</summary>
    internal Func<string, string?> Read { get; init; } = static _ => null;
    /// <summary>The engine's clock and the mods that define tamings now.</summary>
    internal Func<double> Now { get; init; } = static () => 0;
    internal Func<IEnumerable<string>> Mods { get; init; } = static () => [];
    /// <summary>The world session now (the engine's WorldEpoch: a write can come before the session's first Restore); null:
    /// the session Restore was last asked for.</summary>
    internal Func<ulong>? Epoch { get; init; }
    /// <summary>The list the load of the world session now handed back for a mod's held refunds, as kiln.pets' binder took
    /// it (kiln.internal.pets.state: kept per key for the session, whatever was written to the list since); null while none
    /// came, or without that table. R2-4 F3: a Kiln.Taming write the Gate applies in the same turn as the load's restore
    /// (after it) replaces the whole list, so the list alone can lose the saved one before anything read it.</summary>
    internal Func<string, string?>? Saved { get; init; }

    // how long a new world session reads the Gate's lists for its restored ones (the load hands them back at a turn after the
    // world loads; Kiln.Saves gives the records to the Gate's core, which queues them). A mod's saved list that came (Saved)
    // ends that mod's reads early (_done); the window stays the bound for a mod whose save brings none
    internal const double RestoreWindowSeconds = 120;

    private readonly Dictionary<TameAttemptId, (string Mod, TamingHeldRefunds Hold)> _holds = new();
    // R2-4: the attempts of this world session, never adopted from a list again in it: held, adopted or ended in it as this
    // session's holds (a read that lags Kiln.Taming's own write by a turn, a save's older copy of the list). It starts anew with
    // each session (R2-4 review 1), and a hold of the session before that ends in this one is not in it (review 2): it ended
    // only because its world did, so it is still in that world's save, and comes back when that world runs again, as after a
    // restart: after another world, and also at once (a host who loads the same world again). That a world never takes
    // another world's holds rests on kiln.pets' reset (each world's rows start empty) and on a list carrying only its own
    // session's holds (Mine).
    private readonly HashSet<TameAttemptId> _seen = new();
    // the save's copy of a hold of the session before that is still held (its forfeit comes at the engine's next look at its
    // holds, or when a refund of it on its way is answered): kept in the list, and held from the save once the old one ends
    private readonly Dictionary<TameAttemptId, (string Mod, TamingHeldRefunds Hold)> _later = new();
    // every paid receipt this process gave back, or may have (an uncertain refund, one with no answer, one kiln.item_costs
    // answers AlreadyRefunded): never held again from a list, in any session (a world's save written before its last write
    // reached the Gate)
    private readonly HashSet<Guid> _given = new();
    private readonly List<TamingHeldRefunds> _back = new();  // adopted by a write's read: for the engine at the next Restore
    // R2-4 F3: the mods of this world session whose saved list came (Saved) and whose list was the mod's holds at a read after
    // it: the load's restore of that list is behind them, so their reads end before the window does (it starts anew with
    // each session)
    private readonly HashSet<string> _done = new(StringComparer.Ordinal);
    private ulong _epoch;
    private double _since = double.NaN;

    /// <summary>The definition's mod (definition ids are "&lt;mod&gt;:&lt;name&gt;").</summary>
    internal static string ModOf(string definition) => definition.Split(':', 2) is [var m, _] && m.Length > 0 ? m : "kiln";

    /// <summary>The 128-bit record id of a mod's holds, and the 64-bit Gate key kiln.pets folds it to.</summary>
    internal static Guid RecordOf(string mod) => new(SHA256.HashData(Encoding.UTF8.GetBytes("kiln.taming/held/" + mod.ToLowerInvariant()))[..16]);
    internal static ulong KeyOf(Guid record)
    {
        Span<byte> b = stackalloc byte[16];
        record.TryWriteBytes(b);
        var lo = BitConverter.ToUInt64(b[..8]);
        var hi = BitConverter.ToUInt64(b[8..]);
        var k = lo ^ unchecked(hi * 0x9E3779B97F4A7C15UL);
        return k == 0 ? 1 : k;
    }
    internal static string RefOf(string mod) => $"petState[pet:{RecordOf(mod):D}].taming.heldRefunds";

    public IReadOnlyList<TamingHeldRefunds> Load() => _holds.Values.Select(v => v.Hold).ToArray();

    public void Save(TamingHeldRefunds hold)
    {
        var now = Now();
        var open = Window(Epoch?.Invoke() ?? _epoch, now);  // the session first: a hold of this session is in its set
        var mod = ModOf(hold.Definition);
        Given(hold);
        if (Here(hold)) _seen.Add(hold.Attempt);
        _holds[hold.Attempt] = (mod, hold);
        Flush(mod, now, open);
    }

    public void Remove(TameAttemptId attempt) => End(new TamingHeldRefunds { Attempt = attempt });

    public void End(TamingHeldRefunds last)
    {
        var now = Now();
        var open = Window(Epoch?.Invoke() ?? _epoch, now);
        Given(last);
        if (Here(last)) _seen.Add(last.Attempt);
        if (!_holds.Remove(last.Attempt, out var was)) return;
        // a hold of the session before whose save's copy this session read: held from the save now, without what was given back
        if (_later.Remove(last.Attempt, out var saved))
        {
            _seen.Add(last.Attempt);
            var paid = saved.Hold.Paid.Where(p => !_given.Contains(p.RequestId)).ToArray();
            if (paid.Length > 0)
            {
                var hold = saved.Hold with { Paid = paid };
                _holds[last.Attempt] = (saved.Mod, hold);
                _back.Add(hold);
            }
        }
        Flush(was.Mod, now, open);
    }

    public IReadOnlyList<TamingHeldRefunds> Restore(ulong epoch, double now)
    {
        if (Window(epoch, now))
            foreach (var mod in Mods().Distinct(StringComparer.Ordinal))
            {
                if (_done.Contains(mod)) continue;
                if (!Absorb(mod, now, out var came)) Put(mod, now);
                else if (came) _done.Add(mod);
            }
        if (_back.Count == 0) return [];
        var back = _back.ToArray();
        _back.Clear();
        return back;
    }

    // the receipts given back (or that may have been) as a hold changed or ended
    private void Given(TamingHeldRefunds hold)
    {
        foreach (var d in hold.Done)
            if (d.Refund is null or { Committed: true } or { Uncertain: true } or { Refusal: CostRefusal.AlreadyRefunded }) _given.Add(d.Paid.RequestId);
    }

    // a hold of this world session (none known yet: every hold is)
    private bool Here(TamingHeldRefunds hold) => _epoch == 0 || hold.WorldEpoch == _epoch;

    // a mod's list as the Gate keeps it (the whole list each time; an empty list clears it). While the window runs the list is
    // read first, so a saved one that landed is adopted and kept: a write is never held back, and never loses a saved hold
    private void Flush(string mod, double now, bool open)
    {
        if (open && !_done.Contains(mod) && Absorb(mod, now, out var came) && came) _done.Add(mod);
        Put(mod, now);
    }

    private void Put(string mod, double now)
    {
        var mine = Mine(mod).SelectMany(h => Record(h, now)).ToArray();  // one element per receipt
        Write(mod, mine.Length == 0 ? """{"clear":true}""" : JsonSerializer.Serialize(new { set = mine }, Json));
    }

    // the mod's holds of this world session: a hold of the session before ends in this one and is never written into its list;
    // the save's copy of one, read in this session, is (without what was given back)
    private IEnumerable<TamingHeldRefunds> Mine(string mod) =>
        _holds.Values.Where(v => v.Mod == mod && Here(v.Hold)).Select(v => v.Hold)
            .Concat(_later.Values.Where(v => v.Mod == mod).Select(v => v.Hold with { Paid = v.Hold.Paid.Where(p => !_given.Contains(p.RequestId)).ToArray() }));

    // the session's window for the Gate's restored lists, from the first call that sees the session (0, no world: none)
    private bool Window(ulong epoch, double now)
    {
        if (epoch == 0) return false;
        if (epoch != _epoch)
        {
            _epoch = epoch;
            _since = now;
            _seen.Clear();
            _later.Clear();
            _done.Clear();
        }
        return now - _since <= RestoreWindowSeconds;
    }

    // The mod's list now, and the list the world's load handed back (Saved). An element of an attempt this session has not
    // had, of a definition of this mod, is the world's save (adopted), without the receipts this process gave back; one of a
    // hold the session before still holds is adopted when that hold ends (_later). An element in both lists counts once.
    // Nothing else is: another mod's definition, an element Kiln.Taming does not write. False: the list is not the mod's
    // holds (the save's list replaced Kiln.Taming's own as it landed, a Kiln.Taming write of the same turn replaced the
    // save's, or another writer changed it): written again. came: the saved list came, and the list was read with it.
    private bool Absorb(string mod, double now, out bool came)
    {
        string? saved = null;
        try { saved = Saved?.Invoke(mod); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { }
        string? json;
        try { json = Read(mod); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { json = null; }
        came = saved is not null && json is not null;
        if (json is null && saved is null) return true;  // the Gate has none to give
        var rows = json is null ? null : Rows(json);
        var took = false;
        foreach (var h in Holds(Union(rows, saved is null ? null : Rows(saved)), _epoch, now))
        {
            if (ModOf(h.Definition) != mod) continue;
            if (_holds.TryGetValue(h.Attempt, out var held) && !Here(held.Hold))
            {
                took |= !_later.ContainsKey(h.Attempt);
                _later[h.Attempt] = (mod, h);  // the old hold ends first (End): its save's copy waits, in the list
                continue;
            }
            if (!_seen.Add(h.Attempt)) continue;
            var paid = h.Paid.Where(p => !_given.Contains(p.RequestId)).ToArray();
            if (paid.Length == 0) continue;
            var hold = paid.Length == h.Paid.Count ? h : h with { Paid = paid };
            _holds[h.Attempt] = (mod, hold);
            _back.Add(hold);
            took = true;
        }
        if (json is null) return !took;  // no list to read: written only for what the saved list brought
        var listed = rows?.Select(r => r is null ? default : (r.Attempt, r.Request)).Order();
        var mine = Mine(mod).SelectMany(h => h.Paid.Select(p => (h.Attempt.Value, p.RequestId))).Order();
        return listed is not null && listed.SequenceEqual(mine);
    }

    // the elements of the list and of the saved list, each (attempt, receipt) once: the list's, then the saved list's others
    private static Element?[] Union(Element?[]? list, Element?[]? saved)
    {
        if (saved is null or { Length: 0 }) return list ?? [];
        var have = (list ?? []).OfType<Element>().Select(e => (e.Attempt, e.Request)).ToHashSet();
        return [.. list ?? [], .. saved.Where(e => e is not null && have.Add((e.Attempt, e.Request)))];
    }

    // ---- the record (each element one paid receipt still held, with the hold it belongs to) ----

    private sealed record Element
    {
        [JsonPropertyName("item")] public string Item { get; init; } = "";
        [JsonPropertyName("taken")] public int Taken { get; init; }
        [JsonPropertyName("requested")] public int Requested { get; init; }
        [JsonPropertyName("kind")] public string Kind { get; init; } = "";
        [JsonPropertyName("request")] public Guid Request { get; init; }
        [JsonPropertyName("attempt")] public Guid Attempt { get; init; }
        [JsonPropertyName("steamId")] public ulong SteamId { get; init; }
        [JsonPropertyName("character")] public Guid Character { get; init; }
        [JsonPropertyName("definition")] public string Definition { get; init; } = "";
        [JsonPropertyName("secondsLeft")] public double SecondsLeft { get; init; }
    }

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    private static IEnumerable<Element> Record(TamingHeldRefunds h, double now) => h.Paid.Select(p => new Element
    {
        Item = "0x" + p.Item.Value.ToString("x8"), Taken = p.Taken, Requested = p.Requested, Kind = p.Kind.ToString(), Request = p.RequestId,
        Attempt = h.Attempt.Value, SteamId = h.Owner.SteamId, Character = h.Owner.CharacterId, Definition = h.Definition,
        SecondsLeft = Math.Max(0, h.Until - now),
    });

    // a saved list -> holds of this world session: the time they had left from now; receipts of no ledger of this process
    internal static IReadOnlyList<TamingHeldRefunds> Parse(string json, ulong epoch, double now) => Holds(Rows(json) ?? [], epoch, now);

    // each element on its own: one Kiln.Taming cannot read (not an object, a field of another type) is null and costs only
    // itself; null when the list is no JSON array
    private static Element?[]? Rows(string json)
    {
        if (json.Length == 0) return [];
        JsonElement[] all;
        try { all = JsonSerializer.Deserialize<JsonElement[]>(json) ?? []; }
        catch (JsonException) { return null; }
        return all.Select(e =>
        {
            try { return e.ValueKind == JsonValueKind.Object ? e.Deserialize<Element>(Json) : null; }
            catch (JsonException) { return null; }
        }).ToArray();
    }

    // a hold's time left is at most what a definition may hold (an element with more, or none, is no save's)
    private static IReadOnlyList<TamingHeldRefunds> Holds(Element?[] rows, ulong epoch, double now)
    {
        var holds = new List<TamingHeldRefunds>();
        foreach (var g in rows.OfType<Element>().Where(r => r.Attempt != Guid.Empty && r.Item is ['0', 'x', .. var hex] &&
                     uint.TryParse(hex, System.Globalization.NumberStyles.AllowHexSpecifier, null, out _)).GroupBy(r => r.Attempt))
        {
            var first = g.First();
            var paid = g.Select(r => new CostReceipt(new ItemId(Convert.ToUInt32(r.Item[2..], 16)), r.Requested, r.Taken, true)
            {
                RequestId = r.Request, Kind = Enum.TryParse<CostKind>(r.Kind, out var k) ? k : CostKind.StackTake, WorldEpoch = 0,
            }).ToArray();
            holds.Add(new TamingHeldRefunds
            {
                Attempt = new TameAttemptId(g.Key), Owner = new PlayerRef(first.SteamId, first.Character, EntityRef.None), Definition = first.Definition ?? "",
                WorldEpoch = epoch, Until = now + Math.Clamp(double.IsNaN(first.SecondsLeft) ? 0 : first.SecondsLeft, 0, TamingEngine.MaxHoldRefundsSeconds), Paid = paid,
            });
        }
        return holds;
    }
}
