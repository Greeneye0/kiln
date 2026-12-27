// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Api.Tests;

public enum Mode
{
    Forward,
    Reset,
}

public sealed class AttributeCommands
{
    public readonly List<string> Calls = [];

    [Command("heal", Description = "heals a player", Permission = CommandPermission.Admin, Aliases = ["hl"])]
    public string Heal(CommandContext c, Player target, [Range(1, 1000)] int amount = 100)
    {
        Calls.Add($"heal {target.Name} {amount}");
        return $"healed {target.Name} by {amount}";
    }

    [Command("zone create", Description = "creates a zone")]
    public void Create(CommandContext c, string name, WorldPosition at, [Range(1, 500)] double radius = 10)
    {
        Calls.Add($"create {name} {at} {radius}");
    }

    [Command("zone list")]
    public string List() => "zones: none";

    [Command("zone delete", Permission = CommandPermission.Console)]
    public void Delete(string name) => Calls.Add("delete " + name);

    [Command("say")]
    public string Say([Greedy] string text) => "said " + text;

    [Command("wait")]
    public string Wait(TimeSpan time, [TimeOfDay] double until, Mode mode = Mode.Forward) =>
        $"{time.TotalSeconds}s until {until} {mode}";

    [Command("pick")]
    public string Pick([Choice("red", "green")] string color, bool loud = false) => $"{color} {loud}";

    [Command("all")]
    public string All(IReadOnlyList<Player> who) => string.Join(",", who.Select(p => p.Name));
}

/// <summary>Async commands: one that waits for the test, one that refuses later, one that refuses before its first await.</summary>
public sealed class AsyncCommands : IDisposable
{
    public readonly TaskCompletionSource Gate = new();
    private readonly IReadOnlyList<CommandRegistration> _registrations;

    // Host registrations survive Commands.ResetForTests just like built-ins.
    public AsyncCommands() => _registrations = Commands.RegisterAll(this);

    public void Dispose()
    {
        foreach (var registration in _registrations) registration.Dispose();
        Gate.TrySetCanceled();
    }

    [Command("slow")]
    public async Task Slow(CommandContext c)
    {
        await Gate.Task;
        c.Reply("done");
    }

    [Command("slowfail")]
    public async Task SlowFail(CommandContext c)
    {
        await Gate.Task;
        throw new CommandException("refused later");
    }

    [Command("refuse")]
    public async Task Refuse(CommandContext c)
    {
        if (c.Source.Player.IsNone) throw new CommandException("only a player in the world can do this");
        await Gate.Task;
    }
}

public sealed class CommandsTests : KilnTest
{
    private static readonly Player Alder = new()
    {
        Entity = new EntityId(1), Name = "Alder", SteamId = 76561190000000001, State = PlayerState.InGame,
        Permissions = PlayerPermissions.KickBan | PlayerPermissions.EditWorld, PermissionsKnown = true,
    };

    private static readonly Player Alan = new()
    {
        Entity = new EntityId(2), Name = "Alan", SteamId = 76561190000000002, State = PlayerState.InGame,
        Permissions = PlayerPermissions.EditWorld, PermissionsKnown = true,
    };

    public CommandsTests()
    {
        Arg.OnlinePlayers = () => [Alder, Alan];
        Arg.PositionOf = e => e.Value == 1 ? new WorldPosition(100, 50, -20) : null;
        Permissions.FindPlayer = e => e.Value switch { 1 => Alder, 2 => Alan, _ => null };
        Permissions.FindPlayerBySteamId = id => id == Alder.SteamId ? Alder : id == Alan.SteamId ? Alan : null;
    }

    private static CommandResult Run(string line, CommandSource? source = null) => Commands.Execute(source ?? CommandSource.Console, line);

    [Fact]
    public void Plain_commands_still_work()
    {
        var mod = NewMod("legacy");
        As(mod, () => Commands.Register("echo", c => c.Reply(string.Join("|", c.Args)), CommandPermission.Everyone, "<words...>", "echoes", "ec"));
        var r = Run("/EC a \"b c\"");
        Assert.True(r.Ok, r.Text);
        Assert.Equal(["a|b c"], r.Output);
        Assert.Equal("legacy.command.echo", Commands.Find("echo")!.PermissionNode);
        Assert.NotNull(Permissions.Find("legacy.command.echo"));
        Assert.False(Run("nope").Found);
        mod.Retire();
        Assert.Null(Commands.Find("echo"));
    }

    [Fact]
    public void A_command_result_is_a_kiln_result()
    {
        var mod = NewMod("res");
        As(mod, () => Commands.Register("fine", c => c.Reply("done"), CommandPermission.Everyone));
        IKilnResult ran = Run("fine");
        Assert.True(ran.Ok);
        Assert.Null(ran.Reason);
        var unknown = Run("nope");
        IKilnResult refused = unknown;
        Assert.False(refused.Ok);
        Assert.NotNull(unknown.Error);
        Assert.Equal(unknown.Error, refused.Reason);
        Assert.Equal(unknown.Error, unknown.Reason);
    }

    // Before the game's items are read no name can be looked up: "no item" would be wrong.
    [Fact]
    public void An_item_argument_before_the_items_are_read_says_so()
    {
        var before = Arg.ItemsUnread;
        try
        {
            Commands.Register(Commands.Literal("give").Then(Commands.Argument("item", Arg.Item()).Executes(_ => { })));
            Arg.ItemsUnread = () => true;
            Assert.Contains("the game's items are not read yet, so 'wood' cannot be looked up", Run("give wood").Error);
            Arg.ItemsUnread = () => false;
            Assert.Contains("no item 'wood'", Run("give wood").Error);
        }
        finally { Arg.ItemsUnread = before; }
    }

