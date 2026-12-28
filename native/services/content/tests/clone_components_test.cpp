// SPDX-License-Identifier: MIT
// End-to-end host test over the real gamedata_clones.cpp, gamedata_bootstruct.cpp, gamedata_walk.cpp and gamedata_packs.cpp:
//  1. Clone-side copyComponents in templates.add (reusing boot_copy_components before growArrays and fields; donor lookup by
//     name, GUID, 0x id and item:<name> with waiting; deep copy of lists/strings/refs; replacing an existing component;
//     store_originals isolation from donor runtime overrides; kCloneRoom invariant; refusals; export preservation).
//  2. ObjectReference<keen::LogicEntityTypeDefinition> on clones (addComponents + fields: LogicSystemResource.entityTypes
//     validation, sibling typeId.id auto-sync to FNV-1a(GUID), content-sync follow flag, "none" clearing both, reset
//     dropping both, an unlisted GUID written).
//  3. Authoring empty struct, scalar and variant lists in growArrays (full ColliderResourceComponent authored from scratch
//     on an addComponents clone in ordered growArrays; qualified and short derived type names; existing non-empty integer
//     growArrays still copies the last element; non-empty variant list with explicit {"count", "type"} preserves existing
//     elements and appends zeroed typed elements; count==0 with non-zero rel; refusals for empty variant without type,
//     unrelated type, unknown type, type on non-variant list, non-zero-init-safe struct, bad counts/keys).
//  4. Clones whose resource another mod overrides, over several worlds of one process: the game's registries, the registry entry and the
//     definition's fields on the same bytes; a placeholder's rebuild only in Kiln's own block, with its spare room left alone.
//  5. "addEvents" on a sequence clone: events copied whole (strings too) from the base and from another sequence, in time order, with
//     their own "fields"; the clone's "fields" paths still count the base's events; every copy of an event with an "eventGuid" has its own;
//     "extend" grows the length; what is refused and what each refusal says.
#include <windows.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "../../assets/kiln_assets_internal.h"
#include "../gamedata.h"
#include "services/kiln_capacity_util.hpp"
#include "services/kiln_hit_shapes_internal.h"
#include "services/kiln_spawn.h"
#undef __try
#define __try if (true)
#define __except(x) else if (false)
inline long long _InterlockedOr64(volatile long long* p, long long v) {
    auto old = *p;
    *p = old | v;
    return old;
}
inline long long _InterlockedExchange64(volatile long long* p, long long v) {
    auto old = *p;
    *p = v;
    return old;
}
#include "../gamedata_clones.cpp"

// ============================================================================================= fake game & store ==
namespace fake {
using namespace kc::gd;

uintptr_t world_ptr = 0;
struct TemplateStorage {
    uint64_t count = 10;
    uint64_t cap = 1000;
} tstorage;
uintptr_t tstorage_ptr = reinterpret_cast<uintptr_t>(&tstorage);

uintptr_t last_near_room_addr = 0;
size_t last_near_room_size = 0;

struct AssetKeyCmp {
    bool operator()(const std::pair<std::array<uint8_t, 16>, uint32_t>& a,
                    const std::pair<std::array<uint8_t, 16>, uint32_t>& b) const {
        if (a.second != b.second) return a.second < b.second;
        return a.first < b.first;
    }
};
std::map<std::pair<std::array<uint8_t, 16>, uint32_t>, std::vector<uint8_t>, AssetKeyCmp> game_res;
std::map<std::pair<std::array<uint8_t, 16>, uint32_t>, std::unique_ptr<std::vector<uint8_t>>, AssetKeyCmp> served_res;
// Another mod's overrides: kiln.assets serves one in place of the resource made for its key, once that one is there.
std::map<std::pair<std::array<uint8_t, 16>, uint32_t>, std::vector<uint8_t>, AssetKeyCmp> override_res;

// Simple in-memory store that writes effective bytes to live memory and preserves originals.
std::map<uintptr_t, kc::Slot> slots;

std::map<KilnOwner, std::string> owner_labels = {
    {1, "kiln"},
    {2, "gamedata definitions"},
    {10, "pack mod_a"},
    {11, "mod mod_a"},
    {30, "kiln.gamedata placeholders"},
};

// The world's template infos, GUID -> data. RegisterTemplateInfo with force 0 leaves a GUID it has as it is (docs/re/gamedata.md).
std::map<std::array<uint8_t, 16>, uintptr_t> infos;
uintptr_t __fastcall fake_register(uintptr_t, const void* data, const uint8_t* guid, uint8_t) {
    std::array<uint8_t, 16> g{};
    std::memcpy(g.data(), guid, 16);
    const auto [it, added] = infos.emplace(g, reinterpret_cast<uintptr_t>(data));
    if (added) ++tstorage.count;
    return it->second;
}

// One of the game's id maps (the perk or the sequence registry's): id -> resource data, 64 slots.
struct GameMap {
    alignas(8) uint8_t header[128] = {};
    uint64_t bits = 0, values[64] = {};
    uint32_t keys[64] = {};
    GameMap() {
        auto set = [&](int64_t off, auto value) { std::memcpy(header + off, &value, sizeof value); };
        set(kc::E.hm_cap, uint64_t{64}), set(kc::E.hm_bits, reinterpret_cast<uintptr_t>(&bits));
        set(kc::E.hm_keys, reinterpret_cast<uintptr_t>(keys)), set(kc::E.hm_values, reinterpret_cast<uintptr_t>(values));
    }
    GameMap(const GameMap&) = delete;
    GameMap& operator=(const GameMap&) = delete;
    uintptr_t at() { return reinterpret_cast<uintptr_t>(header); }
    uintptr_t find(uint32_t key) const {
        for (uint64_t i = key & 63, n = 0; n < 64 && ((bits >> i) & 1); ++n, i = (i + 1) & 63)
            if (keys[i] == key) return static_cast<uintptr_t>(values[i]);
        return 0;
    }
};
std::unique_ptr<GameMap> perk_map, sequence_map;  // this world's

KilnResult KILN_CALL assets_put(KilnOwner, const KilnAssetKey* key, const void* data, size_t size, uint32_t) {
    if (!key || !data || !size) return KILN_ERR_INVALID_ARGUMENT;
    std::array<uint8_t, 16> g{};
    std::memcpy(g.data(), key->guid, 16);
    auto buf = std::make_unique<std::vector<uint8_t>>(size);
    std::memcpy(buf->data(), data, size);
    served_res[{g, key->type}] = std::move(buf);
    return KILN_OK;
}

KilnResult KILN_CALL assets_data(const KilnAssetKey* key, const void** data, size_t* size) {
    if (!key) return KILN_ERR_INVALID_ARGUMENT;
    std::array<uint8_t, 16> g{};
    std::memcpy(g.data(), key->guid, 16);
    auto it = served_res.find({g, key->type});
    if (it == served_res.end()) return KILN_ERR_NOT_FOUND;
    const auto over = override_res.find({g, key->type});
    std::vector<uint8_t>& bytes = over == override_res.end() ? *it->second : over->second;
    if (data) *data = bytes.data();
    if (size) *size = bytes.size();
    return KILN_OK;
}

KilnAssetsApi assets = [] {
    KilnAssetsApi a{};
    a.header.size = sizeof a;
    a.resource_put = &assets_put;
    a.resource_data = &assets_data;
    return a;
}();

uintptr_t KILN_CALL api_world(uint32_t kind) { return kind == KILN_WORLD_SERVER ? world_ptr : 0; }
bool KILN_CALL api_on_world_thread(uint32_t) { return true; }
uint32_t KILN_CALL api_side() { return KILN_SIDE_SERVER; }
const void* KILN_CALL api_service(KilnStr name, uint32_t) {
    if (std::string_view(name.ptr, name.len) != KILN_ASSETS_INTERNAL_SERVICE) return nullptr;
    static const KilnAssetsInternalApi api = [] {
        KilnAssetsInternalApi a{};
        a.header = {sizeof a, KILN_ASSETS_INTERNAL_VERSION};
        a.serves = [](KilnOwner, const KilnAssetKey* key) -> uint32_t {
            std::array<uint8_t, 16> g{};
            std::memcpy(g.data(), key->guid, 16);
            return !override_res.contains({g, key->type}) && served_res.contains({g, key->type});
        };
        return a;
    }();
    return &api;
}

// ---- reflected type graph ---------------------------------------------------------------------------------------
uintptr_t rec(const TType& t) { return reinterpret_cast<uintptr_t>(&t); }
std::vector<const TType*> all_types;

TType t_u8, t_u32, t_f32, t_bool, t_guid, t_blob_str, t_hash32, t_vec3, t_quat;
TType t_u8_arr, t_u32_arr;
TType t_comp_base, t_comp_var, t_comp_arr, t_template;
TType t_current_transform, t_actor;
TType t_template_ref;
TType t_destructible;
TType t_logic_type_def, t_logic_type_ref, t_logic_type_ref_td, t_logic_type_id, t_logic_type_id_wrap, t_logic_entry, t_logic_entry_arr, t_logic_sys, t_logic_comp;
TType t_logic_no_id_comp, t_logic_float_id_comp, t_logic_td_comp;
TType t_box_shape, t_collider_data, t_box_collider, t_sphere_collider, t_unrelated;
TType t_collider_mask, t_collider_flag_wrap;
TType t_collider_var, t_collider_arr_raw, t_collider_arr_td;
TType t_jolt_setup, t_jolt_arr, t_collider_res_data, t_collider_res_arr, t_collider_comp;
TType t_unsafe_kind, t_unsafe_struct, t_unsafe_arr, t_tag_list_comp;
TType t_perk, t_sub_sequence, t_sub_sequence_arr, t_sequence;
TType t_time, t_event, t_event_var, t_event_arr, t_hit_event, t_sfx_event;
TType t_scale_comp, t_vfx_offset, t_vfx_comp;

void reg_type(TType& t) { all_types.push_back(&t); }

void init_types() {
    all_types.clear();
    t_u8.name = "keen::uint8", t_u8.brief = "uint8", t_u8.kind = K_U8, t_u8.size = 1, t_u8.hash = kc::fnv1a(t_u8.name);
    t_u32.name = "keen::uint32", t_u32.brief = "uint32", t_u32.kind = K_U32, t_u32.size = 4, t_u32.hash = kc::fnv1a(t_u32.name);
    t_f32.name = "keen::float", t_f32.brief = "float", t_f32.kind = K_F32, t_f32.size = 4, t_f32.hash = kc::fnv1a(t_f32.name);
    t_bool.name = "keen::bool", t_bool.brief = "bool", t_bool.kind = K_BOOL, t_bool.size = 1, t_bool.hash = kc::fnv1a(t_bool.name);
    t_guid.name = "keen::Guid", t_guid.brief = "Guid", t_guid.kind = K_GUID, t_guid.size = 16, t_guid.hash = kc::fnv1a(t_guid.name);
    t_blob_str.name = "keen::BlobString", t_blob_str.brief = "BlobString", t_blob_str.kind = K_BLOBSTRING, t_blob_str.size = 8, t_blob_str.hash = kc::fnv1a(t_blob_str.name);
    t_hash32.name = "keen::HashKey32", t_hash32.brief = "HashKey32", t_hash32.kind = K_STRUCT, t_hash32.size = 4, t_hash32.hash = kc::fnv1a(t_hash32.name);
    t_hash32.fields = {{"value", rec(t_u32), 0}};
    t_vec3.name = "keen::Vector3", t_vec3.brief = "Vector3", t_vec3.kind = K_STRUCT, t_vec3.size = 12, t_vec3.hash = kc::fnv1a(t_vec3.name);
    t_vec3.fields = {{"x", rec(t_f32), 0}, {"y", rec(t_f32), 4}, {"z", rec(t_f32), 8}};
    t_quat.name = "keen::Quaternion", t_quat.brief = "Quaternion", t_quat.kind = K_STRUCT, t_quat.size = 16, t_quat.hash = kc::fnv1a(t_quat.name);
    t_quat.fields = {{"x", rec(t_f32), 0}, {"y", rec(t_f32), 4}, {"z", rec(t_f32), 8}, {"w", rec(t_f32), 12}};

    t_u8_arr.name = "keen::BlobArray<keen::uint8>", t_u8_arr.brief = "BlobArray<uint8>", t_u8_arr.kind = K_BLOBARRAY, t_u8_arr.size = 8, t_u8_arr.inner_rec = rec(t_u8);
    t_u32_arr.name = "keen::BlobArray<keen::uint32>", t_u32_arr.brief = "BlobArray<uint32>", t_u32_arr.kind = K_BLOBARRAY, t_u32_arr.size = 8, t_u32_arr.inner_rec = rec(t_u32);

    t_comp_base.name = "keen::ecs::Component", t_comp_base.brief = "Component", t_comp_base.kind = K_STRUCT, t_comp_base.size = 0, t_comp_base.hash = kc::fnv1a(t_comp_base.name);
    t_comp_var.name = "keen::BlobVariant<keen::ecs::Component>", t_comp_var.brief = "BlobVariant<Component>", t_comp_var.kind = K_BLOBVAR, t_comp_var.size = 12, t_comp_var.inner_rec = rec(t_comp_base);
    t_comp_arr.name = "keen::BlobArray<keen::BlobVariant<keen::ecs::Component>>", t_comp_arr.brief = "BlobArray", t_comp_arr.kind = K_BLOBARRAY, t_comp_arr.size = 8, t_comp_arr.inner_rec = rec(t_comp_var);

    t_template.name = "keen::ecs::TemplateResource", t_template.brief = "TemplateResource", t_template.kind = K_STRUCT, t_template.size = 24, t_template.hash = kc::fnv1a(t_template.name);
    t_template.fields = {{"name", rec(t_blob_str), 0}, {"components", rec(t_comp_arr), 8}};
    t_template_ref.name = "keen::ObjectReference<keen::ecs::Template>", t_template_ref.brief = "TemplateRef", t_template_ref.kind = K_REF, t_template_ref.size = 16, t_template_ref.inner_rec = rec(t_template);

    t_current_transform.name = "keen::ecs::CurrentTransform", t_current_transform.brief = "CurrentTransform", t_current_transform.kind = K_STRUCT, t_current_transform.size = 16,
    t_current_transform.hash = kc::fnv1a(t_current_transform.name), t_current_transform.inner_rec = rec(t_comp_base);
    t_current_transform.fields = {{"pos", rec(t_vec3), 0}};

    t_actor.name = "keen::ecs::Actor", t_actor.brief = "Actor", t_actor.kind = K_STRUCT, t_actor.size = 8,
    t_actor.hash = kc::fnv1a(t_actor.name), t_actor.inner_rec = rec(t_comp_base);
    t_actor.fields = {{"flags", rec(t_u32), 0}};

    t_destructible.name = "keen::ecs::Destructible", t_destructible.brief = "Destructible", t_destructible.kind = K_STRUCT, t_destructible.size = 40,
    t_destructible.hash = kc::fnv1a(t_destructible.name), t_destructible.inner_rec = rec(t_comp_base);
    t_destructible.fields = {
        {"maxHealth", rec(t_u32), 0},
        {"tag", rec(t_blob_str), 4},
        {"stages", rec(t_u32_arr), 12},
        {"debrisRef", rec(t_template_ref), 20},
    };

    t_logic_type_def.name = "keen::LogicEntityTypeDefinition", t_logic_type_def.brief = "LogicEntityTypeDefinition", t_logic_type_def.kind = K_STRUCT, t_logic_type_def.size = 16;
    t_logic_type_ref.name = "keen::ObjectReference<keen::LogicEntityTypeDefinition>", t_logic_type_ref.brief = "ObjectReference<LogicEntityTypeDefinition>", t_logic_type_ref.kind = K_REF,
    t_logic_type_ref.size = 16, t_logic_type_ref.inner_rec = rec(t_logic_type_def);
    t_logic_type_ref_td.name = "keen::LogicEntityTypeReference", t_logic_type_ref_td.brief = "LogicEntityTypeReference", t_logic_type_ref_td.kind = K_TYPEDEF,
    t_logic_type_ref_td.size = 16, t_logic_type_ref_td.inner_rec = rec(t_logic_type_ref);
    t_logic_type_id.name = "keen::LogicEntityTypeId", t_logic_type_id.brief = "LogicEntityTypeId", t_logic_type_id.kind = K_STRUCT, t_logic_type_id.size = 4;
    t_logic_type_id.fields = {{"id", rec(t_hash32), 0}};
    t_logic_type_id_wrap.name = "keen::LogicEntityTypeWrap", t_logic_type_id_wrap.brief = "LogicEntityTypeWrap", t_logic_type_id_wrap.kind = K_STRUCT, t_logic_type_id_wrap.size = 4;
    t_logic_type_id_wrap.fields = {{"wrapped", rec(t_logic_type_id), 0}};
    t_logic_entry.name = "keen::LogicEntityTypeResource", t_logic_entry.brief = "LogicEntityTypeResource", t_logic_entry.kind = K_STRUCT, t_logic_entry.size = 20;
    t_logic_entry.fields = {{"typeId", rec(t_logic_type_id), 0}};
    t_logic_entry_arr.name = "keen::BlobArray<keen::LogicEntityTypeResource>", t_logic_entry_arr.kind = K_BLOBARRAY, t_logic_entry_arr.size = 8, t_logic_entry_arr.inner_rec = rec(t_logic_entry);
    t_logic_sys.name = "keen::LogicSystemResource", t_logic_sys.brief = "LogicSystemResource", t_logic_sys.kind = K_STRUCT, t_logic_sys.size = 96, t_logic_sys.hash = kc::fnv1a(t_logic_sys.name);
    t_logic_sys.fields = {{"entityTypes", rec(t_logic_entry_arr), 0}};
    t_logic_comp.name = "keen::ecs::LogicGraphNodeComponent", t_logic_comp.brief = "LogicGraphNodeComponent", t_logic_comp.kind = K_STRUCT, t_logic_comp.size = 20,
    t_logic_comp.hash = kc::fnv1a(t_logic_comp.name), t_logic_comp.inner_rec = rec(t_comp_base);
    t_logic_comp.fields = {{"type", rec(t_logic_type_ref), 0}, {"typeId", rec(t_logic_type_id), 16}};
    t_logic_no_id_comp.name = "keen::ecs::LogicNoIdComponent", t_logic_no_id_comp.brief = "LogicNoIdComponent", t_logic_no_id_comp.kind = K_STRUCT, t_logic_no_id_comp.size = 16,
    t_logic_no_id_comp.hash = kc::fnv1a(t_logic_no_id_comp.name), t_logic_no_id_comp.inner_rec = rec(t_comp_base);
    t_logic_no_id_comp.fields = {{"type", rec(t_logic_type_ref), 0}};
    t_logic_float_id_comp.name = "keen::ecs::LogicFloatIdComponent", t_logic_float_id_comp.brief = "LogicFloatIdComponent", t_logic_float_id_comp.kind = K_STRUCT, t_logic_float_id_comp.size = 20,
    t_logic_float_id_comp.hash = kc::fnv1a(t_logic_float_id_comp.name), t_logic_float_id_comp.inner_rec = rec(t_comp_base);
    t_logic_float_id_comp.fields = {{"type", rec(t_logic_type_ref), 0}, {"typeId", rec(t_f32), 16}};
    t_logic_td_comp.name = "keen::ecs::LogicTypedefComponent", t_logic_td_comp.brief = "LogicTypedefComponent", t_logic_td_comp.kind = K_STRUCT, t_logic_td_comp.size = 20,
    t_logic_td_comp.hash = kc::fnv1a(t_logic_td_comp.name), t_logic_td_comp.inner_rec = rec(t_comp_base);
    t_logic_td_comp.fields = {{"type", rec(t_logic_type_ref_td), 0}, {"typeId", rec(t_logic_type_id_wrap), 16}};

    auto e_collider_mask = std::make_shared<kc::EnumInfo>();
    e_collider_mask->type = "keen::ecs::ColliderFlags";
    e_collider_mask->values = {{"Combat", 0}, {"Interaction", 1}, {"Steering", 2}};
    t_collider_mask.name = "keen::Bitmask32<keen::ecs::ColliderFlags>", t_collider_mask.brief = "ColliderFlags",
    t_collider_mask.kind = K_BM8 + 2, t_collider_mask.size = 4, t_collider_mask.en = e_collider_mask;
    t_collider_flag_wrap.name = "keen::ecs::ColliderFlagPair", t_collider_flag_wrap.brief = "ColliderFlagPair",
    t_collider_flag_wrap.kind = K_STRUCT, t_collider_flag_wrap.size = 4, t_collider_flag_wrap.hash = kc::fnv1a(t_collider_flag_wrap.name);
    t_collider_flag_wrap.fields = {{"isA", rec(t_collider_mask), 0}};

    t_box_shape.name = "keen::BoxShape", t_box_shape.brief = "BoxShape", t_box_shape.kind = K_STRUCT, t_box_shape.size = 12, t_box_shape.hash = kc::fnv1a(t_box_shape.name);
    t_box_shape.fields = {{"halfSize", rec(t_vec3), 0}};
    t_collider_data.name = "keen::ecs::ColliderData", t_collider_data.brief = "ColliderData", t_collider_data.kind = K_STRUCT, t_collider_data.size = 28, t_collider_data.hash = kc::fnv1a(t_collider_data.name);
    t_collider_data.fields = {{"offset", rec(t_vec3), 0}, {"orientation", rec(t_quat), 12}};
    t_box_collider.name = "keen::ecs::BoxColliderData", t_box_collider.brief = "BoxColliderData", t_box_collider.kind = K_STRUCT, t_box_collider.size = 48,
    t_box_collider.hash = kc::fnv1a(t_box_collider.name), t_box_collider.inner_rec = rec(t_collider_data);
    t_box_collider.fields = {{"offset", rec(t_vec3), 0}, {"orientation", rec(t_quat), 12}, {"shape", rec(t_box_shape), 28}, {"flags", rec(t_collider_flag_wrap), 40}, {"enabled", rec(t_bool), 44}};
    t_sphere_collider.name = "keen::ecs::SphereColliderData", t_sphere_collider.brief = "SphereColliderData", t_sphere_collider.kind = K_STRUCT, t_sphere_collider.size = 40,
    t_sphere_collider.hash = kc::fnv1a(t_sphere_collider.name), t_sphere_collider.inner_rec = rec(t_collider_data);
    t_sphere_collider.fields = {{"offset", rec(t_vec3), 0}, {"orientation", rec(t_quat), 12}, {"radius", rec(t_f32), 28}, {"flags", rec(t_collider_flag_wrap), 32}, {"enabled", rec(t_bool), 36}};
    t_unrelated.name = "keen::ecs::UnrelatedStruct", t_unrelated.brief = "UnrelatedStruct", t_unrelated.kind = K_STRUCT, t_unrelated.size = 8, t_unrelated.hash = kc::fnv1a(t_unrelated.name);
    t_unrelated.fields = {{"x", rec(t_u32), 0}};

    t_collider_var.name = "keen::BlobVariant<keen::ecs::ColliderData>", t_collider_var.brief = "BlobVariant<ColliderData>", t_collider_var.kind = K_BLOBVAR, t_collider_var.size = 12,
    t_collider_var.inner_rec = rec(t_collider_data);
    t_collider_arr_raw.name = "keen::BlobArray<keen::BlobVariant<keen::ecs::ColliderData>>", t_collider_arr_raw.brief = "BlobArray<BlobVariant<ColliderData>>",
    t_collider_arr_raw.kind = K_BLOBARRAY, t_collider_arr_raw.size = 8, t_collider_arr_raw.inner_rec = rec(t_collider_var);
    t_collider_arr_td.name = "keen::ecs::ColliderDataArray", t_collider_arr_td.brief = "ColliderDataArray", t_collider_arr_td.kind = K_TYPEDEF, t_collider_arr_td.size = 8,
    t_collider_arr_td.inner_rec = rec(t_collider_arr_raw);

    t_jolt_setup.name = "keen::ecs::JoltObjectSetup", t_jolt_setup.brief = "JoltObjectSetup", t_jolt_setup.kind = K_STRUCT, t_jolt_setup.size = 16, t_jolt_setup.hash = kc::fnv1a(t_jolt_setup.name);
    t_jolt_setup.fields = {{"shapeIndexList", rec(t_u8_arr), 0}, {"hash", rec(t_u32), 8}, {"flags", rec(t_collider_flag_wrap), 12}};
    t_jolt_arr.name = "keen::BlobArray<keen::ecs::JoltObjectSetup>", t_jolt_arr.brief = "BlobArray<JoltObjectSetup>", t_jolt_arr.kind = K_BLOBARRAY, t_jolt_arr.size = 8,
    t_jolt_arr.inner_rec = rec(t_jolt_setup);

    t_collider_res_data.name = "keen::ecs::ColliderResourceData", t_collider_res_data.brief = "ColliderResourceData", t_collider_res_data.kind = K_STRUCT, t_collider_res_data.size = 24,
    t_collider_res_data.hash = kc::fnv1a(t_collider_res_data.name);
    t_collider_res_data.fields = {{"dataArray", rec(t_collider_arr_td), 0}, {"joltObjects", rec(t_jolt_arr), 8}, {"flags", rec(t_u32), 16}, {"combinedFlags", rec(t_collider_flag_wrap), 20}};
    t_collider_res_arr.name = "keen::BlobArray<keen::ecs::ColliderResourceData>", t_collider_res_arr.brief = "BlobArray<ColliderResourceData>",
    t_collider_res_arr.kind = K_BLOBARRAY, t_collider_res_arr.size = 8, t_collider_res_arr.inner_rec = rec(t_collider_res_data);

    t_collider_comp.name = "keen::ecs::ColliderResourceComponent", t_collider_comp.brief = "ColliderResourceComponent", t_collider_comp.kind = K_STRUCT, t_collider_comp.size = 8,
    t_collider_comp.hash = kc::fnv1a(t_collider_comp.name), t_collider_comp.inner_rec = rec(t_comp_base);
    t_collider_comp.fields = {{"colliders", rec(t_collider_res_arr), 0}};

    t_unsafe_kind.name = "keen::DsDynamicArray", t_unsafe_kind.brief = "DsDynamicArray", t_unsafe_kind.kind = 0x16, t_unsafe_kind.size = 16;
    t_unsafe_struct.name = "keen::ecs::UnsafeDsStruct", t_unsafe_struct.brief = "UnsafeDsStruct", t_unsafe_struct.kind = K_STRUCT, t_unsafe_struct.size = 16,
    t_unsafe_struct.hash = kc::fnv1a(t_unsafe_struct.name);
    t_unsafe_struct.fields = {{"dyn", rec(t_unsafe_kind), 0}};
    t_unsafe_arr.name = "keen::BlobArray<keen::ecs::UnsafeDsStruct>", t_unsafe_arr.kind = K_BLOBARRAY, t_unsafe_arr.size = 8, t_unsafe_arr.inner_rec = rec(t_unsafe_struct);
    t_tag_list_comp.name = "keen::ecs::TagListComponent", t_tag_list_comp.brief = "TagListComponent", t_tag_list_comp.kind = K_STRUCT, t_tag_list_comp.size = 16,
    t_tag_list_comp.hash = kc::fnv1a(t_tag_list_comp.name), t_tag_list_comp.inner_rec = rec(t_comp_base);
    t_tag_list_comp.fields = {{"ids", rec(t_u32_arr), 0}, {"unsafeItems", rec(t_unsafe_arr), 8}};

    t_scale_comp.name = "keen::ecs::ScaleComponent", t_scale_comp.brief = "ScaleComponent", t_scale_comp.kind = K_STRUCT, t_scale_comp.size = 4,
    t_scale_comp.hash = kc::fnv1a(t_scale_comp.name), t_scale_comp.inner_rec = rec(t_comp_base);
    t_scale_comp.fields = {{"uniformScale", rec(t_f32), 0}};
    t_vfx_offset.name = "keen::ecs::Offset", t_vfx_offset.brief = "Offset", t_vfx_offset.kind = K_STRUCT, t_vfx_offset.size = 28, t_vfx_offset.hash = kc::fnv1a(t_vfx_offset.name);
    t_vfx_offset.fields = {{"worldOffset", rec(t_vec3), 0}, {"orientationOffset", rec(t_quat), 12}};
    t_vfx_comp.name = "keen::ecs::VfxComponent", t_vfx_comp.brief = "VfxComponent", t_vfx_comp.kind = K_STRUCT, t_vfx_comp.size = 28,
    t_vfx_comp.hash = kc::fnv1a(t_vfx_comp.name), t_vfx_comp.inner_rec = rec(t_comp_base);
    t_vfx_comp.fields = {{"attachmentOffset", rec(t_vfx_offset), 0}};

    t_perk.name = "keen::Perk", t_perk.brief = "Perk", t_perk.kind = K_STRUCT, t_perk.size = 16, t_perk.hash = kc::fnv1a(t_perk.name);
    t_perk.fields = {{"debugName", rec(t_blob_str), 0}, {"power", rec(t_u32), 8}, {"isSet", rec(t_bool), 12}};
    t_sub_sequence.name = "keen::actor::ActorSubSequenceResource", t_sub_sequence.brief = "ActorSubSequenceResource", t_sub_sequence.kind = K_STRUCT,
    t_sub_sequence.size = 32, t_sub_sequence.hash = kc::fnv1a(t_sub_sequence.name);
    t_time.name = "keen::Time", t_time.brief = "Time", t_time.kind = K_STRUCT, t_time.size = 8, t_time.hash = kc::fnv1a(t_time.name);
    t_event.name = "keen::actor::SequenceEvent", t_event.brief = "SequenceEvent", t_event.kind = K_STRUCT, t_event.size = 16, t_event.hash = kc::fnv1a(t_event.name);
    t_event_var.name = "keen::BlobVariant<keen::actor::SequenceEvent>", t_event_var.brief = "BlobVariant<SequenceEvent>", t_event_var.kind = K_BLOBVAR, t_event_var.size = 12,
    t_event_var.inner_rec = rec(t_event);
    t_event_arr.name = "keen::BlobArray<keen::BlobVariant<keen::actor::SequenceEvent>>", t_event_arr.brief = "BlobArray<BlobVariant<SequenceEvent>>",
    t_event_arr.kind = K_BLOBARRAY, t_event_arr.size = 8, t_event_arr.inner_rec = rec(t_event_var);
    t_hit_event.name = "keen::actor::SpawnImpact", t_hit_event.brief = "SpawnImpact", t_hit_event.kind = K_STRUCT, t_hit_event.size = 44,
    t_hit_event.hash = kc::fnv1a(t_hit_event.name), t_hit_event.inner_rec = rec(t_event);
    t_hit_event.fields = {{"time", rec(t_time), 0}, {"duration", rec(t_time), 8}, {"eventGuid", rec(t_guid), 16}, {"power", rec(t_f32), 32},
                          {"label", rec(t_blob_str), 36}};
    t_sfx_event.name = "keen::actor::SfxNotifierEvent", t_sfx_event.brief = "SfxNotifierEvent", t_sfx_event.kind = K_STRUCT, t_sfx_event.size = 24,
    t_sfx_event.hash = kc::fnv1a(t_sfx_event.name), t_sfx_event.inner_rec = rec(t_event);
    t_sfx_event.fields = {{"time", rec(t_time), 0}, {"duration", rec(t_time), 8}, {"id", rec(t_u32), 16}};
    t_sub_sequence.fields = {{"name", rec(t_blob_str), 0}, {"power", rec(t_u32), 8}, {"length", rec(t_time), 16}, {"events", rec(t_event_arr), 24}};
    t_sub_sequence_arr.name = "keen::BlobArray<keen::actor::ActorSubSequenceResource>", t_sub_sequence_arr.kind = K_BLOBARRAY, t_sub_sequence_arr.size = 8,
    t_sub_sequence_arr.inner_rec = rec(t_sub_sequence);
    t_sequence.name = "keen::actor::ActorSequenceResource", t_sequence.brief = "ActorSequenceResource", t_sequence.kind = K_STRUCT, t_sequence.size = 24,
    t_sequence.hash = kc::fnv1a(t_sequence.name);
    t_sequence.fields = {{"resourceId", rec(t_guid), 0}, {"subSequences", rec(t_sub_sequence_arr), 16}};

    for (TType* t : {&t_u8, &t_u32, &t_f32, &t_bool, &t_guid, &t_blob_str, &t_hash32, &t_vec3, &t_quat,
                     &t_u8_arr, &t_u32_arr, &t_comp_base, &t_comp_var, &t_comp_arr, &t_template, &t_template_ref,
                     &t_current_transform, &t_actor, &t_destructible,
                     &t_logic_type_def, &t_logic_type_ref, &t_logic_type_ref_td, &t_logic_type_id, &t_logic_type_id_wrap, &t_logic_entry, &t_logic_entry_arr, &t_logic_sys, &t_logic_comp,
                     &t_logic_no_id_comp, &t_logic_float_id_comp, &t_logic_td_comp,
                     &t_box_shape, &t_collider_mask, &t_collider_flag_wrap, &t_collider_data, &t_box_collider, &t_sphere_collider, &t_unrelated,
                     &t_collider_var, &t_collider_arr_raw, &t_collider_arr_td, &t_jolt_setup, &t_jolt_arr,
                     &t_collider_res_data, &t_collider_res_arr, &t_collider_comp,
                     &t_unsafe_kind, &t_unsafe_struct, &t_unsafe_arr, &t_tag_list_comp,
                     &t_perk, &t_sub_sequence, &t_sub_sequence_arr, &t_sequence,
                     &t_time, &t_event, &t_event_var, &t_event_arr, &t_hit_event, &t_sfx_event,
                     &t_scale_comp, &t_vfx_offset, &t_vfx_comp})
        reg_type(*t);
}

// ---- synthetic template / resource builders --------------------------------------------------------------------
size_t align16(size_t n) { return (n + 15) & ~size_t(15); }

struct BuiltComp {
    const TType* type;
    std::vector<uint8_t> data;  // component bytes; internal offsets must be relative to offset 0 of `data`? No, filled after placement.
    std::function<void(std::vector<uint8_t>& buf, size_t comp_at)> populate;
};

std::vector<uint8_t> make_template(const std::string& name, const std::vector<BuiltComp>& comps) {
    std::vector<uint8_t> b(align16(t_template.size), 0);
    // name BlobString at +0
    const size_t name_at = b.size();
    b.resize(align16(name_at + name.size() + 1), 0);
    std::memcpy(b.data() + name_at, name.data(), name.size());
    const int32_t name_rel = static_cast<int32_t>(name_at);
    const uint32_t name_len = static_cast<uint32_t>(name.size());
    std::memcpy(b.data() + 0, &name_rel, 4);
    std::memcpy(b.data() + 4, &name_len, 4);

    // component BlobVariant list
    const size_t list_at = align16(b.size());
    b.resize(align16(list_at + comps.size() * 12), 0);
    const int32_t list_rel = static_cast<int32_t>(list_at - 8);
    const uint32_t list_cnt = static_cast<uint32_t>(comps.size());
    std::memcpy(b.data() + 8, &list_rel, 4);
    std::memcpy(b.data() + 12, &list_cnt, 4);

    for (size_t i = 0; i < comps.size(); ++i) {
        const size_t comp_at = align16(b.size());
        b.resize(align16(comp_at + comps[i].type->size), 0);
        const size_t var_at = list_at + i * 12;
        const uint32_t h = comps[i].type->hash, sz = comps[i].type->size;
        const int32_t vrel = static_cast<int32_t>(comp_at - (var_at + 4));
        std::memcpy(b.data() + var_at, &h, 4);
        std::memcpy(b.data() + var_at + 4, &vrel, 4);
        std::memcpy(b.data() + var_at + 8, &sz, 4);
        if (comps[i].populate) comps[i].populate(b, comp_at);
    }
    return b;
}

void put_name(std::vector<uint8_t>& b, size_t field, size_t at, const std::string& name) {
    const int32_t rel = static_cast<int32_t>(at - field);
    const uint32_t len = static_cast<uint32_t>(name.size());
    std::memcpy(b.data() + field, &rel, 4);
    std::memcpy(b.data() + field + 4, &len, 4);
    std::memcpy(b.data() + at, name.data(), name.size());
}

std::vector<uint8_t> make_perk(const std::string& name, uint32_t power) {
    std::vector<uint8_t> b(align16(16 + name.size() + 1), 0);
    put_name(b, 0, 16, name);
    std::memcpy(b.data() + 8, &power, 4);
    b[12] = 1;  // isSet: a placeholder clears it
    return b;
}

// A sequence with one sub-sequence, at +32.
std::vector<uint8_t> make_sequence(const char* guid, const std::string& name, uint32_t power) {
    std::vector<uint8_t> b(align16(64 + name.size() + 1), 0);  // the sub-sequence is 32 bytes: no events, length 0
    kc::guid_parse(guid, b.data());
    const int32_t rel = 32 - 16;
    const uint32_t count = 1;
    std::memcpy(b.data() + 16, &rel, 4);
    std::memcpy(b.data() + 20, &count, 4);
    put_name(b, 32, 64, name);
    std::memcpy(b.data() + 40, &power, 4);
    return b;
}

// One event of make_event_sequence: a SpawnImpact (guid, power, label) or a SfxNotifierEvent (id).
struct Ev {
    const TType* type;
    int64_t time, duration;  // nanoseconds
    const char* guid;        // eventGuid; nullptr: zero
    float power;
    const char* label;
    uint32_t id;
};
// A sequence with one sub-sequence (at +32: name, power, length, events) holding `events` in the order given.
std::vector<uint8_t> make_event_sequence(const char* guid, const std::string& name, int64_t length, const std::vector<Ev>& events) {
    std::vector<uint8_t> b = make_sequence(guid, name, 0);
    std::memcpy(b.data() + 48, &length, 8);
    const size_t list_at = align16(b.size());
    b.resize(align16(list_at + events.size() * 12), 0);
    const int32_t list_rel = static_cast<int32_t>(list_at - 56);
    const uint32_t count = static_cast<uint32_t>(events.size());
    std::memcpy(b.data() + 56, &list_rel, 4);
    std::memcpy(b.data() + 60, &count, 4);
    for (size_t i = 0; i < events.size(); ++i) {
        const Ev& e = events[i];
        const size_t at = align16(b.size());
        b.resize(align16(at + e.type->size), 0);
        const size_t el = list_at + i * 12;
        const uint32_t h = e.type->hash, sz = e.type->size;
        const int32_t rel = static_cast<int32_t>(at - (el + 4));
        std::memcpy(b.data() + el, &h, 4);
        std::memcpy(b.data() + el + 4, &rel, 4);
        std::memcpy(b.data() + el + 8, &sz, 4);
        std::memcpy(b.data() + at, &e.time, 8);
        std::memcpy(b.data() + at + 8, &e.duration, 8);
        if (e.type == &t_hit_event) {
            if (e.guid) kc::guid_parse(e.guid, b.data() + at + 16);
            std::memcpy(b.data() + at + 32, &e.power, 4);
            if (e.label) {
                const size_t text = align16(b.size());
                b.resize(align16(text + std::strlen(e.label) + 1), 0);
                put_name(b, at + 36, text, e.label);
            }
        } else {
            std::memcpy(b.data() + at + 16, &e.id, 4);
        }
    }
    return b;
}

std::vector<uint8_t> make_logic_system(const std::vector<const char*>& guids) {
    std::vector<uint8_t> b(align16(t_logic_sys.size), 0);
    const size_t arr_at = b.size();
    b.resize(align16(arr_at + guids.size() * t_logic_entry.size), 0);
    const int32_t rel = static_cast<int32_t>(arr_at);
    const uint32_t cnt = static_cast<uint32_t>(guids.size());
    std::memcpy(b.data() + 0, &rel, 4);
    std::memcpy(b.data() + 4, &cnt, 4);
    for (size_t i = 0; i < guids.size(); ++i) {
        uint8_t g[16]{};
        kc::guid_parse(guids[i], g);
        const uint32_t id = kc::fnv1a(g, 16);
        std::memcpy(b.data() + arr_at + i * t_logic_entry.size, &id, 4);
    }
    return b;
}

}  // namespace fake

