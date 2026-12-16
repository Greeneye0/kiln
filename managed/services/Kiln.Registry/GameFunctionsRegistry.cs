// SPDX-License-Identifier: MIT
// Read-only registry status and conflict view of kiln.gate.functions v1 (native/core/abi/services/kiln_gate_functions.h).
// Preserves Kiln's registry principle: exposes only Kiln canonical ids, display names, stability, side, state, capability,
// subscriber/override/conflict counts, and plain-English override conflict summaries. Raw addresses, RVAs, sigdb symbols,
// and internal-tier implementation details are never exposed.
#pragma warning disable KILNX035
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Kiln.Registry;

public static partial class Registries
{
    /// <summary>Read-only status and conflict view of Kiln's <c>gameFunctions</c> registry.</summary>
    [Experimental("KILNX035")]
    public static GameFunctionsView GameFunctions { get; } = new();
}

/// <summary>Read-only status of a built-in or community game function visible to mods.</summary>
/// <param name="Id">Canonical function ID. A library uses its owner prefix, as in <c>orchard:api.harvest</c>.</param>
/// <param name="DisplayName">Human-readable function name, never null or empty.</param>
/// <param name="Stability">Access tier. Published library functions report <c>community</c>. Built-in functions report <c>service</c> or <c>advanced</c>.</param>
/// <param name="Side">Process side (<c>"server"</c>, <c>"client"</c>, or <c>"both"</c>).</param>
/// <param name="State">Runtime state (<c>"unresolved"</c>, <c>"resolved"</c>, <c>"hooked"</c>, <c>"faulted"</c>, or <c>"unavailable"</c>).</param>
/// <param name="Capability">Capability row gating this function, or empty if ungated.</param>
/// <param name="SubscriberCount">Active hook registrations. One mod can register at several stages.</param>
/// <param name="OverrideCount">Active override subscribers.</param>
/// <param name="ConflictCount">Recorded override conflict count.</param>
/// <param name="Available">True when the function is resolved or hooked on this build.</param>
[Experimental("KILNX035")]
public sealed record GameFunctionStatus(
    string Id,
    string DisplayName,
    string Stability,
    string Side,
    string State,
    string Capability,
    int SubscriberCount,
    int OverrideCount,
    int ConflictCount,
    bool Available);

/// <summary>Plain-English description of an active override conflict in the <c>gameFunctions</c> registry.</summary>
/// <param name="FunctionId">Canonical Kiln function identifier.</param>
/// <param name="DisplayName">Human-readable function name, never null or empty.</param>
/// <param name="Winner">Owner of the effective (latest) override.</param>
/// <param name="Losers">Owners of earlier overrides superseded by <paramref name="Winner"/>.</param>
/// <param name="Summary">Plain-English summary naming the function, winner, and overridden owners.</param>
[Experimental("KILNX035")]
public sealed record GameFunctionConflictInfo(
    string FunctionId,
    string DisplayName,
    string Winner,
    IReadOnlyList<string> Losers,
    string Summary);

/// <summary>Read-only view of Kiln's <c>gameFunctions</c> registry (<see cref="Registries.GameFunctions"/>).</summary>
[Experimental("KILNX035")]
public sealed unsafe class GameFunctionsView
{
    /// <summary>Native service name (<c>kiln.gate.functions</c>).</summary>
    public const string Service = "kiln.gate.functions";

    private const uint StabilityInternal = 1;
    private const uint StabilityService = 2;
    private const uint StabilityAdvanced = 3;

    private const uint SideServer = 1;
    private const uint SideClient = 2;
    private const uint SideBoth = 3;

    private const uint StateUnresolved = 0;
    private const uint StateResolved = 1;
    private const uint StateHooked = 2;
    private const uint StateFaulted = 3;
    private const uint StateUnavailable = 4;

    private const uint InfoDynamic = 1u << 0;
    private const uint InfoIdOmitted = 1u << 1;

    internal GameFunctionsView() { }

    /// <summary>True when <c>kiln.gate.functions</c> is available on this build (or faked in tests),
    /// or when at least one community library game function is published.</summary>
    [AnyThread]
    public bool Available => Backend() is not null || LibraryGameCatalog.HasAny();

