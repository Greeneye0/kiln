// SPDX-License-Identifier: MIT
// Dynamic Solid VoxelStore co-op and vanilla safety gate (0.2.0-dev.33.10; docs/re/build.md §18).
// Reads live Solid VoxelStore stats from kiln.build's voxel_store_stats ABI member (offset 272, size-gated):
//   - Below vanilla's envelope (< 30k chunks, < 32 MiB true physical, 1 pool, and not >= 25k chunks with pending mips):
//     vanilla clients and older < 33.10 Kiln clients join freely with zero gate delay.
//   - At/above vanilla's envelope:
//       * NetAdmission.Require("kiln.build.voxel_store", ...) refuses vanilla clients with a plain-English reason
//         unless network.json explicitly sets "allowVanillaOverVoxelCap": true.
//       * NetHandshakeChecks.Register("voxel_store", ...) refuses older < 33.10 Kiln clients (or clients with
//         voxelStoreDynamic disabled) and refuses 33.10+ clients whose live memory headroom is below serverTruePhysical + 16 MiB.
//   - Mid-session crossing: if a world crosses the vanilla envelope while vanilla or < 33.10 peers are already connected,
//     emits a clear kiln.log warning and sends a server chat notice when kiln.chat is available.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal static unsafe class VoxelStoreGate
{
    internal const string KeyDynamic = "voxelStoreDynamic";
    internal const string KeyAvailMiB = "voxelStoreAvailMiB";
    internal const string KeyMaxMiB = "voxelStoreMaxMiB";

    internal const string AdmissionHolder = "kiln.build.voxel_store";
    internal const string HandshakeName = "voxel_store";

    internal const uint VanillaEnvelopeChunks = 30_000u;
    internal const uint VanillaEnvelopeEarlyChunks = 25_000u;
    internal const ulong VanillaEnvelopePhysicalBytes = 32UL << 20;
    internal const ulong VanillaPrimaryBytes = 38UL << 20;
    internal const ulong ClientSafetyMarginMiB = 16UL;

    internal const string VanillaRefusalReason =
        "This world exceeds Enshrouded's vanilla voxel limit and requires Kiln 0.2.0-dev.33.10 or newer to load all bases intact without texture smearing.";

    /// <summary>Snapshot of kiln.build's live Solid VoxelStore telemetry (KilnBuildVoxelStoreStats).</summary>
    internal readonly record struct Snapshot(
        bool DynamicEnabled,
        bool ServerActive,
        uint ServerChunks,
        uint ServerPoolCount,
        uint ServerPendingMips,
        ulong ServerUsedPayload,
        ulong ServerTruePhysical,
        ulong ServerCapacityBytes,
        bool ClientActive,
        uint ClientChunks,
        uint ClientPoolCount,
        uint ClientPendingMips,
        ulong ClientUsedPayload,
        ulong ClientTruePhysical,
        ulong ClientCapacityBytes,
        ulong OsSafeHeadroom,
        ulong ConfiguredMaxBytes);

    // Mirror of KilnBuildVoxelStoreStats (native/core/abi/services/kiln_build.h, 120 bytes).
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeStats
    {
        public uint Size;
        public uint DynamicEnabled;
        public uint ServerChunks;
        public uint ServerPoolCount;
        public uint ServerPendingMips;
        public uint ClientChunks;
        public uint ClientPoolCount;
        public uint ClientPendingMips;
        public ulong ServerUsedPayload;
        public ulong ServerTruePhysical;
        public ulong ServerCapacityBytes;
        public ulong ClientUsedPayload;
        public ulong ClientTruePhysical;
        public ulong ClientCapacityBytes;
        public ulong OsSafeHeadroom;
        public ulong ConfiguredMaxBytes;
        public ulong OsTotalPhys;
        public ulong OsAvailPhys;
        public uint ServerActive;
        public uint ClientActive;
    }

    // Minimal prefix of KilnBuildApi up through voxel_store_stats at offset 272 (table size >= 280).
    [StructLayout(LayoutKind.Sequential)]
    private struct BuildTableWithVoxelStore
    {
        public uint Size;
        public uint Version;
        public fixed byte EarlierMembers[264]; // 33 function pointers (offsets 8..271)
        public delegate* unmanaged[Cdecl]<NativeStats*, int> VoxelStoreStats;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ChatTablePrefix
    {
        public uint Size;
        public uint Version;
        public nint Subscribe;
        public nint Unsubscribe;
        public delegate* unmanaged[Cdecl]<uint, NativeStr, uint*, int> Send;
    }

    private static readonly object Lock = new();
    private static IDisposable? _check;
    private static IDisposable? _admission;
    private static volatile bool _wasOverEnvelope;

    // A proved HELLO is not sufficient to release Gameplay Ready until the server has checked the
    // dynamic capability and budget. Below the envelope leave the native fast path alone.
    internal static bool HoldForCompatibility => _wasOverEnvelope;

    static VoxelStoreGate()
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            Events.On<ServerStoppingEvent>(_ =>
            {
                lock (Lock) _wasOverEnvelope = false;
            });
        }
        finally { ModContext.CurrentMod = previous; }
    }

    /// <summary>Tests: supplies a synthetic snapshot instead of reading kiln.build.</summary>
    internal static Func<Snapshot?>? TestStatsProvider { get; set; }

    /// <summary>Tests: intercepts mid-session chat warnings instead of calling kiln.chat.</summary>
    internal static Action<string>? TestBroadcastWarning { get; set; }

    internal static Snapshot? ReadSnapshot()
    {
        if (TestStatsProvider is { } provider) return provider();
        if (sizeof(NativeStats) != 120 || sizeof(BuildTableWithVoxelStore) != 280) return null;
        var table = Services.Get<BuildTableWithVoxelStore>("kiln.build", 1);
        if (table == null || table->Size < (uint)sizeof(BuildTableWithVoxelStore) || table->VoxelStoreStats == null)
            return null;
        NativeStats raw = default;
        raw.Size = (uint)sizeof(NativeStats);
        if (table->VoxelStoreStats(&raw) != 0) return null;
        return new Snapshot(
            DynamicEnabled: raw.DynamicEnabled != 0,
            ServerActive: raw.ServerActive != 0,
            ServerChunks: raw.ServerChunks,
            ServerPoolCount: raw.ServerPoolCount,
            ServerPendingMips: raw.ServerPendingMips,
            ServerUsedPayload: raw.ServerUsedPayload,
            ServerTruePhysical: raw.ServerTruePhysical,
            ServerCapacityBytes: raw.ServerCapacityBytes,
            ClientActive: raw.ClientActive != 0,
            ClientChunks: raw.ClientChunks,
            ClientPoolCount: raw.ClientPoolCount,
            ClientPendingMips: raw.ClientPendingMips,
            ClientUsedPayload: raw.ClientUsedPayload,
            ClientTruePhysical: raw.ClientTruePhysical,
            ClientCapacityBytes: raw.ClientCapacityBytes,
            OsSafeHeadroom: raw.OsSafeHeadroom,
            ConfiguredMaxBytes: raw.ConfiguredMaxBytes);
    }

    /// <summary>Mip-aware vanilla client ceiling check (VOXELSTORE-DYNAMIC.md §4 + SMEAR-RE.md §4).
    /// Checks pending_mips > 0 &amp;&amp; chunks >= 25,000 so vanilla clients cannot slip in before updateMips drains.</summary>
    internal static bool IsOverVanillaEnvelope(in Snapshot s) =>
        s.ServerActive &&
        (s.ServerPoolCount > 1u ||
         s.ServerChunks >= VanillaEnvelopeChunks ||
         s.ServerTruePhysical >= VanillaEnvelopePhysicalBytes ||
         (s.ServerPendingMips > 0u && s.ServerChunks >= VanillaEnvelopeEarlyChunks));

    internal static bool OverVanillaEnvelope => ReadSnapshot() is { } s && IsOverVanillaEnvelope(in s);

    /// <summary>Live client voxel memory budget in MiB advertised in HELLO/WELCOME.</summary>
    internal static ulong ClientAvailMiB(in Snapshot s)
    {
        var baseCap = s.ClientActive && s.ClientCapacityBytes > 0 ? s.ClientCapacityBytes : VanillaPrimaryBytes;
        var total = baseCap > ulong.MaxValue - s.OsSafeHeadroom ? ulong.MaxValue : baseCap + s.OsSafeHeadroom;
        return total >> 20;
    }

    /// <summary>Handshake properties sent in HELLO and WELCOME (empty if kiln.build is unavailable or pre-33.10).</summary>
    internal static IReadOnlyDictionary<string, string> Properties()
    {
        if (ReadSnapshot() is not { } s) return new Dictionary<string, string>();
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [KeyDynamic] = s.DynamicEnabled ? "1" : "0",
            [KeyAvailMiB] = ClientAvailMiB(in s).ToString(CultureInfo.InvariantCulture),
            [KeyMaxMiB] = (s.ConfiguredMaxBytes >> 20).ToString(CultureInfo.InvariantCulture),
        };
    }

    /// <summary>Server handshake evaluation for a Kiln client. Returns null when admitted, else plain-English refusal.</summary>
    internal static string? Difference(IReadOnlyDictionary<string, string> client)
    {
        if (ReadSnapshot() is not { } s) return null;
        return EvaluateHandshake(in s, client);
    }

    /// <summary>Overflow-safe MiB ceiling (at least 1 MiB for user-facing messages).</summary>
    internal static ulong CeilMiB(ulong bytes) =>
        Math.Max(1UL, (bytes >> 20) + ((bytes & ((1UL << 20) - 1UL)) != 0 ? 1UL : 0UL));

    internal static string? EvaluateHandshake(in Snapshot server, IReadOnlyDictionary<string, string> client)
    {
        if (!IsOverVanillaEnvelope(in server)) return null;

        var physMiB = CeilMiB(server.ServerTruePhysical);
        if (!client.TryGetValue(KeyDynamic, out var dyn) || !string.Equals(dyn, "1", StringComparison.Ordinal))
        {
            return $"This world uses {physMiB} MiB ({server.ServerChunks.ToString("N0", CultureInfo.InvariantCulture)} chunks) of voxel data, " +
                   "above vanilla Enshrouded's 38 MiB / 32,768-chunk limit. Update Kiln to 0.2.0-dev.33.10+ " +
                   "(with voxelStoreDynamic enabled in kiln/config/build.json) to join without losing bases or smearing textures.";
        }

        var neededMiB = physMiB + ClientSafetyMarginMiB;
        if (!client.TryGetValue(KeyAvailMiB, out var availStr) || !TryBudgetMiB(availStr, out var availMiB) ||
            !client.TryGetValue(KeyMaxMiB, out var maxStr) || !TryBudgetMiB(maxStr, out var maxMiB))
            return "Kiln could not verify your available voxel memory and voxelStoreMaxMiB. Update Kiln and reconnect.";

        var budgetMiB = maxMiB == 0 ? availMiB : Math.Min(availMiB, maxMiB);
        if (budgetMiB < neededMiB)
        {
            return $"This world currently needs ~{neededMiB} MiB of voxel memory, but your PC only has {budgetMiB} MiB " +
                   "of available memory headroom. Close background apps or raise voxelStoreMaxMiB in kiln/config/build.json to join safely.";
        }

        return null;
    }

    // Both wire values come from uint64 byte counts. TryParse alone accepts trailing NULs.
    private static bool TryBudgetMiB(string value, out ulong mib) =>
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out mib) &&
        mib <= (ulong.MaxValue >> 20) && value[^1] != '\0';

    // Older cores let mods supply arbitrary handshake properties. An explicitly older build
    // cannot gain the allocator by supplying similarly named keys. Unnumbered local builds
    // ("0.2.0-dev") still need the capability and both budget fields.
    private static bool LegacyCore(string? version)
    {
        const string prefix = "0.2.0-dev.";
        if (version is null) return true;
        if (!version.StartsWith(prefix, StringComparison.Ordinal))
        {
            var core = version.AsSpan();
            var suffix = core.IndexOfAny('-', '+');
            return !Version.TryParse(suffix < 0 ? core : core[..suffix], out var release) ||
                   (release.Major == 0 && release.Minor < 2);
        }
        var parts = version.AsSpan(prefix.Length);
        var metadata = parts.IndexOf('+');
        if (metadata >= 0) parts = parts[..metadata];
        var dot = parts.IndexOf('.');
        if (!uint.TryParse(dot < 0 ? parts : parts[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out var wave))
            return true;
        if (wave != 33) return wave < 33;
        if (dot < 0) return true;
        var patch = parts[(dot + 1)..];
        var end = patch.IndexOfAny('.', '-');
        return !uint.TryParse(end < 0 ? patch : patch[..end], NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 10;
    }

    internal static string? PeerRefusal(NetPeer peer)
    {
        if (NetAdmission.IsLocalMachine(peer) || ReadSnapshot() is not { } s || !IsOverVanillaEnvelope(in s)) return null;
        return EvaluateHandshake(in s, peer.Properties) ?? (LegacyCore(peer.KilnVersion) ? VanillaRefusalReason : null);
    }

    internal static bool VanillaAllowed() => !OverVanillaEnvelope || NetEngine.Config.AllowVanillaOverVoxelCap;

    /// <summary>Registers the handshake check once per process (called from NetworkStartup).</summary>
    internal static void Start()
    {
        lock (Lock)
            _check ??= NetHandshakeChecks.Register(new NetHandshakeChecks.Check(HandshakeName, Properties, Difference));
    }

    /// <summary>Called before admission decisions each server tick: ensures the vanilla admission rule is registered and
    /// detects mid-session crossing of the vanilla envelope while incompatible peers are connected.</summary>
    internal static void ServerTick()
    {
        var serverRole = NetEngine.TestServerRole ?? ((NetNative.ReadStatus()?.Roles ?? 0) & NetNative.RoleServer) != 0;
        if (!serverRole)
        {
            lock (Lock) _wasOverEnvelope = false;
            return;
        }

        bool needAdmission;
        lock (Lock) needAdmission = _admission is null;
        if (needAdmission)
        {
            IDisposable reg;
            try
            {
                reg = NetAdmission.Require(AdmissionHolder, static () => VanillaAllowed(), VanillaRefusalReason);
            }
            catch (Exception e)
            {
                NetEngine.Log(LogLevel.Warn, $"voxel store: could not register vanilla admission rule: {e.Message}");
                return;
            }
            IDisposable? duplicate = null;
            lock (Lock)
            {
                if (_admission is null) _admission = reg;
                else duplicate = reg;
            }
            try { duplicate?.Dispose(); } catch { }
        }

        var snap = ReadSnapshot();
        var over = snap is { } s && IsOverVanillaEnvelope(in s);
        if (!over)
        {
            bool wasOver;
            lock (Lock)
            {
                wasOver = _wasOverEnvelope;
                _wasOverEnvelope = false;
            }
            if (wasOver) NetAdmission.Changed();
            return;
        }
        lock (Lock)
        {
            if (_wasOverEnvelope) return;
            _wasOverEnvelope = true;
        }
        NetAdmission.Changed();

        var st = snap!.Value;
        var physMiB = CeilMiB(st.ServerTruePhysical);
        var incompatible = FindIncompatibleConnectedPeers();
        if (incompatible.Count > 0)
        {
            var names = string.Join(", ", incompatible.Take(8).Select(p =>
                $"{(p.Name.Length > 0 ? p.Name : $"0x{p.Id:x}")} ({(p.State == NetPeerState.Vanilla ? "vanilla" : "Kiln < 33.10 / dynamic off")})"));
            var more = incompatible.Count > 8 ? $" and {incompatible.Count - 8} more" : "";
            NetEngine.Log(LogLevel.Warn,
                $"voxel store: world crossed vanilla limit mid-session ({physMiB} MiB, {st.ServerChunks} chunks, {st.ServerPoolCount} pool(s)); " +
                $"already-connected peer(s) cannot load chunks past vanilla's ceiling without losing blocks or smearing textures: {names}{more}");
            BroadcastChatWarning(
                $"[Kiln] Warning: this world just exceeded vanilla Enshrouded's voxel limit ({physMiB} MiB, {st.ServerChunks} chunks). " +
                "Connected players without Kiln 0.2.0-dev.33.10+ may see missing blocks or smeared textures until they update Kiln.");
        }
        else
        {
            NetEngine.Log(LogLevel.Warn,
                $"voxel store: world crossed vanilla limit ({physMiB} MiB, {st.ServerChunks} chunks, {st.ServerPoolCount} pool(s)); " +
                (NetEngine.Config.AllowVanillaOverVoxelCap
                    ? "allowVanillaOverVoxelCap is true in network.json: vanilla clients are still allowed"
                    : "new vanilla and Kiln < 0.2.0-dev.33.10 clients will now be refused"));
        }
    }

    internal static List<NetPeer> FindIncompatibleConnectedPeers()
    {
        var list = new List<NetPeer>();
        foreach (var p in NetEngine.ServerPeers())
        {
            if (p.State is NetPeerState.Closed or NetPeerState.Rejected or NetPeerState.Connecting) continue;
            if (NetAdmission.IsLocalMachine(p)) continue;
            if (p.State == NetPeerState.Vanilla)
            {
                list.Add(p);
            }
            else if (p.State == NetPeerState.Ready &&
                     (LegacyCore(p.KilnVersion) || !p.Properties.TryGetValue(KeyDynamic, out var dyn) || !string.Equals(dyn, "1", StringComparison.Ordinal)))
            {
                list.Add(p);
            }
        }
        return list;
    }

    private static void BroadcastChatWarning(string message)
    {
        if (TestBroadcastWarning is { } testHook)
        {
            testHook(message);
            return;
        }
        try
        {
            var chat = Services.Get<ChatTablePrefix>("kiln.chat", 1);
            if (chat == null || chat->Size < (uint)sizeof(ChatTablePrefix) || chat->Send == null) return;
            var utf8 = Encoding.UTF8.GetBytes(message);
            fixed (byte* ptr = utf8)
            {
                uint delivered = 0;
                chat->Send(0, new NativeStr { Ptr = ptr, Len = (nuint)utf8.Length }, &delivered);
            }
        }
        catch (Exception e)
        {
            NetEngine.Log(LogLevel.Warn, $"voxel store: could not send mid-session chat warning: {e.Message}");
        }
    }

    internal static void OnAdmissionResetForTests()
    {
        lock (Lock)
        {
            _admission = null;
            _wasOverEnvelope = false;
        }
    }

    internal static void ResetForTests()
    {
        IDisposable? check, admission;
        lock (Lock)
        {
            check = _check;
            admission = _admission;
            _check = null;
            _admission = null;
            _wasOverEnvelope = false;
        }
        check?.Dispose();
        try { admission?.Dispose(); } catch { }
        TestStatsProvider = null;
        TestBroadcastWarning = null;
    }
}
