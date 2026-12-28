// SPDX-License-Identifier: MIT
// Pad hints must follow the native kill switch, not just the last input device.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.UiTests;

[Collection(UiSerial.Name)]
public sealed unsafe class ChatPadAvailabilityTests : IDisposable
{
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly UiNative.TableChat* _table;
    private static bool _enabled, _supported;
    private static int _queries;

    private sealed class FakeBackend(nint table) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => name == "kiln.ui" && minVersion <= 1 ? table : 0;
    }

    public ChatPadAvailabilityTests()
    {
        UiNative.ResetForTests();
        _table = (UiNative.TableChat*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.TableChat));
        ((UiNative.Table*)_table)->Header = new ServiceHeader { Size = (uint)sizeof(UiNative.TableChat), Version = 1 };
        _table->ChatCompletion = &Completion;
        Backend.Current = new FakeBackend((nint)_table);
        _enabled = false;
        _supported = true;
        _queries = 0;
    }

    public void Dispose()
    {
        Backend.Current = _backend;
        UiNative.ResetForTests();
        NativeMemory.Free(_table);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Completion(UiNative.ChatCompletion* io)
    {
        if (io->Operation != 5 || !_supported) return 2; // older native code does not know the availability query
        ++_queries;
        io->Suggestions = _enabled ? 1u : 0u;
        return UiNative.Ok;
    }

    private static UiWidgetInput Pad =>
        new(UiInputDevice.Gamepad, UiGlyphFamily.Xbox, UiGlyphFamily.Auto, true, true, false, true, 0, 0, default,
            PadButtons.None, 1, 1);

    [Fact]
    public void DisabledNativePadControlsKeepTheKeyboardHint()
    {
        Assert.Equal(KilnText.T("chat.completion.hint"), ChatPadHints.Completion(Pad));
        Assert.Equal(1, _queries);
    }

    [Fact]
    public void EnabledNativePadControlsShowThePadHint()
    {
        _enabled = true;
        Assert.Equal(KilnText.T("chat.completion.hint_pad", ("next", "RB"), ("back", "B")),
            ChatPadHints.Completion(Pad));
        Assert.Equal(1, _queries);
    }

    [Fact]
    public void OlderNativeControlsKeepTheKeyboardHint()
    {
        _supported = false;
        Assert.Equal(KilnText.T("chat.completion.hint"), ChatPadHints.Completion(Pad));
    }

    [Fact]
    public void MissingNativeSlotKeepsTheKeyboardHint()
    {
        _table->ChatCompletion = null;
        Assert.Equal(KilnText.T("chat.completion.hint"), ChatPadHints.Completion(Pad));
    }
}
