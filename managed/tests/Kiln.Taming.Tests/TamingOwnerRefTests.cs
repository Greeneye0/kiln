// SPDX-License-Identifier: MIT
// A PlayerRef with a session entity names that player, not whoever has the slot now: a mod that kept Alice's ref (slot 3)
// and calls Taming.Begin after Alice left and Bob joined slot 3 must not start an attempt that Bob pays for and Bob's
// character gets the pet of. The slot's player counts when it is the same session (serial) or, without a serial, the same
// person; else the person is looked for wherever they are.
using Kiln;
using Xunit;

namespace Kiln.TamingTests;

public sealed class TamingOwnerRefTests
{
    private static readonly EntityId Slot3 = new(3);
    private static readonly Player Bob = new() { Entity = Slot3, SteamId = 222, State = PlayerState.InGame };
    private static readonly Player AliceElsewhere = new() { Entity = new EntityId(5), SteamId = 111, State = PlayerState.InGame };

    private static Player? Named(PlayerRef r, Player? inSlot, Player? person, ulong slotSerial) =>
        GameTamingWorld.NamedPlayer(r, _ => inSlot, _ => person, _ => slotSerial, _ => Guid.Empty);

    [Fact]
    public void A_ref_of_an_earlier_session_is_never_the_slots_new_player()
    {
        var alice = new PlayerRef(111, Guid.Empty, new EntityRef(Slot3, 40));
        Assert.Null(Named(alice, Bob, null, 41));                       // Alice is gone: offline, not Bob
        Assert.Same(AliceElsewhere, Named(alice, Bob, AliceElsewhere, 41));  // Alice is back in another slot: her
        Assert.Same(Bob, Named(new PlayerRef(222, Guid.Empty, new EntityRef(Slot3, 41)), Bob, null, 41));
    }

    [Fact]
    public void Without_a_serial_the_slots_player_must_be_the_same_person()
    {
        Assert.Null(Named(new PlayerRef(111, Guid.Empty, new EntityRef(Slot3, 0)), Bob, null, 0));
        Assert.Same(Bob, Named(new PlayerRef(222, Guid.Empty, new EntityRef(Slot3, 0)), Bob, null, 0));
        // a ref that names only an entity: the slot's player, as before (nothing to tell them apart by)
        Assert.Same(Bob, Named(new PlayerRef(0, Guid.Empty, new EntityRef(Slot3, 0)), Bob, null, 0));
    }

    [Fact]
    public void Unknown_character_ids_do_not_identify_a_player_and_a_reused_stamp_cannot_override_an_account()
    {
        Assert.Null(Named(new PlayerRef(111, Guid.Empty, new EntityRef(Slot3, 0)), Bob with { SteamId = 0 }, null, 0));
        Assert.Null(Named(new PlayerRef(111, Guid.Empty, new EntityRef(Slot3, 41)), Bob, null, 41));
        Assert.Null(Named(new PlayerRef(222, Guid.Empty, new EntityRef(Slot3, 41)), Bob with { State = PlayerState.Leaving }, null, 41));
    }

    [Fact]
    public void A_ref_without_an_entity_is_looked_for_by_the_person()
    {
        Assert.Same(AliceElsewhere, Named(new PlayerRef(111, Guid.Empty, EntityRef.None), Bob, AliceElsewhere, 0));
    }
}
