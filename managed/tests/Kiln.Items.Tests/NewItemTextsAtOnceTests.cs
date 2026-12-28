// SPDX-License-Identifier: MIT
// 33.24 (texts lab 12-20): Items.DisplayNameIn / DescriptionIn of a mod's new item answered null until a background read of
// kiln.content's definitions listing had run (in the lab 16 s later, after the world started, so it looked like "until the world
// runs"), also for English. A registration (NewContent.Define -> ContentNames.Defined) now makes the next miss read the listing
// on the asking thread, so the item answers from its definition at once, before the world and after it. The listing is
// kiln.content's definitions() JSON as Kiln.Blocks' spell and its eternal twin give it (invented GUIDs; the texts lab mod's
// names).
using Xunit;

namespace Kiln;

[Collection("game names")]
public sealed class NewItemTextsAtOnceTests : IDisposable
{
    private static readonly Guid Shard = Guid.Parse("308dfa3c-3561-5891-8198-fe59909258ef");
    private static readonly Guid Eternal = Guid.Parse("4efbcfa5-6061-5c17-9095-9c5a3bbacf2d");
    private static readonly Guid FireBall = Guid.Parse("6a1e44f0-1b5c-4f0e-9d5a-0c9b8f3e2d11");  // the game item they copy

    public NewItemTextsAtOnceTests()
    {
        Reset();
        // a dedicated server: no game texts, English from the catalog Kiln ships (none for a new item)
        GameTextStore.UseSource(new ScriptedTexts { Why = GameTextStore.ServerReason });
        GameLanguageSource.Override = () => "en-us";
    }

    public void Dispose()
    {
        Reset();
        GameLanguageSource.ResetForTests();
    }

    private static void Reset()
    {
        GameTextStore.ResetForTests();
        GameItemTexts.ResetForTests();
        GameNames.ResetForTests();
        DefinedNames.ResetForTests();
        DisplayNames.ResetForTests();
        ItemRegistryNames.ResetForTests();
        ContentNames.ResetForTests();
    }

    private static string Listing(string state) =>
        "[{\"kind\":\"item\",\"guid\":\"" + Shard + "\",\"state\":\"" + state + "\",\"mod\":\"texts-lab-test\",\"name\":\"frost-shard\"," +
        "\"baseGuid\":\"" + FireBall + "\",\"definition\":{\"displayName\":\"Frost Shard\",\"description\":\"A shard of ice.\"," +
        "\"texts\":{\"fr\":{\"name\":\"Éclat de givre\",\"description\":\"Un éclat de glace.\"},\"de\":{\"name\":\"Frostsplitter\"," +
        "\"description\":\"Ein Eissplitter.\"}}}}," +
        "{\"kind\":\"item\",\"guid\":\"" + Eternal + "\",\"state\":\"" + state + "\",\"mod\":\"texts-lab-test\",\"name\":\"frost-shard-eternal\"," +
        "\"baseGuid\":\"" + Shard + "\",\"definition\":{\"displayName\":\"Eternal Frost Shard\"," +
        "\"texts\":{\"fr\":{\"name\":\"Éclat de givre éternel\"},\"de\":{\"name\":\"Ewiger Frostsplitter\"}}}}]";

    private static void AssertTexts(string when)
    {
        var shard = new ItemId(NewContent.IdOf(Shard));
        var twin = new ItemId(NewContent.IdOf(Eternal));
        Assert.True(Items.DisplayNameIn(shard, "fr-fr") == "Éclat de givre", when + ": fr-fr name (a translation)");
        Assert.True(Items.DescriptionIn(shard, "fr-fr") == "Un éclat de glace.", when + ": fr-fr description");
        Assert.True(Items.DisplayNameIn(shard, "de-de") == "Frostsplitter", when + ": de-de name");
        Assert.True(Items.DisplayNameIn(shard, "ja-jp") == "Frost Shard", when + ": ja-jp (no translation): the English name");
        Assert.True(Items.DescriptionIn(shard, "ja-jp") == "A shard of ice.", when + ": ja-jp description: the English text");
        Assert.True(Items.DisplayNameIn(shard, "en-us") == "Frost Shard", when + ": English");
        Assert.True(Items.DisplayNameIn(shard, null) == "Frost Shard", when + ": the server's language");
        Assert.True(Items.DisplayNameIn(twin, "fr-fr") == "Éclat de givre éternel", when + ": the twin's fr-fr name");
        Assert.True(Items.DisplayNameIn(twin, "ja-jp") == "Eternal Frost Shard", when + ": the twin's English name");
        Assert.True(Items.DescriptionIn(twin, "fr-fr") == "Un éclat de glace.", when + ": the twin's description is its base's, in French");
    }

