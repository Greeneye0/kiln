// SPDX-License-Identifier: MIT
// The setup and carried look below are the output of the published 33.41 writer
// (0401b08fe04). That version kept a preset's part definitions, but selecting
// the preset didn't put them on the character.
#pragma warning disable KILNX037
using Xunit;

namespace Kiln;

[Collection("instance data")]
public sealed class SavedLook3341Tests : IDisposable
{
    private const uint Face = 0x7a000001, Head = 0x71000001, Chest = 0x71000005;
    private static readonly EntityId Player = new(10);
    private static readonly CharacterKey Key = InstanceHarness.Hero;
    private readonly InstanceHarness _world = new();
    private readonly Host _host = new();
    private readonly Func<bool>? _tick = VisualsRuntime.TickThreadCheckOverride;

    private const string Packed = "0155b55cd65c1cda8df21cc5f300000000c1554d23c1554d232910f52de72eae1a4ae4df6d01";
    private const string SetupHex = "0100000055B55CD65C1CDA8DF21CC5F300000000C1554D23C1554D232910F52DE72EAE1A4AE4DF6D01000000";
    private const string Hair = """{"Body":null,"Preset":0,"Voice":0,"Hair":1895825410,"Beard":0,"HairColor":0,"BeardColor":0,"Skin":0,"EyeBrows":0,"Eyes":0}""";
    private const string Parts = """{"Body":null,"Preset":0,"Voice":0,"Hair":0,"Beard":0,"HairColor":0,"BeardColor":0,"Skin":0,"EyeBrows":0,"Eyes":0,"Parts":{"Chest":1895825413,"Neck":0}}""";
    private const string Shape = """{"Body":null,"Preset":0,"Voice":0,"Hair":0,"Beard":0,"HairColor":0,"BeardColor":0,"Skin":0,"EyeBrows":0,"Eyes":0,"Shape":{"Height":1.15,"Width":0.95,"Labels":null,"Colliders":null,"Step":null,"Camera":null}}""";
    private const string Colors = """{"Body":null,"Preset":0,"Voice":0,"Hair":0,"Beard":0,"HairColor":0,"BeardColor":0,"Skin":1895825411,"EyeBrows":0,"Eyes":1895825412}""";
    private const string Preset = """{"Body":null,"Preset":2046820353,"Voice":0,"Hair":0,"Beard":0,"HairColor":0,"BeardColor":0,"Skin":0,"EyeBrows":0,"Eyes":0}""";
    private const string All = """{"Body":null,"Preset":2046820353,"Voice":0,"Hair":1895825410,"Beard":0,"HairColor":0,"BeardColor":0,"Skin":1895825411,"EyeBrows":0,"Eyes":1895825412,"Shape":{"Height":1.15,"Width":0.95,"Labels":null,"Colliders":null,"Step":null,"Camera":null},"Parts":{"Chest":1895825413,"Neck":0}}""";

    private sealed class Host : IAppearanceHost
    {
        public byte[] Setup = Convert.FromHexString(SetupHex);
        public readonly List<(VisualSlot Slot, LookPartDraw Part)> Parts = [];
        public IReadOnlyList<EntityId> Players { get; set; } = [Player];
        public bool IsClient { get; set; }
        public bool Exists(EntityId entity) => Players.Contains(entity);
        public (CharacterKey Key, ulong Visit) IdentityOf(EntityId entity) => (Key, 1);
        public byte[] ReadSetup(EntityId entity) => [.. Setup];
        public Task<bool> WriteSetup(EntityId entity, byte[] setup)
        {
            Setup = [.. setup];
            return Task.FromResult(true);
        }
        public LookOverlayValue? LoadOverlay(CharacterKey key) => LiveAppearanceHost.Instance.LoadOverlay(key);
        public void SaveOverlay(CharacterKey key, LookOverlayValue? value) => LiveAppearanceHost.Instance.SaveOverlay(key, value);
        public void DrawPart(EntityId entity, VisualSlot slot, LookPartDraw draw) => Parts.Add((slot, draw));
        public void Draw(EntityId entity, VisualSlot slot, VisualOverride? entry) { }
        public void DrawShape(EntityId entity, BodyShape? shape) { }
        public void ClearShapes() { }
        public void ApplyPhysics(EntityId entity, BodyShape? shape) { }
        public void ClearPhysics() { }
        public void Log(LogLevel level, string text) { }
    }

