// SPDX-License-Identifier: MIT
#include "visuals_core.h"
#include "item_lookup.h"

#include <atomic>
#include <cassert>
#include <cstddef>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <new>
#include <thread>
#include <unordered_map>
#include <vector>

// Counts heap allocations made while g_count_allocs is set (the "no per-frame allocation" checks). Forwards to malloc/free,
// so ASan/TSan still see every block.
namespace {
std::atomic<bool>   g_count_allocs{false};
std::atomic<size_t> g_alloc_count{0};
} // namespace

#if defined(__GNUC__) && !defined(__clang__)
#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Wmismatched-new-delete"  // free() of what our operator new malloc'ed, seen through inlining
#endif
void* operator new(size_t n) {
    if (g_count_allocs.load(std::memory_order_relaxed)) g_alloc_count.fetch_add(1, std::memory_order_relaxed);
    if (void* p = std::malloc(n ? n : 1)) return p;
    throw std::bad_alloc();
}
void* operator new[](size_t n) { return operator new(n); }
void* operator new(size_t n, const std::nothrow_t&) noexcept {
    if (g_count_allocs.load(std::memory_order_relaxed)) g_alloc_count.fetch_add(1, std::memory_order_relaxed);
    return std::malloc(n ? n : 1);
}
void* operator new[](size_t n, const std::nothrow_t& t) noexcept { return operator new(n, t); }
void operator delete(void* p) noexcept { std::free(p); }
void operator delete[](void* p) noexcept { std::free(p); }
void operator delete(void* p, size_t) noexcept { std::free(p); }
void operator delete[](void* p, size_t) noexcept { std::free(p); }
#if defined(__GNUC__) && !defined(__clang__)
#pragma GCC diagnostic pop
#endif

namespace {

int g_failures = 0;

#define CHECK(expr)                                                                                 \
    do {                                                                                            \
        if (!(expr)) {                                                                              \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #expr);                    \
            ++g_failures;                                                                           \
        }                                                                                           \
    } while (0)

#define CHECK_EQ(a, b)                                                                              \
    do {                                                                                            \
        const auto va_ = (a);                                                                       \
        const auto vb_ = (b);                                                                       \
        if (va_ != vb_) {                                                                           \
            std::fprintf(stderr, "FAIL %s:%d: %s != %s\n", __FILE__, __LINE__, #a, #b);             \
            ++g_failures;                                                                           \
        }                                                                                           \
    } while (0)

// Fake game ItemInfo + Iter + ResolveParams structs (using offsetof, no magic hex).
struct FakeGuid {
    uint64_t lo = 0;
    uint64_t hi = 0;
};

struct FakeItemInfo {
    uint8_t          pad0[32]{};
    uint32_t         item_id = 0;
    uint8_t          equip_slot = 0;
    uint32_t         blend_shape_mask = 0;
    uint32_t         hide_mask = 0;
    FakeGuid         placed_entity{};
    kvis::VisualGuid visual_entity{};
};

struct FakeResolveParams {
    const void* ctx = nullptr;
    const void* registry = nullptr;
};

struct FakeSpawnIter {
    const void* ctx = nullptr;
    const void* registry = nullptr;
};

struct FakeWorld {
    std::unordered_map<uint32_t, const FakeItemInfo*> items;
    std::unordered_map<const void*, uint32_t>         ctx_entities;
    kvis::GameVisualSlot                              base_slots[24]{};
    uint32_t                                          base_hide_mask = 0;
    uint32_t                                          base_blend_mask = 0;
    int                                               orig_calls = 0;
    bool                                              fail_mem = false;
    FakeItemInfo                                      missing_item = made_up_item();  // Kiln's hook's answer for an id this game lacks

    static FakeItemInfo made_up_item() {
        FakeItemInfo i{};
        i.item_id = 0xdead0000u;
        i.equip_slot = 35;
        i.hide_mask = 1u << 12;
        i.blend_shape_mask = 0x20u;
        i.placed_entity = {0x5555, 0x6666};
        return i;
    }
};

// The game's item lookup as mods' code finds it: `call` goes through Kiln's hook, which answers a copy for every id the
// client's registry lacks; below the hook the game answers for itself.
thread_local const FakeWorld* t_lookup_world = nullptr;
KilnResult answer_lookup(uint32_t func, KilnCallFrame* frame, bool through_hook) {
    if (func != kiln::gate::functions::content::itemRegistryFind::kStableId || !t_lookup_world) return KILN_ERR_NOT_FOUND;
    const auto it = t_lookup_world->items.find(static_cast<uint32_t>(frame->gpr[0]));
    const FakeItemInfo* found = it != t_lookup_world->items.end() ? it->second : through_hook ? &t_lookup_world->missing_item : nullptr;
    frame->rax = reinterpret_cast<uintptr_t>(found);
    return KILN_OK;
}
const KilnGateFunctionsApi* fake_gate() {
    static const KilnGateFunctionsApi gate = [] {
        KilnGateFunctionsApi g{};
        g.header = {sizeof g, KILN_GATE_FUNCTIONS_VERSION};
        g.call = [](KilnOwner, uint32_t func, KilnCallFrame* frame) -> KilnResult { return answer_lookup(func, frame, true); };
        g.call_ex = [](KilnOwner, uint32_t func, KilnCallFrame* frame, int32_t below, uint32_t flags) -> KilnResult {
            return answer_lookup(func, frame, flags == KILN_GF_CALL_EX_DOWNSTREAM && below > 0);  // Kiln's hook has priority 0
        };
        return g;
    }();
    return &gate;
}

bool host_copy_in(uintptr_t addr, void* dst, size_t n, void* user) {
    const auto* w = static_cast<const FakeWorld*>(user);
    if (!addr || (w && w->fail_mem)) return false;
    std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
    return true;
}

bool host_copy_out(uintptr_t addr, const void* src, size_t n, void* user) {
    const auto* w = static_cast<const FakeWorld*>(user);
    if (!addr || (w && w->fail_mem)) return false;
    std::memcpy(reinterpret_cast<void*>(addr), src, n);
    return true;
}

bool host_current_entity_id(const void* ctx, uint32_t* out_id, void* user) {
    if (!ctx || !out_id) return false;
    const auto* w = static_cast<const FakeWorld*>(user);
    auto it = w->ctx_entities.find(ctx);
    *out_id = (it != w->ctx_entities.end()) ? it->second : 0u;
    return *out_id != 0;
}

bool host_item_registry_find(uint32_t item_id, const void* registry, const void** out_info, void* user) {
    if (!registry || !out_info || !item_id) return false;
    const auto* w = static_cast<const FakeWorld*>(user);
    t_lookup_world = w;
    const auto r = kvis::find_own_item(1, item_id, registry);  // as mem_item_registry_find in visuals.cpp
    *out_info = r.ok() ? r.value : nullptr;
    return r.ok();
}

kvis::VisualLayout make_test_layout() {
    kvis::VisualLayout l{};
    l.equipment_valid = true;
    l.glider_valid = true;
    l.item_registry_param_off = static_cast<uint32_t>(offsetof(FakeResolveParams, registry));
    l.spawn_item_registry_off = static_cast<uint32_t>(offsetof(FakeSpawnIter, registry));
    l.slot_count = 24;
    l.visual_slot_indices[KILN_VISUAL_HEAD] = 15;
    l.visual_slot_indices[KILN_VISUAL_UPPER_BODY] = 16;
    l.visual_slot_indices[KILN_VISUAL_ARMS] = 17;
    l.visual_slot_indices[KILN_VISUAL_LOWER_BODY] = 18;
    l.visual_slot_indices[KILN_VISUAL_FEET] = 19;
    l.visual_slot_indices[KILN_VISUAL_SHIELD] = 22;
    l.visual_slot_indices[KILN_VISUAL_MAIN_HAND] = 23;
    l.item_equip_slot_off = static_cast<uint32_t>(offsetof(FakeItemInfo, equip_slot));
    l.item_hide_mask_off = static_cast<uint32_t>(offsetof(FakeItemInfo, hide_mask));
    l.item_blend_shape_mask_off = static_cast<uint32_t>(offsetof(FakeItemInfo, blend_shape_mask));
    l.item_placed_entity_off = static_cast<uint32_t>(offsetof(FakeItemInfo, placed_entity));
    l.item_visual_entity_off = static_cast<uint32_t>(offsetof(FakeItemInfo, visual_entity));
    l.glider_equip_slot = 35;
    l.invalid_equip_slot = 0;
    return l;
}

void fake_orig_resolve(void* out_slots_ptr, uint32_t* in_out_hide_mask, uint32_t* opt_out_blend_mask,
                       const void* /*params*/, void* user) {
    auto* w = static_cast<FakeWorld*>(user);
    ++w->orig_calls;
    auto* span = static_cast<kvis::GameVisualSpan*>(out_slots_ptr);
    std::memcpy(span->data, w->base_slots, sizeof(w->base_slots));
    const kvis::VisualLayout l = make_test_layout();
    for (uint32_t i = 0; i < l.slot_count; ++i) {
        const auto* info = static_cast<const FakeItemInfo*>(span->data[i].item_info);
        if (info) {
            *in_out_hide_mask |= info->hide_mask;
            if (opt_out_blend_mask) *opt_out_blend_mask |= info->blend_shape_mask;
        }
    }
}

KilnVisualOverride make_ov(uint32_t entity, uint32_t slot, uint32_t mode, uint32_t item_id = 0,
                           uint32_t dye_id = 0, uint32_t flags = 0, int32_t prio = 0) {
    KilnVisualOverride ov{};
    ov.size = sizeof(KilnVisualOverride);
    ov.entity_id = entity;
    ov.slot = slot;
    ov.mode = mode;
    ov.item_id = item_id;
    ov.dye_item_id = dye_id;
    ov.flags = flags;
    ov.priority = prio;
    return ov;
}

void test_validation_and_composition() {
    kvis::Store store;
    const KilnOwner mod_a = 10;
    const KilnOwner mod_b = 20;
    const uint32_t player = 777;

    // Invalid argument checks
    CHECK_EQ(store.set(0, nullptr), KILN_ERR_INVALID_ARGUMENT);
    const KilnVisualOverride valid = make_ov(player, KILN_VISUAL_HEAD, KILN_VISUAL_ITEM, 1001);
    CHECK_EQ(store.set(0, &valid), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(store.set(mod_a, nullptr), KILN_ERR_INVALID_ARGUMENT);

    auto bad_size = valid;
    bad_size.size = 16;
    CHECK_EQ(store.set(mod_a, &bad_size), KILN_ERR_INVALID_ARGUMENT);

    auto bad_slot = valid;
    bad_slot.slot = KILN_VISUAL_SLOT_COUNT;
    CHECK_EQ(store.set(mod_a, &bad_slot), KILN_ERR_INVALID_ARGUMENT);

    auto bad_mode = valid;
    bad_mode.mode = 99;
    CHECK_EQ(store.set(mod_a, &bad_mode), KILN_ERR_INVALID_ARGUMENT);

    auto bad_item = valid;
    bad_item.item_id = 0;
    CHECK_EQ(store.set(mod_a, &bad_item), KILN_ERR_INVALID_ARGUMENT);

    auto bad_flags = valid;
    bad_flags.flags = 1u << 12;
    CHECK_EQ(store.set(mod_a, &bad_flags), KILN_ERR_INVALID_ARGUMENT);

    auto bad_entity = valid;
    bad_entity.entity_id = 0;
    CHECK_EQ(store.set(mod_a, &bad_entity), KILN_ERR_INVALID_ARGUMENT);

    // Status before hooks/overrides
    KilnVisualsStatus st{};
    st.size = sizeof(st);
    store.set_hook_status(true, false, "equipment ready");
    CHECK_EQ(store.status(&st), KILN_OK);
    CHECK_EQ(st.equipment_hook_installed, 1u);
    CHECK_EQ(st.glider_hook_installed, 0u);
    CHECK_EQ(st.active_entities, 0u);
    CHECK_EQ(st.active_entries, 0u);

    // Priority composition and deterministic owner tiebreak
    const auto a_low = make_ov(player, KILN_VISUAL_HEAD, KILN_VISUAL_ITEM, 101, 0, 0, 5);
    const auto b_same_prio = make_ov(player, KILN_VISUAL_HEAD, KILN_VISUAL_ITEM, 202, 0, 0, 5);
    const auto a_higher = make_ov(player, KILN_VISUAL_HEAD, KILN_VISUAL_ITEM, 103, 0, 0, 10);
    CHECK_EQ(store.set(mod_a, &a_low), KILN_OK);
    CHECK_EQ(store.set(mod_b, &b_same_prio), KILN_OK);

    KilnVisualOverride eff{};
    eff.size = sizeof(eff);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_HEAD, &eff), KILN_OK);
    CHECK_EQ(eff.item_id, 202u); // mod_b (20) beats mod_a (10) on equal priority

    CHECK_EQ(store.set(mod_a, &a_higher), KILN_OK);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_HEAD, &eff), KILN_OK);
    CHECK_EQ(eff.item_id, 103u); // priority 10 beats priority 5

    // LOCAL_PREVIEW beats higher-priority synced override without overwriting mod_a's normal entry
    const auto a_preview = make_ov(player, KILN_VISUAL_HEAD, KILN_VISUAL_ITEM, 999, 0,
                                   KILN_VISUAL_FLAG_LOCAL_PREVIEW, -100);
    CHECK_EQ(store.set(mod_a, &a_preview), KILN_OK);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_HEAD, &eff), KILN_OK);
    CHECK_EQ(eff.item_id, 999u);
    CHECK((eff.flags & KILN_VISUAL_FLAG_LOCAL_PREVIEW) != 0);

    // Clearing LOCAL_PREVIEW restores mod_a's priority-10 normal entry
    CHECK_EQ(store.clear_slot(mod_a, player, KILN_VISUAL_HEAD, KILN_VISUAL_FLAG_LOCAL_PREVIEW), KILN_OK);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_HEAD, &eff), KILN_OK);
    CHECK_EQ(eff.item_id, 103u);

    // Batch set (atomic validation failure should apply nothing)
    KilnVisualOverride bad_batch[2] = {
        make_ov(player, KILN_VISUAL_ARMS, KILN_VISUAL_ITEM, 301),
        make_ov(player, KILN_VISUAL_FEET, 42, 302),
    };
    CHECK_EQ(store.set_batch(mod_b, bad_batch, 2), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_ARMS, &eff), KILN_ERR_NOT_FOUND);

    KilnVisualOverride good_batch[2] = {
        make_ov(player, KILN_VISUAL_ARMS, KILN_VISUAL_ITEM, 301),
        make_ov(player, KILN_VISUAL_FEET, KILN_VISUAL_HIDE, 0),
    };
    CHECK_EQ(store.set_batch(mod_b, good_batch, 2), KILN_OK);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_ARMS, &eff), KILN_OK);
    CHECK_EQ(eff.item_id, 301u);

    // clear_slot with NONE mode via set()
    const auto clear_arms = make_ov(player, KILN_VISUAL_ARMS, KILN_VISUAL_NONE);
    CHECK_EQ(store.set(mod_b, &clear_arms), KILN_OK);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_ARMS, &eff), KILN_ERR_NOT_FOUND);

    // clear_owner cleans all entries of mod_b
    CHECK_EQ(store.clear_owner(mod_b), KILN_OK);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_FEET, &eff), KILN_ERR_NOT_FOUND);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_HEAD, &eff), KILN_OK);
    CHECK_EQ(eff.item_id, 103u);

    // clear_entity cleans remaining entries for mod_a on that layer
    CHECK_EQ(store.clear_entity(mod_a, player, 0), KILN_OK);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_HEAD, &eff), KILN_ERR_NOT_FOUND);
    CHECK_EQ(store.active_count(), 0u);

    // Owner revocation wipes overrides and rejects future calls
    CHECK_EQ(store.set(mod_a, &a_higher), KILN_OK);
    CHECK_EQ(store.active_count(), 1u);
    store.retire_owner(mod_a);
    CHECK_EQ(store.active_count(), 0u);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_HEAD, &eff), KILN_ERR_NOT_FOUND);
    CHECK_EQ(store.set(mod_a, &a_higher), KILN_ERR_REVOKED);
    CHECK_EQ(store.set_batch(mod_a, good_batch, 2), KILN_ERR_REVOKED);
    CHECK_EQ(store.clear_slot(mod_a, player, KILN_VISUAL_HEAD, 0), KILN_ERR_REVOKED);
    CHECK_EQ(store.clear_entity(mod_a, player, 0), KILN_ERR_REVOKED);
    CHECK_EQ(store.clear_owner(mod_a), KILN_ERR_REVOKED);

    // get_effective validation, larger-size preservation, clear_entity layer isolation, PRESERVE_ANIM_SETS round-trip
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_HEAD, nullptr), KILN_ERR_INVALID_ARGUMENT);
    KilnVisualOverride small_out{};
    small_out.size = 16;
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_HEAD, &small_out), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(store.get_effective(0, KILN_VISUAL_HEAD, &eff), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_SLOT_COUNT, &eff), KILN_ERR_INVALID_ARGUMENT);

    CHECK_EQ(store.clear_slot(0, player, KILN_VISUAL_HEAD, 0), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(store.clear_slot(mod_b, 0, KILN_VISUAL_HEAD, 0), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(store.clear_slot(mod_b, player, KILN_VISUAL_SLOT_COUNT, 0), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(store.clear_slot(mod_b, player, KILN_VISUAL_HEAD, 1u << 12), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(store.clear_entity(0, player, 0), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(store.clear_entity(mod_b, 0, 0), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(store.clear_entity(mod_b, player, 1u << 12), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(store.clear_owner(0), KILN_ERR_INVALID_ARGUMENT);

    const auto main_anim = make_ov(player, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, 555, 0,
                                   KILN_VISUAL_FLAG_PRESERVE_ANIM_SETS, 3);
    const auto main_prev = make_ov(player, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, 666, 0,
                                   KILN_VISUAL_FLAG_LOCAL_PREVIEW, 1);
    CHECK_EQ(store.set(mod_b, &main_anim), KILN_OK);
    CHECK_EQ(store.set(mod_b, &main_prev), KILN_OK);
    KilnVisualOverride big_out{};
    big_out.size = 64;
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_MAIN_HAND, &big_out), KILN_OK);
    CHECK_EQ(big_out.size, 64u);
    CHECK_EQ(big_out.item_id, 666u);
    CHECK_EQ(store.clear_entity(mod_b, player, 0), KILN_OK); // only normal layer cleared; preview stays
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_MAIN_HAND, &big_out), KILN_OK);
    CHECK_EQ(big_out.item_id, 666u);
    CHECK_EQ(store.clear_entity(mod_b, player, KILN_VISUAL_FLAG_LOCAL_PREVIEW), KILN_OK);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_MAIN_HAND, &big_out), KILN_ERR_NOT_FOUND);
    CHECK_EQ(big_out.size, 64u);
}