// ============================================================================================= kc:: & kc::gd:: ===
namespace kc {
KilnApi g_fake_api = [] {
    KilnApi a{};
    a.size = sizeof a;
    a.world = &fake::api_world;
    a.on_world_thread = &fake::api_on_world_thread;
    a.side = &fake::api_side;
    a.service = &fake::api_service;
    return a;
}();
const KilnApi* g_api = &g_fake_api;
KilnOwner g_owner = 1;
Engine E{};
StoreMutex g_mu_store;
StoreMutex& store_mutex() { return g_mu_store; }
void StoreMutex::lock() { m_.lock(); }
void StoreMutex::unlock() { m_.unlock(); }
bool StoreMutex::try_lock() { return m_.try_lock(); }
PhaseTimer::PhaseTimer(Phase) {}
PhaseTimer::~PhaseTimer() {}
LayerModScope::LayerModScope(const std::string&) {}
LayerModScope::~LayerModScope() {}
StoreLeafPuts::StoreLeafPuts() {}
StoreLeafPuts::~StoreLeafPuts() {}

bool rd(uintptr_t p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, reinterpret_cast<const void*>(p), n);
    return true;
}
std::string read_blob_string(uintptr_t addr) {
    int32_t rel = 0;
    uint32_t len = 0;
    if (!rd(addr, &rel, 4) || !rd(addr + 4, &len, 4) || !rel || !len || len > 4096) return {};
    std::string s(len, '\0');
    if (!rd(addr + rel, s.data(), len)) return {};
    return s;
}
std::string data_dir() { return "/nonexistent/kiln/data"; }
bool path_exists(const std::string&) { return false; }
std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}
bool guid_parse(const std::string& s, uint8_t out[16]) {
    unsigned a, b, c, d[8];
    if (s.size() != 36 || std::sscanf(s.c_str(), "%8x-%4x-%4x-%2x%2x-%2x%2x%2x%2x%2x%2x",
                                      &a, &b, &c, &d[0], &d[1], &d[2], &d[3], &d[4], &d[5], &d[6], &d[7]) != 11)
        return false;
    const uint32_t aa = a;
    const uint16_t bb = static_cast<uint16_t>(b), cc = static_cast<uint16_t>(c);
    std::memcpy(out, &aa, 4);
    std::memcpy(out + 4, &bb, 2);
    std::memcpy(out + 6, &cc, 2);
    for (int i = 0; i < 8; ++i) out[8 + i] = static_cast<uint8_t>(d[i]);
    return true;
}
std::string guid_text(const uint8_t g[16]) {
    uint32_t a = 0;
    uint16_t b = 0, c = 0;
    std::memcpy(&a, g, 4);
    std::memcpy(&b, g + 4, 2);
    std::memcpy(&c, g + 6, 2);
    char t[40];
    std::snprintf(t, sizeof t, "%08x-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x",
                  a, b, c, g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return t;
}
std::string ref_text(const uint8_t g[16]) { return guid_text(g); }
uint32_t fnv1a(const void* data, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(data)[i]) * 16777619u;
    return h;
}
std::vector<std::string> g_warned;  // the log's warnings and errors
void logf(int level, const char* fmt, ...) {
    va_list ap;
    if (level >= KILN_LOG_WARN) {
        char line[1024];
        va_start(ap, fmt);
        std::vsnprintf(line, sizeof line, fmt, ap);
        va_end(ap);
        g_warned.emplace_back(line);
    }
    if (!std::getenv("CLONE_TEST_LOG")) return;
    va_start(ap, fmt);
    std::vfprintf(stderr, fmt, ap);
    std::fputc('\n', stderr);
    va_end(ap);
}
std::string owner_label(KilnOwner o) {
    auto it = fake::owner_labels.find(o);
    return it == fake::owner_labels.end() ? "kiln" : it->second;
}
const KilnAssetsApi* assets_api() { return &fake::assets; }
uintptr_t active_world() { return fake::world_ptr; }
uint32_t active_kind() { return KILN_WORLD_SERVER; }
bool map_read(uintptr_t, std::vector<uint32_t>*, std::vector<uint64_t>*) { return false; }
void* near_alloc(uintptr_t, size_t) { return nullptr; }
void* near_alloc_between(uintptr_t, uintptr_t, uintptr_t, size_t) { return nullptr; }
void near_alloc_add(uintptr_t addr, size_t n) {
    fake::last_near_room_addr = addr;
    fake::last_near_room_size = n;
}
uint64_t next_code_seq() { static uint64_t s = 100; return ++s; }
uint64_t store_failed_flush_revision() { return 0; }
bool store_layout_pending() { return false; }
bool nc_is_new(uint32_t, uint32_t) { return false; }

bool store_put(KilnOwner owner, uint64_t seq, uint32_t kind, uint32_t id, int32_t field, int32_t sub,
               uintptr_t addr, uint8_t bytes, const uint8_t* data, const std::string& source) {
    auto& slot = fake::slots[addr];
    if (!slot.n) {
        slot.n = bytes, slot.kind = kind, slot.id = id, slot.field = field, slot.sub = sub;
        std::memcpy(slot.original, reinterpret_cast<const void*>(addr), bytes);
        std::memcpy(slot.current, slot.original, bytes);
    }
    auto it = std::find_if(slot.layers.begin(), slot.layers.end(), [&](const Layer& l) { return l.owner == owner; });
    Layer l{};
    l.owner = owner, l.seq = seq, l.source = source;
    std::memcpy(l.bytes, data, bytes);
    if (it != slot.layers.end()) *it = l;
    else slot.layers.push_back(l);
    return true;
}
// a config add's list layer: evaluated once over what memory holds, a plain layer of this fake
bool store_put_eval_below(KilnOwner owner, uint64_t seq, uint32_t kind, uint32_t id, int32_t field, int32_t sub, uintptr_t addr,
                          uint8_t n, LayerEval eval, const std::string& source) {
    uint8_t below[16] = {}, out[16] = {};
    std::memcpy(below, reinterpret_cast<const void*>(addr), n);
    std::string why;
    if (!eval(below, n, out, &why)) std::memcpy(out, below, n);
    return store_put(owner, seq, kind, id, field, sub, addr, n, out, source);
}
void store_set_gate(uintptr_t) {}
bool store_drop(KilnOwner owner, uintptr_t addr) {
    auto it = fake::slots.find(addr);
    if (it == fake::slots.end()) return false;
    auto& ls = it->second.layers;
    const size_t before = ls.size();
    std::erase_if(ls, [&](const Layer& l) { return l.owner == owner; });
    return ls.size() != before;
}
bool store_slot_copy(uintptr_t addr, Slot* out) {
    auto it = fake::slots.find(addr);
    if (it == fake::slots.end()) return false;
    *out = it->second;
    return true;
}
bool store_original(uintptr_t addr, uint8_t n, uint8_t* out) {
    auto it = fake::slots.find(addr);
    if (it == fake::slots.end()) return false;
    std::memcpy(out, it->second.original, std::min(n, it->second.n));
    return true;
}
bool store_below_registry(uintptr_t, uint8_t, uint8_t*) { return false; }  // attr-gear: memory as it is (no registry band here)
void store_originals(uintptr_t addr, size_t size, uint8_t* out) {
    for (const auto& [sa, slot] : fake::slots) {
        if (sa >= addr && sa + slot.n <= addr + size) {
            std::memcpy(out + (sa - addr), slot.original, slot.n);
        }
    }
}
size_t store_flush(std::string*) {
    size_t n = 0;
    for (auto it = fake::slots.begin(); it != fake::slots.end();) {
        const uintptr_t addr = it->first;
        Slot& s = it->second;
        const uint8_t* eff = s.layers.empty() ? s.original : s.layers.back().bytes;
        std::memcpy(reinterpret_cast<void*>(addr), eff, s.n);
        std::memcpy(s.current, eff, s.n);
        ++n;
        if (s.layers.empty()) it = fake::slots.erase(it);
        else ++it;
    }
    return n;
}
void store_for_each(const std::function<void(uintptr_t, const Slot&)>& fn) {
    for (const auto& [a, s] : fake::slots) fn(a, s);
}

// Minimal scalar decode / encode for tests
KilnContentValue decode(const Field& f, const uint8_t* p) {
    KilnContentValue v{};
    v.type = f.vt;
    if (f.vt == KILN_CV_BOOL) { v.i = p[0] ? 1 : 0; v.f = static_cast<double>(v.i); }
    else if (f.vt == KILN_CV_FLOAT) {
        if (f.bytes == 4) { float x; std::memcpy(&x, p, 4); v.f = x; }
        else { double x; std::memcpy(&x, p, 8); v.f = x; }
    } else if (f.vt == KILN_CV_INT) {
        if (f.bytes == 1) { v.i = f.is_signed ? int8_t(p[0]) : p[0]; }
        else if (f.bytes == 4) {
            if (f.is_signed) { int32_t x; std::memcpy(&x, p, 4); v.i = x; }
            else { uint32_t x; std::memcpy(&x, p, 4); v.i = x; }
        }
        v.f = static_cast<double>(v.i);
    }
    return v;
}
bool encode(const Field& f, const KilnContentValue& v, uint8_t* out, std::string* why) {
    if (f.vt == KILN_CV_BOOL) { out[0] = v.i ? 1 : 0; return true; }
    if (f.vt == KILN_CV_FLOAT) {
        if (f.bytes == 4) { float x = static_cast<float>(v.f); std::memcpy(out, &x, 4); return true; }
        if (f.bytes == 8) { double x = v.f; std::memcpy(out, &x, 8); return true; }
    }
    if (f.vt == KILN_CV_INT) {
        if (f.bytes == 1) { out[0] = static_cast<uint8_t>(v.i); return true; }
        if (f.bytes == 4) { uint32_t x = static_cast<uint32_t>(v.i); std::memcpy(out, &x, 4); return true; }
    }
    if (why) *why = "unsupported scalar in test";
    return false;
}
double as_double(const KilnContentValue& v) { return v.type == KILN_CV_FLOAT ? v.f : static_cast<double>(v.i); }

const Field* Schema::find(const std::string& name) const {
    for (const Field& f : fields)
        if (f.path == name) return &f;
    return nullptr;
}
const Entry* Registry::lookup(const std::string& key) const {
    for (const Entry& e : entries)
        if (e.name == key) return &e;
    return nullptr;
}
Registry& reg(uint32_t kind) {
    static std::map<uint32_t, Registry> regs;
    return regs[kind];
}

