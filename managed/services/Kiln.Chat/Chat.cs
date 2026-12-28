// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>Rights of the user group a player joined with (the password in <c>enshrouded_server.json</c>).</summary>
[Flags]
public enum ChatPermissions : uint
{
    /// <summary>No rights.</summary>
    None = 0,
    /// <summary>May kick and ban players (the game's CanKickBan right).</summary>
    KickBan = 1 << 0,
    /// <summary>May access inventories (the game's CanAccessInventories right).</summary>
    AccessInventories = 1 << 1,
    /// <summary>May edit bases (the game's CanEditBase right).</summary>
    EditBase = 1 << 2,
    /// <summary>May edit the world (the game's CanEditWorld right).</summary>
    EditWorld = 1 << 3,
    /// <summary>May extend bases (the game's CanExtendBase right).</summary>
    ExtendBase = 1 << 4,
    /// <summary>Receives experience (the game's CanReceiveEXP right).</summary>
    ReceiveExp = 1 << 5,
}

/// <summary>A connected player as the chat sees them.</summary>
/// <param name="Entity">Player entity; <see cref="EntityId.None"/> while not spawned.</param>
/// <param name="Name">The platform name the chat shows as speaker.</param>
/// <param name="Connection">The game's connection handle (chat lines carry it).</param>
/// <param name="Reader">The player's chat reader slot.</param>
/// <param name="Account">The game's account id hash.</param>
/// <param name="Permissions">User-group rights.</param>
public sealed record ChatPlayer(EntityId Entity, string Name, uint Connection, uint Reader, ulong Account,
    ChatPermissions Permissions)
{
    /// <summary>The user group may kick and ban (Kiln's default meaning of "admin").</summary>
    public bool CanKickBan => (Permissions & ChatPermissions.KickBan) != 0;

    /// <summary>This chat player as a <see cref="PlayerRef"/>: the person in game with <see cref="Entity"/> now
    /// (<see cref="PlayerRef.Of"/>). <see cref="PlayerRef.None"/> while the player is still loading (no entity) and
    /// when nobody is in game there any more. Tick thread. Since 0.2.0-dev.27.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="player"/> is null.</exception>
    /// <exception cref="KilnUnavailableException">No service supplies players (<c>identity.players</c>).</exception>
    [TickThreadOnly]
    public static explicit operator PlayerRef(ChatPlayer player)
    {
        ArgumentNullException.ThrowIfNull(player);
        return player.Entity.IsNone ? PlayerRef.None : PlayerRef.Of(player.Entity);
    }
}

/// <summary>A line a player typed. Raised on the tick thread before anyone sees it.</summary>
public sealed class ChatMessage
{
    internal ChatMessage(ulong id, ChatPlayer? player, uint connection, string text, bool isCommand)
    {
        Id = id;
        Player = player;
        Connection = connection;
        Text = text;
        IsCommand = isCommand;
    }

    /// <summary>Running number since the server started.</summary>
    public ulong Id { get; }

    /// <summary>The sender, or null when their connection record was not found.</summary>
    public ChatPlayer? Player { get; }

    /// <summary>The sender's player entity; <see cref="EntityId.None"/> when the sender is not known.</summary>
    public EntityId Sender => Player?.Entity ?? EntityId.None;
    /// <summary>The sender's platform name; empty when the sender is not known.</summary>
    public string SenderName => Player?.Name ?? "";

    /// <summary>The sender's connection handle.</summary>
    public uint Connection { get; }

    /// <summary>The text as typed (UTF-8 from the client).</summary>
    public string Text { get; }

    /// <summary>The text starts with <see cref="Commands.Prefix"/>: after the handlers it goes to the command
    /// registry (and is not broadcast) unless a handler cancels it. A line naming no Kiln command goes on to the game
    /// untouched (<see cref="Commands.UnknownCommands"/>).</summary>
    public bool IsCommand { get; }

    /// <summary>Set to true to drop the line: nobody sees it, not even the sender, and no command runs.</summary>
    public bool Cancel { get; set; }

