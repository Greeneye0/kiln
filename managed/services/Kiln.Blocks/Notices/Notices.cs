// SPDX-License-Identifier: MIT
// Server-to-player notices (since 0.2.0-dev.31.33, mod API 0.2.30; Living Legends: Chat.Tell is not seen in a solo
// world). A server mod shows a short message on one player's screen, as Kiln's toast:
//   the host's own player (a solo world, or a co-op host)  drawn at once in this process (Hud.Toast)
//   a joined player whose game has Kiln 0.2.0-dev.31.33+   one message on kiln:notice v1 (optional: a vanilla or older
//                                                           peer is never sent a frame); its Kiln draws the toast
//   anyone else (no Kiln, an older Kiln, no overlay)        chat (Chat.Tell) when the call allows it, else not delivered
// The channel:  1 Notice  ToClient  string text (UTF-8, at most MaxTextBytes), u8 kind (ToastKind), u16 tenths of a second,
//                                    then since 0.2.0-dev.31.34 u8 place (NoticePlace; Living Legends #33). Still version 1:
//                                    a 0.2.0-dev.31.33 client reads the first three and leaves the byte (its corner), and a
//                                    frame without it (an older server) is the corner, bottom right.
// The game's HUD (since 0.2.0-dev.31.35, Living Legends #41): NoticePlace.GameLine (a line in the column of the game's +XP
// line) and NoticePlace.Banner (a centre message like LEVEL UP!) are places 5 and 6. A 0.2.0-dev.31.34 client draws a place
// it does not know in the bottom right corner, so a client says in kiln.net's handshake which places it knows (property
// kiln.notice.places, the highest value: "6") and the server sends a client without it TopCenter for those two, the place
// a 0.2.0-dev.31.35 client falls back to where its own game cannot draw them (NoticeHud.cs).
// A client shows at most ClientBurst ordinary notices and one save warning from its server in ClientWindowMs:
// a server cannot flood a player's screen. Not ServerUi (kiln:server-ui, lane B1): a notice opens nothing and asks nothing.
namespace Kiln;

/// <summary>Where on the player's screen a notice shows (<see cref="Notices.ShowAt(EntityId, string, NoticePlace, ToastKind, double, bool)"/>).
/// The corners and <see cref="TopCenter"/> are Kiln's toast, drawn in its overlay; <see cref="GameLine"/> and
/// <see cref="Banner"/> are the game's own HUD. A player whose game has Kiln 0.2.0-dev.31.33 shows every notice in the
/// bottom right corner; one with Kiln 0.2.0-dev.31.34 shows <see cref="GameLine"/> and <see cref="Banner"/> at
/// <see cref="TopCenter"/> (the server sends it that place). Since 0.2.0-dev.31.34 (mod API 0.2.31).</summary>
public enum NoticePlace : byte
{
    /// <summary>The bottom right corner: Kiln's toast corner, and the place of a notice given none.</summary>
    BottomRight = 0,
    /// <summary>The bottom left corner.</summary>
    BottomLeft = 1,
    /// <summary>The top right corner.</summary>
    TopRight = 2,
    /// <summary>The top left corner.</summary>
    TopLeft = 3,
    /// <summary>The middle of the top edge.</summary>
    TopCenter = 4,
    /// <summary>A line in the game's own HUD, in the column of its "+XP" line (above the item pickups; under the game's XP
    /// line when one shows), drawn in the game's font and style like that line's label: the kind's colour does not apply.
    /// Each '\n' starts a row (at most four); at most six rows show at once and later notices wait for room. The HUD does
    /// not draw while a menu is open (an NPC's dialogue, the inventory, the map): the line waits and its seconds count from
    /// when it is first drawn, so a notice given during a dialogue shows when the dialogue closes. Where the game's HUD
    /// cannot be drawn on (capability <c>ui.hud.lines</c> off on that game: another game build, kiln.log says why) the
    /// notice is Kiln's toast at <see cref="TopCenter"/>, as on a player's game with Kiln 0.2.0-dev.31.34. Living Legends
    /// #41. Since 0.2.0-dev.31.35 (mod API 0.2.32).</summary>
    GameLine = 5,
    /// <summary>A banner in the game's centre messages, the ones its "LEVEL UP!" goes through: one line ('\n' becomes a
    /// space) in the game's celebration style, with the sound of its "door unlocked" message, shown for as long as the game
    /// shows such a message (the seconds and the kind's colour do not apply). The game shows them one after another, 16 at
    /// most in its queue: Kiln keeps the rest and hands them over as there is room. While one shows, the game holds its
    /// item pickup rows, as for its own banners. Like <see cref="GameLine"/> a banner waits while a menu is open, and is
    /// Kiln's toast at <see cref="TopCenter"/> where the game cannot show it
    /// (capability <c>ui.hud.banner</c>) or the player's Kiln is 0.2.0-dev.31.34. Living Legends #41. Since
    /// 0.2.0-dev.31.35 (mod API 0.2.32).</summary>
    Banner = 6,
}

