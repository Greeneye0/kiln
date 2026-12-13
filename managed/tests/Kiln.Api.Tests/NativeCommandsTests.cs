// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Api.Tests;

/// <summary>Commands that native owners declare through kiln.chat.commands: mirrored into the managed registry, run through
/// it with Kiln's permission rule, answered later or at once, refused on a name clash.</summary>
public sealed class NativeCommandsTests : KilnTest
{
    private const uint Line = 0, Done = 1, Refused = 2, Failed = 3;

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

    private ulong _revision = 1;
    private IReadOnlyList<NativeCommand> _declared = [];
    private readonly List<NativeCommandRun> _runs = [];
    private Func<NativeCommandRun, int> _dispatch;
    private readonly ServerPhase _phase = Lifecycle.Phase;

    public NativeCommandsTests()
    {
        Arg.OnlinePlayers = () => [Alder, Alan];
        Permissions.FindPlayer = e => e.Value switch { 1 => Alder, 2 => Alan, _ => null };
        Permissions.FindPlayerBySteamId = id => id == Alder.SteamId ? Alder : id == Alan.SteamId ? Alan : null;
        Lifecycle.Phase = ServerPhase.Running;
        _dispatch = r => { _runs.Add(r); return 0; };
        NativeCommands.SnapshotOverride = () => (_revision, _declared);
        NativeCommands.DispatchOverride = r => _dispatch(r);
    }

    public override void Dispose()
    {
        Lifecycle.Phase = _phase;
        Commands.KnownModNameOverride = null;
        base.Dispose();
    }

    private static NativeCommand Cmd(string name, ulong owner = 7, string ownerId = "emf:alpha", string description = "does it",
        string usage = "<a>", bool players = false) => new(owner, ownerId, name, description, usage, players);

    private void Declare(params NativeCommand[] commands)
    {
        _declared = commands;
        _revision++;
        NativeCommands.Tick();
    }

    private static Task<CommandResult> Ended(CommandResult r) =>
        r.Completion!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    private static CommandResult Run(string line, CommandSource? source = null) => Commands.Execute(source ?? CommandSource.Console, line);

    [Fact]
    public void A_declared_command_is_an_ordinary_command()
    {
        Declare(Cmd("Heal", description: "heals you", usage: "<amount>", players: true), Cmd("emf.reload"));
        var heal = Commands.Find("heal");
        Assert.NotNull(heal);
        Assert.Equal("heal", heal.Name);
        Assert.Equal("emf:alpha", heal.Owner);
        Assert.Equal("emf:alpha.command.heal", heal.PermissionNode);
        Assert.Equal(CommandPermission.Everyone, heal.Permission);
        Assert.Equal("heals you", heal.Description);
        Assert.Equal("<amount>", heal.Usage);
        Assert.Equal(CommandPermission.Admin, Commands.Find("emf.reload")!.Permission);
        Assert.NotNull(Permissions.Find("emf:alpha.command.heal"));
        Assert.Contains(Commands.Describe().OfType<System.Text.Json.Nodes.JsonObject>(), j => (string?)j["name"] == "heal");
        Assert.Contains(Commands.List(), i => i.Name == "emf.reload");
        Assert.Equal("Alpha (EMF)", Commands.OwnerDisplayName(heal));
        var help = Run("help");
        Assert.Contains(help.Output, l => l.Contains("heal", StringComparison.Ordinal));
    }

    [Fact]
    public void A_native_commands_owner_is_named_never_shown_as_its_id()
    {
        // sweep s4 D1: the mod Kiln knows by the owner id gives its name; otherwise one is made from the id.
        Commands.KnownModNameOverride = id => id switch { "emf:alpha" => "Alpha Teleports", "emf:same" => "emf:same", _ => null };
        Declare(Cmd("heal"), Cmd("warp", owner: 8, ownerId: "emf:beta_mod"), Cmd("glow", owner: 9, ownerId: "kiln.shroud-lights"),
            Cmd("echo2", owner: 10, ownerId: "emf:same"), Cmd("pack", owner: 11, ownerId: "shroudforge:stone-walls"));
        Assert.Equal("Alpha Teleports", Commands.OwnerDisplayName(Commands.Find("heal")!));
        Assert.Equal("Beta Mod (EMF)", Commands.OwnerDisplayName(Commands.Find("warp")!));
        Assert.Equal("Kiln Shroud Lights", Commands.OwnerDisplayName(Commands.Find("glow")!));
        Assert.Equal("Same (EMF)", Commands.OwnerDisplayName(Commands.Find("echo2")!));  // a known name that is only the id
        Assert.Equal("Stone Walls (ShroudForge)", Commands.OwnerDisplayName(Commands.Find("pack")!));
        Assert.Equal("emf:beta_mod", Commands.Find("warp")!.Owner);  // the id itself is unchanged
        Commands.KnownModNameOverride = _ => throw new InvalidOperationException("no mod list");
        Assert.Equal("Alpha (EMF)", Commands.OwnerDisplayName(Commands.Find("heal")!));
    }

