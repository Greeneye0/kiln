// SPDX-License-Identifier: MIT
// Custom humanoid body parts (0.2.0-dev.33.18, experimental KILNX037, char-3-parts):
// VisualSlot.BodyHead..BodyFeet (13..25), kiln:visuals4 wire format & downgrades, CharacterLook.Parts,
// CharacterCatalog.AllParts/Parts/FindPart + mod part registration, Appearance split/overlay/barber/villager
// DrawPart semantics, and ProfileLooks "parts" resolution + carried overlay commit.
using Kiln;
using Xunit;

namespace VisualsTests;

#pragma warning disable KILNX037 // experimental character editor & body part APIs under test

[Collection("VisualsRuntime")]
public sealed class BodyPartsTests : IDisposable
{
    private sealed class FakeLookHost : IAppearanceHost
    {
        public readonly List<EntityId> PlayerList = [];
        public readonly Dictionary<uint, byte[]> Setups = new();
        public readonly Dictionary<uint, CharacterKey> Keys = new();
        public readonly Dictionary<CharacterKey, LookOverlayValue> Store = new();
        public readonly List<(uint Entity, VisualSlot Slot, uint Item)> Draws = [];
        public readonly List<(uint Entity, VisualSlot Slot, LookPartDraw Draw)> PartDraws = [];
        public readonly List<string> Logs = [];

        public IReadOnlyList<EntityId> Players => PlayerList;
        public bool Exists(EntityId entity) => Setups.ContainsKey(entity.Value);
        public byte[]? ReadSetup(EntityId entity) => Setups.TryGetValue(entity.Value, out var b) ? (byte[])b.Clone() : null;

        public Task<bool>? WriteSetup(EntityId entity, byte[] setup)
        {
            if (!Setups.ContainsKey(entity.Value) || setup.Length != CharacterLook.ComponentSize) return null;
            Setups[entity.Value] = (byte[])setup.Clone();
            return Task.FromResult(true);
        }

        public (CharacterKey Key, ulong Visit) IdentityOf(EntityId entity) => (Keys.GetValueOrDefault(entity.Value), 0);
        public LookOverlayValue? LoadOverlay(CharacterKey character) => Store.TryGetValue(character, out var v) ? v.Copy() : null;

        public void SaveOverlay(CharacterKey character, LookOverlayValue? value)
        {
            if (value is null || value.IsEmpty) Store.Remove(character);
            else Store[character] = value.Copy();
        }

        public void Draw(EntityId entity, VisualSlot slot, VisualOverride? entry) => Draws.Add((entity.Value, slot, entry?.Item?.Value ?? 0));
        public void DrawShape(EntityId entity, BodyShape? shape) { }
        public void ClearShapes() { }
        public void ApplyPhysics(EntityId entity, BodyShape? shape) { }
        public void ClearPhysics() { }
        public void DrawPart(EntityId entity, VisualSlot slot, LookPartDraw draw) => PartDraws.Add((entity.Value, slot, draw));
        public void Log(LogLevel level, string text) => Logs.Add($"{level}: {text}");

        public CharacterLook GameLook(uint entity) => CharacterLook.DecodeComponent(Setups[entity]);
    }

    private readonly VisualsRuntimeTests.MockVisualsHost _visuals = new();
    private readonly FakeLookHost _lookHost = new();
    private readonly List<CharacterLookChangingEvent> _changing = [];
    private readonly List<CharacterLookChangedEvent> _changed = [];
    private readonly List<IDisposable> _subs = [];
    private readonly Action<CharacterKey, LookOverlayValue?> _oldSaveOverlay;
    private readonly Func<CharacterKey, LookOverlayValue?> _oldLoadOverlay;
    private Action<CharacterLookChangingEvent>? _handler;

    private static readonly EntityId P = new(10);
    private static readonly CharacterKey Key = new(7, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"));
    private static readonly Color Copper = new(0xb8, 0x73, 0x33);
    private const uint ModChest = 0x51a0c001, ModHands = 0x51a0c002, ModBrow = 0x51a0c003, ModHair = 0x51a0c004;

    public BodyPartsTests()
    {
        _oldSaveOverlay = ProfileLooks.SaveOverlay;
        _oldLoadOverlay = ProfileLooks.LoadOverlay;
        CharacterCatalog.ResetForTests();
        VisualsRuntime.Reset(_visuals);
        VisualsRuntime.TickThreadCheckOverride = () => true;
        VisualsRuntime.CallerOwnerOverride = () => 100;
        AppearanceRuntime.Reset(_lookHost);
        _subs.Add(Events.On<CharacterLookChangingEvent>(e =>
        {
            _changing.Add(e);
            _handler?.Invoke(e);
        }));
        _subs.Add(Events.On<CharacterLookChangedEvent>(_changed.Add));
    }

    public void Dispose()
    {
        ProfileLooks.SaveOverlay = _oldSaveOverlay;
        ProfileLooks.LoadOverlay = _oldLoadOverlay;
        foreach (var s in _subs) s.Dispose();
        AppearanceRuntime.Reset();
        VisualsRuntime.Reset();
        CharacterCatalog.ResetForTests();
    }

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
        _lookHost.Setups[e.Value] = Component(look);
        if (player)
        {
            _lookHost.PlayerList.Add(e);
            _lookHost.Keys[e.Value] = Key;
        }
    }

    // ---- VisualSlot body-part slots & validation ----

