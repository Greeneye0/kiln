// SPDX-License-Identifier: MIT
// What the look layer (BodyPlaces, AppearanceRuntime) hands to the side that sends and draws it (BodyPartSync,
// BodyPartNative, native body_places.cpp): the parts in mods' places and the hidden regions of one character, and what the
// loaded parts are. Plain records, so that neither side needs the other's code.
namespace Kiln;

/// <summary>Everything one character wears in mods' places, and the regions of the body hidden on it. Always the whole list.</summary>
internal sealed record PlacedDraw(IReadOnlyList<PlacedRow> Parts, IReadOnlyList<Guid> Regions);

/// <summary>One part in one place. <paramref name="Place"/>: the FNV-1a 32 number of the place's full name (UTF-8);
/// <paramref name="Flags"/> bit 0 to 2: Color0 to Color2 are set (0xRRGGBB), else the character's own colour is used.</summary>
internal readonly record struct PlacedRow(uint Place, uint Item, uint Flags, uint Color0, uint Color1, uint Color2)
{
    internal RigidDraw? Rigid { get; init; }
}

internal sealed record RigidDraw(Guid Model, uint Joint, System.Numerics.Vector3 Offset,
    System.Numerics.Quaternion Rotation, float Scale);

/// <summary>What a loaded part is, for the drawing. The masks are <c>BodyPart</c> and <c>Fit</c> bits. <paramref name="Flags"/>:
/// 1 not in first person, 2 hair gradient, 4 beard gradient. <paramref name="Regions"/>: the regions it hides while drawn.</summary>
internal sealed record PlacedPartDef(uint Item, uint Place, uint HiddenWith, uint HiddenBy, uint HiddenFor, uint Flags,
    uint Hides, uint AddsFits, IReadOnlyList<PlacedModelDef> Models, IReadOnlyList<Guid> Regions);

/// <summary>One variant of a part: the fits it is for, its model (empty: the item's own table) and the number of the mod's
/// bone set it is bound to (0: the player's bones).</summary>
internal readonly record struct PlacedModelDef(uint Fits, Guid Model, uint BoneSet);
