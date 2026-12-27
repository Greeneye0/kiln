// SPDX-License-Identifier: MIT
// Host test for kiln.creatures' merged buff reads and >12-buff rule snapshots against a fake KilnBuffRoomV1.
#include <cassert>
#include <cstdarg>
#include <cstring>
#include <unordered_map>
#include <vector>

#include "services/game_functions_core.h"
#include "../rules.cpp"

namespace {

struct FakeBuffContainer {
    uint8_t bytes[472] = {};
    void set(int64_t off, uint32_t idx, uint32_t entity, uint32_t type, uint8_t cleansed) {
        std::memcpy(bytes + off + idx * 12, &entity, 4);
        std::memcpy(bytes + off + idx * 12 + 4, &type, 4);
        bytes[off + idx * 12 + 8] = cleansed;
    }
};

std::unordered_map<KilnEntity, FakeBuffContainer> g_containers;
std::unordered_map<uint32_t, std::vector<KilnBuffRoomRow>> g_bank;
int32_t g_room_rc = KILN_OK;
bool g_serve_room = true;
uint32_t g_ctx_entity_id = 0;

int32_t fake_room_rows(uint32_t player, KilnBuffRoomRow* out, uint32_t cap, uint32_t* count) {
    if (!count) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    if (g_room_rc != KILN_OK) return g_room_rc;
    const auto it = g_bank.find(player);
    if (it == g_bank.end()) return KILN_ERR_NOT_FOUND;
    *count = static_cast<uint32_t>(it->second.size());
    if (out && cap > 0) {
        const uint32_t n = std::min<uint32_t>(cap, static_cast<uint32_t>(it->second.size()));
        for (uint32_t i = 0; i < n; ++i) out[i] = it->second[i];
    }
    return KILN_OK;
}

KilnBuffRoomV1 g_fake_room{sizeof(KilnBuffRoomV1), KILN_BUFF_ROOM_VERSION, &fake_room_rows, nullptr, nullptr, nullptr};

}  // namespace

namespace kcr {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint64_t g_step = 1;
Layout L;
Fns fn;
Features F;
ArsenalLayout AL;
void logf(int, const char*, ...) {}
bool on_tick() { return true; }
uintptr_t world() { return 0x1000; }
bool entity_exists(KilnEntity) { return true; }
void* component(KilnEntity e, uint32_t hash, uint32_t* size) {
    if (hash != kBuffContainer) return nullptr;
    const auto it = g_containers.find(e);
    if (it == g_containers.end()) return nullptr;
    if (size) *size = sizeof(it->second.bytes);
    return it->second.bytes;
}
bool seh_read(const void*, void*, size_t) { return false; }
bool seh_write(void*, const void*, size_t) { return false; }
bool seh_current_entity(void*, uint32_t* out) {
    *out = g_ctx_entity_id;
    return g_ctx_entity_id != 0;
}
RuleUses arsenal_uses() {
    RuleUses u{};
    u.buffs = true;
    return u;
}
void brains_stop_walker(KilnEntity) {}
}  // namespace kcr

