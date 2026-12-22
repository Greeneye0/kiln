// SPDX-License-Identifier: MIT
// A status's custom loop has to follow the buff target, including on clients that join after application.
// Each viewer plays its own copy from installed block definitions. No particle data or game handles on the wire.
using System.Globalization;

namespace Kiln;

internal static class StatusAuraStartup
{
    static StatusAuraStartup() => StatusAuras.Start();
}

internal static class StatusAuras
{
    internal const string Channel = "kiln:status-vfx";
    internal const int MaxVisible = 128, RowBytes = 4 + 16 + 8 + 24;
    internal const ulong RefreshSteps = 150;
    private const int Radius = 120; // like Vfx.PlayOn, beyond the usual 75 m cull distance
    internal readonly record struct Key(EntityId Holder, Guid Buff, long Instance);
    internal readonly record struct Entry(Key Key, WorldPosition At);
    internal sealed record Snapshot(Entry[] Entries);

    private static readonly object Gate = new();
    private static readonly Dictionary<NetPeer, Audience> Peers = [];
    private static readonly Dictionary<Key, (VfxHandle Handle, uint Session)> Playing = [];
    private static NetChannel? _channel;
    private static uint _session;
    private static Entry[] _remote = [];
    private static long _lastReceived;
    private static long _nextWarning;

    internal static Func<StatusControls.Aura, Entry, VfxHandle> Play = static (aura, entry) =>
        VfxCore.PlayLocal(aura.Id.Guid, VfxNative.On | VfxNative.Verify, entry.At, null, 1f, entry.Key.Holder,
            aura.Slot, aura.Offset, -1, aura.Parameters, verifyRadius: 10);
    internal static Func<VfxHandle, bool> Alive = Vfx.IsPlaying;
    internal static Action<VfxHandle> Stop = static handle => Vfx.Stop(handle, immediate: true);

