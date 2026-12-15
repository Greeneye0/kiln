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
public sealed class SurvivorSummoningEvent : CancelableEvent
{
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
}

/// <summary>The server accepted a player's placement or move. Delivered on the next tick.
/// Creation and movement are queued by the game and may still fail. See
/// <see cref="SurvivorAssignmentChangedEvent"/> for observed bed changes.</summary>
[ServerOnly]
public sealed class SurvivorSummonAcceptedEvent : KilnEvent
{
    internal SurvivorSummonAcceptedEvent(EntityId player, SurvivorId survivor, WorldPosition position)
        => (Player, Survivor, Position) = (player, survivor, position);

    /// <summary>The player who used the staff.</summary>
    public EntityId Player { get; }
    /// <summary>The survivor the server accepted.</summary>
    public SurvivorId Survivor { get; }
    /// <summary>The requested placement point in metres.</summary>
    public WorldPosition Position { get; }
}

internal static unsafe class SurvivorStaffDispatch
{
    private static int _version = -1;
    private static bool _installed;

    // Tick thread. Never give native code a pointer into a mod or a collectible assembly.
    internal static void Refresh(SurvivorsNative.Table* t)
    {
        var version = Events.Version;
        if (_version == version) return;
        var api = SurvivorsNative.StaffApi(t);
        if (api == null) return;
        var wanted = Events.HandlersOf(typeof(SurvivorSummoningEvent)).Any(s => s.Type == typeof(SurvivorSummoningEvent))
            || Events.HasSubscribers<SurvivorSummonAcceptedEvent>();
        if (_installed != wanted)
        {
            var rc = api->SetStaff(wanted ? &Receive : null);
            if (rc != SurvivorsNative.Ok) return;
            _installed = wanted;
        }
        _version = version;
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
        try
        {
            foreach (var sub in Events.HandlersOf(typeof(SurvivorSummoningEvent)))
            {
                if (sub.Type != typeof(SurvivorSummoningEvent) || !sub.Active || sub.Mod is { Alive: false } ||
                    (ev.Canceled && !sub.ReceiveCanceled) || (sub.Filter is { } filter && !filter.Passes(ev))) continue;
                var previous = ev.Canceled;
                var mod = sub.Mod;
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
                    QuestsInternals.Warn($"Summoning Staff handler {sub.Owner}/{sub.Name} threw ({count}/{Events.MaxFaults}): {ex.Message}");
                }
                finally
                {
                    Events.RecordCall(sub, Stopwatch.GetTimestamp() - start);
                }
                if (ev.Canceled == previous) continue;
                ev.CanceledBy = ev.Canceled ? sub.Owner : null;
                ev.CanceledByOwner = ev.Canceled ? mod?.Owner ?? 0 : 0;
            }
        }
        finally
        {
            ModContext.CurrentMod = outer;
            if (flow != null) ModAttribution.Restore(flow);
            SynchronizationContext.SetSynchronizationContext(sync);
        }
        return ev.Canceled ? (byte)1 : (byte)0;
    }
}
