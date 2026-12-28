// SPDX-License-Identifier: MIT
// A barber draft on a server the player only joined (0.2.0-dev.33.42): what the client says and when, what the server believes of it, and
// that both halves are one Barber change asked of the same handlers.
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class CharacterEditorDraftNetTests : IDisposable
{
    private static readonly EntityId P = new(10), Other = new(11);
    private static readonly CharacterKey OtherKey = new(8, Guid.Parse("22222222-2222-3333-4444-555555555555"));
    private static readonly CharacterKey Key = new(7, Guid.Parse("11111111-2222-3333-4444-555555555555"));
    private const uint Locked = 0x7e5e7901, ModFeet = 0x51a0c0de;

    private static readonly BodyShape Tall = new()
    {
        Height = 1.2f, Width = 0.9f, Proportions = new() { Legs = new(1.1f, 1f), Head = new(1f, 0.9f) },
    };

    private readonly VisualsRuntimeTests.MockVisualsHost _visuals = new();
    private readonly AppearanceTests.FakeLookHost _looks = new();
    private readonly CharacterEditorTests.FakeEditorHost _editor = new() { LocalPlayer = P, ClientWorldSession = 1 };
    private readonly NetPeer _peer = CharacterEditorOpenTests.Peer(5);
    private NetPeer? _server = CharacterEditorOpenTests.Peer(uint.MaxValue);
    private readonly List<EditorBarberNews> _news = [];
    private readonly List<EditorBarberDraft> _drafts = [];
    private readonly List<(NetPeer To, EditorOwnSize Size)> _sizes = [];
    private readonly List<CharacterLookChangingEvent> _changing = [];
    private readonly List<IDisposable> _subs = [];
    private Action<CharacterLookChangingEvent>? _handler;
    private readonly CharacterLook _original;
    private long _now = 100_000;

    public CharacterEditorDraftNetTests()
    {
        CharacterCatalog.ResetForTests();
        ModLooks.ResetForTests();
        CharacterEditorRuntime.ResetForTests(_editor);
        CharacterEditorRuntime.CallerOwnerOverride = static () => 101;
        VisualsRuntime.Reset(_visuals);
        VisualsRuntime.TickThreadCheckOverride = static () => true;
        AppearanceRuntime.Reset(_looks);
        CharacterEditorOpenNet.PeerOf = p => p == _peer.Player ? _peer : null;
        CharacterEditorOpenNet.Server = () => _server;
        CharacterEditorOpenNet.Now = () => _now;
        CharacterEditorDraftNet.SendNews = m => { _news.Add(m); return true; };
        CharacterEditorDraftNet.SendDraft = m => { _drafts.Add(m); return true; };
        CharacterEditorDraftNet.SendOwn = (to, m) => { _sizes.Add((to, m)); return true; };
        Give(_peer, P);
        ModLooksTests.RegisterRaces();
        _original = ModLooksTests.GamePreset.Look;
        Spawn(P, Key);
        AppearanceRuntime.Pump(1);
        _subs.Add(Events.On<CharacterLookChangingEvent>(e =>
        {
            if (e.Source != LookChangeSource.Barber) return;
            _changing.Add(e);
            _handler?.Invoke(e);
        }));
    }

    public void Dispose()
    {
        foreach (var s in _subs) s.Dispose();
        AppearanceRuntime.Reset();
        CharacterEditorRuntime.ResetForTests(null);
        CharacterEditorOpenNet.ResetForTests();
        VisualsRuntime.Reset();
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
    }

    private static void Give(NetPeer peer, EntityId player) => typeof(NetPeer).GetProperty(nameof(NetPeer.Player))!.SetValue(peer, player);

    private void Spawn(EntityId player, CharacterKey key)
    {
        _looks.Setups[player.Value] = Component(_original);
        _looks.Keys[player.Value] = key;
        _looks.PlayerList.Add(player);
    }

    private static byte[] Component(CharacterLook look)
    {
        var b = new byte[CharacterLook.ComponentSize];
        look.EncodeComponent(b);
        return b;
    }

    private void OpenBarber()
    {
        _editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", _original);
        CharacterEditorRuntime.Pump();
    }

    private void Close(bool applied = true)
    {
        _editor.EnqueueClosed(CharacterEditorNative.ModeBarber, applied, Guid.Empty, "");
        CharacterEditorRuntime.Pump();
    }

    /// <summary>The game's own half reaches the server: its component, and the look pump that sees it.</summary>
    private void GameHalf()
    {
        _looks.Setups[P.Value] = (byte[])_editor.DraftSetup.Clone();
        AppearanceRuntime.Pump(1);
    }

    private delegate T Decoder<out T>(ref NetReader r);
    private static T Wire<T>(T m, Action<T, NetWriter> encode, Decoder<T> decode)
    {
        var w = new NetWriter();
        encode(m, w);
        var r = new NetReader(w.WrittenSpan);
        return decode(ref r);
    }

    private void Hear(EditorBarberNews m) => CharacterEditorDraftNet.OnNews(_peer, Wire(m, EditorBarberNews.Encode, EditorBarberNews.Decode));
    private void Hear(EditorBarberDraft m) => CharacterEditorDraftNet.OnDraft(_peer, Wire(m, EditorBarberDraft.Encode, EditorBarberDraft.Decode));

    private void Submit(EditorBarberDraft m)
    {
        Hear(new EditorBarberNews(m.Opening, EditorBarberNews.Staged));
        Hear(m);
    }

    private static EditorBarberDraft Draft(ulong opening, LookOverlayValue layer, CharacterLook game) =>
        new(opening, Component(game), CharacterEditorDraftNet.Write(layer));

    private static CharacterLook Drafted(CharacterLook now) => now with
    {
        Hair = new(ModLooksTests.Braid), Skin = new(ModLooksTests.Ember), NewProportions = !now.NewProportions, Shape = Tall,
    };

    // ---- one change ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_whole_draft_becomes_one_barber_change(bool gameFirst)
    {
        OpenBarber();
        var want = Drafted(CharacterEditor.CurrentLook!);
        CharacterEditor.SetDraft(want);
        CharacterEditor.SetDraft(want);   // a slider that moves on: said once
        Hear(Assert.Single(_news));
        Assert.Equal(EditorBarberNews.Staged, _news[0].What);
        Close();
        var draft = Assert.Single(_drafts);

        if (gameFirst)
        {
            GameHalf();
            Assert.Empty(_changing);   // it waits for the rest
            Hear(draft);
            AppearanceRuntime.Pump(1);
        }
        else
        {
            Hear(draft);
            AppearanceRuntime.Pump(1);
            Assert.Empty(_changing);
            GameHalf();
        }
        for (var i = 0; i < 3; i++) AppearanceRuntime.Pump(1);

        var change = Assert.Single(_changing);
        Assert.Equal(P, change.Character);
        Assert.Equal(want, change.Look);
        Assert.Equal(want, Appearance.Of(P));
        Assert.Equal(Tall, _looks.Store[Key].ShapeOf());
        Assert.Equal(Tall, _looks.Shapes[^1].Shape);
        Assert.Equal(want.NewProportions, _looks.GameLook(P.Value).NewProportions);
    }

    [Fact]
    public void A_handler_refuses_or_changes_it_as_any_barber_change()
    {
        _handler = e => e.Canceled = true;
        OpenBarber();
        CharacterEditor.SetDraft(Drafted(CharacterEditor.CurrentLook!));
        Hear(_news[0]);
        Close();
        Hear(_drafts[0]);
        GameHalf();
        AppearanceRuntime.Pump(1);
        Assert.Single(_changing);
        Assert.Equal(_original, Appearance.Of(P));
        Assert.False(_looks.Store.ContainsKey(Key));

        _now += 5_000;
        _handler = e => e.Look = e.Look with { Shape = BodyShape.Uniform(1.05f) };
        _editor.DraftSetup = Component(_original);
        OpenBarber();
        CharacterEditor.SetDraft(Drafted(CharacterEditor.CurrentLook!));
        Close();
        Submit(_drafts[1]);
        GameHalf();
        AppearanceRuntime.Pump(1);
        Assert.Equal(2, _changing.Count);
        Assert.Equal(1.05f, Appearance.Of(P)!.Shape.Height);
    }

    [Fact]
    public void Only_what_the_draft_names_changes()
    {
        Assert.True(CharacterBody.Set(P, Tall));
        OpenBarber();
        CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Skin = new(ModLooksTests.Ember) });
        Close();
        Assert.Null(CharacterEditorDraftNet.Known(System.Text.Json.JsonSerializer.Deserialize<LookOverlayValue>(_drafts[0].Layer,
            CharacterEditorRuntime.OverlayJsonOptions)!, out _).Shape);
        Submit(_drafts[0]);
        GameHalf();
        AppearanceRuntime.Pump(1);
        Assert.Equal(new CharacterColorRef(ModLooksTests.Ember), Appearance.Of(P)!.Skin);
        Assert.Equal(Tall, Appearance.Of(P)!.Shape);
    }

    [Fact]
    public void A_draft_can_give_back_the_games_size()
    {
        Assert.True(CharacterBody.Set(P, Tall));
        _editor.OwnShape = Tall;
        OpenBarber();
        Assert.Equal(Tall, CharacterEditor.CurrentLook!.Shape);   // a slider starts at what the character has
        CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Shape = BodyShape.Normal });
        Assert.Equal(BodyShape.Normal, CharacterEditor.CurrentLook!.Shape);
        Close();
        Submit(Assert.Single(_drafts));
        AppearanceRuntime.Pump(1);
        Assert.Equal(BodyShape.Normal, Appearance.Of(P)!.Shape);
        Assert.Single(_changing);
    }

    // ---- what is saved ----

    // As LiveAppearanceHost stores a look. No word is new: 0.2.0-dev.33.41 and 1.0 read what a draft saved, and the other way round.
    private static string Saved(LookOverlayValue look) =>
        System.Text.Json.JsonSerializer.Serialize(look, new System.Text.Json.JsonSerializerOptions { IncludeFields = true });

    [Fact]
    public void A_draft_saves_the_same_words_as_a_look_set_by_code_and_a_reset_leaves_none()
    {
        OpenBarber();
        var want = Drafted(CharacterEditor.CurrentLook!).WithPart(BodyPartSlot.Head, LookItemRef.None);
        CharacterEditor.SetDraft(want);
        Close();
        Submit(_drafts[0]);
        GameHalf();
        AppearanceRuntime.Pump(1);
        var saved = Saved(_looks.Store[Key]);
        const string older = "{\"Body\":null,\"Preset\":0,\"Voice\":0,\"Hair\":HAIR,\"Beard\":0,\"HairColor\":0,\"BeardColor\":0,\"Skin\":SKIN," +
            "\"EyeBrows\":0,\"Eyes\":0,\"Shape\":SHAPE,\"Parts\":{\"Head\":0}}";
        Assert.Equal(older.Replace("HAIR", $"{ModLooksTests.Braid}").Replace("SKIN", $"{ModLooksTests.Ember}")
            .Replace("SHAPE", System.Text.Json.JsonSerializer.Serialize(LookShapeValue.From(Tall))), saved);

        Spawn(Other, OtherKey);
        AppearanceRuntime.Pump(1);
        Assert.True(Appearance.Set(Other, want));
        Assert.Equal(saved, Saved(_looks.Store[OtherKey]));
        var read = System.Text.Json.JsonSerializer.Deserialize<LookOverlayValue>(saved)!;
        Assert.Equal(want, read.Over(_looks.GameLook(P.Value)));

        _now += 5_000;
        _editor.OwnShape = Tall;
        OpenBarber();
        CharacterEditor.SetDraft(_original with { Shape = BodyShape.Normal });
        Close();
        Submit(_drafts[1]);
        GameHalf();
        AppearanceRuntime.Pump(1);
        Assert.Equal(BodyShape.Normal, Appearance.Of(P)!.Shape);
        Assert.DoesNotContain("Shape", _looks.Store.TryGetValue(Key, out var left) ? Saved(left) : "", StringComparison.Ordinal);
    }

    // ---- choosing a size before the next network update ----

    [Fact]
    public void A_reset_while_the_players_size_is_unknown_still_reaches_the_server()
    {
        Assert.True(CharacterBody.Set(P, Tall));
        OpenBarber();
        Assert.Equal(BodyShape.Normal, CharacterEditor.CurrentLook!.Shape); // no size message yet
        CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Shape = BodyShape.Normal });
        Close();
        Submit(Assert.Single(_drafts));
        AppearanceRuntime.Pump(1);
        Assert.Equal(BodyShape.Normal, Appearance.Of(P)!.Shape);
    }

    [Fact]
    public void A_reset_on_disconnect_forgets_the_last_size_and_staged_draft()
    {
        CharacterEditorDraftNet.OnOwnSize(_server!, new("{\"Height\":1.5}"));
        Assert.NotNull(CharacterEditorDraftNet.OwnShape);
        OpenBarber();
        CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Shape = Tall });
        VisualsRuntime.OnClientDisconnected();
        Assert.Null(CharacterEditorDraftNet.OwnShape);
        Close();
        Assert.Empty(_drafts);
    }

    [Fact]
    public void The_first_size_is_retried_when_the_connection_was_busy()
    {
        var tries = 0;
        CharacterEditorDraftNet.SendOwn = (_, _) => ++tries != 1;
        CharacterEditorDraftNet.OwnShapeChanged(P, Tall);
        AppearanceRuntime.Pump(1);
        _now += 1000;
        AppearanceRuntime.Pump(1);
        AppearanceRuntime.Pump(1);
        Assert.Equal(2, tries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_smaller_channel_limit_cannot_interrupt_the_editor_or_the_server_tick(bool server)
    {
        if (server)
        {
            CharacterEditorDraftNet.SendOwn = (_, _) => throw new ArgumentException("channel limit");
            CharacterEditorDraftNet.OwnShapeChanged(P, Tall);
            AppearanceRuntime.Pump(1);
        }
        else
        {
            OpenBarber();
            CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Shape = Tall });
            CharacterEditorDraftNet.SendDraft = _ => throw new ArgumentException("channel limit");
            Close();
            Assert.Equal(EditorBarberNews.Nothing, _news.Last().What);
        }
        Assert.Single(_editor.Logs, line => line.Contains("channel limit", StringComparison.Ordinal));
    }

    // ---- what a client can't do ----

    [Fact]
    public void A_reset_of_the_connection_cannot_transfer_a_draft_to_another_peer()
    {
        Submit(Draft(1, new() { Shape = LookShapeValue.From(Tall) }, _original));
        var next = CharacterEditorOpenTests.Peer(6);
        Give(next, P);
        CharacterEditorOpenNet.PeerOf = _ => next;
        AppearanceRuntime.Pump(1);
        Assert.Empty(_changing);
        Assert.Empty(_looks.Store);
    }

    [Fact]
    public void Unlock_rules_are_asked_here_and_the_rest_of_the_draft_stays()
    {
        ModLooks.Register(new ModStyle("races", "locked", Locked, LookItemKind.Hair, ModLooksTests.BraidBase.Value, [], null, LookUnlock.ModOnly));
        Submit(Draft(1, new() { Hair = Locked, Skin = ModLooksTests.Ember, Parts = new() { ["Feet"] = Locked } }, _original));
        AppearanceRuntime.Pump(1);
        var look = Appearance.Of(P)!;
        Assert.Equal((_original.Hair, new CharacterColorRef(ModLooksTests.Ember)), (look.Hair, look.Skin));
        Assert.Empty(look.Parts);
        Assert.Contains(_looks.Logs, l => l.Contains("may not pick", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_places_own_rule_is_asked_too(bool allowed)
    {
        var publish = BodyPlaceCatalog.Publish;
        BodyPlaceCatalog.ResetForTests();
        BodyPlaceCatalog.Publish = static _ => { };
        try
        {
            Assert.True(BodyPlaceCatalog.TryRegister(new ModPlace("m", "tail", "m:tail", "Tail", null,
                allowed ? LookUnlock.Always : LookUnlock.ModOnly), out _));
            BodyPlaceCatalog.Register(new ModPlacedPart("m", "fox", 0x7a11, "m:tail", "Fox tail",
                new PlacedPartDef(0x7a11, BodyPlaceCatalog.NumberOf("m:tail"), 0, 0, 0, 0, 0, 0, [new(0, Guid.Empty, 0)], []), []));
            Assert.True(BodyPlaceCatalog.TryRegister(new ModPlace("m", "ears", "m:ears", "Ears", null, LookUnlock.Always), out _));
            Submit(Draft(1, new() { Skin = ModLooksTests.Ember, Places = new()
            {
                ["m:tail"] = new() { Part = 0x7a11 },
                ["m:ears"] = new() { Part = 0x7a11 },
            } }, _original));
            AppearanceRuntime.Pump(1);
            var look = Appearance.Of(P)!;
            Assert.Equal(new CharacterColorRef(ModLooksTests.Ember), look.Skin);
            Assert.Equal(allowed ? 2 : 0, look.Places.Count);
        }
        finally
        {
            BodyPlaceCatalog.ResetForTests();
            BodyPlaceCatalog.Publish = publish;
        }
    }

    [Fact]
    public void Contents_of_the_game_and_unknown_ones_are_left_out()
    {
        var known = CharacterEditorDraftNet.Known(new()
        {
            Preset = _original.Preset.Value, Hair = _original.Hair.Value, Skin = CharacterCatalog.SkinColors[1].Id.Value, Beard = 0x1234, Eyes = 0x99,
            HairColor = ModLooksTests.Ash, Body = (byte)BodyType.Female, Regions = ["m:tail"],
            Extra = new() { ["later"] = System.Text.Json.JsonSerializer.SerializeToElement(1) },
            Parts = new() { ["Feet"] = ModFeet, ["Head"] = 0, ["Nonsense"] = 0 },
            Places = new() { ["m:nowhere"] = new() { Part = 5 } },
        }, out var unknown);
        Assert.Equal((0u, 0u, 0u, 0u, 0u, ModLooksTests.Ash), (known.Preset, known.Hair, known.Skin, known.Beard, known.Eyes, known.HairColor));
        Assert.Null(known.Body);
        Assert.Null(known.Regions);
        Assert.Null(known.Extra);
        Assert.Null(known.Places);
        Assert.Equal(["Head"], known.Parts!.Keys);
        Assert.Equal(8, unknown.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[1]")]
    [InlineData("null")]
    [InlineData("""{"Shape":{"Height":"tall"}}""")]
    [InlineData("""{"Shape":{"Height":-3}}""")]
    public void Nonsense_changes_nothing(string layer)
    {
        Submit(new EditorBarberDraft(1, Component(_original), layer));
        for (var i = 0; i < 3; i++) AppearanceRuntime.Pump(1);
        Assert.Equal(_original, Appearance.Of(P));
    }

    [Fact]
    public void One_draft_a_visit_and_one_a_second()
    {
        void Say(ulong opening, float height)
        {
            Submit(Draft(opening, new() { Shape = LookShapeValue.From(BodyShape.Uniform(height)) }, _original));
            AppearanceRuntime.Pump(1);
        }
        Say(3, 1.1f);
        _now += 5_000;
        Say(3, 1.2f);   // the same visit
        Say(2, 1.3f);   // an older one
        Assert.Equal(1.1f, Appearance.Of(P)!.Shape.Height);
        Say(4, 1.4f);
        Say(5, 1.5f);   // too soon
        Assert.Equal(1.4f, Appearance.Of(P)!.Shape.Height);
        _now += 1_000;
        Say(6, 1.6f);
        Assert.Equal(1.6f, Appearance.Of(P)!.Shape.Height);
    }

    [Fact]
    public void A_client_speaks_only_for_its_own_character_and_only_once_ready()
    {
        Spawn(Other, new(8, Guid.NewGuid()));
        AppearanceRuntime.Pump(1);
        var layer = new LookOverlayValue { Shape = LookShapeValue.From(Tall) };
        Give(_peer, EntityId.None);
        Submit(Draft(1, layer, _original));
        Give(_peer, P);
        CharacterEditorDraftNet.OnDraft(_server!, Draft(1, layer, _original));
        typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(_peer, NetPeerState.Closed);
        Submit(Draft(1, layer, _original));
        AppearanceRuntime.Pump(1);
        Assert.Empty(_changing);
        typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(_peer, NetPeerState.Ready);
        Submit(Draft(1, layer, _original));
        Give(_peer, Other);   // the connection has another character by the time it is looked at
        AppearanceRuntime.Pump(1);
        Assert.Empty(_changing);
        Assert.Equal(BodyShape.Normal, Appearance.Of(Other)!.Shape);
    }

    [Fact]
    public void The_games_half_never_comes_from_the_message()
    {
        // it claims another base than the game sent: the game's stays, after a wait for it
        var claimed = _original with { NewProportions = !_original.NewProportions };
        Submit(Draft(1, new() { Shape = LookShapeValue.From(Tall) }, claimed));
        AppearanceRuntime.Pump(1);
        Assert.Empty(_changing);
        _now += CharacterEditorDraftNet.GameMs;
        AppearanceRuntime.Pump(1);
        Assert.Equal(_original with { Shape = Tall }, Appearance.Of(P));
        Assert.Equal(_original.NewProportions, _looks.GameLook(P.Value).NewProportions);
    }

    // ---- waiting ----

    [Fact]
    public void An_update_waits_a_while_for_a_draft_that_was_announced_and_not_twice()
    {
        var bare = _original with { NewProportions = !_original.NewProportions };
        Hear(new EditorBarberNews(1, EditorBarberNews.Staged));
        _looks.Setups[P.Value] = Component(bare);
        AppearanceRuntime.Pump(1);
        _now += CharacterEditorDraftNet.HoldMs - 1;
        AppearanceRuntime.Pump(1);
        Assert.Empty(_changing);
        _now += 1;
        AppearanceRuntime.Pump(1);
        Assert.Equal(bare, Assert.Single(_changing).Look);

        Hear(new EditorBarberNews(2, EditorBarberNews.Staged));   // it said so for nothing: no wait for a while
        _looks.Setups[P.Value] = Component(_original);
        AppearanceRuntime.Pump(1);
        Assert.Equal(2, _changing.Count);
    }

    [Theory]
    [InlineData("nothing staged")]
    [InlineData("a new visit")]
    [InlineData("left")]
    [InlineData("stopping")]
    public void The_wait_ends_when_no_draft_comes(string why)
    {
        Hear(new EditorBarberNews(1, EditorBarberNews.Staged));
        Assert.True(CharacterEditorDraftNet.Holds(P));
        Assert.False(CharacterEditorDraftNet.Holds(Other));
        switch (why)
        {
            case "nothing staged": Hear(new EditorBarberNews(1, EditorBarberNews.Nothing)); break;
            case "a new visit": Hear(new EditorBarberNews(2, EditorBarberNews.Opened)); break;
            case "left": CharacterEditorOpenNet.OnPeerLeft(_peer); break;
            default: CharacterEditorOpenNet.OnServerStopping(); break;
        }
        Assert.False(CharacterEditorDraftNet.Holds(P));
    }

    // ---- the client ----

    [Fact]
    public void Nothing_is_sent_without_a_draft_and_a_cancelled_one_is_taken_back()
    {
        OpenBarber();
        Close();
        Assert.Empty(_news);
        OpenBarber();
        CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { NewProportions = !_original.NewProportions });
        Close();   // only the game's own fields: the game sends them
        Assert.Empty(_news);
        Assert.Empty(_drafts);

        OpenBarber();
        CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Shape = Tall });
        Close(applied: false);
        Assert.Equal([EditorBarberNews.Staged, EditorBarberNews.Nothing], _news.Select(n => n.What));
        Assert.Empty(_drafts);
    }

    [Theory]
    [InlineData("33.41")]
    [InlineData("no kiln")]
    [InlineData("gone")]
    public void A_server_that_keeps_only_the_games_fields_is_sent_nothing(string server)
    {
        Assert.True(CharacterEditor.KeepsWholeDraft);
        _server = server switch
        {
            "gone" => null,
            _ => CharacterEditorOpenTests.Peer(uint.MaxValue, withChannel: false),
        };
        if (server == "no kiln") typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(_server, NetPeerState.Vanilla);
        Assert.False(CharacterEditor.KeepsWholeDraft);
        OpenBarber();
        CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Shape = Tall });
        Close();
        Assert.Empty(_news);
        Assert.Empty(_drafts);

        _editor.IsHosting = true;
        Assert.True(CharacterEditor.KeepsWholeDraft);
        (_editor.IsHosting, _editor.ClientWorldSession) = (false, 0);
        Assert.True(CharacterEditor.KeepsWholeDraft);   // the creator's
    }

    [Fact]
    public void A_hosts_own_draft_goes_in_process()
    {
        _editor.IsHosting = true;
        OpenBarber();
        CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Shape = Tall });
        Close();
        Assert.Empty(_news);
        Assert.Empty(_drafts);
        Submit(Draft(1, new() { Shape = LookShapeValue.From(Tall) }, _original));   // nor may its own peer come in this way
        AppearanceRuntime.Pump(1);
        Assert.Empty(_changing);
    }

    // ---- the size the own character has ----

    [Fact]
    public void The_own_size_goes_whole_to_its_own_player()
    {
        CharacterEditorDraftNet.OwnShapeChanged(P, BodyShape.Normal);
        AppearanceRuntime.Pump(1);
        Assert.Empty(_sizes);   // no size was ever told

        CharacterEditorDraftNet.OwnShapeChanged(P, Tall);
        CharacterEditorDraftNet.OwnShapeChanged(Other, Tall);   // its Kiln is older
        AppearanceRuntime.Pump(1);
        AppearanceRuntime.Pump(1);
        var (to, size) = Assert.Single(_sizes);
        Assert.Same(_peer, to);
        CharacterEditorDraftNet.OnOwnSize(_server!, Wire(size, EditorOwnSize.Encode, EditorOwnSize.Decode));
        Assert.Equal(Tall, CharacterEditorDraftNet.OwnShape);

        CharacterEditorDraftNet.OwnShapeChanged(P, null);
        AppearanceRuntime.Pump(1);
        CharacterEditorDraftNet.OnOwnSize(_server!, _sizes[1].Size);
        Assert.Null(CharacterEditorDraftNet.OwnShape);

        CharacterEditorDraftNet.OnOwnSize(_server!, size);
        _server = CharacterEditorOpenTests.Peer(uint.MaxValue);   // another server: it told nothing
        Assert.Null(CharacterEditorDraftNet.OwnShape);
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("refuse")]
    [InlineData("change")]
    public void The_server_mod_decides_the_requested_size_before_a_save_or_draw(string decision)
    {
        var asked = new BodyShape
        {
            Height = 20f, Width = 0.01f, Colliders = 20, Step = 0.1f, Labels = 5, Camera = 0.3f,
            Proportions = new()
            {
                Arms = new(3, 0.2f), Head = new(0.1f, 9),
                Bones = new Dictionary<string, BoneSize> { ["j40"] = new(12, 0.25f) },
            },
        };
        var draws = _looks.Shapes.Count;
        BodyShape? seen = null;
        var savedEarly = false;
        _handler = e =>
        {
            seen = e.Look.Shape;
            savedEarly = _looks.Store.ContainsKey(Key) || draws != _looks.Shapes.Count;
            if (decision == "refuse") e.Canceled = true;
            if (decision == "change") e.Look = e.Look with { Shape = Tall };
        };
        Hear(new EditorBarberNews(1, EditorBarberNews.Staged));
        Hear(Draft(1, new() { Shape = LookShapeValue.From(asked), Hair = ModLooksTests.Braid }, _original));
        AppearanceRuntime.Pump(1);
        Assert.Single(_changing);
        Assert.Equal(asked, seen);
        Assert.False(savedEarly);
        if (decision == "refuse")
        {
            Assert.Equal(_original, Appearance.Of(P));
            Assert.Empty(_looks.Store);
            Assert.Equal(draws, _looks.Shapes.Count);
            return;
        }
        var expected = decision == "change" ? Tall : asked;
        Assert.Equal(ModLooksTests.Braid, Appearance.Of(P)!.Hair.Value);
        Assert.Equal(expected, _looks.Store[Key].ShapeOf());
        Assert.Equal(expected, _looks.Shapes[^1].Shape);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("0")]
    [InlineData("1e99")]
    [InlineData("\"NaN\"")]
    [InlineData("\"Infinity\"")]
    public void An_invalid_size_does_not_reset_a_shape_or_cost_a_haircut(string height)
    {
        Assert.True(CharacterBody.Set(P, Tall));
        Hear(new EditorBarberNews(1, EditorBarberNews.Staged));
        Hear(new EditorBarberDraft(1, Component(_original), $$$"""{"Hair":{{{ModLooksTests.Braid}}},"Shape":{"Height":{{{height}}}}}"""));
        AppearanceRuntime.Pump(1);
        Assert.Equal(Tall, Appearance.Of(P)!.Shape);
        Assert.Equal(ModLooksTests.Braid, Appearance.Of(P)!.Hair.Value);
        Assert.Single(_editor.Logs, line => line.Contains("size", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("news")]
    [InlineData("draft")]
    [InlineData("size")]
    public void The_reader_accepts_only_transport_padding_after_a_complete_message(string which)
    {
        var w = new NetWriter();
        if (which == "news") EditorBarberNews.Encode(new(1, 2), w);
        else if (which == "draft") EditorBarberDraft.Encode(Draft(1, new() { Hair = ModLooksTests.Braid }, _original), w);
        else EditorOwnSize.Encode(new("{}"), w);
        void Read(byte[] bytes)
        {
            var r = new NetReader(bytes);
            if (which == "news") EditorBarberNews.Decode(ref r);
            else if (which == "draft") EditorBarberDraft.Decode(ref r);
            else EditorOwnSize.Decode(ref r);
        }
        var body = w.WrittenSpan.ToArray();
        Read(body);
        Read([.. body, 0, 0, 0]);
        Assert.Throws<NetFormatException>(() => Read(body[..^1]));
        Assert.Throws<NetFormatException>(() => Read([.. body, 0, 1]));
        Assert.Throws<NetFormatException>(() => Read([.. body, 0, 0, 0, 0]));
    }

    [Fact]
    public void The_32_KiB_limit_includes_the_setup_and_length()
    {
        var m = new EditorBarberDraft(1, Component(_original), new string(' ', 32 * 1024 - 55));
        Assert.Equal(m.Layer, Wire(m, EditorBarberDraft.Encode, EditorBarberDraft.Decode).Layer);
        Assert.Throws<NetFormatException>(() => Wire(m with { Layer = m.Layer + " " }, EditorBarberDraft.Encode, EditorBarberDraft.Decode));
    }

    [Theory]
    [InlineData("dead")]
    [InlineData("left")]
    [InlineData("replaced")]
    [InlineData("closed")]
    [InlineData("new visit")]
    [InlineData("stopped")]
    public void A_waiting_draft_belongs_to_the_same_living_character_and_visit(string when)
    {
        Hear(new EditorBarberNews(1, EditorBarberNews.Staged));
        Hear(Draft(1, new() { Shape = LookShapeValue.From(Tall) }, _original with { NewProportions = !_original.NewProportions }));
        AppearanceRuntime.Pump(1);
        Assert.True(CharacterEditorDraftNet.Holds(P));
        switch (when)
        {
            case "dead": _editor.Dead = true; break;
            case "left": _looks.PlayerList.Clear(); break;
            case "replaced": _looks.Keys[P.Value] = new(9, Guid.NewGuid()); break;
            case "closed": typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(_peer, NetPeerState.Closed); break;
            case "new visit": Hear(new EditorBarberNews(2, EditorBarberNews.Opened)); break;
            default: CharacterEditorOpenNet.OnServerStopping(); break;
        }
        _now += 2_001;
        AppearanceRuntime.Pump(1);
        Assert.Empty(_changing);
        Assert.Empty(_looks.Store);
        Assert.False(CharacterEditorDraftNet.Holds(P));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_expired_or_withdrawn_draft_cannot_change_a_later_haircut(bool expired)
    {
        var bare = _original with { NewProportions = !_original.NewProportions };
        Hear(new EditorBarberNews(1, EditorBarberNews.Staged));
        _looks.Setups[P.Value] = Component(bare);
        AppearanceRuntime.Pump(1);
        if (expired)
        {
            _now += 2_999;
            Hear(new EditorBarberNews(1, EditorBarberNews.Staged));
            _now++;
        }
        else Hear(new EditorBarberNews(1, EditorBarberNews.Nothing));
        AppearanceRuntime.Pump(1);
        Assert.Equal(bare, Assert.Single(_changing).Look);
        Hear(Draft(1, new() { Shape = LookShapeValue.From(Tall) }, bare));
        AppearanceRuntime.Pump(1);
        Assert.Single(_changing);
        Assert.Equal(bare, Appearance.Of(P));
    }

    [Fact]
    public void A_late_packet_cannot_release_a_newer_wait_or_delay_another_player()
    {
        Spawn(Other, new(9, Guid.NewGuid()));
        var second = CharacterEditorOpenTests.Peer(6);
        Give(second, Other);
        CharacterEditorOpenNet.PeerOf = p => p == P ? _peer : p == Other ? second : null;
        AppearanceRuntime.Pump(1);
        Hear(new EditorBarberNews(2, EditorBarberNews.Staged));
        Hear(Draft(1, new() { Shape = LookShapeValue.From(Tall) }, _original));
        Assert.True(CharacterEditorDraftNet.Holds(P));
        CharacterEditorDraftNet.OnNews(second, new(1, EditorBarberNews.Staged));
        CharacterEditorDraftNet.OnDraft(second, Draft(1, new() { Shape = LookShapeValue.From(Tall) }, _original));
        AppearanceRuntime.Pump(1);
        Assert.Equal(Other, Assert.Single(_changing).Character);
        Assert.True(CharacterEditorDraftNet.Holds(P));
    }

    [Fact]
    public void A_disconnected_editor_cannot_send_its_finish_to_a_new_server()
    {
        OpenBarber();
        CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Shape = Tall });
        _server = CharacterEditorOpenTests.Peer(uint.MaxValue);
        Close();
        Assert.Empty(_drafts);
    }

    [Fact]
    public void A_refused_preset_cannot_strip_the_style_already_worn()
    {
        var worn = _original with { Hair = new(ModLooksTests.Braid), Skin = new(ModLooksTests.Ember) };
        Assert.True(Appearance.Set(P, worn));
        ModLooks.Register(new ModPreset("races", "locked", Locked, "Locked", null, _original.Preset,
            _original with { Preset = new(Locked) }, new Dictionary<BodyPartSlot, LookItemRef>(), null, null, LookUnlock.ModOnly));
        Hear(new EditorBarberNews(1, EditorBarberNews.Staged));
        Hear(Draft(1, new() { Preset = Locked, Shape = LookShapeValue.From(Tall) }, _looks.GameLook(P.Value)));
        AppearanceRuntime.Pump(1);
        Assert.Equal(worn with { Shape = Tall }, Appearance.Of(P));
    }

    [Fact]
    public void A_preset_does_not_grant_a_locked_colour_and_a_worn_style_needs_no_new_grant()
    {
        ModLooks.Register(new ModColor("races", "locked", Locked, "Locked", CharacterColorKind.Skin, default, default,
            CharacterColorRef.None, LookUnlock.ModOnly));
        var preset = ModLooks.Preset(ModLooksTests.Tiefling)!;
        const uint hair = Locked + 1;
        ModLooks.Register(new ModStyle("races", "locked-hair", hair, LookItemKind.Hair, ModLooksTests.BraidBase.Value, [], null, LookUnlock.ModOnly));
        Assert.True(Appearance.Set(P, _original with { Hair = new(hair) }));
        Hear(new EditorBarberNews(1, EditorBarberNews.Staged));
        Hear(Draft(1, new() { Preset = preset.Id, Hair = hair, Skin = Locked }, _looks.GameLook(P.Value)));
        AppearanceRuntime.Pump(1);
        var result = Appearance.Of(P)!;
        Assert.Equal(preset.Id, result.Preset.Value);
        Assert.Equal(hair, result.Hair.Value);
        Assert.Equal(_original.Skin, result.Skin);
        Assert.Single(_looks.Logs, line => line.Contains("may not pick", StringComparison.Ordinal));
    }

    [Fact]
    public void A_finish_alone_is_not_a_visit()
    {
        Hear(Draft(1, new() { Shape = LookShapeValue.From(Tall) }, _original));
        AppearanceRuntime.Pump(1);
        Assert.Empty(_changing);
    }

    [Fact]
    public void Many_new_openings_cannot_keep_the_game_waiting_for_ever()
    {
        var bare = _original with { NewProportions = !_original.NewProportions };
        _looks.Setups[P.Value] = Component(bare);
        for (ulong opening = 1; opening <= 9; ++opening)
        {
            Hear(new EditorBarberNews(opening, EditorBarberNews.Staged));
            AppearanceRuntime.Pump(1);
            _now += 500;
        }
        Assert.Equal(bare, Assert.Single(_changing).Look);
    }

    [Fact]
    public void A_queued_draft_cannot_follow_a_reused_player_number_from_staging_to_finish()
    {
        Hear(new EditorBarberNews(1, EditorBarberNews.Staged));
        _looks.Keys[P.Value] = new(9, Guid.NewGuid());
        Hear(Draft(1, new() { Shape = LookShapeValue.From(Tall) }, _original));
        AppearanceRuntime.Pump(1);
        Assert.Empty(_changing);
        Assert.Empty(_looks.Store);
    }

    [Fact]
    public void The_wait_is_bounded_even_for_a_draft_that_cannot_be_read()
    {
        var bare = _original with { NewProportions = !_original.NewProportions };
        _looks.Setups[P.Value] = Component(bare);
        CharacterEditorDraftNet.Apply = static (_, _, _, _) => null;
        Submit(Draft(1, new() { Shape = LookShapeValue.From(Tall) }, bare));
        AppearanceRuntime.Pump(1);
        _now += CharacterEditorDraftNet.HoldMs;
        AppearanceRuntime.Pump(1);
        Assert.Equal(bare, Assert.Single(_changing).Look);
        Assert.False(CharacterEditorDraftNet.Holds(P));
    }

    [Fact]
    public void Invalid_bone_sizes_are_not_a_request_for_normal_proportions()
    {
        Assert.True(CharacterBody.Set(P, Tall));
        Submit(Draft(1, new()
        {
            Hair = ModLooksTests.Braid,
            Shape = new() { Proportions = new() { Bones = new() { ["j40"] = new() { Length = -1 } } } },
        }, _original));
        AppearanceRuntime.Pump(1);
        Assert.Equal(Tall, Appearance.Of(P)!.Shape);
        Assert.Equal(ModLooksTests.Braid, Appearance.Of(P)!.Hair.Value);
        Assert.Single(_editor.Logs, line => line.Contains("size", StringComparison.Ordinal));
    }

    [Fact]
    public void A_game_body_part_cannot_replace_a_style_or_a_part_in_the_mod_layer()
    {
        var item = CharacterCatalog.Parts(BodyPartSlot.Head).First(p => !p.IsMod).Id.Value;
        CharacterCatalog.RegisterPart(new(ModFeet), BodyPartSlot.Feet, "m:boots", "Boots", "m");
        Submit(Draft(1, new() { Hair = item, Parts = new() { ["Head"] = item, ["Feet"] = ModFeet } }, _original));
        AppearanceRuntime.Pump(1);
        var look = Appearance.Of(P)!;
        Assert.Equal(_original.Hair, look.Hair);
        Assert.Equal(new LookItemRef(ModFeet), Assert.Single(look.Parts).Value);
    }

    [Fact]
    public void Each_new_finish_cannot_start_the_same_game_updates_wait_again()
    {
        var game = _original with { NewProportions = !_original.NewProportions };
        _looks.Setups[P.Value] = Component(game);
        for (ulong opening = 1; opening <= 5; ++opening)
        {
            Submit(Draft(opening, new() { Shape = LookShapeValue.From(Tall) }, _original));
            AppearanceRuntime.Pump(1);
            _now += CharacterEditorDraftNet.BetweenDraftsMs;
        }
        Assert.Equal(game, Assert.Single(_changing).Look);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_size_waiting_to_be_sent_is_not_the_replacement_characters_size(bool keyUnavailable)
    {
        Assert.True(CharacterBody.Set(P, Tall));
        if (keyUnavailable) _looks.Keys[P.Value] = CharacterKey.None;
        CharacterEditorDraftNet.OwnShapeChanged(P, Tall);
        _looks.Keys[P.Value] = OtherKey;
        AppearanceRuntime.Pump(1);
        Assert.Empty(_sizes);
    }

    [Fact]
    public void A_peer_mapping_thats_out_of_date_does_not_get_the_size()
    {
        CharacterEditorDraftNet.OwnShapeChanged(P, Tall);
        CharacterEditorOpenNet.PeerOf = _ => _peer;
        Give(_peer, Other);
        AppearanceRuntime.Pump(1);
        Assert.Empty(_sizes);
    }

    [Fact]
    public void A_world_change_drops_both_pending_halves_even_if_the_roster_is_the_same()
    {
        Submit(Draft(1, new() { Shape = LookShapeValue.From(Tall) }, _original));
        CharacterEditorDraftNet.OwnShapeChanged(P, Tall);
        AppearanceRuntime.Pump(2);
        Assert.Empty(_sizes);
        Assert.Empty(_changing);
        Assert.Equal(BodyShape.Normal, Appearance.Of(P)!.Shape);
    }

    [Fact]
    public void Withdrawing_between_ticks_cannot_start_another_wait_for_the_same_change()
    {
        var game = _original with { NewProportions = !_original.NewProportions };
        _looks.Setups[P.Value] = Component(game);
        Hear(new EditorBarberNews(1, EditorBarberNews.Staged));
        AppearanceRuntime.Pump(1);
        Hear(new EditorBarberNews(1, EditorBarberNews.Nothing));
        Hear(new EditorBarberNews(2, EditorBarberNews.Staged));
        AppearanceRuntime.Pump(1);
        Assert.Equal(game, Assert.Single(_changing).Look);
    }

    [Fact]
    public void A_preset_that_left_while_the_draft_waited_cannot_clear_worn_parts()
    {
        var worn = _original.WithPart(BodyPartSlot.Head, LookItemRef.None);
        Assert.True(Appearance.Set(P, worn));
        var game = _original with { NewProportions = !_original.NewProportions };
        var preset = ModLooks.Preset(ModLooksTests.Tiefling)!;
        Submit(Draft(1, new() { Preset = preset.Id, Shape = LookShapeValue.From(Tall) }, game));
        AppearanceRuntime.Pump(1);
        Assert.Empty(_changing);
        ModLooks.Forget(preset.Mod);
        _looks.Setups[P.Value] = Component(game);
        AppearanceRuntime.Pump(1);
        Assert.Equal(worn with { NewProportions = game.NewProportions, Shape = Tall }, Appearance.Of(P));
    }

    [Fact]
    public void A_game_part_comes_only_with_the_preset_that_names_it_and_only_in_its_slot()
    {
        var heads = CharacterCatalog.Parts(BodyPartSlot.Head).Where(p => !p.IsMod).Select(p => p.Id).Take(2).ToArray();
        ModLooks.Register(new ModPreset("faces", "old", Locked, "Old", null, _original.Preset, _original with { Preset = new(Locked) },
            new Dictionary<BodyPartSlot, LookItemRef> { [BodyPartSlot.Head] = heads[0] }, null, null, LookUnlock.Always));
        LookOverlayValue Said(uint preset, string slot, LookItemRef item) =>
            CharacterEditorDraftNet.Known(new() { Preset = preset, Parts = new() { [slot] = item.Value } }, out _);
        Assert.Equal(heads[0].Value, Said(Locked, "Head", heads[0]).Parts!["Head"]);
        Assert.Null(Said(Locked, "Head", heads[1]).Parts);
        Assert.Null(Said(Locked, "Feet", heads[0]).Parts);
        Assert.Null(Said(0, "Head", heads[0]).Parts);
        Assert.Null(Said(ModLooksTests.Tiefling, "Head", heads[0]).Parts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_preset_that_left_takes_its_base_and_what_it_hid_along(bool beforeReceipt)
    {
        CharacterCatalog.RegisterPart(new(ModFeet), BodyPartSlot.Feet, "m:boots", "Boots", "m");
        var worn = _original.WithPart(BodyPartSlot.Feet, new(ModFeet));
        Assert.True(Appearance.Set(P, worn));
        var other = CharacterCatalog.Presets.First(p => !p.IsMod && p.Id != _original.Preset).Id;
        ModLooks.Register(new ModPreset("faces", "bare", Locked, "Bare", null, other, _original with { Preset = new(Locked) },
            new Dictionary<BodyPartSlot, LookItemRef> { [BodyPartSlot.Feet] = LookItemRef.None }, null, null, LookUnlock.Always));
        var game = _original with { Preset = other };
        if (beforeReceipt) ModLooks.Forget("faces");
        Submit(Draft(1, new() { Preset = Locked, Parts = new() { ["Feet"] = 0 } }, game));
        if (!beforeReceipt) ModLooks.Forget("faces");
        _looks.Setups[P.Value] = Component(game);
        AppearanceRuntime.Pump(1);
        AppearanceRuntime.Pump(1);
        Assert.Equal(worn, Appearance.Of(P));
    }

    [Fact]
    public void One_of_the_games_presets_is_still_that_choice_after_the_wait()
    {
        var preset = ModLooks.Preset(ModLooksTests.Tiefling)!;
        Assert.True(Appearance.Set(P, _original.WithPreset(new(preset.Id))));
        var game = _looks.GameLook(P.Value) with { NewProportions = !_original.NewProportions };
        Submit(Draft(1, new() { GamePreset = true }, game));
        AppearanceRuntime.Pump(1);
        Assert.Empty(_changing);
        _looks.Setups[P.Value] = Component(game);
        AppearanceRuntime.Pump(1);
        Assert.Equal(game, Appearance.Of(P));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_finish_cannot_carry_a_draft_into_another_world(bool hosting)
    {
        _editor.IsHosting = hosting;
        OpenBarber();
        CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Shape = Tall });
        _editor.ClientWorldSession++;
        Close();
        Assert.Empty(_drafts);
        Assert.Empty(_editor.AppliedBarberOverlays);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Wearing_a_locked_preset_is_not_permission_to_claim_its_new_parts_or_styles(bool namesPreset)
    {
        var head = CharacterCatalog.Parts(BodyPartSlot.Head).First(p => !p.IsMod).Id;
        const uint hair = Locked + 1;
        ModLooks.Register(new ModStyle("faces", "curl", hair, LookItemKind.Hair, _original.Hair.Value, [], null, LookUnlock.ModOnly));
        ModLooks.Register(new ModPreset("faces", "old", Locked, "Old", null, _original.Preset,
            _original with { Preset = new(Locked), Hair = new(hair) },
            new Dictionary<BodyPartSlot, LookItemRef> { [BodyPartSlot.Head] = head }, null, null, LookUnlock.ModOnly));
        var worn = (_original with { Preset = new(Locked) }).WithPart(BodyPartSlot.Feet, LookItemRef.None);
        Assert.True(Appearance.Set(P, worn)); // e.g. an old grant, before the mod supplied the head
        Submit(Draft(1, new() { Preset = namesPreset ? Locked : 0, Hair = hair, Parts = new() { ["Head"] = head.Value },
            Shape = LookShapeValue.From(Tall) }, _looks.GameLook(P.Value)));
        AppearanceRuntime.Pump(1);
        Assert.Equal(worn with { Shape = Tall }, Appearance.Of(P));
    }
}