    [Fact]
    public void Body_part_slots_take_item_and_hide_only_and_reject_colors_dyes_and_preserve_anim()
    {
        for (var i = (int)VisualSlot.BodyHead; i <= (int)VisualSlot.BodyFeet; i++)
        {
            var slot = (VisualSlot)i;
            Assert.True(VisualsNative.IsBodyPartSlot((uint)slot));
            var show = VisualsNative.ToNative(P, VisualOverride.Show(slot, new ItemId(0x1234), flags: VisualOverrideFlags.ApplyWhenEmpty),
                localPreview: false, "test");
            Assert.Equal((uint)slot, show.Slot);
            Assert.Equal(VisualsNative.ModeItem, show.Mode);
            Assert.Equal(0x1234u, show.ItemId);
            Assert.Equal(VisualsNative.FlagApplyWhenEmpty, show.Flags);

            var hide = VisualsNative.ToNative(P, VisualOverride.Hide(slot), localPreview: false, "test");
            Assert.Equal(VisualsNative.ModeHide, hide.Mode);

            var clear = VisualsNative.ToNative(P, VisualOverride.Clear(slot), localPreview: false, "test");
            Assert.Equal(VisualsNative.ModeNone, clear.Mode);

            Assert.Throws<ArgumentException>(() => VisualsNative.ToNative(P, VisualOverride.Recolor(slot, VisualColors.All(Copper)), false, "test"));
            Assert.Throws<ArgumentException>(() => VisualsNative.ToNative(P, VisualOverride.Show(slot, new ItemId(1), dye: new ItemId(2)), false, "test"));
            Assert.Throws<ArgumentException>(() => VisualsNative.ToNative(P, VisualOverride.Show(slot, new ItemId(1), flags: VisualOverrideFlags.ClearDye), false, "test"));
            Assert.Throws<ArgumentException>(() => VisualsNative.ToNative(P, VisualOverride.Show(slot, new ItemId(1), flags: VisualOverrideFlags.PreserveAnimationSets), false, "test"));
        }
        Assert.False(VisualsNative.IsBodyPartSlot((uint)VisualSlot.Hair));
        Assert.False(VisualsNative.IsBodyPartSlot((uint)VisualSlot.Beard));
        Assert.Equal(26, VisualsNative.SlotCount);
    }

    [Fact]
    public void Body_part_overrides_need_BodyPartsAvailable_and_support_local_preview_for_slots_13_to_25()
    {
        Assert.True(Visuals.BodyPartsAvailable);
        _visuals.V4Peers = true;
        _visuals.V3Peers = true;

        Visuals.Set(P, VisualOverride.Show(VisualSlot.BodyChest, new ItemId(ModChest), flags: VisualOverrideFlags.ApplyWhenEmpty));
        var eff = Visuals.Effective(P, VisualSlot.BodyChest)!.Value;
        Assert.Equal(new ItemId(ModChest), eff.Item);
        Assert.Equal(VisualOverrideFlags.ApplyWhenEmpty, eff.Flags);

        // Delta reaches v4 peers only; v1/v2/v3 peers do not receive body-part slots.
        var (msgId, body) = Assert.Single(_visuals.BroadcastMessagesV4);
        Assert.Equal(VisualsWire.MsgDelta, msgId);
        Assert.True(VisualsWire.TryDecodeDelta(body, VisualsWire.MaxMessageBytes, out var decoded));
        var entry = Assert.Single(decoded!);
        Assert.Equal((uint)VisualSlot.BodyChest, entry.Slot);
        Assert.Equal(ModChest, entry.ItemId);
        Assert.Empty(_visuals.BroadcastMessages);
        Assert.Empty(_visuals.BroadcastMessagesV2);
        Assert.Empty(_visuals.BroadcastMessagesV3);

        // Local preview works on slots >= 13 (tests 32-bit PreviewOwnerMasks).
        Visuals.SetLocalPreview(VisualOverride.Show(VisualSlot.BodyFeet, new ItemId(ModHands)));
        Assert.Equal(new ItemId(ModHands), Visuals.Effective(P, VisualSlot.BodyFeet)!.Value.Item);
        Visuals.ClearLocalPreview(VisualSlot.BodyFeet);
        Assert.Null(Visuals.Effective(P, VisualSlot.BodyFeet));

        // Capability gate: disabling visuals.body_parts rejects BodyChest/BodyEyeBrow but allows Hair/Head.
        _visuals.BodyPartsAvailable = false;
        Assert.False(Visuals.BodyPartsAvailable);
        var ex = Assert.Throws<KilnUnavailableException>(() =>
            Visuals.Set(P, VisualOverride.Show(VisualSlot.BodyEyeBrow, new ItemId(ModBrow), flags: VisualOverrideFlags.ApplyWhenEmpty)));
        Assert.Equal(Visuals.BodyPartsCapability, ex.Capability);
        Visuals.Set(P, VisualOverride.Show(VisualSlot.Hair, new ItemId(ModHair)));
        Assert.Equal(new ItemId(ModHair), Visuals.Effective(P, VisualSlot.Hair)!.Value.Item);
    }

    // ---- kiln:visuals4 wire format & downgrades ----

    private static VisualsWireEntity FullEntity(uint id) => new(
        id,
        (1u << (int)VisualSlot.Head) | (1u << (int)VisualSlot.Skin) | (1u << (int)VisualSlot.BodyChest) | (1u << (int)VisualSlot.BodyFeet),
        [
            new((byte)VisualSlot.Head, (byte)VisualsNative.ModeHide, 0, 0, 0),
            new((byte)VisualSlot.Skin, (byte)VisualsNative.ModeKeep, (byte)VisualsNative.FlagColors, 0, 0,
                VisualsNative.ColorsData.From(VisualColors.All(Copper)) with { Color1 = 0, Color2 = 0 }),
            new((byte)VisualSlot.BodyChest, (byte)VisualsNative.ModeItem, (byte)VisualsNative.FlagApplyWhenEmpty, ModChest, 0),
            new((byte)VisualSlot.BodyFeet, (byte)VisualsNative.ModeHide, 0, 0, 0),
        ]);

