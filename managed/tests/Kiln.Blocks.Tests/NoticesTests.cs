// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Blocks.Tests;

/// <summary>Notices (Kiln.Blocks, since mod API 0.2.30) without a game: where a player's notice goes (the host's own screen,
/// a Kiln client, chat, nowhere), the per-player limit, the text, and the client's own limit on what a server sends.</summary>
public sealed class NoticesTests
{
    private sealed class World
    {
        public long Now = 50_000;
        public EntityId Host = new(1), Joined = new(2), Vanilla = new(3), Gone = new(9);
        public EntityId Old = new(4);  // a joined player whose Kiln is 0.2.0-dev.31.34: it knows the places up to TopCenter
        public bool HostDraws = true, SendWorks = true, ChatWorks = true;
        public readonly List<string> Toasts = [], Sent = [], Chat = [];
        public readonly List<NoticePlace> Places = [];
        public bool LastWasSaveWarning;

        public NoticeEngine Engine() => new()
        {
            Clock = () => Now,
            IsLocalDrawable = p => HostDraws && p == Host,
            HasChannel = p => p == Joined || p == Old,
            InGame = p => p == Host || p == Joined || p == Vanilla || p == Old,
            PeerPlaces = p => p == Old ? NoticePlace.TopCenter : NoticePlace.Banner,
            ToastHere = (t, _, _, place) =>
            {
                Toasts.Add(t);
                Places.Add(place);
            },
            Send = (p, msg) =>
            {
                if (SendWorks)
                {
                    LastWasSaveWarning = msg.SaveWarning;
                    Sent.Add($"{p.Value}:{msg.Text}");
                    Places.Add((NoticePlace)msg.Place);
                }
                return SendWorks;
            },
            Tell = (p, t) =>
            {
                if (ChatWorks) Chat.Add($"{p.Value}:{t}");
                return ChatWorks;
            },
        };
    }

    [Fact]
    public void AWorldThatCannotSaveWarnsTheHostKilnAndChatEvenAfterABurst()
    {
        var w = new World();
        var engine = w.Engine();
        for (var i = 0; i < Notices.PerPlayerBurst; i++) engine.Show(w.Joined, "mod", ToastKind.Info, 5, true);
        Assert.False(engine.Show(w.Joined, "more", ToastKind.Info, 5, true).Ok);
        Assert.False(w.LastWasSaveWarning);
        w.Sent.Clear();
        var warning = new WorldSaveWarning(new WorldSavingStoppedEvent(DateTimeOffset.UnixEpoch, "unsafe"), 0);
        warning.Tell(0, [.. new[] { w.Host, w.Joined, w.Vanilla }.Select(id => new Player { Entity = id, State = PlayerState.InGame })], engine.SaveWarning);
        var text = Assert.Single(w.Toasts);
        Assert.Contains("00:00:00 UTC", text);
        Assert.Equal("2:" + text, Assert.Single(w.Sent));
        Assert.True(w.LastWasSaveWarning);
        Assert.All(text.Split('\n'), line => Assert.InRange(line.Length, 1, 55));
        Assert.Equal("3:" + text.Replace('\n', ' '), Assert.Single(w.Chat));
        Assert.Equal(NoticePlace.TopCenter, w.Places[^1]);
        w.SendWorks = false;
        Assert.True(engine.SaveWarning(w.Joined, text));
        Assert.Equal("2:" + text.Replace('\n', ' '), w.Chat[^1]);
    }

    [Fact]
    public void TheHostsOwnPlayerSeesItAtOnceAJoinedKilnPlayerGetsItAndAVanillaPlayerGetsChat()
    {
        var w = new World();
        var n = w.Engine();
        var host = n.Show(w.Host, "Cade is waiting at the saw", ToastKind.Info, 5, chatFallback: true);
        Assert.Equal((true, NoticeDelivery.Shown), (host.Ok, host.Delivery));
        Assert.Equal(["Cade is waiting at the saw"], w.Toasts);
        var joined = n.Show(w.Joined, "hello", ToastKind.Success, 5, true);
        Assert.Equal(NoticeDelivery.Sent, joined.Delivery);
        Assert.Equal(["2:hello"], w.Sent);
        var vanilla = n.Show(w.Vanilla, "two\nlines", ToastKind.Warning, 5, true);
        Assert.Equal(NoticeDelivery.Chat, vanilla.Delivery);
        Assert.Equal(["3:two lines"], w.Chat);  // chat takes one line
        Assert.Null(vanilla.Reason);
    }

