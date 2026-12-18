// SPDX-License-Identifier: MIT
// UiDraw's calls over kiln.ui.blocks (UiDrawBlocks.cs, 0.2.0-dev.31; review S8): BeginControlledTab, SetNextItemOpen,
// LastItemState and TextField on a fake kiln.ui.blocks table (the flag mapping, the capacity, a value that does not fit or
// holds a NUL shown read-only and never written back), ItemActive and RepeatButton (button_ex, 0.2.0-dev.33.17), their
// fallbacks on a Kiln without the table or with an older one, the lookup by the v1 size, and the table's layout.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.UiDrawBlocksTests;

[Collection(UiSerial.Name)]
public sealed unsafe class UiDrawBlocksTests : IDisposable
{
    private readonly IKilnBackend _previous;
    private readonly UiDraw _ui = new();
    private UiNative.BlocksTable* _table;

    private static readonly List<(string Label, uint Flags)> Tabs = [];
    private static readonly List<(bool Open, uint Condition)> Opens = [];
    private static readonly List<(string Text, nuint Capacity, uint Flags, float W, float H)> Fields = [];
    private static uint _state;
    private static Func<string, string>? _type;
    private static readonly List<(string Label, float W, float H, uint Flags)> Buttons = [];
    private static bool _buttonPressed;

    public UiDrawBlocksTests()
    {
        _previous = Backend.Current;
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        Tabs.Clear();
        Opens.Clear();
        Fields.Clear();
        _state = 0;
        _type = null;
        _inputFlags = 0;
        Buttons.Clear();
        _buttonPressed = false;
    }

    public void Dispose()
    {
        FakeUiTable.Other.Remove("kiln.ui.blocks");
        FakeUiTable.Click = null;
        UiNative.ResetForTests();
        FakeUiTable.Type = null;
        if (_table != null) NativeMemory.Free(_table);
        Backend.Current = _previous;
        FakeUiTable.Free();
    }

