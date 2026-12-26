// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>The handler that starts the service of a pack section nothing registered yet (GameDataSectionStarter). Until
/// 0.2.0-dev.33.29 it asked for the whole of kiln.gamedata's status to read the "waiting" list: a walk of the store and
/// every clone's definition, 12 ms and 146 KB of a server step every 500 steps.</summary>
public sealed unsafe class GameDataSectionStarterTests : FakeTableTest
{
    private static int _statusCalls, _waitingCalls;
    private static string _waiting = "[]";

    private readonly IModsBackend? _previousMods = ModsBackend.Current;
    private readonly bool _previousModsLoaded = Lifecycle.ModsLoaded;
    private readonly List<string> _tempDirs = [];

    public GameDataSectionStarterTests()
    {
        _statusCalls = _waitingCalls = 0;
        _waiting = "[]";
        var t = Alloc<GameDataNative.WaitingTable>();
        t->V1Creatures.V1Buffs.V1.Header = new ServiceHeader { Size = (uint)sizeof(GameDataNative.WaitingTable), Version = GameDataNative.Version };
        t->V1Creatures.V1Buffs.V1.Status = &FakeStatus;
        t->Waiting = &FakeWaiting;
        Serve(GameDataNative.Service, &t->V1Creatures.V1Buffs.V1, typeof(Content), "_gd");
        Swap(typeof(Content), "_gdTried", false);
        GameDataSectionStarter.ResetForTests();
    }

    public override void Dispose()
    {
        GameDataSectionStarter.ResetForTests();
        ModsBackend.Current = _previousMods;
        Lifecycle.ModsLoaded = _previousModsLoaded;
        foreach (var d in _tempDirs)
            try { Directory.Delete(d, recursive: true); } catch (IOException) { }
        base.Dispose();
    }

