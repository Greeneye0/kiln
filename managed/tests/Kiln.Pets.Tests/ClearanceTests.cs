// SPDX-License-Identifier: MIT
// Measured path clearance (19d §4.3a, gate C6): clearance.json format 1, keyed by creature, scale and game build, checked
// against the body it was measured on; the server operator's profiles, then the defining mod's, then Kiln's shipped ones; a
// changed body means catch-up only (ClearanceMappingUnverified), a game update does not (the running build's profiles first,
// then the other builds' with the same body), and the follower asks for exactly the accepted pair.
using System.Numerics;
using System.Text.Json.Nodes;
using Kiln;
using Xunit;

namespace Kiln.PetsTests;

public sealed class ClearanceTests : IDisposable
{
    private const int Build = 1287369;
    private static readonly PetClearanceBody Wolf = new(0, 2, 0.8, 1.4);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kiln-pets-clearance-" + Guid.NewGuid().ToString("N"));
    private readonly PetDefinition _def = new() { Id = "mod-a:wolf", Creature = "game:enemy_wildbeast_wolf" };
    private double _clock;

    public ClearanceTests()
    {
        Directory.CreateDirectory(_dir);
        OffTickPoller.InlineForTests = true;  // the files are looked at when the recheck is due, on this thread (in a game: off the tick)
        PetClearance.ResetForTests();
        PetFollower.ResetForTests();
        PetClearance.SourcesOn = true;
        PetClearance.GameBuild = () => Build;
        PetClearance.BodyOf = _ => Wolf;
        PetClearance.ShippedJson = () => null;
        PetClearance.ServerFile = () => Path.Combine(_dir, "server", "clearance.json");
        PetClearance.ModFolder = id => Path.Combine(_dir, "mods", id.ToLowerInvariant());
        PetClearance.Clock = () => _clock;
    }

