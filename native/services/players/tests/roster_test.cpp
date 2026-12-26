// SPDX-License-Identifier: MIT
// Same slot, handle, name and entity throughout. A changed account or peer must end the old session.
#include "services/kiln_players.h"
#include "../log_tracker.h"
#include <atomic>
#include <cassert>
#include <mutex>

using kiln::players::LogTracker;
#include "roster.inc"

static std::vector<KilnPlayerEvent> scan(uint64_t step, uint32_t peer, uint64_t account, uint64_t steam = 0) {
    std::array<uint32_t, LogTracker::kSlots> peers{};
    peers[0] = peer;
    std::vector<KilnPlayer> now(1);
    auto& player = now.front();
    player.size = sizeof player;
    player.state = KILN_PLAYER_IN_GAME;
    player.handle = 64;
    player.entity = 1;
    player.name[0] = 'A';
    player.name_len = 1;
    player.account_id = account;
    player.steam_id = steam;
    if (steam) player.flags |= KILN_PLAYER_HAS_STEAM_ID;
    const bool layout_ok = true;
#include "roster_diff.inc"
    return fired;
}

int main() {
    const auto first = scan(1, 128, 0);
    assert(first.size() == 1 && first[0].kind == KILN_PLAYER_JOINED);
    assert(scan(2, 128, 7).empty());
    assert(scan(3, 128, 0).empty());
    assert(g_snapshot.front().joined_step == 1);
    const auto replaced = scan(4, 128, 8);
    assert(replaced.size() == 2 && replaced[0].kind == KILN_PLAYER_LEFT && replaced[0].player.joined_step == 1);
    assert(replaced[1].kind == KILN_PLAYER_JOINED && replaced[1].player.joined_step == 4);
    assert(g_snapshot.front().joined_step == 4 && scan(5, 128, 8).empty());
    const auto reconnected = scan(6, 192, 8);
    assert(reconnected.size() == 2 && reconnected[0].kind == KILN_PLAYER_LEFT && reconnected[0].player.joined_step == 4);
    assert(reconnected[1].kind == KILN_PLAYER_JOINED && reconnected[1].player.joined_step == 6);
    assert(g_snapshot.front().joined_step == 6);
    // The log frees its slot a moment before the record goes: the player leaves with the Steam id they had (kiln#465).
    const auto known = scan(7, 256, 8, 41);
    assert(known.size() == 2 && known[0].player.steam_id == 0 && known[1].player.steam_id == 41);
    assert(scan(8, 256, 8).empty() && g_snapshot.front().steam_id == 41);
    assert(g_snapshot.front().flags & KILN_PLAYER_HAS_STEAM_ID);
    const auto next = scan(9, 320, 9, 42);
    assert(next.size() == 2 && next[0].kind == KILN_PLAYER_LEFT && next[0].player.steam_id == 41);
    assert(next[1].kind == KILN_PLAYER_JOINED && next[1].player.steam_id == 42);
    // A Steam id that comes a moment after the join is kept as well, and never goes over to the next session.
    assert(scan(10, 384, 10).size() == 2 && g_snapshot.front().steam_id == 0);
    assert(scan(11, 384, 10, 43).empty() && scan(12, 384, 10).empty() && g_snapshot.front().steam_id == 43);
    assert(scan(13, 448, 11).size() == 2 && g_snapshot.front().steam_id == 0);
}
