// SPDX-License-Identifier: MIT
// Reader-local labels use the Keys page's display text; the RichLine delivery body is not rewritten.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.ChatKeyLabelsTests;

[Collection(UiSerial.Name)]
public sealed unsafe class ChatKeyLabelsTests : IDisposable
{
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly string _root = KilnPaths.Root;
    private readonly string? _config = (string?)typeof(KilnPaths).GetField("_config", Static)!.GetValue(null);
    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "kiln-chat-keys-" + Guid.NewGuid().ToString("N"));
    private readonly Func<uint, uint, uint>? _layout = KeyLayout.Map;
    private readonly Func<long> _stamp = KeyLayout.Stamp;
    private readonly object? _saved = typeof(KeyBindings).GetField("_saved", Static)!.GetValue(null);
    private readonly object? _savedPadKeys = typeof(KeyBindings).GetField("_savedPad", Static)!.GetValue(null);
    private readonly object? _loaded = typeof(KeyBindings).GetField("_loaded", Static)!.GetValue(null);
    private readonly object? _loadedPath = typeof(KeyBindings).GetField("_loadedPath", Static)?.GetValue(null);
    private readonly Dictionary<KeyBinding, KeySlots> _keys = KeyBindings.All.ToDictionary(b => b, b => b.Keys);
    private readonly List<KeyBinding> _bindings = [];
    private static readonly List<byte[]> Bodies = [];
    private static bool _failSlot;

    public ChatKeyLabelsTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiNativeChatLines.Override = &Slot;
        Directory.CreateDirectory(_temporary);
        KilnPaths.Root = _temporary;
        KilnPaths.Config = _temporary;
        typeof(KeyBindings).GetField("_loaded", Static)!.SetValue(null, false);
        typeof(KeyBindings).GetField("_saved", Static)!.SetValue(null, new Dictionary<string, string>(StringComparer.Ordinal));
        KeyLayout.Map = null;
        Bodies.Clear();
        _failSlot = false;
        ChatKeyLabels.ResetForTests();
    }

    public void Dispose()
    {
        foreach (var binding in _bindings) binding.Dispose();
        foreach (var (binding, keys) in _keys) binding.Keys = keys;
        typeof(KeyBindings).GetField("_loaded", Static)!.SetValue(null, _loaded);
        typeof(KeyBindings).GetField("_saved", Static)!.SetValue(null, _saved);
        typeof(KeyBindings).GetField("_savedPad", Static)!.SetValue(null, _savedPadKeys);
        typeof(KeyBindings).GetField("_loadedPath", Static)?.SetValue(null, _loadedPath);
        KilnPaths.Root = _root;
        KilnPaths.Config = _config!;
        KeyLayout.Map = _layout;
        KeyLayout.Stamp = _stamp;
        ChatKeyLabels.ResetForTests();
        _failSlot = false;
        UiNativeChatLines.Override = null;
        Backend.Current = _backend;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        Directory.Delete(_temporary, true);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Slot(UiNativeChatLines.ChatLines* io)
    {
        if (io->Operation != 4 || io->Size != 40) return UiNativeChatLines.Refused;
        if (_failSlot) return UiNativeChatLines.Unavailable;
        Bodies.Add(new ReadOnlySpan<byte>(io->Data, (int)io->DataLen).ToArray());
        return UiNative.Ok;
    }

    private KeyBinding Binding(string key)
    {
        var b = KeyBindings.Register("test.chat.keys." + Guid.NewGuid().ToString("N"), key, null);
        _bindings.Add(b);
        return b;
    }

    private static Dictionary<string, string> Last()
    {
        var r = new NetReader(Bodies[^1]);
        var count = r.UInt16();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++) map.Add(r.String(64), r.String(32));
        Assert.Equal(0, r.Remaining);
        return map;
    }

    [Fact]
    public void The_internal_table_uses_the_same_bounded_vector_as_native_without_growing_the_slot()
    {
        Assert.Equal(0, UiNativeChatLines.KeyLabels([("kiln.commands", "Ctrl+K")]));
        Assert.Equal("01000D6B696C6E2E636F6D6D616E6473064374726C2B4B", Convert.ToHexString(Assert.Single(Bodies)));
        Assert.Equal(40, sizeof(UiNativeChatLines.ChatLines));
        Assert.Equal(1112, sizeof(UiNativeChatLines.TableChatLines));
    }

    [Fact]
    public void Oversized_or_non_text_labels_are_refused_before_the_slot_is_called()
    {
        Assert.Equal(UiNativeChatLines.Refused, UiNativeChatLines.KeyLabels([(new string('i', 65), "F1")]));
        Assert.Equal(UiNativeChatLines.Refused, UiNativeChatLines.KeyLabels([("id", new string('x', 33))]));
        Assert.Equal(UiNativeChatLines.Refused, UiNativeChatLines.KeyLabels([("id", "bad\nlabel")]));
        Assert.Equal(UiNativeChatLines.Refused, UiNativeChatLines.KeyLabels([("id", "\ud800")]));
        Assert.Equal(UiNativeChatLines.Refused, UiNativeChatLines.KeyLabels(Enumerable.Range(0, 257).Select(i => ($"id{i}", "F1")).ToArray()));
        Assert.Empty(Bodies);
        Assert.Equal(UiNative.Ok, UiNativeChatLines.KeyLabels([("id", new string('é', 16))]));
        Assert.Equal(new string('é', 16), Last()["id"]);
    }

    [Fact]
    public void Service_ticks_push_initial_labels_and_only_replace_them_when_the_display_text_changes()
    {
        var b = Binding("F5");
        ChatKeyLabels.Tick();
        Assert.Equal("F5", Last()[b.Id]);
        var count = Bodies.Count;
        ChatKeyLabels.Tick();
        Assert.Equal(count, Bodies.Count);
        Assert.True(KeyBindings.Rebind(b.Id, "Ctrl+LeftBracket"));
        KeyLayout.Map = static (code, type) => type == KeyLayout.VscToVkEx && code == 0x1a ? 0xbau :
            type == KeyLayout.VkToChar && code == 0xba ? 'Ü' : 0u;
        ChatKeyLabels.Tick();
        Assert.Equal("Ctrl+Ü", Last()[b.Id]);
        Assert.Equal(count + 1, Bodies.Count);
        KeyLayout.Map = null;  // a layout change without a rebind also replaces the displayed label
        ChatKeyLabels.Tick();
        Assert.Equal("Ctrl+LeftBracket", Last()[b.Id]);
        Assert.True(KeyBindings.Rebind(b.Id, "Pad:LB+A"));  // a controller button beside the key: the label keeps the key
        ChatKeyLabels.Tick();
        Assert.Equal("Ctrl+LeftBracket", Last()[b.Id]);
        Assert.True(KeyBindings.Set(b.Id, KeyChord.None, pad: false, saveNow: true));  // no keyboard key: the button
        ChatKeyLabels.Tick();
        Assert.Equal(KeysModel.PadWords(b.Key), Last()[b.Id]);
        Assert.Equal("LB + A", Last()[b.Id]);
        Assert.True(KeyBindings.Rebind(b.Id, "None"));
        ChatKeyLabels.Tick();
        Assert.Equal(KilnText.T("keyspage.unbound"), Last()[b.Id]);
        b.Dispose();
        ChatKeyLabels.Tick();
        Assert.DoesNotContain(b.Id, Last().Keys);
    }

    [Fact]
    public void A_profile_switch_reloads_the_keys_and_updates_the_next_label_table()
    {
        var b = Binding("F2");
        ChatKeyLabels.Tick();
        Assert.Equal("F2", Last()[b.Id]);
        var profile = Path.Combine(_temporary, "next-profile");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "keybinds.json"), "{\"bindings\":{\"" + b.Id + "\":\"F9\"}}");
        KilnPaths.Config = profile;
        ChatKeyLabels.Tick();
        Assert.Equal("F9", Last()[b.Id]);
        Assert.Equal("F9", b.Key.ToString());
    }

    [Fact]
    public void Steady_service_ticks_cache_labels_throttle_layout_polling_and_allocate_nothing()
    {
        var b = Binding("Ctrl+LeftBracket");
        long hkl = 1001;
        var stampCalls = 0;
        var mapCalls = 0;
        KeyLayout.Stamp = () => { stampCalls++; return hkl; };
        KeyLayout.Map = (code, type) =>
        {
            mapCalls++;
            if (type == KeyLayout.VscToVkEx && code == 0x1a) return 0xbau;
            if (type == KeyLayout.VkToChar && code == 0xba) return hkl == 1001 ? 'Ü' : 'Ö';
            return 0u;
        };

        ChatKeyLabels.Tick(1);
        Assert.Equal("Ctrl+Ü", Last()[b.Id]);
        Assert.Equal(1, stampCalls);
        var initialMapCalls = mapCalls;
        Assert.True(initialMapCalls > 0);
        var initialPushes = Bodies.Count;

        // Warm one steady tick, then verify steady ticks within the throttle window do zero Win32/layout polling and zero allocations.
        ChatKeyLabels.Tick(2);
        var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        for (ulong step = 3; step < 1 + ChatKeyLabels.LayoutPollSteps; step++) ChatKeyLabels.Tick(step);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;
        Assert.Equal(0, allocated);
        Assert.Equal(1, stampCalls);
        Assert.Equal(initialMapCalls, mapCalls);
        Assert.Equal(initialPushes, Bodies.Count);

        // Once the layout poll interval elapses, Stamp() is polled once; unchanged HKL still skips rebuild/map calls.
        ChatKeyLabels.Tick(1 + ChatKeyLabels.LayoutPollSteps);
        Assert.Equal(2, stampCalls);
        Assert.Equal(initialMapCalls, mapCalls);
        Assert.Equal(initialPushes, Bodies.Count);

        // Switching layout HKL rebuilds and pushes on the next poll boundary.
        hkl = 2002;
        ChatKeyLabels.Tick(1 + ChatKeyLabels.LayoutPollSteps * 2);
        Assert.Equal(3, stampCalls);
        Assert.True(mapCalls > initialMapCalls);
        Assert.Equal("Ctrl+Ö", Last()[b.Id]);
        Assert.Equal(initialPushes + 1, Bodies.Count);

        // A key rebind pushes immediately on the very next step without waiting for the layout poll interval.
        Assert.True(KeyBindings.Rebind(b.Id, "F7"));
        ChatKeyLabels.Tick(2 + ChatKeyLabels.LayoutPollSteps * 2);
        Assert.Equal(3, stampCalls);
        Assert.Equal("F7", Last()[b.Id]);
        Assert.Equal(initialPushes + 2, Bodies.Count);

        // If PutKeyLabels fails after a layout change, the next step retries immediately instead of waiting 60 steps.
        Assert.True(KeyBindings.Rebind(b.Id, "Ctrl+LeftBracket"));
        ChatKeyLabels.Tick(3 + ChatKeyLabels.LayoutPollSteps * 2);
        Assert.Equal("Ctrl+Ö", Last()[b.Id]);
        var pushesBeforeFail = Bodies.Count;
        hkl = 1001;
        _failSlot = true;
        ChatKeyLabels.Tick(1 + ChatKeyLabels.LayoutPollSteps * 3);
        Assert.Equal(pushesBeforeFail, Bodies.Count);
        _failSlot = false;
        ChatKeyLabels.Tick(2 + ChatKeyLabels.LayoutPollSteps * 3);
        Assert.Equal(pushesBeforeFail + 1, Bodies.Count);
        Assert.Equal("Ctrl+Ü", Last()[b.Id]);
    }
}