    public void Dispose()
    {
        PetClearance.ResetForTests();
        PetFollower.ResetForTests();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static string Profile(string creature = "game:enemy_wildbeast_wolf", double scale = 1, int game = Build, double h = 1, double v = 2,
        PetClearanceBody? body = null)
    {
        var b = body ?? Wolf;
        var o = new JsonObject
        {
            ["creature"] = creature, ["scale"] = scale, ["game"] = game, ["horizontalSpace"] = h, ["verticalSpace"] = v,
            ["body"] = BodyJson(b, Math.Abs(b.TemplateScale - 1) > 1e-9),
            ["calibration"] = new JsonObject { ["lab"] = "test" },
        };
        return o.ToJsonString();
    }

    /// <summary>A body profile ("match": "body"): every walking creature with the body.</summary>
    private static string BodyProfile(PetClearanceBody body, double scale = 1, int game = Build, double h = 0.5, double v = 2) => new JsonObject
    {
        ["match"] = "body", ["scale"] = scale, ["game"] = game, ["horizontalSpace"] = h, ["verticalSpace"] = v,
        ["body"] = BodyJson(body, true),
        ["calibration"] = new JsonObject { ["lab"] = "test", ["templates"] = new JsonArray("game:a", "game:b", "game:c") },
    }.ToJsonString();

    private static JsonObject BodyJson(PetClearanceBody b, bool withScale)
    {
        var o = new JsonObject { ["walkerRadius"] = b.WalkerRadius, ["walkerHeight"] = b.WalkerHeight, ["colliderWidth"] = b.ColliderWidth, ["colliderHeight"] = b.ColliderHeight };
        if (withScale) o["templateScale"] = b.TemplateScale;
        return o;
    }

    private static string File1(params string[] profiles) => $"{{\"format\": 1, \"profiles\": [{string.Join(",", profiles)}]}}";

    private DateTime _written = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private void Put(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        // PetClearance reads a file again when its write time changed; two writes within one tick of the system clock
        // (about 15 ms on Windows) can share it, so each write here gets a write time of its own
        _written = _written.AddSeconds(1);
        File.SetLastWriteTimeUtc(path, _written);
    }

    private string ServerFile => Path.Combine(_dir, "server", "clearance.json");
    private string ModFile(string mod) => Path.Combine(_dir, "mods", mod, "pets", "clearance.json");

    // ---- the format ----

    [Fact]
    public void A_format_1_file_gives_its_measured_profiles()
    {
        var list = PetClearance.Parse(File1(Profile(h: 1, v: 2), Profile("game:enemy_vukah_melee", 1.5, Build, 0.5, 3)), "test", out var problems);
        Assert.Empty(problems);
        Assert.Equal(2, list.Count);
        Assert.Equal(new PetClearanceEntry("game:enemy_wildbeast_wolf", 1, Build, new PetClearanceProfile(1, 2), Wolf, "test"), list[0]);
        Assert.Equal((1.5, 0.5, 3.0), (list[1].Scale, list[1].Profile.HorizontalSpace, list[1].Profile.VerticalSpace));
    }

    [Fact]
    public void A_profile_without_its_game_build_or_its_body_or_out_of_range_is_left_out_and_named()
    {
        var noGame = """{"creature": "game:a", "scale": 1, "horizontalSpace": 1, "verticalSpace": 2, "body": {"walkerRadius": 0, "walkerHeight": 2, "colliderWidth": 1, "colliderHeight": 1}}""";
        var noBody = """{"creature": "game:b", "scale": 1, "game": 5, "horizontalSpace": 1, "verticalSpace": 2}""";
        var badScale = Profile("game:c", 9);
        var badSpace = Profile("game:d", 1, Build, -1, 2);
        var badId = Profile("wolf");
        var list = PetClearance.Parse(File1(noGame, noBody, badScale, badSpace, badId, Profile()), "test", out var problems);
        Assert.Single(list);
        Assert.Equal(5, problems.Count);
        Assert.Contains(problems, p => p.Contains("game:a") && p.Contains("\"game\""));
        Assert.Contains(problems, p => p.Contains("game:b") && p.Contains("\"body\""));
        Assert.Contains(problems, p => p.Contains("game:c") && p.Contains("scale"));
        Assert.Contains(problems, p => p.Contains("game:d") && p.Contains("horizontalSpace"));
        Assert.Contains(problems, p => p.Contains("profiles[4]") && p.Contains("Kiln id"));
    }

    [Fact]
    public void The_unbuilt_bare_list_and_other_formats_give_nothing()
    {
        Assert.Empty(PetClearance.Parse("""[{"creature": "game:a", "scale": 1, "horizontalSpace": 1, "verticalSpace": 2}]""", "t", out var p1));
        Assert.Contains("bare list", Assert.Single(p1));
        Assert.Empty(PetClearance.Parse("""{"format": 2, "profiles": []}""", "t", out var p2));
        Assert.Single(p2);
        Assert.Empty(PetClearance.Parse("{not json", "t", out var p3));
        Assert.StartsWith("not JSON", Assert.Single(p3));
    }

    [Fact]
    public void The_shipped_profiles_embedded_in_Kiln_Pets_are_a_valid_format_1_file()
    {
        PetClearance.ResetForTests();   // the real resource reader
        using var s = typeof(PetClearance).Assembly.GetManifestResourceStream(PetClearance.ShippedResource);
        Assert.NotNull(s);
        var text = new StreamReader(s!).ReadToEnd();
        PetClearance.Parse(text, "shipped", out var problems);
        Assert.Empty(problems);
        Assert.Equal(PetClearance.Format, JsonNode.Parse(text)!["format"]!.GetValue<int>());
    }

    /// <summary>The game creatures Kiln calibrated (tools/pets-clearance, gate C6, on a dedicated lab server): the creature, its
    /// scale, its body as measured (walker radius and height, collider width and height) and the pair that passed and vouches
    /// for the body (no gap or headroom one cell narrower or lower than it left unmeasured). Spider Mama, the Vukah Bonehunter
    /// and the Drak'Dal Hunter (2 m wide) stalled in the 1.5 m gap HorizontalSpace 0.5 takes, so they walk open ground only.
    /// PETS-4 (owner 11-28): the 1 m wide bodies walk the 1 m gaps HorizontalSpace 0 finds (it never finds a 0.5 m one), and
    /// the beasts up to 1.5 m tall walk under the 1.5 m ceilings VerticalSpace 1.5 finds; the scale 1.5 profiles were not
    /// measured again.</summary>
    public static TheoryData<string, double, double, double, double, double, double, double> Calibrated => new()
    {
        { "game:enemy_vukah_melee", 1, 0, 2, 1, 2, 0, 2 },
        { "game:enemy_lizardpeopledrak03_elite_melee", 1, 0, 2, 1, 2, 0, 2 },
        { "game:enemy_fogger_soldier01", 1, 0, 2, 1, 2, 0, 2 },
        { "game:enemy_fog_predator", 1, 0, 2, 1, 2, 0, 2 },
        { "game:enemy_vukah_melee_elite_armored", 1, 0, 2, 1, 2.5, 0, 3 },
        { "game:enemy_vukah_melee_elite_unarmored_wip", 1, 0, 2, 1, 2.5, 0, 3 },
        { "game:base_enemy_vukah_melee_elite_hookpte", 1, 0, 2, 1, 2.5, 0, 3 },
        { "game:enemy_wildbeast_wolf_earlygame", 1, 0, 2, 1, 1, 0, 1.5 },
        { "game:enemy_wildbeast_wolf_earlygame", 1.5, 0, 2, 1, 1, 2, 3 },
        { "game:enemy_wildbeast_wolf_hook_ag2", 1, 0, 2, 1, 1, 0, 1.5 },
        { "game:enemy_wildbeast_boar", 1, 0, 2, 1, 1, 0, 1.5 },
        { "game:enemy_wildbeast_boar", 1.5, 0, 2, 1, 1, 0.5, 3 },
        { "game:enemy_fogger_wildbeast_infestedboar", 1, 0, 2, 1, 1.5, 0, 1.5 },
        { "game:enemy_wildbeast_sabertooth", 1, 0, 2, 1, 1, 0, 1.5 },
        { "game:enemy_scavenger_hound", 1, 0, 2, 1, 1, 0, 1.5 },
        { "game:enemy_scavenger_hound", 1.5, 0, 2, 1, 1, 0.5, 2 },
        { "game:enemy_skeleton_hound", 1, 0, 2, 1, 1, 0, 1.5 },
        { "game:enemy_wildbeast_spiderant_melee", 1, 0, 2, 1, 1, 0, 1.5 },
        { "game:enemy_wildbeast_spiderant_huge_hookpte", 1, 0, 2, 2, 2, 2, 3 },
        { "game:enemy_vukah_ranger_elite_hive_tyrant", 1, 0, 2, 2, 2, 2, 3 },
        { "game:enemy_lizardpeopledrak02_ranger", 1, 0, 2, 2, 2, 2, 3 },
        { "game:enemy_wildbeast_rat_hook", 1, 0, 2, 0.75, 0.75, 0, 1.5 },
        { "game:enemy_wildbeast_rat_coldheights_variation_hook", 1, 0, 2, 0.75, 0.75, 0, 1.5 },
    };

    /// <summary>The game's wildlife and farm creatures Kiln calibrated (PETS-3, the same gate on a dedicated lab server; they
    /// have no enemy AI, so no native walk to compare with): the tameable animals (dogs, cats, goats, the capybara, bunnies,
    /// the cat-deer, turkeys and desert birds, the yak) and the farm babies. Their bodies are small (0.3 to 1 m wide, at most
    /// 1.6 m tall). PETS-4 (owner 11-28) measured them again on the low course: every one walks the 1 m gaps
    /// HorizontalSpace 0 finds; those 1 m tall or less (cats, bunnies, farm babies) walk under the 1 m ceilings
    /// VerticalSpace 1 finds, now that VerticalSpace 1 refused the 0.5 m one; those up to 1.5 m under 1.5 m ceilings; the
    /// 1.6 m yak baby keeps VerticalSpace 2.</summary>
    public static TheoryData<string, double, double, double, double, double, double, double> CalibratedWildlife => new()
    {
        { "game:animal_wildlife_dog_05_white_ag2", 1, 0, 2, 0.4, 1.2, 0, 1.5 },
        { "game:animal_wildlife_dog_01_bright_ag2", 1, 0, 2, 0.4, 1.2, 0, 1.5 },
        { "game:animal_wildlife_dog_03_dark_ag2", 1, 0, 2, 0.4, 1.2, 0, 1.5 },
        { "game:animal_wildlife_cat_01_black_ag2", 1, 0, 2, 0.35, 0.8, 0, 1 },
        { "game:animal_wildlife_cat_02_striped_ag2", 1, 0, 2, 0.35, 0.8, 0, 1 },
        { "game:animal_wildlife_cat_03_bright_ag2", 1, 0, 2, 0.35, 0.8, 0, 1 },
        { "game:animal_wildlife_t1_goat_ag2", 1, 0, 2, 0.3, 1.4, 0, 1.5 },
        { "game:animal_wildlife_t5_goat_coldheights_variation_mountaingoat", 1, 0, 2, 0.3, 1.4, 0, 1.5 },
        { "game:animal_wildlife_t6_capybara_ag2", 1, 0, 2, 0.3, 1.4, 0, 1.5 },
        { "game:animal_wildlife_t2_bunny_ag2", 1, 0, 2, 0.3, 1, 0, 1 },
        { "game:base_animal_wildlife_t2_bunny_ag2", 1, 0, 2, 0.3, 1, 0, 1 },
        { "game:placement_helper_t2_animal_farm_bunny", 1, 0, 2, 0.3, 1, 0, 1 },
        { "game:animal_wildlife_t3_bird_turkey_ag2", 1, 0, 2, 0.5, 1.5, 0, 1.5 },
        { "game:animal_wildlife_t4_bird_desert_ag2", 1, 0, 2, 0.5, 1.5, 0, 1.5 },
        { "game:placement_helper_t3_animal_farm_turkey", 1, 0, 2, 0.5, 1.5, 0, 1.5 },
        { "game:animal_wildlife_t2_catdeer_ag2", 1, 0, 2, 0.5, 1.4, 0, 1.5 },
        { "game:placement_helper_t2_animal_farm_catdeer", 1, 0, 2, 0.5, 1.4, 0, 1.5 },
        { "game:animal_wildlife_t5_yak_ag2", 1, 1, 2, 1, 1.3, 0, 1.5 },
        { "game:placement_helper_t5_animal_farm_yak", 1, 1, 2, 1, 1.3, 0, 1.5 },
        { "game:animal_baby_t1_goat", 1, 0, 2, 0.4, 1, 0, 1 },
        { "game:animal_baby_t3_turkey", 1, 0, 2, 0.4, 1, 0, 1 },
        { "game:animal_baby_t4_bird_desert", 1, 0, 2, 0.4, 1, 0, 1 },
        { "game:animal_baby_t5_mountaingoat", 1, 0, 2, 0.4, 1, 0, 1 },
        { "game:animal_baby_t2_bunny", 1, 0, 2, 0.3, 0.7, 0, 1 },
        { "game:animal_baby_t2_catdeer", 1, 0, 2, 0.4, 1.25, 0, 1.5 },
        { "game:animal_baby_t5_yak", 1, 0, 2, 0.3, 1.6, 0, 2 },
        { "game:animal_baby_t6_capybara", 1, 0, 2, 0.3, 1.25, 0, 1.5 },
        { "game:animal_baby_t4_sanddigger", 1, 0, 2, 1, 1, 0, 1.5 },
    };

    [Theory]
    [MemberData(nameof(Calibrated))]
    [MemberData(nameof(CalibratedWildlife))]
    public void Kiln_ships_the_measured_pair_of_each_calibrated_creature_for_its_game_build_and_body(string creature, double scale,
        double walkerRadius, double walkerHeight, double colliderWidth, double colliderHeight, double h, double v)
    {
        PetClearance.ResetForTests();   // the real shipped resource
        PetClearance.SourcesOn = true;
        PetClearance.GameBuild = () => Build;
        // not a walker's body: only the creature's own profile can answer (no body profile stands in for it)
        PetClearance.BodyOf = _ => new PetClearanceBody(walkerRadius, walkerHeight, colliderWidth, colliderHeight) { Walker = false };
        PetClearance.ServerFile = () => ServerFile;
        PetClearance.ModFolder = id => Path.Combine(_dir, "mods", id);
        PetClearance.Clock = () => _clock;
        var def = new PetDefinition { Id = "mod-a:pet", Creature = creature, Level = new PetLevelPolicy { Scale = scale } };
        Assert.Equal(new PetClearanceProfile(h, v), PetClearance.For(def, out var why));
        Assert.Null(why);
        // measured at that scale only
        Assert.Null(PetClearance.For(def with { Level = new PetLevelPolicy { Scale = 2 } }, out _));
        // a game update: the body is the same, so the measurement still counts
        PetClearance.GameBuild = () => Build + 1;
        Assert.Equal(new PetClearanceProfile(h, v), PetClearance.For(def, out why));
        Assert.Null(why);
    }

    /// <summary>The bodies Kiln ships a body profile for (scale 1, game build 1287369): three or more walking creatures with
    /// the body calibrated, the best pair every one of them passes (collider 1 x 2: 300 of the game's walking enemy templates;
    /// 1 x 1: 31; 2 x 2: 8; 1 x 2.5: 3).</summary>
    public static TheoryData<double, double, double, double, double, double> CalibratedBodies => new()
    {
        { 0, 2, 1, 2, 0, 2 },
        { 0, 2, 1, 1, 0, 1.5 },
        { 0, 2, 1, 2.5, 0, 3 },
        { 0, 2, 2, 2, 2, 3 },
    };

    /// <summary>The wildlife and farm bodies Kiln ships a body profile for (PETS-3, PETS-4; scale 1, game build 1287369), three
    /// or more creatures of each calibrated: the dogs' 0.4 x 1.2 (10 templates: the five wild dogs and their placement
    /// helpers), the cats' 0.35 x 0.8 (6), the goats' and the capybara's 0.3 x 1.4 (6), the bunnies' 0.3 x 1 (3), the
    /// turkey's and the desert bird's 0.5 x 1.5 (4), the farm babies' 0.4 x 1 (4). The 1 x 1 and 1 x 2 enemy body profiles
    /// cover the wildlife and farm templates with those bodies too (the farm sand digger baby, calibrated, agreed).</summary>
    public static TheoryData<double, double, double, double, double, double> CalibratedWildlifeBodies => new()
    {
        { 0, 2, 0.4, 1.2, 0, 1.5 },
        { 0, 2, 0.35, 0.8, 0, 1 },
        { 0, 2, 0.3, 1.4, 0, 1.5 },
        { 0, 2, 0.3, 1, 0, 1 },
        { 0, 2, 0.5, 1.5, 0, 1.5 },
        { 0, 2, 0.4, 1, 0, 1 },
    };

    [Theory]
    [MemberData(nameof(CalibratedBodies))]
    [MemberData(nameof(CalibratedWildlifeBodies))]
    public void Kiln_ships_a_body_profile_for_every_walking_creature_of_each_calibrated_body(double walkerRadius, double walkerHeight,
        double colliderWidth, double colliderHeight, double h, double v)
    {
        PetClearance.ResetForTests();   // the real shipped resource
        PetClearance.SourcesOn = true;
        PetClearance.GameBuild = () => Build;
        var body = new PetClearanceBody(walkerRadius, walkerHeight, colliderWidth, colliderHeight);
        PetClearance.BodyOf = _ => body;
        PetClearance.ServerFile = () => ServerFile;
        PetClearance.ModFolder = id => Path.Combine(_dir, "mods", id);
        PetClearance.Clock = () => _clock;
        // a creature Kiln never calibrated on its own, with that body
        var def = new PetDefinition { Id = "mod-a:pet", Creature = "game:enemy_scavenger_melee01" };
        Assert.Equal(new PetClearanceProfile(h, v), PetClearance.For(def, out var why));
        Assert.Null(why);
        // not at another scale, not for a body that does not walk, not with another template scale; after a game update still
        Assert.Null(PetClearance.For(def with { Level = new PetLevelPolicy { Scale = 2 } }, out _));
        PetClearance.BodyOf = _ => body with { Walker = false };
        Assert.Null(PetClearance.For(def, out _));
        PetClearance.BodyOf = _ => body with { TemplateScale = 1.3 };
        Assert.Null(PetClearance.For(def, out _));
        PetClearance.BodyOf = _ => body;
        PetClearance.GameBuild = () => Build + 1;
        Assert.Equal(new PetClearanceProfile(h, v), PetClearance.For(def, out _));
    }

    [Fact]
    public void Kiln_ships_the_cold_heights_bunny_profile_for_its_own_template_scale_only()
    {
        // the one calibrated wildlife template with a scale of its own (1.4): its creature profile names that scale
        PetClearance.ResetForTests();   // the real shipped resource
        PetClearance.SourcesOn = true;
        PetClearance.GameBuild = () => Build;
        PetClearance.ServerFile = () => ServerFile;
        PetClearance.ModFolder = id => Path.Combine(_dir, "mods", id);
        PetClearance.Clock = () => _clock;
        var body = new PetClearanceBody(0, 2, 0.3, 1) { TemplateScale = 1.4, Walker = false };
        PetClearance.BodyOf = _ => body;
        var def = new PetDefinition { Id = "mod-a:pet", Creature = "game:animal_wildlife_bunny_coldheights_variation" };
        Assert.Equal(new PetClearanceProfile(0, 1.5), PetClearance.For(def, out var why));   // 1.4 m tall at its own scale (PETS-4)
        Assert.Null(why);
        // the same template at scale 1 would be another body
        PetClearance.BodyOf = _ => body with { TemplateScale = 1 };
        Assert.Null(PetClearance.For(def, out why));
        Assert.Contains("changed since its path clearance was measured", why);
    }

    [Fact]
    public void Kiln_ships_the_best_pair_every_creature_of_a_body_passes_and_none_for_too_few_creatures()
    {
        // 1 x 1 at scale 1.5: the hound, the boar and the wolf chose three pairs (0.5/2, 0.5/3, 2/3); the body profile is the
        // best pair all three pass and vouch for, 2/3 (open ground; PETS-4's body rule). A 0.75 m rat body: two creatures only.
        PetClearance.ResetForTests();
        PetClearance.SourcesOn = true;
        PetClearance.GameBuild = () => Build;
        PetClearance.ServerFile = () => ServerFile;
        PetClearance.ModFolder = id => Path.Combine(_dir, "mods", id);
        PetClearance.Clock = () => _clock;
        var def = new PetDefinition { Id = "mod-a:pet", Creature = "game:enemy_scavenger_melee01" };
        PetClearance.BodyOf = _ => new PetClearanceBody(0, 2, 1, 1);
        Assert.Equal(new PetClearanceProfile(2, 3), PetClearance.For(def with { Level = new PetLevelPolicy { Scale = 1.5 } }, out var why));
        Assert.Null(why);
        // the three calibrated creatures keep their own pairs (a creature profile wins over a body profile)
        Assert.Equal(new PetClearanceProfile(0.5, 2), PetClearance.For(def with { Creature = "game:enemy_scavenger_hound", Level = new PetLevelPolicy { Scale = 1.5 } }, out _));
        PetClearance.BodyOf = _ => new PetClearanceBody(0, 2, 0.75, 0.75);
        Assert.Null(PetClearance.For(def, out _));
    }

    // ---- the answer ----

    [Fact]
    public void Without_any_profile_the_creature_is_unverified()
    {
        Assert.Null(PetClearance.For(_def, out var why));
        Assert.StartsWith("ClearanceMappingUnverified: no measured path clearance for game:enemy_wildbeast_wolf at scale 1", why);
    }

    [Fact]
    public void A_profile_of_the_running_build_and_body_is_accepted()
    {
        Put(ServerFile, File1(Profile(h: 1, v: 2)));
        Assert.Equal(new PetClearanceProfile(1, 2), PetClearance.For(_def, out var why));
        Assert.Null(why);
    }

    [Fact]
    public void An_older_profile_with_the_same_body_is_taken_and_logged_once()
    {
        var notes = new List<string>();
        PetClearance.Note = notes.Add;
        Put(ServerFile, File1(Profile(game: Build - 1, h: 0.5, v: 2)));
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(new PetClearanceProfile(0.5, 2), PetClearance.For(_def, out var why));
            Assert.Null(why);
        }
        PetClearance.For(_def with { Id = "mod-b:wolf" }, out _);   // another definition of the same creature: the same line
        Assert.Equal(Build - 1, PetClearance.Accepted(_def, out _)!.Game);   // what kiln:clearance shows
        var note = Assert.Single(notes);
        Assert.Contains("game:enemy_wildbeast_wolf at scale 1", note);
        Assert.Contains("measured on game build 1287368", note);
        Assert.Contains("this server runs build 1287369", note);
        Assert.Contains("body is still the same", note);
        Assert.Contains("new calibration would confirm it", note);
    }

