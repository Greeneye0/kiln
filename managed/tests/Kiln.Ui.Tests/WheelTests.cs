// SPDX-License-Identifier: MIT
// UiWheel and UiDraw.ItemClicked against a fake kiln.ui v2 table: the definition that reaches the native side, the
// result paths (pick, cancel, Close, stale callbacks, the mod unloading), refusals and an older kiln.ui. No game.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln.TestKit;
using Xunit;

namespace Kiln.UiWheelTests;

/// <summary>A fake kiln.ui v2 table: its entries are unmanaged function pointers, so the state is static.</summary>
internal static unsafe class FakeKilnUi
{
    public static UiNative.Table2* Table;
    private static delegate* unmanaged[Cdecl]<int, void*, void> _fn;
    private static void* _user;
    public static string[] Labels = [];
    public static string Title = "";
    public static uint Hold, Count;
    public static ulong OpenOwner, ClosedHandle;
    public static int OpenCalls, CloseCalls, OpenResult;
    public static bool Active, RightDown;
    public const ulong Handle = 77;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Open(ulong owner, UiNative.WheelDef* d, delegate* unmanaged[Cdecl]<int, void*, void> fn, void* user, ulong* h)
    {
        OpenCalls++;
        if (OpenResult != 0) return OpenResult;
        if (Active) return 3;  // KILN_ERR_UNAVAILABLE: another wheel is open
        Labels = new string[d->Count];
        for (var i = 0; i < d->Count; i++) Labels[i] = Encoding.UTF8.GetString(d->Items[i].Ptr, (int)d->Items[i].Len);
        Title = Encoding.UTF8.GetString(d->Title.Ptr, (int)d->Title.Len);
        Hold = d->HoldKey;
        Count = d->Count;
        OpenOwner = owner;
        _fn = fn;
        _user = user;
        Active = true;
        *h = Handle;
        return 0;
    }

    public static int[] Parents = [];
    public static int TreeCalls;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OpenTree(ulong owner, UiNative.WheelTreeDef* d, delegate* unmanaged[Cdecl]<int, void*, void> fn, void* user, ulong* h)
    {
        TreeCalls++;
        if (OpenResult != 0) return OpenResult;
        if (Active) return 3;
        if (d->Size != sizeof(UiNative.WheelTreeDef) || d->ItemSize != sizeof(UiNative.WheelItem) || d->Flags != 0 || d->Reserved != 0) return 1;
        Labels = new string[d->Count];
        Parents = new int[d->Count];
        for (var i = 0; i < d->Count; i++)
        {
            Labels[i] = Encoding.UTF8.GetString(d->Items[i].Label.Ptr, (int)d->Items[i].Label.Len);
            Parents[i] = d->Items[i].Parent;
        }
        Title = Encoding.UTF8.GetString(d->Title.Ptr, (int)d->Title.Len);
        Hold = d->HoldKey;
        Count = d->Count;
        OpenOwner = owner;
        _fn = fn;
        _user = user;
        Active = true;
        *h = Handle;
        return 0;
    }

    /// <summary>kiln.ui's wheel_open_tree slot is there (a kiln-ui.dll of 1.0), or not (an older one).</summary>
    public static void TreeSlot(bool present) => UiNative.WheelOpenTreeOverride = present ? &OpenTree : null;

    public static bool Rings = true;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte RingsShown() => (byte)(Rings ? 1 : 0);

    /// <summary>kiln.ui's wheel_rings_shown slot is there, or not.</summary>
    public static void RingsSlot(bool present) => UiNative.WheelRingsShownOverride = present ? &RingsShown : null;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Close(ulong handle)
    {
        CloseCalls++;
        ClosedHandle = handle;
        if (!Active) return 2;
        Active = false;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte IsActive() => Active ? (byte)1 : (byte)0;

    // Kiln.Ui's own bookkeeping (a mod retiring recounts what to draw) calls these
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void NoOp(uint n) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Clicked(uint button) => button == 1 && RightDown ? (byte)1 : (byte)0;

    public sealed class Backend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) =>
            name == "kiln.ui" && Table != null && Table->Base.Header.Version >= minVersion ? (nint)Table : 0;
    }

    public static void Install(uint version, bool full)
    {
        Free();
        Table = (UiNative.Table2*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.Table2));
        Table->Base.Header.Size = full ? (uint)sizeof(UiNative.Table2) : (uint)sizeof(UiNative.Table);
        Table->Base.Header.Version = version;
        Table->Base.SetDemand = &NoOp;
        Table->Base.SetCapture = &NoOp;
        Table->Base.SetHoverCapture = &NoOp;
        Table->IsItemClicked = &Clicked;
        Table->WheelOpen = &Open;
        Table->WheelClose = &Close;
        Table->WheelActive = &IsActive;
    }

    public static void Free()
    {
        if (Table != null) NativeMemory.Free(Table);
        Table = null;
    }

    public static void Reset()
    {
        OpenCalls = CloseCalls = OpenResult = TreeCalls = 0;
        Parents = [];
        TreeSlot(true);
        Active = RightDown = false;
        _fn = null;
        _user = null;
    }

    /// <summary>kiln.ui calls back from the render thread: the pick, or -1.</summary>
    public static void Native(int choice) => _fn(choice, _user);

    public static (nint Fn, nint User) Snapshot() => ((nint)_fn, (nint)_user);

    public static void NativeOf((nint Fn, nint User) callback, int choice) =>
        ((delegate* unmanaged[Cdecl]<int, void*, void>)callback.Fn)(choice, (void*)callback.User);
}

