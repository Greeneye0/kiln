// SPDX-License-Identifier: MIT
// ProfileLooks: a server character profile's typed appearance ("appearance": {"set": {"preset": "Preset 07", ...}}) read
// against CharacterCatalog's shipped table, and the codec bridge Kiln.Visuals registers in Kiln.Saves.
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]   // the catalog is shared with the Visuals and Appearance tests
public sealed class ProfileLooksTests : IDisposable
{
    public ProfileLooksTests() => CharacterCatalog.ResetForTests();
    public void Dispose() => CharacterCatalog.ResetForTests();

    [Fact]
    public void Kiln_Visuals_registers_the_bridge_at_load()
    {
        _ = CharacterCatalog.Presets;
        Assert.IsType<ProfileLooks>(ServerCharacterCodec.Looks);
    }

    [Fact]
    public void A_named_preset_applies_as_the_creator_applies_it_then_the_named_parts()
    {
        var preset = CharacterCatalog.Presets.First(p => p.Offered);
        var skin = CharacterCatalog.SkinColors[^1];
        var eyes = CharacterCatalog.EyeColors[0];
        var hair = CharacterCatalog.HairStyles.GroupBy(h => h.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Last(g => g.Count() == 1).Single();
        var current = new CharacterLook { Body = BodyType.Male, NewProportions = false }.Encode();

        var names = new AppearanceNames(Preset: preset.DisplayName, Skin: skin.DisplayName.ToUpperInvariant(), Eyes: eyes.DisplayName,
            Hair: hair.DisplayName, Beard: "none");
        var look = CharacterLook.Decode(new ProfileLooks().Apply(names, current));

        var expected = CharacterLook.Decode(current).WithPreset(preset.Id) with
        {
            Skin = skin.Id, Eyes = eyes.Id, Hair = hair.Id, Beard = LookItemRef.None,
        };
        Assert.Equal(expected, look);
        Assert.False(look.NewProportions);   // kept from the character
    }

    [Fact]
    public void Without_a_preset_only_the_named_parts_change()
    {
        var start = CharacterLook.FromPreset(CharacterCatalog.Presets.First(p => p.Offered).Id);
        var color = CharacterCatalog.HairColors[2];
        var voice = CharacterCatalog.Voices[^1];
        var names = new AppearanceNames(Body: "Male", Voice: voice.DisplayName, HairColor: color.DisplayName,
            BeardColor: color.DisplayName, EyeBrows: CharacterCatalog.EyeBrowColors[0].DisplayName);
        var look = CharacterLook.Decode(new ProfileLooks().Apply(names, start.Encode()));
        Assert.Equal(start with
        {
            Body = BodyType.Male, Voice = voice.Id, HairColor = color.Id, BeardColor = color.Id,
            EyeBrows = CharacterCatalog.EyeBrowColors[0].Id,
        }, look);
    }

    [Fact]
    public void A_hairstyle_name_may_leave_out_its_kind_and_a_blank_character_starts_with_new_proportions()
    {
        static string Short(string n) => n[(n.IndexOf(": ", StringComparison.Ordinal) + 2)..];
        var hair = CharacterCatalog.HairStyles.Where(s => s.DisplayName.Contains(": ", StringComparison.Ordinal))
            .GroupBy(s => Short(s.DisplayName), StringComparer.OrdinalIgnoreCase).First(g => g.Count() == 1).Single();
        var shortName = Short(hair.DisplayName);
        var look = ProfileLooks.Resolve(new AppearanceNames(Hair: shortName), null);
        Assert.Equal(hair.Id, look.Hair);
        Assert.True(look.NewProportions);
    }

    [Theory]
    [InlineData("preset", "Preset 99")]
    [InlineData("body", "elf")]
    [InlineData("skin", "Hair Colour 01")]   // a hair colour is not on the skin list
    [InlineData("hair", "Not A Hairstyle")]
    [InlineData("voice", "Voice 99")]
    public void Unknown_names_fail_with_the_part_and_the_name(string part, string name)
    {
        var names = part switch
        {
            "preset" => new AppearanceNames(Preset: name),
            "body" => new AppearanceNames(Body: name),
            "skin" => new AppearanceNames(Skin: name),
            "hair" => new AppearanceNames(Hair: name),
            _ => new AppearanceNames(Voice: name),
        };
        var e = Assert.Throws<InvalidDataException>(() => new ProfileLooks().Validate(names));
        Assert.Contains(name, e.Message);
    }
}
