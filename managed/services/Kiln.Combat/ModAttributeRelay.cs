// SPDX-License-Identifier: MIT
// Mods' own attributes from a server to its Kiln clients (since 0.2.0-dev.32.37): the Kiln channel "kiln:attributes" v1
// (required: false: it never blocks a join; a vanilla client or an older Kiln has no channel and simply sees nothing).
// Messages:
//  - Values (1): (entity, attribute id, effective value) for players (entities 1..1023), the changes of the last steps
//    batched at most every 3rd step, and every player's values at once to a client when it is in game (its first player).
//    12 bytes a value; a batch larger than the channel's message limit goes as several messages (MessagesFor).
//  - ItemBonuses (2, since lane modattr-equip): the server's whole item bonus table (item, attribute id, value as a double: what
//    Kiln applies from equipment, ModAttributeItems), when its generation moves and to a client newly in game; as parts of one
//    generation (generation, total, first), in order, when it is larger than a message. A joined client's tooltips read this
//    copy, so they show its server's bonuses, never its own registry's (attr-gear's attack-speed lesson). At most MaxItemBonuses.
//  - ItemNames (3, review of lane modattr-equip): before each table, the names of the mod attributes it names (id, slot, format,
//    key, display name), so a client without the mod that defines one (a server-side mod) names it as the server does; the client
//    checks each id against its key. At most MaxItemNames.
// Only the server sends (NetDirection.ToClient: kiln.net drops the message type from a client, and OnValues ignores it
// anywhere but a joined client), so no client can set a value. A client keeps at most MaxRemote values.
// Mod attributes are named by their id (FNV-1a of the GUID made from "<mod>:<name>"), the same on every side, so a client
// with the same mod maps it to its own ModAttribute; a client without the mod keeps the value under the id. A hosting
// client is a peer of its own server: it reads the live values and drops its copies.
namespace Kiln;

internal static class ModAttributeRelay
{
    public const string ChannelName = "kiln:attributes";
    public const string ChannelVersion = "1";
    public const byte WireVersion = 1;
    private const ushort MsgValues = 1, MsgItemBonuses = 2, MsgItemNames = 3;
    internal const int MaxValues = 8192;
    /// <summary>The bonuses of the item table a server sends and a client keeps at most.</summary>
    internal const int MaxItemBonuses = 65536;
    /// <summary>The attribute names one item names message holds at most (every id of 256 attributes is 1024).</summary>
    internal const int MaxItemNames = 4096;
    private const int ItemHeaderBytes = 19, ItemBonusBytes = 16, NamesHeaderBytes = 3, MaxKeyBytes = 256, MaxNameBytes = 512, MaxNameChars = 128;
    /// <summary>A joined client's cache: (entity, id) pairs it keeps at most (16 players x 256 mod attributes is 4096).</summary>
    internal const int MaxRemote = 65536;
    private const int HeaderBytes = 3, ValueBytes = 12;

    internal sealed record ValuesMsg(byte Version, (uint Entity, uint Id, float Value)[] Values);
    internal sealed record ItemBonusesMsg(byte Version, ulong Generation, uint Total, uint First, (uint Item, uint Attribute, double Value)[] Bonuses);
    internal sealed record ItemNamesMsg(byte Version, (uint Id, byte Slot, byte Format, string Key, string Name)[] Names);

    private static readonly object Lock = new();
    private static readonly Dictionary<ulong, float> Queued = new();  // Lock: (entity, id) -> newest value
    private static readonly Dictionary<uint, uint> Served = new();     // server: peer id -> the player it was served with
    private static NetChannel? _channel;
    private static bool _started;
    private static ulong _sentItemsGen;  // the item table generation the server last sent to every client
    private static long _sent, _received;

    public static bool Open => _channel is not null;
    public static long Sent => Interlocked.Read(ref _sent);
    public static long Received => Interlocked.Read(ref _received);

