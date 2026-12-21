// SPDX-License-Identifier: MIT
// A data pack key's context (KeyBindingBlock.Context, UiKeyContexts): what `of` and `is` may be, the shared KeyContext Kiln
// keeps for a value, and when it changes. The Keys page and the dispatch take it from KeyBinding.SetContext, as they do a
// mod's own (Kiln.Ui.Tests).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

namespace Kiln.BlockTests;

public sealed class UiKeyContextTests : IDisposable
{
    private const string Mod = "context-test", Other = "context-other";

    private sealed class Pack(string id, params ConfigEntry[] entries) : IUiConfig
    {
        public Dictionary<string, object?> Values { get; } = entries.ToDictionary(e => e.Path, e => e.Value);
        public string Id => id;
        public bool ServerKind => false;
        public IReadOnlyList<ConfigEntry> Entries => entries;
        /// <summary>Runs between reading a value and handing it back: a test holds a read there.</summary>
        public Action? Reading { get; set; }
        /// <summary>Runs before reading a value: a test holds a read that has begun but not read yet there.</summary>
        public Action? BeforeReading { get; set; }
        public object? Get(string path)
        {
            BeforeReading?.Invoke();
            var v = Values.TryGetValue(path, out var x) ? x : throw new KeyNotFoundException(path);
            Reading?.Invoke();
            return v;
        }
        public bool IsFromServer(string path) => false;
        public bool TrySet(string path, object? value, out string error) { error = ""; Values[path] = value; return true; }
    }

    private static ConfigEntry Entry(string path, string type, object? value, params string[] options) =>
        new(path, type, null, value, value, value, null, null, options, false, false);

    private static readonly FieldInfo Screens = Type.GetType("Kiln.Ui+Screens, Kiln.Ui")!.GetField("_current", BindingFlags.Static | BindingFlags.NonPublic)!;
    private readonly object? _screens = Screens.GetValue(null);
    private readonly Func<UiWorldReadResult> _read = UiWorldSource.Read;
    private readonly Func<string, UiWorldFields, UiDemandRegistration> _demand = UiWorldSource.Demand;
    private readonly KilnUiBackend _backend = new();
    private readonly List<IDisposable> _bound = [];
    private readonly Pack _config = new("context-test-client", Entry("tool.on", "bool", true), Entry("tool.level", "int", 3),
        Entry("tool.scale", "float", 0.5), Entry("tool.kind", "enum", "Saw", "Saw", "Hammer"), Entry("tool.name", "string", "Big Saw"));

    public UiKeyContextTests()
    {
        UiRuntime.ResetForTests(_backend);
        UiConfigs.OfMod = mod => mod == Mod ? [_config] : [];
        UiConfigs.Find = id => id == _config.Id ? _config : null;
        Screen(ScreenKind.InGame);
    }

    public void Dispose()
    {
        foreach (var b in _bound) b.Dispose();
        UiWorldSource.Read = _read;
        UiWorldSource.Demand = _demand;
        UiRuntime.ResetForTests(new KilnUiBackend());
        UiConfigs.OfMod = static mod => [.. Config.All.Where(f => f.ModId == mod).Select(f => (IUiConfig)new RealConfig(f))];
        UiConfigs.Find = static id => Config.Find(id) is { } f ? new RealConfig(f) : null;
        Screens.SetValue(null, _screens);
        MapNative.StateOverride = null;
        MapNative.ViewOverride = null;
        MapRuntime.IsClientOverride = null;
    }

    /// <summary>The game's in-game menu shows this tab (0: no menu with tabs); null: Kiln cannot read it.</summary>
    private static void Tab(uint? tab)
    {
        MapRuntime.IsClientOverride = static () => true;
        MapNative.StateOverride = () => tab is { } t ? new MapStateData(t != 0 ? MapNative.StateMenu : 0, 1, 1, t != 0 ? 1u : 0u, t == 1 ? 2u : 0u, t, 0, 0, "") : null;
    }

    private static void Screen(ScreenKind kind) =>
        Screens.SetValue(null, new StrongBox<GameScreen>(new GameScreen(GameUiState.Play, HudScreen.InGame, kind, 0, null, 1, 1)));