extern "C" void kc_nc_set_texts(uint32_t, const char*, size_t) {}
extern "C" void kc_nc_set_text_fallback(uint32_t, uint32_t) {}

namespace gd {
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TType* TType::resolved() const {
    const TType* t = this;
    for (int i = 0; i < 16 && t && t->kind == K_TYPEDEF; ++i) t = t->inner();
    return t;
}
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TField* TType::field(const std::string& n) const {
    for (const TField& f : fields)
        if (f.name == n) return &f;
    const std::string ln = lower(n);
    for (const TField& f : fields)
        if (lower(f.name) == ln) return &f;
    return nullptr;
}
const TType* type_at(uintptr_t r) { return reinterpret_cast<const TType*>(r); }
const TType* type_hash(uint32_t h) {
    for (const TType* t : fake::all_types)
        if (t->hash && t->hash == h) return t;
    return nullptr;
}
const TType* type_named(const std::string& qname) {
    for (const TType* t : fake::all_types)
        if (t->name == qname) return t;
    return nullptr;
}

bool res_ready() { return true; }
bool res_list(uint32_t type, std::vector<std::array<uint8_t, 16>>* out) {
    out->clear();
    for (const auto& [k, _] : fake::game_res)
        if (k.second == type) out->push_back(k.first);
    for (const auto& [k, _] : fake::served_res)
        if (k.second == type) out->push_back(k.first);
    return true;
}
uintptr_t res_data(const uint8_t g[16], uint32_t type, uint64_t* size) {
    std::array<uint8_t, 16> k{};
    std::memcpy(k.data(), g, 16);
    if (auto it = fake::served_res.find({k, type}); it != fake::served_res.end()) {
        const auto over = fake::override_res.find({k, type});
        std::vector<uint8_t>& bytes = over == fake::override_res.end() ? *it->second : over->second;
        if (size) *size = bytes.size();
        return reinterpret_cast<uintptr_t>(bytes.data());
    }
    if (auto it = fake::game_res.find({k, type}); it != fake::game_res.end()) {
        if (size) *size = it->second.size();
        return reinterpret_cast<uintptr_t>(it->second.data());
    }
    return 0;
}

void GRegistry::clear() { entries.clear(); by_id.clear(); by_name.clear(); by_lower.clear(); }
void GRegistry::add(GEntry e) {
    const uint32_t idx = static_cast<uint32_t>(entries.size());
    by_id[e.id] = idx;
    by_name.emplace(e.name, idx);
    by_lower.emplace(lower(e.name), idx);
    entries.push_back(std::move(e));
}
void GRegistry::rename(uint32_t id, const std::string& name) {
    const auto it = by_id.find(id);
    if (it == by_id.end()) return;
    GEntry& e = entries[it->second];
    if (const auto n = by_name.find(e.name); n != by_name.end() && n->second == it->second) by_name.erase(n);
    if (const auto n = by_lower.find(lower(e.name)); n != by_lower.end() && n->second == it->second) by_lower.erase(n);
    e.name = name;
    by_name.emplace(name, it->second);
    by_lower.emplace(lower(name), it->second);
}
const GEntry* GRegistry::get(uint32_t id) const {
    auto it = by_id.find(id);
    return it == by_id.end() ? nullptr : &entries[it->second];
}
const GEntry* GRegistry::lookup(const std::string& key) const {
    if (auto it = by_name.find(key); it != by_name.end()) return &entries[it->second];
    if (auto it = by_lower.find(lower(key)); it != by_lower.end()) return &entries[it->second];
    uint8_t g[16]{};
    if (key.size() == 36 && guid_parse(key, g)) return get(fnv1a(g, 16));
    if (key.size() > 2 && key[0] == '0' && (key[1] == 'x' || key[1] == 'X')) {
        uint32_t id = static_cast<uint32_t>(std::strtoul(key.c_str() + 2, nullptr, 16));
        return get(id);
    }
    return nullptr;
}
std::vector<const GEntry*> GRegistry::select(const std::string& sel) const {
    if (const GEntry* e = lookup(sel)) return {e};
    return {};
}

GRegistry& greg(uint32_t sec) {
    static std::map<uint32_t, GRegistry> rs;
    return rs[sec];
}
bool valid_section(uint32_t s) { return s >= KILN_GD_TEMPLATES && s <= KILN_GD_ITEMS; }
const char* section_name(uint32_t s) {
    switch (s) {
        case KILN_GD_TEMPLATES: return "templates";
        case KILN_GD_SEQUENCES: return "sequences";
        case KILN_GD_PERKS: return "perks";
        case KILN_GD_BUFFS: return "buffs";
        default: return "other";
    }
}
uint32_t section_of(const std::string& n) {
    if (n == "templates") return KILN_GD_TEMPLATES;
    if (n == "perks") return KILN_GD_PERKS;
    return 0;
}
Node root_of(uint32_t section, const GEntry& e) { return Node{greg(section).type, e.addr}; }
std::string entry_key(uint32_t, const GEntry& e) { return guid_text(e.guid); }
uint64_t generation() { return 1; }
// gamedata_res.cpp's, for a sequence with one sub-sequence.
void sequence_clone_entries(GRegistry& S, const uint8_t guid[16], const std::string& name, uintptr_t subs, uint32_t, size_t) {
    const uint32_t id = fnv1a(guid, 16);
    if (S.get(id)) {
        S.entries[S.by_id.at(id)].clone = true;
        S.rename(id, name);
        return;
    }
    GEntry e;
    e.id = id, e.name = name, e.addr = subs, e.sub = 0, e.clone = true;
    std::memcpy(e.guid, guid, 16);
    S.add(std::move(e));
}
}  // namespace gd
}  // namespace kc

// ============================================================================================= test helpers ======
namespace {
using namespace kc::gd;

int checks = 0;
int failed = 0;
void check(bool ok, const std::string& what) {
    ++checks;
    if (!ok) {
        ++failed;
        std::fprintf(stderr, "  FAIL: %s\n", what.c_str());
    }
}

void add_game_template(const char* name, const char* guid_str, std::vector<uint8_t> bytes) {
    std::array<uint8_t, 16> g{};
    if (!kc::guid_parse(guid_str, g.data())) throw std::runtime_error("bad guid");
    auto [it, _] = fake::game_res.insert_or_assign({g, fake::t_template.hash}, std::move(bytes));
    GEntry e;
    e.id = kc::fnv1a(g.data(), 16);
    e.name = name;
    e.addr = reinterpret_cast<uintptr_t>(it->second.data());
    std::memcpy(e.guid, g.data(), 16);
    e.clone = false;
    greg(KILN_GD_TEMPLATES).add(std::move(e));
}

template <class T>
bool read_field(const GEntry& e, const std::string& path, T* out) {
    std::vector<Resolved> rs;
    std::string err;
    if (!resolve(Root::Template, Node{&fake::t_template, e.addr}, path, &rs, &err) || rs.size() != 1 || !rs[0].node.t) return false;
    kc::Field f;
    if (!leaf_of(rs[0].node.t, &f) || f.bytes != sizeof(T)) return false;
    return kc::rd(rs[0].node.addr + f.offset, out, sizeof(T));
}

std::string read_str_field(const GEntry& e, const std::string& path) {
    std::vector<Resolved> rs;
    std::string err;
    if (!resolve(Root::Template, Node{&fake::t_template, e.addr}, path, &rs, &err) || rs.size() != 1 || !rs[0].node.t) return {};
    return blob_string(rs[0].node.addr);
}

kc::gjson define_tmpl(const kc::gjson& def, KilnResult* out_rc = nullptr) {
    std::string rep;
    const KilnResult rc = clones_define(10, KILN_GD_TEMPLATES, def.dump(), true, "content/test.json", &rep);
    if (out_rc) *out_rc = rc;
    return kc::gjson::parse(rep, nullptr, false);
}

bool check_clone_room_zero(const GEntry& e) {
    std::array<uint8_t, 16> g{};
    std::memcpy(g.data(), e.guid, 16);
    auto it = fake::served_res.find({g, fake::t_template.hash});
    if (it == fake::served_res.end() || it->second->size() < kCloneRoom) return false;
    const auto& v = *it->second;
    for (size_t i = v.size() - kCloneRoom; i < v.size(); ++i)
        if (v[i] != 0) return false;
    return fake::last_near_room_size == kCloneRoom &&
           fake::last_near_room_addr == reinterpret_cast<uintptr_t>(v.data()) + v.size() - kCloneRoom;
}

bool components_sorted(const GEntry& e) {
    uintptr_t data = 0;
    uint32_t count = 0;
    if (!blob_array(e.addr + 8, &data, &count)) return false;
    std::string prev;
    for (uint32_t i = 0; i < count; ++i) {
        uint32_t h = 0, sz = 0;
        uintptr_t p = 0;
        if (!blob_variant(data + i * 12, &h, &p, &sz)) return false;
        const TType* t = type_hash(h);
        if (!t) return false;
        if (!prev.empty() && t->brief < prev) return false;
        prev = t->brief;
    }
    return true;
}

// ============================================================================================= test suites =======
const char* kDoorLogicTypeGuid = "3c69cf61-bf54-434c-8484-a59e96cf945e";  // FNV-1a == 0x176ac5de
const char* kLeverLogicTypeGuid = "e45d428e-01d2-4d62-b57e-c257920ef92b";
const char* kUnknownLogicGuid = "c585cd2f-1111-4222-8333-444455556666";

const char* kBaseBareGuid = "10000000-0000-4000-8000-000000000001";
const char* kDonorDoorGuid = "10000000-0000-4000-8000-000000000002";
const char* kBaseWithDestrGuid = "10000000-0000-4000-8000-000000000003";
const char* kBaseActorGuid = "10000000-0000-4000-8000-000000000004";
const char* kBaseWithBoxGuid = "10000000-0000-4000-8000-000000000005";
const char* kBaseInertListGuid = "10000000-0000-4000-8000-000000000006";
const char* kBaseZeroRelGuid = "10000000-0000-4000-8000-000000000007";
const char* kBootPatchedDonorGuid = "10000000-0000-4000-8000-000000000008";

void setup_world() {
    fake::init_types();
    fake::world_ptr = reinterpret_cast<uintptr_t>(&fake::tstorage_ptr);
    g_templates = true;
    g_storage = 0, g_tarr = 0, g_tcount = 0, g_tcap = 8;
    static KilnGateFunctionsApi fake_gf = [] {
        KilnGateFunctionsApi a{};
        a.header = {sizeof a, KILN_GATE_FUNCTIONS_VERSION};
        a.call = [](KilnOwner, uint32_t sid, KilnCallFrame* f) -> KilnResult {
            if (sid != kiln::gate::functions::gamedata::registerTemplateInfo::kStableId) return KILN_ERR_NOT_FOUND;
            f->rax = static_cast<uint64_t>(fake::fake_register(
                static_cast<uintptr_t>(f->gpr[0]), reinterpret_cast<const void*>(static_cast<uintptr_t>(f->gpr[1])),
                reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(f->gpr[2])), static_cast<uint8_t>(f->gpr[3])));
            return KILN_OK;
        };
        return a;
    }();
    kiln::gate::functions::bind(&fake_gf);
    g_defs_owner = 2;

    GRegistry& T = greg(KILN_GD_TEMPLATES);
    T.section = KILN_GD_TEMPLATES;
    T.label = "templates";
    T.type = &fake::t_template;
    T.root = Root::Template;
    T.available = true;

    // LogicSystemResource with two known types
    std::array<uint8_t, 16> logic_key{};
    kc::guid_parse("9cc902b0-def2-414f-a1f9-7f7a9e799198", logic_key.data());
    fake::game_res[{logic_key, fake::t_logic_sys.hash}] = fake::make_logic_system({kLeverLogicTypeGuid, kDoorLogicTypeGuid});

    // Base_Bare: only CurrentTransform
    add_game_template("Base_Bare", kBaseBareGuid, fake::make_template("Base_Bare", {{&fake::t_current_transform, {}, nullptr}}));

    // Donor_Door: CurrentTransform + Destructible (health=250, tag="wood_wall", stages=[10,20,30], debrisRef=Base_Bare)
    //             + LogicGraphNodeComponent (type=kDoorLogicTypeGuid, typeId=0x176ac5de)
    add_game_template("Donor_Door", kDonorDoorGuid, fake::make_template("Donor_Door", {
        {&fake::t_current_transform, {}, nullptr},
        {&fake::t_destructible, {}, [](std::vector<uint8_t>& b, size_t at) {
            const uint32_t hp = 250;
            std::memcpy(b.data() + at + 0, &hp, 4);
            // tag BlobString at +4
            const std::string tag = "wood_wall";
            const size_t str_at = fake::align16(b.size());
            b.resize(fake::align16(str_at + tag.size() + 1), 0);
            std::memcpy(b.data() + str_at, tag.data(), tag.size());
            const int32_t srel = static_cast<int32_t>(str_at - (at + 4));
            const uint32_t slen = static_cast<uint32_t>(tag.size());
            std::memcpy(b.data() + at + 4, &srel, 4);
            std::memcpy(b.data() + at + 8, &slen, 4);
            // stages BlobArray<uint32> at +12 -> [10, 20, 30]
            const size_t arr_at = fake::align16(b.size());
            b.resize(fake::align16(arr_at + 3 * 4), 0);
            const uint32_t vals[3] = {10, 20, 30};
            std::memcpy(b.data() + arr_at, vals, sizeof vals);
            const int32_t arel = static_cast<int32_t>(arr_at - (at + 12));
            const uint32_t acnt = 3;
            std::memcpy(b.data() + at + 12, &arel, 4);
            std::memcpy(b.data() + at + 16, &acnt, 4);
            // debrisRef at +20 -> kBaseBareGuid
            uint8_t ref[16]{};
            kc::guid_parse(kBaseBareGuid, ref);
            std::memcpy(b.data() + at + 20, ref, 16);
        }},
        {&fake::t_logic_comp, {}, [](std::vector<uint8_t>& b, size_t at) {
            uint8_t g[16]{};
            kc::guid_parse(kDoorLogicTypeGuid, g);
            const uint32_t id = kc::fnv1a(g, 16);
            std::memcpy(b.data() + at + 0, g, 16);
            std::memcpy(b.data() + at + 16, &id, 4);
        }},
    }));

    // Base_WithDestr: CurrentTransform + Destructible(health=100, tag="old", stages=[1])
    add_game_template("Base_WithDestr", kBaseWithDestrGuid, fake::make_template("Base_WithDestr", {
        {&fake::t_current_transform, {}, nullptr},
        {&fake::t_destructible, {}, [](std::vector<uint8_t>& b, size_t at) {
            const uint32_t hp = 100;
            std::memcpy(b.data() + at + 0, &hp, 4);
            const std::string tag = "old";
            const size_t str_at = fake::align16(b.size());
            b.resize(fake::align16(str_at + tag.size() + 1), 0);
            std::memcpy(b.data() + str_at, tag.data(), tag.size());
            const int32_t srel = static_cast<int32_t>(str_at - (at + 4));
            const uint32_t slen = static_cast<uint32_t>(tag.size());
            std::memcpy(b.data() + at + 4, &srel, 4);
            std::memcpy(b.data() + at + 8, &slen, 4);
            const size_t arr_at = fake::align16(b.size());
            b.resize(fake::align16(arr_at + 4), 0);
            const uint32_t v = 1;
            std::memcpy(b.data() + arr_at, &v, 4);
            const int32_t arel = static_cast<int32_t>(arr_at - (at + 12));
            const uint32_t acnt = 1;
            std::memcpy(b.data() + at + 12, &arel, 4);
            std::memcpy(b.data() + at + 16, &acnt, 4);
        }},
    }));

    // Base_Actor: Actor + CurrentTransform
    add_game_template("Base_Actor", kBaseActorGuid, fake::make_template("Base_Actor", {
        {&fake::t_actor, {}, nullptr},
        {&fake::t_current_transform, {}, nullptr},
    }));

    // Base_WithBox: CurrentTransform + ColliderResourceComponent with 1 collider -> 1 BoxColliderData(halfSize=(2.5, 1.0, 0.5))
    add_game_template("Base_WithBox", kBaseWithBoxGuid, fake::make_template("Base_WithBox", {
        {&fake::t_collider_comp, {}, [](std::vector<uint8_t>& b, size_t at) {
            const size_t col_at = fake::align16(b.size());
            b.resize(fake::align16(col_at + fake::t_collider_res_data.size), 0);
            const int32_t crel = static_cast<int32_t>(col_at - at);
            const uint32_t ccnt = 1;
            std::memcpy(b.data() + at, &crel, 4);
            std::memcpy(b.data() + at + 4, &ccnt, 4);

            const size_t da_at = fake::align16(b.size());
            b.resize(fake::align16(da_at + 12), 0);
            const int32_t drel = static_cast<int32_t>(da_at - col_at);
            const uint32_t dcnt = 1;
            std::memcpy(b.data() + col_at, &drel, 4);
            std::memcpy(b.data() + col_at + 4, &dcnt, 4);

            const size_t box_at = fake::align16(b.size());
            b.resize(fake::align16(box_at + fake::t_box_collider.size), 0);
            const uint32_t bh = fake::t_box_collider.hash, bsz = fake::t_box_collider.size;
            const int32_t brel = static_cast<int32_t>(box_at - (da_at + 4));
            std::memcpy(b.data() + da_at, &bh, 4);
            std::memcpy(b.data() + da_at + 4, &brel, 4);
            std::memcpy(b.data() + da_at + 8, &bsz, 4);
            const float qw = 1.0f, hx = 2.5f, hy = 1.0f, hz = 0.5f;
            std::memcpy(b.data() + box_at + 24, &qw, 4);
            std::memcpy(b.data() + box_at + 28, &hx, 4);
            std::memcpy(b.data() + box_at + 32, &hy, 4);
            std::memcpy(b.data() + box_at + 36, &hz, 4);
        }},
        {&fake::t_current_transform, {}, nullptr},
    }));

    // Base_InertList: CurrentTransform + TagListComponent where ids has non-zero rel but count == 0
    add_game_template("Base_InertList", kBaseInertListGuid, fake::make_template("Base_InertList", {
        {&fake::t_current_transform, {}, nullptr},
        {&fake::t_tag_list_comp, {}, [](std::vector<uint8_t>& b, size_t at) {
            const int32_t stale_rel = 64;
            const uint32_t zero_cnt = 0;
            std::memcpy(b.data() + at, &stale_rel, 4);
            std::memcpy(b.data() + at + 4, &zero_cnt, 4);
        }},
    }));

    // Base_ZeroRel: CurrentTransform + TagListComponent where ids has rel == 0 and stale non-zero count == 5
    add_game_template("Base_ZeroRel", kBaseZeroRelGuid, fake::make_template("Base_ZeroRel", {
        {&fake::t_current_transform, {}, nullptr},
        {&fake::t_tag_list_comp, {}, [](std::vector<uint8_t>& b, size_t at) {
            const int32_t zero_rel = 0;
            const uint32_t stale_cnt = 5;
            std::memcpy(b.data() + at, &zero_rel, 4);
            std::memcpy(b.data() + at + 4, &stale_cnt, 4);
        }},
    }));

    // BootPatched_Donor: vanilla has maxHealth=100, boot patch in served_res has maxHealth=777 (and runtime store tweak adds 888)
    add_game_template("BootPatched_Donor", kBootPatchedDonorGuid, fake::make_template("BootPatched_Donor", {
        {&fake::t_current_transform, {}, nullptr},
        {&fake::t_destructible, {}, [](std::vector<uint8_t>& b, size_t at) {
            const uint32_t hp = 100;
            std::memcpy(b.data() + at, &hp, 4);
        }},
    }));
    {
        auto patched = std::make_unique<std::vector<uint8_t>>(fake::make_template("BootPatched_Donor", {
            {&fake::t_current_transform, {}, nullptr},
            {&fake::t_destructible, {}, [](std::vector<uint8_t>& b, size_t at) {
                const uint32_t hp = 777;
                std::memcpy(b.data() + at, &hp, 4);
            }},
        }));
        std::array<uint8_t, 16> g{};
        kc::guid_parse(kBootPatchedDonorGuid, g.data());
        // Re-point the template registry entry to the boot-patched resource as kiln.assets + gamedata_res do at world load.
        const uint32_t id = kc::fnv1a(g.data(), 16);
        auto it = greg(KILN_GD_TEMPLATES).by_id.find(id);
        if (it != greg(KILN_GD_TEMPLATES).by_id.end()) {
            greg(KILN_GD_TEMPLATES).entries[it->second].addr = reinterpret_cast<uintptr_t>(patched->data());
        }
        fake::served_res[{g, fake::t_template.hash}] = std::move(patched);
    }
}

