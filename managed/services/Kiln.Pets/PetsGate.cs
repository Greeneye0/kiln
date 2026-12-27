// SPDX-License-Identifier: MIT
// The Gate's petState (lane G7, docs/kiln/services/gate.md): kiln.pets (native) serves the kind; Kiln.Pets owns the records,
// so it publishes each pet's state there when it changes (state_publish: summoned, order, downed, level, health) and counts
// each request it takes for a mod (state_noted: summon, dismiss, command, revive, release). kiln.pets never calls managed
// code; nothing here changes what Kiln.Pets does. A runtime without the Gate's tail of kiln.pets: no-ops.
// Since 1.0 the same five are Gate requests too (petState.summon ... release): kiln.pets checks one at its turn and holds it
// PENDING; Kiln.Pets takes it at its tick (state_take, Serve), runs it as the request a mod makes through Pets (Summon,
// Dismiss, Command, Revive, Release: the same checks, payload and retained request ids), for the pet's owner in game, and
// answers it once when its task settles (state_answer). A Gate request is the Gate's record, never also noted.
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Kiln;

internal static unsafe class PetsGate
{
    // the action of a request kind in petState's schema (null: not one of its actions)
    internal static string? ActionOf(PetRoster.Kind kind) => kind switch
    {
        PetRoster.Kind.Summon or PetRoster.Kind.LoginSummon or PetRoster.Kind.SummonInto => "summon",
        PetRoster.Kind.Dismiss => "dismiss",
        PetRoster.Kind.Command => "command",
        PetRoster.Kind.Revive => "revive",
        PetRoster.Kind.Release or PetRoster.Kind.SetFree => "release",
        _ => null,
    };

    /// <summary>One pet's state as petState publishes it (Kiln names: order 0 follow, 1 stay, 2 attack).</summary>
    internal static string Document(PetSnapshot p)
    {
        if (p.Life == PetLife.Released) return JsonSerializer.Serialize(new { gone = new[] { p.Id.Value.ToString("D") } });
        return JsonSerializer.Serialize(new
        {
            pets = new[]
            {
                new
                {
                    id = p.Id.Value.ToString("D"), summoned = p.WantsSummoned, order = (int)p.RequestedOrder, downed = p.Life == PetLife.Downed,
                    level = p.Level, health = p.Health, healthMax = p.HealthMax,
                },
            },
        });
    }

    /// <summary>Kiln.Taming's attempt row (petState[pet:&lt;attempt&gt;].taming.progress and .steps): its steps done and needed
    /// while it runs; an attempt that ended (tamed, canceled, expired, failed) leaves the Gate's rows.</summary>
    internal static string AttemptDocument(Guid attempt, int progress, int steps, bool ended) => ended
        ? JsonSerializer.Serialize(new { gone = new[] { attempt.ToString("D") } })
        : JsonSerializer.Serialize(new { attempts = new[] { new { id = attempt.ToString("D"), progress = Math.Clamp(progress, 0, 255), steps = Math.Clamp(steps, 0, 255) } } });

    internal static void Attempt(Guid attempt, int progress, int steps, bool ended)
    {
        if (attempt == Guid.Empty) return;
        if (PetsRuntime.Roster is { InWorld: true } roster)
        {
            if (ended) roster.GateAttempts.Remove(attempt);
            else roster.GateAttempts.Add(attempt);
        }
        Publish(AttemptDocument(attempt, progress, steps, ended));
    }

    private static void Publish(string document)
    {
        var t = PetsNative.TGate;
        if (t == null) return;
        var bytes = Encoding.UTF8.GetBytes(document);
        fixed (byte* b = bytes)
            t->StatePublish(0, new NativeStr { Ptr = b, Len = (nuint)bytes.Length });
    }

    /// <summary>A pet changed (the roster's Changes): its state goes to kiln.pets' petState.</summary>
    internal static void Changed(PetSnapshot p) => Publish(Document(p));

