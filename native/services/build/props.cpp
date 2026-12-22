// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build's engine side of the build action and prop removal)
// Props the way the game's building helper places them (Building_spawnProp, build RVA 0x2248e0 on svn 1285601): the
// template plus CurrentTransform, DisableRandomLootOnDestroy and, when an item is known, UsedItem (what dismantling
// gives back). The helper queues the create from inside a program; Kiln creates it at once through SpawnWrapper (the
// core symbol kiln.spawn uses too) on the tick thread, with the same components. Items: ItemInfo +item.placed_entity
// (EquipmentSetup.placedEntity, the template a prop item places) and +item.material_id (ChangeVoxelData.
// placeVoxelMaterialId, the voxel material a building-material item places), read through the game's ItemFind.
#include <algorithm>
#include <array>
#include <map>
#include <unordered_map>

#ifndef KILN_BUILD_PROP_BOUNDS_TEST
#include "game_functions/content.g.h"
#include "game_functions/spawn.g.h"
#include "game_functions/world.g.h"
#endif
#include "../visuals/model_ref_core.h"
#include "../world/kiln_world_lifetime_internal.h"
#include "internal.h"
#include "prop_bounds.h"
#include "prop_bounds_core.h"
#include "prop_colliders.h"
#include "prop_scale.h"
#include "services/kiln_assets.h"
#include "services/kiln_caps.h"
#include "services/kiln_items.h"
#include "services/kiln_model_ref.h"
#include "services/kiln_queries.h"

