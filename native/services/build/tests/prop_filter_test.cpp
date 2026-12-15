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
        auto it = g_entities.find(id);
        if (it == g_entities.end()) return nullptr;
        if (hash == kb::kUsedItem && it->second.used_item) {
            if (sz) *sz = sizeof(uint32_t);
            return &it->second.used_item;
        }
        if (it->second.comps.count(hash)) {
            if (sz) *sz = 1;
            return &tag;
        }
        return nullptr;
    };
    g_test_world.template_component = [](KilnEntity id, uint32_t hash, uint32_t* sz) -> const void* {
        static uint8_t tag = 1;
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
    const uint32_t kActor = h_ecs("Actor");
    const uint32_t kNpcCommon = h_ecs("NpcCommon");
    const uint32_t kFaction = h_ecs("Faction");
    const uint32_t kHealth = h_ecs("Health");
    const uint32_t kProjectile = h_ecs("Projectile");
    const uint32_t kFoodBait = h_ecs("FoodBait");
    const uint32_t kDoNotSave = h_ecs("DoNotSave");
    const uint32_t kLifeTime = h_ecs("LifeTime");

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
    // Player-planted fruit tree (family=Container, saved, UsedItem -> MUST be preserved)
    add_entity({3012, 0, 32, "Scatter_Loot_Desert_Above_Datepalm_01_e_fruits_harvest_PlayerPlanted_Refill",
                KILN_TEMPLATE_OTHER, KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 3 /*Container*/, {5, 5, 5},
                0x200cu, {}, {}});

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
    // Legitimate child entity of 3001 (must be skipped because parent != 0)
    add_entity({3009, 3001, 29, "Prop_Child_Lantern", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0x2009u, {}, {}});
    // Legitimate static POI prop (no UsedItem, saved)
    add_entity({3010, 0, 30, "Prop_Ancients_Brazier_01_Ground_On", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/, {5, 5, 5}, 0, {}, {}});
    // Legitimate POI world flower (no UsedItem, DoNotSave, no LifeTime)
    add_entity({3011, 0, 31, "Deco_Flower_medium_Grass_01_a", KILN_TEMPLATE_PROP,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_DO_NOT_SAVE | KILN_TEMPLATE_FLAG_FAMILY, 9 /*Prop*/,
                {5, 5, 5}, 0, {}, {}});

    const std::set<KilnEntity> want_placed = {3001, 3002, 3003, 3004, 3005, 3006, 3007, 3008, 3012};
    const std::set<KilnEntity> want_saved = {3001, 3002, 3003, 3004, 3005, 3006, 3007, 3008, 3010, 3012};
    const std::set<KilnEntity> want_static = {2011, 2012, 3001, 3002, 3003, 3004, 3005, 3006, 3007, 3008, 3010, 3011,
                                              3012};
    const std::set<KilnEntity> want_all = {2009, 2010, 2011, 2012, 2013, 2014, 3001, 3002, 3003, 3004, 3005, 3006, 3007,
                                           3008, 3010, 3011, 3012};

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
    // and set on every legitimate placed prop.
    for (KilnEntity id : {2001u, 2002u, 2003u, 2004u, 2005u, 2006u, 2007u, 2008u, 2009u, 2010u, 2011u, 2012u, 2013u,
                          2014u, 2015u, 2016u, 3010u, 3011u}) {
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
    }
    // Per-entity DoNotSave (2012) must also clear KILN_BUILD_PROP_SAVED
    {
        KilnBuildPropInfo info{};
        info.size = sizeof info;
        assert(kb::prop_info(2012, &info) == KILN_OK && (info.flags & KILN_BUILD_PROP_SAVED) == 0);
    }

    // prop_geometry (Build.PropBounds & Build.PropColliderBounds) and prop_remove must refuse players, living animals/pets/NPCs, projectiles, bait
    for (KilnEntity id : {7u, 2001u, 2002u, 2003u, 2004u, 2005u, 2006u, 2007u, 2008u, 2015u, 2016u}) {
        KilnBuildPropGeometry geo{};
        geo.size = sizeof geo;
        assert(kb::prop_geometry(id, &geo, false) == KILN_ERR_INVALID_ARGUMENT);
        assert(kb::prop_geometry(id, &geo, true) == KILN_ERR_INVALID_ARGUMENT);
        assert(kb::prop_remove(id) == KILN_ERR_INVALID_ARGUMENT);
        assert(g_entities.count(id) == 1);  // never destroyed!
    }
    for (KilnEntity id : {3001u, 3002u, 3003u, 3004u, 3005u, 3006u, 3007u, 3008u, 3010u, 3011u, 3012u}) {
        KilnBuildPropGeometry geo{};
        geo.size = sizeof geo;
        assert(kb::prop_geometry(id, &geo, false) == KILN_OK && (geo.flags & KILN_BUILD_GEO_MODEL));
        assert(kb::prop_geometry(id, &geo, true) == KILN_OK && (geo.flags & KILN_BUILD_GEO_COLLIDER) &&
               !(geo.flags & (KILN_BUILD_GEO_MODEL | KILN_BUILD_GEO_VISIBLE_KNOWN | KILN_BUILD_GEO_VISIBLE)));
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
        for (uint32_t ok_fam : {0u, 2u, 3u, 4u, 8u, 9u, 10u, 11u, 14u}) {
            ti.family = ok_fam;
            assert(!kb::template_is_living(ti));
        }
    }

    // Simulate Schematic.PasteAt(ClearProps: true): list Placed, skip Altar, prop_remove each hit.
    // Every animal, pet, NPC, projectile, bait, totem, firework, pickup, Flame Altar, and POI prop MUST survive!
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
                              2013u, 2014u, 2015u, 2016u, 3010u, 3011u})
            assert(g_entities.count(id) == 1);
        for (KilnEntity id : {3001u, 3003u, 3004u, 3005u, 3006u, 3007u, 3008u, 3012u}) assert(g_entities.count(id) == 0);
    }

    // ---- 2. Resilience: kiln.types unavailable & KILN_TEMPLATE_FLAG_FAMILY unset -> ECS fallback still catches all ----
    clear_world();
    g_active_types = nullptr;
    add_entity({4001, 0, 1, "PLACEMENT_HELPER_T1_Animal_Farm_Goat", KILN_TEMPLATE_OTHER, KILN_TEMPLATE_FLAG_KNOWN, 0,
                {5, 5, 5}, 3759274245u, {kIsTame}, {}});
    add_entity({4002, 0, 2, "Wild_Animal_NoFamily", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3002u, {kDynamicWildlife},
                {}});
    add_entity({4003, 0, 3, "Baby_Animal_NoFamily", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3003u, {kAnimalSaved}, {}});
    add_entity({4004, 0, 4, "TemplateOnly_Animal", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3004u, {}, {kAnimal}});
    add_entity({4005, 0, 5, "TemplateOnly_Wildlife", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3005u, {}, {kWildlife}});
    add_entity({4006, 0, 6, "Projectile_NoFlags", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3006u, {kProjectile}, {}});
    add_entity({4007, 0, 7, "FoodBait_NoFlags", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3007u, {kFoodBait}, {}});
    add_entity({4008, 0, 8, "Transient_NoTemplateFlags", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3008u, {kDoNotSave},
                {}});
    add_entity({4009, 0, 9, "Expiring_NoTemplateFlags", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x3009u, {kLifeTime}, {}});
    // Legitimate prop with template flags 0 (no FLAG_KNOWN, no FLAG_FAMILY) MUST still match PLACED
    add_entity({4010, 0, 10, "Legit_Prop_NoFlags", KILN_TEMPLATE_OTHER, 0, 0, {5, 5, 5}, 0x300au, {kActor, kFaction},
                {}});
    assert_eq_set("fallback box(PLACED)", box_ids(KILN_BUILD_PROPS_PLACED), {4010});
    assert_eq_set("fallback overlap-model(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_MODEL), {4010});
    assert(res.complete && res.scanned == 1);
    assert_eq_set("fallback overlap-collider(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_COLLIDER), {4010});
    assert(res.complete && res.scanned == 1);
    for (KilnEntity id : {4001u, 4002u, 4003u, 4004u, 4005u, 4006u, 4007u}) {
        KilnBuildPropGeometry geo{};
        geo.size = sizeof geo;
        assert(kb::prop_geometry(id, &geo, true) == KILN_ERR_INVALID_ARGUMENT);
        assert(kb::prop_remove(id) == KILN_ERR_INVALID_ARGUMENT);
    }
    assert(kb::prop_remove(4010) == KILN_OK);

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
    // Value 1 is now Prop (NOT Animal!) in the renumbered table -> must NOT be excluded!
    add_entity({5005, 0, 5, "Renumbered_Prop_At_Value_1", KILN_TEMPLATE_OTHER,
                KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_FAMILY, 1 /*Prop in renumbered*/, {5, 5, 5}, 0x4005u, {},
                {}});
    assert_eq_set("renumbered box(PLACED)", box_ids(KILN_BUILD_PROPS_PLACED), {5005});
    assert_eq_set("renumbered overlap-model(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_MODEL), {5005});
    assert_eq_set("renumbered overlap-collider(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_COLLIDER), {5005});
    assert(res.complete && res.scanned == 1);
    assert_eq_set("renumbered box(ALL)", box_ids(KILN_BUILD_PROPS_ALL), {5004, 5005});
    assert_eq_set("renumbered overlap-collider(ALL)", overlap_ids(KILN_BUILD_PROPS_ALL, &res, KILN_BUILD_EXTENT_COLLIDER), {5004, 5005});
    for (KilnEntity id : {5001u, 5002u, 5003u}) {
        KilnBuildPropGeometry geo{};
        geo.size = sizeof geo;
        assert(kb::prop_geometry(id, &geo, true) == KILN_ERR_INVALID_ARGUMENT);
        assert(kb::prop_remove(id) == KILN_ERR_INVALID_ARGUMENT);
    }
    assert(kb::prop_remove(5005) == KILN_OK);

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
    assert_eq_set("older-world overlap-model(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_MODEL), {6003});
    assert(res.complete && res.undecided == 0 && res.scanned == 1);
    assert_eq_set("older-world overlap-collider(PLACED)", overlap_ids(KILN_BUILD_PROPS_PLACED, &res, KILN_BUILD_EXTENT_COLLIDER), {6003});
    assert(res.complete && res.undecided == 0 && res.scanned == 1);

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

    std::puts("prop filter: ALL PASS");
    return 0;
}
