// SPDX-License-Identifier: MIT
// Teams (Ops.Teams.cs) and the /team chat commands' rules (TeamCommands.cs): the requests' ranges, one team per player,
// leaders, invites that expire, private answers, the kept file.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Admin.Tests;

public sealed class TeamTests : AdminTest
{
    private const ulong Ann = 76561198000000001, Bo = 76561198000000002, Cy = 76561198000000003, Di = 76561198000000004;
    private readonly TeamStore _teams;
    private readonly TeamChatFake _chat = new();
    private long _now = 1_000_000;
    private PvpSettings _settings = PvpSettings.Default with { PlayersMayCreateTeams = true };
    private readonly TeamRules _rules;

    public TeamTests()
    {
        _teams = new TeamStore(Path.Combine(Dir, "teams.json"));
        _rules = new TeamRules(_teams, () => _settings, _chat, () => _now, Log);
        _chat.Online[Ann] = "Ann";
        _chat.Online[Bo] = "Bo";
        _chat.Online[Cy] = "Cy";
    }

    [Fact]
    public void Teams_set_checks_names_colours_leaders_and_one_team_per_player()
    {
        var changed = 0;
        _teams.Changed += () => changed++;
        var red = _teams.Set(J.O($$"""{"name":"Red","color":"#FF0000","members":["{{Ann}}","{{Bo}}"],"leaders":["{{Ann}}"],"friendlyFire":true}"""));
        Assert.Equal(("#ff0000", true), (red.Color, red.FriendlyFire));
        Assert.Equal([Ann, Bo], red.Members);
        Assert.True(red.Leads(Ann) && !red.Leads(Bo));
        Assert.Equal(1, changed);
        Assert.Contains("named 'Red'", Assert.Throws<AdminError>(() => _teams.Set(J.O("""{"name":"red"}"""))).Message);
        Assert.Contains("in team 'Red'", Assert.Throws<AdminError>(() => _teams.Set(J.O($$"""{"name":"Blue","members":["{{Bo}}"]}"""))).Message);
        Assert.Contains("not a member", Assert.Throws<AdminError>(() => _teams.Set(J.O($$"""{"name":"Blue","members":["{{Cy}}"],"leaders":["{{Di}}"]}"""))).Message);
        Assert.Contains("#rrggbb", Assert.Throws<AdminError>(() => _teams.Set(J.O("""{"name":"Blue","color":"blue"}"""))).Message);
        Assert.Throws<AdminError>(() => _teams.Set(J.O("""{"name":""}""")));
        Assert.Throws<AdminError>(() => _teams.Set(J.O($$"""{"name":"{{new string('x', 49)}}"}""")));
        Assert.Throws<AdminError>(() => _teams.Set(J.O("""{"name":"Blue","members":["12"]}""")));
        // replacing by id: the members not listed leave, the id stays
        var again = _teams.Set(J.O($$"""{"id":"{{red.Id}}","name":"Reds","members":["{{Bo}}"]}"""));
        Assert.Equal((red.Id, "Reds"), (again.Id, again.Name));
        Assert.Equal([Bo], again.Members);
        Assert.Empty(again.Leaders);
        Assert.Null(_teams.TeamOf(Ann));
        Assert.Contains("no team", Assert.Throws<AdminError>(() => _teams.Set(J.O("""{"id":"t-nope","name":"X"}"""))).Message);
    }

    [Fact]
    public void Admin_teams_have_no_count_quota_but_player_creation_and_membership_keep_their_guards()
    {
        for (var i = 0; i < TeamStore.Max; i++) _teams.Set(J.O($$"""{"name":"T{{i}}"}"""));
        _teams.Set(J.O("""{"name":"One more"}"""));
        Assert.Equal(33, _teams.Count);
        var loaded = new TeamStore(_teams.File);
        loaded.Load(Log);
        Assert.Equal(33, loaded.Count);
        Assert.Throws<AdminError>(() => _teams.Create("Player team", Ann));
        var many = new JsonArray([.. Enumerable.Range(0, 65).Select(i => (JsonNode)(76561198000001000UL + (ulong)i).ToString())]);
        Assert.Contains("64", Assert.Throws<AdminError>(() => _teams.Set(new JsonObject { ["id"] = _teams.All[0].Id, ["name"] = "T0", ["members"] = many })).Message);
    }

