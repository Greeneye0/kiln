// SPDX-License-Identifier: MIT
#pragma once
#include "../../core/src/entity_stamp.h"
#include "services/kiln_players.h"

namespace kw::rider_identity {

enum class Identity { same, gone, unavailable };

// Who vouches for a rider's identity. A binding never changes source once admitted.
// player: a real player, the game's own player record (connection, machine and join step).
// lab: a kiln.labbot bot on a marked disposable lab; the bot roster as well as the player record.
enum class RiderSource : uint32_t { none = 0, player = 1, lab = 2 };

// The exact rider an attachment, a fall hold and a recovery were admitted for.
// A lab server can also have joined players. The bot's join counter and player roster
// join step are different clocks. Keep both for the whole lifetime of a recovery.
// id, bot_joined and in_game are 0 for the player source.
struct AdmittedRider {
    uint32_t id{}, connection{}, peer{};
    uint64_t joined{}, bot_joined{}, in_game{};
    RiderSource source{};
    bool bound() const { return source != RiderSource::none; }
    // A binding that can be pinned: a lab bot always has its bot ID and machine; a player has no bot fields.
    bool complete() const {
        if (!connection) return false;
        if (source == RiderSource::lab) return id && peer;
        return source == RiderSource::player && !id && !bot_joined && !in_game;
    }
    bool operator==(const AdmittedRider&) const = default;
};

// A failed roster read is not a disconnect. The fall book and the recovery slot
// must agree whether to retain the token without authorizing any work.
inline Identity player(const KilnApi* api, KilnEntity entity, uint64_t stamp) {
    constexpr char name[] = KILN_PLAYERS_SERVICE;
    const auto* roster = static_cast<const KilnPlayersApi*>(
        api->service({name, sizeof(name) - 1}, KILN_PLAYERS_VERSION));
    if (!roster || roster->header.size < offsetof(KilnPlayersApi, get) + sizeof(roster->get) || !roster->get)
        return Identity::unavailable;
    KilnPlayer current{};
    current.size = sizeof current;
    const auto rc = roster->get(entity, &current);
    if (rc == KILN_ERR_NOT_FOUND) return Identity::gone;
    if (rc != KILN_OK || !(current.flags & KILN_PLAYER_FROM_RECORDS) ||
        current.entity != entity || current.slot + 1 != entity || !current.handle) return Identity::unavailable;
    return current.state == KILN_PLAYER_IN_GAME && kiln::entitystamp::player(current.handle, current.joined_step) == stamp
        ? Identity::same : Identity::gone;
}

} // namespace kw::rider_identity
