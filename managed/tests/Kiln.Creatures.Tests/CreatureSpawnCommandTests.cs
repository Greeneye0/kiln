// SPDX-License-Identifier: MIT
// Unit tests for built-in /creature registration and /creature spawn <template> [count] [player] (plus x y z forms).
using Xunit;
using Kiln;
using Kiln.TestKit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]  // KilnHarness, Events, Lifecycle and the backends are static

namespace Kiln.CreaturesTests;

public sealed class CreatureSpawnCommandTests
{
    public sealed class EmptyTestMod : Mod { }

    private static (KilnHarness Kiln, FakePlayer Ada) Start(bool joinAda = true)
    {
        var kiln = new KilnHarness();
        kiln.Spawned.AddTemplate("Animal_Wolf_T1", TemplateKind.Creature, "Wolf");
        kiln.Spawned.AddTemplate("Enemy_Vukah_Melee", TemplateKind.Creature, "Vukah Melee");
        kiln.Spawned.AddTemplate("Enemy_Vukah_Archer", TemplateKind.Creature, "Vukah Archer");
        var ada = joinAda
            ? kiln.Players.Join("Ada", 76561198000000401, PlayerPermissions.KickBan, position: new WorldPosition(10, 0, 10))
            : null!;
        kiln.Step(2);
        return (kiln, ada);
    }

    private static string Said(CommandResult r) =>
        string.Join("\n", r.Error is null ? r.Output : r.Output.Append(r.Error));

