// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Api.Tests;

public sealed class PermissionsTests : KilnTest
{
    private const ulong Steve = 76561190000000011, Gus = 76561190000000012;

    private void ServerGroups() => File.WriteAllText(Path.Combine(Path.GetDirectoryName(Root)!, "enshrouded_server.json"), """
        { "userGroups": [
          { "name": "Admin", "password": "a", "canKickBan": true, "canAccessInventories": true, "canEditBase": true, "canEditWorld": true, "canExtendBase": true },
          { "name": "Friend", "password": "f", "canKickBan": false, "canAccessInventories": true, "canEditBase": true, "canEditWorld": true, "canExtendBase": false },
          { "name": "Guest", "password": "g", "canKickBan": false, "canAccessInventories": false, "canEditBase": false, "canEditWorld": true, "canExtendBase": false }
        ] }
        """);

    private void Rules(string json) => File.WriteAllText(Path.Combine(Root, "config", "permissions.json"), json);

    [Fact]
    public void Patterns_and_specificity()
    {
        Assert.Equal("mymod.fly", PermissionRules.Normalize(" MyMod.Fly "));
        Assert.Null(PermissionRules.Normalize("a..b"));
        Assert.Null(PermissionRules.Normalize("*.a"));
        Assert.Equal("a.*", PermissionRules.Normalize("a.*"));
        Assert.Equal("mod.command./set", PermissionRules.Normalize("Mod.Command./Set"));
        Assert.Equal("mod.command./tree./child", PermissionRules.Normalize("mod.command./tree./child"));
        Assert.Null(PermissionRules.Normalize("mod.command.//set"));
        Assert.Null(PermissionRules.Normalize("mod.command.set/mid"));
        Assert.Throws<ArgumentException>(() => PermissionModel.Default().GroupOf("/builders"));
        Assert.Equal(1000, PermissionRules.Match("a.b", "a.b"));
        Assert.Equal(2, PermissionRules.Match("a.b.*", "a.b.c.d"));
        Assert.Equal(-1, PermissionRules.Match("a.b.*", "a.b"));
        Assert.Equal(0, PermissionRules.Match("*", "x"));
        var best = PermissionRules.Best([new PermissionRule("a.*", true), new PermissionRule("a.b.*", false), new PermissionRule("*", true)], "a.b.c",
            PermissionLevel.Admin);
        Assert.Equal(new PermissionRule("a.b.*", false), best);
        Assert.False(PermissionRules.Best([new PermissionRule("a.*", true), new PermissionRule("a.*", false)], "a.x", PermissionLevel.Admin)!.Value.Allow);
        Assert.Null(PermissionRules.Best([new PermissionRule("*", true), new PermissionRule("a.*", true)], "a.x", PermissionLevel.Console));
    }

    [Fact]
    public void Default_levels_without_rules()
    {
        Permissions.Register("t.open", PermissionLevel.Everyone);
        Permissions.Register("t.admin", PermissionLevel.Admin);
        Permissions.Register("t.console", PermissionLevel.Console);
        var guest = PermissionSubject.ForSteamId(Gus, "Gus", PlayerPermissions.EditWorld);
        var admin = PermissionSubject.ForSteamId(Steve, "Steve", PlayerPermissions.KickBan);
        Assert.True(Permissions.Has(guest, "t.open"));
        Assert.False(Permissions.Has(guest, "t.admin"));
        Assert.True(Permissions.Has(admin, "t.admin"));
        Assert.False(Permissions.Has(admin, "t.console"));
        Assert.True(Permissions.Has(PermissionSubject.Console, "t.console"));
        Assert.True(Permissions.Has(PermissionSubject.Remote("dash"), "t.console"));
        Assert.False(Permissions.Has(PermissionSubject.Remote("dash", admin: false), "t.admin"));
        Assert.True(Permissions.Has(PermissionSubject.Remote("dash", admin: false), "t.open"));
        Assert.False(Permissions.Has(guest, "t.unregistered"));  // unregistered = admin node
        Assert.True(File.Exists(Permissions.FilePath));  // default file written at first use
    }

    [Fact]
    public void User_groups_map_by_rights_and_ids()
    {
        ServerGroups();
        Rules("""
            {
              "groups": {
                "default": { "nodes": ["t.chat"] },
                "builders": { "inherits": ["default"], "nodes": ["t.build.*", "-t.build.nuke"] },
                "staff": { "admin": true, "nodes": ["*"] }
              },
              "userGroups": { "Friend": ["builders"], "Admin": ["staff"] },
              "userGroupIds": { "7": "Friend" },
              "players": {}
            }
            """);
        Permissions.Register("t.build.wall", PermissionLevel.Admin);
        Permissions.Register("t.build.nuke", PermissionLevel.Admin);
        var friend = PermissionSubject.ForSteamId(Gus, "Gus", PlayerPermissions.AccessInventories | PlayerPermissions.EditBase | PlayerPermissions.EditWorld | PlayerPermissions.ReceiveExp);
        Assert.Equal("Friend", Permissions.UserGroupOf(friend));
        Assert.Equal(["builders", "default"], Permissions.GroupsOf(friend));
        Assert.True(Permissions.Has(friend, "t.build.wall"));
        Assert.False(Permissions.Has(friend, "t.build.nuke"));
        Assert.True(Permissions.Has(friend, "t.chat"));
        var byId = PermissionSubject.ForSteamId(Steve, "Steve", PlayerPermissions.EditWorld, userGroupId: 7);
        Assert.Equal("Friend", Permissions.UserGroupOf(byId));
        var admin = PermissionSubject.ForSteamId(Steve, "Steve", (PlayerPermissions)0x3F);
        Assert.Equal("Admin", Permissions.UserGroupOf(admin));
        Assert.True(Permissions.IsAdmin(admin));
        var d = Permissions.Explain(admin, "t.build.nuke");
        Assert.True(d.Allowed);
        Assert.Equal("group:staff", d.From);
        Assert.Equal(3, Permissions.ServerUserGroups.Count);
    }