/// <summary>How a <see cref="Notices.Show"/> reached the player.</summary>
public enum NoticeDelivery
{
    /// <summary>Not delivered (<see cref="NoticeResult.Reason"/> says why).</summary>
    None = 0,
    /// <summary>Drawn on this game's screen: the player is the host's own (a solo world, or the host of a co-op world).</summary>
    Shown = 1,
    /// <summary>Sent to the player's game, which has Kiln 0.2.0-dev.31.33 or later: it draws the notice when it arrives.</summary>
    Sent = 2,
    /// <summary>Said in the player's chat instead (their game cannot draw a notice, and the call allowed chat).</summary>
    Chat = 3,
}

/// <summary>The answer to <see cref="Notices.Show"/>: <see cref="Ok"/> when the notice was shown, sent or said in chat.</summary>
public sealed record NoticeResult : IKilnResult
{
    internal NoticeResult(EntityId player, NoticeDelivery delivery, string? reason)
    {
        Player = player;
        Delivery = delivery;
        Reason = delivery == NoticeDelivery.None ? reason ?? "not delivered" : null;
    }

    /// <summary>The player.</summary>
    public EntityId Player { get; }

    /// <summary>How it went.</summary>
    public NoticeDelivery Delivery { get; }

    /// <summary>True when the notice was shown, sent or said in chat.</summary>
    public bool Ok => Delivery != NoticeDelivery.None;

    /// <summary>Why it was not delivered; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; }

    /// <summary>"notice to … shown/sent/chat", or the reason.</summary>
    public override string ToString() => Ok ? $"notice to {Player}: {Delivery}" : $"notice to {Player} not delivered: {Reason}";
}

/// <summary>Short messages on a player's screen from the server (Kiln's toast): the one thing a solo player sees for sure,
/// where <c>Chat.Tell</c> is not shown. Works on a dedicated server (players with Kiln), in a co-op world (the host and
/// joined players with Kiln) and in a solo world. Server side, tick thread. Since mod API 0.2.30.</summary>
[ServerOnly]
public static class Notices
{
    /// <summary>The most UTF-8 bytes of a notice's text.</summary>
    public const int MaxTextBytes = 512;

    /// <summary>The capability: the server half (a server world runs here and kiln.net is up). The toast on a player's
    /// game is <see cref="CanShow"/>.</summary>
    public const string Capability = "ui.notices";

