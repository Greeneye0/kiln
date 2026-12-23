// SPDX-License-Identifier: MIT
// (0.2.0-dev.31.33, lane B6) The combat tally: the table's counting rules, its file, the combat_tally op and the "tally"
// topic over a real KAP socket.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Admin.Tests;

public sealed class TallyTests : AdminTest
{
    private static readonly (ulong, string) Ash = (76561198000000001UL, "Ash");
    private static readonly (ulong, string) Brin = (76561198000000002UL, "Brin");

    private static JsonObject Row(JsonArray rows, ulong steam) => rows.Single(r => r!["steamId"]!.GetValue<string>() == steam.ToString())!.AsObject();

    // ---------------------------------------------------------------------------------------------- the rules

    [Fact]
    public void A_hit_on_a_creature_counts_for_the_attacker_only()
    {
        var t = new CombatTally(1000);
        t.Damaged(40, 200, Ash, null);
        t.Damaged(25, 160, Ash, null);
        var rows = t.ToJson();
        var a = Row(rows, Ash.Item1);
        Assert.Equal(65, a["dealtCreatures"]!.GetValue<long>());
        Assert.Equal(0, a["dealtPlayers"]!.GetValue<long>());
        Assert.Equal(0, a["taken"]!.GetValue<long>());
        Assert.Single(rows);
        Assert.Equal(1000, a["since"]!.GetValue<long>());
    }

    [Fact]
    public void A_hit_on_a_player_counts_dealt_to_players_and_taken_by_the_target()
    {
        var t = new CombatTally(1);
        t.Damaged(30, 100, Ash, Brin);
        var rows = t.ToJson();
        Assert.Equal(30, Row(rows, Ash.Item1)["dealtPlayers"]!.GetValue<long>());
        Assert.Equal(0, Row(rows, Ash.Item1)["dealtCreatures"]!.GetValue<long>());
        Assert.Equal(30, Row(rows, Brin.Item1)["taken"]!.GetValue<long>());
    }

    [Fact]
    public void A_creature_hitting_a_player_is_only_damage_taken()
    {
        var t = new CombatTally(1);
        t.Damaged(55, 300, null, Brin);
        var rows = t.ToJson();
        Assert.Single(rows);
        Assert.Equal(55, Row(rows, Brin.Item1)["taken"]!.GetValue<long>());
    }

    [Fact]
    public void A_player_hurting_themselves_is_no_combat()
    {
        var t = new CombatTally(1);
        t.Damaged(20, 100, Ash, Ash);
        Assert.Empty(t.ToJson());
        Assert.Equal(0, t.Revision);
    }

    [Fact]
    public void Healing_and_hits_that_took_nothing_are_not_counted()
    {
        var t = new CombatTally(1);
        t.Damaged(-15, 50, Ash, null);
        t.Damaged(0, 50, null, Brin);
        Assert.Empty(t.ToJson());
        Assert.Equal(0, t.Revision);
    }

    [Fact]
    public void A_blow_past_the_health_left_counts_only_what_was_there()
    {
        var t = new CombatTally(1);
        t.Damaged(500, 80, Ash, null);
        Assert.Equal(80, Row(t.ToJson(), Ash.Item1)["dealtCreatures"]!.GetValue<long>());
    }

    [Fact]
    public void Kills_deaths_and_player_kills()
    {
        var t = new CombatTally(1);
        t.Died(Ash, null);                 // Ash killed a creature
        t.Died(Ash, null);
        t.Died(Brin, Ash);                 // Brin killed Ash
        t.Died(null, Brin);                // Brin died to a creature
        t.Died(Ash, Ash);                  // a suicide is nobody's kill
        var rows = t.ToJson();
        var a = Row(rows, Ash.Item1);
        var b = Row(rows, Brin.Item1);
        Assert.Equal(2, a["kills"]!.GetValue<long>());
        Assert.Equal(2, a["deaths"]!.GetValue<long>());   // by Brin, and by their own hand
        Assert.Equal(0, a["playerKills"]!.GetValue<long>());
        Assert.Equal(1, b["playerKills"]!.GetValue<long>());
        Assert.Equal(1, b["deaths"]!.GetValue<long>());
        Assert.Equal(0, b["kills"]!.GetValue<long>());
    }

    [Fact]
    public void A_death_with_no_player_in_it_is_not_counted()
    {
        var t = new CombatTally(1);
        t.Died(null, null);
        Assert.Empty(t.ToJson());
    }

