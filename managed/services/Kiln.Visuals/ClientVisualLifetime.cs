// SPDX-License-Identifier: MIT
// Only this PC's try-ons and turns follow an arbitrary client entity. The server's lists have their own lifetime.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe partial class VisualsRuntime
{
    private sealed class LocalTarget
    {
        internal bool Tried, Turned, Local, Ended, LostTrack;
        internal uint ServerGeneration;

        internal bool Gone((ReadStatus Status, uint Generation) read)
        {
            if (read.Status != ReadStatus.Ok) return read.Status == ReadStatus.Absent;
            if (read.Generation == 0) return false;
            if (ServerGeneration == 0) ServerGeneration = read.Generation;
            return ServerGeneration != read.Generation;
        }
    }

    private static readonly object TargetGate = new();
    private static readonly Dictionary<uint, LocalTarget> Targets = [];
    private static volatile bool _watchingTargets;
    private static ulong _targetOwner, _targetTrack;
    private static bool _trackRefused;

    // Reset may precede a queued redraw after a mod unload, so walk the watches even for choices already removed.
    internal static void ResetLocalVisuals(bool turns)
    {
        lock (TargetGate)
            foreach (var id in Targets.Keys) WatchLocalVisual(id, turns, active: false);
    }

    // Called with the places or bones lock held. Never enter either from inside TargetGate.
    internal static void WatchLocalVisual(uint entity, bool turns, bool active)
    {
        if (!active && !_watchingTargets) return;
        lock (TargetGate)
        {
            if (!Targets.TryGetValue(entity, out var target))
            {
                if (!active) return;
                Targets[entity] = target = new() { Local = _host.LocalPlayer.Value == entity };
                _watchingTargets = true;
                if (_host is LiveVisualsHost && Client.IsClientThread)
                {
                    StartTargetTrack();
                    if (!target.Local && _host.InGame && _host.IsHosting) target.Ended = target.Gone(ReadTarget(entity));
                }
            }
            if (turns) target.Turned = active;
            else target.Tried = active;
            if (target.Tried || target.Turned) return;
            Targets.Remove(entity);
            if (Targets.Count != 0) return;
            _watchingTargets = false;
            if (_targetTrack != 0) RemoveTargetTrack();
            _targetTrack = 0;
            _trackRefused = false;
        }
    }

    private static void StartTargetTrack()
    {
        if (_targetTrack != 0 || _trackRefused) return;
        if (_targetOwner == 0) _targetOwner = Backend.Current.OwnerCreate("kiln.visuals.targets");
        try { SubscribeTargetTrack(); }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or MissingMethodException)
        {
            _trackRefused = true;
            _host.Log(LogLevel.Warn, $"Client entity tracking unavailable, checking local visuals in world storage: {e.Message}");
        }
    }

    // Keep the optional assembly out of the JIT of WatchLocalVisual, including its idle and server paths.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RemoveTargetTrack() => ReplNetNative.Remove(_targetTrack);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SubscribeTargetTrack()
    {
        ulong handle = 0;
        var rc = (ReplNetNative.Capabilities() & ReplNetNative.CapClientTrack) == 0
            ? ReplNative.Unavailable
            : ReplNetNative.T->Track(_targetOwner, ReplNative.Receive, &OnTargetTrack, null, &handle);
        if (rc == ReplNative.Ok) _targetTrack = handle;
        else if (rc != ReplNative.WrongThread) _trackRefused = true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnTargetTrack(ReplNetNative.TrackEvent* events, uint count, void* user)
    {
        try
        {
            lock (TargetGate)
                for (var i = 0; i < count; i++) MarkBoundaryLocked(events[i].Kind, events[i].Entity);
        }
        catch (Exception e) { _host.Log(LogLevel.Warn, $"tracking local visuals failed: {e.Message}"); }
    }

    internal static void MarkVisualBoundary(byte kind, uint entity)
    {
        if (!_watchingTargets) return;
        lock (TargetGate) MarkBoundaryLocked(kind, entity);
    }

    // A create starts a generation on this peer, even when we never sampled an empty slot between two occupants.
    // A gap can have lost a destroy and a create together. No choice can safely survive it.
    private static void MarkBoundaryLocked(byte kind, uint entity)
    {
        if (kind is ReplNetNative.TrackGap or ReplNetNative.TrackPeerGone)
        {
            foreach (var target in Targets.Values) target.LostTrack = true;
        }
        else if (kind is ReplNetNative.TrackCreated or ReplNetNative.TrackDestroyed or ReplNetNative.TrackLeft
            && Targets.TryGetValue(entity, out var t)) t.Ended = true;
    }

    internal static void PumpLocalVisuals(Func<uint, (ReadStatus Status, uint Generation)>? read = null)
    {
        if (!_watchingTargets) return;
        var live = _host is LiveVisualsHost && LocalPlayerOverride is null && _host.IsClient;
        if (live && !Client.IsClientThread) return; // the host's server tick also pumps Visuals
        var local = _host.LocalPlayer;
        List<uint>? ended = null;
        lock (TargetGate)
        {
            if (Targets.Count == 0) return;
            if (live)
            {
                StartTargetTrack();
                if (_host.InGame) read = ReadTarget;
            }
            foreach (var (id, t) in Targets)
            {
                // Travel and respawn can recreate the local entity. The same confirmed local player keeps the
                // preview, unless a gap or disconnect broke the continuity of the session.
                if (t.Local && local.Value == id && !t.LostTrack)
                {
                    t.Ended = false;
                    continue;
                }
                t.Local |= local.Value == id;
                if (t.LostTrack || t.Ended || (t.Local && !local.IsNone && local.Value != id) || (read != null && t.Gone(read(id))))
                    (ended ??= []).Add(id);
            }
        }
        if (ended is null) return;
        foreach (var id in ended)
        {
            BoneRuntime.ForgetTurns(id);
            BodyPlacesClient.EndTryOn(id); // redraws the latest server list and may call mods
        }
    }

    private static (ReadStatus, uint) ReadTarget(uint id)
    {
        var entity = new EntityId(id);
        var client = WorldConcurrent.OpenForService(_targetOwner, entity, WorldKind.Client);
        // Client storage's "generation" is a parent id. Only the host's server ledger counts incarnations.
        if (client.Status == ReadStatus.Absent || !_host.IsHosting || !Capabilities.Is("world.entity_incarnation"))
            return (client.Status, 0);
        var server = WorldConcurrent.OpenForService(_targetOwner, entity);
        return (server.Status, server.IsOk ? server.Value.Generation : 0);
    }
}
