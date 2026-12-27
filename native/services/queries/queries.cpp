// SPDX-License-Identifier: MIT
// gate: binder frame (kiln.queries: per-frame reads of live state, the Gate's frame views; reads only)
// gate: raw-function reads non-function .rdata constant queries/RayMinLength via api->symbol
// kiln.queries (services/kiln_queries.h): the first voxel surface on a segment, and the entities whose origin is inside
// a sphere or a box. Read-only; server world; tick thread. docs/kiln/services/queries.md, docs/re/queries.md.
//
// The ray is the game's own (queries/VoxelRay), called with fixed options {realm, 0, 1, 1}: stop at data that is not
// loaded, and skip thin terrain as the game's ground and sight tests do. Three things the game does not do are done here:
//  - both endpoints are checked against the realm's grid box first (grid.h): outside it the game reads "loaded, empty";
//  - a segment is refused when it has no length as floats (ray.h): the game returns "available, no hit" without looking;
//  - calls are admitted against one budget per published server step (budget.h), because the ray writes the realm's
//    cell cache and may only run on the tick thread.
// A fault in the ray, a grid whose numbers cannot be right, or other bytes at the game's minimum-length constant turn
// queries.voxel_ray off for the process; the entity question does not depend on any of it.
#include "../owner_retire.h"
#include <windows.h>

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <string>
#include <vector>

#include "game_functions/queries.g.h"
#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_queries.h"
#include "services/kiln_world.h"
#include "../world/placement_origins_api.h"
#include "../../core/src/gate_internal.h"
#include "../world/kiln_world_lifetime_internal.h"

#include "budget.h"
#include "config.h"
#include "entities.h"
#include "grid.h"
#include "ray.h"
#include "seh.h"

#include "internal.h"
#include "placement_colliders.h"
#include "placement_voxels.h"
#include "cell_coverage_core.h"

namespace kq {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnWorldApi* g_world = nullptr;
const KilnCapsApi* g_caps = nullptr;
GridLayout g_layout{};
std::atomic<bool> g_grid_ok{false};
}  // namespace kq

namespace {

using kq::g_api;
using kq::g_caps;
using kq::g_layout;
using kq::g_owner;
using kq::g_world;
const KilnWorldLifetimeInternalApi* g_lifetime = nullptr;  // kiln.world's entity lifetime ledger (on_ready)

constexpr char kRayFeature[] = "queries.voxel_ray";

#define KQ_STR(s) KilnStr{s, sizeof(s) - 1}

}  // namespace

void kq::logf(int32_t level, const char* fmt, ...) {
    char text[768];
    va_list v;
    va_start(v, fmt);
    const int n = std::vsnprintf(text, sizeof text, fmt, v);
    va_end(v);
    if (n > 0) g_api->log(g_owner, level, KilnStr{text, static_cast<size_t>(n < static_cast<int>(sizeof text) ? n : static_cast<int>(sizeof text) - 1)});
}

namespace {
using kq::logf;

namespace gf = kiln::gate::functions;

// ---- the ray: what was resolved, and whether it may still be used -------------------------------------------------

std::atomic<bool> g_ray_on{false};  // false from the start, or latched off: never back on in this process
std::string g_ray_start_failure;    // retained until on_ready can report through kiln.caps
kq::Budget g_budget;                // tick thread
// world lifecycle. STARTED comes on the tick thread; STOPPING on whichever thread destroys the world.
std::atomic<uint32_t> g_stopped_session{0};
bool g_in_ray = false;              // tick thread
double g_qpc_ns = 0;                // nanoseconds per performance-counter tick

uint32_t g_grid_session = 0;  // tick thread: the session g_grid was resolved for
uint32_t g_collider_trunc_session = 0;  // tick thread: last server session warned for broad-phase scratch truncation
uintptr_t g_grid = 0;

void report_ray_off(uint32_t reason, KilnStr why) {
    if (!g_caps || !g_caps->report) return;
    // These compositions cannot outlive the ray. Report them here too, so raw capability readers see a fault at once
    // rather than waiting for the managed library's next periodic refresh (or for someone to call a member).
    for (const char* name : {kRayFeature, "queries.ground", "queries.line_of_sight"})
        g_caps->report(g_owner, KilnStr{name, std::strlen(name)}, KILN_CAP_UNAVAILABLE, reason, why);
}

void ray_off(uint32_t reason, const char* why) {
    if (!g_ray_on.exchange(false)) return;
    logf(KILN_LOG_ERROR, "queries: %s: %s is off for this process", why, kRayFeature);
    report_ray_off(reason, KilnStr{why, std::strlen(why)});
}

bool constant(const char* name, int64_t* out) { return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }

// Everything the ray needs from sigdb, and the game's minimum-length constant as its bytes are now.
bool resolve_ray(const char** why) {
    *why = nullptr;
    if (!g_api->feature || !g_api->feature(KQ_STR(kRayFeature))) return *why = "the feature did not resolve on this game build", false;
    if (!gf::queries::voxelRay::is_resolved()) return *why = "symbol queries/VoxelRay is missing", false;
    if (!constant("queries/grid.realms", &g_layout.realms) || !constant("queries/grid.realm_count", &g_layout.realm_count) ||
        !constant("queries/realm.stride", &g_layout.realm_stride) || !constant("queries/ray_grid.origin", &g_layout.origin) ||
        !constant("queries/ray_grid.shift", &g_layout.shift) || !constant("queries/ray_grid.horizontal_count", &g_layout.count_h) ||
        !constant("queries/ray_grid.vertical_count", &g_layout.count_v))
        return *why = "a grid layout constant is missing", false;
    if (!kq::sane_layout(g_layout)) return *why = "the captured grid layout is not a layout", false;
    // sigdb says what the constant should be; only the game's memory says what it is
    int64_t expected = 0;
    uintptr_t at = 0;
    uint32_t bits = 0;
    if (!constant("queries/ray.min_length_bits", &expected) || static_cast<uint32_t>(expected) != kq::kRayMinLengthBits)
        return *why = "constant queries/ray.min_length_bits is not the value this service validates rays against", false;
    if (g_api->symbol(KQ_STR("queries/RayMinLength"), &at) != KILN_OK || !kq::seh_copy(at, &bits, sizeof bits))
        return *why = "the game's minimum ray length cannot be read", false;
    if (bits != kq::kRayMinLengthBits) return *why = "the game's minimum ray length is not 1e-20", false;
    return true;
}

using kq::Clock;

}  // namespace