    /// <summary>Opens the channel (Kiln's own, not the calling mod's). Idempotent; fails soft without kiln.net.</summary>
    public static void Start()
    {
        lock (Lock)
        {
            if (_started) return;
            _started = true;
            bool net;
            try
            {
                net = Network.Available;
            }
            catch (Exception)
            {
                return;
            }
            if (!net) return;
            var outer = ModContext.CurrentMod;
            using var noModFlow = ModAttribution.WithoutModFlow();
            ModContext.CurrentMod = null;
            try
            {
                _channel = Network.Channel(ChannelName, ChannelVersion, required: false)
                    .Register<ValuesMsg>(MsgValues, static (m, w) => Encode(w, m), static (ref NetReader r) => Decode(ref r),
                        static (m, ctx) => OnValues(m), NetDirection.ToClient)
                    .Register<ItemBonusesMsg>(MsgItemBonuses, static (m, w) => EncodeItems(w, m), static (ref NetReader r) => DecodeItems(ref r),
                        static (m, ctx) => OnItemBonuses(m), NetDirection.ToClient)
                    .Register<ItemNamesMsg>(MsgItemNames, static (m, w) => EncodeNames(w, m), static (ref NetReader r) => DecodeNames(ref r),
                        static (m, ctx) => OnItemNames(m), NetDirection.ToClient);
                Network.Disconnected += static _ =>
                {
                    ModAttributeRegistry.ForgetRemote();
                    ModAttributeItems.ForgetRemote();
                };
            }
            catch (Exception e)
            {
                ModAttributeLog.Warn($"relay channel {ChannelName} unavailable: {e.Message}");
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
        }
    }

    // ---- the wire ----

    internal static void Encode(NetWriter w, ValuesMsg m)
    {
        w.Byte(m.Version);
        w.UInt16((ushort)m.Values.Length);
        foreach (var (e, id, v) in m.Values) w.UInt32(e).UInt32(id).Single(v);
    }

    internal static ValuesMsg Decode(ref NetReader r)
    {
        var version = r.Byte();
        if (version != WireVersion) throw new NetFormatException($"{ChannelName}: values version {version}, this Kiln reads {WireVersion}");
        int n = r.UInt16();
        if (n > MaxValues) throw new NetFormatException($"{ChannelName}: {n} values (at most {MaxValues})");
        var values = new (uint, uint, float)[n];
        for (var i = 0; i < n; i++)
        {
            var e = r.UInt32();
            var id = r.UInt32();
            var v = r.Single();
            values[i] = (e, id, v);
        }
        return new ValuesMsg(version, values);
    }

    internal static void EncodeItems(NetWriter w, ItemBonusesMsg m)
    {
        w.Byte(m.Version);
        w.UInt64(m.Generation).UInt32(m.Total).UInt32(m.First);
        w.UInt16((ushort)m.Bonuses.Length);
        foreach (var (item, attr, v) in m.Bonuses) w.UInt32(item).UInt32(attr).Double(v);
    }

    internal static ItemBonusesMsg DecodeItems(ref NetReader r)
    {
        var version = r.Byte();
        if (version != WireVersion) throw new NetFormatException($"{ChannelName}: item bonuses version {version}, this Kiln reads {WireVersion}");
        var gen = r.UInt64();
        var total = r.UInt32();
        var first = r.UInt32();
        int n = r.UInt16();
        if (total > MaxItemBonuses || first > total || n > total - first)
            throw new NetFormatException($"{ChannelName}: item bonuses {first}+{n} of {total} (at most {MaxItemBonuses})");
        var bonuses = new (uint, uint, double)[n];
        for (var i = 0; i < n; i++)
        {
            var item = r.UInt32();
            var attr = r.UInt32();
            var v = r.Double();
            bonuses[i] = (item, attr, v);
        }
        return new ItemBonusesMsg(version, gen, total, first, bonuses);
    }

    /// <summary>The item table as messages that each fit <paramref name="maxMessageBytes"/>: one generation, parts in order.</summary>
    internal static IEnumerable<ItemBonusesMsg> ItemMessagesFor((uint, uint, double)[] bonuses, ulong generation, int maxMessageBytes)
    {
        var per = Math.Clamp((maxMessageBytes - ItemHeaderBytes) / ItemBonusBytes, 1, ushort.MaxValue);
        var total = (uint)bonuses.Length;
        if (bonuses.Length <= per)
        {
            yield return new ItemBonusesMsg(WireVersion, generation, total, 0, bonuses);
            yield break;
        }
        for (var i = 0; i < bonuses.Length; i += per)
            yield return new ItemBonusesMsg(WireVersion, generation, total, (uint)i, bonuses[i..Math.Min(bonuses.Length, i + per)]);
    }

    internal static void EncodeNames(NetWriter w, ItemNamesMsg m)
    {
        w.Byte(m.Version).UInt16((ushort)m.Names.Length);
        foreach (var (id, slot, format, key, name) in m.Names) w.UInt32(id).Byte(slot).Byte(format).String(key).String(name);
    }

    internal static ItemNamesMsg DecodeNames(ref NetReader r)
    {
        var version = r.Byte();
        if (version != WireVersion) throw new NetFormatException($"{ChannelName}: item names version {version}, this Kiln reads {WireVersion}");
        int n = r.UInt16();
        if (n > MaxItemNames) throw new NetFormatException($"{ChannelName}: {n} item names (at most {MaxItemNames})");
        var names = new (uint, byte, byte, string, string)[n];
        for (var i = 0; i < n; i++) names[i] = (r.UInt32(), r.Byte(), r.Byte(), r.String(MaxKeyBytes), r.String(MaxNameBytes));
        return new ItemNamesMsg(version, names);
    }

    /// <summary>The names of the mod attributes <paramref name="bonuses"/> name (this side's definitions), as messages that each fit
    /// <paramref name="maxMessageBytes"/>; none when the table names none this side defines.</summary>
    internal static IEnumerable<ItemNamesMsg> NameMessagesFor((uint Item, uint Attribute, double Value)[] bonuses, int maxMessageBytes)
    {
        var all = new List<(uint, byte, byte, string, string)>();
        var bytes = new List<int>();
        foreach (var id in bonuses.Select(b => b.Attribute).Distinct().Order().Take(MaxItemNames))
        {
            if (ModAttributeRegistry.ById(id) is not { } x) continue;
            var name = x.Attribute.DisplayName.Length > MaxNameChars ? x.Attribute.DisplayName[..MaxNameChars] : x.Attribute.DisplayName;
            all.Add((id, (byte)x.Slot, (byte)x.Attribute.Format, x.Attribute.Key, name));
            bytes.Add(4 + 1 + 1 + 2 + System.Text.Encoding.UTF8.GetByteCount(x.Attribute.Key) + 2 + System.Text.Encoding.UTF8.GetByteCount(name));
        }
        var start = 0;
        var size = NamesHeaderBytes;
        for (var i = 0; i < all.Count; i++)
        {
            if (i > start && size + bytes[i] > maxMessageBytes)
            {
                yield return new ItemNamesMsg(WireVersion, all.GetRange(start, i - start).ToArray());
                start = i;
                size = NamesHeaderBytes;
            }
            size += bytes[i];
        }
        if (all.Count > start) yield return new ItemNamesMsg(WireVersion, all.GetRange(start, all.Count - start).ToArray());
    }

    // ---- the server (tick thread) ----

    /// <summary>A player's changed value, sent with the next batch.</summary>
    internal static void Queue(uint entity, uint id, float value)
    {
        if (entity is 0 or > 1023 || _channel is null) return;
        lock (Lock)
            if (Queued.Count < MaxValues) Queued[ModAttributeRegistry.RemoteKey(entity, id)] = value;
    }

    /// <summary>Tick: the queued changes to every client (at most every 3rd step), and every value to clients newly in
    /// game.</summary>
    internal static void Flush(ulong step)
    {
        if (_channel is not { } ch) return;
        if (step % 25 == 7) ServeNewPeers(ch);
        if (step % 5 == 1) SendItemsIfMoved(ch);
        if (step % 3 != 0) return;
        (uint, uint, float)[] batch;
        lock (Lock)
        {
            if (Queued.Count == 0) return;
            batch = new (uint, uint, float)[Queued.Count];
            var i = 0;
            foreach (var (k, v) in Queued) batch[i++] = ((uint)(k >> 32), (uint)k, v);
            Queued.Clear();
        }
        try
        {
            foreach (var part in MessagesFor(batch, ch.MaxMessageBytes)) Interlocked.Add(ref _sent, ch.SendToAll(part));
        }
        catch (Exception e)
        {
            ModAttributeLog.Warn($"sending values failed: {e.Message}");
        }
    }

    /// <summary><paramref name="values"/> as messages that each fit <paramref name="maxMessageBytes"/> (the channel's
    /// limit: kiln.net's maxMessageBytes may be set as low as 1024).</summary>
    internal static IEnumerable<ValuesMsg> MessagesFor((uint, uint, float)[] values, int maxMessageBytes)
    {
        var per = Math.Clamp((maxMessageBytes - HeaderBytes) / ValueBytes, 1, MaxValues);
        if (values.Length <= per)
        {
            yield return new ValuesMsg(WireVersion, values);
            yield break;
        }
        for (var i = 0; i < values.Length; i += per) yield return new ValuesMsg(WireVersion, values[i..Math.Min(values.Length, i + per)]);
    }

    /// <summary>The item table to every client when its generation moved since the last send.</summary>
    private static void SendItemsIfMoved(NetChannel ch)
    {
        var gen = ModAttributeItems.Generation();
        if (gen == _sentItemsGen) return;
        var (bonuses, g) = ModAttributeItems.All();
        try
        {
            foreach (var names in NameMessagesFor(bonuses, ch.MaxMessageBytes)) Interlocked.Add(ref _sent, ch.SendToAll(names));
            foreach (var part in ItemMessagesFor(bonuses, g, ch.MaxMessageBytes)) Interlocked.Add(ref _sent, ch.SendToAll(part));
            _sentItemsGen = g;
        }
        catch (Exception e)
        {
            ModAttributeLog.Warn($"sending the item bonuses failed: {e.Message}");
        }
    }

    private static void ServeNewPeers(NetChannel ch)
    {
        IReadOnlyList<NetPeer> peers;
        try
        {
            peers = Network.Peers;
        }
        catch (Exception)
        {
            return;
        }
        if (peers.Count == 0)
        {
            lock (Lock) Served.Clear();
            return;
        }
        List<uint> due;
        lock (Lock) due = ActionSpeedRelay.Due(peers.Select(p => (p.Id, p.Player.Value, p.State == NetPeerState.Ready && p.HasChannel(ChannelName))), Served);
        if (due.Count == 0) return;
        var snapshot = Snapshot();
        var (bonuses, gen) = ModAttributeItems.All();
        if (snapshot.Length == 0 && bonuses.Length == 0) return;
        foreach (var id in due)
            if (peers.FirstOrDefault(p => p.Id == id) is { } peer)
                try
                {
                    if (snapshot.Length > 0)
                        foreach (var part in MessagesFor(snapshot, ch.MaxMessageBytes))
                            if (ch.SendTo(peer, part)) Interlocked.Increment(ref _sent);
                    if (bonuses.Length > 0)
                    {
                        foreach (var names in NameMessagesFor(bonuses, ch.MaxMessageBytes))
                            if (ch.SendTo(peer, names)) Interlocked.Increment(ref _sent);
                        foreach (var part in ItemMessagesFor(bonuses, gen, ch.MaxMessageBytes))
                            if (ch.SendTo(peer, part)) Interlocked.Increment(ref _sent);
                    }
                }
                catch (Exception e)
                {
                    ModAttributeLog.Warn($"sending values to {peer.Name} failed: {e.Message}");
                }
    }

    /// <summary>Every player's value of every replicated mod attribute that differs from its default.</summary>
    internal static (uint, uint, float)[] Snapshot()
    {
        var list = new List<(uint, uint, float)>();
        IReadOnlyList<Player> players;
        try
        {
            players = Players.All;
        }
        catch (Exception)
        {
            return [];
        }
        foreach (var a in ModAttributeRegistry.All)
        {
            if (!a.Options.Replicated) continue;
            var d = (float)ModAttributeRegistry.DefaultOf(a, ModAttributeSlot.Value);
            foreach (var p in players)
            {
                var v = (float)a.Get(p.Entity);
                if (!v.Equals(d) && list.Count < MaxValues) list.Add((p.Entity.Value, a.Id.Value, v));
            }
        }
        return list.ToArray();
    }

    // ---- the client ----

    private static void OnValues(ValuesMsg m)
    {
        Interlocked.Increment(ref _received);
        if (!ModAttributeRegistry.IsJoinedClient()) return;  // a host's own copy: it reads the live values
        ModAttributeRegistry.ApplyRemote(m.Values);
    }

    private static void OnItemBonuses(ItemBonusesMsg m)
    {
        Interlocked.Increment(ref _received);
        if (!ModAttributeRegistry.IsJoinedClient()) return;  // a host reads its own table
        ModAttributeItems.ApplyRemote(m.Generation, m.Total, m.First, m.Bonuses);
    }

    private static void OnItemNames(ItemNamesMsg m)
    {
        Interlocked.Increment(ref _received);
        if (!ModAttributeRegistry.IsJoinedClient()) return;  // a host names its own attributes
        ModAttributeItems.ApplyRemoteNames(m.Names);
    }

    /// <summary>Tests only.</summary>
    internal static void ResetForTests()
    {
        lock (Lock)
        {
            Queued.Clear();
            Served.Clear();
            _channel = null;
            _started = false;
            _sentItemsGen = 0;
        }
    }
}
