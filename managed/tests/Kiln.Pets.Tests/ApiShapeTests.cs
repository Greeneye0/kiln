// SPDX-License-Identifier: MIT
// The public shape of Kiln.Pets before mod API 0.2.27 freezes it (dev.32 API-SHAPE-2; findings docs-api-ref A3-A13 and
// docs-skill C1-C11): one test group per finding.
using System.Reflection;
using Kiln;
using Xunit;

namespace Kiln.PetsTests;

public sealed class ApiShapeTests
{
    // ---- A3: the capability names are public (Pets.<Row>Capability), one per row Kiln.Pets reports ----

    private static HashSet<string> Literals(Type t, Func<FieldInfo, bool> which) =>
        t.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral && which(f)).Select(f => (string)f.GetRawConstantValue()!).ToHashSet();

    [Fact]
    public void Every_row_Kiln_Pets_reports_has_a_public_capability_name()
    {
        var rows = Literals(typeof(Pets).GetNestedType("Caps", BindingFlags.NonPublic)!, _ => true);
        var names = Literals(typeof(Pets), f => f.Name.EndsWith("Capability", StringComparison.Ordinal));
        Assert.NotEmpty(rows);
        // a row added later (the internal Pets.Caps) needs its public constant too
        Assert.Empty(rows.Except(names));
        Assert.Empty(names.Except(rows));
    }

    [Fact]
    public void The_capability_names_are_the_rows()
    {
        Assert.Equal("kiln.pets", Pets.ServiceCapability);
        Assert.Equal("pets.definitions", Pets.DefinitionsCapability);
        Assert.Equal("pets.records", Pets.RecordsCapability);
        Assert.Equal("pets.summon", Pets.SummonCapability);
        Assert.Equal("pets.control", Pets.ControlCapability);
        Assert.Equal("pets.follow", Pets.FollowCapability);
        Assert.Equal("pets.fight", Pets.FightCapability);
        Assert.Equal("pets.downed", Pets.DownedCapability);
        Assert.Equal("pets.hud.server", Pets.HudServerCapability);
        Assert.Equal("pets.hud.client", Pets.HudClientCapability);
        Assert.Equal("pets.commands", Pets.CommandsCapability);   // PETS-2's row (INT2)
    }

    [Fact]
    public void A_definitions_limits_are_PetLimits_and_no_public_type_is_named_caps()
    {
        var d = new PetDefinition { Id = "mod-a:wolf", Creature = "game:enemy_wildbeast_wolf", Limits = new PetLimits { LivePerCharacter = 2 } };
        Assert.Equal(2, d.Limits.LivePerCharacter);
        Assert.Equal(32, d.Limits.RetainedPerCharacter);
        Assert.Null(typeof(Pets).Assembly.GetType("Kiln.PetCaps"));
        Assert.Null(typeof(PetDefinition).GetProperty("Caps", BindingFlags.Public | BindingFlags.Instance));
        Assert.Equal(("limits.livePerWorld", "257 is outside 1..256"), PetDefinitionRules.Check(d with { Limits = new PetLimits { LivePerWorld = 257 } }));
    }

    // ---- A4: one vocabulary of refusals, as a value (PetResult.Refusal), never matched as text ----

    [Theory]
    [InlineData("Capacity: the character keeps 32 pets of mod-a:wolf already", PetRefusal.Capacity)]
    [InlineData("OwnerOffline", PetRefusal.OwnerOffline)]
    [InlineData("RefusedByMod: mod b refused it (nothing was taken)", PetRefusal.RefusedByMod)]
    [InlineData("CanceledCostCommitted: the owner left while the cost settled", PetRefusal.CanceledCostCommitted)]
    [InlineData("RateLimited: at most 8 pet commands a second from one game", PetRefusal.RateLimited)]
    [InlineData("CannotFight: a wildlife pet has no combat AI", PetRefusal.CannotFight)]
    [InlineData("AlreadyAPet: the creature is a pet's body", PetRefusal.AlreadyAPet)]
    [InlineData("SomethingNew: a later Kiln's word", PetRefusal.Other)]
    [InlineData("", PetRefusal.Other)]
    public void A_refusal_is_a_value_read_from_the_reasons_word(string reason, PetRefusal refusal)
    {
        Assert.Equal(refusal, new PetResult(false, reason, null, Guid.NewGuid(), []).Refusal);
        Assert.Equal(PetRefusal.None, new PetResult(true, null, null, Guid.NewGuid(), []).Refusal);
        Assert.Equal(refusal, new PetDefinitionResult(false, reason, null).Refusal);
    }

    [Fact]
    public void A_mods_veto_of_a_revive_is_RefusedByMod()
    {
        using var t = new ReviveTests();
        Assert.Equal(PetRefusal.RefusedByMod, t.Vetoed().Refusal);
    }

    /// <summary>Every leading word a reason of Kiln.Pets starts with ("Word: ...") is a <see cref="PetRefusal"/> member, so a
    /// mod never needs the text. The words of the follower's and the mover's own diagnostics (never a result) are left out.</summary>
    [Fact]
    public void Every_reason_word_Kiln_Pets_writes_is_a_refusal_member()
    {
        var notResults = new HashSet<string> { "NoRoute", "Stuck", "CatchUpRefused", "CatchUpUnsettled", "OwnerInAir" };
        var words = SourceWords("Kiln.Pets").Where(w => !notResults.Contains(w)).ToHashSet();
        Assert.Contains("Capacity", words);
        Assert.Empty(words.Where(w => !Enum.TryParse<PetRefusal>(w, out _)).Order());
    }

    internal static IEnumerable<string> SourceWords(string service, [System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var dir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../../services", service));
        foreach (var file in Directory.EnumerateFiles(dir, "*.cs"))
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(file), "\\$?\"([A-Z][a-z]+(?:[A-Z][A-Za-z]*)?):"))
                yield return m.Groups[1].Value;
    }

    // ---- A5: one request shape: a request id (RequestId everywhere) and the view it expects ----

    [Fact]
    public void Pets_requests_name_their_id_RequestId_as_Taming_and_ItemCosts_do()
    {
        var r = PetRequest.New(7);
        Assert.NotEqual(Guid.Empty, r.RequestId);
        Assert.Equal(7ul, r.ExpectedStateRevision);
        var publicMembers = typeof(Pets).Assembly.GetExportedTypes().SelectMany(t => t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name}").Where(n => n.Contains("Operation", StringComparison.Ordinal)).ToList();
        Assert.Empty(publicMembers);
        var cancel = typeof(Pets).GetMethod(nameof(Pets.CancelRevive))!.GetParameters();
        Assert.Equal("reviveRequest", cancel[2].Name);
        Assert.Equal(nameof(PetResult.RequestId), typeof(PetResult).GetProperty("RequestId")!.Name);
        Assert.NotNull(typeof(PetChange).GetProperty("RequestId"));
        Assert.NotNull(typeof(PetSnapshot).GetProperty("ReviveRequest"));
    }

    // ---- INT2: PETS-2's command path in API-SHAPE-2's shape: a request id, the revive's request, a refusal value ----

    [Fact]
    public void A_command_names_its_request_id_and_the_revives_request_and_its_answer_has_a_refusal_value()
    {
        var revive = Guid.NewGuid();
        var c = new PetCommand(PetCommandKind.CancelRevive, new PetId(Guid.NewGuid())) { ReviveRequest = revive };
        Assert.NotEqual(Guid.Empty, c.RequestId);
        Assert.Equal(revive, c.ReviveRequest);
        var back = PetCommandCodec.Read(PetCommandCodec.Write(c), out var error);
        Assert.Null(error);
        Assert.Equal(c, back);
        var answer = new PetCommandAnswer(false, "RateLimited: at most 8 pet commands a second from one game", c.RequestId, 0);
        Assert.Equal(c.RequestId, answer.RequestId);
        Assert.Equal(PetRefusal.RateLimited, answer.Refusal);
        Assert.Equal(PetRefusal.None, (answer with { Ok = true, Reason = null }).Refusal);
        Assert.Equal(PetRefusal.NoAnswer, new PetCommandAnswer(false, "NoAnswer: the server did not answer in 10 s", c.RequestId, 0).Refusal);
    }

    // ---- A10: PetsClient checks the capability it declares ----

    [Fact]
    public void PetsClient_Snapshot_and_Configure_throw_naming_pets_hud_client_while_it_is_off()
    {
        PetsClient.ResetForTests();
        Assert.False(Capabilities.Is(Pets.HudClientCapability));
        Assert.Equal(Pets.HudClientCapability, Assert.Throws<KilnUnavailableException>(() => PetsClient.Snapshot).Capability);
        Assert.Equal(Pets.HudClientCapability, Assert.Throws<KilnUnavailableException>(() => PetsClient.Configure(new PetHudOptions())).Capability);
        PetsRuntime.TestRows = true;
        try
        {
            Assert.Null(PetsClient.Snapshot);
            PetsClient.Configure(new PetHudOptions(Enabled: false));
            Assert.False(PetsClient.Options.Enabled);
        }
        finally
        {
            PetsRuntime.TestRows = false;
            PetsClient.ResetForTests();
        }
    }

    // ---- C1: one name for a pet's shown name (PetDefinition.Name, as PetBlock.Name) ----

    [Fact]
    public void A_definitions_shown_name_is_Name_as_a_blocks_is()
    {
        var d = new PetDefinition { Id = "mod-a:wolf", Creature = "game:enemy_wildbeast_wolf", Name = "Rex" };
        Assert.Equal("Rex", d.Name);
        Assert.Null(typeof(PetDefinition).GetProperty("DisplayName"));
        Assert.Contains("\"name\":\"Rex\"", PetsRuntime.CanonicalJson(d));
        Assert.Equal(("name", "a name is 1 to 64 UTF-8 bytes"), PetDefinitionRules.Check(d with { Name = "" }));
    }

    // ---- C2: durations are TimeSpan (JSON keeps its seconds) ----

    [Fact]
    public void No_public_duration_of_Pets_or_Taming_is_a_double_of_seconds()
    {
        var types = typeof(Pets).Assembly.GetExportedTypes().Concat(typeof(Taming).Assembly.GetExportedTypes())
            .Concat([typeof(PetBlock), typeof(ReviveBlock), typeof(TamingBlock), typeof(TamingStepBlock)]);
        var doubles = types.SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Where(p => p.PropertyType == typeof(double) && (p.Name.EndsWith("Seconds", StringComparison.Ordinal) || p.Name.EndsWith("Elapsed", StringComparison.Ordinal) || p.Name.EndsWith("Duration", StringComparison.Ordinal)))
                .Select(p => $"{t.Name}.{p.Name}"))
            .Concat(types.SelectMany(t => t.GetProperties().Where(p => p.PropertyType == typeof(uint) && p.Name.EndsWith("Ms", StringComparison.Ordinal)).Select(p => $"{t.Name}.{p.Name}")))
            .ToList();
        Assert.Empty(doubles);
    }

    [Fact]
    public void A_definitions_durations_are_TimeSpan_and_its_JSON_keeps_seconds()
    {
        var d = new PetDefinition
        {
            Id = "mod-a:wolf", Creature = "game:enemy_wildbeast_wolf",
            Movement = new PetMovementPolicy { RepathInterval = TimeSpan.FromSeconds(1.5), StuckAfter = TimeSpan.FromSeconds(7) },
            Revive = new PetRevivePolicy { ChannelDuration = TimeSpan.FromSeconds(2) },
        };
        Assert.Equal(TimeSpan.FromSeconds(0.5), new PetMovementPolicy().RepathInterval);
        Assert.Equal(TimeSpan.FromSeconds(5), new PetMovementPolicy().StuckAfter);
        Assert.Equal(TimeSpan.FromSeconds(3), new PetRevivePolicy().ChannelDuration);
        var json = System.Text.Json.Nodes.JsonNode.Parse(PetsRuntime.CanonicalJson(d))!;
        Assert.Equal(1.5, json["movement"]!["repathSeconds"]!.GetValue<double>());
        Assert.Equal(7, json["movement"]!["stuckSeconds"]!.GetValue<double>());
        Assert.Equal(2, json["revive"]!["channelSeconds"]!.GetValue<double>());
        Assert.Equal(("revive.channelSeconds", "61 is outside 0.1..60 s"), PetDefinitionRules.Check(d with { Revive = new PetRevivePolicy { ChannelDuration = TimeSpan.FromSeconds(61) } }));
    }

    [Fact]
    public void A_views_revive_progress_is_TimeSpan_and_crosses_the_wire_in_milliseconds()
    {
        var e = new PetViewEntry
        {
            Id = new PetId(Guid.NewGuid()), Definition = "mod-a:wolf", Label = "Rex", Transition = PetTransition.Reviving, ReviveRequest = Guid.NewGuid(),
            ReviveElapsed = TimeSpan.FromSeconds(1.5), ReviveDuration = TimeSpan.FromSeconds(3),
        };
        var back = PetViewCodec.Read(PetViewCodec.Write(new PetOwnerView(1, 2, 3, [e])), out var error);
        Assert.Null(error);
        Assert.Equal(e, back!.Entries[0]);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), back.Entries[0].ReviveElapsed);
    }

    // ---- C6: one way to pay a revive: the definition's cost, from the slot the request selects ----

    [Fact]
    public void Revive_takes_the_slot_that_pays_the_definitions_cost_as_its_selection()
    {
        var p = typeof(Pets).GetMethod(nameof(Pets.Revive))!.GetParameters();
        Assert.Equal(["owner", "pet", "request", "selection"], p.Select(x => x.Name));
        Assert.Equal(typeof(ItemSelection), p[3].ParameterType);
    }
}

