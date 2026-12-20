// SPDX-License-Identifier: MIT
// Mirror of native/core/abi/services/kiln_routines.h (kiln.routines v1), and the JSON it speaks: the snapshot of one
// villager's routine (inspect, and inside events) and the two events.
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Kiln;

internal static unsafe class RoutineNative
{
    public const string Service = "kiln.routines";
    public const uint Version = 1;
    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4, BufferTooSmall = 5;

    [StructLayout(LayoutKind.Sequential)]
    public struct Result
    {
        public uint Size, Ok;
        public ulong Ticket, Revision;
        public uint NpcId, ReasonCode;
        public NativeStr Reason;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, uint, NativeStr, delegate* unmanaged[Cdecl]<Result*, void*, void>, void*, ulong*, int> Assign;
        public delegate* unmanaged[Cdecl]<ulong, uint, delegate* unmanaged[Cdecl]<Result*, void*, void>, void*, ulong*, int> Remove;
        public delegate* unmanaged[Cdecl]<ulong, uint, delegate* unmanaged[Cdecl]<Result*, void*, void>, void*, ulong*, int> Resume;
        public delegate* unmanaged[Cdecl]<uint, byte*, nuint, nuint*, int> Inspect;
        public delegate* unmanaged[Cdecl]<ulong, void> RevokeOwner;
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<NativeStr, void*, void>, void*, ulong*, int> SubscribeEvents;
        public delegate* unmanaged[Cdecl]<ulong, int> UnsubscribeEvents;
        // the framework members (kiln_routines.h): the service ships with them; the test kit's fake serves the seven above
        public delegate* unmanaged[Cdecl]<ulong, uint, NativeStr, ulong, uint, NativeStr, delegate* unmanaged[Cdecl]<Result*, void*, void>, void*, ulong*, int> Restore;
        public delegate* unmanaged[Cdecl]<ulong, int> SetRevisionFloor;
        public delegate* unmanaged[Cdecl]<ulong, NativeStr, int> ClaimMod;
        // the holds (Kiln.Creatures calls them through its own mirror)
        public nint Hold, Release, HoldFlags;
        // since 1.0: travel and jobs
        public delegate* unmanaged[Cdecl]<ulong, uint, NativeStr, Place*, int> SetPlace;
        public delegate* unmanaged[Cdecl]<ulong, uint, ulong, uint, int> SettleJob;
        public delegate* unmanaged[Cdecl]<uint> TravelFlags;
    }

    /// <summary>KilnRoutinePlace (since 1.0): a place for set_place.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Place
    {
        public uint Size, Why;
        public float X, Y, Z;
        public uint Reserved;
    }

    // KILN_ROUTINE_WHY_* (since 1.0)
    public const uint WhyNone = 0, WhyPlaceMissing = 1, WhyTargetGone = 2, WhyStationBusy = 3, WhyNoIngredients = 4, WhyNoOutputSpace = 5,
        WhyJobFailed = 6;
    // KILN_ROUTINES_TRAVEL_* (since 1.0)
    public const uint TravelGoTo = 1, TravelJob = 2;

    /// <summary>The table has the travel members (since 1.0).</summary>
    public static bool HasTravel(Table* t) =>
        HasRestore(t) && t->Header.Size >= (uint)sizeof(Table) && t->SetPlace != null && t->SettleJob != null && t->TravelFlags != null;

    /// <summary>What travel serves on this table now: KILN_ROUTINES_TRAVEL_* bits, 0 without the members.</summary>
    public static uint Travel(Table* t) => HasTravel(t) ? t->TravelFlags() : 0;

    /// <summary>The table without the framework members (what the test kit's fake serves), for the lookup.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct V1Table
    {
        public ServiceHeader Header;
        public nint Assign, Remove, Resume, Inspect, RevokeOwner, SubscribeEvents, UnsubscribeEvents;
    }

    /// <summary>The size of the table without the framework members (what the test kit's fake serves).</summary>
    public static readonly uint V1Size = (uint)(sizeof(ServiceHeader) + 7 * sizeof(nint));

    /// <summary>The table has the framework members: restore, set_revision_floor and claim_mod.</summary>
    public static bool HasRestore(Table* t) => t != null && t->Header.Size >= RestoreSize && t->Restore != null && t->SetRevisionFloor != null && t->ClaimMod != null;

    /// <summary>The size of the table up to claim_mod (the framework members); a later table is larger (the holds, since
    /// 1.0 travel).</summary>
    public static readonly uint RestoreSize = (uint)(sizeof(ServiceHeader) + 10 * sizeof(nint));