    /// <summary>Shows <paramref name="text"/> on <paramref name="player"/>'s screen for <paramref name="seconds"/> (1 to
    /// 30). The host's own player sees it at once; a joined player with Kiln 0.2.0-dev.31.33 or later when it arrives; any
    /// other player in chat when <paramref name="chatFallback"/> is true (a vanilla game, an older Kiln, a game without
    /// Kiln's overlay), else not at all. At most <see cref="PerPlayerBurst"/> notices a player in
    /// <see cref="PerPlayerWindow"/>: more answer "Throttled". Lines break at '\n' (at most 4); other control characters
    /// are dropped.</summary>
    /// <exception cref="ArgumentException">The text is empty, or longer than <see cref="MaxTextBytes"/> UTF-8 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seconds"/> is not 1 to 30.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability(Capability)]
    public static NoticeResult Show(EntityId player, string text, ToastKind kind = ToastKind.Info, double seconds = 5, bool chatFallback = true)
    {
        Services.RequireTickThread("Notices.Show");
        var clean = NoticeText.Clean(text);
        if (!(seconds >= 1 && seconds <= 30)) throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "a notice shows for 1 to 30 seconds");
        NoticeChannel.Start();
        if (!NoticeChannel.ServerSide()) throw ServiceCaps.Unavailable(Capability, "no server world runs here: notices go from a server to its players");
        return NoticeChannel.Engine.Show(player, clean, kind, seconds, chatFallback);
    }

    /// <summary><see cref="Show(EntityId, string, ToastKind, double, bool)"/> at <paramref name="place"/> on the player's
    /// screen (Living Legends #33); a name of its own, not a Show overload (a method group of mod API 0.2.0-dev.26 takes no new overload). A joined player whose game has Kiln 0.2.0-dev.31.33 shows it in the bottom right corner;
    /// chat (the fallback) has no place. Since 0.2.0-dev.31.34 (mod API 0.2.31).</summary>
    /// <exception cref="ArgumentException">As <see cref="Show(EntityId, string, ToastKind, double, bool)"/>, or
    /// <paramref name="place"/> is not a <see cref="NoticePlace"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seconds"/> is not 1 to 30.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability(Capability)]
    public static NoticeResult ShowAt(EntityId player, string text, NoticePlace place, ToastKind kind = ToastKind.Info, double seconds = 5,
        bool chatFallback = true)
    {
        Services.RequireTickThread("Notices.ShowAt");
        var clean = NoticeText.Clean(text);
        if (!Enum.IsDefined(place)) throw new ArgumentException($"{place} is not a NoticePlace", nameof(place));
        if (!(seconds >= 1 && seconds <= 30)) throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "a notice shows for 1 to 30 seconds");
        NoticeChannel.Start();
        if (!NoticeChannel.ServerSide()) throw ServiceCaps.Unavailable(Capability, "no server world runs here: notices go from a server to its players");
        return NoticeChannel.Engine.Show(player, clean, kind, seconds, chatFallback, place);
    }

    /// <summary><see cref="Show"/> to every player in the world. Returns how many it reached (shown, sent or in chat).</summary>
    /// <exception cref="ArgumentException">As <see cref="Show"/>.</exception>
    [TickThreadOnly]
    [RequiresCapability(Capability)]
    public static int ShowAll(string text, ToastKind kind = ToastKind.Info, double seconds = 5, bool chatFallback = true)
    {
        Services.RequireTickThread("Notices.ShowAll");
        var clean = NoticeText.Clean(text);
        if (!(seconds >= 1 && seconds <= 30)) throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "a notice shows for 1 to 30 seconds");
        NoticeChannel.Start();
        if (!NoticeChannel.ServerSide()) throw ServiceCaps.Unavailable(Capability, "no server world runs here: notices go from a server to its players");
        var n = 0;
        foreach (var p in Players.All)
            if (NoticeChannel.Engine.Show(p.Entity, clean, kind, seconds, chatFallback).Ok) n++;
        return n;
    }

    /// <summary><see cref="ShowAll(string, ToastKind, double, bool)"/> at <paramref name="place"/> on each player's screen
    /// (as <see cref="ShowAt(EntityId, string, NoticePlace, ToastKind, double, bool)"/>). Since 0.2.0-dev.31.34 (mod API 0.2.31).</summary>
    /// <exception cref="ArgumentException">As <see cref="ShowAt(EntityId, string, NoticePlace, ToastKind, double, bool)"/>.</exception>
    [TickThreadOnly]
    [RequiresCapability(Capability)]
    public static int ShowAllAt(string text, NoticePlace place, ToastKind kind = ToastKind.Info, double seconds = 5, bool chatFallback = true)
    {
        Services.RequireTickThread("Notices.ShowAllAt");
        var clean = NoticeText.Clean(text);
        if (!Enum.IsDefined(place)) throw new ArgumentException($"{place} is not a NoticePlace", nameof(place));
        if (!(seconds >= 1 && seconds <= 30)) throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "a notice shows for 1 to 30 seconds");
        NoticeChannel.Start();
        if (!NoticeChannel.ServerSide()) throw ServiceCaps.Unavailable(Capability, "no server world runs here: notices go from a server to its players");
        var n = 0;
        foreach (var p in Players.All)
            if (NoticeChannel.Engine.Show(p.Entity, clean, kind, seconds, chatFallback, place).Ok) n++;
        return n;
    }

    /// <summary>The player's game draws notices: it is the host's own player with Kiln's overlay, or a joined player whose
    /// game has Kiln 0.2.0-dev.31.33 or later. False otherwise (a <see cref="Show"/> to them goes to chat or nowhere).</summary>
    [TickThreadOnly]
    public static bool CanShow(EntityId player)
    {
        NoticeChannel.Start();
        return NoticeChannel.Engine.Route(player) is NoticeDelivery.Shown or NoticeDelivery.Sent;
    }

    /// <summary>How many notices one player may get in <see cref="PerPlayerWindow"/>.</summary>
    public const int PerPlayerBurst = 4;

    /// <summary>The window of <see cref="PerPlayerBurst"/>.</summary>
    public static readonly TimeSpan PerPlayerWindow = TimeSpan.FromSeconds(5);
}

