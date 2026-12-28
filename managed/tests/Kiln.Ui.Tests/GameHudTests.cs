// SPDX-License-Identifier: MIT
// Ui.GameHints and Ui.GameCompass (0.2.0-dev.32.13) without the game: kiln.ui.gamehud's struct layouts, what an entry hands
// kiln-core (its label cut at a character, the modifiers of each half), and where a bearing sits on the game's compass.
// kiln-core's half (the binding record, the bar) is native/core/tests/ui_gamehud_test.cpp.
#pragma warning disable KILNX033 // UiScaleInfo: Kiln's own experimental surface
using System.Reflection;
using Xunit;

namespace Kiln.GameHudTests;

public sealed unsafe class GameHudTests
{
    [Fact]
    public void OnlyOptedInHintsJoinThePointedCard()
    {
        var h = new GameHint("Take") { OnItemCard = true };
        Assert.Equal(1u, GameHintsRuntime.ToNative(h, default, default, "en-us").Reserved);
        Assert.Equal(0u, GameHintsRuntime.ToNative(new GameHint("Sort"), default, default, "en-us").Reserved);
    }

    [Fact]
    public void NativeLayoutsMatchTheHeader()
    {
        Assert.Equal(152, sizeof(GameHudNative.Hint));  // kiln_ui_gamehud.h's static_asserts
        Assert.Equal(40, sizeof(GameHudNative.State));
        Assert.Equal(24, sizeof(GameHudNative.Table));
    }

    [Fact]
    public void AnEntryHandsEachHalfItsOwnModifiers()
    {
        var h = new GameHint("Deposit") { Key = new KeyChord('G', KeyMods.Ctrl), Pad = new KeyChord(0x20C, KeyMods.PadLB) };
        var n = GameHintsRuntime.ToNative(h, h.Key, h.Pad, "en-us");
        Assert.Equal((uint)'G', n.Key);
        Assert.Equal((uint)KeyMods.Ctrl, n.KeyMods);
        Assert.Equal(0x20Cu, n.Pad);
        Assert.Equal((uint)KeyMods.PadLB, n.PadMods);
        Assert.Equal(7u, n.LabelLen);
        Assert.Equal((byte)'D', n.Label[0]);
    }

    [Fact]
    public void ALongLabelIsCutAtAWholeCharacter()
    {
        var text = new string('a', 127) + "é";  // 129 bytes: the 2-byte é would be split at 128
        var n = GameHintsRuntime.ToNative(new GameHint(text), new KeyChord('G', KeyMods.None), KeyChord.None, "en-us");
        Assert.Equal(127u, n.LabelLen);
        Assert.Equal("the label is over 128 UTF-8 bytes (*)", GameHintsRuntime.LabelProblem(new UiText(text)));
        Assert.Equal("the label is empty (*)", GameHintsRuntime.LabelProblem(new UiText("")));
        Assert.Null(GameHintsRuntime.LabelProblem(UiText.Of(("en-us", "Sort"), ("de-de", "Sortieren"))));
    }

    [Fact]
    public void TheWheelHasNoKeyCap()
    {
        var (key, pad) = GameHintsRuntime.Halves(new GameHint("Zoom") { Key = new KeyChord(0x100, KeyMods.None), Pad = new KeyChord(0x20F, KeyMods.None) });
        Assert.Equal(KeyChord.None, key);
        Assert.Equal(0x20Fu, pad.VirtualKey);
    }

    [Fact]
    public void CombosMouseButtonsControllerAndNoCapKeysReachNativeIntact()
    {
        var combo = new GameHint("Stack") { Key = KeyChord.Parse("Ctrl+Shift+G"), Pad = KeyChord.Parse("Pad:LT+RB+Y") };
        var cn = GameHintsRuntime.ToNative(combo, combo.Key, combo.Pad, "en-us");
        Assert.Equal((uint)'G', cn.Key);
        Assert.Equal((uint)(KeyMods.Ctrl | KeyMods.Shift), cn.KeyMods);
        Assert.Equal(0x20Fu, cn.Pad);
        Assert.Equal((uint)(KeyMods.PadLT | KeyMods.PadRB), cn.PadMods);

        var mouse = new GameHint("Ping") { Key = new KeyChord(0x05, KeyMods.None) };
        var (mk, _) = GameHintsRuntime.Halves(mouse);
        var mn = GameHintsRuntime.ToNative(mouse, mk, KeyChord.None, "en-us");
        Assert.Equal(0x05u, mn.Key);
        Assert.Equal(0u, mn.KeyMods);

        // 0xAD (VK_VOLUME_MUTE) is not a wheel notch: Halves keeps it so native draws the label without a key cap.
        var noCap = new GameHint("No key cap") { Key = new KeyChord(0xAD, KeyMods.None) };
        var (nk, np) = GameHintsRuntime.Halves(noCap);
        Assert.Equal(0xADu, nk.VirtualKey);
        Assert.Equal(KeyChord.None, np);
        var nn = GameHintsRuntime.ToNative(noCap, nk, np, "en-us");
        Assert.Equal(0xADu, nn.Key);
        Assert.Equal(0u, nn.Pad);
        Assert.Equal(10u, nn.LabelLen);
    }

