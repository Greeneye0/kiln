// SPDX-License-Identifier: MIT
// [ShowWhen] and [Collapsed]: what the config says about them, in the entries, the schema and the log. Display only.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Api.Tests;

public enum FountainMotion { Still, Fountain, Cascade }

public sealed class FountainSettings
{
    public FountainMotion Motion { get; set; } = FountainMotion.Still;
    [ShowWhen(nameof(Motion), FountainMotion.Fountain, "cascade", Greyed = true)] public float Height { get; set; } = 3;
    [ShowWhen(nameof(Height), 3)] public int Drops { get; set; } = 5;
    public bool OwnLook { get; set; }
    [ShowWhen(nameof(OwnLook))] public string Look { get; set; } = "";
    [ConfigKey("own-tint"), ShowWhen(nameof(Look), "tinted")] public string Tint { get; set; } = "red";
}

[Collapsed]
public sealed class ClosedSettings
{
    public bool On { get; set; } = true;
    public InnerSettings Inner { get; set; } = new();
}

public sealed class InnerSettings
{
    [ConfigKey("every")] public TimeSpan Pause { get; set; } = TimeSpan.FromMinutes(5);
    [ShowWhen(nameof(Pause), "300s")] public int Count { get; set; } = 1;
}

public sealed class ShowWhenConfig
{
    public bool Fountains { get; set; } = true;
    [ShowWhen(nameof(Fountains))] public FountainSettings First { get; set; } = new();
    [Collapsed] public FountainSettings Second { get; set; } = new();
    public ClosedSettings Closed { get; set; } = new();
}

public sealed class WrongShowWhenConfig
{
    public bool On { get; set; }
    public int Count { get; set; } = 1;
    public FountainMotion Motion { get; set; }
    public List<string> Names { get; set; } = [];
    public InnerSettings Section { get; set; } = new();
    [ShowWhen("Gone")] public int Unknown { get; set; }
    [ShowWhen(nameof(Itself))] public bool Itself { get; set; }
    [ShowWhen(nameof(Names), "a")] public int OfAList { get; set; }
    [ShowWhen(nameof(Section))] public int OfASection { get; set; }
    [ShowWhen(nameof(Count))] public int NumberAsBool { get; set; }
    [ShowWhen(nameof(On), "true")] public int BoolAsText { get; set; }
    [ShowWhen(nameof(Motion), "Splash")] public int NoSuchOption { get; set; }
    [ShowWhen(nameof(Motion), ConsoleColor.Red)] public int OtherEnum { get; set; }
    [ShowWhen(nameof(RoundB))] public bool RoundA { get; set; }
    [ShowWhen(nameof(RoundA))] public bool RoundB { get; set; }
    [ShowWhen(nameof(RoundB))] public bool OutsideTheRound { get; set; }
}

public sealed class GreyedSectionConfig
{
    public bool Fountains { get; set; }
    [ShowWhen(nameof(Fountains), Greyed = true)] public FountainSettings Garden { get; set; } = new();
}

public sealed class TaggedPlainConfig
{
    public bool On { get; set; }
    [ShowWhen(nameof(On)), Comment("How many.")] public int Unknown { get; set; }
}

public sealed class UntaggedPlainConfig
{
    public bool On { get; set; }
    [Comment("How many.")] public int Unknown { get; set; }
}

public sealed class ConfigShowWhenTests : KilnTest
{
    [Flags]
    public enum Lights { None = 0, Red = 1, Blue = 2 }

    public class BaseOptions
    {
        [ConfigKey("power"), Synced] public bool On = true;
        [ConfigIgnore] public bool Ignored { get; set; }
    }

