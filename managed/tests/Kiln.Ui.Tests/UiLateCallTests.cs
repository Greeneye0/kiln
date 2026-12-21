// SPDX-License-Identifier: MIT
// Late calls into Kiln.Ui (Kiln 1.0): code of a mod that already unloaded (its own thread, a timer, an await that resumes
// after the unload) still calls a Kiln.Ui member. Before 1.0 each member below acted for such a call, most of them as Kiln's
// own (no mod is on that thread), which no unload takes back; one threw. Now each does nothing, says so once in kiln.log
// ("<mod>: <member> was called after the mod unloaded, so it did nothing") and gives its "nothing" answer: a refused result,
// an inert handle, null, false or a canceled task. The retired instance's own call keeps its existing refusal. No game: the
// fake kiln.ui table, and no other native service (each late check comes before the member needs one).
#pragma warning disable KILNX033  // the experimental members are late-called like the others
using System.Reflection;
using Kiln;
using Kiln.FakeUi;
using Kiln.TestKit;
using Xunit;

// outside the Kiln namespace: this assembly's namespace Kiln.Ui.Tests would hide the class Kiln.Ui
namespace UiLateCallTestSuite;

[Collection(UiSerial.Name)]
public sealed class UiLateCallTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _root = KilnPaths.Root;
    private readonly string? _config =
        (string?)typeof(KilnPaths).GetField("_config", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);
    private readonly string _temporary = Directory.CreateTempSubdirectory("kiln-ui-late-").FullName;
    private readonly FakeUiTable.Backend _backend = new();
    private readonly List<ModContext> _mods = [];
    private static int _next;

    public UiLateCallTests()
    {
        FakeUiTable.Install();
        Backend.Current = _backend;
        UiNative.ResetForTests();
        KilnPaths.Root = _temporary;
        KilnPaths.Config = _temporary;
        ModAttribution.ForgetLogged();
    }

    public void Dispose()
    {
        foreach (var mod in _mods) mod.Retire();
        KilnPaths.Root = _root;
        KilnPaths.Config = _config!;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        ModAttribution.ForgetLogged();
        Directory.Delete(_temporary, recursive: true);
    }

    private ModContext Mod()
    {
        var n = Interlocked.Increment(ref _next);
        var id = $"late-ui-{n}";
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", _temporary), 0x7a00ul + (ulong)n, _temporary);
        _mods.Add(mod);
        return mod;
    }

    private static T As<T>(ModContext mod, Func<T> call)
    {
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally { ModContext.CurrentMod = outer; }
    }

    private static void As(ModContext mod, Action call) => As(mod, () => { call(); return 0; });

    private bool Logged(ModContext mod, string api)
    {
        var line = $"{mod.Info.Id}: {api} was called after";
        lock (_backend.Logs) return _backend.Logs.Any(l => l.Contains(line, StringComparison.Ordinal));
    }

    // What a late call could add or change that this process can see without a game: key bindings (and keybinds.json), HUD
    // lines, frame handlers, config pages, menu sections, value and ammo providers, pick handlers, the Kiln menu entry, panels.
    private static string State() => string.Join(",",
        KeyBindings.All.Count, UiEngine.HudLines().Length, UiEngine.FrameHandlers.Count, UiEngine.ConfigPageCount,
        MenuSections.Snapshot().Entries.Length, UiValueBridge.Count, UiAmmoListBridge.Providers, UiAmmoListBridge.PickedHandlers,
        Ui.Menus.KilnEntryVisible, Hud.Panels.Count, File.Exists(KeyBindings.FilePath ?? ""));

    private static readonly UiBarProvider Bar = (in UiValueContext c, in UiItemView v, UiBarValue a) => throw new NotSupportedException();
    private static readonly UiTooltipProvider Tip = (in UiValueContext c, in UiItemView v) => throw new NotSupportedException();
    private static readonly UiTooltipLinesProvider Lines = (in UiValueContext c, in UiItemView v) => throw new NotSupportedException();
    private static readonly UiTooltipValuesProvider Values = (in UiValueContext c, in UiItemView v) => throw new NotSupportedException();
    private static void Pick(AmmoListPick pick) { }

    // Every member R3b converted whose late check is reachable here (its name as the log line says it, and the call).
    private static (string Api, Action Call)[] Calls() =>
    [
        ("Hud.Remove", () => Hud.Remove("late.line")),
        ("Hud.Panel", () => Hud.Panel("late", new HudPanelOptions { Width = 10, Height = 10 })),
        ("Hud.BeginArrangement", () => Hud.BeginArrangement()),
        ("Ui.Menus.Add", () => Ui.Menus.Add(MenuLocation.PauseMenu, "Late", () => { })),
        ("Ui.Menus.KilnEntryVisible", () => Ui.Menus.KilnEntryVisible = false),
        ("Ui.Window", () => Ui.Window("Late", _ => { })),
        ("Ui.Screen", () => Ui.Screen("Late", _ => { })),
        ("Ui.LoadImage", () => Ui.LoadImage("late.png")),
        ("Ui.LoadFont", () => Ui.LoadFont("late.ttf")),
        ("Ui.Themes.Define", () => Ui.Themes.Define("late-theme", new UiThemeSpec())),
        ("Ui.Confirm", () => Ui.Confirm("Late", "Late?", "Yes", "No")),
        ("Ui.OpenEntityScreen", () => Ui.OpenEntityScreen(new EntityId(5), EntityScreenKind.NpcCrafting)),
        ("Ui.CreateCharacterPreview", () => Ui.CreateCharacterPreview(64, 64)),
        ("Ui.CreateEntityPreview", () => Ui.CreateEntityPreview(new EntityId(5), 64, 64)),
        ("Render.CreateTexture", () => Render.CreateTexture(64, 64)),
        ("Render.OverrideSurface", () => Render.OverrideSurface((surface, pass) => pass)),
        ("KeyInput.Listen", () => KeyInput.Listen(_ => false)),
        ("PadInput.OnTouchpad", () => PadInput.OnTouchpad(_ => { })),
        ("BuildCursor.Begin", () => BuildCursor.Begin()),
        ("ToolInput.Begin", () => ToolInput.Begin(new ToolInputOptions { Keys = [0x47u] })),
        ("Ui.Crafting.AddPanel", () => Ui.Crafting.AddPanel("Late", (_, _) => { })),
        ("Ui.Crafting.AddTab", () => Ui.Crafting.AddTab(0, "Late", [])),
        ("Ui.Crafting.AddSubcategory", () => Ui.Crafting.AddSubcategory(0, -1, "Late", [])),
        ("KeyBindings.Register", () => KeyBindings.Register("late.key", "F8", null)),
        ("KeyBindings.RegisterSlots", () => KeyBindings.RegisterSlots("late.slots", "F8", new Dictionary<string, string>(), null)),
        ("KeyBindings.RegisterClickModifier", () => KeyBindings.RegisterClickModifier("late.click", "Ctrl")),
        ("KeyBindings.RegisterWindowKey", () => KeyBindings.RegisterWindowKey("late.window", "R")),
        ("KeyBindings.Rebind", () => KeyBindings.Rebind("late.key", "F9")),
        ("KeyBindings.Reset", () => KeyBindings.Reset("late.key")),
        ("Ui.AddSettingsActions", () => Ui.AddSettingsActions("late-mod", new UiSettingsActions())),
        ("Ui.AddMenuSection", () => Ui.AddMenuSection("late-mod", new UiMenuSection { Title = "Late", Draw = (_, _) => { } })),
        ("Ui.AmmoList.Provide", () => Ui.AmmoList.Provide(AmmoListKind.Arrow, _ => [])),
        ("Ui.AmmoList.Picked", () => Ui.AmmoList.Picked += Pick),
        ("Ui.Inventory.OnClick", () => Ui.Inventory.OnClick(new SlotClickOptions(), _ => { })),
        ("Ui.Inventory.Hovered", () => _ = Ui.Inventory.Hovered),
        ("Ui.Inventory.AddChestButton", () => Ui.Inventory.AddChestButton("Late", _ => { })),
        ("Ui.Inventory.TintWhen", () => Ui.Inventory.TintWhen(_ => null)),
        ("Ui.Values.Slots", () => Ui.Values.Slots()),
        ("Ui.Values.SubscribeSlots", () => Ui.Values.SubscribeSlots(_ => { })),
        ("Ui.Values.GemForgeCandidates", () => Ui.Values.GemForgeCandidates()),
        ("Ui.Values.SubscribeGemForgeCandidates", () => Ui.Values.SubscribeGemForgeCandidates(_ => { })),
        ("Ui.Values.ItemDetail", () => Ui.Values.ItemDetail(new ItemId(1))),
        ("Ui.Values.OpenTooltipDetails", () => Ui.Values.OpenTooltipDetails()),
        ("Ui.Values.TooltipLines", () => Ui.Values.TooltipLines(default, Tip)),
        ("Ui.Values.ItemBar", () => Ui.Values.ItemBar(default, Bar)),
        ("Ui.Values.InstanceItemBar", () => Ui.Values.InstanceItemBar(default, Bar)),
        ("Ui.Values.SlotBar", () => Ui.Values.SlotBar(default, Bar)),
        ("Ui.Values.HeldBar", () => Ui.Values.HeldBar(Bar)),
        ("Ui.Values.Hud", () => Ui.Values.Hud(HudValue.Health, Bar)),
        ("Ui.Tooltip.AddLines", () => Ui.Tooltip.AddLines(Lines)),
        ("Ui.Tooltip.AddValues", () => Ui.Tooltip.AddValues(Values)),
        ("Ui.GameHud.Hide", () => Ui.GameHud.Hide(GameHudPart.Vitals)),
        ("Ui.GameHints.Set", () => Ui.GameHints.Set("late", new GameHint("Late"))),
        ("Ui.GameHints.Get", () => Ui.GameHints.Get("late")),
        ("Ui.GameHints.Remove", () => Ui.GameHints.Remove("late")),
        ("Ui.GameHints.Clear", () => Ui.GameHints.Clear()),
        ("Ui.GameCompass.Set", () => Ui.GameCompass.Set("late", new GameCompassMark(new WorldPosition(0, 0, 0)))),
        ("Ui.GameCompass.Get", () => Ui.GameCompass.Get("late")),
        ("Ui.GameCompass.Remove", () => Ui.GameCompass.Remove("late")),
        ("Ui.GameCompass.Clear", () => Ui.GameCompass.Clear()),
        ("Ui.GameScreenRows.Set", () => Ui.GameScreenRows.Set("late", new GameScreenRow(HudScreen.Invalid, "Late"))),
        ("Ui.GameScreenRows.Get", () => Ui.GameScreenRows.Get("late")),
        ("Ui.GameScreenRows.Remove", () => Ui.GameScreenRows.Remove("late")),
        ("Ui.GameScreenRows.Clear", () => Ui.GameScreenRows.Clear()),
        ("Ui.EnemyBars.Hidden", () => Ui.EnemyBars.Hidden = true),
        ("Ui.EnemyBars.Hide", () => Ui.EnemyBars.Hide(new EntityId(5))),
        ("Ui.EnemyBars.Show", () => Ui.EnemyBars.Show(new EntityId(5))),
        ("Ui.EnemyBars.ClearHidden", () => Ui.EnemyBars.ClearHidden()),
        ("Ui.ShieldBars.Set", () => Ui.ShieldBars.Set(new EntityId(5), 10)),
        ("Ui.ShieldBars.Clear", () => Ui.ShieldBars.Clear(new EntityId(5))),
        ("Ui.ShieldBars.ClearAll", () => Ui.ShieldBars.ClearAll()),
        ("Ui.PlayerBars.SetTickSpacing", () => Ui.PlayerBars.SetTickSpacing(PlayerBar.Health, 1)),
        ("Ui.PlayerBars.ClearTickSpacing", () => Ui.PlayerBars.ClearTickSpacing(PlayerBar.Health)),
        ("Ui.PlayerBars.PlayFocusFullCue", () => Ui.PlayerBars.PlayFocusFullCue()),
        ("Ui.DamageNumbers.Hidden", () => Ui.DamageNumbers.Hidden = true),
        ("Ui.DamageNumbers.LabelsHidden", () => Ui.DamageNumbers.LabelsHidden = true),
        ("Ui.DamageNumbers.Subscribe", () => Ui.DamageNumbers.Subscribe(_ => { })),
        ("Gems.AllowSockets", () => GemForgeSockets.Widen(2)),
    ];

    // The retired instance's own call (its stored callback run anyway, a worker it was on) keeps what it did before 1.0: the
    // "the mod is unloading" refusal, or the capability's KilnUnavailableException where a member checks that first.
    private static bool Refused(Exception e) => LateCalls.IsKeptRefusal(e) || e is KilnUnavailableException;

    [Fact]
    public void A_late_call_of_each_member_does_nothing_and_says_so_once_in_the_log()
    {
        var failures = new List<string>();
        foreach (var (api, call) in Calls())
        {
            // no mod on the thread, under the unloaded mod's flow: before 1.0 most of these acted as Kiln's own
            var late = Mod();
            try
            {
                LateCalls.LateCall(late, call, State, LateCallShapes.NullUnderFlow);
                if (!Logged(late, api)) failures.Add($"{api}: no \"was called after the mod unloaded\" line for {late.Info.Id}");
            }
            catch (Exception e)
            {
                failures.Add($"{api}: {e.Message}");
            }
            try
            {
                LateCalls.LateCall(Mod(), call, State, LateCallShapes.OnTick | LateCallShapes.DeadOnWorker, Refused);
            }
            catch (Exception e)
            {
                failures.Add($"{api} (the retired instance): {e.Message}");
            }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    // Decision 4 for 1.0: Hud.Remove(id) removes only the caller's own line. Before, any mod (and a late call) removed any line
    // of that id: another mod's, Kiln's own, the one the next load of the same mod shows.
    [Fact]
    public void Hud_Remove_takes_only_the_callers_own_line()
    {
        var a = Mod();
        var b = Mod();
        var kiln = UiEngine.AddHud("late.kiln", HudAnchor.TopLeft);  // Kiln's own: no mod on the thread
        var mine = As(a, () => UiEngine.AddHud("late.a", HudAnchor.TopLeft));
        try
        {
            As(b, () => Hud.Remove("late.a"));     // another mod's line stays
            As(b, () => Hud.Remove("late.kiln"));  // and Kiln's own
            Hud.Remove("late.a");                   // Kiln's own code takes no mod's line either
            Assert.Same(mine, UiEngine.FindHud("late.a"));
            Assert.Same(kiln, UiEngine.FindHud("late.kiln"));
            As(a, () => Hud.Remove("late.a"));     // the mod's own: gone
            Assert.Null(UiEngine.FindHud("late.a"));
            // a late call of an unloaded mod removes nothing, Kiln's own line of that id included
            LateCalls.LateCall(b, () => Hud.Remove("late.kiln"), () => UiEngine.FindHud("late.kiln"));
            Hud.Remove("late.kiln");  // Kiln's own code: its own line
            Assert.Null(UiEngine.FindHud("late.kiln"));
        }
        finally
        {
            UiEngine.RemoveHud(kiln);
            UiEngine.RemoveHud(mine);
        }
    }

    // keybinds.json holds the player's choices: a late call never writes it and never changes a binding.
    [Fact]
    public void A_late_key_binding_call_never_writes_keybinds_json_or_changes_a_binding()
    {
        var path = KeyBindings.FilePath!;
        File.WriteAllText(path, """{ "bindings": { "late.saved": "F7" } }""");
        var saved = As(Mod(), () => KeyBindings.Register("late.saved", "F6", null));
        try
        {
            Assert.Equal("F7", saved.Key.ToString());  // the player's choice
            (int, string, string, bool) Now() =>
                (KeyBindings.All.Count, saved.Key.ToString(), File.ReadAllText(path), KeyBindings.Find("late.new") is null);
            KeyBinding? got = null;
            LateCalls.LateCall(Mod(), () => got = KeyBindings.Register("late.new", "F8", null), Now, LateCallShapes.NullUnderFlow);
            Assert.NotNull(got);  // a binding the mod may keep, never listed: it never fires
            Assert.DoesNotContain(got!, KeyBindings.All);
            LateCalls.LateCall(Mod(), () => KeyBindings.Rebind("late.saved", "F10"), Now);
            LateCalls.LateCall(Mod(), () => KeyBindings.Rebind("late.saved", "None"), Now);
            LateCalls.LateCall(Mod(), () => KeyBindings.Reset("late.saved"), Now);
            Assert.Equal("F7", saved.Key.ToString());
        }
        finally
        {
            saved.Dispose();
        }
    }
}