    private void InstallBlocks()
    {
        _table = (UiNative.BlocksTable*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.BlocksTable));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(UiNative.BlocksTable), Version = 1 };
        _table->BeginTabItemEx = &BeginTabItemEx;
        _table->SetNextItemOpen = &SetNextItemOpen;
        _table->ItemState = &ItemState;
        _table->InputTextEx = &InputTextEx;
        UiNative.SetBlocksForTests(_table);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte BeginTabItemEx(NativeStr label, uint flags)
    {
        Tabs.Add((label.ToString(), flags));
        return label.ToString() == "Bag" ? (byte)1 : (byte)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SetNextItemOpen(byte open, uint condition) => Opens.Add((open != 0, condition));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ItemState() => _state;

    private static uint _inputFlags;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint InputFlags() => _inputFlags;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte ButtonEx(NativeStr label, float w, float h, uint flags)
    {
        Buttons.Add((label.ToString(), w, h, flags));
        return _buttonPressed ? (byte)1 : (byte)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte InputTextEx(NativeStr label, byte* buf, nuint cap, uint flags, float w, float h)
    {
        var len = 0;
        while ((nuint)len < cap && buf[len] != 0) len++;
        var text = Encoding.UTF8.GetString(buf, len);
        Fields.Add((text, cap, flags, w, h));
        if (_type?.Invoke(text) is not { } typed) return 0;
        var bytes = Encoding.UTF8.GetBytes(typed);
        var n = Math.Min(bytes.Length, (int)cap - 1);
        bytes.AsSpan(0, n).CopyTo(new Span<byte>(buf, n));
        buf[n] = 0;
        return 1;
    }

    [Fact]
    public void The_table_is_the_headers_layout()
    {
        // input_flags appended in 0.2.0-dev.31.33, button_ex in 0.2.0-dev.33.17; a 40-byte v1 table still loads
        Assert.Equal(56, sizeof(UiNative.BlocksTable));
        Assert.Equal(40u, UiNative.BlocksV1Size);
        Assert.Equal(48u, UiNative.BlocksInputFlagsSize);
        Assert.Equal(56u, UiNative.BlocksButtonExSize);
        Assert.Equal(40, (int)Marshal.OffsetOf<UiNative.BlocksTable>(nameof(UiNative.BlocksTable.InputFlags)));
        Assert.Equal(48, (int)Marshal.OffsetOf<UiNative.BlocksTable>(nameof(UiNative.BlocksTable.ButtonEx)));
        Assert.Equal(8, (int)Marshal.OffsetOf<UiNative.BlocksTable>(nameof(UiNative.BlocksTable.BeginTabItemEx)));
        Assert.Equal(16, (int)Marshal.OffsetOf<UiNative.BlocksTable>(nameof(UiNative.BlocksTable.SetNextItemOpen)));
        Assert.Equal(24, (int)Marshal.OffsetOf<UiNative.BlocksTable>(nameof(UiNative.BlocksTable.ItemState)));
        Assert.Equal(32, (int)Marshal.OffsetOf<UiNative.BlocksTable>(nameof(UiNative.BlocksTable.InputTextEx)));
    }

    [Fact]
    public void Tabs_trees_and_the_item_state_go_to_kiln_ui_blocks()
    {
        InstallBlocks();
        Assert.True(_ui.HasBlockWidgets);
        Assert.True(_ui.BeginControlledTab("Bag", select: true));
        Assert.False(_ui.BeginControlledTab("Map", select: false));
        Assert.Equal(new (string, uint)[] { ("Bag", 1u), ("Map", 0u) }, Tabs);
        _ui.SetNextItemOpen(true);
        _ui.SetNextItemOpen(false);
        Assert.Equal(new (bool, uint)[] { (true, 0u), (false, 0u) }, Opens);  // KUI_COND_ALWAYS only
        _state = 1 | 8;
        Assert.Equal(UiItemState.Active | UiItemState.Edited, _ui.LastItemState);
        _state = 2 | 4;
        Assert.Equal(UiItemState.Deactivated | UiItemState.DeactivatedAfterEdit, _ui.LastItemState);
    }

    [Fact]
    public void A_text_field_maps_its_flags_and_hands_the_whole_value_with_room_for_maxBytes()
    {
        InstallBlocks();
        var value = "Grüße";
        Assert.False(_ui.TextField("##n", ref value, 16));
        Assert.Equal(("Grüße", (nuint)17, 0u), (Fields[^1].Text, Fields[^1].Capacity, Fields[^1].Flags));
        _ui.TextField("##n", ref value, 16, UiTextFieldFlags.EnterReturns);
        Assert.Equal(1u, Fields[^1].Flags);
        _ui.TextField("##n", ref value, 16, UiTextFieldFlags.ReadOnly);
        Assert.Equal(2u, Fields[^1].Flags);
        _ui.TextField("##n", ref value, 16, UiTextFieldFlags.Multiline | UiTextFieldFlags.EnterReturns, 120, 60);
        Assert.Equal((5u, 120f, 60f), (Fields[^1].Flags, Fields[^1].W, Fields[^1].H));
        _type = t => t + "!";
        Assert.True(_ui.TextField("##n", ref value, 16));
        Assert.Equal("Grüße!", value);
        // read-only: an edit (if ImGui made one) never comes back
        Assert.False(_ui.TextField("##n", ref value, 16, UiTextFieldFlags.ReadOnly));
        Assert.Equal("Grüße!", value);
    }

    [Fact]
    public void A_value_that_does_not_fit_or_holds_a_NUL_is_read_only_and_never_written_back()
    {
        InstallBlocks();
        _type = t => t + "x";
        var long_ = new string('a', 40);
        Assert.False(_ui.TextField("##n", ref long_, 16));
        Assert.Equal(new string('a', 40), long_);
        Assert.Equal(2u, Fields[^1].Flags & 2u);
        Assert.Equal(16, Fields[^1].Text.Length);
        var nul = "before\0after";
        Assert.False(_ui.TextField("##n", ref nul, 64));
        Assert.Equal("before\0after", nul);
        Assert.Equal(2u, Fields[^1].Flags & 2u);
    }

    [Fact]
    public void A_masked_field_needs_the_tables_password_flag_and_is_never_drawn_in_clear()
    {
        // mod API 0.2.30 (UiTextFieldFlags.Password): a kiln-ui.dll without input_flags, or without its password bit,
        // gets no field at all (an older one would draw the text in clear)
        InstallBlocks();
        _inputFlags = 0;
        var pw = "hunter2";
        Assert.False(UiDraw.PasswordFieldsSupported);
        Assert.False(_ui.TextField("PIN##pw", ref pw, 32, UiTextFieldFlags.Password));
        Assert.Empty(Fields);
        Assert.Equal("hunter2", pw);
        _table->InputFlags = &InputFlags;
        _inputFlags = 1 | 2 | 4;  // no password bit
        Assert.False(UiDraw.PasswordFieldsSupported);
        Assert.False(_ui.TextField("PIN##pw", ref pw, 32, UiTextFieldFlags.Password));
        Assert.Empty(Fields);
        _inputFlags = 1 | 2 | 4 | 8;
        Assert.True(UiDraw.PasswordFieldsSupported);
        _type = t => t + "!";
        Assert.True(_ui.TextField("PIN##pw", ref pw, 32, UiTextFieldFlags.Password | UiTextFieldFlags.EnterReturns));
        Assert.Equal(9u, Fields[^1].Flags);  // KUI_INPUT_PASSWORD | KUI_INPUT_ENTER_RETURNS
        Assert.Equal("hunter2!", pw);
        Assert.Throws<ArgumentException>(() => _ui.TextField("x", ref pw, 32, UiTextFieldFlags.Password | UiTextFieldFlags.Multiline));
        // the secret field over a caller's buffer (Kiln's server windows): the bytes stay the caller's, never a string
        var buf = new byte[33];
        _type = t => t + "x";
        Assert.True(_ui.SecretField("Secret##s", buf, 0, out _));
        Assert.Equal((byte)'x', buf[0]);
        Assert.Equal(8u, Fields[^1].Flags);
        Assert.Equal((nuint)33, Fields[^1].Capacity);
    }

    [Fact]
    public void Without_kiln_ui_blocks_the_calls_fall_back_and_say_so()
    {
        UiNative.SetBlocksForTests(null);
        Assert.False(_ui.HasBlockWidgets);
        _ui.SetNextItemOpen(true);  // nothing to call: no throw
        Assert.Empty(Opens);
        Assert.Equal(UiItemState.None, _ui.LastItemState);
        // a text field is kiln.ui's own InputText (the fake records the "##v" fields)
        var value = "abc";
        FakeUiTable.Type = t => t + "d";
        Assert.True(_ui.TextField("##v", ref value, 32));
        Assert.Equal("abcd", value);
        Assert.Equal(("abc", 33), (FakeUiTable.Fields[^1].Text, FakeUiTable.Fields[^1].Capacity));
        // read-only there: not drawn as an editable field, and nothing changes
        var fixed_ = "fixed";
        Assert.False(_ui.TextField("##v", ref fixed_, 32, UiTextFieldFlags.ReadOnly));
        Assert.Equal("fixed", fixed_);
        Assert.Empty(Fields);
    }

    [Fact]
    public void Older_tables_are_found_by_their_v1_size_and_their_later_slots_checked_on_their_own()
    {
        // Services.Get refuses a table smaller than the type asked for: the lookup asks for the v1 slots only
        foreach (var (size, inputFlags, buttonEx) in new[] { (40u, false, false), (48u, true, false), (56u, true, true) })
        {
            if (_table != null) NativeMemory.Free(_table);
            _table = (UiNative.BlocksTable*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.BlocksTable));
            _table->Header = new ServiceHeader { Size = size, Version = 1 };
            _table->ItemState = &ItemState;
            if (size >= 48) _table->InputFlags = &InputFlags;
            if (size >= 56) _table->ButtonEx = &ButtonEx;
            FakeUiTable.Other["kiln.ui.blocks"] = (nint)_table;
            UiNative.ResetForTests();
            Assert.True(_ui.HasBlockWidgets);
            Assert.Equal(inputFlags, UiNative.BlocksHasInputFlags);
            Assert.Equal(buttonEx, UiNative.BlocksHasButtonEx);
        }
        // a table smaller than v1 is not used
        _table->Header.Size = 32;
        UiNative.ResetForTests();
        Assert.False(_ui.HasBlockWidgets);
    }

    [Fact]
    public void A_repeat_button_asks_button_ex_to_repeat_and_is_a_plain_button_on_an_older_Kiln()
    {
        InstallBlocks();
        _table->ButtonEx = &ButtonEx;
        // a 0.2.0-dev.31.33 .. 33.17 table (48 bytes): the slot past its end is never read, the plain button draws
        _table->Header.Size = UiNative.BlocksInputFlagsSize;
        FakeUiTable.Click = "+";
        Assert.True(_ui.RepeatButton("+##count", 30, 0));
        Assert.Empty(Buttons);
        // with button_ex: KUI_BUTTON_REPEAT and the size as given; its answer is the call's
        _table->Header.Size = UiNative.BlocksButtonExSize;
        _buttonPressed = true;
        Assert.True(_ui.RepeatButton("+##count", 30, 24));
        Assert.Equal(("+##count", 30f, 24f, 1u), Buttons[^1]);
        _buttonPressed = false;
        Assert.False(_ui.RepeatButton("-##count"));
        Assert.Equal(("-##count", 0f, 0f, 1u), Buttons[^1]);
        Assert.Throws<ArgumentNullException>(() => _ui.RepeatButton(null!));
        // an empty slot: the plain button
        _table->ButtonEx = null;
        Buttons.Clear();
        FakeUiTable.Click = "-";
        Assert.True(_ui.RepeatButton("-##count"));
        Assert.Empty(Buttons);
        // no kiln.ui.blocks at all: the plain button
        UiNative.SetBlocksForTests(null);
        FakeUiTable.Click = "+";
        Assert.True(_ui.RepeatButton("+##count"));
        Assert.False(_ui.RepeatButton("+##count"));  // the fake clicks once
    }

    [Fact]
    public void Item_active_is_the_item_states_active_bit()
    {
        InstallBlocks();
        _state = 0;
        Assert.False(_ui.ItemActive);
        _state = 1;  // KUI_ITEM_ACTIVE: a button held, a slider dragged, a field typed in
        Assert.True(_ui.ItemActive);
        _state = 2 | 4 | 8;  // let go this frame, edited: not active
        Assert.False(_ui.ItemActive);
        _state = 1 | 8;
        Assert.True(_ui.ItemActive);
        UiNative.SetBlocksForTests(null);
        Assert.False(_ui.ItemActive);
    }
}