    [Fact]
    public void With_a_changed_body_an_older_profile_is_refused()
    {
        var notes = new List<string>();
        PetClearance.Note = notes.Add;
        Put(ServerFile, File1(Profile(game: Build - 1)));
        PetClearance.BodyOf = _ => Wolf with { ColliderWidth = 1.2 };
        Assert.Null(PetClearance.For(_def, out var why));
        Assert.StartsWith("ClearanceMappingUnverified: the body of game:enemy_wildbeast_wolf changed since its path clearance was measured", why);
        Assert.Empty(notes);
    }

    [Fact]
    public void The_newest_of_two_older_ones_wins()
    {
        var notes = new List<string>();
        foreach (var file in new[] { File1(Profile(game: Build - 2, h: 2, v: 3), Profile(game: Build - 1, h: 0.5, v: 2)),
                                     File1(Profile(game: Build - 1, h: 0.5, v: 2), Profile(game: Build - 2, h: 2, v: 3)) })
            Assert.Equal(new PetClearanceProfile(0.5, 2), Answer(file, null, null, body: Wolf));
        // within a source the build counts before creature or body; of one build the creature's own profile
        var creature = Profile(game: Build - 2, h: 2, v: 3);
        Assert.Equal(new PetClearanceProfile(1, 1), Answer(File1(creature, BodyProfile(Wolf, game: Build - 1, h: 1, v: 1)), null, null, body: Wolf));
        Assert.Equal(new PetClearanceProfile(2, 3), Answer(File1(BodyProfile(Wolf, game: Build - 2, h: 1, v: 1), creature), null, null, body: Wolf));
        // an earlier source's older one before a later source's newer one; the operator's over the mod's is said, as before
        Assert.Equal(new PetClearanceProfile(2, 3), Answer(File1(creature), File1(Profile(game: Build - 1, h: 0.5, v: 1)), null, notes: notes, body: Wolf));
        Assert.Equal(2, notes.Count);
        Assert.Contains("overrides mod mod-a's creature profile", notes[0]);
        Assert.Contains("measured on game build 1287367", notes[1]);
    }