    [Fact]
    public void Teams_member_adds_moves_removes_and_leads()
    {
        var red = _teams.Set(J.O($$"""{"name":"Red","members":["{{Ann}}"]}"""));
        var blue = _teams.Set(J.O($$"""{"name":"Blue","members":["{{Bo}}"],"leaders":["{{Bo}}"]}"""));
        Assert.Equal("Bo added to team 'Red' (moved out of 'Blue')".Replace("Bo", Bo.ToString()),
            _teams.Member(J.O($$"""{"team":"{{red.Id}}","steamId":"{{Bo}}","action":"add"}""")));
        Assert.Equal(red, _teams.TeamOf(Bo));
        Assert.Empty(blue.Members);
        Assert.NotNull(_teams.Get(blue.Id));  // an admin's team stays when it is empty
        _teams.Member(J.O($$"""{"team":"Red","steamId":"{{Bo}}","action":"lead"}"""));
        Assert.True(red.Leads(Bo));
        _teams.Member(J.O($$"""{"team":"red","steamId":"{{Bo}}","action":"unlead"}"""));
        Assert.False(red.Leads(Bo));
        _teams.Member(J.O($$"""{"team":"Red","steamId":"{{Bo}}","action":"remove"}"""));
        Assert.Null(_teams.TeamOf(Bo));
        Assert.Throws<AdminError>(() => _teams.Member(J.O($$"""{"team":"Red","steamId":"{{Cy}}","action":"lead"}""")));
        Assert.Throws<AdminError>(() => _teams.Member(J.O($$"""{"team":"Red","steamId":"{{Cy}}","action":"kick"}""")));
        Assert.Throws<AdminError>(() => _teams.Member(J.O($$"""{"team":"Green","steamId":"{{Cy}}","action":"add"}""")));
    }

    [Fact]
    public void The_file_keeps_teams_names_and_who_made_them()
    {
        var t = _teams.Set(J.O($$"""{"name":"Red","color":"#123456","members":["{{Ann}}","{{Bo}}"],"leaders":["{{Bo}}"],"friendlyFire":true}"""));
        _teams.SeenAs(Ann, "Ann");
        _rules.Create(Cy, "Cy", "Cy's crew");
        var back = new TeamStore(_teams.File);
        back.Load(Log);
        Assert.Equal(2, back.Count);
        var r = back.Get(t.Id)!;
        Assert.Equal(("Red", "#123456", true), (r.Name, r.Color, r.FriendlyFire));
        Assert.Equal([Ann, Bo], r.Members);
        Assert.True(r.Leads(Bo));
        Assert.Equal("Ann", back.NameOf(Ann));
        Assert.Equal(Cy, back.ByName("cy's crew")!.CreatedBy);
        Assert.Contains("\"format\": 1", File.ReadAllText(_teams.File));
    }

    [Fact]
    public void Create_needs_the_page_switch_and_makes_the_player_its_leader()
    {
        _settings = _settings with { PlayersMayCreateTeams = false };
        Assert.Contains("admins", Assert.Throws<TeamRefusal>(() => _rules.Create(Ann, "Ann", "Red")).Message);
        _settings = _settings with { PlayersMayCreateTeams = true };
        Assert.Contains("You made team Red", _rules.Create(Ann, "Ann", "Red"));
        var red = _teams.ByName("Red")!;
        Assert.True(red.Leads(Ann));
        Assert.Contains("named 'Red'", Assert.Throws<TeamRefusal>(() => _rules.Create(Bo, "Bo", "red")).Message);
        Assert.Contains("leave it first", Assert.Throws<TeamRefusal>(() => _rules.Create(Ann, "Ann", "Blue")).Message);
        Assert.True(Backend.Logged("kiln-admin: Ann (76561198000000001) made team 'Red'"));
    }