namespace kb {
namespace {

constexpr uint32_t fnv1a_ct(std::string_view s, uint32_t h = 0x811c9dc5u) {
    for (unsigned char c : s) h = (h ^ c) * 0x01000193u;
    return h;
}
constexpr uint32_t ecs_hash_ct(std::string_view name) { return fnv1a_ct(name, fnv1a_ct("keen::ecs::")); }

constexpr uint32_t kCurrentTransform = ecs_hash_ct("CurrentTransform"), kUsedItem = ecs_hash_ct("UsedItem"),
                   kDisableLoot = ecs_hash_ct("DisableRandomLootOnDestroy"), kBaseId = ecs_hash_ct("BaseIdComponent"),
                   kIsTame = ecs_hash_ct("IsTame"), kDynamicWildlife = ecs_hash_ct("DynamicWildlife"),
                   kAnimalSaved = ecs_hash_ct("AnimalSaved"), kAnimal = ecs_hash_ct("Animal"),
                   kWildlife = ecs_hash_ct("Wildlife"), kActiveNpcState = ecs_hash_ct("ActiveNpcState"),
                   kActiveNpcStateSaved = ecs_hash_ct("ActiveNpcStateSaved"),
                   kNewCharacterSetup = ecs_hash_ct("NewCharacterSetup"), kProjectile = ecs_hash_ct("Projectile"),
                   kFoodBait = ecs_hash_ct("FoodBait"), kDoNotSave = ecs_hash_ct("DoNotSave"),
                   kLifeTime = ecs_hash_ct("LifeTime"), kDespawnLink = ecs_hash_ct("DespawnLink"),
                   kSlotAttachment = ecs_hash_ct("SlotAttachment"),
                   kServerSlotAttachment = ecs_hash_ct("ServerSlotAttachment"),
                   kEntityAttachment = ecs_hash_ct("EntityAttachment");
static_assert(kCurrentTransform == 0x027ac564u && kUsedItem == 0x0b02361du && kDisableLoot == 0x72462ce1u &&
              kBaseId == 0x4927f4e2u && kIsTame == 0x1399e0bau && kDynamicWildlife == 0x7c2144bau &&
              kAnimalSaved == 0x8360521eu && kAnimal == 0x8fb61d93u && kWildlife == 0x5409de31u &&
              kActiveNpcState == 0x1a8b5909u && kActiveNpcStateSaved == 0x1e9f0a88u &&
              kNewCharacterSetup == 0xaf17b8abu && kProjectile == 0x47c27a9cu && kFoodBait == 0xfb877d0fu &&
              kDoNotSave == 0x41e678eau && kLifeTime == 0xf22c253cu && kDespawnLink == 0x7a10128fu &&
              kSlotAttachment == 0x09561436u && kServerSlotAttachment == 0x430f162du &&
              kEntityAttachment == 0x73d5ab7du);

#ifndef KILN_BUILD_PROP_BOUNDS_TEST
#pragma pack(push, 1)
struct WorldTransform {
    int64_t pos[3];
    float rot[4];
    float scale[3];
    uint32_t pad;
};
struct SpawnComponent {
    uint32_t hash, pad;
    const void* data;
    uint64_t size;
};
struct SpawnSlice {
    const SpawnComponent* data;
    uint64_t count;
};
#pragma pack(pop)
static_assert(sizeof(WorldTransform) == 56 && sizeof(SpawnComponent) == 24);

const KilnItemsApi* g_items = nullptr;
std::mutex g_item_mu;
std::map<std::array<uint8_t, 16>, uint32_t> g_tpl_item;  // template GUID -> item that places it
uint32_t g_tpl_map_items = 0;  // how many items the map was built from: new items and clones come later

// build.prop_scale (since 0.2.0-dev.32.17): Kiln's WorldTransform view and ScaleComponent.uniformScale, checked
// against kiln.types (prop_scale.h). Decided at on_ready when the build's reflection is there; otherwise pending until
// the world runs, then decided once.
PropScaleView g_scale_view;
enum class ScaleRow { Unreported, Pending, Decided } g_scale_row = ScaleRow::Unreported;
uint32_t g_scale_hash = 0;  // keen::ecs::ScaleComponent's component hash (by its name)

bool guid_zero(const KilnGuid& g) {
    for (uint8_t b : g.b)
        if (b) return false;
    return true;
}

uintptr_t item_registry() {
    const uintptr_t w = server_world();
    return w ? g_api->singleton(w, kstr("g38_items::ItemRegistry")) : 0;
}

const uint8_t* item_info(uint32_t item) {
    if (!F.items || !item) return nullptr;
    const uintptr_t reg = item_registry();
    if (!reg) return nullptr;
    const auto res = kiln::gate::functions::content::itemRegistryFind::call(g_owner, item, reinterpret_cast<void*>(reg));
    return res.ok() ? static_cast<const uint8_t*>(res.value) : nullptr;
}

void build_template_map() {
    if (!g_items || !F.items || !item_registry()) return;
    const uint32_t n = g_items->item_count();
    if (n == g_tpl_map_items) return;
    g_tpl_map_items = n;
    g_tpl_item.clear();
    uint32_t mapped = 0;
    for (uint32_t i = 0; i < n; ++i) {
        KilnItemInfo info{};
        info.size = sizeof info;
        if (g_items->item_at(i, &info) != KILN_OK) continue;
        const uint8_t* p = item_info(info.id);
        std::array<uint8_t, 16> g{};
        if (!p || !seh_copy(g.data(), p + L.item_placed_entity, 16)) continue;
        bool zero = true;
        for (uint8_t b : g) zero = zero && !b;
        if (zero) continue;
        g_tpl_item.emplace(g, info.id);  // first (by name) wins
        ++mapped;
    }
    KB_I("props: %u of %u items place a template", mapped, n);
}

#endif

struct RootPose {
    KilnTransform transform{};
    bool placed = false;
};

// Non-prop classification (33.5+, build prop filtering):
// Living entities (creatures, pets, farm animals, NPCs/villagers) and active projectiles/animal bait are never props.
// Some of these (PLACEMENT_HELPER_* pets and farm animals, Base_NPC_*, Projectile_Player_*, FoodBait_*) carry
// UsedItem and have kind KILN_TEMPLATE_OTHER in kiln.spawn's name heuristic, while some real props
// (Animal_Feeding_Feeder_* in Container, Enemy_Corpse_* in Prop, NPC_unlock_Soul_knowledge* in Prop/Switch) match
// kiln.spawn's creature/NPC prefixes. Filtering resolves keen::ecs::TemplateFamily by name (never hard-coded enum
// numbers) together with live/template ECS components and DoNotSave/LifeTime flags. Legitimate props such as animal
// feeders, Flame Altars (Actor + NpcCommon), wall dart traps (Actor + Faction), windmills/watermills (Faction), and
// workstations/training dummies (Health) are preserved.
constexpr std::array<std::string_view, 10> kPropFamilyNames = {
    "Altar", "Container", "Factory", "Plant", "Prop", "Sign", "Switch", "Teleporter", "Tombstone", "Water",
};

struct FamilyView {
    const KilnTypesApi* source = nullptr;
    bool loaded = false;
    int64_t animal = -1, npc = -1, townsfolk = -1, loot_pickup = -1;
    // Concrete non-living TemplateFamily values resolved by name. Intentionally excludes None so family=None
    // creatures/NPCs (and any renamed/unknown future living family) still fail closed via ti.kind.
    std::array<int64_t, kPropFamilyNames.size()> non_living_props = {-1, -1, -1, -1, -1, -1, -1, -1, -1, -1};
};
FamilyView g_families;

const FamilyView& family_view() {
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t) {
        g_families = FamilyView{};
        return g_families;
    }
    if (g_families.loaded && g_families.source == t) return g_families;
    if (!t->type_by_name(kstr("keen::ecs::TemplateFamily"))) {
        g_families = FamilyView{};
        return g_families;
    }
    FamilyView v{};
    v.source = t;
    v.animal = kiln::game_enum::value(t, "keen::ecs::TemplateFamily", "Animal");
    v.npc = kiln::game_enum::value(t, "keen::ecs::TemplateFamily", "Npc");
    v.townsfolk = kiln::game_enum::value(t, "keen::ecs::TemplateFamily", "Npc_Townsfolk");
    v.loot_pickup = kiln::game_enum::value(t, "keen::ecs::TemplateFamily", "LootPickup");
    bool any = v.animal >= 0 || v.npc >= 0 || v.townsfolk >= 0 || v.loot_pickup >= 0;
    for (size_t i = 0; i < kPropFamilyNames.size(); ++i) {
        v.non_living_props[i] = kiln::game_enum::value(t, "keen::ecs::TemplateFamily", kPropFamilyNames[i]);
        any = any || v.non_living_props[i] >= 0;
    }
    v.loaded = any;
    g_families = v;
    return g_families;
}

bool family_eq(const KilnTemplateInfo& ti, int64_t expected) {
    return (ti.flags & KILN_TEMPLATE_FLAG_FAMILY) && expected >= 0 && static_cast<int64_t>(ti.family) == expected;
}

bool template_is_known_prop_family(const KilnTemplateInfo& ti, const FamilyView& fv) {
    if (!(ti.flags & KILN_TEMPLATE_FLAG_FAMILY)) return false;
    for (int64_t f : fv.non_living_props)
        if (f >= 0 && static_cast<int64_t>(ti.family) == f) return true;
    return false;
}

std::string_view tpl_name(const KilnTemplateInfo& ti) {
    const void* nul = std::memchr(ti.name, 0, sizeof ti.name);
    return {ti.name, nul ? static_cast<size_t>(static_cast<const char*>(nul) - ti.name) : sizeof ti.name};
}

bool starts_icase(std::string_view s, std::string_view prefix) {
    if (s.size() < prefix.size()) return false;
    for (size_t i = 0; i < prefix.size(); ++i) {
        const unsigned char a = static_cast<unsigned char>(s[i]);
        const unsigned char b = static_cast<unsigned char>(prefix[i]);
        const unsigned char la = (a >= 'A' && a <= 'Z') ? static_cast<unsigned char>(a - 'A' + 'a') : a;
        const unsigned char lb = (b >= 'A' && b <= 'Z') ? static_cast<unsigned char>(b - 'A' + 'a') : b;
        if (la != lb) return false;
    }
    return true;
}

// All PLACEMENT_HELPER_* / Z_PLACEMENT_HELPER_* templates in the game are animal/pet placement helpers
// (TemplateFamily::Animal) whose names do not match kiln.spawn's creature prefixes. Guarding them when
// TemplateFamily is absent (or not a concrete non-living prop family) protects prop_place (including DRY_RUN)
// even without kiln.types or spawn/template.family.
bool name_is_animal_placement_helper(const KilnTemplateInfo& ti) {
    const std::string_view name = tpl_name(ti);
    return starts_icase(name, "placement_helper_") || starts_icase(name, "z_placement_helper_");
}

bool has_live_component(KilnEntity e, uint32_t hash) {
    if (!g_world || !g_world->component) return false;
    uint32_t sz = 0;
    return g_world->component(e, hash, &sz) != nullptr;
}

bool has_template_component(KilnEntity e, uint32_t hash) {
    if (!g_world ||
        g_world->header.size < offsetof(KilnWorldApi, template_component) + sizeof(g_world->template_component) ||
        !g_world->template_component)
        return false;
    uint32_t sz = 0;
    return g_world->template_component(e, hash, &sz) != nullptr;
}

bool has_component(KilnEntity e, uint32_t hash) {
    return has_live_component(e, hash) || has_template_component(e, hash);
}

bool template_is_living_npc(const KilnTemplateInfo& ti) {
    const FamilyView& fv = family_view();
    if (family_eq(ti, fv.npc) || family_eq(ti, fv.townsfolk)) return true;
    if (family_eq(ti, fv.animal) || template_is_known_prop_family(ti, fv)) return false;
    return ti.kind == KILN_TEMPLATE_NPC;
}

bool template_is_living(const KilnTemplateInfo& ti) {
    const FamilyView& fv = family_view();
    if (family_eq(ti, fv.animal) || family_eq(ti, fv.npc) || family_eq(ti, fv.townsfolk)) return true;
    if (template_is_known_prop_family(ti, fv)) return false;
    return ti.kind == KILN_TEMPLATE_CREATURE || ti.kind == KILN_TEMPLATE_NPC || name_is_animal_placement_helper(ti);
}

bool template_is_pickup(const KilnTemplateInfo& ti) {
    if (ti.kind == KILN_TEMPLATE_PICKUP) return true;
    const FamilyView& fv = family_view();
    return family_eq(ti, fv.loot_pickup);
}

struct EntityClass {
    bool living = false;      // creature, pet, farm animal, NPC/villager
    bool living_npc = false;  // living entity is an NPC/villager (for kind normalization)
    bool pickup = false;      // loose pickup (kind PICKUP or family LootPickup)
    bool non_prop = false;    // active projectile or animal food bait
    bool never_saved = false; // template or entity carries DoNotSave
    bool expires = false;     // template or entity carries LifeTime
};

void classify_entity(KilnEntity e, const KilnTemplateInfo& ti, EntityClass* out) {
    EntityClass c{};
    c.living_npc = template_is_living_npc(ti);
    c.living = c.living_npc || template_is_living(ti);
    if (!c.living) {
        if (has_component(e, kActiveNpcStateSaved) || has_component(e, kActiveNpcState) ||
            has_component(e, kNewCharacterSetup)) {
            c.living = true;
            c.living_npc = true;
        } else if (has_component(e, kIsTame) || has_component(e, kDynamicWildlife) || has_component(e, kAnimalSaved) ||
                   has_component(e, kAnimal) || has_component(e, kWildlife)) {
            c.living = true;
        }
    }
    c.pickup = template_is_pickup(ti);
    c.non_prop = has_component(e, kProjectile) || has_component(e, kFoodBait);
    const bool tpl_known = (ti.flags & KILN_TEMPLATE_FLAG_KNOWN) != 0;
    c.never_saved = (tpl_known && (ti.flags & KILN_TEMPLATE_FLAG_DO_NOT_SAVE)) ||
                    (tpl_known ? has_live_component(e, kDoNotSave) : has_component(e, kDoNotSave));
    c.expires = (tpl_known && (ti.flags & KILN_TEMPLATE_FLAG_LIFETIME)) ||
                (tpl_known ? has_live_component(e, kLifeTime) : has_component(e, kLifeTime));
    *out = c;
}

constexpr bool is_player_entity(KilnEntity e) { return e >= 1 && e <= 1023; }
constexpr uint32_t kPlacedSavedFlags = KILN_BUILD_PROP_PLACED | KILN_BUILD_PROP_SAVED;

bool read_used_item(KilnEntity e, uint32_t* out, bool* faulted = nullptr) {
    *out = 0;
    if (faulted) *faulted = false;
    if (!g_world || !g_world->component) return false;
    uint32_t sz = 0;
    const void* used = g_world->component(e, kUsedItem, &sz);
    if (!used) return false;
    if (sz < sizeof *out || !seh_copy(out, used, sizeof *out)) {
        if (faulted) *faulted = true;
        return false;
    }
    return *out != 0;
}

bool has_attachment_link(KilnEntity e) {
    return has_component(e, kDespawnLink) || has_component(e, kSlotAttachment) ||
           has_component(e, kServerSlotAttachment) || has_component(e, kEntityAttachment);
}

// True when a non-player entity whose direct record parent is a player (1..1023) is a standalone session-placed
// building prop rather than an entity attached to the player (held gear, visual attachment, transient effect,
// placed pet/NPC, etc.). Enshrouded's building helper records the placing player in record.parent until the world
// reloads (when record.parent becomes 0).
bool is_player_placed_prop(KilnEntity e, const KilnBuildPropInfo& info) {
    return e && !is_player_entity(e) && (info.flags & kPlacedSavedFlags) == kPlacedSavedFlags &&
           !has_attachment_link(e);
}

bool is_player_placed_prop_classified(KilnEntity e, bool got_tpl, const KilnTemplateInfo& ti, const EntityClass& cls,
                                      uint32_t item) {
    if (!e || is_player_entity(e) || !got_tpl || !item) return false;
    if (!(ti.flags & KILN_TEMPLATE_FLAG_KNOWN)) return false;
    if (cls.living || cls.pickup || cls.non_prop || cls.never_saved || cls.expires) return false;
    return !has_attachment_link(e);
}

bool is_player_placed_prop_snap(KilnEntity e, const KilnEntitySnapshot& snap, bool* used_item_faulted = nullptr) {
    if (used_item_faulted) *used_item_faulted = false;
    if (!e || is_player_entity(e) || !snap.has_template || !g_spawn || !g_spawn->template_get) return false;
    uint32_t item = 0;
    if (!read_used_item(e, &item, used_item_faulted)) return false;
    KilnTemplateInfo ti{};
    ti.size = sizeof ti;
    if (g_spawn->template_get(&snap.template_guid, &ti) != KILN_OK) return false;
    EntityClass cls{};
    classify_entity(e, ti, &cls);
    return is_player_placed_prop_classified(e, true, ti, cls, item);
}

// Rejects child entities/attachments belonging to a player or a living/non-prop ancestor (e.g. creature attachments).
// A standalone session-placed building prop (Placed + Saved, no attachment/despawn link) carries the placing player
// (1..1023) in record.parent until world reload; that spawner link terminates the walk rather than excluding the prop
// or its own child parts. Walks bounded parent links (including box-less helper links whose entity_info returns
// NOT_FOUND with snap.parent filled); stops safely on cycles so callers can still diagnose malformed graphs.
bool ancestor_is_excluded(KilnEntity self, const KilnBuildPropInfo& self_info, KilnEntity parent) {
    if (!parent || !g_spawn || !g_spawn->entity_info) return false;
    if (is_player_entity(parent) && is_player_placed_prop(self, self_info)) return false;
    std::array<KilnEntity, 16> seen{};
    size_t depth = 0;
    KilnEntity cur = parent;
    while (cur && depth < seen.size()) {
        if (cur == self) return false;
        for (size_t i = 0; i < depth; ++i)
            if (seen[i] == cur) return false;
        seen[depth++] = cur;
        if (is_player_entity(cur)) return true;
        KilnEntitySnapshot psnap{};
        psnap.size = sizeof psnap;
        if (g_spawn->entity_info(cur, &psnap) == KILN_OK) {
            KilnTemplateInfo pti{};
            pti.size = sizeof pti;
            const bool got_tpl = psnap.has_template && g_spawn->template_get &&
                                 g_spawn->template_get(&psnap.template_guid, &pti) == KILN_OK;
            EntityClass pcls{};
            classify_entity(cur, pti, &pcls);
            if (pcls.living || pcls.non_prop) return true;
            if (is_player_entity(psnap.parent)) {
                uint32_t item = 0;
                if (read_used_item(cur, &item) && is_player_placed_prop_classified(cur, got_tpl, pti, pcls, item))
                    return false;
            }
        }
        cur = psnap.parent;
    }
    return false;
}

#if !defined(KILN_BUILD_PROP_BOUNDS_TEST) || defined(KILN_BUILD_PROP_FILTER_TEST)
// Post-spawn guard for prop_place: immediately undoes any spawned living entity (e.g. without TemplateFamily) or
// active projectile/bait before any engine program runs.
KilnResult reject_spawned_non_prop(KilnEntity id, const KilnTemplateInfo& ti) {
    EntityClass spawned_cls{};
    classify_entity(id, ti, &spawned_cls);
    if (!spawned_cls.living && !spawned_cls.non_prop) return KILN_OK;
    const char* what = spawned_cls.living ? "living creature, animal or NPC" : "projectile or bait";
    const KilnResult drc = g_spawn && g_spawn->destroy ? g_spawn->destroy(id) : KILN_ERR_UNAVAILABLE;
    if (drc != KILN_OK) {
        KB_E("prop %s (%u) is a %s and undo destroy failed (%d)", ti.name, id, what, static_cast<int>(drc));
        return KILN_ERR_INTERNAL;
    }
    KB_W("prop %s is a %s: refused", ti.name, what);
    return KILN_ERR_INVALID_ARGUMENT;
}
#endif

bool candidate_kind(const KilnBuildPropInfo& info, const EntityClass& cls, uint32_t filter) {
    if (cls.living || cls.non_prop) return false;
    if (!(filter & KILN_BUILD_PROPS_ALL) && (cls.pickup || cls.expires)) return false;
    if ((filter & KILN_BUILD_PROPS_PLACED) && !(info.flags & KILN_BUILD_PROP_PLACED)) return false;
    return true;
}

bool fill_info(KilnEntity e, KilnBuildPropInfo* out, const KilnEntitySnapshot* captured = nullptr,
               bool* classified = nullptr, bool* save_known = nullptr, RootPose* pose = nullptr,
               const uint32_t* placed_item = nullptr, EntityClass* cls_out = nullptr) {
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->entity = e;
    KilnEntitySnapshot snap{};
    snap.size = sizeof snap;
    if (captured) snap = *captured;
    else if (!g_spawn || g_spawn->entity_info(e, &snap) != KILN_OK) return false;
    if (snap.has_template) out->template_guid = snap.template_guid;
    out->position = snap.position;
    std::memcpy(out->rotation, snap.rotation, sizeof out->rotation);
    out->scale[0] = out->scale[1] = out->scale[2] = 1.f;
    bool readable = true;
    if (g_world) {
        KilnTransform t{};
        if (g_world->transform(e, &t) == KILN_OK) {
            std::memcpy(out->scale, t.scale, sizeof out->scale);
            if (pose) {
                *pose = {t, true};
                out->position = t.position;
                std::memcpy(out->rotation, t.rotation, sizeof out->rotation);
            }
        }
        uint32_t sz = 0;
        if (placed_item) out->item_id = *placed_item;
        else if (const void* u = g_world->component(e, kUsedItem, &sz); u && sz >= 4)
            readable = seh_copy(&out->item_id, u, 4);
        if (g_world->component(e, kBaseId, &sz)) out->flags |= KILN_BUILD_PROP_ALTAR;
    }
    KilnTemplateInfo ti{};
    ti.size = sizeof ti;
    if (classified) *classified = false;
    if (save_known) *save_known = false;
    if (snap.has_template && g_spawn->template_get(&snap.template_guid, &ti) == KILN_OK) {
        if (classified) *classified = readable;
        out->kind = ti.kind;
        std::memcpy(out->name, ti.name, sizeof out->name);
        out->name[sizeof out->name - 1] = 0;
    }
    EntityClass cls{};
    classify_entity(e, ti, &cls);
    if (cls_out) *cls_out = cls;
    // Normalize out->kind so downstream guards (such as Kiln.Build PropGeometry) see classified reality rather than
    // kiln.spawn's name-prefix heuristic alone (e.g. Animal_Feeding_Feeder_* in Container is PROP, not CREATURE;
    // PLACEMENT_HELPER_* is CREATURE; Base_NPC_* is NPC; family=LootPickup is PICKUP).
    if (cls.living) {
        if (out->kind != KILN_TEMPLATE_CREATURE && out->kind != KILN_TEMPLATE_NPC)
            out->kind = cls.living_npc ? KILN_TEMPLATE_NPC : KILN_TEMPLATE_CREATURE;
    } else if (cls.pickup) {
        if (out->kind != KILN_TEMPLATE_PICKUP) out->kind = KILN_TEMPLATE_PICKUP;
    } else if (out->kind == KILN_TEMPLATE_CREATURE || out->kind == KILN_TEMPLATE_NPC) {
        out->kind = KILN_TEMPLATE_PROP;
    }
    if (save_known) *save_known = (ti.flags & KILN_TEMPLATE_FLAG_KNOWN) != 0 || cls.never_saved;
    if (out->item_id && !cls.living && !cls.pickup && !cls.non_prop && !cls.never_saved && !cls.expires)
        out->flags |= KILN_BUILD_PROP_PLACED;
    if ((ti.flags & KILN_TEMPLATE_FLAG_KNOWN) && !cls.never_saved) out->flags |= KILN_BUILD_PROP_SAVED;
    return true;
}

}  // namespace

