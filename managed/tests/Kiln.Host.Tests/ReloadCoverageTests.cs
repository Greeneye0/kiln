// SPDX-License-Identifier: MIT
// What `reload <id>` covers (docs/kiln/architecture.md "What reload <id> covers"): what it cannot change
// is refused with the reason first rather than half-applied.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class ReloadCoverageTests : ModsFixture
{
    private static string RepoRoot([CallerFilePath] string self = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "..", "..", ".."));

    // `reload <id>` of a native mod (native.json: kiln-core's DLLs, never unloaded) said "mod <id> is not loaded"; it now says why.
    [Fact]
    public void AReloadOfANativeModIsRefusedAsRestartRequired()
    {
        using var manager = NewManager(new FakeHost());
        var drop = Directory.CreateDirectory(Path.Combine(Root, "native", "fps-unlock")).FullName;
        File.WriteAllText(Path.Combine(drop, "native.json"), """{"format": 1, "id": "fps-unlock", "version": "1.0.0", "dlls": ["a.dll"]}""");
        Directory.CreateDirectory(Path.Combine(Root, "state"));
        File.WriteAllText(Path.Combine(Root, "state", "native.json"),
            """{"format": 1, "pid": 1, "written": "2026-11-25T20:00:00Z", "policy": "always", "mods": [{"id": "creative-mode"}]}""");
        var r = manager.ReloadCore("fps-unlock");
        Assert.False(r.Ok);
        Assert.StartsWith("RestartRequired: fps-unlock is a native mod (native.json)", r.Message);
        Assert.StartsWith("RestartRequired: creative-mode is a native mod", manager.ReloadCore("creative-mode").Message);  // a profile's, from kiln-core's state
        Assert.Equal("mod nothing-here is not loaded", manager.ReloadCore("nothing-here").Message);
    }

    [Fact]
    public void The_control_poller_only_consumes_live_opt_in_mod_triggers()
    {
        var state = Directory.CreateDirectory(Path.Combine(Root, "state")).FullName;
        var unrelated = Directory.CreateDirectory(Path.Combine(Root, "unrelated")).FullName;
        var trigger = Path.Combine(unrelated, "reload");
        File.WriteAllText(trigger, "unrelated");
        File.WriteAllText(Path.Combine(state, "native.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            mods = new[] { new { id = "stale", reload = true, state = "loaded", folder = unrelated } }
        }));
        var host = (HostRuntime)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(HostRuntime));
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        void Set(string field, object data) => typeof(HostRuntime).GetField(field, flags)!.SetValue(host, data);
        Set("_reloadableNativeFolders", Array.Empty<(string, string)>());
        var commands = new System.Collections.Concurrent.ConcurrentQueue<(string, string, bool)>();
        Set("_controlIn", commands);
        void Look() => typeof(HostRuntime).GetMethod("LookNativeReloadTriggers", flags)!.Invoke(host, [true]);
        Look();
        Assert.True(File.Exists(trigger));
        Assert.Empty(commands);
        Set("_reloadableNativeFolders", new[] { ("current", unrelated) });
        Look();
        Look();
        Assert.False(File.Exists(trigger));
        Assert.Equal(("reload current", Path.Combine(unrelated, "hotload.status"), true), Assert.Single(commands));
    }

    [Fact]
    public void ReloadableNativeModRoutesThroughKilnNativeReload()
    {
        var fake = new FakeNativeReload();
        fake.Entries["hot-native"] = new NativeReloadEntry("hot-native", 1, true, 0, 0, 1, 65536, NativeReloadResult.None, "");
        fake.Entries["static-native"] = new NativeReloadEntry("static-native", 1, false, 0, 0, 1, 65536, NativeReloadResult.None, "");
        fake.NextReply = new NativeReloadReply(NativeReloadResult.Ok, "reloaded to generation 2 (1.2 ms)");

        using var manager = NewManager(new FakeHost(), new ModManagerOptions { NativeReload = fake });
        var dropStatic = Directory.CreateDirectory(Path.Combine(Root, "native", "static-native")).FullName;
        File.WriteAllText(Path.Combine(dropStatic, "native.json"), """{"format": 1, "id": "static-native", "version": "1.0.0", "dlls": ["s.dll"]}""");

        // Reloadable native mod succeeds through kiln.native.reload.
        Assert.True(manager.IsReloadableNativeMod("hot-native"));
        Assert.False(manager.IsReloadableNativeMod("static-native"));
        var ok = manager.ReloadCore("hot-native");
        Assert.True(ok.Ok);
        Assert.Equal("reloaded to generation 2 (1.2 ms)", ok.Message);
        Assert.Equal(["hot-native"], ok.Affected);

        // Refusals (declined, world-loading, player-joining, busy) propagate directly with clear reason.
        foreach (var (code, msg) in new[]
        {
            (NativeReloadResult.Declined, "reload declined by hot-native: busy writing save"),
            (NativeReloadResult.WorldLoading, "reload refused while the world is loading"),
            (NativeReloadResult.PlayerJoining, "reload refused while a player is joining"),
            (NativeReloadResult.Busy, "reload busy: another native mod reload is already in progress"),
        })
        {
            fake.NextReply = new NativeReloadReply(code, msg);
            var r = manager.ReloadCore("hot-native");
            Assert.False(r.Ok);
            Assert.Equal(msg, r.Message);
            Assert.Empty(r.Affected);
        }

        // Non-reloadable native mod keeps exact RestartRequired message.
        var nr = manager.ReloadCore("static-native");
        Assert.False(nr.Ok);
        Assert.StartsWith("RestartRequired: static-native is a native mod (native.json)", nr.Message);
    }

    [Theory]
    [InlineData((int)NativeReloadResult.Ok, "reloaded to generation 2 (1.2 ms)", "ok: reloaded to generation 2 (1.2 ms)\n")]
    [InlineData((int)NativeReloadResult.InitFailed, "reload failed (init returned 1); generation 2 resumed", "refused (init-failed): reload failed (init returned 1); generation 2 resumed\n")]
    [InlineData((int)NativeReloadResult.Declined, "reload declined by hot-native: busy", "refused (declined): reload declined by hot-native: busy\n")]
    [InlineData((int)NativeReloadResult.PlayerJoining, "reload refused while a player is joining", "refused (player-joining): reload refused while a player is joining\n")]
    public void The_status_file_says_the_reason_code(int result, string answer, string line)
    {
        var fake = new FakeNativeReload();
        fake.Entries["hot-native"] = new NativeReloadEntry("hot-native", 1, true, 0, 0, 1, 65536, NativeReloadResult.None, "");
        fake.Entries["static-native"] = new NativeReloadEntry("static-native", 1, false, 0, 0, 1, 65536, NativeReloadResult.None, "");
        fake.NextReply = new NativeReloadReply((NativeReloadResult)result, answer);
        using var manager = NewManager(new FakeHost(), new ModManagerOptions { NativeReload = fake });
        var host = (HostRuntime)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(HostRuntime));
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(HostRuntime).GetField("_mods", flags)!.SetValue(host, manager);
        var folder = Directory.CreateDirectory(Path.Combine(Root, "status")).FullName;

        string Status(string id)
        {
            var file = Path.Combine(folder, id + ".status");
            typeof(HostRuntime).GetMethod("Execute", flags)!.Invoke(host, [$"reload {id}", file, true]);
            Assert.True(SpinWait.SpinUntil(() => File.Exists(file) && new FileInfo(file).Length > 0, TimeSpan.FromSeconds(10)));
            return File.ReadAllText(file);
        }

        Assert.Equal(line, Status("hot-native"));
        Assert.StartsWith("refused (not-reloadable): ", Status("static-native"));
        Assert.StartsWith("refused (not-found): ", Status("nothing-here"));
    }

    [Fact]
    public void The_reason_codes_are_the_native_ones()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "native", "core", "src", "native_mods.cpp"));
        var native = System.Text.RegularExpressions.Regex.Matches(source, @"case KILN_NATIVE_RELOAD_([A-Z_]+): return ""([a-z-]+)"";")
            .ToDictionary(m => m.Groups[1].Value.Replace("_", ""), m => m.Groups[2].Value, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Enum.GetValues<NativeReloadResult>().Length, native.Count);
        foreach (var result in Enum.GetValues<NativeReloadResult>()) Assert.Equal(native[result.ToString()], result.Code());
    }

    [Fact]
    public unsafe void The_native_table_reads_the_full_id_and_the_live_trigger_directory()
    {
        // Fill the native offsets independently of NativeModReloader's private declarations.
        var host = new FakeHost();
        nint* table = stackalloc nint[7];
        new Span<nint>(table, 7).Clear();
        host.Services["kiln.native.reload"] = (nint)table;
        var loader = new NativeModReloader(host);
        ((uint*)table)[0] = 48;
        ((uint*)table)[1] = 1;
        Assert.Empty(loader.TriggerFolders());
        ((uint*)table)[0] = 56;
        table[1] = (nint)(delegate* unmanaged[Cdecl]<uint*, int>)&Count;
        table[2] = (nint)(delegate* unmanaged[Cdecl]<uint, byte*, int>)&Get;
        table[6] = (nint)(delegate* unmanaged[Cdecl]<uint, KilnStr*, int>)&DirectoryFor;
        fixed (byte* path = "test/ä"u8)
        {
            _directory = path;
            try { Assert.Equal((new string('a', 64), "test/ä"), Assert.Single(loader.TriggerFolders())); }
            finally
            {
                host.Services.Remove("kiln.native.reload");
                _directory = null;
            }
        }
    }

    private static unsafe byte* _directory;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Count(uint* count) { *count = 2; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Get(uint index, byte* info)
    {
        if (*(uint*)info != 368) return -1;
        *(uint*)(info + 8) = index;
        new Span<byte>(info + 40, 64).Fill((byte)'a');
        info[104] = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int DirectoryFor(uint index, KilnStr* folder)
    {
        *folder = new KilnStr { Ptr = _directory, Len = (nuint)"test/ä"u8.Length };
        return 0;
    }

    private sealed class FakeNativeReload : INativeReload
    {
        public Dictionary<string, NativeReloadEntry> Entries { get; } = new(StringComparer.Ordinal);
        public NativeReloadReply NextReply { get; set; } = new(NativeReloadResult.NotFound, "not found");
        public bool Available => true;
        public NativeReloadEntry? Find(string id) => Entries.TryGetValue(id, out var e) ? e : null;
        public NativeReloadReply Reload(string id) => NextReply;
    }
}
