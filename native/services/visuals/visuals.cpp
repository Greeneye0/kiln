// SPDX-License-Identifier: MIT
// gate: binder visuals (kiln.visuals v1 plugin entry, sigdb + kiln.types resolution, kiln.gate.functions subscriptions, and owner cleanup)
#include <windows.h>

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <string_view>

#include "kiln_api.h"
#include "kiln_game_enum.hpp"
#include "../owner_retire.h"
#include "game_functions/content.g.h"
#include "game_functions/items.g.h"
#include "game_functions/preview.g.h"
#include "game_functions/visuals.g.h"
#include "game_functions/world.g.h"
#include "services/kiln_bone_layer.h"
#include "services/kiln_caps.h"
#include "services/kiln_creature_model.h"
#include "services/kiln_types.h"
#include "services/kiln_visuals.h"
#include "services/kiln_world.h"

#include "attachment_visibility.h"
#include "body_attach.h"
#include "body_masks.h"
#include "body_physics.h"
#include "body_places.h"
#include "body_regions.h"
#include "body_scale.h"
#include "bone_layer.h"
#include "creature_attachments.h"
#include "creature_model.h"
#include "figure_lines.h"
#include "item_lookup.h"
#include "line_wind.h"
#include "model_ref.h"
#include "own_pose_service.h"
#include "preview_parts.h"
#include "seh.h"
#include "services/kiln_model_ref.h"
#include "services/kiln_own_bones.h"
#include "visuals_core.h"

namespace {

namespace gf = kiln::gate::functions;

const KilnApi*      g_api = nullptr;
KilnOwner           g_owner = 0;
const KilnCapsApi*  g_caps = nullptr;
const KilnWorldApi* g_world = nullptr;
KilnHandle          g_entity_prog = 0;

// Keep Store and EntityVisualTracker alive for process lifetime so static destruction never races hooked game worker threads.
kvis::Store&               g_store = *new kvis::Store();
kvis::EntityVisualTracker& g_entity_tracker = *new kvis::EntityVisualTracker();
kvis::VisualLayout         g_layout;

using AttachmentDraw = gf::visuals::dynamicRenderModel::tap_attachmentHide;
struct DrawState {
    std::mutex mu;
    std::atomic<bool> ready{false};
    std::atomic<bool> faulted{false};
    bool bound = false;
    gf::Subscription hook;
    kav::VisibilityPlan plan;
};
DrawState& g_draw = *new DrawState();
std::atomic<KilnHandle> g_world_cap_sub{0};  // kiln.caps: on_world_cap_changed

constexpr uintptr_t kMinUserAddr = 0x10000; // kiln-game-value: not a game value: Win64 null-guard page floor
constexpr size_t    kEqStackCap = 16;
struct EquipmentFrame {
    void*                  out_slots = nullptr;
    void*                  params = nullptr;
    uintptr_t              caller = 0;
    uint64_t               epoch = 0;
    kvis::EquipmentPending pending{};
};
thread_local EquipmentFrame t_eq_stack[kEqStackCap]{};
thread_local size_t         t_eq_depth = 0;
// The parts' masks of the resolve on_equipment_after just finished, for on_equipment_placed. That one runs last: kiln.preview
// (at 100) pictures the character from the same masks, without the parts, so it has to read them before the parts' own go in.
thread_local EquipmentFrame t_eq_placed{};
constexpr int32_t kEqPlacedOrder = 1000;  // kiln-game-value: not a game value: its place among the AFTER subscribers
thread_local uint64_t       t_preview_epoch = 0;

struct VisualHookSubs {
    std::mutex mu;
    bool ready = false;
    bool can_eq = false;
    bool can_preview = false;
    bool can_glider = false;
    bool colors_layout_ok = false;
    bool armed = false;
    gf::Subscription preview_after;
    gf::Subscription eq_placed;
    gf::Subscription eq_after;
    gf::Subscription eq_before;
    gf::Subscription glider_mid;
    // Body (since 0.2.0-dev.33.17, client): the render worker's colour and gradient taps, each armed while an entity has such
    // an entry (Store::body_color_entities / hair_color_entities), apart from the equipment hooks above.
    bool can_body_colors = false;
    bool can_hair_colors = false;
    gf::Subscription body_colors;
    gf::Subscription hair_gradient;
};
// Heap-allocated so static destruction never calls into kiln.gate.functions during DLL unload.
VisualHookSubs&       g_subs = *new VisualHookSubs();
std::atomic<uint64_t> g_eq_arm_epoch{0};
// Set by the Gate's on_disabled (a tap faulted and was taken out); the next sync drops that tap for the session.
std::atomic<bool>     g_body_colors_faulted{false};
std::atomic<bool>     g_hair_colors_faulted{false};

struct ProgSlots {
    uint64_t session = 0;
    int32_t  s_item_registry = -1;
    int32_t  o_equipment = -1;
    int32_t  o_player_state = -1;
    int32_t  o_ag_slots = -1;
    int32_t  o_despawn_link = -1;
    int32_t  o_hide = -1;
    int32_t  o_slot_sel = -1;
    int32_t  o_inventory = -1;
} g_prog_slots;

KilnStr ks(const char* s) { return KilnStr{s, s ? std::strlen(s) : 0}; }

void logf(int level, const char* fmt, ...) {
    if (!g_api || !g_api->log) return;
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    if (n > 0) g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n)});
}

void report_cap(const char* name, uint32_t state, uint32_t reason, const char* text) {
    if (!g_caps || !g_caps->report) return;
    g_caps->report(g_owner, ks(name), state, reason, ks(text));
}

bool cst(const char* name, uint32_t* out) {
    int64_t v = -1;
    if (!g_api || !g_api->constant || g_api->constant(ks(name), &v) != KILN_OK || v < 0) return false;
    *out = static_cast<uint32_t>(v);
    return true;
}

bool feat(const char* name) {
    return g_api && g_api->feature && g_api->feature(ks(name));
}

bool find_struct_field(const KilnTypesApi* types, const KilnType* type, const char* field_name,
                       uint32_t* out_off, const KilnType** out_field_type) {
    if (!types || !types->type_info || !types->type_field || !type || !field_name) return false;
    const size_t target_len = std::strlen(field_name);
    const KilnType* cur = type;
    for (int depth = 0; cur && depth < 16; ++depth) {
        KilnTypeInfo info{};
        info.size = sizeof(info);
        if (types->type_info(cur, &info) != KILN_OK) return false;
        if (info.kind == KILN_TYPE_TYPEDEF) {
            cur = info.inner;
            continue;
        }
        for (uint32_t i = 0; i < info.field_count; ++i) {
            KilnTypeField f{};
            if (types->type_field(cur, i, &f) != KILN_OK) continue;
            if (f.name.len == target_len && f.name.ptr && std::memcmp(f.name.ptr, field_name, target_len) == 0) {
                if (out_off) *out_off = static_cast<uint32_t>(f.offset);
                if (out_field_type) *out_field_type = f.type;
                return true;
            }
        }
        cur = info.inner;
    }
    return false;
}

bool resolve_item_info_offsets(const KilnTypesApi* types, uint32_t* out_slot, uint32_t* out_hide,
                               uint32_t* out_blend, uint32_t* out_placed) {
    if (!types || !types->type_by_name) return false;
    const KilnType* item_type = types->type_by_name(ks("keen::ItemInfo"));
    if (!item_type) return false;

    uint32_t eq_base = 0;
    const KilnType* eq_type = nullptr;
    if (!find_struct_field(types, item_type, "equipment", &eq_base, &eq_type) || !eq_type) return false;

    uint32_t off_slot = 0, off_hide = 0, off_blend = 0, off_placed = 0;
    if (!find_struct_field(types, eq_type, "slot", &off_slot, nullptr)) return false;
    if (!find_struct_field(types, eq_type, "hideMask", &off_hide, nullptr)) return false;
    if (!find_struct_field(types, eq_type, "blendShapeMask", &off_blend, nullptr)) return false;
    if (!find_struct_field(types, eq_type, "placedEntity", &off_placed, nullptr)) return false;

    *out_slot = eq_base + off_slot;
    *out_hide = eq_base + off_hide;
    *out_blend = eq_base + off_blend;
    *out_placed = eq_base + off_placed;
    return true;
}

uint32_t reflected_size(const KilnTypesApi* types, const KilnType* type) {
    if (!types || !types->type_info || !type) return 0;
    KilnTypeInfo info{};
    info.size = sizeof(info);
    return types->type_info(type, &info) == KILN_OK ? info.type_size : 0u;
}

// keen::ItemInfo's size and ItemInfo.itemColorCombinationSetup.{color0,color1,color2,isSet}, for the colour copies (v2).
// All from kiln.types: no game offsets in code. False (and `out` untouched) when any is missing or does not fit.
bool resolve_color_layout(const KilnTypesApi* types, kvis::VisualLayout* out) {
    if (!types || !types->type_by_name || !out) return false;
    const KilnType* item_type = types->type_by_name(ks("keen::ItemInfo"));
    if (!item_type) return false;
    const uint32_t item_size = reflected_size(types, item_type);
    if (item_size == 0 || item_size > kvis::kMaxItemInfoBytes) return false;

    uint32_t setup_off = 0;
    const KilnType* setup_type = nullptr;
    if (!find_struct_field(types, item_type, "itemColorCombinationSetup", &setup_off, &setup_type) || !setup_type) {
        return false;
    }
    static const char* const kColorFields[3] = {"color0", "color1", "color2"};
    uint32_t color_off[3]{};
    for (int i = 0; i < 3; ++i) {
        uint32_t off = 0;
        const KilnType* color_type = nullptr;
        if (!find_struct_field(types, setup_type, kColorFields[i], &off, &color_type) || !color_type) return false;
        if (reflected_size(types, color_type) != sizeof(uint32_t)) return false;
        color_off[i] = setup_off + off;
        if (static_cast<uint64_t>(color_off[i]) + sizeof(uint32_t) > item_size) return false;
    }
    uint32_t is_set_off = 0;
    if (!find_struct_field(types, setup_type, "isSet", &is_set_off, nullptr)) return false;
    is_set_off += setup_off;
    if (is_set_off >= item_size) return false;

    out->item_info_size = item_size;
    for (int i = 0; i < 3; ++i) out->color_off[i] = color_off[i];
    out->color_is_set_off = is_set_off;
    out->colors_valid = true;
    return true;
}

