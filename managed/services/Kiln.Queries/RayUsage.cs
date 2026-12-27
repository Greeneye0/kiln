// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Runtime.InteropServices;

namespace Kiln;

// kiln.queries ray_usage (since mod API 0.2.80, offset 216): the last finished step's shared ray bucket, per owner.
internal static unsafe partial class QueriesNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct RayUse
    {
        public uint Size, Rays, Refused, Reserved;
        public ulong Owner, Nanoseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RayUsageResult
    {
        public uint Size, Ok;
        public NativeStr Reason;
        public ulong Step;
        public uint Rays, Refused;
        public ulong Nanoseconds;
        public uint MaxRays, MaxMicroseconds, Owners, Written;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct UsageTail
    {
        public LakeTail Previous;
        public delegate* unmanaged[Cdecl]<RayUsageResult*, RayUse*, uint, int> RayUsage;
    }

    internal static UsageTail* Usage
    {
        get
        {
            var t = (UsageTail*)T;
            return t != null && ((Table*)t)->Header.Size >= sizeof(UsageTail) && t->RayUsage != null ? t : null;
        }
    }
}

/// <summary>One user of the shared ray budget in a step (<see cref="Queries.RayUsage"/>). Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public sealed class RayBudgetUser
{
    internal RayBudgetUser(ulong owner, int rays, int refused, TimeSpan time)
    {
        var mod = owner == 0 ? null : ModContext.ModOfOwner(owner);
        Mod = mod?.Id;
        DisplayName = DisplayNameOf(owner);
        Rays = rays;
        Refused = refused;
        Time = time;
    }

    internal static string DisplayNameOf(ulong owner) =>
        owner == 0 ? "Kiln" : ModContext.ModOfOwner(owner)?.Name ?? string.Create(CultureInfo.InvariantCulture, $"Owner {owner}");

    /// <summary>Who, never null: the mod's name (also of a mod unloaded since), <c>Kiln</c> for Kiln's own rays (its native
    /// users, and its services when no mod asked), or <c>Owner</c> and its number for any other owner, such as a native plugin.</summary>
    public string DisplayName { get; }
    /// <summary>The mod's id (<c>kiln.mod.json</c>'s <c>id</c>); null for Kiln's own rays and any other owner.</summary>
    public string? Mod { get; }
    /// <summary>Rays the budget gave it: the game was asked.</summary>
    public int Rays { get; }
    /// <summary>Rays refused with <c>BudgetExceeded</c>. Not <c>FrameBudget</c>: that is the mod's own frame-read limit, not
    /// this budget.</summary>
    public int Refused { get; }
    /// <summary>The game's ray time of its rays, as the budget counts it.</summary>
    public TimeSpan Time { get; }

    /// <summary>For logs.</summary>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{DisplayName}: {Rays} rays, {Refused} refused, {Time.TotalMicroseconds:0} µs");
}

/// <summary>What the shared ray budget gave in one finished server step (<see cref="Queries.RayUsage"/>). Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public sealed class RayBudgetUsage
{
    internal RayBudgetUsage(ulong step, int rays, int refused, TimeSpan time, int maxRays, TimeSpan maxTime, IReadOnlyList<RayBudgetUser> users)
    {
        Step = step;
        Rays = rays;
        Refused = refused;
        Time = time;
        MaxRays = maxRays;
        MaxTime = maxTime;
        Users = users;
    }

    /// <summary>The server step read: the one before the step that runs now. 0 while the world runs its first step.</summary>
    public ulong Step { get; }
    /// <summary>Rays the budget gave in it, of <see cref="MaxRays"/>.</summary>
    public int Rays { get; }
    /// <summary>Rays it refused with <c>BudgetExceeded</c> (not <c>FrameBudget</c>, a mod's own frame-read limit).</summary>
    public int Refused { get; }
    /// <summary>The game's ray time in it, of <see cref="MaxTime"/>.</summary>
    public TimeSpan Time { get; }
    /// <summary>The rays a step may use: <c>maxRaysPerStep</c>.</summary>
    public int MaxRays { get; }
    /// <summary>The ray time a step may use: <c>maxRayMicrosecondsPerStep</c>.</summary>
    public TimeSpan MaxTime { get; }
    /// <summary>Who asked in the step, given or refused, in the order each first asked.</summary>
    public IReadOnlyList<RayBudgetUser> Users { get; }

    /// <summary>For logs.</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"step {Step}: {Rays}/{MaxRays} rays, {Refused} refused, {Time.TotalMicroseconds:0}/{MaxTime.TotalMicroseconds:0} µs") +
        (Users.Count == 0 ? "" : "; " + string.Join("; ", Users));
}

public static unsafe partial class Queries
{
    private const int UsageRows = 64;

    /// <summary>What the shared ray budget (64 rays and 500 microseconds of ray time a server step by default, for every mod and Kiln
    /// itself) gave in the last finished step: the totals, the limits, and each user's rays, refusals and time. Kiln's own
    /// counts: it asks the game nothing, uses no ray, and needs no voxel ray. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    /// <returns>The reading; null when no server world runs on this thread yet, or kiln.queries is not loaded or older than
    /// mod API 0.2.80.</returns>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly, TickThreadOnly]
    public static RayBudgetUsage? RayUsage()
    {
        const string api = "Queries.RayUsage";
        Services.RequireTickThread(api);
        var table = QueriesNative.Usage;
        if (table == null) return null;
        var capacity = UsageRows;
        while (true)
        {
            var uses = new QueriesNative.RayUse[capacity];
            var result = new QueriesNative.RayUsageResult { Size = (uint)sizeof(QueriesNative.RayUsageResult) };
            int rc;
            fixed (QueriesNative.RayUse* p = uses) rc = table->RayUsage(&result, p, (uint)capacity);
            switch (rc)
            {
                case QueriesNative.Ok: break;
                case QueriesNative.WrongThread: throw WrongThread(api, result.Reason);
                case var other: throw new InvalidOperationException($"{api}: kiln.queries failed ({other})");
            }
            if (result.Ok == 0) return null;
            if (result.Owners > result.Written && result.Owners <= 65536) { capacity = (int)result.Owners; continue; }
            var users = new RayBudgetUser[result.Written];
            for (var i = 0; i < users.Length; i++)
            {
                if (uses[i].Size != (uint)sizeof(QueriesNative.RayUse))
                    throw new InvalidOperationException($"{api}: kiln.queries wrote a usage row of {uses[i].Size} bytes, not {sizeof(QueriesNative.RayUse)}");
                users[i] = new RayBudgetUser(uses[i].Owner, (int)uses[i].Rays, (int)uses[i].Refused, Nanoseconds(uses[i].Nanoseconds));
            }
            return new RayBudgetUsage(result.Step, (int)result.Rays, (int)result.Refused, Nanoseconds(result.Nanoseconds),
                (int)result.MaxRays, TimeSpan.FromMicroseconds(result.MaxMicroseconds), users);
        }
    }

    private static TimeSpan Nanoseconds(ulong ns) => TimeSpan.FromTicks((long)Math.Min(ns / 100, (ulong)long.MaxValue));
}