    private static HashSet<string> Tried =>
        (HashSet<string>)typeof(GameDataSectionStarter).GetField("Tried", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(byte* buf, nuint cap, nuint* len)
    {
        _statusCalls++;
        return Copy($"{{\"ready\":true,\"waiting\":{_waiting}}}", buf, cap, len);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeWaiting(byte* buf, nuint cap, nuint* len)
    {
        _waitingCalls++;
        return Copy(_waiting, buf, cap, len);
    }

    // The starter's own lines about Kiln.Blocks, whatever came of it. Kiln.Blocks and another test's late task may log at any
    // moment, from another thread.
    private string[] BlocksStarts
    {
        get
        {
            lock (Backend.Lines)
                return [.. Backend.Lines.Where(l => l.Contains("Kiln.Content: start", StringComparison.Ordinal) && l.Contains(" Kiln.Blocks", StringComparison.Ordinal)
                    || l.Contains("Kiln.Content: a mod has a blocks/ folder", StringComparison.Ordinal))];
        }
    }

    // as the native copy_out, without allocating: the cost test counts this thread's bytes
    private static int Copy(string json, byte* buf, nuint cap, nuint* len)
    {
        var n = Encoding.UTF8.GetByteCount(json);
        *len = (nuint)n;
        if ((nuint)n >= cap) return ContentNative.BufferTooSmall;
        Encoding.UTF8.GetBytes(json, new Span<byte>(buf, n));
        buf[n] = 0;
        return 0;
    }

    // the steps the handler looks at (every 50th; none of them is one of its blocks/ polls)
    private static void Looks(int count)
    {
        for (var i = 0; i < count; i++) GameDataSectionStarter.Tick((ulong)(2000 + i * 50 + 13));
    }

    [Fact]
    public void A_look_with_nothing_waiting_reads_the_list_alone_and_allocates_nothing()
    {
        Assert.Equal(176, sizeof(GameDataNative.WaitingTable));
        Looks(5);  // the first call's own setup
        _waitingCalls = _statusCalls = 0;
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        Looks(200);
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        Assert.Equal(200, _waitingCalls);
        Assert.Equal(0, _statusCalls);
        Assert.InRange(bytes, 0, 200 * 8);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(80)]  // a list longer than the buffer on the stack
    public void A_waiting_section_starts_its_service_once(int names)
    {
        _waiting = "[" + string.Concat(Enumerable.Range(1, names - 1).Select(i => $"\"another-mods-section-{i}\",")) + "\"structures\"]";
        Looks(3);
        Assert.Contains("structures", Tried);
        Assert.Single(Backend.Lines, l => l.Contains("for the waiting pack section \"structures\"", StringComparison.Ordinal));
        Assert.Equal(0, _statusCalls);
    }

    [Fact]
    public void Main_menu_steps_start_blocks_immediately_after_mods_load_without_waiting_250_ticks()
    {
        const ulong menuStepBase = 1UL << 40;
        var dir = Path.Combine(Path.GetTempPath(), $"kiln-gd-blocks-{Guid.NewGuid():N}");
        _tempDirs.Add(dir);
        Directory.CreateDirectory(Path.Combine(dir, "blocks"));
        File.WriteAllText(Path.Combine(dir, "blocks", "patches.json"), """{"format":1,"resourcePatches":[]}""");
        var mod = new ModEntry("patch-only", "Patch Only", "1.0.0", dir, ModSide.Client, ModState.Loaded, null, [], 0,
            new ModInfo("patch-only", "Patch Only", "1.0.0", dir));
        ModsBackend.Current = new StaticMods(mod);
        Lifecycle.ModsLoaded = false;

        // Before ModsLoaded, MenuStepBase + 1 does not trigger the initial check (nor wait on % 250).
        GameDataSectionStarter.Tick(menuStepBase + 1);
        Assert.Empty(BlocksStarts);

        // As soon as Mods.LoadAll finishes, the very next client menu step (step >= 2^40, step % 250 != 17) starts Kiln.Blocks.
        Lifecycle.ModsLoaded = true;
        GameDataSectionStarter.Tick(menuStepBase + 2);
        Assert.Single(BlocksStarts);
    }

    [Fact]
    public void Hot_loaded_blocks_mod_after_initial_check_is_still_started_on_the_250_step_poll()
    {
        const ulong menuStepBase = 1UL << 40;
        ModsBackend.Current = new StaticMods();
        Lifecycle.ModsLoaded = true;
        // Initial check runs right away when no mod has blocks/ yet.
        GameDataSectionStarter.Tick(menuStepBase + 1);
        Assert.Empty(BlocksStarts);

        // A mod with blocks/ is hot-loaded later in the session.
        var dir = Path.Combine(Path.GetTempPath(), $"kiln-gd-hot-{Guid.NewGuid():N}");
        _tempDirs.Add(dir);
        Directory.CreateDirectory(Path.Combine(dir, "blocks"));
        var mod = new ModEntry("hot-mod", "Hot Mod", "1.0.0", dir, ModSide.Client, ModState.Loaded, null, [], 0,
            new ModInfo("hot-mod", "Hot Mod", "1.0.0", dir));
        ModsBackend.Current = new StaticMods(mod);

        // Non-poll ticks do not re-scan every frame; the 250-step poll still picks it up.
        GameDataSectionStarter.Tick(menuStepBase + 2);
        Assert.Empty(BlocksStarts);
        var nextPoll = menuStepBase + 2;
        while (nextPoll % 250 != 17) nextPoll++;
        GameDataSectionStarter.Tick(nextPoll);
        Assert.Single(BlocksStarts);
    }

    [Fact]
    public void Hosted_server_world_starts_blocks_quickly_after_main_menu_check_found_none()
    {
        const ulong menuStepBase = 1UL << 40;
        ModsBackend.Current = new StaticMods();
        Lifecycle.ModsLoaded = true;
        // Client main menu runs its initial check with no client blocks mods loaded.
        GameDataSectionStarter.Tick(menuStepBase + 1);
        Assert.Empty(BlocksStarts);

        // Player hosts a world: server-only mod with blocks/ loads and the server world starts at step 1.
        var dir = Path.Combine(Path.GetTempPath(), $"kiln-gd-hosted-{Guid.NewGuid():N}");
        _tempDirs.Add(dir);
        Directory.CreateDirectory(Path.Combine(dir, "blocks"));
        var srvMod = new ModEntry("hosted-srv", "Hosted Srv", "1.0.0", dir, ModSide.Server, ModState.Loaded, null, [], 0,
            new ModInfo("hosted-srv", "Hosted Srv", "1.0.0", dir));
        ModsBackend.Current = new StaticMods(srvMod);

        // Must pick up the server-only blocks mod by step 7 (without waiting for step 17 or 250).
        for (ulong s = 1; s <= 7; s++) GameDataSectionStarter.Tick(s);
        Assert.Single(BlocksStarts);
    }

    private sealed class StaticMods(params ModEntry[] entries) : IModsBackend
    {
        public IReadOnlyList<ModEntry> All => entries;
        public ModSide Side => ModSide.Client;
        public ModEntry? Get(string id) => Array.Find(entries, e => e.Id == id);
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }
}