[Collection("bus")]
public sealed class WheelTests : IDisposable
{
    private readonly IKilnBackend _previous;

    public WheelTests()
    {
        _previous = Backend.Current;
        FakeKilnUi.Install(version: 2, full: true);
        Backend.Current = new FakeKilnUi.Backend();
        UiNative.ResetForTests();
        UiWheel.ResetForTests();
        FakeKilnUi.Reset();
    }

    public void Dispose()
    {
        UiWheel.ResetForTests();
        FakeKilnUi.TreeSlot(false);
        FakeKilnUi.RingsSlot(false);
        FakeKilnUi.Rings = true;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeKilnUi.Free();
    }

    // Ui.OpenWheel is a one-line wrapper of this; the name Ui resolves to the Kiln.Ui namespace in this assembly
    private static UiWheel? OpenWheel(IReadOnlyList<string> entries, Action<int>? onResult = null, UiWheelOptions? options = null) =>
        UiWheel.OpenCore(entries, onResult, options);

    // and this of Ui.OpenWheelTree
    private static UiWheel? OpenWheelTree(IReadOnlyList<UiWheelEntry> entries, Action<UiWheelPick>? onResult = null, UiWheelOptions? options = null) =>
        UiWheel.OpenTreeCore(entries, onResult, options);

    private static void Native(int choice) => FakeKilnUi.Native(choice);

    // Pets{Wolf{Call, Dismiss}, Bear}, Orders{Attack}, Dismiss all: kiln.ui gets them a parent before its children:
    // 0 Pets, 1 Wolf, 2 Call, 3 Dismiss, 4 Bear, 5 Orders, 6 Attack, 7 Dismiss all
    private static UiWheelEntry[] Summons() =>
    [
        new() { Label = "Pets", Children = [new() { Label = "Wolf", Children = [new() { Label = "Call" }, new() { Label = "Dismiss" }] }, new() { Label = "Bear (level 3)" }] },
        new() { Label = "Orders", Children = [new() { Label = "Attack" }] },
        new() { Label = "Dismiss all" },
    ];

    // ---- entries with children (1.0) ----

    [Fact]
    public unsafe void TheTreeLayoutMatchesTheHeader()
    {
        Assert.Equal(24, sizeof(UiNative.WheelItem));     // KilnUiWheelItem: label, parent, flags
        Assert.Equal(48, sizeof(UiNative.WheelTreeDef));  // KilnUiWheelTree: size, flags, title, items, count, item_size, hold_key, reserved
        UiNative.WheelTreeDef d;
        Assert.Equal(36, (int)((byte*)&d.ItemSize - (byte*)&d));
        Assert.Equal(40, (int)((byte*)&d.HoldKey - (byte*)&d));
        Assert.Equal(1152, sizeof(UiNative.TableSort));
        Assert.Equal(1160, sizeof(UiNative.TableWheelTree));  // wheel_open_tree at 1152
        Assert.Equal(1168, sizeof(UiNative.TableWheelRings)); // wheel_rings_shown at 1160
    }

    [Fact]
    public void AWheelOfLabelsAnswersPickedAndItemsToo()
    {
        var got = -2;
        var w = OpenWheel(["Wolf", "Fox"], pick => got = pick);
        Assert.NotNull(w);
        Assert.Equal(1, FakeKilnUi.OpenCalls);
        Assert.Equal(0, FakeKilnUi.TreeCalls);
        Native(1);
        Assert.Equal(1, got);
        Assert.Equal(1, w!.Result.Result);
        Assert.Equal("Fox", w.Picked.Result.Entry!.Label);
        Assert.Equal([1], w.Picked.Result.Path);
        Assert.Equal("Fox", w.Picked.Result.DisplayName);
        Assert.Equal(["Wolf", "Fox"], w.Items.Select(e => e.Label));
    }

    [Fact]
    public void ATreeReachesKilnUiAParentBeforeItsChildren()
    {
        var entries = Summons();
        var w = OpenWheelTree(entries, null, new UiWheelOptions { Title = "Summons", HoldKey = 'G' });
        Assert.NotNull(w);
        Assert.Equal(0, FakeKilnUi.OpenCalls);
        Assert.Equal(1, FakeKilnUi.TreeCalls);
        Assert.Equal(["Pets", "Wolf", "Call", "Dismiss", "Bear (level 3)", "Orders", "Attack", "Dismiss all"], FakeKilnUi.Labels);
        Assert.Equal([-1, 0, 1, 1, 0, -1, 5, -1], FakeKilnUi.Parents);
        Assert.Equal("Summons", FakeKilnUi.Title);
        Assert.Equal((uint)'G', FakeKilnUi.Hold);
        Assert.Equal(["Pets", "Orders", "Dismiss all"], w!.Entries);
        Assert.Same(entries[0], w.Items[0]);
        Assert.True(w.IsOpen);
    }

