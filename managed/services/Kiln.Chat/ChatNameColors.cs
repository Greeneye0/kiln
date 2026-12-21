// SPDX-License-Identifier: MIT
// GitHub #44 phase 5 (owner OK 12-02, lane chat-colors): players' names in colours mods pick (ranks, groups, teams). A mod
// sets a colour per player (Chat.Styles.NameColor); the server sends the table of the players connected now (account hash
// -> colour) on kiln:chatlines (message 5 NameColors) to every Kiln client whose Caps says it draws name colours, and
// kiln.ui draws those speakers' names in the game's style of the nearest colour (native/services/ui/chat_colors.h).
// Vanilla clients, other loaders and Kilns without the feature get nothing new: the chat line itself is the game's own,
// unchanged for everyone. The wire is out/chat-design/WIRE-DECISIONS.md "Phase 5".
namespace Kiln;

/// <summary>NameColors (5, server to client): the name colour table of the players connected now. u16 count (at most 256),
/// then count x {u64 account hash, u32 colour (<see cref="TextColor.Value"/>, never inherit)}, accounts non-zero and
/// unique. The whole table each time (it replaces the last one; an empty one clears it).</summary>
internal sealed record ChatNameColors(byte[] Body)
{
    internal const ushort MessageId = 5;
    internal const int MaxEntries = 256, EntryBytes = 12;

    internal static void Encode(ChatNameColors m, NetWriter w) => w.Raw(m.Body);

    // the client hands the bytes to kiln.ui unchanged, which checks every rule itself (chat_colors.h decode_names)
    internal static ChatNameColors Decode(ref NetReader r) => new(r.Rest().ToArray());

    /// <summary>The body for <paramref name="entries"/> (sorted by account here, so equal tables are equal bytes).</summary>
    /// <exception cref="ArgumentException">More than 256 entries, an account 0 or twice, an inherit or invalid colour.</exception>
    internal static byte[] Write(IEnumerable<(ulong Account, uint Color)> entries)
    {
        var list = entries.OrderBy(e => e.Account).ToList();
        if (list.Count > MaxEntries) throw new ArgumentException($"chatlines: {list.Count} name colours (at most {MaxEntries})");
        var w = new NetWriter(2 + list.Count * EntryBytes);
        w.UInt16((ushort)list.Count);
        ulong last = 0;
        foreach (var (account, color) in list)
        {
            if (account == 0 || account == last) throw new ArgumentException("chatlines: a name colour's account is 0 or listed twice");
            if (color == 0 || !TextColor.IsValid(color)) throw new ArgumentException($"chatlines: 0x{color:x8} is not a name colour");
            w.UInt64(account).UInt32(color);
            last = account;
        }
        return w.ToArray();
    }

    /// <summary>The strict reading (tests; the same rules as kiln.ui's).</summary>
    /// <exception cref="NetFormatException">The body breaks a rule.</exception>
    internal static List<(ulong Account, uint Color)> Read(ReadOnlySpan<byte> body)
    {
        var r = new NetReader(body);
        var count = r.UInt16();
        if (count > MaxEntries) throw new NetFormatException("chatlines: too many name colours");
        var list = new List<(ulong, uint)>(count);
        var seen = new HashSet<ulong>();
        for (var i = 0; i < count; i++)
        {
            var account = r.UInt64();
            var color = r.UInt32();
            if (account == 0 || !seen.Add(account)) throw new NetFormatException("chatlines: a name colour's account is 0 or listed twice");
            if (color == 0 || !TextColor.IsValid(color)) throw new NetFormatException("chatlines: a name colour is not a colour");
            list.Add((account, color));
        }
        ChatLinesCodec.End(ref r);
        return list;
    }
}

