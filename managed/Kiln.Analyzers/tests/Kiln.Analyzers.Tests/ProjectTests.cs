// SPDX-License-Identifier: MIT
using Xunit;
using static Kiln.Analyzers.Tests.Harness;

namespace Kiln.Analyzers.Tests;

public sealed class AdvancedTests
{
    private static readonly ModProjectAnalyzer A = new();

    private const string Source = """
        public sealed class M : Mod
        {
            public override void OnLoad()
            {
                var a = Symbols.Get("game::Foo");
                var ok = Memory.TryRead<int>(a, out var v);
                Chat.Broadcast("not advanced");
            }
        }
        """;

    [Theory]
    [InlineData(null)]
    [InlineData("{ \"id\": \"m\" }")]
    [InlineData("{ \"advanced\": false }")]
    [InlineData("{ \"native\": false }")]
    [InlineData("{ \"native\": true }")]
    public async Task Native_apis_require_only_their_declared_services(string? manifest)
    {
        Ids(await Run(A, Source, Props(("KilnAdvanced", "false"), ("KilnServices", "Chat,Hooks")), manifest: manifest));
        Ids(await Run(A, Source, Props(("KilnServices", "Chat")), manifest: manifest), "KILN108");
    }
}

public sealed class ServicesTests
{
    private static readonly ModProjectAnalyzer A = new();

    [Fact]
    public async Task Service_types_need_their_KilnServices_entry()
    {
        var d = await Run(A, """
            using Kiln.Testing;
            public sealed class M : Mod
            {
                public override void OnLoad()
                {
                    Chat.Broadcast("listed");
                    Players.Joined += p => { };
                    Players.Left += p => { };
                    Combat.SetHealth(new EntityId(3), 5);
                }
                [KilnTest] public void T() { }
            }
            """, Props(("KilnServices", " chat ; combat")));
        Ids(d, "KILN108", "KILN108");
        Assert.Contains("Kiln.Players", d[0].GetMessage());
        Assert.Contains("Kiln.Testing", d[1].GetMessage());
    }

    [Fact]
    public async Task Sdk_comma_list()
    {
        Ids(await Run(A, "public sealed class M : Mod { public override void OnLoad() { Players.Joined += p => { }; Chat.Broadcast(\"x\"); } }",
            Props(("KilnServicesList", "Chat,Players"))));
    }

    [Fact]
    public async Task Color_is_core_and_a_tint_asks_for_no_Ui_service()
    {
        // Kiln.Color is Kiln.Api's since 0.2.0-dev.32.37 (it was Kiln.Ui's): VfxCarried.Tint under Vfx alone raised KILN108 for Ui (More Spells)
        const string tint = """
            public sealed class M : Mod
            {
                public override void OnLoad()
                {
                    var c = new Color(255, 64, 64).WithAlpha(200);
                    _ = VfxCarried.Tint(new EntityId(3), Color.Red);
                    _ = c.Rgba;
                }
            }
            """;
        Ids(await Run(A, tint, Props(("KilnServicesList", "Vfx"))));
        Assert.Equal("Kiln.Api", typeof(Color).Assembly.GetName().Name);
    }

    [Fact]
    public async Task Stations_names_the_stations_part_of_Kiln_Blocks()
    {
        // KilnServices "Stations" (0.2.0-dev.29.15): Stations and Bases without Blocks' defaults (side both, clients kiln)
        const string stations = """
            public sealed class M : Mod
            {
                public override void OnLoad()
                {
                    if (!Stations.Available || !Bases.Available) return;
                    var plan = new FillOptions { Crafts = 2, Mode = FillMode.Add };
                    Events.On<StationCraftedEvent>(e => { });
                    BaseId none = BaseId.None;
                }
            }
            """;
        Ids(await Run(A, stations, Props(("KilnServicesList", "Stations"))));
        Ids(await Run(A, stations, Props(("KilnServicesList", "Blocks"))));                  // Blocks covers them too, as before
        var d = await Run(A, stations, Props(("KilnServicesList", "Items")));
        Ids(d, "KILN108");
        Assert.Contains("Stations", d[0].GetMessage());
        // Blocks content under Stations alone: Blocks is asked for (its side and clients defaults matter there)
        d = await Run(A, "public sealed class M : Mod { public override void OnLoad() { Blocks.Define(\"chilled\", new StatusBlock { Name = \"Chilled\", Seconds = 8 }); } }",
            Props(("KilnServicesList", "Stations")));
        Ids(d, "KILN108");
        Assert.Contains("Blocks", d[0].GetMessage());
    }

