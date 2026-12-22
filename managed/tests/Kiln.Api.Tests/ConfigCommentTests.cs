// SPDX-License-Identifier: MIT
// An admin's own comments in a config file stay with the key they stand at, on every load and every write Kiln makes to
// the file; Kiln's own comments are still written anew from the config class.
using Xunit;

namespace Kiln.Api.Tests;

public sealed class CommentV1
{
    [Comment("How many homes a player may set.")]
    public int MaxHomes { get; set; } = 3;

    [Comment("The old name of a key the mod renames.")]
    public int Radius { get; set; } = 4;
}

public sealed class CommentV2
{
    [Comment("How many homes each player may set, beds included.")]
    public int MaxHomes { get; set; } = 5;

    [Comment("How far a home reaches.")]
    public int Reach { get; set; } = 4;
}

public sealed class ConfigCommentTests : KilnTest
{
    private string FileOf(string id) => Path.Combine(Root, "config", id + ".json");

    private ModConfig<TestConfig> Register(string mod) => As(NewMod(mod), () => Config.Register<TestConfig>());

    /// <summary>Kiln's own text of a fresh TestConfig file of <paramref name="mod"/>.</summary>
    private string Fresh(string mod)
    {
        Register(mod);
        return File.ReadAllText(FileOf(mod));
    }

    /// <summary><paramref name="text"/> with <paramref name="added"/> put before the one place <paramref name="before"/> stands.</summary>
    private static string Before(string text, string before, string added) => Replace(text, before, added + before);

    private static string Replace(string text, string old, string now)
    {
        var at = text.IndexOf(old, StringComparison.Ordinal);
        Assert.True(at >= 0 && text.IndexOf(old, at + 1, StringComparison.Ordinal) < 0, $"not exactly once: {old}");
        return text[..at] + now + text[(at + old.Length)..];
    }

    /// <summary>A comment at every place an admin can write one.</summary>
    private static string Annotate(string text)
    {
        text = "// TOP: our server's settings\n" + text;
        text = Replace(text, "\n{\n", "\n// HEAD: between Kiln's header and the brace\n{ // BRACE: end of the opening line\n");
        text = Before(text, "  // How many homes a player may set.", "  // ABOVEBLOCK: agreed in March\n\n");
        text = Before(text, "  \"maxHomes\": 3", "  // ABOVEKEY: do not raise\n");
        text = Replace(text, "\"greeting\": \"Welcome!\",", "\"greeting\": \"Welcome!\",   // EOL: shown on join, \"quotes\" and // slashes");
        text = Before(text, "  \"difficulty\"", "  /* BLOCK: a block comment\n     over two lines */\n");
        text = Replace(text, "\"banned\": [\"griefer\"],", "\"banned\": [\n    \"griefer\" // LISTITEM: broke the spawn\n  ],");
        text = Replace(text, "\"pvp\": {\n", "\"pvp\": { // SECTIONOPEN: fights\n");
        text = Before(text, "    \"enabled\"", "    // NESTED: weekends only\n");
        text = Replace(text, "    \"damageFactor\": 1\n  }\n", "    \"damageFactor\": 1 // NESTEDEOL\n    // SECTIONTAIL: more later\n  } // SECTIONCLOSE\n\n  // ENDOFOBJECT: nothing after this\n");
        return text + "// BOTTOM: the end of the file\n";
    }

    private static void Touch(string file, string text)
    {
        File.WriteAllText(file, text);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
    }

    private void Poll()
    {
        Config.Poll();
        Step();
    }

    [Fact]
    public void An_admins_comments_stay_where_they_stand_through_loads_and_writes()
    {
        var cfg = Register("notes");
        var file = FileOf("notes");
        var annotated = Annotate(File.ReadAllText(file));
        // out of range: the load has to write the file again, with the clamped value
        Touch(file, Replace(annotated, "\"maxHomes\": 3", "\"maxHomes\": 99"));
        cfg.Reload();
        var expected = Replace(annotated, "\"maxHomes\": 3", "\"maxHomes\": 50");
        Assert.Equal(expected, File.ReadAllText(file));

        File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        cfg.Reload();
        Assert.Equal(expected, File.ReadAllText(file));
        Assert.Equal(2020, File.GetLastWriteTimeUtc(file).Year);  // a second load writes nothing

        cfg.Set("greeting", "Hello!");
        expected = Replace(expected, "\"greeting\": \"Welcome!\"", "\"greeting\": \"Hello!\"");
        Assert.Equal(expected, File.ReadAllText(file));
        cfg.Value.Pvp.Enabled = true;
        cfg.Save();
        expected = Replace(expected, "\"enabled\": false", "\"enabled\": true");
        Assert.Equal(expected, File.ReadAllText(file));
    }

