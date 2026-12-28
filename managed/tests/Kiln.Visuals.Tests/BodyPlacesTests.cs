// SPDX-License-Identifier: MIT
// Parts in mods' places on the player character and hidden regions of the body (0.2.0-dev.33.34, experimental KILNX037):
// BodyPlaces and BodyRegions on the server (saved in the look layer, drawn, look events, presets) and on a joined client
// (what the server sent, TryOn). The blocks that make places are tested in Kiln.Blocks.Tests.
using System.Text.Json;
using Kiln;
using Xunit;

namespace VisualsTests;

#pragma warning disable KILNX037 // experimental body place APIs under test

[Collection("VisualsRuntime")]
public sealed class BodyPlacesTests : IDisposable
{
    private sealed class FakeLookHost : IAppearanceHost
    {
        public readonly List<EntityId> PlayerList = [];
        public readonly Dictionary<uint, byte[]> Setups = new();
        public readonly Dictionary<uint, CharacterKey> Keys = new();
        public readonly Dictionary<CharacterKey, LookOverlayValue> Store = new();
        public readonly List<(uint Entity, PlacedDraw? Draw)> Places = [];
        public readonly List<string> Logs = [];
        public bool Joined;

        public IReadOnlyList<EntityId> Players => PlayerList;
        public bool Exists(EntityId entity) => Setups.ContainsKey(entity.Value);
        public byte[]? ReadSetup(EntityId entity) => Setups.TryGetValue(entity.Value, out var b) ? (byte[])b.Clone() : null;

        public Task<bool>? WriteSetup(EntityId entity, byte[] setup)
        {
            if (!Setups.ContainsKey(entity.Value) || setup.Length != CharacterLook.ComponentSize) return null;
            Setups[entity.Value] = (byte[])setup.Clone();
            return Task.FromResult(true);
        }

        public CharacterKey KeyOf(EntityId entity) => Keys.GetValueOrDefault(entity.Value);
        public (CharacterKey Key, ulong Visit) IdentityOf(EntityId entity) => (KeyOf(entity), 1);
        /// <summary>Characters whose saved look is read and holds no look (<see cref="Store"/> holds what it is).</summary>
        public readonly HashSet<CharacterKey> UnreadableKeys = [];
        public int Saves;

        public LookOverlayValue? LoadOverlay(CharacterKey character) =>
            !UnreadableKeys.Contains(character) && Store.TryGetValue(character, out var v) ? v.Copy() : null;
        public bool Unreadable(CharacterKey character) => UnreadableKeys.Contains(character);

        public void SaveOverlay(CharacterKey character, LookOverlayValue? value)
        {
            Saves++;
            if (value is null || value.IsEmpty) Store.Remove(character);
            else Store[character] = value.Copy();
        }

        public void Draw(EntityId entity, VisualSlot slot, VisualOverride? entry) { }
        public void DrawShape(EntityId entity, BodyShape? shape) { }
        public void ClearShapes() { }
        public void ApplyPhysics(EntityId entity, BodyShape? shape) { }
        public void ClearPhysics() { }
        public Action<EntityId, PlacedDraw?>? OnPlaces;
        public void DrawPlaces(EntityId entity, PlacedDraw? draw)
        {
            Places.Add((entity.Value, draw));
            OnPlaces?.Invoke(entity, draw);
        }
        public bool JoinedClient => Joined;
        public bool IsClient => Joined;
        public void Log(LogLevel level, string text) => Logs.Add($"{level}: {text}");
    }

    /// <summary>The network and native's table behind the real BodyPartSync.</summary>
    private sealed class FakePartHost : IBodyPartHost
    {
        public bool IsServer { get; init; }
        public bool IsClient { get; init; }
        public uint ClientWorldSession { get; init; }
        public int MaxMessageBytes => BodyPartWire.MaxMessageBytes;
        public readonly List<(ushort Message, byte[] Body)> Sent = [];
        public readonly List<(ushort Message, byte[] Body)> ToPeer = [];
        public readonly Dictionary<uint, PlacedDraw> Table = [];
        public void Broadcast(ushort message, byte[] body) => Sent.Add((message, body));
        public void Send(object peer, ushort message, byte[] body) => ToPeer.Add((message, body));
        public PlacedPartState State(uint entity, uint place) => PlacedPartState.NoPose;
        public void Log(LogLevel level, string text) { }

        public bool Native(uint entity, PlacedDraw? draw)
        {
            if (draw is null) Table.Remove(entity);
            else Table[entity] = draw;
            return true;
        }
    }

    private readonly VisualsRuntimeTests.MockVisualsHost _visuals = new();
    private readonly FakeLookHost _host = new();
    private readonly List<CharacterLookChangingEvent> _changing = [];
    private readonly List<BodyPartsShownEvent> _shown = [];
    private readonly List<IDisposable> _subs = [];
    private readonly Action<IReadOnlyList<PlacedPartDef>> _oldPublish = BodyPlaceCatalog.Publish;
    private readonly Action<uint, PlacedDraw?>? _oldWrite = BodyPlacesClient.Write;
    private readonly List<(uint Entity, PlacedDraw? Draw)> _written = [];
    private Action<CharacterLookChangingEvent>? _handler;