    /// <summary>Returns status snapshots for every <c>service</c>, <c>advanced</c>, and published community function in the registry.
    /// Internal-tier entries are omitted.</summary>
    /// <returns>All visible game function status records, or an empty list when <see cref="Available"/> is false.</returns>
    [AnyThread]
    public IReadOnlyList<GameFunctionStatus> All()
    {
        var b = Backend();
        if (b is not null)
        {
            var nativeCount = Math.Max(0, b.Count());
            if (nativeCount == 0) return [];
            var list = new List<GameFunctionStatus>(Math.Min(nativeCount, 65536));
            for (uint i = 0; i < (uint)nativeCount; i++)
            {
                if (b.TryAt(i, out var raw) && IsPublicTier(in raw))
                    list.Add(ToStatus(in raw));
            }
            return list;
        }

        var community = LibraryGameCatalog.Snapshot();
        if (community.Length == 0) return [];
        var fallback = new List<GameFunctionStatus>(community.Length);
        foreach (var row in community)
            fallback.Add(ToCommunityStatus(row));
        return fallback;
    }

    /// <summary>Looks up a <c>service</c>, <c>advanced</c>, or published community game function by its canonical Kiln id.</summary>
    /// <param name="id">Canonical Kiln function identifier (for example <c>"combat.applyDamage"</c>).</param>
    /// <returns>The current status, including unavailable entries, or null if the ID is unknown or internal.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is null or empty.</exception>
    [AnyThread]
    public GameFunctionStatus? Find(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        var b = Backend();
        if (b is not null)
            return b.TryFind(id, out var raw) && IsPublicTier(in raw) ? ToStatus(in raw) : null;

        return LibraryGameCatalog.TryFind(id, out var row) ? ToCommunityStatus(row) : null;
    }

