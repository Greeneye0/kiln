// SPDX-License-Identifier: MIT
// The Gate's petState (lane G7): what Kiln.Pets publishes to kiln.pets for each pet (summoned, order, downed, level, health),
// a released pet as gone, and which requests are counted as petState's actions. Since 1.0: a Gate request kiln.pets hands
// out (state_take) runs as the owner's Pets request and settles into one answer (state_answer), never also noted.
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Kiln;
using Xunit;

namespace Kiln.PetsTests;

public sealed class PetsGateTests
{
    private static PetSnapshot Pet(PetLife life = PetLife.Ready) => new()
    {
        Id = new PetId(new Guid("0f8e1c2a-3b4d-4e5f-8a9b-0c1d2e3f4a5b")), Definition = "kennel:hound", Life = life, WantsSummoned = true,
        RequestedOrder = PetOrder.Stay, Level = 7, Health = 90, HealthMax = 120,
    };

    [Fact]
    public void A_pet_is_published_with_its_state()
    {
        using var j = JsonDocument.Parse(PetsGate.Document(Pet()));
        var p = Assert.Single(j.RootElement.GetProperty("pets").EnumerateArray().ToArray());
        Assert.Equal("0f8e1c2a-3b4d-4e5f-8a9b-0c1d2e3f4a5b", p.GetProperty("id").GetString());
        Assert.True(p.GetProperty("summoned").GetBoolean());
        Assert.Equal(1, p.GetProperty("order").GetInt32());  // stay
        Assert.False(p.GetProperty("downed").GetBoolean());
        Assert.Equal((7, 90, 120), (p.GetProperty("level").GetInt32(), p.GetProperty("health").GetInt32(), p.GetProperty("healthMax").GetInt32()));
        using var d = JsonDocument.Parse(PetsGate.Document(Pet(PetLife.Downed)));
        Assert.True(d.RootElement.GetProperty("pets")[0].GetProperty("downed").GetBoolean());
    }

    [Fact]
    public void A_released_pet_is_gone_and_requests_map_to_actions()
    {
        using var j = JsonDocument.Parse(PetsGate.Document(Pet(PetLife.Released)));
        Assert.Equal("0f8e1c2a-3b4d-4e5f-8a9b-0c1d2e3f4a5b", j.RootElement.GetProperty("gone")[0].GetString());
        Assert.Equal("summon", PetsGate.ActionOf(PetRoster.Kind.Summon));
        Assert.Equal("summon", PetsGate.ActionOf(PetRoster.Kind.LoginSummon));
        Assert.Equal("command", PetsGate.ActionOf(PetRoster.Kind.Command));
        Assert.Null(PetsGate.ActionOf(PetRoster.Kind.Grant));  // not one of petState's actions
    }

    [Fact]
    public void A_tame_attempt_is_published_with_its_steps_and_leaves_when_it_ends()
    {
        var id = new Guid("6f0e2c1a-0000-4000-8000-0000000000a1");
        using var j = JsonDocument.Parse(PetsGate.AttemptDocument(id, 1, 3, ended: false));
        var a = Assert.Single(j.RootElement.GetProperty("attempts").EnumerateArray().ToArray());
        Assert.Equal((id.ToString("D"), 1, 3), (a.GetProperty("id").GetString(), a.GetProperty("progress").GetInt32(), a.GetProperty("steps").GetInt32()));
        using var big = JsonDocument.Parse(PetsGate.AttemptDocument(id, 300, 999, ended: false));
        Assert.Equal(255, big.RootElement.GetProperty("attempts")[0].GetProperty("steps").GetInt32());  // the field's range
        using var gone = JsonDocument.Parse(PetsGate.AttemptDocument(id, 3, 3, ended: true));
        Assert.Equal(id.ToString("D"), gone.RootElement.GetProperty("gone")[0].GetString());
    }
}

/// <summary>petState's actions asked through the Gate (since 1.0): what Kiln.Pets does with a request kiln.pets handed out
/// (PetsGate.Run, the pets tick's Serve without the native take), on a roster of the test's.</summary>
public sealed class PetsGateRequestTests : IDisposable
{
    private sealed class TestBackend : IKilnBackend
    {
        public bool Tick = true;
        public nint Pets;  // kiln.pets' table (0: not here)
        public string Version => "test";
        public bool IsTickThread => Tick;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => name == PetsNative.Service ? Pets : 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private readonly IKilnBackend _was = Backend.Current;
    private readonly TestBackend _backend = new();
    private readonly FakeWorld _world = new();
    private readonly FakeStore _store = new();
    private readonly FakeCosts _costs = new();
    private readonly PetRoster _roster;
    private readonly CharacterKey _a = new(0xA, new Guid("aaaaaaaa-0000-0000-0000-00000000000a"));

    public PetsGateRequestTests()
    {
        Backend.Current = _backend;
        PetsRuntime.ResetForTests();
        PetCreatures.ResetForTests();
        PetCreatures.Source = new FakeCreatures();
        PetsRuntime.TestRows = true;
        Pets.DefineAs(new PetDefinition
        {
            Id = "mod-a:wolf", Creature = "game:enemy_wildbeast_wolf",
            Revive = new PetRevivePolicy { ChannelSeconds = 1, Cost = new PetCostDefinition(new ItemId(77), 3) },
        }, "mod-a");
        PetsRuntime.DrainEventsForTests(out _);
        _roster = PetsRuntime.UseForTests(_world, _store);
        _roster.Post = _ => { };
        _roster.Costs = _costs;
    }

    public void Dispose()
    {
        NativeTable(0);
        PetsRuntime.StopForTests();
        PetsRuntime.TestRows = false;
        PetsRuntime.ResetForTests();
        PetCreatures.ResetForTests();
        Backend.Current = _was;
    }

    private PlayerRef Join(CharacterKey key) => new(key.Account, key.Id, _world.Join(key).Entity);

