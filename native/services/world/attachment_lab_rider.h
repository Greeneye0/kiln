// SPDX-License-Identifier: MIT
#pragma once
#include <array>
#include "rider_identity.h"
#include "services/kiln_attachments.h"
#include "services/kiln_labbot.h"
#include "services/kiln_playerstate.h"

namespace kw::attachments {
using rider_identity::AdmittedRider;
using rider_identity::RiderSource;
// The v1 table grows at the end. A rider needs only the prefix through input_session.
inline const KilnPlayerStateApi* rider_player_state(const KilnApi* api) {
    if (!api || !api->service) return nullptr;
    constexpr KilnStr name{KILN_PLAYERSTATE_SERVICE, sizeof(KILN_PLAYERSTATE_SERVICE) - 1};
    const auto* input = static_cast<const KilnPlayerStateApi*>(api->service(name, KILN_PLAYERSTATE_VERSION));
    return input && input->header.size >= sizeof(input->header) &&
           input->header.version == KILN_PLAYERSTATE_VERSION ? input : nullptr;
}

// The lab source of an admitted rider (attachment_rider.h): the exact kiln.labbot bot.
// Workers only check an issued binding against the bot snapshot. Input lookup is tick-only.
inline bool lab_rider(const KilnAttachmentKey& key, const KilnLabBotApi* bots, const KilnPlayerStateApi* input,
                      AdmittedRider* binding = nullptr, bool worker = false, bool* replaced = nullptr) {
    if (replaced) *replaced = false;
    // A binding never changes source: a rider admitted as a player is never checked against the bot roster.
    if (binding && binding->bound() && binding->source != RiderSource::lab) return false;
    if (!key.entity || !key.world || !key.player_session || !bots ||
        bots->header.size < offsetof(KilnLabBotApi, list) + sizeof(bots->list) || !bots->status || !bots->list)
        return false;
    KilnLabBotStatus status{};
    status.size = sizeof status;
    if (bots->status(&status) != KILN_OK || !status.available) return false;
    KilnPlayerInputSession session{};
    if (worker) {
        if (!binding || binding->source != RiderSource::lab || !binding->id) return false;
        session = {key.world, binding->joined, key.entity, binding->connection, binding->peer, 0};
    } else if (!input || input->header.size < offsetof(KilnPlayerStateApi, input_session) + sizeof(input->input_session) ||
               !input->input_session || input->input_session(key.entity, &session) != KILN_OK) return false;
    if (session.world_session != key.world || session.entity != key.entity || !session.connection ||
        !session.peer || (session.connection & 63u) != key.entity - 1 ||
        kiln::entitystamp::player(session.connection, session.joined_step) != key.player_session) return false;
    std::array<KilnLabBotInfo, KILN_LABBOT_MAX> list{};
    for (auto& row : list) row.size = sizeof row;
    uint32_t count = 0;
    if (bots->list(list.data(), static_cast<uint32_t>(list.size()), &count) != KILN_OK ||
        count > list.size()) return false;
    for (uint32_t i = 0; i < count; ++i) {
        const auto& row = list[i];
        if (row.phase != KILN_LABBOT_IN_GAME || row.entity != key.entity || row.slot != key.entity - 1 ||
            row.player != session.connection || row.machine != session.peer || !row.id ||
            !row.joined_step || row.in_game_step < row.joined_step) continue;
        const AdmittedRider observed{row.id, session.connection, session.peer, session.joined_step,
                                     row.joined_step, row.in_game_step, RiderSource::lab};
        if (binding && binding->bound()) {
            if (replaced) *replaced = *binding != observed;
            return *binding == observed;
        }
        if (binding) *binding = observed;
        return true;
    }
    // A successful complete roster distinguishes absence from a service or input outage.
    if (replaced) *replaced = true;
    return false;
}

// The v1 labbot table also grows at the end. Rider checks need only the prefix through list (48 B) or status (16 B).
inline const KilnLabBotApi* lab_bots(const KilnApi* api) {
    if (!api || !api->service) return nullptr;
    constexpr KilnStr name{KILN_LABBOT_SERVICE, sizeof(KILN_LABBOT_SERVICE) - 1};
    const auto* bots = static_cast<const KilnLabBotApi*>(api->service(name, KILN_LABBOT_VERSION));
    return bots && bots->header.size >= sizeof(bots->header) &&
           bots->header.version == KILN_LABBOT_VERSION ? bots : nullptr;
}
}  // namespace kw::attachments
