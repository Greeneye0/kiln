// SPDX-License-Identifier: MIT
// kiln:creative: the creative menu's requests (take an item, set the time, the day and night cycle, creative mode on
// or off) and the server's answers. Opened by Kiln on both sides, not required: a game without it joins as before.
// A game hosting its own world talks to its own server half directly, with no network message: its requests wait in the
// inbox for the world's tick, also while the pause menu of a world hosted offline stops it (they run on resume; the menu
// says so).
using System.Globalization;

namespace Kiln;

/// <summary>What the creative menu asks the server for.</summary>
internal enum CreativeAsk : byte
{
    State = 0,
    Give = 1,
    Time = 2,
    Cycle = 3,
    Creative = 4,
    Catalog = 5,
    Found = 6,
    Flight = 7,
    Backpack = 8,
    Effect = 9,
    /// <summary>The player's game tells the server its map reveal (Item: kept for this world and character, Count: in
    /// effect), for /creative status. No answer. An older server drops it (an unknown kind).</summary>
    Map = 10,
    /// <summary>The glider boost strength the player picked (Value: a whole number 1..50; Count 1: the menu's slider, which
    /// gets an answer, 0: the game's own resync, only the state). Since 0.2.0-dev.32.17; an older server drops it.</summary>
    Boost = 11,
}

/// <summary>One request: <see cref="Kind"/> says which fields count.</summary>
internal readonly record struct CreativeRequest(CreativeAsk Kind, uint Item = 0, int Count = 0, int Level = -1, int Rarity = -1,
    double Value = 0, int Options = 0, ulong Slot = 0);

/// <summary>CreativeRequest.Options of a Give (a trailing field: an older peer neither sends nor reads it).</summary>
internal static class CreativeGiveOptions
{
    public const int UpgradesMask = 0x7;  // 0..5 upgrades unlocked (5: all the item has)
    public const int GemSlot = 0x100;     // a weapon gets an empty gem slot
    public const int Journey = 0x200;     // journey mode: gear levels capped at the character's level

    public static bool Valid(int options) => (options & ~(UpgradesMask | GemSlot | Journey)) == 0 &&
        (options & UpgradesMask) <= 5;

    public static int Of(int upgrades, bool gemSlot, bool journey) =>
        Math.Clamp(upgrades, 0, 5) | (gemSlot ? GemSlot : 0) | (journey ? Journey : 0);
}

/// <summary>What a player may do in the creative menu, as the server sees it.</summary>
[Flags]
internal enum CreativeAccess : uint
{
    None = 0,
    /// <summary>The player has the creative permission (an admin, a hosted world's host).</summary>
    Admin = 1,
    /// <summary>Creative mode is on for the player.</summary>
    On = 2,
    /// <summary>Taking items works (creative mode on, and this build can give items).</summary>
    Give = 4,
    /// <summary>Setting the time of day works (an admin, and this build can set it).</summary>
    Time = 8,
    /// <summary>The day and night cycle can be stopped or sped up (an admin, and this build can hold the speed).</summary>
    Cycle = 16,
    /// <summary>Kiln's creative mode is idle on this server: Creative Mode (a Flame mod) runs there (an older menu
    /// ignores the bit; the server refuses its requests anyway).</summary>
    Idle = 32,
    /// <summary>Character flight may be turned on for the player (in creative mode, allowed by the server, hooks on).</summary>
    FlightAllowed = 64,
    /// <summary>The player's character flight now: Unlimited.</summary>
    FlightUnlimited = 128,
    /// <summary>The player's character flight now: only in building areas.</summary>
    FlightBuildingArea = 256,
}

internal readonly record struct CreativeStateMsg(CreativeAccess Access, TimeCycle Cycle, double Hours, string Rules, string Hooks,
    IReadOnlyList<CreativeEffectState>? Effects = null);

internal readonly record struct CreativeReplyMsg(bool Ok, string Text);

/// <summary>A catalogue entry as the menu lists it.</summary>
internal readonly record struct CreativeItem(uint Id, string Name, string Label, ItemCategory Category, ItemRarity Rarity, bool IsGear,
    int LevelMin, int LevelMax, int MaxStack);

internal readonly record struct CreativeCatalogMsg(int Start, int Total, IReadOnlyList<CreativeItem> Items);

/// <summary>The items a player has found (picked up, crafted, used or looked at: the game's item knowledge), for the
/// menu's journey mode. <see cref="Available"/> false: this server cannot read knowledge.</summary>
internal readonly record struct CreativeFoundMsg(bool Available, IReadOnlyList<uint> Items);

/// <summary>One backpack slot (Item 0: empty).</summary>
internal readonly record struct CreativeSlot(ulong Slot, uint Item, int Count);

/// <summary>The player's backpack, for the menu's backpack grid.</summary>
internal readonly record struct CreativeBackpackMsg(IReadOnlyList<CreativeSlot> Slots)
{
    public const int MaxSlots = 96;
}

internal static class CreativeNet
{
    public const string ChannelName = "kiln:creative";
    public const string ChannelVersion = "1";
    private const ushort MsgRequest = 0, MsgState = 1, MsgReply = 2, MsgCatalog = 3, MsgFound = 4, MsgBackpack = 5;
    // since 0.2.0-dev.32.12: which world and character the player plays (CreativeMap keeps the map reveal by them); an
    // older client has no handler for the number and drops it
    private const ushort MsgPlace = 6;
    private static readonly object Lock = new();
    private static NetChannel? _channel;
    private static bool _ticking;
    private static EntityId _menuHost;
    private static int _session;
    internal static int Session => Volatile.Read(ref _session);
    private static readonly Queue<(int Session, Action Action)> Completions = new();