    [Fact]
    public void Invites_are_for_leaders_online_players_and_last_five_minutes()
    {
        _rules.Create(Ann, "Ann", "Red");
        Assert.Contains("No player called Zed", Assert.Throws<TeamRefusal>(() => _rules.Invite(Ann, "Ann", "Zed")).Message);
        Assert.Contains("You invited Bo", _rules.Invite(Ann, "Ann", "bo"));
        Assert.Contains("Ann invites you to team Red", _chat.LastTo(Bo));
        Assert.Contains("You have no invite", Assert.Throws<TeamRefusal>(() => _rules.Join(Cy, "Cy", "Red")).Message);
        _now += TeamRules.InviteMs + 1;
        Assert.Contains("no invite", Assert.Throws<TeamRefusal>(() => _rules.Join(Bo, "Bo", "Red")).Message);
        _rules.Invite(Ann, "Ann", "Bo");
        _now += TeamRules.InviteMs - 1000;
        Assert.Equal("You joined Red.", _rules.Join(Bo, "Bo", "red"));
        Assert.Equal("Bo joined your team.", _chat.LastTo(Ann));
        Assert.Contains("Only a leader", Assert.Throws<TeamRefusal>(() => _rules.Invite(Bo, "Bo", "Cy")).Message);
        Assert.Contains("is in your team already", Assert.Throws<TeamRefusal>(() => _rules.Invite(Ann, "Ann", "Bo")).Message);
        // an invite declined; a player in another team cannot be invited
        _rules.Invite(Ann, "Ann", "Cy");
        Assert.Equal("You declined the invite to Red.", _rules.Decline(Cy, "Cy", "Red"));
        Assert.Contains("Cy declined", _chat.LastTo(Ann));
        _rules.Create(Cy, "Cy", "Blue");
        Assert.Contains("is in team Blue", Assert.Throws<TeamRefusal>(() => _rules.Invite(Ann, "Ann", "Cy")).Message);
    }

    [Fact]
    public void A_failed_team_save_keeps_the_old_teams_members_leaders_and_order()
    {
        var red = _teams.Create("Red", Ann);
        var blue = _teams.Create("Blue", Bo);
        var before = _teams.ToJson().ToJsonString();
        var changed = 0;
        _teams.Changed += () => changed++;
        Directory.CreateDirectory(_teams.File + ".tmp");
        foreach (var edit in new Action[]
        {
            () => _teams.Member(J.O($$"""{"team":"Blue","steamId":"{{Ann}}","action":"add"}""")),
            () => _teams.Member(J.O($$"""{"team":"Blue","steamId":"{{Bo}}","action":"unlead"}""")),
            () => _teams.Join(red, Cy), () => _teams.Leave(blue, Bo, commit: true),
            () => _teams.Remove(red.Id), () => _teams.Create("Green", Cy),
            () => _teams.Set(J.O($$"""{"id":"{{red.Id}}","name":"Changed"}""")),
        })
        {
            Assert.ThrowsAny<Exception>(edit);
            Assert.Equal(before, _teams.ToJson().ToJsonString());
            Assert.Same(red, _teams.TeamOf(Ann));
            Assert.Same(blue, _teams.TeamOf(Bo));
            Assert.Equal(0, changed);
        }
    }

    /// <summary>An add the full team refuses changes nothing: the player stays in, and leads, the team of their own they
    /// were in (it was left, and deleted as empty, before the refusal).</summary>
    [Fact]
    public void An_add_to_a_full_team_leaves_the_player_where_they_were()
    {
        _rules.Create(Ann, "Ann", "Red");
        var full = new JsonArray([.. Enumerable.Range(0, TeamStore.MembersMax).Select(i => (JsonNode)(76561198000001000UL + (ulong)i).ToString())]);
        var staff = _teams.Set(new JsonObject { ["name"] = "Staff", ["members"] = full });
        Assert.Contains("64 members", Assert.Throws<AdminError>(() =>
            _teams.Member(J.O($$"""{"team":"{{staff.Id}}","steamId":"{{Ann}}","action":"add"}"""))).Message);
        var red = _teams.ByName("Red");
        Assert.NotNull(red);
        Assert.Equal(red, _teams.TeamOf(Ann));
        Assert.True(red!.Leads(Ann));
        Assert.Equal(TeamStore.MembersMax, staff.Members.Count);
    }