    [Fact]
    public void WithoutChatAPlayerWhoseGameDrawsNoNoticesGetsNothingAndTheResultSaysWhy()
    {
        var w = new World();
        var n = w.Engine();
        var r = n.Show(w.Vanilla, "x", ToastKind.Info, 5, chatFallback: false);
        Assert.False(r.Ok);
        Assert.Equal(NoticeDelivery.None, r.Delivery);
        Assert.StartsWith("NoNoticeClient:", r.Reason);
        Assert.Empty(w.Chat);
        // the host without Kiln's overlay (an unsupported renderer) is such a player too
        w.HostDraws = false;
        Assert.Equal(NoticeDelivery.Chat, n.Show(w.Host, "y", ToastKind.Info, 5, true).Delivery);
        Assert.Empty(w.Toasts);
        // a send that did not go out falls back like a vanilla player
        w.SendWorks = false;
        Assert.Equal(NoticeDelivery.Chat, n.Show(w.Joined, "z", ToastKind.Info, 5, true).Delivery);
        w.ChatWorks = false;
        var none = n.Show(w.Joined, "z", ToastKind.Info, 5, true);
        Assert.StartsWith("NotDelivered:", none.Reason);
    }

    [Fact]
    public void APlayerNotInTheWorldIsARefusalNotAnException()
    {
        var w = new World();
        var n = w.Engine();
        var r = n.Show(w.Gone, "x", ToastKind.Info, 5, true);
        Assert.False(r.Ok);
        Assert.StartsWith("NotInGame:", r.Reason);
        Assert.StartsWith("NotInGame:", n.Show(EntityId.None, "x", ToastKind.Info, 5, true).Reason);
        IKilnResult result = r;
        Assert.False(result.Ok);
    }

    [Fact]
    public void EachPlayerGetsAtMostABurstInTheWindow()
    {
        var w = new World();
        var n = w.Engine();
        for (var i = 0; i < Notices.PerPlayerBurst; i++) Assert.True(n.Show(w.Host, $"n{i}", ToastKind.Info, 5, true).Ok);
        var over = n.Show(w.Host, "too many", ToastKind.Info, 5, true);
        Assert.StartsWith("Throttled:", over.Reason);
        Assert.True(n.Show(w.Joined, "another player", ToastKind.Info, 5, true).Ok);  // per player
        w.Now += (long)Notices.PerPlayerWindow.TotalMilliseconds;
        Assert.True(n.Show(w.Host, "later", ToastKind.Info, 5, true).Ok);
        // a refused notice does not count: a player whose game draws none is not throttled by the tries
        var k = w.Engine();
        for (var i = 0; i < 10; i++) k.Show(w.Vanilla, "x", ToastKind.Info, 5, chatFallback: false);
        Assert.True(k.Show(w.Vanilla, "x", ToastKind.Info, 5, chatFallback: true).Ok);
    }

    [Fact]
    public void RoutingNamesWhatShowWouldDo()
    {
        var w = new World();
        var n = w.Engine();
        Assert.Equal(NoticeDelivery.Shown, n.Route(w.Host));
        Assert.Equal(NoticeDelivery.Sent, n.Route(w.Joined));
        Assert.Equal(NoticeDelivery.Chat, n.Route(w.Vanilla));
        Assert.Equal(NoticeDelivery.None, n.Route(EntityId.None));
    }

    [Theory]
    [InlineData("  hello  ", "hello")]
    [InlineData("a\tb\u0007c", "abc")]
    [InlineData("1\n2\n3\n4\n5\n6", "1\n2\n3\n456")]
    [InlineData("line\r\nnext", "line\nnext")]
    public void TheTextIsCleanedAsItGoesOut(string text, string clean) => Assert.Equal(clean, NoticeText.Clean(text));

    [Fact]
    public void AnEmptyOrTooLongTextIsABadArgument()
    {
        Assert.Throws<ArgumentException>(() => NoticeText.Clean(""));
        Assert.Throws<ArgumentException>(() => NoticeText.Clean(" \n\t "));
        Assert.Throws<ArgumentException>(() => NoticeText.Clean(new string('x', Notices.MaxTextBytes + 1)));
        Assert.Equal(Notices.MaxTextBytes, NoticeText.Clean(new string('x', Notices.MaxTextBytes)).Length);
        Assert.Throws<ArgumentException>(() => NoticeText.Clean(new string('é', Notices.MaxTextBytes / 2 + 1)));  // bytes, not characters
    }