void test_copy_components() {
    // Mutate Donor_Door.Destructible.maxHealth in live memory via store to prove store_originals isolates donor copy
    const GEntry* donor = greg(KILN_GD_TEMPLATES).lookup("Donor_Door");
    check(donor != nullptr, "setup: Donor_Door exists");
    {
        std::vector<std::string> errs;
        apply_value(11, 1, KILN_GD_TEMPLATES, *donor, "Destructible.maxHealth", 999, "mod tweak", &errs);
        after_changes();
        uint32_t live_hp = 0;
        check(errs.empty() && read_field(*donor, "Destructible.maxHealth", &live_hp) && live_hp == 999,
              "setup: live Donor_Door.Destructible.maxHealth tweaked to 999");
    }

    // 1. Copy Destructible + LogicGraphNodeComponent by donor name, override Destructible.maxHealth in fields
    const char* g1 = "20000000-0000-4000-8000-000000000001";
    KilnResult rc = KILN_ERR_INVALID_ARGUMENT;
    const auto r1 = define_tmpl({
        {"guid", g1}, {"name", "Clone_Copied_Door"}, {"base", "Base_Bare"},
        {"copyComponents", {{"Destructible", "Donor_Door"}, {"LogicGraphNodeComponent", "Donor_Door"}}},
        {"fields", {{"Destructible.maxHealth", 500}}},
    }, &rc);
    check(rc == KILN_OK && r1.value("ok", false), "copyComponents by donor name registers clone");
    const GEntry* e1 = greg(KILN_GD_TEMPLATES).lookup("Clone_Copied_Door");
    check(e1 != nullptr, "Clone_Copied_Door is in template registry");
    if (e1) {
        check(check_clone_room_zero(*e1), "Clone_Copied_Door preserves kCloneRoom zero tail and near_alloc_add");
        check(components_sorted(*e1), "Clone_Copied_Door component list is sorted by brief name");
        uint32_t hp = 0, s0 = 0, s1 = 0, s2 = 0, tid = 0;
        uint8_t dref[16]{}, ltype[16]{}, want_bare[16]{}, want_door_logic[16]{};
        kc::guid_parse(kBaseBareGuid, want_bare);
        kc::guid_parse(kDoorLogicTypeGuid, want_door_logic);
        check(read_field(*e1, "Destructible.maxHealth", &hp) && hp == 500,
              "fields override Destructible.maxHealth (500) applied AFTER copyComponents");
        check(read_str_field(*e1, "Destructible.tag") == "wood_wall",
              "copyComponents deep-copied Destructible.tag BlobString");
        check(read_field(*e1, "Destructible.stages[0]", &s0) && s0 == 10 &&
              read_field(*e1, "Destructible.stages[1]", &s1) && s1 == 20 &&
              read_field(*e1, "Destructible.stages[2]", &s2) && s2 == 30,
              "copyComponents deep-copied Destructible.stages BlobArray [10,20,30]");
        check(read_field(*e1, "Destructible.debrisRef", &dref) && std::memcmp(dref, want_bare, 16) == 0,
              "copyComponents copied Destructible.debrisRef GUID");
        check(read_field(*e1, "LogicGraphNodeComponent.type", &ltype) && std::memcmp(ltype, want_door_logic, 16) == 0 &&
              read_field(*e1, "LogicGraphNodeComponent.typeId.id", &tid) && tid == 0x176ac5deu,
              "copyComponents copied LogicGraphNodeComponent type + typeId");
    }

    // 2. Verify store_originals isolation (without field override, clone gets donor's original 250, not live tweaked 999)
    const char* g2 = "20000000-0000-4000-8000-000000000002";
    const auto r2 = define_tmpl({
        {"guid", g2}, {"name", "Clone_Copied_ByGuid"}, {"base", "Base_Bare"},
        {"copyComponents", {{"Destructible", kDonorDoorGuid}}},
    }, &rc);
    check(rc == KILN_OK && r2.value("ok", false), "copyComponents by donor GUID registers clone");
    if (const GEntry* e2 = greg(KILN_GD_TEMPLATES).lookup("Clone_Copied_ByGuid")) {
        uint32_t hp = 0;
        check(read_field(*e2, "Destructible.maxHealth", &hp) && hp == 250,
              "copyComponents reads donor's original bytes (250), not another mod's live tweak (999)");
    }

    // 3. Copy by 0x id
    donor = greg(KILN_GD_TEMPLATES).lookup("Donor_Door");
    check(donor != nullptr, "Donor_Door still in registry");
    char hex_donor[16];
    std::snprintf(hex_donor, sizeof hex_donor, "0x%08x", donor ? donor->id : 0u);
    const auto r3 = define_tmpl({
        {"guid", "20000000-0000-4000-8000-000000000003"}, {"name", "Clone_Copied_ByHex"}, {"base", "Base_Bare"},
        {"copyComponents", {{"Destructible", std::string(hex_donor)}}},
    }, &rc);
    check(rc == KILN_OK && r3.value("ok", false), "copyComponents by donor 0x id registers clone");

    // 4. Copy by item:<name>: waits while items registry is empty, registers once populated
    const char* g4 = "20000000-0000-4000-8000-000000000004";
    const auto r4_wait = define_tmpl({
        {"guid", g4}, {"name", "Clone_Copied_ByItem"}, {"base", "Base_Bare"},
        {"copyComponents", {{"Destructible", "item:Item_DonorDoor"}}},
    }, &rc);
    check(rc == KILN_OK && r4_wait.value("state", "") == "waiting",
          "copyComponents with item:<name> enters waiting state before items registry loads");
    // Redefining the waiting clone updates its copyComponents (remains "waiting" while item registry is absent),
    // whereas pending/registered redefinitions changing copyComponents report "redefined" (not "unchanged").
    const auto r4_redef = define_tmpl({
        {"guid", g4}, {"name", "Clone_Copied_ByItem"}, {"base", "Base_Bare"},
        {"copyComponents", {{"Destructible", "item:Item_DonorDoor"}, {"LogicGraphNodeComponent", "Donor_Door"}}},
    }, &rc);
    check(rc == KILN_OK && r4_redef.value("state", "") == "waiting",
          "redefining waiting clone keeps waiting state while item registry is still absent");
    {
        const uintptr_t saved_world = fake::world_ptr;
        fake::world_ptr = 0;
        const char* g_pend = "20000000-0000-4000-8000-000000000018";
        (void)define_tmpl({
            {"guid", g_pend}, {"name", "Clone_Pending_Redef"}, {"base", "Base_Bare"},
            {"copyComponents", {{"Destructible", "Donor_Door"}}},
        }, &rc);
        check(rc == KILN_OK, "pending clone defines cleanly before world load");
        const auto p_redef = define_tmpl({
            {"guid", g_pend}, {"name", "Clone_Pending_Redef"}, {"base", "Base_Bare"},
            {"copyComponents", {{"Destructible", "Donor_Door"}, {"LogicGraphNodeComponent", "Donor_Door"}}},
        }, &rc);
        check(rc == KILN_OK && p_redef.value("state", "") == "redefined",
              "redefining pending clone with changed copyComponents reports redefined (not unchanged)");
        fake::world_ptr = saved_world;
    }
    // Populate items registry with Item_DonorDoor placing Donor_Door, plus Item_NoPlaced placing zero GUID
    static uint8_t item_mem[32]{};
    static uint8_t empty_item_mem[32]{};
    kc::guid_parse(kDonorDoorGuid, item_mem);
    kc::Registry& items = kc::reg(KILN_CONTENT_ITEMS);
    kc::Field pf{};
    pf.path = "equipment.placedEntity", pf.offset = 0, pf.bytes = 16, pf.vt = KILN_CV_GUID;
    items.schema.fields.push_back(pf);
    kc::Entry ie{};
    ie.id = 42, ie.name = "Item_DonorDoor", ie.addr = reinterpret_cast<uintptr_t>(item_mem);
    items.entries.push_back(ie);
    kc::Entry ie_empty{};
    ie_empty.id = 43, ie_empty.name = "Item_NoPlaced", ie_empty.addr = reinterpret_cast<uintptr_t>(empty_item_mem);
    items.entries.push_back(ie_empty);
    clones_tick(3);  // step % 25 == 3 retries waiting clones
    const GEntry* e4 = greg(KILN_GD_TEMPLATES).lookup("Clone_Copied_ByItem");
    check(e4 != nullptr, "copyComponents with item:<name> registers on clones_tick once item exists");
    if (e4) {
        uint32_t tid = 0;
        check(read_str_field(*e4, "Destructible.tag") == "wood_wall", "item:<name> donor component deep-copied");
        check(read_field(*e4, "LogicGraphNodeComponent.typeId.id", &tid) && tid == 0x176ac5deu,
              "redefined waiting clone kept updated copyComponents");
    }

    // 4b. item:<name> placing all-zero GUID is refused immediately (not left waiting)
    const auto bad_zero_item = define_tmpl({
        {"guid", "20000000-0000-4000-8000-000000000017"}, {"name", "Bad_ItemNoPlaced"}, {"base", "Base_Bare"},
        {"copyComponents", {{"Destructible", "item:Item_NoPlaced"}}},
    }, &rc);
    check(rc != KILN_OK && bad_zero_item.value("state", "") == "error",
          "copyComponents with item:<name> placing zero GUID fails immediately instead of waiting");

    // 4c. Boot-patched donor (served_res) + runtime store override: copyComponents gets boot-patched bytes (777), not runtime (888)
    if (const GEntry* bp_donor = greg(KILN_GD_TEMPLATES).lookup("BootPatched_Donor")) {
        std::vector<std::string> errs;
        apply_value(11, 1, KILN_GD_TEMPLATES, *bp_donor, "Destructible.maxHealth", 888, "runtime mod", &errs);
        after_changes();
        const auto r_bp = define_tmpl({
            {"guid", "20000000-0000-4000-8000-000000000018"}, {"name", "Clone_BootPatchedDonor"}, {"base", "Base_Bare"},
            {"copyComponents", {{"Destructible", "BootPatched_Donor"}}},
        }, &rc);
        check(rc == KILN_OK && r_bp.value("ok", false), "copyComponents from boot-patched donor registers");
        if (const GEntry* e_bp = greg(KILN_GD_TEMPLATES).lookup("Clone_BootPatchedDonor")) {
            uint32_t hp = 0;
            check(read_field(*e_bp, "Destructible.maxHealth", &hp) && hp == 777,
                  "copyComponents preserves boot-patched donor value (777) while isolating runtime override (888)");
        }
    }

    // 5. Replacing an existing component + copyComponents runs BEFORE growArrays and fields
    const auto r5 = define_tmpl({
        {"guid", "20000000-0000-4000-8000-000000000005"}, {"name", "Clone_Replace_And_Grow"}, {"base", "Base_WithDestr"},
        {"copyComponents", {{"Destructible", "Donor_Door"}}},
        {"growArrays", {{"Destructible.stages", 5}}},
        {"fields", {{"Destructible.stages[4]", 99}}},
    }, &rc);
    check(rc == KILN_OK && r5.value("ok", false), "copyComponents replaces existing Destructible and feeds growArrays + fields");
    if (const GEntry* e5 = greg(KILN_GD_TEMPLATES).lookup("Clone_Replace_And_Grow")) {
        uint32_t s2 = 0, s3 = 0, s4 = 0;
        check(read_str_field(*e5, "Destructible.tag") == "wood_wall", "existing Destructible replaced by donor's");
        check(read_field(*e5, "Destructible.stages[2]", &s2) && s2 == 30 &&
              read_field(*e5, "Destructible.stages[3]", &s3) && s3 == 30 &&
              read_field(*e5, "Destructible.stages[4]", &s4) && s4 == 99,
              "growArrays extended copied stages (3 -> 5, last element 30 copied to [3]) and fields set [4]=99");
    }

    // 6. Full pipeline order: removeComponents -> addComponents -> copyComponents -> growArrays -> fields
    const auto r6 = define_tmpl({
        {"guid", "20000000-0000-4000-8000-000000000006"}, {"name", "Clone_Full_Order"}, {"base", "Base_WithDestr"},
        {"removeComponents", {"Destructible"}},
        {"addComponents", {"TagListComponent"}},
        {"copyComponents", {{"LogicGraphNodeComponent", "Donor_Door"}}},
        {"growArrays", {{"TagListComponent.ids", 2}}},
        {"fields", {{"TagListComponent.ids[0]", 7}, {"TagListComponent.ids[1]", 8}}},
    }, &rc);
    check(rc == KILN_OK && r6.value("ok", false), "remove -> add -> copy -> growArrays -> fields order works together");
    if (const GEntry* e6 = greg(KILN_GD_TEMPLATES).lookup("Clone_Full_Order")) {
        uint32_t id0 = 0, id1 = 0, hp = 0, tid = 0;
        check(!read_field(*e6, "Destructible.maxHealth", &hp), "removed Destructible is gone");
        check(read_field(*e6, "TagListComponent.ids[0]", &id0) && id0 == 7 &&
              read_field(*e6, "TagListComponent.ids[1]", &id1) && id1 == 8, "added TagListComponent grown and populated");
        check(read_field(*e6, "LogicGraphNodeComponent.typeId.id", &tid) && tid == 0x176ac5deu, "copied LogicGraphNodeComponent present");
    }

    // 7. Refusals
    const auto bad_donor = define_tmpl({
        {"guid", "20000000-0000-4000-8000-000000000010"}, {"name", "Bad_Donor"}, {"base", "Base_Bare"},
        {"copyComponents", {{"Destructible", "No_Such_Template"}}},
    }, &rc);
    check(rc != KILN_OK && bad_donor.value("error", "").find("No_Such_Template") != std::string::npos,
          "copyComponents refuses unknown donor template");
    check(std::count_if(kc::g_warned.begin(), kc::g_warned.end(), [](const std::string& line) {
              return line.find("clone Bad_Donor is not made:") != std::string::npos && line.find("No_Such_Template") != std::string::npos;
          }) == 1, "a refused template copy logs its name and reason once");

    const auto bad_missing = define_tmpl({
        {"guid", "20000000-0000-4000-8000-000000000011"}, {"name", "Bad_MissingComp"}, {"base", "Base_Bare"},
        {"copyComponents", {{"Destructible", "Base_Bare"}}},
    }, &rc);
    check(rc != KILN_OK && bad_missing.value("error", "").find("has no Destructible") != std::string::npos,
          "copyComponents refuses when donor lacks component");

    const auto bad_ct = define_tmpl({
        {"guid", "20000000-0000-4000-8000-000000000012"}, {"name", "Bad_CurrentTransform"}, {"base", "Base_Bare"},
        {"copyComponents", {{"CurrentTransform", "Donor_Door"}}},
    }, &rc);
    check(rc != KILN_OK && bad_ct.value("error", "").find("CurrentTransform") != std::string::npos,
          "copyComponents refuses CurrentTransform");

    const auto bad_actor = define_tmpl({
        {"guid", "20000000-0000-4000-8000-000000000013"}, {"name", "Bad_ActorEssential"}, {"base", "Base_Actor"},
        {"copyComponents", {{"Actor", "Base_Actor"}}},
    }, &rc);
    check(rc != KILN_OK && bad_actor.value("error", "").find("actor") != std::string::npos,
          "copyComponents refuses actor essential component on an actor clone");

    const char* self_guid = "20000000-0000-4000-8000-000000000014";
    const auto bad_self = define_tmpl({
        {"guid", self_guid}, {"name", "Bad_SelfCopy"}, {"base", "Base_WithDestr"},
        {"copyComponents", {{"Destructible", self_guid}}},
    }, &rc);
    check(rc != KILN_OK, "copyComponents refuses copying from clone's own GUID");

    const auto bad_shape = define_tmpl({
        {"guid", "20000000-0000-4000-8000-000000000015"}, {"name", "Bad_Shape"}, {"base", "Base_Bare"},
        {"copyComponents", {"Destructible"}},
    }, &rc);
    check(rc != KILN_OK && bad_shape.value("error", "").find("copyComponents") != std::string::npos,
          "copyComponents refuses non-object JSON");

    // Non-template section warns (ignored)
    {
        std::string rep;
        const KilnResult prc = clones_define(10, KILN_GD_PERKS,
            kc::gjson({{"guid", "20000000-0000-4000-8000-000000000016"}, {"name", "Perk_IgnoredCC"}, {"base", "Base_Perk"},
                       {"copyComponents", {{"Destructible", "Donor_Door"}}}}).dump(),
            false, "content/test.json", &rep);
        const auto pj = kc::gjson::parse(rep, nullptr, false);
        bool warned = false;
        if (pj.contains("warnings") && pj["warnings"].is_array())
            for (const auto& w : pj["warnings"])
                if (w.is_string() && w.get<std::string>().find("copyComponents is for templates") != std::string::npos) warned = true;
        (void)prc;
        check(warned, "copyComponents on non-template section emits warning note");
    }

    // 8. clones_export preserves copyComponents and growArrays verbatim
    const auto exported = clones_export(KILN_GD_TEMPLATES);
    bool found_export = false;
    for (const auto& entry : exported) {
        if (entry.value("name", "") == "Clone_Replace_And_Grow") {
            found_export = entry.contains("copyComponents") && entry["copyComponents"].value("Destructible", "") == "Donor_Door" &&
                           entry.contains("growArrays") && entry["growArrays"].value("Destructible.stages", 0) == 5;
        }
    }
    check(found_export, "clones_export preserves copyComponents and growArrays for content sync");
}

void test_logic_entity_type_clone() {
    KilnResult rc = KILN_ERR_INVALID_ARGUMENT;
    const char* g = "30000000-0000-4000-8000-000000000001";
    const auto r = define_tmpl({
        {"guid", g}, {"name", "Clone_Logic_Added"}, {"base", "Base_Bare"},
        {"addComponents", {"LogicGraphNodeComponent"}},
        {"fields", {{"LogicGraphNodeComponent.type", kDoorLogicTypeGuid}}},
    }, &rc);
    check(rc == KILN_OK && r.value("ok", false) && (!r.contains("warnings") || r["warnings"].empty()),
          "addComponents LogicGraphNodeComponent + fields.type succeeds with 0 warnings");
    const GEntry* e = greg(KILN_GD_TEMPLATES).lookup("Clone_Logic_Added");
    check(e != nullptr, "Clone_Logic_Added registered");
    if (e) {
        uint8_t got[16]{}, want[16]{};
        kc::guid_parse(kDoorLogicTypeGuid, want);
        uint32_t tid = 0;
        check(read_field(*e, "LogicGraphNodeComponent.type", &got) && std::memcmp(got, want, 16) == 0,
              "LogicGraphNodeComponent.type GUID written");
        check(read_field(*e, "LogicGraphNodeComponent.typeId.id", &tid) && tid == 0x176ac5deu,
              "LogicGraphNodeComponent.typeId.id auto-synced to FNV-1a(type GUID) == 0x176ac5de");

        // Content sync export: type exported, followed typeId.id NOT redundantly exported
        kc::gjson doc = kc::gjson::object();
        kc::gd_export(doc, KILN_CONTENT_EXPORT_GAMEDATA);
        bool exported_type = false, exported_tid = false;
        if (doc.contains("templates") && doc["templates"].contains(g)) {
            const auto& entry_doc = doc["templates"][g];
            exported_type = entry_doc.contains("LogicGraphNodeComponent.type");
            exported_tid = entry_doc.contains("LogicGraphNodeComponent.typeId.id") || entry_doc.contains("LogicGraphNodeComponent.typeId");
        }
        check(exported_type && !exported_tid,
              "gd_export exports LogicGraphNodeComponent.type and skips followed typeId (follow=true)");

        // Setting "none" clears BOTH type and typeId.id
        std::vector<std::string> errs;
        apply_value(11, 2, KILN_GD_TEMPLATES, *e, "LogicGraphNodeComponent.type", "none", "clear test", &errs);
        after_changes();
        const uint8_t zero16[16]{};
        check(errs.empty() && read_field(*e, "LogicGraphNodeComponent.type", &got) && std::memcmp(got, zero16, 16) == 0 &&
              read_field(*e, "LogicGraphNodeComponent.typeId.id", &tid) && tid == 0,
              "setting LogicGraphNodeComponent.type to \"none\" clears both type and typeId.id");

        // Resetting owner 11's layer drops BOTH type and typeId.id back to clone definition's values
        reset_path(11, KILN_GD_TEMPLATES, *e, "LogicGraphNodeComponent.type");
        after_changes();
        check(read_field(*e, "LogicGraphNodeComponent.type", &got) && std::memcmp(got, want, 16) == 0 &&
              read_field(*e, "LogicGraphNodeComponent.typeId.id", &tid) && tid == 0x176ac5deu,
              "reset_path on LogicGraphNodeComponent.type drops both type and followed typeId.id");

        // A GUID the game does not list is written with a warning (dev.33.33; refused before), and typeId.id follows it
        errs.clear();
        apply_value(11, 3, KILN_GD_TEMPLATES, *e, "LogicGraphNodeComponent.type", kUnknownLogicGuid, "bad logic", &errs);
        after_changes();
        uint8_t unknown[16] = {};
        kc::guid_parse(kUnknownLogicGuid, unknown);
        check(errs.empty() && read_field(*e, "LogicGraphNodeComponent.typeId.id", &tid) && tid == kc::fnv1a(unknown, 16),
              "an unlisted LogicEntityTypeDefinition GUID is written and typeId.id follows it");

        // {"reset": true} via apply_value drops both type and typeId.id
        errs.clear();
        apply_value(11, 4, KILN_GD_TEMPLATES, *e, "LogicGraphNodeComponent.type", "none", "set none", &errs);
        after_changes();
        apply_value(11, 5, KILN_GD_TEMPLATES, *e, "LogicGraphNodeComponent.type", kc::gjson({{"reset", true}}), "reset json", &errs);
        after_changes();
        check(errs.empty() && read_field(*e, "LogicGraphNodeComponent.type", &got) && std::memcmp(got, want, 16) == 0 &&
              read_field(*e, "LogicGraphNodeComponent.typeId.id", &tid) && tid == 0x176ac5deu,
              "apply_value {\"reset\": true} on LogicGraphNodeComponent.type reverts both type and typeId.id");
    }

    // A clone of a clone: the first names the id itself and keeps it; the second names only another reference, and its id follows
    const auto base = define_tmpl({
        {"guid", "30000000-0000-4000-8000-0000000000b1"}, {"name", "Clone_Logic_OwnId"}, {"base", "Base_Bare"},
        {"addComponents", {"LogicGraphNodeComponent"}},
        {"fields", {{"LogicGraphNodeComponent.typeId.id", 5}, {"LogicGraphNodeComponent.type", kLeverLogicTypeGuid}}},
    }, &rc);
    const bool based = rc == KILN_OK && base.value("ok", false);
    const auto derived = define_tmpl({
        {"guid", "30000000-0000-4000-8000-0000000000b2"}, {"name", "Clone_Logic_Derived"}, {"base", "Clone_Logic_OwnId"},
        {"fields", {{"LogicGraphNodeComponent.type", kDoorLogicTypeGuid}}},
    }, &rc);
    check(based && rc == KILN_OK && derived.value("ok", false), "a clone that names its own typeId, and a clone of it");
    const GEntry *own = greg(KILN_GD_TEMPLATES).lookup("Clone_Logic_OwnId"), *of_it = greg(KILN_GD_TEMPLATES).lookup("Clone_Logic_Derived");
    uint32_t own_id = 0, derived_id = 0;
    check(own && read_field(*own, "LogicGraphNodeComponent.typeId.id", &own_id) && own_id == 5, "the definition's own id stays");
    check(of_it && read_field(*of_it, "LogicGraphNodeComponent.typeId.id", &derived_id) && derived_id == 0x176ac5deu,
          "the id of the derived definition's own type: " + std::to_string(derived_id));

    // Non-LogicGraphNodeComponent struct with no sibling typeId succeeds safely on set and reset_path
    const auto r_noid = define_tmpl({
        {"guid", "30000000-0000-4000-8000-000000000002"}, {"name", "Clone_Logic_NoId"}, {"base", "Base_Bare"},
        {"addComponents", {"LogicNoIdComponent"}},
        {"fields", {{"LogicNoIdComponent.type", kDoorLogicTypeGuid}}},
    }, &rc);
    check(rc == KILN_OK && r_noid.value("ok", false), "struct with ObjectReference<LogicEntityTypeDefinition> type and no typeId succeeds");
    if (const GEntry* en = greg(KILN_GD_TEMPLATES).lookup("Clone_Logic_NoId")) {
        uint8_t got[16]{}, want[16]{};
        kc::guid_parse(kDoorLogicTypeGuid, want);
        check(read_field(*en, "LogicNoIdComponent.type", &got) && std::memcmp(got, want, 16) == 0,
              "LogicNoIdComponent.type written without crashing");
        reset_path(2, KILN_GD_TEMPLATES, *en, "LogicNoIdComponent.type");
        after_changes();
        const uint8_t zero16[16]{};
        check(read_field(*en, "LogicNoIdComponent.type", &got) && std::memcmp(got, zero16, 16) == 0,
              "reset_path on LogicNoIdComponent.type succeeds safely without sibling typeId");
    }

    // Non-LogicGraphNodeComponent struct with unrelated float typeId must NOT overwrite the float
    const auto r_fltid = define_tmpl({
        {"guid", "30000000-0000-4000-8000-000000000003"}, {"name", "Clone_Logic_FloatId"}, {"base", "Base_Bare"},
        {"addComponents", {"LogicFloatIdComponent"}},
        {"fields", {{"LogicFloatIdComponent.typeId", 3.5}, {"LogicFloatIdComponent.type", kDoorLogicTypeGuid}}},
    }, &rc);
    check(rc == KILN_OK && r_fltid.value("ok", false), "struct with float typeId succeeds");
    if (const GEntry* ef = greg(KILN_GD_TEMPLATES).lookup("Clone_Logic_FloatId")) {
        float tid_f = 0.0f;
        check(read_field(*ef, "LogicFloatIdComponent.typeId", &tid_f) && std::fabs(tid_f - 3.5f) < 1e-5f,
              "syncing LogicFloatIdComponent.type does NOT overwrite unrelated float sibling typeId");
    }

    // Typedef'd ObjectReference<LogicEntityTypeDefinition> + 3-deep wrapped typeId auto-syncs
    const auto r_td = define_tmpl({
        {"guid", "30000000-0000-4000-8000-000000000004"}, {"name", "Clone_Logic_Typedef"}, {"base", "Base_Bare"},
        {"addComponents", {"LogicTypedefComponent"}},
        {"fields", {{"LogicTypedefComponent.type", kDoorLogicTypeGuid}}},
    }, &rc);
    check(rc == KILN_OK && r_td.value("ok", false), "typedef LogicEntityTypeReference clone succeeds");
    if (const GEntry* et = greg(KILN_GD_TEMPLATES).lookup("Clone_Logic_Typedef")) {
        uint32_t tid = 0;
        check(read_field(*et, "LogicTypedefComponent.typeId.wrapped.id", &tid) && tid == 0x176ac5deu,
              "typedef LogicEntityTypeReference auto-syncs 3-deep wrapped sibling typeId");
    }
}

