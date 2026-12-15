// SPDX-License-Identifier: MIT
// Setting preview metadata ([PreviewImage], ConfigPreview, ConfigEntry.Preview / PreviewFor; kiln#304):
// display-only metadata on config entries and enum options, never written into the JSONC config file, its comments or
// the offline schema snapshot; invalid or unreadable attributes drop only the preview with one warning, never throwing.
#pragma warning disable KILNX033 // experimental preview metadata under test
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Xunit;

namespace Kiln.Api.Tests;

public enum PreviewBorderStyle
{
    [PreviewImage("previews/border-solid.png")]
    Solid,
    [PreviewImage(@"previews\border-dotted.png")]
    Dotted,
    None,
}

public enum PreviewBorderPlain
{
    Solid,
    Dotted,
    None,
}

public enum PreviewBadChoices
{
    [PreviewImage("previews/ok.png")]
    Ok,
    [PreviewImage("../escape.png")]
    Traversal,
    [PreviewImage("/rooted.png")]
    Rooted,
    [PreviewImage("previews/not-a-png.jpg")]
    WrongExt,
    [PreviewImage("previews/bad-sheet.png", 0, 270, 24, 12)]
    ZeroWidth,
}

public sealed class PreviewTaggedConfig
{
    [Comment("Show region names on the world map.")]
    [PreviewImage("previews/region-names.png")]
    public bool RegionNames { get; set; } = true;

    [Comment("Animate stacked map pins.")]
    [PreviewImage("previews/stacked-pins.png", 480, 270, 24, 12)]
    public bool StackedPins { get; set; } = true;

    [Comment("Choose how region borders are drawn.")]
    [PreviewImage("previews/border-default.png")]
    public PreviewBorderStyle BorderStyle { get; set; } = PreviewBorderStyle.Solid;

    public PreviewBorderStyle BorderNoFallback { get; set; } = PreviewBorderStyle.None;

    [PreviewImage("previews/named-sheet.png", FrameWidth = 320, FrameHeight = 180, FrameCount = 10, FramesPerSecond = 8.5)]
    public int PinSize { get; set; } = 16;
}

public sealed class PreviewUntaggedConfig
{
    [Comment("Show region names on the world map.")]
    public bool RegionNames { get; set; } = true;

    [Comment("Animate stacked map pins.")]
    public bool StackedPins { get; set; } = true;

    [Comment("Choose how region borders are drawn.")]
    public PreviewBorderPlain BorderStyle { get; set; } = PreviewBorderPlain.Solid;

    public PreviewBorderPlain BorderNoFallback { get; set; } = PreviewBorderPlain.None;

    public int PinSize { get; set; } = 16;
}

public sealed class PreviewBadConfig
{
    [PreviewImage("")]
    public bool Blank { get; set; } = true;

    [PreviewImage("../secret.png")]
    public bool Traversal { get; set; } = true;

    [PreviewImage("C:/abs/pic.png")]
    public bool Drive { get; set; } = true;

    [PreviewImage("previews/bad\u0007.png")]
    public bool Control { get; set; } = true;

    [PreviewImage("previews/.png")]
    public bool BareExt { get; set; } = true;

    [PreviewImage("previews/pic.webp")]
    public bool NonPng { get; set; } = true;

    [PreviewImage("previews/too-wide.png", 4097, 270, 24, 12)]
    public bool TooWide { get; set; } = true;

    [PreviewImage("previews/bad-fps.png", 480, 270, 24, double.NaN)]
    public bool NanFps { get; set; } = true;

    [PreviewImage("previews/neg-fps.png", 480, 270, 24, -4)]
    public bool NegFps { get; set; } = true;

    [PreviewImage("previews/zero-count.png", 480, 270, 0, 12)]
    public bool ZeroCount { get; set; } = true;

    [PreviewImage("previews/partial-sheet.png", FrameWidth = 480)]
    public bool PartialSheet { get; set; } = true;

    public PreviewBadChoices Choices { get; set; } = PreviewBadChoices.Ok;
}