    private static readonly EntityId P = new(10);
    private static readonly CharacterKey Key = new(7, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"));
    private static readonly Color Copper = new(0xb8, 0x73, 0x33);
    private static readonly Guid EarShape = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private const uint Pack = 0x51a0d001, Cape = 0x51a0d002, Ears = 0x51a0d003;

    public BodyPlacesTests()
    {
        CharacterCatalog.ResetForTests();
        ModLooks.ResetForTests();
        BodyPlaceCatalog.ResetForTests();
        BodyPlaceCatalog.Publish = _ => { };
        BodyPlacesClient.Reset();
        VisualsRuntime.Reset(_visuals);
        VisualsRuntime.TickThreadCheckOverride = () => true;
        VisualsRuntime.CallerOwnerOverride = () => 100;
        AppearanceRuntime.Reset(_host);
        _subs.Add(Events.On<CharacterLookChangingEvent>(e =>
        {
            _changing.Add(e);
            _handler?.Invoke(e);
        }));
        _subs.Add(Events.On<BodyPartsShownEvent>(_shown.Add));

        Place("back");
        Place("head-top");
        Part("pack", Pack, "back");
        Part("cape", Cape, "back");
        Part("ears", Ears, "head-top", "m:human-ears");
        BodyPlaceCatalog.Register(new ModRegion("m", "human-ears", "m:human-ears", "Ears", BodyPartSlot.Head, EarShape));
    }

    public void Dispose()
    {
        StandInItems.Set([]);
        foreach (var s in _subs) s.Dispose();
        AppearanceRuntime.Reset();
        VisualsRuntime.Reset();
        BodyPlacesClient.Reset();
        BodyPlacesClient.Write = _oldWrite;
        BodyPlaceCatalog.ResetForTests();
        BodyPlaceCatalog.Publish = _oldPublish;
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
    }

    private static void Place(string name) =>
        Assert.True(BodyPlaceCatalog.TryRegister(new ModPlace("m", name, $"m:{name}", name, null, LookUnlock.Always), out _));

    private static void Part(string name, uint item, string place, params string[] regions) =>
        BodyPlaceCatalog.Register(new ModPlacedPart("m", name, item, $"m:{place}", name,
            new PlacedPartDef(item, BodyPlaceCatalog.NumberOf($"m:{place}"), 0, 0, 0, 0, 0, 0, [new(0, Guid.Empty, 0)], []), regions));

    private static uint Number(string place) => BodyPlaceCatalog.NumberOf($"m:{place}");

    private static CharacterPresetInfo Preset(int i = 0) => CharacterCatalog.Presets
        .Where(p => p.Offered && CharacterCatalog.IsGameStyle(p.Hair) && CharacterCatalog.IsGameStyle(p.Beard)).ElementAt(i);

    private void Spawn(EntityId e, CharacterLook look)
    {
        var b = new byte[CharacterLook.ComponentSize];
        look.EncodeComponent(b);
        _host.Setups[e.Value] = b;
        _host.PlayerList.Add(e);
        _host.Keys[e.Value] = Key;
    }

    private void Join()
    {
        Spawn(P, Preset().Look);
        AppearanceRuntime.Pump(1);
        _changing.Clear();
        _host.Places.Clear();
    }

    private PlacedDraw? LastDraw => _host.Places[^1].Draw;

    [Fact]
    public void Set_Of_and_Clear_save_the_place_and_draw_it()
    {
        Join();
        Assert.True(BodyPlaces.Set(P, "m:back", new LookItemRef(Pack), new PartColors { Main = Copper }));

        var (place, worn) = Assert.Single(BodyPlaces.Of(P));
        Assert.Equal(("m:back", Pack, Copper), (place.Key, worn.Part.Value, worn.Colors!.Main!.Value));
        var saved = _host.Store[Key].Places!["m:back"];
        Assert.Equal((Pack, 0xb87333u), (saved.Part, saved.Colors![0]!.Value));
        Assert.Equal(new PlacedRow(Number("back"), Pack, 1, 0xb87333, 0, 0), Assert.Single(LastDraw!.Parts));
        Assert.Single(_changing);

        // one part per place: the last one wins; a short name of a part is taken
        Assert.True(BodyPlaces.Set(P, "back", "cape"));
        Assert.Equal(Cape, Assert.Single(BodyPlaces.Of(P)).Value.Part.Value);

        Assert.True(BodyPlaces.Set(P, "m:head-top", new LookItemRef(Ears)));
        Assert.True(BodyPlaces.Clear(P, "m:back"));
        Assert.Equal("m:head-top", Assert.Single(BodyPlaces.Of(P)).Key.Key);
        Assert.True(BodyPlaces.ClearAll(P));
        Assert.Empty(BodyPlaces.Of(P));
        Assert.Null(LastDraw);
        Assert.False(_host.Store.ContainsKey(Key));
    }

    [Fact]
    public void An_unknown_place_or_part_is_an_argument_error()
    {
        Join();
        Assert.Throws<ArgumentException>(() => BodyPlaces.Set(P, "m:nowhere", new LookItemRef(Pack)));
        Assert.Throws<ArgumentException>(() => BodyPlaces.Set(P, "m:back", new LookItemRef(0x999)));
        Assert.Throws<ArgumentException>(() => BodyPlaces.Set(P, "m:back", "no-such-part"));
        Assert.Empty(_changing);
    }

    [Fact]
    public void A_handler_sees_the_places_edits_them_or_cancels()
    {
        Join();
        _handler = e => e.Look = e.Look.WithPlace("m:head-top", new PlacedPart(new LookItemRef(Ears)));
        Assert.True(BodyPlaces.Set(P, "m:back", new LookItemRef(Pack)));
        Assert.Equal(Pack, Assert.Single(_changing).Look.Place("m:back")!.Part.Value);
        Assert.Equal([Pack, Ears], BodyPlaces.Of(P).Values.Select(v => v.Part.Value).Order());

        _handler = e => e.Cancel();
        Assert.False(BodyPlaces.Set(P, "m:back", new LookItemRef(Cape)));
        Assert.Equal(Pack, BodyPlaces.Of(P)["m:back"].Part.Value);
        _handler = null;
    }

    [Fact]
    public void A_preset_clears_the_places()
    {
        Join();
        BodyPlaces.Set(P, "m:back", new LookItemRef(Pack));
        Assert.True(Appearance.Set(P, Appearance.Of(P)!.WithPreset(Preset(1).Id)));
        Assert.Empty(BodyPlaces.Of(P));
        Assert.Null(LastDraw);
    }

    [Fact]
    public void An_entry_of_a_mod_that_is_not_loaded_is_not_drawn_and_survives_a_save()
    {
        _host.Store[Key] = new LookOverlayValue { Places = new(StringComparer.Ordinal) { ["gone:tail"] = new LookPlaceValue { Part = 0x77 } } };
        Spawn(P, Preset().Look);
        AppearanceRuntime.Pump(1);
        Assert.Null(_host.Places.LastOrDefault().Draw);

        Assert.True(BodyPlaces.Set(P, "m:back", new LookItemRef(Pack)));
        Assert.True(Appearance.Set(P, Appearance.Of(P)! with { Skin = CharacterCatalog.SkinColors[^1].Id }));
        Assert.Equal(["gone:tail", "m:back"], _host.Store[Key].Places!.Keys.Order());
        Assert.Equal(Pack, Assert.Single(LastDraw!.Parts).Item);
    }

    [Fact]
    public void A_look_layer_without_places_is_byte_for_byte_what_it_was()
    {
        // what 0.2.0-dev.33.33 writes, field for field
        const string before = """{"Body":null,"Preset":0,"Voice":0,"Hair":5,"Beard":0,"HairColor":0,"BeardColor":0,"Skin":0,"EyeBrows":0,"Eyes":0}""";
        Assert.Equal(before, JsonSerializer.Serialize(new LookOverlayValue { Hair = 5 }));
        Assert.Equal(before, JsonSerializer.Serialize(new LookOverlayValue { Hair = 5 }.Copy()));
        var full = new LookOverlayValue
        {
            Hair = 5,
            Places = new(StringComparer.Ordinal) { ["m:back"] = new LookPlaceValue { Part = Pack, Colors = [0xff0000u, null, null] } },
            Regions = ["m:human-ears"],
        };
        var back = JsonSerializer.Deserialize<LookOverlayValue>(JsonSerializer.Serialize(full))!;
        Assert.True(back.SameAs(full));
        Assert.Contains("\"Places\":{\"m:back\":{\"part\":", JsonSerializer.Serialize(full));
        Assert.False(back.SameAs(new LookOverlayValue { Hair = 5 }));
    }

    [Fact]
    public void Code_hides_and_shows_a_region_and_a_worn_part_hides_its_own()
    {
        Join();
        Assert.True(BodyRegions.Hide(P, "m:human-ears"));
        Assert.Equal(["m:human-ears"], _host.Store[Key].Regions);
        Assert.Equal([EarShape], LastDraw!.Regions);
        var hidden = Assert.Single(BodyRegions.HiddenOn(P));
        Assert.Equal(("m:human-ears", "code"), (hidden.Region.Key, hidden.By));
        Assert.Empty(_changing);   // not a field of the look

        // a change of the look keeps what code hides
        Assert.True(BodyPlaces.Set(P, "m:head-top", new LookItemRef(Ears)));
        Assert.Equal(["m:human-ears"], _host.Store[Key].Regions);
        Assert.Equal(["code", "m:ears"], BodyRegions.HiddenOn(P).Select(h => h.By).Order());

        Assert.True(BodyRegions.Show(P, "m:human-ears"));
        Assert.Null(_host.Store[Key].Regions);
        // the placed part's own regions are in its definition, not in the list
        Assert.Empty(LastDraw!.Regions);
        Assert.Equal("m:ears", Assert.Single(BodyRegions.HiddenOn(P)).By);
        Assert.Throws<ArgumentException>(() => BodyRegions.Hide(P, "m:nothing"));
    }

    [Fact]
    public void Saved_regions_and_places_survive_a_change_made_before_the_characters_key_arrived()
    {
        _host.Store[Key] = new LookOverlayValue
        {
            Regions = ["m:human-ears"],
            Places = new(StringComparer.Ordinal) { ["m:back"] = new LookPlaceValue { Part = Cape } },
        };
        Spawn(P, Preset().Look);
        _host.Keys.Remove(P.Value);
        AppearanceRuntime.Pump(1);
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Feet, LookItemRef.None, "BodyParts.Wear"));   // before the key