    private static KeyBindingBlock Key(string of, object @is, string key = "F8", bool screens = false) =>
        new() { Key = key, OnGameScreens = screens, Context = new UiKeyContext { Of = of, Is = @is }, Does = new UiAction { Toast = "ping" } };

    private static (ModBlocks Mod, Lowered Low) Lower(KeyBindingBlock block, string mod = Mod)
    {
        var m = new ModBlocks(mod, 1) { ManifestClients = "mod" };
        var (_, low, _) = Compiler.Lower(m, "thing", block);
        return (m, low);
    }

    private static string? Is(string of, object @is) => (string?)Lower(Key(of, @is)).Low.Json["keyBinding"]!["context"]?["is"];

    private static BlockError Refused(string of, object? @is) => Assert.Throws<BlockError>(() => Lower(Key(of, @is!)));

    /// <summary>Compiles the block and binds it as the game does; the handle ends it.</summary>
    private (KeyBinding Key, IDisposable Handle) Bind(KeyBindingBlock block, string mod = Mod)
    {
        KeyPlan? plan = null;
        var outer = UiRuntime.Backend;
        var catcher = new Catcher(p => plan = p);
        UiRuntime.Backend = catcher;
        try { Lower(block, mod).Low.Commit(); }
        finally { UiRuntime.Backend = outer; }
        var id = $"{mod}:{Guid.NewGuid():N}";
        var handle = _backend.BindKey(plan! with { Id = id }, "Pack", () => { })!;
        _bound.Add(handle);
        return (Assert.IsType<KeyBinding>(KeyBindings.Find(id)), handle);
    }

    private sealed class Catcher(Action<KeyPlan> plan) : IUiBackend
    {
        public bool Available => true;
        public string Language => "en-us";
        public bool JoinedServer => false;
        public IUiSurface CreateSurface(WindowRuntime window, string title) => throw new NotSupportedException();
        public IDisposable? AddMenu(UiMenuIn where, UiText text, int order, Action onClick) => null;
        public IUiHud ShowHud(string id, string text, HudAnchor anchor, Color color) => throw new NotSupportedException();
        public IDisposable? BindKey(KeyPlan p, string category, Action onPress) { plan(p); return null; }
        public void Toast(string text, ToastKind kind) { }
        public void RequestCast(string abilityId) { }
        public (bool Ok, string Message) RunCommand(string line) => (true, "");
    }

    private static bool Fires(KeyBinding b) => b.Scope is not { } s || s.Context.Active == s.Value;

    // ---- what a pack may write -------------------------------------------------------------------------------------------

    [Fact]
    public void A_context_reads_from_json_and_lowers_to_its_full_name_and_value()
    {
        var b = BlockJson.Parse<KeyBindingBlock>("""{ "key": "F8", "context": { "of": "config.tool.level", "is": 3 }, "does": { "toast": "ping" } }""");
        Assert.Equal("config.tool.level", b.Context!.Of);
        var json = Lower(b).Low.Json["keyBinding"]!["context"]!;
        Assert.Equal("config.context-test-client/tool.level", (string?)json["of"]);
        Assert.Equal("3", (string?)json["is"]);
        Assert.Equal("true", (string?)Lower(BlockJson.Parse<KeyBindingBlock>("""{ "key": "F8", "context": { "of": "game.inGame", "is": true }, "does": { "toast": "ping" } }"""))
            .Low.Json["keyBinding"]!["context"]!["is"]);
        Assert.Null(Lower(new KeyBindingBlock { Key = "F8", Does = new UiAction { Toast = "ping" } }).Low.Json["keyBinding"]!["context"]);
        Assert.ThrowsAny<JsonException>(() => BlockJson.Parse<KeyBindingBlock>("""{ "key": "F8", "context": { "of": "game.screen" }, "does": { "toast": "ping" } }"""));
    }