// visuals.colors_preview: the geometry of the stock preview's appearance record, from sigdb (docs/re/building.md 3.2.2).
// The displacements are signed bytes relative to the producer's record cursor (preview/prefix.base): the GUID, colours 0 and
// 1 and the 'has colours' byte at base + disp, colour 2 at the cursor itself. The producer reads the item's own colours from
// ItemInfo fields sigdb pins; they must be the fields kiln.types names (the colour copies write those), else the preview and
// the world would not be drawing from the same data. Needs the colour layout and slot_count first. False leaves `out` as it was.
bool resolve_preview_layout(kvis::VisualLayout* out) {
    uint32_t stride = 0, count = 0, sel_stride = 0, base = 0, guid_d = 0, c0_d = 0, c1_d = 0, flag_d = 0;
    uint32_t i0 = 0, i1 = 0, i2 = 0, iset = 0;
    if (!out || !out->colors_valid || out->slot_count == 0) return false;
    if (!cst("preview/prefix.stride", &stride) || !cst("preview/selection.count", &count) ||
        !cst("preview/selection.stride", &sel_stride) || !cst("preview/prefix.base", &base) ||
        !cst("preview/prefix.guid_disp", &guid_d) || !cst("preview/prefix.color0_disp", &c0_d) ||
        !cst("preview/prefix.color1_disp", &c1_d) || !cst("preview/prefix.flag_disp", &flag_d) ||
        !cst("preview/item.color0", &i0) || !cst("preview/item.color1", &i1) || !cst("preview/item.color2", &i2) ||
        !cst("preview/item.color_set", &iset)) {
        return false;
    }
    // One record per resolved slot, read from the array the resolve filled.
    if (sel_stride != sizeof(kvis::GameVisualSlot) || count != out->slot_count) return false;
    if (stride == 0 || stride > kvis::kMaxPreviewRecordBytes || base >= stride) return false;
    if (guid_d > 0xff || c0_d > 0xff || c1_d > 0xff || flag_d > 0xff) return false;
    if (i0 != out->color_off[0] || i1 != out->color_off[1] || i2 != out->color_off[2] || iset != out->color_is_set_off) {
        return false;
    }
    auto at = [&](uint32_t disp, uint32_t* o) {
        const int64_t v = static_cast<int64_t>(base) + static_cast<int8_t>(static_cast<uint8_t>(disp));
        if (v < 0 || v >= static_cast<int64_t>(stride)) return false;
        *o = static_cast<uint32_t>(v);
        return true;
    };
    uint32_t guid = 0, c0 = 0, c1 = 0, flag = 0;
    if (!at(guid_d, &guid) || !at(c0_d, &c0) || !at(c1_d, &c1) || !at(flag_d, &flag)) return false;
    const uint32_t c2 = base;
    if (guid + sizeof(kvis::VisualGuid) > stride || c0 + 4 > stride || c1 + 4 > stride || c2 + 4 > stride || flag + 1 > stride) {
        return false;
    }
    out->preview_record_stride = stride;
    out->preview_record_count = count;
    out->preview_guid_off = guid;
    out->preview_color_off[0] = c0;
    out->preview_color_off[1] = c1;
    out->preview_color_off[2] = c2;
    out->preview_flag_off = flag;
    return true;
}

bool resolve_entity_visual_layout(const KilnTypesApi* types, const KilnWorldApi* world, kvis::VisualLayout* out) {
    if (!types || !types->type_by_name || !world || !world->component_hash || !out) return false;

    const KilnType* item_type = types->type_by_name(ks("keen::ItemInfo"));
    if (!item_type) return false;
    uint32_t eq_base = 0;
    const KilnType* eq_type = nullptr;
    if (!find_struct_field(types, item_type, "equipment", &eq_base, &eq_type) || !eq_type) return false;

    uint32_t off_slot = 0;
    uint32_t off_ve = 0;
    const KilnType* ve_type = nullptr;
    if (!find_struct_field(types, eq_type, "slot", &off_slot, nullptr)) return false;
    if (!find_struct_field(types, eq_type, "visualEntity", &off_ve, &ve_type) || !ve_type) return false;
    if (reflected_size(types, ve_type) != sizeof(kvis::VisualGuid)) return false;

    const int64_t invalid_slot = kiln::game_enum::value(types, "keen::EquipmentSlotType", "Invalid");
    if (invalid_slot < 0 || invalid_slot > 255) return false;

    const KilnType* dl_type = types->type_by_name(ks("keen::ecs::DespawnLink"));
    const uint32_t dl_sz = reflected_size(types, dl_type);
    uint32_t dl_parent_off = 0, dl_death_off = 0;
    if (!dl_type || dl_sz < sizeof(uint32_t) + sizeof(uint8_t) || dl_sz > 64 ||
        !find_struct_field(types, dl_type, "parentEntityId", &dl_parent_off, nullptr) ||
        !find_struct_field(types, dl_type, "despawnOnDeath", &dl_death_off, nullptr) ||
        dl_parent_off + sizeof(uint32_t) > dl_sz || dl_death_off + sizeof(uint8_t) > dl_sz) {
        return false;
    }

    const KilnType* pir_type = types->type_by_name(ks("keen::ecs::PlayerInRange"));
    const uint32_t pir_sz = reflected_size(types, pir_type);
    if (!pir_type || pir_sz == 0 || pir_sz > 16) return false;

    const uint32_t dl_hash = world->component_hash(ks("DespawnLink"));
    const uint32_t pir_hash = world->component_hash(ks("PlayerInRange"));
    if (dl_hash == 0 || pir_hash == 0) return false;

    out->item_equip_slot_off = eq_base + off_slot;
    out->item_visual_entity_off = eq_base + off_ve;
    out->invalid_equip_slot = static_cast<uint8_t>(invalid_slot);
    out->despawn_link_hash = dl_hash;
    out->despawn_link_size = dl_sz;
    out->despawn_link_parent_off = dl_parent_off;
    out->despawn_link_on_death_off = dl_death_off;
    out->player_in_range_hash = pir_hash;
    out->player_in_range_size = pir_sz;

    // Optional Hide layout (respect Hide.isHidden when present on non-player holders).
    const KilnType* hide_type = types->type_by_name(ks("keen::ecs::Hide"));
    const uint32_t hide_sz = reflected_size(types, hide_type);
    uint32_t hide_off = 0;
    if (hide_type && hide_sz > 0 && find_struct_field(types, hide_type, "isHidden", &hide_off, nullptr) &&
        hide_off + sizeof(uint8_t) <= hide_sz) {
        out->hide_valid = true;
        out->hide_size = hide_sz;
        out->hide_is_hidden_off = hide_off;
    }

    // Optional SlotSelection + Inventory layout (for non-ApplyWhenEmpty real-item checks on NPCs with SlotSelection).
    const KilnType* sel_type = types->type_by_name(ks("keen::ecs::SlotSelection"));
    const KilnType* inv_type = types->type_by_name(ks("keen::ecs::Inventory"));
    const KilnType* stack_type = types->type_by_name(ks("keen::ItemStack"));
    const KilnType* slot_id_type = types->type_by_name(ks("keen::InventorySlotId"));
    const uint32_t sel_sz = reflected_size(types, sel_type);
    const uint32_t inv_sz = reflected_size(types, inv_type);
    const uint32_t stack_sz = reflected_size(types, stack_type);
    const uint32_t slot_id_sz = reflected_size(types, slot_id_type);
    if (sel_type && inv_type && stack_type && slot_id_type && sel_sz > 0 && inv_sz > 0 && stack_sz > 0 && slot_id_sz > 0) {
        uint32_t action_off = 0, action_id_off = 0, eq_data_off = 0, shield_off = 0;
        uint32_t sid_ent_off = 0, sid_idx_off = 0, inv_slots_off = 0, stack_id_off = 0;
        const KilnType* action_type = nullptr;
        const KilnType* eq_data_type = nullptr;
        const KilnType* slots_arr_type = nullptr;
        uint32_t vanity_offs[KILN_VISUAL_FEET + 1]{};
        uint32_t armour_offs[KILN_VISUAL_FEET + 1]{};
        static constexpr const char* kVanityFields[KILN_VISUAL_FEET + 1] = {
            "vanityHead", "vanityUpperBody", "vanityArms", "vanityLowerBody", "vanityFeet",
        };
        static constexpr const char* kArmourFields[KILN_VISUAL_FEET + 1] = {
            "armourHead", "armourUpperBody", "armourArms", "armourLowerBody", "armourFeet",
        };
        bool ok =
            find_struct_field(types, sel_type, "actionItem", &action_off, &action_type) && action_type &&
            find_struct_field(types, action_type, "itemId", &action_id_off, nullptr) &&
            find_struct_field(types, sel_type, "equipment", &eq_data_off, &eq_data_type) && eq_data_type &&
            find_struct_field(types, eq_data_type, "shield", &shield_off, nullptr) &&
            find_struct_field(types, slot_id_type, "entityId", &sid_ent_off, nullptr) &&
            find_struct_field(types, slot_id_type, "slotIndex", &sid_idx_off, nullptr) &&
            find_struct_field(types, inv_type, "slots", &inv_slots_off, &slots_arr_type) && slots_arr_type &&
            find_struct_field(types, stack_type, "id", &stack_id_off, nullptr);
        for (uint32_t i = 0; ok && i <= KILN_VISUAL_FEET; ++i) {
            uint32_t vo = 0, ao = 0;
            ok = find_struct_field(types, eq_data_type, kVanityFields[i], &vo, nullptr) &&
                 find_struct_field(types, eq_data_type, kArmourFields[i], &ao, nullptr);
            if (ok) {
                vanity_offs[i] = eq_data_off + vo;
                armour_offs[i] = eq_data_off + ao;
            }
        }
        const uint32_t slots_arr_sz = ok ? reflected_size(types, slots_arr_type) : 0u;
        const uint32_t slot_count = (ok && slots_arr_sz >= stack_sz && (slots_arr_sz % stack_sz) == 0)
                                        ? (slots_arr_sz / stack_sz)
                                        : 0u;
        if (ok && slot_count > 0 && action_off + action_id_off + sizeof(uint32_t) <= sel_sz &&
            eq_data_off + shield_off + slot_id_sz <= sel_sz && inv_slots_off + slots_arr_sz <= inv_sz &&
            sid_ent_off + sizeof(uint32_t) <= slot_id_sz && sid_idx_off + sizeof(uint8_t) <= slot_id_sz &&
            stack_id_off + sizeof(uint32_t) <= stack_sz) {
            out->slot_selection_valid = true;
            out->slot_sel_size = sel_sz;
            out->slot_sel_action_item_id_off = action_off + action_id_off;
            for (uint32_t i = 0; i <= KILN_VISUAL_FEET; ++i) {
                out->slot_sel_vanity_off[i] = vanity_offs[i];
                out->slot_sel_armour_off[i] = armour_offs[i];
            }
            out->slot_sel_shield_off = eq_data_off + shield_off;
            out->slot_id_entity_off = sid_ent_off;
            out->slot_id_index_off = sid_idx_off;
            out->inv_size = inv_sz;
            out->inv_slots_off = inv_slots_off;
            out->inv_slot_stride = stack_sz;
            out->inv_slot_count = slot_count;
            out->inv_slot_id_off = stack_id_off;
        }
    }

    return true;
}

bool mem_copy_in(uintptr_t addr, void* dst, size_t n, void*) {
    return kvis::seh::copy_in(addr, dst, n);
}

bool mem_copy_out(uintptr_t addr, const void* src, size_t n, void*) {
    return kvis::seh::copy_out(addr, src, n);
}

bool mem_current_entity_id(const void* ctx, uint32_t* out_id, void*) {
    if (reinterpret_cast<uintptr_t>(ctx) < kMinUserAddr || !out_id) return false;
    uint32_t id = 0;
    const auto r = gf::world::currentEntityId::call(g_owner, const_cast<void*>(ctx), &id);
    if (!r.ok()) {
        *out_id = 0;
        return false;
    }
    // CurrentEntityId can also return a pointer to the result. Follow the
    // same contract as kiln.world's guarded_entity for that calling form.
    if (r.value && r.value != &id)
        return kvis::seh::copy_in(reinterpret_cast<uintptr_t>(r.value), out_id, sizeof *out_id);
    *out_id = id;
    return true;
}