    [Fact]
    public void AStopWarningSurvivesTheNoticeWireAfterAnOrdinaryBurst()
    {
        // The old channel reads through the place. Only the warning has a final flag.
        var bytes = new NetWriter().String("saving stopped").Byte((byte)ToastKind.Warning).UInt16(200)
            .Byte((byte)NoticePlace.TopCenter).Byte(1).ToArray();
        var reader = new NetReader(bytes);
        var stop = NoticeWire.Decode(ref reader);
        var frame = new NetWriter();
        NoticeWire.Encode(stop, frame);
        Assert.Equal(bytes, frame.ToArray());
        var limit = new NoticeLimiter(NoticeChannel.ClientBurst, NoticeChannel.ClientWindowMs);
        for (var i = 0; i < NoticeChannel.ClientBurst; i++) Assert.True(limit.Admit(0));
        Assert.False(limit.Admit(0));
        Assert.True(limit.Admit(0, stop.SaveWarning));
        Assert.False(limit.Admit(1, stop.SaveWarning));
        Assert.True(limit.Admit(NoticeChannel.ClientWindowMs, stop.SaveWarning));
    }

    [Fact]
    public void AClientDrawsAtMostItsBurstOfAServersNotices()
    {
        var l = new NoticeLimiter(NoticeChannel.ClientBurst, NoticeChannel.ClientWindowMs);
        for (var i = 0; i < NoticeChannel.ClientBurst; i++) Assert.True(l.Admit(1000));
        Assert.False(l.Admit(1001));
        Assert.Equal(1, l.Dropped);
        Assert.True(l.Admit(1000 + NoticeChannel.ClientWindowMs));
    }

    [Fact]
    public void TheResultSaysHowItWent()
    {
        Assert.Equal("notice to 7: Sent", new NoticeResult(new EntityId(7), NoticeDelivery.Sent, "ignored").ToString());
        var no = new NoticeResult(new EntityId(7), NoticeDelivery.None, null);
        Assert.Equal("not delivered", no.Reason);
    }

    // Living Legends #33 (since 0.2.0-dev.31.34): where the notice shows. The host's own screen and a joined Kiln player
    // get the place; without one it is Kiln's toast corner, bottom right, as before.
    [Fact]
    public void ThePlaceGoesToTheHostsScreenAndToAJoinedPlayer()
    {
        var w = new World();
        var n = w.Engine();
        n.Show(w.Host, "a", ToastKind.Info, 5, true, NoticePlace.TopCenter);
        n.Show(w.Joined, "b", ToastKind.Info, 5, true, NoticePlace.TopLeft);
        n.Show(w.Joined, "c", ToastKind.Info, 5, true);
        Assert.Equal([NoticePlace.TopCenter, NoticePlace.TopLeft, NoticePlace.BottomRight], w.Places);
    }

    // kiln:notice stays version 1: the place is one byte after the v1 fields. A 0.2.0-dev.31.33 client reads the v1
    // fields and leaves the byte (its corner, as before); a v1 frame of an older server reads as bottom right.
    [Fact]
    public void ThePlaceRidesAfterTheVersion1FieldsAndOlderPeersKeepTheCorner()
    {
        var w = new NetWriter();
        NoticeWire.Encode(new NoticeMsg("hi", (byte)ToastKind.Warning, 50, (byte)NoticePlace.TopLeft), w);
        var bytes = w.ToArray();
        var old = new NetReader(bytes);  // 0.2.0-dev.31.33's decode
        Assert.Equal(("hi", (byte)ToastKind.Warning, (ushort)50), (old.String(Notices.MaxTextBytes), old.Byte(), old.UInt16()));
        var r = new NetReader(bytes);
        Assert.Equal(NoticePlace.TopLeft, NoticeWire.PlaceOf(NoticeWire.Decode(ref r)));
        var v1 = new NetWriter().String("hi").Byte(0).UInt16(50).ToArray();
        var r1 = new NetReader(v1);
        Assert.Equal(NoticePlace.BottomRight, NoticeWire.PlaceOf(NoticeWire.Decode(ref r1)));
        Assert.Equal(NoticePlace.BottomRight, NoticeWire.PlaceOf(new NoticeMsg("x", 0, 10, 200)));  // a place this Kiln does not know
    }

