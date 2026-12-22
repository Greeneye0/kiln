// SPDX-License-Identifier: MIT
// Ui.GameScreenRows (0.2.0-dev.32.15, EMBER #14b) without the game: kiln.ui.screenrows' struct layouts, what a row hands
// kiln-core (texts cut at a whole character), the refusals, and the life of a mod's rows against a fake kiln-core table
// (rows of the screen the game shows only, in order, pushed once; cleared when the screen is left or the mod unloads; a
// press runs the row's action as its mod). kiln-core's half (the hooks, the draw, the per-owner registry) is
// native/core/tests/ui_native_screenrows_test.inc.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Xunit;

namespace GameScreenRowsTestSuite;

public sealed unsafe class GameScreenRowsTests
{
    private static GameScreenRowSupport Altar(uint kinds = 7, uint valuePlaces = 3, uint actionPlaces = 3, string why = "") =>
        new(HudScreen.FlameAltar, why, kinds, valuePlaces, actionPlaces, 8);

    [Fact]
    public void NativeLayoutsMatchTheHeader()
    {
        // kiln_ui_screenrows.h's static_asserts
        Assert.Equal(240, sizeof(GameScreenRowsNative.Screen));
        Assert.Equal(544, sizeof(GameScreenRowsNative.Row));
        Assert.Equal(24, sizeof(GameScreenRowsNative.Press));
        Assert.Equal(32, sizeof(GameScreenRowsNative.Table));
        GameScreenRowsNative.Screen s = default;
        Assert.Equal(48, (int)((byte*)&s.Hud - (byte*)&s));
        Assert.Equal(72, (int)((byte*)&s.Drawn - (byte*)&s));
        Assert.Equal(80, (int)(s.Reason - (byte*)&s));
        GameScreenRowsNative.Row r = default;
        Assert.Equal(32, (int)(r.Label - (byte*)&r));
        Assert.Equal(160, (int)(r.Value - (byte*)&r));
        Assert.Equal(288, (int)(r.Next - (byte*)&r));
        Assert.Equal(416, (int)(r.Tooltip - (byte*)&r));
    }

    [Fact]
    public void TextIsCutAtAWholeCharacterWithoutNuls()
    {
        GameScreenRowsNative.Row r = default;
        Assert.Equal(127u, GameScreenRowsNative.Put(r.Value, new string('a', 127) + "é"));  // é would be split at 128
        Assert.Equal(3u, GameScreenRowsNative.Put(r.Next, "a\0bc"));
        Assert.Equal("abc", Encoding.UTF8.GetString(r.Next, 3));
        Assert.Equal(0u, GameScreenRowsNative.Put(r.Label, null));
    }

    [Fact]
    public void AnActionRowIsOneWithOnPress()
    {
        Assert.Equal(GameScreenRowKind.Value, new GameScreenRow(HudScreen.FlameAltar, "Flame").Kind);
        Assert.Equal(GameScreenRowKind.Action, new GameScreenRow(HudScreen.FlameAltar, "Go") { OnPress = _ => { } }.Kind);
        Assert.Equal(GameScreenRowPlace.After, new GameScreenRow(HudScreen.FlameAltar, "Flame").Place);
        Assert.Equal("ui.screen_rows.FlameAltar", Ui.GameScreenRows.CapabilityOf(HudScreen.FlameAltar));
        Assert.Equal("ui.screen_rows.FlameAltar", Altar().Capability);
    }