bool mem_item_registry_find(uint32_t item_id, const void* registry, const void** out_info, void*) {
    if (reinterpret_cast<uintptr_t>(registry) < kMinUserAddr || !out_info || item_id == 0) return false;
    const auto r = kvis::find_own_item(g_owner, item_id, registry);
    if (!r.ok()) {
        *out_info = nullptr;
        return false;
    }
    *out_info = r.value;
    return true;
}

const kvis::VisualMemOps kLiveMemOps{
    &mem_copy_in,
    &mem_copy_out,
    &mem_current_entity_id,
    &mem_item_registry_find,
    nullptr,
};

// body/GradientLookup through the Gate: the texture of a hair or beard colour preset (0 when it has none).
uint32_t mem_gradient_lookup(const void* registry, uint32_t color_id, void*) {
    if (reinterpret_cast<uintptr_t>(registry) < kMinUserAddr || color_id == 0) return 0;
    const auto r = gf::visuals::gradientLookup::call(g_owner, registry, color_id);
    return r.ok() ? r.value : 0u;
}

const kvis::BodyTapOps kBodyTapOps{
    &mem_copy_in,
    &mem_copy_out,
    &mem_current_entity_id,
    &mem_gradient_lookup,
    nullptr,
};

struct ProgCallCtx {
    KilnProgramCtx* ctx = nullptr;
    uint64_t*       iter = nullptr;
    void*           cmdbuf = nullptr;
};

const void* prog_read_other(int32_t slot, uint32_t entity_id, uint32_t* out_size, void* user) {
    if (slot < 0 || !g_world || !g_world->read_other) return nullptr;
    const auto* c = static_cast<const ProgCallCtx*>(user);
    return g_world->read_other(c->ctx, c->iter[slot], entity_id, out_size);
}

const void* prog_read_equipment(uint32_t entity_id, uint32_t* out_size, void* user) {
    return prog_read_other(g_prog_slots.o_equipment, entity_id, out_size, user);
}

const void* prog_read_player_state(uint32_t entity_id, uint32_t* out_size, void* user) {
    return prog_read_other(g_prog_slots.o_player_state, entity_id, out_size, user);
}

const void* prog_read_ag_slots(uint32_t entity_id, uint32_t* out_size, void* user) {
    return prog_read_other(g_prog_slots.o_ag_slots, entity_id, out_size, user);
}

const void* prog_read_despawn_link(uint32_t entity_id, uint32_t* out_size, void* user) {
    return prog_read_other(g_prog_slots.o_despawn_link, entity_id, out_size, user);
}

const void* prog_read_hide(uint32_t entity_id, uint32_t* out_size, void* user) {
    return prog_read_other(g_prog_slots.o_hide, entity_id, out_size, user);
}

const void* prog_read_slot_selection(uint32_t entity_id, uint32_t* out_size, void* user) {
    return prog_read_other(g_prog_slots.o_slot_sel, entity_id, out_size, user);
}

const void* prog_read_inventory(uint32_t entity_id, uint32_t* out_size, void* user) {
    return prog_read_other(g_prog_slots.o_inventory, entity_id, out_size, user);
}

uint32_t prog_create_visual_entity(uint32_t holder_id, const kvis::VisualGuid& guid, void* user) {
    const auto* c = static_cast<const ProgCallCtx*>(user);
    if (!c || !c->cmdbuf || holder_id == 0) return 0;

    uint8_t dl_buf[64]{};
    uint8_t pir_buf[16]{};
    std::memcpy(dl_buf + g_layout.despawn_link_parent_off, &holder_id, sizeof(holder_id));
    dl_buf[g_layout.despawn_link_on_death_off] = 0;

    kvis::seh::CreateEntityComp comps[2]{};
    comps[0].hash = g_layout.despawn_link_hash;
    comps[0].flags = 0;
    comps[0].data = dl_buf;
    comps[0].size = g_layout.despawn_link_size;
    comps[1].hash = g_layout.player_in_range_hash;
    comps[1].flags = 0;
    comps[1].data = pir_buf;
    comps[1].size = g_layout.player_in_range_size;

    kvis::seh::CreateEntitySpec spec{};
    spec.parent_entity_id = holder_id;
    std::memcpy(spec.template_guid, guid.b, sizeof(spec.template_guid));
    spec.comps = comps;
    spec.comp_count = 2;
    spec.flags_2a = 0;
    spec.flag_2c = 0;

    uint32_t out_id = 0;
    const auto r = gf::items::commandCreateEntity::call(g_owner, c->cmdbuf, &out_id, holder_id, 0u, &spec);
    return r.ok() ? out_id : 0;
}

bool prog_destroy_visual_entity(uint32_t holder_id, uint32_t visual_entity_id, void* user) {
    const auto* c = static_cast<const ProgCallCtx*>(user);
    if (!c || !c->cmdbuf || visual_entity_id == 0) return false;
    const auto r = gf::items::cmdDestroyEntity::call(g_owner, c->cmdbuf, holder_id, visual_entity_id);
    return r.ok() && r.value != 0;
}

void KILN_CALL visual_entities_program(KilnProgramCtx* ctx, uint64_t* iter, KilnEntity, void*) {
    if (!ctx || !iter || !g_world || !g_entity_prog || !g_layout.entity_visuals_valid) return;
    if (g_store.active_count() == 0 && g_entity_tracker.tracked_count() == 0) return;

    uint64_t session = 1;
    if (g_world->header.size >= offsetof(KilnWorldApi, game_world_session) + sizeof(void*) &&
        g_world->game_world_session) {
        session = g_world->game_world_session(KILN_WORLD_SERVER);
    } else if (g_world->server_world) {
        session = static_cast<uint64_t>(g_world->server_world());
    }
    if (session == 0) session = 1;

    if (g_prog_slots.session != session) {
        g_prog_slots.session = session;
        g_prog_slots.s_item_registry = g_world->program_slot(g_entity_prog, KILN_SLOT_SINGLETON, ks("g38_items::ItemRegistry"));
        g_prog_slots.o_equipment = g_world->program_slot(g_entity_prog, KILN_SLOT_OTHER_READ, ks("Equipment"));
        g_prog_slots.o_player_state = g_world->program_slot(g_entity_prog, KILN_SLOT_OTHER_READ, ks("PlayerState"));
        g_prog_slots.o_ag_slots = g_world->program_slot(g_entity_prog, KILN_SLOT_OTHER_READ, ks("ServerAnimationGraphSlotComponent"));
        g_prog_slots.o_despawn_link = g_world->program_slot(g_entity_prog, KILN_SLOT_OTHER_READ, ks("DespawnLink"));
        g_prog_slots.o_hide = g_world->program_slot(g_entity_prog, KILN_SLOT_OTHER_READ, ks("Hide"));
        g_prog_slots.o_slot_sel = g_world->program_slot(g_entity_prog, KILN_SLOT_OTHER_READ, ks("SlotSelection"));
        g_prog_slots.o_inventory = g_world->program_slot(g_entity_prog, KILN_SLOT_OTHER_READ, ks("Inventory"));
    }

    if (g_prog_slots.s_item_registry < 0 || g_prog_slots.o_equipment < 0 || g_prog_slots.o_player_state < 0 ||
        g_prog_slots.o_ag_slots < 0 || g_prog_slots.o_despawn_link < 0) {
        return;
    }

    const void* item_registry = reinterpret_cast<const void*>(iter[g_prog_slots.s_item_registry]);
    void* cmdbuf = g_world->command_buffer ? g_world->command_buffer(ctx) : nullptr;
    if (!item_registry || !cmdbuf) return;

    ProgCallCtx call_ctx{ctx, iter, cmdbuf};
    const kvis::EntityVisualOps ops{
        &mem_copy_in,
        &mem_item_registry_find,
        &prog_read_equipment,
        &prog_read_player_state,
        &prog_read_ag_slots,
        &prog_read_despawn_link,
        &prog_read_hide,
        &prog_read_slot_selection,
        &prog_read_inventory,
        &prog_create_visual_entity,
        &prog_destroy_visual_entity,
        &call_ctx,
    };

    g_entity_tracker.reconcile(g_store, g_layout, ops, item_registry, session);
}

void on_equipment_before(gf::visuals::resolveEquipmentVisuals::BeforeEvent& ev) {
    const uint64_t ep = g_eq_arm_epoch.load(std::memory_order_acquire);
    t_preview_epoch = 0;
    t_eq_placed.pending.active = false;
    if (t_eq_depth > 0 && t_eq_stack[t_eq_depth - 1].epoch != ep) t_eq_depth = 0;
    if (t_eq_depth >= kEqStackCap) return;
    kvis::EquipmentPending pending{};
    kpl::places_caller(ev.caller());
    if (g_store.prepare_equipment_visuals(
            g_layout, kLiveMemOps, ev.outSlots, static_cast<uint32_t*>(ev.inOutHideMask),
            static_cast<uint32_t*>(ev.optOutBlendMask), ev.params, &pending) &&
        pending.active) {
        t_eq_stack[t_eq_depth++] = EquipmentFrame{ev.outSlots, ev.params, ev.caller(), ep, pending};
    }
}

// A recolour that shows its dye because Kiln's colour copies are all in use says so in the log (once, then at most once a
// minute): without it an author sees only "my colours do not draw". One atomic load when nothing was refused.
void log_color_cap_refusals() {
    uint64_t refused = 0;
    if (!g_store.color_copies().poll_cap_refusals(&refused)) return;
    logf(KILN_LOG_WARN,
         "visuals: %llu colour set(s) were not drawn: %zu colour copies are in use (the limit; a copy is freed %llu s after its "
         "last use). Those slots show their dye or the item's own colours. Fewer distinct colours at once avoids it.",
         static_cast<unsigned long long>(refused), kvis::kMaxColorCopies,
         static_cast<unsigned long long>(kvis::kColorCopyGraceMs / 1000));
}

void on_equipment_after(gf::visuals::resolveEquipmentVisuals::AfterEvent& ev) {
    if (t_eq_depth == 0) return;
    const uint64_t ep = g_eq_arm_epoch.load(std::memory_order_acquire);
    const EquipmentFrame& top = t_eq_stack[t_eq_depth - 1];
    if (top.epoch != ep) {
        t_eq_depth = 0;
        t_preview_epoch = 0;
        kvis::discard_preview_colors();
        return;
    }
    if (top.out_slots != ev.outSlots || top.params != ev.params || top.caller != ev.caller()) return;
    kvis::EquipmentPending pending = top.pending;
    t_eq_stack[--t_eq_depth] = EquipmentFrame{};
    // Unwinding (the game's resolve threw or faulted): its out slots hold no result to finish (main's single hook never
    // reached its after-part then either). The frame is popped above, so the stack stays paired.
    if (!pending.active || ev.cancelled() || ev.unwinding()) return;
    if (pending.take_placed(&t_eq_placed.pending)) {
        t_eq_placed.out_slots = ev.outSlots;
        t_eq_placed.params = ev.params;
        t_eq_placed.caller = ev.caller();
        t_eq_placed.epoch = ep;
    }
    g_store.finish_equipment_visuals(
        g_layout, kLiveMemOps, ev.outSlots, static_cast<uint32_t*>(ev.inOutHideMask),
        static_cast<uint32_t*>(ev.optOutBlendMask), ev.params, pending);
    t_preview_epoch = ep;
    log_color_cap_refusals();
}

