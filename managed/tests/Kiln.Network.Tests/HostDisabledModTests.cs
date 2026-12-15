// SPDX-License-Identifier: MIT
// Reproduction and regression tests for the host-join / fault-disabled mod sequence:
//   1. Client opens its own offline world with a side:both, clients:mod mod loaded -> WELCOME.
//   2. Client joins a non-Kiln (vanilla) server; a posted callback faults 5 times and the fault policy disables the mod.
//   3. Without restarting, the host reopens its own offline world -> must get WELCOME (no global slot-0 bypass, no
//      empty "This server requires mods you do not have: " refusal).
//   4. Stable server declarations (KilnClientMods vanilla protection, Required modpack advertisement) survive transient
//      faults, while LocalMods/StatedModClients stay consistent on Loaded mods (failing closed on remote clients with
//      missing or disabled mods, and restoring enforcement immediately on reload/re-enable).
using System.Collections.Concurrent;
using System.Reflection;
using Kiln.Host;
using Xunit;

namespace Kiln.Network.Tests;

[Collection(nameof(SteamGuardRelayTests))]  // NetEngine, NetAdvertise, ModsBackend and KilnText statics
public sealed class HostDisabledModTests : IDisposable
{
    private const uint HostPeer = 0x100;       // machine slot 0 ((HostPeer & 0x7F) == 0): the host's own client
    private const uint RemotePeer = 0x181;     // a remote Kiln client (slot 1)
    private const uint RemotePeer2 = 0x182;    // another remote Kiln client (slot 2)
    private const string ModId = "altar-helper";
    private const string ModVersion = "1.2.3";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-host-disabled-" + Guid.NewGuid().ToString("N"));
    private readonly AdmissionTests.FakeGate _gate = new();
    private readonly LoopTransport _loop = new();
    private readonly bool _modsLoaded = Lifecycle.ModsLoaded;
    private readonly string? _oldKilnRoot = TryKilnRoot();

    private sealed class LoopTransport : INetTransport
    {
        public readonly ConcurrentQueue<(uint From, byte[] Frame)> Inbox = new();
        public readonly List<(uint To, byte[] Frame)> Sent = [];
        public bool RouteClientToHost = true;

        public int Send(uint peer, byte[] frame)
        {
            var copy = frame.ToArray();
            Sent.Add((peer, copy));
            if (peer == NetNative.PeerServer)
            {
                if (RouteClientToHost) Inbox.Enqueue((HostPeer, copy));
            }
            else if (peer == HostPeer)
            {
                Inbox.Enqueue((NetNative.PeerServer, copy));
            }
            return NetNative.Ok;
        }

        public NetNative.Status Status() => new() { Roles = NetNative.RoleServer | NetNative.RoleClient, ServerReady = 1, ClientReady = 1, MaxFrame = 1200 };
        public NetNative.PeerInfo? Info(uint peer) => new NetNative.PeerInfo { Peer = peer, Flags = NetNative.PeerProved };
        public int Kick(uint peer, uint reason) => NetNative.Ok;

        public void Pump()
        {
            while (Inbox.TryDequeue(out var item)) NetEngine.OnFrame(item.From, item.Frame);
        }

        public void Clear()
        {
            Sent.Clear();
            while (Inbox.TryDequeue(out _)) { }
        }
    }

    private sealed class QuietHost : IHostServices
    {
        private ulong _next = 1;
        public ulong OwnerCreate(string id) => _next++;
        public void OwnerRevoke(ulong owner) { }
        public void Log(LogLevel level, string text) { }
    }

