// SPDX-License-Identifier: MIT
// NetChannel.Ready (EMBER #5, 0.2.0-dev.32.1): the moment a channel starts to reach a peer. A mod that sent too early got false
// (client) or nothing (server) and had to retry until an answer came; EMBER did, for 16 to 20 s in a world it hosted.
namespace Kiln;

/// <summary>The handlers of every channel's <see cref="NetChannel.Ready"/>, with the mod that added each (gone when it unloads,
/// and with the channel when it closes).</summary>
internal static class NetChannelReady
{
    private static readonly object Gate = new();
    private static (NetChannel Channel, Action<NetPeer> Handler, ModContext? Owner)[] _items = [];

    static NetChannelReady() => NetModCalls.OnRetire(mod =>
    {
        lock (Gate) _items = _items.Where(i => !ReferenceEquals(i.Owner, mod)).ToArray();
    });

    public static void Add(NetChannel channel, Action<NetPeer>? handler)
    {
        // a late call (code of a mod that already unloaded) adds nothing: not as that mod, not as Kiln's own
        if (handler is null || channel.Closed || !NetModCalls.TryCaller("NetChannel.Ready", out var owner, code: handler)) return;
        NetModCalls.Register(owner,
            () =>
            {
                lock (Gate)
                    if (!channel.Closed) _items = [.. _items, (channel, handler, owner)];
            },
            () =>
            {
                lock (Gate) _items = _items.Where(i => !ReferenceEquals(i.Owner, owner)).ToArray();
            });
    }

    /// <summary>How many Ready handlers are held now, over every channel (tests).</summary>
    internal static int Count
    {
        get
        {
            lock (Gate) return _items.Length;
        }
    }

    public static void Remove(NetChannel channel, Action<NetPeer>? handler)
    {
        if (handler is null) return;
        lock (Gate)
        {
            var i = Array.FindLastIndex(_items, x => ReferenceEquals(x.Channel, channel) && x.Handler == handler);
            if (i >= 0) _items = _items.Where((_, k) => k != i).ToArray();
        }
    }

    /// <summary>The channel closed: its handlers go.</summary>
    public static void Closed(NetChannel channel)
    {
        lock (Gate)
        {
            _items = _items.Where(i => !ReferenceEquals(i.Channel, channel)).ToArray();
            Pending.RemoveAll(x => ReferenceEquals(x.Channel, channel));
        }
    }

    private static readonly List<(NetPeer Peer, NetChannel Channel)> Pending = new();

    /// <summary>A channel opened here reaches <paramref name="peer"/> now (the CHANNELS broadcast, a hosting game's own link):
    /// raised at the peer's side's next tick (<see cref="RaisePending"/>), not inside <see cref="Network.Channel"/>, so the mod
    /// that opens a channel can add its handler first.</summary>
    public static void Later(NetPeer peer, IReadOnlyList<NetChannel> channels)
    {
        if (channels.Count == 0) return;
        lock (Gate)
            foreach (var ch in channels) Pending.Add((peer, ch));
    }

    /// <summary>The handlers <see cref="Later"/> kept, of the client's server link (<paramref name="server"/> false, main thread) or
    /// of the server's peers (true, tick thread).</summary>
    public static void RaisePending(bool server)
    {
        List<(NetPeer Peer, NetChannel Channel)> due;
        lock (Gate)
        {
            if (Pending.Count == 0) return;
            due = Pending.Where(x => x.Peer.IsServer != server).ToList();
            if (due.Count == 0) return;
            Pending.RemoveAll(x => x.Peer.IsServer != server);
        }
        foreach (var (peer, ch) in due)
            if (peer.HasChannel(ch.Name)) Raise(peer, [ch]);
    }

    /// <summary>Each of <paramref name="channels"/> reaches <paramref name="peer"/> now: their handlers, in the order they
    /// were added. Client: main thread; server: tick thread.</summary>
    public static void Raise(NetPeer peer, IReadOnlyList<NetChannel> channels)
    {
        if (channels.Count == 0) return;
        (NetChannel Channel, Action<NetPeer> Handler, ModContext? Owner)[] items;
        lock (Gate) items = _items;
        if (items.Length == 0) return;
        foreach (var ch in channels)
            foreach (var (c, h, owner) in items)
                if (ReferenceEquals(c, ch) && !ch.Closed && peer.State == NetPeerState.Ready)
                    NetModCalls.Invoke(owner, () => h(peer), $"{ch.Name} Ready handler");
    }
}
