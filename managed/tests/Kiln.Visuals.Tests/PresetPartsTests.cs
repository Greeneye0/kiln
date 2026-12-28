// SPDX-License-Identifier: MIT
// A mod preset's own body parts (KILNX037, v1-looks): CharacterPresetBlock.Parts resolved to items when the block compiles
// (Kiln.Blocks), kept in the catalog (CharacterPresetInfo.Parts) and given to a look wherever the preset is applied: WithPreset
// (and so CharacterPresetInfo.Look and Appearance.Set), a server character profile's preset, a pick of the preset in the
// game's bytes (the barber) and the character editor's barber draft. A preset clears the old custom parts first and gives its
// own; per-slot choices after it win. The body shape is not part of a preset: applying one keeps the character's size.
using System.Text.Json;
using Kiln;
using Xunit;

namespace VisualsTests;

#pragma warning disable KILNX037 // the character look API is experimental

[Collection("VisualsRuntime")]
public sealed class PresetPartsTests : IDisposable
{
    private sealed class FakeLookHost : IAppearanceHost
    {
        public readonly List<EntityId> PlayerList = [];
        public readonly Dictionary<uint, byte[]> Setups = new();
        public readonly Dictionary<uint, CharacterKey> Keys = new();
        public readonly Dictionary<CharacterKey, LookOverlayValue> Store = new();
        public readonly List<(uint Entity, VisualSlot Slot, LookPartDraw Draw)> PartDraws = [];
        public readonly List<BodyShape?> Shapes = [];
        public readonly List<string> Logs = [];
        public TaskCompletionSource<bool>? HeldWrite;
        public ulong Visit;
        public bool FailNextRead;
        public bool ImportUnavailable;
        public int ImportReads;
        public bool RejectWrites;
        public bool FailSubmittedWrite;
        public uint? ServerSession { get; set; }

        public IReadOnlyList<EntityId> Players => PlayerList;
        public bool Exists(EntityId entity) => Setups.ContainsKey(entity.Value);
        public byte[]? ReadSetup(EntityId entity) => Setups.TryGetValue(entity.Value, out var b) ? (byte[])b.Clone() : null;

        public Task<bool>? WriteSetup(EntityId entity, byte[] setup)
        {
            if (RejectWrites || !Setups.ContainsKey(entity.Value) || setup.Length != CharacterLook.ComponentSize) return null;
            if (HeldWrite is not null) return HeldWrite.Task;
            if (FailSubmittedWrite) return Task.FromResult(false);
            Setups[entity.Value] = (byte[])setup.Clone();
            return Task.FromResult(true);
        }

        public (CharacterKey Key, ulong Visit) IdentityOf(EntityId entity) => (Keys.GetValueOrDefault(entity.Value), Visit);
        public LookOverlayValue? LoadOverlay(CharacterKey character)
        {
            if (ImportUnavailable) return null;   // as LiveAppearanceHost.LoadOverlay on failure
            if (FailNextRead)
            {
                FailNextRead = false;
                throw new InvalidDataException("test read failure");
            }
            return Store.TryGetValue(character, out var v) ? v.Copy() : null;
        }

        public bool TryLoadOverlay(CharacterKey character, out LookOverlayValue? value)
        {
            ImportReads++;
            value = ImportUnavailable ? null : LoadOverlay(character);
            return !ImportUnavailable;
        }

        public void SaveOverlay(CharacterKey character, LookOverlayValue? value)
        {
            if (value is null || value.IsEmpty) Store.Remove(character);
            else Store[character] = value.Copy();
        }

        public void Draw(EntityId entity, VisualSlot slot, VisualOverride? entry) { }
        public void DrawShape(EntityId entity, BodyShape? shape) => Shapes.Add(shape);
        public void ClearShapes() { }
        public void ApplyPhysics(EntityId entity, BodyShape? shape) { }
        public void ClearPhysics() { }
        public void DrawPart(EntityId entity, VisualSlot slot, LookPartDraw draw) => PartDraws.Add((entity.Value, slot, draw));
        public void Log(LogLevel level, string text) => Logs.Add($"{level}: {text}");

        public CharacterLook GameLook(uint entity) => CharacterLook.DecodeComponent(Setups[entity]);
    }

    private const uint Tiefling = 0x7e5e7001, Plain = 0x7e5e7002, Locked = 0x7e5e7003;
    private const uint Horns = 0x7e5e7101, ModChest = 0x7e5e7102, OtherChest = 0x7e5e7103, ModFeet = 0x7e5e7104;

    private static readonly EntityId P = new(10);
    private static readonly CharacterKey Key = new(7, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-000000000001"));

    private readonly FakeLookHost _host = new();
    private readonly List<CharacterLookChangingEvent> _changing = [];
    private readonly List<IDisposable> _subs = [];
    private readonly Action<CharacterKey, LookOverlayValue?> _oldSave = ProfileLooks.SaveOverlay;
    private Action<CharacterLookChangingEvent>? _handler;

    public PresetPartsTests()
    {
        CharacterCatalog.ResetForTests();
        ModLooks.ResetForTests();
        VisualsRuntime.Reset(new VisualsRuntimeTests.MockVisualsHost());
        VisualsRuntime.TickThreadCheckOverride = () => true;
        VisualsRuntime.CallerOwnerOverride = () => 100;
        AppearanceRuntime.Reset(_host);
        ProfileLooks.SaveOverlay = (k, v) => _host.SaveOverlay(k, v);
        _subs.Add(Events.On<CharacterLookChangingEvent>(e =>
        {
            _changing.Add(e);
            _handler?.Invoke(e);
        }));
    }

    public void Dispose()
    {
        foreach (var s in _subs) s.Dispose();
        ProfileLooks.SaveOverlay = _oldSave;
        AppearanceRuntime.Reset();
        VisualsRuntime.Reset();
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
    }

    /// <summary>An offered game preset whose hairstyle and beard are in the game's lists.</summary>
    private static CharacterPresetInfo Game(int i) => CharacterCatalog.Presets
        .Where(p => !p.IsMod && p.Offered && CharacterCatalog.IsGameStyle(p.Hair) && CharacterCatalog.IsGameStyle(p.Beard)).ElementAt(i);

    /// <summary>The parts the "tiefling" preset gives: horns on the head, a chest of its own, the hands hidden.</summary>
    private static Dictionary<BodyPartSlot, LookItemRef> TieflingParts => new()
    {
        [BodyPartSlot.Head] = new(Horns), [BodyPartSlot.Chest] = new(ModChest), [BodyPartSlot.Hands] = LookItemRef.None,
    };

    private static ModPreset ModPresetOf(uint id, string block, IReadOnlyDictionary<BodyPartSlot, LookItemRef> parts,
        LookUnlock? unlock = null)
    {
        var b = Game(0);
        return new ModPreset("races", block, id, block, "Race", b.Id, b.Look with { Preset = new(id) }, parts, null, null,
            unlock ?? LookUnlock.Always);
    }

    /// <summary>Presets of a "races" mod: one with parts, one without, one with parts only mods may give.</summary>
    private static void RegisterRaces()
    {
        ModLooks.Register(ModPresetOf(Tiefling, "tiefling", TieflingParts));
        ModLooks.Register(ModPresetOf(Plain, "plain", new Dictionary<BodyPartSlot, LookItemRef>()));
        ModLooks.Register(ModPresetOf(Locked, "locked", new Dictionary<BodyPartSlot, LookItemRef> { [BodyPartSlot.Feet] = new(ModFeet) },
            LookUnlock.ModOnly));
    }

    private static byte[] Component(CharacterLook look)
    {
        var b = new byte[CharacterLook.ComponentSize];
        look.EncodeComponent(b);
        return b;
    }

    private void Spawn(CharacterLook look)
    {
        _host.Setups[P.Value] = Component(look);
        _host.PlayerList.Add(P);
        _host.Keys[P.Value] = Key;
        AppearanceRuntime.Pump(1);
    }

    private static void SameParts(IReadOnlyDictionary<BodyPartSlot, LookItemRef> want, IReadOnlyDictionary<BodyPartSlot, LookItemRef> got) =>
        Assert.Equal(want.OrderBy(kv => kv.Key).ToArray(), got.OrderBy(kv => kv.Key).ToArray());

    private static void SameParts(IReadOnlyDictionary<BodyPartSlot, LookItemRef> want, LookOverlayValue? stored)
    {
        Assert.NotNull(stored);
        var got = new Dictionary<BodyPartSlot, LookItemRef>();
        foreach (var slot in Enum.GetValues<BodyPartSlot>())
            if (stored!.TryGetPart(slot, out var item)) got[slot] = new LookItemRef(item);
        SameParts(want, got);
    }

    /// <summary>Every id the game's bytes hold is the game's own (or none): what any game draws.</summary>
    private static void Vanilla(CharacterLook bytes)
    {
        Assert.True(CharacterCatalog.IsGamePreset(bytes.Preset), $"preset {bytes.Preset}");
        Assert.True(bytes.Voice.IsNone || CharacterCatalog.IsGameVoice(bytes.Voice), $"voice {bytes.Voice}");
        Assert.True(CharacterCatalog.IsGameStyle(bytes.Hair), $"hair {bytes.Hair}");
        Assert.True(CharacterCatalog.IsGameStyle(bytes.Beard), $"beard {bytes.Beard}");
        foreach (var c in new[] { bytes.HairColor, bytes.BeardColor, bytes.Skin, bytes.EyeBrows, bytes.Eyes })
            Assert.True(c.IsNone || CharacterCatalog.IsGameColor(c), $"colour {c}");
        Assert.Empty(bytes.Parts);
        Assert.True(bytes.Shape.IsNormal);
    }

    // ---- CharacterLook.WithPreset and the catalog ----

    [Fact]
    public void A_mod_preset_gives_its_own_parts_in_place_of_old_overrides_and_later_slot_choices_win()
    {
        RegisterRaces();
        var size = BodyShape.Uniform(0.8f);
        var start = Game(1).Look.WithPart(BodyPartSlot.Feet, new LookItemRef(ModFeet)).WithPart(BodyPartSlot.Head, new LookItemRef(0x99)) with
        {
            Shape = size,
        };

        var t = start.WithPreset(new CharacterPresetRef(Tiefling));
        Assert.Equal(new CharacterPresetRef(Tiefling), t.Preset);
        SameParts(TieflingParts, t.Parts);                           // the old overrides went, the preset's came
        Assert.Null(t.Part(BodyPartSlot.Feet));                       // left out: the base preset's part draws
        Assert.Equal(LookItemRef.None, t.Part(BodyPartSlot.Hands));   // hidden by the preset
        Assert.Equal(size, t.Shape);                                  // a preset keeps the character's size
        Assert.Equal(Game(0).Hair, t.Hair);                           // and gives its own fields as before

        // per slot after the preset: a slot changed, one put back to the base's, the rest stay the preset's
        var later = t.WithPart(BodyPartSlot.Chest, new LookItemRef(OtherChest)).WithoutPart(BodyPartSlot.Head);
        Assert.Equal(new LookItemRef(OtherChest), later.Part(BodyPartSlot.Chest));
        Assert.Null(later.Part(BodyPartSlot.Head));
        Assert.Equal(LookItemRef.None, later.Part(BodyPartSlot.Hands));

        // applied again: the later choices go and the preset's own parts come back
        Assert.Equal(t, later.WithPreset(new CharacterPresetRef(Tiefling)));
        Assert.Equal(t, t.WithPreset(new CharacterPresetRef(Tiefling)));
    }

    [Fact]
    public void Game_unknown_and_partless_presets_keep_their_old_meaning()
    {
        RegisterRaces();
        var size = BodyShape.Uniform(1.25f);
        var t = (Game(1).Look with { Shape = size }).WithPreset(new CharacterPresetRef(Tiefling));

        // a game preset: its own fields, no custom parts, the size kept
        var g = t.WithPreset(Game(1).Id);
        Assert.Empty(g.Parts);
        Assert.Equal(size, g.Shape);
        Assert.Equal(Game(1).Hair, g.Hair);

        // a mod preset without parts: the overrides go too
        var plain = t.WithPreset(new CharacterPresetRef(Plain));
        Assert.Empty(plain.Parts);
        Assert.Equal(size, plain.Shape);

        // a preset nobody knows (its mod isn't loaded): only the preset changes, the custom parts go, nothing else moves
        var unknown = t.WithPreset(new CharacterPresetRef(0x0bad0bad));
        Assert.Equal(t with { Preset = new CharacterPresetRef(0x0bad0bad), Parts = new Dictionary<BodyPartSlot, LookItemRef>() }, unknown);
    }

    [Fact]
    public void The_catalog_keeps_a_presets_parts_and_its_look_has_them()
    {
        RegisterRaces();
        var info = CharacterCatalog.FindPreset("races:tiefling")!;
        SameParts(TieflingParts, info.Parts);
        SameParts(TieflingParts, info.Look.Parts);
        Assert.True(info.Look.Shape.IsNormal);
        Assert.Empty(CharacterCatalog.FindPreset("races:plain")!.Parts);
        Assert.All(CharacterCatalog.Presets.Where(p => !p.IsMod), p => Assert.Empty(p.Parts));   // the game draws its own

        // what the catalog hands out is its own: a change to the dictionary the preset came with doesn't reach it
        var parts = TieflingParts;
        ModLooks.Register(ModPresetOf(Tiefling, "tiefling", parts));
        parts[BodyPartSlot.Feet] = new LookItemRef(ModFeet);
        SameParts(TieflingParts, CharacterCatalog.FindPreset("races:tiefling")!.Parts);
    }

    // ---- Appearance: the split, the overlay, the mod going and coming back ----

    [Fact]
    public void Setting_a_preset_puts_its_parts_in_the_overlay_and_leaves_the_games_bytes_vanilla()
    {
        RegisterRaces();
        var size = BodyShape.Uniform(1.1f);
        Spawn(Game(1).Look);
        Assert.True(Appearance.Set(P, Game(1).Look with { Shape = size }));
        _host.PartDraws.Clear();

        var want = Appearance.Of(P)!.WithPreset(new CharacterPresetRef(Tiefling));
        Assert.True(Appearance.Set(P, want));

        Assert.Equal(want, Appearance.Of(P));
        var bytes = _host.GameLook(P.Value);
        Vanilla(bytes);
        Assert.Equal(Game(0).Id, bytes.Preset);                       // the preset's base
        var stored = _host.Store[Key];
        Assert.Equal(Tiefling, stored.Preset);
        SameParts(TieflingParts, stored);
        Assert.Equal(size, stored.ShapeOf());                          // the size it had
        Assert.Contains((P.Value, VisualSlot.BodyHead, LookPartDraw.Show(Horns)), _host.PartDraws);
        Assert.Contains((P.Value, VisualSlot.BodyChest, LookPartDraw.Show(ModChest)), _host.PartDraws);
        Assert.Contains((P.Value, VisualSlot.BodyHands, LookPartDraw.Hide), _host.PartDraws);

        // as saved and read back (the carried data): the same look
        var json = JsonSerializer.Serialize(stored);
        var back = JsonSerializer.Deserialize<LookOverlayValue>(json)!;
        Assert.True(back.SameAs(stored));
        Assert.Equal(want, back.Over(bytes));
    }

    [Fact]
    public void Without_the_presets_mod_the_parts_stay_in_the_save_and_draw_again_when_it_is_back()
    {
        RegisterRaces();
        Spawn(Game(1).Look);
        var want = Game(1).Look.WithPreset(new CharacterPresetRef(Tiefling));
        Assert.True(Appearance.Set(P, want));
        var stored = _host.Store[Key].Copy();

        // the mod goes (unloaded, or not installed on the next start): nothing in the save is dropped, the bytes stay drawable
        ModLooks.Forget("races");
        _host.PartDraws.Clear();
        AppearanceRuntime.Pump(1);
        Assert.True(_host.Store[Key].SameAs(stored));
        Assert.Equal(want, Appearance.Of(P));
        Vanilla(_host.GameLook(P.Value));
        Assert.DoesNotContain(_host.PartDraws, d => d.Draw == LookPartDraw.None);   // what was drawn stays drawn

        // a barber change of another field meanwhile keeps the unknown preset and its parts
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != want.Skin).Id;
        _host.Setups[P.Value] = Component(_host.GameLook(P.Value) with { Skin = skin });
        AppearanceRuntime.Pump(1);
        Assert.Equal(want with { Skin = skin }, Appearance.Of(P));

        // the mod is back (a reload): the same ids, nothing to repair
        RegisterRaces();
        AppearanceRuntime.Pump(1);
        Assert.Equal(want with { Skin = skin }, Appearance.Of(P));
        SameParts(TieflingParts, _host.Store[Key]);
    }

    [Fact]
    public void A_canceled_preset_change_writes_nothing_and_a_handler_can_change_its_parts()
    {
        RegisterRaces();
        var start = Game(1).Look.WithPart(BodyPartSlot.Feet, new LookItemRef(ModFeet)) with { Shape = BodyShape.Uniform(0.9f) };
        Spawn(Game(1).Look);
        Assert.True(Appearance.Set(P, start));
        var stored = _host.Store[Key].Copy();
        var bytes = (byte[])_host.Setups[P.Value].Clone();

        _handler = e => e.Cancel();
        Assert.False(Appearance.Set(P, start.WithPreset(new CharacterPresetRef(Tiefling))));
        Assert.True(_host.Store[Key].SameAs(stored));
        Assert.Equal(bytes, _host.Setups[P.Value]);
        Assert.Equal(start, Appearance.Of(P));

        // a handler sees the preset's parts in the change and may override one: what it decides is written
        _handler = e => e.Look = e.Look.WithPart(BodyPartSlot.Chest, new LookItemRef(OtherChest));
        Assert.True(Appearance.Set(P, start.WithPreset(new CharacterPresetRef(Tiefling))));
        Assert.Equal(new LookItemRef(Horns), _changing[^1].Look.Part(BodyPartSlot.Head));
        Assert.Equal(new LookItemRef(OtherChest), Appearance.Of(P)!.Part(BodyPartSlot.Chest));
        Assert.Equal(new LookItemRef(Horns), Appearance.Of(P)!.Part(BodyPartSlot.Head));
        Assert.Null(Appearance.Of(P)!.Part(BodyPartSlot.Feet));
        Assert.Equal(BodyShape.Uniform(0.9f), Appearance.Of(P)!.Shape);
    }

    // ---- the barber: the game's bytes are the player's pick ----

    [Fact]
    public void A_barber_pick_keeps_the_presets_parts_and_a_new_game_preset_clears_them_and_keeps_the_size()
    {
        RegisterRaces();
        var size = BodyShape.Uniform(1.2f);
        Spawn(Game(1).Look);
        Assert.True(Appearance.Set(P, (Game(1).Look with { Shape = size }).WithPreset(new CharacterPresetRef(Tiefling))));

        // another hairstyle: the preset and its parts stay
        var hair = CharacterCatalog.HairStyles.First(h => !h.IsMod && !h.Id.IsNone && h.Id != _host.GameLook(P.Value).Hair).Id;
        _host.Setups[P.Value] = Component(_host.GameLook(P.Value) with { Hair = hair });
        AppearanceRuntime.Pump(1);
        var now = Appearance.Of(P)!;
        Assert.Equal(hair, now.Hair);
        Assert.Equal(new CharacterPresetRef(Tiefling), now.Preset);
        SameParts(TieflingParts, now.Parts);
        Assert.Equal(size, now.Shape);

        // a game preset at the barber: its body, no custom parts, the size as it was
        _host.PartDraws.Clear();
        _host.Setups[P.Value] = Component(Game(2).Look);
        AppearanceRuntime.Pump(1);
        now = Appearance.Of(P)!;
        Assert.Equal(Game(2).Id, now.Preset);
        Assert.Empty(now.Parts);
        Assert.Equal(size, now.Shape);
        Assert.Contains((P.Value, VisualSlot.BodyHead, LookPartDraw.None), _host.PartDraws);
        Assert.Contains((P.Value, VisualSlot.BodyHands, LookPartDraw.None), _host.PartDraws);
    }

    [Fact]
    public void A_mod_preset_picked_in_the_games_bytes_gives_its_parts_and_the_bytes_get_its_base()
    {
        RegisterRaces();
        var size = BodyShape.Uniform(1.3f);
        Spawn(Game(1).Look);
        Assert.True(Appearance.Set(P, Game(1).Look.WithPart(BodyPartSlot.Feet, new LookItemRef(ModFeet)) with { Shape = size }));

        // a Kiln client's barber list (or an older Kiln) put the mod's preset id in the bytes
        _host.Setups[P.Value] = Component(_host.GameLook(P.Value) with { Preset = new CharacterPresetRef(Tiefling) });
        AppearanceRuntime.Pump(1);

        var now = Appearance.Of(P)!;
        Assert.Equal(new CharacterPresetRef(Tiefling), now.Preset);
        SameParts(TieflingParts, now.Parts);                         // the old feet went, the preset's parts came
        Assert.Equal(size, now.Shape);
        Vanilla(_host.GameLook(P.Value));
        Assert.Equal(Game(0).Id, _host.GameLook(P.Value).Preset);
        Assert.Equal(LookChangeSource.Barber, _changing[^1].Source);
    }

