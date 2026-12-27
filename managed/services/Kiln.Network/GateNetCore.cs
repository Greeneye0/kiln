// SPDX-License-Identifier: MIT
// The channel kiln:gate's logic (DESIGN 2.6, 2.7), apart from the transport so tests can drive it: the server's side
// (requests, the mods' decision through GateRequestEvent, outcomes back to the client, view updates of the holds in each
// peer's interest set within 4 KiB/s) and the client's (its Gate's requests out, outcomes and views in, a reset asked for
// when an update is lost). Tick thread.
namespace Kiln;

/// <summary>What the channel's logic sends (the transport: Kiln.Network's channel).</summary>
internal interface IGateNetSend
{
    bool Result(NetPeer peer, ulong ticket, uint outcome, string reason);
    bool View(NetPeer peer, string update);
    bool Request(string request);  // client -> server
    void Resync();                 // client -> server: start me over
}

// Unique is false when an explicit pet disambiguates a shared key. The mod can still accept that action.
internal sealed record GatePetTarget(Guid Pet, string Owner, ulong World, bool Unique);

/// <summary>Where things are and whose they are (Kiln.Saves sets the full one: entity positions, characters).</summary>
internal interface IGateIdentity
{
    WorldPosition? PositionOf(EntityId entity);
    IReadOnlyDictionary<EntityRef, EntityId>? HoldersOf(IReadOnlyList<EntityId> items) => null;
    (ulong A, ulong B)? CharacterWordsOf(EntityId player);  // the player's character as the Gate's key words
    string? CharacterTextOf(EntityId player);             // ... and as key text ("0110000100abcdef.<id>")
    GatePetTarget? PetOf(string key, string? args) => GateNet.PetOf?.Invoke(key, args);
    ulong SteamIdOf(EntityId player);                      // the player's Steam id (0: unknown), for reports' "client:<id>"
}