    public sealed class Options : BaseOptions
    {
        public Lights Colours { get; set; }
        [ShowWhen(nameof(On))] public bool Child { get; set; }
        [ShowWhen(nameof(Ignored))] public bool Gone { get; set; }
        [ShowWhen(nameof(Colours), (Lights)8)] public bool Unknown { get; set; }
        [ShowWhen(nameof(Colours), Lights.Red | Lights.Blue)] public bool Unnamed { get; set; }
        [ShowWhen(nameof(Colours), 1)] public bool Number { get; set; }
        [ShowWhen(nameof(On), null!)] public bool Missing { get; set; }
        [ShowWhen(nameof(On), true, null!)] public bool Mixed { get; set; }
        [Collapsed] public bool Leaf { get; set; }
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("unnamed")]
    [InlineData("number")]
    [InlineData("gone")]
    [InlineData("missing")]
    [InlineData("mixed")]
    [InlineData("leaf")]
    public void Invalid_tags_on_world_settings_warn_once_and_never_gate_the_entry(string path)
    {
        var cfg = As(NewMod("worldshow"), () => Config.RegisterWorld<Options>());
        Assert.Single(cfg.TagWarnings, w => w.StartsWith($"entry '{path}':", StringComparison.Ordinal));
        Assert.Empty(Entry(cfg, path).ShowWhen);
        Assert.True(cfg.IsUsed(path));
    }

    [Fact]
    public void An_inherited_field_uses_its_config_key_and_follows_server_values()
    {
        var cfg = Register<Options>("syncedshow");
        Assert.Equal("power", Assert.Single(Entry(cfg, "child").ShowWhen).Path);
        Assert.True(cfg.IsUsed("child"));
        using var state = System.Text.Json.JsonDocument.Parse("""{"power":false}""");
        cfg.ApplyServerValues(state.RootElement);
        Assert.False(cfg.IsUsed("child"));
        cfg.ClearServerValues();
        Assert.True(cfg.IsUsed("child"));
    }

    [Fact]
    public void Nearby_numbers_are_distinct_and_unrelated_types_do_not_throw()
    {
        var large = new ConfigCondition("size", [1000000000d], false);
        Assert.False(large.Holds(1000000001d));
        Assert.False(large.Holds(DateTime.UnixEpoch));
        Assert.False(new ConfigCondition("size", [float.Epsilon], false).Holds(0d));
        Assert.True(new ConfigCondition("size", [1e-35f], false).Holds("1e-35"));
    }

    [Fact]
    public void A_chain_does_not_recheck_the_same_section_for_every_link()
    {
        var cfg = Register<ShowWhenConfig>("chain");
        var paths = new List<string>();
        Assert.True(cfg.IsUsed("first.drops", path =>
        {
            paths.Add(path);
            return path == "first.motion" ? FountainMotion.Fountain : cfg.Get(path);
        }));
        Assert.Equal(["fountains", "first.height", "first.motion"], paths);
    }

    private ConfigFile Register<T>(string id) where T : class, new()
    {
        var mod = NewMod(id);
        return As(mod, () => Config.Register<T>());
    }

    private static ConfigEntry Entry(ConfigFile cfg, string path) => cfg.Entries.Single(e => e.Path == path);

    [Fact]
    public void A_condition_has_the_other_settings_path_in_each_section_and_the_sections_own_comes_first()
    {
        var cfg = Register<ShowWhenConfig>("showwhen");
        Assert.Empty(cfg.TagWarnings);
        var first = Entry(cfg, "first.height").ShowWhen;
        Assert.Equal(["fountains", "first.motion"], first.Select(c => c.Path));
        Assert.Equal([true], first[0].Values);
        Assert.Equal([FountainMotion.Fountain, FountainMotion.Cascade], first[1].Values);
        Assert.True(first[1].Greyed);
        Assert.Equal(["second.motion"], Entry(cfg, "second.height").ShowWhen.Select(c => c.Path));
        Assert.False(Assert.Single(Entry(cfg, "second.look").ShowWhen).Greyed);
        Assert.Equal("second.look", Assert.Single(Entry(cfg, "second.own-tint").ShowWhen).Path);
        Assert.Equal("closed.inner.every", Assert.Single(Entry(cfg, "closed.inner.count").ShowWhen).Path);
        Assert.Empty(Entry(cfg, "fountains").ShowWhen);
    }