#ifndef KILN_BUILD_PROP_BOUNDS_TEST
void props_resolve() {
    namespace gf = kiln::gate::functions;
    g_items = static_cast<const KilnItemsApi*>(g_api->service(kstr(KILN_ITEMS_SERVICE), 1));
    F.props = gf::spawn::spawnWrapper::is_resolved() && gf::world::getEntityTransform::is_resolved() && g_spawn && g_world;
    if (!g_items) KB_W("kiln.items is unavailable: props get no UsedItem unless the caller names the item");
    g_scale_hash = ecs_hash("ScaleComponent");
    props_scale_caps();
}

// The kiln.caps row build.prop_scale: on_ready, then every Pre until decided (cheap once decided).
void props_scale_caps() {
    props_geometry_caps();  // 33.x: the prop extent rows, decided on their own
    if (g_scale_row == ScaleRow::Decided) return;
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE), 1));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;
    const char* name = "build.prop_scale";
    if (!F.props) {
        g_scale_view = PropScaleView{};
        caps->report(g_owner, kstr(name), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
                     kstr("prop placement is off on this build (kiln.build props)"));
        g_scale_row = ScaleRow::Decided;
        return;
    }
    g_scale_view = prop_scale_view(kiln::game_enum::types(g_api), sizeof(WorldTransform), offsetof(WorldTransform, pos),
                                   offsetof(WorldTransform, rot), offsetof(WorldTransform, scale));
    if (g_scale_view.ok) {
        caps->report(g_owner, kstr(name), KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, kstr(""));
        g_scale_row = ScaleRow::Decided;
        KB_I("props: placement at a scale on (ScaleComponent.uniformScale +%llu of %u bytes)",
             static_cast<unsigned long long>(g_scale_view.scale_component_offset), g_scale_view.scale_component_size);
        return;
    }
    // The build's reflection may fill after on_ready (a hosting client): wait for the world before deciding.
    if (!world_running()) {
        if (g_scale_row == ScaleRow::Unreported)
            caps->report(g_owner, kstr(name), KILN_CAP_PENDING, KILN_CAP_REASON_SESSION,
                         kstr("waiting for the game's type table"));
        g_scale_row = ScaleRow::Pending;
        return;
    }
    const std::string why = g_scale_view.why;
    caps->report(g_owner, kstr(name), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, kstr(why));
    g_scale_row = ScaleRow::Decided;
    KB_W("props: placement at a scale off: %s", why.c_str());
}