kq::Clock kq::now() {
    Clock c;
    KilnSessionInfo s{};
    s.size = sizeof s;
    if (g_api->session(&s) == KILN_OK) {
        c.session = s.sessions[KILN_WORLD_SERVER];
        c.world = s.worlds[KILN_WORLD_SERVER] != 0;
    }
    KilnTickInfo t{};
    if (g_api->tick_info(&t) == KILN_OK) c.step = t.step;
    return c;
}

namespace {
using kq::now;
}  // namespace

// There is a server world, it is not being destroyed, and its first Pre was published.
bool kq::world_ready(const Clock& c) { return c.world && c.session != g_stopped_session.load(std::memory_order_acquire) && g_budget.ready(c.session, c.step); }

namespace {
using kq::world_ready;

void KILN_CALL on_world(const KilnWorldEvent* e, void*) {
    if (e && e->event == KILN_WORLD_STOPPING) kq::cells_world_closed(e->kind);
    if (e && e->event == KILN_WORLD_STOPPING) kq::shroud_closed(e->kind, e->session);
    if (!e || e->kind != KILN_WORLD_SERVER) return;
    if (e->event == KILN_WORLD_STOPPING) {
        g_stopped_session.store(e->session, std::memory_order_release);
        kq::path_world_closed(e->session);
        kq::water_world_closed();
        kq::ground_world_closed();
        kq::doors_closed();
        return;
    }
    if (e->event != KILN_WORLD_STARTED) return;
    // tick thread, before the world's first Pre: the step published now is the one to get past
    KilnTickInfo t{};
    g_api->tick_info(&t);
    g_budget.world_started(e->session, t.step);
    g_grid = 0;
    g_grid_session = 0;
    g_collider_trunc_session = 0;
}

uintptr_t grid_of(const Clock& c) {
    if (g_grid_session != c.session || !g_grid) {
        g_grid = g_api->singleton(g_api->server_world(), KQ_STR("ecs::VoxelGrid"));
        g_grid_session = c.session;
    }
    return g_grid;
}

template <typename Result>
KilnResult refuse(Result* out, const char* reason, size_t len) {
    out->ok = 0;
    out->reason = KilnStr{reason, len};
    return KILN_OK;
}
#define KQ_REFUSE(out, reason) refuse(out, reason, sizeof(reason) - 1)

bool charge(KilnOwner owner, uint32_t reads);  // the Gate section below

// A ray; `owner` (ray_voxels_by's asking mod, 0: ray_voxels) has it charged as one read of its frame budget, once it is
// cast: a ray refused before (bad arguments, no world, out of the grid, the shared ray budget spent) charges nothing, and
// one the mod's strict budget refuses (FrameBudget) leaves the ray budget and the game unasked (Codex R4-01)
KilnResult ray_voxels(KilnOwner owner, const KilnQueryRayRequest* req, KilnQueryRayResult* out) {
    if (!req || !out || req->size < sizeof(KilnQueryRayRequest) || out->size < sizeof(KilnQueryRayResult)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof(KilnQueryRayResult));
    out->size = size;
    out->reason = KilnStr{"", 0};
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    // on the world's thread too: inside a program's update or a wrap stage the world is mid-step (internal.h)
    if (kq::in_program()) return out->reason = KQ_STR(kq::kInsideProgram), KILN_ERR_WRONG_THREAD;
    const double from[3] = {req->from.x, req->from.y, req->from.z}, to[3] = {req->to.x, req->to.y, req->to.z};
    for (int i = 0; i < 3; ++i)
        if (!std::isfinite(from[i]) || !std::isfinite(to[i])) return KILN_ERR_INVALID_ARGUMENT;
    if (req->realm >= kq::kMaxRealms) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_ray_on.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    const Clock c = now();
    if (!world_ready(c)) return KQ_REFUSE(out, "WorldNotReady");
    kq::RayFloats ray;
    if (!kq::narrow_ray(from, to, &ray)) return KILN_ERR_INVALID_ARGUMENT;
    if (g_in_ray) return KQ_REFUSE(out, "ReentrantQuery");

    kq::RealmBox box;
    const uintptr_t grid = grid_of(c);
    switch (kq::read_realm_box(grid, req->realm, g_layout, &kq::seh_copy, &box)) {
        case kq::GridRead::Ok: break;
        case kq::GridRead::NoGrid: return KQ_REFUSE(out, "WorldNotReady");
        case kq::GridRead::BadRealm: return KILN_ERR_INVALID_ARGUMENT;
        case kq::GridRead::BadMetadata: kq::g_grid_ok.store(false, std::memory_order_release); ray_off(KILN_CAP_REASON_FAULTED, "the voxel grid's realm table is not what this game build's layout says"); return KILN_ERR_UNAVAILABLE;
        case kq::GridRead::Fault: kq::g_grid_ok.store(false, std::memory_order_release); ray_off(KILN_CAP_REASON_FAULTED, "reading the voxel grid faulted"); return KILN_ERR_UNAVAILABLE;
    }
    if (!kq::box_contains(box, ray.from) || !kq::box_contains(box, ray.to)) return KQ_REFUSE(out, "OutOfGrid");

    if (owner) {
        switch (g_budget.check(c.session, c.step)) {
            case kq::Admit::Ok: break;
            case kq::Admit::WorldNotReady: return KQ_REFUSE(out, "WorldNotReady");
            case kq::Admit::BudgetExceeded: g_budget.refuse(c.step, owner); return KQ_REFUSE(out, "BudgetExceeded");
        }
        if (!charge(owner, 1)) return KQ_REFUSE(out, "FrameBudget");
    }
    // the bucket counts the ray for its owner too (ray_usage: what each used in the last step)
    switch (g_budget.admit(c.session, c.step, owner)) {
        case kq::Admit::Ok: break;
        case kq::Admit::WorldNotReady: return KQ_REFUSE(out, "WorldNotReady");
        case kq::Admit::BudgetExceeded: g_budget.refuse(c.step, owner); return KQ_REFUSE(out, "BudgetExceeded");
    }
    alignas(16) unsigned char hit[kq::kHitBytes] = {};
    const uint8_t options[4] = {static_cast<uint8_t>(req->realm), 0, 1, 1};
    LARGE_INTEGER t0, t1;
    g_in_ray = true;
    QueryPerformanceCounter(&t0);
    const auto res = gf::queries::voxelRay::call(g_owner, hit, reinterpret_cast<void*>(grid), ray.from, ray.to, options);
    QueryPerformanceCounter(&t1);
    g_in_ray = false;
    g_budget.charge(static_cast<uint64_t>(static_cast<double>(t1.QuadPart - t0.QuadPart) * g_qpc_ns));
    if (!res.ok()) {
        const unsigned long code = res.status == KILN_GF_ERR_FAULTED ? 0xC0000005ul : static_cast<unsigned long>(res.status);
        char why[96];
        std::snprintf(why, sizeof why, "the game's voxel ray faulted (0x%08lx)", code);
        ray_off(KILN_CAP_REASON_FAULTED, why);
        return KILN_ERR_UNAVAILABLE;
    }
    kq::RayHit h{};
    switch (kq::read_hit(hit, &h)) {
        case kq::RayOutcome::OutOfGrid: return KQ_REFUSE(out, "OutOfGrid");
        case kq::RayOutcome::NotLoaded: return KQ_REFUSE(out, "NotLoaded");
        case kq::RayOutcome::InvalidHit: return KQ_REFUSE(out, "InvalidHit");
        case kq::RayOutcome::Clear: out->ok = 1; return KILN_OK;
        case kq::RayOutcome::Hit: break;
    }
    out->ok = 1;
    out->hit = 1;
    out->material = h.material;
    out->voxel = h.voxel;
    out->position = KilnVec3{h.position[0], h.position[1], h.position[2]};
    const double dx = static_cast<double>(h.position[0]) - ray.from[0], dy = static_cast<double>(h.position[1]) - ray.from[1], dz = static_cast<double>(h.position[2]) - ray.from[2];
    out->distance = std::sqrt(dx * dx + dy * dy + dz * dz);
    return KILN_OK;
}
KilnResult KILN_CALL t_ray_voxels(const KilnQueryRayRequest* req, KilnQueryRayResult* out) { return ray_voxels(0, req, out); }

// The last finished step's bucket and each owner's part of it (budget.h Usage): a read of Kiln's own counts, no game call
KilnResult KILN_CALL t_ray_usage(KilnQueryRayUsage* out, KilnQueryRayUse* uses, uint32_t capacity) {
    if (!out || out->size < sizeof(KilnQueryRayUsage) || (capacity && !uses)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof(KilnQueryRayUsage));
    out->size = size;
    out->reason = KilnStr{"", 0};
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    const Clock c = now();
    if (!world_ready(c)) return KQ_REFUSE(out, "WorldNotReady");
    const kq::Usage u = g_budget.usage(c.session, c.step);
    const kq::Limits l = g_budget.limits();
    out->ok = 1;
    out->step = u.step;
    out->rays = u.rays;
    out->refused = u.refused;
    out->nanoseconds = u.ns;
    out->max_rays = l.max_rays;
    out->max_microseconds = l.max_microseconds;
    out->owners = static_cast<uint32_t>(u.owners.size());
    out->written = std::min(out->owners, capacity);
    for (uint32_t i = 0; i < out->written; ++i)
        uses[i] = KilnQueryRayUse{sizeof(KilnQueryRayUse), u.owners[i].rays, u.owners[i].refused, 0, u.owners[i].owner, u.owners[i].ns};
    return KILN_OK;
}

// ---- entity origins ----------------------------------------------------------------------------------------------------

uint32_t g_transform_hash = 0;
std::vector<KilnEntity> g_ids;       // tick thread scratch
std::vector<kq::Origin> g_origins;
size_t g_origins_read = 0;           // entity origins read so far (tick thread): what entities_by counts for its mod

// entities and entities_with_by: the entities that have the per-entity component `listed`, by their origins
KilnResult entities_listed(uint32_t listed, const KilnQueryEntityRequest* req, KilnEntity* ids, uint32_t capacity,
                           KilnQueryEntityResult* out) {
    if (!req || !out || req->size < sizeof(KilnQueryEntityRequest) || out->size < sizeof(KilnQueryEntityResult) || (capacity && !ids)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof(KilnQueryEntityResult));
    out->size = size;
    out->reason = KilnStr{"", 0};
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    // a program slice may run on the tick thread: other programs write the positions read below
    if (kq::in_program()) return out->reason = KQ_STR(kq::kInsideProgram), KILN_ERR_WRONG_THREAD;
    if (req->shape != KILN_QUERY_SHAPE_SPHERE && req->shape != KILN_QUERY_SHAPE_BOX) return KILN_ERR_INVALID_ARGUMENT;
    kq::Shape shape;
    shape.box = req->shape == KILN_QUERY_SHAPE_BOX;
    shape.center[0] = req->center.x, shape.center[1] = req->center.y, shape.center[2] = req->center.z;
    shape.half[0] = req->half_extents.x, shape.half[1] = req->half_extents.y, shape.half[2] = req->half_extents.z;
    shape.radius = req->radius;
    if (!shape.box) shape.half[0] = shape.half[1] = shape.half[2] = 0;
    if (!kq::valid_shape(shape)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_world || !g_transform_hash || !g_api->feature(KQ_STR("world.entities")) || !g_api->feature(KQ_STR("world.find"))) return KILN_ERR_UNAVAILABLE;
    if (!listed) return KILN_ERR_INVALID_ARGUMENT;  // no component named
    const Clock c = now();
    if (!world_ready(c)) {
        out->reason = KQ_STR("WorldNotReady");
        return KILN_OK;
    }
    // every entity with that component, then each one's position in the same callback: nothing moves in between
    uint32_t count = 0;
    if (g_ids.size() < 4096) g_ids.resize(4096);
    for (int attempt = 0; attempt < 4; ++attempt) {
        const KilnResult rc = g_world->find(listed, g_ids.data(), static_cast<uint32_t>(g_ids.size()), &count);
        if (rc == KILN_OK) break;
        if (rc == KILN_ERR_NOT_FOUND) {
            count = 0;
            break;
        }
        if (rc == KILN_ERR_UNAVAILABLE || rc == KILN_ERR_WRONG_THREAD) return rc;
        if (rc != KILN_ERR_BUFFER_TOO_SMALL || attempt == 3) return KILN_ERR_INTERNAL;
        g_ids.resize(static_cast<size_t>(count) + 1024);
    }
    g_origins.clear();
    for (uint32_t i = 0; i < count; ++i) {
        KilnVec3 p{};
        ++g_origins_read;
        const KilnResult rc = g_world->position(g_ids[i], &p);
        if (rc == KILN_ERR_NOT_FOUND) continue;  // gone, or it never had a place
        if (rc != KILN_OK) return rc;           // unavailable is not a successful empty overlap
        g_origins.push_back({g_ids[i], p.x, p.y, p.z});
    }
    const std::vector<uint32_t> inside = kq::origins_inside(g_origins, shape, req->exclude);
    out->ok = 1;
    out->total = static_cast<uint32_t>(inside.size());
    out->written = out->total < capacity ? out->total : capacity;
    for (uint32_t i = 0; i < out->written; ++i) ids[i] = inside[i];
    return KILN_OK;
}

KilnResult KILN_CALL t_entities(const KilnQueryEntityRequest* req, KilnEntity* ids, uint32_t capacity, KilnQueryEntityResult* out) {
    return entities_listed(g_transform_hash, req, ids, capacity, out);
}

// ---- the Gate (lane G10's review): a query's reads counted against the asking mod's frame-read budget ----
// kiln.internal.gate frame_charge (DESIGN 4.1, Q4: soft by default, the operator makes it strict); a Kiln without it
// counts nothing and answers as before
const KilnGateInternalApi* gate_internal() {
    static const KilnGateInternalApi* t = [] {
        const auto* g = static_cast<const KilnGateInternalApi*>(
            g_api->service(KilnStr{KILN_GATE_INTERNAL_SERVICE, sizeof KILN_GATE_INTERNAL_SERVICE - 1}, KILN_GATE_INTERNAL_VERSION));
        return g && g->header.size >= offsetof(KilnGateInternalApi, frame_charge) + sizeof(void*) && g->frame_charge ? g : nullptr;
    }();
    return t;
}
// false: over the owner's strict budget (the query gives nothing)
bool charge(KilnOwner owner, uint32_t reads) {
    const KilnGateInternalApi* g = owner && reads ? gate_internal() : nullptr;
    return !g || g->frame_charge(owner, KILN_WORLD_SERVER, reads) != KILN_ERR_UNAVAILABLE;
}

}  // namespace
bool kq::frame_charge(KilnOwner owner, uint32_t reads) { return charge(owner, reads); }
namespace {

KilnResult KILN_CALL t_ray_voxels_by(KilnOwner owner, const KilnQueryRayRequest* req, KilnQueryRayResult* out) {
    return ray_voxels(owner, req, out);
}
// The positions one call read are charged to its mod; over a strict budget the call gives nothing.
KilnResult charged(KilnOwner owner, size_t read_before, KilnResult rc, KilnQueryEntityResult* out) {
    if (rc != KILN_OK || !out->ok) return rc;
    if (!charge(owner, static_cast<uint32_t>(g_origins_read - read_before))) {
        out->ok = 0, out->written = 0, out->total = 0;
        out->reason = KQ_STR("FrameBudget");
    }
    return KILN_OK;
}
KilnResult KILN_CALL t_entities_by(KilnOwner owner, const KilnQueryEntityRequest* req, KilnEntity* ids, uint32_t capacity,
                                   KilnQueryEntityResult* out) {
    const size_t read_before = g_origins_read;
    const KilnResult rc = t_entities(req, ids, capacity, out);
    return charged(owner, read_before, rc, out);
}
KilnResult KILN_CALL t_entities_with_by(KilnOwner owner, KilnStr component, const KilnQueryEntityRequest* req, KilnEntity* ids,
                                        uint32_t capacity, KilnQueryEntityResult* out) {
    // hash 0: no name, or no kiln.world to ask; entities_listed says which
    const uint32_t hash = component.ptr && component.len && g_world && g_world->component_hash ? g_world->component_hash(component) : 0;
    const size_t read_before = g_origins_read;
    const KilnResult rc = entities_listed(hash, req, ids, capacity, out);
    return charged(owner, read_before, rc, out);
}

// Exclusions name entities by id. They are taken only under kiln.world's entity lifetime ledger, and only for ids that
// have an incarnation now: the managed caller validated each handle's (id, incarnation) in this step on this thread,
// and an id without one (from before the ledger covered the world, or forgotten) could name a later entity. Both
// placement entry points enforce the same policy reported to managed callers, before either query spends its budget.
constexpr char kPlacementExclusions[] = "queries.placement_exclusions";
constexpr char kEntityLifetimeUnverified[] = "EntityLifetimeUnverified";

bool exclusions_enrolled(const KilnEntity* excluded, uint32_t count) {
    if (!count) return true;
    const auto* t = g_lifetime;
    if (!t || t->ready(nullptr, 0) != KILN_OK) return false;
    for (uint32_t i = 0; i < count; ++i) {
        uint32_t incarnation = 0;
        if (t->current(excluded[i], &incarnation) != KILN_OK || !incarnation) return false;
    }
    return true;
}
constexpr uint32_t kPlacementOrigins = 4096;
// The engine keeps a sparse world map even in an empty save. find_bounded visits its occupancy bitmap
// (one word per 64 slots), then reads at most kPlacementOrigins transforms.
constexpr uint32_t kPlacementHashSlots = 4 * 1024 * 1024;
constexpr uint32_t kPlacementScansPerStep = 1;

KilnResult KILN_CALL t_placement_origins_by(KilnOwner owner, const KilnQueryEntityRequest* req, const KilnEntity* excluded,
                                            uint32_t count, KilnQueryEntityResult* out) {
    if (!req || !out || req->size < sizeof *req || out->size < sizeof *out || req->shape != KILN_QUERY_SHAPE_BOX ||
        req->exclude || count > 9 || (count && !excluded)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    *out = {};
    out->size = size;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (kq::in_program()) return out->reason = KQ_STR(kq::kInsideProgram), KILN_ERR_WRONG_THREAD;
    const kq::Shape box{true, {req->center.x, req->center.y, req->center.z},
                        {req->half_extents.x, req->half_extents.y, req->half_extents.z}};
    if (!kq::valid_shape(box)) return KILN_ERR_INVALID_ARGUMENT;
    if (!exclusions_enrolled(excluded, count)) return KQ_REFUSE(out, kEntityLifetimeUnverified);
    if (!g_world || g_world->header.size < sizeof(KilnWorldBoundedFindApi) || !g_transform_hash ||
        !g_world->position || !g_api->feature(KQ_STR("world.entities")) || !g_api->feature(KQ_STR("world.find")))
        return KILN_ERR_UNAVAILABLE;
    const auto* world = reinterpret_cast<const KilnWorldBoundedFindApi*>(g_world);
    if (!world->find_bounded) return KILN_ERR_UNAVAILABLE;
    const Clock current = now();
    if (!world_ready(current)) return KQ_REFUSE(out, "WorldNotReady");

    static Clock last{};
    static uint32_t scans = 0;
    if (current.session != last.session || current.step != last.step) {
        last = current;
        scans = 0;
    }
    if (scans >= kPlacementScansPerStep) return KQ_REFUSE(out, "BudgetExceeded");
    ++scans;

    // The batch scanner takes no exclusions: a query with any goes through the scan below, which skips them.
    const auto* batch = count ? nullptr : static_cast<const KilnWorldPlacementOriginApi*>(
        g_api->service(KQ_STR(kWorldOriginScan), kWorldOriginScanVersion));
    if (batch && batch->header.size >= sizeof(KilnWorldPlacementOriginApi) && batch->origin_overlap) {
        const KilnWorldPlacementOriginRequest request{current.session, current.step, req->center, req->half_extents};
        KilnWorldPlacementOriginResult result{};
        const auto rc = batch->origin_overlap(&request, &result);
        if (rc == KILN_OK) {
            if (!charge(owner, result.visited)) return KQ_REFUSE(out, "FrameBudget");
            switch (result.status) {
                case KILN_WORLD_ORIGIN_CLEAR:
                case KILN_WORLD_ORIGIN_OCCUPIED:
                    out->ok = 1;
                    out->total = result.status == KILN_WORLD_ORIGIN_OCCUPIED ? 1 : 0;
                    return KILN_OK;
                case KILN_WORLD_ORIGIN_BUDGET: return KQ_REFUSE(out, "BudgetExceeded");
                case KILN_WORLD_ORIGIN_LIMIT: return KQ_REFUSE(out, "OriginScanLimit");
                default: return KQ_REFUSE(out, "OriginUnreadable");
            }
        }
        if (rc != KILN_ERR_UNAVAILABLE) return rc;
    }

    KilnEntity ids[kPlacementOrigins];
    uint32_t found = 0;
    const auto find = world->find_bounded(g_transform_hash, ids, kPlacementOrigins, kPlacementHashSlots, &found);
    if (find == KILN_ERR_BUFFER_TOO_SMALL || found > kPlacementOrigins) return KQ_REFUSE(out, "OriginScanLimit");
    if (find == KILN_ERR_NOT_FOUND) return KQ_REFUSE(out, "OriginUnreadable");
    if (find != KILN_OK) return find;
    if (!charge(owner, found)) return KQ_REFUSE(out, "FrameBudget");

    for (uint32_t i = 0; i < found; ++i) {
        bool skip = false;
        for (uint32_t j = 0; j < count; ++j) if (ids[i] == excluded[j]) { skip = true; break; }
        if (skip) continue;
        KilnVec3 p{};
        if (g_world->position(ids[i], &p) != KILN_OK ||
            !std::isfinite(p.x) || !std::isfinite(p.y) || !std::isfinite(p.z))
            return KQ_REFUSE(out, "OriginUnreadable");
        if (std::fabs(p.x - box.center[0]) <= box.half[0] &&
            std::fabs(p.y - box.center[1]) <= box.half[1] &&
            std::fabs(p.z - box.center[2]) <= box.half[2]) {
            out->total = 1;
            break;
        }
    }
    out->ok = 1;
    return KILN_OK;
}

KilnResult KILN_CALL t_placement_volume_by(KilnOwner owner, uint32_t realm, const KilnQueryEntityRequest* req,
                                          const KilnEntity* excluded, uint32_t count, uint32_t checks, KilnQueryEntityResult* out) {
    if (!req || !out || req->size < sizeof(*req) || out->size < sizeof(*out) ||
        req->shape != KILN_QUERY_SHAPE_BOX || req->exclude || !checks || (checks & ~3u) || count > 9 || (count && !excluded))
        return KILN_ERR_INVALID_ARGUMENT;
    *out = {sizeof(*out), 0, {}, 0, 0};
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_world || g_world->header.size < offsetof(KilnWorldApi, in_program) + sizeof g_world->in_program || !g_world->in_program)
        return KQ_REFUSE(out, "ProgramGuardUnavailable");
    if (kq::in_program()) return out->reason = KQ_STR(kq::kInsideProgram), KILN_ERR_WRONG_THREAD;
    const kq::Shape shape{true, {req->center.x, req->center.y, req->center.z},
                              {req->half_extents.x, req->half_extents.y, req->half_extents.z}};
    if (!kq::valid_shape(shape) || shape.half[0] <= 0 || shape.half[1] <= 0 || shape.half[2] <= 0)
        return KILN_ERR_INVALID_ARGUMENT;
    if (realm) return KQ_REFUSE(out, "VolumeRealmUnavailable");
    if (!exclusions_enrolled(excluded, count)) return KQ_REFUSE(out, kEntityLifetimeUnverified);
    const auto clock = now();
    if (!world_ready(clock)) return KQ_REFUSE(out, "WorldNotReady");
    // One volume a step, with a slot of its own for Kiln's rider recovery (owner 0): a rescue never waits behind a
    // flight's, a pet's or a mod's check, and none of them waits behind it.
    static Clock taken[2]{};
    Clock& last = taken[owner == 0];
    if (last.session == clock.session && last.step == clock.step) return KQ_REFUSE(out, "BudgetExceeded");
    if (!charge(owner, 1)) return KQ_REFUSE(out, "FrameBudget");
    last = clock;
    uint32_t covered = 0;
    auto stopped = [&](const char* why, bool blocked) -> KilnResult {
        const auto after = now();
        if (!world_ready(after) || after.session != clock.session || after.step != clock.step) return KQ_REFUSE(out, "WorldChanged");
        out->ok = blocked;
        out->written = covered;
        out->total = blocked ? 1 : 0;
        out->reason = {why, std::strlen(why)};
        return KILN_OK;
    };
    const char* collider_uncertainty = nullptr;
    const char* collider_note = nullptr;
    if (checks & 2u) {
        const bool resident = kq::check_collider_residency(clock, realm, req->center, req->half_extents);
        const auto hit = kq::check_collider_volume(*req, excluded, count);
        if (hit.occupied) return stopped(hit.reason, true);
        if (!hit.known) collider_uncertainty = hit.reason;
        else if (!resident || !kq::check_collider_residency(clock, realm, req->center, req->half_extents))
            collider_uncertainty = "ColliderResidencyUnverified";
        else {
            covered |= 2u;
            collider_note = "RegisteredCollidersOnly";
        }
    }
    if (checks & 1u) {
        const auto* build = static_cast<const KilnBuildApi*>(g_api->service(KQ_STR(KILN_BUILD_SERVICE), KILN_BUILD_VERSION));
        const auto box = kq::placement_voxel_box(req->center, req->half_extents, realm);
        const auto v = kq::check_placement_voxels(g_api, build, clock, box);
        if (v.status != kq::VoxelPlacementStatus::Clear)
            return stopped(v.status == kq::VoxelPlacementStatus::PendingBudget ? "BudgetExceeded" : v.reason,
                           v.status == kq::VoxelPlacementStatus::Blocked);
        covered |= 1u;
    }
    if (collider_uncertainty) return stopped(collider_uncertainty, false);
    const auto after = now();
    if (!world_ready(after) || after.session != clock.session || after.step != clock.step) return KQ_REFUSE(out, "WorldChanged");
    out->ok = 1;
    out->written = covered;
    if (collider_note) out->reason = {collider_note, std::strlen(collider_note)};
    return KILN_OK;
}

// ---- streaming cell coverage (33.x, api-geometry; cell_coverage_core.h) -------------------------------------------
// coverage: one residency probe per terrain cell of the box (queries.collider_residency), all on one step.
KilnResult KILN_CALL t_coverage(uint32_t realm, const KilnVec3* lo, const KilnVec3* hi, KilnQueryCoverage* out) {
    if (!lo || !hi || !out || out->size < sizeof(*out)) return KILN_ERR_INVALID_ARGUMENT;
    *out = {sizeof(*out), 0, 0, 0, {}};
    namespace cr = kq::cell_coverage;
    if (!cr::finite(*lo) || !cr::finite(*hi) || lo->x > hi->x || lo->y > hi->y || lo->z > hi->z)
        return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (kq::in_program()) return out->reason = KQ_STR(kq::kInsideProgram), KILN_ERR_WRONG_THREAD;
    if (realm) return out->reason = KQ_STR("RealmUnavailable"), KILN_OK;
    if (!g_api->feature(KQ_STR("qualified/queries.collider_residency"))) return out->reason = KQ_STR("ResidencyUnverified"), KILN_OK;
    std::vector<cr::Probe> probes;
    switch (cr::probes(*lo, *hi, KILN_QUERY_COVERAGE_MAX_CELLS, &probes)) {
    case cr::Cells::OutOfGrid: return out->reason = KQ_STR("OutOfGrid"), KILN_OK;
    case cr::Cells::TooLarge: return out->reason = KQ_STR("TooLarge"), KILN_OK;
    case cr::Cells::Ok: break;
    }
    const auto clock = now();
    if (!world_ready(clock)) return out->reason = KQ_STR("WorldNotReady"), KILN_OK;
    const double y = (lo->y + hi->y) / 2;
    for (const auto& p : probes) {
        KilnVec3 c, h;
        cr::probe_box(p, y, &c, &h);
        if (!kq::check_collider_residency(clock, 0, c, h)) return out->reason = KQ_STR("NotResident"), KILN_OK;
        ++out->cells;
    }
    const auto after = now();
    if (!world_ready(after) || after.session != clock.session || after.step != clock.step)
        return out->reason = KQ_STR("WorldChanged"), KILN_OK;
    out->resident = 1;
    return KILN_OK;
}

KilnResult KILN_CALL t_colliders_by(KilnOwner owner, const KilnQueryEntityRequest* req, KilnEntity* ids, uint32_t capacity,
                                    KilnQueryEntityResult* out) {
    if (!req || !out || req->size < sizeof(KilnQueryEntityRequest) || out->size < sizeof(KilnQueryEntityResult) ||
        (capacity && !ids))
        return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof(KilnQueryEntityResult));
    out->size = size;
    out->reason = KilnStr{"", 0};
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (kq::in_program()) return out->reason = KQ_STR(kq::kInsideProgram), KILN_ERR_WRONG_THREAD;
    if (req->shape != KILN_QUERY_SHAPE_SPHERE && req->shape != KILN_QUERY_SHAPE_BOX) return KILN_ERR_INVALID_ARGUMENT;
    kq::Shape shape;
    shape.box = req->shape == KILN_QUERY_SHAPE_BOX;
    shape.center[0] = req->center.x, shape.center[1] = req->center.y, shape.center[2] = req->center.z;
    shape.half[0] = req->half_extents.x, shape.half[1] = req->half_extents.y, shape.half[2] = req->half_extents.z;
    shape.radius = req->radius;
    if (!shape.box) shape.half[0] = shape.half[1] = shape.half[2] = 0;
    if (!kq::valid_shape(shape)) return KILN_ERR_INVALID_ARGUMENT;
    if (shape.box) {
        if (shape.half[0] > KILN_QUERY_COLLIDER_MAX_EXTENT || shape.half[1] > KILN_QUERY_COLLIDER_MAX_EXTENT ||
            shape.half[2] > KILN_QUERY_COLLIDER_MAX_EXTENT)
            return KILN_ERR_INVALID_ARGUMENT;
    } else if (shape.radius > KILN_QUERY_COLLIDER_MAX_EXTENT) {
        return KILN_ERR_INVALID_ARGUMENT;
    }
    if (!g_world || !g_world->position || !g_api->feature(KQ_STR("world.entities"))) return KILN_ERR_UNAVAILABLE;
    const Clock c = now();
    if (!world_ready(c)) return KQ_REFUSE(out, "WorldNotReady");

