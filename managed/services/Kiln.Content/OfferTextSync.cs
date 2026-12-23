// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>The current custom offer verbs, served with content definitions and refreshed on the same channel.</summary>
internal static unsafe class OfferTextSync
{
    internal const string Property = "kiln.content.offer_texts";
    internal const string AckProperty = "kiln.content.offer_ack";
    internal const int MaxActive = 128;
    private const int MaxRetained = 4096;
    private const string DefinitionKey = "offerTexts";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Dictionary<uint, string> Known = new(); // server process; a hash cannot change its meaning
    private static readonly Dictionary<uint, (NetPeer Peer, Delivery State)> Sent = new();
    private static readonly object InboxLock = new();
    private static Snapshot _server = new(0, 0, []);
    private static Snapshot? _sentSnapshot, _joinSnapshot, _installed;
    private static bool _send = true;
    internal sealed record Receipt(NetPeer Peer, Snapshot Value, uint WorldSession)
    {
        internal Receipt? Advance(Snapshot next, uint worldSession)
        {
            if (!next.IsNewerThan(Value)) return null;
            // A later revision of the same server world belongs to the client world already bound to its epoch.
            return new Receipt(Peer, next, next.Epoch == Value.Epoch && WorldSession != 0 ? WorldSession : worldSession);
        }

        internal Receipt? ForWorld(uint session)
        {
            if (session == 0) return null;
            if (WorldSession == session) return this;
            return WorldSession == 0 ? this with { WorldSession = session } : null;
        }
    }
    private static Receipt? _received;
    private static NetPeer? _installedPeer;
    private static uint _clientSession;

    internal readonly record struct Text(uint Id, string Value);

    internal readonly record struct Delivery(Snapshot Value, long QueuedAt, bool Confirmed)
    {
        internal bool Due(Snapshot next, long now) => next.IsNewerThan(Value) ||
            (!Confirmed && now - QueuedAt >= 2000 && next.Epoch == Value.Epoch && next.Revision == Value.Revision);

        internal Delivery Confirm(Ack ack) => ack.Epoch == Value.Epoch && ack.Revision == Value.Revision
            ? this with { Confirmed = true } : this;
    }

    internal readonly record struct Ack(ulong Epoch, ulong Revision)
    {
        internal static Ack Decode(ref NetReader reader)
        {
            var reply = new Ack(reader.UInt64(), reader.UInt64());
            if (reply.Epoch == 0 || reader.Remaining != 0) throw new NetFormatException("invalid offer-text receipt");
            return reply;
        }
    }

    internal sealed record Snapshot(ulong Epoch, ulong Revision, IReadOnlyList<Text> Texts)
    {
        internal bool IsNewerThan(Snapshot? other) => other is null || Epoch > other.Epoch ||
            (Epoch == other.Epoch && Revision > other.Revision);

        internal void Encode(NetWriter writer)
        {
            writer.UInt64(Epoch).UInt64(Revision).VarUInt((ulong)Texts.Count);
            foreach (var text in Texts) writer.UInt32(text.Id).String(text.Value);
        }

        internal static Snapshot Decode(ref NetReader reader)
        {
            var epoch = reader.UInt64();
            var revision = reader.UInt64();
            var count = reader.VarUInt();
            if (epoch == 0 || count > MaxActive) throw new NetFormatException("invalid offer-text snapshot header");
            var texts = new Text[(int)count];
            try
            {
                for (var i = 0; i < texts.Length; i++) texts[i] = new Text(reader.UInt32(), Utf8.GetString(reader.Bytes(63)));
            }
            catch (DecoderFallbackException)
            {
                throw new NetFormatException("invalid UTF-8 in offer-text snapshot");
            }
            // Game transport may pad the body by up to three zero bytes.
            if (!Valid(texts) || reader.Remaining > 3 || !reader.Rest().TrimEnd((byte)0).IsEmpty)
                throw new NetFormatException("invalid offer-text snapshot entries");
            return new Snapshot(epoch, revision, texts);
        }

        internal JsonArray Entries() => new(Texts.Select(t => (JsonNode)new JsonObject
        {
            ["id"] = t.Id, ["text"] = t.Value,
        }).ToArray());
    }

    internal static uint TagId(string text)
    {
        var h = 2166136261u;
        foreach (var b in "emf.verb:"u8) h = (h ^ b) * 16777619u;
        foreach (var b in Utf8.GetBytes(text)) h = (h ^ b) * 16777619u;
        return h;
    }

    internal static bool ValidText(string text)
    {
        try { return !text.Contains('\0') && Utf8.GetByteCount(text) is >= 1 and <= 63; }
        catch (EncoderFallbackException) { return false; }
    }

    private static bool Valid(IReadOnlyList<Text> texts)
    {
        var ids = new HashSet<uint>();
        return texts.Count <= MaxActive && texts.All(t => ValidText(t.Value) && t.Id != 0 && TagId(t.Value) == t.Id && ids.Add(t.Id));
    }