uint32_t item_material(uint32_t item) {
    std::lock_guard lock(g_item_mu);
    const uint8_t* p = item_info(item);
    uint8_t m = 0;
    uint64_t ref[2] = {};
    if (!p || !seh_copy(ref, p + L.item_material_ref, sizeof ref) || (!ref[0] && !ref[1])) return 0;
    if (!seh_copy(&m, p + L.item_material_id, 1)) return 0;
    return m;
}

KilnResult item_template(uint32_t item, KilnGuid* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (!F.items) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_item_mu);
    const uint8_t* p = item_info(item);
    if (!p) return KILN_ERR_NOT_FOUND;
    if (!seh_copy(out->b, p + L.item_placed_entity, 16)) return KILN_ERR_INTERNAL;
    return guid_zero(*out) ? KILN_ERR_NOT_FOUND : KILN_OK;
}

KilnResult prop_place(const KilnBuildProp* p, KilnEntity* out) {
    if (out) *out = 0;
    // the older record (no scale) is offsetof(KilnBuildProp, scale) bytes
    if (!p || p->size < offsetof(KilnBuildProp, scale)) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!F.props) return KILN_ERR_UNAVAILABLE;
    float scale = 0.f;  // 0: the template's own, untouched
    if (prop_scale_arg(p, &scale) != KILN_OK) return KILN_ERR_INVALID_ARGUMENT;
    if (scale != 0.f && !g_scale_view.ok) return KILN_ERR_UNAVAILABLE;
    const uintptr_t w = server_world();
    if (!w || !world_running()) return KILN_ERR_UNAVAILABLE;
    if (!std::isfinite(p->position.x) || !std::isfinite(p->position.y) || !std::isfinite(p->position.z))
        return KILN_ERR_INVALID_ARGUMENT;
    // template: GUID, template name, or an item that places a template
    KilnGuid guid = p->template_guid;
    uint32_t item = p->item_id;
    KilnTemplateInfo ti{};
    ti.size = sizeof ti;
    if (guid_zero(guid)) {
        const std::string_view name = sv(p->template_name);
        if (name.empty()) return KILN_ERR_INVALID_ARGUMENT;
        if (g_spawn->template_find(p->template_name, &ti) == KILN_OK) {
            guid = ti.guid;
        } else if (g_items) {
            const uint32_t id = g_items->find_item(p->template_name);
            if (!id || item_template(id, &guid) != KILN_OK) return KILN_ERR_NOT_FOUND;
            if (!item) item = id;
        } else {
            return KILN_ERR_NOT_FOUND;
        }
    }
    if (g_spawn->template_get(&guid, &ti) != KILN_OK) return KILN_ERR_NOT_FOUND;
    if (template_is_living(ti)) {
        KB_W("prop %s is a living creature, animal or NPC: refused", ti.name);
        return KILN_ERR_INVALID_ARGUMENT;
    }
    if (!item) {
        std::lock_guard lock(g_item_mu);
        build_template_map();
        std::array<uint8_t, 16> g;
        std::memcpy(g.data(), guid.b, 16);
        if (auto it = g_tpl_item.find(g); it != g_tpl_item.end()) item = it->second;
    }
    if (item == ~0u) item = 0;
    // policy
    const KilnVec3 lo{p->position.x - 0.5, p->position.y - 0.5, p->position.z - 0.5};
    const KilnVec3 hi{p->position.x + 0.5, p->position.y + 0.5, p->position.z + 0.5};
    if (p->flags & KILN_BUILD_F_RESPECT_ZONES)
        if (zone_denies_box(p->actor, lo, hi, KILN_GAMEPLAY_DENY_BUILD)) {
            S.refused.fetch_add(1, std::memory_order_relaxed);
            return KILN_ERR_REVOKED;
        }
    if (!(p->flags & KILN_BUILD_F_IN_BASES)) {
        KilnEntity altar = 0;
        if (touches_base(lo, hi, &altar)) {
            S.refused.fetch_add(1, std::memory_order_relaxed);
            return KILN_ERR_REVOKED;
        }
    }
    if (p->flags & KILN_BUILD_F_DRY_RUN) return KILN_OK;
    // spawn with the building helper's components
    WorldTransform xf{};
    xf.pos[0] = m_to_fixed(p->position.x), xf.pos[1] = m_to_fixed(p->position.y), xf.pos[2] = m_to_fixed(p->position.z);
    float q[4] = {p->rotation[0], p->rotation[1], p->rotation[2], p->rotation[3]};
    const float len = std::sqrt(q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3]);
    if (!(len > 1e-6f) || !std::isfinite(len)) q[0] = q[1] = q[2] = 0, q[3] = 1;
    else for (float& c : q) c /= len;
    std::memcpy(xf.rot, q, sizeof q);
    xf.scale[0] = xf.scale[1] = xf.scale[2] = scale != 0.f ? scale : 1.f;
    uint8_t disable = 0;
    SpawnComponent comps[3] = {{kCurrentTransform, 0, &xf, sizeof xf}, {kDisableLoot, 0, &disable, 1},
                               {kUsedItem, 0, &item, 4}};
    const SpawnSlice slice{comps, item ? 3u : 2u};
    const auto spawn_res = kiln::gate::functions::spawn::spawnWrapper::call(
        g_owner, reinterpret_cast<void*>(w), guid.b, &slice);
    if (!spawn_res.ok()) {
        const unsigned long code =
            spawn_res.status == KILN_GF_ERR_FAULTED ? 0xC0000005ul : static_cast<unsigned long>(spawn_res.status);
        KB_E("prop spawn of %s faulted (0x%08lx)", ti.name, code);
        return KILN_ERR_INTERNAL;
    }
    const uint32_t id = spawn_res.value;
    if (!id) {
        KB_W("the engine refused to create %s (see the game log)", ti.name);
        return KILN_ERR_INTERNAL;
    }
    // a living entity (e.g. without TemplateFamily) or active projectile/bait: undo at once (no program ran in between)
    if (const KilnResult rc = reject_spawned_non_prop(id, ti); rc != KILN_OK) return rc;
    // a template that founds a base: undo at once unless asked for (no program ran in between)
    uint32_t sz = 0;
    if (!(p->flags & KILN_BUILD_F_ALLOW_ALTARS) && g_world->component(id, kBaseId, &sz)) {
        g_spawn->destroy(id);
        KB_W("prop %s has BaseIdComponent (a flame altar): refused without KILN_BUILD_F_ALLOW_ALTARS", ti.name);
        S.refused.fetch_add(1, std::memory_order_relaxed);
        return KILN_ERR_REVOKED;
    }
    // The game's scale_init (an INIT program on the new entity) sets the transform's scale from
    // ScaleComponent.uniformScale when the prop has one; its order against static_collider was not read (RE
    // docs/re/build.md §15). Kiln sets both to the requested scale, so either order gives it. No program ran since
    // the create; the first replication carries both. Without a requested scale both stay the template's.
    if (scale != 0.f) {
        uint32_t csz = 0;
        if (const void* c = g_world->component(id, g_scale_hash, &csz)) {
            if (csz != g_scale_view.scale_component_size ||
                !seh_copy(static_cast<uint8_t*>(const_cast<void*>(c)) + g_scale_view.scale_component_offset, &scale,
                          sizeof scale)) {
                g_spawn->destroy(id);
                KB_W("prop %s: its ScaleComponent (%u bytes) could not take the scale; not placed", ti.name, csz);
                return KILN_ERR_INTERNAL;
            }
        }
    }
    S.props_placed.fetch_add(1, std::memory_order_relaxed);
    if (out) *out = id;
    KB_D("prop %s placed as %u at (%.2f, %.2f, %.2f), item %u, scale %g (0: the template's)", ti.name, id,
         p->position.x, p->position.y, p->position.z, item, static_cast<double>(scale));
    return KILN_OK;
}