    [Fact]
    public void Builder_tree_parses_typed_arguments()
    {
        var got = new List<string>();
        Commands.Register(Commands.Literal("give")
            .Then(Commands.Argument("player", Arg.Player())
                .Then(Commands.Argument("count", Arg.Int(1, 64)).Executes(c => got.Add($"{c.Get<Player>("player").Name} x{c.Get<int>("count")}"))))
            .Then(Commands.Literal("all").Executes(c => got.Add("all"))));
        Assert.True(Run("give al 5").Ok == false);  // ambiguous prefix
        Assert.Contains("matches 2 players", Run("give al 5").Error);
        Assert.True(Run("give ALDER 5").Ok);
        Assert.True(Run("give 2 64").Ok);
        Assert.True(Run("give all").Ok);
        Assert.Equal(["Alder x5", "Alan x64", "all"], got);
        var r = Run("give alder 65");
        Assert.True(r.ParseError);
        Assert.Contains("65 is out of range (whole number 1..64)", r.Error);
        Assert.Contains("Usage: /give <player> <count> | /give all", r.Error);
        Assert.Contains("incomplete command, expected <count>", Run("give alder").Error);
        Assert.Contains("too many arguments: 'extra'", Run("give alder 3 extra").Error);
        Assert.Contains("no player 'zed' is online", Run("give zed 1").Error);
    }

    [Fact]
    public void Attribute_commands_with_optional_arguments_and_subcommands()
    {
        var target = new AttributeCommands();
        var mod = NewMod("attr");
        var regs = As(mod, () => Commands.RegisterAll(target));
        Assert.Equal(6, regs.Count);  // heal, zone, say, wait, pick, all
        Assert.Equal("healed Alder by 100", Run("heal alder").Output.Single());
        Assert.Equal("healed Alan by 7", Run("/hl Alan 7").Output.Single());
        Assert.Contains("out of range", Run("heal alder 0").Error);
        var heal = Commands.Find("heal")!;
        Assert.Equal(["heal <target> [amount]"], heal.UsageLines);
        Assert.Equal("attr.command.heal", heal.PermissionNode);
        Assert.Equal(CommandPermission.Admin, heal.Permission);

        Assert.True(Run("zone create spawn 1 2 3").Ok);
        Assert.True(Run("zone create \"big zone\" 1 2 3 250").Ok);
        Assert.Equal(["create spawn (1.0, 2.0, 3.0) 10", "create big zone (1.0, 2.0, 3.0) 250"], target.Calls.Skip(2));
        Assert.Equal("zones: none", Run("zone list").Output.Single());
        Assert.Contains("unknown 'explode', expected", Run("zone explode").Error);
        Assert.Equal("said hello  there world", Run("say hello  there world").Output.Single());
        Assert.Equal("90s until 19.5 Forward", Run("wait 1m30s 7:30pm").Output.Single());
        Assert.Equal("5s until 12 Reset", Run("wait 5 noon reset").Output.Single());
        Assert.Contains("is not a duration", Run("wait soon noon").Error);
        Assert.Equal("green True", Run("pick GREEN on").Output.Single());
        Assert.Contains("one of red, green", Run("pick blue").Error);
        Assert.Equal("Alder,Alan", Run("all @a").Output.Single());
        Assert.Contains("@s needs a player", Run("all @s").Error);
    }

    [Fact]
    public void Relative_positions_use_the_source_player()
    {
        WorldPosition? at = null;
        Commands.Register(Commands.Literal("tp").Then(Commands.Argument("to", Arg.Position()).Executes(c => at = c.Get<WorldPosition>("to"))));
        Assert.True(Commands.Execute(CommandSource.ForPlayer(new EntityId(1), "Alder"), "tp ~ ~10 ~-5.5").Ok);
        Assert.Equal(new WorldPosition(100, 60, -25.5), at);
        Assert.Contains("~ needs a player position", Run("tp ~ 1 1").Error);
        Assert.Contains("not a coordinate", Run("tp 1 x 1").Error);
    }

    [Fact]
    public void Usage_help_and_completion()
    {
        As(NewMod("attr"), () => Commands.RegisterAll(new AttributeCommands()));
        var help = Run("help zone");
        Assert.True(help.Ok, help.Text);
        Assert.Contains("  /zone create <name> <at> [radius]", help.Output);
        Assert.Contains("  /zone list", help.Output);
        Assert.Contains("  /zone delete <name>", help.Output);
        Assert.Contains(help.Output, l => l.Contains("<radius>: number 1..500"));
        Assert.Contains(help.Output, l => l.Contains("permission: attr.command.zone"));
        var sub = Run("help zone create");
        Assert.DoesNotContain("  /zone list", sub.Output);

        Assert.Equal(["heal", "help", "hl"], Commands.Complete(CommandSource.Console, "/h").Suggestions);
        var c = Commands.Complete(CommandSource.Console, "/zone ");
        Assert.Equal(6, c.Start);
        Assert.Equal(["create", "list", "delete"], c.Suggestions);
        Assert.Equal(["Alder", "Alan"], Commands.Complete(CommandSource.Console, "/heal Al").Suggestions);
        Assert.Equal(["forward"], Commands.Complete(CommandSource.Console, "/wait 5 noon f").Suggestions);
        Assert.Contains("<amount>", Commands.Complete(CommandSource.Console, "/heal alder ").Suggestions);
        var json = Commands.Find("zone")!.ToJson();
        Assert.Equal("zone", json["name"]!.GetValue<string>());
        Assert.Equal(3, json["tree"]!["children"]!.AsArray().Count);
    }