    [Fact]
    public void Rows_are_sorted_by_damage_dealt_then_name_and_carry_the_latest_name()
    {
        var t = new CombatTally(1);
        t.Damaged(10, 100, (3UL, "Cy"), null);
        t.Damaged(90, 100, (4UL, "Dov"), null);
        t.Damaged(10, 100, (2UL, "Bea"), null);
        t.Damaged(5, 100, (4UL, "Dov the Bold"), null);
        var rows = t.ToJson();
        Assert.Equal(["Dov the Bold", "Bea", "Cy"], rows.Select(r => r!["name"]!.GetValue<string>()));
    }

    [Fact]
    public void A_reset_empties_the_table_and_counts_from_the_new_time()
    {
        var t = new CombatTally(1000);
        t.Damaged(10, 100, Ash, null);
        t.Reset(2500);
        Assert.Empty(t.ToJson());
        Assert.Equal(2500, t.Since);
        t.Damaged(7, 100, Ash, null);
        Assert.Equal(2500, Row(t.ToJson(), Ash.Item1)["since"]!.GetValue<long>());
    }

    [Fact]
    public void The_table_keeps_at_most_a_thousand_players_and_says_so()
    {
        var t = new CombatTally(1);
        for (var i = 1; i <= CombatTally.MaxRows + 5; i++) t.Damaged(1, 10, ((ulong)i, "p" + i), null);
        Assert.Equal(CombatTally.MaxRows, t.Count);
        Assert.True(t.Full);
        t.Damaged(1, 10, (1UL, "p1"), null);   // a player already in is still counted
        Assert.Equal(2, Row(t.ToJson(), 1)["dealtCreatures"]!.GetValue<long>());
    }

    // ---------------------------------------------------------------------------------------------- the file

    [Fact]
    public void The_file_text_round_trips()
    {
        var t = new CombatTally(1700000000);
        t.Damaged(40, 100, Ash, Brin);
        t.Died(Ash, Brin);
        var back = CombatTally.Parse(t.Serialize());
        Assert.NotNull(back);
        Assert.Equal(1700000000, back!.Since);
        Assert.Equal(t.ToJson().ToJsonString(), back.ToJson().ToJsonString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"format\":2,\"rows\":[]}")]
    [InlineData("{\"rows\":[]}")]
    public void A_text_that_is_not_a_tally_gives_nothing(string text) => Assert.Null(CombatTally.Parse(text));

    [Fact]
    public void Bad_rows_are_skipped_and_bad_counts_are_zero()
    {
        var t = CombatTally.Parse("""
            {"format":1,"since":-5,"rows":[
              {"steamId":"76561198000000001","name":"Ash","dealtCreatures":-9,"taken":12,"kills":"x"},
              {"steamId":"0","name":"nobody"},
              {"steamId":"abc","name":"nope"},
              {"name":"no id"},
              7]}
            """);
        Assert.NotNull(t);
        Assert.Equal(0, t!.Since);
        var row = Assert.Single(t.ToJson()).AsObject();
        Assert.Equal(0, row["dealtCreatures"]!.GetValue<long>());
        Assert.Equal(12, row["taken"]!.GetValue<long>());
        Assert.Equal(0, row["kills"]!.GetValue<long>());
    }

    // ---------------------------------------------------------------------------------------------- the op and the file on disk

    private (Bridge Bridge, string File) Registered(long clock = 5000)
    {
        var data = Path.Combine(Dir, "kiln", "data", "kiln-admin");
        Directory.CreateDirectory(data);
        Ops.DataDirectory = data;
        Ops.TallyClock = () => clock;
        var bridge = new Bridge(Path.Combine(Dir, "bridge"), Log);
        Ops.RegisterTallySafe(bridge, Log);
        return (bridge, Path.Combine(data, Ops.TallyFile));
    }

    private static JsonNode? Call(Bridge bridge, JsonObject req)
    {
        JsonObject? r = null;
        bridge.Execute(req, x => r = x);
        Assert.NotNull(r);
        Assert.True(r!["ok"]!.GetValue<bool>(), r.ToJsonString());
        return r["data"];
    }

    [Fact]
    public void The_op_answers_the_rows_and_a_reset_clears_them_and_is_logged()
    {
        var (bridge, _) = Registered();
        try
        {
            Ops.Tally!.Damaged(10, 100, Ash, null);
            var rows = Assert.IsType<JsonArray>(Call(bridge, new JsonObject { ["op"] = "combat_tally" }));
            Assert.Single(rows);
            var after = Assert.IsType<JsonArray>(Call(bridge, new JsonObject { ["op"] = "combat_tally", ["reset"] = true, ["by"] = "web:ashwyn" }));
            Assert.Empty(after);
            Assert.Equal(5000, Ops.Tally.Since);
            Assert.True(Backend.Logged("combat tally reset by web:ashwyn (1 player(s) cleared)"), Backend.All());
        }
        finally
        {
            Ops.TallyUnload(Log);
        }
    }

