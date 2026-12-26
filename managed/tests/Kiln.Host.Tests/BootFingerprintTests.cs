// SPDX-License-Identifier: MIT
// The boot content fingerprint (BootFingerprint.cs, docs/kiln/network.md "Boot content at the join"): what a boot mod's generation
// committed, hashed so a server and a player compare it at the join. The same content gives the same hash whatever the key order, the
// file order, the line endings, the number spelling or the mod's folder; a changed patch value gives another; a mod that is not a boot
// mod, not side both, or left out of the generation has none. The publication runs through BootPhase on a fake kiln.boot table, with a
// mod that reads its setting in OnBoot and stages a resource patch with it (More Flame Altars' case).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class PatchBootSettings
{
    [Range(1, 16)]
    public int Altars { get; set; } = 3;
}

/// <summary>A boot mod whose resource patch is a setting.</summary>
public sealed class PatchBootMod : Kiln.Mod
{
    public override void OnBoot(BootContext boot)
    {
        var altars = Config.Register<PatchBootSettings>().Value.Altars;
        var staged = BootDefinitions.For(boot).Define("altars", new ResourcePatchBlock
        {
            Resource = Guid.Parse("82706b40-61b1-4b8f-8b23-dcec6971bda1"),
            Type = "keen::BalancingTable",
            Set = { ["altarsPerFlameLevel[*]"] = ResourceValue.AtLeast(altars) },
        });
        if (!staged.Ok) throw new InvalidOperationException(staged.Reason);
    }
}

/// <summary>A boot mod whose item has a PNG icon of its folder: the boot lowering commits it as the file's full path, as a run-time define names it.</summary>
public sealed class IconBootMod : Kiln.Mod
{
    public override void OnBoot(BootContext boot)
    {
        var staged = BootDefinitions.For(boot).Define("token", new ItemBlock { Name = "Token", Visual = new VisualBlock { Icon = "icons/token.png" } });
        if (!staged.Ok) throw new InvalidOperationException(staged.Reason);
    }
}

[Collection("boot generation")]  // BootGeneration, Capabilities and Config are process-wide
public sealed class BootFingerprintTests : ModsFixture
{
    private const string Patch = """
        {
          "format": 1,
          // the altars
          "resourcePatches": {
            "more-altars": { "format": 1, "resource": "82706b40-61b1-4b8f-8b23-dcec6971bda1", "type": "keen::BalancingTable",
                             "set": { "altarsPerFlameLevel[*]": { "min": 16 }, "experienceNeedPerLevel[0]": 1500 } },
          },
        }
        """;

    // the same values: other key order, other spacing, CRLF, other number spelling, no comment, no trailing comma
    private const string PatchAgain =
        "{\r\n\"resourcePatches\": {\"more-altars\": {\"set\": {\"experienceNeedPerLevel[0]\": 1.5e3, \"altarsPerFlameLevel[*]\": {\"min\": 16.0}},\r\n" +
        "\"type\": \"keen::BalancingTable\", \"resource\": \"82706b40-61b1-4b8f-8b23-dcec6971bda1\", \"format\": 1}},\r\n\"format\": 1\r\n}\r\n";

    private static Dictionary<string, BootModState> _states = new(StringComparer.Ordinal);

    // The fake kiln.boot table lives as long as the test: the recorded generation reads its owner states through it (ReadState) after
    // the boot phase returned, until Dispose records generation 0 again.
    private readonly unsafe KilnBootApi* _table = (KilnBootApi*)NativeMemory.AllocZeroed((nuint)sizeof(KilnBootApi));

    public BootFingerprintTests() => BootGeneration.Record(0, [], new Dictionary<string, IReadOnlyList<BootStaged>>());

    public override unsafe void Dispose()
    {
        BootGeneration.Record(0, [], new Dictionary<string, IReadOnlyList<BootStaged>>());
        BootFingerprint.Publish(0, new Dictionary<string, string?>());
        NativeMemory.Free(_table);
        base.Dispose();
    }

    [Fact]
    public void Registry_fingerprint_uses_the_native_resolved_snapshot_not_the_legacy_boot_hash()
    {
        try
        {
            var values = new string('a', 64); var order = new string('b', 64);
            BootFingerprint.RegistrySource = () => $"{{\"bootSync\":{{\"values\":\"{values}\",\"order\":\"{order}\"}}}}";
            Assert.Equal($"1:{values}:{order}", BootFingerprint.RegistryCurrent());
            Assert.Empty(BootFingerprint.Current()); // old peers' fingerprint stays unchanged
            BootFingerprint.RegistrySource = () => "{}";
            Assert.Null(BootFingerprint.RegistryCurrent()); // an older native service has no extension
            BootFingerprint.RegistrySource = () => throw new IOException("no native report");
            Assert.Null(BootFingerprint.RegistryCurrent());
        }
        finally { BootFingerprint.RegistrySource = null; }
    }

    // P3x (0.2.0-dev.32): the registry part's per-field digests, for a join that names the registry and field that differ
    [Fact]
    public void Registry_fields_come_with_the_registry_part_only()
    {
        try
        {
            var values = new string('a', 64); var order = new string('b', 64);
            var good = new string('c', 64);
            BootFingerprint.RegistrySource = () =>
                $"{{\"bootSync\":{{\"values\":\"{values}\",\"order\":\"{order}\",\"fields\":{{\"difficulty.enemyDamageFactor.max\":\"{good}\",\"limits.maxAltars\":\"short\"}}}}}}";
            var fields = BootFingerprint.RegistryFieldsCurrent();
            Assert.NotNull(fields);
            Assert.Equal(good, fields!["difficulty.enemyDamageFactor.max"]);
            Assert.False(fields.ContainsKey("limits.maxAltars"));  // not a digest: left out
            BootFingerprint.RegistrySource = () => $"{{\"bootSync\":{{\"values\":\"{values}\",\"order\":\"{order}\"}}}}";
            Assert.Null(BootFingerprint.RegistryFieldsCurrent());  // a native stage of 0.2.0-dev.31
            BootFingerprint.RegistrySource = () => $"{{\"bootSync\":{{\"values\":\"bad\",\"order\":\"{order}\",\"fields\":{{\"a.b\":\"{good}\"}}}}}}";
            Assert.Null(BootFingerprint.RegistryFieldsCurrent());  // no registry part: no fields either
            BootFingerprint.RegistrySource = () => throw new IOException("no native report");
            Assert.Null(BootFingerprint.RegistryFieldsCurrent());
        }
        finally { BootFingerprint.RegistrySource = null; }
    }

