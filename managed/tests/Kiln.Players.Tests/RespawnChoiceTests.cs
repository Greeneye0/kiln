// SPDX-License-Identifier: MIT
// Players.SetRespawnAltar / PreferredRespawnAltar (dev.33 api-movement Q2): the decision and confirmation logic over a
// scripted world (RespawnChoiceCore), the reflection layout check and the capability's off reasons. Invented ids.
using Xunit;

namespace Kiln.PlayerTests;

public sealed class RespawnChoiceTests
{
    private static readonly Guid Character = new("11111111-1111-4111-8111-111111111111");
    private static readonly Guid BaseA = new("0a0a0a0a-0000-4000-8000-00000000000a");
    private static readonly Guid BaseB = new("0b0b0b0b-0000-4000-8000-00000000000b");
    private static readonly EntityId Player = new(101), AltarA = new(201), AltarB = new(202), Chest = new(301), Shrine = new(302);
    private static readonly EntityId Progress = new(900);

    private sealed class World : IRespawnChoiceWorld
    {
        public long Session { get; set; } = 7;
        public readonly Dictionary<EntityId, uint> Generations = [];
        public uint IncarnationOf(EntityId id) => Generations.GetValueOrDefault(id, 1u);
        public bool OnTickThread { get; set; } = true;
        public bool ProgressOk = true;
        public Guid Preferred;
        public readonly Dictionary<EntityId, RespawnChoicePlayer> Players = new() { [RespawnChoiceTests.Player] = new(true, true, PlayerPermissions.ExtendBase, 1, 1, Character) };
        public readonly Dictionary<EntityId, RespawnChoiceAltarFacts> Altars = new()
        {
            [AltarA] = new(BaseA, RespawnKind.Base, new WorldPosition(10, 20, 30)),
            [AltarB] = new(BaseB, RespawnKind.Base, new WorldPosition(40, 50, 60)),
            [Shrine] = new(new Guid("0c0c0c0c-0000-4000-8000-00000000000c"), RespawnKind.SavePoint, null),
        };
        public readonly HashSet<EntityId> Loaded = [AltarA, AltarB];
        public Func<EntityId, EntityId, WorldPosition?, string?> VetoBy = (_, _, _) => null;
        public Func<EntityId, Guid, Task<RespawnChoiceWrite>>? WriteBy;
        public readonly List<(EntityId Entity, Guid BaseId)> Writes = [];
        public readonly List<(EntityId Player, EntityId Altar, WorldPosition? At)> Vetoes = [];

        public RespawnChoicePlayer? Player(EntityId player) => Players.TryGetValue(player, out var p) ? p : null;
        public RespawnChoiceAltarFacts? Altar(EntityId altar) => Altars.TryGetValue(altar, out var a) ? a : null;

        public bool ReadFailure;
        public RespawnChoiceProgress Progress() => ReadFailure ? throw new InvalidOperationException("unavailable") : ProgressOk
            ? new(true, RespawnChoiceTests.Progress, Preferred, null)
            : new(false, EntityId.None, Guid.Empty, "the world has no progress entity (DynamicServerProgress) now");

        public RespawnAltar Resolve(Guid baseId)
        {
            foreach (var (e, a) in Altars)
                if (a.BaseId == baseId && Loaded.Contains(e)) return new RespawnAltar(baseId, e, a.Position);
            return new RespawnAltar(baseId, EntityId.None, null);
        }

        public string? Veto(EntityId player, EntityId altar, WorldPosition? at)
        {
            Vetoes.Add((player, altar, at));
            return VetoBy(player, altar, at);
        }

        public Task<RespawnChoiceWrite> Write(EntityId progress, Guid baseId)
        {
            Writes.Add((progress, baseId));
            if (WriteBy is { } w) return w(progress, baseId);
            Preferred = baseId;
            return Task.FromResult(new RespawnChoiceWrite(true, false, null));
        }
    }

    private static Task<RespawnChoiceResult> Set(World w, EntityId altar) => RespawnChoiceCore.Set(w, Player, altar);