void test_equipment_visuals_simulation() {
    const kvis::VisualLayout layout = make_test_layout();
    kvis::Store store;
    FakeWorld world;
    kvis::VisualMemOps mem{host_copy_in, host_copy_out, host_current_entity_id, host_item_registry_find, &world};

    // Fake item infos
    FakeItemInfo helm_worn{}, helm_xmog{}, chest_worn{}, chest_xmog{}, cloak{}, shield_worn{}, shield_xmog{}, sword_worn{}, sword_xmog{};
    FakeItemInfo dye_red{}, dye_blue{};

    helm_worn.item_id = 10; helm_worn.hide_mask = 0x00000002u; helm_worn.blend_shape_mask = 0x0001u;
    helm_xmog.item_id = 11; helm_xmog.hide_mask = 0x00000004u; helm_xmog.blend_shape_mask = 0x0002u;
    chest_worn.item_id = 20; chest_worn.hide_mask = 0x00000040u; chest_worn.blend_shape_mask = 0x0010u;
    chest_xmog.item_id = 21; chest_xmog.hide_mask = 0x00000080u; chest_xmog.blend_shape_mask = 0x0020u;
    cloak.item_id = 30; cloak.hide_mask = 0x00000100u; cloak.blend_shape_mask = 0x0040u; // non-overridden slot 6 (ring/cloak etc)
    shield_worn.item_id = 40; shield_worn.hide_mask = 0x00001000u;
    shield_xmog.item_id = 41; shield_xmog.hide_mask = 0x00002000u;
    sword_worn.item_id = 50; sword_worn.hide_mask = 0x00004000u;
    sword_xmog.item_id = 51; sword_xmog.hide_mask = 0x00008000u;
    dye_red.item_id = 900;
    dye_blue.item_id = 901;

    for (const FakeItemInfo* p : {&helm_worn, &helm_xmog, &chest_worn, &chest_xmog, &cloak,
                                  &shield_worn, &shield_xmog, &sword_worn, &sword_xmog, &dye_red, &dye_blue}) {
        world.items[p->item_id] = p;
    }

    int dummy_ctx = 1, dummy_reg = 2;
    const uint32_t entity = 42;
    world.ctx_entities[&dummy_ctx] = entity;

    world.base_slots[15].item_id = helm_worn.item_id;
    world.base_slots[15].item_info = &helm_worn;
    world.base_slots[15].dye_palette_item_id = dye_red.item_id;
    world.base_slots[15].dye_item_info = &dye_red;

    world.base_slots[16].item_id = chest_worn.item_id;
    world.base_slots[16].item_info = &chest_worn;
    world.base_slots[16].dye_palette_item_id = dye_red.item_id;
    world.base_slots[16].dye_item_info = &dye_red;

    world.base_slots[6].item_id = cloak.item_id;
    world.base_slots[6].item_info = &cloak;

    world.base_slots[22].item_id = shield_worn.item_id;
    world.base_slots[22].item_info = &shield_worn;

    world.base_slots[23].item_id = sword_worn.item_id;
    world.base_slots[23].item_info = &sword_worn;

    FakeResolveParams params{&dummy_ctx, &dummy_reg};
    kvis::GameVisualSlot out_buf[24]{};
    kvis::GameVisualSpan span{out_buf, 24};

    // 1. Fast path when 0 active overrides
    uint32_t hide_mask = 0x00000001u; // pre-existing caller bit preserved
    uint32_t blend_mask = 0x00000008u;
    store.apply_equipment_visuals(layout, mem, &span, &hide_mask, &blend_mask, &params, fake_orig_resolve, &world);
    CHECK_EQ(world.orig_calls, 1);
    CHECK_EQ(out_buf[15].item_info, &helm_worn);
    CHECK_EQ(hide_mask, 0x00000001u | 0x2u | 0x40u | 0x100u | 0x1000u | 0x4000u);
    CHECK_EQ(blend_mask, 0x00000008u | 0x1u | 0x10u | 0x40u);

    // 2. Armor swap (preserve dye), Armor hide (restores body parts by removing worn hideMask/blendMask),
    //    APPLY_WHEN_EMPTY on empty slot (Feet 19), Shield hide (bit 22 set, itemInfo preserved),
    //    MainHand hide (bit 23 set, itemInfo preserved)
    const KilnOwner owner = 5;
    auto set_ov = [&](KilnVisualOverride ov) { return store.set(owner, &ov); };
    CHECK_EQ(set_ov(make_ov(entity, KILN_VISUAL_HEAD, KILN_VISUAL_ITEM, helm_xmog.item_id)), KILN_OK);
    CHECK_EQ(set_ov(make_ov(entity, KILN_VISUAL_UPPER_BODY, KILN_VISUAL_HIDE)), KILN_OK);
    CHECK_EQ(set_ov(make_ov(entity, KILN_VISUAL_ARMS, KILN_VISUAL_ITEM, chest_xmog.item_id)), KILN_OK); // slot 17 empty, no APPLY_WHEN_EMPTY -> skipped
    CHECK_EQ(set_ov(make_ov(entity, KILN_VISUAL_FEET, KILN_VISUAL_ITEM, chest_xmog.item_id, dye_blue.item_id,
                            KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY | KILN_VISUAL_FLAG_OVERRIDE_DYE)), KILN_OK);
    CHECK_EQ(set_ov(make_ov(entity, KILN_VISUAL_SHIELD, KILN_VISUAL_HIDE)), KILN_OK);
    CHECK_EQ(set_ov(make_ov(entity, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_HIDE)), KILN_OK);

    hide_mask = 0x00000001u;
    blend_mask = 0x00000008u;
    store.apply_equipment_visuals(layout, mem, &span, &hide_mask, &blend_mask, &params, fake_orig_resolve, &world);

    // Head: swapped + worn dye preserved
    CHECK_EQ(out_buf[15].item_id, helm_xmog.item_id);
    CHECK_EQ(out_buf[15].item_info, &helm_xmog);
    CHECK_EQ(out_buf[15].dye_palette_item_id, dye_red.item_id);
    CHECK_EQ(out_buf[15].dye_item_info, &dye_red);

    // Upper body: hidden -> zeroed completely, worn chest hideMask/blendMask gone
    CHECK_EQ(out_buf[16].item_id, 0u);
    CHECK_EQ(out_buf[16].item_info, nullptr);
    CHECK_EQ(out_buf[16].dye_palette_item_id, 0u);

    // Arms (17): empty and APPLY_WHEN_EMPTY not set -> still empty
    CHECK_EQ(out_buf[17].item_info, nullptr);

    // Feet (19): empty + APPLY_WHEN_EMPTY + OVERRIDE_DYE -> populated
    CHECK_EQ(out_buf[19].item_id, chest_xmog.item_id);
    CHECK_EQ(out_buf[19].item_info, &chest_xmog);
    CHECK_EQ(out_buf[19].dye_palette_item_id, dye_blue.item_id);
    CHECK_EQ(out_buf[19].dye_item_info, &dye_blue);

    // Shield (22) & MainHand (23): itemInfo PRESERVED, bits 22 & 23 SET
    CHECK_EQ(out_buf[22].item_info, &shield_worn);
    CHECK_EQ(out_buf[23].item_info, &sword_worn);

    const uint32_t expected_hide =
        0x00000001u |
        helm_xmog.hide_mask |   // 0x4 (worn helm's 0x2 stripped)
        cloak.hide_mask |       // 0x100
        chest_xmog.hide_mask |  // 0x80 (from Feet slot 19 override; worn chest's 0x40 stripped)
        shield_worn.hide_mask | // preserved itemInfo
        sword_worn.hide_mask |  // preserved itemInfo
        (1u << 22) | (1u << 23);
    CHECK_EQ(hide_mask, expected_hide);

    const uint32_t expected_blend =
        0x00000008u |
        helm_xmog.blend_shape_mask |
        cloak.blend_shape_mask |
        chest_xmog.blend_shape_mask;
    CHECK_EQ(blend_mask, expected_blend);

    // 3. CLEAR_DYE + Shield swap + MainHand swap
    CHECK_EQ(set_ov(make_ov(entity, KILN_VISUAL_HEAD, KILN_VISUAL_ITEM, helm_xmog.item_id, 0,
                            KILN_VISUAL_FLAG_CLEAR_DYE)), KILN_OK);
    CHECK_EQ(set_ov(make_ov(entity, KILN_VISUAL_SHIELD, KILN_VISUAL_ITEM, shield_xmog.item_id)), KILN_OK);
    CHECK_EQ(set_ov(make_ov(entity, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_xmog.item_id)), KILN_OK);

    hide_mask = 0;
    blend_mask = 0;
    store.apply_equipment_visuals(layout, mem, &span, &hide_mask, &blend_mask, &params, fake_orig_resolve, &world);
    CHECK_EQ(out_buf[15].dye_palette_item_id, 0u);
    CHECK_EQ(out_buf[15].dye_item_info, nullptr);
    CHECK_EQ(out_buf[22].item_info, &shield_xmog);
    CHECK_EQ(out_buf[23].item_info, &sword_xmog);
    CHECK((hide_mask & ((1u << 22) | (1u << 23))) == 0);

    // 4. Null opt_out_blend_mask path (used by equipment_visuals caller)
    hide_mask = 0x00000001u;
    store.apply_equipment_visuals(layout, mem, &span, &hide_mask, nullptr, &params, fake_orig_resolve, &world);
    CHECK_EQ(out_buf[15].item_info, &helm_xmog);
    CHECK_EQ(out_buf[22].item_info, &shield_xmog);
    CHECK_EQ(hide_mask,
             0x00000001u | helm_xmog.hide_mask | cloak.hide_mask | chest_xmog.hide_mask |
                 shield_xmog.hide_mask | sword_xmog.hide_mask);

    // 5. Simulated SEH memory fault still invokes orig_resolve and leaves worn slots intact
    hide_mask = 0x00000001u;
    blend_mask = 0x00000008u;
    world.fail_mem = true;
    store.apply_equipment_visuals(layout, mem, &span, &hide_mask, &blend_mask, &params, fake_orig_resolve, &world);
    world.fail_mem = false;
    CHECK_EQ(out_buf[15].item_info, &helm_worn);
    CHECK_EQ(out_buf[16].item_info, &chest_worn);
    CHECK_EQ(hide_mask, 0x00000001u | helm_worn.hide_mask | chest_worn.hide_mask | cloak.hide_mask |
                            shield_worn.hide_mask | sword_worn.hide_mask);

    // 6. Missing override item_id leaves worn item intact; missing OVERRIDE_DYE item_id clears dye safely
    CHECK_EQ(set_ov(make_ov(entity, KILN_VISUAL_HEAD, KILN_VISUAL_ITEM, 999998u)), KILN_OK);
    CHECK_EQ(set_ov(make_ov(entity, KILN_VISUAL_SHIELD, KILN_VISUAL_ITEM, shield_xmog.item_id, 999999u,
                            KILN_VISUAL_FLAG_OVERRIDE_DYE)), KILN_OK);
    hide_mask = 0;
    blend_mask = 0;
    store.apply_equipment_visuals(layout, mem, &span, &hide_mask, &blend_mask, &params, fake_orig_resolve, &world);
    CHECK_EQ(out_buf[15].item_info, &helm_worn);
    CHECK_EQ(out_buf[22].item_info, &shield_xmog);
    CHECK_EQ(out_buf[22].dye_palette_item_id, 0u);
    CHECK_EQ(out_buf[22].dye_item_info, nullptr);
}

// What a character's parts in mods' places hide and raise goes on top of the slots' own masks, with or without overrides,
// and only for the character they are on.
void test_placed_part_masks() {
    const kvis::VisualLayout layout = make_test_layout();
    kvis::Store store;
    FakeWorld world;
    kvis::VisualMemOps mem{host_copy_in, host_copy_out, host_current_entity_id, host_item_registry_find, &world};
    FakeItemInfo helm{}, helm_xmog{};
    helm.item_id = 10; helm.hide_mask = 0x2u; helm.blend_shape_mask = 0x1u;
    helm_xmog.item_id = 11; helm_xmog.hide_mask = 0x4u; helm_xmog.blend_shape_mask = 0x2u;
    world.items[helm.item_id] = &helm;
    world.items[helm_xmog.item_id] = &helm_xmog;
    int ctx = 1, other = 2, reg = 3;
    world.ctx_entities[&ctx] = 42;
    world.ctx_entities[&other] = 43;
    world.base_slots[15].item_id = helm.item_id;
    world.base_slots[15].item_info = &helm;
    FakeResolveParams params{&ctx, &reg}, elsewhere{&other, &reg};
    kvis::GameVisualSlot out_buf[24]{};
    kvis::GameVisualSpan span{out_buf, 24};
    struct Parts {
        uint32_t entity, hides, fits, added;
    } parts{42, 0x100u, 0x40u, 0};
    store.set_placed_masks(
        [](uint32_t entity, uint32_t* hides, uint32_t* fits, void* user) {
            const auto* p = static_cast<const Parts*>(user);
            if (entity != p->entity) return false;
            *hides = p->hides;
            *fits = p->fits;
            return true;
        },
        &parts,
        [](uint32_t entity, uint32_t slots, void* user) {
            CHECK_EQ(entity, 42u);
            static_cast<Parts*>(user)->added = slots;
        });
    const auto resolve = [&](FakeResolveParams& at, uint32_t* hide, uint32_t* blend) {
        *hide = 0x1u;
        if (blend) *blend = 0x8u;
        store.apply_equipment_visuals(layout, mem, &span, hide, blend, &at, fake_orig_resolve, &world);
    };
    uint32_t hide = 0, blend = 0;
    resolve(params, &hide, &blend);  // no override at all
    CHECK_EQ(hide, 0x1u | 0x2u | 0x100u);
    CHECK_EQ(blend, 0x8u | 0x1u | 0x40u);
    CHECK_EQ(parts.added, 0x100u);
    CHECK_EQ(out_buf[15].item_info, &helm);
    // the helm hides one of the two slots itself: only the other is the parts' doing
    parts.hides = 0x100u | 0x2u;
    resolve(params, &hide, &blend);
    CHECK_EQ(hide, 0x1u | 0x2u | 0x100u);
    CHECK_EQ(parts.added, 0x100u);
    parts.hides = 0x100u;
    resolve(elsewhere, &hide, &blend);
    CHECK_EQ(hide, 0x1u | 0x2u);
    CHECK_EQ(blend, 0x8u | 0x1u);
    resolve(params, &hide, nullptr);  // the caller that takes no fits
    CHECK_EQ(hide, 0x1u | 0x2u | 0x100u);

    CHECK_EQ(store.set(5, [] {
                 static KilnVisualOverride o = make_ov(42, KILN_VISUAL_HEAD, KILN_VISUAL_ITEM, 11);
                 return &o;
             }()),
             KILN_OK);
    resolve(params, &hide, &blend);  // beside an override: the override's item masks, and the parts'
    CHECK_EQ(out_buf[15].item_info, &helm_xmog);
    CHECK_EQ(hide, 0x1u | 0x4u | 0x100u);
    CHECK_EQ(blend, 0x8u | 0x2u | 0x40u);
    parts.hides = 0x100u | 0x4u;
    resolve(params, &hide, &blend);
    CHECK_EQ(parts.added, 0x100u);
    resolve(elsewhere, &hide, &blend);
    CHECK_EQ(hide, 0x1u | 0x2u);

    // As the hook does it, in two goes: whoever pictures the character in between reads the masks without the parts'.
    const auto in_two = [&](uint32_t pictured_hide, uint32_t pictured_blend) {
        kvis::EquipmentPending first{}, second{};
        hide = 0x1u;
        blend = 0x8u;
        parts.added = 0;
        CHECK(store.prepare_equipment_visuals(layout, mem, &span, &hide, &blend, &params, &first));
        fake_orig_resolve(&span, &hide, &blend, &params, &world);
        CHECK(first.take_placed(&second));
        store.finish_equipment_visuals(layout, mem, &span, &hide, &blend, &params, first);
        CHECK_EQ(hide, pictured_hide);
        CHECK_EQ(blend, pictured_blend);
        CHECK_EQ(parts.added, 0u);
        store.finish_equipment_visuals(layout, mem, &span, &hide, &blend, &params, second);
        CHECK_EQ(hide, pictured_hide | parts.hides);
        CHECK_EQ(blend, pictured_blend | parts.fits);
        CHECK_EQ(parts.added, parts.hides & ~pictured_hide);
        CHECK(!first.take_placed(&second) && !second.active);
    };
    in_two(0x1u | 0x4u, 0x8u | 0x2u);  // beside the override
    CHECK_EQ(out_buf[15].item_info, &helm_xmog);
    CHECK_EQ(store.clear_owner(5), KILN_OK);
    in_two(0x1u | 0x2u, 0x8u | 0x1u);  // the parts alone

    store.set_placed_masks(nullptr, nullptr);
    CHECK_EQ(store.clear_owner(5), KILN_OK);
    resolve(params, &hide, &blend);
    CHECK_EQ(hide, 0x1u | 0x2u);
    CHECK_EQ(blend, 0x8u | 0x1u);
}

void test_glider_spawn_simulation() {
    const kvis::VisualLayout layout = make_test_layout();
    kvis::Store store;
    FakeWorld world;
    kvis::VisualMemOps mem{host_copy_in, host_copy_out, host_current_entity_id, host_item_registry_find, &world};

    FakeItemInfo worn_glider{}, xmog_glider{}, broken_glider{}, non_glider{};
    worn_glider.item_id = 500;
    worn_glider.equip_slot = 35;
    worn_glider.placed_entity = {0x1111, 0x2222};

    xmog_glider.item_id = 501;
    xmog_glider.equip_slot = 0; // cosmetic: only the worn item has to be real equipment
    xmog_glider.placed_entity = {0xAAAA, 0xBBBB};

    broken_glider.item_id = 502;
    broken_glider.equip_slot = 35;
    broken_glider.placed_entity = {0, 0};

    non_glider.item_id = 600;
    non_glider.equip_slot = 1; // MeleeWeapon
    non_glider.placed_entity = {0x3333, 0x4444};

    for (const FakeItemInfo* p : {&worn_glider, &xmog_glider, &broken_glider, &non_glider}) {
        world.items[p->item_id] = p;
    }

    int dummy_ctx = 1, dummy_reg = 2;
    const uint32_t entity = 88;
    world.ctx_entities[&dummy_ctx] = entity;
    FakeSpawnIter iter{&dummy_ctx, &dummy_reg};

    const KilnOwner owner = 9;
    auto set_g = [&](uint32_t item_id) {
        const auto ov = make_ov(entity, KILN_VISUAL_GLIDER, KILN_VISUAL_ITEM, item_id);
        return store.set(owner, &ov);
    };
    CHECK_EQ(set_g(xmog_glider.item_id), KILN_OK);

    // 1. Valid glider swaps ItemInfo* cleanly
    uintptr_t rax = reinterpret_cast<uintptr_t>(&worn_glider);
    store.apply_glider_spawn(layout, mem, reinterpret_cast<uintptr_t>(&iter), &rax);
    CHECK_EQ(rax, reinterpret_cast<uintptr_t>(&xmog_glider));

    // The host's own try-on wins locally but must never become the wing replicated to the other players.
    const auto preview = make_ov(entity, KILN_VISUAL_GLIDER, KILN_VISUAL_ITEM, worn_glider.item_id, 0,
                                 KILN_VISUAL_FLAG_LOCAL_PREVIEW);
    CHECK_EQ(store.set(owner, &preview), KILN_OK);
    KilnVisualOverride local{};
    local.size = sizeof local;
    CHECK_EQ(store.get_effective(entity, KILN_VISUAL_GLIDER, &local), KILN_OK);
    CHECK_EQ(local.item_id, worn_glider.item_id);
    rax = reinterpret_cast<uintptr_t>(&worn_glider);
    store.apply_glider_spawn(layout, mem, reinterpret_cast<uintptr_t>(&iter), &rax);
    CHECK_EQ(rax, reinterpret_cast<uintptr_t>(&xmog_glider));
    CHECK_EQ(store.clear_slot(owner, entity, KILN_VISUAL_GLIDER, KILN_VISUAL_FLAG_LOCAL_PREVIEW), KILN_OK);

    // 2. Non-glider item untouched even when glider override is active
    rax = reinterpret_cast<uintptr_t>(&non_glider);
    store.apply_glider_spawn(layout, mem, reinterpret_cast<uintptr_t>(&iter), &rax);
    CHECK_EQ(rax, reinterpret_cast<uintptr_t>(&non_glider));

    // 3. Glider override with zero placedEntity falls back safely
    CHECK_EQ(set_g(broken_glider.item_id), KILN_OK);
    rax = reinterpret_cast<uintptr_t>(&worn_glider);
    store.apply_glider_spawn(layout, mem, reinterpret_cast<uintptr_t>(&iter), &rax);
    CHECK_EQ(rax, reinterpret_cast<uintptr_t>(&worn_glider));

    // 4. Missing override itemId falls back safely
    CHECK_EQ(set_g(999999u), KILN_OK);
    rax = reinterpret_cast<uintptr_t>(&worn_glider);
    store.apply_glider_spawn(layout, mem, reinterpret_cast<uintptr_t>(&iter), &rax);
    CHECK_EQ(rax, reinterpret_cast<uintptr_t>(&worn_glider));
}

