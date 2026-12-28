// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build's part: the build and terrain actions; its old members are noted per mod)
// gate: raw-function reads non-function .rdata constant build/voxel.base_size via api->symbol
// kiln.build: world edits the game itself saves and replicates (voxels through the engine's block writer and store
// commit, props with the building helper's components). See native/core/abi/services/kiln_build.h for the contract and
// docs/re/build.md for the evidence.
#ifndef KILN_BUILD_WORLD_TEST
#include <cstdarg>
#include <cstdio>

#include "internal.h"
#include "prop_bounds.h"
#include "game_functions/build.g.h"
#include "game_functions/content.g.h"
#include "services/kiln_caps.h"
#include "services/kiln_engine.h"
#include "terrain_budget.h"
#include "voxel_tasks.h"
#include "block_runtime.h"
#include "nlohmann/json.hpp"
#include "../time/include/kiln_worldstate.h"

namespace kb {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
Layout L;
Fns fn;
Features F;
Stats S;
const KilnSpawnApi* g_spawn = nullptr;
const KilnWorldApi* g_world = nullptr;
const KilnZoneBoxApi* g_zone_box = nullptr;

namespace {
std::mutex g_detail_mu;
char g_detail[160] = "";
uint64_t g_steps = 0;
TerrainIoBudget g_terrain_budget;
KilnHandle g_pre = 0;
// Idle Pre gates: defer block_tick until a block API runs, and only refresh block_caps/props_scale_caps on state change or safety cadence.
KilnTickInfo g_last_block_tick{};
std::atomic<bool> g_has_block_tick{false};
std::atomic<bool> g_block_tick_dirty{false};
std::atomic<bool> g_caps_dirty{true};
uintptr_t g_caps_world = 0;
uint64_t g_caps_session = 0;
uint32_t g_caps_spawn_state = UINT32_MAX;
bool g_caps_save_run = false;
bool g_caps_lifecycle = false;
bool g_caps_read = false;
bool g_caps_write = false;
tasks::Published g_last_tasks_published{};
uint64_t g_last_tasks_clear_gen = 0;
bool g_has_tasks_published = false;
}  // namespace

void logf(int level, const char* fmt, ...) {
    char buf[1024];
    std::va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (n >= static_cast<int>(sizeof buf)) n = sizeof buf - 1;
    if (g_api) g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n)});
}

void set_detail(const char* fmt, ...) {
    std::lock_guard lock(g_detail_mu);
    std::va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(g_detail, sizeof g_detail, fmt, ap);
    va_end(ap);
}

void detail_copy(char* out, size_t n) {
    std::lock_guard lock(g_detail_mu);
    std::snprintf(out, n, "%s", g_detail);
}

void terrain_budget_reset() { g_terrain_budget.reset(); }
bool terrain_budget_reserve(uint32_t read, uint32_t write) { return g_terrain_budget.acquire(read, write); }
void terrain_budget_charge(double ms) { g_terrain_budget.charge(ms); }

uint32_t fnv1a(std::string_view s, uint32_t h) {
    for (unsigned char c : s) {
        h ^= c;
        h *= 0x01000193u;
    }
    return h;
}

int64_t m_to_fixed(double m) { return static_cast<int64_t>(std::llround(m * 4294967296.0)); }

uintptr_t server_world() { return g_api && g_api->server_world ? g_api->server_world() : 0; }
bool tick_thread() { return g_api->on_tick_thread && g_api->on_tick_thread(); }