    private void Step()
    {
        FindTaken();
        _roster.Step();
        _world.Step++;
        _world.Now += 1 / 60.0;
        AwaitAnswers();
    }

    // A request settles inside the roster's step, but its answer reaches PetsGate's queue on a pool thread (Op.Source continues
    // asynchronously). On a loaded machine that came after the test's next ticks, or after the test: then the next test's table
    // got it. So a step ends once every request it settled has its answer in that queue: a test counts ticks, not the pool's delay.
    private static readonly ConcurrentQueue<PetsGate.GateAnswer> Queued =
        (ConcurrentQueue<PetsGate.GateAnswer>)typeof(PetsGate).GetField("Answers", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
    private readonly List<(ulong Ticket, PetRoster.Op? Op)> _taken = [];  // handed out, its answer not seen yet

    // the batches Take handed out since the last step, each request with the roster's op for it (null: refused at once)
    private void FindTaken()
    {
        foreach (var batch in HandedOut)
        {
            using var doc = JsonDocument.Parse(batch);
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var ticket = ulong.Parse(e.GetProperty("ticket").GetString()!);
                var op = Ops().FirstOrDefault(o => o.GateTicket == ticket);
                if (op is null && e.GetProperty("request").TryGetProperty("requestId", out var id)) op = Retained(Guid.Parse(id.GetString()!));
                _taken.Add((ticket, op));
            }
        }
        HandedOut.Clear();
    }

    private void AwaitAnswers()
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        foreach (var (ticket, op) in _taken.ToArray())
        {
            if (op is { Source.Task.IsCompleted: false }) continue;
            while (!Queued.Any(a => a.Ticket == ticket) && !Answered.Any(a => a.Ticket == ticket))
            {
                Assert.True(DateTime.UtcNow < until, $"request {ticket} settled and its answer never came");
                Thread.Sleep(1);
            }
            _taken.Remove((ticket, op));
        }
    }