    /// <summary>The line as <c>#id sender: text</c>, for logs.</summary>
    public override string ToString() => $"#{Id} {SenderName}: {Text}";
}

/// <summary>Handles a line a player typed (see <see cref="Chat.Received"/>). Set <see cref="ChatMessage.Cancel"/> to drop it.</summary>
/// <param name="message">The line.</param>
public delegate void ChatMessageHandler(ChatMessage message);

/// <summary>Counters of the native service.</summary>
/// <param name="ReceiveHooked">Players' lines can be observed and consumed.</param>
/// <param name="SendReady">The game server and its chat system have been seen, so server lines can be sent.</param>
/// <param name="Players">Connected players (records with a connection).</param>
/// <param name="Subscribers">Subscribers to players' lines.</param>
/// <param name="Received">Lines typed by players that were received.</param>
/// <param name="Consumed">Of those, lines a subscriber consumed.</param>
/// <param name="Sent">Server lines added, one per recipient.</param>
/// <param name="InboxCount">Lines held in the chat system's inbox right now.</param>
public readonly record struct ChatStatus(bool ReceiveHooked, bool SendReady, int Players, int Subscribers,
    ulong Received, ulong Consumed, ulong Sent, ulong InboxCount);

/// <summary>How a server line looks in players' chat.</summary>
public enum ServerLineStyle
{
    /// <summary>A notice: the text alone, as the game's "Player X joined." lines.</summary>
    Notice = 0,
    /// <summary>A line spoken by the recipient, sent to them alone: "&lt;their name&gt;: [Server] text".</summary>
    Spoken = 1,
}

/// <summary>The newest line in the server's chat inbox (diagnostics).</summary>
/// <param name="Type">The game's type number of the line.</param>
/// <param name="Connection">The speaker's connection handle.</param>
/// <param name="Account">The speaker's account id hash.</param>
/// <param name="ReaderMask">Bit r set: reader r will not be sent this line (done with it, or it was not addressed to that reader).</param>
/// <param name="Text">The line's text.</param>
public readonly record struct ChatLine(uint Type, uint Connection, ulong Account, uint ReaderMask, string Text)
{
    /// <summary>The line's tag2: a Kiln rich line's id (<c>0x80000000 | n</c>, the reader got its pieces on
    /// <c>kiln:chatlines</c>), 0 for any other line, and 0 when this game build's sigdb does not say where the inbox keeps it
    /// (or an older kiln-chat.dll). Since 0.2.0-dev.32.11.</summary>
    public uint Tag2 { get; init; }
}

