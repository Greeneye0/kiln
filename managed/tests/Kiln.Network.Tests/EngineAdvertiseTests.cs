// SPDX-License-Identifier: MIT
using Xunit;
namespace Kiln.Network.Tests;

public sealed class EngineAdvertiseTests
{
    [Theory]
    [InlineData(".bad")]
    [InlineData("Bad/../id")]
    public void Invalid_manifest_and_folder_ids_do_not_enter_required(string id)
    {
        var dir = Path.Combine(Path.GetTempPath(), "kiln-id-advert-" + Guid.NewGuid(), "BadFolder");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "mod.json"), System.Text.Json.JsonSerializer.Serialize(new { id, version = "1.0.0" }));
            Assert.Null(NetAdvertise.EngineIdentity(dir).Id);
        }
        finally { Directory.Delete(Path.GetDirectoryName(dir)!, true); }
    }

    [Theory]
    [InlineData("eml")]
    [InlineData("flame")]
    public void Server_only_data_mods_are_not_advertised_to_clients(string kind)
    {
        var dir = Path.Combine(Path.GetTempPath(), "kiln-advert-" + Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "mod.json"), "{\"id\":\"x\",\"side\":\"server\",\"clients\":\"mod\"}");
            File.WriteAllText(Path.Combine(dir, "src/mod.lua"), "return {}");
            File.WriteAllText(Path.Combine(dir, "flame.json"), "{}");
            Assert.False(NetAdvertise.EngineKindOf(kind, dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Enshwick_mods_players_need_are_advertised_with_their_pack_identity()
    {
        var root = Path.Combine(Path.GetTempPath(), "kiln-enshwick-advert-" + Guid.NewGuid());
        try
        {
            var pack = Path.Combine(root, "lanterns");
            Directory.CreateDirectory(pack);
            File.WriteAllText(Path.Combine(pack, "pack.toml"),
                "id = \"you.lanterns\" # the id\nversion = '1.0.0'\nname = \"Lanterns\"\ndescription = \"\"\"\nid = \"not.this\"\n\"\"\"\n[requires]\nversion = \"9\"\n");
            Assert.True(NetAdvertise.EngineKindOf("enshwick", pack));
            Assert.Equal(("you.lanterns", "1.0.0", "Lanterns"), NetAdvertise.EngineIdentity(pack));

            var server = Path.Combine(root, "greeter");
            Directory.CreateDirectory(server);
            File.WriteAllText(Path.Combine(server, "pack.toml"), "id = \"you.greeter\"\nside = \"server\"\n");
            File.WriteAllText(Path.Combine(server, "main.luau"), "");
            Assert.False(NetAdvertise.EngineKindOf("enshwick", server));

            var dll = Path.Combine(root, "lockers");
            Directory.CreateDirectory(dll);
            File.WriteAllBytes(Path.Combine(dll, "lockers.dll"), System.Text.Encoding.ASCII.GetBytes("MZ\0enshwick_mod_query\0"));
            Assert.True(NetAdvertise.EngineKindOf("enshwick", dll));
            Assert.Equal("lockers", NetAdvertise.EngineIdentity(dll).Id);

            // the loader's own folder and other engines' folders in the shared mods/ are not Enshwick mods
            var loader = Path.Combine(root, "enshwick");
            Directory.CreateDirectory(loader);
            File.WriteAllBytes(Path.Combine(loader, "enshwick.dll"), System.Text.Encoding.ASCII.GetBytes("enshwick_mod_abi"));
            Assert.Null(NetAdvertise.EngineKindOf("enshwick", loader));
            File.WriteAllText(Path.Combine(dll, "flame.json"), "{}");
            Assert.Null(NetAdvertise.EngineKindOf("enshwick", dll));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("# comment = \"\"\"\nid = 'you.real'\nside = 'server'\n")]
    [InlineData("description = \"\"\"\nnot a close: \\\"\"\"\nside = 'server'\n\"\"\"\nid = 'you.real'\n")]
    public void Comments_and_escaped_multiline_delimiters_cannot_spoof_pack_metadata(string toml)
    {
        WithPack(toml, dir =>
        {
            Assert.Equal("you.real", NetAdvertise.EngineIdentity(dir, "enshwick").Id);
            Assert.Equal(!toml.StartsWith('#'), NetAdvertise.EngineKindOf("enshwick", dir));
        });
    }

    [Theory]
    [InlineData("id = 'one'\nid = 'two'\n")]
    [InlineData("id = 'one'\n\"id\" = 'two'\n")]
    [InlineData("id = '.invalid'\n")]
    [InlineData("id = 'enshwick'\n")]
    [InlineData("id = 'con.config'\n")]
    [InlineData("id = 'you.pack.'\n")]
    [InlineData("id = 'one'\nversion = '1'\n")]
    [InlineData("id = 'one'\nversion = '1.0.0-01'\n")]
    [InlineData("id = 'one'\nversion = '2147483648.0.0'\n")]
    [InlineData("id = 'one'\nversion = 'v1.0.0'\n")]
    [InlineData("id = 'one'\nversion = ' 1.0.0'\n")]
    [InlineData("id = 'one'\nside = false\n")]
    [InlineData("id = 'one'\nside = \"ser\\nver\"\n")]
    [InlineData("id = 'one'\n# bad\u0001\n")]
    [InlineData("id = 'one'\nname = \"bad\\uD800\"\n")]
    [InlineData("id = 'one'\nname = \"bad\\U00110000\"\n")]
    [InlineData("id = 'one'\nname = \"bad\\q\"\n")]
    [InlineData("id = 'one'\nname = \"open\n")]
    [InlineData("id = 'one'\nauthors = [\"]\",\n\"id='spoof'\"]\n")]
    [InlineData("id = 'one'\nvalue = {\nside = 'server'\n}\n")]
    [InlineData("id = 'one'\n[broken\n")]
    public void Invalid_or_unsupported_pack_metadata_is_never_advertised(string toml)
    {
        WithPack(toml, dir =>
        {
            Assert.Null(NetAdvertise.EngineKindOf("enshwick", dir));
            Assert.Null(NetAdvertise.EngineIdentity(dir, "enshwick").Id);
            Assert.Empty(NetAdvertise.TomlStrings(Path.Combine(dir, "pack.toml")));
        });
    }

    [Fact]
    public void Pack_metadata_decodes_multiline_strings_and_unicode_scalars()
    {
        WithPack("id = \"\"\"you.\\\n  real\"\"\"\nname = \"Lantern \\U0001F525\"\nside = '''server'''\n", dir =>
        {
            Assert.Equal(("you.real", "0.0.0", "Lantern 🔥"), NetAdvertise.EngineIdentity(dir, "enshwick"));
            Assert.False(NetAdvertise.EngineKindOf("enshwick", dir));
        });
    }

    [Theory]
    [InlineData("2147483647.0.0")]
    [InlineData("1.2.3-rc.1+build.01")]
    public void Pack_versions_preserve_valid_canonical_semver(string version)
    {
        WithPack("id = 'you.real'\nversion = '" + version + "'\n", dir =>
            Assert.Equal(version, NetAdvertise.EngineIdentity(dir, "enshwick").Version));
    }

    [Fact]
    public void Enshwick_pack_identity_and_side_ignore_adjacent_mod_json()
    {
        WithPack("id = 'you.real'\nversion = '2.0.0'\nside = 'both'\n", dir =>
        {
            File.WriteAllText(Path.Combine(dir, "mod.json"), "{\"id\":\"you.spoof\",\"version\":\"9\",\"side\":\"server\",\"clients\":\"none\"}");
            Assert.True(NetAdvertise.EngineKindOf("enshwick", dir));
            Assert.Equal("you.real", NetAdvertise.EngineIdentity(dir, "enshwick").Id);
            Assert.Equal("2.0.0", NetAdvertise.EngineIdentity(dir, "enshwick").Version);
        });
    }

    [Fact]
    public void Enshwick_dll_requirement_ignores_unrelated_mod_json()
    {
        WithPack("", dir =>
        {
            File.Delete(Path.Combine(dir, "pack.toml"));
            File.WriteAllBytes(Path.Combine(dir, "mod.dll"), System.Text.Encoding.ASCII.GetBytes("MZ\0enshwick_mod_query\0"));
            File.WriteAllText(Path.Combine(dir, "mod.json"), "{\"id\":\"you.spoof\",\"side\":\"server\",\"clients\":\"none\"}");
            Assert.True(NetAdvertise.EngineKindOf("enshwick", dir));
            Assert.Equal("folder", NetAdvertise.EngineIdentity(dir, "enshwick").Id);
        });
    }

    [Fact]
    public void Oversized_invalid_utf8_and_symlinked_packs_are_not_advertised()
    {
        WithPack("id = 'you.real'\n", dir =>
        {
            var file = Path.Combine(dir, "pack.toml");
            File.WriteAllText(file, "id = 'you.real'\n#" + new string('x', 1024 * 1024));
            Assert.Null(NetAdvertise.EngineKindOf("enshwick", dir));
            File.WriteAllBytes(file, [0xff, 0xfe, 0x61, 0]);
            Assert.Null(NetAdvertise.EngineKindOf("enshwick", dir));
            File.WriteAllText(file, "id = 'you.real'\nname = '" + new string('é', 65) + "'\n");
            Assert.Null(NetAdvertise.EngineKindOf("enshwick", dir));
            if (!OperatingSystem.IsWindows())
            {
                var target = Path.Combine(dir, "real.toml");
                File.Move(file, target);
                File.WriteAllText(target, "id = 'you.real'\n");
                File.CreateSymbolicLink(file, target);
                Assert.Null(NetAdvertise.EngineKindOf("enshwick", dir));
            }
        });
    }

    private static void WithPack(string toml, Action<string> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "kiln-pack-advert-" + Guid.NewGuid());
        var dir = Path.Combine(root, "folder");
        Directory.CreateDirectory(dir);
        try { File.WriteAllText(Path.Combine(dir, "pack.toml"), toml); test(dir); }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Shroudforge_advertisement_uses_the_configured_mods_folder()
    {
        var game = Path.Combine(Path.GetTempPath(), "kiln-sf-advert-" + Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(game, "shroudforge/config"));
        try
        {
            File.WriteAllText(Path.Combine(game, "shroudforge/config/modloader-config.json"), "{\"paths\":{\"mods\":\"custom\\\\packages\"}}");
            Assert.Equal(Path.Combine(game, "custom", "packages"), NetAdvertise.ShroudForgeRoot(game));
        }
        finally { Directory.Delete(game, true); }
    }

    /// somamint's report (2026-12-06): Climb Anywhere off in the profile, the player's own folder (ShroudForge's own switch
    /// on, which Kiln never writes) skipped by the runtime this start (shroudforge.json profileOff, skipped: true), and the
    /// host still advertised it as a mod players need. A row the runtime did not skip still runs, and a state file of
    /// another process says nothing about this start.
    [Theory]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, true, true)]
    public void A_shroudforge_folder_skipped_this_start_is_not_advertised(bool skipped, bool thisProcess, bool advertised, bool oldState)
    {
        var game = Path.Combine(Path.GetTempPath(), "kiln-sf-off-" + Guid.NewGuid());
        foreach (var (folder, id) in new[] { ("climb-anywhere", "climb-anywhere"), ("ammo-slots", "ammo-slots") })
        {
            var dir = Path.Combine(game, "mods", folder);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "mod.json"), $"{{\"id\":\"{id}\",\"version\":\"0.3.2\"}}");
            File.WriteAllText(Path.Combine(dir, "extended.mod.json"), "{\"schemaVersion\":1,\"launcher\":\"SF\",\"enabled\":true,\"targets\":[\"client\"]}");
        }
        Directory.CreateDirectory(Path.Combine(game, "kiln", "state"));
        try
        {
            var pid = thisProcess ? Environment.ProcessId : Environment.ProcessId + 1;
            File.WriteAllText(Path.Combine(game, "kiln", "state", "shroudforge.json"),
                $"{{\"pid\":{pid},\"profileOff\":[{{\"id\":\"climb-anywhere\",\"package\":\"climb-anywhere\"," +
                $"\"path\":\"\\\\\\\\?\\\\S:\\\\steamapps\\\\common\\\\Enshrouded\\\\mods\\\\climb-anywhere\",\"own\":true,\"skipped\":{(skipped ? "true" : "false")}}}]}}");
            if (oldState)
            {
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                File.SetLastWriteTimeUtc(Path.Combine(game, "kiln", "state", "shroudforge.json"), process.StartTime.ToUniversalTime().AddMinutes(-1));
            }
            var ids = NetAdvertise.EngineMods(game, null).Select(c => c.Id).ToList();
            Assert.Contains("ammo-slots", ids);
            Assert.Equal(advertised, ids.Contains("climb-anywhere"));
        }
        finally { Directory.Delete(game, true); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"pid\":\"$pid\",\"profileOff\":[]}")]
    [InlineData("{\"pid\":null,\"profileOff\":[]}")]
    [InlineData("{\"pid\":true,\"profileOff\":[]}")]
    [InlineData("{\"pid\":{},\"profileOff\":[]}")]
    [InlineData("{\"pid\":[],\"profileOff\":[]}")]
    [InlineData("{\"pid\":1.5,\"profileOff\":[]}")]
    [InlineData("{\"pid\":9223372036854775808,\"profileOff\":[]}")]
    [InlineData("{\"pid\":$pid,\"profileOff\":null}")]
    [InlineData("{\"pid\":$pid,\"profileOff\":{}}")]
    [InlineData("{\"pid\":$pid,\"profileOff\":[null,1,{}, {\"skipped\":\"true\",\"path\":\"climb-anywhere\"}, {\"skipped\":true,\"path\":null}, {\"skipped\":true,\"path\":123}, {\"skipped\":true,\"path\":\"/\"}]}")]
    public void Missing_or_malformed_shroudforge_state_does_not_hide_mods(string? state)
    {
        WithShroudforgeState(state, (game, _) => Assert.Equal("package.test", Assert.Single(NetAdvertise.EngineMods(game, null)).Id));
    }

    [Theory]
    [InlineData(@"\\?\S:\steamapps\common\Enshrouded\custom\packages\CLIMB-ANYWHERE")]
    [InlineData(@"S:\deep\custom\packages\Climb-Anywhere\\")]
    [InlineData("/deep/game/custom/packages/climb-anywhere///")]
    [InlineData(@"custom\packages/climb-anywhere\/")]
    [InlineData("climb-anywhere")]
    public void Skipped_folder_names_match_with_case_separators_and_a_bom(string path)
    {
        WithShroudforgeState(SkippedState(path), (game, _) => Assert.Empty(NetAdvertise.EngineMods(game, null)), bom: true);
    }

    [Fact]
    public void A_shroudforge_state_being_written_is_ignored_and_retried()
    {
        WithShroudforgeState("{", (game, file) =>
        {
            Assert.NotEmpty(NetAdvertise.EngineMods(game, null));
            File.WriteAllText(file, SkippedState("climb-anywhere"));
            using (var writer = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None))
                Assert.NotEmpty(NetAdvertise.EngineMods(game, null));
            Assert.Empty(NetAdvertise.EngineMods(game, null));
        });
    }

    private static string SkippedState(string path) => System.Text.Json.JsonSerializer.Serialize(new
    {
        pid = Environment.ProcessId, updated = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), side = "client",
        profileOff = new[] { new { id = "library.id", package = "package.test", path, own = true, skipped = true } },
    });

    private static void WithShroudforgeState(string? state, Action<string, string> test, bool bom = false)
    {
        var game = Path.Combine(Path.GetTempPath(), "kiln-sf-state-" + Guid.NewGuid());
        var dir = Path.Combine(game, "custom", "packages", "climb-anywhere");
        var file = Path.Combine(game, "kiln", "state", "shroudforge.json");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        Directory.CreateDirectory(Path.Combine(game, "shroudforge", "config"));
        try
        {
            File.WriteAllText(Path.Combine(game, "shroudforge", "config", "modloader-config.json"), "{\"paths\":{\"mods\":\"custom\\\\packages\"}}");
            File.WriteAllText(Path.Combine(dir, "mod.json"), "{\"id\":\"package.test\",\"version\":\"1.0.0\"}");
            File.WriteAllText(Path.Combine(dir, "extended.mod.json"), "{\"enabled\":true,\"targets\":[\"client\",\"server\"]}");
            if (state != null) File.WriteAllText(file, state.Replace("$pid", Environment.ProcessId.ToString()), new System.Text.UTF8Encoding(bom));
            test(game, file);
        }
        finally { Directory.Delete(game, true); }
    }

    private static byte[] Utf8Bytes(string s) => System.Text.Encoding.UTF8.GetBytes(s);
    private static byte[] Utf8BomBytes(string s) => [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes(s)];
    private static byte[] Utf16LeBytes(string s) => [0xFF, 0xFE, .. System.Text.Encoding.Unicode.GetBytes(s)];
    private static byte[] Utf16BeBytes(string s) => [0xFE, 0xFF, .. System.Text.Encoding.BigEndianUnicode.GetBytes(s)];

    // Shared 32-case EMF switch table: exact parity with crates/kiln-manage/src/modpack.rs emf_switch_cases_match_kiln_network.
    public static IEnumerable<object?[]> EmfSwitchCases()
    {
        // (name, folder, manifestEnabledJson, kilnIni, legacyIni, legacyNewer, expectedAdvertised)
        yield return ["no_ini_manifest_default_on", "probe", null, null, null, null, true];
        yield return ["no_ini_manifest_enabled_true", "probe", "true", null, null, null, true];
        yield return ["no_ini_manifest_enabled_false", "probe", "false", null, null, null, false];
        yield return ["no_ini_manifest_enabled_non_bool", "probe", "\"false\"", null, null, null, true];
        yield return ["kiln_ini_off_0", "probe", null, Utf8Bytes("[probe]\nenabled=0\n"), null, null, false];
        yield return ["kiln_ini_off_false", "probe", null, Utf8Bytes("[PROBE]\r\n  Enabled = FALSE \t\r\n"), null, null, false];
        yield return ["kiln_ini_off_no", "probe", null, Utf8Bytes("[probe]\nENABLED=No\n"), null, null, false];
        yield return ["kiln_ini_off_off", "probe", null, Utf8Bytes("; comment\n# comment\n[ probe ]\n enabled = off\n"), null, null, false];
        yield return ["kiln_ini_on_1_over_manifest_false", "probe", "false", Utf8Bytes("[probe]\nenabled=1\n"), null, null, true];
        yield return ["kiln_ini_on_yes_over_manifest_false", "probe", "false", Utf8Bytes("[probe]\nenabled=YES\n"), null, null, true];
        yield return ["kiln_ini_utf8_bom_off", "probe", null, Utf8BomBytes("[probe]\r\nenabled=0\r\n"), null, null, false];
        yield return ["kiln_ini_utf16le_bom_off", "probe", null, Utf16LeBytes("[probe]\r\nname=caf\u00e9\r\nenabled=0\r\n"), null, null, false];
        yield return ["kiln_ini_utf16be_ignored", "probe", null, Utf16BeBytes("[probe]\nenabled=0\n"), null, null, true];
        yield return ["kiln_ini_ansi_bytes_off", "probe", null, (byte[])[(byte)';', (byte)' ', 0xE9, (byte)'\n', .. Utf8Bytes("[probe]\nlabel="), 0x80, (byte)'\n', .. Utf8Bytes("enabled=0\n")], null, null, false];
        yield return ["kiln_ini_unclosed_section_off", "probe", null, Utf8Bytes("[probe\nenabled=0\n"), null, null, false];
        yield return ["kiln_ini_last_key_wins_on", "probe", null, Utf8Bytes("[probe]\nenabled=0\nenabled=1\n"), null, null, true];
        yield return ["kiln_ini_last_key_wins_off", "probe", null, Utf8Bytes("[probe]\nenabled=1\nenabled=0\n"), null, null, false];
        yield return ["kiln_ini_first_section_only", "probe", null, Utf8Bytes("[probe]\nx=1\n[PROBE]\nenabled=0\n"), null, null, true];
        yield return ["kiln_ini_other_section_ignored", "probe", null, Utf8Bytes("[other]\nenabled=0\n[probe2]\nenabled=0\n"), null, null, true];
        yield return ["kiln_ini_key_before_section_ignored", "probe", null, Utf8Bytes("enabled=0\n[probe]\n"), null, null, true];
        yield return ["kiln_ini_inline_comment_invalid", "probe", null, Utf8Bytes("[probe]\nenabled=0 ;comment\n"), null, null, true];
        yield return ["kiln_ini_invalid_falls_back_to_manifest_false", "probe", "false", Utf8Bytes("[probe]\nenabled=maybe\n"), null, null, false];
        yield return ["kiln_ini_commented_out_enabled", "probe", null, Utf8Bytes("[probe]\n;enabled=0\n#enabled=0\n"), null, null, true];
        yield return ["legacy_ini_when_kiln_absent_off", "probe", null, null, Utf8Bytes("[probe]\r\nenabled=0\r\n"), null, false];
        yield return ["legacy_ini_when_kiln_absent_on_over_manifest_false", "probe", "false", null, Utf8Bytes("[probe]\r\nenabled=1\r\n"), null, true];
        yield return ["legacy_newer_emf_crlf_overrides_kiln_off", "probe", null, Utf8Bytes("[probe]\nenabled=1\n"), Utf8Bytes("[probe]\r\nenabled=0\r\n"), true, false];
        yield return ["legacy_newer_emf_utf16le_overrides_kiln_on", "probe", null, Utf8Bytes("[probe]\nenabled=0\n"), Utf16LeBytes("[probe]\r\nenabled=1\r\n"), true, true];
        yield return ["legacy_older_does_not_override_kiln", "probe", null, Utf8Bytes("[probe]\nenabled=0\n"), Utf8Bytes("[probe]\r\nenabled=1\r\n"), false, false];
        yield return ["legacy_newer_lf_only_not_emf_ignored", "probe", null, Utf8Bytes("[probe]\nenabled=0\n"), Utf8Bytes("[probe]\nenabled=1\n"), true, false];
        yield return ["legacy_newer_ignored_after_imported_marker", "probe", null, Utf8Bytes("[probe]\nenabled=0\nkiln_imported_switch=1\n"), Utf8Bytes("[probe]\r\nenabled=1\r\n"), true, false];
        yield return ["legacy_newer_invalid_keeps_kiln", "probe", null, Utf8Bytes("[probe]\nenabled=0\n"), Utf8Bytes("[probe]\r\nenabled=1\r\nenabled=maybe\r\n"), true, false];
        yield return ["folder_name_differs_from_manifest_id", "MyProbe", null, Utf8Bytes("[probe]\nenabled=0\n"), null, null, false];
    }

    [Theory]
    [MemberData(nameof(EmfSwitchCases))]
    public void Emf_switch_cases_decide_advertisement_as_kiln_emf_does(
        string name, string folder, string? manifestEnabledJson, byte[]? kilnIni, byte[]? legacyIni, bool? legacyNewer, bool expected)
    {
        var game = Path.Combine(Path.GetTempPath(), "kiln-emf-sw-" + Guid.NewGuid());
        try
        {
            var modDir = Path.Combine(game, "emf", "mods", folder);
            Directory.CreateDirectory(modDir);
            var enabledPart = manifestEnabledJson is null ? "" : $",\"enabled\":{manifestEnabledJson}";
            File.WriteAllText(Path.Combine(modDir, "mod.json"),
                $"{{\"id\":\"probe\",\"version\":\"1.0.0\",\"clients\":\"mod\"{enabledPart}}}");
            var kilnFile = Path.Combine(game, "kiln", "config", "emf", "probe.ini");
            var legacyFile = Path.Combine(game, "emf", "config", "probe.ini");
            if (kilnIni is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(kilnFile)!);
                File.WriteAllBytes(kilnFile, kilnIni);
            }
            if (legacyIni is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(legacyFile)!);
                File.WriteAllBytes(legacyFile, legacyIni);
            }
            if (kilnIni is not null && legacyIni is not null && legacyNewer is not null)
            {
                var baseTime = DateTime.UtcNow.AddMinutes(-2);
                File.SetLastWriteTimeUtc(kilnFile, legacyNewer.Value ? baseTime : baseTime.AddSeconds(30));
                File.SetLastWriteTimeUtc(legacyFile, legacyNewer.Value ? baseTime.AddSeconds(30) : baseTime);
            }
            var ids = NetAdvertise.EngineMods(game, null).Select(c => c.Id).ToList();
            Assert.True(ids.Contains("probe") == expected, $"{name}: expected advertised={expected}, got [{string.Join(", ", ids)}]");
        }
        finally { Directory.Delete(game, true); }
    }

    [Fact]
    public void Unreadable_emf_ini_counts_mod_as_on()
    {
        var game = Path.Combine(Path.GetTempPath(), "kiln-emf-unreadable-" + Guid.NewGuid());
        try
        {
            var modDir = Path.Combine(game, "emf", "mods", "probe");
            Directory.CreateDirectory(modDir);
            File.WriteAllText(Path.Combine(modDir, "mod.json"), "{\"id\":\"probe\",\"version\":\"1.0.0\",\"clients\":\"mod\",\"enabled\":false}");
            var ini = Path.Combine(game, "kiln", "config", "emf", "probe.ini");

            // Directory in place of ini: unreadable -> on
            Directory.CreateDirectory(ini);
            Assert.Contains("probe", NetAdvertise.EngineMods(game, null).Select(c => c.Id));
            Directory.Delete(ini);

            // Oversized (> 1 MiB): unreadable -> on
            File.WriteAllText(ini, "[probe]\nenabled=0\n;" + new string('x', 1024 * 1024));
            Assert.Contains("probe", NetAdvertise.EngineMods(game, null).Select(c => c.Id));

            // Locked file (Windows) or chmod 000 (Unix): unreadable -> on
            File.WriteAllText(ini, "[probe]\nenabled=0\n");
            if (OperatingSystem.IsWindows())
            {
                using var lockStream = new FileStream(ini, FileMode.Open, FileAccess.Write, FileShare.None);
                Assert.Contains("probe", NetAdvertise.EngineMods(game, null).Select(c => c.Id));
            }
            else
            {
                File.SetUnixFileMode(ini, UnixFileMode.None);
                try { Assert.Contains("probe", NetAdvertise.EngineMods(game, null).Select(c => c.Id)); }
                finally { File.SetUnixFileMode(ini, UnixFileMode.UserRead | UnixFileMode.UserWrite); }

                // Symlinked ini: unreadable -> on
                var target = Path.Combine(game, "real.ini");
                File.WriteAllText(target, "[probe]\nenabled=0\n");
                File.Delete(ini);
                File.CreateSymbolicLink(ini, target);
                Assert.Contains("probe", NetAdvertise.EngineMods(game, null).Select(c => c.Id));
            }
        }
        finally { Directory.Delete(game, true); }
    }

    [Theory]
    [InlineData("loaded", true)]
    [InlineData("script", true)]
    [InlineData("disabled", false)]
    [InlineData("rejected", false)]
    [InlineData("failed", false)]
    public void Emf_state_this_start_decides_whether_mod_is_advertised(string status, bool advertised)
    {
        var game = Path.Combine(Path.GetTempPath(), "kiln-emf-state-" + Guid.NewGuid());
        try
        {
            foreach (var id in new[] { "alpha", "beta" })
            {
                var dir = Path.Combine(game, "emf", "mods", id);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "mod.json"), $"{{\"id\":\"{id}\",\"version\":\"1.0.0\",\"clients\":\"mod\"}}");
            }
            // Even if the INI on disk was toggled to enabled=0 mid-session (for next restart), a loaded/script
            // mod in this process's emf.json is still running right now.
            var ini = Path.Combine(game, "kiln", "config", "emf", "alpha.ini");
            Directory.CreateDirectory(Path.GetDirectoryName(ini)!);
            File.WriteAllText(ini, "[alpha]\nenabled=0\n");
            Directory.CreateDirectory(Path.Combine(game, "kiln", "state"));
            File.WriteAllText(Path.Combine(game, "kiln", "state", "emf.json"), System.Text.Json.JsonSerializer.Serialize(new
            {
                format = 1,
                pid = Environment.ProcessId,
                steppedAside = false,
                mods = new[]
                {
                    new { id = "alpha", status, origin = "legacy", folder = @"\\?\Z:\server\emf\mods\alpha\" },
                    new { id = "beta", status = "loaded", origin = "legacy", folder = @"\\?\Z:\server\emf\mods\beta" },
                },
            }), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var ids = NetAdvertise.EngineMods(game, null).Select(c => c.Id).ToList();
            Assert.Contains("beta", ids);
            Assert.Equal(advertised, ids.Contains("alpha"));
        }
        finally { Directory.Delete(game, true); }
    }

    [Theory]
    [InlineData("other-pid", true)]
    [InlineData("no-pid", true)]
    [InlineData("old-mtime", true)]
    [InlineData("stepped-aside", true)]
    [InlineData("malformed", true)]
    [InlineData("profile-disabled", false)]
    public void Stale_or_invalid_emf_state_falls_back_to_ini_while_profile_off_excludes(string mode, bool advertised)
    {
        var game = Path.Combine(Path.GetTempPath(), "kiln-emf-fallback-" + Guid.NewGuid());
        try
        {
            var dir = Path.Combine(game, "emf", "mods", "alpha");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "mod.json"), "{\"id\":\"alpha\",\"version\":\"1.0.0\",\"clients\":\"mod\"}");
            var state = Path.Combine(game, "kiln", "state", "emf.json");
            Directory.CreateDirectory(Path.GetDirectoryName(state)!);
            var json = mode switch
            {
                "other-pid" => $"{{\"pid\":{Environment.ProcessId + 1},\"steppedAside\":false,\"mods\":[{{\"id\":\"alpha\",\"status\":\"disabled\"}}]}}",
                "no-pid" => "{\"steppedAside\":false,\"mods\":[{\"id\":\"alpha\",\"status\":\"disabled\"}]}",
                "old-mtime" => $"{{\"pid\":{Environment.ProcessId},\"steppedAside\":false,\"mods\":[{{\"id\":\"alpha\",\"status\":\"disabled\"}}]}}",
                "stepped-aside" => $"{{\"pid\":{Environment.ProcessId},\"steppedAside\":true,\"mods\":[{{\"id\":\"alpha\",\"status\":\"disabled\"}}]}}",
                "malformed" => "{",
                "profile-disabled" => $"{{\"pid\":{Environment.ProcessId},\"steppedAside\":false,\"mods\":[{{\"id\":\"alpha\",\"status\":\"disabled\",\"origin\":\"profile\",\"folder\":\"C:\\\\Data\\\\library\\\\emf\\\\alpha\\\\abc\"}}]}}",
                _ => throw new ArgumentOutOfRangeException(nameof(mode)),
            };
            File.WriteAllText(state, json);
            if (mode == "old-mtime")
            {
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                File.SetLastWriteTimeUtc(state, process.StartTime.ToUniversalTime().AddMinutes(-1));
            }
            var ids = NetAdvertise.EngineMods(game, null).Select(c => c.Id).ToList();
            Assert.Equal(advertised, ids.Contains("alpha"));
        }
        finally { Directory.Delete(game, true); }
    }
}