    [Fact]
    public void Current_is_null_when_the_world_has_none_or_no_progress_entity()
    {
        var w = new World();
        Assert.Null(RespawnChoiceCore.Current(w));
        w.Preferred = BaseA;
        w.ProgressOk = false;
        Assert.Null(RespawnChoiceCore.Current(w));
    }

    [Fact]
    public void Current_names_the_loaded_altar_or_says_it_is_not_in_the_world()
    {
        var w = new World { Preferred = BaseA };
        var now = RespawnChoiceCore.Current(w);
        Assert.Equal(new RespawnAltar(BaseA, AltarA, new WorldPosition(10, 20, 30)), now);
        Assert.True(now!.InWorld);
        Assert.Equal("Flame Altar", now.DisplayName);

        w.Loaded.Remove(AltarA);
        now = RespawnChoiceCore.Current(w);
        Assert.Equal(BaseA, now!.BaseId);
        Assert.False(now.InWorld);
        Assert.Null(now.Position);
        Assert.Equal("Flame Altar (not in the world now)", now.DisplayName);
    }

    [Fact]
    public async Task Moves_the_preferred_altar_between_two_bases()
    {
        var w = new World { Preferred = BaseA };
        var r = await Set(w, AltarB);
        Assert.True(r.Ok, r.ToString());
        Assert.False(r.Uncertain);
        Assert.Null(r.Reason);
        Assert.Equal(new RespawnAltar(BaseB, AltarB, new WorldPosition(40, 50, 60)), r.Current);
        Assert.Equal([(Progress, BaseB)], w.Writes);
        Assert.Equal([(Player, AltarB, (WorldPosition?)new WorldPosition(40, 50, 60))], w.Vetoes);
        Assert.Equal("Respawn altar set", r.DisplayName);
        Assert.Equal("Respawn altar set", r.ToString());

        r = await Set(w, AltarA);
        Assert.True(r.Ok, r.ToString());
        Assert.Equal(BaseA, w.Preferred);
    }

    [Fact]
    public async Task Sets_one_when_the_world_has_none()
    {
        var w = new World();
        var r = await Set(w, AltarA);
        Assert.True(r.Ok, r.ToString());
        Assert.Equal(BaseA, w.Preferred);
    }

    [Fact]
    public async Task One_value_per_world_the_last_character_to_choose_wins()
    {
        var other = new EntityId(102);
        var w = new World();
        w.Players[other] = new(true, true, PlayerPermissions.ExtendBase | PlayerPermissions.EditBase, 2, 2, Guid.NewGuid());
        Assert.True((await Set(w, AltarA)).Ok);
        var r = await RespawnChoiceCore.Set(w, other, AltarB);
        Assert.True(r.Ok, r.ToString());
        Assert.Equal(AltarB, RespawnChoiceCore.Current(w)!.Altar);  // the same answer for both characters
        // only the world's progress entity is written: a character's own respawn record (RespawnPointOf: a shrine they
        // walked into, the start location) is neither read nor changed here
        Assert.Equal([(Progress, BaseA), (Progress, BaseB)], w.Writes);
    }

    [Fact]
    public async Task The_preferred_altar_already_writes_nothing()
    {
        var w = new World { Preferred = BaseB };
        var r = await Set(w, AltarB);
        Assert.True(r.Ok);
        Assert.Equal(AltarB, r.Current!.Altar);
        Assert.Empty(w.Writes);
    }

    [Theory]
    [InlineData(true, PlayerPermissions.None, "may not extend bases")]
    [InlineData(true, PlayerPermissions.KickBan | PlayerPermissions.AccessInventories, "may not extend bases")]
    [InlineData(false, PlayerPermissions.ExtendBase, "not known")]
    public async Task The_games_own_check_is_the_ExtendBase_right(bool known, PlayerPermissions rights, string why)
    {
        var w = new World { Preferred = BaseA };
        w.Players[Player] = new(true, known, rights, 1, 1, Character);
        var r = await Set(w, AltarB);
        Assert.False(r.Ok);
        Assert.False(r.Uncertain);
        Assert.Contains(why, r.Reason);
        Assert.Empty(w.Writes);
        Assert.Empty(w.Vetoes);
        Assert.Equal(BaseA, w.Preferred);
    }