    [Fact]
    public void An_unknown_game_build_takes_an_older_profile_too()
    {
        var notes = new List<string>();
        PetClearance.Note = notes.Add;
        Put(ServerFile, File1(Profile(h: 1, v: 2)));
        PetClearance.GameBuild = () => null;
        Assert.Equal(new PetClearanceProfile(1, 2), PetClearance.For(_def, out var why));
        Assert.Null(why);
        Assert.Contains("does not know which build this server runs", Assert.Single(notes));
        PetClearance.BodyOf = _ => Wolf with { WalkerRadius = 0.5 };
        Assert.Null(PetClearance.For(_def, out why));
        Assert.Contains("changed since its path clearance was measured", why);
    }

    [Fact]
    public void A_changed_body_invalidates_the_profile_and_an_unreadable_one_verifies_nothing()
    {
        Put(ServerFile, File1(Profile()));
        PetClearance.BodyOf = _ => Wolf with { ColliderWidth = 1.2 };
        Assert.Null(PetClearance.For(_def, out var why));
        Assert.Contains("changed since its path clearance was measured", why);
        Assert.Contains("collider width 0.8", why);
        Assert.Contains("collider width 1.2", why);
        PetClearance.BodyOf = _ => null;
        Assert.Null(PetClearance.For(_def, out why));
        Assert.Contains("cannot be read here", why);
    }