    [Fact]
    public void What_a_value_has_to_be_is_written_one_way()
    {
        // an option by its own name, whatever the case; numbers without what does not count; a free text as a condition compares it
        Assert.Equal("Map", Is("game.screen", "map"));
        Assert.Equal("Hosting", Is("game.state", "hosting"));
        Assert.Equal("de-de", Is("game.language", "de-DE"));
        Assert.Equal("true", Is("game.inGame", "True"));
        Assert.Equal("false", Is("config.tool.on", false));
        Assert.Equal("3", Is("config.tool.level", 3));
        Assert.Equal("3", Is("config.tool.level", "3.0"));
        Assert.Equal("0.5", Is("config.tool.scale", 0.50));
        Assert.Equal("Hammer", Is("config.tool.kind", "HAMMER"));
        Assert.Equal("big saw", Is("config.tool.name", "Big Saw"));
        Assert.Equal("120", Is("world.local.health", 120));
        Assert.Equal("Skills", Is("game.menuTab", "skills"));
    }

    [Theory]
    [InlineData("game.screen", "Mpa", "context.is", "\"Mpa\" is not one of game.screen's values: ")]
    [InlineData("game.screen", "Mpa", "context.is", "Inventory")]
    [InlineData("game.state", "Playing", "context.is", "Hosting")]
    [InlineData("game.language", "german", "context.is", "de-de")]
    [InlineData("game.inGame", 3, "context.is", "game.inGame is true or false")]
    [InlineData("config.tool.level", "many", "context.is", "is a number")]
    [InlineData("config.tool.level", 2.5, "context.is", "whole number")]
    [InlineData("config.tool.kind", "Axe", "context.is", "Saw, Hammer")]
    [InlineData("game.screen", "", "context.is", "say what game.screen has to be")]
    [InlineData("game.screen", null, "context.is", "say what game.screen has to be")]
    [InlineData("game.menuTab", "Backpack", "context.is", "Map, Journal, Crafting, Inventory, Character, Skills, Social, Other")]
    [InlineData("game.menuTab", "None", "context.is", "is not one of game.menuTab's values")]
    [InlineData("game.menuTab", "none", "context.is", "without the menu game.menuTab has no value, so no key can wait for that; in play game.screen is InGame")]
    [InlineData("game.scren", "Map", "context.of", "not a game value")]
    [InlineData("config.nope", "x", "context.of", "no config entry")]
    [InlineData("state.open", true, "context.of", "state")]
    [InlineData("row.name", "x", "context.of", "row")]
    [InlineData("world.local.inventory", "x", "context.of", "not one value")]
    [InlineData(" ", "x", "context.of", "name the value")]
    public void A_context_that_could_never_hold_is_refused_where_it_is_written(string of, object? @is, string field, string says)
    {
        var e = Refused(of, @is);
        Assert.Equal(field, e.Field);
        Assert.Contains(says, e.Problem);
    }

    [Fact]
    public void A_key_that_types_and_waits_for_a_game_screen_is_warned_of()
    {
        // a letter fires in play only (KeyBinding.OnGameScreens): bound to the map screen it would never fire
        List<string> Warnings(KeyBindingBlock b)
        {
            var (mod, low) = Lower(b);
            low.Commit();
            return mod.Warnings;
        }
        var w = Assert.Single(Warnings(Key("game.screen", "Map", "P")));
        Assert.Contains("onGameScreens", w);
        Assert.Contains("game.screen", w);
        Assert.Single(Warnings(Key("game.screen", "Inventory", "F8") with { AdditionalKeys = new Dictionary<string, string> { ["controller"] = "Pad:RS+Up" } }));
        Assert.Empty(Warnings(Key("game.screen", "Map", "P", screens: true)));
        Assert.Empty(Warnings(Key("game.screen", "Map", "F8")));
        Assert.Empty(Warnings(Key("game.screen", "Map", "Ctrl+P")));
        Assert.Empty(Warnings(Key("game.screen", "Map", "None")));
        Assert.Empty(Warnings(Key("game.screen", "InGame", "P")));
        Assert.Empty(Warnings(Key("game.inGame", true, "P")));
        // a menu with tabs is one of the game's screens too, whichever tab it shows
        Assert.Contains("game.menuTab is Map", Assert.Single(Warnings(Key("game.menuTab", "Map", "P"))));
        Assert.Empty(Warnings(Key("game.menuTab", "Map", "P", screens: true)));
        Assert.Empty(Warnings(Key("game.menuTab", "Map", "F8")));
    }

    // ---- in the game -----------------------------------------------------------------------------------------------------