    [Fact]
    public void Format_4_snapshot_round_trips_32_bit_mask_and_downgrades_cleanly_for_older_peers()
    {
        var ent = FullEntity(42);
        var v4 = Assert.Single(VisualsWire.EncodeSnapshotChunks([ent], VisualsWire.MaxMessageBytes, VisualsWire.FormatVersionV4));
        Assert.Equal(VisualsWire.FormatVersionV4, v4[0]);
        Assert.True(VisualsWire.TryDecodeSnapshot(v4, VisualsWire.MaxMessageBytes, out var reset, out var entries, out var colors));
        Assert.True(reset);
        Assert.Equal(
            [(uint)VisualSlot.Head, (uint)VisualSlot.Skin, (uint)VisualSlot.BodyChest, (uint)VisualSlot.BodyFeet],
            entries!.Select(e => e.Slot).ToArray());
        Assert.Equal(ModChest, entries[2].ItemId);
        Assert.Equal(VisualsNative.FlagApplyWhenEmpty, entries[2].Flags);
        Assert.Equal(VisualsNative.ModeHide, entries[3].Mode);
        Assert.Equal(VisualsNative.ColorsData.Keen(Copper), colors![1].Color0);

        // v3 keeps Head + Skin, drops BodyChest + BodyFeet.
        var v3 = Assert.Single(VisualsWire.EncodeSnapshotChunks([ent], VisualsWire.MaxMessageBytes, VisualsWire.FormatVersionV3));
        Assert.True(VisualsWire.TryDecodeSnapshot(v3, VisualsWire.MaxMessageBytes, out _, out var e3));
        Assert.Equal([(uint)VisualSlot.Head, (uint)VisualSlot.Skin], e3!.Select(e => e.Slot).ToArray());

        // v2 and v1 keep Head only.
        foreach (var ver in new[] { VisualsWire.FormatVersionV2, VisualsWire.FormatVersion })
        {
            var old = Assert.Single(VisualsWire.EncodeSnapshotChunks([ent], VisualsWire.MaxMessageBytes, ver));
            Assert.True(VisualsWire.TryDecodeSnapshot(old, VisualsWire.MaxMessageBytes, out _, out var eOld));
            Assert.Equal((uint)VisualSlot.Head, Assert.Single(eOld!).Slot);
        }

        // Body-part-only entity turns into an empty reset snapshot for v3/v2/v1.
        var partOnly = new VisualsWireEntity(99, 1u << (int)VisualSlot.BodyHands,
            [new((byte)VisualSlot.BodyHands, (byte)VisualsNative.ModeHide, 0, 0, 0)]);
        var v3Empty = Assert.Single(VisualsWire.EncodeSnapshotChunks([partOnly], VisualsWire.MaxMessageBytes, VisualsWire.FormatVersionV3));
        Assert.True(VisualsWire.TryDecodeSnapshot(v3Empty, VisualsWire.MaxMessageBytes, out var r3, out var none3));
        Assert.True(r3);
        Assert.Null(none3);

        // Join snapshots route v4 vs v3 peers by negotiated channel version.
        Visuals.Set(P, [
            VisualOverride.Show(VisualSlot.BodyChest, new ItemId(ModChest)),
            VisualOverride.Hide(VisualSlot.Beard),
            VisualOverride.Hide(VisualSlot.Head),
        ]);
        var p4 = new object();
        var p3 = new object();
        _visuals.PeerVersions[p4] = VisualsWire.FormatVersionV4;
        _visuals.PeerVersions[p3] = VisualsWire.FormatVersionV3;
        VisualsRuntime.SendSnapshotToPeer(p4);
        VisualsRuntime.SendSnapshotToPeer(p3);
        Assert.Equal([VisualsWire.FormatVersionV4, VisualsWire.FormatVersionV3], _visuals.PeerMessageVersions);
        Assert.True(VisualsWire.TryDecodeSnapshot(_visuals.PeerMessages[0].Body, VisualsWire.MaxMessageBytes, out _, out var s4));
        Assert.True(VisualsWire.TryDecodeSnapshot(_visuals.PeerMessages[1].Body, VisualsWire.MaxMessageBytes, out _, out var s3));
        Assert.Contains(s4!, e => e.Slot == (uint)VisualSlot.BodyChest);
        Assert.DoesNotContain(s3!, e => e.Slot == (uint)VisualSlot.BodyChest);
    }