    [Fact]
    public void A_set_keeps_a_comment_written_since_the_last_read()
    {
        var cfg = Register("unread");
        var file = FileOf("unread");
        var text = Before(File.ReadAllText(file), "  \"maxHomes\"", "  // written while the server runs, not read yet\n");
        File.WriteAllText(file, text);
        cfg.Set("maxHomes", 7);
        Assert.Equal(Replace(text, "\"maxHomes\": 3", "\"maxHomes\": 7"), File.ReadAllText(file));
    }

    [Fact]
    public void Windows_line_endings_keep_the_comments_and_settle_at_once()
    {
        var cfg = Register("crlf");
        var file = FileOf("crlf");
        var annotated = Annotate(File.ReadAllText(file));
        Touch(file, annotated.Replace("\n", "\r\n", StringComparison.Ordinal));
        cfg.Reload();
        Assert.Equal(annotated, File.ReadAllText(file));  // Kiln writes LF, as it always has
        File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        cfg.Reload();
        Assert.Equal(2020, File.GetLastWriteTimeUtc(file).Year);
    }

    [Fact]
    public void A_file_without_comments_is_written_as_before()
    {
        var canonical = Replace(Fresh("plain"), "\"maxHomes\": 3", "\"maxHomes\": 8").Replace("plain", "bare", StringComparison.Ordinal);
        Touch(FileOf("bare"), "{ \"maxHomes\": 8 }");
        Register("bare");
        Assert.Equal(canonical, File.ReadAllText(FileOf("bare")));
    }

    [Fact]
    public void A_hand_written_file_keeps_its_comments_at_their_keys()
    {
        Touch(FileOf("hand"), "/* HAND */\n{ /* FIRST */ \"maxHomes\": 8, /* SECOND */ \"greeting\": \"hi\" // GREET\n}");
        var cfg = Register("hand");
        var text = File.ReadAllText(FileOf("hand"));
        Assert.StartsWith("/* HAND */\n// hand: common config of mod", text, StringComparison.Ordinal);
        Assert.Contains("  // Default: 3 | Range: 1 .. 50\n  /* FIRST */\n  \"maxHomes\": 8,\n", text, StringComparison.Ordinal);
        Assert.Contains("  /* SECOND */\n  \"greeting\": \"hi\", // GREET\n", text, StringComparison.Ordinal);
        cfg.Reload();
        Assert.Equal(text, File.ReadAllText(FileOf("hand")));
    }

    [Fact]
    public void A_commented_list_keeps_its_comments_when_the_list_changes()
    {
        var cfg = Register("list");
        var file = FileOf("list");
        Touch(file, Replace(File.ReadAllText(file), "\"banned\": [\"griefer\"]", "\"banned\": [\n    \"griefer\", // broke the spawn\n    /* and */ \"thief\"\n  ]"));
        cfg.Reload();
        Assert.Equal(["griefer", "thief"], cfg.Value.Banned);
        cfg.Set("banned", new[] { "other" });
        var text = File.ReadAllText(file);
        Assert.Contains("  // broke the spawn\n  /* and */\n  \"banned\": [\"other\"],\n", text, StringComparison.Ordinal);
        cfg.Reload();
        Assert.Equal(text, File.ReadAllText(file));
        for (var i = 0; i < 20; i++) cfg.Set("banned", new[] { "n" + i });  // a mod that changes the list often
        Assert.Equal(Replace(text, "[\"other\"]", "[\"n19\"]"), File.ReadAllText(file));
    }