    [Fact]
    public void RowsTheScreenDoesNotOfferAreRefusedWithAReason()
    {
        var value = new GameScreenRow(HudScreen.FlameAltar, "Radius") { Value = _ => "40 m" };
        Assert.Null(GameScreenRowsRuntime.Problem(value, Altar()));
        Assert.Contains("not here", GameScreenRowsRuntime.Problem(value, Altar(why: "not here"))!);
        Assert.Equal("the FlameAltar screen takes no value rows", GameScreenRowsRuntime.Problem(value, Altar(kinds: 4)));
        Assert.Equal("the FlameAltar screen's value rows have no next value",
            GameScreenRowsRuntime.Problem(new GameScreenRow(HudScreen.FlameAltar, "R") { Next = _ => "50 m" }, Altar(kinds: 5)));
        Assert.Equal("the FlameAltar screen's rows have no tooltip",
            GameScreenRowsRuntime.Problem(new GameScreenRow(HudScreen.FlameAltar, "R") { Tooltip = "why" }, Altar()));
        Assert.Null(GameScreenRowsRuntime.Problem(new GameScreenRow(HudScreen.FlameAltar, "R") { Tooltip = "why" }, Altar(kinds: 15)));
        Assert.Equal("value rows cannot go before the game's on the FlameAltar screen",
            GameScreenRowsRuntime.Problem(new GameScreenRow(HudScreen.FlameAltar, "R") { Place = GameScreenRowPlace.Before }, Altar(valuePlaces: 2)));
        var action = new GameScreenRow(HudScreen.FlameAltar, "Go") { OnPress = _ => { } };
        Assert.Null(GameScreenRowsRuntime.Problem(action, Altar()));
        Assert.Equal("the FlameAltar screen takes no action rows", GameScreenRowsRuntime.Problem(action, Altar(kinds: 3)));
        Assert.Equal("action rows cannot go after the game's on the FlameAltar screen",
            GameScreenRowsRuntime.Problem(action, Altar(actionPlaces: 1)));
        Assert.Equal("a row is a value row (Value, Next) or an action row (OnPress), not both",
            GameScreenRowsRuntime.Problem(new GameScreenRow(HudScreen.FlameAltar, "Go") { OnPress = _ => { }, Value = _ => "1" }, Altar()));
        Assert.Equal("the label is empty (*)", GameScreenRowsRuntime.Problem(new GameScreenRow(HudScreen.FlameAltar, ""), Altar()));
        Assert.Equal("the label is over 128 UTF-8 bytes (de)", GameScreenRowsRuntime.Problem(
            new GameScreenRow(HudScreen.FlameAltar, UiText.Of(("en", "Radius"), ("de", new string('x', 129)))), Altar()));
    }

    [Fact]
    public void WhatAScreenTakesFollowsKilnCoresKinds()
    {
        var s = Altar(kinds: 1 | 2, valuePlaces: 2);
        Assert.True(s.Available);
        Assert.True(s.ValueRows);
        Assert.True(s.NextValues);
        Assert.False(s.ActionRows);
        Assert.False(s.Tooltips);
        Assert.Equal([GameScreenRowPlace.After], s.ValuePlaces);
        Assert.Empty(s.ActionPlaces);
        var off = Altar(why: "sigdb: no match");
        Assert.False(off.Available);
        Assert.False(off.ValueRows);
        Assert.Equal("sigdb: no match", off.UnavailableReason);
    }

    [Fact]
    public void DisplayNamesAreNeverNull()
    {
        Assert.Equal("Radius", new GameScreenRow(HudScreen.FlameAltar, "Radius").DisplayName);
        Assert.Equal("FlameAltar", Altar().DisplayName);
        Assert.Equal("AltarUpgrade", new GameScreenRowSupport(HudScreen.AltarUpgrade, "x", 0, 0, 0, 8).DisplayName);
    }
}

