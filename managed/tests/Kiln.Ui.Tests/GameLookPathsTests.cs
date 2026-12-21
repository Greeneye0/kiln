// SPDX-License-Identifier: MIT
// UiGameLook.ArtPaths over fake kiln.types and kiln.ui.theme tables: the game's UI configuration's texture fields listed the
// way kiln.ui.theme's art_path resolves them (native/services/ui/game_art.cpp walks keen::FbUiBundle and its nested
// structs; a field of type keen::UiTexture or keen::UiNineSliceTexture is a path, its .image and .border are not). The
// tree is the bundle's shape at invented sizes — own fields then base classes, a derived name hiding the base's, a cycle,
// a typedef, an array, a 300-char field past ArtAt's 255 bound, names ArtAt's valid_path refuses — so no game install is
// needed and the answer is checked path for path. The theme table is a header only: Available is all ArtPaths asks of it.
#pragma warning disable KILNX033
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.Ui.Tests;

[Collection(UiSerial.Name)]
public sealed unsafe class GameLookPathsTests : IDisposable
{
    private sealed class PathsBackend : IKilnBackend
    {
        public readonly Dictionary<string, nint> Tables = [];
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => Tables.GetValueOrDefault(name);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint CountFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint NameFn(NativeStr name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InfoFn(nint type, nint output);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FieldFn(nint type, uint index, nint output);

    private sealed record Meta(string Name, string Qualified, GameTypeKind Kind, int Size, nint Inner,
        (string Name, nint Type, int Offset)[] Fields);

    // The bundle's shape walked: every texture field, sorted; the 300-char field is past ArtAt's bound, the names with a
    // '-', a non-ASCII letter or nothing are ones ArtAt refuses, the typedef, the array and the primitives lead nowhere,
    // the cycle is walked once, and a derived name hides the base's.
    private static readonly string[] Expected =
    [
        "cycle.leaf",
        "icon",
        "icons.flameIcon",
        "icons.statusIcons.bed",
        "icons.statusIcons.bedStandlone",
        "icons.statusIcons.happy",
        "icons.taming.tamingAlert",
        "longs.ok",
        "menu.button.standalone.background",
        "menu.fancyBox.frameFull",
        "menu.icon",
        "shadowed",
    ];

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly PathsBackend _backend = new();
    private readonly List<nint> _memory = [];
    private readonly List<Delegate> _callbacks = [];
    private readonly Dictionary<nint, Meta> _types = [];
    private nint _typesTable;

    public GameLookPathsTests()
    {
        Backend.Current = _backend;
        Capabilities.Reset();
        UiGameLook.ResetDeclaredPathsForTests();
        // kiln.ui.theme: a header only, no slots. Available is all ArtPaths asks of it (the walk reads kiln.types).
        var theme = Alloc(sizeof(ThemeNative.Table));
        Marshal.WriteInt32(theme + 4, 1);  // the header's version
        _backend.Tables[ThemeNative.Service] = theme;
        ThemeNative.ResetForTests();
        // kiln.types: the bundle's shape, the game's names at invented sizes.
        var f32 = Type("f32", "test::f32", GameTypeKind.F32, 4);
        var u32 = Type("u32", "test::u32", GameTypeKind.U32, 4);
        var texture = Type("UiTexture", "keen::UiTexture", GameTypeKind.Struct, 16);
        var nineSlice = Type("UiNineSliceTexture", "keen::UiNineSliceTexture", GameTypeKind.Struct, 32);
        var uiBundle = Type("UiBundle", "keen::UiBundle", GameTypeKind.Struct, 64,
            [("icon", texture, 0), ("shadowed", texture, 16), ("pad", f32, 32)]);
        var box = Type("FbUiBox", "keen::FbUiBox", GameTypeKind.Struct, 64, [("frameFull", texture, 0)]);
        var standalone = Type("FbUiButtonStandalone", "keen::FbUiButtonStandalone", GameTypeKind.Struct, 32,
            [("background", nineSlice, 0)]);
        var button = Type("FbUiButton", "keen::FbUiButton", GameTypeKind.Struct, 32, [("standalone", standalone, 0)]);
        var menu = Type("FbUiMenu", "keen::FbUiMenu", GameTypeKind.Struct, 128, inner: uiBundle,
            fields: [("shadowed", f32, 0), ("fancyBox", box, 16), ("button", button, 80)]);
        var cycle = Type("FbUiCycle", "keen::FbUiCycle", GameTypeKind.Struct, 32);
        _types[cycle] = _types[cycle] with { Fields = [("self", cycle, 0), ("leaf", texture, 16)] };  // the cycle
        var statusIcons = Type("FbUiStatusIcons", "keen::FbUiStatusIcons", GameTypeKind.Struct, 160,
            [("happy", texture, 0), ("bed", texture, 16), ("bedStandlone", texture, 32)]);
        var taming = Type("FbUiHudAnimalTaming", "keen::FbUiHudAnimalTaming", GameTypeKind.Struct, 32,
            [("tamingAlert", texture, 0)]);
        var icons = Type("FbUiIcons", "keen::FbUiIcons", GameTypeKind.Struct, 256,
            [("statusIcons", statusIcons, 0), ("taming", taming, 160), ("flameIcon", texture, 192)]);
        var longField = new string('l', 300);  // past ArtAt's 255-byte path bound: not offered
        var longs = Type("FbUiLong", "keen::FbUiLong", GameTypeKind.Struct, 96,
            [("ok", texture, 0), (longField, texture, 16), ("bad-name", texture, 32), ("über", texture, 48), ("", texture, 64)]);
        var alias = Type("FbUiBundleAlias", "keen::FbUiBundleAlias", GameTypeKind.Typedef, 64, inner: uiBundle);
        var grid = Type("FbUiGrid", "keen::FbUiGrid", GameTypeKind.StaticArray, 64, inner: texture);
        Type("FbUiBundle", "keen::FbUiBundle", GameTypeKind.Struct, 640, inner: uiBundle,
            fields: [("icon", texture, 0), ("menu", menu, 16), ("cycle", cycle, 144), ("icons", icons, 176),
                     ("longs", longs, 432), ("alias", alias, 464), ("grid", grid, 528), ("count", u32, 592)]);
        _typesTable = Alloc(sizeof(TypesNative.Table));
        Bind<TypesNative.Table>(_typesTable, "TypeCount", new CountFn(() => (uint)_types.Count));
        Bind<TypesNative.Table>(_typesTable, "TypeByName", new NameFn(Name));
        Bind<TypesNative.Table>(_typesTable, "TypeInfo", new InfoFn(Info));
        Bind<TypesNative.Table>(_typesTable, "TypeField", new FieldFn(Field));
        _backend.Tables[TypesNative.Name] = _typesTable;
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        Capabilities.Reset();
        ThemeNative.ResetForTests();
        UiGameLook.ResetDeclaredPathsForTests();
        var cache = (Dictionary<nint, GameType>)typeof(GameTypes).GetField("Cache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        lock (cache)  // GameTypes.Of takes the same lock
            foreach (var p in _types.Keys) cache.Remove(p);
        foreach (var p in _memory) Marshal.FreeHGlobal(p);
        GC.KeepAlive(_callbacks);
    }

    private nint Alloc(int size)
    {
        var p = Marshal.AllocHGlobal(Math.Max(8, size)); _memory.Add(p);
        new Span<byte>((void*)p, Math.Max(8, size)).Clear();
        Marshal.WriteInt32(p, size);  // the header's size
        return p;
    }

    private void Bind<T>(nint table, string member, Delegate callback)
    {
        _callbacks.Add(callback);
        Marshal.WriteIntPtr(table, (int)Marshal.OffsetOf<T>(member), Marshal.GetFunctionPointerForDelegate(callback));
    }

    private nint Type(string name, string qualified, GameTypeKind kind, int size,
        (string Name, nint Type, int Offset)[]? fields = null, nint inner = 0)
    {
        var p = Alloc(8);
        var cache = (Dictionary<nint, GameType>)typeof(GameTypes).GetField("Cache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        lock (cache) cache.Remove(p);  // another fixture may have used this address before us (GameTypes.Of's lock)
        _types[p] = new Meta(name, qualified, kind, size, inner, fields ?? []);
        return p;
    }

    private NativeStr Text(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text); var p = Alloc(bytes.Length);
        Marshal.Copy(bytes, 0, p, bytes.Length); return new() { Ptr = (byte*)p, Len = (nuint)bytes.Length };
    }

    private nint Name(NativeStr name)
    {
        var s = name.ToString();
        return _types.FirstOrDefault(t => t.Value.Qualified == s || t.Value.Name == s).Key;
    }

    private int Info(nint type, nint output)
    {
        if (!_types.TryGetValue(type, out var m)) return 2;
        var p = (TypesNative.TypeInfo*)output;
        p->Name = Text(m.Name); p->QualifiedName = Text(m.Qualified);
        p->TypeSize = (uint)m.Size; p->Kind = (byte)m.Kind;
        p->FieldCount = (uint)m.Fields.Length;
        p->Inner = (void*)m.Inner;
        return 0;
    }

    private int Field(nint type, uint index, nint output)
    {
        if (!_types.TryGetValue(type, out var m) || index >= m.Fields.Length) return 2;
        var f = m.Fields[index]; var p = (TypesNative.TypeField*)output;
        p->Name = Text(f.Name); p->Type = (void*)f.Type; p->Offset = (ulong)f.Offset; return 0;
    }

    // ---- the walk ----

    [Fact]
    public void Paths_lists_the_texture_fields_the_bundle_declares()
    {
        var paths = UiGameLook.ArtPaths();
        Assert.Equal(Expected, paths);
        Assert.DoesNotContain("cycle.self", paths);  // a cycle is walked once, not followed
        Assert.DoesNotContain("menu.shadowed", paths);  // a derived name hides the base's, even a non-texture one
        Assert.DoesNotContain(paths, p => p.EndsWith(".image", StringComparison.Ordinal)
            || p.EndsWith(".border", StringComparison.Ordinal));  // a leaf's members are no paths of their own
        Assert.All(paths, p => Assert.True(p.Length <= 255, p));  // ArtAt's bound; the 300-char field is not offered
    }

    // ArtAt's valid_path (game_art.h) takes [A-Za-z0-9_] segments only: a field named otherwise could never be asked for.
    [Fact]
    public void Paths_leaves_out_names_ArtAt_refuses()
    {
        var paths = UiGameLook.ArtPaths("longs.");
        Assert.Equal(["longs.ok"], paths);
        Assert.All(UiGameLook.ArtPaths(), p => Assert.Matches("^[A-Za-z0-9_]+(\\.[A-Za-z0-9_]+)*$", p));
    }

    [Theory]
    [InlineData("icons.", 5)]
    [InlineData("menu.", 3)]
    [InlineData("menu.icon", 1)]
    [InlineData("zzz", 0)]
    [InlineData("ICONS.", 0)]  // ordinal: the prefix is case-sensitive, as the paths are
    public void Paths_keeps_the_paths_that_start_with_the_prefix(string prefix, int count)
    {
        Assert.Equal(count, UiGameLook.ArtPaths(prefix).Count);
    }

    [Fact]
    public void The_prefix_filter_keeps_the_order_and_the_whole_paths()
    {
        Assert.Equal(["icons.flameIcon", "icons.statusIcons.bed", "icons.statusIcons.bedStandlone",
            "icons.statusIcons.happy", "icons.taming.tamingAlert"], UiGameLook.ArtPaths("icons."));
        Assert.Equal(["menu.button.standalone.background", "menu.fancyBox.frameFull", "menu.icon"],
            UiGameLook.ArtPaths("menu."));
    }

    [Fact]
    public void An_empty_or_null_prefix_is_the_whole_list()
    {
        var all = UiGameLook.ArtPaths();
        Assert.Same(all, UiGameLook.ArtPaths(""));
        Assert.Same(all, UiGameLook.ArtPaths(null));
        Assert.Empty(UiGameLook.ArtPaths("zzz.nothing"));
    }

    // The tree is the build's static reflection: walked once, kept. A test's reset walks it again.
    [Fact]
    public void The_walk_is_kept_for_the_process()
    {
        var first = UiGameLook.ArtPaths();
        Assert.Same(first, UiGameLook.ArtPaths());
        UiGameLook.ResetDeclaredPathsForTests();
        var second = UiGameLook.ArtPaths();
        Assert.NotSame(first, second);
        Assert.Equal(first, second);
    }

    // ---- the gates ----

    [Fact]
    public void Without_the_theme_service_there_are_no_paths()
    {
        Assert.NotEmpty(UiGameLook.ArtPaths());  // warm: the walk ran and is kept
        _backend.Tables.Remove(ThemeNative.Service);
        ThemeNative.ResetForTests();
        UiGameLook.ResetDeclaredPathsForTests();
        Assert.False(UiGameLook.Available);
        Assert.Empty(UiGameLook.ArtPaths());
    }

    [Fact]
    public void Without_kiln_types_there_are_no_paths_until_it_comes()
    {
        _backend.Tables.Remove(TypesNative.Name);
        UiGameLook.ResetDeclaredPathsForTests();
        Assert.Empty(UiGameLook.ArtPaths());  // no table: nothing walked, nothing kept
        _backend.Tables[TypesNative.Name] = _typesTable;  // it comes up (a boot later than the first ask)
        Assert.Equal(Expected, UiGameLook.ArtPaths());
    }

    [Fact]
    public void Without_the_bundle_there_are_no_paths()
    {
        foreach (var old in _types.Where(t => t.Value.Name == "FbUiBundle").Select(t => t.Key).ToList())
            _types.Remove(old);
        UiGameLook.ResetDeclaredPathsForTests();
        Assert.Empty(UiGameLook.ArtPaths());
    }
}
