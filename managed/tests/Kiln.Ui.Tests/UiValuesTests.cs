// SPDX-License-Identifier: MIT
// Ui.Values against a fake kiln.ui.values table: the error rule (ArgumentException, KilnUnavailableException, a refused
// registration as a result), the bridge from a native provider call to a managed provider and back (edits, labels,
// refusals, faults), and the events made from the native change records. The native publication rules themselves
// (Added/Updated/Removed after two absent frames, one Reset per session change, eviction order) are the host test's:
// native/core/tests/ui_values_test.cpp.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.FakeUi;
using Xunit;

namespace UiValuesTestSuite;

internal static unsafe class FakeUiValues
{
    public static UiValuesNative.Table* Table;
    public static UiValuesNative.TextOps* Ops;
    public static int SubscribeRc;
    public static uint SubscribeOk = 1, SubscribeReason;
    public static readonly List<(ulong Owner, uint Kind, uint Item, nint Fn, nint User)> Subscribed = [];
    public static readonly List<ulong> Unsubscribed = [];
    public static nint ChangeFn;
    public static ulong ChangeOwner;
    public static ulong NextHandle = 100;
    public static readonly Dictionary<ulong, string> Texts = [];
    public static int InternRc;
    public static UiValuesNative.SlotsFrame SlotsMeta;
    public static UiValuesNative.VisibleSlot[] SlotList = [];
    public static readonly List<(ulong Session, ulong Frame, uint Capacity)> Copies = [];
    public static nint SlotsFn;
    public static nint LinesFn;
    public static nint LinesUser;
    public static uint NativeLinesFlags;
    public const uint PlainValues = uint.MaxValue;  // ValuesFlags when the provider came in through tooltip_values (no flags)
    public static uint ValuesFlags = PlainValues;
    public static uint BarFlags = PlainValues;  // subscribe_flags' flags of the last bar registration (PlainValues: subscribe)
    public static byte NativeLinesOn;
    public static nint ValuesFn, ValuesUser;
    public static nint PerksFn, PerksUser;  // tooltip_perks (Kiln-internal, 0.2.0-dev.33.3)
    public static uint PerksItem, PerksFlags;
    public static uint ShownMask;
    public static int ShownRc;
    public static uint OpenOk;
    public static int Opens, Closes;
    public static nint SlotsUser;
    public static UiValuesNative.TooltipDetails? Details;
    public static Action? AfterRegistration;
    public static Action? AfterOpen;
    public static readonly HashSet<ulong> RevokedOwners = [];  // owners native refuses (KILN_ERR_REVOKED), as a retired mod's
    public static nint Caps;

    public static void Install()
    {
        Free();
        // room for every appended slot (Gem Forge snapshot, gems.sockets, gem sources, tooltips); the header says which ones are there
        Table = (UiValuesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(UiValuesNative.StatsTable));
        Table->Header = new ServiceHeader { Size = (uint)sizeof(UiValuesNative.Table), Version = 1 };
        Table->Subscribe = &Subscribe;
        Table->Unsubscribe = &Unsubscribe;
        Table->SubscribeChanges = &SubscribeChanges;
        Table->CopySlots = &CopySlots;
        Table->TooltipLines = &TooltipLines;
        Table->OpenTooltipDetails = &OpenDetails;
        Table->CloseTooltipDetails = &CloseDetails;
        Table->GetTooltipDetails = &GetDetails;
        Table->RefreshTooltipDetails = &OpenDetails;
        Table->SubscribeSlots = &SubscribeSlots;
        var tooltip = (UiValuesNative.TooltipTable*)Table;  // present once a test raises Header.Size to the tooltip table
        tooltip->TooltipLinesNative = &TooltipLinesNative;
        tooltip->TooltipValues = &TooltipValues;
        tooltip->TooltipNativeState = &TooltipNativeState;
        var flagged = (UiValuesNative.TooltipFlagsTable*)Table;  // present once a test raises Header.Size to the flags table (kiln#249)
        flagged->TooltipValuesFlags = &TooltipValuesFlagsFn;
        var bars = (UiValuesNative.BarFlagsTable*)Table;  // present once a test raises Header.Size to the bar flags table (kiln#249)
        bars->SubscribeFlags = &SubscribeFlags;
        var perks = (UiValuesNative.PerksTable*)Table;  // present once a test raises Header.Size to the perks table
        perks->TooltipPerks = &TooltipPerks;
        perks->TooltipPerksShown = &TooltipPerksShown;
        PerksFn = PerksUser = 0;
        PerksItem = PerksFlags = ShownMask = 0;
        ShownRc = 0;
        NativeLinesFlags = 0;
        ValuesFlags = PlainValues;
        BarFlags = PlainValues;
        NativeLinesOn = 0;
        Ops = (UiValuesNative.TextOps*)NativeMemory.AllocZeroed((nuint)sizeof(UiValuesNative.TextOps));
        Ops->Size = (uint)sizeof(UiValuesNative.TextOps);
        Ops->Version = 1;
        Ops->Intern = &Intern;
        Ops->Resolve = &Resolve;
        SubscribeRc = 0;
        SubscribeOk = 1;
        SubscribeReason = 0;
        InternRc = 0;
        Details = null;
        AfterRegistration = null;
        AfterOpen = null;
        Caps = 0;
        ChangeFn = 0;
        ChangeOwner = 0;
        lock (Subscribed) Subscribed.Clear();
        lock (Unsubscribed) Unsubscribed.Clear();
        lock (Texts) Texts.Clear();
    }