    /// <summary>/help &lt;command&gt;'s argument line names only what the source may use: the arguments of a subcommand it
    /// may not use (their names and descriptions) stay out, as that subcommand's usage line does.</summary>
    [Fact]
    public void Help_names_only_the_arguments_of_branches_the_source_may_use()
    {
        As(NewMod("vault"), () => Commands.Register(Commands.Literal("vault")
            .Then(Commands.Literal("open").Then(Commands.Argument("slot", Arg.Int(1, 9)).Describe("the slot to open").Executes(_ => { })))
            .Then(Commands.Literal("wipe").Requires(CommandPermission.Console)
                .Then(Commands.Argument("passphrase", Arg.Word()).Describe("the server's wipe secret").Executes(_ => { })))));
        // an admin player: the admin group's "*" does not grant a Console subcommand
        var admin = CommandSource.ForPlayer(Alder.Entity, "Alder");
        Assert.True(Commands.Execute(admin, "vault wipe x").Denied);
        var help = Commands.Execute(admin, "help vault");
        Assert.True(help.Ok, help.Text);
        Assert.Contains("  /vault open <slot>", help.Output);
        Assert.Contains(help.Output, l => l.Contains("<slot>: whole number 1..9 - the slot to open"));
        Assert.DoesNotContain(help.Output, l => l.Contains("/vault wipe"));
        Assert.DoesNotContain(help.Output, l => l.Contains("passphrase") || l.Contains("wipe secret"));
        // the console may use both: it is told both
        var all = Run("help vault");
        Assert.Contains("  /vault wipe <passphrase>", all.Output);
        Assert.Contains(all.Output, l => l.Contains("<slot>: whole number 1..9") && l.Contains("<passphrase>: ") && l.Contains("the server's wipe secret"));
    }

    /// <summary>The other ways a typed command's usage reaches a source say only what it may use too: a handler's
    /// <c>c.Usage(...)</c> and the dashboard's description (Kiln.Admin's commands_describe) take the first usage line
    /// the source can see, not the first one of the tree (here a Console-only branch registered first).</summary>
    [Fact]
    public void A_handlers_usage_and_the_description_name_only_what_the_source_may_use()
    {
        As(NewMod("vault"), () => Commands.Register(Commands.Literal("vault")
            .Then(Commands.Literal("wipe").Requires(CommandPermission.Console)
                .Then(Commands.Argument("passphrase", Arg.Word()).Describe("the server's wipe secret").Executes(_ => { })))
            .Then(Commands.Literal("open").Then(Commands.Argument("slot", Arg.Int(1, 9))
                .Executes(c => throw c.Usage("that slot is locked"))))));
        var admin = CommandSource.ForPlayer(Alder.Entity, "Alder");
        var open = Commands.Execute(admin, "vault open 3");
        Assert.False(open.Ok);
        Assert.Equal("that slot is locked; usage: /vault open <slot>", open.Error);
        var described = Commands.Describe(admin).Select(n => n!.AsObject()).Single(o => o["name"]!.GetValue<string>() == "vault");
        Assert.Equal("open <slot>", described["usage"]!.GetValue<string>());
        Assert.DoesNotContain("passphrase", described.ToJsonString());
        // the console may use both: as before, the tree's first line
        Assert.Equal("that slot is locked; usage: /vault wipe <passphrase>", Run("vault open 3").Error);
        Assert.Equal("wipe <passphrase>", Commands.Describe().Select(n => n!.AsObject()).Single(o => o["name"]!.GetValue<string>() == "vault")["usage"]!.GetValue<string>());
        Assert.Equal("wipe <passphrase>", Commands.Find("vault")!.Usage);
    }

    [Fact]
    public void Permissions_decide_for_players()
    {
        As(NewMod("attr"), () => Commands.RegisterAll(new AttributeCommands()));
        var guest = CommandSource.ForSteamId(Alan.SteamId, "Alan");
        var admin = CommandSource.ForPlayer(Alder.Entity, "Alder");
        // heal is Admin: Alan (no kick/ban) may not, Alder may (kick/ban right).
        Assert.True(Commands.Execute(guest, "heal alder").Denied);
        Assert.True(Commands.Execute(admin, "heal alder").Ok);
        // zone delete is Console: the admin group's "*" does not grant it.
        Permissions.Reload();
        var del = Commands.Execute(admin, "zone delete x");
        Assert.True(del.Denied, del.Text);
        Assert.Contains("You may not use /zone delete", del.Error);
        Assert.DoesNotContain("  /zone delete <name>", Commands.Execute(admin, "help zone").Output);
        // Grant by exact name in permissions.json.
        Permissions.SetPlayerNode(Alan.SteamId, "attr.command.heal", true);
        Assert.True(Commands.Execute(guest, "heal alder").Ok);
        Permissions.SetPlayerNode(Alder.SteamId, "attr.command.zone.delete", true);
        Assert.True(Commands.Execute(admin, "zone delete x").Ok);
        // Remote tools: declared rights.
        Assert.True(Commands.Execute(CommandSource.Remote("tool", admin: false), "heal alder").Denied);
        Assert.True(Commands.Execute(CommandSource.Remote("tool"), "heal alder").Ok);
        Assert.True(Commands.Allowed(guest, Commands.Find("zone")!));
    }

    [Fact]
    public void Executing_events_cancel_and_executed_events_report()
    {
        Commands.Register("ping", c => c.Reply("pong"));
        var mod = NewMod("gate");
        As(mod, () => Events.On<CommandExecutingEvent>(e =>
        {
            if (e.Args.Count > 0 && e.Args[0] == "no")
            {
                e.Cancel();
                e.CancelMessage = "not today";
            }
        }));
        var done = new List<CommandExecutedEvent>();
        Events.On<CommandExecutedEvent>(done.Add);
        Assert.Equal(["pong"], Run("ping").Output);
        var r = Run("ping no");
        Assert.True(r.Canceled);
        Assert.Equal("not today", r.Error);
        Assert.Equal(2, done.Count);
        Assert.True(done[0].Result.Ok);
        Assert.True(done[1].Result.Canceled);
    }

