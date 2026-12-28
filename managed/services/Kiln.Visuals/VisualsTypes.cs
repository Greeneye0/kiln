// SPDX-License-Identifier: MIT
// Public value types for Kiln.Visuals: visual slots, override flags, tint colours, and the immutable VisualOverride record
// struct.
using System.Diagnostics.CodeAnalysis;

namespace Kiln;

/// <summary>Equipment, glider or body slot targeted by a visual override (<see cref="Visuals"/>). Since 0.2.0-dev.32.30;
/// the body slots (<see cref="Skin"/> to <see cref="Beard"/>) since 0.2.0-dev.33.17 and the body-part slots
/// (<see cref="BodyHead"/> to <see cref="BodyFeet"/>) since 0.2.0-dev.33.18 (experimental).</summary>
public enum VisualSlot
{
    /// <summary>Head armour slot (<c>Armour_Head</c>).</summary>
    Head = 0,

    /// <summary>Upper-body chest armour slot (<c>Armour_UpperBody</c>).</summary>
    UpperBody = 1,

    /// <summary>Arms and gloves armour slot (<c>Armour_Arms</c>).</summary>
    Arms = 2,

    /// <summary>Lower-body leg armour slot (<c>Armour_LowerBody</c>).</summary>
    LowerBody = 3,

    /// <summary>Feet and boots armour slot (<c>Armour_Feet</c>).</summary>
    Feet = 4,

    /// <summary>Off-hand shield slot (<c>Shield</c>).</summary>
    Shield = 5,

    /// <summary>Active main-hand weapon or tool slot (<c>MainHand</c>).</summary>
    MainHand = 6,

    /// <summary>Glider visual spawned when gliding (mapped natively to the glider equipment slot).</summary>
    Glider = 7, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal (kiln_visuals.h)

    /// <summary>The character's skin colour: <see cref="VisualOverride.Recolor"/> with the colour in
    /// <see cref="VisualColors.Color0"/> (no item, not hidden). Every body part the game draws takes it, as it takes the
    /// character's own skin colour. Kiln clients draw it in the world (<see cref="Visuals.BodyColorsCapability"/>); the
    /// character's saved look does not change. Since 0.2.0-dev.33.17 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    Skin = 8, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal (kiln_visuals.h)