public sealed class ConfigPreviewTagsTests : KilnTest
{
    [Fact]
    public void Preview_metadata_is_additive_experimental_and_keeps_ConfigEntry_shape()
    {
        // Shipped 11-parameter constructor and Deconstruct stay intact
        Assert.Single(typeof(ConfigEntry).GetConstructors(), c => c.GetParameters().Length == 11);
        var entry = new ConfigEntry("border", "enum", null, "Solid", "Solid", "Solid", null, null, ["Solid"], false, false);
        var (path, type, _, _, _, _, _, _, options, _, _) = entry;
        Assert.Equal(("border", "enum", 1), (path, type, options.Count));
        Assert.Null(entry.Preview);
        Assert.Empty(entry.OptionPreviews);
        Assert.Null(entry.PreviewFor("Solid"));

        foreach (var m in new MemberInfo[]
                 {
                     typeof(PreviewImageAttribute),
                     typeof(ConfigPreview),
                     typeof(ConfigEntry).GetProperty(nameof(ConfigEntry.Preview))!,
                     typeof(ConfigEntry).GetMethod(nameof(ConfigEntry.PreviewFor))!,
                 })
            Assert.Equal("KILNX033", m.GetCustomAttribute<ExperimentalAttribute>()?.DiagnosticId);

        Assert.Null(typeof(ConfigEntry).GetProperty(nameof(ConfigEntry.OptionPreviews)));
        Assert.NotNull(typeof(ConfigEntry).GetProperty(nameof(ConfigEntry.OptionPreviews), BindingFlags.Instance | BindingFlags.NonPublic));
        Assert.DoesNotContain("OptionPreviews", entry.ToString(), StringComparison.Ordinal);

        Assert.Equal(AttributeTargets.Property | AttributeTargets.Field,
            typeof(PreviewImageAttribute).GetCustomAttribute<AttributeUsageAttribute>()!.ValidOn);

        // DisplayName is never null on static, sprite-sheet, or empty-path ConfigPreview
        var s = new ConfigPreview("previews/region-names.png");
        Assert.Equal("region-names.png", s.DisplayName);
        Assert.False(s.IsSpriteSheet);
        var a = new ConfigPreview("previews/stacked-pins.png") { FrameWidth = 480, FrameHeight = 270, FrameCount = 24, FramesPerSecond = 12 };
        Assert.True(a.IsSpriteSheet);
        Assert.Contains("stacked-pins.png", a.DisplayName, StringComparison.Ordinal);
        Assert.Contains("480x270", a.DisplayName, StringComparison.Ordinal);
        Assert.NotNull(new ConfigPreview("").DisplayName);
    }

    [Fact]
    public void Static_sprite_sheet_and_partial_option_previews_reach_entries_without_warnings()
    {
        var cfg = As(NewMod("worst-map"), () => Config.Register<PreviewTaggedConfig>());
        var e = cfg.Entries.ToDictionary(x => x.Path);

        Assert.Equal(new ConfigPreview("previews/region-names.png"), e["regionNames"].Preview);
        Assert.False(e["regionNames"].Preview!.IsSpriteSheet);

        var pins = e["stackedPins"].Preview!;
        Assert.Equal("previews/stacked-pins.png", pins.Path);
        Assert.True(pins.IsSpriteSheet);
        Assert.Equal((480, 270, 24, 12.0), (pins.FrameWidth, pins.FrameHeight, pins.FrameCount, pins.FramesPerSecond));

        var named = e["pinSize"].Preview!;
        Assert.True(named.IsSpriteSheet);
        Assert.Equal((320, 180, 10, 8.5), (named.FrameWidth, named.FrameHeight, named.FrameCount, named.FramesPerSecond));

        // Partial option previews: Solid and Dotted have their own (backslashes normalized), None inherits field fallback
        var border = e["borderStyle"];
        Assert.Equal("previews/border-solid.png", border.PreviewFor("Solid")?.Path);
        Assert.Equal("previews/border-dotted.png", border.PreviewFor("dotted")?.Path);  // case-insensitive + normalized
        Assert.Equal("previews/border-default.png", border.PreviewFor("None")?.Path);
        Assert.Equal("previews/border-default.png", border.PreviewFor("Unknown")?.Path);

        // Without a field preview, untagged option resolves to null with no warning
        var noFallback = e["borderNoFallback"];
        Assert.Null(noFallback.Preview);
        Assert.Equal("previews/border-solid.png", noFallback.PreviewFor("Solid")?.Path);
        Assert.Null(noFallback.PreviewFor("None"));

        Assert.Empty(cfg.TagWarnings);
    }