    [Fact]
    public void Comments_inside_and_above_an_unknown_key_are_not_doubled()
    {
        var cfg = Register("extra");
        var file = FileOf("extra");
        Touch(file, Replace(File.ReadAllText(file), "\"damageFactor\": 1\n  }\n",
            "\"damageFactor\": 1\n  },\n  // MINE: an extra of ours\n  \"ours\": { // INSIDE\n    \"a\": 1 }\n"));
        cfg.Reload();
        var text = File.ReadAllText(file);
        Assert.Contains("  // Unknown key: not used by the mod, kept as written.\n  // MINE: an extra of ours\n  \"ours\": { // INSIDE\n    \"a\": 1 }\n", text,
            StringComparison.Ordinal);
        Assert.Equal(1, Count(text, "// INSIDE"));
        Assert.Equal(1, Count(text, "// Unknown key"));
        cfg.Set("maxHomes", 4);
        Assert.Equal(Replace(text, "\"maxHomes\": 3", "\"maxHomes\": 4"), File.ReadAllText(file));
    }

    [Fact]
    public void A_key_given_twice_keeps_both_sets_of_comments()
    {
        Touch(FileOf("twice"), """
            {
              // ONE
              "maxHomes": 7, // ONEEOL
              "pvp": { // FIRSTOPEN
                // FIRSTKEY
                "enabled": true
              },
              // TWO
              "maxHomes": 9,
              "pvp": { // SECONDOPEN
                "damageFactor": 2
              }
            }
            """);
        var cfg = Register("twice");
        Assert.Equal((9, true, 2.0), (cfg.Value.MaxHomes, cfg.Value.Pvp.Enabled, cfg.Value.Pvp.DamageFactor));
        var text = File.ReadAllText(FileOf("twice"));
        foreach (var mine in new[] { "// ONE\n", "// ONEEOL", "// TWO", "// FIRSTOPEN", "// SECONDOPEN", "// FIRSTKEY" })
            Assert.Equal(1, Count(text, mine));
        cfg.Reload();
        Assert.Equal(text, File.ReadAllText(FileOf("twice")));
    }

    [Fact]
    public void A_mod_update_replaces_Kilns_comments_and_keeps_the_admins_at_the_old_key()
    {
        var mod = NewMod("update");
        As(mod, () => Config.Register<CommentV1>());
        var file = FileOf("update");
        var text = Before(File.ReadAllText(file), "  \"maxHomes\"", "  // homes: ours\n");
        text = Before(text, "  \"radius\"", "  // radius: ours\n");
        Touch(file, text);
        mod.Retire();

        var next = NewMod("update");
        As(next, () => Config.Register<CommentV2>());
        var now = File.ReadAllText(file);
        Assert.DoesNotContain("How many homes a player may set.", now);
        Assert.DoesNotContain("The old name of a key", now);
        Assert.DoesNotContain("Default: 3", now);
        Assert.Contains("// How many homes each player may set, beds included.\n  // Default: 5\n  // homes: ours\n  \"maxHomes\": 3", now, StringComparison.Ordinal);
        Assert.Contains("// How far a home reaches.\n  // Default: 4\n  \"reach\": 4", now, StringComparison.Ordinal);
        Assert.Contains("  // Unknown key: not used by the mod, kept as written.\n  // radius: ours\n  \"radius\": 4\n", now, StringComparison.Ordinal);
        next.Retire();
        As(NewMod("update"), () => Config.Register<CommentV2>());
        Assert.Equal(now, File.ReadAllText(file));
    }

    [Fact]
    public void An_old_comment_Kiln_cannot_tell_is_kept_once()
    {
        var mod = NewMod("unsure");
        As(mod, () => Config.Register<CommentV1>());
        var file = FileOf("unsure");
        mod.Retire();
        Directory.Delete(Path.Combine(Root, "config", ".schema"), recursive: true);  // no record of what Kiln wrote
        var next = NewMod("unsure");
        As(next, () => Config.Register<CommentV2>());
        var now = File.ReadAllText(file);
        Assert.Equal(1, Count(now, "// How many homes a player may set."));
        Assert.Equal(1, Count(now, "// How many homes each player may set, beds included."));
        next.Retire();
        As(NewMod("unsure"), () => Config.Register<CommentV2>());
        Assert.Equal(now, File.ReadAllText(file));
    }