    // requests the server half runs on its tick (from the network, or from a hosting game's own menu)
    private static readonly CreativeInbox Inbox = new();

    public static bool Open => _channel is not null;

    public static void Start()
    {
        lock (Lock)
        {
            if (_channel is not null) return;
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;
            try
            {
                using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
                if (!_ticking)
                {
                    ServiceTick.Add("kiln creative", static (in TickInfo _) => Drain());
                    Events.On<ServerStoppingEvent>(_ => WorldClosed(), EventPriority.Lowest);
                    Events.On<PermissionsChangedEvent>(_ => RefreshAccess(), EventPriority.Lowest);
                    _ticking = true;
                }
                if (!Network.Available) return;
                _channel = Network.Channel(ChannelName, ChannelVersion, required: false, maxMessageBytes: 64 * 1024)
                    .Register<CreativeRequest>(MsgRequest,
                        static (m, w) => w.Byte((byte)m.Kind).UInt32(m.Item).Int32(m.Count).Int32(m.Level).Int32(m.Rarity).Double(m.Value).Int32(m.Options)
                            .UInt64(m.Slot),
                        static (ref NetReader r) => DecodeRequest(ref r),
                        static (m, c) => Received(c.Player, m, c.Sender), NetDirection.ToServer)
                    .Register<CreativeStateMsg>(MsgState,
                        EncodeState, DecodeState,
                        static (m, _) => CreativeMenu.OnState(m), NetDirection.ToClient)
                    .Register<CreativeReplyMsg>(MsgReply,
                        static (m, w) => w.Bool(m.Ok).String(m.Text),
                        static (ref NetReader r) => new CreativeReplyMsg(r.Bool(), r.String() ?? ""),
                        static (m, _) => CreativeMenu.OnReply(m), NetDirection.ToClient)
                    .Register<CreativeCatalogMsg>(MsgCatalog, EncodeCatalog, DecodeCatalog,
                        static (m, _) => CreativeMenu.OnCatalog(m), NetDirection.ToClient)
                    .Register<CreativeFoundMsg>(MsgFound, EncodeFound, DecodeFound,
                        static (m, _) => CreativeMenu.OnFound(m), NetDirection.ToClient)
                    .Register<CreativeBackpackMsg>(MsgBackpack, EncodeBackpack, DecodeBackpack,
                        static (m, _) => CreativeMenu.OnBackpack(m), NetDirection.ToClient)
                    .Register<CreativePlace>(MsgPlace, EncodePlace, DecodePlace,
                        static (m, _) => Placed(m), NetDirection.ToClient);
                Network.ServerReady += _ => CreativeMenu.OnServerReady();
                Network.Disconnected += _ => CreativeMenu.OnDisconnected();
                Events.On<NetPeerReadyEvent>(e =>
                {
                    PeerLeft(e.Peer.Player);  // no pending identity or map status from the last player in this slot
                    Inbox.Enqueue(e.Peer.Player, new CreativeRequest(CreativeAsk.State), false, e.Peer);
                }, EventPriority.Monitor);
                Events.On<NetPeerLeftEvent>(e => PeerLeft(e.Peer.Player), EventPriority.Monitor);
            }
            catch (Exception e)
            {
                RulesRuntime.Log(LogLevel.Warn, $"channel {ChannelName} unavailable: {e.Message}");
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
        }
    }

    // A marker and version distinguish the optional suffix from the transport's 0..3 zero padding bytes.
    // A legacy client reads only the unchanged prefix; no required channel or message number changes.
    internal static void EncodeState(CreativeStateMsg m, NetWriter w)
    {
        w.UInt32((uint)m.Access).Byte((byte)m.Cycle).Double(m.Hours).String(m.Rules).String(m.Hooks);
        if (m.Effects is null) return;
        if (m.Effects.Count == 0 || m.Effects.Count > CreativeEffects.All.Length) throw new NetFormatException("Too many Creative effects.");
        w.Byte(0xce).Byte(1).Byte((byte)m.Effects.Count);
        var seen = new HashSet<byte>();
        foreach (var e in m.Effects)
        {
            var effect = CreativeEffects.Find(e.Name) ?? throw new NetFormatException("Unknown Creative effect.");
            if (!seen.Add(effect.Id) || e.Effective.Length > 512 || e.Restore.Length > 512 || e.Locked?.Length > 512)
                throw new NetFormatException("Invalid Creative effect state.");
            w.Byte(effect.Id).Bool(e.Requested).Bool(e.OtherOwners).String(e.Effective).String(e.Restore).String(e.Locked);
        }
    }

    internal static CreativeStateMsg DecodeState(ref NetReader r)
    {
        // The prefix is the state itself: a broken prefix is a broken message.
        var state = new CreativeStateMsg((CreativeAccess)r.UInt32(), (TimeCycle)r.Byte(), r.Double(),
            r.String() ?? "", r.String() ?? "");
        if (r.Remaining == 0) return state;
        // Everything after it is the optional effect list. One this client cannot use (a newer version, effects it does
        // not know, malformed or hostile rows) never costs the rest of the state: the menu shows without those rows.
        // Reads stay bounded: at most 255 rows of three strings of at most 2048 bytes, from a message the channel caps
        // at 64 KiB, and only known, unique, well-formed rows are kept (at most one per known effect).
        string? why;
        List<CreativeEffectState>? effects;
        try
        {
            effects = DecodeEffects(ref r, out why);
        }
        catch (NetFormatException e)
        {
            (effects, why) = (null, "a truncated or oversized effect list (" + e.Message + ")");
        }
        if (why is not null) NoteSuffix(why);
        return effects is null ? state : state with { Effects = effects };
    }

    // null: no rows to show (an older server's padding, or a list this client cannot use: then `why` says so).
    private static List<CreativeEffectState>? DecodeEffects(ref NetReader r, out string? why)
    {
        why = null;
        if (r.Remaining <= 3)
        {
            if (r.Rest().IndexOfAnyExcept((byte)0) >= 0) why = "a truncated effect list";
            return null;  // zero to three bytes of transport padding: an older server without effects
        }
        if (r.Byte() != 0xce)
        {
            why = "data this Kiln does not know after the state";
            return null;
        }
        var version = r.Byte();
        if (version != 1)
        {
            why = $"effect list version {version}, newer than this Kiln";
            return null;
        }
        var count = r.Byte();
        if (count == 0)
        {
            why = "an empty effect list";
            return null;
        }
        var effects = new List<CreativeEffectState>(Math.Min((int)count, CreativeEffects.All.Length));
        var seen = new HashSet<byte>();
        var unknown = 0;
        for (var i = 0; i < count; i++)
        {
            var id = r.Byte();
            var requested = r.Byte();
            var others = r.Byte();
            var effective = r.String(2048);
            var restore = r.String(2048);
            var lockedText = r.String(2048);
            if (!seen.Add(id) || requested > 1 || others > 1 || effective.Length > 512 || restore.Length > 512 || lockedText.Length > 512)
            {
                why = "a malformed effect row";
                return null;
            }
            if (CreativeEffects.Find((uint)id) is not { } effect)
            {
                unknown++;  // a newer server's effect: skipped, the known rows still show
                continue;
            }
            effects.Add(new(effect.Name, effect.Label, requested == 1, effective, restore, lockedText.Length == 0 ? null : lockedText,
                others == 1));
        }
        if (r.Remaining > 3 || r.Remaining > 0 && r.Rest().IndexOfAnyExcept((byte)0) >= 0)
        {
            why = "unexpected data after the effect list";
            return null;
        }
        if (unknown > 0) why = $"{unknown} effect(s) this Kiln does not know, shown without them";
        return effects.Count > 0 ? effects : null;
    }

    // At most one log line a minute about effect lists this client could not (fully) use; the rest are counted.
    internal static Func<long> SuffixClock = static () => Environment.TickCount64;
    internal static Action<string> SuffixLog = static text => RulesRuntime.Log(LogLevel.Warn, text);
    private static long _suffixNoted = long.MinValue;
    private static int _suffixQuiet;

    private static void NoteSuffix(string why)
    {
        var now = SuffixClock();
        var last = Interlocked.Read(ref _suffixNoted);
        if (last != long.MinValue && now - last < 60_000 || Interlocked.CompareExchange(ref _suffixNoted, now, last) != last)
        {
            Interlocked.Increment(ref _suffixQuiet);
            return;
        }
        var quiet = Interlocked.Exchange(ref _suffixQuiet, 0);
        try
        {
            SuffixLog($"creative state: {why}; the rest of the menu still shows" + (quiet > 0 ? $" ({quiet} more since the last note)" : ""));
        }
        catch (Exception)
        {
            // logging must never cost the state
        }
    }

    internal static void ResetSuffixNotes()
    {
        Interlocked.Exchange(ref _suffixNoted, long.MinValue);
        Interlocked.Exchange(ref _suffixQuiet, 0);
    }

    internal static void EncodePlace(CreativePlace m, NetWriter w) => w.String(m.World).Guid(m.Character);

    internal static CreativePlace DecodePlace(ref NetReader r)
    {
        var world = r.String(4 * CreativePlace.MaxWorld);
        var character = r.Guid();
        if (world.Length > CreativePlace.MaxWorld || world.Any(char.IsControl)) throw new NetFormatException("Invalid creative world id.");
        return new CreativePlace(world, character);
    }

    internal static bool ValidMapReport(CreativeRequest r) => r.Kind == CreativeAsk.Map &&
        r.Item < (uint)CreativeMap.Choices.Length && r.Count >= 0 && r.Count < CreativeMap.Choices.Length && r.Level == -1 && r.Rarity == -1 &&
        r.Value == 0 && r.Options == 0 && r.Slot == 0;

    internal static bool ValidBoostRequest(CreativeRequest r) => r.Kind == CreativeAsk.Boost &&
        double.IsFinite(r.Value) && r.Value >= 1 && r.Value <= GlideBoostRule.StrengthLimit && r.Item == 0 && r.Count is 0 or 1 &&
        r.Level == -1 && r.Rarity == -1 && r.Options == 0 && r.Slot == 0;

    internal static bool ValidEffectRequest(CreativeRequest r) => r.Kind == CreativeAsk.Effect &&
        CreativeEffects.Find(r.Item) is not null && r.Count is 0 or 1 && r.Level == -1 && r.Rarity == -1 &&
        r.Value == 0 && r.Options == 0 && r.Slot == 0;

    internal static CreativeRequest DecodeRequest(ref NetReader r)
    {
        var req = new CreativeRequest((CreativeAsk)r.Byte(), r.UInt32(), r.Int32(), r.Int32(), r.Int32(), r.Double());
        // Legacy requests can carry up to three zero bytes from kiln.net's word-aligned game transport.
        // Nonzero incomplete options must not silently turn a Journey request into an unrestricted give.
        if (r.Remaining == 0) return req;
        if (r.Remaining < 4)
        {
            if (r.Rest().IndexOfAnyExcept((byte)0) < 0) return req;
            throw new NetFormatException("Truncated creative options.");
        }
        var options = r.Int32();
        if (!CreativeGiveOptions.Valid(options)) throw new NetFormatException("Invalid creative options.");
        req = req with { Options = options };
        // the backpack slot (a later trailing field; an older peer sends none, or the transport's zero padding)
        if (r.Remaining >= 8) return req with { Slot = r.UInt64() };
        if (r.Remaining > 3 || r.Remaining > 0 && r.Rest().IndexOfAnyExcept((byte)0) >= 0)
            throw new NetFormatException("Truncated creative slot.");
        return req;
    }

    internal static void EncodeBackpack(CreativeBackpackMsg m, NetWriter w)
    {
        var n = Math.Min(m.Slots.Count, CreativeBackpackMsg.MaxSlots);
        w.UInt16((ushort)n);
        for (var i = 0; i < n; i++) w.UInt64(m.Slots[i].Slot).UInt32(m.Slots[i].Item).Int32(m.Slots[i].Count);
    }

    internal static CreativeBackpackMsg DecodeBackpack(ref NetReader r)
    {
        int n = r.UInt16();
        if (n > CreativeBackpackMsg.MaxSlots) throw new FormatException("Invalid backpack size.");
        var list = new CreativeSlot[n];
        for (var i = 0; i < n; i++) list[i] = new CreativeSlot(r.UInt64(), r.UInt32(), r.Int32());
        return new CreativeBackpackMsg(list);
    }

    internal static void EncodeCatalog(CreativeCatalogMsg m, NetWriter w)
    {
        w.Int32(m.Start).Int32(m.Total).UInt16((ushort)m.Items.Count);
        foreach (var i in m.Items)
            w.UInt32(i.Id).String(i.Name).String(i.Label == i.Name ? "" : i.Label).Byte((byte)i.Category).Byte((byte)i.Rarity)
                .Bool(i.IsGear).Byte((byte)Math.Clamp(i.LevelMin, 0, 255)).Byte((byte)Math.Clamp(i.LevelMax, 0, 255))
                .UInt16((ushort)Math.Clamp(i.MaxStack, 0, ushort.MaxValue));
    }

    internal static void EncodeFound(CreativeFoundMsg m, NetWriter w)
    {
        w.Bool(m.Available).Int32(m.Items.Count);
        foreach (var id in m.Items) w.UInt32(id);
    }

    internal static CreativeFoundMsg DecodeFound(ref NetReader r)
    {
        var ok = r.Bool();
        var n = r.Int32();
        if (n is < 0 or > 16380) throw new FormatException("Invalid found-item count.");
        var list = new uint[n];
        for (var i = 0; i < n; i++) list[i] = r.UInt32();
        return new CreativeFoundMsg(ok, list);
    }

    internal static CreativeCatalogMsg DecodeCatalog(ref NetReader r)
    {
        int start = r.Int32(), total = r.Int32(), n = r.UInt16();
        if (start < 0 || total < 0 || total > 16384 || n > 150 || start > total - n)
            throw new FormatException("Invalid catalogue page.");
        var list = new List<CreativeItem>(n);
        for (var k = 0; k < n; k++)
        {
            var id = r.UInt32();
            var name = r.String() ?? "";
            var label = r.String() is { Length: > 0 } l ? l : name;
            list.Add(new CreativeItem(id, name, label, (ItemCategory)r.Byte(), (ItemRarity)r.Byte(), r.Bool(), r.Byte(), r.Byte(), r.UInt16()));
        }
        return new CreativeCatalogMsg(start, total, list);
    }

    // ---------------------------------------------------------------------------------------- client side ------

    /// <summary>Client: sends a request to the server (or, in a game hosting its world, to its own server half). False
    /// when it did not go (<see cref="Send"/> says why).</summary>
    public static bool Ask(CreativeRequest req) => Send(req, out _) is null;

    /// <summary>Client: sends a request to the server, or in a game hosting its world queues it for its own server half,
    /// which runs it on the world's tick (while the pause menu of a world hosted offline stops the world, it waits there
    /// and runs when the player resumes). Null when it went; else why not, in the player's words, for the menu to show
    /// (kiln.log says it too, once per kind each time the menu opens). <paramref name="merged"/>: it took the place of
    /// an earlier request of the same control that was still waiting (CreativeInbox).</summary>
    internal static string? Send(CreativeRequest req, out bool merged)
    {
        merged = false;
        string? why = null, logged = null;
        if (req.Kind == CreativeAsk.Effect && !ValidEffectRequest(req)) (why, logged) = (Unsupported, "not a known power");
        else if (req.Kind == CreativeAsk.Effect && !CreativeMenu.SupportsEffects) (why, logged) = (Unsupported, "the server sent no power list");
        else if (req.Kind == CreativeAsk.Boost && !ValidBoostRequest(req)) (why, logged) = (Unsupported, "not a strength 1 to 50");
        else if (req.Kind == CreativeAsk.Boost && CreativeBoost.Server is null) (why, logged) = (Unsupported, "the server has no boost strength");
        else if (Hosting(out var self))
        {
            var queued = Inbox.Offer(self, req, true, null, Clock());
            if (queued is CreativeQueued.Queued or CreativeQueued.Merged)
            {
                merged = queued == CreativeQueued.Merged;
                return null;
            }
            (why, logged) = (queued == CreativeQueued.Invalid ? Unsupported : KilnText.T("creative.not_sent.busy"), CreativeInbox.Reason(queued));
        }
        else if (_channel is not { } ch) (why, logged) = (KilnText.T("creative.no_server"), "no kiln:creative channel to the server");
        else
        {
            try
            {
                if (!ch.SendToServer(req)) (why, logged) = (KilnText.T("creative.not_sent.failed"), "the link to the server did not take it");
            }
            catch (Exception e)
            {
                (why, logged) = (KilnText.T("creative.not_sent.failed"), e.Message);
            }
        }
        if (why is not null) NotQueued(req, logged!);
        return why;
    }

    private static string Unsupported => KilnText.T("creative.not_sent.unsupported");

    // ---------------------------------------------------------------------------------- the hosted world's pause ------

    /// <summary>How long without a creative tick before a hosting game's world counts as stopped (TreeNet's rule).</summary>
    internal const long StoppedMs = 300;

    /// <summary>The clock of the tick and the inbox (ms; tests).</summary>
    internal static Func<long> Clock = static () => Environment.TickCount64;

    private static long _tickAt;  // when the creative tick (Drain) last ran, by Clock

    /// <summary>Milliseconds since this game's world last ran the creative tick.</summary>
    internal static long SinceTick => Clock() - Volatile.Read(ref _tickAt);

    /// <summary>This game hosts its world and the world does not step: the pause menu of a world hosted offline stops it
    /// (kiln.log: no step for as long as Play/2 lasts), and with it the tick that runs the menu's requests. What the menu
    /// asks for then waits in the inbox and runs when the player resumes.</summary>
    internal static bool HostWorldStopped => Hosting(out _) && SinceTick > StoppedMs;

    /// <summary>The hosting player's requests still waiting for a world tick (display only; never runs them on the UI thread).</summary>
    internal static IReadOnlyList<CreativeRequest> PendingHost => Hosting(out var self) ? Inbox.HostRequests(self) : [];

    // ------------------------------------------------------------------------------------------------- kiln.log ------

    /// <summary>Where the menu's and the inbox's lines go (tests).</summary>
    internal static Action<LogLevel, string> LogSink = static (level, text) => RulesRuntime.Log(level, text);

    internal static void Note(LogLevel level, string text)
    {
        try
        {
            LogSink(level, text);
        }
        catch (Exception)
        {
            // no host (unit tests): the menu still shows it
        }
    }

    // The kinds whose refusal kiln.log already has since the menu opened (one line per kind, not one per frame of polls).
    private static readonly HashSet<CreativeAsk> NotedKinds = new();

    private static void NotQueued(CreativeRequest req, string why)
    {
        lock (NotedKinds)
            if (!NotedKinds.Add(req.Kind)) return;
        var hosting = Hosting(out _);
        Note(LogLevel.Warn, $"creative menu: {Describe(req)} not queued: {why} (hosting {(hosting ? "yes" : "no")}" +
                            (hosting ? $", last host tick {SinceTick} ms ago)" : ")"));
    }

    /// <summary>The menu opened (render thread): its state, and whether the world it asks steps, in kiln.log; the next
    /// refusals of each kind are logged again.</summary>
    internal static void MenuOpened(CreativeStateMsg? state)
    {
        lock (NotedKinds) NotedKinds.Clear();
        var access = state?.Access ?? CreativeAccess.None;
        var what = state is null ? "no state yet" : ((access & CreativeAccess.On) != 0 ? "creative on" : "creative off") +
                                                    ((access & CreativeAccess.Admin) != 0 ? ", admin" : "");
        var hosting = Hosting(out _);
        var since = SinceTick;
        Note(LogLevel.Info, $"creative menu opened: {what}, " + (!hosting ? "joined or no world" : since > StoppedMs
            ? $"hosting, world stopped {since} ms (the requests wait for it)" : "hosting, world stepping"));
    }

    /// <summary>One request as kiln.log names it ("Effect mining off", "Creative on").</summary>
    internal static string Describe(CreativeRequest r) => r.Kind switch
    {
        CreativeAsk.Effect => $"Effect {CreativeEffects.Find(r.Item)?.Name ?? "#" + r.Item.ToString(CultureInfo.InvariantCulture)} {(r.Count == 1 ? "on" : "off")}",
        CreativeAsk.Creative => r.Count != 0 ? "Creative on" : "Creative off",
        CreativeAsk.Flight => "Flight " + (Enum.IsDefined((CharacterFlightMode)r.Count) ? ((CharacterFlightMode)r.Count).ToString() : r.Count.ToString(CultureInfo.InvariantCulture)),
        CreativeAsk.Time => string.Create(CultureInfo.InvariantCulture, $"Time {r.Value:0.##} h"),
        CreativeAsk.Cycle => "Cycle " + (Enum.IsDefined((TimeCycle)r.Count) ? ((TimeCycle)r.Count).ToString() : r.Count.ToString(CultureInfo.InvariantCulture)),
        CreativeAsk.Boost => string.Create(CultureInfo.InvariantCulture, $"Boost x{r.Value:0}") + (r.Count == 1 ? "" : " (resync)"),
        CreativeAsk.Give => string.Create(CultureInfo.InvariantCulture, $"Give item 0x{r.Item:x8} x{r.Count}") + (r.Slot != 0 ? " into a backpack slot" : ""),
        CreativeAsk.Catalog => string.Create(CultureInfo.InvariantCulture, $"Catalog from {r.Count}"),
        _ => r.Kind.ToString(),
    };

    internal static bool Hosting(out EntityId self)
    {
        self = default;
        try
        {
            if (!Client.Available || !Client.IsHosting || !Client.HasLocalPlayer) return false;
            self = Client.LocalPlayer;
            return !self.IsNone;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---------------------------------------------------------------------------------------- server side ------

    private static void Drain()
    {
        Volatile.Write(ref _tickAt, Clock());
        // The handshake can finish before the local character is known. Offline worlds also
        // need this refresh without a network handshake or an already open menu.
        if (Hosting(out var host))
        {
            if (_menuHost != host)
            {
                SendState(host, CreativeServer.StateOf(host), local: true);
                _menuHost = host;
            }
        }
        else _menuHost = default;
        RetryPlaces();
        CreativeMap.Tick();
        CreativeBoost.Tick();
        Creative.FlameDefaults();  // with Creative Mode (Flame) here: Kiln's flight starts off unless the player chose it
        for (var i = 0; i < 32; i++)
        {
            (int Session, Action Action) work;
            lock (Lock)
            {
                if (!Completions.TryDequeue(out work)) break;
            }
            if (work.Session == Session)
            {
                try { work.Action(); }
                catch (Exception e) { RulesRuntime.Log(LogLevel.Warn, $"creative reply: {e.Message}"); }
            }
        }
        for (var i = 0; i < 16 && Inbox.TryDequeue(out var r); i++)
        {
            try
            {
                // Entity ids can be reused after a leave. A request belongs to the peer that sent it.
                if (r.Local)
                {
                    if (!Hosting(out var self) || self != r.Player)
                    {
                        if (!CreativeInbox.Poll(r.Req))
                            Note(LogLevel.Info, $"creative menu: {Describe(r.Req)} dropped: " +
                                                (self.IsNone ? "this game no longer hosts its world" : "the host's player changed"));
                        continue;
                    }
                }
                else if (r.Peer is not { State: NetPeerState.Ready } || !ReferenceEquals(Network.PeerOf(r.Player), r.Peer))
                {
                    if (!CreativeInbox.Poll(r.Req)) Note(LogLevel.Info, $"creative menu: {Describe(r.Req)} from player {r.Player} dropped: the player left");
                    continue;
                }
                CreativeServer.Handle(r.Player, r.Req, r.Local, Math.Max(0, Clock() - r.At));
            }
            catch (Exception e)
            {
                RulesRuntime.Log(LogLevel.Warn, $"creative menu request {r.Req.Kind} from player {r.Player}: {e.Message}");
            }
        }
    }

    // Server: a request from a player's game over kiln:creative. One the inbox's caps refuse (a flood, a tick that lags) gets
    // no answer: kiln.log says so, once a minute for each player (the menu's own polls are not worth a line).
    private static readonly Dictionary<EntityId, long> RemoteNoted = new();

    private static void Received(EntityId player, CreativeRequest m, NetPeer? peer)
    {
        var queued = Inbox.Offer(player, m, false, peer, Clock());
        if (queued is CreativeQueued.Queued or CreativeQueued.Merged || CreativeInbox.Poll(m)) return;
        var now = Clock();
        lock (RemoteNoted)
        {
            if (RemoteNoted.TryGetValue(player, out var at) && now - at < 60_000) return;
            if (RemoteNoted.Count >= 1024) RemoteNoted.Clear();
            RemoteNoted[player] = now;
        }
        Note(LogLevel.Warn, $"creative menu: {Describe(m)} from player {player} not queued: {CreativeInbox.Reason(queued)}");
    }

    internal static void Post(Action action, int session)
    {
        lock (Lock)
            if (session == _session && Completions.Count < 1024) Completions.Enqueue((session, action));
    }

    internal static void WorldClosed()
    {
        int dropped;
        lock (Lock)
        {
            _menuHost = default;
            Interlocked.Increment(ref _session);
            Completions.Clear();
            dropped = Inbox.Clear();
            PlacePending.Clear();
            _placeChecked = 0;
            lock (RemoteNoted) RemoteNoted.Clear();
        }
        if (dropped > 0) Note(LogLevel.Info, $"creative menu: {dropped} request(s) of the host's dropped: the world closed before it ran them");
        CreativeMap.Reset();  // a hosting game's world closed: its own map reveal goes back to the game's until the next load
        CreativeBoost.Reset();
    }

    // Client: the server said which world and character this game plays (the map reveal and the glider boost strength
    // are kept by them).
    private static void Placed(CreativePlace place)
    {
        CreativeMap.OnPlace(place);
        CreativeBoost.OnPlace(place);
    }

    /// <summary>Server: the answer goes to the player's game (or straight to the hosting game's own menu).</summary>
    public static void SendState(EntityId player, CreativeStateMsg m, bool local)
    {
        SendPlace(player, local);
        if (local || IsHost(player)) CreativeMenu.OnState(m);
        else Send(player, m);
    }

    // Which world and character the player plays, before every state (the map reveal is kept by them). Not known yet
    // (the character's record not read, a hosted world before its load): sent again when it is (Drain, up to a minute).
    private static readonly Dictionary<EntityId, (bool Local, long Until)> PlacePending = new();
    private static long _placeChecked;
    internal static Func<long> PlaceClock = static () => Environment.TickCount64;

    internal static void PeerLeft(EntityId player)
    {
        lock (Lock) PlacePending.Remove(player);
        Creative.ForgetMap(player);
    }

    // Map reveal is independent of creative mode, so a closed menu must still learn that access was revoked.
    private static void RefreshAccess()
    {
        foreach (var peer in Network.Peers)
            if (peer.State == NetPeerState.Ready) PushAccess(peer.Player, false);
        if (Hosting(out var host)) PushAccess(host, true);
    }

    private static void PushAccess(EntityId player, bool local)
    {
        try { SendState(player, CreativeServer.StateOf(player), local); }
        catch (Exception) { /* the world or peer left */ }
    }

    private static void SendPlace(EntityId player, bool local)
    {
        var place = CreativeServer.PlaceOf(player);
        lock (Lock)
        {
            if (!place.Known)
            {
                if (PlacePending.Count < 1024) PlacePending.TryAdd(player, (local, PlaceClock() + 60_000));
                return;
            }
            PlacePending.Remove(player);
        }
        if (local || IsHost(player)) Placed(place);
        else Send(player, place);
    }

    private static void RetryPlaces()
    {
        var now = PlaceClock();
        if (now - _placeChecked < 1000) return;
        _placeChecked = now;
        (EntityId Player, bool Local)[] due;
        lock (Lock)
        {
            if (PlacePending.Count == 0) return;
            foreach (var gone in PlacePending.Where(p => now >= p.Value.Until).Select(p => p.Key).ToArray()) PlacePending.Remove(gone);
            due = PlacePending.Select(p => (p.Key, p.Value.Local)).ToArray();
        }
        foreach (var (player, local) in due)
        {
            try
            {
                if (local ? !Hosting(out var self) || self != player : Network.PeerOf(player) is not { State: NetPeerState.Ready })
                {
                    PeerLeft(player);
                    continue;
                }
                // Deliver fresh access with a late identity too; an unknown identity keeps its original deadline.
                if (CreativeServer.PlaceOf(player).Known) SendState(player, CreativeServer.StateOf(player), local);
            }
            catch (Exception)
            {
                PeerLeft(player);
            }
        }
    }

    public static void SendReply(EntityId player, CreativeReplyMsg m, bool local)
    {
        if (local || IsHost(player)) CreativeMenu.OnReply(m);
        else Send(player, m);
    }

    public static void SendCatalog(EntityId player, CreativeCatalogMsg m, bool local)
    {
        if (local || IsHost(player)) CreativeMenu.OnCatalog(m);
        else Send(player, m);
    }

    public static void SendFound(EntityId player, CreativeFoundMsg m, bool local)
    {
        if (local || IsHost(player)) CreativeMenu.OnFound(m);
        else Send(player, m);
    }

    public static void SendBackpack(EntityId player, CreativeBackpackMsg m, bool local)
    {
        if (local || IsHost(player)) CreativeMenu.OnBackpack(m);
        else Send(player, m);
    }

    private static bool IsHost(EntityId player) => Hosting(out var self) && self == player;

    private static void Send<T>(EntityId player, T m) where T : notnull
    {
        var ch = _channel;
        if (ch is null) return;
        try
        {
            ch.SendTo(player, m);
        }
        catch (Exception)
        {
            // the player left
        }
    }
}

/// <summary>What became of a request offered to the inbox.</summary>
internal enum CreativeQueued : byte
{
    /// <summary>Queued.</summary>
    Queued,
    /// <summary>Queued in the place of an earlier request of the same control (the host's own, still waiting).</summary>
    Merged,
    /// <summary>Not a request the server runs.</summary>
    Invalid,
    /// <summary>The inbox holds 128 players' requests (or the host's own 64).</summary>
    Full,
    /// <summary>The server keeps 1,024 players' counts.</summary>
    Players,
    /// <summary>The player has 4 requests waiting.</summary>
    Pending,
    /// <summary>The player asked 64 times in a second.</summary>
    Rate,
    /// <summary>The player asked for the found items again within 2 s.</summary>
    Found,
}

// Keep both memory use and tick work bounded even when a modified client floods an optional channel. Peer identity
// is retained until dispatch; no field in CreativeRequest can select another player.
// The hosting game's own requests are its player's presses, never a flood: they are not capped like a remote player's
// (4 waiting, 64 a second), which the menu's own polls fill while the pause menu stops the world. They wait apart, one
// per control: a newer request of the same control (the same power's switch, creative mode, flight, the time, the
// cycle, the boost strength, a take, the state or catalogue poll) takes the older one's place at the end, so what the
// player pressed while the world was stopped runs when it resumes, the last press of each control, in the order of
// those last presses, except that a final enable precedes work that needs Creative on (a final disable stays last).
internal sealed class CreativeInbox
{
    internal readonly record struct Entry(EntityId Player, CreativeRequest Req, bool Local, NetPeer? Peer, long At = 0);
    private const int MaxQueued = 128, MaxHost = 64;
    private readonly Queue<Entry> _queue = new();
    private readonly List<Entry> _host = new();
    private readonly Dictionary<EntityId, (long Since, int Requests, int Pending, long FoundAt)> _players = new();
    internal int Count { get { lock (_queue) return _queue.Count + _host.Count; } }

    /// <summary>A request the menu makes on its own (its state, the catalogue, found items, the backpack, the map reveal's
    /// report, a boost resync): no answer is waited for, and dropping one is not news.</summary>
    internal static bool Poll(CreativeRequest r) => r.Kind is CreativeAsk.State or CreativeAsk.Catalog or CreativeAsk.Found or
        CreativeAsk.Backpack or CreativeAsk.Map || r.Kind == CreativeAsk.Boost && r.Count == 0;

    /// <summary>Why a request was not queued, for kiln.log.</summary>
    internal static string Reason(CreativeQueued q) => q switch
    {
        CreativeQueued.Invalid => "not a valid request",
        CreativeQueued.Full => "the inbox is full",
        CreativeQueued.Players => "the server counts 1,024 players already",
        CreativeQueued.Pending => "4 requests already waiting",
        CreativeQueued.Rate => "64 requests in the last second",
        CreativeQueued.Found => "found items asked again within 2 s",
        _ => "queued",
    };

    public bool Enqueue(EntityId player, CreativeRequest req, bool local, NetPeer? peer = null, long? at = null) =>
        Offer(player, req, local, peer, at ?? Environment.TickCount64) is CreativeQueued.Queued or CreativeQueued.Merged;

    public CreativeQueued Offer(EntityId player, CreativeRequest req, bool local, NetPeer? peer, long now)
    {
        if (player.IsNone || !Enum.IsDefined(req.Kind) ||
            (req.Kind == CreativeAsk.Give && !CreativeGiveOptions.Valid(req.Options)) ||
            (req.Kind == CreativeAsk.Effect && !CreativeNet.ValidEffectRequest(req)) ||
            (req.Kind == CreativeAsk.Map && !CreativeNet.ValidMapReport(req)) ||
            (req.Kind == CreativeAsk.Boost && !CreativeNet.ValidBoostRequest(req))) return CreativeQueued.Invalid;
        lock (_queue)
        {
            if (local) return OfferHost(player, req, now);
            if (_queue.Count >= MaxQueued) return CreativeQueued.Full;
            if (_players.Count >= 1024)
                foreach (var p in _players.Where(p => p.Value.Pending == 0 && now - p.Value.Since >= 2000).Select(p => p.Key).ToArray())
                    _players.Remove(p);
            if (!_players.TryGetValue(player, out var s))
            {
                if (_players.Count >= 1024) return CreativeQueued.Players;
                s = (now, 0, 0, long.MinValue / 2);
            }
            if (now - s.Since >= 1000) s = (now, 0, s.Pending, s.FoundAt);
            if (s.Pending >= 4) return CreativeQueued.Pending;
            if (s.Requests >= 64) return CreativeQueued.Rate;
            if (req.Kind == CreativeAsk.Found && now - s.FoundAt < 2000) return CreativeQueued.Found;
            _players[player] = (s.Since, s.Requests + 1, s.Pending + 1, req.Kind == CreativeAsk.Found ? now : s.FoundAt);
            _queue.Enqueue(new(player, req, false, peer, now));
            return CreativeQueued.Queued;
        }
    }

    // the host's own request (under the lock): one waiting per control, the newest at the end
    private CreativeQueued OfferHost(EntityId player, CreativeRequest req, long now)
    {
        var merged = false;
        for (var i = 0; i < _host.Count; i++)
        {
            var e = _host[i];
            if (e.Player != player || !SameControl(e.Req, req)) continue;
            // a boost pick the slider asked an answer for keeps asking for it when a quiet resync of the game follows
            if (req.Kind == CreativeAsk.Boost && e.Req.Count == 1) req = req with { Count = 1 };
            _host.RemoveAt(i);
            merged = true;
            break;
        }
        if (!merged && _host.Count >= MaxHost) return CreativeQueued.Full;
        // Enabling is a prerequisite, not an independent last-write-wins control. Moving a repeated enable behind a
        // power/flight/boost/take would refuse that press on resume. A final disable still runs last, after earlier work.
        var before = req.Kind == CreativeAsk.Creative && req.Count != 0
            ? _host.FindIndex(e => e.Player == player && e.Req.Kind is CreativeAsk.Effect or CreativeAsk.Flight or CreativeAsk.Boost or CreativeAsk.Give or CreativeAsk.Backpack)
            : -1;
        _host.Insert(before < 0 ? _host.Count : before, new(player, req, true, null, now));
        return merged ? CreativeQueued.Merged : CreativeQueued.Queued;
    }

    /// <summary>Whether <paramref name="b"/> is the same control as <paramref name="a"/>: the same kind, and for a power's
    /// switch the same power.</summary>
    internal static bool SameControl(CreativeRequest a, CreativeRequest b) =>
        a.Kind == b.Kind && (a.Kind != CreativeAsk.Effect || a.Item == b.Item);

    internal IReadOnlyList<CreativeRequest> HostRequests(EntityId player)
    {
        lock (_queue) return _host.Where(e => e.Player == player).Select(e => e.Req).ToArray();
    }

    public bool TryDequeue(out Entry entry)
    {
        lock (_queue)
        {
            if (_host.Count > 0)
            {
                entry = _host[0];
                _host.RemoveAt(0);
                return true;
            }
            if (!_queue.TryDequeue(out entry)) return false;
            var s = _players[entry.Player];
            _players[entry.Player] = (s.Since, s.Requests, s.Pending - 1, s.FoundAt);
            return true;
        }
    }

    /// <summary>Empties the inbox; answers how many of the host's own requests that were not polls it dropped.</summary>
    public int Clear()
    {
        lock (_queue)
        {
            var dropped = _host.Count(e => !Poll(e.Req));
            _queue.Clear();
            _host.Clear();
            _players.Clear();
            return dropped;
        }
    }
}