    internal static string? Register(uint id, string text)
    {
        if (id == 0 || !ValidText(text) || TagId(text) != id) return "custom prompt must be 1 to 63 UTF-8 bytes and have a nonzero tag";
        if (Known.TryGetValue(id, out var existing)) return existing == text ? null : "this prompt tag already names different text";
        if (Known.Count >= MaxRetained) return "the server's lifetime limit for custom offer texts has been reached";
        Known.Add(id, text);
        return null;
    }

    internal static uint ClientWorld => Client.InGame ? Client.ClientWorldSession : 0;

    private static ulong Epoch => (ulong)Math.Max(0, Lifecycle.ServerSession);

    private static void ObserveEpoch()
    {
        var epoch = Epoch;
        if (_server.Epoch == epoch) return;
        // A change of world also publishes a tombstone if peers knew this process's previous world.
        _server = new Snapshot(epoch, _server.Revision == 0 ? 0UL : 1UL, []);
        _joinSnapshot = null;
        Sent.Clear();
    }

    internal static void Publish(IEnumerable<Text> active)
    {
        ObserveEpoch();
        var texts = active.OrderBy(t => t.Id).ToArray();
        if (!_server.Texts.SequenceEqual(texts)) _server = new Snapshot(_server.Epoch, _server.Revision + 1, texts);
    }

    // Channel readiness is raised on the relevant world's tick thread. Only new server-side routes need replay.
    internal static bool PeerReady(NetPeer peer)
    {
        if (peer.IsServer || peer.Properties.GetValueOrDefault(Property) != "1") return false;
        ObserveEpoch();
        Sent.Remove(peer.Id);
        _sentSnapshot = null;
        if (_server.Epoch == 0 || _server.Revision == 0 || ReferenceEquals(_joinSnapshot, _server)) return false;
        _joinSnapshot = _server;
        return true;
    }

    // Joins and updates too large for a single message capture a fresh definition entry. Ordinary live changes
    // leave the regular content document alone, avoiding full content reapplication every export interval.
    // Older clients already skip definition-array entries that have no `definition` object.
    internal static string WithDefinitions(string json)
    {
        if (_joinSnapshot is not { } snapshot || JsonNode.Parse(json) is not JsonObject doc) return json;
        if (doc["@definitions"] is not JsonArray definitions) doc["@definitions"] = definitions = new JsonArray();
        definitions.Add(new JsonObject
        {
            [DefinitionKey] = new JsonObject
            {
                ["epoch"] = snapshot.Epoch, ["revision"] = snapshot.Revision, ["texts"] = snapshot.Entries(),
            },
        });
        return doc.ToJsonString();
    }

    internal static Snapshot? ReadDefinitions(JsonObject doc)
    {
        if (doc["@definitions"] is not JsonArray definitions) return null;
        var section = definitions.OfType<JsonObject>().FirstOrDefault(def => def.ContainsKey(DefinitionKey))?[DefinitionKey];
        if (section is not JsonObject snapshot || snapshot["epoch"] is not JsonValue epochField ||
            !epochField.TryGetValue<ulong>(out var epoch) || epoch == 0 || snapshot["revision"] is not JsonValue revisionField ||
            !revisionField.TryGetValue<ulong>(out var revision) || snapshot["texts"] is not JsonArray list || list.Count > MaxActive) return null;
        var texts = new List<Text>(list.Count);
        foreach (var row in list)
        {
            if (row is not JsonObject entry || entry["id"] is not JsonValue idField || !idField.TryGetValue<uint>(out var id) ||
                entry["text"] is not JsonValue textField || !textField.TryGetValue<string>(out var text) || text is null) return null;
            texts.Add(new Text(id, text));
        }
        return Valid(texts) ? new Snapshot(epoch, revision, texts) : null;
    }

    private static bool CurrentLink(NetPeer sender) => ReferenceEquals(sender, Network.Server) && sender.State == NetPeerState.Ready &&
        sender.HasChannel(ContentSync.ChannelName) && sender.Properties.GetValueOrDefault(Property) == "1";

    internal static void Receive(Snapshot snapshot, NetPeer sender, uint worldSession)
    {
        lock (InboxLock)
        {
            if (!CurrentLink(sender)) return;
            var next = _received is { } received && ReferenceEquals(received.Peer, sender)
                ? received.Advance(snapshot, worldSession)
                : new Receipt(sender, snapshot, worldSession);
            if (next is not null) Volatile.Write(ref _received, next);
        }
    }

    // Receipt means the update reached this link's inbox. Native installation may still be
    // waiting on a client world. Answer duplicates too, in case the first reply was dropped.
    internal static void ReceiveLive(Snapshot snapshot, NetContext ctx)
    {
        Receive(snapshot, ctx.Sender, ClientWorld);
        if (CurrentLink(ctx.Sender) && ctx.Sender.Properties.GetValueOrDefault(AckProperty) == "1")
            ctx.Reply(new Ack(snapshot.Epoch, snapshot.Revision));
    }