void test_empty_grow_arrays() {
    KilnResult rc = KILN_ERR_INVALID_ARGUMENT;

    // 1. Author a complete ColliderResourceComponent from scratch on an addComponents clone
    const auto r1 = define_tmpl({
        {"guid", "40000000-0000-4000-8000-000000000001"}, {"name", "Clone_Authored_Collider"}, {"base", "Base_Bare"},
        {"addComponents", {"ColliderResourceComponent"}},
        {"growArrays", {
            {"ColliderResourceComponent.colliders", 1},
            {"ColliderResourceComponent.colliders[0].dataArray", {{"count", 2}, {"type", "BoxColliderData"}}},
            {"ColliderResourceComponent.colliders[0].joltObjects", 1},
            {"ColliderResourceComponent.colliders[0].joltObjects[0].shapeIndexList", 2},
        }},
        {"fields", {
            {"ColliderResourceComponent.colliders[0].flags", 3},
            {"ColliderResourceComponent.colliders[0].dataArray[0].offset.y", 0.5},
            {"ColliderResourceComponent.colliders[0].dataArray[0].orientation.w", 1.0},
            {"ColliderResourceComponent.colliders[0].dataArray[0].shape.halfSize.x", 1.25},
            {"ColliderResourceComponent.colliders[0].dataArray[0].shape.halfSize.y", 0.5},
            {"ColliderResourceComponent.colliders[0].dataArray[0].shape.halfSize.z", 0.25},
            {"ColliderResourceComponent.colliders[0].dataArray[1].offset.y", 1.5},
            {"ColliderResourceComponent.colliders[0].dataArray[1].orientation.w", 1.0},
            {"ColliderResourceComponent.colliders[0].dataArray[1].shape.halfSize.x", 0.75},
            {"ColliderResourceComponent.colliders[0].joltObjects[0].hash", 305419896},
            {"ColliderResourceComponent.colliders[0].joltObjects[0].shapeIndexList[0]", 0},
            {"ColliderResourceComponent.colliders[0].joltObjects[0].shapeIndexList[1]", 1},
        }},
    }, &rc);
    check(rc == KILN_OK && r1.value("ok", false) && (!r1.contains("warnings") || r1["warnings"].empty()),
          "empty ColliderResourceComponent authored from scratch via ordered growArrays + fields with 0 warnings");
    if (const GEntry* e = greg(KILN_GD_TEMPLATES).lookup("Clone_Authored_Collider")) {
        check(check_clone_room_zero(*e), "Clone_Authored_Collider preserves kCloneRoom zero tail");
        uint32_t flags = 0, hash = 0;
        float y0 = 0, w0 = 0, hx0 = 0, y1 = 0, hx1 = 0;
        uint8_t idx0 = 99, idx1 = 99;
        check(read_field(*e, "ColliderResourceComponent.colliders[0].flags", &flags) && flags == 3, "colliders[0].flags == 3");
        check(read_field(*e, "ColliderResourceComponent.colliders[0].dataArray[0].offset.y", &y0) && std::fabs(y0 - 0.5f) < 1e-5f &&
              read_field(*e, "ColliderResourceComponent.colliders[0].dataArray[0].orientation.w", &w0) && std::fabs(w0 - 1.0f) < 1e-5f &&
              read_field(*e, "ColliderResourceComponent.colliders[0].dataArray[0].shape.halfSize.x", &hx0) && std::fabs(hx0 - 1.25f) < 1e-5f,
              "BoxColliderData[0] fields read back accurately");
        check(read_field(*e, "ColliderResourceComponent.colliders[0].dataArray[1].offset.y", &y1) && std::fabs(y1 - 1.5f) < 1e-5f &&
              read_field(*e, "ColliderResourceComponent.colliders[0].dataArray[1].shape.halfSize.x", &hx1) && std::fabs(hx1 - 0.75f) < 1e-5f,
              "BoxColliderData[1] independent payload fields read back accurately");
        check(read_field(*e, "ColliderResourceComponent.colliders[0].joltObjects[0].hash", &hash) && hash == 305419896u &&
              read_field(*e, "ColliderResourceComponent.colliders[0].joltObjects[0].shapeIndexList[0]", &idx0) && idx0 == 0 &&
              read_field(*e, "ColliderResourceComponent.colliders[0].joltObjects[0].shapeIndexList[1]", &idx1) && idx1 == 1,
              "joltObjects[0].hash and shapeIndexList[0..1] read back accurately");
    }

    // 2. Qualified variant type name ("keen::ecs::BoxColliderData") works
    const auto r2 = define_tmpl({
        {"guid", "40000000-0000-4000-8000-000000000002"}, {"name", "Clone_Qualified_Variant"}, {"base", "Base_Bare"},
        {"addComponents", {"ColliderResourceComponent"}},
        {"growArrays", {
            {"ColliderResourceComponent.colliders", 1},
            {"ColliderResourceComponent.colliders[0].dataArray", {{"count", 1}, {"type", "keen::ecs::BoxColliderData"}}},
        }},
    }, &rc);
    check(rc == KILN_OK && r2.value("ok", false), "qualified variant type name keen::ecs::BoxColliderData accepted");

    // 3. Existing non-empty integer growArrays still copies the last element (including variant payload)
    const auto r3 = define_tmpl({
        {"guid", "40000000-0000-4000-8000-000000000003"}, {"name", "Clone_NonEmpty_CopyLast"}, {"base", "Base_WithBox"},
        {"growArrays", {{"ColliderResourceComponent.colliders[0].dataArray", 3}}},
        {"fields", {{"ColliderResourceComponent.colliders[0].dataArray[2].shape.halfSize.x", 9.0}}},
    }, &rc);
    check(rc == KILN_OK && r3.value("ok", false), "non-empty variant list integer growArrays succeeds");
    if (const GEntry* e3 = greg(KILN_GD_TEMPLATES).lookup("Clone_NonEmpty_CopyLast")) {
        float hx0 = 0, hx1 = 0, hx2 = 0;
        check(read_field(*e3, "ColliderResourceComponent.colliders[0].dataArray[0].shape.halfSize.x", &hx0) && std::fabs(hx0 - 2.5f) < 1e-5f &&
              read_field(*e3, "ColliderResourceComponent.colliders[0].dataArray[1].shape.halfSize.x", &hx1) && std::fabs(hx1 - 2.5f) < 1e-5f &&
              read_field(*e3, "ColliderResourceComponent.colliders[0].dataArray[2].shape.halfSize.x", &hx2) && std::fabs(hx2 - 9.0f) < 1e-5f,
              "non-empty integer growArrays copies last element (2.5 -> [1]) with independent payload ([2] = 9.0)");
    }

    // 4. Non-empty variant list grown with {"count": 2, "type": "SphereColliderData"} preserves [0] and appends zeroed Sphere
    const auto r4 = define_tmpl({
        {"guid", "40000000-0000-4000-8000-000000000004"}, {"name", "Clone_Mixed_Variants"}, {"base", "Base_WithBox"},
        {"growArrays", {{"ColliderResourceComponent.colliders[0].dataArray", {{"count", 2}, {"type", "SphereColliderData"}}}}},
        {"fields", {{"ColliderResourceComponent.colliders[0].dataArray[1].radius", 1.75}}},
    }, &rc);
    check(rc == KILN_OK && r4.value("ok", false), "non-empty variant list with explicit type appends zeroed derived type");
    if (const GEntry* e4 = greg(KILN_GD_TEMPLATES).lookup("Clone_Mixed_Variants")) {
        float hx0 = 0, rad1 = 0;
        check(read_field(*e4, "ColliderResourceComponent.colliders[0].dataArray[0].shape.halfSize.x", &hx0) && std::fabs(hx0 - 2.5f) < 1e-5f &&
              read_field(*e4, "ColliderResourceComponent.colliders[0].dataArray[1].radius", &rad1) && std::fabs(rad1 - 1.75f) < 1e-5f,
              "mixed variant list preserves Box[0] (2.5) and appends Sphere[1] (1.75)");
    }

    // 5. Empty list with non-zero rel and count==0 is seeded cleanly
    const auto r5 = define_tmpl({
        {"guid", "40000000-0000-4000-8000-000000000005"}, {"name", "Clone_InertList"}, {"base", "Base_InertList"},
        {"growArrays", {{"TagListComponent.ids", 2}}},
        {"fields", {{"TagListComponent.ids[0]", 11}, {"TagListComponent.ids[1]", 22}}},
    }, &rc);
    check(rc == KILN_OK && r5.value("ok", false), "empty list with stale non-zero rel and count==0 is seeded cleanly");
    if (const GEntry* e5 = greg(KILN_GD_TEMPLATES).lookup("Clone_InertList")) {
        uint32_t a = 0, b = 0;
        check(read_field(*e5, "TagListComponent.ids[0]", &a) && a == 11 &&
              read_field(*e5, "TagListComponent.ids[1]", &b) && b == 22, "seeded inert list holds [11, 22]");
    }

    // 6. Refusals
    const auto bad_empty_var = define_tmpl({
        {"guid", "40000000-0000-4000-8000-000000000010"}, {"name", "Bad_EmptyVar_Int"}, {"base", "Base_Bare"},
        {"addComponents", {"ColliderResourceComponent"}},
        {"growArrays", {
            {"ColliderResourceComponent.colliders", 1},
            {"ColliderResourceComponent.colliders[0].dataArray", 1},
        }},
    }, &rc);
    check(rc != KILN_OK && bad_empty_var.value("error", "").find("type") != std::string::npos,
          "empty variant list with plain integer refused, asking for {\"count\", \"type\"}");

    const auto bad_unknown_type = define_tmpl({
        {"guid", "40000000-0000-4000-8000-000000000011"}, {"name", "Bad_UnknownType"}, {"base", "Base_Bare"},
        {"addComponents", {"ColliderResourceComponent"}},
        {"growArrays", {
            {"ColliderResourceComponent.colliders", 1},
            {"ColliderResourceComponent.colliders[0].dataArray", {{"count", 1}, {"type", "NoSuchShape"}}},
        }},
    }, &rc);
    check(rc != KILN_OK && bad_unknown_type.value("error", "").find("NoSuchShape") != std::string::npos,
          "unknown variant type refused");

    const auto bad_unrelated = define_tmpl({
        {"guid", "40000000-0000-4000-8000-000000000012"}, {"name", "Bad_UnrelatedType"}, {"base", "Base_Bare"},
        {"addComponents", {"ColliderResourceComponent"}},
        {"growArrays", {
            {"ColliderResourceComponent.colliders", 1},
            {"ColliderResourceComponent.colliders[0].dataArray", {{"count", 1}, {"type", "UnrelatedStruct"}}},
        }},
    }, &rc);
    check(rc != KILN_OK && bad_unrelated.value("error", "").find("does not derive") != std::string::npos,
          "unrelated struct not deriving from ColliderData refused");

    const auto bad_type_on_struct = define_tmpl({
        {"guid", "40000000-0000-4000-8000-000000000013"}, {"name", "Bad_TypeOnStruct"}, {"base", "Base_Bare"},
        {"addComponents", {"ColliderResourceComponent"}},
        {"growArrays", {
            {"ColliderResourceComponent.colliders", {{"count", 1}, {"type", "ColliderResourceData"}}},
        }},
    }, &rc);
    check(rc != KILN_OK && bad_type_on_struct.value("error", "").find("variant") != std::string::npos,
          "\"type\" on non-variant list refused");

    const auto bad_unsafe = define_tmpl({
        {"guid", "40000000-0000-4000-8000-000000000014"}, {"name", "Bad_UnsafeZeroInit"}, {"base", "Base_InertList"},
        {"growArrays", {{"TagListComponent.unsafeItems", 1}}},
    }, &rc);
    check(rc != KILN_OK && bad_unsafe.value("error", "").find("zero-initialize") != std::string::npos,
          "empty list of non-zero-init-safe struct refused");

    const auto bad_count = define_tmpl({
        {"guid", "40000000-0000-4000-8000-000000000015"}, {"name", "Bad_Count"}, {"base", "Base_InertList"},
        {"growArrays", {{"TagListComponent.ids", 65}}},
    }, &rc);
    check(rc != KILN_OK, "count > 64 refused");

    const auto bad_extra_key = define_tmpl({
        {"guid", "40000000-0000-4000-8000-000000000016"}, {"name", "Bad_ExtraKey"}, {"base", "Base_InertList"},
        {"growArrays", {{"TagListComponent.ids", {{"count", 1}, {"extra", 2}}}}},
    }, &rc);
    check(rc != KILN_OK && bad_extra_key.value("error", "").find("extra") != std::string::npos,
          "unknown key in growArrays object refused");

    // 7. Empty list with rel == 0 and stale non-zero count is seeded cleanly (matching blob_array semantics)
    const auto r_zrel = define_tmpl({
        {"guid", "40000000-0000-4000-8000-000000000017"}, {"name", "Clone_ZeroRelNonZeroCount"}, {"base", "Base_ZeroRel"},
        {"growArrays", {{"TagListComponent.ids", 2}}},
        {"fields", {{"TagListComponent.ids[0]", 41}, {"TagListComponent.ids[1]", 42}}},
    }, &rc);
    check(rc == KILN_OK && r_zrel.value("ok", false), "rel == 0 with non-zero count is seeded cleanly");
    if (const GEntry* ez = greg(KILN_GD_TEMPLATES).lookup("Clone_ZeroRelNonZeroCount")) {
        uint32_t a = 0, b = 0;
        check(read_field(*ez, "TagListComponent.ids[0]", &a) && a == 41 &&
              read_field(*ez, "TagListComponent.ids[1]", &b) && b == 42,
              "rel == 0 list seeded holds [41, 42]");
    }

    // 8. Nested growArrays after shallow parent array duplication
    const auto r_nested = define_tmpl({
        {"guid", "40000000-0000-4000-8000-000000000018"}, {"name", "Clone_NestedAfterParentGrow"}, {"base", "Base_WithBox"},
        {"growArrays", {
            {"ColliderResourceComponent.colliders", 2},
            {"ColliderResourceComponent.colliders[1].dataArray", {{"count", 2}, {"type", "SphereColliderData"}}},
        }},
        {"fields", {{"ColliderResourceComponent.colliders[1].dataArray[1].radius", 3.25}}},
    }, &rc);
    check(rc == KILN_OK && r_nested.value("ok", false), "nested growArrays after shallow parent growth succeeds");
    if (const GEntry* en = greg(KILN_GD_TEMPLATES).lookup("Clone_NestedAfterParentGrow")) {
        float hx0 = 0, rad11 = 0;
        check(read_field(*en, "ColliderResourceComponent.colliders[0].dataArray[0].shape.halfSize.x", &hx0) && std::fabs(hx0 - 2.5f) < 1e-5f &&
              read_field(*en, "ColliderResourceComponent.colliders[1].dataArray[1].radius", &rad11) && std::fabs(rad11 - 3.25f) < 1e-5f,
              "colliders[0] keeps Box(2.5) and colliders[1].dataArray[1] gets independent Sphere(3.25)");
    }

    // 9. parse_definition rejects empty path key in growArrays immediately (even with no world loaded)
    {
        const uintptr_t saved_world = fake::world_ptr;
        fake::world_ptr = 0;
        const auto bad_empty_key = define_tmpl({
            {"guid", "40000000-0000-4000-8000-000000000019"}, {"name", "Bad_EmptyGrowKey"}, {"base", "Base_Bare"},
            {"growArrays", {{"", 2}}},
        }, &rc);
        fake::world_ptr = saved_world;
        check(rc != KILN_OK, "parse_definition refuses empty key in growArrays before world load");
    }

    // 10. clones_export preserves typed growArrays object verbatim
    {
        const auto exported = clones_export(KILN_GD_TEMPLATES);
        bool ok_typed = false;
        for (const auto& entry : exported) {
            if (entry.value("name", "") == "Clone_Authored_Collider" && entry.contains("growArrays")) {
                const auto& ga = entry["growArrays"];
                ok_typed = ga.contains("ColliderResourceComponent.colliders[0].dataArray") &&
                           ga["ColliderResourceComponent.colliders[0].dataArray"].value("count", 0) == 2 &&
                           ga["ColliderResourceComponent.colliders[0].dataArray"].value("type", "") == "BoxColliderData";
            }
        }
        check(ok_typed, "clones_export preserves typed growArrays {\"count\", \"type\"} for content sync");
    }
}

void test_forward_template_refs() {
    // kiln#198: a cloned seedling stage defined before its cloned harvest stage in the same templates.add batch (or in two
    // subsequent live definitions) resolves its TemplateReference (Destructible.debrisRef) once the target stage registers.
    const char* g_seed = "50000000-0000-4000-8000-000000000001";
    const char* g_harv = "50000000-0000-4000-8000-000000000002";
    const kc::gjson pack = kc::gjson::array({
        {{"guid", g_seed}, {"name", "Forward_Seedling"}, {"base", "Base_WithDestr"},
         {"copyComponents", {{"Destructible", "Donor_Door"}}},
         {"fields", {{"Destructible.debrisRef", "Forward_Harvest"}}}},
        {{"guid", g_harv}, {"name", "Forward_Harvest"}, {"base", "Base_Bare"}},
    });
    kc::ApplyResult res;
    kc::gd::gd_pack_add(10, KILN_GD_TEMPLATES, pack, "nightcrops/content/plants.json", &res);
    check(res.applied == 2 && res.errors.empty() && res.warnings.empty(),
          "gd_pack_add defining Forward_Seedling before Forward_Harvest succeeds with 0 warnings");
    const GEntry* e_seed = greg(KILN_GD_TEMPLATES).lookup("Forward_Seedling");
    check(e_seed != nullptr, "Forward_Seedling is registered");
    if (e_seed) {
        uint8_t got[16]{}, want[16]{};
        kc::guid_parse(g_harv, want);
        check(read_field(*e_seed, "Destructible.debrisRef", &got) && std::memcmp(got, want, 16) == 0,
              "Forward_Seedling.Destructible.debrisRef resolves to Forward_Harvest's GUID");
    }

    // Sequential live definitions: first clone warns while target is absent; once target registers, earlier clone heals and clears warnings.
    const char* g_seq_a = "50000000-0000-4000-8000-000000000003";
    const char* g_seq_b = "50000000-0000-4000-8000-000000000004";
    KilnResult rc = KILN_ERR_INVALID_ARGUMENT;
    const auto ra = define_tmpl({
        {"guid", g_seq_a}, {"name", "Seq_Seedling"}, {"base", "Base_WithDestr"},
        {"copyComponents", {{"Destructible", "Donor_Door"}}},
        {"fields", {{"Destructible.debrisRef", "Seq_Harvest"}}},
    }, &rc);
    check(rc == KILN_OK && ra.contains("warnings") && !ra["warnings"].empty(),
          "first live define warns once while forward target is absent");
    define_tmpl({
        {"guid", g_seq_b}, {"name", "Seq_Harvest"}, {"base", "Base_Bare"},
    }, &rc);
    check(rc == KILN_OK, "second live define registers Seq_Harvest");
    if (const GEntry* ea = greg(KILN_GD_TEMPLATES).lookup("Seq_Seedling")) {
        uint8_t got[16]{}, want[16]{};
        kc::guid_parse(g_seq_b, want);
        check(read_field(*ea, "Destructible.debrisRef", &got) && std::memcmp(got, want, 16) == 0,
              "Seq_Seedling.Destructible.debrisRef resolves once Seq_Harvest registers");
    }
    const auto defs = kc::gjson::parse(clones_json(), nullptr, false);
    bool cleared = false;
    if (defs.is_array()) {
        for (const auto& entry : defs)
            if (entry.value("name", "") == "Seq_Seedling") cleared = !entry.contains("warnings") || entry["warnings"].empty();
    }
    check(cleared, "Seq_Seedling warnings cleared after forward reference resolved");
}

// The component types of a registered clone, in its order.
std::vector<std::string> component_briefs(const GEntry& e) {
    uintptr_t data = 0;
    uint32_t count = 0;
    std::vector<std::string> out;
    if (!blob_array(e.addr + 8, &data, &count)) return out;
    for (uint32_t i = 0; i < count; ++i) {
        uint32_t h = 0, sz = 0;
        uintptr_t p = 0;
        const TType* t = blob_variant(data + i * 12, &h, &p, &sz) ? type_hash(h) : nullptr;
        out.push_back(t ? t->brief : "?");
    }
    return out;
}

// A stand-in for a placed thing of a missing mod: the recorded components on the game's base, under the thing's own GUID.
void test_missing_thing_stand_in() {
    const std::vector<std::string> recorded = {"CurrentTransform", "TagListComponent"};
    const auto stand_in = [&](const char* guid, const char* name) {
        return kc::gjson({{"guid", guid}, {"name", name}, {"base", "Base_WithDestr"},
                          {"placeholder", {{"mod", "gone"}, {"components", recorded}}}});
    };
    const auto own = [](const char* guid, const char* name) {
        return kc::gjson({{"guid", guid}, {"name", name}, {"base", "Base_WithDestr"}});
    };
    const auto define_as = [](KilnOwner owner, const kc::gjson& def) {
        std::string rep;
        clones_define(owner, KILN_GD_TEMPLATES, def.dump(), false, "test", &rep);
        return kc::gjson::parse(rep, nullptr, false);
    };
    const auto entry = [](const char* guid) {
        uint8_t g[16];
        kc::guid_parse(guid, g);
        return greg(KILN_GD_TEMPLATES).get(kc::fnv1a(g, 16));
    };

    const char* gone = "80000000-0000-4000-8000-000000000001";
    kc::gjson r = define_as(30, stand_in(gone, "gone.chest"));
    check(r.value("ok", false) && r.value("state", "") == "placeholder", "a stand-in registers: " + r.dump());
    check(entry(gone) && component_briefs(*entry(gone)) == recorded, "with exactly the recorded components, none of the base's others");
    check(r["entry"]["definition"].value("removeComponents", kc::gjson::array()) == kc::gjson({"Destructible"}),
          "and its definition says so for clients: " + r.dump());

    // the mod comes back while the game runs: what stands there was built from the stand-in, which stays
    r = define_as(11, own(gone, "gone.chest"));
    check(r.value("ok", false) && r.value("state", "") == "placeholder", "a later definition waits for the next start: " + r.dump());
    check(entry(gone) && component_briefs(*entry(gone)) == recorded, "nothing is swapped under what stands in the world");

    // a definition its mod's error refused is not in the game: the stand-in takes its place
    const char* refused = "80000000-0000-4000-8000-000000000002";
    kc::gjson bad = own(refused, "gone.refused");
    bad["addComponents"] = {"NoSuchComponent"};
    r = define_as(11, bad);
    check(!r.value("ok", true), "setup: the mod's definition is refused");
    r = define_as(30, stand_in(refused, "gone.refused"));
    check(r.value("ok", false) && r.value("state", "") == "placeholder" && entry(refused) && component_briefs(*entry(refused)) == recorded,
          "a refused definition counts as missing: " + r.dump());

    // one the mod defines itself needs none
    const char* there = "80000000-0000-4000-8000-000000000003";
    define_as(11, own(there, "here.chest"));
    r = define_as(30, stand_in(there, "here.chest"));
    check(r.value("state", "") == "defined" && entry(there) && component_briefs(*entry(there)).size() == 2 &&
          component_briefs(*entry(there))[1] == "Destructible", "the mod's own stays as it is: " + r.dump());

    // the last places of the template table are left to mods that are loaded
    const uint64_t count = fake::tstorage.count;
    fake::tstorage.count = fake::tstorage.cap - kStandInReserve;
    const char* full = "80000000-0000-4000-8000-000000000004";
    r = define_as(30, stand_in(full, "gone.full"));
    check(!r.value("ok", true) && r.value("error", "").find("kept for mods that are loaded") != std::string::npos,
          "no stand-in takes a reserved place: " + r.dump());
    r = define_as(11, own("80000000-0000-4000-8000-000000000005", "here.late"));
    check(r.value("ok", false), "a loaded mod's definition does: " + r.dump());
    // the room is kept for just this: the refused stand-in is not in the game, so nothing keeps its own mod out
    kc::gjson late = own(full, "gone.full");
    late["base"] = "Base_Bare";  // (the mod may build it on another template than the record says)
    r = define_as(11, late);
    check(r.value("ok", false) && r.value("state", "") == "restored" && entry(full) &&
          component_briefs(*entry(full)) == std::vector<std::string>{"CurrentTransform"}, "so does the refused stand-in's own mod: " + r.dump());

    // a table with no place at all refuses the mod's own, and the stand-in for it with it: the mod's definition stays, so the
    // next place (a world loaded again has the larger table) is for that one
    const char* waits = "80000000-0000-4000-8000-000000000008";
    fake::tstorage.count = fake::tstorage.cap;
    r = define_as(11, own(waits, "here.waits"));
    check(!r.value("ok", true) && r.value("error", "").find("table is full") != std::string::npos, "setup: a full table refuses it: " + r.dump());
    r = define_as(30, stand_in(waits, "here.waits"));
    check(!r.value("ok", true) && r.value("error", "").find("kept for mods that are loaded") != std::string::npos,
          "and the stand-in for it: " + r.dump());
    fake::tstorage.count = count;
    r = define_as(11, own(waits, "here.waits"));
    check(r.value("ok", false) && r.value("state", "") == "unchanged" && entry(waits) && component_briefs(*entry(waits)).size() == 2,
          "the stand-in did not take the place of the mod's definition: " + r.dump());

    // a component the base has not got starts as zeros: a scale and a rotation of zeros would show nothing
    const char* scaled = "80000000-0000-4000-8000-000000000006";
    kc::gjson with = stand_in(scaled, "gone.scaled");
    with["placeholder"]["components"] = {"CurrentTransform", "ScaleComponent", "VfxComponent"};
    r = define_as(30, with);
    float scale = 0, w = 0, x = 1;
    check(r.value("ok", false) && entry(scaled) && read_field(*entry(scaled), "ScaleComponent.uniformScale", &scale) && scale == 1 &&
          read_field(*entry(scaled), "VfxComponent.attachmentOffset.orientationOffset.w", &w) && w == 1 &&
          read_field(*entry(scaled), "VfxComponent.attachmentOffset.orientationOffset.x", &x) && x == 0,
          "an added component has a scale of 1 and no rotation: " + r.dump());
    check(r["entry"]["definition"].value("fields", kc::gjson::object()).value("ScaleComponent.uniformScale", 0) == 1, "clients get the same: " + r.dump());
    const char* plain = "80000000-0000-4000-8000-000000000007";
    r = define_as(30, stand_in(plain, "gone.plain"));
    check(r.value("ok", false) && !r["entry"]["definition"].contains("fields"), "one without them gets no fields of Kiln's: " + r.dump());
}