#endif

#if !defined(KILN_BUILD_PROP_BOUNDS_TEST) || defined(KILN_BUILD_PROP_FILTER_TEST)
KilnResult prop_info(KilnEntity e, KilnBuildPropInfo* out) {
    if (!out || out->size < sizeof(KilnBuildPropInfo)) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_spawn) return KILN_ERR_UNAVAILABLE;
    return fill_info(e, out) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult prop_remove(KilnEntity e) {
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_spawn) return KILN_ERR_UNAVAILABLE;
    if (is_player_entity(e)) return KILN_ERR_INVALID_ARGUMENT;
    KilnEntitySnapshot snap{};
    snap.size = sizeof snap;
    if (g_spawn->entity_info(e, &snap) != KILN_OK) return KILN_ERR_NOT_FOUND;
    KilnBuildPropInfo info{};
    info.size = sizeof info;
    EntityClass cls{};
    if (!fill_info(e, &info, &snap, nullptr, nullptr, nullptr, nullptr, &cls)) return KILN_ERR_NOT_FOUND;
    if (cls.living || cls.non_prop || ancestor_is_excluded(e, info, snap.parent)) return KILN_ERR_INVALID_ARGUMENT;
    const KilnResult rc = g_spawn->destroy(e);
    if (rc == KILN_OK) S.props_removed.fetch_add(1, std::memory_order_relaxed);
    return rc;
}

KilnResult props_in_box(KilnVec3 lo, KilnVec3 hi, uint32_t filter, KilnBuildPropInfo* out, size_t capacity,
                        size_t* count) {
    if (count) *count = 0;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_spawn) return KILN_ERR_UNAVAILABLE;
    if (!(hi.x >= lo.x && hi.y >= lo.y && hi.z >= lo.z)) return KILN_ERR_INVALID_ARGUMENT;
    for (size_t i = 0; i < capacity && out; ++i)
        if (out[i].size < sizeof(KilnBuildPropInfo)) return KILN_ERR_INVALID_ARGUMENT;
    const KilnVec3 c{(lo.x + hi.x) / 2, (lo.y + hi.y) / 2, (lo.z + hi.z) / 2};
    const double r = std::sqrt((hi.x - c.x) * (hi.x - c.x) + (hi.y - c.y) * (hi.y - c.y) + (hi.z - c.z) * (hi.z - c.z)) + 0.01;
    std::vector<KilnEntity> ids(8192);
    size_t n = 0;
    KilnResult rc = g_spawn->find(nullptr, KilnStr{"", 0}, c, r, ids.data(), ids.size(), &n);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL || n > ids.size()) {
        ids.resize(n);
        rc = g_spawn->find(nullptr, KilnStr{"", 0}, c, r, ids.data(), ids.size(), &n);
    }
    if (rc != KILN_OK) return rc;
    n = std::min(n, ids.size());
    const bool placed_only = (filter & KILN_BUILD_PROPS_PLACED) != 0;
    size_t hits = 0;
    for (size_t i = 0; i < n; ++i) {
        const KilnEntity e = ids[i];
        if (is_player_entity(e)) continue;
        KilnEntitySnapshot snap{};
        snap.size = sizeof snap;
        if (g_spawn->entity_info(e, &snap) != KILN_OK) continue;
        const bool player_parent = is_player_entity(snap.parent);
        if (snap.parent && !player_parent) continue;  // children come with their parent
        const KilnVec3& p = snap.position;
        if (p.x < lo.x || p.x > hi.x || p.y < lo.y || p.y > hi.y || p.z < lo.z || p.z > hi.z) continue;
        uint32_t item = 0;
        const bool need_item = placed_only || player_parent;
        if (need_item && !read_used_item(e, &item)) continue;
        KilnBuildPropInfo info{};
        info.size = sizeof info;
        EntityClass cls{};
        if (!fill_info(e, &info, &snap, nullptr, nullptr, nullptr, need_item ? &item : nullptr, &cls)) continue;
        if (player_parent && !is_player_placed_prop(e, info)) continue;
        if (!candidate_kind(info, cls, filter)) continue;
        if ((filter & KILN_BUILD_PROPS_SAVED) && !(info.flags & KILN_BUILD_PROP_SAVED)) continue;
        if (out && hits < capacity) {
            info.size = out[hits].size;
            out[hits] = info;
        }
        ++hits;
    }
    if (count) *count = hits;
    return out && hits > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}
#endif

// ---- prop extents (33.x, api-geometry; kiln_build.h "Prop extents", prop_bounds_core.h) --------------------------------
// One walk over the loaded entities of the server world (kiln.spawn find, anywhere) per call: each entity's parent and
// template (entity_info), its pose (kiln.world transform: CurrentTransform in metres, the world frame for parts too),
// its Hide.isHidden (kiln.types) and its template's model box (kiln.internal.model_ref, a TEMPLATE reference: the
// template's ModelResource.model and the resident cooked keen::RenderModel.boundingBox). Never prefiltered by origin.
namespace {

struct HideView {
    bool ok = false;
    uint32_t hash = 0;
    uint64_t off = 0;
};
HideView g_hide;
// Both reads run on the server tick thread. Only the capability publication state is shared with on_ready.
std::mutex g_geo_mu;
uint64_t g_geo_session = 0;
uint32_t g_geo_state = UINT32_MAX;

bool hide_view() {
    if (g_hide.ok) return true;
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    uint64_t off = 0;
    uint32_t sz = 0;
    if (!t || !kiln::game_enum::field(t, "keen::ecs::Hide", "isHidden", &off, &sz) || sz < 1) return false;
    g_hide = {true, ecs_hash("Hide"), off};
    return true;
}

kpb::Hidden hidden_of(KilnEntity e) {
    if (!hide_view()) return kpb::Hidden::Unknown;
    uint32_t csz = 0;
    const void* c = g_world ? g_world->component(e, g_hide.hash, &csz) : nullptr;
    if (!c) return kpb::Hidden::No;  // no Hide component: the game's hide flag cannot hide it
    uint8_t v = 0;
    if (g_hide.off >= csz || !seh_copy(&v, static_cast<const uint8_t*>(c) + g_hide.off, 1)) return kpb::Hidden::Unknown;
    return v ? kpb::Hidden::Yes : kpb::Hidden::No;
}

const KilnModelRefApi* model_ref_api() {
    const auto* m = static_cast<const KilnModelRefApi*>(g_api->service(kstr(KILN_MODEL_REF_SERVICE), KILN_MODEL_REF_VERSION));
    return m && m->header.size >= sizeof(KilnModelRefApi) && m->resolve ? m : nullptr;
}

const KilnGamedataApi* collider_data() {
    const auto* gd = static_cast<const KilnGamedataApi*>(g_api->service(kstr(KILN_GAMEDATA_SERVICE), KILN_GAMEDATA_VERSION));
    return gd && gd->header.version == KILN_GAMEDATA_VERSION &&
                   gd->header.size >= offsetof(KilnGamedataApi, get_json) + sizeof gd->get_json &&
                   gd->find && gd->get_json && gd->count && gd->count(KILN_GD_TEMPLATES) ? gd : nullptr;
}

// Templates' collision shapes between calls (prop_colliders.h). Tick thread only, as both extent reads are.
kpb::KeptColliders g_colliders{&seh_copy};

const KilnAssetsApi* assets_api() {
    const auto* a = static_cast<const KilnAssetsApi*>(g_api->service(kstr(KILN_ASSETS_SERVICE), KILN_ASSETS_VERSION));
    return a && a->header.version == KILN_ASSETS_VERSION ? a : nullptr;
}

const KilnWorldLifetimeInternalApi* lifetime_api() {
    const auto* l = static_cast<const KilnWorldLifetimeInternalApi*>(
        g_api->service(kstr(KILN_WORLD_LIFETIME_INTERNAL_SERVICE), KILN_WORLD_LIFETIME_INTERNAL_VERSION));
    return l && l->header.version == KILN_WORLD_LIFETIME_INTERNAL_VERSION &&
                   l->header.size >= sizeof(KilnWorldLifetimeInternalApi) && l->current && l->same &&
                   l->ready && l->ready(nullptr, 0) == KILN_OK
               ? l
               : nullptr;
}

uint32_t geo_reason(uint32_t model_reason) {
    switch (model_reason) {
    case KILN_MODEL_REASON_NO_MODEL_DATA: return KILN_BUILD_GEO_REASON_NO_MODEL_DATA;
    case KILN_MODEL_REASON_LAYOUT: return KILN_BUILD_GEO_REASON_LAYOUT;
    case KILN_MODEL_REASON_MODEL_MISSING:
    case KILN_MODEL_REASON_NOT_FOUND: return KILN_BUILD_GEO_REASON_MODEL_MISSING;
    default: return KILN_BUILD_GEO_REASON_NOT_READY;
    }
}

// One loaded entity, as read once per call.
struct Row {
    KilnEntitySnapshot snap{};
    KilnEntity effective_parent = 0;  // 0 for roots and standalone session-placed props whose snap.parent is a player
    uint32_t incarnation = 0;
    bool readable = true;
    bool link = false;  // a helper record without template or pose: no box of its own, but it joins its parts to its prop