    internal static void Start()
    {
        if (!Network.Available) return; // the host can still play from local state
        var owner = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            // Network.Channel caps the local endpoint only. A joined client can have a smaller receive limit.
            Network.SetHandshakeProperty(Channel, static () => ByteLimit().ToString(CultureInfo.InvariantCulture));
            _channel = Network.Channel(Channel, "1", required: false, maxMessageBytes: 2 + MaxVisible * RowBytes)
                .Register<Snapshot>(1, Encode, Decode, static (m, _) =>
                {
                    if (Client.IsRemote) Receive(m.Entries, Client.ClientWorldSession, Environment.TickCount64);
                }, NetDirection.ToClient);
            Network.Disconnected += static _ => Clear();
        }
        catch (Exception e)
        {
            BlocksBridge.Log(LogLevel.Warn, $"blocks: {Channel} unavailable: {e.Message}");
        }
        finally { ModContext.CurrentMod = owner; }
    }

    private static int ByteLimit() => Math.Min(Network.Config.MaxMessageBytes, _channel?.MaxMessageBytes ?? (2 + MaxVisible * RowBytes));

    internal static int Limit(int localBytes, string? peerLimit)
    {
        // A missing property gets the minimum supported receive budget.
        var peerBytes = int.TryParse(peerLimit, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 1024;
        return Math.Clamp((Math.Min(localBytes, peerBytes) - 2) / RowBytes, 0, MaxVisible);
    }

    internal static void Encode(Snapshot snapshot, NetWriter w)
    {
        if (snapshot.Entries.Length > MaxVisible) throw new ArgumentOutOfRangeException(nameof(snapshot));
        w.UInt16((ushort)snapshot.Entries.Length);
        foreach (var (key, at) in snapshot.Entries) w.Entity(key.Holder).Guid(key.Buff).Int64(key.Instance).Position(at);
    }

    internal static Snapshot Decode(ref NetReader r)
    {
        var count = r.UInt16();
        if (count > MaxVisible || r.Remaining != count * RowBytes) throw new NetFormatException("invalid status VFX snapshot length");
        var entries = new Entry[count];
        HashSet<(EntityId, Guid)> seen = [];
        for (var i = 0; i < count; i++)
        {
            var key = new Key(r.Entity(), r.Guid(), r.Int64());
            var at = r.Position3();
            if (key.Holder.IsNone || key.Buff == Guid.Empty || key.Instance <= 0 || !seen.Add((key.Holder, key.Buff))
                || !double.IsFinite(at.X) || !double.IsFinite(at.Y) || !double.IsFinite(at.Z))
                throw new NetFormatException("invalid status VFX holder or position");
            entries[i] = new Entry(key, at);
        }
        return new Snapshot(entries);
    }

    // Per connection (not peer id: a reconnect can reuse it). Movement is handled by the attachment, not a stream of positions.
    internal sealed class Audience
    {
        private Key[] _sent = [];
        private ulong _step;

        internal bool Update(Entry[] visible, ulong step, Func<Snapshot, bool> send)
        {
            if ((visible.Length == 0 || step - _step < RefreshSteps) && visible.Select(e => e.Key).SequenceEqual(_sent)) return true;
            if (!send(new Snapshot(visible))) return false;
            _step = step;
            _sent = visible.Select(e => e.Key).ToArray();
            return true;
        }
    }

    internal static Entry[] Visible(List<Entry> entries, WorldPosition? viewer, int limit = MaxVisible,
        IReadOnlyList<NetRemoteMod>? mods = null)
    {
        if (viewer is not { } at || limit <= 0) return [];
        var near = entries.Where(e => e.At.DistanceTo(at) <= Radius).ToList();
        if (mods != null && near.Count > limit)
        {
            // Prefer installed statuses when optional mods differ. An incomplete HELLO must not suppress a local definition.
            var installed = mods.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            return near.OrderByDescending(e => StatusControls.AuraOf(e.Key.Buff) is { } a && installed.Contains(a.Mod) && installed.Contains(a.VfxMod))
                .ThenBy(e => e.At.DistanceTo(at)).Take(limit).OrderBy(e => e.Key.Instance).ToArray();
        }
        if (near.Count <= limit) return near.ToArray();
        return near.OrderBy(e => e.At.DistanceTo(at)).Take(limit).OrderBy(e => e.Key.Instance).ToArray();
    }

    // This tick starts only once a looping status is defined. Both sides can have it.
    internal static void Tick(ulong step)
    {
        if (step % 6 != 0) return;
        lock (Gate)
        {
            if (Client.IsRemote)
            {
                RemoteTick(Client.ClientWorldSession, Environment.TickCount64);
                return;
            }
            if (_remote.Length != 0) Clear();
            if (!Client.IsDedicatedServer && !Client.IsHosting)
            {
                if (Playing.Count != 0 || Peers.Count != 0) Clear();
                return;
            }
            var active = StatusControls.ActiveAuras();
            if (active.Count == 0 && Playing.Count == 0 && Peers.Count == 0) return;
            List<Entry> entries = [];
            foreach (var key in active)
                if (World.Position(key.Holder) is { } at)
                    entries.Add(new Entry(key, at));
            var host = Client.IsHosting ? Client.LocalPlayer : EntityId.None;
            if (Client.IsHosting) Apply(Visible(entries, World.Position(host)), Client.ClientWorldSession);
            if (_channel is not { } ch) return;
            var peers = Network.Peers;
            foreach (var p in Peers.Keys.Where(p => !peers.Contains(p)).ToList()) Peers.Remove(p);
            var bytes = ByteLimit();
            foreach (var p in peers)
            {
                if (p.State != NetPeerState.Ready || !p.HasChannel(Channel) || (!host.IsNone && p.Player == host))
                {
                    Peers.Remove(p);
                    continue;
                }
                var limit = Limit(bytes, p.Properties.GetValueOrDefault(Channel));
                var visible = Visible(entries, World.Position(p.Player), limit, p.Mods);
                if (!Peers.TryGetValue(p, out var seen))
                {
                    if (visible.Length == 0) continue;
                    Peers[p] = seen = new Audience();
                }
                try
                {
                    if (seen.Update(visible, step, m => ch.SendTo(p, m)) && visible.Length == 0) Peers.Remove(p);
                }
                catch (Exception e) { Warn(e); }
            }
        }
    }

    internal static void Receive(Entry[] entries, uint session, long now)
    {
        lock (Gate)
        {
            _lastReceived = now;
            _remote = entries;
            Apply(entries, session);
        }
    }

    internal static void RemoteTick(uint session, long now)
    {
        lock (Gate)
        {
            if (_remote.Length == 0 && Playing.Count == 0) return;
            // Never extend a snapshot's life by retrying it. A missed final empty message must still end the loop.
            var age = now - _lastReceived;
            if (session != _session || age > 20_000) Clear();
            else if (age <= 2_000 || _remote.Length == 0) Apply(_remote, session);
        }
    }

    // Retry while the local entity and effect are registering. Never play a second live copy.
    internal static void Apply(Entry[] entries, uint session)
    {
        lock (Gate)
        {
            var keep = entries.Select(e => e.Key).ToHashSet();
            HashSet<(EntityId, Guid)>? blocked = null;
            foreach (var k in Playing.Keys.Where(k => Playing[k].Session != session || !keep.Contains(k)).ToList())
            {
                Remove(k);
                if (Playing.ContainsKey(k)) (blocked ??= []).Add((k.Holder, k.Buff));
            }
            _session = session;
            foreach (var e in entries)
            {
                try
                {
                    if (blocked?.Contains((e.Key.Holder, e.Key.Buff)) == true) continue;
                    if (Playing.TryGetValue(e.Key, out var existing) && Alive(existing.Handle)) continue;
                    Playing.Remove(e.Key);
                    if (Playing.Count >= MaxVisible) continue;
                    if (StatusControls.AuraOf(e.Key.Buff) is not { } aura) continue;
                    var handle = Play(aura, e);
                    if (!handle.IsNone) Playing[e.Key] = (handle, session);
                }
                catch (Exception error) { Warn(error); }
            }
        }
    }

    private static void Remove(Key key)
    {
        if (!Playing.TryGetValue(key, out var current)) return;
        try
        {
            Stop(current.Handle);
            Playing.Remove(key);
        }
        catch (Exception e) { Warn(e); } // retry the handle at the next update
    }

    private static void Warn(Exception e)
    {
        if (Environment.TickCount64 < _nextWarning) return;
        _nextWarning = Environment.TickCount64 + 10_000;
        BlocksBridge.Log(LogLevel.Warn, $"blocks: status VFX update failed: {e.Message}");
    }

    internal static void ForgetMissing()
    {
        lock (Gate)
        {
            _remote = _remote.Where(e => StatusControls.AuraOf(e.Key.Buff) != null).ToArray();
            foreach (var key in Playing.Keys.Where(k => StatusControls.AuraOf(k.Buff) == null).ToList()) Remove(key);
        }
    }

    internal static void Clear()
    {
        lock (Gate)
        {
            _remote = [];
            foreach (var key in Playing.Keys.ToList()) Remove(key);
            Peers.Clear();
        }
    }
}