int main() {
    using namespace kcr;
    KilnApi api{};
    api.size = sizeof api;
    api.service = [](KilnStr name, uint32_t ver) -> const void* {
        if (g_serve_room && name.ptr && std::string_view(name.ptr, name.len) == KILN_BUFF_ROOM_SERVICE &&
            ver == KILN_BUFF_ROOM_VERSION)
            return &g_fake_room;
        return nullptr;
    };
    g_api = &api;
    L.ctx_program = 0;
    // Set up the standard BuffContainer layout offsets (+4 is typeId, +8 is cleansed -> delta 4).
    g_buff_stride = 12;
    g_buff_cleansed = 4;
    g_buff_lists[0] = {0x00 + 4, 4};    // foodBuffs
    g_buff_lists[1] = {0x30 + 4, 16};   // genericBuffs
    g_buff_lists[2] = {0xF0 + 4, 16};   // genericDebuffs
    g_buff_lists[3] = {0x1B0 + 4, 1};   // restedBuff
    g_buff_lists[4] = {0x1BC + 4, 1};   // terrainDebuff

    // Entity 10: 16 physical buffs (one cleansed) + 112 bank buffs (one cleansed) + 4 food + 16 debuff + 1 rested + 1 terrain.
    FakeBuffContainer& c10 = g_containers[10];
    for (uint32_t i = 0; i < 4; ++i) c10.set(0x00, i, 100 + i, 0x1000 + i, 0);
    for (uint32_t i = 0; i < 16; ++i) c10.set(0x30, i, 200 + i, 0x2000 + i, i == 5 ? 1 : 0);
    for (uint32_t i = 0; i < 16; ++i) c10.set(0xF0, i, 400 + i, 0x3000 + i, 0);
    c10.set(0x1B0, 0, 500, 0x4000, 0);
    c10.set(0x1BC, 0, 501, 0x5000, 0);

    std::vector<KilnBuffRoomRow> bank10;
    for (uint32_t i = 0; i < KILN_BUFF_ROOM_BANK; ++i)
        bank10.push_back(KilnBuffRoomRow{1000 + i, 0xA000 + i, i == 7 ? 0x101u : 0u, 16 + i});
    g_bank[10] = bank10;

    // Entity 20 (creature, not in g_bank -> NOT_FOUND): 16 physical buffs (> old kRowBuffs = 12!).
    FakeBuffContainer& c20 = g_containers[20];
    for (uint32_t i = 0; i < 16; ++i) c20.set(0x30, i, 2000 + i, 0x6000 + i, 0);

    g_tracks[10] = Track{};
    g_tracks[20] = Track{};
    refresh_tables();
    publish_snapshot();

    uint8_t dummy_ctx[16] = {};
    auto has = [&](KilnEntity e, uint32_t id) -> bool {
        g_ctx_entity_id = e;
        RuleCond cond{};
        cond.kind = KILN_RC_BUFF;
        cond.id = id;
        return eval_kiln(dummy_ctx, &cond);
    };

    // Entity 10: physical food/buff/debuff/rested/terrain + all non-cleansed bank rows match; cleansed rows excluded.
    assert(g_tracks[10].buffs.size() == 148);  // 4 + 15 + 16 + 1 + 1 + 111
    assert(has(10, 0x1000));                   // first food
    assert(has(10, 0x2000));                   // first physical buff
    assert(!has(10, 0x2005));                  // cleansed physical buff excluded
    assert(has(10, 0x200F));                   // 16th physical buff (index 15, past old 12 limit!)
    assert(has(10, 0x300F));                   // 16th debuff
    assert(has(10, 0x4000));                   // rested
    assert(has(10, 0x5000));                   // terrain
    assert(has(10, 0xA000));                   // first bank buff (index 16)
    assert(!has(10, 0xA007));                  // cleansed bank buff excluded (state 0x101)
    assert(has(10, 0xA000 + 39));              // 40th bank buff
    assert(has(10, 0xA000 + 111));             // 112th bank buff (index 127)
    assert(!has(10, 0xDEADBEEF));              // absent buff

    // Entity 20 (non-player): physical rows 0..15 all match even past old kRowBuffs = 12, and none of entity 10's bank leaks.
    assert(g_tracks[20].buffs.size() == 16);
    assert(has(20, 0x6000));
    assert(has(20, 0x600C));  // index 12 (previously truncated)
    assert(has(20, 0x600F));  // index 15 (previously truncated)
    assert(!has(20, 0xA000));

    // When room goes inactive (UNAVAILABLE), entity 10 drops back to physical-only rows cleanly.
    g_room_rc = KILN_ERR_UNAVAILABLE;
    refresh_tables();
    publish_snapshot();
    assert(g_tracks[10].buffs.size() == 37);
    assert(has(10, 0x200F));
    assert(!has(10, 0xA000));

    return 0;
}