    [Fact]
    public void A_profile_is_per_scale()
    {
        Put(ServerFile, File1(Profile(scale: 1)));
        var big = _def with { Level = new PetLevelPolicy { Scale = 1.5 } };
        Assert.Null(PetClearance.For(big, out var why));
        Assert.Contains("at scale 1.5", why);
        Assert.NotNull(PetClearance.For(_def, out _));
    }

    [Fact]
    public void The_operators_server_file_comes_first_then_the_defining_mods_own_for_its_pets_only_then_Kilns()
    {
        // owner 11-27: the server operator's profile wins (it can override a mod's profile for that mod's pets)
        Put(ServerFile, File1(Profile(h: 1, v: 2)));
        PetClearance.ShippedJson = () => File1(Profile(h: 2, v: 3));
        Put(ModFile("mod-a"), File1(Profile(h: 0.5, v: 1)));
        Assert.Equal(new PetClearanceProfile(1, 2), PetClearance.For(_def, out _));
        Assert.Equal(new PetClearanceProfile(1, 2), PetClearance.For(_def with { Id = "mod-b:wolf" }, out _));
        // the operator removes its entry (the undo): the mod's own profile for its pets, Kiln's for another mod's
        File.Delete(ServerFile);
        _clock += 11;
        Assert.Equal(new PetClearanceProfile(0.5, 1), PetClearance.For(_def, out _));
        Assert.Equal(new PetClearanceProfile(2, 3), PetClearance.For(_def with { Id = "mod-b:wolf" }, out _));
    }

    [Fact]
    public void An_operator_profile_overriding_a_mods_is_noted_once_per_creature()
    {
        var notes = new List<string>();
        PetClearance.Note = notes.Add;
        Put(ServerFile, File1(Profile(h: 1, v: 2), Profile("game:enemy_wildbeast_boar", h: 1, v: 2)));
        Put(ModFile("mod-a"), File1(Profile(h: 0.5, v: 1), Profile("game:enemy_wildbeast_boar", h: 0.5, v: 1)));
        for (var i = 0; i < 3; i++) Assert.Equal(new PetClearanceProfile(1, 2), PetClearance.For(_def, out _));
        var wolf = Assert.Single(notes);
        Assert.Contains("game:enemy_wildbeast_wolf", wolf);
        Assert.Contains("mod-a", wolf);
        PetClearance.For(_def with { Creature = "game:enemy_wildbeast_boar" }, out _);
        Assert.Equal(2, notes.Count);
        // no mod profile under it (another mod's pet; or the server file alone): no override, no note
        PetClearance.For(_def with { Id = "mod-b:wolf" }, out _);
        Assert.Equal(2, notes.Count);
    }

    [Fact]
    public void An_exact_profile_beats_an_older_one_of_an_earlier_source()
    {
        var notes = new List<string>();
        PetClearance.Note = notes.Add;
        Put(ServerFile, File1(Profile(game: Build - 1, h: 1, v: 1)));
        Put(ModFile("mod-a"), File1(Profile(game: Build - 1, h: 0.5, v: 1)));
        PetClearance.ShippedJson = () => File1(BodyProfile(Wolf, h: 2, v: 3));
        Assert.Equal(new PetClearanceProfile(2, 3), PetClearance.For(_def, out _));
        Assert.Empty(notes);   // nothing older was taken, and the operator's older one overrode nothing
    }

    [Fact]
    public void A_changed_file_is_read_again_after_the_recheck_interval()
    {
        Assert.Null(PetClearance.For(_def, out _));
        Put(ServerFile, File1(Profile()));
        _clock += 1;
        Assert.Null(PetClearance.For(_def, out _));   // within 10 s: the earlier answer
        _clock += 10;
        Assert.NotNull(PetClearance.For(_def, out _));
    }

    [Fact]
    public void A_test_override_applies_whatever_the_build_and_body()
    {
        PetClearance.GameBuild = () => null;
        PetClearance.BodyOf = _ => null;
        PetClearance.SetForTests("game:enemy_wildbeast_wolf", 1, new PetClearanceProfile(0.5, 3));
        Assert.Equal(new PetClearanceProfile(0.5, 3), PetClearance.For(_def, out _));
        PetClearance.SetForTests("game:enemy_wildbeast_wolf", 1, null);
        Assert.Null(PetClearance.For(_def, out _));
    }

    [Fact]
    public void The_build_number_comes_from_Kilns_build_record_of_the_running_exe()
    {
        var sha = new string('a', 64);
        var path = Path.Combine(_dir, "sigdb", "builds", "server", sha + ".json");
        try
        {
            Put(path, $$"""{"sha256":"{{sha}}","side":"server","svn":{{Build}}}""");
            RunningGame.Configure(sha, _dir, "server");
            PetClearance.GameBuild = () => RunningGame.Record.Svn;
            Put(ServerFile, File1(Profile()));
            Assert.NotNull(PetClearance.For(_def, out _));
            RunningGame.Configure(sha, _dir, "client");
            Assert.Null(PetClearance.GameBuild());
            Put(path, $$"""{"sha256":"wrong","side":"server","svn":{{Build}}}""");
            RunningGame.Configure(sha, _dir, "server");
            Assert.Null(PetClearance.GameBuild());
            Put(path, $$"""{"sha256":"{{sha}}","side":"client","svn":{{Build}}}""");
            RunningGame.Configure(sha, _dir, "server");
            Assert.Null(PetClearance.GameBuild());
        }
        finally { RunningGame.SetForTests(false, null); }
    }

