// SPDX-License-Identifier: MIT
// EMF mods' keys on the Keys page (EmfKeys.cs, PageKeysModel.cs, PageKeys.cs): the one table of key names against kiln-emf's own
// (native/plugins/emf/include/emf/keys.hpp, read as text), the rows and groups, a key kiln-emf cannot read as a key, the capture's
// refusals (chords, the mouse, the controller), the clash listing with and without "shared", and the change through the
// Settings page's store: setting a key, back to the default, locked rows, a mod that is not loaded. No game.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.EmfKeysTests;

public sealed partial class EmfKeyNameTests
{
    // the virtual-key codes keys.hpp's names stand for (windows.h): written out here, not taken from EmfKeys
    private static readonly Dictionary<string, uint> Vk = new()
    {
        ["SPACE"] = 0x20, ["TAB"] = 0x09, ["RETURN"] = 0x0D, ["BACK"] = 0x08, ["INSERT"] = 0x2D, ["DELETE"] = 0x2E, ["HOME"] = 0x24,
        ["END"] = 0x23, ["PRIOR"] = 0x21, ["NEXT"] = 0x22, ["UP"] = 0x26, ["DOWN"] = 0x28, ["LEFT"] = 0x25, ["RIGHT"] = 0x27,
        ["SHIFT"] = 0x10, ["CONTROL"] = 0x11, ["MENU"] = 0x12, ["CAPITAL"] = 0x14, ["PAUSE"] = 0x13,
        ["NUMPAD0"] = 0x60, ["NUMPAD1"] = 0x61, ["NUMPAD2"] = 0x62, ["NUMPAD3"] = 0x63, ["NUMPAD4"] = 0x64, ["NUMPAD5"] = 0x65,
        ["NUMPAD6"] = 0x66, ["NUMPAD7"] = 0x67, ["NUMPAD8"] = 0x68, ["NUMPAD9"] = 0x69, ["ADD"] = 0x6B, ["SUBTRACT"] = 0x6D,
        ["MULTIPLY"] = 0x6A, ["DIVIDE"] = 0x6F, ["DECIMAL"] = 0x6E,
    };

    [GeneratedRegex(@"\{""(\w+)"",\s*VK_(\w+)\}")]
    private static partial Regex Entry();