    [Fact]
    public void The_table_is_written_at_unload_and_read_at_the_next_start()
    {
        var (bridge, file) = Registered();
        Ops.Tally!.Damaged(33, 100, Ash, null);
        Ops.Tally.Died(Ash, null);
        Ops.TallyUnload(Log);
        Assert.True(File.Exists(file));
        Assert.False(File.Exists(file + ".tmp"));
        Assert.Null(Ops.Tally);

        var (bridge2, _) = Registered(clock: 9999);
        try
        {
            var rows = Assert.IsType<JsonArray>(Call(bridge2, new JsonObject { ["op"] = "combat_tally" }));
            var a = Row(rows, Ash.Item1);
            Assert.Equal(33, a["dealtCreatures"]!.GetValue<long>());
            Assert.Equal(1, a["kills"]!.GetValue<long>());
            Assert.Equal(5000, a["since"]!.GetValue<long>());   // counting began at the first start, not at this one
        }
        finally
        {
            Ops.TallyUnload(Log);
        }
        _ = bridge;
    }

    [Fact]
    public void A_broken_file_starts_a_new_tally_and_says_so()
    {
        var data = Path.Combine(Dir, "kiln", "data", "kiln-admin");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, Ops.TallyFile), "{ this is not json");
        Registered();
        try
        {
            Assert.Empty(Ops.Tally!.ToJson());
            Assert.True(Backend.Logged("is not a combat tally"), Backend.All());
        }
        finally
        {
            Ops.TallyUnload(Log);
        }
    }

    // ---------------------------------------------------------------------------------------------- the topic

    [Fact]
    public void The_tally_topic_is_pushed_only_to_subscribers_and_only_when_it_changed()
    {
        var data = Path.Combine(Dir, "kiln", "data", "kiln-admin");
        Directory.CreateDirectory(data);
        Ops.DataDirectory = data;
        var bridge = new Bridge(Path.Combine(Dir, "bridge"), Log);
        bridge.EnsureDirectories();
        var tcp = new TcpAdmin(bridge, Log, data, () => ("srv-test", "Test"), "0.2.0-test", "0.2.0");
        Assert.True(tcp.Start(0, []));
        Ops.Tcp = tcp;
        Ops.RegisterTallySafe(bridge, Log);
        try
        {
            using var client = new KapClient(tcp.Port, Path.Combine(data, AdminToken.FileName), "tally");
            Assert.Contains("tally", client.Ready["topics"]!.AsArray().Select(n => n!.GetValue<string>()));

            Ops.Tally!.Damaged(12, 100, Ash, null);
            var t0 = Environment.TickCount64 + 10_000;
            Ops.TallyStep(t0, Log);                      // nobody subscribed: nothing pushed, nothing sent
            Assert.False(tcp.Wants("tally"));
            Thread.Sleep(200);
            Assert.Empty(client.Seen(f => f["topic"]?.GetValue<string>() == "tally"));

            Assert.True(client.Sub("tally")["ok"]!.GetValue<bool>());
            Assert.True(Eventually(() => tcp.Wants("tally")));
            Ops.TallyStep(t0 + 3000, Log);
            var push = client.Next(f => f["t"]?.GetValue<string>() == "push" && f["topic"]?.GetValue<string>() == "tally");
            Assert.Equal(1, push["seq"]!.GetValue<int>());
            var row = Assert.Single(push["data"]!["rows"]!.AsArray())!.AsObject();
            Assert.Equal("Ash", row["name"]!.GetValue<string>());
            Assert.Equal(12, row["dealtCreatures"]!.GetValue<long>());
            Assert.True(push["data"]!["at"]!.GetValue<long>() > 0);

            Ops.TallyStep(t0 + 6000, Log);                // unchanged since the last push: nothing is sent again
            Ops.Tally.Damaged(8, 100, Ash, null);
            Ops.TallyStep(t0 + 9000, Log);
            var second = client.Next(f => f["topic"]?.GetValue<string>() == "tally" && f["seq"]?.GetValue<int>() >= 2);
            Assert.Equal(20, Assert.Single(second["data"]!["rows"]!.AsArray())!["dealtCreatures"]!.GetValue<long>());
        }
        finally
        {
            Ops.TallyUnload(Log);
            Ops.Tcp = null;
            tcp.Stop("unload");
            bridge.Dispose();
        }
    }
}