    [Fact]
    public void Player_rules_beat_group_rules()
    {
        Rules("""
            { "groups": { "default": { "nodes": ["t.*"] } },
              "players": { "76561190000000012": { "name": "Gus", "groups": [], "nodes": ["-t.fly"] } } }
            """);
        var gus = PermissionSubject.ForSteamId(Gus);
        Assert.True(Permissions.Has(gus, "t.walk"));
        var d = Permissions.Explain(gus, "t.fly");
        Assert.False(d.Allowed);
        Assert.Equal("player", d.From);
        Assert.Equal("-t.fly", d.Rule);
    }

    [Fact]
    public void Edits_are_written_and_reloads_raise_the_event()
    {
        var events = new List<PermissionsChangedEvent>();
        Events.On<PermissionsChangedEvent>(events.Add);
        Permissions.Register("t.home", PermissionLevel.Admin);
        var gus = PermissionSubject.ForSteamId(Gus);
        Assert.False(Permissions.Has(gus, "t.home"));
        Permissions.SetPlayerNode(Gus, "t.home", true, "Gus");
        Assert.True(Permissions.Has(gus, "t.home"));
        Permissions.SetGroup("vip", admin: true);
        Permissions.AddPlayerToGroup(Steve, "vip");
        Assert.True(Permissions.IsAdmin(PermissionSubject.ForSteamId(Steve)));
        var text = File.ReadAllText(Permissions.FilePath);
        Assert.Contains("\"76561190000000012\": { \"name\": \"Gus\", \"groups\": [], \"nodes\": [\"t.home\"] }", text);
        Assert.Contains("\"vip\": { \"admin\": true", text);
        Assert.True(PermissionStore.Parse(text, out var round, out _));
        Assert.Equal(PermissionStore.Format(round), text);
        Assert.Equal(3, events.Count);
        Assert.All(events, e => Assert.Equal("api", e.Reason));

        Rules(text.Replace("\"nodes\": [\"t.home\"]", "\"nodes\": [\"-t.home\"]"));
        File.SetLastWriteTimeUtc(Permissions.FilePath, DateTime.UtcNow.AddSeconds(3));
        PermissionStore.Load("file");
        Assert.False(Permissions.Has(gus, "t.home"));
        Assert.Equal("file", events[^1].Reason);
    }

    [Fact]
    public void Every_edit_reads_back_by_the_same_key()
    {
        // 33.23 api-do-get: each edit has a read in its own terms, not only the decision Has/Explain give.
        Assert.Null(Permissions.PlayerNode(Gus, "t.home"));
        Permissions.SetPlayerNode(Gus, "T.Home", true, "Gus");
        Assert.True(Permissions.PlayerNode(Gus, "t.home"));
        Permissions.SetPlayerNode(Gus, "t.home", false);
        Assert.False(Permissions.PlayerNode(Gus, "t.home"));
        Permissions.SetPlayerNode(Gus, "t.home", null);
        Assert.Null(Permissions.PlayerNode(Gus, "t.home"));
        Permissions.SetPlayerNode(Gus, "t.build.*", false);
        Assert.False(Permissions.PlayerNode(Gus, "t.build.*"));
        Assert.Null(Permissions.PlayerNode(Gus, "t.build.wall"));  // the rule as written, not the decision

        Assert.Null(Permissions.Group("vip"));
        Assert.Null(Permissions.GroupNode("vip", "t.fly"));
        Permissions.SetGroup("vip", admin: true, inherits: ["default"]);
        Permissions.SetGroupNode("vip", "t.fly", true);
        Permissions.SetGroupNode("vip", "t.nuke", false);
        Assert.True(Permissions.GroupNode("VIP", "t.fly"));
        Assert.False(Permissions.GroupNode("vip", "t.nuke"));
        Assert.Null(Permissions.GroupNode("vip", "t.walk"));
        Assert.Null(Permissions.GroupNode("nobody", "t.fly"));
        var vip = Permissions.Group("vip");
        Assert.NotNull(vip);
        Assert.Equal("vip", vip.Name);
        Assert.True(vip.Admin);
        Assert.Equal(["default"], vip.Inherits);
        Assert.True(vip.Nodes["t.fly"]);
        Assert.False(vip.Nodes["t.nuke"]);
        Assert.Contains("vip", Permissions.GroupNames);
        Assert.Contains("admin", Permissions.GroupNames);

        Assert.Empty(Permissions.PlayerGroups(Steve));
        Permissions.AddPlayerToGroup(Steve, "vip");
        Assert.Equal(["vip"], Permissions.PlayerGroups(Steve));
        Permissions.RemovePlayerFromGroup(Steve, "vip");
        Assert.Empty(Permissions.PlayerGroups(Steve));

        Permissions.MapUserGroup("Friend", ["vip"]);
        Assert.Equal(["vip"], Permissions.MappedGroups("Friend"));
        Permissions.RemoveGroup("vip");
        Assert.Null(Permissions.Group("vip"));
        Assert.DoesNotContain("vip", Permissions.GroupNames);
        Assert.Empty(Permissions.MappedGroups("Friend"));
        Assert.Empty(Permissions.MappedGroups("Nobody"));

        // a null node is the caller's mistake, named as such (33.23 review: it was a NullReferenceException)
        Assert.Throws<ArgumentNullException>(() => Permissions.PlayerNode(Gus, null!));
        Assert.Throws<ArgumentNullException>(() => Permissions.GroupNode("vip", null!));
        Assert.Throws<ArgumentException>(() => Permissions.GroupNode("vip", "not a node!"));
    }

