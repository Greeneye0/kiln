// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The local player is about to use a Quick Stack Station. Cancel to suppress the game's interaction.
/// Since 1.0.0. Subscribe to this exact type. The game can ask on a worker. Use only these copied values
/// and thread-safe state, and schedule any game work for a tick.</summary>
[ClientOnly]
public sealed class StationUsedEvent : CancelableEvent, IEntityEvent
{
    static StationUsedEvent() => StationUse.Register();
    internal StationUsedEvent(EntityId player, EntityId station, string displayName) =>
        (Player, Station, DisplayName) = (player, station, displayName);
    internal override bool TickDispatchAllowed => false;
    /// <summary>The local player.</summary>
    public EntityId Player { get; }
    /// <summary>The station the player is about to use.</summary>
    public EntityId Station { get; }
    /// <summary>The station's name for players. Never null.</summary>
    public string DisplayName { get; }
    public bool Involves(EntityId entity) => !entity.IsNone && (entity == Player || entity == Station);
}

public static unsafe partial class Items
{
    internal static StationUse.Table* StationTable
    {
        get
        {
            var t = (StationUse.Table*)T;
            return t != null && T->Header.Version >= 9 && T->Header.Size >= sizeof(StationUse.Table) &&
                t->Listen != null && t->Listening != null ? t : null;
        }
    }

    /// <summary>True while the client has a listener for <see cref="StationUsedEvent"/>. Since 1.0.0.</summary>
    public static bool StationUseListening => StationTable != null && StationTable->Listening() != 0;
}

internal static unsafe class StationUse
{
    internal const string Capability = "items.station_use";
    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        internal AreaDepositNative.Table Prefix;
        internal delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<uint, uint, byte*, byte>, int> Listen;
        internal delegate* unmanaged[Cdecl]<byte> Listening;
    }
    internal static Func<string, Action<ulong>, IDisposable> AddTick = ServiceTickAccess.Add;
    private static readonly object Gate = new();
    private static IDisposable? _watch;
    private static int _version = -1;

    internal static void Register()
    {
        EventProducers.Register(typeof(StationUsedEvent), Capability, () =>
            Items.StationTable == null ? "this Kiln has no station use table" : null);
        Events.SubscriptionTypeAdded += type =>
        {
            if (type != typeof(StationUsedEvent)) return;
            lock (Gate) _watch ??= AddTick("kiln.items station use", Refresh);
            if (Backend.Current.IsTickThread && SliceGuard.Depth == 0) Refresh(0);
        };
    }

    // The callback belongs to this service, never to a collectible mod. Drop the tick with the last listener.
    private static void Refresh(ulong step)
    {
        lock (Gate)
        {
            var version = Events.Version;
            if (_version == version) return;
            var t = Items.StationTable;
            var wanted = Events.HandlersOf(typeof(StationUsedEvent)).Any(s => s.Type == typeof(StationUsedEvent) && s.Active);
            if (t != null && (t->Listening() != 0) != wanted &&
                t->Listen(wanted ? &Receive : null) != ItemsNative.Ok) return;
            _version = version;
            if (!wanted)
            {
                _watch?.Dispose();
                _watch = null;
            }
        }
    }

    private const string Small = "Prop_Storage_Loot_Drop_Station_16x16";
    private static readonly Lazy<Dictionary<string, ItemId>> Names = new(() =>
    {
        var names = new Dictionary<string, ItemId>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, name) in ItemCatalog.ShippedDebugNames())
            if (name.Length != 0) names.TryAdd(name, new(id));
        return names;
    });

    internal static string Name(TemplateInfo? template)
    {
        // Use the any-thread display-name chain with the shipped catalog. Do not load the live registry in a job.
        static string Display(ItemId item, string debug) =>
            ItemNames.Of(item.Value, ItemCatalog.ShippedName(item.Value), debug).Name;
        if (template != null)
        {
            if (Names.Value.TryGetValue(template.Name, out var item)) return Display(item, template.Name);
            if (!string.IsNullOrWhiteSpace(template.DisplayName)) return template.DisplayName;
        }
        return Names.Value.TryGetValue(Small, out var fallback) ? Display(fallback, Small) : DisplayNames.FromDebugName(Small);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Receive(uint player, uint station, byte* guid)
    {
        try
        {
            if (player == 0 || station == 0) return 0;
            var id = guid == null ? Guid.Empty : new Guid(new ReadOnlySpan<byte>(guid, 16));
            return Dispatch(new StationUsedEvent(new(player), new(station), Name(id == Guid.Empty ? null : Spawn.Template(id))));
        }
        catch { return 0; } // no managed exception may leave the callback
    }

    // Same admission, fault and cancellation rules as the Summoning Staff. Base-class listeners run on ticks only.
    internal static byte Dispatch(StationUsedEvent ev)
    {
        var outer = ModContext.CurrentMod;
        var flow = ModAttribution.Outer;
        var sync = SynchronizationContext.Current;
        void Restore()
        {
            ModContext.CurrentMod = outer;
            if (flow != null) ModAttribution.Restore(flow);
            SynchronizationContext.SetSynchronizationContext(sync);
        }
        using var restricted = new LibraryExecution.Suspension();
        SliceGuard.Depth++;
        try
        {
            foreach (var sub in Events.HandlersOf(typeof(StationUsedEvent)))
            {
                if (sub.Type != typeof(StationUsedEvent) || !sub.Active) continue;
                if (sub.Filter is { } filter)
                {
                    Restore();
                    if (!filter.Passes(ev, sub)) continue;
                }
                if (ev.Canceled && !sub.ReceiveCanceled) continue;
                var mod = sub.Mod;
                if (mod is { Alive: false }) continue;
                using var admission = new ModLibraries.EventAdmission(mod?.Libraries);
                if (admission.Refused || !sub.Active) continue;
                var previous = ev.Canceled;
                ModContext.CurrentMod = mod;
                ModAttribution.Within(flow, mod);
                SynchronizationContext.SetSynchronizationContext(mod?.Scheduler.SynchronizationContext ?? sync);
                var start = Stopwatch.GetTimestamp();
                try { sub.Invoke!(ev); }
                catch (Exception ex)
                {
                    ev.Canceled = previous;
                    var count = Interlocked.Increment(ref sub.Faults);
                    if (count >= Events.MaxFaults) sub.Dispose();
                    try
                    {
                        Backend.Current.Log(mod?.Owner ?? 0, LogLevel.Error,
                            $"Station use handler {sub.Owner}/{sub.Name} threw ({count}/{Events.MaxFaults}): {ex.Message}");
                    }
                    catch { }
                }
                finally
                {
                    Events.RecordCall(sub, Stopwatch.GetTimestamp() - start);
                    Restore();
                }
                if (previous == ev.Canceled) continue;
                ev.CanceledBy = ev.Canceled ? sub.Owner : null;
                ev.CanceledByOwner = ev.Canceled ? mod?.Owner ?? 0 : 0;
            }
        }
        finally
        {
            SliceGuard.Depth--;
            Restore();
        }
        return ev.Canceled ? (byte)1 : (byte)0;
    }
}