    [Fact]
    public async Task Every_public_stations_type_is_covered_by_Stations()
    {
        // Each public type declared in managed/services/Kiln.Blocks/World/Stations (0.2.0-dev.29.16: BaseIdChange was
        // missing, so BasesChangedEvent.Changed under "Stations" alone raised KILN108 on BaseIdChange.Old)
        const string all = """
            public sealed class M : Mod
            {
                public override void OnLoad()
                {
                    Events.On<BasesChangedEvent>(e => { foreach (BaseIdChange c in e.Changed) { BaseId o = c.Old, n = c.New; } });
                    BaseInfo? bi = null; BaseAltar ba = default; CategoryChoice cc = default; IngredientOption io = default;
                    IngredientCategory? ic = null; StationStack ss = default; StationInput si = default; StationRecipe? sr = null;
                    StationInfo? sf = null; FillMode fm = FillMode.Add; FillOptions? fo = null; FillLimit fl = default;
                    FillInput fi = default; FillPlan? fp = null; StopWhen sw = default; StationActionStatus st = default;
                    CollectWhat cw = CollectWhat.All; StationAction sa = default; StationResult? res = null;
                    StationPlayerAction pa = default;
                    Events.On<StationStateChangedEvent>(e => { });
                    Events.On<StationPlacedEvent>(e => { });
                    Events.On<StationRemovedEvent>(e => { });
                    Events.On<StationCraftedEvent>(e => { });
                    Events.On<StationPlayerActionEvent>(e => { });
                    Events.On<StationChangedEvent>(e => { });
                    _ = Stations.Available && Bases.Available;
                }
            }
            """;
        Ids(await Run(A, all, Props(("KilnServicesList", "Stations"))));
    }

    [Fact]
    public async Task Server_ui_types_are_covered_by_Stations()
    {
        // Kiln.ServerUi lives in Kiln.Blocks' assembly; a mod that lists Stations (not Blocks) and offers a server window
        // got a false KILN108 on every ServerUi type (Kilnwarden's ServerUiBinding needed a pragma, 0.2.0-dev.31.33).
        const string ui = """
            public sealed class M : Mod
            {
                public override void OnLoad()
                {
                    _ = ServerUi.Available;
                    ServerWindow? w = null; ServerPage? p = null; ServerRow? r = null; ServerUiViewer? v = null;
                    ServerUiReply? rep = null; ServerUiSubmit? sub = null; ServerUiSecret? sec = null;
                    ServerTextStyle ts = default; ServerCheckState cs = default; ServerFieldKind fk = default;
                    ServerCheck? c = null; ServerChoice? ch = null; ServerTextRow? tr = null; ServerChecklistRow? cl = null;
                    ServerFieldRow? fr = null; ServerChoiceRow? chr = null; ServerToggleRow? tg = null; ServerButtonRow? b = null;
                    ServerLinkRow? l = null; ServerTableRow? t = null;
                    _ = Stations.Available;
                }
            }
            """;
        Ids(await Run(A, ui, Props(("KilnServicesList", "Stations"))));
        Ids(await Run(A, ui, Props(("KilnServicesList", "Blocks"))));
        var d = await Run(A, ui, Props(("KilnServicesList", "Items")));
        Ids(d, "KILN108");
        Assert.Contains("Stations", d[0].GetMessage());
    }

    [Fact]
    public async Task No_property_no_diagnostics()
    {
        Ids(await Run(A, "public sealed class M : Mod { public override void OnLoad() => Players.Joined += p => { }; }"));
    }
}