    [Fact]
    public void ThePlaceHasCallsOfItsOwnAndTheOlderCallsStayAsTheyWere()
    {
        Func<EntityId, string, ToastKind, double, bool, NoticeResult> show = Notices.Show;
        Func<EntityId, string, NoticePlace, ToastKind, double, bool, NoticeResult> showAt = Notices.ShowAt;
        Func<string, ToastKind, double, bool, int> all = Notices.ShowAll;
        Func<string, NoticePlace, ToastKind, double, bool, int> allAt = Notices.ShowAllAt;
        Assert.NotNull(show);
        Assert.NotNull(showAt);
        Assert.NotNull(all);
        Assert.NotNull(allAt);
        Assert.Equal(0, (int)NoticePlace.BottomRight);  // the default on the wire
    }

    // Living Legends #41 (since 0.2.0-dev.31.35): the game's own HUD. GameLine is a line in the column of the game's
    // +XP line, Banner a centre message like its LEVEL UP!; both come after TopCenter, so a place byte of 0.2.0-dev.31.34
    // keeps its meaning.
    [Fact]
    public void TheGamesOwnHudPlacesComeAfterTopCenter()
    {
        Assert.Equal(5, (int)NoticePlace.GameLine);
        Assert.Equal(6, (int)NoticePlace.Banner);
        Assert.Equal(NoticePlace.Banner, NoticeWire.LastPlace);
        Assert.Equal(NoticePlace.GameLine, NoticeWire.PlaceOf(new NoticeMsg("x", 0, 10, 5)));
        Assert.Equal(NoticePlace.Banner, NoticeWire.PlaceOf(new NoticeMsg("x", 0, 10, 6)));
        Assert.Equal(NoticePlace.BottomRight, NoticeWire.PlaceOf(new NoticeMsg("x", 0, 10, 7)));
    }

    // A 0.2.0-dev.31.34 client draws a place byte it does not know in the bottom right corner (its PlaceOf), so the
    // server sends such a client TopCenter for the game's HUD places: the fallback a 0.2.0-dev.31.35 client uses where
    // its game cannot draw them either.
    [Fact]
    public void AnOlderKilnClientGetsTopCenterForTheHudPlacesAndEveryOtherPlaceAsItIs()
    {
        var w = new World();
        var n = w.Engine();
        n.Show(w.Joined, "a", ToastKind.Info, 5, true, NoticePlace.GameLine);
        n.Show(w.Joined, "b", ToastKind.Info, 5, true, NoticePlace.Banner);
        n.Show(w.Old, "c", ToastKind.Info, 5, true, NoticePlace.GameLine);
        n.Show(w.Old, "d", ToastKind.Info, 5, true, NoticePlace.Banner);
        n.Show(w.Old, "e", ToastKind.Info, 5, true, NoticePlace.TopLeft);
        Assert.Equal([NoticePlace.GameLine, NoticePlace.Banner, NoticePlace.TopCenter, NoticePlace.TopCenter, NoticePlace.TopLeft], w.Places);
        // the host's own screen gets the place: this game decides what it can draw (NoticeLocal)
        n.Show(w.Host, "f", ToastKind.Info, 5, true, NoticePlace.GameLine);
        Assert.Equal(NoticePlace.GameLine, w.Places[^1]);
    }

    [Theory]
    [InlineData(NoticePlace.GameLine, NoticePlace.Banner, NoticePlace.GameLine)]
    [InlineData(NoticePlace.Banner, NoticePlace.Banner, NoticePlace.Banner)]
    [InlineData(NoticePlace.GameLine, NoticePlace.TopCenter, NoticePlace.TopCenter)]
    [InlineData(NoticePlace.Banner, NoticePlace.TopCenter, NoticePlace.TopCenter)]
    [InlineData(NoticePlace.TopRight, NoticePlace.TopCenter, NoticePlace.TopRight)]
    [InlineData(NoticePlace.BottomRight, NoticePlace.BottomRight, NoticePlace.BottomRight)]
    [InlineData(NoticePlace.GameLine, NoticePlace.BottomRight, NoticePlace.BottomRight)]
    public void ThePlaceSentIsOneThePeerKnows(NoticePlace place, NoticePlace known, NoticePlace sent) =>
        Assert.Equal(sent, NoticeWire.ForPeer(place, known));

    // The client says in kiln.net's handshake which places it knows (property kiln.notice.places, the highest value);
    // a client without the property is 0.2.0-dev.31.34 or older.
    [Theory]
    [InlineData(null, NoticePlace.TopCenter)]
    [InlineData("6", NoticePlace.Banner)]
    [InlineData("5", NoticePlace.GameLine)]
    [InlineData("9", NoticePlace.Banner)]    // a later Kiln with more places: what this one knows
    [InlineData("x", NoticePlace.TopCenter)]
    [InlineData("-1", NoticePlace.TopCenter)]
    public void TheHandshakeSaysWhichPlacesAClientKnows(string? value, NoticePlace known)
    {
        var props = new Dictionary<string, string>();
        if (value is not null) props[NoticeChannel.PlacesProperty] = value;
        Assert.Equal(known, NoticeChannel.PlacesOf(props));
        Assert.Equal("6", NoticeChannel.PlacesValue());
        Assert.Equal("kiln.notice.places", NoticeChannel.PlacesProperty);
    }

