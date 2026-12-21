// SPDX-License-Identifier: MIT
// gate: binder worldState (marker anchors: Kiln's watch table over entities of both worlds; follow reads of transforms at Post, observers that write nothing)
// kiln.markers S3, following an entity (chapter 04 §2.6, §4.2, §5): the glue of the anchors. It resolves the explicit-world
// reader and the structural primitives, checks the reflected transform layouts through kiln.types, installs the
// observers (one raw link each on the game's immediate create and destroy, both worlds; the read-only network-create mid
// handler on a client), answers capture_anchor/release_anchor, does the follow reads at each world's completed Post and
// keeps the rows markers.anchors.server/.client. The watch table itself is anchors.h (pure, host-tested).
//
// The observers forward every argument and the return unchanged, read no game memory, allocate nothing, call no mod
// code and hold no lock across the continuation: they only end watched incarnations (Watches::structural). A guard that
// fails turns that side's anchors off and ends its watches; fixed markers keep working.
#include <windows.h>

#include <atomic>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <string>

#include "game_functions/net.g.h"
#include "game_functions/spawn.g.h"
#include "game_functions/world.g.h"
#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_markers.h"
#include "services/kiln_markers_lab.h"
#include "services/kiln_spawn.h"
#include "services/kiln_types.h"

#include "anchors.h"
#include "glue.h"
#include "world_read.h"

