// SPDX-License-Identifier: MIT
// Players' name colours (GitHub issue 44 phase 5, lane chat-colors): the NameColors message (kiln:chatlines 5) and its
// shared byte vector (native/services/ui/tests/chat_colors_test.cpp decodes the same bytes), Chat.Styles.NameColor (a
// person by Steam id, else character, else session entity; the latest call wins; a mod's colours go when it unloads), the
// table of the players connected now, and who gets which table on the tick: only clients whose Caps says they draw name
// colours, once per change, an empty table only to a client that had one, nothing at all for vanilla clients or while
// nobody is coloured; chat.json "rich": false clears them.
using Xunit;

namespace Kiln.Api.Tests;

public sealed class ChatNameColorsTests : KilnTest
{
    private static readonly PlayerRef Ada = new(76561190000000001, Guid.Empty, new EntityRef(new EntityId(11), 1));
    private static readonly PlayerRef AdaLater = new(76561190000000001, Guid.Empty, new EntityRef(new EntityId(21), 2));
    private static readonly PlayerRef Bo = new(0, Guid.Parse("1b4e28ba-2fa1-11d2-883f-0016d3cca427"), new EntityRef(new EntityId(12), 1));
    private static readonly PlayerRef Cy = new(0, Guid.Empty, new EntityRef(new EntityId(13), 1));

    public ChatNameColorsTests()
    {
        ChatConfig.ResetForTests();
        ChatNameColorsServer.ResetForTests();
    }

    public override void Dispose()
    {
        ChatNameColorsServer.ResetForTests();
        base.Dispose();
    }

    // the shared vector: (42, palette red), (0x1122334455667788, #FF8800), written sorted by account
    internal const string Vector = "02002a000000000000000c00000288776655443322110088ff01";

    [Fact]
    public void The_message_is_the_shared_vector_and_reads_back()
    {
        var body = ChatNameColors.Write([(0x1122334455667788ul, 0x01FF8800u), (42ul, TextColor.Red.Value)]);
        Assert.Equal(Vector, Convert.ToHexString(body).ToLowerInvariant());
        Assert.Equal([(42ul, 0x0200000Cu), (0x1122334455667788ul, 0x01FF8800u)], ChatNameColors.Read(body));
        Assert.Equal([0, 0], ChatNameColors.Write([]));
        Assert.Empty(ChatNameColors.Read([0, 0, 0, 0, 0]));  // up to 3 zero bytes of frame padding
        Assert.Throws<NetFormatException>(() => ChatNameColors.Read([0, 0, 0, 0, 0, 0]));
        Assert.Throws<NetFormatException>(() => ChatNameColors.Read([1, 0]));
        Assert.Equal(5, ChatNameColors.MessageId);
    }

    [Fact]
    public void Write_and_read_refuse_what_the_client_refuses()
    {
        Assert.Throws<ArgumentException>(() => ChatNameColors.Write([(0ul, 0x01000001u)]));
        Assert.Throws<ArgumentException>(() => ChatNameColors.Write([(7ul, 0x01000001u), (7ul, 0x01000002u)]));
        Assert.Throws<ArgumentException>(() => ChatNameColors.Write([(7ul, 0u)]));
        Assert.Throws<ArgumentException>(() => ChatNameColors.Write([(7ul, 0x02000010u)]));
        Assert.Throws<ArgumentException>(() => ChatNameColors.Write(Enumerable.Range(1, 257).Select(i => ((ulong)i, 0x01000001u))));
        Assert.Equal(2 + 256 * 12, ChatNameColors.Write(Enumerable.Range(1, 256).Select(i => ((ulong)i, 0x01000001u))).Length);
        var w = new NetWriter();
        w.UInt16(257);
        Assert.Throws<NetFormatException>(() => ChatNameColors.Read(w.ToArray()));
        var dup = new NetWriter().UInt16(2).UInt64(7).UInt32(0x01000001u).UInt64(7).UInt32(0x01000001u).ToArray();
        Assert.Throws<NetFormatException>(() => ChatNameColors.Read(dup));
        var inherit = new NetWriter().UInt16(1).UInt64(7).UInt32(0).ToArray();
        Assert.Throws<NetFormatException>(() => ChatNameColors.Read(inherit));
    }