/// <summary>A notice's text as it goes out: control characters other than '\n' dropped, at most four lines, trimmed.</summary>
internal static class NoticeText
{
    public const int MaxLines = 4;

    public static string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("a notice has a text", nameof(text));
        if (System.Text.Encoding.UTF8.GetByteCount(text) > Notices.MaxTextBytes)
            throw new ArgumentException($"a notice's text is at most {Notices.MaxTextBytes} UTF-8 bytes", nameof(text));
        var sb = new System.Text.StringBuilder(text.Length);
        var lines = 1;
        foreach (var c in text.Trim())
        {
            if (c == '\n')
            {
                if (lines == MaxLines) continue;
                lines++;
                sb.Append(c);
            }
            else if (!char.IsControl(c)) sb.Append(c);
        }
        var s = sb.ToString().Trim();
        if (s.Length == 0) throw new ArgumentException("a notice has a text", nameof(text));
        return s;
    }
}

/// <summary>The notice rules with seams (tests): where a player's notice goes, the per-player limit, the delivery.</summary>
internal sealed class NoticeEngine
{
    internal Func<long> Clock = static () => Environment.TickCount64;
    /// <summary>The host's own player in this process (a solo world, a co-op host) whose screen Kiln draws on.</summary>
    internal Func<EntityId, bool> IsLocalDrawable = static p => NoticeChannel.LocalDrawable(p);
    /// <summary>A joined player whose game has kiln:notice.</summary>
    internal Func<EntityId, bool> HasChannel = static p => NoticeChannel.PeerHasChannel(p);
    /// <summary>The highest place a joined player's Kiln knows (its handshake's kiln.notice.places; TopCenter without it).</summary>
    internal Func<EntityId, NoticePlace> PeerPlaces = static p => NoticeChannel.PeerPlaces(p);
    internal Func<EntityId, bool> InGame = static p => Players.Find(p) is not null;
    internal Action<string, ToastKind, double, NoticePlace> ToastHere = static (t, k, s, at) => NoticeChannel.ToastAt(t, k, s, at);
    internal Func<EntityId, NoticeMsg, bool> Send = NoticeChannel.SendTo;
    internal Func<EntityId, string, bool> Tell = static (p, t) => Chat.Tell(p, t);