#else
namespace kb {
#endif

bool world_running() {
    if (!regions_lifecycle_safe()) return false;
    const uintptr_t world = server_world();
    KilnSessionInfo session{};
    session.size = sizeof session;
    if (!world || !g_api->session || g_api->session(&session) != KILN_OK ||
        !session.lifecycle || session.worlds[KILN_WORLD_SERVER] != world ||
        (session.state != KILN_SESSION_HOST && session.state != KILN_SESSION_DEDICATED)) {
        set_detail("the current server world is not running or its lifecycle cannot be observed");
        return false;
    }
    if (g_spawn && g_spawn->world_state) {
        if (g_spawn->world_state() == KILN_SPAWN_WORLD_RUNNING) return true;
        set_detail("the current server world is loading; kiln.spawn has not reported Run");
        return false;
    }
    // Core STARTED means the first simulation step, not that the save finished loading. Require the load hook too.
    if (regions_save_running()) return true;
    set_detail("world Run state unavailable: kiln.spawn is absent and kiln.saves has no confirmed loaded world");
    return false;
}

#ifndef KILN_BUILD_WORLD_TEST
namespace {

template <class F>
KilnResult guarded(const char* what, F&& f) {
    try {
        return f();
    } catch (const std::exception& e) {
        KB_E("%s: %s", what, e.what());
        return KILN_ERR_INTERNAL;
    } catch (...) {
        KB_E("%s: unknown exception", what);
        return KILN_ERR_INTERNAL;
    }
}

void sync_block_tick() {
    if (g_block_tick_dirty.load(std::memory_order_relaxed) && tick_thread()) {
        g_block_tick_dirty.store(false, std::memory_order_relaxed);
        block_tick(g_has_block_tick.load(std::memory_order_relaxed) ? &g_last_block_tick : nullptr);
    }
}

void refresh_caps_if_needed(uintptr_t sw, bool force) {
    const uint64_t session =
        g_world && g_world->header.size >= offsetof(KilnWorldApi, game_world_session) + sizeof(void*) &&
                g_world->game_world_session
            ? g_world->game_world_session(KILN_WORLD_SERVER)
            : 0;
    const uint32_t spawn_state = g_spawn && g_spawn->world_state ? g_spawn->world_state() : UINT32_MAX;
    const bool save_run = g_spawn && g_spawn->world_state ? false : regions_save_running();
    const bool lifecycle = regions_lifecycle_safe();
    const bool dirty = force || g_caps_dirty.load(std::memory_order_relaxed) || sw != g_caps_world ||
                       session != g_caps_session || spawn_state != g_caps_spawn_state || save_run != g_caps_save_run ||
                       lifecycle != g_caps_lifecycle || F.read != g_caps_read || F.write != g_caps_write;
    if (!dirty) return;
    g_caps_dirty.store(false, std::memory_order_relaxed);
    g_caps_world = sw;
    g_caps_session = session;
    g_caps_spawn_state = spawn_state;
    g_caps_save_run = save_run;
    g_caps_lifecycle = lifecycle;
    g_caps_read = F.read;
    g_caps_write = F.write;
    block_caps();
    props_scale_caps();
}

KilnResult KILN_CALL t_block_at(KilnVec3 p, KilnBuildBlockInfo* out) {
    sync_block_tick();
    return block_at(p, out);
}

KilnResult KILN_CALL t_find_wall(KilnVec3 from, KilnVec3 to, uint32_t flags, KilnBuildBlockInfo* out) {
    sync_block_tick();
    return find_wall(from, to, flags, out);
}

KilnResult KILN_CALL t_status(KilnBuildStatus* out) {
    if (!out || out->size < sizeof(KilnBuildStatus)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    const bool lifecycle = regions_lifecycle_safe();
    out->read = F.read;
    out->write = F.write && lifecycle;
    out->props = F.props;
    out->world = lifecycle && world_running();
    out->reads = S.reads, out->writes = S.writes, out->cells_read = S.cells_read, out->cells_written = S.cells_written;
    out->blocks_written = S.blocks_written, out->props_placed = S.props_placed, out->props_removed = S.props_removed;
    out->refused = S.refused;
    detail_copy(out->detail, sizeof out->detail);
    out->persist = F.persist && lifecycle;
    regions_status(&out->kept_chunks, &out->saves_seen, &out->boxes_added);
    return KILN_OK;
}
KilnResult KILN_CALL t_grid(KilnBuildGrid* out) { return guarded("grid", [&] { return vox_grid(out); }); }
KilnResult KILN_CALL t_ready(const int32_t o[3], const uint32_t d[3]) {
    return guarded("ready", [&]() -> KilnResult {
        uint64_t n = 0;
        if (!box_ok(o, d, &n)) return KILN_ERR_INVALID_ARGUMENT;
        if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
        const VoxelWorld* v = vox();
        if (!v) return KILN_ERR_UNAVAILABLE;
        return vox_ready_box(*v, o, d, true) ? KILN_OK : KILN_ERR_UNAVAILABLE;
    });
}
KilnResult KILN_CALL t_read(const int32_t o[3], const uint32_t d[3], KilnVoxel* out, size_t cap) {
    return guarded("read", [&] { return vox_read(o, d, out, cap); });
}
// ---- the Gate (lane G9, docs/kiln/services/worldstate.md): worldState's build and terrain actions ----
// kiln.build serves them as a part of the worldState kind (kiln-time.dll's hub, found lazily): Gate.Act(WorldState.Build /
// Terrain) runs prop_place / shape_run here at the Gate turn. The old members (write, shape, prop_place, prop_remove,
// break_box and their *_by forms with the caller's owner) keep running at once and are noted: counted per (action, mod) in
// the Gate's records and Conflicts, never journaled or reverted (an action is one-time; lane G10's freeze rule). A DRY_RUN
// writes nothing and is not noted. keep/release change Kiln's own save-region list (a Kiln record), not a game value.
std::atomic<const KilnWorldStateApi*> g_ws{nullptr};
std::atomic<uint32_t> g_ws_build{0}, g_ws_terrain{0}, g_ws_destroy{0};
const KilnGateInternalApi* g_gate = nullptr;

void noted(KilnOwner owner, const std::atomic<uint32_t>& field, const nlohmann::json& args, const nlohmann::json& receipt,
           const char* source) {
    const KilnWorldStateApi* ws = g_ws.load();
    if (!ws || !field.load()) return;
    // replace, not throw: a caller's text that is not UTF-8 (an EMF Lua string) would throw out of a KILN_CALL entry
    const std::string a = args.dump(-1, ' ', false, nlohmann::json::error_handler_t::replace),
                      r = receipt.dump(-1, ' ', false, nlohmann::json::error_handler_t::replace);
    // a caller without an owner counts under kiln.build itself (kiln_build.h), also for destroy (kiln.spawn's part)
    ws->noted(owner ? owner : g_owner, field.load(), KilnStr{a.data(), a.size()}, KilnStr{r.data(), r.size()},
              KilnStr{source, std::strlen(source)});
}
nlohmann::json v3(const KilnVec3& v) { return {v.x, v.y, v.z}; }
nlohmann::json cells(const int32_t o[3], const uint32_t d[3]) {
    return {{"origin", {o[0], o[1], o[2]}}, {"dims", {d[0], d[1], d[2]}}};
}
nlohmann::json result_json(const KilnBuildResult& r) {
    return {{"cellsChanged", r.cells_changed}, {"blocksWritten", r.blocks_written}};
}
constexpr const char* kOps[] = {"", "dig", "add", "flatten", "smooth", "paint", "replace"};
constexpr const char* kShapes[] = {"", "box", "sphere", "cylinder"};

KilnResult write_for(KilnOwner owner, const KilnBuildWrite* w, KilnBuildResult* r, const char* source) {
    const KilnResult rc = guarded("write", [&] { return vox_write(w, r, KILN_GAMEPLAY_DENY_BUILD | KILN_GAMEPLAY_DENY_TERRAFORM); });
    if (rc == KILN_OK && w && r && !(w->flags & KILN_BUILD_F_DRY_RUN))
        noted(owner, g_ws_terrain, {{"write", cells(w->origin, w->dims)}}, result_json(*r), source);
    return rc;
}
KilnResult shape_for(KilnOwner owner, const KilnBuildShape* s, KilnBuildResult* r, const char* source) {
    const KilnResult rc = guarded("shape", [&] { return shape_run(s, r); });
    if (rc == KILN_OK && s && r && !(s->flags & KILN_BUILD_F_DRY_RUN))
        noted(owner, g_ws_terrain,
              {{"op", s->op < 7 ? kOps[s->op] : "?"}, {"shape", s->shape < 4 ? kShapes[s->shape] : "?"}, {"center", v3(s->center)},
               {"half", v3(s->half)}},
              result_json(*r), source);
    return rc;
}
KilnResult place_for(KilnOwner owner, const KilnBuildProp* p, KilnEntity* out, const char* source) {
    if (p && p->size >= offsetof(KilnBuildProp, scale) + sizeof(float) && p->scale != 0.f && tick_thread())
        props_scale_caps();
    KilnEntity e = 0;
    const KilnResult rc = guarded("prop_place", [&] { return prop_place(p, &e); });
    if (out) *out = e;
    if (rc == KILN_OK && p && !(p->flags & KILN_BUILD_F_DRY_RUN))
        noted(owner, g_ws_build, {{"template", std::string(sv(p->template_name))},
                                  {"position", v3(p->position)}},
              {{"entity", "e:" + std::to_string(e)}}, source);
    return rc;
}
KilnResult remove_for(KilnOwner owner, KilnEntity e, const char* source) {
    const KilnResult rc = guarded("prop_remove", [&] { return prop_remove(e); });
    if (rc == KILN_OK) noted(owner, g_ws_destroy, {{"entity", "e:" + std::to_string(e)}}, nlohmann::json::object(), source);
    return rc;
}
KilnResult break_for(KilnOwner owner, const KilnBuildBreak* q, KilnBuildBreakResult* r, const char* source) {
    sync_block_tick();
    const KilnResult rc = break_box_owned(owner, q, r);
    if (q && q->size >= sizeof *q && r && r->size >= sizeof *r && !(q->build_flags & KILN_BUILD_F_DRY_RUN) &&
        (rc == KILN_OK || (r->flags & KILN_BUILD_BREAK_R_MAY_HAVE_CHANGED)))
        noted(owner, g_ws_terrain, {{"break", cells(q->origin, q->dims)}},
              {{"removed", r->removed}, {"damaged", r->damaged}, {"dropped", r->dropped},
               {"refusal", r->refusal}, {"cellsChanged", r->write.cells_changed}}, source);
    return rc;
}

KilnResult KILN_CALL t_write(const KilnBuildWrite* w, KilnBuildResult* r) {
    return write_for(0, w, r, "kiln.build write (a caller without an owner)");
}
KilnResult KILN_CALL t_shape_box(const KilnBuildShape* s, int32_t o[3], uint32_t d[3]) {
    return guarded("shape_box", [&] { return shape_box(s, o, d); });
}
KilnResult KILN_CALL t_shape(const KilnBuildShape* s, KilnBuildResult* r) {
    return shape_for(0, s, r, "kiln.build shape (a caller without an owner)");
}
KilnResult KILN_CALL t_prop_place(const KilnBuildProp* p, KilnEntity* out) {
    return place_for(0, p, out, "kiln.build prop_place (a caller without an owner)");
}
KilnResult KILN_CALL t_prop_remove(KilnEntity e) { return remove_for(0, e, "kiln.build prop_remove (a caller without an owner)"); }
KilnResult KILN_CALL t_break_box(const KilnBuildBreak* q, KilnBuildBreakResult* r) {
    return break_for(0, q, r, "kiln.build break_box (a caller without an owner)");
}
// since 0.2.0-dev.32.18: prepared whole blocks (write_blocks.cpp); noted once a call, as one write is
KilnResult KILN_CALL t_write_blocks(KilnOwner owner, const KilnBuildBlockWrite* w, KilnBuildBlockResult* r) {
    const KilnResult rc =
        guarded("write_blocks", [&] { return vox_write_blocks(w, r, KILN_GAMEPLAY_DENY_BUILD | KILN_GAMEPLAY_DENY_TERRAFORM); });
    if (rc == KILN_OK && w && r && r->done > 0)
        noted(owner, g_ws_terrain, {{"writeBlocks", r->done}},
              {{"cellsChanged", r->cells_changed}, {"blocksWritten", r->blocks_written}},
              owner ? "Build.ApplyPatches" : "kiln.build write_blocks (a caller without an owner)");
    return rc;
}
KilnResult KILN_CALL t_write_by(KilnOwner owner, const KilnBuildWrite* w, KilnBuildResult* r) {
    return owner ? write_for(owner, w, r, "Build.Write") : KILN_ERR_INVALID_ARGUMENT;
}
KilnResult KILN_CALL t_shape_by(KilnOwner owner, const KilnBuildShape* s, KilnBuildResult* r) {
    return owner ? shape_for(owner, s, r, "Build.Shape") : KILN_ERR_INVALID_ARGUMENT;
}
KilnResult KILN_CALL t_prop_place_by(KilnOwner owner, const KilnBuildProp* p, KilnEntity* out) {
    return owner ? place_for(owner, p, out, "Build.PlaceProp") : KILN_ERR_INVALID_ARGUMENT;
}
KilnResult KILN_CALL t_prop_remove_by(KilnOwner owner, KilnEntity e) {
    return owner ? remove_for(owner, e, "Build.RemoveProp") : KILN_ERR_INVALID_ARGUMENT;
}
KilnResult KILN_CALL t_break_box_by(KilnOwner owner, const KilnBuildBreak* q, KilnBuildBreakResult* r) {
    return owner ? break_for(owner, q, r, "Build.BreakBox") : KILN_ERR_INVALID_ARGUMENT;
}

// the Gate's actions: arguments checked against worldState.json already (lane G10's table)
KilnResult KILN_CALL part_bind(void*, KilnStr f, uint32_t* id) {
    const std::string_view n(f.ptr, f.len);
    if (n == "build") *id = 1;
    else if (n == "terrain") *id = 2;
    else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}
KilnResult KILN_CALL part_read(void*, uint32_t, KilnContentValue*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL part_write(void*, uint32_t, const KilnGateBindWrite*, KilnGateResult* out) {
    out->outcome = KILN_GATE_REFUSED;
    std::snprintf(out->reason, sizeof out->reason, "gate:read_only: an action is asked with KILN_GATE_ACTION");
    return KILN_OK;
}
void part_refuse(KilnGateResult* out, KilnResult rc, uint32_t flags, const char* what) {
    out->outcome = KILN_GATE_REFUSED;
    const char* token = rc == KILN_ERR_NOT_FOUND ? "gate:no_key" : rc == KILN_ERR_INVALID_ARGUMENT ? "gate:range"
                      : rc == KILN_ERR_UNAVAILABLE ? "gate:unmapped" : rc == KILN_ERR_WRONG_THREAD ? "gate:wrong_thread"
                      : "gate:refused";
    std::snprintf(out->reason, sizeof out->reason, "%s: %s (kiln.build %d, flags 0x%x)", token, what, rc, flags);
}
size_t enum_at(const char* const* names, size_t n, const std::string& v) {
    for (size_t i = 1; i < n; ++i)
        if (v == names[i]) return i;
    return 0;
}
KilnResult KILN_CALL part_action(void*, uint32_t id, const KilnGateBindWrite* w, char* receipt, size_t cap, KilnGateResult* out) {
    const nlohmann::json a = nlohmann::json::parse(std::string_view(w->json.ptr ? w->json.ptr : "", w->json.len), nullptr, false);
    if (!a.is_object()) return part_refuse(out, KILN_ERR_INVALID_ARGUMENT, 0, "the arguments are not an object"), KILN_OK;
    KilnGateOwnerInfo info{};
    info.size = sizeof info;
    if (g_gate && g_gate->owner_info) g_gate->owner_info(w->owner, &info);
    const std::string mod(info.mod);
    if (id == 1) {
        const std::string tmpl = a.value("template", std::string());
        const auto& p = a["position"];
        const double yaw = a.value("yaw", 0.0) * 3.14159265358979323846 / 180.0;
        KilnBuildProp prop{};
        prop.size = sizeof prop;
        prop.template_name = KilnStr{tmpl.data(), tmpl.size()};
        prop.position = KilnVec3{p[0].get<double>(), p[1].get<double>(), p[2].get<double>()};
        prop.rotation[1] = static_cast<float>(std::sin(yaw / 2)), prop.rotation[3] = static_cast<float>(std::cos(yaw / 2));
        prop.origin_mod = KilnStr{mod.data(), mod.size()};
        KilnEntity e = 0;
        const KilnResult rc = guarded("prop_place", [&] { return prop_place(&prop, &e); });
        if (rc != KILN_OK) return part_refuse(out, rc, 0, rc == KILN_ERR_NOT_FOUND ? "no such template or item" : "the prop was not placed"), KILN_OK;
        std::snprintf(receipt, cap, "{\"entity\":\"e:%u\"}", e);
        out->outcome = KILN_GATE_APPLIED;
        return KILN_OK;
    }
    KilnBuildShape sh{};
    sh.size = sizeof sh;
    sh.op = static_cast<uint32_t>(enum_at(kOps, 7, a.value("op", std::string())));
    sh.shape = static_cast<uint32_t>(enum_at(kShapes, 4, a.value("shape", std::string())));
    const auto& c = a["center"];
    const auto& h = a["half"];
    sh.center = KilnVec3{c[0].get<double>(), c[1].get<double>(), c[2].get<double>()};
    sh.half = KilnVec3{h[0].get<double>(), h[1].get<double>(), h[2].get<double>()};
    sh.level_y = a.contains("levelY") ? a["levelY"].get<double>() : std::nan("");
    sh.strength = static_cast<float>(a.value("strength", 0.5));
    sh.passes = static_cast<uint32_t>(a.value("passes", 1));
    sh.material = static_cast<uint8_t>(a.value("material", 0));
    sh.from_material = static_cast<uint8_t>(a.value("fromMaterial", 0));
    sh.flags = a.value("transient", false) ? KILN_BUILD_F_TRANSIENT : 0u;
    sh.origin_mod = KilnStr{mod.data(), mod.size()};
    KilnBuildResult r{};
    r.size = sizeof r;
    const KilnResult rc = guarded("shape", [&] { return shape_run(&sh, &r); });
    if (rc != KILN_OK) return part_refuse(out, rc, r.flags, "the edit was refused (a zone, a base, tiles not loaded, see kiln.log)"), KILN_OK;
    std::snprintf(receipt, cap, "{\"cellsChanged\":%llu,\"blocksWritten\":%u}", static_cast<unsigned long long>(r.cells_changed),
                  r.blocks_written);
    out->outcome = KILN_GATE_APPLIED;
    return KILN_OK;
}

// kiln-time.dll's hub may load after kiln-build: tried when ready and every 64th Pre until it is there.
void attach_world_state() {
    if (g_ws.load()) return;
    const auto* ws = static_cast<const KilnWorldStateApi*>(
        g_api->service(kstr(KILN_WORLDSTATE_INTERNAL_SERVICE), KILN_WORLDSTATE_INTERNAL_VERSION));
    if (!ws || ws->header.size < sizeof(KilnWorldStateApi) || ws->part_size != sizeof(KilnWorldStatePart)) return;
    g_gate = static_cast<const KilnGateInternalApi*>(g_api->service(kstr(KILN_GATE_INTERNAL_SERVICE), KILN_GATE_INTERNAL_VERSION));
    static const KilnWorldStatePart parts[2] = {
        {sizeof(KilnWorldStatePart), 0, {"build", 5}, {"kiln.build", 10}, nullptr, &part_bind, &part_read, &part_write, &part_action},
        {sizeof(KilnWorldStatePart), 0, {"terrain", 7}, {"kiln.build", 10}, nullptr, &part_bind, &part_read, &part_write, &part_action}};
    KilnHandle h = 0;
    for (const KilnWorldStatePart& p : parts)
        if (ws->attach(g_owner, &p, &h) != KILN_OK) KB_W("the Gate's worldState hub did not take %.*s", static_cast<int>(p.prefix.len), p.prefix.ptr);
    g_ws_build.store(ws->field(kstr("build")));
    g_ws_terrain.store(ws->field(kstr("terrain")));
    g_ws_destroy.store(ws->field(kstr("destroy")));
    g_ws.store(ws);
    KB_I("kiln.build: worldState's build and terrain actions are served here (the Gate)");
}
KilnResult KILN_CALL t_props_in_box(KilnVec3 lo, KilnVec3 hi, uint32_t filter, KilnBuildPropInfo* out, size_t cap,
                                    size_t* count) {
    return guarded("props_in_box", [&] { return props_in_box(lo, hi, filter, out, cap, count); });
}
KilnResult KILN_CALL t_prop_info(KilnEntity e, KilnBuildPropInfo* out) {
    return guarded("prop_info", [&] { return prop_info(e, out); });
}
// since 33.x (api-geometry): prop extents (props.cpp, prop_bounds.h)
KilnResult KILN_CALL t_prop_geometry(KilnEntity e, KilnBuildPropGeometry* out) {
    if (tick_thread()) props_scale_caps();
    return guarded("prop_geometry", [&] { return prop_geometry(e, out); });
}
KilnResult KILN_CALL t_prop_collider_bounds(KilnEntity e, KilnBuildPropGeometry* out) {
    if (tick_thread()) props_scale_caps();
    return guarded("prop_collider_bounds", [&] { return prop_geometry(e, out, true); });
}
KilnResult KILN_CALL t_props_overlapping(const KilnBuildOverlapQuery* q, KilnBuildPropGeometry* out, size_t cap,
                                         KilnBuildOverlapResult* r) {
    if (tick_thread()) props_scale_caps();
    return guarded("props_overlapping", [&] { return props_overlapping(q, out, cap, r); });
}
KilnResult KILN_CALL t_voxel_store_stats(KilnBuildVoxelStoreStats* out) {
    return guarded("voxel_store_stats", [&] { return voxel_store_stats_snapshot(out); });
}
KilnResult KILN_CALL t_bases(KilnBuildBase* out, size_t cap, size_t* count) {
    return guarded("bases", [&] { return bases_list(out, cap, count); });
}
KilnResult KILN_CALL t_zone_query(KilnBuildZoneQuery* q) {
    return guarded("zone_query", [&] { return zone_query(q); });
}
uint32_t KILN_CALL t_item_material(uint32_t item) {
    try {
        return item_material(item);
    } catch (...) {
        return 0;
    }
}
KilnResult KILN_CALL t_item_template(uint32_t item, KilnGuid* out) {
    return guarded("item_template", [&] { return item_template(item, out); });
}

KilnResult KILN_CALL t_keep(const int32_t o[3], const uint32_t d[3]) {
    return guarded("keep", [&]() -> KilnResult {
        uint64_t n = 0;
        if (!box_ok(o, d, &n)) return KILN_ERR_INVALID_ARGUMENT;
        if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
        if (!F.persist || !regions_lifecycle_safe() || !world_running()) return KILN_ERR_UNAVAILABLE;
        regions_keep(o, d);
        return KILN_OK;
    });
}
KilnResult KILN_CALL t_release(const int32_t o[3], const uint32_t d[3], uint64_t* released) {
    return guarded("release", [&]() -> KilnResult {
        uint64_t n = 0;
        if (released) *released = 0;
        if (!box_ok(o, d, &n)) return KILN_ERR_INVALID_ARGUMENT;
        if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
        if (!F.persist || !regions_lifecycle_safe() || !world_running()) return KILN_ERR_UNAVAILABLE;
        const size_t r = regions_release(o, d);
        if (released) *released = r;
        return KILN_OK;
    });
}

// since 0.2.0-dev.33.2: the chunks Kiln keeps in its save regions, as a copy (regions_kept_chunks); nothing is kept or released
KilnResult KILN_CALL t_kept_chunks(KilnBuildKeptChunk* out, size_t capacity, size_t* count) {
    return guarded("kept_chunks", [&]() -> KilnResult {
        if (!count || (!out && capacity)) return KILN_ERR_INVALID_ARGUMENT;
        *count = 0;
        if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
        if (!F.persist || !regions_lifecycle_safe() || !world_running()) return KILN_ERR_UNAVAILABLE;
        const std::vector<KeptChunk> kept = regions_kept_chunks();
        *count = kept.size();
        for (size_t i = 0; i < kept.size() && i < capacity; ++i) {
            for (int a = 0; a < 3; ++a) out[i].chunk[a] = kept[i].chunk[a];
            out[i].flags = (kept[i].base_known ? KILN_BUILD_KEPT_BASE_KNOWN : 0u) |
                           (kept[i].base_known && kept[i].in_base ? KILN_BUILD_KEPT_IN_BASE : 0u);
        }
        return out && capacity < kept.size() ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
    });
}

// ---- voxels from task threads (voxel_tasks.h) ----
std::atomic<bool> g_tasks_on{false};

// The live server world and its session, sampled twice (as kiln.world's own world facts): a session or a world that
// moved between the samples is unreadable now, and a live world with session 0 would alias "no session".
bool server_fact(void*, uintptr_t* world, uint64_t* session) {
    if (!g_api || !g_api->session || !g_world ||
        g_world->header.size < offsetof(KilnWorldApi, game_world_session) + sizeof(void*) || !g_world->game_world_session)
        return false;
    KilnSessionInfo first{}, second{};
    first.size = second.size = sizeof first;
    const uint64_t before = g_world->game_world_session(KILN_WORLD_SERVER);
    if (g_api->session(&first) != KILN_OK || g_api->session(&second) != KILN_OK) return false;
    const uint64_t after = g_world->game_world_session(KILN_WORLD_SERVER);
    if (before != after || first.worlds[KILN_WORLD_SERVER] != second.worlds[KILN_WORLD_SERVER] ||
        first.sessions[KILN_WORLD_SERVER] != second.sessions[KILN_WORLD_SERVER])
        return false;
    if (first.worlds[KILN_WORLD_SERVER] && !before) return false;
    *world = first.worlds[KILN_WORLD_SERVER];
    *session = before;
    return true;
}
uint64_t server_step(void*) {
    KilnSessionInfo s{};
    s.size = sizeof s;
    return g_api && g_api->session && g_api->session(&s) == KILN_OK ? s.steps[KILN_WORLD_SERVER] : 0;
}

// on_ready: the gate members, an exact engine profile with its write gate, kiln.world's session, kiln.build's layout.
void tasks_ready() {
    tasks::Source src;
    src.server = &server_fact;
    src.server_step = &server_step;
    tasks::Offsets off;
    off.grid_iface = L.grid_iface, off.wrapper_world = L.wrapper_world, off.world_init = L.world_init;
    off.world_origin = L.world_origin, off.world_levels = L.world_levels, off.level = L.level;
    off.level_stride = L.level_stride, off.world_store = L.world_store, off.store_unavailable = L.store_unavailable;
    off.world_resources = L.world_resources, off.read = fn.grid_read, off.ready = fn.grid_ready;
    off.cell = L.level >= 0 && L.level < 12 ? static_cast<double>(L.base_size) / static_cast<double>(1u << L.level) : 0;
    std::string profile;
    const char* off_reason = nullptr;
    char refused[160] = {};
    if (!F.read) {
        off_reason = "kiln.build's voxel reads are off on this build (build.read)";
    } else if (!g_world || g_world->header.size < offsetof(KilnWorldApi, game_world_session) + sizeof(void*) ||
               !g_world->game_world_session) {
        off_reason = "kiln.world's game_world_session is not here";
    } else {
        const auto* engine = static_cast<const KilnEngineApi*>(g_api->service(kstr(KILN_ENGINE_SERVICE), KILN_ENGINE_VERSION));
        KilnEngineIdentity id{};
        id.size = sizeof id;
        if (!engine || !engine->identity || engine->identity(&id) != KILN_OK || id.status != KILN_ENGINE_EXACT) {
            off_reason = "no exact engine profile for this build";
        } else if (!(src.engine = kiln_engine_native(g_api, g_owner, offsetof(KilnEngineNativeApi, ecs_gate_release) +
                                                                       sizeof(void*), refused, sizeof refused))) {
            off_reason = refused;
        } else if (!src.engine->layout() || !src.engine->layout()->write.enabled) {
            off_reason = "the engine profile has no write gate";
        } else {
            profile = id.profile_id;
        }
    }
    tasks::grid().configure(src, off, off_reason);
    const std::string why = tasks::grid().unavailable_reason();
    const bool on = why.empty();
    g_tasks_on.store(on, std::memory_order_release);
    const std::string text = on ? "the voxel grid's geometry from task threads, between frames, under the engine's write "
                                  "gate on " + profile + "; the server world on a dedicated server or a hosting client"
                                : why + "; grid_for_session reports unavailable";
    if (const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
        caps && caps->header.size >= offsetof(KilnCapsApi, report) + sizeof(void*) && caps->report)
        caps->report(g_owner, kstr("build.voxel_grid_tasks"), on ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                     on ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_SYMBOL_MISSING, kstr(text));
    KB_I("build.voxel_grid_tasks: %s", on ? ("on (" + profile + ")").c_str() : ("off (" + why + ")").c_str());
}

// Pre: the voxel world found for the live server session, for the task-thread members.
void tasks_pre() {
    if (!g_tasks_on.load(std::memory_order_acquire)) return;
    tasks::Published p;
    if (const VoxelWorld* v = vox()) {
        p.session = g_world->game_world_session(KILN_WORLD_SERVER);
        p.world = v->world, p.grid = v->grid, p.wrapper = v->wrapper, p.voxels = v->voxels;
    }
    const uint64_t clear_gen = tasks::grid().clear_generation();
    if (g_has_tasks_published && clear_gen == g_last_tasks_clear_gen && p == g_last_tasks_published) return;
    g_last_tasks_published = p;
    g_last_tasks_clear_gen = clear_gen;
    g_has_tasks_published = true;
    tasks::grid().publish(p);
}

KilnResult KILN_CALL t_grid_for_session(KilnOwner owner, uint64_t expected_session, KilnStr id, KilnBuildGridSpec* out) {
    try {
        return tasks::grid().grid_for_session(owner, expected_session, id, out);
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL t_terrain_budget_reserve(uint32_t read, uint32_t write) {
    if (read > 32768 || write > 4096) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!world_running()) return KILN_ERR_UNAVAILABLE;
    return terrain_budget_reserve(read, write) ? KILN_OK : KILN_ERR_UNAVAILABLE;
}
void KILN_CALL t_terrain_budget_charge(double ms) {
    if (tick_thread()) terrain_budget_charge(ms);
}

const KilnBuildApi kTable = {
    {sizeof(KilnBuildApi), KILN_BUILD_VERSION},
    &t_status,
    &t_grid,
    &t_ready,
    &t_read,
    &t_write,
    &t_shape_box,
    &t_shape,
    &t_prop_place,
    &t_prop_remove,
    &t_props_in_box,
    &t_prop_info,
    &t_bases,
    &t_item_material,
    &t_item_template,
    &t_keep,
    &t_release,
    &t_terrain_budget_reserve,
    &t_terrain_budget_charge,
    &t_grid_for_session,
    &t_block_at,
    &t_find_wall,
    &t_break_box,
    &t_write_by,
    &t_shape_by,
    &t_prop_place_by,
    &t_prop_remove_by,
    &t_break_box_by,
    &t_zone_query,
    &t_write_blocks,
    &t_kept_chunks,
    &t_prop_geometry,
    &t_props_overlapping,
    &t_prop_collider_bounds,
    &t_voxel_store_stats,
};

void KILN_CALL on_pre(const KilnTickInfo* tick, void*) {
    ++g_steps;
    if (!g_ws.load(std::memory_order_relaxed) && (g_steps & 63) == 0) attach_world_state();
    if (tick) {
        g_last_block_tick = *tick;
        g_has_block_tick.store(true, std::memory_order_relaxed);
    } else {
        g_has_block_tick.store(false, std::memory_order_relaxed);
    }
    g_block_tick_dirty.store(true, std::memory_order_relaxed);
    const uintptr_t sw = server_world();
    refresh_caps_if_needed(sw, (g_steps & 63) == 0);
    if (!sw) return;
    g_terrain_budget.begin(tick ? tick->step : g_steps);
    try {
        selftest_pre(tick ? tick->step : g_steps);
        if (g_steps % 24 == 0) regions_flush();
        transient_pre(tick ? tick->step : g_steps);
        tasks_pre();
    } catch (...) {
    }
}

bool sym(const char* name, uintptr_t* out) {
    *out = 0;
    return g_api->symbol(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out != 0;
}
bool cst(const char* name, int64_t* out) { return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }
bool feat(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }

void resolve() {
    namespace gf = kiln::gate::functions;
    if (feat("build.read")) {
        uintptr_t base = 0;
        fn.grid_read = gf::build::voxelGridRead::address();
        fn.grid_ready = gf::build::voxelGridReady::address();
        F.read = fn.grid_read != 0 && fn.grid_ready != 0 &&
                 sym("build/voxel.base_size", &base) && cst("build/grid.interface", &L.grid_iface) &&
                 cst("build/wrapper.world", &L.wrapper_world) && cst("build/voxel.level", &L.level) &&
                 cst("build/world.lock", &L.world_lock) && cst("build/world.initialized", &L.world_init) &&
                 cst("build/world.store", &L.world_store) && cst("build/store.unavailable", &L.store_unavailable) &&
                 cst("build/world.origin", &L.world_origin) && cst("build/world.levels", &L.world_levels) &&
                 cst("build/level.stride", &L.level_stride);
        cst("build/world.global_task", &L.world_global_task);
        cst("build/world.resources", &L.world_resources);
        if (F.read) {
            float f = 0;
            F.read = seh_copy(&f, reinterpret_cast<const void*>(base), sizeof f) && f > 0 && f < 1024 && L.level >= 0 &&
                     L.level < 12 && L.grid_iface > 0 && L.grid_iface < 0x1000 && L.level_stride == 40;
            L.base_size = f;
        }
        if (!F.read) set_detail("voxel layout unexpected; reads off");
    }
    if (F.read && feat("build.write") && gf::build::voxelWrite::is_resolved()) {
        int64_t wl = -1;
        cst("build/voxel.write_level", &wl);
        cst("build/store.layer", &L.store_layer);
        cst("build/store.lock", &L.store_lock);
        F.write = wl == L.level;
        if (!F.write) set_detail("the writer's level %lld differs from the grid's %lld; writes off", static_cast<long long>(wl),
                                 static_cast<long long>(L.level));
    }
    if (feat("build.items") && gf::content::itemRegistryFind::is_resolved()) {
        F.items = cst("build/item.material_ref", &L.item_material_ref) && cst("build/item.material_id", &L.item_material_id) &&
                  cst("build/item.placed_entity", &L.item_placed_entity) && L.item_material_id < 0x828 &&
                  L.item_placed_entity < 0x828;
    }
    if (feat("build.zones"))
        F.zones = cst("build/bzs.bases", &L.bzs_bases) && cst("build/zone.stride", &L.zone_stride) &&
                  cst("build/zone.entity", &L.zone_entity) && L.zone_stride >= 0x48 && L.zone_entity + 7 <= L.zone_stride;
    if (!cst("build/zone.abandoned", &L.zone_abandoned) || L.zone_abandoned >= L.zone_stride) L.zone_abandoned = -1;
    // the game's placement-zone checks (zone_query): two functions and the bits/kinds the cursor uses, all per build;
    // a d8 capture is one byte, and an answer bit must be a single bit for the mapping to mean anything
    if (feat("build.placement")) {
        const auto one_bit = [](int64_t v) { return v > 0 && v < 0x100 && (v & (v - 1)) == 0; };
        F.placement = gf::build::noBuildZoneQuery::is_resolved() &&
                      gf::build::playableAreaContains::is_resolved() &&
                      cst("build/nobuild.strict", &L.nobuild_strict) && cst("build/nobuild.lenient", &L.nobuild_lenient) &&
                      cst("build/cursor.no_build_kinds", &L.no_build_kinds) && one_bit(L.nobuild_strict) &&
                      one_bit(L.nobuild_lenient) && L.nobuild_strict != L.nobuild_lenient && L.no_build_kinds >= 0 &&
                      L.no_build_kinds < 0x100;
    }
    if (F.write && feat("build.persist")) {
        int64_t rs = 0;
        F.persist = cst("build/region.size", &rs) && rs == 0x30;
    }
}

void KILN_CALL on_ready(void*) {
    if (!kiln::gate::functions::bound()) kiln::gate::functions::bind_from(g_api);
    g_spawn = static_cast<const KilnSpawnApi*>(g_api->service(kstr(KILN_SPAWN_SERVICE), 1));
    g_world = static_cast<const KilnWorldApi*>(g_api->service(kstr(KILN_WORLD_SERVICE), 1));
    g_zone_box = static_cast<const KilnZoneBoxApi*>(g_api->service(kstr(KILN_ZONE_BOX_SERVICE), KILN_ZONE_BOX_VERSION));
    if (g_zone_box && (g_zone_box->header.version != KILN_ZONE_BOX_VERSION ||
                       g_zone_box->header.size < sizeof(KilnZoneBoxApi) || !g_zone_box->check))
        g_zone_box = nullptr;
    props_resolve();
    regions_ready();
    tasks_ready();
    block_ready();
    attach_world_state();
    if (!g_spawn) KB_W("kiln.spawn is unavailable: voxel writes require core lifecycle and kiln.saves confirmed load state");
    if (!g_world) KB_W("kiln.world is unavailable: base protection and prop details are off");
    if (!g_zone_box) KB_W("kiln.gameplay's zone check is unavailable: KILN_BUILD_F_RESPECT_ZONES edits are refused");
    KB_I("kiln.build: voxel read %s, write %s (kept by the save %s), items %s, props %s (spawn %s, world %s, zones %s)",
         F.read ? "on" : "off", F.write ? "on" : "off", F.persist ? "on" : "off", F.items ? "on" : "off",
         F.props ? "on" : "off",
         g_spawn ? "yes" : "no", g_world ? "yes" : "no", g_zone_box ? "yes" : "no");
}

}  // namespace
}  // namespace kb

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    using namespace kb;
    if (api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    kiln::gate::functions::bind_from(api);
    info->id = KilnStr{KILN_BUILD_SERVICE, sizeof(KILN_BUILD_SERVICE) - 1};
    info->version = KilnStr{"1", 1};
    info->on_ready = &on_ready;
    resolve();
    char d[160];
    detail_copy(d, sizeof d);
    KB_I("kiln.build: read %s, write %s, items %s, base zones %s, placement checks %s; level %lld, base cell %.1f m, "
         "store +0x%llx%s%s",
         F.read ? "on" : "off", F.write ? "on" : "off", F.items ? "on" : "off", F.zones ? "on" : "off",
         F.placement ? "on" : "off", static_cast<long long>(L.level),
         L.base_size, static_cast<unsigned long long>(L.world_store), d[0] ? "; " : "", d);
    if (!F.read) return KILN_ERR_UNAVAILABLE;
    regions_install();  // says in kiln.log when build.persist is off
    voxel_store_dynamic_install();  // dynamic uncapped Solid VoxelStore expansion (0.2.0-dev.33.10)
    fog_jobs_install();  // Shroud removal jobs past the fog queue's 16 slots (Flame Altar bases past the 16th)
    water_store_dynamic_install();  // the water simulation's 190 MiB heap grows when it fills (0.2.0-dev.33.17)
    body_store_install();  // kiln.bodies: the heaps of animated bodies grow when a mod or a limits value needs it (1.0)
    water_wake_install();  // more than 100 sleeping water chunks whose wake failed are tried again (0.2.0-dev.33.23)
    if (api->subscribe_tick(owner, KILN_TICK_PRE, &on_pre, nullptr, &g_pre) != KILN_OK) return KILN_ERR_UNAVAILABLE;
    selftest_init();
    return api->register_service(owner, KilnStr{KILN_BUILD_SERVICE, sizeof(KILN_BUILD_SERVICE) - 1}, &kTable);
}

#else
} // namespace kb
#endif // KILN_BUILD_WORLD_TEST