    private T Settle<T>(Task<T> t)
    {
        // a request settles at the roster's step; its answer continues asynchronously after it
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!t.IsCompleted && DateTime.UtcNow < until)
        {
            Step();
            if (!t.IsCompleted) Thread.Sleep(1);
        }
        Assert.True(t.IsCompleted, "the request did not settle");
        return t.Result;
    }

    private PetId Granted(PlayerRef owner) => Settle(Pets.Grant(owner, "mod-a:wolf", PetRequest.New())).Pet!.Id;

    // one entry of state_take's array, as kiln.pets writes it
    private static JsonElement Taken(ulong ticket, string action, PetId pet, object? request = null) =>
        JsonDocument.Parse(JsonSerializer.Serialize(new { ticket = ticket.ToString(), action, owner = "101", pet = pet.Value.ToString("D"), request = request ?? new { } })).RootElement.Clone();

    private PetsGate.GateAnswer Ask(ulong ticket, string action, PetId pet, object? request = null) => Settle(PetsGate.Run(_roster, Taken(ticket, action, pet, request)));

    private IEnumerable<PetRoster.Op> Ops() =>
        ((System.Collections.IDictionary)typeof(PetRoster).GetField("_retained", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_roster)!)
        .Values.Cast<PetRoster.Op>();

    private PetRoster.Op? Retained(Guid requestId) => Ops().FirstOrDefault(o => o.OperationId == requestId);

    [Fact]
    public void The_network_asks_for_the_pet_the_action_names()
    {
        var pet = Granted(Join(_a));
        var key = $"pet:{PetsGate.Fold(pet.Value)}";
        static string Args(Guid g) => JsonSerializer.Serialize(new { request = new { pet = g } });
        var target = new GatePetTarget(pet.Value, _a.Text, _world.WorldEpoch, true);
        Assert.Equal(target, GateNet.PetOf!(key, null));
        Assert.Equal(target, GateNet.PetOf!($"pet:{pet.Value:D}", Args(pet.Value)));
        Assert.Equal(target, GateNet.PetOf!(key, Args(pet.Value)));
        Assert.Null(GateNet.PetOf!(key, Args(Guid.NewGuid())));
        Assert.Null(GateNet.PetOf!(key, """{"request":{"pet":5}}"""));
        Assert.Null(GateNet.PetOf!(key, """{"request":{"requestId":"\ud800"}}"""));
        Assert.Null(GateNet.PetOf!(key, "{"));
        Assert.Null(GateNet.PetOf!("pet:0", null));
        Assert.Null(GateNet.PetOf!("pet:unknown", null));
        _backend.Tick = false;
        Assert.Null(GateNet.PetOf!(key, null));
        _backend.Tick = true;

        var other = Granted(Join(new CharacterKey(_a.Account, Guid.NewGuid())));
        var record = _roster.State(other)!;
        record.Owner = CharacterKey.None;
        Assert.Null(GateNet.PetOf!($"pet:{other.Value:D}", null));
        // A second id with the same folded key. Only an explicit id selects a pet, and the key stays ambiguous.
        var bytes = pet.Value.ToByteArray();
        var hi = BitConverter.ToUInt64(bytes, 8) ^ 1;
        BitConverter.TryWriteBytes(bytes.AsSpan(8), hi);
        BitConverter.TryWriteBytes(bytes.AsSpan(), PetsGate.Fold(pet.Value) ^ unchecked(hi * 0x9E3779B97F4A7C15UL));
        var clash = new Guid(bytes);
        record.Id = new PetId(clash);
        Assert.Null(GateNet.PetOf!(key, null));
        Assert.Null(GateNet.PetOf!(key, Args(clash)));
        Assert.Equal(target with { Unique = false }, GateNet.PetOf!(key, Args(pet.Value)));
        record.Id = other;
        PetsGate.Attempt(clash, 0, 1, false);
        Assert.Null(GateNet.PetOf!(key, null));
        Assert.Equal(target with { Unique = false }, GateNet.PetOf!(key, Args(pet.Value)));
        PetsGate.Attempt(clash, 1, 1, true);
        Assert.Equal(target, GateNet.PetOf!(key, null));
    }

    [Fact]
    public void A_client_action_runs_only_for_the_accepted_pet_owner_and_world()
    {
        var pet = Granted(Join(_a));
        var other = new CharacterKey(_a.Account, Guid.NewGuid());
        Join(other);
        var target = PetsGate.Target($"pet:{pet.Value:D}", "{}")!;
        var taken = JsonSerializer.SerializeToElement(new { ticket = "11", action = "summon", pet = pet.Value, client = true });
        PetsGate.GateAnswer Run(GatePetTarget? accepted) => Settle(PetsGate.Run(_roster, taken, ticket => ticket == 11 ? accepted : null));
        Assert.StartsWith("gate:stale_key", Run(null).Reason);
        Assert.StartsWith("gate:stale_key", Run(target with { Pet = Guid.NewGuid() }).Reason);
        Assert.StartsWith("gate:stale_key", Run(target with { World = target.World + 1 }).Reason);
        _roster.State(pet)!.Owner = other;
        Assert.StartsWith("gate:stale_key", Run(target).Reason);
        Assert.Empty(_world.Bodies);
        _roster.State(pet)!.Owner = _a;
        Assert.Equal(PetsNative.GateApplied, Run(target).Outcome);
        _world.WorldEpoch++;
        Assert.Null(PetsGate.Target($"pet:{pet.Value:D}", null));
        Assert.StartsWith("gate:stale_key", Run(target).Reason);
    }

    [Fact]
    public void A_gate_summon_runs_as_the_owners_summon_and_is_the_gates_record_not_a_noted_one()
    {
        var owner = Join(_a);
        var pet = Granted(owner);
        var id = Guid.NewGuid();
        var a = Ask(11, "summon", pet, new { requestId = id.ToString("D") });
        Assert.Equal((11ul, PetsNative.GateApplied, ""), (a.Ticket, a.Outcome, a.Reason));
        Assert.Equal(PetPresence.Live, _roster.Get(pet)!.Presence);
        using var receipt = JsonDocument.Parse(a.Receipt);
        Assert.Equal(id.ToString("D"), receipt.RootElement.GetProperty("requestId").GetString());
        Assert.Equal(pet.Value.ToString("D"), receipt.RootElement.GetProperty("pet").GetString());
        Assert.Equal("live", receipt.RootElement.GetProperty("presence").GetString());
        Assert.Equal(_roster.Get(pet)!.StateRevision, receipt.RootElement.GetProperty("stateRevision").GetUInt64());
        Assert.False(receipt.RootElement.TryGetProperty("repeat", out _));
        Assert.Equal(11ul, Retained(id)!.GateTicket);   // the Gate's request: Submit did not note it
        Assert.Equal(0ul, PetsGate.Asking);
        Assert.Single(_world.Bodies);                   // one summon, one body
        // the direct call is unchanged: no Gate ticket, so it is noted as before
        var direct = PetRequest.New();
        Assert.True(Settle(Pets.Dismiss(owner, pet, direct)).Ok);
        Assert.Equal(0ul, Retained(direct.RequestId)!.GateTicket);
    }

    [Fact]
    public void A_request_id_asked_again_gives_the_first_answer_and_acts_once()
    {
        var owner = Join(_a);
        var pet = Granted(owner);
        var id = Guid.NewGuid();
        var first = Ask(11, "summon", pet, new { requestId = id.ToString("D") });
        var bodies = _world.Bodies.Count;
        var again = Ask(12, "summon", pet, new { requestId = id.ToString("D") });
        Assert.Equal((PetsNative.GateApplied, PetsNative.GateApplied), (first.Outcome, again.Outcome));
        Assert.Equal(12ul, again.Ticket);
        Assert.True(JsonDocument.Parse(again.Receipt).RootElement.GetProperty("repeat").GetBoolean());
        Assert.Equal(bodies, _world.Bodies.Count);  // nothing done again
        // the same id from the mod's direct call is the same request too; for another action it conflicts
        Assert.True(Settle(Pets.Summon(owner, pet, new PetRequest(id))).Ok);
        Assert.Equal(bodies, _world.Bodies.Count);
        var conflict = Ask(13, "dismiss", pet, new { requestId = id.ToString("D") });
        Assert.Equal(PetsNative.GateRefused, conflict.Outcome);
        Assert.StartsWith("gate:refused: RequestConflict", conflict.Reason);
        Assert.Equal(PetPresence.Live, _roster.Get(pet)!.Presence);
    }

    private const ulong Incarnation41 = 0x4000_0007_0000_0029, Incarnation42 = 0x4000_0007_0000_002A, Spawned = 0x3000_0000_0000_004D;

    // 1.0 review (v1-entityref-alive R2): a creature the save loaded carries kiln.world's incarnation as its EntityRef serial;
    // a capture while kiln.world has no answer (its ledger busy through every try, or it forgot the id) carries none, and a
    // Gate command's "e:<id>" target is captured again at each try (GateKey.Of keys such a ref by its id). A request resent
    // under its id with the entity captured again is the same request then (EntityRef's same-entity rule,
    // IdentitySources.SameSerial): its first answer, nothing done twice. Before, the resend was RequestConflict. Another
    // incarnation, or a spawn stamp against none, is another entity: RequestConflict. The payload the Gate notes is as before.
    [Theory]
    [InlineData(Incarnation41, 0UL, true)]
    [InlineData(0UL, Incarnation41, true)]
    [InlineData(Incarnation41, Incarnation42, false)]
    [InlineData(Spawned, 0UL, false)]
    public void A_command_resent_with_its_target_captured_again_is_the_same_request_while_kiln_world_has_no_answer(ulong first, ulong again, bool same)
    {
        var owner = Join(_a);
        var pet = Granted(owner);
        var request = PetRequest.New();
        var target = new EntityId(900);
        var a = Pets.Command(owner, pet, PetOrder.Attack, new EntityRef(target, first), request);
        Assert.Equal($"Command|{pet}|0|Attack|900:{first}", Retained(request.RequestId)!.Payload);
        var b = Pets.Command(owner, pet, PetOrder.Attack, new EntityRef(target, again), request);
        if (same) Assert.Same(a, b);
        else Assert.StartsWith("RequestConflict", Settle(b).Reason);
        Settle(a);
        // the same id for another order, or another target id, stays another request
        Assert.StartsWith("RequestConflict", Settle(Pets.Command(owner, pet, PetOrder.Stay, EntityRef.None, request)).Reason);
        Assert.StartsWith("RequestConflict", Settle(Pets.Command(owner, pet, PetOrder.Attack, new EntityRef(new EntityId(901), first), request)).Reason);
    }

    [Theory]
    [InlineData(Incarnation41, 0UL, true)]
    [InlineData(0UL, Incarnation41, true)]
    [InlineData(Incarnation41, Incarnation42, false)]
    [InlineData(Spawned, 0UL, false)]
    public void An_adoption_resent_with_its_creature_captured_again_is_the_same_request_while_kiln_world_has_no_answer(ulong first, ulong again, bool same)
    {
        var owner = Join(_a);
        var request = PetRequest.New();
        var creature = new EntityId(902);
        var a = Pets.Adopt(owner, "mod-a:wolf", new EntityRef(creature, first), request);
        Assert.Equal($"adopt|mod-a:wolf|902:{first}|True|True|True", Retained(request.RequestId)!.Payload);
        var b = Pets.Adopt(owner, "mod-a:wolf", new EntityRef(creature, again), request);
        if (same) Assert.Same(a, b);
        else Assert.StartsWith("RequestConflict", Settle(b).Reason);
        Settle(a);
    }

    [Fact]
    public void An_unknown_pet_an_owner_out_of_game_and_a_stale_revision_are_refused_and_nothing_changes()
    {
        var owner = Join(_a);
        var pet = Granted(owner);
        var before = _roster.Get(pet)!;
        var none = Ask(11, "summon", new PetId(Guid.NewGuid()));
        Assert.Equal(PetsNative.GateRefused, none.Outcome);
        Assert.StartsWith("gate:no_key", none.Reason);
        var stale = Ask(12, "summon", pet, new { expectedStateRevision = (before.StateRevision + 5).ToString() });
        Assert.Equal(PetsNative.GateRefused, stale.Outcome);
        Assert.StartsWith("gate:refused: StaleRevision", stale.Reason);
        _world.Leave(_a);
        var offline = Ask(13, "summon", pet);
        Assert.Equal(PetsNative.GateRefused, offline.Outcome);
        Assert.StartsWith("gate:refused: OwnerOffline", offline.Reason);
        Assert.Equal((before.Presence, before.StateRevision), (_roster.Get(pet)!.Presence, _roster.Get(pet)!.StateRevision));
        Assert.Empty(_world.Bodies);
    }

    [Fact]
    public void The_world_ending_before_the_request_runs_drops_it()
    {
        var owner = Join(_a);
        var pet = Granted(owner);
        var task = PetsGate.Run(_roster, Taken(11, "summon", pet));
        _world.WorldEpoch++;
        var a = Settle(task);
        Assert.Equal(PetsNative.GateDropped, a.Outcome);
        Assert.StartsWith("gate:stale_key: WorldEnded", a.Reason);
        Assert.Empty(_world.Bodies);
    }

    [Fact]
    public void A_command_and_a_release_carry_their_members_and_a_refused_revive_takes_no_cost()
    {
        var owner = Join(_a);
        var pet = Granted(owner);
        Assert.Equal(PetsNative.GateApplied, Ask(11, "summon", pet).Outcome);
        var stay = Ask(12, "command", pet, new { order = "stay" });
        Assert.Equal(PetsNative.GateApplied, stay.Outcome);
        Assert.Equal(PetOrder.Stay, _roster.Get(pet)!.RequestedOrder);
        Assert.Equal("stay", JsonDocument.Parse(stay.Receipt).RootElement.GetProperty("order").GetString());
        var revive = Ask(13, "revive", pet);   // not downed: refused before any cost
        Assert.Equal(PetsNative.GateRefused, revive.Outcome);
        Assert.StartsWith("gate:refused: NotDowned", revive.Reason);
        Assert.Equal((0, 0), (_costs.Quotes, _costs.Commits));
        Assert.False(JsonDocument.Parse(revive.Receipt).RootElement.TryGetProperty("costs", out _));
        var release = Ask(14, "release", pet);
        Assert.Equal(PetsNative.GateApplied, release.Outcome);
        Assert.Equal(PetLife.Released, _roster.Get(pet)!.Life);
    }

    [Fact]
    public void A_malformed_entry_is_refused_or_left_unanswered()
    {
        var owner = Join(_a);
        var pet = Granted(owner);
        Assert.Equal(0ul, Settle(PetsGate.Run(_roster, JsonDocument.Parse("{\"action\":\"summon\"}").RootElement)).Ticket);  // no ticket
        var noPet = Settle(PetsGate.Run(_roster, JsonDocument.Parse("{\"ticket\":\"9\",\"action\":\"summon\",\"pet\":\"x\"}").RootElement));
        Assert.Equal((9ul, PetsNative.GateRefused), (noPet.Ticket, noPet.Outcome));
        Assert.StartsWith("gate:range", noPet.Reason);
        var fly = Ask(10, "fly", pet);
        Assert.StartsWith("gate:unmapped", fly.Reason);
        var all = PetsGate.RunAll(_roster, JsonDocument.Parse("[]").RootElement);
        Assert.Empty(all);
        Assert.Empty(_world.Bodies);
    }

    private PetId Downed(PlayerRef owner)
    {
        var pet = Granted(owner);
        Assert.Equal(PetsNative.GateApplied, Ask(1, "summon", pet).Outcome);
        _world.Bodies[_roster.Get(pet)!.Body.Id.Value].Health = 0;
        Step();
        var down = _roster.Get(pet)!;
        Assert.Equal((PetLife.Downed, PetPresence.RecoveryAnchor), (down.Life, down.Presence));
        _world.Move(_a, down.RecoveryAnchor!.Value);
        return pet;
    }

    // an uncertain debit is neither paid nor free: the receipt says so, never "not committed" with items taken
    [Fact]
    public void A_revives_receipt_tells_a_committed_cost_from_an_uncertain_one()
    {
        var owner = Join(_a);
        var pet = Downed(owner);
        _costs.HeldCommit = new TaskCompletionSource<CostReceipt>();
        _costs.HeldCommit.SetResult(new CostReceipt(new ItemId(77), 3, 3, false) { Uncertain = true, Reason = "a fault in the game's change" });
        var unsure = Ask(11, "revive", pet);
        Assert.Equal(PetsNative.GateRefused, unsure.Outcome);  // the pet stays downed: not revived
        Assert.StartsWith("gate:refused: UncertainCommit", unsure.Reason);
        var cost = Assert.Single(JsonDocument.Parse(unsure.Receipt).RootElement.GetProperty("costs").EnumerateArray().ToArray());
        Assert.Equal((77u, 3, 3, "uncertain"), (cost.GetProperty("item").GetUInt32(), cost.GetProperty("requested").GetInt32(), cost.GetProperty("taken").GetInt32(), cost.GetProperty("state").GetString()));
        Assert.False(cost.TryGetProperty("committed", out _));
        _costs.HeldCommit = null;
        var paid = Ask(12, "revive", pet);
        Assert.Equal(PetsNative.GateApplied, paid.Outcome);
        Assert.Equal("committed", JsonDocument.Parse(paid.Receipt).RootElement.GetProperty("costs")[0].GetProperty("state").GetString());
        Assert.Equal(PetLife.Ready, _roster.Get(pet)!.Life);
    }

    // "repeat" says the answer is the first one's: a conflict is this request's own refusal
    [Fact]
    public void A_conflicting_request_id_is_not_called_a_repeat()
    {
        var owner = Join(_a);
        var pet = Granted(owner);
        var id = Guid.NewGuid();
        Assert.Equal(PetsNative.GateApplied, Ask(11, "summon", pet, new { requestId = id.ToString("D") }).Outcome);
        var conflict = Ask(12, "dismiss", pet, new { requestId = id.ToString("D") });
        Assert.StartsWith("gate:refused: RequestConflict", conflict.Reason);
        Assert.False(JsonDocument.Parse(conflict.Receipt).RootElement.TryGetProperty("repeat", out _));
    }

    // the receipt's words are petState's own (its order field, a command's request): what a mod reads it can ask again
    [Fact]
    public void A_receipts_order_life_and_presence_are_petStates_words()
    {
        var owner = Join(_a);
        var pet = Downed(owner);
        Assert.Equal(PetsNative.GateApplied, Ask(11, "revive", pet).Outcome);
        using var live = JsonDocument.Parse(Ask(12, "command", pet, new { order = "stay" }).Receipt);
        Assert.Equal(("stay", "ready", "live"), (live.RootElement.GetProperty("order").GetString(), live.RootElement.GetProperty("life").GetString(), live.RootElement.GetProperty("presence").GetString()));
        _world.Bodies[_roster.Get(pet)!.Body.Id.Value].Health = 0;
        Step();
        using var down = JsonDocument.Parse(Ask(13, "summon", pet).Receipt);
        Assert.Equal(("downed", "recoveryAnchor"), (down.RootElement.GetProperty("life").GetString(), down.RootElement.GetProperty("presence").GetString()));
    }

    // a retried release whose tombstone a save already took away: still the first answer, as the direct call gives
    [Fact]
    public void A_release_asked_again_after_the_save_dropped_its_record_gives_the_first_answer()
    {
        var owner = Join(_a);
        var pet = Granted(owner);
        var id = Guid.NewGuid();
        Assert.Equal(PetsNative.GateApplied, Ask(11, "release", pet, new { requestId = id.ToString("D") }).Outcome);
        _store.Stage(1, snapshot: true);
        _store.Commit(1);
        Assert.Null(_roster.Get(pet));
        Assert.True(Settle(Pets.Release(owner, pet, new PetRequest(id))).Ok);  // the direct retry
        var again = Ask(12, "release", pet, new { requestId = id.ToString("D") });
        Assert.Equal((PetsNative.GateApplied, ""), (again.Outcome, again.Reason));
        Assert.True(JsonDocument.Parse(again.Receipt).RootElement.GetProperty("repeat").GetBoolean());
        var other = Ask(13, "release", pet);  // another request: there is no such pet any more
        Assert.StartsWith("gate:no_key", other.Reason);
    }

    // ---- Serve: the native take and answer (kiln_pets.h state_take, state_answer) ----

    private static readonly Queue<string> Waiting = new();
    private static readonly List<string> HandedOut = [];
    private static readonly List<(ulong Ticket, uint Outcome, string Receipt, string Reason)> Answered = [];
    private static int _takes;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Take(ulong owner, byte* buf, nuint cap, nuint* len)
    {
        _takes++;
        *len = 0;
        if (Waiting.Count == 0) return PetsNative.Ok;
        var b = Encoding.UTF8.GetBytes(Waiting.Peek());
        *len = (nuint)b.Length;
        if ((nuint)b.Length + 1 > cap) return PetsNative.BufferTooSmall;
        HandedOut.Add(Waiting.Dequeue());
        b.CopyTo(new Span<byte>(buf, b.Length));
        buf[b.Length] = 0;
        return PetsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Answer(ulong owner, ulong ticket, uint outcome, NativeStr receipt, NativeStr reason)
    {
        Answered.Add((ticket, outcome, receipt.ToString(), reason.ToString()));
        return PetsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Publish(ulong owner, NativeStr json) => PetsNative.Ok;

    private nint _table;

    // kiln.pets' table of this many bytes (0: none); PetsNative keeps the first it gets, so each change forgets it
    private unsafe void NativeTable(uint size)
    {
        Waiting.Clear();
        HandedOut.Clear();
        Queued.Clear();
        Answered.Clear();
        _takes = 0;
        _backend.Pets = 0;
        if (_table != 0) NativeMemory.Free((void*)_table);
        _table = 0;
        if (size > 0)
        {
            var t = (PetsNative.TableGateRequests*)NativeMemory.AllocZeroed((nuint)sizeof(PetsNative.TableGateRequests));
            t->V1Gate.V1.Header = new ServiceHeader { Size = size, Version = PetsNative.Version };
            t->V1Gate.StatePublish = &Publish;
            t->StateTake = &Take;
            t->StateAnswer = &Answer;
            _backend.Pets = _table = (nint)t;
        }
        typeof(PetsNative).GetField("_table", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);
    }

    private static string Batch(params JsonElement[] taken) => JsonSerializer.Serialize(taken);

    // the pets tick's order (PetsRuntime.Tick): the Gate's requests, then the roster's step
    private void Tick(int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            PetsGate.Serve(_roster);
            Step();
        }
    }

    [Fact]
    public unsafe void Each_taken_request_is_answered_once_and_a_big_batch_gets_a_bigger_buffer()
    {
        var owner = Join(_a);
        var pet = Granted(owner);
        NativeTable((uint)sizeof(PetsNative.TableGateRequests));
        Waiting.Enqueue(Batch(Taken(11, "summon", pet), Taken(12, "summon", new PetId(Guid.NewGuid()))));
        Waiting.Enqueue(Batch([.. Enumerable.Range(100, 400).Select(i => Taken((ulong)i, "fly", pet))]));  // over 16 KiB
        Tick(20);
        Assert.Empty(Waiting);
        Assert.Equal(402, Answered.Count);
        Assert.Equal(402, Answered.Select(a => a.Ticket).Distinct().Count());
        Assert.Equal((PetsNative.GateApplied, ""), Answered.Where(a => a.Ticket == 11).Select(a => (a.Outcome, a.Reason)).Single());
        Assert.StartsWith("gate:no_key", Answered.Single(a => a.Ticket == 12).Reason);
        Assert.Single(_world.Bodies);
        Tick(5);
        Assert.Equal(402, Answered.Count);
    }

    [Fact]
    public void A_runtime_without_the_requests_tail_is_never_asked()
    {
        NativeTable(112);  // the Gate's dev.32 tail: state_publish and state_noted
        Waiting.Enqueue("[]");
        Tick(3);
        Assert.Equal((0, 0), (_takes, Answered.Count));
    }

    [Fact]
    public unsafe void A_request_that_throws_is_answered_and_the_others_run()
    {
        var b = new CharacterKey(0xB, new Guid("bbbbbbbb-0000-0000-0000-00000000000b"));
        var mine = Granted(Join(_a));
        var theirs = Granted(Join(b));
        _world.OwnerFault = b;
        NativeTable((uint)sizeof(PetsNative.TableGateRequests));
        Waiting.Enqueue(Batch(Taken(11, "summon", theirs), Taken(12, "summon", mine)));
        PetsGate.Serve(_roster);
        _world.OwnerFault = null;
        Tick(20);
        Assert.Equal([11ul, 12ul], Answered.Select(a => a.Ticket).Order());
        var fault = Answered.Single(a => a.Ticket == 11);
        Assert.Equal(PetsNative.GateRefused, fault.Outcome);
        Assert.StartsWith("gate:refused: ", fault.Reason);
        Assert.Equal(PetsNative.GateApplied, Answered.Single(a => a.Ticket == 12).Outcome);
        Assert.Single(_world.Bodies);
        Assert.Equal(0ul, PetsGate.Asking);
    }

    // the roster enters a new world at its step, after Serve: a request of the new world waits for it, so it is never
    // judged by (or ended with) the world before
    [Fact]
    public unsafe void A_new_worlds_request_is_taken_once_the_roster_is_in_that_world()
    {
        var owner = Join(_a);
        var old = Granted(owner);
        NativeTable((uint)sizeof(PetsNative.TableGateRequests));
        _world.WorldEpoch++;
        Waiting.Enqueue(Batch(Taken(11, "summon", old)));
        PetsGate.Serve(_roster);
        Assert.Single(Waiting);  // not taken yet
        Tick(10);
        Assert.Empty(Waiting);
        var a = Assert.Single(Answered);
        Assert.DoesNotContain("WorldEnded", a.Reason);
    }

    // ---- round 2: batches, world changes and payments, as Serve answers them ----

    private static readonly CharacterKey B = new(0xB, new Guid("bbbbbbbb-0000-0000-0000-00000000000b"));
    private static readonly CharacterKey C = new(0xC, new Guid("cccccccc-0000-0000-0000-00000000000c"));

    private unsafe void Served() => NativeTable((uint)sizeof(PetsNative.TableGateRequests));

    private static (ulong Ticket, uint Outcome, string Receipt, string Reason) AnswerTo(ulong ticket) => Assert.Single(Answered, a => a.Ticket == ticket);

    private static JsonElement ReceiptTo(ulong ticket) => JsonDocument.Parse(AnswerTo(ticket).Receipt).RootElement;

    private void AllAnsweredOnce(params ulong[] tickets)
    {
        Tick(3);  // nothing comes late or twice
        Assert.Equal(tickets.Order(), Answered.Select(a => a.Ticket).Order());
    }

    private PetId DownedPetOf(CharacterKey key)
    {
        var pet = Granted(Join(key));
        Assert.Equal(PetsNative.GateApplied, Ask(1, "summon", pet).Outcome);
        _world.Bodies[_roster.Get(pet)!.Body.Id.Value].Health = 0;
        Step();
        _world.Move(key, _roster.Get(pet)!.RecoveryAnchor!.Value);
        return pet;
    }

    // a handler that throws decides nothing, a veto refuses its own revive: neither touches the rest of the batch
    [Fact]
    public void A_throwing_handler_and_a_veto_in_a_batch_touch_only_their_own_request()
    {
        var (a, b, c) = (DownedPetOf(_a), DownedPetOf(B), DownedPetOf(C));
        Served();
        _roster.AskReviving = e =>
        {
            if (e.Pet.Id == a) throw new InvalidOperationException("a mod's handler, in the test");
            if (e.Pet.Id == b) e.Cancel();
            return e;
        };
        Waiting.Enqueue(Batch(Taken(11, "revive", a), Taken(12, "revive", b), Taken(13, "revive", c), Taken(14, "dismiss", b)));
        Tick(100);
        Assert.Equal((PetsNative.GateApplied, PetsNative.GateApplied), (AnswerTo(11).Outcome, AnswerTo(13).Outcome));
        Assert.StartsWith("gate:refused: RefusedByMod", AnswerTo(12).Reason);
        Assert.False(ReceiptTo(12).TryGetProperty("costs", out _));
        Assert.Equal(2, _costs.Commits);
        // the batch's order is the requests' order: the dismiss came while the revive before it was being decided or after it ended
        Assert.Equal(PetsNative.GateApplied, AnswerTo(14).Outcome);
        AllAnsweredOnce(11, 12, 13, 14);
    }

    // a fault as one request starts (the roster's step, after the take) is that request's answer: the others start
    [Fact]
    public void A_request_that_faults_as_it_starts_is_answered_and_the_others_run()
    {
        var (theirs, mine) = (Granted(Join(B)), Granted(Join(_a)));
        Served();
        Waiting.Enqueue(Batch(Taken(11, "summon", theirs), Taken(12, "summon", mine)));
        PetsGate.Serve(_roster);
        _world.OwnerFault = B;
        Step();
        _world.OwnerFault = null;
        Tick(20);
        Assert.Equal(PetsNative.GateRefused, AnswerTo(11).Outcome);
        Assert.StartsWith("gate:refused: Failed", AnswerTo(11).Reason);
        Assert.Equal(PetsNative.GateApplied, AnswerTo(12).Outcome);
        AllAnsweredOnce(11, 12);
        Assert.Equal((PetPresence.Absent, PetTransition.None), (_roster.Get(theirs)!.Presence, _roster.Get(theirs)!.Transition));
        Assert.Equal(PetsNative.GateApplied, Ask(15, "summon", theirs).Outcome);  // the pet is not left busy
    }

    // requests of one pet in one batch run in order; the second finds the first at work and says so
    [Fact]
    public void A_batchs_requests_of_one_pet_run_in_order()
    {
        var pet = Granted(Join(_a));
        Served();
        Waiting.Enqueue(Batch(Taken(11, "summon", pet), Taken(12, "command", pet, new { order = "stay" })));
        Tick(10);
        Waiting.Enqueue(Batch(Taken(13, "command", pet, new { order = "stay" }), Taken(14, "release", pet), Taken(15, "summon", pet)));
        Tick(10);
        Assert.Equal(PetsNative.GateApplied, AnswerTo(11).Outcome);
        Assert.StartsWith("gate:refused: Busy", AnswerTo(12).Reason);
        Assert.Equal((PetsNative.GateApplied, "stay"), (AnswerTo(13).Outcome, ReceiptTo(13).GetProperty("order").GetString()));
        Assert.Equal((PetsNative.GateApplied, "released"), (AnswerTo(14).Outcome, ReceiptTo(14).GetProperty("life").GetString()));
        Assert.StartsWith("gate:refused: AlreadyReleased", AnswerTo(15).Reason);
        AllAnsweredOnce(11, 12, 13, 14, 15);
    }

    // a request id is the owner's, whichever mod asks: the same request once, each ask answered; another request conflicts
    [Fact]
    public void Two_mods_asking_with_one_request_id_share_the_request()
    {
        var pet = Granted(Join(_a));
        Served();
        var id = Guid.NewGuid().ToString("D");
        static JsonElement By(string mod, JsonElement e)
        {
            var o = System.Text.Json.Nodes.JsonNode.Parse(e.GetRawText())!;
            o["owner"] = mod;
            return JsonDocument.Parse(o.ToJsonString()).RootElement.Clone();
        }
        Waiting.Enqueue(Batch(By("101", Taken(11, "summon", pet, new { requestId = id })), By("202", Taken(12, "summon", pet, new { requestId = id })),
            By("202", Taken(13, "dismiss", pet, new { requestId = id }))));
        Tick(10);
        Assert.Equal((PetsNative.GateApplied, PetsNative.GateApplied), (AnswerTo(11).Outcome, AnswerTo(12).Outcome));
        Assert.False(ReceiptTo(11).TryGetProperty("repeat", out _));
        Assert.True(ReceiptTo(12).GetProperty("repeat").GetBoolean());
        Assert.StartsWith("gate:refused: RequestConflict", AnswerTo(13).Reason);
        Assert.False(ReceiptTo(13).TryGetProperty("repeat", out _));
        AllAnsweredOnce(11, 12, 13);
        Assert.Single(_world.Bodies);
    }

    // a world change with a body being made, a channel running and a request of the new world waiting
    [Fact]
    public void A_world_change_answers_every_request_once_and_never_judges_the_new_worlds()
    {
        var (summoned, down) = (Granted(Join(B)), DownedPetOf(_a));
        Served();
        _world.ReadySteps = 1000;
        var id = Guid.NewGuid().ToString("D");
        Waiting.Enqueue(Batch(Taken(11, "summon", summoned, new { requestId = id }), Taken(12, "revive", down)));
        Tick(3);
        Assert.Empty(Answered);
        _world.WorldEpoch++;
        Waiting.Enqueue(Batch(Taken(13, "summon", summoned, new { requestId = id })));  // the same id, asked in the new world
        Tick(10);
        Assert.Equal((PetsNative.GateDropped, PetsNative.GateDropped), (AnswerTo(11).Outcome, AnswerTo(12).Outcome));
        Assert.All(new ulong[] { 11, 12 }, t => Assert.StartsWith("gate:stale_key: WorldEnded", AnswerTo(t).Reason));
        Assert.False(ReceiptTo(12).TryGetProperty("costs", out _));  // the channel had not reached its cost
        Assert.Equal(0, _costs.Commits);
        Assert.DoesNotContain("WorldEnded", AnswerTo(13).Reason);
        AllAnsweredOnce(11, 12, 13);
    }

    // the Gate gives a call up after 10 minutes (UNCERTAIN); the mod asks again with its request id: one request, one debit,
    // and each ask is told what was taken, while it still runs and after it ended
    [Fact]
    public void A_paid_revive_asked_again_with_its_id_tells_the_same_cost_and_pays_once()
    {
        var pet = DownedPetOf(_a);
        Served();
        var id = Guid.NewGuid().ToString("D");
        _costs.HeldCommit = new TaskCompletionSource<CostReceipt>();
        Waiting.Enqueue(Batch(Taken(11, "revive", pet, new { requestId = id })));
        for (var i = 0; i < 200 && _costs.Commits == 0; i++) Tick();
        Assert.Equal(1, _costs.Commits);
        Waiting.Enqueue(Batch(Taken(12, "revive", pet, new { requestId = id })));
        Tick(3);
        Assert.Empty(Answered);
        _world.Faulty.Add("activate");   // paid, and the revive fails
        _costs.HeldCommit.SetResult(new CostReceipt(new ItemId(77), 3, 3, true));
        Tick(40);
        _world.Faulty.Clear();
        Waiting.Enqueue(Batch(Taken(13, "revive", pet, new { requestId = id })));
        Tick(5);
        foreach (var ticket in new ulong[] { 11, 12, 13 })
        {
            Assert.Equal(PetsNative.GateRefused, AnswerTo(ticket).Outcome);
            Assert.StartsWith("gate:refused: ReviveFailedCostCommitted", AnswerTo(ticket).Reason);
            var cost = Assert.Single(ReceiptTo(ticket).GetProperty("costs").EnumerateArray().ToArray());
            Assert.Equal((3, "committed"), (cost.GetProperty("taken").GetInt32(), cost.GetProperty("state").GetString()));
            Assert.Equal(ticket != 11, ReceiptTo(ticket).TryGetProperty("repeat", out _));
        }
        AllAnsweredOnce(11, 12, 13);
        Assert.Equal((1, PetLife.Downed), (_costs.Commits, _roster.Get(pet)!.Life));
    }

    [Theory]
    [InlineData(false, "committed")]
    [InlineData(true, "uncertain")]
    public void A_world_ending_while_a_revives_cost_is_taken_drops_it_with_the_cost(bool uncertain, string state)
    {
        var pet = DownedPetOf(_a);
        Served();
        _costs.HeldCommit = new TaskCompletionSource<CostReceipt>();
        Waiting.Enqueue(Batch(Taken(11, "revive", pet)));
        Tick(100);
        Assert.Equal(1, _costs.Commits);
        _world.WorldEpoch++;
        Tick(3);
        Assert.Empty(Answered);  // what became of the cost is not known yet
        _costs.HeldCommit.SetResult(new CostReceipt(new ItemId(77), 3, 3, !uncertain) { Uncertain = uncertain });
        Tick(5);
        Assert.Equal(PetsNative.GateDropped, AnswerTo(11).Outcome);
        Assert.StartsWith("gate:stale_key: WorldEnded", AnswerTo(11).Reason);
        Assert.Equal("WorldEnded", ReceiptTo(11).GetProperty("result").GetString());
        var cost = Assert.Single(ReceiptTo(11).GetProperty("costs").EnumerateArray().ToArray());
        Assert.Equal((3, 3, state), (cost.GetProperty("requested").GetInt32(), cost.GetProperty("taken").GetInt32(), cost.GetProperty("state").GetString()));
        AllAnsweredOnce(11);
    }

    // what the game took is what the receipt says, asked for or not; a debit it refused took nothing and is in no receipt
    [Fact]
    public void A_partial_payment_is_reported_as_taken_and_a_refused_one_is_not_a_cost()
    {
        var pet = DownedPetOf(_a);
        Served();
        _costs.CommitFails = true;
        Waiting.Enqueue(Batch(Taken(11, "revive", pet)));
        Tick(100);
        Assert.StartsWith("gate:refused: CostUnavailable", AnswerTo(11).Reason);
        Assert.False(ReceiptTo(11).TryGetProperty("costs", out _));
        _costs.HeldCommit = new TaskCompletionSource<CostReceipt>();
        _costs.HeldCommit.SetResult(new CostReceipt(new ItemId(77), 3, 2, true) { Disposition = CostDisposition.Partial });
        Waiting.Enqueue(Batch(Taken(12, "revive", pet)));
        Tick(100);
        Assert.Equal(PetsNative.GateApplied, AnswerTo(12).Outcome);
        var cost = Assert.Single(ReceiptTo(12).GetProperty("costs").EnumerateArray().ToArray());
        Assert.Equal((3, 2, "committed"), (cost.GetProperty("requested").GetInt32(), cost.GetProperty("taken").GetInt32(), cost.GetProperty("state").GetString()));
        AllAnsweredOnce(11, 12);
    }
}