    [Fact]
    public async Task Only_an_in_game_player_may_choose()
    {
        var w = new World();
        Assert.Contains("no player in game", (await RespawnChoiceCore.Set(w, new EntityId(555), AltarA)).Reason);
        w.Players[Player] = new(false, true, PlayerPermissions.ExtendBase, 1, 1, Character);
        Assert.Contains("no player in game", (await Set(w, AltarA)).Reason);
        Assert.Contains("no player given", (await RespawnChoiceCore.Set(w, EntityId.None, AltarA)).Reason);
        Assert.Contains("no altar given", (await Set(w, EntityId.None)).Reason);
        Assert.Empty(w.Writes);
    }

    [Fact]
    public async Task A_destroyed_altar_or_an_entity_without_a_base_id_is_refused()
    {
        var w = new World { Preferred = BaseA };
        w.Altars.Remove(AltarB);  // destroyed: no BaseIdComponent any more
        var r = await Set(w, AltarB);
        Assert.False(r.Ok);
        Assert.Contains("is not a Flame Altar", r.Reason);
        w.Altars[Chest] = new(Guid.Empty, null, null);
        Assert.Contains("is not a Flame Altar", (await Set(w, Chest)).Reason);
        Assert.Empty(w.Writes);
    }

    [Fact]
    public async Task Only_a_base_spawn_point_is_a_respawn_altar()
    {
        var w = new World();
        Assert.Contains("not a base spawn point", (await Set(w, Shrine)).Reason);
        w.Altars[Chest] = new(BaseB, null, null);  // a base id but no PlayerSpawnPoint
        Assert.Contains("not a base spawn point", (await Set(w, Chest)).Reason);
        Assert.Empty(w.Writes);
    }

    [Fact]
    public async Task No_progress_entity_is_a_refusal()
    {
        var w = new World { ProgressOk = false };
        var r = await Set(w, AltarA);
        Assert.False(r.Ok);
        Assert.False(r.Uncertain);
        Assert.Contains("DynamicServerProgress", r.Reason);
        Assert.Empty(w.Writes);
    }

    [Fact]
    public async Task The_gameplay_veto_refuses_and_says_why()
    {
        var w = new World { Preferred = BaseA, VetoBy = (_, _, _) => "the protection zone \"Spawn\" (3) denies altar actions to this player" };
        var r = await Set(w, AltarB);
        Assert.False(r.Ok);
        Assert.False(r.Uncertain);
        Assert.Equal("the protection zone \"Spawn\" (3) denies altar actions to this player", r.Reason);
        Assert.Equal(BaseA, r.Current!.BaseId);
        Assert.Empty(w.Writes);
        Assert.Equal("Respawn altar not set", r.DisplayName);
        Assert.StartsWith("Respawn altar not set: the protection zone", r.ToString());
    }

    [Fact]
    public async Task A_refused_write_is_a_refusal_not_a_doubt()
    {
        var w = new World { Preferred = BaseA, WriteBy = (_, _) => Task.FromResult(new RespawnChoiceWrite(false, false, "NotDeclared: kiln.players did not declare it")) };
        var r = await Set(w, AltarB);
        Assert.False(r.Ok);
        Assert.False(r.Uncertain);
        Assert.Equal("NotDeclared: kiln.players did not declare it", r.Reason);
        Assert.Equal(BaseA, w.Preferred);
    }

    [Fact]
    public async Task An_uncertain_write_is_unconfirmed()
    {
        var w = new World { WriteBy = (_, _) => Task.FromResult(new RespawnChoiceWrite(false, true, null)) };
        var r = await Set(w, AltarB);
        Assert.False(r.Ok);
        Assert.True(r.Uncertain);
        Assert.Equal("Respawn altar change unconfirmed", r.DisplayName);
    }

    [Fact]
    public async Task A_cancelled_write_is_unconfirmed()
    {
        var w = new World { WriteBy = (_, _) => Task.FromCanceled<RespawnChoiceWrite>(new CancellationToken(true)) };
        var r = await Set(w, AltarB);
        Assert.False(r.Ok);
        Assert.True(r.Uncertain);
        Assert.Contains("cancelled", r.Reason);
    }

