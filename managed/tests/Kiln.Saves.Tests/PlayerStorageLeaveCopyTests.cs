// SPDX-License-Identifier: MIT
// kiln#456: a server sends the leave save's storage to a game that is closing, so it may not arrive. What the next join makes
// of the player's copy then: nothing they did elsewhere is dropped, and no item is lost or doubled without a word.
using Xunit;

namespace Kiln;

public sealed partial class PlayerStorageStoreTests
{
    /// <summary>kiln.log for the length of a test.</summary>
    private sealed class Heard : IDisposable
    {
        private readonly IKilnBackend _backend = Backend.Current;
        internal readonly Tap Log = new();

        internal Heard() => Backend.Current = Log;

        /// <summary>The lines about a join whose offered revision this server has something to say about.</summary>
        internal List<string> Offers => Log.With("this server last sent").Select(l => l.Text).ToList();

        internal int Missed => Offers.Count(l => l.Contains("its copy does not show that one"));

        public void Dispose() => Backend.Current = _backend;
    }

    private static void Learn(Traveller p, string spells) => CharacterStore.Merge(p.Key,
        new Dictionary<string, Dictionary<string, string>> { ["grimoire"] = new() { ["spells"] = spells } });

    private static string Learned(Traveller p) => CharacterStore.Snapshot(p.Key)["grimoire"]["spells"];

    /// <summary>Every stack this world has for the character, in use and held, in the order of the items.</summary>
    private static Stack[] All(Traveller p) => [.. StacksOf(p.Live).Concat(p.Held).OrderBy(s => s.Item)];

    private static Stack[] InFile(Traveller p) =>
        StacksOf(System.Text.Json.Nodes.JsonNode.Parse(p.File!)!["current"]!["storages"]!.AsObject());

    /// <summary>A server A visit: a save that arrives, then <paramref name="last"/> moved into storage just before leaving,
    /// which only the leave save's copy carries. Returns that save's number.</summary>
    private static uint VisitA(Traveller p, bool arrives, bool closed, params Stack[] last)
    {
        p.Enter("A", server: true);
        Learn(p, "1");
        p.Backpack = "a1";
        p.Put("mod:bag", 1);
        p.Save();
        p.Backpack = "a2";
        p.Put("mod:bag", [1, .. last]);
        return p.LeaveServer(arrives, closed);
    }

    // The leave save is written before or after Kiln sees the player gone (it looks every 25 steps), its copy arrives or not, the
    // server stops hard right after sending it or not; then they come straight back or play elsewhere for one save first, the
    // least that counts. No update is ever acknowledged here.
    public static TheoryData<bool, bool, bool, string> Leaves
    {
        get
        {
            var rows = new TheoryData<bool, bool, bool, string>();
            foreach (var closed in new[] { true, false })
                foreach (var arrives in new[] { true, false })
                    foreach (var crash in new[] { false, true })
                        foreach (var next in new[] { "", "home", "B" })
                            rows.Add(closed, arrives, crash, next);
            return rows;
        }
    }

    [Theory]
    [MemberData(nameof(Leaves))]
    public void However_a_player_leaves_every_item_is_back_once_and_what_they_did_elsewhere_counts(bool closed, bool arrives, bool crash, string next)
    {
        using var heard = new Heard();
        using var p = new Traveller();
        var save = VisitA(p, arrives, closed, last: 3);
        Assert.Equal<Stack>(arrives ? [1, 3] : [1], InFile(p));
        if (crash) p.Restored("A", save);  // what it noted of the sending is in no save

        if (next.Length != 0)
        {
            p.Enter(next, server: next != "home");
            Learn(p, "2");
            p.Backpack = "b1";
            p.Put("mod:bag", [.. StacksOf(p.Live), 9]);  // whatever came along, and one more
            p.Save();
            if (next == "home") p.Leave();
            else p.LeaveServer(arrives: false, closed);
        }

        p.Enter("A", server: true);
        Assert.Equal(next.Length == 0 ? "1" : "2", Learned(p));
        Assert.Equal<Stack>(next.Length == 0 ? [1, 3] : [1, 3, 9], All(p));
        Assert.Equal<Stack>(!arrives && next.Length != 0 ? [3] : [], p.Held);  // what only this server had, with the join's notice
        Assert.Equal(!arrives && !crash && next.Length != 0 ? 1 : 0, heard.Missed);
    }