    [Fact]
    public void Decoders_reject_body_part_slots_in_v3_and_malformed_v4_frames()
    {
        // Slot 13 (BodyHead) is rejected in v3, accepted in v4.
        byte[] delta = [3, 0, 1, 0, 10, 0, 0, 0, (byte)VisualSlot.BodyHead, (byte)VisualsNative.ModeHide, 0];
        Assert.False(VisualsWire.TryDecodeDelta(delta, VisualsWire.MaxMessageBytes, out _));
        delta[0] = 4;
        Assert.True(VisualsWire.TryDecodeDelta(delta, VisualsWire.MaxMessageBytes, out _));

        // Slot >= 26 is rejected in v4.
        delta[8] = (byte)VisualsNative.SlotCount;
        Assert.False(VisualsWire.TryDecodeDelta(delta, VisualsWire.MaxMessageBytes, out _));

        // Colors on a body-part slot are rejected in v4.
        byte[] bodyColors = [4, 0, 1, 0, 10, 0, 0, 0, (byte)VisualSlot.BodyChest, (byte)VisualsNative.ModeKeep, (byte)VisualsNative.FlagColors,
            1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        Assert.False(VisualsWire.TryDecodeDelta(bodyColors, VisualsWire.MaxMessageBytes, out _));

        // Snapshot v4 mask bit >= 26 is rejected.
        var snap = Assert.Single(VisualsWire.EncodeSnapshotChunks([FullEntity(42)], VisualsWire.MaxMessageBytes, VisualsWire.FormatVersionV4));
        var bad = (byte[])snap.Clone();
        bad[VisualsWire.HeaderBytes + 7] |= 0x04; // bit 26
        Assert.False(VisualsWire.TryDecodeSnapshot(bad, VisualsWire.MaxMessageBytes, out _, out _));
    }

    // ---- CharacterLook.Parts ----

    [Fact]
    public void CharacterLook_parts_are_value_compared_route_hair_and_beard_and_clear_on_WithPreset()
    {
        var p1 = Preset(0);
        var p2 = Preset(1);
        var a = p1.Look.WithPart(BodyPartSlot.Chest, new LookItemRef(ModChest)).WithPart(BodyPartSlot.Hands, LookItemRef.None);
        var b = p1.Look.WithPart(BodyPartSlot.Hands, LookItemRef.None).WithPart(BodyPartSlot.Chest, new LookItemRef(ModChest));

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.Equal(new LookItemRef(ModChest), a.Part(BodyPartSlot.Chest));
        Assert.Equal(LookItemRef.None, a.Part(BodyPartSlot.Hands));
        Assert.Null(a.Part(BodyPartSlot.Feet));
        Assert.Equal(2, a.Parts.Count);
        Assert.Contains("2 custom parts", a.DisplayName);

        // Hair and Beard route to the Hair / Beard properties and stay out of Parts.
        var withHair = a.WithPart(BodyPartSlot.Hair, new LookItemRef(ModHair));
        Assert.Equal(new LookItemRef(ModHair), withHair.Hair);
        Assert.Equal(new LookItemRef(ModHair), withHair.Part(BodyPartSlot.Hair));
        Assert.Equal(2, withHair.Parts.Count);
        Assert.Equal(p1.Hair, withHair.WithoutPart(BodyPartSlot.Hair).Hair);

        // WithoutPart / WithoutParts / WithPreset clear parts cleanly.
        var one = a.WithoutPart(BodyPartSlot.Hands);
        Assert.Single(one.Parts);
        Assert.NotEqual(a, one);
        Assert.Empty(a.WithoutParts().Parts);
        Assert.Empty(a.WithPreset(p2.Id).Parts);

        // Invalid slot or placing Hair/Beard directly into Parts throws.
        Assert.Throws<ArgumentOutOfRangeException>(() => a.WithPart((BodyPartSlot)99, new LookItemRef(ModChest)));
        Assert.Throws<ArgumentException>(() => a with { Parts = new Dictionary<BodyPartSlot, LookItemRef> { [BodyPartSlot.Hair] = new(ModHair) } });
    }

    // ---- CharacterCatalog body parts & mod registration ----

    [Fact]
    public void CharacterCatalog_lists_game_and_mod_body_parts_with_never_null_DisplayNames()
    {
        // Shipped table: 59 non-Dummy VC_Body_* + 40 Hair + 13 non-None Beard = 112 game parts.
        Assert.Equal(112, CharacterCatalog.AllParts.Count);
        Assert.All(CharacterCatalog.AllParts, p =>
        {
            Assert.False(p.IsMod);
            Assert.Null(p.BlockKey);
            Assert.False(string.IsNullOrWhiteSpace(p.DisplayName));
            Assert.Equal(p.DisplayName, p.Id.DisplayName);
        });
        Assert.Equal(26, CharacterCatalog.Parts(BodyPartSlot.Head).Count);
        Assert.Equal(3, CharacterCatalog.Parts(BodyPartSlot.Chest).Count);
        Assert.Equal(40, CharacterCatalog.Parts(BodyPartSlot.Hair).Count);
        Assert.Equal(13, CharacterCatalog.Parts(BodyPartSlot.Beard).Count);
        Assert.Empty(CharacterCatalog.Parts(BodyPartSlot.EyeBrow));

        // Lookup by debug name, display name, number, hex id.
        var elderChest = CharacterCatalog.FindPart(BodyPartSlot.Chest, "VC_Body_Chest_Male_04_elder");
        Assert.NotNull(elderChest);
        Assert.Equal(elderChest, CharacterCatalog.FindPart("VC_Body_Chest_Male_04_elder"));
        Assert.Equal(elderChest, CharacterCatalog.FindPart(BodyPartSlot.Chest, elderChest!.DisplayName));
        Assert.Equal(elderChest, CharacterCatalog.FindPart(BodyPartSlot.Chest, $"0x{elderChest.Id.Value:x8}"));
        Assert.Equal(elderChest, CharacterCatalog.Part(elderChest.Id));

        // Register mod parts & verify lookup + unregister on unload.
        var modChestId = new LookItemRef(ModChest);
        var modBrowId = new LookItemRef(ModBrow);
        CharacterCatalog.RegisterPart(modChestId, BodyPartSlot.Chest, "demo-mod:iron-chest", "Iron Chest", "demo-mod");
        CharacterCatalog.RegisterPart(modBrowId, BodyPartSlot.EyeBrow, "demo-mod:bushy-brows", "Bushy Brows", "demo-mod");

        Assert.Equal(114, CharacterCatalog.AllParts.Count);
        var found = CharacterCatalog.FindPart(BodyPartSlot.Chest, "demo-mod:iron-chest");
        Assert.NotNull(found);
        Assert.True(found!.IsMod);
        Assert.Equal("demo-mod:iron-chest", found.BlockKey);
        Assert.Equal("Iron Chest", found.DisplayName);
        Assert.Equal("Iron Chest", modChestId.DisplayName);
        Assert.Equal(found, CharacterCatalog.FindPart(BodyPartSlot.Chest, "iron-chest"));
        Assert.Equal(found, CharacterCatalog.FindPart("demo-mod:iron-chest"));
        Assert.Equal(found, CharacterCatalog.FindPart(BodyPartSlot.Chest, "Iron Chest"));
        Assert.Single(CharacterCatalog.Parts(BodyPartSlot.EyeBrow));
        Assert.Equal(modBrowId, CharacterCatalog.FindPart(BodyPartSlot.EyeBrow, "demo-mod:bushy-brows")!.Id);

        CharacterCatalog.UnregisterModParts("demo-mod");
        Assert.Equal(112, CharacterCatalog.AllParts.Count);
        Assert.Null(CharacterCatalog.FindPart("demo-mod:iron-chest"));
        Assert.Empty(CharacterCatalog.Parts(BodyPartSlot.EyeBrow));

        // A mod part without a name or a key still has a DisplayName of its own (never its id's: that would ask itself).
        CharacterCatalog.RegisterPart(new LookItemRef(ModHands), BodyPartSlot.Hands, " ", null, "nameless-mod");
        var nameless = CharacterCatalog.Part(new LookItemRef(ModHands));
        Assert.NotNull(nameless);
        Assert.Equal($"Item {ModHands:x8}", nameless!.DisplayName);
        Assert.Equal(nameless.DisplayName, new LookItemRef(ModHands).DisplayName);
        CharacterCatalog.UnregisterModParts("nameless-mod");
    }

    [Fact]
    public void Shipped_parts_table_matches_the_game_item_table()
    {
        // Data/character-parts.tsv is `kfc.py character-parts` output, never edited by hand. Kiln.Items' items.tsv comes
        // from the game's item data too: each row's id is that item, named VC_Body_<its slot>_..., numbered 1.. in its slot
        // (the _01 part first), and every VC_Body_ item that isn't a Dummy is in the table. When a game update adds one,
        // run kfc.py character-parts.
        var repo = typeof(BodyPartsTests).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .Cast<System.Reflection.AssemblyMetadataAttribute>().Single(a => a.Key == "KilnRepository").Value!;
        var items = new Dictionary<uint, string>();
        foreach (var line in File.ReadLines(Path.Combine(repo, "managed", "services", "Kiln.Items", "Data", "items.tsv")))
        {
            if (line.StartsWith('#')) continue;
            var f = line.Split('\t');
            if (f.Length > 1 && uint.TryParse(f[0], out var id)) items[id] = f[1];
        }
        var words = new Dictionary<string, string>
        {
            ["head"] = "Head", ["eyebrow"] = "EyeBrow", ["neck"] = "Neck", ["collar"] = "Collar", ["chest"] = "Chest",
            ["waist"] = "Waist", ["crotch"] = "Crotch", ["upperarms"] = "UpperArms", ["lowerarms"] = "LowerArms",
            ["hands"] = "Hands", ["upperlegs"] = "UpperLegs", ["lowerlegs"] = "LowerLegs", ["feet"] = "Feet",
        };
        var table = File.ReadAllText(Path.Combine(repo, "managed", "services", "Kiln.Visuals", "Data", "character-parts.tsv"));
        Assert.Equal(table.ReplaceLineEndings("\n"), CharacterCatalog.ShippedPartsText().ReplaceLineEndings("\n"));
        var rows = new List<uint>();
        var numbers = new Dictionary<string, List<(int Number, string Name)>>();
        foreach (var line in table.Split('\n'))
        {
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var f = line.Split('\t');
            Assert.Equal(4, f.Length);
            var id = uint.Parse(f[2], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(items.TryGetValue(id, out var name), $"{f[3]} ({f[2]}) is no game item");
            Assert.Equal(name, f[3]);
            Assert.StartsWith($"VC_Body_{words[f[0]]}_", f[3]);
            Assert.DoesNotContain("Dummy", f[3]);
            rows.Add(id);
            if (!numbers.TryGetValue(f[0], out var inSlot)) numbers[f[0]] = inSlot = [];
            inSlot.Add((int.Parse(f[1], System.Globalization.CultureInfo.InvariantCulture), f[3]));
        }
        foreach (var (part, list) in numbers)
        {
            Assert.Equal(Enumerable.Range(1, list.Count), list.Select(x => x.Number));
            Assert.Equal(list.Select(x => x.Name).OrderBy(n => n.EndsWith("_01", StringComparison.Ordinal) ? 0 : 1).ThenBy(n => n, StringComparer.Ordinal),
                list.Select(x => x.Name));
        }
        var game = items.Where(kv => kv.Value.StartsWith("VC_Body_", StringComparison.Ordinal) && !kv.Value.Contains("Dummy"))
            .Select(kv => kv.Key).Order().ToArray();
        Assert.Equal(game, rows.Order().ToArray());
    }

    // ---- Appearance split, overlay, DrawPart, barber & villagers ----

    [Fact]
    public void Appearance_draws_and_hides_custom_body_parts_while_keeping_game_bytes_vanilla_valid()
    {
        var baseLook = Preset(0).Look;
        Spawn(P, baseLook);
        AppearanceRuntime.Pump(1);
        _lookHost.PartDraws.Clear();
        _changing.Clear();
        _changed.Clear();

        var custom = baseLook
            .WithPart(BodyPartSlot.Chest, new LookItemRef(ModChest))
            .WithPart(BodyPartSlot.EyeBrow, new LookItemRef(ModBrow))
            .WithPart(BodyPartSlot.Hands, LookItemRef.None);

        Assert.True(Appearance.Set(P, custom));

        // Game's 44-byte CharacterSetup stays completely unchanged & vanilla-valid.
        Assert.Equal(baseLook, _lookHost.GameLook(P.Value));
        Assert.Equal(baseLook, Appearance.GameLook(P));
        Assert.Equal(custom, Appearance.Of(P));

        // Carried overlay stores all 3 parts (including 0 for hidden Hands).
        Assert.True(_lookHost.Store.TryGetValue(Key, out var ov));
        Assert.True(ov!.TryGetPart(BodyPartSlot.Chest, out var chestVal) && chestVal == ModChest);
        Assert.True(ov.TryGetPart(BodyPartSlot.EyeBrow, out var browVal) && browVal == ModBrow);
        Assert.True(ov.TryGetPart(BodyPartSlot.Hands, out var handsVal) && handsVal == 0u);

        // As saved: the parts by slot name, read back the same; an overlay without parts writes no Parts at all (as
        // overlays were saved before body parts).
        var json = System.Text.Json.JsonSerializer.Serialize(ov);
        Assert.Contains("\"Parts\":{", json);
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<LookOverlayValue>(json)!.SameAs(ov));
        Assert.DoesNotContain("Parts", System.Text.Json.JsonSerializer.Serialize(new LookOverlayValue { Hair = 5 }));

        // DrawPart calls reflect Show for Chest & EyeBrow, Hide for Hands.
        Assert.Contains((P.Value, VisualSlot.BodyChest, LookPartDraw.Show(ModChest)), _lookHost.PartDraws);
        Assert.Contains((P.Value, VisualSlot.BodyEyeBrow, LookPartDraw.Show(ModBrow)), _lookHost.PartDraws);
        Assert.Contains((P.Value, VisualSlot.BodyHands, LookPartDraw.Hide), _lookHost.PartDraws);

        // Barber non-preset change (skin colour) preserves custom body parts.
        var newSkin = CharacterCatalog.SkinColors.First(c => c.Id != baseLook.Skin).Id;
        _lookHost.Setups[P.Value] = Component(baseLook with { Skin = newSkin });
        AppearanceRuntime.Pump(1);
        Assert.Equal(newSkin, Appearance.Of(P)!.Skin);
        Assert.Equal(new LookItemRef(ModChest), Appearance.Of(P)!.Part(BodyPartSlot.Chest));
        Assert.Equal(LookItemRef.None, Appearance.Of(P)!.Part(BodyPartSlot.Hands));

        // Barber preset change clears custom body parts and sends DrawPart.None for each.
        _lookHost.PartDraws.Clear();
        var other = Preset(1);
        _lookHost.Setups[P.Value] = Component(other.Look);
        AppearanceRuntime.Pump(1);
        Assert.Empty(Appearance.Of(P)!.Parts);
        Assert.False(_lookHost.Store.ContainsKey(Key));
        Assert.Contains((P.Value, VisualSlot.BodyChest, LookPartDraw.None), _lookHost.PartDraws);
        Assert.Contains((P.Value, VisualSlot.BodyEyeBrow, LookPartDraw.None), _lookHost.PartDraws);
        Assert.Contains((P.Value, VisualSlot.BodyHands, LookPartDraw.None), _lookHost.PartDraws);
    }

    [Fact]
    public void Changing_handler_can_edit_body_parts_and_villagers_carry_parts_for_the_session()
    {
        var baseLook = Preset(0).Look;
        Spawn(P, baseLook);
        AppearanceRuntime.Pump(1);
        _lookHost.PartDraws.Clear();

        _handler = e => e.Look = e.Look.WithPart(BodyPartSlot.Chest, new LookItemRef(ModChest));
        Assert.True(Appearance.Set(P, baseLook.WithPart(BodyPartSlot.EyeBrow, new LookItemRef(ModBrow))));
        Assert.Equal(new LookItemRef(ModChest), Appearance.Of(P)!.Part(BodyPartSlot.Chest));
        Assert.Equal(new LookItemRef(ModBrow), Appearance.Of(P)!.Part(BodyPartSlot.EyeBrow));

        // Villager session overlay via WearPart (and clearing back to preset).
        _handler = null;
        var villager = new EntityId(30);
        Spawn(villager, baseLook, player: false);
        Assert.True(AppearanceRuntime.WearPart(villager, BodyPartSlot.Chest, new LookItemRef(ModChest), "test"));
        Assert.Equal(new LookItemRef(ModChest), Appearance.Of(villager)!.Part(BodyPartSlot.Chest));
        Assert.Contains((villager.Value, VisualSlot.BodyChest, LookPartDraw.Show(ModChest)), _lookHost.PartDraws);

        Assert.True(AppearanceRuntime.WearPart(villager, BodyPartSlot.Chest, item: null, "test"));
        Assert.Null(Appearance.Of(villager)!.Part(BodyPartSlot.Chest));
        Assert.Contains((villager.Value, VisualSlot.BodyChest, LookPartDraw.None), _lookHost.PartDraws);
    }

    [Fact]
    public void Barber_draft_on_the_host_lays_its_fields_over_the_stored_look_and_keeps_what_it_does_not_name()
    {
        const uint ModHairColor = 0x51a0c0f1, ModSkin = 0x51a0c0f2, ModPreset = 0x51a0c0f3;
        var baseLook = Preset(0).Look;
        Spawn(P, baseLook);
        AppearanceRuntime.Pump(1);
        var size = BodyShape.Uniform(1.2f);
        Assert.True(Appearance.Set(P, (baseLook with { Hair = new(ModHair), Shape = size }).WithPart(BodyPartSlot.Chest, new LookItemRef(ModChest))));
        Assert.Equal(baseLook, _lookHost.GameLook(P.Value));

        // The player picked a game skin at the barber and a mod's tab drafted a mod hair colour (the editor's look has no
        // stored mod content: the draft's overlay holds the colour alone). The game's bytes landed and were seen first.
        var newSkin = CharacterCatalog.SkinColors.First(c => c.Id != baseLook.Skin).Id;
        var finalGame = baseLook with { Skin = newSkin };
        _lookHost.Setups[P.Value] = Component(finalGame);
        AppearanceRuntime.Pump(1);
        _changing.Clear();
        Assert.True(AppearanceRuntime.ApplyBarberDraft(P, new LookOverlayValue { HairColor = ModHairColor }, finalGame));
        var look = Appearance.Of(P)!;
        Assert.Equal(new LookItemRef(ModHair), look.Hair);
        Assert.Equal(new CharacterColorRef(ModHairColor), look.HairColor);
        Assert.Equal(newSkin, look.Skin);
        Assert.Equal(size, look.Shape);
        Assert.Equal(new LookItemRef(ModChest), look.Part(BodyPartSlot.Chest));
        Assert.Equal(LookChangeSource.Barber, Assert.Single(_changing).Source);
        Assert.True(_lookHost.Store[Key].TryGetPart(BodyPartSlot.Chest, out var chest) && chest == ModChest);
        Assert.Equal(size, _lookHost.Store[Key].ShapeOf());

        // Before the pump saw the barber's bytes: a game hairstyle the player picked replaces the stored mod one; the
        // draft's mod skin goes on; the parts and the size stay.
        var gameHair = CharacterCatalog.HairStyles.First(h => h.Id != baseLook.Hair && CharacterCatalog.IsGameStyle(h.Id)).Id;
        var finalGame2 = _lookHost.GameLook(P.Value) with { Hair = gameHair };
        Assert.True(AppearanceRuntime.ApplyBarberDraft(P, new LookOverlayValue { Skin = ModSkin }, finalGame2));
        look = Appearance.Of(P)!;
        Assert.Equal(gameHair, look.Hair);
        Assert.Equal(gameHair, _lookHost.GameLook(P.Value).Hair);
        Assert.Equal(new CharacterColorRef(ModSkin), look.Skin);
        Assert.Equal(new CharacterColorRef(ModHairColor), look.HairColor);
        Assert.Equal(size, look.Shape);
        Assert.Equal(new LookItemRef(ModChest), look.Part(BodyPartSlot.Chest));

        // A drafted mod preset replaces the stored looks and parts (as a profile's preset does); the size stays. A drafted
        // part merges into the parts it has.
        Assert.True(AppearanceRuntime.ApplyBarberDraft(P, new LookOverlayValue { Preset = ModPreset }, _lookHost.GameLook(P.Value)));
        look = Appearance.Of(P)!;
        Assert.Equal(new CharacterPresetRef(ModPreset), look.Preset);
        Assert.Equal(_lookHost.GameLook(P.Value).HairColor, look.HairColor);
        Assert.Empty(look.Parts);
        Assert.Equal(size, look.Shape);
        var brow = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase) { ["eyebrow"] = ModBrow };
        Assert.True(AppearanceRuntime.ApplyBarberDraft(P, new LookOverlayValue { Parts = brow }, _lookHost.GameLook(P.Value)));
        Assert.Equal(new LookItemRef(ModBrow), Appearance.Of(P)!.Part(BodyPartSlot.EyeBrow));
        Assert.Equal(new CharacterPresetRef(ModPreset), Appearance.Of(P)!.Preset);
    }

