// SPDX-License-Identifier: MIT
// gate: binder frame (kiln.world: client-world AnimationGraphSlotComponent retargeting around client_entity_attachment)
// Client-side AnimationGraphSlotComponent retargeting around client_entity_attachment (KILN_WORLD_CLIENT only).
#include "client_attachment_slots.h"
#include "client_attachment_slots_math.h"
#include "drawn_slots.h"
#include "rider_seat.h"
#include "rider_view.h"

#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <string_view>
#include <vector>

#ifdef _WIN32
#include <windows.h>
#endif

#include "game_functions/world.g.h"
#include "world_internal.h"
#include "wraps.h"

namespace kw::client_attachment_slots {
namespace {

namespace gf = kiln::gate::functions;

constexpr std::string_view kProgramName = "client_entity_attachment";
constexpr std::string_view kRenderTransformShort = "RenderTransform";
constexpr std::string_view kRenderTransformQualified = "keen::ecs::RenderTransform";

SlotComponentLayout g_layout{};
bool g_enabled = false;
bool g_failed = false;
uint32_t g_render_tf_hash = 0;
uint32_t g_anim_slot_hash = 0;
uint32_t g_anim_graph_hash = 0;
uint32_t g_client_entity_anim_hash = 0;
uint32_t g_despawn_link_hash = 0;

KilnHandle g_wrap = 0;
uint64_t g_checked_session = 0;
std::atomic<int32_t> g_render_tf_write_slot{-1};
std::atomic<bool> g_faulted{false};

// Where a mod reads a body's slots on its own screen (drawn_slots.h): a copy of its own, which goes on when the wrap is off.
constexpr char kDrawnService[] = "kiln.internal.drawn_slots";
drawn_slots::Book g_drawn;
std::atomic<bool> g_drawn_on{false};
bool g_drawn_published = false;

KilnResult KILN_CALL read_drawn(uint32_t body, uint32_t slot, const float* offset, drawn_slots::Answer* out) {
    if (!body || !offset || !out || out->size < sizeof(drawn_slots::Answer)) return KILN_ERR_INVALID_ARGUMENT;
    for (int i = 0; i < 3; ++i)
        if (!std::isfinite(offset[i])) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_drawn_on.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    *out = g_drawn.read(body, slot, offset, rider_view::clock());
    return KILN_OK;
}
constexpr drawn_slots::Table kDrawnTable{{sizeof(drawn_slots::Table), 1}, &read_drawn};

struct StashedEntity {
    KilnEntity entity = 0;
    const uint8_t* render_tf = nullptr;
    uint8_t* anim_slot = nullptr;
    WorldTransformData old_tf{};
};

// Stack-backed stash for attached entities in one slice (normally 0 or 1); avoids heap traffic on the hot path.
struct StashBuffer {
    static constexpr size_t kInlineCap = 16;
    StashedEntity inline_items[kInlineCap]{};
    size_t count = 0;
    std::vector<StashedEntity> overflow;

    void push(const StashedEntity& item) {
        if (count < kInlineCap) {
            inline_items[count++] = item;
            return;
        }
        if (overflow.empty()) {
            overflow.reserve(kInlineCap * 2);
            overflow.assign(inline_items, inline_items + kInlineCap);
        }
        overflow.push_back(item);
        ++count;
    }

