// SPDX-License-Identifier: MIT
// The item remap decides what a player without a mod sees of its items. It reads the definitions list again only once
// kiln.internal.registry's export revision has moved (late steps, 2026-12-22: the list is 545 KB of JSON and the remap built
// it every 2 s), and every change to the Kiln-only items reaches its table at the next due step.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Xunit;

namespace ReplicationTests;

[Collection("sidecars")]  // runs alone: it swaps Kiln's backend and the statics of the remap and of the wrappers it reads
public sealed unsafe class RemapDefinitionsTests : IDisposable
{
    private sealed class Tables : IKilnBackend
    {
        public readonly Dictionary<string, nint> Served = new(StringComparer.Ordinal);
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => Served.GetValueOrDefault(name);
    }

    private const uint Wood = 10, Sword = 20, Bow = 30;

    private static int _reads;
    private static ulong _revision;
    private static (uint Id, string State)[] _defined = [];
    private static uint[] _remapped = [];  // the ids the installed table remaps
    private static int _installs;

    private readonly Tables _backend = new();
    private readonly IKilnBackend _previous = Kiln.Backend.Current;
    private readonly List<(FieldInfo Field, object? Was)> _restore = [];
    private readonly ReplNetNative.Table* _net;

    public RemapDefinitionsTests()
    {
        (_reads, _revision, _defined, _remapped, _installs) = (0, 1, [(Sword, "registered")], [], 0);
        Kiln.Backend.Current = _backend;
        GameDataMissing.ResetForTests();  // its cache of the revision's table

        var content = (ContentNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ContentNative.Table));
        content->Header = new ServiceHeader { Size = (uint)sizeof(ContentNative.Table), Version = 4 };
        content->Define = &FakeDefine;
        content->Definitions = &FakeDefinitions;
        Set(typeof(Content), "_table", Pointer.Box(content, typeof(ContentNative.Table*)));

