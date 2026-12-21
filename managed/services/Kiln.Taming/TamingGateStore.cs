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

    // how long a new world session reads the Gate's lists for its restored ones (the load hands them back at a turn after the
    // world loads; nothing Kiln can see says that turn has come: Kiln.Saves gives the records to the Gate's core, which queues them)
    internal const double RestoreWindowSeconds = 120;

    private readonly Dictionary<TameAttemptId, (string Mod, TamingHeldRefunds Hold)> _holds = new();
    // 1.0 review 2 (R2-4): every attempt this process held a refund of (saved, adopted; given back, forfeited or not yet): never
    // adopted from a list again (a save's older list, or a read before the Gate's turn applied Kiln.Taming's own write)
    private readonly HashSet<TameAttemptId> _seen = new();
    private readonly List<TamingHeldRefunds> _back = new();  // adopted by a write's read: for the engine at the next Restore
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
        var mod = ModOf(hold.Definition);
        _seen.Add(hold.Attempt);
        _holds[hold.Attempt] = (mod, hold);
        Flush(mod);
    }

    public void Remove(TameAttemptId attempt)
    {
        if (!_holds.Remove(attempt, out var was)) return;
        Flush(was.Mod);
    }

    public IReadOnlyList<TamingHeldRefunds> Restore(ulong epoch, double now)
    {
        if (Window(epoch, now))
            foreach (var mod in Mods().Distinct(StringComparer.Ordinal))
                if (!Absorb(mod, now)) Put(mod, now);
        if (_back.Count == 0) return [];
        var back = _back.ToArray();
        _back.Clear();
        return back;
    }

    // a mod's list as the Gate keeps it (the whole list each time; an empty list clears it). While the window runs the list is
    // read first, so a saved one that landed is adopted and kept: a write is never held back, and never loses a saved hold
    private void Flush(string mod)
    {
        var now = Now();
        if (Window(Epoch?.Invoke() ?? _epoch, now)) Absorb(mod, now);
        Put(mod, now);
    }

    private void Put(string mod, double now)
    {
        var mine = _holds.Values.Where(v => v.Mod == mod).SelectMany(v => Record(v.Hold, now)).ToArray();  // one element per receipt
        Write(mod, mine.Length == 0 ? """{"clear":true}""" : JsonSerializer.Serialize(new { set = mine }, Json));
    }

    // the session's window for the Gate's restored lists, from the first call that sees the session (0, no world: none)
    private bool Window(ulong epoch, double now)
    {
        if (epoch == 0) return false;
        if (epoch != _epoch)
        {
            _epoch = epoch;
            _since = now;
        }
        return now - _since <= RestoreWindowSeconds;
    }

    // The mod's list now. An element of an attempt this process never held, of a definition of this mod, is the world's save
    // (adopted). Nothing else is: an attempt held before, another mod's definition, an element Kiln.Taming does not write.
    // False: the list is not the mod's holds (the save's list replaced Kiln.Taming's own as it landed, or another writer
    // changed it): written again.
    private bool Absorb(string mod, double now)
    {
        string? json;
        try { json = Read(mod); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { return true; }
        if (json is null) return true;  // the Gate has none to give
        var rows = Rows(json);
        foreach (var h in Holds(rows ?? [], _epoch, now))
            if (ModOf(h.Definition) == mod && _seen.Add(h.Attempt))
            {
                _holds[h.Attempt] = (mod, h);
                _back.Add(h);
            }
        var listed = rows?.Select(r => r is null ? default : (r.Attempt, r.Request)).Order();
        var mine = _holds.Values.Where(v => v.Mod == mod).SelectMany(v => v.Hold.Paid.Select(p => (v.Hold.Attempt.Value, p.RequestId))).Order();
        return listed is not null && listed.SequenceEqual(mine);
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

    private static Element?[]? Rows(string json)
    {
        try { return json.Length == 0 ? [] : JsonSerializer.Deserialize<Element?[]>(json, Json) ?? []; }
        catch (JsonException) { return null; }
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