    [Fact]
    public async Task A_world_replaced_during_the_write_is_unconfirmed()
    {
        var done = new TaskCompletionSource<RespawnChoiceWrite>();
        var w = new World { WriteBy = (_, b) => done.Task };
        var pending = Set(w, AltarB);
        Assert.False(pending.IsCompleted);
        w.Session = 8;     // the world stopped and another started
        w.Preferred = BaseB;  // even a matching value in the new world is not a confirmation
        done.SetResult(new RespawnChoiceWrite(true, false, null));
        var r = await pending;
        Assert.False(r.Ok);
        Assert.True(r.Uncertain);
        Assert.Contains("server world changed", r.Reason);
    }

    [Fact]
    public async Task Another_change_before_the_read_back_is_unconfirmed()
    {
        var w = new World { Preferred = BaseA };
        w.WriteBy = (_, _) =>
        {
            w.Preferred = BaseA;  // the write went through, then a player's own altar menu chose A again
            return Task.FromResult(new RespawnChoiceWrite(true, false, null));
        };
        var r = await Set(w, AltarB);
        Assert.False(r.Ok);
        Assert.True(r.Uncertain);
        Assert.Contains("another change replaced", r.Reason);
        Assert.Equal(AltarA, r.Current!.Altar);
    }

    [Fact]
    public async Task A_read_back_that_fails_is_unconfirmed()
    {
        var w = new World();
        w.WriteBy = (_, _) =>
        {
            w.ProgressOk = false;
            return Task.FromResult(new RespawnChoiceWrite(true, false, null));
        };
        var r = await Set(w, AltarB);
        Assert.True(r.Uncertain);
        Assert.Contains("DynamicServerProgress", r.Reason);
    }

    [Fact]
    public async Task A_continuation_off_the_tick_thread_cannot_read_back()
    {
        var w = new World();
        w.WriteBy = (_, b) =>
        {
            w.Preferred = b;
            w.OnTickThread = false;
            return Task.FromResult(new RespawnChoiceWrite(true, false, null));
        };
        var r = await Set(w, AltarB);
        Assert.False(r.Ok);
        Assert.True(r.Uncertain);
        Assert.Contains("off the server tick thread", r.Reason);
    }

    [Fact]
    public void The_layout_needs_a_16_byte_base_id_and_a_one_byte_spawn_target_at_0()
    {
        (int, int)? Field(string type, string field, (int, int)? baseId, (int, int)? target) => (type, field) switch
        {
            ("keen::ecs::BaseIdComponent", "baseId") => baseId,
            ("keen::ecs::PlayerSpawnPoint", "target") => target,
            _ => null,
        };
        var ok = Players.ResolveRespawnChoiceLayout((t, f) => Field(t, f, (0, 16), (0, 1)), out var why);
        Assert.Equal(new Players.RespawnChoiceLayout(0), ok);
        Assert.Equal("", why);
        Assert.Equal(new Players.RespawnChoiceLayout(8), Players.ResolveRespawnChoiceLayout((t, f) => Field(t, f, (8, 16), (0, 1)), out _));

        Assert.Null(Players.ResolveRespawnChoiceLayout((t, f) => Field(t, f, null, (0, 1)), out why));
        Assert.Contains("BaseIdComponent.baseId", why);
        Assert.Null(Players.ResolveRespawnChoiceLayout((t, f) => Field(t, f, (0, 8), (0, 1)), out why));
        Assert.Contains("16-byte", why);
        Assert.Null(Players.ResolveRespawnChoiceLayout((t, f) => Field(t, f, (-1, 16), (0, 1)), out _));
        Assert.Null(Players.ResolveRespawnChoiceLayout((t, f) => Field(t, f, (int.MaxValue, 16), (0, 1)), out _));
        Assert.Null(Players.ResolveRespawnChoiceLayout((t, f) => Field(t, f, (0, 16), null), out why));
        Assert.Contains("PlayerSpawnPoint.target", why);
        Assert.Null(Players.ResolveRespawnChoiceLayout((t, f) => Field(t, f, (0, 16), (0, 4)), out _));
        Assert.Null(Players.ResolveRespawnChoiceLayout((t, f) => Field(t, f, (0, 16), (4, 1)), out why));
        Assert.Contains("at offset 0", why);
    }