    [Fact]
    public void Barber_draft_is_a_barber_change_so_a_handler_that_refuses_barber_changes_refuses_it()
    {
        var baseLook = Preset(0).Look;
        Spawn(P, baseLook);
        AppearanceRuntime.Pump(1);
        var before = Appearance.Of(P)!;
        var gameHair = CharacterCatalog.HairStyles.First(h => h.Id != baseLook.Hair && CharacterCatalog.IsGameStyle(h.Id)).Id;
        _handler = e =>
        {
            if (e.Source == LookChangeSource.Barber) e.Cancel();   // a look lock (the sample's /look lock)
        };
        // The draft lands before the pump saw the barber's bytes: its game hairstyle and its mod skin are both refused.
        Assert.False(AppearanceRuntime.ApplyBarberDraft(P, new LookOverlayValue { Skin = 0x51a0c0f2 }, baseLook with { Hair = gameHair }));
        Assert.Equal(before, Appearance.Of(P));
        Assert.Equal(baseLook, _lookHost.GameLook(P.Value));
        Assert.False(_lookHost.Store.ContainsKey(Key));
        Assert.Empty(_changed.Where(e => e.Source == LookChangeSource.Barber));
    }

    [Fact]
    public void Barber_draft_for_a_player_the_pump_has_not_seen_uses_the_carried_look()
    {
        var baseLook = Preset(0).Look;
        Spawn(P, baseLook);
        _lookHost.Store[Key] = new LookOverlayValue { Hair = ModHair, Shape = LookShapeValue.From(BodyShape.Uniform(0.9f)) };
        Assert.True(AppearanceRuntime.ApplyBarberDraft(P, new LookOverlayValue { Beard = ModHair + 1 }, baseLook));
        var saved = _lookHost.Store[Key];
        Assert.Equal(ModHair, saved.Hair);
        Assert.Equal(ModHair + 1, saved.Beard);
        Assert.Equal(BodyShape.Uniform(0.9f), saved.ShapeOf());
        Assert.Equal(baseLook, _lookHost.GameLook(P.Value));
    }