    const StashedEntity* data() const { return overflow.empty() ? inline_items : overflow.data(); }
    size_t size() const { return count; }
};

struct CollectCtx {
    KilnGameSlice* slice = nullptr;
    uintptr_t client_world = 0;
    int32_t rt_write_slot = -1;
    StashBuffer* stash = nullptr;
    rider_view::Swaps* riders = nullptr;  // somebody is on their way, or goes with a slot
};

// POD-only SEH helpers (no objects with destructors in __try frames).
bool seh_read_render_transform(const uint8_t* rt, const SlotComponentLayout& layout, WorldTransformData* out) {
#ifdef _WIN32
    __try {
        for (unsigned i = 0; i < 3; ++i)
            std::memcpy(&out->position[i], rt + layout.rt_pos_offset[i], sizeof(out->position[i]));
        std::memcpy(out->orientation, rt + layout.rt_quat_offset, sizeof(out->orientation));
        std::memcpy(out->scale, rt + layout.rt_scale_offset, sizeof(out->scale));
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
#else
    for (unsigned i = 0; i < 3; ++i)
        std::memcpy(&out->position[i], rt + layout.rt_pos_offset[i], sizeof(out->position[i]));
    std::memcpy(out->orientation, rt + layout.rt_quat_offset, sizeof(out->orientation));
    std::memcpy(out->scale, rt + layout.rt_scale_offset, sizeof(out->scale));
    return true;
#endif
}

bool seh_read_slot_header(const uint8_t* slot, const SlotComponentLayout& layout, uint64_t* mask, int64_t origin[3]) {
#ifdef _WIN32
    __try {
        std::memcpy(mask, slot + layout.slots_initialized_offset, sizeof(*mask));
        for (unsigned i = 0; i < 3; ++i)
            std::memcpy(&origin[i], slot + layout.origin_offset[i], sizeof(origin[i]));
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
#else
    std::memcpy(mask, slot + layout.slots_initialized_offset, sizeof(*mask));
    for (unsigned i = 0; i < 3; ++i)
        std::memcpy(&origin[i], slot + layout.origin_offset[i], sizeof(origin[i]));
    return true;
#endif
}

RetargetStatus seh_apply_retarget(uint8_t* slot, uint32_t slot_size, const SlotComponentLayout& layout,
                                  const RetargetDelta& delta, const int64_t expected_origin[3]) {
#ifdef _WIN32
    __try {
        return apply_retarget_delta(slot, slot_size, layout, delta, expected_origin);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return RetargetStatus::Faulted;
    }
#else
    return apply_retarget_delta(slot, slot_size, layout, delta, expected_origin);
#endif
}

enum class ComponentProbe : uint8_t {
    Absent = 0,
    Present = 1,
    Faulted = 2,
};

bool call_get_component(uintptr_t world, uint32_t hash, KilnEntity entity, Slice* out) {
    *out = Slice{};
    if (!world) return false;
    return gf::world::getComponent::call(g_owner, out, reinterpret_cast<void*>(world), hash, entity).ok();
}

ComponentProbe probe_component(uintptr_t world, uint32_t hash, KilnEntity entity) {
    Slice s{};
    if (!call_get_component(world, hash, entity, &s)) return ComponentProbe::Faulted;
    return s.ptr != nullptr ? ComponentProbe::Present : ComponentProbe::Absent;
}

bool check_reflected_component(const KilnTypesApi* types, std::string_view qualified_name, uint32_t expected_hash,
                               std::string* why) {
    const KilnType* t = types->type_by_name(kstr(qualified_name));
    if (!t) {
        if (why) *why = std::string(qualified_name) + " is not reflected";
        return false;
    }
    KilnTypeInfo info{};
    info.size = sizeof(info);
    if (types->type_info(t, &info) != KILN_OK || info.kind != KILN_TYPE_STRUCT || !info.type_size) {
        if (why) *why = std::string(qualified_name) + " has no usable component metadata";
        return false;
    }
    if (info.hash && info.hash != expected_hash) {
        if (why) {
            char buf[160];
            std::snprintf(buf, sizeof(buf), "%.*s hash mismatch: reflected 0x%08x != computed 0x%08x",
                          static_cast<int>(qualified_name.size()), qualified_name.data(), info.hash, expected_hash);
            *why = buf;
        }
        return false;
    }
    return true;
}

// rider_view::SlotReader: the slots #605 wrote in this frame, from the transform the program is about to copy. #607 writes those
// of a body with ClientEntityAnimation at any time, so these are left alone, as below.
bool place_of_slot(uintptr_t world, KilnEntity body, uint32_t slot, rider_view::Pose* out) {
    Slice slots{}, transform{};
    WorldTransformData at{};
    std::array<uint8_t, 4096> copy;
    if (g_layout.anim_slot_size > copy.size()) return false;
    const ComponentProbe entity_anim = probe_component(world, g_client_entity_anim_hash, body);
    if (entity_anim == ComponentProbe::Present) return false;
    if (entity_anim == ComponentProbe::Faulted || !call_get_component(world, g_anim_slot_hash, body, &slots) ||
        !call_get_component(world, g_render_tf_hash, body, &transform)) {
        g_faulted.store(true, std::memory_order_release);
        return false;
    }
    if (!slots.ptr || slots.size != g_layout.anim_slot_size || !transform.ptr || transform.size != g_layout.render_transform_size)
        return false;
    if (!seh_copy(copy.data(), slots.ptr, g_layout.anim_slot_size) ||
        !seh_read_render_transform(static_cast<const uint8_t*>(transform.ptr), g_layout, &at)) {
        g_faulted.store(true, std::memory_order_release);
        return false;
    }
    return rider_view::slot_place(copy.data(), g_layout.anim_slot_size, g_layout, at, slot, out);
}

// The bodies a mod asks about, copied at the start of a client step: what the game wrote for the last picture. Costs nothing
// while nobody asks.
void copy_drawn() {
    if (!g_drawn_on.load(std::memory_order_relaxed) || !g_drawn.count()) return;
    const uintptr_t world = g_api->world(KILN_WORLD_CLIENT);
    if (!world) return;
    const double now = rider_view::clock();
    static std::vector<uint32_t> bodies;  // only the client world's thread runs this
    static std::vector<uint8_t> copy;
    g_drawn.wanted(now, &bodies);
    copy.resize(g_layout.anim_slot_size);
    for (const uint32_t body : bodies) {
        Slice slots{};
        if (!call_get_component(world, g_anim_slot_hash, body, &slots)) {
            g_drawn_on.store(false, std::memory_order_release);
            KW_W("drawn slots: off (world.getComponent faulted)");
            return;
        }
        const bool here = slots.ptr && slots.size == g_layout.anim_slot_size && seh_copy(copy.data(), slots.ptr, copy.size());
        g_drawn.copied(body, here ? copy.data() : nullptr, g_layout, now);
    }
}

// At client Pre this is the last picture. At #608 this is the parent the program will copy.
bool picture(uintptr_t world, KilnEntity entity, WorldTransformData* out) {
    Slice transform{};
    if (!world) world = g_api->world(KILN_WORLD_CLIENT);
    return world && call_get_component(world, g_render_tf_hash, entity, &transform) &&
        transform.ptr && transform.size == g_layout.render_transform_size &&
        seh_read_render_transform(static_cast<const uint8_t*>(transform.ptr), g_layout, out);
}

uint32_t KILN_CALL collect_before(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    auto& c = *static_cast<CollectCtx*>(user);
    if (!entity) return 0;
    if (c.riders) c.riders->before(c.slice, iter, entity, c.client_world, &place_of_slot, &picture);

    uint32_t rt_size = 0;
    uint8_t writable = 0;
    const auto* rt = static_cast<const uint8_t*>(
        game_slice_slot(c.slice, iter, KILN_GAME_LIST_WRITE, c.rt_write_slot, &rt_size, &writable));
    if (!rt || !writable || rt_size != g_layout.render_transform_size) return 0;

    // Look up the entity's AnimationGraphSlotComponent in the client world storage.
    Slice slot_slice{};
    if (!call_get_component(c.client_world, g_anim_slot_hash, entity, &slot_slice)) {
        g_faulted.store(true, std::memory_order_release);
        return 1;
    }
    if (!slot_slice.ptr || slot_slice.size != g_layout.anim_slot_size) return 0;

    // Retarget only entities driven by #605 update_animation_graph_slots_2 (AnimationGraphComponent2, no DespawnLink).
    // Excluding ClientEntityAnimation avoids any concurrent write with #607 client_entity_animation (which reads CurrentTransform).
    // Any SEH fault while probing these components fails closed and disables the wrap on the next Pre.
    const ComponentProbe anim_graph = probe_component(c.client_world, g_anim_graph_hash, entity);
    if (anim_graph == ComponentProbe::Faulted) {
        g_faulted.store(true, std::memory_order_release);
        return 1;
    }
    if (anim_graph != ComponentProbe::Present) return 0;

    const ComponentProbe entity_anim = probe_component(c.client_world, g_client_entity_anim_hash, entity);
    if (entity_anim == ComponentProbe::Faulted) {
        g_faulted.store(true, std::memory_order_release);
        return 1;
    }
    if (entity_anim == ComponentProbe::Present) return 0;

    const ComponentProbe despawn_link = probe_component(c.client_world, g_despawn_link_hash, entity);
    if (despawn_link == ComponentProbe::Faulted) {
        g_faulted.store(true, std::memory_order_release);
        return 1;
    }
    if (despawn_link == ComponentProbe::Present) return 0;

    WorldTransformData old_tf{};
    if (!seh_read_render_transform(rt, g_layout, &old_tf)) {
        g_faulted.store(true, std::memory_order_release);
        return 1;
    }

    const auto* slot_bytes = static_cast<const uint8_t*>(slot_slice.ptr);
    uint64_t mask = 0;
    int64_t origin[3]{};
    if (!seh_read_slot_header(slot_bytes, g_layout, &mask, origin)) {
        g_faulted.store(true, std::memory_order_release);
        return 1;
    }

    // Confirm #605 populated at least one slot from this exact old_tf before stashing.
    if ((mask & valid_slot_mask(g_layout.slot_count)) == 0) return 0;
    if (!origin_matches_position(origin, old_tf.position)) return 0;

    StashedEntity entry{};
    entry.entity = entity;
    entry.render_tf = rt;
    entry.anim_slot = static_cast<uint8_t*>(const_cast<void*>(slot_slice.ptr));
    entry.old_tf = old_tf;
    c.stash->push(entry);
    return 0;
}

void KILN_CALL wrap_client_entity_attachment(KilnGameSlice* slice, void*) {
    const int32_t rt_slot = g_render_tf_write_slot.load(std::memory_order_acquire);
    if (!slice || slice->world_kind != KILN_WORLD_CLIENT || slice->count == 0 ||
        rt_slot < 0 || !g_layout.valid || g_faulted.load(std::memory_order_acquire)) {
        game_slice_run_original(slice);
        return;
    }

    const uintptr_t client_world = g_api->world(KILN_WORLD_CLIENT);
    const auto* ctx = reinterpret_cast<const ProgramCtx*>(slice->program_ctx);
    uintptr_t slice_storage = 0;
    if (!client_world || !ctx || !ctx->job ||
        !seh_copy(&slice_storage, ctx->job, sizeof(slice_storage)) ||
        slice_storage != storage_of(client_world)) {
        game_slice_run_original(slice);
        return;
    }

    StashBuffer stash;
    rider_view::Swaps riders;
    CollectCtx collect{slice, client_world, rt_slot, &stash, rider_view::drawing() ? &riders : nullptr};
    const KilnResult iter_rc = game_slice_iterate(slice, &collect_before, &collect);

    const KilnResult orig_rc = game_slice_run_original(slice);
    riders.put_back();
    if (iter_rc != KILN_OK || orig_rc != KILN_OK || stash.size() == 0 ||
        g_faulted.load(std::memory_order_acquire))
        return;

    const StashedEntity* items = stash.data();
    for (size_t i = 0; i < stash.size(); ++i) {
        const StashedEntity& item = items[i];
        WorldTransformData new_tf{};
        if (!seh_read_render_transform(item.render_tf, g_layout, &new_tf)) {
            g_faulted.store(true, std::memory_order_release);
            return;
        }
        const RetargetDelta delta = compute_retarget_delta(item.old_tf, new_tf);
        if (delta.status != RetargetStatus::Updated) continue;

        const RetargetStatus rc =
            seh_apply_retarget(item.anim_slot, g_layout.anim_slot_size, g_layout, delta, item.old_tf.position);
        if (rc == RetargetStatus::Faulted) {
            g_faulted.store(true, std::memory_order_release);
            return;
        }
    }
}

void disable_wrap(const char* why) {
    g_failed = true;
    g_render_tf_write_slot.store(-1, std::memory_order_release);
    rider_view::off();
    if (g_wrap) {
        game_program_unwrap(g_wrap);
        g_wrap = 0;
    }
    KW_W("client_attachment_slots: off (%s)", why);
}

}  // namespace

void ready() {
    shutdown();
    g_layout = SlotComponentLayout{};
    g_failed = false;
    g_faulted.store(false, std::memory_order_release);

    if (!g_api || g_api->size < offsetof(KilnApi, session) + sizeof(void*) || g_api->side() != KILN_SIDE_CLIENT)
        return;
    if (!F.programs || !gf::world::getComponent::is_resolved() || L.world_storage < 0 ||
        !g_api->feature(kstr("world.lifecycle"))) {
        KW_I("client_attachment_slots: off (missing world.programs, world.getComponent, or world.lifecycle)");
        return;
    }
    const KilnTypesApi* types = program_types();
    std::string why;
    if (!read_layout(types, &g_layout, &why)) {
        KW_W("client_attachment_slots: off (%s)", why.c_str());
        return;
    }
    g_anim_slot_hash = component_hash("AnimationGraphSlotComponent");
    if (g_layout.anim_slot_hash && g_layout.anim_slot_hash != g_anim_slot_hash) {
        KW_W("client_attachment_slots: off (AnimationGraphSlotComponent hash mismatch: reflected 0x%08x != computed 0x%08x)",
             g_layout.anim_slot_hash, g_anim_slot_hash);
        return;
    }
    g_render_tf_hash = component_hash("RenderTransform");
    g_anim_graph_hash = component_hash("AnimationGraphComponent2");
    g_client_entity_anim_hash = component_hash("ClientEntityAnimation");
    g_despawn_link_hash = component_hash("DespawnLink");
    if (!check_reflected_component(types, "keen::ecs::AnimationGraphComponent2", g_anim_graph_hash, &why) ||
        !check_reflected_component(types, "keen::ecs::ClientEntityAnimation", g_client_entity_anim_hash, &why) ||
        !check_reflected_component(types, "keen::ecs::DespawnLink", g_despawn_link_hash, &why)) {
        KW_W("client_attachment_slots: off (%s)", why.c_str());
        return;
    }
    g_enabled = true;
    rider_view::ready();
    if (!g_drawn_published && g_api->register_service)
        g_drawn_published = g_api->register_service(g_owner, kstr(kDrawnService), &kDrawnTable) == KILN_OK;
    g_drawn_on.store(g_drawn_published, std::memory_order_release);
    KW_I("client_attachment_slots: ready (RenderTransform %u B, AnimationGraphSlotComponent %u B, %u slots x %u B)",
         g_layout.render_transform_size, g_layout.anim_slot_size, g_layout.slot_count, g_layout.slot_stride);
}

bool pre(const KilnTickInfo*) {
    copy_drawn();
    if (!g_enabled || g_failed) return false;
    rider_view::tick();
    rider_view::previous(0, &picture);
    if (g_faulted.load(std::memory_order_acquire)) {
        disable_wrap("SEH fault while reading or updating AnimationGraphSlotComponent");
        return false;
    }
    if (g_wrap) {
        KilnGameWrapInfo info{};
        info.size = sizeof(info);
        if (game_wrap_info(g_wrap, &info) != KILN_OK) {
            g_wrap = 0;
            disable_wrap("client_entity_attachment wrap handle is no longer present");
            return false;
        }
        if (info.state == KILN_WRAP_REFUSED || info.state == KILN_WRAP_REMOVED) {
            g_wrap = 0;
            disable_wrap(info.detail[0] ? info.detail : "client_entity_attachment wrap refused or removed");
            return false;
        }
        if (info.disabled != KILN_WRAP_OK) {
            // Keep g_wrap set so disable_wrap() calls game_program_unwrap() and releases the exclusive REPLACE slot.
            disable_wrap(info.detail[0] ? info.detail : "client_entity_attachment wrap disabled");
            return false;
        }
    }
    const uint64_t session = game_world_session(KILN_WORLD_CLIENT);
    if (!session) return false;
    if (session == g_checked_session && g_wrap) return false;

    const int32_t idx = game_program_find(KILN_WORLD_CLIENT, kstr(kProgramName));
    if (idx < 0) {
        if (game_programs_has_directory(KILN_WORLD_CLIENT))
            disable_wrap("client_entity_attachment was not found in the client program directory");
        return false;
    }
    KilnStr writes[16]{};
    const int32_t count = game_program_list(KILN_WORLD_CLIENT, idx, KILN_GAME_LIST_WRITE, writes, 16);
    int32_t rt_slot = -1;
    if (count > 0) {
        const int32_t limit = count < 16 ? count : 16;
        for (int32_t i = 0; i < limit; ++i) {
            const std::string_view name = sv(writes[i]);
            if (name == kRenderTransformShort || name == kRenderTransformQualified) {
                rt_slot = i;
                break;
            }
        }
    }
    if (rt_slot < 0) {
        disable_wrap("client_entity_attachment has no RenderTransform write slot");
        return false;
    }
    g_render_tf_write_slot.store(rt_slot, std::memory_order_release);
    rider_view::session(idx);
    g_checked_session = session;
    if (!g_wrap) {
        KilnHandle h = 0;
        const KilnResult rc = game_program_wrap(g_owner, KILN_WORLD_CLIENT, idx, KILN_WRAP_REPLACE, 0,
                                                &wrap_client_entity_attachment, nullptr, &h);
        if (rc != KILN_OK) {
            char msg[128];
            std::snprintf(msg, sizeof(msg), "could not wrap client_entity_attachment (rc=%d)", rc);
            disable_wrap(msg);
            return false;
        }
        g_wrap = h;
        KilnGameWrapInfo info{};
        info.size = sizeof(info);
        if (game_wrap_info(g_wrap, &info) == KILN_OK &&
            (info.state == KILN_WRAP_REFUSED || info.state == KILN_WRAP_REMOVED)) {
            g_wrap = 0;
            disable_wrap(info.detail[0] ? info.detail : "client_entity_attachment wrap refused");
            return false;
        }
        KW_I("client_attachment_slots: wrapped client_entity_attachment (index %d, RenderTransform write slot %d)",
             idx, rt_slot);
        return true;
    }
    return false;
}

void world_event(const KilnWorldEvent* event) {
    if (!event || event->kind != KILN_WORLD_CLIENT) return;
    if (event->event != KILN_WORLD_STOPPING && event->event != KILN_WORLD_STARTED) return;
    g_checked_session = 0;
    g_render_tf_write_slot.store(-1, std::memory_order_release);
    rider_view::off();
    g_drawn.clear();
}

void shutdown() {
    g_enabled = false;
    g_drawn_on.store(false, std::memory_order_release);
    g_drawn.clear();
    g_checked_session = 0;
    g_render_tf_write_slot.store(-1, std::memory_order_release);
    rider_view::off();
    if (g_wrap) {
        game_program_unwrap(g_wrap);
        g_wrap = 0;
    }
}

}  // namespace kw::client_attachment_slots