    internal static void Acknowledge(Ack ack, NetContext ctx)
    {
        var peer = ctx.Sender;
        if (Sent.TryGetValue(peer.Id, out var delivery) && ReferenceEquals(delivery.Peer, peer))
            Sent[peer.Id] = (peer, delivery.State.Confirm(ack));
    }

    internal static void StopServing()
    {
        _server = new Snapshot(0, 0, []);
        _joinSnapshot = _sentSnapshot = null;
        Sent.Clear();
    }

    internal static bool SendLive(NetChannel channel, NetPeer peer, Snapshot value)
    {
        // Epoch and revision, a one- or two-byte count, then a tag and a one-byte length per text (63 bytes max).
        // Most channels fit even the largest snapshot. Only measure the strings on smaller channels.
        var count = value.Texts.Count;
        if (channel.MaxMessageBytes < 18 + count * 68)
        {
            int bytes = count < 128 ? 17 : 18;
            for (var i = 0; i < count; i++) bytes += 5 + Utf8.GetByteCount(value.Texts[i].Value);
            if (bytes > channel.MaxMessageBytes)
            {
                // ContentSync already splits, retries and acknowledges the join document. Request one
                // export for this revision, even if several peers need it or a previous send was lost.
                if (!ReferenceEquals(_joinSnapshot, value))
                {
                    _joinSnapshot = value;
                    ContentSync.RequestOfferExport();
                }
                return false;
            }
        }
        return channel.SendTo(peer, value);
    }

    internal static void Tick(NetChannel? channel, ulong step, bool server, bool hasClient, bool send, bool accept)
    {
        if (_server.Revision == 0 && Volatile.Read(ref _received) is null && _installed is null) return;
        var clientSession = hasClient ? ClientWorld : 0;
        if (_clientSession != clientSession)
        {
            _clientSession = clientSession;
            _installed = null; // the native world hook clears the active map
            _installedPeer = null;
        }
        if (server)
        {
            ObserveEpoch();
            if (_send != send)
            {
                _send = send;
                if (_server.Revision != 0) _server = _server with { Revision = _server.Revision + 1 };
            }
            if (clientSession != 0 && _installed != _server && Install(_server))
            {
                _installed = _server;
                _installedPeer = null;
            }
            if (channel is null || _server.Epoch == 0 || (_server.Revision == 0 && Sent.Count == 0) ||
                (ReferenceEquals(_sentSnapshot, _server) && step % 25 != 22)) return;
            _sentSnapshot = _server;
            var peers = Network.Peers;
            var value = send ? _server : new Snapshot(_server.Epoch, _server.Revision, []);
            var now = Environment.TickCount64;
            foreach (var peer in peers)
            {
                if (peer.State != NetPeerState.Ready || !peer.HasChannel(ContentSync.ChannelName) ||
                    peer.Properties.GetValueOrDefault(Property) != "1") continue;
                if (Sent.TryGetValue(peer.Id, out var sent) && ReferenceEquals(sent.Peer, peer) && !sent.State.Due(value, now)) continue;
                if (SendLive(channel, peer, value))
                    Sent[peer.Id] = (peer, new Delivery(value, now, peer.Properties.GetValueOrDefault(AckProperty) != "1"));
            }
            foreach (var id in Sent.Keys.Where(id => !peers.Any(p => p.Id == id)).ToArray()) Sent.Remove(id);
            return;
        }
        if (!hasClient) return;
        Receipt? remote;
        lock (InboxLock)
        {
            if (_received is { } current && !CurrentLink(current.Peer))
                Volatile.Write(ref _received, null);
            // Keep the receipt as an ordering watermark even after its world ends. A packet received before
            // the world opens can bind once; a receipt from an earlier world never installs again.
            var received = _received;
            remote = received?.ForWorld(clientSession);
            if (remote is not null && !ReferenceEquals(remote, received))
                Volatile.Write(ref _received, remote);
        }
        if (accept && remote is { } wanted && CurrentLink(wanted.Peer))
        {
            if (ReferenceEquals(_installedPeer, wanted.Peer) && _installed == wanted.Value) return;
            if (!Install(wanted.Value)) return;
            if (!CurrentLink(wanted.Peer))
            {
                Install(null);
                return;
            }
            _installedPeer = wanted.Peer;
            _installed = wanted.Value;
        }
        else if (_installed is not null && Install(null))
        {
            _installed = null;
            _installedPeer = null;
        }
    }

    internal static bool NativeAvailable
    {
        get
        {
            var table = Content.T;
            // The table slot also exists when one of the two optional client lookups failed to start.
            return ContentNative.HasOfferTexts(table) && table->ReplaceOfferTexts(default) == ContentNative.Ok;
        }
    }

    private static bool Install(Snapshot? snapshot)
    {
        var table = Content.T;
        if (!ContentNative.HasOfferTexts(table)) return false;
        using var payload = new ContentNative.Utf8(snapshot?.Entries().ToJsonString() ?? "[]");
        return table->ReplaceOfferTexts(payload.Str) == ContentNative.Ok;
    }
}