public static unsafe partial class Chat
{
    public static partial class Styles
    {
        /// <summary>Draws <paramref name="player"/>'s name in <paramref name="color"/> in the game's chat, for every player
        /// whose Kiln client draws name colours (<see cref="ChatClientFeatures.NameColor"/>): a rank, a group, a team. The
        /// name itself and the line stay the game's; vanilla clients and other loaders see the chat as before. The client
        /// draws the nearest colour the game's chat has (its named styles, about 25 colours with the extra ones; not any
        /// RGB), and keeps the game's own name colour when none is close (purple, for one). <see cref="TextColor.Inherit"/>
        /// removes the colour. It stays for that person (their Steam id, else their character) while the server runs and
        /// the calling mod is loaded; when several mods colour one player, the latest call wins. The server's
        /// <c>chat.json</c> <c>"rich": false</c> turns name colours off. Any thread. Since 0.2.0-dev.32.11.</summary>
        /// <param name="player">The player (<see cref="PlayerRef.Of"/>, or one kept from an event).</param>
        /// <param name="color">The colour; <see cref="TextColor.Inherit"/> to remove it.</param>
        /// <exception cref="ArgumentException"><paramref name="player"/> is <see cref="PlayerRef.None"/>.</exception>
        /// <example><code>Chat.Styles.NameColor(PlayerRef.Of(player.Entity), TextColor.Gold);  // an admin's name in gold</code></example>
        [AnyThread]
        public static void NameColor(PlayerRef player, TextColor color)
        {
            if (player.IsNone) throw new ArgumentException("no player", nameof(player));
            // A late call (code of a mod that already unloaded) changes nothing; Set checks again under the lock the
            // retire handler takes.
            if (!ModCalls.TryCaller("Chat.Styles.NameColor", out var mod) || !ModCalls.Watch(mod)) return;
            ChatNameColorsServer.Set(mod, player, color);
        }

        /// <summary>The colour <paramref name="player"/>'s name is drawn in (<see cref="NameColor"/>, by any mod);
        /// <see cref="TextColor.Inherit"/> when none. Any thread. Since 0.2.0-dev.32.11.</summary>
        [AnyThread]
        public static TextColor NameColorOf(PlayerRef player) => ChatNameColorsServer.Of(player);
    }
}

/// <summary>The server's name colours: who has which colour, and the table each Kiln client last got.</summary>
internal static class ChatNameColorsServer
{
    /// <summary>A person: their Steam id, else their character, else (neither known) the session entity.</summary>
    internal readonly record struct Person(ulong SteamId, Guid CharacterId, EntityRef Entity)
    {
        internal static Person Of(PlayerRef p) => p.SteamId != 0 ? new(p.SteamId, Guid.Empty, EntityRef.None)
            : p.CharacterId != Guid.Empty ? new(0, p.CharacterId, EntityRef.None) : new(0, Guid.Empty, p.Entity);

        internal bool Is(PlayerRef p, EntityId entity) => SteamId != 0 ? p.SteamId == SteamId
            : CharacterId != Guid.Empty ? p.CharacterId == CharacterId : !Entity.IsNone && p.Entity == Entity && entity == Entity.Id;
    }

    private sealed record Entry(string Mod, Person Person, TextColor Color, long Seq);

    private static readonly object Gate = new();
    private static readonly List<Entry> Entries = new();
    private static long _seq;
    private static bool _retiring;

    /// <summary>Moves on every change (the tick resends only then, or when a client or player came).</summary>
    internal static int Version { get; private set; }

    internal static void Set(ModContext? owner, PlayerRef player, TextColor color)
    {
        var person = Person.Of(player);
        lock (Gate)
        {
            // The retire handler takes this lock too: an async call racing unload cannot add state after cleanup.
            if (owner is { Gone: true }) return;
            var mod = owner?.Info.Id ?? "kiln";
            if (!_retiring)
            {
                _retiring = true;
                ModCalls.OnRetire(static m => Retire(m.Info.Id));
            }
            Entries.RemoveAll(e => e.Person.Is(player, player.Entity.Id) && string.Equals(e.Mod, mod, StringComparison.OrdinalIgnoreCase));
            if (!color.IsInherit) Entries.Add(new Entry(mod, person, color, ++_seq));
            Version++;
        }
    }

    internal static TextColor Of(PlayerRef player)
    {
        lock (Gate)
        {
            Entry? best = null;
            foreach (var e in Entries)
                if (e.Person.Is(player, player.Entity.Id) && (best is null || e.Seq > best.Seq)) best = e;
            return best?.Color ?? TextColor.Inherit;
        }
    }

    internal static void Retire(string mod)
    {
        lock (Gate)
        {
            if (Entries.RemoveAll(e => string.Equals(e.Mod, mod, StringComparison.OrdinalIgnoreCase)) > 0) Version++;
        }
    }

    internal static bool Any
    {
        get { lock (Gate) return Entries.Count > 0; }
    }