    private readonly Dictionary<EntityId, Queue<long>> _recent = [];

    public NoticeDelivery Route(EntityId player) =>
        player.IsNone ? NoticeDelivery.None
        : IsLocalDrawable(player) ? NoticeDelivery.Shown
        : HasChannel(player) ? NoticeDelivery.Sent
        : NoticeDelivery.Chat;

    public NoticeResult Show(EntityId player, string text, ToastKind kind, double seconds, bool chatFallback,
        NoticePlace place = NoticePlace.BottomRight)
    {
        if (player.IsNone || !InGame(player)) return new NoticeResult(player, NoticeDelivery.None, "NotInGame: the player is not in this world");
        var now = Clock();
        if (!_recent.TryGetValue(player, out var q)) _recent[player] = q = new Queue<long>();
        while (q.Count > 0 && now - q.Peek() >= (long)Notices.PerPlayerWindow.TotalMilliseconds) q.Dequeue();
        if (q.Count >= Notices.PerPlayerBurst)
            return new NoticeResult(player, NoticeDelivery.None, $"Throttled: {Notices.PerPlayerBurst} notices to this player in {Notices.PerPlayerWindow.TotalSeconds:0} s already");
        var result = Deliver(player, text, kind, seconds, chatFallback, place);
        if (result.Ok) q.Enqueue(now);
        return result;
    }

    // Kiln's own warning already has a five-minute interval. A burst of mod notices must not suppress it.
    internal bool SaveWarning(EntityId player, string text) => !player.IsNone && InGame(player) &&
        Deliver(player, NoticeText.Clean(text), ToastKind.Warning, 20, true, NoticePlace.TopCenter, saveWarning: true).Ok;

    private NoticeResult Deliver(EntityId player, string text, ToastKind kind, double seconds, bool chatFallback, NoticePlace place, bool saveWarning = false)
    {
        var how = Route(player);
        switch (how)
        {
            case NoticeDelivery.Shown:
                ToastHere(text, kind, seconds, place);
                break;
            case NoticeDelivery.Sent:
                var msg = new NoticeMsg(text, (byte)kind, (ushort)Math.Round(seconds * 10),
                    (byte)NoticeWire.ForPeer(place, PeerPlaces(player)), saveWarning);
                if (!Send(player, msg)) how = Fallback(player, text, chatFallback, out _);
                break;
            default:
                how = Fallback(player, text, chatFallback, out _);
                break;
        }
        if (how == NoticeDelivery.None)
            return new NoticeResult(player, how, chatFallback
                ? "NotDelivered: the player's game draws no notices and chat did not take the line"
                : "NoNoticeClient: the player's game draws no notices (no Kiln 0.2.0-dev.31.33 or later, or no overlay), and chat was not allowed");
        return new NoticeResult(player, how, null);
    }

    private NoticeDelivery Fallback(EntityId player, string text, bool chatFallback, out bool told)
    {
        told = chatFallback && Tell(player, text.Replace('\n', ' '));
        return told ? NoticeDelivery.Chat : NoticeDelivery.None;
    }

    /// <summary>A player left: their limit goes.</summary>
    public void Forget(EntityId player) => _recent.Remove(player);
}

/// <summary>One place for a save warning in addition to the ordinary burst. Both limits are enforced here on the client.</summary>
internal sealed class NoticeLimiter(int burst, long windowMs)
{
    private readonly Queue<long> _shown = new();
    private long? _lastWarning;
    public long Dropped { get; private set; }

    public bool Admit(long now, bool saveWarning = false)
    {
        if (saveWarning)
        {
            if (_lastWarning is { } last && now - last < windowMs)
            {
                Dropped++;
                return false;
            }
            _lastWarning = now;
            return true;
        }
        while (_shown.Count > 0 && now - _shown.Peek() >= windowMs) _shown.Dequeue();
        if (_shown.Count >= burst)
        {
            Dropped++;
            return false;
        }
        _shown.Enqueue(now);
        return true;
    }
}