    // ---- ProfileLooks "parts" & carried overlay commit ----

    [Fact]
    public void ProfileLooks_resolves_mod_and_game_body_parts_keeps_bytes_vanilla_valid_and_commits_overlay()
    {
        var modChestId = new LookItemRef(ModChest);
        var modHairId = new LookItemRef(ModHair);
        CharacterCatalog.RegisterPart(modChestId, BodyPartSlot.Chest, "demo-mod:iron-chest", "Iron Chest", "demo-mod");
        CharacterCatalog.RegisterPart(modHairId, BodyPartSlot.Hair, "demo-mod:crown-braid", "Crown Braid", "demo-mod");

        var saved = new Dictionary<CharacterKey, LookOverlayValue?>();
        ProfileLooks.SaveOverlay = (k, v) => saved[k] = v?.Copy();
        ProfileLooks.LoadOverlay = k => saved.TryGetValue(k, out var v) ? v?.Copy() : null;

        var preset = Preset(0);
        var current = preset.Look.Encode();
        var names = new AppearanceNames(
            Preset: preset.DisplayName,
            Hair: "demo-mod:crown-braid",
            Parts: new Dictionary<string, string>
            {
                ["chest"] = "demo-mod:iron-chest",
                ["hands"] = "none",
                ["feet"] = "VC_Body_Feet_Male_04_elder",
            });

        var bridge = new ProfileLooks();
        bridge.Validate(names);
        var bytes = bridge.Apply(Key, names, current, out var commit);

        // 38 creator bytes stay vanilla-valid: preset's own game hair, not mod hair.
        var gameLook = CharacterLook.Decode(bytes);
        Assert.Equal(preset.Id, gameLook.Preset);
        Assert.Equal(preset.Hair, gameLook.Hair);
        Assert.Empty(gameLook.Parts);

        // Commit saves the carried look overlay with mod hair + all 3 body parts.
        Assert.NotNull(commit);
        Assert.Empty(saved);
        commit!();
        var overlay = saved[Key];
        Assert.NotNull(overlay);
        Assert.Equal(ModHair, overlay.Hair);
        Assert.True(overlay.TryGetPart(BodyPartSlot.Chest, out var c) && c == ModChest);
        Assert.True(overlay.TryGetPart(BodyPartSlot.Hands, out var h) && h == 0u);
        var elderFeet = CharacterCatalog.FindPart(BodyPartSlot.Feet, "VC_Body_Feet_Male_04_elder")!.Id.Value;
        Assert.True(overlay.TryGetPart(BodyPartSlot.Feet, out var f) && f == elderFeet);

        // Field-wise: a later profile naming one part changes only that slot and keeps the stored ones.
        var bytes2 = bridge.Apply(Key, new AppearanceNames(Parts: new Dictionary<string, string> { ["chest"] = "none" }), bytes, out var commit2);
        commit2!();
        Assert.True(saved[Key]!.TryGetPart(BodyPartSlot.Chest, out var c2) && c2 == 0u);
        Assert.True(saved[Key]!.TryGetPart(BodyPartSlot.Feet, out var f2) && f2 == elderFeet);
        Assert.Equal(ModHair, saved[Key]!.Hair);

        // A preset names every field: the stored parts go, the named ones stay.
        bridge.Apply(Key, new AppearanceNames(Preset: preset.DisplayName, Parts: new Dictionary<string, string> { ["hands"] = "none" }), bytes2, out var commit3);
        commit3!();
        Assert.False(saved[Key]!.TryGetPart(BodyPartSlot.Chest, out _));
        Assert.False(saved[Key]!.TryGetPart(BodyPartSlot.Feet, out _));
        Assert.True(saved[Key]!.TryGetPart(BodyPartSlot.Hands, out var h3) && h3 == 0u);

        // Raw data clears the fields the bytes hold and the parts but keeps the body shape; a reset clears it all.
        saved[Key]!.Shape = LookShapeValue.From(new BodyShape { Height = 1.2f });
        bridge.ClearOverlay(Key, keepShape: true)!();
        Assert.NotNull(saved[Key]);
        Assert.Equal(0u, saved[Key]!.Hair);
        Assert.False(saved[Key]!.TryGetPart(BodyPartSlot.Hands, out _));
        Assert.Equal(1.2f, saved[Key]!.ShapeOf().Height);
        bridge.ClearOverlay(Key, keepShape: false)!();
        Assert.Null(saved[Key]);
        Assert.Null(bridge.ClearOverlay(CharacterKey.None, keepShape: false));
    }

