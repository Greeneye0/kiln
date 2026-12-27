// SPDX-License-Identifier: MIT
// gate: binder visuals (kiln.internal.model_ref: read-only model identity from kiln.gamedata and the game's resident RenderModel resources)
// kiln.internal.model_ref v1 (native/core/abi/services/kiln_model_ref.h), registered by the kiln.visuals plugin. Resolves a
// typed model reference to a copied descriptor:
//  - item -> kiln.gamedata ITEMS "iconModel" (the item model route CreatureVisualBlock uses for item:<name> looks);
//  - prop key / template GUID -> kiln.gamedata TEMPLATES "ModelResource.model" (the template's model, docs/re/creatures.md
//    section 4 "Appearance"); a template without ModelResource answers NO_RESOURCE, an empty reference NO_MODEL;
//  - live visual -> the server world's incarnation ledger (kiln.internal.world.lifetime same()) and the session, then the
//    entity's template (kiln.spawn entity_info) as above;
//  - the model GUID -> kiln.assets resource_data of {GUID, keen::RenderModel, 0}, read with kiln.types' layout
//    (model_ref_core.h read_model). A process without RenderModel resources (the dedicated server) answers NO_MODEL_DATA.
// Nothing here writes the game, hooks it, calls a game function or needs a renderer. The row visuals.model_ref says what
// works on this build.

#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <vector>

#include "kiln_api.h"
#include "kiln_game_enum.hpp"
#include "model_ref.h"
#include "model_ref_core.h"
#include "services/kiln_assets.h"
#include "services/kiln_caps.h"
#include "services/kiln_content.h"
#include "services/kiln_gamedata.h"
#include "services/kiln_model_ref.h"
#include "services/kiln_spawn.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"
#include "seh.h"
#include "../world/kiln_world_lifetime_internal.h"

