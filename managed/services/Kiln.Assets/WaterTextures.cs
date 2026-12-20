// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>A shared water texture on this client. These stable Kiln choices resolve by name on the running build.</summary>
public enum WaterTextureSlot
{
    /// <summary>Caustic intensity, red channel.</summary>
    Caustics = 1,
    /// <summary>Wave normals, red and green channels.</summary>
    WaveNormal = 2,
    /// <summary>Flow normals, red and green channels.</summary>
    FlowNormal = 3,
    /// <summary>Flow mask, red channel.</summary>
    FlowMask = 4,
    /// <summary>Waterfall normals, red and green channels.</summary>
    WaterfallNormal = 5,
    /// <summary>Waterfall mask, red channel.</summary>
    WaterfallMask = 6,
    /// <summary>Shoreline normals, red and green channels.</summary>
    ShorelineNormal = 7,
    /// <summary>Shoreline mask, red channel.</summary>
    ShorelineMask = 8,
    /// <summary>Shoreline wave intensity, red channel.</summary>
    ShorelineWave = 9,
}

public static unsafe partial class Assets
{
    /// <summary>Replace one shared water texture with a PNG for all water on this client.</summary>
    /// <param name="slot">The shared texture to replace.</param>
    /// <param name="png">PNG bytes, up to 64 MiB and up to 4096 pixels on each side.</param>
    /// <remarks>Call from mod code when game resources are available. Uses the same owner, encoding and
    /// cache rules as <see cref="OverrideTexture"/>. An already cached texture can persist until restart.
    /// Use an assets.json texture entry for a file that needs to be registered during boot.</remarks>
    /// <exception cref="KilnUnavailableException">Texture overrides are unavailable or the running build
    /// has no unique water renderer or texture part for this choice.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The slot is undefined.</exception>
    /// <exception cref="ArgumentNullException">The PNG is null.</exception>
    /// <exception cref="ArgumentException">The encoder rejected the PNG or texture format.</exception>
    /// <exception cref="InvalidOperationException">There is no calling mod or registration failed.</exception>
    /// <seealso cref="ReadResource"/>
    [ClientOnly]
    [RequiresCapability(Caps.Textures)]
    public static void OverrideWaterTexture(WaterTextureSlot slot, byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        var name = slot switch
        {
            WaterTextureSlot.Caustics => "Caustics",
            WaterTextureSlot.WaveNormal => "WaterwaveNormal",
            WaterTextureSlot.FlowNormal => "WaterflowNormal",
            WaterTextureSlot.FlowMask => "WaterflowMask",
            WaterTextureSlot.WaterfallNormal => "WaterfallNormal",
            WaterTextureSlot.WaterfallMask => "WaterfallMask",
            WaterTextureSlot.ShorelineNormal => "ShorelineNormal",
            WaterTextureSlot.ShorelineMask => "ShorelineMask",
            WaterTextureSlot.ShorelineWave => "ShorelineWave",
            _ => throw new ArgumentOutOfRangeException(nameof(slot)),
        };
        var table = Require();
        ServiceCaps.Require(Caps.Textures);
        if (table->ResourceList == null || table->TextureOverridePng == null || table->RevertOwner == null)
            throw ServiceCaps.Unavailable(Caps.Textures, "Water texture services are incomplete");

        // The renderer requests a cooked texture part on its own GUID. The Image references in the
        // water resource are authoring IDs and do not resolve as texture keys. See docs/re/client-render.md.
        var type = GameTypes.Find("keen::RenderWaterTexture");
        if (type is null || type.Kind != GameTypeKind.Enum || type.Size != sizeof(byte) || type.EnumValues.Count != type.FieldCount)
            throw ServiceCaps.Unavailable(Caps.Textures, "Water texture reflection is missing or incomplete");
        var matches = type.EnumValues.Where(e => e.Name == name).ToArray();
        if (matches.Length != 1 || matches[0].Value is <= 0 or > byte.MaxValue ||
            type.EnumValues.Count(e => e.Value == matches[0].Value) != 1)
            throw ServiceCaps.Unavailable(Caps.Textures, $"No unique water texture part for {name}");

        // Only a singleton is usable. One bounded read also avoids a race with mods adding keys
        // between ListResources' count and fill calls.
        var water = TypeHash("keen::RenderWaterResource");
        AssetsNative.Key renderer = default;
        nuint count = 0;
        int rc = table->ResourceList(water, &renderer, 1, &count);
        if (rc == AssetsNative.Unavailable)
            throw ServiceCaps.Unavailable(Caps.Textures, "Water renderer list is unreadable or not ready");
        if (rc == AssetsNative.BufferTooSmall || (rc == AssetsNative.Ok && count != 1))
            throw ServiceCaps.Unavailable(Caps.Textures, "Expected one water renderer resource");
        Check(rc, "OverrideWaterTexture", Caps.Textures);
        var guid = new Guid(new ReadOnlySpan<byte>(renderer.Guid, 16));
        if (renderer.Type != water || renderer.Part != 0 || guid == Guid.Empty)
            throw ServiceCaps.Unavailable(Caps.Textures, "Invalid water renderer resource key");
        try
        {
            OverrideTexture(new AssetKey(guid, "keen::RenderTextureResource", (uint)matches[0].Value), png);
        }
        catch (KeyNotFoundException ex)
        {
            throw ServiceCaps.Unavailable(Caps.Textures, $"Missing cooked water texture for {slot}", ex);
        }
    }
}
