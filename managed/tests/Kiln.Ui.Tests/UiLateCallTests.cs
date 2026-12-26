// SPDX-License-Identifier: MIT
// Late calls into Kiln.Ui (Kiln 1.0): code of a mod that already unloaded (its own thread, a timer, an await that resumes
// after the unload) still calls a Kiln.Ui member. Before 1.0 each member below acted for such a call, most of them as Kiln's
// own (no mod is on that thread), which no unload takes back; a few threw. Now each does nothing, throws nothing, says so once
// in kiln.log ("<mod>: <member> was called after the mod unloaded, so it did nothing") and gives exactly its "nothing" answer:
// a result refused with "the mod has unloaded", the shared inert handle, null, false, an Ended render object (OwnerUnloaded)
// or a completed task with its refusal. The retired instance's own call keeps exactly its existing refusal. No game: the fake
// kiln.ui table, and no other native service (each late check comes before the member needs one).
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
        _surfaceTexture = Render.CreateTexture(4, 4, "late surface");  // Kiln's own: no mod on the thread, no flow
    }

    public void Dispose()
    {
        _surfaceTexture?.Dispose();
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
    // lines, frame handlers, config pages, menu sections, value and ammo providers, pick handlers, the Kiln menu entry, panels,
    // windows, offered themes.
    private static string State() => string.Join(",",
        KeyBindings.All.Count, UiEngine.HudLines().Length, UiEngine.FrameHandlers.Count, UiEngine.ConfigPageCount,
        MenuSections.Snapshot().Entries.Length, UiValueBridge.Count, UiAmmoListBridge.Providers, UiAmmoListBridge.PickedHandlers,
        Ui.Menus.KilnEntryVisible, Hud.Panels.Count, File.Exists(KeyBindings.FilePath ?? ""), UiEngine.Windows.Length,
        Ui.Themes.Offered.Count);

    private static readonly UiBarProvider Bar = (in UiValueContext c, in UiItemView v, UiBarValue a) => throw new NotSupportedException();
    private static readonly UiTooltipProvider Tip = (in UiValueContext c, in UiItemView v) => throw new NotSupportedException();
    private static readonly UiTooltipLinesProvider Lines = (in UiValueContext c, in UiItemView v) => throw new NotSupportedException();
    private static readonly UiTooltipValuesProvider Values = (in UiValueContext c, in UiItemView v) => throw new NotSupportedException();
    private static void Pick(AmmoListPick pick) { }

    // A member's "nothing" answer, checked exactly (never TestKit's default refusal check).
    private static Func<object?> Void(Action call) => () => { call(); return null; };
    private static bool NoAnswer(object? r) => r is null;  // a void member: its log line and the state say it did nothing
    private static bool Null(object? r) => r is null;
    private static bool False(object? r) => r is false;

    // A late call's render object: Ended, owner unloaded, "the mod has unloaded", and so through every later member, none of
    // which throws for that state (before 1.0 a late call got a live object Kiln kept, whose members took their values).
    private static bool LatePreview(object? r)
    {
        if (r is not UiCharacterPreview { State: UiCharacterPreviewState.Ended, Reason: 4u, Detail: Gone } p) return false;
        p.Rotation = 1.5f;
        p.Resize(32, 48);
        var kept = p is { State: UiCharacterPreviewState.Ended, Reason: 4u, Detail: Gone, Rotation: 1.5f, Width: 32, Height: 48 };
        p.Dispose();
        return kept && p is { State: UiCharacterPreviewState.Ended, Reason: 4u, Detail: Gone };
    }

    private static bool LateTexture(object? r)
    {
        const RenderTextureReason unloaded = RenderTextureReason.OwnerUnloaded;
        if (r is not RenderTexture { State: RenderTextureState.Ended, Reason: unloaded, Detail: Gone } t) return false;
        RenderTextureReason[] answers =
            [t.Capture(), t.CaptureEvery(TimeSpan.FromSeconds(1)), t.CaptureWorld(), t.CaptureWorldEvery(TimeSpan.FromSeconds(1))];
        t.StopCapturing();
        var kept = answers.All(a => a == unloaded) && t.ReadPixels() is null &&
            t is { State: RenderTextureState.Ended, Reason: unloaded, Detail: Gone };
        t.Dispose();
        return kept && t is { State: RenderTextureState.Ended, Reason: unloaded, Detail: Gone };
    }

    private static bool LateSurfaceDraw(object? r)
    {
        const SurfaceDrawReason unloaded = SurfaceDrawReason.OwnerUnloaded;
        if (r is not SurfaceDraw { State: SurfaceDrawState.Ended, Reason: unloaded, Detail: Gone } d) return false;
        var kept = d.Update(Surface(), SurfacePass.Default) == unloaded && d is { State: SurfaceDrawState.Ended, Reason: unloaded, Detail: Gone };
        d.Dispose();
        return kept && d is { State: SurfaceDrawState.Ended, Reason: unloaded, Detail: Gone };
    }

    private static bool LateFaces(object? r)
    {
        const WorldFaceBatchReason unloaded = WorldFaceBatchReason.OwnerUnloaded;
        if (r is not WorldFaceBatch { State: WorldFaceBatchState.Ended, Reason: unloaded, Detail: Gone } b) return false;
        var kept = b.SetFaces([]) == unloaded && b.SetOptions(new WorldFaceOptions()) == unloaded &&
            b is { State: WorldFaceBatchState.Ended, Reason: unloaded, Detail: Gone };
        b.Dispose();
        return kept && b is { State: WorldFaceBatchState.Ended, Reason: unloaded, Detail: Gone };
    }

    private static bool LateRings(object? r)
    {
        const WorldFaceBatchReason unloaded = WorldFaceBatchReason.OwnerUnloaded;
        if (r is not WorldRingBatch { State: WorldFaceBatchState.Ended, Reason: unloaded, Detail: Gone, CanDraw: false, Rings.Count: 1 } b) return false;
        var kept = b.SetRings([]) == unloaded && b.SetOptions(new WorldRingOptions()) == unloaded &&
            b is { State: WorldFaceBatchState.Ended, Reason: unloaded, Detail: Gone, Rings.Count: 1 };
        b.Dispose();
        return kept && b is { State: WorldFaceBatchState.Ended, Reason: unloaded, Detail: Gone };
    }

    // Named by value, not by the members 1.0 added, so this file builds against the code before them for its red run.
    private const string Gone = "the mod has unloaded";  // UiModCalls.Unloaded
    private const EntityScreenRefusal ModUnloaded = (EntityScreenRefusal)64;  // EntityScreenRefusal.ModUnloaded
    private static readonly object? SharedNothing =  // UiModCalls.Nothing(): the one inert handle
        typeof(UiModCalls).GetMethod("Nothing", BindingFlags.NonPublic | BindingFlags.Static)?.Invoke(null, null);
    private static bool NoHandle(object? r) => r is not null && ReferenceEquals(r, SharedNothing);

    // A refused result whose reason is exactly the late call's (or, for the retired instance's own call, exactly its kept
    // "the mod is unloading"): Ok false and Reason (or RefusedReason, or a (bool, string) pair's string) that wording.
    private static bool Says(object? r, string reason)
    {
        if (r is null) return false;
        if (r is System.Runtime.CompilerServices.ITuple { Length: 2 } t) return t[0] is false && Equals(t[1], reason);
        var type = r.GetType();
        if (type.GetProperty("Ok") is { } ok && ok.GetValue(r) is not false) return false;
        foreach (var name in new[] { "Reason", "RefusedReason" })
            if (type.GetProperty(name) is { PropertyType: var pt } prop && pt == typeof(string) && Equals(prop.GetValue(r), reason)) return true;
        return false;
    }

    private static bool Refused(object? r) => Says(r, Gone);

    // A result with Ok false: for the retired instance's own call, whose path past the late check is the one it had before 1.0
    // (a member that answers a refusal, such as "not available here" on the fake table, did nothing).
    private static bool NotOk(object? r) => r is System.Runtime.CompilerServices.ITuple { Length: 2 } t
        ? t[0] is false
        : r?.GetType().GetProperty("Ok") is { } ok && ok.GetValue(r) is false;

    private static readonly string Unloading = "the mod is unloading";

    // The retired instance's own call keeps what it did before 1.0 for that shape: exactly RequireAlive's "the mod is
    // unloading" (thrown, or as a refused result's reason), or the capability's KilnUnavailableException where a member
    // checks that first and the fake table has none. Not any message that merely mentions the tick thread.
    private static bool KeptThrow(Exception e) =>
        e is KilnUnavailableException || (e is InvalidOperationException && e.Message == Unloading);

    // a scene surface over a texture Kiln's own code made (Unavailable on the fake table, never disposed meanwhile)
    private static SceneSurface Surface() =>
        new(new WorldPosition(0, 0, 0), System.Numerics.Vector3.UnitX, System.Numerics.Vector3.UnitY, 1, 1, _surfaceTexture!, "late");
    private static RenderTexture? _surfaceTexture;

    // Every member R3b converted whose late check is reachable here: its name as the log line says it, the call, and its
    // exact "nothing" answer.
    private static (string Api, Func<object?> Call, Func<object?, bool> Nothing)[] Calls() =>
    [
        ("Hud.Remove", Void(() => Hud.Remove("late.line")), NoAnswer),
        ("Hud.Panel", () => Hud.Panel("late", new HudPanelOptions { Width = 10, Height = 10 }), r => r is HudPanel),
        ("Hud.BeginArrangement", () => Hud.BeginArrangement(), Null),
        ("Ui.Menus.Add", () => Ui.Menus.Add(MenuLocation.PauseMenu, "Late", () => { }), Null),
        ("Ui.Menus.KilnEntryVisible", Void(() => Ui.Menus.KilnEntryVisible = false), NoAnswer),
        ("Ui.Window", () => Ui.Window("Late", _ => { }), r => r is UiWindow w && !UiEngine.Windows.Contains(w)),
        ("Ui.Screen", () => Ui.Screen("Late", _ => { }), r => r is UiScreen { Disposed: true }),
        ("Ui.LoadImage", () => Ui.LoadImage("late.png"), Null),
        ("Ui.LoadFont", () => Ui.LoadFont("late.ttf"), Null),
        ("Ui.Themes.Define", () => Ui.Themes.Define("late-theme", new UiThemeSpec()),
            r => r is UiTheme t && !Ui.Themes.Offered.Any(o => ReferenceEquals(o, t))),
        ("Ui.Confirm", () => Ui.Confirm("Late", "Late?", "Yes", "No"), r => r is Task<bool> { IsCompletedSuccessfully: true, Result: false }),
        ("Ui.OpenEntityScreen", () => Ui.OpenEntityScreen(new EntityId(5), EntityScreenKind.NpcCrafting),
            r => r is Task<EntityScreenOpenResult> { IsCompletedSuccessfully: true, Result: { Opened: false, Refusal: ModUnloaded } }),
        ("Ui.OpenEntityScreenSession", () => Ui.OpenEntityScreenSession(new EntityId(5), EntityScreenKind.NpcCrafting, [new EntityScreenNavEntry("Late")]),
            r => r is Task<EntityScreenSessionResult> { IsCompletedSuccessfully: true, Result: { Ok: false, Session: null, Open.Refusal: ModUnloaded } }),
        ("Ui.CreateCharacterPreview", () => Ui.CreateCharacterPreview(64, 64), LatePreview),
        ("Ui.CreateEntityPreview", () => Ui.CreateEntityPreview(new EntityId(5), 64, 64), LatePreview),
        ("Render.CreateTexture", () => Render.CreateTexture(64, 64), LateTexture),
        ("Render.DrawSurface", () => Render.DrawSurface(Surface(), SurfacePass.Default), LateSurfaceDraw),
        ("Render.CreateFaces", () => Render.CreateFaces([]), LateFaces),
        ("Render.CreateRings", () => Render.CreateRings([new WorldRing(default, 1, Color.White)]), LateRings),
        ("Render.OverrideSurface", () => Render.OverrideSurface((surface, pass) => pass), NoHandle),
        ("KeyInput.Listen", () => KeyInput.Listen(_ => false), Refused),
        ("PadInput.OnTouchpad", () => PadInput.OnTouchpad(_ => { }), NoHandle),
        ("BuildCursor.Begin", () => BuildCursor.Begin(), Refused),
        ("ToolInput.Begin", () => ToolInput.Begin(new ToolInputOptions { Keys = [0x47u] }), Refused),
        ("Ui.Crafting.AddPanel", () => Ui.Crafting.AddPanel("Late", (_, _) => { }), NoHandle),
        ("Ui.Crafting.AddTab", () => Ui.Crafting.AddTab(0, "Late", []), Null),
        ("Ui.Crafting.AddSubcategory", () => Ui.Crafting.AddSubcategory(0, -1, "Late", []), Null),
        ("KeyBindings.Register", () => KeyBindings.Register("late.key", "F8", null), Unlisted),
        ("KeyBindings.RegisterSlots", () => KeyBindings.RegisterSlots("late.slots", "F8", new Dictionary<string, string>(), null), Unlisted),
        ("KeyBindings.RegisterClickModifier", () => KeyBindings.RegisterClickModifier("late.click", "Ctrl"), Unlisted),
        ("KeyBindings.RegisterWindowKey", () => KeyBindings.RegisterWindowKey("late.window", "R"), Unlisted),
        ("KeyBindings.Rebind", () => KeyBindings.Rebind("late.key", "F9"), False),
        ("KeyBindings.Reset", Void(() => KeyBindings.Reset("late.key")), NoAnswer),
        ("KeyBindings.RebindSlot", () => KeyBindings.RebindSlot("late.key", "keyboard", "F9"), False),
        ("KeyBindings.ResetSlot", () => KeyBindings.ResetSlot("late.key", "keyboard"), False),
        ("Ui.AddSettingsActions", () => Ui.AddSettingsActions("late-mod", new UiSettingsActions()), NoHandle),
        ("Ui.AddMenuSection", () => Ui.AddMenuSection("late-mod", new UiMenuSection { Title = "Late", Draw = (_, _) => { } }), Refused),
        ("Ui.AmmoList.Provide", () => Ui.AmmoList.Provide(AmmoListKind.Arrow, _ => []), r => r is AmmoListProvider { Active: false }),
        ("Ui.AmmoList.Picked", Void(() => Ui.AmmoList.Picked += Pick), NoAnswer),
        ("Ui.Inventory.OnClick", () => Ui.Inventory.OnClick(new SlotClickOptions(), _ => { }), NoHandle),
        ("Ui.Inventory.Hovered", () => Ui.Inventory.Hovered, Null),
        ("Ui.Inventory.AddChestButton", () => Ui.Inventory.AddChestButton("Late", _ => { }), NoHandle),
        ("Ui.Inventory.TintWhen", () => Ui.Inventory.TintWhen(_ => null), NoHandle),
        ("Ui.Values.Slots", () => Ui.Values.Slots(), Refused),
        ("Ui.Values.SubscribeSlots", () => Ui.Values.SubscribeSlots(_ => { }), Refused),
        ("Ui.Values.GemForgeCandidates", () => Ui.Values.GemForgeCandidates(), Refused),
        ("Ui.Values.SubscribeGemForgeCandidates", () => Ui.Values.SubscribeGemForgeCandidates(_ => { }), Refused),
        ("Ui.Values.ItemDetail", () => Ui.Values.ItemDetail(new ItemId(1)), Refused),
        ("Ui.Values.OpenTooltipDetails", () => Ui.Values.OpenTooltipDetails(), Refused),
        ("Ui.Values.TooltipLines", () => Ui.Values.TooltipLines(default, Tip), Refused),
        ("Ui.Values.ItemBar", () => Ui.Values.ItemBar(default, Bar), Refused),
        ("Ui.Values.InstanceItemBar", () => Ui.Values.InstanceItemBar(default, Bar), Refused),
        ("Ui.Values.SlotBar", () => Ui.Values.SlotBar(default, Bar), Refused),
        ("Ui.Values.HeldBar", () => Ui.Values.HeldBar(Bar), Refused),
        ("Ui.Values.Hud", () => Ui.Values.Hud(HudValue.Health, Bar), Refused),
        ("Ui.Tooltip.AddLines", () => Ui.Tooltip.AddLines(Lines), Refused),
        ("Ui.Tooltip.AddValues", () => Ui.Tooltip.AddValues(Values), Refused),
        ("Ui.GameHud.Hide", () => Ui.GameHud.Hide(GameHudPart.Vitals), NoHandle),
        ("Ui.GameHud.HidePlayDisplay", () => Ui.GameHud.HidePlayDisplay(), NoHandle),
        ("Ui.GameHints.Set", () => Ui.GameHints.Set("late", new GameHint("Late")), Refused),
        ("Ui.GameHints.Get", () => Ui.GameHints.Get("late"), Null),
        ("Ui.GameHints.Remove", () => Ui.GameHints.Remove("late"), False),
        ("Ui.GameHints.Clear", Void(() => Ui.GameHints.Clear()), NoAnswer),
        ("Ui.GameCompass.Set", () => Ui.GameCompass.Set("late", new GameCompassMark(new WorldPosition(0, 0, 0))), Refused),
        ("Ui.GameCompass.Get", () => Ui.GameCompass.Get("late"), Null),
        ("Ui.GameCompass.Remove", () => Ui.GameCompass.Remove("late"), False),
        ("Ui.GameCompass.Clear", Void(() => Ui.GameCompass.Clear()), NoAnswer),
        ("Ui.GameScreenRows.Set", () => Ui.GameScreenRows.Set("late", new GameScreenRow(HudScreen.Invalid, "Late")), Refused),
        ("Ui.GameScreenRows.Get", () => Ui.GameScreenRows.Get("late"), Null),
        ("Ui.GameScreenRows.Remove", () => Ui.GameScreenRows.Remove("late"), False),
        ("Ui.GameScreenRows.Clear", Void(() => Ui.GameScreenRows.Clear()), NoAnswer),
        ("Ui.EnemyBars.Hidden", Void(() => Ui.EnemyBars.Hidden = true), NoAnswer),
        ("Ui.EnemyBars.Hide", Void(() => Ui.EnemyBars.Hide(new EntityId(5))), NoAnswer),
        ("Ui.EnemyBars.Show", Void(() => Ui.EnemyBars.Show(new EntityId(5))), NoAnswer),
        ("Ui.EnemyBars.ClearHidden", Void(() => Ui.EnemyBars.ClearHidden()), NoAnswer),
        ("Ui.ShieldBars.Set", Void(() => Ui.ShieldBars.Set(new EntityId(5), 10)), NoAnswer),
        ("Ui.ShieldBars.Clear", Void(() => Ui.ShieldBars.Clear(new EntityId(5))), NoAnswer),
        ("Ui.ShieldBars.ClearAll", Void(() => Ui.ShieldBars.ClearAll()), NoAnswer),
        ("Ui.PlayerBars.SetTickSpacing", Void(() => Ui.PlayerBars.SetTickSpacing(PlayerBar.Health, 1)), NoAnswer),
        ("Ui.PlayerBars.ClearTickSpacing", Void(() => Ui.PlayerBars.ClearTickSpacing(PlayerBar.Health)), NoAnswer),
        ("Ui.PlayerBars.PlayFocusFullCue", Void(() => Ui.PlayerBars.PlayFocusFullCue()), NoAnswer),
        ("Ui.DamageNumbers.Hidden", Void(() => Ui.DamageNumbers.Hidden = true), NoAnswer),
        ("Ui.DamageNumbers.LabelsHidden", Void(() => Ui.DamageNumbers.LabelsHidden = true), NoAnswer),
        ("Ui.DamageNumbers.Subscribe", () => Ui.DamageNumbers.Subscribe(_ => { }), NoHandle),
        ("Gems.AllowSockets", () => GemForgeSockets.Widen(2), Refused),
    ];

    private static bool Unlisted(object? r) => r is KeyBinding { Disposed: true } b && !KeyBindings.All.Contains(b);

    private static readonly HashSet<string> CleanUps =
        ["KeyBindings.Rebind", "KeyBindings.Reset", "KeyBindings.RebindSlot", "KeyBindings.ResetSlot"];

    [Fact]
    public void A_late_call_of_each_member_does_nothing_and_says_so_once_in_the_log()
    {
        var failures = new List<string>();
        foreach (var (api, call, nothing) in Calls())
        {
            // no mod on the thread, under the unloaded mod's flow: before 1.0 most of these acted as Kiln's own. It must log its
            // line, change nothing, throw nothing at all, and answer exactly its "nothing" value.
            var late = Mod();
            var answers = new List<object?>();
            try
            {
                LateCalls.LateCall(late, () => { var r = call(); lock (answers) answers.Add(r); }, State, LateCallShapes.NullUnderFlow,
                    refused: static _ => false);
                if (!Logged(late, api)) failures.Add($"{api}: no \"was called after the mod unloaded\" line for {late.Info.Id}");
                if (answers.Count != 1) failures.Add($"{api}: {answers.Count} answers, not 1");
                else if (!nothing(answers[0])) failures.Add($"{api}: answered {Show(answers[0])}, not its \"nothing\" value");
            }
            catch (Exception e)
            {
                failures.Add($"{api}: {e.Message}");
            }
            // the retired instance's own call, on the tick and on a worker it was on: its "nothing" value, or exactly the
            // refusal it had before 1.0 (thrown, or as a refused result's reason). The members that change the player's keys
            // act for it, as on 33.23 (A_mods_own_clean_up_still_changes_the_players_keys_until_a_reload_runs).
            if (CleanUps.Contains(api)) continue;
            answers.Clear();
            try
            {
                LateCalls.LateCall(Mod(), () => { var r = call(); lock (answers) answers.Add(r); }, State,
                    LateCallShapes.OnTick | LateCallShapes.DeadOnWorker, KeptThrow);
                foreach (var r in answers)
                    if (!nothing(r) && !Says(r, Unloading) && !NotOk(r)) failures.Add($"{api} (the retired instance): answered {Show(r)}");
            }
            catch (Exception e)
            {
                failures.Add($"{api} (the retired instance): {e.Message}");
            }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    private static string Show(object? r) => r switch
    {
        null => "null",
        Task t => $"a task ({t.Status})",
        _ => $"{r.GetType().Name} {r}",
    };

    // UiDraw.Look and UiDraw.ColorPicker (since 1.0): with no mod on the thread under an unloaded mod's flow they push no look
    // (before, Kiln's) and pick nothing (before, in a picker state of Kiln's), each logged once. A gone mod's own draw code (a
    // boot author's window after its OnBoot) keeps both, as before.
    [Fact]
    public void A_late_look_or_colour_picker_does_nothing()
    {
        var ui = new UiDraw();
        var answers = new List<(UiDraw.LookScope, bool, Color)>();
        var late = Mod();
        LateCalls.LateCall(late, () =>
        {
            var look = ui.Look(UiStyle.Game);
            var color = new Color(1, 2, 3);
            var picked = ui.ColorPicker("late.picker", ref color);
            lock (answers) answers.Add((look, picked, color));
        }, () => ui.LookDepth, LateCallShapes.NullUnderFlow, refused: static _ => false);
        Assert.True(Logged(late, "UiDraw.Look"));
        Assert.True(Logged(late, "UiDraw.ColorPicker"));
        Assert.Equal((default(UiDraw.LookScope), false, new Color(1, 2, 3)), Assert.Single(answers));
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
            LateCalls.LateCall(b, () => Hud.Remove("late.kiln"), () => UiEngine.FindHud("late.kiln"), refused: static _ => false);
            Assert.True(Logged(b, "Hud.Remove"));
            Hud.Remove("late.kiln");  // Kiln's own code: its own line
            Assert.Null(UiEngine.FindHud("late.kiln"));
        }
        finally
        {
            UiEngine.RemoveHud(kiln);
            UiEngine.RemoveHud(mine);
        }
    }

    // A context Kiln follows for data packs' keys (KeyContext.Follows, #382) is Kiln's and shared by every pack's keys on that
    // value: a late write to its Active changes nothing and says so once. A live mod's write still holds until the value next
    // changes (DECISIONS.md, "A data pack's key context"), Kiln's own code writes as before, and a mod's own context (Follows
    // null) takes any write, as before 1.0.
    [Fact]
    public void A_late_write_to_a_context_Kiln_follows_changes_nothing()
    {
        var followed = new KeyContext { Follows = "game.screen", Refresh = static () => { } };
        followed.Active = "InGame";  // Kiln's own code (no mod on the thread)
        var late = Mod();
        LateCalls.LateCall(late, () => followed.Active = "Map", () => followed.Active, refused: static _ => false);
        Assert.True(Logged(late, "KeyContext.Active"));
        Assert.Equal("InGame", followed.Active);
        As(Mod(), () => followed.Active = "Map");  // a live mod's write holds
        Assert.Equal("Map", followed.Active);
        followed.SetFollowed("Inventory");  // UiKeyContexts' own write
        Assert.Equal("Inventory", followed.Active);
        var own = new KeyContext();
        LateCalls.LateCall(Mod(), () => own.Active = "Map", () => 0, refused: static _ => false);
        Assert.Equal("Map", own.Active);
    }

    // keybinds.json holds the player's choices: a late call never writes it and never changes a binding.
    [Fact]
    public void A_late_key_binding_call_never_writes_keybinds_json_or_changes_a_binding()
    {
        var path = KeyBindings.FilePath!;
        File.WriteAllText(path, """{ "bindings": { "late.saved": "F7" } }""");
        var saved = As(Mod(), () => KeyBindings.Register("late.saved", "F6", null));
        var slotted = As(Mod(), () => KeyBindings.RegisterSlots("late.slotted", "F6", new Dictionary<string, string> { ["keyboard.alt"] = "F5" }, null));
        try
        {
            Assert.Equal("F7", saved.Key.ToString());  // the player's choice
            Assert.True(As(Mod(), () => KeyBindings.RebindSlot("late.slotted", "keyboard.alt", "F3")));  // and one for a slot
            string Slots() => string.Join(" ", slotted.Assignments.Select(x => x.Key.ToString()));
            Assert.Equal("F6 F3 None", Slots());
            (int, string, string, string, bool) Now() =>
                (KeyBindings.All.Count, saved.Key.ToString(), Slots(), File.ReadAllText(path), KeyBindings.Find("late.new") is null);
            KeyBinding? got = null;
            var late = Mod();
            LateCalls.LateCall(late, () => got = KeyBindings.Register("late.new", "F8", null), Now, LateCallShapes.NullUnderFlow,
                refused: static _ => false);
            Assert.True(Logged(late, "KeyBindings.Register"));
            Assert.True(Unlisted(got));  // a disposed binding the mod may keep, never listed: it never fires
            // with no mod on the thread (no throw): Rebind answers false, and none of them writes keybinds.json
            const LateCallShapes own = LateCallShapes.NullUnderFlow;
            var rebinds = new List<bool>();
            LateCalls.LateCall(Mod(), () => { var r = KeyBindings.Rebind("late.saved", "F10"); lock (rebinds) rebinds.Add(r); }, Now, own, static _ => false);
            LateCalls.LateCall(Mod(), () => { var r = KeyBindings.Rebind("late.saved", "None"); lock (rebinds) rebinds.Add(r); }, Now, own, static _ => false);
            Assert.Equal(2, rebinds.Count);
            Assert.DoesNotContain(true, rebinds);
            LateCalls.LateCall(Mod(), () => KeyBindings.Reset("late.saved"), Now, own, static _ => false);
            Assert.Equal("F7", saved.Key.ToString());
            // a slot: RebindSlot and ResetSlot answer false, and the player's slot choice stays (in keybinds.json too)
            var slots = new List<bool>();
            LateCalls.LateCall(Mod(), () => { var r = KeyBindings.RebindSlot("late.slotted", "keyboard.alt", "F10"); lock (slots) slots.Add(r); }, Now, own, static _ => false);
            LateCalls.LateCall(Mod(), () => { var r = KeyBindings.ResetSlot("late.slotted", "keyboard.alt"); lock (slots) slots.Add(r); }, Now, own, static _ => false);
            Assert.Equal(2, slots.Count);
            Assert.DoesNotContain(true, slots);
            Assert.Equal("F6 F3 None", Slots());
        }
        finally
        {
            saved.Dispose();
            slotted.Dispose();
        }
    }

    // What Kiln still runs of a mod as it takes it down (the retired instance on the thread) changes the player's keys as on
    // 33.23: a mod that puts a key back in its own clean-up still does. Once a reload of the mod runs, the old instance
    // changes nothing (the newest load's bindings are its own), also after that load has unloaded in its turn.
    [Fact]
    public void A_mods_own_clean_up_still_changes_the_players_keys_until_a_reload_runs()
    {
        var path = KeyBindings.FilePath!;
        File.WriteAllText(path, """{ "bindings": { } }""");
        var kiln = KeyBindings.Register("late.clean", "F6", null);  // another owner's binding, so the unload does not take it
        var slotted = KeyBindings.RegisterSlots("late.clean.slots", "F6", new Dictionary<string, string> { ["keyboard.alt"] = "F5" }, null);
        try
        {
            string Slots() => string.Join(" ", slotted.Assignments.Select(x => x.Key.ToString()));
            var old = Mod();
            old.Retire();
            foreach (var shape in new[] { LateCallShapes.OnTick, LateCallShapes.DeadOnWorker })
            {
                Run(old, shape, () =>
                {
                    Assert.True(KeyBindings.Rebind("late.clean", "F10"));
                    Assert.Equal("F10", kiln.Key.ToString());
                    Assert.Contains("F10", File.ReadAllText(path));
                    KeyBindings.Reset("late.clean");
                    Assert.Equal("F6", kiln.Key.ToString());
                    Assert.True(KeyBindings.RebindSlot("late.clean.slots", "keyboard.alt", "F9"));
                    Assert.Equal("F6 F9 None", Slots());
                    Assert.True(KeyBindings.ResetSlot("late.clean.slots", "keyboard.alt"));
                    Assert.Equal("F6 F5 None", Slots());
                });
                Assert.False(Logged(old, "KeyBindings.Rebind"));
            }
            // a reload runs: the old instance changes nothing, and nothing after that load unloads either
            var next = HostAccess.CreateContext(new ModInfo(old.Info.Id, old.Info.Id, "1.0.0", _temporary), 0x7b00ul, _temporary);
            _mods.Add(next);
            void Nothing()
            {
                var before = (kiln.Key.ToString(), Slots(), File.ReadAllText(path));
                foreach (var shape in new[] { LateCallShapes.OnTick, LateCallShapes.DeadOnWorker })
                    Run(old, shape, () =>
                    {
                        Assert.False(KeyBindings.Rebind("late.clean", "F11"));
                        KeyBindings.Reset("late.clean");
                        Assert.False(KeyBindings.RebindSlot("late.clean.slots", "keyboard.alt", "F11"));
                        Assert.False(KeyBindings.ResetSlot("late.clean.slots", "keyboard.alt"));
                    });
                Assert.Equal(before, (kiln.Key.ToString(), Slots(), File.ReadAllText(path)));
            }
            Assert.True(KeyBindings.Rebind("late.clean", "F12"));
            Nothing();
            Assert.True(Logged(old, "KeyBindings.Rebind"));
            next.Retire();
            Nothing();
        }
        finally
        {
            kiln.Dispose();
            slotted.Dispose();
        }
    }

    // Runs code as the retired instance's own call: on this thread, or on a worker the instance is on.
    private static void Run(ModContext mod, LateCallShapes shape, Action code)
    {
        void Call()
        {
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = mod;
            try { code(); }
            finally { ModContext.CurrentMod = outer; }
        }
        if (shape == LateCallShapes.OnTick) { Call(); return; }
        Exception? error = null;
        var worker = new Thread(() => { try { Call(); } catch (Exception e) { error = e; } }) { IsBackground = true };
        worker.Start();
        worker.Join();
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    // The retired instance's own Register (Kiln running its code as it unloads) keeps its refusal from before 1.0 of an id
    // another binding holds, another mod's or Kiln's own: "key binding <id> is already registered". Its own id (its binding
    // went with its unload) and a new one get the disposed binding nothing lists, as every shape with no mod on its thread does.
    [Fact]
    public void A_retired_mods_own_register_of_a_taken_id_keeps_its_throw()
    {
        var other = As(Mod(), () => KeyBindings.Register("late.taken", "F6", null));
        var kiln = KeyBindings.Register("late.kilns", "F7", null);  // Kiln's own: no mod on the thread
        var mod = Mod();
        As(mod, () => KeyBindings.Register("late.own", "F8", null));
        try
        {
            string Now() => string.Join(" ", KeyBindings.All.Select(b => $"{b.Id}={b.Key}"));
            foreach (var id in new[] { "late.taken", "late.kilns" })
                UiLateExact.KeepsItsThrow(mod, () => KeyBindings.Register(id, "F9", null), Now, $"key binding {id} is already registered");
            var got = new List<KeyBinding>();
            foreach (var id in new[] { "late.own", "late.fresh" })
                UiLateExact.ThrowsNothing(mod, () => { var b = KeyBindings.Register(id, "F9", null); lock (got) got.Add(b); }, Now);
            Assert.Equal(6, got.Count);
            Assert.All(got, b => Assert.True(Unlisted(b)));
            Assert.Null(KeyBindings.Find("late.own"));
        }
        finally
        {
            other.Dispose();
            kiln.Dispose();
        }
    }

    // GameHints, GameCompass and GameScreenRows document an ArgumentNullException for a null id (and a null hint, mark or row).
    // It comes first, for a late call in every shape too, as before 1.0: the late check never hides the caller's own bug.
    [Fact]
    public void A_late_call_with_a_null_argument_keeps_its_ArgumentNullException()
    {
        (string Name, Action Call)[] calls =
        [
            ("Ui.GameHints.Set (id)", () => Ui.GameHints.Set(null!, new GameHint("late"))),
            ("Ui.GameHints.Set (hint)", () => Ui.GameHints.Set("late", null!)),
            ("Ui.GameHints.Get", () => Ui.GameHints.Get(null!)),
            ("Ui.GameHints.Remove", () => Ui.GameHints.Remove(null!)),
            ("Ui.GameCompass.Set (id)", () => Ui.GameCompass.Set(null!, new GameCompassMark(new WorldPosition(0, 0, 0)))),
            ("Ui.GameCompass.Set (mark)", () => Ui.GameCompass.Set("late", null!)),
            ("Ui.GameCompass.Get", () => Ui.GameCompass.Get(null!)),
            ("Ui.GameCompass.Remove", () => Ui.GameCompass.Remove(null!)),
            ("Ui.GameScreenRows.Set (id)", () => Ui.GameScreenRows.Set(null!, new GameScreenRow(default, "late"))),
            ("Ui.GameScreenRows.Set (row)", () => Ui.GameScreenRows.Set("late", null!)),
            ("Ui.GameScreenRows.Get", () => Ui.GameScreenRows.Get(null!)),
            ("Ui.GameScreenRows.Remove", () => Ui.GameScreenRows.Remove(null!)),
        ];
        var failures = new List<string>();
        foreach (var (name, call) in calls)
        {
            var thrown = 0;
            LateCalls.LateCall(Mod(), () =>
            {
                try { call(); }
                catch (ArgumentNullException) { Interlocked.Increment(ref thrown); }
            }, State, refused: static _ => false);
            if (thrown != 3) failures.Add($"{name}: {thrown} of the 3 late shapes threw ArgumentNullException");
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }
}