internal sealed class GateNetServer(IGateNetNative native, IGateNetSend send, Func<IGateIdentity> identity,
    Func<GateRequestEvent, GateRequestEvent> post)
{
    // owner decisions in DESIGN 2.7 and the pets-2 model: rate-limited, the sender's view of 64 m, 4 KiB/s a peer
    internal const double RequestsPerSecond = 32, RequestBurst = 64;
    // longer than the 10 s a native write waits for the game: one that was dropped is told as that, not as uncertain
    internal const long PendingTimeoutMs = 12_000, ViewEveryMs = 250, ResyncEveryMs = 1_000;
    internal const long AnswerTimeoutMs = 2 * PendingTimeoutMs; // allows the server its own timeout and time to deliver it
    private const int MaxUnsentReplies = (int)(RequestBurst + RequestsPerSecond * AnswerTimeoutMs / 1000);
    internal const double InterestRadius = 64;
    internal const int PeerBytesPerSecond = 4096, JoinSnapshotBytes = 64 * 1024;
    internal const uint KeyEntity = 1, KeyCharacter = 2, KeyItem = 3, KeyWorld = 5;  // KILN_GATE_KEY_*
    private const uint Queued = 0, Refused = 3, PendingOutcome = 5, Uncertain = 6;  // KILN_GATE_* outcomes

    private sealed class PeerState
    {
        public double Tokens = PeerBytesPerSecond, RequestTokens = RequestBurst;
        public long LastMs, LastRequestMs, LastResyncMs = long.MinValue / 2;
        public bool Reset = true, SentAny, Joined;
        public readonly Dictionary<ulong, (uint Outcome, string Reason, long Until)> UnsentReplies = [];
    }

    private readonly Dictionary<uint, PeerState> _peers = [];
    private readonly Dictionary<ulong, (NetPeer Peer, ulong ClientTicket, long Since, GatePetTarget? Pet)> _pending = [];
    private long _lastView = long.MinValue / 2;

    // Both sides run on the server tick. A disconnect or timeout drops the binding along with the reply.
    internal GatePetTarget? AcceptedPet(ulong ticket) => _pending.GetValueOrDefault(ticket).Pet;
    internal int Pending => _pending.Count;
    internal long Requests, Accepted, RefusedCount, Updates, UpdateBytes;

    private PeerState State(NetPeer p, long now)
    {
        if (!_peers.TryGetValue(p.Id, out var s)) _peers[p.Id] = s = new PeerState { LastMs = now, LastRequestMs = now };
        return s;
    }

    /// <summary>A client's request (message 1).</summary>
    internal void OnRequest(NetPeer sender, string body, long now)
    {
        Requests++;
        var s = State(sender, now);
        s.RequestTokens = Math.Min(RequestBurst, s.RequestTokens + (now - s.LastRequestMs) / 1000.0 * RequestsPerSecond);
        s.LastRequestMs = now;
        var parsed = GateNetWire.Parse(body);
        if (parsed is null) return;  // not even a ticket to answer: dropped (the peer's Dropped counter has it)
        if (s.RequestTokens < 1)
        {
            Refuse(sender, parsed.Ticket, now, "gate:rate_limit: more than 32 requests a second from this client");
            return;
        }
        s.RequestTokens -= 1;
        // a client-owned field (camera, UI: each client's own Gate) is never the server's to write: refused before any mod
        // is asked, so no mod's acceptance can make the server write it (review of G1b, from G15)
        if (native.Refusal(parsed.Ref) is { } notHere)
        {
            Refuse(sender, parsed.Ticket, now, notHere);
            return;
        }
        var ident = identity();
        var (registry, key, _) = GateRequestEvent.Split(parsed.Ref);
        var pet = registry == "petState" && key.StartsWith("pet:", StringComparison.Ordinal)
            ? ident.PetOf(key, parsed.Kind == GateRequestKind.Action ? parsed.Json : null) : null;
        var targets = !sender.Player.IsNone &&
                      (registry == "petState"
                          ? pet is { Unique: true } && ident.CharacterTextOf(sender.Player) == pet.Owner
                          : key == $"e:{sender.Player.Value}" || key.StartsWith($"e:{sender.Player.Value}.", StringComparison.Ordinal) ||
                            (ident.CharacterTextOf(sender.Player) is { } c && key == "c:" + c));
        var ev = post(new GateRequestEvent(sender, parsed.Mod, parsed.Ref, parsed.Kind, parsed.Op, parsed.Value, parsed.Json, parsed.Source, targets));
        if (ev.Refusal is { } veto)
        {
            Refuse(sender, parsed.Ticket, now, veto);
            return;
        }
        if (ev.Acceptor is not { } mod)
        {
            Refuse(sender, parsed.Ticket, now, "gate:server_owned: no server mod accepted the request (GateRequestEvent)");
            return;
        }
        var steam = sender.Player.IsNone ? 0 : ident.SteamIdOf(sender.Player);
        var who = steam != 0 ? steam.ToString() : sender.AccountId != 0 ? $"account {sender.AccountId}" : sender.Name;
        var source = $"client:{who} via {mod.Info.Id}";
        if (!native.Accept(mod.Owner, body, source, out var ticket, out var why))
        {
            Refuse(sender, parsed.Ticket, now, why.Length > 0 ? why : "gate:refused");
            return;
        }
        Accepted++;
        _pending[ticket] = (sender, parsed.Ticket, now, pet);
    }

    private void Refuse(NetPeer peer, ulong ticket, long now, string reason)
    {
        RefusedCount++;
        Reply(peer, ticket, now, Refused, reason.Length > 159 ? reason[..159] : reason);
    }

    private void Reply(NetPeer peer, ulong ticket, long now, uint outcome, string reason)
    {
        if (send.Result(peer, ticket, outcome, reason)) return;
        var unsent = State(peer, now).UnsentReplies;
        // Keep the original outcome independently of the native result history. Bound failed replies per peer,
        // including refusals issued after its request burst is exhausted.
        if (unsent.Count < MaxUnsentReplies) unsent.TryAdd(ticket, (outcome, reason, now + AnswerTimeoutMs));
    }

    /// <summary>The client lost an update (message 4): it is started over at the next pass, at most once a second.</summary>
    internal void OnResync(NetPeer peer, long now)
    {
        var s = State(peer, now);
        if (now - s.LastResyncMs < ResyncEveryMs) return;
        s.LastResyncMs = now;
        s.Reset = true;
    }

    internal void Left(NetPeer peer)
    {
        _peers.Remove(peer.Id);
        native.ViewForget(peer.Id);
        foreach (var t in _pending.Where(p => p.Value.Peer.Id == peer.Id).Select(p => p.Key).ToList()) _pending.Remove(t);
    }

    /// <summary>One step: outcomes of accepted requests, and (every 250 ms) the peers' view updates.</summary>
    internal void Pass(IReadOnlyList<NetPeer> peers, long now)
    {
        foreach (var (ticket, (peer, clientTicket, since, _)) in _pending.ToList())
        {
            if (!native.Result(ticket, out var outcome, out var reason)) outcome = PendingOutcome;
            if (outcome is Queued or PendingOutcome)
            {
                if (now - since < PendingTimeoutMs) continue;
                (outcome, reason) = (Uncertain, $"gate:uncertain: the server's Gate gave no outcome within {PendingTimeoutMs / 1000} s");
            }
            _pending.Remove(ticket);
            Reply(peer, clientTicket, now, outcome, reason);
        }
        if (now - _lastView < ViewEveryMs) return;
        _lastView = now;
        if (peers.Count == 0) return;
        var keys = native.ViewKeys(out _);
        var ident = identity();
        List<EntityId>? items = null;
        foreach (var key in keys)
            if (key.Kind == KeyItem && key.A is > 0 and <= uint.MaxValue)
                (items ??= []).Add(new EntityId((uint)key.A));
        var holders = items is null ? null : ident.HoldersOf(items);
        foreach (var peer in peers)
        {
            var s = State(peer, now);
            foreach (var (ticket, reply) in s.UnsentReplies)
                if (now >= reply.Until || send.Result(peer, ticket, reply.Outcome, reply.Reason)) s.UnsentReplies.Remove(ticket);
            s.Tokens = Math.Min(PeerBytesPerSecond, s.Tokens + (now - s.LastMs) / 1000.0 * PeerBytesPerSecond);
            s.LastMs = now;
            if (keys.Count == 0 && !s.SentAny) continue;  // no mod holds anything: nothing to send, nothing to build
            // the one join snapshot is free (DESIGN 2.7); a start-over the client asks for later is paid out of its 4 KiB/s
            // like the deltas (review of G1b: a client asking every second got 64 KiB/s): it waits until the peer's budget
            // is out of debt, and its bytes put it back in debt
            var paid = !s.Reset || s.Joined;
            if (s.Reset && s.Joined && s.Tokens < 0) continue;
            var budget = s.Reset ? JoinSnapshotBytes : (int)s.Tokens;
            if (budget < 256) continue;  // over its 4 KiB/s: the newest state goes at a later pass
            var interest = Interest(peer, keys, ident, holders);
            var update = native.ViewNext(peer.Id, interest, budget, s.Reset);
            if (update is null) continue;
            if (!send.View(peer, update))
            {
                // ViewNext advanced its native baseline. Rebuild from current interest on the next pass.
                s.Reset = true;
                continue;
            }
            Updates++;
            UpdateBytes += update.Length;
            if (paid) s.Tokens -= update.Length;
            if (s.Reset) s.Joined = true;
            s.Reset = false;
            s.SentAny = true;
        }
    }

    /// <summary>The keys a peer sees (DESIGN 2.7): its own player and character, the world, and entities within 64 m of its
    /// player. Item keys follow their current holder and stamp.</summary>
    internal static List<(uint Kind, ulong A, ulong B)> Interest(NetPeer peer, IReadOnlyList<(uint Kind, ulong A, ulong B)> keys, IGateIdentity ident,
        IReadOnlyDictionary<EntityRef, EntityId>? holders)
    {
        var list = new List<(uint, ulong, ulong)>();
        var me = peer.Player;
        var at = me.IsNone ? null : ident.PositionOf(me);
        var mine = me.IsNone ? null : ident.CharacterWordsOf(me);
        foreach (var k in keys)
        {
            var take = k.Kind switch
            {
                KeyWorld => true,
                KeyItem => !me.IsNone && k.A <= uint.MaxValue && holders is not null &&
                    holders.TryGetValue(new EntityRef(new EntityId((uint)k.A), k.B), out var holder) && holder == me,
                KeyCharacter => mine is { } c && c.A == k.A && c.B == k.B,
                KeyEntity when !me.IsNone && k.A == me.Value => true,
                KeyEntity when at is { } p && ident.PositionOf(new EntityId((uint)k.A)) is { } q =>
                    (p.X - q.X) * (p.X - q.X) + (p.Y - q.Y) * (p.Y - q.Y) + (p.Z - q.Z) * (p.Z - q.Z) <= InterestRadius * InterestRadius,
                _ => false,
            };
            if (take) list.Add(k);
        }
        return list;
    }
}

