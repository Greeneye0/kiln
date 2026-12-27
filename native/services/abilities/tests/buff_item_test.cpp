// SPDX-License-Identifier: MIT
// Production abilities request over fake service leaves; program bytes checked by the real verifier.
#include "services/kiln_abilities.h"
#include "services/kiln_spawn.h"
#include "services/kiln_items.h"
#include "services/kiln_caps.h"
#include "services/kiln_world.h"
#include "../buff_item.h"
#include "../../owner_retire.h"
#include "../natives_core.h"
#include "../verify.h"
#include "../../../plugins/emf/tests/fake_game_types.h"
#include <cstdio>
#include <mutex>
#include <unordered_map>
namespace {
const KilnApi *g_api = nullptr;
KilnOwner g_owner = 7;
KilnSpawnApi spawn{};
const KilnSpawnApi *g_spawn = &spawn;
KilnItemsApi items{};
KilnTypesApi types{};
KilnCapsApi caps{};
const KilnWorldApi *g_world_api = nullptr;
int cap_reports = 0;
uint32_t cap_state = 0;
KilnResult KILN_CALL report(KilnOwner, KilnStr, uint32_t state, uint32_t, KilnStr) {
    ++cap_reports;
    cap_state = state;
    return KILN_OK;
}
bool g_have_programs = true, g_have_instances = true, g_have_natives = true, on_tick_value = true, item_known = true,
     spawn_ok = true, overrides_ok = true;
std::atomic<bool> g_programs_ready{true};
int t_slot = -1;
std::mutex g_mu;
kab::OwnerGates g_gates;
std::unordered_map<uint32_t, uint32_t> g_vanilla_argc{{kab::buff_item::native, 5}};
std::vector<KilnConfigOverride> seen_overrides;
std::vector<uint8_t> seen_program;
KilnOwner seen_owner = 0;
uint32_t seen_root = 0, seen_program_id = 0;
int spawns = 0, destroys = 0;
bool on_tick() { return on_tick_value; }
uintptr_t KILN_CALL world() { return 123; }
const void *KILN_CALL service(KilnStr s, uint32_t) {
    const std::string name(s.ptr, s.len);
    return name == KILN_TYPES_SERVICE   ? static_cast<void *>(&types)
           : name == KILN_ITEMS_SERVICE ? static_cast<void *>(&items)
           : name == KILN_CAPS_SERVICE  ? static_cast<void *>(&caps)
                                        : nullptr;
}
KilnResult KILN_CALL info(uint32_t, KilnItemInfo *) { return item_known ? KILN_OK : KILN_ERR_NOT_FOUND; }
uint32_t KILN_CALL capabilities() { return KILN_SPAWN_CAP_COMPONENTS; }
KilnResult KILN_CALL entity_info(KilnEntity e, KilnEntitySnapshot *s) {
    s->position = {1, 2, 3};
    return e == 99 ? KILN_ERR_NOT_FOUND : KILN_OK;
}
KilnResult KILN_CALL spawn_by(KilnOwner owner, const KilnSpawnRequest *r, KilnEntity *out) {
    ++spawns;
    seen_owner = owner;
    for (uint32_t i = 0; i < r->component_count; ++i) {
        const auto &c = r->components[i];
        if (c.hash == kab::fnv1a("keen::ecs::ImpactHierarchy"))
            std::memcpy(&seen_root, static_cast<const uint8_t *>(c.data) + 4, 4);
        if (c.hash == kab::fnv1a("keen::ecs::Impact"))
            std::memcpy(&seen_program_id, static_cast<const uint8_t *>(c.data) + 16, 4);
    }
    if (!spawn_ok)
        return KILN_ERR_UNAVAILABLE;
    *out = 42;
    return KILN_OK;
}
KilnResult KILN_CALL destroy_by(KilnOwner, KilnEntity) {
    ++destroys;
    return KILN_OK;
}
KilnResult t_program_info(uint32_t, KilnImpactProgramInfo *) {
    return seen_program.empty() ? KILN_ERR_NOT_FOUND : KILN_OK;
}
KilnResult t_program_register(KilnOwner, const void *p, size_t size, uint32_t *id, char *, size_t) {
    seen_program.assign(static_cast<const uint8_t *>(p), static_cast<const uint8_t *>(p) + size);
    const auto v = kab::verify_program(seen_program.data(), seen_program.size(),
                                       [](uint32_t h) { return h == kab::buff_item::native ? 5 : -1; });
    *id = v.id;
    return v.ok ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
}
KilnResult t_entity_overrides(KilnEntity, const KilnConfigOverride *p, uint32_t n, uint32_t) {
    seen_overrides.assign(p, p + n);
    return overrides_ok ? KILN_OK : KILN_ERR_UNAVAILABLE;
}
void *component(uintptr_t, uint32_t, uint32_t, uint64_t *) { return nullptr; }
bool read_bytes(const void *p, void *out, size_t n) {
    std::memcpy(out, p, n);
    return true;
}
#include "buff_item_under_test.h"
} // namespace
int main() {
    int checks = 0, failed = 0;
    auto check = [&](bool ok, const char *what) {
        ++checks;
        if (!ok) {
            ++failed;
            std::printf("FAIL %s\n", what);
        }
    };
    check(sizeof(KilnAbilitiesApi) >= 328 && offsetof(KilnAbilitiesApi, buff_apply_item) == 320 &&
              offsetof(KilnAbilitiesApi, item_use) == 312,
          "item-aware slot appends without moving old slots");
    // since 0.2.0-dev.32.37 (kiln#116): the impact instances' members come after it
    check(offsetof(KilnAbilitiesApi, impact_pool) == 328 && offsetof(KilnAbilitiesApi, impact_notes) == 376,
          "the impact members append after buff_apply_item");
    // since 0.2.0-dev.32.37 (attr-custom): impact_self after the impact members (merge order: kiln#116 landed first)
    check(offsetof(KilnAbilitiesApi, impact_self) == 384 && sizeof(KilnAbilitiesApi) >= 392,  // 400 since 0.2.0-dev.33.3: sequence_play_used
          "impact_self appends after the impact members without moving them");
    fake_game_types::Catalog catalog;
    catalog.add_struct("keen::ItemId", 4, {});
    types = fake_game_types::api(&catalog);
    KilnApi api{};
    api.service = &service;
    api.server_world = &world;
    g_api = &api;
    spawn.header.size = sizeof spawn;
    spawn.spawn_by = &spawn_by;
    spawn.destroy_by = &destroy_by;
    spawn.entity_info = &entity_info;
    spawn.capabilities = &capabilities;
    items.header.size = sizeof items;
    items.item_info = &info;
    KilnGuid buff{};
    buff.b[0] = 42;
    KilnEntity out = 88;
    check(t_buff_apply_item(22, 5, buff, 123, 500, 9, &out) == KILN_OK && out == 42 && seen_owner == 22 &&
              seen_root == 9,
          "native request creates an owned impact with source credit");
    check(seen_program_id == kab::buff_item::id() && !seen_program.empty(),
          "actual generated program passes the production verifier");
    uint32_t used = 0;
    int64_t duration = 0;
    if (seen_overrides.size() == 4) {
        std::memcpy(&used, seen_overrides[3].data, 4);
        std::memcpy(&duration, seen_overrides[2].data, 8);
    }
    check(seen_overrides.size() == 4 && seen_overrides[3].key == 5 && used == 123 && duration == 500,
          "ItemId and explicit duration are separate copied VM arguments");
    const auto blob = kab::buff_item::program();
    int32_t rel = 0;
    std::memcpy(&rel, blob.data() + 0x28, 4);
    const size_t layout = 0x28 + rel;
    uint32_t item_type = 0;
    uint16_t width = 0;
    std::memcpy(&item_type, blob.data() + layout + 5 * 24 + 8, 4);
    std::memcpy(&width, blob.data() + layout + 5 * 24 + 12, 2);
    check(item_type == 0x5bfc0dbb && width == 4, "item argument is the engine ItemId, not an inventory slot or GUID");
    check(t_buff_apply_item(22, 5, buff, 123, 0, 0, &out) == KILN_OK && seen_root == 5,
          "zero source defaults to the target; duration zero is passed through");
    const int before = spawns;
    item_known = false;
    check(t_buff_apply_item(22, 5, buff, 999, 0, 0, &out) == KILN_ERR_NOT_FOUND && !out && spawns == before,
          "unknown item refuses before spawn and clears output");
    item_known = true;
    check(t_buff_apply_item(22, 99, buff, 123, 0, 0, &out) == KILN_ERR_NOT_FOUND && spawns == before,
          "unknown target refuses before spawn");
    check(t_buff_apply_item(0, 5, buff, 123, 0, 0, &out) == KILN_ERR_INVALID_ARGUMENT && !out, "owner zero refuses");
    check(t_buff_apply_item(22, 5, buff, 123, -1, 0, &out) == KILN_ERR_INVALID_ARGUMENT, "negative duration refuses");
    on_tick_value = false;
    check(t_buff_apply_item(22, 5, buff, 123, 0, 0, &out) == KILN_ERR_WRONG_THREAD, "worker thread cannot submit");
    on_tick_value = true;
    t_slot = 0;
    check(t_buff_apply_item(22, 5, buff, 123, 0, 0, &out) == KILN_ERR_WRONG_THREAD,
          "native callback cannot submit while the VM runs");
    t_slot = -1;
    {
        std::lock_guard lock(g_mu);
        g_gates.of(22)->closed = true;
    }
    check(t_buff_apply_item(22, 5, buff, 123, 0, 0, &out) == KILN_ERR_REVOKED,
          "retired owners cannot create more impacts");
    kiln::retire::mark(24);
    check(t_buff_apply_item(24, 5, buff, 123, 0, 0, &out) == KILN_ERR_REVOKED && !out && spawns == before,
          "retiring before the first request cannot create an open owner gate");
    overrides_ok = false;
    check(t_buff_apply_item(33, 5, buff, 123, 0, 0, &out) == KILN_ERR_UNAVAILABLE && !out && destroys == 1,
          "override refusal destroys the unused owned impact");
    overrides_ok = true;
    g_vanilla_argc.clear();
    check(t_buff_apply_item(33, 5, buff, 123, 0, 0, &out) == KILN_ERR_UNAVAILABLE,
          "missing vanilla native never fabricates a successful request");
    g_vanilla_argc[kab::buff_item::native] = 5;
    catalog.add_struct("keen::ItemId", 8, {});
    check(t_buff_apply_item(33, 5, buff, 123, 0, 0, &out) == KILN_ERR_UNAVAILABLE,
          "changed ItemId representation refuses rather than narrowing");
    caps.header.size = sizeof caps;
    caps.report = &report;
    buff_item_caps();
    check(cap_reports == 1 && cap_state == KILN_CAP_UNAVAILABLE,
          "missing reflection publishes an unavailable capability");
    buff_item_caps();
    check(cap_reports == 1, "unchanged capability does not spam reports");
    catalog.add_struct("keen::ItemId", 4, {});
    buff_item_caps();
    check(cap_reports == 2 && cap_state == KILN_CAP_AVAILABLE,
          "restored dependencies publish the available capability");
    g_programs_ready = false;
    buff_item_caps();
    check(cap_state == KILN_CAP_PENDING, "waiting registry is pending, not a fabricated success");
    std::printf("buff_item_test: %d checks, %d failures\n", checks, failed);
    return failed ? 1 : 0;
}
