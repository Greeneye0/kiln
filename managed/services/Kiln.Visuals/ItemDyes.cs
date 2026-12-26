// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Kiln;

/// <summary>The result of setting an item's dye channel. Since 1.0.</summary>
public enum ItemDyeResult
{
    /// <summary>Stored the three colours with the item. This does not confirm a draw on a client.</summary>
    Applied,
    /// <summary>The channel is outside 0 to 2 or the model has no mask for it. Nothing changed.</summary>
    NoChannel,
    /// <summary>The model or its material cannot be inspected here, for example on a dedicated server.</summary>
    ModelUnavailable,
    /// <summary>The calling mod has unloaded. Nothing changed.</summary>
    ModUnloaded,
}

public static partial class Visuals
{
    /// <summary>Number of dye channels in this item's model (0 to 3), or null if the model or its
    /// material data cannot be read here, including on a dedicated server. A plain weapon normally has none. Since 1.0.</summary>
    [TickThreadOnly]
    public static int? ItemDyeChannels(ItemId item) =>
        ItemDyes.Mask(item) is { } mask ? BitOperations.PopCount(mask) : null;

    /// <summary>Give this item a dye on channel 0, 1 or 2. A missing channel leaves it unchanged.
    /// Unset channels start white. Read back with <see cref="ItemColors"/>. On a dedicated server, use
    /// <see cref="SetItemColors"/> with a known palette. Since 1.0.</summary>
    [RequiresCapability(ColorsCapability), RequiresCapability("saves.instance_data")]
    [ServerOnly, TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static ItemDyeResult SetItemDye(ItemInstanceRef item, int channel, Color color)
    {
        const string api = "Visuals.SetItemDye";
        if (!ModContext.TryCaller(api, Assembly.GetCallingAssembly(), out var mod)) return ItemDyeResult.ModUnloaded;
        VisualsRuntime.RequireServerTick(api);
        if ((uint)channel >= 3) return ItemDyeResult.NoChannel;
        var mask = ItemDyes.Mask(item.Item);
        if (mask == null) return ItemDyeResult.ModelUnavailable;
        if (!ItemDyes.Has(mask.Value, channel)) return ItemDyeResult.NoChannel;
        var colors = ItemColors(item) ?? new VisualColors(Color.White, Color.White, Color.White);
        var changed = channel switch
        {
            0 => colors with { Color0 = color },
            1 => colors with { Color1 = color },
            _ => colors with { Color2 = color },
        };
        VisualsItemColors.Set(item, changed, mod?.Info.Id);
        return ItemDyeResult.Applied;
    }

    /// <summary>Multiply the colour of this held or sheathed weapon or shield on Kiln 1.0 clients.
    /// Alpha sets the strength of the multiplier. The colour travels with the item within this world.
    /// Unloading the mod suspends the tint until it loads again. Since 1.0.</summary>
    [RequiresCapability("saves.instance_data")]
    [ServerOnly, TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetItemTint(ItemInstanceRef item, Color tint)
    {
        if (ModContext.TryCaller("Visuals.SetItemTint", Assembly.GetCallingAssembly(), out var mod))
            VisualsItemColors.Tint(item, tint, mod?.Info.Id);
    }

    /// <summary>Remove the item's whole-model multiplier, leaving dyes alone. Since 1.0.</summary>
    [ServerOnly, TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    [RequiresCapability("saves.instance_data")]
    public static bool ClearItemTint(ItemInstanceRef item) =>
        ModContext.TryCaller("Visuals.ClearItemTint", Assembly.GetCallingAssembly(), out _) &&
        VisualsItemColors.Tint(item, null, null);

    /// <summary>The stored whole-model colour and strength, or null. Since 1.0.</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability("saves.instance_data")]
    public static Color? ItemTint(ItemInstanceRef item) => VisualsItemColors.ReadTint(item);
}

// RenderModel.materials -> RenderMaterialResource.data -> PbrRfxRenderMaterial.albedoTintShaderData.
// A missing renderer row is different from a known model with no masks. The latter has zero channels.
internal static class ItemDyes
{
    internal static bool Has(uint mask, int channel) => (uint)channel < 3 && (mask & (1u << channel)) != 0;
    internal static uint? Mask(ItemId item)
    {
        try
        {
            if (Content.Items.Get(item) is not { } entry ||
                GameTypes.Find("keen::RenderModel") is not { } model ||
                GameTypes.Find("keen::RenderMaterialResource") is not { } material ||
                GameTypes.Find("keen::PbrRfxRenderMaterial") is not { } pbr ||
                model.Field("materials") is not { } materials ||
                materials.Type.Resolved.Inner?.Resolved is not { Size: > 0 } part ||
                part.Field("material") is not { } reference ||
                material.Field("data") is not { } data || material.Field("effectId") is not { } effect ||
                pbr.Field("albedoTintShaderData") is not { } tint ||
                tint.Type.Resolved is not { ArrayLength: > 0 } layers || layers.Inner?.Resolved is not { Size: > 0 } layer ||
                layer.Field("enableLayerBitMask") is not { } enabled) return null;
            var id = entry.GetRef("equipment.visualModel");
            if (id == Guid.Empty) id = entry.GetRef("equipment.equipmentEntityModelSetup.model");
            if (id == Guid.Empty) id = entry.GetRef("iconModel");
            var shader = effect.Type.Resolved.EnumValues.FirstOrDefault(v => v.Name == "Pbr");
            if (id == Guid.Empty || shader.Name != "Pbr" ||
                ResourceStore.Read(new ResourceId(id, model.Hash, 0)) is not { } bytes) return null;
            return Read(bytes, materials.Offset, part.Size, reference.Offset,
                guid => ResourceStore.Read(new ResourceId(guid, material.Hash, 0)),
                effect.Offset, (byte)shader.Value, data.Offset, pbr.Size, tint.Offset + enabled.Offset, layers.ArrayLength, layer.Size);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or KilnUnavailableException or KeyNotFoundException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    internal static uint? Read(byte[] model, int list, int stride, int reference, Func<Guid, byte[]?> read,
        int effect, byte pbr, int data, int bytes, int first, int count, int step)
    {
        static ReadOnlySpan<byte> ArrayAt(byte[] row, int start, int stride)
        {
            var pair = row.AsSpan(start, 8);
            int n = ReadInt32LittleEndian(pair[4..]);
            if (n == 0) return [];
            uint offset = ReadUInt32LittleEndian(pair);
            if (offset < 8) throw new ArgumentOutOfRangeException(nameof(start));
            return row.AsSpan(checked(start + (int)offset), checked(stride * n));
        }
        if (stride < 16 || (uint)reference > stride - 16 || step < 4 || count < 1 || first < 0) return null;
        try
        {
            var parts = ArrayAt(model, list, stride);
            uint mask = 0;
            for (int i = 0; i < parts.Length; i += stride)
            {
                var id = new Guid(parts.Slice(i + reference, 16));
                if (id == Guid.Empty) continue;
                if (read(id) is not { } row || (uint)effect >= row.Length) return null;
                if (row[effect] != pbr) continue;
                var values = ArrayAt(row, data, 1);
                if (values.Length != bytes) return null;
                for (int j = 0; j < count; j++) mask |= ReadUInt32LittleEndian(values[checked(first + step * j)..]);
            }
            return mask & 7;
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or OverflowException) { return null; }
    }
}