/// <summary>A fake kiln.ui.screenrows: FlameAltar (12) and AltarUpgrade (13) ready with every kind but tooltips, as sigdb
/// has them: AltarUpgrade's action rows go after its Upgrade button only.</summary>
internal static unsafe class FakeScreenRows
{
    public static readonly List<(ulong Owner, int Hud, string[] Labels, string[] Values)> Sets = new();
    public static readonly Queue<(ulong Owner, GameScreenRowsNative.Press Press)> Presses = new();
    public static uint LastFlags;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Prepare(uint flags, GameScreenRowsNative.Screen* screens, uint capacity, uint* count)
    {
        LastFlags |= flags;
        string[] names = ["FlameAltar", "AltarUpgrade"];
        for (var i = 0; i < names.Length && i < capacity; i++)
        {
            var s = &screens[i];
            *s = default;
            var b = Encoding.UTF8.GetBytes(names[i]);
            for (var j = 0; j < b.Length; j++) s->Name[j] = b[j];
            s->Hud = 12 + i;
            s->Ready = 1;
            s->Kinds = GameScreenRowsNative.KindValue | GameScreenRowsNative.KindNext | GameScreenRowsNative.KindAction;
            s->ValuePlaces = s->ActionPlaces = GameScreenRowsNative.Before | GameScreenRowsNative.After;
            if (names[i] == "AltarUpgrade") s->ActionPlaces = GameScreenRowsNative.After;
            s->MaxRows = 8;
        }
        *count = (uint)names.Length;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetRows(ulong owner, int hud, GameScreenRowsNative.Row* rows, uint count)
    {
        var labels = new string[count];
        var values = new string[count];
        for (var i = 0; i < count; i++)
        {
            labels[i] = Encoding.UTF8.GetString(rows[i].Label, (int)rows[i].LabelLen);
            values[i] = Encoding.UTF8.GetString(rows[i].Value, (int)rows[i].ValueLen) +
                        (rows[i].NextLen > 0 ? ">" + Encoding.UTF8.GetString(rows[i].Next, (int)rows[i].NextLen) : "");
        }
        Sets.Add((owner, hud, labels, values));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TakePresses(ulong owner, GameScreenRowsNative.Press* into, uint capacity, uint* count)
    {
        uint n = 0;
        while (n < capacity && Presses.Count > 0 && Presses.Peek().Owner == owner) into[n++] = Presses.Dequeue().Press;
        *count = n;
        return 0;
    }

    public static GameScreenRowsNative.Table Table() => new()
    {
        Header = new ServiceHeader { Size = (uint)sizeof(GameScreenRowsNative.Table), Version = 1 },
        Prepare = &Prepare,
        SetRows = &SetRows,
        TakePresses = &TakePresses,
    };
}

[Collection("bus")]
public sealed unsafe class GameScreenRowsLifetimeTests
{
    private sealed class FakeBackend(Func<string, bool>? onFeature = null) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) =>
            name.StartsWith(Ui.GameScreenRows.CapabilityPrefix, StringComparison.Ordinal) && (onFeature?.Invoke(name) ?? true);
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
        public ulong OwnerCreate(string id) => 1;
    }

    private static GameScreen On(HudScreen hud, ulong frame) =>
        new(GameUiState.Play, hud, default, 0, null, 0, frame);