    /// <summary>The eyebrow colour, as <see cref="Skin"/>. Since 0.2.0-dev.33.17 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    EyeBrows = 9, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The eye colour, as <see cref="Skin"/>. Since 0.2.0-dev.33.17 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    Eyes = 10, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The hairstyle: <see cref="VisualOverride.Show"/> with a hairstyle item (a
    /// <see cref="LookItemRef"/>, or a mod's hair block's item), <see cref="VisualOverride.Hide"/> for none, or
    /// <see cref="VisualOverride.Recolor"/> for the hair colour: <see cref="VisualColors.Color0"/> at the root and
    /// <see cref="VisualColors.Color2"/> at the tips (see <see cref="VisualOverride.GradientColor"/>), or one of the game's
    /// hair colours (<see cref="VisualOverride.HairColor"/>). Items and hiding need <see cref="Visuals.BodyCapability"/>,
    /// colours <see cref="Visuals.HairColorsCapability"/> on the client. No dye. Since 0.2.0-dev.33.17 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    Hair = 11, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The beard, as <see cref="Hair"/>. Since 0.2.0-dev.33.17 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    Beard = 12, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The character's head mesh (<c>BodyPart_Head</c>): <see cref="VisualOverride.Show"/> or
    /// <see cref="VisualOverride.Hide"/>. Takes the character's <see cref="Skin"/>, <see cref="EyeBrows"/> and
    /// <see cref="Eyes"/> colours (no per-slot dye or colours). Needs <see cref="Visuals.BodyPartsCapability"/>.
    /// Since 0.2.0-dev.33.18 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    BodyHead = 13, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The character's eyebrow mesh (<c>BodyPart_EyeBrow</c>; empty in vanilla presets, so pass
    /// <see cref="VisualOverrideFlags.ApplyWhenEmpty"/> to add one), as <see cref="BodyHead"/>. Since 0.2.0-dev.33.18
    /// (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    BodyEyeBrow = 14, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The character's neck mesh (<c>BodyPart_Neck</c>), as <see cref="BodyHead"/>. Since 0.2.0-dev.33.18
    /// (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    BodyNeck = 15, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The character's collar / upper-shoulders mesh (<c>BodyPart_Collar</c>), as <see cref="BodyHead"/>.
    /// Since 0.2.0-dev.33.18 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    BodyCollar = 16, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The character's chest mesh (<c>BodyPart_Chest</c>), as <see cref="BodyHead"/>. Since 0.2.0-dev.33.18
    /// (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    BodyChest = 17, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The character's waist mesh (<c>BodyPart_Waist</c>), as <see cref="BodyHead"/>. Since 0.2.0-dev.33.18
    /// (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    BodyWaist = 18, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The character's hips / pelvis mesh (<c>BodyPart_Crotch</c>), as <see cref="BodyHead"/>. Since
    /// 0.2.0-dev.33.18 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    BodyCrotch = 19, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The character's upper-arms mesh (<c>BodyPart_UpperArms</c>), as <see cref="BodyHead"/>. Since
    /// 0.2.0-dev.33.18 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    BodyUpperArms = 20, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The character's forearms mesh (<c>BodyPart_LowerArms</c>), as <see cref="BodyHead"/>. Since
    /// 0.2.0-dev.33.18 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    BodyLowerArms = 21, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The character's hands mesh (<c>BodyPart_Hands</c>), as <see cref="BodyHead"/>. Since 0.2.0-dev.33.18
    /// (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    BodyHands = 22, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The character's thighs / upper-legs mesh (<c>BodyPart_UpperLegs</c>), as <see cref="BodyHead"/>.
    /// Since 0.2.0-dev.33.18 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    BodyUpperLegs = 23, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The character's shins / lower-legs mesh (<c>BodyPart_LowerLegs</c>), as <see cref="BodyHead"/>.
    /// Since 0.2.0-dev.33.18 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    BodyLowerLegs = 24, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The character's feet mesh (<c>BodyPart_Feet</c>), as <see cref="BodyHead"/>. Since 0.2.0-dev.33.18
    /// (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    BodyFeet = 25, // kiln-game-value: not a game value: Kiln's own KilnVisualSlot ABI ordinal

    /// <summary>The cloak on a player's back, beside the chest piece: a mod's cloak (<c>ArmorSlot.Cloak</c>,
    /// <c>CosmeticSlot.Cloak</c>), worn in the slot of <see cref="Visuals.AddCloakSlot"/> or shown by a mod. It needs nothing
    /// worn in its place. <see cref="VisualOverride.Hide"/> takes it off the back, <see cref="VisualOverride.Recolor"/> gives the one
    /// shown other colours. A cape that is part of a chest piece's model isn't this: hide it with the chest piece
    /// (<see cref="UpperBody"/>). On a joined client <see cref="Visuals.Effective"/> is null for a hidden cloak. The
    /// inventory's figure doesn't show it. Since 1.0.</summary>
    Cloak = 26, // kiln-game-value: not a game value: Kiln's own, managed only (native has 26 slots)
}

/// <summary>Behaviour modifiers for a <see cref="VisualOverride"/>. Since 0.2.0-dev.32.30.</summary>
[Flags]
public enum VisualOverrideFlags
{
    /// <summary>Default behaviour: apply only when the real slot holds an item, preserve any worn dye, and use the override item's animation set.</summary>
    None = 0,

    /// <summary>Apply the override even when the real equipment slot has no item equipped.</summary>
    ApplyWhenEmpty = 1 << 0,

    /// <summary>Strip any dye applied to the worn item and render the override item's base colours instead.</summary>
    ClearDye = 1 << 2,

    /// <summary>Keep the real equipped item's animation set on <see cref="VisualSlot.MainHand"/> or <see cref="VisualSlot.Shield"/> when the override item uses a different weapon class.</summary>
    PreserveAnimationSets = 1 << 3,
}