internal sealed class GateNetClient(IGateNetNative native, IGateNetSend send)
{
    private const uint Refused = 3, Uncertain = 6;
    private readonly Dictionary<ulong, long> _awaiting = [];
    private long _nextExpiry = long.MaxValue;
    private bool _open;
    private long _lastResync = long.MinValue / 2;

    internal bool Open => _open;

    /// <summary>One step: the channel follows the connection, and the Gate's requests go out.</summary>
    internal void Pass(bool serverHasChannel, long now)
    {
        if (serverHasChannel != _open)
        {
            _open = serverHasChannel;
            native.ClientChannel(_open);
            if (!_open) ClearConnection();
        }
        if (!_open) return;
        if (now >= _nextExpiry)
        {
            _nextExpiry = long.MaxValue;
            foreach (var (ticket, until) in _awaiting)
            {
                if (until > now) _nextExpiry = Math.Min(_nextExpiry, until);
                else
                {
                    _awaiting.Remove(ticket);
                    native.RequestResult(ticket, Uncertain, "gate:uncertain: the server did not answer the request in time");
                }
            }
        }
        foreach (var (ticket, body) in native.TakeRequests())
        {
            if (!send.Request(body))
            {
                native.RequestResult(ticket, Refused, "gate:send_failed: the request could not be sent");
                continue;
            }
            var until = now + GateNetServer.AnswerTimeoutMs;
            _awaiting[ticket] = until;
            _nextExpiry = Math.Min(_nextExpiry, until);
        }
    }

    internal void Disconnected()
    {
        if (!_open) return;
        _open = false;
        native.ClientChannel(false);  // what was not sent is refused gate:no_channel
        ClearConnection();
    }

    private void ClearConnection()
    {
        _awaiting.Clear();
        _nextExpiry = long.MaxValue;
        native.ViewClear();
    }

    internal void OnResult(ulong ticket, uint outcome, string reason)
    {
        if (outcome is 0 or 5 or > 6 || !_awaiting.Remove(ticket)) return;
        native.RequestResult(ticket, outcome, reason);
    }

    internal void OnView(string update, long now)
    {
        if (native.ViewApply(update, out _)) return;
        if (now - _lastResync < GateNetServer.ResyncEveryMs) return;  // one ask a second
        _lastResync = now;
        send.Resync();
    }

    internal static uint RefusedOutcome => Refused;
}
