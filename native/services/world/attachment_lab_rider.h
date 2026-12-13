// SPDX-License-Identifier: MIT
// Tick thread only. A lab server can also have joined players. Match the current
// roster connection, machine and world before allowing a bot-only rider operation.
#pragma once
#include <array>
#include "../../core/src/entity_stamp.h"
#include "services/kiln_attachments.h"
#include "services/kiln_labbot.h"
#include "services/kiln_playerstate.h"

namespace kw::attachments {
inline bool lab_rider(const KilnAttachmentKey& key, const KilnLabBotApi* bots, const KilnPlayerStateApi* input) {
    if (!key.entity || !key.world || !key.player_session ||
        !bots || bots->header.size < offsetof(KilnLabBotApi, list) + sizeof(bots->list) ||
        !bots->status || !bots->list || !input ||
        input->header.size < offsetof(KilnPlayerStateApi, input_session) + sizeof(input->input_session) ||
        !input->input_session) return false;
    KilnLabBotStatus status{};
    status.size = sizeof status;
    KilnPlayerInputSession session{};
    if (bots->status(&status) != KILN_OK || !status.available ||
        input->input_session(key.entity, &session) != KILN_OK || session.world_session != key.world ||
        session.entity != key.entity || !session.connection || !session.peer ||
        kiln::entitystamp::player(session.connection, session.joined_step) != key.player_session) return false;
    std::array<KilnLabBotInfo, KILN_LABBOT_MAX> list{};
    for (auto& row : list) row.size = sizeof row;
    uint32_t count = 0;
    if (bots->list(list.data(), static_cast<uint32_t>(list.size()), &count) != KILN_OK ||
        count > list.size()) return false;
    for (uint32_t i = 0; i < count; ++i) {
        const auto& row = list[i];
        if (row.phase == KILN_LABBOT_IN_GAME && row.entity == key.entity && row.slot == key.entity - 1 &&
            row.player == session.connection && row.machine == session.peer) return true;
    }
    return false;
}
}  // namespace kw::attachments
