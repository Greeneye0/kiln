// SPDX-License-Identifier: MIT
// Mod API 0.2.35 (lane C6 of the in-game UI rebuild): [Swatch] and [ItemIcon] on enum options and [Range(..., Unit = "m")] reach
// ConfigEntry as display metadata only: a bad tag is dropped with one warning (never thrown into the mod's load), and the
// config file, its comments and the schema snapshot are the same as without the tags.
#pragma warning disable KILNX033 // the display tags under test
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Xunit;

namespace Kiln.Api.Tests;

public enum TagColour { [Swatch("#f5c558")] Gold, [Swatch("#93CDDB")] Frost, [Swatch(" #BE9CDB ")] Heather }
public enum TagBadColour { [Swatch("#F5C558")] Gold, [Swatch("gold")] Frost, [Swatch("#12345")] Heather }
public enum TagPartColour { [Swatch("#F5C558")] Gold, Frost, Heather }
public enum TagOffering { [ItemIcon("Material_T1_Flame_Essence_Spark")] Spark, [ItemIcon(" 0xf4f57bb1 ")] Resin }
public enum TagBadOffering { [ItemIcon("Material_T1_Flame_Essence_Spark")] Spark, [ItemIcon("  ")] Resin }
public enum TagPlain { Gold, Frost, Heather }
public enum TagPlainOffering { Spark, Resin }

public sealed class TaggedConfig
{
    [Comment("The marker's colour.")] public TagColour Colour { get; set; } = TagColour.Gold;
    public TagOffering Offering { get; set; } = TagOffering.Spark;
    [Range(40, 240, 10, Unit = " m ")] public int Radius { get; set; } = 160;
    [Range(0, 1, Unit = "%")] public double Share { get; set; } = 0.5;
    public List<TagColour> Colours { get; set; } = [TagColour.Frost];
}

// the same entries without a tag: the file and the snapshot must be the same
public sealed class UntaggedConfig
{
    [Comment("The marker's colour.")] public TagPlain Colour { get; set; } = TagPlain.Gold;
    public TagPlainOffering Offering { get; set; } = TagPlainOffering.Spark;
    [Range(40, 240, 10)] public int Radius { get; set; } = 160;
    [Range(0, 1)] public double Share { get; set; } = 0.5;
    public List<TagPlain> Colours { get; set; } = [TagPlain.Frost];
}

public sealed class BadTagsConfig
{
    public TagBadColour Colour { get; set; } = TagBadColour.Gold;
    public TagPartColour Part { get; set; } = TagPartColour.Gold;
    public TagBadOffering Offering { get; set; } = TagBadOffering.Spark;
    [Range(0, 10, Unit = "furlongs per fortnight")] public int Long { get; set; } = 1;
    [Range(0, 10, Unit = "m\u0007s")] public int Control { get; set; } = 1;
    [Range(0, 10, Unit = "   ")] public int Blank { get; set; } = 1;
    [Range(1, 60, Unit = "s")] public TimeSpan Wait { get; set; } = TimeSpan.FromSeconds(5);
}

public sealed class ItemSection { public string Name { get; set; } = ""; }

public sealed class ItemsConfig
{
    [Comment("Never picked up."), ItemPicker] public List<string> Skip { get; set; } = ["Material_T1_Resin"];
    [ItemPicker("Materials", " consumables ", " ")] public uint Bait { get; set; }
    [ItemPicker] public string Offering { get; set; } = "";
    [ItemPicker] public uint[] Ids { get; set; } = [1, 2];
    [ItemPicker] public string[] Texts { get; set; } = [];
    [ItemPicker] public IReadOnlyList<uint> ReadOnlyIds { get; set; } = [];
    [ItemPicker] public bool Flag { get; set; }
    [ItemPicker] public List<int> Numbers { get; set; } = [];
    [ItemPicker, Range(0, 10)] public uint Ranged { get; set; }
    [ItemPicker, Range(0, 10)] public List<uint> RangedList { get; set; } = [];
    [ItemPicker] public ItemSection Section { get; set; } = new();
}