    [Fact]
    public void A_setting_is_used_while_its_conditions_and_those_of_the_settings_they_name_hold()
    {
        var cfg = Register<ShowWhenConfig>("showwhenused");
        Assert.True(cfg.IsUsed("fountains"));
        Assert.False(cfg.IsUsed("second.height"));
        Assert.False(cfg.IsUsed("second.drops"));  // the height is 3, but the height is not used itself
        cfg.Set("second.motion", "Cascade");
        Assert.True(cfg.IsUsed("second.height"));
        Assert.True(cfg.IsUsed("second.drops"));
        cfg.Set("second.height", 4);
        Assert.False(cfg.IsUsed("second.drops"));
        cfg.Set("first.motion", "Fountain");
        Assert.True(cfg.IsUsed("first.height"));
        cfg.Set("fountains", false);
        Assert.False(cfg.IsUsed("first.height"));
        Assert.False(cfg.IsUsed("first.motion"));  // everything in the section
        Assert.True(cfg.IsUsed("closed.inner.count"));
        Assert.True(cfg.IsUsed("first.motion", path => path == "fountains" ? true : cfg.Get(path)));  // a page's own value
        Assert.Throws<KeyNotFoundException>(() => cfg.IsUsed("gone"));
        // left out wins over greyed out, and the first one that does not hold is the one to name
        Assert.True(cfg.UnmetCondition("first.look", cfg.Get)!.Value.Hidden);
        Assert.Equal("fountains", cfg.UnmetCondition("first.height", cfg.Get)!.Value.Needs.Path);
        Assert.Null(cfg.UnmetCondition("closed.on", cfg.Get));
    }

    [Fact]
    public void A_greyed_section_does_not_hide_a_row_whose_own_condition_holds()
    {
        var cfg = Register<GreyedSectionConfig>("greyedshow");
        // the section is greyed out; drops hides by itself, and only while the height is not used
        cfg.Set("garden.motion", "Fountain");
        Assert.Equal(("fountains", false), Unmet("garden.motion"));
        Assert.Equal(("fountains", false), Unmet("garden.drops"));
        cfg.Set("garden.height", 4);
        Assert.Equal(("fountains", true), Unmet("garden.drops"));

        (string, bool) Unmet(string path)
        {
            var u = cfg.UnmetCondition(path, cfg.Get)!.Value;
            return (u.Needs.Path, u.Hidden);
        }
    }

    [Theory]
    [InlineData("Fountain", true)]
    [InlineData("fountain", true)]
    [InlineData("Still", false)]
    [InlineData("1", false)]
    [InlineData("Still, Fountain", false)]
    [InlineData(1, false)]
    [InlineData(null, false)]
    public void An_enum_value_is_met_by_its_name(object? value, bool holds) =>
        Assert.Equal(holds, new ConfigCondition("a", [FountainMotion.Fountain], false).Holds(value));

    [Fact]
    public void Values_are_compared_as_the_type_they_are()
    {
        static bool Holds(object need, object? value) => new ConfigCondition("a", [need], false).Holds(value);
        Assert.True(Holds(0.1f, 0.1));
        Assert.True(Holds(0.1f, 0.1f));
        Assert.True(Holds(0.1, "0.1"));
        Assert.False(Holds(0.1f, 0.11));
        Assert.True(Holds(3, 3.0));
        Assert.True(Holds(3, 3L));
        Assert.True(Holds(3, "3"));
        Assert.False(Holds(3, "three"));
        Assert.False(Holds(1, true));
        Assert.False(Holds(true, 1));
        Assert.False(Holds(true, "true"));
        Assert.True(Holds("Red", "Red"));
        Assert.False(Holds("Red", "red"));
        Assert.True(Holds(TimeSpan.FromMinutes(5), "300s"));
        Assert.False(Holds(TimeSpan.FromMinutes(5), "soon"));
        Assert.False(Holds(3, double.NaN));
    }