/// <summary>Kiln.Pets' facade on a roster of the test's (a fake world and store) and a tick thread that is the test's.</summary>
public sealed class PetsFacadeShapeTests : IDisposable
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
    private readonly PetRoster _roster;
    private readonly CharacterKey _a = new(0xA, new Guid("aaaaaaaa-0000-0000-0000-00000000000a"));
    private readonly CharacterKey _b = new(0xB, new Guid("bbbbbbbb-0000-0000-0000-00000000000b"));

    public PetsFacadeShapeTests()
    {
        Backend.Current = _backend;
        PetsRuntime.ResetForTests();
        PetCreatures.ResetForTests();
        PetCreatures.Source = new FakeCreatures();
        PetsRuntime.TestRows = true;
        Pets.DefineAs(new PetDefinition { Id = "mod-a:wolf", Creature = "game:enemy_wildbeast_wolf" }, "mod-a");
        PetsRuntime.DrainEventsForTests(out _);
        _roster = PetsRuntime.UseForTests(_world, _store);
        _roster.Post = _ => { };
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

    private PetResult Run(Task<PetResult> t)
    {
        for (var i = 0; i < 20 && !t.IsCompleted; i++)
        {
            _roster.Step();
            _world.Step++;
            _world.Now += 1 / 60.0;
        }
        Assert.True(t.IsCompleted, "the request did not complete");
        return t.Result;
    }

    // ---- C4: Grant takes the player in game, as every other request does (a CharacterKey still grants offline) ----

    [Fact]
    public void Grant_takes_a_player_in_game_and_a_character_key_still_grants_offline()
    {
        var a = Join(_a);
        var r = Run(Pets.Grant(a, "mod-a:wolf", PetRequest.New()));
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(_a, r.Pet!.Owner);
        var offline = new PlayerRef(_b.Account, _b.Id, new EntityRef(new EntityId(99), 1));
        var refused = Run(Pets.Grant(offline, "mod-a:wolf", PetRequest.New()));
        Assert.Equal(PetRefusal.OwnerOffline, refused.Refusal);
        Assert.True(Run(Pets.Grant(_b, "mod-a:wolf", PetRequest.New())).Ok);
    }

    // ---- A12: Pets.Of takes a player too ----

    [Fact]
    public void Of_takes_the_player_in_game_as_the_commands_do()
    {
        var a = Join(_a);
        Assert.True(Run(Pets.Grant(_a, "mod-a:wolf", PetRequest.New())).Ok);
        var mine = Pets.Of(a);
        Assert.Single(mine);
        Assert.Equal(Pets.Of(_a).Single().Id, mine[0].Id);
    }

    // ---- owner 11-27: a player who is not in game has no pets to list by PlayerRef (a runtime state, not a bad argument);
    // the offline character's records come from Pets.Of(CharacterKey) ----

    [Fact]
    public void Of_a_player_not_in_game_is_empty_and_the_character_key_reads_the_offline_records()
    {
        Assert.True(Run(Pets.Grant(_b, "mod-a:wolf", PetRequest.New())).Ok);    // _b never joined: an offline character
        var offline = new PlayerRef(_b.Account, _b.Id, new EntityRef(new EntityId(99), 1));
        Assert.Empty(Pets.Of(offline));
        Assert.Single(Pets.Of(_b));
        Assert.Throws<ArgumentException>(() => Pets.Of(PlayerRef.None));      // no player at all stays a bad argument
    }

    // ---- C10: Pets.Define is not any-thread while a server world runs (the roster's state is the tick thread's) ----

    [Fact]
    public void Define_off_the_tick_thread_while_a_server_world_runs_throws_and_changes_nothing()
    {
        _backend.Tick = false;
        var d = new PetDefinition { Id = "mod-a:fox", Creature = "game:enemy_wildbeast_wolf" };
        Assert.Throws<InvalidOperationException>(() => Pets.Define(d));
        Assert.Null(Pets.Definition("mod-a:fox"));
        Assert.Null(typeof(Pets).GetMethod(nameof(Pets.Define))!.GetCustomAttributes(false).FirstOrDefault(a => a.GetType().Name == "AnyThreadAttribute"));
    }

    [Fact]
    public void Define_off_the_tick_thread_before_a_server_world_runs_is_fine()
    {
        PetsRuntime.StopForTests();
        _backend.Tick = false;
        Assert.True(Pets.Define(new PetDefinition { Id = "mod-a:fox", Creature = "game:enemy_wildbeast_wolf" }).Ok);
    }
}
