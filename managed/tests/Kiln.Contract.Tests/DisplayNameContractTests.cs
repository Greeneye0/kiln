// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>Display names (since 0.2.0-dev.31.35, docs/kiln/modding/display-names.md) keep binary and source compatibility:
/// the eight <c>DisplayName</c> members that were released keep their declared type (a <c>string?</c> one is now
/// <c>[NotNull]</c>: never null when read, still taking null when set), code written against them still compiles without
/// warnings, code written for 0.2.0-dev.31.35 reads them as <c>string</c> without one, and every name member has its
/// <see cref="DisplayNameSource"/> beside it.</summary>
public sealed class DisplayNameContractTests
{
    private const string WrittenFor3134 = """
        using System;
        using System.Collections.Generic;
        using Kiln;

        static class WrittenFor3134
        {
            static string Shapes(ItemInfo item, CreatureTemplate creature, TemplateInfo template, GemInfo gem, StationInfo station,
                ClientStationInfo client, StationRecipe recipe, SelectedEntity selected, Dictionary<uint, string> names)
            {
                // the catalog's name or nothing: a mod's own names take over (Busy Hands, Kiln Auto Loot, the gem catalog)
                if (item.DisplayName is { Length: > 0 } d) names[item.Id.Value] = d;
                string? maybe = item.DisplayName;
                var shown = item.DisplayName ?? item.Name;
                string label = item.Label;
                if (creature.DisplayName.Length > 0) shown = creature.DisplayName;
                if (template.DisplayName.Length == 0) shown = template.Name;
                shown = gem.DisplayName ?? station.DisplayName ?? client.DisplayName ?? recipe.DisplayName ?? selected.DisplayName ?? shown;
                var copy = item with { DisplayName = null };
                var (id, name, display, _, _, _, _, _, _, _, _, _) = item;
                return shown + label + maybe + copy + id + name + display;
            }
        }

        static class WrittenFor3135
        {
            static string Shapes(ItemInfo item, CreatureTemplate creature, TemplateInfo template, GemInfo gem, StationInfo station,
                ClientStationInfo client, StationRecipe recipe, SelectedEntity selected, Dictionary<uint, string> names)
            {
                // never null: read as a string, no warning; DisplayNameSource says whether a source named it
                string a = item.DisplayName, b = gem.DisplayName, c = station.DisplayName, d = client.DisplayName;
                string e = recipe.DisplayName, f = selected.DisplayName, g = creature.DisplayName, h = template.DisplayName;
                var shown = item.DisplayNameSource != DisplayNameSource.Derived ? item.DisplayName : names.GetValueOrDefault(item.Id.Value, item.DisplayName);
                var known = creature.DisplayNameSource == DisplayNameSource.Catalog && template.DisplayNameSource == DisplayNameSource.Catalog &&
                            gem.DisplayNameSource != DisplayNameSource.Derived && station.DisplayNameSource != DisplayNameSource.Derived &&
                            client.DisplayNameSource != DisplayNameSource.Derived && recipe.DisplayNameSource != DisplayNameSource.Derived &&
                            selected.DisplayNameSource != DisplayNameSource.Derived;
                return a.Length + b + c + d + e + f + g + h + shown + known;
            }
        }
        """;

