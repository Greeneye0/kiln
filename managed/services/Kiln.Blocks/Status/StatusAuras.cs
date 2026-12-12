// SPDX-License-Identifier: MIT
// A status's custom loop has to follow the buff target, including on clients that join after application.
// Each viewer plays its own copy from installed block definitions. No particle data or game handles on the wire.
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
    private static readonly Dictionary<Key, VfxHandle> Playing = [];
    private static NetChannel? _channel;
    private static uint _session;
    private static long _lastReceived;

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
            _channel = Network.Channel(Channel, "1", required: false, maxMessageBytes: 2 + MaxVisible * RowBytes)
                .Register<Snapshot>(1, Encode, Decode, static (m, _) =>
                {
                    if (Client.IsRemote) Apply(m.Entries, Client.ClientWorldSession);
                }, NetDirection.ToClient);
            Network.Disconnected += static _ => Clear();
        }
        catch (Exception e)
        {
            BlocksBridge.Log(LogLevel.Warn, $"blocks: {Channel} unavailable: {e.Message}");
        }
        finally { ModContext.CurrentMod = owner; }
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
        for (var i = 0; i < count; i++)
        {
            var key = new Key(r.Entity(), r.Guid(), r.Int64());
            var at = r.Position3();
            if (key.Holder.IsNone || key.Buff == Guid.Empty || !double.IsFinite(at.X) || !double.IsFinite(at.Y) || !double.IsFinite(at.Z))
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

    internal static Entry[] Visible(List<Entry> entries, WorldPosition? viewer, int limit = MaxVisible)
    {
        if (viewer is not { } at) return [];
        var near = entries.Where(e => e.At.DistanceTo(at) <= Radius).ToList();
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
                // A missed last (empty) snapshot cannot leave a loop on the client indefinitely.
                if (Playing.Count > 0 && (_session != Client.ClientWorldSession || Environment.TickCount64 - _lastReceived > 20_000)) Clear();
                return;
            }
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
            var limit = Math.Clamp((ch.MaxMessageBytes - 2) / RowBytes, 0, MaxVisible);
            foreach (var p in peers)
            {
                if (p.State != NetPeerState.Ready || !p.HasChannel(Channel) || (!host.IsNone && p.Player == host))
                {
                    Peers.Remove(p);
                    continue;
                }
                var visible = Visible(entries, World.Position(p.Player), limit);
                if (!Peers.TryGetValue(p, out var seen))
                {
                    if (visible.Length == 0) continue;
                    Peers[p] = seen = new Audience();
                }
                if (seen.Update(visible, step, m => ch.SendTo(p, m)) && visible.Length == 0) Peers.Remove(p);
            }
        }
    }

    // A missing slot, a late entity or a VFX still registering can retry on the next snapshot. Never create a second live copy.
    internal static void Apply(Entry[] entries, uint session)
    {
        lock (Gate)
        {
            _lastReceived = Environment.TickCount64;
            var keep = entries.Select(e => e.Key).ToHashSet();
            foreach (var k in Playing.Keys.Where(k => session != _session || !keep.Contains(k)).ToList()) Remove(k);
            _session = session;
            foreach (var e in entries)
            {
                if (Playing.TryGetValue(e.Key, out var existing) && Alive(existing)) continue;
                Playing.Remove(e.Key);
                if (StatusControls.AuraOf(e.Key.Buff) is not { } aura) continue;
                var handle = Play(aura, e);
                if (!handle.IsNone) Playing[e.Key] = handle;
            }
        }
    }

    private static void Remove(Key key)
    {
        if (Playing.Remove(key, out var handle)) Stop(handle);
    }

    internal static void ForgetMissing()
    {
        lock (Gate)
            foreach (var key in Playing.Keys.Where(k => StatusControls.AuraOf(k.Buff) == null).ToList()) Remove(key);
    }

    internal static void Clear()
    {
        lock (Gate)
        {
            foreach (var key in Playing.Keys.ToList()) Remove(key);
            Peers.Clear();
        }
    }
}
