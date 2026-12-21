// SPDX-License-Identifier: MIT
// The server's per-recipient decision for rich lines (GitHub issue 44 phase 2, DESIGN 4.1): a rich peer gets the RichLine on
// kiln:chatlines and then the line with tag2 = its id; a vanilla peer (and a Kiln without rich chat, an older kiln-chat.dll,
// the server's "rich": false) gets byte for byte the line Chat.Tell(string) sends, tag2 0. The channel through Kiln.Network's
// real engine over a loopback (Caps sets a peer's features; the RichLine goes to that peer only), and a hosted world's own
// player in-process.
using Xunit;

namespace Kiln.Api.Tests;

public sealed class ChatRichServerTests : KilnTest
{
    private sealed class FakeLines(bool canTag = true) : ChatRichSend.ILineOut
    {
        public readonly List<(uint To, string Line, uint Tag2)> Calls = [];
        public bool CanTag { get; } = canTag;

        public int Send(uint to, string line, out uint delivered)
        {
            Calls.Add((to, line, 0));
            delivered = 1;
            return 0;
        }

        public int SendTagged(uint to, string line, uint tag2, out uint delivered)
        {
            Calls.Add((to, line, tag2));
            delivered = 1;
            return 0;
        }
    }

    private sealed class FakeNet : ChatRichSend.IRichOut
    {
        public readonly Dictionary<EntityId, ChatClientFeatures> Features = new();
        public readonly List<(EntityId To, byte[] Body)> Delivered = [];
        public bool Refuse;
        private uint _n;
        ChatClientFeatures ChatRichSend.IRichOut.Features(EntityId p) => Features.GetValueOrDefault(p);

        public bool Deliver(EntityId player, byte[] body)
        {
            if (Refuse) return false;
            Delivered.Add((player, body));
            return true;
        }

        public uint NextId() => 0x80000000u | ++_n;
    }

    private static readonly EntityId Rich = new(5), Vanilla = new(6);
    private readonly FakeNet _net = new();

    public ChatRichServerTests()
    {
        ChatConfig.ResetForTests();
        Chat.ResetRichForTests();
        Chat.ServerPrefix = "[Server] ";
        _net.Features[Rich] = ChatClientFeatures.Rich | ChatClientFeatures.LineColor;
    }

    public override void Dispose()
    {
        Chat.ResetRichForTests();
        ChatConfig.ResetForTests();
        ChatLinesNetwork.ResetForTests();
        base.Dispose();
    }

    private static ChatText Line() =>
        ChatText.Parse("<gold><b>[Loot]</b></gold> You found <click:run:'/loot claim'><hover:'Claim it'>a chest</hover></click>!");

    private List<ChatRichSend.Sent> Tell(FakeLines o, EntityId to, ChatText t, string? owner = null, bool rich = true) =>
        ChatRichSend.Tell(o, _net, to, t, ChatLineCategory.Mod, owner, rich);

    [Fact]
    public void A_rich_peer_gets_the_pieces_first_then_the_line_with_its_id_as_tag2()
    {
        var o = new FakeLines();
        var sent = Tell(o, Rich, Line(), "loot-mod");
        var (to, body) = Assert.Single(_net.Delivered);
        Assert.Equal(Rich, to);
        var line = ChatLinesCodec.Read(body);
        Assert.Equal((0x80000001u, ChatLineCategory.Mod, "loot-mod"), (line.Id, line.Category, line.Owner));
        Assert.Equal("[Server] [Loot] You found a chest!", line.Root.Plain);
        Assert.Equal(new[] { (5u, "[Server] [Loot] You found a chest! (/loot claim)", 0x80000001u) }, o.Calls);
        Assert.Equal(0x80000001u, Assert.Single(sent).Tag2);
    }

