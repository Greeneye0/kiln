// SPDX-License-Identifier: MIT
// Pins Kiln.Visuals managed ABI structs and constants to native/core/abi/services/kiln_visuals.h (and the internal
// kiln_creature_model.h).
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Kiln;
using Xunit;

namespace VisualsTests;

public sealed unsafe class VisualsAbiTests
{
    private static string HeaderText(string name = "kiln_visuals.h")
    {
        var repo = typeof(VisualsAbiTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "KilnRepository").Value!;
        var path = Path.Combine(repo, "native", "core", "abi", "services", name);
        Assert.True(File.Exists(path), $"missing header {path}");
        return File.ReadAllText(path);
    }

    [Fact]
    public void Struct_sizes_match_c_abi_header_v2()
    {
        var header = HeaderText();
        Assert.Contains("sizeof(KilnVisualOverride) == 32", header);
        Assert.Contains("sizeof(KilnVisualsStatus) == 148", header);
        Assert.Contains("sizeof(KilnVisualColors) == 16", header);
        Assert.Contains("offsetof(KilnVisualsApi, status) == 56", header);
        Assert.Contains("offsetof(KilnVisualsApi, set_ex) == 64", header);
        Assert.Contains("offsetof(KilnVisualsApi, body_shapes) == 128", header);  // after the portable model bounds tail
        Assert.Contains("sizeof(KilnVisualsApi) == 184", header);  // the parts in mods' places tail
        Assert.Contains("offsetof(KilnVisualsApi, placed_part_defs) == 160", header);
        Assert.Contains("offsetof(KilnVisualsApi, placed_parts) == 168", header);
        Assert.Contains("offsetof(KilnVisualsApi, placed_part_state) == 176", header);
        Assert.Contains("offsetof(KilnVisualsApi, creature_models) == 136", header);
        Assert.Contains("offsetof(KilnVisualsApi, creature_model_state) == 144", header);
        Assert.Contains("offsetof(KilnVisualsApi, model_guid) == 152", header);
        Assert.Contains("sizeof(KilnVisualsCreatureModel) == 36", header);
        Assert.Contains("sizeof(KilnVisualsCreatureModelState) == 48", header);
        Assert.Equal(160, sizeof(VisualsNative.TableCreatures));
        Assert.Equal(184, sizeof(VisualsNative.TablePlaced));
        Assert.Equal(160, (int)Marshal.OffsetOf<VisualsNative.TablePlaced>(nameof(VisualsNative.TablePlaced.PlacedPartDefs)));
        Assert.Equal(176, (int)Marshal.OffsetOf<VisualsNative.TablePlaced>(nameof(VisualsNative.TablePlaced.PlacedPartState)));
        Assert.Equal(136, (int)Marshal.OffsetOf<VisualsNative.TableCreatures>(nameof(VisualsNative.TableCreatures.CreatureModels)));
        Assert.Equal(152, (int)Marshal.OffsetOf<VisualsNative.TableCreatures>(nameof(VisualsNative.TableCreatures.ModelGuid)));
        Assert.Equal(36, sizeof(VisualsNative.CreatureModelRowData));
        Assert.Equal(48, sizeof(VisualsNative.CreatureModelStateData));
        Assert.Equal(4, (int)Marshal.OffsetOf<VisualsNative.CreatureModelRowData>(nameof(VisualsNative.CreatureModelRowData.Template)));
        Assert.Equal(20, (int)Marshal.OffsetOf<VisualsNative.CreatureModelRowData>(nameof(VisualsNative.CreatureModelRowData.Model)));
        Assert.Equal(32, (int)Marshal.OffsetOf<VisualsNative.CreatureModelStateData>(nameof(VisualsNative.CreatureModelStateData.DrawnModel)));

        Assert.Equal(32, sizeof(VisualsNative.OverrideEntry));
        Assert.Equal(148, sizeof(VisualsNative.StatusData));
        Assert.Equal(16, sizeof(VisualsNative.ColorsData));
        // The v1 table is the head of the v2 table: a v1 core's table (64 bytes) still reads as Table; T2 needs 88.
        Assert.Equal(64, sizeof(VisualsNative.Table));
        Assert.Equal(88, sizeof(VisualsNative.TableV2));
        Assert.Equal(64, (int)Marshal.OffsetOf<VisualsNative.TableV2>(nameof(VisualsNative.TableV2.SetEx)));
        Assert.Equal(72, (int)Marshal.OffsetOf<VisualsNative.TableV2>(nameof(VisualsNative.TableV2.SetBatchEx)));
        Assert.Equal(80, (int)Marshal.OffsetOf<VisualsNative.TableV2>(nameof(VisualsNative.TableV2.GetEffectiveEx)));
    }