    [Fact]
    public void The_service_tick_never_looks_at_the_files()
    {
        // HTR 2026-12-10: the once-a-second look at permissions.json and enshrouded_server.json ran in the server's Pre and
        // held the hosted world 2618 ms and 1848 ms on a slow disk. Now the look and the reload after a change run off the tick.
        OffTickPoller.InlineForTests = false;  // as in a game: the tick handler does not look
        PermissionStore.PollerOffForTests = true;  // the pool timer stays out of it: this test looks itself, on its own thread
        var events = new List<PermissionsChangedEvent>();
        Events.On<PermissionsChangedEvent>(events.Add);
        Rules("""{ "players": { "76561190000000012": { "name": "Gus", "groups": [], "nodes": ["t.walk"] } } }""");
        Permissions.Register("t.walk", PermissionLevel.Admin);
        PermissionStore.Load("file");
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.walk"));
        var tickThread = Environment.CurrentManagedThreadId;
        int onTick = 0, offTick = 0;
        PermissionStore.StampOf = path =>
        {
            if (Environment.CurrentManagedThreadId == tickThread) Interlocked.Increment(ref onTick);
            else Interlocked.Increment(ref offTick);
            var fi = new FileInfo(path);
            return fi.Exists ? (fi.LastWriteTimeUtc.Ticks, fi.Length) : (0, -1);
        };
        for (var i = 0; i < 600; i++) PermissionStore.TickForTests();  // ten seconds of a 60 Hz world
        Assert.Equal(0, onTick);

        // a revoke: the look (another thread) sees the change and loads it there; it is in force before any tick runs
        Rules("""{ "players": { "76561190000000012": { "name": "Gus", "groups": [], "nodes": ["-t.walk"] } } }""");
        File.SetLastWriteTimeUtc(Permissions.FilePath, DateTime.UtcNow.AddSeconds(5));
        var seen = false;
        var poller = new Thread(() => seen = PermissionStore.PollStamps());
        poller.Start();
        poller.Join();
        Assert.True(seen);
        Assert.False(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.walk"));
        Assert.Equal(0, onTick);
        Assert.Equal(4, offTick);  // the look's two stamps, then the reload's two
        Step();  // the event: on the tick thread (queued when the look ran elsewhere)
        Assert.Equal("file", Assert.Single(events).Reason);
        for (var i = 0; i < 600; i++) PermissionStore.TickForTests();
        Assert.Equal(0, onTick);

        // nothing changed: the next look loads nothing
        var quiet = new Thread(() => seen = PermissionStore.PollStamps());
        quiet.Start();
        quiet.Join();
        Assert.False(seen);
        Assert.Single(events);
    }

    [Fact]
    public void The_pool_timer_applies_a_revoke_without_a_tick()
    {
        // the real timer, once a second: no step runs in this test at all (a hosted world in its pause menu)
        OffTickPoller.InlineForTests = false;
        Rules("""{ "players": { "76561190000000012": { "name": "Gus", "groups": [], "nodes": ["t.walk"] } } }""");
        Permissions.Register("t.walk", PermissionLevel.Admin);
        PermissionStore.Load("file");
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.walk"));
        Rules("""{ "players": { "76561190000000012": { "name": "Gus", "groups": [], "nodes": ["-t.walk"] } } }""");
        File.SetLastWriteTimeUtc(Permissions.FilePath, DateTime.UtcNow.AddSeconds(5));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.walk") && sw.ElapsedMilliseconds < 10_000) Thread.Sleep(20);
        Assert.False(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.walk"));
        Assert.True(PermissionStore.PollerLooks > 0);
        PermissionStore.PollerOffForTests = true;  // the next test's files are its own
    }

    [Fact]
    public void A_file_that_cannot_be_read_is_read_again_at_the_next_look()
    {
        // a scanner or an editor holding the file at the one look after its change must not lose the change (a revoke)
        PermissionStore.PollerOffForTests = true;
        Rules("""{ "players": { "76561190000000012": { "name": "Gus", "groups": [], "nodes": ["t.walk"] } } }""");
        Permissions.Register("t.walk", PermissionLevel.Admin);
        PermissionStore.Load("file");
        Rules("""{ "players": { "76561190000000012": { "name": "Gus", "groups": [], "nodes": ["-t.walk"] } } }""");
        File.SetLastWriteTimeUtc(Permissions.FilePath, DateTime.UtcNow.AddSeconds(5));
        PermissionStore.ReadTextOf = _ => throw new IOException("The process cannot access the file because it is being used by another process.");
        Assert.True(PermissionStore.PollStamps());  // the change is seen, its read fails: the rules stay, the stamp is cleared
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.walk"));
        Assert.Single(Backend.Lines, l => l.Contains("cannot read"));
        Assert.True(PermissionStore.PollStamps());  // still failing: looked at again, logged once
        Assert.Single(Backend.Lines, l => l.Contains("cannot read"));
        PermissionStore.ReadTextOf = File.ReadAllText;
        Assert.True(PermissionStore.PollStamps());
        Assert.False(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.walk"));
        Assert.False(PermissionStore.PollStamps());
    }

    [Fact]
    public void A_locked_permissions_file_cannot_swallow_a_server_group_revocation()
    {
        PermissionStore.PollerOffForTests = true;
        ServerGroups();
        Rules("""{ "groups": { "builders": { "nodes": ["t.build"] } }, "userGroups": { "Friend": ["builders"] } }""");
        Permissions.Register("t.build", PermissionLevel.Admin);
        Permissions.Reload();
        var friend = PermissionSubject.ForSteamId(Gus, "Gus",
            PlayerPermissions.AccessInventories | PlayerPermissions.EditBase | PlayerPermissions.EditWorld);
        Assert.True(Permissions.Has(friend, "t.build"));
        File.WriteAllText(PermissionStore.ServerConfigPath, """{ "userGroups": [] }""");
        using (File.Open(Permissions.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.True(PermissionStore.PollStamps());
            Assert.True(Backend.Logged("cannot read"));
            Assert.False(Permissions.Has(friend, "t.build"));
        }
        Assert.True(PermissionStore.PollStamps());
        Assert.False(Permissions.Has(friend, "t.build"));
        Assert.False(PermissionStore.PollStamps());
    }

    /// <summary>An admin's hand edit that the poller has not read yet is not written over by the next change from the game (a
    /// command, the API): the edit reads the file first, then changes it.</summary>
    [Fact]
    public void A_hand_edit_not_yet_read_survives_the_next_api_edit()
    {
        PermissionStore.PollerOffForTests = true;
        Permissions.Register("t.walk", PermissionLevel.Admin);
        Permissions.Register("t.run", PermissionLevel.Admin);
        Permissions.Register("t.jump", PermissionLevel.Admin);
        Rules("""{ "players": { "76561190000000012": { "name": "Gus", "groups": [], "nodes": ["t.walk"] } } }""");
        PermissionStore.Load("file");
        // the admin adds Steve by hand; no look at the files happens before the game's own edit
        Rules("""
            { "players": {
              "76561190000000012": { "name": "Gus", "groups": [], "nodes": ["t.walk"] },
              "76561190000000011": { "name": "Steve", "groups": [], "nodes": ["t.run"] } } }
            """);
        File.SetLastWriteTimeUtc(Permissions.FilePath, DateTime.UtcNow.AddSeconds(5));
        Permissions.SetPlayerNode(Gus, "t.jump", true, "Gus");
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Steve), "t.run"));
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.jump"));
        var text = File.ReadAllText(Permissions.FilePath);
        Assert.Contains("\"t.run\"", text);
        Assert.Contains("\"t.jump\"", text);
    }

    [Fact]
    public void An_edit_reads_the_rules_even_if_the_file_has_the_same_length_and_time()
    {
        PermissionStore.PollerOffForTests = true;
        Rules("""{"players":{"76561190000000012":{"name":"Gus"}}}""");
        PermissionStore.Load("file");
        var stamp = File.GetLastWriteTimeUtc(Permissions.FilePath);
        Rules("""{"players":{"76561190000000012":{"name":"Sam"}}}""");
        File.SetLastWriteTimeUtc(Permissions.FilePath, stamp);
        Permissions.SetGroup("vip", admin: true);
        Assert.Equal("Sam", PermissionStore.Model.Players[Gus].Name);
        Assert.Contains("Sam", File.ReadAllText(Permissions.FilePath));
    }

    [Fact]
    public void An_edit_does_not_write_over_rules_it_cannot_read()
    {
        PermissionStore.PollerOffForTests = true;
        PermissionStore.Load("file");
        const string mine = """{"players":{"76561190000000012":{"name":"Sam"}}}""";
        Rules(mine);
        PermissionStore.ReadTextOf = _ => throw new IOException("editor");
        Permissions.SetGroup("vip", admin: true);
        Assert.Equal(mine, File.ReadAllText(Permissions.FilePath));
        PermissionStore.ReadTextOf = File.ReadAllText;
        Assert.True(PermissionStore.PollStamps());
        Assert.Equal("Sam", PermissionStore.Model.Players[Gus].Name);
    }

    [Fact]
    public void An_edit_keeps_the_file_if_an_editor_changes_it_during_the_edit()
    {
        PermissionStore.PollerOffForTests = true;
        PermissionStore.Load("file");
        const string mine = """{"players":{"76561190000000012":{"name":"Sam"}}}""";
        PermissionStore.Edit(m => { m.GroupOf("vip").Admin = true; Rules(mine); }, "vip");
        Assert.Equal(mine, File.ReadAllText(Permissions.FilePath));
    }

    [Fact]
    public void A_disk_that_does_not_answer_holds_only_the_poller()
    {
        OffTickPoller.InlineForTests = false;
        PermissionStore.PollerOffForTests = true;
        Rules("""{ "players": { "76561190000000012": { "name": "Gus", "groups": [], "nodes": ["t.walk"] } } }""");
        Permissions.Register("t.walk", PermissionLevel.Admin);
        Permissions.Register("t.run", PermissionLevel.Admin);
        PermissionStore.Load("file");
        var tickThread = Environment.CurrentManagedThreadId;
        using var disk = new ManualResetEventSlim(false);
        using var waiting = new ManualResetEventSlim(false);
        PermissionStore.StampOf = path =>
        {
            if (Environment.CurrentManagedThreadId != tickThread)
            {
                waiting.Set();
                disk.Wait(TimeSpan.FromSeconds(30));  // a stat that takes seconds (HTR's disk)
            }
            var fi = new FileInfo(path);
            return fi.Exists ? (fi.LastWriteTimeUtc.Ticks, fi.Length) : (0, -1);
        };
        var poller = new Thread(() => PermissionStore.PollStamps()) { IsBackground = true };
        poller.Start();
        Assert.True(waiting.Wait(TimeSpan.FromSeconds(10)));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 60; i++) PermissionStore.TickForTests();
        Permissions.SetPlayerNode(Gus, "t.run", true, "Gus");  // an edit takes the rules' lock: the waiting look does not hold it
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.run"));
        Assert.True(sw.ElapsedMilliseconds < 1000, $"the tick waited {sw.ElapsedMilliseconds} ms for the disk");
        disk.Set();
        poller.Join();
        // the look that waited saw the stamps from before the edit: it may load, and the edit is still what the rules say
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.run"));
    }