    const kq::ColliderCollectResult hit = kq::query_collider_volume(*req);
    if (hit.unavailable) return KILN_ERR_UNAVAILABLE;
    if (!hit.ok) return out->reason = KilnStr{hit.reason, std::strlen(hit.reason)}, KILN_OK;

    // Read positions ONLY of the overlapping collider set (O(hits), never a full world scan).
    struct Entry {
        KilnEntity id;
        double d2;
    };
    std::vector<Entry> matches;
    matches.reserve(hit.entities.size());
    const double r2 = shape.box ? 0.0 : shape.radius * shape.radius;
    uint32_t reads = 0;
    for (const KilnEntity id : hit.entities) {
        KilnVec3 p{};
        ++reads;
        const KilnResult prc = g_world->position(id, &p);
        if (prc == KILN_ERR_NOT_FOUND) continue;
        if (prc != KILN_OK) return prc;
        const double dx = p.x - shape.center[0], dy = p.y - shape.center[1], dz = p.z - shape.center[2];
        const double d2 = dx * dx + dy * dy + dz * dz;
        if (!shape.box && d2 > r2) continue;
        matches.push_back({id, d2});
    }
    if (!charge(owner, reads ? reads : 1u)) return KQ_REFUSE(out, "FrameBudget");
    std::sort(matches.begin(), matches.end(), [](const Entry& a, const Entry& b) {
        return a.d2 < b.d2 || (a.d2 == b.d2 && a.id < b.id);
    });
    out->ok = 1;
    out->total = static_cast<uint32_t>(matches.size());
    out->written = out->total < capacity ? out->total : capacity;
    if (!hit.complete) {
        out->reason = KQ_STR("ColliderBufferTruncated");
        if (g_collider_trunc_session != c.session) {
            g_collider_trunc_session = c.session;
            logf(KILN_LOG_WARN, "queries: broad-phase collider query exceeded scratch capacity; returning partial results (Truncated = true)");
        }
    }
    for (uint32_t i = 0; i < out->written; ++i) ids[i] = matches[i].id;
    return KILN_OK;
}

