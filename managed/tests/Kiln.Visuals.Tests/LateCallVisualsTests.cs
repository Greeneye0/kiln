// SPDX-License-Identifier: MIT
// 1.0 late calls of Kiln.Visuals and the character editor: a mod that already unloaded (its own thread, a timer, an await
// that resumed after the unload, a callback Kiln still runs for the retired instance) changes nothing and leaves nothing
// of itself behind. Before, the trackers of the mods to clean up subscribed a cleanup on the retired instance, which never
// runs, and so kept the instance (and its load context) for good. The retired instance still gets 33.23's checks.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class LateCallVisualsTests : IDisposable
{
    private static readonly EntityId Player = new(10);
    private readonly VisualsRuntimeTests.MockVisualsHost _host = new() { IsHosting = true, IsClient = true };
    private readonly CharacterEditorTests.FakeEditorHost _editor = new() { LocalPlayer = new EntityId(10) };
    private readonly VisualsGlowTests.MockGlowHost _glow = new() { IsHosting = true, IsClient = true };
    private readonly ModelColorsTests.MockHost _colors = new();

    public LateCallVisualsTests()
    {
        CharacterEditorRuntime.ResetForTests(_editor);
        VisualsRuntime.Reset(_host);
        VisualsRuntime.ResetGlows(_glow);
        VisualsRuntime.ResetModelColors(_colors);
        VisualsRuntime.TickThreadCheckOverride = static () => true;
    }

    public void Dispose()
    {
        CharacterEditorRuntime.ResetForTests(null);
        VisualsRuntime.Reset();
        VisualsRuntime.ResetGlows();
        VisualsRuntime.ResetModelColors();
    }

    private static ModContext NewMod(ulong owner) =>
        HostAccess.CreateContext(new ModInfo("late-visuals", "Late", "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private static VisualOverride Head() => VisualOverride.Show(VisualSlot.Head, new ItemId(1001));
    private static VisualOverride Hair() => VisualOverride.Show(VisualSlot.Hair, new ItemId(1002));
    private static EditorTab Tab() => new("late-tab", "Late", [new EditorLabelRow("row", "Hi")]);
    private static CharacterLook Look() => CharacterCatalog.Presets.First(p => p.Offered).Look;

    private string State() => string.Join(" ", _host.EntryCount, _host.BroadcastMessages.Count, _editor.Tabs.Count,
        _editor.Previews.Count, _editor.DraftWrites.Count, _editor.Images.Count, _editor.Opens.Count, _glow.NativeGlows.Count,
        _glow.BroadcastMessages.Count, _colors.Drawn.Count, _colors.Broadcasts.Count, Visuals.ModelColorsOf(Player));

    /// <summary>Every member that changes something, as a mod's code calls it.</summary>
    private static void Call()
    {
        Visuals.Set(Player, Head());
        Visuals.Set(Player, [Head()]);
        Visuals.Set(Player, VisualOverride.Clear(VisualSlot.Head));
        Visuals.Clear(Player, VisualSlot.Head);
        Visuals.ClearAll(Player);
        Visuals.SetLocalPreview(Head());
        Visuals.SetLocalPreview(VisualOverride.Clear(VisualSlot.Head));
        Visuals.SetLocalPreview([Hair()]);
        Visuals.ClearLocalPreview(VisualSlot.Head);
        Visuals.ClearAllLocalPreview();
        Visuals.ClearHeldGlow(Player);
        Visuals.ClearLocalHeldGlowPreview();
        Visuals.ClearModelColors(Player);
        CharacterEditor.SetTab(Tab()).Dispose();
        CharacterEditor.RemoveTab("late-tab");
        CharacterEditor.ClearTabs();
        CharacterEditor.SetPreview(Look());
        CharacterEditor.SetPreview((CharacterLook?)null);
        CharacterEditor.SetPreview(Hair());
        CharacterEditor.SetPreview(VisualOverride.Clear(VisualSlot.Hair));
        CharacterEditor.ClearPreview();
        CharacterEditor.SetDraft(Look());
        _ = CharacterEditor.Open();
        _ = CharacterEditor.Open(Player);
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_changes_nothing()
    {
        _editor.Mode = CharacterEditorNative.ModeCreator;  // SetDraft needs an open editor
        var names = new (string Name, Action Call)[]
        {
            ("Set", () => Visuals.Set(Player, Head())),
            ("Set batch", () => Visuals.Set(Player, [Head()])),
            ("Set clear", () => Visuals.Set(Player, VisualOverride.Clear(VisualSlot.Head))),
            ("Clear", () => Visuals.Clear(Player, VisualSlot.Head)),
            ("ClearAll", () => Visuals.ClearAll(Player)),
            ("SetLocalPreview", () => Visuals.SetLocalPreview(Head())),
            ("SetLocalPreview clear", () => Visuals.SetLocalPreview(VisualOverride.Clear(VisualSlot.Head))),
            ("SetLocalPreview batch", () => Visuals.SetLocalPreview([Hair()])),
            ("ClearLocalPreview", () => Visuals.ClearLocalPreview(VisualSlot.Head)),
            ("ClearAllLocalPreview", () => Visuals.ClearAllLocalPreview()),
            ("ClearHeldGlow", () => Visuals.ClearHeldGlow(Player)),
            ("ClearLocalHeldGlowPreview", () => Visuals.ClearLocalHeldGlowPreview()),
            ("ClearModelColors", () => Visuals.ClearModelColors(Player)),
            ("SetTab", () => CharacterEditor.SetTab(Tab()).Dispose()),
            ("RemoveTab", () => CharacterEditor.RemoveTab("late-tab")),
            ("ClearTabs", () => CharacterEditor.ClearTabs()),
            ("SetPreview look", () => CharacterEditor.SetPreview(Look())),
            ("SetPreview null", () => CharacterEditor.SetPreview((CharacterLook?)null)),
            ("SetPreview slot", () => CharacterEditor.SetPreview(Hair())),
            ("SetPreview slot clear", () => CharacterEditor.SetPreview(VisualOverride.Clear(VisualSlot.Hair))),
            ("ClearPreview", () => CharacterEditor.ClearPreview()),
            ("SetDraft", () => CharacterEditor.SetDraft(Look())),
            ("Open", () => Assert.Equal(CharacterEditorOpenRefusal.ModUnloaded, CharacterEditor.Open().Result.Refusal)),
            ("Open player", () => Assert.Equal(CharacterEditorOpenRefusal.ModUnloaded, CharacterEditor.Open(Player).Result.Refusal)),
        };
        var failures = new List<string>();
        ulong owner = 7100;
        foreach (var (name, call) in names)
        {
            var mod = NewMod(owner++);
            try { LateCalls.LateCall(mod, call, State); }
            catch (LateCallException e) { failures.Add(name + ": " + e.Message); }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public void A_late_prop_call_does_not_need_a_tick_or_a_piece()
    {
        LateCalls.LateCall(NewMod(7352), () =>
        {
            PropModels.Set(EntityId.None, GameModelRef.None);
            Assert.False(PropModels.TryGet(Player, out _));
        }, State);
    }

    [Fact]
    public void A_retired_mod_cannot_colour_an_item_or_leave_an_outline()
    {
        // A live call would reject this empty item. Late calls must stop before touching the store.
        LateCalls.LateCall(NewMod(7351), () =>
        {
            Visuals.SetItemTint(ItemInstanceRef.None, Color.White);
            Assert.False(Visuals.ClearItemTint(ItemInstanceRef.None));
            Assert.Equal(ItemDyeResult.ModUnloaded, Visuals.SetItemDye(ItemInstanceRef.None, 0, Color.White));
            Visuals.SetInvisibleOutline(Player, Color.White);
            Assert.False(Visuals.ClearInvisibleOutline(Player));
            Ui.World.LocalSilhouette(Color.White).Dispose();
        }, () => (State(), HeldTints.Tracked, HeldTints.Drawing, InvisibleOutlines.Top(Player), Ui.World.LocalSilhouetteTint));
    }

    // The retired instance's own call is refused, as SetHeldGlow's is; the late ones change nothing.
    [Fact]
    public void A_late_call_gives_no_model_its_colours()
    {
        var colors = new ModelColors { Glow = new Color(255, 0, 0) };
        LateCalls.LateCall(NewMod(7401), () => Visuals.SetModelColors(Player, colors), State,
            refused: static e => e is InvalidOperationException { Message: "the mod is unloading" });
        Assert.Null(Visuals.ModelColorsOf(Player));

        // a live mod's stay when another mod's late code clears its own
        var live = NewMod(7402);
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = live;
        try { Visuals.SetModelColors(Player, colors); }
        finally { ModContext.CurrentMod = previous; }
        LateCalls.LateCall(NewMod(7403), () => Visuals.ClearModelColors(Player), State);
        LateCalls.LateCall(NewMod(7404), () => Assert.Null(Visuals.ModelColorsOf(Player)), State);
        Assert.Equal(colors.Glow, Visuals.ModelColorsOf(Player)!.Colors.Glow);
    }

    [Fact]
    public void A_late_call_keeps_nothing_of_the_mod()
    {
        _editor.Mode = CharacterEditorNative.ModeCreator;
        var left = LateCalls.FromModCode(() => NewMod(7201), typeof(LateCallVisualsTests), nameof(Call));
        Assert.True(LateCalls.Collected(left), "a late call left a reference to the unloaded mod");
    }

    // The retired instance's own call gets 33.23's checks and throws, then does nothing.
    [Fact]
    public void The_retired_instance_gets_33_23s_checks_and_then_does_nothing()
    {
        var mod = NewMod(7301);
        mod.Retire();
        var before = State();
        Exception? Own(Action call)
        {
            var previous = ModContext.CurrentMod;
            ModContext.CurrentMod = mod;
            try { call(); return null; }
            catch (Exception e) { return e; }
            finally { ModContext.CurrentMod = previous; }
        }

        Assert.IsType<ArgumentException>(Own(() => Visuals.Clear(EntityId.None, VisualSlot.Head)));
        Assert.IsType<ArgumentException>(Own(() => Visuals.Clear(Player, (VisualSlot)999)));
        Assert.IsType<ArgumentException>(Own(() => Visuals.ClearAll(EntityId.None)));
        Assert.IsType<ArgumentException>(Own(() => Visuals.Set(EntityId.None, [Head()])));
        Assert.IsType<ArgumentException>(Own(() => Visuals.ClearLocalPreview((VisualSlot)999)));
        Assert.IsType<ArgumentException>(Own(() => CharacterEditor.RemoveTab(" ")));
        Assert.IsType<ArgumentException>(Own(() => CharacterEditor.SetPreview(Head())));  // not a body slot
        Assert.IsType<InvalidOperationException>(Own(() => CharacterEditor.SetDraft(Look())));  // no editor open
        _editor.NativeTabsAvailable = false;
        Assert.IsType<KilnUnavailableException>(Own(() => CharacterEditor.SetTab(Tab())));
        _editor.PreviewAvailable = false;
        Assert.IsType<KilnUnavailableException>(Own(() => CharacterEditor.SetPreview(Look())));
        _editor.NativeTabsAvailable = _editor.PreviewAvailable = true;
        // 33.23 refused a preview kept for the next world from a retired mod, and still does
        _host.LocalPlayer = EntityId.None;
        var refused = Own(() => Visuals.SetLocalPreview(Head()));
        Assert.Equal("the mod is unloading", Assert.IsType<InvalidOperationException>(refused).Message);
        refused = Own(() => Visuals.SetLocalPreview([Head()]));
        Assert.Equal("the mod is unloading", Assert.IsType<InvalidOperationException>(refused).Message);
        _host.LocalPlayer = Player;
        _editor.Mode = CharacterEditorNative.ModeCreator;  // with an editor open every member passes 33.23's checks
        Assert.Null(Own(Call));
        Assert.Equal(before, State());
    }
}
