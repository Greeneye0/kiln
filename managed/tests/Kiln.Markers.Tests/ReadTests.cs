// SPDX-License-Identifier: MIT
// Markers read back (since 1.0): Get, All, Sent and SuppressedSent on a fake kiln.markers. What the wrapper makes of
// get_local, list_client and list_sent: the record as a MarkerInfo (every field of the spec, whose it is, Mine), the
// calling mod's own key, the follow lease it still holds, a table older than 1.0, a late call. The store's and the
// layers' own rules are tested natively (store_test.cpp, link_test.cpp, gate_test.cpp).
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace MarkersTests;

public sealed class ReadTests : MarkersFixture
{
    private static readonly WorldPosition Gate = new(3670, 820, 1500);
    private readonly List<Action> _posted = new();

    public ReadTests()
    {
        FakeMarkers.EnableReads();
        MarkersNative.Forget();
        MarkerAnchors.PostToClient = _posted.Add;
        MarkerAnchors.TimerPeriod = Timeout.InfiniteTimeSpan;
        FakeMarkers.ClientEpoch = 5;
        FakeMarkers.ServerEpoch = 3;
    }

    private void Step()
    {
        var work = _posted.ToArray();
        _posted.Clear();
        foreach (var w in work) w();
    }

    private static void Anchors()
    {
        Capabilities.Report("markers.anchors.client", CapabilityState.Available, CapabilityReason.None, null);
        Capabilities.Report("markers.anchors.server", CapabilityState.Available, CapabilityReason.None, null);
    }

    [Fact]
    public void Get_reads_back_every_field_of_what_Set_stored()
    {
        var mod = Mod("boss.mod", 77);
        var spec = new MarkerSpec("boss_gate", Gate, "Raid entrance", MarkerIcon.None, MarkerSurface.World | MarkerSurface.Compass,
            Height: 2.5f, MaxDistance: 300, Priority: -7, Rgba: 0x80ff00ff)
        {
            TextStyle = MarkerTextStyle.Title, ShowIcon = false, ShowDistance = true, Bar = .75f, Shape = MarkerShape.Square,
        };
        Assert.Null(As(mod, () => Markers.Get("boss_gate")));  // nothing set
        Assert.True(As(mod, () => Markers.Set(spec)).Ok);
        var got = As(mod, () => Markers.Get("boss_gate"));
        Assert.NotNull(got);
        Assert.Equal(spec, got.Spec);
        Assert.Equal(("boss_gate", "boss.mod", MarkerSource.Local, EntityId.None, true, false, EntityId.None, 77ul),
            (got.Id, got.Owner, got.Source, got.Recipient, got.Mine, got.Follows, got.FollowedEntity, got.PublisherGeneration));
        Assert.Equal("Raid entrance", got.DisplayName);
        // a plain spec (no appearance tail), the defaults; an empty text: the key is its display name
        var plain = new MarkerSpec("label", Gate with { Y = -0.0 }, "", MarkerIcon.None, MarkerSurface.Compass);
        Assert.True(As(mod, () => Markers.Set(plain)).Ok);
        var p = As(mod, () => Markers.Get("label"))!;
        Assert.Equal(plain, p.Spec);
        Assert.False(double.IsNegative(p.Spec.Position.Y));  // stored as +0
        Assert.Equal("label", p.DisplayName);
        Assert.Contains("get_local 77 label", FakeMarkers.Reads);
    }

    [Fact]
    public void Get_reads_the_callers_own_key_and_null_for_nothing_set()
    {
        var a = Mod("a.mod", 11);
        var b = Mod("b.mod", 12);
        As(a, () => Markers.Set(new MarkerSpec("camp", Gate, "A's camp", MarkerIcon.None, MarkerSurface.Compass)));
        Assert.Equal("A's camp", As(a, () => Markers.Get("camp"))!.Spec.Text);
        Assert.Null(As(b, () => Markers.Get("camp")));  // another mod's key is not B's
        Assert.Null(As(a, () => Markers.Get("other")));
        As(a, () => Markers.Remove("camp"));
        Assert.Null(As(a, () => Markers.Get("camp")));
        As(a, () => Markers.Set(new MarkerSpec("camp", Gate, "again", MarkerIcon.None, MarkerSurface.Compass)));
        As(a, Markers.Clear);
        Assert.Null(As(a, () => Markers.Get("camp")));
        // no mod's code: nothing is the caller's
        Assert.Null(As(null, () => Markers.Get("camp")));
        // the key's own rules, as Remove's
        Assert.Throws<ArgumentNullException>(() => As(a, () => Markers.Get(null!)));
        Assert.Throws<ArgumentException>(() => As(a, () => Markers.Get("bad key")));
        Assert.Throws<ArgumentException>(() => As(a, () => Markers.Get(new string('k', 65))));
    }

