// SPDX-License-Identifier: MIT
// PetsSample's duel rule (/pet duel, /pet peace): a duel is on only when two characters both asked. A player who asks
// themselves, or a player with no character key, asks nothing: Pets.SetHostile refuses such a pair, and an ask kept for it
// made every later /pet peace of that player throw before ending their other duels.
using Kiln;
using PetsSample;
using Xunit;

namespace Kiln.PetsTests;

public sealed class DuelsTests
{
    private static readonly CharacterKey A = new(0xA, new Guid("aaaaaaaa-0000-0000-0000-00000000000a"));
    private static readonly CharacterKey B = new(0xB, new Guid("bbbbbbbb-0000-0000-0000-00000000000b"));
    private static readonly CharacterKey C = new(0xC, new Guid("cccccccc-0000-0000-0000-00000000000c"));

    [Fact]
    public void A_duel_with_yourself_or_with_no_character_is_never_asked_and_peace_never_ends_it()
    {
        var d = new Duels();
        Assert.Equal(DuelAnswer.Yourself, d.Ask(A, A));
        Assert.Equal(DuelAnswer.NotACharacter, d.Ask(A, CharacterKey.None));
        Assert.Equal(DuelAnswer.NotACharacter, d.Ask(A, new CharacterKey(0xD, Guid.Empty)));  // account only
        Assert.Empty(d.Peace(A));
    }

    [Fact]
    public void A_duel_is_on_when_both_asked_and_peace_ends_only_the_ones_that_were_on()
    {
        var d = new Duels();
        Assert.Equal(DuelAnswer.Asked, d.Ask(A, B));
        Assert.Equal(DuelAnswer.On, d.Ask(B, A));
        Assert.Equal(DuelAnswer.Asked, d.Ask(A, C));  // C never agreed: no pair was declared
        Assert.Equal([B], d.Peace(A));
        Assert.Equal(DuelAnswer.Asked, d.Ask(B, A));  // after the peace, a duel starts over
    }
}