    /// <summary>A request a mod made (the calling mod's owner): counted as its petState action. Kiln's own requests
    /// (outside mod code) are not a mod's: not counted.</summary>
    internal static void Noted(PetRoster.Kind kind, PetId pet, string payload, string source)
    {
        var t = PetsNative.TGate;
        var owner = Services.CallerOwner;
        if (t == null || owner == 0 || pet.Value == Guid.Empty || ActionOf(kind) is not { } action) return;
        var id = Encoding.UTF8.GetBytes(pet.Value.ToString("D"));
        var act = Encoding.UTF8.GetBytes(action);
        var args = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { request = new { payload } }));
        var src = Encoding.UTF8.GetBytes(source);
        fixed (byte* pi = id, pa = act, pr = args, ps = src)
            t->StateNoted(owner, new NativeStr { Ptr = pi, Len = (nuint)id.Length }, new NativeStr { Ptr = pa, Len = (nuint)act.Length },
                new NativeStr { Ptr = pr, Len = (nuint)args.Length }, default, new NativeStr { Ptr = ps, Len = (nuint)src.Length });
    }

    // ---- Gate requests (since 1.0) ----

    // pet_state.h: the two little-endian words of the GUID, with 0 reserved for no key.
    internal static ulong Fold(Guid id)
    {
        var words = PetsNative.Id(id);
        var key = words.Lo ^ unchecked(words.Hi * 0x9E3779B97F4A7C15UL);
        return key == 0 ? 1 : key;
    }

    // Called on the server tick only for a pet key. Read the loaded roster without opening anyone's save.
    internal static GatePetTarget? Target(string key, string? args)
    {
        if (!Backend.Current.IsTickThread || PetsRuntime.Roster is not { InWorld: true } roster ||
            roster.World.WorldEpoch == 0 || !key.StartsWith("pet:", StringComparison.Ordinal)) return null;
        var text = key.AsSpan(4);
        if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var word) || word == 0 || text.Length > 20)
        {
            if (text.Length != 36 || !Guid.TryParseExact(text, "D", out var id) || id == Guid.Empty) return null;
            word = Fold(id);
        }

        Guid named = default, requestId = default;
        if (args is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(args);
                var obj = doc.RootElement;
                if (obj.ValueKind != JsonValueKind.Object) return null;
                if (obj.TryGetProperty("request", out var request) && request.ValueKind != JsonValueKind.Null)
                {
                    if (request.ValueKind != JsonValueKind.Object) return null;
                    if (request.TryGetProperty("pet", out var pet) &&
                        (pet.ValueKind != JsonValueKind.String || !pet.TryGetGuid(out named) || named == Guid.Empty || Fold(named) != word))
                        return null;
                    if (request.TryGetProperty("requestId", out var id) &&
                        (id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out requestId) || requestId == Guid.Empty))
                        return null;
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
        }

        PetRecord? match = null;
        var count = 0;
        foreach (var pet in roster.AllStates)
        {
            if (pet.Life == PetLife.Released || Fold(pet.Id.Value) != word) continue;
            count++;
            if (named == Guid.Empty || named == pet.Id.Value) match = pet;
        }
        var unique = count == 1 && !roster.GateAttempts.Any(id => Fold(id) == word);
        if (match is not null && !match.Owner.IsNone && !match.Owner.IsAccountOnly && (unique || named != Guid.Empty))
            return new(match.Id.Value, match.Owner.Text, roster.World.WorldEpoch, unique);

        // A release can be retried by full id even after its tombstone is gone. It no longer targets a live pet.
        if (named != Guid.Empty && requestId != Guid.Empty && roster.RetainedOwner(new PetId(named), requestId) is { } owner)
            return new(named, owner.Text, roster.World.WorldEpoch, false);
        return null;
    }

    /// <summary>A taken Gate request's answer: its ticket, the Gate's outcome (applied, refused, dropped), the receipt (a JSON
    /// object) and the reason (a gate: token first; empty when applied).</summary>
    internal readonly record struct GateAnswer(ulong Ticket, uint Outcome, string Receipt, string Reason);

    /// <summary>The ticket of the Gate request being submitted (tick thread, from Run to PetRoster.Submit): that request is the
    /// Gate's record, so Submit does not also note it.</summary>
    [ThreadStatic] internal static ulong Asking;

    private static readonly ConcurrentQueue<GateAnswer> Answers = new();
    private static byte[] _taken = new byte[16 * 1024];
    private const int MaxTakes = 8;  // takes per tick (each as many requests as fit)

    /// <summary>The pets tick (tick thread): sends the settled answers, then takes the waiting Gate requests and runs each.
    /// A runtime without 1.0's tail of kiln.pets: nothing.</summary>
    internal static void Serve(PetRoster roster)
    {
        var t = PetsNative.TRequests;
        if (t == null) return;
        Flush(t);
        if (!roster.InWorld) return;  // a new world's requests wait for the roster's step into it (this tick)
        for (var i = 0; i < MaxTakes; i++)
        {
            nuint len = 0;
            int rc;
            fixed (byte* b = _taken) rc = t->StateTake(0, b, (nuint)_taken.Length, &len);
            if (rc == PetsNative.BufferTooSmall && len > 0 && len < 64u << 20)
            {
                _taken = new byte[(int)len + 1];
                continue;
            }
            if (rc != PetsNative.Ok || len == 0) break;
            List<Task<GateAnswer>> run;
            try
            {
                using var doc = JsonDocument.Parse(_taken.AsMemory(0, (int)len));
                run = RunAll(roster, doc.RootElement);
            }
            catch (JsonException) { break; }  // never written by kiln.pets: what was handed out waits for the Gate's timeout
            foreach (var task in run) _ = task.ContinueWith(x => Answers.Enqueue(x.Result), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        }
        Flush(t);
    }

    private static void Flush(PetsNative.TableGateRequests* t)
    {
        while (Answers.TryDequeue(out var a))
        {
            if (a.Ticket == 0) continue;
            var receipt = Encoding.UTF8.GetBytes(a.Receipt);
            var reason = Encoding.UTF8.GetBytes(a.Reason);
            fixed (byte* pr = receipt, pw = reason)
                t->StateAnswer(0, a.Ticket, a.Outcome, new NativeStr { Ptr = pr, Len = (nuint)receipt.Length }, new NativeStr { Ptr = pw, Len = (nuint)reason.Length });
        }
    }

    /// <summary>The requests of one take (state_take's JSON array), each run; their tasks give the answers. Tick thread.</summary>
    internal static List<Task<GateAnswer>> RunAll(PetRoster roster, JsonElement taken)
    {
        var all = new List<Task<GateAnswer>>();
        if (taken.ValueKind != JsonValueKind.Array) return all;
        foreach (var e in taken.EnumerateArray()) all.Add(Run(roster, e));
        return all;
    }

    /// <summary>One taken request ({"ticket", "action", "owner", "pet", "request": {...}}, as kiln.pets checked it at its
    /// turn) run as the Pets request it names, for the pet's owner in game. The task gives its answer once the request
    /// settles (a revive: when its channel ends). Tick thread.</summary>
    internal static Task<GateAnswer> Run(PetRoster roster, JsonElement e, Func<ulong, GatePetTarget?>? acceptedPet = null)
    {
        if (e.ValueKind != JsonValueKind.Object || !ulong.TryParse(Text(e, "ticket"), NumberStyles.None, CultureInfo.InvariantCulture, out var ticket) || ticket == 0)
            return Task.FromResult(new GateAnswer(0, PetsNative.GateRefused, "", ""));  // no ticket: nothing to answer
        var action = Text(e, "action");
        if (!Guid.TryParse(Text(e, "pet"), out var g) || g == Guid.Empty) return Refused(ticket, "gate:range: the request names no pet");
        var req = e.TryGetProperty("request", out var r) && r.ValueKind == JsonValueKind.Object ? r : default;
        var requestId = Guid.TryParse(Text(req, "requestId"), out var id) && id != Guid.Empty ? id : Guid.NewGuid();
        var expected = ulong.TryParse(Text(req, "expectedStateRevision"), NumberStyles.None, CultureInfo.InvariantCulture, out var x) ? x : 0;
        var pet = new PetId(g);
        var request = new PetRequest(requestId, expected);
        bool repeat;
        Task<PetResult>? task;
        Asking = ticket;
        try
        {
            // the pet's record and its owner now: the request is that owner's, as a direct request names them. A released pet
            // whose record a save already dropped: the owner of the retained request asked again (its first answer)
            if ((roster.Get(pet)?.Owner ?? roster.RetainedOwner(pet, requestId)) is not { } key)
                return Refused(ticket, $"gate:no_key: Kiln.Pets has no pet {g:D} in this world");
            if (e.TryGetProperty("client", out var client) && client.ValueKind == JsonValueKind.True)
            {
                // The server ticket, never the client's request id, carries the decision through the Gate turn.
                var target = acceptedPet is null ? GateNet.Server?.AcceptedPet(ticket) : acceptedPet(ticket);
                if (target is null || !roster.InWorld || target.World != roster.World.WorldEpoch || target.Pet != g || target.Owner != key.Text)
                    return Refused(ticket, "gate:stale_key: the accepted pet, owner or world is no longer current");
            }
            if (roster.World.OnlineOwner(key) is not { } owner) return Refused(ticket, "gate:refused: OwnerOffline: the pet's owner is not in game");
            var who = new PlayerRef(owner.Key.Account, owner.Key.Id, owner.Entity);
            repeat = roster.Retains(owner.Key, requestId);
            task = action switch
            {
                "summon" => Pets.Summon(who, pet, request),
                "dismiss" => Pets.Dismiss(who, pet, request),
                "command" => Pets.Command(who, pet, OrderOf(Text(req, "order")), TargetOf(Text(req, "target")), request),
                "revive" => Pets.Revive(who, pet, request),
                "release" => Pets.Release(who, pet, request),
                _ => null,
            };
        }
        catch (KilnUnavailableException u) { return Refused(ticket, "gate:unavailable: " + u.Message); }
        catch (ArgumentException a) { return Refused(ticket, "gate:range: " + a.Message); }
        catch (InvalidOperationException o) { return Refused(ticket, "gate:unavailable: " + o.Message); }
        // any other fault came before Submit queued the request (it throws nothing after that): nothing was done. The fault is
        // this request's answer, so the others of its batch still run and none waits for the Gate's timeout
        catch (Exception f) { return Refused(ticket, $"gate:refused: Kiln.Pets could not take the request ({f.GetType().Name}: {f.Message})"); }
        finally { Asking = 0; }
        if (task is null) return Refused(ticket, $"gate:unmapped: \"{action}\" is not one of petState's actions");
        return task.ContinueWith(t => AnswerOf(ticket, pet, repeat, t), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // a settled request's answer: Ok applied; the world ended first dropped (its session went, as the Gate's other kinds);
    // any other refusal refused with the request's own reason. The receipt carries the costs taken, also on a refusal.
    private static GateAnswer AnswerOf(ulong ticket, PetId pet, bool repeat, Task<PetResult> t)
    {
        if (!t.IsCompletedSuccessfully)
            return new(ticket, PetsNative.GateRefused, "", $"gate:refused: Kiln.Pets did not finish the request ({t.Exception?.InnerException?.GetType().Name ?? "canceled"})");
        var r = t.Result;
        // a request id used for another request: that refusal is this request's own answer, not the first one's
        var receipt = ReceiptOf(r, pet, repeat && r.Refusal != PetRefusal.RequestConflict);
        if (r.Ok) return new(ticket, PetsNative.GateApplied, receipt, "");
        var why = string.IsNullOrEmpty(r.Reason) ? "Refused" : r.Reason;
        return why.StartsWith("WorldEnded", StringComparison.Ordinal)
            ? new(ticket, PetsNative.GateDropped, receipt, "gate:stale_key: " + why)
            : new(ticket, PetsNative.GateRefused, receipt, "gate:refused: " + why);
    }

    // Names are petState's (its order field, a command's request): "stay", "recoveryAnchor". A cost's state is "committed" or
    // "uncertain" (whether it was taken is not known: neither paid nor free, CostReceipt); a refused cost is not in Costs
    internal static string ReceiptOf(PetResult r, PetId pet, bool repeat)
    {
        var o = new Dictionary<string, object?>
        {
            ["requestId"] = r.RequestId.ToString("D"),
            ["pet"] = pet.Value.ToString("D"),
            ["result"] = r.Ok ? "Ok" : r.Refusal.ToString(),
        };
        if (r.Pet is { } p)
        {
            o["stateRevision"] = p.StateRevision;
            o["life"] = Word(p.Life);
            o["presence"] = Word(p.Presence);
            o["summoned"] = p.WantsSummoned;
            o["order"] = Word(p.RequestedOrder);
        }
        if (repeat) o["repeat"] = true;  // the request id named a request Kiln.Pets already had: its answer, nothing done again
        if (r.Costs.Count > 0)
            o["costs"] = r.Costs.Select(c => new { item = c.Item.Value, requested = c.Requested, taken = c.Taken, state = Word(c.State) }).ToArray();
        return JsonSerializer.Serialize(o);
    }

    private static string Word<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static Task<GateAnswer> Refused(ulong ticket, string why) => Task.FromResult(new GateAnswer(ticket, PetsNative.GateRefused, "", why));

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // kiln.pets checked these at the turn: "follow", "stay" or "attack"; "e:<id>" or "e:<id>.<serial>"
    private static PetOrder OrderOf(string? order) => order switch
    {
        "follow" => PetOrder.Follow,
        "stay" => PetOrder.Stay,
        "attack" => PetOrder.Attack,
        _ => (PetOrder)(-1),  // not an order: Pets.Command refuses it (ArgumentException)
    };

    private static EntityRef TargetOf(string? target)
    {
        if (target is null || !target.StartsWith("e:", StringComparison.Ordinal)) return EntityRef.None;
        var rest = target.AsSpan(2);
        var dot = rest.IndexOf('.');
        if (!uint.TryParse(dot < 0 ? rest : rest[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0) return EntityRef.None;
        if (dot >= 0 && ulong.TryParse(rest[(dot + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var serial) && serial != 0)
            return new EntityRef(new EntityId(id), serial);
        return PetCommandHost.TargetOf(new EntityId(id));  // no serial: the entity's own now, as a player's command
    }
}