namespace kmr {
namespace {

constexpr uint32_t kRenderModelType = 0x177394c7u;  // FNV-1a-32("keen::RenderModel"), kiln.assets' type key (registry.cpp)
constexpr size_t kMaxModelBytes = size_t{1} << 20;   // a bound on the copy, not a game value

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
ModelLayout g_layout;
std::atomic<int> g_layout_state{0};  // 0 not tried, 1 ok, 2 missing (kiln.types has no RenderModel layout)
std::string g_layout_why;
std::mutex g_mu;  // g_layout, g_layout_why, g_sig
Cache g_cache;
std::atomic<uint64_t> g_generation{1};
std::atomic<uint64_t> g_resolves{0};
std::atomic<int> g_model_data{-1};  // -1 unknown, 0 none seen, 1 a RenderModel resource was resident
struct Signature {
    uint64_t content = 0;
    uint64_t sessions[KILN_WORLD_KINDS] = {};
} g_sig;

KilnStr ks(const char* s) { return KilnStr{s, s ? std::strlen(s) : 0}; }

template <class T>
const T* svc(const char* name, uint32_t version) {
    return g_api ? static_cast<const T*>(g_api->service(ks(name), version)) : nullptr;
}

// The generation moves when content applies again or a world session starts or ends (checked on each resolve and status).
void refresh_generation() {
    Signature now;
    if (const auto* c = svc<KilnContentApi>(KILN_CONTENT_SERVICE, 1)) {
        KilnContentStatus st{};
        st.size = sizeof st;
        if (c->header.size >= offsetof(KilnContentApi, status) + sizeof c->status && c->status && c->status(&st) == KILN_OK) now.content = st.generation;
    }
    if (const auto* w = svc<KilnWorldApi>(KILN_WORLD_SERVICE, 4);
        w && w->header.size >= offsetof(KilnWorldApi, game_world_session) + sizeof(void*) && w->game_world_session)
        for (uint32_t k = 0; k < KILN_WORLD_KINDS; ++k) now.sessions[k] = w->game_world_session(k);
    std::lock_guard lock(g_mu);
    if (std::memcmp(&now, &g_sig, sizeof now) != 0) {
        g_sig = now;
        g_generation.fetch_add(1, std::memory_order_acq_rel);
    }
}

// read_model copies three contiguous floats. Vector3 can inherit them from float3.
bool xyz_layout(const KilnTypesApi* t) {
    const auto* ty = t->type_by_name(ks("keen::Vector3"));
    for (unsigned depth = 0; ty && depth < 8; ++depth) {
        KilnTypeInfo info{};
        info.size = sizeof info;
        if (t->type_info(ty, &info) != KILN_OK || info.kind != KILN_TYPE_STRUCT || info.type_size < 12)
            return false;
        if (!info.field_count) {
            ty = info.inner;
            continue;
        }
        unsigned seen = 0;
        for (uint32_t i = 0; i < info.field_count; ++i) {
            KilnTypeField f{};
            if (t->type_field(ty, i, &f) != KILN_OK || !f.name.ptr) return false;
            if (f.name.len != 1 || *f.name.ptr < 'x' || *f.name.ptr > 'z') continue;
            const unsigned lane = *f.name.ptr - 'x';
            KilnTypeInfo scalar{};
            scalar.size = sizeof scalar;
            if (f.offset != lane * sizeof(float) || t->type_info(f.type, &scalar) != KILN_OK ||
                scalar.kind != KILN_TYPE_F32 || scalar.type_size != sizeof(float)) return false;
            seen |= 1u << lane;
        }
        return seen == 7;
    }
    return false;
}

bool ensure_layout() {
    const int s = g_layout_state.load(std::memory_order_acquire);
    if (s) return s == 1;
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t) return false;  // kiln.types loads after some services: tried again next time
    using kiln::game_enum::field;
    ModelLayout l;
    uint64_t off = 0;
    uint32_t sz = 0;
    const char* missing = nullptr;
    auto need = [&](bool ok, const char* what) {
        if (!ok && !missing) missing = what;
    };
    auto take = [&](const char* type, const char* name, uint32_t* out, uint32_t want) {
        const bool ok = field(t, type, name, &off, &sz) && off < 0x10000 && (!want || sz == want);
        if (ok) *out = static_cast<uint32_t>(off);
        return ok;
    };
    l.model_size = kiln::game_enum::type_size(t, "keen::RenderModel");
    l.material_size = kiln::game_enum::type_size(t, "keen::RenderModelMaterial");
    need(l.material_size != 0, "keen::RenderModelMaterial");
    l.mesh_size = kiln::game_enum::type_size(t, "keen::RenderModelMesh");
    l.lod_size = kiln::game_enum::type_size(t, "keen::RenderModelLod");
    need(l.model_size && l.mesh_size && l.lod_size, "keen::RenderModel, RenderModelMesh or RenderModelLod");
    l.bounds_size = kiln::game_enum::type_size(t, "keen::AxisAlignedBox");
    l.vector_size = kiln::game_enum::type_size(t, "keen::Vector3");
    need(t->type_field && xyz_layout(t), "keen::Vector3 XYZ float lanes");
    need(take("keen::RenderModel", "boundingBox", &l.bounds, l.bounds_size), "keen::RenderModel.boundingBox");
    need(take("keen::AxisAlignedBox", "min", &l.bounds_min, l.vector_size), "keen::AxisAlignedBox.min");
    need(take("keen::AxisAlignedBox", "max", &l.bounds_max, l.vector_size), "keen::AxisAlignedBox.max");
    need(take("keen::RenderModel", "materials", &l.materials, 8), "keen::RenderModel.materials");
    need(take("keen::RenderModel", "meshes", &l.meshes, 8), "keen::RenderModel.meshes");
    need(take("keen::RenderModel", "lods", &l.lods, 8), "keen::RenderModel.lods");
    need(take("keen::RenderModel", "hierarchy", &l.hierarchy, 16), "keen::RenderModel.hierarchy");
    if (!take("keen::RenderModel", "jointCount", &l.joint_count, 2) || l.joint_count + 2 > l.model_size) l.joint_count = 0;
    need(take("keen::RenderModelMesh", "materialIndex", &l.mesh_material, 4), "keen::RenderModelMesh.materialIndex");
    need(take("keen::RenderModelMesh", "vertexCount", &l.mesh_vertex_count, 4), "keen::RenderModelMesh.vertexCount");
    need(take("keen::RenderModelMesh", "indexCount", &l.mesh_index_count, 4), "keen::RenderModelMesh.indexCount");
    need(take("keen::RenderModelLod", "meshOffset", &l.lod_mesh_offset, 4), "keen::RenderModelLod.meshOffset");
    need(take("keen::RenderModelLod", "meshCount", &l.lod_mesh_count, 4), "keen::RenderModelLod.meshCount");
    std::lock_guard lock(g_mu);
    if (g_layout_state.load()) return g_layout_state.load() == 1;
    if (missing || !l.ok()) {
        g_layout_why = std::string("kiln.types has no usable ") + (missing ? missing : "RenderModel layout") + " on this build";
        g_layout_state.store(2, std::memory_order_release);
        return false;
    }
    g_layout = l;
    g_layout_state.store(1, std::memory_order_release);
    return true;
}

// The template's model: HAS_TEMPLATE, then HAS_MODEL / NO_MODEL / NO_RESOURCE. KILN_ERR_NOT_FOUND: no such template.
KilnResult template_model(const KilnGamedataApi* gd, const uint8_t guid[16], KilnModelDescriptor* out) {
    char key[16];
    std::snprintf(key, sizeof key, "0x%08x", fnv_guid(guid));
    KilnGdEntry e{};
    e.size = sizeof e;
    if (KilnResult rc = gd->find(KILN_GD_TEMPLATES, ks(key), &e)) {
        if (rc == KILN_ERR_NOT_FOUND) out->reason = KILN_MODEL_REASON_NOT_FOUND;
        return rc;
    }
    if (std::memcmp(e.guid, guid, 16) != 0) {  // an id collision: never another template's model
        out->reason = KILN_MODEL_REASON_NOT_FOUND;
        return KILN_ERR_NOT_FOUND;
    }
    std::memcpy(out->template_guid, guid, 16);
    out->flags |= KILN_MODEL_HAS_TEMPLATE;
    KilnContentValue v{};
    const KilnResult rc = gd->get(KILN_GD_TEMPLATES, e.id, ks("ModelResource.model"), &v, nullptr);
    if (rc == KILN_ERR_NOT_FOUND) {
        // leaf_at also returns NOT_FOUND for an unreadable component array or a missing field.
        // Only the walker's explicit absent-component result proves there is no model resource.
        char detail[96]{};
        size_t len = 0;
        if (gd->header.size >= offsetof(KilnGamedataApi, get_json) + sizeof gd->get_json && gd->get_json &&
            gd->get_json(KILN_GD_TEMPLATES, e.id, ks("ModelResource"), detail, sizeof detail, &len) == KILN_ERR_NOT_FOUND &&
            std::strcmp(detail, R"({"error":"no component ModelResource"})") == 0)
            out->flags |= KILN_MODEL_NO_RESOURCE;
        else
            out->reason = KILN_MODEL_REASON_LAYOUT;
        return KILN_OK;
    }
    if (rc != KILN_OK) return rc;
    if (v.type != KILN_CV_GUID) {
        out->reason = KILN_MODEL_REASON_LAYOUT;
        return KILN_OK;
    }
    if (guid_zero(v.guid)) {
        out->flags |= KILN_MODEL_NO_MODEL;
        return KILN_OK;
    }
    std::memcpy(out->model_guid, v.guid, 16);
    out->flags |= KILN_MODEL_HAS_MODEL;
    return KILN_OK;
}

// The model's resident bytes and the layout to read them with (never cached: an override can change them at any time).
// Returns a KILN_MODEL_REASON_*, NONE with both filled.
uint32_t model_bytes(const uint8_t guid[16], std::vector<uint8_t>* copy, ModelLayout* l) {
    if (g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side && g_api->side() == KILN_SIDE_SERVER) {
        g_model_data.store(0);
        return KILN_MODEL_REASON_NO_MODEL_DATA;
    }
    const auto* assets = svc<KilnAssetsApi>(KILN_ASSETS_SERVICE, KILN_ASSETS_VERSION);
    if (!assets || assets->header.size < offsetof(KilnAssetsApi, resource_data) + sizeof(void*) || !assets->resource_data)
        return KILN_MODEL_REASON_NOT_READY;
    if (!ensure_layout()) return g_layout_state.load() == 2 ? KILN_MODEL_REASON_LAYOUT : KILN_MODEL_REASON_NOT_READY;
    KilnAssetKey key{};
    std::memcpy(key.guid, guid, 16);
    key.type = kRenderModelType;
    const void* p = nullptr;
    size_t len = 0;
    const KilnResult rc = assets->resource_data(&key, &p, &len);
    if (rc != KILN_OK || !p) return rc == KILN_ERR_NOT_FOUND ? KILN_MODEL_REASON_MODEL_MISSING : KILN_MODEL_REASON_NOT_READY;
    g_model_data.store(1);
    {
        std::lock_guard lock(g_mu);
        *l = g_layout;
    }
    // The resident bytes are the game's: copied through the plugin's SEH-guarded read (seh.cpp, a POD-only frame), then
    // parsed from the copy. A RenderModel resource is its header and small arrays (the vertices live in a content blob).
    if (len > kMaxModelBytes) return KILN_MODEL_REASON_LAYOUT;
    copy->resize(len);
    if (!kvis::seh::copy_in(reinterpret_cast<uintptr_t>(p), copy->data(), len)) return KILN_MODEL_REASON_LAYOUT;
    return KILN_MODEL_REASON_NONE;
}

void model_data(KilnModelDescriptor* out) {
    if (!(out->flags & KILN_MODEL_HAS_MODEL)) return;
    std::vector<uint8_t> copy;
    ModelLayout l;
    if (const uint32_t reason = model_bytes(out->model_guid, &copy, &l); reason != KILN_MODEL_REASON_NONE) {
        out->reason = reason;
        return;
    }
    read_model(copy.data(), copy.size(), l, out);
}

// The facts of a RenderModel's bytes the game has not loaded: kiln.vfx judges a mod's own cooked file with it at start.
KilnResult KILN_CALL t_describe(const void* bytes, size_t len, KilnModelDescriptor* out) {
    if (!bytes || !out || out->size < sizeof(KilnModelDescriptor)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    if (!ensure_layout()) {
        out->reason = g_layout_state.load() == 2 ? KILN_MODEL_REASON_LAYOUT : KILN_MODEL_REASON_NOT_READY;
        return KILN_ERR_UNAVAILABLE;
    }
    if (len > kMaxModelBytes) {
        out->reason = KILN_MODEL_REASON_LAYOUT;
        return KILN_OK;
    }
    ModelLayout l;
    {
        std::lock_guard lock(g_mu);
        l = g_layout;
    }
    out->flags |= KILN_MODEL_HAS_MODEL;
    read_model(static_cast<const uint8_t*>(bytes), len, l, out);
    return KILN_OK;
}

KilnResult KILN_CALL t_resolve(const KilnModelRef* ref, KilnModelDescriptor* out) {
    if (!ref || !out || ref->size < sizeof(KilnModelRef) || out->size < sizeof(KilnModelDescriptor))
        return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    refresh_generation();
    const uint64_t gen = g_generation.load(std::memory_order_acquire);
    out->generation = gen;
    g_resolves.fetch_add(1, std::memory_order_relaxed);
    if (ref->kind == KILN_MODEL_REF_NONE || ref->kind > KILN_MODEL_REF_MODEL) return KILN_ERR_INVALID_ARGUMENT;
    const auto* gd = svc<KilnGamedataApi>(KILN_GAMEDATA_SERVICE, 1);
    if (!gd || gd->header.size < offsetof(KilnGamedataApi, get) + sizeof gd->get || !gd->get || !gd->find) {
        out->reason = KILN_MODEL_REASON_NOT_READY;
        return KILN_ERR_UNAVAILABLE;
    }

    if (ref->kind == KILN_MODEL_REF_LIVE) {
        if (!ref->session || !ref->entity || !ref->serial || ref->serial > UINT32_MAX || ref->world_kind != KILN_WORLD_SERVER)
            return KILN_ERR_INVALID_ARGUMENT;  // only server-world incarnations have a ledger
        const auto* life = svc<KilnWorldLifetimeInternalApi>(KILN_WORLD_LIFETIME_INTERNAL_SERVICE, KILN_WORLD_LIFETIME_INTERNAL_VERSION);
        const auto* w = svc<KilnWorldApi>(KILN_WORLD_SERVICE, 4);
        const auto* sp = svc<KilnSpawnApi>(KILN_SPAWN_SERVICE, KILN_SPAWN_VERSION);
        if (!life || life->header.version != KILN_WORLD_LIFETIME_INTERNAL_VERSION ||
            life->header.size < offsetof(KilnWorldLifetimeInternalApi, same) + sizeof life->same || !life->same ||
            !life->ready || !sp || sp->header.size < offsetof(KilnSpawnApi, world_state) + sizeof sp->world_state ||
            !sp->entity_info || !sp->world_state ||
            !w || w->header.size < offsetof(KilnWorldApi, game_world_session) + sizeof w->game_world_session ||
            !w->game_world_session || !w->server_world || !w->in_program || !g_api->server_world) {
            out->reason = KILN_MODEL_REASON_NOT_READY;
            return KILN_ERR_UNAVAILABLE;
        }
        if (!g_api->on_tick_thread || !g_api->on_tick_thread() || w->in_program()) return KILN_ERR_WRONG_THREAD;
        // A stop advances the session too. During rehosting the core and storage can see different worlds.
        const auto world = g_api->server_world();
        auto check_live = [&]() -> KilnResult {
            if (w->game_world_session(KILN_WORLD_SERVER) != ref->session || !world || g_api->server_world() != world) {
                out->reason = KILN_MODEL_REASON_STALE;
                return KILN_ERR_NOT_FOUND;
            }
            if (w->server_world() != world || sp->world_state() != KILN_SPAWN_WORLD_RUNNING ||
                life->ready(nullptr, 0) != KILN_OK) {
                out->reason = KILN_MODEL_REASON_NOT_READY;
                return KILN_ERR_UNAVAILABLE;
            }
            if (life->same(ref->entity, static_cast<uint32_t>(ref->serial)) != 1) {
                out->reason = KILN_MODEL_REASON_STALE;
                return KILN_ERR_NOT_FOUND;
            }
            return KILN_OK;
        };
        if (const auto rc = check_live(); rc != KILN_OK) return rc;
        KilnEntitySnapshot snap{};
        snap.size = sizeof snap;
        const auto info = sp->entity_info(ref->entity, &snap);
        if (info == KILN_ERR_NOT_FOUND) {
            out->reason = KILN_MODEL_REASON_STALE;
            return info;
        }
        if (info != KILN_OK || !snap.has_template) {
            out->reason = KILN_MODEL_REASON_NOT_READY;
            return KILN_ERR_UNAVAILABLE;
        }
        KilnResult rc = template_model(gd, snap.template_guid.b, out);
        if (rc != KILN_OK) return rc;
        model_data(out);
        // The entity may have ended while it was read: answer only what is true of the incarnation asked for.
        if (const auto state = check_live(); state != KILN_OK) {
            const auto reason = out->reason;
            std::memset(out, 0, sizeof *out);
            out->size = size;
            out->generation = gen;
            out->reason = reason;
            return state;
        }
        out->flags |= KILN_MODEL_LIVE;
        return KILN_OK;
    }

    if (ref->kind == KILN_MODEL_REF_MODEL) {  // the model named directly: nothing to look up in the game's data
        if (guid_zero(ref->template_guid)) return KILN_ERR_INVALID_ARGUMENT;
        std::memcpy(out->model_guid, ref->template_guid, 16);
        out->flags |= KILN_MODEL_HAS_MODEL;
        model_data(out);
        return KILN_OK;
    }

    uint64_t id = 0;
    std::string key;
    if (!cache_key(*ref, &id, &key)) return KILN_ERR_INVALID_ARGUMENT;
    // A reversible game-data edit can land within a pack generation. Always go through gamedata
    // (including its thread and readiness checks) and sample the currently served model.
    KilnResult rc = KILN_OK;
    if (ref->kind == KILN_MODEL_REF_ITEM) {
        KilnContentValue v{};
        rc = gd->get(KILN_GD_ITEMS, ref->item_id, ks("iconModel"), &v, nullptr);
        if (rc == KILN_ERR_NOT_FOUND) out->reason = KILN_MODEL_REASON_NOT_FOUND;
        if (rc == KILN_OK) {
            out->item_id = ref->item_id;
            if (v.type != KILN_CV_GUID) out->reason = KILN_MODEL_REASON_LAYOUT;
            else if (guid_zero(v.guid)) out->flags |= KILN_MODEL_NO_MODEL;
            else {
                std::memcpy(out->model_guid, v.guid, 16);
                out->flags |= KILN_MODEL_HAS_MODEL;
            }
        }
    } else if (ref->kind == KILN_MODEL_REF_PROP) {
        KilnGdEntry e{};
        e.size = sizeof e;
        rc = gd->find(KILN_GD_TEMPLATES, KilnStr{key.data(), key.size()}, &e);
        // find also matches ignoring case: a prop key is exact
        if (rc == KILN_OK && (!e.name.ptr || e.name.len != key.size() || std::memcmp(e.name.ptr, key.data(), key.size()) != 0))
            rc = KILN_ERR_NOT_FOUND;
        if (rc == KILN_ERR_NOT_FOUND) out->reason = KILN_MODEL_REASON_NOT_FOUND;
        if (rc == KILN_OK) rc = template_model(gd, e.guid, out);
    } else {
        rc = template_model(gd, ref->template_guid, out);
    }
    if (rc != KILN_OK) {
        if (rc == KILN_ERR_NOT_FOUND && g_cache.erase(gen, ref->kind, id, key))
            out->generation = g_generation.fetch_add(1, std::memory_order_acq_rel) + 1;
        if (rc != KILN_ERR_NOT_FOUND && out->reason == KILN_MODEL_REASON_NONE) out->reason = KILN_MODEL_REASON_NOT_READY;
        return rc == KILN_ERR_NOT_FOUND || rc == KILN_ERR_WRONG_THREAD ? rc : KILN_ERR_UNAVAILABLE;
    }
    model_data(out);
    KilnModelDescriptor previous{};
    previous.size = size;
    if (g_cache.get(gen, ref->kind, id, key, &previous)) {
        // The cache is a change detector, never permission to bypass a read.
        if (std::memcmp(&previous, out, sizeof previous) == 0) return KILN_OK;
        out->generation = g_generation.fetch_add(1, std::memory_order_acq_rel) + 1;
    }
    g_cache.put(out->generation, ref->kind, id, key, *out);
    return KILN_OK;
}

uint64_t KILN_CALL t_generation() {
    refresh_generation();
    return g_generation.load(std::memory_order_acquire);
}

KilnResult KILN_CALL t_status(KilnModelRefStatus* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    refresh_generation();
    out->model_data = g_model_data.load() == 1;
    out->layout_ok = ensure_layout();
    out->cached = static_cast<uint32_t>(g_cache.size());
    out->generation = g_generation.load();
    out->resolves = g_resolves.load();
    out->hits = g_cache.hits();
    std::string detail;
    {
        std::lock_guard lock(g_mu);
        detail = g_layout_state.load() == 2 ? g_layout_why
                 : g_model_data.load() == 0 ? "no RenderModel resources in this process (a dedicated server): identity only"
                                            : "";
    }
    std::snprintf(out->detail, sizeof out->detail, "%s", detail.c_str());
    return KILN_OK;
}

const KilnModelRefApi kTable = {{sizeof(KilnModelRefApi), KILN_MODEL_REF_VERSION}, &t_resolve, &t_generation, &t_status, &t_describe};

}  // namespace

// Public read-only projection of the private resolver. The client can measure a
// proposed placement without spawning the entity or exposing renderer handles.
KilnResult KILN_CALL model_bounds(uint32_t item_id, KilnStr template_name, KilnVisualsModelBox* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = {};
    KilnModelRef ref{};
    ref.size = sizeof ref;
    if (item_id) {
        if (template_name.len) return KILN_ERR_INVALID_ARGUMENT;
        ref.kind = KILN_MODEL_REF_ITEM;
        ref.item_id = item_id;
    } else {
        if (!template_name.ptr || !template_name.len || template_name.len >= sizeof ref.key ||
            std::memchr(template_name.ptr, 0, template_name.len)) return KILN_ERR_INVALID_ARGUMENT;
        ref.kind = KILN_MODEL_REF_PROP;
        std::memcpy(ref.key, template_name.ptr, template_name.len);
    }
    if (mods_world(g_api) == KILN_WORLD_KINDS) return KILN_ERR_WRONG_THREAD;
    KilnModelDescriptor model{};
    model.size = sizeof model;
    const auto rc = t_resolve(&ref, &model);
    if (rc != KILN_OK) return rc;
    if (model.reason == KILN_MODEL_REASON_MODEL_MISSING ||
        (model.flags & (KILN_MODEL_NO_MODEL | KILN_MODEL_NO_RESOURCE | KILN_MODEL_EMPTY)))
        return KILN_ERR_NOT_FOUND;
    constexpr uint32_t required = KILN_MODEL_HAS_MODEL | KILN_MODEL_HAS_BOUNDS | KILN_MODEL_HAS_GEOMETRY;
    if (model.reason || model.source != KILN_MODEL_SOURCE_RESOURCE || (model.flags & required) != required)
        return KILN_ERR_UNAVAILABLE;
    std::memcpy(out->local_min, model.local_min, sizeof out->local_min);
    std::memcpy(out->local_max, model.local_max, sizeof out->local_max);
    return KILN_OK;
}

uint32_t mods_world(const KilnApi* api) {
    if (!api) return KILN_WORLD_KINDS;
    if (api->server_world && api->server_world())
        return api->on_tick_thread && api->on_tick_thread() ? KILN_WORLD_SERVER : KILN_WORLD_KINDS;
    return api->on_world_thread && api->on_world_thread(KILN_WORLD_CLIENT) ? KILN_WORLD_CLIENT : KILN_WORLD_KINDS;
}

KilnResult resolve(const KilnModelRef* ref, KilnModelDescriptor* out) {
    return t_resolve(ref, out);
}

KilnResult template_own_model(const uint8_t template_guid[16], uint8_t out[16]) {
    const auto* gd = svc<KilnGamedataApi>(KILN_GAMEDATA_SERVICE, 1);
    if (!gd || gd->header.size < offsetof(KilnGamedataApi, get) + sizeof gd->get || !gd->get || !gd->find)
        return KILN_ERR_UNAVAILABLE;
    KilnModelDescriptor d{};
    d.size = sizeof d;
    if (const KilnResult rc = template_model(gd, template_guid, &d); rc != KILN_OK)
        return rc == KILN_ERR_NOT_FOUND || rc == KILN_ERR_WRONG_THREAD ? rc : KILN_ERR_UNAVAILABLE;
    if (!(d.flags & KILN_MODEL_HAS_MODEL)) return KILN_ERR_NOT_FOUND;
    std::memcpy(out, d.model_guid, 16);
    return KILN_OK;
}

KilnResult skeleton(const uint8_t model_guid[16], Skeleton* out) {
    std::vector<uint8_t> copy;
    ModelLayout l;
    const uint32_t reason = model_bytes(model_guid, &copy, &l);
    if (reason == KILN_MODEL_REASON_MODEL_MISSING) return KILN_ERR_NOT_FOUND;
    if (reason != KILN_MODEL_REASON_NONE || !l.ok() || copy.size() < l.model_size) return KILN_ERR_UNAVAILABLE;
    std::memcpy(out->guid, copy.data() + l.hierarchy, 16);
    uint16_t joints = 0;
    if (l.joint_count) std::memcpy(&joints, copy.data() + l.joint_count, sizeof joints);
    out->joints = l.joint_count ? joints : -1;
    return KILN_OK;
}

KilnResult model_ref_register(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    return api->register_service(owner, KilnStr{KILN_MODEL_REF_SERVICE, sizeof(KILN_MODEL_REF_SERVICE) - 1}, &kTable);
}

// The row visuals.model_ref (on_ready): identity needs kiln.gamedata; boxes also need kiln.types' RenderModel layout and
// resident models. A dedicated server reports the row available for identity with the box part named off in its text.
void model_ref_report(const KilnCapsApi* caps) {
    if (!caps || !caps->report) return;
    const auto* gd = svc<KilnGamedataApi>(KILN_GAMEDATA_SERVICE, 1);
    if (!gd || gd->header.size < offsetof(KilnGamedataApi, get) + sizeof gd->get || !gd->get || !gd->find) {
        caps->report(g_owner, ks("visuals.model_ref"), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
                     ks("kiln.gamedata is not loaded: no template or item model can be named"));
        return;
    }
    if (g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side && g_api->side() == KILN_SIDE_SERVER) {
        caps->report(g_owner, ks("visuals.model_ref"), KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE,
                     ks("a dedicated server has no RenderModel resources: models resolve to their GUIDs without boxes"));
        return;
    }
    const bool layout = ensure_layout();
    if (!layout && g_layout_state.load() == 2) {
        std::string why;
        {
            std::lock_guard lock(g_mu);
            why = g_layout_why + "; models resolve to their GUIDs without boxes";
        }
        caps->report(g_owner, ks("visuals.model_ref"), KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, ks(why.c_str()));
        return;
    }
    caps->report(g_owner, ks("visuals.model_ref"), KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, ks(""));
}

void model_ref_unload() {
    g_generation.fetch_add(1, std::memory_order_acq_rel);
}

}  // namespace kmr
