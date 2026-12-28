// SPDX-License-Identifier: MIT
// A character whose head, body parts, hair or beard come from a mod that is gone (the server has a stand-in for each item:
// StandInItems): it keeps its own from the game, the saved look stays as it is, and everything is drawn again once the mod is
// back.
using Kiln;
using Xunit;

namespace VisualsTests;

#pragma warning disable KILNX037 // experimental character looks under test

[Collection("VisualsRuntime")]
public sealed class MissingPartsTests : IDisposable
{
    /// <summary>What Kiln draws on each character now, as native would hold it.</summary>
    private sealed class FakeLookHost : IAppearanceHost
    {
        public readonly List<EntityId> PlayerList = [];
        public readonly Dictionary<uint, byte[]> Setups = [];
        public readonly Dictionary<uint, CharacterKey> Keys = [];
        public readonly Dictionary<CharacterKey, LookOverlayValue> Store = [];
        public readonly Dictionary<(uint Entity, VisualSlot Slot), VisualOverride> Styles = [];
        public readonly Dictionary<(uint Entity, VisualSlot Slot), LookPartDraw> Parts = [];
        public readonly Dictionary<uint, PlacedDraw> Places = [];
        public int Calls, Saves, SetupWrites;

        IReadOnlyList<EntityId> IAppearanceHost.Players => PlayerList;
        public bool Exists(EntityId entity) => Setups.ContainsKey(entity.Value);
        public byte[]? ReadSetup(EntityId entity) => Setups.TryGetValue(entity.Value, out var b) ? (byte[])b.Clone() : null;

        public Task<bool>? WriteSetup(EntityId entity, byte[] setup)
        {
            SetupWrites++;
            Setups[entity.Value] = (byte[])setup.Clone();
            return Task.FromResult(true);
        }

        public (CharacterKey Key, ulong Visit) IdentityOf(EntityId entity) => (Keys.GetValueOrDefault(entity.Value), 0);
        public LookOverlayValue? LoadOverlay(CharacterKey character) => Store.TryGetValue(character, out var v) ? v.Copy() : null;
        public void SaveOverlay(CharacterKey character, LookOverlayValue? value) => Saves++;

        public void Draw(EntityId entity, VisualSlot slot, VisualOverride? entry)
        {
            Calls++;
            if (entry is { } e) Styles[(entity.Value, slot)] = e;
            else Styles.Remove((entity.Value, slot));
        }

        public void DrawPart(EntityId entity, VisualSlot slot, LookPartDraw draw)
        {
            Calls++;
            if (draw == LookPartDraw.None) Parts.Remove((entity.Value, slot));
            else Parts[(entity.Value, slot)] = draw;
        }

        public void DrawPlaces(EntityId entity, PlacedDraw? draw)
        {
            Calls++;
            if (draw is null) Places.Remove(entity.Value);
            else Places[entity.Value] = draw;
        }

        public void DrawShape(EntityId entity, BodyShape? shape) { }
        public void ClearShapes() { }
        public void ApplyPhysics(EntityId entity, BodyShape? shape) { }
        public void ClearPhysics() { }
        public void Log(LogLevel level, string text) { }
    }