    /// <summary>The table for the players connected now (account hash, their ref, their entity): the latest colour of each
    /// listed player, at most 256, inherit left out.</summary>
    internal static List<(ulong Account, uint Color)> Table(IEnumerable<(ulong Account, PlayerRef Ref, EntityId Entity)> players)
    {
        var table = new Dictionary<ulong, uint>();
        lock (Gate)
        {
            if (Entries.Count == 0) return [];
            // An account shared by two rows cannot identify a speaker safely. Leave it uncoloured, regardless of order.
            foreach (var group in players.GroupBy(p => p.Account))
            {
                if (group.Key == 0 || group.Count() != 1) continue;
                var (account, pr, entity) = group.Single();
                Entry? best = null;
                foreach (var e in Entries)
                    if (e.Person.Is(pr, entity) && (best is null || e.Seq > best.Seq)) best = e;
                if (best is not null) table[account] = best.Color.Value;
                if (table.Count == ChatNameColors.MaxEntries) break;
            }
        }
        return table.Select(kv => (kv.Key, kv.Value)).ToList();
    }

    // ---- the tick: who gets which table (tick thread) ----
    private static readonly Dictionary<object, byte[]> Sent = new(ReferenceEqualityComparer.Instance);
    private static readonly byte[] Empty = ChatNameColors.Write([]);
    private static long _nextScan;
    private static int _lastVersion = -1;
    internal const int ScanEveryMs = 1000;

    /// <summary>One receiver of tables: a Kiln client's connection (or the hosted player's own client, in-process).</summary>
    internal readonly record struct Receiver(object Key, ulong Account, PlayerRef Ref, EntityId Entity, bool Draws,
        Func<byte[], bool> Send);

    /// <summary>The connected players and how to reach their clients (the channel; a fake in tests).</summary>
    internal static Func<IEnumerable<Receiver>> Receivers = LiveReceivers;

    /// <summary>The server's switch (chat.json "rich"); tests replace it.</summary>
    internal static Func<bool> Allowed = static () => ChatConfig.Rich ?? true;

    /// <summary>Every <see cref="ScanEveryMs"/> (or at once after a change): each client that draws name colours gets the
    /// table when it differs from the one it has (a new client, a player who came or left, a change); a client gets an
    /// empty table once when its last one is no longer right.</summary>
    internal static void Tick(long nowMs)
    {
        var version = Version;
        if (version == _lastVersion && nowMs < _nextScan) return;
        _lastVersion = version;
        _nextScan = nowMs + ScanEveryMs;
        if (Sent.Count == 0 && !Any) return;  // nobody coloured, nobody holds a table: nothing to do (the usual server)
        var receivers = Receivers().ToList();
        var body = Allowed() ? ChatNameColors.Write(Table(receivers.Select(r => (r.Account, r.Ref, r.Entity)))) : Empty;
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var r in receivers)
        {
            if (!r.Draws) continue;
            seen.Add(r.Key);
            var had = Sent.TryGetValue(r.Key, out var last);
            if (had ? last.AsSpan().SequenceEqual(body) : body.AsSpan().SequenceEqual(Empty)) continue;
            if (r.Send(body)) Sent[r.Key] = body;
        }
        foreach (var gone in Sent.Keys.Where(k => !seen.Contains(k)).ToList()) Sent.Remove(gone);
    }

    private static IEnumerable<Receiver> LiveReceivers()
    {
        var (hosting, local) = ChatLinesNetwork.LocalState();
        foreach (var p in Chat.Players)
        {
            if (p.Entity.IsNone) continue;
            PlayerRef pr;
            try
            {
                pr = PlayerRef.Of(p.Entity);
            }
            catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException)
            {
                pr = new PlayerRef(0, Guid.Empty, new EntityRef(p.Entity, 0));
            }
            var entity = p.Entity;
            var draws = (ChatLinesNetwork.FeaturesOf(entity) & ChatClientFeatures.NameColor) != 0;
            if (hosting && entity == local)
                yield return new Receiver(ChatLinesClient.Hosted, p.Account, pr, entity, draws, static b => ChatLinesClient.NameColors(b));
            else if (Network.PeerOf(entity) is { } peer)
                yield return new Receiver(peer, p.Account, pr, entity, draws, b => ChatLinesNetwork.SendNameColors(peer, b));
        }
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Entries.Clear();
            Version++;
        }
        Sent.Clear();
        _nextScan = 0;
        _lastVersion = -1;
        Receivers = LiveReceivers;
        Allowed = static () => ChatConfig.Rich ?? true;
    }
}