    [Fact]
    public void A_vanilla_peer_gets_exactly_the_line_a_string_tell_sends_tag2_0_and_no_pieces()
    {
        Chat.ServerPrefix = "[Server] ";
        foreach (var markup in new[] { "plain words", "<red>red</red> and <b>bold</b>", "  trailing spaces  ", "<key:kiln.commands> x",
                     new string('w', 1000) + "<b>" + new string('é', 20) + "</b>" })
        {
            var o = new FakeLines();
            var t = ChatText.Parse(markup);
            Tell(o, Vanilla, t);
            Assert.Empty(_net.Delivered);
            // what Chat.Tell(player, t.Plain) sends: Chat.Lines(ServerPrefix, text), the same bytes
            var expected = Chat.Lines(Chat.ServerPrefix, t.Plain).Select(l => (Vanilla.Value, l, 0u)).ToList();
            Assert.Equal(expected, o.Calls);
            Assert.Equal(expected.Select(e => System.Text.Encoding.UTF8.GetBytes(e.l)), o.Calls.Select(c => System.Text.Encoding.UTF8.GetBytes(c.Line)));
            Assert.All(o.Calls, c => Assert.True(System.Text.Encoding.UTF8.GetByteCount(c.Line) <= 1024));
        }
        // nothing to send: nothing sent, as for a blank string
        var blank = new FakeLines();
        Assert.Empty(Tell(blank, Vanilla, ChatText.Of("   ")));
        Assert.Empty(blank.Calls);
    }

    [Fact]
    public void A_click_hint_follows_the_text_after_one_space()
    {
        var o = new FakeLines();
        Tell(o, Vanilla, ChatText.Parse("<click:run:'/kt-say clicked'>click me</click> <img:info_circle>"));
        Assert.Equal("[Server] click me (/kt-say clicked)", Assert.Single(o.Calls).Line);
    }

    [Fact]
    public void Plain_when_the_native_has_no_tagged_send_the_server_turns_rich_off_or_the_pieces_cannot_go()
    {
        var old = new FakeLines(canTag: false);  // an older kiln-chat.dll, the test kit's fake
        Tell(old, Rich, Line());
        Assert.Empty(_net.Delivered);
        Assert.Equal(0u, Assert.Single(old.Calls).Tag2);

        var off = new FakeLines();
        Tell(off, Rich, Line(), rich: false);
        Assert.Empty(_net.Delivered);
        Assert.Equal(0u, Assert.Single(off.Calls).Tag2);

        _net.Refuse = true;  // the channel did not take it (the peer left, a send failed)
        var refused = new FakeLines();
        Tell(refused, Rich, Line());
        Assert.Equal(0u, Assert.Single(refused.Calls).Tag2);
    }