    private const uint ModHair = 0x51a0e001, ModBeard = 0x51a0e002, FirstPart = 0x51a0e010, Pack = 0x51a0e030;
    private const uint ModCopper = 0x51a0e040;
    private static readonly EntityId P = new(10), Later = new(20);
    private static readonly Color Copper = new(0xb8, 0x73, 0x33);
    private static readonly CharacterKey Key = new(7, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"));
    private static readonly CharacterKey LaterKey = new(8, Guid.Parse("bbbbbbbb-bbbb-cccc-dddd-eeeeeeeeeeee"));
    private static readonly Guid HairRegion = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private readonly VisualsRuntimeTests.MockVisualsHost _visuals = new();
    private readonly FakeLookHost _host = new();
    private readonly Action<IReadOnlyList<PlacedPartDef>> _oldPublish = BodyPlaceCatalog.Publish;

    public MissingPartsTests()
    {
        StandInItems.Set([]);
        CharacterCatalog.ResetForTests();
        ModLooks.ResetForTests();
        BodyPlaceCatalog.ResetForTests();
        BodyPlaceCatalog.Publish = _ => { };
        VisualsRuntime.Reset(_visuals);
        VisualsRuntime.TickThreadCheckOverride = () => true;
        VisualsRuntime.CallerOwnerOverride = () => 100;
        AppearanceRuntime.Reset(_host);
    }

    public void Dispose()
    {
        StandInItems.Set([]);
        AppearanceRuntime.Reset();
        VisualsRuntime.Reset();
        BodyPlaceCatalog.ResetForTests();
        BodyPlaceCatalog.Publish = _oldPublish;
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
    }

    private static uint PartItem(int k) => FirstPart + (uint)k;

    private static IEnumerable<uint> AllItems => Enumerable.Range(0, VisualsNative.BodyPartSlotCount).Select(PartItem).Append(ModHair).Append(ModBeard);

    /// <summary>A saved look with a mod's item in all fifteen slots.</summary>
    private static LookOverlayValue FullLook()
    {
        var look = new LookOverlayValue { Hair = ModHair, Beard = ModBeard, Parts = [] };
        for (var k = 0; k < VisualsNative.BodyPartSlotCount; k++) look.Parts[VisualsNative.ExtraBodyPartSlots[k].ToString()] = PartItem(k);
        return look;
    }

    private void Spawn(EntityId e, CharacterKey key, LookOverlayValue look)
    {
        var preset = CharacterCatalog.Presets.First(p => p.Offered && CharacterCatalog.IsGameStyle(p.Hair) && CharacterCatalog.IsGameStyle(p.Beard));
        var b = new byte[CharacterLook.ComponentSize];
        preset.Look.EncodeComponent(b);
        _host.Setups[e.Value] = b;
        _host.PlayerList.Add(e);
        _host.Keys[e.Value] = key;
        _host.Store[key] = look;
    }

    private void AssertAllDrawn(EntityId e)
    {
        for (var k = 0; k < VisualsNative.BodyPartSlotCount; k++)
            Assert.Equal(LookPartDraw.Show(PartItem(k)), _host.Parts[(e.Value, VisualSlot.BodyHead + k)]);
        Assert.Equal(ModHair, _host.Styles[(e.Value, VisualSlot.Hair)].Item!.Value.Value);
        Assert.Equal(ModBeard, _host.Styles[(e.Value, VisualSlot.Beard)].Item!.Value.Value);
    }

    [Fact]
    public void The_servers_missing_mod_leaves_the_characters_own_head_body_hair_and_beard()
    {
        Spawn(P, Key, FullLook());
        StandInItems.Set([.. AllItems]);
        AppearanceRuntime.Pump(1);
        Assert.Empty(_host.Parts);
        Assert.Empty(_host.Styles);

        // the saved look names them all still, for mods and for the day the mod is back
        Assert.Equal((0, 0), (_host.Saves, _host.SetupWrites));
        var look = Appearance.Of(P)!;
        Assert.Equal(VisualsNative.BodyPartSlotCount, look.Parts.Count);
        Assert.Equal((ModHair, ModBeard), (look.Hair.Value, look.Beard.Value));

        // the mod is back while the server runs
        StandInItems.Set([]);
        AppearanceRuntime.Pump(1);
        AssertAllDrawn(P);
        Assert.Equal((0, 0), (_host.Saves, _host.SetupWrites));
    }

    [Fact]
    public void A_stand_in_that_arrives_while_a_part_is_drawn_gives_the_characters_own_back()
    {
        Spawn(P, Key, FullLook());
        AppearanceRuntime.Pump(1);
        AssertAllDrawn(P);
        var calls = _host.Calls;
        StandInItems.Add(Pack);   // this character does not wear it
        AppearanceRuntime.Pump(1);
        Assert.Equal(calls, _host.Calls);
        foreach (var item in AllItems) StandInItems.Add(item);
        AppearanceRuntime.Pump(1);
        Assert.Empty(_host.Parts);
        Assert.Empty(_host.Styles);
    }

    [Fact]
    public void One_missing_part_of_fifteen_leaves_the_others()
    {
        Spawn(P, Key, FullLook());
        StandInItems.Add(PartItem(0));
        AppearanceRuntime.Pump(1);
        Assert.False(_host.Parts.ContainsKey((P.Value, VisualSlot.BodyHead)));
        Assert.Equal(VisualsNative.BodyPartSlotCount - 1, _host.Parts.Count);
        Assert.Equal(2, _host.Styles.Count);
    }

    [Fact]
    public void A_player_who_joins_later_keeps_their_own_too()
    {
        StandInItems.Set([.. AllItems]);
        Spawn(P, Key, FullLook());
        AppearanceRuntime.Pump(1);
        Spawn(Later, LaterKey, FullLook());
        AppearanceRuntime.Pump(1);
        Assert.Empty(_host.Parts);
        Assert.Empty(_host.Styles);
        StandInItems.Set([]);
        AppearanceRuntime.Pump(1);
        AssertAllDrawn(P);
        AssertAllDrawn(Later);
    }

    [Fact]
    public void A_part_the_look_hides_stays_hidden_and_nothing_is_drawn_twice()
    {
        var look = FullLook();
        look.Parts![BodyPartSlot.Hands.ToString()] = 0;
        Spawn(P, Key, look);
        StandInItems.Set([.. AllItems]);
        AppearanceRuntime.Pump(1);
        Assert.Equal(LookPartDraw.Hide, Assert.Single(_host.Parts).Value);
        var calls = _host.Calls;
        for (var i = 0; i < 10; i++) AppearanceRuntime.Pump(1);
        Assert.Equal(calls, _host.Calls);
    }

    [Fact]
    public void A_missing_style_keeps_the_colour_of_a_mod_that_is_here()
    {
        ModLooks.Register(new ModColor("copper-mod", "copper", ModCopper, "Copper", CharacterColorKind.Hair, Copper, Copper,
            CharacterColorRef.None, LookUnlock.Always));
        var look = FullLook();
        look.HairColor = ModCopper;
        Spawn(P, Key, look);
        StandInItems.Set([.. AllItems]);
        AppearanceRuntime.Pump(1);
        var hair = Assert.Single(_host.Styles);
        Assert.Equal((P.Value, VisualSlot.Hair), hair.Key);
        Assert.Null(hair.Value.Item);
        Assert.NotNull(hair.Value.Colors);
    }

    [Fact]
    public void A_refused_items_place_and_hidden_regions_are_left_out()
    {
        // the mod is here and has told its places and regions, but this world did not take its items
        Assert.True(BodyPlaceCatalog.TryRegister(new ModPlace("m", "back", "m:back", "back", null, LookUnlock.Always), out _));
        BodyPlaceCatalog.Register(new ModPlacedPart("m", "pack", Pack, "m:back", "pack",
            new PlacedPartDef(Pack, BodyPlaceCatalog.NumberOf("m:back"), 0, 0, 0, 0, 0, 0, [new(0, Guid.Empty, 0)], []), []));
        BodyPlaceCatalog.Register(new ModRegion("m", "scalp", "m:scalp", "Scalp", BodyPartSlot.Head, HairRegion));
        BodyPlaceCatalog.RegisterSlotRegions("m", "hair", ModHair, ["m:scalp"]);
        Spawn(P, Key, new LookOverlayValue { Hair = ModHair, Places = new() { ["m:back"] = new LookPlaceValue { Part = Pack } } });
        AppearanceRuntime.Pump(1);
        Assert.Equal((1, 1), (_host.Places[P.Value].Parts.Count, _host.Places[P.Value].Regions.Count));
        Assert.Single(BodyRegions.HiddenOn(P));

        StandInItems.Set([Pack, ModHair]);
        AppearanceRuntime.Pump(1);
        Assert.Empty(_host.Places);
        Assert.Empty(BodyRegions.HiddenOn(P));
        Assert.Equal(Pack, BodyPlaces.Of(P)["m:back"].Part.Value);
    }
}