internal sealed record NoticeMsg(string Text, byte Kind, ushort Tenths, byte Place = 0, bool SaveWarning = false);

/// <summary>kiln:notice's one message on the wire: the version 1 fields, then the place (since 0.2.0-dev.31.34).</summary>
internal static class NoticeWire
{
    public static void Encode(NoticeMsg m, NetWriter w)
    {
        w.String(m.Text).Byte(m.Kind).UInt16(m.Tenths).Byte(m.Place);
        if (m.SaveWarning) w.Byte(1);  // v1 readers through 33.x leave this byte unread
    }

    public static NoticeMsg Decode(ref NetReader r)
    {
        var text = r.String(Notices.MaxTextBytes);
        var kind = r.Byte();
        var tenths = r.UInt16();
        var place = r.End ? (byte)0 : r.Byte();  // an older server sends no place
        var warning = !r.End && r.Byte() == 1 && kind == (byte)ToastKind.Warning && place == (byte)NoticePlace.TopCenter;
        return new NoticeMsg(text, kind, tenths, place, warning);
    }

    /// <summary>The place to draw it: a value this Kiln does not know is the corner.</summary>
    public static NoticePlace PlaceOf(NoticeMsg m) => Enum.IsDefined((NoticePlace)m.Place) ? (NoticePlace)m.Place : NoticePlace.BottomRight;

    /// <summary>The highest place this Kiln knows (what its handshake says).</summary>
    public const NoticePlace LastPlace = NoticePlace.Banner;

    /// <summary>Where a place shows when the game's HUD cannot draw it: Kiln's toast at the top for the HUD's places.</summary>
    public static NoticePlace Fallback(NoticePlace p) => p is NoticePlace.GameLine or NoticePlace.Banner ? NoticePlace.TopCenter : p;

    /// <summary>The place sent to a client that knows the places up to <paramref name="known"/>: the place itself, else its
    /// fallback, else the corner.</summary>
    public static NoticePlace ForPeer(NoticePlace p, NoticePlace known) =>
        p <= known ? p : Fallback(p) <= known ? Fallback(p) : NoticePlace.BottomRight;

    public static HudAnchor AnchorOf(NoticePlace p) => p switch
    {
        NoticePlace.BottomLeft => HudAnchor.BottomLeft,
        NoticePlace.TopRight => HudAnchor.TopRight,
        NoticePlace.TopLeft => HudAnchor.TopLeft,
        NoticePlace.TopCenter => HudAnchor.TopCenter,
        _ => HudAnchor.BottomRight,
    };
}

/// <summary>Started at the first service tick (ServiceTick.AutoStart): the channel must be there before anyone joins.</summary>
internal static class NoticeStartup
{
    static NoticeStartup() => NoticeChannel.Start();
}

internal static class NoticeChannel
{
    public const string ChannelName = "kiln:notice";
    public const string ChannelVersion = "1";
    public const ushort MsgNotice = 1;
    public const int ClientBurst = 6;
    public const long ClientWindowMs = 10_000;

    /// <summary>The handshake property that says which places a client knows (since 0.2.0-dev.31.35).</summary>
    public const string PlacesProperty = "kiln.notice.places";

    internal static readonly NoticeEngine Engine = new();
    internal static readonly NoticeLocal Local = new();
    private static readonly NoticeLimiter Limiter = new(ClientBurst, ClientWindowMs);
    private static NetChannel? _channel;
    private static int _started;
    private static long _toldDropped;