    // On the wire to an older client a HUD place is the TopCenter byte its decoder knows.
    [Fact]
    public void AnOlderClientDecodesTheFallbackItKnows()
    {
        var w = new NetWriter();
        NoticeWire.Encode(new NoticeMsg("Cade waits", 0, 50, (byte)NoticeWire.ForPeer(NoticePlace.GameLine, NoticePlace.TopCenter)), w);
        var r = new NetReader(w.ToArray());
        var m = NoticeWire.Decode(ref r);
        Assert.Equal((byte)NoticePlace.TopCenter, m.Place);
        Assert.True(m.Place <= (byte)NoticePlace.TopCenter);  // 0.2.0-dev.31.34's enum ends at TopCenter
    }

    private sealed class Screen
    {
        public uint Ready = NoticeHud.Lines | NoticeHud.Banner;
        public bool Accept = true;
        public readonly List<string> Lines = [], Banners = [], Toasts = [];
        public readonly List<uint> Tenths = [];
        public readonly List<NoticePlace> ToastPlaces = [];

        public NoticeLocal Local() => new()
        {
            Ready = () => Ready,
            PostLine = (t, tenths) =>
            {
                if (!Accept) return false;
                Lines.Add(t);
                Tenths.Add(tenths);
                return true;
            },
            PostBanner = t =>
            {
                if (!Accept) return false;
                Banners.Add(t);
                return true;
            },
            Toast = (t, _, _, at) =>
            {
                Toasts.Add(t);
                ToastPlaces.Add(at);
            },
        };
    }

    [Fact]
    public void ThisGameDrawsTheHudPlacesItselfWhenItCanAndTopCenterOtherwise()
    {
        var s = new Screen();
        var l = s.Local();
        Assert.Equal(NoticePlace.GameLine, l.Show("Quest\nXP +50", ToastKind.Info, 8, NoticePlace.GameLine));
        Assert.Equal(NoticePlace.Banner, l.Show("Marshall's caravan arrives", ToastKind.Success, 5, NoticePlace.Banner));
        Assert.Equal(["Quest\nXP +50"], s.Lines);
        Assert.Equal([80u], s.Tenths);
        Assert.Equal(["Marshall's caravan arrives"], s.Banners);
        Assert.Empty(s.Toasts);
        // the game's hooks did not resolve (another game build), or a kind faulted: Kiln's toast at the top
        s.Ready = NoticeHud.Banner;
        Assert.Equal(NoticePlace.TopCenter, l.Show("a line", ToastKind.Info, 5, NoticePlace.GameLine));
        s.Ready = 0;
        Assert.Equal(NoticePlace.TopCenter, l.Show("a banner", ToastKind.Info, 5, NoticePlace.Banner));
        // the game's HUD is full (eight wait) or the text store said no
        s.Ready = NoticeHud.Lines | NoticeHud.Banner;
        s.Accept = false;
        Assert.Equal(NoticePlace.TopCenter, l.Show("full", ToastKind.Info, 5, NoticePlace.GameLine));
        Assert.Equal(["a line", "a banner", "full"], s.Toasts);
        Assert.Equal([NoticePlace.TopCenter, NoticePlace.TopCenter, NoticePlace.TopCenter], s.ToastPlaces);
        // the other places stay Kiln's toast
        Assert.Equal(NoticePlace.TopLeft, l.Show("corner", ToastKind.Info, 5, NoticePlace.TopLeft));
        Assert.Equal(NoticePlace.TopLeft, s.ToastPlaces[^1]);
        Assert.Single(s.Lines);
    }

    [Fact]
    public void TheHudPlacesUseTheGamesTimeLimits()
    {
        var s = new Screen();
        var l = s.Local();
        l.Show("one second", ToastKind.Info, 1, NoticePlace.GameLine);
        l.Show("thirty", ToastKind.Info, 30, NoticePlace.GameLine);
        l.Show("odd", ToastKind.Info, 2.46, NoticePlace.GameLine);
        Assert.Equal([10u, 300u, 25u], s.Tenths);
    }
}