    [Fact]
    public void APickHandsBackTheEntryItsPathAndItsName()
    {
        var entries = Summons();
        UiWheelPick? got = null;
        var w = OpenWheelTree(entries, pick => got = pick)!;
        Native(3);  // Pets / Wolf / Dismiss
        Assert.NotNull(got);
        Assert.Same(entries[0].Children[0].Children[1], got!.Entry);
        Assert.Equal([0, 0, 1], got.Path);
        Assert.Equal("Pets / Wolf / Dismiss", got.DisplayName);
        Assert.False(got.IsCancelled);
        Assert.Equal(0, w.Result.Result);  // the first ring's index of what the pick is under
        Assert.Same(got, w.Picked.Result);
        Assert.False(w.IsOpen);

        FakeKilnUi.Reset();
        w = OpenWheelTree(entries, pick => got = pick)!;
        Native(7);  // Dismiss all, in the first ring
        Assert.Equal([2], got.Path);
        Assert.Equal("Dismiss all", got.DisplayName);
        Assert.Equal(2, w.Result.Result);
    }

    [Theory]
    [InlineData(-1)]   // cancelled
    [InlineData(0)]    // an entry with children: kiln.ui never answers with one
    [InlineData(1)]
    [InlineData(8)]    // past the entries
    [InlineData(-7)]
    public void AnythingButAnEntryWithoutChildrenIsCancelled(int choice)
    {
        UiWheelPick? got = null;
        var w = OpenWheelTree(Summons(), pick => got = pick)!;
        Native(choice);
        Assert.Same(UiWheelPick.None, got);
        Assert.True(got!.IsCancelled);
        Assert.Null(got.Entry);
        Assert.Empty(got.Path);
        Assert.Equal("Cancelled", got.DisplayName);
        Assert.Equal(UiWheel.Cancelled, w.Result.Result);
    }

    [Fact]
    public void CloseEndsPickedWithoutTheCallback()
    {
        var calls = 0;
        var w = OpenWheelTree(Summons(), _ => calls++)!;
        w.Close();
        Assert.Equal(0, calls);
        Assert.Same(UiWheelPick.None, w.Picked.Result);
        Assert.Equal(UiWheel.Cancelled, w.Result.Result);
        Assert.Equal(1, FakeKilnUi.CloseCalls);
    }

    [Fact]
    public void TheEntriesAreReadOnceAsTheWheelOpens()
    {
        var pets = new List<UiWheelEntry> { new() { Label = "Wolf" }, new() { Label = "Bear" } };
        var first = new List<UiWheelEntry> { new() { Label = "Pets", Children = pets }, new() { Label = "Stay" } };
        UiWheelPick? got = null;
        var w = OpenWheelTree(first, pick => got = pick)!;
        var bear = pets[1];
        pets.Clear();   // the mod changes its lists while the wheel is open
        first.Clear();
        Assert.Equal(2, w.Items.Count);
        Native(2);      // Pets / Bear, as the wheel was opened
        Assert.Same(bear, got!.Entry);
        Assert.Equal([0, 1], got.Path);
    }

    [Fact]
    public void AnEntryThatGetsChildrenAfterTheWheelOpenedIsStillPicked()
    {
        var later = new List<UiWheelEntry>();
        UiWheelEntry[] entries = [new() { Label = "Pets", Children = [new() { Label = "Wolf", Children = later }] }];
        UiWheelPick? got = null;
        var w = OpenWheelTree(entries, pick => got = pick)!;
        later.Add(new() { Label = "Call" });  // the wheel on the screen has Wolf without entries of its own
        Native(1);
        Assert.Same(entries[0].Children[0], got!.Entry);
        Assert.Equal([0, 0], got.Path);
        Assert.Equal(0, w.Result.Result);
    }

    [Fact]
    public void DisplayNamesAreNeverEmpty()
    {
        Assert.Equal("Wolf", new UiWheelEntry { Label = "Wolf" }.DisplayName);
        Assert.Equal("Wheel entry", new UiWheelEntry { Label = "" }.DisplayName);
        Assert.Equal("Wheel entry", new UiWheelEntry { Label = null! }.DisplayName);
        Assert.Equal("Cancelled", new UiWheelPick().DisplayName);
        Assert.Equal("Cancelled", new UiWheelPick { DisplayName = null! }.DisplayName);
        Assert.Equal("Wolf", new UiWheelPick { Entry = new() { Label = "Wolf" } }.DisplayName);  // one a mod makes itself
        UiWheelPick? got = null;
        OpenWheelTree(new UiWheelEntry[] { new() { Label = "Pets", Children = [new() { Label = "" }] } }, pick => got = pick);
        Native(1);
        Assert.Equal("Pets / Wheel entry", got!.DisplayName);
    }