    /// <summary>Returns active override conflicts in plain English, omitting internal-tier functions and native details.</summary>
    /// <returns>Active override conflicts, or an empty list when none exist or <see cref="Available"/> is false.</returns>
    [AnyThread]
    public IReadOnlyList<GameFunctionConflictInfo> Conflicts()
    {
        var b = Backend();
        if (b is not null)
        {
            var json = b.ReportJson();
            if (string.IsNullOrEmpty(json)) return [];
            List<GameFunctionConflictInfo>? nativeResult = null;
            try
            {
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("conflicts", out var arr) &&
                    arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var funcId = GetStr(item, "function");
                        if (funcId.Length == 0) continue;
                        var hasEntry = b.TryFind(funcId, out var fn);
                        // Hide conflicts belonging to internal-tier functions.
                        if (hasEntry && !IsPublicTier(in fn)) continue;
                        if (string.Equals(GetStr(item, "stability"), "internal", StringComparison.OrdinalIgnoreCase)) continue;

                        var winner = GetStr(item, "winner");
                        if (winner.Length == 0) continue;
                        var displayName = GetStr(item, "displayName");
                        if (displayName.Length == 0)
                            displayName = hasEntry && fn.DisplayName.Length > 0
                                ? fn.DisplayName
                                : DisplayNames.FromKilnName(funcId);
                        var losers = new List<string>();
                        if (item.TryGetProperty("losers", out var losersEl) && losersEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var l in losersEl.EnumerateArray())
                            {
                                if (l.ValueKind == JsonValueKind.String)
                                {
                                    var s = l.GetString() ?? "";
                                    if (s.Length > 0) losers.Add(s);
                                }
                                else if (l.ValueKind == JsonValueKind.Object)
                                {
                                    var owner = GetStr(l, "owner");
                                    if (owner.Length > 0) losers.Add(owner);
                                }
                            }
                        }
                        var summary = losers.Count > 0
                            ? $"{displayName}: {winner} overrides {string.Join(", ", losers)} (later wins)"
                            : $"{displayName}: {winner} is the active override";
                        (nativeResult ??= []).Add(new GameFunctionConflictInfo(funcId, displayName, winner, losers, summary));
                    }
                }
            }
            catch (JsonException)
            {
                return [];
            }
            return nativeResult ?? (IReadOnlyList<GameFunctionConflictInfo>)[];
        }

        var community = LibraryGameCatalog.Snapshot();
        if (community.Length == 0) return [];
        List<GameFunctionConflictInfo>? result = null;
        foreach (var row in community)
        {
            if (row.Overrides.Length < 2 || row.State is not ("resolved" or "hooked")) continue;
            var displayName = DisplayNames.FromKilnName(row.Id);
            var winner = row.Overrides[^1];
            var losers = row.Overrides[..^1];
            var summary = $"{displayName}: {winner} overrides {string.Join(", ", losers)} (later wins)";
            (result ??= []).Add(new GameFunctionConflictInfo(row.Id, displayName, winner, losers, summary));
        }

        return result ?? (IReadOnlyList<GameFunctionConflictInfo>)[];
    }

    private static GameFunctionStatus ToCommunityStatus(LibraryGameRow row)
    {
        var dn = DisplayNames.FromKilnName(row.Id);
        var state = row.State;
        var available = state is "resolved" or "hooked";
        var side = row.Role switch
        {
            LibraryRole.Authority => "server",
            LibraryRole.Client => "client",
            _ => "unknown",
        };
        var overrides = row.Overrides.Length;
        return new GameFunctionStatus(
            row.Id,
            dn,
            "community",
            side,
            state,
            "",
            row.Subscribers.Length,
            overrides,
            available && overrides >= 2 ? 1 : 0,
            available);
    }

    private static bool IsPublicTier(in EntryRaw raw) =>
        (raw.Flags & InfoDynamic) != 0 || raw.Stability is StabilityService or StabilityAdvanced;

    private static GameFunctionStatus ToStatus(in EntryRaw raw)
    {
        var dn = !string.IsNullOrWhiteSpace(raw.DisplayName) ? raw.DisplayName.Trim() : DisplayNames.FromKilnName(raw.Id);
        var available = raw.State is StateResolved or StateHooked;
        var stability = (raw.Flags & InfoDynamic) != 0 ? "community" : StabilityName(raw.Stability);
        return new GameFunctionStatus(
            raw.Id,
            dn,
            stability,
            SideName(raw.Side),
            StateName(raw.State),
            raw.Capability,
            raw.SubscriberCount,
            raw.OverrideCount,
            raw.ConflictCount,
            available);
    }

    private static string StabilityName(uint stability) => stability switch
    {
        StabilityInternal => "internal",
        StabilityService => "service",
        StabilityAdvanced => "advanced",
        _ => "unknown",
    };

    private static string SideName(uint side) => side switch
    {
        SideServer => "server",
        SideClient => "client",
        SideBoth => "both",
        _ => "unknown",
    };

    private static string StateName(uint state) => state switch
    {
        StateUnresolved => "unresolved",
        StateResolved => "resolved",
        StateHooked => "hooked",
        StateFaulted => "faulted",
        StateUnavailable => "unavailable",
        _ => "unknown",
    };

    private static string GetStr(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    // ---- Native binding & test seam (mirrors RegistryViews.cs) ----

    internal readonly record struct EntryRaw(
        string Id,
        string DisplayName,
        uint Stability,
        uint Side,
        uint State,
        string Capability,
        int SubscriberCount,
        int OverrideCount,
        int ConflictCount,
        uint Flags = 0);

    internal interface IBackend
    {
        int Count();
        bool TryAt(uint index, out EntryRaw entry);
        bool TryFind(string id, out EntryRaw entry);
        string? ReportJson();
    }

    /// <summary>Test/TestKit backend override (null uses the native <c>kiln.gate.functions</c> table).</summary>
    internal static volatile IBackend? Override;

    internal static void UseNativeForTests(NativeTable* table) =>
        Override = table == null ? null : new NativeBackend(table);

    internal static IBackend? Backend() => Override ?? NativeBackend.Instance;

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeInfo
    {
        public uint Size;
        public uint StableId;
        public uint Side;
        public uint Thread;
        public uint Stability;
        public uint Modes;
        public uint TapCount;
        public uint State;
        public uint SubscriberCount;
        public uint OverrideCount;
        public uint ConflictCount;
        public uint Flags;
        public nuint Address;
        public nuint Rva;
        public fixed byte Id[96];
        public fixed byte Symbol[96];
        public fixed byte Capability[64];
        public fixed byte DisplayName[96];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<NativeStr, NativeInfo*, int> Find;
        public void* FindBySymbol;
        public void* Info;
        public delegate* unmanaged[Cdecl]<uint> Count;
        public delegate* unmanaged[Cdecl]<uint, NativeInfo*, int> At;
        public void* TapInfo;
        public void* Subscribe;
        public void* SubscribeTap;
        public void* Unsubscribe;
        public void* RevokeOwner;
        public void* Call;
        public void* CallOriginal;
        public void* SetFake;
        public void* ClearFake;
        public void* InvokeHookForTest;
        public void* TriggerTapForTest;
        public void* ResolveAddress;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> ReportJson;
    }

    private sealed class NativeBackend : IBackend
    {
        private const int Ok = 0;
        private const int BufferTooSmall = 5;

        private static readonly object Gate = new();
        private static volatile NativeBackend? _instance;
        private readonly NativeTable* _t;

        internal NativeBackend(NativeTable* t) => _t = t;

        internal static NativeBackend? Instance
        {
            get
            {
                if (_instance is not null) return _instance;
                lock (Gate)
                {
                    if (_instance is not null) return _instance;
                    var t = (NativeTable*)Kiln.Backend.Current.Service(Service, 1);
                    if (t == null || t->Header.Size < (uint)sizeof(NativeTable) ||
                        t->Find == null || t->Count == null || t->At == null || t->ReportJson == null)
                        return null;
                    return _instance = new NativeBackend(t);
                }
            }
        }

        public int Count() => (int)_t->Count();

        public bool TryAt(uint index, out EntryRaw entry)
        {
            entry = default;
            NativeInfo raw = default;
            raw.Size = (uint)sizeof(NativeInfo);
            if (_t->At(index, &raw) != Ok) return false;
            entry = Convert(ref raw);
            return true;
        }

        public bool TryFind(string id, out EntryRaw entry)
        {
            entry = default;
            NativeInfo raw = default;
            raw.Size = (uint)sizeof(NativeInfo);
            var bytes = Encoding.UTF8.GetBytes(id);
            int rc;
            fixed (byte* p = bytes)
                rc = _t->Find(new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, &raw);
            if (rc != Ok) return false;
            entry = Convert(ref raw);
            return true;
        }

        public string? ReportJson()
        {
            var buf = new byte[4096];
            for (var attempt = 0; attempt < 4; attempt++)
            {
                nuint len = 0;
                int rc;
                fixed (byte* p = buf)
                    rc = _t->ReportJson(p, (nuint)buf.Length, &len);
                if (rc == Ok && len <= (nuint)buf.Length)
                    return Encoding.UTF8.GetString(buf, 0, (int)len);
                if (rc == BufferTooSmall && len > 0 && len <= 16 * 1024 * 1024)
                {
                    buf = new byte[(int)len + 256];
                    continue;
                }
                return null;
            }
            return null;
        }

        private static EntryRaw Convert(ref NativeInfo raw)
        {
            fixed (NativeInfo* p = &raw)
            {
                var id = ReadCString(p->Id, 96);
                if ((p->Flags & InfoIdOmitted) != 0 || ((p->Flags & InfoDynamic) != 0 && id.Length == 0))
                {
                    id = LibraryGameCatalog.TryReadEntryText(p->StableId, LibraryGameTextField.Id, out var fullId)
                        ? fullId
                        : "";
                }
                var displayName = (p->Flags & InfoDynamic) != 0 &&
                    LibraryGameCatalog.TryReadEntryText(p->StableId, LibraryGameTextField.DisplayName, out var fullDn) &&
                    fullDn.Length > 0
                    ? fullDn
                    : ReadCString(p->DisplayName, 96);
                return new EntryRaw(
                    id,
                    displayName,
                    p->Stability,
                    p->Side,
                    p->State,
                    ReadCString(p->Capability, 64),
                    (int)p->SubscriberCount,
                    (int)p->OverrideCount,
                    (int)p->ConflictCount,
                    p->Flags);
            }
        }

        private static string ReadCString(byte* p, int maxLen)
        {
            if (p == null || maxLen <= 0) return "";
            var len = 0;
            while (len < maxLen && p[len] != 0) len++;
            return len == 0 ? "" : Encoding.UTF8.GetString(p, len);
        }
    }
}