    // ---- the follower asks for exactly the accepted pair ----

    private sealed class Mover : IPetMover
    {
        public readonly List<PetClearanceProfile> Asked = [];
        public WorldPosition At = new(0, 0, 0);
        public bool CanDrive(PetBody body) => true;
        public bool Fighting(PetBody body) => false;
        public WorldPosition? Position(PetBody body) => At;
        public void Write(PetBody body, Vector3 move, Vector3 look, uint speed) { }
        public object? RequestPath(PetBody body, WorldPosition from, WorldPosition to, PetClearanceProfile clearance)
        {
            Asked.Add(clearance);
            return new object();
        }
        public (PetRoute? Route, string? Refusal)? PollPath(object request) => null;
        public void CancelPath(object request) { }
        public bool Teleport(PetBody body, WorldPosition to) => false;
        public WorldPosition? SafeGround(WorldPosition near, double min, double max, PetDefinition def, EntityId owner, EntityId pet, PlacementSearch? search = null) => null;
        public void Guard(PetBody body, EntityId owner) { }
        public void Attack(PetBody body, EntityId target) { }
        public bool TargetAlive(EntityRef target) => false;
        public OwnerAir AirOf(EntityId owner) => OwnerAir.No;
    }

    private (PetFollower F, Mover M) Follow(PetDefinition def)
    {
        var m = new Mover();
        var f = new PetFollower();
        var pet = new PetRecord { Id = new PetId(Guid.NewGuid()), Body = new PetBody(new EntityRef(new EntityId(3000), 1), 1, 1), Presence = PetPresence.Live, Life = PetLife.Ready };
        var owner = new PetOwner(new CharacterKey(1, Guid.NewGuid()), new EntityRef(new EntityId(1), 1), new WorldPosition(20, 0, 0), 10, 1);
        f.Step(pet, def, owner, m, 0);
        return (f, m);
    }

    [Fact]
    public void The_follower_asks_for_the_measured_pair_of_the_running_build()
    {
        Put(ServerFile, File1(Profile(game: Build - 1, h: 2, v: 3), Profile(h: 0.5, v: 2)));
        var (f, m) = Follow(_def with { Movement = new PetMovementPolicy { AllowCatchUp = false } });
        Assert.Equal(new PetClearanceProfile(0.5, 2), Assert.Single(m.Asked));
        Assert.Null(f.Limited);
    }

    [Fact]
    public void After_a_game_update_the_follower_walks_the_older_measurements_pair()
    {
        Put(ServerFile, File1(Profile(game: Build - 1, h: 0.5, v: 2)));
        var (f, m) = Follow(_def with { Movement = new PetMovementPolicy { AllowCatchUp = false } });
        Assert.Equal(new PetClearanceProfile(0.5, 2), Assert.Single(m.Asked));
        Assert.Null(f.Limited);
    }

    [Fact]
    public void With_a_changed_body_the_follower_walks_no_route_and_says_why()
    {
        Put(ServerFile, File1(Profile(game: Build - 1)));
        PetClearance.BodyOf = _ => Wolf with { ColliderWidth = 1.2 };
        var (f, m) = Follow(_def with { Movement = new PetMovementPolicy { AllowCatchUp = false } });
        Assert.Empty(m.Asked);
        Assert.StartsWith("ClearanceMappingUnverified: the body of game:enemy_wildbeast_wolf changed", f.Limited);
    }

    // ---- the review (dev32 review-pets-clearance) ----

    [Fact]
    public void A_game_creature_named_in_another_case_gets_its_profile()
    {
        // the creatures registry resolves game ids whatever their case, and the game's template names are mixed case
        Put(ServerFile, File1(Profile(h: 0.5, v: 2)));
        Assert.Equal(new PetClearanceProfile(0.5, 2), PetClearance.For(_def with { Creature = "game:Enemy_WildBeast_Wolf" }, out var why));
        Assert.Null(why);
        // a creature block's id is its mod's, exactly
        _clock += 11;
        Put(ServerFile, File1(Profile("mod-a:wolfling")));
        Assert.NotNull(PetClearance.For(_def with { Creature = "mod-a:wolfling" }, out _));
        Assert.Null(PetClearance.For(_def with { Creature = "mod-a:Wolfling" }, out _));
    }

    [Fact]
    public void The_templates_own_scale_is_part_of_the_body_it_was_measured_on()
    {
        // a creature block's Body.Scale is the template's ScaleComponent.uniformScale: a profile measured at 1 is not its
        Put(ServerFile, File1(Profile()));
        PetClearance.BodyOf = _ => Wolf with { TemplateScale = 1.5 };
        Assert.Null(PetClearance.For(_def, out var why));
        Assert.Contains("changed since its path clearance was measured", why);
        Assert.Contains("template scale 1.5", why);
        _clock += 11;
        Put(ServerFile, File1(Profile(body: Wolf with { TemplateScale = 1.5 })));
        Assert.NotNull(PetClearance.For(_def, out _));
        var parsed = PetClearance.Parse(File1(Profile(body: Wolf with { TemplateScale = 1.5 }), Profile()), "t", out var problems);
        Assert.Empty(problems);
        Assert.Equal(new[] { 1.5, 1.0 }, parsed.Select(e => e.Body.TemplateScale));
    }

    [Fact]
    public void A_template_body_changed_in_the_game_data_is_read_again()
    {
        // a data pack (or its reload, or a mod) widens the wolf's collider while the server runs: the profile measured on
        // the old body stops applying
        PetCreatures.Source = new FakeCreatures();
        var now = Wolf;
        PetClearance.TemplateReader = _ => now;
        PetClearance.BodyOf = PetClearance.TemplateBody;
        Put(ServerFile, File1(Profile()));
        try
        {
            Assert.NotNull(PetClearance.For(_def, out _));
            now = Wolf with { ColliderWidth = 2 };
            _clock += 1;
            Assert.NotNull(PetClearance.For(_def, out _));   // within the recheck interval: the body as last read
            _clock += 10;
            Assert.Null(PetClearance.For(_def, out var why));
            Assert.Contains("changed since its path clearance was measured", why);
            Assert.Contains("collider width 2", why);
        }
        finally { PetCreatures.ResetForTests(); }
    }

    // ---- body profiles ----

    private static readonly PetClearanceBody Beast = new(0, 2, 1, 1);