public sealed class BlocksTests
{
    private static readonly BlocksAnalyzer A = new();

    private static string Mod(string body) => "public sealed class M : Mod { public override void OnLoad() {\n" + body + "\n} }";

    [Fact]
    public async Task A_good_mod_is_quiet()
    {
        var d = await Run(A, Mod("""
            var chilled = Blocks.Define("chilled", new StatusBlock { Name = "Chilled", Seconds = 8 });
            Blocks.Define("burst", new EffectBlock { Damage = Damage.Ice(40), Applies = "chilled", Removes = ["other-mod:hold", "0x5f5d2f5c"] });
            Blocks.Define("again", new EffectBlock { Then = ["burst"] });
            """), Props(("KilnClients", "kiln")));
        Ids(d);
    }

    [Fact]
    public async Task Bad_and_duplicate_names()
    {
        var d = await Run(A, Mod("""
            Blocks.Define("no spaces", new EffectBlock());
            Blocks.Define("twice", new EffectBlock());
            Blocks.Define("twice", new EffectBlock());
            """));
        Ids(d, "KILN110", "KILN110");
        Assert.Contains("no spaces", d[0].GetMessage());
        Assert.Contains("more than once", d[1].GetMessage());
    }

    [Fact]
    public async Task One_of_two_branches_is_not_a_duplicate()
    {
        Ids(await Run(A, Mod("""
            if (Environment.ProcessorCount > 2) Blocks.Define("either", new EffectBlock { Heal = 1 });
            else Blocks.Define("either", new EffectBlock { Heal = 2 });
            """)));
    }

    [Fact]
    public async Task A_name_that_is_nothing_or_the_wrong_kind()
    {
        var d = await Run(A, Mod("""
            Blocks.Define("hit", new EffectBlock { Applies = "no-such-status" });
            Blocks.Define("wrong", new EffectBlock { Applies = "hit" });
            Blocks.Define("then", new EffectBlock { Then = ["no-such-effect"] });
            """));
        Ids(d, "KILN111", "KILN111", "KILN111");
        Assert.Contains("no-such-status", d[0].GetMessage());
        Assert.Contains("effect block", d[1].GetMessage());
        Assert.Contains("no-such-effect", d[2].GetMessage());
    }

    [Fact]
    public async Task Names_built_at_run_time_could_be_any()
    {
        Ids(await Run(A, Mod("""
            var n = Environment.ProcessorCount;
            Blocks.Define($"made{n}", new EffectBlock());
            Blocks.Define("uses", new EffectBlock { Then = ["made4"] });
            """)));
    }

    [Fact]
    public async Task Clients_too_low()
    {
        var source = Mod("""
            Blocks.Define("status", new StatusBlock { Name = "x", Seconds = 1 });
            Blocks.Define("own-sound", new EffectBlock { Sound = "chime" });
            """);
        (string, string)[] cook = [("/mod/assets/cook.json", """{ "sounds": { "chime": {} } }""")];   // "chime" is a cue of the mod's cook recipe
        var none = await Run(A, source, Props(("KilnClients", "none")), files: cook);
        Ids(none, "KILN112", "KILN112");
        Assert.Contains(none, x => x.GetMessage().Contains("Sound"));
        Assert.Contains(none, x => x.GetMessage().Contains("new status"));
        Ids(await Run(A, source, Props(("KilnClients", "kiln")), files: cook), "KILN112");
        Ids(await Run(A, source, Props(("KilnClients", "mod")), files: cook));
        Ids(await Run(A, source, files: cook));   // nothing said: the build works it out
        Ids(await Run(A, source, manifest: """{ "id": "m", "clients": "mod" }""", properties: Props(("KilnClients", "none")), files: cook));   // the file wins
    }

    [Fact]
    public async Task A_cue_by_guid_or_of_another_mod_is_not_the_mods_own()
    {
        Ids(await Run(A, Mod("""
            Blocks.Define("a", new EffectBlock { Sound = "2f3d7c11-90ab-4cde-8f01-23456789abcd" });
            Blocks.Define("b", new EffectBlock { Sound = "other-mod:chime" });
            """), Props(("KilnClients", "none"))));
    }