struct FakeDespawnLink {
    uint32_t parent_entity_id = 0;
    uint8_t  despawn_on_death = 0;
    uint8_t  pad[3]{};
};

struct FakeHide {
    uint8_t is_hidden = 0;
    uint8_t is_locally_hidden = 0;
};

struct FakeInvSlotId {
    uint32_t entity_id = 0;
    uint8_t  slot_index = 0;
    uint8_t  pad[3]{};
};

struct FakeItemStack {
    uint32_t id = 0;
    uint32_t data[2]{};
};

struct FakeInventory {
    FakeItemStack slots[8]{};
};

struct FakeSlotSelection {
    FakeInvSlotId vanity[5]{};
    FakeInvSlotId armour[5]{};
    FakeInvSlotId shield{};
    uint32_t      action_item_id = 0;
};

struct FakeEntityWorld {
    struct CreatedRec {
        uint32_t         id = 0;
        uint32_t         holder_id = 0;
        kvis::VisualGuid guid{};
    };
    struct DestroyedRec {
        uint32_t holder_id = 0;
        uint32_t visual_id = 0;
    };

    std::unordered_map<uint32_t, const FakeItemInfo*> items;
    std::unordered_map<uint32_t, uint8_t>             equipment;
    std::unordered_map<uint32_t, uint8_t>             player_state;
    std::unordered_map<uint32_t, uint8_t>             ag_slots;
    std::unordered_map<uint32_t, FakeDespawnLink>     despawn_links;
    std::unordered_map<uint32_t, FakeHide>            hides;
    std::unordered_map<uint32_t, FakeSlotSelection>   slot_sels;
    std::unordered_map<uint32_t, FakeInventory>       inventories;

    // Queued commands applied at commit_step() to mimic the engine's end-of-step command buffer.
    std::vector<CreatedRec>   pending_creates;
    std::vector<DestroyedRec> pending_destroys;
    std::vector<CreatedRec>   created_log;
    std::vector<DestroyedRec> destroyed_log;
    uint32_t                  next_id = 5000;
    bool                      materialize_creates = true;
    bool                      fail_creates = false;
    uint32_t                  fail_destroys = 0; // next N destroys are refused (engine command buffer full)
    uint32_t                  refused_destroys = 0;

    void commit_step() {
        for (const auto& d : pending_destroys) {
            despawn_links.erase(d.visual_id);
        }
        pending_destroys.clear();
        for (const auto& c : pending_creates) {
            if (materialize_creates) {
                despawn_links[c.id] = FakeDespawnLink{c.holder_id, 0, {}};
            }
        }
        pending_creates.clear();
    }
};

kvis::VisualLayout make_entity_test_layout() {
    kvis::VisualLayout l = make_test_layout();
    l.entity_visuals_valid = true;
    l.despawn_link_hash = 0x7a10128fu;
    l.despawn_link_size = static_cast<uint32_t>(sizeof(FakeDespawnLink));
    l.despawn_link_parent_off = static_cast<uint32_t>(offsetof(FakeDespawnLink, parent_entity_id));
    l.despawn_link_on_death_off = static_cast<uint32_t>(offsetof(FakeDespawnLink, despawn_on_death));
    l.player_in_range_hash = 0x721a46f6u;
    l.player_in_range_size = 1;
    l.hide_valid = true;
    l.hide_size = static_cast<uint32_t>(sizeof(FakeHide));
    l.hide_is_hidden_off = static_cast<uint32_t>(offsetof(FakeHide, is_hidden));
    l.slot_selection_valid = true;
    l.slot_sel_size = static_cast<uint32_t>(sizeof(FakeSlotSelection));
    l.slot_sel_action_item_id_off = static_cast<uint32_t>(offsetof(FakeSlotSelection, action_item_id));
    for (uint32_t i = 0; i <= KILN_VISUAL_FEET; ++i) {
        l.slot_sel_vanity_off[i] = static_cast<uint32_t>(offsetof(FakeSlotSelection, vanity) + i * sizeof(FakeInvSlotId));
        l.slot_sel_armour_off[i] = static_cast<uint32_t>(offsetof(FakeSlotSelection, armour) + i * sizeof(FakeInvSlotId));
    }
    l.slot_sel_shield_off = static_cast<uint32_t>(offsetof(FakeSlotSelection, shield));
    l.slot_id_entity_off = static_cast<uint32_t>(offsetof(FakeInvSlotId, entity_id));
    l.slot_id_index_off = static_cast<uint32_t>(offsetof(FakeInvSlotId, slot_index));
    l.inv_size = static_cast<uint32_t>(sizeof(FakeInventory));
    l.inv_slots_off = static_cast<uint32_t>(offsetof(FakeInventory, slots));
    l.inv_slot_stride = static_cast<uint32_t>(sizeof(FakeItemStack));
    l.inv_slot_count = 8;
    l.inv_slot_id_off = static_cast<uint32_t>(offsetof(FakeItemStack, id));
    return l;
}

kvis::VisualGuid make_guid(uint8_t tag) {
    kvis::VisualGuid g{};
    for (uint8_t i = 0; i < 16; ++i) g.b[i] = static_cast<uint8_t>(tag + i);
    return g;
}

bool ent_copy_in(uintptr_t addr, void* dst, size_t n, void*) {
    if (!addr) return false;
    std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
    return true;
}

bool ent_item_find(uint32_t item_id, const void* reg, const void** out_info, void* user) {
    if (!reg || !out_info || !item_id) return false;
    const auto* w = static_cast<const FakeEntityWorld*>(user);
    auto it = w->items.find(item_id);
    *out_info = (it != w->items.end()) ? it->second : nullptr;
    return true;
}

template <typename Map>
const void* ent_read_map(const Map& m, uint32_t entity_id, uint32_t* out_size) {
    auto it = m.find(entity_id);
    if (it == m.end()) {
        if (out_size) *out_size = 0;
        return nullptr;
    }
    if (out_size) *out_size = static_cast<uint32_t>(sizeof(it->second));
    return &it->second;
}

const void* ent_read_equipment(uint32_t id, uint32_t* sz, void* u) {
    return ent_read_map(static_cast<const FakeEntityWorld*>(u)->equipment, id, sz);
}
const void* ent_read_player_state(uint32_t id, uint32_t* sz, void* u) {
    return ent_read_map(static_cast<const FakeEntityWorld*>(u)->player_state, id, sz);
}
const void* ent_read_ag_slots(uint32_t id, uint32_t* sz, void* u) {
    return ent_read_map(static_cast<const FakeEntityWorld*>(u)->ag_slots, id, sz);
}
const void* ent_read_despawn_link(uint32_t id, uint32_t* sz, void* u) {
    return ent_read_map(static_cast<const FakeEntityWorld*>(u)->despawn_links, id, sz);
}
const void* ent_read_hide(uint32_t id, uint32_t* sz, void* u) {
    return ent_read_map(static_cast<const FakeEntityWorld*>(u)->hides, id, sz);
}
const void* ent_read_slot_sel(uint32_t id, uint32_t* sz, void* u) {
    return ent_read_map(static_cast<const FakeEntityWorld*>(u)->slot_sels, id, sz);
}
const void* ent_read_inventory(uint32_t id, uint32_t* sz, void* u) {
    return ent_read_map(static_cast<const FakeEntityWorld*>(u)->inventories, id, sz);
}

uint32_t ent_create(uint32_t holder_id, const kvis::VisualGuid& guid, void* u) {
    auto* w = static_cast<FakeEntityWorld*>(u);
    if (w->fail_creates) return 0;
    const uint32_t id = w->next_id++;
    w->pending_creates.push_back({id, holder_id, guid});
    w->created_log.push_back({id, holder_id, guid});
    return id;
}

bool ent_destroy(uint32_t holder_id, uint32_t visual_id, void* u) {
    auto* w = static_cast<FakeEntityWorld*>(u);
    if (w->fail_destroys > 0) {
        --w->fail_destroys;
        ++w->refused_destroys;
        return false;
    }
    w->pending_destroys.push_back({holder_id, visual_id});
    w->destroyed_log.push_back({holder_id, visual_id});
    return true;
}

kvis::EntityVisualOps make_ent_ops(FakeEntityWorld* w) {
    return kvis::EntityVisualOps{
        &ent_copy_in,
        &ent_item_find,
        &ent_read_equipment,
        &ent_read_player_state,
        &ent_read_ag_slots,
        &ent_read_despawn_link,
        &ent_read_hide,
        &ent_read_slot_sel,
        &ent_read_inventory,
        &ent_create,
        &ent_destroy,
        w,
    };
}

void test_non_player_visual_entities() {
    const kvis::VisualLayout layout = make_entity_test_layout();
    kvis::Store store;
    kvis::EntityVisualTracker tracker;
    FakeEntityWorld w;
    const kvis::EntityVisualOps ops = make_ent_ops(&w);
    const int dummy_reg = 1;

    // Item catalog: weapons, shields, rigid headgear, skinned helmet (zero visualEntity), and invalid-slot painting.
    FakeItemInfo sword_a{}, sword_b{}, sword_a_reskin{}, shield_a{}, crown{}, helm_skinned{}, painting{};
    sword_a.item_id = 1001;        sword_a.equip_slot = 1;        sword_a.visual_entity = make_guid(0x10);
    sword_b.item_id = 1002;        sword_b.equip_slot = 1;        sword_b.visual_entity = make_guid(0x20);
    sword_a_reskin.item_id = 1003; sword_a_reskin.equip_slot = 1; sword_a_reskin.visual_entity = make_guid(0x10);
    shield_a.item_id = 2001;       shield_a.equip_slot = 6;       shield_a.visual_entity = make_guid(0x30);
    crown.item_id = 3001;          crown.equip_slot = 10;         crown.visual_entity = make_guid(0x40);
    helm_skinned.item_id = 3002;   helm_skinned.equip_slot = 10;  // visual_entity is zero
    painting.item_id = 9001;       painting.equip_slot = 0;       painting.visual_entity = make_guid(0x90); // Invalid!

    for (const FakeItemInfo* p : {&sword_a, &sword_b, &sword_a_reskin, &shield_a, &crown, &helm_skinned, &painting}) {
        w.items[p->item_id] = p;
    }

    const uint32_t villager = 2022; // Townsfolk: ServerAnimationGraphSlotComponent + SlotSelection + Inventory + Hide, NO Equipment/PlayerState
    const uint32_t crafter = 2023;  // Crafter: ServerAnimationGraphSlotComponent only (no SlotSelection)
    const uint32_t player = 101;    // Player: Equipment + PlayerState + ServerAnimationGraphSlotComponent
    const uint32_t prop = 3000;     // Static prop: no ServerAnimationGraphSlotComponent
    const uint32_t inv_ent = 4000;

    w.ag_slots[villager] = 1;
    w.hides[villager] = FakeHide{0, 0};
    w.slot_sels[villager] = FakeSlotSelection{};
    w.inventories[inv_ent] = FakeInventory{};

    w.ag_slots[crafter] = 1;

    w.ag_slots[player] = 1;
    w.equipment[player] = 1;
    w.player_state[player] = 1;

    const KilnOwner mod_a = 10;
    const KilnOwner mod_b = 20;

    auto step = [&](uint64_t session = 1) {
        tracker.reconcile(store, layout, ops, &dummy_reg, session);
        w.commit_step();
    };

    // 1. Without APPLY_WHEN_EMPTY on empty villager & crafter: nothing spawns.
    auto ov = make_ov(villager, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_a.item_id);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    ov = make_ov(crafter, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_a.item_id);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    step();
    CHECK_EQ(w.created_log.size(), 0u);
    CHECK_EQ(tracker.tracked_count(), 0u);

    // 2. Real item in SlotSelection (actionItem / shield -> Inventory) activates non-ApplyWhenEmpty overrides!
    w.slot_sels[villager].action_item_id = 777;
    w.slot_sels[villager].shield = FakeInvSlotId{inv_ent, 2, {}};
    w.inventories[inv_ent].slots[2].id = 888;
    ov = make_ov(villager, KILN_VISUAL_SHIELD, KILN_VISUAL_ITEM, shield_a.item_id);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    step();
    CHECK_EQ(w.created_log.size(), 2u);
    CHECK(tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND) != 0u);
    CHECK(tracker.spawned_entity_for(villager, KILN_VISUAL_SHIELD) != 0u);

    // Remove real items from SlotSelection: non-ApplyWhenEmpty overrides clean up cleanly.
    w.slot_sels[villager].action_item_id = 0;
    w.inventories[inv_ent].slots[2].id = 0;
    step();
    CHECK_EQ(w.destroyed_log.size(), 2u);
    CHECK_EQ(tracker.tracked_count(), 0u);

    // 3. APPLY_WHEN_EMPTY on villager (MainHand + Shield + rigid Head + skinned Head) and crafter,
    //    plus Player (skipped!), static prop (skipped!), painting (Invalid equip slot skipped!),
    //    and LOCAL_PREVIEW (ignored on server!).
    w.created_log.clear();
    w.destroyed_log.clear();
    CHECK_EQ(store.clear_owner(mod_a), KILN_OK);

    ov = make_ov(villager, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_a.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    ov = make_ov(villager, KILN_VISUAL_SHIELD, KILN_VISUAL_ITEM, shield_a.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    ov = make_ov(villager, KILN_VISUAL_HEAD, KILN_VISUAL_ITEM, crown.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    ov = make_ov(villager, KILN_VISUAL_UPPER_BODY, KILN_VISUAL_ITEM, helm_skinned.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    ov = make_ov(crafter, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_a.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    ov = make_ov(crafter, KILN_VISUAL_SHIELD, KILN_VISUAL_ITEM, painting.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    ov = make_ov(crafter, KILN_VISUAL_HEAD, KILN_VISUAL_ITEM, crown.item_id, 0,
                 KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY | KILN_VISUAL_FLAG_LOCAL_PREVIEW);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    ov = make_ov(player, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_a.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    ov = make_ov(prop, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_a.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);

    step();
    // Expect exactly 4 spawns: villager MainHand, Shield, Head (crown), crafter MainHand.
    CHECK_EQ(w.created_log.size(), 4u);
    CHECK_EQ(tracker.tracked_count(), 4u);
    const uint32_t v_sword_id = tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND);
    const uint32_t v_shield_id = tracker.spawned_entity_for(villager, KILN_VISUAL_SHIELD);
    const uint32_t v_crown_id = tracker.spawned_entity_for(villager, KILN_VISUAL_HEAD);
    const uint32_t c_sword_id = tracker.spawned_entity_for(crafter, KILN_VISUAL_MAIN_HAND);
    CHECK(v_sword_id != 0u && v_shield_id != 0u && v_crown_id != 0u && c_sword_id != 0u);
    CHECK_EQ(tracker.spawned_entity_for(villager, KILN_VISUAL_UPPER_BODY), 0u);
    CHECK_EQ(tracker.spawned_entity_for(crafter, KILN_VISUAL_SHIELD), 0u);
    CHECK_EQ(tracker.spawned_entity_for(crafter, KILN_VISUAL_HEAD), 0u);
    CHECK_EQ(tracker.spawned_entity_for(player, KILN_VISUAL_MAIN_HAND), 0u);
    CHECK_EQ(tracker.spawned_entity_for(prop, KILN_VISUAL_MAIN_HAND), 0u);

    // Steady-state step: zero additional creates or destroys.
    step();
    CHECK_EQ(w.created_log.size(), 4u);
    CHECK_EQ(w.destroyed_log.size(), 0u);

    // 4. Same visualEntity GUID across two item IDs does not flicker (no destroy/respawn).
    ov = make_ov(villager, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_a_reskin.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    step();
    CHECK_EQ(w.created_log.size(), 4u);
    CHECK_EQ(w.destroyed_log.size(), 0u);
    CHECK_EQ(tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND), v_sword_id);

    // 5. Higher-priority mod swaps weapon -> destroys old entity and creates new entity.
    ov = make_ov(villager, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_b.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY, 10);
    CHECK_EQ(store.set(mod_b, &ov), KILN_OK);
    step();
    CHECK_EQ(w.destroyed_log.size(), 1u);
    CHECK_EQ(w.destroyed_log.back().visual_id, v_sword_id);
    CHECK_EQ(w.created_log.size(), 5u);
    const uint32_t v_sword_b_id = tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND);
    CHECK(v_sword_b_id != 0u && v_sword_b_id != v_sword_id);
    CHECK(w.created_log.back().guid == sword_b.visual_entity);

    // 6. Mod B sets Hide -> destroys weapon; Mod B retires (unloads) -> falls back to Mod A's sword_a_reskin!
    ov = make_ov(villager, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_HIDE, 0, 0, 0, 20);
    CHECK_EQ(store.set(mod_b, &ov), KILN_OK);
    step();
    CHECK_EQ(tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND), 0u);
    CHECK_EQ(w.destroyed_log.size(), 2u);
    CHECK_EQ(w.destroyed_log.back().visual_id, v_sword_b_id);

    store.retire_owner(mod_b);
    step();
    const uint32_t v_sword_fallback = tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND);
    CHECK(v_sword_fallback != 0u);
    CHECK(w.created_log.back().guid == sword_a_reskin.visual_entity);

    // 7. Holder Hide.isHidden = 1 destroys all villager visual entities; unhiding respawns them.
    w.hides[villager].is_hidden = 1;
    step();
    CHECK_EQ(tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND), 0u);
    CHECK_EQ(tracker.spawned_entity_for(villager, KILN_VISUAL_SHIELD), 0u);
    CHECK_EQ(tracker.spawned_entity_for(villager, KILN_VISUAL_HEAD), 0u);
    CHECK_EQ(tracker.spawned_entity_for(crafter, KILN_VISUAL_MAIN_HAND), c_sword_id); // unaffected
    w.hides[villager].is_hidden = 0;
    step();
    CHECK(tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND) != 0u);
    CHECK(tracker.spawned_entity_for(villager, KILN_VISUAL_SHIELD) != 0u);
    CHECK(tracker.spawned_entity_for(villager, KILN_VISUAL_HEAD) != 0u);

    // 8. Holder despawn (loses ServerAnimationGraphSlotComponent):
    //    - If engine DespawnLink already removed visual entity -> no redundant destroy.
    //    - If visual entity still alive -> destroy IS issued.
    const uint32_t v_mh_before_despawn = tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND);
    const uint32_t v_sh_before_despawn = tracker.spawned_entity_for(villager, KILN_VISUAL_SHIELD);
    const uint32_t v_hd_before_despawn = tracker.spawned_entity_for(villager, KILN_VISUAL_HEAD);
    step(); // let all 3 be seen_alive and move past created_step + 1
    step();
    w.destroyed_log.clear();
    w.ag_slots.erase(villager);
    w.despawn_links.erase(v_sh_before_despawn); // pretend engine despawn_link already removed shield
    step();
    CHECK_EQ(w.destroyed_log.size(), 2u); // only the 2 still-alive visuals destroyed
    for (const auto& d : w.destroyed_log) {
        CHECK(d.visual_id == v_mh_before_despawn || d.visual_id == v_hd_before_despawn);
    }
    CHECK_EQ(tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND), 0u);

    // 9. 1-tick set-then-clear destroys entity even before materialization/seen_alive.
    w.ag_slots[villager] = 1;
    CHECK_EQ(store.clear_owner(mod_a), KILN_OK);
    step();
    w.created_log.clear();
    w.destroyed_log.clear();
    ov = make_ov(villager, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_a.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    w.materialize_creates = false;
    step();
    CHECK_EQ(w.created_log.size(), 1u);
    const uint32_t quick_id = tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND);
    CHECK(quick_id != 0u);
    CHECK_EQ(store.clear_slot(mod_a, villager, KILN_VISUAL_MAIN_HAND, 0), KILN_OK);
    step();
    CHECK_EQ(w.destroyed_log.size(), 1u);
    CHECK_EQ(w.destroyed_log.back().visual_id, quick_id);
    CHECK_EQ(tracker.tracked_count(), 0u);

    // 10. Never-materializing entity stops retrying after 2 steps; clearing & re-setting retries cleanly.
    w.created_log.clear();
    ov = make_ov(villager, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_a.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    step(); // creates (step N)
    step(); // step N+1: grace wait
    step(); // step N+2: marked failed, no respawn
    step(); // stays failed
    CHECK_EQ(w.created_log.size(), 1u);
    CHECK_EQ(tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND), 0u);

    // Switching to another GUID resets failure and spawns once materialization works again.
    w.materialize_creates = true;
    ov = make_ov(villager, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_b.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    step();
    CHECK_EQ(w.created_log.size(), 2u);
    CHECK(tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND) != 0u);

    // 11. External destruction after seen_alive respawns up to kMaxSpawnAttempts, then stops.
    w.created_log.clear();
    step(); // seen_alive = true (attempts == 1)
    uint32_t cur = tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND);
    w.despawn_links.erase(cur);
    step(); // respawns (attempts == 2)
    CHECK_EQ(w.created_log.size(), 1u);
    step(); // seen_alive = true
    cur = tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND);
    w.despawn_links.erase(cur);
    step(); // respawns (attempts == 3)
    CHECK_EQ(w.created_log.size(), 2u);
    step(); // seen_alive = true
    cur = tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND);
    w.despawn_links.erase(cur);
    step(); // hits cap -> failed, no more respawn
    step();
    CHECK_EQ(w.created_log.size(), 2u);
    CHECK_EQ(tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND), 0u);

    // 12. World session transition resets tracked state without destroying stale IDs, then spawns fresh in session 2.
    CHECK_EQ(store.clear_owner(mod_a), KILN_OK);
    step(1);
    ov = make_ov(villager, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_a.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    step(1);
    const uint32_t s1_id = tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND);
    CHECK(s1_id != 0u);
    w.destroyed_log.clear();
    w.created_log.clear();
    step(2); // session changed from 1 -> 2
    CHECK_EQ(w.destroyed_log.size(), 0u); // never destroy session-1 id in session 2!
    CHECK_EQ(w.created_log.size(), 1u);
    CHECK(tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND) != s1_id);
}