    [Fact]
    public void All_lists_every_mods_markers_then_the_received_ones_with_Mine_for_the_caller()
    {
        var a = Mod("a.mod", 11);
        var b = Mod("b.mod", 12);
        As(b, () => Markers.Set(new MarkerSpec("z", Gate, "B", MarkerIcon.None, MarkerSurface.Compass)));
        As(a, () => Markers.Set(new MarkerSpec("y", Gate, "A", MarkerIcon.None, MarkerSurface.World)));
        FakeMarkers.Received.Add(("srv.mod",
            new FakeSpec(0, 104, 2, "boss", 10, 20, 30, 0, 0, 0, 0, 0xffffffff, 0, 0, "Boss"), true));
        var all = As(a, () => Markers.All);
        Assert.Equal(["a.mod/y/True", "b.mod/z/False", "srv.mod/boss/False"], all.Select(m => $"{m.Owner}/{m.Id}/{m.Mine}"));
        var received = all[2];
        Assert.Equal((MarkerSource.Received, true, EntityId.None, 0ul), (received.Source, received.Follows, received.FollowedEntity, 0ul));
        Assert.Equal(new WorldPosition(10, 20, 30), received.Spec.Position);  // the last position the server sent
        Assert.Null(received.Spec.Follow);
        Assert.Equal(["a.mod/False", "b.mod/True", "srv.mod/False"], As(b, () => Markers.All).Select(m => $"{m.Owner}/{m.Mine}"));
        Assert.All(As(null, () => Markers.All), m => Assert.False(m.Mine));  // Kiln's own code: every marker, none its own
        // the list grows past the first guess (32): the count, then the records
        for (var i = 0; i < 40; i++) As(a, () => Markers.Set(new MarkerSpec($"k{i:00}", Gate, "", MarkerIcon.None, MarkerSurface.Compass)));
        Assert.Equal(43, As(a, () => Markers.All).Count);
    }

    [Fact]
    public void All_reads_a_list_that_grows_between_two_reads()
    {
        var a = Mod("a.mod", 11);
        for (var i = 0; i < 40; i++) As(a, () => Markers.Set(new MarkerSpec($"k{i:00}", Gate, "", MarkerIcon.None, MarkerSurface.Compass)));
        // another thread adds 40 markers before each of the first four reads' snapshots: each read finds more than the
        // last one answered (+16 of room would never catch up)
        var reads = 0;
        FakeMarkers.BeforeListClient = () =>
        {
            if (++reads > 4) return;
            for (var i = 0; i < 40; i++)
            {
                var key = $"g{reads}_{i:00}";
                FakeMarkers.Records[(11, key)] = new FakeSpec(11, 104, 2, key, 1, 2, 3, 0, 0, 0, 0, 0xffffffff, 0, 0, "");
            }
        };
        var all = As(a, () => Markers.All);
        Assert.True(all.Count > 80, $"All read {all.Count} markers");
        Assert.Equal(FakeMarkers.Records.Count, all.Count);  // the whole of the last snapshot
        Assert.Equal(all.Select(m => m.Id).Order(StringComparer.Ordinal), all.Select(m => m.Id));  // one snapshot, in key order
    }