void test_blocks_owner_base_resolution_and_remove_components() {
    // Register blocks:<mod> and blocks:<mod>:kind:<plan> owners (matching Kiln.Blocks BlockJson / KindApply).
    fake::owner_labels[20] = "blocks:living-larder";
    fake::owner_labels[21] = "blocks:living-larder:kind:chest";

    // 1. blocks:<mod> clone with "base": "item:Item_DonorDoor" resolves FrontEndEntry.base to root game template GUID
    //    and reports mod == "living-larder", what == "a block".
    const char* g_icebox = "60000000-0000-4000-8000-000000000001";
    const char* g_child = "60000000-0000-4000-8000-000000000002";
    std::string rep;
    const KilnResult rc1 = clones_define(20, KILN_GD_TEMPLATES,
        kc::gjson({{"guid", g_icebox}, {"name", "living-larder.icebox.prop"}, {"base", "item:Item_DonorDoor"}}).dump(),
        false, "blocks/icebox.json", &rep);
    check(rc1 == KILN_OK && kc::gjson::parse(rep, nullptr, false).value("ok", false),
          "blocks:<mod> template clone with item:<name> base registers cleanly");

    // 2. Kind-plan owner clone chaining off another clone resolves all the way to the root game template GUID.
    const KilnResult rc2 = clones_define(21, KILN_GD_TEMPLATES,
        kc::gjson({{"guid", g_child}, {"name", "living-larder.cold-chest.prop"}, {"base", "living-larder.icebox.prop"}}).dump(),
        false, "blocks/kind.json", &rep);
    check(rc2 == KILN_OK && kc::gjson::parse(rep, nullptr, false).value("ok", false),
          "blocks:<mod>:kind:<plan> clone chaining off another clone registers cleanly");

    std::string want_donor = kDonorDoorGuid;
    for (char& c : want_donor) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    const auto entries = kc::clones_front_end_entries();
    bool saw_icebox = false, saw_child = false;
    for (const auto& fe : entries) {
        if (fe.name == "living-larder.icebox.prop") {
            saw_icebox = fe.mod == "living-larder" && fe.base == want_donor && fe.what == "a block";
        }
        if (fe.name == "living-larder.cold-chest.prop") {
            saw_child = fe.mod == "living-larder" && fe.base == want_donor && fe.what == "a block";
        }
    }
    check(saw_icebox, "clones_front_end_entries exposes blocks:<mod> clone with resolved root game GUID base");
    check(saw_child, "clones_front_end_entries exposes blocks:<mod>:kind:<plan> chained clone with resolved root game GUID base");

    // 3. removeComponents: valid ECS component absent from base is skipped (no-op), while unknown names & CurrentTransform are still refused.
    KilnResult rc = KILN_ERR_INVALID_ARGUMENT;
    const auto rm_absent = define_tmpl({
        {"guid", "60000000-0000-4000-8000-000000000003"}, {"name", "Clone_RemoveAbsentValid"}, {"base", "Base_Bare"},
        {"removeComponents", {"Destructible"}},
    }, &rc);
    check(rc == KILN_OK && rm_absent.value("ok", false),
          "removeComponents skips a valid ECS component absent from the base template");

    const auto rm_unknown = define_tmpl({
        {"guid", "60000000-0000-4000-8000-000000000004"}, {"name", "Clone_RemoveUnknown"}, {"base", "Base_Bare"},
        {"removeComponents", {"NotARealComponent"}},
    }, &rc);
    check(rc != KILN_OK && !rm_unknown.value("ok", false),
          "removeComponents still refuses an unknown component name");

    const auto rm_ct = define_tmpl({
        {"guid", "60000000-0000-4000-8000-000000000005"}, {"name", "Clone_RemoveCT"}, {"base", "Base_Bare"},
        {"removeComponents", {"CurrentTransform"}},
    }, &rc);
    check(rc != KILN_OK && rm_ct.value("error", "").find("CurrentTransform") != std::string::npos,
          "removeComponents still refuses CurrentTransform");

    // 4. addComponents + fields works identically whether the component is absent from the base or already present on the base.
    const auto add_absent = define_tmpl({
        {"guid", "60000000-0000-4000-8000-000000000006"}, {"name", "Clone_AddWhenAbsent"}, {"base", "Base_Bare"},
        {"addComponents", {"Destructible"}},
        {"fields", {{"Destructible.maxHealth", 56}}},
    }, &rc);
    check(rc == KILN_OK && add_absent.value("ok", false), "addComponents + fields works when base lacks the component");
    if (const GEntry* e = greg(KILN_GD_TEMPLATES).lookup("Clone_AddWhenAbsent")) {
        uint32_t hp = 0;
        check(read_field(*e, "Destructible.maxHealth", &hp) && hp == 56, "added component field holds 56");
    }

    const auto add_present = define_tmpl({
        {"guid", "60000000-0000-4000-8000-000000000007"}, {"name", "Clone_AddWhenPresent"}, {"base", "Base_WithDestr"},
        {"addComponents", {"Destructible"}},
        {"fields", {{"Destructible.maxHealth", 56}}},
    }, &rc);
    check(rc == KILN_OK && add_present.value("ok", false), "addComponents + fields works when base already has the component");
    if (const GEntry* e = greg(KILN_GD_TEMPLATES).lookup("Clone_AddWhenPresent")) {
        uint32_t hp = 0;
        check(read_field(*e, "Destructible.maxHealth", &hp) && hp == 56, "existing component field overridden to 56");
    }
}

void test_span_arena_runtime_clone_refusal() {
    std::printf("-- test_span_arena_runtime_clone_refusal (#272)\n");
    const uint64_t reg_before = fake::tstorage.count;
    kc::gd::span_arena::runtime_bridge().prepare.store(
        [](uintptr_t, uintptr_t, std::string* err) -> bool {
            if (err) *err = "the world's template span arena is full (340000 of 340000, needs up to 240)";
            return false;
        },
        std::memory_order_release);

    KilnResult rc = KILN_OK;
    const auto refused = define_tmpl({
        {"guid", "60000000-0000-4000-8000-000000000008"}, {"name", "Clone_SpanArenaFull"}, {"base", "Base_Bare"},
    }, &rc);
    check(!refused.value("ok", true) &&
              refused.value("error", "").find("template span arena is full") != std::string::npos,
          "runtime clone refuses cleanly when span arena has no headroom: " + refused.dump());
    check(fake::tstorage.count == reg_before, "RegisterTemplateInfo is not called when span headroom check fails");

    kc::gd::span_arena::runtime_bridge().prepare.store(nullptr, std::memory_order_release);
    const auto allowed = define_tmpl({
        {"guid", "60000000-0000-4000-8000-000000000008"}, {"name", "Clone_SpanArenaFull"}, {"base", "Base_Bare"},
    }, &rc);
    check(rc == KILN_OK && allowed.value("ok", false), "same runtime clone registers once span headroom is available");
    check(fake::tstorage.count == reg_before + 1, "RegisterTemplateInfo runs once headroom is restored");
}

// A mod's override of a clone's resource, put before the clone is made: the clone is what that mod serves, and its block, which has
// no spare room of Kiln's at its end, is not handed out as free memory.
void test_clone_with_an_override_waiting() {
    std::printf("-- test_clone_with_an_override_waiting\n");
    const char* guid = "60000000-0000-4000-8000-000000000009";
    std::array<uint8_t, 16> g{};
    kc::guid_parse(guid, g.data());
    auto& over = fake::override_res[{g, fake::t_template.hash}] = fake::make_template("By_Another_Mod", {{&fake::t_current_transform, {}, nullptr}});
    const std::vector<uint8_t> before = over;
    check(over.size() < kCloneRoom, "setup: the override is smaller than a clone's spare room");
    fake::last_near_room_addr = 0, fake::last_near_room_size = 0;
    KilnResult rc = KILN_OK;
    const auto r = define_tmpl({{"guid", guid}, {"name", "Clone_Overridden"}, {"base", "Base_Bare"}}, &rc);
    const GEntry* e = greg(KILN_GD_TEMPLATES).lookup("Clone_Overridden");
    check(rc == KILN_OK && r.value("ok", false) && e && e->addr == reinterpret_cast<uintptr_t>(over.data()), "the clone is the other mod's override: " + r.dump());
    check(!fake::last_near_room_addr && !fake::last_near_room_size && over == before, "and nothing of that override's block is free room");
}

// ---- several worlds of one process ----------------------------------------------------------------------------------------------------
using ResKey = std::pair<std::array<uint8_t, 16>, uint32_t>;
ResKey res_key(const char* guid, const TType& t) {
    ResKey k{{}, t.hash};
    kc::guid_parse(guid, k.first.data());
    return k;
}
uint32_t id_of(const char* guid) { return kc::fnv1a(res_key(guid, fake::t_perk).first.data(), 16); }
uintptr_t served_at(const char* guid, const TType& t) { return res_data(res_key(guid, t).first.data(), t.hash); }

// Another mod's override comes and goes. kiln.assets frees no bytes it served, so the ones that went stay readable.
void drop_override(const char* guid, const TType& t) {
    static std::vector<decltype(fake::override_res)::node_type> gone;
    if (auto n = fake::override_res.extract(res_key(guid, t))) gone.push_back(std::move(n));
}
std::vector<uint8_t>& put_override(const char* guid, const TType& t, std::vector<uint8_t> bytes) {
    drop_override(guid, t);
    return fake::override_res[res_key(guid, t)] = std::move(bytes);
}

// The world ends (every changed byte goes back, content.cpp world_reset) and the next one begins: the game's own start reads what is served
// now into its registries, and build_sections lists the same.
void next_world_listed() {
    for (auto& [addr, s] : fake::slots) std::memcpy(reinterpret_cast<void*>(addr), s.original, s.n);
    fake::slots.clear();
    changes_world_reset();
    clones_world_reset();
    fake::infos.clear();
    fake::perk_map = std::make_unique<fake::GameMap>();
    fake::sequence_map = std::make_unique<fake::GameMap>();
    g_perk_maps.push_back({fake::world_ptr, fake::perk_map->at()});
    g_seq_maps.push_back({fake::world_ptr, fake::sequence_map->at()});
    const struct { uint32_t section; const TType *entry, *resource; const char* name; } lists[] = {
        {KILN_GD_TEMPLATES, &fake::t_template, &fake::t_template, "name"},
        {KILN_GD_PERKS, &fake::t_perk, &fake::t_perk, "debugName"},
        {KILN_GD_SEQUENCES, &fake::t_sub_sequence, &fake::t_sequence, "name"},
    };
    for (const auto& l : lists) {
        GRegistry& r = greg(l.section);
        r.clear();
        r.section = l.section, r.type = l.entry, r.available = true;
        std::vector<std::array<uint8_t, 16>> guids;
        res_list(l.resource->hash, &guids);
        for (const auto& g : std::set<std::array<uint8_t, 16>>(guids.begin(), guids.end())) {
            const uintptr_t data = res_data(g.data(), l.resource->hash);
            GEntry e;
            e.id = kc::fnv1a(g.data(), 16), e.addr = data;
            std::memcpy(e.guid, g.data(), 16);
            std::string err;
            uint32_t n = 0;
            if (l.section == KILN_GD_TEMPLATES) fake::infos.emplace(g, data);
            else check(map_put(l.section == KILN_GD_PERKS ? fake::perk_map->at() : fake::sequence_map->at(), e.id, data, "test", &err), "setup: " + err);
            if (l.section == KILN_GD_SEQUENCES) {
                check(blob_array(data + l.resource->field("subSequences")->offset, &e.addr, &n) && n == 1, "setup: a sub-sequence");
                e.sub = 0;
            }
            e.name = blob_string(e.addr + l.entry->field(l.name)->offset);
            if (e.name.empty() || r.by_name.count(e.name)) e.name = kc::guid_text(e.guid);
            r.add(std::move(e));
        }
    }
}
void register_all() {
    std::lock_guard l1(kc::store_mutex());
    std::lock_guard lock(g_mu);
    for (Def& d : g_defs) register_def(d, fake::world_ptr);
}

struct Subject {
    uint32_t section;
    const char *guid, *name;
};
const TType& resource_of(const Subject& s) {
    return s.section == KILN_GD_TEMPLATES ? fake::t_template : s.section == KILN_GD_PERKS ? fake::t_perk : fake::t_sequence;
}
uintptr_t game_has(const Subject& s) {
    if (s.section == KILN_GD_PERKS) return fake::perk_map->find(id_of(s.guid));
    if (s.section == KILN_GD_SEQUENCES) return fake::sequence_map->find(id_of(s.guid));
    const auto it = fake::infos.find(res_key(s.guid, fake::t_template).first);
    return it == fake::infos.end() ? 0 : it->second;
}
// The value the definition sets, read from the bytes the game has.
uint32_t game_value(const Subject& s) {
    uintptr_t at = game_has(s);
    uint32_t v = 0, n = 0;
    if (!at) return 0;
    if (s.section == KILN_GD_TEMPLATES) {
        GEntry e;
        e.addr = at;
        return read_field(e, "Destructible.maxHealth", &v) ? v : 0;
    }
    if (s.section == KILN_GD_SEQUENCES && !blob_array(at + 16, &at, &n)) return 0;
    return kc::rd(at + 8, &v, 4) ? v : 0;
}
void check_in_game(const Subject& s, const std::string& when) {
    const std::string who = std::string(s.name) + ", " + when + ": ";
    const auto d = find_def(res_key(s.guid, resource_of(s)).first.data());
    check(d != g_defs.end() && d->state == "registered", who + "registered" + (d != g_defs.end() ? " (" + d->problem + ")" : ""));
    check(game_has(s) == served_at(s.guid, resource_of(s)), who + "the game has the bytes kiln.assets serves");
    check(d != g_defs.end() && d->data == game_has(s), who + "and Kiln knows them as the clone's");
    check(game_value(s) == 7, who + "the definition's value is in the bytes the game has, not " + std::to_string(game_value(s)));
    check(greg(s.section).lookup(s.name) == greg(s.section).get(id_of(s.guid)), who + "found by its name");
}

KilnResult define_any(uint32_t section, const kc::gjson& def, std::string* error = nullptr) {
    std::string rep;
    const KilnResult rc = clones_define(10, section, def.dump(), false, "content/test.json", &rep);
    if (error) *error = kc::gjson::parse(rep, nullptr, false).value("error", "");
    return rc;
}
std::vector<uint8_t> other_mods(const Subject& s) {
    if (s.section == KILN_GD_PERKS) return fake::make_perk("By_Another_Mod", 3);
    if (s.section == KILN_GD_SEQUENCES) return fake::make_sequence(s.guid, "By_Another_Mod", 3);
    return fake::make_template("By_Another_Mod", {{&fake::t_current_transform, {}, nullptr}, {&fake::t_destructible, {}, nullptr}});
}

const char* kBasePerkGuid = "10000000-0000-4000-8000-000000000021";
const char* kBaseSequenceGuid = "10000000-0000-4000-8000-000000000022";

// A host's second world in one process, after another mod's override of a clone came or went: the game gets the bytes that are served now, with
// the definition's fields in them.
void test_overrides_between_worlds() {
    std::printf("-- test_overrides_between_worlds\n");
    fake::game_res[res_key(kBasePerkGuid, fake::t_perk)] = fake::make_perk("Base_Perk", 1);
    fake::game_res[res_key(kBaseSequenceGuid, fake::t_sequence)] = fake::make_sequence(kBaseSequenceGuid, "Base_Sequence", 1);
    next_world_listed(), register_all();

    const Subject later[] = {{KILN_GD_TEMPLATES, "70000000-0000-4000-8000-000000000001", "Later_Template"},
                             {KILN_GD_PERKS, "70000000-0000-4000-8000-000000000002", "Later_Perk"},
                             {KILN_GD_SEQUENCES, "70000000-0000-4000-8000-000000000003", "Later_Sequence"}};
    const Subject waiting[] = {{KILN_GD_TEMPLATES, "70000000-0000-4000-8000-000000000004", "Waiting_Template"},
                               {KILN_GD_PERKS, "70000000-0000-4000-8000-000000000005", "Waiting_Perk"},
                               {KILN_GD_SEQUENCES, "70000000-0000-4000-8000-000000000006", "Waiting_Sequence"}};
    for (const Subject& s : waiting) put_override(s.guid, resource_of(s), other_mods(s));
    const auto define = [](const Subject& s) {
        const char* base = s.section == KILN_GD_TEMPLATES ? "Base_WithDestr" : s.section == KILN_GD_PERKS ? "Base_Perk" : "Base_Sequence";
        const char* field = s.section == KILN_GD_TEMPLATES ? "Destructible.maxHealth" : "power";
        std::string error;
        const KilnResult rc = define_any(s.section, {{"guid", s.guid}, {"name", s.name}, {"base", base}, {"fields", {{field, 7}}}}, &error);
        check(rc == KILN_OK, std::string("setup: ") + s.name + " " + error);
        check_in_game(s, "first world");
    };
    for (const Subject& s : later) define(s);
    for (const Subject& s : waiting) define(s);

    for (const Subject& s : later) put_override(s.guid, resource_of(s), other_mods(s));
    for (const Subject& s : waiting) drop_override(s.guid, resource_of(s));
    next_world_listed(), register_all();
    for (const Subject& s : later) check_in_game(s, "an override came before the second world");
    for (const Subject& s : waiting) check_in_game(s, "its override went before the second world");

    for (const Subject& s : later) drop_override(s.guid, resource_of(s));
    next_world_listed(), register_all();
    for (const Subject& s : later) check_in_game(s, "the override went before the third world");

    // A hosted client's step between the listing and the clone's turn gives its world the earlier bytes; the next step the new ones.
    const Subject& s = later[2];
    put_override(s.guid, resource_of(s), other_mods(s));
    next_world_listed();
    fake::GameMap client;
    const uintptr_t client_world = 2;
    g_seq_maps.push_back({client_world, client.at()});
    Def& d = *find_def(res_key(s.guid, fake::t_sequence).first.data());
    check(ensure_seq(d, client_world), "setup: the client's step before the clone's turn");
    register_all();
    check(ensure_seq(d, client_world) && client.find(id_of(s.guid)) == served_at(s.guid, fake::t_sequence), "the hosted client has the bytes that are served");

    // The same step when the override that went had another sequence's GUID in its bytes (a copied file): what the client holds
    // was served for this sequence, so it is no other sequence with this id.
    put_override(s.guid, resource_of(s), fake::make_sequence(kBaseSequenceGuid, "By_Another_Mod", 3));
    next_world_listed(), register_all();
    drop_override(s.guid, resource_of(s));
    next_world_listed();
    fake::GameMap next_client;
    std::erase_if(g_seq_maps, [&](const IdMap& m) { return m.world == client_world; });
    g_seq_maps.push_back({client_world, next_client.at()});
    check(ensure_seq(d, client_world), "setup: the client's step before the clone's turn, with the override that went");
    register_all();
    check(ensure_seq(d, client_world) && next_client.find(id_of(s.guid)) == served_at(s.guid, fake::t_sequence),
          "the hosted client has the sequence's own bytes again: " + d.problem);
    std::erase_if(g_seq_maps, [&](const IdMap& m) { return m.world == client_world; });
}

// A mod that comes back takes its perk over from the placeholder: the record is written again in Kiln's own block, never in another mod's.
// The mod is there and the world refused its perk (a mistake in its pack): what names the perk still finds a stand-in, and the
// mod's own takes it back once it is right. With no stand-in possible either, the listing keeps the mod's own reason.
void test_placeholder_for_a_refused_perk() {
    std::printf("-- test_placeholder_for_a_refused_perk\n");
    const char* guid = "70000000-0000-4000-8000-000000000015";
    const auto define = [&](const char* name, const char* base, bool placeholder, std::string* error) {
        kc::gjson def = {{"guid", guid}, {"name", name}, {"base", base}};
        if (placeholder) def["placeholder"] = {{"mod", "mod_a"}};
        return define_any(KILN_GD_PERKS, def, error);
    };
    const auto entry = [&] {
        for (const auto& row : kc::gjson::parse(clones_json()))
            if (row.value("guid", "") == guid) return row;
        return kc::gjson::object();
    };
    uint8_t g[16];
    kc::guid_parse(guid, g);
    const uint32_t id = kc::fnv1a(g, 16);
    std::string error;
    check(define("Perk_Refused", "No_Such_Perk", false, &error) != KILN_OK && error.find("unknown base perk") != std::string::npos,
          "setup: the world refuses the mod's perk: " + error);
    check(fake::perk_map->find(id) == 0, "setup: the game has no perk under its id");
    check(define("Perk_Refused", "No_Such_Perk", true, &error) != KILN_OK && !entry().value("placeholder", true) &&
              entry().value("state", "") == "error" && entry().value("error", "").find("unknown base perk") != std::string::npos,
          "a stand-in the world refuses as well leaves the mod's definition listed with its reason: " + entry().dump());
    check(define("Perk_Refused", "Base_Perk", true, &error) == KILN_OK && fake::perk_map->find(id) != 0, "a stand-in takes its place " + error);
    check(entry().value("placeholder", false) && entry().value("state", "") == "registered", "and is listed as one: " + entry().dump());
    check(define("Perk_Refused", "No_Such_Perk", false, &error) != KILN_OK && fake::perk_map->find(id) != 0 && entry().value("placeholder", false),
          "the same mistake again leaves the stand-in: " + error);
    check(define("Perk_Refused", "Base_Perk", false, &error) == KILN_OK && !entry().value("placeholder", true) &&
              entry().value("state", "") == "registered" && fake::perk_map->find(id) != 0,
          "the mod's own takes its id back once it is right: " + error + entry().dump());
    check(define("Perk_Refused", "Base_Perk", true, &error) == KILN_OK && !entry().value("placeholder", true), "and needs no stand-in then");
}

void test_placeholder_taken_over() {
    std::printf("-- test_placeholder_taken_over\n");
    const auto define = [](const char* guid, const char* name, bool placeholder, std::string* error) {
        kc::gjson def = {{"guid", guid}, {"name", name}, {"base", "Base_Perk"}};
        if (placeholder) def["placeholder"] = {{"mod", "mod_a"}};
        return define_any(KILN_GD_PERKS, def, error);
    };
    const auto is_set = [](const char* guid) {
        uint8_t v = 0xff;
        kc::rd(game_has({KILN_GD_PERKS, guid, ""}) + 12, &v, 1);
        return v;
    };
    std::string error;

    const char* plain = "70000000-0000-4000-8000-000000000011";
    check(define(plain, "Perk_Gone_A", true, &error) == KILN_OK && is_set(plain) == 0, "setup: a placeholder " + error);
    std::vector<uint8_t>& block = *fake::served_res.at(res_key(plain, fake::t_perk));
    block[block.size() - kCloneRoom + 64] = 0xAB;  // a list near memory placed in the spare room
    check(define(plain, "Perk_Gone_A", false, &error) == KILN_OK && is_set(plain) == 1, "the mod's record is back " + error);
    check(block[block.size() - kCloneRoom + 64] == 0xAB, "and what near memory placed in the block's spare room is still there");

    const char* overridden = "70000000-0000-4000-8000-000000000012";
    check(define(overridden, "Perk_Gone_B", true, &error) == KILN_OK && is_set(overridden) == 0, "setup: a second placeholder " + error);
    const auto& came = put_override(overridden, fake::t_perk, fake::make_perk("By_Another_Mod", 3));
    const std::vector<uint8_t> came_before = came;
    check(define(overridden, "Perk_Gone_B", false, &error) == KILN_OK && is_set(overridden) == 1,
          "the mod's record is back in the block the game has, with an override served since " + error);
    check(came == came_before, "and that override is as its mod put it");

    // The other mod's override is a changed dump of such a record, so it has the size of the rebuilt one.
    std::vector<uint8_t> dump = block;
    dump[8] = 3;
    const char* followed = "70000000-0000-4000-8000-000000000014";
    check(define(followed, "Perk_Gone_D", true, &error) == KILN_OK && is_set(followed) == 0, "setup: a third placeholder " + error);
    const auto& next = put_override(followed, fake::t_perk, dump);
    next_world_listed(), register_all();
    check(game_has({KILN_GD_PERKS, followed, ""}) == reinterpret_cast<uintptr_t>(next.data()), "setup: the next world has the override");
    check(define(followed, "Perk_Gone_D", false, &error) == KILN_OK && next == dump, "a mod that is back then leaves the override as it is " + error);
    drop_override(followed, fake::t_perk);
    next_world_listed(), register_all();
    check(is_set(followed) == 1, "and has its own record once the override is gone");

    const char* waited = "70000000-0000-4000-8000-000000000013";
    const auto& over = put_override(waited, fake::t_perk, dump);
    check(define(waited, "Perk_Gone_C", true, &error) == KILN_OK && game_has({KILN_GD_PERKS, waited, ""}) == reinterpret_cast<uintptr_t>(over.data()),
          "setup: a placeholder whose override waited " + error);
    const KilnResult rc = define(waited, "Perk_Gone_C", false, &error);
    check(over == dump, "the other mod's bytes are not written over");
    check(rc != KILN_OK && error.find("restart the server") != std::string::npos, "and the answer says what helps: " + error);
}

// Two mods' perks whose GUIDs have one hash, which is the id in the game's list: the first stays there, the second is refused
// with both names, and what is defined after it still loads. The first defined again is still its own.
void test_perk_id_of_another() {
    std::printf("-- test_perk_id_of_another\n");
    const char *first = "0a78e813-b3c8-0447-b41f-976c9df27190", *second = "a2033f18-a558-a186-76fa-a20008fe3de0";
    uint8_t a[16], b[16];
    kc::guid_parse(first, a), kc::guid_parse(second, b);
    const uint32_t id = kc::fnv1a(a, 16);
    check(id == kc::fnv1a(b, 16), "setup: one hash for the two GUIDs");
    std::string rep;
    const auto define = [&](KilnOwner owner, const char* guid, const char* name) {
        return clones_define(owner, KILN_GD_PERKS, kc::gjson({{"guid", guid}, {"name", name}, {"base", "Base_Perk"}}).dump(), false,
                             "content/test.json", &rep);
    };
    check(define(10, first, "Perk_First") == KILN_OK, "setup: the first perk " + rep);
    const uintptr_t held = fake::perk_map->find(id);
    check(held != 0, "setup: the game's list has it");
    check(define(11, second, "Perk_Second") != KILN_OK && rep.find("perk Perk_Second (") != std::string::npos &&
              rep.find("already perk Perk_First's (") != std::string::npos,
          "the second is refused and both are named: " + rep);
    check(fake::perk_map->find(id) == held, "the first is still the one in the game's list");
    check(define(11, "70000000-0000-4000-8000-000000000031", "Perk_Third") == KILN_OK, "the mod's next perk loads " + rep);
    check(define(10, first, "Perk_First") == KILN_OK && fake::perk_map->find(id) == held, "the first defined again is its own " + rep);
}

