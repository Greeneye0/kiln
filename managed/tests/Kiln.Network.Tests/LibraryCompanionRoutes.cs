// SPDX-License-Identifier: MIT
#if KILN_PEER_FIXTURE
#pragma warning disable KILNX036
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Kiln.Host;
using Xunit;

namespace Kiln.Network.Tests;

public sealed partial class LibrarySessionTests
{
    private sealed class FixtureHost : IHostServices, IKilnBackend
    {
        private ulong _owner;
        internal readonly ConcurrentQueue<string> Logs = new();
        public string Version => "0.2.0";
        public bool IsTickThread => true;
        public bool OnServerWorldThread { get; set; }
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) => Log(level, text);
        public void Log(LogLevel level, string text) => Logs.Enqueue(text);
        public ulong OwnerCreate(string id) => ++_owner;
        public void OwnerRevoke(ulong owner) { }
        public override string ToString() => string.Join("\n", Logs);
    }

    private static ModManager LoadRole(FixtureHost host, string root, IEnumerable<string> paths, ModManagerOptions options)
    {
        var mods = Directory.CreateDirectory(Path.Combine(root, "mods")).FullName;
        foreach (var path in paths) File.Copy(path, Path.Combine(mods, Path.GetFileName(path)));
        var manager = new ModManager(host, mods, Directory.CreateDirectory(Path.Combine(root, "data")).FullName, options);
        ModsBackend.Current = manager;
        manager.PreparePackageFiles();
        manager.LoadAll();
        return manager;
    }

    // A fixed adapter for orchard:stall.prices v1. One little-endian quantity goes
    // to the server and one price comes back. No member name, actor, price or
    // proposed result is trusted from the client. Both schemas are independently bounded.
    private static byte[] Encode(uint value)
    {
        var data = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(data, value);
        return data;
    }

    private static bool Quantity(ReadOnlySpan<byte> bytes, out uint value)
    {
        value = bytes.Length == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : 0;
        return value is >= 1 and <= 100;
    }

    private static bool Price(ReadOnlySpan<byte> bytes, out uint value)
    {
        value = bytes.Length == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : 0;
        return value is >= 3 and <= 300 && value % 3 == 0;
    }

    [Theory]
    [InlineData("installed-folder", false)]
    [InlineData("installed-players", false)]
    [InlineData("installed-folder", true)]
    [InlineData("installed-players", true)]
    public void InstalledClientRoundTrip(string route, bool hosted)
    {
        var packages = Environment.GetEnvironmentVariable("KILN_PEER_PACKAGES")
            ?? throw new InvalidOperationException("Build and install both selected offers first.");
        var server = Path.Combine(packages, "orchard-2.0.0.kiln");
        var installed = Directory.GetFiles(Path.Combine(packages, route), "*.kiln");
        var plan = LibraryPeerPlan.Read([server], installed);
        Assert.Equal([plan.Revision, plan.ClientDigest], File.ReadAllLines(Path.Combine(packages, "offer.txt")));
        var digest = Convert.ToHexStringLower(SHA256.HashData("orchard:stall.prices/1\ngoldMinor=3\n"u8));
        var protocol = new LibraryProtocol(plan.Agreement, digest);
        var root = Directory.CreateTempSubdirectory("kiln-peer-").FullName;
        var previous = (Backend.Current, Mods: ModsBackend.Current, KilnPaths.Root, Lifecycle.ModsLoaded, ServiceTick.HostDriven);
        var host = new FixtureHost { OnServerWorldThread = true };
        try
        {
            Backend.Current = host;
            KilnPaths.Root = Directory.CreateDirectory(Path.Combine(root, "kiln")).FullName;
            NetAdvertise.Reset();
            NetEngine.TestHosting = hosted;
            // Entry.StepModsParts and the menu run Kiln services before any mod Pre.
            // Loading channels on the first query would issue new hellos in mid-exchange.
            ServiceTick.HostDriven = true;
            ServiceTick.Run(HostAccess.Tick(1, 0, 2, 0, 40));
            var gate = Assert.IsType<NetLibrarySession>(NetLibrarySession.Reserve(protocol));
            using var authority = LoadRole(host, Path.Combine(root, "authority"), hosted ? [server, .. installed] : [server],
                new() { Side = hosted ? ManifestSide.Client : ManifestSide.Server, Libraries = LibraryTarget.Fixture,
                    PeerHost = new(plan, gate) });
            if (hosted) Assert.Equal(["orchard"], authority.StartHosting());
            authority.LibraryWorldChanged(LibraryRole.Authority, 1, "authority");
            var provider = authority.PeerEvidence(LibraryEndpoint.Authority, plan.Agreement);
            Assert.True(provider?.Current, host.ToString());
            var ownClient = hosted ? authority.PeerEvidence(LibraryEndpoint.HostedClient, plan.Agreement) : null;
            Assert.True(gate.Activate(provider!, ownClient), host.ToString());
            var peer = Connect();
            host.OnServerWorldThread = false;
            using var remote = LoadRole(host, Path.Combine(root, "remote"), installed,
                new() { Side = ManifestSide.Client, HostedServerMods = false, Libraries = LibraryTarget.Fixture });
            Assert.Equal(["signs", "stall"], remote.Mods.Select(m => m.Id));
            Assert.Null(remote.Find("orchard"));
            remote.LibraryWorldChanged(LibraryRole.Client, 9, "client");
            var proof = remote.PeerEvidence(LibraryEndpoint.JoinedClient, plan.Agreement);
            Assert.True(proof?.Current, host.ToString());

            LibraryPeerPort Port(ModManager manager, string owner, string id)
            {
                var declaration = manager.Find(owner)!.Manifest.Libraries!.Provides[id];
                return new("orchard:stall.prices", 1, id, 1, declaration.Fingerprint);
            }
            var request = Port(authority, "orchard", "orchard:api.quote");
            var reply = Port(remote, "stall", "stall:api.display");
            Assert.False(remote.AttachPeerQuery<uint, uint>(provider!, request, _ => { }));
            Assert.False(authority.AttachPeerQuery<uint, uint>(provider!, request with { Wire = 2 }, _ => { }));
            Assert.False(remote.AttachPeerQuery<uint, string>(proof!, reply with { Fingerprint = "stale" }, _ => { }));
            Assert.False(remote.AttachPeerQuery<uint, string>(proof!, Port(remote, "signs", "signs:api.amount"), _ => { }));
            if (hosted)
                Assert.False(authority.AttachPeerQuery<uint, string>(ownClient!, reply, _ => { }));

            string? label = null;
            var queries = 0;
            var labels = 0;
            var rejects = 0;
            var replies = 0;
            LibraryStatus? displayStatus = null;
            var deliveries = 0;
            Func<uint, LibraryResult<uint>>? escaped = null;
            Assert.True(authority.AttachPeerQuery<uint, uint>(provider!, request, query =>
            {
                escaped = query;
                bool Execute(uint apples, out uint result)
                {
                    ++queries;
                    var quote = query(apples);
                    result = quote.Succeeded ? quote.Value : 0;
                    return quote.Succeeded;
                }
                if (gate.Take(peer) is not { } work) return;
                if (work.Dispatch<uint, uint>(Quantity, Execute, price => gate.Reply(peer, Encode(price)))) ++replies;
                else ++rejects;
            }));
            Assert.False(authority.AttachPeerQuery<uint, uint>(provider!, request, _ => { }));
            Assert.True(remote.AttachPeerQuery<uint, string>(proof!, reply, query =>
            {
                bool Execute(uint price, out string result)
                {
                    ++labels;
                    var answer = query(price);
                    displayStatus = answer.Status;
                    result = answer.Succeeded ? answer.Value : "";
                    return answer.Succeeded;
                }
                if (gate.TakeReply() is { } work)
                {
                    ++deliveries;
                    work.Dispatch<uint, string>(Price, Execute, result => { label = result; return true; });
                }
            }));

            void Select(bool serverSide)
            {
                ModsBackend.Current = serverSide ? authority : remote;
                host.OnServerWorldThread = serverSide;
                NetEngine.TestHosting = serverSide && hosted;
            }
            void Frames()
            {
                var left = 40;
                while (_net.Sent.TryDequeue(out var item))
                {
                    if (--left == 0) Assert.Fail($"unexpected handshake loop\n{host}");
                    var toServer = item.Peer == NetNative.PeerServer;
                    if (Wire.TryHeader(item.Frame, out var kind))
                        host.Logs.Enqueue($"frame {kind} to {(toServer ? "server" : "client")} {item.Frame.Length} bytes");
                    Select(toServer);
                    NetEngine.OnFrame(toServer ? peer.Id : NetNative.PeerServer, item.Frame);
                }
                Select(true);
            }
            void Tick(bool serverSide, ulong step)
            {
                Select(serverSide);
                var info = HostAccess.Tick(step + 1, 0, 2, 0, 40);
                if (serverSide) ServiceTick.Run(info);
                (serverSide ? authority : remote).Pre(info, []);
            }

            Select(false);
            Lifecycle.ModsLoaded = true;
            NetEngine.OnPeer(NetNative.PeerServer, true);
            Assert.False(gate.AttachClient(protocol, provider!));
            if (ownClient is not null) Assert.False(gate.AttachClient(protocol, ownClient));
            Assert.True(gate.AttachClient(protocol, proof!));
            Assert.False(gate.Request(Encode(7)));
            NetEngine.ServerLink!.NextHelloAt = DateTime.UtcNow.AddSeconds(-1);
            NetEngine.ClientUiFrame(); // No client tick or server-only implementation on this remote.
            Frames();
            Assert.True(gate.Admitted(peer) && gate.ClientAdmitted, host.ToString());
            Assert.Empty(_gate.Released);
            NetAdmission.Step(DateTime.UtcNow);
            Assert.Equal([A], _gate.Released);
            Assert.True(SpinWait.SpinUntil(() => host.Logs.Any(l => l.Contains("last-server.json: welcome")), 5000), host.ToString());
            Assert.Equal(0, queries + labels);
            Select(false);
            Assert.True(gate.Request(Encode(101)));
            Assert.True(gate.Request([1, 0, 0, 0, 3, 0, 0, 0])); // unsolicited client price
            Assert.True(gate.Request(Encode(7)));
            Frames();
            Assert.Equal(0, queries);
            var channels = NetEngine.AllChannels().Select(c => c.Name).Order().ToArray();
            Tick(true, 1);
            Assert.Equal(channels, NetEngine.AllChannels().Select(c => c.Name).Order().ToArray());
            Tick(true, 2);
            Assert.Equal(2, rejects);
            Assert.Equal(0, queries);
            Tick(true, 3);
            Assert.Equal(1, queries);
            Assert.Equal(1, replies);
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, escaped!(7).Status);
            Frames();
            Assert.Null(label);
            Tick(false, 1);
            Assert.True(label == "21 gold", $"Display '{label}', calls {labels}, status {displayStatus}, deliveries {deliveries}, " +
                $"inventory {proof!.Current}, active {gate.ClientAdmitted}.\n{host}");
            Tick(false, 2);
            Tick(true, 4);
            Assert.Equal((1, 1, 1), (queries, labels, replies));
            Assert.Equal(1, authority.Find("orchard")!.Library!.Members[request.Member].Calls);
            Assert.Equal(1, remote.Find("stall")!.Library!.Members[reply.Member].Calls);
            Assert.Equal(1, remote.Find("signs")!.Library!.Members["signs:api.amount"].Calls);
            if (hosted) Assert.Equal(0, authority.Find("stall")!.Library!.Members[reply.Member].Calls);

            // Lose the actual client while another request has reached the server queue.
            Select(false);
            Assert.True(gate.Request(Encode(8)));
            Frames();
            Select(false);
            Assert.True(remote.Unload("stall", out _));
            Assert.True(remote.Unload("signs", out _));
            NetEngine.ClientUiFrame();
            Assert.False(gate.ClientAdmitted);
            Frames();
            Assert.False(gate.Admitted(peer));
            Assert.Equal(NetPeerState.Rejected, peer.State);
            Tick(true, 5);
            Assert.Equal(1, queries);
            Assert.True(SpinWait.SpinUntil(() => host.Logs.Any(l => l.Contains("last-server.json: rejected")), 5000), host.ToString());
            Assert.True(NetAdmission.VanillaRefused(false, out _));
            authority.LibraryWorldChanged(LibraryRole.Authority, 0, null);
            Assert.False(provider!.Current);
            authority.UnloadAll("end");
            Assert.True(authority.CollectAndCountLeaks(out var leaks) == 0, string.Join(", ", leaks));
            Assert.True(remote.CollectAndCountLeaks(out leaks) == 0, string.Join(", ", leaks));
            GC.KeepAlive(escaped);
        }
        finally
        {
            NetEngine.OnPeer(NetNative.PeerServer, false);
            NetEngine.OnPeer(A, false);
            NetAdmission.ResetForTests();
            NetAdvertise.Reset();
            Lifecycle.ModsLoaded = previous.ModsLoaded;
            ServiceTick.HostDriven = previous.HostDriven;
            KilnPaths.Root = previous.Root;
            ModsBackend.Current = previous.Mods;
            Backend.Current = previous.Current;
            ModPackageCache.Delete(root);
        }
    }
}
#endif
