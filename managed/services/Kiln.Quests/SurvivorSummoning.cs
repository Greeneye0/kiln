// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>A player's Summoning Staff is about to place, move or assign a roster survivor.
/// Call <see cref="CancelableEvent.Cancel"/> to leave the survivor and both bed records alone.</summary>
/// <remarks>Server job thread, possibly concurrently. Subscribe to this exact type. Use only the
/// copied values and thread-safe mod state. Post work that needs the tick thread to your scheduler.
/// Direct <see cref="Survivors.Summon"/> and <c>AssignBed</c> requests are separate.</remarks>
[ServerOnly]
public sealed class SurvivorSummoningEvent : CancelableEvent, IEntityEvent
{
    static SurvivorSummoningEvent() => SurvivorStaffDispatch.EnsureProducers();

    internal SurvivorSummoningEvent(EntityId player, SurvivorId survivor, EntityId bed, WorldPosition? position)
        => (Player, Survivor, Bed, Position) = (player, survivor, bed, position);

    internal override bool TickDispatchAllowed => false;
    /// <summary>The player using the tool on the server.</summary>
    public EntityId Player { get; }
    /// <summary>The roster id, including modded survivors.</summary>
    public SurvivorId Survivor { get; }
    /// <summary>The placement point in metres, or null when assigning a bed.</summary>
    public WorldPosition? Position { get; }
    /// <summary>The target bed, or <see cref="EntityId.None"/> when placing or moving.</summary>
    public EntityId Bed { get; }
    /// <summary>True when <paramref name="entity"/> is <see cref="Player"/> or the target <see cref="Bed"/>.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && (entity == Player || entity == Bed);
    /// <inheritdoc/>
    public override string ToString() => Bed.IsNone
        ? $"player {Player} summoning survivor {Survivor} at {Position}"
        : $"player {Player} assigning survivor {Survivor} to bed {Bed}";
}

/// <summary>The server accepted a player's placement or move. Delivered on the next tick.
/// Creation and movement are queued by the game and may still fail. See
/// <see cref="SurvivorAssignmentChangedEvent"/> for observed bed changes.</summary>
[ServerOnly]
public sealed class SurvivorSummonAcceptedEvent : KilnEvent, IEntityEvent
{
    static SurvivorSummonAcceptedEvent() => SurvivorStaffDispatch.EnsureProducers();

    internal SurvivorSummonAcceptedEvent(EntityId player, SurvivorId survivor, WorldPosition position)
        => (Player, Survivor, Position) = (player, survivor, position);

    /// <summary>The player who used the staff.</summary>
    public EntityId Player { get; }
    /// <summary>The survivor the server accepted.</summary>
    public SurvivorId Survivor { get; }
    /// <summary>The requested placement point in metres.</summary>
    public WorldPosition Position { get; }
    /// <summary>True when <paramref name="entity"/> is <see cref="Player"/>.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && entity == Player;
    /// <inheritdoc/>
    public override string ToString() => $"player {Player} summon accepted for survivor {Survivor} at {Position}";
}

internal static unsafe class SurvivorStaffDispatch
{
    private static readonly object RefreshLock = new();
    private static int _producers;
    private static nint _table;
    private static int _version = -1;
    private static bool _installed;

    internal static void EnsureProducers()
    {
        if (Interlocked.Exchange(ref _producers, 1) != 0) return;
        EventProducers.Register(typeof(SurvivorSummoningEvent), Survivors.SummoningCapability);
        EventProducers.Register(typeof(SurvivorSummonAcceptedEvent), Survivors.SummoningCapability);
        if (!Capabilities.Is(Survivors.SummoningCapability) && Capabilities.Get(Survivors.SummoningCapability).Reason == CapabilityReason.Unknown)
            QuestsCaps.Rows.Ensure();
        Events.SubscriptionTypeAdded += OnSubscribed;
    }

    private static void OnSubscribed(Type type)
    {
        if (type != typeof(SurvivorSummoningEvent) && type != typeof(SurvivorSummonAcceptedEvent)) return;
        if (!Backend.Current.IsTickThread || SliceGuard.Depth > 0) return;
        var t = SurvivorsNative.T;
        if (t != null) Refresh(t);
    }