    [Fact]
    public void Leaving_hands_the_lead_on_and_a_players_empty_team_goes()
    {
        _rules.Create(Ann, "Ann", "Red");
        _rules.Invite(Ann, "Ann", "Bo");
        _rules.Join(Bo, "Bo", "Red");
        Assert.Equal("You left Red.", _rules.Leave(Ann, "Ann"));
        var red = _teams.ByName("Red")!;
        Assert.True(red.Leads(Bo));
        Assert.Contains("Ann left your team", _chat.LastTo(Bo));
        Assert.Contains("it is gone", _rules.Leave(Bo, "Bo"));
        Assert.Null(_teams.ByName("Red"));
        Assert.Contains("in no team", Assert.Throws<TeamRefusal>(() => _rules.Leave(Bo, "Bo")).Message);
        // an admin's team stays when empty
        _teams.Set(J.O($$"""{"name":"Staff","members":["{{Cy}}"],"leaders":["{{Cy}}"]}"""));
        _rules.Leave(Cy, "Cy");
        Assert.NotNull(_teams.ByName("Staff"));
    }

    [Fact]
    public void Leaders_remove_and_promote_members_by_name_even_when_away()
    {
        _rules.Create(Ann, "Ann", "Red");
        _rules.Invite(Ann, "Ann", "Bo");
        _rules.Join(Bo, "Bo", "Red");
        _chat.Online.Remove(Bo);  // Bo is away: still known by name
        Assert.Contains("Bo leads Red with you", _rules.Lead(Ann, "Ann", "BO"));
        Assert.Contains("leads Red already", Assert.Throws<TeamRefusal>(() => _rules.Lead(Ann, "Ann", "Bo")).Message);
        Assert.Contains("type /team leave", Assert.Throws<TeamRefusal>(() => _rules.Remove(Ann, "Ann", "Ann")).Message);
        Assert.Contains("Cy is not in your team", Assert.Throws<TeamRefusal>(() => _rules.Remove(Ann, "Ann", "Cy")).Message);
        Assert.Equal("You removed Bo from Red.", _rules.Remove(Ann, "Ann", Bo.ToString()));
        Assert.Null(_teams.TeamOf(Bo));
        Assert.Contains("Team Red: Ann (leader)", _rules.Show(Ann, "Ann"));
        Assert.Contains("Teams: Red (1 member, 1 online)", _rules.List());
        Assert.Contains("You are in no team.", _rules.Show(Di, "Di"));
    }

    [Fact]
    public void A_leave_never_makes_a_leader_of_a_team_that_had_none()
    {
        // an admin's team run from the page: nobody leads it
        var guards = _teams.Set(J.O($$"""{"name":"Guards","members":["{{Ann}}","{{Bo}}","{{Cy}}"]}"""));
        Assert.Equal("You left Guards.", _rules.Leave(Cy, "Cy"));
        Assert.Empty(_teams.Get(guards.Id)!.Leaders);
        _teams.Member(J.O($$"""{"team":"Guards","steamId":"{{Bo}}","action":"remove"}"""));
        Assert.Empty(_teams.Get(guards.Id)!.Leaders);
        Assert.Contains("Only a leader", Assert.Throws<TeamRefusal>(() => _rules.Invite(Ann, "Ann", "Cy")).Message);
        // its last leader leaving still hands the lead on
        _teams.Member(J.O($$"""{"team":"Guards","steamId":"{{Bo}}","action":"add"}"""));
        _teams.Member(J.O($$"""{"team":"Guards","steamId":"{{Bo}}","action":"lead"}"""));
        _rules.Leave(Bo, "Bo");
        Assert.True(_teams.Get(guards.Id)!.Leads(Ann));
    }

