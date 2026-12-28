// SPDX-License-Identifier: MIT
// Appearance (KILNX037): the split between the game's CharacterSetup and Kiln's look overlay, the overlay carried with the
// character and drawn through kiln.visuals, and CharacterLookChanging / Changed at a join, at the barber and on Set.
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class AppearanceTests : IDisposable
{
    internal sealed class FakeLookHost : IAppearanceHost
    {
        public readonly List<EntityId> PlayerList = [];
        public readonly Dictionary<uint, byte[]> Setups = new();
        public readonly Dictionary<uint, CharacterKey> Keys = new();
        public readonly Dictionary<CharacterKey, LookOverlayValue> Store = new();
        public readonly List<(uint Entity, VisualSlot Slot, uint Item)> Draws = [];
        public readonly List<(uint Entity, VisualSlot Slot, VisualOverride? Entry)> Entries = [];
        public readonly List<string> Logs = [];
        public int Writes;
        /// <summary>True: writes wait for <see cref="Land"/> (a tracked write lands in a later sim step).</summary>
        public bool Hold;
        private readonly List<(uint Entity, byte[] Bytes, TaskCompletionSource<bool> Done)> _held = [];

        public IReadOnlyList<EntityId> Players => PlayerList;
        public bool Exists(EntityId entity) => Setups.ContainsKey(entity.Value);
        public byte[]? ReadSetup(EntityId entity) => Setups.TryGetValue(entity.Value, out var b) ? (byte[])b.Clone() : null;

        public Task<bool>? WriteSetup(EntityId entity, byte[] setup)
        {
            if (!Setups.ContainsKey(entity.Value) || setup.Length != CharacterLook.ComponentSize) return null;
            Writes++;
            if (Hold)
            {
                var done = new TaskCompletionSource<bool>();
                _held.Add((entity.Value, (byte[])setup.Clone(), done));
                return done.Task;
            }
            Setups[entity.Value] = (byte[])setup.Clone();
            return Task.FromResult(true);
        }

        /// <summary>The held writes land (<paramref name="ok"/>) or are refused.</summary>
        public void Land(bool ok)
        {
            foreach (var (e, b, done) in _held)
            {
                if (ok) Setups[e] = b;
                done.SetResult(ok);
            }
            _held.Clear();
        }

        public (CharacterKey Key, ulong Visit) IdentityOf(EntityId entity) => (Keys.GetValueOrDefault(entity.Value), 0);
        public LookOverlayValue? LoadOverlay(CharacterKey character) => Store.TryGetValue(character, out var v) ? v.Copy() : null;

        public void SaveOverlay(CharacterKey character, LookOverlayValue? value)
        {
            if (value is null || value.IsEmpty) Store.Remove(character);
            else Store[character] = value.Copy();
        }

        public void Draw(EntityId entity, VisualSlot slot, VisualOverride? entry)
        {
            Draws.Add((entity.Value, slot, entry?.Item?.Value ?? 0));
            Entries.Add((entity.Value, slot, entry));
        }
        public readonly List<(uint Entity, BodyShape? Shape)> Shapes = [];
        public int ShapeClears;
        public readonly List<(uint Entity, BodyShape? Shape)> Physics = [];
        public int PhysicsClears;
        public void DrawShape(EntityId entity, BodyShape? shape) => Shapes.Add((entity.Value, shape));
        public void ClearShapes() => ShapeClears++;
        public void ApplyPhysics(EntityId entity, BodyShape? shape) => Physics.Add((entity.Value, shape));
        public void ClearPhysics() => PhysicsClears++;
        public void Log(LogLevel level, string text) => Logs.Add($"{level}: {text}");

        public CharacterLook GameLook(uint entity) => CharacterLook.DecodeComponent(Setups[entity]);
    }

    private readonly VisualsRuntimeTests.MockVisualsHost _visuals = new();
    private readonly FakeLookHost _host = new();
    private readonly List<CharacterLookChangingEvent> _changing = [];
    private readonly List<CharacterLookChangedEvent> _changed = [];
    private readonly List<IDisposable> _subs = [];
    private Action<CharacterLookChangingEvent>? _handler;

    private static readonly EntityId P = new(10);
    private static readonly CharacterKey Key = new(7, Guid.Parse("11111111-2222-3333-4444-555555555555"));
    private const uint ModHair = 0xdeadbeef, ModBeard = 0xfeedf00d;

    public AppearanceTests()
    {
        CharacterCatalog.ResetForTests();
        ModLooks.ResetForTests();
        VisualsRuntime.Reset(_visuals);
        VisualsRuntime.TickThreadCheckOverride = () => true;
        AppearanceRuntime.Reset(_host);
        _subs.Add(Events.On<CharacterLookChangingEvent>(e =>
        {
            _changing.Add(e);
            _handler?.Invoke(e);
        }));
        _subs.Add(Events.On<CharacterLookChangedEvent>(_changed.Add));
    }

    public void Dispose()
    {
        foreach (var s in _subs) s.Dispose();
        AppearanceRuntime.Reset();
        VisualsRuntime.Reset();
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
    }

    /// <summary>An offered preset whose hairstyle and beard are in the game's lists.</summary>
    private static CharacterPresetInfo Preset(int i = 0) => CharacterCatalog.Presets
        .Where(p => p.Offered && CharacterCatalog.IsGameStyle(p.Hair) && CharacterCatalog.IsGameStyle(p.Beard)).ElementAt(i);

    private static byte[] Component(CharacterLook look)
    {
        var b = new byte[CharacterLook.ComponentSize];
        look.EncodeComponent(b);
        return b;
    }

    private void Spawn(EntityId e, CharacterLook look, bool player = true)
    {
        _host.Setups[e.Value] = Component(look);
        if (player)
        {
            _host.PlayerList.Add(e);
            _host.Keys[e.Value] = Key;
        }
    }

    [Fact]
    public void The_game_style_table_is_the_shipped_list_and_mod_ids_are_not_in_it()
    {
        Assert.True(CharacterCatalog.IsGameStyle(LookItemRef.None));
        Assert.True(CharacterCatalog.IsGameStyle(CharacterCatalog.HairStyles[0].Id));
        Assert.True(CharacterCatalog.IsGameStyle(CharacterCatalog.Beards[^1].Id));
        Assert.False(CharacterCatalog.IsGameStyle(new LookItemRef(ModHair)));
    }

    [Fact]
    public void Split_keeps_game_ids_in_the_bytes_and_mod_ids_in_the_overlay_with_a_drawable_base()
    {
        var preset = Preset();
        var current = preset.Look;
        var want = current with { Hair = new(ModHair), Skin = new(0x12345678), Eyes = CharacterCatalog.EyeColors[1].Id };
        var (game, overlay) = AppearanceRuntime.Split(want, current);

        Assert.Equal(current.Hair, game.Hair);                   // the base style: the character's current game style
        Assert.Equal(ModHair, overlay.Hair);
        Assert.Equal(current.Skin, game.Skin);                   // an unknown colour id stays out of the bytes
        Assert.Equal(0x12345678u, overlay.Skin);
        Assert.Equal(CharacterCatalog.EyeColors[1].Id, game.Eyes);
        Assert.Equal(0u, overlay.Eyes);
        Assert.Equal(want, overlay.Over(game));

        // a current mod style in the bytes (an old save) falls back to the preset's style
        var (game2, _) = AppearanceRuntime.Split(want, current with { Hair = new(0x0badf00d) });
        Assert.Equal(preset.Hair, game2.Hair);

        // all game ids: no overlay
        var plain = current with { Hair = CharacterCatalog.HairStyles[2].Id };
        var (game3, overlay3) = AppearanceRuntime.Split(plain, current);
        Assert.Equal(plain, game3);
        Assert.True(overlay3.IsEmpty);
    }

    [Fact]
    public void A_join_raises_changing_and_changed_and_draws_the_carried_overlay()
    {
        var look = Preset().Look;
        _host.Store[Key] = new LookOverlayValue { Hair = ModHair };
        Spawn(P, look);

        AppearanceRuntime.Pump(1);
        var ev = Assert.Single(_changing);
        Assert.Equal(LookChangeSource.Join, ev.Source);
        Assert.Null(ev.Old);
        Assert.Equal(new LookItemRef(ModHair), ev.Look.Hair);
        Assert.Equal(LookChangeSource.Join, Assert.Single(_changed).Source);
        Assert.Equal((P.Value, VisualSlot.Hair, ModHair), Assert.Single(_host.Draws));
        Assert.Equal(new LookItemRef(ModHair), Appearance.Of(P)!.Hair);
        Assert.Equal(look, Appearance.GameLook(P));

        // nothing changes: nothing is raised again
        AppearanceRuntime.Pump(1);
        Assert.Single(_changing);
        Assert.Single(_host.Draws);
    }

    [Fact]
    public void A_join_edit_is_written_and_an_all_zero_setup_is_not_a_join_yet()
    {
        var look = Preset().Look;
        _host.Setups[P.Value] = new byte[CharacterLook.ComponentSize];
        _host.PlayerList.Add(P);
        _host.Keys[P.Value] = Key;
        AppearanceRuntime.Pump(1);
        Assert.Empty(_changing);

        _host.Setups[P.Value] = Component(look);
        var skin = CharacterCatalog.SkinColors[^1].Id;
        _handler = e => e.Look = e.Look with { Skin = skin, Beard = new(ModBeard) };
        AppearanceRuntime.Pump(1);
        Assert.Single(_changing);
        Assert.Equal(skin, _host.GameLook(P.Value).Skin);
        Assert.Equal(look.Beard, _host.GameLook(P.Value).Beard);
        Assert.Equal(ModBeard, _host.Store[Key].Beard);
        Assert.Contains((P.Value, VisualSlot.Beard, ModBeard), _host.Draws);
        Assert.Equal(new LookItemRef(ModBeard), Assert.Single(_changed).Look.Beard);

        // Kiln's own write is not seen as a barber change
        AppearanceRuntime.Pump(1);
        Assert.Single(_changing);
    }

    [Fact]
    public void A_barber_change_is_reported_a_new_game_style_replaces_the_mod_one_and_cancel_puts_the_old_bytes_back()
    {
        var look = Preset().Look;
        _host.Store[Key] = new LookOverlayValue { Hair = ModHair, Beard = ModBeard };
        Spawn(P, look);
        AppearanceRuntime.Pump(1);
        _changing.Clear();
        _changed.Clear();

        // the barber: a new game hairstyle and a hair colour
        var newHair = CharacterCatalog.HairStyles.First(h => h.Id != look.Hair).Id;
        var newColor = CharacterCatalog.HairColors.First(c => c.Id != look.HairColor).Id;
        _host.Setups[P.Value] = Component(look with { Hair = newHair, HairColor = newColor });
        AppearanceRuntime.Pump(1);
        var ev = Assert.Single(_changing);
        Assert.Equal(LookChangeSource.Barber, ev.Source);
        Assert.Equal(new LookItemRef(ModHair), ev.Old!.Hair);
        Assert.Equal(newHair, ev.Look.Hair);                     // the player's pick wins over the mod hair
        Assert.Equal(new LookItemRef(ModBeard), ev.Look.Beard);  // the beard was not touched: the mod beard stays
        Assert.Equal(0u, _host.Store[Key].Hair);
        Assert.Equal(ModBeard, _host.Store[Key].Beard);
        Assert.Contains((P.Value, VisualSlot.Hair, 0u), _host.Draws);
        Assert.Equal(LookChangeSource.Barber, Assert.Single(_changed).Source);

        // a canceled change: the bytes go back, nothing else moves
        var before = (byte[])_host.Setups[P.Value].Clone();
        _handler = e => e.Cancel();
        _host.Setups[P.Value] = Component(_host.GameLook(P.Value) with { Skin = CharacterCatalog.SkinColors[^1].Id });
        AppearanceRuntime.Pump(1);
        Assert.Equal(before, _host.Setups[P.Value]);
        Assert.Single(_changed);
        AppearanceRuntime.Pump(1);
        Assert.Equal(2, _changing.Count);                        // the restored bytes are what Kiln last saw
    }

    [Fact]
    public void A_barber_edit_that_keeps_the_players_pick_still_saves_the_cleared_overlay()
    {
        var look = Preset().Look;
        _host.Store[Key] = new LookOverlayValue { Hair = ModHair };
        Spawn(P, look);
        AppearanceRuntime.Pump(1);

        var newHair = CharacterCatalog.HairStyles.First(h => h.Id != look.Hair).Id;
        var eyes = CharacterCatalog.EyeColors[^1].Id;
        _handler = e => e.Look = e.Look with { Eyes = eyes };
        _host.Setups[P.Value] = Component(look with { Hair = newHair });
        AppearanceRuntime.Pump(1);
        Assert.False(_host.Store.ContainsKey(Key));              // the mod hair is gone from the carried overlay
        Assert.Equal(eyes, _host.GameLook(P.Value).Eyes);
        Assert.Equal(newHair, _host.GameLook(P.Value).Hair);
    }

    [Fact]
    public void Set_raises_mod_events_splits_and_can_be_canceled()
    {
        var look = Preset().Look;
        Spawn(P, look);
        AppearanceRuntime.Pump(1);
        _changing.Clear();
        _changed.Clear();

        var other = Preset(1);
        Assert.True(Appearance.Set(P, look.WithPreset(other.Id) with { Hair = new(ModHair) }));
        var ev = Assert.Single(_changing);
        Assert.Equal(LookChangeSource.Mod, ev.Source);
        Assert.Equal(other.Id, _host.GameLook(P.Value).Preset);
        Assert.Equal(look.Hair, _host.GameLook(P.Value).Hair);   // the base style: the character's current game style
        Assert.Equal(ModHair, _host.Store[Key].Hair);
        Assert.Equal(new LookItemRef(ModHair), Appearance.Of(P)!.Hair);
        Assert.Equal(new LookItemRef(ModHair), Assert.Single(_changed).Look.Hair);

        _handler = e => e.Cancel();
        Assert.False(Appearance.Set(P, look));
        Assert.Equal(other.Id, _host.GameLook(P.Value).Preset);

        Assert.Throws<ArgumentException>(() => Appearance.Set(EntityId.None, look));
        Assert.False(Appearance.Set(new EntityId(999), look));   // no character setup
    }

    [Fact]
    public void A_late_carried_overlay_is_drawn_when_the_import_arrives()
    {
        var look = Preset().Look;
        Spawn(P, look);
        AppearanceRuntime.Pump(1);
        Assert.Empty(_host.Draws);

        _host.Store[Key] = new LookOverlayValue { Beard = ModBeard };
        AppearanceRuntime.OnImported(Key);
        AppearanceRuntime.Pump(1);
        Assert.Equal((P.Value, VisualSlot.Beard, ModBeard), Assert.Single(_host.Draws));
        Assert.Equal(2, _changed.Count);
        Assert.Equal(new LookItemRef(ModBeard), _changed[^1].Look.Beard);
    }

    [Fact]
    public void Wear_style_puts_a_mod_style_in_the_overlay_of_a_villager_for_the_session()
    {
        var villager = new EntityId(30);
        var look = Preset().Look;
        Spawn(villager, look, player: false);

        Assert.True(AppearanceRuntime.WearStyle(villager, ModBeard, beard: true));
        Assert.Equal(look, _host.GameLook(villager.Value));       // the bytes keep the game beard
        Assert.Equal((villager.Value, VisualSlot.Beard, ModBeard), Assert.Single(_host.Draws));
        Assert.Equal(new LookItemRef(ModBeard), Appearance.Of(villager)!.Beard);

        // a game style goes into the bytes and the overlay's is dropped
        var gameBeard = CharacterCatalog.Beards.First(b => !b.Id.IsNone && b.Id != look.Beard).Id;
        Assert.True(AppearanceRuntime.WearStyle(villager, gameBeard.Value, beard: true));
        Assert.Equal(gameBeard, _host.GameLook(villager.Value).Beard);
        Assert.Equal((villager.Value, VisualSlot.Beard, 0u), _host.Draws[^1]);

        // a joined client: false, nothing written
        _visuals.IsClient = true;
        Assert.False(AppearanceRuntime.WearStyle(villager, ModBeard, beard: true));
    }

    [Fact]
    public void A_player_who_left_is_forgotten_and_a_new_world_session_starts_over()
    {
        var look = Preset().Look;
        Spawn(P, look);
        AppearanceRuntime.Pump(1);
        _host.PlayerList.Clear();
        AppearanceRuntime.Pump(1);
        _host.PlayerList.Add(P);
        AppearanceRuntime.Pump(1);
        Assert.Equal(2, _changing.Count(e => e.Source == LookChangeSource.Join));
        AppearanceRuntime.Pump(2);
        Assert.Equal(3, _changing.Count(e => e.Source == LookChangeSource.Join));
    }

    [Fact]
    public void A_write_in_flight_reads_as_written_and_is_not_taken_for_the_barber()
    {
        var look = Preset().Look;
        Spawn(P, look);
        AppearanceRuntime.Pump(1);
        _changing.Clear();
        _changed.Clear();

        _host.Hold = true;
        var skin = CharacterCatalog.SkinColors[^1].Id;
        Assert.True(Appearance.Set(P, look with { Skin = skin }));
        Assert.Equal(skin, Appearance.Of(P)!.Skin);                 // read as the write will leave it
        Assert.Equal(look.Skin, _host.GameLook(P.Value).Skin);       // the game's bytes are still the old ones
        AppearanceRuntime.Pump(1);
        _host.Land(ok: true);
        AppearanceRuntime.Pump(1);
        Assert.Equal(LookChangeSource.Mod, Assert.Single(_changing).Source);
        Assert.Equal(LookChangeSource.Mod, Assert.Single(_changed).Source);
        Assert.Equal(skin, _host.GameLook(P.Value).Skin);

        // a refused write: the game's bytes stay the look, and that isn't a barber's change either
        var other = CharacterCatalog.SkinColors[0].Id;
        Assert.True(Appearance.Set(P, look with { Skin = other }));
        _host.Land(ok: false);
        AppearanceRuntime.Pump(1);
        AppearanceRuntime.Pump(1);
        Assert.Equal(2, _changing.Count);
        Assert.DoesNotContain(_changing, e => e.Source == LookChangeSource.Barber);
        Assert.Equal(skin, Appearance.Of(P)!.Skin);

        // the barber's own change after it is seen as one
        _host.Hold = false;
        _host.Setups[P.Value] = Component(look with { Skin = other });
        AppearanceRuntime.Pump(1);
        Assert.Equal(LookChangeSource.Barber, _changing[^1].Source);
    }

    // ---- review of char-1a-look ----

    [Fact]
    public void Set_from_a_barber_handler_edits_the_change_and_keeps_its_mod_hair()
    {
        var look = Preset().Look;
        Spawn(P, look);
        AppearanceRuntime.Pump(1);
        _changing.Clear();
        _changed.Clear();

        // A handler gives a barber visitor a mod hairstyle by Appearance.Set on the same character.
        CharacterLook? seen = null;
        _handler = e =>
        {
            if (e.Source != LookChangeSource.Barber) return;
            seen = Appearance.Of(P);                                  // the look before the change
            Assert.True(Appearance.Set(P, e.Look with { Hair = new(ModHair) }));
        };
        var skin = CharacterCatalog.SkinColors.First(c => c.Id != look.Skin).Id;
        _host.Setups[P.Value] = Component(look with { Skin = skin });
        AppearanceRuntime.Pump(1);

        Assert.Equal(look, seen);
        Assert.Equal(LookChangeSource.Barber, Assert.Single(_changing).Source);   // no second Changing for the Set
        var done = Assert.Single(_changed);
        Assert.Equal(LookChangeSource.Barber, done.Source);
        Assert.Equal(new LookItemRef(ModHair), done.Look.Hair);
        Assert.Equal(skin, done.Look.Skin);
        Assert.Equal(ModHair, _host.Store[Key].Hair);
        Assert.Equal((P.Value, VisualSlot.Hair, ModHair), _host.Draws[^1]);
        Assert.Equal(new LookItemRef(ModHair), Appearance.Of(P)!.Hair);

        // Kiln's own write is not taken for another barber change
        _handler = null;
        AppearanceRuntime.Pump(1);
        AppearanceRuntime.Pump(1);
        Assert.Single(_changing);
        Assert.Equal(new LookItemRef(ModHair), Appearance.Of(P)!.Hair);
    }

    [Fact]
    public void Set_and_wear_from_a_set_handler_edit_the_change_instead_of_recursing()
    {
        var look = Preset().Look;
        Spawn(P, look);
        AppearanceRuntime.Pump(1);
        _changing.Clear();
        _changed.Clear();

        var eyes = CharacterCatalog.EyeColors.First(c => c.Id != look.Eyes).Id;
        // a handler that always sets: would recurse forever if each Set raised another Changing
        _handler = e =>
        {
            Assert.True(Appearance.Set(P, e.Look with { Eyes = eyes }));
            Assert.True(AppearanceRuntime.WearStyle(P, ModBeard, beard: true));
        };
        var other = Preset(1);
        Assert.True(Appearance.Set(P, look.WithPreset(other.Id)));
        Assert.Single(_changing);
        var done = Assert.Single(_changed);
        Assert.Equal(other.Id, done.Look.Preset);
        Assert.Equal(eyes, done.Look.Eyes);
        Assert.Equal(new LookItemRef(ModBeard), done.Look.Beard);
        Assert.Equal(eyes, _host.GameLook(P.Value).Eyes);
        Assert.Equal(ModBeard, _host.Store[Key].Beard);

        // a Set from a handler after another handler canceled: false, and nothing changes
        _handler = e =>
        {
            e.Cancel();
            Assert.False(Appearance.Set(P, look));
        };
        Assert.False(Appearance.Set(P, look));
        Assert.Equal(other.Id, _host.GameLook(P.Value).Preset);
    }

    [Fact]
    public void A_late_carried_overlay_goes_through_changing_and_a_cancel_keeps_the_old_one()
    {
        var look = Preset().Look;
        _host.Store[Key] = new LookOverlayValue { Hair = ModHair };
        Spawn(P, look);
        AppearanceRuntime.Pump(1);
        _changing.Clear();
        _changed.Clear();

        // the client's carried copy arrives with another beard; a handler refuses it
        _host.Store[Key] = new LookOverlayValue { Beard = ModBeard };
        _handler = e => e.Cancel();
        AppearanceRuntime.OnImported(Key);
        AppearanceRuntime.Pump(1);
        var ev = Assert.Single(_changing);
        Assert.Equal(LookChangeSource.Join, ev.Source);
        Assert.Equal(new LookItemRef(ModHair), ev.Old!.Hair);
        Assert.Equal(new LookItemRef(ModBeard), ev.Look.Beard);
        Assert.Empty(_changed);
        Assert.Equal(ModBeard, _host.Store[Key].Beard);               // what arrived stays saved, and the old look shows
        Assert.Equal(0u, _host.Store[Key].Hair);
        Assert.Equal(new LookItemRef(ModHair), Appearance.Of(P)!.Hair);
        Assert.NotEqual(new LookItemRef(ModBeard), Appearance.Of(P)!.Beard);

        // an edit is written over what arrived
        _host.Store[Key] = new LookOverlayValue { Beard = ModBeard };
        _handler = e => e.Look = e.Look with { Hair = new(ModHair) };
        AppearanceRuntime.OnImported(Key);
        AppearanceRuntime.Pump(1);
        Assert.Equal(ModHair, _host.Store[Key].Hair);
        Assert.Equal(ModBeard, _host.Store[Key].Beard);
        Assert.Equal(new LookItemRef(ModBeard), Assert.Single(_changed).Look.Beard);
    }

    [Fact]
    public void A_game_value_picked_while_a_canceled_arrival_stays_saved_is_not_covered_by_it_at_the_next_join()
    {
        var look = Preset().Look;
        Spawn(P, look);
        AppearanceRuntime.Pump(1);
        const uint modColor = 0x12345678;
        void Refuse()
        {
            _host.Store[Key] = new LookOverlayValue { Hair = ModHair, HairColor = modColor, Beard = ModBeard };
            _handler = e => e.Cancel();
            AppearanceRuntime.OnImported(Key);
            AppearanceRuntime.Pump(1);
            _handler = null;
            Assert.Equal(ModHair, _host.Store[Key].Hair);
        }

        // at the barber
        Refuse();
        var newHair = CharacterCatalog.HairStyles.First(h => h.Id != look.Hair).Id;
        _host.Setups[P.Value] = Component(_host.GameLook(P.Value) with { Hair = newHair });
        AppearanceRuntime.Pump(1);
        Assert.Equal(newHair, Appearance.Of(P)!.Hair);
        Assert.Equal((0u, modColor, ModBeard), (_host.Store[Key].Hair, _host.Store[Key].HairColor, _host.Store[Key].Beard));

        // at the barber, and a handler edits the change
        Refuse();
        var eyes = CharacterCatalog.EyeColors.First(c => c.Id != Appearance.Of(P)!.Eyes).Id;
        var third = CharacterCatalog.HairStyles.First(h => h.Id != look.Hair && h.Id != newHair).Id;
        _handler = e => e.Look = e.Look with { Eyes = eyes };
        _host.Setups[P.Value] = Component(_host.GameLook(P.Value) with { Hair = third });
        AppearanceRuntime.Pump(1);
        Assert.Equal((0u, modColor, ModBeard), (_host.Store[Key].Hair, _host.Store[Key].HairColor, _host.Store[Key].Beard));

        // a mod's Set
        Refuse();
        var color = CharacterCatalog.HairColors.First(c => c.Id != Appearance.Of(P)!.HairColor).Id;
        Assert.True(Appearance.Set(P, Appearance.Of(P)! with { HairColor = color }));
        Assert.Equal((ModHair, 0u, ModBeard), (_host.Store[Key].Hair, _host.Store[Key].HairColor, _host.Store[Key].Beard));

        // a canceled pick changes nothing of it
        Refuse();
        _handler = e => e.Cancel();
        _host.Setups[P.Value] = Component(_host.GameLook(P.Value) with { Hair = look.Hair });
        AppearanceRuntime.Pump(1);
        Assert.Equal((ModHair, modColor, ModBeard), (_host.Store[Key].Hair, _host.Store[Key].HairColor, _host.Store[Key].Beard));

        // the next join: the picks show, and the rest of the saved look
        _handler = null;
        Assert.True(Appearance.Set(P, Appearance.Of(P)! with { HairColor = CharacterCatalog.HairColors.First(c => c.Id != color).Id }));
        AppearanceRuntime.OnImported(Key);
        AppearanceRuntime.Pump(1);
        Assert.NotEqual(modColor, Appearance.Of(P)!.HairColor.Value);
        Assert.Equal(new LookItemRef(ModBeard), Appearance.Of(P)!.Beard);
    }

    [Fact]
    public void A_preset_picked_at_the_barber_while_a_canceled_arrival_stays_saved_replaces_its_preset_and_parts()
    {
        Spawn(P, Preset().Look);
        AppearanceRuntime.Pump(1);
        _host.Store[Key] = new LookOverlayValue { Hair = ModHair, Parts = new() { ["Chest"] = 7 } };
        _handler = e => e.Cancel();
        AppearanceRuntime.OnImported(Key);
        AppearanceRuntime.Pump(1);
        _handler = null;

        _host.Setups[P.Value] = Component(_host.GameLook(P.Value) with { Preset = Preset(1).Look.Preset });
        AppearanceRuntime.Pump(1);
        Assert.Null(_host.Store[Key].Parts);                          // another body
        Assert.Equal(ModHair, _host.Store[Key].Hair);                 // not picked: it stays
    }

    [Fact]
    public void A_villagers_session_overlay_goes_when_its_entity_does()
    {
        var villager = new EntityId(30);
        var look = Preset().Look;
        Spawn(villager, look, player: false);
        AppearanceRuntime.Pump(1);
        Assert.True(AppearanceRuntime.WearStyle(villager, ModHair, beard: false));
        Assert.Equal(new LookItemRef(ModHair), Appearance.Of(villager)!.Hair);
        AppearanceRuntime.Pump(1);                                    // still there: kept
        Assert.Equal(new LookItemRef(ModHair), Appearance.Of(villager)!.Hair);

        // it despawns; a later entity under the same id has no mod hair
        _host.Setups.Remove(villager.Value);
        AppearanceRuntime.Pump(1);
        Spawn(villager, look, player: false);
        Assert.Equal(look.Hair, Appearance.Of(villager)!.Hair);
        Assert.True(AppearanceRuntime.WearStyle(villager, ModHair, beard: false));
        Assert.Equal((villager.Value, VisualSlot.Hair, ModHair), _host.Draws[^1]);
        Assert.Equal(2, _host.Draws.Count(d => d == (villager.Value, VisualSlot.Hair, ModHair)));
    }

    [Fact]
    public void A_villager_write_releases_its_bytes_when_it_finishes_even_without_another_pump()
    {
        var villager = new EntityId(31);
        var look = Preset().Look;
        Spawn(villager, look, player: false);
        AppearanceRuntime.Pump(1);
        _host.Hold = true;
        var beard = CharacterCatalog.Beards.First(b => !b.Id.IsNone && b.Id != look.Beard).Id;
        Assert.True(AppearanceRuntime.WearStyle(villager, beard.Value, beard: true));
        Assert.Equal(1, AppearanceRuntime.WritingCount);
        _host.Land(true);
        Assert.Equal(0, AppearanceRuntime.WritingCount);
    }

    [Fact]
    public void A_villagers_finished_game_only_write_is_not_kept()
    {
        // a game style worn by a villager goes into its bytes, with no session overlay to keep: the finished write stayed
        // for its id for the life of the world
        var villager = new EntityId(31);
        var look = Preset().Look;
        Spawn(villager, look, player: false);
        AppearanceRuntime.Pump(1);
        var gameBeard = CharacterCatalog.Beards.First(b => !b.Id.IsNone && b.Id != look.Beard).Id;
        Assert.True(AppearanceRuntime.WearStyle(villager, gameBeard.Value, beard: true));
        Assert.Equal(gameBeard, _host.GameLook(villager.Value).Beard);
        AppearanceRuntime.Pump(1);
        Assert.Equal(0, AppearanceRuntime.WritingCount);
    }

    [Fact]
    public void The_games_bytes_stay_drawable_for_an_unknown_body_and_no_preset()
    {
        var preset = Preset();
        var current = preset.Look;
        var (game, overlay) = AppearanceRuntime.Split(current with { Body = (BodyType)7, Preset = CharacterPresetRef.None }, current);
        Assert.Equal(current.Body, game.Body);                       // vanilla clients draw the body they know
        Assert.Equal(current.Preset, game.Preset);                   // no preset draws no body: the current one stays
        Assert.Equal((byte)7, overlay.Body);
        Assert.Equal(0u, overlay.Preset);
        Assert.Equal((BodyType)7, overlay.Over(game).Body);

        // through Set and the barber: a body the player picks anew drops the overlay's
        Spawn(P, current);
        AppearanceRuntime.Pump(1);
        Assert.True(Appearance.Set(P, current with { Body = (BodyType)7 }));
        Assert.Equal(current.Body, _host.GameLook(P.Value).Body);
        Assert.Equal((BodyType)7, Appearance.Of(P)!.Body);
        var other = current.Body == BodyType.Male ? BodyType.Female : BodyType.Male;
        _host.Setups[P.Value] = Component(_host.GameLook(P.Value) with { Body = other });
        AppearanceRuntime.Pump(1);
        Assert.Equal(other, Appearance.Of(P)!.Body);
        Assert.False(_host.Store.ContainsKey(Key));
    }

    // ---- body shapes (char-1b-body): overlay only, through the look events, sent to Kiln clients ----

    [Fact]
    public void A_shape_goes_into_the_overlay_never_the_bytes_and_set_raises_the_look_events()
    {
        var look = Preset().Look;
        Spawn(P, look);
        AppearanceRuntime.Pump(1);
        _changing.Clear();
        _changed.Clear();
        var before = (byte[])_host.Setups[P.Value].Clone();

        var tall = new BodyShape { Height = 1.2f, Width = 1.1f };
        Assert.True(CharacterBody.Set(P, tall));
        Assert.Equal(before, _host.Setups[P.Value]);                     // the game's bytes: untouched
        Assert.Equal(0, _host.Writes);
        Assert.Equal(1.2f, _host.Store[Key].Shape!.Height);              // carried with the character
        Assert.Equal(1.1f, _host.Store[Key].Shape!.Width);
        Assert.Equal((P.Value, tall), Assert.Single(_host.Shapes));      // sent to Kiln clients
        var ev = Assert.Single(_changing);
        Assert.Equal(LookChangeSource.Mod, ev.Source);
        Assert.True(ev.Old!.Shape.IsNormal);
        Assert.Equal(tall, ev.Look.Shape);
        Assert.Equal(tall, Assert.Single(_changed).Look.Shape);
        Assert.Equal(tall, CharacterBody.Of(P));
        Assert.Equal(tall, Appearance.Of(P)!.Shape);
        Assert.True(Appearance.GameLook(P)!.Shape.IsNormal);               // the game's look has no shape

        // the same shape again: no draw; Reset: the game's size, the overlay goes
        Assert.True(CharacterBody.Set(P, tall));
        Assert.Single(_host.Shapes);
        Assert.True(CharacterBody.Reset(P));
        Assert.True(_host.Shapes[^1].Shape!.IsNormal);
        Assert.False(_host.Store.ContainsKey(Key));
        Assert.True(CharacterBody.Of(P)!.IsNormal);
    }

    [Fact]
    public void A_change_of_proportions_is_a_shape_change_and_an_equal_set_is_none()
    {
        Spawn(P, CharacterLook.FromPreset(Preset().Id));
        AppearanceRuntime.Pump(1);
        _changed.Clear();
        static BodyShape Shape(float length) => new()
        {
            Proportions = new() { Bones = new Dictionary<string, BoneSize> { ["Legs"] = new(length) } },
        };
        Assert.True(CharacterBody.Set(P, Shape(0.75f)));
        Assert.Equal(Shape(0.75f), CharacterBody.Of(P)!);
        Assert.Equal(0.75f, _host.Store[Key].Shape!.Proportions!.Bones!["Legs"].Length);   // carried with the character
        Assert.Equal((P.Value, Shape(0.75f)), Assert.Single(_host.Shapes));
        Assert.True(CharacterBody.Set(P, Shape(0.75f)));                                   // another dictionary, the same shape
        Assert.Single(_host.Shapes);
        Assert.True(CharacterBody.Set(P, Shape(0.5f)));
        Assert.Equal(2, _host.Shapes.Count);
        Assert.Equal(Shape(0.5f), _changed[^1].Look.Shape);
        Assert.True(CharacterBody.Reset(P));
        Assert.Null(CharacterBody.Of(P)!.Proportions);
    }

    [Fact]
    public void A_shape_change_can_be_canceled_or_edited_and_set_from_a_handler_edits_it()
    {
        var look = Preset().Look;
        Spawn(P, look);
        AppearanceRuntime.Pump(1);

        _handler = e => e.Cancel();
        Assert.False(CharacterBody.Set(P, BodyShape.Uniform(2f)));
        Assert.Empty(_host.Shapes);
        Assert.True(CharacterBody.Of(P)!.IsNormal);

        // a handler that edits the shape (as a size limit a server mod picks)
        _handler = e => e.Look = e.Look with { Shape = e.Look.Shape with { Height = Math.Min(e.Look.Shape.Height, 1.5f) } };
        Assert.True(CharacterBody.Set(P, BodyShape.Uniform(3f)));
        Assert.Equal(1.5f, CharacterBody.Of(P)!.Height);
        Assert.Equal(1.5f, _host.Shapes[^1].Shape!.Height);

        // CharacterBody.Set from a handler of the character's own change edits that change
        _handler = e => CharacterBody.Set(e.Character, BodyShape.Uniform(0.5f));
        var other = Preset(1);
        Assert.True(Appearance.Set(P, look.WithPreset(other.Id)));
        Assert.Equal(0.5f, CharacterBody.Of(P)!.Height);
        Assert.Equal(other.Id, _host.GameLook(P.Value).Preset);
    }

    [Fact]
    public void The_barber_keeps_the_shape_and_a_join_draws_the_carried_one()
    {
        var look = Preset().Look;
        _host.Store[Key] = new LookOverlayValue { Shape = new LookShapeValue { Height = 1.3f } };
        Spawn(P, look);
        AppearanceRuntime.Pump(1);
        Assert.Equal(1.3f, Assert.Single(_host.Shapes).Shape!.Height);   // a join draws the carried shape
        Assert.Equal(1.3f, Assert.Single(_changing).Look.Shape.Height);

        var newHair = CharacterCatalog.HairStyles.First(h => h.Id != look.Hair).Id;
        _host.Setups[P.Value] = Component(look with { Hair = newHair });
        AppearanceRuntime.Pump(1);
        Assert.Equal(LookChangeSource.Barber, _changing[^1].Source);
        Assert.Equal(1.3f, _changing[^1].Look.Shape.Height);              // the barber never changes the shape
        Assert.Equal(1.3f, _host.Store[Key].Shape!.Height);
        Assert.Single(_host.Shapes);                                      // nothing to send again
    }

    [Fact]
    public void A_player_who_leaves_takes_their_shape_along_and_a_new_world_clears_every_shape()
    {
        var look = Preset().Look;
        Spawn(P, look);
        AppearanceRuntime.Pump(1);
        var clears = _host.ShapeClears;
        Assert.True(CharacterBody.Set(P, BodyShape.Uniform(1.4f)));
        _host.PlayerList.Clear();
        AppearanceRuntime.Pump(1);
        Assert.Equal((P.Value, (BodyShape?)null), _host.Shapes[^1]);      // Kiln clients drop it
        AppearanceRuntime.Pump(2);
        Assert.Equal(clears + 1, _host.ShapeClears);
    }

    [Fact]
    public void A_host_that_stops_before_joining_another_world_clears_both_body_tables()
    {
        Spawn(P, Preset().Look);
        AppearanceRuntime.Pump(1);
        Assert.True(CharacterBody.Set(P, BodyShape.Uniform(1.4f)));
        var clears = _host.PhysicsClears;
        VisualsRuntime.OnServerStopping();
        Assert.Equal(clears + 1, _host.PhysicsClears);
        Assert.Equal(clears + 1, _host.ShapeClears);
    }

    [Fact]
    public void Reusing_a_player_id_between_ticks_drops_the_previous_characters_shape_even_before_setup()
    {
        Spawn(P, Preset().Look);
        AppearanceRuntime.Pump(1);
        Assert.True(CharacterBody.Set(P, BodyShape.Uniform(0.8f)));
        _host.Keys[P.Value] = new CharacterKey(8, Guid.NewGuid());
        var setup = _host.Setups[P.Value];
        _host.Setups.Remove(P.Value);
        AppearanceRuntime.Pump(1);
        Assert.Equal((P.Value, BodyShape.Normal), _host.Physics[^1]);
        Assert.Equal((P.Value, BodyShape.Normal), _host.Shapes[^1]);
        _host.Setups[P.Value] = setup;
        AppearanceRuntime.Pump(1);
        Assert.Equal(BodyShape.Normal, CharacterBody.Of(P));
        Assert.Equal(0.8f, _host.Store[Key].Shape!.Height);
        Assert.Equal(2, _changed.Count(e => e.Source == LookChangeSource.Join));
    }

    [Fact]
    public void A_villagers_shape_is_for_the_session_and_goes_with_its_entity()
    {
        var villager = new EntityId(30);
        var look = Preset().Look;
        Spawn(villager, look, player: false);
        AppearanceRuntime.Pump(1);
        Assert.True(CharacterBody.Set(villager, BodyShape.Uniform(0.7f)));
        Assert.Equal((villager.Value, BodyShape.Uniform(0.7f)), Assert.Single(_host.Shapes));
        Assert.Equal(0.7f, CharacterBody.Of(villager)!.Height);
        Assert.Empty(_host.Store);                                        // nothing carried for a villager

        _host.Setups.Remove(villager.Value);
        AppearanceRuntime.Pump(1);
        Assert.Equal((villager.Value, (BodyShape?)null), _host.Shapes[^1]);
        Spawn(villager, look, player: false);
        Assert.True(CharacterBody.Of(villager)!.IsNormal);
    }

    [Fact]
    public void Body_shape_arguments_and_split()
    {
        Assert.Throws<ArgumentNullException>(() => CharacterBody.Set(P, null!));
        Assert.Throws<ArgumentException>(() => CharacterBody.Set(EntityId.None, BodyShape.Normal));
        Assert.False(CharacterBody.Set(new EntityId(999), BodyShape.Uniform(2f)));   // no character setup
        Assert.Null(CharacterBody.Of(new EntityId(999)));

        var current = Preset().Look;
        var shape = new BodyShape { Height = 0.9f, Labels = 1.2f, Colliders = 1f };
        var (game, overlay) = AppearanceRuntime.Split(current with { Shape = shape }, current);
        Assert.True(game.Shape.IsNormal);
        Assert.Equal(current, game);
        Assert.Equal(shape, overlay.ShapeOf());
        Assert.Equal(shape, overlay.Over(game).Shape);
        Assert.False(overlay.IsEmpty);
        var (_, plain) = AppearanceRuntime.Split(current with { Shape = BodyShape.Uniform(1f) }, current);
        Assert.Null(plain.Shape);
        Assert.True(plain.IsEmpty);

        // a carried value someone edited badly reads as the game's size there, never throws
        var bad = new LookShapeValue { Height = float.NaN, Width = -2f, Labels = 1.5f };
        Assert.Equal(new BodyShape { Labels = 1.5f }, bad.ToShape());
        var copy = new LookOverlayValue { Shape = new LookShapeValue { Height = 2f } };
        var c = copy.Copy();
        c.Shape!.Height = 3f;
        Assert.Equal(2f, copy.Shape.Height);                              // Copy is deep for the shape
    }

    [Fact]
    public void A_profile_shape_is_saved_into_the_carried_overlay_and_reloaded_in_game()
    {
        var look = Preset().Look;
        _host.Store[Key] = new LookOverlayValue { Hair = ModHair };
        Spawn(P, look);
        AppearanceRuntime.Pump(1);

        var commit = new ProfileLooks().CommitShape(Key, new ShapeFactors(1.25f, Width: 0.9f));
        Assert.Equal(1f, _host.Store[Key].Shape?.Height ?? 1f);           // nothing until the upload commits
        commit();
        Assert.Equal(1.25f, _host.Store[Key].Shape!.Height);
        Assert.Equal(ModHair, _host.Store[Key].Hair);                     // the rest of the overlay stays
        AppearanceRuntime.Pump(1);
        Assert.Equal(1.25f, _host.Shapes[^1].Shape!.Height);
        Assert.Equal(1.25f, CharacterBody.Of(P)!.Height);
        Assert.Equal(new ShapeFactors(1.25f, Width: 0.9f), new ProfileLooks().CaptureShape(Key));

        new ProfileLooks().CommitShape(Key, new ShapeFactors())();       // all 1: the shape goes
        Assert.Null(_host.Store[Key].Shape);
        Assert.Null(new ProfileLooks().CaptureShape(Key));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProfileLooks().CommitShape(Key, new ShapeFactors(0f)));
    }

    [Fact]
    public void A_profile_saves_the_named_looks_then_the_shape_and_neither_drops_the_other()
    {
        // the profile codec's two post-mod-data writes (CharacterBuild.LookCommit): the named looks, then the shape, each a
        // fresh read of the carried overlay, so one keeps what the other wrote
        var (load, save) = (ProfileLooks.LoadOverlay, ProfileLooks.SaveOverlay);
        ProfileLooks.LoadOverlay = k => _host.LoadOverlay(k);
        ProfileLooks.SaveOverlay = (k, v) => _host.SaveOverlay(k, v);
        try
        {
            _host.Store[Key] = new LookOverlayValue { Hair = ModHair, Shape = LookShapeValue.From(new BodyShape { Height = 1.3f }) };
            var preset = Preset();
            var bridge = new ProfileLooks();
            bridge.Apply(Key, new AppearanceNames(Skin: preset.Look.Skin.DisplayName), preset.Look.Encode(), out var looks);
            var shape = bridge.CommitShape(Key, new ShapeFactors(1.1f));
            looks!();
            Assert.Equal(ModHair, _host.Store[Key].Hair);                  // only the named field changes
            Assert.Equal(1.3f, _host.Store[Key].Shape!.Height);            // and the stored shape stays
            shape();
            Assert.Equal(1.1f, _host.Store[Key].Shape!.Height);
            Assert.Equal(ModHair, _host.Store[Key].Hair);                  // the shape keeps the named looks

            // a preset names every field: the mod hairstyle goes, the shape stays
            bridge.Apply(Key, new AppearanceNames(Preset: preset.DisplayName), preset.Look.Encode(), out looks);
            looks!();
            Assert.Equal(0u, _host.Store[Key].Hair);
            Assert.Equal(1.1f, _host.Store[Key].Shape!.Height);

            // raw data without names clears the looks, not the shape; a reset clears the whole layer
            _host.Store[Key].Hair = ModHair;
            bridge.ClearOverlay(Key, keepShape: true)!();
            Assert.Equal(0u, _host.Store[Key].Hair);
            Assert.Equal(1.1f, _host.Store[Key].Shape!.Height);
            bridge.ClearOverlay(Key, keepShape: false)!();
            Assert.False(_host.Store.ContainsKey(Key));
        }
        finally
        {
            (ProfileLooks.LoadOverlay, ProfileLooks.SaveOverlay) = (load, save);
        }
    }

    [Fact]
    public void The_look_layer_writes_a_shape_and_parts_only_when_it_has_them()
    {
        // an overlay without either saves exactly as 0.2.0-dev.33.17's did (the launcher's codec reads it as before)
        var plain = System.Text.Json.JsonSerializer.Serialize(new LookOverlayValue { Hair = ModHair });
        Assert.DoesNotContain("Shape", plain);
        Assert.DoesNotContain("Parts", plain);
        var full = new LookOverlayValue
        {
            Hair = ModHair,
            Shape = LookShapeValue.From(new BodyShape { Height = 1.2f }),
            Parts = new(StringComparer.OrdinalIgnoreCase) { ["Chest"] = 5u },
        };
        var json = System.Text.Json.JsonSerializer.Serialize(full);
        Assert.Contains("\"Shape\":{\"Height\":1.2", json);
        Assert.Contains("\"Parts\":{\"Chest\":5}", json);
        var back = System.Text.Json.JsonSerializer.Deserialize<LookOverlayValue>(json)!;
        Assert.True(back.SameAs(full));
        Assert.Equal(1.2f, back.ShapeOf().Height);
    }

    [Fact]
    public void A_look_that_differs_only_in_its_shape_is_another_look()
    {
        var look = Preset().Look;
        var tall = look with { Shape = new BodyShape { Height = 1.2f } };
        Assert.NotEqual(look, tall);
        Assert.False(look.Equals(tall));
        Assert.NotEqual(look.GetHashCode(), tall.GetHashCode());
        Assert.Equal(tall, look with { Shape = new BodyShape { Height = 1.2f } });
        Assert.Equal(tall.GetHashCode(), (look with { Shape = new BodyShape { Height = 1.2f } }).GetHashCode());
        // so a shape-only change at Set or a handler's edit is a change: it is written and raises the events
        Spawn(P, look);
        AppearanceRuntime.Pump(1);
        _changed.Clear();
        Assert.True(Appearance.Set(P, Appearance.Of(P)! with { Shape = new BodyShape { Height = 1.2f } }));
        Assert.Equal(1.2f, Assert.Single(_changed).Look.Shape.Height);
    }

    [Fact]
    public void Body_physics_follows_every_draw_shape_and_clear_path()
    {
        var look = Preset().Look;
        var tall = new BodyShape { Height = 1.5f, Colliders = 1.3f, Step = 1.8f, Camera = 1.4f };
        _host.Store[Key] = new LookOverlayValue { Shape = LookShapeValue.From(tall) };
        Spawn(P, look);

        // 1. Player join (DrawLocked) applies physics alongside DrawShape
        AppearanceRuntime.Pump(1);
        Assert.Equal((P.Value, tall), _host.Physics[^1]);

        // 2. CharacterBody.Set updates physics
        var shorter = new BodyShape { Height = 0.8f, Colliders = 0.9f, Step = 1.1f };
        Assert.True(CharacterBody.Set(P, shorter));
        Assert.Equal((P.Value, shorter), _host.Physics[^1]);

        // 3. Villager path in Write applies physics
        var npc = new EntityId(500);
        _host.Setups[npc.Value] = Component(look);
        var npcShape = new BodyShape { Height = 1.2f, Colliders = 1.2f };
        Assert.True(CharacterBody.Set(npc, npcShape));
        Assert.Equal((npc.Value, npcShape), _host.Physics[^1]);

        // 4. Player leave clears physics
        _host.PlayerList.Remove(P);
        AppearanceRuntime.Pump(1);
        Assert.Contains((P.Value, (BodyShape?)null), _host.Physics);

        // 5. Villager despawn clears physics
        _host.Setups.Remove(npc.Value);
        AppearanceRuntime.Pump(1);
        Assert.Contains((npc.Value, (BodyShape?)null), _host.Physics);

        // 6. Server world change calls ClearPhysics alongside ClearShapes
        var clears = _host.PhysicsClears;
        AppearanceRuntime.Pump(2);
        Assert.Equal(clears + 1, _host.PhysicsClears);
        Assert.Equal(_host.ShapeClears, _host.PhysicsClears);
    }

    // ---- mods' looks (char-3-looks) ----

    [Fact]
    public void A_mod_preset_set_on_a_player_keeps_vanilla_bytes_and_draws_its_hair_and_colours()
    {
        ModLooksTests.RegisterRaces();
        var start = ModLooksTests.GamePreset.Look;
        Spawn(P, start);
        AppearanceRuntime.Pump(1);
        _host.Entries.Clear();

        Assert.True(Appearance.Set(P, CharacterLook.FromPreset(new CharacterPresetRef(ModLooksTests.Tiefling))));
        AppearanceRuntime.Pump(1);
        var game = _host.GameLook(P.Value);
        Assert.Equal(ModLooksTests.GamePreset.Id, game.Preset);
        Assert.Equal(ModLooksTests.BraidBase, game.Hair);
        Assert.True(CharacterCatalog.IsGameColor(game.Skin));
        Assert.Equal((ModLooksTests.Tiefling, ModLooksTests.Braid, ModLooksTests.Ember), (_host.Store[Key].Preset, _host.Store[Key].Hair, _host.Store[Key].Skin));
        Assert.Equal(new CharacterPresetRef(ModLooksTests.Tiefling), Appearance.Of(P)!.Preset);

        var hair = _host.Entries.Last(e => e.Slot == VisualSlot.Hair).Entry!.Value;
        Assert.Equal(new ItemId(ModLooksTests.Braid), hair.Item);
        Assert.Equal(new VisualColors(ModLooksTests.AshRgb, ModLooksTests.AshRgb, ModLooksTests.AshTips), hair.Colors);
        Assert.Equal(VisualColors.All(ModLooksTests.EmberRgb), _host.Entries.Last(e => e.Slot == VisualSlot.Skin).Entry!.Value.Colors);

        // nothing changed: no redraw
        var n = _host.Entries.Count;
        AppearanceRuntime.Pump(1);
        Assert.Equal(n, _host.Entries.Count);
    }

    [Fact]
    public void The_barber_moves_a_mod_hairstyle_from_the_bytes_into_the_overlay()
    {
        ModLooksTests.RegisterRaces();
        var look = ModLooksTests.GamePreset.Look;
        Spawn(P, look);
        AppearanceRuntime.Pump(1);
        _changed.Clear();

        // Kiln clients' barber lists mods' hairstyles: the pick comes in as the mod's item in the game's bytes
        _host.Setups[P.Value] = Component(look with { Hair = new(ModLooksTests.Braid), HairColor = new(ModLooksTests.Ash) });
        AppearanceRuntime.Pump(1);
        var game = _host.GameLook(P.Value);
        Assert.Equal(ModLooksTests.BraidBase, game.Hair);                       // the bytes stay vanilla
        Assert.True(CharacterCatalog.IsGameColor(game.HairColor));
        Assert.Equal((ModLooksTests.Braid, ModLooksTests.Ash), (_host.Store[Key].Hair, _host.Store[Key].HairColor));
        Assert.Equal(new LookItemRef(ModLooksTests.Braid), Assert.Single(_changed).Look.Hair);
        Assert.Equal(new ItemId(ModLooksTests.Braid), _host.Entries.Last(e => e.Slot == VisualSlot.Hair).Entry!.Value.Item);

        // the split's own write is not a second barber change
        _changed.Clear();
        AppearanceRuntime.Pump(1);
        Assert.Empty(_changed);
    }

    [Fact]
    public void A_barber_pick_its_unlock_rule_refuses_goes_back_to_what_the_character_had()
    {
        ModLooksTests.RegisterRaces(LookUnlock.ModOnly);
        var look = ModLooksTests.GamePreset.Look;
        Spawn(P, look);
        AppearanceRuntime.Pump(1);

        _host.Setups[P.Value] = Component(look with { Hair = new(ModLooksTests.Braid), Skin = new(ModLooksTests.Ember) });
        AppearanceRuntime.Pump(1);
        var game = _host.GameLook(P.Value);
        Assert.Equal(look.Hair, game.Hair);                                     // refused: the old hair
        Assert.Equal(0u, _host.Store[Key].Hair);
        Assert.Equal(ModLooksTests.Ember, _host.Store[Key].Skin);               // the skin colour may be picked
        Assert.Contains(_host.Logs, l => l.Contains("put back (Mods only)", StringComparison.Ordinal));

        // a mod gives it anyway: Set is not the barber
        Assert.True(Appearance.Set(P, Appearance.Of(P)! with { Hair = new(ModLooksTests.Braid) }));
        Assert.Equal(ModLooksTests.Braid, _host.Store[Key].Hair);
    }

    [Fact]
    public void A_refused_barber_pick_over_a_mod_hairstyle_puts_the_old_bytes_back_too()
    {
        ModLooksTests.RegisterRaces(LookUnlock.ModOnly);
        // the character wears a mod hairstyle (no base of its own) over a game hairstyle in the bytes other than its preset's
        var look = Preset().Look;
        var bytesHair = CharacterCatalog.HairStyles.Where(h => !h.IsMod && !h.Id.IsNone && h.Id != look.Hair).ElementAt(2).Id;
        _host.Store[Key] = new LookOverlayValue { Hair = ModHair };
        Spawn(P, look with { Hair = bytesHair });
        AppearanceRuntime.Pump(1);

        _host.Setups[P.Value] = Component(look with { Hair = new(ModLooksTests.Braid) });
        AppearanceRuntime.Pump(1);
        Assert.Equal(bytesHair, _host.GameLook(P.Value).Hair);                 // the bytes it had, not a recomputed base
        Assert.Equal(ModHair, _host.Store[Key].Hair);
        Assert.Equal(new LookItemRef(ModHair), Appearance.Of(P)!.Hair);
    }

    [Fact]
    public void A_join_moves_a_mod_hairstyle_in_the_game_bytes_into_the_overlay()
    {
        // a Kiln client's creator lists mods' hairstyles: a character can come in with one in the game's bytes
        ModLooksTests.RegisterRaces();
        Spawn(P, ModLooksTests.GamePreset.Look with { Hair = new(ModLooksTests.Braid) });
        AppearanceRuntime.Pump(1);
        Assert.Equal(ModLooksTests.BraidBase, _host.GameLook(P.Value).Hair);   // players without Kiln get the base
        Assert.Equal(ModLooksTests.Braid, _host.Store[Key].Hair);
        Assert.Equal(new LookItemRef(ModLooksTests.Braid), Assert.Single(_changed).Look.Hair);
        Assert.Equal(new LookItemRef(ModLooksTests.Braid), Appearance.Of(P)!.Hair);

        // the split's own write is not a barber change
        _changed.Clear();
        AppearanceRuntime.Pump(1);
        Assert.Empty(_changed);
    }

    [Fact]
    public void A_join_with_a_mod_hairstyle_its_unlock_rule_refuses_gets_the_base_and_a_carried_one_stays()
    {
        ModLooksTests.RegisterRaces(LookUnlock.ModOnly);
        Spawn(P, ModLooksTests.GamePreset.Look with { Hair = new(ModLooksTests.Braid) });
        AppearanceRuntime.Pump(1);
        Assert.Equal(ModLooksTests.BraidBase, _host.GameLook(P.Value).Hair);
        Assert.False(_host.Store.ContainsKey(Key));
        Assert.Equal(ModLooksTests.BraidBase, Appearance.Of(P)!.Hair);
        Assert.Contains(_host.Logs, l => l.Contains("(Mods only)", StringComparison.Ordinal));

        // the carried overlay is Kiln's (a mod gave it): the rule doesn't take it back at a later join
        AppearanceRuntime.Reset(_host);
        _host.Store[Key] = new LookOverlayValue { Hair = ModLooksTests.Braid };
        AppearanceRuntime.Pump(2);
        Assert.Equal(new LookItemRef(ModLooksTests.Braid), Appearance.Of(P)!.Hair);
    }

    [Fact]
    public void Mod_looks_registering_or_going_away_redraws_the_characters_that_carry_them()
    {
        _host.Store[Key] = new LookOverlayValue { HairColor = ModLooksTests.Ash };
        Spawn(P, Preset().Look);
        AppearanceRuntime.Pump(1);
        Assert.DoesNotContain(_host.Entries, e => e.Entry is not null);       // a colour no mod has: nothing to draw

        ModLooksTests.RegisterRaces();
        AppearanceRuntime.Pump(1);
        var hair = _host.Entries.Last(e => e.Slot == VisualSlot.Hair).Entry!.Value;
        Assert.Null(hair.Item);
        Assert.Equal(new VisualColors(ModLooksTests.AshRgb, ModLooksTests.AshRgb, ModLooksTests.AshTips), hair.Colors);

        ModLooks.Forget("races");
        AppearanceRuntime.Pump(1);
        Assert.Null(_host.Entries[^1].Entry);
        Assert.Equal(VisualSlot.Hair, _host.Entries[^1].Slot);
        Assert.Equal(ModLooksTests.Ash, _host.Store[Key].HairColor);           // the carried look keeps it for when the mod is back
    }

    // ---- a hosted barber's draft: a tile the player picks needs its unlock (0.2.0-dev.33.23) ----

    private const uint Locked = 0x7e5e7901, ModFeet = 0x51a0c0de;

    /// <summary>The host's own player opens the barber (CharacterEditor on this host, with the editor's test host).</summary>
    private static CharacterEditorTests.FakeEditorHost OpenHostedBarber(CharacterLook look)
    {
        // 1.0: the host applies a queued draft only for its own player, connection, character and world (as PresetPartsTests' hosts)
        var editor = new CharacterEditorTests.FakeEditorHost
        {
            IsHosting = true, ClientWorldSession = 1, LocalPlayer = P, LocalCharacter = Key, ApplyOnHost = true,
        };
        CharacterEditorRuntime.ResetForTests(editor);
        editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", look);
        CharacterEditorRuntime.Pump();
        return editor;
    }

    /// <summary>The barber's Apply: the editor finishes and hands its draft over.</summary>
    private static void Finish(CharacterEditorTests.FakeEditorHost editor)
    {
        editor.EnqueueClosed(CharacterEditorNative.ModeBarber, applied: true, Guid.Empty, "");
        CharacterEditorRuntime.Pump();
    }

    /// <summary>The game's half of the barber's Apply: its own write of the editor's bytes, which the pump sees as a barber
    /// change of its own.</summary>
    private void GameHalf(CharacterEditorTests.FakeEditorHost editor)
    {
        _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
        AppearanceRuntime.Pump(1);
    }

    /// <summary>The draft the editor handed over, decided on the host's service tick (LiveCharacterEditorHost.ApplyBarberOverlay,
    /// then CharacterEditorRuntime's service tick).</summary>
    private static bool HandOver(CharacterEditorTests.FakeEditorHost editor)
    {
        CharacterEditorRuntime.OnServiceTick(default);  // 1.0: the finished draft is handed over (and applied) on the service tick
        Assert.Single(editor.AppliedBarberOverlays);
        return editor.LastBarberApply == true;
    }

    [Fact]
    public void A_barber_tile_mark_is_not_part_of_a_look_and_setting_the_style_clears_it()
    {
        var look = Preset().Look with { Hair = new(Locked) };
        var marked = look with { BarberHair = true, BarberBeard = true };
        Assert.Equal(look, marked);
        Assert.Equal(look.GetHashCode(), marked.GetHashCode());
        Assert.True((marked with { Skin = CharacterCatalog.SkinColors[1].Id }).BarberHair);
        Assert.True(marked.WithPart(BodyPartSlot.Feet, new(ModFeet)).BarberHair);
        Assert.False((marked with { Hair = new(Locked) }).BarberHair);
        Assert.True((marked with { Hair = new(Locked) }).BarberBeard);
        Assert.False(marked.WithPart(BodyPartSlot.Beard, LookItemRef.None).BarberBeard);
        Assert.False(marked.WithoutPart(BodyPartSlot.Hair).BarberHair);

        var overlay = new LookOverlayValue { Hair = Locked, BarberHair = true };
        Assert.True(overlay.Copy().BarberHair);
        Assert.True(overlay.SameAs(new LookOverlayValue { Hair = Locked }));
        Assert.DoesNotContain("Barber", System.Text.Json.JsonSerializer.Serialize(overlay), StringComparison.Ordinal);
    }

    /// <summary>The ways a tile the player picked reaches the host in a mod's draft: copied from CurrentLook (alone, with a
    /// part, through a second copy), or picked in the game's list after the mod drafted. The game's half comes before the
    /// hand-over or after the draft is decided. (1.0's own cases are PresetPartsTests' draft-without-a-preset tests.)</summary>
    public static TheoryData<string, bool, bool, bool> PickedTiles()
    {
        var data = new TheoryData<string, bool, bool, bool>();
        foreach (var way in new[] { "copied", "copied with a part", "copied twice", "picked after the draft" })
            foreach (var beard in new[] { false, true })
                foreach (var grant in new[] { false, true })
                    foreach (var gameFirst in new[] { true, false })
                        data.Add(way, beard, grant, gameFirst);
        return data;
    }

    [Theory]
    [MemberData(nameof(PickedTiles))]
    public void A_mod_style_tile_the_player_picks_in_a_hosted_barber_needs_its_unlock_and_a_mod_can_grant_it(string way, bool beard,
        bool grant, bool gameFirst)
    {
        ModLooksTests.RegisterRaces();
        var original = Preset().Look;
        Spawn(P, original);
        AppearanceRuntime.Pump(1);
        var slot = beard ? BodyPartSlot.Beard : BodyPartSlot.Hair;
        // Its game style is another one than the character wears: a refused pick must not leave that behind.
        var basis = beard ? CharacterCatalog.Beards.First(b => !b.IsMod && !b.Id.IsNone && b.Id != original.Beard).Id
            : CharacterCatalog.HairStyles.First(h => !h.IsMod && !h.Id.IsNone && h.Id != original.Hair).Id;
        ModLooks.Register(new ModStyle("races", "locked", Locked, beard ? LookItemKind.Beard : LookItemKind.Hair, basis.Value, [], null,
            LookUnlock.ModOnly));
        var editor = OpenHostedBarber(original);
        try
        {
            CharacterLook Current() => CharacterEditor.CurrentLook!;
            void Pick() => editor.DraftSetup = Component(CharacterLook.DecodeComponent(editor.DraftSetup).WithPart(slot, new(Locked)));
            var want = original with { Skin = new(ModLooksTests.Ember) };
            if (way == "picked after the draft")
            {
                CharacterEditor.SetDraft(Current() with { Skin = want.Skin });
                Pick();
            }
            else
            {
                Pick();
                CharacterEditor.SetDraft(Current() with { Skin = want.Skin });
                if (way == "copied with a part")
                {
                    CharacterEditor.SetDraft(Current().WithPart(BodyPartSlot.Feet, new(ModFeet)));
                    want = want.WithPart(BodyPartSlot.Feet, new(ModFeet));
                }
                if (way == "copied twice")
                {
                    CharacterEditor.SetDraft(Current() with { NewProportions = !original.NewProportions });
                    want = want with { NewProportions = !original.NewProportions };
                }
            }
            Assert.Equal(new LookItemRef(Locked), Current().Part(slot));
            // A mod that sets the style itself gives it: that is the mod's choice, not the player's pick.
            if (grant) CharacterEditor.SetDraft(Current().WithPart(slot, new(Locked)));
            // 1.0: the game's half and the draft are one decision, made when both are in: one Barber change in all.
            _changing.Clear();
            Finish(editor);
            if (gameFirst) GameHalf(editor);
            Assert.True(HandOver(editor));

            var allowed = grant ? new LookItemRef(Locked) : original.Part(slot)!.Value;
            Assert.Equal(want.WithPart(slot, allowed), Appearance.Of(P));
            var game = _host.GameLook(P.Value);
            Assert.Equal(grant ? basis : original.Part(slot)!.Value, game.Part(slot));
            Assert.True(CharacterCatalog.IsGameStyle(game.Hair) && CharacterCatalog.IsGameStyle(game.Beard));
            var stored = _host.Store[Key];
            Assert.Equal(grant ? Locked : 0u, beard ? stored.Beard : stored.Hair);
            Assert.Equal(ModLooksTests.Ember, stored.Skin);
            // The draft's own change offers the handler what the player may have, never a refused pick.
            Assert.Equal(allowed, Assert.Single(_changing, e => e.Source == LookChangeSource.Barber).Look.Part(slot));
            if (gameFirst) return;

            // 1.0 (LateDraft): the game's half after the draft is the late half of the same decision, not a new barber pick.
            // It never grants the refused style, and a copied tile's game style doesn't replace the put-back. (On 33.x it does.)
            GameHalf(editor);
            Assert.Equal(want.WithPart(slot, allowed), Appearance.Of(P));
            Assert.Equal(grant ? Locked : 0u, beard ? _host.Store[Key].Beard : _host.Store[Key].Hair);
            Assert.Equal(ModLooksTests.Ember, _host.Store[Key].Skin);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_refused_tile_puts_back_the_mod_style_the_character_wore_when_the_barber_opened(bool gameFirst)
    {
        ModLooksTests.RegisterRaces();
        var original = Preset().Look;
        Spawn(P, original);
        AppearanceRuntime.Pump(1);
        Assert.True(Appearance.Set(P, original with { Hair = new(ModLooksTests.Braid) }));
        // The locked style's game style is neither the character's nor Braid's: the game's half takes Braid off.
        var basis = CharacterCatalog.HairStyles.First(h => !h.IsMod && !h.Id.IsNone && h.Id != original.Hair && h.Id != ModLooksTests.BraidBase).Id;
        ModLooks.Register(new ModStyle("races", "locked", Locked, LookItemKind.Hair, basis.Value, [], null, LookUnlock.ModOnly));
        var editor = OpenHostedBarber(_host.GameLook(P.Value));
        try
        {
            editor.DraftSetup = Component(CharacterLook.DecodeComponent(editor.DraftSetup) with { Hair = new(Locked) });
            CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Skin = new(ModLooksTests.Ember) });
            Finish(editor);
            if (gameFirst)
            {
                // 1.0 (StagedBarberGame): the game's half waits for the draft, so Braid stays on until the one decision.
                // (On 33.x the game's half is its own change and shows the locked style's game style first.)
                GameHalf(editor);
                Assert.Equal(new LookItemRef(ModLooksTests.Braid), Appearance.Of(P)!.Hair);
            }
            Assert.True(HandOver(editor));

            Assert.Equal(original with { Hair = new(ModLooksTests.Braid), Skin = new(ModLooksTests.Ember) }, Appearance.Of(P));
            Assert.Equal(ModLooksTests.Braid, _host.Store[Key].Hair);
            Assert.Equal(ModLooksTests.BraidBase, _host.GameLook(P.Value).Hair);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_tile_whose_unlock_allows_it_is_given_and_checked_once(bool pickedAfterTheDraft)
    {
        ModLooksTests.RegisterRaces();
        var original = Preset().Look;
        Spawn(P, original);
        AppearanceRuntime.Pump(1);
        var basis = CharacterCatalog.HairStyles.First(h => !h.IsMod && !h.Id.IsNone && h.Id != original.Hair).Id;
        var checks = 0;
        ModLooks.Register(new ModStyle("races", "earned", Locked, LookItemKind.Hair, basis.Value, [], null,
            LookUnlock.When(_ => ++checks > 0, "Earned")));
        var editor = OpenHostedBarber(original);
        try
        {
            void Pick() => editor.DraftSetup = Component(CharacterLook.DecodeComponent(editor.DraftSetup) with { Hair = new(Locked) });
            if (!pickedAfterTheDraft) Pick();
            CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Skin = new(ModLooksTests.Ember) });
            if (pickedAfterTheDraft) Pick();
            Finish(editor);
            GameHalf(editor);
            Assert.True(HandOver(editor));

            Assert.Equal(original with { Hair = new(Locked), Skin = new(ModLooksTests.Ember) }, Appearance.Of(P));
            Assert.Equal(Locked, _host.Store[Key].Hair);
            Assert.Equal(basis, _host.GameLook(P.Value).Hair);
            Assert.Equal(1, checks);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Fact]
    public void A_game_style_tile_copied_into_a_hosted_barber_draft_needs_no_unlock()
    {
        ModLooksTests.RegisterRaces(LookUnlock.ModOnly);
        var original = Preset().Look;
        Spawn(P, original);
        AppearanceRuntime.Pump(1);
        var other = CharacterCatalog.HairStyles.First(h => !h.IsMod && !h.Id.IsNone && h.Id != original.Hair).Id;
        var editor = OpenHostedBarber(original);
        try
        {
            editor.DraftSetup = Component(CharacterLook.DecodeComponent(editor.DraftSetup) with { Hair = other });
            CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Skin = new(ModLooksTests.Ember) });
            Finish(editor);
            GameHalf(editor);
            Assert.True(HandOver(editor));

            Assert.Equal(original with { Hair = other, Skin = new(ModLooksTests.Ember) }, Appearance.Of(P));
            Assert.Equal(other, _host.GameLook(P.Value).Hair);
            Assert.DoesNotContain(_host.Logs, l => l.Contains("put back", StringComparison.Ordinal));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Fact]
    public void A_look_this_game_cannot_read_is_unknown_never_a_made_up_one()
    {
        var look = Preset().Look;
        Assert.Equal(look, Appearance.Seen(true, Component(look)));
        Assert.Equal(look.Voice, Appearance.Seen(true, Component(look))!.Voice);
        Assert.Null(Appearance.Seen(false, Component(look)));                       // not here, or not read
        Assert.Null(Appearance.Seen(true, new byte[CharacterLook.ComponentSize]));  // not set up yet
        Assert.Null(Appearance.Seen(true, new byte[8]));
        Assert.Null(Appearance.ClientOf(default));
    }
}