const KilnQueriesApi kTable = {{sizeof(KilnQueriesApi), KILN_QUERIES_VERSION}, &t_ray_voxels, &t_entities, &kq::t_path_submit, &kq::t_path_cancel, &kq::t_path_poll, &kq::t_path_retire,
                               &t_ray_voxels_by, &t_entities_by, &kq::t_water, &kq::t_water_add, &kq::t_water_remove,
                               &kq::t_water_clear_box, &kq::t_path_submit_ex, &kq::t_path_poll_ex,
                               &kq::t_door_bind, &kq::t_door_state, &kq::t_door_set, &kq::t_door_lock, &kq::t_door_release_owner,
                               &kq::t_playable_bounds, &kq::t_shroud_sample, &t_placement_origins_by, &t_placement_volume_by,
                               &t_coverage, &kq::t_water_lakes, &kq::t_water_lake_set, &t_ray_usage, &t_colliders_by,
                               &t_entities_with_by, &kq::t_shroud_patches};
static_assert(sizeof(KilnQueriesApi) == 248 && offsetof(KilnQueriesApi, shroud_patches) == 240 &&
                  offsetof(KilnQueriesApi, entities_with_by) == 232,
              "entities_with_by appends to the 232-byte kiln.queries prefix");
static_assert(offsetof(KilnQueriesApi, colliders_by) == 224 &&
                  offsetof(KilnQueriesApi, ray_usage) == 216 && sizeof(KilnQueryRayUse) == 32 &&
                  sizeof(KilnQueryRayUsage) == 64,
              "colliders_by appends to the 224-byte kiln.queries prefix");