    [Fact]
    public void A_colour_belongs_to_the_person_and_the_latest_call_wins()
    {
        Assert.Equal(TextColor.Inherit, Chat.Styles.NameColorOf(Ada));
        Chat.Styles.NameColor(Ada, TextColor.Gold);
        Assert.Equal(TextColor.Gold, Chat.Styles.NameColorOf(Ada));
        Assert.Equal(TextColor.Gold, Chat.Styles.NameColorOf(AdaLater));  // the same Steam id in a later session
        var ranks = NewMod("ranks");
        var teams = NewMod("teams");
        As(ranks, () => Chat.Styles.NameColor(Ada, TextColor.Red));
        As(teams, () => Chat.Styles.NameColor(Ada, TextColor.Blue));
        Assert.Equal(TextColor.Blue, Chat.Styles.NameColorOf(Ada));
        As(teams, () => Chat.Styles.NameColor(Ada, TextColor.Inherit));  // removes only that mod's colour
        Assert.Equal(TextColor.Red, Chat.Styles.NameColorOf(Ada));
        ranks.Retire();                                                  // a mod's colours go with it
        Assert.Equal(TextColor.Gold, Chat.Styles.NameColorOf(Ada));
        Chat.Styles.NameColor(Bo, TextColor.FromRgb(0x12, 0x34, 0x56));  // a character, no Steam id
        Assert.Equal(0x01123456u, Chat.Styles.NameColorOf(Bo).Value);
        Assert.Throws<ArgumentException>(() => Chat.Styles.NameColor(PlayerRef.None, TextColor.Red));
    }

