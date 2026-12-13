// SPDX-License-Identifier: MIT
using System.Numerics;
using Xunit;

namespace Kiln.BlockTests;

public sealed class CreatureVisualTests
{
    private static readonly Guid Wolf = new("3180813f-a50d-47fc-be92-29a2383bd47d");

    private static CreatureVisualBlock Look(string point = "Chest", string model = "pack") =>
        new() { Model = model, Point = point, Offset = new(0.25f, 0, -0.1f), Scale = 0.7f };

    [Fact]
    public void Wolf_names_exclude_unmapped_root_aliases_and_uninitialized_slots()
    {
        var names = CreatureVisuals.Names(Wolf, ulong.MaxValue, null);
        Assert.Contains("Chest", names);
        Assert.Contains("Pelvis", names);
        Assert.Contains("Head", names);
        Assert.DoesNotContain("HandR", names);
        Assert.DoesNotContain("Generic01", names);
        Assert.Equal(["Head"], CreatureVisuals.Names(Wolf, 2, null));
        Assert.Empty(CreatureVisuals.Names(Guid.NewGuid(), ulong.MaxValue, null));
    }

    [Fact]
    public void Only_the_matching_cooked_graph_and_joint_get_the_authored_offset_once()
    {
        var point = new BodyAttachmentPoint(Slot.Generic00, Wolf, Guid.NewGuid(), "back", 6, new(0, 0.1f, 0));
        var points = new Dictionary<string, BodyAttachmentPoint> { ["saddle"] = point };
        Assert.Contains("saddle", CreatureVisuals.Names(Wolf, 1UL << 16, points));
        Assert.DoesNotContain("saddle", CreatureVisuals.Names(Guid.NewGuid(), ulong.MaxValue, points));
        Assert.DoesNotContain("saddle", CreatureVisuals.Names(Wolf, 1, points));
        var definition = Look("saddle") with { BodyPoints = points, BodyScale = 2 };
        var (handle, low, _) = Compiler.Lower(new ModBlocks("demo", 1) { ManifestClients = "mod" }, "badge", definition);
        var fields = low.Json["templates"]![0]!["fields"]!;
        Assert.Equal("Generic00", fields["SlotAttachment.attachmentSlot"]!.ToString());
        Assert.Equal(0.2f, fields["SlotAttachment.offset.localOffset.y"]!.GetValue<float>());
        Assert.Equal("badge", Assert.IsType<CreatureVisualHandle>(handle).DisplayName);
        // With cooked points the name must be one of them: a stock slot name does not fall back.
        Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("demo", 1) { ManifestClients = "mod" }, "bad",
            Look("Chest") with { BodyPoints = points }));
    }

    [Fact]
    public void A_game_item_model_still_needs_kiln_clients_for_the_new_template()
    {
        // The clone is new content: a vanilla client could not resolve the replicated child's template.
        var none = new ModBlocks("demo", 1) { ManifestClients = "none" };
        var error = Assert.Throws<BlockError>(() => Compiler.Lower(none, "twig", Look(model: "item:Material_T1_Twigs")));
        Assert.Contains("<KilnClients>kiln</KilnClients>", error.Message);
    }

    [Fact]
    public void A_rigid_model_is_a_single_transient_visual_with_no_item_or_pickup()
    {
        var mod = new ModBlocks("demo", 1) { ManifestClients = "mod" };
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f);
        var (handle, low, _) = Compiler.Lower(mod, "bag", Look() with { Rotation = q });
        var template = Assert.Single(low.Json["templates"]!.AsArray())!;
        Assert.Equal("Visuals_Shield_Skink", template["base"]!.ToString());
        Assert.Null(low.Json["items"]);
        var fields = template["fields"]!;
        Assert.Equal(BlockIds.Derive("demo", "model", "pack").ToString(), fields["ModelResource.model"]!.ToString());
        Assert.Equal("Chest", fields["SlotAttachment.attachmentSlot"]!.ToString());
        Assert.Equal(q.Y, fields["SlotAttachment.offset.orientationOffset.y"]!.GetValue<float>());
        Assert.Equal(0.7f, fields["ScaleComponent.uniformScale"]!.GetValue<float>());
        Assert.NotEqual(Guid.Empty, handle.Guid);
        Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("demo", 1) { ManifestClients = "kiln" }, "bag", Look()));
        var game = Compiler.Lower(new ModBlocks("demo", 1) { ManifestClients = "kiln" }, "twig", Look(model: "item:Material_T1_Twigs"));
        Assert.Contains("item:Material_T1_Twigs.iconModel", game.Low.Json.ToJsonString());
    }

    [Fact]
    public void Bad_names_and_transforms_never_make_a_template()
    {
        var mod = new ModBlocks("demo", 1) { ManifestClients = "mod" };
        foreach (var look in new[] { Look("2"), Look("chest"), Look("Unknown"), Look(""), Look(model: "item:"), Look(model: "../wolf"), Look(model: Wolf.ToString()),
            Look() with { Scale = -1 }, Look() with { Scale = float.PositiveInfinity },
            Look() with { Offset = new(float.NaN, 0, 0) }, Look() with { Rotation = default } })
            Assert.Throws<BlockError>(() => Compiler.Lower(mod, "bad", look));
    }
}