/// <summary>The three tint colours a dye gives an armour piece, shield or weapon: the same three values a vanilla dye
/// carries (its <c>itemColorCombinationSetup</c>), which the game multiplies into the model's tint-mask channels. Which part
/// of a model each colour reaches depends on that model's tint mask; a part without a mask channel (for example metal trim
/// on some pieces) keeps its own colour whatever you pick. A mod's own material has the
/// channels its <c>MaterialBlock.TintMask</c> paints (since 0.2.0-dev.33.42). 8 bits per channel, passed to the game unchanged (alpha too:
/// vanilla dyes use 255). Since 0.2.0-dev.32.35.</summary>
/// <param name="Color0">The first tint colour (a dye's <c>color0</c>, usually the main cloth or leather).</param>
/// <param name="Color1">The second tint colour (<c>color1</c>).</param>
/// <param name="Color2">The third tint colour (<c>color2</c>).</param>
public readonly record struct VisualColors(Color Color0, Color Color1, Color Color2)
{
    /// <summary>All three tint channels in one colour.</summary>
    /// <param name="color">The colour for every channel.</param>
    /// <returns>A <see cref="VisualColors"/> with <paramref name="color"/> three times.</returns>
    public static VisualColors All(Color color) => new(color, color, color);
}

/// <summary>A single visual override entry for one <see cref="VisualSlot"/> on an entity: show another item's look, hide the slot's visual, recolour it, or clear the calling mod's override. Since 0.2.0-dev.32.30.</summary>
/// <param name="Slot">The visual slot to override or clear.</param>
/// <param name="Item">Item whose visual model, entity, or glider template to display, or null when hiding or clearing.</param>
/// <param name="Hidden">True to hide the slot's visual without removing the real equipped item or changing its stats.</param>
/// <param name="Dye">Optional dye palette item to apply instead of the worn item's dye (ignored when <see cref="VisualOverrideFlags.ClearDye"/> is set or <paramref name="Hidden"/> is true).</param>
/// <param name="Flags">Optional override behaviour flags.</param>
/// <param name="Priority">Layer priority across mods; higher priority wins (default 0).</param>
public readonly record struct VisualOverride(
    VisualSlot Slot,
    ItemId? Item = null,
    bool Hidden = false,
    ItemId? Dye = null,
    VisualOverrideFlags Flags = VisualOverrideFlags.None,
    int Priority = 0)
{
    /// <summary>Custom tint colours for the slot, drawn in place of its dye's colours; null (the default) keeps the dye's.
    /// With an <see cref="Item"/> they colour that item; without one (<see cref="Recolor"/>) they colour whatever the entity
    /// wears in the slot, and an empty slot stays empty. Not with <see cref="Hidden"/> or <see cref="VisualSlot.Glider"/>
    /// (<see cref="ArgumentException"/>). Needs <see cref="Visuals.ColorsCapability"/>. Kiln clients draw them in the
    /// world; players without Kiln, the game's equipment screen and <c>UiCharacterPreview</c> show the slot's dye
    /// (<see cref="Dye"/>, else the worn one). Since 0.2.0-dev.32.35.</summary>
    public VisualColors? Colors { get; init; }

    /// <summary>For <see cref="VisualSlot.Hair"/> and <see cref="VisualSlot.Beard"/> with <see cref="Colors"/>: the game's
    /// hair colour whose gradient draws the hair (a game entry of <see cref="CharacterCatalog.HairColors"/>), as the barber
    /// draws it. <see cref="CharacterColorRef.None"/> (the default): a free colour, from <see cref="VisualColors.Color0"/> at
    /// the root to <see cref="VisualColors.Color2"/> at the tips (<see cref="VisualColors.All"/>: one colour). Both colours
    /// travel to clients; today they draw it with the gradient of the game's hair colour closest to
    /// <see cref="VisualColors.Color0"/> (<see cref="CharacterCatalog.Nearest"/>; a mod colour block's <c>Base</c> when it
    /// names one), because Kiln does not make its own gradient images yet. Ignored on other slots. Since 0.2.0-dev.33.17
    /// (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    public CharacterColorRef GradientColor { get; init; }

    /// <summary>The game hair colour whose gradient draws a free hair colour (a mod colour's Base); None: the closest one.
    /// Kiln's own (the look overlay draws mod colours with it).</summary>
    internal CharacterColorRef Fallback { get; init; }

    /// <summary>Creates a hair or beard colour override with one of the game's hair colours: drawn with its gradient, as the
    /// barber draws it. Since 0.2.0-dev.33.17 (experimental).</summary>
    /// <param name="slot"><see cref="VisualSlot.Hair"/> or <see cref="VisualSlot.Beard"/>.</param>
    /// <param name="color">A hair colour (<see cref="CharacterCatalog.HairColors"/>).</param>
    /// <param name="priority">Layer priority across mods; higher wins (default 0).</param>
    /// <returns>A <see cref="VisualOverride"/> that recolours the hair or beard.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slot"/> is not <see cref="VisualSlot.Hair"/> or
    /// <see cref="VisualSlot.Beard"/>.</exception>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    public static VisualOverride HairColor(VisualSlot slot, CharacterColorRef color, int priority = 0)
    {
        if (slot is not (VisualSlot.Hair or VisualSlot.Beard))
            throw new ArgumentOutOfRangeException(nameof(slot), slot, "HairColor takes VisualSlot.Hair or VisualSlot.Beard");
        return new(slot, null, false, null, VisualOverrideFlags.None, priority)
        {
            Colors = VisualColors.All(CharacterCatalog.Color(color)?.Swatch ?? default),
            GradientColor = color,
        };
    }

    /// <summary>Creates an override that keeps whatever the entity wears in <paramref name="slot"/> and draws it with
    /// <paramref name="colors"/> instead of its dye's colours. An empty slot stays empty. Since 0.2.0-dev.32.35.</summary>
    /// <param name="slot">The visual slot to recolour (any but <see cref="VisualSlot.Glider"/>).</param>
    /// <param name="colors">The three tint colours.</param>
    /// <param name="priority">Layer priority across mods; higher wins (default 0).</param>
    /// <returns>A <see cref="VisualOverride"/> that recolours <paramref name="slot"/>.</returns>
    public static VisualOverride Recolor(VisualSlot slot, VisualColors colors, int priority = 0)
        => new(slot, null, false, null, VisualOverrideFlags.None, priority) { Colors = colors };

    /// <summary>Creates a visual override that displays <paramref name="item"/>'s appearance in <paramref name="slot"/>.</summary>
    /// <param name="slot">The visual slot to override.</param>
    /// <param name="item">The item whose visual appearance should be rendered.</param>
    /// <param name="dye">Optional dye palette item override, or null to preserve the worn item's dye.</param>
    /// <param name="flags">Optional override behaviour flags.</param>
    /// <param name="priority">Layer priority across mods; higher wins (default 0).</param>
    /// <returns>A <see cref="VisualOverride"/> configured to show <paramref name="item"/>.</returns>
    public static VisualOverride Show(VisualSlot slot, ItemId item, ItemId? dye = null,
        VisualOverrideFlags flags = VisualOverrideFlags.None, int priority = 0)
        => new(slot, item, false, dye, flags, priority);

    /// <summary>Creates a visual override that hides <paramref name="slot"/> without altering the equipped item or its stats.</summary>
    /// <param name="slot">The visual slot to hide.</param>
    /// <param name="priority">Layer priority across mods; higher wins (default 0).</param>
    /// <returns>A <see cref="VisualOverride"/> configured to hide <paramref name="slot"/>.</returns>
    public static VisualOverride Hide(VisualSlot slot, int priority = 0)
        => new(slot, null, true, null, VisualOverrideFlags.None, priority);

    /// <summary>Creates a clear entry that removes the calling mod's override on <paramref name="slot"/> (an entry with no
    /// <see cref="Item"/>, not <see cref="Hidden"/> and no <see cref="Colors"/>).</summary>
    /// <param name="slot">The visual slot to clear.</param>
    /// <returns>A <see cref="VisualOverride"/> that clears the calling mod's override on <paramref name="slot"/>.</returns>
    public static VisualOverride Clear(VisualSlot slot)
        => new(slot, null, false);
}