static_assert(offsetof(KilnQueriesApi, coverage) == 192 &&
                  offsetof(KilnQueriesApi, water_lakes) == 200 && offsetof(KilnQueriesApi, water_lake_set) == 208 &&
                  sizeof(KilnQueryCoverage) == 32 && sizeof(KilnQueryWaterLake) == 88 &&
                  sizeof(KilnQueryWaterLakesResult) == 40 && sizeof(KilnQueryWaterLakeSetRequest) == 24 &&
                  sizeof(KilnQueryWaterLakeSetResult) == 120,
              "water lakes append to the 200-byte kiln.queries prefix");
static_assert(offsetof(KilnQueriesApi, water) == 72 && offsetof(KilnQueriesApi, water_add) == 80 &&
                  offsetof(KilnQueriesApi, water_clear_box) == 96 && offsetof(KilnQueriesApi, path_submit_ex) == 104 &&
                  offsetof(KilnQueriesApi, path_poll_ex) == 112 && offsetof(KilnQueriesApi, door_bind) == 120 &&
                  offsetof(KilnQueriesApi, door_state) == 128 && offsetof(KilnQueriesApi, door_set) == 136 &&
                  offsetof(KilnQueriesApi, door_lock) == 144 && offsetof(KilnQueriesApi, door_release_owner) == 152 &&
                  offsetof(KilnQueriesApi, playable_bounds) == 160 && offsetof(KilnQueriesApi, shroud_sample) == 168 &&
                  offsetof(KilnQueriesApi, placement_origins_by) == 176 && offsetof(KilnQueriesApi, placement_volume_by) == 184,
              "kiln.queries v1 was 192 bytes (placement_origins_by, placement_volume_by appended in dev.33; previous prefix 176 bytes; "
              "playable_bounds, shroud_sample appended for kiln#142 G2; previous prefix 160 bytes; "
              "extended paths and doors appended in 0.2.47; previous prefix 104 bytes; "
              "ray_voxels_by, entities_by appended in 0.2.0-dev.32; water in 0.2.0-dev.32.14; "
              "water_add, water_remove, water_clear_box in 0.2.0-dev.32.17)");