    // Unenrolled entities still support a synchronous snapshot. A busy ledger cannot verify one.
    void capture(const KilnWorldLifetimeInternalApi* life, KilnEntity e) {
        if (!life) return;
        const auto rc = life->current(e, &incarnation);
        readable = (rc == KILN_OK && incarnation) || (rc == KILN_ERR_NOT_FOUND && !incarnation);
    }

    bool unchanged(const KilnWorldLifetimeInternalApi* life, KilnEntity e) const {
        if (!life) return true;
        if (!readable) return false;
        if (incarnation) return life->same(e, incarnation) == 1;
        uint32_t now = 0;
        return life->current(e, &now) == KILN_ERR_NOT_FOUND;
    }
};

struct Scan {
    const KilnWorldLifetimeInternalApi* life = lifetime_api();
    std::unordered_map<KilnEntity, Row> rows;
    std::unordered_map<KilnEntity, std::vector<KilnEntity>> children;
    // Only immutable local model facts, scoped to this synchronous call. Pose and Hide remain per entity.
    std::map<std::array<uint8_t, 16>, kpb::Part> models;
    std::map<std::array<uint8_t, 16>, kpb::Collider> colliders;
    const KilnAssetsApi* assets = assets_api();
    bool unreadable = false, incomplete = false;
    std::vector<KilnEntity> order;  // ascending id
};

KilnResult scan_loaded(Scan* out, KilnEntity root = 0, const Row* known = nullptr) {
    // Size the first call from the world map. Growth still retries.
    const auto hint = g_world->entity_count ? g_world->entity_count() : 0u;
    std::vector<KilnEntity> ids(std::clamp(hint, 8192u, 1u << 20));
    size_t n = 0;
    const KilnVec3 zero{0, 0, 0};
    KilnResult rc = g_spawn->find(nullptr, KilnStr{"", 0}, zero, 0, ids.data(), ids.size(), &n);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL || (rc == KILN_OK && n > ids.size())) {
        // The spawn scanner rejects maps over 2^26 slots. A retry must grow and fit its source.
        if (n <= ids.size() || n > (size_t{1} << 26)) return KILN_ERR_UNAVAILABLE;
        ids.resize(n);
        rc = g_spawn->find(nullptr, KilnStr{"", 0}, zero, 0, ids.data(), ids.size(), &n);
    }
    if (rc != KILN_OK) return rc;
    if (n > ids.size()) return KILN_ERR_UNAVAILABLE;
    // spawn skips an occupied bucket with a null record. Even a successful walk can be short.
    if (n < hint) out->unreadable = out->incomplete = true;
    ids.resize(n);
    if (!std::is_sorted(ids.begin(), ids.end())) std::sort(ids.begin(), ids.end());
    ids.erase(std::unique(ids.begin(), ids.end()), ids.end());
    out->rows.reserve(ids.size());
    out->order.reserve(ids.size());
    for (KilnEntity e : ids) {
        if (!e) {
            out->unreadable = out->incomplete = true;
            continue;
        }
        Row r{};
        r.snap.size = sizeof r.snap;
        if (known && e == root) r = *known;
        else {
            r.capture(out->life, e);
            const auto info = g_spawn->entity_info(e, &r.snap);
            if (info != KILN_OK) {
                // i_entity_info also returns NOT_FOUND for helpers with neither a template nor a pose.
                // An unplaced helper cannot have its own box. Its descendants still need a complete chain.
                uint32_t size = 0;
                const bool helper = info == KILN_ERR_NOT_FOUND && !g_world->component(e, kCurrentTransform, &size) &&
                                    !g_world->component(e, kUsedItem, &size);
                if (!helper) out->unreadable = out->incomplete = true;
                // kiln.spawn still names the helper record's parent. Keep it as a box-less link so posed parts below
                // it are measured with their prop. A helper without a parent leaves its parts unaccounted for.
                if (!helper || !r.snap.parent) continue;
                r.snap.has_template = 0;
                r.link = true;
            }
            r.effective_parent = r.snap.parent;
            if (!r.link && is_player_entity(r.snap.parent)) {
                bool faulted = false;
                if (is_player_placed_prop_snap(e, r.snap, &faulted)) r.effective_parent = 0;
                else if (faulted) out->unreadable = out->incomplete = true;
            }
        }
        out->rows.emplace(e, r);
        out->order.push_back(e);
        if (r.effective_parent) out->children[r.effective_parent].push_back(e);
    }
    // Assign all descendants reachable from a root. A missing non-player parent or a cycle leaves rows unaccounted for.
    // A missing player entity (e.g. a player who disconnected after placing a pet or spawning an attachment) owns no
    // prop parts; its unpromoted children keep effective_parent != 0 so overlap queries skip them without failing completeness.
    std::vector<KilnEntity> reached;
    reached.reserve(ids.size());
    for (const auto& [e, row] : out->rows)
        if (!row.effective_parent ||
            (is_player_entity(row.effective_parent) && !out->rows.count(row.effective_parent)))
            reached.push_back(e);
    for (size_t i = 0; i < reached.size(); ++i) {
        const auto it = out->children.find(reached[i]);
        if (it != out->children.end()) reached.insert(reached.end(), it->second.begin(), it->second.end());
    }
    if (reached.size() != out->rows.size()) out->incomplete = true;
    return KILN_OK;
}

// Each entity has at most one parent. The only possible repeat below a given root is the root itself.
bool parts_of(const Scan& scan, KilnEntity root, std::vector<KilnEntity>* out) {
    out->clear();
    out->push_back(root);
    for (size_t i = 0; i < out->size(); ++i) {
        const auto it = scan.children.find((*out)[i]);
        if (it == scan.children.end()) continue;
        for (KilnEntity c : it->second) {
            if (c == root) return false;
            out->push_back(c);
        }
    }
    return true;
}

void part_model(const KilnModelRefApi* mr, const KilnEntitySnapshot& snap, kpb::Part* part) {
    if (!snap.has_template) {
        part->model_reason = KILN_BUILD_GEO_REASON_MODEL_MISSING;
        return;
    }
    if (!mr) {
        part->model = kpb::PartModel::Unknown;
        part->model_reason = KILN_BUILD_GEO_REASON_RESOLVER;
        return;
    }
    KilnModelRef ref{};
    ref.size = sizeof ref;
    ref.kind = KILN_MODEL_REF_TEMPLATE;
    std::memcpy(ref.template_guid, snap.template_guid.b, 16);
    KilnModelDescriptor d{};
    d.size = sizeof d;
    const KilnResult rc = mr->resolve(&ref, &d);
    if (rc != KILN_OK) {
        part->model = kpb::PartModel::Unknown;
        part->model_reason = rc == KILN_ERR_NOT_FOUND ? KILN_BUILD_GEO_REASON_MODEL_MISSING : KILN_BUILD_GEO_REASON_NOT_READY;
        return;
    }
    if (!kmr::template_evidence(d, snap.template_guid.b)) {
        part->model_reason = geo_reason(d.reason);
        return;
    }
    if (d.flags & (KILN_MODEL_NO_MODEL | KILN_MODEL_NO_RESOURCE)) {
        part->model = kpb::PartModel::None;
        return;
    }
    part->model = kpb::PartModel::Bounds;
    std::memcpy(part->lmin, d.local_min, sizeof part->lmin);
    std::memcpy(part->lmax, d.local_max, sizeof part->lmax);
    part->geometry_known = true;
    part->geometry = (d.flags & KILN_MODEL_HAS_GEOMETRY) != 0;
}

bool part_pose(KilnEntity e, const RootPose* root, kpb::Pose* pose) {
    KilnTransform t{};
    if (root) {
        if (!root->placed) return false;
        t = root->transform;
    } else if (g_world->transform(e, &t) != KILN_OK) return false;
    pose->pos[0] = t.position.x, pose->pos[1] = t.position.y, pose->pos[2] = t.position.z;
    std::memcpy(pose->rot, t.rotation, sizeof pose->rot);
    std::memcpy(pose->scale, t.scale, sizeof pose->scale);
    return true;
}

kpb::Part read_part(Scan& scan, const KilnModelRefApi* mr, KilnEntity e, const Row& row,
                    const RootPose* root) {
    kpb::Part p{};
    if (row.link) {
        p.model = kpb::PartModel::None;  // no template and no pose: nothing of its own is drawn
        return p;
    }
    if (row.snap.has_template) {
        std::array<uint8_t, 16> key{};
        std::memcpy(key.data(), row.snap.template_guid.b, key.size());
        auto [it, added] = scan.models.try_emplace(key);
        if (added) part_model(mr, row.snap, &it->second);
        p = it->second;
    } else {
        part_model(mr, row.snap, &p);
    }
    if (p.model != kpb::PartModel::Bounds) return p;
    p.placed = part_pose(e, root, &p.pose);
    p.hidden = hidden_of(e);
    return p;
}