    [Fact]
    public void An_unloaded_mod_cannot_restore_its_name_colours()
    {
        var mod = NewMod("ranks");
        As(mod, () => Chat.Styles.NameColor(Ada, TextColor.Gold));
        mod.Retire();
        Assert.Equal(TextColor.Inherit, Chat.Styles.NameColorOf(Ada));
        As(mod, () => Chat.Styles.NameColor(Ada, TextColor.Red));  // a late async continuation still holds its context
        Assert.Equal(TextColor.Inherit, Chat.Styles.NameColorOf(Ada));
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_sets_no_name_colour_not_even_as_Kiln()
    {
        var mod = NewMod("ranks");
        As(mod, () => Chat.Styles.NameColor(Ada, TextColor.Gold));
        // the dead instance, and the mod's own thread with no mod on it (which used to set Kiln's colour, for good)
        Kiln.TestKit.LateCalls.LateCall(mod, () => Chat.Styles.NameColor(Ada, TextColor.Red), () => Chat.Styles.NameColorOf(Ada));
        Assert.Equal(TextColor.Inherit, Chat.Styles.NameColorOf(Ada));
    }

    [Fact]
    public void The_table_lists_the_connected_players_with_a_colour()
    {
        Chat.Styles.NameColor(Ada, TextColor.Gold);
        Chat.Styles.NameColor(Bo, TextColor.Green);
        Chat.Styles.NameColor(Cy, TextColor.Aqua);  // neither id known: the session entity
        var table = ChatNameColorsServer.Table([
            (0xA1ul, AdaLater, new EntityId(21)),
            (0xB2ul, Bo, new EntityId(12)),
            (0xC3ul, Cy, new EntityId(13)),
            (0xD4ul, new PlayerRef(5, Guid.Empty, new EntityRef(new EntityId(14), 1)), new EntityId(14)),  // nobody coloured them
            (0ul, Ada, new EntityId(11)),  // no account: not listed
        ]);
        Assert.Equal([(0xA1ul, TextColor.Gold.Value), (0xB2ul, TextColor.Green.Value), (0xC3ul, TextColor.Aqua.Value)],
            table.OrderBy(e => e.Account));
        // a later session of the same entity number is another person when no id is known
        Assert.Empty(ChatNameColorsServer.Table([(0xC3ul, new PlayerRef(0, Guid.Empty, new EntityRef(new EntityId(14), 1)), new EntityId(14))]));
    }

    [Fact]
    public void A_reused_entity_does_not_inherit_a_session_only_colour()
    {
        Chat.Styles.NameColor(Cy, TextColor.Aqua);
        var later = new PlayerRef(0, Guid.Empty, new EntityRef(Cy.Entity.Id, Cy.Entity.Serial + 1));
        Assert.Equal(TextColor.Inherit, Chat.Styles.NameColorOf(later));
        Assert.Empty(ChatNameColorsServer.Table([(0xC3ul, later, later.Entity.Id)]));
    }

    [Fact]
    public void An_ambiguous_account_is_not_coloured_in_either_player_order()
    {
        Chat.Styles.NameColor(Ada, TextColor.Gold);
        Chat.Styles.NameColor(Bo, TextColor.Red);
        (ulong Account, PlayerRef Ref, EntityId Entity)[] players = [
            (0xA1ul, Ada, Ada.Entity.Id), (0xA1ul, Bo, Bo.Entity.Id),
        ];
        Assert.Empty(ChatNameColorsServer.Table(players));
        Assert.Empty(ChatNameColorsServer.Table(players.Reverse()));
    }

    [Fact]
    public void A_more_complete_player_ref_queries_the_colour_the_client_table_uses()
    {
        Chat.Styles.NameColor(Bo, TextColor.Green);  // character known before the Steam id
        var known = Bo with { SteamId = 76561190000000002 };
        Assert.Equal([(0xB2ul, TextColor.Green.Value)], ChatNameColorsServer.Table([(0xB2ul, known, known.Entity.Id)]));
        Assert.Equal(TextColor.Green, Chat.Styles.NameColorOf(known));
    }

    [Fact]
    public void A_more_complete_player_ref_can_remove_its_mods_earlier_colour()
    {
        Chat.Styles.NameColor(Bo, TextColor.Green);
        var known = Bo with { SteamId = 76561190000000002 };
        Chat.Styles.NameColor(known, TextColor.Inherit);
        Assert.Empty(ChatNameColorsServer.Table([(0xB2ul, known, known.Entity.Id)]));
    }

    private sealed class Client(string name, ulong account, PlayerRef who, bool draws)
    {
        public readonly List<byte[]> Got = [];
        public bool Draws = draws;
        public readonly string Name = name;
        public ChatNameColorsServer.Receiver Receiver => new(this, account, who, who.Entity.Id, Draws, b =>
        {
            Got.Add(b);
            return true;
        });
    }

    [Fact]
    public void Clients_that_draw_name_colours_get_each_new_table_once()
    {
        var kiln = new Client("kiln", 0xA1, Ada, draws: true);
        var vanilla = new Client("vanilla", 0xB2, Bo, draws: false);
        List<Client> online = [kiln, vanilla];
        ChatNameColorsServer.Receivers = () => online.Select(c => c.Receiver);
        long now = 1000;
        ChatNameColorsServer.Tick(now);
        Assert.Empty(kiln.Got);  // nobody coloured: nothing sent, nobody scanned
        Chat.Styles.NameColor(Bo, TextColor.Green);
        ChatNameColorsServer.Tick(now += 10);  // a change goes out at once
        Assert.Single(kiln.Got);
        Assert.Equal([(0xB2ul, TextColor.Green.Value)], ChatNameColors.Read(kiln.Got[0]));
        Assert.Empty(vanilla.Got);  // a vanilla client (or a Kiln without the feature) never gets one
        ChatNameColorsServer.Tick(now += ChatNameColorsServer.ScanEveryMs);
        Assert.Single(kiln.Got);  // the same table: not again
        // a Kiln client that comes later gets it on the next scan
        var late = new Client("late", 0xC3, Cy, draws: true);
        online.Add(late);
        ChatNameColorsServer.Tick(now += 10);
        Assert.Empty(late.Got);
        ChatNameColorsServer.Tick(now += ChatNameColorsServer.ScanEveryMs);
        Assert.Single(late.Got);
        // the coloured player leaves: the others' tables go empty, once
        online.Remove(vanilla);
        ChatNameColorsServer.Tick(now += ChatNameColorsServer.ScanEveryMs);
        Assert.Equal(2, kiln.Got.Count);
        Assert.Empty(ChatNameColors.Read(kiln.Got[1]));
        ChatNameColorsServer.Tick(now += ChatNameColorsServer.ScanEveryMs);
        Assert.Equal(2, kiln.Got.Count);
        // and comes back
        online.Add(vanilla);
        ChatNameColorsServer.Tick(now += ChatNameColorsServer.ScanEveryMs);
        Assert.Equal(3, kiln.Got.Count);
        // the server's chat.json "rich": false: everyone who has a table gets an empty one
        ChatNameColorsServer.Allowed = static () => false;
        Chat.Styles.NameColor(Bo, TextColor.Yellow);
        ChatNameColorsServer.Tick(now += 10);
        Assert.Empty(ChatNameColors.Read(kiln.Got[^1]));
        Assert.Empty(ChatNameColors.Read(late.Got[^1]));
        Assert.Empty(vanilla.Got);
    }

    [Fact]
    public void A_client_that_stops_drawing_name_colours_gets_the_table_again_when_it_starts()
    {
        var kiln = new Client("kiln", 0xA1, Ada, draws: true);
        ChatNameColorsServer.Receivers = () => [kiln.Receiver];
        Chat.Styles.NameColor(Ada, TextColor.Gold);
        ChatNameColorsServer.Tick(10);
        Assert.Single(kiln.Got);
        kiln.Draws = false;  // its crash guard or a fault turned them off (Caps without NameColor)
        ChatNameColorsServer.Tick(10 + ChatNameColorsServer.ScanEveryMs);
        kiln.Draws = true;
        ChatNameColorsServer.Tick(10 + 2 * ChatNameColorsServer.ScanEveryMs);
        Assert.Equal(2, kiln.Got.Count);
    }

    [Fact]
    public void Caps_keep_the_name_colour_flag()
    {
        var w = new NetWriter();
        ChatLinesCaps.Encode(new ChatLinesCaps(1, ChatClientFeatures.Rich | ChatClientFeatures.NameColor), w);
        var r = new NetReader(w.ToArray());
        Assert.Equal(ChatClientFeatures.Rich | ChatClientFeatures.NameColor, ChatLinesCaps.Decode(ref r).Features);
        Assert.Equal(16, (int)ChatClientFeatures.NameColor);
    }
}