    public static void Free()
    {
        RevokedOwners.Clear();
        if (Table != null) NativeMemory.Free(Table);
        if (Ops != null) NativeMemory.Free(Ops);
        Table = null;
        Ops = null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SubscribeFlags(ulong owner, uint kind, uint item, uint flags,
        delegate* unmanaged[Cdecl]<UiValuesNative.ProviderContext*, UiValuesNative.ItemView*, UiValuesNative.BarValue*, UiValuesNative.BarEdit*, void*, int> fn,
        void* user, UiValuesNative.Registration* r)
    {
        lock (Subscribed) Subscribed.Add((owner, kind, item, (nint)fn, (nint)user));
        BarFlags = flags;
        r->Ok = 1;
        r->Handle = NextHandle++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe(ulong owner, uint kind, uint item,
        delegate* unmanaged[Cdecl]<UiValuesNative.ProviderContext*, UiValuesNative.ItemView*, UiValuesNative.BarValue*, UiValuesNative.BarEdit*, void*, int> fn,
        void* user, UiValuesNative.Registration* r)
    {
        BarFlags = PlainValues;
        lock (Subscribed) Subscribed.Add((owner, kind, item, (nint)fn, (nint)user));
        r->Ok = SubscribeRc == 0 ? SubscribeOk : 0;
        r->Reason = SubscribeReason;
        r->Handle = SubscribeRc == 0 && SubscribeOk != 0 ? NextHandle++ : 0;
        AfterRegistration?.Invoke();
        return SubscribeRc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unsubscribe(ulong h)
    {
        lock (Unsubscribed) Unsubscribed.Add(h);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SubscribeChanges(ulong owner, delegate* unmanaged[Cdecl]<UiValuesNative.ValueChange*, void*, void> fn,
        void* user, UiValuesNative.Registration* r)
    {
        ChangeFn = (nint)fn;
        ChangeOwner = owner;
        r->Ok = 1;
        r->Handle = NextHandle++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CopySlots(ulong owner, ulong session, ulong frame, UiValuesNative.SlotsFrame* f, UiValuesNative.VisibleSlot* s,
        uint capacity, uint* required)
    {
        if (RevokedOwners.Contains(owner)) return UiValuesNative.Revoked;
        lock (Copies) Copies.Add((session, frame, capacity));
        var size = f->Size;
        *f = SlotsMeta;
        f->Size = size;
        *required = SlotsMeta.Count;
        if (capacity < SlotsMeta.Count) return UiValuesNative.BufferTooSmall;
        for (var i = 0; i < SlotsMeta.Count; i++) s[i] = SlotList[i];
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TooltipLines(ulong owner, uint item,
        delegate* unmanaged[Cdecl]<UiValuesNative.ProviderContext*, UiValuesNative.ItemView*, UiValuesNative.LineWriter*, void*, int> fn,
        void* user, UiValuesNative.Registration* r)
    {
        LinesFn = (nint)fn;
        LinesUser = (nint)user;
        r->Ok = 1;
        r->Handle = NextHandle++;
        AfterRegistration?.Invoke();
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TooltipLinesNative(ulong owner, uint item, uint flags,
        delegate* unmanaged[Cdecl]<UiValuesNative.ProviderContext*, UiValuesNative.ItemView*, UiValuesNative.LineWriter*, void*, int> fn,
        void* user, UiValuesNative.Registration* r)
    {
        LinesFn = (nint)fn;
        LinesUser = (nint)user;
        NativeLinesFlags = flags;
        r->Ok = 1;
        r->Handle = NextHandle++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TooltipValues(ulong owner, uint item,
        delegate* unmanaged[Cdecl]<UiValuesNative.ProviderContext*, UiValuesNative.ItemView*, float*, void*, int> fn,
        void* user, UiValuesNative.Registration* r)
    {
        ValuesFn = (nint)fn;
        ValuesUser = (nint)user;
        ValuesFlags = PlainValues;
        r->Ok = 1;
        r->Handle = NextHandle++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TooltipPerks(ulong owner, uint item, uint flags,
        delegate* unmanaged[Cdecl]<UiValuesNative.ProviderContext*, UiValuesNative.ItemView*, UiValuesNative.PerkSlots*, void*, int> fn,
        void* user, UiValuesNative.Registration* r)
    {
        PerksFn = (nint)fn;
        PerksUser = (nint)user;
        PerksItem = item;
        PerksFlags = flags;
        r->Ok = 1;
        r->Handle = NextHandle++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TooltipPerksShown(uint* mask)
    {
        *mask = ShownRc == 0 ? ShownMask : 0;
        return ShownRc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TooltipValuesFlagsFn(ulong owner, uint item, uint flags,
        delegate* unmanaged[Cdecl]<UiValuesNative.ProviderContext*, UiValuesNative.ItemView*, float*, void*, int> fn,
        void* user, UiValuesNative.Registration* r)
    {
        ValuesFn = (nint)fn;
        ValuesUser = (nint)user;
        ValuesFlags = flags;
        r->Ok = 1;
        r->Handle = NextHandle++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TooltipNativeState(UiValuesNative.TooltipNativeState* s)
    {
        s->LinesOn = NativeLinesOn;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OpenDetails(ulong owner, UiValuesNative.TooltipOpen* o)
    {
        if (RevokedOwners.Contains(owner)) return UiValuesNative.Revoked;
        Opens++;
        o->Ok = OpenOk;
        o->Reason = OpenOk != 0 ? 0 : UiValuesNative.ReasonNoTooltip;
        o->Session = 7;
        o->SourceFrame = 1201;
        AfterOpen?.Invoke();
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CloseDetails(ulong owner)
    {
        Closes++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetDetails(ulong owner, uint which, UiValuesNative.TooltipDetails* d)
    {
        if (Details is { } details) { *d = details; return 0; }
        d->Ok = OpenOk;
        d->Item = 0xAA;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SubscribeSlots(ulong owner, delegate* unmanaged[Cdecl]<UiValuesNative.SlotsFrame*, UiValuesNative.VisibleSlot*, uint, void*, void> fn,
        void* user, UiValuesNative.Registration* r)
    {
        SlotsFn = (nint)fn;
        SlotsUser = (nint)user;
        r->Ok = 1;
        r->Handle = NextHandle++;
        AfterRegistration?.Invoke();
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Intern(UiValuesNative.ProviderContext* c, NativeStr s, ulong* id)
    {
        if (InternRc != 0) return InternRc;
        lock (Texts)
        {
            var text = s.ToString();
            var n = (ulong)Texts.Count + 0x5554_0000_0000_0001;
            Texts[n] = text;
            *id = n;
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Resolve(UiValuesNative.ProviderContext* c, ulong id, NativeStr* out_)
    {
        lock (Texts)
            if (!Texts.TryGetValue(id, out _)) return 2;
        return 2;  // tests resolve through FakeUiValues.Texts; the bridge only shows the label
    }

    public sealed class Backend(HashSet<string> features) : IKilnBackend
    {
        public readonly List<string> Logs = [];
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => features.Contains(name);
        public void Log(ulong owner, LogLevel level, string text) { lock (Logs) Logs.Add($"{level}: {text}"); }
        public bool TableHidden;
        public nint ItemDetail;  // kiln.ui.item_detail's table, when a test gives one
        public nint Service(string name, uint minVersion) => name == UiValuesNative.Service && !TableHidden ? (nint)Table :
            name == UiItemDetailNative.Service ? ItemDetail :
            name == "kiln.ui" ? (nint)FakeUiTable.Table : name == "kiln.caps" ? Caps : name == "kiln.types" ? FakeHudTypes.DefaultTable : 0;
        public ulong OwnerCreate(string id) => 99;
    }
}

// A registry with sigdb rows, rather than HasFeature's offline claims: managed lowering must be observable here.
internal sealed unsafe class ValuesCaps : IDisposable
{
    private static readonly Dictionary<string, Capabilities.CapRow> Core = [];
    private static readonly Dictionary<string, Capabilities.CapRow> Reports = [];
    private static readonly List<nint> Strings = [];
    private static ulong _generation;
    private readonly Capabilities.CapsTable* _table;
    private static NativeStr Text(string value)
    {
        var ptr = Marshal.StringToCoTaskMemUTF8(value);
        Strings.Add(ptr);
        return new NativeStr { Ptr = (byte*)ptr, Len = (nuint)System.Text.Encoding.UTF8.GetByteCount(value) };
    }
    public ValuesCaps()
    {
        Core.Clear(); Reports.Clear(); _generation = 1;
        foreach (var name in UiCaps.ValueFeatures)
            Core[name] = new Capabilities.CapRow { Size = (uint)sizeof(Capabilities.CapRow), State = 1, Name = Text(name), Source = Text("sigdb") };
        _table = (Capabilities.CapsTable*)NativeMemory.AllocZeroed((nuint)sizeof(Capabilities.CapsTable));
        *_table = new Capabilities.CapsTable { Header = new ServiceHeader { Size = (uint)sizeof(Capabilities.CapsTable), Version = 1 },
            Count = &Count, At = &At, Find = &Find, Report = &Report, Subscribe = &Subscribe, Generation = &Generation };
        FakeUiValues.Caps = (nint)_table;
        Capabilities.Reset();
    }
    private static Dictionary<string, Capabilities.CapRow> Rows() => Core.Concat(Reports).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.Last().Value);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Count() => (uint)Rows().Count;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int At(uint index, Capabilities.CapRow* row) { *row = Rows().Values.ElementAt((int)index); return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Find(NativeStr name, Capabilities.CapRow* row)
    {
        if (!Rows().TryGetValue(name.ToString(), out var found)) return 2;
        *row = found; return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Report(ulong owner, NativeStr name, uint state, uint reason, NativeStr text)
    {
        var key = name.ToString();
        if (state == 1 && Core.ContainsKey(key)) Reports.Remove(key);
        else Reports[key] = new Capabilities.CapRow { Size = (uint)sizeof(Capabilities.CapRow), State = state, Reason = reason,
            Name = Text(key), Text = Text(text.ToString()), Source = Text("capabilities") };
        ++_generation; return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe(ulong owner, delegate* unmanaged[Cdecl]<Capabilities.CapRow*, uint, void*, void> fn, void* user, ulong* handle) { *handle = 1; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong Generation() => _generation;
    public void Dispose()
    {
        FakeUiValues.Caps = 0; Capabilities.Reset(); NativeMemory.Free(_table);
        foreach (var ptr in Strings) Marshal.FreeCoTaskMem(ptr);
        Strings.Clear(); Core.Clear(); Reports.Clear();
    }
}

// Loaded into a collectible mod context by the AnyThread ownership regression.
public static class CollectibleValuesCallbacks
{
    public static UiBarProvider Value() => (in UiValueContext c, in UiItemView v, UiBarValue a) => UiProviderDecision.Pass;
    public static UiTooltipProvider Lines() => (in UiValueContext c, in UiItemView v) => UiTooltipDecision.None;
    public static Action<VisibleSlotsResult> Slots() => _ => { };
}

[Collection(UiSerial.Name)]
public sealed unsafe class UiValuesTests : IDisposable
{
    private readonly IKilnBackend _previous;
    private readonly FakeUiValues.Backend _backend;
    private static readonly string[] AllRows =
        ["ui.values.detail", "ui.values.slot", "ui.values.held", "ui.values.hud", "ui.values.tooltip_lines", "ui.slots.inspect", "ui.gemforge.inspect"];

    public UiValuesTests()
    {
        _previous = Backend.Current;
        FakeUiValues.Install();
        _backend = new FakeUiValues.Backend(new HashSet<string>(AllRows));
        Backend.Current = _backend;
        UiValuesNative.ResetForTests();
        UiValueBridge.ResetForTests();
        UiValueEvents.ResetForTests();
        UiSlotsBridge.ResetForTests();
        UiSlotsBridge.Now = () => 10_000;
        UiTooltipBridge.ResetForTests();
        UiTooltipBridge.Viewport = () => (1920, 1080, 1);
        FakeUiValues.OpenOk = 1;
        FakeUiValues.Opens = FakeUiValues.Closes = 0;
        Events.Reset();
    }

    public void Dispose()
    {
        UiTooltipBridge.ResetForTests();
        UiSlotsBridge.Now = () => Environment.TickCount64;
        Events.Reset();
        UiValueBridge.ResetForTests();
        UiValueEvents.ResetForTests();
        Backend.Current = _previous;
        UiValuesNative.ResetForTests();
        FakeUiValues.Free();
    }

    private static UiValuesNative.GemForgeFrame GemMeta;
    private static UiValuesNative.GemForgeCandidate[] GemRows = [];
    private static nint GemFn, GemUser;
    private static int GemCopies;
    private static readonly List<(ulong Session, ulong Frame)> GemPins = [];

    private static void PrimeGemForge(int count = 2)
    {
        var t = (UiValuesNative.GemForgeTable*)FakeUiValues.Table;
        t->Base.Header.Size = (uint)sizeof(UiValuesNative.GemForgeTable);
        t->CopyGemForge = &CopyGemForge;
        t->SubscribeGemForge = &SubscribeGemForge;
        GemMeta = new() { Size = 200, Ok = 1, Count = (uint)count, LocalPlayer = 77, Mode = 3,
            HasSelectedRow = 1, SelectedPage = 42, SelectedIndex = 2,
            Session = 5, Frame = 7, Generation = 9, CaptureMs = 10_000 };
        GemRows = Enumerable.Range(0, count).Select(i => new UiValuesNative.GemForgeCandidate
        {
            Size = 376, Index = (uint)i, HasWeaponCarrier = i == 0 ? 1u : 0u,
            SourceRow = new() { Size = 120, Item = 220, InventoryPage = 42, SlotIndex = 2 },
            DisplayedGem = new() { Size = 120, Item = 110, InventoryPage = 700, SlotIndex = 0 },
            WeaponCarrier = new() { Size = 120, Item = 220, ClientEntity = 700 },
        }).ToArray();
        GemCopies = 0; GemPins.Clear(); GemFn = GemUser = 0;
        UiGemForgeBridge.Now = () => 10_000;
        UiGemForgeBridge.ResetForTests();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CopyGemForge(ulong owner, ulong session, ulong frame, UiValuesNative.GemForgeFrame* m,
        UiValuesNative.GemForgeCandidate* rows, uint capacity, uint* required)
    {
        if (FakeUiValues.RevokedOwners.Contains(owner)) return UiValuesNative.Revoked;
        GemCopies++; GemPins.Add((session, frame)); *m = GemMeta; *required = GemMeta.Count;
        if (capacity < GemMeta.Count) return UiValuesNative.BufferTooSmall;
        for (var i = 0; i < GemMeta.Count; i++) rows[i] = GemRows[i];
        return UiValuesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SubscribeGemForge(ulong owner,
        delegate* unmanaged[Cdecl]<UiValuesNative.GemForgeFrame*, UiValuesNative.GemForgeCandidate*, uint, void*, void> fn,
        void* user, UiValuesNative.Registration* r)
    {
        GemFn = (nint)fn; GemUser = (nint)user; r->Ok = 1; r->Handle = FakeUiValues.NextHandle++;
        FakeUiValues.AfterRegistration?.Invoke();
        return UiValuesNative.Ok;
    }

    [Fact]
    public void GemForge_reads_immutable_typed_rows_and_pins_a_resized_copy()
    {
        PrimeGemForge(70);
        var result = Ui.Values.GemForgeCandidates();
        Assert.True(result.Ok); var snapshot = result.Snapshot!;
        Assert.Equal(70, snapshot.Candidates.Count); Assert.Equal(2, GemCopies);
        Assert.Equal((5ul, 7ul), GemPins[1]);
        Assert.Equal(9ul, snapshot.Generation); Assert.Equal((byte)3, snapshot.Mode);
        Assert.Equal(SlotId.Of(new EntityId(42), 2), snapshot.SelectedRow);
        Assert.Equal(new ItemId(220), snapshot.Candidates[0].SourceRow.Item);
        Assert.Equal(new EntityId(700), snapshot.Candidates[0].DisplayedGem.InventoryPage);
        Assert.Equal(new EntityId(700), snapshot.Candidates[0].WeaponCarrier!.Value.ClientEntity);
        Assert.Null(snapshot.Candidates[1].WeaponCarrier);
        Assert.Throws<NotSupportedException>(() => ((IList<GemForgeCandidate>)snapshot.Candidates).Clear());
        GemRows[0].DisplayedGem.Item = 999;
        Assert.Equal(new ItemId(110), snapshot.Candidates[0].DisplayedGem.Item);
    }

    [Fact]
    public void GemForge_enforces_capability_and_size_guard_without_breaking_old_values()
    {
        PrimeGemForge();
        Backend.Current = new FakeUiValues.Backend(["ui.slots.inspect"]);
        Assert.Equal("ui.gemforge.inspect", Assert.Throws<KilnUnavailableException>(() => Ui.Values.GemForgeCandidates()).Capability);
        Assert.Throws<KilnUnavailableException>(() => Ui.Values.SubscribeGemForgeCandidates(_ => { }));
        Assert.Equal(0, GemCopies);
        Backend.Current = _backend;
        FakeUiValues.Table->Header.Size = 88;
        Assert.NotEqual(0, (nint)UiValuesNative.T);
        FakeUiValues.SlotsMeta = new() { Size = 120, Ok = 0 };
        Assert.False(Ui.Values.Slots().Ok);
        Assert.Throws<KilnUnavailableException>(() => Ui.Values.GemForgeCandidates());
        Assert.Equal(0, GemCopies);
    }

    [Fact]
    public void GemForge_invalidations_and_age_never_expose_old_rows()
    {
        PrimeGemForge();
        GemMeta.Ok = 0; GemMeta.Count = 0; GemMeta.Reason = UiValuesNative.ReasonStaleFrame;
        Assert.False(Ui.Values.GemForgeCandidates().Ok);
        Assert.Null(Ui.Values.GemForgeCandidates().Snapshot);
        GemMeta.Ok = 1; GemMeta.Count = 2; GemMeta.CaptureMs = 8999;
        Assert.False(Ui.Values.GemForgeCandidates().Ok);
        GemMeta.CaptureMs = 10001;
        Assert.False(Ui.Values.GemForgeCandidates().Ok);
        GemMeta.CaptureMs = 10000; GemMeta.Count = 4097;
        Assert.False(Ui.Values.GemForgeCandidates().Ok);
    }

    [Fact]
    public void GemForge_subscription_delivers_unavailable_and_disposes_with_owner()
    {
        PrimeGemForge(); var got = new List<GemForgeCandidatesResult>();
        var reg = Ui.Values.SubscribeGemForgeCandidates(got.Add);
        var fn = (delegate* unmanaged[Cdecl]<UiValuesNative.GemForgeFrame*, UiValuesNative.GemForgeCandidate*, uint, void*, void>)GemFn;
        var meta = GemMeta;
        fixed (UiValuesNative.GemForgeCandidate* rows = GemRows) fn(&meta, rows, 2, (void*)GemUser);
        Assert.True(Assert.Single(got).Ok);
        meta.Ok = 0; meta.Count = 0;
        fn(&meta, null, 0, (void*)GemUser);
        Assert.False(got[1].Ok); Assert.Null(got[1].Snapshot);
        reg.Dispose(); reg.Dispose();
        fn(&meta, null, 0, (void*)GemUser);
        Assert.Equal(2, got.Count); Assert.Contains(reg.Handle, FakeUiValues.Unsubscribed);
        Assert.Throws<ArgumentNullException>(() => Ui.Values.SubscribeGemForgeCandidates(null!));
    }

    [Fact]
    public void GemForge_rejects_a_short_selected_weapon_record()
    {
        PrimeGemForge(); GemMeta.HasSelectedWeapon = 1;
        Assert.False(Ui.Values.GemForgeCandidates().Ok);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GemForge_owner_retirement_removes_callback_even_during_registration(bool race)
    {
        PrimeGemForge();
        var mod = HostAccess.CreateContext(new ModInfo("gemforge-unload", "Unload", "1.0.0", Path.GetTempPath()),
            73, Path.GetTempPath());
        if (race) FakeUiValues.AfterRegistration = mod.Retire;
        var previous = HostAccess.Current; HostAccess.Current = mod;
        var calls = 0;
        UiValueRegistration reg;
        try { reg = Ui.Values.SubscribeGemForgeCandidates(_ => calls++); }
        finally { HostAccess.Current = previous; FakeUiValues.AfterRegistration = null; }
        mod.Retire();
        var fn = (delegate* unmanaged[Cdecl]<UiValuesNative.GemForgeFrame*, UiValuesNative.GemForgeCandidate*, uint, void*, void>)GemFn;
        var meta = GemMeta;
        fixed (UiValuesNative.GemForgeCandidate* rows = GemRows) fn(&meta, rows, 2, (void*)GemUser);
        Assert.Equal(0, calls); Assert.Contains(reg.Handle, FakeUiValues.Unsubscribed);
    }

    [Fact]
    public void The_native_records_have_the_C_layout()
    {
        Assert.Equal(104, sizeof(UiValuesNative.GemForgeTable));
        Assert.Equal(200, sizeof(UiValuesNative.GemForgeFrame));
        Assert.Equal(376, sizeof(UiValuesNative.GemForgeCandidate));
        Assert.Equal(120, sizeof(UiValuesNative.ItemView));
        Assert.Equal(32, sizeof(UiValuesNative.BarValue));
        Assert.Equal(32, sizeof(UiValuesNative.BarEdit));
        Assert.Equal(56, sizeof(UiValuesNative.ProviderContext));
        Assert.Equal(24, sizeof(UiValuesNative.Registration));
        Assert.Equal(56, sizeof(UiValuesNative.Identity));
        Assert.Equal(200, sizeof(UiValuesNative.ValueChange));
        Assert.Equal(88, sizeof(UiValuesNative.Table));
        Assert.Equal(320, sizeof(UiValuesNative.TooltipDetails));
        Assert.Equal(296, sizeof(UiValuesNative.LineWriter));  // append_line appended in 0.2.0-dev.29.19
        Assert.Equal(280, (int)Marshal.OffsetOf<UiValuesNative.LineWriter>(nameof(UiValuesNative.LineWriter.Append)));
        Assert.Equal(120, sizeof(UiValuesNative.VisibleSlot));  // level and rarity appended in 0.2.0-dev.30.5
        Assert.Equal(112, (int)Marshal.OffsetOf<UiValuesNative.VisibleSlot>(nameof(UiValuesNative.VisibleSlot.Level)));
        Assert.Equal(120, sizeof(UiValuesNative.SlotsFrame));
    }

    [Fact]
    public void Bad_arguments_throw_ArgumentException()
    {
        Assert.Throws<ArgumentNullException>(() => Ui.Values.ItemBar(new ItemId(1), null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => Ui.Values.Hud((HudValue)7, Pass));
        FakeUiValues.SubscribeRc = UiValuesNative.InvalidArgument;
        Assert.ThrowsAny<ArgumentException>(() => Ui.Values.SlotBar(new ItemId(1), Pass));
    }

    [Fact]
    public void A_capability_that_is_off_throws_KilnUnavailableException_naming_it()
    {
        _backend.Logs.Clear();
        Backend.Current = new FakeUiValues.Backend(["ui.values.detail"]);
        var e = Assert.Throws<KilnUnavailableException>(() => Ui.Values.HeldBar(Pass));
        Assert.Equal("ui.values.held", e.Capability);
        Assert.Empty(FakeUiValues.Subscribed);
        Backend.Current = _backend;
        FakeUiValues.SubscribeRc = UiValuesNative.Unavailable;  // the hooks could not go in
        Assert.Equal("ui.values.hud", Assert.Throws<KilnUnavailableException>(() => Ui.Values.Hud(HudValue.Mana, Pass)).Capability);
    }

    [Fact]
    public void A_table_published_after_a_miss_is_found_at_the_next_use()
    {
        var b = new FakeUiValues.Backend(new HashSet<string>(AllRows)) { TableHidden = true };
        Backend.Current = b;
        UiValuesNative.ResetForTests();
        Assert.Equal("ui.values.detail", Assert.Throws<KilnUnavailableException>(() => Ui.Values.ItemBar(default, Pass)).Capability);
        b.TableHidden = false;  // published later, under the same registry
        Assert.True(Ui.Values.ItemBar(default, Pass).Ok);
    }

    [Fact]
    public void Tooltip_capability_waits_for_the_overlay_and_decides_again_when_it_arrives()
    {
        using var caps = new ValuesCaps();
        UiNative.ResetForTests();
        UiCaps.Rows.Refresh();
        Assert.False(Capabilities.Is(Ui.Values.TooltipCapability));
        Assert.Throws<KilnUnavailableException>(() => Ui.Values.TooltipLines(default,
            (in UiValueContext c, in UiItemView v) => UiTooltipDecision.None));
        FakeUiTable.Install();  // same registry; the backend can now find the overlay table
        try
        {
            using var reg = Ui.Values.TooltipLines(default, (in UiValueContext c, in UiItemView v) => UiTooltipDecision.None);
            Assert.True(reg.Ok);
            Assert.True(Capabilities.Is(Ui.Values.TooltipCapability));
        }
        finally { UiNative.ResetForTests(); FakeUiTable.Free(); }
    }

    [Fact]
    public void A_sigdb_row_lowered_for_a_missing_values_table_recovers_before_refusing()
    {
        using var caps = new ValuesCaps();
        _backend.TableHidden = true;
        UiValuesNative.ResetForTests();
        UiCaps.Rows.Refresh();
        Assert.False(Capabilities.Is(Ui.Values.DetailCapability));
        _backend.TableHidden = false;
        using var reg = Ui.Values.ItemBar(default, Pass);
        Assert.True(reg.Ok);
        Assert.True(Capabilities.Is(Ui.Values.DetailCapability));
    }

    [Fact]
    public void A_refused_registration_is_a_result_and_a_good_one_disposes_once()
    {
        FakeUiValues.SubscribeOk = 0;
        FakeUiValues.SubscribeReason = UiValuesNative.ReasonRegistrationBudget;
        var refused = Ui.Values.ItemBar(new ItemId(7), Pass);
        Assert.False(refused.Ok);
        Assert.Contains("128", refused.Reason);
        Assert.Equal(0ul, refused.Handle);
        Assert.Equal(0, UiValueBridge.Count);
        FakeUiValues.SubscribeOk = 1;
        var ok = Ui.Values.ItemBar(new ItemId(7), Pass);
        Assert.True(ok.Ok);
        Assert.Null(ok.Reason);
        var sub = FakeUiValues.Subscribed[^1];
        Assert.Equal((99ul, 0u, 7u), (sub.Owner, sub.Kind, sub.Item));  // Kiln.Ui's own owner without a mod
        ok.Dispose();
        ok.Dispose();
        Assert.Equal([ok.Handle], FakeUiValues.Unsubscribed);
        Assert.Equal(0, UiValueBridge.Count);
    }

    // ---- the bridge ----
    private static UiProviderDecision Pass(in UiValueContext c, in UiItemView v, UiBarValue a) => UiProviderDecision.Pass;

    private sealed class Call
    {
        public UiValuesNative.BarEdit Edit;
        public int Rc;
    }

    private static Call Invoke(UiValueKind kind, UiValuesNative.BarValue input = default, Action<UiValuesNative.ItemView>? _ = null,
        UiValuesNative.ItemView view = default)
    {
        var sub = FakeUiValues.Subscribed[^1];
        var fn = (delegate* unmanaged[Cdecl]<UiValuesNative.ProviderContext*, UiValuesNative.ItemView*, UiValuesNative.BarValue*, UiValuesNative.BarEdit*, void*, int>)sub.Fn;
        UiValuesNative.ProviderContext c = default;
        c.Size = (uint)sizeof(UiValuesNative.ProviderContext);
        c.Kind = (uint)kind;
        c.Session = 3;
        c.Frame = 501;
        c.ClientStep = 9000;
        c.Text = FakeUiValues.Ops;
        view.Size = (uint)sizeof(UiValuesNative.ItemView);
        input.Size = (uint)sizeof(UiValuesNative.BarValue);
        input.Kind = (uint)kind;
        var call = new Call();
        call.Edit.Size = (uint)sizeof(UiValuesNative.BarEdit);
        fixed (UiValuesNative.BarEdit* e = &call.Edit) call.Rc = fn(&c, &view, &input, e, (void*)sub.User);
        return call;
    }

    [Fact]
    public void A_decision_becomes_the_native_edit()
    {
        UiValueContext seenCtx = default;
        UiItemView seenView = default;
        UiBarValue? seenIn = null;
        Ui.Values.ItemBar(default, (in UiValueContext c, in UiItemView v, UiBarValue a) =>
        {
            seenCtx = c;
            seenView = v;
            seenIn = a;
            return UiProviderDecision.Replace(new UiBarEdit(Fraction: 0.25f, Current: 1_000_098, Max: 2_000_000));
        });
        var view = new UiValuesNative.ItemView
        {
            Flags = 13, LocalPlayer = 77, ClientEntity = 17500, Item = 0xAA, InventoryPage = 0x5000, SlotIndex = 3, Count = 1,
            Fuel = 3200, FuelMax = 6400, UnitsPerCharge = 64, Rarity = 2,
        };
        var call = Invoke(UiValueKind.Detail, new UiValuesNative.BarValue { Fraction = 0.5f, Current = 50, Maximum = 100 }, null, view);
        Assert.Equal(0, call.Rc);
        Assert.Equal(UiValuesNative.EditFraction | UiValuesNative.EditCurrent | UiValuesNative.EditMaximum, call.Edit.Flags);
        Assert.Equal((0.25f, 1_000_098u, 2_000_000u), (call.Edit.Fraction, call.Edit.Current, call.Edit.Maximum));
        Assert.Equal(new UiValueContext(UiValueKind.Detail, 3, 501, 9000), seenCtx);
        Assert.Equal((new EntityId(17500), new ItemId(0xAA), new EntityId(0x5000), (byte)3, 64u, 6400u, EntityId.None),
            (seenView.ClientEntity, seenView.Item, seenView.InventoryPage, seenView.SlotIndex, seenView.UnitsPerCharge,
                seenView.FuelMax, seenView.ServerEntity));
        Assert.Equal((0.5f, 50u, 100u), (seenIn!.Fraction, seenIn.Current, seenIn.Max));
        Assert.Null(seenIn.LabelOverride);
    }

    // kiln#249: a detail bar told which exact item it draws (Ui.Values.InstanceItemBar), and the bars that were not.
    private static UiValuesNative.ItemView ProvenDetail => new()
    {
        Flags = 1 | 2 | 4 | 8, LocalPlayer = 77, ClientEntity = 900, ServerEntity = 900, Item = 0xAA, InventoryPage = 0x5000, Count = 1,
        UnitsPerCharge = 64,
    };

    [Fact]
    public void An_instance_item_bar_asks_for_the_server_entity_and_is_given_it()
    {
        Assert.Equal(168, sizeof(UiValuesNative.TooltipFlagsTable));
        Assert.Equal(176, sizeof(UiValuesNative.BarFlagsTable));
        FakeUiValues.Table->Header.Size = (uint)sizeof(UiValuesNative.BarFlagsTable);
        UiItemView seen = default;
        var r = Ui.Values.InstanceItemBar(new ItemId(0xAA), (in UiValueContext c, in UiItemView v, UiBarValue a) =>
        {
            seen = v;
            return UiProviderDecision.Pass;
        });
        Assert.True(r.Ok);
        Assert.Equal(UiValuesNative.BarServerEntity, FakeUiValues.BarFlags);
        Assert.Equal(((uint)UiValueKind.Detail, 0xAAu), (FakeUiValues.Subscribed[^1].Kind, FakeUiValues.Subscribed[^1].Item));
        Assert.Equal(0, Invoke(UiValueKind.Detail, view: ProvenDetail).Rc);
        Assert.Equal((new EntityId(900), 15u), (seen.ServerEntity, seen.Flags));
    }

    [Fact]
    public void A_plain_bar_is_never_given_the_server_entity()
    {
        // a native that fills the entity for every provider (or a test table): ItemBar and SlotBar still see None, flag 2 off
        FakeUiValues.Table->Header.Size = (uint)sizeof(UiValuesNative.BarFlagsTable);
        UiItemView seen = default;
        UiProviderDecision Look(in UiValueContext c, in UiItemView v, UiBarValue a)
        {
            seen = v;
            return UiProviderDecision.Pass;
        }
        Assert.True(Ui.Values.ItemBar(default, Look).Ok);
        Assert.Equal(FakeUiValues.PlainValues, FakeUiValues.BarFlags);  // through subscribe: no flag
        Invoke(UiValueKind.Detail, view: ProvenDetail);
        Assert.Equal((EntityId.None, 13u, new EntityId(900)), (seen.ServerEntity, seen.Flags, seen.ClientEntity));
        seen = default;
        Assert.True(Ui.Values.SlotBar(default, Look).Ok);
        Assert.Equal(FakeUiValues.PlainValues, FakeUiValues.BarFlags);
        Invoke(UiValueKind.Slot, view: ProvenDetail);
        Assert.Equal((EntityId.None, 13u), (seen.ServerEntity, seen.Flags));
    }

    [Fact]
    public void An_instance_item_bar_on_an_older_core_registers_as_a_plain_one()
    {
        // a table that ends before subscribe_flags: the provider works through subscribe, with no flag the core would refuse
        FakeUiValues.Table->Header.Size = (uint)sizeof(UiValuesNative.TooltipFlagsTable);
        Assert.Null(UiValuesNative.BarFlagsT);
        var r = Ui.Values.InstanceItemBar(new ItemId(0xAA), Pass);
        Assert.True(r.Ok);
        Assert.Equal(FakeUiValues.PlainValues, FakeUiValues.BarFlags);
        Assert.Equal(((uint)UiValueKind.Detail, 0xAAu), (FakeUiValues.Subscribed[^1].Kind, FakeUiValues.Subscribed[^1].Item));
    }

    [Fact]
    public void Labels_set_clear_and_game()
    {
        var label = new UiLabelEdit(UiLabelMode.Set, "Charges");
        Ui.Values.ItemBar(default, (in UiValueContext c, in UiItemView v, UiBarValue a) =>
            UiProviderDecision.Replace(new UiBarEdit(Label: label)));
        var set = Invoke(UiValueKind.Detail);
        Assert.Equal((0, UiValuesNative.EditLabel), (set.Rc, set.Edit.Flags));
        Assert.Equal("Charges", FakeUiValues.Texts[set.Edit.LabelId]);
        label = new UiLabelEdit(UiLabelMode.Clear);
        var clear = Invoke(UiValueKind.Detail);
        Assert.Equal((UiValuesNative.EditLabel, 0ul), (clear.Edit.Flags, clear.Edit.LabelId));
        label = new UiLabelEdit(UiLabelMode.Game);
        Assert.Equal(UiValuesNative.EditGameLabel, Invoke(UiValueKind.Detail).Edit.Flags);
        label = new UiLabelEdit(UiLabelMode.Set);  // no text
        Assert.Equal(UiValuesNative.Internal, Invoke(UiValueKind.Detail).Rc);
        label = new UiLabelEdit(UiLabelMode.Clear, "x");  // a text with Clear
        Assert.Equal(UiValuesNative.Internal, Invoke(UiValueKind.Detail).Rc);
        label = new UiLabelEdit(UiLabelMode.Set, "Charges");
        FakeUiValues.InternRc = UiValuesNative.BufferTooSmall;  // the text budget is used up: a refusal
        var budget = Invoke(UiValueKind.Detail);
        Assert.Equal((UiValuesNative.Unavailable, 0u, UiValuesNative.ReasonTextBudget), (budget.Rc, budget.Edit.Flags, budget.Edit.Reason));
    }

    [Fact]
    public void Edits_outside_the_kind_rules_are_invalid()
    {
        UiBarEdit edit = UiBarEdit.None;
        Ui.Values.HeldBar((in UiValueContext c, in UiItemView v, UiBarValue a) => UiProviderDecision.Replace(edit));
        edit = new UiBarEdit(Fraction: 0.5f);
        Assert.Equal(UiValuesNative.Internal, Invoke(UiValueKind.Held).Rc);  // no fraction for a pair
        edit = new UiBarEdit(Max: 0);
        Assert.Equal(UiValuesNative.Internal, Invoke(UiValueKind.Held).Rc);  // a pair's maximum is above 0
        edit = new UiBarEdit(Current: 1, Max: 4);
        var ok = Invoke(UiValueKind.Held);
        Assert.Equal((0, UiValuesNative.EditCurrent | UiValuesNative.EditMaximum), (ok.Rc, ok.Edit.Flags));
        Ui.Values.ItemBar(default, (in UiValueContext c, in UiItemView v, UiBarValue a) => UiProviderDecision.Replace(edit));
        edit = new UiBarEdit(Current: (uint)int.MaxValue + 1);
        Assert.Equal(UiValuesNative.Internal, Invoke(UiValueKind.Detail).Rc);
        edit = new UiBarEdit(Fraction: float.NaN);
        Assert.Equal(UiValuesNative.Internal, Invoke(UiValueKind.Detail).Rc);
        edit = new UiBarEdit(Current: int.MaxValue);
        Assert.Equal(0, Invoke(UiValueKind.Detail).Rc);
    }

    [Fact]
    public void A_refusal_posts_one_event_per_reason_and_is_not_a_fault()
    {
        var refused = new List<string>();
        Events.On<UiValueProviderRefusedEvent>(e => refused.Add(e.Reason));
        var reason = "no synced data";
        Ui.Values.SlotBar(default, (in UiValueContext c, in UiItemView v, UiBarValue a) => UiProviderDecision.Refuse(reason));
        for (var i = 0; i < 7; i++)
        {
            var r = Invoke(UiValueKind.Slot);
            Assert.Equal((UiValuesNative.Unavailable, UiValuesNative.ReasonRejected), (r.Rc, r.Edit.Reason));
        }
        reason = "stale";
        Invoke(UiValueKind.Slot);
        Events.DrainQueued();
        Assert.Equal(["no synced data", "stale"], refused);
        Assert.Equal(1, UiValueBridge.Count);  // refusals never remove it
    }

    [Fact]
    public void Five_faults_in_a_row_remove_the_provider_and_say_so()
    {
        var changes = new List<(UiValueProviderChange, string)>();
        Events.On<UiValueProviderChangedEvent>(e => changes.Add((e.Change, e.Mod)));
        var fail = true;
        var reg = Ui.Values.Hud(HudValue.Health, (in UiValueContext c, in UiItemView v, UiBarValue a) =>
            fail ? throw new InvalidOperationException("bug") : UiProviderDecision.Pass);
        for (var i = 0; i < 4; i++) Assert.Equal(UiValuesNative.Internal, Invoke(UiValueKind.Health).Rc);
        fail = false;
        Assert.Equal(0, Invoke(UiValueKind.Health).Rc);  // a pass resets the count
        fail = true;
        for (var i = 0; i < 4; i++) Invoke(UiValueKind.Health);
        Assert.Equal(1, UiValueBridge.Count);
        Invoke(UiValueKind.Health);
        Assert.Equal(0, UiValueBridge.Count);
        Assert.Equal([reg.Handle], FakeUiValues.Unsubscribed);
        Events.DrainQueued();
        Assert.Equal([(UiValueProviderChange.Added, "kiln"), (UiValueProviderChange.Faulted, "kiln")], changes);
        Assert.Equal(0, Invoke(UiValueKind.Health).Rc);  // a late native call for a removed provider passes
    }

    // ---- change and reset events ----
    private static void Change(uint kind, uint session, uint page, float? before, float? after, uint reason = 0, uint oldSession = 0)
    {
        var c = new UiValuesNative.ValueChange
        {
            Size = (uint)sizeof(UiValuesNative.ValueChange), ChangeKind = kind, Frame = 42, Reason = reason, OldSession = oldSession,
            NewSession = session,
        };
        c.Identity = new UiValuesNative.Identity
        {
            Size = (uint)sizeof(UiValuesNative.Identity), Kind = 1, Session = session, LocalPlayer = 77, InventoryPage = page,
            SlotIndex = 2, Item = 0xBB, UiState = 7, HudScreen = 9,
        };
        if (before is { } b) (c.HasBefore, c.Before) = (1, new UiValuesNative.BarValue { Fraction = b, Current = 1, Maximum = 2 });
        if (after is { } a) (c.HasAfter, c.After) = (1, new UiValuesNative.BarValue { Fraction = a, Current = 1, Maximum = 2 });
        ((delegate* unmanaged[Cdecl]<UiValuesNative.ValueChange*, void*, void>)FakeUiValues.ChangeFn)(&c, null);
    }

    [Fact]
    public void A_change_identity_maps_the_receiving_builds_screen_and_refuses_missing_reflection()
    {
        var previous = Backend.Current;
        try
        {
            using var sub = Events.On<UiValueChangedEvent>(_ => { });
            var change = new UiValuesNative.ValueChange
            {
                ChangeKind = UiValuesNative.ChangeAdded,
                Identity = new UiValuesNative.Identity { UiState = 7, HudScreen = 200 },
            };
            Backend.Current = new HudReflectionBackend(previous, new FakeHudTypes(("Backpack", 200)));
            var translated = Assert.IsType<UiValueChangedEvent>(UiValueEvents.Translate(&change));
            Assert.Equal(HudScreen.Backpack, translated.Identity.Screen.Hud);
            Backend.Current = new HudReflectionBackend(previous, null);
            Assert.Null(UiValueEvents.Translate(&change));
        }
        finally { Backend.Current = previous; }
    }

    [Fact]
    public void Change_records_become_events_once_someone_listens()
    {
        var got = new List<UiValueChangedEvent>();
        var resets = new List<UiValuesResetEvent>();
        Events.On<UiValueChangedEvent>(got.Add);
        Events.On<UiValuesResetEvent>(resets.Add);
        UiValueEvents.EnsureFeed();  // the event types' static constructors call it at their first subscription
        Assert.NotEqual(0, FakeUiValues.ChangeFn);
        Assert.Equal(99ul, FakeUiValues.ChangeOwner);
        Change(UiValuesNative.ChangeAdded, 1, 0x5000, null, 0.5f);
        Change(UiValuesNative.ChangeUpdated, 1, 0x5000, 0.5f, 0.25f);
        Change(UiValuesNative.ChangeRemoved, 1, 0x5000, 0.25f, null);
        Change(UiValuesNative.ChangeEvicted, 1, 0x5001, 1f, null);
        Change(UiValuesNative.ChangeReset, 2, 0, null, null, reason: 0, oldSession: 1);
        Assert.Empty(got);  // delivered on the tick thread, not inside the frame
        Events.DrainQueued();
        Assert.Equal([UiValueChangeKind.Added, UiValueChangeKind.Updated, UiValueChangeKind.Removed, UiValueChangeKind.Evicted],
            got.Select(e => e.ChangeKind));
        var first = got[0];
        Assert.Null(first.Before);
        Assert.Equal(0.5f, first.After!.Fraction);
        Assert.Equal(new UiValueIdentity(UiValueKind.Slot, 1, new EntityId(77), new UiScreenKey(GameUiState.Play, (HudScreen)9, 0, 0),
            new EntityId(0x5000), 2, EntityId.None, new ItemId(0xBB), false), first.Identity);
        Assert.Null(got[2].After);
        Assert.Equal(42ul, got[1].Frame);
        var reset = Assert.Single(resets);
        Assert.Equal((UiValuesResetReason.World, 1ul, 2ul), (reset.Reason, reset.OldSession, reset.NewSession));
    }

    // ---- visible slots ----
    private static void Frame(uint count, ulong captureMs = 9_500, uint transform = UiValuesNative.Viewport)
    {
        FakeUiValues.SlotsMeta = new UiValuesNative.SlotsFrame
        {
            Ok = 1, Count = count, LocalPlayer = 77, Session = 5, Frame = 700, CaptureMs = captureMs, CanvasWidth = 1920,
            CanvasHeight = 1080, ViewportPx = new UiValuesNative.Rect { X = 100, Y = 50, Width = 2560, Height = 1440 },
            PixelsPerUnit = 2, TransformFlags = transform,
        };
        FakeUiValues.SlotList = new UiValuesNative.VisibleSlot[count];
        for (var i = 0; i < count; i++)
        {
            ref var s = ref FakeUiValues.SlotList[i];
            s.Size = (uint)sizeof(UiValuesNative.VisibleSlot);
            s.Occurrence = (uint)i;
            s.InventoryPage = 0x5000;
            s.SlotIndex = (uint)(i % 8);
            s.Item = 0xAA;
            s.Count = 1;
            s.Available = UiValuesNative.OuterRect | UiValuesNative.NativeState | (i == 0 ? UiValuesNative.InnerRect : 0) | transform;
            s.OuterUi = new UiValuesNative.Rect { X = 10, Y = 20, Width = 80, Height = 80 };
            s.InnerUi = new UiValuesNative.Rect { X = 12, Y = 22, Width = 76, Height = 76 };
            s.NativeState[0] = 1;
            s.Holder = 77;
            s.HolderFlags = 7;
            s.HolderSerial = 3;
            s.PageOrdinal = 1;
        }
    }

    [Fact]
    public void Slots_carry_the_items_rarity_level_and_server_entity_as_drawn()
    {
        Frame(3);
        FakeUiValues.SlotList![0].Available |= UiValuesNative.ItemValues;
        FakeUiValues.SlotList[0].Level = 25;
        FakeUiValues.SlotList[0].Rarity = 4;
        FakeUiValues.SlotList[0].ClientEntity = 900;
        FakeUiValues.SlotList[0].ServerEntity = 900;
        FakeUiValues.SlotList[1].Available |= UiValuesNative.ItemValues;
        FakeUiValues.SlotList[1].Rarity = 7;  // outside Common..Legendary
        FakeUiValues.SlotList[1].Level = 3;
        FakeUiValues.SlotList[2].Level = 9;   // no ItemValues bit: not the game's
        FakeUiValues.SlotList[2].Rarity = 1;
        var slots = Ui.Values.Slots().Snapshot!.Slots;
        Assert.Equal((ItemRarity.Legendary, 25, new EntityId(900)), (slots[0].Rarity!.Value, slots[0].Level, slots[0].ServerEntity));
        Assert.Equal(((ItemRarity?)null, 3), (slots[1].Rarity, slots[1].Level));
        Assert.Equal(((ItemRarity?)null, 0), (slots[2].Rarity, slots[2].Level));
    }

    [Fact]
    public void Slots_copies_the_latest_frame_without_pixels_before_the_mapping_is_verified()
    {
        Frame(3);
        var r = Ui.Values.Slots();
        Assert.True(r.Ok, r.Reason);
        var snap = r.Snapshot!;
        Assert.Equal((5ul, 700ul, new EntityId(77), 3), (snap.Session, snap.Frame, snap.LocalPlayer, snap.Slots.Count));
        var s = snap.Slots[0];
        Assert.Equal(new UiRect(10, 20, 80, 80), s.OuterUi);
        Assert.Equal(new UiRect(12, 22, 76, 76), s.InnerUi);
        Assert.Null(snap.Slots[1].InnerUi);
        Assert.Null(s.OuterPixels);
        Assert.Equal(1, s.NativeState[0]);
        Assert.Equal((new EntityId(77), 3ul, 1u, 7u), (s.Holder, s.HolderSerial, s.PageOrdinal, s.HolderFlags));
        Frame(1, transform: UiValuesNative.Viewport | UiValuesNative.PixelMappingVerified);
        var px = Ui.Values.Slots().Snapshot!.Slots[0].OuterPixels;
        Assert.Equal(new UiRect(100 + 10 * 2, 50 + 20 * 2, 160, 160), px);
    }

    [Fact]
    public void Slots_retries_a_small_buffer_with_the_same_frame_and_refuses_an_old_frame()
    {
        Frame(100);
        lock (FakeUiValues.Copies) FakeUiValues.Copies.Clear();
        var r = Ui.Values.Slots();
        Assert.True(r.Ok);
        Assert.Equal(100, r.Snapshot!.Slots.Count);
        Assert.Equal([(0ul, 0ul, 64u), (5ul, 700ul, 128u)], FakeUiValues.Copies);  // the retry names the frame it saw
        Frame(2, captureMs: 8_000);  // 2000 ms before "now"
        var old = Ui.Values.Slots();
        Assert.False(old.Ok);
        Assert.Contains("ms old", old.Reason);
        FakeUiValues.SlotsMeta = new UiValuesNative.SlotsFrame { Ok = 0, Reason = UiValuesNative.ReasonFrameBudget };
        Assert.Contains("4096", Ui.Values.Slots().Reason);
        Backend.Current = new FakeUiValues.Backend(["ui.values.detail"]);
        Assert.Equal("ui.slots.inspect", Assert.Throws<KilnUnavailableException>(() => Ui.Values.Slots()).Capability);
    }

    [Fact]
    public void SubscribeSlots_delivers_each_frame_as_a_snapshot()
    {
        var got = new List<VisibleSlotsResult>();
        var reg = Ui.Values.SubscribeSlots(got.Add);
        Assert.True(reg.Ok);
        Frame(2);
        var fn = (delegate* unmanaged[Cdecl]<UiValuesNative.SlotsFrame*, UiValuesNative.VisibleSlot*, uint, void*, void>)FakeUiValues.SlotsFn;
        var meta = FakeUiValues.SlotsMeta;
        fixed (UiValuesNative.VisibleSlot* p = FakeUiValues.SlotList)
        {
            byte* legacy = stackalloc byte[224];
            for (var i = 0; i < 2; i++) Buffer.MemoryCopy(p + i, legacy + i * 112, 112, 112);
            fn(&meta, (UiValuesNative.VisibleSlot*)legacy, 2, (void*)FakeUiValues.SlotsUser);
        }
        var r = Assert.Single(got);
        Assert.Equal(2, r.Snapshot!.Slots.Count);
        reg.Dispose();
        fixed (UiValuesNative.VisibleSlot* p = FakeUiValues.SlotList)
        {
            byte* legacy = stackalloc byte[224];
            for (var i = 0; i < 2; i++) Buffer.MemoryCopy(p + i, legacy + i * 112, 112, 112);
            fn(&meta, (UiValuesNative.VisibleSlot*)legacy, 2, (void*)FakeUiValues.SlotsUser);
        }
        Assert.Single(got);  // nothing after Dispose
        Assert.Contains(reg.Handle, FakeUiValues.Unsubscribed);
        Assert.Throws<ArgumentNullException>(() => Ui.Values.SubscribeSlots(null!));
    }

    [Fact]
    public void Slot_subscriptions_release_the_mod_when_it_retires()
    {
        var mod = HostAccess.CreateContext(new ModInfo("values-unload", "Unload", "1.0.0", Path.GetTempPath()),
            70, Path.GetTempPath());
        UiValueRegistration reg;
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try { reg = Ui.Values.SubscribeSlots(_ => { }); }
        finally { HostAccess.Current = previous; }
        mod.Retire();
        Assert.Contains(reg.Handle, FakeUiValues.Unsubscribed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Registration_racing_mod_retirement_does_not_keep_its_callback(int kind)
    {
        var mod = HostAccess.CreateContext(new ModInfo("values-racing-unload", "Unload", "1.0.0", Path.GetTempPath()),
            71, Path.GetTempPath());
        FakeUiValues.AfterRegistration = mod.Retire;
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try
        {
            var reg = kind switch
            {
                0 => Ui.Values.ItemBar(default, Pass),
                1 => Ui.Values.TooltipLines(default, (in UiValueContext c, in UiItemView v) => UiTooltipDecision.None),
                _ => Ui.Values.SubscribeSlots(_ => { }),
            };
            Assert.Contains(reg.Handle, FakeUiValues.Unsubscribed);
        }
        finally { HostAccess.Current = previous; FakeUiValues.AfterRegistration = null; }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void AnyThread_registrations_belong_to_the_callbacks_mod_without_a_current_mod(int kind)
    {
        var mod = HostAccess.CreateContext(new ModInfo("values-background", "Background", "1.0.0", Path.GetTempPath()),
            72, Path.GetTempPath());
        var load = new System.Runtime.Loader.AssemblyLoadContext("values-background-" + kind, isCollectible: true);
        load.Resolving += (_, name) => System.Runtime.Loader.AssemblyLoadContext.Default.Assemblies
            .FirstOrDefault(a => a.GetName().Name == name.Name);
        try
        {
            var assembly = load.LoadFromAssemblyPath(typeof(CollectibleValuesCallbacks).Assembly.Location);
            ModContext.Remember(assembly, mod);
            var factory = assembly.GetType(typeof(CollectibleValuesCallbacks).FullName!)!;
            Assert.Null(HostAccess.Current);
            var reg = kind switch
            {
                0 => Ui.Values.ItemBar(default, (UiBarProvider)factory.GetMethod("Value")!.Invoke(null, null)!),
                1 => Ui.Values.TooltipLines(default, (UiTooltipProvider)factory.GetMethod("Lines")!.Invoke(null, null)!),
                _ => Ui.Values.SubscribeSlots((Action<VisibleSlotsResult>)factory.GetMethod("Slots")!.Invoke(null, null)!),
            };
            if (kind == 0) Assert.Equal(72ul, FakeUiValues.Subscribed[^1].Owner);
            mod.Retire();
            Assert.Contains(reg.Handle, FakeUiValues.Unsubscribed);
        }
        finally { mod.Retire(); load.Unload(); }
    }

    // ---- tooltip lines and the details window ----
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int WriterAppend(UiValuesNative.LineWriter* w, ulong id)
    {
        if (w->Count >= w->Capacity)
        {
            w->Status = UiValuesNative.ReasonTextBudget;
            return UiValuesNative.BufferTooSmall;
        }
        var lines = (UiValuesNative.Line*)w->Lines;
        lines[w->Count] = new UiValuesNative.Line { Size = 16, Text = id };
        w->Count++;
        return 0;
    }

    private static (int Rc, List<string> Lines) CallLines(uint capacity = 16, UiValuesNative.ItemView? view = null)
    {
        var fn = (delegate* unmanaged[Cdecl]<UiValuesNative.ProviderContext*, UiValuesNative.ItemView*, UiValuesNative.LineWriter*, void*, int>)FakeUiValues.LinesFn;
        UiValuesNative.ProviderContext c = default;
        c.Size = (uint)sizeof(UiValuesNative.ProviderContext);
        c.Text = FakeUiValues.Ops;
        UiValuesNative.ItemView v = view ?? default;
        v.Size = (uint)sizeof(UiValuesNative.ItemView);
        if (v.Item == 0) v.Item = 0xAA;
        UiValuesNative.LineWriter w = default;
        w.Size = (uint)sizeof(UiValuesNative.LineWriter);
        w.Capacity = capacity;
        w.Append = &WriterAppend;
        var rc = fn(&c, &v, &w, (void*)FakeUiValues.LinesUser);
        var lines = new List<string>();
        var l = (UiValuesNative.Line*)w.Lines;
        for (var i = 0; i < w.Count; i++) lines.Add(FakeUiValues.Texts[l[i].Text]);
        return (rc, lines);
    }

    [Fact]
    public void Tooltip_lines_go_through_the_writer_and_a_refusal_adds_none()
    {
        var answer = UiTooltipDecision.With("Water: 3 of 4 charges", UiText.Of(("en", "Fuel"), ("de", "Brennstoff")), "");
        Ui.Values.TooltipLines(new ItemId(0xAA), (in UiValueContext c, in UiItemView v) => answer);
        var (rc, lines) = CallLines();
        Assert.Equal(0, rc);
        Assert.Equal(["Water: 3 of 4 charges", "Fuel", ""], lines);
        answer = UiTooltipDecision.Refuse("no data yet");
        Assert.Equal(UiValuesNative.Unavailable, CallLines().Rc);
        answer = UiTooltipDecision.With(Enumerable.Range(1, 5).Select(i => (UiText)$"line {i}").ToArray());
        Assert.Equal(UiValuesNative.Unavailable, CallLines(capacity: 4).Rc);  // the 5th does not fit: all of them go
        Assert.Throws<ArgumentNullException>(() => Ui.Values.TooltipLines(default, null!));
    }

    [Fact]
    public void A_tooltip_provider_that_asked_is_told_the_server_entity_native_proved_and_nothing_else()
    {
        // kiln#249: native sets ServerEntity and flag 2 for a detail view of an item in the local player's or the open
        // container's inventory (kiln.ui.values' slot table); a provider added with AddInstanceLines gets exactly that.
        // (This table has no native tooltip slots: the lines reach the provider through the details-window route.)
        var seen = new List<UiItemView>();
        Ui.Tooltip.AddInstanceLines(new ItemId(0xAA), (in UiValueContext c, in UiItemView v) =>
        {
            seen.Add(v);
            return UiTooltipLines.With(new TooltipLine("line"));
        });
        const uint Detail = 8, Slot = 4, Client = 1, Server = 2, Synthetic = 16;
        Assert.Equal(0, CallLines(view: new UiValuesNative.ItemView
            { Flags = Detail | Slot | Client | Server, ClientEntity = 900, ServerEntity = 900, InventoryPage = 0x5000, Item = 0xAA }).Rc);
        Assert.Equal(0, CallLines(view: new UiValuesNative.ItemView
            { Flags = Detail | Slot | Client, ClientEntity = 960, InventoryPage = 0x7000, Item = 0xAA }).Rc);
        Assert.Equal(0, CallLines(view: new UiValuesNative.ItemView { Flags = Detail | Synthetic, Item = 0xAA }).Rc);
        Assert.Equal(3, seen.Count);
        Assert.Equal((new EntityId(900), new EntityId(900), Detail | Slot | Client | Server), (seen[0].ClientEntity, seen[0].ServerEntity, seen[0].Flags));
        Assert.Equal((new EntityId(960), EntityId.None, Detail | Slot | Client), (seen[1].ClientEntity, seen[1].ServerEntity, seen[1].Flags));
        Assert.Equal((EntityId.None, EntityId.None, Detail | Synthetic), (seen[2].ClientEntity, seen[2].ServerEntity, seen[2].Flags));
    }

    [Fact]
    public void A_tooltip_provider_that_did_not_ask_is_told_no_server_entity_whatever_the_view_says()
    {
        // kiln#249: a type-only provider (Ui.Values.TooltipLines; Ui.Tooltip.AddLines is UiTooltipTests') never sees the entity
        // or flag 2: a client entity is the most it is told, so it cannot match server data by it.
        var seen = new List<UiItemView>();
        Ui.Values.TooltipLines(new ItemId(0xAA), (in UiValueContext c, in UiItemView v) =>
        {
            seen.Add(v);
            return UiTooltipDecision.With("line");
        });
        const uint Detail = 8, Slot = 4, Client = 1, Server = 2;
        var view = new UiValuesNative.ItemView
            { Flags = Detail | Slot | Client | Server, ClientEntity = 900, ServerEntity = 900, InventoryPage = 0x5000, Item = 0xAA };
        Assert.Equal(0, CallLines(view: view).Rc);
        Assert.Single(seen);
        Assert.Equal((new EntityId(900), EntityId.None, Detail | Slot | Client), (seen[0].ClientEntity, seen[0].ServerEntity, seen[0].Flags));
    }

    [Fact]
    public void Open_needs_a_snapshot_and_room_and_close_is_idempotent()
    {
        var panels = new List<(bool Open, string? Reason)>();
        Events.On<UiTooltipPanelChangedEvent>(e => panels.Add((e.Open, e.Reason)));
        FakeUiValues.OpenOk = 0;
        var none = Ui.Values.OpenTooltipDetails();
        Assert.False(none.Ok);
        Assert.Equal("no tooltip", none.Reason);
        UiTooltipBridge.Viewport = () => (200, 1080, 1);  // 200 - 64 = 136 pixels wide: below 160
        var small = Ui.Values.OpenTooltipDetails();
        Assert.False(small.Ok);
        Assert.Equal("viewport too small", small.Reason);
        Assert.Equal(1, FakeUiValues.Opens);  // the small viewport refused before asking native
        UiTooltipBridge.Viewport = () => (1920, 1080, 1.5f);
        Assert.Equal((840f, 900f), UiTooltipBridge.Size((1920, 1080, 1.5f)));
        FakeUiValues.OpenOk = 1;
        var open = Ui.Values.OpenTooltipDetails();
        Assert.True(open.Ok);
        Assert.Equal((7ul, 1201ul), (open.Session, open.SourceFrame));
        Ui.Values.CloseTooltipDetails();
        Ui.Values.CloseTooltipDetails();
        Assert.Equal(2, FakeUiValues.Closes);
        Events.DrainQueued();
        Assert.Equal([(false, "viewport too small"), (true, null)], panels);
        UiTooltipBridge.Viewport = () => null;  // no overlay
        Assert.Equal("ui.values.tooltip_lines", Assert.Throws<KilnUnavailableException>(() => Ui.Values.OpenTooltipDetails()).Capability);
    }

    [Fact]
    public void A_retired_mods_own_read_keeps_the_throw_it_had_before_1_0()
    {
        // Kiln running code for a mod that retired (its instance on the thread, as a dispatcher does while it unloads): native
        // refuses its owner, and each read throws what it threw before 1.0. Only a late call with no mod on its thread (the
        // mod's own thread, a timer, an await) answers "the mod has unloaded" instead (UiLateCallTests).
        Frame(3);
        PrimeGemForge();
        var detail = (UiItemDetailNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(UiItemDetailNative.Table));
        detail->Header = new ServiceHeader { Size = (uint)sizeof(UiItemDetailNative.Table), Version = 1 };
        detail->Copy = &RevokedDetail;
        Backend.Current = new FakeUiValues.Backend([.. AllRows, Ui.Values.ItemDetailCapability]) { ItemDetail = (nint)detail };
        var mod = HostAccess.CreateContext(new ModInfo("values-retired", "Retired", "1.0.0", Path.GetTempPath()), 74, Path.GetTempPath());
        mod.Retire();
        FakeUiValues.RevokedOwners.Add(74);
        var answers = new List<string>();
        void Read(string member, Func<object> read)
        {
            try { answers.Add($"{member}: answered {read()}"); }
            catch (InvalidOperationException e) { answers.Add($"{member}: {e.Message}"); }
        }
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try
        {
            Read("Slots", () => Ui.Values.Slots());
            Read("GemForgeCandidates", () => Ui.Values.GemForgeCandidates());
            Read("ItemDetail", () => Ui.Values.ItemDetail(new ItemId(5)));
            Read("OpenTooltipDetails", () => Ui.Values.OpenTooltipDetails());
        }
        finally
        {
            HostAccess.Current = previous;
            Backend.Current = _backend;
            NativeMemory.Free(detail);
        }
        string[] kept = ["Slots: the mod is unloading", "GemForgeCandidates: the mod is unloading", "ItemDetail: the mod is unloading",
            $"OpenTooltipDetails: kiln.ui.values: open_tooltip_details failed ({UiValuesNative.Revoked})"];
        Assert.True(kept.SequenceEqual(answers), string.Join("\n", answers));
        Assert.Equal(0, FakeUiValues.Opens);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RevokedDetail(ulong owner, UiItemDetailNative.Query* q, UiItemDetailNative.Snapshot* s, UiItemDetailNative.Line* lines,
        uint capacity) => FakeUiValues.RevokedOwners.Contains(owner) ? UiValuesNative.Revoked : UiValuesNative.Unavailable;

    private static float Measure(string s) => new System.Globalization.StringInfo(s).LengthInTextElements * 7f;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void MeasureOverlay(NativeStr s, float size, float* w, float* h) { *w = s.Len * 7; *h = 16; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte BeginPane(NativeStr id, float w, float h, uint flags) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void WindowBounds(float* x, float* y, float* w, float* h) { *x = *y = 0; *w = 700; *h = 500; }

    // The details window and the watch that sees its X are Kiln's. The watch was filed under the mod that opened the window: its
    // unload took the watch and left the window, and a close by the X ended nothing any more.
    [Fact]
    public void The_details_window_is_still_watched_once_the_mod_that_opened_it_unloaded()
    {
        FakeUiTable.Install();
        UiNative.ResetForTests();
        var mod = HostAccess.CreateContext(new ModInfo("opens-details", "opens-details", "1.0.0", Path.GetTempPath()), 0x7e77ul, Path.GetTempPath());
        var panels = new List<(bool Open, string? Reason)>();
        UiWindow? window = null;
        try
        {
            Events.On<UiTooltipPanelChangedEvent>(e => panels.Add((e.Open, e.Reason)));
            ModContext.CurrentMod = mod;
            try { Assert.True(Ui.Values.OpenTooltipDetails().Ok); }
            finally { ModContext.CurrentMod = null; }
            window = (UiWindow?)typeof(UiTooltipBridge).GetField("_window", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null);
            Assert.True(window!.Open);
            mod.Retire();
            Assert.False(window.Disposed);
            var watch = Assert.Single(UiEngine.FrameHandlers.Snapshot(), h => h.Fn.Method.DeclaringType == typeof(UiTooltipBridge));
            Assert.Null(watch.Owner);
            window.Open = false;  // its X
            watch.Fn(new UiDraw());
            Assert.Equal(1, FakeUiValues.Closes);
            Events.DrainQueued();
            Assert.Equal([(true, null), (false, "closed by its window's X")], panels);
        }
        finally
        {
            UiTooltipBridge.Close("test ended");
            window?.Dispose();
            UiNative.ResetForTests();
            FakeUiTable.Free();
        }
    }

    [Fact]
    public void The_details_viewer_wraps_to_the_childs_content_width()
    {
        FakeUiTable.Install();
        UiNative.ResetForTests();
        var line = new string('x', 95);  // 665 pixels: fits a 700-pixel window, exceeds its 600-pixel content area
        var bytes = System.Text.Encoding.UTF8.GetBytes(line);
        try
        {
            ref var t = ref FakeUiTable.Table->Base.Base.Base;
            t.TextSize = &MeasureOverlay;
            t.BeginChild = &BeginPane;
            t.WindowRect = &WindowBounds;
            fixed (byte* p = bytes)
            {
                var d = new UiValuesNative.TooltipDetails { Size = (uint)sizeof(UiValuesNative.TooltipDetails), Ok = 1,
                    Open = 1, Count = 1, Session = 8, SourceFrame = 200 };
                d.Lines[0] = new NativeStr { Ptr = p, Len = (nuint)bytes.Length };
                FakeUiValues.Details = d;
                var draw = new UiDraw { Frame = new UiNative.Frame { DpiScale = 1 } };
                typeof(UiTooltipBridge).GetMethod("Draw", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                    .Invoke(null, [draw]);
            }
            var output = FakeUiTable.Texts.Where(s => s.StartsWith('x')).ToArray();
            Assert.NotEmpty(output);
            Assert.All(output, s => Assert.True(s.Length * 7 <= 600, $"line is {s.Length * 7} pixels for a 600-pixel pane"));
            Assert.Equal(line, string.Concat(output));
            Ui.Values.CloseTooltipDetails();
            // Several detail occurrences can complete in one UI frame. A reopened snapshot must replace the layout.
            bytes.AsSpan().Fill((byte)'z');
            fixed (byte* p = bytes)
            {
                var d = FakeUiValues.Details!.Value;
                d.Lines[0] = new NativeStr { Ptr = p, Len = (nuint)bytes.Length };
                FakeUiValues.Details = d;
                Assert.True(Ui.Values.OpenTooltipDetails().Ok);
                FakeUiTable.Texts.Clear();
                typeof(UiTooltipBridge).GetMethod("Draw", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                    .Invoke(null, [new UiDraw { Frame = new UiNative.Frame { DpiScale = 1 } }]);
                Assert.Equal(new string('z', 95), string.Concat(FakeUiTable.Texts.Where(s => s.StartsWith('z'))));
                var refreshed = Enumerable.Repeat((byte)'q', 95).ToArray();
                fixed (byte* q = refreshed)
                {
                    var address = (nint)q;
                    FakeUiValues.AfterOpen = () =>
                    {
                        var next = FakeUiValues.Details!.Value;
                        next.Lines[0] = new NativeStr { Ptr = (byte*)address, Len = 95 };
                        FakeUiValues.Details = next;
                    };
                    FakeUiTable.Click = "Refresh";
                    FakeUiTable.Texts.Clear();
                    typeof(UiTooltipBridge).GetMethod("Draw", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                        .Invoke(null, [new UiDraw { Frame = new UiNative.Frame { DpiScale = 1 } }]);
                    Assert.Equal(new string('q', 95), string.Concat(FakeUiTable.Texts.Where(s => s.StartsWith('q'))));
                }
            }
        }
        finally
        {
            UiTooltipBridge.Close("test ended");
            (typeof(UiTooltipBridge).GetField("_window", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .GetValue(null) as UiWindow)?.Dispose();
            FakeUiValues.Details = null;
            FakeUiValues.AfterOpen = null;
            UiNative.ResetForTests();
            FakeUiTable.Free();
        }
    }

    [Fact]
    public void Wrapping_keeps_every_line_inside_the_pane_and_never_splits_a_text_element()
    {
        var english = string.Join(" ", Enumerable.Range(0, 300).Select(i => $"word{i}")) + " LAYOUT-LONG-END";
        var german = "Größenänderung der Wasserkanne: Füllstandsanzeige für Brennstoffbehälter " +
                     "Donaudampfschifffahrtsgesellschaftskapitänswitwenrentenauszahlungsstelle ÄÖÜäöüß Ende";
        var marks = "e\u0301e\u0301e\u0301e\u0301e\u0301e\u0301e\u0301e\u0301e\u0301e\u0301e\u0301e\u0301";
        marks = System.Text.RegularExpressions.Regex.Unescape(marks);
        var sixteen = Enumerable.Range(1, 16).Select(i => $"LAYOUT-MULTI-{i:00} {english[..120]}").ToList();
        foreach (var width in new[] { 70f, 250f, 560f })
        {
            var input = new List<string> { english, german, "", marks };
            input.AddRange(sixteen);
            var wrapped = UiTooltipWrap.Wrap(input, width, Measure);
            Assert.All(wrapped, line => Assert.True(Measure(line) <= width || new System.Globalization.StringInfo(line).LengthInTextElements == 1,
                $"'{line}' is {Measure(line)} wide for {width}"));
            // nothing lost and nothing reordered (spaces at the breaks aside)
            Assert.Equal(string.Concat(input.Select(l => l.Replace(" ", ""))), string.Concat(wrapped.Select(l => l.Replace(" ", ""))));
            Assert.Contains("", wrapped);  // the empty line keeps its place
            Assert.DoesNotContain(wrapped, l => l.StartsWith('\u0301'));  // a combining mark stays with its letter
            Assert.Contains(wrapped, l => l.Contains("LAYOUT-LONG-END") || l.EndsWith("END"));
            var first = wrapped.FindIndex(l => l.Contains("TI-01"));
            Assert.True(first >= 0 && first < wrapped.FindIndex(l => l.Contains("TI-16")));
        }
    }
    [Fact]
    public void Oversized_text_is_refused_before_native_interning()
    {
        var c = new UiValuesNative.ProviderContext { Text = FakeUiValues.Ops };
        foreach (var text in new[] { new string('x', 4097), new string('ü', 2049) })
        {
            Assert.Equal(UiValuesNative.BufferTooSmall, UiValuesNative.Intern(&c, text, out var id));
            Assert.Equal(0ul, id);
        }
        Assert.Empty(FakeUiValues.Texts);
    }

}