// the same entries without a tag
public sealed class PlainItemsConfig
{
    [Comment("Never picked up.")] public List<string> Skip { get; set; } = ["Material_T1_Resin"];
    public uint Bait { get; set; }
    public string Offering { get; set; } = "";
    public uint[] Ids { get; set; } = [1, 2];
    public string[] Texts { get; set; } = [];
    public IReadOnlyList<uint> ReadOnlyIds { get; set; } = [];
    public bool Flag { get; set; }
    public List<int> Numbers { get; set; } = [];
    [Range(0, 10)] public uint Ranged { get; set; }
    [Range(0, 10)] public List<uint> RangedList { get; set; } = [];
    public ItemSection Section { get; set; } = new();
}

public sealed class ConfigDisplayTagsTests : KilnTest
{
    [Fact]
    public void An_item_picker_reaches_the_entries_that_can_hold_items()
    {
        var cfg = As(NewMod("items"), () => Config.Register<ItemsConfig>());
        var e = cfg.Entries.ToDictionary(x => x.Path);
        Assert.Equal([], e["skip"].ItemCategories!);  // every item
        Assert.False(e["skip"].ItemIds);
        Assert.Equal(["Materials", "consumables"], e["bait"].ItemCategories);  // as written, trimmed; Kiln.Ui knows the names
        Assert.True(e["bait"].ItemIds);
        Assert.NotNull(e["offering"].ItemCategories);
        Assert.NotNull(e["ids"].ItemCategories);
        Assert.True(e["ids"].ItemIds);
        Assert.NotNull(e["texts"].ItemCategories);
        Assert.False(e["texts"].ItemIds);
        Assert.NotNull(e["readOnlyIds"].ItemCategories);
        Assert.True(e["readOnlyIds"].ItemIds);
        // on anything else (including a ranged list or a section) it is dropped with one warning each, never thrown
        foreach (var path in new[] { "flag", "numbers", "ranged", "rangedList", "section" })
        {
            if (e.TryGetValue(path, out var entry)) Assert.Null(entry.ItemCategories);
            Assert.Single(cfg.TagWarnings, w => w.Contains($"'{path}'", StringComparison.Ordinal) && w.Contains("[ItemPicker]", StringComparison.Ordinal));
        }
        Assert.Equal(5, cfg.TagWarnings.Count);
        // Kiln's own (its settings form), as the option tags
        Assert.Null(typeof(ConfigEntry).GetProperty("ItemCategories"));
        Assert.DoesNotContain("ItemCategories", e["skip"].ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ItemPickerAttribute_copies_its_categories_array()
    {
        string[] input = ["Materials"];
        var attr = new ItemPickerAttribute(input);
        input[0] = "Weapons";
        Assert.Equal(["Materials"], attr.Categories);
        Assert.Empty(new ItemPickerAttribute(null!).Categories);
    }

    [Fact]
    public void An_item_picker_changes_nothing_in_the_file_or_the_snapshot()
    {
        var tagged = As(NewMod("sameitems"), () => Config.Register<ItemsConfig>());
        Assert.True(tagged.TrySet("skip", "[\"Material_T1_Resin\", \"0x5b9329b8\"]", out var error), error);
        tagged.Save();
        var text = File.ReadAllText(tagged.FilePath);
        var snapshot = tagged.SchemaSnapshot();
        snapshot.Remove("kiln");
        Config.Reset();
        File.Delete(tagged.FilePath);
        var plain = As(NewMod("sameitems"), () => Config.Register<PlainItemsConfig>());
        Assert.True(plain.TrySet("skip", "[\"Material_T1_Resin\", \"0x5b9329b8\"]", out error), error);
        plain.Save();
        var plainSnapshot = plain.SchemaSnapshot();
        plainSnapshot.Remove("kiln");
        Assert.Equal(File.ReadAllText(plain.FilePath), text);
        Assert.Equal(plainSnapshot.ToJsonString(), snapshot.ToJsonString());
    }

    [Fact]
    public void The_tags_are_additive_and_experimental()
    {
        // the shipped record shape stays: 11 positional parameters, the new members are init-only with empty defaults
        Assert.Single(typeof(ConfigEntry).GetConstructors(), c => c.GetParameters().Length == 11);
        var entry = new ConfigEntry("value", "enum", null, "A", "A", "A", null, null, ["A"], false, false);
        Assert.Null(entry.Unit);
        Assert.Empty(entry.OptionColors);
        Assert.Empty(entry.OptionItems);
        Assert.Null(new RangeAttribute(0, 1).Unit);
        foreach (var m in new MemberInfo[]
                 {
                     typeof(SwatchAttribute), typeof(ItemIconAttribute), typeof(RangeAttribute).GetProperty(nameof(RangeAttribute.Unit))!,
                     typeof(ConfigEntry).GetProperty(nameof(ConfigEntry.Unit))!,
                 })
            Assert.Equal("KILNX033", m.GetCustomAttribute<ExperimentalAttribute>()?.DiagnosticId);
        // the option tags on an entry are Kiln's own (its settings form), not public API: no parallel lists kept for good
        foreach (var name in new[] { nameof(ConfigEntry.OptionColors), nameof(ConfigEntry.OptionItems) })
        {
            Assert.Null(typeof(ConfigEntry).GetProperty(name));
            Assert.NotNull(typeof(ConfigEntry).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic));
        }
        // and they leave a record's text as 0.2.34 wrote it
        Assert.DoesNotContain("OptionColors", entry.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("OptionItems", entry.ToString(), StringComparison.Ordinal);
        Assert.Equal(AttributeTargets.Field, typeof(SwatchAttribute).GetCustomAttribute<AttributeUsageAttribute>()!.ValidOn);
        Assert.Equal(AttributeTargets.Field, typeof(ItemIconAttribute).GetCustomAttribute<AttributeUsageAttribute>()!.ValidOn);
    }

    [Fact]
    public void Swatches_items_and_units_reach_the_entries()
    {
        var cfg = As(NewMod("tags"), () => Config.Register<TaggedConfig>());
        var e = cfg.Entries.ToDictionary(x => x.Path);
        Assert.Equal(["Gold", "Frost", "Heather"], e["colour"].Options);
        Assert.Equal(["#F5C558", "#93CDDB", "#BE9CDB"], e["colour"].OptionColors);
        Assert.Empty(e["colour"].OptionItems);
        Assert.Equal(["Material_T1_Flame_Essence_Spark", "0xf4f57bb1"], e["offering"].OptionItems);
        Assert.Empty(e["offering"].OptionColors);
        Assert.Equal("m", e["radius"].Unit);
        Assert.Equal("%", e["share"].Unit);
        Assert.Null(e["colour"].Unit);
        Assert.Equal(["#F5C558", "#93CDDB", "#BE9CDB"], e["colours"].OptionColors);  // a list of enums: the same tags
        Assert.Empty(cfg.TagWarnings);
        Assert.DoesNotContain(Backend.Lines, l => l.Contains("[Swatch]", StringComparison.Ordinal));
    }

    [Fact]
    public void A_bad_tag_is_dropped_and_logged_once_never_thrown()
    {
        var mod = NewMod("badtags");
        var cfg = As(mod, () => Config.Register<BadTagsConfig>());
        var e = cfg.Entries.ToDictionary(x => x.Path);
        Assert.Equal(["#F5C558", null, null], e["colour"].OptionColors);
        Assert.Equal(["#F5C558", null, null], e["part"].OptionColors);
        Assert.Equal(["Material_T1_Flame_Essence_Spark", null], e["offering"].OptionItems);
        Assert.Null(e["long"].Unit);
        Assert.Null(e["control"].Unit);
        Assert.Null(e["blank"].Unit);
        Assert.Null(e["wait"].Unit);  // a duration has a text field, no unit
        var warnings = cfg.TagWarnings;
        Assert.Contains(warnings, w => w.Contains("'colour', option Frost", StringComparison.Ordinal) && w.Contains("\"gold\"", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("'colour', option Heather", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("'part': options Frost, Heather have no [Swatch]", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("'offering', option Resin", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("'long'", StringComparison.Ordinal) && w.Contains("unit", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("'control'", StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, w => w.Contains("'blank'", StringComparison.Ordinal));  // blank: no unit, nothing to say
        // logged in the mod's log, naming the config, the mod and the entry; once, however often the entries are read
        _ = cfg.Entries;
        cfg.ReportTagWarnings();
        Assert.Single(Backend.Lines, l => l.Contains("config badtags (badtags): entry 'colour', option Frost", StringComparison.Ordinal));
        // the values still work: an enum is saved by name, a bad tag changes nothing about it
        Assert.True(cfg.TrySet("colour", "Heather", out var error), error);
        Assert.Equal(TagBadColour.Heather, cfg.Value.Colour);
    }

    [Fact]
    public void An_option_tag_this_Kiln_cannot_read_leaves_the_option_untagged_never_thrown()
    {
        // a mod built against a later Kiln: its [Swatch] sets a property this Kiln's attribute does not have, so reading the
        // option's attributes throws; Kiln before 0.2.35 never read them, so such an enum must still register
        var module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("TagsOfALaterKiln"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("TagsOfALaterKiln");
        var builder = module.DefineEnum("LaterColour", TypeAttributes.Public, typeof(int));
        var swatch = typeof(SwatchAttribute).GetConstructor([typeof(string)])!;
        builder.DefineLiteral("Gold", 0).SetCustomAttribute(swatch, Blob("#F5C558", "Label", "Gold leaf"));
        builder.DefineLiteral("Frost", 1).SetCustomAttribute(new CustomAttributeBuilder(swatch, ["#93CDDB"]));
        var type = builder.CreateType();
        Assert.ThrowsAny<Exception>(() => type.GetField("Gold")!.GetCustomAttribute<SwatchAttribute>());

        var warnings = new List<string>();
        var (colors, items) = ConfigSchema.OptionTags(type, ["Gold", "Frost"], "colour", warnings);
        Assert.Equal(2, colors.Length);
        Assert.Null(colors[0]);  // Gold untagged: a list, not swatches
        Assert.Equal("#93CDDB", colors[1]);
        Assert.Empty(items);
        var line = Assert.Single(warnings);
        Assert.Contains("entry 'colour', option Gold: its tags could not be read", line, StringComparison.Ordinal);

        // the custom attribute blob of SwatchAttribute(arg) { name = value }: prolog, the argument, one named property
        static byte[] Blob(string arg, string name, string value)
        {
            var b = new List<byte> { 1, 0 };
            Text(b, arg);
            b.AddRange([1, 0, 0x54, 0x0E]);  // one named argument: a property of type string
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
    public void The_file_and_the_snapshot_are_the_same_as_without_the_tags()
    {
        var tagged = As(NewMod("same"), () => Config.Register<TaggedConfig>());
        Assert.True(tagged.TrySet("colour", "Frost", out var error), error);
        tagged.Save();
        var taggedText = File.ReadAllText(tagged.FilePath);
        var taggedSnapshot = tagged.SchemaSnapshot();
        taggedSnapshot.Remove("kiln");
        Assert.Contains("\"colour\": \"Frost\"", taggedText, StringComparison.Ordinal);  // saved by name
        Assert.DoesNotContain("#F5C558", taggedText, StringComparison.OrdinalIgnoreCase);

        Config.Reset();
        File.Delete(tagged.FilePath);
        var plain = As(NewMod("same"), () => Config.Register<UntaggedConfig>());
        Assert.True(plain.TrySet("colour", "Frost", out error), error);
        plain.Save();
        var plainSnapshot = plain.SchemaSnapshot();
        plainSnapshot.Remove("kiln");
        Assert.Equal(File.ReadAllText(plain.FilePath), taggedText);
        Assert.Equal(plainSnapshot.ToJsonString(), taggedSnapshot.ToJsonString());

        // a round trip through the file keeps the name
        Config.Reset();
        var again = As(NewMod("same"), () => Config.Register<TaggedConfig>());
        Assert.Equal(TagColour.Frost, again.Value.Colour);
        Assert.Equal(taggedText, File.ReadAllText(again.FilePath));
    }
}
