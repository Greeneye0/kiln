// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>Kiln's periodic readers of the definitions list read it only once kiln.internal.registry's export revision has moved
/// (late steps, 2026-12-22: the list is 545 KB of JSON on the owner's server and four readers built it over and over). Here: the
/// launcher's file (DefinitionsExport) and the gem placeholders. MissingContent: MissingPlacedTests; the item remap:
/// Kiln.Replication.Tests.</summary>
public sealed unsafe class DefinitionsReadTests : FakeTableTest
{
    private static int _reads;
    private static string _list = "[]";
    private static ulong _revision;

    private readonly string _root = Directory.CreateTempSubdirectory("kiln-definitions-read").FullName;
    private readonly string _wasRoot = KilnPaths.Root;

    public DefinitionsReadTests()
    {
        (_reads, _list, _revision) = (0, List("chest"), 1);
        KilnPaths.Root = _root;
    }

    public override void Dispose()
    {
        _afterRead = null;
        StandInItems.Set([]);
        KilnPaths.Root = _wasRoot;
        DefinitionsExport.ResetForTests();
        GemPlaceholders.ResetForTests();
        GameDataMissing.ResetForTests();  // the revision's table is this test's
        base.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>kiln.content's table, and kiln.internal.registry as kiln-content.dll publishes it: <paramref name="version"/> 6 has
    /// the export revision, 5 is a kiln-content.dll without it.</summary>
    private void Setup(uint version)
    {
        var content = Alloc<ContentNative.Table>();
        content->Header = new ServiceHeader { Size = (uint)sizeof(ContentNative.Table), Version = 4 };
        content->Define = &FakeDefine;
        content->Definitions = &FakeDefinitions;
        // in place, not looked up: the lookup starts the service (Content.Init), which this table has no functions for. A run of
        // this class alone would be the first to look it up.
        Swap(typeof(Content), "_table", Box(content));

        var registry = Alloc<ContentSync.BalanceRevisionTable>();
        registry->Size = version >= 6 ? ContentSync.BalanceRevisionTable.SizeV6 : ContentSync.BalanceRevisionTable.SizeV5;
        registry->Version = version;
        if (version >= 6) registry->ExportRevision = &FakeExportRevision;
        Backend.Tables[ContentSync.BalanceRevisionTable.Name] = (nint)registry;

        DefinitionsExport.ResetForTests();
        GemPlaceholders.ResetForTests();
        GameDataMissing.ResetForTests();
    }

    private static string List(params string[] names) =>
        "[" + string.Join(",", names.Select((n, i) =>
            $"{{\"kind\":\"item\",\"guid\":\"{new Guid(i + 1, 0, 0, new byte[8])}\",\"id\":\"0x{i + 1:x8}\",\"name\":\"{n}\",\"state\":\"registered\",\"worlds\":[\"server\"],\"definition\":{{}}}}")) + "]";

    private static string Written() => File.ReadAllText(DefinitionsExport.FilePath);

    /// <summary>What the calling thread allocated in <paramref name="steps"/>.</summary>
    private static long Allocated(Action steps)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        steps();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    // The content service ticks the export on every 25th step.
    private static void Export(ulong from, ulong to)
    {
        for (var step = from; step <= to; step += 25) DefinitionsExport.Tick(step);
    }

    [Fact]
    public void The_launchers_file_is_read_again_only_after_the_list_moved()
    {
        Setup(6);
        DefinitionsExport.Tick(12);
        Assert.Equal(1, _reads);
        Assert.Contains("\"chest\"", Written(), StringComparison.Ordinal);

        Export(37, 62);  // the first quiet looks run the code once
        Action quiet = static () => Export(87, 1012);
        Assert.Equal(0, Allocated(quiet));
        Assert.Equal(1, _reads);

        _list = List("chest", "bench");  // a mod loaded late
        _revision++;
        DefinitionsExport.Tick(1037);
        Assert.Equal(2, _reads);
        Assert.Contains("\"bench\"", Written(), StringComparison.Ordinal);
    }

    private static Action? _afterRead;

    [Fact]
    public void An_export_cannot_erase_a_stand_in_added_after_the_copy()
    {
        Setup(6);
        StandInItems.Set([]);
        _afterRead = () => StandInItems.Add(2);
        DefinitionsExport.Tick(12);
        Assert.True(StandInItems.Has(2));
        _afterRead = null;
        DefinitionsExport.Tick(37); // look again even when the revision did not move
        Assert.False(StandInItems.Has(2));
        Assert.Equal(2, _reads);
    }

    [Fact]
    public void A_world_that_refused_an_item_can_still_be_waiting_for_the_stand_in()
    {
        Setup(6);
        _list = List("head").Replace("\"state\":\"registered\"", "\"state\":\"error\",\"refused\":true", StringComparison.Ordinal);
        DefinitionsExport.Tick(12);
        Assert.True(StandInItems.Has(1));
        _list = List("head");
        _revision++;
        DefinitionsExport.Tick(37);
        Assert.False(StandInItems.Has(1));
    }

    [Fact]
    public void The_stand_ins_follow_the_list_with_no_read_of_their_own()
    {
        Setup(6);
        StandInItems.Set([]);
        _list = List("chest", "head").Replace("\"name\":\"head\"", "\"name\":\"head\",\"placeholder\":true", StringComparison.Ordinal);
        DefinitionsExport.Tick(12);
        Assert.Equal((false, true), (StandInItems.Has(1), StandInItems.Has(2)));
        var version = StandInItems.Version;
        Export(37, 512);
        Assert.Equal((1, version), (_reads, StandInItems.Version));

        _list = List("chest", "head");  // the mod is back
        _revision++;
        DefinitionsExport.Tick(537);
        Assert.False(StandInItems.Has(2));
        Assert.Equal(2, _reads);

        // the record of a mod that went while the server runs says so in its state, a stand-in's too: its id is nobody's
        _list = List("chest", "head").Replace("\"name\":\"head\",\"state\":\"registered\"",
            "\"name\":\"head\",\"placeholder\":true,\"state\":\"orphaned\"", StringComparison.Ordinal);
        _revision++;
        DefinitionsExport.Tick(562);
        Assert.False(StandInItems.Has(2));
    }

    [Fact]
    public void Recipes_at_the_gem_forge_are_counted_in_the_same_read()
    {
        Setup(6);
        GemForgeRecipes.ResetForTests();
        var moved = 0;
        GemForgeRecipes.Changed += () => moved++;
        try
        {
            DefinitionsExport.Tick(12);
            Assert.Equal((0, 0), (GemForgeRecipes.Count, moved));
            _list = $"[{{\"kind\":\"recipe\",\"guid\":\"{new Guid(9, 0, 0, new byte[8])}\",\"state\":\"registered\",\"definition\":{{\"station\":\"{GemForgeRecipes.Workshop}\"}}}}]";
            _revision++;
            Export(37, 62);
            Assert.Equal((1, 1, 2), (GemForgeRecipes.Count, moved, _reads));
        }
        finally { GemForgeRecipes.ResetForTests(); }
    }

    [Fact]
    public void What_the_revision_leaves_out_reaches_the_launchers_file_within_1500_steps()
    {
        Setup(6);
        DefinitionsExport.Tick(12);
        _list = _list.Replace("\"state\":\"registered\"", "\"state\":\"registered\",\"warnings\":[\"no icon\"]", StringComparison.Ordinal);
        Export(37, 1487);
        Assert.Equal(1, _reads);
        DefinitionsExport.Tick(1512);
        Assert.Equal(2, _reads);
        Assert.Contains("no icon", Written(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_that_could_not_be_written_is_tried_again_at_the_next_look()
    {
        Setup(6);
        var folder = Path.GetDirectoryName(DefinitionsExport.FilePath)!;
        File.WriteAllText(folder, "a file where the state folder belongs");
        DefinitionsExport.Tick(12);
        File.Delete(folder);
        DefinitionsExport.Tick(37);
        Assert.Equal(2, _reads);
        Assert.Contains("\"chest\"", Written(), StringComparison.Ordinal);
    }

    [Fact]
    public void Without_the_export_revision_the_launchers_file_is_compared_at_every_look()
    {
        Setup(5);
        Export(12, 62);
        Assert.Equal(3, _reads);
    }

    // The service ticks on every step; the placeholders are counted on every 120th.
    private static void Gems(ulong from, ulong to)
    {
        for (var step = from; step <= to; step++) GemPlaceholders.Tick(step);
    }

    [Fact]
    public void The_gem_placeholders_are_counted_again_only_after_the_list_moved()
    {
        Setup(6);
        Gems(1, 240);
        Assert.Equal(1, _reads);

        Action quiet = static () => Gems(241, 1240);
        Assert.Equal(0, Allocated(quiet));
        Assert.Equal(1, _reads);

        _revision++;  // a placeholder made or a mod's definition back
        Gems(1241, 1320);
        Assert.Equal(2, _reads);
    }

    [Fact]
    public void Without_the_export_revision_the_gem_placeholders_are_counted_every_120_steps()
    {
        Setup(5);
        Gems(1, 360);
        Assert.Equal(3, _reads);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong FakeExportRevision() => _revision;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefine(ulong owner, uint kind, NativeStr json, byte* report, nuint cap, nuint* len) => ContentNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefinitions(byte* buffer, nuint cap, nuint* length)
    {
        var bytes = Encoding.UTF8.GetBytes(_list);
        *length = (nuint)bytes.Length;
        if (cap <= *length) return ContentNative.BufferTooSmall;
        bytes.CopyTo(new Span<byte>(buffer, (int)cap));
        buffer[bytes.Length] = 0;
        _afterRead?.Invoke();
        _reads++;  // one read is one full copy (the size is asked first)
        return ContentNative.Ok;
    }
}