/// <summary>
/// The server's text chat (service <c>kiln.chat</c>): see players' lines (and drop them), send server lines.
/// </summary>
/// <remarks>
/// A server line (<see cref="Broadcast"/>, <see cref="Tell(EntityId, string)"/>, command replies) shows as a notice: its text alone, in
/// the style of the game's own "Player X joined." lines, with no name in front. (The client only takes lines with a
/// known speaker, so each recipient's copy is stored with them as speaker and sent to them alone; a notice doesn't
/// show the speaker.) <see cref="ServerPrefix"/> marks it; <see cref="ServerLines"/> = <see cref="ServerLineStyle.Spoken"/>
/// gives the older look, "&lt;their name&gt;: [Server] text". Text chat must be on (<c>"enableTextChat": true</c>).
/// <para>Server side only. Capabilities (<see cref="Capabilities"/>): <c>kiln.chat</c> (the service is here) and the
/// sigdb features <c>chat.send</c>, <c>chat.receive</c> and <c>chat.players</c>. A member that needs the service
/// throws <see cref="KilnUnavailableException"/> naming <c>kiln.chat</c> when it is off (a
/// <see cref="NotSupportedException"/>, as before). A send before the game server was seen still throws
/// <see cref="InvalidOperationException"/>, as it always did.</para>
/// </remarks>
[ServerOnly]
public static unsafe partial class Chat
{
    private const int Ok = 0, NotFound = 2, Unavailable = 3, WrongThread = 4;
    internal const int MaxBytes = 1024;

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePlayer
    {
        public uint Size;
        public uint Entity, Connection, Reader;
        public ulong Account;
        public uint Permissions, State;
        public fixed byte Name[64];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeMessage
    {
        public uint Size, Type;
        public ulong Id;
        public NativePlayer Sender;
        public NativeStr Text;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeStatus
    {
        public uint Size;
        public byte ReceiveHooked, SendReady, R0, R1;
        public uint Players, Subscribers;
        public ulong Received, Consumed, Sent, InboxCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeLineInfo
    {
        public uint Size, Type, Connection, ReaderMask;
        public ulong Account;
        public uint TextLen, Tag2;  // Tag2: "reserved" (0) before 0.2.0-dev.32.11
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<NativeMessage*, void*, byte>, void*, ulong*, int> Subscribe;
        public delegate* unmanaged[Cdecl]<ulong, int> Unsubscribe;
        public delegate* unmanaged[Cdecl]<uint, NativeStr, uint*, int> Send;
        public delegate* unmanaged[Cdecl]<uint, NativeStr, uint, int> Say;
        public delegate* unmanaged[Cdecl]<NativePlayer*, uint, uint*, int> Players;
        public delegate* unmanaged[Cdecl]<uint, NativePlayer*, int> FindPlayer;
        public delegate* unmanaged[Cdecl]<NativeStatus*, int> Status;
        public delegate* unmanaged[Cdecl]<uint, NativeStr, int> Inject;
        public delegate* unmanaged[Cdecl]<NativeLineInfo*, byte*, nuint, int> LastLine;
    }

    // since 0.2.0-dev.32 (the Gate, lane G10): the same calls owned by the calling mod (chat[world].send/say/inject), after
    // the v1 table. Kept apart from Table: Services.Get takes a table that covers its type, so a kiln.chat without them (an
    // older kiln-chat.dll, the test kit's fake) is still the v1 table (review of G10: it was refused, Chat unavailable)
    [StructLayout(LayoutKind.Sequential)]
    internal struct TableTail
    {
        public Table Base;
        public delegate* unmanaged[Cdecl]<ulong, uint, NativeStr, uint*, int> SendBy;
        public delegate* unmanaged[Cdecl]<ulong, uint, NativeStr, uint, int> SayBy;
        public delegate* unmanaged[Cdecl]<ulong, uint, NativeStr, int> InjectBy;
    }

    // since 0.2.0-dev.32.11 (issue 44 phase 2): send_by with a tag2 (a rich line's id), after the owned members
    [StructLayout(LayoutKind.Sequential)]
    internal struct TableTagged
    {
        public TableTail Base;
        public delegate* unmanaged[Cdecl]<ulong, uint, NativeStr, uint, uint*, int> SendTaggedBy;
    }

    // since 1.0: hidden lines (HiddenLines.cs), after send_tagged_by
    [StructLayout(LayoutKind.Sequential)]
    internal struct TableHidden
    {
        public TableTagged Base;
        public delegate* unmanaged[Cdecl]<ulong, NativeStr, NativeStr, int> HiddenSend;
        public delegate* unmanaged[Cdecl]<ulong, uint, NativeStr, NativeStr, int> HiddenSendTo;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, NativeStr, delegate* unmanaged[Cdecl]<HiddenLines.NativeLine*, void*, void>,
            void*, ulong*, int> HiddenSubscribe;
        public delegate* unmanaged[Cdecl]<ulong, int> HiddenUnsubscribe;
        public delegate* unmanaged[Cdecl]<HiddenLines.NativeStatus*, int> HiddenStatus;
        public delegate* unmanaged[Cdecl]<uint, uint, int> HiddenRefuse;
    }

    // kiln.chat with hidden lines, else null (an older kiln-chat.dll, a fake without them)
    internal static TableHidden* HiddenTable()
    {
        var t = T;
        return t != null && t->Header.Size >= (uint)sizeof(TableHidden) ? (TableHidden*)t : null;
    }

    // kiln.chat with the owned members (the Gate records each line for the mod that sent it), else null
    private static TableTail* Owned(Table* t) => t->Header.Size >= (uint)sizeof(TableTail) ? (TableTail*)t : null;

    // kiln.chat with send_tagged_by, else null (an older kiln-chat.dll, the test kit's fake: rich lines go plain)
    private static TableTagged* Tagged(Table* t) => t->Header.Size >= (uint)sizeof(TableTagged) ? (TableTagged*)t : null;

    private static int SayAs(Table* t, uint speaker, NativeStr text, uint to) =>
        Owned(t) is var o && o != null ? o->SayBy(Services.CallerOwner, speaker, text, to) : t->Say(speaker, text, to);

    private static Table* _table;
    private static Table* T => _table != null ? _table : (_table = Services.Get<Table>("kiln.chat", 1));

    internal static void ResetTableForTests()
    {
        _table = null;
        HiddenLines.ResetForTests();
    }

    private static readonly object Lock = new();
    private static readonly List<(ChatMessageHandler Handler, ModContext? Owner, int Faults)> Handlers = new();

    /// <summary>How many <see cref="Received"/> handlers are held (tests).</summary>
    internal static int ReceivedHandlerCount
    {
        get { lock (Lock) return Handlers.Count; }
    }
    private static bool _subscribed;

    static Chat()
    {
        Rows.Ensure();
        ModCalls.OnRetire(mod =>
        {
            lock (Lock) Handlers.RemoveAll(h => ReferenceEquals(h.Owner, mod));
            lock (PrefixLock) ModPrefixes.Remove(mod.Info.Id);  // its rich lines' prefix (Styles.Prefix)
        });
    }

    /// <summary>True when the native service is loaded on this game build (capability <c>kiln.chat</c>).</summary>
    [AnyThread]
    public static bool Available => T != null;

    /// <summary>Text put in front of every server line (<see cref="Broadcast"/>, <see cref="Tell(EntityId, string)"/>, command replies).</summary>
    public static string ServerPrefix { get; set; } = "[Server] ";

    /// <summary>How server lines look in players' chat. Default: <see cref="ServerLineStyle.Notice"/>.</summary>
    public static ServerLineStyle ServerLines { get; set; } = ServerLineStyle.Notice;

    /// <summary>Every line a player types, on the tick thread, before it is shown to anyone. Set
    /// <see cref="ChatMessage.Cancel"/> to drop it. Handlers are removed when the mod that added them unloads.</summary>
    public static event ChatMessageHandler? Received
    {
        add
        {
            if (value is null) return;
            // A late call (code of a mod that already unloaded) adds nothing; an unload racing the add takes it back.
            if (!ModCalls.TryCaller("Chat.Received", out var owner, value)) return;
            if (!ModCalls.Register(owner,
                    () => { lock (Lock) Handlers.Add((value, owner, 0)); },
                    () => { lock (Lock) Handlers.RemoveAll(h => ReferenceEquals(h.Owner, owner)); })) return;
            EnsureSubscribed();
        }
        remove
        {
            if (value is null) return;
            lock (Lock)
            {
                var i = Handlers.FindLastIndex(h => h.Handler == value);
                if (i >= 0) Handlers.RemoveAt(i);
            }
        }
    }

    /// <summary>Sends a server line to every connected player. Returns how many were addressed. Tick thread only.</summary>
    /// <example><code>
    /// int told = Chat.Broadcast("The shrine is open.");
    /// Log.Info($"told {told} players");
    /// </code></example>
    [TickThreadOnly]
    [RequiresCapability(Caps.Service)]
    public static int Broadcast(string text)
    {
        var t = Require();
        Services.RequireTickThread("Chat.Broadcast");
        if (ServerLines == ServerLineStyle.Spoken)
            return Players.Count(p => !p.Entity.IsNone && Spoken(t, p.Entity, text));
        var total = 0;
        foreach (var line in Lines(ServerPrefix, text))
        {
            uint delivered = 0;
            Check(SendRaw(t, 0, line, &delivered), "Chat.Broadcast");
            total = Math.Max(total, (int)delivered);
        }
        return total;
    }

    // The older look: a line spoken by the recipient, to them alone ("<their name>: [Server] text").
    private static bool Spoken(Table* t, EntityId player, string text, string? prefix = null)
    {
        foreach (var line in Lines(prefix ?? ServerPrefix, text))
        {
            var bytes = Utf8(line);
            int rc;
            fixed (byte* p = bytes) rc = SayAs(t, player.Value, new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, player.Value);
            if (rc == NotFound) return false;
            Check(rc, "Chat.Tell");
        }
        return true;
    }

    /// <summary>Sends a server line to one player. Returns false when they are not connected. Tick thread only.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Service)]
    public static bool Tell(EntityId player, string text) => Tell(player, text, serverPrefix: true);

    internal static bool Tell(EntityId player, string text, bool serverPrefix)
    {
        var t = Require();
        Services.RequireTickThread("Chat.Tell");
        if (player.IsNone) return false;
        var prefix = serverPrefix ? ServerPrefix : "";
        if (ServerLines == ServerLineStyle.Spoken) return Spoken(t, player, text, prefix);
        var any = false;
        foreach (var line in Lines(prefix, text))
        {
            uint delivered = 0;
            var rc = SendRaw(t, player.Value, line, &delivered);
            if (rc == NotFound) return false;
            Check(rc, "Chat.Tell");
            any |= delivered > 0;
        }
        return any;
    }

    /// <summary>A notice to one player without <see cref="ServerPrefix"/>: the offline chat's own text, shown to the
    /// player who sent it (<see cref="OfflineChat"/>). False when they are not connected or the game did not address
    /// the line to them. Tick thread only.</summary>
    internal static bool Notice(EntityId player, string text)
    {
        var t = Require();
        Services.RequireTickThread("Chat.Notice");
        if (player.IsNone) return false;
        var any = false;
        foreach (var line in Lines("", text))
        {
            uint delivered = 0;
            var rc = SendRaw(t, player.Value, line, &delivered);
            if (rc == NotFound) return false;
            Check(rc, "Chat.Notice");
            any |= delivered > 0;
        }
        return any;
    }

    /// <summary>Sends a server line to this person, if they are still in the session the ref was captured in
    /// (<see cref="PlayerRef.IsOnline"/>): a ref kept across an <c>await</c> or a timer never reaches whoever has that
    /// entity slot now. Returns false when they left, or the ref has no stamped session entity (call
    /// <see cref="PlayerRef.Resolve"/> first to find the person's current session). Tick thread only.
    /// Since 0.2.0-dev.27.</summary>
    /// <exception cref="KilnUnavailableException"><c>kiln.chat</c> is off, or no service supplies entity serials
    /// (<c>identity.entities</c>).</exception>
    [TickThreadOnly]
    [RequiresCapability(Caps.Service)]
    public static bool TellIfOnline(PlayerRef player, string text)
    {
        Require();
        Services.RequireTickThread("Chat.TellIfOnline");
        return player.IsOnline && Tell(player.Entity.Id, text);
    }

    /// <summary>Adds a line spoken by <paramref name="speaker"/> (as if they typed it, no prefix), shown to everyone
    /// or only to <paramref name="to"/>. Returns false when a player is not connected. Tick thread only.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Service)]
    public static bool Say(EntityId speaker, string text, EntityId to = default)
    {
        var t = Require();
        Services.RequireTickThread("Chat.Say");
        foreach (var line in Lines("", text))
        {
            var bytes = Utf8(line);
            int rc;
            fixed (byte* p = bytes) rc = SayAs(t, speaker.Value, new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, to.Value);
            if (rc == NotFound) return false;
            Check(rc, "Chat.Say");
        }
        return true;
    }

    /// <summary>Connected players (including ones still loading, whose <see cref="ChatPlayer.Entity"/> is none).</summary>
    [AnyThread]
    public static IReadOnlyList<ChatPlayer> Players
    {
        get
        {
            var t = T;
            if (t == null) return Array.Empty<ChatPlayer>();
            var buf = stackalloc NativePlayer[64];
            uint count = 0;
            var rc = t->Players(buf, 64, &count);
            if (rc != Ok && rc != 5) return Array.Empty<ChatPlayer>();
            var list = new List<ChatPlayer>((int)Math.Min(count, 64));
            for (var i = 0; i < Math.Min(count, 64u); i++) list.Add(Convert(&buf[i]));
            return list;
        }
    }

    /// <summary>A connected player by entity id; null when the entity is none, not a connected player, or kiln.chat is not loaded.</summary>
    public static ChatPlayer? FindPlayer(EntityId entity)
    {
        var t = T;
        if (t == null || entity.IsNone) return null;
        NativePlayer p;
        return t->FindPlayer(entity.Value, &p) == Ok ? Convert(&p) : null;
    }

    /// <summary>A connected player by name: exact match (ignoring case) first, else a unique prefix. Null when nobody
    /// matches, or the prefix fits more than one.</summary>
    public static ChatPlayer? FindPlayer(string name)
    {
        var all = Players;
        var exact = all.Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1) return exact[0];
        var prefix = all.Where(p => p.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)).ToList();
        return prefix.Count == 1 ? prefix[0] : null;
    }

    /// <summary>The native chat service's counters; all zero or false when kiln.chat is not loaded.</summary>
    public static ChatStatus Status
    {
        get
        {
            var t = T;
            if (t == null) return default;
            NativeStatus s;
            if (t->Status(&s) != Ok) return default;
            return new ChatStatus(s.ReceiveHooked != 0, s.SendReady != 0, (int)s.Players, (int)s.Subscribers, s.Received,
                s.Consumed, s.Sent, s.InboxCount);
        }
    }

    /// <summary>Tools for tests: inject lines as if a player sent them, read the newest inbox line.</summary>
    public static class Diagnostics
    {
        /// <summary>Queues <paramref name="text"/> as if the player with connection handle
        /// <paramref name="connection"/> (0 = nobody) typed it. It reaches <see cref="Received"/> and the command
        /// registry at the next step and, unless consumed, the chat. Any thread.</summary>
        [AnyThread]
        [RequiresCapability(Caps.Service)]
        public static void Inject(uint connection, string text)
        {
            var t = Require();
            EnsureSubscribed();
            var bytes = Utf8(text);
            int rc;
            fixed (byte* p = bytes)
                rc = Owned(t) is var o && o != null ? o->InjectBy(Services.CallerOwner, connection, new NativeStr { Ptr = p, Len = (nuint)bytes.Length })
                                                    : t->Inject(connection, new NativeStr { Ptr = p, Len = (nuint)bytes.Length });
            Check(rc, "Chat.Diagnostics.Inject");
        }

        /// <summary>The newest line in the server's chat inbox, or null when it is empty. Tick thread only. The inbox also holds
        /// hidden lines (<see cref="HiddenLines"/>): their <see cref="ChatLine.Type"/> is 255, and they are not chat.</summary>
        [TickThreadOnly]
        [RequiresCapability(Caps.Service)]
        public static ChatLine? LastLine()
        {
            var t = Require();
            Services.RequireTickThread("Chat.Diagnostics.LastLine");
            NativeLineInfo info;
            var buf = stackalloc byte[MaxBytes + 1];
            var rc = t->LastLine(&info, buf, (nuint)(MaxBytes + 1));
            if (rc == NotFound) return null;
            Check(rc, "Chat.Diagnostics.LastLine");
            var len = (int)Math.Min(info.TextLen, (uint)MaxBytes);
            return new ChatLine(info.Type, info.Connection, info.Account, info.ReaderMask, Encoding.UTF8.GetString(buf, len)) { Tag2 = info.Tag2 };
        }
    }

    // ---- internals ----

    // Since 0.2.0-dev.32.16 Kiln subscribes for its own /build in every world (Kiln.Build's BuildStartup). Until a mod asks
    // for players' lines (a Received handler, a command of its own or a share of one of Kiln's, Diagnostics.Inject),
    // Kiln.Chat takes only the lines that name one of these commands (or an alias); every other line goes on to the game
    // untouched, as with no subscription. So on a server where no mod asked, Kiln's other commands (/help, /types,
    // /component, /quests ...) stay out of the chat, as before.
    private static readonly HashSet<string> KilnOnly = new(StringComparer.OrdinalIgnoreCase);
    private static volatile bool _modsAsked;

    internal static bool ModsAsked { get => _modsAsked; set => _modsAsked = value; }

    /// <summary>A mod asked for players' lines: every line goes to the handlers and the commands.</summary>
    internal static bool EnsureSubscribed()
    {
        _modsAsked = true;
        return Subscribe();
    }

    /// <summary>Kiln's own command <paramref name="command"/> (a registered name) takes players' lines that name it, also
    /// where no mod asked for players' lines; other lines stay the game's until one does.</summary>
    internal static bool EnsureSubscribedFor(string command)
    {
        lock (Lock) KilnOnly.Add(command);
        return Subscribe();
    }

    /// <summary>Whether Kiln.Chat takes <paramref name="text"/>: every line once a mod asked, else only a command line
    /// naming one of the commands given to <see cref="EnsureSubscribedFor"/>.</summary>
    internal static bool Takes(string text)
    {
        if (_modsAsked) return true;
        if (!Commands.IsCommandLine(text)) return false;
        var rest = text.AsSpan(Commands.Prefix.Length);
        var n = 0;
        while (n < rest.Length && !char.IsWhiteSpace(rest[n])) n++;
        var info = Commands.Find(rest[..n].ToString());
        if (info is null) return false;
        lock (Lock) return KilnOnly.Contains(info.Name);
    }

    private static bool Subscribe()
    {
        var t = T;
        if (t == null) return false;
        lock (Lock)
        {
            if (_subscribed) return true;
            ulong handle;
            var rc = t->Subscribe(0, &OnNativeMessage, null, &handle);
            if (rc != Ok)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"kiln.chat: cannot receive players' lines (kiln error {rc})");
                return false;
            }
            _subscribed = true;
            Backend.Current.Log(0, LogLevel.Info, "kiln.chat: Kiln.Chat receives players' lines");
            return true;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static byte OnNativeMessage(NativeMessage* m, void* user)
    {
        try
        {
            var text = m->Text.ToString();
            // The service fills the sender from the connection record; without one only the handle is set.
            var player = m->Sender.Entity != 0 || m->Sender.Name[0] != 0 ? Convert(&m->Sender) : null;
            return OnNativeText(m->Id, player, m->Sender.Connection, text) ? (byte)1 : (byte)0;
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Error, $"kiln.chat: dispatch threw: {e}");
            return 0;
        }
    }