    [Fact]
    public void A_line_too_big_for_the_wire_goes_plain()
    {
        var t = ChatText.Empty;
        for (var i = 0; i < 6; i++) t = t.Append(ChatText.Of("x").OnClick(ClickAction.Copy(new string((char)('a' + i), 4000))));
        var o = new FakeLines();
        Tell(o, Rich, t);
        Assert.Empty(_net.Delivered);
        Assert.Equal(0u, Assert.Single(o.Calls).Tag2);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[Server] ")]
    public void The_callers_root_colour_is_the_line_colour_even_after_prefixing(string prefix)
    {
        Chat.ServerPrefix = prefix;
        var text = ChatText.Of("exact RGB").Color(TextColor.FromRgb(1, 2, 3));
        Tell(new FakeLines(), Rich, text);
        var line = ChatLinesCodec.Read(Assert.Single(_net.Delivered).Body);
        Assert.Equal(text.Style.Color, line.Root.Style.Color);
        Assert.Equal(prefix + text.Content, line.Root.Plain);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_prefix_that_takes_the_composed_tree_past_a_limit_still_sends_plain(bool rich)
    {
        var text = ChatText.Of("leaf");
        for (var i = 1; i < 8; i++) text = ChatText.Empty.Append(text);
        var o = new FakeLines();
        Tell(o, rich ? Rich : Vanilla, text);
        Assert.Equal((rich ? Rich.Value : Vanilla.Value, "[Server] leaf", 0u), Assert.Single(o.Calls));
        Assert.Empty(_net.Delivered);
    }

    [Fact]
    public void A_refused_hosted_delivery_falls_back_to_an_untagged_line()
    {
        var local = new EntityId(9);
        var previous = ChatLinesClient.Sink;
        try
        {
            ChatLinesClient.Sink = new RefusingSink();
            ChatLinesNetwork.LocalState = () => (true, local);
            ChatLinesNetwork.LocalFeatures = () => ChatClientFeatures.Rich;
            var o = new FakeLines();
            ChatRichSend.Tell(o, ChatRichSend.NetRichOut.Instance, local, Line(), ChatLineCategory.System, null, rich: true);
            Assert.Equal(0u, Assert.Single(o.Calls).Tag2);
        }
        finally { ChatLinesClient.Sink = previous; }
    }

    private sealed class RefusingSink : ChatLinesClient.ISink
    {
        public bool Deliver(object? link, ReadOnlySpan<byte> body) => false;
        public ChatClientFeatures Features(out uint changes) { changes = 0; return ChatClientFeatures.Rich; }
    }

    [Fact]
    public void Each_recipient_gets_an_id_of_its_own_never_0()
    {
        var o = new FakeLines();
        var other = new EntityId(7);
        _net.Features[other] = ChatClientFeatures.Rich;
        Tell(o, Rich, Line());
        Tell(o, other, Line());
        Assert.Equal(2, o.Calls.Select(c => c.Tag2).Distinct().Count());
        Assert.All(o.Calls, c => Assert.True((c.Tag2 & 0x80000000) != 0));
        var ids = Enumerable.Range(0, 3).Select(_ => ChatLinesNetwork.NextId()).ToList();
        Assert.Equal(3, ids.Distinct().Count());
        Assert.All(ids, id => Assert.True(id > 0x80000000u));
    }

    [Fact]
    public void Server_settings_rich_click_hints_and_prefixes()
    {
        File.WriteAllText(Path.Combine(Root, "config", "chat.json"),
            """{ "plainClickHints": false, "prefixes": { "loot-mod": "<gold>[Loot]</gold> ", "bad": "<nope>" }, "rich": "yes" }""");
        ChatConfig.ResetForTests();
        var o = new FakeLines();
        Tell(o, Vanilla, ChatText.Of("hi").OnClick(ClickAction.Run("/hi")), "loot-mod");
        Assert.Equal("[Server] [Loot] hi", Assert.Single(o.Calls).Line);  // the mod's prefix, no click hint
        Tell(o, Rich, ChatText.Of("hi"), "loot-mod");
        Assert.Equal("[Server] [Loot] hi", ChatLinesCodec.Read(Assert.Single(_net.Delivered).Body).Root.Plain);
        Assert.Contains(Backend.Lines, l => l.Contains("prefixes.bad", StringComparison.Ordinal));
        Assert.Contains(Backend.Lines, l => l.Contains("rich must be true or false", StringComparison.Ordinal));
        Assert.Null(ChatConfig.Rich);
        File.WriteAllText(Path.Combine(Root, "config", "chat.json"), """{ "rich": false }""");
        ChatConfig.ResetForTests();
        Assert.False(ChatConfig.Rich);
    }

    [Fact]
    public void A_mods_own_prefix_until_the_server_names_one()
    {
        var mod = NewMod("loot-mod");
        As(mod, () => Chat.Styles.Prefix(ChatText.Parse("<aqua>[L]</aqua> ")));
        Assert.Equal("[L] ", Chat.PrefixOf("loot-mod")!.Plain);
        Assert.Null(Chat.PrefixOf("other"));
        As(mod, () => Chat.Styles.Prefix(null));
        Assert.Null(Chat.PrefixOf("loot-mod"));
    }

    [Fact]
    public void A_mod_reads_back_its_own_prefix()
    {
        var loot = NewMod("loot-mod");
        var other = NewMod("other-mod");
        Assert.Null(As(loot, Chat.Styles.PrefixOf));  // nothing set yet
        var prefix = ChatText.Parse("<aqua>[L]</aqua> ");
        As(loot, () => Chat.Styles.Prefix(prefix));
        Assert.Same(prefix, As(loot, Chat.Styles.PrefixOf));
        Assert.Null(As(other, Chat.Styles.PrefixOf));  // another mod's prefix is not read
        Assert.Null(Chat.Styles.PrefixOf());  // outside a mod: Kiln's own ("kiln"), none here
        var kiln = ChatText.Of("[K] ");
        Chat.Styles.Prefix(kiln);
        try
        {
            Assert.Same(kiln, Chat.Styles.PrefixOf());
            Assert.Same(prefix, As(loot, Chat.Styles.PrefixOf));
        }
        finally
        {
            Chat.Styles.Prefix(null);  // Kiln's own is process-wide: no later test sees it
        }
        Assert.Null(Chat.Styles.PrefixOf());

        // the server's chat.json entry wins when a line is sent; the read stays the mod's own
        File.WriteAllText(Path.Combine(Root, "config", "chat.json"), """{ "prefixes": { "loot-mod": "<gold>[Loot]</gold> " } }""");
        ChatConfig.ResetForTests();
        Assert.Equal("[Loot] ", Chat.PrefixOf("loot-mod")!.Plain);
        Assert.Same(prefix, As(loot, Chat.Styles.PrefixOf));

        As(loot, () => Chat.Styles.Prefix(null));
        Assert.Null(As(loot, Chat.Styles.PrefixOf));

        As(loot, () => Chat.Styles.Prefix(prefix));
        loot.Retire();  // unloading drops it: the same mod loaded again starts with none
        Assert.Null(As(NewMod("loot-mod"), Chat.Styles.PrefixOf));
    }

    [Fact]
    public void A_retired_mods_late_prefix_is_not_kept_for_its_next_load()
    {
        var old = NewMod("loot-mod");
        As(old, () => Chat.Styles.Prefix(ChatText.Of("[Old] ")));
        old.Retire();
        // a call of the retired instance that comes late (an await that resumes after the unload) sets nothing: the prefix is
        // keyed by the mod's id, so it would stay for good and the same mod loaded again would read and send it
        As(old, () => Chat.Styles.Prefix(ChatText.Of("[Late] ")));
        Assert.Null(As(old, Chat.Styles.PrefixOf));
        Assert.Null(As(NewMod("loot-mod"), Chat.Styles.PrefixOf));
        Assert.Null(Chat.PrefixOf("loot-mod"));  // and its rich lines go out without it
    }

    [Fact]
    public void A_hosted_worlds_own_player_gets_the_pieces_in_process()
    {
        var local = new EntityId(9);
        var got = new List<byte[]>();
        ChatLinesNetwork.LocalState = () => (true, local);
        ChatLinesNetwork.LocalFeatures = () => ChatClientFeatures.Rich;
        ChatLinesNetwork.LocalDeliver = body => { got.Add(body); return true; };
        Assert.Equal(ChatClientFeatures.Rich, ChatLinesNetwork.FeaturesOf(local));
        var o = new FakeLines();
        ChatRichSend.Tell(o, ChatRichSend.NetRichOut.Instance, local, Line(), ChatLineCategory.System, null, rich: true);
        var body = Assert.Single(got);
        Assert.Equal(ChatLinesCodec.Read(body).Id, Assert.Single(o.Calls).Tag2);
        // its client draws nothing rich: plain
        ChatLinesNetwork.LocalFeatures = () => ChatClientFeatures.None;
        var plain = new FakeLines();
        ChatRichSend.Tell(plain, ChatRichSend.NetRichOut.Instance, local, Line(), ChatLineCategory.System, null, rich: true);
        Assert.Equal(0u, Assert.Single(plain.Calls).Tag2);
        Assert.Single(got);
    }

    [Fact]
    public void Reply_and_Fail_with_text_record_the_plain_text()
    {
        As(NewMod("rich-cmds"), () =>
        {
            Commands.Register("rich-ok", c => c.ReplyRich(ChatText.Parse("<green>done</green> <b>now</b>")));
            Commands.Register("rich-no", c => c.FailRich(ChatText.Parse("<red>no</red> way")));
        });
        var ok = Commands.Execute(CommandSource.Console, "rich-ok");
        Assert.Equal(["done now"], ok.Output);
        var no = Commands.Execute(CommandSource.Console, "rich-no");
        Assert.False(no.Ok);
        Assert.Equal("no way", no.Error);
        Assert.Equal("no way", no.RichError!.Plain);
    }

    [Fact]
    public void Compose_can_omit_server_prefix_while_keeping_mod_prefix_and_root_color()
    {
        var mod = NewMod("loot-mod");
        As(mod, () => Chat.Styles.Prefix(ChatText.Parse("<aqua>[L]</aqua> ")));
        var text = ChatText.Of("hello").Color(TextColor.FromRgb(4, 5, 6));
        var (rich, plain) = ChatRichSend.Compose(text, "loot-mod", serverPrefix: false);
        Assert.Equal("[L] hello", plain);
        Assert.NotNull(rich);
        Assert.Equal("[L] hello", rich!.Plain);
        Assert.Equal(text.Style.Color, rich.Style.Color);
    }
}