        _host.Keys[P.Value] = Key;
        AppearanceRuntime.Pump(1);
        Assert.Equal(["m:human-ears"], _host.Store[Key].Regions);
        Assert.Equal(Cape, _host.Store[Key].Places!["m:back"].Part);
        Assert.Equal(0u, _host.Store[Key].Parts!["Feet"]);
        Assert.Equal("code", Assert.Single(BodyRegions.HiddenOn(P)).By);
        Assert.Equal([EarShape], LastDraw!.Regions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_region_hidden_before_the_key_arrived_stays_hidden(bool edited)
    {
        _host.Store[Key] = new LookOverlayValue { Places = new(StringComparer.Ordinal) { ["m:back"] = new LookPlaceValue { Part = Cape } } };
        Spawn(P, Preset().Look);
        _host.Keys.Remove(P.Value);
        AppearanceRuntime.Pump(1);
        Assert.True(BodyRegions.Hide(P, "m:human-ears"));

        if (edited) _handler = e => e.Look = e.Look.WithPlace("m:back", new PlacedPart(new LookItemRef(Pack)));
        _host.Keys[P.Value] = Key;
        AppearanceRuntime.Pump(1);
        _handler = null;
        Assert.Equal(["m:human-ears"], _host.Store[Key].Regions);
        Assert.Equal(edited ? Pack : Cape, _host.Store[Key].Places!["m:back"].Part);
        Assert.Equal("code", Assert.Single(BodyRegions.HiddenOn(P)).By);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_region_hidden_by_a_handler_of_a_look_change_stays_hidden(bool barber)
    {
        Join();
        _handler = _ => BodyRegions.Hide(P, "m:human-ears");
        if (barber)
        {
            var b = new byte[CharacterLook.ComponentSize];
            (Preset().Look with { Skin = CharacterCatalog.SkinColors[^1].Id }).EncodeComponent(b);
            _host.Setups[P.Value] = b;
        }
        else
        {
            // another copy of the character's data arrived from their game
            _host.Store[Key] = new LookOverlayValue { Places = new(StringComparer.Ordinal) { ["m:back"] = new LookPlaceValue { Part = Cape } } };
            AppearanceRuntime.OnImported(Key);
        }
        AppearanceRuntime.Pump(1);
        _handler = null;
        Assert.Single(_changing);
        Assert.Equal("code", Assert.Single(BodyRegions.HiddenOn(P)).By);
        Assert.Equal(["m:human-ears"], _host.Store[Key].Regions);
        if (!barber) Assert.Equal(Cape, _host.Store[Key].Places!["m:back"].Part);
    }

    private const uint Raced = 0x51a0e001;

    private static void RacePreset(LookUnlock? unlock = null)
    {
        var basePreset = Preset();
        ModLooks.Register(new ModPreset("m", "raced", Raced, "Raced", null, basePreset.Id, basePreset.Look with { Preset = new(Raced) },
            new Dictionary<BodyPartSlot, LookItemRef>(), null, null, unlock ?? LookUnlock.Always,
            new Dictionary<string, string> { ["m:back"] = "m:cape" }));
    }

    [Fact]
    public void A_mods_preset_in_the_games_bytes_gives_its_places_once_at_the_join()
    {
        RacePreset();
        Spawn(P, Preset().Look with { Preset = new(Raced) });
        AppearanceRuntime.Pump(1);
        Assert.Equal(Cape, _host.Store[Key].Places!["m:back"].Part);
        Assert.Equal(Raced, _host.Store[Key].Preset);

        // taken off, it stays off at the next join, and when the mod is gone the pick stays saved
        Assert.True(BodyPlaces.Clear(P, "m:back"));
        _host.PlayerList.Clear();
        AppearanceRuntime.Pump(1);
        ModLooks.ResetForTests();
        _host.PlayerList.Add(P);
        AppearanceRuntime.Pump(1);
        Assert.Empty(BodyPlaces.Of(P));
        Assert.Null(_host.Store[Key].Places);
        Assert.Equal(Raced, _host.Store[Key].Preset);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_mods_preset_picked_at_the_barber_gives_its_places_and_a_refused_one_keeps_the_old(bool allowed)
    {
        RacePreset(allowed ? null : LookUnlock.When(_ => false));
        Join();
        Assert.True(BodyPlaces.Set(P, "m:head-top", new LookItemRef(Ears)));
        Assert.True(BodyRegions.Hide(P, "m:human-ears"));
        var b = new byte[CharacterLook.ComponentSize];
        (Preset().Look with { Preset = new(Raced) }).EncodeComponent(b);
        _host.Setups[P.Value] = b;
        AppearanceRuntime.Pump(1);
        AppearanceRuntime.Pump(1);
        var worn = Assert.Single(_host.Store[Key].Places!);
        Assert.Equal(allowed ? ("m:back", Cape) : ("m:head-top", Ears), (worn.Key, worn.Value.Part));
        Assert.Equal(["m:human-ears"], _host.Store[Key].Regions);
    }

    [Fact]
    public void More_hidden_regions_of_one_slot_than_the_game_can_hide_are_named_once()
    {
        Join();
        for (var i = 1; i <= 5; i++)
            BodyPlaceCatalog.Register(new ModRegion("m", $"r{i}", $"m:r{i}", $"R{i}", BodyPartSlot.Head,
                new Guid(i, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1)));
        BodyPlaceCatalog.Register(new ModRegion("m", "arm", "m:arm", "Arm", BodyPartSlot.Hands, new Guid(9, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1)));
        foreach (var r in new[] { "r1", "r2", "r3", "arm", "r4" }) Assert.True(BodyRegions.Hide(P, $"m:{r}"));
        Assert.DoesNotContain(_host.Logs, l => l.Contains("at most"));   // four of the head, one of another slot

        Assert.True(BodyRegions.Hide(P, "m:r5"));
        var said = Assert.Single(_host.Logs, l => l.Contains("at most"));
        Assert.StartsWith("Warn", said);
        Assert.Contains("5 regions of the body's Head", said);
        Assert.Contains("m:r5 (code)", said);
        Assert.DoesNotContain("m:arm", said);
        Assert.Equal(6, LastDraw!.Regions.Count);   // nothing is left out: the player's game takes the first it has room for

        BodyRegions.Show(P, "m:r5");
        BodyRegions.Hide(P, "m:r5");
        Assert.Single(_host.Logs, l => l.Contains("at most"));
    }

    [Fact]
    public void A_part_native_cannot_hold_stays_out_and_the_others_are_still_handed_over()
    {
        IReadOnlyList<PlacedPartDef> given = [];
        BodyPlaceCatalog.Publish = d => given = d;
        BodyPlaceCatalog.Register(new ModPlacedPart("m", "huge", 0x51a0d00f, "m:back", "Huge",
            new PlacedPartDef(0x51a0d00f, Number("back"), 0, 0, 0, 0, 0, 0,
                [.. Enumerable.Range(0, BodyPlaceCatalog.MaxModels + 1).Select(i => new PlacedModelDef((uint)i, Guid.Empty, 0))], []), []));
        Assert.Equal([Pack, Cape, Ears], given.Select(d => d.Item));
        BodyPlaceCatalog.Forget("m");
        Assert.Empty(given);
    }

    [Fact]
    public void Two_mods_with_one_short_name_have_two_places_and_the_short_name_means_neither()
    {
        Assert.True(BodyPlaceCatalog.TryRegister(new ModPlace("n", "back", "n:back", "Their Back", null, LookUnlock.Always), out _));
        Assert.Equal(["m:back", "n:back"], BodyPlaces.All.Where(p => p.Place.Key.EndsWith(":back")).Select(p => p.Place.Key));
        Assert.Null(BodyPlaces.Find("back"));
        Assert.Equal("Their Back", BodyPlaces.Find("n:back")!.DisplayName);
        Assert.Equal(["m:cape", "m:pack"], BodyPlaces.PartsFor("m:back").Select(p => p.BlockKey).Order());
        Assert.Empty(BodyPlaces.PartsFor("n:back"));

        Join();
        Assert.Throws<ArgumentException>(() => BodyPlaces.Set(P, "back", new LookItemRef(Pack)));
        Assert.True(BodyPlaces.Set(P, "m:back", new LookItemRef(Pack)));
        // the other mod goes: this one's place, and what is worn there, stay
        BodyPlaceCatalog.Forget("n");
        Assert.Equal("m:back", BodyPlaces.Find("back")!.Place.Key);
        Assert.Equal(Pack, Assert.Single(BodyPlaces.Of(P)).Value.Part.Value);
    }

    // The real look side, the real channel frames and the real client side, one after the other (they are statics of one
    // process): what the server's API sets is what the other PC writes into its native table and reads back.
    [Fact]
    public void What_the_server_sets_is_what_another_players_game_draws()
    {
        var net = new FakePartHost { IsServer = true };
        BodyPartSync.Reset(net);
        try
        {
            _host.OnPlaces = BodyPartSync.Set;
            Join();
            Assert.Empty(net.Sent);   // a character that wears nothing there costs no message
            Assert.True(BodyPlaces.Set(P, "m:back", new LookItemRef(Pack), new PartColors { Main = Copper }));
            Assert.True(BodyRegions.Hide(P, "m:human-ears"));
            var draw = LastDraw!;
            BodyPartSync.SendSnapshot("late");
            var frames = net.Sent.ToList();
            var late = Assert.Single(net.ToPeer);
            _host.PlayerList.Clear();   // the player leaves
            _host.Setups.Clear();
            AppearanceRuntime.Pump(1);
            var gone = Assert.Single(net.Sent.Skip(frames.Count));
            Assert.Empty(BodyPartSync.Held);

            List<(ushort Message, byte[] Body)>[] ways = [frames, [(late.Message, late.Body)]];
            foreach (var how in ways)
            {
                var pc = new FakePartHost { IsClient = true, ClientWorldSession = 1 };
                BodyPartSync.Reset(pc);
                BodyPlacesClient.Reset();
                _host.Joined = true;
                foreach (var (message, body) in how) Assert.True(BodyPartSync.OnFrame(true, message, body));
                Assert.True(PlacedDraws.Same(draw, pc.Table[P.Value]));
                var worn = Assert.Single(BodyPlaces.Of(P));
                Assert.Equal(("m:back", Pack, Copper), (worn.Key.Key, worn.Value.Part.Value, worn.Value.Colors!.Main!.Value));
                Assert.Equal("m:human-ears", Assert.Single(BodyRegions.HiddenOn(P)).Region.Key);
                Assert.True(BodyPartSync.OnFrame(true, gone.Message, gone.Body));
                Assert.Empty(pc.Table);
                Assert.Empty(BodyPlaces.Of(P));
            }
        }
        finally
        {
            _host.OnPlaces = null;
            BodyPartSync.Reset();
        }
    }

    [Fact]
    public void A_slot_part_that_hides_a_region_puts_its_shape_in_the_list()
    {
        const uint head = 0x51a0e001;
        BodyPlaceCatalog.RegisterSlotRegions("m", "bare-head", head, ["m:human-ears"]);
        Join();
        Assert.True(BodyParts.Wear(P, BodyPartSlot.Head, new LookItemRef(head)));
        Assert.Equal([EarShape], LastDraw!.Regions);
    }

    [Fact]
    public void A_joined_client_reads_what_the_server_sent_and_tries_parts_on_over_it()
    {
        _host.Joined = true;
        BodyPlacesClient.Write = (e, d) => _written.Add((e, d));
        var sent = new PlacedDraw([new PlacedRow(Number("back"), Pack, 0, 0, 0, 0)], []);
        BodyPlacesClient.Received(P.Value, sent);
        Assert.Same(sent, _written[^1].Draw);
        Assert.Equal(Pack, BodyPlaces.Of(P)["m:back"].Part.Value);
        Assert.False(Assert.Single(_shown).TryOn);

        Assert.True(BodyPlaces.TryOn(P, "m:head-top", new LookItemRef(Ears)));
        Assert.Equal([Pack, Ears], _written[^1].Draw!.Parts.Select(r => r.Item).Order());
        Assert.Equal((true, "m:human-ears"), (_shown[^1].TryOn, Assert.Single(_shown[^1].HiddenRegions).Key));
        // TryOn is not what the character wears
        Assert.Equal(["m:back"], BodyPlaces.Of(P).Keys.Select(k => k.Key));

        Assert.True(BodyPlaces.TryOn(P, "m:back", null));
        Assert.Equal(Ears, Assert.Single(_written[^1].Draw!.Parts).Item);
        var tried = BodyPlaces.TriedOn(P);
        Assert.Equal((2, Ears), (tried.Count, tried["m:head-top"]!.Part.Value));
        Assert.Null(tried["m:back"]);
        BodyPlaces.EndTryOn(P);
        Assert.Empty(BodyPlaces.TriedOn(P));
        Assert.Equal(Pack, Assert.Single(_written[^1].Draw!.Parts).Item);
        Assert.False(_shown[^1].TryOn);
    }

    [Fact]
    public void Player_models_follow_two_ranged_slots_and_coalesce_without_saving_or_spawning()
    {
        Join();
        var a = PreviewMod("one", 1);
        var b = PreviewMod("two", 2);
        var saves = _host.Saves;
        var calls = 0;
        var bow = new ItemId(100);
        var other = new EntityId(20);
        var frames = new List<byte[]>();
        var model = Guid.NewGuid();
        var back = new PlayerAttachment("j15_Chest", EquipmentSlot.RangedWeapon) { HideWhenDrawn = true };
        PlayerModels.ResolveOverride = (player, choice) =>
        {
            calls++;
            Assert.Equal(EquipmentSlot.RangedWeapon, choice.Slot);
            return (player == P ? bow : new ItemId(200), model);
        };
        PlayerModels.SendOverride = frames.Add;
        PlayerModels.Pump(1);
        Assert.Equal(0, calls);
        Assert.Empty(frames);
        AsMod(a, () =>
        {
            for (int i = 1; i <= 20; ++i)
                Assert.True(PlayerAttachments.Set(P, "m:back", back with { Scale = i / 10f }));
            Assert.True(PlayerAttachments.Set(other, "m:back", back));
        });
        PlayerModels.Pump(1);
        Assert.Equal(2, calls);
        Assert.Equal(2, frames.Count);
        Assert.Equal(2f, PlayerAttachments.Of(P, "m:back")!.Attachment.Scale);
        Assert.Equal(200u, PlayerAttachments.Of(other, "m:back")!.Item.Value);
        Assert.False(string.IsNullOrEmpty(PlayerAttachments.Of(P, "m:back")!.DisplayName));
        PlayerModels.Pump(1);
        Assert.Equal(2, frames.Count);
        bow = new ItemId(300);
        PlayerModels.Pump(1);
        Assert.Equal(3, frames.Count);
        var snapshot = PlayerModels.Snapshot();
        Assert.Equal(2, snapshot.Length);
        Assert.Contains(snapshot, frame => frame.SequenceEqual(frames[^1]));
        for (int n = 0; n <= 4; n++)
            Assert.Equal(n <= 3, PlayerModelWire.Decode([.. frames[^1], .. new byte[n]], out _, out _));
        Assert.False(PlayerModelWire.Decode([.. frames[^1], 1], out _, out _));
        Assert.False(PlayerModelWire.Decode(frames[^1].AsSpan(0, frames[^1].Length - 1), out _, out _));
        Assert.False(PlayerModels.Receive(false, frames[^1]));
        AsMod(b, () => Assert.True(PlayerAttachments.Set(P, "m:back", back with { Scale = 3 })));
        PlayerModels.Pump(1);
        Assert.Equal(3, PlayerAttachments.Of(P, "back")!.Attachment.Scale);
        b.Retire();
        PlayerModels.Pump(1);
        Assert.Equal(2, PlayerAttachments.Of(P, "back")!.Attachment.Scale);
        bow = default;
        PlayerModels.Pump(1);
        Assert.True(PlayerAttachments.Of(P, "back")!.Item.IsNone);
        PlayerModels.Purge(other);
        PlayerModels.Pump(1);
        Assert.Null(PlayerAttachments.Of(other, "back"));
        a.Retire();
        PlayerModels.Pump(1);
        Assert.Empty(PlayerModels.Snapshot());
        Assert.Equal(saves, _host.Saves);
        Assert.Empty(_changing);
        var before = calls;
        PlayerModels.Pump(1);
        Assert.Equal(before, calls);
    }

    [Fact]
    public void Remote_model_snapshots_survive_loading_and_clear_on_disconnect_with_no_work_for_unrelated_players()
    {
        _host.Joined = true;
        _visuals.IsClient = true;
        _visuals.ClientWorldSession = 0;
        var writes = 0;
        BodyPlacesClient.Write = (_, _) => ++writes;
        PlayerModels.Purge(new(23));
        var place = Number("back");
        var part = new PlayerAttachment("j1_Pelvis", Item: new(212)) { Offset = new(0, 0.5f, 0) };
        var row = PlayerModelRow.Part(place, part, part.Item, new VisualColors(Copper, Copper, Copper));
        Assert.False(PlayerModels.Receive(true, PlayerModelWire.Encode(P, [row, row])));
        Assert.False(PlayerModels.Receive(true, PlayerModelWire.Encode(P, [row with { Rotation = default }])));
        Assert.False(PlayerModels.Receive(true, PlayerModelWire.Encode(P, [row with { Source = byte.MaxValue }])));
        Assert.False(PlayerModels.Receive(true, PlayerModelWire.Encode(new(3000), [row])));
        Assert.True(PlayerModels.Receive(true, PlayerModelWire.Encode(P, [row])));
        PlayerModels.ClientPump();
        Assert.Equal(0, writes);
        _visuals.ClientWorldSession = 1;
        PlayerModels.ClientPump();
        Assert.Equal(part, PlayerAttachments.Of(P, "back")!.Attachment);
        Assert.Equal(1, writes);
        PlayerModels.ClientPump();
        Assert.Equal(1, writes);
        PlayerModels.Disconnect();
        Assert.Null(PlayerAttachments.Of(P, "back"));
        Assert.Empty(PlayerModels.Snapshot());
    }

    [Fact]
    public void A_missing_rigid_item_leaves_the_server_snapshot_until_the_real_item_returns()
    {
        _host.Joined = true;
        var mod = PreviewMod("one", 1);
        var part = new PlayerAttachment("j15_Chest", EquipmentSlot.RangedWeapon);
        var model = Guid.NewGuid();
        PlayerModels.ResolveOverride = (_, _) => (new ItemId(102), model);
        var frames = new List<byte[]>();
        PlayerModels.SendOverride = frames.Add;
        AsMod(mod, () => Assert.True(PlayerAttachments.Set(P, "back", part)));
        PlayerModels.Pump(1);
        var original = Assert.Single(PlayerModels.Snapshot());
        StandInItems.Add(102);
        PlayerModels.Pump(1);
        Assert.Empty(PlayerModels.Snapshot());
        Assert.Equal(2, frames.Count);
        Assert.True(PlayerModelWire.Decode(frames[^1], out var player, out var rows));
        Assert.Equal(P, player);
        Assert.Empty(rows);
        StandInItems.Set([]);
        PlayerModels.Pump(1);
        Assert.Equal(original, Assert.Single(PlayerModels.Snapshot()));
    }

    [Fact]
    public void Local_fit_tracks_the_server_item_and_drawn_hand_and_restores_the_underlying_look()
    {
        _host.Joined = true;
        var mod = PreviewMod("one", 1);
        var drawn = false;
        PlayerModels.InHandOverride = _ => drawn;
        var part = new PlayerAttachment("j15_Chest", EquipmentSlot.RangedWeapon) { HideWhenDrawn = true };
        var model = Guid.NewGuid();
        var item = new ItemId(102);
        PlayerModels.ResolveOverride = (_, _) => (item, model);
        PlayerModels.SendOverride = _ => { };
        PlacedDraw? rendered = null;
        BodyPlacesClient.Write = (_, d) => rendered = d;
        var underlying = new PlacedDraw([new PlacedRow(Number("back"), Pack, 0, 0, 0, 0)], []);
        BodyPlacesClient.Received(P.Value, underlying);
        AsMod(mod, () =>
        {
            Assert.False(PlayerAttachments.Set(P, "back", part with { Scale = float.NaN }));
            Assert.False(PlayerAttachments.Set(P, "back", part with { Joint = "Arms" }));
            Assert.False(PlayerAttachments.Set(P, "back", part with { Item = item }));
            Assert.True(PlayerAttachments.Set(P, "back", part));
        });
        PlayerModels.Pump(1);
        PlayerModels.ClientPump();
        Assert.Equal(model, Assert.Single(rendered!.Parts).Rigid!.Model);
        AsMod(mod, () => Assert.True(PlayerAttachments.TryOn(P, "back", part with { Scale = 0.5f })));
        item = new(112);
        PlayerModels.Pump(1);
        PlayerModels.ClientPump();
        Assert.Equal(0.5f, Assert.Single(rendered.Parts).Rigid!.Scale);
        Assert.Equal(item, PlayerAttachments.Shown(P, "back")!.Item);
        Assert.Equal(1, PlayerAttachments.Of(P, "back")!.Attachment.Scale);
        StandInItems.Add(item.Value);
        PlayerModels.ClientPump();
        Assert.Null(PlayerAttachments.Shown(P, "back"));
        Assert.Same(underlying, rendered);
        StandInItems.Set([]);
        PlayerModels.ClientPump();
        Assert.Equal(item, PlayerAttachments.Shown(P, "back")!.Item);
        drawn = true;
        PlayerModels.ClientPump();
        Assert.Null(PlayerAttachments.Shown(P, "back"));
        Assert.Same(underlying, rendered);
        drawn = false;
        AsMod(mod, () => Assert.True(PlayerAttachments.EndTryOn(P, "back")));
        PlayerModels.ClientPump();
        Assert.Equal(1, Assert.Single(rendered.Parts).Rigid!.Scale);
        mod.Retire();
        PlayerModels.Pump(1);
        PlayerModels.ClientPump();
        Assert.Same(underlying, rendered);
        Assert.Equal(0, _host.Saves);
        Assert.Empty(_changing);
    }

    [Fact]
    public void Wing_turns_are_transient_per_player_and_share_the_late_join_snapshot()
    {
        var a = PreviewMod("one", 1);
        var b = PreviewMod("two", 2);
        var frames = new List<byte[]>();
        PlayerModels.SendOverride = frames.Add;
        PlayerModels.WingOverride = _ => Guid.Parse("11111111-2222-3333-4444-555555555555");
        var roll = new System.Numerics.Quaternion(0, 0, 1, 0);
        AsMod(a, () => Assert.True(GliderWing.Set(P, roll)));
        AsMod(b, () => Assert.True(GliderWing.Set(P, System.Numerics.Quaternion.Identity)));
        PlayerModels.Pump(1);
        Assert.Equal(System.Numerics.Quaternion.Identity, GliderWing.Of(P));
        AsMod(b, () => Assert.True(GliderWing.Clear(P)));
        PlayerModels.Pump(1);
        Assert.Equal(roll, GliderWing.Of(P));
        Assert.Equal(frames[^1], Assert.Single(PlayerModels.Snapshot()));
        a.Retire();
        b.Retire();
        PlayerModels.Pump(1);
        Assert.Null(GliderWing.Of(P));
        Assert.Empty(PlayerModels.Snapshot());
    }

    private static ModContext PreviewMod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, "Preview", "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private static void AsMod(ModContext mod, Action call)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { call(); }
        finally { ModContext.CurrentMod = previous; }
    }

    [Fact]
    public void Unloading_a_mod_removes_its_try_ons_and_restores_the_latest_server_list()
    {
        _host.Joined = true;
        BodyPlacesClient.Write = (e, d) => _written.Add((e, d));
        var mod = PreviewMod("preview", 8201);
        var other = new EntityId(11);
        AsMod(mod, () =>
        {
            Assert.True(BodyPlaces.TryOn(P, "m:back", new LookItemRef(Pack)));
            Assert.True(BodyPlaces.TryOn(P, "m:head-top", new LookItemRef(Ears)));
            Assert.True(BodyPlaces.TryOn(other, "m:back", null));
        });
        var sent = new PlacedDraw([new PlacedRow(Number("back"), Cape, 0, 0, 0, 0)], []);
        BodyPlacesClient.Received(P.Value, sent);
        _written.Clear();
        mod.Retire();
        Assert.Empty(BodyPlaces.TriedOn(P));
        Assert.Empty(BodyPlaces.TriedOn(other));
        Assert.Same(sent, Assert.Single(_written, w => w.Entity == P.Value).Draw);
        Assert.False(_shown[^1].TryOn);
    }

    [Fact]
    public void An_undo_from_the_shown_event_is_not_overwritten_by_the_incoming_frame()
    {
        _host.Joined = true;
        var pc = new FakePartHost { IsClient = true, ClientWorldSession = 1 };
        BodyPartSync.Reset(pc);
        try
        {
            Assert.True(BodyPlaces.TryOn(P, "m:back", new LookItemRef(Pack)));
            using var sub = Events.On<BodyPartsShownEvent>(e =>
            {
                if (e.TryOn) BodyPlaces.EndTryOnAt(P, "m:back");
            });
            var sent = new PlacedDraw([new PlacedRow(Number("back"), Cape, 0, 0, 0, 0)], [EarShape]);
            var frame = Assert.Single(BodyPartWire.EncodeSet([new BodyPartEntry(P.Value, sent)], BodyPartWire.MaxMessageBytes));
            Assert.True(BodyPartSync.OnFrame(true, BodyPartWire.MsgSet, frame));
            Assert.Empty(BodyPlaces.TriedOn(P));
            Assert.Equal(Cape, Assert.Single(pc.Table[P.Value].Parts).Item);
        }
        finally { BodyPartSync.Reset(); }
    }

    [Fact]
    public void Retirement_away_from_the_tick_only_redraws_in_the_same_world_on_the_client_tick()
    {
        _host.Joined = true;
        var pc = new FakePartHost { IsClient = true, ClientWorldSession = 1 };
        BodyPartSync.Reset(pc);
        try
        {
            var mod = PreviewMod("preview", 8207);
            AsMod(mod, () => Assert.True(BodyPlaces.TryOn(P, "m:back", new LookItemRef(Pack))));
            VisualsRuntime.TickThreadCheckOverride = () => false;
            mod.Retire();
            Assert.Empty(BodyPlaces.TriedOn(P));
            Assert.Equal(Pack, Assert.Single(pc.Table[P.Value].Parts).Item);
            VisualsRuntime.TickThreadCheckOverride = () => true;
            BodyPartSync.ClientTick();
            Assert.Empty(pc.Table);
            Assert.False(_shown[^1].TryOn);

            var next = PreviewMod("preview", 8208);
            AsMod(next, () => Assert.True(BodyPlaces.TryOn(P, "m:back", new LookItemRef(Cape))));
            VisualsRuntime.TickThreadCheckOverride = () => false;
            next.Retire();
            VisualsRuntime.TickThreadCheckOverride = () => true;
            BodyPartSync.Disconnected();
            BodyPlacesClient.Write = (e, d) => _written.Add((e, d));
            BodyPlacesClient.FlushRedraws();
            Assert.Empty(_written);
            Assert.Empty(pc.Table);
            Assert.Empty(pc.Sent);
        }
        finally { BodyPartSync.Reset(); }
    }

    [Fact]
    public void Ending_one_place_restores_what_it_wears_now_even_after_trying_the_place_empty()
    {
        _host.Joined = true;
        BodyPlacesClient.Write = (e, d) => _written.Add((e, d));
        Assert.True(BodyPlaces.TryOn(P, "m:head-top", new LookItemRef(Ears)));
        Assert.True(BodyPlaces.TryOn(P, "m:back", null));
        var sent = new PlacedDraw([new PlacedRow(Number("back"), Cape, 0, 0, 0, 0)], [EarShape]);
        BodyPlacesClient.Received(P.Value, sent);
        Assert.Equal(Ears, Assert.Single(_written[^1].Draw!.Parts).Item);
        Assert.True(BodyPlaces.EndTryOnAt(P, "m:back"));
        Assert.Equal([Cape, Ears], _written[^1].Draw!.Parts.Select(r => r.Item).Order());
        Assert.Equal([EarShape], _written[^1].Draw!.Regions);
        Assert.True(_shown[^1].TryOn);
        Assert.Equal("m:head-top", Assert.Single(BodyPlaces.TriedOn(P)).Key.Key);
        _written.Clear();
        Assert.False(BodyPlaces.EndTryOnAt(P, "m:back"));
        Assert.False(BodyPlaces.EndTryOnAt(P, "m:missing"));
        Assert.False(BodyPlaces.EndTryOnAt(EntityId.None, "m:head-top"));
        Assert.False(BodyPlaces.EndTryOnAt(new EntityId(11), "m:head-top"));
        _host.Joined = false;
        Assert.False(BodyPlaces.EndTryOnAt(P, "m:head-top"));
        Assert.Empty(_written);
        _host.Joined = true;
        Assert.True(BodyPlaces.EndTryOnAt(P, "m:head-top"));
        Assert.Same(sent, Assert.Single(_written).Draw);
        Assert.False(_shown[^1].TryOn);
    }

    [Fact]
    public void Each_mod_can_undo_only_its_latest_choice_and_reveal_the_previous_mod()
    {
        _host.Joined = true;
        BodyPlacesClient.Write = (e, d) => _written.Add((e, d));
        var a = PreviewMod("first", 8202);
        var b = PreviewMod("second", 8203);
        AsMod(a, () =>
        {
            Assert.True(BodyPlaces.TryOn(P, "m:back", new LookItemRef(Cape)));
            Assert.True(BodyPlaces.TryOn(P, "m:back", new LookItemRef(Pack)));
        });
        Assert.Equal(1, a.RetiringHandlers);
        AsMod(b, () =>
        {
            Assert.False(BodyPlaces.EndTryOnAt(P, "m:back"));
            Assert.True(BodyPlaces.TryOn(P, "m:back", null));
            Assert.Null(BodyPlaces.TriedOn(P)["m:back"]);
            Assert.True(BodyPlaces.EndTryOnAt(P, "m:back"));
            Assert.Equal(Pack, BodyPlaces.TriedOn(P)["m:back"]!.Part.Value);
            Assert.True(BodyPlaces.TryOn(P, "m:back", new LookItemRef(Cape)));
        });
        _written.Clear();
        _shown.Clear();
        AsMod(a, () => Assert.True(BodyPlaces.EndTryOnAt(P, "m:back")));
        Assert.Empty(_written);
        Assert.Empty(_shown);
        Assert.Equal(Cape, BodyPlaces.TriedOn(P)["m:back"]!.Part.Value);
        b.Retire();
        Assert.Empty(BodyPlaces.TriedOn(P));
        Assert.Null(Assert.Single(_written).Draw);
        a.Retire();
    }

    [Fact]
    public void An_unload_only_removes_that_instance_and_the_old_call_still_clears_every_mod()
    {
        _host.Joined = true;
        BodyPlacesClient.Write = (e, d) => _written.Add((e, d));
        var a = PreviewMod("first", 8204);
        var b = PreviewMod("second", 8205);
        AsMod(a, () => Assert.True(BodyPlaces.TryOn(P, "m:back", new LookItemRef(Pack))));
        AsMod(b, () => Assert.True(BodyPlaces.TryOn(P, "m:back", null)));
        b.Retire();
        Assert.Equal(Pack, Assert.Single(_written[^1].Draw!.Parts).Item);
        var next = PreviewMod("second", 8206);
        AsMod(next, () => Assert.True(BodyPlaces.TryOn(P, "m:back", new LookItemRef(Cape))));
        _written.Clear();
        Kiln.TestKit.LateCalls.LateCall(b, () =>
        {
            Assert.False(BodyPlaces.EndTryOnAt(P, "m:back"));
            Assert.False(BodyPlaces.TryOn(P, "m:back", null));
        }, () => (_written.Count, BodyPlaces.TriedOn(P)["m:back"]!.Part.Value), refused: static _ => false);
        Assert.Equal(0, b.RetiringHandlers);
        Assert.Empty(_written);
        AsMod(a, () => BodyPlaces.EndTryOn(P));
        Assert.Empty(BodyPlaces.TriedOn(P));
        Assert.Null(Assert.Single(_written).Draw);
        a.Retire();
        next.Retire();
        Assert.Single(_written);
    }

    [Fact]
    public void TryOn_is_a_clients_and_false_without_a_drawing_side()
    {
        Join();
        Assert.False(BodyPlaces.TryOn(P, "m:back", new LookItemRef(Pack)));
        _host.Joined = true;
        BodyPlacesClient.Write = null;
        Assert.False(BodyPlaces.TryOn(P, "m:back", new LookItemRef(Pack)));
        Assert.Equal(PlacedPartState.Unavailable, BodyPlaces.StateOf(P, "m:back"));
    }

    [Fact]
    public void The_catalogue_lists_places_with_their_parts_and_forgets_a_mods()
    {
        Assert.Equal(["m:back", "m:head-top"], BodyPlaces.All.Select(p => p.Place.Key));
        Assert.Equal(["m:cape", "m:pack"], BodyPlaces.PartsFor("m:back").Select(p => p.BlockKey).Order());
        Assert.Equal("m:pack", BodyPlaces.FindPart("pack")!.BlockKey);
        Assert.Equal("m:back", BodyPlaces.FindPart("m:pack")!.Place.Key);
        BodyPlaceCatalog.Forget("m");
        Assert.Empty(BodyPlaces.All);
        Assert.Null(BodyPlaces.Find("back"));
        Assert.Empty(BodyRegions.All);
    }

    // ---- a character's saved look is never lost ----

    private static LookOverlayValue Saved() => new()
    {
        Parts = new() { ["Chest"] = 7 },
        Places = new(StringComparer.Ordinal) { ["m:back"] = new LookPlaceValue { Part = Pack } },
    };

    // a player whose look came before the character's key, with a saved mod look; the key is known now, Kiln has not looked again
    private void KeyJustKnown()
    {
        Spawn(P, Preset().Look);
        _host.Keys.Remove(P.Value);
        AppearanceRuntime.Pump(1);
        _host.Store[Key] = Saved();
        _host.Keys[P.Value] = Key;
    }

    private void SavedLookIsStillThere()
    {
        Assert.True(_host.Store.ContainsKey(Key), "the saved look is gone");
        Assert.True(_host.Store[Key].Parts?.ContainsKey("Chest") == true, "the saved part is gone: " + JsonSerializer.Serialize(_host.Store[Key]));
        Assert.True(_host.Store[Key].Places?.ContainsKey("m:back") == true, "the saved place is gone: " + JsonSerializer.Serialize(_host.Store[Key]));
    }

    [Fact]
    public void A_part_worn_the_moment_the_key_is_known_keeps_the_saved_look()
    {
        KeyJustKnown();
        AppearanceRuntime.WearPart(P, BodyPartSlot.Hands, new LookItemRef(9), "probe");
        AppearanceRuntime.Pump(1);
        SavedLookIsStillThere();
    }

    [Fact]
    public void A_region_hidden_the_moment_the_key_is_known_keeps_the_saved_look()
    {
        KeyJustKnown();
        AppearanceRuntime.SetRegion(P, "m:human-ears", true, "probe");
        AppearanceRuntime.Pump(1);
        SavedLookIsStillThere();
    }

    [Fact]
    public void A_region_hidden_by_a_handler_that_sees_the_key_come_keeps_the_saved_look()
    {
        Spawn(P, Preset().Look);
        _host.Keys.Remove(P.Value);
        _host.Store[Key] = Saved();
        _handler = _ =>
        {
            _host.Keys[P.Value] = Key;   // known now, and its saved look isn't read yet
            BodyRegions.Hide(P, "m:human-ears");
        };
        AppearanceRuntime.Pump(1);
        _handler = null;
        SavedLookIsStillThere();
        AppearanceRuntime.Pump(1);
        SavedLookIsStillThere();
        Assert.Equal(["m:human-ears"], _host.Store[Key].Regions);
    }

    [Fact]
    public void A_region_hidden_by_a_handler_as_the_saved_look_arrives_keeps_it()
    {
        KeyJustKnown();
        _handler = _ => AppearanceRuntime.SetRegion(P, "m:human-ears", true, "probe");
        AppearanceRuntime.Pump(1);
        _handler = null;
        SavedLookIsStillThere();
    }

    [Fact]
    public void A_mod_that_dresses_the_player_as_their_own_copy_is_imported_keeps_it()
    {
        // subscribed before Kiln's own and at the highest priority a mod has: Kiln's still runs first
        _subs.Add(Events.On<CharacterImportedEvent>(
            _ => AppearanceRuntime.WearPart(P, BodyPartSlot.Hands, new LookItemRef(9), "probe"), EventPriority.Highest));
        Join();
        _host.Store[Key] = Saved();   // the copy from their game
        Events.Post(new CharacterImportedEvent(Key, P, 1, [], []));
        AppearanceRuntime.Pump(1);
        SavedLookIsStillThere();
        Assert.Equal(9u, _host.Store[Key].Parts!["Hands"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_barbers_change_in_the_tick_the_saved_look_arrives_keeps_it(bool imported)
    {
        SavedLookIsOnItsWay(imported);
        var b = new byte[CharacterLook.ComponentSize];
        (Preset().Look with { Skin = CharacterCatalog.SkinColors[^1].Id }).EncodeComponent(b);
        _host.Setups[P.Value] = b;
        AppearanceRuntime.Pump(1);
        AppearanceRuntime.WearPart(P, BodyPartSlot.Hands, new LookItemRef(9), "probe");
        AppearanceRuntime.Pump(1);
        SavedLookIsStillThere();
    }

    [Fact]
    public void An_arrival_a_handler_edits_in_the_games_bytes_is_no_barbers_change()
    {
        KeyJustKnown();
        _changing.Clear();   // the join that came before the key
        var skin = CharacterCatalog.SkinColors[^1].Id;
        _handler = e => e.Look = e.Look with { Skin = skin };
        AppearanceRuntime.Pump(1);
        _handler = null;
        AppearanceRuntime.Pump(1);
        Assert.Single(_changing);
        Assert.Equal(skin, CharacterLook.DecodeComponent(_host.Setups[P.Value]).Skin);
        SavedLookIsStillThere();
    }

    [Fact]
    public void A_look_set_before_the_key_and_the_first_pump_never_covers_the_saved_one()
    {
        Spawn(P, Preset().Look);
        _host.Keys.Remove(P.Value);
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Feet, LookItemRef.None, "probe"));   // for the session: no key yet
        _host.Store[Key] = Saved();
        _host.Keys[P.Value] = Key;
        AppearanceRuntime.WearPart(P, BodyPartSlot.Hands, new LookItemRef(9), "probe");
        SavedLookIsStillThere();
    }

    // the saved look comes in: with the character's key, or as the copy from their game
    private void SavedLookIsOnItsWay(bool imported, bool join = true)
    {
        if (!imported)
        {
            KeyJustKnown();
            return;
        }
        if (join) Join();
        _host.Store[Key] = Saved();
        AppearanceRuntime.OnImported(Key);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_handler_that_cancels_the_arrival_hides_the_saved_look_and_does_not_remove_it(bool imported)
    {
        SavedLookIsOnItsWay(imported);
        _handler = e => e.Cancel();
        AppearanceRuntime.Pump(1);
        _handler = null;
        SavedLookIsStillThere();
        Assert.Empty(Appearance.Of(P)!.Parts);                       // it doesn't show

        // what is changed after it goes into both
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Hands, new LookItemRef(9), "probe"));
        BodyRegions.Hide(P, "m:human-ears");
        AppearanceRuntime.Pump(1);
        SavedLookIsStillThere();
        Assert.Equal(9u, _host.Store[Key].Parts!["Hands"]);
        Assert.Equal(["m:human-ears"], _host.Store[Key].Regions);
        Assert.Equal([BodyPartSlot.Hands], Appearance.Of(P)!.Parts.Keys);
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Hands, null, "probe"));
        Assert.False(_host.Store[Key].Parts!.ContainsKey("Hands"));
        SavedLookIsStillThere();

        // the next join offers it again
        _host.PlayerList.Clear();
        AppearanceRuntime.Pump(1);
        _host.PlayerList.Add(P);
        AppearanceRuntime.Pump(1);
        Assert.Equal(new LookItemRef(7), Appearance.Of(P)!.Parts[BodyPartSlot.Chest]);
        SavedLookIsStillThere();
    }