    [Fact]
    public void AModThatUnloadsWithATreeOpenCompletesPickedWithoutTheCallback()
    {
        var mod = NewMod();
        var calls = 0;
        UiWheel? w = null;
        As(mod, () => w = OpenWheelTree(Summons(), _ => calls++));
        Assert.Equal(42ul, FakeKilnUi.OpenOwner);
        var late = FakeKilnUi.Snapshot();
        mod.Retire();
        Assert.False(w!.IsOpen);
        Assert.Same(UiWheelPick.None, w.Picked.Result);
        Assert.Equal(UiWheel.Cancelled, w.Result.Result);
        FakeKilnUi.NativeOf(late, 3);  // a pick that was on its way finds nobody
        Assert.Equal(0, calls);
        Assert.Same(UiWheelPick.None, w.Picked.Result);
    }

    [Fact]
    public void ATreeCallbackThatThrowsStillCompletesPicked()
    {
        var w = OpenWheelTree(Summons(), _ => throw new InvalidOperationException("the mod's own"))!;
        Native(3);
        Assert.Equal("Pets / Wolf / Dismiss", w.Picked.Result.DisplayName);
        Assert.Equal(0, w.Result.Result);
    }

    [Fact]
    public void EntriesCanBeWrittenInPlace()
    {
        // the reason for a name of its own: a list of new() says which type it means
        UiWheelPick? got = null;
        Assert.NotNull(OpenWheelTree([new() { Label = "Wolf" }, new() { Label = "Pets", Children = [new() { Label = "Fox" }] }], pick => got = pick));
        Native(2);
        Assert.Equal("Pets / Fox", got!.DisplayName);
    }

    [Fact]
    public void BadTreesThrowAndNameTheEntry()
    {
        Assert.Throws<ArgumentException>(() => OpenWheelTree(Array.Empty<UiWheelEntry>()));
        var e = Assert.Throws<ArgumentException>(() => OpenWheelTree(new UiWheelEntry[] { new() { Label = "Pets", Children = [new() { Label = "Wolf" }, null!] } }));
        Assert.Contains("[0, 1] is null", e.Message);
        e = Assert.Throws<ArgumentException>(() => OpenWheelTree(new UiWheelEntry[] { new() { Label = "A" }, new() { Label = null! } }));
        Assert.Contains("[1] has no label", e.Message);
        e = Assert.Throws<ArgumentException>(() => OpenWheelTree(new UiWheelEntry[] { new() { Label = "A", Children = null! } }));
        Assert.Contains("[0]", e.Message);
        // a fourth ring
        UiWheelEntry deep = new() { Label = "1", Children = [new() { Label = "2", Children = [new() { Label = "3", Children = [new() { Label = "4" }] }] }] };
        e = Assert.Throws<ArgumentException>(() => OpenWheelTree(new UiWheelEntry[] { new() { Label = "A" }, deep }));
        Assert.Contains("[1, 0, 0, 0]", e.Message);
        // a list that contains itself ends the same way
        var loop = new List<UiWheelEntry>();
        loop.Add(new() { Label = "Loop", Children = loop });
        e = Assert.Throws<ArgumentException>(() => OpenWheelTree(loop));
        Assert.Contains("[0, 0, 0, 0]", e.Message);
        Assert.Throws<ArgumentException>(() => OpenWheelTree(Summons(), null, new UiWheelOptions { HoldKey = 1 }));
        Assert.Equal(0, FakeKilnUi.TreeCalls);
        Assert.Equal(0, FakeKilnUi.OpenCalls);
    }

    [Fact]
    public void WheelRingsEnabledIsThePlayersSwitch()
    {
        FakeKilnUi.TreeSlot(true);
        FakeKilnUi.RingsSlot(true);
        Assert.True(UiNative.WheelRingsShown);
        FakeKilnUi.Rings = false;
        Assert.False(UiNative.WheelRingsShown);  // read at each call: the launcher's switch needs no restart
        // the wheel opens the same way: kiln.ui draws the one ring and answers with the same entry
        UiWheelPick? got = null;
        Assert.NotNull(OpenWheelTree(Summons(), pick => got = pick));
        Assert.Equal(1, FakeKilnUi.TreeCalls);
        Native(3);  // Pets / Wolf / Dismiss
        Assert.Equal([0, 0, 1], got!.Path);
        Assert.Equal("Dismiss", got.Entry.Label);
        // a kiln.ui with rings and without the slot shows them; one without rings has none to show
        FakeKilnUi.RingsSlot(false);
        Assert.True(UiNative.WheelRingsShown);
        FakeKilnUi.TreeSlot(false);
        Assert.False(UiNative.WheelRingsShown);
    }

    [Fact]
    public void AnOlderKilnUiOpensEntriesWithoutChildrenAndRefusesTheRest()
    {
        FakeKilnUi.TreeSlot(false);  // the fake table ends before wheel_open_tree
        Assert.Null(OpenWheelTree(Summons()));
        Assert.Equal(0, FakeKilnUi.OpenCalls);
        // entries without children need no new slot: they open as labels do
        UiWheelPick? got = null;
        var w = OpenWheelTree(new UiWheelEntry[] { new() { Label = "Wolf" }, new() { Label = "Fox" } }, pick => got = pick);
        Assert.NotNull(w);
        Assert.Equal(1, FakeKilnUi.OpenCalls);
        Assert.Equal(["Wolf", "Fox"], FakeKilnUi.Labels);
        Native(0);
        Assert.Equal("Wolf", got!.DisplayName);
    }

