// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>host10s (fafawanji, 2026-12-03: "the server Pre stalls about every 10 s, booked to host, and it grows with the mods"):
/// until 0.2.0-dev.32.17 the content sync's server side built its whole document again every 10 s of wall time on the world's tick
/// (ContentSync.ServerTick), changed or not: kiln-content's export, the managed passes over its text (programs, balance,
/// definitions), its hash. A hosted world does it too (the host's own game is a Ready peer). Now the build waits for kiln-content's
/// export revision (kiln.internal.registry v6) to move: an unchanged server builds nothing, a value-only change still goes out
/// within 10 s, and the step that looks costs next to nothing at the size of 18 mods. One process plays both roles over a loopback,
/// as ContentSyncDeliveryTests do.</summary>
public sealed unsafe class ContentSyncTickCostTests : FakeTableTest
{
    private const uint Peer = 0x81, RemotePeer = 0x82;

    private readonly Loop _loop = new();
    private readonly Gate _gate = new();
    private readonly bool _modsLoaded = Lifecycle.ModsLoaded;
    private DateTime _now = DateTime.UtcNow;
    private static string? _registryExport;
    private static int _exports;  // the server role's exports only (the client's apply exports its own state too)
    private static bool _serverSide;
    private static ulong _exportRevision, _balanceRevision;
    private static bool _programNew, _changeProgramDuringRead;
    private static nint _program, _nextProgram, _programForRead;
    private static string _definitions = "[]";
    private static int _statusCalls;
    private static uint _balanceCount = 1;
    private static int _balanceEntry;
    private static Action? _duringExport;
    private static uint _hostPlayer;
    private static bool _hostingSession = true;

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientStateMirror
    {
        public uint Size, Side, Session, Generation, LocalPlayer, Flags, ClientSession, ServerSession;
        public ulong ClientSteps, ServerSteps;
    }

    [StructLayout(LayoutKind.Sequential, Size = 56)]
    private struct ClientTableMirror
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ClientStateMirror*, int> State;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeHostingState(ClientStateMirror* state)
    {
        state->Side = 1;
        state->Session = (uint)(_hostingSession ? ClientState.Hosting : ClientState.Remote);
        state->LocalPlayer = _hostPlayer;
        state->ServerSession = 1;
        return 0;
    }
    private static readonly List<string> AppliedDocuments = [];