    private static double DistanceXZ(WorldPosition a, WorldPosition b)
    {
        var dx = a.X - b.X;
        var dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dz * dz);
    }

    [Fact]
    public void Creature_command_is_registered_at_boot_without_any_mod_and_persists_after_mod_unload()
    {
        var (kiln, ada) = Start();
        using var _ = kiln;

        var info = kiln.Run(() => Commands.Find("creature"));
        Assert.NotNull(info);
        Assert.Equal("kiln", info!.Owner);
        Assert.Equal(CommandPermission.Admin, info.Permission);
        Assert.Equal("kiln.command.creature", info.PermissionNode);

        // A mod calling CreatureAdminCommands.Register() shares Kiln's registration; disposing or unloading never removes it.
        var mod = kiln.Load<EmptyTestMod>(new ModManifest("creature-cmd-holder"));
        kiln.Step();
        var reg1 = kiln.As(mod, () => CreatureAdminCommands.Register());
        Assert.Same(info, reg1.Info);
        reg1.Dispose();
        Assert.Same(info, kiln.Run(() => Commands.Find("creature")));

        var reg2 = kiln.As(mod, () => CreatureAdminCommands.Register());
        Assert.Same(info, reg2.Info);
        kiln.Unload(mod);
        kiln.Step();
        Assert.Same(info, kiln.Run(() => Commands.Find("creature")));

        var res = kiln.RunCommand(ada, "creature spawn Animal_Wolf_T1");
        Assert.True(res.Ok, Said(res));
        Assert.Single(kiln.Spawned.All);
    }

    [Fact]
    public void Animals_shows_the_kind_only_when_it_adds_to_the_name()
    {
        var (kiln, ada) = Start();
        using var _ = kiln;
        var g = new FakeAnimalGame();
        var goat = g.Animal(1, (int)AnimalKind.Goat);
        g.Components[(goat.Value, AnimalComponents.UsedItem)] = BitConverter.GetBytes(3759274245u);
        g.Animal(2, (int)AnimalKind.SandDigger);
        g.Animal(3, kind: 255);
        var previous = AnimalCaps.Game;
        try
        {
            AnimalCaps.Game = g;
            var result = kiln.RunCommand(ada, "creature animals");
            Assert.True(result.Ok, Said(result));
            Assert.Contains("Common Goat (Goat): needs", Said(result));
            Assert.Contains("Sand Digger: needs", Said(result));
            Assert.Contains("Animal 3: needs", Said(result));
        }
        finally { AnimalCaps.Game = previous; }
    }

    [Fact]
    public void Help_and_tab_completion_expose_spawn_syntax_and_live_suggestions()
    {
        var (kiln, ada) = Start();
        using var _ = kiln;

        var mod = kiln.Load<EmptyTestMod>(new ModManifest("creature-variant-holder"));
        kiln.Step();
        kiln.As(mod, () => CreatureVariants.Register(new CreatureVariant { Id = "wolf_alpha", Base = "Animal_Wolf_T1" }));

        var bob = kiln.Players.Join("Bob", 76561198000000402, position: new WorldPosition(50, 0, 50));
        kiln.Step();

        var helpRoot = kiln.RunCommand(ada, "help creature");
        Assert.True(helpRoot.Ok, Said(helpRoot));
        Assert.Contains("creature spawn <template> [count] [player]", Said(helpRoot));

        var helpSpawn = kiln.RunCommand(ada, "help creature spawn");
        Assert.True(helpSpawn.Ok, Said(helpSpawn));
        Assert.Contains("creature spawn <template> [count] [player]", Said(helpSpawn));

        var tplAll = kiln.Run(() => Commands.Complete(CommandSource.ForPlayer(ada.Entity, ada.Name), "/creature spawn ").Suggestions);
        Assert.Contains("Animal_Wolf_T1", tplAll);
        Assert.Contains("Enemy_Vukah_Melee", tplAll);
        Assert.Contains("wolf_alpha", tplAll);

        var tplPrefix = kiln.Run(() => Commands.Complete(CommandSource.ForPlayer(ada.Entity, ada.Name), "/creature spawn En").Suggestions);
        Assert.Contains("Enemy_Vukah_Melee", tplPrefix);
        Assert.DoesNotContain("Animal_Wolf_T1", tplPrefix);

        var tplSubstring = kiln.Run(() => Commands.Complete(CommandSource.ForPlayer(ada.Entity, ada.Name), "/creature spawn vukah").Suggestions);
        Assert.Contains("Enemy_Vukah_Melee", tplSubstring);

        var afterTemplate = kiln.Run(() => Commands.Complete(CommandSource.ForPlayer(ada.Entity, ada.Name), "/creature spawn Animal_Wolf_T1 ").Suggestions);
        Assert.Contains("Ada", afterTemplate);
        Assert.Contains(bob.Name, afterTemplate);

        var afterCount = kiln.Run(() => Commands.Complete(CommandSource.ForPlayer(ada.Entity, ada.Name), "/creature spawn Animal_Wolf_T1 3 Bo").Suggestions);
        Assert.Equal(["Bob"], afterCount);
    }

    [Fact]
    public void Spawn_template_only_spawns_one_near_calling_player_using_name_display_or_guid()
    {
        var (kiln, ada) = Start();
        using var _ = kiln;
        var wolfGuid = kiln.Run(() => Spawn.Lookup("Animal_Wolf_T1")!.Id);

        var r1 = kiln.RunCommand(ada, "creature spawn Animal_Wolf_T1");
        Assert.True(r1.Ok, Said(r1));
        var r2 = kiln.RunCommand(ada, "creature spawn animal_wolf_t1");
        Assert.True(r2.Ok, Said(r2));
        var r3 = kiln.RunCommand(ada, "creature spawn Wolf");
        Assert.True(r3.Ok, Said(r3));
        var r4 = kiln.RunCommand(ada, $"creature spawn {wolfGuid:D}");
        Assert.True(r4.Ok, Said(r4));

        Assert.Equal(4, kiln.Spawned.All.Count);
        foreach (var spawned in kiln.Spawned.All)
        {
            Assert.Equal("Animal_Wolf_T1", spawned.Template);
            Assert.Equal("admin", spawned.Tag);
            var dist = DistanceXZ(spawned.SpawnPosition, new WorldPosition(10, 0, 10));
            Assert.InRange(dist, 1.5, 6.0);
        }
        Assert.Contains("Animal_Wolf_T1", Said(r1));
        Assert.Contains(kiln.Spawned.All[0].Entity.ToString(), Said(r1));
    }

    [Fact]
    public void Spawn_count_near_caller_spreads_creatures_around_without_stacking()
    {
        var (kiln, ada) = Start();
        using var _ = kiln;

        var res = kiln.RunCommand(ada, "creature spawn Animal_Wolf_T1 5");
        Assert.True(res.Ok, Said(res));
        Assert.Equal(5, kiln.Spawned.All.Count);

        var reply = Said(res);
        Assert.Contains("5", reply);
        Assert.Contains("Animal_Wolf_T1", reply);
        for (var i = 0; i < 5; i++)
        {
            Assert.Contains(kiln.Spawned.All[i].Entity.ToString(), reply);
            var dist = DistanceXZ(kiln.Spawned.All[i].SpawnPosition, new WorldPosition(10, 0, 10));
            Assert.InRange(dist, 1.5, 15.0);
            for (var j = i + 1; j < 5; j++)
            {
                var sep = DistanceXZ(kiln.Spawned.All[i].SpawnPosition, kiln.Spawned.All[j].SpawnPosition);
                Assert.True(sep > 0.5, $"spawn {i} and {j} stacked too closely ({sep:0.00} m)");
            }
        }
    }

    [Fact]
    public void Spawn_targeting_player_works_from_console_and_admin_across_player_forms()
    {
        var (kiln, ada) = Start();
        using var _ = kiln;
        const ulong aliceSteam = 76561198000000402;
        var alice = kiln.Players.Join("Alice", aliceSteam, position: new WorldPosition(100, 10, 200));
        var bob = kiln.Players.Join("Bob", 76561198000000403, position: new WorldPosition(300, 20, 400));
        kiln.Step();

        // /creature spawn <template> <count> <player> from dedicated server console
        var r1 = kiln.RunCommand("creature spawn Enemy_Vukah_Melee 3 Alice");
        Assert.True(r1.Ok, Said(r1));
        Assert.Contains("Alice", Said(r1));
        Assert.Equal(3, kiln.Spawned.All.Count);
        for (var i = 0; i < 3; i++)
        {
            Assert.InRange(DistanceXZ(kiln.Spawned.All[i].SpawnPosition, new WorldPosition(100, 10, 200)), 1.5, 15.0);
            Assert.Equal(10, kiln.Spawned.All[i].SpawnPosition.Y);
            for (var j = i + 1; j < 3; j++)
                Assert.True(DistanceXZ(kiln.Spawned.All[i].SpawnPosition, kiln.Spawned.All[j].SpawnPosition) > 0.5);
        }

        // /creature spawn <template> <player> by case-insensitive name, SteamID64, and #entityId
        var r2 = kiln.RunCommand("creature spawn Animal_Wolf_T1 alice");
        Assert.True(r2.Ok, Said(r2));
        Assert.InRange(DistanceXZ(kiln.Spawned.All[3].SpawnPosition, new WorldPosition(100, 10, 200)), 1.5, 6.0);

        var r3 = kiln.RunCommand($"creature spawn Animal_Wolf_T1 {aliceSteam}");
        Assert.True(r3.Ok, Said(r3));
        Assert.InRange(DistanceXZ(kiln.Spawned.All[4].SpawnPosition, new WorldPosition(100, 10, 200)), 1.5, 6.0);

        var r4 = kiln.RunCommand($"creature spawn Animal_Wolf_T1 #{bob.Entity.Value}");
        Assert.True(r4.Ok, Said(r4));
        Assert.InRange(DistanceXZ(kiln.Spawned.All[5].SpawnPosition, new WorldPosition(300, 20, 400)), 1.5, 6.0);

        // /creature spawn <template> <count> <numeric entity id> and unique prefix
        var r5 = kiln.RunCommand($"creature spawn Animal_Wolf_T1 2 {bob.Entity.Value}");
        Assert.True(r5.Ok, Said(r5));
        Assert.Equal(8, kiln.Spawned.All.Count);
        Assert.InRange(DistanceXZ(kiln.Spawned.All[6].SpawnPosition, new WorldPosition(300, 20, 400)), 1.5, 15.0);
        Assert.InRange(DistanceXZ(kiln.Spawned.All[7].SpawnPosition, new WorldPosition(300, 20, 400)), 1.5, 15.0);

        // Admin Ada spawning near Bob spawns near Bob (300, 20, 400), not near Ada (10, 0, 10)
        var r6 = kiln.RunCommand(ada, "creature spawn Animal_Wolf_T1 Al");
        Assert.True(r6.Ok, Said(r6));
        Assert.InRange(DistanceXZ(kiln.Spawned.All[8].SpawnPosition, new WorldPosition(100, 10, 200)), 1.5, 6.0);

        var r7 = kiln.RunCommand(ada, "creature spawn Enemy_Vukah_Archer 2 Bob");
        Assert.True(r7.Ok, Said(r7));
        Assert.InRange(DistanceXZ(kiln.Spawned.All[9].SpawnPosition, new WorldPosition(300, 20, 400)), 1.5, 15.0);
        Assert.InRange(DistanceXZ(kiln.Spawned.All[10].SpawnPosition, new WorldPosition(300, 20, 400)), 1.5, 15.0);
    }

    [Fact]
    public void Spawn_with_explicit_coordinates_preserves_single_and_counted_x_y_z_forms()
    {
        var (kiln, ada) = Start();
        using var _ = kiln;

        var r1 = kiln.RunCommand("creature spawn Enemy_Vukah_Melee 10 20 30");
        Assert.True(r1.Ok, Said(r1));
        Assert.Equal(new WorldPosition(10, 20, 30), kiln.Spawned.All[0].SpawnPosition);

        var r2 = kiln.RunCommand("creature spawn Animal_Wolf_T1 3 40 5 60");
        Assert.True(r2.Ok, Said(r2));
        Assert.Equal(4, kiln.Spawned.All.Count);
        for (var i = 1; i < 4; i++)
        {
            Assert.Equal(5, kiln.Spawned.All[i].SpawnPosition.Y);
            Assert.InRange(DistanceXZ(kiln.Spawned.All[i].SpawnPosition, new WorldPosition(40, 5, 60)), 1.0, 15.0);
            for (var j = i + 1; j < 4; j++)
                Assert.True(DistanceXZ(kiln.Spawned.All[i].SpawnPosition, kiln.Spawned.All[j].SpawnPosition) > 0.5);
        }

        // Relative tilde coordinates still work for in-game callers.
        var r3 = kiln.RunCommand(ada, "creature spawn Enemy_Vukah_Archer ~5 ~2 ~-5");
        Assert.True(r3.Ok, Said(r3));
        Assert.Equal(new WorldPosition(15, 2, 5), kiln.Spawned.All[4].SpawnPosition);

        // Negative coordinates (without and with count, plus decimals) must not be swallowed by <count>.
        var r4 = kiln.RunCommand("creature spawn Enemy_Vukah_Melee -10 20 -30");
        Assert.True(r4.Ok, Said(r4));
        Assert.Equal(new WorldPosition(-10, 20, -30), kiln.Spawned.All[5].SpawnPosition);

        var r5 = kiln.RunCommand("creature spawn Animal_Wolf_T1 3 -10 20 -30");
        Assert.True(r5.Ok, Said(r5));
        Assert.Equal(9, kiln.Spawned.All.Count);
        for (var i = 6; i < 9; i++)
        {
            Assert.Equal(20, kiln.Spawned.All[i].SpawnPosition.Y);
            Assert.InRange(DistanceXZ(kiln.Spawned.All[i].SpawnPosition, new WorldPosition(-10, 20, -30)), 1.0, 15.0);
        }

        var r6 = kiln.RunCommand("creature spawn Enemy_Vukah_Archer -10.5 20.25 -30.75");
        Assert.True(r6.Ok, Said(r6));
        Assert.Equal(new WorldPosition(-10.5, 20.25, -30.75), kiln.Spawned.All[9].SpawnPosition);
    }

    [Fact]
    public void Spawn_supports_at_s_for_player_and_rejects_at_s_from_console()
    {
        var (kiln, ada) = Start();
        using var _ = kiln;

        var r1 = kiln.RunCommand(ada, "creature spawn Animal_Wolf_T1 @s");
        Assert.True(r1.Ok, Said(r1));
        Assert.Single(kiln.Spawned.All);
        Assert.InRange(DistanceXZ(kiln.Spawned.All[0].SpawnPosition, new WorldPosition(10, 0, 10)), 1.5, 6.0);

        var r2 = kiln.RunCommand(ada, "creature spawn Animal_Wolf_T1 2 @s");
        Assert.True(r2.Ok, Said(r2));
        Assert.Equal(3, kiln.Spawned.All.Count);

        var badConsole = kiln.RunCommand("creature spawn Animal_Wolf_T1 @s");
        Assert.False(badConsole.Ok);
        Assert.Contains("@s", Said(badConsole));
        Assert.Equal(3, kiln.Spawned.All.Count);
    }

    [Fact]
    public void Spawn_rejects_excessive_counts_without_hanging_server_tick()
    {
        var (kiln, ada) = Start();
        using var _ = kiln;

        foreach (var hugeCmd in new[]
                 {
                     "creature spawn Animal_Wolf_T1 101",
                     "creature spawn Animal_Wolf_T1 1000 10 20 30",
                     "creature spawn Animal_Wolf_T1 1000000",
                     "creature spawn Animal_Wolf_T1 2147483647 Alice",
                 })
        {
            var res = kiln.RunCommand(ada, hugeCmd);
            Assert.False(res.Ok, hugeCmd);
            Assert.Contains("100", Said(res));
        }

        Assert.Empty(kiln.Spawned.All);
    }

    [Fact]
    public void Spawn_supports_quoted_names_with_spaces_numeric_player_names_and_multi_ring_groups()
    {
        var (kiln, ada) = Start();
        using var _ = kiln;
        kiln.Players.Join("Big Boss", 76561198000000410, position: new WorldPosition(200, 5, 200));
        kiln.Players.Join("42", 76561198000000411, position: new WorldPosition(300, 5, 300));
        kiln.Step();

        var r1 = kiln.RunCommand(ada, "creature spawn \"Vukah Melee\"");
        Assert.True(r1.Ok, Said(r1));
        Assert.Equal("Enemy_Vukah_Melee", kiln.Spawned.All[0].Template);

        var r2 = kiln.RunCommand("creature spawn Animal_Wolf_T1 2 \"Big Boss\"");
        Assert.True(r2.Ok, Said(r2));
        Assert.InRange(DistanceXZ(kiln.Spawned.All[1].SpawnPosition, new WorldPosition(200, 5, 200)), 1.5, 15.0);
        Assert.InRange(DistanceXZ(kiln.Spawned.All[2].SpawnPosition, new WorldPosition(200, 5, 200)), 1.5, 15.0);

        var r3 = kiln.RunCommand("creature spawn Animal_Wolf_T1 1 42");
        Assert.True(r3.Ok, Said(r3));
        Assert.InRange(DistanceXZ(kiln.Spawned.All[3].SpawnPosition, new WorldPosition(300, 5, 300)), 1.5, 6.0);

        // Multi-ring group (> 16 creatures) spreads into second ring without overlap.
        var r4 = kiln.RunCommand("creature spawn Animal_Wolf_T1 18 500 10 500");
        Assert.True(r4.Ok, Said(r4));
        Assert.Equal(22, kiln.Spawned.All.Count);
        Assert.Contains("18 total", Said(r4));
        for (var i = 4; i < 22; i++)
            for (var j = i + 1; j < 22; j++)
                Assert.True(DistanceXZ(kiln.Spawned.All[i].SpawnPosition, kiln.Spawned.All[j].SpawnPosition) > 0.5);
    }

    [Fact]
    public void Spawn_handles_total_and_partial_spawn_failures_cleanly()
    {
        var (kiln, ada) = Start();
        using var _ = kiln;

        // Total failure (0 spawned).
        kiln.Capabilities.Override("spawn.create", false);
        var zero = kiln.RunCommand(ada, "creature spawn Animal_Wolf_T1 3");
        Assert.False(zero.Ok);
        Assert.Empty(kiln.Spawned.All);
        kiln.Capabilities.ClearOverride("spawn.create");

        // Partial failure mid-loop: 2 succeed before spawn.create turns off; error reports how many spawned.
        var seen = 0;
        var mod = kiln.Load<EmptyTestMod>(new ModManifest("spawn-fail-mid"));
        kiln.Step();
        kiln.As(mod, () => Events.On<EntitySpawnedEvent>(_ =>
        {
            if (++seen >= 2) kiln.Capabilities.Override("spawn.create", false);
        }));

        var partial = kiln.RunCommand(ada, "creature spawn Animal_Wolf_T1 5");
        Assert.False(partial.Ok);
        Assert.Equal(2, kiln.Spawned.All.Count);
        Assert.Contains("2 of 5", Said(partial));
        Assert.Contains(kiln.Spawned.All[0].Entity.ToString(), Said(partial));
        Assert.Contains(kiln.Spawned.All[1].Entity.ToString(), Said(partial));
    }

    [Fact]
    public void Spawn_reports_incomplete_coordinates_and_unavailable_suggestions_cleanly()
    {
        var (kiln, ada) = Start();
        using var _ = kiln;

        var incomplete = kiln.RunCommand(ada, "creature spawn Animal_Wolf_T1 10 20");
        Assert.False(incomplete.Ok);
        Assert.Contains("coordinates", Said(incomplete), StringComparison.OrdinalIgnoreCase);

        var incompleteTilde = kiln.RunCommand(ada, "creature spawn Animal_Wolf_T1 10 ~20");
        Assert.False(incompleteTilde.Ok);
        Assert.Contains("coordinates", Said(incompleteTilde), StringComparison.OrdinalIgnoreCase);

        // Tab completion never throws even when Spawn/Players/Creatures capabilities are overridden off.
        kiln.Capabilities.Override("kiln.spawn", false);
        kiln.Capabilities.Override("kiln.players", false);
        kiln.Capabilities.Override("kiln.creatures", false);
        var tplSugg = kiln.Run(() => Commands.Complete(CommandSource.ForPlayer(ada.Entity, ada.Name), "/creature spawn ").Suggestions);
        var plrSugg = kiln.Run(() => Commands.Complete(CommandSource.ForPlayer(ada.Entity, ada.Name), "/creature spawn Wolf ").Suggestions);
        Assert.NotNull(tplSugg);
        Assert.NotNull(plrSugg);
    }

    [Fact]
    public void Spawn_validates_permissions_counts_templates_players_and_console_position_cleanly()
    {
        var (kiln, _) = Start(joinAda: false);
        using var _ = kiln;
        var alice = kiln.Players.Join("Alice", 76561198000000402, position: new WorldPosition(100, 10, 200));
        kiln.Players.Join("Alex", 76561198000000403, position: new WorldPosition(110, 10, 210));
        kiln.Players.Join("GhostPos", 76561198000000404, position: null);
        kiln.Step();

        // Non-admin player is denied.
        var denied = kiln.RunCommand(alice, "creature spawn Animal_Wolf_T1");
        Assert.False(denied.Ok);
        Assert.Empty(kiln.Spawned.All);

        // Console without player or coordinates is refused clearly.
        var noTarget1 = kiln.RunCommand("creature spawn Animal_Wolf_T1");
        Assert.False(noTarget1.Ok);
        Assert.Contains("player", Said(noTarget1), StringComparison.OrdinalIgnoreCase);

        var noTarget2 = kiln.RunCommand("creature spawn Animal_Wolf_T1 3");
        Assert.False(noTarget2.Ok);
        Assert.Contains("player", Said(noTarget2), StringComparison.OrdinalIgnoreCase);

        // Non-positive count rejected cleanly in every position.
        foreach (var badCountCmd in new[]
                 {
                     "creature spawn Animal_Wolf_T1 0",
                     "creature spawn Animal_Wolf_T1 -1",
                     "creature spawn Animal_Wolf_T1 0 Alice",
                     "creature spawn Animal_Wolf_T1 -2 10 20 30",
                 })
        {
            var bad = kiln.RunCommand(alice.SourceWithAdminForTest(), badCountCmd);
            Assert.False(bad.Ok, badCountCmd);
            Assert.Contains("at least 1", Said(bad), StringComparison.OrdinalIgnoreCase);
        }

        // Unknown template fails cleanly and includes close suggestions.
        var badTpl = kiln.RunCommand("creature spawn Enemy_Vukah_Meele Alice");
        Assert.False(badTpl.Ok);
        Assert.Contains("Enemy_Vukah_Melee", Said(badTpl));

        // Unknown, ambiguous, and position-less player errors.
        var unknownPlayer = kiln.RunCommand("creature spawn Animal_Wolf_T1 NoSuchPlayer");
        Assert.False(unknownPlayer.Ok);
        Assert.Contains("NoSuchPlayer", Said(unknownPlayer));

        var unknownPlayerWithCount = kiln.RunCommand("creature spawn Animal_Wolf_T1 2 NoSuchPlayer");
        Assert.False(unknownPlayerWithCount.Ok);
        Assert.Contains("NoSuchPlayer", Said(unknownPlayerWithCount));

        var ambiguousPlayer = kiln.RunCommand("creature spawn Animal_Wolf_T1 Al");
        Assert.False(ambiguousPlayer.Ok);
        Assert.Contains("Alice", Said(ambiguousPlayer));
        Assert.Contains("Alex", Said(ambiguousPlayer));

        var missingPos = kiln.RunCommand("creature spawn Animal_Wolf_T1 GhostPos");
        Assert.False(missingPos.Ok);
        Assert.Contains("position", Said(missingPos), StringComparison.OrdinalIgnoreCase);

        Assert.Empty(kiln.Spawned.All);
    }
}

internal static class TestPlayerSourceExtensions
{
    public static CommandSource SourceWithAdminForTest(this FakePlayer p) =>
        CommandSource.Remote($"test:{p.Name}", admin: true);
}