    /// <summary>Names the owner a mod's calls come with (claim_mod); nothing when the table has no framework members.</summary>
    public static void Claim(Table* t, ulong owner, string mod)
    {
        if (!HasRestore(t) || owner == 0 || mod.Length == 0) return;
        var bytes = System.Text.Encoding.UTF8.GetBytes(mod);
        fixed (byte* p = bytes) t->ClaimMod(owner, new NativeStr { Ptr = p, Len = (nuint)bytes.Length });
    }

    public const uint RestoreSuspended = 1;

    private static Table* _table;

    /// <summary>The service's table, or null. Looked up again while it is missing; a table too small for v1's members is
    /// not this service.</summary>
    public static Table* T
    {
        get
        {
            if (_table != null) return _table;
            // looked up by the members every kiln.routines has (the test kit's fake serves those seven): asking for the whole
            // Table would refuse a table without the framework members, which HasRestore checks before any use of them
            var t = (Table*)Services.Get<V1Table>(Service, Version);
            return t != null && t->Header.Size >= V1Size ? _table = t : null;
        }
    }

    /// <summary>For the test kit's next harness: look the table up again.</summary>
    internal static void Forget() => _table = null;

    // ---- the JSON ----

    /// <summary>A snapshot object as the service writes it. Throws <see cref="FormatException"/> when it is another shape.</summary>
    public static RoutineSnapshot Snapshot(JsonElement e)
    {
        try
        {
            var task = e.GetProperty("task");
            var last = e.GetProperty("lastReason");
            return new RoutineSnapshot(
                e.GetProperty("npcId").GetUInt32(), e.GetProperty("owner").GetString()!, e.GetProperty("key").GetString()!,
                e.GetProperty("planVersion").GetUInt32(), e.GetProperty("revision").GetUInt64(),
                Enum.Parse<RoutineAssignmentState>(e.GetProperty("assignment").GetString()!),
                e.GetProperty("windowIndex").GetInt32(), e.GetProperty("invocation").GetUInt64(),
                Task(task, e.GetProperty("key").GetString()!, e.GetProperty("windowIndex").GetInt32()),
                Enum.Parse<RoutineTaskState>(e.GetProperty("taskState").GetString()!),
                (VillagerState)e.GetProperty("nativeState").GetByte(), last.ValueKind == JsonValueKind.Null ? null : last.GetString());
        }
        catch (Exception x) when (x is KeyNotFoundException or InvalidOperationException or ArgumentException or OverflowException)
        {
            throw new FormatException($"kiln.routines wrote a snapshot Kiln.Blocks does not read: {x.Message}", x);
        }
    }

    private static RoutineTask? Task(JsonElement e, string key, int window)
    {
        if (e.ValueKind == JsonValueKind.Null) return null;
        if (!RoutineKinds.TryParse(e.GetString(), out var kind, out var problem)) throw new FormatException(problem);
        if (!RoutineKinds.Travels(kind)) return RoutineKinds.Task(kind);
        // since 1.0: the service names a travel task by its kind; its place and measure are its window's in the plan as
        // defined in this process (null when that window is no longer this kind)
        return RoutineRegistry.Find(key)?.Plan is { } plan && window >= 0 && window < plan.Windows.Length && plan.Windows[window].Task == kind
            ? RoutineKinds.TaskOf(plan.Windows[window])
            : null;
    }

    /// <summary>One event document of the service as the event Kiln posts for it.</summary>
    public static KilnEvent Event(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var e = doc.RootElement;
        try
        {
            var teardown = e.GetProperty("teardown").GetBoolean();
            var reason = e.GetProperty("reason");
            switch (e.GetProperty("type").GetString())
            {
                case "assignment":
                    var before = e.GetProperty("before");
                    return new RoutineAssignmentChangedEvent(before.ValueKind == JsonValueKind.Null ? null : Snapshot(before), Snapshot(e.GetProperty("after")),
                        reason.GetString() ?? "", teardown);
                case "task":
                    return new RoutineTaskChangedEvent(e.GetProperty("npcId").GetUInt32(), e.GetProperty("key").GetString()!, e.GetProperty("planVersion").GetUInt32(),
                        e.GetProperty("revision").GetUInt64(), e.GetProperty("invocation").GetUInt64(),
                        Task(e.GetProperty("task"), e.GetProperty("key").GetString()!, e.GetProperty("windowIndex").GetInt32()),
                        Enum.Parse<RoutineTaskState>(e.GetProperty("from").GetString()!), Enum.Parse<RoutineTaskState>(e.GetProperty("to").GetString()!),
                        reason.ValueKind == JsonValueKind.Null ? null : reason.GetString(), teardown);
                case var other:
                    throw new FormatException($"kiln.routines sent an event of type \"{other}\"");
            }
        }
        catch (Exception x) when (x is KeyNotFoundException or InvalidOperationException or ArgumentException or OverflowException)
        {
            throw new FormatException($"kiln.routines sent an event Kiln.Blocks does not read: {x.Message}", x);
        }
    }
}