    // ---- kiln.content, kiln.gamedata, kiln.assets and kiln.internal.registry, faked as in ContentSyncDeliveryTests ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(ContentNative.Status* s)
    {
        s->Ready = 1;
        s->Generation = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeExport(uint kinds, byte* buf, nuint cap, nuint* len)
    {
        if (_registryExport is null) { *len = 0; return 3; }
        if (_serverSide)
        {
            _exports++;
            var action = _duringExport;
            _duringExport = null;
            action?.Invoke();
        }
        return CopyJson(_registryExport, buf, cap, len);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeApply(ulong owner, NativeStr document, NativeStr source, byte* report, nuint cap, nuint* len)
    {
        AppliedDocuments.Add(document.ToString());
        return CopyJson("{\"applied\":1,\"errors\":[]}", report, cap, len);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeFind(uint kind, NativeStr key, ContentNative.Entry* entry) => ContentNative.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeRevert(ulong owner) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeUndefine(ulong owner) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeLabel(ulong owner, NativeStr label) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefine(ulong owner, uint kind, NativeStr json, byte* report, nuint cap, nuint* len) => 3;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefinitions(byte* buffer, nuint cap, nuint* length) => CopyJson(_definitions, buffer, cap, length);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGameDataStatus(byte* buffer, nuint cap, nuint* length)
    {
        _statusCalls++;
        return CopyJson("{\"ready\":true,\"sections\":{\"balance\":{\"available\":true,\"count\":1}}}", buffer, cap, length);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeGameDataCount(uint section) => section == (uint)GameDataSection.Balance ? _balanceCount : 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGameDataEntryAt(uint section, uint index, GameDataNative.Entry* entry) => _balanceEntry;

    // kiln.assets: no program of the document is a new one (a server whose mods made none), so the programs pass reads the whole
    // document and adds nothing, as on fafawanji's server
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeIsNew(SyncPrograms.Key* k) => _programNew ? 1 : 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeResourceData(SyncPrograms.Key* k, void** p, nuint* n)
    {
        *p = (void*)_program;
        *n = _program == 0 ? 0u : 3u;
        if (_changeProgramDuringRead) { _changeProgramDuringRead = false; _program = _nextProgram; }
        return *p == null ? 2 : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeResourceRead(SyncPrograms.Key* k, void* p, nuint cap, nuint* n)
    {
        *n = _program == 0 ? 0u : 3u;
        if (_program == 0) return 2;
        if (cap < 3) return ContentNative.BufferTooSmall;
        new ReadOnlySpan<byte>((void*)(_programForRead != 0 ? _programForRead : _program), 3).CopyTo(new Span<byte>(p, 3));
        if (_changeProgramDuringRead)
        {
            _changeProgramDuringRead = false;
            _program = _nextProgram;
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong FakeBalanceRevision() => _balanceRevision;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong FakeExportRevision() => _exportRevision;

    private static int CopyJson(string json, byte* buffer, nuint cap, nuint* length)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        *length = (nuint)bytes.Length;
        if (cap <= *length) return ContentNative.BufferTooSmall;
        bytes.CopyTo(new Span<byte>(buffer, (int)cap));
        buffer[bytes.Length] = 0;
        return 0;
    }

    [StructLayout(LayoutKind.Sequential, Size = 104)]
    private struct RegistryHostV6 { private readonly byte _first; }

    private sealed class Gate : NetAdmission.IGate
    {
        public uint Mode = uint.MaxValue;
        public int Set(uint mode) { Mode = mode; return NetNative.Ok; }
        public int Release(uint peer) => NetNative.Ok;
        public NetNative.GateInfo Read() => new() { Caps = NetNative.GateCanHold | NetAdmission.GateCanHoldAll, Mode = Mode };
        public int Kick(uint peer, uint reason) => NetNative.Ok;
    }

    private sealed class Loop : INetTransport
    {
        public readonly ConcurrentQueue<(uint From, byte[] Frame)> Inbox = new();
        public uint ClientPeer = Peer;

        public int Send(uint peer, byte[] frame)
        {
            if (peer == NetNative.PeerServer) Inbox.Enqueue((ClientPeer, frame));
            else if (peer == ClientPeer) Inbox.Enqueue((NetNative.PeerServer, frame));
            return NetNative.Ok;
        }

        public NetNative.Status Status() => new() { Roles = NetNative.RoleServer | NetNative.RoleClient, MaxFrame = 60000 };
        public NetNative.PeerInfo? Info(uint peer) => new NetNative.PeerInfo { Peer = peer, Entity = peer == Peer ? _hostPlayer : peer == RemotePeer ? 0x92u : 0u,
            Flags = peer is Peer or RemotePeer ? NetNative.PeerProved | ((peer == Peer ? _hostPlayer : 0x92u) != 0 ? NetNative.PeerHasPlayer : 0u) : 0 };
        public int Kick(uint peer, uint reason) => NetNative.Ok;

        public void Pump()
        {
            for (var i = 0; i < 64 && !Inbox.IsEmpty; i++)
                while (Inbox.TryDequeue(out var f))
                    NetEngine.OnFrame(f.From, f.Frame);
        }
    }

    /// <summary><paramref name="version"/> 6 publishes the export revision (104 bytes); 5 is a kiln-content.dll without it.</summary>
    private void Setup(uint version)
    {
        _registryExport = null; _exports = 0; _exportRevision = 1; _balanceRevision = 0; AppliedDocuments.Clear();
        _definitions = "[]"; _statusCalls = 0; _balanceCount = 1; _balanceEntry = 0; _programNew = _changeProgramDuringRead = false;
        Swap(typeof(ContentSync), "_balanceCheckAt", default(DateTime));
        Swap(typeof(ContentSync), "_announcedBalance", ""); _program = _nextProgram = _programForRead = 0; _duringExport = null; _hostPlayer = 0; _hostingSession = true;
        Swap(typeof(SyncPrograms), "_named", Array.Empty<SyncPrograms.Key>());
        Swap(typeof(SyncPrograms), "_namedSignature", 0UL);
        NetNative.TestTransport = _loop;
        NetEngine.TestServerRole = true;
        NetAdmission.TestGate = _gate;
        Lifecycle.ModsLoaded = true;

        var content = Alloc<ContentNative.Table>();
        content->Header = new ServiceHeader { Size = (uint)sizeof(ContentNative.Table), Version = 4 };
        content->GetStatus = &FakeStatus;
        content->ExportChanges = &FakeExport;
        content->ApplyJson = &FakeApply;
        content->Find = &FakeFind;
        content->RevertOwner = &FakeRevert;
        content->UndefineOwner = &FakeUndefine;
        content->LabelOwner = &FakeLabel;
        content->Define = &FakeDefine;
        content->Definitions = &FakeDefinitions;
        Swap(typeof(Content), "_table", Box(content));

        var gameData = Alloc<GameDataNative.Table>();
        gameData->Header = new ServiceHeader { Size = (uint)sizeof(GameDataNative.Table), Version = GameDataNative.Version };
        gameData->Status = &FakeGameDataStatus;
        gameData->Count = &FakeGameDataCount;
        gameData->EntryAt = &FakeGameDataEntryAt;
        gameData->Definitions = &FakeDefinitions;
        Serve(GameDataNative.Service, gameData, typeof(Content), "_gd");
        Swap(typeof(Content), "_gdTried", false);

        var assets = Alloc<SyncPrograms.AssetsTable>();
        assets->Header = new ServiceHeader { Size = (uint)sizeof(SyncPrograms.AssetsTable), Version = 1 };
        assets->ResourceIsNew = &FakeIsNew;
        assets->ResourceRead = &FakeResourceRead;
        assets->ResourceData = &FakeResourceData;
        Serve("kiln.assets", assets, typeof(SyncPrograms), "_assets");
        Swap(typeof(SyncPrograms), "_looked", false);

        // kiln.internal.registry as kiln-content.dll publishes it, by offset: balance_revision at 88, export_revision at 96 (v6)
        var registryHost = (byte*)Alloc<RegistryHostV6>();
        *(uint*)registryHost = version >= 6 ? 104u : 96u;
        *(uint*)(registryHost + 4) = version;
        *(delegate* unmanaged[Cdecl]<ulong>*)(registryHost + 88) = &FakeBalanceRevision;
        if (version >= 6) *(delegate* unmanaged[Cdecl]<ulong>*)(registryHost + 96) = &FakeExportRevision;
        Backend.Tables["kiln.internal.registry"] = (nint)registryHost;
        Swap(typeof(ContentSync), "_balanceTable", Box((ContentSync.BalanceRevisionTable*)null));
        // an earlier test's last balance revision would make this test's first look a balance change, which starts the 1-second wait
        Swap(typeof(ContentSync), "_balanceExported", 0UL);
        Swap(typeof(ContentSync), "_balanceSeen", 0UL);

        ContentSync.Start();
        OfferTextFixture.ForgetServed();  // no offer prompt from an earlier test rides this test's joins
        NetAdmission.ResetForTests();
        Swap(typeof(ContentSync), "_owner", 77UL);
        Swap(typeof(ContentSync), "_appliedState", 0u);
        Swap(typeof(ContentSync), "_contentAdmission", null);
        typeof(ContentSync).GetField("Clock", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, (Func<DateTime>)(() => _now));
        // the periodic export's own clock (wall time before host10s; the test's clock where ContentSync reads Clock)
        _now = DateTime.UtcNow;
    }

    public override void Dispose()
    {
        NetEngine.OnPeer(NetNative.PeerServer, false);
        NetEngine.OnPeer(Peer, false);
        NetEngine.OnPeer(RemotePeer, false);
        _loop.ClientPeer = Peer;
        typeof(ContentSync).GetMethod("ResetServer", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, ["tick cost test ended"]);
        typeof(ContentSync).GetField("Clock", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, (Func<DateTime>)(static () => DateTime.UtcNow));
        _registryExport = null;
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = null;
        NetEngine.UseConfigForTests(new NetworkConfig());
        NetNative.TestTransport = null;
        NetEngine.TestServerRole = null;
        Lifecycle.ModsLoaded = _modsLoaded;
        HostAccess.Current = null;
        base.Dispose();
    }

    private NetPeer Join(uint peerId = Peer)
    {
        _loop.ClientPeer = peerId;
        NetEngine.OnPeer(peerId, true);
        var p = NetEngine.ServerPeers().Single(x => x.Id == peerId);
        NetEngine.RefreshInfo(p);
        NetEngine.OnPeer(NetNative.PeerServer, true);
        NetEngine.ServerLink!.NextHelloAt = DateTime.UtcNow.AddSeconds(-1);
        for (var frame = 0; frame < 3; frame++)
        {
            NetEngine.ClientUiFrame();
            _loop.Pump();
        }
        Assert.Equal(NetPeerState.Ready, p.State);
        return p;
    }

    private static void Tick(ulong step)
    {
        _serverSide = true;
        try { typeof(ContentSync).GetMethod("Tick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [new TickInfo(step, 0, 0, 0, 0)]); }
        finally { _serverSide = false; }
    }

    private static void ClientTick() =>
        typeof(ContentSync).GetMethod("ClientTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);

    /// <summary>One look of the server role (every 25th step), the frames both ways and the client's apply.</summary>
    private void Look(ulong step)
    {
        Tick(step);
        _loop.Pump();
        ClientTick();
        _loop.Pump();
    }

    // Before host10s the periodic export timed itself by the wall clock (DateTime.UtcNow - _exportAt), not by ContentSync.Clock: on
    // such code (these tests' red run on 0.2.0-dev.32.16) the time of the last export moves back as far as the test's clock goes on.
    private static readonly bool ClockTimesTheExport = typeof(ContentSync).GetField("ExportGap", BindingFlags.Static | BindingFlags.NonPublic) is not null;

    private void Later(double seconds)
    {
        _now = _now.AddSeconds(seconds);
        if (!ClockTimesTheExport && typeof(ContentSync).GetField("_exportAt", BindingFlags.Static | BindingFlags.NonPublic) is { } f &&
            f.GetValue(null) is DateTime at && at != default)
            f.SetValue(null, at.AddSeconds(-seconds));
    }

    /// <summary>The server's export as many mods make it, about 78 bytes a field as the players' kiln.logs show (HTR's 3 mods:
    /// 3,252 fields in 248 KiB): per mod 300 items (3 fields), 60 recipes (an input list and a duration), 40 item references
    /// (GUIDs) and 50 gamedata values (templates, buffs): 1,110 fields. No balance section, no definitions, no new program.</summary>
    internal static string ModsDocument(int mods, int version = 0)
    {
        var sb = new StringBuilder(mods * 90_000 + 64);
        var fields = mods * 1110;
        sb.Append("{\"@fields\":").Append(fields).Append(",\"format\":1");
        if (mods == 0)
            return sb.Append('}').ToString();
        sb.Append(",\"itemdata\":{");
        for (var m = 0; m < mods; m++)
            for (var i = 0; i < 40; i++)
            {
                if (m + i > 0) sb.Append(',');
                sb.Append("\"0x").Append((0x30000000 + m * 1000 + i).ToString("x8")).Append("\":{\"@name\":\"Mod").Append(m).Append("_Weapon_Sword_Tier3_Variant_")
                    .Append(i).Append("\",\"@refs\":true,\"equipment.visualEntity\":\"").Append(Guid(m, i)).Append("\"}");
            }
        sb.Append("},\"items\":{");
        for (var m = 0; m < mods; m++)
            for (var i = 0; i < 300; i++)
            {
                if (m + i > 0) sb.Append(',');
                sb.Append("\"0x").Append((0x10000000 + m * 1000 + i).ToString("x8")).Append("\":{\"@name\":\"Furniture_Decoration_Mod").Append(m).Append("_Item_")
                    .Append(i).Append("\",\"durability.maxDurability\":").Append(250 + version).Append(",\"maxStackSize\":").Append(999 + i % 7)
                    .Append(",\"weight\":0.").Append(i % 9 + 1).Append('}');
            }
        sb.Append("},\"recipes\":{");
        for (var m = 0; m < mods; m++)
            for (var i = 0; i < 60; i++)
            {
                if (m + i > 0) sb.Append(',');
                sb.Append("\"0x").Append((0x20000000 + m * 1000 + i).ToString("x8")).Append("\":{\"@name\":\"Recipe_Furniture_Mod").Append(m).Append('_').Append(i)
                    .Append("\",\"craftingDuration\":").Append(1 + i % 5).Append(",\"inputs\":[{\"count\":").Append(2 + i % 4).Append(",\"item\":\"0x")
                    .Append((0x10000000 + m * 1000 + i).ToString("x8")).Append("\"},{\"count\":1,\"item\":\"0x2b0cf1d5\"}]}");
            }
        sb.Append("},\"templates\":{");
        for (var m = 0; m < mods; m++)
            for (var i = 0; i < 30; i++)
            {
                if (m + i > 0) sb.Append(',');
                sb.Append('"').Append(Guid(m + 100, i)).Append("\":{\"@name\":\"Prop_Furniture_Mod").Append(m).Append('_').Append(i)
                    .Append("\",\"Health.maxHealth\":").Append(100 + i).Append('}');
            }
        sb.Append("},\"buffs\":{");
        for (var m = 0; m < mods; m++)
            for (var i = 0; i < 20; i++)
            {
                if (m + i > 0) sb.Append(',');
                sb.Append("\"0x").Append((0x40000000 + m * 1000 + i).ToString("x8")).Append("\":{\"@name\":\"buff_mod").Append(m).Append('_').Append(i)
                    .Append("\",\"defaultLifeTime\":").Append(9 + i).Append('}');
            }
        return sb.Append("}}").ToString();
    }

    private static string Guid(int a, int b) => new Guid(0x0713a111 + a, (short)b, 0x5bea, 0x8e, 0x13, 0xd7, 0x5d, 0x5e, 0x72, 0xac, 0xd1).ToString();

    /// <summary>The time of one call of the server role's tick at a step that looks (a multiple of 25), in ms.</summary>
    private static double TimedTick(ulong step)
    {
        var t0 = Stopwatch.GetTimestamp();
        Tick(step);
        return Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    private static string BalanceCapability() =>
        (string)typeof(ContentSync).GetMethod("BalanceCapability", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null)!;

    // ---- the tests ----

    // The client looked once a second whether the server's balance table is there with kiln.gamedata's whole status (every
    // section's changed values counted over the whole store, then JSON both ways): the peaks of "kiln content sync". The count of
    // the one section answers it, and the status is still asked where the count cannot say.
    [Fact]
    public void The_look_for_the_balance_table_counts_one_section_instead_of_asking_for_the_whole_status()
    {
        Setup(6);
        Join();
        _statusCalls = 0;
        for (var i = 0; i < 5; i++)
        {
            Later(1.5);
            ClientTick();
        }
        Assert.Equal(0, _statusCalls);
        Assert.Equal("1", BalanceCapability());
        Assert.Equal(0, _statusCalls);
        _balanceCount = 0;
        _balanceEntry = ContentNative.WrongThread;  // asked from another thread, where the count cannot say: the status does
        Assert.Equal("1", BalanceCapability());
        Assert.Equal(1, _statusCalls);
        _balanceEntry = ContentNative.Unavailable;  // no such section here, or not ready: that is the answer, each second
        Assert.Equal("", BalanceCapability());
        _balanceEntry = ContentNative.NotFound;
        Assert.Equal("", BalanceCapability());
        Assert.Equal(1, _statusCalls);
    }

    [Fact]
    public void An_unchanged_server_builds_its_document_once()
    {
        Setup(6);
        Join();
        _registryExport = ModsDocument(2);
        Look(25);
        Assert.Equal(1, _exports);
        var applied = AppliedDocuments.Count;  // the client applies a document in parts (its references after the rest)
        Assert.NotEqual(0, applied);
        for (ulong step = 50; step <= 300; step += 25)
        {
            Later(10.5);  // past the 10 s the periodic export waited for
            Look(step);
        }
        Assert.Equal(1, _exports);  // before host10s: one more export at every 10 s, 12 in all
        Assert.Equal(applied, AppliedDocuments.Count);
    }

    [Fact]
    public void A_value_only_change_still_reaches_the_client_within_ten_seconds()
    {
        Setup(6);
        Join();
        _registryExport = ModsDocument(1);
        Look(25);
        Later(30);
        _registryExport = ModsDocument(1, version: 1);  // a value of an existing field: same generation, same field count
        _exportRevision++;
        var applied = AppliedDocuments.Count;
        Look(50);  // the first change after a quiet while goes at the next look
        Assert.Equal(2, _exports);
        Assert.Contains(AppliedDocuments.Skip(applied), d => d.Contains("\"durability.maxDurability\":251", StringComparison.Ordinal));
        Later(2);
        _registryExport = ModsDocument(1, version: 2);
        _exportRevision++;
        Look(75);  // within 10 s of the last export: waits, as the periodic export did
        Assert.Equal(2, _exports);
        applied = AppliedDocuments.Count;
        Later(8.1);
        Look(100);  // 10 s after the last export
        Assert.Equal(3, _exports);
        Assert.Contains(AppliedDocuments.Skip(applied), d => d.Contains("\"durability.maxDurability\":252", StringComparison.Ordinal));
    }

    [Fact]
    public void Without_the_export_revision_the_server_still_exports_every_ten_seconds()
    {
        Setup(5);  // a kiln-content.dll without v6: nothing says when the export changed
        Join();
        _registryExport = ModsDocument(1);
        Look(25);
        Later(10.5);
        Look(50);
        Assert.Equal(2, _exports);
    }

    [Fact]
    public void A_program_changed_while_the_document_is_built_is_not_lost()
    {
        Setup(6);
        Join();
        _registryExport = ModsDocument(1);
        _programNew = _changeProgramDuringRead = true;
        _program = ProgramBytes("old");
        _nextProgram = ProgramBytes("new");
        Look(25);
        Assert.Equal(1, _exports);
        Later(10.5);
        Look(50);
        Assert.True(_exports == 2, $"[FAIL] program export: expected 2, got {_exports}");
        Assert.Contains("bmV3", ServedDocument(), StringComparison.Ordinal);
    }

    private static ContentSync.Export ServedExport() =>
        (ContentSync.Export)typeof(ContentSync).GetField("_export", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    private static string ServedDocument()
    {
        var export = ServedExport();
        using var packed = new MemoryStream(export.Parts.SelectMany(p => p).ToArray());
        using var deflate = new System.IO.Compression.DeflateStream(packed, System.IO.Compression.CompressionMode.Decompress);
        using var reader = new StreamReader(deflate, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static nint ProgramBytes(string text)
    {
        var p = (byte*)NativeMemory.Alloc(3);
        Encoding.ASCII.GetBytes(text).CopyTo(new Span<byte>(p, 3));
        return (nint)p;  // immutable, process-lifetime, as kiln.assets' resource_data
    }

    [Fact]
    public void A_program_ABA_between_signature_and_read_cannot_leave_a_transient_document_cached()
    {
        Setup(6); Join();
        _registryExport = ModsDocument(1);
        _programNew = true;
        _program = ProgramBytes("old");
        // ResourceRead can observe a transient replacement even though ResourceData before and after sees the original.
        _programForRead = ProgramBytes("new");
        Look(25);
        Later(10.5); Look(50);
        Assert.True(ServedDocument().Contains("b2xk", StringComparison.Ordinal),
            "[FAIL] program ABA: a transient ResourceRead result stayed cached instead of the currently served immutable bytes");
    }

    [Fact]
    public void Named_program_replacement_removal_and_new_registration_are_seen_without_a_store_change()
    {
        Setup(6);
        Join();
        _registryExport = ModsDocument(1);
        Look(25);
        _programNew = true;
        _program = ProgramBytes("one");
        Later(10.5); Look(50);
        Assert.True(_exports == 2, $"[FAIL] program export: expected 2, got {_exports}");
        _program = ProgramBytes("two");
        Later(10.5); Look(75);
        Assert.True(_exports == 3, $"[FAIL] program export: expected 3, got {_exports}");
        _program = 0;
        Later(10.5); Look(100);
        Assert.True(_exports == 4, $"[FAIL] program export: expected 4, got {_exports}");
        Later(10.5); Look(125);
        Assert.True(_exports == 4, $"[FAIL] program export: expected 4, got {_exports}");
    }

    [Fact]
    public void Definition_only_changes_include_names_and_all_languages_and_orphans_come_off()
    {
        Setup(6);
        Join();
        _registryExport = "{\"format\":1,\"@fields\":0}";
        _definitions = "[{\"kind\":\"item\",\"guid\":\"11111111-0000-4000-8000-000000000001\",\"id\":\"0x1\",\"name\":\"Fir\",\"state\":\"registered\",\"worlds\":[\"server\"],\"placeholder\":true,\"mod\":\"trees\",\"definition\":{\"name\":\"Fir\",\"displayName\":\"Fir Board\",\"texts\":{\"de\":{\"name\":\"Tanne\"}}}}]";
        Tick(25);
        Assert.Contains("Fir Board", ServedDocument(), StringComparison.Ordinal);
        _definitions = _definitions.Replace("Tanne", "Tannenbrett", StringComparison.Ordinal);
        _exportRevision++;
        Later(10.5); Tick(50);
        Assert.Equal(2, _exports);
        Assert.Contains("Tannenbrett", ServedDocument(), StringComparison.Ordinal);
        _definitions = _definitions.Replace("registered", "orphaned", StringComparison.Ordinal);
        _exportRevision++;
        Later(10.5); Tick(75);
        Assert.Equal(3, _exports);
        Assert.DoesNotContain("@definitions", ServedDocument(), StringComparison.Ordinal);
    }

    private sealed class ListedMods : IModsBackend
    {
        public ModEntry[] Entries = [];
        public IReadOnlyList<ModEntry> All => Entries;
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => Array.Find(Entries, e => e.Id == id);
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    [Fact]
    public void Changed_definition_client_eligibility_is_checked_without_a_native_change()
    {
        Setup(6); Join();
        var previous = ModsBackend.Current;
        var mods = new ListedMods();
        var dir = Directory.CreateTempSubdirectory("content-eligibility-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "kiln.mod.json"), "{\"clients\":\"kiln\"}");
            ModsBackend.Current = mods;
            _registryExport = "{\"format\":1,\"@fields\":0}";
            _definitions = "[{\"kind\":\"item\",\"guid\":\"11111111-0000-4000-8000-000000000001\",\"id\":\"0x1\",\"name\":\"Fir\",\"state\":\"registered\",\"worlds\":[\"server\"],\"mod\":\"eligibility-probe\",\"definition\":{\"name\":\"Fir\"}}]";
            Tick(25);
            Assert.DoesNotContain("@definitions", ServedDocument(), StringComparison.Ordinal);
            mods.Entries = [new ModEntry("eligibility-probe", "Probe", "1.0.0", dir, ModSide.Server, ModState.Loaded, null, [], 0, null)];
            Later(10.5); Tick(50);
            Assert.True(_exports == 2, $"[FAIL] eligibility: expected a second export without a native change, got {_exports}");
            Assert.Contains("@definitions", ServedDocument(), StringComparison.Ordinal);
            mods.Entries = [];
            Later(10.5); Tick(75);
            Assert.Equal(3, _exports);
            Assert.DoesNotContain("@definitions", ServedDocument(), StringComparison.Ordinal);
        }
        finally { ModsBackend.Current = previous; Directory.Delete(dir, recursive: true); }
    }

    // ---- a mod item's own PNG icon (clients: kiln): the file stays on the machine that has it

    private const string Gem = "11111111-0000-4000-8000-000000000001", Ring = "11111111-0000-4000-8000-000000000002";

    private static string ItemRow(string guid, string mod, string definition, string state = "registered", string worlds = "\"server\"") =>
        $$"""{"kind":"item","guid":"{{guid}}","id":"0x{{NewContent.IdOf(System.Guid.Parse(guid)):x8}}","name":"{{(string?)JsonNode.Parse(definition)!["name"]}}","state":"{{state}}","worlds":[{{worlds}}],"mod":"{{mod}}","definition":{{definition}}}""";

    private static JsonObject SentDefinition(string name) => JsonNode.Parse(ServedDocument())!["@definitions"]!.AsArray()
        .Select(d => d!["definition"]!.AsObject()).Single(d => (string?)d["name"] == name);

    private void WithMods(Action test, params (string Id, string Clients)[] listed)
    {
        var previous = ModsBackend.Current;
        var dir = Directory.CreateTempSubdirectory("content-icons-").FullName;
        try
        {
            ModsBackend.Current = new ListedMods { Entries = [.. listed.Select((m, i) =>
            {
                var at = Directory.CreateDirectory(Path.Combine(dir, m.Id)).FullName;
                File.WriteAllText(Path.Combine(at, "kiln.mod.json"), $$"""{"clients":"{{m.Clients}}"}""");
                return new ModEntry(m.Id, m.Id, "1.0.0", at, ModSide.Both, ModState.Loaded, null, [], i, null);
            })] };
            test();
        }
        finally { ModsBackend.Current = previous; Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_png_icon_goes_out_as_the_icon_the_item_has_without_it_and_changing_the_file_is_no_new_state() => WithMods(() =>
    {
        Setup(6); Join();
        _registryExport = "{\"format\":1,\"@fields\":0}";
        _definitions = "[" + ItemRow(Gem, "icon-probe", $$"""{"guid":"{{Gem}}","name":"Gem","base":"Material_T1_Twigs","icon":"/srv/private/mods/icon-probe/icons/gem.png","iconFallback":"item:Weapon_T1_Sword"}""")
            + "," + ItemRow(Ring, "icon-probe", $$"""{"guid":"{{Ring}}","name":"Ring","base":"Material_T1_Twigs","icon":"/srv/private/mods/icon-probe/icons/ring.PNG"}""") + "]";
        Tick(25);
        var first = ServedExport().StateId;
        Assert.Equal("item:Weapon_T1_Sword", (string?)SentDefinition("Gem")["icon"]);   // what any Kiln client reads, an older one too
        Assert.Null(SentDefinition("Ring")["icon"]);                                    // its base's
        Assert.All(new[] { "iconFallback", ".png", ".PNG", "/srv/", "private" }, s => Assert.DoesNotContain(s, ServedDocument(), StringComparison.Ordinal));

        _definitions = _definitions.Replace("icons/gem.png", "art/v2/gem.png", StringComparison.Ordinal).Replace("ring.PNG", "ring-2.png", StringComparison.Ordinal);
        _exportRevision++;
        Later(10.5); Tick(50);
        Assert.Equal(2, _exports);
        Assert.Equal(first, ServedExport().StateId);                                    // only another file: nothing to send again
        _definitions = _definitions.Replace("item:Weapon_T1_Sword", "item:Weapon_T1_Axe", StringComparison.Ordinal);
        _exportRevision++;
        Later(10.5); Tick(75);
        Assert.NotEqual(first, ServedExport().StateId);
        Assert.Equal("item:Weapon_T1_Axe", (string?)SentDefinition("Gem")["icon"]);
    }, ("icon-probe", "kiln"));

    [Fact]
    public void An_icon_of_a_mods_item_goes_out_as_a_game_items_even_where_players_have_that_mod() => WithMods(() =>
    {
        Setup(6); Join();
        _registryExport = "{\"format\":1,\"@fields\":0}";
        const string own = "22222222-0000-4000-8000-000000000001", hat = "22222222-0000-4000-8000-000000000002", cap = "22222222-0000-4000-8000-000000000003", plain = "22222222-0000-4000-8000-000000000004",
            old = "22222222-0000-4000-8000-000000000005", cape = "22222222-0000-4000-8000-000000000006", late = "22222222-0000-4000-8000-000000000007", boot = "22222222-0000-4000-8000-000000000008";
        _definitions = "[" + string.Join(",",
            ItemRow(Ring, "icon-probe", $$"""{"guid":"{{Ring}}","name":"Ring","base":"Material_T1_Twigs","icon":"item:Gem"}"""),
            ItemRow(Gem, "icon-lender", $$"""{"guid":"{{Gem}}","name":"Gem","base":"Material_T1_Twigs","icon":"/srv/icons/gem.png","iconFallback":"item:Weapon_T1_Sword"}"""),
            ItemRow(hat, "icon-probe", $$"""{"guid":"{{hat}}","name":"Hat","base":"Material_T1_Twigs","icon":"item:Own"}"""),
            ItemRow(own, "icon-everyone", $$"""{"guid":"{{own}}","name":"Own","base":"Material_T1_Planks","icon":"/srv/icons/own.png"}"""),
            ItemRow(cap, "icon-probe", $$"""{"guid":"{{cap}}","name":"Cap","base":"Material_T1_Twigs","icon":"item:Plain"}"""),
            ItemRow(plain, "icon-everyone", $$"""{"guid":"{{plain}}","name":"Plain","base":"Material_T1_Logs"}"""),
            ItemRow(old, "icon-lender", $$"""{"guid":"{{old}}","name":"Old","base":"Material_T1_Stone"}""", state: "orphaned"),
            ItemRow(cape, "icon-probe", $$"""{"guid":"{{cape}}","name":"Cape","base":"Material_T1_Twigs","icon":"item:Old"}"""),
            ItemRow(late, "icon-lender", $$"""{"guid":"{{late}}","name":"Late","base":"Material_T1_Fiber"}""", state: "pending", worlds: ""),
            ItemRow(boot, "icon-probe", $$"""{"guid":"{{boot}}","name":"Boot","base":"Material_T1_Twigs","icon":"item:Late"}""")) + "]";
        Tick(25);
        // an older client looks one item further and no more, and the game has no texture of the gem's own: the sword is named instead
        Assert.Equal("item:Weapon_T1_Sword", (string?)SentDefinition("Ring")["icon"]);
        // clients: mod, so each player has that item from its own mod, but whether their game serves its PNG the server can't know
        Assert.Equal("item:Material_T1_Planks", (string?)SentDefinition("Hat")["icon"]);
        Assert.Equal("item:Material_T1_Logs", (string?)SentDefinition("Cap")["icon"]);
        // an item that isn't sent as it's orphaned or in no world yet: followed all the same, as a player may have its mod
        Assert.Equal("item:Material_T1_Stone", (string?)SentDefinition("Cape")["icon"]);
        Assert.Equal("item:Material_T1_Fiber", (string?)SentDefinition("Boot")["icon"]);
        Assert.Equal(new string?[] { "Ring", "Gem", "Hat", "Cap", "Cape", "Boot" }, JsonNode.Parse(ServedDocument())!["@definitions"]!.AsArray().Select(d => (string?)d!["definition"]!["name"]).ToArray());
    }, ("icon-probe", "kiln"), ("icon-lender", "kiln"), ("icon-everyone", "mod"));

    private static readonly List<string> Defined = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RecordDefine(ulong owner, uint kind, NativeStr json, byte* report, nuint cap, nuint* len)
    {
        Defined.Add(json.ToString());
        return CopyJson("{}", report, cap, len);
    }

    [Fact]
    public void A_client_without_the_mod_defines_the_item_and_one_with_it_keeps_its_own_with_the_png() => WithMods(() =>
    {
        Setup(6); Join();
        _registryExport = "{\"format\":1,\"@fields\":0}";
        var rows = "[" + ItemRow(Gem, "icon-probe", $$"""{"guid":"{{Gem}}","name":"Gem","base":"Material_T1_Twigs","icon":"/srv/icons/gem.png","iconFallback":"item:Weapon_T1_Sword"}""") + "]";
        _definitions = rows;
        Tick(25);
        var document = ServedDocument();
        Backend.Features.Add(ContentCaps.New);
        Content.T->Define = &RecordDefine;

        Defined.Clear();
        _definitions = "[]";                                                            // this game hasn't the mod
        Assert.Equal((1, 0), ContentSync.DefineFromServer(JsonNode.Parse(document)!.AsObject()) is var (d, l, e) && e.Count == 0 ? (d, l) : (-1, -1));
        Assert.Equal("item:Weapon_T1_Sword", (string?)JsonNode.Parse(Assert.Single(Defined))!["icon"]);

        Defined.Clear();
        _definitions = rows.Replace("/srv/", "C:/kiln/", StringComparison.Ordinal);     // it has it, with the file
        Assert.Equal((0, 1), ContentSync.DefineFromServer(JsonNode.Parse(document)!.AsObject()) is var (d2, l2, e2) && e2.Count == 0 ? (d2, l2) : (-1, -1));
        Assert.Empty(Defined);
    }, ("icon-probe", "kiln"));

    [Fact]
    public void The_v6_layout_is_additive_and_a_missing_tail_keeps_periodic_fallback()
    {
        Assert.Equal(104, sizeof(ContentSync.BalanceRevisionTable));
        Assert.Equal((nint)88, Marshal.OffsetOf<ContentSync.BalanceRevisionTable>(nameof(ContentSync.BalanceRevisionTable.BalanceRevision)));
        Assert.Equal((nint)96, Marshal.OffsetOf<ContentSync.BalanceRevisionTable>(nameof(ContentSync.BalanceRevisionTable.ExportRevision)));
        Setup(6);
        var table = (ContentSync.BalanceRevisionTable*)Backend.Tables["kiln.internal.registry"];
        table->ExportRevision = null;
        Join();
        _registryExport = ModsDocument(1);
        Look(25);
        Later(10.5); Look(50);
        Assert.Equal(2, _exports);
    }

    [Fact]
    public void Content_settings_and_template_count_remain_prompt_inputs()
    {
        Setup(6);
        var peer = Join();
        _registryExport = ModsDocument(1);
        Look(25);
        var settings = SyncSettings.Current;
        var (send, max) = (settings.SendContent, settings.MaxContentKiB);
        try
        {
            settings.SendContent = false;
            Look(50);
            Assert.Equal(2, _exports);
            settings.SendContent = true;
            Look(75);
            Assert.Equal(3, _exports);
            Assert.NotNull(ContentSync.AckedStateOf(peer));
            settings.MaxContentKiB = max + 1;
            Look(100);
            Assert.Equal(4, _exports);
            // The loopback has no native gate (its current template count is zero). Simulate a count that fell from one.
            ServedExport().KilnTemplates = 1;
            Look(125);
            Assert.Equal(5, _exports);
            Assert.Equal(0u, ServedExport().KilnTemplates);
        }
        finally { settings.SendContent = send; settings.MaxContentKiB = max; }
    }

    [Fact]
    public void Solo_hosting_skips_building_the_export_and_multiplayer_hosting_syncs_remote_peers_only()
    {
        Setup(6);
        _hostPlayer = 0x91;
        var client = Alloc<ClientTableMirror>();
        client->Header = new ServiceHeader { Size = (uint)sizeof(ClientTableMirror), Version = 1 };
        client->State = &FakeHostingState;
        var field = typeof(Client).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Client), "_table", Pointer.Box(client, field.FieldType));
        var hostPeer = Join(Peer);
        Assert.True(Client.IsHosting);
        Assert.Equal(Client.LocalPlayer, hostPeer.Player);
        _registryExport = ModsDocument(18);
        // Solo-hosting: zero export / deflate work when only the host's own peer is connected.
        Look(25);
        Assert.Equal(0, _exports);
        Assert.Null(ContentSync.Serving);
        Assert.Empty(AppliedDocuments);
        Later(10.5); Look(50);
        Assert.Equal(0, _exports);

        // Multiplayer hosting: once a remote peer joins, build once, deliver to the remote peer,
        // and mark the host's own peer answered without sending or applying to it.
        var remote = Join(RemotePeer);
        Assert.NotEqual(Client.LocalPlayer, remote.Player);
        Tick(75);  // server ticks while hosting
        _hostingSession = false;  // remote peer's client receives and applies as a joined client
        try
        {
            _loop.Pump();
            ClientTick();
            _loop.Pump();
        }
        finally { _hostingSession = true; }
        Assert.Equal(1, _exports);
        Assert.NotNull(ContentSync.Serving);
        Assert.NotEmpty(AppliedDocuments);
        var deliveries = (Dictionary<uint, ContentSync.Delivery>)typeof(ContentSync).GetField("Deliveries", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        Assert.True(deliveries[Peer].Answered);
        Assert.Equal(0, deliveries[Peer].Sends);
        Assert.Equal(ContentSync.Serving!.Value.StateId, ContentSync.AckedStateOf(remote));

        // Remote peer disconnects -> back to solo-hosting: no further rebuilds even if export or balance revision moves,
        // and BalanceMoved() stays false (no 60 Hz ServerTick spin while solo-hosting).
        NetEngine.OnPeer(RemotePeer, false);
        _exportRevision++;
        _balanceRevision++;
        Later(10.5); Look(100);
        Assert.Equal(1, _exports);
        Assert.True(deliveries[Peer].Answered);
        Assert.DoesNotContain(RemotePeer, deliveries.Keys);
        var balanceMoved = (MethodInfo)typeof(ContentSync).GetMethod("BalanceMoved", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.False((bool)balanceMoved.Invoke(null, null)!);

        // When a remote peer joins again, the cached export rebuilds and syncs to it; then disconnect again,
        // bump balance revision within the 10 s ExportGap, verify solo-host stays quiet, and verify rejoining
        // triggers an immediate balanceDue rebuild without waiting 10 s.
        var rejoined = Join(RemotePeer);
        Tick(125);
        _hostingSession = false;
        try
        {
            _loop.Pump();
            ClientTick();
            _loop.Pump();
        }
        finally { _hostingSession = true; }
        Assert.Equal(2, _exports);
        Assert.Equal(ContentSync.Serving!.Value.StateId, ContentSync.AckedStateOf(rejoined));

        NetEngine.OnPeer(RemotePeer, false);
        _balanceRevision++;
        Later(1.5); Look(150);
        Assert.Equal(2, _exports);
        Assert.False((bool)balanceMoved.Invoke(null, null)!);

        Later(1.5);  // total 3 s since last build (< 10 s ExportGap): only balanceDue can trigger a rebuild
        var rejoined2 = Join(RemotePeer);
        Tick(175);
        _hostingSession = false;
        try
        {
            _loop.Pump();
            ClientTick();
            _loop.Pump();
        }
        finally { _hostingSession = true; }
        Assert.Equal(3, _exports);
        Assert.Equal(ContentSync.Serving!.Value.StateId, ContentSync.AckedStateOf(rejoined2));
    }

    [Fact]
    public void A_new_connection_gets_the_cached_export_without_a_rebuild()
    {
        Setup(6);
        Join();
        _registryExport = ModsDocument(1);
        Look(25);
        var applied = AppliedDocuments.Count;
        NetEngine.OnPeer(NetNative.PeerServer, false);
        NetEngine.OnPeer(Peer, false);
        NetEngine.OnPeer(RemotePeer, false);
        _loop.ClientPeer = Peer;
        var returning = Join();
        Assert.Null(ContentSync.AckedStateOf(returning));
        Later(10.5); Look(50);
        Assert.Equal(1, _exports);
        Assert.True(AppliedDocuments.Count > applied);
        Assert.NotNull(ContentSync.AckedStateOf(returning));
    }

    [Fact]
    public void A_store_change_during_export_and_revision_wrap_are_not_lost()
    {
        Setup(6);
        Join();
        _registryExport = ModsDocument(1);
        _exportRevision = ulong.MaxValue;
        _duringExport = () => _exportRevision = 0;
        Look(25);
        Later(10.5); Look(50);
        Assert.Equal(2, _exports);
        Later(10.5); Look(75);
        Assert.Equal(2, _exports);
    }

    [Fact]
    public void A_machine_local_mark_rebuilds_once_without_a_native_revision_change()
    {
        Setup(6);
        Join();
        var guid = System.Guid.NewGuid();
        _registryExport = "{\"format\":1,\"@fields\":1,\"templates\":{\"" + guid + "\":{\"model\":1}}}";
        Look(25);
        ContentSync.MarkMachineLocal("templates", guid, "model");
        Later(10.5); Look(50);
        Assert.Equal(2, _exports);
        ContentSync.MarkMachineLocal("templates", guid, "model");
        Later(10.5); Look(75);
        Assert.Equal(2, _exports);
    }

    [Fact]
    public void Balance_still_rebuilds_promptly_and_is_coalesced_to_one_second()
    {
        Setup(6);
        Join();
        _registryExport = ModsDocument(1);
        Look(25);
        _balanceRevision++; _exportRevision++;
        Later(.1); Tick(26);
        Assert.Equal(2, _exports);
        _balanceRevision++; _exportRevision++;
        Later(.1); Tick(27);
        Assert.Equal(2, _exports);
        Later(1); Tick(28);
        Assert.Equal(3, _exports);
    }

    /// <summary>fafawanji's 18 mods: every look at the 10-second mark cost the whole build on the world tick (here the managed half
    /// alone, kiln-content's export being a fake that copies the text; sync_export_cost_test.sh times the native half). Now a look
    /// with nothing changed reads the revision and stops.</summary>
    [Fact]
    public void A_look_at_the_ten_second_mark_costs_under_5_ms_with_18_mods()
    {
        Setup(6);
        Join();
        _registryExport = ModsDocument(18);
        Look(25);  // the first build (a world start or a join), not a periodic one
        var times = new List<double>();
        for (ulong step = 50; step <= 575; step += 25)
        {
            Later(10.5);
            times.Add(TimedTick(step));
            _loop.Pump();
            ClientTick();
            _loop.Pump();
        }
        Assert.Equal(1, _exports);  // deterministic guard: a fast runner must not hide a full rebuild
        var warmed = times.Skip(1).OrderBy(t => t).ToArray();  // ignore JIT, then scheduling outliers on a loaded runner
        var median = warmed[warmed.Length / 2];
        Assert.True(median < 5.0, $"host10s: the 10-second look cost {string.Join(", ", times.Select(t => t.ToString("F1", CultureInfo.InvariantCulture)))} ms " +
                                 $"with 18 mods ({_registryExport.Length / 1024} KiB)");
    }

    /// <summary>The managed half of one periodic export at each size of fafawanji's runs, with the old timing (a kiln-content.dll
    /// without the revision keeps it), against the look that replaces it: the export grows with the mods, the look does not.</summary>
    [Fact]
    public void The_export_grows_with_the_mods_and_the_look_does_not()
    {
        var report = new StringBuilder();
        double export18 = 0, look18 = 0;
        foreach (var mods in new[] { 0, 2, 3, 18, 36 })
        {
            var export = Median(5, mods, revision: false);
            var look = Median(5, mods, revision: true);
            report.Append(CultureInfo.InvariantCulture, $"{mods} mods ({ModsDocument(mods).Length / 1024} KiB): export {export:F2} ms, look {look:F3} ms; ");
            if (mods == 18) (export18, look18) = (export, look);
        }
        Assert.True(look18 < export18 / 10 && look18 < 5, "host10s: " + report);
    }

    private double Median(int periods, int mods, bool revision)
    {
        Dispose2();
        Setup(revision ? 6u : 5u);
        Join();
        _registryExport = ModsDocument(mods);
        Look(25);
        var times = new List<double>();
        for (var i = 0; i <= periods; i++)
        {
            Later(10.5);
            var step = 50 + (ulong)i * 25;
            times.Add(TimedTick(step));
            _loop.Pump();
            ClientTick();
            _loop.Pump();
        }
        times.RemoveAt(0);  // JIT
        times.Sort();
        return times[times.Count / 2];
    }

    /// <summary>Ends one sub-run of a test that sets up several (the peer leaves, the server forgets its state).</summary>
    private void Dispose2()
    {
        NetEngine.OnPeer(NetNative.PeerServer, false);
        NetEngine.OnPeer(Peer, false);
        NetEngine.OnPeer(RemotePeer, false);
        _loop.ClientPeer = Peer;
        typeof(ContentSync).GetMethod("ResetServer", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, ["tick cost sub-run ended"]);
        _loop.Pump();
    }
}
