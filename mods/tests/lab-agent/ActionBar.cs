// SPDX-License-Identifier: MIT
namespace LabBotTest;

/// <summary>Where a bot's weapon goes on its action bar: two inventories of eight slots, slot number 0 to 15 as the game counts
/// them (docs/re/labbot.md, "Blows and guards").</summary>
internal static class ActionBar
{
    internal const int PerBar = 8;

    /// <summary>The slot that holds the item already, else the first empty one.</summary>
    /// <param name="bars">The two inventories; 0 for one the character has not.</param>
    /// <param name="itemIn">The item in a slot of an inventory; 0 when it is empty.</param>
    /// <returns>The slot's number and whether the item is there; null when every slot holds something else.</returns>
    internal static (int Number, bool HasIt)? PlaceFor(uint item, IReadOnlyList<uint> bars, Func<uint, int, uint> itemIn)
    {
        int? empty = null;
        for (var number = 0; number < bars.Count * PerBar; number++)
        {
            if (bars[number / PerBar] is not (> 0 and var bar)) continue;
            var there = itemIn(bar, number % PerBar);
            if (there == item) return (number, true);
            if (there == 0) empty ??= number;
        }
        return empty is { } free ? (free, false) : null;
    }
}