namespace kmk {

namespace {

namespace gf = kiln::gate::functions;

constexpr char kRowServer[] = "markers.anchors.server";
constexpr char kRowClient[] = "markers.anchors.client";
const char* row_of(uint32_t kind) { return kind == KILN_WORLD_CLIENT ? kRowClient : kRowServer; }
const char* world_name(uint32_t kind) { return kind == KILN_WORLD_CLIENT ? "client" : "server"; }

// Never destroyed: an observer may still run while the process exits (the game's own teardown), after this DLL's static
// destructors would have run. Allocated once at load.
Watches& g_w = *new Watches;

// Subscriptions live on the heap so static destructors never race process teardown.
struct AnchorSubs {
    gf::Subscription create_after;
    gf::Subscription create_before;
    gf::Subscription destroy_before;
    gf::Subscription net_create;
};
AnchorSubs& subs() {
    static auto* s = new AnchorSubs;
    return *s;
}
std::mutex g_subs_mu;
uint32_t g_capture_inflight = 0;
uint32_t g_client_capture_inflight = 0;
std::atomic<bool> g_common_armed{false};
std::atomic<bool> g_net_armed{false};
DisarmGate g_gate_common, g_gate_net;  // g_subs_mu
// Kiln switched an observer subscription off after a fault (kiln_gate_functions.h, "Faults": for good). It is never
// subscribed again; the next Post lowers the worlds it served (on_disabled runs on the faulting thread, so it only notes).
std::atomic<bool> g_obs_sub_faulted{false}, g_net_sub_faulted{false}, g_sub_fault_told{false}, g_net_sub_fault_told{false};
void on_common_sub_disabled(KilnHandle) { g_obs_sub_faulted.store(true); }
void on_net_sub_disabled(KilnHandle) { g_net_sub_faulted.store(true); }

bool sync_anchor_subs_locked(uint32_t* failed_kind = nullptr, const char** failed_why = nullptr, bool drop_now = false);
bool sync_anchor_subs(uint32_t* failed_kind = nullptr, const char** failed_why = nullptr);
void maybe_disarm_anchor_subs();
void drop_anchor_subs_now();

struct Resolved {
    bool has_get_component = false;
    bool has_create = false;
    bool has_destroy = false;
    bool has_net_create = false;
    int64_t storage = -1, net_entity = -1, net_parent = -1;
} R;

bool g_feature[KILN_WORLD_KINDS] = {};             // sigdb resolved what that side needs
std::atomic<bool> g_on[KILN_WORLD_KINDS] = {};     // captures and follow reads on that world now
const KilnTypesApi* g_types = nullptr;
std::atomic<bool> g_net_faulted{false}, g_net_fault_told{false};
bool g_lab = false;  // kiln.markers.lab is published (a dedicated lab server); set before any observer is installed

// Observer counters (the lab table and the world-stop line) and, on a lab server only, the threads they ran on.
struct Observed {
    std::atomic<uint64_t> creates{0}, destroys{0}, nets{0}, captures{0};
    std::atomic<uint32_t> threads[16] = {};
    std::atomic<uint32_t> world_thread[KILN_WORLD_KINDS] = {};
    std::atomic<bool> worker_told{false};
} g_obs;

void note(std::atomic<uint64_t>& counter) {
    counter.fetch_add(1, std::memory_order_relaxed);
    if (!g_lab) return;
    const uint32_t tid = GetCurrentThreadId();
    for (auto& t : g_obs.threads) {
        uint32_t v = t.load(std::memory_order_relaxed);
        if (v == tid) return;
        if (v == 0 && (t.compare_exchange_strong(v, tid) || v == tid)) return;
    }
}

// ---- the observers (any thread) -----------------------------------------------------------------------------------------

// u32 CreateEntity(storage, requestedId, const SpawnRequest*, const void* mask): 0 refused, else the created id.
void on_create_before(gf::spawn::createEntity::BeforeEvent& ev) {
    note(g_obs.creates);
    if (ev.entityId) g_w.structural(ev.storage, ev.entityId);  // an explicit id: before the game reuses it
}

void on_create_after(gf::spawn::createEntity::AfterEvent& ev) {
    if (!ev.cancelled())
        if (const uint32_t id = ev.result()) g_w.structural(ev.storage, id);
}

// u8 DestroyEntity(storage, id, mode, skipReplication): before it runs (a failed attempt ends the watch too).
void on_destroy_before(gf::spawn::destroyEntity::BeforeEvent& ev) {
    note(g_obs.destroys);
    g_w.structural(reinterpret_cast<uintptr_t>(ev.storage), ev.entity);
}

// A guarded stack read: inside this thread's stack and under an exception guard (no object with a destructor here).
bool stack_u32(uintptr_t at, uint32_t* out) {
    const NT_TIB* tib = reinterpret_cast<const NT_TIB*>(NtCurrentTeb());
    const uintptr_t lo = reinterpret_cast<uintptr_t>(tib->StackLimit), hi = reinterpret_cast<uintptr_t>(tib->StackBase);
    if (at < lo || hi < sizeof(uint32_t) || at > hi - sizeof(uint32_t)) return false;
    __try {
        *out = *reinterpret_cast<const volatile uint32_t*>(at);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// The client's network create path (net/CreateTemplateCall), read-only, ahead of kiln.net's guard (priority 100 over its
// 0), on every create attempt: the entity id the message creates (and its parent) from the frame. Registers and rip are
// never changed. A failed read turns client anchors off and ends every client watch (told at the next client Post).
void on_net_create(const gf::net::createEntityReader::tap_templateCall::Event& ev) {
    note(g_obs.nets);
    const uintptr_t rbp = reinterpret_cast<uintptr_t>(ev.frameBase);
    uint32_t entity = 0, parent = 0;
    if (!stack_u32(rbp + static_cast<uintptr_t>(R.net_entity), &entity) ||
        !stack_u32(rbp + static_cast<uintptr_t>(R.net_parent), &parent)) {
        g_on[KILN_WORLD_CLIENT].store(false);
        if (g.sw) g.sw->anchors_client.store(false);
        g_net_faulted.store(true);
        g_w.end_all(KILN_WORLD_CLIENT);
        return;
    }
    (void)parent;  // read as the contract fixes it; the id alone decides
    g_w.client_create(entity);
}

// ---- helpers ------------------------------------------------------------------------------------------------------------

bool in_program_callback() {
    return g_types && g_types->header.size >= offsetof(KilnTypesApi, in_system_callback) + sizeof(g_types->in_system_callback) &&
           g_types->in_system_callback && g_types->in_system_callback() != 0;
}

bool on_world_thread(uint32_t kind) { return g.api && g.api->on_world_thread(kind) && !in_program_callback(); }

// A guard failed at run time: that side's captures stop and its watches end; fixed markers are untouched.
void lower(uint32_t kind, const char* why) {
    if (!g_on[kind].exchange(false)) return;
    if (kind == KILN_WORLD_CLIENT && g.sw) g.sw->anchors_client.store(false);
    g_w.end_all(kind);
    drop_anchor_subs_now();
    report(row_of(kind), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
    logf(KILN_LOG_WARN, "markers: %s is off: %s; followed markers there show AnchorEnded, fixed markers keep working", row_of(kind), why);
}

// What wants the observers now (g_subs_mu): a capture in flight or a live watch on a world whose anchors are on.
void anchor_wants_locked(bool* common, bool* net) {
    const bool server_on = g_on[KILN_WORLD_SERVER].load(std::memory_order_acquire);
    const bool client_on = g_on[KILN_WORLD_CLIENT].load(std::memory_order_acquire);
    *common = (server_on || client_on) && (g_lab || g_capture_inflight > 0 || g_w.live_count() > 0);
    *net = client_on && (g_lab || g_client_capture_inflight > 0 || g_w.live_count(KILN_WORLD_CLIENT) > 0);
}

// Arms what is wanted at once; drops what is not only once its gate expired (or at once with drop_now: a world's stop, a
// world lowered).
bool sync_anchor_subs_locked(uint32_t* failed_kind, const char** failed_why, bool drop_now) {
    AnchorSubs& s = subs();
    bool want_common = false, want_net = false;
    anchor_wants_locked(&want_common, &want_net);
    if (want_common) g_gate_common.wanted();
    if (want_net) g_gate_net.wanted();
    const bool keep_common = want_common || (!drop_now && !g_gate_common.expired());
    const bool keep_net = want_net || (!drop_now && !g_gate_net.expired());

    if (want_common && g_obs_sub_faulted.load()) {
        if (failed_kind) *failed_kind = KILN_WORLD_KINDS;  // both worlds
        if (failed_why) *failed_why = "the create/destroy observers faulted and Kiln switched them off";
        return false;
    }
    if (want_common && !s.create_after) {
        // Subscribe after before before on paired hooks.
        auto s_ca = gf::spawn::createEntity::after(g.owner, &on_create_after, 0, 0, "spawn/CreateEntity", &on_common_sub_disabled);
        auto s_cb = s_ca.ok() ? gf::spawn::createEntity::before(g.owner, &on_create_before, 0, 0, "spawn/CreateEntity", &on_common_sub_disabled)
                              : gf::Subscription{};
        auto s_db = s_cb.ok() ? gf::spawn::destroyEntity::before(g.owner, &on_destroy_before, 0, 0, "spawn/DestroyEntity", &on_common_sub_disabled)
                              : gf::Subscription{};
        if (!s_ca.ok() || !s_cb.ok() || !s_db.ok()) {
            s_db.reset();
            s_cb.reset();
            s_ca.reset();
            if (failed_kind) *failed_kind = KILN_WORLD_KINDS;  // both worlds
            if (failed_why) *failed_why = "the create/destroy observers could not be installed (refused)";
            return false;
        }
        s.create_after = std::move(s_ca);
        s.create_before = std::move(s_cb);
        s.destroy_before = std::move(s_db);
        g_common_armed.store(true, std::memory_order_release);
    } else if (!keep_common && (s.create_after || s.create_before || s.destroy_before)) {
        // Unsubscribe before before after on paired hooks.
        s.destroy_before.reset();
        s.create_before.reset();
        s.create_after.reset();
        g_common_armed.store(false, std::memory_order_release);
    }

    if (want_net && g_net_sub_faulted.load()) {
        if (failed_kind) *failed_kind = KILN_WORLD_CLIENT;
        if (failed_why) *failed_why = "the network create observer faulted and Kiln switched it off";
        return false;
    }
    if (want_net && !s.net_create) {
        auto s_net = gf::net::createEntityReader::tap_templateCall::observe(g.owner, &on_net_create, 100, 0, "net/CreateTemplateCall",
                                                                           &on_net_sub_disabled);
        if (!s_net.ok()) {
            if (failed_kind) *failed_kind = KILN_WORLD_CLIENT;
            if (failed_why) *failed_why = "the network create observer could not be installed (refused)";
            return false;
        }
        s.net_create = std::move(s_net);
        g_net_armed.store(true, std::memory_order_release);
    } else if (!keep_net && s.net_create) {
        s.net_create.reset();
        g_net_armed.store(false, std::memory_order_release);
    }
    return true;
}

bool sync_anchor_subs(uint32_t* failed_kind, const char** failed_why) {
    std::lock_guard lock(g_subs_mu);
    return sync_anchor_subs_locked(failed_kind, failed_why);
}

void maybe_disarm_anchor_subs() {
    if (g_lab) return;
    const bool drop_common = g_common_armed.load(std::memory_order_acquire) && g_w.live_count() == 0;
    const bool drop_net = g_net_armed.load(std::memory_order_acquire) && g_w.live_count(KILN_WORLD_CLIENT) == 0;
    if (drop_common || drop_net) (void)sync_anchor_subs();  // they go once their gate expired (step_anchor_gate)
}

void drop_anchor_subs_now() {
    if (g_lab || (!g_common_armed.load(std::memory_order_acquire) && !g_net_armed.load(std::memory_order_acquire))) return;
    std::lock_guard lock(g_subs_mu);
    (void)sync_anchor_subs_locked(nullptr, nullptr, /*drop_now=*/true);
}

// Each world's Post: counts the steps in a row in which nothing wanted the armed observers, and drops them after enough.
void step_anchor_gate() {
    if (g_lab || (!g_common_armed.load(std::memory_order_acquire) && !g_net_armed.load(std::memory_order_acquire))) return;
    std::lock_guard lock(g_subs_mu);
    bool want_common = false, want_net = false;
    anchor_wants_locked(&want_common, &want_net);
    const bool drop_common = g_gate_common.step(want_common) && g_common_armed.load(std::memory_order_acquire);
    const bool drop_net = g_gate_net.step(want_net) && g_net_armed.load(std::memory_order_acquire);
    if (drop_common || drop_net) (void)sync_anchor_subs_locked();
}

bool control_file(const char* leaf) {
    char dir[1024];
    size_t len = 0;
    if (g.api->path(KILN_PATH_CONTROL, dir, sizeof dir - 1, &len) != KILN_OK || len + std::strlen(leaf) + 2 > sizeof dir) return false;
    std::string path(dir, len);
    path += '\\';
    path += leaf;
    wchar_t wide[1100];
    const int n = MultiByteToWideChar(CP_UTF8, 0, path.c_str(), -1, wide, 1100);
    return n > 0 && GetFileAttributesW(wide) != INVALID_FILE_ATTRIBUTES;
}

bool copy_component_bytes(void* dst, const void* src, uint32_t size) {
    __try {
        std::memcpy(dst, src, size);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

TransformRead read_transform_gf(uintptr_t world, uint32_t world_kind, uint32_t entity) {
    TransformRead r;
    if (!R.has_get_component || !world || !entity) return r;
    const TransformSource& src = transform_source(world_kind);
    ComponentSlice s{nullptr, 0};
    const auto res = gf::world::getComponent::call(g.owner, &s, reinterpret_cast<void*>(world), src.hash, entity);
    if (!res.ok()) {
        if (res.status == KILN_GF_ERR_FAULTED) r.kind = ReadKind::Fault;
        return r;
    }
    if (!s.data) return r;
    if (s.size != src.size) {
        r.kind = ReadKind::WrongSize;
        return r;
    }
    uint8_t buf[176];
    if (!copy_component_bytes(buf, s.data, src.size)) {
        r.kind = ReadKind::Fault;
        return r;
    }
    return decode_transform(buf, s.size, src);
}

struct ReadNote {
    ReadKind kind = ReadKind::Absent;
};

TransformRead capture_read(uint32_t kind, uint32_t entity, void* ctx) {
    const TransformRead r = read_transform_gf(g.api->world(kind), kind, entity);
    static_cast<ReadNote*>(ctx)->kind = r.kind;
    return r;
}

// Store callbacks (Store::set_follow): the local store's records follow client-world entities.
uint32_t store_acquire(KilnOwner owner, uint32_t kind, KilnMarkerAnchor lease, uint64_t* serial, char* why, size_t cap, void*) {
    return g_w.retain(owner, kind, lease, serial, why, cap);
}
void store_release(uint64_t serial, void*) {
    g_w.drop(serial);
    maybe_disarm_anchor_subs();
}

uint32_t count_threads(uint32_t* other) {
    uint32_t n = 0, o = 0;
    for (const auto& t : g_obs.threads) {
        const uint32_t tid = t.load(std::memory_order_relaxed);
        if (!tid) continue;
        ++n;
        bool world = false;
        for (const auto& w : g_obs.world_thread) world = world || w.load(std::memory_order_relaxed) == tid;
        if (!world) ++o;
    }
    if (other) *other = o;
    return n;
}

// ---- kiln.markers.lab (lab servers only) --------------------------------------------------------------------------------

KilnResult KILN_CALL lab_follow_now(KilnOwner owner, KilnMarkerAnchor anchor, KilnMarkersLabFollow* out) {
    if (!out || out->size < sizeof(KilnMarkersLabFollow)) return KILN_ERR_INVALID_ARGUMENT;
    Watches::ToRead t;
    uint32_t kind = 0;
    uint64_t epoch = 0;
    if (!g_w.lease(owner, anchor, &t, &kind, &epoch)) return KILN_ERR_NOT_FOUND;
    if (!on_world_thread(kind)) return KILN_ERR_WRONG_THREAD;
    if (g_on[kind].load() && t.serial) g_w.read_done(t, read_transform_gf(g.api->world(kind), kind, t.entity));
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->reason = KILN_MARKER_ANCHOR_ENDED;
    if (!g_w.follow(t.serial, &out->position, &out->reason)) out->reason = KILN_MARKER_ANCHOR_ENDED;
    out->incarnation = t.serial;
    out->world_epoch = epoch;
    out->world_kind = kind;
    out->entity = t.entity;
    return KILN_OK;
}

KilnResult KILN_CALL lab_stats(KilnMarkersLabStats* out) {
    if (!out || out->size < sizeof(KilnMarkersLabStats)) return KILN_ERR_INVALID_ARGUMENT;
    const Watches::Counts c = g_w.counts();
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->threads = count_threads(&out->other_threads);
    out->watched = c.live;
    out->leases = c.leases;
    out->references = c.references;
    out->creates = g_obs.creates.load();
    out->destroys = g_obs.destroys.load();
    out->network_creates = g_obs.nets.load();
    out->ended = c.ended;
    out->serials = c.serials;
    return KILN_OK;
}

// The engine's SpawnRequest and transform as the research probe built them (chapter 04 §2.6 lab: a template and a
// CurrentTransform, nothing else).
struct LabTransform {
    int64_t position[3];
    float orientation[4];
    float scale[3];
    uint32_t pad;
};
struct LabRequest {
    uint32_t parent;
    uint8_t guid[16];
    uint32_t pad;
    const KilnSpawnComponent* components;
    uint64_t count;
    uint16_t pad2, player_mask;
    uint8_t kind, pad3[3];
};
static_assert(sizeof(LabTransform) == 56 && sizeof(LabRequest) == 0x30 && offsetof(LabRequest, components) == 0x18, "lab request layout");

KilnResult KILN_CALL lab_create_raw(uint32_t requested, const uint8_t guid[16], KilnVec3 p, KilnEntity* out) {
    if (!guid || !out || !position_ok(p)) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    if (!R.has_create || R.storage <= 0) return KILN_ERR_UNAVAILABLE;
    if (!on_world_thread(KILN_WORLD_SERVER)) return KILN_ERR_WRONG_THREAD;
    const uintptr_t world = g.api->world(KILN_WORLD_SERVER);
    if (!world) return KILN_ERR_UNAVAILABLE;
    LabTransform t{};
    t.position[0] = static_cast<int64_t>(p.x * 4294967296.0);
    t.position[1] = static_cast<int64_t>(p.y * 4294967296.0);
    t.position[2] = static_cast<int64_t>(p.z * 4294967296.0);
    t.orientation[3] = 1;
    t.scale[0] = t.scale[1] = t.scale[2] = 1;
    const KilnSpawnComponent comp{kServerTransform.hash, 0, &t, sizeof t};
    LabRequest req{};
    std::memcpy(req.guid, guid, 16);
    req.components = &comp;
    req.count = 1;
    const auto res = gf::spawn::createEntity::call(g.owner, world + static_cast<uintptr_t>(R.storage), requested, &req, nullptr);
    if (!res.ok()) return KILN_ERR_INTERNAL;
    if (!res.value) return KILN_ERR_NOT_FOUND;
    *out = res.value;
    return KILN_OK;
}

const KilnMarkersLabApi kLabTable = {{sizeof(KilnMarkersLabApi), KILN_MARKERS_LAB_VERSION}, &lab_follow_now, &lab_stats, &lab_create_raw};

}  // namespace

// ---- glue.h ---------------------------------------------------------------------------------------------------------------

void anchors_start() {
    const KilnApi* api = g.api;
    auto cst = [api](const char* n, int64_t* out) { return api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; };
    auto feat = [api](const char* n) { return api->feature && api->feature(KilnStr{n, std::strlen(n)}); };
    R.has_get_component = gf::world::getComponent::is_resolved();
    R.has_create = gf::spawn::createEntity::is_resolved();
    R.has_destroy = gf::spawn::destroyEntity::is_resolved();
    R.has_net_create = gf::net::createEntityReader::tap_templateCall::is_resolved();
    const bool common = R.has_get_component && R.has_create && R.has_destroy && cst("world.storage", &R.storage) && R.storage > 0;
    g_feature[KILN_WORLD_SERVER] = common && feat(kRowServer);
    g_feature[KILN_WORLD_CLIENT] = g.side == KILN_SIDE_CLIENT && common && feat(kRowClient) && R.has_net_create &&
                                   cst("net/create.entity", &R.net_entity) && cst("net/create.parent", &R.net_parent) && R.net_entity > 0 &&
                                   R.net_parent > 0;
    // a lab server's own table (kiln_markers_lab.h): only with kiln/control/markers.lab there at start
    if (g.side == KILN_SIDE_SERVER && control_file("markers.lab")) {
        g_lab = api->register_service(g.owner, KilnStr{KILN_MARKERS_LAB_SERVICE, sizeof(KILN_MARKERS_LAB_SERVICE) - 1}, &kLabTable) == KILN_OK;
        if (g_lab) logf(KILN_LOG_WARN, "markers: kiln.markers.lab is published (kiln/control/markers.lab): a lab only, never a player's server");
    }
}

void anchors_ready() {
    g_types = static_cast<const KilnTypesApi*>(g.api->service(KilnStr{KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1}, KILN_TYPES_VERSION));
    bool ok[KILN_WORLD_KINDS] = {};
    uint32_t reason[KILN_WORLD_KINDS] = {KILN_CAP_REASON_SYMBOL_MISSING, KILN_CAP_REASON_SYMBOL_MISSING, KILN_CAP_REASON_SYMBOL_MISSING};
    std::string why[KILN_WORLD_KINDS];
    // the server world: a dedicated server's, or the world a client hosts
    if (!g_feature[KILN_WORLD_SERVER])
        why[KILN_WORLD_SERVER] = "needs the sigdb feature markers.anchors.server (the explicit-world reader, the create and destroy functions, "
                                 "world.storage)";
    else if (!g.lifecycle)
        why[KILN_WORLD_SERVER] = "needs world.lifecycle (an anchor ends with its world)";
    else if (!g.server_post)
        reason[KILN_WORLD_SERVER] = KILN_CAP_REASON_FAULTED, why[KILN_WORLD_SERVER] = "the server world's step could not be subscribed";
    else if (!g_types)
        reason[KILN_WORLD_SERVER] = KILN_CAP_REASON_SERVICE_MISSING, why[KILN_WORLD_SERVER] = "needs kiln.types (the game's reflection) for the layout check";
    else if (std::string w; !layout_check(g_types, KILN_WORLD_SERVER, &w))
        why[KILN_WORLD_SERVER] = "the game's transform layout is not the checked one: " + w;
    else
        ok[KILN_WORLD_SERVER] = true;
    // the client's own world
    if (g.side != KILN_SIDE_CLIENT)
        reason[KILN_WORLD_CLIENT] = KILN_CAP_REASON_WRONG_SIDE, why[KILN_WORLD_CLIENT] = "the client's world exists in a game client only";
    else if (!g_feature[KILN_WORLD_CLIENT])
        why[KILN_WORLD_CLIENT] = "needs the sigdb feature markers.anchors.client (the explicit-world reader, the create and destroy functions, the "
                                 "network create site and its fields)";
    else if (!g.sw || !g.sw->local.load())
        why[KILN_WORLD_CLIENT] = "needs markers.local (world.lifecycle and the client world's step)";
    else if (!g_types)
        reason[KILN_WORLD_CLIENT] = KILN_CAP_REASON_SERVICE_MISSING, why[KILN_WORLD_CLIENT] = "needs kiln.types (the game's reflection) for the layout check";
    else if (std::string w; !layout_check(g_types, KILN_WORLD_CLIENT, &w))
        why[KILN_WORLD_CLIENT] = "the game's render transform layout is not the checked one: " + w;
    else
        ok[KILN_WORLD_CLIENT] = true;
    g_on[KILN_WORLD_SERVER].store(ok[KILN_WORLD_SERVER]);
    g_on[KILN_WORLD_CLIENT].store(ok[KILN_WORLD_CLIENT]);
    // Observers are lazily armed on the first active anchor watch (0 -> 1) and disarmed when live watches drop to 0.
    // On a dedicated lab server (g_lab), arm them up front so lab_stats observes creates/destroys immediately.
    if (g_lab && (ok[KILN_WORLD_SERVER] || ok[KILN_WORLD_CLIENT])) {
        uint32_t failed_kind = KILN_WORLD_KINDS;
        const char* failed_why = nullptr;
        if (!sync_anchor_subs(&failed_kind, &failed_why)) {
            const std::string e = failed_why ? failed_why : "the observers could not be installed (refused)";
            if (failed_kind == KILN_WORLD_CLIENT) {
                ok[KILN_WORLD_CLIENT] = false;
                reason[KILN_WORLD_CLIENT] = KILN_CAP_REASON_FAULTED;
                why[KILN_WORLD_CLIENT] = e;
            } else {
                for (uint32_t k : {static_cast<uint32_t>(KILN_WORLD_SERVER), static_cast<uint32_t>(KILN_WORLD_CLIENT)})
                    if (ok[k]) ok[k] = false, reason[k] = KILN_CAP_REASON_FAULTED, why[k] = e;
            }
            g_on[KILN_WORLD_SERVER].store(ok[KILN_WORLD_SERVER]);
            g_on[KILN_WORLD_CLIENT].store(ok[KILN_WORLD_CLIENT]);
            std::lock_guard lock(g_subs_mu);
            (void)sync_anchor_subs_locked(nullptr, nullptr, /*drop_now=*/true);  // what a lowered world no longer needs
        }
    }
    if (g.sw) g.sw->anchors_client.store(ok[KILN_WORLD_CLIENT]);
    if (g.store) g.store->set_follow(&store_acquire, &store_release, nullptr);
    for (uint32_t k : {static_cast<uint32_t>(KILN_WORLD_SERVER), static_cast<uint32_t>(KILN_WORLD_CLIENT)}) {
        if (ok[k])
            report(row_of(k), KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
        else
            report(row_of(k), KILN_CAP_UNAVAILABLE, reason[k], why[k].c_str());
    }
    logf(KILN_LOG_INFO, "markers: anchors on the server world %s; on the client world %s",
         ok[KILN_WORLD_SERVER] ? "on (CurrentTransform checked, create/destroy observed)" : ("off: " + why[KILN_WORLD_SERVER]).c_str(),
         ok[KILN_WORLD_CLIENT] ? "on (RenderTransform checked, create/destroy and network create observed)" : ("off: " + why[KILN_WORLD_CLIENT]).c_str());
}

void anchors_world(const KilnWorldEvent& e) {
    if (e.kind != KILN_WORLD_SERVER && e.kind != KILN_WORLD_CLIENT) return;
    if (e.event == KILN_WORLD_STARTED) {
        uint64_t epoch = 0;
        if (g.store) g.store->world_epoch(e.kind, &epoch);
        g_w.world_started(e.kind, R.storage > 0 && e.world ? e.world + static_cast<uintptr_t>(R.storage) : 0, epoch);
    } else if (e.event == KILN_WORLD_STOPPING) {
        const Watches::Counts c = g_w.counts();
        if (g_on[e.kind].load() || c.leases) {
            uint32_t other = 0;
            const uint32_t threads = g_lab ? count_threads(&other) : 0;
            char extra[96] = "";
            if (g_lab) std::snprintf(extra, sizeof extra, "; observers on %u thread(s), %u of them not a world's own", threads, other);
            logf(KILN_LOG_INFO,
                 "markers: anchors at the %s world's stop: %llu captures, %u leases, %u watched; observers saw %llu creates, %llu destroys, %llu "
                 "network creates while armed (they are armed only while anchors are watched, or on a lab); %llu incarnations ended%s",
                 world_name(e.kind), static_cast<unsigned long long>(g_obs.captures.load()), c.leases, c.live,
                 static_cast<unsigned long long>(g_obs.creates.load()), static_cast<unsigned long long>(g_obs.destroys.load()),
                 static_cast<unsigned long long>(g_obs.nets.load()), static_cast<unsigned long long>(c.ended), extra);
        }
        g_w.world_stopping(e.kind);  // before its storage can be reused; the records' references go with the store's clear
        drop_anchor_subs_now();
    }
}

void anchors_post(uint32_t kind) {
    if (kind != KILN_WORLD_SERVER && kind != KILN_WORLD_CLIENT) return;
    g_obs.world_thread[kind].store(GetCurrentThreadId(), std::memory_order_relaxed);
    if (kind == KILN_WORLD_CLIENT && g_net_faulted.load() && !g_net_fault_told.exchange(true)) {
        const char* why = "the network create observer could not read the created entity from the game's frame";
        report(kRowClient, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
        logf(KILN_LOG_WARN, "markers: markers.anchors.client is off: %s; followed markers show AnchorEnded, fixed markers keep working", why);
    }
    if (g_obs_sub_faulted.load() && !g_sub_fault_told.exchange(true)) {
        lower(KILN_WORLD_SERVER, "the create/destroy observers faulted and Kiln switched them off");
        lower(KILN_WORLD_CLIENT, "the create/destroy observers faulted and Kiln switched them off");
    }
    if (g_net_sub_faulted.load() && !g_net_sub_fault_told.exchange(true))
        lower(KILN_WORLD_CLIENT, "the network create observer faulted and Kiln switched it off");
    step_anchor_gate();
    if (g_lab && !g_obs.worker_told.load()) {
        uint32_t other = 0;
        count_threads(&other);
        if (other && !g_obs.worker_told.exchange(true))
            logf(KILN_LOG_INFO, "markers: anchors (lab): the create/destroy observers ran on a thread that is not a world's own (the game's workers)");
    }
    if (!g_on[kind].load()) return;
    static Watches::ToRead buf[2][kWatchSlots];  // one per world kind: each kind's Post runs on one thread
    Watches::ToRead* b = buf[kind == KILN_WORLD_CLIENT];
    const uint32_t n = g_w.to_read(kind, b, kWatchSlots);
    if (!n) return;
    const uintptr_t world = g.api->world(kind);
    for (uint32_t i = 0; i < n; ++i) {
        const TransformRead r = read_transform_gf(world, kind, b[i].entity);
        if (r.kind == ReadKind::Fault || r.kind == ReadKind::WrongSize) {
            lower(kind, r.kind == ReadKind::Fault ? "a follow read faulted" : "a transform had another size than the checked layout");
            return;
        }
        g_w.read_done(b[i], r);
    }
}

KilnResult anchors_capture(KilnOwner owner, uint32_t kind, uint64_t expected_epoch, KilnEntity entity, KilnMarkerAnchorResult* out) {
    if (!out || out->size < sizeof(KilnMarkerAnchorResult)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof(KilnMarkerAnchorResult));
    out->size = size;
    out->world_kind = kind;
    out->entity = entity;
    auto bad = [out](const char* why) {
        std::snprintf(out->reason, sizeof out->reason, "%s", why);
        return KILN_ERR_INVALID_ARGUMENT;
    };
    if (!owner) return bad("owner 0 cannot hold a lease");
    if (kind != KILN_WORLD_SERVER && kind != KILN_WORLD_CLIENT) return bad("world_kind must be KILN_WORLD_SERVER (0) or KILN_WORLD_CLIENT (2)");
    if (!entity) return bad("entity 0 is no entity");
    if (!g_on[kind].load()) {
        std::snprintf(out->reason, sizeof out->reason, "%s", row_of(kind));
        return KILN_ERR_UNAVAILABLE;
    }
    if (!on_world_thread(kind)) {
        std::snprintf(out->reason, sizeof out->reason, "capture_anchor runs on the %s world's thread between its steps", world_name(kind));
        return KILN_ERR_WRONG_THREAD;
    }
    uint64_t current = 0;
    if (g.store) g.store->world_epoch(kind, &current);
    // Arm observers before capture_into() so any destroy/create racing the transform read is caught.
    struct CaptureSubGuard {
        uint32_t kind;
        bool active = false;
        ~CaptureSubGuard() {
            if (!active) return;
            std::lock_guard lock(g_subs_mu);
            --g_capture_inflight;
            if (kind == KILN_WORLD_CLIENT) --g_client_capture_inflight;
            (void)sync_anchor_subs_locked();
        }
    } sub_guard{kind, false};
    {
        uint32_t failed_kind = KILN_WORLD_KINDS;
        const char* failed_why = nullptr;
        bool armed = false;
        {
            std::lock_guard lock(g_subs_mu);
            ++g_capture_inflight;
            if (kind == KILN_WORLD_CLIENT) ++g_client_capture_inflight;
            sub_guard.active = true;
            armed = sync_anchor_subs_locked(&failed_kind, &failed_why);
        }
        if (!armed) {
            const char* why = failed_why ? failed_why : "the observers could not be installed (refused)";
            if (failed_kind == KILN_WORLD_CLIENT) {
                lower(KILN_WORLD_CLIENT, why);
            } else {
                lower(KILN_WORLD_SERVER, why);
                lower(KILN_WORLD_CLIENT, why);
            }
            // Only the client's network observer failed: the create/destroy observers are armed (they go first), so a
            // server capture goes on.
            if (failed_kind != KILN_WORLD_CLIENT || kind != KILN_WORLD_SERVER) {
                std::snprintf(out->reason, sizeof out->reason, "%s", row_of(kind));
                return KILN_ERR_UNAVAILABLE;
            }
        }
    }
    ReadNote seen;
    capture_into(g_w, owner, kind, expected_epoch, current, entity, &capture_read, &seen, out);
    if (out->status == KILN_MARKER_ACCEPTED) g_obs.captures.fetch_add(1, std::memory_order_relaxed);
    if (seen.kind == ReadKind::Fault) lower(kind, "an explicit-world read faulted");
    else if (seen.kind == ReadKind::WrongSize) lower(kind, "a transform had another size than the checked layout");
    return KILN_OK;
}

KilnResult anchors_release(KilnOwner owner, KilnMarkerAnchor anchor) {
    if (!owner || !anchor) return KILN_ERR_INVALID_ARGUMENT;
    const KilnResult rc = g_w.release(owner, anchor);
    maybe_disarm_anchor_subs();
    return rc;
}

void anchors_release_owner(KilnOwner owner) {
    if (owner) {
        g_w.release_owner(owner);
        maybe_disarm_anchor_subs();
    }
}

bool anchors_follow(uint64_t serial, KilnVec3* position, uint32_t* reason) { return g_w.follow(serial, position, reason); }

bool anchors_entity(uint64_t serial, uint32_t* entity) { return g_w.entity_of(serial, entity); }

uint32_t anchors_retain(KilnOwner owner, uint32_t world_kind, KilnMarkerAnchor lease, uint64_t* serial, char* why, size_t cap) {
    if (world_kind != KILN_WORLD_SERVER && world_kind != KILN_WORLD_CLIENT) {
        if (serial) *serial = 0;
        if (why && cap) std::snprintf(why, cap, "InvalidAnchor: no world of kind %u", world_kind);
        return KILN_MARKER_INVALID_ANCHOR;
    }
    return g_w.retain(owner, world_kind, lease, serial, why, cap);
}

void anchors_drop(uint64_t serial) {
    g_w.drop(serial);
    maybe_disarm_anchor_subs();
}

}  // namespace kmk
