// SPDX-License-Identifier: MIT
// Per-template horizontal replication visibility range on the server world (since 0.2.0-dev.33.37): wrapper for kiln.world.relevance
// (native/core/abi/services/kiln_world_relevance.h; docs/kiln/services/world.md "Per-template visibility range").
// Server world only (dedicated server or hosting client); works with older and unmodified clients without changing the
// wire format. Hooks are installed lazily on the first non-zero visibility range.
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What decides a live entity's effective replication visibility range (<see cref="CreatureVisibilityRange.Source"/>).</summary>
public enum VisibilityRangeSource
{
    /// <summary>The game's default horizontal replication range (100 m).</summary>
    Normal = 0,
    /// <summary>The template's <c>farCulling</c> flag (200 m).</summary>
    FarCulling = 1,
    /// <summary>The template's <c>alwaysRelevant</c> flag (infinite: always replicated to every player).</summary>
    AlwaysRelevant = 2,
    /// <summary>A custom visibility range set via <c>creatures.visibilityRange</c> or <c>CreatureBlock.VisibilityRange</c>.</summary>
    Custom = 3,
}

/// <summary>Live effective visibility range of an entity on the server world (<see cref="World.GetEntityVisibilityRange"/>,
/// <c>CreatureRef.VisibilityRangeInfo</c>). Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
/// <param name="EffectiveMeters">Effective horizontal replication distance in metres (100, 200, custom metres, or
/// <see cref="float.PositiveInfinity"/> for <see cref="VisibilityRangeSource.AlwaysRelevant"/>), before each player's
/// adaptive send factor and ±2 m hysteresis.</param>
/// <param name="CustomMeters">Configured custom visibility range in metres (&gt; 0), or 0 when the template follows the game's rule.</param>
/// <param name="Source">Whether the effective range comes from the game's normal rule, <c>farCulling</c>, <c>alwaysRelevant</c>
/// or a custom setting.</param>
/// <param name="Template">The entity's template GUID (<see cref="Guid.Empty"/> when <paramref name="HasTemplate"/> is false).</param>
/// <param name="HasTemplate">True when the entity has a live template record.</param>
/// <param name="Hooked">True when the server's relevance hooks are installed.</param>
public sealed record CreatureVisibilityRange(float EffectiveMeters, float CustomMeters, VisibilityRangeSource Source,
    Guid Template, bool HasTemplate, bool Hooked)
{
    /// <summary>A readable description for logs and UI. Never null or empty.</summary>
    public string DisplayName => Source switch
    {
        VisibilityRangeSource.AlwaysRelevant => "always relevant",
        VisibilityRangeSource.Custom => $"{EffectiveMeters.ToString("0.#", CultureInfo.InvariantCulture)} m (custom)",
        VisibilityRangeSource.FarCulling => $"{EffectiveMeters.ToString("0.#", CultureInfo.InvariantCulture)} m (far culling)",
        _ => $"{EffectiveMeters.ToString("0.#", CultureInfo.InvariantCulture)} m (normal)",
    };

    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>Diagnostics snapshot of <c>kiln.world.relevance</c> (<see cref="World.RelevanceRangeStatus"/>). Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
/// <param name="Available">True when <c>world.relevance_range</c> resolved on this build and has not faulted.</param>
/// <param name="Hooked">True when the lazy hooks (<c>ObserverList</c>, <c>RelevanceScalar</c>, <c>RelevanceAvx2</c>) are installed.</param>
/// <param name="Faulted">True when hook installation failed or a hook faulted at run time (turning only this feature off).</param>
/// <param name="ActiveTemplates">Number of templates with an active custom visibility range (&gt; 0 m).</param>
/// <param name="ActiveEntities">Number of live server entities matched in the last observer pass.</param>
/// <param name="ScalarHits">Entities adjusted on the scalar relevance path.</param>
/// <param name="Avx2Hits">Entities adjusted on the AVX2 relevance path.</param>
/// <param name="ObserverScans">Server observer passes that refreshed the entity snapshot.</param>
/// <param name="Faults">SEH faults caught in the relevance hooks.</param>
/// <param name="Detail">Static diagnostic text (empty when available and healthy).</param>
public readonly record struct RelevanceRangeStatus(bool Available, bool Hooked, bool Faulted, int ActiveTemplates,
    int ActiveEntities, ulong ScalarHits, ulong Avx2Hits, ulong ObserverScans, ulong Faults, string Detail);

public static unsafe partial class World
{
    /// <summary>The capability row of per-template creature visibility range (<c>world.relevance_range</c>). Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public const string RelevanceRangeCapability = RelevanceNative.Capability;

    /// <summary>True when per-template visibility range works here (<c>kiln.world.relevance</c> is loaded,
    /// <c>world.relevance_range</c> resolved and has not faulted). Any thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    [AnyThread]
    public static bool RelevanceRangeAvailable => Capabilities.Is(RelevanceRangeCapability);

    /// <summary>Diagnostics snapshot of <c>kiln.world.relevance</c>; default without the table. Any thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    [AnyThread]
    public static RelevanceRangeStatus RelevanceRangeStatus
    {
        get
        {
            var t = RelevanceNative.T;
            if (t == null) return new RelevanceRangeStatus(false, false, false, 0, 0, 0, 0, 0, 0, "");
            RelevanceNative.Status s = default;
            s.Size = (uint)sizeof(RelevanceNative.Status);
            if (t->GetStatus(&s) != RelevanceNative.Ok)
                return new RelevanceRangeStatus(false, false, false, 0, 0, 0, 0, 0, 0, "");
            return new RelevanceRangeStatus(s.Available != 0, s.Hooked != 0, s.Faulted != 0, (int)s.ActiveTemplates,
                (int)s.ActiveEntities, s.ScalarHits, s.Avx2Hits, s.ObserverScans, s.Faults, s.Detail.ToString() ?? "");
        }
    }

    /// <summary>Reads the custom horizontal visibility range currently set for <paramref name="template"/> in metres, or
    /// <c>0</c> when the template follows the game's own rule (or <c>kiln.world.relevance</c> is absent). Reflects both
    /// <c>creatures.visibilityRange</c> registry layers and <c>CreatureBlock.VisibilityRange</c> layers. Any thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    /// <param name="template">The template GUID.</param>
    [AnyThread]
    public static float GetTemplateVisibilityRange(Guid template)
    {
        if (template == Guid.Empty) return 0f;
        var t = RelevanceNative.T;
        if (t == null) return 0f;
        var guid = stackalloc byte[16];
        template.TryWriteBytes(new Span<byte>(guid, 16));
        RelevanceNative.TemplateInfo info = default;
        info.Size = (uint)sizeof(RelevanceNative.TemplateInfo);
        return t->GetTemplate(guid, &info) == RelevanceNative.Ok ? info.RangeMeters : 0f;
    }

    /// <summary>Reads the live effective visibility range of <paramref name="entity"/> in the active server world, or
    /// <c>null</c> when no server world runs here or the entity does not exist. Tick thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    /// <param name="entity">The entity to inspect.</param>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException"><c>world.relevance_range</c> is off or <c>kiln.world.relevance</c> is absent.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("world.relevance_range")]
    public static CreatureVisibilityRange? GetEntityVisibilityRange(EntityId entity)
    {
        const string api = "World.GetEntityVisibilityRange";
        Services.RequireTickThread(api);
        if (entity.IsNone) return null;
        var t = RelevanceNative.T;
        if (t == null) throw ServiceCaps.Unavailable(RelevanceRangeCapability);
        RelevanceNative.EntityInfo info = default;
        info.Size = (uint)sizeof(RelevanceNative.EntityInfo);
        var rc = t->GetEntity(entity.Value, &info);
        if (rc == RelevanceNative.NotFound) return null;
        if (rc == RelevanceNative.Unavailable) throw ServiceCaps.Unavailable(RelevanceRangeCapability);
        if (rc == RelevanceNative.WrongThread)
            throw new InvalidOperationException($"{api} must be called on the tick thread (use Scheduler.Post)");
        if (rc != RelevanceNative.Ok)
            throw new InvalidOperationException($"{api}: kiln.world.relevance failed ({rc})");
        var tpl = info.HasTemplate != 0 ? new Guid(new ReadOnlySpan<byte>(info.TemplateGuid, 16)) : Guid.Empty;
        return new CreatureVisibilityRange(info.EffectiveMeters, info.CustomMeters, (VisibilityRangeSource)info.Source,
            tpl, info.HasTemplate != 0, info.Hooked != 0);
    }

    /// <summary>Internal direct/block setter for <c>CreatureBlock.VisibilityRange</c> (Kiln.Blocks). Tick thread.</summary>
    internal static void SetTemplateVisibilityRange(ulong owner, Guid template, float rangeMeters)
    {
        const string api = "World.SetTemplateVisibilityRange";
        Services.RequireTickThread(api);
        if (template == Guid.Empty) throw new ArgumentException($"{api}: template GUID is empty", nameof(template));
        if (!float.IsFinite(rangeMeters) || rangeMeters < 0f)
            throw new ArgumentOutOfRangeException(nameof(rangeMeters), rangeMeters, $"{api}: visibility range must be finite and at least 0 metres");
        var t = RelevanceNative.T;
        if (t == null || !RelevanceRangeAvailable) throw ServiceCaps.Unavailable(RelevanceRangeCapability);
        var guid = stackalloc byte[16];
        template.TryWriteBytes(new Span<byte>(guid, 16));
        switch (t->SetTemplate(owner, guid, rangeMeters))
        {
            case RelevanceNative.Ok: return;
            case RelevanceNative.InvalidArgument:
                throw new ArgumentException($"{api}: kiln.world.relevance refused {template}, {rangeMeters} m");
            case RelevanceNative.WrongThread:
                throw new InvalidOperationException($"{api} must be called on the tick thread (use Scheduler.Post)");
            case RelevanceNative.Unavailable:
                throw ServiceCaps.Unavailable(RelevanceRangeCapability);
            case var rc:
                throw new InvalidOperationException($"{api}: kiln.world.relevance failed ({rc})");
        }
    }

    /// <summary>Drops a direct/block owner's template visibility layer (safe from any thread; defers to next tick off-thread).</summary>
    internal static void ClearTemplateVisibilityRange(ulong owner, Guid template)
    {
        if (template == Guid.Empty) return;
        if (Backend.Current.IsTickThread && SliceGuard.Depth == 0) RelevanceNative.ClearTemplate(owner, template);
        else RelevanceNative.ClearLater(owner, template);
    }

    /// <summary>Drops all direct/block visibility layers held by <paramref name="owner"/>.</summary>
    internal static void ClearOwnerVisibilityRanges(ulong owner)
    {
        if (Backend.Current.IsTickThread && SliceGuard.Depth == 0) RelevanceNative.ClearOwner(owner);
        else RelevanceNative.ClearLater(owner, Guid.Empty);
    }
}

// Mirror of native/core/abi/services/kiln_world_relevance.h (kiln.world.relevance v1).
internal static unsafe class RelevanceNative
{
    public const string Service = "kiln.world.relevance";
    public const uint Version = 1;
    public const string Capability = "world.relevance_range";
    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct TemplateInfo  // 24 bytes
    {
        public uint Size, HasRegistry;
        public float RangeMeters, RegistryMeters;
        public uint OwnerLayers;
        public float OwnerMeters;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EntityInfo  // 48 bytes
    {
        public uint Size, Source;
        public float EffectiveMeters, CustomMeters;
        public uint HasTemplate, Hooked;
        public fixed byte TemplateGuid[16];
        public ulong Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status  // 72 bytes
    {
        public uint Size, Available, Hooked, Faulted, ActiveTemplates, ActiveEntities;
        public ulong ScalarHits, Avx2Hits, ObserverScans, Faults;
        public NativeStr Detail;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table  // 64 bytes
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint> Available;
        public delegate* unmanaged[Cdecl]<ulong, byte*, float, int> SetTemplate;
        public delegate* unmanaged[Cdecl]<ulong, int> ClearOwner;
        public delegate* unmanaged[Cdecl]<byte*, float, ulong, int> SetRegistry;
        public delegate* unmanaged[Cdecl]<byte*, TemplateInfo*, int> GetTemplate;
        public delegate* unmanaged[Cdecl]<uint, EntityInfo*, int> GetEntity;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    private static Table* _table;

    /// <summary>The table when it is here and complete, else null. Looked up again while it is missing.</summary>
    public static Table* T
    {
        get
        {
            if (_table != null) return _table;
            var t = Services.Get<Table>(Service, Version);
            return t != null && t->Header.Size >= (uint)sizeof(Table) ? _table = t : null;
        }
    }

    /// <summary>Tests and refreshes: look the table up again.</summary>
    internal static void Forget() => _table = null;

    private static readonly ConcurrentQueue<(ulong Owner, Guid Template)> Later = new();
    private static IDisposable? _drain;

    public static void ClearTemplate(ulong owner, Guid template)
    {
        var t = T;
        if (t == null) return;
        var guid = stackalloc byte[16];
        template.TryWriteBytes(new Span<byte>(guid, 16));
        t->SetTemplate(owner, guid, 0f);
    }

    public static void ClearOwner(ulong owner)
    {
        var t = T;
        if (t != null) t->ClearOwner(owner);
    }

    public static void ClearLater(ulong owner, Guid template)
    {
        Later.Enqueue((owner, template));
        if (Volatile.Read(ref _drain) == null)
        {
            var tick = ServiceTick.Add("kiln.world.relevance clears", static (in TickInfo _) =>
            {
                while (Later.TryDequeue(out var r))
                {
                    if (r.Template == Guid.Empty) ClearOwner(r.Owner);
                    else ClearTemplate(r.Owner, r.Template);
                }
            });
            if (Interlocked.CompareExchange(ref _drain, tick, null) != null) tick.Dispose();
        }
    }
}
