// SPDX-License-Identifier: MIT
// A lab server can also have joined players. Pin both identities: the bot's own
// join counter and the player's roster join step are different clocks.
#pragma once
#include <array>
#include "../../core/src/entity_stamp.h"
#include "services/kiln_attachments.h"
#include "services/kiln_labbot.h"
#include "services/kiln_playerstate.h"

namespace kw::attachments {
struct LabRider {
    uint32_t id{}, connection{}, peer{};
    uint64_t joined{}, bot_joined{}, in_game{};
    bool operator==(const LabRider&) const = default;
};

// A worker may only verify an issued identity against the any-thread bot snapshot.
// The full player input lookup is tick-only. Never replace an existing binding.
inline bool lab_rider(const KilnAttachmentKey& key, const KilnLabBotApi* bots, const KilnPlayerStateApi* input,
                      LabRider* binding = nullptr, bool worker = false) {
    if (!key.entity || !key.world || !key.player_session || !bots ||
        bots->header.size < offsetof(KilnLabBotApi, list) + sizeof(bots->list) || !bots->status || !bots->list)
        return false;
    KilnLabBotStatus status{};
    status.size = sizeof status;
    if (bots->status(&status) != KILN_OK || !status.available) return false;
    KilnPlayerInputSession session{};
    if (worker) {
        if (!binding || !binding->id) return false;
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
        const LabRider observed{row.id, session.connection, session.peer, session.joined_step,
                                row.joined_step, row.in_game_step};
        if (binding && binding->id) return *binding == observed;
        if (binding) *binding = observed;
        return true;
    }
    return false;
}
}  // namespace kw::attachments