// CmdDestroyEntity refuses when the job's command buffer is full (docs/re/impact.md: "fail soft ... try their destroy
// again in the next step"; the game's equipment_visuals keeps its cached id). A refused destroy must not orphan the
// visual entity, and a weapon swap must not spawn the new weapon while the old one is still alive.
void test_non_player_visual_destroy_retry() {
    const kvis::VisualLayout layout = make_entity_test_layout();
    kvis::Store store;
    kvis::EntityVisualTracker tracker;
    FakeEntityWorld w;
    const kvis::EntityVisualOps ops = make_ent_ops(&w);
    const int dummy_reg = 1;

    FakeItemInfo sword_a{}, sword_b{};
    sword_a.item_id = 1001; sword_a.equip_slot = 1; sword_a.visual_entity = make_guid(0x10);
    sword_b.item_id = 1002; sword_b.equip_slot = 1; sword_b.visual_entity = make_guid(0x20);
    w.items[sword_a.item_id] = &sword_a;
    w.items[sword_b.item_id] = &sword_b;

    const uint32_t villager = 2022;
    w.ag_slots[villager] = 1;
    const KilnOwner mod_a = 10;

    auto step = [&]() {
        tracker.reconcile(store, layout, ops, &dummy_reg, 1);
        w.commit_step();
    };

    // 1. Clear while the buffer refuses the destroy: the entity stays tracked and the destroy is retried next step.
    auto ov = make_ov(villager, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_a.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    step();
    step();
    step();
    const uint32_t first = tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND);
    CHECK(first != 0u);
    CHECK_EQ(w.created_log.size(), 1u);

    w.fail_destroys = 1;
    CHECK_EQ(store.clear_slot(mod_a, villager, KILN_VISUAL_MAIN_HAND, 0), KILN_OK);
    step();
    CHECK_EQ(w.refused_destroys, 1u);
    CHECK(w.despawn_links.count(first) == 1u); // still alive in the world
    CHECK_EQ(tracker.tracked_count(), 1u);     // so it must still be tracked
    step();
    CHECK_EQ(w.destroyed_log.size(), 1u);
    if (!w.destroyed_log.empty()) CHECK_EQ(w.destroyed_log.back().visual_id, first);
    CHECK(w.despawn_links.count(first) == 0u);
    CHECK_EQ(tracker.tracked_count(), 0u);
    step();
    CHECK_EQ(w.destroyed_log.size(), 1u); // no double destroy

    // 2. Weapon swap while the buffer refuses the destroy: no second weapon until the old one is destroyed.
    w.created_log.clear();
    w.destroyed_log.clear();
    w.refused_destroys = 0;
    ov = make_ov(villager, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_a.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    step();
    step();
    step();
    const uint32_t old_id = tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND);
    CHECK(old_id != 0u);
    CHECK_EQ(w.created_log.size(), 1u);

    w.fail_destroys = 1;
    ov = make_ov(villager, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_ITEM, sword_b.item_id, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod_a, &ov), KILN_OK);
    step();
    CHECK_EQ(w.refused_destroys, 1u);
    CHECK_EQ(w.created_log.size(), 1u); // the new weapon waits for the old one's destroy
    CHECK_EQ(tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND), old_id);
    step();
    CHECK_EQ(w.destroyed_log.size(), 1u);
    if (!w.destroyed_log.empty()) CHECK_EQ(w.destroyed_log.back().visual_id, old_id);
    CHECK_EQ(w.created_log.size(), 2u);
    if (w.created_log.size() == 2u) CHECK(w.created_log.back().guid == sword_b.visual_entity);
    const uint32_t new_id = tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND);
    CHECK(new_id != 0u && new_id != old_id);
    step();
    step();
    CHECK_EQ(w.created_log.size(), 2u);
    CHECK_EQ(w.destroyed_log.size(), 1u);
    CHECK_EQ(tracker.spawned_entity_for(villager, KILN_VISUAL_MAIN_HAND), new_id);
}

void test_concurrent_rcu_reads_and_writes() {
    const kvis::VisualLayout layout = make_test_layout();
    kvis::Store store;
    FakeWorld world;
    kvis::VisualMemOps mem{host_copy_in, host_copy_out, host_current_entity_id, host_item_registry_find, &world};

    FakeItemInfo g1{}, g2{}, g_base{}, h_base{}, h1{}, h2{};
    g_base.item_id = 700; g_base.equip_slot = 35; g_base.placed_entity = {1, 1};
    g1.item_id = 701;     g1.equip_slot = 35;     g1.placed_entity = {2, 2};
    g2.item_id = 702;     g2.equip_slot = 35;     g2.placed_entity = {3, 3};
    h_base.item_id = 800; h_base.hide_mask = 0x1u; h_base.blend_shape_mask = 0x1u;
    h1.item_id = 801;     h1.hide_mask = 0x2u;     h1.blend_shape_mask = 0x2u;
    h2.item_id = 802;     h2.hide_mask = 0x4u;     h2.blend_shape_mask = 0x4u;
    for (const FakeItemInfo* p : {&g_base, &g1, &g2, &h_base, &h1, &h2}) {
        world.items[p->item_id] = p;
    }

    int dummy_ctx = 1, dummy_reg = 2;
    world.ctx_entities[&dummy_ctx] = 1234;
    world.base_slots[15].item_id = h_base.item_id;
    world.base_slots[15].item_info = &h_base;
    FakeSpawnIter iter{&dummy_ctx, &dummy_reg};
    FakeResolveParams eq_params{&dummy_ctx, &dummy_reg};

    FakeWorld eq_world = world;
    kvis::VisualMemOps eq_mem{host_copy_in, host_copy_out, host_current_entity_id, host_item_registry_find, &eq_world};

    std::atomic<bool> stop{false};
    std::vector<std::thread> readers;
    for (int t = 0; t < 4; ++t) {
        readers.emplace_back([&]() {
            while (!stop.load(std::memory_order_relaxed)) {
                uintptr_t rax = reinterpret_cast<uintptr_t>(&g_base);
                store.apply_glider_spawn(layout, mem, reinterpret_cast<uintptr_t>(&iter), &rax);
                assert(rax == reinterpret_cast<uintptr_t>(&g_base) ||
                       rax == reinterpret_cast<uintptr_t>(&g1) ||
                       rax == reinterpret_cast<uintptr_t>(&g2));
            }
        });
    }
    readers.emplace_back([&]() {
        kvis::GameVisualSlot local_out[24]{};
        kvis::GameVisualSpan local_span{local_out, 24};
        while (!stop.load(std::memory_order_relaxed)) {
            uint32_t hide = 0;
            uint32_t blend = 0;
            store.apply_equipment_visuals(layout, eq_mem, &local_span, &hide, &blend, &eq_params,
                                          fake_orig_resolve, &eq_world);
            assert(local_out[15].item_info == &h_base ||
                   local_out[15].item_info == &h1 ||
                   local_out[15].item_info == &h2);
        }
    });

    readers.emplace_back([&]() {
        std::vector<kvis::EntityEffective> ents;
        while (!stop.load(std::memory_order_relaxed)) {
            store.copy_equipment_entities(&ents);
            for (const auto& e : ents) {
                assert(e.has_any_equipment);
                assert(e.entity_id == 1234u);
            }
        }
    });

    for (int i = 0; i < 400; ++i) {
        const KilnOwner o = static_cast<KilnOwner>((i % 3) + 1);
        const uint32_t g_item = (i & 1) ? 701u : 702u;
        const uint32_t h_item = (i & 1) ? 801u : 802u;
        const auto gov = make_ov(1234, KILN_VISUAL_GLIDER, KILN_VISUAL_ITEM, g_item, 0, 0, i % 5);
        const auto hov = make_ov(1234, KILN_VISUAL_HEAD, KILN_VISUAL_ITEM, h_item, 0, 0, i % 5);
        CHECK_EQ(store.set(o, &gov), KILN_OK);
        CHECK_EQ(store.set(o, &hov), KILN_OK);
        if ((i % 17) == 0) {
            CHECK_EQ(store.clear_slot(o, 1234, KILN_VISUAL_GLIDER, 0), KILN_OK);
            CHECK_EQ(store.clear_slot(o, 1234, KILN_VISUAL_HEAD, 0), KILN_OK);
        }
        if ((i % 20) == 19) {
            const KilnOwner ephemeral = static_cast<KilnOwner>(10 + (i / 20));
            const auto eov = make_ov(1234, KILN_VISUAL_GLIDER, KILN_VISUAL_ITEM, 701u, 0, 0, 10);
            CHECK_EQ(store.set(ephemeral, &eov), KILN_OK);
            store.retire_owner(ephemeral);
        }
        if ((i % 29) == 0) {
            CHECK_EQ(store.clear_owner(o), KILN_OK);
        }
    }
    stop.store(true, std::memory_order_relaxed);
    for (auto& th : readers) th.join();
}

// ---- v2: colours, KEEP mode, BASE_LAYER, colour copies ----

// An ItemInfo with a colour setup: the equipment prefix the other tests use, then itemColorCombinationSetup.
struct FakeColorItem {
    FakeItemInfo base{};
    uint8_t      pad[24]{};
    uint32_t     color0 = 0;
    uint32_t     color1 = 0;
    uint32_t     color2 = 0;
    uint8_t      is_set = 0;
    uint8_t      tail[7]{};
};

uint64_t g_test_now_ms = 1000;
uint64_t test_clock() { return g_test_now_ms; }

kvis::VisualLayout make_color_layout() {
    kvis::VisualLayout l = make_test_layout();
    l.colors_valid = true;
    l.item_info_size = static_cast<uint32_t>(sizeof(FakeColorItem));
    l.color_off[0] = static_cast<uint32_t>(offsetof(FakeColorItem, color0));
    l.color_off[1] = static_cast<uint32_t>(offsetof(FakeColorItem, color1));
    l.color_off[2] = static_cast<uint32_t>(offsetof(FakeColorItem, color2));
    l.color_is_set_off = static_cast<uint32_t>(offsetof(FakeColorItem, is_set));
    return l;
}

KilnVisualColors make_colors(uint32_t c0, uint32_t c1, uint32_t c2) {
    KilnVisualColors c{};
    c.color0 = c0;
    c.color1 = c1;
    c.color2 = c2;
    return c;
}

void test_colors_validation() {
    kvis::Store store;
    const KilnOwner owner = 7;
    const uint32_t player = 500;
    const KilnVisualColors red = make_colors(0xff0000ffu, 0xff00ff00u, 0xffff0000u);

    // set / set_batch (v1 shapes) carry no colours: the flag is refused.
    KilnVisualOverride keep_col = make_ov(player, KILN_VISUAL_UPPER_BODY, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    CHECK_EQ(store.set(owner, &keep_col), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(store.set_batch(owner, &keep_col, 1), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(store.set_ex(owner, &keep_col, nullptr), KILN_ERR_INVALID_ARGUMENT);

    // COLORS on HIDE, on GLIDER; KEEP on GLIDER; KEEP with an item id; reserved colours word; unknown mode 4.
    KilnVisualOverride hide_col = make_ov(player, KILN_VISUAL_HEAD, KILN_VISUAL_HIDE, 0, 0, KILN_VISUAL_FLAG_COLORS);
    CHECK_EQ(store.set_ex(owner, &hide_col, &red), KILN_ERR_INVALID_ARGUMENT);
    KilnVisualOverride glider_col = make_ov(player, KILN_VISUAL_GLIDER, KILN_VISUAL_ITEM, 99, 0, KILN_VISUAL_FLAG_COLORS);
    CHECK_EQ(store.set_ex(owner, &glider_col, &red), KILN_ERR_INVALID_ARGUMENT);
    KilnVisualOverride glider_keep = make_ov(player, KILN_VISUAL_GLIDER, KILN_VISUAL_KEEP);
    CHECK_EQ(store.set(owner, &glider_keep), KILN_ERR_INVALID_ARGUMENT);
    KilnVisualOverride keep_item = make_ov(player, KILN_VISUAL_HEAD, KILN_VISUAL_KEEP, 12);
    CHECK_EQ(store.set(owner, &keep_item), KILN_ERR_INVALID_ARGUMENT);
    KilnVisualColors bad = red;
    bad.reserved = 1;
    CHECK_EQ(store.set_ex(owner, &keep_col, &bad), KILN_ERR_INVALID_ARGUMENT);
    KilnVisualOverride mode4 = make_ov(player, KILN_VISUAL_HEAD, 4u);
    CHECK_EQ(store.set(owner, &mode4), KILN_ERR_INVALID_ARGUMENT);
    uint32_t ents = 9, entries = 9;
    store.get_counts(&ents, &entries);
    CHECK_EQ(entries, 0u);

    // KEEP + COLORS through set_ex; the v1 reader sees the entry, the v2 reader its colours too.
    CHECK_EQ(store.set_ex(owner, &keep_col, &red), KILN_OK);
    KilnVisualOverride got{};
    got.size = sizeof(got);
    KilnVisualColors got_c{};
    CHECK_EQ(store.get_effective_ex(player, KILN_VISUAL_UPPER_BODY, &got, &got_c), KILN_OK);
    CHECK_EQ(got.mode, static_cast<uint32_t>(KILN_VISUAL_KEEP));
    CHECK((got.flags & KILN_VISUAL_FLAG_COLORS) != 0);
    CHECK_EQ(got_c.color0, red.color0);
    CHECK_EQ(got_c.color1, red.color1);
    CHECK_EQ(got_c.color2, red.color2);
    KilnVisualOverride got_v1{};
    got_v1.size = sizeof(got_v1);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_UPPER_BODY, &got_v1), KILN_OK);
    CHECK_EQ(got_v1.mode, static_cast<uint32_t>(KILN_VISUAL_KEEP));
    CHECK_EQ(store.get_effective_ex(player, KILN_VISUAL_UPPER_BODY, &got, nullptr), KILN_OK);

    // KEEP without colours through the v1 shape: only the dye changes.
    KilnVisualOverride keep_dye = make_ov(player, KILN_VISUAL_HEAD, KILN_VISUAL_KEEP, 0, 901, KILN_VISUAL_FLAG_OVERRIDE_DYE);
    CHECK_EQ(store.set(owner, &keep_dye), KILN_OK);
    CHECK_EQ(store.get_effective_ex(player, KILN_VISUAL_HEAD, &got, &got_c), KILN_OK);
    CHECK_EQ(got.dye_item_id, 901u);
    CHECK_EQ(got_c.color0, 0u);  // no COLORS flag: no colours reported

    // set_batch_ex: colours parallel to the entries; an entry without COLORS keeps no colours.
    KilnVisualOverride batch[2] = {
        make_ov(player, KILN_VISUAL_ARMS, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS),
        make_ov(player, KILN_VISUAL_FEET, KILN_VISUAL_ITEM, 33),
    };
    const KilnVisualColors batch_c[2] = {make_colors(1, 2, 3), make_colors(4, 5, 6)};
    CHECK_EQ(store.set_batch_ex(owner, batch, batch_c, 2), KILN_OK);
    CHECK_EQ(store.get_effective_ex(player, KILN_VISUAL_ARMS, &got, &got_c), KILN_OK);
    CHECK_EQ(got_c.color2, 3u);
    CHECK_EQ(store.get_effective_ex(player, KILN_VISUAL_FEET, &got, &got_c), KILN_OK);
    CHECK_EQ(got_c.color0, 0u);
    // A batch with a COLORS entry and no colour array is refused whole.
    KilnVisualOverride batch2[2] = {
        make_ov(player, KILN_VISUAL_SHIELD, KILN_VISUAL_ITEM, 40),
        make_ov(player, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS),
    };
    CHECK_EQ(store.set_batch_ex(owner, batch2, nullptr, 2), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_SHIELD, &got), KILN_ERR_NOT_FOUND);
}