    [Fact]
    public void BindingFollowsRebindAndTwoModsEntriesOrderTogether()
    {
        var modA = HostAccess.CreateContext(new ModInfo("hints-mod-a", "Hints A", "1.0.0", Path.GetTempPath()), 0, Path.GetTempPath());
        var modB = HostAccess.CreateContext(new ModInfo("hints-mod-b", "Hints B", "1.0.0", Path.GetTempPath()), 0, Path.GetTempPath());
        var hints = typeof(GameHintsRuntime);
        var entries = (System.Collections.IList)hints.GetField("Entries", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var entryType = hints.GetNestedType("Entry", BindingFlags.NonPublic)!;
        var screen = new GameScreen(GameUiState.Play, HudScreen.StorageChest, ScreenKind.None, 0, null, 0, 1);
        // Rebind persists both slots. A previous run's profile must neither supply this run's defaults nor receive its edits.
        var previous = KilnPaths.Config;
        var profile = Directory.CreateTempSubdirectory("kiln-gamehud-");
        KeyBinding? binding = null;
        try
        {
            KilnPaths.Config = profile.FullName;
            binding = KeyBindings.Register("gamehudtests.rebind", "H", null, "Hint rebind test", "Tests");
            var hintA = new GameHint("Bound action") { Binding = binding, Screens = [HudScreen.StorageChest], Order = 1 };
            var hintB = new GameHint("Key F9") { Key = KeyChord.Parse("F9"), Screens = [HudScreen.StorageChest], Order = 2 };
            var hintNoCap = new GameHint("No key cap") { Key = new KeyChord(0xAD, KeyMods.None), Screens = [HudScreen.StorageChest], Order = 3 };
            entries.Add(Activator.CreateInstance(entryType, [modA, "bound", hintA, 1L]));
            entries.Add(Activator.CreateInstance(entryType, [modB, "f9", hintB, 2L]));
            entries.Add(Activator.CreateInstance(entryType, [modB, "nocap", hintNoCap, 3L]));

            var kbBefore = GameHintsRuntime.Pick(screen, gamepad: false);
            Assert.Equal(3, kbBefore.Count);
            Assert.Equal((uint)'H', kbBefore[0].Key.VirtualKey);
            Assert.Equal(0x78u, kbBefore[1].Key.VirtualKey);
            Assert.Equal(0xADu, kbBefore[2].Key.VirtualKey);

            // Rebinding the KeyBinding updates the picked chord immediately (no re-registration needed).
            Assert.True(KeyBindings.Rebind("gamehudtests.rebind", "Ctrl+J"));
            var kbAfter = GameHintsRuntime.Pick(screen, gamepad: false);
            Assert.Equal(3, kbAfter.Count);
            Assert.Equal((uint)'J', kbAfter[0].Key.VirtualKey);
            Assert.Equal(KeyMods.Ctrl, kbAfter[0].Key.Mods);
            Assert.Equal(0x78u, kbAfter[1].Key.VirtualKey);

            // Rebinding a controller slot makes the same Binding appear in controller mode.
            Assert.True(KeyBindings.Rebind("gamehudtests.rebind", "Pad:LB+A"));
            var padAfter = GameHintsRuntime.Pick(screen, gamepad: true);
            var padOnly = Assert.Single(padAfter);
            Assert.Equal("Bound action", padOnly.Hint.DisplayName);
            Assert.Equal(0x20Cu, padOnly.Pad.VirtualKey);
            Assert.Equal(KeyMods.PadLB, padOnly.Pad.Mods);
        }
        finally
        {
            GameHintsRuntime.RemoveOwnedBy(modA);
            GameHintsRuntime.RemoveOwnedBy(modB);
            KilnPaths.Config = previous == Path.Combine(KilnPaths.Root, "config") ? null! : previous;
            binding?.Dispose();
            modA.Retire();
            modB.Retire();
            profile.Delete(recursive: true);
        }
    }

    [Fact]
    public void BearingsAreRelativeToTheHeadingRightPositive()
    {
        var at = new WorldPosition(0, 0, 0);
        // looking north (+z): east (+x) is a quarter turn to the right, west to the left, south at the back
        Assert.Equal(Math.PI / 2, GameCompassRuntime.RelativeBearing(at, new WorldPosition(10, 0, 0), 0), 6);
        Assert.Equal(-Math.PI / 2, GameCompassRuntime.RelativeBearing(at, new WorldPosition(-10, 0, 0), 0), 6);
        Assert.Equal(Math.PI, Math.Abs(GameCompassRuntime.RelativeBearing(at, new WorldPosition(0, 0, -10), 0)), 6);
        // looking east: north is a quarter turn to the left; across 0/360
        Assert.Equal(-Math.PI / 2, GameCompassRuntime.RelativeBearing(at, new WorldPosition(0, 0, 10), 90), 6);
        Assert.Equal(Math.PI / 18, GameCompassRuntime.RelativeBearing(at, new WorldPosition(0, 0, 10), 350), 6);
    }

    [Fact]
    public void APlaceIsOnTheCompassWithinItsEnds()
    {
        var layout = (Y: 44f, UnitsPerRadian: 314f / (MathF.PI / 2), HalfSpan: 1.36f);
        // an eighth of a turn right: 157 UI units right of the centre (a quarter turn is past the ends, 1.36 rad)
        Assert.True(GameCompassRuntime.Place(2560, 1440, 1440 / 1080f, layout, Math.PI / 4, out var p));
        Assert.Equal(1280 + 157 * (1440 / 1080f), p.Center.X, 1);
        Assert.Equal(44 * (1440 / 1080f), p.Center.Y, 2);
        Assert.False(GameCompassRuntime.Place(2560, 1440, 1, layout, 1.4, out _));  // past the compass's end
        Assert.Equal(1440 / 1080f, GameCompassRuntime.PixelsPerUnit(2560, 1440, new UiScaleInfo(1, 1, 1, 1, 1, 1920, 1080, false)));
        Assert.Equal(1.5f, GameCompassRuntime.PixelsPerUnit(2560, 1440, new UiScaleInfo(1, 1.5f, 1, 1, 1, 1920, 1080, true)));
    }

    [Fact]
    public void DisplayNamesAreNeverNull()
    {
        Assert.Equal("Compass mark", new GameCompassMark(new WorldPosition(1, 2, 3)).DisplayName);
        Assert.Equal("Home", new GameCompassMark(new WorldPosition(1, 2, 3)) { Label = "Home" }.DisplayName);
        Assert.Equal("Sort", new GameHint("Sort").DisplayName);
    }
}

[Collection("bus")]
public sealed unsafe class GameHudLifetimeTests
{
    private sealed class RetiringBackend(ModContext mod) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name)
        {
            if (name != "ui.game_hints") return false;
            mod.Retire();  // unload after Set's first alive check, before its cleanup watch is installed
            return true;
        }
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
        public ulong OwnerCreate(string id) => 1;
    }

    [Fact]
    public void AnUnloadDuringRegistrationCannotLeaveAHintBehind()
    {
        var mod = HostAccess.CreateContext(new ModInfo("hint-unload", "Hint test", "1.0.0", Path.GetTempPath()),
            0, Path.GetTempPath());
        var tableField = typeof(GameHudNative).GetField("_t", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousTable = tableField.GetValue(null);
        var previousBackend = Backend.Current;
        GameHudNative.Table table = default;  // this test never calls the table: only its presence is needed
        try
        {
            tableField.SetValue(null, Pointer.Box(&table, typeof(GameHudNative.Table*)));
            Backend.Current = new RetiringBackend(mod);
            ModContext.CurrentMod = mod;
            Assert.Throws<InvalidOperationException>(() => GameHintsRuntime.Set(mod, "late",
                new GameHint("Late") { Key = new KeyChord('G', KeyMods.None) }));
        }
        finally
        {
            ModContext.CurrentMod = null;
            GameHintsRuntime.RemoveOwnedBy(mod);
            mod.Retire();
            Backend.Current = previousBackend;
            tableField.SetValue(null, previousTable);
        }
    }

    [Fact]
    public void A_mods_hints_and_compass_marks_read_back_by_their_id_for_that_mod_only()
    {
        var mod = HostAccess.CreateContext(new ModInfo("read-back", "Read test", "1.0.0", Path.GetTempPath()), 0, Path.GetTempPath());
        var other = HostAccess.CreateContext(new ModInfo("read-other", "Other test", "1.0.0", Path.GetTempPath()), 0, Path.GetTempPath());
        var hints = typeof(GameHintsRuntime);
        var entries = (System.Collections.IList)hints.GetField("Entries", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var entry = hints.GetNestedType("Entry", BindingFlags.NonPublic)!;
        var marksField = typeof(GameCompassRuntime).GetField("_marks", BindingFlags.NonPublic | BindingFlags.Static)!;
        var markType = typeof(GameCompassRuntime).GetNestedType("Mark", BindingFlags.NonPublic)!;
        var previousMarks = marksField.GetValue(null);
        var outer = HostAccess.Current;
        var hint = new GameHint("Sort") { Key = new KeyChord('G', KeyMods.None) };
        var mark = new GameCompassMark(new WorldPosition(10, 0, 20));
        try
        {
            // Set refuses without kiln-core's hint bar and the camera; the read sees what Set keeps, so the entries go in directly
            entries.Add(Activator.CreateInstance(entry, [mod, "sort", hint, 1L]));
            var marks = Array.CreateInstance(markType, 1);
            marks.SetValue(Activator.CreateInstance(markType, [mod, "camp", mark]), 0);
            marksField.SetValue(null, marks);

            Assert.Same(hint, GameHintsRuntime.Get(mod, "sort"));
            Assert.Null(GameHintsRuntime.Get(other, "sort"));  // another mod's id is its own
            Assert.Null(GameHintsRuntime.Get(mod, "nothing"));
            Assert.Same(mark, GameCompassRuntime.Get(mod, "camp"));
            Assert.Null(GameCompassRuntime.Get(other, "camp"));
            HostAccess.Current = mod;
            Assert.Same(hint, GameHudReadShim.Reads.Hint("sort"));  // the public reads: the calling mod's entries
            Assert.Same(mark, GameHudReadShim.Reads.Mark("camp"));
            HostAccess.Current = other;
            Assert.Null(GameHudReadShim.Reads.Hint("sort"));
            Assert.Null(GameHudReadShim.Reads.Mark("camp"));
            HostAccess.Current = outer;

            Assert.True(GameHintsRuntime.Remove(mod, "sort"));
            Assert.Null(GameHintsRuntime.Get(mod, "sort"));
            Assert.True(GameCompassRuntime.Remove(mod, "camp"));
            Assert.Null(GameCompassRuntime.Get(mod, "camp"));
            Assert.Throws<ArgumentNullException>(() => GameHintsRuntime.Get(mod, null!));
            Assert.Throws<ArgumentNullException>(() => GameCompassRuntime.Get(mod, null!));

            // the mod's unload takes them away, and the reads answer null (33.23 review)
            entries.Add(Activator.CreateInstance(entry, [mod, "sort", hint, 2L]));
            marks = Array.CreateInstance(markType, 1);
            marks.SetValue(Activator.CreateInstance(markType, [mod, "camp", mark]), 0);
            marksField.SetValue(null, marks);
            Assert.Same(hint, GameHintsRuntime.Get(mod, "sort"));
            Assert.Same(mark, GameCompassRuntime.Get(mod, "camp"));
            UiModCalls.Watch(mod);  // what Set does (Set itself refuses here)
            mod.Retire();
            Assert.Null(GameHintsRuntime.Get(mod, "sort"));
            Assert.Null(GameCompassRuntime.Get(mod, "camp"));
        }
        finally
        {
            HostAccess.Current = outer;
            GameHintsRuntime.RemoveOwnedBy(mod);
            marksField.SetValue(null, previousMarks);
            mod.Retire();
            other.Retire();
        }
    }

    [Fact]
    public void CompassDrawingSurvivesTheFirstModsUnload()
    {
        var runtime = typeof(GameCompassRuntime);
        var subscribed = runtime.GetField("_subscribed", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = subscribed.GetValue(null);
        var mod = HostAccess.CreateContext(new ModInfo("compass-first", "Compass test", "1.0.0", Path.GetTempPath()),
            0, Path.GetTempPath());
        var outer = HostAccess.Current;
        EventSubscription? drawing = null;
        try
        {
            subscribed.SetValue(null, 0);
            HostAccess.Current = mod;
            runtime.GetMethod("Subscribe", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null);
            drawing = Assert.Single(Events.Subscriptions, s => s.Name == "GameCompassRuntime.Draw");
            HostAccess.Current = outer;
            mod.Retire();
            Assert.True(drawing.Active, "Kiln's shared compass renderer must outlive the mod that first asked for it");
            Assert.Equal("kiln", drawing.Owner);
        }
        finally
        {
            HostAccess.Current = outer;
            mod.Retire();
            drawing?.Dispose();
            subscribed.SetValue(null, previous);
        }
    }
}