    [Fact]
    public void A_leave_copy_that_never_arrived_is_said_at_the_next_join_and_nothing_is_lost()
    {
        using var heard = new Heard();
        using var p = new Traveller();
        VisitA(p, arrives: false, closed: true, last: 3);
        Assert.Equal<Stack>([1], InFile(p));  // what went home is the save before
        p.Enter("home");
        p.Backpack = "h1";
        p.Put("mod:belt", 4);
        p.Save();
        p.Backpack = "h2";
        p.Save();
        p.Leave();
        p.Enter("home");  // the hosted world's own player again
        p.Leave();
        Assert.Equal(0, heard.Missed);  // nothing of a hosted world's goes astray

        p.Enter("A", server: true);
        Assert.Equal(1, heard.Missed);
        Assert.Equal<Stack>([1, 3, 4], All(p));
        Assert.Equal<Stack>([3], p.Held);  // what only this server had is held, as the join's notice says
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Two_lost_leave_copies_in_a_row_still_let_one_update_elsewhere_count(bool closed)
    {
        using var p = new Traveller();
        VisitA(p, arrives: false, closed, last: 3);
        p.Enter("A", server: true);  // back at once, and gone again before any world save
        p.Put("mod:bag", 1, 3, 5);
        p.Backpack = "a3";
        p.LeaveServer(arrives: false, closed);

        p.Enter("B", server: true);
        Learn(p, "2");
        p.Backpack = "b1";
        p.Put("mod:bag", 1, 9);
        p.Save();
        p.LeaveServer(arrives: false);

        p.Enter("A", server: true);
        Assert.Equal("2", Learned(p));
        Assert.Equal<Stack>([1, 3, 5, 9], All(p));
    }

    [Fact]
    public void Back_on_the_same_server_a_lost_leave_copy_is_made_up_with_every_item_once()
    {
        using var heard = new Heard();
        using var p = new Traveller();
        VisitA(p, arrives: false, closed: true, last: 3);
        p.Enter("A", server: true);
        Assert.Contains("it did not get that one", Assert.Single(heard.Offers));
        Assert.Equal<Stack>([1, 3], All(p));
        Assert.Empty(p.Held);
        p.Save();
        Assert.Equal<Stack>([1, 3], InFile(p));
    }

    // (no test acknowledges anything: this is also the copy whose acknowledgement got lost)
    [Fact]
    public void A_leave_copy_that_arrived_counts_at_the_next_join_and_nothing_is_said_or_taken()
    {
        using var heard = new Heard();
        using var p = new Traveller();
        VisitA(p, arrives: true, closed: true, last: 3);
        Assert.Equal<Stack>([1, 3], InFile(p));
        var sent = CharacterStore.SentOf(p.Key);
        p.Enter("A", server: true);
        Assert.Empty(heard.Offers);
        Assert.Empty(heard.Log.With("took its carried data"));
        Assert.Equal(sent, CharacterStore.RevisionOf(p.Key));
        Assert.Equal<Stack>([1, 3], All(p));
    }

    [Fact]
    public void A_lost_leave_copy_with_the_same_storage_gets_no_line()
    {
        using var heard = new Heard();
        using var p = new Traveller();
        VisitA(p, arrives: false, closed: true);  // nothing moved after the last save: the two hold the same
        p.Enter("B", server: true);
        Learn(p, "2");
        p.Backpack = "b1";
        p.Save();
        p.LeaveServer(arrives: false);

        p.Enter("A", server: true);
        Assert.Empty(heard.Offers);
        Assert.Equal("2", Learned(p));
        Assert.Equal<Stack>([1], All(p));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(40)]  // no pair of the server's is left in their copy, only its note of what the server put into it last
    public void A_leave_copy_that_arrived_is_never_called_missing_however_long_they_play_elsewhere(int saves)
    {
        using var heard = new Heard();
        using var p = new Traveller();
        VisitA(p, arrives: true, closed: true, last: 3);
        p.Enter("home");
        p.Play(saves);
        p.Leave();
        p.Enter("A", server: true);
        Assert.Contains("its copy is newer", Assert.Single(heard.Offers));
        Assert.Equal<Stack>([999 + saves], All(p));
    }

    [Fact]
    public void An_old_copy_put_back_stays_older_though_it_does_not_show_the_last_one_either()
    {
        using var heard = new Heard();
        using var p = new Traveller();
        p.Enter("A", server: true);
        Learn(p, "0");
        p.Backpack = "a0";
        p.Put("mod:bag", 1);
        p.Save();
        var old = CharacterSidecar.Load(p.Key.Id);
        p.Leave();
        VisitA(p, arrives: true, closed: true, last: 3);
        CharacterSidecar.Apply(p.Key.Id, old.Revision, old.Mods.ToDictionary(m => m.Key, m => m.Value.ToDictionary(kv => kv.Key,
            kv => (System.Text.Json.JsonElement?)System.Text.Json.JsonDocument.Parse(kv.Value).RootElement)), null);
        var sent = CharacterStore.SentOf(p.Key);
        p.Enter("A", server: true);
        Assert.Contains("its copy is older", Assert.Single(heard.Offers));
        Assert.Equal("1", Learned(p));
        Assert.Equal(sent + 1, CharacterStore.RevisionOf(p.Key));  // what goes to it now has a number no copy had before
        Assert.Equal<Stack>([1, 3], All(p));
    }

    [Fact]
    public void A_damaged_storage_in_their_copy_does_not_stop_the_rest_of_it()
    {
        using var p = new Traveller();
        VisitA(p, arrives: true, closed: true, last: 3);
        p.Enter("B", server: true);
        Learn(p, "2");
        p.Backpack = "b1";
        p.Save();
        p.LeaveServer(arrives: false);
        p.File = p.File!.Replace("\"worldRev\":", "\"worldRev\":\"x\",\"was\":");
        p.Enter("A", server: true);
        Assert.Equal("2", Learned(p));
    }

    // ---- what was taken out just before leaving (not repaired) ----

    /// <summary>A server A visit whose last act is to take item 3 out of the storage, and whose leave copy is lost.</summary>
    private static void VisitTakingOut(Traveller p)
    {
        p.Enter("A", server: true);
        p.Backpack = "a1";
        p.Put("mod:bag", 1, 3);
        p.Save();
        p.Backpack = "a1 and 3";
        p.Put("mod:bag", 1);
        p.LeaveServer(arrives: false);
    }

    [Fact]
    public void Taken_out_just_before_leaving_is_there_once_when_they_come_straight_back()
    {
        using var p = new Traveller();
        VisitTakingOut(p);
        p.Enter("A", server: true);
        Assert.Equal<Stack>([1], All(p));  // and 3 in the backpack
    }

    // Two ways to one player's copy, and the server cannot tell them apart: their game got the character of the leave save (3 is in
    // the backpack too: there twice), or it did not (a crash: this is the only one). So the server neither takes it nor holds it.
    [Theory]
    [InlineData("a1 and 3")]
    [InlineData("a1")]
    public void Taken_out_just_before_leaving_stays_in_the_copy_they_bring_back_from_elsewhere(string backpack)
    {
        using var heard = new Heard();
        using var p = new Traveller();
        VisitTakingOut(p);
        p.Backpack = backpack;
        p.Enter("home");
        Assert.Equal<Stack>([1, 3], All(p));
        // the world where it is there twice says so at once
        Assert.Equal(backpack == "a1" ? 0 : 1, heard.Log.With("unpaired: newest revision").Count);
        p.Backpack = "h1";
        p.Save();
        p.Backpack = "h2";
        p.Save();
        p.Leave();
        p.Enter("A", server: true);
        Assert.Equal<Stack>([1, 3], StacksOf(p.Live));
        Assert.Empty(p.Held);
        Assert.Equal(1, heard.Missed);
    }
}