    [Fact]
    public void A_key_fires_only_while_its_value_is_the_one_it_names()
    {
        var (map, _) = Bind(Key("game.screen", "map"));
        Assert.False(Fires(map));  // the game shows its play screen
        Screen(ScreenKind.Map);
        UiRuntime.Pump();
        Assert.True(Fires(map));
        Screen(ScreenKind.Inventory);
        UiRuntime.Pump();
        Assert.False(Fires(map));
        // the value is read when the key is bound: it need not wait for the next tick
        Assert.True(Fires(Bind(Key("game.screen", "Inventory")).Key));
        // and a key without a context has none
        Assert.Null(Bind(new KeyBindingBlock { Key = "F8", Does = new UiAction { Toast = "ping" } }).Key.Scope);
    }

    [Fact]
    public void Keys_of_one_game_value_share_a_context_also_between_packs()
    {
        var pin = Bind(Key("game.screen", "Map")).Key.Scope!;
        var push = Bind(Key("game.screen", "InGame"), Other).Key.Scope!;
        Assert.Same(pin.Context, push.Context);
        Assert.Equal("game.screen", pin.Context.Follows);
        Assert.Equal("InGame", pin.Context.Active);
        Assert.True(pin.Excludes(push));  // the Keys page: these two are never shared
        Assert.False(pin.Excludes(Bind(Key("game.screen", "map"), Other).Key.Scope));
        Assert.NotSame(pin.Context, Bind(Key("game.inGame", true)).Key.Scope!.Context);
        Assert.Null(new KeyContext().Follows);
    }

    /// <summary>Presses F8 as the game's window does and says whether the key fired.</summary>
    private static bool Press(KeyBinding key)
    {
        const uint f8 = 0x77;
        key.TakePresses();
        UiEngine.Key(new UiNative.Key { Vk = f8, Down = 1 }, 0);
        UiEngine.Key(new UiNative.Key { Vk = f8 }, 0);
        return key.TakePresses() == 1;
    }

    [Fact]
    public void A_press_reads_the_value_again_since_a_paused_world_has_no_ticks()
    {
        var play = Bind(Key("game.screen", "InGame")).Key;
        var pause = Bind(Key("game.screen", "PauseMenu")).Key;
        var on = Bind(Key("config.tool.on", true)).Key;
        Assert.Equal([true, false, true], new[] { play, pause, on }.Select(Press));
        // the pause menu opens and the player changes a setting in Kiln's menu: nothing ticks
        Screen(ScreenKind.PauseMenu);
        _config.Values["tool.on"] = false;
        Assert.Equal([false, true, false], new[] { play, pause, on }.Select(Press));
        Screen(ScreenKind.InGame);
        Assert.Equal([true, false, false], new[] { play, pause, on }.Select(Press));
    }

    [Fact]
    public void A_press_in_the_main_menu_after_a_world_goes_by_the_menu()
    {
        var play = Bind(Key("game.screen", "InGame")).Key;
        var menu = Bind(Key("game.screen", "MainMenu")).Key;
        UiRuntime.Pump();  // the world's last tick
        Assert.Equal([true, false], new[] { play, menu }.Select(Press));
        Screens.SetValue(null, new StrongBox<GameScreen>(new GameScreen(GameUiState.PreGame, default, ScreenKind.MainMenu, 0, null, 1, 2)));
        Assert.Equal([false, true], new[] { play, menu }.Select(Press));
    }

    [Fact]
    public void A_press_keeps_what_a_mod_set_while_the_value_is_the_same()
    {
        var play = Bind(Key("game.screen", "InGame")).Key;
        play.Scope!.Context.Active = "Map";
        Assert.False(Press(play));
        Assert.Equal("Map", play.Scope.Context.Active);
        Screen(ScreenKind.Map);
        Assert.False(Press(play));
        Screen(ScreenKind.InGame);
        Assert.True(Press(play));
    }

