// SPDX-License-Identifier: MIT
// Appearance (KILNX037): the split between the game's CharacterSetup and Kiln's look overlay, the overlay carried with the
// character and drawn through kiln.visuals, and CharacterLookChanging / Changed at a join, at the barber and on Set.
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class AppearanceTests : IDisposable
{
    private sealed class FakeLookHost : IAppearanceHost
    {
        public readonly List<EntityId> PlayerList = [];
        public readonly Dictionary<uint, byte[]> Setups = new();
        public readonly Dictionary<uint, CharacterKey> Keys = new();
        public readonly Dictionary<CharacterKey, LookOverlayValue> Store = new();
        public readonly List<(uint Entity, VisualSlot Slot, uint Item)> Draws = [];
        public readonly List<string> Logs = [];
        public int Writes;
        /// <summary>True: writes wait for <see cref="Land"/> (a tracked write lands in a later sim step).</summary>
        public bool Hold;
        private readonly List<(uint Entity, byte[] Bytes, TaskCompletionSource<bool> Done)> _held = [];

        public IReadOnlyList<EntityId> Players => PlayerList;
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

        public CharacterKey KeyOf(EntityId entity) => Keys.GetValueOrDefault(entity.Value);
        public LookOverlayValue? LoadOverlay(CharacterKey character) => Store.TryGetValue(character, out var v) ? v.Copy() : null;

        public void SaveOverlay(CharacterKey character, LookOverlayValue? value)
        {
            if (value is null || value.IsEmpty) Store.Remove(character);
            else Store[character] = value.Copy();
        }

        public void Draw(EntityId entity, VisualSlot slot, uint item) => Draws.Add((entity.Value, slot, item));
        public void Log(LogLevel level, string text) => Logs.Add($"{level}: {text}");

        public CharacterLook GameLook(uint entity) => CharacterLook.Decode(Setups[entity]);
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
}