    // Tick thread. Never give native code a pointer into a mod or a collectible assembly.
    internal static void Refresh(SurvivorsNative.Table* t)
    {
        var api = SurvivorsNative.StaffApi(t);
        if (api == null) return;
        lock (RefreshLock)
        {
            if (_table != (nint)api)
            {
                _table = (nint)api;
                _version = -1;
                _installed = false;
            }
            var version = Events.Version;
            if (_version == version) return;
            var wanted = Events.HandlersOf(typeof(SurvivorSummoningEvent)).Any(s => s.Type == typeof(SurvivorSummoningEvent) && s.Active)
                || Events.HasSubscribers<SurvivorSummonAcceptedEvent>();
            if (_installed != wanted)
            {
                var rc = api->SetStaff(wanted ? &Receive : null);
                if (rc != SurvivorsNative.Ok) return;
                _installed = wanted;
            }
            _version = version;
        }
    }

    internal static void ResetForTests()
    {
        lock (RefreshLock)
        {
            _table = 0;
            _version = -1;
            _installed = false;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Receive(SurvivorsNative.Staff* s, byte accepted)
    {
        try
        {
            if (s != null && accepted <= 1) return Dispatch(*s, accepted != 0, Events.Enqueue);
        }
        catch (Exception) { } // A failure in the bridge cannot escape onto the game worker or veto a summon.
        return 0;
    }

    internal static byte Dispatch(in SurvivorsNative.Staff s, bool accepted, Action<KilnEvent> post)
    {
        if (s.Size < (uint)sizeof(SurvivorsNative.Staff) || s.Player == 0 || s.NpcId == 0) return 0;
        if (s.Bed == 0 && (!double.IsFinite(s.Position.X) || !double.IsFinite(s.Position.Y) || !double.IsFinite(s.Position.Z)))
            return 0;
        var player = new EntityId(s.Player);
        var survivor = new SurvivorId(s.NpcId);
        var pos = new WorldPosition(s.Position.X, s.Position.Y, s.Position.Z);
        if (accepted)
        {
            if (s.Bed == 0 && Events.HasSubscribers<SurvivorSummonAcceptedEvent>())
                post(new SurvivorSummonAcceptedEvent(player, survivor, pos));
            return 0;
        }

        // Only exact subscriptions opt into the worker thread. A general KilnEvent listener expects the tick bus.
        var ev = new SurvivorSummoningEvent(player, survivor, new EntityId(s.Bed), s.Bed == 0 ? pos : null);
        var outer = ModContext.CurrentMod;
        var flow = ModAttribution.Outer;
        var sync = SynchronizationContext.Current;
        void RestoreOuter()
        {
            ModContext.CurrentMod = outer;
            if (flow != null) ModAttribution.Restore(flow);
            SynchronizationContext.SetSynchronizationContext(sync);
        }
        using var restricted = new LibraryExecution.Suspension();
        SliceGuard.Depth++;
        try
        {
            foreach (var sub in Events.HandlersOf(typeof(SurvivorSummoningEvent)))
            {
                if (sub.Type != typeof(SurvivorSummoningEvent) || !sub.Active) continue;
                if (sub.Filter is { } filter)
                {
                    RestoreOuter();
                    if (!filter.Passes(ev, sub)) continue;
                }
                if (ev.Canceled && !sub.ReceiveCanceled) continue;
                var mod = sub.Mod;
                if (mod is { Alive: false }) continue;
#pragma warning disable KILNX036
                using var admission = new ModLibraries.EventAdmission(mod?.Libraries);
#pragma warning restore KILNX036
                if (admission.Refused || !sub.Active) continue;
                var previous = ev.Canceled;
                ModContext.CurrentMod = mod;
                ModAttribution.Within(flow, mod);
                SynchronizationContext.SetSynchronizationContext(mod?.Scheduler.SynchronizationContext ?? sync);
                var start = Stopwatch.GetTimestamp();
                try
                {
                    sub.Invoke!(ev);
                }
                catch (Exception ex)
                {
                    ev.Canceled = previous;
                    var count = Interlocked.Increment(ref sub.Faults);
                    if (count >= Events.MaxFaults) sub.Dispose();
                    try
                    {
                        Backend.Current.Log(mod?.Owner ?? 0, LogLevel.Error,
                            $"Summoning Staff handler {sub.Owner}/{sub.Name} threw ({count}/{Events.MaxFaults}): {ex.Message}");
                    }
                    catch { } // A failing log sink cannot abort remaining handlers or attribution restore.
                }
                finally
                {
                    Events.RecordCall(sub, Stopwatch.GetTimestamp() - start);
                    RestoreOuter();
                }
                if (ev.Canceled == previous) continue;
                ev.CanceledBy = ev.Canceled ? sub.Owner : null;
                ev.CanceledByOwner = ev.Canceled ? mod?.Owner ?? 0 : 0;
            }
        }
        finally
        {
            SliceGuard.Depth--;
            RestoreOuter();
        }
        return ev.Canceled ? (byte)1 : (byte)0;
    }
}