void on_equipment_placed(gf::visuals::resolveEquipmentVisuals::AfterEvent& ev) {
    if (!t_eq_placed.pending.active) return;
    if (t_eq_placed.epoch == g_eq_arm_epoch.load(std::memory_order_acquire) && t_eq_placed.out_slots == ev.outSlots &&
        t_eq_placed.params == ev.params && t_eq_placed.caller == ev.caller() && !ev.cancelled() && !ev.unwinding())
        g_store.finish_equipment_visuals(
            g_layout, kLiveMemOps, ev.outSlots, static_cast<uint32_t*>(ev.inOutHideMask),
            static_cast<uint32_t*>(ev.optOutBlendMask), ev.params, t_eq_placed.pending);
    t_eq_placed.pending.active = false;
}

// preview.appearancePrefix AFTER (out records, out blend mask, CharacterSetup, selections, item and preset registries): the
// stock preview's producer. After the real function wrote the records, the colours the world drew for the same array go
// in. Patching does not depend on the returned bool (it says whether every lookup succeeded; each record stands alone).
// Unwinding (it threw or faulted) or cancelled (the original never ran): the records hold no result of this call, so
// nothing is patched; this thread's stash is dropped (plain thread-local stores, no game memory).
void on_appearance_prefix_after(gf::preview::appearancePrefix::AfterEvent& ev) {
    const uint64_t ep = g_eq_arm_epoch.load(std::memory_order_acquire);
    if (ev.unwinding() || ev.cancelled() || t_preview_epoch != ep) {
        t_preview_epoch = 0;
        kvis::discard_preview_colors();
        return;
    }
    t_preview_epoch = 0;
    (void)kvis::apply_preview_colors(g_layout, kLiveMemOps, reinterpret_cast<uintptr_t>(ev.out), ev.selections);
}

void on_resolve_spawn_entity_mid(gf::visuals::resolveSpawnEntity::tap_resolveMid::ModifyEvent& ev) {
    uintptr_t item_info = reinterpret_cast<uintptr_t>(ev.itemInfo);
    g_store.apply_glider_spawn(g_layout, kLiveMemOps, reinterpret_cast<uintptr_t>(ev.iter), &item_info);
    ev.itemInfo = reinterpret_cast<void*>(item_info);
}

namespace body_worker = gf::visuals::bodyEquipmentWorker;

// looks/BodyColorsTap: after the worker's three colour lookups, the row's winning skin, eyebrow and eye colours go into its
// frame (the worker gives them to every body slot next). Rows of entities without such an entry are left alone.
void on_body_colors(const body_worker::tap_bodyColors::Event& ev) {
    (void)g_store.apply_body_colors(g_layout, kBodyTapOps, reinterpret_cast<uintptr_t>(ev.block),
                                    reinterpret_cast<uintptr_t>(ev.frame), reinterpret_cast<uintptr_t>(ev.stack));
}

// looks/HairGradientTap: after body/GradientLookup for the hair or beard slot, the texture of the colour preset the row's
// winning entry names replaces the one the character's own colour gave.
void on_hair_gradient(body_worker::tap_hairGradient::ModifyEvent& ev) {
    uint32_t handle = ev.texture;
    if (g_store.apply_hair_gradient(g_layout, kBodyTapOps, reinterpret_cast<uintptr_t>(ev.block),
                                    reinterpret_cast<uintptr_t>(ev.stack), &handle)) {
        ev.texture = handle;
    }
}

void body_colors_disabled(KilnHandle) {
    g_body_colors_faulted.store(true, std::memory_order_release);
    report_cap("visuals.body_colors", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "the body colour link faulted");
}

void hair_colors_disabled(KilnHandle) {
    g_hair_colors_faulted.store(true, std::memory_order_release);
    report_cap("visuals.hair_colors", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "the hair colour link faulted");
}

// The body taps follow their own counts (not active_count): a store with only armour entries never links the worker.
// Caller holds g_subs.mu.
void sync_body_hooks_locked(bool force_disarm) {
    if (g_body_colors_faulted.load(std::memory_order_acquire) && g_subs.can_body_colors) {
        g_subs.body_colors.reset();
        g_subs.can_body_colors = false;
        logf(KILN_LOG_WARN, "visuals: the body colour link faulted; skin, eyebrow and eye colours stay the game's");
    }
    if (g_hair_colors_faulted.load(std::memory_order_acquire) && g_subs.can_hair_colors) {
        g_subs.hair_gradient.reset();
        g_subs.can_hair_colors = false;
        logf(KILN_LOG_WARN, "visuals: the hair colour link faulted; hair and beard colours stay the game's");
    }
    const bool live = !force_disarm && g_subs.ready;
    const bool want_body = live && g_subs.can_body_colors && g_store.body_color_entities() > 0;
    if (want_body != static_cast<bool>(g_subs.body_colors)) {
        if (!want_body) {
            g_subs.body_colors.reset();
        } else {
            g_subs.body_colors = body_worker::tap_bodyColors::observe<&on_body_colors>(
                g_owner, 0, 0, "visuals/BodyColorsTap", &body_colors_disabled);
            if (!g_subs.body_colors) {
                const std::string why = "link failed (rc=" + std::to_string(g_subs.body_colors.status()) + ")";
                g_subs.can_body_colors = false;  // g_layout untouched (in-flight bodies read it): never armed again
                report_cap("visuals.body_colors", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why.c_str());
                logf(KILN_LOG_WARN, "visuals: BodyColorsTap %s; skin, eyebrow and eye colours stay the game's", why.c_str());
            }
        }
    }
    const bool want_hair = live && g_subs.can_hair_colors && g_store.hair_color_entities() > 0;
    if (want_hair != static_cast<bool>(g_subs.hair_gradient)) {
        if (!want_hair) {
            g_subs.hair_gradient.reset();
        } else {
            g_subs.hair_gradient = body_worker::tap_hairGradient::modify<&on_hair_gradient>(
                g_owner, 0, 0, "visuals/HairGradientTap", &hair_colors_disabled);
            if (!g_subs.hair_gradient) {
                const std::string why = "link failed (rc=" + std::to_string(g_subs.hair_gradient.status()) + ")";
                g_subs.can_hair_colors = false;
                report_cap("visuals.hair_colors", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why.c_str());
                logf(KILN_LOG_WARN, "visuals: HairGradientTap %s; hair and beard colours stay the game's", why.c_str());
            }
        }
    }
}

void sync_equipment_hooks(bool force_disarm) {
    std::lock_guard lk(g_subs.mu);
    sync_body_hooks_locked(force_disarm);
    kbm::body_masks_sync(!force_disarm && g_subs.ready && (g_store.body_mask_entities() > 0 || kpp::parts_items()));
    const bool want =
        !force_disarm && g_subs.ready && (g_store.active_count() > 0 || kpl::places_masks_wanted());
    if (want == g_subs.armed) return;
    if (!want) {
        // Disarm before before after so an in-flight call can finish matching its after, then preview and glider.
        g_subs.eq_before.reset();
        g_subs.eq_after.reset();
        g_subs.eq_placed.reset();
        g_subs.preview_after.reset();
        g_subs.glider_mid.reset();
        g_subs.armed = false;
        return;
    }

    bool status_changed = false;
    if (g_subs.can_eq) {
        // Bump epoch with release BEFORE subscribing preview_after / eq_after / eq_before so stale
        // frames in t_eq_stack and stale colors in t_preview_stash from an earlier arm are discarded.
        g_eq_arm_epoch.fetch_add(1, std::memory_order_release);
        if (g_subs.can_preview) {
            g_subs.preview_after = gf::preview::appearancePrefix::after<&on_appearance_prefix_after>(
                g_owner, 0, 0, "visuals/AppearancePrefix");
            if (!g_subs.preview_after) {
                // g_layout stays as install left it (in-flight hook bodies read it without a lock): can_preview off
                // never arms the preview again; eq_before's stash is cleared on every call and nothing applies it
                const std::string why = "hook failed (rc=" + std::to_string(g_subs.preview_after.status()) + ")";
                g_subs.can_preview = false;
                report_cap("visuals.colors_preview", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why.c_str());
                logf(KILN_LOG_WARN, "visuals: AppearancePrefix hook failed (%s); the preview shows the dye", why.c_str());
            }
        }
        // Subscribe after before before so an in-flight call can never leave t_eq_stack unmatched.
        g_subs.eq_placed = gf::visuals::resolveEquipmentVisuals::after<&on_equipment_placed>(
            g_owner, kEqPlacedOrder, 0, "visuals/ResolveEquipmentVisuals");
        if (g_subs.eq_placed) {
            g_subs.eq_after = gf::visuals::resolveEquipmentVisuals::after<&on_equipment_after>(
                g_owner, 0, 0, "visuals/ResolveEquipmentVisuals");
        }
        if (g_subs.eq_after) {
            g_subs.eq_before = gf::visuals::resolveEquipmentVisuals::before<&on_equipment_before>(
                g_owner, 0, 0, "visuals/ResolveEquipmentVisuals");
        }
        if (!g_subs.eq_after || !g_subs.eq_before) {
            const KilnResult rc = !g_subs.eq_placed ? g_subs.eq_placed.status()
                                  : !g_subs.eq_after ? g_subs.eq_after.status() : g_subs.eq_before.status();
            g_subs.eq_before.reset();
            g_subs.eq_after.reset();
            g_subs.eq_placed.reset();
            g_subs.preview_after.reset();
            g_subs.can_eq = false;  // g_layout untouched (read by in-flight bodies): these hooks are never armed again
            if (g_subs.can_preview) {
                g_subs.can_preview = false;
                report_cap("visuals.colors_preview", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                           "the ResolveEquipmentVisuals hook is not active");
            }
            const std::string err = "hook failed (rc=" + std::to_string(rc) + ")";
            report_cap("visuals.equipment", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, err.c_str());
            report_cap("visuals.colors", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                       "the ResolveEquipmentVisuals hook is not active");
            report_cap("visuals.body", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                       "the ResolveEquipmentVisuals hook is not active");
            report_cap("visuals.body_parts", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                       "the ResolveEquipmentVisuals hook is not active");
            logf(KILN_LOG_WARN, "visuals: ResolveEquipmentVisuals hook failed (%s)", err.c_str());
            status_changed = true;
        }
    }

    if (g_subs.can_glider) {
        g_subs.glider_mid = gf::visuals::resolveSpawnEntity::tap_resolveMid::modify<&on_resolve_spawn_entity_mid>(
            g_owner, 0, 0, "visuals/ResolveSpawnEntityMid");
        if (!g_subs.glider_mid) {
            const std::string err = "hook failed (rc=" + std::to_string(g_subs.glider_mid.status()) + ")";
            g_subs.can_glider = false;  // g_layout untouched (read by in-flight bodies): never armed again
            report_cap("visuals.glider", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, err.c_str());
            logf(KILN_LOG_WARN, "visuals: ResolveSpawnEntityMid hook failed (%s)", err.c_str());
            status_changed = true;
        }
    }

    if (status_changed) {
        std::string detail;
        if (g_subs.can_eq && g_subs.can_glider) {
            detail = g_subs.colors_layout_ok ? "equipment (with colours) and glider hooks active"
                                             : "equipment and glider hooks active; colors:reflection missing";
        } else if (g_subs.can_eq) {
            detail = "equipment hook active; glider:hook failed";
        } else if (g_subs.can_glider) {
            detail = "eq:hook failed; glider hook active";
        } else {
            detail = "eq:hook failed; glider:hook failed";
        }
        g_store.set_hook_status(g_subs.can_eq, g_subs.can_glider, detail.c_str());
    }
    g_subs.armed = true;
}

