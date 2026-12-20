// SPDX-License-Identifier: MIT
// The Gate's petState (lane G7): what Kiln.Pets publishes to kiln.pets for each pet (summoned, order, downed, level, health),
// a released pet as gone, and which requests are counted as petState's actions. Since 1.0: a Gate request kiln.pets hands
// out (state_take) runs as the owner's Pets request and settles into one answer (state_answer), never also noted.
using System.Reflection;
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
        public string Version => "test";
        public bool IsTickThread => Tick;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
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
        PetsRuntime.StopForTests();
        PetsRuntime.TestRows = false;
        PetsRuntime.ResetForTests();
        PetCreatures.ResetForTests();
        Backend.Current = _was;
    }

    private PlayerRef Join(CharacterKey key) => new(key.Account, key.Id, _world.Join(key).Entity);

    private void Step()
    {
        _roster.Step();
        _world.Step++;
        _world.Now += 1 / 60.0;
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

    private PetRoster.Op? Retained(Guid requestId)
    {
        var map = (System.Collections.IDictionary)typeof(PetRoster).GetField("_retained", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_roster)!;
        foreach (System.Collections.DictionaryEntry e in map)
            if (((PetRoster.Op)e.Value!).OperationId == requestId) return (PetRoster.Op)e.Value!;
        return null;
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
        Assert.Equal("Live", receipt.RootElement.GetProperty("presence").GetString());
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
        Assert.Equal("Stay", JsonDocument.Parse(stay.Receipt).RootElement.GetProperty("order").GetString());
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
}