    public HostDisabledModTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "kiln", "mods"));
        Directory.CreateDirectory(Path.Combine(_root, "kiln", "data"));
        var localesDir = Path.Combine(_root, "kiln", "locales");
        Directory.CreateDirectory(localesDir);
        File.WriteAllText(Path.Combine(localesDir, "de.json"),
            """{"refusal":{"named":"{server} hat dieses Spiel abgewiesen.","modpack":"Der Kiln Launcher bietet das Modpack dieses Servers an.","no_reason":"Vom Server abgewiesen."}}""");
        KilnPaths.Root = Path.Combine(_root, "kiln");
        NetNative.TestTransport = _loop;
        NetEngine.TestServerRole = true;
        NetEngine.TestHosting = true;
        NetEngine.UseConfigForTests(new NetworkConfig());  // default policy (ModSyncStated = false)
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = _gate;
        NetAdvertise.Reset();
        Lifecycle.ModsLoaded = true;
        KilnText.ResetForTests();
    }

    public void Dispose()
    {
        NetEngine.OnPeer(NetNative.PeerServer, false);
        NetEngine.OnPeer(HostPeer, false);
        NetEngine.OnPeer(RemotePeer, false);
        NetEngine.OnPeer(RemotePeer2, false);
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = null;
        NetEngine.UseConfigForTests(new NetworkConfig());
        NetNative.TestTransport = null;
        NetEngine.TestServerRole = null;
        NetEngine.TestHosting = null;
        ModsBackend.Current = null;
        Lifecycle.ModsLoaded = _modsLoaded;
        KilnText.ResetForTests();
        NetAdvertise.Reset();
        RefreshAndSettle();
        if (_oldKilnRoot is not null) KilnPaths.Root = _oldKilnRoot;
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static string? TryKilnRoot()
    {
        try { return KilnPaths.Root; } catch { return null; }
    }

    private string WriteMod(string id = ModId, string version = ModVersion, string side = "both", string clients = "mod")
    {
        var dir = Path.Combine(_root, "kiln", "mods", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "kiln.mod.json"),
            $$"""{"id": "{{id}}", "name": "Altar Helper", "version": "{{version}}", "apiVersion": "0.2", "side": "{{side}}", "clients": "{{clients}}"}""");
        return dir;
    }

    private ModManager StartManager()
    {
        var mods = new ModManager(new QuietHost(), Path.Combine(_root, "kiln", "mods"), Path.Combine(_root, "kiln", "data"),
            new ModManagerOptions { Side = ManifestSide.Client });
        mods.LoadAll();
        ModsBackend.Current = mods;
        return mods;
    }

    private static TickInfo Step(ulong step) => HostAccess.Tick(step, (uint)step, 1, 40_000_000, 40.0);

    private static void Settle()
    {
        var computing = typeof(NetAdvertise).GetField("_computing", BindingFlags.NonPublic | BindingFlags.Static)!;
        var until = DateTime.UtcNow.AddSeconds(10);
        while ((int)computing.GetValue(null)! != 0 && DateTime.UtcNow < until) Thread.Sleep(5);
        Assert.Equal(0, (int)computing.GetValue(null)!);
    }

    private static void RefreshAndSettle()
    {
        NetAdvertise.Refresh();
        Settle();
    }

    private NetPeer ConnectHostOfflineWorld()
    {
        _loop.Clear();
        _loop.RouteClientToHost = true;
        NetEngine.TestServerRole = true;
        NetEngine.TestHosting = true;
        NetEngine.OnPeer(HostPeer, true);
        NetEngine.OnPeer(NetNative.PeerServer, true);
        NetEngine.ServerLink!.NextHelloAt = DateTime.UtcNow.AddSeconds(-1);
        for (var i = 0; i < 3; i++)
        {
            NetEngine.ClientUiFrame();
            _loop.Pump();
        }
        return NetEngine.ServerPeers().Single(x => x.Id == HostPeer);
    }

    private void DisconnectHostOfflineWorld()
    {
        NetEngine.OnPeer(NetNative.PeerServer, false);
        NetEngine.OnPeer(HostPeer, false);
    }

    private Wire.Reject? LastRejectTo(uint peer) =>
        _loop.Sent.Where(s => s.To == peer && Wire.TryHeader(s.Frame, out var t) && t == Wire.Type.Reject)
            .Select(s => Wire.DecodeReject(s.Frame)).LastOrDefault();

    private Wire.Hello? LastHelloFromClient() =>
        _loop.Sent.Where(s => s.To == NetNative.PeerServer && Wire.TryHeader(s.Frame, out var t) && t == Wire.Type.Hello)
            .Select(s => Wire.DecodeHello(s.Frame)).LastOrDefault();

    [Fact]
    public void Host_reopens_offline_world_after_clients_mod_is_disabled_and_re_enables_on_reload()
    {
        WriteMod();
        using var mods = StartManager();
        Assert.Equal(ModState.Loaded, Mods.Get(ModId)!.State);

        // 1. Offline world #1 starts cleanly with the clients:mod mod loaded.
        RefreshAndSettle();
        Assert.Contains(ModId, NetAdvertise.StatedModClients);
        Assert.Contains(ModId, NetAdvertise.KilnClientMods);
        Assert.Contains(NetAdvertise.Required, r => r.Id == ModId);

        var firstHost = ConnectHostOfflineWorld();
        Assert.Equal(NetPeerState.Ready, firstHost.State);
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerLink!.State);
        Assert.Contains(LastHelloFromClient()!.Mods, m => m.Id == ModId && m.Version == ModVersion);
        DisconnectHostOfflineWorld();

        // 2. Client joins a non-Kiln server (no answer to HELLO); the mod invokes a server-only callback via Scheduler.Post
        //    and is disabled by the fault policy after five faults.
        _loop.Clear();
        _loop.RouteClientToHost = false;
        NetEngine.TestServerRole = false;
        NetEngine.TestHosting = false;
        NetEngine.OnPeer(NetNative.PeerServer, true);
        NetEngine.ServerLink!.NextHelloAt = DateTime.UtcNow.AddSeconds(-1);
        NetEngine.ClientUiFrame();
        Assert.Equal(NetPeerState.Connecting, NetEngine.ServerLink.State);

        var loaded = mods.Find(ModId)!;
        for (ulong s = 1; s <= ModManager.MaxFaults; s++)
        {
            loaded.ModContext.Scheduler.Post(() => throw new InvalidOperationException("Build.Bases failed on joined client"));
            mods.Pre(Step(s), []);
        }
        Assert.Equal(ModState.Disabled, Mods.Get(ModId)!.State);
        NetEngine.OnPeer(NetNative.PeerServer, false);

        // 3. Without restarting the process, the host opens its own offline world again.
        //    First before NetAdvertise.Tick() has run (eliminating stale cached StatedModClients):
        var reopenedBeforeTick = ConnectHostOfflineWorld();
        Assert.DoesNotContain(LastHelloFromClient()!.Mods, m => m.Id == ModId);  // LocalMods stays Loaded-only
        Assert.Null(LastRejectTo(HostPeer));
        Assert.Equal(NetPeerState.Ready, reopenedBeforeTick.State);
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerLink!.State);
        DisconnectHostOfflineWorld();

        //    And after NetAdvertise.Tick() updates the background snapshot:
        NetAdvertise.Tick();
        Settle();
        Assert.DoesNotContain(ModId, NetAdvertise.StatedModClients);
        // Stable network declarations survive transient faults: vanilla protection and modpack advertisement stay intact.
        Assert.Contains(ModId, NetAdvertise.KilnClientMods);
        Assert.Contains(NetAdvertise.Required, r => r.Id == ModId);
        Assert.True(VanillaGate.ShouldRefuse(new NetworkConfig(), false, NetAdvertise.KilnClientMods.Count, 0, true));

        var reopenedAfterTick = ConnectHostOfflineWorld();
        Assert.Null(LastRejectTo(HostPeer));
        Assert.Equal(NetPeerState.Ready, reopenedAfterTick.State);
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerLink!.State);
        DisconnectHostOfflineWorld();

        // 4. Operator/player reloads (re-enables) the mod -> active handshake enforcement resumes immediately, even before
        //    the next periodic NetAdvertise.Tick().
        Assert.True(mods.Reload(ModId, out var reloadErr), reloadErr);
        Assert.Equal(ModState.Loaded, Mods.Get(ModId)!.State);

        // Remote client lacking the reloaded mod fails closed with a populated refusal reason and details.
        _loop.Clear();
        NetEngine.TestServerRole = true;
        NetEngine.OnPeer(RemotePeer, true);
        NetEngine.OnFrame(RemotePeer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 11, [], [], new Dictionary<string, string>())));
        var remote = NetEngine.ServerPeers().Single(x => x.Id == RemotePeer);
        Assert.Equal(NetPeerState.Rejected, remote.State);
        var reject = LastRejectTo(RemotePeer);
        Assert.NotNull(reject);
        Assert.Equal([$"{ModId} {ModVersion} (missing)"], reject!.Details);
        Assert.Contains($"{ModId} {ModVersion} (missing)", reject.Reason);
        Assert.False(reject.Reason.TrimEnd().EndsWith(':'));
        NetEngine.OnPeer(RemotePeer, false);

        // Remote client with the reloaded mod is accepted.
        _loop.Clear();
        NetEngine.OnPeer(RemotePeer2, true);
        NetEngine.OnFrame(RemotePeer2, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 12,
            [new Wire.ModEntry(ModId, ModVersion, ModSide.Both)], [], new Dictionary<string, string>())));
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerPeers().Single(x => x.Id == RemotePeer2).State);
        NetEngine.OnPeer(RemotePeer2, false);

        // Local host also connects cleanly with the reloaded mod.
        var afterReload = ConnectHostOfflineWorld();
        Assert.Equal(NetPeerState.Ready, afterReload.State);
        Assert.Contains(LastHelloFromClient()!.Mods, m => m.Id == ModId && m.Version == ModVersion);
        DisconnectHostOfflineWorld();

        NetAdvertise.Tick();
        Settle();
        Assert.Contains(ModId, NetAdvertise.StatedModClients);
    }

    [Fact]
    public void No_global_slot_zero_bypass_when_loaded_stated_mod_is_genuinely_missing()
    {
        WriteMod();
        using var mods = StartManager();
        RefreshAndSettle();

        // Slot 0 peer (the host's machine slot) sends a HELLO that genuinely omits the loaded clients:mod mod:
        // must still be refused — no blanket slot-0 bypass.
        _loop.Clear();
        NetEngine.OnPeer(HostPeer, true);
        NetEngine.OnFrame(HostPeer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 21, [], [], new Dictionary<string, string>())));
        var p = NetEngine.ServerPeers().Single(x => x.Id == HostPeer);
        Assert.Equal(NetPeerState.Rejected, p.State);
        var reject = LastRejectTo(HostPeer);
        Assert.NotNull(reject);
        Assert.Equal([$"{ModId} {ModVersion} (missing)"], reject!.Details);
        Assert.Contains($"{ModId} {ModVersion} (missing)", reject.Reason);
    }

    [Fact]
    public void Remote_client_with_disabled_mod_fails_closed_against_server_with_loaded_mod()
    {
        WriteMod();
        using var clientMods = StartManager();
        var loaded = clientMods.Find(ModId)!;
        for (ulong s = 1; s <= ModManager.MaxFaults; s++)
        {
            loaded.ModContext.Scheduler.Post(() => throw new InvalidOperationException("client fault"));
            clientMods.Pre(Step(s), []);
        }
        Assert.Equal(ModState.Disabled, Mods.Get(ModId)!.State);

        // Capture the real HELLO produced by a client whose mod is Disabled.
        _loop.Clear();
        _loop.RouteClientToHost = false;
        NetEngine.TestServerRole = false;
        NetEngine.TestHosting = false;
        NetEngine.OnPeer(NetNative.PeerServer, true);
        NetEngine.ServerLink!.NextHelloAt = DateTime.UtcNow.AddSeconds(-1);
        NetEngine.ClientUiFrame();
        var clientHelloFrame = _loop.Sent.Single(s => s.To == NetNative.PeerServer).Frame;
        var decodedHello = Wire.DecodeHello(clientHelloFrame);
        Assert.DoesNotContain(decodedHello.Mods, m => m.Id == ModId);
        NetEngine.OnPeer(NetNative.PeerServer, false);

        // Switch to a server where the same mod IS Loaded and feed that client HELLO into it.
        Assert.True(clientMods.Reload(ModId, out var err), err);
        Assert.Equal(ModState.Loaded, Mods.Get(ModId)!.State);
        RefreshAndSettle();

        _loop.Clear();
        NetEngine.TestServerRole = true;
        NetEngine.TestHosting = false;
        NetEngine.OnPeer(RemotePeer, true);
        NetEngine.OnFrame(RemotePeer, clientHelloFrame);
        var peer = NetEngine.ServerPeers().Single(x => x.Id == RemotePeer);
        Assert.Equal(NetPeerState.Rejected, peer.State);
        var reject = LastRejectTo(RemotePeer)!;
        Assert.Equal([$"{ModId} {ModVersion} (missing)"], reject.Details);
        Assert.Contains($"{ModId} {ModVersion} (missing)", reject.Reason);

        var notice = NetRefusal.Notice("Ember Isles", reject.Reason, reject.Details, modpack: false);
        Assert.Contains($"{ModId} {ModVersion}", notice);
        Assert.Contains("It needs a mod you don't have:", notice);
    }

    [Fact]
    public void Legacy_empty_mod_list_refusal_notice_uses_localized_fallback_instead_of_dangling_colon()
    {
        var en = NetRefusal.Notice("Ember Isles", "This server requires mods you do not have: ", [], modpack: true);
        Assert.DoesNotContain("This server requires mods you do not have:", en);
        Assert.Contains(KilnText.T("refusal.no_reason"), en);
        Assert.Contains(KilnText.T("refusal.modpack"), en);

        KilnText.Configure("de");
        var de = NetRefusal.Notice("Ember Isles", "This server requires mods you do not have: ", [], modpack: false);
        Assert.DoesNotContain("This server requires mods you do not have:", de);
        Assert.Contains("Vom Server abgewiesen.", de);
        Assert.Contains(KilnText.T("refusal.no_reason"), de);
    }

    [Fact]
    public void Unloaded_mod_is_removed_from_stated_handshake_and_stable_declarations()
    {
        WriteMod();
        using var mods = StartManager();
        RefreshAndSettle();
        Assert.Contains(ModId, NetAdvertise.StatedModClients);
        Assert.Contains(ModId, NetAdvertise.KilnClientMods);
        Assert.Contains(NetAdvertise.Required, r => r.Id == ModId);

        Assert.True(mods.Unload(ModId, out _));
        Assert.Equal(ModState.Unloaded, Mods.Get(ModId)!.State);

        NetAdvertise.Tick();
        Settle();
        Assert.DoesNotContain(ModId, NetAdvertise.StatedModClients);
        Assert.DoesNotContain(ModId, NetAdvertise.KilnClientMods);
        Assert.DoesNotContain(NetAdvertise.Required, r => r.Id == ModId);
    }

    [Fact]
    public void Refusal_details_preserve_mod_identities_and_never_emit_empty_reason()
    {
        var entries = new[]
        {
            new ModEntry(ModId, "Altar Helper", ModVersion, _root, ModSide.Both, ModState.Loaded, null, [], 0, null),
        };
        var details = NetEngine.StatedRefusalDetails([ModId, "mystery-mod", "known-mod"], ["known-mod 2.0.0 (missing)"], entries);
        Assert.Equal([$"{ModId} {ModVersion} (missing)", "mystery-mod (missing)", "known-mod 2.0.0 (missing)"], details);

        var emptyBoot = new Dictionary<string, (string Id, string Version, string Name, bool Personal)>(StringComparer.Ordinal);
        var reason = NetEngine.RefusalReason(details, emptyBoot);
        Assert.Contains($"{ModId} {ModVersion} (missing)", reason);
        Assert.Contains("mystery-mod (missing)", reason);
        Assert.Contains("known-mod 2.0.0 (missing)", reason);

        var fallback = NetEngine.RefusalReason([], emptyBoot);
        Assert.Equal(NetEngine.DefaultRefusalReason, fallback);
        Assert.False(fallback.TrimEnd().EndsWith(':'));

        var parsed = NetRefusal.NamedMods(["mystery-mod (missing)", "bad-mod (client has 1.0.0)", $"{ModId} {ModVersion} (missing)"]);
        Assert.Equal([("mystery-mod", "", (string?)null), (ModId, ModVersion, (string?)null)], parsed);

        var notice = NetRefusal.Notice("Ember Isles", "", ["mystery-mod (missing)"], modpack: false);
        Assert.Contains("\n  mystery-mod\n", notice);
        Assert.DoesNotContain("mystery-mod \n", notice);

        var defaultEn = NetRefusal.Notice("Ember Isles", NetEngine.DefaultRefusalReason, [], modpack: false);
        Assert.Contains(KilnText.T("refusal.no_reason"), defaultEn);

        KilnText.Configure("de");
        var defaultDe = NetRefusal.Notice("Ember Isles", NetEngine.DefaultRefusalReason, [], modpack: false);
        Assert.Contains("Vom Server abgewiesen.", defaultDe);
        Assert.Contains(KilnText.T("refusal.no_reason"), defaultDe);
        Assert.DoesNotContain(NetEngine.DefaultRefusalReason, defaultDe);
    }
}