// "stripCombatColliders": true clears only the Combat bit from combinedFlags.isA and dataArray[*].flags.isA across
// every collider mode, disables Combat-only shapes (isA -> 0), and keeps Interaction/Steering shapes intact.
void test_strip_combat_colliders() {
    std::printf("-- test_strip_combat_colliders\n");
    const char* kBaseStripGuid = "10000000-0000-4000-8000-000000000099";
    // Build a base creature template with 2 collider modes (Default + Death), each having 3 shapes:
    //  [0] Combat-only (bit 0 = 1), enabled = 1 -> stripped to isA = 0, enabled = 0
    //  [1] Combat|Interaction (bits 0|1 = 3), enabled = 1 -> stripped to isA = 2 (Interaction), enabled = 1
    //  [2] Interaction|Steering (bits 1|2 = 6), enabled = 1 -> unchanged (isA = 6, enabled = 1)
    add_game_template("Base_Creature_Colliders", kBaseStripGuid, fake::make_template("Base_Creature_Colliders", {
        {&fake::t_collider_comp, {}, [](std::vector<uint8_t>& b, size_t at) {
            const size_t cols_at = fake::align16(b.size());
            b.resize(fake::align16(cols_at + 2 * fake::t_collider_res_data.size), 0);
            const int32_t crel = static_cast<int32_t>(cols_at - at);
            const uint32_t ccnt = 2;
            std::memcpy(b.data() + at, &crel, 4);
            std::memcpy(b.data() + at + 4, &ccnt, 4);
            const uint32_t shape_masks[3] = {1u, 3u, 6u};
            for (size_t mode = 0; mode < 2; ++mode) {
                const size_t col_at = cols_at + mode * fake::t_collider_res_data.size;
                const uint32_t combined = 7u;  // Combat | Interaction | Steering
                std::memcpy(b.data() + col_at + 20, &combined, 4);
                const size_t da_at = fake::align16(b.size());
                b.resize(fake::align16(da_at + 3 * 12), 0);
                const int32_t drel = static_cast<int32_t>(da_at - col_at);
                const uint32_t dcnt = 3;
                std::memcpy(b.data() + col_at, &drel, 4);
                std::memcpy(b.data() + col_at + 4, &dcnt, 4);
                for (size_t i = 0; i < 3; ++i) {
                    const size_t elem = da_at + i * 12;
                    const size_t box_at = fake::align16(b.size());
                    b.resize(fake::align16(box_at + fake::t_box_collider.size), 0);
                    const uint32_t bh = fake::t_box_collider.hash, bsz = fake::t_box_collider.size;
                    const int32_t brel = static_cast<int32_t>(box_at - (elem + 4));
                    std::memcpy(b.data() + elem, &bh, 4);
                    std::memcpy(b.data() + elem + 4, &brel, 4);
                    std::memcpy(b.data() + elem + 8, &bsz, 4);
                    std::memcpy(b.data() + box_at + 40, &shape_masks[i], 4);
                    b[box_at + 44] = 1;  // enabled = true
                }
                const size_t jo_at = fake::align16(b.size());
                b.resize(fake::align16(jo_at + 3 * fake::t_jolt_setup.size), 0);
                const int32_t jrel = static_cast<int32_t>(jo_at - (col_at + 8));
                const uint32_t jcnt = 3;
                std::memcpy(b.data() + col_at + 8, &jrel, 4);
                std::memcpy(b.data() + col_at + 12, &jcnt, 4);
                const uint32_t jolt_hashes[3] = {0x11111111u, 0x22222222u, 0x33333333u};
                for (size_t i = 0; i < 3; ++i) {
                    const size_t jelem = jo_at + i * fake::t_jolt_setup.size;
                    const size_t idx_at = fake::align16(b.size());
                    b.resize(fake::align16(idx_at + 4), 0);
                    b[idx_at] = static_cast<uint8_t>(i);
                    const int32_t srel = static_cast<int32_t>(idx_at - jelem);
                    const uint32_t scnt = 1;
                    std::memcpy(b.data() + jelem, &srel, 4);
                    std::memcpy(b.data() + jelem + 4, &scnt, 4);
                    std::memcpy(b.data() + jelem + 8, &jolt_hashes[i], 4);
                    std::memcpy(b.data() + jelem + 12, &shape_masks[i], 4);
                }
            }
        }},
        {&fake::t_current_transform, {}, nullptr},
    }));

    const char* kStrippedGuid = "70000000-0000-4000-8000-000000000091";
    const char* kKeptGuid = "70000000-0000-4000-8000-000000000092";
    const char* kMissingBaseColliderGuid = "70000000-0000-4000-8000-000000000090";
    std::string err;

    auto read_u32_field = [&](const char* guid, const std::string& path) -> uint32_t {
        const auto& bytes = *fake::served_res.at(res_key(guid, fake::t_template));
        std::vector<Resolved> rs;
        std::string why;
        ResourceReadScope scope(bytes.data(), bytes.size() - kCloneRoom);
        check(resolve(Root::Template, Node{&fake::t_template, reinterpret_cast<uintptr_t>(bytes.data())}, path, &rs, &why) && rs.size() == 1,
              "resolve " + path + ": " + why);
        uint32_t v = 0;
        std::memcpy(&v, reinterpret_cast<const void*>(rs[0].node.addr), 4);
        return v;
    };
    auto read_u8_field = [&](const char* guid, const std::string& path) -> uint8_t {
        const auto& bytes = *fake::served_res.at(res_key(guid, fake::t_template));
        std::vector<Resolved> rs;
        std::string why;
        ResourceReadScope scope(bytes.data(), bytes.size() - kCloneRoom);
        check(resolve(Root::Template, Node{&fake::t_template, reinterpret_cast<uintptr_t>(bytes.data())}, path, &rs, &why) && rs.size() == 1,
              "resolve " + path + ": " + why);
        return *reinterpret_cast<const uint8_t*>(rs[0].node.addr);
    };
    auto read_arr_count = [&](const char* guid, const std::string& path) -> uint32_t {
        const auto& bytes = *fake::served_res.at(res_key(guid, fake::t_template));
        std::vector<Resolved> rs;
        std::string why;
        ResourceReadScope scope(bytes.data(), bytes.size() - kCloneRoom);
        check(resolve(Root::Template, Node{&fake::t_template, reinterpret_cast<uintptr_t>(bytes.data())}, path, &rs, &why) && rs.size() == 1,
              "resolve " + path + ": " + why);
        uint32_t cnt = 0;
        std::memcpy(&cnt, reinterpret_cast<const uint8_t*>(rs[0].node.addr) + 4, 4);
        return cnt;
    };

    // Provide ready kiln.world (write_other), kiln.spawn (components), and 1.0 kiln.creatures tables for positive cases.
    static KilnWorldApi s_world_ok{};
    s_world_ok.header = {sizeof(KilnWorldApi), 1};
    s_world_ok.capabilities = []() -> uint32_t { return KILN_WORLD_CAP_WRITE_OTHER; };
    static KilnCreaturesApi s_creatures_ok{};
    s_creatures_ok.header = {sizeof(KilnCreaturesApi), 1};
    s_creatures_ok.hit_shapes_bind = [](KilnOwner, KilnEntity, const KilnHitShapePartDesc*, uint32_t) -> KilnResult { return KILN_OK; };
    s_creatures_ok.hit_shapes_status = [](KilnHitShapesStatus*) -> KilnResult { return KILN_OK; };
    static KilnSpawnApi s_spawn_ok{};
    s_spawn_ok.header = {sizeof(KilnSpawnApi), 1};
    s_spawn_ok.capabilities = []() -> uint32_t { return KILN_SPAWN_CAP_COMPONENTS; };
    static uint8_t s_can_run = 1;
    static KilnHitShapesInternalApi s_shapes_ok{};
    s_shapes_ok.header = {sizeof(KilnHitShapesInternalApi), KILN_HIT_SHAPES_INTERNAL_VERSION};
    s_shapes_ok.can_run = []() -> uint8_t { return s_can_run; };

    auto prev_svc = kc::g_fake_api.service;
    auto use_ready_services = []() {
        kc::g_fake_api.service = [](KilnStr name, uint32_t) -> const void* {
            if (!name.ptr) return nullptr;
            const std::string_view sv(name.ptr, name.len);
            if (sv == "kiln.world") return &s_world_ok;
            if (sv == "kiln.creatures") return &s_creatures_ok;
            if (sv == "kiln.spawn") return &s_spawn_ok;
            if (sv == KILN_HIT_SHAPES_INTERNAL_SERVICE) return &s_shapes_ok;
            return nullptr;
        };
    };
    use_ready_services();

    // 1. Before Enemy_Collider_Fogger_Soldier_Chest_and_Weakspot exists in templates, stripCombatColliders MUST keep
    // root Combat colliders so creatures never become unhittable on a build where that base template was renamed/removed.
    check(define_any(KILN_GD_TEMPLATES, {{"guid", kMissingBaseColliderGuid}, {"name", "MissingBaseCollider_Creature"}, {"base", "Base_Creature_Colliders"}, {"stripCombatColliders", true}}, &err) == KILN_OK,
          "define clone when base collider template missing: " + err);
    check(read_u32_field(kMissingBaseColliderGuid, "ColliderResourceComponent.colliders[0].combinedFlags.isA") == 7u,
          "missing base collider template keeps Combat in combinedFlags");
    check(read_u8_field(kMissingBaseColliderGuid, "ColliderResourceComponent.colliders[0].dataArray[0].enabled") == 1u,
          "missing base collider template keeps combat shape enabled");

    // Now register the base child collider template so normal stripping activates.
    add_game_template("Enemy_Collider_Fogger_Soldier_Chest_and_Weakspot", "10000000-0000-4000-8000-000000000098",
                      fake::make_template("Enemy_Collider_Fogger_Soldier_Chest_and_Weakspot", {
                          {&fake::t_current_transform, {}, nullptr},
                      }));

    check(define_any(KILN_GD_TEMPLATES, {{"guid", kStrippedGuid}, {"name", "Stripped_Creature"}, {"base", "Base_Creature_Colliders"}, {"stripCombatColliders", true}}, &err) == KILN_OK,
          "define stripped clone: " + err);
    check(define_any(KILN_GD_TEMPLATES, {{"guid", kKeptGuid}, {"name", "Kept_Creature"}, {"base", "Base_Creature_Colliders"}}, &err) == KILN_OK,
          "define unstripped clone: " + err);

    for (int mode = 0; mode < 2; ++mode) {
        const std::string pfx = "ColliderResourceComponent.colliders[" + std::to_string(mode) + "]";
        // Stripped clone: Combat bit (1) cleared everywhere; Interaction (2) & Steering (4) preserved
        check(read_u32_field(kStrippedGuid, pfx + ".combinedFlags.isA") == 6u, "stripped combinedFlags keeps Interaction|Steering");
        check(read_u32_field(kStrippedGuid, pfx + ".dataArray[0].flags.isA") == 0u, "stripped combat-only shape isA == 0");
        check(read_u8_field(kStrippedGuid, pfx + ".dataArray[0].enabled") == 0u, "stripped combat-only shape disabled");
        check(read_u32_field(kStrippedGuid, pfx + ".dataArray[1].flags.isA") == 2u, "stripped mixed shape keeps Interaction");
        check(read_u8_field(kStrippedGuid, pfx + ".dataArray[1].enabled") == 1u, "stripped mixed shape stays enabled");
        check(read_u32_field(kStrippedGuid, pfx + ".dataArray[2].flags.isA") == 6u, "stripped non-combat shape untouched");
        check(read_u8_field(kStrippedGuid, pfx + ".dataArray[2].enabled") == 1u, "stripped non-combat shape stays enabled");
        // JoltObjects: Combat cleared on [0] and [1], hashes rehashed; Combat-only [0] zeroes shapeIndexList; [2] untouched
        check(read_u32_field(kStrippedGuid, pfx + ".joltObjects[0].flags.isA") == 0u, "stripped combat-only joltObject isA == 0");
        const uint32_t h0 = read_u32_field(kStrippedGuid, pfx + ".joltObjects[0].hash");
        check(h0 != 0u && h0 != 0x11111111u, "stripped combat-only joltObject hash rehashed");
        check(read_arr_count(kStrippedGuid, pfx + ".joltObjects[0].shapeIndexList") == 0u, "stripped combat-only joltObject shapeIndexList zeroed");
        check(read_u32_field(kStrippedGuid, pfx + ".joltObjects[1].flags.isA") == 2u, "stripped mixed joltObject keeps Interaction");
        const uint32_t h1 = read_u32_field(kStrippedGuid, pfx + ".joltObjects[1].hash");
        check(h1 != 0u && h1 != 0x22222222u && h1 != h0, "stripped mixed joltObject hash rehashed distinctly");
        check(read_arr_count(kStrippedGuid, pfx + ".joltObjects[1].shapeIndexList") == 1u, "stripped mixed joltObject keeps shapeIndexList");
        check(read_u32_field(kStrippedGuid, pfx + ".joltObjects[2].flags.isA") == 6u, "stripped non-combat joltObject untouched");
        check(read_u32_field(kStrippedGuid, pfx + ".joltObjects[2].hash") == 0x33333333u, "stripped non-combat joltObject hash untouched");
        check(read_arr_count(kStrippedGuid, pfx + ".joltObjects[2].shapeIndexList") == 1u, "stripped non-combat joltObject shapeIndexList untouched");

        // Unstripped clone: completely untouched
        check(read_u32_field(kKeptGuid, pfx + ".combinedFlags.isA") == 7u, "unstripped combinedFlags untouched");
        check(read_u32_field(kKeptGuid, pfx + ".dataArray[0].flags.isA") == 1u, "unstripped combat shape untouched");
        check(read_u8_field(kKeptGuid, pfx + ".dataArray[0].enabled") == 1u, "unstripped combat shape enabled");
        check(read_u32_field(kKeptGuid, pfx + ".joltObjects[0].flags.isA") == 1u, "unstripped joltObject untouched");
        check(read_u32_field(kKeptGuid, pfx + ".joltObjects[0].hash") == 0x11111111u, "unstripped joltObject hash untouched");
        check(read_arr_count(kKeptGuid, pfx + ".joltObjects[0].shapeIndexList") == 1u, "unstripped joltObject shapeIndexList untouched");
    }

    // 2. When creatures.hit_shapes feature is unavailable on a game build, stripCombatColliders must keep the parent's
    // root Combat colliders intact so creatures stay hittable.
    const char* kFallbackGuid = "70000000-0000-4000-8000-000000000093";
    auto prev_feat = kc::g_fake_api.feature;
    kc::g_fake_api.feature = [](KilnStr name) -> bool {
        if (name.ptr && std::string_view(name.ptr, name.len) == "creatures.hit_shapes") return false;
        return true;
    };
    check(define_any(KILN_GD_TEMPLATES, {{"guid", kFallbackGuid}, {"name", "Fallback_Creature"}, {"base", "Base_Creature_Colliders"}, {"stripCombatColliders", true}}, &err) == KILN_OK,
          "define fallback clone when hit_shapes feature off: " + err);
    kc::g_fake_api.feature = prev_feat;
    for (int mode = 0; mode < 2; ++mode) {
        const std::string pfx = "ColliderResourceComponent.colliders[" + std::to_string(mode) + "]";
        check(read_u32_field(kFallbackGuid, pfx + ".combinedFlags.isA") == 7u, "fallback combinedFlags keeps Combat");
        check(read_u32_field(kFallbackGuid, pfx + ".dataArray[0].flags.isA") == 1u, "fallback combat shape kept");
        check(read_u8_field(kFallbackGuid, pfx + ".dataArray[0].enabled") == 1u, "fallback combat shape stays enabled");
    }

    // 3. When kiln.world is absent, lacks KILN_WORLD_CAP_WRITE_OTHER, or kiln.creatures is absent / older without 1.0
    // hit_shapes rows, stripCombatColliders must keep parent root Combat colliders intact.
    kc::g_fake_api.service = prev_svc;  // both kiln.world and kiln.creatures absent on server
    const char* kNoServicesGuid = "70000000-0000-4000-8000-000000000096";
    check(define_any(KILN_GD_TEMPLATES, {{"guid", kNoServicesGuid}, {"name", "NoServices_Creature"}, {"base", "Base_Creature_Colliders"}, {"stripCombatColliders", true}}, &err) == KILN_OK,
          "define clone when services absent on server: " + err);
    check(read_u32_field(kNoServicesGuid, "ColliderResourceComponent.colliders[0].combinedFlags.isA") == 7u,
          "absent services on server keep root Combat colliders");

    static KilnWorldApi s_world_no_write{};
    s_world_no_write.header = {sizeof(KilnWorldApi), 1};
    s_world_no_write.capabilities = []() -> uint32_t { return 0; };
    kc::g_fake_api.service = [](KilnStr name, uint32_t) -> const void* {
        if (!name.ptr) return nullptr;
        const std::string_view sv(name.ptr, name.len);
        if (sv == "kiln.world") return &s_world_no_write;
        if (sv == "kiln.creatures") return &s_creatures_ok;
        return nullptr;
    };
    const char* kNoWriteGuid = "70000000-0000-4000-8000-000000000094";
    check(define_any(KILN_GD_TEMPLATES, {{"guid", kNoWriteGuid}, {"name", "NoWriteOther_Creature"}, {"base", "Base_Creature_Colliders"}, {"stripCombatColliders", true}}, &err) == KILN_OK,
          "define clone when kiln.world lacks write_other: " + err);
    check(read_u32_field(kNoWriteGuid, "ColliderResourceComponent.colliders[0].combinedFlags.isA") == 7u,
          "missing write_other keeps root Combat colliders");

    static KilnCreaturesApi s_old_creatures{};
    s_old_creatures.header = {static_cast<uint32_t>(offsetof(KilnCreaturesApi, hit_shapes_bind)), 1};
    kc::g_fake_api.service = [](KilnStr name, uint32_t) -> const void* {
        if (!name.ptr) return nullptr;
        const std::string_view sv(name.ptr, name.len);
        if (sv == "kiln.world") return &s_world_ok;
        if (sv == "kiln.creatures") return &s_old_creatures;
        return nullptr;
    };
    const char* kOldCreaturesGuid = "70000000-0000-4000-8000-000000000095";
    check(define_any(KILN_GD_TEMPLATES, {{"guid", kOldCreaturesGuid}, {"name", "OldCreatures_Creature"}, {"base", "Base_Creature_Colliders"}, {"stripCombatColliders", true}}, &err) == KILN_OK,
          "define clone when kiln.creatures lacks 1.0 hit shapes rows: " + err);
    check(read_u32_field(kOldCreaturesGuid, "ColliderResourceComponent.colliders[0].combinedFlags.isA") == 7u,
          "old kiln.creatures table keeps root Combat colliders");

    // 4. When kiln.spawn is absent on server or lacks KILN_SPAWN_CAP_COMPONENTS, child hit shapes cannot spawn with
    // ImpactHierarchy/DespawnLink, so root Combat colliders must be kept intact.
    kc::g_fake_api.service = [](KilnStr name, uint32_t) -> const void* {
        if (!name.ptr) return nullptr;
        const std::string_view sv(name.ptr, name.len);
        if (sv == "kiln.world") return &s_world_ok;
        if (sv == "kiln.creatures") return &s_creatures_ok;
        return nullptr;  // kiln.spawn absent
    };
    const char* kNoSpawnGuid = "70000000-0000-4000-8000-000000000097";
    check(define_any(KILN_GD_TEMPLATES, {{"guid", kNoSpawnGuid}, {"name", "NoSpawn_Creature"}, {"base", "Base_Creature_Colliders"}, {"stripCombatColliders", true}}, &err) == KILN_OK,
          "define clone when kiln.spawn absent on server: " + err);
    check(read_u32_field(kNoSpawnGuid, "ColliderResourceComponent.colliders[0].combinedFlags.isA") == 7u,
          "absent kiln.spawn on server keeps root Combat colliders");

    static KilnSpawnApi s_spawn_no_comps{};
    s_spawn_no_comps.header = {sizeof(KilnSpawnApi), 1};
    s_spawn_no_comps.capabilities = []() -> uint32_t { return 0; };
    kc::g_fake_api.service = [](KilnStr name, uint32_t) -> const void* {
        if (!name.ptr) return nullptr;
        const std::string_view sv(name.ptr, name.len);
        if (sv == "kiln.world") return &s_world_ok;
        if (sv == "kiln.creatures") return &s_creatures_ok;
        if (sv == "kiln.spawn") return &s_spawn_no_comps;
        return nullptr;
    };
    const char* kNoSpawnCompsGuid = "70000000-0000-4000-8000-00000000009a";
    check(define_any(KILN_GD_TEMPLATES, {{"guid", kNoSpawnCompsGuid}, {"name", "NoSpawnComps_Creature"}, {"base", "Base_Creature_Colliders"}, {"stripCombatColliders", true}}, &err) == KILN_OK,
          "define clone when kiln.spawn lacks components: " + err);
    check(read_u32_field(kNoSpawnCompsGuid, "ColliderResourceComponent.colliders[0].combinedFlags.isA") == 7u,
          "kiln.spawn without components keeps root Combat colliders");

    // 5. Every service is there, but kiln.world refused the program that moves the shapes (its table is full, or the world
    // lacks a component): nothing would ever follow the body, so it keeps its own colliders.
    use_ready_services();
    s_can_run = 0;
    const char* kRefusedGuid = "70000000-0000-4000-8000-00000000009b";
    check(define_any(KILN_GD_TEMPLATES, {{"guid", kRefusedGuid}, {"name", "RefusedProgram_Creature"}, {"base", "Base_Creature_Colliders"}, {"stripCombatColliders", true}}, &err) == KILN_OK,
          "define clone when the hit shape program was refused: " + err);
    check(read_u32_field(kRefusedGuid, "ColliderResourceComponent.colliders[0].combinedFlags.isA") == 7u,
          "a refused hit shape program keeps root Combat colliders");
    s_can_run = 1;
    kc::g_fake_api.service = prev_svc;
}


// ---- "addEvents" on a sequence clone ----------------------------------------------------------------------------------------------------
struct SeenEvent {
    uint32_t type = 0;
    int64_t time = 0;
    float power = 0;
    uint32_t id = 0;
    std::string label;
    std::array<uint8_t, 16> guid{};
};
std::vector<SeenEvent> events_of(uintptr_t sub) {
    std::vector<SeenEvent> out;
    for (const auto& [type, at] : live_events(&fake::t_sub_sequence, sub)) {
        SeenEvent e;
        e.type = type;
        kc::rd(at, &e.time, 8);
        if (type == fake::t_hit_event.hash) {
            kc::rd(at + 16, e.guid.data(), 16);
            kc::rd(at + 32, &e.power, 4);
            e.label = blob_string(at + 36);
        } else {
            kc::rd(at + 16, &e.id, 4);
        }
        out.push_back(std::move(e));
    }
    return out;
}
int64_t length_of(uintptr_t sub) {
    int64_t v = 0;
    kc::rd(sub + 16, &v, 8);
    return v;
}

