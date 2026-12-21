// SPDX-License-Identifier: MIT
// The read-back of Arsenals.JobHandler (since 1.0; the contract's "every do gets a get"): Arsenals.FindJobHandler(id) and
// Arsenals.JobHandlers say whose a job handler id is, never its function or user. The handlers live only in native
// kiln.creatures (rules.cpp, g_handlers): its rules_job_handler_get and rules_job_handlers rows (appended after
// control_target) answer the id and the native owner, and this file maps the owner back to the mod that registered it.
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>A job handler registered with <see cref="Arsenals.JobHandler"/> as kiln.creatures holds it now: its id and whose
/// it is, never its function or user. A snapshot: read again for a newer one. Since 1.0.</summary>
public sealed record JobHandlerInfo
{
    /// <summary>The handler id, as <see cref="Arsenals.JobHandler"/> took it and Kiln's job rules name it.</summary>
    public required uint Id { get; init; }

    /// <summary>The id of the loaded mod whose handler it is; null when no mod registered it (native code: a native plugin
    /// called kiln.creatures' <c>rules_job_handler</c> itself).</summary>
    public string? Mod { get; init; }

    /// <summary>The handler is the calling mod's (the same mod load; a mod loaded again starts without the old load's). False
    /// for another mod's, native code's, and outside mod code.</summary>
    public bool Mine { get; init; }

    private readonly string _displayName = "";

    /// <summary>Whose and which, for a player or an admin: "&lt;holder&gt;: job handler &lt;id&gt;", the holder being the
    /// mod's name (its id when the name is empty), else "Native plugin" ("Wolf Pack: job handler 17"). Never null or empty: an
    /// empty value reads "job handler &lt;id&gt;".</summary>
    public string DisplayName
    {
        get => _displayName.Length > 0 ? _displayName : $"job handler {Id}";
        init => _displayName = value ?? "";
    }

    internal static JobHandlerInfo Of(uint id, ModContext? owner, ModContext? reader) => new()
    {
        Id = id,
        Mod = owner?.Info.Id,
        Mine = reader is not null && ReferenceEquals(owner, reader),
        DisplayName = $"{(owner is not null ? NamedCodeInfo.Holder(owner) : "Native plugin")}: job handler {id}",
    };
}

/// <summary>kiln.creatures' job handler reads (since 1.0): <c>rules_job_handler_get</c> and <c>rules_job_handlers</c>,
/// appended after <c>control_target</c>.</summary>
internal static unsafe class JobHandlersNative
{
    /// <summary>KilnRuleJobHandlerInfo (16 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Info
    {
        public uint Size;
        public uint Id;
        public ulong Owner;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ControlTargetNative.Table Base;  // 0..439
        public delegate* unmanaged[Cdecl]<uint, Info*, int> Get;  // 440
        public delegate* unmanaged[Cdecl]<Info*, uint, uint*, int> List;  // 448
    }

    /// <summary>The table with the rows, or null: no kiln.creatures, or one older than 1.0 (it has no read).</summary>
    internal static Table* T
    {
        get
        {
            var t = (Table*)CreaturesNative.T;
            return t != null && ((CreaturesNative.Table*)t)->Header.Size >= (uint)sizeof(Table) && t->Get != null && t->List != null ? t : null;
        }
    }
}

/// <summary>The reads behind <see cref="Arsenals.FindJobHandler"/> and <see cref="Arsenals.JobHandlers"/>.</summary>
internal static unsafe class JobHandlerReads
{
    // A mod's native owner -> the mod, written when the mod registers a handler (Arsenals.JobHandler). Weak: it never keeps a
    // gone mod alive. Kept past the mod's unload on purpose: between its managed cleanup and the core's revoke, native still
    // holds the handler for a moment, and a mapped gone mod is skipped rather than read as native code's.
    private static readonly ConcurrentDictionary<ulong, WeakReference<ModContext>> Owners = new();

    internal static void Remember(ulong owner, ModContext mod)
    {
        if (owner == 0) return;
        foreach (var (o, weak) in Owners)  // the dead ones go (a few mods per session: a short walk)
            if (!weak.TryGetTarget(out _)) Owners.TryRemove(o, out _);
        Owners[owner] = new WeakReference<ModContext>(mod);
    }

    // false: the handler is a gone mod's (skip it); true with null: no mod's owner (native code's)
    private static bool TryMod(ulong owner, out ModContext? mod)
    {
        mod = null;
        if (!Owners.TryGetValue(owner, out var weak)) return true;
        return weak.TryGetTarget(out mod) && !mod.Gone;
    }

    internal static JobHandlerInfo? Find(uint id, ModContext? reader)
    {
        var t = JobHandlersNative.T;
        if (t == null || id == 0) return null;
        var info = new JobHandlersNative.Info { Size = (uint)sizeof(JobHandlersNative.Info) };
        if (t->Get(id, &info) != CreaturesNative.Ok || info.Id != id) return null;
        return TryMod(info.Owner, out var mod) ? JobHandlerInfo.Of(id, mod, reader) : null;
    }

    internal static IReadOnlyList<JobHandlerInfo> All(ModContext? reader)
    {
        var t = JobHandlersNative.T;
        if (t == null) return [];
        uint count = 0;
        if (t->List(null, 0, &count) != CreaturesNative.Ok) return [];
        var rows = Array.Empty<JobHandlersNative.Info>();
        for (var tries = 0; count > 0 && tries < 4; tries++)  // handlers registered between the count and the read: again
        {
            rows = new JobHandlersNative.Info[count + 8];
            rows[0].Size = (uint)sizeof(JobHandlersNative.Info);
            fixed (JobHandlersNative.Info* p = rows)
                if (t->List(p, (uint)rows.Length, &count) != CreaturesNative.Ok) return [];
            if (count <= rows.Length) break;
        }
        var list = new List<JobHandlerInfo>((int)Math.Min(count, (uint)rows.Length));
        for (var i = 0; i < count && i < rows.Length; i++)
            if (TryMod(rows[i].Owner, out var mod)) list.Add(JobHandlerInfo.Of(rows[i].Id, mod, reader));
        return list;
    }
}