void test_base_layer_precedence() {
    kvis::Store store;
    const uint32_t player = 600;
    const KilnOwner kiln_items = 90;   // higher owner id, base layer, highest priority
    const KilnOwner mod = 3;           // low owner id, low priority, normal layer
    const KilnVisualColors c = make_colors(10, 20, 30);

    KilnVisualOverride base = make_ov(player, KILN_VISUAL_UPPER_BODY, KILN_VISUAL_KEEP, 0, 0,
                                      KILN_VISUAL_FLAG_COLORS | KILN_VISUAL_FLAG_BASE_LAYER, 1000);
    CHECK_EQ(store.set_ex(kiln_items, &base, &c), KILN_OK);
    KilnVisualOverride got{};
    got.size = sizeof(got);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_UPPER_BODY, &got), KILN_OK);
    CHECK((got.flags & KILN_VISUAL_FLAG_BASE_LAYER) != 0);

    KilnVisualOverride swap = make_ov(player, KILN_VISUAL_UPPER_BODY, KILN_VISUAL_ITEM, 21, 0, 0, -50);
    CHECK_EQ(store.set(mod, &swap), KILN_OK);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_UPPER_BODY, &got), KILN_OK);
    CHECK_EQ(got.mode, static_cast<uint32_t>(KILN_VISUAL_ITEM));  // the mod wins whatever the priorities
    CHECK_EQ(got.item_id, 21u);

    // Among base entries, priority then owner as before.
    KilnVisualOverride base2 = make_ov(player, KILN_VISUAL_HEAD, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_BASE_LAYER, 5);
    KilnVisualOverride base3 = make_ov(player, KILN_VISUAL_HEAD, KILN_VISUAL_KEEP, 0, 0,
                                       KILN_VISUAL_FLAG_BASE_LAYER | KILN_VISUAL_FLAG_CLEAR_DYE, 6);
    CHECK_EQ(store.set(kiln_items, &base2), KILN_OK);
    CHECK_EQ(store.set(mod, &base3), KILN_OK);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_HEAD, &got), KILN_OK);
    CHECK((got.flags & KILN_VISUAL_FLAG_CLEAR_DYE) != 0);

    // The mod clears: Kiln's base entry shows again.
    CHECK_EQ(store.clear_slot(mod, player, KILN_VISUAL_UPPER_BODY, 0), KILN_OK);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_UPPER_BODY, &got), KILN_OK);
    CHECK_EQ(got.mode, static_cast<uint32_t>(KILN_VISUAL_KEEP));

    // A local preview still wins over everything.
    KilnVisualOverride preview = make_ov(player, KILN_VISUAL_UPPER_BODY, KILN_VISUAL_HIDE, 0, 0,
                                         KILN_VISUAL_FLAG_LOCAL_PREVIEW | KILN_VISUAL_FLAG_BASE_LAYER);
    CHECK_EQ(store.set(mod, &preview), KILN_OK);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_UPPER_BODY, &got), KILN_OK);
    CHECK_EQ(got.mode, static_cast<uint32_t>(KILN_VISUAL_HIDE));
}

