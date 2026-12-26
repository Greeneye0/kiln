// SPDX-License-Identifier: MIT
// What `reload <id>` covers (docs/kiln/architecture.md "What reload <id> covers"): what it cannot change
// is refused with the reason first rather than half-applied.
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class ReloadCoverageTests : ModsFixture
{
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

    private sealed class FakeNativeReload : INativeReload
    {
        public Dictionary<string, NativeReloadEntry> Entries { get; } = new(StringComparer.Ordinal);
        public NativeReloadReply NextReply { get; set; } = new(NativeReloadResult.NotFound, "not found");
        public bool Available => true;
        public NativeReloadEntry? Find(string id) => Entries.TryGetValue(id, out var e) ? e : null;
        public NativeReloadReply Reload(string id) => NextReply;
    }
}