    /// <summary>Runs <paramref name="body"/> with the fake table and backend in place, then puts everything back.</summary>
    private static void WithFake(Action body, Func<string, bool>? onFeature = null)
    {
        var tableField = typeof(GameScreenRowsNative).GetField("_t", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousTable = tableField.GetValue(null);
        var previousBackend = Kiln.Backend.Current;
        var table = FakeScreenRows.Table();
        try
        {
            tableField.SetValue(null, Pointer.Box(&table, typeof(GameScreenRowsNative.Table*)));
            Kiln.Backend.Current = new FakeBackend(onFeature);
            FakeScreenRows.Sets.Clear();
            FakeScreenRows.Presses.Clear();
            FakeScreenRows.LastFlags = 0;
            body();
        }
        finally
        {
            Kiln.Backend.Current = previousBackend;
            tableField.SetValue(null, previousTable);
        }
    }

    private static ModContext Mod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    [Fact]
    public void RowsShowOnlyOnTheirScreenInOrderAndLeaveWithTheMod()
    {
        var mod = Mod("rows-life", 41);
        var level = 3;
        WithFake(() =>
        {
            try
            {
                Assert.True(GameScreenRowsRuntime.Set(mod, "radius",
                    new GameScreenRow(HudScreen.FlameAltar, "Radius") { Value = _ => $"{level * 10} m", Next = _ => $"{(level + 1) * 10} m", Order = 2 }).Ok);
                Assert.True(GameScreenRowsRuntime.Set(mod, "bonus",
                    new GameScreenRow(HudScreen.FlameAltar, "Bonus") { Value = _ => "+5%", Order = 1 }).Ok);
                Assert.True(GameScreenRowsRuntime.Set(mod, "hidden",
                    new GameScreenRow(HudScreen.FlameAltar, "Hidden") { Value = _ => "x", When = _ => false }).Ok);
                Assert.True(GameScreenRowsRuntime.Set(mod, "upgrade",
                    new GameScreenRow(HudScreen.AltarUpgrade, "Upgrade only") { Value = _ => "1" }).Ok);
                Assert.Equal("Upgrade only", GameScreenRowsRuntime.Get(mod, "upgrade")!.Label.ToString());  // 33.23: reads back by id
                Assert.Null(GameScreenRowsRuntime.Get(null, "upgrade"));  // another owner's id is its own
                Assert.Null(GameScreenRowsRuntime.Get(mod, "nothing"));

                GameScreenRowsRuntime.Tick(On(HudScreen.InGame, 1));
                Assert.Empty(FakeScreenRows.Sets);  // nothing on a screen without rows
                Assert.Equal(GameScreenRowsNative.Install, FakeScreenRows.LastFlags & GameScreenRowsNative.Install);

                GameScreenRowsRuntime.Tick(On(HudScreen.FlameAltar, 2));
                var set = Assert.Single(FakeScreenRows.Sets);
                Assert.Equal((41ul, 12), (set.Owner, set.Hud));
                Assert.Equal(["Bonus", "Radius"], set.Labels);  // Order, then the order they were set; When false: not shown
                Assert.Equal(["+5%", "30 m>40 m"], set.Values);

                GameScreenRowsRuntime.Tick(On(HudScreen.FlameAltar, 3));
                Assert.Single(FakeScreenRows.Sets);  // unchanged: not pushed again

                level = 4;
                GameScreenRowsRuntime.Tick(On(HudScreen.FlameAltar, 4));
                Assert.Equal(["+5%", "40 m>50 m"], FakeScreenRows.Sets[^1].Values);  // values every frame

                GameScreenRowsRuntime.Tick(On(HudScreen.AltarUpgrade, 5));
                Assert.Contains(FakeScreenRows.Sets, s => s.Hud == 12 && s.Labels.Length == 0);  // the left screen is cleared
                Assert.Contains(FakeScreenRows.Sets, s => s.Hud == 13 && s.Labels.SequenceEqual(["Upgrade only"]));

                Assert.True(GameScreenRowsRuntime.Remove(mod, "upgrade"));
                Assert.Null(GameScreenRowsRuntime.Get(mod, "upgrade"));
                mod.Retire();  // unload: UiEngine.Retire -> RemoveOwnedBy
                Assert.Null(GameScreenRowsRuntime.Get(mod, "radius"));
                FakeScreenRows.Sets.Clear();
                GameScreenRowsRuntime.Tick(On(HudScreen.AltarUpgrade, 6));
                var cleared = Assert.Single(FakeScreenRows.Sets);
                Assert.Equal((41ul, 13, 0), (cleared.Owner, cleared.Hud, cleared.Labels.Length));
            }
            finally
            {
                GameScreenRowsRuntime.RemoveOwnedBy(mod);
                mod.Retire();
                GameScreenRowsRuntime.Tick(On(HudScreen.InGame, 99));
            }
        });
    }

    [Fact]
    public void APressRunsTheRowsActionAsItsMod()
    {
        var mod = Mod("rows-press", 42);
        WithFake(() =>
        {
            try
            {
                ModContext? ranAs = null;
                var pressed = 0;
                Assert.True(GameScreenRowsRuntime.Set(mod, "go", new GameScreenRow(HudScreen.FlameAltar, "Do it")
                {
                    OnPress = s => { pressed++; ranAs = ModContext.CurrentMod; Assert.Equal(HudScreen.FlameAltar, s.Hud); },
                }).Ok);
                GameScreenRowsRuntime.Tick(On(HudScreen.FlameAltar, 1));
                var key = (long)typeof(GameScreenRowsRuntime).GetField("_seq", BindingFlags.NonPublic | BindingFlags.Static)!
                    .GetValue(null)!;  // the row's key in kiln-core: the last row set
                FakeScreenRows.Presses.Enqueue((42, new GameScreenRowsNative.Press { Key = (ulong)key, Hud = 12 }));
                FakeScreenRows.Presses.Enqueue((42, new GameScreenRowsNative.Press { Key = 0xdead, Hud = 12 }));  // not a row: ignored
                GameScreenRowsRuntime.Tick(On(HudScreen.FlameAltar, 2));
                Assert.Equal(1, pressed);
                Assert.Same(mod, ranAs);
                Assert.Empty(FakeScreenRows.Presses);
            }
            finally
            {
                GameScreenRowsRuntime.RemoveOwnedBy(mod);
                mod.Retire();
                GameScreenRowsRuntime.Tick(On(HudScreen.InGame, 99));
            }
        });
    }

    [Fact]
    public void AProviderThatThrowsTakesItsRowOff()
    {
        var mod = Mod("rows-throw", 43);
        WithFake(() =>
        {
            try
            {
                GameScreenRowsRuntime.Set(mod, "bad", new GameScreenRow(HudScreen.FlameAltar, "Bad") { Value = _ => throw new InvalidOperationException("x") });
                GameScreenRowsRuntime.Set(mod, "good", new GameScreenRow(HudScreen.FlameAltar, "Good") { Value = _ => "1" });
                GameScreenRowsRuntime.Tick(On(HudScreen.FlameAltar, 1));
                Assert.Equal(["Good"], Assert.Single(FakeScreenRows.Sets).Labels);
                Assert.False(GameScreenRowsRuntime.Remove(mod, "bad"));  // already off
                Assert.True(GameScreenRowsRuntime.Remove(mod, "good"));
            }
            finally
            {
                GameScreenRowsRuntime.RemoveOwnedBy(mod);
                mod.Retire();
                GameScreenRowsRuntime.Tick(On(HudScreen.InGame, 99));
            }
        });
    }

    [Fact]
    public void AModHasAtMostMaxRowsOfAKindOnAScreen()
    {
        var mod = Mod("rows-cap", 44);
        WithFake(() =>
        {
            try
            {
                for (var i = 0; i < Ui.GameScreenRows.MaxRows; i++)
                    Assert.True(GameScreenRowsRuntime.Set(mod, $"v{i}", new GameScreenRow(HudScreen.FlameAltar, $"V{i}")).Ok);
                var refused = GameScreenRowsRuntime.Set(mod, "v8", new GameScreenRow(HudScreen.FlameAltar, "V8"));
                Assert.False(refused.Ok);
                Assert.Equal("your mod has 8 value rows on the FlameAltar screen already", refused.Reason);
                Assert.True(GameScreenRowsRuntime.Set(mod, "v0", new GameScreenRow(HudScreen.FlameAltar, "V0 again")).Ok);  // replacing
                Assert.True(GameScreenRowsRuntime.Set(mod, "a0", new GameScreenRow(HudScreen.FlameAltar, "A0") { OnPress = _ => { } }).Ok);
                Assert.True(GameScreenRowsRuntime.Set(mod, "u0", new GameScreenRow(HudScreen.AltarUpgrade, "U0")).Ok);
            }
            finally
            {
                GameScreenRowsRuntime.RemoveOwnedBy(mod);
                mod.Retire();
            }
        });
    }

    [Fact]
    public void TheUpgradePageTakesActionRowsAfterItsButtonOnly()
    {
        // A Before row that goes would move the game's Upgrade button into its place for a frame, and a press there spends
        // the player's materials: sigdb offers no Before site on AltarUpgrade, so Support and Set say so.
        var mod = Mod("rows-upgrade", 47);
        WithFake(() =>
        {
            try
            {
                var s = Ui.GameScreenRows.Support(HudScreen.AltarUpgrade);
                Assert.Equal([GameScreenRowPlace.After], s.ActionPlaces);
                Assert.Equal([GameScreenRowPlace.Before, GameScreenRowPlace.After], s.ValuePlaces);
                var before = GameScreenRowsRuntime.Set(mod, "ahead",
                    new GameScreenRow(HudScreen.AltarUpgrade, "Ahead") { OnPress = _ => { }, Place = GameScreenRowPlace.Before });
                Assert.False(before.Ok);
                Assert.Equal("action rows cannot go before the game's on the AltarUpgrade screen", before.Reason);
                Assert.True(GameScreenRowsRuntime.Set(mod, "behind",
                    new GameScreenRow(HudScreen.AltarUpgrade, "Behind") { OnPress = _ => { } }).Ok);
                Assert.True(GameScreenRowsRuntime.Set(mod, "value",
                    new GameScreenRow(HudScreen.AltarUpgrade, "Cost") { Value = _ => "5", Place = GameScreenRowPlace.Before }).Ok);
                Assert.Equal([GameScreenRowPlace.Before, GameScreenRowPlace.After],
                    Ui.GameScreenRows.Support(HudScreen.FlameAltar).ActionPlaces);
            }
            finally
            {
                GameScreenRowsRuntime.RemoveOwnedBy(mod);
                mod.Retire();
            }
        });
    }

    [Fact]
    public void AScreenWhoseRowIsOffRefusesRows()
    {
        var mod = Mod("rows-off", 45);
        WithFake(() =>
        {
            try
            {
                Assert.False(Ui.GameScreenRows.IsAvailable(HudScreen.FlameAltar));
                Assert.True(Ui.GameScreenRows.IsAvailable(HudScreen.AltarUpgrade));
                var r = GameScreenRowsRuntime.Set(mod, "x", new GameScreenRow(HudScreen.FlameAltar, "X"));
                Assert.False(r.Ok);
                Assert.StartsWith("rows cannot show on the game's FlameAltar screen: ui.screen_rows.FlameAltar", r.Reason);
                var unknown = GameScreenRowsRuntime.Set(mod, "y", new GameScreenRow(HudScreen.Map, "Y"));
                Assert.False(unknown.Ok);
                Assert.Contains("no sigdb screen ui.screen_rows.Map", unknown.Reason);
                Assert.Equal([HudScreen.FlameAltar, HudScreen.AltarUpgrade], Ui.GameScreenRows.Screens.Select(s => s.Screen));
            }
            finally
            {
                GameScreenRowsRuntime.RemoveOwnedBy(mod);
                mod.Retire();
            }
        }, onFeature: name => name != "ui.screen_rows.FlameAltar");
    }

    [Fact]
    public void AnUnloadDuringSetCannotLeaveARowBehind()
    {
        var mod = Mod("rows-unload", 46);
        WithFake(() =>
        {
            try
            {
                ModContext.CurrentMod = mod;
                try
                {
                    Assert.Throws<InvalidOperationException>(() =>
                        GameScreenRowsRuntime.Set(mod, "late", new GameScreenRow(HudScreen.FlameAltar, "Late")));
                }
                finally { ModContext.CurrentMod = null; }
                GameScreenRowsRuntime.Tick(On(HudScreen.FlameAltar, 1));
                Assert.Empty(FakeScreenRows.Sets);
            }
            finally
            {
                GameScreenRowsRuntime.RemoveOwnedBy(mod);
                mod.Retire();
            }
        }, onFeature: _ =>
        {
            mod.Retire();  // unload after Set's first alive check, before its cleanup watch is installed
            return true;
        });
    }
}