    [Fact]
    public async Task UI_blocks_ask_for_the_mod_on_every_client()
    {
        var source = Mod("""
            Blocks.Define("settings", new WindowBlock { Title = "S", Rows = [new TextRow { Text = "x" }] });
            Blocks.Define("fps", new HudLineBlock { Text = "{game.fps}" });
            Blocks.Define("open", new KeyBindingBlock { Key = "F8", Does = new UiAction { OpenWindow = "settings" } });
            """);
        Ids(await Run(A, source, Props(("KilnClients", "kiln"))), "KILN112", "KILN112", "KILN112");
        Ids(await Run(A, source, Props(("KilnClients", "mod"))));
    }

    [Fact]
    public async Task A_new_vfx_asks_for_the_mod_on_every_client()
    {
        var source = Mod("""
            var burst = Blocks.Define("burst", new VfxBlock { Particles = [new ParticleBlock { Burst = 1 }] });
            Blocks.Define("a", new EffectBlock { Vfx = "burst" });
            """);
        var none = await Run(A, source, Props(("KilnClients", "kiln")));
        Ids(none, "KILN112", "KILN112");
        Assert.Contains(none, x => x.GetMessage().Contains("new vfx"));
        Assert.Contains(none, x => x.GetMessage().Contains("Vfx"));
        Ids(await Run(A, source, Props(("KilnClients", "mod"))));
    }

    [Fact]
    public async Task A_game_vfx_by_name_asks_for_no_more_than_the_block()
    {
        Ids(await Run(A, Mod("""
            Blocks.Define("a", new EffectBlock { Vfx = "game:Explosion_Player_Spell_Fireball_1" });
            Blocks.Define("b", new EffectBlock { Vfx = "2f3d7c11-90ab-4cde-8f01-23456789abcd" });
            Blocks.Define("s", new StatusBlock { Name = "x", Seconds = 1, Vfx = VfxRef.Game("Explosion_Player_Spell_Fireball_1") });
            """), Props(("KilnClients", "kiln"))));
    }

    [Fact]
    public async Task A_vfx_name_that_is_nothing_or_the_wrong_kind()
    {
        var d = await Run(A, Mod("""
            Blocks.Define("hold", new StatusBlock { Name = "x", Seconds = 1 });
            Blocks.Define("a", new EffectBlock { Vfx = "no-such-vfx" });
            Blocks.Define("b", new EffectBlock { Vfx = "hold" });
            """));
        Ids(d, "KILN111", "KILN111");
        Assert.Contains(d, x => x.GetMessage().Contains("no-such-vfx"));
        Assert.Contains(d, x => x.GetMessage().Contains("status block"));
    }

    [Fact]
    public async Task An_effect_alone_asks_for_nothing()
    {
        Ids(await Run(A, Mod("""Blocks.Define("only", new EffectBlock { Heal = 1 });"""), Props(("KilnClients", "none"))));
    }

