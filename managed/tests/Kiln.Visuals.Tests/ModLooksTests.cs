// SPDX-License-Identifier: MIT
// Mod looks (char-3-looks, KILNX037): mods' colours, presets and hairstyles in CharacterCatalog after the game's entries, the
// split of a look that names them (the game's bytes take vanilla bases), what Kiln draws for them, their native hair colours,
// LookUnlock, and server character profiles that name them by block name.
using System.Text.Json;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class ModLooksTests : IDisposable
{
    internal const uint Ember = 0x0e0e0e01, Ash = 0x0e0e0e02, Gold = 0x0e0e0e03, Grey = 0x0e0e0e04, Tiefling = 0x0e0e0e10, Braid = 0x0e0e0e20;
    internal static readonly Color EmberRgb = new(0xb8, 0x45, 0x2c), AshRgb = new(0xd8, 0xc8, 0xa0), AshTips = new(0xf2, 0xea, 0xd6);
    private static readonly Color GoldRgb = new(0xe0, 0xb0, 0x30), GreyRgb = new(0x80, 0x80, 0x80);
    private static readonly EntityId Player = new(10);

    private readonly Func<EntityId, string, bool>? _knowledge = LookUnlock.KnowledgeTest;

    public ModLooksTests()
    {
        CharacterCatalog.ResetForTests();
        ModLooks.ResetForTests();
        VisualsRuntime.Reset(new VisualsRuntimeTests.MockVisualsHost());
        VisualsRuntime.TickThreadCheckOverride = () => true;
    }

    public void Dispose()
    {
        LookUnlock.KnowledgeTest = _knowledge;
        VisualsRuntime.Reset();
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
    }

    /// <summary>An offered game preset whose hairstyle and beard are in the game's lists.</summary>
    internal static CharacterPresetInfo GamePreset => CharacterCatalog.Presets
        .First(p => !p.IsMod && p.Offered && CharacterCatalog.IsGameStyle(p.Hair) && CharacterCatalog.IsGameStyle(p.Beard));

    /// <summary>The game hairstyle the mod braid is like.</summary>
    internal static LookItemRef BraidBase => CharacterCatalog.HairStyles.Where(h => !h.IsMod && !h.Id.IsNone).ElementAt(1).Id;

    /// <summary>A small race pack: a skin, hair, eye and beard colour, a hairstyle and a preset ("races" mod).</summary>
    internal static void RegisterRaces(LookUnlock? braidUnlock = null)
    {
        ModLooks.Register(new ModColor("races", "ember-skin", Ember, "Ember", CharacterColorKind.Skin, EmberRgb, EmberRgb,
            CharacterColorRef.None, LookUnlock.Always));
        ModLooks.Register(new ModColor("races", "ash-blond", Ash, "Ash Blond", CharacterColorKind.Hair, AshRgb, AshTips,
            CharacterColorRef.None, LookUnlock.Always));
        ModLooks.Register(new ModColor("races", "gold-eyes", Gold, "", CharacterColorKind.Eyes, GoldRgb, GoldRgb,
            CharacterCatalog.EyeColors[1].Id, LookUnlock.Always));
        ModLooks.Register(new ModColor("races", "grey-beard", Grey, "Grey", CharacterColorKind.Beard, GreyRgb, GreyRgb,
            CharacterColorRef.None, LookUnlock.Always));
        ModLooks.Register(new ModStyle("races", "elf-braid", Braid, LookItemKind.Hair, BraidBase.Value, [Ash], null,
            braidUnlock ?? LookUnlock.Always));
        var b = GamePreset;
        var look = b.Look with { Preset = new(Tiefling), Skin = new(Ember), HairColor = new(Ash), Hair = new(Braid) };
        ModLooks.Register(new ModPreset("races", "tiefling", Tiefling, "Tiefling", "Race", b.Id, look,
            new Dictionary<int, string> { [0] = "horns" }, "previews/tiefling.png",
            JsonSerializer.SerializeToElement(new { darkvision = 18 }), LookUnlock.Always));
    }

    // ---- the catalog ----

    [Fact]
    public void Mods_entries_follow_the_games_with_their_names_blocks_and_bases()
    {
        int skins = CharacterCatalog.SkinColors.Count, hair = CharacterCatalog.HairColors.Count, presets = CharacterCatalog.Presets.Count,
            styles = CharacterCatalog.HairStyles.Count, eyes = CharacterCatalog.EyeColors.Count;
        Assert.Equal(hair, CharacterCatalog.BeardColors.Count);   // no mod: the beard list is the game's hair colours
        RegisterRaces();

        Assert.Equal(skins + 1, CharacterCatalog.SkinColors.Count);
        Assert.All(CharacterCatalog.SkinColors.Take(skins), c => Assert.False(c.IsMod));
        var ember = CharacterCatalog.SkinColors[^1];
        Assert.True(ember.IsMod);
        Assert.Equal(("races", "ember-skin", "Ember"), (ember.Mod, ember.Block, ember.DisplayName));
        Assert.Equal(EmberRgb, ember.Swatch);
        Assert.Equal(0, ember.Number);
        Assert.True(CharacterCatalog.IsGameColor(ember.Base));   // the game's skin colour closest to it
        Assert.Equal(CharacterCatalog.Nearest(CharacterColorKind.Skin, EmberRgb)!.Id, ember.Base);

        // hair colours: hair kind only; beard colours: the game's hair colours, then the mods' hair and beard colours
        Assert.Equal(hair + 1, CharacterCatalog.HairColors.Count);
        Assert.Equal(new CharacterColorRef(Ash), CharacterCatalog.HairColors[^1].Id);
        Assert.Equal(AshTips, CharacterCatalog.HairColors[^1].Tips);
        Assert.Equal(hair + 2, CharacterCatalog.BeardColors.Count);
        Assert.Equal(new[] { new CharacterColorRef(Ash), new CharacterColorRef(Grey) }, CharacterCatalog.BeardColors.TakeLast(2).Select(c => c.Id));

        // a colour without a name is called by its block; an explicit Base is kept
        var gold = CharacterCatalog.EyeColors[^1];
        Assert.Equal(eyes + 1, CharacterCatalog.EyeColors.Count);
        Assert.Equal("gold-eyes", gold.DisplayName);
        Assert.Equal(CharacterCatalog.EyeColors[1].Id, gold.Base);

        Assert.Equal(presets + 1, CharacterCatalog.Presets.Count);
        var tiefling = CharacterCatalog.Presets[^1];
        Assert.True(tiefling.IsMod);
        Assert.Equal(("Tiefling", "Race", "previews/tiefling.png"), (tiefling.DisplayName, tiefling.Group, tiefling.Preview));
        Assert.Equal(GamePreset.Id, tiefling.Base);
        Assert.Equal(18, tiefling.Data!.Value.GetProperty("darkvision").GetInt32());
        Assert.Equal(new LookItemRef(Braid), tiefling.Hair);
        Assert.Equal(new CharacterColorRef(Ember), tiefling.Skin);
        Assert.Same(LookUnlock.Always, tiefling.Unlock);
        Assert.All(CharacterCatalog.Presets.Take(presets), p => Assert.Equal(p.Id, p.Base));   // a game preset is its own base

        Assert.Equal(styles + 1, CharacterCatalog.HairStyles.Count);
        var braid = CharacterCatalog.HairStyles[^1];
        Assert.Equal(new LookItemRef(Braid), braid.Id);
        Assert.Equal(("races", "elf-braid"), (braid.Mod, braid.Block));
        Assert.Equal(BraidBase, braid.Base);
        Assert.Equal(new[] { new CharacterColorRef(Ash) }, braid.Colors);
        Assert.Equal(braid.Id, CharacterCatalog.Style(new LookItemRef(Braid))!.Id);

        // forgetting the mod takes its entries out again
        ModLooks.Forget("races");
        Assert.Equal(skins, CharacterCatalog.SkinColors.Count);
        Assert.Equal(presets, CharacterCatalog.Presets.Count);
        Assert.Equal(styles, CharacterCatalog.HairStyles.Count);
        Assert.Null(CharacterCatalog.FindPreset("races:tiefling"));
    }

    [Fact]
    public void A_mod_that_reloads_keeps_its_place_among_the_mods_in_the_catalog()
    {
        RegisterRaces();
        ModLooks.Register(new ModColor("later", "pale", 0x0e0e0e30, "Pale", CharacterColorKind.Skin, GreyRgb, GreyRgb,
            CharacterColorRef.None, LookUnlock.Always));
        string[] Order() => [.. CharacterCatalog.SkinColors.Where(c => c.IsMod).Select(c => $"{c.Mod}:{c.Block}")];
        Assert.Equal(["races:ember-skin", "later:pale"], Order());

        // races reloads (Kiln.Blocks forgets a mod's blocks, then defines them again): it stays first, as at load
        ModLooks.Forget("races");
        Assert.Equal(["later:pale"], Order());
        RegisterRaces();
        Assert.Equal(["races:ember-skin", "later:pale"], Order());
    }

    [Fact]
    public void Find_takes_a_mods_block_name_with_or_without_the_mod_and_names_name_mod_ids()
    {
        RegisterRaces();
        Assert.Equal(new CharacterPresetRef(Tiefling), CharacterCatalog.FindPreset("races:tiefling")!.Id);
        Assert.Equal(new CharacterPresetRef(Tiefling), CharacterCatalog.FindPreset("TIEFLING")!.Id);   // the display name
        Assert.Equal(new CharacterPresetRef(Tiefling), CharacterCatalog.FindPreset("Races:Tiefling")!.Id);
        Assert.Null(CharacterCatalog.FindPreset("other:tiefling"));

        Assert.Equal(new CharacterColorRef(Ember), CharacterCatalog.FindColor(CharacterColorKind.Skin, "races:ember-skin")!.Id);
        Assert.Null(CharacterCatalog.FindColor(CharacterColorKind.Hair, "ember-skin"));                // not on that list
        Assert.Equal(new CharacterColorRef(Ash), CharacterCatalog.FindColor(CharacterColorKind.Beard, "ash-blond")!.Id);
        Assert.Equal(new CharacterColorRef(Grey), CharacterCatalog.FindColor(CharacterColorKind.Beard, "grey-beard")!.Id);
        Assert.Null(CharacterCatalog.FindColor(CharacterColorKind.Hair, "grey-beard"));
        Assert.Equal(new CharacterColorRef(Gold), CharacterCatalog.FindColor(CharacterColorKind.Unknown, "gold-eyes")!.Id);
        Assert.Equal(new LookItemRef(Braid), CharacterCatalog.FindStyle(LookItemKind.Hair, "races:elf-braid")!.Id);
        Assert.Null(CharacterCatalog.FindStyle(LookItemKind.Beard, "elf-braid"));

        Assert.Equal("Tiefling", new CharacterPresetRef(Tiefling).DisplayName);
        Assert.Equal("gold-eyes", new CharacterColorRef(Gold).DisplayName);
        Assert.Equal("Ash Blond", new CharacterColorRef(Ash).DisplayName);
    }

    [Fact]
    public void Nearest_is_always_a_game_colour_and_a_beard_asks_the_hair_list()
    {
        RegisterRaces();
        var skin = CharacterCatalog.Nearest(CharacterColorKind.Skin, EmberRgb)!;
        Assert.False(skin.IsMod);                          // the mod's own exact colour is not in the running
        Assert.True(CharacterCatalog.IsGameColor(skin.Id));
        Assert.Equal(CharacterCatalog.Nearest(CharacterColorKind.Hair, GreyRgb)!.Id, CharacterCatalog.Nearest(CharacterColorKind.Beard, GreyRgb)!.Id);
        Assert.Equal(CharacterCatalog.Nearest(CharacterColorKind.Hair, GreyRgb)!.Id, ModLooks.BaseOf(ModLooks.Color(Grey)!));
    }

    // ---- the split and what Kiln draws ----

    [Fact]
    public void Split_puts_mod_content_in_the_overlay_and_each_ones_vanilla_base_in_the_bytes()
    {
        RegisterRaces();
        var current = CharacterCatalog.Presets.Last(p => !p.IsMod && p.Offered && p.Id != GamePreset.Id).Look;
        var want = CharacterLook.FromPreset(new CharacterPresetRef(Tiefling)) with
        {
            BeardColor = new(Grey), Eyes = new(Ember),   // a skin colour on the eyes: the bytes take the closest eye colour
        };
        var (game, overlay) = AppearanceRuntime.Split(want, current);

        Assert.Equal(GamePreset.Id, game.Preset);
        Assert.Equal(Tiefling, overlay.Preset);
        Assert.Equal(BraidBase, game.Hair);                // the mod style's Base
        Assert.Equal(Braid, overlay.Hair);
        Assert.Equal(ModLooks.BaseOf(ModLooks.Color(Ash)!), game.HairColor);
        Assert.Equal(Ash, overlay.HairColor);
        Assert.Equal(ModLooks.BaseOf(ModLooks.Color(Grey)!), game.BeardColor);
        Assert.Equal(CharacterCatalog.Nearest(CharacterColorKind.Skin, EmberRgb)!.Id, game.Skin);
        Assert.Equal(CharacterCatalog.Nearest(CharacterColorKind.Eyes, EmberRgb)!.Id, game.Eyes);
        Assert.Equal(Ember, overlay.Eyes);
        Assert.True(CharacterCatalog.IsGamePreset(game.Preset));
        Assert.All(new[] { game.HairColor, game.BeardColor, game.Skin, game.Eyes }, c => Assert.True(CharacterCatalog.IsGameColor(c)));
        Assert.Equal(want, overlay.Over(game));
    }

    [Fact]
    public void Mod_colours_draw_as_tints_and_a_hair_colour_carries_its_root_tips_and_base()
    {
        RegisterRaces();
        var o = new LookOverlayValue { Hair = Braid, HairColor = Ash, Skin = Ember, Eyes = Gold };
        var hair = AppearanceRuntime.EntryFor(VisualSlot.Hair, o)!.Value;
        Assert.Equal(new ItemId(Braid), hair.Item);
        Assert.True(hair.Flags.HasFlag(VisualOverrideFlags.ApplyWhenEmpty));   // a bald character gets the mod's hair too
        Assert.Equal(new VisualColors(AshRgb, AshRgb, AshTips), hair.Colors);
        Assert.Equal(ModLooks.BaseOf(ModLooks.Color(Ash)!), hair.Fallback);
        Assert.True(hair.GradientColor.IsNone);
        Assert.Null(AppearanceRuntime.EntryFor(VisualSlot.Beard, o));          // nothing of the mod's on the beard
        Assert.Equal(VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(EmberRgb)), AppearanceRuntime.EntryFor(VisualSlot.Skin, o));
        Assert.Equal(VisualOverride.Recolor(VisualSlot.Eyes, VisualColors.All(GoldRgb)), AppearanceRuntime.EntryFor(VisualSlot.Eyes, o));
        Assert.Null(AppearanceRuntime.EntryFor(VisualSlot.EyeBrows, o));

        // a mod hair colour alone recolours the game's hairstyle; a colour no mod has (gone) draws nothing
        var colour = AppearanceRuntime.EntryFor(VisualSlot.Beard, new LookOverlayValue { BeardColor = Grey })!.Value;
        Assert.Null(colour.Item);
        Assert.Equal(VisualColors.All(GreyRgb), colour.Colors);
        Assert.Null(AppearanceRuntime.EntryFor(VisualSlot.Hair, new LookOverlayValue { HairColor = 0x0badc0de }));

        // native: color0 the root, color1 the base whose gradient draws it, color2 the tips; and back
        var entry = VisualsNative.ToNative(Player, hair, false, "test", out var colors);
        Assert.Equal(new VisualsNative.ColorsData(VisualsNative.ColorsData.Keen(AshRgb), hair.Fallback.Value,
            VisualsNative.ColorsData.Keen(AshTips)), colors);
        var back = VisualsNative.FromNative(in entry, in colors)!.Value;
        Assert.Equal(new VisualColors(AshRgb, AshRgb, AshTips), back.Colors);
        Assert.True(back.GradientColor.IsNone);
        Assert.Equal(hair.Fallback, back.Fallback);
        Assert.Equal(new ItemId(Braid), back.Item);
    }

    [Fact]
    public void A_free_hair_colour_without_a_base_takes_the_closest_game_gradient_and_a_game_colour_sends_no_tips()
    {
        var free = VisualsNative.BodyColors((uint)VisualSlot.Hair, new VisualColors(AshRgb, AshRgb, AshTips), CharacterColorRef.None)!.Value;
        Assert.Equal(CharacterCatalog.Nearest(CharacterColorKind.Hair, AshRgb)!.Id.Value, free.Color1);
        Assert.Equal(VisualsNative.ColorsData.Keen(AshTips), free.Color2);
        var game = CharacterCatalog.HairColors.First(c => c.Gradient != Guid.Empty);
        var fixedColour = VisualsNative.BodyColors((uint)VisualSlot.Beard, VisualColors.All(game.Swatch), game.Id)!.Value;
        Assert.Equal((game.Id.Value, 0u), (fixedColour.Color1, fixedColour.Color2));
        Assert.Equal(new VisualsNative.ColorsData(VisualsNative.ColorsData.Keen(EmberRgb), 0, 0),
            VisualsNative.BodyColors((uint)VisualSlot.Skin, VisualColors.All(EmberRgb), CharacterColorRef.None, game.Id));
    }

    // ---- unlock rules ----

    [Fact]
    public void Unlock_rules_answer_for_a_character_and_a_failing_test_refuses()
    {
        Assert.True(LookUnlock.Always.Allows(Player));
        Assert.False(LookUnlock.ModOnly.Allows(Player));
        Assert.True(LookUnlock.ModOnly.IsModOnly);
        var vip = LookUnlock.When(c => c.Value == 10, "VIP");
        Assert.Equal("VIP", vip.DisplayName);
        Assert.True(vip.Allows(Player));
        Assert.False(vip.Allows(new EntityId(11)));
        Assert.Equal("Unlockable", LookUnlock.When(_ => true).DisplayName);
        Assert.False(LookUnlock.When(_ => throw new InvalidOperationException("boom")).Allows(Player));

        var horns = LookUnlock.Knowledge(" horns ");
        Assert.Equal(("Knowledge: horns", "horns"), (horns.DisplayName, horns.KnowledgeName));
        LookUnlock.KnowledgeTest = null;
        Assert.False(horns.Allows(Player));               // no knowledge service: refused, not thrown
        LookUnlock.KnowledgeTest = (c, n) => c.Value == 10 && n == "horns";
        Assert.True(horns.Allows(Player));
        Assert.False(horns.Allows(new EntityId(12)));
        Assert.Throws<ArgumentException>(() => LookUnlock.Knowledge(" "));
        Assert.Equal("Mods only", LookUnlock.ModOnly.ToString());
    }

    // ---- server character profiles ----

    [Fact]
    public void A_profile_names_mod_looks_by_block_and_writes_them_into_the_overlay_after_the_bytes()
    {
        RegisterRaces();
        var key = new CharacterKey(7, Guid.Parse("11111111-2222-3333-4444-555555555555"));
        LookOverlayValue? stored = new() { Eyes = Gold, Beard = 0x1234 };
        var saves = 0;
        var (load, save) = (ProfileLooks.LoadOverlay, ProfileLooks.SaveOverlay);
        ProfileLooks.LoadOverlay = _ => stored?.Copy();
        ProfileLooks.SaveOverlay = (_, v) => { stored = v; saves++; };
        try
        {
            var start = CharacterCatalog.Presets.Last(p => !p.IsMod && p.Offered && p.Id != GamePreset.Id).Look;

            // a colour alone: only that field changes, in the bytes (its base) and in the overlay (the rest stays)
            var bytes = CharacterLook.Decode(new ProfileLooks().Apply(key, new AppearanceNames(HairColor: "races:ash-blond"),
                start.Encode(), out var overlay));
            Assert.Equal(start with { HairColor = ModLooks.BaseOf(ModLooks.Color(Ash)!) }, bytes);
            Assert.Equal(0, saves);                         // written later, after the character's carried data
            overlay!();
            Assert.Equal((Ash, Gold, 0x1234u), (stored!.HairColor, stored.Eyes, stored.Beard));

            // a preset names every field: the overlay holds the preset's mod content and nothing of the old
            bytes = CharacterLook.Decode(new ProfileLooks().Apply(key, new AppearanceNames(Preset: "tiefling"), bytes.Encode(), out overlay));
            Assert.Equal(GamePreset.Id, bytes.Preset);
            Assert.Equal(BraidBase, bytes.Hair);
            Assert.Equal(CharacterCatalog.Nearest(CharacterColorKind.Skin, EmberRgb)!.Id, bytes.Skin);
            overlay!();
            Assert.Equal((Tiefling, Braid, Ember, Ash, 0u, 0u), (stored!.Preset, stored.Hair, stored.Skin, stored.HairColor, stored.Eyes, stored.Beard));

            // game names only: the named fields leave the overlay; nothing left means no overlay
            new ProfileLooks().Apply(key, new AppearanceNames(Preset: GamePreset.DisplayName), bytes.Encode(), out overlay);
            overlay!();
            Assert.Null(stored);

            // no character key (validation, a new character's first build): no overlay to write
            new ProfileLooks().Apply(CharacterKey.None, new AppearanceNames(Preset: "tiefling"), start.Encode(), out overlay);
            Assert.Null(overlay);
        }
        finally
        {
            (ProfileLooks.LoadOverlay, ProfileLooks.SaveOverlay) = (load, save);
        }
    }

    [Fact]
    public void An_unknown_mod_name_lists_the_mods_blocks_and_says_the_mod_must_be_loaded()
    {
        RegisterRaces();
        var e = Assert.Throws<InvalidDataException>(() => new ProfileLooks().Validate(new AppearanceNames(Preset: "races:dwarf")));
        Assert.Contains("races:dwarf", e.Message);
        Assert.Contains("races:tiefling", e.Message);
        Assert.Contains(CharacterCatalog.Presets[0].DisplayName, e.Message);
        Assert.Contains("needs that mod loaded", e.Message);

        // game hairstyle names hold ": " ("Hair: ..."): they are still the game's, listed first, and the mod's come after
        e = Assert.Throws<InvalidDataException>(() => new ProfileLooks().Validate(new AppearanceNames(Hair: "Not A Hairstyle")));
        Assert.Contains("races:elf-braid", e.Message);
        Assert.StartsWith($"Unknown hairstyle 'Not A Hairstyle'", e.Message);
        Assert.DoesNotContain("needs that mod loaded", e.Message);
        var listed = e.Message[(e.Message.IndexOf("There are: ", StringComparison.Ordinal) + 11)..];
        Assert.StartsWith(CharacterCatalog.HairStyles[0].DisplayName, listed);

        // a mod's colour of the wrong kind is unknown on that list
        e = Assert.Throws<InvalidDataException>(() => new ProfileLooks().Validate(new AppearanceNames(Eyes: "races:ember-skin")));
        Assert.Contains("gold-eyes", e.Message);
    }
}