// ---- start -------------------------------------------------------------------------------------------------------------

void read_config() {
    char dir[1024];
    size_t n = 0;
    std::string text, warning;
    bool have = false;
    if (g_api->path(KILN_PATH_CONFIG, dir, sizeof dir, &n) == KILN_OK && n < sizeof dir) {
        try {
            const std::u8string u8(dir, dir + n);
            std::ifstream f(std::filesystem::path(u8) / "kiln.queries.json", std::ios::binary);
            if (f) {
                text.assign(std::istreambuf_iterator<char>(f), std::istreambuf_iterator<char>());
                have = true;
            }
        } catch (const std::exception&) {
        }
    }
    kq::Limits limits{};
    if (have) limits = kq::parse_limits(text, &warning);
    if (!warning.empty()) logf(KILN_LOG_WARN, "queries: %s", warning.c_str());
    g_budget.set_limits(limits);
    logf(KILN_LOG_INFO, "queries: ray budget %u rays and %u microseconds per server step (%s)", limits.max_rays, limits.max_microseconds,
         have ? "kiln.queries.json" : "defaults; no kiln.queries.json");
}

void KILN_CALL on_ready(void*) {
    if (!gf::bound()) gf::bind_from(g_api);
    g_world = static_cast<const KilnWorldApi*>(g_api->service(KQ_STR(KILN_WORLD_SERVICE), KILN_WORLD_VERSION));
    g_caps = static_cast<const KilnCapsApi*>(g_api->service(KQ_STR(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    {
        const auto* t = static_cast<const KilnWorldLifetimeInternalApi*>(
            g_api->service(KQ_STR(KILN_WORLD_LIFETIME_INTERNAL_SERVICE), KILN_WORLD_LIFETIME_INTERNAL_VERSION));
        g_lifetime = t && t->header.version == KILN_WORLD_LIFETIME_INTERNAL_VERSION &&
                             t->header.size >= sizeof(KilnWorldLifetimeInternalApi) && t->ready && t->current
                         ? t
                         : nullptr;
    }
    const bool exclusions = g_lifetime && g_lifetime->ready(nullptr, 0) == KILN_OK;
    if (g_caps && g_caps->report)
        g_caps->report(g_owner, KQ_STR(kPlacementExclusions), exclusions ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                       exclusions ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_POLICY,
                       exclusions ? KQ_STR("exclusions by entity incarnation (kiln.world's lifetime ledger)")
                                  : KQ_STR(kEntityLifetimeUnverified));
    // sigdb can resolve every symbol while the mandatory live byte/layout check fails. The table still serves origins,
    // but every capability reader must see that its ray is unusable, including callers that never try a ray themselves.
    if (!g_ray_on.load(std::memory_order_acquire) && !g_ray_start_failure.empty() && g_api->feature(KQ_STR(kRayFeature)))
        report_ray_off(KILN_CAP_REASON_FAULTED, KilnStr{g_ray_start_failure.data(), g_ray_start_failure.size()});
    if (g_world && g_world->component_hash) g_transform_hash = g_world->component_hash(KQ_STR("CurrentTransform"));
    if (!g_world || !g_transform_hash) logf(KILN_LOG_WARN, "queries: kiln.world is not here: entities() is unavailable");
    // Origins have no sigdb feature of their own: honor any capability policy on their row directly.
    if (kiln_caps_held(g_caps, KQ_STR("queries.overlap_origins"))) {
        g_transform_hash = 0;
        logf(KILN_LOG_INFO, "queries: entities() is disabled by capability policy (queries.overlap_origins)");
    }
    kq::path_ready();
    kq::water_ready();
    kq::ground_ready();
    kq::doors_ready();
    kq::cells_ready();
}

}  // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    kiln::retire::attach(api, owner, [](KilnOwner retired, void*) {
        kq::t_path_retire(retired);
        kq::t_door_release_owner(retired);
    });
    gf::bind_from(api);
    info->id = KQ_STR(KILN_QUERIES_SERVICE);
    info->version = KilnStr{"1", 1};
    info->on_ready = &on_ready;
    info->on_unload = [](void*) { kq::doors_shutdown(); };
    LARGE_INTEGER f;
    QueryPerformanceFrequency(&f);
    g_qpc_ns = 1e9 / static_cast<double>(f.QuadPart);
    // Both questions need to know which server world is live and when it goes: without the lifecycle there is no service.
    KilnHandle h = 0;
    if (!api->feature || !api->feature(KQ_STR("world.lifecycle")) || !api->subscribe_world || !api->session ||
        api->subscribe_world(owner, &on_world, nullptr, &h) != KILN_OK) {
        logf(KILN_LOG_WARN, "queries: world lifecycle is unavailable on this build: kiln.queries is unavailable");
        return KILN_ERR_UNAVAILABLE;
    }
    read_config();
    const char* why = nullptr;
    if (resolve_ray(&why)) {
        g_ray_start_failure.clear();
        g_ray_on.store(true, std::memory_order_release);
        kq::g_grid_ok.store(true, std::memory_order_release);
        logf(KILN_LOG_INFO, "queries: voxel ray resolved (realms +0x%llx, count +0x%llx, stride 0x%llx; ray grid origin +0x%llx, shift +0x%llx, counts +0x%llx/+0x%llx)",
             static_cast<unsigned long long>(g_layout.realms), static_cast<unsigned long long>(g_layout.realm_count), static_cast<unsigned long long>(g_layout.realm_stride),
             static_cast<unsigned long long>(g_layout.origin), static_cast<unsigned long long>(g_layout.shift), static_cast<unsigned long long>(g_layout.count_h),
             static_cast<unsigned long long>(g_layout.count_v));
    } else {
        g_ray_start_failure = why;
        logf(KILN_LOG_WARN, "queries: %s: ray_voxels is unavailable; entities() still works", why);
    }
    kq::resolve_collider_volume();
    kq::path_resolve();
    kq::water_resolve();
    kq::ground_resolve();
    const KilnResult registered = api->register_service(owner, KQ_STR(KILN_QUERIES_SERVICE), &kTable);
    if (registered == KILN_OK) kq::cells_start();
    return registered;
}
