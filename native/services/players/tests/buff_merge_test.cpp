// SPDX-License-Identifier: MIT
// Host test for kiln.playerstate's merged buff reader and count logic against a fake KilnBuffRoomV1 (no game, no Wine).
#include <array>
#include <cassert>
#include <cstring>
#include <unordered_map>
#include <vector>

#include "../buff_merge.h"

namespace {

using namespace kiln::playerstate;

struct FakeContainer {
    // Byte-exact layout offsets of keen::ecs::BuffContainer (472 bytes).
    uint8_t bytes[472] = {};
    void set_slot(int64_t base, uint32_t idx, uint32_t entity, uint32_t type, uint32_t state) {
        const uint32_t rec[3] = {entity, type, state};
        std::memcpy(bytes + base + idx * 12, rec, sizeof rec);
    }
};

constexpr BuffGroupSpan kGroups[5] = {
    {0x00, 4, 0},    // Food
    {0x30, 16, 1},   // Buff window
    {0xF0, 16, 2},   // Debuff
    {0x1B0, 1, 3},   // Rested
    {0x1BC, 1, 4},   // TerrainDebuff
};

struct FakeRoom {
    int32_t rc = KILN_OK;
    std::unordered_map<uint32_t, std::vector<KilnBuffRoomRow>> rows;
    int calls = 0;
};
FakeRoom* g_room = nullptr;

int32_t fake_rows(uint32_t player, KilnBuffRoomRow* out, uint32_t cap, uint32_t* count) {
    ++g_room->calls;
    if (!count) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    if (g_room->rc != KILN_OK) return g_room->rc;
    const auto it = g_room->rows.find(player);
    if (it == g_room->rows.end()) return KILN_ERR_NOT_FOUND;
    const auto& list = it->second;
    *count = static_cast<uint32_t>(list.size());
    if (out && cap > 0) {
        const uint32_t n = std::min<uint32_t>(cap, static_cast<uint32_t>(list.size()));
        for (uint32_t i = 0; i < n; ++i) out[i] = list[i];
    }
    return KILN_OK;
}

struct NetInfo {
    int64_t life_ns = 0, end_ns = 0;
    uint32_t level = 0;
};

}  // namespace