    public SavedLook3341Tests()
    {
        CharacterCatalog.ResetForTests();
        ModLooks.ResetForTests();
        VisualsRuntime.TickThreadCheckOverride = static () => true;
        AppearanceRuntime.Reset(_host);
    }

    public void Dispose()
    {
        AppearanceRuntime.Reset();
        VisualsRuntime.TickThreadCheckOverride = _tick;
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
        _world.Dispose();
    }

    private static string? Raw => CharacterStore.ReadOwned(CharacterData.CarriedPrefix, Key, "kiln-looks", "look");
    private static CharacterLook Worn => AppearanceRuntime.Of(Player)!;
    private CharacterLook Game => CharacterLook.DecodeComponent(_host.Setup);

    private static void Install(string? json)
    {
        if (json != null) CharacterStore.WriteOwned(CharacterData.CarriedPrefix, Key, "kiln-looks", "look", json);
    }

    private static void Register(CharacterLook basis)
    {
        CharacterCatalog.RegisterPart(new(Head), BodyPartSlot.Head, "sample:head", "Head", "sample");
        ModLooks.Register(new ModPreset("sample", "fox", Face, "Fox", null, basis.Preset, basis with { Preset = new(Face) },
            new Dictionary<BodyPartSlot, LookItemRef> { [BodyPartSlot.Head] = new(Head) }, null, null, LookUnlock.Always));
    }

    private void Restart()
    {
        _world.Save(1);
        _host.Players = [];
        AppearanceRuntime.Pump(1);
        _world.Restart(1, new FakeInstanceWorld(), tick: false);
        _host.Players = [Player];
        AppearanceRuntime.Pump(1);
    }