    internal static bool OnNativeText(ulong id, ChatPlayer? player, uint connection, string text)
    {
        if (!Takes(text))
        {
            Commands.NoteSlashPassThrough(text);
            return false;  // no mod asked and not a line for Kiln's own command: the game's, untouched
        }
        var message = new ChatMessage(id, player, connection, text, Commands.IsCommandLine(text));
        OfflineChat.Seen(message);  // an offline line naming no Kiln command: was anyone's? (OfflineChat.Pump)
        return Dispatch(message);
    }

    /// <summary>Handlers, then commands. Returns true when the line must not reach the chat.</summary>
    internal static bool Dispatch(ChatMessage message)
    {
        (ChatMessageHandler Handler, ModContext? Owner, int Faults)[] handlers;
        lock (Lock) handlers = Handlers.ToArray();
        foreach (var h in handlers)
        {
            if (ModCalls.Invoke(h.Owner, () => h.Handler(message), "Chat.Received handler", skipUnavailable: true)) continue;
            lock (Lock)
            {
                var i = Handlers.FindIndex(x => x.Handler == h.Handler && ReferenceEquals(x.Owner, h.Owner));
                if (i < 0) continue;
                var faults = Handlers[i].Faults + 1;
                if (faults >= 5)
                {
                    Handlers.RemoveAt(i);
                    Backend.Current.Log(0, LogLevel.Error,
                        $"kiln.chat: a Chat.Received handler of {ModCalls.OwnerName(h.Owner)} failed 5 times and was removed");
                }
                else Handlers[i] = (Handlers[i].Handler, Handlers[i].Owner, faults);
            }
        }
        if (Events.HasSubscribers<ChatMessageEvent>()) return DispatchEvent(message);
        if (message.Cancel) return true;
        if (message.IsCommand) return RunChatCommand(message, message.Text);
        Commands.NoteSlashPassThrough(message.Text);
        return false;
    }