    [Fact]
    public void A_worlds_file_keeps_the_admins_comments_and_loses_the_mods_old_ones()
    {
        var world = Path.Combine(Root, "data", "worlds", "aaaa");
        var file = Path.Combine(world, "config", "wc-world.json");
        var mod = NewMod("wc");
        As(mod, () => Config.RegisterWorld<CommentV1>());
        WorldConfigs.Announce(world);
        File.WriteAllText(file, Before(File.ReadAllText(file), "  \"maxHomes\"", "  // this world only\n"));
        mod.Retire();
        WorldConfigs.Announce(null);

        As(NewMod("wc"), () => Config.RegisterWorld<CommentV2>());
        WorldConfigs.Announce(world);
        var now = File.ReadAllText(file);
        Assert.Contains("// this world only\n  \"maxHomes\": 3", now, StringComparison.Ordinal);
        Assert.DoesNotContain("How many homes a player may set.", now);
        // the launcher refuses a save transfer with a name that starts with a dot (transfer.rs, normalize_transfer_path)
        var names = Directory.EnumerateFileSystemEntries(world, "*", SearchOption.AllDirectories).Select(Path.GetFileName).ToList();
        Assert.Contains("schema", names);
        Assert.DoesNotContain(names, n => n!.StartsWith('.'));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ \"schemaHash\": 1, \"schemaHash\": 2, \"entries\": [] }")]
    [InlineData("{ \"entries\": [ { \"type\": \"no such type\" } ], \"sections\": 5 }")]
    [InlineData("[1]")]
    public void A_broken_record_of_the_last_start_stops_no_config(string record)
    {
        var world = Path.Combine(Root, "data", "worlds", "bbbb");
        foreach (var file in new[] { Path.Combine(Root, "config", ".schema", "rec.json"), Path.Combine(world, "config", "schema", "rec-world.json") })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, record);
        }
        Touch(FileOf("rec"), "{ \"maxHomes\": 7 // ours\n}");
        Touch(Path.Combine(world, "config", "rec-world.json"), "{ \"maxHomes\": 8 // ours\n}");
        WorldConfigs.Announce(world);
        var mod = NewMod("rec");
        var (global, perWorld) = As(mod, () => (Config.Register<CommentV1>(), Config.RegisterWorld<CommentV1>()));
        Assert.Equal((7, 8), (global.Value.MaxHomes, perWorld.Value.MaxHomes));
        Assert.Contains("\"maxHomes\": 7, // ours\n", File.ReadAllText(global.FilePath), StringComparison.Ordinal);
        Assert.Contains("\"maxHomes\": 8, // ours\n", File.ReadAllText(perWorld.FilePath), StringComparison.Ordinal);
    }

    [Fact]
    public void A_set_over_a_broken_edit_keeps_the_comments_of_the_last_good_text()
    {
        var cfg = Register("broken");
        var file = FileOf("broken");
        var text = Before(File.ReadAllText(file), "  \"maxHomes\"", "  // ours\n");
        Touch(file, text);
        cfg.Reload();
        File.WriteAllText(file, text[..(text.Length / 2)]);  // an editor halfway through its save
        cfg.Set("maxHomes", 7);
        Assert.Equal(Replace(text, "\"maxHomes\": 3", "\"maxHomes\": 7"), File.ReadAllText(file));
    }

    public sealed class BrokenComment
    {
        [Comment("A lone line end\rbreaks the file's JSON, as it always has.")]
        public int A { get; set; } = 1;
    }

    [Fact]
    public void Where_the_comments_cannot_be_kept_the_file_is_written_without_them_and_the_log_says_so_once()
    {
        Touch(FileOf("net"), "{ \"a\": 5 // ours\n}");
        var cfg = As(NewMod("net"), () => Config.Register<BrokenComment>());
        Assert.Equal(5, cfg.Value.A);
        var text = File.ReadAllText(FileOf("net"));
        Assert.EndsWith("breaks the file's JSON, as it always has.\n  // Default: 1\n  \"a\": 5\n}\n", text, StringComparison.Ordinal);
        Touch(FileOf("net"), "{ \"a\": 6 // ours\n}");
        cfg.Reload();
        cfg.Set("a", 7);
        Assert.Equal(7, cfg.Value.A);
        Assert.Null(cfg.LastWriteError);
        Assert.Equal(Replace(text, "\"a\": 5", "\"a\": 7"), File.ReadAllText(FileOf("net")));
        Assert.Equal(1, Backend.Lines.Count(l => l.Contains("could not be kept")));
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;
}
