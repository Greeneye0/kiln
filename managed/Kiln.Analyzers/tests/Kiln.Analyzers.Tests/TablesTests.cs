// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Analyzers.Tests;

/// <summary>The generated tables (tools/gen-apis.sh) match what the services enforce.</summary>
public sealed class TablesTests
{
    [Theory]
    [InlineData("M:Kiln.Chat.Broadcast(System.String)")]              // Services.RequireTickThread
    [InlineData("M:Kiln.Combat.SetHealth(Kiln.EntityId,System.Int32)")]
    [InlineData("M:Kiln.Events.Post``1(``0)")]                         // Game.AssertTickThread
    // Creative effects (0.2.0-dev.31.2, Kiln.Rules): missing from the table until its regeneration for 0.2.0-dev.31.14
    [InlineData("M:Kiln.Creative.Effects(Kiln.EntityId)")]
    [InlineData("M:Kiln.Creative.SetEffect(Kiln.EntityId,System.String,System.Boolean)")]
    // Items.MoveChecked (0.2.0-dev.31.30, mod API 0.2.28): Services.RequireTickThread, missing until the table's
    // regeneration in its review
    [InlineData("M:Kiln.Items.MoveChecked(Kiln.EntityId,Kiln.InventorySlot,Kiln.EntityId,System.Int32,Kiln.InventorySlot)")]
    // Items.MoveWithin (0.2.0-dev.32.11): Services.RequireTickThread
    [InlineData("M:Kiln.Items.MoveWithin(Kiln.EntityId,Kiln.InventorySlot,Kiln.InventorySlot,System.Int32,Kiln.MoveOptions)")]
    public void Tick_thread_members(string id) => Assert.Contains(id, KilnApis.TickThread);

    [Theory]
    [InlineData("M:Kiln.Scheduler.Post(System.Action)")]               // the way back: any thread
    [InlineData("M:Kiln.Mods.Send(System.String,System.String,System.Object)")]
    [InlineData("M:Kiln.Logger.Info(System.String)")]
    [InlineData("M:Kiln.Game.AssertTickThread")]                       // the check itself
    public void Any_thread_members(string id) => Assert.DoesNotContain(id, KilnApis.TickThread);

    [Fact]
    public void Material_pool_result_define_is_in_the_generated_tick_thread_table()
    {
        Assert.Contains("M:Kiln.Blocks.Define(System.String,Kiln.BuildingMaterialPoolBlock,Kiln.DefinitionRegistrationOptions)",KilnApis.TickThread);
    }