    private static bool RunChatCommand(ChatMessage message, string text)
    {
        var eaten = Commands.RunFromChat(message, text);
        if (!eaten && Commands.PassesThrough(text)) Commands.NoteSlashPassThrough(text);
        return eaten;
    }

    /// <summary>The bus part of <see cref="Dispatch"/>: <see cref="ChatMessageEvent"/>, then cancel / rewrite.</summary>
    private static bool DispatchEvent(ChatMessage message)
    {
        var ev = Events.Post(new ChatMessageEvent(message) { Canceled = message.Cancel });
        if (ev.Canceled) return true;
        if (!ev.TextChanged)
        {
            if (message.IsCommand) return RunChatCommand(message, message.Text);
            Commands.NoteSlashPassThrough(message.Text);
            return false;
        }
        var text = ev.Text ?? "";
        // rewritten to an unknown command that passes through: the rewritten line is said below, like any rewrite
        if (message.IsCommand && Commands.IsCommandLine(text) && !Commands.PassesThrough(text)) return Commands.RunFromChat(message, text);
        if (text.Trim().Length == 0) return true;  // rewritten to nothing: drop it
        if (!message.Sender.IsNone && Available)
        {
            try
            {
                if (Say(message.Sender, text)) return true;
            }
            catch (InvalidOperationException)
            {
                // the sender left or the chat is not ready: pass the original on
            }
        }
        Backend.Current.Log(0, LogLevel.Warn,
            $"kiln.chat: line #{message.Id} was rewritten by a ChatMessageEvent handler, but its sender has no entity; passed on unchanged");
        if (message.IsCommand) return RunChatCommand(message, message.Text);
        Commands.NoteSlashPassThrough(message.Text);
        return false;
    }