    [Fact]
    public void A_poller_never_runs_two_looks_at_once()
    {
        using var inLook = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var looks = 0;
        using var poller = new OffTickPoller("test", 60_000, () =>
        {
            Interlocked.Increment(ref looks);
            inLook.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        });
        var first = new Thread(() => poller.LookNow()) { IsBackground = true };
        first.Start();
        Assert.True(inLook.Wait(TimeSpan.FromSeconds(10)));
        Assert.False(poller.LookNow());  // returns at once, does not wait for the disk
        release.Set();
        first.Join();
        Assert.True(poller.LookNow());
        Assert.Equal(2, looks);
    }

    [Fact]
    public void A_player_ref_is_asked_by_steam_id_also_after_its_session()
    {
        Rules("""{ "players": { "76561190000000012": { "name": "Gus", "groups": [], "nodes": ["t.fly"] } } }""");
        Permissions.Register("t.fly", PermissionLevel.Admin);
        // the session entity is stale (slot 3 belongs to someone else by now): the Steam id still decides
        var gus = new PlayerRef(Gus, Guid.NewGuid(), new EntityRef(new EntityId(3), 41));
        Assert.True(Permissions.PersonHas(gus, "t.fly"));
        Assert.False(Permissions.PersonHas(new PlayerRef(Steve, Guid.Empty, EntityRef.None), "t.fly"));
        Assert.Equal(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.fly"), Permissions.PersonHas(gus, "t.fly"));
        Assert.Throws<ArgumentException>(() => Permissions.PersonHas(PlayerRef.None, "t.fly"));
    }

    [Fact]
    public void Broken_file_keeps_the_rules()
    {
        Permissions.SetPlayerNode(Gus, "t.x", true);
        Rules("{ \"players\": oops");
        PermissionStore.Load("file");
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.x"));
        Assert.True(Backend.Logged("keeping the previous rules"));
    }

    // An admin's hand edit with one mistake in it was written over by the next change made in game: the rules from before it
    // and the change, and nothing of what the admin had typed. What the file had is now kept next to it.
    [Fact]
    public void A_change_made_while_the_file_has_a_mistake_keeps_what_the_file_had()
    {
        Permissions.SetPlayerNode(Gus, "t.x", true);
        var broken = "{ \"players\": { \"76561190000000009\": { \"nodes\": { \"t.typed\": true } } }, oops";
        Rules(broken);
        PermissionStore.Load("file");
        Permissions.SetPlayerNode(Gus, "t.y", true);
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.y"));
        Assert.Equal(broken, File.ReadAllText(PermissionStore.FilePath + ".broken"));
        Assert.True(Backend.Logged(PermissionStore.FilePath + ".broken"));
        File.Delete(PermissionStore.FilePath + ".broken");
        Permissions.SetPlayerNode(Gus, "t.z", true);  // the file is whole again: nothing more is kept
        Assert.False(File.Exists(PermissionStore.FilePath + ".broken"));
    }

    [Fact]
    public void A_second_mistake_and_an_edit_before_the_next_poll_are_both_kept()
    {
        Permissions.SetPlayerNode(Gus, "t.x", true);
        var path = PermissionStore.FilePath;
        var first = "{ first";
        Rules(first);
        PermissionStore.Load("file");
        Permissions.SetPlayerNode(Gus, "t.y", true);
        var second = System.Text.Encoding.Unicode.GetPreamble().Concat(System.Text.Encoding.Unicode.GetBytes("{ second")).ToArray();
        File.WriteAllBytes(path, second);
        Permissions.SetPlayerNode(Gus, "t.z", true);
        Assert.Equal(first, File.ReadAllText(path + ".broken"));
        var next = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "permissions.json.broken.*"), p => p != path + ".broken");
        Assert.Equal(second, File.ReadAllBytes(next));
        Assert.Contains("t.z", File.ReadAllText(path));
        PermissionStore.Load("file");
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.z"));
    }

    [Fact]
    public void A_second_broken_save_does_not_replace_the_first_copy()
    {
        Permissions.SetPlayerNode(Gus, "t.x", true);
        var path = PermissionStore.FilePath;
        File.WriteAllText(path + ".broken", "first");
        Rules("{ second");
        PermissionStore.Load("file");
        Permissions.SetPlayerNode(Gus, "t.y", true);
        Assert.Equal("first", File.ReadAllText(path + ".broken"));
        var copy = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "permissions.json.broken.*"), p => p != path + ".broken");
        Assert.Equal("{ second", File.ReadAllText(copy));
    }

    [Fact]
    public void A_blocked_backup_name_does_not_cost_the_edit()
    {
        Permissions.SetPlayerNode(Gus, "t.x", true);
        var path = PermissionStore.FilePath;
        Directory.CreateDirectory(path + ".broken");
        Rules("{ broken");
        PermissionStore.Load("file");
        Permissions.SetPlayerNode(Gus, "t.y", true);
        var copy = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "permissions.json.broken.*"));
        Assert.Equal("{ broken", File.ReadAllText(copy));
        Assert.True(Backend.Logged(copy));
        Assert.Contains("t.y", File.ReadAllText(path));
    }

    [Fact]
    public void An_editor_save_during_a_change_is_kept_and_never_silently_enabled()
    {
        PermissionStore.PollerOffForTests = true;
        Permissions.SetPlayerNode(Gus, "t.x", true);
        var edit = """{ "players": { "76561190000000012": { "nodes": ["t.hand"] } } }""";
        PermissionStore.Edit(m =>
        {
            Rules(edit);
            m.PlayerOf(Gus, "Gus").SetRule("t.y", true);
        }, "test");
        Assert.Equal(edit, File.ReadAllText(PermissionStore.FilePath));
        Assert.False(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.hand"));
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.y"));
        Assert.True(PermissionStore.PollStamps());
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.hand"));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(112)]
    [InlineData(1175)]
    [InlineData(1176)]
    [InlineData(1177)]
    public void A_failed_replace_keeps_the_owners_rules_at_the_live_path(int error)
    {
        PermissionStore.PollerOffForTests = true;
        Permissions.SetPlayerNode(Gus, "t.x", true);
        var path = Permissions.FilePath;
        var original = File.ReadAllBytes(path);
        PermissionStore.ReplaceFile = (_, file, copy) =>
        {
            if (error == 1177) File.Move(file, copy); // Windows moved the original but could not install the replacement
            if (error == 5) throw new UnauthorizedAccessException();
            throw new IOException("replace failed", unchecked((int)0x80070000) | error);
        };
        Permissions.SetPlayerNode(Gus, "t.y", true);
        Assert.True(Backend.Logged("Could not save"));
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.y"));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(KilnPaths.Config, "*.tmp"));
        PermissionStore.ReplaceFile = File.Replace;
        PermissionStore.PollStamps();
        Permissions.SetPlayerNode(Gus, "t.z", true);
        Assert.Contains("t.x", File.ReadAllText(path));
        Assert.Contains("t.y", File.ReadAllText(path));
    }

    [Fact]
    public void A_displaced_file_waits_for_its_path_without_blocking_a_group_revocation()
    {
        PermissionStore.PollerOffForTests = true;
        ServerGroups();
        Rules("""{ "groups": { "builders": { "nodes": ["t.build"] } }, "userGroups": { "Friend": ["builders"] } }""");
        Permissions.Reload();
        var friend = PermissionSubject.ForSteamId(Gus, "Gus",
            PlayerPermissions.AccessInventories | PlayerPermissions.EditBase | PlayerPermissions.EditWorld);
        Assert.True(Permissions.Has(friend, "t.build"));
        var original = File.ReadAllBytes(Permissions.FilePath);
        PermissionStore.ReplaceFile = (_, file, copy) =>
        {
            File.Move(file, copy);
            Directory.CreateDirectory(file);
            throw new IOException("cannot install replacement", 1177);
        };
        Permissions.SetPlayerNode(Gus, "t.y", true);
        File.WriteAllText(PermissionStore.ServerConfigPath, """{ "userGroups": [] }""");
        Assert.True(PermissionStore.PollStamps());
        Assert.False(Permissions.Has(friend, "t.build"));
        Assert.True(Permissions.Has(friend, "t.y"));
        Directory.Delete(Permissions.FilePath);
        Assert.True(PermissionStore.PollStamps());
        Assert.Equal(original, File.ReadAllBytes(Permissions.FilePath));
        Assert.False(Permissions.Has(friend, "t.build"));
    }

    [Fact]
    public void Restoring_a_displaced_file_never_replaces_a_competing_save()
    {
        PermissionStore.PollerOffForTests = true;
        Permissions.SetPlayerNode(Gus, "t.x", true);
        var original = File.ReadAllBytes(Permissions.FilePath);
        var edit = """{ "players": { "76561190000000012": { "nodes": ["t.hand"] } } }""";
        PermissionStore.ReplaceFile = (_, file, copy) =>
        {
            File.Move(file, copy);
            Rules(edit);
            throw new IOException("cannot install replacement", 1177);
        };
        Permissions.SetPlayerNode(Gus, "t.y", true);
        Assert.True(PermissionStore.PollStamps());
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.hand"));
        Assert.Equal(edit, File.ReadAllText(Permissions.FilePath));
        var copy = Assert.Single(Directory.GetFiles(KilnPaths.Config, "permissions.json.broken.*"));
        Assert.Equal(original, File.ReadAllBytes(copy));
        Assert.True(Backend.Logged(copy));
    }

    [Fact]
    public void A_windows_reader_denying_delete_leaves_the_edit_in_memory_until_the_next_write()
    {
        if (!OperatingSystem.IsWindows()) return;
        PermissionStore.PollerOffForTests = true;
        Permissions.SetPlayerNode(Gus, "t.x", true);
        var path = Permissions.FilePath;
        var original = File.ReadAllBytes(path);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Permissions.SetPlayerNode(Gus, "t.y", true);
        Assert.True(Backend.Logged("Could not save"));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(KilnPaths.Config, "*.tmp"));
        Permissions.SetPlayerNode(Gus, "t.z", true);
        Assert.Contains("t.y", File.ReadAllText(path));
    }

    [Fact]
    public void A_blocked_config_folder_does_not_reset_the_last_good_rules()
    {
        PermissionStore.PollerOffForTests = true;
        Permissions.SetPlayerNode(Gus, "t.x", true);
        var folder = KilnPaths.Config;
        Directory.Move(folder, folder + ".old");
        File.WriteAllText(folder, "blocked");
        Permissions.SetPlayerNode(Gus, "t.y", true);
        Assert.True(Backend.Logged("Could not save"));
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.x"));
        File.Delete(folder);
        Directory.Move(folder + ".old", folder);
        Permissions.SetPlayerNode(Gus, "t.z", true);
        var text = File.ReadAllText(Permissions.FilePath);
        Assert.Contains("t.x", text);
        Assert.Contains("t.y", text);
    }

    [Fact]
    public void A_same_stamp_save_just_after_replacement_is_seen_on_the_next_poll()
    {
        PermissionStore.PollerOffForTests = true;
        Permissions.SetPlayerNode(Gus, "t.x", true);
        PermissionStore.ReplaceFile = (tmp, file, copy) =>
        {
            var stamp = File.GetLastWriteTimeUtc(tmp);
            File.Replace(tmp, file, copy);
            Rules(File.ReadAllText(file).Replace("t.x", "t.h", StringComparison.Ordinal));
            File.SetLastWriteTimeUtc(file, stamp);
        };
        Permissions.SetPlayerNode(Gus, "t.y", true);
        Assert.True(PermissionStore.PollStamps());
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.h"));
        Assert.False(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.x"));
        Assert.False(PermissionStore.PollStamps());
    }

    [Fact]
    public void A_save_after_the_last_disk_check_is_kept_in_the_recovery_copy()
    {
        PermissionStore.PollerOffForTests = true;
        Permissions.SetPlayerNode(Gus, "t.x", true);
        var edit = """{ "players": { "76561190000000012": { "nodes": ["t.hand"] } } }""";
        PermissionStore.Edit(m =>
        {
            m.PlayerOf(Gus, "Gus").SetRule("t.y", true);
            PermissionStore.ReadTextOf = path =>
            {
                var before = File.ReadAllText(path);
                Rules(edit);
                return before;
            };
        }, "test");
        Assert.Equal(edit, File.ReadAllText(PermissionStore.FilePath + ".broken"));
        Assert.False(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.hand"));
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.y"));
    }

    [Fact]
    public void An_edit_uses_the_rules_on_disk_even_before_the_next_poll()
    {
        Permissions.SetPlayerNode(Gus, "t.x", true);
        Rules("""{ "players": { "76561190000000012": { "nodes": ["t.hand"] } } }""");
        Permissions.SetPlayerNode(Gus, "t.y", true);
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.hand"));
        Assert.False(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.x"));
        Assert.Contains("t.hand", File.ReadAllText(PermissionStore.FilePath));
    }

    [Fact]
    public void A_file_that_cannot_be_read_is_not_overwritten_by_an_edit()
    {
        Permissions.SetPlayerNode(Gus, "t.x", true);
        Rules("{ held");
        PermissionStore.ReadTextOf = _ => throw new IOException("held");
        Permissions.SetPlayerNode(Gus, "t.y", true);
        Assert.True(Permissions.Has(PermissionSubject.ForSteamId(Gus), "t.y"));
        Assert.Equal("{ held", File.ReadAllText(PermissionStore.FilePath));
        Assert.True(Backend.Logged("Could not save"));
    }

    [Fact]
    public void Restoring_the_last_good_file_does_not_back_up_an_old_mistake()
    {
        Permissions.SetPlayerNode(Gus, "t.x", true);
        var good = File.ReadAllText(PermissionStore.FilePath);
        Rules("{ old");
        PermissionStore.Load("file");
        Rules(good);
        PermissionStore.Load("file");
        Permissions.SetPlayerNode(Gus, "t.y", true);
        Assert.False(File.Exists(PermissionStore.FilePath + ".broken"));
    }

    [Fact]
    public void Nodes_belong_to_their_mod()
    {
        var mod = NewMod("owner");
        As(mod, () => Permissions.Register("owner.fly", PermissionLevel.Everyone, "fly"));
        Assert.Equal("owner", Permissions.Find("owner.fly")!.Owner);
        Assert.Contains(Permissions.Nodes, n => n.Node == "owner.fly");
        mod.Retire();
        Assert.Null(Permissions.Find("owner.fly"));
        Assert.Throws<ArgumentException>(() => Permissions.Register("bad node!"));
    }

    [Fact]
    public void An_edit_keeps_an_admins_comments()
    {
        Assert.False(Permissions.Has(PermissionSubject.ForSteamId(Gus, "Gus", PlayerPermissions.None), "t.none"));  // writes the default file
        var kiln = File.ReadAllText(Permissions.FilePath);
        PermissionStore.Edit(m => m.Players[Steve] = new PermissionPlayer(Steve) { Name = "Steve" }, "test");
        var text = File.ReadAllText(Permissions.FilePath);
        Assert.Equal(PermissionStore.Format(PermissionStore.Model), text);  // no comments: as before
        Assert.NotEqual(kiln, text);

        var mine = "// TOP: ask Gus first\n" + text
            .Replace("  \"defaultGroup\"", "  // DEFAULT: ours\n  \"defaultGroup\"", StringComparison.Ordinal)
            .Replace($"    \"{Steve}\": {{ \"name\": \"Steve\", \"groups\": [], \"nodes\": [] }}\n",
                $"    // STEVE: until May\n    \"{Steve}\": {{ \"name\": \"Steve\", \"groups\": [], // NOGROUP\n      \"nodes\": [] }} // LINE\n    // OTHERS: none\n",
                StringComparison.Ordinal) + "// END\n";
        Assert.Contains("// STEVE", mine);
        File.WriteAllText(Permissions.FilePath, mine);  // saved, not looked at yet
        PermissionStore.Edit(m => m.Players[Gus] = new PermissionPlayer(Gus) { Name = "Gus" }, "test");
        text = File.ReadAllText(Permissions.FilePath);
        var gus = $"    \"{Gus}\": {{ \"name\": \"Gus\", \"groups\": [], \"nodes\": [] }}\n";
        Assert.Equal(mine.Replace("[] } // LINE\n", "[] }, // LINE\n" + gus, StringComparison.Ordinal), text);

        // his entry changes: the comment within it moves above it, once
        for (var i = 0; i < 3; i++) PermissionStore.Edit(m => m.Players[Steve].Name = "Steve" + i, "test");
        text = File.ReadAllText(Permissions.FilePath);
        Assert.Contains($"    // STEVE: until May\n    // NOGROUP\n    \"{Steve}\": {{ \"name\": \"Steve2\", \"groups\": [], \"nodes\": [] }}, // LINE\n{gus}    // OTHERS: none\n  }}\n}}\n// END\n",
            text, StringComparison.Ordinal);
        Assert.True(PermissionStore.Parse(text, out var read, out _));
        Assert.Equal(PermissionStore.Format(PermissionStore.Model), PermissionStore.Format(read));

        // half a save in an editor: the comments of the last good text
        var interrupted = text[..^40];
        File.WriteAllText(Permissions.FilePath, interrupted);
        PermissionStore.Edit(m => m.Players.Remove(Gus), "test");
        Assert.Equal(interrupted, File.ReadAllText(Permissions.FilePath + ".broken"));
        text = File.ReadAllText(Permissions.FilePath);
        Assert.Contains("// STEVE: until May\n", text, StringComparison.Ordinal);
        Assert.Contains("// END\n", text, StringComparison.Ordinal);
        Assert.False(Backend.Logged("could not be kept"));
    }
}