    [Fact]
    public void The_creature_model_reason_table_matches_its_header()
    {
        var header = HeaderText("kiln_creature_model.h");
        Assert.Contains($"#define KILN_CREATURE_MODEL_SERVICE \"{CreatureModelNative.Service}\"", header);
        Assert.Contains($"#define KILN_CREATURE_MODEL_VERSION {CreatureModelNative.Version}u", header);
        Assert.Contains("offsetof(KilnCreatureModelApi, why) == 8 && sizeof(KilnCreatureModelApi) == 16", header);
        Assert.Equal(16, sizeof(CreatureModelNative.Table));
        Assert.Equal(8, (int)Marshal.OffsetOf<CreatureModelNative.Table>(nameof(CreatureModelNative.Table.Why)));
    }

    [Fact]
    public void Enums_and_constants_match_c_abi_header_v2()
    {
        var header = HeaderText();
        Assert.Contains("#define KILN_VISUALS_SERVICE \"kiln.visuals\"", header);
        Assert.Contains("#define KILN_VISUALS_VERSION 2u", header);

        Assert.Equal("kiln.visuals", VisualsNative.Service);
        Assert.Equal(1u, VisualsNative.Version);  // the minimum managed asks for: v1 cores still serve everything but colours
        Assert.Equal(26, VisualsNative.SlotCount);
        Assert.Equal(13, VisualsNative.V3SlotCount);
        Assert.Equal(8, VisualsNative.LegacySlotCount);

        static int EnumVal(string text, string name)
        {
            var m = Regex.Match(text, $@"\b{Regex.Escape(name)}\s*=\s*(?:1u\s*<<\s*(\d+)|(\d+))");
            Assert.True(m.Success, $"missing {name} in kiln_visuals.h");
            return m.Groups[1].Success ? 1 << int.Parse(m.Groups[1].Value) : int.Parse(m.Groups[2].Value);
        }

        Assert.Equal((int)VisualSlot.Head, EnumVal(header, "KILN_VISUAL_HEAD"));
        Assert.Equal((int)VisualSlot.UpperBody, EnumVal(header, "KILN_VISUAL_UPPER_BODY"));
        Assert.Equal((int)VisualSlot.Arms, EnumVal(header, "KILN_VISUAL_ARMS"));
        Assert.Equal((int)VisualSlot.LowerBody, EnumVal(header, "KILN_VISUAL_LOWER_BODY"));
        Assert.Equal((int)VisualSlot.Feet, EnumVal(header, "KILN_VISUAL_FEET"));
        Assert.Equal((int)VisualSlot.Shield, EnumVal(header, "KILN_VISUAL_SHIELD"));
        Assert.Equal((int)VisualSlot.MainHand, EnumVal(header, "KILN_VISUAL_MAIN_HAND"));
        Assert.Equal((int)VisualSlot.Glider, EnumVal(header, "KILN_VISUAL_GLIDER"));
        Assert.Equal((int)VisualSlot.Skin, EnumVal(header, "KILN_VISUAL_SKIN"));
        Assert.Equal((int)VisualSlot.EyeBrows, EnumVal(header, "KILN_VISUAL_EYEBROWS"));
        Assert.Equal((int)VisualSlot.Eyes, EnumVal(header, "KILN_VISUAL_EYES"));
        Assert.Equal((int)VisualSlot.Hair, EnumVal(header, "KILN_VISUAL_HAIR"));
        Assert.Equal((int)VisualSlot.Beard, EnumVal(header, "KILN_VISUAL_BEARD"));
        Assert.Equal((int)VisualSlot.BodyHead, EnumVal(header, "KILN_VISUAL_BODY_HEAD"));
        Assert.Equal((int)VisualSlot.BodyEyeBrow, EnumVal(header, "KILN_VISUAL_BODY_EYEBROW"));
        Assert.Equal((int)VisualSlot.BodyNeck, EnumVal(header, "KILN_VISUAL_BODY_NECK"));
        Assert.Equal((int)VisualSlot.BodyCollar, EnumVal(header, "KILN_VISUAL_BODY_COLLAR"));
        Assert.Equal((int)VisualSlot.BodyChest, EnumVal(header, "KILN_VISUAL_BODY_CHEST"));
        Assert.Equal((int)VisualSlot.BodyWaist, EnumVal(header, "KILN_VISUAL_BODY_WAIST"));
        Assert.Equal((int)VisualSlot.BodyCrotch, EnumVal(header, "KILN_VISUAL_BODY_CROTCH"));
        Assert.Equal((int)VisualSlot.BodyUpperArms, EnumVal(header, "KILN_VISUAL_BODY_UPPER_ARMS"));
        Assert.Equal((int)VisualSlot.BodyLowerArms, EnumVal(header, "KILN_VISUAL_BODY_LOWER_ARMS"));
        Assert.Equal((int)VisualSlot.BodyHands, EnumVal(header, "KILN_VISUAL_BODY_HANDS"));
        Assert.Equal((int)VisualSlot.BodyUpperLegs, EnumVal(header, "KILN_VISUAL_BODY_UPPER_LEGS"));
        Assert.Equal((int)VisualSlot.BodyLowerLegs, EnumVal(header, "KILN_VISUAL_BODY_LOWER_LEGS"));
        Assert.Equal((int)VisualSlot.BodyFeet, EnumVal(header, "KILN_VISUAL_BODY_FEET"));
        Assert.Equal(VisualsNative.SlotCount, EnumVal(header, "KILN_VISUAL_SLOT_COUNT"));

        Assert.Equal((int)VisualsNative.ModeNone, EnumVal(header, "KILN_VISUAL_NONE"));
        Assert.Equal((int)VisualsNative.ModeItem, EnumVal(header, "KILN_VISUAL_ITEM"));
        Assert.Equal((int)VisualsNative.ModeHide, EnumVal(header, "KILN_VISUAL_HIDE"));
        Assert.Equal((int)VisualsNative.ModeKeep, EnumVal(header, "KILN_VISUAL_KEEP"));

        Assert.Equal((int)VisualOverrideFlags.None, EnumVal(header, "KILN_VISUAL_FLAG_NONE"));
        Assert.Equal((int)VisualOverrideFlags.ApplyWhenEmpty, EnumVal(header, "KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY"));
        Assert.Equal((int)VisualsNative.FlagOverrideDye, EnumVal(header, "KILN_VISUAL_FLAG_OVERRIDE_DYE"));
        Assert.Equal((int)VisualOverrideFlags.ClearDye, EnumVal(header, "KILN_VISUAL_FLAG_CLEAR_DYE"));
        Assert.Equal((int)VisualOverrideFlags.PreserveAnimationSets, EnumVal(header, "KILN_VISUAL_FLAG_PRESERVE_ANIM_SETS"));
        Assert.Equal((int)VisualsNative.FlagLocalPreview, EnumVal(header, "KILN_VISUAL_FLAG_LOCAL_PREVIEW"));
        Assert.Equal((int)VisualsNative.FlagColors, EnumVal(header, "KILN_VISUAL_FLAG_COLORS"));
        Assert.Equal((int)VisualsNative.FlagBaseLayer, EnumVal(header, "KILN_VISUAL_FLAG_BASE_LAYER"));
    }
}