    private static readonly Lazy<MetadataReference[]> References = new(() =>
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => p.Length > 0 && File.Exists(p)).Select(p => MetadataReference.CreateFromFile(p))]);

    [Fact]
    public void Code_written_against_the_old_display_names_and_for_the_new_ones_compiles_without_warnings()
    {
        var compilation = CSharpCompilation.Create("WrittenFor3134",
            [CSharpSyntaxTree.ParseText(WrittenFor3134, new CSharpParseOptions(LanguageVersion.Latest))], References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var problems = compilation.GetDiagnostics().Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.ToString()).ToList();
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    private static System.Reflection.NullabilityInfo Info(Type type, string property)
    {
        var p = type.GetProperty(property, BindingFlags.Public | BindingFlags.Instance) ?? throw new MissingMemberException(type.Name, property);
        Assert.Equal(typeof(string), p.PropertyType);
        return new NullabilityInfoContext().Create(p);
    }

    private static NullabilityState Read(Type type, string property) => Info(type, property).ReadState;

    [Theory]
    [InlineData(typeof(ItemInfo), true)]
    [InlineData(typeof(GemInfo), true)]
    [InlineData(typeof(StationInfo), true)]
    [InlineData(typeof(ClientStationInfo), false)]
    [InlineData(typeof(StationRecipe), true)]
    [InlineData(typeof(SelectedEntity), true)]
    public void A_released_nullable_DisplayName_keeps_its_type_and_is_never_null_when_read(Type type, bool settable)
    {
        var p = type.GetProperty("DisplayName")!;
        Assert.Equal(NullabilityState.NotNull, Read(type, "DisplayName"));        // [NotNull]: callers read a string
        // the compiler puts the property's [NotNull] where the getter answers (its return value)
        Assert.True(p.IsDefined(typeof(System.Diagnostics.CodeAnalysis.NotNullAttribute)) ||
                    p.GetMethod!.ReturnParameter.IsDefined(typeof(System.Diagnostics.CodeAnalysis.NotNullAttribute)), type.Name);
        // the declared type is still string? (the record's constructor and init take null: the catalog has no name)
        Assert.Equal(settable ? NullabilityState.Nullable : NullabilityState.Unknown, Info(type, "DisplayName").WriteState);
        Assert.Equal(typeof(DisplayNameSource), type.GetProperty("DisplayNameSource")!.PropertyType);
        Assert.Null(type.GetProperty("LabelSource"));                              // one name: DisplayName
    }

    [Theory]
    [InlineData(typeof(CreatureTemplate))]
    [InlineData(typeof(TemplateInfo))]
    public void A_released_empty_when_unknown_DisplayName_keeps_its_type_and_its_source_says_when_it_is_made(Type type)
    {
        Assert.Equal(NullabilityState.NotNull, Read(type, "DisplayName"));
        Assert.Equal(typeof(DisplayNameSource), type.GetProperty("DisplayNameSource")!.PropertyType);
        Assert.Null(type.GetProperty("Label"));
    }

    [Fact]
    public void ItemInfo_keeps_Label_as_the_same_name()
    {
        Assert.Equal(NullabilityState.NotNull, Read(typeof(ItemInfo), "Label"));
        Assert.Null(typeof(ItemInfo).GetProperty("LabelSource"));
    }

    [Theory]
    [InlineData(typeof(InventorySlot))]
    [InlineData(typeof(PlayerItem))]
    [InlineData(typeof(StationStack))]
    [InlineData(typeof(CreatureInfo))]
    [InlineData(typeof(EntityInfo))]
    [InlineData(typeof(TrackedEntity))]
    [InlineData(typeof(EntityBuff))]
    [InlineData(typeof(PlayerBuff))]
    [InlineData(typeof(SkillNode))]
    [InlineData(typeof(UnlockedSkillNode))]
    [InlineData(typeof(ClientSkillNode))]
    [InlineData(typeof(GameNodeInfo))]
    [InlineData(typeof(KnowledgeNpc))]
    [InlineData(typeof(QuestEntry))]
    [InlineData(typeof(JournalQuest))]
    [InlineData(typeof(Spire))]
    [InlineData(typeof(FlameShrine))]
    [InlineData(typeof(Boss))]
    [InlineData(typeof(Survivor))]
    [InlineData(typeof(SurvivorInfo))]
    [InlineData(typeof(ContentEntry))]
    [InlineData(typeof(GameDataEntry))]
    [InlineData(typeof(VoxelMaterial))]
    [InlineData(typeof(PlacedProp))]
    [InlineData(typeof(SchematicProp))]
    [InlineData(typeof(CarriedItemStatus))]
    [InlineData(typeof(CarriedCandidate))]
    [InlineData(typeof(CarriedItemsImportingEvent))]
    [InlineData(typeof(CarriedItemsImportedEvent))]
    public void A_new_DisplayName_is_a_non_null_string_with_its_source(Type type)
    {
        Assert.Equal(NullabilityState.NotNull, Read(type, "DisplayName"));
        Assert.Equal(typeof(DisplayNameSource), type.GetProperty("DisplayNameSource")!.PropertyType);
    }
}

public sealed unsafe class RecipeDisplayNameTests : FakeTableTest
{
    private static uint _output;
    private static int _reads;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Stacks(uint kind, uint id, uint which, ContentNative.Stack* stacks, uint cap, uint* count)
    {
        _reads++;
        *count = 1;
        stacks[0].Item = _output;
        return ContentNative.Ok;
    }

    [Fact]
    public void Recipe_names_use_current_outputs_and_workers_can_read_a_modified_handle()
    {
        const uint logs = 722268629, copper = 731732847;
        var table = Alloc<ContentNative.Table>();
        table->Stacks = &Stacks;
        Swap(typeof(Content), "_table", Box(table));
        GameNames.UseForTests(GameNameLayout.Measured, new(), new(), new() { [7] = (0, logs) }, "en-us", null);
        try
        {
            _output = copper;
            _reads = 0;
            var native = new ContentNative.Entry { Id = 7, Flags = 1 };
            var recipe = new ContentEntry(Content.Recipes, in native);
            Backend.TickThread = false;
            var reads = _reads;
            Assert.Equal("Copper Ore", recipe.DisplayName);
            Assert.Equal(DisplayNameSource.Catalog, recipe.DisplayNameSource);
            Assert.Equal(reads, _reads);

            Backend.TickThread = true;
            _output = logs;
            Assert.Equal("Wood Logs", recipe.DisplayName);
            _output = copper;
            Assert.Equal("Copper Ore", recipe.DisplayName);
        }
        finally { GameNames.ResetForTests(); }
    }
}
