// SPDX-License-Identifier: MIT
// The server window's actual button wrap path over a minimal kiln.ui, without a game.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;


namespace Kiln.BlockTests;

[Collection("ui blocks")]
public sealed unsafe class ServerUiButtonWrapTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly UiNative.Table3* _table;
    private readonly UiDraw _ui = new();
    private static float _room;
    private static int _padding, _small;
    private static bool _record;
    private static string _label = "";
    private static float _width;

    private sealed class FakeBackend(nint table) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => name == "kiln.ui" && minVersion <= 3 ? table : 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    public ServerUiButtonWrapTests()
    {
        _table = (UiNative.Table3*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.Table3));
        _table->Base.Base.Header = new() { Size = (uint)sizeof(UiNative.Table3), Version = 3 };
        _table->Base.Base.TextSize = &Measure;
        _table->Base.Base.Button = &Button;
        _table->Base.Base.SmallButton = &Small;
        _table->GetCursor = &Cursor;
        _table->PushVar = &PushVar;
        _table->PopVar = &Pop;
        Backend.Current = new FakeBackend((nint)_table);
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        _ui.Frame.DpiScale = 1;
        _room = 120;
        _padding = _small = 0;
        _record = true;
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        NativeMemory.Free(_table);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Cursor(UiNative.Cursor* c) { c->AvailWidth = _room; c->FontSize = c->LineHeight = 20; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Measure(NativeStr text, float size, float* w, float* h)
    {
        int line = 0, longest = 0, lines = 1;
        for (nuint i = 0; i < text.Len; i++)
            if (text.Ptr[i] == '\n') { longest = Math.Max(longest, line); line = 0; lines++; }
            else line++;
        *w = Math.Max(longest, line) * 8;
        *h = lines * 20;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Button(NativeStr text, float width, float height)
    {
        if (_record) { _label = text.ToString(); _width = width; }
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Small(NativeStr text) { _small++; if (_record) _label = text.ToString(); return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PushVar(uint slot, float x, float y) { if (slot == (uint)UiStyleVar.FramePadding) _padding++; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Pop(uint count) { }

    [Fact]
    public void Short_classic_buttons_keep_the_current_looks_padding_and_natural_size()
    {
        ServerDialogLook.RowButton(_ui, "Save", "###save", false);
        Assert.Equal(0, _padding);
        Assert.Equal(0, _width);
        Assert.Equal("Save###save", _label);
        ServerDialogLook.RowButton(_ui, "Copy", "###copy", false, small: true);
        Assert.Equal(1, _small);
        Assert.Equal(0, _padding);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_unchanged_wrap_does_not_allocate_beyond_the_old_label_and_id(bool gameLook)
    {
        const string label = "A long server button with several words and an_unbroken_word";
        const string id = "###save";
        _record = false;
        for (var i = 0; i < 100; i++) ServerDialogLook.RowButton(_ui, label, id, gameLook);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) ServerDialogLook.RowButton(_ui, label, id, gameLook);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Identically_labelled_rows_keep_separate_ids_and_cached_widths()
    {
        const string label = "The same long label in two different rows";
        _room = 120;
        ServerDialogLook.RowButton(_ui, label, "###row_a", false);
        Assert.EndsWith("###row_a", _label);
        _room = 180;
        ServerDialogLook.RowButton(_ui, label, "###row_b", false);
        Assert.EndsWith("###row_b", _label);
        _record = false;
        // Warm both lookup-hit paths as well as inserting their cache entries before measuring.
        for (var i = 0; i < 100; i++)
        {
            _room = 120;
            ServerDialogLook.RowButton(_ui, label, "###row_a", false);
            _room = 180;
            ServerDialogLook.RowButton(_ui, label, "###row_b", false);
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            _room = 120;
            ServerDialogLook.RowButton(_ui, label, "###row_a", false);
            _room = 180;
            ServerDialogLook.RowButton(_ui, label, "###row_b", false);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Literal_hash_runs_do_not_hide_the_end_of_a_button_label()
    {
        ServerDialogLook.RowButton(_ui, "Save ### settings", "###save", false);
        var visible = _label[..^"###save".Length];
        Assert.DoesNotContain("##", visible);  // Dear ImGui stops drawing at the first pair, even inside a longer run
        Assert.Contains("settings", visible.Replace("\n", ""));
    }

    [Fact]
    public void Wrapped_labels_keep_all_words_and_the_same_hidden_id_after_a_resize()
    {
        const string label = "A long server button with an_unbroken_word";
        ServerDialogLook.RowButton(_ui, label, "###save", false);
        Assert.EndsWith("###save", _label);
        var narrow = _label[.._label.IndexOf("###", StringComparison.Ordinal)];
        Assert.Contains('\n', narrow);
        Assert.Equal(label.Replace(" ", ""), narrow.Replace(" ", "").Replace("\n", ""));
        Assert.All(narrow.Split('\n'), line => Assert.True(line.Length * 8 <= _width - 20));
        _room = 1000;
        ServerDialogLook.RowButton(_ui, label, "###save", false);
        Assert.Equal(label + "###save", _label);
    }
}
