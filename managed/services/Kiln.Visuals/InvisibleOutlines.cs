// SPDX-License-Identifier: MIT
// One player, one optional channel. Only that player's client receives a colour, never a change to Hide.
using System.Reflection;
using System.Runtime.CompilerServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Kiln;

public static partial class Visuals
{
    /// <summary>While this player is invisible, show them the outline of their own pose. Alpha is strength.
    /// Call again to change the colour. Only the player's Kiln 1.0 client receives the request.
    /// The newest active request wins. Death, leaving and unloading the mod remove it. Since 1.0.</summary>
    [ServerOnly, TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetInvisibleOutline(EntityId player, Color tint) =>
        InvisibleOutlines.Change(player, tint, Assembly.GetCallingAssembly());

    /// <summary>Remove this mod's request for the player's own outline. Returns true if one was present. Since 1.0.</summary>
    [ServerOnly, TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool ClearInvisibleOutline(EntityId player) =>
        InvisibleOutlines.Change(player, null, Assembly.GetCallingAssembly());

    /// <summary>The effective colour requested by the server for this player, including its strength in alpha,
    /// or null for no request. A client only draws it while actually invisible. Since 1.0.</summary>
    [ServerOnly, TickThreadOnly]
    public static Color? InvisibleOutlineOf(EntityId player)
    {
        VisualsRuntime.RequireServerTick("Visuals.InvisibleOutlineOf");
        return InvisibleOutlines.Top(player);
    }
}

internal static class InvisibleOutlines
{
    internal const string Name = "kiln:self_outline";
    private static NetChannel? _channel;
    private static readonly object Gate = new();
    private sealed record Layer(ModContext? Owner, uint Status, Color Tint);
    private static readonly Dictionary<EntityId, List<Layer>> Rows = [];
    private static readonly Dictionary<EntityId, (NetPeer? Peer, Color Tint)> Sent = [];
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static uint _session;
    private static IDisposable? _lease;
    private static (EntityId Player, Color Tint)? _incoming;
    private static (EntityId Player, Color Tint, uint Session)? _shown;

    internal static void Open()
    {
        if (_channel != null) return;
        var channel = Network.Channel(Name, "1", required: false);
        channel.OnRaw(static (ctx, id, bytes) =>
        {
            if (ctx.Direction == NetDirection.ToServer || !ctx.Sender.IsServer || id != 1 || !Decode(bytes, out var player, out var tint)) return;
            lock (Gate) _incoming = tint.A == 0 ? null : (player, tint);
        });
        channel.Ready += static peer =>
        {
            if (peer.IsServer) return;
            var player = peer.Player;
            lock (Gate) Sent.Remove(player);
        };
        _channel = channel;
    }

    internal static bool Change(EntityId player, Color? tint, Assembly caller)
    {
        var api = tint.HasValue ? "Visuals.SetInvisibleOutline" : "Visuals.ClearInvisibleOutline";
        if (!ModContext.TryCaller(api, caller, out var mod)) return false;
        VisualsRuntime.RequireServerTick(api);
        if (mod is null) throw new InvalidOperationException($"{api} needs a mod owner");
        if (!player.IsPlayer) throw new ArgumentException("Choose a player", nameof(player));
        if (tint is { A: 0 }) throw new ArgumentException("Use a nonzero alpha or clear the outline", nameof(tint));
        VisualsRuntime.EnsureStarted();
        if (tint == null) return Set(player, mod, 0, null);
        bool watch;
        lock (Gate) watch = !Watched.Contains(mod);
        if (watch && !mod.TryRegister(() => { lock (Gate) Watched.Add(mod); }, () => End(mod), () => End(mod))) return false;
        return mod.TryRegister(() => Set(player, mod, 0, tint), () => End(mod));
    }

    private static void End(ModContext owner)
    {
        lock (Gate)
        {
            Watched.Remove(owner);
            foreach (var (player, rows) in Rows.ToArray())
            {
                rows.RemoveAll(row => ReferenceEquals(row.Owner, owner));
                if (rows.Count == 0) Rows.Remove(player);
            }
        }
    }

    internal static bool Set(EntityId player, ModContext? owner, uint status, Color? tint)
    {
        lock (Gate)
        {
            if (!Rows.TryGetValue(player, out var rows))
            {
                if (tint == null) return false;
                Rows[player] = rows = [];
            }
            bool removed = rows.RemoveAll(l => ReferenceEquals(l.Owner, owner) && l.Status == status) > 0;
            if (tint is { } value) rows.Add(new Layer(owner, status, value));
            if (rows.Count == 0) Rows.Remove(player);
            return removed || tint != null;
        }
    }

    internal static Color? Top(EntityId player)
    {
        lock (Gate) return Rows.TryGetValue(player, out var rows) ? rows[^1].Tint : null;
    }

    internal static void Purge(EntityId player)
    {
        lock (Gate) Rows.Remove(player);
    }

    internal static byte[] Encode(EntityId player, Color color)
    {
        var body = new byte[8];
        WriteUInt32LittleEndian(body, player.Value);
        WriteUInt32LittleEndian(body.AsSpan(4), color.Rgba);
        return body;
    }

    internal static bool Decode(ReadOnlySpan<byte> bytes, out EntityId player, out Color color)
    {
        player = default;
        color = default;
        if (bytes.Length != 8) return false;
        player = new EntityId(ReadUInt32LittleEndian(bytes));
        color = Color.FromRgba(ReadUInt32LittleEndian(bytes[4..]));
        return player.IsPlayer;
    }

    // Late peers and channel readiness are retried until a send succeeds. The local host uses the same
    // client-side lease and never routes a packet through the other players.
    internal static void Pump(uint session)
    {
        EntityId[] active;
        lock (Gate)
        {
            if (_session != 0 && _session != session) StopServer();
            _session = session;
            if (Rows.Count == 0 && Sent.Count == 0) return;
            active = Rows.Keys.Union(Sent.Keys).ToArray();
        }
        foreach (var player in active)
        {
            var tint = Top(player);
            if (tint != null && Players.Find(player) is { IsDead: true })
            {
                Purge(player);
                tint = null;
            }
            bool host = Client.Available && Client.IsHosting && Client.HasLocalPlayer && Client.LocalPlayer == player;
            var peer = !host && Network.Available ? Network.PeerOf(player) : null;
            lock (Gate)
                if (Sent.TryGetValue(player, out var last) && ReferenceEquals(last.Peer, peer) && last.Tint == tint) continue;
            if (!host)
            {
                if (peer is not { IsServer: false, State: NetPeerState.Ready } || peer.Player != player || !peer.HasChannel(Name))
                {
                    // Keep a pending clear until the same peer can receive it. A disconnected peer drops its lease.
                    if (peer == null || peer.Player != player) lock (Gate) Sent.Remove(player);
                    continue;
                }
                if (_channel?.SendRaw(peer, 1, Encode(player, tint ?? default)) != true) continue;
            }
            lock (Gate)
            {
                if (host) _incoming = tint is { } t ? (player, t) : null;
                if (tint is { } value) Sent[player] = (peer, value);
                else Sent.Remove(player);
            }
        }
    }

    internal static void ClientPump()
    {
        lock (Gate)
        {
            if (_incoming == null && _shown == null) return;
            if (_shown is { } old && (!Client.Available || !Client.InGame || Client.ClientWorldSession != old.Session))
                _incoming = null;
            (EntityId, Color, uint)? desired = _incoming is { } i && Client.Available && Client.InGame && Client.HasLocalPlayer &&
                Client.LocalPlayer == i.Player ? (i.Player, i.Tint, Client.ClientWorldSession) : null;
            if (_shown == desired) return;
            _lease?.Dispose();
            _lease = null;
            _shown = null;
            if (desired != null && _incoming is { } target)
            {
                _lease = LocalSilhouettes.AddServer(target.Tint);
                _shown = desired;
            }
        }
    }

    internal static void StopServer()
    {
        lock (Gate)
        {
            Rows.Clear();
            Sent.Clear();
            _session = 0;
            Disconnect();
        }
    }

    internal static void Disconnect()
    {
        lock (Gate)
        {
            _incoming = null;
            _shown = null;
            _lease?.Dispose();
            _lease = null;
        }
    }
}