    [Fact]
    public void Console_folder_runs_lines_as_its_sources()
    {
        Commands.Register("whoami", c => c.Reply(c.Source.ToString()));
        Commands.Register("secret", c => c.Reply("42"), CommandPermission.Admin);
        var dir = Path.Combine(Root, "control", "console");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "t1.cmd"), """
            whoami
            // a comment
            #as remote dash user
            whoami
            secret
            #as steam 76561190000000002 Alan
            secret
            #as player alder
            whoami
            #complete /wh
            nope
            """);
        Assert.Equal(1, ConsoleControl.Poll(dir));
        Assert.False(File.Exists(Path.Combine(dir, "t1.cmd")));
        var doc = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "t1.result.json")))!;
        var results = doc["results"]!.AsArray();
        Assert.False(doc["ok"]!.GetValue<bool>());
        Assert.Equal("console console", results[0]!["output"]![0]!.GetValue<string>());
        Assert.Equal("remote dash", results[1]!["output"]![0]!.GetValue<string>());
        Assert.True(results[2]!["denied"]!.GetValue<bool>());
        Assert.True(results[3]!["denied"]!.GetValue<bool>());
        Assert.Equal("Alder (entity 1)", results[4]!["output"]![0]!.GetValue<string>());
        Assert.Equal("whoami", results[5]!["completions"]![0]!.GetValue<string>());
        Assert.False(results[6]!["found"]!.GetValue<bool>());
    }

    [Fact]
    public void Console_result_file_keeps_links_and_text_as_written()
    {
        // AlphaNovaLight, 11-28: the .cmd console's result.json held "&" as the six characters \u0026, so a link copied out of
        // it was broken. The file is read by people and tools, never put in HTML: only JSON's own escapes remain.
        const string link = "https://www.nexusmods.com/enshrouded/mods/419?tab=files&file_id=8473350&ref=a+b";
        const string text = "it's <b>Zoë</b> says \"hi\" \\ back → ok";
        Commands.Register("linkout", c => c.Reply(link));
        Commands.Register("textout", c => c.Reply(text));
        var dir = Path.Combine(Root, "control", "console");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "lk.cmd"), "linkout\ntextout\n");
        Assert.Equal(1, ConsoleControl.Poll(dir));
        var raw = File.ReadAllText(Path.Combine(dir, "lk.result.json"));
        Assert.Contains(link, raw);  // the URL is in the file as it is, not as \u0026
        Assert.DoesNotContain("\\u0026", raw);
        Assert.DoesNotContain("\\u003C", raw);
        Assert.DoesNotContain("\\u0027", raw);
        Assert.DoesNotContain("\\u002B", raw);
        Assert.Contains("Zoë", raw);
        var results = JsonNode.Parse(raw)!["results"]!.AsArray();  // and it still is valid JSON that reads back the same
        Assert.Equal(link, results[0]!["output"]![0]!.GetValue<string>());
        Assert.Equal(text, results[1]!["output"]![0]!.GetValue<string>());
    }

    // A plain command that needs a player, as the samples' world commands do. Registered by a mod, so the reset between tests removes it.
    private void RegisterPlayerOnly() => As(NewMod("here"), () =>
        Commands.Register("here", c =>
        {
            if (c.Source.Player.IsNone || Arg.PositionOf(c.Source.Player) is not { } at) throw new CommandException("only a player in the world can do this");
            c.Reply($"{c.Source.Name} at {at.X}");
        }));

    private JsonNode RunFile(string name, string text)
    {
        var dir = Path.Combine(Root, "control", "console");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".cmd"), text);
        Assert.Equal(1, ConsoleControl.Poll(dir));
        return JsonNode.Parse(File.ReadAllText(Path.Combine(dir, name + ".result.json")))!;
    }

    [Fact]
    public void Console_folder_acts_as_the_local_player_on_a_hosting_game()
    {
        RegisterPlayerOnly();
        Commands.Register("whoami", c => c.Reply($"{c.Source} host={c.Source.IsHostConsole}"));
        Commands.Register("secret", c => c.Reply("42"), CommandPermission.Console);
        ConsoleControl.LocalHost = () => Alder.Entity;  // a hosting game: its local player is Alder, in the world
        var doc = RunFile("hosted", """
            whoami
            here
            secret
            #as console
            here
            """);
        var results = doc["results"]!.AsArray();
        Assert.Equal("console as Alder (entity 1) host=True", results[0]!["output"]![0]!.GetValue<string>());
        Assert.True(results[1]!["ok"]!.GetValue<bool>());
        Assert.Equal("Alder at 100", results[1]!["output"]![0]!.GetValue<string>());
        Assert.True(results[2]!["ok"]!.GetValue<bool>());  // the console's rights: a console-only command runs
        Assert.Equal("console as Alder (entity 1)", results[2]!["source"]!.GetValue<string>());
        Assert.False(results[3]!["ok"]!.GetValue<bool>());  // #as console: the plain console again, which has no player
        Assert.Equal("console console", results[3]!["source"]!.GetValue<string>());
        Assert.Equal("only a player in the world can do this", results[3]!["error"]!.GetValue<string>());
        Assert.True(Backend.Logged("Info: command /here by console as Alder (entity 1): ok"));
        Assert.True(Backend.Logged("Warn: command /here by console console: only a player in the world can do this"));
    }

    [Fact]
    public void Typed_commands_see_the_hosts_player_through_selectors()
    {
        var target = new AttributeCommands();
        As(NewMod("attr"), () => Commands.RegisterAll(target));
        ConsoleControl.LocalHost = () => Alder.Entity;
        var doc = RunFile("selectors", "all @s\nheal @s 5\n");
        var results = doc["results"]!.AsArray();
        Assert.Equal("Alder", results[0]!["output"]![0]!.GetValue<string>());
        Assert.Equal("healed Alder by 5", results[1]!["output"]![0]!.GetValue<string>());
    }

    [Fact]
    public void Console_folder_stays_the_console_without_a_hosts_player_in_the_world()
    {
        RegisterPlayerOnly();
        // a dedicated server (no local player), and a hosting game whose player isn't in the world yet
        foreach (var host in new[] { EntityId.None, new EntityId(9) })
        {
            ConsoleControl.LocalHost = () => host;
            var doc = RunFile($"plain{host.Value}", "here\n");
            var r = doc["results"]![0]!;
            Assert.Equal("console console", r["source"]!.GetValue<string>());
            Assert.False(r["ok"]!.GetValue<bool>());
            Assert.False(doc["ok"]!.GetValue<bool>());
        }
        Assert.False(CommandSource.Console.IsHostConsole);
        Assert.True(Backend.Logged("Warn: command /here by console console: only a player in the world can do this"));
        Assert.False(Backend.Logged("command /here by console console: ok"));
    }

    [Fact]
    public void A_hosts_console_keeps_the_consoles_rights()
    {
        var host = CommandSource.HostConsole(Alan.Entity, "Alan");  // Alan is no admin as a player
        Assert.True(host.IsPlayer && host.IsHostConsole && host.IsAdmin);
        Assert.Equal(Alan.Entity, host.Player);
        Assert.Equal(PermissionSubjectKind.Console, host.Subject.Kind);
        Commands.Register("secret", c => c.Reply("42"), CommandPermission.Console);
        Assert.True(Commands.Execute(host, "secret").Ok);
        Assert.True(Commands.Execute(CommandSource.ForPlayer(Alan.Entity, "Alan"), "secret").Denied);
    }

    [Fact]
    public async Task The_log_line_says_what_an_async_command_ended_with()
    {
        using var target = new AsyncCommands();

        var refused = Run("refuse");
        Assert.False(refused.Ok);
        Assert.Equal("only a player in the world can do this", refused.Error);
        Assert.True(Backend.Logged("Warn: command /refuse by console console: only a player in the world can do this"));

        var slow = Run("slow");
        var slowFail = Run("slowfail");
        Assert.True(slow.Ok && slow.Completion is { IsCompleted: false });
        Assert.False(Backend.Logged("command /slow by console console"));  // nothing said before it ends
        target.Gate.SetResult();
        var done = await slow.Completion!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var failed = await slowFail.Completion!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(done.Ok);
        Assert.Equal(["done"], done.Output);
        Assert.True(Backend.Logged("Info: command /slow by console console: ok"));
        Assert.False(failed.Ok);
        Assert.Equal("refused later", failed.Error);
        Assert.True(Backend.Logged("Warn: command /slowfail by console console: refused later"));
        Assert.False(Backend.Logged("command /slowfail by console console: ok"));
    }

    [Fact]
    public async Task Console_folder_waits_for_commands_still_running()
    {
        using var target = new AsyncCommands();
        var dir = Path.Combine(Root, "control", "console");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "w.cmd"), "slow\nslowfail\n");
        Assert.Equal(1, ConsoleControl.Poll(dir));
        var result = Path.Combine(dir, "w.result.json");
        Assert.False(File.Exists(result));  // still running: no result yet
        target.Gate.SetResult();
        for (var i = 0; i < 500 && !File.Exists(result); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);  // the commands' continuations run on the test's scheduler
            ConsoleControl.Poll(dir);
        }
        var doc = JsonNode.Parse(File.ReadAllText(result))!;
        var results = doc["results"]!.AsArray();
        Assert.Equal("done", results[0]!["output"]![0]!.GetValue<string>());
        Assert.True(results[0]!["ok"]!.GetValue<bool>());
        Assert.False(results[1]!["ok"]!.GetValue<bool>());
        Assert.Equal("refused later", results[1]!["error"]!.GetValue<string>());
        Assert.False(doc["ok"]!.GetValue<bool>());
    }

    [Fact]
    public void Console_folder_marks_a_command_still_running_after_the_wait()
    {
        Assert.Null(Commands.Find("slow"));
        Assert.Null(Commands.Find("slowfail"));
        Assert.Null(Commands.Find("refuse"));
        using var stuck = new AsyncCommands();
        var dir = Path.Combine(Root, "control", "console");
        Directory.CreateDirectory(dir);
        ConsoleControl.WaitForRunning = TimeSpan.Zero;
        File.WriteAllText(Path.Combine(dir, "s.cmd"), "slow\n");
        ConsoleControl.Poll(dir);
        var late = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "s.result.json")))!;
        Assert.True(late["results"]![0]!["running"]!.GetValue<bool>());
    }

    [Fact]
    public void Shared_command_is_Kiln_s_and_stays_while_a_mod_asks_for_it()
    {
        var built = 0;
        var removed = 0;
        var ranAs = new List<string>();
        LiteralNode Tree()
        {
            built++;
            return Commands.Literal("creature").Executes(c => ranAs.Add(HostAccess.Current?.Info.Id ?? "kiln"))
                .Then(Commands.Literal("set").Then(Commands.Argument("value", Arg.Word()).Executes(c => c.Reply("set " + c.Get<string>("value")))));
        }
        CommandRegistration Ask(ModContext mod) =>
            As(mod, () => Commands.RegisterShared("creature", Tree, CommandPermission.Admin, "creatures", () => removed++));

        var elite = NewMod("elite");
        var rules = NewMod("rules");
        var first = Ask(elite);
        var second = Ask(rules);
        Assert.Equal(1, built);  // one command, however many mods ask
        var info = Commands.Find("creature")!;
        Assert.Equal("kiln", info.Owner);
        Assert.Equal("kiln.command.creature", info.PermissionNode);
        Assert.Same(info, first.Info);
        Assert.Same(info, second.Info);
        Assert.Equal("kiln", Permissions.Find("kiln.command.creature")!.Owner);
        Assert.Equal(["set x"], Run("creature set x").Output);
        As(rules, () => Run("creature"));  // run from a mod's code, the handler still runs as Kiln
        Assert.Equal(["kiln"], ranAs);
        Assert.False(Run("creature", CommandSource.ForPlayer(new EntityId(2))).Ok);  // Admin level

        elite.Retire();  // the mod that asked first unloads: the command and its node stay for the other one
        Assert.NotNull(Commands.Find("creature"));
        Assert.NotNull(Permissions.Find("kiln.command.creature"));
        Assert.Equal(0, removed);
        first.Dispose();  // after its mod's unload: no effect
        Assert.NotNull(Commands.Find("creature"));

        second.Dispose();  // the last one lets go
        Assert.Null(Commands.Find("creature"));
        Assert.Equal(1, removed);
        second.Dispose();
        Assert.Equal(1, removed);

        var again = Ask(NewMod("later"));  // asked again: added again
        Assert.Equal(2, built);
        Assert.NotNull(Commands.Find("creature"));
        again.Dispose();
        Assert.Null(Commands.Find("creature"));
    }

    [Fact]
    public void Shared_command_counts_registrations_and_keeps_its_name()
    {
        var mod = NewMod("twice");
        CommandRegistration Ask() =>
            As(mod, () => Commands.RegisterShared("build", () => Commands.Literal("build").Executes(c => c.Reply("ok")), CommandPermission.Admin));
        var a = Ask();
        var b = Ask();
        a.Dispose();
        Assert.True(Run("build").Ok);  // one registration still holds it
        b.Dispose();
        Assert.False(Run("build").Found);

        // another mod's command of that name: neither takes the other's
        var other = NewMod("other");
        As(other, () => Commands.Register("build", c => c.Reply("mine")));
        var e = Assert.Throws<InvalidOperationException>(() => Ask());
        Assert.Contains("already registered by other", e.Message);
        other.Retire();
        Ask();
        var e2 = Assert.Throws<InvalidOperationException>(() => As(NewMod("third"), () => Commands.Register("build", c => c.Reply("theirs"))));
        Assert.Contains("already registered by kiln", e2.Message);
        Assert.Equal(["ok"], Run("build").Output);
        mod.Retire();  // both of its registrations go with it
        Assert.Null(Commands.Find("build"));
    }

    // Chat.Dispatch returns true when kiln.chat must not hand the line to the game (it was eaten).
    private static bool Typed(string text) => Chat.Dispatch(new ChatMessage(1, null, 0x41, text, Commands.IsCommandLine(text)));

    private void ChatJson(string? json)
    {
        var path = Path.Combine(Root, "config", "chat.json");
        if (json is null) File.Delete(path);
        else File.WriteAllText(path, json);
    }

    [Fact]
    public void Unknown_slash_lines_pass_through_by_default()
    {
        var mod = NewMod("chatmod");
        As(mod, () => Commands.Register("echo", c => c.Reply("echo"), CommandPermission.Everyone, "<words...>", "echoes", "ec"));
        Assert.Equal(UnknownCommandPolicy.PassThrough, Commands.UnknownCommands);
        Assert.False(Typed("/lua print('hi')"));  // EMF Lua, Shroudtopia, Flame, a native mod: theirs, untouched
        Assert.False(Typed("/st-warp 1 2 3"));
        Assert.False(Typed("hello all"));
        // Kiln's commands, by name and alias, are eaten as before
        Assert.True(Typed("/echo a"));
        Assert.True(Typed("/EC a"));
        Assert.True(Typed("/help"));
        Assert.True(Typed("/?"));
        // unknown commands from the console or code are still errors: only chat lines pass through
        Assert.False(Run("lua print('hi')").Found);
        Assert.StartsWith("Unknown command '/lua'", Run("lua print('hi')").Error);
    }

    [Fact]
    public void A_known_command_with_bad_arguments_still_gets_its_usage_error()
    {
        var mod = NewMod("attr");
        As(mod, () => Commands.RegisterAll(new AttributeCommands()));
        var executed = new List<CommandExecutedEvent>();
        Events.On<CommandExecutedEvent>(executed.Add);
        Assert.True(Typed("/pick blue"));  // eaten, and the usage error goes to the player
        var r = Assert.Single(executed).Result;
        Assert.True(r.Found);
        Assert.False(r.Ok);
        Assert.Contains("Usage: /pick", r.Error);
    }

    [Fact]
    public void Kilns_unknown_command_reply_is_an_opt_in_server_setting()
    {
        // kiln/config/chat.json "unknownCommands": "reply": Kiln eats the line (and says "Unknown command")
        ChatJson("""{ "unknownCommands": "reply" }""");
        Assert.Equal(UnknownCommandPolicy.Reply, Commands.UnknownCommands);
        Assert.True(Typed("/lua print('hi')"));
        Assert.True(Backend.Logged("unknown commands get Kiln's reply"));

        // the file wins over code; "pass-through" spellings are accepted
        Commands.UnknownCommands = UnknownCommandPolicy.Reply;
        ChatJson("""{ "unknownCommands": "pass-through" }""");
        File.SetLastWriteTimeUtc(Path.Combine(Root, "config", "chat.json"), DateTime.UtcNow.AddSeconds(1));
        Assert.Equal(UnknownCommandPolicy.PassThrough, Commands.UnknownCommands);
        Assert.False(Typed("/lua print('hi')"));

        // without the key, code decides (a mod may still choose Kiln's reply), and the default is pass-through
        ChatJson("{}");
        File.SetLastWriteTimeUtc(Path.Combine(Root, "config", "chat.json"), DateTime.UtcNow.AddSeconds(2));
        Assert.True(Typed("/lua print('hi')"));
        Commands.UnknownCommands = UnknownCommandPolicy.PassThrough;
        Assert.False(Typed("/lua print('hi')"));

        // a bad value is reported and ignored
        ChatJson("""{ "unknownCommands": "eat" }""");
        File.SetLastWriteTimeUtc(Path.Combine(Root, "config", "chat.json"), DateTime.UtcNow.AddSeconds(3));
        Assert.Equal(UnknownCommandPolicy.PassThrough, Commands.UnknownCommands);
        Assert.True(Backend.Logged("not \"eat\"; ignored"));
        ChatJson(null);
    }

    [Fact]
    public void Tokenizer_is_unchanged()
    {
        Assert.True(Commands.DoubledPrefixAvailable);
        Assert.True(Capabilities.Is("chat.double_prefix"));
        Assert.Equal(["a b", "say \"hi\"", "c\\d"], Commands.Tokenize(@"a\ b ""say \""hi\"""" c\\d"));
        Assert.Equal(["abc de"], Commands.Tokenize("ab'c d'e"));
        Assert.True(Commands.IsCommandLine("/help") && !Commands.IsCommandLine("//x") && !Commands.IsCommandLine("/ x"));
        var mod = NewMod("double-prefix");
        As(mod, () => Commands.Register("x", _ => { }));
        Assert.False(Commands.IsCommandLine("//x")); // a normal /x does not claim ordinary //x chat
        As(mod, () => Commands.Register("/x", _ => { }, aliases: ["/xx"]));
        Assert.True(Commands.IsCommandLine("//X") && Commands.IsCommandLine("//xx"));
        mod.Retire();
        Assert.False(Commands.IsCommandLine("//x"));
    }

    [Fact]
    public void Doubled_prefix_names_and_aliases_execute_with_distinct_permission_nodes()
    {
        var mod = NewMod("prefixer");
        As(mod, () =>
        {
            Commands.Register("set", c => c.Reply("normal"), CommandPermission.Admin, aliases: ["/adminset"]);
            Commands.Register("/set", c => c.Reply(c.Label + ":" + c.Arg(0)), aliases: ["/s"]);
            Commands.Register("echo", c => c.Reply("alias"), aliases: ["/ec"]);
        });
        Assert.Equal(["/S:stone"], Run("//S stone").Output);
        Assert.Equal(["alias"], Run("//ec").Output);
        Assert.True(Run("//set stone", CommandSource.ForPlayer(Alan.Entity, Alan.Name)).Ok);
        Assert.True(Run("/set", CommandSource.ForPlayer(Alan.Entity, Alan.Name)).Denied);
        Assert.True(Run("//adminset", CommandSource.ForPlayer(Alan.Entity, Alan.Name)).Denied);
        Assert.Equal("prefixer.command./set", Commands.Find("/s")!.PermissionNode);
        Assert.NotNull(Permissions.Find("prefixer.command./set"));
        Assert.True(Typed("//s stone"));
        Assert.Throws<InvalidOperationException>(() => As(NewMod("otherprefix"), () => Commands.Register("/s", _ => { })));
        mod.Retire();
        Assert.False(Typed("//s stone"));
    }

    [Fact]
    public void Typed_double_prefix_commands_keep_arguments_completion_and_subcommand_permissions()
    {
        var mod = NewMod("prefix-tree");
        As(mod, () => Commands.Register(Commands.Literal("/tree").Alias("/tr")
            .Then(Commands.Argument("amount", Arg.Int(1, 10)).Executes(c => c.Reply(c.Get<int>("amount").ToString())))
            .Then(Commands.Literal("secret").Requires(CommandPermission.Admin).Executes(c => c.Reply("secret")))));
        Assert.Equal(["3"], Run("//tr 3").Output);
        Assert.False(Run("//tree 100").Ok);
        Assert.True(Run("//tree secret", CommandSource.ForPlayer(Alan.Entity, Alan.Name)).Denied);
        Assert.NotNull(Permissions.Find("prefix-tree.command./tree.secret"));
        var completion = Commands.Complete(CommandSource.Console, "//t");
        Assert.Equal(1, completion.Start);
        Assert.Contains("/tree", completion.Suggestions);
        Assert.Contains("//tree", Commands.Find("/tree")!.UsageLines.Select(l => Commands.Prefix + l).First());
    }

    [Fact]
    public void Unregistered_double_slash_chat_stays_exact_even_with_unknown_command_replies()
    {
        Commands.UnknownCommands = UnknownCommandPolicy.Reply;
        var seen = new List<string>();
        using var observer = Events.On<ChatMessageEvent>(e => seen.Add(e.Text));
        const string line = "//not-registered  untouched ";
        Assert.False(Commands.IsCommandLine(line));
        Assert.False(Typed(line));
        Assert.Equal([line], seen);
        Assert.False(Typed("//"));
        Assert.False(Typed("///set"));
        foreach (var name in new[] { "/", "//set", "set/mid", "/set/mid" })
        {
            Assert.Throws<ArgumentException>(() => Commands.Register(name, _ => { }));
            Assert.Throws<ArgumentException>(() => Commands.Literal("safe").Alias(name));
        }
    }

    [Fact]
    public void A_held_double_prefix_row_refuses_only_leading_slash_registrations_with_its_reason()
    {
        Assert.True(Commands.DoubledPrefixAvailable);
        var mod = NewMod("prefix-held");
        Capabilities.Report("chat.double_prefix", CapabilityState.Unavailable, CapabilityReason.Policy, "held for test");
        try
        {
            Assert.False(Commands.DoubledPrefixAvailable);
            var error = Assert.Throws<KilnUnavailableException>(() => As(mod, () => Commands.Register("/held", _ => { })));
            Assert.Contains("held for test", error.Message);
            Assert.Null(Commands.Find("/held"));
            As(mod, () => Commands.Register("plainheld", c => c.Reply("ok")));
            Assert.True(Run("/plainheld").Ok);
        }
        finally { Capabilities.Report("chat.double_prefix", CapabilityState.Available); }
    }

    [Fact]
    public void Console_files_keep_every_double_slash_line_a_comment_even_when_it_names_a_registered_command()
    {
        var ran = 0;
        As(NewMod("prefix-file"), () =>
        {
            Commands.Register("/set", c => ran++);
            Commands.Register("probe", c => c.Reply("probe"));
        });
        var doc = RunFile("double-prefix", "// a comment\n//set the time\n//SET stone\n//not-registered\nprobe\n");
        var result = Assert.Single(doc["results"]!.AsArray());
        Assert.Equal("probe", result!["line"]!.GetValue<string>());
        Assert.Equal("probe", result["output"]![0]!.GetValue<string>());
        Assert.Equal(0, ran);
    }

    private sealed class FirstMountCommands
    {
        [Command("mount", Aliases = ["mt"])]
        public string Call() => "first";
    }

    private sealed class SecondMountCommands
    {
        [Command("mount", Aliases = ["mt"])]
        public string Call() => "second";

        [Command("mount status")]
        public string Status() => "second-status";
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void RegisterDupFirst() => Commands.Register("dupplain", c => c.Reply("one"), aliases: "dp");

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void RegisterDupSecond() => Commands.Register(Commands.Literal("dupplain").Alias("dp").Executes(c => c.Reply("two")));

    [Fact]
    public void Duplicate_command_root_warns_once_naming_both_places_and_keeps_the_later_winner()
    {
        var mod = NewMod("dupmod");
        // One RegisterAll with several methods sharing a root is a single registration: no warning.
        As(mod, () => Commands.RegisterAll(new SecondMountCommands()));
        Assert.DoesNotContain(Backend.Lines, l => l.Contains("registered twice"));
        mod.Retire();

        // Reloading the mod retires the old registration first: no warning.
        mod = NewMod("dupmod");
        As(mod, () => Commands.RegisterAll(new FirstMountCommands()));
        Assert.DoesNotContain(Backend.Lines, l => l.Contains("registered twice"));

        // Registering the same root again (with a shared alias too) logs one warning naming both types; second wins.
        As(mod, () => Commands.RegisterAll(new SecondMountCommands()));
        var attrWarns = Backend.Lines.Where(l => l.Contains("Warn:") && l.Contains("command '/mount' registered twice")).ToList();
        var attrWarn = Assert.Single(attrWarns);
        Assert.Contains("dupmod (CommandsTests.SecondMountCommands)", attrWarn);
        Assert.Contains("dupmod (CommandsTests.FirstMountCommands.Call)", attrWarn);
        Assert.Equal(["second"], Run("/mount").Output);
        Assert.Equal(["second-status"], Run("/mount status").Output);

        // Plain/typed duplicate root from two methods in the same mod: one warning naming both callers; second wins.
        As(mod, () =>
        {
            RegisterDupFirst();
            RegisterDupSecond();
        });
        var callWarns = Backend.Lines.Where(l => l.Contains("Warn:") && l.Contains("command '/dupplain' registered twice")).ToList();
        var callWarn = Assert.Single(callWarns);
        Assert.Contains("dupmod (CommandsTests.RegisterDupSecond)", callWarn);
        Assert.Contains("dupmod (CommandsTests.RegisterDupFirst)", callWarn);
        Assert.Equal(["two"], Run("/dupplain").Output);
    }

    private static void NamedDupHandlerA(CommandContext c) => c.Reply("named-a");
    private static void NamedDupHandlerB(CommandContext c) => c.Reply("named-b");

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static CommandRegistration RegisterInlinedNamedDup(string name, CommandHandler handler) =>
        Commands.Register(name, handler);

    [Fact]
    public void Duplicate_command_root_warns_once_per_clash_normalizes_case_and_skips_clean_replaces()
    {
        var mod = NewMod("dupclean");

        // Clean Dispose or Unregister before re-registering: zero warnings.
        As(mod, () =>
        {
            var r = Commands.Register("cleanreplace", c => c.Reply("v1"));
            r.Dispose();
            Commands.Register("cleanreplace", c => c.Reply("v2"));
            Assert.True(Commands.Unregister("cleanreplace"));
            Commands.Register("cleanreplace", c => c.Reply("v3"));
        });
        Assert.DoesNotContain(Backend.Lines, l => l.Contains("registered twice"));
        Assert.Equal(["v3"], Run("/cleanreplace").Output);

        // Named handlers through an aggressively inlined helper still name the handlers (no stack walk required),
        // normalize mixed-case command names to lowercase, and warn only once for repeated identical clashes.
        As(mod, () =>
        {
            RegisterInlinedNamedDup("CaseClash", NamedDupHandlerA);
            RegisterInlinedNamedDup("CASECLASH", NamedDupHandlerB);
            RegisterInlinedNamedDup("CaseClash", NamedDupHandlerB);
            RegisterInlinedNamedDup("caseclash", NamedDupHandlerB);
        });
        var caseWarns = Backend.Lines.Where(l => l.Contains("Warn:") && l.Contains("command '/caseclash' registered twice")).ToList();
        Assert.Equal(2, caseWarns.Count);
        Assert.Contains("dupclean (CommandsTests.NamedDupHandlerB) replaces dupclean (CommandsTests.NamedDupHandlerA)", caseWarns[0]);
        Assert.Contains("dupclean (CommandsTests.NamedDupHandlerB) replaces dupclean (CommandsTests.NamedDupHandlerB)", caseWarns[1]);
        // Never logs un-normalized uppercase command name.
        Assert.DoesNotContain(Backend.Lines, l => l.Contains("'/CASECLASH'") || l.Contains("'/CaseClash'"));

        // Handlerless typed tree still warns cleanly without a stack walk.
        As(mod, () =>
        {
            Commands.Register(Commands.Literal("emptyroot"));
            Commands.Register(Commands.Literal("EmptyRoot"));
        });
        var emptyWarn = Assert.Single(Backend.Lines, l => l.Contains("Warn:") && l.Contains("command '/emptyroot' registered twice"));
        Assert.Contains("dupclean (", emptyWarn);
    }
}