    [Fact]
    public void Sent_reads_a_layer_and_SuppressedSent_its_hidden_keys()
    {
        var mod = Mod("boss.mod", 11);
        Assert.True(As(mod, () => Markers.Send(EntityId.None, new MarkerSpec("b", Gate, "Broadcast", MarkerIcon.None, MarkerSurface.Compass))).Ok);
        var b = new FakeSpec(11, 104, 2, "b", 3670, 820, 1500, 0, 0, 0, 0, 0xffffffff, 0, 0, "Broadcast");
        FakeMarkers.SentRows.Add((11, 0, "b", b));
        FakeMarkers.SentRows.Add((11, 7, "t", b with { Key = "t", Text = "Yours", Priority = 4 }));
        FakeMarkers.SentRows.Add((11, 7, "b", null));  // b suppressed for player 7
        FakeMarkers.SentRows.Add((12, 0, "other", b with { Owner = 12, Key = "other" }));  // another mod's
        var broadcast = As(mod, () => Markers.Sent());
        var one = Assert.Single(broadcast);
        Assert.Equal(("b", "Broadcast", MarkerSource.ServerBroadcast, EntityId.None, true), (one.Id, one.Spec.Text, one.Source, one.Recipient, one.Mine));
        Assert.Equal(new MarkerSpec("b", Gate, "Broadcast", MarkerIcon.None, MarkerSurface.Compass), one.Spec);
        var mine = As(mod, () => Markers.Sent(new EntityId(7)));
        var t = Assert.Single(mine);  // the suppression is not a value
        Assert.Equal(("t", "Yours", 4, MarkerSource.ServerTarget, new EntityId(7)), (t.Id, t.Spec.Text, t.Spec.Priority, t.Source, t.Recipient));
        Assert.Equal(["b"], As(mod, () => Markers.SuppressedSent(new EntityId(7))));
        Assert.Empty(As(mod, () => Markers.SuppressedSent(EntityId.None)));  // a suppression is one player's
        Assert.Empty(As(mod, () => Markers.Sent(new EntityId(8))));
        Assert.Empty(As(null, () => Markers.Sent()));  // no mod's code: nothing is the caller's
        Assert.DoesNotContain(FakeMarkers.Reads, r => r.StartsWith("list_sent 11 0 0", StringComparison.Ordinal));
        Assert.Contains(FakeMarkers.Reads, r => r.StartsWith("list_sent 11 7", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_followed_marker_reads_its_entity_and_the_lease_the_mod_still_holds()
    {
        Anchors();
        var mod = Mod("follow.mod", 77);
        var capture = As(mod, () => Markers.CaptureAnchorAsync(new EntityId(2022)));
        Step();
        var lease = (await capture).Anchor!;
        var spec = new MarkerSpec("pet", default, "Rex", MarkerIcon.None, MarkerSurface.World, lease, 2);
        Assert.True(As(mod, () => Markers.Set(spec)).Ok);
        var got = As(mod, () => Markers.Get("pet"))!;
        Assert.True(got.Follows);
        Assert.Equal(new EntityId(2022), got.FollowedEntity);
        Assert.Same(lease, got.Spec.Follow);
        Assert.Equal(spec, got.Spec);
        lease.Dispose();  // the stored marker keeps following; the mod no longer holds a lease on it
        got = As(mod, () => Markers.Get("pet"))!;
        Assert.True(got.Follows);
        Assert.Equal(new EntityId(2022), got.FollowedEntity);
        Assert.Null(got.Spec.Follow);
        Assert.Equal(default, got.Spec.Position);
    }

    [Fact]
    public async Task SetNameplate_reads_back_as_a_followed_world_label()
    {
        Anchors();
        var mod = Mod("plates.mod", 77);
        var task = As(mod, () => Markers.SetNameplate("boss", new EntityId(2022), "The Fell Thunderbrute", 2.5f));
        Assert.Null(As(mod, () => Markers.Get("boss")));  // nothing stored while the entity is awaited
        Step();
        Assert.True((await task).Ok);
        var got = As(mod, () => Markers.Get("boss"))!;
        Assert.Equal(("The Fell Thunderbrute", MarkerSurface.World, 2.5f, true, new EntityId(2022)),
            (got.Spec.Text, got.Spec.Surfaces, got.Spec.Height, got.Follows, got.FollowedEntity));
        Assert.Null(got.Spec.Follow);  // SetNameplate's own lease went after the set
    }

    [Fact]
    public void A_table_older_than_1_0_reads_nothing()
    {
        FakeMarkers.Install();
        // 0.2.x: header.size 160. The read slots are filled behind it, so a wrapper that read past header.size would call
        // them (and FakeMarkers.Reads would show it) instead of crashing on a null slot.
        FakeMarkers.EnableReads(announce: false);
        MarkersNative.Forget();
        var mod = Mod("old.table", 77);
        Assert.True(As(mod, () => Markers.Set(new MarkerSpec("k", Gate, "t", MarkerIcon.None, MarkerSurface.Compass))).Ok);
        Assert.Null(As(mod, () => Markers.Get("k")));
        Assert.Empty(As(mod, () => Markers.All));
        Assert.Empty(As(mod, () => Markers.Sent()));
        Assert.Empty(As(mod, () => Markers.SuppressedSent(new EntityId(7))));
        Assert.Empty(FakeMarkers.Reads);
    }

    [Fact]
    public void No_table_reads_nothing_and_never_throws()
    {
        FakeMarkers.Free();
        MarkersNative.Forget();
        var mod = Mod("no.table", 77);
        Assert.Null(As(mod, () => Markers.Get("k")));
        Assert.Empty(As(mod, () => Markers.All));
        Assert.Empty(As(mod, () => Markers.Sent()));
    }

    [Fact]
    public void A_late_call_reads_null_or_empty()
    {
        var mod = Mod("late.mod", 77);
        As(mod, () => Markers.Set(new MarkerSpec("k", Gate, "t", MarkerIcon.None, MarkerSurface.Compass)));
        FakeMarkers.SentRows.Add((77, 0, "s", new FakeSpec(77, 104, 2, "s", 1, 2, 3, 0, 0, 0, 0, 0xffffffff, 0, 0, "S")));
        var answers = new List<object?>();
        LateCalls.LateCall(mod, () =>
        {
            lock (answers)
            {
                answers.Add(Markers.Get("k"));
                answers.Add(Markers.All.Count);
                answers.Add(Markers.Sent().Count);
                answers.Add(Markers.SuppressedSent(new EntityId(7)).Count);
            }
        });
        Assert.Equal(12, answers.Count);  // three shapes, four reads each
        Assert.All(answers, a => Assert.True(a is null or 0, $"a late read answered {a}"));
        Assert.Empty(FakeMarkers.Reads);
        Assert.Contains(Backend.Lines, l => l.Contains("Markers.Get", StringComparison.Ordinal));
    }

    // [AnyThread]: a mod's own code on a thread of its own, with nothing flowed to it (no tick frame, no task of the mod's),
    // reads its own key and its markers Mine: the calling code's load context names the mod (ModContext.TryReader, the rule
    // Network.HandshakeProperty and the named-code reads share). The same code in no mod's load context reads none of its
    // own. Once the mod unloaded, that thread's reads are late calls: null and empty, not another mod's markers.
    [Fact]
    public void A_mods_own_thread_reads_its_own_markers()
    {
        var mod = Mod("own.mod", 78);
        var other = Mod("other.mod", 79);
        As(mod, () => Markers.Set(new MarkerSpec("camp", Gate, "Own camp", MarkerIcon.None, MarkerSurface.Compass)));
        As(other, () => Markers.Set(new MarkerSpec("fort", Gate, "Other fort", MarkerIcon.None, MarkerSurface.Compass)));
        var alc = new System.Runtime.Loader.AssemblyLoadContext("markers-read-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(MarkersBareThreadReads).Assembly.Location);
            ModContext.Remember(code, mod);
            var type = code.GetType(typeof(MarkersBareThreadReads).FullName!)!;
            MarkerInfo? Get(string id) => (MarkerInfo?)type.GetMethod(nameof(MarkersBareThreadReads.Get))!.Invoke(null, [id]);
            IReadOnlyList<MarkerInfo> All() => (IReadOnlyList<MarkerInfo>)type.GetMethod(nameof(MarkersBareThreadReads.All))!.Invoke(null, null)!;

            Assert.Equal(("Own camp", true), (Get("camp")?.Spec.Text, Get("camp")?.Mine == true));
            Assert.Equal(["other.mod/fort/False", "own.mod/camp/True"], All().Select(m => $"{m.Owner}/{m.Id}/{m.Mine}"));  // by mod id
            Assert.Null(MarkersBareThreadReads.Get("camp"));                                 // the same code in no mod's load context
            Assert.All(MarkersBareThreadReads.All(), m => Assert.False(m.Mine));

            mod.Retire();                                                                     // its thread outlives it: a late call
            Assert.Null(Get("camp"));
            Assert.Empty(All());
            Assert.Single(As(other, () => Markers.All), m => m.Id == "fort" && m.Mine);
        }
        finally { alc.Unload(); }
    }

    [Fact]
    public void DisplayName_is_never_null_or_empty()
    {
        var spec = new MarkerSpec("k", Gate, "", MarkerIcon.None);
        Assert.Equal("Marker", new MarkerInfo { Id = "k", Owner = "m", Spec = spec }.DisplayName);
        Assert.Equal("Marker", new MarkerInfo { Id = "k", Owner = "m", Spec = spec, DisplayName = "" }.DisplayName);
        Assert.Equal("Marker", new MarkerInfo { Id = "k", Owner = "m", Spec = spec, DisplayName = null! }.DisplayName);
        Assert.Equal("Camp", new MarkerInfo { Id = "k", Owner = "m", Spec = spec, DisplayName = "Camp" }.DisplayName);
    }
}

/// <summary>Markers.Get and Markers.All on a thread of their own with nothing flowed to it.
/// <see cref="ReadTests.A_mods_own_thread_reads_its_own_markers"/> also loads this assembly again in a collectible load context
/// that names a mod, and calls these there: that copy's read is the mod's own code.</summary>
public static class MarkersBareThreadReads
{
    public static MarkerInfo? Get(string id) => OnBareThread(() => Markers.Get(id));

    public static IReadOnlyList<MarkerInfo> All() => OnBareThread(() => Markers.All);

    private static T OnBareThread<T>(Func<T> read)
    {
        T seen = default!;
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() => seen = read());
            thread.Start();
        }
        thread.Join();
        return seen;
    }
}