int main() {
    FakeRoom state;
    g_room = &state;
    KilnBuffRoomV1 room{sizeof(KilnBuffRoomV1), KILN_BUFF_ROOM_VERSION, &fake_rows, nullptr, nullptr, nullptr};

    // Validation checks.
    assert(valid_buff_room(&room) == &room);
    assert(valid_buff_room(nullptr) == nullptr);
    KilnBuffRoomV1 bad_ver = room;
    bad_ver.version = 2;
    assert(valid_buff_room(&bad_ver) == nullptr);
    KilnBuffRoomV1 short_tbl = room;
    short_tbl.size = sizeof(KilnBuffRoomV1) - 1;
    assert(valid_buff_room(&short_tbl) == nullptr);

    // Populate a container with all 5 stock groups populated (4 + 16 + 16 + 1 + 1 = 38 rows).
    FakeContainer c;
    std::unordered_map<uint32_t, NetInfo> net;
    for (uint32_t i = 0; i < 4; ++i) {
        c.set_slot(0x00, i, 100 + i, 0x1000 + i, 0);
        net[100 + i] = {1000 + i, 2000 + i, 1};
    }
    for (uint32_t i = 0; i < 16; ++i) {
        c.set_slot(0x30, i, 200 + i, 0x2000 + i, i == 3 ? 0x101u : 0u);  // state & 0xFF = cleansed
        net[200 + i] = {3000 + i, 4000 + i, 2 + i};
    }
    for (uint32_t i = 0; i < 16; ++i) {
        c.set_slot(0xF0, i, 400 + i, 0x3000 + i, 0);
        net[400 + i] = {5000 + i, 6000 + i, 3};
    }
    c.set_slot(0x1B0, 0, 500, 0x4000, 0);
    net[500] = {7000, 8000, 4};
    c.set_slot(0x1BC, 0, 501, 0x5000, 0);
    net[501] = {9000, 10000, 5};

    auto copy_slot = [&](int64_t off, uint32_t rec[3]) -> bool {
        if (off < 0 || off + 12 > static_cast<int64_t>(sizeof c.bytes)) return false;
        std::memcpy(rec, c.bytes + off, 12);
        return true;
    };
    auto fill_net = [&](uint32_t entity, KilnPlayerBuff* b) {
        if (const auto it = net.find(entity); it != net.end()) {
            b->life_ns = it->second.life_ns;
            b->end_ns = it->second.end_ns;
            b->level = it->second.level;
        }
    };

    // 1. Baseline without room, with room inactive (UNAVAILABLE), non-player (NOT_FOUND), or empty bank -> bit-identical.
    KilnPlayerBuff base[40]{};
    uint32_t base_n = 0;
    assert(read_merged_buffs(7, true, nullptr, kGroups, copy_slot, fill_net, base, 40, &base_n) == KILN_OK);
    assert(base_n == 38);
    assert(base[4 + 3].cleansed == 1);  // state 0x101 -> & 0xFF == 1

    state.rc = KILN_ERR_UNAVAILABLE;
    KilnPlayerBuff inactive[40]{};
    uint32_t inactive_n = 0;
    assert(read_merged_buffs(7, true, &room, kGroups, copy_slot, fill_net, inactive, 40, &inactive_n) == KILN_OK);
    assert(inactive_n == 38 && std::memcmp(base, inactive, sizeof base) == 0);
    assert(add_bank_buff_count(7, 16, &room) == 16);

    state.rc = KILN_OK;  // player 7 not in rows -> NOT_FOUND
    KilnPlayerBuff npc[40]{};
    uint32_t npc_n = 0;
    assert(read_merged_buffs(7, true, &room, kGroups, copy_slot, fill_net, npc, 40, &npc_n) == KILN_OK);
    assert(npc_n == 38 && std::memcmp(base, npc, sizeof base) == 0);
    assert(add_bank_buff_count(7, 16, &room) == 16);

    state.rows[7] = {};  // empty bank
    KilnPlayerBuff empty[40]{};
    uint32_t empty_n = 0;
    assert(read_merged_buffs(7, true, &room, kGroups, copy_slot, fill_net, empty, 40, &empty_n) == KILN_OK);
    assert(empty_n == 38 && std::memcmp(base, empty, sizeof base) == 0);
    assert(add_bank_buff_count(7, 16, &room) == 16);

    // 2. Full 112-row bank -> 4 + 16 + 112 + 16 + 1 + 1 = 150 rows in exact group order.
    std::vector<KilnBuffRoomRow> bank;
    bank.reserve(KILN_BUFF_ROOM_BANK);
    for (uint32_t i = 0; i < KILN_BUFF_ROOM_BANK; ++i) {
        const uint32_t ent = (i == 50) ? 0u : (1000u + i);  // include a partial row (type without entity)
        const uint32_t st = (i == 10) ? 0x201u : 0u;        // pending cleanse in bank
        bank.push_back(KilnBuffRoomRow{ent, 0xA000u + i, st, 16u + i});
        if (ent) net[ent] = {20000 + i, 30000 + i, 10 + i};
    }
    state.rows[7] = bank;

    // Count-only (out == nullptr, cap == 0) returns KILN_OK and full count 150.
    uint32_t total = 0;
    assert(read_merged_buffs(7, true, &room, kGroups, copy_slot, fill_net, nullptr, 0, &total) == KILN_OK);
    assert(total == 150);

    // Full read at cap == 150.
    KilnPlayerBuff all[150]{};
    uint32_t got = 0;
    assert(read_merged_buffs(7, true, &room, kGroups, copy_slot, fill_net, all, 150, &got) == KILN_OK);
    assert(got == 150);
    // Order check: Food[0..3], Buff window[4..19], Buff bank[20..131], Debuff[132..147], Rested[148], Terrain[149].
    assert(all[0].slot == 0 && all[0].index == 0 && all[3].slot == 0 && all[3].index == 3);
    assert(all[4].slot == 1 && all[4].index == 0 && all[19].slot == 1 && all[19].index == 15);
    assert(all[20].slot == 1 && all[20].index == 16 && all[20].id == 0xA000u && all[20].entity == 1000u &&
           all[20].life_ns == 20000 && all[20].end_ns == 30000 && all[20].level == 10);
    assert(all[20 + 10].cleansed == 1);
    assert(all[20 + 50].entity == 0 && all[20 + 50].id == 0xA000u + 50 && all[20 + 50].end_ns == 0);
    assert(all[131].slot == 1 && all[131].index == 127 && all[131].id == 0xA000u + 111 && all[131].entity == 1111u);
    assert(all[132].slot == 2 && all[132].index == 0 && all[147].slot == 2 && all[147].index == 15);
    assert(all[148].slot == 3 && all[148].index == 0 && all[148].id == 0x4000u);
    assert(all[149].slot == 4 && all[149].index == 0 && all[149].id == 0x5000u);

    // Short buffers: cap 0 (with non-null out), 1, 40, 149 all return BUFFER_TOO_SMALL with full count 150.
    for (uint32_t cap : {0u, 1u, 40u, 149u}) {
        KilnPlayerBuff partial[150]{};
        uint32_t pn = 0;
        assert(read_merged_buffs(7, true, &room, kGroups, copy_slot, fill_net, partial, cap, &pn) == KILN_ERR_BUFFER_TOO_SMALL);
        assert(pn == 150);
        for (uint32_t i = 0; i < cap; ++i)
            assert(std::memcmp(&partial[i], &all[i], sizeof(KilnPlayerBuff)) == 0);
    }

    // 3. Client world never queries kiln.internal.buff_room.
    const int calls_before = state.calls;
    KilnPlayerBuff cli[40]{};
    uint32_t cli_n = 0;
    assert(read_merged_buffs(7, false, &room, kGroups, copy_slot, fill_net, cli, 40, &cli_n) == KILN_OK);
    assert(cli_n == 38 && state.calls == calls_before);

    // 4. Buff count merge for KilnPlayerSnapshot.buffs.
    assert(add_bank_buff_count(7, 16, &room) == 128);
    assert(add_bank_buff_count(7, 200, &room) == 255);  // clamped at uint8 max
    assert(add_bank_buff_count(7, 15, nullptr) == 15);

    return 0;
}