    [Fact]
    public void The_change_is_off_with_a_reason_until_the_tracked_write_is_ready()
    {
        Assert.Null(Players.RespawnChoiceOff(WorldWriteState.Ready, null, 16, null));
        Assert.Null(Players.RespawnChoiceOff(WorldWriteState.Ready, null, 64, null));
        Assert.Equal("kiln.players' tracked write of DynamicServerProgress is not ready (NotDeclared): an older kiln.players",
            Players.RespawnChoiceOff(WorldWriteState.NotDeclared, "an older kiln.players", 16, null));
        Assert.Equal("kiln.players' tracked write of DynamicServerProgress is not ready (UnknownComponent)",
            Players.RespawnChoiceOff(WorldWriteState.UnknownComponent, null, 0, null));
        Assert.Equal("DynamicServerProgress is 8 bytes on this build (16 expected at least)",
            Players.RespawnChoiceOff(WorldWriteState.Ready, null, 8, null));
        Assert.StartsWith("needs players.records: ", Players.RespawnChoiceOff(WorldWriteState.Ready, null, 16, "players.records"));
    }

    [Fact]
    public void Display_names_are_never_empty()
    {
        RespawnChoiceResult[] results =
        [
            new(true, new RespawnAltar(BaseA, AltarA, null), null),
            RespawnChoiceCore.Refused("why"),
            RespawnChoiceCore.Unconfirmed("why"),
            new(false, null, null),
        ];
        foreach (var r in results)
        {
            Assert.False(string.IsNullOrWhiteSpace(r.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(r.ToString()));
        }
        Assert.False(string.IsNullOrWhiteSpace(new RespawnAltar(Guid.Empty, EntityId.None, null).DisplayName));
        Assert.True(RespawnChoiceCore.Unconfirmed("x").Uncertain);
        Assert.False(RespawnChoiceCore.Refused("x").Uncertain);
    }

    [Fact]
    public async Task A_client_tick_cannot_read_a_hosted_world_or_post_an_altar_event()
    {
        var w = new World { Preferred = BaseA, OnTickThread = false };
        Assert.Null(RespawnChoiceCore.Current(w));
        Assert.False((await Set(w, AltarB)).Ok);
        Assert.Empty(w.Vetoes);
        Assert.Empty(w.Writes);
    }

    [Theory]
    [InlineData("world")]
    [InlineData("altar")]
    [InlineData("player")]
    [InlineData("preferred")]
    [InlineData("rejoined")]
    public async Task The_veto_callback_cannot_leave_stale_authority_or_replace_a_newer_choice(string change)
    {
        var w = new World();
        w.VetoBy = (_, _, _) =>
        {
            switch (change)
            {
                case "world": w.Session++; break;
                case "altar": w.Altars.Remove(AltarB); break;
                case "rejoined": w.Players[Player] = w.Players[Player] with { Handle = 99 }; break;
                case "player": w.Players.Remove(Player); break;
                case "preferred": w.Preferred = BaseA; break;
            }
            return null;
        };
        Assert.False((await Set(w, AltarB)).Ok);
        Assert.Empty(w.Writes);
    }

    [Fact]
    public async Task Cannot_post_another_set_from_inside_the_altar_event()
    {
        var w = new World();
        Task<RespawnChoiceResult>? nested = null;
        w.VetoBy = (_, _, _) =>
        {
            w.VetoBy = (_, _, _) => null;
            nested = Set(w, AltarA);
            return null;
        };
        Assert.True((await Set(w, AltarB)).Ok);
        Assert.False((await nested!).Ok);
        Assert.Single(w.Vetoes);
        Assert.Equal([(Progress, BaseB)], w.Writes);
    }

    [Fact]
    public async Task A_missing_character_or_a_destroyed_target_cannot_confirm_a_change()
    {
        var w = new World();
        w.Players[Player] = w.Players[Player] with { Character = Guid.Empty };
        Assert.False((await Set(w, AltarB)).Ok);
        Assert.Empty(w.Vetoes);
        Assert.Empty(w.Writes);

        w = new World();
        w.WriteBy = (_, b) =>
        {
            w.Preferred = b;
            w.Altars.Remove(AltarB);
            return Task.FromResult(new RespawnChoiceWrite(true, false, null));
        };
        Assert.True((await Set(w, AltarB)).Uncertain);
    }

    [Fact]
    public void An_absent_or_older_protection_table_refuses_a_change()
    {
        Assert.NotNull(GameRespawnChoiceWorld.Instance.Veto(Player, AltarA, new WorldPosition(1, 2, 3)));
    }

    [Theory]
    [InlineData("success")]
    [InlineData("stop")]
    [InlineData("switch")]
    public async Task A_real_pending_write_requires_the_original_server_pump(string end)
    {
        var replies = new RespawnChoiceReplies();
        var done = new TaskCompletionSource<RespawnChoiceWrite>();
        var w = new World { WriteBy = (_, _) => done.Task };
        var task = RespawnChoiceCore.Set(w, Player, AltarB, replies);
        replies.Pump(w.Session);
        Assert.False(task.IsCompleted);
        if (end == "stop") replies.Stop();
        if (end == "switch") replies.Pump(++w.Session);
        w.Preferred = BaseB;
        done.SetResult(new(true, false, null));
        if (end == "success") Assert.False(task.IsCompleted);
        replies.Pump(w.Session);
        var result = await task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(end == "success", result.Ok);
        Assert.Equal(end != "success", result.Uncertain);
    }

    [Fact]
    public async Task Menu_host_join_and_reopened_world_do_not_confirm_a_previous_sessions_choice()
    {
        var w = new World { OnTickThread = false };
        var replies = new RespawnChoiceReplies();
        var done = new TaskCompletionSource<RespawnChoiceWrite>();
        w.WriteBy = (_, _) => done.Task;
        Assert.False((await Set(w, AltarA)).Ok);
        w.OnTickThread = true;
        var first = RespawnChoiceCore.Set(w, Player, AltarA, replies);
        replies.Stop();
        w.Session++;
        w.OnTickThread = false;
        Assert.False((await Set(w, AltarB)).Ok);
        Assert.Null(RespawnChoiceCore.Current(w));
        w.OnTickThread = true;
        w.Session++;
        w.WriteBy = null;
        Assert.True((await Set(w, AltarB)).Ok);
        Assert.Equal(BaseB, RespawnChoiceCore.Current(w)!.BaseId);
        w.Session++;
        w.Preferred = BaseA;
        done.SetResult(new(true, false, null));
        replies.Pump(w.Session);
        Assert.True((await first).Uncertain);
        Assert.Equal(BaseA, RespawnChoiceCore.Current(w)!.BaseId);
        Assert.Equal([(Progress, BaseA), (Progress, BaseB)], w.Writes);
    }

    [Fact]
    public async Task Choosing_A_while_B_is_queued_cannot_report_success_and_let_B_win()
    {
        var replies = new RespawnChoiceReplies();
        var w = new World { Preferred = BaseA };
        var first = new TaskCompletionSource<RespawnChoiceWrite>();
        var last = new TaskCompletionSource<RespawnChoiceWrite>();
        w.WriteBy = (_, id) => id == BaseB ? first.Task : last.Task;
        var chooseB = RespawnChoiceCore.Set(w, Player, AltarB, replies);
        var chooseA = RespawnChoiceCore.Set(w, Player, AltarA, replies);
        Assert.Equal([(Progress, BaseB), (Progress, BaseA)], w.Writes);
        Assert.False(chooseA.IsCompleted);
        w.Preferred = BaseB;
        first.SetResult(new(true, false, null));
        w.Preferred = BaseA;
        last.SetResult(new(true, false, null));
        replies.Pump(w.Session);
        Assert.True((await chooseB).Uncertain);
        Assert.True((await chooseA).Ok);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unloading_caller_cannot_start_an_action_or_get_success_from_the_callback(bool before)
    {
        var w = new World { Preferred = BaseA };
        var mod = new ModContext(new ModInfo("chooser", "chooser", "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath());
        var outer = ModContext.CurrentMod;
        Task<RespawnChoiceResult> result;
        try
        {
            ModContext.CurrentMod = mod;
            if (before) mod.Retire();
            else w.VetoBy = (_, _, _) => { mod.Retire(); return null; };
            result = Set(w, AltarA);
        }
        finally { ModContext.CurrentMod = outer; }
        Assert.False((await result).Ok);
        Assert.Equal(before ? 0 : 1, w.Vetoes.Count);
        Assert.Empty(w.Writes);
    }

    [Fact]
    public void A_ready_program_without_this_worlds_component_facts_does_not_advertise_writes()
    {
        Assert.NotNull(Players.RespawnChoiceOff(WorldWriteState.Ready, null, 0, null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_confirmed_altar_is_the_one_checked_even_when_two_entities_have_the_same_base_id(bool already)
    {
        var w = new World { Preferred = already ? BaseA : BaseB };
        w.Altars[AltarB] = new(BaseA, RespawnKind.Base, new WorldPosition(40, 50, 60));
        var r = await Set(w, AltarB);
        Assert.True(r.Ok);
        Assert.Equal(AltarB, r.Current!.Altar);
        Assert.Equal(w.Altars[AltarB].Position, r.Current.Position);
    }

    [Fact]
    public async Task A_lost_readback_on_an_inline_write_is_uncertain()
    {
        var w = new World();
        w.WriteBy = (_, _) =>
        {
            w.ReadFailure = true;
            return Task.FromResult(new RespawnChoiceWrite(true, false, null));
        };
        var result = await Set(w, AltarB);
        Assert.True(result.Uncertain);
        Assert.False(result.Ok);
    }

    [Theory]
    [InlineData("altar")]
    [InlineData("progress")]
    [InlineData("player")]
    [InlineData("unknown")]
    public async Task Reusing_an_id_with_identical_facts_cannot_inherit_the_veto(string change)
    {
        var w = new World { Preferred = BaseA };
        var replaced = change switch { "player" => Player, "progress" => Progress, _ => AltarB };
        if (change == "unknown") w.Generations[replaced] = 0;
        else w.VetoBy = (_, _, _) => { w.Generations[replaced] = 2; return null; };
        Assert.False((await Set(w, AltarB)).Ok);
        Assert.Empty(w.Writes);
        if (change == "unknown") Assert.Empty(w.Vetoes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_matching_base_id_on_a_reused_entity_cannot_confirm_a_pending_choice(bool altar)
    {
        var replies = new RespawnChoiceReplies();
        var done = new TaskCompletionSource<RespawnChoiceWrite>();
        var w = new World { WriteBy = (_, _) => done.Task };
        var task = RespawnChoiceCore.Set(w, Player, AltarB, replies);
        w.Preferred = BaseB;
        done.SetResult(new(true, false, null));
        w.Generations[altar ? AltarB : Progress] = 2;
        replies.Pump(w.Session);
        Assert.True((await task).Uncertain);
    }

    [Fact]
    public async Task A_retired_reply_does_not_prove_the_native_choice_was_withdrawn()
    {
        var replies = new RespawnChoiceReplies();
        var w = new World { Preferred = BaseA };
        var abandoned = new TaskCompletionSource<RespawnChoiceWrite>();
        w.WriteBy = (_, _) => abandoned.Task;
        var mod = new ModContext(new ModInfo("chooser", "chooser", "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath());
        var outer = ModContext.CurrentMod;
        Task<RespawnChoiceResult> first;
        try
        {
            ModContext.CurrentMod = mod;
            first = RespawnChoiceCore.Set(w, Player, AltarB, replies);
            mod.Retire();
        }
        finally { ModContext.CurrentMod = outer; }
        abandoned.SetCanceled();
        replies.Pump(w.Session);
        Assert.True((await first).Uncertain);
        var last = new TaskCompletionSource<RespawnChoiceWrite>();
        w.WriteBy = (_, _) => last.Task;
        var chooseA = RespawnChoiceCore.Set(w, Player, AltarA, replies);
        Assert.Equal([(Progress, BaseB), (Progress, BaseA)], w.Writes);
        Assert.False(chooseA.IsCompleted);
        last.SetResult(new(true, false, null));
        replies.Pump(w.Session);
        Assert.True((await chooseA).Ok);
    }
}