    [Fact]
    public void A_body_profile_applies_to_every_walking_creature_with_that_body()
    {
        PetClearance.ShippedJson = () => File1(BodyProfile(Beast, h: 0.5, v: 2));
        PetClearance.BodyOf = _ => Beast;
        Assert.Equal(new PetClearanceProfile(0.5, 2), PetClearance.For(_def, out var why));
        Assert.Null(why);
        Assert.Equal(new PetClearanceProfile(0.5, 2), PetClearance.For(_def with { Creature = "game:enemy_vukah_melee" }, out _));
        // another body, another template scale, another scale: no; another build: yes
        PetClearance.BodyOf = _ => Beast with { ColliderHeight = 2 };
        Assert.Null(PetClearance.For(_def, out why));
        Assert.Contains("no body profile is its body", why);
        PetClearance.BodyOf = _ => Beast with { TemplateScale = 1.3 };
        Assert.Null(PetClearance.For(_def, out _));
        PetClearance.BodyOf = _ => Beast;
        Assert.Null(PetClearance.For(_def with { Level = new PetLevelPolicy { Scale = 1.5 } }, out _));
        PetClearance.GameBuild = () => Build + 1;
        Assert.Equal(new PetClearanceProfile(0.5, 2), PetClearance.For(_def, out why));
        Assert.Null(why);
    }

    [Fact]
    public void A_body_profile_is_for_walking_bodies_only()
    {
        PetClearance.ShippedJson = () => File1(BodyProfile(Beast));
        PetClearance.BodyOf = _ => Beast with { Walker = false };
        Assert.Null(PetClearance.For(_def, out var why));
        Assert.Contains("walking bodies only", why);
        // a creature profile still applies: that creature was calibrated
        Put(ServerFile, File1(Profile(body: Beast, h: 2, v: 3)));
        _clock += 11;
        Assert.Equal(new PetClearanceProfile(2, 3), PetClearance.For(_def, out _));
    }

    /// <summary>The profile <see cref="PetClearance.For"/> answers with, from fresh sources: the server operator's file, the
    /// defining mod's (mod-a's) file and Kiln's shipped profiles, each a file 1 or none; the body is <see cref="Beast"/>.</summary>
    private PetClearanceProfile? Answer(string? server, string? mod, string? shipped, PetDefinition? def = null, List<string>? notes = null,
        PetClearanceBody? body = null)
    {
        PetClearance.ResetForTests();
        PetClearance.SourcesOn = true;
        PetClearance.GameBuild = () => Build;
        PetClearance.BodyOf = _ => body ?? Beast;
        PetClearance.Clock = () => _clock;
        var dir = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        PetClearance.ServerFile = () => Path.Combine(dir, "server", "clearance.json");
        PetClearance.ModFolder = id => Path.Combine(dir, "mods", id.ToLowerInvariant());
        PetClearance.ShippedJson = () => shipped;
        PetClearance.Note = (notes ?? []).Add;
        if (server is not null) Put(Path.Combine(dir, "server", "clearance.json"), server);
        if (mod is not null) Put(Path.Combine(dir, "mods", "mod-a", "pets", "clearance.json"), mod);
        return PetClearance.For(def ?? _def, out _);
    }

    [Fact]
    public void Any_operator_profile_beats_any_mod_profile_and_any_mod_profile_beats_Kilns_creature_before_body_within_a_source()
    {
        // owner 11-27: operator creature, operator body, mod creature, mod body, Kiln creature, Kiln body
        string Creature(double h, double v) => Profile(body: Beast, h: h, v: v);
        string Body(double h, double v) => BodyProfile(Beast, h: h, v: v);
        var server = File1(Body(2, 2), Creature(1, 1));
        var mod = File1(Body(4, 4), Creature(3, 3));
        var kiln = File1(Body(6, 6), Creature(5, 5));
        Assert.Equal(new PetClearanceProfile(1, 1), Answer(server, mod, kiln));
        Assert.Equal(new PetClearanceProfile(2, 2), Answer(File1(Body(2, 2)), mod, kiln));      // operator body over mod creature
        Assert.Equal(new PetClearanceProfile(3, 3), Answer(null, mod, kiln));
        Assert.Equal(new PetClearanceProfile(4, 4), Answer(null, File1(Body(4, 4)), kiln));      // mod body over Kiln creature
        Assert.Equal(new PetClearanceProfile(5, 5), Answer(null, null, kiln));
        Assert.Equal(new PetClearanceProfile(6, 6), Answer(null, null, File1(Body(6, 6))));
        // a mod's file is for its own pets: another mod's pet goes from the operator's to Kiln's
        var other = _def with { Id = "mod-b:wolf" };
        Assert.Equal(new PetClearanceProfile(2, 2), Answer(File1(Body(2, 2)), mod, kiln, other));
        Assert.Equal(new PetClearanceProfile(5, 5), Answer(null, mod, kiln, other));
        // a body profile is for walking bodies only, at every level: a creature profile further down answers instead
        Assert.Equal(new PetClearanceProfile(5, 5), Answer(File1(Body(2, 2)), File1(Body(4, 4)), File1(Creature(5, 5)), body: Beast with { Walker = false }));
    }

    [Fact]
    public void An_operator_body_profile_overriding_a_mods_creature_profile_is_noted_once()
    {
        var notes = new List<string>();
        var mod = File1(Profile(body: Beast, h: 3, v: 3));
        Assert.Equal(new PetClearanceProfile(2, 2), Answer(File1(BodyProfile(Beast, h: 2, v: 2)), mod, null, notes: notes));
        for (var i = 0; i < 2; i++) PetClearance.For(_def, out _);
        var note = Assert.Single(notes);
        Assert.Contains("mod mod-a", note);
        Assert.Contains("overrides", note);
        // nothing of the mod's under it: no note
        notes.Clear();
        Answer(File1(BodyProfile(Beast, h: 2, v: 2)), null, File1(Profile(body: Beast, h: 5, v: 5)), notes: notes);
        Assert.Empty(notes);
    }

    [Fact]
    public void Another_creature_of_a_mods_body_profile_takes_it_for_that_mods_pets_only()
    {
        Assert.Equal(new PetClearanceProfile(0.5, 1),
            Answer(null, File1(BodyProfile(Beast, h: 0.5, v: 1)), null, _def with { Creature = "game:enemy_wildbeast_boar" }));
        Assert.Null(Answer(null, File1(BodyProfile(Beast, h: 0.5, v: 1)), null, _def with { Id = "mod-b:boar", Creature = "game:enemy_wildbeast_boar" }));
    }

    [Fact]
    public void A_creature_profile_of_an_old_body_gives_way_to_a_body_profile_of_the_new_one()
    {
        // a game update or a data pack changed the creature's body: Kiln's body profile for the new body applies
        PetClearance.ShippedJson = () => File1(Profile(body: Wolf, h: 1, v: 2), BodyProfile(Beast, h: 0.5, v: 2));
        PetClearance.BodyOf = _ => Beast;
        Assert.Equal(new PetClearanceProfile(0.5, 2), PetClearance.For(_def, out _));
        PetClearance.BodyOf = _ => Beast with { ColliderWidth = 3 };
        Assert.Null(PetClearance.For(_def, out var why));
        Assert.Contains("changed since its path clearance was measured", why);
    }

