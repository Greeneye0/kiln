// SPDX-License-Identifier: MIT
// Merged buff reading for kiln.playerstate: the game's physical BuffContainer arrays plus a player's expanded bank rows
// from kiln.internal.buff_room v1 (since 0.2.0-dev.33.38). Pure header so both playerstate.cpp and Linux host tests
// execute the exact same merge logic.
#pragma once

#include <algorithm>
#include <cstdint>

#include "kiln_playerstate.h"
#include "services/kiln_buff_room.h"

namespace kiln::playerstate {

struct BuffGroupSpan {
    int64_t off = -1;
    uint32_t count = 0;
    uint32_t slot = 0;
};

inline const KilnBuffRoomV1* valid_buff_room(const void* raw) {
    const auto* s = static_cast<const KilnBuffRoomV1*>(raw);
    return s && s->version == KILN_BUFF_ROOM_VERSION && s->size >= sizeof(KilnBuffRoomV1) && s->rows ? s : nullptr;
}

// Adds the player's occupied bank rows (from kiln.internal.buff_room) to the stock Buff group count.
// Leaves the count untouched when the room is missing, inactive, or the entity is not a player.
inline uint8_t add_bank_buff_count(KilnEntity e, uint8_t stock_count, const KilnBuffRoomV1* room) {
    if (!room || !room->rows) return stock_count;
    uint32_t bank_n = 0;
    if (room->rows(e, nullptr, 0, &bank_n) != KILN_OK || bank_n == 0) return stock_count;
    const uint32_t total = static_cast<uint32_t>(stock_count) + bank_n;
    return static_cast<uint8_t>(total > 255u ? 255u : total);
}

// Reads all five BuffContainer groups in order: Food (0..3), Buff window (0..15) followed by Buff bank (16..127) on
// the server world, Debuff (0..15), Rested (0), TerrainDebuff (0). Preserves count-only (cap 0 / out null) and
// short-buffer (KILN_ERR_BUFFER_TOO_SMALL with full *count) contracts.
// copy_slot(int64_t byte_offset, uint32_t rec[3]) -> bool
// fill_net(uint32_t buff_entity, KilnPlayerBuff* row) -> void
template <typename CopySlotFn, typename FillNetFn>
KilnResult read_merged_buffs(KilnEntity e, bool is_server, const KilnBuffRoomV1* room,
                             const BuffGroupSpan (&groups)[5], CopySlotFn&& copy_slot, FillNetFn&& fill_net,
                             KilnPlayerBuff* out, uint32_t capacity, uint32_t* count) {
    uint32_t n = 0;
    auto emit = [&](uint32_t entity, uint32_t type, uint32_t slot, uint32_t cleansed, uint32_t index) {
        if (out && n < capacity) {
            KilnPlayerBuff& b = out[n];
            b = KilnPlayerBuff{};
            b.id = type;
            b.entity = entity;
            b.slot = slot;
            b.cleansed = cleansed;
            b.index = index;
            if (entity) fill_net(entity, &b);
        }
        ++n;
    };

    for (const BuffGroupSpan& g : groups) {
        if (g.off >= 0) {
            for (uint32_t i = 0; i < g.count; ++i) {
                uint32_t rec[3] = {};
                if (!copy_slot(g.off + static_cast<int64_t>(i) * 12, rec) || !rec[1]) continue;
                emit(rec[0], rec[1], g.slot, rec[2] & 0xFFu, i);
            }
        }
        // Append expanded bank rows immediately after the physical Buff window (slot 1), server world only.
        if (g.slot == 1 && is_server && room && room->rows) {
            KilnBuffRoomRow bank[KILN_BUFF_ROOM_BANK]{};
            uint32_t bn = 0;
            if (room->rows(e, bank, KILN_BUFF_ROOM_BANK, &bn) == KILN_OK && bn > 0) {
                const uint32_t take = bn < KILN_BUFF_ROOM_BANK ? bn : KILN_BUFF_ROOM_BANK;
                for (uint32_t i = 0; i < take; ++i) {
                    if (!bank[i].type) continue;
                    emit(bank[i].entity, bank[i].type, 1u, bank[i].state & 0xFFu, bank[i].index);
                }
            }
        }
    }

    *count = n;
    return out && n > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

}  // namespace kiln::playerstate