    [Theory]
    [InlineData("P:Kiln.NoClip.Available", "rules.noclip")]                // => Capabilities.Is(Capability)
    [InlineData("P:Kiln.Items.Fuel.Available", "items.fuel")]              // => Can(Caps.Fuel) && ...
    [InlineData("P:Kiln.Time.WeatherChoiceAvailable", "time.weather_choose")]
    [InlineData("P:Kiln.ClientTime.Available", "time.client")]            // current native client snapshot, not table support
    [InlineData("P:Kiln.Time.Available", "kiln.time")]                     // => T != null, T from Services.Get("kiln.time")
    [InlineData("P:Kiln.Content.GameDataAvailable", "kiln.gamedata")]
    [InlineData("P:Kiln.Items.GearOptionsAvailable", "kiln.items")]        // => Available && ...
    [InlineData("P:Kiln.Build.Available", "kiln.build")]                   // => T != null, T => BuildNative.T
    [InlineData("P:Kiln.Content.Available", "kiln.content")]               // T from Backend.Current.Service("kiln.content")
    [InlineData("P:Kiln.World.SupportsTrackedWrites", "world.tracked_writes")] // not named ...Available: WorldCapabilities.Is(...)
    [InlineData("P:Kiln.Settings.Ready", "kiln.settings")]                 // => T != null && ...
    // 0.2.0-dev.31.13's APIs, in the table since its regeneration for 0.2.0-dev.31.14
    [InlineData("P:Kiln.Crosshair.Available", "kiln.client.crosshair")]    // => CrosshairNative.Members != null && Capabilities.Is(...)
    [InlineData("P:Kiln.Crosshair.Available", "client.crosshair")]
    [InlineData("P:Kiln.PadInput.Available", "kiln.ui.input")]             // UiNative.Input == null: false
    [InlineData("P:Kiln.Items.CheckedMovesAvailable", "items.move")]       // => Can(Caps.Move) && ... (0.2.0-dev.31.30)
    [InlineData("P:Kiln.Items.CheckedTakesAvailable", "kiln.items")]
    [InlineData("P:Kiln.Items.MovesWithinAvailable", "items.move")]        // => Can(Caps.Move) && ... (0.2.0-dev.32.11)
    [InlineData("P:Kiln.Attachments.RootAvailable", "attachments.root")]
    // dev.32 api-shape (docs lane C's C8): guarded the documented way, these still got KILN121
    [InlineData("P:Kiln.Registry.Registries.Available", "kiln.registry")]     // [CapabilityGuard]: the host's transport
    [InlineData("P:Kiln.Registry.Registries.Available", "kiln.registry.live")]
    [InlineData("P:Kiln.Registry.Registry.Available", "kiln.registry.live")]  // the older name: via Registries.Available
    [InlineData("P:Kiln.Registry.RegistryViews.Available", "kiln.registry.view")]
    [InlineData("P:Kiln.ItemCosts.StacksAvailable", "items.costs.exact")]  // => Runtime.StacksOn(), a seam asking the row
    [InlineData("P:Kiln.ItemCosts.WearAvailable", "items.costs.wear")]
    [InlineData("P:Kiln.Taming.Available", "taming.steps")]                // => TamingCaps.StepsOn() => Is(Capability)
    [InlineData("P:Kiln.NativeTaming.Available", "taming.native")]
    [InlineData("P:Kiln.Fishing.Available", "fishing.catch_count")]
    public void Capability_guards(string property, string row) =>
        Assert.Contains(KilnApis.CapabilityGuards, g => g.StartsWith(property + "=", StringComparison.Ordinal) && g.Substring(property.Length + 1).Split(',').Contains(row));

    [Theory]
    [InlineData("P:Kiln.Time.Ready")]           // the world's clock, not the service
    [InlineData("P:Kiln.Players.Count")]
    [InlineData("P:Kiln.Sound.Available")]      // ServerSide ? the relay : the local player: no row on both sides
    [InlineData("P:Kiln.GameFunctions.Available")]
    [InlineData("P:Kiln.Vfx.Available")]
    [InlineData("P:Kiln.ScreenEffects.Available")]
    [InlineData("P:Kiln.NewContent.Available")] // its summary names content.new; its code does not ask it
    [InlineData("P:Kiln.Attributes.Available")] // Ids(...) is not null: read from a table, not the table
    public void Not_capability_guards(string property) =>
        Assert.DoesNotContain(KilnApis.CapabilityGuards, g => g.StartsWith(property + "=", StringComparison.Ordinal));

    [Fact]
    public void Boot_members()
    {
        // KILN035: Config.Register has its own boot path (reads without writing); writes and Changed throw in OnBoot
        const string register = "M:Kiln.Config.Register``1(Kiln.ConfigKind,System.String)";
        Assert.Contains(register, KilnApis.BootWorks);
        Assert.Contains(register, KilnApis.TickThread);  // still KILN101 outside boot code
        Assert.DoesNotContain(register, KilnApis.BootRefused);
        Assert.Contains("M:Kiln.ConfigFile.add_Changed(System.Action{Kiln.ConfigChangedEvent})", KilnApis.BootRefused);
        Assert.Contains("M:Kiln.ConfigFile.Set(System.String,System.Object)", KilnApis.BootRefused);  // via TrySet
        Assert.DoesNotContain("M:Kiln.Config.RegisterWorld``1(System.String)", KilnApis.BootWorks);
    }

