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
using System.Runtime.CompilerServices;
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

    private string WriteMod(string id = ModId, string version = ModVersion, string side = "both", string? clients = "mod", string name = "Altar Helper")
    {
        var dir = Path.Combine(_root, "kiln", "mods", id);
        Directory.CreateDirectory(dir);
        var clientsField = clients is null ? "" : $$""", "clients": "{{clients}}" """;
        File.WriteAllText(Path.Combine(dir, "kiln.mod.json"),
            $$"""{"id": "{{id}}", "name": "{{name}}", "version": "{{version}}", "apiVersion": "0.2", "side": "{{side}}"{{clientsField}}}""");
        return dir;
    }

    private ModManager StartManager(ManifestSide side = ManifestSide.Client, HostProfile? profile = null)
    {
        var mods = new ModManager(new QuietHost(), Path.Combine(_root, "kiln", "mods"), Path.Combine(_root, "kiln", "data"),
            new ModManagerOptions { Side = side, Profile = profile ?? HostProfile.Legacy });
        mods.LoadAll();
        ModsBackend.Current = mods;
        return mods;
    }

    private static string RepoLocalesDir([CallerFilePath] string self = "")
    {
        var dir = Path.GetDirectoryName(self);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "runtime", "locales");
            if (Directory.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }
        throw new DirectoryNotFoundException("Could not locate runtime/locales from " + self);
    }

    private sealed class SwitchingModsBackend(params IReadOnlyList<ModEntry>[] sequence) : IModsBackend
    {
        private int _reads;
        public int Reads => _reads;
        public IReadOnlyList<ModEntry> All
        {
            get
            {
                var idx = Math.Min(_reads, sequence.Length - 1);
                _reads++;
                return sequence[idx];
            }
        }
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => sequence[0].FirstOrDefault(m => m.Id == id);
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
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

    /// <summary>The player's side of a join that a server refuses for a mod this game has, off after errors: the REJECT a
    /// server with <see cref="ModId"/> sends to a client without it.</summary>
    private static Wire.Reject RefusedFor(params string[] details) =>
        new(NetEngine.RefusalReason(details, new Dictionary<string, (string Id, string Version, string Name, bool Personal)>(StringComparer.Ordinal)), details);

    private static void SwitchOff(ModManager mods, string id = ModId)
    {
        var mod = mods.Find(id)!;
        for (ulong s = 1; s <= ModManager.MaxFaults; s++)
        {
            mod.ModContext.Scheduler.Post(() => throw new InvalidOperationException("client fault"));
            mods.Pre(Step(s), []);
        }
        Assert.Equal(ModState.Disabled, Mods.Get(id)!.State);
    }

    private static string[] Names(System.Text.Json.Nodes.JsonObject entry, string key) =>
        entry[key] is System.Text.Json.Nodes.JsonArray a ? a.Select(n => n!.GetValue<string>()).ToArray() : [];

    [Theory]
    [InlineData("en", "It needs a mod that was switched off after errors since the game started:")]
    [InlineData("de", null)]
    [InlineData("es", null)]
    [InlineData("fr", null)]
    [InlineData("it", null)]
    [InlineData("ja", null)]
    [InlineData("ko", null)]
    [InlineData("pl", null)]
    [InlineData("pt-BR", null)]
    [InlineData("ru", null)]
    [InlineData("zh-CN", null)]
    public void A_refusal_for_a_mod_that_is_off_after_errors_says_so_in_every_language(string language, string? english)
    {
        WriteMod();
        using var mods = StartManager();
        SwitchOff(mods);
        KilnText.Directory = RepoLocalesDir();
        KilnText.Configure(language);

        var reject = RefusedFor($"{ModId} {ModVersion} (missing)");
        foreach (var modpack in new[] { false, true })
        {
            var notice = NetRefusal.Notice("Ember Isles", reject.Reason, reject.Details, modpack);
            Assert.Contains($"\n  {ModId} {ModVersion}\n", notice);
            Assert.Contains("kiln.log", notice);
            Assert.DoesNotContain(KilnText.T("refusal.needs_one"), notice);  // never "a mod you don't have"
            Assert.DoesNotContain(KilnText.T("refusal.add"), notice);        // never "add it in the launcher"
            Assert.DoesNotContain(KilnText.T("refusal.modpack"), notice);
            if (english is not null)
            {
                Assert.Contains(english, notice);
                Assert.Contains("Restart the game and join again.", notice);
            }
            else
            {
                KilnText.Configure("en");
                var en = NetRefusal.Notice("Ember Isles", reject.Reason, reject.Details, modpack).Split('\n');
                KilnText.Configure(language);
                var here = notice.Split('\n');
                Assert.NotEqual(en[1], here[1]);
                Assert.NotEqual(en[^1], here[^1]);
            }
        }
    }

    /// <summary>The seen case: a server that needs a mod, the mod switched off in its world, and the player joining again.</summary>
    [Fact]
    public void The_next_join_after_a_mod_was_switched_off_in_a_world_carries_the_mod_again()
    {
        WriteMod();
        using var mods = StartManager();
        mods.InWorld = true;  // HostRuntime: a world runs
        SwitchOff(mods);
        NetEngine.OnPeer(NetNative.PeerServer, false);

        mods.GiveNewChances();  // HostRuntime: the first menu frame after the world
        Assert.Equal(ModState.Loaded, Mods.Get(ModId)!.State);
        RefreshAndSettle();
        _loop.Clear();
        _loop.RouteClientToHost = false;
        NetEngine.TestServerRole = false;
        NetEngine.TestHosting = false;
        NetEngine.OnPeer(NetNative.PeerServer, true);
        NetEngine.ServerLink!.NextHelloAt = DateTime.UtcNow.AddSeconds(-1);
        NetEngine.ClientUiFrame();
        var hello = _loop.Sent.Single(s => s.To == NetNative.PeerServer).Frame;
        Assert.Contains(Wire.DecodeHello(hello).Mods, m => m.Id == ModId && m.Version == ModVersion);
        NetEngine.OnPeer(NetNative.PeerServer, false);

        // the server that needs the mod lets this client in
        _loop.Clear();
        NetEngine.TestServerRole = true;
        NetEngine.OnPeer(RemotePeer, true);
        NetEngine.OnFrame(RemotePeer, hello);
        Assert.Null(LastRejectTo(RemotePeer));
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerPeers().Single(x => x.Id == RemotePeer).State);
    }

    [Fact]
    public void Last_server_json_keeps_a_mod_that_is_off_after_errors_apart_from_the_missing_ones()
    {
        WriteMod();
        WriteMod(id: "other-mod", version: "2.0.0");
        using var mods = StartManager();
        SwitchOff(mods);
        SwitchOff(mods, "other-mod");
        var advert = new NetServerAdvert("srv-test", "Ember Isles", Game.KilnVersion, null, [], 0, false, false);
        // the third is not on this PC, and the server has another version of the second: those two the launcher can bring
        string[] details = [$"{ModId} {ModVersion} (missing)", "other-mod 2.1.0 (missing)", "third-mod 1.0.0 (missing)"];
        var entry = LastServer.Answer("rejected", "r", advert, null, details, hosted: false, [], _root, DateTime.UtcNow);
        Assert.Equal([ModId], Names(entry, "switchedOff"));
        Assert.Equal(["other-mod", "third-mod"], Names(entry, "missing"));
        var line = LastServer.LogLine(entry);
        Assert.Contains($"switched off after errors in this session: {ModId}", line);

        var notice = NetRefusal.Notice("Ember Isles", "r", details, modpack: false);
        Assert.Contains("other-mod 2.1.0 (you have 2.0.0)", notice);
        Assert.Contains("third-mod 1.0.0", notice);
        Assert.Contains(KilnText.T("refusal.add"), notice);  // both parts, each with its own way out
        Assert.Contains("kiln.log", notice);

        var welcome = LastServer.Answer("welcome", null, advert, null, null, hosted: false, [], _root, DateTime.UtcNow);
        Assert.Empty(Names(welcome, "switchedOff"));
    }

    [Fact]
    public void A_client_only_mod_cannot_satisfy_a_required_shared_mod_after_restart()
    {
        WriteMod(side: "client");
        using var mods = StartManager();
        SwitchOff(mods);
        var reject = RefusedFor($"{ModId} {ModVersion} (missing)");
        Assert.Equal([ModId], NetRefusal.Missing(reject.Details, []));
        Assert.DoesNotContain("kiln.log", NetRefusal.Notice(null, reject.Reason, reject.Details, false));
    }

    [Fact]
    public void A_single_snapshot_supplies_both_lists_and_the_reason_an_older_launcher_displays()
    {
        var mod = new ModEntry(ModId, "Sample", ModVersion, _root, ModSide.Both, ModState.Disabled, null, [], 0, null);
        var backend = new SwitchingModsBackend([mod], []);
        ModsBackend.Current = backend;
        var pack = new NetModpack("https://example.org/mods.zip", new string('c', 64));
        var advert = new NetServerAdvert("srv-test", "Ember Isles", "0.2.0-dev.33.39", pack, [], 0, false, false);
        var reject = RefusedFor($"{ModId} {ModVersion} (missing)");
        var entry = LastServer.Answer("rejected", reject.Reason, advert, null, reject.Details, false, [], _root, DateTime.UtcNow);
        Assert.Empty(Names(entry, "missing"));
        Assert.Equal([ModId], Names(entry, "switchedOff"));
        Assert.Contains("kiln.log", entry["reason"]!.GetValue<string>());
        Assert.DoesNotContain("missing", entry["reason"]!.GetValue<string>());
        Assert.Null(entry["modpack"]);  // before switchedOff, its presence alone offered Get modpack
        Assert.Equal(1, backend.Reads);
    }

    [Fact]
    public void A_different_version_is_actionable_in_an_older_launcher_too()
    {
        WriteMod();
        using var mods = StartManager();
        SwitchOff(mods);
        var advert = new NetServerAdvert("srv-test", "Ember Isles", null, null, [], 0, false, false);
        var reject = RefusedFor($"{ModId} 2.0.0 (missing)");
        var entry = LastServer.Answer("rejected", reject.Reason, advert, null, reject.Details, false, [], _root, DateTime.UtcNow);
        Assert.Equal([ModId], Names(entry, "missing"));
        Assert.Empty(Names(entry, "switchedOff"));
        Assert.Contains($"{ModId} 2.0.0 (you have {ModVersion})", entry["reason"]!.GetValue<string>());
        Assert.DoesNotContain("Restart", entry["reason"]!.GetValue<string>());
    }

    [Fact]
    public void A_player_switch_after_the_fault_still_takes_precedence()
    {
        var dir = WriteMod();
        using var mods = StartManager();
        SwitchOff(mods);
        File.WriteAllText(Path.Combine(dir, ".disabled"), "");
        var reject = RefusedFor($"{ModId} {ModVersion} (missing)");
        Assert.Equal([ModId], NetRefusal.Missing(reject.Details, []));
        Assert.DoesNotContain("kiln.log", NetRefusal.Notice(null, reject.Reason, reject.Details, false));
    }

    [Fact]
    public void A_mod_the_player_switched_off_is_still_one_to_get()
    {
        var dir = WriteMod();
        File.WriteAllText(Path.Combine(dir, ".disabled"), "");
        using var mods = StartManager();
        Assert.Equal(ModState.Skipped, Mods.Get(ModId)!.State);
        var reject = RefusedFor($"{ModId} {ModVersion} (missing)");
        var notice = NetRefusal.Notice("Ember Isles", reject.Reason, reject.Details, modpack: false);
        Assert.Contains(KilnText.T("refusal.needs_one"), notice);
        Assert.Contains(KilnText.T("refusal.add"), notice);
        Assert.DoesNotContain("kiln.log", notice);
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

    [Fact]
    public void ReloadConfig_and_steady_state_hello_use_cached_declarations_without_tick_disk_io()
    {
        var dir = WriteMod();
        using var mods = StartManager();
        RefreshAndSettle();
        Assert.Contains(ModId, NetAdvertise.StatedModClients);

        // ReloadConfig() calls NetAdvertise.Reset() in production when network.json changes; it must not drop cached
        // mod manifest declarations and force tick-thread disk reads on the next HELLO.
        NetEngine.ReloadConfig();
        Directory.Delete(dir, recursive: true);

        _loop.Clear();
        NetEngine.OnPeer(RemotePeer, true);
        NetEngine.OnFrame(RemotePeer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 31, [], [], new Dictionary<string, string>())));
        var peer = NetEngine.ServerPeers().Single(x => x.Id == RemotePeer);
        Assert.Equal(NetPeerState.Rejected, peer.State);
        Assert.Equal([$"{ModId} {ModVersion} (missing)"], LastRejectTo(RemotePeer)!.Details);
    }

    [Fact]
    public void Stale_compute_does_not_evict_reloaded_mod_cached_declaration()
    {
        var dir = WriteMod(clients: "none");
        using var mods = StartManager();
        var staleSnapshot = Mods.All.ToList();
        RefreshAndSettle();

        // Reload changes clients from "none" -> "mod" with the same version, then an immediate HELLO caches the new load.
        WriteMod(clients: "mod");
        Assert.True(mods.Reload(ModId, out var err), err);

        _loop.Clear();
        NetEngine.OnPeer(RemotePeer, true);
        NetEngine.OnFrame(RemotePeer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 32, [], [], new Dictionary<string, string>())));
        Assert.Equal(NetPeerState.Rejected, NetEngine.ServerPeers().Single(x => x.Id == RemotePeer).State);
        NetEngine.OnPeer(RemotePeer, false);

        // Simulate an older background Compute finishing with the pre-reload snapshot: it must NOT prune the new load.
        var compute = typeof(NetAdvertise).GetMethod("Compute", BindingFlags.NonPublic | BindingFlags.Static)!;
        compute.Invoke(null, [staleSnapshot, KilnPaths.Root]);

        Directory.Delete(dir, recursive: true);
        _loop.Clear();
        NetEngine.OnPeer(RemotePeer2, true);
        NetEngine.OnFrame(RemotePeer2, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 33, [], [], new Dictionary<string, string>())));
        Assert.Equal(NetPeerState.Rejected, NetEngine.ServerPeers().Single(x => x.Id == RemotePeer2).State);
        Assert.Equal([$"{ModId} {ModVersion} (missing)"], LastRejectTo(RemotePeer2)!.Details);
    }

    [Fact]
    public void Matching_client_and_stated_modsync_do_not_read_manifest_on_immediate_hello_before_refresh()
    {
        var dir = WriteMod(clients: "mod");
        var manifest = Path.Combine(dir, "kiln.mod.json");
        var savedManifest = File.ReadAllText(manifest);
        using var mods = StartManager();

        // Remove manifest before any Refresh/Tick: if HandleHello needlessly reads disk for a matching client or a
        // stated modSync policy, it would read null and poison the per-load cache.
        File.Delete(manifest);

        // 1. Default policy with a matching client (e.g. local host): must accept without touching manifest on disk.
        var host = ConnectHostOfflineWorld();
        Assert.Equal(NetPeerState.Ready, host.State);
        DisconnectHostOfflineWorld();

        // 2. Stated modSync: "warn" with a remote client lacking the mod: must accept without touching manifest on disk.
        NetEngine.UseConfigForTests(new NetworkConfig { ModSync = ModSyncPolicy.Warn, ModSyncStated = true });
        _loop.Clear();
        NetEngine.OnPeer(RemotePeer, true);
        NetEngine.OnFrame(RemotePeer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 34, [], [], new Dictionary<string, string>())));
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerPeers().Single(x => x.Id == RemotePeer).State);
        NetEngine.OnPeer(RemotePeer, false);

        // 3. Restore manifest and switch back to default policy: a remote client lacking the mod must now read "mod"
        //    and be refused (proving steps 1 and 2 did not perform uncached tick I/O or cache null).
        File.WriteAllText(manifest, savedManifest);
        NetEngine.UseConfigForTests(new NetworkConfig());
        _loop.Clear();
        NetEngine.OnPeer(RemotePeer2, true);
        NetEngine.OnFrame(RemotePeer2, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 35, [], [], new Dictionary<string, string>())));
        Assert.Equal(NetPeerState.Rejected, NetEngine.ServerPeers().Single(x => x.Id == RemotePeer2).State);
        Assert.Equal([$"{ModId} {ModVersion} (missing)"], LastRejectTo(RemotePeer2)!.Details);
    }

    [Fact]
    public void Stated_refusal_details_do_not_collide_with_channel_prefix_and_handle_question_mark_version()
    {
        var channelMod = new ModEntry("channel", "Channel Mod", "1.0.0", _root, ModSide.Both, ModState.Loaded, null, [], 0, null);
        // Channel entry in missing must never match a mod id named "channel".
        var synthesized = NetEngine.StatedRefusalDetails(["channel"], ["channel other:sync v1 (missing)"], [channelMod]);
        Assert.Equal(["channel 1.0.0 (missing)"], synthesized);

        var matched = NetEngine.StatedRefusalDetails(["channel"], ["channel 1.0.0 (missing)", "channel other:sync v1 (missing)"], [channelMod]);
        Assert.Equal(["channel 1.0.0 (missing)"], matched);

        // RefusalReason with registry + whitespace entries must not emit "Refused by the server.. <registry>".
        var emptyBoot = new Dictionary<string, (string Id, string Version, string Name, bool Personal)>(StringComparer.Ordinal);
        var reg = "registry values differ";
        Assert.Equal(reg, NetEngine.RefusalReason(["   ", reg], emptyBoot, reg));

        // End-to-end HandleHello with a synthetic loaded mod whose Version is "?" must emit "<id> (missing)" (not "?"),
        // parse in NetRefusal.NamedMods, render cleanly in NetRefusal.Notice, and record missing in LastServer.
        var modDir = WriteMod(id: "mystery-mod", version: "1.0.0", side: "both", clients: "mod", name: "Mystery");
        var unknownVersionMod = new ModEntry("mystery-mod", "Mystery", "?", modDir, ModSide.Both, ModState.Loaded, null, [], 0,
            new ModInfo("mystery-mod", "Mystery", "?", modDir));
        ModsBackend.Current = new SwitchingModsBackend([unknownVersionMod]);

        _loop.Clear();
        NetEngine.OnPeer(RemotePeer, true);
        NetEngine.OnFrame(RemotePeer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 36, [], [], new Dictionary<string, string>())));
        var reject = LastRejectTo(RemotePeer);
        Assert.NotNull(reject);
        Assert.Equal(["mystery-mod (missing)"], reject!.Details);
        Assert.Equal([("mystery-mod", "", (string?)null)], NetRefusal.NamedMods(reject.Details));
        var notice = NetRefusal.Notice("Ember Isles", reject.Reason, reject.Details, modpack: false);
        Assert.Contains("\n  mystery-mod\n", notice);
        Assert.DoesNotContain("mystery-mod ?", notice);
        var advert = new NetServerAdvert("srv-test", "Ember Isles", Game.KilnVersion, null, [], 0, false, false);
        var last = LastServer.Answer("rejected", reject.Reason, advert, null, reject.Details, hosted: false, [], _root, DateTime.UtcNow);
        Assert.Equal(["mystery-mod"], last["missing"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void Handshake_whitespace_reason_and_malformed_reject_localize_from_real_locales()
    {
        KilnText.Directory = RepoLocalesDir();
        KilnText.Configure("de");

        using var sub = Events.On<NetClientHandshakeEvent>(e => { e.Refuse = true; e.Reason = "   "; });
        _loop.Clear();
        NetEngine.OnPeer(RemotePeer, true);
        NetEngine.OnFrame(RemotePeer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 37, [], [], new Dictionary<string, string>())));
        var reject = LastRejectTo(RemotePeer);
        Assert.NotNull(reject);
        Assert.Equal(NetEngine.DefaultRefusalReason, reject!.Reason);
        var deNotice = NetRefusal.Notice("Ember Isles", reject.Reason, reject.Details, modpack: false);
        Assert.Contains("Vom Server abgewiesen.", deNotice);
        Assert.DoesNotContain(NetEngine.DefaultRefusalReason, deNotice);

        // Client decoding a truncated/malformed REJECT frame must emit DefaultRefusalReason and localize cleanly.
        string? seenReason = null;
        void OnRejected(string r, IReadOnlyList<string> _) => seenReason = r;
        NetEngine.RejectedHandlers.Add(OnRejected);
        try
        {
            NetEngine.OnPeer(NetNative.PeerServer, true);
            byte[] badReject = [(byte)'K', (byte)'N', 1, (byte)Wire.Type.Reject, 0xFF];
            NetEngine.OnFrame(NetNative.PeerServer, badReject);
            Assert.Equal(NetEngine.DefaultRefusalReason, seenReason);
            Assert.Contains("Vom Server abgewiesen.", NetRefusal.Notice("Ember Isles", seenReason!, [], modpack: false));
            KilnText.Configure("ja");
            Assert.Contains("サーバーに拒否されました。", NetRefusal.Notice("Ember Isles", seenReason!, [], modpack: false));
        }
        finally
        {
            NetEngine.RejectedHandlers.Remove(OnRejected);
        }
    }

    [Fact]
    public void HandleHello_uses_single_consistent_mods_snapshot_including_boot_mod_name()
    {
        var dir = WriteMod(id: "boot-altars", version: "1.0.0", side: "both", clients: "mod", name: "Boot Altars Display");
        var entry = new ModEntry("boot-altars", "Boot Altars Display", "1.0.0", dir, ModSide.Both, ModState.Loaded, null, [], 0,
            new ModInfo("boot-altars", "Boot Altars Display", "1.0.0", dir));
        var switching = new SwitchingModsBackend([entry], []);
        ModsBackend.Current = switching;
        NetEngine.UseConfigForTests(new NetworkConfig { ModSync = ModSyncPolicy.Refuse, ModSyncStated = true, Advertise = false });
        BootGate.TestSource = () => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["boot-altars"] = "1111111111111111222222222222222233333333333333334444444444444444",
        };
        try
        {
            _loop.Clear();
            NetEngine.OnPeer(RemotePeer, true);
            var props = new Dictionary<string, string>(StringComparer.Ordinal) { [BootGate.Key] = "boot-altars=9999999999999999" };
            NetEngine.OnFrame(RemotePeer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 38,
                [new Wire.ModEntry("boot-altars", "1.0.0", ModSide.Both)], [], props)));
            var reject = LastRejectTo(RemotePeer);
            Assert.NotNull(reject);
            Assert.Contains("Boot Altars Display", reject!.Reason);
            Assert.Equal(1, switching.Reads);
        }
        finally
        {
            BootGate.TestSource = null;
        }
    }

    [Fact]
    public void Profile_disabled_and_pending_mods_are_excluded_from_handshake_and_advertisement()
    {
        var dir = WriteMod(id: "profile-off", version: "1.0.0", side: "both", clients: "mod", name: "Profile Off");
        var profile = new HostProfile
        {
            Mode = ProfileMode.Active, Id = "test-profile", Generation = 1, Dropins = false,
            Folders = [new ProfileFolder("profile-off", "1.0.0", dir, Enabled: false)],
        };
        using var mods = StartManager(ManifestSide.Client, profile);
        Assert.Equal((ModState.Skipped, NetAdvertise.DisabledInProfile), (Mods.Get("profile-off")!.State, Mods.Get("profile-off")!.Error));

        RefreshAndSettle();
        Assert.DoesNotContain("profile-off", NetAdvertise.StatedModClients);
        Assert.DoesNotContain("profile-off", NetAdvertise.KilnClientMods);
        Assert.DoesNotContain(NetAdvertise.Required, r => r.Id == "profile-off");

        var host = ConnectHostOfflineWorld();
        Assert.Equal(NetPeerState.Ready, host.State);
        DisconnectHostOfflineWorld();

        // Pending mod must also be excluded from both stable declarations and immediate handshake enforcement.
        var pendingDir = WriteMod(id: "pending-mod", version: "1.0.0", side: "both", clients: "mod", name: "Pending Mod");
        var pending = new ModEntry("pending-mod", "Pending Mod", "1.0.0", pendingDir, ModSide.Both, ModState.Pending, null, [], -1,
            new ModInfo("pending-mod", "Pending Mod", "1.0.0", pendingDir));
        ModsBackend.Current = new SwitchingModsBackend([pending]);
        RefreshAndSettle();
        Assert.DoesNotContain("pending-mod", NetAdvertise.StatedModClients);
        Assert.DoesNotContain("pending-mod", NetAdvertise.KilnClientMods);
        Assert.DoesNotContain(NetAdvertise.Required, r => r.Id == "pending-mod");
        _loop.Clear();
        NetEngine.OnPeer(RemotePeer, true);
        NetEngine.OnFrame(RemotePeer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 39, [], [], new Dictionary<string, string>())));
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerPeers().Single(x => x.Id == RemotePeer).State);
    }

    [Fact]
    public void Unload_reload_manifest_change_and_restart_enforce_immediately_before_refresh()
    {
        WriteMod(clients: "mod");
        using (var first = StartManager())
        {
            RefreshAndSettle();

            // Unload + immediate HELLO before Tick(): remote client lacking unloaded mod is accepted immediately.
            Assert.True(first.Unload(ModId, out _));
            Assert.Equal(ModState.Unloaded, Mods.Get(ModId)!.State);
            _loop.Clear();
            NetEngine.OnPeer(RemotePeer, true);
            NetEngine.OnFrame(RemotePeer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 40, [], [], new Dictionary<string, string>())));
            Assert.Equal(NetPeerState.Ready, NetEngine.ServerPeers().Single(x => x.Id == RemotePeer).State);
            NetEngine.OnPeer(RemotePeer, false);

            // Reload with manifest changed to clients: "none" (same version) + immediate HELLO before Tick(): accepted.
            WriteMod(clients: "none");
            Assert.True(first.Reload(ModId, out var err1), err1);
            _loop.Clear();
            NetEngine.OnPeer(RemotePeer, true);
            NetEngine.OnFrame(RemotePeer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 41, [], [], new Dictionary<string, string>())));
            Assert.Equal(NetPeerState.Ready, NetEngine.ServerPeers().Single(x => x.Id == RemotePeer).State);
            NetEngine.OnPeer(RemotePeer, false);

            // Reload with manifest changed back to clients: "mod" (same version) + immediate HELLO before Tick(): refused!
            WriteMod(clients: "mod");
            Assert.True(first.Reload(ModId, out var err2), err2);
            _loop.Clear();
            NetEngine.OnPeer(RemotePeer, true);
            NetEngine.OnFrame(RemotePeer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 42, [], [], new Dictionary<string, string>())));
            Assert.Equal(NetPeerState.Rejected, NetEngine.ServerPeers().Single(x => x.Id == RemotePeer).State);
            Assert.Equal([$"{ModId} {ModVersion} (missing)"], LastRejectTo(RemotePeer)!.Details);
            NetEngine.OnPeer(RemotePeer, false);

            // Disable mod by 5 faults, settle NetAdvertise so cached StatedModClients is empty before simulated restart.
            var loaded = first.Find(ModId)!;
            for (ulong s = 1; s <= ModManager.MaxFaults; s++)
            {
                loaded.ModContext.Scheduler.Post(() => throw new InvalidOperationException("fault before restart"));
                first.Pre(Step(s), []);
            }
            Assert.Equal(ModState.Disabled, Mods.Get(ModId)!.State);
            NetAdvertise.Tick();
            Settle();
            Assert.DoesNotContain(ModId, NetAdvertise.StatedModClients);
        }

        // Simulated process restart: fresh ModManager loads the mod as Loaded; even before NetAdvertise.Tick()/Refresh(),
        // an immediate HELLO from a remote client lacking the mod is refused while a matching client is accepted.
        using var restarted = StartManager();
        Assert.Equal(ModState.Loaded, Mods.Get(ModId)!.State);
        Assert.DoesNotContain(ModId, NetAdvertise.StatedModClients);  // background refresh hasn't run yet

        _loop.Clear();
        NetEngine.OnPeer(RemotePeer, true);
        NetEngine.OnFrame(RemotePeer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 43, [], [], new Dictionary<string, string>())));
        Assert.Equal(NetPeerState.Rejected, NetEngine.ServerPeers().Single(x => x.Id == RemotePeer).State);
        Assert.Equal([$"{ModId} {ModVersion} (missing)"], LastRejectTo(RemotePeer)!.Details);
        NetEngine.OnPeer(RemotePeer, false);

        var host = ConnectHostOfflineWorld();
        Assert.Equal(NetPeerState.Ready, host.State);
        DisconnectHostOfflineWorld();
    }

    [Fact]
    public void Client_only_mod_that_does_not_state_clients_is_not_one_players_need()
    {
        // 0.2.0-dev.33.17 (a hosted world advertised a side: client data pack, fine-difficulty-sliders, as one players need): a
        // side: client mod that does not state clients changes its own player's game only, so it is never in Required or
        // KilnClientMods, hosted or dedicated; one that states clients: "mod" stays in Required (the test below), and a side:
        // both mod's default still counts.
        WriteMod(id: "fine-sliders", version: "0.1.0", side: "client", clients: null, name: "Fine Sliders");
        WriteMod(id: "hud-only", version: "2.0.0", side: "client", clients: "mod", name: "HUD Only");
        WriteMod(id: "shared-default", version: "1.0.0", side: "both", clients: null, name: "Shared Default");
        foreach (var side in new[] { ManifestSide.Client, ManifestSide.Server })
        {
            using var mods = StartManager(side);
            RefreshAndSettle();
            Assert.DoesNotContain(NetAdvertise.Required, r => r.Id == "fine-sliders");
            Assert.DoesNotContain("fine-sliders", NetAdvertise.KilnClientMods);
            Assert.Contains(NetAdvertise.Required, r => r.Id == "hud-only");
            Assert.Contains(NetAdvertise.Required, r => r.Id == "shared-default");
        }
    }

    [Fact]
    public void Dedicated_server_and_hosted_client_only_mods_and_partial_fault_disable()
    {
        // 1. Dedicated server with a client-only (side: client, clients: mod) mod and a side: both, clients: mod mod:
        //    the client-only mod is Skipped ("side 'client': not loaded on a server"), stays in KilnClientMods + Required,
        //    is not enforced via StatedModClients, while the side: both mod IS enforced (including rejecting a client that
        //    only sends it as side: client, and ignoring extra side: client mods from the remote client).
        WriteMod(id: "hud-only", version: "2.0.0", side: "client", clients: "mod", name: "HUD Only");
        WriteMod(id: "shared-a", version: "1.0.0", side: "both", clients: "mod", name: "Shared A");
        WriteMod(id: "shared-b", version: "1.5.0", side: "both", clients: "mod", name: "Shared B");

        using (var serverMods = StartManager(ManifestSide.Server))
        {
            Assert.Equal(ModState.Skipped, Mods.Get("hud-only")!.State);
            Assert.StartsWith(NetAdvertise.ClientSideSkipped, Mods.Get("hud-only")!.Error!, StringComparison.Ordinal);
            RefreshAndSettle();

            Assert.Contains("hud-only", NetAdvertise.KilnClientMods);
            Assert.Contains(NetAdvertise.Required, r => r.Id == "hud-only");
            Assert.DoesNotContain("hud-only", NetAdvertise.StatedModClients);
            Assert.Contains("shared-a", NetAdvertise.StatedModClients);
            Assert.Contains("shared-b", NetAdvertise.StatedModClients);

            // Remote client with shared-a (both), shared-b (both), and an unrelated client-only mod (without hud-only):
            // accepted with no extra warning for client-only mods.
            _loop.Clear();
            NetEngine.OnPeer(RemotePeer, true);
            NetEngine.OnFrame(RemotePeer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 44,
                [new Wire.ModEntry("shared-a", "1.0.0", ModSide.Both), new Wire.ModEntry("shared-b", "1.5.0", ModSide.Both),
                 new Wire.ModEntry("extra-client-mod", "0.5.0", ModSide.Client)], [], new Dictionary<string, string>())));
            var okPeer = NetEngine.ServerPeers().Single(x => x.Id == RemotePeer);
            Assert.Equal(NetPeerState.Ready, okPeer.State);
            Assert.Empty(okPeer.Warnings);
            NetEngine.OnPeer(RemotePeer, false);

            // Remote client presenting shared-a as ModSide.Client (wrong side) is refused for shared-a.
            _loop.Clear();
            NetEngine.OnPeer(RemotePeer2, true);
            NetEngine.OnFrame(RemotePeer2, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 45,
                [new Wire.ModEntry("shared-a", "1.0.0", ModSide.Client), new Wire.ModEntry("shared-b", "1.5.0", ModSide.Both)],
                [], new Dictionary<string, string>())));
            Assert.Equal(NetPeerState.Rejected, NetEngine.ServerPeers().Single(x => x.Id == RemotePeer2).State);
            Assert.Equal(["shared-a 1.0.0 (missing)"], LastRejectTo(RemotePeer2)!.Details);
            NetEngine.OnPeer(RemotePeer2, false);
        }

        // 2. Hosted world (ManifestSide.Client): hud-only is Loaded (side: client), shared-a faults 5 times (Disabled),
        //    shared-b stays Loaded -> local host joins cleanly, remote client lacking both is refused ONLY for shared-b,
        //    while KilnClientMods + Required keep all three intact.
        using var hostedMods = StartManager(ManifestSide.Client);
        Assert.Equal(ModState.Loaded, Mods.Get("hud-only")!.State);
        RefreshAndSettle();
        Assert.DoesNotContain("hud-only", NetAdvertise.StatedModClients);
        Assert.Contains("hud-only", NetAdvertise.KilnClientMods);
        Assert.Contains(NetAdvertise.Required, r => r.Id == "hud-only");

        var faulty = hostedMods.Find("shared-a")!;
        for (ulong s = 1; s <= ModManager.MaxFaults; s++)
        {
            faulty.ModContext.Scheduler.Post(() => throw new InvalidOperationException("partial fault"));
            hostedMods.Pre(Step(s), []);
        }
        Assert.Equal(ModState.Disabled, Mods.Get("shared-a")!.State);
        Assert.Equal(ModState.Loaded, Mods.Get("shared-b")!.State);

        var host = ConnectHostOfflineWorld();
        Assert.Equal(NetPeerState.Ready, host.State);
        DisconnectHostOfflineWorld();

        _loop.Clear();
        NetEngine.OnPeer(RemotePeer, true);
        NetEngine.OnFrame(RemotePeer, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, Game.KilnVersion, 46, [], [], new Dictionary<string, string>())));
        Assert.Equal(NetPeerState.Rejected, NetEngine.ServerPeers().Single(x => x.Id == RemotePeer).State);
        Assert.Equal(["shared-b 1.5.0 (missing)"], LastRejectTo(RemotePeer)!.Details);
        NetEngine.OnPeer(RemotePeer, false);

        NetAdvertise.Tick();
        Settle();
        Assert.Contains("shared-a", NetAdvertise.KilnClientMods);
        Assert.Contains("shared-b", NetAdvertise.KilnClientMods);
        Assert.Contains("hud-only", NetAdvertise.KilnClientMods);
        Assert.Contains(NetAdvertise.Required, r => r.Id == "shared-a");
        Assert.Contains(NetAdvertise.Required, r => r.Id == "shared-b");
        Assert.Contains(NetAdvertise.Required, r => r.Id == "hud-only");
        Assert.Equal(["shared-b"], NetAdvertise.StatedModClients);
    }
}