    [Fact]
    public void A_look_carried_from_another_world_that_is_canceled_stays_saved()
    {
        Join();
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Hands, new LookItemRef(9), "probe"));
        _host.Store[Key] = Saved();   // the copy from their game
        _handler = e => e.Cancel();
        Events.Post(new CharacterImportedEvent(Key, P, 2, [], []));
        AppearanceRuntime.Pump(1);
        _handler = null;
        SavedLookIsStillThere();
        Assert.Equal([BodyPartSlot.Hands], Appearance.Of(P)!.Parts.Keys);

        // at the next join it is part of the look the character comes with, which a cancel keeps
        _handler = e => e.Cancel();
        _host.PlayerList.Clear();
        AppearanceRuntime.Pump(1);
        _host.PlayerList.Add(P);
        AppearanceRuntime.Pump(1);
        _handler = null;
        SavedLookIsStillThere();
        Assert.True(Appearance.Of(P)!.Parts.ContainsKey(BodyPartSlot.Chest));
    }

    [Fact]
    public void A_handler_that_cancels_an_empty_arrival_keeps_the_look_the_character_has()
    {
        Join();
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Hands, new LookItemRef(9), "probe"));
        _host.Store.Remove(Key);   // the copy from their game has no look
        AppearanceRuntime.OnImported(Key);
        _handler = e => e.Cancel();
        AppearanceRuntime.Pump(1);
        _handler = null;
        Assert.Equal(9u, _host.Store[Key].Parts!["Hands"]);
        Assert.Equal(new LookItemRef(9), Appearance.Of(P)!.Parts[BodyPartSlot.Hands]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_region_hidden_and_shown_again_by_a_handler_does_not_empty_the_saved_look(bool imported, bool cancel)
    {
        SavedLookIsOnItsWay(imported);
        _handler = e =>
        {
            BodyRegions.Hide(P, "m:human-ears");
            SavedLookIsStillThere();   // not even for the moment: a handler that fails here would leave it so
            BodyRegions.Show(P, "m:human-ears");
            if (cancel) e.Cancel();
        };
        AppearanceRuntime.Pump(1);
        _handler = null;
        SavedLookIsStillThere();
        Assert.Null(_host.Store[Key].Regions);
        Assert.Equal(!cancel, Appearance.Of(P)!.Parts.ContainsKey(BodyPartSlot.Chest));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_a_mod_set_before_the_key_is_joined_with_the_saved_look(bool pumped)
    {
        AppearanceRuntime.Pump(1);   // the world runs already
        Spawn(P, Preset().Look);
        _host.Keys.Remove(P.Value);
        if (pumped) AppearanceRuntime.Pump(1);
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Hands, new LookItemRef(9), "probe"));
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Chest, new LookItemRef(8), "probe"));
        BodyRegions.Hide(P, "m:human-ears");
        _host.Store[Key] = Saved();
        _host.Keys[P.Value] = Key;
        AppearanceRuntime.Pump(1);
        SavedLookIsStillThere();
        Assert.Equal(9u, _host.Store[Key].Parts!["Hands"]);
        Assert.Equal(7u, _host.Store[Key].Parts!["Chest"]);          // where both have something the saved look stays
        Assert.Equal(["m:human-ears"], _host.Store[Key].Regions);
        var look = Appearance.Of(P)!;
        Assert.Equal((new LookItemRef(7), new LookItemRef(9)), (look.Parts[BodyPartSlot.Chest], look.Parts[BodyPartSlot.Hands]));
        Assert.Equal(new LookItemRef(Pack), look.Places[new("m:back")].Part);
        Assert.Equal("code", Assert.Single(BodyRegions.HiddenOn(P)).By);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Hair_colour_and_shape_set_before_the_key_are_kept(bool saved)
    {
        const uint hair = 0x7f00a101, color = 0x7f00a102;   // mods' own
        Spawn(P, Preset().Look);
        _host.Keys.Remove(P.Value);
        AppearanceRuntime.Pump(1);
        Assert.True(Appearance.Set(P, Appearance.Of(P)! with { Hair = new(hair), HairColor = new(color), Shape = new BodyShape { Height = 1.2f } }));
        if (saved) _host.Store[Key] = new LookOverlayValue { Parts = new() { ["Chest"] = 7 } };
        _host.Keys[P.Value] = Key;
        AppearanceRuntime.Pump(1);
        var stored = _host.Store[Key];
        Assert.Equal((hair, color, 1.2f), (stored.Hair, stored.HairColor, stored.Shape?.Height));
        Assert.Equal(saved, stored.Parts?.ContainsKey("Chest") == true);
        Assert.Equal(new LookItemRef(hair), Appearance.Of(P)!.Hair);
    }

    [Fact]
    public void What_a_mod_set_before_the_key_is_saved_when_nothing_was()
    {
        Spawn(P, Preset().Look);
        _host.Keys.Remove(P.Value);
        AppearanceRuntime.Pump(1);
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Hands, new LookItemRef(9), "probe"));
        _host.Keys[P.Value] = Key;
        AppearanceRuntime.Pump(1);
        Assert.Equal(9u, _host.Store[Key].Parts!["Hands"]);
        Assert.Equal(new LookItemRef(9), Appearance.Of(P)!.Parts[BodyPartSlot.Hands]);
    }

    [Fact]
    public void Two_presets_are_not_mixed_when_the_saved_look_comes_in()
    {
        const uint mine = 0x7f00c001, theirs = 0x7f00c002;
        Spawn(P, Preset().Look);
        _host.Keys.Remove(P.Value);
        AppearanceRuntime.Pump(1);
        Assert.True(Appearance.Set(P, Appearance.Of(P)!.WithPart(BodyPartSlot.Hands, new LookItemRef(9)) with { Preset = new(theirs) }));
        _host.Store[Key] = new LookOverlayValue { Preset = mine, Parts = new() { ["Chest"] = 7 } };
        _host.Keys[P.Value] = Key;
        AppearanceRuntime.Pump(1);
        Assert.Equal(mine, _host.Store[Key].Preset);
        Assert.Equal(["Chest"], _host.Store[Key].Parts!.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_saved_look_that_cannot_be_read_is_left_alone_and_the_look_works(bool imported)
    {
        if (imported)
        {
            Join();
            Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Hands, new LookItemRef(9), "probe"));
        }
        SavedLookIsOnItsWay(imported, join: false);
        _host.UnreadableKeys.Add(Key);
        _host.Saves = 0;
        AppearanceRuntime.Pump(1);
        AppearanceRuntime.Pump(1);
        Assert.Equal(0, _host.Saves);
        SavedLookIsStillThere();
        Assert.Equal(imported, Appearance.Of(P)!.Parts.ContainsKey(BodyPartSlot.Hands));   // what Kiln held goes on
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Feet, LookItemRef.None, "probe"));
        Assert.Equal(1, _host.Saves);                                                       // the store keeps the old one beside it
        Assert.True(Appearance.Of(P)!.Parts.ContainsKey(BodyPartSlot.Feet));
    }

    [Fact]
    public void Other_bytes_while_the_key_is_gone_for_a_moment_do_not_edit_the_saved_look()
    {
        var other = new CharacterKey(8, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-ffffffffffff"));
        Join();
        var skin = CharacterCatalog.SkinColors;
        Assert.True(Appearance.Set(P, Appearance.Of(P)! with { Skin = new(0x7f00a002) }));
        Assert.Equal(0x7f00a002u, _host.Store[Key].Skin);
        // another player has the entity now, and their character isn't known yet
        _host.Keys.Remove(P.Value);
        var b = new byte[CharacterLook.ComponentSize];
        (Preset().Look with { Skin = skin.First(c => c.Id != Preset().Look.Skin).Id }).EncodeComponent(b);
        _host.Setups[P.Value] = b;
        AppearanceRuntime.Pump(1);
        _host.Keys[P.Value] = other;
        AppearanceRuntime.Pump(1);
        Assert.Equal(0x7f00a002u, _host.Store[Key].Skin);
        Assert.False(_host.Store.ContainsKey(other));
    }
}