    [Theory]
    [InlineData("""Blocks.Define("e", new EffectBlock { Heal = 1 });""", "none")]
    [InlineData("""Blocks.Define("s", new StatusBlock { Name = "x", Seconds = 1 });""", "kiln")]
    [InlineData("""Blocks.Define("e", new EffectBlock { Sound = "chime" });""", "mod")]
    [InlineData("""Blocks.Define("v", new VfxBlock { Light = new LightBlock { Radius = 3f } });""", "mod")]
    [InlineData("""Blocks.Define("m", new MaterialBlock { Tint = "#ffffff" });""", "mod")]
    [InlineData("""Blocks.Define("e", new EffectBlock { Vfx = "mine" });""", "mod")]
    [InlineData("""Blocks.Define("e", new EffectBlock { Vfx = "game:Explosion_Player_Spell_Fireball_1" });""", "none")]
    // an item's PNG icon asks nothing more; a model beside it does, in any form the runtime takes
    [InlineData("""Blocks.Define("i", new ItemBlock { Name = "x", Visual = new VisualBlock { Icon = "icons/x.png" } });""", "kiln")]
    [InlineData("""Blocks.Define("c", new CosmeticBlock { Name = "x", Slot = CosmeticSlot.Head, Look = new WornLook { Like = "Hat", Icon = "icons/x.png" } });""", "kiln")]
    [InlineData("""Blocks.Define("i", new ItemBlock { Name = "x", Visual = new VisualBlock { Icon = "icons/x.png", Model = "2f3d7c11-90ab-4cde-8f01-23456789abcd" } });""", "mod")]
    [InlineData("""Blocks.Define("i", new ItemBlock { Name = "x", Visual = new VisualBlock { Model = "item:Hat", Icon = "icons/x.png" } });""", "kiln")]
    [InlineData("""Blocks.Define("c", new CosmeticBlock { Name = "x", Slot = CosmeticSlot.Head, Look = new WornLook { Model = "{2F3D7C1190AB4CDE8F0123456789ABCD}", Icon = "icons/x.png" } });""", "mod")]
    [InlineData("""Blocks.Define("c", new CosmeticBlock { Name = "x", Slot = CosmeticSlot.Head, Look = new WornLook { Model = "models/x.glb", Icon = "icons/x.png" } });""", "mod")]
    [InlineData("""Blocks.Define("w", new WeaponBlock { Name = "x", Class = WeaponClass.Sword, Visual = new VisualBlock { Icon = "icons/x.png", Animated = new AnimatedModel { Model = "blade", Graph = "blade" } } });""", "mod")]
    [InlineData("""Blocks.Define("s", new StatusBlock { Name = "x", Seconds = 1, Icon = "icons/x.png" });""", "mod")]
    [InlineData("""Blocks.Define("p", new PerkBlock { Name = "x", Icon = "icons/x.png" });""", "mod")]
    public void The_generator_writes_the_level_the_blocks_need(string body, string level)
    {
        var comp = Compile(Mod(body));
        var driver = Microsoft.CodeAnalysis.CSharp.CSharpGeneratorDriver.Create(new ModClientsGenerator()).RunGenerators(comp);
        var text = driver.GetRunResult().GeneratedTrees.Single().ToString();
        Assert.Contains($"\"{ModClientsGenerator.MetadataKey}\", \"{level}\"", text);
    }

    // the manifest task tells an author who leaves the level to the build that only players with the mod see it
    [Theory]
    [InlineData("""Blocks.Define("i", new ItemBlock { Name = "x", Visual = new VisualBlock { Icon = "icons/x.PNG" } });""", true)]
    [InlineData("""Blocks.Define("c", new CosmeticBlock { Name = "x", Slot = CosmeticSlot.Head, Look = new WornLook { Like = "Hat", Icon = "icons/x.png" } });""", true)]
    [InlineData("""Blocks.Define("i", new ItemBlock { Name = "x", Visual = new VisualBlock { Icon = "item:Hat" } });""", false)]
    [InlineData("""Blocks.Define("s", new StatusBlock { Name = "x", Seconds = 1, Icon = "icons/x.png" });""", false)]
    public void The_generator_says_when_an_item_has_a_png_icon(string body, bool says)
    {
        var driver = Microsoft.CodeAnalysis.CSharp.CSharpGeneratorDriver.Create(new ModClientsGenerator()).RunGenerators(Compile(Mod(body)));
        Assert.Equal(says, driver.GetRunResult().GeneratedTrees.Single().ToString().Contains($"\"{ModClientsGenerator.ItemIconKey}\", \"png\"", StringComparison.Ordinal));
    }

    [Fact]
    public void No_blocks_nothing_written()
    {
        var comp = Compile(Mod("""Chat.Broadcast("hello");"""));
        var driver = Microsoft.CodeAnalysis.CSharp.CSharpGeneratorDriver.Create(new ModClientsGenerator()).RunGenerators(comp);
        Assert.Empty(driver.GetRunResult().GeneratedTrees);
    }
}
