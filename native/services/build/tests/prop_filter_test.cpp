// SPDX-License-Identifier: MIT
// Exhaustive host test for native/services/build/props.cpp prop filtering.
// Compiles the real production fill_info, prop_info, prop_remove, props_in_box, prop_geometry, props_overlapping,
// and template_is_living against synthetic entities modelled on Hotfix 9 build 27410843.
#define KILN_BUILD_PROP_BOUNDS_TEST
#define KILN_BUILD_PROP_FILTER_TEST
#include "../props.cpp"

#include <cassert>
#include <cstdio>
#include <cstring>
#include <set>
#include <string>
#include <unordered_map>
#include <vector>

namespace {

uint32_t h_ecs(std::string_view name) {
    uint32_t h = 0x811c9dc5u;
    for (unsigned char c : std::string("keen::ecs::") + std::string(name)) {
        h ^= c;
        h *= 0x01000193u;
    }
    return h;
}

struct FakeEntity {
    KilnEntity id = 0;
    KilnEntity parent = 0;
    uint8_t tpl_id = 0;
    std::string name;
    uint32_t kind = KILN_TEMPLATE_OTHER;
    uint32_t tpl_flags = KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY;
    uint32_t family = 0;
    KilnVec3 pos{5, 5, 5};
    uint32_t used_item = 0;
    std::set<uint32_t> comps;
    std::set<uint32_t> tpl_comps;
    bool missing_template = false;
    bool multi_mode_collider = false;
    double collider_offset_x = 0;
    bool zero_used_item = false;
    bool helper_link = false;
};

struct FakeEnumEntry {
    const char* name;
    int64_t value;
};

KilnApi g_test_api{};
KilnSpawnApi g_test_spawn{};
KilnWorldApi g_test_world{};
KilnQueriesApi g_test_queries{};
KilnModelRefApi g_test_model{};
KilnGamedataApi g_test_gd{};
KilnTypesApi g_test_types_default{};
KilnTypesApi g_test_types_renumbered{};
const KilnTypesApi* g_active_types = &g_test_types_default;
uint32_t g_test_side = KILN_SIDE_CLIENT;
std::vector<FakeEnumEntry> g_family_enum_default;
std::vector<FakeEnumEntry> g_family_enum_renumbered;
std::unordered_map<KilnEntity, FakeEntity> g_entities;
std::unordered_map<uint8_t, FakeEntity> g_templates;
std::unordered_map<uint32_t, uint8_t> g_gd_by_id;
std::vector<KilnEntity> g_destroyed;
std::unordered_map<KilnEntity, uint32_t> g_comp_reads;
std::unordered_map<KilnEntity, uint32_t> g_tpl_comp_reads;
bool g_fail_destroy = false;
int g_last_log_level = -1;

int g_family_type_default_tag = 1;
int g_family_type_renumbered_tag = 2;
const KilnType* kFamilyTypeDefault = reinterpret_cast<const KilnType*>(&g_family_type_default_tag);
const KilnType* kFamilyTypeRenumbered = reinterpret_cast<const KilnType*>(&g_family_type_renumbered_tag);

const void* test_service(KilnStr key, uint32_t) {
    const auto s = kb::sv(key);
    if (s == KILN_QUERIES_SERVICE) return &g_test_queries;
    if (s == KILN_MODEL_REF_SERVICE) return &g_test_model;
    if (s == KILN_GAMEDATA_SERVICE) return &g_test_gd;
    if (s == KILN_TYPES_SERVICE) return g_active_types;
    return nullptr;
}

void init_types_table(KilnTypesApi* api) { api->header = {sizeof *api, KILN_TYPES_VERSION}; }

void add_entity(FakeEntity e) {
    if (!e.missing_template) {
        uint8_t guid[16]{};
        guid[0] = e.tpl_id;
        g_gd_by_id[kmr::fnv_guid(guid)] = e.tpl_id;
        g_templates[e.tpl_id] = e;
    }
    g_entities[e.id] = std::move(e);
}

void clear_world() {
    g_entities.clear();
    g_templates.clear();
    g_gd_by_id.clear();
    g_destroyed.clear();
    g_comp_reads.clear();
    g_tpl_comp_reads.clear();
    g_fail_destroy = false;
    g_last_log_level = -1;
    g_test_world.header = {sizeof g_test_world, KILN_WORLD_VERSION};
    g_active_types = &g_test_types_default;
    g_test_side = KILN_SIDE_CLIENT;
}

void init_fakes() {
    g_family_enum_default = {
        {"None", 0},       {"Animal", 1},      {"Altar", 2},      {"Container", 3}, {"Factory", 4},
        {"LootPickup", 5}, {"Npc", 6},         {"Npc_Townsfolk", 7}, {"Plant", 8},  {"Prop", 9},
        {"Sign", 10},      {"Switch", 11},     {"Teleporter", 12}, {"Tombstone", 13}, {"Water", 14},
    };
    g_family_enum_renumbered = {
        {"None", 0},       {"Prop", 1},        {"Container", 2},  {"Altar", 3},     {"Animal", 9},
        {"Npc", 12},       {"Npc_Townsfolk", 13}, {"LootPickup", 15},
    };

    g_test_api.size = sizeof g_test_api;
    g_test_api.service = &test_service;
    g_test_api.side = [] { return g_test_side; };
    g_test_api.feature = [](KilnStr) { return true; };

    init_types_table(&g_test_types_default);
    g_test_types_default.type_by_name = [](KilnStr name) -> const KilnType* {
        return kb::sv(name) == "keen::ecs::TemplateFamily" ? kFamilyTypeDefault : nullptr;
    };
    g_test_types_default.type_info = [](const KilnType* ty, KilnTypeInfo* out) -> KilnResult {
        if (ty != kFamilyTypeDefault) return KILN_ERR_NOT_FOUND;
        out->kind = KILN_TYPE_ENUM;
        out->field_count = static_cast<uint32_t>(g_family_enum_default.size());
        out->type_size = 1;
        return KILN_OK;
    };
    g_test_types_default.type_enum = [](const KilnType* ty, uint32_t idx, KilnStr* name, int64_t* val) -> KilnResult {
        if (ty != kFamilyTypeDefault || idx >= g_family_enum_default.size()) return KILN_ERR_NOT_FOUND;
        *name = kb::kstr(g_family_enum_default[idx].name);
        *val = g_family_enum_default[idx].value;
        return KILN_OK;
    };

    init_types_table(&g_test_types_renumbered);
    g_test_types_renumbered.type_by_name = [](KilnStr name) -> const KilnType* {
        return kb::sv(name) == "keen::ecs::TemplateFamily" ? kFamilyTypeRenumbered : nullptr;
    };
    g_test_types_renumbered.type_info = [](const KilnType* ty, KilnTypeInfo* out) -> KilnResult {
        if (ty != kFamilyTypeRenumbered) return KILN_ERR_NOT_FOUND;
        out->kind = KILN_TYPE_ENUM;
        out->field_count = static_cast<uint32_t>(g_family_enum_renumbered.size());
        out->type_size = 1;
        return KILN_OK;
    };
    g_test_types_renumbered.type_enum = [](const KilnType* ty, uint32_t idx, KilnStr* name,
                                           int64_t* val) -> KilnResult {
        if (ty != kFamilyTypeRenumbered || idx >= g_family_enum_renumbered.size()) return KILN_ERR_NOT_FOUND;
        *name = kb::kstr(g_family_enum_renumbered[idx].name);
        *val = g_family_enum_renumbered[idx].value;
        return KILN_OK;
    };

    g_test_world.header = {sizeof g_test_world, KILN_WORLD_VERSION};
    g_test_world.server_world = [] { return uintptr_t{100}; };
    g_test_world.in_program = [] { return uint32_t{0}; };
    g_test_world.game_world_session = [](uint32_t) { return uint64_t{1}; };
    g_test_world.entity_count = [] { return static_cast<uint32_t>(g_entities.size()); };
    g_test_world.transform = [](KilnEntity id, KilnTransform* t) -> KilnResult {
        auto it = g_entities.find(id);
        if (it == g_entities.end()) return KILN_ERR_NOT_FOUND;
        t->position = it->second.pos;
        t->rotation[0] = t->rotation[1] = t->rotation[2] = 0;
        t->rotation[3] = 1;
        t->scale[0] = t->scale[1] = t->scale[2] = 1;
        return KILN_OK;
    };
    g_test_world.component = [](KilnEntity id, uint32_t hash, uint32_t* sz) -> const void* {
        static uint8_t tag = 1;
        static uint32_t zero_item = 0;
        ++g_comp_reads[id];
        auto it = g_entities.find(id);
        if (it == g_entities.end()) return nullptr;
        if (hash == kb::kUsedItem && (it->second.used_item || it->second.zero_used_item)) {
            if (sz) *sz = sizeof(uint32_t);
            return it->second.used_item ? &it->second.used_item : &zero_item;
        }
        if (it->second.comps.count(hash)) {
            if (sz) *sz = 1;
            return &tag;
        }
        return nullptr;
    };
    g_test_world.template_component = [](KilnEntity id, uint32_t hash, uint32_t* sz) -> const void* {
        static uint8_t tag = 1;
        ++g_tpl_comp_reads[id];
        // Real native/services/world/entities.cpp looks up reflected_size(hash) via kiln.types and returns nullptr when
        // kiln.types is unavailable.
        if (!g_active_types) return nullptr;
        auto it = g_entities.find(id);
        if (it == g_entities.end()) return nullptr;
        if (it->second.tpl_comps.count(hash)) {
            if (sz) *sz = 1;
            return &tag;
        }
        return nullptr;
    };

    g_test_spawn.header = {sizeof g_test_spawn, KILN_SPAWN_VERSION};
    g_test_spawn.find = [](const KilnGuid*, KilnStr, KilnVec3, double, KilnEntity* out, size_t cap,
                           size_t* n) -> KilnResult {
        size_t i = 0;
        for (const auto& [id, _] : g_entities) {
            if (out && i < cap) out[i] = id;
            ++i;
        }
        if (n) *n = i;
        return out && i > cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
    };
    g_test_spawn.entity_info = [](KilnEntity id, KilnEntitySnapshot* s) -> KilnResult {
        auto it = g_entities.find(id);
        if (it == g_entities.end()) return KILN_ERR_NOT_FOUND;
        if (it->second.helper_link) {
            s->parent = it->second.parent;
            return KILN_ERR_NOT_FOUND;
        }
        s->has_template = 1;
        std::memset(s->template_guid.b, 0, sizeof s->template_guid.b);
        s->template_guid.b[0] = it->second.tpl_id;
        s->position = it->second.pos;
        s->rotation[3] = 1;
        s->parent = it->second.parent;
        return KILN_OK;
    };
    g_test_spawn.template_get = [](const KilnGuid* g, KilnTemplateInfo* t) -> KilnResult {
        auto it = g_templates.find(g->b[0]);
        if (it == g_templates.end()) return KILN_ERR_NOT_FOUND;
        t->kind = it->second.kind;
        t->guid = *g;
        t->flags = it->second.tpl_flags;
        t->family = (it->second.tpl_flags & KILN_TEMPLATE_FLAG_FAMILY) ? it->second.family : 0;
        std::snprintf(t->name, sizeof t->name, "%s", it->second.name.c_str());
        return KILN_OK;
    };
    g_test_spawn.destroy = [](KilnEntity id) -> KilnResult {
        if (g_fail_destroy) return KILN_ERR_INTERNAL;
        auto it = g_entities.find(id);
        if (it == g_entities.end()) return KILN_ERR_NOT_FOUND;
        g_destroyed.push_back(id);
        g_entities.erase(it);
        return KILN_OK;
    };

    g_test_queries.header = {sizeof g_test_queries, KILN_QUERIES_VERSION};
    g_test_queries.coverage = [](uint32_t, const KilnVec3*, const KilnVec3*, KilnQueryCoverage* c) -> KilnResult {
        c->resident = 1;
        c->cells = 1;
        return KILN_OK;
    };

    g_test_model.header = {sizeof g_test_model, KILN_MODEL_REF_VERSION};
    g_test_model.status = [](KilnModelRefStatus* s) -> KilnResult { s->layout_ok = 1; return KILN_OK; };
    g_test_model.resolve = [](const KilnModelRef* ref, KilnModelDescriptor* d) -> KilnResult {
        d->flags = KILN_MODEL_HAS_MODEL | KILN_MODEL_HAS_BOUNDS | KILN_MODEL_HAS_GEOMETRY | KILN_MODEL_HAS_TEMPLATE;
        std::memcpy(d->template_guid, ref->template_guid, 16);
        d->model_guid[0] = ref->template_guid[0];
        d->generation = 1;
        d->source = KILN_MODEL_SOURCE_RESOURCE;
        d->lod_count = d->mesh_count = d->material_count = 1;
        d->local_min[0] = d->local_min[1] = d->local_min[2] = -0.5f;
        d->local_max[0] = d->local_max[1] = d->local_max[2] = 0.5f;
        return KILN_OK;
    };

    g_test_gd.header = {sizeof g_test_gd, KILN_GAMEDATA_VERSION};
    g_test_gd.count = [](uint32_t section) -> uint32_t {
        return section == KILN_GD_TEMPLATES ? static_cast<uint32_t>(g_templates.size()) : 0u;
    };
    g_test_gd.find = [](uint32_t section, KilnStr key, KilnGdEntry* out) -> KilnResult {
        if (section != KILN_GD_TEMPLATES || !out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
        for (const auto& [id, tpl_id] : g_gd_by_id) {
            char hex[16]{};
            std::snprintf(hex, sizeof hex, "0x%08x", id);
            if (kb::sv(key) != hex) continue;
            out->section = section;
            out->id = id;
            std::memset(out->guid, 0, sizeof out->guid);
            out->guid[0] = tpl_id;
            return KILN_OK;
        }
        return KILN_ERR_NOT_FOUND;
    };
    g_test_gd.get_json = [](uint32_t section, uint32_t id, KilnStr path, char* buf, size_t cap,
                            size_t* len) -> KilnResult {
        if (section != KILN_GD_TEMPLATES || kb::sv(path) != "ColliderResourceComponent") return KILN_ERR_NOT_FOUND;
        auto it = g_gd_by_id.find(id);
        if (it == g_gd_by_id.end()) return KILN_ERR_NOT_FOUND;
        const auto& tpl = g_templates.at(it->second);
        std::string data;
        if (tpl.multi_mode_collider) {
            // Mirror real living animal/NPC templates (modes.size() > 1): must be filtered before decode so complete stays true.
            data = R"({"type":"keen::ecs::ColliderResourceComponent","value":{"colliders":[{"attachmentSlot":"Root","dataArray":[]},{"attachmentSlot":"Root","dataArray":[]}]}})";
        } else {
            char off[64]{};
            std::snprintf(off, sizeof off, "%.17g", tpl.collider_offset_x);
            data = std::string(R"({"type":"keen::ecs::ColliderResourceComponent","value":{"colliders":[{"attachmentSlot":"Root","dataArray":[{"$type":"BoxColliderData","enabled":true,"offset":{"x":)") +
                   off + R"(,"y":0,"z":0},"orientation":{"x":0,"y":0,"z":0,"w":1},"shape":{"halfSize":{"x":0.5,"y":0.5,"z":0.5}}}]}]}})";
        }
        if (len) *len = data.size();
        if (cap <= data.size()) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(buf, data.c_str(), data.size() + 1);
        return KILN_OK;
    };
}

std::set<KilnEntity> box_ids(uint32_t filter) {
    std::vector<KilnBuildPropInfo> out(64);
    for (auto& o : out) o.size = sizeof o;
    size_t count = 0;
    const KilnResult rc = kb::props_in_box({0, 0, 0}, {10, 10, 10}, filter, out.data(), out.size(), &count);
    assert(rc == KILN_OK);
    std::set<KilnEntity> ids;
    for (size_t i = 0; i < count; ++i) ids.insert(out[i].entity);
    return ids;
}

std::set<KilnEntity> overlap_ids(uint32_t filter, KilnBuildOverlapResult* out_res = nullptr,
                                 uint32_t extent = KILN_BUILD_EXTENT_MODEL) {
    KilnBuildOverlapQuery q{};
    q.size = sizeof q;
    q.extent = extent;
    q.filter = filter;
    q.min = {0, 0, 0};
    q.max = {10, 10, 10};
    std::vector<KilnBuildPropGeometry> hits(64);
    for (auto& h : hits) h.size = sizeof h;
    KilnBuildOverlapResult r{};
    r.size = sizeof r;
    const KilnResult rc = kb::props_overlapping(&q, hits.data(), hits.size(), &r);
    assert(rc == KILN_OK);
    if (out_res) *out_res = r;
    std::set<KilnEntity> ids;
    for (uint32_t i = 0; i < r.count; ++i) ids.insert(hits[i].prop.entity);
    return ids;
}

void assert_eq_set(const char* label, const std::set<KilnEntity>& got, const std::set<KilnEntity>& want) {
    if (got == want) return;
    std::fprintf(stderr, "FAIL [%s]: got {", label);
    for (KilnEntity id : got) std::fprintf(stderr, " %u", id);
    std::fprintf(stderr, " }, want {");
    for (KilnEntity id : want) std::fprintf(stderr, " %u", id);
    std::fprintf(stderr, " }\n");
    std::fflush(stderr);
    assert(false);
}

}  // namespace

namespace kb {
const KilnApi* g_api = &g_test_api;
const KilnSpawnApi* g_spawn = &g_test_spawn;
const KilnWorldApi* g_world = &g_test_world;
KilnOwner g_owner{};
Features F{};
Stats S{};
bool world_running() { return true; }
bool tick_thread() { return true; }
uintptr_t server_world() { return 100; }
uint32_t fnv1a(std::string_view s, uint32_t h) {
    for (unsigned char c : s) h = (h ^ c) * 0x01000193u;
    return h;
}
void logf(int level, const char*, ...) { g_last_log_level = level; }
bool seh_copy(void* dst, const void* src, size_t n) { std::memcpy(dst, src, n); return true; }
}  // namespace kb

int main() {
    init_fakes();
    kb::F.props = kb::F.read = true;

    const uint32_t kIsTame = h_ecs("IsTame");
    const uint32_t kDynamicWildlife = h_ecs("DynamicWildlife");
    const uint32_t kAnimalSaved = h_ecs("AnimalSaved");
    const uint32_t kAnimal = h_ecs("Animal");
    const uint32_t kWildlife = h_ecs("Wildlife");
    const uint32_t kActiveNpcState = h_ecs("ActiveNpcState");
    const uint32_t kActiveNpcStateSaved = h_ecs("ActiveNpcStateSaved");
    const uint32_t kNewCharacterSetup = h_ecs("NewCharacterSetup");
    const uint32_t kActor = h_ecs("Actor");
    const uint32_t kNpcCommon = h_ecs("NpcCommon");
    const uint32_t kFaction = h_ecs("Faction");
    const uint32_t kHealth = h_ecs("Health");
    const uint32_t kProjectile = h_ecs("Projectile");
    const uint32_t kFoodBait = h_ecs("FoodBait");
    const uint32_t kDoNotSave = h_ecs("DoNotSave");
    const uint32_t kLifeTime = h_ecs("LifeTime");
    const uint32_t kDespawnLink = h_ecs("DespawnLink");
    const uint32_t kSlotAttachment = h_ecs("SlotAttachment");
    const uint32_t kServerSlotAttachment = h_ecs("ServerSlotAttachment");
    const uint32_t kEntityAttachment = h_ecs("EntityAttachment");

    // ---- 1. Full mixed world: animals, pets, NPCs, projectiles, bait, transient effects, pickups, and real props ----
    clear_world();
    // Player entity id (1..1023)
    add_entity({7, 0, 1, "1_Player_AG2", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 0, {5, 5, 5}, 0, {kActor}, {}});
    // Placed farm goat (exact build 27410843 profile: kind=OTHER, family=Animal, UsedItem=3759274245, no DoNotSave, multi-mode collider)
    add_entity({2001, 0, 2, "PLACEMENT_HELPER_T1_Animal_Farm_Goat", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 1 /*Animal*/, {5, 5, 5}, 3759274245u,
                {kIsTame, kDynamicWildlife, kAnimalSaved, kActor, kNpcCommon, kFaction, kHealth}, {kAnimal, kWildlife},
                false, true});
    // Placed pet dog & pet cat (multi-mode collider)
    add_entity({2002, 0, 3, "PLACEMENT_HELPER_Animal_Pet_Dog_01_bright", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 1 /*Animal*/, {5, 5, 5}, 0x1002u,
                {kIsTame, kDynamicWildlife, kAnimalSaved, kActor}, {kAnimal, kWildlife}, false, true});
    add_entity({2003, 0, 4, "PLACEMENT_HELPER__Pet_Cat_01_dark", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 1 /*Animal*/, {5, 5, 5}, 0x1003u,
                {kIsTame, kDynamicWildlife, kAnimalSaved, kActor}, {kAnimal, kWildlife}, false, true});
    // Wild/modded animal with kind=OTHER, family=None, only DynamicWildlife + IsTame
    add_entity({2004, 0, 5, "Custom_Tamed_Beast", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 0 /*None*/, {5, 5, 5}, 0x1004u,
                {kIsTame, kDynamicWildlife}, {}, false, true});
    // NPC with kind=OTHER, family=Npc / Npc_Townsfolk (multi-mode collider)
    add_entity({2005, 0, 6, "Base_NPC_Workshop", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 6 /*Npc*/, {5, 5, 5}, 0x1005u,
                {kActor, kNpcCommon, kFaction}, {}, false, true});
    add_entity({2006, 0, 7, "Base_NPC_Townfolk", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 7 /*Npc_Townsfolk*/, {5, 5, 5}, 0x1006u,
                {kActor, kNpcCommon, kFaction}, {}, false, true});
    // Flying arrow projectile (Projectile in template_component, DoNotSave + LifeTime, UsedItem)
    add_entity({2007, 0, 8, "Projectile_Player_ArrowT0_Wood", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_DO_NOT_SAVE | KILN_TEMPLATE_FLAG_LIFETIME |
                    KILN_TEMPLATE_FLAG_FAMILY,
                0 /*None*/, {5, 5, 5}, 0x1007u, {kDoNotSave, kLifeTime}, {kProjectile}});
    // Animal food bait (FoodBait in template_component, DoNotSave, NO LifeTime, UsedItem)
    add_entity({2008, 0, 9, "FoodBait_T1_Goat", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_DO_NOT_SAVE | KILN_TEMPLATE_FLAG_FAMILY, 0 /*None*/,
                {5, 5, 5}, 0x1008u, {kDoNotSave}, {kFoodBait}});
    // Combat spell totem (family=Prop, kind=PROP, UsedItem, DoNotSave + LifeTime)
    add_entity({2009, 0, 10, "Prop_Player_Ally_Totem_Projectile_Fire_1", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_DO_NOT_SAVE | KILN_TEMPLATE_FLAG_LIFETIME |
                    KILN_TEMPLATE_FLAG_FAMILY,
                9 /*Prop*/, {5, 5, 5}, 0x1009u, {kActor, kDoNotSave, kLifeTime}, {}});
    // Consumable firework shooter (family=Switch, kind=OTHER, UsedItem, LifeTime only, NO DoNotSave)
    add_entity({2010, 0, 11, "Player_Consumable_Fireworks_01_Shooter_purple", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_LIFETIME | KILN_TEMPLATE_FLAG_FAMILY, 11 /*Switch*/,
                {5, 5, 5}, 0x100au, {kActor, kLifeTime}, {}});
    // Unsaved visual glider / spell attribute change (DoNotSave, NO LifeTime, UsedItem)
    add_entity({2011, 0, 12, "Base_ResourceAttributeChange", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_DO_NOT_SAVE | KILN_TEMPLATE_FLAG_FAMILY, 0 /*None*/,
                {5, 5, 5}, 0x100bu, {}, {}});
    // Transient-spawned prop (saved template, per-entity DoNotSave + UsedItem)
    add_entity({2012, 0, 13, "Prop_Deco_Barrel_Transient", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x100cu, {kDoNotSave},
                {}});
    // Loose pickups: kind=PICKUP and family=LootPickup (including Prop_*_Lootpickup lore books, even with UsedItem)
    add_entity({2013, 0, 14, "Base_LootPickup_RandomLoot_Generic", KILN_TEMPLATE_PICKUP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_DO_NOT_SAVE | KILN_TEMPLATE_FLAG_FAMILY,
                5 /*LootPickup*/, {5, 5, 5}, 0x100du, {}, {}});
    add_entity({2014, 0, 15, "Prop_Deco_Villageprops_Book_01_Lootpickup", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 5 /*LootPickup*/, {5, 5, 5}, 0x100eu, {}, {}});
    // Baby farm animal and tamed fish (family=Animal, UsedItem)
    add_entity({2015, 0, 16, "Animal_Baby_T1_Goat", KILN_TEMPLATE_CREATURE,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 1 /*Animal*/, {5, 5, 5}, 0x100fu,
                {kIsTame, kAnimalSaved, kActor, kNpcCommon}, {kAnimal}});
    add_entity({2016, 0, 17, "Animal_wildlife_Fish_T1_common_01_tame", KILN_TEMPLATE_CREATURE,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 1 /*Animal*/, {5, 5, 5}, 0x1010u,
                {kIsTame, kActor}, {kWildlife}});
    // Modded pet with concrete prop family=Prop + IsTame MUST STILL be excluded as living!
    add_entity({2017, 0, 18, "Mod_PropFamily_Pet", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x1011u, {kIsTame}, {}});
    // Living enemy with family=None (must NOT be misclassified as non-living prop)
    add_entity({2018, 0, 19, "Enemy_Fell_Warrior", KILN_TEMPLATE_CREATURE,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 0 /*None*/, {5, 5, 5}, 0, {kActor}, {}});
    // Child attachment of living farm goat (2001) and of player (7): must be refused by prop_remove / prop_geometry
    add_entity({2019, 2001, 20, "Prop_Goat_Bell_Attachment", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x1012u, {}, {}});
    add_entity({2020, 7, 38, "Visuals_Player_Held_Lantern", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_DO_NOT_SAVE | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/,
                {5, 5, 5}, 0, {kDespawnLink}, {kSlotAttachment}});
    // Player-planted fruit tree (family=Container, saved, UsedItem -> MUST be preserved)
    add_entity({3012, 0, 32, "Scatter_Loot_Desert_Above_Datepalm_01_e_fruits_harvest_PlayerPlanted_Refill",
                KILN_TEMPLATE_OTHER, KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 3 /*Container*/, {5, 5, 5},
                0x200cu, {}, {}});
    // Player-placed animal feeders (Hotfix 9 exact profile: name starts with "Animal_" -> kind=CREATURE in kiln.spawn,
    // but TemplateFamily=Container and zero living components -> MUST be preserved as props with normalized kind=PROP!)
    add_entity({3013, 0, 33, "Animal_Feeding_Feeder_Farming_Goat", KILN_TEMPLATE_CREATURE,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 3 /*Container*/, {5, 5, 5}, 0x200du, {}, {}});
    add_entity({3014, 0, 34, "Animal_Feeding_Feeder_Cat", KILN_TEMPLATE_CREATURE,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 3 /*Container*/, {5, 5, 5}, 0x200eu, {}, {}});
    // Static POI props whose names trigger kiln.spawn's CREATURE/NPC prefixes but have concrete Prop/Switch families:
    add_entity({3015, 0, 35, "Enemy_Corpse_Scavenger_01_a", KILN_TEMPLATE_CREATURE,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0, {kHealth}, {}});
    add_entity({3016, 0, 36, "NPC_unlock_Soul_knowledge_SpawnStatue", KILN_TEMPLATE_NPC,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0, {}, {}});
    add_entity({3017, 0, 37, "NPC_unlock_Soul_knowledge", KILN_TEMPLATE_NPC,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 11 /*Switch*/, {5, 5, 5}, 0, {}, {}});

    // Legitimate placed props (MUST ALL be preserved):
    add_entity({3001, 0, 21, "Prop_Decoration_T1_Storage_24", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 3 /*Container*/, {5, 5, 5}, 0x2001u, {}, {}});
    add_entity({3002, 0, 22, "Home_Base_FlameAltar", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 2 /*Altar*/, {5, 5, 5}, 0x2002u,
                {kb::kBaseId, kActor, kNpcCommon}, {}});
    add_entity({3003, 0, 23, "Launcher_Wall_Playerlogic", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 11 /*Switch*/, {5, 5, 5}, 0x2003u,
                {kActor, kFaction}, {}});
    add_entity({3004, 0, 24, "T1_Plant_Growth_Corn", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 8 /*Plant*/, {5, 5, 5}, 0x2004u, {}, {}});
    add_entity({3005, 0, 25, "T1_Forge_Factory", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 4 /*Factory*/, {5, 5, 5}, 0x2005u, {kHealth}, {}});
    add_entity({3006, 0, 26, "Base_Sign_Writable_Wall", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 10 /*Sign*/, {5, 5, 5}, 0x2006u, {}, {}});
    add_entity({3007, 0, 27, "WaterDispenser_1024_PLAYER", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 14 /*Water*/, {5, 5, 5}, 0x2007u, {}, {}});
    add_entity({3008, 0, 28, "Animated_Watermill_01_small", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x2008u, {kFaction}, {}});
    // Legitimate child entity of 3001 (must be skipped in root queries because parent != 0, but allowed in direct calls)
    add_entity({3009, 3001, 29, "Prop_Child_Lantern", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x2009u, {}, {}});
    // Legitimate static POI prop (no UsedItem, saved)
    add_entity({3010, 0, 30, "Prop_Ancients_Brazier_01_Ground_On", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0, {}, {}});
    // Legitimate POI world flower (no UsedItem, DoNotSave, no LifeTime)
    add_entity({3011, 0, 31, "Deco_Flower_medium_Grass_01_a", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_DO_NOT_SAVE | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/,
                {5, 5, 5}, 0, {}, {}});

    const std::set<KilnEntity> want_placed = {3001, 3002, 3003, 3004, 3005, 3006, 3007, 3008, 3012, 3013, 3014};
    const std::set<KilnEntity> want_saved = {3001, 3002, 3003, 3004, 3005, 3006, 3007, 3008, 3010, 3012, 3013, 3014,
                                             3015, 3016, 3017};
    const std::set<KilnEntity> want_static = {2011, 2012, 3001, 3002, 3003, 3004, 3005, 3006, 3007, 3008, 3010, 3011,
                                              3012, 3013, 3014, 3015, 3016, 3017};
    const std::set<KilnEntity> want_all = {2009, 2010, 2011, 2012, 2013, 2014, 3001, 3002, 3003, 3004, 3005, 3006, 3007,
                                           3008, 3010, 3011, 3012, 3013, 3014, 3015, 3016, 3017};

    // props_in_box and props_overlapping must agree on every filter!
    assert_eq_set("box(PLACED)", box_ids(KILN_BUILD_PROPS_PLACED), want_placed);
    assert_eq_set("box(PLACED|ALL)", box_ids(KILN_BUILD_PROPS_PLACED | KILN_BUILD_PROPS_ALL), want_placed);
    assert_eq_set("box(SAVED)", box_ids(KILN_BUILD_PROPS_SAVED), want_saved);
    assert_eq_set("box(STATIC)", box_ids(0), want_static);
    assert_eq_set("box(ALL)", box_ids(KILN_BUILD_PROPS_ALL), want_all);

    KilnBuildOverlapResult res{};
    for (uint32_t extent : {uint32_t{KILN_BUILD_EXTENT_MODEL}, uint32_t{KILN_BUILD_EXTENT_COLLIDER}}) {
        assert_eq_set("overlap(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, extent), want_placed);
        assert(res.complete && res.undecided == 0 && res.scanned == want_placed.size());
        assert_eq_set("overlap(PLACED|ALL)", overlap_ids(KILN_BUILD_PROPS_PLACED | KILN_BUILD_PROPS_ALL, &res, extent),
                      want_placed);
        assert(res.complete && res.undecided == 0 && res.scanned == want_placed.size());
        assert_eq_set("overlap(SAVED)", overlap_ids(KILN_BUILD_PROPS_SAVED, &res, extent), want_saved);
        assert(res.complete && res.undecided == 0 && res.scanned == want_saved.size());
        assert_eq_set("overlap(STATIC)", overlap_ids(0, &res, extent), want_static);
        assert(res.complete && res.undecided == 0 && res.scanned == want_static.size());
        assert_eq_set("overlap(ALL)", overlap_ids(KILN_BUILD_PROPS_ALL, &res, extent), want_all);
        assert(res.complete && res.undecided == 0 && res.scanned == want_all.size());
    }

    // prop_info: KILN_BUILD_PROP_PLACED must be clear on every living/pickup/projectile/bait/transient entity,
    // and set on every legitimate placed prop; out->kind must reflect classified reality so managed guards agree.
    for (KilnEntity id : {2001u, 2002u, 2003u, 2004u, 2005u, 2006u, 2007u, 2008u, 2009u, 2010u, 2011u, 2012u, 2013u,
                          2014u, 2015u, 2016u, 2017u, 2018u, 3010u, 3011u, 3015u, 3016u, 3017u}) {
        KilnBuildPropInfo info{};
        info.size = sizeof info;
        assert(kb::prop_info(id, &info) == KILN_OK);
        assert((info.flags & KILN_BUILD_PROP_PLACED) == 0);
    }
    for (KilnEntity id : want_placed) {
        KilnBuildPropInfo info{};
        info.size = sizeof info;
        assert(kb::prop_info(id, &info) == KILN_OK);
        assert((info.flags & KILN_BUILD_PROP_PLACED) != 0);
        assert((info.flags & KILN_BUILD_PROP_SAVED) != 0);
        assert(info.kind != KILN_TEMPLATE_CREATURE && info.kind != KILN_TEMPLATE_NPC &&
               info.kind != KILN_TEMPLATE_PICKUP);
    }
    // Check normalized kind on feeders/corpses/statues (PROP), PLACEMENT_HELPER (CREATURE), Base_NPC (NPC), LootPickup
    {
        KilnBuildPropInfo info{};
        info.size = sizeof info;
        for (KilnEntity id : {3013u, 3014u, 3015u, 3016u, 3017u}) {
            assert(kb::prop_info(id, &info) == KILN_OK && info.kind == KILN_TEMPLATE_PROP);
        }
        assert(kb::prop_info(2001, &info) == KILN_OK && info.kind == KILN_TEMPLATE_CREATURE);
        assert(kb::prop_info(2005, &info) == KILN_OK && info.kind == KILN_TEMPLATE_NPC);
        assert(kb::prop_info(2006, &info) == KILN_OK && info.kind == KILN_TEMPLATE_NPC);
        assert(kb::prop_info(2014, &info) == KILN_OK && info.kind == KILN_TEMPLATE_PICKUP);
    }
    // Per-entity DoNotSave (2012) must also clear KILN_BUILD_PROP_SAVED
    {
        KilnBuildPropInfo info{};
        info.size = sizeof info;
        assert(kb::prop_info(2012, &info) == KILN_OK && (info.flags & KILN_BUILD_PROP_SAVED) == 0);
    }

    // Both geometry modes and prop_remove must refuse players, living animals/pets/NPCs, projectiles,
    // bait, and child attachments of living entities or players.
    for (KilnEntity id :
         {7u, 2001u, 2002u, 2003u, 2004u, 2005u, 2006u, 2007u, 2008u, 2015u, 2016u, 2017u, 2018u, 2019u, 2020u}) {
        KilnBuildPropGeometry geo{};
        geo.size = sizeof geo;
        assert(kb::prop_geometry(id, &geo, false) == KILN_ERR_INVALID_ARGUMENT);
        assert(kb::prop_geometry(id, &geo, true) == KILN_ERR_INVALID_ARGUMENT);
        assert(kb::prop_remove(id) == KILN_ERR_INVALID_ARGUMENT);
        assert(g_entities.count(id) == 1);  // never destroyed!
    }
    for (KilnEntity id :
         {3001u, 3002u, 3003u, 3004u, 3005u, 3006u, 3007u, 3008u, 3009u, 3010u, 3011u, 3012u, 3013u, 3014u, 3015u,
          3016u, 3017u}) {
        KilnBuildPropGeometry geo{};
        geo.size = sizeof geo;
        assert(kb::prop_geometry(id, &geo, false) == KILN_OK && (geo.flags & KILN_BUILD_GEO_MODEL));
        assert(kb::prop_geometry(id, &geo, true) == KILN_OK && (geo.flags & KILN_BUILD_GEO_COLLIDER) &&
               !(geo.flags & (KILN_BUILD_GEO_MODEL | KILN_BUILD_GEO_VISIBLE_KNOWN | KILN_BUILD_GEO_VISIBLE)));
        assert(geo.prop.kind != KILN_TEMPLATE_CREATURE && geo.prop.kind != KILN_TEMPLATE_NPC);
    }

    // template_is_living (used by prop_place before spawning)
    {
        KilnTemplateInfo ti{};
        ti.size = sizeof ti;
        ti.kind = KILN_TEMPLATE_OTHER;
        ti.flags = KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY;
        ti.family = 1;  // Animal
        assert(kb::template_is_living(ti));
        ti.family = 6;  // Npc
        assert(kb::template_is_living(ti));
        ti.family = 7;  // Npc_Townsfolk
        assert(kb::template_is_living(ti));
        for (uint32_t ok_fam : {0u, 2u, 3u, 4u, 8u, 9u, 10u, 11u, 12u, 13u, 14u}) {
            ti.family = ok_fam;
            assert(!kb::template_is_living(ti));
        }
        // Animal feeder (kind=CREATURE, family=Container) and static NPC statue (kind=NPC, family=Prop): NOT living
        ti.kind = KILN_TEMPLATE_CREATURE;
        ti.family = 3;  // Container
        std::snprintf(ti.name, sizeof ti.name, "Animal_Feeding_Feeder_Farming_Goat");
        assert(!kb::template_is_living(ti));
        ti.kind = KILN_TEMPLATE_NPC;
        ti.family = 9;  // Prop
        std::snprintf(ti.name, sizeof ti.name, "NPC_unlock_Soul_knowledge_SpawnStatue");
        assert(!kb::template_is_living(ti));
        // Concrete prop family overrides PLACEMENT_HELPER_ prefix too
        ti.kind = KILN_TEMPLATE_OTHER;
        ti.family = 9;  // Prop
        std::snprintf(ti.name, sizeof ti.name, "PLACEMENT_HELPER_Future_WorkBench");
        assert(!kb::template_is_living(ti));
        // family=None or unknown/future renamed family with kind=CREATURE/NPC MUST fail closed as living
        ti.kind = KILN_TEMPLATE_CREATURE;
        ti.family = 0;  // None
        std::snprintf(ti.name, sizeof ti.name, "Enemy_Fell_Warrior");
        assert(kb::template_is_living(ti));
        ti.kind = KILN_TEMPLATE_NPC;
        ti.family = 99;  // unknown/renamed future living family
        std::snprintf(ti.name, sizeof ti.name, "NPC_Future_Villager");
        assert(kb::template_is_living(ti));
        // PLACEMENT_HELPER_* / Z_PLACEMENT_HELPER_* with FLAG_FAMILY unset MUST still be refused pre-spawn
        ti.kind = KILN_TEMPLATE_OTHER;
        ti.flags = KILN_TEMPLATE_FLAG_KNOWN;
        ti.family = 0;
        std::snprintf(ti.name, sizeof ti.name, "PLACEMENT_HELPER_T1_Animal_Farm_Goat");
        assert(kb::template_is_living(ti));
        std::snprintf(ti.name, sizeof ti.name, "Z_PLACEMENT_HELPER_Animal_Farm_Yak_NOTFINISHED_DONOTUSE");
        assert(kb::template_is_living(ti));
    }

    // Simulate Schematic.PasteAt(ClearProps: true): list Placed, skip Altar, prop_remove each hit.
    // Every animal, pet, NPC, projectile, bait, totem, firework, pickup, Flame Altar, and POI prop MUST survive,
    // while legitimate placed props (including animal feeders 3013/3014) are cleared!
    {
        std::vector<KilnBuildPropInfo> to_clear(64);
        for (auto& p : to_clear) p.size = sizeof p;
        size_t n = 0;
        assert(kb::props_in_box({0, 0, 0}, {10, 10, 10}, KILN_BUILD_PROPS_PLACED, to_clear.data(), to_clear.size(),
                                &n) == KILN_OK);
        assert(n == want_placed.size());
        size_t cleared = 0;
        for (size_t i = 0; i < n; ++i) {
            if (to_clear[i].flags & KILN_BUILD_PROP_ALTAR) continue;
            assert(kb::prop_remove(to_clear[i].entity) == KILN_OK);
            ++cleared;
        }
        assert(cleared == want_placed.size() - 1);  // all placed props except Flame Altar
        assert(g_entities.count(3002) == 1);        // Flame Altar kept
        for (KilnEntity id : {7u, 2001u, 2002u, 2003u, 2004u, 2005u, 2006u, 2007u, 2008u, 2009u, 2010u, 2011u, 2012u,
                              2013u, 2014u, 2015u, 2016u, 2017u, 2018u, 2019u, 2020u, 3010u, 3011u, 3015u, 3016u,
                              3017u})
            assert(g_entities.count(id) == 1);
        for (KilnEntity id : {3001u, 3003u, 3004u, 3005u, 3006u, 3007u, 3008u, 3012u, 3013u, 3014u})
            assert(g_entities.count(id) == 0);
    }

    // ---- 2a. Resilience: kiln.types unavailable (template_component ALSO returns nullptr) ----
    clear_world();
    g_active_types = nullptr;
    add_entity({4001, 0, 1, "PLACEMENT_HELPER_T1_Animal_Farm_Goat", KILN_TEMPLATE_OTHER, KILN_TEMPLATE_FLAG_KNOWN, 0,
                {5, 5, 5}, 3759274245u, {kIsTame}, {kAnimal, kWildlife}});
    add_entity({4002, 0, 2, "Wild_Animal_NoFamily", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3002u, {kDynamicWildlife},
                {}});
    add_entity({4003, 0, 3, "Baby_Animal_NoFamily", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3003u, {kAnimalSaved}, {}});
    add_entity({4004, 0, 4, "Base_NPC_Workshop", KILN_TEMPLATE_OTHER, KILN_TEMPLATE_FLAG_KNOWN, 0, {5, 5, 5}, 0x3004u,
                {kActiveNpcStateSaved, kActor, kNpcCommon}, {kActiveNpcState, kNewCharacterSetup}});
    add_entity({4005, 0, 5, "Base_NPC_Townfolk", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3005u, {kActiveNpcState}, {}});
    add_entity({4006, 0, 6, "Projectile_NoFlags", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3006u, {kProjectile}, {}});
    add_entity({4007, 0, 7, "FoodBait_NoFlags", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3007u, {kFoodBait}, {}});
    add_entity({4008, 0, 8, "Transient_NoTemplateFlags", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3008u, {kDoNotSave},
                {}});
    add_entity({4009, 0, 9, "Expiring_NoTemplateFlags", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3009u, {kLifeTime}, {}});
    // Feeder fails closed when kiln.types is unavailable (cannot prove TemplateFamily=Container)
    add_entity({4011, 0, 11, "Animal_Feeding_Feeder_Farming_Goat", KILN_TEMPLATE_CREATURE, KILN_TEMPLATE_FLAG_KNOWN, 0,
                {5, 5, 5}, 0x300bu, {}, {}});
    // Legitimate prop with template flags 0 (no FLAG_KNOWN, no FLAG_FAMILY) MUST still match PLACED
    add_entity({4010, 0, 10, "Legit_Prop_NoFlags", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x300au, {kActor, kFaction},
                {}});
    assert_eq_set("fallback(no-types) box(PLACED)", box_ids(KILN_BUILD_PROPS_PLACED), {4010});
    assert_eq_set("fallback(no-types) overlap-model(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_MODEL), {4010});
    assert(res.complete && res.scanned == 1);
    assert_eq_set("fallback overlap-collider(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_COLLIDER), {4010});
    assert(res.complete && res.scanned == 1);
    for (KilnEntity id : {4001u, 4002u, 4003u, 4004u, 4005u, 4006u, 4007u, 4011u}) {
        KilnBuildPropGeometry geo{};
        geo.size = sizeof geo;
        assert(kb::prop_geometry(id, &geo, true) == KILN_ERR_INVALID_ARGUMENT);
        assert(kb::prop_remove(id) == KILN_ERR_INVALID_ARGUMENT);
    }
    {
        KilnBuildPropInfo info{};
        info.size = sizeof info;
        assert(kb::prop_info(4004, &info) == KILN_OK && info.kind == KILN_TEMPLATE_NPC);
        KilnTemplateInfo ph{};
        ph.size = sizeof ph;
        ph.kind = KILN_TEMPLATE_OTHER;
        std::snprintf(ph.name, sizeof ph.name, "PLACEMENT_HELPER_T1_Animal_Farm_Goat");
        assert(kb::template_is_living(ph));
    }
    assert(kb::prop_remove(4010) == KILN_OK);

    // ---- 2b. Resilience: kiln.types available, KILN_TEMPLATE_FLAG_FAMILY unset -> template_component fallback ----
    clear_world();
    add_entity({4101, 0, 1, "TemplateOnly_Animal", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3101u, {}, {kAnimal}});
    add_entity({4102, 0, 2, "TemplateOnly_Wildlife", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3102u, {}, {kWildlife}});
    add_entity({4103, 0, 3, "TemplateOnly_Npc", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3103u, {},
                {kNewCharacterSetup}});
    add_entity({4104, 0, 4, "Legit_Prop_NoFamily", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3104u, {kActor}, {}});
    assert_eq_set("fallback(no-family) box(PLACED)", box_ids(KILN_BUILD_PROPS_PLACED), {4104});
    assert_eq_set("fallback(no-family) overlap(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res), {4104});
    for (KilnEntity id : {4101u, 4102u, 4103u}) assert(kb::prop_remove(id) == KILN_ERR_INVALID_ARGUMENT);
    assert(kb::prop_remove(4104) == KILN_OK);

    // ---- 3. Resilience: renumbered TemplateFamily enum (no ECS components at all) ----
    clear_world();
    g_active_types = &g_test_types_renumbered;
    add_entity({5001, 0, 1, "Renumbered_Animal", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Animal*/, {5, 5, 5}, 0x4001u, {}, {}});
    add_entity({5002, 0, 2, "Renumbered_Npc", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 12 /*Npc*/, {5, 5, 5}, 0x4002u, {}, {}});
    add_entity({5003, 0, 3, "Renumbered_Townsfolk", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 13 /*Npc_Townsfolk*/, {5, 5, 5}, 0x4003u, {},
                {}});
    add_entity({5004, 0, 4, "Renumbered_LootPickup", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 15 /*LootPickup*/, {5, 5, 5}, 0x4004u, {}, {}});
    // Value 1 is now Prop (NOT Animal!) and value 2 is Container in the renumbered table -> must NOT be excluded!
    add_entity({5005, 0, 5, "Renumbered_Prop_At_Value_1", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 1 /*Prop in renumbered*/, {5, 5, 5}, 0x4005u, {},
                {}});
    add_entity({5006, 0, 6, "Animal_Feeding_Feeder_Farming_Goat", KILN_TEMPLATE_CREATURE,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 2 /*Container in renumbered*/, {5, 5, 5},
                0x4006u, {}, {}});
    assert_eq_set("renumbered box(PLACED)", box_ids(KILN_BUILD_PROPS_PLACED), {5005, 5006});
    assert_eq_set("renumbered overlap-model(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_MODEL), {5005, 5006});
    assert_eq_set("renumbered overlap-collider(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_COLLIDER), {5005, 5006});
    assert(res.complete && res.scanned == 2);
    assert_eq_set("renumbered box(ALL)", box_ids(KILN_BUILD_PROPS_ALL), {5004, 5005, 5006});
    assert_eq_set("renumbered overlap-collider(ALL)", overlap_ids(KILN_BUILD_PROPS_ALL, &res, KILN_BUILD_EXTENT_COLLIDER), {5004, 5005, 5006});
    for (KilnEntity id : {5001u, 5002u, 5003u}) {
        KilnBuildPropGeometry geo{};
        geo.size = sizeof geo;
        assert(kb::prop_geometry(id, &geo, true) == KILN_ERR_INVALID_ARGUMENT);
        assert(kb::prop_remove(id) == KILN_ERR_INVALID_ARGUMENT);
    }
    assert(kb::prop_remove(5005) == KILN_OK);
    assert(kb::prop_remove(5006) == KILN_OK);

    // ---- 4. Older KilnWorldApi (header.size before template_component) + unclassified entity completeness ----
    clear_world();
    g_test_world.header.size = static_cast<uint32_t>(offsetof(KilnWorldApi, template_component));
    // Unclassified entity (template_get fails) that carries IsTame: ruled out cleanly, does NOT tarnish completeness!
    add_entity({6001, 0, 1, "Unregistered_Animal", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x5001u, {kIsTame}, {}, true});
    // Unclassified entity (template_get fails) that carries Projectile: ruled out cleanly!
    add_entity({6002, 0, 2, "Unregistered_Arrow", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x5002u, {kProjectile}, {},
                true});
    // Legitimate placed prop
    add_entity({6003, 0, 3, "Legit_Chest", KILN_TEMPLATE_PROP, KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY,
                3 /*Container*/, {5, 5, 5}, 0x5003u, {}, {}});
    // Unclassified entity (template_get fails) that carries live DoNotSave: ruled out cleanly under SAVED!
    add_entity({6005, 0, 5, "Unregistered_DoNotSave", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0, {kDoNotSave}, {}, true});
    assert_eq_set("older-world overlap(SAVED)", overlap_ids(KILN_BUILD_PROPS_SAVED, &res), {6003});
    assert(res.complete && res.undecided == 0 && res.scanned == 1);

    // Unclassified entity with zero UsedItem component: ruled out cleanly under PLACED, but fails closed under SAVED
    {
        FakeEntity z{6006, 0, 6, "Unregistered_ZeroUsedItem", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0, {}, {}, true};
        z.zero_used_item = true;
        add_entity(std::move(z));
    }
    assert_eq_set("older-world overlap-model(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_MODEL), {6003});
    assert(res.complete && res.undecided == 0 && res.scanned == 1);
    assert_eq_set("older-world overlap-collider(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_COLLIDER), {6003});
    assert(res.complete && res.undecided == 0 && res.scanned == 1);
    assert_eq_set("zero-used-item overlap(SAVED)", overlap_ids(KILN_BUILD_PROPS_SAVED, &res), {6003});
    assert(!res.complete && (res.incomplete & KILN_BUILD_OVERLAP_MODEL_UNKNOWN));

    // Unclassified entity WITHOUT any non-prop marker MUST still fail closed in both model and collider modes
    add_entity({6004, 0, 4, "Unknown_Prop", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x5004u, {}, {}, true});
    assert_eq_set("unknown-prop overlap-model(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_MODEL), {6003});
    assert(!res.complete && (res.incomplete & KILN_BUILD_OVERLAP_MODEL_UNKNOWN));
    assert_eq_set("unknown-prop overlap-collider(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_COLLIDER), {6003});
    assert(!res.complete && (res.incomplete & KILN_BUILD_OVERLAP_COLLIDER_UNKNOWN));

    // ---- 5. Dedicated server collider overlap: distant landmark reaches box while living/non-prop/transient entities stay excluded ----
    clear_world();
    g_test_side = KILN_SIDE_SERVER;
    add_entity({7001, 0, 1, "PLACEMENT_HELPER_T1_Animal_Farm_Goat", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 1 /*Animal*/, {5, 5, 5}, 3759274245u,
                {kIsTame, kDynamicWildlife, kAnimalSaved}, {kAnimal}, false, true});
    add_entity({7002, 0, 2, "Base_NPC_Workshop", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 6 /*Npc*/, {5, 5, 5}, 0x6002u,
                {kActor, kNpcCommon}, {}, false, true});
    add_entity({7003, 0, 3, "Projectile_Player_ArrowT0_Wood", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_DO_NOT_SAVE | KILN_TEMPLATE_FLAG_LIFETIME |
                    KILN_TEMPLATE_FLAG_FAMILY,
                0, {5, 5, 5}, 0x6003u, {kDoNotSave, kLifeTime}, {kProjectile}});
    add_entity({7004, 0, 4, "FoodBait_T1_Goat", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_DO_NOT_SAVE | KILN_TEMPLATE_FLAG_FAMILY, 0, {5, 5, 5},
                0x6004u, {kDoNotSave}, {kFoodBait}});
    add_entity({7005, 0, 5, "Prop_Player_Ally_Totem_Projectile_Fire_1", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_DO_NOT_SAVE | KILN_TEMPLATE_FLAG_LIFETIME |
                    KILN_TEMPLATE_FLAG_FAMILY,
                9 /*Prop*/, {5, 5, 5}, 0x6005u, {kDoNotSave, kLifeTime}, {}});
    add_entity({7006, 0, 6, "Prop_Landmark_Archway", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {500, 5, 5}, 0x6006u, {}, {}, false,
                false, -495.0});
    assert_eq_set("server model overlap(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_MODEL), {});
    assert(!res.complete && (res.incomplete & KILN_BUILD_OVERLAP_MODEL_UNKNOWN));
    assert_eq_set("server collider overlap(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_COLLIDER), {7006});
    assert(res.complete && res.undecided == 0 && res.scanned == 1);
    {
        KilnBuildPropGeometry geo{};
        geo.size = sizeof geo;
        for (KilnEntity id : {7001u, 7002u, 7003u, 7004u})
            assert(kb::prop_geometry(id, &geo, true) == KILN_ERR_INVALID_ARGUMENT);
        assert(kb::prop_geometry(7006, &geo, true) == KILN_OK && geo.flags == KILN_BUILD_GEO_COLLIDER &&
               geo.model_min[0] == 4.5 && geo.model_max[0] == 5.5);
    }

    // ---- 5. Hot-path checks: props_in_box skips out-of-box & non-placed entities before ECS classification ----
    clear_world();
    add_entity({7001, 0, 1, "Out_Of_Box_Prop", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {50, 50, 50}, 0x6001u, {}, {}});
    add_entity({7002, 0, 2, "In_Box_No_UsedItem", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0, {}, {}});
    add_entity({7003, 0, 3, "In_Box_Placed_Prop", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x6003u, {}, {}});
    g_comp_reads.clear();
    g_tpl_comp_reads.clear();
    assert_eq_set("hotpath box(PLACED)", box_ids(KILN_BUILD_PROPS_PLACED), {7003});
    assert(g_comp_reads[7001] == 0 && g_tpl_comp_reads[7001] == 0);
    assert(g_comp_reads[7002] == 1 && g_tpl_comp_reads[7002] == 0);  // only UsedItem check, no full classify!

    // ---- 6. Post-spawn prop_place undo guard (reject_spawned_non_prop) & helper-link/cycle parent checks ----
    clear_world();
    add_entity({8001, 0, 1, "Animal_Feeding_Feeder_Cat", KILN_TEMPLATE_CREATURE,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 3 /*Container*/, {5, 5, 5}, 0x7001u, {}, {}});
    add_entity({8002, 0, 2, "Base_NPC_Workshop", KILN_TEMPLATE_OTHER, KILN_TEMPLATE_FLAG_KNOWN, 0, {5, 5, 5}, 0x7002u,
                {kActiveNpcStateSaved}, {}});
    add_entity({8003, 0, 3, "Projectile_Player_Arrow", KILN_TEMPLATE_OTHER, KILN_TEMPLATE_FLAG_KNOWN, 0, {5, 5, 5},
                0x7003u, {kProjectile}, {}});
    add_entity({8004, 0, 4, "FoodBait_T1_Goat", KILN_TEMPLATE_OTHER, KILN_TEMPLATE_FLAG_KNOWN, 0, {5, 5, 5}, 0x7004u,
                {kFoodBait}, {}});
    add_entity({8005, 0, 5, "Undo_Destroy_Fail_Animal", KILN_TEMPLATE_OTHER, KILN_TEMPLATE_FLAG_KNOWN, 0, {5, 5, 5},
                0x7005u, {kIsTame}, {}});
    auto make_ti = [](const FakeEntity& fe) {
        KilnTemplateInfo ti{};
        ti.size = sizeof ti;
        ti.kind = fe.kind;
        ti.flags = fe.tpl_flags;
        ti.family = (fe.tpl_flags & KILN_TEMPLATE_FLAG_FAMILY) ? fe.family : 0;
        std::snprintf(ti.name, sizeof ti.name, "%s", fe.name.c_str());
        return ti;
    };
    assert(kb::reject_spawned_non_prop(8001, make_ti(g_entities.at(8001))) == KILN_OK);
    assert(g_entities.count(8001) == 1);  // valid feeder kept
    g_last_log_level = -1;
    assert(kb::reject_spawned_non_prop(8002, make_ti(g_entities.at(8002))) == KILN_ERR_INVALID_ARGUMENT);
    assert(g_entities.count(8002) == 0 && g_last_log_level == KILN_LOG_WARN);
    assert(kb::reject_spawned_non_prop(8003, make_ti(g_entities.at(8003))) == KILN_ERR_INVALID_ARGUMENT);
    assert(g_entities.count(8003) == 0);
    assert(kb::reject_spawned_non_prop(8004, make_ti(g_entities.at(8004))) == KILN_ERR_INVALID_ARGUMENT);
    assert(g_entities.count(8004) == 0);
    g_fail_destroy = true;
    g_last_log_level = -1;
    assert(kb::reject_spawned_non_prop(8005, make_ti(g_entities.at(8005))) == KILN_ERR_INTERNAL);
    assert(g_entities.count(8005) == 1 && g_last_log_level == KILN_LOG_ERROR);
    g_fail_destroy = false;

    // Grandchild of living goat via a box-less helper link (entity_info returns NOT_FOUND with snap.parent filled)
    add_entity({8100, 0, 10, "PLACEMENT_HELPER_T1_Animal_Farm_Goat", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 1 /*Animal*/, {5, 5, 5}, 0x7100u, {kIsTame},
                {}});
    {
        FakeEntity link{8101, 8100, 11, "Helper_Link", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0, {}, {}};
        link.helper_link = true;
        add_entity(std::move(link));
    }
    add_entity({8102, 8101, 12, "Prop_Grandchild_Attachment", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x7102u, {}, {}});
    {
        KilnBuildPropGeometry geo{};
        geo.size = sizeof geo;
        assert(kb::prop_geometry(8102, &geo) == KILN_ERR_INVALID_ARGUMENT);
        assert(kb::prop_remove(8102) == KILN_ERR_INVALID_ARGUMENT);
        assert(g_entities.count(8102) == 1);
    }
    // Cyclic parent graph terminates cleanly (returns PARTS in prop_geometry, does not hang or falsely reject as living)
    add_entity({8201, 8202, 21, "Prop_Cycle_A", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x7201u, {}, {}});
    add_entity({8202, 8201, 22, "Prop_Cycle_B", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x7202u, {}, {}});
    {
        KilnBuildPropGeometry geo{};
        geo.size = sizeof geo;
        assert(kb::prop_geometry(8201, &geo) == KILN_OK && geo.model_reason == KILN_BUILD_GEO_REASON_PARTS);
    }

    // ---- 7. Fresh session-placed props (snap.parent == placing player 1..1023) vs real player attachments ----
    clear_world();
    // Player 1 stands far away at x=50 to verify prop geometry never walks up to player 1 or its other spawns.
    add_entity({1, 0, 1, "1_Player_AG2", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 0, {50, 5, 5}, 0, {kActor}, {}});

    // 7a. Fresh session-placed building props (Placed + Saved, snap.parent = 1, no attachment/despawn link):
    add_entity({9001, 1, 2, "Prop_Furniture_Comfort1_Chair01_Wood", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 2599653665u, {}, {}});
    // Sibling fresh prop also spawned by player 1 at x=50 (must NOT be pulled into 9001's or 9003's bounds):
    add_entity({9002, 1, 3, "Prop_Deco_WoodCup", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {50, 5, 5}, 2032939707u, {}, {}});
    // Multi-part fresh placed prop: 9003 (root -> player 1), 9004 (direct child), 9005 (helper link) -> 9006 (grandchild)
    add_entity({9003, 1, 4, "Prop_Chinese_New_Year_Lantern_01_On_Craftable", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 1057970078u, {}, {}});
    add_entity({9004, 9003, 5, "Prop_Lantern_Glow_Part", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {7, 5, 5}, 0,
                {kDoNotSave, kDespawnLink}, {}});
    {
        FakeEntity link{9005, 9003, 6, "Prop_Lantern_Helper", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0, {}, {}};
        link.helper_link = true;
        add_entity(std::move(link));
    }
    add_entity({9006, 9005, 7, "Prop_Lantern_Chain_Part", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {8, 5, 5}, 0, {}, {}});
    // Fresh placed animal feeder (Container) and Flame Altar (Altar)
    add_entity({9007, 1, 8, "Animal_Feeding_Feeder_Farming_Goat", KILN_TEMPLATE_CREATURE,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 3 /*Container*/, {5, 5, 5}, 0x9007u, {}, {}});
    add_entity({9008, 1, 9, "Home_Base_FlameAltar", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 2 /*Altar*/, {5, 5, 5}, 0x9008u,
                {kb::kBaseId, kActor, kNpcCommon}, {}});

    // 7b. Real player attachments (snap.parent = 1 or descending from one): MUST stay strictly excluded!
    add_entity({9101, 1, 10, "Visuals_Sword_01_Grassland01", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_DO_NOT_SAVE | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/,
                {5, 5, 5}, 0, {kDespawnLink}, {kSlotAttachment}});
    add_entity({9102, 1, 11, "Player_Child_No_UsedItem", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0, {}, {}});
    add_entity({9103, 1, 12, "Player_Attach_Template_DoNotSave", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_DO_NOT_SAVE | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/,
                {5, 5, 5}, 0x9103u, {}, {}});
    add_entity({9104, 1, 13, "Player_Attach_Live_DoNotSave", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x9104u, {kDoNotSave},
                {}});
    add_entity({9105, 1, 14, "Player_Attach_LifeTime", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x9105u, {kLifeTime}, {}});
    add_entity({9106, 1, 15, "Player_Attach_DespawnLink", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x9106u, {kDespawnLink},
                {}});
    add_entity({9107, 1, 16, "Player_Attach_SlotAttachment", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x9107u, {},
                {kSlotAttachment}});
    add_entity({9108, 1, 17, "Player_Attach_ServerSlotAttachment", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x9108u,
                {kServerSlotAttachment}, {}});
    add_entity({9109, 1, 18, "Player_Attach_EntityAttachment", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x9109u,
                {kEntityAttachment}, {}});
    add_entity({9110, 1, 19, "Player_Attach_UnverifiedSave", KILN_TEMPLATE_PROP, KILN_TEMPLATE_FLAG_FAMILY,
                9 /*Prop*/, {5, 5, 5}, 0x9110u, {}, {}});
    add_entity({9111, 9101, 20, "Visuals_Dagger_Child_Of_Attach", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x9111u, {}, {}});
    {
        FakeEntity link{9112, 1, 21, "Player_Attach_Helper", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0, {}, {}};
        link.helper_link = true;
        add_entity(std::move(link));
    }
    add_entity({9113, 9112, 22, "Player_Attach_Grandchild", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x9113u, {}, {}});
    add_entity({9114, 1, 23, "Player_LootPickup", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 5 /*LootPickup*/, {5, 5, 5}, 0x9114u, {}, {}});

    // 7c. Player-placed living pets/animals/NPCs (UsedItem + Saved, snap.parent = 1): MUST stay strictly excluded!
    add_entity({9201, 1, 24, "PLACEMENT_HELPER_T1_Animal_Farm_Goat", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 1 /*Animal*/, {5, 5, 5}, 3759274245u,
                {kIsTame, kAnimalSaved}, {kAnimal}, false, true});
    add_entity({9202, 1, 25, "Base_NPC_Workshop", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 6 /*Npc*/, {5, 5, 5}, 0x9202u,
                {kActiveNpcStateSaved}, {}, false, true});
    add_entity({9203, 1, 26, "Mod_PropFamily_Pet_Fresh", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x9203u, {kIsTame}, {}});
    add_entity({9204, 9201, 27, "Prop_Goat_Bell_Fresh", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x9204u, {}, {}});

    // 7d. Non-props (projectile / food bait) with snap.parent = 1 + UsedItem + Saved: MUST stay strictly excluded!
    add_entity({9301, 1, 28, "Projectile_Player_Arrow_Fresh", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x9301u, {},
                {kProjectile}});
    add_entity({9302, 1, 29, "FoodBait_T1_Goat_Fresh", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x9302u, {},
                {kFoodBait}});

    const std::set<KilnEntity> want_fresh_in_box = {9001, 9003, 9007, 9008};
    const std::vector<KilnEntity> excluded_fresh = {
        9101u, 9102u, 9103u, 9104u, 9105u, 9106u, 9107u, 9108u, 9109u, 9110u,
        9111u, 9113u, 9114u, 9201u, 9202u, 9203u, 9204u, 9301u, 9302u,
    };

    auto verify_fresh_world = [&](const char* phase) {
        // props_in_box finds all fresh placed props in box once (no child parts, no attachments/living/non-props)
        for (uint32_t f : {uint32_t{KILN_BUILD_PROPS_PLACED}, uint32_t{KILN_BUILD_PROPS_SAVED}, 0u,
                           uint32_t{KILN_BUILD_PROPS_ALL}}) {
            assert_eq_set(phase, box_ids(f), want_fresh_in_box);
        }
        // props_overlapping agrees in both model & collider modes, complete=true, scanned=5 (including 9002 at x=50)
        for (uint32_t extent : {uint32_t{KILN_BUILD_EXTENT_MODEL}, uint32_t{KILN_BUILD_EXTENT_COLLIDER}}) {
            for (uint32_t f : {uint32_t{KILN_BUILD_PROPS_PLACED}, uint32_t{KILN_BUILD_PROPS_SAVED}, 0u,
                               uint32_t{KILN_BUILD_PROPS_ALL}}) {
                KilnBuildOverlapResult r{};
                assert_eq_set(phase, overlap_ids(f, &r, extent), want_fresh_in_box);
                assert(r.complete && r.undecided == 0 && r.scanned == 5);
            }
        }
        // prop_geometry measures each fresh placed prop as its own root (no player 1 or sibling prop 9002 pulled in!)
        for (bool collider : {false, true}) {
            const uint32_t want_flag = collider ? KILN_BUILD_GEO_COLLIDER : KILN_BUILD_GEO_MODEL;
            KilnBuildPropGeometry geo{};
            geo.size = sizeof geo;
            assert(kb::prop_geometry(9001, &geo, collider) == KILN_OK && (geo.flags & want_flag) && geo.parts == 1 &&
                   geo.model_min[0] == 4.5 && geo.model_max[0] == 5.5);
            assert(kb::prop_geometry(9002, &geo, collider) == KILN_OK && (geo.flags & want_flag) && geo.parts == 1 &&
                   geo.model_min[0] == 49.5 && geo.model_max[0] == 50.5);
            // Multi-part fresh prop 9003 includes 9004 + helper 9005 + grandchild 9006, NOT player 1 or sibling 9002!
            assert(kb::prop_geometry(9003, &geo, collider) == KILN_OK && (geo.flags & want_flag) && geo.parts == 4 &&
                   geo.model_min[0] == 4.5 && geo.model_max[0] == 8.5);
            // Direct prop_geometry on child/grandchild parts of a fresh placed prop succeeds too
            assert(kb::prop_geometry(9004, &geo, collider) == KILN_OK && (geo.flags & want_flag) && geo.parts == 1 &&
                   geo.model_min[0] == 6.5 && geo.model_max[0] == 7.5);
            assert(kb::prop_geometry(9006, &geo, collider) == KILN_OK && (geo.flags & want_flag) && geo.parts == 1 &&
                   geo.model_min[0] == 7.5 && geo.model_max[0] == 8.5);
            assert(kb::prop_geometry(9007, &geo, collider) == KILN_OK && (geo.flags & want_flag) && geo.parts == 1);
            assert(kb::prop_geometry(9008, &geo, collider) == KILN_OK && (geo.flags & want_flag) && geo.parts == 1);
            // Every real player attachment, pet, NPC, projectile, bait, and their descendants are strictly refused
            for (KilnEntity id : excluded_fresh) {
                assert(kb::prop_geometry(id, &geo, collider) == KILN_ERR_INVALID_ARGUMENT);
            }
        }
    };

    verify_fresh_world("fresh(player online)");
    // Player 1 disconnects (entity 1 gone, session-placed props & placed goat still carry snap.parent = 1 until reload)
    g_entities.erase(1);
    verify_fresh_world("fresh(player offline)");

    // prop_remove refuses every real player attachment, living pet/NPC, projectile, bait, and their children
    for (KilnEntity id : excluded_fresh) {
        assert(kb::prop_remove(id) == KILN_ERR_INVALID_ARGUMENT);
        assert(g_entities.count(id) == 1);
    }
    // prop_remove succeeds on fresh session-placed props (and schematic clear skips Flame Altar 9008)
    {
        std::vector<KilnBuildPropInfo> to_clear(32);
        for (auto& p : to_clear) p.size = sizeof p;
        size_t n = 0;
        assert(kb::props_in_box({0, 0, 0}, {10, 10, 10}, KILN_BUILD_PROPS_PLACED, to_clear.data(), to_clear.size(),
                                &n) == KILN_OK);
        assert(n == want_fresh_in_box.size());
        size_t cleared = 0;
        for (size_t i = 0; i < n; ++i) {
            if (to_clear[i].flags & KILN_BUILD_PROP_ALTAR) continue;
            assert(kb::prop_remove(to_clear[i].entity) == KILN_OK);
            ++cleared;
        }
        assert(cleared == 3);  // 9001, 9003, 9007 removed; Flame Altar 9008 kept
        assert(g_entities.count(9001) == 0 && g_entities.count(9003) == 0 && g_entities.count(9007) == 0);
        assert(g_entities.count(9008) == 1);
        assert(kb::prop_remove(9002) == KILN_OK && g_entities.count(9002) == 0);
        for (KilnEntity id : excluded_fresh) assert(g_entities.count(id) == 1);
    }

    std::puts("prop filter: ALL PASS");
    return 0;
}