    [Fact]
    public unsafe void TheSlotIsReadOnlyFromATableThatHasIt()
    {
        FakeKilnUi.TreeSlot(false);
        var table = (UiNative.TableWheelTree*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.TableWheelTree));
        var was = FakeKilnUi.Table;
        try
        {
            table->WheelOpenTree = (delegate* unmanaged[Cdecl]<ulong, UiNative.WheelTreeDef*, delegate* unmanaged[Cdecl]<int, void*, void>, void*, ulong*, int>)0x1234;
            FakeKilnUi.Table = (UiNative.Table2*)table;
            FakeKilnUi.Table->Base.Header.Version = 7;
            foreach (var (size, there) in new[] { (1144u, false), (1152u, false), (1159u, false), (1160u, true), (1168u, true) })
            {
                FakeKilnUi.Table->Base.Header.Size = size;  // 1152: a kiln.ui that ends with table_sort_specs
                UiNative.ResetForTests();
                Assert.Equal(there, UiNative.WheelOpenTreeSlot != null);
            }
        }
        finally
        {
            FakeKilnUi.Table = was;
            UiNative.ResetForTests();
            NativeMemory.Free(table);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte RingsOff() => 0;

    [Fact]
    public unsafe void TheRingsSwitchIsReadOnlyFromATableThatHasIt()
    {
        FakeKilnUi.TreeSlot(false);
        FakeKilnUi.RingsSlot(false);
        var table = (UiNative.TableWheelRings*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.TableWheelRings));
        var was = FakeKilnUi.Table;
        try
        {
            table->Base.WheelOpenTree = (delegate* unmanaged[Cdecl]<ulong, UiNative.WheelTreeDef*, delegate* unmanaged[Cdecl]<int, void*, void>, void*, ulong*, int>)0x1234;
            table->WheelRingsShown = &RingsOff;
            FakeKilnUi.Table = (UiNative.Table2*)table;
            FakeKilnUi.Table->Base.Header.Version = 7;
            // no rings; rings without the switch: shown; from 1168 bytes on the switch answers (off here)
            foreach (var (size, shown) in new[] { (1152u, false), (1160u, true), (1167u, true), (1168u, false), (1176u, false) })
            {
                FakeKilnUi.Table->Base.Header.Size = size;
                UiNative.ResetForTests();
                Assert.Equal(shown, UiNative.WheelRingsShown);
            }
            table->WheelRingsShown = null;
            Assert.True(UiNative.WheelRingsShown);
        }
        finally
        {
            FakeKilnUi.Table = was;
            UiNative.ResetForTests();
            NativeMemory.Free(table);
        }
    }

    [Fact]
    public void ARefusedTreeLeavesNoWheelBehind()
    {
        FakeKilnUi.OpenResult = 1;
        Assert.Null(OpenWheelTree(Summons()));
        FakeKilnUi.OpenResult = 0;
        Assert.NotNull(OpenWheelTree(Summons()));
        Assert.Null(OpenWheelTree(Summons()));  // one at a time
    }

    private static ModContext NewMod() => HostAccess.CreateContext(
        new ModInfo("wheel-" + Guid.NewGuid().ToString("N"), "Wheel test", "1.0.0", Path.GetTempPath()), 42, Path.GetTempPath());

    private static void As(ModContext mod, Action action)
    {
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try { action(); }
        finally { HostAccess.Current = previous; }
    }

    // ---- the definition ----

    [Fact]
    public unsafe void TheTableLayoutMatchesTheHeader()
    {
        // kiln_ui.h: the v2 slots come right after add_swapchain_usage: three unused pre-overlay slots, then four
        var slot = (nuint)sizeof(void*);
        Assert.Equal((nuint)sizeof(UiNative.Table) + 3 * slot, (nuint)((byte*)&FakeKilnUi.Table->IsItemClicked - (byte*)FakeKilnUi.Table));
        Assert.Equal((nuint)sizeof(UiNative.Table) + 7 * slot, (nuint)sizeof(UiNative.Table2));
        Assert.Equal(40, sizeof(UiNative.WheelDef));  // KilnUiWheel: size, flags, title, items, count, hold_key
    }

    [Theory]
    [InlineData(0)]
    public void Empty_wheels_are_refused(int n)
    {
        var entries = Enumerable.Range(0, n).Select(i => "e" + i).ToArray();
        Assert.NotNull(UiWheel.Check(entries, null));
        Assert.Throws<ArgumentException>(() => OpenWheel(entries));
        Assert.Equal(0, FakeKilnUi.OpenCalls);
    }