    [Fact]
    public void A_tick_that_read_before_a_press_does_not_write_its_older_value_over_the_press()
    {
        // The tick reads the setting; before it writes what it read, the player changes the setting and presses the key on the
        // window's thread. The press's read is the newer one, and the tick's must not take it back.
        var on = Bind(Key("config.tool.on", true)).Key;
        _config.Values["tool.on"] = false;
        UiRuntime.Pump();
        Assert.False(Fires(on));
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var armed = 1;
        _config.Reading = () =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 0) return;
            reading.Set();  // the tick has read false
            release.Wait(TimeSpan.FromSeconds(10));
        };
        var tick = Task.Run(UiKeyContexts.Update);
        Assert.True(reading.Wait(TimeSpan.FromSeconds(10)));
        _config.Values["tool.on"] = true;
        Assert.True(Press(on));
        release.Set();
        Assert.True(tick.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal("true", on.Scope!.Context.Active);
        Assert.True(Fires(on));
        // and the next tick still follows a change
        _config.Values["tool.on"] = false;
        UiRuntime.Pump();
        Assert.False(Fires(on));
    }

    // Batch 6b: the other order of the race above. The tick takes its turn and waits before it reads; the key is pressed (the
    // press reads false and writes it); then the setting changes back and the tick reads that. The tick's read began first
    // but read the newer value: Active ends on it, not on the press's older one, with no tick after (a paused world).
    [Fact]
    public void A_tick_that_began_before_a_press_but_read_after_a_later_change_leaves_the_newest_value()
    {
        var on = Bind(Key("config.tool.on", true)).Key;
        Assert.True(Fires(on));
        using var begun = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var armed = 1;
        _config.BeforeReading = () =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 0) return;
            begun.Set();  // the tick has taken its turn and not read yet
            release.Wait(TimeSpan.FromSeconds(10));
        };
        var tick = Task.Run(UiKeyContexts.Update);
        Assert.True(begun.Wait(TimeSpan.FromSeconds(10)));
        _config.Values["tool.on"] = false;
        Assert.False(Press(on));  // the press reads false and writes it
        Assert.Equal("false", on.Scope!.Context.Active);
        _config.Values["tool.on"] = true;
        release.Set();
        Assert.True(tick.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal("true", on.Scope!.Context.Active);  // RED before: "false" until the next tick or press
        Assert.True(Fires(on));
    }

    [Fact]
    public void A_press_does_not_read_a_value_that_changes_on_a_tick_only()
    {
        var reads = 0;
        UiWorldSource.Demand = static (_, _) => new UiDemandRegistration(true, null, 1, null);
        UiWorldSource.Read = () => { reads++; return new UiWorldReadResult(false, "NoWorld", null); };
        var key = Bind(Key("world.local.available", true)).Key;
        reads = 0;
        Press(key);
        Assert.Equal(0, reads);
        UiRuntime.Pump();
        Assert.NotEqual(0, reads);
    }

    [Fact]
    public void The_menus_tab_is_followed_and_no_tab_fires_nothing()
    {
        Tab(0);
        var map = Bind(Key("game.menuTab", "Map")).Key;
        var bag = Bind(Key("game.menuTab", "inventory"), Other).Key;
        Assert.Equal("game.menuTab", map.Scope!.Context.Follows);
        Assert.True(map.Scope.Excludes(bag.Scope));
        Assert.Null(map.Scope.Context.Active);
        Assert.Equal([false, false], new[] { map, bag }.Select(Fires));
        // the screen stays the one the player opened; the tab is the one that shows
        Screen(ScreenKind.Map);
        Tab(1);
        UiRuntime.Pump();
        Assert.Equal([true, false], new[] { map, bag }.Select(Fires));
        Tab(4);
        UiRuntime.Pump();
        Assert.Equal([false, true], new[] { map, bag }.Select(Fires));
        Tab(99);  // a tab Kiln does not name
        UiRuntime.Pump();
        Assert.Equal("Other", map.Scope.Context.Active);
        Tab(null);
        UiRuntime.Pump();
        Assert.Null(map.Scope.Context.Active);
    }

    [Fact]
    public void The_menus_tab_reads_as_nothing_in_a_text_and_a_condition_without_a_menu()
    {
        var tab = UiGameValues.Find("menuTab")!;
        string[] conditions = ["game.menuTab", "game.menuTab == Map", "!game.menuTab", "game.menuTab != Map"];
        bool Holds(string c) => UiCondition.Parse(c, s => UiBindings.Resolve(Mod, s)).Test(UiBindings.Read);
        Tab(0);
        Assert.Null(tab.Read());
        Assert.Equal("", UiBindings.Text(tab.Read(), null));
        Assert.Equal([false, false, true, true], conditions.Select(Holds));
        Tab(2);
        Assert.Equal("Journal", tab.Read());
        Assert.Equal([true, false, false, true], conditions.Select(Holds));
        MapRuntime.IsClientOverride = static () => false;  // a dedicated server
        Assert.Null(tab.Read());
    }

    [Fact]
    public void Reading_the_menus_tab_starts_no_map_clicks_and_reads_no_view()
    {
        // the menu shows its map tab: Map.State would read the map's view at each read, and start the map's press listener
        var views = 0;
        MapNative.ViewOverride = () => { Interlocked.Increment(ref views); return null; };
        MapRuntime.IsClientOverride = static () => true;
        MapNative.StateOverride = static () =>
            new MapStateData(MapNative.StateOpen | MapNative.StateMenu, 1, 1, 1, MapNative.ScreenMenuTab, (uint)MapMenuTab.Map, 0, 0, "");
        var map = Bind(Key("game.menuTab", "Map")).Key;
        UiRuntime.Pump();
        Assert.True(Press(map));
        Assert.Equal("Map", UiGameValues.Find("menuTab")!.Read());
        Assert.Equal(0, views);
        Assert.False(MapRuntime.ClientStarted);
    }

    [Fact]
    public void Every_kind_of_config_value_is_followed()
    {
        var on = Bind(Key("config.tool.on", true)).Key;
        var level = Bind(Key("config.tool.level", 4)).Key;
        var scale = Bind(Key("config.tool.scale", 1.25)).Key;
        var kind = Bind(Key("config.tool.kind", "hammer")).Key;
        var name = Bind(Key("config.tool.name", "SMALL saw")).Key;
        Assert.Equal([true, false, false, false, false], new[] { on, level, scale, kind, name }.Select(Fires));
        Assert.Equal("config.context-test-client/tool.on", on.Scope!.Context.Follows);
        _config.Values["tool.on"] = false;
        _config.Values["tool.level"] = 4;
        _config.Values["tool.scale"] = 1.25;
        _config.Values["tool.kind"] = "Hammer";
        _config.Values["tool.name"] = "Small Saw";
        UiRuntime.Pump();
        Assert.Equal([false, true, true, true, true], new[] { on, level, scale, kind, name }.Select(Fires));
    }

    [Fact]
    public void A_value_that_cannot_be_read_fires_nothing()
    {
        var level = Bind(Key("config.tool.level", 3)).Key;
        Assert.True(Fires(level));
        _config.Values.Remove("tool.level");
        UiRuntime.Pump();
        Assert.Null(level.Scope!.Context.Active);
        Assert.False(Fires(level));
        _config.Values["tool.level"] = 3;
        UiRuntime.Pump();
        Assert.True(Fires(level));
        // a live value: asked for while the key is there, nothing before a world gives it
        var asked = new List<(string, UiWorldFields)>();
        var released = 0;
        UiWorldSource.Read = static () => new UiWorldReadResult(false, "NoWorld", null);
        UiWorldSource.Demand = (mod, f) => { asked.Add((mod, f)); return new UiDemandRegistration(true, null, 1, () => released++); };
        var (health, handle) = Bind(Key("world.local.health", 120));
        UiRuntime.Pump();
        UiRuntime.Pump();
        Assert.Equal(Mod, Assert.Single(asked).Item1);
        Assert.NotEqual(UiWorldFields.None, asked[0].Item2);
        Assert.Null(health.Scope!.Context.Active);
        Assert.Equal(0, released);
        handle.Dispose();
        Assert.Equal(1, released);
    }

    [Fact]
    public void Two_packs_data_of_one_name_are_two_contexts()
    {
        using var a = UiDataRegistry.Define(Mod, "mode", new UiDataSchema(UiDataShape.Scalar, UiScalarType.String));
        using var b = UiDataRegistry.Define(Other, "mode", new UiDataSchema(UiDataShape.Scalar, UiScalarType.String));
        var mine = Bind(Key("mod.mode", "Build")).Key;
        var other = Bind(Key("mod.mode", "Build"), Other).Key;
        Assert.NotSame(mine.Scope!.Context, other.Scope!.Context);
        Assert.False(Fires(mine));  // nothing published yet
        _ = UiDataRegistry.Publish(Mod, "mode", new UiDataSnapshot.Scalar(new UiScalar.String("Build")));
        UiRuntime.Pump();
        Assert.True(Fires(mine));
        Assert.False(Fires(other));
        // a typed text is exact, as in a condition
        _ = UiDataRegistry.Publish(Mod, "mode", new UiDataSnapshot.Scalar(new UiScalar.String("build")));
        UiRuntime.Pump();
        Assert.False(Fires(mine));
    }

    [Fact]
    public void A_mod_may_set_Active_until_the_value_changes()
    {
        var map = Bind(Key("game.screen", "Map")).Key;
        var context = map.Scope!.Context;
        context.Active = "Map";
        UiRuntime.Pump();
        Assert.True(Fires(map));  // the value did not change: the mod's stays
        Screen(ScreenKind.Inventory);
        UiRuntime.Pump();
        Assert.Equal("Inventory", context.Active);
        // nor does a value nobody can read take it back, tick after tick
        var level = Bind(Key("config.tool.level", 3)).Key;
        _config.Values.Remove("tool.level");
        UiRuntime.Pump();
        level.Scope!.Context.Active = "3";
        UiRuntime.Pump();
        Assert.True(Fires(level));
    }

    [Fact]
    public void A_value_is_followed_as_long_as_a_key_needs_it()
    {
        var (first, one) = Bind(Key("game.screen", "Map"));
        var (_, two) = Bind(Key("game.screen", "InGame"), Other);
        var context = first.Scope!.Context;
        one.Dispose();
        one.Dispose();  // twice is once
        Screen(ScreenKind.Map);
        UiRuntime.Pump();
        Assert.Equal("Map", context.Active);
        two.Dispose();
        Assert.Null(context.Active);  // nobody follows it: it names no old screen
        Screen(ScreenKind.Inventory);
        UiRuntime.Pump();
        Assert.Null(context.Active);
        Assert.Equal("Inventory", Bind(Key("game.screen", "Map")).Key.Scope!.Context.Active);
    }

    [Fact]
    public void A_live_value_nobody_can_ask_for_leaves_the_key_bound_and_is_asked_for_again()
    {
        var asked = 0;
        long now = 5_000;
        UiRuntime.Clock = () => now;
        UiWorldSource.Read = static () => new UiWorldReadResult(false, "NoWorld", null);
        UiWorldSource.Demand = (_, _) => ++asked == 1 ? throw new InvalidOperationException("no collector") : new UiDemandRegistration(asked > 2, "Busy", 1, null);
        var health = Bind(Key("world.local.health", 120)).Key;
        Assert.False(Fires(health));
        UiRuntime.Pump();
        Assert.Equal(1, asked);  // not at every tick
        now += 1_000;
        UiRuntime.Pump();
        Assert.Equal(2, asked);  // refused: again a second later
        now += 1_000;
        UiRuntime.Pump();
        now += 5_000;
        UiRuntime.Pump();
        Assert.Equal(3, asked);  // and once given, no more
    }

    [Fact]
    public void A_reload_that_changes_an_options_spelling_is_followed()
    {
        var text = new Pack("context-test-client", Entry("tool.kind", "enum", "SAW", "Saw", "Hammer"));
        UiConfigs.OfMod = mod => mod == Mod ? [text] : [];
        UiConfigs.Find = id => id == text.Id ? text : null;
        var before = Bind(Key("config.tool.kind", "saw")).Key;
        Assert.Equal("Saw", before.Scope!.Context.Active);
        var again = new Pack("context-test-client", Entry("tool.kind", "enum", "SAW", "saw", "hammer"));
        UiConfigs.OfMod = mod => mod == Mod ? [again] : [];
        UiConfigs.Find = id => id == again.Id ? again : null;
        Assert.True(Fires(Bind(Key("config.tool.kind", "Saw")).Key));
    }

    [Fact]
    public void A_tick_where_nothing_changed_makes_no_new_text()
    {
        Bind(Key("game.screen", "Map"));
        Bind(Key("config.tool.kind", "Saw"));
        for (var i = 0; i < 5; i++) UiKeyContexts.Update();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) UiKeyContexts.Update();
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 100 * 200, $"{(GC.GetAllocatedBytesForCurrentThread() - before) / 100} bytes a tick");
    }
}