    [Fact]
    public void ProfileLooks_rejects_bad_part_slots_unknown_parts_and_raw_hex_ids()
    {
        var bridge = new ProfileLooks();
        Assert.Throws<InvalidDataException>(() => bridge.Validate(new AppearanceNames(Parts: new Dictionary<string, string> { ["tail"] = "none" })));
        // A slot is named, never numbered or listed (Enum.TryParse alone takes "6" as Chest and "head,chest" as Chest).
        Assert.Throws<InvalidDataException>(() => bridge.Validate(new AppearanceNames(Parts: new Dictionary<string, string> { ["6"] = "none" })));
        Assert.Throws<InvalidDataException>(() => bridge.Validate(new AppearanceNames(Parts: new Dictionary<string, string> { ["head,chest"] = "none" })));
        Assert.True(LookCatalogData.TryParsePartSlot(" eyeBrow ", out var brow) && brow == BodyPartSlot.EyeBrow);
        Assert.False(LookOverlayValue.TryParsePartKey("17", out _));
        Assert.Throws<InvalidDataException>(() => bridge.Validate(new AppearanceNames(Parts: new Dictionary<string, string> { ["chest"] = "no-such-part" })));
        Assert.Throws<InvalidDataException>(() => bridge.Validate(new AppearanceNames(Parts: new Dictionary<string, string> { ["chest"] = "0x51a0c001" })));
        Assert.Throws<InvalidDataException>(() => bridge.Validate(new AppearanceNames(Parts: new Dictionary<string, string> { ["Chest"] = "none", ["chest"] = "none" })));
    }
}