    [Fact]
    public void BadDefinitionsThrowAndGoodOnesPass()
    {
        Assert.Null(UiWheel.Check(["a"], null));
        Assert.Null(UiWheel.Check(Enumerable.Repeat("x", 64).ToArray(), new UiWheelOptions { HoldKey = UiWheel.HoldShift }));
        Assert.NotNull(UiWheel.Check(null, null));
        Assert.NotNull(UiWheel.Check(["a", null!], null));
        foreach (var vk in new uint[] { 1, 2, 4, 5, 6, 0xA0, 0xA1, 0xA4, 0xA5, 0x100, uint.MaxValue })
        {
            Assert.False(UiWheel.IsValidHoldKey(vk), $"0x{vk:X}");
            Assert.NotNull(UiWheel.Check(["a"], new UiWheelOptions { HoldKey = vk }));
        }
        foreach (var vk in new uint[] { 0, 0x10, 0x11, 0x12, 'Q', 0x20, 0x70, 0xFF })
            Assert.True(UiWheel.IsValidHoldKey(vk), $"0x{vk:X}");
        Assert.Throws<ArgumentException>(() => OpenWheel(["a"], null, new UiWheelOptions { HoldKey = 1 }));
        Assert.Throws<ArgumentException>(() => OpenWheel(["a", null!]));
        Assert.Equal(0, FakeKilnUi.OpenCalls);
    }

    [Fact]
    public void Marshaling_only_copies_the_native_display_prefix_on_UTF8_boundaries()
    {
        var label = new string('x', 255) + "€" + new string('y', 2000);
        using var w = OpenWheel(Enumerable.Repeat(label, 65).ToArray(), options: new() { Title = new string('t', 63) + "€" });
        Assert.NotNull(w);
        Assert.Equal(label, w.Entries[^1]);
        Assert.Equal(new string('x', 255), FakeKilnUi.Labels[^1]);
        Assert.Equal(new string('t', 63), FakeKilnUi.Title);
    }

    [Fact]
    public void The_legacy_constant_remains_usable_without_compiler_diagnostics() =>
        Assert.False(typeof(UiWheel).GetField(nameof(UiWheel.MaxEntries))!.IsDefined(typeof(ObsoleteAttribute), false));

    [Fact]
    public void PagesAreEightEntriesEach()
    {
        Assert.Equal(0, UiWheel.PageCount(0));
        Assert.Equal(1, UiWheel.PageCount(1));
        Assert.Equal(1, UiWheel.PageCount(8));
        Assert.Equal(2, UiWheel.PageCount(9));
        Assert.Equal(3, UiWheel.PageCount(20));
        Assert.Equal(8, UiWheel.PageCount(64));
        Assert.Equal(9, UiWheel.PageCount(65));
        Assert.Equal(268_435_456, UiWheel.PageCount(int.MaxValue));
        Assert.Equal(8, UiWheel.PageEntries);
        Assert.Equal(64, UiWheel.MaxEntries);
    }

    [Fact]
    public void TheNativeSideGetsTheCopiedDefinition()
    {
        var mod = NewMod();
        try
        {
            UiWheel? w = null;
            As(mod, () => w = OpenWheel(["Wolf", "Bear (level 3)", "Föx €"], null,
                new UiWheelOptions { Title = "Pets — tame", HoldKey = UiWheel.HoldShift }));
            Assert.NotNull(w);
            Assert.True(w!.IsOpen);
            Assert.Equal(1, FakeKilnUi.OpenCalls);
            Assert.Equal(["Wolf", "Bear (level 3)", "Föx €"], FakeKilnUi.Labels);
            Assert.Equal("Pets — tame", FakeKilnUi.Title);
            Assert.Equal(0x10u, FakeKilnUi.Hold);
            Assert.Equal(3u, FakeKilnUi.Count);
            Assert.Equal(42ul, FakeKilnUi.OpenOwner);  // the calling mod's native owner
            Assert.Equal(["Wolf", "Bear (level 3)", "Föx €"], w.Entries);
            Assert.True(UiWheel.IsAnyOpen);
            w.Close();
        }
        finally { mod.Retire(); }
    }

    [Fact]
    public void UiOpenWheelAndOpenWheelTreeAreTheSameCalls()
    {
        var ui = typeof(UiWheel).Assembly.GetType("Kiln.Ui")!;
        var wrapper = ui.GetMethod("OpenWheel")!;  // one method: a released name gains no overload
        var w = (UiWheel?)wrapper.Invoke(null, [new[] { "a", "b" }, null, new UiWheelOptions { Title = "T" }]);
        Assert.NotNull(w);
        Assert.Equal(["a", "b"], FakeKilnUi.Labels);
        Assert.Equal("T", FakeKilnUi.Title);
        w!.Close();
        // and the one with entries (1.0)
        wrapper = ui.GetMethod("OpenWheelTree")!;
        w = (UiWheel?)wrapper.Invoke(null, [Summons(), null, new UiWheelOptions { Title = "S" }]);
        Assert.NotNull(w);
        Assert.Equal(8, FakeKilnUi.Labels.Length);
        Assert.Equal("S", FakeKilnUi.Title);
        w!.Close();
    }