void test_colors_apply_and_copies() {
    const kvis::VisualLayout layout = make_color_layout();
    kvis::Store store;
    store.color_copies().set_clock(&test_clock);
    g_test_now_ms = 1000;
    FakeWorld world;
    kvis::VisualMemOps mem{host_copy_in, host_copy_out, host_current_entity_id, host_item_registry_find, &world};

    FakeColorItem helm{}, helm_xmog{}, chest{}, dye_red{}, dye_blue{};
    helm.base.item_id = 10;
    helm_xmog.base.item_id = 11;
    chest.base.item_id = 20;
    chest.color0 = 0x11111111u;
    chest.is_set = 1;
    dye_red.base.item_id = 900;
    dye_red.color0 = 0xff0000ffu;
    dye_red.is_set = 1;
    dye_red.tail[3] = 0x5a;  // a byte the copy must carry over from the real dye
    dye_blue.base.item_id = 901;
    dye_blue.color0 = 0xffff0000u;
    dye_blue.is_set = 1;
    for (const FakeColorItem* p : {&helm, &helm_xmog, &chest, &dye_red, &dye_blue})
        world.items[p->base.item_id] = &p->base;

    int ctx_a = 1, ctx_b = 2, reg = 3, reg2 = 4;
    const uint32_t ent_a = 41, ent_b = 42;
    world.ctx_entities[&ctx_a] = ent_a;
    world.ctx_entities[&ctx_b] = ent_b;

    world.base_slots[15].item_id = helm.base.item_id;  // head: helm, no dye
    world.base_slots[15].item_info = &helm.base;
    world.base_slots[16].item_id = chest.base.item_id;  // upper body: chest dyed red
    world.base_slots[16].item_info = &chest.base;
    world.base_slots[16].dye_palette_item_id = dye_red.base.item_id;
    world.base_slots[16].dye_item_info = &dye_red.base;

    kvis::GameVisualSlot out[24]{};
    kvis::GameVisualSpan span{out, 24};
    auto resolve = [&](const void* ctx, const void* registry) {
        FakeResolveParams params{ctx, registry};
        uint32_t hide = 0, blend = 0;
        std::memset(out, 0, sizeof(out));
        store.apply_equipment_visuals(layout, mem, &span, &hide, &blend, &params, fake_orig_resolve, &world);
    };

    const KilnOwner owner = 8;
    const KilnVisualColors green = make_colors(0xff00ff00u, 0xff010203u, 0x80405060u);
    const KilnVisualColors pink = make_colors(0xffcc88ffu, 0u, 0u);

    // KEEP + COLORS on the dyed chest: same item, same dye id (the game's previews show it), dye pointer = a copy.
    KilnVisualOverride keep = make_ov(ent_a, KILN_VISUAL_UPPER_BODY, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    CHECK_EQ(store.set_ex(owner, &keep, &green), KILN_OK);
    resolve(&ctx_a, &reg);
    CHECK_EQ(out[16].item_info, &chest.base);
    CHECK_EQ(out[16].item_id, chest.base.item_id);
    CHECK_EQ(out[16].dye_palette_item_id, dye_red.base.item_id);
    const auto* copy = static_cast<const FakeColorItem*>(out[16].dye_item_info);
    CHECK(copy != nullptr);
    CHECK(copy != &dye_red);
    if (copy) {
        CHECK_EQ(copy->color0, green.color0);
        CHECK_EQ(copy->color1, green.color1);
        CHECK_EQ(copy->color2, green.color2);
        CHECK_EQ(copy->is_set, 1);
        CHECK_EQ(copy->base.item_id, dye_red.base.item_id);  // a real dye's data
        CHECK_EQ(copy->tail[3], 0x5a);
    }
    CHECK_EQ(dye_red.color0, 0xff0000ffu);  // the real dye is untouched
    CHECK_EQ(store.color_copies().count(), 1u);

    // The same colours on another entity (no dye: the copy came from a dye already) share the copy.
    KilnVisualOverride keep_b = make_ov(ent_b, KILN_VISUAL_HEAD, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    CHECK_EQ(store.set_ex(owner, &keep_b, &green), KILN_OK);
    resolve(&ctx_b, &reg);
    CHECK_EQ(out[15].item_info, &helm.base);
    CHECK_EQ(out[15].dye_palette_item_id, 0u);
    CHECK_EQ(out[15].dye_item_info, static_cast<const void*>(copy));
    CHECK_EQ(store.color_copies().count(), 1u);

    // Other colours: another copy, made from the worn item when there is no dye.
    CHECK_EQ(store.set_ex(owner, &keep_b, &pink), KILN_OK);
    resolve(&ctx_b, &reg);
    const auto* pink_copy = static_cast<const FakeColorItem*>(out[15].dye_item_info);
    CHECK(pink_copy != nullptr && pink_copy != copy);
    if (pink_copy) {
        CHECK_EQ(pink_copy->color0, pink.color0);
        CHECK_EQ(pink_copy->base.item_id, helm.base.item_id);
    }
    CHECK_EQ(store.color_copies().count(), 2u);

    // Another item registry (another world in the process): its own copies.
    resolve(&ctx_b, &reg2);
    CHECK(out[15].dye_item_info != static_cast<const void*>(pink_copy));
    CHECK_EQ(store.color_copies().count(), 3u);

    // ITEM + COLORS: swapped item, coloured.
    KilnVisualOverride swap = make_ov(ent_a, KILN_VISUAL_HEAD, KILN_VISUAL_ITEM, helm_xmog.base.item_id, 0,
                                      KILN_VISUAL_FLAG_COLORS | KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set_ex(owner, &swap, &green), KILN_OK);
    resolve(&ctx_a, &reg);
    CHECK_EQ(out[15].item_info, &helm_xmog.base);
    CHECK_EQ(out[15].dye_item_info, static_cast<const void*>(copy));

    // KEEP on an empty slot: nothing to colour, nothing made.
    KilnVisualOverride keep_empty = make_ov(ent_a, KILN_VISUAL_FEET, KILN_VISUAL_KEEP, 0, 0,
                                            KILN_VISUAL_FLAG_COLORS | KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    const KilnVisualColors odd = make_colors(7, 7, 7);
    CHECK_EQ(store.set_ex(owner, &keep_empty, &odd), KILN_OK);
    resolve(&ctx_a, &reg);
    CHECK_EQ(out[19].item_info, nullptr);
    CHECK_EQ(out[19].dye_item_info, nullptr);
    CHECK_EQ(store.color_copies().count(), 3u);

    // KEEP + CLEAR_DYE without colours: the worn chest loses its dye only.
    KilnVisualOverride clear = make_ov(ent_a, KILN_VISUAL_UPPER_BODY, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_CLEAR_DYE);
    CHECK_EQ(store.set(owner, &clear), KILN_OK);
    resolve(&ctx_a, &reg);
    CHECK_EQ(out[16].item_info, &chest.base);
    CHECK_EQ(out[16].dye_palette_item_id, 0u);
    CHECK_EQ(out[16].dye_item_info, nullptr);
    // KEEP + OVERRIDE_DYE + COLORS: the dye id the previews show is the override's, the world draws the colours.
    KilnVisualOverride dye_col = make_ov(ent_a, KILN_VISUAL_UPPER_BODY, KILN_VISUAL_KEEP, 0, dye_blue.base.item_id,
                                         KILN_VISUAL_FLAG_OVERRIDE_DYE | KILN_VISUAL_FLAG_COLORS);
    CHECK_EQ(store.set_ex(owner, &dye_col, &green), KILN_OK);
    resolve(&ctx_a, &reg);
    CHECK_EQ(out[16].dye_palette_item_id, dye_blue.base.item_id);
    CHECK_EQ(out[16].dye_item_info, static_cast<const void*>(copy));

    // Unused copies go after the grace period; used ones stay.
    CHECK_EQ(store.clear_owner(owner), KILN_OK);
    g_test_now_ms += kvis::kColorCopyGraceMs - 1;
    store.color_copies().reclaim();
    CHECK_EQ(store.color_copies().count(), 3u);
    g_test_now_ms += 2;
    store.color_copies().reclaim();
    CHECK_EQ(store.color_copies().count(), 0u);

    // A layout without colour fields: no copy, the dye stays.
    kvis::VisualLayout plain = make_test_layout();
    CHECK_EQ(store.set_ex(owner, &keep, &green), KILN_OK);
    FakeResolveParams params{&ctx_a, &reg};
    uint32_t hide = 0, blend = 0;
    store.apply_equipment_visuals(plain, mem, &span, &hide, &blend, &params, fake_orig_resolve, &world);
    CHECK_EQ(out[16].dye_item_info, &dye_red.base);
    CHECK_EQ(store.color_copies().count(), 0u);
}

void test_color_copy_cap() {
    const kvis::VisualLayout layout = make_color_layout();
    kvis::ColorCopies copies;
    copies.set_clock(&test_clock);
    g_test_now_ms = 1000;
    FakeWorld world;
    kvis::VisualMemOps mem{host_copy_in, host_copy_out, host_current_entity_id, host_item_registry_find, &world};
    FakeColorItem src{};
    src.base.item_id = 1;
    int reg = 1;
    for (size_t i = 0; i < kvis::kMaxColorCopies; ++i) {
        const KilnVisualColors c = make_colors(static_cast<uint32_t>(i), 0, 0);
        CHECK(copies.acquire(layout, mem, c, &reg, &src) != nullptr);
    }
    CHECK_EQ(copies.count(), kvis::kMaxColorCopies);
    CHECK(!copies.hit_cap());
    const KilnVisualColors one_more = make_colors(0xffffffffu, 1, 1);
    CHECK(copies.acquire(layout, mem, one_more, &reg, &src) == nullptr);
    CHECK(copies.hit_cap());
    // An existing colour set still resolves at the cap.
    CHECK(copies.acquire(layout, mem, make_colors(5, 0, 0), &reg, &src) != nullptr);

    // The refusals are reported, so an author can tell why a recolour shows the dye: the first poll after one reports at once
    // with how many there were; then at most once per kColorCopyCapLogEveryMs, with the count since the last report; never
    // for a colour set that resolved. (g_test_now_ms is the clock; polling takes no allocation.)
    g_test_now_ms = 1000;
    uint64_t refused = 0;
    CHECK(copies.poll_cap_refusals(&refused));  // the one refusal above
    CHECK_EQ(refused, 1u);
    CHECK(!copies.poll_cap_refusals(&refused));  // nothing new
    CHECK(copies.acquire(layout, mem, make_colors(6, 0, 0), &reg, &src) != nullptr);  // resolved: no refusal
    CHECK(!copies.poll_cap_refusals(&refused));
    for (int i = 0; i < 3; ++i) CHECK(copies.acquire(layout, mem, make_colors(0xf0000000u + i, 9, 9), &reg, &src) == nullptr);
    g_test_now_ms = 1000 + kvis::kColorCopyCapLogEveryMs - 1;
    CHECK(!copies.poll_cap_refusals(&refused));  // inside the window: held back, not lost
    g_test_now_ms = 1000 + kvis::kColorCopyCapLogEveryMs;
    CHECK(copies.poll_cap_refusals(&refused));
    CHECK_EQ(refused, 3u);
    CHECK(!copies.poll_cap_refusals(&refused));
    g_test_now_ms = 1000 - 1;  // a clock read that is older than the last report (two threads): still inside the window
    CHECK(copies.acquire(layout, mem, make_colors(0xf0000009u, 9, 9), &reg, &src) == nullptr);
    CHECK(!copies.poll_cap_refusals(&refused));
    g_test_now_ms = 1000;
    g_alloc_count.store(0);
    g_count_allocs.store(true);
    for (int i = 0; i < 100; ++i) (void)copies.poll_cap_refusals(&refused);
    g_count_allocs.store(false);
    CHECK_EQ(g_alloc_count.load(), 0u);
    // A source that cannot be read makes nothing.
    copies.reset();
    world.fail_mem = true;
    CHECK(copies.acquire(layout, mem, one_more, &reg, &src) == nullptr);
    CHECK_EQ(copies.count(), 0u);
}

// Two threads read the clock, then take the lock in the other order: a reclaim whose "now" is older than a copy's last use
// (another render thread just handed that copy out) must not free it. Unsigned now - last_used used to wrap and free it.
void test_color_copy_reclaim_clock_order() {
    const kvis::VisualLayout layout = make_color_layout();
    kvis::ColorCopies copies;
    copies.set_clock(&test_clock);
    FakeWorld world;
    kvis::VisualMemOps mem{host_copy_in, host_copy_out, host_current_entity_id, host_item_registry_find, &world};
    FakeColorItem src{};
    src.base.item_id = 1;
    int reg = 1;

    g_test_now_ms = 50000;
    CHECK(copies.acquire(layout, mem, make_colors(1, 2, 3), &reg, &src) != nullptr);
    g_test_now_ms = 49990;  // Store::set's reclaim read the clock before that acquire took the lock
    copies.reclaim();
    CHECK_EQ(copies.count(), 1u);

    // The same through an acquire's periodic reclaim (its clock read older than the last reclaim and the last use).
    g_test_now_ms = 50000 + kvis::kColorCopyReclaimEveryMs;
    CHECK(copies.acquire(layout, mem, make_colors(4, 5, 6), &reg, &src) != nullptr);
    g_test_now_ms = 50000 + kvis::kColorCopyReclaimEveryMs - 1;
    CHECK(copies.acquire(layout, mem, make_colors(7, 8, 9), &reg, &src) != nullptr);
    CHECK_EQ(copies.count(), 3u);

    // Time going forward still frees what nobody used.
    g_test_now_ms = 50000 + kvis::kColorCopyReclaimEveryMs + kvis::kColorCopyGraceMs + 1;
    copies.reclaim();
    CHECK_EQ(copies.count(), 0u);
    g_test_now_ms = 1000;
}


// ---- preview colours: AppearancePrefix's records (docs/re/building.md 3.2.2) ----

// An appearance record as a fake build lays it out: NOT the stock 0x58 layout, so the code can only be reading the layout.
struct FakeRecord {
    uint8_t  head[8];
    uint8_t  guid[16];     // the model's GUID; zero = this slot draws no model
    uint8_t  mid[20];
    uint32_t color0;
    uint32_t color1;
    uint32_t color2;
    uint8_t  has_colors;
    uint8_t  tail[19];
};

constexpr uint32_t kSentinel = 0xdddddd00u;

kvis::VisualLayout make_preview_layout() {
    kvis::VisualLayout l = make_color_layout();
    l.preview_valid = true;
    l.preview_record_stride = static_cast<uint32_t>(sizeof(FakeRecord));
    l.preview_record_count = 24;
    l.preview_guid_off = static_cast<uint32_t>(offsetof(FakeRecord, guid));
    l.preview_color_off[0] = static_cast<uint32_t>(offsetof(FakeRecord, color0));
    l.preview_color_off[1] = static_cast<uint32_t>(offsetof(FakeRecord, color1));
    l.preview_color_off[2] = static_cast<uint32_t>(offsetof(FakeRecord, color2));
    l.preview_flag_off = static_cast<uint32_t>(offsetof(FakeRecord, has_colors));
    return l;
}

// What AppearancePrefix leaves: a sentinel colour and no colours flag everywhere, a model GUID for slots 15..22 except `empty`.
void fill_records(FakeRecord* r, uint32_t empty) {
    std::memset(r, 0, 24 * sizeof(FakeRecord));
    for (uint32_t j = 0; j < 24; ++j) {
        r[j].color0 = kSentinel + j;
        r[j].color1 = kSentinel + 0x100u + j;
        r[j].color2 = kSentinel + 0x200u + j;
        if (j >= 15 && j <= 22 && j != empty) r[j].guid[3] = static_cast<uint8_t>(0x40 + j);
    }
}

bool record_untouched(const FakeRecord& r, uint32_t j) {
    return r.color0 == kSentinel + j && r.color1 == kSentinel + 0x100u + j && r.color2 == kSentinel + 0x200u + j &&
           r.has_colors == 0;
}

bool record_has(const FakeRecord& r, const KilnVisualColors& c) {
    return r.color0 == c.color0 && r.color1 == c.color1 && r.color2 == c.color2 && r.has_colors == 1;
}

void test_preview_colors() {
    const kvis::VisualLayout layout = make_preview_layout();
    kvis::Store store;
    store.color_copies().set_clock(&test_clock);
    g_test_now_ms = 1000;
    FakeWorld world;
    kvis::VisualMemOps mem{host_copy_in, host_copy_out, host_current_entity_id, host_item_registry_find, &world};

    FakeColorItem helm{}, chest{}, arms{}, legs{}, shield{}, dye_red{};
    helm.base.item_id = 10;
    chest.base.item_id = 20;
    chest.color0 = 0x11111111u;
    chest.is_set = 1;
    arms.base.item_id = 30;
    legs.base.item_id = 40;
    shield.base.item_id = 50;
    dye_red.base.item_id = 900;
    dye_red.color0 = 0xff0000ffu;
    dye_red.is_set = 1;
    for (const FakeColorItem* p : {&helm, &chest, &arms, &legs, &shield, &dye_red}) world.items[p->base.item_id] = &p->base;

    int ctx_a = 1, ctx_c = 3, reg = 5;
    const uint32_t ent_a = 41, ent_c = 43;
    world.ctx_entities[&ctx_a] = ent_a;
    world.ctx_entities[&ctx_c] = ent_c;

    auto base = [&](uint32_t idx, const FakeColorItem& it) {
        world.base_slots[idx].item_id = it.base.item_id;
        world.base_slots[idx].item_info = &it.base;
    };
    base(15, helm);
    base(16, chest);
    world.base_slots[16].dye_palette_item_id = dye_red.base.item_id;
    world.base_slots[16].dye_item_info = &dye_red.base;
    base(17, arms);
    base(18, legs);
    base(22, shield);

    const KilnOwner owner = 8;
    const KilnVisualColors green = make_colors(0xff00ff00u, 0xff010203u, 0x80405060u);
    const KilnVisualColors pink = make_colors(0xffcc88ffu, 1u, 2u);
    const KilnVisualColors blue = make_colors(0xffff0000u, 3u, 4u);
    const KilnVisualColors yellow = make_colors(0xff00ffffu, 5u, 6u);
    KilnVisualOverride ov_head = make_ov(ent_a, KILN_VISUAL_HEAD, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    KilnVisualOverride ov_upper = make_ov(ent_a, KILN_VISUAL_UPPER_BODY, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    KilnVisualOverride ov_arms = make_ov(ent_a, KILN_VISUAL_ARMS, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_CLEAR_DYE);
    KilnVisualOverride ov_lower = make_ov(ent_a, KILN_VISUAL_LOWER_BODY, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    KilnVisualOverride ov_shield = make_ov(ent_a, KILN_VISUAL_SHIELD, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    CHECK_EQ(store.set_ex(owner, &ov_head, &green), KILN_OK);
    CHECK_EQ(store.set_ex(owner, &ov_upper, &pink), KILN_OK);
    CHECK_EQ(store.set(owner, &ov_arms), KILN_OK);               // shown, not coloured
    CHECK_EQ(store.set_ex(owner, &ov_lower, &blue), KILN_OK);    // coloured, but its record will be empty
    CHECK_EQ(store.set_ex(owner, &ov_shield, &yellow), KILN_OK);

    kvis::GameVisualSlot out[24]{};
    kvis::GameVisualSpan span{out, 24};
    auto resolve = [&](const void* ctx, const kvis::VisualLayout& l) {
        FakeResolveParams params{ctx, &reg};
        uint32_t hide = 0, blend = 0;
        std::memset(out, 0, sizeof(out));
        store.apply_equipment_visuals(l, mem, &span, &hide, &blend, &params, fake_orig_resolve, &world);
    };
    FakeRecord records[24];

    // The patch: coloured, shown slots with a model get their three colours and the flag; nothing else changes.
    fill_records(records, /*empty=*/18);
    resolve(&ctx_a, layout);
    CHECK(out[16].dye_item_info != &dye_red.base);  // the world still draws the copy
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 3u);
    CHECK(record_has(records[15], green));
    CHECK(record_has(records[16], pink));
    CHECK(record_has(records[22], yellow));
    CHECK(record_untouched(records[17], 17));  // shown, never coloured
    CHECK(record_untouched(records[18], 18));  // coloured, but the record draws no model
    for (uint32_t j : {0u, 1u, 14u, 19u, 20u, 21u, 23u}) CHECK(record_untouched(records[j], j));
    CHECK(records[15].guid[3] == 0x40 + 15);   // the bytes between are the producer's
    // Used once: the next AppearancePrefix on this thread starts clean.
    fill_records(records, 18);
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    CHECK(record_untouched(records[15], 15));

    // Another array (a different preview's call) is not ours: nothing patched, and the stash is gone.
    kvis::GameVisualSlot other[24]{};
    resolve(&ctx_a, layout);
    std::memcpy(other, out, sizeof(out));  // the same contents at another address: only the address tells them apart
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), other), 0u);
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    CHECK(record_untouched(records[16], 16));

    // A slot whose item or dye pointer is no longer what was drawn (something changed the array in between) is skipped.
    resolve(&ctx_a, layout);
    out[16].item_info = &helm.base;
    out[22].dye_item_info = &dye_red.base;
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 1u);
    CHECK(record_has(records[15], green));
    CHECK(record_untouched(records[16], 16));
    CHECK(record_untouched(records[22], 22));
    fill_records(records, 18);

    // A later resolve for an entity with no overrides forgets the earlier colours (the world's own draws never leave a
    // stash a preview could pick up).
    resolve(&ctx_a, layout);
    resolve(&ctx_c, layout);
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    CHECK(record_untouched(records[15], 15));
    // ... even when that later resolve hands back exactly the pointers the coloured one did (so only the clear, not the
    // per-slot comparison, can tell).
    resolve(&ctx_a, layout);
    const void* const keep_dye[3] = {out[15].dye_item_info, out[16].dye_item_info, out[22].dye_item_info};
    world.base_slots[15].dye_item_info = keep_dye[0];
    world.base_slots[16].dye_item_info = keep_dye[1];
    world.base_slots[22].dye_item_info = keep_dye[2];
    resolve(&ctx_c, layout);
    CHECK(out[16].dye_item_info == keep_dye[1]);
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    world.base_slots[15].dye_item_info = nullptr;
    world.base_slots[16].dye_item_info = &dye_red.base;
    world.base_slots[22].dye_item_info = nullptr;
    CHECK(record_untouched(records[15], 15));

    // The stash is per thread: another thread's AppearancePrefix cannot take (or consume) this thread's colours.
    resolve(&ctx_a, layout);
    uint32_t other_thread = 99;
    std::thread th([&] {
        other_thread = kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out);
    });
    th.join();
    CHECK_EQ(other_thread, 0u);
    CHECK(record_untouched(records[15], 15));
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 3u);
    fill_records(records, 18);

    // discard drops the stash without writing (AppearancePrefix is not the call that follows).
    resolve(&ctx_a, layout);
    kvis::discard_preview_colors();
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 0u);

    // Safe fallbacks: layout not valid (no stash is made), geometry that does not fit a record, a null buffer, unreadable
    // memory. The preview then shows the dye, as before.
    kvis::VisualLayout off = layout;
    off.preview_valid = false;
    resolve(&ctx_a, off);
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    CHECK_EQ(kvis::apply_preview_colors(store, off, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    CHECK(record_untouched(records[15], 15));

    kvis::VisualLayout bad = layout;
    bad.preview_flag_off = bad.preview_record_stride;  // the byte would be outside the record
    resolve(&ctx_a, bad);
    CHECK_EQ(kvis::apply_preview_colors(store, bad, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    bad = layout;
    bad.preview_color_off[2] = bad.preview_record_stride - 2;
    resolve(&ctx_a, bad);
    CHECK_EQ(kvis::apply_preview_colors(store, bad, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    bad = layout;
    bad.preview_guid_off = bad.preview_record_stride - 8;
    resolve(&ctx_a, bad);
    CHECK_EQ(kvis::apply_preview_colors(store, bad, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    bad = layout;
    bad.preview_record_stride = kvis::kMaxPreviewRecordBytes + 1;
    resolve(&ctx_a, bad);
    CHECK_EQ(kvis::apply_preview_colors(store, bad, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    CHECK(record_untouched(records[16], 16));

    resolve(&ctx_a, layout);
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, 0, out), 0u);
    resolve(&ctx_a, layout);
    world.fail_mem = true;
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    world.fail_mem = false;
    CHECK(record_untouched(records[16], 16));

    // Slots past the record count are not patched (the count is the build's, 24 on every measured client).
    kvis::VisualLayout few = layout;
    few.preview_record_count = 16;
    resolve(&ctx_a, few);
    CHECK_EQ(kvis::apply_preview_colors(store, few, mem, reinterpret_cast<uintptr_t>(records), out), 1u);
    CHECK(record_has(records[15], green));
    CHECK(record_untouched(records[22], 22));
    fill_records(records, 18);

    // A colour set that got no copy (all kMaxColorCopies in use) is drawn with the dye in the world, so its preview record
    // keeps the dye too: only a slot the world draws with a copy is stashed.
    const KilnVisualColors fresh = make_colors(0xff123456u, 7u, 8u);
    CHECK_EQ(store.set_ex(owner, &ov_head, &fresh), KILN_OK);
    for (uint32_t i = 0; store.color_copies().count() < kvis::kMaxColorCopies; ++i) {
        CHECK(store.color_copies().acquire(layout, mem, make_colors(0xa0000000u + i, 0, 0), &reg, &helm) != nullptr);
    }
    resolve(&ctx_a, layout);
    CHECK(out[15].dye_item_info == nullptr);  // refused: the head keeps its (no) dye
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 2u);
    CHECK(record_untouched(records[15], 15));
    CHECK(record_has(records[16], pink));
    CHECK(record_has(records[22], yellow));
    fill_records(records, 18);
    store.color_copies().reset();
    CHECK_EQ(store.set_ex(owner, &ov_head, &green), KILN_OK);

    // No allocation per frame: with the copies cached, a resolve and the patch allocate nothing.
    resolve(&ctx_a, layout);
    kvis::discard_preview_colors();
    g_alloc_count.store(0);
    g_count_allocs.store(true);
    for (int i = 0; i < 100; ++i) {
        resolve(&ctx_a, layout);
        (void)kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out);
        fill_records(records, 18);
    }
    g_count_allocs.store(false);
    CHECK_EQ(g_alloc_count.load(), 0u);

    // Clear can run on the tick thread after the preview resolved its slots but before AppearancePrefix.
    base(23, arms);
    records[23].guid[3] = 1; // the fixture normally has no main-hand model
    auto ov_main = make_ov(ent_a, KILN_VISUAL_MAIN_HAND, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    CHECK_EQ(store.set_ex(owner, &ov_main, &blue), KILN_OK);
    resolve(&ctx_a, layout);
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 4u);
    CHECK(record_has(records[23], blue));
    CHECK(record_has(records[22], yellow));
    fill_records(records, 18);
    records[23].guid[3] = 1;
    resolve(&ctx_a, layout);
    CHECK_EQ(store.clear_owner(owner), KILN_OK);
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    CHECK(record_untouched(records[16], 16));
    CHECK(record_untouched(records[22], 22));
    CHECK(record_untouched(records[23], 23));
}

// Body slots (since 0.2.0-dev.33.17): validation, the arming counts, hair and beard through the equipment hook, and the render
// worker's two taps over a fake parameter block and frame.
struct FakeWorkerBlock {
    const void* ctx = nullptr;        // [r15]: the program context world/CurrentEntityId takes
    uint8_t     pad0[24]{};
    const void* setup = nullptr;      // [r15 + worker_setup_off]: CharacterSetup*
    uint8_t     pad1[8]{};
    const void* gradients = nullptr;  // [r15 + worker_gradients_off]: ColorGradientRegistry*
};
struct FakeWorkerRbp {
    uint8_t  pad[16]{};
    uint32_t skin = 0;                // [rbp + worker_skin_local]
};
struct FakeWorkerRsp {
    uint8_t  pad[8]{};
    uint64_t slot = 0;                // [rsp + worker_slot_local] (low byte)
    uint32_t eyebrow = 0;             // [rsp + worker_eyebrow_local]
    uint32_t eye = 0;                 // [rsp + worker_eye_local]
};

std::unordered_map<uint32_t, uint32_t> g_fake_gradients;  // colour preset id -> texture handle

uint32_t host_gradient_lookup(const void* registry, uint32_t color_id, void*) {
    if (!registry) return 0;
    auto it = g_fake_gradients.find(color_id);
    return it != g_fake_gradients.end() ? it->second : 0u;
}

// ---- preview body tints (char-1b-body): the body records 0..14 take the skin, eyebrow and eye colours the world draws ----
void test_preview_body_tints() {
    kvis::VisualLayout layout = make_preview_layout();
    layout.preview_body_count = 15;
    kvis::Store store;
    store.color_copies().set_clock(&test_clock);
    g_test_now_ms = 1000;
    FakeWorld world;
    kvis::VisualMemOps mem{host_copy_in, host_copy_out, host_current_entity_id, host_item_registry_find, &world};

    FakeColorItem helm{};
    helm.base.item_id = 10;
    world.items[helm.base.item_id] = &helm.base;
    world.base_slots[15].item_id = helm.base.item_id;
    world.base_slots[15].item_info = &helm.base;

    int ctx_a = 1, ctx_b = 2, ctx_c = 3, reg = 5;
    const uint32_t ent_a = 51, ent_b = 52, ent_c = 53;
    world.ctx_entities[&ctx_a] = ent_a;
    world.ctx_entities[&ctx_b] = ent_b;
    world.ctx_entities[&ctx_c] = ent_c;

    const KilnOwner owner = 9;
    // Entity A: skin and eye only (the eyebrows stay the game's), no equipment override at all.
    KilnVisualOverride skin = make_ov(ent_a, KILN_VISUAL_SKIN, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    KilnVisualOverride eye = make_ov(ent_a, KILN_VISUAL_EYES, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    const KilnVisualColors skin_c = make_colors(0xff7090c0u, 0xdeadbeefu, 0xdeadbeefu);
    const KilnVisualColors eye_c = make_colors(0xff20a020u, 0xdeadbeefu, 0xdeadbeefu);
    CHECK_EQ(store.set_ex(owner, &skin, &skin_c), KILN_OK);
    CHECK_EQ(store.set_ex(owner, &eye, &eye_c), KILN_OK);
    // Entity B: an eyebrow colour and a coloured helmet (the equipment path stashes both).
    KilnVisualOverride brow = make_ov(ent_b, KILN_VISUAL_EYEBROWS, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    const KilnVisualColors brow_c = make_colors(0xff101010u, 0, 0);
    KilnVisualOverride head = make_ov(ent_b, KILN_VISUAL_HEAD, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    const KilnVisualColors helm_c = make_colors(0xff00ff00u, 0xff010203u, 0x80405060u);
    CHECK_EQ(store.set_ex(owner, &brow, &brow_c), KILN_OK);
    CHECK_EQ(store.set_ex(owner, &head, &helm_c), KILN_OK);
    // Entity C: eyebrows KEEP without colours (changes nothing).
    KilnVisualOverride plain = make_ov(ent_c, KILN_VISUAL_EYEBROWS, KILN_VISUAL_KEEP);
    CHECK_EQ(store.set(owner, &plain), KILN_OK);

    kvis::GameVisualSlot out[24]{};
    kvis::GameVisualSpan span{out, 24};
    kvis::GameVisualSlot before[24]{};
    auto resolve = [&](const void* ctx, const kvis::VisualLayout& l) {
        FakeResolveParams params{ctx, &reg};
        uint32_t hide = 0, blend = 0;
        std::memset(out, 0, sizeof(out));
        store.apply_equipment_visuals(l, mem, &span, &hide, &blend, &params, fake_orig_resolve, &world);
    };
    // What AppearancePrefix leaves for a character with a CharacterSetup: body records with a model and the game's colours
    // (flag set) except `no_model`, and `no_flag` drawing a model without colours.
    FakeRecord records[24];
    const uint32_t no_model = 2, no_flag = 7;
    auto fill_body = [&] {
        fill_records(records, 99);
        for (uint32_t j = 0; j < 15; ++j) {
            if (j != no_model) records[j].guid[5] = static_cast<uint8_t>(0x10 + j);
            records[j].has_colors = j == no_flag ? 0 : 1;
        }
    };
    auto game_colours = [&](uint32_t j) {
        return records[j].color0 == kSentinel + j && records[j].color1 == kSentinel + 0x100u + j &&
               records[j].color2 == kSentinel + 0x200u + j;
    };

    // A: no equipment override, so the slots stay exactly the game's, yet the body records take skin and eye.
    fill_body();
    resolve(&ctx_a, layout);
    std::memset(before, 0, sizeof(before));
    {
        FakeResolveParams params{&ctx_a, &reg};
        uint32_t hide = 0, blend = 0;
        kvis::GameVisualSpan sb{before, 24};
        fake_orig_resolve(&sb, &hide, &blend, &params, &world);
    }
    CHECK(std::memcmp(out, before, sizeof(out)) == 0);
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 13u);
    for (uint32_t j = 0; j < 15; ++j) {
        if (j == no_model || j == no_flag) {
            CHECK(game_colours(j));
            continue;
        }
        CHECK_EQ(records[j].color0, skin_c.color0);
        CHECK_EQ(records[j].color1, kSentinel + 0x100u + j);  // the eyebrows were not set: the game's stay
        CHECK_EQ(records[j].color2, eye_c.color0);
        CHECK(records[j].has_colors == 1);
    }
    CHECK(record_untouched(records[no_flag], no_flag));
    for (uint32_t j = 15; j < 24; ++j) CHECK(record_untouched(records[j], j));
    // Used once.
    fill_body();
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    CHECK(game_colours(0));

    // B: the equipment path stashes the body tints too; the helmet record takes its own colours.
    fill_body();
    records[15].guid[3] = 0x4f;
    resolve(&ctx_b, layout);
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 14u);
    CHECK(record_has(records[15], helm_c));
    CHECK_EQ(records[0].color1, brow_c.color0);
    CHECK_EQ(records[0].color0, kSentinel + 0u);
    CHECK_EQ(records[0].color2, kSentinel + 0x200u);
    CHECK(game_colours(no_model));

    // C: KEEP without colours leaves nothing for the preview; neither does a later resolve of an untouched entity.
    fill_body();
    resolve(&ctx_c, layout);
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    resolve(&ctx_a, layout);
    resolve(&ctx_c, layout);
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    for (uint32_t j = 0; j < 15; ++j) CHECK(game_colours(j));

    // Another array is not ours; discard drops the tints; another thread cannot take them.
    kvis::GameVisualSlot other[24]{};
    resolve(&ctx_a, layout);
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), other), 0u);
    resolve(&ctx_a, layout);
    kvis::discard_preview_colors();
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    resolve(&ctx_a, layout);
    uint32_t other_thread = 99;
    std::thread th([&] {
        other_thread = kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out);
    });
    th.join();
    CHECK_EQ(other_thread, 0u);
    for (uint32_t j = 0; j < 15; ++j) CHECK(game_colours(j));
    kvis::discard_preview_colors();

    // Off: no body range (a build without body/slot.body_last, or visuals.body_colors off) or no preview layout: an entity
    // with only body tints is not even taken by the resolve hook, and the records stay the game's.
    kvis::VisualLayout no_body = layout;
    no_body.preview_body_count = 0;
    resolve(&ctx_a, no_body);
    CHECK_EQ(kvis::apply_preview_colors(store, no_body, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    kvis::VisualLayout no_preview = layout;
    no_preview.preview_valid = false;
    resolve(&ctx_a, no_preview);
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    for (uint32_t j = 0; j < 15; ++j) CHECK(game_colours(j));
    // A body range past the record count is clamped to it: records 0..9 only (minus the one without a model and the one
    // without colours).
    kvis::VisualLayout wide = layout;
    wide.preview_body_count = 40;
    wide.preview_record_count = 10;
    fill_body();
    resolve(&ctx_a, wide);
    CHECK_EQ(kvis::apply_preview_colors(store, wide, mem, reinterpret_cast<uintptr_t>(records), out), 8u);
    CHECK_EQ(records[9].color0, skin_c.color0);
    for (uint32_t j = 10; j < 15; ++j) CHECK(game_colours(j));

    // Unreadable memory writes nothing.
    fill_body();
    resolve(&ctx_a, layout);
    world.fail_mem = true;
    CHECK_EQ(kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out), 0u);
    world.fail_mem = false;
    for (uint32_t j = 0; j < 15; ++j) CHECK(game_colours(j));

    // No allocation per frame for a tints-only entity.
    resolve(&ctx_a, layout);
    kvis::discard_preview_colors();
    g_alloc_count.store(0);
    g_count_allocs.store(true);
    resolve(&ctx_a, layout);
    (void)kvis::apply_preview_colors(store, layout, mem, reinterpret_cast<uintptr_t>(records), out);
    g_count_allocs.store(false);
    CHECK_EQ(g_alloc_count.load(), 0u);
}

void test_body_slots() {
    kvis::Store store;
    const KilnOwner owner = 11;
    const uint32_t player = 700, other = 701;
    const KilnVisualColors skin_c = make_colors(0xff2f0e06u, 0, 0);

    // Validation: skin, eyebrows and eyes take KEEP (with colours) only, without item or dye flags.
    KilnVisualOverride skin_item = make_ov(player, KILN_VISUAL_SKIN, KILN_VISUAL_ITEM, 12);
    CHECK_EQ(store.set(owner, &skin_item), KILN_ERR_INVALID_ARGUMENT);
    KilnVisualOverride skin_hide = make_ov(player, KILN_VISUAL_EYES, KILN_VISUAL_HIDE);
    CHECK_EQ(store.set(owner, &skin_hide), KILN_ERR_INVALID_ARGUMENT);
    for (uint32_t bad_flag : {static_cast<uint32_t>(KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY),
                              static_cast<uint32_t>(KILN_VISUAL_FLAG_OVERRIDE_DYE),
                              static_cast<uint32_t>(KILN_VISUAL_FLAG_CLEAR_DYE),
                              static_cast<uint32_t>(KILN_VISUAL_FLAG_PRESERVE_ANIM_SETS)}) {
        KilnVisualOverride ov = make_ov(player, KILN_VISUAL_SKIN, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS | bad_flag);
        CHECK_EQ(store.set_ex(owner, &ov, &skin_c), KILN_ERR_INVALID_ARGUMENT);
    }
    // Hair and beard: items, hiding and colours; no dye or animation-set flags.
    KilnVisualOverride hair_dye = make_ov(player, KILN_VISUAL_HAIR, KILN_VISUAL_ITEM, 5, 901, KILN_VISUAL_FLAG_OVERRIDE_DYE);
    CHECK_EQ(store.set(owner, &hair_dye), KILN_ERR_INVALID_ARGUMENT);
    KilnVisualOverride hair_anim = make_ov(player, KILN_VISUAL_BEARD, KILN_VISUAL_ITEM, 5, 0, KILN_VISUAL_FLAG_PRESERVE_ANIM_SETS);
    CHECK_EQ(store.set(owner, &hair_anim), KILN_ERR_INVALID_ARGUMENT);
    KilnVisualOverride past_end = make_ov(player, KILN_VISUAL_SLOT_COUNT, KILN_VISUAL_KEEP);
    CHECK_EQ(store.set(owner, &past_end), KILN_ERR_INVALID_ARGUMENT);
    uint32_t ents = 9, entries = 9;
    store.get_counts(&ents, &entries);
    CHECK_EQ(entries, 0u);

    // The arming counts: colours count only with KILN_VISUAL_FLAG_COLORS; a hair colour only with a gradient id (color1).
    KilnVisualOverride skin = make_ov(player, KILN_VISUAL_SKIN, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    CHECK_EQ(store.set_ex(owner, &skin, &skin_c), KILN_OK);
    CHECK_EQ(store.body_color_entities(), 1u);
    CHECK_EQ(store.hair_color_entities(), 0u);
    KilnVisualOverride hair_own = make_ov(player, KILN_VISUAL_HAIR, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    const KilnVisualColors no_gradient = make_colors(0xff00ffffu, 0, 0);
    CHECK_EQ(store.set_ex(owner, &hair_own, &no_gradient), KILN_OK);
    CHECK_EQ(store.hair_color_entities(), 0u);
    const KilnVisualColors gold = make_colors(0xff00d7ffu, 0x23bb889cu, 0);
    CHECK_EQ(store.set_ex(owner, &hair_own, &gold), KILN_OK);
    CHECK_EQ(store.hair_color_entities(), 1u);
    KilnVisualOverride beard_hide = make_ov(other, KILN_VISUAL_BEARD, KILN_VISUAL_HIDE);
    CHECK_EQ(store.set(owner, &beard_hide), KILN_OK);
    CHECK_EQ(store.hair_color_entities(), 1u);  // hiding is the equipment hook's, not a gradient
    KilnVisualOverride eyebrow_plain = make_ov(other, KILN_VISUAL_EYEBROWS, KILN_VISUAL_KEEP);
    CHECK_EQ(store.set(owner, &eyebrow_plain), KILN_OK);
    CHECK_EQ(store.body_color_entities(), 1u);  // KEEP without colours changes nothing

    // The worker's frame.
    FakeWorld world;
    int ctx_player = 1, ctx_other = 2, ctx_nobody = 3, setup = 4, registry = 5;
    world.ctx_entities[&ctx_player] = player;
    world.ctx_entities[&ctx_other] = other;
    world.ctx_entities[&ctx_nobody] = 999;
    const kvis::BodyTapOps ops{host_copy_in, host_copy_out, host_current_entity_id, host_gradient_lookup, &world};
    kvis::VisualLayout layout = make_test_layout();
    layout.worker_setup_off = static_cast<uint32_t>(offsetof(FakeWorkerBlock, setup));
    layout.worker_gradients_off = static_cast<uint32_t>(offsetof(FakeWorkerBlock, gradients));
    layout.worker_skin_local = static_cast<uint32_t>(offsetof(FakeWorkerRbp, skin));
    layout.worker_eyebrow_local = static_cast<uint32_t>(offsetof(FakeWorkerRsp, eyebrow));
    layout.worker_eye_local = static_cast<uint32_t>(offsetof(FakeWorkerRsp, eye));
    layout.worker_slot_local = static_cast<uint32_t>(offsetof(FakeWorkerRsp, slot));
    layout.worker_hair_slot = 1;
    layout.worker_beard_slot = 3;
    FakeWorkerBlock block{&ctx_player, {}, &setup, {}, &registry};
    FakeWorkerRbp rbp{};
    FakeWorkerRsp rsp{};
    const auto at = [](const void* p) { return reinterpret_cast<uintptr_t>(p); };
    auto reset_frame = [&] {
        rbp.skin = 0x11111111u;
        rsp.eyebrow = 0x22222222u;
        rsp.eye = 0x33333333u;
    };

    // Not resolved: nothing.
    reset_frame();
    CHECK_EQ(store.apply_body_colors(layout, ops, at(&block), at(&rbp), at(&rsp)), 0u);
    CHECK_EQ(rbp.skin, 0x11111111u);
    layout.body_colors_valid = true;
    layout.hair_colors_valid = true;

    // The player's skin goes in; eyebrows and eyes stay the game's.
    CHECK_EQ(store.apply_body_colors(layout, ops, at(&block), at(&rbp), at(&rsp)), 1u);
    CHECK_EQ(rbp.skin, skin_c.color0);
    CHECK_EQ(rsp.eyebrow, 0x22222222u);
    CHECK_EQ(rsp.eye, 0x33333333u);

    // Eyes too, at a higher priority from another owner; the lower one loses.
    KilnVisualOverride eyes = make_ov(player, KILN_VISUAL_EYES, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS, 10);
    const KilnVisualColors blue_eyes = make_colors(0xffff8000u, 0, 0);
    CHECK_EQ(store.set_ex(owner + 1, &eyes, &blue_eyes), KILN_OK);
    KilnVisualOverride eyes_low = make_ov(player, KILN_VISUAL_EYES, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS, -10);
    const KilnVisualColors red_eyes = make_colors(0xff0000ffu, 0, 0);
    CHECK_EQ(store.set_ex(owner, &eyes_low, &red_eyes), KILN_OK);
    reset_frame();
    CHECK_EQ(store.apply_body_colors(layout, ops, at(&block), at(&rbp), at(&rsp)), 5u);
    CHECK_EQ(rsp.eye, blue_eyes.color0);

    // A row without a CharacterSetup (the game's own white), another entity, an unknown one, unreadable memory: untouched.
    reset_frame();
    block.setup = nullptr;
    CHECK_EQ(store.apply_body_colors(layout, ops, at(&block), at(&rbp), at(&rsp)), 0u);
    block.setup = &setup;
    block.ctx = &ctx_other;
    CHECK_EQ(store.apply_body_colors(layout, ops, at(&block), at(&rbp), at(&rsp)), 0u);
    block.ctx = &ctx_nobody;
    CHECK_EQ(store.apply_body_colors(layout, ops, at(&block), at(&rbp), at(&rsp)), 0u);
    block.ctx = &ctx_player;
    world.fail_mem = true;
    CHECK_EQ(store.apply_body_colors(layout, ops, at(&block), at(&rbp), at(&rsp)), 0u);
    world.fail_mem = false;
    CHECK_EQ(rbp.skin, 0x11111111u);
    CHECK_EQ(rsp.eye, 0x33333333u);

    // The gradient: the hair slot takes the entry's colour preset's texture; the beard (no entry) and other slots keep theirs.
    g_fake_gradients.clear();
    g_fake_gradients[0x23bb889cu] = 77;
    uint32_t handle = 5;
    rsp.slot = 0xabcdef00u | 1u;  // only the low byte is the slot
    CHECK(store.apply_hair_gradient(layout, ops, at(&block), at(&rsp), &handle));
    CHECK_EQ(handle, 77u);
    handle = 5;
    rsp.slot = 3;
    CHECK(!store.apply_hair_gradient(layout, ops, at(&block), at(&rsp), &handle));
    rsp.slot = 7;
    CHECK(!store.apply_hair_gradient(layout, ops, at(&block), at(&rsp), &handle));
    CHECK_EQ(handle, 5u);
    // A colour without a gradient on this client: the character's own stays.
    const KilnVisualColors plain = make_colors(0xff00ffffu, 0x1234u, 0);
    CHECK_EQ(store.set_ex(owner, &hair_own, &plain), KILN_OK);
    rsp.slot = 1;
    CHECK(!store.apply_hair_gradient(layout, ops, at(&block), at(&rsp), &handle));
    CHECK_EQ(handle, 5u);
    // No registry in the block: nothing.
    CHECK_EQ(store.set_ex(owner, &hair_own, &gold), KILN_OK);
    block.gradients = nullptr;
    CHECK(!store.apply_hair_gradient(layout, ops, at(&block), at(&rsp), &handle));
    block.gradients = &registry;
    layout.hair_colors_valid = false;
    CHECK(!store.apply_hair_gradient(layout, ops, at(&block), at(&rsp), &handle));
    layout.hair_colors_valid = true;
    CHECK(store.apply_hair_gradient(layout, ops, at(&block), at(&rsp), &handle));
    CHECK_EQ(handle, 77u);

    // Hair and beard items through the equipment hook (VisualEquippedItems 1 and 3 in this layout).
    FakeItemInfo bald{}, pony{}, beard_full{};
    bald.item_id = 60;
    pony.item_id = 61;
    beard_full.item_id = 62;
    for (const FakeItemInfo* p : {&bald, &pony, &beard_full}) world.items[p->item_id] = p;
    world.base_slots[1].item_id = bald.item_id;
    world.base_slots[1].item_info = &bald;
    world.base_slots[3].item_id = beard_full.item_id;
    world.base_slots[3].item_info = &beard_full;
    int dummy_reg = 6;
    kvis::VisualMemOps mem{host_copy_in, host_copy_out, host_current_entity_id, host_item_registry_find, &world};
    kvis::GameVisualSlot out_buf[24]{};
    kvis::GameVisualSpan span{out_buf, 24};
    uint32_t hide_mask = 0, blend_mask = 0;

    // The player has only colours: the equipment hook passes it by.
    FakeResolveParams params{&ctx_player, &dummy_reg};
    store.apply_equipment_visuals(layout, mem, &span, &hide_mask, &blend_mask, &params, fake_orig_resolve, &world);
    CHECK_EQ(out_buf[1].item_info, &bald);
    KilnVisualOverride hair_item = make_ov(player, KILN_VISUAL_HAIR, KILN_VISUAL_ITEM, pony.item_id, 0, KILN_VISUAL_FLAG_COLORS);
    CHECK_EQ(store.set_ex(owner, &hair_item, &gold), KILN_OK);
    CHECK_EQ(store.hair_color_entities(), 1u);
    // Not resolved (body_items_valid off): the game's hair stays.
    store.apply_equipment_visuals(layout, mem, &span, &hide_mask, &blend_mask, &params, fake_orig_resolve, &world);
    CHECK_EQ(out_buf[1].item_info, &bald);
    layout.body_items_valid = true;
    layout.body_slot_indices[0] = 1;
    layout.body_slot_indices[1] = 3;
    store.apply_equipment_visuals(layout, mem, &span, &hide_mask, &blend_mask, &params, fake_orig_resolve, &world);
    CHECK_EQ(out_buf[1].item_id, pony.item_id);
    CHECK_EQ(out_buf[1].item_info, &pony);
    CHECK_EQ(out_buf[3].item_info, &beard_full);
    // A style of a mod this game lacks: the character's own hair and beard stay.
    for (const uint32_t slot : {KILN_VISUAL_HAIR, KILN_VISUAL_BEARD}) {
        KilnVisualOverride unknown = make_ov(player, slot, KILN_VISUAL_ITEM, 0xdead7777u, 0, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY, 1);
        CHECK_EQ(store.set(owner + 2, &unknown), KILN_OK);
    }
    store.apply_equipment_visuals(layout, mem, &span, &hide_mask, &blend_mask, &params, fake_orig_resolve, &world);
    CHECK_EQ(out_buf[1].item_info, &bald);
    CHECK_EQ(out_buf[3].item_info, &beard_full);
    CHECK_EQ(store.clear_entity(owner + 2, player, 0), KILN_OK);
    // The other entity's beard is hidden.
    params.ctx = &ctx_other;
    store.apply_equipment_visuals(layout, mem, &span, &hide_mask, &blend_mask, &params, fake_orig_resolve, &world);
    CHECK_EQ(out_buf[1].item_info, &bald);
    CHECK_EQ(out_buf[3].item_id, 0u);
    CHECK_EQ(out_buf[3].item_info, nullptr);

    // Clearing drops the counts (the taps disarm).
    CHECK_EQ(store.clear_slot(owner, player, KILN_VISUAL_HAIR, 0), KILN_OK);
    CHECK_EQ(store.hair_color_entities(), 0u);
    CHECK_EQ(store.clear_slot(owner, player, KILN_VISUAL_SKIN, 0), KILN_OK);
    CHECK_EQ(store.body_color_entities(), 1u);  // the eyes still have colours
    CHECK_EQ(store.clear_slot(owner + 1, player, KILN_VISUAL_EYES, 0), KILN_OK);
    CHECK_EQ(store.clear_slot(owner, player, KILN_VISUAL_EYES, 0), KILN_OK);
    CHECK_EQ(store.body_color_entities(), 0u);
}

// Hair and beard layer their style and colour apart (review of char-1a-look): a recolour over Kiln's look overlay (a base-layer
// hairstyle item) keeps that hairstyle, a hairstyle keeps a lower colour, hiding drops the colour, a try-on composes too.
void test_body_style_and_colour_layering() {
    kvis::Store store;
    const uint32_t player = 720;
    const KilnOwner looks = 90;  // Kiln's look overlay: a base-layer item
    const KilnOwner tint = 3;    // a mod's recolour
    const KilnOwner other = 4;   // another mod's hairstyle
    const KilnVisualColors pink = make_colors(0xffa04fffu, 0x23bb889cu, 0);
    const KilnVisualColors gold = make_colors(0xff00d7ffu, 0x11112222u, 0);
    KilnVisualOverride got{};
    KilnVisualColors got_c{};
    got.size = sizeof(got);

    KilnVisualOverride mod_hair = make_ov(player, KILN_VISUAL_HAIR, KILN_VISUAL_ITEM, 0xdeadbeefu, 0,
                                          KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY | KILN_VISUAL_FLAG_BASE_LAYER);
    CHECK_EQ(store.set(looks, &mod_hair), KILN_OK);
    KilnVisualOverride recolor = make_ov(player, KILN_VISUAL_HAIR, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    CHECK_EQ(store.set_ex(tint, &recolor, &pink), KILN_OK);
    CHECK_EQ(store.get_effective_ex(player, KILN_VISUAL_HAIR, &got, &got_c), KILN_OK);
    CHECK_EQ(got.mode, static_cast<uint32_t>(KILN_VISUAL_ITEM));  // the overlay's hairstyle stays
    CHECK_EQ(got.item_id, 0xdeadbeefu);
    CHECK((got.flags & KILN_VISUAL_FLAG_COLORS) != 0);             // with the recolour's colour
    CHECK((got.flags & KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY) != 0);
    CHECK_EQ(got_c.color1, pink.color1);
    CHECK_EQ(store.hair_color_entities(), 1u);

    // Another mod's hairstyle (no colour) wins the style; the recolour still gives the colour.
    KilnVisualOverride other_hair = make_ov(player, KILN_VISUAL_HAIR, KILN_VISUAL_ITEM, 61, 0, 0, 5);
    CHECK_EQ(store.set(other, &other_hair), KILN_OK);
    CHECK_EQ(store.get_effective_ex(player, KILN_VISUAL_HAIR, &got, &got_c), KILN_OK);
    CHECK_EQ(got.item_id, 61u);
    CHECK((got.flags & KILN_VISUAL_FLAG_COLORS) != 0);
    CHECK_EQ(got_c.color0, pink.color0);

    // A hairstyle with its own colour above the recolour: its colour wins.
    KilnVisualOverride other_gold = make_ov(player, KILN_VISUAL_HAIR, KILN_VISUAL_ITEM, 61, 0, KILN_VISUAL_FLAG_COLORS, 5);
    CHECK_EQ(store.set_ex(other, &other_gold, &gold), KILN_OK);
    CHECK_EQ(store.get_effective_ex(player, KILN_VISUAL_HAIR, &got, &got_c), KILN_OK);
    CHECK_EQ(got_c.color1, gold.color1);

    // Hiding wins the style: nothing is drawn, no colour, the gradient tap has nothing to do.
    KilnVisualOverride hide = make_ov(player, KILN_VISUAL_HAIR, KILN_VISUAL_HIDE, 0, 0, 0, 9);
    CHECK_EQ(store.set(other, &hide), KILN_OK);
    CHECK_EQ(store.get_effective_ex(player, KILN_VISUAL_HAIR, &got, &got_c), KILN_OK);
    CHECK_EQ(got.mode, static_cast<uint32_t>(KILN_VISUAL_HIDE));
    CHECK((got.flags & KILN_VISUAL_FLAG_COLORS) == 0);
    CHECK_EQ(store.hair_color_entities(), 0u);

    // The other mod clears: the overlay's hairstyle with the recolour again. The tint clears: the plain hairstyle.
    CHECK_EQ(store.clear_slot(other, player, KILN_VISUAL_HAIR, 0), KILN_OK);
    CHECK_EQ(store.get_effective_ex(player, KILN_VISUAL_HAIR, &got, &got_c), KILN_OK);
    CHECK_EQ(got.item_id, 0xdeadbeefu);
    CHECK_EQ(got_c.color0, pink.color0);
    CHECK_EQ(store.clear_slot(tint, player, KILN_VISUAL_HAIR, 0), KILN_OK);
    CHECK_EQ(store.get_effective_ex(player, KILN_VISUAL_HAIR, &got, &got_c), KILN_OK);
    CHECK_EQ(got.item_id, 0xdeadbeefu);
    CHECK((got.flags & KILN_VISUAL_FLAG_COLORS) == 0);
    CHECK_EQ(store.hair_color_entities(), 0u);

    // A colour only (no style entry): the recolour alone, as before.
    KilnVisualOverride beard_tint = make_ov(player, KILN_VISUAL_BEARD, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    CHECK_EQ(store.set_ex(tint, &beard_tint, &pink), KILN_OK);
    CHECK_EQ(store.get_effective_ex(player, KILN_VISUAL_BEARD, &got, &got_c), KILN_OK);
    CHECK_EQ(got.mode, static_cast<uint32_t>(KILN_VISUAL_KEEP));
    CHECK_EQ(store.hair_color_entities(), 1u);

    // A client's try-on of a colour (local preview) over the synced hairstyle keeps the hairstyle.
    KilnVisualOverride preview = make_ov(player, KILN_VISUAL_HAIR, KILN_VISUAL_KEEP, 0, 0,
                                         KILN_VISUAL_FLAG_COLORS | KILN_VISUAL_FLAG_LOCAL_PREVIEW);
    CHECK_EQ(store.set_ex(tint, &preview, &gold), KILN_OK);
    CHECK_EQ(store.get_effective_ex(player, KILN_VISUAL_HAIR, &got, &got_c), KILN_OK);
    CHECK_EQ(got.mode, static_cast<uint32_t>(KILN_VISUAL_ITEM));
    CHECK_EQ(got.item_id, 0xdeadbeefu);
    CHECK_EQ(got_c.color1, gold.color1);

    // Equipment slots keep one winner: a recolour there still keeps what the entity wears, not a lower item.
    KilnVisualOverride head_item = make_ov(player, KILN_VISUAL_HEAD, KILN_VISUAL_ITEM, 21, 0, KILN_VISUAL_FLAG_BASE_LAYER);
    CHECK_EQ(store.set(looks, &head_item), KILN_OK);
    KilnVisualOverride head_tint = make_ov(player, KILN_VISUAL_HEAD, KILN_VISUAL_KEEP, 0, 0, KILN_VISUAL_FLAG_COLORS);
    CHECK_EQ(store.set_ex(tint, &head_tint, &pink), KILN_OK);
    CHECK_EQ(store.get_effective(player, KILN_VISUAL_HEAD, &got), KILN_OK);
    CHECK_EQ(got.mode, static_cast<uint32_t>(KILN_VISUAL_KEEP));
}

// Remaining 13 humanoid body part slots (char-3-parts): validation, replacement, adding into an empty EyeBrow slot, hiding,
// missing-item fallback, armour hideMask + custom body part hideMask/blendShapeMask recomputation, and layer precedence.
void test_body_part_slots() {
    kvis::Store store;
    const KilnOwner looks = 90;
    const KilnOwner mod = 12;
    const uint32_t player = 750;
    const KilnVisualColors col = make_colors(0xff112233u, 0, 0);

    // Validation: KEEP and dye/color/anim flags refused; ITEM (non-zero id) and HIDE accepted.
    KilnVisualOverride keep_chest = make_ov(player, KILN_VISUAL_BODY_CHEST, KILN_VISUAL_KEEP);
    CHECK_EQ(store.set(mod, &keep_chest), KILN_ERR_INVALID_ARGUMENT);
    KilnVisualOverride zero_head = make_ov(player, KILN_VISUAL_BODY_HEAD, KILN_VISUAL_ITEM, 0);
    CHECK_EQ(store.set(mod, &zero_head), KILN_ERR_INVALID_ARGUMENT);
    for (uint32_t bad_flag : {static_cast<uint32_t>(KILN_VISUAL_FLAG_OVERRIDE_DYE),
                              static_cast<uint32_t>(KILN_VISUAL_FLAG_CLEAR_DYE),
                              static_cast<uint32_t>(KILN_VISUAL_FLAG_PRESERVE_ANIM_SETS),
                              static_cast<uint32_t>(KILN_VISUAL_FLAG_COLORS)}) {
        KilnVisualOverride ov = make_ov(player, KILN_VISUAL_BODY_HANDS, KILN_VISUAL_ITEM, 55, 0, bad_flag);
        CHECK_EQ(store.set_ex(mod, &ov, &col), KILN_ERR_INVALID_ARGUMENT);
    }
    KilnVisualOverride past = make_ov(player, KILN_VISUAL_SLOT_COUNT, KILN_VISUAL_HIDE);
    CHECK_EQ(store.set(mod, &past), KILN_ERR_INVALID_ARGUMENT);
    uint32_t ents = 9, entries = 9;
    store.get_counts(&ents, &entries);
    CHECK_EQ(entries, 0u);

    // Setup layout with all 13 VisualEquippedItems indices (0, 2, 4..14).
    kvis::VisualLayout layout = make_test_layout();
    const uint32_t engine_indices[kvis::kBodyPartSlotCount] = {0, 2, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14};
    for (uint32_t k = 0; k < kvis::kBodyPartSlotCount; ++k) layout.body_part_slot_indices[k] = engine_indices[k];

    FakeWorld world;
    int ctx_player = 1, reg = 2;
    world.ctx_entities[&ctx_player] = player;
    FakeItemInfo vanilla_head{}, custom_head{}, custom_brow{}, vanilla_chest{}, custom_chest{}, vanilla_hands{}, armour_chest{};
    vanilla_head.item_id = 100; vanilla_head.blend_shape_mask = 0x04u;
    custom_head.item_id = 101;  custom_head.blend_shape_mask = 0x10u;
    custom_brow.item_id = 102;
    vanilla_chest.item_id = 103;
    custom_chest.item_id = 104; custom_chest.hide_mask = (1u << 7); // hides waist
    vanilla_hands.item_id = 105;
    armour_chest.item_id = 200; armour_chest.hide_mask = (1u << 6) | (1u << 9); // hides chest + upper arms
    for (const FakeItemInfo* p : {&vanilla_head, &custom_head, &custom_brow, &vanilla_chest, &custom_chest, &vanilla_hands, &armour_chest}) {
        world.items[p->item_id] = p;
    }
    world.base_slots[0].item_id = vanilla_head.item_id;   world.base_slots[0].item_info = &vanilla_head;
    // Slot 2 (BodyPart_EyeBrow) is intentionally empty, matching vanilla presets.
    world.base_slots[6].item_id = vanilla_chest.item_id;  world.base_slots[6].item_info = &vanilla_chest;
    world.base_slots[11].item_id = vanilla_hands.item_id; world.base_slots[11].item_info = &vanilla_hands;
    world.base_slots[16].item_id = armour_chest.item_id;  world.base_slots[16].item_info = &armour_chest;

    kvis::VisualMemOps mem{host_copy_in, host_copy_out, host_current_entity_id, host_item_registry_find, &world};
    kvis::GameVisualSlot out[24]{};
    kvis::GameVisualSpan span{out, 24};
    FakeResolveParams params{&ctx_player, &reg};
    uint32_t hide_mask = 0, blend_mask = 0;

    auto resolve = [&](const kvis::VisualLayout& l) {
        hide_mask = 0;
        blend_mask = 0;
        std::memset(out, 0, sizeof(out));
        store.apply_equipment_visuals(l, mem, &span, &hide_mask, &blend_mask, &params, fake_orig_resolve, &world);
    };

    // Base layer (look overlay): replace Head & Chest, add EyeBrow (with APPLY_WHEN_EMPTY), hide Hands.
    KilnVisualOverride batch[4] = {
        make_ov(player, KILN_VISUAL_BODY_HEAD, KILN_VISUAL_ITEM, custom_head.item_id, 0,
                KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY | KILN_VISUAL_FLAG_BASE_LAYER),
        make_ov(player, KILN_VISUAL_BODY_EYEBROW, KILN_VISUAL_ITEM, custom_brow.item_id, 0,
                KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY | KILN_VISUAL_FLAG_BASE_LAYER),
        make_ov(player, KILN_VISUAL_BODY_CHEST, KILN_VISUAL_ITEM, custom_chest.item_id, 0,
                KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY | KILN_VISUAL_FLAG_BASE_LAYER),
        make_ov(player, KILN_VISUAL_BODY_HANDS, KILN_VISUAL_HIDE, 0, 0, KILN_VISUAL_FLAG_BASE_LAYER),
    };
    CHECK_EQ(store.set_batch(looks, batch, 4), KILN_OK);
    CHECK_EQ(store.body_color_entities(), 0u);
    CHECK_EQ(store.hair_color_entities(), 0u);
    CHECK_EQ(store.body_mask_entities(), 1u);  // custom body-part ITEMs arm visuals.body_masks

    // A second entity with only HIDE or Beard ITEM does not increment body_mask_entities; Hair ITEM does.
    const uint32_t other = 9999;
    KilnVisualOverride hide_brow = make_ov(other, KILN_VISUAL_BODY_EYEBROW, KILN_VISUAL_HIDE);
    KilnVisualOverride beard_item = make_ov(other, KILN_VISUAL_BEARD, KILN_VISUAL_ITEM, 3001);
    CHECK_EQ(store.set(mod, &hide_brow), KILN_OK);
    CHECK_EQ(store.set(mod, &beard_item), KILN_OK);
    CHECK_EQ(store.body_mask_entities(), 1u);
    KilnVisualOverride hair_item = make_ov(other, KILN_VISUAL_HAIR, KILN_VISUAL_ITEM, 3002);
    CHECK_EQ(store.set(mod, &hair_item), KILN_OK);
    CHECK_EQ(store.body_mask_entities(), 2u);
    CHECK_EQ(store.clear_entity(mod, other, 0), KILN_OK);
    CHECK_EQ(store.body_mask_entities(), 1u);

    // Not valid yet: vanilla body slots stay intact.
    resolve(layout);
    CHECK_EQ(out[0].item_info, &vanilla_head);
    CHECK_EQ(out[2].item_info, nullptr);
    CHECK_EQ(out[6].item_info, &vanilla_chest);
    CHECK_EQ(out[11].item_info, &vanilla_hands);

    // Enable body_parts_valid: replacements, EyeBrow addition, Hands hide, and mask recomputation all apply.
    layout.body_parts_valid = true;
    resolve(layout);
    CHECK_EQ(out[0].item_id, custom_head.item_id);
    CHECK_EQ(out[0].item_info, &custom_head);
    CHECK_EQ(out[2].item_id, custom_brow.item_id);
    CHECK_EQ(out[2].item_info, &custom_brow);
    CHECK_EQ(out[6].item_id, custom_chest.item_id);
    CHECK_EQ(out[6].item_info, &custom_chest);
    CHECK_EQ(out[11].item_id, 0u);
    CHECK_EQ(out[11].item_info, nullptr);
    // Armour chest hideMask (bits 6 & 9) hides the custom chest under armour, AND custom chest's hideMask (bit 7) applies.
    CHECK_EQ(hide_mask, (1u << 6) | (1u << 7) | (1u << 9));
    // Custom head's blendShapeMask (0x10) replaces vanilla head's (0x04).
    CHECK_EQ(blend_mask, 0x10u);

    // Hiding the worn armour chest removes armour's hideMask while keeping custom chest's hideMask (bit 7).
    KilnVisualOverride hide_armour = make_ov(player, KILN_VISUAL_UPPER_BODY, KILN_VISUAL_HIDE);
    CHECK_EQ(store.set(mod, &hide_armour), KILN_OK);
    resolve(layout);
    CHECK_EQ(out[16].item_info, nullptr);
    CHECK_EQ(out[6].item_info, &custom_chest);
    CHECK_EQ(hide_mask, (1u << 7));
    CHECK_EQ(store.clear_slot(mod, player, KILN_VISUAL_UPPER_BODY, 0), KILN_OK);

    // EyeBrow without APPLY_WHEN_EMPTY stays empty.
    KilnVisualOverride brow_no_empty = make_ov(player, KILN_VISUAL_BODY_EYEBROW, KILN_VISUAL_ITEM, custom_brow.item_id);
    CHECK_EQ(store.set(mod, &brow_no_empty), KILN_OK);
    resolve(layout);
    CHECK_EQ(out[2].item_info, nullptr);
    CHECK_EQ(store.clear_slot(mod, player, KILN_VISUAL_BODY_EYEBROW, 0), KILN_OK);

    // Unknown item id (e.g. client without the mod): vanilla preset part stays untouched.
    KilnVisualOverride unknown_head = make_ov(player, KILN_VISUAL_BODY_HEAD, KILN_VISUAL_ITEM, 0xdead9999u, 0,
                                              KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod, &unknown_head), KILN_OK);
    resolve(layout);
    CHECK_EQ(out[0].item_info, &vanilla_head);
    CHECK_EQ(blend_mask, 0x04u);
    CHECK_EQ(hide_mask, (1u << 6) | (1u << 7) | (1u << 9));
    // The same for all thirteen parts at once: what the preset has stays, what it doesn't have stays empty.
    for (uint32_t k = 0; k < kvis::kBodyPartSlotCount; ++k) {
        KilnVisualOverride unknown = make_ov(player, KILN_VISUAL_BODY_HEAD + k, KILN_VISUAL_ITEM, 0xdead9000u + k, 0,
                                             KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
        CHECK_EQ(store.set(mod, &unknown), KILN_OK);
    }
    resolve(layout);
    for (uint32_t k = 0; k < kvis::kBodyPartSlotCount; ++k) {
        CHECK_EQ(out[engine_indices[k]].item_id, world.base_slots[engine_indices[k]].item_id);
        CHECK_EQ(out[engine_indices[k]].item_info, world.base_slots[engine_indices[k]].item_info);
    }
    CHECK_EQ(hide_mask, armour_chest.hide_mask);
    CHECK_EQ(blend_mask, vanilla_head.blend_shape_mask);
    CHECK_EQ(store.clear_entity(mod, player, 0), KILN_OK);
    // One part of many is unknown: the others are the look's.
    KilnVisualOverride one_unknown = make_ov(player, KILN_VISUAL_BODY_CHEST, KILN_VISUAL_ITEM, 0xdead9001u);
    CHECK_EQ(store.set(mod, &one_unknown), KILN_OK);
    resolve(layout);
    CHECK_EQ(out[0].item_info, &custom_head);
    CHECK_EQ(out[2].item_info, &custom_brow);
    CHECK_EQ(out[6].item_info, &vanilla_chest);
    CHECK_EQ(store.clear_entity(mod, player, 0), KILN_OK);

    // Local preview wins over mod override and base layer.
    KilnVisualOverride preview_head = make_ov(player, KILN_VISUAL_BODY_HEAD, KILN_VISUAL_ITEM, custom_head.item_id, 0,
                                              KILN_VISUAL_FLAG_LOCAL_PREVIEW | KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY);
    CHECK_EQ(store.set(mod, &preview_head), KILN_OK);
    resolve(layout);
    CHECK_EQ(out[0].item_info, &custom_head);
    CHECK_EQ(blend_mask, 0x10u);
}

} // namespace

int main(int argc, char** argv) {
    const bool threads_only = argc > 1 && std::strcmp(argv[1], "--threads-only") == 0;
    kiln::gate::functions::bind(fake_gate());
    if (!threads_only) {
        test_validation_and_composition();
        test_equipment_visuals_simulation();
        test_placed_part_masks();
        test_glider_spawn_simulation();
        test_non_player_visual_entities();
        test_non_player_visual_destroy_retry();
        test_colors_validation();
        test_base_layer_precedence();
        test_colors_apply_and_copies();
        test_color_copy_cap();
        test_color_copy_reclaim_clock_order();
        test_preview_colors();
        test_preview_body_tints();
        test_body_slots();
        test_body_style_and_colour_layering();
        test_body_part_slots();
    }
    test_concurrent_rcu_reads_and_writes();
    if (g_failures > 0) {
        std::fprintf(stderr, "FAILED %d assertions\n", g_failures);
        return 1;
    }
    std::printf("visuals_core_test: PASS\n");
    return 0;
}