    private string Mod(string folder, params (string File, string Text)[] files)
    {
        var dir = Directory.CreateDirectory(Path.Combine(ModsDir, folder)).FullName;
        foreach (var (file, text) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, file))!);
            File.WriteAllText(Path.Combine(dir, file), text);
        }
        return dir;
    }

    private static JsonObject Envelope(params (string Collector, string Owner, string Key, string Document)[] docs)
    {
        var c = new JsonObject();
        foreach (var (collector, owner, key, document) in docs)
            ((c[collector] ??= new JsonArray()).AsArray()).Add(new JsonObject { ["owner"] = owner, ["key"] = key, ["document"] = JsonNode.Parse(document) });
        return c;
    }

    // ------------------------------------------------------------------------------------------------ the hash

    [Theory]
    [InlineData("9007199254740992", "9007199254740992.0", true)]
    [InlineData("9007199254740992.0", "9007199254740993.0", false)]
    [InlineData("18446744073709551614.0", "18446744073709551615.0", false)]
    [InlineData("1e400", "10e399", true)]
    [InlineData("1e-400", "2e-400", false)]
    [InlineData("-0", "0.0", true)]
    public void Numeric_canonicalization_is_exact(string a, string b, bool equal)
    {
        var dir = Mod("numbers");
        string Hash(string n) => BootFingerprint.Of("m", dir, Envelope(("patches", "m", "p", "{\"set\":{\"value\":" + n + "}}")));
        Assert.Equal(equal, Hash(a) == Hash(b));
    }

    [Fact]
    public void Line_breaks_inside_committed_text_remain_significant()
    {
        var dir = Mod("text");
        string Hash(string text) => BootFingerprint.Of("m", dir, Envelope(("content", "m", "p",
            new JsonObject { ["description"] = text }.ToJsonString())));
        Assert.NotEqual(Hash("one\r\ntwo"), Hash("one\ntwo"));
    }

    [Fact]
    public void Duplicate_JSON_keys_count_the_last_value_as_the_native_reader_does()
    {
        var duplicate = Mod("duplicate", ("blocks/p.json", Patch.Replace("\"min\": 16", "\"min\": 12, \"min\": 16")));
        var plain = Mod("plain", ("blocks/p.json", Patch));
        Assert.Single(BootFingerprint.FilePatches(duplicate));
        Assert.Equal(BootFingerprint.Of("m", plain, new JsonObject()), BootFingerprint.Of("m", duplicate, new JsonObject()));
    }

    [Fact]
    public void Patches_keep_native_file_application_order()
    {
        const string add = """{"resourcePatches":{"z":{"resource":"82706b40-61b1-4b8f-8b23-dcec6971bda1","type":"keen::BalancingTable","set":{"experienceNeedPerLevel[0]":{"add":2}}}}}""";
        const string mul = """{"resourcePatches":{"a":{"resource":"82706b40-61b1-4b8f-8b23-dcec6971bda1","type":"keen::BalancingTable","set":{"experienceNeedPerLevel[0]":{"mul":3}}}}}""";
        var first = Mod("add-first", ("blocks/1.json", add), ("blocks/2.json", mul));
        var second = Mod("mul-first", ("blocks/1.json", mul), ("blocks/2.json", add));
        Assert.NotEqual(BootFingerprint.Of("m", first, new JsonObject()), BootFingerprint.Of("m", second, new JsonObject()));
    }

    [Fact]
    public void The_same_patches_give_the_same_hash_whatever_the_order_spacing_line_endings_and_number_spelling()
    {
        var server = Mod("server/more-altars", ("blocks/a-other.json", """{ "statuses": {} }"""), ("blocks/patches.json", Patch));
        var client = Mod("client/more-altars", ("blocks/patches.json", PatchAgain), ("blocks/a-other.json", "{\"statuses\":{}}"));
        var a = BootFingerprint.Of("more-altars", server, new JsonObject());
        Assert.Matches("^[0-9a-f]{64}$", a);
        Assert.Equal(a, BootFingerprint.Of("more-altars", client, new JsonObject()));
    }

    [Fact]
    public void A_changed_patch_value_gives_another_hash()
    {
        var a = BootFingerprint.Of("more-altars", Mod("a", ("blocks/patches.json", Patch)), new JsonObject());
        var b = BootFingerprint.Of("more-altars", Mod("b", ("blocks/patches.json", Patch.Replace("\"min\": 16", "\"min\": 12"))), new JsonObject());
        Assert.NotEqual(a, b);
        var staged = Envelope(("patches", "m", "altars", """{"resource":"82706b40-61b1-4b8f-8b23-dcec6971bda1","type":"keen::BalancingTable","set":{"x":{"min":4}}}"""));
        var other = Envelope(("patches", "m", "altars", """{"resource":"82706b40-61b1-4b8f-8b23-dcec6971bda1","type":"keen::BalancingTable","set":{"x":{"min":5}}}"""));
        var dir = Mod("c");
        Assert.NotEqual(BootFingerprint.Of("m", dir, staged), BootFingerprint.Of("m", dir, other));
    }

    [Fact]
    public void Envelope_documents_count_by_collector_and_key_not_by_their_order_and_other_owners_do_not_count()
    {
        var dir = Mod("m");
        var one = Envelope(("content", "m", "token#1", """{"op":"define","kind":"items","definition":{"name":"Token","guid":"x"}}"""),
            ("assets", "m", "chill#1", """{"entries":[{"kind":"resource","data":"AAEC"}]}"""));
        var two = Envelope(("assets", "m", "chill#1", """{"entries":[{"data":"AAEC","kind":"resource"}]}"""),
            ("content", "other-mod", "x#1", """{"op":"define"}"""),
            ("content", "m", "token#1", """{"definition":{"guid":"x","name":"Token"},"kind":"items","op":"define"}"""));
        Assert.Equal(BootFingerprint.Of("m", dir, one), BootFingerprint.Of("m", dir, two));
        Assert.NotEqual(BootFingerprint.Of("m", dir, one), BootFingerprint.Of("m", dir, new JsonObject()));
    }

    [Fact]
    public void A_key_the_blocks_file_and_OnBoot_both_have_counts_as_the_files()
    {
        var dir = Mod("m", ("blocks/patches.json", Patch));
        var staged = Envelope(("patches", "m", "more-altars", """{"resource":"82706b40-61b1-4b8f-8b23-dcec6971bda1","type":"t","set":{"x":1}}"""));
        Assert.Equal(BootFingerprint.Of("m", dir, new JsonObject()), BootFingerprint.Of("m", dir, staged));  // kiln.content keeps the file's
    }

    [Fact]
    public void A_path_inside_the_mods_own_folder_counts_by_its_place_in_the_folder()
    {
        var server = Mod("server-root/frost");
        var client = Mod("client-root/somewhere/frost");
        string Icon(string dir) => JsonValue.Create(Path.Combine(dir, "icons", "token.png"))!.ToJsonString();
        var a = BootFingerprint.Of("frost", server, Envelope(("content", "frost", "token#1", "{\"definition\":{\"icon\":" + Icon(server) + "}}")));
        var b = BootFingerprint.Of("frost", client, Envelope(("content", "frost", "token#1", "{\"definition\":{\"icon\":" + Icon(client) + "}}")));
        Assert.Equal(a, b);
        var c = BootFingerprint.Of("frost", client, Envelope(("content", "frost", "token#1", "{\"definition\":{\"icon\":" + Icon(Path.Combine(client, "other")) + "}}")));
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void A_mod_folder_reached_through_a_link_counts_its_resolved_paths_as_its_own()
    {
        // Kiln.Blocks names a mod's file by its link-resolved path (BlockFiles.InMod): a Steam library behind a link gives another
        // spelling of the same folder
        var real = Mod("library/frost");
        var link = Path.Combine(ModsDir, "frost-link");
        TestLinks.Directory(link, real);
        var viaLink = BootFingerprint.Of("frost", link, Envelope(("content", "frost", "token#1",
            "{\"definition\":{\"icon\":" + JsonValue.Create(Path.Combine(real, "icon.png"))!.ToJsonString() + "}}")));
        var plain = Mod("elsewhere/frost");
        var direct = BootFingerprint.Of("frost", plain, Envelope(("content", "frost", "token#1",
            "{\"definition\":{\"icon\":" + JsonValue.Create(Path.Combine(plain, "icon.png"))!.ToJsonString() + "}}")));
        Assert.Equal(direct, viaLink);
    }

    [Fact]
    public void A_link_in_the_mod_folders_parent_and_a_trailing_separator_do_not_change_the_fingerprint()
    {
        var real = Mod("library-parent/frost");
        var parentLink = Path.Combine(ModsDir, "linked-parent");
        TestLinks.Directory(parentLink, Path.GetDirectoryName(real)!);
        var via = Path.Combine(parentLink, "frost") + Path.DirectorySeparatorChar;
        JsonObject Docs(string icon) => Envelope(("skills", "frost", "talent#1",
            new JsonObject { ["iconFile"] = icon }.ToJsonString()));
        Assert.Equal(BootFingerprint.Of("frost", real, Docs(Path.Combine(real, "icons", "token.png"))),
            BootFingerprint.Of("frost", via, Docs(Path.Combine(real, "icons", "token.png"))));
    }

    [Fact]
    public void Native_windows_and_Wine_drive_folders_count_the_same_icon()
    {
        (string, string, JsonNode?)[] Entry(string path) => [("content", "token#1", new JsonObject { ["icon"] = path })];
        Assert.Equal(BootFingerprint.Hash(Entry(@"C:\Games\frost\icons\token.png"), [BootFingerprint.NormalizeRoot(@"c:\games\frost\")]),
            BootFingerprint.Hash(Entry(@"Z:\home\player\mods\frost/icons/token.png"), [BootFingerprint.NormalizeRoot(@"Z:\home\player\mods\frost")]));
    }

    [Theory]
    [InlineData(@"C:\Games\Enshrouded\kiln\mods\frost\icons\token.png", @"C:\Games\Enshrouded\kiln\mods\frost", "$mod/icons/token.png")]
    [InlineData(@"\\?\C:\Games\Enshrouded\kiln\mods\frost\icons\token.png", @"C:\Games\Enshrouded\kiln\mods\frost\", "$mod/icons/token.png")]
    [InlineData(@"c:\games\enshrouded\KILN\mods\frost/icons/token.png", @"\\?\C:\Games\Enshrouded\kiln\mods\frost", "$mod/icons/token.png")]
    [InlineData(@"Z:\home\player\.steam\Enshrouded\kiln\mods\frost\a.png", @"Z:\home\player\.steam\Enshrouded\kiln\mods\frost", "$mod/a.png")]
    [InlineData(@"C:\Games\Enshrouded\kiln\mods\frosty\a.png", @"C:\Games\Enshrouded\kiln\mods\frost", @"C:\Games\Enshrouded\kiln\mods\frosty\a.png")]
    [InlineData("line one\r\nline two", @"C:\x", "line one\r\nline two")]
    [InlineData("item:Torch", @"C:\x", "item:Torch")]
    public void Windows_paths_and_line_endings_are_counted_the_same_on_every_machine(string value, string modFolder, string counted) =>
        Assert.Equal(counted, BootFingerprint.Text(value, BootFingerprint.NormalizeRoot(modFolder)));

    [Theory]
    [InlineData(@"\\?\UNC\server\library\frost\icon.png", @"\\server\library\frost")]
    [InlineData(@"\\server\library\frost\icon.png", @"\\?\UNC\server\library\frost")]
    public void Extended_UNC_paths_match_the_mod_root(string value, string root) =>
        Assert.Equal("$mod/icon.png", BootFingerprint.Text(value, BootFingerprint.NormalizeRoot(root)));

    [Fact]
    public void Culture_and_array_order_have_their_expected_effects()
    {
        var dir = Mod("culture");
        var original = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            string Hash(string values) => BootFingerprint.Of("m", dir, Envelope(("assets", "m", "I", values)));
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
            var first = Hash("[1.25,1500,\"I\",\"ı\"]");
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
            Assert.Equal(first, Hash("[1.25,1.5e3,\"I\",\"ı\"]"));
            Assert.NotEqual(first, Hash("[1500,1.25,\"I\",\"ı\"]"));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = original; }
    }

    [Theory]
    [InlineData("1500", "1500")]
    [InlineData("1500.0", "1500")]
    [InlineData("1.5e3", "1500")]
    [InlineData("1.5E+3", "1500")]
    [InlineData("0.25", "0.25")]
    [InlineData("-2.50", "-2.5")]
    [InlineData("12345678901234567890", "12345678901234567890")]
    public void Numbers_count_by_their_value(string raw, string counted) => Assert.Equal(counted, BootFingerprint.Number(raw));

    [Fact]
    public void A_file_that_is_not_json_or_names_no_patches_adds_nothing()
    {
        var dir = Mod("m", ("blocks/broken.json", "{ \"resourcePatches\": { "), ("blocks/plain.json", """{ "statuses": { "chill": {} } }"""),
            ("blocks/notes.txt", Patch), ("blocks/upper.JSON", Patch));
        Assert.Empty(BootFingerprint.FilePatches(dir));
        Assert.Equal(BootFingerprint.Of("m", Mod("empty"), new JsonObject()), BootFingerprint.Of("m", dir, new JsonObject()));
    }

    [Fact]
    public void A_blocks_files_baseRules_are_boot_content_keyed_as_a_staged_rule()
    {
        // kiln.content reads a blocks file's "baseRules" in prepare (gamedata_bootpatch.cpp file_docs), keyed "baseRules@<name>" as a staged
        // BaseRulesBlock is: the file's wins a name both have, and a changed value changes the hash
        const string rules = """{ "format": 1, "baseRules": { "roomy": { "minimumAltars": 6, }, }, }""";
        var dir = Mod("bases", ("blocks/bases.json", rules));
        Assert.Equal("baseRules@roomy", Assert.Single(BootFingerprint.FilePatches(dir)).Key);
        var changed = Mod("bases-changed", ("blocks/bases.json", rules.Replace("6", "7")));
        Assert.NotEqual(BootFingerprint.Of("m", dir, new JsonObject()), BootFingerprint.Of("m", changed, new JsonObject()));
        var staged = new JsonObject
        {
            ["patches"] = new JsonArray(new JsonObject { ["owner"] = "m", ["key"] = "baseRules@roomy", ["document"] = new JsonObject { ["minimumAltars"] = 2 } }),
        };
        Assert.Equal(BootFingerprint.Of("m", dir, new JsonObject()), BootFingerprint.Of("m", dir, staged));
    }

    [Fact]
    public void A_blocks_files_villagerCombat_is_boot_content_keyed_as_a_staged_block()
    {
        // kiln.content reads a blocks file's "villagerCombat" in prepare (gamedata_bootpatch.cpp file_docs), keyed "villagerCombat@<name>" as a
        // staged VillagerCombatBlock is: a client whose bodies differ has another hash (every client needs the same bodies)
        const string bodies = """{ "format": 1, "villagerCombat": { "sidekicks": { "villagers": ["game:townsfolk_male_villager_01_gunthergaleforth"], }, }, }""";
        var dir = Mod("legends", ("blocks/combat.json", bodies));
        Assert.Equal("villagerCombat@sidekicks", Assert.Single(BootFingerprint.FilePatches(dir)).Key);
        var other = Mod("legends-other", ("blocks/combat.json", bodies.Replace("male_villager_01_gunthergaleforth", "female_villager_01_hannahreed")));
        Assert.NotEqual(BootFingerprint.Of("m", dir, new JsonObject()), BootFingerprint.Of("m", other, new JsonObject()));
        var staged = new JsonObject
        {
            ["patches"] = new JsonArray(new JsonObject { ["owner"] = "m", ["key"] = "villagerCombat@sidekicks", ["document"] = new JsonObject { ["villagers"] = new JsonArray("game:base_npc") } }),
        };
        Assert.Equal(BootFingerprint.Of("m", dir, new JsonObject()), BootFingerprint.Of("m", dir, staged));
    }

    [Fact]
    public void What_kiln_content_made_of_the_villager_bodies_counts_so_a_client_without_them_is_told_apart()
    {
        // the same block, and a process whose villager death guard was off made no bodies (fail closed): another hash, so that
        // client does not join a server whose villagers have bodies; the same outcome, whatever order the mods were read in: one hash
        const string bodies = """{ "villagerCombat": { "sidekicks": { "villagers": ["game:townsfolk_male_villager_01_gunthergaleforth"] } } }""";
        var dir = Mod("legends", ("blocks/combat.json", bodies));
        var made = BootFingerprint.Of("m", dir, new JsonObject(), BootFingerprint.BodyOutcome(true, "2 villager template(s) get a combat body: game:b, game:a"));
        Assert.Equal(made, BootFingerprint.Of("m", dir, new JsonObject(), BootFingerprint.BodyOutcome(true, "2 villager template(s) get a combat body: game:a, game:b")));
        var none = BootFingerprint.Of("m", dir, new JsonObject(), BootFingerprint.BodyOutcome(false, "no combat bodies in this start: the villager death guard is off (x)"));
        Assert.NotEqual(made, none);
        Assert.Equal(none, BootFingerprint.Of("m", dir, new JsonObject(), BootFingerprint.BodyOutcome(false, "another reason")));
        // a mod without a villager combat block: the outcome is not its content
        var plain = Mod("altars", ("blocks/patches.json", Patch));
        Assert.Equal(BootFingerprint.Of("m", plain, new JsonObject()), BootFingerprint.Of("m", plain, new JsonObject(), "made game:a"));
    }

    [Fact]
    public void A_clone_only_body_counts_for_its_owner_even_when_the_block_came_from_code()
    {
        var dir = Mod("guard");
        string Hash(string mod, string outcome) => BootFingerprint.Of(mod, dir, new JsonObject(), outcome);
        var made = BootFingerprint.BodyOutcome(true, "1 villager template(s) get a combat body: village:tobin/fisher/companion/unarmed");
        Assert.NotEqual(Hash("village", "none"), Hash("village", made));
        Assert.NotEqual(Hash("village", made), Hash("village", made.Replace("companion", "heavy")));
        Assert.NotEqual(BootFingerprint.SharedOf("village", dir, new JsonObject(), made).Hash,
            BootFingerprint.SharedOf("village", dir, new JsonObject(), "none").Hash);
        Assert.Equal(Hash("villa", "none"), Hash("villa", made));
        Assert.Equal(Hash("other", "none"), Hash("other", made));
        Assert.NotEqual(Hash("village", "none"), Hash("village", "made game:base_npc,village:tobin/fisher/heavy/unarmed"));
        Assert.NotEqual(Hash("village", "none"), Hash("village", "made game:base_npc, village:tobin/fisher/heavy/unarmed"));
    }

    [Fact]
    public void A_data_packs_gearRules_are_boot_content_and_change_the_hash()
    {
        // kiln.content's prepare lowers content/*.json's "gearRules" to a BalancingTable patch (gamedata_bootpatch.cpp gear_rule_docs):
        // files by name, any case of .json, comments allowed, trailing commas not (nlohmann::json)
        const string rules = """
            { // boot values for gear
              "format": 1, "gear": { "Weapon_*": { "power": { "mul": 2 } } }, "gearRules": { "rarityDurability": [1, 1, 1, 1.25, 1.5] } }
            """;
        var dir = Mod("gear", ("content/Gear.JSON", rules), ("content/items.json", """{ "items": { "Material_T1_Wood_Logs": { "maxStackSize": 1000 } } }"""),
            ("content/trailing.json", """{ "gearRules": { "socketChance": [0, 0, 0, 0, 1], }, }"""));
        var patches = BootFingerprint.FilePatches(dir);
        Assert.Equal("gearRules@Gear.JSON", Assert.Single(patches).Key);
        var changed = Mod("gear-changed", ("content/Gear.JSON", rules.Replace("1.5", "2")));
        Assert.NotEqual(BootFingerprint.Of("m", dir, new JsonObject()), BootFingerprint.Of("m", changed, new JsonObject()));
        var gearOnly = Mod("gear-only", ("content/Gear.JSON", rules.Replace("\"power\": { \"mul\": 2 }", "\"power\": 40")));
        Assert.Equal(BootFingerprint.Of("m", dir, new JsonObject()), BootFingerprint.Of("m", gearOnly, new JsonObject()));  // "gear" is world content, not boot
        Assert.Empty(BootFingerprint.FilePatches(Mod("no-rules", ("content/items.json", """{ "items": {} }"""))));
    }

    [Fact]
    public void A_lab_switch_writes_the_hashed_text_and_without_it_nothing_is_written()
    {
        var root = KilnPaths.Root;
        KilnPaths.Root = Root;
        try
        {
            var dir = Mod("m", ("blocks/patches.json", Patch));
            var dump = Path.Combine(Root, "state", "boot-fingerprints", "more-altars.txt");
            BootFingerprint.Of("more-altars", dir, new JsonObject());
            Assert.False(File.Exists(dump));  // off unless a lab asks
            Directory.CreateDirectory(Path.Combine(Root, "control"));
            File.WriteAllText(Path.Combine(Root, "control", BootFingerprint.DumpSwitch), "");
            var hash = BootFingerprint.Of("more-altars", dir, new JsonObject());
            Assert.True(File.Exists(dump));
            Assert.Equal(hash, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(dump))));
            Assert.Contains("experienceNeedPerLevel[0]", File.ReadAllText(dump));
        }
        finally { KilnPaths.Root = root; }
    }

    // ------------------------------------------------------------------------------------------------ the shared fingerprint (EMBER #11)
    // SharedOf: the legacy rows after the file-over-staged precedence, minus each winning resource patch document marked "personal": true,
    // under its own scheme line. The legacy fingerprint (Of) keeps counting personal documents: old peers keep matching.

    // A blocks file whose one resource patch "local-look" carries marker (JSON text; null: no "personal" member).
    private static string Looks(string value, string? marker = "true") =>
        "{\"resourcePatches\":{\"local-look\":{" + (marker is null ? "" : "\"personal\":" + marker + ",") +
        "\"resource\":\"82706b40-61b1-4b8f-8b23-dcec6971bda1\",\"type\":\"keen::BalancingTable\",\"set\":{\"glow\":" + value + "}}}}";

    // A staged resource patch document (Kiln.Blocks' lowering of a ResourcePatchBlock), with marker as in Looks.
    private static string PatchDoc(string field, string value, string? marker = null) =>
        "{" + (marker is null ? "" : "\"personal\":" + marker + ",") + "\"part\":0,\"resource\":\"82706b40-61b1-4b8f-8b23-dcec6971bda1\"," +
        "\"set\":{\"" + field + "\":" + value + "},\"type\":\"keen::BalancingTable\"}";

    private static string Sha(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    // Every kind of row in one mod: shared and personal patches in a blocks file and staged, a staged patch the file shadows, a base rule,
    // a villager combat block with its bodies, a content document.
    private const string PinnedBlocks = """
        {
          "resourcePatches": {
            "more-altars": { "resource": "82706b40-61b1-4b8f-8b23-dcec6971bda1", "type": "keen::BalancingTable", "set": { "altarsPerFlameLevel[*]": { "min": 16 } } },
            "local-look": { "personal": true, "resource": "82706b40-61b1-4b8f-8b23-dcec6971bda1", "type": "keen::BalancingTable", "set": { "glow": 2.5 } },
          },
          "baseRules": { "roomy": { "minimumAltars": 6 } },
          "villagerCombat": { "sidekicks": { "villagers": ["game:townsfolk_male_villager_01_gunthergaleforth"] } },
        }
        """;

    private static JsonObject PinnedEnvelope() => Envelope(
        ("content", "m", "token#1", """{"op":"define","kind":"items","definition":{"name":"Token"}}"""),
        ("patches", "m", "altars", PatchDoc("experienceNeedPerLevel[0]", "1500")),
        ("patches", "m", "staged-look", PatchDoc("tint", "1", "true")),
        ("patches", "m", "local-look", PatchDoc("glow", "1")));

    [Fact]
    public void The_legacy_fingerprint_is_pinned_and_still_counts_personal_patches()
    {
        // kiln-boot-fingerprint 1 is what every older peer sends: these bytes never change, personal documents included
        Assert.Equal("33ecd632c800f3831edee3399acc3594fe5f2feabf7446863080ae7ba5981152",
            BootFingerprint.Of("more-altars", Mod("pin-altars", ("blocks/patches.json", Patch)), new JsonObject()));
        var dir = Mod("pin-all", ("blocks/looks.json", PinnedBlocks));
        Assert.Equal("09ec6a2fd270a71e8ca9bedc3cf7832f267eb2f7214ae8fbb62ba74366dfb476",
            BootFingerprint.Of("m", dir, PinnedEnvelope(), BootFingerprint.BodyOutcome(true, "1 villager template(s) get a combat body: game:a")));
        Assert.NotEqual(BootFingerprint.Of("m", dir, PinnedEnvelope()),
            BootFingerprint.Of("m", Mod("pin-personal-changed", ("blocks/looks.json", PinnedBlocks.Replace("\"glow\": 2.5", "\"glow\": 3"))), PinnedEnvelope()));
        // its shared fingerprint: the same mod without the personal documents and without the staged patch the personal file one shadows
        var withoutPersonal = Mod("pin-without-personal", ("blocks/looks.json", string.Join('\n', PinnedBlocks.Split('\n').Where(l => !l.Contains("\"local-look\"")))));
        var bodies = BootFingerprint.BodyOutcome(true, "1 villager template(s) get a combat body: game:a");
        var shared = BootFingerprint.SharedOf("m", dir, PinnedEnvelope(), bodies);
        Assert.True(shared.UsesPersonal);
        var sharedOnly = Envelope(
            ("content", "m", "token#1", """{"op":"define","kind":"items","definition":{"name":"Token"}}"""),
            ("patches", "m", "altars", PatchDoc("experienceNeedPerLevel[0]", "1500")));
        Assert.Equal(BootFingerprint.SharedOf("m", withoutPersonal, sharedOnly, bodies).Hash, shared.Hash);
    }

    [Fact]
    public void The_shared_fingerprint_has_its_own_scheme_line()
    {
        var empty = Mod("nothing");
        var shared = BootFingerprint.SharedOf("m", empty, new JsonObject());
        Assert.Equal(Sha("kiln-boot-shared 1\n"), shared.Hash);
        Assert.Equal(Sha("kiln-boot-fingerprint 1\n"), BootFingerprint.Of("m", empty, new JsonObject()));
        Assert.False(shared.UsesPersonal);
        // the same rows, no personal document: still never the legacy digest
        var plain = Mod("plain", ("blocks/p.json", Patch));
        Assert.NotEqual(BootFingerprint.Of("m", plain, new JsonObject()), BootFingerprint.SharedOf("m", plain, new JsonObject()).Hash);
        Assert.False(BootFingerprint.SharedOf("m", plain, new JsonObject()).UsesPersonal);
    }

    [Fact]
    public void A_personal_patch_added_changed_or_removed_changes_the_legacy_fingerprint_and_not_the_shared_one()
    {
        // in a file of its own, in the shared patches' file, and staged by OnBoot
        var none = Mod("none", ("blocks/p.json", Patch));
        var mixed = Patch.Replace("\"more-altars\":", """
            "local-look": { "personal": true, "resource": "82706b40-61b1-4b8f-8b23-dcec6971bda1", "type": "keen::BalancingTable", "set": { "glow": 4 } },
            "more-altars":
            """);
        var mods = new[]
        {
            (Dir: Mod("own-file", ("blocks/p.json", Patch), ("blocks/q.json", Looks("2.5"))), Staged: new JsonObject()),
            (Dir: Mod("own-file-changed", ("blocks/p.json", Patch), ("blocks/q.json", Looks("3"))), Staged: new JsonObject()),
            (Dir: Mod("same-file", ("blocks/p.json", mixed)), Staged: new JsonObject()),
            (Dir: Mod("staged", ("blocks/p.json", Patch)), Staged: Envelope(("patches", "m", "glow", PatchDoc("glow", "2", "true")))),
            (Dir: Mod("staged-changed", ("blocks/p.json", Patch)), Staged: Envelope(("patches", "m", "glow", PatchDoc("glow", "5", "true")))),
        };
        Assert.Equal(2, BootFingerprint.FilePatches(mods[2].Dir).Count);
        var legacy = BootFingerprint.Of("m", none, new JsonObject());
        var shared = BootFingerprint.SharedOf("m", none, new JsonObject());
        Assert.False(shared.UsesPersonal);
        var seen = new HashSet<string> { legacy };
        foreach (var (dir, staged) in mods)
        {
            Assert.True(seen.Add(BootFingerprint.Of("m", dir, staged)), dir);  // each addition and change is another legacy hash
            var s = BootFingerprint.SharedOf("m", dir, staged);
            Assert.Equal(shared.Hash, s.Hash);
            Assert.True(s.UsesPersonal, dir);
        }
    }

    [Fact]
    public void A_shared_patch_change_changes_both_fingerprints()
    {
        var a = Mod("a", ("blocks/p.json", Patch), ("blocks/q.json", Looks("2.5")));
        var b = Mod("b", ("blocks/p.json", Patch.Replace("\"min\": 16", "\"min\": 12")), ("blocks/q.json", Looks("2.5")));
        Assert.NotEqual(BootFingerprint.Of("m", a, new JsonObject()), BootFingerprint.Of("m", b, new JsonObject()));
        Assert.NotEqual(BootFingerprint.SharedOf("m", a, new JsonObject()).Hash, BootFingerprint.SharedOf("m", b, new JsonObject()).Hash);
        var c = Mod("c", ("blocks/q.json", Looks("2.5")));
        var four = Envelope(("patches", "m", "altars", PatchDoc("x", "4")), ("patches", "m", "glow", PatchDoc("glow", "1", "true")));
        var five = Envelope(("patches", "m", "altars", PatchDoc("x", "5")), ("patches", "m", "glow", PatchDoc("glow", "1", "true")));
        Assert.NotEqual(BootFingerprint.Of("m", c, four), BootFingerprint.Of("m", c, five));
        Assert.NotEqual(BootFingerprint.SharedOf("m", c, four).Hash, BootFingerprint.SharedOf("m", c, five).Hash);
        // a shared patch is not personal because a personal one of the mod has the same resource: only its own marker counts
        Assert.NotEqual(BootFingerprint.SharedOf("m", c, new JsonObject()).Hash, BootFingerprint.SharedOf("m", c, four).Hash);
    }

    [Fact]
    public void A_personal_file_patch_still_shadows_the_staged_shared_patch_of_its_key_so_the_shared_fingerprint_has_neither()
    {
        var empty = Mod("empty");
        var file = Mod("file-personal", ("blocks/q.json", Looks("2.5")));
        var staged = Envelope(("patches", "m", "local-look", PatchDoc("glow", "1")));  // shared, the same key
        var r = BootFingerprint.SharedOf("m", file, staged);
        Assert.Equal(BootFingerprint.SharedOf("m", empty, new JsonObject()).Hash, r.Hash);  // no resurrection of the staged one
        Assert.True(r.UsesPersonal);
        Assert.Equal(BootFingerprint.Of("m", file, new JsonObject()), BootFingerprint.Of("m", file, staged));  // legacy: the file's, as before
        // the other way round: a shared file document shadows a staged personal one, and nothing personal wins
        var sharedFile = Mod("file-shared", ("blocks/q.json", Looks("2.5", null)));
        var stagedPersonal = Envelope(("patches", "m", "local-look", PatchDoc("glow", "1", "true")));
        var s = BootFingerprint.SharedOf("m", sharedFile, stagedPersonal);
        Assert.False(s.UsesPersonal);
        Assert.Equal(BootFingerprint.SharedOf("m", sharedFile, new JsonObject()).Hash, s.Hash);
        Assert.NotEqual(BootFingerprint.SharedOf("m", empty, new JsonObject()).Hash, s.Hash);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("\"true\"")]
    [InlineData("1")]
    [InlineData("null")]
    [InlineData("{}")]
    public void Only_the_JSON_boolean_true_makes_a_patch_personal(string marker)
    {
        // false is shared work; any other value is no marker (kiln.content refuses it) and is never left out of the shared content
        var empty = Mod("empty");
        var file = Mod("file", ("blocks/q.json", Looks("2.5", marker)));
        var changed = Mod("file-changed", ("blocks/q.json", Looks("3", marker)));
        var a = BootFingerprint.SharedOf("m", file, new JsonObject());
        Assert.False(a.UsesPersonal);
        Assert.NotEqual(BootFingerprint.SharedOf("m", empty, new JsonObject()).Hash, a.Hash);
        Assert.NotEqual(a.Hash, BootFingerprint.SharedOf("m", changed, new JsonObject()).Hash);
        var staged = BootFingerprint.SharedOf("m", empty, Envelope(("patches", "m", "glow", PatchDoc("glow", "1", marker))));
        Assert.False(staged.UsesPersonal);
        Assert.NotEqual(BootFingerprint.SharedOf("m", empty, new JsonObject()).Hash, staged.Hash);
    }

    [Fact]
    public void A_mod_whose_patches_are_all_personal_has_the_empty_shared_digest_and_uses_personal()
    {
        var dir = Mod("only-looks", ("blocks/q.json", Looks("2.5")));
        var r = BootFingerprint.SharedOf("only-looks", dir, Envelope(("patches", "only-looks", "tint", PatchDoc("tint", "1", "true"))));
        Assert.Equal(Sha("kiln-boot-shared 1\n"), r.Hash);  // a digest, compared as any other: never "out"
        Assert.NotEqual(BootFingerprint.Out, r.Hash);
        Assert.True(r.UsesPersonal);
        Assert.NotEqual(BootFingerprint.Of("only-looks", dir, new JsonObject()), BootFingerprint.Of("only-looks", Mod("no-looks"), new JsonObject()));
    }

    [Fact]
    public void A_personal_member_outside_the_resource_patches_is_not_left_out()
    {
        // other collectors, base rules, villager combat blocks (staged or in a blocks file) and a data pack's gearRules stay shared:
        // a "personal" member there is not a marker, so the row counts
        var empty = Mod("empty");
        var cases = new (string Name, (string File, string Text)[] Files, JsonObject Staged)[]
        {
            ("content", [], Envelope(("content", "m", "token#1", """{"personal":true,"op":"define","kind":"items","definition":{"name":"Token"}}"""))),
            ("assets", [], Envelope(("assets", "m", "chill#1", """{"personal":true,"entries":[]}"""))),
            ("skills", [], Envelope(("skills", "m", "talent#1", """{"personal":true,"iconFile":"a.png"}"""))),
            ("staged-base-rule", [], Envelope(("patches", "m", "baseRules@roomy", """{"personal":true,"minimumAltars":2}"""))),
            ("staged-villager-combat", [], Envelope(("patches", "m", "villagerCombat@sidekicks", """{"personal":true,"villagers":["game:a"]}"""))),
            ("file-base-rule", [("blocks/b.json", """{ "baseRules": { "roomy": { "personal": true, "minimumAltars": 6 } } }""")], new JsonObject()),
            ("file-villager-combat", [("blocks/v.json", """{ "villagerCombat": { "sidekicks": { "personal": true, "villagers": ["game:a"] } } }""")], new JsonObject()),
            ("gear-rules", [("content/gear.json", """{ "gearRules": { "personal": true, "rarityDurability": [1, 1, 1, 1.25, 1.5] } }""")], new JsonObject()),
        };
        var nothing = BootFingerprint.SharedOf("m", empty, new JsonObject()).Hash;
        foreach (var (name, files, staged) in cases)
        {
            var r = BootFingerprint.SharedOf("m", Mod("case-" + name, files), staged);
            Assert.False(r.UsesPersonal, name);
            Assert.True(nothing != r.Hash, name);
        }
    }

    // ------------------------------------------------------------------------------------------------ the publication

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Collecting(KilnBootCommitResultV1* result)
    {
        result->Status = BootPhase.StatusCollecting;
        result->Generation = 1;
        return KilnAbi.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Begin(ulong owner, KilnStr id, uint roles, ulong* generation) { *generation = 1; return KilnAbi.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Finish(ulong owner, ulong generation, uint accept) => KilnAbi.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Accept(ulong owner, ulong gen, KilnStr kind, KilnStr key, KilnStr json, KilnBootStageResultV1* result)
    { result->Ok = 1; return KilnAbi.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Publish(ulong owner, ulong gen, KilnBootCommitResultV1* result)
    { result->Status = BootPhase.StatusPublished; result->Generation = 1; return KilnAbi.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OwnerState(KilnStr id, KilnBootOwnerStateV1* result)
    { result->State = (uint)_states.GetValueOrDefault(id.ToString(), BootModState.Committed); return KilnAbi.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int NoIssues(ulong gen, KilnBootIssueV1* issues, uint capacity, uint stride, uint* required)
    { *required = 0; return KilnAbi.Ok; }

    /// <summary>One start's boot phase over the mods in kiln/mods on the fake table; then Kiln.Network's view.</summary>
    private unsafe IReadOnlyDictionary<string, string> Start(FakeHost host)
    {
        using var mods = NewManager(host);
        *_table = new KilnBootApi { Size = (uint)sizeof(KilnBootApi), Version = 1, Status = &Collecting, BeginOwner = &Begin, FinishOwner = &Finish,
            Stage = &Accept, Commit = &Publish, OwnerState = &OwnerState, Issues = &NoIssues };
        var address = (nint)_table;
        BootPhase.Run((_, _) => address, 1, mods, host.Log);
        return BootFingerprint.Current();
    }

    private const string PatchMod = """
        { "id": "more-altars", "name": "More Altars", "version": "1.0.0", "apiVersion": "0.2", "side": "both", "boot": true,
          "entryAssembly": "Kiln.Host.Tests.dll", "entryType": "Kiln.Host.Tests.PatchBootMod" }
        """;

    [Fact]
    public void A_setting_read_in_OnBoot_gives_another_fingerprint_and_the_same_setting_the_same()
    {
        var root = KilnPaths.Root;
        KilnPaths.Root = Root;
        KilnPaths.Config = null!;
        _states = new(StringComparer.Ordinal);
        Capabilities.Report("mods.boot", CapabilityState.Available, CapabilityReason.None);
        try
        {
            var dir = WriteManifest("more-altars", PatchMod);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Kiln.Host.Tests.dll"), Path.Combine(dir, "Kiln.Host.Tests.dll"));
            var config = Path.Combine(Root, "config", "more-altars.json");
            Directory.CreateDirectory(Path.GetDirectoryName(config)!);
            string Run(int altars)
            {
                Config.Reset();
                File.WriteAllText(config, $"{{ \"altars\": {altars} }}\n");
                var host = new FakeHost();
                var current = Start(host);
                Assert.True(current.TryGetValue("more-altars", out var fp), host.Dump());
                Assert.True(host.Has("boot: more-altars: boot content " + fp![..16]), host.Dump());
                return fp;
            }
            var seven = Run(7);
            Assert.Matches("^[0-9a-f]{64}$", seven);
            Assert.Equal(seven, Run(7));
            Assert.NotEqual(seven, Run(9));
        }
        finally
        {
            Config.Reset();
            Capabilities.Reset();
            KilnPaths.Root = root;
            KilnPaths.Config = null!;
        }
    }

    private const string IconMod = """
        { "id": "icon-boot", "name": "Icon Boot", "version": "1.0.0", "apiVersion": "0.2", "side": "both", "clients": "mod", "boot": true,
          "entryAssembly": "Kiln.Host.Tests.dll", "entryType": "Kiln.Host.Tests.IconBootMod" }
        """;

    [Fact]
    public void A_committed_icons_full_path_counts_as_its_place_in_the_mods_folder_in_another_folder_and_through_a_link()
    {
        // two machines: the mod in kiln/mods, and the mod in a library elsewhere that kiln/mods reaches through a link. The boot lowering
        // names the icon by its full, link-resolved path (BlockFiles.InMod), which differs; what is hashed does not (the lab switch's dump)
        var root = KilnPaths.Root;
        KilnPaths.Root = Root;
        KilnPaths.Config = null!;
        _states = new(StringComparer.Ordinal);
        Capabilities.Report("mods.boot", CapabilityState.Available, CapabilityReason.None);
        Directory.CreateDirectory(KilnPaths.Control);
        File.WriteAllText(Path.Combine(KilnPaths.Control, BootFingerprint.DumpSwitch), "");
        string Install(string dir)
        {
            Directory.CreateDirectory(Path.Combine(dir, "icons"));
            File.WriteAllText(Path.Combine(dir, Manifest.FileName), IconMod);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Kiln.Host.Tests.dll"), Path.Combine(dir, "Kiln.Host.Tests.dll"));
            File.WriteAllBytes(Path.Combine(dir, "icons", "token.png"), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            return dir;
        }
        (string Fingerprint, string Hashed) Run()
        {
            var host = new FakeHost();
            var current = Start(host);
            Assert.True(current.TryGetValue("icon-boot", out var fp), host.Dump());
            Assert.Matches("^[0-9a-f]{64}$", fp);
            return (fp!, File.ReadAllText(Path.Combine(KilnPaths.State, "boot-fingerprints", "icon-boot.txt")));
        }
        try
        {
            var plain = Install(Path.Combine(ModsDir, "icon-boot"));
            var (a, hashedA) = Run();
            Directory.Delete(plain, recursive: true);
            var library = Install(Path.Combine(Root, "library", "icon-boot"));
            TestLinks.Directory(Path.Combine(ModsDir, "icon-boot"), library);
            var (b, hashedB) = Run();
            Assert.Contains("\"icon\":\"$mod/icons/token.png\"", hashedA);
            Assert.DoesNotContain(BootFingerprint.NormalizeRoot(Root), hashedA, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(hashedA, hashedB);
            Assert.Equal(a, b);
        }
        finally
        {
            Config.Reset();
            Capabilities.Reset();
            KilnPaths.Root = root;
            KilnPaths.Config = null!;
        }
    }

    [Fact]
    public void Only_side_both_boot_mods_of_the_generation_have_one_and_a_mod_left_out_is_out()
    {
        WriteManifest("plain", """{ "id": "plain", "name": "p", "version": "1.0.0", "apiVersion": "0.2", "side": "both" }""");
        WriteManifest("server-boot", """{ "id": "server-boot", "name": "s", "version": "1.0.0", "apiVersion": "0.2", "side": "server", "boot": true }""");
        WriteManifest("data-boot", """{ "id": "data-boot", "name": "d", "version": "1.0.0", "apiVersion": "0.2", "side": "both", "boot": true }""");
        WriteManifest("lonely", """{ "id": "lonely", "name": "l", "version": "1.0.0", "apiVersion": "0.2", "side": "both", "boot": true, "dependencies": { "helper": ">=1.0.0" } }""");
        Mod("data-boot", ("blocks/patches.json", Patch));
        _states = new(StringComparer.Ordinal) { ["lonely"] = BootModState.ExcludedDependency };
        Capabilities.Report("mods.boot", CapabilityState.Available, CapabilityReason.None);
        try
        {
            var host = new FakeHost();
            var current = Start(host);
            Assert.Equal(["data-boot", "lonely"], current.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(BootFingerprint.Of("data-boot", Path.Combine(ModsDir, "data-boot"), new JsonObject()), current["data-boot"]);
            Assert.Equal(BootFingerprint.Out, current["lonely"]);

            _states["data-boot"] = BootModState.ActivationFault;  // its content faulted after the publication: no longer compared as committed
            Assert.Equal(BootFingerprint.Out, BootFingerprint.Current()["data-boot"]);

            BootGeneration.Record(0, [], new Dictionary<string, IReadOnlyList<BootStaged>>());  // another generation: these are not its
            Assert.Empty(BootFingerprint.Current());
        }
        finally { Capabilities.Reset(); }
    }

    [Fact]
    public void The_shared_fingerprint_and_personal_use_are_published_with_the_legacy_one_and_follow_its_generation()
    {
        // EMBER #11 step 2a: computed and published beside the legacy fingerprint; nothing sends them yet
        WriteManifest("looks", """{ "id": "looks", "name": "l", "version": "1.0.0", "apiVersion": "0.2", "side": "both", "boot": true }""");
        WriteManifest("plain-boot", """{ "id": "plain-boot", "name": "p", "version": "1.0.0", "apiVersion": "0.2", "side": "both", "boot": true }""");
        WriteManifest("client-looks", """{ "id": "client-looks", "name": "c", "version": "1.0.0", "apiVersion": "0.2", "side": "client", "boot": true }""");
        WriteManifest("lonely", """{ "id": "lonely", "name": "l", "version": "1.0.0", "apiVersion": "0.2", "side": "both", "boot": true, "dependencies": { "helper": ">=1.0.0" } }""");
        var looks = Mod("looks", ("blocks/patches.json", Patch), ("blocks/looks.json", Looks("2.5")));
        var plain = Mod("plain-boot", ("blocks/patches.json", Patch));
        Mod("client-looks", ("blocks/looks.json", Looks("2.5")));
        _states = new(StringComparer.Ordinal) { ["lonely"] = BootModState.ExcludedDependency };
        Capabilities.Report("mods.boot", CapabilityState.Available, CapabilityReason.None);
        try
        {
            var host = new FakeHost();
            var current = Start(host);
            var shared = BootFingerprint.SharedCurrent();
            var personal = BootFingerprint.PersonalCurrent();
            Assert.Equal(["lonely", "looks", "plain-boot"], current.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(current.Keys.Order(StringComparer.Ordinal), shared.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(current.Keys.Order(StringComparer.Ordinal), personal.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(BootFingerprint.Of("looks", looks, new JsonObject()), current["looks"]);  // the legacy one still counts the personal patch
            Assert.Equal(BootFingerprint.SharedOf("looks", looks, new JsonObject()).Hash, shared["looks"]);
            Assert.Equal(BootFingerprint.SharedOf("plain-boot", plain, new JsonObject()).Hash, shared["plain-boot"]);
            Assert.Equal(shared["plain-boot"], shared["looks"]);  // the same shared content
            Assert.NotEqual(current["plain-boot"], current["looks"]);
            Assert.True(personal["looks"]);
            Assert.False(personal["plain-boot"]);
            Assert.Equal(BootFingerprint.Out, current["lonely"]);
            Assert.Equal(BootFingerprint.Out, shared["lonely"]);
            Assert.False(personal["lonely"]);
            Assert.True(host.Has("boot: looks: boot content " + current["looks"][..16]), host.Dump());
            Assert.True(host.Has(shared["looks"][..16]), host.Dump());

            _states["looks"] = BootModState.ActivationFault;  // faulted after the publication: out in every view
            Assert.Equal(BootFingerprint.Out, BootFingerprint.Current()["looks"]);
            Assert.Equal(BootFingerprint.Out, BootFingerprint.SharedCurrent()["looks"]);
            Assert.False(BootFingerprint.PersonalCurrent()["looks"]);
            Assert.Equal(shared["plain-boot"], BootFingerprint.SharedCurrent()["plain-boot"]);

            // a publication without shared values (an older caller) replaces the shared map too: no value of another publication stays
            BootFingerprint.Publish(1, new Dictionary<string, string?> { ["x"] = new string('a', 64) });
            Assert.Equal(["x"], BootFingerprint.Current().Keys);
            Assert.Empty(BootFingerprint.SharedCurrent());
            Assert.Empty(BootFingerprint.PersonalCurrent());

            BootFingerprint.Publish(1, new Dictionary<string, string?> { ["looks"] = current["looks"] },
                new Dictionary<string, BootFingerprint.SharedFingerprint?> { ["looks"] = new(shared["plain-boot"], true) });
            _states["looks"] = BootModState.Committed;
            Assert.True(BootFingerprint.PersonalCurrent()["looks"]);
            BootGeneration.Record(0, [], new Dictionary<string, IReadOnlyList<BootStaged>>());  // another generation: these are not its
            Assert.Empty(BootFingerprint.Current());
            Assert.Empty(BootFingerprint.SharedCurrent());
            Assert.Empty(BootFingerprint.PersonalCurrent());
        }
        finally { Capabilities.Reset(); }
    }

    [Fact]
    public void Without_a_boot_phase_nothing_is_published()
    {
        WriteManifest("data-boot", """{ "id": "data-boot", "name": "d", "version": "1.0.0", "apiVersion": "0.2", "side": "both", "boot": true }""");
        using var mods = NewManager(new FakeHost());
        BootPhase.Run((_, _) => 0, 1, mods, (_, _) => { });  // no kiln.boot: not a boot profile
        Assert.Empty(BootFingerprint.Current());
    }

    [Fact]
    public void Resource_copies_count_in_fingerprint_with_file_over_staged_and_personal_exclusion()
    {
        var dir = Path.Combine(Root, "rescopy-mod");
        Directory.CreateDirectory(Path.Combine(dir, "blocks"));
        File.WriteAllText(Path.Combine(dir, "blocks", "fx.json"), """
            {
              "format": 1,
              "resourceCopies": {
                "soft-dragon-fire": {
                  "resource": "129ddc47-de2b-485d-88fb-79a861718878",
                  "type": "keen::VfxResource",
                  "set": { "particles[25].maxCount": 64 }
                },
                "local-only": {
                  "resource": "129ddc47-de2b-485d-88fb-79a861718878",
                  "type": "keen::VfxResource",
                  "personal": true,
                  "set": { "particles[25].maxCount": 16 }
                }
              }
            }
            """);
        var stagedDifferent = new JsonObject
        {
            ["patches"] = new JsonArray
            {
                new JsonObject
                {
                    ["owner"] = "rescopy-mod",
                    ["key"] = "resourceCopies@soft-dragon-fire",
                    ["document"] = JsonNode.Parse("""{"resource":"129ddc47-de2b-485d-88fb-79a861718878","type":"keen::VfxResource","set":{"particles[25].maxCount":999}}"""),
                },
            },
        };
        // File wins over staged copy of the same key
        Assert.Equal(BootFingerprint.Of("rescopy-mod", dir, new JsonObject()), BootFingerprint.Of("rescopy-mod", dir, stagedDifferent));

        // SharedOf excludes personal: true resourceCopy and sets UsesPersonal = true
        var shared = BootFingerprint.SharedOf("rescopy-mod", dir, new JsonObject());
        Assert.True(shared.UsesPersonal);

        var dirNoPersonal = Path.Combine(Root, "rescopy-mod-shared");
        Directory.CreateDirectory(Path.Combine(dirNoPersonal, "blocks"));
        File.WriteAllText(Path.Combine(dirNoPersonal, "blocks", "fx.json"), """
            {
              "format": 1,
              "resourceCopies": {
                "soft-dragon-fire": {
                  "resource": "129ddc47-de2b-485d-88fb-79a861718878",
                  "type": "keen::VfxResource",
                  "set": { "particles[25].maxCount": 64 }
                }
              }
            }
            """);
        var sharedNoPersonal = BootFingerprint.SharedOf("rescopy-mod", dirNoPersonal, new JsonObject());
        Assert.False(sharedNoPersonal.UsesPersonal);
        Assert.Equal(sharedNoPersonal.Hash, shared.Hash);
        Assert.NotEqual(BootFingerprint.Of("rescopy-mod", dir, new JsonObject()), BootFingerprint.Of("rescopy-mod", dirNoPersonal, new JsonObject()));
    }
}