    [Fact]
    public void A_registered_items_texts_answer_at_once_before_and_after_the_world()
    {
        long now = 100;
        var reads = 0;
        var listing = "[]";
        ContentNames.Clock = () => Interlocked.Read(ref now);
        ContentNames.ListingOverride = () =>
        {
            Interlocked.Increment(ref reads);
            return Volatile.Read(ref listing);
        };
        ContentNames.Read();  // an earlier read (another mod's icon, a name at boot) found no new item yet
        Assert.Equal(1, reads);

        // the mod registers its spell and twin (NewContent.Define: kiln.content lists them "defined"; no world yet)
        Volatile.Write(ref listing, Listing("defined"));
        ContentNames.Defined(NewContent.IdOf(Shard));
        ContentNames.Defined(NewContent.IdOf(Eternal));
        AssertTexts("right after the registration, before the world");
        Assert.Equal(2, reads);  // one read on the asking thread, for both registrations

        // the world starts: kiln.content builds the items into it; the names stay right
        Volatile.Write(ref listing, Listing("registered"));
        Interlocked.Add(ref now, ContentNames.Stale + 1);
        AssertTexts("in the running world");
        Assert.Null(Items.DisplayNameIn(new ItemId(0x12345678), "fr-fr"));  // an id that is no item: still none
    }

    [Fact]
    public void After_a_registration_a_miss_for_another_id_reads_nothing_on_the_asking_thread()
    {
        // 33.24 review: Items.DisplayName and DescriptionIn are for any thread, a draw callback too, and never wait for a read. Only
        // the first ask for the item just registered reads kiln.content's listing there; a game item asked before the world, an
        // unknown id, keep to the background reads and their backoff.
        long now = 100;
        var reads = 0;
        var listing = "[]";
        ContentNames.Clock = () => Interlocked.Read(ref now);
        ContentNames.ListingOverride = () =>
        {
            Interlocked.Increment(ref reads);
            return Volatile.Read(ref listing);
        };
        ContentNames.Read();
        Volatile.Write(ref listing, Listing("defined"));
        ContentNames.Defined(NewContent.IdOf(Shard));
        ContentNames.Defined(NewContent.IdOf(Eternal));
        for (var i = 0; i < 10; i++)
        {
            Assert.Null(ContentNames.Find(0x12345678u + (uint)i));  // no new item: the read is not due, none runs here
            Assert.Null(Items.DisplayNameIn(new ItemId(0x22345678u + (uint)i), "fr-fr"));
        }
        Assert.Equal(1, reads);
        AssertTexts("the registered item, asked after the other ids");  // its first ask reads, once, for both registrations
        Assert.Equal(2, reads);
        Assert.Null(ContentNames.Find(0x12345678));  // that read covered the registrations: a miss goes back to the backoff
        Assert.Equal(2, reads);
    }

    [Fact]
    public void A_name_follows_when_a_stand_in_shows_in_an_items_place_and_when_it_goes()
    {
        ContentNames.Clock = () => 100;  // no read is due by its age
        var reads = 0;
        var listing = Listing("registered");
        ContentNames.ListingOverride = () =>
        {
            Interlocked.Increment(ref reads);
            return Volatile.Read(ref listing);
        };
        var shard = new ItemId(NewContent.IdOf(Shard));
        ContentNames.Read();
        Assert.Equal("Frost Shard", Items.DisplayName(shard));

        foreach (var name in new[] { "[Missing: texts-lab-test:frost-shard]", "Frost Shard" })
        {
            Volatile.Write(ref listing, Listing("registered").Replace("\"Frost Shard\"", "\"" + name + "\"", StringComparison.Ordinal));
            var before = reads;
            ContentNames.Moved();
            Assert.NotNull(Items.DisplayName(shard));  // never waits: the name it has, and the list is read meanwhile
            Assert.True(SpinWait.SpinUntil(() => Items.DisplayName(shard) == name, TimeSpan.FromSeconds(10)), name);
            Assert.Equal(before + 1, reads);  // once per change, however often the name is asked
        }
    }

    [Fact]
    public void FindNow_reads_for_an_item_registered_since_the_last_read()
    {
        // Kiln.Ui's item icons ask FindNow (a worker that may wait): within the backoff it answered null for the item just registered
        long now = 100;
        var reads = 0;
        var listing = "[]";
        ContentNames.Clock = () => Interlocked.Read(ref now);
        ContentNames.ListingOverride = () =>
        {
            Interlocked.Increment(ref reads);
            return Volatile.Read(ref listing);
        };
        ContentNames.Read();
        Assert.Null(ContentNames.FindNow(0x12345678));  // within the backoff, no new item by that id: no read
        Assert.Equal(1, reads);
        Volatile.Write(ref listing, Listing("defined"));
        ContentNames.Defined(NewContent.IdOf(Shard));
        Assert.Equal(Shard, ContentNames.FindNow(NewContent.IdOf(Shard))?.Guid);
        Assert.Equal(2, reads);
    }

    [Fact]
    public void A_read_that_began_before_the_registration_never_replaces_the_newer_listing()
    {
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var reads = 0;
        ContentNames.ListingOverride = () =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(5));
                return "[]";  // what it saw before the registration
            }
            return Listing("defined");
        };
        Assert.Null(ContentNames.Find(1));  // a miss: the background read starts, and is held
        Assert.True(held.Wait(TimeSpan.FromSeconds(5)));
        ContentNames.Defined(NewContent.IdOf(Shard));
        ContentNames.Defined(NewContent.IdOf(Eternal));
        AssertTexts("while an older read is under way");
        Assert.Equal(2, reads);
        release.Set();
        Assert.Null(ContentNames.FindNow(0x99));  // waits for the older read to end (a miss, within Stale: no read of its own)
        AssertTexts("after the older read ended");
        Assert.Equal(2, reads);  // the newer listing stayed: nothing had to be read again
    }
}