void sync_visual_hooks(bool force_disarm = false) {
    sync_equipment_hooks(force_disarm);
    if (!force_disarm) kpp::parts_sync();  // the figure of the character preview may wear what just changed
}

void on_attachment_draw(AttachmentDraw::ModifyEvent& event) {
    g_draw.plan.apply(event, [](void* ctx, uint32_t* id) { return mem_current_entity_id(ctx, id, nullptr); },
                      &kav::draw_matches);
}

void disable_attachment_draw(KilnHandle) {
    g_draw.faulted.store(true, std::memory_order_release);
    g_draw.ready.store(false, std::memory_order_release);
    g_draw.plan.clear();
    report_cap("visuals.attachment_draw", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
               "dynamic model visibility hook could not run");
}

void update_attachment_draw_cap() {
    bool ecs_ok = false;
    {
        std::lock_guard lock(g_draw.mu);
        if (!g_draw.bound || g_draw.faulted.load(std::memory_order_acquire)) return;
        ecs_ok = kav::draw_ecs_ready();
        g_draw.ready.store(ecs_ok, std::memory_order_release);
        if (!ecs_ok) {
            g_draw.plan.clear();
            g_draw.hook.reset();
        }
    }
    if (ecs_ok) {
        report_cap("visuals.attachment_draw", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE,
                   "client display of independently drawn attachment models");
    } else {
        report_cap("visuals.attachment_draw", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
                   "need world.ecs_read (exact client ECS profile)");
    }
}

// visuals.attachment_draw and visuals.creature_model need kiln.world's entity reads.
void KILN_CALL on_world_cap_changed(const KilnCapRow* row, uint32_t, void*) {
    if (!row || !row->name.ptr || std::string_view(row->name.ptr, row->name.len) != "world.ecs_read") return;
    update_attachment_draw_cap();
    kcm::creatures_update();
}

