// SPDX-License-Identifier: MIT
// The admitted rider: who may be a mortal rider, and whether a bound rider is still exactly that one.
// Two sources (rider_identity::RiderSource): a real player (this file) and a kiln.labbot bot on a marked lab
// (attachment_lab_rider.h). Admission picks the source once; every later check asks only the bound source.
// docs/re/rider-recovery.md "Who may ride".
#pragma once
#include "attachment_lab_rider.h"
#include "services/kiln_players.h"

namespace kw::attachments {

// The sources that may admit a new rider now. kiln.world fixes `players` when it starts (kiln.json
// "riding": {"playerCarry": ...}, on by default) and `lab` per request (the lab marker at start and kiln.labbot
// available now). Neither matters for a rider that is already bound.
struct RiderAdmission {
    bool lab = false;
    bool players = false;
    bool any() const { return lab || players; }
};

// kiln.players' v1 prefix through get (any thread: the snapshot of the last Pre).
inline const KilnPlayersApi* rider_players(const KilnApi* api) {
    if (!api || !api->service) return nullptr;
    constexpr KilnStr name{KILN_PLAYERS_SERVICE, sizeof(KILN_PLAYERS_SERVICE) - 1};
    const auto* players = static_cast<const KilnPlayersApi*>(api->service(name, KILN_PLAYERS_VERSION));
    return players && players->header.size >= offsetof(KilnPlayersApi, get) + sizeof(players->get) &&
           players->header.version == KILN_PLAYERS_VERSION && players->get ? players : nullptr;
}

// The player source: the game's own player record for the key's slot.
// Tick thread: the server's live input session (kiln.playerstate, which reads the raw record: InGame, same handle,
// entity and account as the roster) must match the key's world, entity, slot and player stamp, and the roster snapshot
// must show the same in-game record. Worker (worker = true, the write inside the step): the binding's own handles must
// reproduce the key's stamp and slot, and the any-thread roster snapshot must still show that record; the tick-only
// input table is not called. A bound rider also needs the same connection, machine and join step it was admitted with.
// replaced: a complete read showed another (or no) player in the slot, as opposed to a service or input outage.
inline bool player_rider(const KilnAttachmentKey& key, const KilnPlayersApi* players, const KilnPlayerStateApi* input,
                         AdmittedRider* binding = nullptr, bool worker = false, bool* replaced = nullptr) {
    if (replaced) *replaced = false;
    if (binding && binding->bound() && binding->source != RiderSource::player) return false;
    if (!key.entity || key.entity > kiln::entitystamp::kMaxPlayerId || !key.world || !key.player_session || !players)
        return false;
    KilnPlayerInputSession session{};
    if (worker) {
        if (!binding || binding->source != RiderSource::player || !binding->complete()) return false;
        session = {key.world, binding->joined, key.entity, binding->connection, binding->peer, 0};
    } else if (!input || input->header.size < offsetof(KilnPlayerStateApi, input_session) + sizeof(input->input_session) ||
               !input->input_session) {
        return false;
    } else {
        const auto rc = input->input_session(key.entity, &session);
        if (rc == KILN_ERR_NOT_FOUND) {
            // The slot holds no in-game player record now: the admitted player left (or never was in game).
            if (replaced) *replaced = true;
            return false;
        }
        if (rc != KILN_OK) return false;
    }
    if (session.world_session != key.world || session.entity != key.entity || !session.connection ||
        (session.connection & 63u) != key.entity - 1) return false;
    if (kiln::entitystamp::player(session.connection, session.joined_step) != key.player_session) {
        // The same slot, but another join (a reconnect or another player): never the admitted session.
        if (replaced) *replaced = true;
        return false;
    }
    KilnPlayer record{};
    record.size = sizeof record;
    const auto found = players->get(key.entity, &record);
    if (found == KILN_ERR_NOT_FOUND) {
        if (replaced) *replaced = true;
        return false;
    }
    if (found != KILN_OK || !(record.flags & KILN_PLAYER_FROM_RECORDS) || record.entity != key.entity ||
        record.slot + 1 != key.entity) return false;
    if (record.state != KILN_PLAYER_IN_GAME || record.handle != session.connection ||
        record.joined_step != session.joined_step) {
        if (replaced) *replaced = true;
        return false;
    }
    const AdmittedRider observed{0, session.connection, session.peer, session.joined_step, 0, 0, RiderSource::player};
    if (binding && binding->bound()) {
        if (replaced) *replaced = *binding != observed;
        return *binding == observed;
    }
    if (binding) *binding = observed;
    return true;
}

// Whether kiln.labbot lists a live bot (connecting through leaving) in the key's slot: 1 yes, 0 no, -1 the roster could
// not be read. A bot that left or failed keeps its row until the slot is reused; it no longer holds the slot.
inline int lab_lists(const KilnAttachmentKey& key, const KilnLabBotApi* bots) {
    if (!bots || bots->header.size < offsetof(KilnLabBotApi, list) + sizeof(bots->list) || !bots->list) return -1;
    std::array<KilnLabBotInfo, KILN_LABBOT_MAX> list{};
    for (auto& row : list) row.size = sizeof row;
    uint32_t count = 0;
    if (bots->list(list.data(), static_cast<uint32_t>(list.size()), &count) != KILN_OK || count > list.size()) return -1;
    for (uint32_t i = 0; i < count; ++i)
        if ((list[i].entity == key.entity || list[i].slot + 1 == key.entity) &&
            list[i].phase >= KILN_LABBOT_CONNECTING && list[i].phase <= KILN_LABBOT_LEAVING) return 1;
    return 0;
}

// An admitted rider. Bound: only its own source answers. Unbound (admission): the lab source first when it is open;
// a complete bot roster without this bot moves on to the player source when that is open, while a roster or input
// outage refuses (it never falls through to the other source). On an open lab a slot kiln.labbot lists
// by a live bot is admitted only as the exact lab rider. The binding is written only on success.
inline bool admitted_rider(const KilnAttachmentKey& key, RiderAdmission open, const KilnLabBotApi* bots,
                           const KilnPlayersApi* players, const KilnPlayerStateApi* input, AdmittedRider* binding,
                           bool worker = false, bool* replaced = nullptr) {
    if (replaced) *replaced = false;
    if (!binding) return false;
    if (binding->bound()) {
        if (!binding->complete()) return false;
        return binding->source == RiderSource::lab
            ? lab_rider(key, bots, input, binding, worker, replaced)
            : player_rider(key, players, input, binding, worker, replaced);
    }
    // Admission is a tick-thread decision: a worker only ever checks a bound rider.
    if (worker || !open.any()) return false;
    if (open.lab) {
        AdmittedRider bot{};
        bool absent = false;
        if (lab_rider(key, bots, input, &bot, false, &absent)) {
            if (!bot.complete()) return false;
            *binding = bot;
            return true;
        }
        if (!absent || lab_lists(key, bots) != 0) return false;
    }
    if (!open.players) return false;
    AdmittedRider player{};
    if (!player_rider(key, players, input, &player, false, replaced) || !player.complete()) return false;
    *binding = player;
    return true;
}

}  // namespace kw::attachments