        _net = (ReplNetNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ReplNetNative.Table));
        _net->Capabilities = &FakeCapabilities;
        _net->RemapSet = &FakeRemapSet;
        _net->RemapStatsFn = &FakeRemapStats;

        Set(typeof(Items), "_table", Pointer.Box(null, typeof(Items).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!.FieldType));
        Set(typeof(Items).Assembly.GetType("Kiln.ItemCatalog", throwOnError: true)!, "_all", new[] { Info(Wood), Info(Sword), Info(Bow) });
        Set(typeof(ItemRemap), "_siteCache", new ReplNetNative.ItemSite[] { new() { ComponentHash = 1, Count = 1 } });
        foreach (var field in (string[])["_kilnOnlyDefs", "_kilnOnlyAt"]) Set(typeof(ItemRemap), field, null);
        Set(typeof(ItemRemap), "_active", false);
        Set(typeof(ItemRemap), "_tableKey", 0UL);
        Set(typeof(ItemRemap), "_kilnOnly", 0);
        Set(typeof(ItemRemap), "_sites", 0);
        Set(typeof(ItemRemap), "_withoutLook", 0);
    }

    public void Dispose()
    {
        foreach (var (field, was) in Enumerable.Reverse(_restore)) field.SetValue(null, was);
        GameDataMissing.ResetForTests();
        Kiln.Backend.Current = _previous;
    }

    private void Set(Type owner, string name, object? value)
    {
        var field = owner.GetField(name, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new InvalidOperationException($"{owner.Name}.{name} not found");
        _restore.Add((field, field.GetValue(null)));
        field.SetValue(null, value);
    }

    private void ServeRevision()
    {
        var registry = (ContentSync.BalanceRevisionTable*)NativeMemory.AllocZeroed((nuint)sizeof(ContentSync.BalanceRevisionTable));
        (registry->Size, registry->Version) = (ContentSync.BalanceRevisionTable.SizeV6, ContentSync.BalanceRevisionTable.Version6);
        registry->ExportRevision = &FakeRevision;
        _backend.Served[ContentSync.BalanceRevisionTable.Name] = (nint)registry;
    }

    private static ItemInfo Info(uint id) => new(new ItemId(id), $"item{id}", null, 100, ItemCategory.Materials, ItemRarity.Common, false, 1, 1, 0, 0, default);

    /// <summary>A due step of the tick with the item registry's size unchanged.</summary>
    private void Due(int times = 1)
    {
        for (var i = 0; i < times; i++) ItemRemap.RefreshTable(_net, itemsChanged: false);
    }

    private void Define(params (uint Id, string State)[] defined)
    {
        _defined = defined;
        _revision++;
    }

    [Fact]
    public void A_quiet_server_reads_the_list_once()
    {
        ServeRevision();
        Due(10);  // 1,200 steps
        Assert.Equal(1, _reads);
        Assert.Equal([Sword], _remapped);
        Assert.Equal(1, _installs);
    }

    [Fact]
    public void A_mod_loaded_late_reaches_the_table_at_the_next_due_step()
    {
        ServeRevision();
        Due(2);
        Define((Sword, "registered"), (Bow, "registered"));
        Due();
        Assert.Equal([Sword, Bow], _remapped);
        Assert.Equal(2, _reads);
    }

    [Fact]
    public void A_returning_placeholder_reaches_the_table_at_the_next_due_step()
    {
        ServeRevision();
        Define((Sword, "registered"), (Bow, "pending"));  // recorded, not in a world yet
        Due(2);
        Assert.Equal([Sword], _remapped);
        Define((Sword, "registered"), (Bow, "orphaned"));  // back, its mod gone again: clients still do not have it
        Due();
        Assert.Equal([Sword, Bow], _remapped);
    }

    [Fact]
    public void A_world_change_reaches_the_table_at_the_next_due_step()
    {
        ServeRevision();
        Due(2);
        Define((Sword, "pending"));  // the world went: in no registry
        Due();
        Assert.Empty(_remapped);
        Define((Sword, "registered"), (Bow, "registered"));  // the next world has both
        Due();
        Assert.Equal([Sword, Bow], _remapped);
    }

    [Fact]
    public void A_changed_item_count_reads_the_list_whatever_the_revision_says()
    {
        ServeRevision();
        Due();
        _defined = [(Sword, "registered"), (Bow, "registered")];  // no revision moved
        ItemRemap.RefreshTable(_net, itemsChanged: true);
        Assert.Equal([Sword, Bow], _remapped);
    }

    [Fact]
    public void Without_the_export_revision_the_list_is_read_at_every_due_step()
    {
        Due(3);
        Assert.Equal(3, _reads);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong FakeRevision() => _revision;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefine(ulong owner, uint kind, NativeStr json, byte* report, nuint cap, nuint* len) => ContentNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefinitions(byte* buffer, nuint cap, nuint* length)
    {
        var json = "[" + string.Join(",", _defined.Select(d =>
            $"{{\"kind\":\"item\",\"guid\":\"{new Guid((int)d.Id, 0, 0, new byte[8])}\",\"id\":\"0x{d.Id:x8}\",\"name\":\"item{d.Id}\",\"state\":\"{d.State}\",\"definition\":{{}}}}")) + "]";
        var bytes = Encoding.UTF8.GetBytes(json);
        *length = (nuint)bytes.Length;
        if (cap <= *length) return ContentNative.BufferTooSmall;
        bytes.CopyTo(new Span<byte>(buffer, (int)cap));
        buffer[bytes.Length] = 0;
        _reads++;  // one read is one full copy (the size is asked first)
        return ContentNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeCapabilities() => ReplNetNative.CapRemap;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRemapSet(ReplNetNative.ItemSite* sites, uint siteCount, uint* game, uint gameCount, ReplNetNative.ItemMap* map, uint count)
    {
        _remapped = new uint[count];
        for (var i = 0; i < count; i++) _remapped[i] = map[i].From;
        if (count > 0) _installs++;
        return ReplNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRemapStats(ReplNetNative.RemapStats* stats)
    {
        (stats->Sites, stats->Running) = (1, 1);
        return ReplNative.Ok;
    }
}