uint32_t core_reason(uint32_t r) {
    if (r == kpb::kReasonUnplaced) return KILN_BUILD_GEO_REASON_UNPLACED;
    if (r == kpb::kReasonBadBox) return KILN_BUILD_GEO_REASON_BAD_POSE;
    return r ? r : uint32_t{KILN_BUILD_GEO_REASON_NOT_READY};
}

// The template read is shared within a scan. Each part contributes its own world transform. Answers why the part is not
// known (0: it is). A part whose collider is bounded adds the cube it can reach and sets `held`: it is unknown, but
// nothing of it is outside `into`.
uint32_t add_colliders(Scan& scan, const KilnGamedataApi* gd, KilnEntity e, const Row& row,
                       const RootPose* root, kpb::Extent* into, bool* held) {
    *held = false;
    if (row.link) return 0;
    if (!row.snap.has_template) return KILN_BUILD_GEO_REASON_COLLIDER;
    std::array<uint8_t, 16> key{};
    std::memcpy(key.data(), row.snap.template_guid.b, key.size());
    auto [it, added] = scan.colliders.try_emplace(key);
    if (added) it->second = g_colliders.read(gd, scan.assets, key.data());
    const auto& c = it->second;
    if (!c.known && !c.bounded) return KILN_BUILD_GEO_REASON_COLLIDER;
    if (c.known && c.shapes.empty()) return 0;
    kpb::Pose pose{};
    if (!part_pose(e, root, &pose)) return KILN_BUILD_GEO_REASON_UNPLACED;
    if (c.bounded) {
        kpb::Box b{};
        if (!kpb::reach_box(c.reach, pose, &b)) return KILN_BUILD_GEO_REASON_BAD_POSE;
        kpb::unite(&into->box, &into->any, b);
        *held = true;
        return KILN_BUILD_GEO_REASON_COLLIDER;
    }
    for (const auto& s : c.shapes) {
        kpb::Box b{};
        if (!kpb::shape_box(s, pose, &b)) return KILN_BUILD_GEO_REASON_BAD_POSE;
        kpb::unite(&into->box, &into->any, b);
    }
    return 0;
}

// Exactly one reader is supplied. Never replace missing models with colliders or vice versa.
kpb::Extent measure_into(Scan& scan, const KilnModelRefApi* mr, const KilnGamedataApi* gd, KilnEntity root, const RootPose& pose,
                         KilnBuildPropGeometry* out) {
    std::vector<KilnEntity> ids;
    bool whole = parts_of(scan, root, &ids);
    kpb::Extent extent{};
    kpb::Visibility visible{};
    if (gd) {
        bool bounded = true;
        for (KilnEntity e : ids) {
            bool held = false;
            const uint32_t why = add_colliders(scan, gd, e, scan.rows.at(e), e == root ? &pose : nullptr, &extent, &held);
            if (!why) continue;
            if (!extent.reason) extent.reason = why;
            // A part with no bound makes the prop unknown everywhere. Otherwise the parts after this one still count.
            if (!held) {
                bounded = false;
                break;
            }
        }
        extent.known = !extent.reason;
        extent.bounded = !extent.known && bounded;
    } else {
        std::vector<kpb::Part> parts;
        parts.reserve(ids.size());
        for (KilnEntity e : ids) parts.push_back(read_part(scan, mr, e, scan.rows.at(e), e == root ? &pose : nullptr));
        const auto g = kpb::measure(parts.data(), parts.size());
        extent = g.model;
        visible = g.visible;
    }
    // Check after the last read. A child lookup may also have replaced an earlier part.
    if (scan.life)
        for (KilnEntity e : ids)
            if (!scan.rows.at(e).unchanged(scan.life, e)) whole = false;
    if (!whole) extent = kpb::Extent{false, false, {}, KILN_BUILD_GEO_REASON_PARTS};
    out->parts = static_cast<uint32_t>(ids.size());
    if (extent.known) {
        if (extent.any) {
            out->flags |= gd ? KILN_BUILD_GEO_COLLIDER : KILN_BUILD_GEO_MODEL;
            for (int a = 0; a < 3; ++a) out->model_min[a] = extent.box.min[a], out->model_max[a] = extent.box.max[a];
        } else {
            out->flags |= gd ? KILN_BUILD_GEO_COLLIDER_NONE : KILN_BUILD_GEO_MODEL_NONE;
        }
    } else {
        out->model_reason = core_reason(extent.reason);
    }
    if (extent.known && visible.known) out->flags |= KILN_BUILD_GEO_VISIBLE_KNOWN | (visible.visible ? uint32_t{KILN_BUILD_GEO_VISIBLE} : 0u);
    if (whole) out->incarnation = scan.rows.at(root).incarnation;
    return extent;
}

void geometry_init(KilnBuildPropGeometry* out, KilnEntity e) {
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->prop.size = sizeof out->prop;
    out->prop.entity = e;
}

// Check the actual query. A clipped or padded box cannot prove coverage of the requested cells.
const KilnQueriesApi* coverage_api() {
    const auto* q = static_cast<const KilnQueriesApi*>(g_api->service(kstr(KILN_QUERIES_SERVICE), KILN_QUERIES_VERSION));
    return q && q->header.size >= offsetof(KilnQueriesApi, coverage) + sizeof q->coverage && q->coverage &&
           g_api->feature && g_api->feature(kstr("qualified/queries.collider_residency")) ? q : nullptr;
}

uint32_t coverage_of(const KilnVec3& lo, const KilnVec3& hi) {
    const auto* q = coverage_api();
    KilnQueryCoverage c{};
    c.size = sizeof c;
    if (!q || q->coverage(0, &lo, &hi, &c) != KILN_OK) return KILN_BUILD_OVERLAP_UNPROVED;
    if (c.size < sizeof c || c.cells > KILN_QUERY_COVERAGE_MAX_CELLS) return KILN_BUILD_OVERLAP_UNPROVED;
    if (c.resident == 1 && c.cells && !c.reason.len) return 0;
    const std::string_view why = sv(c.reason);
    return why == "NotResident" ? KILN_BUILD_OVERLAP_UNLOADED : KILN_BUILD_OVERLAP_UNPROVED;
}

bool readers_ready() {
    return F.read && g_api && g_api->feature && g_api->feature(kstr("world.entities")) &&
           g_spawn && g_spawn->header.size >= offsetof(KilnSpawnApi, world_state) + sizeof g_spawn->world_state &&
           g_spawn->find && g_spawn->entity_info && g_spawn->template_get &&
           g_world && g_world->header.size >= offsetof(KilnWorldApi, game_world_session) + sizeof g_world->game_world_session &&
           g_world->game_world_session && g_world->server_world && g_world->transform && g_world->component && g_world->in_program;
}

// Session numbers also advance on stop. The component reader must be bound to the running server world.
bool current_world(uint64_t session) {
    return session && world_running() && g_world->server_world() == server_world() &&
           session == g_world->game_world_session(KILN_WORLD_SERVER);
}

KilnResult start_geometry(uint64_t* session) {
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!readers_ready()) return KILN_ERR_UNAVAILABLE;
    if (g_world->in_program()) return KILN_ERR_WRONG_THREAD;
    *session = g_world->game_world_session(KILN_WORLD_SERVER);
    if (!current_world(*session)) return KILN_ERR_UNAVAILABLE;
    g_colliders.world(*session);
    return KILN_OK;
}

uint32_t model_readiness(const KilnModelRefApi* mr) {
    if (g_api->size < offsetof(KilnApi, side) + sizeof g_api->side || !g_api->side ||
        g_api->side() != KILN_SIDE_CLIENT) return KILN_BUILD_GEO_REASON_NO_MODEL_DATA;
    if (!mr || !mr->status) return KILN_BUILD_GEO_REASON_RESOLVER;
    KilnModelRefStatus st{};
    st.size = sizeof st;
    if (mr->status(&st) != KILN_OK) return KILN_BUILD_GEO_REASON_NOT_READY;
    return st.layout_ok == 1 ? KILN_BUILD_GEO_REASON_NONE : KILN_BUILD_GEO_REASON_LAYOUT;
}

}  // namespace