void test_added_events() {
    std::printf("-- test_added_events\n");
    const char* base = "10000000-0000-4000-8000-000000000031";
    const char* donor = "10000000-0000-4000-8000-000000000032";
    const char* clone = "60000000-0000-4000-8000-000000000031";
    const char* shared = "70000000-0000-4000-8000-000000000001";  // the eventGuid both SpawnImpacts carry
    fake::game_res[res_key(base, fake::t_sequence)] = fake::make_event_sequence(base, "Base_Hits", 1'000'000'000, {
        {&fake::t_sfx_event, 100'000'000, 0, nullptr, 0, nullptr, 5},
        {&fake::t_hit_event, 500'000'000, 0, shared, 10.f, "swing", 0}});
    fake::game_res[res_key(donor, fake::t_sequence)] = fake::make_event_sequence(donor, "Donor_Burst", 1'000'000'000, {
        {&fake::t_hit_event, 200'000'000, 100'000'000, shared, 99.f, "burst", 0}});
    next_world_listed(), register_all();

    std::string error;
    const kc::gjson def = kc::gjson::parse(R"({"guid": "60000000-0000-4000-8000-000000000031", "name": "Hits_Plus", "base": "Base_Hits",
        "addEvents": [{"from": "Donor_Burst", "event": "SpawnImpact", "time": 0.25, "fields": {"power": 33}},
                      {"event": "SfxNotifierEvent", "time": 0.9}],
        "fields": {"events[SpawnImpact#0].power": 12}})");
    check(define_any(KILN_GD_SEQUENCES, def, &error) == KILN_OK, "a clone with added events: " + error);
    const GEntry* e = greg(KILN_GD_SEQUENCES).lookup("Hits_Plus");
    check(e != nullptr, "the clone is listed");
    if (!e) return;
    const auto got = events_of(e->addr);
    check(got.size() == 4, "two events and two added: " + std::to_string(got.size()));
    if (got.size() != 4) return;
    check(got[0].type == fake::t_sfx_event.hash && got[0].time == 100'000'000 && got[0].id == 5, "first: the base's sound");
    check(got[1].type == fake::t_hit_event.hash && got[1].time == 250'000'000, "then the added hit, by its time");
    check(got[1].power == 33.f && got[1].label == "burst", "the added hit has its own fields and its string: " + got[1].label);
    check(got[2].time == 500'000'000 && got[2].power == 12.f && got[2].label == "swing", "the clone's \"SpawnImpact#0\" is still the base's hit");
    check(got[3].type == fake::t_sfx_event.hash && got[3].time == 900'000'000 && got[3].id == 5, "last: the base's sound again");
    check(got[1].guid != got[2].guid, "a second event of one eventGuid has a new one");
    uint8_t g[16];
    kc::guid_parse(shared, g);
    check(std::memcmp(got[2].guid.data(), g, 16) == 0, "and the base's keeps it");
    check(length_of(e->addr) == 1'000'000'000, "the length is the base's");
    const uintptr_t was = res_data(res_key(base, fake::t_sequence).first.data(), fake::t_sequence.hash);
    uintptr_t base_sub = 0;
    uint32_t n = 0;
    check(blob_array(was + 16, &base_sub, &n) && events_of(base_sub).size() == 2 && events_of(base_sub)[1].power == 10.f, "the base is as it was");
    const auto d = find_def(res_key(clone, fake::t_sequence).first.data());
    check(d != g_defs.end() && d->warnings.empty(), "no warnings");

    // defined again with another value for the added event: the same bytes, the new value
    kc::gjson again = def;
    again["addEvents"][0]["fields"]["power"] = 44;
    check(define_any(KILN_GD_SEQUENCES, again, &error) == KILN_OK, "redefined: " + error);
    check(events_of(e->addr).size() == 4 && events_of(e->addr)[1].power == 44.f && events_of(e->addr)[2].power == 12.f, "the added event's new value");

    int next = 0x40;
    const auto one = [&](const char* add, std::string* err) {
        char guid[40];
        std::snprintf(guid, sizeof guid, "60000000-0000-4000-8000-0000000000%02x", next);
        const kc::gjson j = {{"guid", guid}, {"name", "Hits_" + std::to_string(next++)}, {"base", "Base_Hits"},
                             {"addEvents", kc::gjson::parse(add)}};
        return define_any(KILN_GD_SEQUENCES, j, err);
    };
    const auto refused = [&](const char* add, const std::string& says) {
        std::string err;
        const KilnResult rc = one(add, &err);
        check(rc != KILN_OK && err.find(says) != std::string::npos, std::string(add) + " says \"" + says + "\": " + err);
    };
    // the log names a refused clone and its reason once: a mod that defines in OnLoad hears nothing back, and the same refusal in the next
    // world says nothing new
    const auto told = [](const std::string& name) {
        return std::count_if(kc::g_warned.begin(), kc::g_warned.end(), [&](const std::string& l) { return l.find("clone " + name + " is not made") != std::string::npos; });
    };
    refused(R"([{"event": "SpawnImpact#3"}])", "has no SpawnImpact#3 (it has 1 of that kind, counted from 0)");
    refused(R"([{"event": "Nothing"}])", "has no Nothing#0 (it has: SfxNotifierEvent, SpawnImpact)");
    refused(R"([{"event": "SpawnImpact", "time": 2}])", "its time 2 s is past the end of sub-sequence 0 (1 s)");
    refused(R"([{"event": "SpawnImpact", "from": "No_Such_Sequence"}])", "there is no sequence No_Such_Sequence");
    refused(R"([{"event": "SpawnImpact", "subSequence": 2}])", "it has 1 sub-sequence(s), counted from 0: there is no 2");
    refused(R"([{"event": "SpawnImpact", "later": true}])", "unknown key \"later\"");
    {
        const uintptr_t none = std::exchange(fake::world_ptr, uintptr_t{0});
        check(one(R"([{"event": "Nothing"}])", &error) == KILN_OK, "defined before a world is there: " + error);
        const std::string wrong = "Hits_" + std::to_string(next - 1);
        check(define_any(KILN_GD_SEQUENCES, kc::gjson::parse(R"({"guid": "60000000-0000-4000-8000-000000000038", "name": "Baseless",
            "base": "No_Such_Sequence"})"), &error) == KILN_OK, "a wrong base, defined before a world is there: " + error);
        fake::world_ptr = none;
        check(told(wrong) == 0 && told("Baseless") == 0, "nothing to say yet");
        register_all();
        check(told(wrong) == 1 && told("Baseless") == 1, "each refusal is in the log");
        next_world_listed(), register_all();
        check(told(wrong) == 1 && told("Baseless") == 1, "and only once for one reason");
    }

    check(one(R"([{"event": "SpawnImpact", "time": 2, "extend": true}])", &error) == KILN_OK, "extend: " + error);
    const GEntry* longer = greg(KILN_GD_SEQUENCES).lookup("Hits_" + std::to_string(next - 1));
    check(longer && length_of(longer->addr) == 2'100'000'000 && events_of(longer->addr).size() == 3 && events_of(longer->addr)[2].time == 2'000'000'000,
          "the sub-sequence grew past the added event's start, so the game gets to it");

    // the same event twice from the base and twice from another sequence, all with one eventGuid: the game finds a hit's values by it, so
    // each copy has its own, and the base's hit keeps the game's
    check(one(R"([{"event": "SpawnImpact", "time": 0.6}, {"event": "SpawnImpact", "time": 0.7}, {"from": "Donor_Burst", "event": "SpawnImpact"},
                  {"from": "Donor_Burst", "event": "SpawnImpact", "time": 0.3}])", &error) == KILN_OK, "one event copied more than once: " + error);
    const GEntry* many = greg(KILN_GD_SEQUENCES).lookup("Hits_" + std::to_string(next - 1));
    std::set<std::array<uint8_t, 16>> own;
    bool kept = false;
    size_t hits = 0;
    for (const SeenEvent& s : many ? events_of(many->addr) : std::vector<SeenEvent>{}) {
        if (s.type != fake::t_hit_event.hash) continue;
        ++hits;
        own.insert(s.guid);
        if (s.time == 500'000'000) kept = std::memcmp(s.guid.data(), g, 16) == 0;
    }
    check(hits == 5 && own.size() == 5, "five hits, five eventGuids: " + std::to_string(own.size()));
    check(kept, "the base's hit has the game's eventGuid");

    // however a path of the clone's own "fields" names an event, it is one the base has; the added hit (99) keeps its value
    const auto counted = [&](const char* fields, float base_hit, const std::string& says) {
        char guid[40];
        std::snprintf(guid, sizeof guid, "60000000-0000-4000-8000-0000000000%02x", next);
        const std::string name = "Hits_" + std::to_string(next++);
        const kc::gjson j = {{"guid", guid}, {"name", name}, {"base", "Base_Hits"}, {"fields", kc::gjson::parse(fields)},
                             {"addEvents", kc::gjson::parse(R"([{"from": "Donor_Burst", "event": "SpawnImpact", "time": 0.25}])")}};
        std::string err;
        check(define_any(KILN_GD_SEQUENCES, j, &err) == KILN_OK, std::string(fields) + ": " + err);
        const GEntry* c = greg(KILN_GD_SEQUENCES).lookup(name);
        const auto seen = c ? events_of(c->addr) : std::vector<SeenEvent>{};
        check(seen.size() == 3 && seen[1].power == 99.f && seen[2].power == base_hit,
              std::string(fields) + ": the added hit " + (seen.size() == 3 ? std::to_string(seen[1].power) + ", the base's " + std::to_string(seen[2].power) : "?"));
        const auto def_at = find_def(res_key(guid, fake::t_sequence).first.data());
        std::string told;
        for (const std::string& w : def_at != g_defs.end() ? def_at->warnings : std::vector<std::string>{}) told += w + "\n";
        check(says.empty() ? told.empty() : told.find(says) != std::string::npos, std::string(fields) + " says \"" + says + "\": " + told);
    };
    counted(R"({"events[SpawnImpact].power": 21})", 21.f, "");
    counted(R"({"events[keen::actor::SpawnImpact#0].power": 22})", 22.f, "");
    counted(R"({"events[1].power": 23})", 23.f, "");
    counted(R"({"events[SpawnImpact#*].power": 24})", 24.f, "");
    counted(R"({"events": {"[SpawnImpact#0]": {"power": 25}}})", 25.f, "");
    counted(R"({"events[SpawnImpact#1].power": 26})", 10.f, "its base has 1 SpawnImpact, counted from 0");
    counted(R"({"events[1].nothing": 27})", 10.f, "(\"events[1].nothing\" in the definition)");
    refused(R"([{"event": "SpawnImpact", "fields": {"Time": 0.2}}])", "give the time as the entry's own");
    refused(R"([{"event": "SpawnImpact", "fields": {"time.value": 0.2}}])", "give the time as the entry's own");

    // copied from a clone: the event as that clone's definition has it, without what somebody else's rule does to it there
    check(define_any(KILN_GD_SEQUENCES, kc::gjson::parse(R"({"guid": "60000000-0000-4000-8000-000000000034", "name": "Donor_Loud",
        "base": "Donor_Burst", "fields": {"events[SpawnImpact#0].power": 55}})"), &error) == KILN_OK, "a clone to copy from: " + error);
    const GEntry* loud = greg(KILN_GD_SEQUENCES).lookup("Donor_Loud");
    const auto loud_hit = loud ? live_events(&fake::t_sub_sequence, loud->addr) : std::vector<std::pair<uint32_t, uintptr_t>>{};
    check(loud_hit.size() == 1, "it has one hit");
    if (loud_hit.size() == 1) {
        const float rule = 88.f;
        uint8_t b[4];
        std::memcpy(b, &rule, 4);
        kc::store_put(77, 2, kc::GD_KIND_BASE + KILN_GD_SEQUENCES, loud->id, 0, -1, loud_hit[0].second + 32, 4, b, "another mod's rule");
        kc::store_flush(nullptr);
        check(events_of(loud->addr)[0].power == 88.f, "another mod's rule is on the clone's hit");
    }
    check(one(R"([{"from": "Donor_Loud", "event": "SpawnImpact"}])", &error) == KILN_OK, "copied from a clone: " + error);
    const GEntry* from_clone = greg(KILN_GD_SEQUENCES).lookup("Hits_" + std::to_string(next - 1));
    const auto copied = from_clone ? events_of(from_clone->addr) : std::vector<SeenEvent>{};
    check(copied.size() == 3 && copied[1].power == 55.f && copied[1].label == "burst",
          "the copy has the clone's value: " + (copied.size() == 3 ? std::to_string(copied[1].power) : std::string("?")));

    check(define_any(KILN_GD_SEQUENCES, kc::gjson::parse(R"({"guid": "60000000-0000-4000-8000-000000000037", "name": "Loud_Twice", "base": "Donor_Loud",
        "addEvents": [{"event": "SpawnImpact", "time": 0.4}]})"), &error) == KILN_OK, "a clone's own event once more: " + error);
    const GEntry* pair = greg(KILN_GD_SEQUENCES).lookup("Loud_Twice");
    const auto two = pair ? events_of(pair->addr) : std::vector<SeenEvent>{};
    check(two.size() == 2 && two[0].power == 55.f && two[1].power == 55.f && two[0].guid != two[1].guid, "both have the clone's value");

    // the clone it copies from is defined after it, before a world is there: it waits, and says for what
    const uintptr_t world = std::exchange(fake::world_ptr, uintptr_t{0});
    check(define_any(KILN_GD_SEQUENCES, kc::gjson::parse(R"({"guid": "60000000-0000-4000-8000-000000000035", "name": "Early", "base": "Base_Hits",
        "addEvents": [{"from": "Late", "event": "SpawnImpact"}]})"), &error) == KILN_OK, "defined before its source: " + error);
    check(define_any(KILN_GD_SEQUENCES, kc::gjson::parse(R"({"guid": "60000000-0000-4000-8000-000000000036", "name": "Late", "base": "Donor_Burst",
        "fields": {"events[SpawnImpact#0].power": 56}})"), &error) == KILN_OK, "its source: " + error);
    fake::world_ptr = world;
    const auto early = [&] { return find_def(res_key("60000000-0000-4000-8000-000000000035", fake::t_sequence).first.data()); };
    register_all();
    check(early()->state == "waiting" && early()->problem.find("Late is not built yet") != std::string::npos, "it waits: " + early()->state + " " + early()->problem);
    register_all();
    check(early()->state == "registered", "then it is built: " + early()->state + " " + early()->problem);
    const GEntry* late = greg(KILN_GD_SEQUENCES).lookup("Early");
    const auto waited = late ? events_of(late->addr) : std::vector<SeenEvent>{};
    check(waited.size() == 3 && waited[1].power == 56.f, "with its source's value");

    // a clone of the clone has its events, their values, and one more. Its own "SpawnImpact#0" counts the events its base
    // (the first clone) has: that clone's added hit. The first clone's "SpawnImpact#0" still reaches the game's own hit.
    check(define_any(KILN_GD_SEQUENCES, kc::gjson::parse(R"({"guid": "60000000-0000-4000-8000-000000000032", "name": "Hits_Plus_More",
        "base": "Hits_Plus", "addEvents": [{"from": "Donor_Burst", "event": "SpawnImpact", "time": 0.05}],
        "fields": {"events[SpawnImpact#0].power": 13}})"), &error) == KILN_OK,
          "a clone of the clone: " + error);
    const GEntry* more = greg(KILN_GD_SEQUENCES).lookup("Hits_Plus_More");
    const auto theirs = more ? events_of(more->addr) : std::vector<SeenEvent>{};
    check(theirs.size() == 5 && theirs[0].time == 50'000'000 && theirs[0].power == 99.f, "its own added event, first");
    if (theirs.size() == 5) {
        check(theirs[2].time == 250'000'000 && theirs[2].power == 13.f, "the second clone's value on the first clone's added event");
        check(theirs[3].time == 500'000'000 && theirs[3].power == 12.f, "the first clone's value still on the game's own hit");
    }
}

// A rule that moves an event in time gives the sequence a sorted list. A clone defined again after that still means the events its base has,
// in the base's order.
void test_event_numbers_after_a_move() {
    std::printf("-- test_event_numbers_after_a_move\n");
    const char* base = "10000000-0000-4000-8000-000000000033";
    fake::game_res[res_key(base, fake::t_sequence)] = fake::make_event_sequence(base, "Base_Two", 1'000'000'000, {
        {&fake::t_hit_event, 200'000'000, 0, nullptr, 1.f, "first", 0}, {&fake::t_hit_event, 400'000'000, 0, nullptr, 2.f, "second", 0}});
    next_world_listed(), register_all();
    std::string error;
    kc::gjson def = kc::gjson::parse(R"({"guid": "60000000-0000-4000-8000-000000000033", "name": "Two_Moved", "base": "Base_Two",
        "fields": {"events[SpawnImpact#0].power": 5}})");
    check(define_any(KILN_GD_SEQUENCES, def, &error) == KILN_OK, "a clone of two hits: " + error);
    const GEntry* e = greg(KILN_GD_SEQUENCES).lookup("Two_Moved");
    check(e != nullptr, "the clone is listed");
    if (!e) return;
    // what gamedata_packs.cpp does after a rule set the first hit's time to 0.6: a sorted copy of the list, here in the clone's spare room
    const uintptr_t header = e->addr + 24, list = fake::last_near_room_addr;
    uintptr_t was = 0;
    uint32_t n = 0;
    check(blob_array(header, &was, &n) && n == 2, "two events");
    for (uint32_t i = 0; i < 2 && n == 2; ++i) {
        uint32_t type = 0, size = 0;
        uintptr_t data = 0;
        check(blob_variant(was + (1 - i) * 12, &type, &data, &size), "an event");
        const uintptr_t el = list + i * 12;
        const int32_t rel = static_cast<int32_t>(static_cast<int64_t>(data) - static_cast<int64_t>(el + 4));
        std::memcpy(reinterpret_cast<void*>(el), &type, 4);
        std::memcpy(reinterpret_cast<void*>(el + 4), &rel, 4);
        std::memcpy(reinterpret_cast<void*>(el + 8), &size, 4);
    }
    const int32_t to = static_cast<int32_t>(static_cast<int64_t>(list) - static_cast<int64_t>(header));
    uint8_t sorted[8];
    std::memcpy(sorted, &to, 4), std::memcpy(sorted + 4, &n, 4);
    kc::store_put(99, 1, kc::GD_KIND_BASE + KILN_GD_SEQUENCES, e->id, 0, 0, header, 8, sorted, "order");
    kc::store_flush(nullptr);
    check(events_of(e->addr).size() == 2 && events_of(e->addr)[0].label == "second", "the moved hit is the second now");
    def["fields"]["events[SpawnImpact#0].power"] = 6;
    check(define_any(KILN_GD_SEQUENCES, def, &error) == KILN_OK, "defined again: " + error);
    const auto seen = events_of(e->addr);
    check(seen.size() == 2 && seen[0].label == "second" && seen[0].power == 2.f && seen[1].label == "first" && seen[1].power == 6.f,
          "the first hit's value is still on the first hit");
}

}  // namespace

// A sequence clone whose resource another mod overrides is what that mod serves, with "addEvents" and without: its block is not written
// (the added events are not in it, and the definition says so) and not handed out as free room. A clone without "addEvents" is its
// base's bytes with its own GUID and Kiln's spare room, and nothing else.
void test_sequence_clone_bytes() {
    std::printf("-- test_sequence_clone_bytes\n");
    const ResKey base = res_key("10000000-0000-4000-8000-000000000031", fake::t_sequence);  // Base_Hits
    std::string error;
    const char* plain = "60000000-0000-4000-8000-0000000000a1";
    check(define_any(KILN_GD_SEQUENCES, {{"guid", plain}, {"name", "Hits_Same"}, {"base", "Base_Hits"}}, &error) == KILN_OK, "a clone of the base alone: " + error);
    std::vector<uint8_t> want = fake::game_res.at(base);
    const ResKey own = res_key(plain, fake::t_sequence);
    std::memcpy(want.data(), own.first.data(), 16);
    want.resize(want.size() + kCloneRoom, 0);
    const std::vector<uint8_t>& got = *fake::served_res.at(own);
    check(got == want, "is the base's bytes, its own GUID and the spare room");
    check(fake::last_near_room_size == kCloneRoom && fake::last_near_room_addr == reinterpret_cast<uintptr_t>(got.data()) + got.size() - kCloneRoom,
          "and the spare room is free for lists");
    const auto d = find_def(own.first.data());
    check(d != g_defs.end() && d->warnings.empty() && d->added.empty() && d->layered_subs.empty(), "with no word about added events");

    const char* twin = "60000000-0000-4000-8000-0000000000a4";
    const auto twin_key = res_key(twin, fake::t_sequence);
    auto& same = fake::override_res[twin_key] = want;
    std::memcpy(same.data(), twin_key.first.data(), 16);
    fake::last_near_room_size = 0;
    check(define_any(KILN_GD_SEQUENCES, {{"guid", twin}, {"name", "Hits_Twin"}, {"base", "Base_Hits"}}, &error) == KILN_OK, "identical override");
    check(!fake::last_near_room_size, "byte equality does not make another mod's block free room");

    const auto overridden = [&](const char* guid, const char* name, const char* add) {
        const ResKey key = res_key(guid, fake::t_sequence);
        const std::vector<uint8_t>& over = fake::override_res[key] =
            fake::make_event_sequence(guid, "By_Another_Mod", 1'000'000'000, {{&fake::t_hit_event, 300'000'000, 0, nullptr, 5.f, "theirs", 0}});
        const std::vector<uint8_t> before = over;
        check(over.size() < kCloneRoom, "setup: the override is smaller than a clone's spare room");
        fake::last_near_room_addr = 0, fake::last_near_room_size = 0;
        kc::gjson def = {{"guid", guid}, {"name", name}, {"base", "Base_Hits"}};
        if (add) def["addEvents"] = kc::gjson::parse(add);
        std::string err;
        check(define_any(KILN_GD_SEQUENCES, def, &err) == KILN_OK, std::string(name) + ": " + err);
        const auto it = find_def(key.first.data());
        check(it != g_defs.end() && it->data == reinterpret_cast<uintptr_t>(over.data()) && !it->own, std::string(name) + " is the other mod's override");
        check(!fake::last_near_room_addr && !fake::last_near_room_size && over == before, std::string(name) + ": that block is not written and not free room");
        return it == g_defs.end() ? std::vector<std::string>{} : it->warnings;
    };
    check(overridden("60000000-0000-4000-8000-0000000000a2", "Hits_Theirs", nullptr).empty(), "without added events there is nothing to say");
    const auto said = overridden("60000000-0000-4000-8000-0000000000a3", "Hits_Theirs_Plus", R"([{"event": "SpawnImpact", "time": 0.7, "fields": {"power": 9}}])");
    check(said.size() == 1 && said[0].find("another mod's override is served for Hits_Theirs_Plus") != std::string::npos,
          "the definition says that its added events are left out: " + (said.empty() ? std::string("nothing") : said[0]));
}

void test_sequence_world_override() {
    const char* guid = "60000000-0000-4000-8000-000000000031";  // Hits_Plus, with two added events
    const auto key = res_key(guid, fake::t_sequence);
    const auto id = kc::fnv1a(key.first.data(), 16);
    const auto own = reinterpret_cast<uintptr_t>(fake::served_res.at(key)->data());
    auto& other = fake::override_res[key] = fake::make_event_sequence(guid, "Another", 1'000'000'000,
        {{&fake::t_hit_event, 300'000'000, 0, nullptr, 5.f, "theirs", 0}});
    const auto served = reinterpret_cast<uintptr_t>(other.data());
    // This clone was covered from its first put. Its own bytes have never been served before.
    const auto hidden = res_key("60000000-0000-4000-8000-0000000000a3", fake::t_sequence);
    auto uncovered = fake::override_res.extract(hidden);
    next_world_listed(), register_all();
    const auto d = find_def(key.first.data());
    check(d != g_defs.end() && d->own == own && d->data == served, "the next world's override is served without losing the clone's own block");
    check(fake::sequence_map->find(id) == served, "the game's sequence registry follows the override too");
    const auto* visible = greg(KILN_GD_SEQUENCES).get(kc::fnv1a(hidden.first.data(), 16));
    check(visible && events_of(visible->addr).size() == 3 && events_of(visible->addr)[2].power == 9.f,
          "an initially covered clone gets its own added fields when uncovered");
    auto retired = fake::override_res.extract(key);  // the asset service retains bytes across worlds
    next_world_listed(), register_all();
    check(d != g_defs.end() && d->data == own && fake::sequence_map->find(id) == own, "removing the override restores the clone");
    const auto* e = greg(KILN_GD_SEQUENCES).get(id);
    check(e && events_of(e->addr).size() == 4 && events_of(e->addr)[1].power == 44.f, "its added event and fields return with it");
}

void test_event_bounds() {
    const auto key = res_key("10000000-0000-4000-8000-000000000031", fake::t_sequence);
    const auto& base = fake::game_res.at(key);
    std::string why;
    SeqLayout layout;
    check(seq_layout(&fake::t_sequence, &layout, &why), "the sequence's reflected layout is readable");
    const auto readable = [&](const std::vector<uint8_t>& bytes) {
        uint32_t count = 0;
        size_t at = 0;
        std::vector<EventAt> events;
        return read_sub(bytes.data(), bytes.size(), layout, 0, &count, &at, &events, &why);
    };
    auto bytes = base;
    int32_t rel = 0;
    std::memcpy(&rel, bytes.data() + 56, 4);
    std::memset(bytes.data() + 56 + rel + 4, 0, 4);
    check(!readable(bytes), "a nonempty event cannot point to its own offset word");
    bytes = base;
    const uint32_t count = 64;
    std::memcpy(bytes.data() + 20, &count, 4);
    check(!readable(bytes), "the full sub-sequence span must fit before a new list is appended");
    bytes = base;
    std::memset(bytes.data() + 56, 0, 4);
    check(!readable(bytes), "a nonempty event list needs an offset");
}

int main() {
    setup_world();
    test_copy_components();
    test_logic_entity_type_clone();
    test_empty_grow_arrays();
    test_forward_template_refs();
    test_blocks_owner_base_resolution_and_remove_components();
    test_missing_thing_stand_in();
    test_span_arena_runtime_clone_refusal();
    test_clone_with_an_override_waiting();
    test_overrides_between_worlds();
    test_placeholder_taken_over();
    test_placeholder_for_a_refused_perk();
    test_perk_id_of_another();
    test_strip_combat_colliders();
    test_added_events();
    test_event_numbers_after_a_move();
    test_sequence_clone_bytes();
    test_sequence_world_override();
    test_event_bounds();
    std::printf("clone-components-test: %d checks passed, %d failed\n", checks - failed, failed);
    return failed ? 1 : 0;
}