    [Fact]
    public void NoTitleAndNoHoldKeyAreEmptyAndZero()
    {
        var w = OpenWheel(["only"]);
        Assert.NotNull(w);
        Assert.Equal("", FakeKilnUi.Title);
        Assert.Equal(0u, FakeKilnUi.Hold);
        Assert.Equal(["only"], FakeKilnUi.Labels);
        w!.Close();
    }

    [Fact]
    public void More_than_sixty_four_entries_all_arrive()
    {
        var entries = Enumerable.Range(0, 65).Select(i => $"entry {i}").ToArray();
        var w = OpenWheel(entries);
        Assert.NotNull(w);
        Assert.Equal(entries, FakeKilnUi.Labels);
        w!.Close();
    }

    // ---- results ----

    [Fact]
    public async Task APickRunsTheCallbackOnceAndCompletesResult()
    {
        var picks = new List<int>();
        var w = OpenWheel(["a", "b", "c"], picks.Add)!;
        Assert.False(w.Result.IsCompleted);
        Native(2);
        Assert.Equal([2], picks);
        Assert.False(w.IsOpen);
        Assert.Equal(2, await w.Result);
        Native(1);  // a second call from the native side does nothing
        Assert.Equal([2], picks);
        Assert.False(FakeKilnUi.Active == false && w.IsOpen);
    }

    [Fact]
    public async Task ACancelIsMinusOne()
    {
        var picks = new List<int>();
        var w = OpenWheel(["a", "b"], picks.Add)!;
        Native(-1);
        Assert.Equal([UiWheel.Cancelled], picks);
        Assert.Equal(-1, await w.Result);
    }

    [Fact]
    public async Task AnIndexOutsideTheEntriesIsACancel()
    {
        var picks = new List<int>();
        var w = OpenWheel(["a", "b"], picks.Add)!;
        Native(5);
        Assert.Equal([UiWheel.Cancelled], picks);
        Assert.Equal(-1, await w.Result);
    }

    [Fact]
    public async Task CloseEndsItWithoutTheCallback()
    {
        var picks = new List<int>();
        var w = OpenWheel(["a", "b"], picks.Add)!;
        w.Close();
        Assert.False(w.IsOpen);
        Assert.Equal(1, FakeKilnUi.CloseCalls);
        Assert.Equal(FakeKilnUi.Handle, FakeKilnUi.ClosedHandle);
        Assert.Equal(-1, await w.Result);
        Assert.Empty(picks);
        w.Close();
        w.Dispose();
        Assert.Equal(1, FakeKilnUi.CloseCalls);  // nothing more to close
        // a callback that was already on its way is ignored
        Native(1);
        Assert.Empty(picks);
        Assert.Equal(-1, await w.Result);
    }

    [Fact]
    public async Task DisposeIsClose()
    {
        UiWheel w;
        using (w = OpenWheel(["a"])!) Assert.True(w.IsOpen);
        Assert.False(w.IsOpen);
        Assert.Equal(-1, await w.Result);
        Assert.False(FakeKilnUi.Active);
    }

    [Fact]
    public void ACallbackFromAnEarlierWheelIsIgnored()
    {
        var first = new List<int>();
        var second = new List<int>();
        var a = OpenWheel(["a", "b"], first.Add)!;
        var old = FakeKilnUi.Snapshot();
        a.Close();
        var b = OpenWheel(["c", "d"], second.Add)!;
        FakeKilnUi.NativeOf(old, 1);  // the first wheel's serial
        Assert.Empty(first);
        Assert.Empty(second);
        Assert.True(b.IsOpen);
        Native(0);
        Assert.Equal([0], second);
    }

    [Fact]
    public void AWheelCanOpenFromItsOwnCallback()
    {
        UiWheel? next = null;
        var w = OpenWheel(["a", "b"], pick => next = OpenWheel(["sub " + pick], null))!;
        FakeKilnUi.Active = false;  // kiln.ui closes the wheel before it calls back
        Native(1);
        Assert.NotNull(next);
        Assert.Equal(["sub 1"], FakeKilnUi.Labels);
        Assert.True(next!.IsOpen);
        Assert.False(w.IsOpen);
        next.Close();
    }

    [Fact]
    public void ACallbackRunsAsItsModAndAThrowDoesNotLoseTheResult()
    {
        var mod = NewMod();
        try
        {
            ModContext? seen = null;
            UiWheel? w = null;
            As(mod, () => w = OpenWheel(["a", "b"], _ =>
            {
                seen = HostAccess.Current;
                throw new InvalidOperationException("mod bug");
            }));
            Native(1);
            Assert.Same(mod, seen);
            Assert.Equal(1, w!.Result.Result);  // still completed
        }
        finally { mod.Retire(); }
    }

    // ---- one at a time, refusals, no overlay ----

    [Fact]
    public void OnlyOneWheelAtATime()
    {
        var w = OpenWheel(["a"])!;
        Assert.Null(OpenWheel(["b"]));
        Assert.Equal(1, FakeKilnUi.OpenCalls);  // refused before kiln.ui was asked
        w.Close();
        var again = OpenWheel(["b"]);
        Assert.NotNull(again);
        again!.Close();
    }