    [Fact]
    public void A_wrong_tag_is_one_warning_and_the_setting_stays_as_it_was()
    {
        var cfg = Register<WrongShowWhenConfig>("showwhenwrong");
        foreach (var path in new[] { "unknown", "itself", "ofAList", "ofASection", "numberAsBool", "boolAsText", "noSuchOption", "otherEnum" })
        {
            Assert.Single(cfg.TagWarnings, w => w.StartsWith($"entry '{path}': [ShowWhen(", StringComparison.Ordinal));
            Assert.Empty(Entry(cfg, path).ShowWhen);
            Assert.True(cfg.IsUsed(path));
        }
        Assert.Single(cfg.TagWarnings, w => w.Contains("'roundA', 'roundB'", StringComparison.Ordinal) && w.Contains("circle", StringComparison.Ordinal));
        Assert.Empty(Entry(cfg, "roundA").ShowWhen);
        Assert.Empty(Entry(cfg, "roundB").ShowWhen);
        Assert.Equal("roundB", Assert.Single(Entry(cfg, "outsideTheRound").ShowWhen).Path);  // only the circle's own go
        Assert.Equal(9, cfg.TagWarnings.Count);
        cfg.Set("unknown", 7);
        Assert.Equal(7, cfg.Get("unknown"));
    }

    [Fact]
    public void The_file_is_the_same_with_and_without_the_tag()
    {
        var with = File.ReadAllText(Register<TaggedPlainConfig>("showwhenfile").FilePath);
        var without = File.ReadAllText(Register<UntaggedPlainConfig>("showwhenfilf").FilePath);
        Assert.Equal(without.Replace("showwhenfilf", "showwhenfile", StringComparison.Ordinal).Replace(nameof(UntaggedPlainConfig), nameof(TaggedPlainConfig), StringComparison.Ordinal), with);
    }

    [Fact]
    public void A_setting_that_is_not_used_can_still_be_set()
    {
        var cfg = Register<ShowWhenConfig>("showwhenset");
        cfg.Set("second.height", 9);
        Assert.Equal(9f, cfg.Get("second.height"));
    }

    [Fact]
    public void The_schema_carries_both_only_where_they_are_set_with_values_as_in_the_file()
    {
        var cfg = Register<ShowWhenConfig>("showwhenschema");
        foreach (var schema in new[] { cfg.Schema(), JsonNode.Parse(File.ReadAllText(cfg.SnapshotPath))!.AsObject() })
        {
            var entries = schema["entries"]!.AsArray().ToDictionary(e => (string)e!["path"]!, e => e!.AsObject());
            var sections = schema["sections"]!.AsArray().ToDictionary(e => (string)e!["path"]!, e => e!.AsObject());
            Assert.Equal("""{"path":"first.motion","values":["Fountain","Cascade"],"greyed":true}""", entries["first.height"]["showWhen"]!.ToJsonString());
            Assert.Equal("""{"path":"second.ownLook","values":[true]}""", entries["second.look"]["showWhen"]!.ToJsonString());
            Assert.Equal("""{"path":"closed.inner.every","values":["5m"]}""", entries["closed.inner.count"]["showWhen"]!.ToJsonString());
            Assert.False(entries["first.motion"].ContainsKey("showWhen"));  // the section's is on the section
            Assert.Equal("""{"path":"fountains","values":[true]}""", sections["first"]["showWhen"]!.ToJsonString());
            Assert.False(sections["second"].ContainsKey("showWhen"));
            Assert.False(sections["first"].ContainsKey("collapsed"));
            Assert.True((bool)sections["second"]["collapsed"]!);
            Assert.True((bool)sections["closed"]["collapsed"]!);
            Assert.True((bool)sections["closed.inner"]["collapsed"]!);  // the sections inside a closed one too
        }
        Assert.True(cfg.StartsClosed("closed.inner"));
        Assert.False(cfg.StartsClosed("first"));
    }
}