    [Fact]
    public void A_refused_barber_preset_goes_back_with_the_parts_the_character_had()
    {
        RegisterRaces();
        Spawn(Game(1).Look);
        var had = Game(1).Look.WithPreset(new CharacterPresetRef(Tiefling));
        Assert.True(Appearance.Set(P, had));
        var bytes = _host.GameLook(P.Value);

        // the "locked" preset is for mods to give: a barber pick of it is put back, its feet with it
        _host.Setups[P.Value] = Component(bytes with { Preset = new CharacterPresetRef(Locked) });
        AppearanceRuntime.Pump(1);

        Assert.Equal(had, Appearance.Of(P));
        SameParts(TieflingParts, _host.Store[Key]);
        Assert.Equal(bytes.Preset, _host.GameLook(P.Value).Preset);
        Assert.Contains(_host.Logs, l => l.Contains("put back", StringComparison.Ordinal));
    }

    // ---- joining: a mod's preset made in a Kiln client's creator ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_failed_barber_undo_does_not_persist_parts_the_player_was_refused(bool cancel)
    {
        RegisterRaces();
        Spawn(Game(0).Look);
        var previous = Game(0).Look.WithPart(BodyPartSlot.Head, new(Horns));
        Assert.True(Appearance.Set(P, previous));
        if (cancel) _handler = e => e.Cancel();
        _host.RejectWrites = true;
        _host.Setups[P.Value] = Component(previous.WithPreset(new(cancel ? Tiefling : Locked)));
        AppearanceRuntime.Pump(1);
        SameParts(previous.Parts, _host.Store[Key]);
        SameParts(previous.Parts, Appearance.Of(P)!.Parts);
    }

    [Fact]
    public void An_unavailable_carried_preset_does_not_leave_a_raw_mod_id_in_the_game_bytes()
    {
        RegisterRaces();
        var carried = new LookOverlayValue { Preset = 0xf1234567, Parts = new() { ["Feet"] = 0 } };
        _host.Store[Key] = carried;
        Spawn(Game(1).Look.WithPreset(new(Tiefling)));
        Vanilla(_host.GameLook(P.Value));
        Assert.Equal(Game(0).Id, _host.GameLook(P.Value).Preset);
        Assert.Equal(carried.Preset, Appearance.Of(P)!.Preset.Value);
        Assert.True(carried.SameAs(_host.Store[Key]));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void An_unrelated_edit_cannot_adopt_a_rejected_preset_after_a_failed_undo(bool cancel, bool submitted)
    {
        RegisterRaces();
        var game = Game(1).Look;
        Spawn(game);
        var previous = game.WithPart(BodyPartSlot.Head, new(Horns));
        Assert.True(Appearance.Set(P, previous));
        if (cancel) _handler = e => e.Cancel();
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        _host.Setups[P.Value] = Component(game with { Preset = new(cancel ? Tiefling : Locked) });
        AppearanceRuntime.Pump(1);
        AppearanceRuntime.Pump(1);
        _handler = null;
        _host.FailSubmittedWrite = _host.RejectWrites = false;
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != game.Skin).Id;
        _host.Setups[P.Value] = Component(_host.GameLook(P.Value) with { Skin = skin });
        AppearanceRuntime.Pump(1);
        Assert.Equal(0u, _host.Store[Key].Preset);
        Assert.Equal(previous with { Skin = skin }, Appearance.Of(P));
        Vanilla(_host.GameLook(P.Value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_slot_edit_before_the_import_pump_keeps_the_other_carried_slots(bool barber)
    {
        RegisterRaces();
        var game = Game(0).Look;
        Spawn(game);
        var carried = game.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head)
            .WithPart(BodyPartSlot.Feet, new(ModFeet));
        _host.Store[Key] = AppearanceRuntime.Split(carried, game).Overlay;
        AppearanceRuntime.OnImported(Key);
        if (barber)
            Assert.True(AppearanceRuntime.ApplyBarberDraft(P, new LookOverlayValue { Parts = new() { ["Chest"] = OtherChest } }, game));
        else
            Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Chest, new(OtherChest), "BodyParts.Wear"));
        AppearanceRuntime.Pump(1);
        var expected = carried.WithPart(BodyPartSlot.Chest, new(OtherChest));
        Assert.Equal(expected, Appearance.Of(P));
        Assert.Equal(expected, _host.Store[Key].Over(game));
    }

    [Fact]
    public void Canceling_first_join_discards_handler_edits_but_keeps_the_allowed_presets_parts()
    {
        RegisterRaces();
        var incoming = Game(0).Look.WithPreset(new(Tiefling));
        _handler = e =>
        {
            e.Look = e.Look.WithoutParts().WithPart(BodyPartSlot.Feet, new(ModFeet));
            e.Cancel();
        };
        Spawn(incoming);
        Assert.Equal(incoming, Appearance.Of(P));
        SameParts(TieflingParts, _host.Store[Key]);
        Vanilla(_host.GameLook(P.Value));
    }

