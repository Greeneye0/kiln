// SPDX-License-Identifier: MIT
// Build.Bases diagnostics: distinguish a genuine off-thread call (must run on the tick thread) from a wrong-role call
// running on the client's driver tick thread without a local server world (joined client or main menu, where native
// kiln.build bases_list returns KILN_ERR_WRONG_THREAD because g_api->on_tick_thread checks the server world's thread).
using System.Numerics;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

[Collection(nameof(BuildGuardTests))]
public sealed class BuildBasesDiagnosticTests
{
    private sealed class RoleBackend(IKilnBackend inner, bool isTickThread, bool onServerWorldThread) : IKilnBackend
    {
        public string Version => inner.Version;
        public bool IsTickThread => isTickThread;
        public bool OnServerWorldThread => onServerWorldThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);
        public ulong OwnerCreate(string id) => inner.OwnerCreate(id);
        public bool CanRevokeOwners => inner.CanRevokeOwners;
        public void OwnerRevoke(ulong owner) => inner.OwnerRevoke(owner);
    }

    private static KilnHarness Start()
    {
        FakeBuildTable.Use();
        var kiln = new KilnHarness();
        kiln.Step(2);
        FakeBuildTable.Reset();
        return kiln;
    }

    private static void WithBackend(bool isTickThread, bool onServerWorldThread, Action body)
    {
        var previous = Backend.Current;
        Backend.Current = new RoleBackend(previous, isTickThread, onServerWorldThread);
        try { body(); }
        finally { Backend.Current = previous; }
    }

    [Fact]
    public async Task Off_thread_call_reports_tick_thread_requirement()
    {
        using var kiln = Start();
        var ex = Assert.Throws<InvalidOperationException>(() =>
            WithBackend(isTickThread: false, onServerWorldThread: false, () => _ = Build.Bases));
        Assert.Contains("tick thread", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Scheduler.Post", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("joined client", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Real background thread via Task.Run against the live harness:
        var bg = await Assert.ThrowsAsync<InvalidOperationException>(() => Task.Run(() => _ = Build.Bases));
        Assert.Contains("tick thread", bg.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Scheduler.Post", bg.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Joined_client_tick_call_reports_missing_local_server_world_instead_of_tick_thread()
    {
        using var kiln = Start();
        // On a joined client (or main menu), Scheduler.Post runs on the client driver thread:
        // Game.IsTickThread is true, Backend.OnServerWorldThread is false, and native bases_list returns WrongThread.
        FakeBuildTable.BasesResultOverride = BuildNative.WrongThread;
        var ex = Assert.Throws<InvalidOperationException>(() =>
            WithBackend(isTickThread: true, onServerWorldThread: false, () => _ = Build.Bases));
        Assert.Contains("local server world", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("joined client", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Game.IsHost", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("must run on the tick thread", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Scheduler.Post", ex.Message, StringComparison.Ordinal);

        // Build.Check(WrongThread) on the same wrong-role context gives the same honest diagnostic, not tick-thread.
        var checkEx = Assert.Throws<InvalidOperationException>(() =>
            WithBackend(isTickThread: true, onServerWorldThread: false, () => Build.Check(BuildNative.WrongThread, "bases")));
        Assert.Contains("local server world", checkEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("must run on the tick thread", checkEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Server_world_thread_native_wrong_thread_retains_tick_thread_message()
    {
        using var kiln = Start();
        FakeBuildTable.BasesResultOverride = BuildNative.WrongThread;
        var ex = Assert.Throws<InvalidOperationException>(() =>
            WithBackend(isTickThread: true, onServerWorldThread: true, () => _ = Build.Bases));
        Assert.Contains("kiln.build bases must run on the tick thread", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Server_world_thread_returns_bases_and_handles_unavailable()
    {
        using var kiln = Start();
        var expected = new PlayerBase(new EntityId(42), new WorldPosition(10, 20, 30), new Vector3(40, 40, 40), Abandoned: false);
        FakeBuildTable.WaterBases = [expected];
        WithBackend(isTickThread: true, onServerWorldThread: true, () =>
        {
            var bases = Build.Bases;
            Assert.Single(bases);
            Assert.Equal(expected.Altar, bases[0].Altar);
            Assert.Equal(expected.Center, bases[0].Center);
            Assert.Equal(expected.Half, bases[0].Half);
        });

        FakeBuildTable.BaseReadsAvailable = false;
        WithBackend(isTickThread: true, onServerWorldThread: true, () => Assert.Empty(Build.Bases));
    }

    [Fact]
    public void Joined_client_posted_callback_faults_disable_mod_with_wrong_role_diagnostic()
    {
        FakeBuildTable.Use();
        using var kiln = new KilnHarness(new KilnHarnessOptions { ThrowOnModFault = false });
        FakeBuildTable.Reset();
        FakeBuildTable.BasesResultOverride = BuildNative.WrongThread;
        var mod = kiln.Load<BasesCallerMod>(new ModManifest("bases-caller"));
        kiln.Step(1);
        for (var i = 0; i < 5; i++)
        {
            Assert.True(Mods.Send(mod.Id, "post", null));
            kiln.Run(() => WithBackend(isTickThread: true, onServerWorldThread: false, () => kiln.Step(2)));
        }
        var entry = Mods.Get("bases-caller")!;
        Assert.Equal(ModState.Disabled, entry.State);
        Assert.NotNull(entry.Error);
        Assert.Contains("local server world", entry.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("must run on the tick thread", entry.Error!, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class BasesCallerMod : Mod
    {
        public override void OnLoad()
        {
            Context.Messages.On("post", msg => Context.Scheduler.Post(() => _ = Build.Bases));
        }
    }
}