    [Fact]
    public void AnotherModsWheelRefusesToo()
    {
        FakeKilnUi.Active = true;  // some other mod's wheel, opened natively
        Assert.Null(OpenWheel(["a"]));
        Assert.Equal(1, FakeKilnUi.OpenCalls);
        Assert.True(UiWheel.IsAnyOpen);
        FakeKilnUi.Active = false;
        var w = OpenWheel(["a"]);
        Assert.NotNull(w);  // the refusal left nothing behind
        w!.Close();
    }

    [Theory]
    [InlineData(3)]  // KILN_ERR_UNAVAILABLE: the Kiln menu is open, or no window yet
    [InlineData(1)]  // KILN_ERR_INVALID_ARGUMENT
    public void WhenKilnUiRefusesNothingIsLeftBehind(int rc)
    {
        FakeKilnUi.OpenResult = rc;
        Assert.Null(OpenWheel(["a"]));
        FakeKilnUi.OpenResult = 0;
        var w = OpenWheel(["a"]);
        Assert.NotNull(w);
        w!.Close();
    }

    [Fact]
    public void WithoutAV2KilnUiThereIsNoWheel()
    {
        FakeKilnUi.Install(version: 1, full: false);  // an older core: the table ends before the v2 slots
        UiNative.ResetForTests();
        Assert.False(UiWheel.Available);
        Assert.Null(OpenWheel(["a"]));
        Assert.False(UiWheel.IsAnyOpen);
        Assert.Equal(0, FakeKilnUi.OpenCalls);
        Assert.True(UiNative.Available);  // the rest of Kiln.Ui keeps working
        var ui = new UiDraw();
        Assert.False(ui.ItemClicked(UiMouseButton.Right));
    }

    [Fact]
    public void WithoutKilnUiThereIsNoWheelAndNothingThrows()
    {
        Backend.Current = _previous;
        UiNative.ResetForTests();
        Assert.False(UiWheel.Available);
        Assert.Null(OpenWheel(["a"]));
        Assert.False(UiWheel.IsAnyOpen);
    }

    // ---- the owning mod unloading ----

    [Fact]
    public async Task AModThatUnloadsWithAWheelOpenClosesIt()
    {
        var mod = NewMod();
        var picks = new List<int>();
        UiWheel? w = null;
        As(mod, () => w = OpenWheel(["a", "b"], picks.Add));
        Assert.True(w!.IsOpen);
        mod.Retire();
        Assert.False(w.IsOpen);
        Assert.Equal(1, FakeKilnUi.CloseCalls);
        Assert.Equal(-1, await w.Result);
        Assert.Empty(picks);
        Assert.False(FakeKilnUi.Active);
    }

    [Fact]
    public void AnotherModsUnloadLeavesTheWheelAlone()
    {
        var owner = NewMod();
        var other = NewMod();
        UiWheel? w = null;
        As(owner, () => w = OpenWheel(["a"]));
        As(other, () => { });
        other.Retire();
        Assert.True(w!.IsOpen);
        Assert.Equal(0, FakeKilnUi.CloseCalls);
        owner.Retire();
        Assert.False(w.IsOpen);
    }

    [Fact]
    public void ALateCallOpensNoWheelOfEitherKind()
    {
        foreach (var open in new Func<UiWheel?>[] { () => OpenWheel(["a"]), () => OpenWheelTree(Summons()), () => OpenWheelTree([new() { Label = "a" }]) })
        {
            // the unloaded mod's own thread, a timer or an await: nothing opens, not even as Kiln's own, and nothing is thrown
            var answers = new List<UiWheel?>();
            LateCalls.LateCall(NewMod(), () => { var w = open(); lock (answers) answers.Add(w); },
                () => (FakeKilnUi.OpenCalls, FakeKilnUi.TreeCalls, UiWheel.IsAnyOpen), LateCallShapes.NullUnderFlow, refused: static _ => false);
            Assert.Null(Assert.Single(answers));
        }
        // the retired instance's own call keeps its refusal, for the tree as for the labels
        var mod = NewMod();
        mod.Retire();
        As(mod, () => Assert.Throws<InvalidOperationException>(() => OpenWheelTree(Summons())));
        Assert.Equal(0, FakeKilnUi.TreeCalls);
    }

    [Fact]
    public void ARetiredModCannotOpenAWheel()
    {
        var mod = NewMod();
        mod.Retire();
        As(mod, () => Assert.Throws<InvalidOperationException>(() => OpenWheel(["a"])));
        Assert.Equal(0, FakeKilnUi.OpenCalls);
        Assert.False(UiWheel.IsAnyOpen);
    }

    // ---- right clicks ----

    [Fact]
    public void ItemClickedAsksKilnUiForTheButton()
    {
        var ui = new UiDraw();
        Assert.False(ui.ItemClicked(UiMouseButton.Right));
        FakeKilnUi.RightDown = true;
        Assert.True(ui.ItemClicked(UiMouseButton.Right));
        Assert.False(ui.ItemClicked());  // left by default
        Assert.False(ui.ItemClicked(UiMouseButton.Middle));
    }
}