    [Fact]
    public void A_command_of_a_gone_owner_names_the_owner_in_words()
    {
        Declare(Cmd("echo"));
        _dispatch = _ => 6;  // revoked
        var result = Run("echo one");
        Assert.False(result.Ok);
        Assert.Contains("Alpha (EMF) is gone", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("emf:alpha", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_gets_the_line_the_source_and_an_answer_at_once()
    {
        Declare(Cmd("echo"));
        _dispatch = r =>
        {
            _runs.Add(r);
            NativeCommands.Answer(r.Id, Line, "first\nsecond");
            NativeCommands.Answer(r.Id, Done, "");
            return 0;
        };
        var result = Run("/ECHO one \"two three\"  four");
        Assert.True(result.Ok, result.Text);
        Assert.Equal(["first", "second"], result.Output);
        var run = Assert.Single(_runs);
        Assert.Equal("echo", run.Command.Name);
        Assert.Equal("one \"two three\"  four", run.Args);
        Assert.Equal(CommandSourceKind.Console, run.Source);
        Assert.True(run.Admin);
        Assert.Equal(7ul, run.Command.Owner);
    }

    [Fact]
    public async Task A_run_may_answer_in_a_later_step()
    {
        Declare(Cmd("nslow"));
        var result = Run("nslow now");
        Assert.True(result.Ok);
        Assert.NotNull(result.Completion);
        Assert.False(result.Completion!.IsCompleted);
        var id = Assert.Single(_runs).Id;
        NativeCommands.Answer(id, Line, "step one");
        Assert.False(result.Completion.IsCompleted);
        NativeCommands.Answer(id, Done, "");
        Assert.True(result.Completion.IsCompleted);
        var end = await Ended(result);
        Assert.True(end.Ok, end.Text);
        Assert.Equal(["step one"], end.Output);
        NativeCommands.Answer(id, Line, "too late");  // dropped: the run has ended
        Assert.Equal(["step one"], (await Ended(result)).Output);
    }

    [Theory]
    [InlineData(Refused)]
    [InlineData(Failed)]
    public async Task A_refusal_or_failure_tells_the_sender_why(uint kind)
    {
        Declare(Cmd("nslow"));
        var later = Run("nslow");
        Assert.False(later.Completion!.IsCompleted);
        NativeCommands.Answer(_runs[0].Id, kind, "the world it was meant for is gone");
        var end = await Ended(later);
        Assert.False(end.Ok);
        Assert.Equal("the world it was meant for is gone", end.Error);
        _dispatch = r =>
        {
            NativeCommands.Answer(r.Id, kind, "not now");
            return 0;
        };
        var at_once = Run("nslow");
        Assert.False(at_once.Ok);
        Assert.Equal("not now", at_once.Error);
    }

    [Theory]
    [InlineData(2, "not available any more")]
    [InlineData(3, "no world is running here")]
    [InlineData(7, "see the server log")]
    public void A_dispatch_that_does_not_start_fails_the_command(int rc, string text)
    {
        Declare(Cmd("nslow"));
        _dispatch = _ => rc;
        var result = Run("nslow");
        Assert.False(result.Ok);
        Assert.Contains(text, result.Error, StringComparison.Ordinal);
        Assert.Null(result.Completion);
    }

    [Fact]
    public void Kilns_permission_rule_decides_first()
    {
        Declare(Cmd("admin_only"), Cmd("for_all", players: true));
        var alder = CommandSource.ForPlayer(Alder.Entity, Alder.Name);
        var alan = CommandSource.ForPlayer(Alan.Entity, Alan.Name);
        _dispatch = r =>
        {
            _runs.Add(r);
            NativeCommands.Answer(r.Id, Done, "");
            return 0;
        };
        Assert.True(Run("admin_only", alder).Ok);
        var denied = Run("admin_only", alan);
        Assert.True(denied.Denied);
        Assert.True(Run("for_all", alan).Ok);
        Assert.Equal(2, _runs.Count);  // the denied run never reached the owner
        Assert.Equal(CommandSourceKind.Player, _runs[1].Source);
        Assert.Equal(Alan.Entity.Value, _runs[1].Entity);
        Assert.False(_runs[1].Admin);
        Assert.True(_runs[0].Admin);
        // permissions.json style grants work on the node
        Permissions.SetPlayerNode(Alan.SteamId, "emf:alpha.command.admin_only", true);
        Assert.True(Run("admin_only", alan).Ok);
    }

    [Fact]
    public void A_change_of_revision_adds_replaces_and_removes()
    {
        Declare(Cmd("one"), Cmd("two"));
        Assert.NotNull(Commands.Find("one"));
        var before = Commands.Find("two");
        Declare(Cmd("two", description: "changed"), Cmd("three"));
        Assert.Null(Commands.Find("one"));
        Assert.Equal("changed", Commands.Find("two")!.Description);
        Assert.NotSame(before, Commands.Find("two"));
        Assert.NotNull(Commands.Find("three"));
        // the same revision reads nothing
        _declared = [Cmd("four")];
        NativeCommands.Tick();
        Assert.Null(Commands.Find("four"));
        Assert.NotNull(Commands.Find("three"));
        // the owner retires: its declarations are gone with the next revision
        Declare();
        Assert.Null(Commands.Find("two"));
        Assert.Null(Commands.Find("three"));
    }

    [Fact]
    public void A_name_another_command_has_is_refused_with_a_logged_reason_and_tried_again()
    {
        var mod = NewMod("legacy");
        As(mod, () => Commands.Register("heal", c => c.Reply("mod's"), CommandPermission.Everyone));
        Declare(Cmd("heal"), Cmd("other"));
        Assert.Equal("legacy", Commands.Find("heal")!.Owner);  // the mod's command is untouched
        Assert.NotNull(Commands.Find("other"));
        Assert.Contains(Backend.Lines, l => l.Contains("/heal of emf:alpha is not available", StringComparison.Ordinal) &&
                                           l.Contains("already registered by legacy", StringComparison.Ordinal));
        Assert.Equal(["mod's"], Run("heal").Output);
        var lines = Backend.Lines.Count(l => l.Contains("/heal of emf:alpha", StringComparison.Ordinal));
        NativeCommands.Tick();
        Assert.Equal(lines, Backend.Lines.Count(l => l.Contains("/heal of emf:alpha", StringComparison.Ordinal)));  // told once
        // the mod's command goes: the native one takes the name at the next tick
        mod.Retire();
        NativeCommands.Tick();
        Assert.Equal("emf:alpha", Commands.Find("heal")!.Owner);
    }

    [Fact]
    public void A_step_with_nothing_to_do_allocates_nothing_after_other_commands_come()
    {
        long now = 0;
        NativeCommands.Now = () => now;
        Declare(Cmd("one"), Cmd("slow"));
        var result = Run("slow");  // an open run: every step checks its deadline
        // a mod's command comes after the mirror read the declarations: every step asks whether a refused name could retry
        As(NewMod("later"), () => Commands.Register("later", c => c.Reply("x"), CommandPermission.Everyone));
        for (var i = 0; i < 100; i++) NativeCommands.Tick();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++) NativeCommands.Tick();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.False(result.Completion!.IsCompleted);
        Assert.NotNull(Commands.Find("one"));
    }

    [Fact]
    public void A_host_command_cannot_silently_replace_a_native_owner()
    {
        Declare(Cmd("reserved"));
        Assert.Throws<InvalidOperationException>(() => Commands.Register("reserved", c => c.Reply("other")));
        Assert.Equal("emf:alpha", Commands.Find("reserved")!.Owner);
    }

    [Fact]
    public void Two_native_owners_with_one_name_the_first_keeps_it()
    {
        Declare(Cmd("shared", 7, "emf:alpha"), Cmd("Shared", 8, "emf:beta"));
        Assert.Equal("emf:alpha", Commands.Find("shared")!.Owner);
        Assert.Contains(Backend.Lines, l => l.Contains("/Shared of emf:beta is not available", StringComparison.Ordinal));
        Declare(Cmd("shared", 8, "emf:beta"));  // the first owner retires
        Assert.Equal("emf:beta", Commands.Find("shared")!.Owner);
    }

    [Fact]
    public async Task The_owner_sees_its_declared_spelling_and_a_run_that_never_ends_times_out()
    {
        var now = 1_000L;
        NativeCommands.Now = () => now;
        NativeCommands.RunTimeout = TimeSpan.FromSeconds(5);
        Declare(Cmd("NSlow"));
        var result = Run("nSLoW");
        Assert.Equal("NSlow", _runs[0].Command.Name);
        Assert.False(result.Completion!.IsCompleted);
        now += 4 * System.Diagnostics.Stopwatch.Frequency;
        NativeCommands.Tick();
        Assert.False(result.Completion.IsCompleted);
        now += 2 * System.Diagnostics.Stopwatch.Frequency;
        NativeCommands.Tick();
        var end = await Ended(result);
        Assert.False(end.Ok);
        Assert.Contains("did not answer in time", end.Error, StringComparison.Ordinal);
        NativeCommands.Answer(_runs[0].Id, Line, "late");  // dropped
    }

    [Fact]
    public async Task A_reply_after_the_deadline_cannot_win_before_the_next_tick()
    {
        long now = 0;
        NativeCommands.Now = () => now;
        Declare(Cmd("delayed"));
        var result = Run("delayed");
        now += 31 * System.Diagnostics.Stopwatch.Frequency;
        NativeCommands.Answer(_runs[0].Id, Line, "late");
        NativeCommands.Answer(_runs[0].Id, Done, "");
        NativeCommands.Tick();
        var end = await Ended(result);
        Assert.False(end.Ok);
        Assert.Empty(end.Output);
        Assert.Contains("did not answer in time", end.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_reply_kinds_do_not_claim_success()
    {
        Declare(Cmd("unexpected"));
        var result = Run("unexpected");
        NativeCommands.Answer(_runs[0].Id, 42, "");
        Assert.False((await Ended(result)).Ok);
    }

    [Fact]
    public async Task A_world_that_stops_ends_the_open_runs()
    {
        NativeCommands.Start();
        Declare(Cmd("nslow"));
        var result = Run("nslow");
        Assert.False(result.Completion!.IsCompleted);
        Events.Post(new ServerStoppingEvent(1, "test"));
        var end = await Ended(result);
        Assert.False(end.Ok);
        Assert.Equal("the world it was meant for is gone", end.Error);
    }

    [Fact]
    public async Task Answers_from_another_thread_wait_for_the_tick()
    {
        Declare(Cmd("nslow"));
        var result = Run("nslow");
        var id = _runs[0].Id;
        Backend.TickThread = false;
        NativeCommands.Answer(id, Line, "from elsewhere");
        NativeCommands.Answer(id, Done, "");
        Assert.False(result.Completion!.IsCompleted);
        Backend.TickThread = true;
        NativeCommands.Tick();
        Assert.Equal(["from elsewhere"], (await Ended(result)).Output);
    }

    [Fact]
    public async Task A_tick_thread_final_reply_follows_queued_lines_even_when_the_world_pauses()
    {
        long now = 0;
        NativeCommands.Now = () => now;
        Declare(Cmd("slow"));
        var result = Run("slow");
        var id = Assert.Single(_runs).Id;
        Backend.TickThread = false;
        try { NativeCommands.Answer(id, Line, "first"); }
        finally { Backend.TickThread = true; }
        NativeCommands.Answer(id, Done, "");
        now += 31 * System.Diagnostics.Stopwatch.Frequency;
        NativeCommands.Tick();
        var end = await Ended(result);
        Assert.True(end.Ok, end.Error);
        Assert.Equal(["first"], end.Output);
    }

    [Fact]
    public void Without_the_native_table_nothing_is_mirrored()
    {
        NativeCommands.SnapshotOverride = null;
        NativeCommands.Tick();
        Assert.Null(Commands.Find("heal"));
    }

    [Fact]
    public void A_permission_node_is_always_one_the_permissions_take()
    {
        Assert.Equal("emf:my_mod.command.heal.all", NativeCommands.NodeOf(Cmd("Heal.All", ownerId: "emf:My Mod")));
        Assert.Equal("native.command.x", NativeCommands.NodeOf(Cmd("x", ownerId: "")));
        Assert.True(NativeCommands.NodeOf(Cmd("x", ownerId: new string('a', 300))).Length <= 128);
        // Empty words are no node: kiln.chat.commands and EMF take names with dots anywhere.
        Assert.Equal("emf:alpha.command.a.b", NativeCommands.NodeOf(Cmd("a..b")));
        Assert.Equal("emf:a.b.command.x", NativeCommands.NodeOf(Cmd(".x.", ownerId: "emf:a..b.")));
        Assert.Equal("native.command._", NativeCommands.NodeOf(Cmd("..", ownerId: "..")));
        foreach (var c in new[]
                 {
                     Cmd("Heal.All", ownerId: "emf:My Mod"), Cmd("a..b"), Cmd(".x"), Cmd("x."), Cmd("..", ownerId: ".."),
                     Cmd("x", ownerId: new string('a', 300)), Cmd(new string('n', 48), ownerId: string.Concat(Enumerable.Repeat("a.", 100))),
                 })
        {
            var node = NativeCommands.NodeOf(c);
            Assert.Equal(node, PermissionRules.Normalize(node));
        }
    }

    [Fact]
    public void An_odd_native_name_runs_for_a_player_without_a_permission_error()
    {
        Declare(Cmd("a..b", players: true));
        _dispatch = r =>
        {
            _runs.Add(r);
            NativeCommands.Answer(r.Id, Done, "");
            return 0;
        };
        var result = Run("a..b", CommandSource.ForPlayer(Alan.Entity, Alan.Name));
        Assert.True(result.Found);
        Assert.False(result.Denied, result.Error);
        Assert.True(result.Ok, result.Error);
        Assert.Single(_runs);
    }
}
