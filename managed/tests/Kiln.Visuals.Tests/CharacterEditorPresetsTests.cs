// SPDX-License-Identifier: MIT
// Mods' presets as tiles in the game's own creator and barber (0.2.0-dev.33.42). Above all the rule: whatever the player
// picks, a preset of a mod's is never in the bytes the game keeps, sends or saves. Then which tiles there are, when one is
// locked, which one is marked, and what is kept: a new character, the barber of an own world, the barber on a joined server.
using System.Buffers.Binary;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class CharacterEditorPresetsTests : IDisposable
{
    private const uint Fox = 0x7a000001, Cat = 0x7a000002, Owl = 0x7a000003, Head = 0x71000001;
    private static readonly EntityId P = new(10);
    private static readonly CharacterKey Key = new(7, Guid.Parse("11111111-2222-3333-4444-555555555555"));
    private static readonly Guid New = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    private readonly CharacterEditorTests.FakeEditorHost _host = new() { ApplyOnHost = true };
    private readonly VisualsRuntimeTests.MockVisualsHost _visuals = new();
    private readonly AppearanceTests.FakeLookHost _looks = new();
    private readonly NetPeer _peer = CharacterEditorOpenTests.Peer(5);
    private NetPeer? _server;
    private readonly List<EditorPresetTiles> _told = [];
    private readonly List<EditorBarberNews> _news = [];
    private readonly List<EditorBarberDraft> _drafts = [];
    private readonly List<string> _files = [];
    private long _now = 100_000;

    public CharacterEditorPresetsTests()
    {
        CharacterCatalog.ResetForTests();
        ModLooks.ResetForTests();
        CharacterCatalog.RegisterPart(new(Head), BodyPartSlot.Head, "faces:head", "Head", "faces");
        CharacterEditorRuntime.ResetForTests(_host);
        CharacterEditorRuntime.CallerOwnerOverride = static () => 101;
        CharacterEditorPresets.Background = static work => work();
        CharacterEditorPresets.Send = (_, m) => { _told.Add(Wire(m)); return true; };
        VisualsRuntime.Reset(_visuals);
        VisualsRuntime.TickThreadCheckOverride = static () => true;
        AppearanceRuntime.Reset(_looks);
        CharacterEditorOpenNet.PeerOf = p => p == P ? _peer : null;
        CharacterEditorOpenNet.Server = () => _server;
        CharacterEditorOpenNet.Now = () => _now;
        CharacterEditorDraftNet.SendNews = m => { _news.Add(m); return true; };
        CharacterEditorDraftNet.SendDraft = m => { _drafts.Add(m); return true; };
        CharacterEditorDraftNet.SendOwn = static (_, _) => true;
        typeof(NetPeer).GetProperty(nameof(NetPeer.Player))!.SetValue(_peer, P);
        _host.Held = AppearanceRuntime.HeldPreset;
    }

    public void Dispose()
    {
        foreach (var file in _files) File.Delete(file);
        AppearanceRuntime.Reset();
        CharacterEditorRuntime.ResetForTests(null);
        CharacterEditorOpenNet.ResetForTests();
        VisualsRuntime.Reset();
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
    }

    private static EditorPresetTiles Wire(EditorPresetTiles m)
    {
        var w = new NetWriter();
        EditorPresetTiles.Encode(m, w);
        var r = new NetReader(w.WrittenSpan);
        return EditorPresetTiles.Decode(ref r);
    }

    private static CharacterPresetInfo Game(int i) => CharacterCatalog.Presets
        .Where(p => p.Offered && CharacterCatalog.IsGameStyle(p.Hair) && CharacterCatalog.IsGameStyle(p.Beard)).ElementAt(i);
    private static CharacterLook Start => Game(0).Look;

    private static void Give(uint id, string mod = "faces", int basePreset = 1, bool inCreator = true, LookUnlock? unlock = null,
        string? preview = null, CharacterPresetRef? on = null)
    {
        var b = CharacterCatalog.Preset(on ?? Game(basePreset).Id)!;
        // a head of its own, another skin than its base's, the hair of yet another preset
        var look = b.Look with { Preset = new(id), Skin = Game(2).Skin, Hair = Game(3).Hair };
        ModLooks.Register(new ModPreset(mod, $"p{id:x}", id, $"Face {id & 0xff}", null, b.Id, look,
            new Dictionary<BodyPartSlot, LookItemRef> { [BodyPartSlot.Head] = new(Head) }, preview, null, unlock ?? LookUnlock.Always) { InCreator = inCreator });
    }

    private static void Frame(HudScreen hud = HudScreen.InGame) => CharacterEditorRuntime.OnUiFrame(hud);

    /// <summary>One frame, then the rule over every byte that left.</summary>
    private void FrameByTheRule()
    {
        Frame();
        foreach (var setup in _host.DraftWrites.Append(_host.DraftSetup).Concat(_drafts.Select(d => d.Setup)).Concat(_looks.Setups.Values)) ByTheRule(setup);
        foreach (var tile in _host.PresetLists.SelectMany(l => l)) Assert.True(CharacterCatalog.IsGamePreset(new(tile.Base)));
    }

    private static void ByTheRule(byte[] setup)
    {
        if (setup.AsSpan().IndexOfAnyExcept((byte)0) < 0) return;
        for (var i = 0; i + 4 <= setup.Length; i++)
            Assert.False(BinaryPrimitives.ReadUInt32LittleEndian(setup.AsSpan(i)) is Fox or Cat or Owl or Head, "a mod's number in the game's bytes");
        Assert.True(CharacterCatalog.IsGamePreset(CharacterLook.DecodeComponent(setup).Preset));
    }

    private void Creator()
    {
        _host.EnqueueOpened(CharacterEditorNative.ModeCreator, New, "Aldric", Start);
        FrameByTheRule();
    }

    private void Barber(CharacterLook? opened = null)
    {
        _host.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", opened ?? Start);
        FrameByTheRule();
    }

    private void Close(bool applied)
    {
        _host.EnqueueClosed(_host.Mode, applied, _host.CharacterGuid, "");
        FrameByTheRule();
    }

    private void Pick(uint tile)
    {
        var there = Assert.Single(_host.Tiles, t => t.Id == tile);
        Assert.False(there.Locked);
        _host.PickTile(tile, new(there.Base));
        FrameByTheRule();
    }

    private void PickGame(int i)
    {
        _host.PickTile(0, Game(i).Id);
        FrameByTheRule();
    }

    /// <summary>A world this game hosts, with the player's character in it.</summary>
    private void Host()
    {
        (_host.IsHosting, _host.LocalPlayer, _host.ClientWorldSession) = (true, P, 1);
        (_host.LocalCharacter, _host.Visit) = (Key, 1);
        Spawn();
        Tick();
    }

    private void Spawn()
    {
        var bytes = new byte[CharacterLook.ComponentSize];
        Start.EncodeComponent(bytes);
        _looks.Setups[P.Value] = bytes;
        _looks.Keys[P.Value] = Key;
        _looks.PlayerList.Add(P);
        AppearanceRuntime.Pump(1);
    }

    private static void Tick()
    {
        CharacterEditorRuntime.OnServiceTick(default);
        AppearanceRuntime.Pump(1);
        Frame();
    }

    /// <summary>A client on a server with this Kiln; both halves are this process.</summary>
    private void Join()
    {
        (_host.LocalPlayer, _host.ClientWorldSession, _server) = (P, 1, CharacterEditorOpenTests.Peer(uint.MaxValue));
        Spawn();
        Frame();
    }

    private void ServerSays()
    {
        _now += 1_000;
        AppearanceRuntime.Pump(1);
        if (_told.Count > 0) CharacterEditorPresets.OnTiles(_server!, _told[^1]);
        Frame();
    }

    /// <summary>The game's own half, then the draft, reach the server.</summary>
    private void Arrive()
    {
        foreach (var m in _news) CharacterEditorDraftNet.OnNews(_peer, m);
        _news.Clear();
        _looks.Setups[P.Value] = (byte[])_host.DraftSetup.Clone();
        AppearanceRuntime.Pump(1);
        foreach (var d in _drafts) CharacterEditorDraftNet.OnDraft(_peer, d);
        for (var i = 0; i < 3; i++) AppearanceRuntime.Pump(1);
        foreach (var setup in _looks.Setups.Values) ByTheRule(setup);
        _drafts.Clear();
        _now += 5_000;
    }

    private static CharacterLook Worn => Appearance.Of(P)!;
    private (ulong Key, uint Flags) Marked => _host.Marks.Count == 0 ? default : _host.Marks[^1];

    // ---- nobody asks ----

    [Fact]
    public void Without_a_preset_that_asks_nothing_is_said_read_or_sent()
    {
        Give(Fox, inCreator: false, preview: "/nowhere.png");
        Frame();
        Creator();
        Close(true);
        Host();
        _host.LocalPlayer = EntityId.None;  // as a server for others
        AppearanceRuntime.Pump(1);
        _host.LocalPlayer = P;
        Barber();
        Close(false);
        Assert.Empty(_host.PresetLists);
        Assert.Empty(_host.Marks);
        Assert.Empty(_host.Images);
        Assert.Empty(_told);
        Assert.Empty(CharacterEditor.PresetTiles);
        Assert.DoesNotContain(_host.Logs, l => l.Contains("tile", StringComparison.Ordinal));
    }

    // ---- the list ----

    [Fact]
    public void Tiles_come_by_mod_and_block_in_the_same_order_each_time()
    {
        Give(Owl, "b");
        Give(Cat, "a", basePreset: 1);
        Give(Fox, "b", basePreset: 1);   // the same base twice
        Give(0x7a000009, "a", inCreator: false);
        Frame();
        Assert.Equal([Owl, Fox, Cat], _host.Tiles.Select(t => t.Id));
        Assert.All(_host.Tiles, t => Assert.Equal((Game(1).Id.Value, false, false, 0ul), (t.Base, t.Locked, t.BaseKnown, t.Image)));
        Assert.Equal("Face 3", _host.Tiles[0].Name);
        Assert.Equal([Owl, Fox, Cat], CharacterEditor.PresetTiles.Select(p => p.Id.Value));
        Assert.All(CharacterEditor.PresetTiles, p => Assert.True(p.InCreator));

        ModLooks.Forget("b");
        Give(Owl, "b");
        Give(Fox, "b", basePreset: 1);
        Frame();
        Assert.Equal([Owl, Fox, Cat], _host.Tiles.Select(t => t.Id));
        var said = _host.PresetLists.Count;
        for (var i = 0; i < 5; i++) Frame();
        Assert.Equal(said, _host.PresetLists.Count);
    }

    [Fact]
    public void A_full_tab_leaves_the_last_ones_out_and_names_them_once()
    {
        var room = CharacterEditorPresets.TabHolds - CharacterCatalog.Presets.Count(p => p.Offered);
        for (var i = 0; i < room + 2; i++) Give(0x7b000000u + (uint)i);
        Frame();
        Creator();
        Assert.Equal(room, _host.Tiles.Length);
        Assert.Equal(0x7b000000u, _host.Tiles[0].Id);
        Assert.Equal(room, CharacterEditor.PresetTiles.Count);
        var line = Assert.Single(_host.Logs, l => l.StartsWith("Warn", StringComparison.Ordinal));
        Assert.Contains($"faces:p{0x7b000000u + (uint)room:x}, faces:p{0x7b000001u + (uint)room:x}", line);
    }

    [Fact]
    public void A_build_without_the_places_says_so_once_and_keeps_the_games_list()
    {
        _host.PresetTilesAvailable = false;
        Give(Fox);
        Frame();
        Creator();
        Assert.False(CharacterEditor.PresetTilesAvailable);
        Assert.Empty(_host.PresetLists);
        Assert.Empty(_host.Marks);
        Assert.Empty(CharacterEditor.PresetTiles);
        Assert.Single(_host.Logs, l => l.Contains(CharacterEditor.PresetTilesCapability, StringComparison.Ordinal));
    }

    [Fact]
    public void The_creator_locks_every_rule_that_needs_a_character()
    {
        Give(Fox);
        Give(Cat, unlock: LookUnlock.ModOnly);
        Give(Owl, unlock: LookUnlock.When(static _ => true));
        Creator();
        Assert.Equal([false, true, true], _host.Tiles.Select(t => t.Locked));
    }

    [Fact]
    public void An_own_world_asks_the_rule_on_its_tick_and_again_while_the_barber_is_open()
    {
        var open = false;
        var asked = 0;
        Give(Fox, unlock: LookUnlock.When(p => { asked++; return p == P && open; }));
        Give(Cat, unlock: LookUnlock.ModOnly);
        Host();
        Assert.Equal([true, true], _host.Tiles.Select(t => t.Locked));
        open = true;
        Barber();
        Tick();   // an opening asks at once
        Assert.Equal([false, true], _host.Tiles.Select(t => t.Locked));
        open = false;
        var before = asked;
        for (var i = 0; i < 5; i++) Tick();
        Assert.Equal(before, asked);
        _now += 10_000;
        Tick();
        Assert.Equal((before + 1, true), (asked, _host.Tiles[0].Locked));
    }

    // ---- a new character ----

    [Fact]
    public void A_new_character_keeps_the_mods_face_and_the_game_keeps_the_base()
    {
        Give(Fox);
        Frame();
        Creator();
        Pick(Fox);

        var now = CharacterEditor.CurrentLook!;
        Assert.Equal((new CharacterPresetRef(Fox), Game(2).Skin, Game(3).Hair), (now.Preset, now.Skin, now.Hair));
        Assert.Equal(new LookItemRef(Head), now.Parts[BodyPartSlot.Head]);
        var bytes = CharacterLook.DecodeComponent(_host.DraftSetup);
        Assert.Equal((Game(1).Id, Game(2).Skin, Game(3).Hair), (bytes.Preset, bytes.Skin, bytes.Hair));
        Assert.Contains(_host.PreviewParts[^1].Items, i => i == ((uint)VisualSlot.BodyHead, Head));   // the figure at once
        Assert.Equal((ulong)Fox, Marked.Key);

        // a colour after it leaves the face
        (bytes with { Eyes = Game(4).Eyes }).EncodeComponent(_host.DraftSetup);
        FrameByTheRule();
        Assert.Equal((new CharacterPresetRef(Fox), Game(4).Eyes), (CharacterEditor.CurrentLook!.Preset, CharacterEditor.CurrentLook.Eyes));

        Close(true);
        var (id, saved) = Assert.Single(_host.SavedOverlays);
        Assert.Equal((New, Fox, Head), (id, saved.Preset, saved.Parts!["Head"]));
    }

    [Theory]
    [InlineData(1)]   // the face's own base
    [InlineData(4)]
    public void One_of_the_games_after_it_leaves_nothing_of_the_mod(int game)
    {
        Give(Fox);
        Creator();
        Pick(Fox);
        PickGame(game);
        Assert.Equal(Game(game).Look with { NewProportions = Start.NewProportions }, CharacterEditor.CurrentLook);
        Assert.True(_host.PreviewParts[^1].IsGame);
        Close(true);
        Assert.Empty(_host.SavedOverlays);
    }

    [Fact]
    public void A_face_brings_the_body_and_voice_of_its_base()
    {
        CharacterPresetInfo[] bases = [.. CharacterCatalog.Presets.Where(static p => p.Offered).GroupBy(static p => p.Body).Select(static g => g.Last())];
        Assert.Equal(2, bases.Length);
        Give(Fox, on: bases[0].Id);
        Give(Cat, on: bases[1].Id);
        Creator();
        foreach (var (tile, b) in new[] { (Fox, bases[0]), (Cat, bases[1]), (Fox, bases[0]) })
        {
            Pick(tile);
            var bytes = CharacterLook.DecodeComponent(_host.DraftSetup);
            Assert.Equal((b.Id, b.Body, b.Voice), (bytes.Preset, bytes.Body, bytes.Voice));
            Assert.Equal((new CharacterPresetRef(tile), b.Body), (CharacterEditor.CurrentLook!.Preset, CharacterEditor.CurrentLook.Body));
        }
    }

    [Fact]
    public void Two_faces_on_one_base_follow_each_other_and_a_mods_size_stays()
    {
        Give(Fox);
        Give(Cat);
        Creator();
        CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Shape = BodyShape.Uniform(1.1f) });
        Pick(Fox);
        Pick(Cat);
        Assert.Equal((new CharacterPresetRef(Cat), 1.1f), (CharacterEditor.CurrentLook!.Preset, CharacterEditor.CurrentLook.Shape.Height));
        Close(false);
        Assert.Empty(_host.SavedOverlays);
        Creator();
        Assert.Equal(Start.Preset, CharacterEditor.CurrentLook!.Preset);
    }

    [Fact]
    public void An_answer_to_an_older_pick_changes_nothing()
    {
        Give(Fox);
        Creator();
        _host.PickTile(Fox, Game(1).Id);
        _host.PickTile(0, Game(4).Id);   // both before Kiln looked
        FrameByTheRule();
        Assert.Empty(_host.DraftWrites);
        Assert.Equal(Game(4).Id, CharacterEditor.CurrentLook!.Preset);
        Assert.Empty(CharacterEditor.CurrentLook.Parts);
    }

    // ---- the barber of an own world ----

    [Fact]
    public void The_barber_gives_the_face_marks_it_next_time_and_takes_it_off_again()
    {
        Give(Fox);
        Host();
        Barber();
        Pick(Fox);
        Close(true);
        Tick();
        Assert.Equal((new CharacterPresetRef(Fox), new LookItemRef(Head)), (Worn.Preset, Worn.Parts[BodyPartSlot.Head]));
        Assert.Equal(Game(1).Id, _looks.GameLook(P.Value).Preset);
        Assert.Equal(Fox, _looks.Store[Key].Preset);

        Barber(_looks.GameLook(P.Value));
        Assert.Equal(((ulong)Fox, 0u), Marked);
        PickGame(1);   // its own base: the game's bytes are hardly any different, Kiln's layer has to say it
        Assert.Equal((0ul, CharacterEditorNative.DraftHasMore), Marked);
        Assert.Equal(Game(1).Id, CharacterEditor.CurrentLook!.Preset);
        Close(true);
        Tick();
        Assert.Equal(Game(1).Id, Worn.Preset);
        Assert.Empty(Worn.Parts);
        Assert.False(_looks.Store.ContainsKey(Key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cancel_and_reset_give_the_character_back_as_it_was(bool reset)
    {
        Give(Fox);
        Give(Cat);
        Host();
        Barber();
        Pick(Fox);
        Close(true);
        Tick();
        var before = Worn;
        var bytes = _looks.GameLook(P.Value);
        Barber(bytes);
        Pick(Cat);
        if (reset)
        {
            _host.ResetTo(bytes);
            FrameByTheRule();
            Assert.Equal(((ulong)Fox, 0u), Marked);
            Assert.Equal(bytes, CharacterEditor.CurrentLook! with { BarberHair = false, BarberBeard = false });
        }
        Close(reset);
        Tick();
        Assert.Equal(before, Worn);
    }

    [Fact]
    public void Another_hair_leaves_the_mark_and_another_mods_draft_moves_it()
    {
        Give(Fox);
        Give(Cat);
        Host();
        Barber();
        Pick(Fox);
        Close(true);
        Tick();
        Barber(_looks.GameLook(P.Value));
        (CharacterLook.DecodeComponent(_host.DraftSetup) with { Hair = Game(5).Hair }).EncodeComponent(_host.DraftSetup);
        FrameByTheRule();
        Assert.Equal((ulong)Fox, Marked.Key);
        CharacterEditor.SetDraft(CharacterEditor.CurrentLook!.WithPreset(new(Cat)));   // a picker of a mod's own
        Assert.Equal(((ulong)Cat, CharacterEditorNative.DraftHasMore), Marked);
        CharacterEditor.SetDraft(CharacterEditor.CurrentLook!.WithPreset(Game(4).Id));
        Assert.Equal((0ul, 0u), Marked);
    }

    [Fact]
    public void A_draft_the_game_cant_see_turns_the_barbers_apply_on()
    {
        Host();
        Barber();
        CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Shape = BodyShape.Uniform(1.1f) });
        Assert.Equal((0ul, CharacterEditorNative.DraftHasMore), Marked);
        Assert.Empty(_host.PresetLists);
    }

    [Fact]
    public void A_change_that_carries_a_mods_preset_all_the_same_is_taken_as_its_base()
    {
        Give(Fox, unlock: LookUnlock.ModOnly);
        Host();
        (Start with { Preset = new(Fox) }).EncodeComponent(_looks.Setups[P.Value]);
        AppearanceRuntime.Pump(1);
        AppearanceRuntime.Pump(1);
        ByTheRule(_looks.Setups[P.Value]);
        Assert.NotEqual(new CharacterPresetRef(Fox), Worn.Preset);   // its rule said no
    }

    // ---- the saves of other releases ----

    // Every release since 0.2.0-dev.33.34 reads and writes these words.
    private static string SavedFox(string parts) => $"{{\"Body\":null,\"Preset\":{Fox},\"Voice\":0,\"Hair\":0,\"Beard\":0,\"HairColor\":0," +
        $"\"BeardColor\":0,\"Skin\":0,\"EyeBrows\":0,\"Eyes\":0{parts}}}";
    private static string Saved(LookOverlayValue v) => System.Text.Json.JsonSerializer.Serialize(v);

    [Fact]
    public void A_picked_face_saves_the_same_words_as_one_set_by_code()
    {
        var words = SavedFox($",\"Parts\":{{\"Head\":{Head}}}");
        Give(Fox);
        Creator();
        Pick(Fox);
        Close(true);
        Assert.Equal(words, Saved(Assert.Single(_host.SavedOverlays).Overlay));

        Host();
        Assert.True(Appearance.Set(P, Worn.WithPreset(new(Fox))));
        Assert.Equal(words, Saved(_looks.Store[Key]));
        Assert.True(Appearance.Set(P, Worn.WithPreset(Game(1).Id)));
        Barber(_looks.GameLook(P.Value));
        Pick(Fox);
        Close(true);
        Tick();
        Assert.Equal(words, Saved(_looks.Store[Key]));

        Barber(_looks.GameLook(P.Value));   // and one of the game's own over it leaves no word
        PickGame(1);
        Close(true);
        Tick();
        Assert.False(_looks.Store.TryGetValue(Key, out var left) && !left.IsEmpty);
    }

    [Fact]
    public void A_look_an_older_kiln_saved_stays_as_it_was()
    {
        Give(Fox);
        var game = Start.WithPreset(Game(1).Id);
        foreach (var parts in new[] { "", $",\"Parts\":{{\"Head\":{Head}}}" })
        {
            var read = System.Text.Json.JsonSerializer.Deserialize<LookOverlayValue>(SavedFox(parts))!;
            var look = read.Over(game);
            Assert.Equal((new CharacterPresetRef(Fox), parts.Length != 0), (look.Preset, look.Parts.ContainsKey(BodyPartSlot.Head)));   // no part it didn't have
            Assert.Equal(SavedFox(parts), Saved(read));
        }
    }

    // ---- a mod that reloads or goes ----

    [Fact]
    public void A_mod_that_goes_while_its_face_is_picked_shows_the_base_and_comes_back()
    {
        Give(Fox);
        Host();
        Barber();
        Pick(Fox);
        ModLooks.Forget("faces");
        FrameByTheRule();
        Assert.Empty(_host.Tiles);
        Assert.Empty(CharacterEditor.PresetTiles);
        Give(Fox);
        FrameByTheRule();
        Assert.Single(_host.Tiles);
        Assert.Equal((ulong)Fox, Marked.Key);
        ModLooks.Forget("faces");
        Close(true);
        Tick();
        Assert.Equal(Game(1).Id, _looks.GameLook(P.Value).Preset);
        Assert.Equal(Fox, _looks.Store[Key].Preset);   // the player's choice waits for the mod
        Give(Fox);
        AppearanceRuntime.Pump(1);
        Barber(_looks.GameLook(P.Value));
        Assert.Equal((ulong)Fox, Marked.Key);
    }

    [Fact]
    public void A_pick_whose_mod_went_the_same_moment_is_the_base()
    {
        Give(Fox);
        Creator();
        _host.PickTile(Fox, Game(1).Id);
        ModLooks.Forget("faces");
        FrameByTheRule();
        Assert.Equal(Game(1).Id, CharacterEditor.CurrentLook!.Preset);
        Close(true);
        Assert.Empty(_host.SavedOverlays);
    }

    // ---- a joined server ----

    [Fact]
    public void A_joined_server_says_which_tiles_there_are_and_keeps_the_choice()
    {
        var allowed = false;
        Give(Fox);
        Give(Cat, unlock: LookUnlock.When(_ => allowed));
        Join();
        Assert.Empty(_host.Tiles);   // no word yet
        ServerSays();
        Assert.Equal([(Fox, false), (Cat, true)], _host.Tiles.Select(t => (t.Id, t.Locked)));
        ServerSays();
        Assert.Single(_told);
        allowed = true;
        _now += 10_000;
        ServerSays();
        Assert.Equal([false, false], _host.Tiles.Select(t => t.Locked));

        Barber();
        Pick(Fox);
        Close(true);
        Arrive();
        Assert.Equal((new CharacterPresetRef(Fox), new LookItemRef(Head)), (Worn.Preset, Worn.Parts[BodyPartSlot.Head]));
        ServerSays();
        Assert.Equal(Fox, _told[^1].Own);

        Barber(_looks.GameLook(P.Value));
        Assert.Equal((ulong)Fox, Marked.Key);
        PickGame(1);
        Close(true);
        Arrive();
        Assert.Equal(Game(1).Id, Worn.Preset);
        Assert.Empty(Worn.Parts);
    }

    [Fact]
    public void A_joined_server_refuses_a_locked_face_whatever_the_client_says()
    {
        Give(Fox, unlock: LookUnlock.ModOnly);
        Join();
        ServerSays();
        Assert.True(Assert.Single(_host.Tiles).Locked);
        Barber();
        _host.PickTile(Fox, Game(1).Id);
        FrameByTheRule();
        Close(true);
        Arrive();
        Assert.NotEqual(new CharacterPresetRef(Fox), Worn.Preset);
        Assert.Empty(Worn.Parts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_allowed_face_brings_the_locked_hair_and_colour_it_names(bool hosted)
    {
        const uint braid = 0x7c000001, ember = 0x7c000002;
        ModLooks.Register(new ModStyle("faces", "braid", braid, LookItemKind.Hair, Game(3).Hair.Value, [], null, LookUnlock.ModOnly));
        ModLooks.Register(new ModColor("faces", "ember", ember, "Ember", CharacterColorKind.Skin, new Color(0xb8, 0x45, 0x2c), new Color(0xb8, 0x45, 0x2c),
            CharacterColorRef.None, LookUnlock.ModOnly));
        Give(Fox);
        var plain = ModLooks.Preset(Fox)!;
        ModLooks.Register(plain with { Look = plain.Look with { Hair = new(braid), Skin = new(ember) } });
        if (hosted) Host();
        else
        {
            Join();
            ServerSays();
            Barber();   // the colour alone, without the face: refused
            CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Skin = new(ember) });
            Close(true);
            Arrive();
            Assert.NotEqual(new CharacterColorRef(ember), Worn.Skin);
        }
        Barber(hosted ? null : _looks.GameLook(P.Value));
        Pick(Fox);
        Close(true);
        if (hosted) Tick();
        else Arrive();
        Assert.Equal((new CharacterPresetRef(Fox), new LookItemRef(braid), new CharacterColorRef(ember)), (Worn.Preset, Worn.Hair, Worn.Skin));
    }

    [Fact]
    public void A_server_that_cant_keep_it_or_lacks_the_mod_has_no_tile()
    {
        Give(Fox);
        Frame();
        Assert.Single(_host.Tiles);   // the main menu's creator
        (_host.LocalPlayer, _host.ClientWorldSession) = (P, 1);   // no Kiln, or 33.x
        Frame();
        Assert.Empty(_host.Tiles);
        _server = CharacterEditorOpenTests.Peer(uint.MaxValue);
        CharacterEditorPresets.OnTiles(_server, new(0, []));
        Frame();
        Assert.Empty(_host.Tiles);
        CharacterEditorPresets.OnTiles(CharacterEditorOpenTests.Peer(6), new(0, [(Fox, true)]));   // somebody else
        Frame();
        Assert.Empty(_host.Tiles);
        CharacterEditorPresets.OnTiles(_server, new(0, [(Fox, true), (Owl, true)]));   // Owl: not here
        Frame();
        Assert.Equal(Fox, Assert.Single(_host.Tiles).Id);
        CharacterEditorPresets.OnClientDisconnected();
        Frame();
        Assert.Empty(_host.Tiles);
        (_host.LocalPlayer, _host.ClientWorldSession, _server) = (EntityId.None, 0, null);
        Frame();
        Assert.Single(_host.Tiles);
    }

    [Fact]
    public void The_server_tells_again_when_its_mods_change_and_forgets_who_left()
    {
        Join();
        ServerSays();
        Assert.Empty(_told);
        Give(Fox);
        ServerSays();
        Assert.Equal([(Fox, true)], _told[^1].Tiles);
        ModLooks.Forget("faces");
        ServerSays();
        Assert.Empty(_told[^1].Tiles);
        Assert.Equal(2, _told.Count);
        ServerSays();
        Assert.Equal(2, _told.Count);
        Give(Fox);
        ServerSays();
        CharacterEditorPresets.OnPeerLeft(_peer);
        ServerSays();
        Assert.Equal(4, _told.Count);
    }

    [Fact]
    public void Another_character_under_the_same_number_and_another_world_are_told_anew()
    {
        var allowed = true;
        Give(Fox, unlock: LookUnlock.When(_ => allowed));
        Join();
        ServerSays();
        Assert.Equal([(Fox, true)], Assert.Single(_told).Tiles);
        allowed = false;
        _looks.Keys[P.Value] = new CharacterKey(8, Guid.NewGuid());
        ServerSays();
        Assert.Equal([(Fox, false)], _told[^1].Tiles);
        CharacterEditorPresets.OnServerStopping();
        ServerSays();
        Assert.Equal(3, _told.Count);
    }

    [Fact]
    public void A_rules_answer_ends_with_the_world()
    {
        Give(Fox, unlock: LookUnlock.When(static _ => true));
        Host();
        Barber();
        Tick();
        Frame();
        Assert.False(Assert.Single(_host.Tiles).Locked);
        CharacterEditorDraftNet.OnServerStopping();
        Frame();
        Assert.True(Assert.Single(_host.Tiles).Locked);
        Tick();
        Frame();
        Assert.False(Assert.Single(_host.Tiles).Locked);
    }

    // ---- pictures ----

    // Native reads the picture (characters/tests/tile_picture_test.cpp); here only which file goes where.
    private string Picture(params byte[] content)
    {
        var file = Path.Combine(Path.GetTempPath(), $"kiln-tile-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(file, content);
        _files.Add(file);
        return file;
    }

    [Fact]
    public void A_presets_picture_is_on_its_tile_once_a_page_is_open_and_goes_with_it()
    {
        var file = Picture(0x89, 1);
        Give(Fox, preview: file);
        Give(Cat, preview: file + ".missing");
        Give(Owl, preview: Picture(1, 2, 3));   // no PNG
        Frame();
        Assert.Empty(_host.Images);
        Creator();
        Frame();
        var ((_, key), image) = Assert.Single(_host.Images);
        Assert.Equal((CharacterEditorPresets.PictureWidth, CharacterEditorPresets.PictureHeight), (image.W, image.H));
        Assert.Equal([0x89, 1], image.Rgba);
        Assert.Equal([key, 0ul, 0ul], _host.Tiles.Select(t => t.Image));
        Assert.Equal(2, _host.Logs.Count(l => l.Contains("can't be shown", StringComparison.Ordinal)));

        ModLooks.Forget("faces");   // a reload with another picture
        Give(Fox, preview: Picture(0x89, 2));
        Frame();
        Frame();
        Assert.Equal(Assert.Single(_host.Images).Key.ImageKey, _host.Tiles[0].Image);
        Assert.NotEqual(key, _host.Tiles[0].Image);
        Assert.Equal(2, _host.ImageUploadCount);

        ModLooks.Forget("faces");
        Frame();
        Assert.Empty(_host.Images);
    }

    [Fact]
    public void The_first_list_for_a_replacement_character_never_marks_the_old_face()
    {
        Give(Fox);
        Join();
        Assert.True(Appearance.Set(P, Start.WithPreset(new(Fox))));
        ServerSays();
        Assert.Equal(Fox, _told[^1].Own);
        _looks.Keys[P.Value] = new CharacterKey(8, Guid.NewGuid());
        ServerSays();
        Assert.Equal(0u, _told[^1].Own);
    }

    [Fact]
    public void Removing_the_last_tile_retries_a_failed_notification()
    {
        Give(Fox);
        Join();
        ServerSays();
        Assert.Single(_host.Tiles);
        var attempts = 0;
        CharacterEditorPresets.Send = (_, m) =>
        {
            if (++attempts == 1) return false;
            _told.Add(Wire(m));
            return true;
        };
        ModLooks.Forget("faces");
        ServerSays();
        ServerSays();
        Assert.Empty(_told[^1].Tiles);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void A_joined_page_reads_only_the_pictures_it_offers_and_follows_the_server_list()
    {
        Give(Fox, preview: Picture(0x89, 1));
        Give(Cat, preview: Picture(0x89, 2));
        Join();
        CharacterEditorPresets.OnTiles(_server!, new(0, [(Cat, true)]));
        Barber();
        Frame();
        Assert.Equal(new byte[] { 0x89, 2 }, Assert.Single(_host.Images).Value.Rgba);
        Assert.NotEqual(0ul, Assert.Single(_host.Tiles).Image);
        CharacterEditorPresets.OnTiles(_server!, new(0, [(Fox, true)]));
        Frame();
        Frame();
        Assert.Equal(new byte[] { 0x89, 1 }, Assert.Single(_host.Images).Value.Rgba);
        Assert.NotEqual(0ul, Assert.Single(_host.Tiles).Image);
    }
}