    [Fact]
    public void Invalid_preview_metadata_is_dropped_and_warned_once_never_thrown()
    {
        var mod = NewMod("badpreviews");
        var cfg = As(mod, () => Config.Register<PreviewBadConfig>());
        var e = cfg.Entries.ToDictionary(x => x.Path);

        foreach (var name in new[] { "blank", "traversal", "drive", "control", "bareExt", "nonPng", "tooWide", "nanFps", "negFps", "zeroCount", "partialSheet" })
            Assert.Null(e[name].Preview);

        var choices = e["choices"];
        Assert.Equal("previews/ok.png", choices.PreviewFor("Ok")?.Path);
        Assert.Null(choices.PreviewFor("Traversal"));
        Assert.Null(choices.PreviewFor("Rooted"));
        Assert.Null(choices.PreviewFor("WrongExt"));
        Assert.Null(choices.PreviewFor("ZeroWidth"));

        Assert.Contains(cfg.TagWarnings, w => w.Contains("'traversal'", StringComparison.Ordinal));
        Assert.Contains(cfg.TagWarnings, w => w.Contains("'tooWide'", StringComparison.Ordinal));
        Assert.Contains(cfg.TagWarnings, w => w.Contains("'partialSheet'", StringComparison.Ordinal));
        Assert.Contains(cfg.TagWarnings, w => w.Contains("'choices', option Traversal", StringComparison.Ordinal));
        Assert.Contains(cfg.TagWarnings, w => w.Contains("'choices', option ZeroWidth", StringComparison.Ordinal));

        _ = cfg.Entries;
        cfg.ReportTagWarnings();
        Assert.Single(Backend.Lines, l => l.Contains("config badpreviews (badpreviews): entry 'traversal'", StringComparison.Ordinal));

        Assert.True(cfg.TrySet("choices", "Traversal", out var err), err);
        Assert.Equal(PreviewBadChoices.Traversal, cfg.Value.Choices);
    }

    [Fact]
    public void Unreadable_preview_attribute_from_later_Kiln_leaves_option_usable_without_throwing()
    {
        var module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("PreviewsOfALaterKiln"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("PreviewsOfALaterKiln");
        var builder = module.DefineEnum("LaterBorder", TypeAttributes.Public, typeof(int));
        var ctor = typeof(PreviewImageAttribute).GetConstructor([typeof(string)])!;
        builder.DefineLiteral("Solid", 0).SetCustomAttribute(ctor, Blob("previews/solid.png", "FutureProperty", "yes"));
        builder.DefineLiteral("Dotted", 1).SetCustomAttribute(new CustomAttributeBuilder(ctor, ["previews/dotted.png"]));
        var type = builder.CreateType();
        Assert.ThrowsAny<Exception>(() => type.GetField("Solid")!.GetCustomAttribute<PreviewImageAttribute>());

        var warnings = new List<string>();
        var previews = ConfigSchema.OptionPreviews(type, ["Solid", "Dotted"], "border", warnings);
        Assert.Equal(2, previews.Length);
        Assert.Null(previews[0]);
        Assert.Equal("previews/dotted.png", previews[1]?.Path);
        var line = Assert.Single(warnings);
        Assert.Contains("entry 'border', option Solid: [PreviewImage] could not be read", line, StringComparison.Ordinal);

        static byte[] Blob(string arg, string name, string value)
        {
            var b = new List<byte> { 1, 0 };
            Text(b, arg);
            b.AddRange([1, 0, 0x54, 0x0E]);
            Text(b, name);
            Text(b, value);
            return [.. b];
        }

        static void Text(List<byte> b, string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            b.Add((byte)bytes.Length);
            b.AddRange(bytes);
        }
    }

    [Fact]
    public void Previews_never_change_the_config_file_comments_values_or_schema_snapshot()
    {
        var tagged = As(NewMod("same-preview"), () => Config.Register<PreviewTaggedConfig>());
        Assert.True(tagged.TrySet("borderStyle", "Dotted", out var err), err);
        tagged.Save();
        var taggedText = File.ReadAllText(tagged.FilePath);
        var taggedSnap = tagged.SchemaSnapshot();
        taggedSnap.Remove("kiln");
        var taggedValues = tagged.ValuesJson();
        Assert.DoesNotContain("previews/", taggedText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("previews/", taggedSnap.ToJsonString(), StringComparison.OrdinalIgnoreCase);

        Config.Reset();
        File.Delete(tagged.FilePath);
        var plain = As(NewMod("same-preview"), () => Config.Register<PreviewUntaggedConfig>());
        Assert.True(plain.TrySet("borderStyle", "Dotted", out err), err);
        plain.Save();
        var plainSnap = plain.SchemaSnapshot();
        plainSnap.Remove("kiln");

        Assert.Equal(File.ReadAllText(plain.FilePath), taggedText);
        Assert.Equal(plainSnap.ToJsonString(), taggedSnap.ToJsonString());
        Assert.Equal(plain.ValuesJson(), taggedValues);
    }
}