    [Theory]
    [InlineData("plain", null)]
    [InlineData("hair", Hair)]
    [InlineData("parts", Parts)]
    [InlineData("shape", Shape)]
    [InlineData("colors", Colors)]
    [InlineData("preset", Preset)]
    [InlineData("all", All)]
    public void Unchanged_look_round_trips_through_the_store(string name, string? json)
    {
        Register(Game);
        Install(json);
        AppearanceRuntime.Pump(1);
        var look = Worn;
        Assert.Equal(Game, CharacterLook.Decode(Convert.FromHexString(Packed)));
        Assert.True(AppearanceRuntime.Set(Player, look, name));
        // A no-op Set can elide a store write. Force a fresh split and serialization as well.
        var (game, layer) = AppearanceRuntime.Split(Worn, Game);
        game.EncodeComponent(_host.Setup);
        _host.SaveOverlay(Key, layer);
        Restart();
        Assert.Equal(json, Raw);
        Assert.Equal(SetupHex, Convert.ToHexString(_host.Setup));
        Assert.Equal(look, Worn);
        Assert.Equal(Packed, Game.ToHex());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_definitions_survive_an_unrelated_edit_and_relog(bool presetPresent)
    {
        if (presetPresent) Register(Game); // the preset remains but the old chest no longer exists
        Install(All);
        AppearanceRuntime.Pump(1);
        var old = Worn;
        Assert.Equal(Face, old.Preset.Value);
        Assert.Equal(Chest, old.Parts[BodyPartSlot.Chest].Value);
        Assert.True(old.Parts[BodyPartSlot.Neck].IsNone);
        var changed = old with { Shape = BodyShape.Uniform(1.25f) };
        Assert.True(AppearanceRuntime.Set(Player, changed, "shape"));
        Restart();
        Assert.Equal(changed, Worn);
        Assert.Equal(SetupHex, Convert.ToHexString(_host.Setup));
        Assert.Equal(Face, _host.LoadOverlay(Key)!.Preset);
        Assert.Equal(Chest, _host.LoadOverlay(Key)!.Parts!["Chest"]);
    }

    [Fact]
    public void An_unrecognized_part_slot_survives_an_edit_and_restart()
    {
        Install(Parts.Replace("Neck", "FutureSlot"));
        AppearanceRuntime.Pump(1);
        Assert.True(AppearanceRuntime.SetShape(Player, BodyShape.Uniform(1.3f)));
        Restart();
        Assert.Equal(0u, _host.LoadOverlay(Key)!.Parts!["FutureSlot"]);
        Assert.Equal(Chest, Worn.Parts[BodyPartSlot.Chest].Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_applying_the_face_again_gives_its_parts(bool hosted)
    {
        _host.IsClient = hosted;
        Register(Game);
        Install(Preset);
        AppearanceRuntime.Pump(1);
        Assert.Empty(Worn.Parts);
        Restart();
        Assert.Empty(Worn.Parts);
        AppearanceRuntime.Pump(2);
        Assert.Empty(Worn.Parts);
        Assert.Equal(Preset, Raw);
        var shape = new LookOverlayValue { Shape = new() { Height = 1.2f } };
        Assert.True(hosted ? AppearanceRuntime.ApplyBarberDraft(Player, shape, Game)
            : AppearanceRuntime.ApplyJoinedBarberDraft(Player, shape, Game, 1));
        Assert.Equal(Face, Worn.Preset.Value);
        Assert.Empty(Worn.Parts);
        Assert.Empty(_host.Parts); // no extra body part sent to observers
        Assert.Equal(SetupHex, Convert.ToHexString(_host.Setup));

        var (game, picked) = AppearanceRuntime.Split(Worn.WithPreset(new(Face)), Game);
        Assert.True(hosted ? AppearanceRuntime.ApplyBarberDraft(Player, picked, game)
            : AppearanceRuntime.ApplyJoinedBarberDraft(Player, picked, game, 2));
        Assert.Equal(Head, Worn.Parts[BodyPartSlot.Head].Value);
        Assert.Equal((VisualSlot.BodyHead, LookPartDraw.Show(Head)), Assert.Single(_host.Parts));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_updated_preset_does_not_replace_the_saved_game_face_on_a_size_edit(bool hosted)
    {
        Register(Game);
        Install(Preset);
        AppearanceRuntime.Pump(1);
        var updated = CharacterCatalog.Presets.First(p => p.Offered && p.Id != Game.Preset).Look;
        Register(updated);
        AppearanceRuntime.Pump(1);
        var draft = new LookOverlayValue { Shape = new() { Height = 1.2f } };
        Assert.True(hosted ? AppearanceRuntime.ApplyBarberDraft(Player, draft, Game)
            : AppearanceRuntime.ApplyJoinedBarberDraft(Player, draft, Game, 1));
        Assert.Equal(SetupHex, Convert.ToHexString(_host.Setup));
        Assert.Empty(Worn.Parts);
        Assert.True(AppearanceRuntime.SetShape(Player, BodyShape.Uniform(1.3f)));
        Assert.Equal(SetupHex, Convert.ToHexString(_host.Setup));
        var (game, picked) = AppearanceRuntime.Split(Worn.WithPreset(new(Face)), Game);
        Assert.True(hosted ? AppearanceRuntime.ApplyBarberDraft(Player, picked, game)
            : AppearanceRuntime.ApplyJoinedBarberDraft(Player, picked, game, 2));
        Assert.Equal(updated.Preset, Game.Preset);
        Assert.Equal(Head, Worn.Parts[BodyPartSlot.Head].Value);
    }

    [Fact]
    public void A_saved_style_and_colour_keep_their_original_game_values_when_the_mod_changes()
    {
        Install(All);
        AppearanceRuntime.Pump(1);
        var look = Worn;
        var hair = CharacterCatalog.HairStyles.First(p => !p.IsMod && !p.Id.IsNone && p.Id != Game.Hair).Id;
        var skin = CharacterCatalog.SkinColors.First(p => !p.IsMod && p.Id != Game.Skin).Id;
        ModLooks.Register(new ModStyle("sample", "curl", look.Hair.Value, LookItemKind.Hair, hair.Value, [], null, LookUnlock.Always));
        ModLooks.Register(new ModColor("sample", "skin", look.Skin.Value, "Sky", CharacterColorKind.Skin, new(2, 3, 4),
            new(2, 3, 4), skin, LookUnlock.Always));
        AppearanceRuntime.Pump(1);
        Assert.True(AppearanceRuntime.SetShape(Player, BodyShape.Uniform(1.3f)));
        Assert.Equal(SetupHex, Convert.ToHexString(_host.Setup));
        Assert.Equal(look with { Shape = BodyShape.Uniform(1.3f) }, Worn);
    }
}
