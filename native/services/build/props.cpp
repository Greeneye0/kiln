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

#include "game_functions/content.g.h"
#include "game_functions/spawn.g.h"
#include "game_functions/world.g.h"
#include "../world/kiln_world_lifetime_internal.h"
#include "internal.h"
#include "prop_bounds.h"
#include "prop_bounds_core.h"
#include "prop_scale.h"
#include "services/kiln_caps.h"
#include "services/kiln_items.h"
#include "services/kiln_model_ref.h"
#include "services/kiln_queries.h"

namespace kb {
namespace {

constexpr uint32_t kCurrentTransform = 0x027ac564u, kUsedItem = 0x0b02361du, kDisableLoot = 0x72462ce1u,
                   kBaseId = 0x4927f4e2u;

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

bool fill_info(KilnEntity e, KilnBuildPropInfo* out) {
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->entity = e;
    KilnEntitySnapshot snap{};
    snap.size = sizeof snap;
    if (!g_spawn || g_spawn->entity_info(e, &snap) != KILN_OK) return false;
    if (snap.has_template) out->template_guid = snap.template_guid;
    out->position = snap.position;
    std::memcpy(out->rotation, snap.rotation, sizeof out->rotation);
    out->scale[0] = out->scale[1] = out->scale[2] = 1.f;
    if (g_world) {
        KilnTransform t{};
        if (g_world->transform(e, &t) == KILN_OK) std::memcpy(out->scale, t.scale, sizeof out->scale);
        uint32_t sz = 0;
        if (const void* u = g_world->component(e, kUsedItem, &sz); u && sz >= 4) {
            seh_copy(&out->item_id, u, 4);
            if (out->item_id) out->flags |= KILN_BUILD_PROP_PLACED;
        }
        if (g_world->component(e, kBaseId, &sz)) out->flags |= KILN_BUILD_PROP_ALTAR;
    }
    KilnTemplateInfo ti{};
    ti.size = sizeof ti;
    if (snap.has_template && g_spawn->template_get(&snap.template_guid, &ti) == KILN_OK) {
        out->kind = ti.kind;
        std::memcpy(out->name, ti.name, sizeof out->name);
        out->name[sizeof out->name - 1] = 0;
        if ((ti.flags & KILN_TEMPLATE_FLAG_KNOWN) && !(ti.flags & KILN_TEMPLATE_FLAG_DO_NOT_SAVE))
            out->flags |= KILN_BUILD_PROP_SAVED;
    }
    return true;
}

}  // namespace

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

KilnResult prop_info(KilnEntity e, KilnBuildPropInfo* out) {
    if (!out || out->size < sizeof(KilnBuildPropInfo)) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_spawn) return KILN_ERR_UNAVAILABLE;
    return fill_info(e, out) ? KILN_OK : KILN_ERR_NOT_FOUND;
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
    if (ti.kind == KILN_TEMPLATE_CREATURE || ti.kind == KILN_TEMPLATE_NPC) return KILN_ERR_INVALID_ARGUMENT;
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

KilnResult prop_remove(KilnEntity e) {
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_spawn) return KILN_ERR_UNAVAILABLE;
    if (e >= 1 && e <= 1023) return KILN_ERR_INVALID_ARGUMENT;
    KilnBuildPropInfo info{};
    info.size = sizeof info;
    if (!fill_info(e, &info)) return KILN_ERR_NOT_FOUND;
    if (info.kind == KILN_TEMPLATE_CREATURE || info.kind == KILN_TEMPLATE_NPC) return KILN_ERR_INVALID_ARGUMENT;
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
    size_t hits = 0;
    for (size_t i = 0; i < n; ++i) {
        const KilnEntity e = ids[i];
        if (e >= 1 && e <= 1023) continue;
        KilnBuildPropInfo info{};
        info.size = sizeof info;
        KilnEntitySnapshot snap{};
        snap.size = sizeof snap;
        if (g_spawn->entity_info(e, &snap) != KILN_OK || snap.parent) continue;  // children come with their parent
        if (!fill_info(e, &info)) continue;
        const KilnVec3& p = info.position;
        if (p.x < lo.x || p.x > hi.x || p.y < lo.y || p.y > hi.y || p.z < lo.z || p.z > hi.z) continue;
        if (info.kind == KILN_TEMPLATE_CREATURE || info.kind == KILN_TEMPLATE_NPC) continue;
        if (!(filter & KILN_BUILD_PROPS_ALL) && info.kind == KILN_TEMPLATE_PICKUP) continue;
        if ((filter & KILN_BUILD_PROPS_PLACED) && !(info.flags & KILN_BUILD_PROP_PLACED)) continue;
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

// ---- prop extents (33.x, api-geometry; kiln_build.h "Prop extents", prop_bounds_core.h) --------------------------------
// One walk over the loaded entities of the server world (kiln.spawn find, anywhere) per call: each entity's parent and
// template (entity_info), its pose (kiln.world transform: CurrentTransform in metres, the world frame for parts too),
// its Hide.isHidden (kiln.types) and its template's model box (kiln.internal.model_ref, a TEMPLATE reference: the
// template's ModelResource.model and the resident cooked keen::RenderModel.boundingBox). Never prefiltered by origin.
namespace {

constexpr uint32_t kMaxDepth = 32;           // parent-chain hops followed before giving up (KILN_BUILD_GEO_REASON_PARTS)
constexpr double kNeighbourMetres = 256.0;   // one scene cell around the box must be resident for a complete answer
constexpr double kGridWidth = 10240.0, kGridHeight = 2560.0;  // the overworld's streaming grid (40 x 256 m; queries)

struct HideView {
    bool ok = false;
    uint32_t hash = 0;
    uint64_t off = 0;
};
HideView g_hide;
std::mutex g_geo_mu;  // g_hide and the caps state (the members run on the tick thread; caps from Pre)

enum class GeoRow { Unreported, Pending, Decided };
GeoRow g_geo_row = GeoRow::Unreported;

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

const KilnWorldLifetimeInternalApi* lifetime_api() {
    const auto* l = static_cast<const KilnWorldLifetimeInternalApi*>(
        g_api->service(kstr(KILN_WORLD_LIFETIME_INTERNAL_SERVICE), KILN_WORLD_LIFETIME_INTERNAL_VERSION));
    return l && l->header.version == KILN_WORLD_LIFETIME_INTERNAL_VERSION &&
                   l->header.size >= sizeof(KilnWorldLifetimeInternalApi) && l->current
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
    bool listed = false;
};

struct Scan {
    std::unordered_map<KilnEntity, Row> rows;
    std::unordered_map<KilnEntity, std::vector<KilnEntity>> children;
    std::vector<KilnEntity> order;  // ascending id
};

KilnResult scan_loaded(Scan* out) {
    std::vector<KilnEntity> ids(8192);
    size_t n = 0;
    const KilnVec3 zero{0, 0, 0};
    KilnResult rc = g_spawn->find(nullptr, KilnStr{"", 0}, zero, 0, ids.data(), ids.size(), &n);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL || (rc == KILN_OK && n > ids.size())) {
        ids.resize(n);
        rc = g_spawn->find(nullptr, KilnStr{"", 0}, zero, 0, ids.data(), ids.size(), &n);
    }
    if (rc != KILN_OK) return rc;
    ids.resize(std::min(n, ids.size()));
    std::sort(ids.begin(), ids.end());
    ids.erase(std::unique(ids.begin(), ids.end()), ids.end());
    out->rows.reserve(ids.size());
    for (KilnEntity e : ids) {
        Row r{};
        r.snap.size = sizeof r.snap;
        if (g_spawn->entity_info(e, &r.snap) != KILN_OK) continue;  // gone since the list: not loaded now
        r.listed = true;
        out->rows.emplace(e, r);
        out->order.push_back(e);
        if (r.snap.parent) out->children[r.snap.parent].push_back(e);
    }
    for (auto& [parent, kids] : out->children) std::sort(kids.begin(), kids.end());
    return KILN_OK;
}

// The entity and its loaded descendants (breadth first). False when a chain is deeper than kMaxDepth or loops.
bool parts_of(const Scan& scan, KilnEntity root, std::vector<KilnEntity>* out) {
    out->clear();
    out->push_back(root);
    std::vector<std::pair<KilnEntity, uint32_t>> queue{{root, 0}};
    std::unordered_map<KilnEntity, bool> seen{{root, true}};
    for (size_t i = 0; i < queue.size(); ++i) {
        const auto [e, depth] = queue[i];
        const auto it = scan.children.find(e);
        if (it == scan.children.end()) continue;
        if (depth + 1 > kMaxDepth) return false;
        for (KilnEntity c : it->second) {
            if (!seen.emplace(c, true).second) return false;  // a loop
            out->push_back(c);
            queue.push_back({c, depth + 1});
        }
    }
    return true;
}

void part_model(const KilnModelRefApi* mr, const KilnEntitySnapshot& snap, kpb::Part* part) {
    if (!snap.has_template) {
        part->model = kpb::PartModel::None;  // no template: no ModelResource route (helpers, markers)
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
    if (d.flags & (KILN_MODEL_NO_MODEL | KILN_MODEL_NO_RESOURCE)) {
        part->model = kpb::PartModel::None;
        return;
    }
    if (!(d.flags & KILN_MODEL_HAS_BOUNDS)) {
        part->model = kpb::PartModel::Unknown;
        part->model_reason = geo_reason(d.reason);
        return;
    }
    part->model = kpb::PartModel::Bounds;
    std::memcpy(part->lmin, d.local_min, sizeof part->lmin);
    std::memcpy(part->lmax, d.local_max, sizeof part->lmax);
    part->geometry_known = (d.flags & (KILN_MODEL_HAS_GEOMETRY | KILN_MODEL_EMPTY)) != 0;
    part->geometry = (d.flags & KILN_MODEL_HAS_GEOMETRY) != 0;
}

kpb::Part read_part(const KilnModelRefApi* mr, KilnEntity e, const Row& row) {
    kpb::Part p{};
    part_model(mr, row.snap, &p);
    KilnTransform t{};
    if (g_world && g_world->transform(e, &t) == KILN_OK) {
        p.placed = true;
        p.pose.pos[0] = t.position.x, p.pose.pos[1] = t.position.y, p.pose.pos[2] = t.position.z;
        std::memcpy(p.pose.rot, t.rotation, sizeof p.pose.rot);
        std::memcpy(p.pose.scale, t.scale, sizeof p.pose.scale);
    }
    if (p.model == kpb::PartModel::Bounds) p.hidden = hidden_of(e);
    return p;
}

uint32_t core_reason(uint32_t r) {
    if (r == kpb::kReasonUnplaced) return KILN_BUILD_GEO_REASON_UNPLACED;
    if (r == kpb::kReasonBadBox) return KILN_BUILD_GEO_REASON_BAD_POSE;
    return r ? r : KILN_BUILD_GEO_REASON_NOT_READY;
}

// Measures one prop (root and its loaded parts) into out (out->prop already filled). Returns the model extent.
kpb::Extent measure_into(const Scan& scan, const KilnModelRefApi* mr, KilnEntity root, KilnBuildPropGeometry* out) {
    std::vector<KilnEntity> ids;
    const bool whole = parts_of(scan, root, &ids);
    std::vector<kpb::Part> parts;
    parts.reserve(ids.size());
    for (KilnEntity e : ids) {
        const auto it = scan.rows.find(e);
        if (it != scan.rows.end()) parts.push_back(read_part(mr, e, it->second));
    }
    kpb::Geometry g = kpb::measure(parts.data(), parts.size());
    if (!whole) g.model = kpb::Extent{false, false, {}, KILN_BUILD_GEO_REASON_PARTS};
    out->parts = g.parts;
    if (g.model.known) {
        if (g.model.any) {
            out->flags |= KILN_BUILD_GEO_MODEL;
            for (int a = 0; a < 3; ++a) out->model_min[a] = g.model.box.min[a], out->model_max[a] = g.model.box.max[a];
        } else {
            out->flags |= KILN_BUILD_GEO_MODEL_NONE;
        }
    } else {
        out->model_reason = whole ? core_reason(g.model.reason) : KILN_BUILD_GEO_REASON_PARTS;
    }
    if (g.visible.known) out->flags |= KILN_BUILD_GEO_VISIBLE_KNOWN | (g.visible.visible ? KILN_BUILD_GEO_VISIBLE : 0u);
    // No build has a qualified reading of the parts' physics shapes (docs/re/collider-registration.md): unknown.
    out->collider_reason = KILN_BUILD_GEO_REASON_UNQUALIFIED;
    if (const auto* l = lifetime_api()) {
        uint32_t inc = 0;
        if (l->current(root, &inc) == KILN_OK) out->incarnation = inc;
    }
    return g.model;
}

bool candidate_kind(const KilnBuildPropInfo& info, uint32_t filter) {
    if (info.kind == KILN_TEMPLATE_CREATURE || info.kind == KILN_TEMPLATE_NPC) return false;
    if (!(filter & KILN_BUILD_PROPS_ALL) && info.kind == KILN_TEMPLATE_PICKUP) return false;
    if ((filter & KILN_BUILD_PROPS_PLACED) && !(info.flags & KILN_BUILD_PROP_PLACED)) return false;
    if ((filter & KILN_BUILD_PROPS_SAVED) && !(info.flags & KILN_BUILD_PROP_SAVED)) return false;
    return true;
}

void geometry_init(KilnBuildPropGeometry* out, KilnEntity e) {
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->prop.size = sizeof out->prop;
    out->prop.entity = e;
}

// kiln.queries coverage of the box widened by one scene cell around it (clamped to the grid). 0 = resident; else a
// KILN_BUILD_OVERLAP_* bit.
uint32_t coverage_of(const KilnVec3& lo, const KilnVec3& hi) {
    const auto* q = static_cast<const KilnQueriesApi*>(g_api->service(kstr(KILN_QUERIES_SERVICE), KILN_QUERIES_VERSION));
    if (!q || q->header.size < offsetof(KilnQueriesApi, coverage) + sizeof q->coverage || !q->coverage)
        return KILN_BUILD_OVERLAP_UNPROVED;
    if (hi.x < 0 || hi.z < 0 || lo.x >= kGridWidth || lo.z >= kGridWidth) return KILN_BUILD_OVERLAP_UNPROVED;
    auto clamp = [](double v, double limit) { return std::min(std::max(v, 0.0), std::nextafter(limit, 0.0)); };
    const KilnVec3 a{clamp(lo.x - kNeighbourMetres, kGridWidth), clamp(lo.y, kGridHeight), clamp(lo.z - kNeighbourMetres, kGridWidth)};
    const KilnVec3 b{clamp(hi.x + kNeighbourMetres, kGridWidth), clamp(hi.y, kGridHeight), clamp(hi.z + kNeighbourMetres, kGridWidth)};
    KilnQueryCoverage c{};
    c.size = sizeof c;
    if (q->coverage(0, &a, &b, &c) != KILN_OK) return KILN_BUILD_OVERLAP_UNPROVED;
    if (c.resident) return 0;
    const std::string_view why = sv(c.reason);
    return why == "NotResident" ? KILN_BUILD_OVERLAP_UNLOADED : KILN_BUILD_OVERLAP_UNPROVED;
}

}  // namespace

KilnResult prop_geometry(KilnEntity e, KilnBuildPropGeometry* out) {
    if (!out || out->size < sizeof(KilnBuildPropGeometry)) return KILN_ERR_INVALID_ARGUMENT;
    geometry_init(out, e);
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_spawn || !g_world || !F.props || !server_world()) return KILN_ERR_UNAVAILABLE;
    if (e >= 1 && e <= 1023) return KILN_ERR_INVALID_ARGUMENT;  // players
    if (!fill_info(e, &out->prop)) return KILN_ERR_NOT_FOUND;
    out->prop.size = sizeof out->prop;
    if (out->prop.kind == KILN_TEMPLATE_CREATURE || out->prop.kind == KILN_TEMPLATE_NPC) return KILN_ERR_INVALID_ARGUMENT;
    Scan scan;
    if (const KilnResult rc = scan_loaded(&scan); rc != KILN_OK) return rc;
    if (!scan.rows.count(e)) return KILN_ERR_NOT_FOUND;
    std::lock_guard lock(g_geo_mu);
    measure_into(scan, model_ref_api(), e, out);
    return KILN_OK;
}

KilnResult props_overlapping(const KilnBuildOverlapQuery* q, KilnBuildPropGeometry* out, size_t capacity,
                             KilnBuildOverlapResult* result) {
    if (!q || !result || q->size < sizeof *q || result->size < sizeof *result || q->reserved ||
        q->extent < KILN_BUILD_EXTENT_MODEL || q->extent > KILN_BUILD_EXTENT_EITHER || (capacity && !out))
        return KILN_ERR_INVALID_ARGUMENT;
    for (size_t i = 0; i < capacity; ++i)
        if (out[i].size < sizeof(KilnBuildPropGeometry)) return KILN_ERR_INVALID_ARGUMENT;
    const double qmin[3] = {q->min.x, q->min.y, q->min.z}, qmax[3] = {q->max.x, q->max.y, q->max.z};
    if (!kpb::valid_query(qmin, qmax)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t rsize = result->size;
    std::memset(result, 0, sizeof *result);
    result->size = rsize;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_spawn || !g_world || !F.props || !server_world()) return KILN_ERR_UNAVAILABLE;
    Scan scan;
    if (const KilnResult rc = scan_loaded(&scan); rc != KILN_OK) return rc;
    std::lock_guard lock(g_geo_mu);
    const KilnModelRefApi* mr = model_ref_api();
    uint32_t incomplete = coverage_of(q->min, q->max);
    kpb::Seen seen;
    uint32_t hits = 0;
    for (KilnEntity e : scan.order) {
        if (e >= 1 && e <= 1023) continue;
        const Row& row = scan.rows.at(e);
        // a candidate is a top-level entity, or one whose parent is not loaded here (it is measured on its own)
        if (row.snap.parent && scan.rows.count(row.snap.parent)) continue;
        KilnBuildPropGeometry g{};
        g.size = sizeof g;
        geometry_init(&g, e);
        if (!fill_info(e, &g.prop)) continue;
        g.prop.size = sizeof g.prop;
        if (!candidate_kind(g.prop, q->filter)) continue;
        ++result->scanned;
        const kpb::Extent model = measure_into(scan, mr, e, &g);
        if (!seen.insert(e, g.incarnation)) continue;
        const kpb::Extent collider{};  // unknown: no qualified collider reading (KILN_BUILD_GEO_REASON_UNQUALIFIED)
        const kpb::Decision d = kpb::decide(q->extent, model, collider, qmin, qmax);
        if (d.undecided) {
            ++result->undecided;
            if ((q->extent & KILN_BUILD_EXTENT_MODEL) && !model.known) incomplete |= KILN_BUILD_OVERLAP_MODEL_UNKNOWN;
            if (q->extent & KILN_BUILD_EXTENT_COLLIDER) incomplete |= KILN_BUILD_OVERLAP_COLLIDER_UNKNOWN;
            if (g.model_reason == KILN_BUILD_GEO_REASON_PARTS) incomplete |= KILN_BUILD_OVERLAP_PARTS;
            continue;
        }
        if (!d.match_model && !d.match_collider) continue;
        g.flags |= (d.match_model ? KILN_BUILD_GEO_MATCH_MODEL : 0u) | (d.match_collider ? KILN_BUILD_GEO_MATCH_COLLIDER : 0u);
        if (hits < capacity) {
            g.size = out[hits].size;
            out[hits] = g;
        }
        ++hits;
    }
    result->count = hits;
    result->incomplete = incomplete;
    result->complete = incomplete == 0;
    return hits > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

// The rows: decided once a server world runs (or at once where the answer cannot change).
void props_geometry_caps() {
    std::lock_guard lock(g_geo_mu);
    if (g_geo_row == GeoRow::Decided) return;
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE), 1));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;
    auto row = [&](const char* name, uint32_t state, uint32_t reason, const char* text) {
        caps->report(g_owner, kstr(name), state, reason, kstr(text));
    };
    // Collider extents: no qualified reading of prop physics shapes on any build (unknown, never guessed).
    row("build.prop_collider_bounds", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
        "no qualified reading of prop collider shapes on this build: PropGeometry.Collider stays null");
    KilnBuildInfo bi{};
    bi.size = sizeof bi;
    const bool dedicated = g_api->build_info && g_api->build_info(&bi) == KILN_OK && bi.side == KILN_SIDE_SERVER;
    if (!F.props) {
        row("build.prop_model_bounds", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "prop reading is off on this build");
        row("build.props_overlap", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "prop reading is off on this build");
        g_geo_row = GeoRow::Decided;
        return;
    }
    if (dedicated) {
        // The dedicated server's data has no keen::RenderModel (docs/re/resources.md): identity only, never a guessed box.
        const char* why = "the dedicated server has no model data (keen::RenderModel); a hosted world's server has it";
        row("build.prop_model_bounds", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, why);
        row("build.props_overlap", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE,
            "no model extents in this process: every answer is incomplete (Complete = false)");
        g_geo_row = GeoRow::Decided;
        return;
    }
    if (!world_running()) {
        if (g_geo_row == GeoRow::Unreported) {
            row("build.prop_model_bounds", KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "waiting for a server world");
            row("build.props_overlap", KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "waiting for a server world");
        }
        g_geo_row = GeoRow::Pending;
        return;
    }
    const KilnModelRefApi* mr = model_ref_api();
    KilnModelRefStatus st{};
    st.size = sizeof st;
    const bool layout = mr && mr->status && mr->status(&st) == KILN_OK && st.layout_ok;
    if (!mr) {
        row("build.prop_model_bounds", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
            "kiln.internal.model_ref (kiln.visuals) is not loaded");
    } else if (!layout) {
        row("build.prop_model_bounds", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
            "kiln.types has no keen::RenderModel layout Kiln can read on this build");
    } else {
        row("build.prop_model_bounds", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    }
    const bool residency = g_api->feature(kstr("qualified/queries.collider_residency"));
    if (mr && layout && residency)
        row("build.props_overlap", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    else
        row("build.props_overlap", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
            !residency ? "cell residency is not qualified on this build (queries.collider_residency): no answer is complete"
                       : "no model extents in this process (build.prop_model_bounds)");
    g_geo_row = GeoRow::Decided;
}

}  // namespace kb