    // ---- the review (dev32 review-pets-3) ----

    /// <summary>Every pair of the six levels (owner 11-27): 0 the operator's creature profile, 1 the operator's body profile,
    /// 2 the mod's creature profile, 3 the mod's body profile, 4 Kiln's creature profile, 5 Kiln's body profile.</summary>
    public static TheoryData<int, int> LevelPairs
    {
        get
        {
            var d = new TheoryData<int, int>();
            for (var a = 0; a < 6; a++)
                for (var b = a + 1; b < 6; b++)
                    d.Add(a, b);
            return d;
        }
    }

    [Theory]
    [MemberData(nameof(LevelPairs))]
    public void Every_level_beats_every_level_below_it_whatever_the_ids_case_and_only_an_operators_over_a_mods_is_noted(int higher, int lower)
    {
        // level k answers k+1/k+1; within one file the lower is listed first (the order in a file decides nothing)
        string Entry(int k) => k % 2 == 0 ? Profile(body: Beast, h: k + 1, v: k + 1) : BodyProfile(Beast, h: k + 1, v: k + 1);
        var files = new[] { new List<string>(), new List<string>(), new List<string>() };
        files[lower / 2].Add(Entry(lower));
        files[higher / 2].Add(Entry(higher));
        string? F(int s) => files[s].Count == 0 ? null : File1(files[s].ToArray());
        foreach (var creature in new[] { "game:enemy_wildbeast_wolf", "game:Enemy_WildBeast_Wolf" })
        {
            var notes = new List<string>();
            Assert.Equal(new PetClearanceProfile(higher + 1, higher + 1), Answer(F(0), F(1), F(2), _def with { Creature = creature }, notes));
            if (higher < 2 && lower is 2 or 3)
            {
                var note = Assert.Single(notes);
                Assert.Contains($"the server's clearance {(higher == 0 ? "creature" : "body")} profile for {creature} at scale 1", note);
                Assert.Contains($"overrides mod mod-a's {(lower == 2 ? "creature" : "body")} profile ({lower + 1}/{lower + 1})", note);
            }
            else Assert.Empty(notes);
            // another mod's pet: the mod's file is not its, so the higher of the rest answers
            var rest = new[] { higher, lower }.Where(k => k / 2 != 1).DefaultIfEmpty(-1).Min();
            var other = Answer(F(0), F(1), F(2), _def with { Id = "mod-b:wolf", Creature = creature });
            Assert.Equal(rest < 0 ? null : new PetClearanceProfile(rest + 1, rest + 1), other);
        }
    }

    [Fact]
    public void A_server_file_that_could_not_be_read_is_read_again_once_it_can_be()
    {
        // a file held open while it is written, or its permissions fixed: neither changes its last write time, so the stamp
        // alone never brings the operator's profiles back
        Put(ServerFile, File1(Profile(h: 1, v: 2)));
        PetClearance.ShippedJson = () => File1(Profile(h: 2, v: 3));
        using (new FileStream(ServerFile, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(new PetClearanceProfile(2, 3), PetClearance.For(_def, out _));   // not readable: Kiln's answers
        _clock += 11;
        Assert.Equal(new PetClearanceProfile(1, 2), PetClearance.For(_def, out var why));
        Assert.Null(why);
    }

    [Fact]
    public void A_profile_whose_scale_is_not_a_number_is_left_out_and_named_not_taken_as_scale_1()
    {
        // a scale written as text (or true) is no scale: taken as 1, the profile measured at 1.5 applied to scale 1 pets
        var quoted = Profile(scale: 1.5).Replace("\"scale\":1.5", "\"scale\":\"1.5\"");
        var flag = Profile("game:enemy_wildbeast_boar").Replace("\"scale\":1", "\"scale\":true");
        Assert.Contains("\"scale\":\"1.5\"", quoted);
        Assert.Contains("\"scale\":true", flag);
        var list = PetClearance.Parse(File1(quoted, flag, Profile("game:enemy_vukah_melee")), "t", out var problems);
        Assert.Equal("game:enemy_vukah_melee", Assert.Single(list).Creature);
        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, p => p.Contains("profiles[0]") && p.Contains("\"scale\""));
        Assert.Contains(problems, p => p.Contains("profiles[1]") && p.Contains("\"scale\""));
        // no scale at all is scale 1, as before
        var none = Profile().Replace("\"scale\":1,", "");
        Assert.DoesNotContain("\"scale\"", none);
        Assert.Equal(1, Assert.Single(PetClearance.Parse(File1(none), "t", out var p2)).Scale);
        Assert.Empty(p2);
    }

    [Fact]
    public void A_body_profile_states_its_template_scale_and_names_no_creature()
    {
        var noScale = """{"match": "body", "scale": 1, "game": 5, "horizontalSpace": 0.5, "verticalSpace": 2, "body": {"walkerRadius": 0, "walkerHeight": 2, "colliderWidth": 1, "colliderHeight": 1}}""";
        var named = """{"match": "body", "creature": "game:a", "scale": 1, "game": 5, "horizontalSpace": 0.5, "verticalSpace": 2, "body": {"walkerRadius": 0, "walkerHeight": 2, "colliderWidth": 1, "colliderHeight": 1, "templateScale": 1}}""";
        var other = """{"match": "template", "creature": "game:a", "scale": 1, "game": 5, "horizontalSpace": 0.5, "verticalSpace": 2, "body": {"walkerRadius": 0, "walkerHeight": 2, "colliderWidth": 1, "colliderHeight": 1}}""";
        var badScale = """{"match": "body", "scale": 1, "game": 5, "horizontalSpace": 0.5, "verticalSpace": 2, "body": {"walkerRadius": 0, "walkerHeight": 2, "colliderWidth": 1, "colliderHeight": 1, "templateScale": 0}}""";
        var list = PetClearance.Parse(File1(noScale, named, other, badScale, BodyProfile(Beast)), "t", out var problems);
        var e = Assert.Single(list);
        Assert.True(e.ByBody);
        Assert.Null(e.Creature);
        Assert.Equal(4, problems.Count);
        Assert.Contains(problems, p => p.Contains("profiles[0]") && p.Contains("templateScale"));
        Assert.Contains(problems, p => p.Contains("profiles[1]") && p.Contains("names no \"creature\""));
        Assert.Contains(problems, p => p.Contains("profiles[2]") && p.Contains("\"match\""));
        Assert.Contains(problems, p => p.Contains("profiles[3]") && p.Contains("templateScale"));
    }
}
