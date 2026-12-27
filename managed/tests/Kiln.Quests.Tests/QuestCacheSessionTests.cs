// SPDX-License-Identifier: MIT
// WorldProgressPump's journal cache: one per player entity, and a player entity is a slot (slot + 1). A cache taken in another
// session of the slot is dropped, or the next player in it is compared with the last one's quests (QuestStatusChangedEvents
// for quests they never did, which can pay out a mod's rewards).
using Xunit;

namespace Kiln.QuestsTests;

public sealed class QuestCacheSessionTests
{
    private static readonly EntityId Slot0 = new(1), Slot1 = new(2);

    private static Player InGame(EntityId e, uint handle, ulong joined) =>
        new() { Entity = e, Handle = handle, JoinedStep = joined, State = PlayerState.InGame };

    [Fact]
    public void A_cache_of_another_session_of_the_slot_or_of_a_player_gone_is_dropped()
    {
        var cached = new[] { (Slot0, (0x41u, 100UL)), (Slot1, (0x42u, 120UL)), (new EntityId(3), (0x43u, 130UL)) };
        // slot 0: someone else now (another handle and join); slot 1: the same session; entity 3: left
        var players = new[] { InGame(Slot0, 0x81, 9000), InGame(Slot1, 0x42, 120) };
        Assert.Equal([Slot0, new EntityId(3)], WorldProgressPump.StaleQuestCaches(cached, players));
    }

    [Fact]
    public void A_player_still_joining_or_leaving_has_no_cache_kept()
    {
        var cached = new[] { (Slot0, (0x41u, 100UL)) };
        var players = new[] { InGame(Slot0, 0x41, 100) with { State = PlayerState.Joining } };
        Assert.Equal([Slot0], WorldProgressPump.StaleQuestCaches(cached, players));
    }
}
