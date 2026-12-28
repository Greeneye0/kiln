using System.Diagnostics;
using Xunit;

namespace Kiln.KilnTextTests;

// Kiln's own in-game texts (KilnText, docs/kiln/translating-game.md): English built in, the files of <kiln>/locales, the
// lookup (the language, its main variety, English), placeholders, plurals, the setting (auto follows the game's language,
// a tag forces one) and the live switch.
[Collection(Kiln.FakeUi.UiSerial.Name)]
public sealed class KilnTextTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kiln-text-" + Guid.NewGuid().ToString("N"));

    public KilnTextTests()
    {
        Directory.CreateDirectory(_dir);
        KilnText.ResetForTests();
        KilnText.Directory = _dir;
        GameLanguageSource.Override = () => "en-us";
    }

    public void Dispose()
    {
        KilnText.ResetForTests();
        GameLanguageSource.ResetForTests();
        try { Directory.Delete(_dir, true); }
        catch (IOException) { }
    }

    private void File(string name, string json) => System.IO.File.WriteAllText(Path.Combine(_dir, name), json);

    [Fact]
    public void Equipment_only_translates_a_mods_Appearance_section_when_the_glider_shares_it()
    {
        File("de.json", """{ "language": { "name": "Deutsch" }, "equipment_manager": { "appearance": "Aussehen" } }""");
        KilnText.Configure("de");
        var hat = new ExtraEquipmentSlotView("mod:hat", "Hat", "Appearance", new(1), default, 0, 0);
        var glider = new ExtraEquipmentSlotView(CosmeticGliderSlot.FullId, "Cosmetic glider", "Appearance", new(2), default, 0, 0);
        static EquipmentSheet Copy(params ExtraEquipmentSlotView[] slots)
        {
            var w = new NetWriter();
            EquipmentSheet.Encode(new EquipmentSheet(1, 1, slots, [], ItemsStatus.Done), w);
            var r = new NetReader(w.WrittenSpan);
            return EquipmentSheet.Decode(ref r);
        }
        Assert.Equal("Appearance", Assert.Single(Copy(hat).Slots).Group);
        var both = Copy(hat, glider);
        Assert.All(both.Slots, s => Assert.Equal("Aussehen", s.Group));
        Assert.Equal("Appearance", Assert.Single(Copy(both.Slots[0]).Slots).Group);
    }

    [Fact]
    public void English_is_built_in_without_any_file()
    {
        Assert.Equal("Mods", KilnText.T("native.menu.mods"));
        Assert.Equal("English", KilnText.NameOf("en"));
        Assert.Equal(["en"], KilnText.Languages());
        Assert.Equal("Kiln 0.2.0 - 3 Mods Loaded", KilnText.Plural("native.footer.loaded", 3, ("version", "0.2.0")));
        Assert.Equal("Kiln 0.2.0 - 1 Mod Loaded", KilnText.Plural("native.footer.loaded", 1, ("version", "0.2.0")));
    }

    [Fact]
    public void A_missing_key_is_the_key_and_is_reported_once()
    {
        Assert.Equal("no.such.key", KilnText.T("no.such.key"));
        Assert.True(KilnText.WasReported("no.such.key"));
        Assert.False(KilnText.Has("no.such.key"));
        Assert.True(KilnText.Has("native.menu.mods"));
    }

    [Fact]
    public void A_forced_language_reads_its_file_then_its_main_variety_then_english()
    {
        File("zh-CN.json", """{ "language": { "name": "简体中文" }, "native": { "menu": { "mods": "模组" } } }""");
        File("zh.json", """{ "native": { "fallback": { "close": "按 {key} 关闭。" } } }""");
        KilnText.Configure("zh-CN");
        Assert.Equal("zh-cn", KilnText.Language);
        Assert.Equal("模组", KilnText.T("native.menu.mods"));                                  // the file of zh-cn
        Assert.Equal("按 F1 关闭。", KilnText.T("native.fallback.close", ("key", "F1")));      // its main variety
        Assert.StartsWith("Kiln's managed host", KilnText.T("native.fallback.body"), StringComparison.Ordinal);  // English
        Assert.Equal("简体中文", KilnText.NameOf("zh-cn"));
        Assert.Equal(["en", "zh", "zh-cn"], KilnText.Languages());
    }

    [Fact]
    public void Auto_follows_the_game_language_and_switches_live()
    {
        File("zh-CN.json", """{ "native": { "menu": { "mods": "模组" } } }""");
        KilnText.Configure("auto");
        var changes = 0;
        KilnText.Changed += () => changes++;
        Assert.Equal("Mods", KilnText.T("native.menu.mods"));
        var g0 = KilnText.Generation;
        KilnText.Refresh("zh-cn");                     // the player switched the game to Chinese
        Assert.Equal("模组", KilnText.T("native.menu.mods"));
        Assert.NotEqual(g0, KilnText.Generation);
        Assert.Equal(1, changes);
        KilnText.Refresh("zh-cn");                     // nothing changed: no rebuild, no event
        Assert.Equal(1, changes);
        KilnText.Configure("en");                      // forced English while the game stays Chinese
        Assert.Equal("Mods", KilnText.T("native.menu.mods"));
        KilnText.Refresh("zh-cn");
        Assert.Equal("Mods", KilnText.T("native.menu.mods"));
        KilnText.Configure("AUTO");
        Assert.Equal("模组", KilnText.T("native.menu.mods"));
        Assert.Equal(3, changes);
    }

    [Fact]
    public void Placeholders_positional_named_formats_and_braces()
    {
        File("de.json", """
            // comments and trailing commas are fine, as in a mod's locales
            { "t": { "pos": "{1} vor {0}", "named": "{name} hat {count:N0} Mods", "brace": "{{wörtlich}} {name}", "keep": "{missing}", }, }
            """);
        KilnText.Configure("de");
        Assert.Equal("b vor a", KilnText.T("t.pos", "a", "b"));
        Assert.Equal("Ada hat 12,345 Mods", KilnText.T("t.named", ("name", "Ada"), ("count", 12345)));
        Assert.Equal("{wörtlich} x", KilnText.T("t.brace", ("name", "x")));
        Assert.Equal("{missing}", KilnText.T("t.keep", ("name", "x")));  // a placeholder without a value stays as written
    }

    [Fact]
    public void A_translation_replaces_a_plural_group_whole()
    {
        // Chinese has no singular: its .other answers 1 too, and the English .one never mixes in
        File("zh-CN.json", """{ "native": { "footer": { "loaded": { "other": "Kiln {version} - 已加载 {count} 个模组" } } } }""");
        KilnText.Configure("zh-CN");
        Assert.Equal("Kiln 1.0 - 已加载 1 个模组", KilnText.Plural("native.footer.loaded", 1, ("version", "1.0")));
        Assert.Equal("Kiln 1.0 - 已加载 5 个模组", KilnText.Plural("native.footer.loaded", 5, ("version", "1.0")));
        Assert.False(KilnText.Has("native.footer.loaded.one"));
        // French: 0 and 1 are singular
        File("fr.json", """{ "native": { "footer": { "loaded": { "one": "{count} mod", "other": "{count} mods" } } } }""");
        KilnText.Reload();
        KilnText.Configure("fr-FR");
        Assert.Equal("0 mod", KilnText.Plural("native.footer.loaded", 0));
        Assert.Equal("2 mods", KilnText.Plural("native.footer.loaded", 2));
        Assert.Equal("other", KilnText.PluralForm("ja-jp", 1));
        Assert.Equal("one", KilnText.PluralForm("en-us", 1));
        Assert.Equal("other", KilnText.PluralForm("en-us", 0));
        Assert.Equal("one", KilnText.PluralForm("pt-br", 0));
        Assert.Equal("other", KilnText.PluralForm("pt-pt", 0));
    }

    [Theory]
    // Russian (and Ukrainian, Belarusian): one 1, 21, 101 but not 11; few 2-4, 22-24 but not 12-14; many the rest
    [InlineData("ru-ru", 1L, "one")] [InlineData("ru", 21L, "one")] [InlineData("ru", 101L, "one")] [InlineData("ru", 11L, "many")]
    [InlineData("ru", 2L, "few")] [InlineData("ru", 4L, "few")] [InlineData("ru", 22L, "few")] [InlineData("ru", 12L, "many")]
    [InlineData("ru", 14L, "many")] [InlineData("ru", 0L, "many")] [InlineData("ru", 5L, "many")] [InlineData("ru", 20L, "many")]
    [InlineData("ru", 111L, "many")] [InlineData("ru", 112L, "many")] [InlineData("ru", -1L, "one")] [InlineData("uk-ua", 3L, "few")]
    [InlineData("be", 25L, "many")]
    // Polish: one only 1; few as Russian; many the rest (0, 5-21, 25-31, 12-14)
    [InlineData("pl-pl", 1L, "one")] [InlineData("pl", 21L, "many")] [InlineData("pl", 2L, "few")] [InlineData("pl", 22L, "few")]
    [InlineData("pl", 12L, "many")] [InlineData("pl", 0L, "many")] [InlineData("pl", 5L, "many")] [InlineData("pl", 102L, "few")]
    [InlineData("pl", long.MinValue, "many")]
    public void Slavic_plurals_have_few_and_many(string language, long n, string form) =>
        Assert.Equal(form, KilnText.PluralForm(language, n));

    [Fact]
    public void A_russian_plural_uses_its_few_and_many_and_falls_back_to_other()
    {
        File("ru.json", """{ "native": { "footer": { "loaded": { "one": "{count} мод", "few": "{count} мода", "many": "{count} модов", "other": "{count} мода" } } } }""");
        KilnText.Configure("ru-RU");
        Assert.Equal("1 мод", KilnText.Plural("native.footer.loaded", 1, ("version", "1.0")));
        Assert.Equal("3 мода", KilnText.Plural("native.footer.loaded", 3, ("version", "1.0")));
        Assert.Equal("5 модов", KilnText.Plural("native.footer.loaded", 5, ("version", "1.0")));
        Assert.Equal("21 мод", KilnText.Plural("native.footer.loaded", 21, ("version", "1.0")));
        // a file with only one and other: few and many fall back to its .other
        File("pl.json", """{ "native": { "footer": { "loaded": { "one": "{count} mod", "other": "{count} modów" } } } }""");
        KilnText.Reload();
        KilnText.Configure("pl-PL");
        Assert.Equal("1 mod", KilnText.Plural("native.footer.loaded", 1, ("version", "1.0")));
        Assert.Equal("2 modów", KilnText.Plural("native.footer.loaded", 2, ("version", "1.0")));
    }

    [Fact]
    public void A_broken_file_is_skipped_and_english_stays()
    {
        File("zh-CN.json", "{ not json");
        File("de.json", "[1, 2]");
        KilnText.Configure("zh-CN");
        Assert.Equal("Mods", KilnText.T("native.menu.mods"));
        KilnText.Configure("de");
        Assert.Equal("Mods", KilnText.T("native.menu.mods"));
    }

    [Fact]
    public void The_native_keys_go_to_kiln_ui_in_the_language_in_use()
    {
        File("zh-CN.json", """{ "native": { "menu": { "mods": "模组" } }, "other": { "x": "y" } }""");
        KilnText.Configure("zh-CN");
        var native = KilnText.Native();
        Assert.All(native, p => Assert.StartsWith(KilnText.NativePrefix, p.Key, StringComparison.Ordinal));
        Assert.Contains(native, p => p.Key == "native.menu.mods" && p.Value == "模组");
        Assert.Contains(native, p => p.Key == "native.fallback.body");  // English where the translation has none
        Assert.DoesNotContain(native, p => p.Key == "other.x");
    }

    [Fact]
    public void Until_the_overlay_has_the_glyphs_its_texts_are_english_and_the_games_are_not()
    {
        File("zh-CN.json", """{ "native": { "menu": { "mods": "模组" } }, "settings": { "look": { "look": "外观" } } }""");
        KilnText.Glyphs(false);                      // kiln.ui is still reading the game's Chinese font
        KilnText.Configure("zh-CN");
        Assert.True(KilnText.Gated);
        Assert.Equal("Look", KilnText.T("settings.look.look"));                          // the overlay: English, no boxes
        Assert.Contains(KilnText.Native(), p => p.Key == "native.menu.mods" && p.Value == "模组");  // the game draws these
        var changes = 0;
        KilnText.Changed += () => changes++;
        KilnText.Glyphs(true);                       // the font joined the atlas
        Assert.False(KilnText.Gated);
        Assert.Equal("外观", KilnText.T("settings.look.look"));
        Assert.Equal(1, changes);
        KilnText.Glyphs(false);                      // a Latin language never waits
        KilnText.Configure("de");
        Assert.False(KilnText.Gated);
        Assert.True(KilnText.NeedsGlyphs("ja-jp") && KilnText.NeedsGlyphs("ko") && !KilnText.NeedsGlyphs("pl-pl"));
    }

    [Fact]
    public void A_cyrillic_language_waits_for_the_glyphs_of_the_games_default_font_group()
    {
        File("ru.json", """{ "native": { "menu": { "mods": "Моды" } }, "settings": { "look": { "look": "Вид" } } }""");
        KilnText.Glyphs(false);                      // kiln.ui is still reading the game's Cyrillic font (Noto Serif)
        KilnText.Configure("ru");
        Assert.True(KilnText.Gated);
        Assert.Equal("Look", KilnText.T("settings.look.look"));                          // the overlay: English, no "????"
        Assert.Contains(KilnText.Native(), p => p.Key == "native.menu.mods" && p.Value == "Моды");  // the game draws these
        KilnText.Glyphs(true);
        Assert.False(KilnText.Gated);
        Assert.Equal("Вид", KilnText.T("settings.look.look"));
        Assert.True(KilnText.NeedsGlyphs("uk-UA") && KilnText.NeedsGlyphs("bg") && KilnText.NeedsGlyphs("sr-Cyrl") && KilnText.NeedsGlyphs("be"));
        Assert.False(KilnText.NeedsGlyphs("sr-Latn") || KilnText.NeedsGlyphs("en-us") || KilnText.NeedsGlyphs("run"));
        Assert.Equal(9, KilnText.GlyphLanguage("ru-RU"));
        Assert.Equal(34, KilnText.GlyphLanguage("uk"));
        Assert.Equal(24, KilnText.GlyphLanguage("bg-BG"));
        Assert.Equal(9, KilnText.GlyphLanguage("kk"));
    }

    [Fact]
    public void Native_texts_kiln_ui_draws_in_the_overlay_wait_for_the_glyphs_too()
    {
        File("zh-CN.json", """
            { "native": { "menu": { "mods": "模组" }, "footer": { "loaded": { "other": "Kiln {version} - 已加载 {count} 个模组" } },
                          "graphics": { "cap": "帧率上限 {fps} fps" }, "fallback": { "close": "按 {key} 关闭。" } } }
            """);
        KilnText.Glyphs(false);                      // kiln.ui is still reading the game's Chinese font, or could not
        KilnText.Configure("zh-CN");
        var gated = KilnText.Native().ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal("模组", gated["native.menu.mods"]);                                        // the game draws these
        Assert.Equal("Kiln {version} - 已加载 {count} 个模组", gated["native.footer.loaded.one"]);
        Assert.Equal(KilnText.English()["native.graphics.cap"], gated["native.graphics.cap"]);    // the overlay: English
        Assert.Equal(KilnText.English()["native.fallback.close"], gated["native.fallback.close"]);
        Assert.Equal(KilnText.English().Keys.Where(k => k.StartsWith(KilnText.NativePrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal),
                     gated.Keys.Order(StringComparer.Ordinal));
        KilnText.Glyphs(true);                       // the font joined the atlas
        var ready = KilnText.Native().ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal("帧率上限 {fps} fps", ready["native.graphics.cap"]);
        Assert.Equal("按 {key} 关闭。", ready["native.fallback.close"]);
        Assert.Equal("模组", ready["native.menu.mods"]);
    }

    // The first read of the table on another thread (the mod list's worker: ModCatalog.Read asks KilnText.Generation) saw it empty,
    // waited for the lock while this thread's Configure built the table, then made it again with the setting auto: the language
    // that was just set was gone. KeysPageClashTests.Shared_line_formats_across_shipped_locales met it one run in ten.
    [Fact]
    public void A_first_read_on_another_thread_never_undoes_a_language_set_meanwhile()
    {
        File("de.json", """{ "native": { "menu": { "mods": "Modifikationen" } } }""");
        using var stop = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested) _ = KilnText.Generation;
        })).ToArray();
        try
        {
            for (var i = 0; i < 200; i++)
            {
                KilnText.Directory = _dir;   // the table is read again: nothing in it until the next read or Configure
                KilnText.Configure("de");
                var until = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 500;  // a late reader lands within microseconds
                do
                {
                    Assert.Equal("de", KilnText.Setting);
                    Assert.Equal("de", KilnText.Language);
                } while (Stopwatch.GetTimestamp() < until);
            }
        }
        finally
        {
            stop.Cancel();
            Assert.True(Task.WaitAll(readers, TimeSpan.FromSeconds(10)));
        }
        Assert.Equal("Modifikationen", KilnText.T("native.menu.mods"));
    }

    // The setting a caller read before it waited for the lock is not the one to rebuild with: the glyph state, the game's
    // language and a reload all keep whatever Configure set meanwhile.
    [Fact]
    public void A_glyph_or_game_language_change_keeps_the_setting_in_use()
    {
        File("de.json", """{ "native": { "menu": { "mods": "Modifikationen" } } }""");
        KilnText.Configure("de");
        KilnText.Glyphs(false);
        KilnText.Glyphs(true);
        KilnText.Refresh("fr-fr");
        KilnText.Reload();
        Assert.Equal("de", KilnText.Setting);
        Assert.Equal("Modifikationen", KilnText.T("native.menu.mods"));
    }

    [Fact]
    public void Tags_are_written_the_canonical_way()
    {
        Assert.Equal("zh-CN", KilnText.Canonical("zh_cn"));
        Assert.Equal("es-419", KilnText.Canonical("ES-419"));
        Assert.Equal("zh-Hans", KilnText.Canonical("zh-hans"));
        Assert.Equal("en", KilnText.Canonical(" EN "));
    }
}