    [Fact]
    public void Services_are_the_managed_service_folders()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var repo = Directory.Exists(Path.Combine(root, "managed/services")) ? root : FindRepo();
        var folders = Directory.GetDirectories(Path.Combine(repo, "managed/services")).Select(Path.GetFileName)
            .Where(n => n!.StartsWith("Kiln.")).Select(n => n!.Substring(5)).OrderBy(n => n, StringComparer.Ordinal);
        Assert.Equal(folders, KilnApis.Services.OrderBy(n => n, StringComparer.Ordinal));
    }

    // dev.32 api-shape (C8): every public static bool *Available of Kiln's API is a guard of the table, or named here with why
    // it is none, so a new one cannot miss the table unseen (KILN121 would warn about code guarded the documented way).
    private static readonly Dictionary<string, string> NotGuards = new(StringComparer.Ordinal)
    {
        ["P:Kiln.Sound.Available"] = "one row on one side, another on the other (ServerSide ? relay : local)",
        ["P:Kiln.Voiceover.Available"] = "one row on one side, another on the other",
        ["P:Kiln.Voiceover.NarrationAvailable"] = "one row on one side, another on the other",
        ["P:Kiln.GameFunctions.Available"] = "a published community function can make the catalog available without the native service",
        ["P:Kiln.Vfx.Available"] = "one row on one side, another on the other",
        ["P:Kiln.ScreenEffects.Available"] = "one row on one side, another on the other",
        ["P:Kiln.NewContent.Available"] = "its summary names content.new; its code asks a table version, no row",
        ["P:Kiln.ActionSpeed.Available"] = "a native status read (kiln.combat.speed's parts: sequence, graph, wraps), no row",
        ["P:Kiln.Attributes.Available"] = "reads from a table (Ids(...) is not null), not the table",
        ["P:Kiln.Arsenals.Available"] = "its code asks no row the scan can show",
        // 0.2.0-dev.31.33's (INT3: merged under dev.32's rule): each answers its row through its own code, not a row lookup
        ["P:Kiln.Biomes.Available"] = "the map read (Map() is not null), behind terrain.biome_map; no row the scan can show",
        ["P:Kiln.PlayerHostility.Available"] = "kiln.combat.hostility's table and its wraps (combat.pvp), read from the table",
        ["P:Kiln.ServerUi.Available"] = "the server channel's own state (ui.server_windows), no row lookup",
        ["P:Kiln.VillagerCombat.Available"] = "three services' parts asked in its code (villagers.combat's reason), no single row",
        // 0.2.0-dev.31.35's (INT3f: merged under dev.32's rule)
        ["P:Kiln.Places.Available"] = "a managed table read (Table() is not null: the game's places through kiln.assets), no row lookup",
        // 1.0: world finds
        ["P:Kiln.WorldFinds.TerrainAvailable"] = "the game's shipped terrain data can be read here, no row lookup",
        ["P:Kiln.WorldFinds.WaterAvailable"] = "the game's shipped water data can be read here, no row lookup",
        // 0.2.0-dev.32.15's (int3215: ui-screen-rows)
        ["P:Kiln.Ui.GameScreenRows.Available"] = "true when any screen's row (ui.screen_rows.<screen>, from the native table's screens) is on, no single row; IsAvailable(screen) is the per-screen check",
        ["P:Kiln.ClientSkills.Available"] = "its code asks no row the scan can show",
        ["P:Kiln.ClientStations.Available"] = "a status read, no row",
        ["P:Kiln.Content.TextAvailable"] = "a capability state read, not Capabilities.Is",
        ["P:Kiln.Ecs.Available"] = "via World.Available in Kiln.Game (not scanned)",
        // 0.2.0-dev.32.37's (attr-core)
        ["P:Kiln.AttributeValues.Available"] = "a native status read (kiln.attributes: the groups read in a server world), no row",
        ["P:Kiln.Factions.Available"] = "its code asks no row the scan can show",
        ["P:Kiln.GameTree.Available"] = "a table or the SDK's bake (||)",
        ["P:Kiln.GameTypes.Components.Available"] = "a table's count, no row",
        ["P:Kiln.Gameplay.EntityEventsAvailable"] = "its code asks no row the scan can show",
        ["P:Kiln.Network.Available"] = "a test transport or the table (||)",
        ["P:Kiln.Offers.Available"] = "its code asks no row the scan can show",
        ["P:Kiln.OriginalCode.Available"] = "the exe image read, no row",
        ["P:Kiln.Pacing.Available"] = "a count of sites, no row",
        ["P:Kiln.Quests.Available"] = "always true (the engine is managed)",
        ["P:Kiln.Render.CameraAvailable"] = "a status read, no row",
        ["P:Kiln.Saves.SnapshotStagingAvailable"] = "a cached answer before the check",
        ["P:Kiln.Skills.Available"] = "always true (the tree runtime is managed)",
        ["P:Kiln.SteamMessages.Available"] = "its code asks no row the scan can show",
        ["P:Kiln.Texts.Available"] = "a managed table read, no row",
        ["P:Kiln.Ui.Menus.Available"] = "its code asks no row the scan can show",
        ["P:Kiln.Ui.Screens.Available"] = "its code asks no row the scan can show",
        ["P:Kiln.WorldTables.Available"] = "a merge state read, no row",
        // 0.2.0-dev.32.12's (freeze3212)
        ["P:Kiln.Client.ClipboardAvailable"] = "a game client with a system clipboard (ClipboardWriter.Available), no row lookup",
        ["P:Kiln.Map.GameMarkersAvailable"] = "kiln.map's state read (its hover flag, map.hover in its reason), no row lookup",
        ["P:Kiln.Map.LayersAvailable"] = "a client check and the kiln.ui table's version (MapLayersRuntime.Available), no row the scan can show",
        ["P:Kiln.Vfx.MoveAvailable"] = "one answer on each side: the relay's listeners on the server, kiln.vfx's move on a client",
        // 0.2.0-dev.32.37's (rel3237: pad-rumble-251): service and library checks; the APIs they answer carry no capability row
        ["P:Kiln.PadRumble.Available"] = "a client check, kiln.ui.input's rumble slots and a loaded XInput library, no row lookup",
        ["P:Kiln.Audio.GamepadVibrationAvailable"] = "a client check, kiln.audio's vibration report and the game's call found (its own status), no row lookup",
        // 0.2.0-dev.33.28's: as the vibration report above
        ["P:Kiln.Audio.GameSoundsAvailable"] = "kiln.audio's game-sound report asked once (its own answer: the game's sound calls found), no row lookup",
        // 0.2.0-dev.32.38's HUD arrangement: Register hands back an inert handle when the overlay is off, nothing throws
        ["P:Kiln.Hud.Available"] = "a client check and the overlay's own state (UiNative.Available, UiEngine.HudReady, no drawing-off reason), no row lookup",
        // impact-pool-116: the members carry impact.pool / impact.end; Available asks the pool itself (a server world running)
        ["P:Kiln.Abilities.Impacts.Available"] = "a native status read (kiln.abilities' impact_pool answers on the tick thread), no row lookup",
        // 0.2.0-dev.33.3's: each reads its native service's own status (the capability row is made from the same read), not the row
        ["P:Kiln.CreatureAttackSpeed.Available"] = "a native status read (kiln.combat.speed's creature parts: authority and ledger) and not a joined client, no row lookup",
        ["P:Kiln.CreatureAttackSpeed.PresentationAvailable"] = "a native status read (kiln.combat.speed's creature parts: authority, ledger and presentation), no row lookup",
        ["P:Kiln.Map.CanvasesAvailable"] = "kiln.map v5's map canvas status read (its state and reason, MapCanvasRuntime.Available), no row lookup",
        ["P:Kiln.Map.PanLimitsAvailable"] = "kiln.map v5's pan limit status read (its state and reason, MapPanRuntime.Available), no row lookup",
        // 0.2.0-dev.33.17's map add-ons (#329, #330): each reads its own state; the APIs carry no capability row
        ["P:Kiln.LocalJournal.Available"] = "kiln.knowledge's local-read table is present (KnowledgeNative.Local, 0.2.0-dev.33.17 or later); a watch's Status says whether this process can answer, no row lookup",
        ["P:Kiln.MapTerrain.Available"] = "a managed read of the game's map data (MapTerrainRuntime.Model: a client with the map textures in the expected form), no row lookup",
        // 1.0.0's client reads: each asks its own side, the APIs carry no capability row
        ["P:Kiln.Map.CanvasRotationAvailable"] = "kiln.map v5's canvas info read (MapCanvasRuntime.RotationAvailable: its can-turn flag), no row lookup",
        ["P:Kiln.LocalNpcDialogue.Available"] = "kiln.knowledge's NPC dialogue entries are in the table (KnowledgeNative.NpcDialogue), no row lookup",
        ["P:Kiln.MapCustomPins.Available"] = "a client check (MapCustomPinStore.IsClient), no row lookup",
        ["P:Kiln.ComboHandover.Available"] = "a native status read (kiln.combat.speed's combo parts: the handover check and the wraps), no row lookup",
        // 0.2.0-dev.33.34's night light: the client's two read kiln.nightlight's own status, the server's asks the channel or that status
        ["P:Kiln.ClientNightLight.Available"] = "a native status read (kiln.nightlight's read: the night light found on this client build), no row lookup",
        ["P:Kiln.ClientNightLight.FogGlowAvailable"] = "a native status read (kiln.nightlight's read: the fog glow found on this client build), no row lookup",
        ["P:Kiln.NightLight.Available"] = "either the relay channel is open or this game draws it itself (ClientNightLight.Available), and not a joined client: no single row",
        // boot resource copies (since mod API 0.2.80 (0.2.0-dev.33.37)): checks the native kiln.resource_copies service table directly (or a test stub), no row lookup
        ["P:Kiln.ResourceCopies.Available"] = "a native service lookup (kiln.resource_copies v1 or a test stub), no row lookup",
        // 1.0.0's containers that take only some items: the calls answer with a ContainerChange and never throw
        ["P:Kiln.GameFurniture.Available"] = "the answer of Offers.Available: its code asks no row the scan can show",
        ["P:Kiln.Containers.FiltersAvailable"] = "kiln.items' filter entries asked directly (ContainerRules.FiltersAvailable: why they are off, or null), no row lookup",
        ["P:Kiln.Map.HoldAvailable"] = "a native status read (kiln.map's kinds: the hold input found on this client build), no row lookup",
        ["P:Kiln.Map.MarkerSelectionAvailable"] = "a native status read (kiln.map's kinds: the marker read found on this client build), no row lookup",
    };

    [Fact]
    public void Every_public_Available_is_a_guard_or_named_as_none()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var repo = Directory.Exists(Path.Combine(root, "managed/services")) ? root : FindRepo();
        var available = new SortedSet<string>(StringComparer.Ordinal);
        var line = new System.Text.RegularExpressions.Regex(@"^(\[[A-Z0-9]+\])?static (?<type>[\w.]+)\.(?<name>\w*Available)\.get -> bool$");
        foreach (var file in Directory.EnumerateFiles(Path.Combine(repo, "managed"), "PublicAPI.*.txt", SearchOption.AllDirectories))
        {
            if (file.Replace('\\', '/').Contains("/tests/", StringComparison.Ordinal)) continue;
            foreach (var text in File.ReadLines(file))
                if (line.Match(text.Trim()) is { Success: true } m) available.Add($"P:{m.Groups["type"].Value}.{m.Groups["name"].Value}");
        }
        Assert.True(available.Count > 50, $"{available.Count} public *Available properties found under {repo}");
        var guards = KilnApis.CapabilityGuards.Select(g => g[..g.IndexOf('=')]).ToHashSet(StringComparer.Ordinal);
        var missing = available.Where(p => !guards.Contains(p) && !NotGuards.ContainsKey(p)).ToList();
        Assert.True(missing.Count == 0, "public *Available properties neither in KilnApis.CapabilityGuards (regenerate it: gen-apis.sh) nor named " +
            "in NotGuards with why: " + string.Join(", ", missing));
        var stale = NotGuards.Keys.Where(p => guards.Contains(p) || !available.Contains(p)).ToList();
        Assert.True(stale.Count == 0, "NotGuards rows that are guards now, or are no public API: " + string.Join(", ", stale));
    }

    private static string FindRepo([System.Runtime.CompilerServices.CallerFilePath] string self = "")
    {
        // from the test binaries, else from this source file (an --artifacts-path outside the tree)
        foreach (var start in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(self) ?? "" })
            for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "VERSION")) && Directory.Exists(Path.Combine(d.FullName, "managed/services"))) return d.FullName;
        var src = new FileInfo(typeof(TablesTests).Assembly.Location).Directory!.FullName;
        throw new DirectoryNotFoundException("repository root not found from " + src);
    }
}