KilnResult prop_geometry(KilnEntity e, KilnBuildPropGeometry* out, bool collider) {
    if (!out || out->size < sizeof(KilnBuildPropGeometry)) return KILN_ERR_INVALID_ARGUMENT;
    geometry_init(out, e);
    uint64_t session = 0;
    if (const auto rc = start_geometry(&session); rc != KILN_OK) return rc;
    if (e <= 1023) return KILN_ERR_INVALID_ARGUMENT;  // no id, or a player
    bool classified = false;
    Scan scan;
    Row known{};
    known.capture(scan.life, e);
    auto& snapshot = known.snap;
    snapshot.size = sizeof snapshot;
    if (const auto rc = g_spawn->entity_info(e, &snapshot); rc != KILN_OK) return rc;
    RootPose pose;
    EntityClass cls{};
    if (!fill_info(e, &out->prop, &snapshot, &classified, nullptr, &pose, nullptr, &cls)) return KILN_ERR_UNAVAILABLE;
    out->prop.size = sizeof out->prop;
    if (cls.living || cls.non_prop || ancestor_is_excluded(e, out->prop, snapshot.parent)) return KILN_ERR_INVALID_ARGUMENT;
    known.effective_parent =
        (is_player_entity(snapshot.parent) && is_player_placed_prop(e, out->prop)) ? 0 : snapshot.parent;
    const auto* mr = collider ? nullptr : model_ref_api();
    const auto* gd = collider ? collider_data() : nullptr;
    out->model_reason = collider ? uint32_t(gd ? KILN_BUILD_GEO_REASON_NONE : KILN_BUILD_GEO_REASON_COLLIDER) : model_readiness(mr);
    if (!classified && !out->model_reason)
        out->model_reason = collider ? KILN_BUILD_GEO_REASON_COLLIDER : KILN_BUILD_GEO_REASON_MODEL_MISSING;
    if (out->model_reason) return current_world(session) ? KILN_OK : KILN_ERR_UNAVAILABLE;
    if (const KilnResult rc = scan_loaded(&scan, e, &known); rc != KILN_OK) return rc;
    if (!scan.rows.count(e)) return scan.incomplete ? KILN_ERR_UNAVAILABLE : KILN_ERR_NOT_FOUND;
    if (scan.unreadable || (known.effective_parent && scan.incomplete)) out->model_reason = KILN_BUILD_GEO_REASON_PARTS;
    else measure_into(scan, mr, gd, e, pose, out);
    if (!current_world(session)) return KILN_ERR_UNAVAILABLE;
    return KILN_OK;
}

KilnResult props_overlapping(const KilnBuildOverlapQuery* q, KilnBuildPropGeometry* out, size_t capacity,
                             KilnBuildOverlapResult* result) {
    if (!q || !result || q->size < sizeof *q || result->size < sizeof *result || q->reserved ||
        (q->extent != KILN_BUILD_EXTENT_MODEL && q->extent != KILN_BUILD_EXTENT_COLLIDER) || (capacity && !out) ||
        (q->filter & ~(KILN_BUILD_PROPS_PLACED | KILN_BUILD_PROPS_SAVED | KILN_BUILD_PROPS_ALL)))
        return KILN_ERR_INVALID_ARGUMENT;
    for (size_t i = 0; i < capacity; ++i)
        if (out[i].size < sizeof(KilnBuildPropGeometry)) return KILN_ERR_INVALID_ARGUMENT;
    const double qmin[3] = {q->min.x, q->min.y, q->min.z}, qmax[3] = {q->max.x, q->max.y, q->max.z};
    if (!kpb::valid_query(qmin, qmax)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t rsize = result->size;
    std::memset(result, 0, sizeof *result);
    result->size = rsize;
    uint64_t session = 0;
    if (const auto rc = start_geometry(&session); rc != KILN_OK) return rc;
    const bool collider = q->extent == KILN_BUILD_EXTENT_COLLIDER;
    const auto* mr = collider ? nullptr : model_ref_api();
    const auto* gd = collider ? collider_data() : nullptr;
    const uint32_t unknown = collider ? KILN_BUILD_OVERLAP_COLLIDER_UNKNOWN : KILN_BUILD_OVERLAP_MODEL_UNKNOWN;
    if (collider ? !gd : model_readiness(mr) != 0) {
        result->incomplete = unknown;
        return KILN_OK;
    }
    Scan scan;
    if (const KilnResult rc = scan_loaded(&scan); rc != KILN_OK) return rc;
    uint32_t incomplete = coverage_of(q->min, q->max);
    if (scan.incomplete) incomplete |= KILN_BUILD_OVERLAP_PARTS;
    kpb::Seen seen;
    uint32_t hits = 0;
    for (KilnEntity e : scan.order) {
        if (is_player_entity(e)) continue;
        const Row& row = scan.rows.at(e);
        if (row.effective_parent) continue;
        KilnBuildPropGeometry g{};
        g.size = sizeof g;
        geometry_init(&g, e);
        uint32_t item = 0;
        const bool placed_only = (q->filter & KILN_BUILD_PROPS_PLACED) != 0;
        if (placed_only) {
            uint32_t size = 0;
            const void* used = g_world->component(e, kUsedItem, &size);
            if (!used) continue;
            if (size < sizeof item || !seh_copy(&item, used, sizeof item)) {
                incomplete |= KILN_BUILD_OVERLAP_PARTS;
                continue;
            }
            if (!item) continue;
        }
        bool classified = false, save_known = false;
        RootPose pose;
        EntityClass cls{};
        if (!fill_info(e, &g.prop, &row.snap, &classified, &save_known, &pose, placed_only ? &item : nullptr, &cls)) {
            incomplete |= unknown;
            continue;
        }
        g.prop.size = sizeof g.prop;
        if (!candidate_kind(g.prop, cls, q->filter)) continue;
        if ((q->filter & KILN_BUILD_PROPS_SAVED) && save_known && !(g.prop.flags & KILN_BUILD_PROP_SAVED)) continue;
        if (!classified) {
            incomplete |= unknown;
            continue;
        }
        if (q->filter & KILN_BUILD_PROPS_SAVED) {
            if (!save_known) incomplete |= KILN_BUILD_OVERLAP_FILTER;
            if (!(g.prop.flags & KILN_BUILD_PROP_SAVED)) continue;
        }
        ++result->scanned;
        const kpb::Extent extent = measure_into(scan, mr, gd, e, pose, &g);
        if (!seen.insert(e, g.incarnation)) continue;
        const kpb::Decision d = kpb::decide(extent, qmin, qmax);
        if (d.undecided) {
            ++result->undecided;
            incomplete |= unknown;
            if (g.model_reason == KILN_BUILD_GEO_REASON_PARTS) incomplete |= KILN_BUILD_OVERLAP_PARTS;
            continue;
        }
        if (!d.match_model) continue;
        g.flags |= collider ? KILN_BUILD_GEO_MATCH_COLLIDER : KILN_BUILD_GEO_MATCH_MODEL;
        if (hits < capacity) {
            g.size = out[hits].size;
            out[hits] = g;
        }
        ++hits;
    }
    if (!current_world(session)) return KILN_ERR_UNAVAILABLE;
    result->count = hits;
    result->incomplete = incomplete;
    result->complete = incomplete == 0;
    return hits > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

// Refresh on a session or readiness change, including a return to a hosted world after joining.
void props_geometry_caps() {
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE), 1));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof caps->report || !caps->report) return;
    const bool readers = readers_ready();
    const uint64_t session = readers ? g_world->game_world_session(KILN_WORLD_SERVER) : 0;
    const bool running = readers && current_world(session);
    const uint32_t why = model_readiness(model_ref_api());
    const bool residency = coverage_api() != nullptr;
    const bool colliders = running && collider_data() != nullptr;
    const uint32_t state = why | (readers << 8) | (running << 9) | (residency << 10) | (colliders << 11);
    {
        std::lock_guard lock(g_geo_mu);
        if (state == g_geo_state && session == g_geo_session) return;
        g_geo_session = session;
        g_geo_state = state;
    }
    auto collision = [&](uint32_t availability, uint32_t reason, const char* detail) {
        caps->report(g_owner, kstr("build.prop_collider_bounds"), availability, reason, kstr(detail));
        if (availability == KILN_CAP_AVAILABLE && !residency) {
            availability = KILN_CAP_UNAVAILABLE;
            reason = KILN_CAP_REASON_SYMBOL_MISSING;
            detail = "no qualified kiln.queries coverage for this build";
        }
        caps->report(g_owner, kstr("build.props_overlap_collider"), availability, reason, kstr(detail));
    };
    if (!readers) collision(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "prop reads unavailable");
    else if (!running) collision(KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "waiting for a running server world");
    else if (!colliders) collision(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "template collision data unavailable");
    else collision(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    auto both = [&](uint32_t availability, uint32_t reason, const char* detail) {
        caps->report(g_owner, kstr("build.prop_model_bounds"), availability, reason, kstr(detail));
        caps->report(g_owner, kstr("build.props_overlap"), availability, reason, kstr(detail));
    };
    if (!readers || why == KILN_BUILD_GEO_REASON_RESOLVER)
        return both(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "prop reads or model resolver unavailable");
    if (why == KILN_BUILD_GEO_REASON_NO_MODEL_DATA)
        return both(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "no RenderModel resources on a dedicated server");
    if (!running) return both(KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "waiting for a running server world");
    if (why) return both(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, "no readable RenderModel layout");
    caps->report(g_owner, kstr("build.prop_model_bounds"), KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, kstr(""));
    caps->report(g_owner, kstr("build.props_overlap"), residency ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                 residency ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_SYMBOL_MISSING,
                 kstr(residency ? "" : "no qualified kiln.queries coverage for this build"));
}

}  // namespace kb