    [Fact]
    public void An_import_subscriber_can_edit_one_part_without_overwriting_the_imported_preset()
    {
        RegisterRaces();
        var game = Game(0).Look;
        var incoming = game.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head);
        CharacterLook? received = null;
        using var edit = Events.On<CharacterImportedEvent>(e =>
        {
            received = Appearance.Of(e.Player);
            AppearanceRuntime.WearPart(e.Player, BodyPartSlot.Feet, new(ModFeet), "BodyParts.Wear");
        }, EventPriority.Highest);
        Spawn(game);
        _host.Store[Key] = AppearanceRuntime.Split(incoming, game).Overlay;
        Events.Post(new CharacterImportedEvent(Key, P, 2, ["kiln-looks"], []));
        AppearanceRuntime.Pump(1);
        Assert.Equal(incoming, received);
        Assert.Equal(incoming.WithPart(BodyPartSlot.Feet, new(ModFeet)), _host.Store[Key].Over(game));
        Assert.Equal(2, _changing.Count(e => e.Source == LookChangeSource.Join));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_slot_edit_before_the_preset_is_pumped_respects_the_pick_and_its_unlock(bool joined, bool locked)
    {
        RegisterRaces();
        var game = Game(0).Look;
        AppearanceRuntime.Pump(1);
        _host.PlayerList.Add(P);
        _host.Keys[P.Value] = Key;
        _host.Setups[P.Value] = Component(game);
        if (joined) AppearanceRuntime.Pump(1);
        _host.Setups[P.Value] = Component(game with { Preset = new(locked ? Locked : Tiefling) });
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Chest, new(OtherChest), "BodyParts.Wear"));
        AppearanceRuntime.Pump(1);
        var expected = (locked ? game : game.WithPreset(new(Tiefling))).WithPart(BodyPartSlot.Chest, new(OtherChest));
        Assert.Equal(expected, Appearance.Of(P));
        Assert.Equal(expected, _host.Store[Key].Over(_host.GameLook(P.Value)));
        Vanilla(_host.GameLook(P.Value));
    }

    [Fact]
    public void A_slot_edit_before_the_barber_pump_cannot_skip_a_barber_cancellation()
    {
        RegisterRaces();
        var game = Game(0).Look;
        Spawn(game);
        var held = game.WithPreset(new(Tiefling));
        Assert.True(Appearance.Set(P, held));
        _handler = e => { if (e.Source == LookChangeSource.Barber) e.Cancel(); };
        _host.Setups[P.Value] = Component(Game(1).Look);
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Chest, new(OtherChest), "BodyParts.Wear"));
        AppearanceRuntime.Pump(1);
        Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        Assert.Equal(held.WithPart(BodyPartSlot.Chest, new(OtherChest)), Appearance.Of(P));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_reused_player_slot_never_writes_the_previous_characters_parts_to_the_new_key(bool pumpFirst)
    {
        RegisterRaces();
        var game = Game(0).Look;
        Spawn(game);
        var first = game.WithPreset(new(Tiefling));
        Assert.True(Appearance.Set(P, first));
        var next = new CharacterKey(Key.Account, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-000000000002"));
        _host.Keys[P.Value] = next;
        _host.Store[next] = new LookOverlayValue { Parts = new() { ["Feet"] = 0 } };
        if (pumpFirst) AppearanceRuntime.Pump(1);
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Chest, new(OtherChest), "BodyParts.Wear"));
        AppearanceRuntime.Pump(1);
        var expected = game.WithPart(BodyPartSlot.Feet, LookItemRef.None).WithPart(BodyPartSlot.Chest, new(OtherChest));
        Assert.Equal(expected, _host.Store[next].Over(game));
        Assert.Equal(first, _host.Store[Key].Over(game));
        Assert.Equal(expected, Appearance.Of(P));
        Assert.Contains((P.Value, VisualSlot.BodyHead, LookPartDraw.None), _host.PartDraws);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_reused_slot_drops_the_old_draws_before_the_new_setup_or_import_can_be_read(bool missingSetup)
    {
        RegisterRaces();
        var game = Game(0).Look;
        Spawn(game);
        var original = game.WithPreset(new(Tiefling));
        Assert.True(Appearance.Set(P, original));
        var next = new CharacterKey(Key.Account, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-000000000002"));
        _host.Keys[P.Value] = next;
        if (missingSetup) _host.Setups.Remove(P.Value);
        else
        {
            _host.ImportUnavailable = true;
            AppearanceRuntime.OnImported(next);
        }
        AppearanceRuntime.Pump(1);
        Assert.Contains((P.Value, VisualSlot.BodyHead, LookPartDraw.None), _host.PartDraws);
        Assert.Null(Appearance.Of(P));
        Assert.Equal(original, _host.Store[Key].Over(game));
        _host.Setups[P.Value] = Component(game);
        _host.ImportUnavailable = false;
        Assert.Equal(game, Appearance.Of(P));
    }

    [Fact]
    public void A_late_key_cannot_carry_the_previous_visits_unidentified_draft()
    {
        RegisterRaces();
        var game = Game(0).Look;
        _host.PlayerList.Add(P);
        _host.Setups[P.Value] = Component(game);
        _host.Visit = 1;
        AppearanceRuntime.Pump(1);
        Assert.True(Appearance.Set(P, game.WithPreset(new(Tiefling))));
        _host.Visit = 2;
        _host.Keys[P.Value] = Key;
        Assert.Equal(game, Appearance.Of(P));
        Assert.False(_host.Store.ContainsKey(Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_reused_slot_with_a_late_key_cannot_read_or_replace_the_previous_players_parts(bool identical)
    {
        RegisterRaces();
        var game = Game(0).Look;
        Spawn(game);
        var original = game.WithPreset(new(Tiefling)).WithPart(BodyPartSlot.Feet, new(0xf1234567));
        Assert.True(Appearance.Set(P, original));

        _host.Keys.Remove(P.Value);
        var incoming = identical ? game : Game(1).Look;
        _host.Setups[P.Value] = Component(incoming);
        AppearanceRuntime.Pump(1);
        Assert.Equal(original, _host.Store[Key].Over(game));
        Assert.Equal(incoming, Appearance.Of(P));
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Head, LookItemRef.None, "BodyParts.Wear"));

        var next = new CharacterKey(Key.Account, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-000000000002"));
        _host.Keys[P.Value] = next;
        AppearanceRuntime.Pump(1);
        Assert.Equal(incoming.WithPart(BodyPartSlot.Head, LookItemRef.None), _host.Store[next].Over(incoming));
        Assert.Equal(original, _host.Store[Key].Over(game));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_new_barber_pick_during_a_failed_undo_still_gets_its_own_decision(bool locked)
    {
        RegisterRaces();
        var game = Game(1).Look;
        Spawn(game);
        var original = game.WithPart(BodyPartSlot.Head, new(0xf1234567));
        Assert.True(Appearance.Set(P, original));
        _host.FailSubmittedWrite = true;
        _handler = e => e.Cancel();
        _host.Setups[P.Value] = Component(game with { Preset = new(Plain) });
        AppearanceRuntime.Pump(1);

        // The previous write has failed, and the component already has another selection.
        _host.FailSubmittedWrite = false;
        _handler = null;
        _host.Setups[P.Value] = Component(game with { Preset = new(locked ? Locked : Tiefling) });
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Feet, LookItemRef.None, "BodyParts.Wear"));
        var accepted = locked ? original : game with { Preset = new(Tiefling), Parts = TieflingParts };
        var expected = accepted.WithPart(BodyPartSlot.Feet, LookItemRef.None);
        Assert.Equal(expected, _host.Store[Key].Over(_host.GameLook(P.Value)));
        Assert.Equal(expected, Appearance.Of(P));
        Assert.Equal(2, _changing.Count(e => e.Source == LookChangeSource.Barber));
        Vanilla(_host.GameLook(P.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_barber_event_edit_restoring_the_previous_preset_survives_a_failed_write(bool submitted)
    {
        RegisterRaces();
        var game = Game(1).Look;
        Spawn(game);
        var previous = game.WithPart(BodyPartSlot.Feet, new(ModFeet));
        Assert.True(Appearance.Set(P, previous));
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        _handler = e => { if (e.Source == LookChangeSource.Barber) e.Look = e.Old!; };
        _host.Setups[P.Value] = Component(game with { Preset = new(Tiefling) });
        AppearanceRuntime.Pump(1);
        _host.RejectWrites = _host.FailSubmittedWrite = false;
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Head, new(Horns), "BodyParts.Wear"));
        Assert.Equal(0u, _host.Store[Key].Preset);
        Assert.Equal(previous.WithPart(BodyPartSlot.Head, new(Horns)), Appearance.Of(P));
        Vanilla(_host.GameLook(P.Value));
    }

    [Fact]
    public void A_game_look_read_before_the_pump_never_exposes_another_characters_pending_preset()
    {
        RegisterRaces();
        var first = Game(1).Look;
        Spawn(first);
        _host.HeldWrite = new();
        Assert.True(Appearance.Set(P, first.WithPreset(new(Tiefling))));
        Assert.Equal(Game(0).Id, Appearance.GameLook(P)!.Preset);
        _host.Keys[P.Value] = new CharacterKey(Key.Account, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-000000000002"));
        var next = Game(2).Look;
        _host.Setups[P.Value] = Component(next);
        Assert.Equal(next, Appearance.GameLook(P));
        _host.HeldWrite.SetResult(false);
        Assert.Equal(next, Appearance.Of(P));
    }

    [Fact]
    public void An_unreadable_import_is_neither_an_empty_layer_nor_a_reason_to_reparse_every_tick()
    {
        RegisterRaces();
        var game = Game(0).Look;
        Spawn(game);
        var incoming = game.WithPreset(new(Tiefling));
        _host.Store[Key] = AppearanceRuntime.Split(incoming, game).Overlay;
        _host.ImportUnavailable = true;
        var reads = _host.ImportReads;
        AppearanceRuntime.OnImported(Key);
        AppearanceRuntime.Pump(1);
        AppearanceRuntime.Pump(1);
        Assert.Equal(reads + 1, _host.ImportReads);
        Assert.False(AppearanceRuntime.WearPart(P, BodyPartSlot.Feet, new(ModFeet), "BodyParts.Wear"));
        Assert.Equal(incoming, _host.Store[Key].Over(game));
        Assert.Equal(game, Appearance.GameLook(P));
        _host.ImportUnavailable = false;
        Assert.Equal(incoming, Appearance.Of(P));

        _host.Store.Remove(Key);
        AppearanceRuntime.OnImported(Key);
        AppearanceRuntime.Pump(1);
        Assert.Equal(game, Appearance.Of(P));
    }

    [Fact]
    public void An_import_that_could_not_be_read_is_retried_before_a_slot_edit()
    {
        RegisterRaces();
        var game = Game(0).Look;
        Spawn(game);
        var imported = game.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Chest)
            .WithPart(BodyPartSlot.Feet, new(0xf1234567));
        _host.Store[Key] = AppearanceRuntime.Split(imported, game).Overlay;
        _host.FailNextRead = true;
        AppearanceRuntime.OnImported(Key);
        AppearanceRuntime.Pump(1);
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Chest, new(OtherChest), "BodyParts.Wear"));
        var expected = imported.WithPart(BodyPartSlot.Chest, new(OtherChest));
        Assert.Equal(expected, _host.Store[Key].Over(game));
        Assert.Equal(expected, Appearance.Of(P));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void A_later_slot_edit_keeps_an_allowed_raw_presets_parts_after_immediate_split_failure(bool joined, bool editChest)
    {
        RegisterRaces();
        var game = Game(1).Look;
        if (joined) Spawn(game);
        _host.RejectWrites = true;
        if (editChest) _handler = e => e.Look = e.Look.WithPart(BodyPartSlot.Chest, new(OtherChest));
        var raw = game with { Preset = new(Tiefling) };
        if (joined)
        {
            _host.Setups[P.Value] = Component(raw);
            AppearanceRuntime.Pump(1);
        }
        else Spawn(raw);
        Assert.Equal(raw, Appearance.GameLook(P));
        _host.RejectWrites = false;
        _handler = null;
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Feet, new(ModFeet), "BodyParts.Wear"));
        var expected = (raw with { Parts = TieflingParts }).WithPart(BodyPartSlot.Feet, new(ModFeet));
        if (editChest) expected = expected.WithPart(BodyPartSlot.Chest, new(OtherChest));
        Assert.Equal(expected, _host.Store[Key].Over(_host.GameLook(P.Value)));
        Assert.Equal(expected, Appearance.Of(P));
        Vanilla(_host.GameLook(P.Value));
    }

    [Fact]
    public void Restoring_the_old_look_in_a_barber_handler_keeps_its_parts_if_the_game_preset_write_is_refused()
    {
        RegisterRaces();
        var original = Game(0).Look.WithPreset(new(Tiefling));
        Spawn(Game(0).Look);
        Assert.True(Appearance.Set(P, original));
        _handler = e => { if (e.Source == LookChangeSource.Barber) e.Look = e.Old!; };
        _host.RejectWrites = true;
        _host.Setups[P.Value] = Component(Game(1).Look);
        AppearanceRuntime.Pump(1);
        SameParts(original.Parts, _host.Store.GetValueOrDefault(Key));
        Assert.Equal(Tiefling, Appearance.Of(P)!.Preset.Value);
    }

    [Fact]
    public void Canceling_a_join_edit_does_not_reinstate_a_refused_preset()
    {
        RegisterRaces();
        _handler = e => e.Cancel();
        Spawn(Game(1).Look.WithPreset(new(Locked)));
        Assert.Equal(Game(0).Id, Appearance.Of(P)!.Preset);
        Assert.Empty(Appearance.Of(P)!.Parts);
        Vanilla(_host.GameLook(P.Value));
    }

    [Fact]
    public void Access_before_the_first_tick_of_a_world_uses_that_world_and_its_layer()
    {
        RegisterRaces();
        _host.ServerSession = 1;
        var game = Game(0).Look;
        _host.Setups[P.Value] = Component(game);
        _host.PlayerList.Add(P);
        var desired = game.WithPreset(new(Tiefling));
        Assert.True(Appearance.Set(P, desired));
        _host.Keys[P.Value] = Key;
        AppearanceRuntime.Pump(1);
        Assert.Equal(desired, _host.Store[Key].Over(game));
        _host.ServerSession = 2;
        _host.Store.Clear();
        Assert.Equal(game, Appearance.Of(P));
        AppearanceRuntime.Pump(2);
        Assert.Empty(_host.Store);
    }

    [Fact]
    public void An_unlock_predicate_reading_the_player_does_not_reenter_the_barber()
    {
        var game = Game(0).Look;
        var calls = 0;
        var unlock = LookUnlock.When(p => ++calls == 1 && Appearance.Of(p) is not null);
        ModLooks.Register(ModPresetOf(Tiefling, "tiefling", TieflingParts, unlock));
        Spawn(game);
        _host.Setups[P.Value] = Component(game with { Preset = new(Tiefling) });
        Assert.Equal(game.WithPreset(new(Tiefling)), Appearance.Of(P));
        Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void A_player_given_a_preset_before_the_first_appearance_tick_keeps_it_when_the_key_arrives()
    {
        RegisterRaces();
        AppearanceRuntime.Pump(1);
        _host.PlayerList.Add(P);
        var game = Game(1).Look;
        _host.Setups[P.Value] = Component(game);
        var desired = game.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head);
        Assert.True(Appearance.Set(P, desired));
        AppearanceRuntime.Pump(1);
        _host.Keys[P.Value] = Key;
        AppearanceRuntime.Pump(1);
        Assert.Equal(desired, Appearance.Of(P));
        Assert.Equal(desired, _host.Store[Key].Over(_host.GameLook(P.Value)));
        _host.PlayerList.Clear();
        AppearanceRuntime.Pump(1);
        _host.Store.Remove(Key);
        _host.PlayerList.Add(P);
        AppearanceRuntime.Pump(1);
        Assert.Empty(Appearance.Of(P)!.Parts);
    }

    [Fact]
    public void A_join_handler_slot_edit_survives_a_late_character_key()
    {
        RegisterRaces();
        _handler = e => e.Look = e.Look.WithPart(BodyPartSlot.Feet, LookItemRef.None);
        _host.Setups[P.Value] = Component(Game(1).Look);
        _host.PlayerList.Add(P);
        AppearanceRuntime.Pump(1);
        _handler = null;
        _host.Keys[P.Value] = Key;
        AppearanceRuntime.Pump(1);
        Assert.Equal(LookItemRef.None, Appearance.Of(P)!.Part(BodyPartSlot.Feet));
        Assert.Equal(0u, _host.Store[Key].Parts!["Feet"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_failed_join_repair_cannot_turn_a_later_slot_edit_into_a_locked_preset_grant(bool submitted)
    {
        RegisterRaces();
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        Spawn(Game(1).Look.WithPreset(new(Locked)));
        AppearanceRuntime.Pump(1);
        Assert.Equal(Locked, Appearance.GameLook(P)!.Preset.Value);
        Assert.Equal(Game(0).Id, Appearance.Of(P)!.Preset);
        _host.FailSubmittedWrite = _host.RejectWrites = false;
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Head, new(Horns), "BodyParts.Wear"));
        Vanilla(_host.GameLook(P.Value));
        Assert.Equal(0u, _host.Store[Key].Preset);
        Assert.Equal(Horns, Assert.Single(_host.Store[Key].Parts!).Value);
    }

    [Fact]
    public void A_key_found_after_splitting_the_join_still_saves_the_preset_and_its_parts()
    {
        RegisterRaces();
        _host.Setups[P.Value] = Component(Game(1).Look.WithPreset(new(Tiefling)));
        _host.PlayerList.Add(P);
        AppearanceRuntime.Pump(1);
        Vanilla(_host.GameLook(P.Value));
        SameParts(TieflingParts, Appearance.Of(P)!.Parts);

        _host.Keys[P.Value] = Key;
        AppearanceRuntime.Pump(1);
        SameParts(TieflingParts, Appearance.Of(P)!.Parts);
        SameParts(TieflingParts, _host.Store[Key]);
        Assert.Equal(Tiefling, _host.Store[Key].Preset);
    }

    [Fact]
    public void A_late_join_layer_and_concurrent_barber_edit_keep_the_carried_parts()
    {
        RegisterRaces();
        var original = Game(0).Look;
        Spawn(original);
        var carried = original.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head)
            .WithPart(BodyPartSlot.Feet, new(0xf1234567));
        _host.Store[Key] = AppearanceRuntime.Split(carried, original).Overlay;
        AppearanceRuntime.OnImported(Key);
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id;
        _host.Setups[P.Value] = Component(original with { Skin = skin });
        AppearanceRuntime.Pump(1);
        Assert.Equal(carried with { Skin = skin }, Appearance.Of(P));
        SameParts(carried.Parts, _host.Store[Key]);
    }

    [Fact]
    public void An_existing_layer_with_an_explicit_empty_part_list_does_not_regain_preset_parts_on_join()
    {
        RegisterRaces();
        _host.Store[Key] = JsonSerializer.Deserialize<LookOverlayValue>($"{{\"Preset\":{Tiefling}}}")!;
        Spawn(Game(0).Look);
        Assert.Empty(Appearance.Of(P)!.Parts);
        Assert.Equal(Tiefling, Appearance.Of(P)!.Preset.Value);
    }

    [Fact]
    public void A_character_made_with_a_mod_preset_joins_with_its_parts_unless_its_layer_has_its_own()
    {
        RegisterRaces();

        // the creator put the mod's preset in the bytes; the layer has nothing yet: the preset's parts, the bytes its base
        Spawn(Game(1).Look.WithPreset(new CharacterPresetRef(Tiefling)).WithoutParts());
        var now = Appearance.Of(P)!;
        Assert.Equal(new CharacterPresetRef(Tiefling), now.Preset);
        SameParts(TieflingParts, now.Parts);
        SameParts(TieflingParts, _host.Store[Key]);
        Vanilla(_host.GameLook(P.Value));
        Assert.Equal(LookChangeSource.Join, _changing[^1].Source);
        Assert.Contains((P.Value, VisualSlot.BodyHead, LookPartDraw.Show(Horns)), _host.PartDraws);
    }

    [Fact]
    public void A_joining_layer_with_parts_or_a_refused_preset_gets_no_preset_parts()
    {
        RegisterRaces();
        _host.Store[Key] = new LookOverlayValue { Parts = new(StringComparer.OrdinalIgnoreCase) { ["Feet"] = ModFeet } };
        Spawn(Game(1).Look.WithPreset(new CharacterPresetRef(Tiefling)).WithoutParts());
        SameParts(new Dictionary<BodyPartSlot, LookItemRef> { [BodyPartSlot.Feet] = new(ModFeet) }, Appearance.Of(P)!.Parts);
        SameParts(new Dictionary<BodyPartSlot, LookItemRef> { [BodyPartSlot.Feet] = new(ModFeet) }, _host.Store[Key]);
    }

    [Fact]
    public void A_joining_character_whose_preset_is_refused_gets_the_base_without_its_parts()
    {
        RegisterRaces();
        Spawn(Game(1).Look.WithPreset(new CharacterPresetRef(Locked)).WithoutParts());   // "locked" is for mods to give
        var now = Appearance.Of(P)!;
        Assert.Equal(Game(0).Id, now.Preset);
        Assert.Empty(now.Parts);
        Vanilla(_host.GameLook(P.Value));
    }

    // ---- server character profiles ----

    [Fact]
    public void A_saved_profile_keeps_explicit_overrides_across_removal_partial_edit_and_rejoin()
    {
        RegisterRaces();
        var profile = new ProfileLooks();
        var names = new AppearanceNames(Preset: "races:tiefling", Parts: new Dictionary<string, string> { ["head"] = "none" });
        var bytes = profile.Apply(Key, names, Game(1).Look.Encode(), out var commit);
        commit!();
        var layer = JsonSerializer.Serialize(_host.Store[Key]);
        var held = ProfileLooks.Resolve(names, null);
        ModLooks.Forget("races");
        _host.Store[Key] = JsonSerializer.Deserialize<LookOverlayValue>(layer)!;
        bytes = profile.Apply(Key, new AppearanceNames(Parts: new Dictionary<string, string> { ["feet"] = "none" }), bytes, out commit);
        commit!();
        var game = CharacterLook.Decode(bytes);
        Vanilla(game);
        Spawn(game);
        var expected = held.WithPart(BodyPartSlot.Feet, LookItemRef.None);
        Assert.Equal(expected, Appearance.Of(P));
        RegisterRaces();
        AppearanceRuntime.Pump(2);
        Assert.Equal(expected, Appearance.Of(P));
        Assert.Equal(expected, _host.Store[Key].Over(game));
    }

    [Theory]
    [InlineData("Head")]
    [InlineData("0")]
    [InlineData("neck, chest")]
    public void Profiles_reject_duplicate_or_malformed_slot_names_before_any_write(string second)
    {
        RegisterRaces();
        var names = new AppearanceNames(Preset: "races:tiefling", Parts: new Dictionary<string, string>
        {
            ["head"] = "none", [second] = "VC_Body_Head_01_old",
        });
        Assert.Throws<InvalidDataException>(() => new ProfileLooks().Validate(names));
        Assert.Throws<InvalidDataException>(() => new ProfileLooks().Apply(Key, names, Game(0).Look.Encode(), out _));
        Assert.Empty(_host.Store);
    }

    [Fact]
    public void A_catalog_lookup_by_block_key_prefers_the_actual_preset_over_another_display_name()
    {
        ModLooks.Register(ModPresetOf(0x7e5e7088, "other", TieflingParts) with { Name = "races:plain" });
        RegisterRaces();
        var picked = CharacterCatalog.FindPreset("Races:Plain")!;
        Assert.Equal(Plain, picked.Id.Value);
        Assert.Empty(picked.Look.Parts);
    }

    [Fact]
    public void A_qualified_profile_key_cannot_be_claimed_by_another_mods_display_name()
    {
        ModLooks.Register(ModPresetOf(0x7e5e7088, "other", TieflingParts) with { Name = "races:plain" });
        CharacterCatalog.RegisterPart(new(Horns), BodyPartSlot.Head, "races:other", "missing:horns", "races");
        RegisterRaces();
        var profile = new AppearanceNames(Preset: "races:plain");
        Assert.Equal(Plain, ProfileLooks.Resolve(profile, null).Preset.Value);
        Assert.Throws<InvalidDataException>(() => ProfileLooks.Resolve(profile with
        {
            Parts = new Dictionary<string, string> { ["head"] = "missing:horns" },
        }, null));
        ModLooks.Register(ModPresetOf(0x7e5e7089, "other2", TieflingParts) with { Name = "gone:default" });
        Assert.Throws<InvalidDataException>(() => ProfileLooks.Resolve(new AppearanceNames(Preset: "gone:default"), null));
    }

    [Fact]
    public void A_profile_preset_gives_its_parts_then_its_named_parts_win_and_later_edits_keep_them()
    {
        RegisterRaces();
        var size = BodyShape.Uniform(0.85f);
        _host.Store[Key] = new LookOverlayValue
        {
            Parts = new(StringComparer.OrdinalIgnoreCase) { ["Feet"] = ModFeet },
            Shape = LookShapeValue.From(size),
        };
        var start = Game(1).Look;

        // the preset first (its parts in place of the feet), then the named slot over it; the stored size stays
        var bytes = CharacterLook.Decode(new ProfileLooks().Apply(Key, new AppearanceNames(Preset: "races:tiefling",
            Parts: new Dictionary<string, string> { ["chest"] = "none" }), start.Encode(), out var overlay));
        Vanilla(bytes);
        Assert.Equal(Game(0).Id, bytes.Preset);
        overlay!();
        var want = new Dictionary<BodyPartSlot, LookItemRef>(TieflingParts) { [BodyPartSlot.Chest] = LookItemRef.None };
        SameParts(want, _host.Store[Key]);
        Assert.Equal(Tiefling, _host.Store[Key].Preset);
        Assert.Equal(size, _host.Store[Key].ShapeOf());

        // a field without a preset: the parts and the size stay
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != bytes.Skin);
        new ProfileLooks().Apply(Key, new AppearanceNames(Skin: skin.DisplayName), bytes.Encode(), out overlay);
        overlay!();
        SameParts(want, _host.Store[Key]);
        Assert.Equal(size, _host.Store[Key].ShapeOf());

        // one slot alone: only that slot changes
        new ProfileLooks().Apply(Key, new AppearanceNames(Parts: new Dictionary<string, string> { ["head"] = "none" }), bytes.Encode(), out overlay);
        overlay!();
        SameParts(new Dictionary<BodyPartSlot, LookItemRef>(want) { [BodyPartSlot.Head] = LookItemRef.None }, _host.Store[Key]);

        // the profile resolves the same look the catalog's preset gives
        Assert.Equal(start.WithPreset(new CharacterPresetRef(Tiefling)).WithPart(BodyPartSlot.Chest, LookItemRef.None),
            ProfileLooks.Resolve(new AppearanceNames(Preset: "races:tiefling", Parts: new Dictionary<string, string> { ["chest"] = "none" }),
                start.Encode()));

        // a game preset: no custom parts, the size still kept
        new ProfileLooks().Apply(Key, new AppearanceNames(Preset: Game(2).DisplayName), bytes.Encode(), out overlay);
        overlay!();
        Assert.Null(_host.Store[Key].Parts);
        Assert.Equal(0u, _host.Store[Key].Preset);
        Assert.Equal(size, _host.Store[Key].ShapeOf());
    }

    [Fact]
    public void A_profile_partial_edit_aborts_if_the_previous_parts_cannot_be_read()
    {
        RegisterRaces();
        var game = Game(0).Look;
        var saved = game.WithPreset(new(Tiefling));
        _host.Store[Key] = AppearanceRuntime.Split(saved, game).Overlay;
        var names = new AppearanceNames(Parts: new Dictionary<string, string> { ["feet"] = "none" });
        new ProfileLooks().Apply(Key, names, game.Encode(), out var commit);
        _host.ImportUnavailable = true;
        Assert.Throws<InvalidDataException>(commit!);
        Assert.Equal(saved, _host.Store[Key].Over(game));
        _host.ImportUnavailable = false;
        commit!();
        Assert.Equal(saved.WithPart(BodyPartSlot.Feet, LookItemRef.None), _host.Store[Key].Over(game));
    }

    [Fact]
    public void A_profiles_body_shape_is_not_saved_over_a_look_that_cannot_be_read_right_now()
    {
        RegisterRaces();
        var game = Game(0).Look;
        var saved = game.WithPreset(new(Tiefling));
        _host.Store[Key] = AppearanceRuntime.Split(saved, game).Overlay;
        _host.ImportUnavailable = true;
        Assert.Throws<InvalidDataException>(() => AppearanceRuntime.SaveCarriedShape(Key, new BodyShape { Height = 1.2f }));
        Assert.Equal(saved, _host.Store[Key].Over(game));
        _host.ImportUnavailable = false;
        AppearanceRuntime.SaveCarriedShape(Key, new BodyShape { Height = 1.2f });
        Assert.Equal(1.2f, _host.Store[Key].Shape!.Height);
        Assert.Equal(saved with { Shape = new BodyShape { Height = 1.2f } }, _host.Store[Key].Over(game));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Editing_a_slot_keeps_unrecognized_carried_data_without_drawing_it(bool profile)
    {
        const string json = """{"Preset":8877,"Parts":{"Head":12345,"Hands":0,"FutureSlot":9876},"Future":{"value":42}}""";
        _host.Store[Key] = JsonSerializer.Deserialize<LookOverlayValue>(json)!;
        var game = Game(0).Look;
        if (profile)
        {
            var names = new AppearanceNames(Parts: new Dictionary<string, string> { ["feet"] = "none" });
            new ProfileLooks().Apply(Key, names, game.Encode(), out var commit);
            commit!();
        }
        else
        {
            Spawn(game);
            Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Feet, LookItemRef.None, "BodyParts.Wear"));
            Assert.Equal(3, Appearance.Of(P)!.Parts.Count);
        }
        var result = JsonSerializer.SerializeToElement(_host.Store[Key]);
        Assert.Equal(8877u, result.GetProperty("Preset").GetUInt32());
        Assert.Equal(0u, result.GetProperty("Parts").GetProperty("Feet").GetUInt32());
        Assert.Equal(9876u, result.GetProperty("Parts").GetProperty("FutureSlot").GetUInt32());
        Assert.Equal(42, result.GetProperty("Future").GetProperty("value").GetInt32());
    }

    [Fact]
    public void Seeing_a_different_creator_preset_then_returning_to_the_base_does_not_restore_stale_parts()
    {
        RegisterRaces();
        var game = Game(0).Look;
        var editor = new CharacterEditorTests.FakeEditorHost();
        CharacterEditorRuntime.ResetForTests(editor);
        try
        {
            editor.EnqueueOpened(CharacterEditorNative.ModeCreator, Key.Id, "Aldric", game);
            CharacterEditorRuntime.Pump();
            editor.DraftSetup[1] = 0xab;
            CharacterEditor.SetDraft(game.WithPreset(new(Tiefling)));
            Assert.Equal(0xab, editor.DraftSetup[1]);
            SameParts(TieflingParts, CharacterEditor.CurrentLook!.Parts);
            editor.DraftSetup = Component(Game(1).Look);
            Assert.Empty(CharacterEditor.CurrentLook!.Parts);
            editor.DraftSetup = Component(game);
            editor.EnqueueClosed(CharacterEditorNative.ModeCreator, true, Key.Id, "Aldric");
            CharacterEditorRuntime.Pump();
            Assert.Empty(editor.SavedOverlays);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_unowned_write_cannot_supply_a_new_players_setup_before_the_first_pump(bool overlay)
    {
        RegisterRaces();
        AppearanceRuntime.Pump(1);
        var game = Game(1).Look;
        _host.Setups[P.Value] = Component(game);
        _host.HeldWrite = new();
        Assert.True(Appearance.Set(P, overlay ? game.WithPreset(new(Tiefling)) : Game(0).Look));
        _host.Visit = 2;
        _host.Keys[P.Value] = Key;
        _host.PlayerList.Add(P);
        Assert.Equal(game, Appearance.GameLook(P));
        Assert.Equal(game, Appearance.Of(P));
        Assert.False(_host.Store.ContainsKey(Key));
        _host.HeldWrite.SetResult(false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_failed_first_carried_read_cannot_turn_a_partial_edit_into_a_replacement(bool lateKey)
    {
        RegisterRaces();
        var game = Game(0).Look;
        var saved = game.WithPreset(new(Tiefling)).WithPart(BodyPartSlot.Feet, new(0xf1234567));
        _host.Store[Key] = AppearanceRuntime.Split(saved, game).Overlay;
        _host.Setups[P.Value] = Component(game);
        _host.PlayerList.Add(P);
        if (lateKey) AppearanceRuntime.Pump(1);
        _host.Keys[P.Value] = Key;
        _host.ImportUnavailable = true;
        AppearanceRuntime.Pump(1);
        AppearanceRuntime.Pump(1);
        var edited = AppearanceRuntime.WearPart(P, BodyPartSlot.Chest, new(OtherChest), "BodyParts.Wear");
        Assert.Equal(saved, _host.Store[Key].Over(game));
        Assert.False(edited);
        Assert.Null(Appearance.Of(P));
        _host.ImportUnavailable = false;
        Assert.Equal(saved, Appearance.Of(P));
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Chest, new(OtherChest), "BodyParts.Wear"));
        Assert.Equal(saved.WithPart(BodyPartSlot.Chest, new(OtherChest)), _host.Store[Key].Over(game));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_join_handler_replacing_an_incoming_preset_cannot_save_the_rejected_id_on_a_later_edit(bool submitted)
    {
        RegisterRaces();
        var game = Game(0).Look;
        _handler = e => e.Look = game;
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        Spawn(game with { Preset = new(Tiefling) });
        _handler = null;
        _host.RejectWrites = _host.FailSubmittedWrite = false;
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Feet, new(ModFeet), "BodyParts.Wear"));
        Assert.Equal(0u, _host.Store[Key].Preset);
        Assert.Equal(game.WithPart(BodyPartSlot.Feet, new(ModFeet)), Appearance.Of(P));
        Vanilla(_host.GameLook(P.Value));
    }

    [Fact]
    public void Losing_setup_for_a_step_during_a_failed_normalization_does_not_apply_the_preset_again()
    {
        RegisterRaces();
        var game = Game(0).Look;
        Spawn(game);
        _host.FailSubmittedWrite = true;
        _handler = e => e.Look = e.Look.WithoutPart(BodyPartSlot.Head);
        var raw = game with { Preset = new(Tiefling) };
        _host.Setups[P.Value] = Component(raw);
        AppearanceRuntime.Pump(1);
        _handler = null;
        _host.FailSubmittedWrite = false;
        _host.Setups.Remove(P.Value);
        AppearanceRuntime.Pump(1);
        _host.Setups[P.Value] = Component(raw);
        AppearanceRuntime.Pump(1);
        var expected = game.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head);
        Assert.Equal(expected, Appearance.Of(P));
        Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        SameParts(expected.Parts, _host.Store[Key]);
    }

    [Fact]
    public void A_departing_players_unowned_setup_cannot_become_the_next_visits_carried_preset()
    {
        RegisterRaces();
        var game = Game(0).Look;
        _host.Visit = 1;
        Spawn(game);
        _host.PlayerList.Clear();
        _host.Keys.Clear();
        _host.Visit = 0;
        _host.Setups[P.Value] = Component(game with { Preset = new(Tiefling) });
        _ = Appearance.Of(P);
        _host.Setups[P.Value] = Component(game);
        _host.PlayerList.Add(P);
        _host.Visit = 2;
        var next = new CharacterKey(Key.Account, Guid.NewGuid());
        _host.Keys[P.Value] = next;
        AppearanceRuntime.Pump(1);
        Assert.False(_host.Store.ContainsKey(next));
        Assert.Equal(game, Appearance.Of(P));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_hosted_finish_waits_for_an_unreadable_import_before_deciding_the_complete_pick(bool cancel)
    {
        RegisterRaces();
        var game = Game(1).Look;
        Spawn(game);
        var incoming = game.WithPart(BodyPartSlot.Feet, new(0xf1234567));
        var pick = game.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head);
        var editor = new CharacterEditorTests.FakeEditorHost
        {
            IsHosting = true, ClientWorldSession = 1, LocalPlayer = P, LocalCharacter = Key, ApplyOnHost = true,
        };
        CharacterEditorRuntime.ResetForTests(editor);
        try
        {
            _handler = e =>
            {
                if (cancel && e.Source == LookChangeSource.Barber && e.Look.Preset.Value == Tiefling) e.Cancel();
            };
            editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", game);
            CharacterEditorRuntime.Pump();
            CharacterEditor.SetDraft(pick);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            _host.Store[Key] = AppearanceRuntime.Split(incoming, game).Overlay;
            _host.ImportUnavailable = true;
            AppearanceRuntime.OnImported(Key);
            AppearanceRuntime.Pump(1);
            CharacterEditorRuntime.OnServiceTick(default);
            AppearanceRuntime.Pump(1);
            Assert.Equal(incoming, _host.Store[Key].Over(game));
            Assert.DoesNotContain(_changing, e => e.Source == LookChangeSource.Barber);
            _host.ImportUnavailable = false;
            Assert.Equal(cancel ? incoming : pick, Appearance.Of(P));
            Assert.Equal(cancel ? incoming : pick, _host.Store[Key].Over(_host.GameLook(P.Value)));
            var decision = Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
            Assert.Equal(incoming, decision.Old);
            Assert.Equal(pick, decision.Look);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_discarded_hosted_preset_cannot_return_as_a_late_vanilla_change(bool cancel)
    {
        RegisterRaces();
        var game = Game(1).Look;
        Spawn(game);
        var previous = game.WithPart(BodyPartSlot.Feet, new(0xf1234567));
        Assert.True(Appearance.Set(P, previous));
        var (final, draft) = AppearanceRuntime.Split(game.WithPreset(new(Tiefling)), game);
        _handler = e =>
        {
            if (e.Source != LookChangeSource.Barber || e.Look.Preset.Value != Tiefling) return;
            if (cancel) e.Cancel();
            else e.Look = e.Old!;
        };
        AppearanceRuntime.ApplyBarberDraft(P, draft, final);
        Assert.Equal(previous, Appearance.Of(P));
        _host.Setups[P.Value] = Component(final);
        AppearanceRuntime.Pump(1);
        Assert.Equal(previous, Appearance.Of(P));
        Assert.Equal(previous, _host.Store[Key].Over(_host.GameLook(P.Value)));
        Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);

        // A later independent pick is still a new change.
        _host.Setups[P.Value] = Component(final);
        AppearanceRuntime.Pump(1);
        Assert.Equal(final, Appearance.Of(P));
        Assert.False(_host.Store.ContainsKey(Key));
    }

    [Fact]
    public void A_new_barber_opening_can_pick_the_base_of_a_discarded_draft()
    {
        RegisterRaces();
        var game = Game(1).Look;
        Spawn(game);
        var (final, draft) = AppearanceRuntime.Split(game.WithPreset(new(Tiefling)), game);
        _handler = e => e.Cancel();
        Assert.False(AppearanceRuntime.ApplyBarberDraft(P, draft, final));
        _handler = null;
        var editor = new CharacterEditorTests.FakeEditorHost { IsHosting = true, LocalPlayer = P, LocalCharacter = Key };
        CharacterEditorRuntime.ResetForTests(editor);
        try
        {
            editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", game);
            CharacterEditorRuntime.Pump();
            _host.Setups[P.Value] = Component(final);
            Assert.Equal(final, Appearance.Of(P));
            Assert.Equal(2, _changing.Count(e => e.Source == LookChangeSource.Barber));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Fact]
    public void A_later_vanilla_barber_finish_supersedes_a_draft_waiting_for_the_carried_layer()
    {
        RegisterRaces();
        var game = Game(1).Look;
        Spawn(game);
        var editor = new CharacterEditorTests.FakeEditorHost
        {
            IsHosting = true, ClientWorldSession = 1, LocalPlayer = P, LocalCharacter = Key, ApplyOnHost = true,
        };
        CharacterEditorRuntime.ResetForTests(editor);
        try
        {
            editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", game);
            CharacterEditorRuntime.Pump();
            CharacterEditor.SetDraft(game.WithPreset(new(Tiefling)));
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            _host.ImportUnavailable = true;
            AppearanceRuntime.OnImported(Key);
            AppearanceRuntime.Pump(1);
            var latest = Game(2).Look;
            editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", Game(0).Look);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "", latest);
            _host.Setups[P.Value] = Component(latest);
            CharacterEditorRuntime.OnServiceTick(default);
            _host.ImportUnavailable = false;
            Assert.Equal(latest, Appearance.Of(P));
            Assert.False(_host.Store.ContainsKey(Key));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Fact]
    public void A_separate_refused_style_does_not_strip_an_accepted_presets_parts_when_its_base_write_fails()
    {
        RegisterRaces();
        var game = Game(0).Look;
        const uint style = 0x7e5e7901;
        const uint heldStyle = 0x7e5e7902;
        ModLooks.Register(new ModStyle("races", "locked-hair", style, LookItemKind.Hair, game.Hair.Value, [], null, LookUnlock.ModOnly));
        _host.Store[Key] = new LookOverlayValue { Hair = heldStyle };
        Spawn(game);
        _host.RejectWrites = true;
        _host.Setups[P.Value] = Component(game with { Preset = new(Tiefling), Hair = new(style) });
        AppearanceRuntime.Pump(1);
        _host.RejectWrites = false;
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Feet, new(ModFeet), "BodyParts.Wear"));
        Assert.Equal(heldStyle, _host.Store[Key].Hair);
        var expected = TieflingParts;
        expected[BodyPartSlot.Feet] = new(ModFeet);
        SameParts(expected, _host.Store[Key]);
        Vanilla(_host.GameLook(P.Value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_new_import_can_resume_a_deferred_barber_draft_but_a_reused_slot_cannot(bool rejoined)
    {
        RegisterRaces();
        var game = Game(0).Look;
        _host.Visit = 1;
        Spawn(game);
        var editor = new CharacterEditorTests.FakeEditorHost
        {
            IsHosting = true, ClientWorldSession = 1, LocalPlayer = P, LocalCharacter = Key, Visit = 1, ApplyOnHost = true,
        };
        CharacterEditorRuntime.ResetForTests(editor);
        try
        {
            editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", game);
            CharacterEditorRuntime.Pump();
            CharacterEditor.SetDraft(game.WithPreset(new(Tiefling)));
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            var reads = _host.ImportReads;
            _host.ImportUnavailable = true;
            AppearanceRuntime.OnImported(Key);
            AppearanceRuntime.Pump(1);
            CharacterEditorRuntime.OnServiceTick(default);
            AppearanceRuntime.Pump(1);
            Assert.Equal(reads + 1, _host.ImportReads);
            if (rejoined) _host.Visit = editor.Visit = 2;
            _host.ImportUnavailable = false;
            AppearanceRuntime.OnImported(Key);
            AppearanceRuntime.Pump(1);
            Assert.Equal(rejoined ? game : game.WithPreset(new(Tiefling)), Appearance.Of(P));
            Assert.Equal(!rejoined, _host.Store.ContainsKey(Key));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_failed_layer_read_does_not_block_the_next_visit_of_the_same_character(bool firstRead)
    {
        RegisterRaces();
        var game = Game(0).Look;
        _host.Visit = 1;
        _host.Store[Key] = AppearanceRuntime.Split(game.WithPreset(new(Tiefling)), game).Overlay;
        _host.ImportUnavailable = firstRead;
        Spawn(game);
        if (!firstRead)
        {
            _host.ImportUnavailable = true;
            AppearanceRuntime.OnImported(Key);
            AppearanceRuntime.Pump(1);
        }
        var reads = _host.ImportReads;
        AppearanceRuntime.Pump(1);
        Assert.Equal(reads, _host.ImportReads);
        _host.PartDraws.Clear();
        _host.ImportUnavailable = false;
        _host.Visit = 2;
        AppearanceRuntime.Pump(1);
        Assert.Equal(reads + 1, _host.ImportReads);
        Assert.Contains((P.Value, VisualSlot.BodyHead, LookPartDraw.Show(Horns)), _host.PartDraws);
        SameParts(TieflingParts, _host.Store[Key]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Clearing_an_import_after_failed_normalization_cannot_revive_the_raw_preset(bool submitted, bool masked)
    {
        RegisterRaces();
        var game = Game(0).Look;
        var raw = game with { Preset = new(masked ? Locked : Tiefling) };
        if (masked) _host.Store[Key] = new LookOverlayValue { Preset = 0xf1234567, Parts = new() { ["Head"] = 0 } };
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        Spawn(raw);
        AppearanceRuntime.Pump(1);
        Assert.Equal(raw, Appearance.GameLook(P));
        Assert.Equal(masked ? 0xf1234567u : Tiefling, Appearance.Of(P)!.Preset.Value);

        _host.Store.Remove(Key);
        AppearanceRuntime.OnImported(Key);
        _host.RejectWrites = _host.FailSubmittedWrite = false;
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Feet, new(ModFeet), "BodyParts.Wear"));
        Assert.Equal(0u, _host.Store[Key].Preset);
        Assert.Equal(game.WithPart(BodyPartSlot.Feet, new(ModFeet)), Appearance.Of(P));
        Vanilla(_host.GameLook(P.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_accepted_preset_cannot_make_a_failed_vanilla_edit_look_successful(bool submitted)
    {
        RegisterRaces();
        var game = Game(0).Look;
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != game.Skin).Id;
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        _handler = e => e.Look = e.Look.WithoutPart(BodyPartSlot.Head) with { Skin = skin };
        Spawn(game with { Preset = new(Tiefling) });
        _handler = null;
        _host.RejectWrites = _host.FailSubmittedWrite = false;
        var expected = game.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head);
        Assert.Equal(game.Skin, Appearance.GameLook(P)!.Skin);
        Assert.Equal(expected, Appearance.Of(P));
        _host.Setups[P.Value] = Component(_host.GameLook(P.Value) with { Skin = skin });
        Assert.Equal(expected with { Skin = skin }, Appearance.Of(P));
        SameParts(expected.Parts, _host.Store[Key]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_new_game_preset_still_replaces_old_parts_if_correcting_a_style_fails(bool submitted)
    {
        RegisterRaces();
        var game = Game(0).Look;
        Spawn(game);
        Assert.True(Appearance.Set(P, game.WithPreset(new(Tiefling))));
        const uint style = 0x7e5e7901;
        ModLooks.Register(new ModStyle("races", "locked-hair", style, LookItemKind.Hair, game.Hair.Value, [], null, LookUnlock.ModOnly));
        var next = Game(1).Look;
        _host.Setups[P.Value] = Component(next with { Hair = new(style) });
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        AppearanceRuntime.Pump(1);
        _host.RejectWrites = _host.FailSubmittedWrite = false;
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Feet, new(ModFeet), "BodyParts.Wear"));
        Assert.Equal(next.Preset, Appearance.Of(P)!.Preset);
        Assert.Equal(0u, _host.Store[Key].Preset);
        Assert.Equal(ModFeet, Assert.Single(_host.Store[Key].Parts!).Value);
        Assert.Equal(0u, _host.Store[Key].Hair);
        Vanilla(_host.GameLook(P.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_discarded_game_preset_with_explicit_draft_parts_cannot_return_on_a_delayed_update(bool cancel)
    {
        RegisterRaces();
        var game = Game(0).Look;
        Spawn(game);
        var previous = game.WithPreset(new(Tiefling));
        Assert.True(Appearance.Set(P, previous));
        var pick = Game(1).Look.WithPart(BodyPartSlot.Feet, new(ModFeet));
        var (final, draft) = AppearanceRuntime.Split(pick, game);
        _handler = e =>
        {
            if (e.Look != pick) return;
            if (cancel) e.Cancel();
            else e.Look = e.Old!;
        };
        AppearanceRuntime.ApplyBarberDraft(P, draft, final);
        _host.Setups[P.Value] = Component(final);
        AppearanceRuntime.Pump(1);
        Assert.Equal(previous, Appearance.Of(P));
        SameParts(previous.Parts, _host.Store[Key]);
        Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void A_server_replacement_using_the_arriving_game_base_survives_a_later_skin_change(bool hosted, bool? submitted)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var (game, draft) = AppearanceRuntime.Split(original.WithPreset(new(Plain)), original);
        var replacement = game.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head);
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != game.Skin).Id;
        _handler = e => e.Look = submitted.HasValue ? replacement with { Skin = skin } : replacement;
        _host.Setups[P.Value] = Component(game);
        _host.RejectWrites = submitted is false;
        _host.FailSubmittedWrite = submitted is true;
        if (hosted) Assert.True(AppearanceRuntime.ApplyBarberDraft(P, draft, game));
        else AppearanceRuntime.Pump(1);
        _handler = null;
        _host.RejectWrites = _host.FailSubmittedWrite = false;
        AppearanceRuntime.Pump(1);
        Assert.Equal(replacement, Appearance.Of(P));
        _host.Setups[P.Value] = Component(game with { Skin = skin });
        Assert.Equal(replacement with { Skin = skin }, Appearance.Of(P));
        SameParts(replacement.Parts, _host.Store[Key]);
        Assert.Equal(game.Preset, Appearance.GameLook(P)!.Preset);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_mod_can_accept_the_game_base_left_by_a_failed_undo(bool submitted)
    {
        RegisterRaces();
        var game = Game(0).Look;
        Spawn(Game(1).Look);
        _host.Setups[P.Value] = Component(game);
        _handler = e => e.Cancel();
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        AppearanceRuntime.Pump(1);
        _handler = null;
        _host.RejectWrites = _host.FailSubmittedWrite = false;
        var approved = game.WithPreset(new(Tiefling));
        Assert.True(Appearance.Set(P, approved));
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != game.Skin).Id;
        _host.Setups[P.Value] = Component(game with { Skin = skin });
        Assert.Equal(approved with { Skin = skin }, Appearance.Of(P));
        SameParts(approved.Parts, _host.Store[Key]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_late_game_update_completes_the_server_replacement_with_the_same_base(bool submitted)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var (game, draft) = AppearanceRuntime.Split(original.WithPreset(new(Plain)), original);
        var replacement = game.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head);
        _handler = e => e.Look = replacement;
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        AppearanceRuntime.ApplyBarberDraft(P, draft, game);
        _handler = null;
        _host.RejectWrites = _host.FailSubmittedWrite = false;
        AppearanceRuntime.Pump(1);
        _host.Setups[P.Value] = Component(game);
        Assert.Equal(replacement, Appearance.Of(P));
        Assert.Equal(game, Appearance.GameLook(P));
        SameParts(replacement.Parts, _host.Store[Key]);
        Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_hosted_preset_already_in_the_component_keeps_its_parts_when_a_handler_skin_write_fails(bool submitted)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var pick = original.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head);
        var (game, draft) = AppearanceRuntime.Split(pick, original);
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != game.Skin).Id;
        _handler = e =>
        {
            if (e.Source == LookChangeSource.Barber && e.Look.Preset.Value == Tiefling)
                e.Look = e.Look.WithPart(BodyPartSlot.Feet, new(ModFeet)) with { Skin = skin };
        };
        _host.Setups[P.Value] = Component(game);
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        AppearanceRuntime.ApplyBarberDraft(P, draft, game);
        _host.RejectWrites = _host.FailSubmittedWrite = false;
        AppearanceRuntime.Pump(1);
        var expected = pick.WithPart(BodyPartSlot.Feet, new(ModFeet));
        Assert.Equal(game, Appearance.GameLook(P));
        Assert.Equal(expected, Appearance.Of(P));
        SameParts(expected.Parts, _host.Store[Key]);
        Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_game_preset_keeps_server_parts_when_a_separate_skin_write_fails(bool sameBase, bool submitted)
    {
        RegisterRaces();
        var original = Game(0).Look;
        Spawn(original);
        Assert.True(Appearance.Set(P, original.WithPreset(new(Tiefling))));
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id;
        var game = sameBase ? original with { Skin = skin } : Game(1).Look;
        var accepted = (sameBase ? game with { Preset = new(Plain) } : game).WithPart(BodyPartSlot.Feet, new(ModFeet));
        var edit = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != game.Skin).Id;
        _handler = e => e.Look = accepted with { Skin = edit };
        _host.Setups[P.Value] = Component(game);
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        AppearanceRuntime.Pump(1);
        _handler = null;
        _host.RejectWrites = _host.FailSubmittedWrite = false;
        Assert.Equal(game, Appearance.GameLook(P));
        Assert.Equal(accepted, Appearance.Of(P));
        SameParts(accepted.Parts, _host.Store[Key]);
        Assert.Equal(sameBase ? Plain : 0u, _host.Store[Key].Preset);
        AppearanceRuntime.Pump(2);
        Assert.Equal(accepted, Appearance.Of(P));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void A_late_same_base_update_completes_the_barber_decision_once(bool cancel, bool submitted)
    {
        RegisterRaces();
        var original = Game(0).Look;
        Spawn(original);
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id;
        var pick = original.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head) with { Skin = skin };
        var (game, draft) = AppearanceRuntime.Split(pick, original);
        Assert.Equal(original.Preset, game.Preset);
        if (cancel) _handler = e => e.Cancel();
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        AppearanceRuntime.ApplyBarberDraft(P, draft, game);
        _handler = null;
        _host.RejectWrites = _host.FailSubmittedWrite = false;
        AppearanceRuntime.Pump(1);
        _host.Setups[P.Value] = Component(game);
        Assert.Equal(cancel ? original : pick, Appearance.Of(P));
        if (cancel) Assert.False(_host.Store.ContainsKey(Key));
        else SameParts(pick.Parts, _host.Store[Key]);
        Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_hosted_pick_of_the_current_raw_base_supersedes_a_failed_undo(bool submitted)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var pick = original.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head);
        var (game, draft) = AppearanceRuntime.Split(pick, original);
        _host.Setups[P.Value] = Component(game);
        _handler = e => e.Cancel();
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        AppearanceRuntime.Pump(1);
        Assert.Equal(original.Preset, Appearance.Of(P)!.Preset);
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != game.Skin).Id;
        _handler = e => e.Look = e.Look with { Skin = skin };
        AppearanceRuntime.ApplyBarberDraft(P, draft, game);
        _handler = null;
        _host.RejectWrites = _host.FailSubmittedWrite = false;
        Assert.Equal(game, Appearance.GameLook(P));
        Assert.Equal(pick, Appearance.Of(P));
        _host.Setups[P.Value] = Component(game with { Skin = skin });
        Assert.Equal(pick with { Skin = skin }, Appearance.Of(P));
        SameParts(pick.Parts, _host.Store[Key]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_late_game_update_keeps_an_approved_barber_presets_parts_after_a_failed_write(bool submitted)
    {
        RegisterRaces();
        var game = Game(1).Look;
        Spawn(game);
        var editor = new CharacterEditorTests.FakeEditorHost
        {
            IsHosting = true, ClientWorldSession = 1, LocalPlayer = P, LocalCharacter = Key, ApplyOnHost = true,
        };
        CharacterEditorRuntime.ResetForTests(editor);
        try
        {
            var pick = game.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head);
            _handler = e =>
            {
                if (e.Source == LookChangeSource.Barber)
                    e.Look = e.Look.WithPart(BodyPartSlot.Feet, new(ModFeet));
            };
            editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", game);
            CharacterEditorRuntime.Pump();
            CharacterEditor.SetDraft(pick);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            _host.RejectWrites = !submitted;
            _host.FailSubmittedWrite = submitted;
            AppearanceRuntime.Pump(1);
            CharacterEditorRuntime.OnServiceTick(default);
            _host.RejectWrites = _host.FailSubmittedWrite = false;
            _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            AppearanceRuntime.Pump(1);
            var expected = pick.WithPart(BodyPartSlot.Feet, new(ModFeet));
            Assert.Equal(expected, Appearance.Of(P));
            SameParts(expected.Parts, _host.Store[Key]);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
            Vanilla(_host.GameLook(P.Value));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_queued_new_opening_ends_the_previous_drafts_undo_even_before_the_editor_tick(bool openedBeforeDecision)
    {
        RegisterRaces();
        var game = Game(1).Look;
        Spawn(game);
        var previous = game.WithPart(BodyPartSlot.Feet, new(ModFeet));
        Assert.True(Appearance.Set(P, previous));
        var editor = new CharacterEditorTests.FakeEditorHost
        {
            IsHosting = true, ClientWorldSession = 1, LocalPlayer = P, LocalCharacter = Key, ApplyOnHost = true,
        };
        CharacterEditorRuntime.ResetForTests(editor);
        try
        {
            _handler = e => { if (e.Look.Preset.Value == Tiefling) e.Cancel(); };
            editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", game);
            CharacterEditorRuntime.Pump();
            CharacterEditor.SetDraft(game.WithPreset(new(Tiefling)));
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            if (openedBeforeDecision) editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", game);
            AppearanceRuntime.Pump(1);
            Assert.Equal(previous, Appearance.Of(P));
            if (!openedBeforeDecision) editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", game);
            var next = Game(0).Look;
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "", next);
            _host.Setups[P.Value] = Component(next);
            AppearanceRuntime.Pump(1);
            CharacterEditorRuntime.OnServiceTick(default);
            Assert.Equal(next, Appearance.Of(P));
            Assert.False(_host.Store.ContainsKey(Key));
            Assert.Equal(2, _changing.Count(e => e.Source == LookChangeSource.Barber));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    // ---- the character editor's barber draft (host) ----

    private static CharacterLook FirstBarberStep(CharacterLook original, CharacterLook game) => original with
    {
        Body = game.Body, Voice = game.Voice, Preset = game.Preset, NewProportions = game.NewProportions,
    };

    private static CharacterEditorTests.FakeEditorHost OpenHostedBarber(CharacterLook original)
    {
        var editor = new CharacterEditorTests.FakeEditorHost
        {
            IsHosting = true, ClientWorldSession = 1, LocalPlayer = P, LocalCharacter = Key, ApplyOnHost = true,
        };
        CharacterEditorRuntime.ResetForTests(editor);
        editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", original);
        CharacterEditorRuntime.Pump();
        return editor;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Copying_a_tile_before_adding_a_part_to_a_worn_preset_keeps_the_unlock(bool beard, bool grant)
    {
        RegisterRaces();
        var original = Game(0).Look;
        Spawn(original);
        var preset = original.WithPreset(new(Tiefling));
        Assert.True(Appearance.Set(P, preset));
        const uint locked = 0x7e5e7901;
        var slot = beard ? BodyPartSlot.Beard : BodyPartSlot.Hair;
        var kind = beard ? LookItemKind.Beard : LookItemKind.Hair;
        ModLooks.Register(new ModStyle("races", "locked", locked, kind, original.Part(slot)!.Value.Value, [], null, LookUnlock.ModOnly));
        var editor = OpenHostedBarber(original);
        try
        {
            // The barber opens on the game base. The part is added on the second edit.
            editor.DraftSetup = Component(original.WithPart(slot, new(locked)));
            var copied = CharacterEditor.CurrentLook! with { NewProportions = !original.NewProportions };
            var given = beard ? copied with { Beard = new(locked) } : copied with { Hair = new(locked) };
            Assert.Equal(copied, given);
            Assert.Equal(copied.GetHashCode(), given.GetHashCode());
            CharacterEditor.SetDraft(grant ? given : copied);
            var edited = CharacterEditor.CurrentLook!.WithPart(BodyPartSlot.Feet, new(ModFeet));
            CharacterEditor.SetDraft(edited);
            var submitted = CharacterLook.DecodeComponent(editor.DraftSetup);
            Vanilla(submitted);
            _host.Setups[P.Value] = Component(submitted);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            var expected = preset.WithPart(BodyPartSlot.Feet, new(ModFeet)) with { NewProportions = copied.NewProportions };
            if (grant) expected = expected.WithPart(slot, new(locked));
            Assert.Equal(expected.Part(slot), Appearance.Of(P)!.Part(slot));
            Assert.Equal(expected, Assert.Single(_changing, e => e.Source == LookChangeSource.Barber).Look);
            Assert.Equal(expected, Appearance.Of(P));
            SameParts(expected.Parts, _host.Store[Key]);
            Assert.Equal(grant ? locked : 0u, beard ? _host.Store[Key].Beard : _host.Store[Key].Hair);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void A_grant_over_a_tracked_slot_edit_keeps_the_other_approved_preset_fields(bool overlap, bool slotApi)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id;
            var pick = original.WithPreset(new(Tiefling)) with { Skin = skin };
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            var first = FirstBarberStep(original, game);
            _host.Setups[P.Value] = Component(first);
            _host.FailSubmittedWrite = true;
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            _host.FailSubmittedWrite = false;

            var hair = CharacterCatalog.HairStyles.First(h => !h.IsMod && !h.Id.IsNone && h.Id != first.Hair && h.Id != game.Hair).Id;
            ModLooks.Register(new ModStyle("races", "braid", ModLooksTests.Braid, LookItemKind.Hair, hair.Value, [], null, LookUnlock.ModOnly));
            var write = _host.HeldWrite = new();
            Assert.True(AppearanceRuntime.WearStyle(P, hair.Value, beard: false));
            _host.HeldWrite = null;
            void Complete()
            {
                _host.Setups[P.Value] = Component(first with { Hair = hair });
                write.SetResult(true);
                AppearanceRuntime.Pump(1);
            }
            if (!overlap) Complete();
            // This changes only the overlay and succeeds without a new setup write.
            _host.RejectWrites = true;
            Assert.True(slotApi ? AppearanceRuntime.WearStyle(P, ModLooksTests.Braid, beard: false)
                : Appearance.Set(P, Appearance.Of(P)! with { Hair = new(ModLooksTests.Braid) }));
            _host.RejectWrites = false;
            if (overlap) Complete();
            Assert.Equal(first with { Hair = hair }, Appearance.GameLook(P));
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            Assert.Equal(game with { Hair = hair }, Appearance.GameLook(P));
            Assert.Equal(pick with { Hair = new(ModLooksTests.Braid) }, Appearance.Of(P));
            SameParts(pick.Parts, _host.Store[Key]);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Revealing_the_game_hair_after_provider_unload_survives_overlapping_beard_writes(bool firstSucceeds)
    {
        var original = Game(1).Look;
        var preset = ModPresetOf(Tiefling, "tiefling", TieflingParts);
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id;
        ModLooks.Register(new ModStyle("styles", "braid", ModLooksTests.Braid, LookItemKind.Hair, preset.Look.Hair.Value, [], null, LookUnlock.Always));
        ModLooks.Register(preset with { Look = preset.Look with { Hair = new(ModLooksTests.Braid), Skin = skin } });
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            var pick = original.WithPreset(new(Tiefling));
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            var first = FirstBarberStep(original, game);
            Assert.NotEqual(first.Hair, game.Hair);
            _host.Setups[P.Value] = Component(first);
            _host.FailSubmittedWrite = true;
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            _host.FailSubmittedWrite = false;

            // The missing style stays in the layer, with the current game hair underneath.
            ModLooks.Forget("styles");
            Assert.Equal(pick.Hair, Appearance.Of(P)!.Hair);
            var beards = CharacterCatalog.Beards.Where(b => !b.IsMod && !b.Id.IsNone && b.Id != first.Beard && b.Id != game.Beard)
                .Select(b => b.Id).Distinct().Take(2).ToArray();
            var earlier = _host.HeldWrite = new();
            Assert.True(AppearanceRuntime.WearStyle(P, beards[0].Value, true));
            var later = _host.HeldWrite = new();
            Assert.True(AppearanceRuntime.WearStyle(P, beards[1].Value, true));
            _host.HeldWrite = null;
            // This changes only the overlay and succeeds without a new setup write.
            _host.RejectWrites = true;
            Assert.True(AppearanceRuntime.WearStyle(P, first.Hair.Value, false));
            _host.RejectWrites = false;
            Assert.Equal(0u, _host.Store[Key].Hair);
            later.SetResult(false);
            Assert.Equal(first with { Beard = beards[0] }, Appearance.GameLook(P));
            if (firstSucceeds) _host.Setups[P.Value] = Component(first with { Beard = beards[0] });
            earlier.SetResult(firstSucceeds);
            AppearanceRuntime.Pump(1);
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            var expected = game with { Hair = first.Hair, Beard = firstSucceeds ? beards[0] : game.Beard };
            Assert.Equal(expected, Appearance.GameLook(P));
            Assert.Equal(expected with { Preset = pick.Preset, Parts = pick.Parts }, Appearance.Of(P));
            SameParts(pick.Parts, _host.Store[Key]);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_layer_edit_over_a_failed_style_write_keeps_the_whole_look_that_landed_before_it(bool reveal)
    {
        var original = Game(1).Look;
        var (pick, first, game, hair) = PendingPresetStyles(original);
        try
        {
            LookItemRef braid = new(ModLooksTests.Braid);
            var chosen = Appearance.Of(P)! with { Skin = OtherSkin(original, pick) };
            var whole = _host.HeldWrite = new();
            Assert.True(Appearance.Set(P, chosen));
            var style = _host.HeldWrite = new();
            Assert.True(AppearanceRuntime.WearStyle(P, (reveal ? braid : hair).Value, beard: false));
            _host.HeldWrite = null;
            // The style's write already holds this base, so only the overlay changes.
            _host.RejectWrites = true;
            Assert.True(AppearanceRuntime.WearStyle(P, (reveal ? hair : braid).Value, beard: false));
            _host.RejectWrites = false;

            _host.Setups[P.Value] = Component(first with { Skin = chosen.Skin });
            whole.SetResult(true);
            style.SetResult(false);
            AppearanceRuntime.Pump(1);
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            Assert.Equal(reveal ? chosen : chosen with { Hair = braid }, Appearance.Of(P));
            Assert.Equal(chosen.Skin, Appearance.GameLook(P)!.Skin);
            Vanilla(Appearance.GameLook(P)!);
            SameParts(pick.Parts, _host.Store[Key]);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Writing_a_worn_styles_base_again_keeps_the_whole_look_that_landed_before_it(bool part)
    {
        var original = Game(1).Look;
        var (pick, first, game, hair) = PendingPresetStyles(original);
        try
        {
            LookItemRef braid = new(ModLooksTests.Braid);
            var chosen = Appearance.Of(P)! with { Skin = OtherSkin(original, pick) };
            var whole = _host.HeldWrite = new();
            Assert.True(Appearance.Set(P, chosen));
            _host.HeldWrite = null;
            // The style goes into the overlay, but the write of its base fails at once.
            _host.FailSubmittedWrite = true;
            Assert.True(AppearanceRuntime.WearStyle(P, braid.Value, beard: false));
            _host.FailSubmittedWrite = false;
            var again = _host.HeldWrite = new();
            Assert.True(part ? AppearanceRuntime.WearPart(P, BodyPartSlot.Feet, new(ModFeet), "BodyParts.Wear")
                : AppearanceRuntime.WearStyle(P, braid.Value, beard: false));
            _host.HeldWrite = null;

            var landed = first with { Skin = chosen.Skin, Hair = hair };
            _host.Setups[P.Value] = Component(landed);
            whole.SetResult(true);
            again.SetResult(true);
            AppearanceRuntime.Pump(1);
            Assert.Equal(landed, Appearance.GameLook(P));
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            var expected = chosen with { Hair = braid };
            if (part) expected = expected.WithPart(BodyPartSlot.Feet, new(ModFeet));
            Assert.Equal(expected, Appearance.Of(P));
            Assert.Equal(landed, Appearance.GameLook(P));
            SameParts(expected.Parts, _host.Store[Key]);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    // Every field of the second visit is decided after the first one's draft stopped mattering.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_style_edit_after_another_barber_visit_survives_a_write_outstanding_from_before_it(bool decisionLands)
    {
        var original = Game(1).Look;
        var (_, _, _, hair) = PendingPresetStyles(original);
        try
        {
            var before = _host.HeldWrite = new();
            Assert.True(AppearanceRuntime.WearStyle(P, hair.Value, beard: false));
            var editor = OpenHostedBarber(_host.GameLook(P.Value));
            var pick = CharacterEditor.CurrentLook!.WithPreset(new(Tiefling)) with
            {
                Skin = CharacterCatalog.SkinColors.Where(c => !c.IsMod).Select(c => c.Id).Last(),
            };
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            var decision = _host.HeldWrite = new();
            AppearanceRuntime.Pump(1);
            Assert.Equal(pick, Appearance.Of(P));

            var beard = CharacterCatalog.Beards.First(b => !b.IsMod && !b.Id.IsNone && b.Id != original.Beard && b.Id != game.Beard).Id;
            var style = _host.HeldWrite = new();
            Assert.True(AppearanceRuntime.WearStyle(P, beard.Value, beard: true));
            _host.HeldWrite = null;
            _host.Setups[P.Value] = Component(game with { Beard = beard });
            before.SetResult(true);
            decision.SetResult(decisionLands);
            style.SetResult(true);
            AppearanceRuntime.Pump(1);
            Assert.Equal(pick with { Beard = beard }, Appearance.Of(P));
            // The game applies the seven styles and colours after the mod's edit.
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            Assert.Equal(pick with { Beard = beard }, Appearance.Of(P));
            Assert.Equal(2, _changing.Count(e => e.Source == LookChangeSource.Barber));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_layer_edit_over_a_failed_style_write_keeps_what_the_handler_chose_when_the_decision_lands(bool reveal)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            var pick = original.WithPreset(new(Tiefling)) with { Skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id };
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            var chosen = pick with { Skin = OtherSkin(original, pick) };
            _handler = e => { if (e.Source == LookChangeSource.Barber) e.Look = chosen; };
            var decision = _host.HeldWrite = new();
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            _handler = null;

            LookItemRef braid = new(ModLooksTests.Braid);
            var hair = CharacterCatalog.HairStyles.First(h => !h.IsMod && !h.Id.IsNone && h.Id != original.Hair && h.Id != game.Hair).Id;
            ModLooks.Register(new ModStyle("races", "braid", braid.Value, LookItemKind.Hair, hair.Value, [], null, LookUnlock.ModOnly));
            var style = _host.HeldWrite = new();
            Assert.True(AppearanceRuntime.WearStyle(P, (reveal ? braid : hair).Value, beard: false));
            _host.HeldWrite = null;
            // The style's write already holds this base, so only the overlay changes.
            _host.RejectWrites = true;
            Assert.True(AppearanceRuntime.WearStyle(P, (reveal ? hair : braid).Value, beard: false));
            _host.RejectWrites = false;

            _host.Setups[P.Value] = Component(game with { Skin = chosen.Skin });
            decision.SetResult(true);
            style.SetResult(false);
            AppearanceRuntime.Pump(1);
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            Assert.Equal(reveal ? chosen : chosen with { Hair = braid }, Appearance.Of(P));
            Assert.Equal(chosen.Skin, Appearance.GameLook(P)!.Skin);
            SameParts(pick.Parts, _host.Store[Key]);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Changing_only_the_size_keeps_the_rest_of_an_approved_barber_pick(bool bodyApi)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            var pick = original.WithPreset(new(Tiefling)) with { Skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id };
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            _host.FailSubmittedWrite = true;
            AppearanceRuntime.Pump(1);
            _host.FailSubmittedWrite = false;

            // The preset's base is still missing, so this writes it. The styles and colours were not chosen here.
            var tall = new BodyShape { Height = 1.2f };
            Assert.True(bodyApi ? AppearanceRuntime.SetShape(P, tall) : Appearance.Set(P, Appearance.Of(P)! with { Shape = tall }));
            AppearanceRuntime.Pump(1);
            Assert.Equal(game.Preset, Appearance.GameLook(P)!.Preset);
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            Assert.Equal(pick with { Shape = tall }, Appearance.Of(P));
            Assert.Equal(game, Appearance.GameLook(P));
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Fact]
    public void A_preset_draft_that_matches_a_write_in_flight_still_waits_for_the_games_update()
    {
        var original = Game(1).Look;
        Spawn(original);
        var hair = CharacterCatalog.HairStyles.First(h => !h.IsMod && !h.Id.IsNone && h.Id != original.Hair).Id;
        var style = _host.HeldWrite = new();
        Assert.True(AppearanceRuntime.WearStyle(P, hair.Value, beard: false));
        var editor = OpenHostedBarber(original);
        try
        {
            var pick = (original with { Hair = hair }).WithPart(BodyPartSlot.Feet, new(ModFeet));
            CharacterEditor.SetDraft(pick);
            var chosen = pick with { Skin = OtherSkin(original, pick) };
            _handler = e => { if (e.Source == LookChangeSource.Barber) e.Look = chosen; };
            var decision = _host.HeldWrite = new();
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            (_handler, _host.HeldWrite) = (null, null);
            style.SetResult(true);
            decision.SetResult(true);
            _host.Setups[P.Value] = Component(original with { Hair = hair, Skin = chosen.Skin });
            AppearanceRuntime.Pump(1);
            _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            AppearanceRuntime.Pump(1);
            Assert.Equal(chosen, Appearance.Of(P));
            Assert.Equal(chosen.Skin, Appearance.GameLook(P)!.Skin);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_mod_can_choose_the_value_of_a_canceled_barber_pick_while_the_undo_is_in_flight(bool lands)
    {
        var original = Game(1).Look;
        Spawn(original);
        var chosen = original with { Skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id };
        _handler = e => { if (e.Source == LookChangeSource.Barber) e.Cancel(); };
        var undo = _host.HeldWrite = new();
        _host.Setups[P.Value] = Component(chosen);
        AppearanceRuntime.Pump(1);
        _handler = null;
        Assert.Equal(original, Appearance.Of(P));

        var edit = _host.HeldWrite = new();
        Assert.True(Appearance.Set(P, chosen));
        Assert.Equal(chosen, Appearance.Of(P));
        // An edit of another field starts from that look.
        _host.HeldWrite = null;
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Feet, new(ModFeet), "BodyParts.Wear"));
        _host.Setups[P.Value] = Component(lands ? chosen : original);
        undo.SetResult(true);
        edit.SetResult(lands);
        AppearanceRuntime.Pump(1);
        Assert.Equal((lands ? chosen : original).WithPart(BodyPartSlot.Feet, new(ModFeet)), Appearance.Of(P));
    }

    [Fact]
    public void A_handlers_choice_the_setup_still_has_after_failed_writes_is_not_replaced_by_the_late_game_update()
    {
        var original = Game(1).Look;
        Spawn(original);
        var style = _host.HeldWrite = new();
        Assert.True(AppearanceRuntime.WearStyle(P, CharacterCatalog.HairStyles.First(h => !h.IsMod && !h.Id.IsNone && h.Id != original.Hair).Id.Value, beard: false));
        var editor = OpenHostedBarber(original);
        try
        {
            var chosen = original.WithPart(BodyPartSlot.Feet, new(ModFeet));
            CharacterEditor.SetDraft(chosen with { Skin = OtherSkin(original, original) });
            // The handler allows the part but no colour.
            _handler = e => { if (e.Source == LookChangeSource.Barber) e.Look = chosen; };
            var decision = _host.HeldWrite = new();
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            (_handler, _host.HeldWrite) = (null, null);
            style.SetResult(false);
            decision.SetResult(false);
            AppearanceRuntime.Pump(1);
            Assert.Equal(chosen, Appearance.Of(P));
            _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            AppearanceRuntime.Pump(1);
            Assert.Equal(chosen, Appearance.Of(P));
            Assert.Equal(original, Appearance.GameLook(P));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    // Every staged hosted draft is one decision, also one with only a mod colour or a style the mod gives. Until FINISHED
    // the game's half is not a pick of its own and Appearance.Of keeps the old look. A handler sees the whole draft once.
    [Theory]
    [InlineData(false, "while closing")]
    [InlineData(false, "with the finish")]
    [InlineData(false, "later, our write failed")]
    [InlineData(true, "while closing")]
    [InlineData(true, "with the finish")]
    [InlineData(true, "later, our write failed")]
    public void A_draft_of_only_a_mod_colour_or_a_given_style_is_decided_once(bool style, string game)
    {
        ModLooksTests.RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            // The game's Apply needs a changed field other than the preset.
            var expected = (style ? original with { Hair = new(ModLooksTests.Braid) } : original with { Skin = new(ModLooksTests.Ember) })
                with { NewProportions = !original.NewProportions };
            CharacterEditor.SetDraft(expected);
            void Arrives() => _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            if (game == "while closing")
            {
                Arrives();
                AppearanceRuntime.Pump(1);
                Assert.Equal(original, Appearance.Of(P));
                Assert.DoesNotContain(_changing, e => e.Source == LookChangeSource.Barber);
            }
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            if (game == "with the finish") Arrives();
            _host.FailSubmittedWrite = game.StartsWith("later");
            AppearanceRuntime.Pump(1);
            _host.FailSubmittedWrite = false;
            if (game.StartsWith("later")) { Arrives(); AppearanceRuntime.Pump(1); }
            AppearanceRuntime.Pump(1);
            Assert.Equal(expected, Appearance.Of(P));
            Assert.Equal(expected, Assert.Single(_changing, e => e.Source == LookChangeSource.Barber).Look);
            Vanilla(_host.GameLook(P.Value));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    // After the decision a mod puts on its style. The style's base lands with that write or with a later one. Then the mod
    // picks a game hairstyle whose write fails, so the style is gone and the landed base shows (model seed 1124427). The
    // late game update doesn't bring back the draft's hairstyle: newer writes replaced it, whichever one carried the base.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_base_that_landed_after_the_decision_stays_when_the_late_game_update_arrives(bool styleWriteFails)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            var pick = original.WithPreset(new(Tiefling)) with { Skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id };
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            _host.FailSubmittedWrite = true;
            AppearanceRuntime.Pump(1);
            _host.FailSubmittedWrite = false;

            var hairs = CharacterCatalog.HairStyles.Where(h => !h.IsMod && !h.Id.IsNone && h.Id != original.Hair && h.Id != game.Hair)
                .Select(h => h.Id).Distinct().Take(2).ToArray();
            ModLooks.Register(new ModStyle("races", "braid", ModLooksTests.Braid, LookItemKind.Hair, hairs[0].Value, [], null, LookUnlock.Always));
            _host.FailSubmittedWrite = styleWriteFails;
            Assert.True(AppearanceRuntime.WearStyle(P, ModLooksTests.Braid, beard: false));
            _host.FailSubmittedWrite = false;
            var beard = CharacterCatalog.Beards.First(b => !b.IsMod && !b.Id.IsNone && b.Id != original.Beard && b.Id != game.Beard).Id;
            Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Beard, beard, "BodyParts.Wear"));
            AppearanceRuntime.Pump(1);
            Assert.Equal(hairs[0], Appearance.GameLook(P)!.Hair);
            _host.FailSubmittedWrite = true;
            Assert.True(AppearanceRuntime.WearStyle(P, hairs[1].Value, beard: false));
            _host.FailSubmittedWrite = false;
            AppearanceRuntime.Pump(1);
            Assert.Equal(hairs[0], Appearance.Of(P)!.Hair);

            _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            AppearanceRuntime.Pump(1);
            Assert.Equal(pick with { Hair = hairs[0], Beard = beard }, Appearance.Of(P));
            Assert.Equal(game with { Hair = hairs[0], Beard = beard }, Appearance.GameLook(P));
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    // Model seeds 2106409, 2121857 and 2128278: when the game's first step arrives late, Kiln's own write of it
    // carries the base under a style the mod wore after the decision. Once that write lands, the rest of the
    // update must not bring back the draft's hairstyle, even after a failed edit takes the style off.
    [Fact]
    public void A_base_the_first_steps_write_landed_stays_when_the_rest_of_the_update_arrives()
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            var pick = original.WithPreset(new(Tiefling)) with { Skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id };
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            _host.FailSubmittedWrite = true;
            AppearanceRuntime.Pump(1);

            var hairs = CharacterCatalog.HairStyles.Where(h => !h.IsMod && !h.Id.IsNone && h.Id != original.Hair && h.Id != game.Hair)
                .Select(h => h.Id).Distinct().Take(2).ToArray();
            ModLooks.Register(new ModStyle("races", "braid", ModLooksTests.Braid, LookItemKind.Hair, hairs[0].Value, [], null, LookUnlock.Always));
            Assert.True(AppearanceRuntime.WearStyle(P, ModLooksTests.Braid, beard: false));
            _host.FailSubmittedWrite = false;
            AppearanceRuntime.Pump(1);
            Assert.Equal(original.Hair, Appearance.GameLook(P)!.Hair);

            _host.Setups[P.Value] = Component(FirstBarberStep(original, game));
            AppearanceRuntime.Pump(1);
            AppearanceRuntime.Pump(1);
            Assert.Equal(hairs[0], Appearance.GameLook(P)!.Hair);
            _host.FailSubmittedWrite = true;
            Assert.True(AppearanceRuntime.WearStyle(P, hairs[1].Value, beard: false));
            _host.FailSubmittedWrite = false;
            AppearanceRuntime.Pump(1);
            Assert.Equal(hairs[0], Appearance.Of(P)!.Hair);

            _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            AppearanceRuntime.Pump(1);
            Assert.Equal(pick with { Hair = hairs[0] }, Appearance.Of(P));
            Assert.Equal(game with { Hair = hairs[0] }, Appearance.GameLook(P));
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    // Model seed 2001414, a known limit (appearance.md, "Not yet"). The player picks a beard only mods may give, and a mod
    // stages a colour. The decision puts the beard back to the look Kiln reads: with a mod's beard write still on its way,
    // that write's beard. The decision's write fails, and so does the mod's. The game's late update then brings the
    // put-back. But if a later write of Kiln's (here a size) already left exactly the update's bytes, Kiln can't see it
    // arrive, and the character keeps the beard its setup has. Without the mod's write the put-back is that same beard.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void A_put_back_after_two_failed_writes_comes_only_with_a_game_update_Kiln_can_see(bool modWriteOut, bool sizeWrite)
    {
        var original = Game(1).Look;
        Spawn(original);
        const uint locked = 0x7e5e7905, ember = 0x7e5e7906;
        ModLooks.Register(new ModStyle("races", "locked-beard", locked, LookItemKind.Beard, original.Beard.Value, [], null, LookUnlock.ModOnly));
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id;
        var red = new Color(200, 40, 20);
        ModLooks.Register(new ModColor("races", "ember", ember, "Ember", CharacterColorKind.Skin, red, red, skin, LookUnlock.Always));
        var other = CharacterCatalog.Beards.First(b => !b.IsMod && !b.Id.IsNone && b.Id != original.Beard).Id;
        TaskCompletionSource<bool>? out1 = null;
        if (modWriteOut)
        {
            out1 = _host.HeldWrite = new();
            Assert.True(AppearanceRuntime.WearStyle(P, other.Value, beard: true));
        }
        var editor = OpenHostedBarber(original);
        try
        {
            editor.DraftSetup = Component(original with { Beard = new(locked) });
            CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Skin = new(ember) });
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            Assert.Equal(original with { Skin = skin }, game);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            _host.FailSubmittedWrite = !modWriteOut;
            AppearanceRuntime.Pump(1);
            (_host.FailSubmittedWrite, _host.HeldWrite) = (false, null);
            out1?.SetResult(false);
            var putBack = modWriteOut ? other : original.Beard;
            Assert.Equal(putBack, Assert.Single(_changing, e => e.Source == LookChangeSource.Barber).Look.Beard);
            AppearanceRuntime.Pump(1);
            Assert.Equal(original.Beard, Appearance.Of(P)!.Beard);

            if (sizeWrite)
            {
                Assert.True(AppearanceRuntime.SetShape(P, BodyShape.Uniform(1.2f)));
                AppearanceRuntime.Pump(1);
                Assert.Equal(editor.DraftSetup, _host.Setups[P.Value]);
            }
            _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            AppearanceRuntime.Pump(1);

            var now = Appearance.Of(P)!;
            Assert.Equal(sizeWrite ? original.Beard : putBack, now.Beard);
            Assert.Equal(new CharacterColorRef(ember), now.Skin);
            Assert.Equal(0u, _host.Store[Key].Beard);
            Vanilla(_host.GameLook(P.Value));
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    // A hosted preset decision whose own write failed after the game's first four fields.
    // Braid is a mod style over Hair, a game style that neither setup uses.
    private (CharacterLook Pick, CharacterLook First, CharacterLook Game, LookItemRef Hair)
        PendingPresetStyles(CharacterLook original)
    {
        RegisterRaces();
        Spawn(original);
        var editor = OpenHostedBarber(original);
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id;
        var pick = original.WithPreset(new(Tiefling)) with { Skin = skin };
        CharacterEditor.SetDraft(pick);
        var game = CharacterLook.DecodeComponent(editor.DraftSetup);
        var first = FirstBarberStep(original, game);
        _host.Setups[P.Value] = Component(first);
        _host.FailSubmittedWrite = true;
        editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
        AppearanceRuntime.Pump(1);
        _host.FailSubmittedWrite = false;
        var hair = CharacterCatalog.HairStyles.First(h => !h.IsMod && !h.Id.IsNone && h.Id != first.Hair && h.Id != game.Hair).Id;
        ModLooks.Register(new ModStyle("races", "braid", ModLooksTests.Braid, LookItemKind.Hair, hair.Value, [], null, LookUnlock.ModOnly));
        return (pick, first, game, hair);
    }

    private static CharacterColorRef OtherSkin(CharacterLook original, CharacterLook pick) =>
        CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin && c.Id != pick.Skin).Id;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void A_dropped_style_write_cannot_turn_an_earlier_preset_write_into_a_barber_pick(bool hosted, bool firstSucceeds)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            var pick = original.WithPreset(new(Tiefling));
            var game = AppearanceRuntime.Split(pick, original).Game;
            var first = _host.HeldWrite = new();
            if (hosted)
            {
                CharacterEditor.SetDraft(pick);
                editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
                AppearanceRuntime.Pump(1);
            }
            else Assert.True(Appearance.Set(P, pick));
            Assert.Equal(pick, Appearance.Of(P));

            // The next submission can already report Dropped before the
            // pending preset has had a chance to run in the game.
            _host.HeldWrite = null;
            _host.FailSubmittedWrite = true;
            Assert.True(AppearanceRuntime.WearStyle(P, original.Hair.Value, beard: false));
            _host.FailSubmittedWrite = false;
            Assert.Equal(game, Appearance.GameLook(P));
            Assert.Equal(pick, Appearance.Of(P));

            if (firstSucceeds) _host.Setups[P.Value] = Component(game);
            first.SetResult(firstSucceeds);
            AppearanceRuntime.Pump(1);
            Assert.Equal(firstSucceeds ? game : original, Appearance.GameLook(P));
            SameParts(pick.Parts, _host.Store[Key]);
            Assert.Equal(Tiefling, Appearance.Of(P)!.Preset.Value);
            if (hosted || firstSucceeds)
            {
                _host.Setups[P.Value] = Component(game);
                AppearanceRuntime.Pump(1);
                Assert.Equal(pick, Appearance.Of(P));
            }
            Assert.Equal(hosted ? 1 : 0, _changing.Count(e => e.Source == LookChangeSource.Barber));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_later_failed_slot_write_keeps_the_successful_style_and_the_approved_colours(bool secondSucceeds)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id;
            var pick = original.WithPreset(new(Tiefling)) with { Skin = skin };
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            var first = FirstBarberStep(original, game);
            _host.Setups[P.Value] = Component(first);
            _host.RejectWrites = true;
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            _host.RejectWrites = false;

            // The two calls build on each other. Only one may succeed.
            var hair = CharacterCatalog.HairStyles.First(h => !h.IsMod && !h.Id.IsNone && h.Id != first.Hair && h.Id != game.Hair).Id;
            var beard = CharacterCatalog.Beards.First(b => !b.IsMod && !b.Id.IsNone && b.Id != first.Beard && b.Id != game.Beard).Id;
            var hairWrite = _host.HeldWrite = new();
            Assert.True(AppearanceRuntime.WearStyle(P, hair.Value, beard: false));
            var beardWrite = _host.HeldWrite = new();
            Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Beard, beard, "BodyParts.Wear"));
            _host.HeldWrite = null;
            var written = first with { Hair = hair, Beard = secondSucceeds ? beard : first.Beard };
            _host.Setups[P.Value] = Component(written);
            hairWrite.SetResult(true);
            beardWrite.SetResult(secondSucceeds);
            AppearanceRuntime.Pump(1);
            Assert.Equal(written, Appearance.GameLook(P));
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            var expected = game with { Hair = hair, Beard = secondSucceeds ? beard : game.Beard };
            Assert.Equal(expected, Appearance.GameLook(P));
            Assert.Equal(expected with { Preset = pick.Preset, Parts = pick.Parts }, Appearance.Of(P));
            Vanilla(CharacterLook.Decode(_host.GameLook(P.Value).Encode()));
            SameParts(pick.Parts, _host.Store[Key]);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public void Editing_a_preset_after_a_barber_tile_keeps_the_style_with_its_picker(bool beard, bool grant, bool late)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        const uint locked = 0x7e5e7901;
        var slot = beard ? BodyPartSlot.Beard : BodyPartSlot.Hair;
        var style = beard ? LookItemKind.Beard : LookItemKind.Hair;
        ModLooks.Register(new ModStyle("races", "locked", locked, style, Game(0).Look.Part(slot)!.Value.Value, [], null, LookUnlock.ModOnly));
        var editor = OpenHostedBarber(original);
        try
        {
            var pick = original.WithPreset(new(Tiefling));
            CharacterEditor.SetDraft(pick);
            // The game lists mod styles. The sample edits proportions and colour
            // by copying CurrentLook, without choosing either style itself.
            editor.DraftSetup = Component(Game(0).Look.WithPart(slot, new(locked)));
            var edited = CharacterEditor.CurrentLook! with { NewProportions = !pick.NewProportions };
            Assert.Equal(new LookItemRef(locked), edited.Part(slot));
            if (grant) edited = edited.WithPart(slot, new(locked)); // explicit grant, even of the same id
            CharacterEditor.SetDraft(edited);
            var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != pick.Skin).Id;
            CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Skin = skin });
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            Vanilla(game);
            if (!late) _host.Setups[P.Value] = Component(game);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            if (late) _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            var allowed = grant ? new LookItemRef(locked) : original.Part(slot)!.Value;
            var expected = edited.WithPart(slot, allowed) with { Skin = skin };
            Assert.Equal(expected, Assert.Single(_changing, e => e.Source == LookChangeSource.Barber).Look);
            Assert.Equal(expected, Appearance.Of(P));
            SameParts(pick.Parts, _host.Store[Key]);
            Assert.Equal(grant ? locked : 0u, beard ? _host.Store[Key].Beard : _host.Store[Key].Hair);
            Vanilla(_host.GameLook(P.Value));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    // The three ways a tile the player picked reaches the server in a draft without a preset or parts.
    public static TheoryData<string, string, bool, bool> StyleOnlyDrafts()
    {
        var data = new TheoryData<string, string, bool, bool>();
        foreach (var way in new[] { "copied", "after a colour", "part removed" })
            foreach (var game in new[] { "while closing", "with the finish", "later", "later, our write failed" })
                foreach (var beard in new[] { false, true })
                    foreach (var grant in new[] { false, true })
                        data.Add(way, game, beard, grant);
        return data;
    }

    [Theory]
    [MemberData(nameof(StyleOnlyDrafts))]
    public void A_style_only_a_mod_gives_stays_locked_in_a_draft_without_a_preset(string way, string game, bool beard, bool grant)
    {
        ModLooksTests.RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        const uint locked = 0x7e5e7901;
        var slot = beard ? BodyPartSlot.Beard : BodyPartSlot.Hair;
        // Its game style is another one than the character wears: a refused pick must not leave that behind.
        var basis = beard ? CharacterCatalog.Beards.First(b => !b.IsMod && !b.Id.IsNone && b.Id != original.Beard).Id
            : CharacterCatalog.HairStyles.First(h => !h.IsMod && !h.Id.IsNone && h.Id != original.Hair).Id;
        ModLooks.Register(new ModStyle("races", "locked", locked, beard ? LookItemKind.Beard : LookItemKind.Hair, basis.Value, [], null, LookUnlock.ModOnly));
        var editor = OpenHostedBarber(original);
        try
        {
            CharacterLook Current() => CharacterEditor.CurrentLook!;
            void Pick() => editor.DraftSetup = Component(CharacterLook.DecodeComponent(editor.DraftSetup).WithPart(slot, new(locked)));
            var skin = original.Skin;
            if (way == "after a colour")
            {
                skin = new(ModLooksTests.Ember);
                CharacterEditor.SetDraft(Current() with { Skin = skin });
                Pick();
            }
            else
            {
                Pick();
                if (way == "part removed")
                {
                    CharacterEditor.SetDraft(Current().WithPart(BodyPartSlot.Feet, new(ModFeet)));
                    CharacterEditor.SetDraft(Current().WithoutPart(BodyPartSlot.Feet));
                }
                CharacterEditor.SetDraft(Current() with { NewProportions = !original.NewProportions });
            }
            Assert.Equal(new LookItemRef(locked), Current().Part(slot));
            if (grant) CharacterEditor.SetDraft(Current().WithPart(slot, new(locked)));
            var proportions = Current().NewProportions;

            void Arrives() => _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            if (game == "while closing") { Arrives(); AppearanceRuntime.Pump(1); }
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            if (game == "with the finish") Arrives();
            // Every staged draft is decided with the game's half, so Kiln's own write may fail.
            _host.FailSubmittedWrite = game == "later, our write failed";
            AppearanceRuntime.Pump(1);
            _host.FailSubmittedWrite = false;
            if (game.StartsWith("later")) { Arrives(); AppearanceRuntime.Pump(1); }
            AppearanceRuntime.Pump(1);

            var allowed = grant ? new LookItemRef(locked) : original.Part(slot)!.Value;
            var look = Appearance.Of(P)!;
            Assert.Equal(allowed, look.Part(slot));
            Assert.Equal(original.WithPart(slot, allowed) with { Skin = skin, NewProportions = proportions }, look);
            Assert.Equal(grant ? basis : original.Part(slot), Appearance.GameLook(P)!.Part(slot));
            // No handler is offered a refused pick, or the game style it is like.
            if (!grant) Assert.All(_changing.Where(e => e.Source == LookChangeSource.Barber), e => Assert.Equal(allowed, e.Look.Part(slot)));
            Vanilla(_host.GameLook(P.Value));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_refused_tile_in_a_draft_without_a_preset_keeps_the_worn_mod_style(bool colourFirst)
    {
        ModLooksTests.RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        Assert.True(AppearanceRuntime.WearStyle(P, ModLooksTests.Braid, beard: false));
        const uint locked = 0x7e5e7901;
        ModLooks.Register(new ModStyle("races", "locked", locked, LookItemKind.Hair, original.Hair.Value, [], null, LookUnlock.ModOnly));
        var editor = OpenHostedBarber(_host.GameLook(P.Value));
        try
        {
            if (colourFirst) CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Skin = new(ModLooksTests.Ember) });
            editor.DraftSetup = Component(CharacterLook.DecodeComponent(editor.DraftSetup) with { Hair = new(locked) });
            if (!colourFirst) CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { Skin = new(ModLooksTests.Ember) });
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            AppearanceRuntime.Pump(1);
            Assert.Equal(original with { Hair = new(ModLooksTests.Braid), Skin = new(ModLooksTests.Ember) }, Appearance.Of(P));
            Assert.Equal(ModLooksTests.Braid, _host.Store[Key].Hair);
            Vanilla(_host.GameLook(P.Value));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Fact]
    public void A_copied_tile_the_player_unlocked_is_decided_once_without_a_preset()
    {
        var original = Game(1).Look;
        Spawn(original);
        var checks = 0;
        ModLooks.Register(new ModStyle("races", "braid", ModLooksTests.Braid, LookItemKind.Hair, Game(0).Hair.Value, [], null,
            LookUnlock.When(_ => ++checks == 1)));
        var editor = OpenHostedBarber(original);
        try
        {
            editor.DraftSetup = Component(original with { Hair = new(ModLooksTests.Braid) });
            CharacterEditor.SetDraft(CharacterEditor.CurrentLook! with { NewProportions = !original.NewProportions });
            _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            AppearanceRuntime.Pump(1);
            Assert.Equal(original, Appearance.Of(P));
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            var expected = original with { Hair = new(ModLooksTests.Braid), NewProportions = !original.NewProportions };
            Assert.Equal(expected, Appearance.Of(P));
            Assert.Equal(expected, Assert.Single(_changing, e => e.Source == LookChangeSource.Barber).Look);
            Assert.Equal(1, checks);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Fact]
    public void A_copied_game_style_can_be_unlocked_once_on_the_server_when_a_preset_is_edited()
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var checks = new List<EntityId>();
        var unlock = LookUnlock.When(player =>
        {
            checks.Add(player);
            return Appearance.Of(player) is not null;
        });
        ModLooks.Register(new ModStyle("races", "braid", ModLooksTests.Braid, LookItemKind.Hair, Game(0).Hair.Value, [], null, unlock));
        var editor = OpenHostedBarber(original);
        try
        {
            var pick = original.WithPreset(new(Tiefling));
            CharacterEditor.SetDraft(pick);
            editor.DraftSetup = Component(Game(0).Look with { Hair = new(ModLooksTests.Braid) });
            var current = CharacterEditor.CurrentLook!;
            var edited = current.WithoutPart(BodyPartSlot.Head);
            Assert.Equal(pick with { Hair = new(ModLooksTests.Braid) }, current);
            CharacterEditor.SetDraft(edited);
            Assert.Empty(checks);
            _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            Assert.Equal(P, Assert.Single(checks));
            Assert.Equal(edited, Appearance.Of(P));
            Assert.Equal(ModLooksTests.Braid, _host.Store[Key].Hair);
            SameParts(edited.Parts, _host.Store[Key]);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
            Vanilla(_host.GameLook(P.Value));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData("early", false)]
    [InlineData("written", false)]
    [InlineData("late", false)]
    [InlineData("early", true)]
    public void A_barber_retry_after_approval_respects_a_newer_server_preset(string timing, bool reopen)
    {
        RegisterRaces();
        var original = Game(0).Look;
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            var pick = original.WithPreset(new(Tiefling)) with { NewProportions = !original.NewProportions };
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            // The game writes proportions before it checks knowledge. The seven
            // remaining fields already match, so this can look like a full update.
            Assert.Equal(game, FirstBarberStep(original, game));
            if (timing == "early")
            {
                _host.Setups[P.Value] = Component(game);
                AppearanceRuntime.Pump(1);
            }
            _host.RejectWrites = timing == "late";
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            _host.RejectWrites = false;
            if (timing == "late")
            {
                _host.Setups[P.Value] = Component(game);
                AppearanceRuntime.Pump(1);
            }
            Assert.Equal(pick, Appearance.Of(P));
            var newer = Game(1).Look.WithPart(BodyPartSlot.Feet, new(ModFeet));
            Assert.True(Appearance.Set(P, newer));
            Assert.Equal(newer, Appearance.Of(P));
            if (reopen)
            {
                editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", Game(1).Look);
                editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "", game);
            }
            else
            {
                _host.Setups[P.Value] = Component(FirstBarberStep(_host.GameLook(P.Value), game));
                AppearanceRuntime.Pump(1);
                Assert.Equal(newer, Appearance.Of(P));
            }
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            Assert.Equal(reopen ? game : newer, Appearance.Of(P));
            Assert.Equal(reopen ? 2 : 1, _changing.Count(e => e.Source == LookChangeSource.Barber));
            if (reopen) Assert.False(_host.Store.ContainsKey(Key));
            else SameParts(newer.Parts, _host.Store[Key]);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Fact]
    public void A_late_preset_update_cannot_undo_a_new_selection_from_the_change_notice()
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            CharacterEditor.SetDraft(original.WithPreset(new(Tiefling)));
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            var first = FirstBarberStep(original, game);
            var newer = first.WithPart(BodyPartSlot.Feet, new(ModFeet));
            var edits = new List<bool>();
            using var sub = Events.On<CharacterLookChangedEvent>(e =>
            {
                if (e.Source == LookChangeSource.Barber) edits.Add(Appearance.Set(P, newer));
            });
            _host.RejectWrites = true;
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            Assert.Empty(edits);
            _host.Setups[P.Value] = Component(first);
            AppearanceRuntime.Pump(1);
            Assert.True(Assert.Single(edits));
            Assert.Equal(newer, Appearance.Of(P));
            _host.RejectWrites = false;
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            Assert.Equal(newer, Appearance.Of(P));
            Assert.Equal(first, Appearance.GameLook(P));
            SameParts(newer.Parts, _host.Store[Key]);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void A_late_preset_update_keeps_a_subsequent_slot_edit_on_the_same_preset(bool partial, bool recovered)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            var pick = original.WithPreset(new(Tiefling));
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            _host.FailSubmittedWrite = true;
            AppearanceRuntime.Pump(1);
            Assert.Equal(pick.Preset, Appearance.Of(P)!.Preset);
            // A slot edit can now write the preset's base id over the old game
            // fields. It hasn't chosen that old body, voice or hairstyle.
            _host.FailSubmittedWrite = !recovered;
            Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Feet, new(ModFeet), "BodyParts.Wear"));
            _host.FailSubmittedWrite = false;
            if (recovered) Assert.Equal(game.Preset, Appearance.GameLook(P)!.Preset);
            if (partial)
            {
                _host.Setups[P.Value] = Component(FirstBarberStep(_host.GameLook(P.Value), game));
                AppearanceRuntime.Pump(1);
            }
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            var expected = pick.WithPart(BodyPartSlot.Feet, new(ModFeet));
            Assert.Equal(expected, Appearance.Of(P));
            Assert.Equal(game, Appearance.GameLook(P));
            Vanilla(CharacterLook.Decode(_host.GameLook(P.Value).Encode()));
            SameParts(expected.Parts, _host.Store[Key]);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public void A_later_server_hairstyle_keeps_the_unrelated_approved_skin(bool submitted, bool bodyPart, bool written)
    {
        var original = Game(0).Look with { Hair = Game(1).Look.Hair };
        var preset = ModPresetOf(Tiefling, "tiefling", TieflingParts);
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id;
        ModLooks.Register(new ModStyle("races", "braid", ModLooksTests.Braid, LookItemKind.Hair, preset.Look.Hair.Value, [], null, LookUnlock.Always));
        ModLooks.Register(preset with { Look = preset.Look with { Hair = new(ModLooksTests.Braid), Skin = skin } });
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            var pick = original.WithPreset(new(Tiefling)) with { NewProportions = !original.NewProportions };
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            var first = FirstBarberStep(original, game);
            Assert.NotEqual(first.Hair, game.Hair);
            Assert.NotEqual(first.Skin, game.Skin);
            _host.Setups[P.Value] = Component(first);
            _host.RejectWrites = !submitted;
            _host.FailSubmittedWrite = submitted;
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            Assert.Equal(pick.Hair, Appearance.Of(P)!.Hair);
            _host.RejectWrites = _host.FailSubmittedWrite = false;

            // Unlike revealing the underlying hair, a third style requires a
            // tracked write. Neither slot API makes a choice about skin.
            var hair = CharacterCatalog.HairStyles.First(h => !h.IsMod && !h.Id.IsNone && h.Id != first.Hair && h.Id != game.Hair).Id;
            _host.HeldWrite = new();
            Assert.True(bodyPart ? AppearanceRuntime.WearPart(P, BodyPartSlot.Hair, hair, "BodyParts.Wear")
                : AppearanceRuntime.WearStyle(P, hair.Value, beard: false));
            Assert.Equal(hair, Appearance.Of(P)!.Hair);
            Assert.Equal(first with { Hair = hair }, Appearance.GameLook(P));
            _host.HeldWrite.SetResult(written);
            _host.HeldWrite = null;
            if (written) _host.Setups[P.Value] = Component(first with { Hair = hair });
            AppearanceRuntime.Pump(1);
            Assert.Equal(written ? hair : first.Hair, Appearance.GameLook(P)!.Hair);

            // The game now delivers its whole set of seven styles and colours.
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
            SameParts(pick.Parts, _host.Store[Key]);
            var expected = written ? hair : game.Hair;
            Assert.Equal(pick with { Hair = expected }, Appearance.Of(P));
            Assert.Equal(game with { Hair = expected }, Appearance.GameLook(P));
            Vanilla(CharacterLook.Decode(_host.GameLook(P.Value).Encode()));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Revealing_a_game_field_during_a_partial_preset_keeps_that_choice_and_receives_the_other_field(bool submitted, bool restoreSkin)
    {
        var original = Game(0).Look with { Hair = Game(1).Look.Hair };
        var preset = ModPresetOf(Tiefling, "tiefling", TieflingParts);
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id;
        ModLooks.Register(new ModStyle("races", "braid", ModLooksTests.Braid, LookItemKind.Hair, preset.Look.Hair.Value, [], null, LookUnlock.Always));
        ModLooks.Register(new ModColor("races", "ember", ModLooksTests.Ember, "Ember", CharacterColorKind.Skin,
            ModLooksTests.EmberRgb, ModLooksTests.EmberRgb, skin, LookUnlock.Always));
        var look = restoreSkin ? preset.Look with { Skin = new(ModLooksTests.Ember) }
            : preset.Look with { Hair = new(ModLooksTests.Braid), Skin = skin };
        ModLooks.Register(preset with { Look = look });
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            var pick = original.WithPreset(new(Tiefling)) with { NewProportions = !original.NewProportions };
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            var first = FirstBarberStep(original, game);
            Assert.NotEqual(first.Hair, game.Hair);
            Assert.NotEqual(first.Skin, game.Skin);
            _host.Setups[P.Value] = Component(first);
            _host.RejectWrites = !submitted;
            _host.FailSubmittedWrite = submitted;
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            var current = Appearance.Of(P)!;
            Assert.Equal(pick.Preset, current.Preset);

            // Removing the mod override selects the game value already in the
            // component. It succeeds even while setup writes are unavailable.
            _host.FailSubmittedWrite = false;
            _host.RejectWrites = true;
            if (restoreSkin) Assert.True(Appearance.Set(P, current with { Skin = first.Skin }));
            else Assert.True(AppearanceRuntime.WearStyle(P, first.Hair.Value, beard: false));
            Assert.Equal(first with { Preset = pick.Preset, Parts = pick.Parts }, Appearance.Of(P));
            Assert.Equal(first, Appearance.GameLook(P));
            _host.RejectWrites = false;

            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            var expected = restoreSkin ? game with { Skin = first.Skin } : game with { Hair = first.Hair };
            Assert.Equal(expected with { Preset = pick.Preset, Parts = pick.Parts }, Appearance.Of(P));
            Assert.Equal(expected, Appearance.GameLook(P));
            SameParts(pick.Parts, _host.Store[Key]);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
            Vanilla(CharacterLook.Decode(expected.Encode()));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_partial_preset_with_mod_hair_still_receives_the_game_style_and_colours(bool submitted, bool editSlot)
    {
        const uint hair = 0x7e5e7901;
        var preset = ModPresetOf(Tiefling, "tiefling", TieflingParts);
        var original = editSlot ? Game(1).Look : Game(0).Look with { Hair = Game(1).Look.Hair };
        var skin = editSlot ? CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id : original.Skin;
        ModLooks.Register(new ModStyle("races", "style", hair, LookItemKind.Hair, preset.Look.Hair.Value, [], null, LookUnlock.Always));
        ModLooks.Register(preset with { Look = preset.Look with { Hair = new(hair), Skin = skin } });
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            var pick = original.WithPreset(new(Tiefling)) with { NewProportions = !original.NewProportions };
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            var first = FirstBarberStep(original, game);
            Assert.NotEqual(first.Hair, game.Hair);
            _host.Setups[P.Value] = Component(first);
            _host.RejectWrites = !submitted;
            _host.FailSubmittedWrite = submitted;
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            _host.RejectWrites = _host.FailSubmittedWrite = false;
            Assert.Equal(first, Appearance.GameLook(P));
            Assert.Equal(pick.Hair, Appearance.Of(P)!.Hair);

            var expected = pick;
            if (editSlot)
            {
                // The slot edit can write the hairstyle's base before the colours arrive.
                Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Feet, new(ModFeet), "BodyParts.Wear"));
                Assert.Equal(first with { Hair = game.Hair }, Appearance.GameLook(P));
                expected = pick.WithPart(BodyPartSlot.Feet, new(ModFeet));
            }
            else
            {
                // The mod hairstyle masks the one remaining difference in the component.
                Assert.Equal(pick, Appearance.Of(P));
                Assert.Equal(first with { Hair = game.Hair }, game);
            }
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
            SameParts(expected.Parts, _host.Store[Key]);
            Assert.Equal(expected, Appearance.Of(P));
            Assert.Equal(game, Appearance.GameLook(P));
            Vanilla(CharacterLook.Decode(game.Encode()));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void A_late_preset_update_cannot_replace_a_newer_server_preset_after_a_failed_write(bool submitted, bool partial, bool samePreset)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            CharacterEditor.SetDraft(original.WithPreset(new(Tiefling)));
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            _host.RejectWrites = !submitted;
            _host.FailSubmittedWrite = submitted;
            AppearanceRuntime.Pump(1);
            _host.RejectWrites = _host.FailSubmittedWrite = false;
            Assert.Equal(original, Appearance.GameLook(P));

            // The server either restores the original game preset or deliberately
            // chooses the mod preset with its own hairstyle and proportions.
            var newer = samePreset
                ? original.WithPreset(new(Tiefling)) with { Hair = original.Hair, NewProportions = !game.NewProportions }
                : original;
            newer = newer.WithPart(BodyPartSlot.Feet, new(ModFeet));
            Assert.True(Appearance.Set(P, newer));
            Assert.Equal(newer, Appearance.Of(P));
            var chosen = samePreset ? game with { Hair = original.Hair, NewProportions = !game.NewProportions } : original;
            Assert.Equal(chosen, Appearance.GameLook(P));
            if (partial)
            {
                _host.Setups[P.Value] = Component(FirstBarberStep(chosen, game));
                AppearanceRuntime.Pump(1);
                Assert.Equal(newer, Appearance.Of(P));
            }
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            Assert.Equal(newer, Appearance.Of(P));
            Assert.Equal(chosen, Appearance.GameLook(P));
            SameParts(newer.Parts, _host.Store[Key]);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_late_preset_update_keeps_a_handler_edit_already_applied_by_the_first_step(bool submitted)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            var pick = original.WithPreset(new(Tiefling));
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            var first = FirstBarberStep(original, game);
            Assert.NotEqual(game, first);
            var accepted = first with { Preset = pick.Preset, Parts = pick.Parts };
            _handler = e => { if (e.Source == LookChangeSource.Barber) e.Look = accepted; };
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            _host.RejectWrites = !submitted;
            _host.FailSubmittedWrite = submitted;
            AppearanceRuntime.Pump(1);
            _host.RejectWrites = _host.FailSubmittedWrite = false;
            _handler = null;
            _host.Setups[P.Value] = Component(first);
            AppearanceRuntime.Pump(1);
            Assert.Equal(accepted, Appearance.Of(P));
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            Assert.Equal(accepted, Appearance.Of(P));
            Assert.Equal(first, Appearance.GameLook(P));
            SameParts(accepted.Parts, _host.Store[Key]);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_retry_of_the_first_barber_step_cannot_reverse_a_hosted_decision(bool early, bool cancel)
    {
        RegisterRaces();
        var original = Game(0).Look;
        Spawn(original);
        var previous = original.WithPart(BodyPartSlot.Feet, new(ModFeet));
        Assert.True(Appearance.Set(P, previous));
        var editor = OpenHostedBarber(original);
        try
        {
            var changed = new List<CharacterLookChangedEvent>();
            using var sub = Events.On<CharacterLookChangedEvent>(changed.Add);
            var pick = original.WithPreset(new(Tiefling)) with { NewProportions = !original.NewProportions };
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            // A voice or proportions edit enables Apply. While knowledge is pending, the
            // game repeats the first four fields even if the seven others already match.
            Assert.Equal(game, FirstBarberStep(original, game));
            var accepted = pick with { NewProportions = original.NewProportions };
            _handler = e =>
            {
                if (e.Source != LookChangeSource.Barber || e.Look.Preset.Value != Tiefling) return;
                if (cancel) e.Cancel();
                else e.Look = accepted;
            };
            if (early)
            {
                _host.Setups[P.Value] = Component(game);
                AppearanceRuntime.Pump(1);
            }
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            CharacterEditorRuntime.OnServiceTick(default);
            for (var i = 0; i < 2; i++)
            {
                _host.Setups[P.Value] = Component(FirstBarberStep(_host.GameLook(P.Value), game));
                AppearanceRuntime.Pump(1);
            }
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
            Assert.Equal(cancel ? 0 : 1, changed.Count(e => e.Source == LookChangeSource.Barber));
            Assert.Equal(cancel ? previous : accepted, Appearance.Of(P));
            Assert.Equal(original, Appearance.GameLook(P));
            SameParts((cancel ? previous : accepted).Parts, _host.Store[Key]);

            // The very same bytes in another opening are a new choice.
            _handler = null;
            editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", original);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "", game);
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            Assert.Equal(game, Appearance.GameLook(P));
            Assert.Equal(2, _changing.Count(e => e.Source == LookChangeSource.Barber));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData("open", false)]
    [InlineData("open", true)]
    [InlineData("finish", false)]
    [InlineData("finish", true)]
    [InlineData("late", false)]
    [InlineData("late", true)]
    [InlineData("pending", false)]
    [InlineData("pending", true)]
    public void A_partial_preset_over_a_failed_style_correction_keeps_one_decision_and_only_allowed_styles(string timing, bool cancel)
    {
        RegisterRaces();
        var original = Game(0).Look;
        Spawn(original);
        var previous = original.WithPart(BodyPartSlot.Feet, new(ModFeet));
        Assert.True(Appearance.Set(P, previous));
        const uint lockedHair = 0x7e5e7901;
        ModLooks.Register(new ModStyle("races", "locked", lockedHair, LookItemKind.Hair, original.Hair.Value, [], null, LookUnlock.ModOnly));
        var raw = original with { Hair = new(lockedHair) };
        _host.Setups[P.Value] = Component(raw);
        _handler = e => e.Look = Game(1).Look;
        _host.RejectWrites = true;
        AppearanceRuntime.Pump(1);
        Assert.Equal(raw, Appearance.GameLook(P));
        Assert.Equal(previous, Appearance.Of(P));
        _changing.Clear();
        var editor = OpenHostedBarber(raw);
        try
        {
            var changed = new List<CharacterLookChangedEvent>();
            using var sub = Events.On<CharacterLookChangedEvent>(changed.Add);
            var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id;
            var pick = raw.WithPreset(new(Tiefling)) with { Skin = skin, NewProportions = !original.NewProportions };
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            var first = FirstBarberStep(raw, game);
            _handler = e => { if (cancel && e.Look.Preset.Value == Tiefling) e.Cancel(); };
            if (timing is "open" or "finish") _host.Setups[P.Value] = Component(first);
            if (timing == "open")
            {
                AppearanceRuntime.Pump(1);
                Assert.Equal(previous, Appearance.Of(P));
            }
            if (timing == "pending")
            {
                _host.RejectWrites = false;
                _host.HeldWrite = new();
            }
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            CharacterEditorRuntime.OnServiceTick(default);
            if (timing is "late" or "pending")
            {
                _host.Setups[P.Value] = Component(first);
                AppearanceRuntime.Pump(1);
            }
            if (_host.HeldWrite is { } response)
            {
                // Failure arrives after the component changed. Only the original
                // input belongs to the failed write, the first step still counts.
                response.SetResult(false);
                _host.HeldWrite = null;
                _host.RejectWrites = true;
                AppearanceRuntime.Pump(1);
            }
            _host.RejectWrites = false;
            _handler = null;
            var allowed = cancel ? previous : pick with { Skin = original.Skin };
            Assert.Equal(allowed, Appearance.Of(P));
            Assert.Equal(0u, _host.Store[Key].Hair);
            SameParts(allowed.Parts, _host.Store[Key]);
            _host.Setups[P.Value] = Component(game);
            Assert.Equal(cancel ? previous : pick, Appearance.Of(P));
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
            Assert.Equal(cancel ? 0 : 1, changed.Count(e => e.Source == LookChangeSource.Barber));
            Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Chest, new(OtherChest), "BodyParts.Wear"));
            Assert.Equal(0u, _host.Store[Key].Hair);
            Vanilla(_host.GameLook(P.Value));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replacing_a_preset_at_join_cannot_grant_a_refused_game_hairstyle_on_a_later_part_edit(bool submitted)
    {
        RegisterRaces();
        var original = Game(1).Look;
        const uint lockedHair = 0x7e5e7901;
        ModLooks.Register(new ModStyle("races", "locked", lockedHair, LookItemKind.Hair, original.Hair.Value, [], null, LookUnlock.ModOnly));
        _handler = e => e.Look = e.Look.WithPreset(new(Tiefling));
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        Spawn(original with { Hair = new(lockedHair) });
        _handler = null;
        _host.RejectWrites = _host.FailSubmittedWrite = false;
        Assert.Equal(lockedHair, Appearance.GameLook(P)!.Hair.Value);
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Head, new(Horns), "BodyParts.Wear"));
        Assert.Equal(0u, _host.Store[Key].Hair);
        Assert.Equal(original.Hair, Appearance.Of(P)!.Hair);
        Vanilla(_host.GameLook(P.Value));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Replacing_a_preset_cannot_grant_a_refused_game_hairstyle_when_the_write_fails(bool hosted, bool submitted)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var previous = original.WithPart(BodyPartSlot.Feet, new(ModFeet));
        Assert.True(Appearance.Set(P, previous));
        const uint lockedHair = 0x7e5e7901;
        ModLooks.Register(new ModStyle("races", "locked", lockedHair, LookItemKind.Hair, Game(0).Hair.Value, [], null, LookUnlock.ModOnly));
        var editor = OpenHostedBarber(original);
        try
        {
            if (hosted) CharacterEditor.SetDraft(original.WithPreset(new(Tiefling)));
            var incoming = Game(0).Look with { Hair = new(lockedHair) };
            editor.DraftSetup = Component(incoming);
            _host.Setups[P.Value] = Component(incoming);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            _handler = e => { if (e.Source == LookChangeSource.Barber) e.Look = e.Old!; };
            _host.RejectWrites = !submitted;
            _host.FailSubmittedWrite = submitted;
            AppearanceRuntime.Pump(1);
            _host.RejectWrites = _host.FailSubmittedWrite = false;
            _handler = null;
            Assert.Equal(incoming, Appearance.GameLook(P));
            Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Head, new(Horns), "BodyParts.Wear"));
            Assert.Equal(0u, _host.Store[Key].Hair);
            Assert.Equal(original.Hair, Appearance.Of(P)!.Hair);
            Assert.Equal(original.Preset, Appearance.Of(P)!.Preset);
            SameParts(previous.WithPart(BodyPartSlot.Head, new(Horns)).Parts, _host.Store[Key]);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
            Vanilla(_host.GameLook(P.Value));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replacing_a_preset_sharing_the_current_base_decides_the_arrived_update_once_on_failure(bool submitted)
    {
        RegisterRaces();
        var original = Game(0).Look;
        Spawn(original);
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id;
        var editor = OpenHostedBarber(original);
        try
        {
            CharacterEditor.SetDraft(original.WithPreset(new(Tiefling)) with { Skin = skin });
            _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            _handler = e => { if (e.Source == LookChangeSource.Barber) e.Look = Game(1).Look; };
            _host.RejectWrites = !submitted;
            _host.FailSubmittedWrite = submitted;
            AppearanceRuntime.Pump(1);
            _host.RejectWrites = _host.FailSubmittedWrite = false;
            _handler = null;
            Assert.Equal(original.Preset, Appearance.Of(P)!.Preset);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Canceling_a_barber_preset_does_not_announce_an_applied_change_on_undo_failure(bool submitted)
    {
        RegisterRaces();
        var original = Game(0).Look.WithPreset(new(Tiefling));
        Spawn(Game(0).Look);
        Assert.True(Appearance.Set(P, original));
        var changed = new List<CharacterLookChangedEvent>();
        using var sub = Events.On<CharacterLookChangedEvent>(changed.Add);
        _handler = e => e.Cancel();
        _host.Setups[P.Value] = Component(Game(1).Look);
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        AppearanceRuntime.Pump(1);
        Assert.Equal(original, Appearance.Of(P));
        Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        Assert.Empty(changed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Hosted_preset_decision_covers_both_steps_of_a_late_game_update(bool cancel)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var previous = original.WithPart(BodyPartSlot.Feet, new(ModFeet));
        Assert.True(Appearance.Set(P, previous));
        var pick = original.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head);
        var (game, draft) = AppearanceRuntime.Split(pick, original);
        if (cancel) _handler = e => e.Cancel();
        _host.FailSubmittedWrite = true;
        AppearanceRuntime.ApplyBarberDraft(P, draft, game);
        _host.FailSubmittedWrite = false;
        _handler = null;
        var first = FirstBarberStep(original, game);
        _host.Setups[P.Value] = Component(first);
        AppearanceRuntime.Pump(1);
        SameParts(cancel ? previous.Parts : pick.Parts, _host.Store.GetValueOrDefault(Key));
        _host.Setups[P.Value] = Component(game);
        Assert.Equal(cancel ? previous : pick, Appearance.Of(P));
        Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Hosted_preset_keeps_parts_but_only_the_game_pick_needs_a_style_unlock(bool stagedStyle, bool late)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        const uint lockedHair = 0x7e5e7901;
        ModLooks.Register(new ModStyle("races", "locked", lockedHair, LookItemKind.Hair, Game(0).Hair.Value, [], null, LookUnlock.ModOnly));
        var pick = original.WithPreset(new(Tiefling));
        var editor = OpenHostedBarber(original);
        try
        {
            CharacterEditor.SetDraft(stagedStyle ? pick with { Hair = new(lockedHair) } : pick);
            // The game lists mod hairstyles. A later tile choice comes through
            // the setup, unlike a mod's explicit grant in the staged layer.
            if (!stagedStyle) editor.DraftSetup = Component(Game(0).Look with { Hair = new(lockedHair) });
            if (!late) _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            AppearanceRuntime.Pump(1);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            _host.FailSubmittedWrite = late;
            AppearanceRuntime.Pump(1);
            _host.FailSubmittedWrite = false;
            if (late) _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            var expected = pick with { Hair = stagedStyle ? new(lockedHair) : original.Hair };
            Assert.Equal(expected, Appearance.Of(P));
            Assert.Equal(expected, Assert.Single(_changing, e => e.Source == LookChangeSource.Barber).Look);
            SameParts(pick.Parts, _host.Store[Key]);
            Vanilla(_host.GameLook(P.Value));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Hosted_preset_uses_the_arrived_base_when_the_game_drops_the_style_fields(bool cancel, bool submitted)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var previous = original.WithPart(BodyPartSlot.Feet, new(ModFeet));
        Assert.True(Appearance.Set(P, previous));
        var pick = original.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head);
        var (game, draft) = AppearanceRuntime.Split(pick, original);
        var first = FirstBarberStep(original, game);
        _host.Setups[P.Value] = Component(first);
        if (cancel) _handler = e => e.Cancel();
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        AppearanceRuntime.ApplyBarberDraft(P, draft, game);
        _host.RejectWrites = _host.FailSubmittedWrite = false;
        _handler = null;
        AppearanceRuntime.Pump(1);
        var expected = cancel ? previous : first with { Preset = pick.Preset, Parts = pick.Parts };
        Assert.Equal(first, Appearance.GameLook(P));
        Assert.Equal(expected, Appearance.Of(P));
        SameParts(expected.Parts, _host.Store[Key]);
        Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Head, LookItemRef.None, "BodyParts.Wear"));
        Assert.Equal(cancel ? original : first, Appearance.GameLook(P));
    }

    [Fact]
    public void Hosted_preset_replacing_just_the_skin_with_the_previous_one_is_still_one_decision()
    {
        RegisterRaces();
        var original = Game(0).Look;
        Spawn(original);
        var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != original.Skin).Id;
        var pick = original.WithPreset(new(Tiefling)) with { Skin = skin };
        var (game, draft) = AppearanceRuntime.Split(pick, original);
        _handler = e => e.Look = e.Look with { Skin = original.Skin };
        Assert.True(AppearanceRuntime.ApplyBarberDraft(P, draft, game));
        _handler = null;
        _host.Setups[P.Value] = Component(game);
        Assert.Equal(pick with { Skin = original.Skin }, Appearance.Of(P));
        Assert.Equal(original, Appearance.GameLook(P));
        Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Hosted_preset_waits_for_finish_when_the_game_updates_during_close(bool cancel, bool partial)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var previous = original.WithPart(BodyPartSlot.Feet, new(ModFeet));
        Assert.True(Appearance.Set(P, previous));
        var pick = original.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head);
        var editor = OpenHostedBarber(original);
        try
        {
            _handler = e =>
            {
                if (cancel && e.Source == LookChangeSource.Barber && e.Look.Preset.Value == Tiefling) e.Cancel();
            };
            CharacterEditor.SetDraft(pick);
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);

            // The server can apply the first four fields while it waits for knowledge.
            // Native FINISHED is only queued after three frames without the page.
            var first = partial ? FirstBarberStep(original, game) : game;
            _host.Setups[P.Value] = Component(first);
            AppearanceRuntime.Pump(1);
            CharacterEditorRuntime.OnServiceTick(default);
            Assert.Equal(first, Appearance.GameLook(P));
            Assert.Equal(previous, Appearance.Of(P));
            Assert.Equal(previous, _host.Store[Key].Over(original));
            _host.Setups[P.Value] = Component(game);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            CharacterEditorRuntime.OnServiceTick(default);
            var expected = cancel ? previous : pick;
            Assert.Equal(expected, Appearance.Of(P));
            Assert.Equal(expected, _host.Store[Key].Over(_host.GameLook(P.Value)));
            var decision = Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
            Assert.Equal(previous, decision.Old);
            Assert.Equal(pick, decision.Look);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Hosted_preset_keeps_the_server_decision_when_the_game_arrives_after_a_successful_write(bool unload)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var pick = original.WithPreset(new(Tiefling)).WithoutPart(BodyPartSlot.Head);
        var editor = OpenHostedBarber(original);
        try
        {
            CharacterEditor.SetDraft(pick);
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            CharacterEditorRuntime.Pump();
            var game = CharacterLook.DecodeComponent(editor.DraftSetup);
            var skin = CharacterCatalog.SkinColors.First(c => !c.IsMod && c.Id != game.Skin).Id;
            var accepted = pick.WithPart(BodyPartSlot.Feet, new(ModFeet)) with { Skin = skin };
            _handler = e => { if (e.Source == LookChangeSource.Barber && e.Look.Preset.Value == Tiefling) e.Look = accepted; };
            if (unload) ModLooks.Forget("races");
            AppearanceRuntime.Pump(1);
            CharacterEditorRuntime.OnServiceTick(default);
            _handler = null;
            Assert.Equal(accepted, Appearance.Of(P));
            Assert.Equal(game with { Skin = skin }, Appearance.GameLook(P));
            _host.Setups[P.Value] = Component(game);
            AppearanceRuntime.Pump(1);
            Assert.Equal(accepted, Appearance.Of(P));
            Assert.Equal(game with { Skin = skin }, Appearance.GameLook(P));
            SameParts(accepted.Parts, _host.Store[Key]);
            Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
            RegisterRaces();
            AppearanceRuntime.Pump(2);
            Assert.Equal(accepted, Appearance.Of(P));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Fact]
    public void Hosted_preset_cannot_hide_an_independent_change_while_the_editor_is_open()
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var editor = OpenHostedBarber(original);
        try
        {
            CharacterEditor.SetDraft(original.WithPreset(new(Tiefling)));
            var other = Game(2).Look;
            _host.Setups[P.Value] = Component(other);
            Assert.Equal(other, Appearance.Of(P));
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, false, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            Assert.Equal(other, Appearance.Of(P));
            Assert.False(_host.Store.ContainsKey(Key));
            Assert.Equal(other, Assert.Single(_changing, e => e.Source == LookChangeSource.Barber).Look);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Fact]
    public void Hosted_preset_echo_cannot_clear_a_newer_accepted_look_after_immediate_refusal()
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var (game, draft) = AppearanceRuntime.Split(original.WithPreset(new(Tiefling)), original);
        _host.RejectWrites = true;
        Assert.False(AppearanceRuntime.ApplyBarberDraft(P, draft, game));
        _host.RejectWrites = false;
        var newer = original.WithPart(BodyPartSlot.Feet, new(ModFeet));
        Assert.True(Appearance.Set(P, newer));
        _host.Setups[P.Value] = Component(game);
        Assert.Equal(newer, Appearance.Of(P));
        Assert.Equal(newer, _host.Store[Key].Over(_host.GameLook(P.Value)));
        Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_hosted_service_tick_decides_the_whole_draft_before_the_vanilla_half(bool uiPumped)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var previous = original.WithPart(BodyPartSlot.Feet, new(ModFeet));
        Assert.True(Appearance.Set(P, previous));
        var editor = new CharacterEditorTests.FakeEditorHost
        {
            IsHosting = true, ClientWorldSession = 1, LocalPlayer = P, LocalCharacter = Key, ApplyOnHost = true,
        };
        CharacterEditorRuntime.ResetForTests(editor);
        try
        {
            _handler = e =>
            {
                if (e.Source == LookChangeSource.Barber && e.Look.Preset.Value == Tiefling) e.Cancel();
            };
            editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", original);
            CharacterEditorRuntime.Pump();
            CharacterEditor.SetDraft(original.WithPreset(new(Tiefling)));
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            _host.Setups[P.Value] = (byte[])editor.DraftSetup.Clone();
            if (uiPumped) CharacterEditorRuntime.Pump();

            // Visuals registers its service callback before the character editor.
            AppearanceRuntime.Pump(1);
            CharacterEditorRuntime.OnServiceTick(default);
            AppearanceRuntime.Pump(1);
            Assert.Equal(previous, Appearance.Of(P));
            Assert.Equal(previous, _host.Store[Key].Over(_host.GameLook(P.Value)));
            var decision = Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
            Assert.Equal(previous, decision.Old);
            SameParts(TieflingParts, decision.Look.Parts);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void A_queued_barber_preset_stays_with_its_character_when_the_player_id_is_reused(bool uiPumped, bool rejoined)
    {
        RegisterRaces();
        var game = Game(0).Look;
        _host.Visit = 1;
        Spawn(game);
        var editor = new CharacterEditorTests.FakeEditorHost
        {
            IsHosting = true, ClientWorldSession = 1, LocalPlayer = P, LocalCharacter = Key, Visit = 1, ApplyOnHost = true,
        };
        CharacterEditorRuntime.ResetForTests(editor);
        try
        {
            editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", game);
            CharacterEditorRuntime.Pump();
            CharacterEditor.SetDraft(game.WithPreset(new(Tiefling)));
            editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            if (uiPumped) CharacterEditorRuntime.Pump();
            var next = rejoined ? Key : new CharacterKey(Key.Account, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-000000000002"));
            if (rejoined) _host.Visit = editor.Visit = 2;
            _host.Keys[P.Value] = editor.LocalCharacter = next;
            AppearanceRuntime.Pump(1);
            CharacterEditorRuntime.OnServiceTick(default);
            Assert.Equal(game, Appearance.Of(P));
            Assert.False(_host.Store.ContainsKey(next));
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_barber_preset_stays_with_the_player_whose_character_becomes_known_meanwhile(bool finished)
    {
        RegisterRaces();
        var game = Game(0).Look;
        _host.Visit = 1;
        _host.Setups[P.Value] = Component(game);
        _host.PlayerList.Add(P);
        AppearanceRuntime.Pump(1);   // in game, and the world's data isn't read yet
        var editor = new CharacterEditorTests.FakeEditorHost
        {
            IsHosting = true, ClientWorldSession = 1, LocalPlayer = P, Visit = 1, ApplyOnHost = true,
        };
        CharacterEditorRuntime.ResetForTests(editor);
        try
        {
            editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", game);
            CharacterEditorRuntime.Pump();
            CharacterEditor.SetDraft(game.WithPreset(new(Tiefling)));
            if (finished)
            {
                editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
                CharacterEditorRuntime.Pump();
            }
            _host.Keys[P.Value] = editor.LocalCharacter = Key;
            if (!finished) editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            CharacterEditorRuntime.OnServiceTick(default);
            Assert.Equal(game.WithPreset(new(Tiefling)), Appearance.Of(P));
            SameParts(TieflingParts, _host.Store[Key]);
        }
        finally { CharacterEditorRuntime.ResetForTests(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_edited_hosted_draft_cannot_replay_its_discarded_base_after_a_failed_write(bool submitted)
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var previous = original.WithPart(BodyPartSlot.Feet, new(ModFeet));
        Assert.True(Appearance.Set(P, previous));
        var (game, draft) = AppearanceRuntime.Split(original.WithPreset(new(Tiefling)), original);
        _host.Setups[P.Value] = Component(game);
        _handler = e =>
        {
            if (e.Source == LookChangeSource.Barber && e.Look.Preset.Value == Tiefling) e.Look = e.Old!;
        };
        _host.RejectWrites = !submitted;
        _host.FailSubmittedWrite = submitted;
        AppearanceRuntime.ApplyBarberDraft(P, draft, game);
        _host.RejectWrites = _host.FailSubmittedWrite = false;
        AppearanceRuntime.Pump(1);
        Assert.Equal(previous.Preset, Appearance.Of(P)!.Preset);
        SameParts(previous.Parts, _host.Store.GetValueOrDefault(Key));
        Assert.Single(_changing, e => e.Source == LookChangeSource.Barber);
        Assert.True(AppearanceRuntime.WearPart(P, BodyPartSlot.Chest, new(ModChest), "BodyParts.Wear"));
        Assert.Equal(previous.Preset, Appearance.GameLook(P)!.Preset);
    }

    [Fact]
    public void A_canceled_hosted_preset_restores_the_previous_parts_when_its_game_bytes_already_landed()
    {
        RegisterRaces();
        var original = Game(1).Look;
        Spawn(original);
        var previous = original.WithPart(BodyPartSlot.Feet, new(ModFeet));
        Assert.True(Appearance.Set(P, previous));
        var (game, draft) = AppearanceRuntime.Split(previous.WithPreset(new(Tiefling)), original);
        _host.Setups[P.Value] = Component(game);
        CharacterLook? seen = null;
        _handler = e =>
        {
            if (e.Source != LookChangeSource.Barber || e.Look.Preset.Value != Tiefling) return;
            seen = Appearance.Of(P);
            e.Cancel();
        };
        Assert.False(AppearanceRuntime.ApplyBarberDraft(P, draft, game));
        AppearanceRuntime.Pump(1);
        Assert.Equal(previous, Appearance.Of(P));
        Assert.Equal(previous, seen);
        Assert.Equal(previous, Assert.Single(_changing, e => e.Source == LookChangeSource.Barber).Old);
        Assert.Equal(previous, _host.Store[Key].Over(_host.GameLook(P.Value)));
    }

    [Fact]
    public void Reapplying_the_same_preset_in_a_barber_draft_replaces_even_removed_and_omitted_slots()
    {
        RegisterRaces();
        Spawn(Game(0).Look);
        var desired = Game(0).Look.WithPreset(new(Tiefling));
        Assert.True(Appearance.Set(P, desired.WithPart(BodyPartSlot.Feet, new(ModFeet))));
        var actualDraft = desired.WithoutPart(BodyPartSlot.Head);
        var (game, draft) = AppearanceRuntime.Split(actualDraft, Game(0).Look);
        Assert.True(AppearanceRuntime.ApplyBarberDraft(P, draft, game));
        Assert.Equal(actualDraft, Appearance.Of(P));
        SameParts(actualDraft.Parts, _host.Store[Key]);
    }

    [Fact]
    public void A_locked_preset_already_granted_by_a_mod_does_not_let_the_barber_reset_its_parts()
    {
        RegisterRaces();
        Spawn(Game(0).Look);
        var held = Game(0).Look.WithPreset(new(Locked)).WithoutParts().WithPart(BodyPartSlot.Head, new(Horns));
        Assert.True(Appearance.Set(P, held));
        _host.Setups[P.Value] = Component(held);
        AppearanceRuntime.Pump(1);
        Assert.Equal(held, Appearance.Of(P));
        SameParts(held.Parts, _host.Store[Key]);
        Vanilla(_host.GameLook(P.Value));
    }

    [Fact]
    public void An_editor_draft_of_a_preset_hands_its_parts_to_the_host_and_keeps_the_size()
    {
        RegisterRaces();
        var size = BodyShape.Uniform(1.15f);
        var heldGame = Game(1).Look;
        var held = new LookOverlayValue
        {
            Parts = new(StringComparer.OrdinalIgnoreCase) { ["Feet"] = ModFeet },
            Shape = LookShapeValue.From(size),
        };

        // a mod's tab drafts the preset (WithPreset on the editor's look, which has the game's bytes only)
        var (draftGame, draft) = AppearanceRuntime.Split(heldGame.WithPreset(new CharacterPresetRef(Tiefling)), heldGame);
        var look = AppearanceRuntime.BarberDraftLook(held, heldGame, draft, draftGame);
        Assert.Equal(new CharacterPresetRef(Tiefling), look.Preset);
        SameParts(TieflingParts, look.Parts);
        Assert.Equal(size, look.Shape);

        // the same preset held, a draft of one slot: that slot changes, the preset's other parts stay
        var stored = AppearanceRuntime.Split(look, draftGame).Overlay;
        var (g2, oneSlot) = AppearanceRuntime.Split(draftGame.WithPart(BodyPartSlot.Chest, new LookItemRef(OtherChest)), draftGame);
        var after = AppearanceRuntime.BarberDraftLook(stored, draftGame, oneSlot, g2);
        SameParts(new Dictionary<BodyPartSlot, LookItemRef>(TieflingParts) { [BodyPartSlot.Chest] = new(OtherChest) }, after.Parts);
        Assert.Equal(new CharacterPresetRef(Tiefling), after.Preset);
        Assert.Equal(size, after.Shape);
    }
}
