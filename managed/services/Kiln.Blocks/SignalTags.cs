// SPDX-License-Identifier: MIT
// Kiln's own kiln.Signal tag spaces: Kiln.Blocks' programs signal the managed side with kiln.Signal(value, tag), and each runtime
// takes the tags of its own space. One table, so no two spaces overlap (SignalTagsTests checks it): a space's tag read by
// another space's handler is a status that never ends or a charge taken for nothing.
namespace Kiln;

internal static class SignalTags
{
    /// <summary>A sound cue (<see cref="BlockRuntime"/>): the low 16 bits.</summary>
    internal const uint Sound = 0xB10C0000;   // kiln-game-value: not a game value: Kiln's own kiln.Signal tag space
    /// <summary>Charges a cast takes (<c>AbilityRuntime</c>): the low 15 bits under 0x8000. 0xB10E0000..0xB10E7FFF is no Kiln
    /// space (test mods' probes use it).</summary>
    internal const uint Take = 0xB10E8000;   // kiln-game-value: not a game value: Kiln's own kiln.Signal tag space
    /// <summary>A cast (<c>AbilityRuntime</c>): the low 15 bits.</summary>
    internal const uint Cast = 0xB10F0000;   // kiln-game-value: not a game value: Kiln's own kiln.Signal tag space
    /// <summary>A screen effect (<c>ScreenBlocks</c>): the low 16 bits.</summary>
    internal const uint Screen = 0xB1100000;   // kiln-game-value: not a game value: Kiln's own kiln.Signal tag space
    /// <summary>An effect action: a teleport, a dig (<see cref="EffectActions"/>): the low 16 bits.</summary>
    internal const uint EffectAction = 0xB1110000;   // kiln-game-value: not a game value: Kiln's own kiln.Signal tag space
    /// <summary>A cleanse by buff tag (<c>AbilityRuntime</c>): the low 15 bits.</summary>
    internal const uint Cleanse = 0xB1120000;   // kiln-game-value: not a game value: Kiln's own kiln.Signal tag space
    /// <summary>A status's start, and its end with <see cref="StatusControls.EndBit"/> (<see cref="StatusControls"/>): the low 16 bits.</summary>
    internal const uint Status = 0xB1130000;   // kiln-game-value: not a game value: Kiln's own kiln.Signal tag space
    /// <summary>A revive of a downed player (<c>AbilityRuntime</c>, since 0.2.0-dev.33.23): the low 15 bits are the health share in
    /// thousandths (1..1000); 0 is the program's caster, signalled before its revives in the same step (<c>AbilityRuntime.ReviverTag</c>).</summary>
    internal const uint Revive = 0xB1140000;   // kiln-game-value: not a game value: Kiln's own kiln.Signal tag space

    /// <summary>Every space: its prefix and the mask of the bits that name it.</summary>
    internal static readonly (string Name, uint Prefix, uint Mask)[] All =
    [
        ("sound", Sound, 0xFFFF0000),
        ("take", Take, 0xFFFF8000),
        ("cast", Cast, 0xFFFF8000),
        ("screen", Screen, 0xFFFF0000),
        ("effect action", EffectAction, 0xFFFF0000),
        ("cleanse", Cleanse, 0xFFFF8000),
        ("status", Status, 0xFFFF0000),
        ("revive", Revive, 0xFFFF8000),
    ];

    /// <summary>Whether a tag of one space can be a tag of the other: they agree on every bit both masks name.</summary>
    internal static bool Overlap((string Name, uint Prefix, uint Mask) a, (string Name, uint Prefix, uint Mask) b)
    {
        var both = a.Mask & b.Mask;
        return (a.Prefix & both) == (b.Prefix & both);
    }
}
