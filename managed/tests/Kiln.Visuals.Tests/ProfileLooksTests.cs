// SPDX-License-Identifier: MIT
// ProfileLooks: a server character profile's typed appearance ("appearance": {"set": {"preset": "Preset 07", ...}}) read
// against CharacterCatalog's shipped table, and the codec bridge Kiln.Visuals registers in Kiln.Saves.
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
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

    // ---- the launcher's names: launcher/unit/fixtures/profile-look-names.json holds every name the launcher's server
    // character profile editor writes (launcher/src/editor/kiln/looks.js profileName, one per choice of its pickers; the
    // launcher's unit test editor-look.test.ts compares profileName with this file). Each must pass the codec's own checks
    // (Kiln.Saves CheckName, then this catalog) and read back to the very id the launcher picked.
    private const string LauncherNames = "launcher/unit/fixtures/profile-look-names.json";

    private static string RepoRoot([CallerFilePath] string self = "")
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(self) ?? "" })
            for (var d = string.IsNullOrEmpty(start) ? null : new DirectoryInfo(start); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, LauncherNames))) return d.FullName;
        throw new DirectoryNotFoundException(LauncherNames + " not found");
    }

    private static AppearanceNames Named(string field, string name) => field switch
    {
        "body" => new AppearanceNames(Body: name),
        "preset" => new AppearanceNames(Preset: name),
        "voice" => new AppearanceNames(Voice: name),
        "hair" => new AppearanceNames(Hair: name),
        "beard" => new AppearanceNames(Beard: name),
        "hairColor" => new AppearanceNames(HairColor: name),
        "beardColor" => new AppearanceNames(BeardColor: name),
        "skin" => new AppearanceNames(Skin: name),
        "eyeBrows" => new AppearanceNames(EyeBrows: name),
        "eyes" => new AppearanceNames(Eyes: name),
        _ => throw new ArgumentException($"unknown appearance field {field}"),
    };

    private static uint Part(CharacterLook look, string field) => field switch
    {
        "body" => (uint)look.Body,
        "preset" => look.Preset.Value,
        "voice" => look.Voice.Value,
        "hair" => look.Hair.Value,
        "beard" => look.Beard.Value,
        "hairColor" => look.HairColor.Value,
        "beardColor" => look.BeardColor.Value,
        "skin" => look.Skin.Value,
        "eyeBrows" => look.EyeBrows.Value,
        "eyes" => look.Eyes.Value,
        _ => throw new ArgumentException($"unknown appearance field {field}"),
    };

    [Fact]
    public void Every_name_the_launcher_writes_reads_back_to_its_look_and_every_choice_has_one()
    {
        using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), LauncherNames)));
        var codec = new ServerCharacterCodec();
        var named = new HashSet<(string Field, uint Id)>();
        foreach (var row in file.RootElement.EnumerateArray())
        {
            var field = row.GetProperty("field").GetString()!;
            var id = uint.Parse(row.GetProperty("id").GetString()!, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var name = row.GetProperty("name").GetString()!;
            // the profile file's own form, through the codec a server loads profiles with
            var rule = new PartRule(PartMode.Set, JsonSerializer.SerializeToElement(new Dictionary<string, string> { [field] = name }));
            codec.Validate(CharacterPart.Appearance, rule);
            Assert.True(id == Part(ProfileLooks.Resolve(Named(field, name), null), field), $"{field} \"{name}\" is not {id:x8}");
            Assert.True(named.Add((field, id)), $"{field} {id:x8} twice");
        }
        // every choice of the creator's lists has a name (a style whose name repeats too: four "Pony Bun"s)
        void Each<T>(string field, IEnumerable<T> list, Func<T, uint> id)
        {
            foreach (var x in list) Assert.True(named.Contains((field, id(x))), $"{field} {id(x):x8} has no launcher name");
        }
        Each("body", new[] { 0u, 1u }, static b => b);
        Each("preset", CharacterCatalog.Presets.Where(static p => p.Offered), static p => p.Id.Value);
        Each("voice", CharacterCatalog.Voices, static v => v.Id.Value);
        Each("hair", CharacterCatalog.HairStyles, static s => s.Id.Value);
        Each("beard", CharacterCatalog.Beards, static s => s.Id.Value);
        Each("hairColor", CharacterCatalog.HairColors, static c => c.Id.Value);
        Each("beardColor", CharacterCatalog.HairColors, static c => c.Id.Value);
        Each("skin", CharacterCatalog.SkinColors, static c => c.Id.Value);
        Each("eyeBrows", CharacterCatalog.EyeBrowColors, static c => c.Id.Value);
        Each("eyes", CharacterCatalog.EyeColors, static c => c.Id.Value);
        Assert.Contains(CharacterCatalog.HairStyles.GroupBy(static s => s.DisplayName, StringComparer.OrdinalIgnoreCase), static g => g.Count() > 1);
    }
}