KilnResult KILN_CALL api_hide_attachments(KilnOwner owner, uint32_t client, const KilnVisualsAttachmentHide* rows,
                                          uint32_t count) {
    if (!owner || (count && (!client || !rows))) return KILN_ERR_INVALID_ARGUMENT;
    std::unique_lock lock(g_draw.mu);
    if (count && kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (count && (!g_draw.ready.load(std::memory_order_acquire) || g_draw.faulted.load(std::memory_order_acquire) ||
                  !kav::draw_ecs_ready()))
        return KILN_ERR_UNAVAILABLE;
    const auto world = count ? kav::draw_world(client) : 0;
    if (count && !world) return KILN_ERR_NOT_FOUND;
    const auto rc = g_draw.plan.replace(owner, client, world, rows, count);
    if (rc != KILN_OK) return rc;
    if (g_draw.plan.empty()) {
        g_draw.hook.reset();
    } else if (!g_draw.hook && count) {
        g_draw.hook = AttachmentDraw::modify<&on_attachment_draw>(
            g_owner, 0, 0, "visuals/AttachmentHideCall", &disable_attachment_draw);
        if (g_draw.hook.status() == static_cast<KilnResult>(KILN_HOOKS_ERR_UNCHECKED)) {
            // Not now: a game thread could not be checked and nothing was written. The next list tries again.
            g_draw.plan.clear();
            return KILN_ERR_UNAVAILABLE;
        }
        if (!g_draw.hook) {
            g_draw.faulted.store(true, std::memory_order_release);
            g_draw.ready.store(false, std::memory_order_release);
            g_draw.plan.clear();
            lock.unlock();
            disable_attachment_draw(0);
            return KILN_ERR_UNAVAILABLE;
        }
    }
    return KILN_OK;
}

void KILN_CALL owner_retiring(KilnOwner owner, void*) {
    kiln::retire::mark(owner);
    (void)api_hide_attachments(owner, 0, nullptr, 0);
    kbs::body_retire(owner);
    kbp::physics_retire(owner);
    kcm::creatures_retire(owner);
    kpl::places_retire(owner);
    kpp::parts_retire(owner);
    kbl::layer_retire(owner);
    kop::retire(owner);
    g_store.retire_owner(owner);
    sync_visual_hooks();
}

// ---- KilnVisualsApi table implementation ----

KilnResult KILN_CALL api_set(KilnOwner owner, const KilnVisualOverride* entry) {
    const KilnResult rc = g_store.set(owner, entry);
    if (rc == KILN_OK) sync_visual_hooks();
    return rc;
}

KilnResult KILN_CALL api_set_batch(KilnOwner owner, const KilnVisualOverride* entries, uint32_t count) {
    const KilnResult rc = g_store.set_batch(owner, entries, count);
    if (rc == KILN_OK) sync_visual_hooks();
    return rc;
}

KilnResult KILN_CALL api_clear_slot(KilnOwner owner, uint32_t entity_id, uint32_t slot, uint32_t flags) {
    const KilnResult rc = g_store.clear_slot(owner, entity_id, slot, flags);
    if (rc == KILN_OK) sync_visual_hooks();
    return rc;
}

KilnResult KILN_CALL api_clear_entity(KilnOwner owner, uint32_t entity_id, uint32_t flags) {
    const KilnResult rc = g_store.clear_entity(owner, entity_id, flags);
    if (rc == KILN_OK) sync_visual_hooks();
    return rc;
}

KilnResult KILN_CALL api_clear_owner(KilnOwner owner) {
    (void)api_hide_attachments(owner, 0, nullptr, 0);
    kbs::body_retire(owner);
    kbp::physics_retire(owner);
    kcm::creatures_retire(owner);
    kpl::places_retire(owner);
    kpp::parts_retire(owner);
    kbl::layer_retire(owner);
    kop::retire(owner);
    const KilnResult rc = g_store.clear_owner(owner);
    if (rc == KILN_OK) sync_visual_hooks();
    return rc;
}

KilnResult KILN_CALL api_get_effective(uint32_t entity_id, uint32_t slot, KilnVisualOverride* out) {
    return g_store.get_effective(entity_id, slot, out);
}

KilnResult KILN_CALL api_status(KilnVisualsStatus* out) {
    return g_store.status(out);
}

KilnResult KILN_CALL api_set_ex(KilnOwner owner, const KilnVisualOverride* entry, const KilnVisualColors* colors) {
    const KilnResult rc = g_store.set_ex(owner, entry, colors);
    if (rc == KILN_OK) sync_visual_hooks();
    return rc;
}

KilnResult KILN_CALL api_set_batch_ex(KilnOwner owner, const KilnVisualOverride* entries, const KilnVisualColors* colors,
                                      uint32_t count) {
    const KilnResult rc = g_store.set_batch_ex(owner, entries, colors, count);
    if (rc == KILN_OK) sync_visual_hooks();
    return rc;
}

KilnResult KILN_CALL api_get_effective_ex(uint32_t entity_id, uint32_t slot, KilnVisualOverride* out,
                                          KilnVisualColors* out_colors) {
    return g_store.get_effective_ex(entity_id, slot, out, out_colors);
}

// Parts in mods' places: body_places.cpp keeps them. A part that hides body parts or raises fits needs the equipment hook.
KilnResult KILN_CALL api_placed_part_defs(KilnOwner owner, const KilnVisualsPlacedPartDef* defs, uint32_t count,
                                          uint32_t row_size) {
    const KilnResult rc = kpl::placed_part_defs(owner, defs, count, row_size);
    if (rc == KILN_OK) sync_visual_hooks();
    return rc;
}

KilnResult KILN_CALL api_placed_parts(KilnOwner owner, uint32_t entity_id, const KilnVisualsPlacedPart* parts, uint32_t count,
                                      uint32_t row_size, const uint8_t* regions, uint32_t region_count) {
    const KilnResult rc = kpl::placed_parts(owner, entity_id, parts, count, row_size, regions, region_count);
    if (rc == KILN_OK) sync_visual_hooks();
    return rc;
}

// ---- the figure of the character preview (preview_parts.cpp) ----
bool figure_slot(uint32_t visual_slot, uint32_t* engine_slot) {
    if (visual_slot == KILN_VISUAL_HAIR || visual_slot == KILN_VISUAL_BEARD)
        *engine_slot = g_layout.body_slot_indices[visual_slot - KILN_VISUAL_HAIR];
    else if (kvis::is_body_part_slot(visual_slot))
        *engine_slot = g_layout.body_part_slot_indices[visual_slot - KILN_VISUAL_BODY_HEAD];
    else
        return false;
    return true;
}

bool figure_worn(uint32_t entity, kpp::Outfit& out) {
    kvis::EntityEffective worn;
    if (!g_store.copy_entity_effective(entity, &worn)) return false;
    for (uint32_t v = KILN_VISUAL_HAIR; v <= KILN_VISUAL_BODY_FEET; ++v) {
        uint32_t slot = 0;
        if (!worn.has_slot[v] || !figure_slot(v, &slot) || slot >= kpp::kBodySlots) continue;
        const KilnVisualOverride& row = worn.slots[v];
        if (row.mode == KILN_VISUAL_ITEM && row.item_id)
            out[slot] = {true, row.item_id, (row.flags & KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY) != 0};
        else if (row.mode == KILN_VISUAL_HIDE)
            out[slot] = {true, 0, false};
    }
    return true;
}

bool figure_item(uint32_t item, const void* items) {
    const void* info = nullptr;
    return mem_item_registry_find(item, items, &info, nullptr) && info;
}

// What a worn item hides in the world. The game adds that up from its own lookup, which answers a copy for an item this game
// lacks, so this asks the same way and not as figure_item does.
uint32_t figure_hides(uint32_t item, const void* items) {
    uint32_t hides = 0;
    if (reinterpret_cast<uintptr_t>(items) < kMinUserAddr || item == 0) return 0;
    const auto r = gf::content::itemRegistryFind::call(g_owner, item, const_cast<void*>(items));
    if (!r.ok() || !r.value ||
        !mem_copy_in(reinterpret_cast<uintptr_t>(r.value) + g_layout.item_hide_mask_off, &hides, sizeof hides, nullptr))
        return 0;
    return hides;
}

KilnResult KILN_CALL api_figure(KilnOwner owner, const KilnVisualsFigure* figure, uint32_t* left) {
    const KilnResult rc = kpp::figure(owner, figure, left);
    if (rc == KILN_OK) sync_equipment_hooks(false);  // the fits of the head's shape on the parts it wears
    return rc;
}

// 1.0's row (its player models): not in this release.
KilnResult KILN_CALL wings_later(KilnOwner, const KilnVisualsWing*, uint32_t) { return KILN_ERR_UNAVAILABLE; }

const KilnVisualsFigureApi kVisualsTable = {{{
    {sizeof(KilnVisualsFigureApi), KILN_VISUALS_VERSION},
    &api_set,
    &api_set_batch,
    &api_clear_slot,
    &api_clear_entity,
    &api_clear_owner,
    &api_get_effective,
    &api_status,
    &api_set_ex,
    &api_set_batch_ex,
    &api_get_effective_ex,
    &kav::creature_attachments,  // 33.x (api-geometry): creature_attachments.cpp
    &kav::creature_drawables,
    &kav::attachment_current,
    &api_hide_attachments,
    &kmr::model_bounds,
    &kbs::body_shapes,  // char-1b-body: body_scale.cpp
    &kcm::creature_models,  // creature_model.cpp
    &kcm::creature_model_state,
    &kcm::model_guid,
    &api_placed_part_defs,  // parts in mods' places: body_places.cpp
    &api_placed_parts,
    &kpl::placed_part_state,
}, &wings_later}, &api_figure};

void KILN_CALL on_unload(void*) {
    const KilnHandle cap_sub = g_world_cap_sub.exchange(0);
    if (cap_sub && g_caps && g_caps->unsubscribe) (void)g_caps->unsubscribe(cap_sub);
    {
        std::lock_guard lock(g_draw.mu);
        g_draw.bound = false;
        g_draw.ready.store(false, std::memory_order_release);
        g_draw.plan.clear();
        g_draw.hook.reset();
    }
    {
        std::lock_guard lk(g_subs.mu);
        g_subs.ready = false;
    }
    sync_visual_hooks(true);
    if (g_entity_prog && g_world &&
        g_world->header.size >= offsetof(KilnWorldApi, unregister_program) + sizeof(void*) &&
        g_world->unregister_program) {
        (void)g_world->unregister_program(g_entity_prog);
        g_entity_prog = 0;
    }
    g_layout.entity_visuals_valid = false;
    g_prog_slots = ProgSlots{};
    g_entity_tracker.reset();
    kmr::model_ref_unload();
    kav::attachments_unload();
    kcm::creatures_unload();
    kbs::body_unload();
    kba::attach_unload();
    kbm::body_masks_unload();
    kbp::physics_unload();
    kpp::parts_unload();
    kbr::regions_unload();
    kpl::places_unload();
    kbl::layer_unload();
    kop::unload();
    klw::wind_unload();
    kiln::retire::shut_down();
}

// Tracked writes owned by kiln.visuals (char-1a-look): Appearance.Set and Barber.Wear write a character's look
// (CharacterSetup) through the game's write tracking, so the save and every player's game learn of it as they do of the
// barber's. A service has no manifest: it declares here, before the first server world registers its programs. A joined
// client has no tracked writes (the server decides).
static void declare_look_writes() {
    const auto* w = g_world;
    if (!w || w->header.size < offsetof(KilnWorldApi, write_declare) + sizeof(w->write_declare) || !w->write_declare) return;
    const KilnStr names[] = {{"CharacterSetup", 14}};
    const KilnResult rc = w->write_declare(g_owner, ks(KILN_VISUALS_SERVICE), names, 1);
    if (rc == KILN_OK) logf(KILN_LOG_INFO, "visuals: tracked writes of CharacterSetup declared (character looks)");
    else logf(KILN_LOG_INFO, "visuals: tracked writes of CharacterSetup not declared (%d): Appearance.Set stays off",
              static_cast<int>(rc));
}

void KILN_CALL on_ready(void*) {
    g_caps = static_cast<const KilnCapsApi*>(g_api->service(ks(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    kmr::model_ref_report(g_caps);
    kav::attachments_ready(g_caps);
    g_world = static_cast<const KilnWorldApi*>(g_api->service(ks(KILN_WORLD_SERVICE), KILN_WORLD_VERSION));
    declare_look_writes();
    kbs::body_ready(g_caps, g_world);  // char-1b-body: drawn body sizes (client only)
    kba::attach_ready(g_caps, g_world);  // body-width-attach: held items on unevenly scaled bodies (client only)
    kbp::physics_ready(g_caps, g_world);  // char-1b2-body: colliders, step height, camera
    kcm::creatures_ready(g_caps);
    kop::ready(g_caps, g_world);  // bones of mods' own (client only)
    kbl::layer_ready(g_caps, g_world);  // bone clips, turns by code and body proportions (client only)
    klw::wind_ready(g_caps);  // the breeze on swinging lines (client only)
    kpl::places_ready(g_caps, g_world);  // parts in mods' places (client only)
    kbr::regions_ready(g_caps, kpl::places_drawn());  // hidden body regions (client only)
    kfl::lines_ready();  // the figure's swinging lines (client only)
    if (g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side && g_api->side() == KILN_SIDE_SERVER) {
        report_cap("visuals.attachment_draw", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client drawing only");
    } else if (kiln_caps_held(g_caps, ks("visuals.attachment_draw"))) {
        report_cap("visuals.attachment_draw", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY,
                   "held by the client gate");
    } else if (!feat("qualified/visuals.attachment_draw") || !AttachmentDraw::is_resolved() ||
               !gf::world::currentEntityId::is_resolved()) {
        report_cap("visuals.attachment_draw", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
                   "need the qualified dynamic model visibility decision and current entity");
    } else if (!kav::bind_draw_readers()) {
        report_cap("visuals.attachment_draw", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
                   "need client state, validated world reads and the attachment layout");
    } else {
        std::lock_guard lock(g_draw.mu);
        g_draw.bound = true;
        g_draw.faulted.store(false, std::memory_order_release);
    }
    // kiln.world turns world.ecs_read on in its own on_ready, after this one (services are made ready in file-name
    // order). Subscribed first and decided after, so a change cannot fall between the two.
    KilnHandle cap_sub = 0;
    if (g_caps && g_caps->subscribe && g_caps->subscribe(g_owner, &on_world_cap_changed, nullptr, &cap_sub) == KILN_OK)
        g_world_cap_sub.store(cap_sub);
    update_attachment_draw_cap();
    kcm::creatures_update();
    const KilnTypesApi* types = kiln::game_enum::types(g_api);
    kbm::body_masks_ready(g_caps, types);

    const bool have_common_syms =
        gf::world::currentEntityId::is_resolved() && gf::content::itemRegistryFind::is_resolved();

    uint32_t sig_slot = 0, sig_hide = 0, sig_blend = 0, sig_placed = 0;
    const bool have_eq_item_csts =
        cst("visuals/item.equip_slot", &sig_slot) &&
        cst("visuals/item.hide_mask", &sig_hide) &&
        cst("visuals/item.blend_shape_mask", &sig_blend);
    const bool have_glider_item_csts =
        cst("visuals/item.equip_slot", &sig_slot) &&
        cst("visuals/item.placed_entity", &sig_placed);

    uint32_t ref_slot = 0, ref_hide = 0, ref_blend = 0, ref_placed = 0;
    const bool have_ref_offsets = resolve_item_info_offsets(types, &ref_slot, &ref_hide, &ref_blend, &ref_placed);

    bool eq_item_offsets_ok = false;
    bool glider_item_offsets_ok = false;
    if (have_ref_offsets && have_eq_item_csts) {
        if (ref_slot == sig_slot && ref_hide == sig_hide && ref_blend == sig_blend) {
            g_layout.item_equip_slot_off = ref_slot;
            g_layout.item_hide_mask_off = ref_hide;
            g_layout.item_blend_shape_mask_off = ref_blend;
            eq_item_offsets_ok = true;
        } else {
            logf(KILN_LOG_ERROR,
                 "visuals: ItemInfo equipment reflection/sigdb mismatch (slot %u/%u hide %u/%u blend %u/%u)",
                 ref_slot, sig_slot, ref_hide, sig_hide, ref_blend, sig_blend);
        }
    }
    if (have_ref_offsets && have_glider_item_csts) {
        if (ref_slot == sig_slot && ref_placed == sig_placed) {
            g_layout.item_equip_slot_off = ref_slot;
            g_layout.item_placed_entity_off = ref_placed;
            glider_item_offsets_ok = true;
        } else {
            logf(KILN_LOG_ERROR,
                 "visuals: ItemInfo glider reflection/sigdb mismatch (slot %u/%u placed %u/%u)",
                 ref_slot, sig_slot, ref_placed, sig_placed);
        }
    }
    if (!have_ref_offsets || !have_eq_item_csts || !have_glider_item_csts) {
        logf(KILN_LOG_WARN, "visuals: ItemInfo layout incomplete (reflection=%d eq_sigdb=%d glider_sigdb=%d)",
             have_ref_offsets ? 1 : 0, have_eq_item_csts ? 1 : 0, have_glider_item_csts ? 1 : 0);
    }

    // Verify ResolvedVisualSlot's keen::ItemInstanceInfo prefix against kiln.types.
    bool slot_layout_ok = false;
    if (types) {
        uint64_t ii_item_off = 0;
        uint32_t ii_item_sz = 0;
        const uint32_t ii_sz = kiln::game_enum::type_size(types, "keen::ItemInstanceInfo");
        if (ii_sz == offsetof(kvis::GameVisualSlot, dye_palette_item_id) &&
            kiln::game_enum::field(types, "keen::ItemInstanceInfo", "itemId", &ii_item_off, &ii_item_sz) &&
            ii_item_off == offsetof(kvis::GameVisualSlot, item_id) && ii_item_sz == sizeof(uint32_t)) {
            slot_layout_ok = true;
        } else {
            logf(KILN_LOG_ERROR,
                 "visuals: keen::ItemInstanceInfo layout mismatch (size=%u itemId=%llu/%u)",
                 ii_sz, static_cast<unsigned long long>(ii_item_off), ii_item_sz);
        }
    }

    // Resolve VisualEquippedItems slot indices from kiln.types
    bool eq_enums_ok = false;
    uint32_t sig_slot_count = 0;
    if (types && cst("visuals/eq_params.item_registry", &g_layout.item_registry_param_off) &&
        cst("visuals/resolved_slot.count", &sig_slot_count)) {
        const int64_t v_head = kiln::game_enum::value(types, "keen::VisualEquippedItems", "Armour_Head");
        const int64_t v_upper = kiln::game_enum::value(types, "keen::VisualEquippedItems", "Armour_UpperBody");
        const int64_t v_arms = kiln::game_enum::value(types, "keen::VisualEquippedItems", "Armour_Arms");
        const int64_t v_lower = kiln::game_enum::value(types, "keen::VisualEquippedItems", "Armour_LowerBody");
        const int64_t v_feet = kiln::game_enum::value(types, "keen::VisualEquippedItems", "Armour_Feet");
        const int64_t v_shield = kiln::game_enum::value(types, "keen::VisualEquippedItems", "Shield");
        const int64_t v_main = kiln::game_enum::value(types, "keen::VisualEquippedItems", "MainHand");
        const int64_t v_cnt = kiln::game_enum::value(types, "keen::VisualEquippedItems", "Count");
        if (v_head >= 0 && v_upper >= 0 && v_arms >= 0 && v_lower >= 0 &&
            v_feet >= 0 && v_shield >= 0 && v_main >= 0 &&
            v_cnt > 0 && static_cast<uint32_t>(v_cnt) == sig_slot_count &&
            static_cast<uint32_t>(v_cnt) <= kvis::kMaxEngineVisualSlots) {
            g_layout.slot_count = static_cast<uint32_t>(v_cnt);
            g_layout.visual_slot_indices[KILN_VISUAL_HEAD] = static_cast<uint32_t>(v_head);
            g_layout.visual_slot_indices[KILN_VISUAL_UPPER_BODY] = static_cast<uint32_t>(v_upper);
            g_layout.visual_slot_indices[KILN_VISUAL_ARMS] = static_cast<uint32_t>(v_arms);
            g_layout.visual_slot_indices[KILN_VISUAL_LOWER_BODY] = static_cast<uint32_t>(v_lower);
            g_layout.visual_slot_indices[KILN_VISUAL_FEET] = static_cast<uint32_t>(v_feet);
            g_layout.visual_slot_indices[KILN_VISUAL_SHIELD] = static_cast<uint32_t>(v_shield);
            g_layout.visual_slot_indices[KILN_VISUAL_MAIN_HAND] = static_cast<uint32_t>(v_main);
            eq_enums_ok = true;
        }
    }

    // Resolve Glider enum value from kiln.types
    bool glider_enum_ok = false;
    if (types && cst("visuals/spawn.item_registry", &g_layout.spawn_item_registry_off)) {
        const int64_t glider_slot_val = kiln::game_enum::value(types, "keen::EquipmentSlotType", "Glider");
        if (glider_slot_val >= 0 && glider_slot_val <= 255) {
            g_layout.glider_equip_slot = static_cast<uint8_t>(glider_slot_val);
            glider_enum_ok = true;
        }
    }

    // Body (since 0.2.0-dev.33.17): the hair and beard VisualEquippedItems indices from kiln.types, checked against the
    // client's sigdb body/slot.hair and body/slot.beard where it has them (the server's sigdb does not).
    if (types && eq_enums_ok) {
        const int64_t v_hair = kiln::game_enum::value(types, "keen::VisualEquippedItems", "BodyPart_Hair");
        const int64_t v_beard = kiln::game_enum::value(types, "keen::VisualEquippedItems", "BodyPart_Beard");
        uint32_t sig_hair = 0, sig_beard = 0;
        const bool have_sig = cst("body/slot.hair", &sig_hair) && cst("body/slot.beard", &sig_beard);
        if (v_hair >= 0 && v_beard >= 0 && v_hair < static_cast<int64_t>(g_layout.slot_count) &&
            v_beard < static_cast<int64_t>(g_layout.slot_count) &&
            (!have_sig || (static_cast<int64_t>(sig_hair) == v_hair && static_cast<int64_t>(sig_beard) == v_beard))) {
            g_layout.body_slot_indices[0] = static_cast<uint32_t>(v_hair);
            g_layout.body_slot_indices[1] = static_cast<uint32_t>(v_beard);
            g_layout.body_items_valid = true;
        } else {
            logf(KILN_LOG_WARN, "visuals: VisualEquippedItems hair/beard mismatch (types %lld/%lld, sigdb %u/%u); hair and "
                 "beard overrides inactive", static_cast<long long>(v_hair), static_cast<long long>(v_beard), sig_hair,
                 sig_beard);
        }

        // Remaining 13 humanoid body slots (char-3-parts): VisualEquippedItems BodyPart_Head..BodyPart_Feet minus Hair/Beard,
        // checked against sigdb body/slot.body_last when present (client builds have it; dedicated server sigdb does not).
        static constexpr const char* kBodyPartEnumNames[kvis::kBodyPartSlotCount] = {
            "BodyPart_Head",      "BodyPart_EyeBrow",   "BodyPart_Neck",      "BodyPart_Collar",
            "BodyPart_Chest",     "BodyPart_Waist",     "BodyPart_Crotch",    "BodyPart_UpperArms",
            "BodyPart_LowerArms", "BodyPart_Hands",     "BodyPart_UpperLegs", "BodyPart_LowerLegs",
            "BodyPart_Feet",
        };
        uint32_t sig_body_last = 0;
        const bool have_body_last = cst("body/slot.body_last", &sig_body_last);
        uint32_t resolved_parts[kvis::kBodyPartSlotCount]{};
        bool parts_ok = true;
        for (uint32_t k = 0; k < kvis::kBodyPartSlotCount; ++k) {
            const int64_t val = kiln::game_enum::value(types, "keen::VisualEquippedItems", kBodyPartEnumNames[k]);
            if (val < 0 || val >= static_cast<int64_t>(g_layout.slot_count) ||
                (have_body_last && val > static_cast<int64_t>(sig_body_last))) {
                logf(KILN_LOG_WARN, "visuals: VisualEquippedItems::%s did not resolve (%lld, slot_count=%u, body_last=%u/%d); "
                     "body part overrides inactive", kBodyPartEnumNames[k], static_cast<long long>(val), g_layout.slot_count,
                     sig_body_last, have_body_last ? 1 : 0);
                parts_ok = false;
                break;
            }
            resolved_parts[k] = static_cast<uint32_t>(val);
        }
        if (parts_ok) {
            for (uint32_t k = 0; k < kvis::kBodyPartSlotCount; ++k) {
                g_layout.body_part_slot_indices[k] = resolved_parts[k];
            }
            g_layout.body_parts_valid = true;
        }
    }

    // Body colours and hair gradients (client): the render worker's two links and the frame offsets sigdb captured.
    const bool server_side =
        g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side && g_api->side() == KILN_SIDE_SERVER;
    bool        body_colors_ok = false, hair_colors_ok = false;
    uint32_t    body_reason = KILN_CAP_REASON_SYMBOL_MISSING, hair_reason = KILN_CAP_REASON_SYMBOL_MISSING;
    std::string body_why, hair_why;
    if (server_side) {
        body_reason = hair_reason = KILN_CAP_REASON_WRONG_SIDE;
        body_why = hair_why = "client drawing only (the server keeps and syncs the entries)";
    } else {
        uint32_t setup = 0, skin = 0, eyebrow = 0, eye = 0;
        if (kiln_caps_held(g_caps, ks("visuals.body_colors"))) {
            body_reason = KILN_CAP_REASON_POLICY;
            body_why = "held by the client gate";
        } else if (!feat("visuals.body_colors") || !body_worker::tap_bodyColors::is_resolved() ||
                   !gf::world::currentEntityId::is_resolved()) {
            body_why = "need sigdb feature visuals.body_colors (looks/BodyColorsTap) and world/CurrentEntityId";
        } else if (!cst("looks/worker.setup", &setup) || !cst("looks/worker.skin_local", &skin) ||
                   !cst("looks/worker.eyebrow_local", &eyebrow) || !cst("looks/worker.eye_local", &eye)) {
            body_why = "the render worker's frame offsets (looks/worker.*) are missing";
        } else {
            g_layout.worker_setup_off = setup;
            g_layout.worker_skin_local = skin;
            g_layout.worker_eyebrow_local = eyebrow;
            g_layout.worker_eye_local = eye;
            g_layout.body_colors_valid = true;
            body_colors_ok = true;
        }
        uint32_t slot_local = 0, gradients = 0, hair_slot = 0, beard_slot = 0;
        if (kiln_caps_held(g_caps, ks("visuals.hair_colors"))) {
            hair_reason = KILN_CAP_REASON_POLICY;
            hair_why = "held by the client gate";
        } else if (!feat("visuals.hair_colors") || !body_worker::tap_hairGradient::is_resolved() ||
                   !gf::visuals::gradientLookup::is_resolved() || !gf::world::currentEntityId::is_resolved()) {
            hair_why = "need sigdb feature visuals.hair_colors (looks/HairGradientTap, body/GradientLookup)";
        } else if (!cst("looks/worker.setup", &setup) || !cst("looks/worker.slot_local", &slot_local) ||
                   !cst("looks/worker.gradients", &gradients) || !cst("body/slot.hair", &hair_slot) ||
                   !cst("body/slot.beard", &beard_slot) || hair_slot > 0xff || beard_slot > 0xff) {
            hair_why = "the render worker's frame offsets (looks/worker.*, body/slot.*) are missing";
        } else {
            g_layout.worker_setup_off = setup;
            g_layout.worker_slot_local = slot_local;
            g_layout.worker_gradients_off = gradients;
            g_layout.worker_hair_slot = hair_slot;
            g_layout.worker_beard_slot = beard_slot;
            g_layout.hair_colors_valid = true;
            hair_colors_ok = true;
        }
    }

    // Colour copies (v2): set before the equipment hook goes in.
    const bool colors_layout_ok = resolve_color_layout(types, &g_layout);
    if (!colors_layout_ok) {
        logf(KILN_LOG_WARN, "visuals: ItemInfo.itemColorCombinationSetup reflection incomplete; custom colours inactive");
    }

    // visuals.colors_preview: preview.appearancePrefix's AFTER is subscribed together with the equipment subscriber (just
    // before it, so the stash the equipment AFTER leaves always has its consumer) and goes out with it when the equipment
    // subscription fails. Without the equipment subscriber nothing is stashed for it to use.
    bool        preview_installed = false;
    std::string preview_why;
    uint32_t    preview_reason = KILN_CAP_REASON_SYMBOL_MISSING;
    bool        preview_ready = false;  // the layout fits: subscribe with the equipment subscriber
    const bool  preview_wanted = feat("visuals.colors_preview") && !kiln_caps_held(g_caps, ks("visuals.colors_preview"));
    if (preview_wanted) {
        if (!colors_layout_ok) {
            preview_why = "keen::ItemInfo.itemColorCombinationSetup is missing from kiln.types";
        } else if (!gf::preview::appearancePrefix::is_resolved()) {
            preview_why = "preview/AppearancePrefix did not resolve";
        } else if (!resolve_preview_layout(&g_layout)) {
            preview_why = "the preview's appearance record does not match the item colour layout or the resolved slots";
        } else {
            preview_ready = true;
        }
    }

    bool eq_installed = false;
    bool glider_installed = false;
    std::string detail;

    // 1. visuals.equipment (lazily subscribed while g_store.active_count() > 0)
    if (feat("visuals.equipment") && !kiln_caps_held(g_caps, ks("visuals.equipment"))) {
        if (!have_common_syms || !eq_item_offsets_ok || !slot_layout_ok || !eq_enums_ok ||
            !gf::visuals::resolveEquipmentVisuals::is_resolved()) {
            report_cap("visuals.equipment", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                       "missing symbols or ItemInfo/ItemInstanceInfo/VisualEquippedItems reflection");
            detail += "eq:layout/sym missing; ";
        } else {
            g_layout.equipment_valid = true;
            eq_installed = true;
            logf(KILN_LOG_INFO, "visuals: ResolveEquipmentVisuals ready at 0x%llx (lazy subscribe)",
                 static_cast<unsigned long long>(gf::visuals::resolveEquipmentVisuals::address()));
            if (preview_ready) {
                g_layout.preview_valid = true;
                preview_installed = true;
                logf(KILN_LOG_INFO, "visuals: AppearancePrefix ready at 0x%llx (preview colours, lazy subscribe)",
                     static_cast<unsigned long long>(gf::preview::appearancePrefix::address()));
                // Body tints in previews (char-1b-body): the body records take the skin, eyebrow and eye colours the world
                // draws, so only with visuals.body_colors, and only where sigdb pins the body slot range (body/slot.body_last).
                uint32_t body_last = 0;
                if (body_colors_ok && cst("body/slot.body_last", &body_last) && body_last < g_layout.preview_record_count) {
                    g_layout.preview_body_count = body_last + 1;
                    logf(KILN_LOG_INFO, "visuals: previews show body tints (records 0..%u)", body_last);
                }
            }
        }
    } else {
        detail += "eq:feature off; ";
    }

    // 1b. Non-player server-side held visual entities (villagers / NPCs without Equipment + PlayerState).
    if (eq_installed) {
        const bool have_cmd_syms =
            gf::items::commandCreateEntity::is_resolved() && gf::items::cmdDestroyEntity::is_resolved();

        if (!g_world || !g_world->register_program || !g_world->program_slot || !g_world->read_other ||
            !g_world->command_buffer) {
            logf(KILN_LOG_WARN, "visuals: kiln.world unavailable; non-player held visual entities inactive");
        } else if (!have_cmd_syms) {
            logf(KILN_LOG_WARN,
                 "visuals: CommandCreateEntity/CmdDestroyEntity missing; non-player held visual entities inactive");
        } else if (!resolve_entity_visual_layout(types, g_world, &g_layout) ||
                   g_layout.item_equip_slot_off != ref_slot) {
            logf(KILN_LOG_WARN,
                 "visuals: non-player entity visual reflection incomplete; non-player held visual entities inactive");
        } else {
            const KilnStr singletons_read[] = {ks("g38_items::ItemRegistry")};
            const KilnStr other_read[] = {
                ks("Equipment"),
                ks("PlayerState"),
                ks("ServerAnimationGraphSlotComponent"),
                ks("DespawnLink"),
                ks("Hide"),
                ks("SlotSelection"),
                ks("Inventory"),
            };
            KilnProgramDesc desc{};
            desc.size = sizeof(desc);
            desc.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY;
            desc.name = ks("kiln_visuals_entities");
            desc.each = &visual_entities_program;
            desc.singletons_read = KilnNames{singletons_read, 1u, 0u};
            desc.other_read = KilnNames{other_read, static_cast<uint32_t>(sizeof(other_read) / sizeof(other_read[0])), 0u};

            g_layout.entity_visuals_valid = true;
            const KilnResult rc = g_world->register_program(g_owner, &desc, &g_entity_prog);
            if (rc == KILN_OK && g_entity_prog != 0) {
                logf(KILN_LOG_INFO,
                     "visuals: registered kiln_visuals_entities (hide=%d slot_sel=%d)",
                     g_layout.hide_valid ? 1 : 0, g_layout.slot_selection_valid ? 1 : 0);
            } else {
                g_layout.entity_visuals_valid = false;
                g_entity_prog = 0;
                logf(KILN_LOG_WARN,
                     "visuals: register_program(kiln_visuals_entities) failed (%d); non-player held visuals inactive",
                     static_cast<int>(rc));
            }
        }
    }

    // 2. visuals.glider (runs on dedicated server and hosted SP/co-op server sim; lazily subscribed while active_count > 0)
    if (feat("visuals.glider") && !kiln_caps_held(g_caps, ks("visuals.glider"))) {
        if (!have_common_syms || !glider_item_offsets_ok || !glider_enum_ok ||
            !gf::visuals::resolveSpawnEntity::tap_resolveMid::is_resolved()) {
            report_cap("visuals.glider", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                       "missing symbols or ItemInfo/EquipmentSlotType reflection");
            detail += "glider:layout/sym missing";
        } else {
            g_layout.glider_valid = true;
            glider_installed = true;
            logf(KILN_LOG_INFO, "visuals: ResolveSpawnEntityMid ready at 0x%llx (lazy subscribe)",
                 static_cast<unsigned long long>(gf::visuals::resolveSpawnEntity::tap_resolveMid::address()));
        }
    } else {
        detail += "glider:feature off";
    }

    // visuals.colors: colour overrides draw here (the equipment hook is in and the colour layout resolved). The store takes
    // colour entries either way (a server keeps and syncs them).
    if (eq_installed && colors_layout_ok) {
        report_cap("visuals.colors", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    } else if (!eq_installed) {
        report_cap("visuals.colors", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                   "the ResolveEquipmentVisuals hook is not active");
    } else {
        report_cap("visuals.colors", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
                   "keen::ItemInfo.itemColorCombinationSetup is missing from kiln.types");
        detail += "colors:reflection missing; ";
    }

    // visuals.colors_preview: the preview draws custom colours when both subscribers are in. Without the equipment
    // subscriber nothing is stashed for the preview's AFTER to use, so it was not kept.
    if (preview_ready && !eq_installed) {
        preview_why = "the ResolveEquipmentVisuals hook is not active";
        preview_reason = KILN_CAP_REASON_FAULTED;
    }
    if (preview_installed) {
        report_cap("visuals.colors_preview", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    } else if (preview_wanted) {
        report_cap("visuals.colors_preview", KILN_CAP_UNAVAILABLE, preview_reason, preview_why.c_str());
        detail += "colors_preview:off; ";
    }

    // visuals.body: hair and beard items (and hiding them) go through the equipment hook, on both sides like armour.
    if (eq_installed && g_layout.body_items_valid) {
        report_cap("visuals.body", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    } else if (!eq_installed) {
        report_cap("visuals.body", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                   "the ResolveEquipmentVisuals hook is not active");
    } else {
        report_cap("visuals.body", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
                   "keen::VisualEquippedItems BodyPart_Hair/BodyPart_Beard did not resolve");
    }
    // visuals.body_parts: the remaining 13 humanoid body slots (Head, EyeBrow, Neck..Feet) ride the equipment hook too.
    if (eq_installed && g_layout.body_parts_valid) {
        report_cap("visuals.body_parts", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    } else if (!eq_installed) {
        report_cap("visuals.body_parts", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                   "the ResolveEquipmentVisuals hook is not active");
    } else {
        report_cap("visuals.body_parts", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
                   "keen::VisualEquippedItems BodyPart_* indices did not resolve");
    }
    // visuals.body_colors / visuals.hair_colors: the worker's links, armed while an entity has such an entry.
    if (body_colors_ok) {
        report_cap("visuals.body_colors", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
        logf(KILN_LOG_INFO, "visuals: BodyColorsTap ready at 0x%llx (lazy link)",
             static_cast<unsigned long long>(body_worker::tap_bodyColors::address()));
    } else {
        report_cap("visuals.body_colors", KILN_CAP_UNAVAILABLE, body_reason, body_why.c_str());
    }
    if (hair_colors_ok) {
        report_cap("visuals.hair_colors", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
        logf(KILN_LOG_INFO, "visuals: HairGradientTap ready at 0x%llx (lazy link)",
             static_cast<unsigned long long>(body_worker::tap_hairGradient::address()));
    } else {
        report_cap("visuals.hair_colors", KILN_CAP_UNAVAILABLE, hair_reason, hair_why.c_str());
    }

    if (eq_installed && glider_installed) {
        detail = colors_layout_ok ? "equipment (with colours) and glider hooks active"
                                  : "equipment and glider hooks active; colors:reflection missing";
    } else if (eq_installed) {
        detail = "equipment hook active; " + detail;
    } else if (glider_installed) {
        detail += "; glider hook active";
    }
    if (body_colors_ok || hair_colors_ok) {
        detail += body_colors_ok && hair_colors_ok ? "; body and hair colour links ready"
                  : body_colors_ok               ? "; body colour link ready"
                                                 : "; hair colour link ready";
    }
    g_store.set_hook_status(eq_installed, glider_installed, detail.c_str());
    {
        std::lock_guard lk(g_subs.mu);
        g_subs.can_eq = eq_installed;
        g_subs.can_preview = preview_installed;
        g_subs.can_glider = glider_installed;
        g_subs.colors_layout_ok = colors_layout_ok;
        g_subs.can_body_colors = body_colors_ok;
        g_subs.can_hair_colors = hair_colors_ok;
        g_subs.ready = true;
    }
    kpp::parts_ready(g_api, g_owner, g_caps, {&figure_slot, &figure_worn, &figure_hides, &figure_item},
                     g_layout.body_items_valid && g_layout.body_parts_valid && eq_item_offsets_ok
                         ? nullptr
                         : "the character's body slots or an item's masks are not in the game's reflection as Kiln knows them");
    sync_visual_hooks();
}

} // namespace

extern "C" KILN_EXPORT const char* KILN_CALL kiln_service_manifest(void) {
    return "{\"format\":1,\"sides\":[\"server\",\"client\"],\"services\":[\"" KILN_VISUALS_SERVICE "\",\"" KILN_MODEL_REF_SERVICE "\",\"" KILN_BODY_PHYSICS_SERVICE "\",\"" KILN_CREATURE_MODEL_SERVICE "\",\"" KILN_OWN_BONES_SERVICE "\",\"" KILN_BONE_LAYER_SERVICE "\"]}";
}

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (!api || !info || api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) {
        return KILN_ERR_UNAVAILABLE;
    }
    g_api = api;
    g_owner = owner;
    kav::attachments_init(api, owner);
    kcm::creatures_init(api, owner, &mem_current_entity_id);
    kbs::body_init(api, owner);
    kba::attach_init(api, owner);
    kbm::body_masks_init(api, owner);
    kbp::physics_init(api, owner);
    kop::init(api, owner);
    klw::wind_init(api, owner);
    kbl::layer_init(api, owner);
    kpl::places_init(api, owner);
    kbr::regions_init(api, owner);
    kfl::lines_init(api, owner);
    g_store.set_placed_masks(&kpl::places_masks, nullptr, &kpl::places_added);
    gf::bind_from(api);
    info->id = ks(KILN_VISUALS_SERVICE);
    info->version = ks("2");
    info->on_ready = &on_ready;
    if (info->size >= offsetof(KilnPluginInfo, on_unload) + sizeof(info->on_unload)) {
        info->on_unload = &on_unload;
    }

    if (!kiln::retire::attach(api, owner, &owner_retiring)) {
        logf(KILN_LOG_WARN, "visuals: kiln.hooks owner-retire listener unavailable; explicit clear_owner still works");
    }

    const KilnResult rc = api->register_service(owner, KilnStr{KILN_VISUALS_SERVICE, sizeof(KILN_VISUALS_SERVICE) - 1}, &kVisualsTable);
    if (rc != KILN_OK) return rc;
    // kiln.internal.model_ref (33.x, api-geometry): the typed model resolver lives next to kiln.visuals; its absence
    // leaves the visual overrides above working.
    if (kmr::model_ref_register(api, owner) != KILN_OK)
        logf(KILN_LOG_WARN, "visuals: kiln.internal.model_ref could not be registered; model references resolve nowhere");
    if (kbp::physics_register(api, owner) != KILN_OK)
        logf(KILN_LOG_WARN, "visuals: kiln.internal.body_physics could not be registered; body colliders, step height and camera stay vanilla");
    if (kcm::creatures_register(api, owner) != KILN_OK)
        logf(KILN_LOG_WARN, "visuals: kiln.internal.creature_model could not be registered; an unchanged creature is logged without the reason");
    if (kop::pose_register(api, owner) != KILN_OK)
        logf(KILN_LOG_WARN, "visuals: kiln.internal.own_bones could not be registered; mods' own bones don't move");
    if (kbl::layer_register(api, owner) != KILN_OK)
        logf(KILN_LOG_WARN, "visuals: kiln.internal.bone_layer could not be registered; characters' bones stay the game's");
    return KILN_OK;
}