    private static string Header([CallerFilePath] string here = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", "native", "plugins", "emf", "include", "emf", "keys.hpp")));

    [Fact]
    public void TheTableIsTheNamesKilnEmfReads()
    {
        var text = Header();
        var start = text.IndexOf("named_keys(size_t* count)", StringComparison.Ordinal);
        var end = text.IndexOf("*count =", start, StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        var native = Entry().Matches(text[start..end]).Select(m => (m.Groups[1].Value, Vk[m.Groups[2].Value])).ToArray();
        Assert.Equal(EmfKeys.Named.Length, native.Length);
        Assert.Equal(native.OrderBy(x => x.Item1, StringComparer.Ordinal), EmfKeys.Named.Select(x => (x.Name, x.Vk)).OrderBy(x => x.Name, StringComparer.Ordinal));
        // the rules of a number and of F1-F24 are the ones the table's code stands for
        Assert.Contains("if (v <= 0x06 || (v >= 0xA0 && v <= 0xA5)) return 0;", text);
        Assert.Contains("v == 0 || v > 0xFE", text);
        Assert.Contains("f < 1 || f > 24", text);
        Assert.Contains("vk = VK_F1 + static_cast<uint32_t>(f) - 1;", text);
    }

    [Fact]
    public void EveryNameReadsAndWritesBack()
    {
        foreach (var (name, vk) in EmfKeys.Named)
        {
            Assert.Equal(new KeyChord(vk, KeyMods.None), EmfKeys.Parse(name));
            Assert.Equal(new KeyChord(vk, KeyMods.None), EmfKeys.Parse(name.ToUpperInvariant()));  // any case
            Assert.Equal(name, EmfKeys.NameOf(vk));
        }
        for (var c = 'A'; c <= 'Z'; c++)
        {
            Assert.Equal(new KeyChord(c, KeyMods.None), EmfKeys.Parse(c.ToString()));
            Assert.Equal(new KeyChord(c, KeyMods.None), EmfKeys.Parse(char.ToLowerInvariant(c).ToString()));
            Assert.Equal(c.ToString(), EmfKeys.NameOf(c));
        }
        for (var c = '0'; c <= '9'; c++) Assert.Equal(c.ToString(), EmfKeys.NameOf(c));
        for (uint f = 1; f <= 24; f++)
        {
            Assert.Equal(new KeyChord(0x70 + f - 1, KeyMods.None), EmfKeys.Parse("F" + f));
            Assert.Equal(new KeyChord(0x70 + f - 1, KeyMods.None), EmfKeys.Parse("f" + f));
            Assert.Equal("F" + f, EmfKeys.NameOf(0x70 + f - 1));
        }
    }

    [Theory]
    [InlineData("0x71", 0x71u)]
    [InlineData("0X71", 0x71u)]
    [InlineData("113", 0x71u)]
    [InlineData("071", 71u)]      // decimal 71: without 0x the number is decimal
    [InlineData("0000000113", 0x71u)]
    [InlineData("0x000000071", 0x71u)]
    [InlineData("0xba", 0xBAu)]
    [InlineData("0xfe", 0xFEu)]
    [InlineData(" G ", (uint)'G')]
    public void ANumberIsAKeyCode(string text, uint vk) => Assert.Equal(new KeyChord(vk, KeyMods.None), EmfKeys.Parse(text));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Escape")]       // Kiln names it, kiln-emf does not
    [InlineData("Semicolon")]
    [InlineData("Ctrl+K")]
    [InlineData("Mouse4")]
    [InlineData("Pad:A")]
    [InlineData("F0")]
    [InlineData("F25")]
    [InlineData("F2x")]
    [InlineData("0x01")]         // the mouse buttons
    [InlineData("06")]           // a digit alone is that digit's key, but "06" is the code 6 (a mouse button)
    [InlineData("0xa0")]         // left and right modifier codes
    [InlineData("0xa5")]
    [InlineData("0xff")]
    [InlineData("0x")]
    [InlineData("0x1g")]
    [InlineData("256")]
    [InlineData("-1")]
    public void TextKilnEmfDoesNotReadIsNoKey(string text) => Assert.Null(EmfKeys.Parse(text));

    [Fact]
    public void AKeyWithoutANameIsWrittenAsItsNumberAndWhatCannotBeHeldIsNone()
    {
        Assert.Equal("0x1b", EmfKeys.NameOf(0x1B));  // Escape
        Assert.Equal("0xba", EmfKeys.NameOf(0xBA));
        Assert.Equal("0xdf", EmfKeys.NameOf(0xDF));
        Assert.Equal(new KeyChord(0x1B, KeyMods.None), EmfKeys.Parse(EmfKeys.NameOf(0x1B)));
        // a mouse input, a left or right modifier, a controller button, a wheel, nothing, past 0xFE
        foreach (var vk in new uint[] { 0, 1, 2, 4, 5, 6, 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0xFF, 0x100, MouseKeys.WheelUp, PadKeys.A, PadKeys.LB })
            Assert.Null(EmfKeys.NameOf(vk));
        // a chord with a modifier or a pad chord is no key of a setting
        Assert.Null(EmfKeys.NameOf(KeyChord.Parse("Ctrl+K")));
        Assert.Null(EmfKeys.NameOf(KeyChord.Parse("Pad:A")));
        Assert.Equal("K", EmfKeys.NameOf(KeyChord.Parse("K")));
    }

    [Fact]
    public void EveryKeyNumberItWritesReadsBack()
    {
        for (uint vk = 0; vk <= 0x1FF; vk++)
            if (EmfKeys.NameOf(vk) is { } name) Assert.Equal(new KeyChord(vk, KeyMods.None), EmfKeys.Parse(name));
            else Assert.True(vk is <= 0x06 or (>= 0xA0 and <= 0xA5) or > 0xFE, $"0x{vk:x2} has no name");
    }
}

[Collection(UiSerial.Name)]
public sealed class EmfKeyModelTests
{
    private static EmfKeyRow Row(string mod, string key, string value, string def = "F3", bool shared = false, string? locked = null, string? error = null,
        string? label = null, string? name = null) =>
        new(mod, name ?? "Mod " + mod, key, label ?? "Toggle " + key, value, def, shared, locked, error);

    private static IReadOnlyList<KeyGroup> Build(IEnumerable<EmfKeyRow> emf, params (string Id, string Description, string Category, KeyChord Key, KeyChord Default, bool Enabled)[] rows) =>
        KeysModel.Build(rows, KeyChord.Parse("Insert"), "Kiln", "Open Kiln menu", emf);

    [Fact]
    public void EachKeybindSettingIsARowInAGroupNamedAfterItsMod()
    {
        var g = Build([Row("zeta", "toggle", "F4"), Row("alpha", "one", "G", "H"), Row("alpha", "two", "J", "J")]);
        Assert.Equal(["Kiln", "Mod alpha", "Mod zeta"], g.Select(x => x.Name));
        Assert.Equal(["emf/alpha/one", "emf/alpha/two"], g[1].Actions.Select(a => a.Id));
        var one = g[1].Actions[0];
        Assert.Equal(("Toggle one", "Mod alpha", false, true), (one.Name, one.Group, one.Menu, one.Enabled));
        Assert.Equal(KeyChord.Parse("G"), one.Key);
        Assert.Equal(KeyChord.Parse("H"), one.Default);
        Assert.Equal("one", one.Emf!.Key);
        Assert.Null(one.Window);
    }

    [Fact]
    public void EmfPunctuationNamesAndClashesFollowTheVirtualKeyOnTheCurrentLayout()
    {
        var previous = KeyLayout.Map;
        try
        {
            KeyLayout.Map = (key, kind) => (key, kind) switch
            {
                (0x1A, KeyLayout.VscToVkEx) => 0xBA, // LeftBracket place
                (0x27, KeyLayout.VscToVkEx) => 0xDB, // Semicolon place
                (0xBA, KeyLayout.VkToChar) => 'Ü',
                (0xDB, KeyLayout.VkToChar) => 'Ö',
                _ => 0,
            };
            var row = Row("a", "open", "0xba");
            Assert.Equal("Ü", row.Face);
            var same = KeyChord.Parse("LeftBracket");
            var other = KeyChord.Parse("Semicolon");
            var groups = Build([row], ("same", "Same", "Kiln", same, same, true), ("other", "Other", "Kiln", other, other, true));
            var clashes = KeysModel.Clashes(groups);
            var actions = groups.SelectMany(g => g.Actions).ToDictionary(a => a.Id);
            Assert.Equal("same", Assert.Single(KeysModel.SharedWith(actions[row.Id], clashes)).Id);
            Assert.Equal(row.Id, Assert.Single(KeysModel.SharedWith(actions["same"], clashes)).Id);
            Assert.Empty(KeysModel.SharedWith(actions["other"], clashes));
        }
        finally { KeyLayout.Map = previous; }
    }

    [Fact]
    public void ManagedBindingIdsCannotShadowAnEmfRowOrItsClash()
    {
        var row = Row("a", "open", "G");
        var chord = KeyChord.Parse("G");
        var groups = Build([row], (row.Id, "Other", "Kiln", chord, chord, true));
        var all = groups.SelectMany(g => g.Actions);
        var emf = Assert.Single(all, a => a.Emf != null);
        Assert.NotEqual(row.Id, emf.Id);
        Assert.Equal(row.Id, Assert.Single(KeysModel.SharedWith(emf, KeysModel.Clashes(groups))).Id);
    }

    [Fact]
    public void LockedChangedRowsCannotOfferAnOwnerReset()
    {
        var group = Build([Row("locked", "one", "G", "J", locked: "locked")])[1];
        Assert.True(group.Actions[0].Changed);
        Assert.False(group.CanReset);
    }

    [Fact]
    public void AModsKeysJoinTheGroupOfItsBindingsWhenTheNamesAreTheSame()
    {
        var g = Build([Row("alpha", "one", "G", name: "Hearth")], ("hearth.ledger", "Open ledger", "Hearth", KeyChord.Parse("F6"), KeyChord.Parse("F6"), true));
        var hearth = Assert.Single(g, x => x.Name == "Hearth");
        Assert.Equal(["hearth.ledger", "emf/alpha/one"], hearth.Actions.Select(a => a.Id));  // the bindings first
        Assert.Null(hearth.Actions[0].Emf);
        Assert.NotNull(hearth.Actions[1].Emf);
    }

    [Fact]
    public void AnEmfRowIsKeyboardOnlyAndTheControllerColumnTakesNothing()
    {
        var a = Build([Row("alpha", "one", "G")])[1].Actions[0];
        Assert.True(a.Accepts(KeyDevice.Keyboard));
        Assert.False(a.Accepts(KeyDevice.Controller));
        Assert.Equal(KeyChord.Parse("G"), a.On(KeyDevice.Keyboard));
        Assert.True(a.On(KeyDevice.Controller).IsNone);
        // locked: no column takes a capture (the key still shows)
        var locked = Build([Row("alpha", "one", "G", locked: "why")])[1].Actions[0];
        Assert.False(locked.Accepts(KeyDevice.Keyboard));
        Assert.Equal(KeyChord.Parse("G"), locked.On(KeyDevice.Keyboard));
        // the rows of KeyBinding keep what they had
        Assert.True(new KeyAction("x", "x", "g", KeyChord.None, KeyChord.None, false, true).Accepts(KeyDevice.Controller));
    }

    [Fact]
    public void ChangedComparesTheKeyWithTheSchemasDefaultAnyWayItIsWritten()
    {
        Assert.False(Build([Row("a", "k", "F3", "F3")])[1].Actions[0].Changed);
        Assert.False(Build([Row("a", "k", "f3", "F3")])[1].Actions[0].Changed);      // case
        Assert.False(Build([Row("a", "k", "0x72", "F3")])[1].Actions[0].Changed);    // the same key by its number
        Assert.True(Build([Row("a", "k", "G", "F3")])[1].Actions[0].Changed);
        Assert.False(Build([Row("a", "k", "weird", "weird")])[1].Actions[0].Changed);  // no keys: the text
        Assert.True(Build([Row("a", "k", "weird", "F3")])[1].Actions[0].Changed);
        Assert.True(Build([Row("a", "k", "F3", "weird")])[1].Actions[0].Changed);
        Assert.True(Build([Row("a", "k", "G", "F3")])[1].CanReset);
    }

    [Fact]
    public void ATextThatIsNoKeyShowsAsItIsAndNeverClashes()
    {
        var g = Build([Row("a", "k", "Escape", "F3"), Row("b", "k", "Escape", "F3")]);
        var a = g[1].Actions[0];
        Assert.True(a.Key.IsNone);
        Assert.Equal("Escape", a.Emf!.Face);
        Assert.Null(a.Emf.Chord);
        Assert.Equal("Escape", a.Emf.Value);
        Assert.Empty(KeysModel.Clashes(g));
        // a key it does read shows as Kiln writes it
        Assert.Equal("Numpad7", Build([Row("a", "k", "numpad7")])[1].Actions[0].Emf!.Face);
        Assert.Equal("F2", Build([Row("a", "k", "0x71")])[1].Actions[0].Emf!.Face);
    }

    [Fact]
    public void EmfKeysClashWithBindingsAndWithEachOtherOnTheSamePlainKey()
    {
        var f6 = KeyChord.Parse("F6");
        var g = Build([Row("a", "k", "F6"), Row("b", "k", "f6"), Row("c", "k", "G")], ("hearth.ledger", "Open ledger", "Hearth", f6, f6, true));
        var clashes = KeysModel.Clashes(g);
        Assert.Equal([f6], clashes.Keys);
        Assert.Equal(["emf/a/k", "emf/b/k", "hearth.ledger"], clashes[f6].Select(a => a.Id).Order(StringComparer.Ordinal));
        var a = g.SelectMany(x => x.Actions).Single(x => x.Id == "emf/a/k");
        Assert.Equal(["emf/b/k", "hearth.ledger"], KeysModel.SharedWith(a, clashes).Select(x => x.Id).Order(StringComparer.Ordinal));
        Assert.Empty(KeysModel.SharedWith(g.SelectMany(x => x.Actions).Single(x => x.Id == "emf/c/k"), clashes));
        // a binding with a modifier is another chord: no clash with the plain key
        var ctrl = KeyChord.Parse("Ctrl+G");
        Assert.Empty(KeysModel.Clashes(Build([Row("c", "k", "G")], ("x.y", "X", "Hearth", ctrl, ctrl, true))));
        // a binding switched off never does
        Assert.Empty(KeysModel.Clashes(Build([Row("a", "k", "F6")], ("x.y", "X", "Hearth", f6, f6, false))));
    }

    [Fact]
    public void ASharedKeyNeverClashesAndIsNeverListedAsSomeoneElsesClash()
    {
        var f6 = KeyChord.Parse("F6");
        var g = Build([Row("a", "k", "F6", shared: true), Row("b", "k", "F6"), Row("c", "k", "F6", shared: true)], ("hearth.ledger", "Open ledger", "Hearth", f6, f6, true));
        var clashes = KeysModel.Clashes(g);
        Assert.Equal(["emf/b/k", "hearth.ledger"], clashes[f6].Select(a => a.Id).Order(StringComparer.Ordinal));  // b and the binding, not a or c
        var all = g.SelectMany(x => x.Actions).ToDictionary(x => x.Id);
        Assert.Empty(KeysModel.SharedWith(all["emf/a/k"], clashes));
        Assert.Empty(KeysModel.SharedWith(all["emf/c/k"], clashes));
        Assert.Equal(["hearth.ledger"], KeysModel.SharedWith(all["emf/b/k"], clashes).Select(x => x.Id));
        Assert.DoesNotContain(KeysModel.SharedWith(all["hearth.ledger"], clashes), x => x.Emf is { Shared: true });
        // two shared keys on one key: no clash at all
        Assert.Empty(KeysModel.Clashes(Build([Row("a", "k", "F6", shared: true), Row("b", "k", "F6", shared: true)])));
    }

    [Fact]
    public void TheSharedWithLineNamesAnEmfModLikeAnyOwnerAndASharedKeyHasNone()
    {
        var f6 = KeyChord.Parse("F6");
        var g = Build([Row("a", "k", "F6", label: "Toggle a"), Row("b", "k", "F6", shared: true, label: "Toggle b")], ("hearth.ledger", "Open ledger", "Hearth", f6, f6, true));
        var clashes = KeysModel.Clashes(g);
        var all = g.SelectMany(x => x.Actions).ToDictionary(x => x.Id);
        // the EMF row is told about the binding, and the binding about the EMF mod (its name is the group)
        Assert.Equal("Shared with Hearth: Open ledger", KeysModel.SharedLine(KeysModel.SharedWith(all["emf/a/k"], clashes)));
        Assert.Equal("Shared with Mod a: Toggle a", KeysModel.SharedLine(KeysModel.SharedWith(all["hearth.ledger"], clashes)));
        // a shared EMF key says nothing and is not named by the others
        Assert.Equal("", KeysModel.SharedLine(KeysModel.SharedWith(all["emf/b/k"], clashes)));
        Assert.DoesNotContain("Mod b", KeysModel.SharedLine(KeysModel.SharedWith(all["hearth.ledger"], clashes)));
        // with two other actions the line is main's "(+1 more)" form
        var g3 = Build([Row("a", "k", "F6", label: "Toggle a"), Row("c", "k", "F6", label: "Toggle c")], ("hearth.ledger", "Open ledger", "Hearth", f6, f6, true));
        var all3 = g3.SelectMany(x => x.Actions).ToDictionary(x => x.Id);
        Assert.EndsWith("(+1 more)", KeysModel.SharedLine(KeysModel.SharedWith(all3["hearth.ledger"], KeysModel.Clashes(g3))));
    }

    [Fact]
    public void TheCaptureOfAnEmfKeyTakesOnePlainKeyboardKeyAndRefusesTheRest()
    {
        var c = new KeyCapture();
        c.Arm("emf/a/k", KeyDevice.Keyboard, single: true);
        // a plain key: bound as the key the layout sent (no place for a punctuation key: GetAsyncKeyState reads that code)
        Assert.Equal(CaptureStep.Bind, c.Take(0xDF, 0x29, KeyMods.None, out var chord));
        Assert.Equal(new KeyChord(0xDF, KeyMods.None), chord);
        Assert.False(c.Armed);

        string[] refusals = [];
        foreach (var (vk, mods, why) in new (uint, KeyMods, string)[]
                 {
                     ('K', KeyMods.Ctrl, "keyspage.refused.emf_chord"), ('K', KeyMods.Shift | KeyMods.Alt, "keyspage.refused.emf_chord"),
                     (MouseKeys.Middle, KeyMods.None, "keyspage.refused.emf_input"), (MouseKeys.Mouse4, KeyMods.None, "keyspage.refused.emf_input"),
                     (PadKeys.A, KeyMods.None, "keyspage.refused.emf_input"), (PadKeys.LB, KeyMods.None, "keyspage.refused.emf_input"),
                     (0xA0, KeyMods.None, "keyspage.refused.emf_key"),
                 })
        {
            c.Arm("emf/a/k", KeyDevice.Keyboard, single: true);
            Assert.Equal(CaptureStep.Refused, c.Take(vk, 0, mods, out chord));
            Assert.True(chord.IsNone);
            Assert.True(c.Armed);  // it keeps waiting
            Assert.Equal(why, c.Refusal);
            refusals = [.. refusals, why];
        }
        Assert.Equal(7, refusals.Length);
        // the wheel scrolls the page; Escape and the pad's B cancel
        c.Arm("emf/a/k", KeyDevice.Keyboard, single: true);
        Assert.Equal(CaptureStep.Pass, c.Take(MouseKeys.WheelUp, 0, KeyMods.None, out _));
        Assert.True(c.Armed);
        Assert.Equal(CaptureStep.Cancel, c.Take(0x1B, 0, KeyMods.None, out _));
        c.Arm("emf/a/k", KeyDevice.Keyboard, single: true);
        Assert.Equal(CaptureStep.Cancel, c.Take(PadKeys.B, 0, KeyMods.None, out _));
        // a binding's capture is what it was
        c.Arm("x", KeyDevice.Keyboard);
        Assert.Equal(CaptureStep.Bind, c.Take('K', 0, KeyMods.Ctrl, out chord));
        Assert.Equal("Ctrl+K", chord.ToString());
    }

    [Fact]
    public void TheRefusalsAreTextsOfEveryLanguageAndTheSettingsHintPointsToTheKeysPage()
    {
        var dir = Path.Combine(RepoRoot(), "runtime", "locales");
        var files = Directory.GetFiles(dir, "*.json");
        Assert.Equal(11, files.Length);
        var en = Flat(Path.Combine(dir, "en.json"));
        string[] keys = ["keyspage.keyboard_only", "keyspage.refused.emf_input", "keyspage.refused.emf_chord", "keyspage.refused.emf_key", "keyspage.info.emf_line", "emf.settings.hint_key"];
        foreach (var f in files)
        {
            var t = Flat(f);
            foreach (var k in keys)
            {
                Assert.True(t.TryGetValue(k, out var v) && v.Trim().Length > 0, $"{Path.GetFileName(f)} has no {k}");
                if (Path.GetFileName(f) != "en.json") Assert.True(v != en[k], $"{Path.GetFileName(f)}: {k} is English");
                foreach (var ph in new[] { "{owner}", "{default}" }) Assert.Equal(en[k].Contains(ph), v.Contains(ph));
            }
        }
    }

    private static Dictionary<string, string> Flat(string file)
    {
        var r = new Dictionary<string, string>(StringComparer.Ordinal);
        void Walk(System.Text.Json.JsonElement e, string path)
        {
            if (e.ValueKind == System.Text.Json.JsonValueKind.Object)
                foreach (var p in e.EnumerateObject()) Walk(p.Value, path.Length == 0 ? p.Name : path + "." + p.Name);
            else if (e.ValueKind == System.Text.Json.JsonValueKind.String) r[path] = e.GetString()!;
        }
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
        Walk(doc.RootElement, "");
        return r;
    }

    private static string RepoRoot([CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("no repository above " + source);
    }
}

// the rows from the store the Settings page uses, and the change they make
[Collection(UiSerial.Name)]
public sealed class EmfKeyRowsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-emf-keys-" + Guid.NewGuid().ToString("N"));
    private readonly IKilnBackend _previous = Backend.Current;
    private long _now = 1000;
    private bool _hosting = true;
    private readonly Recorder _sent = new();

    private string Config => Path.Combine(_root, "config");
    private string Game => Path.Combine(_root, "game");
    private string Folder(string id) => Path.Combine(_root, "mods", id);

    private sealed class Recorder : IEmfSettingsChannel
    {
        public readonly List<string> Lines = [];
        public bool Fail;

        public bool Submit(string mod, string key, string value, out string why)
        {
            why = Fail ? "disk full" : "";
            if (Fail) return false;
            Lines.Add($"{mod} {key} {value}");
            return true;
        }
    }

    private static string Entry(string key, string def, string? extra = null, string type = "keybind") =>
        $$"""{ "path": "ID.{{key}}", "type": "string", "comment": "{{key}}", "requiresRestart": false, "emfType": "{{type}}", "label": "{{key}} key", "default": "{{def}}"{{extra}}, "group": "Keys" }""";

    private static string Schema(string id, string name, params string[] entries) =>
        $$"""
        { "format": 1, "source": "emf", "file": "emf/{{id}}.ini", "valueFormat": "ini", "id": "{{id}}", "mod": "{{id}}", "name": "{{name}}",
          "entries": [ { "path": "{{id}}.enabled", "type": "bool", "default": true, "emfType": "bool" }, {{string.Join(", ", entries.Select(e => e.Replace("ID.", id + ".")))}} ] }
        """;

    private void Install(string id, string name, string ini, params string[] entries)
    {
        Directory.CreateDirectory(Path.Combine(Config, ".schema", "emf"));
        Directory.CreateDirectory(Path.Combine(Config, "emf"));
        Directory.CreateDirectory(Folder(id));
        File.WriteAllText(Path.Combine(Config, ".schema", "emf", id + ".json"), Schema(id, name, entries));
        File.WriteAllText(Path.Combine(Config, "emf", id + ".ini"), ini);
        _mods.Add(new EmfSettingsStore.ModRef(id, name, Config, Folder(id)));
    }

    private readonly List<EmfSettingsStore.ModRef> _mods = [];

    private void Load()
    {
        foreach (var m in _mods) EmfSettingsStore.Read(m);
    }

    public EmfKeyRowsTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        Directory.CreateDirectory(Game);
        EmfSettingsStore.ResetForTests();
        EmfSettingsStore.Mods = () => _mods.ToArray();
        EmfSettingsStore.GameDir = () => Game;
        EmfSettingsStore.Hosting = () => _hosting;
        EmfSettingsStore.Clock = () => _now;
        EmfSettingsStore.SubmitInline = true;
        EmfSettingsStore.Channel = _sent;
    }

    public void Dispose()
    {
        UiEngine.ResetCaptureForTests();
        EmfSettingsStore.ResetForTests();
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private IReadOnlyList<EmfKeyRow> Rows()
    {
        Load();
        return EmfKeyRows.Collect();
    }

    private EmfKeyRow RowOf(string mod, string key) => Rows().Single(r => r.ModId == mod && r.Key == key);

    [Fact]
    public void EveryKeybindSettingOfEveryLoadedModIsARowWithTheNameTheSettingsPageUses()
    {
        Install("kill_counter", "Kill Counter", "[kill_counter]\nhotkey=G\n", Entry("hotkey", "F3"), Entry("title", "Kills", type: "text"), Entry("pulse", "H", ", \"shared\": true"));
        Install("ledger", "Ledger", "", Entry("open", "L"));
        Install("quiet", "Quiet", "", Entry("size", "1", type: "int"));
        var rows = Rows();
        Assert.Equal(["kill_counter/hotkey", "kill_counter/pulse", "ledger/open"], rows.Select(r => r.ModId + "/" + r.Key));  // no text, none of a mod with no key
        var hot = rows[0];
        Assert.Equal(("Kill Counter", "hotkey key", "G", "F3", false, "emf/kill_counter/hotkey"), (hot.ModName, hot.Label, hot.Value, hot.Default, hot.Shared, hot.Id));
        Assert.Equal(("Ledger", "L", "L"), (rows[2].ModName, rows[2].Value, rows[2].Default));  // no ini value: the default
        Assert.Equal(EmfSettingsStore.Get("kill_counter")!.Name, hot.ModName);
        var groups = KeysModel.Build(Array.Empty<KeyBinding>(), KeyChord.Parse("Insert"), "Kiln", "Menu", rows);
        Assert.Equal(["Kiln", "Kill Counter", "Ledger"], groups.Select(g => g.Name));
    }

    [Fact]
    public void AModThatIsNotLoadedHasNoRows()
    {
        Install("kill_counter", "Kill Counter", "", Entry("hotkey", "F3"));
        Assert.Single(Rows());
        _mods.Clear();  // the catalog lists the loaded mods only
        Assert.Empty(EmfKeyRows.Collect());
    }

    [Fact]
    public void SharedComesFromTheSchemaThenFromTheModsManifestForASchemaWithoutIt()
    {
        Install("kill_counter", "Kill Counter", "", Entry("hotkey", "F3"), Entry("pulse", "H", ", \"shared\": true"), Entry("other", "J"));
        Assert.Equal([false, true, false], Rows().Select(r => r.Shared));
        // an older kiln-emf wrote no field: mod.json's settings say
        File.WriteAllText(Path.Combine(Folder("kill_counter"), "mod.json"),
            """{ "id": "kill_counter", "settings": [ { "key": "hotkey", "type": "key", "default": "F3", "shared": true }, { "key": "other", "type": "keybind", "shared": false }, { "key": "pulse", "type": "text", "shared": true } ] }""");
        _mods.Clear();
        _mods.Add(new EmfSettingsStore.ModRef("kill_counter", "Kill Counter", Config, Folder("kill_counter")));
        EmfSettingsStore.ResetForTests();
        EmfSettingsStore.Mods = () => _mods.ToArray();
        EmfSettingsStore.Clock = () => _now;
        Assert.Equal([true, true, false], Rows().Select(r => r.Shared));  // hotkey by mod.json, pulse by the schema, other not
        // a folder the catalog does not know, an odd or missing manifest: not shared
        Assert.Empty(EmfKeys.SharedInManifest(null));
        Assert.Empty(EmfKeys.SharedInManifest(Path.Combine(_root, "nowhere")));
        File.WriteAllText(Path.Combine(Folder("kill_counter"), "mod.json"), "{ not json");
        Assert.Empty(EmfKeys.SharedInManifest(Folder("kill_counter")));
    }

    [Fact]
    public void SettingAKeySendsTheSettingsCommandAndTheRowShowsItAtOnce()
    {
        Install("kill_counter", "Kill Counter", "[kill_counter]\nhotkey=G\n", Entry("hotkey", "F3"));
        var row = RowOf("kill_counter", "hotkey");
        Assert.True(EmfKeyRows.Set(row, "K", out var why));
        Assert.Equal("", why);
        Assert.Equal(["kill_counter hotkey K"], _sent.Lines);
        Assert.Equal("K", RowOf("kill_counter", "hotkey").Value);  // pending: the ini still says G
        _now += EmfSettingsStore.PendingMs + 1;
        Assert.Equal("G", RowOf("kill_counter", "hotkey").Value);  // never taken: back to the ini's
        // the ini has it (kiln-emf wrote it): it stays
        File.WriteAllText(Path.Combine(Config, "emf", "kill_counter.ini"), "[kill_counter]\nhotkey=K\n");
        _now += 10;
        Assert.Equal("K", RowOf("kill_counter", "hotkey").Value);
    }

    [Fact]
    public void ResetSendsTheDefaultTheWayItIsWrittenAndAChangeComparesWithIt()
    {
        Install("kill_counter", "Kill Counter", "[kill_counter]\nhotkey=G\nother=x\n", Entry("hotkey", "f3"), Entry("other", "0x72"));
        var row = RowOf("kill_counter", "hotkey");
        Assert.True(row.Changed);
        Assert.True(EmfKeyRows.Reset(row, out _));
        Assert.Equal(["kill_counter hotkey F3"], _sent.Lines);  // "f3" as the key's name
        Assert.True(EmfKeyRows.Reset(RowOf("kill_counter", "other"), out _));
        Assert.Equal("kill_counter other F3", _sent.Lines[1]);  // the default 0x72 is F3
        // a default that is no key kiln-emf reads goes as it is written
        Install("odd", "Odd", "", Entry("k", "Escape"));
        Assert.True(EmfKeyRows.Reset(RowOf("odd", "k"), out _));
        Assert.Equal("odd k Escape", _sent.Lines[2]);
    }

    [Fact]
    public void WhereNoServerWorldStepsTheRowsAreLockedWithTheSettingsPagesReason()
    {
        Install("kill_counter", "Kill Counter", "[kill_counter]\nhotkey=G\n", Entry("hotkey", "F3"));
        _hosting = false;  // the main menu, loading, or a guest in someone else's world
        var row = RowOf("kill_counter", "hotkey");
        var reason = KilnText.T("emf.settings.locked");
        Assert.Equal(reason, row.Locked);
        var action = KeysModel.Build(Array.Empty<KeyBinding>(), KeyChord.Parse("Insert"), "Kiln", "Menu", [row])[1].Actions[0];
        Assert.False(action.Accepts(KeyDevice.Keyboard));
        Assert.False(EmfKeyRows.Set(row, "K", out var why));
        Assert.Equal(KilnText.T("emf.settings.not_changed", ("why", reason)), why);
        Assert.False(EmfKeyRows.Reset(row, out _));
        Assert.Empty(_sent.Lines);
        Assert.Equal(KilnText.T("emf.settings.not_changed", ("why", reason)), RowOf("kill_counter", "hotkey").Error);
        _hosting = true;
        Assert.Null(RowOf("kill_counter", "hotkey").Locked);
    }

    [Fact]
    public void ASendThatFailsTakesTheKeyOffAgainAndTheRowSaysWhy()
    {
        Install("kill_counter", "Kill Counter", "[kill_counter]\nhotkey=G\n", Entry("hotkey", "F3"));
        _sent.Fail = true;
        var row = RowOf("kill_counter", "hotkey");
        Assert.True(EmfKeyRows.Set(row, "K", out _));  // checked and accepted; the send is what failed
        var after = RowOf("kill_counter", "hotkey");
        Assert.Equal("G", after.Value);
        Assert.Equal(KilnText.T("emf.settings.not_changed", ("why", "disk full")), after.Error);
        _sent.Fail = false;
        Assert.True(EmfKeyRows.Set(after, "K", out _));
        Assert.Null(RowOf("kill_counter", "hotkey").Error);
    }

    [Fact]
    public void AModThatWentWhileTheRowWasShownRefusesTheChange()
    {
        Install("kill_counter", "Kill Counter", "", Entry("hotkey", "F3"));
        var row = RowOf("kill_counter", "hotkey");
        _mods.Clear();
        Assert.False(EmfKeyRows.Set(row, "K", out var why));
        Assert.NotEqual("", why);
        Assert.Empty(_sent.Lines);
    }

    // ---- the page: a press in the capture ends in the setting's command ----

    private static UiNative.Key Key(uint vk, uint scan, bool down = true) =>
        new() { Size = 20, Vk = vk, Scan = scan, Down = down ? (byte)1 : (byte)0, Captured = 1 };

    [Fact]
    public void ThePageBindsAnEmfKeyThroughTheSettingsChannelAndNeverTouchesKeybindsJson()
    {
        Install("kill_counter", "Kill Counter", "[kill_counter]\nhotkey=G\n", Entry("hotkey", "F3"));
        Load();  // the store's worker has read the files
        var page = new PageKeys();
        var action = page.Action("emf/kill_counter/hotkey")!;
        Assert.Equal("Kill Counter", action.Group);
        Assert.True(action.Accepts(KeyDevice.Keyboard));
        var before = KeyBindings.All.Count;
        FakeUiTable.MenuOpen = true;
        try
        {
            page.StartCapture(action, KeyDevice.Keyboard);
            Assert.True(page.Capture.Armed);
            UiEngine.Key(Key(MouseKeys.WheelUp, 0));  // the wheel scrolls: still waiting
            Assert.True(page.Capture.Armed);
            UiEngine.Key(Key(0x4B, 0x25));  // K
            Assert.False(page.Capture.Armed);
            Assert.Empty(_sent.Lines);  // asked first
            page.Answer(true);
        }
        finally { UiEngine.ResetCaptureForTests(); FakeUiTable.MenuOpen = false; }
        Assert.Equal(["kill_counter hotkey K"], _sent.Lines);
        Assert.Equal(before, KeyBindings.All.Count);
        Assert.Equal(KeyChord.Parse("K"), page.Action("emf/kill_counter/hotkey")!.Key);  // pending, shown at once
        Assert.True(page.Action("emf/kill_counter/hotkey")!.Changed);
    }

    [Fact]
    public void AReloadedKeyDefinitionRejectsThePreviousCaptureAndDefault()
    {
        Install("ledger", "Ledger", "", Entry("open", "H"));
        var original = RowOf("ledger", "open");
        var page = new PageKeys();
        page.StartCapture(page.Action(original.Id)!, KeyDevice.Keyboard);
        File.WriteAllText(Path.Combine(Config, ".schema", "emf", "ledger.json"), Schema("ledger", "Ledger", Entry("open", "F12")));
        Load();
        page.RefreshForTests();
        page.Tick(new ShellPageContext(new ShellNav()));
        Assert.False(page.Capture.Armed);
        Assert.False(EmfKeyRows.Reset(original, out _));
        Assert.Empty(_sent.Lines);
        Assert.True(EmfKeyRows.Reset(RowOf("ledger", "open"), out _));
        Assert.Equal(["ledger open F12"], _sent.Lines);
    }

    [Fact]
    public void DisambiguatedEmfRowsStillBindViaSettings()
    {
        Install("ledger", "Ledger", "", Entry("open", "G"));
        var row = RowOf("ledger", "open");
        var key = KeyChord.Parse("J");
        var groups = KeysModel.Build([(row.Id, "Managed", "Other", key, key, true)], KeyBindings.MenuDefault, "Kiln", "Menu", [row]);
        var action = Assert.Single(groups.SelectMany(g => g.Actions), a => a.Emf != null);
        Assert.NotEqual(row.Id, action.Id);
        var page = new PageKeys();
        FakeUiTable.MenuOpen = true;
        try
        {
            page.StartCapture(action, KeyDevice.Keyboard);
            UiEngine.Key(Key('K', 0x25));
            page.Answer(true);
        }
        finally { FakeUiTable.MenuOpen = false; }
        Assert.Equal(["ledger open K"], _sent.Lines);
    }

    [Fact]
    public void ThePageRefusesAMouseButtonAndKeepsWaiting()
    {
        Install("kill_counter", "Kill Counter", "[kill_counter]\nhotkey=G\n", Entry("hotkey", "F3"));
        Load();  // the store's worker has read the files
        var page = new PageKeys();
        var action = page.Action("emf/kill_counter/hotkey")!;
        FakeUiTable.MenuOpen = true;
        try
        {
            page.StartCapture(action, KeyDevice.Keyboard);
            UiEngine.Key(Key(MouseKeys.Mouse4, 0));
            Assert.True(page.Capture.Armed);
            Assert.Equal("keyspage.refused.emf_input", page.Capture.Refusal);
            UiEngine.Key(Key(PadKeys.A, 0));
            Assert.True(page.Capture.Armed);
            Assert.Equal("keyspage.refused.emf_input", page.Capture.Refusal);
            UiEngine.Key(Key(0x1B, 0x01));  // Escape cancels
            Assert.False(page.Capture.Armed);
        }
        finally { UiEngine.ResetCaptureForTests(); FakeUiTable.MenuOpen = false; }
        Assert.Empty(_sent.Lines);
    }

    [Fact]
    public void TheControllerColumnOfAnEmfRowCannotBeCapturedInto()
    {
        Install("kill_counter", "Kill Counter", "", Entry("hotkey", "F3"));
        Load();  // the store's worker has read the files
        var page = new PageKeys();
        page.StartCapture(page.Action("emf/kill_counter/hotkey")!, KeyDevice.Controller);
        Assert.False(page.Capture.Armed);
    }

    [Fact]
    public void ARowThatGoesLockedEndsAListeningCapture()
    {
        Install("kill_counter", "Kill Counter", "", Entry("hotkey", "F3"));
        Load();  // the store's worker has read the files
        var page = new PageKeys();
        FakeUiTable.MenuOpen = true;
        try
        {
            page.StartCapture(page.Action("emf/kill_counter/hotkey")!, KeyDevice.Keyboard);
            Assert.True(page.Capture.Armed);
            _hosting = false;
            page.RefreshForTests();
            page.Tick(new ShellPageContext(new ShellNav()));
            Assert.False(page.Capture.Armed);
        }
        finally { UiEngine.ResetCaptureForTests(); FakeUiTable.MenuOpen = false; }
    }
}