    private static Table* Require()
    {
        var t = T;
        if (t != null) return t;
        Rows.Ensure();
        throw ServiceCaps.Unavailable(Caps.Service, "kiln.chat is unavailable on this game build");
    }

    private static int SendRaw(Table* t, uint to, string line, uint* delivered)
    {
        var bytes = Utf8(line);
        fixed (byte* p = bytes)
            return Owned(t) is var o && o != null ? o->SendBy(Services.CallerOwner, to, new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, delivered)
                                                  : t->Send(to, new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, delivered);
    }

    /// <summary>One chat line per text line, prefixed, cut to the chat's byte limit.</summary>
    internal static IEnumerable<string> Lines(string prefix, string text)
    {
        foreach (var raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;
            yield return Clip(prefix + line, MaxBytes);
        }
    }

    /// <summary>Cuts text to at most <paramref name="maxBytes"/> UTF-8 bytes without splitting a character.</summary>
    internal static string Clip(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
        var sb = new StringBuilder();
        var bytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var n = rune.Utf8SequenceLength;
            if (bytes + n > maxBytes) break;
            sb.Append(rune.ToString());
            bytes += n;
        }
        return sb.ToString();
    }

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    private static ChatPlayer Convert(NativePlayer* p)
    {
        var len = 0;
        while (len < 63 && p->Name[len] != 0) len++;
        var name = Encoding.UTF8.GetString(p->Name, len);
        return new ChatPlayer(new EntityId(p->Entity), name, p->Connection, p->Reader, p->Account,
            (ChatPermissions)p->Permissions);
    }

    private static void Check(int rc, string api)
    {
        switch (rc)
        {
            case Ok: return;
            case 1: throw new ArgumentException($"{api}: invalid argument");
            case Unavailable: throw new InvalidOperationException($"{api}: chat not available yet (no game server seen) or not on this build");
            case WrongThread: throw new InvalidOperationException($"{api} must be called on the tick thread (use Scheduler.Post)");
            default: throw new InvalidOperationException($"{api} failed (kiln error {rc})");
        }
    }
}