    [Fact]
    public void An_invite_by_a_name_two_online_players_share_is_refused()
    {
        _rules.Create(Ann, "Ann", "Red");
        _chat.Online[Di] = "bo";  // another player calls themself Bo
        var refused = Assert.Throws<TeamRefusal>(() => _rules.Invite(Ann, "Ann", "Bo")).Message;
        Assert.Contains("2 players online are called Bo", refused);
        Assert.Contains("SteamID64", refused);
        Assert.DoesNotContain(Di.ToString(), refused);  // nobody's SteamID64 is shown to another player
        Assert.Null(_chat.LastTo(Bo));
        Assert.Null(_chat.LastTo(Di));
        Assert.Contains("You invited bo", _rules.Invite(Ann, "Ann", Di.ToString()));
        Assert.Contains("You have no invite", Assert.Throws<TeamRefusal>(() => _rules.Join(Bo, "Bo", "Red")).Message);
    }

    [Fact]
    public void Remove_and_lead_refuse_a_name_two_members_share()
    {
        _rules.Create(Ann, "Ann", "Red");
        _rules.Invite(Ann, "Ann", "Bo");
        _rules.Join(Bo, "Bo", "Red");
        _rules.Invite(Ann, "Ann", "Cy");
        _rules.Join(Cy, "Bo", "Red");  // Cy now goes by Bo too
        Assert.Contains("2 members of Red are called Bo", Assert.Throws<TeamRefusal>(() => _rules.Lead(Ann, "Ann", "Bo")).Message);
        Assert.Contains("2 members of Red are called bo", Assert.Throws<TeamRefusal>(() => _rules.Remove(Ann, "Ann", "bo")).Message);
        var red = _teams.ByName("Red")!;
        Assert.False(red.Leads(Bo) || red.Leads(Cy));
        Assert.Equal([Ann, Bo, Cy], red.Members);
        Assert.Contains("leads Red with you", _rules.Lead(Ann, "Ann", Cy.ToString()));
        Assert.True(red.Leads(Cy));
    }

    [Fact]
    public void Bang_team_lines_are_off_by_the_owners_answer()
    {
        Assert.False(TeamRules.AcceptBangTeam);
    }

    [Fact]
    public void The_ops_answer_the_team_list_through_the_bridge()
    {
        Ops.DataDirectory = Dir;
        using var bridge = new Bridge(Path.Combine(Dir, "bridge"), Log);
        Ops.RegisterTeams(bridge, Log);
        JsonObject? r = null;
        bridge.Execute(J.O($$"""{"op":"teams_set","name":"Red","members":["{{Ann}}"]}"""), x => r = x);
        Assert.True(r!["ok"]!.GetValue<bool>());
        var id = r["data"]![0]!["id"]!.GetValue<string>();
        bridge.Execute(J.O($$"""{"op":"teams_member","team":"{{id}}","steamId":"{{Bo}}","action":"lead"}"""), x => r = x);
        Assert.False(r!["ok"]!.GetValue<bool>());  // Bo is not a member
        bridge.Execute(J.O($$"""{"op":"teams_member","team":"{{id}}","steamId":"{{Bo}}","action":"add"}"""), x => r = x);
        Assert.True(r!["ok"]!.GetValue<bool>());
        bridge.Execute(J.O($$"""{"op":"teams_list"}"""), x => r = x);
        Assert.Equal([Ann.ToString(), Bo.ToString()], r!["data"]![0]!["members"]!.AsArray().Select(n => n!.GetValue<string>()));
        bridge.Execute(J.O($$"""{"op":"teams_remove","id":"{{id}}"}"""), x => r = x);
        Assert.Empty(r!["data"]!.AsArray());
        Assert.True(Backend.Logged("kiln-admin: team 'Red'"));
    }
}