    internal static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        WorldSaveWarning.Deliver = Engine.SaveWarning;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's own channel and handlers, not a mod's
        using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
        try
        {
            Events.On<PlayerLeftEvent>(e => Engine.Forget(e.Player.Entity), EventPriority.Monitor);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException) { }
        try
        {
            if (!Network.Available)
            {
                StartHud();  // the host's own player still sees GameLine and Banner without kiln.net
                Report();
                return;
            }
            _channel = Network.Channel(ChannelName, ChannelVersion, required: false, maxMessageBytes: 4 * 1024)
                .Register<NoticeMsg>(MsgNotice, static (m, w) => NoticeWire.Encode(m, w),
                    static (ref NetReader r) => NoticeWire.Decode(ref r),
                    static (m, _) => Received(m), NetDirection.ToClient);
            Network.SetHandshakeProperty(PlacesProperty, PlacesValue);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException or TypeInitializationException)
        {
            BlocksBridge.Log(LogLevel.Warn, $"notices: the channel {ChannelName} is unavailable, notices reach only this game's own player: {e.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
        StartHud();
        Report();
    }

    // This game's own HUD (a game client): kiln-core's hooks go in now, on the first service tick's thread; and quest XP
    // paid at a dialogue line gets its +XP line (Living Legends #42; Kiln.Quests' QuestDialogueXp).
    private static void StartHud()
    {
        QuestDialogueXp.Line = static (player, xp) => QuestXpLine(player, xp);
        if (!IsClient()) return;
        try
        {
            var ready = NoticeHud.Prepare();
            BlocksBridge.Log(LogLevel.Info, $"notices: the game's HUD here draws {(ready == 0 ? "no notice" : string.Join(" and ",
                new[] { (ready & NoticeHud.Lines) != 0 ? "lines in its +XP column" : null, (ready & NoticeHud.Banner) != 0 ? "banners" : null }
                    .Where(x => x is not null)))}{(ready == (NoticeHud.Lines | NoticeHud.Banner) ? "" : "; the others show at the top of the screen")}");
        }
        catch (Exception e) when (e is InvalidOperationException or TypeLoadException or EntryPointNotFoundException)
        {
            BlocksBridge.Log(LogLevel.Warn, $"notices: the game's HUD is not drawn on: {e.Message}");
        }
    }

    /// <summary>Quest XP paid at a line of the game's NPC dialogue: its line in the game's +XP column, drawn when the
    /// dialogue closes (8 s, the game's own time). Server side, tick thread (Kiln.Quests' XP action). No chat fallback.</summary>
    internal static void QuestXpLine(EntityId player, uint xp)
    {
        if (!ServerSide()) return;
        Engine.Show(player, QuestDialogueXp.Text(xp, Quests.ChatLanguage), ToastKind.Info, 8, chatFallback: false, NoticePlace.GameLine);
    }

    /// <summary>This process is a game client (it has a HUD).</summary>
    internal static bool IsClient()
    {
        try { return Client.IsClient; }
        catch (Exception e) when (e is InvalidOperationException or TypeLoadException or FileNotFoundException or KilnUnavailableException) { return false; }
    }

    /// <summary>What this Kiln's handshake says it knows: the highest place, as a number.</summary>
    internal static string PlacesValue() => ((byte)NoticeWire.LastPlace).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The highest place a peer's handshake says it knows (at most this Kiln's); TopCenter without the property
    /// (0.2.0-dev.31.34 or older) or with a value that is not one.</summary>
    internal static NoticePlace PlacesOf(IReadOnlyDictionary<string, string> properties) =>
        properties.TryGetValue(PlacesProperty, out var v) &&
        byte.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) &&
        n >= (byte)NoticePlace.TopCenter
            ? (NoticePlace)Math.Min(n, (byte)NoticeWire.LastPlace)
            : NoticePlace.TopCenter;

    internal static NoticePlace PeerPlaces(EntityId player)
    {
        try { return Network.PeerOf(player) is { } p ? PlacesOf(p.Properties) : NoticePlace.TopCenter; }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException) { return NoticePlace.TopCenter; }
    }

    /// <summary>The row as it is now, without opening the channel (Kiln.Blocks' rows): available once kiln:notice is
    /// open or a server world runs; before Kiln.Blocks' start, pending; with no kiln.net, unavailable.</summary>
    internal static void ReportRow()
    {
        NoticeHud.ReportRows();
        if (Volatile.Read(ref _started) != 0)
        {
            Report();
            return;
        }
        bool net;
        try { net = Network.Available; }
        catch (Exception e) when (e is InvalidOperationException or TypeLoadException or FileNotFoundException) { net = false; }
        if (net) ServiceCaps.Report(Notices.Capability, CapabilityState.Pending, CapabilityReason.Session, $"{ChannelName} opens at Kiln.Blocks' start (the first service tick)");
        else ServiceCaps.Report(Notices.Capability, CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "kiln.net is not here: notices reach nobody");
    }

    private static void Report()
    {
        bool server;
        try { server = ServerSide(); }
        catch (Exception e) when (e is InvalidOperationException or TypeLoadException or FileNotFoundException) { server = false; }
        if (server || _channel is not null) ServiceCaps.Report(Notices.Capability, CapabilityState.Available);
        else ServiceCaps.Report(Notices.Capability, CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "kiln.net is not here: notices reach nobody");
    }

    /// <summary>A server world runs in this process (a dedicated server, or a game that hosts).</summary>
    internal static bool ServerSide() => Lifecycle.IsServerRunning;

    /// <summary>The player is this game's own, and Kiln draws on this game's screen.</summary>
    internal static bool LocalDrawable(EntityId player)
    {
        try { return Client.IsClient && Client.IsHosting && !player.IsNone && Client.LocalPlayer == player && Ui.Available; }
        catch (Exception e) when (e is InvalidOperationException or TypeLoadException or FileNotFoundException or KilnUnavailableException) { return false; }
    }

    internal static bool PeerHasChannel(EntityId player)
    {
        if (_channel is null) return false;
        try { return Network.PeerOf(player) is { State: NetPeerState.Ready } p && p.HasChannel(ChannelName); }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException) { return false; }
    }

    internal static bool SendTo(EntityId player, NoticeMsg msg) => _channel is { } ch && ch.SendTo(player, msg);

    /// <summary>The notice on this game's screen at <paramref name="place"/>: the game's HUD for GameLine and Banner when
    /// this game draws them, else Kiln's toast (any thread, as Hud.Toast).</summary>
    internal static void ToastAt(string text, ToastKind kind, double seconds, NoticePlace place) => Local.Show(text, kind, seconds, place);

    /// <summary>Kiln's toast at <paramref name="place"/> (one of its own: a corner or TopCenter), when its overlay draws.</summary>
    internal static void Toast(string text, ToastKind kind, double seconds, NoticePlace place)
    {
        if (!Ui.Available) return;
        UiEngine.EnsureStarted();
        UiEngine.AddToast(text, kind, seconds, NoticeWire.AnchorOf(place));
    }

    // A joined client: its server's notice, as Kiln's toast (any thread; Hud.Toast is).
    private static void Received(NoticeMsg m)
    {
        if (m.Text.Length == 0 || m.Kind > (byte)ToastKind.Error) return;
        bool admit;
        lock (Limiter) admit = Limiter.Admit(Environment.TickCount64, m.SaveWarning);
        if (!admit)
        {
            long dropped;
            lock (Limiter) dropped = Limiter.Dropped;
            if (Interlocked.Exchange(ref _toldDropped, dropped) != dropped && (dropped == 1 || dropped % 50 == 0))
                BlocksBridge.Log(LogLevel.Info, $"notices: the server exceeded the limit of {ClientBurst} notices or one save warning in {ClientWindowMs / 1000} s, {dropped} not shown so far");
            return;
        }
        string text;
        try { text = NoticeText.Clean(m.Text); }
        catch (ArgumentException) { return; }
        var seconds = Math.Clamp(m.Tenths / 10.0, 1, 30);
        try
        {
            ToastAt(text, (ToastKind)m.Kind, seconds, NoticeWire.PlaceOf(m));
        }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException) { }
    }
}
