// SPDX-License-Identifier: MIT
// This sample's consent rule for duels (/pet duel, /pet peace): a duel between two characters is on when both asked for
// it; Kiln then enforces the pair in every hit and order (Pets.SetHostile). Kiln.Pets.Tests compiles this file (DuelsTests).
using Kiln;

namespace PetsSample;

/// <summary>What <see cref="Duels.Ask"/> made of an ask.</summary>
internal enum DuelAnswer
{
    /// <summary>The other player has no character key here: nothing was asked.</summary>
    NotACharacter,
    /// <summary>The character asked itself: nothing was asked (Pets.SetHostile refuses the pair).</summary>
    Yourself,
    /// <summary>Asked; the duel starts when the other asks too.</summary>
    Asked,
    /// <summary>Both asked: declare the pair hostile now.</summary>
    On,
}

/// <summary>The duels characters asked for, and agreed to (tick thread).</summary>
internal sealed class Duels
{
    private readonly HashSet<(CharacterKey Asker, CharacterKey Other)> _asks = [];

    /// <summary><paramref name="me"/> asks <paramref name="other"/> for a duel.</summary>
    public DuelAnswer Ask(CharacterKey me, CharacterKey other)
    {
        if (other.IsNone || other.IsAccountOnly) return DuelAnswer.NotACharacter;
        if (other == me) return DuelAnswer.Yourself;
        _asks.Add((me, other));
        return _asks.Contains((other, me)) ? DuelAnswer.On : DuelAnswer.Asked;
    }

    /// <summary>Ends <paramref name="me"/>'s duels and asks, both ways. Returns the characters whose duel with
    /// <paramref name="me"/> was on: the declared pairs, to end with Pets.SetHostile(me, other, false).</summary>
    public List<CharacterKey> Peace(CharacterKey me)
    {
        var ended = _asks.Where(x => x.Asker == me && _asks.Contains((x.Other, me))).Select(x => x.Other).ToList();
        _asks.RemoveWhere(x => x.Asker == me || x.Other == me);
        return ended;
    }
}
