// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.spawn's part: the spawn and destroy actions; its old members are noted per mod)
// kiln.spawn: create/destroy server-world entities from templates and track what Kiln spawned per world.
// Engine evidence: docs/re/spawn.md. Usage: docs/kiln/services/spawn.md. Table: native/core/abi/services/kiln_spawn.h.
#include "../owner_retire.h"
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <ctime>
#include <fstream>
#include <map>
#include <mutex>
#include <set>
#include <sstream>

#include "catalog.h"
#include "game.h"
#include "game_functions/common.g.h"
#include "kiln_api.h"
#include "kiln_game_enum.hpp"
#include "loot_node.h"
#include "midstep.h"
#include "origin.h"
#include "pickup.h"
#include "spawn_owner.h"
#include "nlohmann/json.hpp"
#include "services/kiln_saves.h"
#include "services/kiln_spawn.h"
#include "tracker.h"
#include "../time/include/kiln_worldstate.h"
#include "../../core/src/entity_stamp.h"

using namespace kspawn;

// The managed mirror (managed/services/Kiln.Spawn/Spawn.cs) relies on these sizes.
static_assert(sizeof(KilnSpawnRequest) == 120 && sizeof(KilnSpawnComponent) == 24 &&
              offsetof(KilnSpawnRequest, components) == KILN_SPAWN_REQUEST_V1_SIZE && sizeof(KilnTemplateInfo) == 232 &&
              offsetof(KilnTemplateInfo, family) == KILN_TEMPLATE_INFO_V1_SIZE && sizeof(KilnTrackedEntity) == 352 &&
              sizeof(KilnEntitySnapshot) == 96 && sizeof(KilnSpawnCleanup) == 16 && sizeof(KilnGuid) == 16 &&
              sizeof(KilnSpawnOrigin) == 96 && sizeof(KilnSpawnOwnerInfo) == 200 && sizeof(KilnSpawnOwnerEvent) == 200);

namespace {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
bool g_ok = false;  // init succeeded: the table's functions work

constexpr const char* kPickupName = "Base_LootPickup_Generic_Gravity";
constexpr const char* kPickupGuid = "a56d2777-daf1-4164-90d4-b7b12749c723";  // RVA 0xbe50f0, used by spawnPickupItem

// ---- logging ----
void logv(int level, const char* fmt, va_list ap) {
    char buf[1024];
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    if (n < 0) return;
    g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(std::min(n, static_cast<int>(sizeof buf) - 1))});
}
void logi(const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    logv(KILN_LOG_INFO, fmt, ap);
    va_end(ap);
}
void logw(const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    logv(KILN_LOG_WARN, fmt, ap);
    va_end(ap);
}

// C++ exceptions must not cross the C boundary: every table entry and tick callback runs through this.
template <class F>
KilnResult guarded(const char* what, F&& f) {
    try {
        return f();
    } catch (const std::exception& e) {
        logw("kiln.spawn: %s failed: %s", what, e.what());
    } catch (...) {
        logw("kiln.spawn: %s failed", what);
    }
    return KILN_ERR_INTERNAL;
}

std::string_view sv(KilnStr s) { return s.ptr ? std::string_view(s.ptr, s.len) : std::string_view(); }
std::string lower(std::string_view s) {
    std::string r(s);
    for (char& c : r) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return r;
}
std::string clip(std::string_view s, size_t n) { return std::string(s.substr(0, n)); }
void copy_c(char* dst, size_t cap, const std::string& s) {
    const size_t n = std::min(s.size(), cap - 1);
    std::memcpy(dst, s.data(), n);
    dst[n] = 0;
}

bool on_tick() { return g_api->on_tick_thread(); }

// kiln.world's table, for its in_program (midstep.h). Looked up on the first create or destroy: kiln.world may register
// after kiln.spawn. origin() (any thread, inside the game's commit) only loads it: g_world_tbl, never a lookup.
std::atomic<const KilnWorldApi*> g_world_tbl{nullptr};
const KilnWorldApi* world_api() {
    std::atomic<const KilnWorldApi*>& w = g_world_tbl;
    const KilnWorldApi* p = w.load(std::memory_order_acquire);
    if (!p) {
        p = static_cast<const KilnWorldApi*>(
            g_api->service(KilnStr{KILN_WORLD_SERVICE, sizeof(KILN_WORLD_SERVICE) - 1}, KILN_WORLD_VERSION));
        if (p) w.store(p, std::memory_order_release);
    }
    return p;
}

// kiln.types' table, for its in_system_callback (midstep.h), looked up like kiln.world's.
const KilnTypesApi* types_api() {
    static std::atomic<const KilnTypesApi*> t{nullptr};
    const KilnTypesApi* p = t.load(std::memory_order_acquire);
    if (!p) {
        p = static_cast<const KilnTypesApi*>(
            g_api->service(KilnStr{KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1}, KILN_TYPES_VERSION));
        if (p) t.store(p, std::memory_order_release);
    }
    return p;
}

// ---- who made an entity (kiln_spawn.h origin(), origin.h; since 0.2.0-dev.32.12) ----
// do_spawn records every entity it makes; origin() checks a record against the entity under the id now through
// kiln.world's verified reads (any thread). The records belong to one server world: g_origin_session (the core's
// KilnWorldEvent.session of the running server world; 0 between worlds), and they are dropped when it stops or another
// starts.
origin::Registry g_origins;
std::atomic<uint32_t> g_origin_session{0};
std::atomic<bool> g_origin_told{false};
double g_last_origin_sweep = 0;

// ---- deterministic game-spawn ownership (spawn.owner; Ask 1) ----
owner::Registry g_spawn_owners;
double g_last_owner_sweep = 0;

struct OwnerListener {
    KilnOwner owner = 0;
    KilnSpawnOwnerListenerFn fn = nullptr;
    void* user = nullptr;
};
std::mutex g_owner_listen_mu;
std::vector<OwnerListener> g_owner_listeners;

void KILN_CALL owner_retiring(KilnOwner owner, void*) {
    kiln::retire::mark(owner);
    std::lock_guard lock(g_owner_listen_mu);
    std::erase_if(g_owner_listeners, [owner](const OwnerListener& l) { return l.owner == owner; });
    g_spawn_owners.set_has_listener(!g_owner_listeners.empty());
}

bool owner_fetch_comp(void*, uint32_t entity, uint32_t hash, const void** data, uint64_t* size) {
    void* p = nullptr;
    uint64_t sz = 0;
    if (!game::component(entity, hash, &p, &sz) || !p) return false;
    *data = p;
    *size = sz;
    return true;
}

bool owner_fetch_tmpl(void*, uint32_t entity, KilnGuid* tmpl, uint32_t* parent) {
    Guid g;
    if (!game::entity_template(entity, &g, parent)) return false;
    if (tmpl) std::memcpy(tmpl->b, g.b, 16);
    return true;
}

const owner::EcsQueryFn kOwnerEcs{nullptr, &owner_fetch_comp, &owner_fetch_tmpl};

bool owner_still_live(void*, uint32_t entity) {
    if (owner::is_player(entity)) return true;
    Guid g;
    if (game::entity_template(entity, &g, nullptr)) return true;
    WorldTransform xf{};
    return game::transform(entity, &xf);
}

void resolve_owner_template_name(const KilnGuid& tg, char* out, size_t cap) {
    if (!out || !cap) return;
    out[0] = 0;
    Guid g;
    std::memcpy(g.b, tg.b, 16);
    if (g.zero()) return;
    catalog::Entry ce;
    if (catalog::get(g, &ce) && !ce.name.empty()) copy_c(out, cap, ce.name);
}

// kiln.world's table when its ECS reads work here (KILN_WORLD_CAP_ECS_READ: entity_open and ecs_snapshot), else null.
// may_lookup false (origin(), any thread): only the table kiln.spawn already found (a create's structural_call looks it
// up on the tick thread before the first record exists), never a service lookup.
const KilnWorldApi* world_reads(bool may_lookup = true) {
    const KilnWorldApi* w = may_lookup ? world_api() : g_world_tbl.load(std::memory_order_acquire);
    if (!w || w->header.size < offsetof(KilnWorldApi, ecs_snapshot) + sizeof(w->ecs_snapshot) || !w->capabilities ||
        !w->entity_open || !w->ecs_snapshot)
        return nullptr;
    return (w->capabilities() & KILN_WORLD_CAP_ECS_READ) ? w : nullptr;
}

// Create and destroy (midstep.h): the tick thread in Pre or Post. Inside a wrap stage or a Kiln program refused; a
// refusal is logged the first time and each time the count doubles. Inside a kiln.types system-hook callback allowed as
// on dev.28, with one warning per call kind.
OncePerKind g_hook_warned;
KilnResult structural_call(const char* what, uint32_t kind) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    switch (structural_gate(true, world_api(), types_api())) {
        case Gate::Ok:
            return KILN_OK;
        case Gate::InSystemHook:
            if (g_hook_warned.first(kind)) logw("kiln.spawn: %s: %s", what, kSystemHookText);
            return KILN_OK;
        default:
            break;
    }
    static std::atomic<uint64_t> refused{0};
    const uint64_t n = refused.fetch_add(1) + 1;
    if ((n & (n - 1)) == 0)
        logw("kiln.spawn: %s refused (%llu so far): %s", what, static_cast<unsigned long long>(n), kMidStepText);
    return KILN_ERR_WRONG_THREAD;
}

// The server steps its world while it is still loading the save ("[game_server] Switching state from Load to
// LoadEcsScene", then "... to Run"); entities from the save exist only after that, and the loader creates entities
// itself meanwhile. The game log line sets g_world_running (and triggers an immediate re-find of tracked records).
std::atomic<bool> g_world_running{false}, g_run_pending{false}, g_have_log{false};
std::atomic<uint64_t> g_world_steps{0};
uint32_t world_state() {
    if (!game::world_ready()) return KILN_SPAWN_WORLD_NONE;
    if (g_world_running.load()) return KILN_SPAWN_WORLD_RUNNING;
    // Without the game-log mirror (or if this build words the line differently): assume running after 90 s / 4 min
    // of steps (24.5 per second). The save loads in about 11 s on the lab server.
    const uint64_t steps = g_world_steps.load();
    return steps > (g_have_log.load() ? 5900u : 2200u) ? KILN_SPAWN_WORLD_RUNNING : KILN_SPAWN_WORLD_LOADING;
}
double now_s() {
    using namespace std::chrono;
    return duration<double>(steady_clock::now().time_since_epoch()).count();
}

bool finite_pos(const KilnVec3& p) {
    return std::isfinite(p.x) && std::isfinite(p.y) && std::isfinite(p.z) && std::fabs(p.x) < 1e6 &&
           std::fabs(p.y) < 1e6 && std::fabs(p.z) < 1e6;
}

void to_m(const WorldTransform& t, double out[3]) {
    for (int i = 0; i < 3; ++i) out[i] = fixed_to_m(t.pos[i]);
}
double dist2(const double a[3], const double b[3]) {
    const double dx = a[0] - b[0], dy = a[1] - b[1], dz = a[2] - b[2];
    return dx * dx + dy * dy + dz * dz;
}

// ---- world key + sidecar ----
std::string path_of(int kind) {
    char buf[1024];
    size_t n = 0;
    if (g_api->path(kind, buf, sizeof buf, &n) != KILN_OK) return {};
    return std::string(buf, n);
}

std::filesystem::path u8p(const std::string& s) {
    return std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(s.data()), s.size()));
}

std::string u8s(const std::filesystem::path& p) {
    const std::u8string s = p.u8string();
    return std::string(reinterpret_cast<const char*>(s.data()), s.size());
}

// World GUID from the newest world*.ksd in the server's save directory: "SV2C" header, GUID at +0x0C (16 bytes,
// stable for a world; +0x1C is the save revision). See docs/re/spawn.md.
bool world_guid(std::string& key, std::string& save_file) {
    const std::filesystem::path game = u8p(path_of(KILN_PATH_GAME));
    std::filesystem::path dir = game / "savegame";
    try {
        std::ifstream cf(game / "enshrouded_server.json", std::ios::binary);
        if (cf) {
            std::stringstream ss;
            ss << cf.rdbuf();
            const auto cfg = nlohmann::json::parse(ss.str(), nullptr, false);
            if (cfg.is_object() && cfg.contains("saveDirectory") && cfg["saveDirectory"].is_string()) {
                std::filesystem::path d = u8p(cfg["saveDirectory"].get<std::string>());
                dir = d.is_absolute() ? d : game / d;
            }
        }
    } catch (...) {
    }
    std::error_code ec;
    std::filesystem::path best;
    std::filesystem::file_time_type best_t{};
    for (auto& e : std::filesystem::directory_iterator(dir, ec)) {
        const std::wstring n = e.path().filename().wstring();
        if (n.rfind(L"world", 0) != 0 || e.path().extension() != L".ksd") continue;
        const auto t = e.last_write_time(ec);
        if (best.empty() || t > best_t) best = e.path(), best_t = t;
    }
    if (best.empty()) return false;
    std::ifstream f(best, std::ios::binary);
    uint8_t h[0x20]{};
    if (!f.read(reinterpret_cast<char*>(h), sizeof h)) return false;
    if (std::memcmp(h, "SV2C", 4) != 0) return false;
    Guid g;
    std::memcpy(g.b, h + 0x0C, 16);
    if (g.zero()) return false;
    key = g.text();
    save_file = u8s(best.lexically_normal());
    return true;
}

// The running world's GUID from kiln.saves (the game's memory, else the world file it loaded). A game client hosts
// worlds from Steam cloud or local slots, not from a server save folder: this is how it gets its world key.
bool saves_world_guid(std::string& key, std::string& save_file) {
    static const KilnSavesApi* t = nullptr;
    if (!t) t = static_cast<const KilnSavesApi*>(g_api->service(KilnStr{KILN_SAVES_SERVICE, sizeof(KILN_SAVES_SERVICE) - 1}, 1));
    if (!t) return false;
    KilnSavesStatus st{};
    st.size = sizeof st;
    if (t->status(&st) != KILN_OK || !st.has_guid) return false;
    Guid g;
    std::memcpy(g.b, st.world_guid, 16);
    if (g.zero()) return false;
    key = g.text();
    char buf[1024];
    size_t n = 0;
    save_file = t->path(KILN_SAVES_PATH_WORLD_FILE, buf, sizeof buf, &n) == KILN_OK ? std::string(buf, n) : "";
    return true;
}

bool g_client = false;

bool world_identity(std::string& key, std::string& save) {
    if (!g_client && world_guid(key, save)) return true;  // dedicated server: its save folder, as before
    return saves_world_guid(key, save);
}

std::atomic<bool> g_started{false}, g_closed{false};
double g_session_start = 0;

bool tracker_current(uint32_t session) {
    return !g_closed && g_started && g_origin_session.load() == session;
}

// A mod can spawn on a running world's first tick before this service's own Pre.
// Open that world's tracker exactly once, whichever entry reaches it first.
bool ensure_tracker() {
    if (g_closed) return false;
    if (g_started && tracker::opened()) return true;
    const auto session = g_origin_session.load();
    std::string key, save;
    if (!world_identity(key, save)) {
        key = "unknown-world";
        save = "";
        // expected for a new world (and a client's hosted world before its first save): the key follows at that save
        logi("kiln.spawn: no world save found yet; tracking under '%s' (the key changes once the world is saved)",
             key.c_str());
    }
    const std::filesystem::path file = u8p(path_of(KILN_PATH_DATA)) / "spawn" / (key + ".json");
    tracker::open(file, key, save);
    if (g_closed || g_origin_session.load() != session) return false;
    g_session_start = now_s();
    g_started = true;
    logi("kiln.spawn: world %s, sidecar %s (%zu tracked records)", key.c_str(), u8s(file).c_str(), tracker::count());
    return true;
}

// ---- templates ----
double g_templates_at = 0;

size_t load_templates() {
    std::vector<TemplateRow> rows;
    if (!game::templates(rows) || rows.empty()) return 0;
    const size_t n = catalog::merge_engine(rows);
    g_templates_at = now_s();
    return n;
}

// Templates registered at run time (kiln.gamedata clones) reach the engine's list after the catalog last read it. Reading it
// costs some milliseconds (over 100 ms for the 12,269 templates of 26430625), so a name that is nothing doesn't read it
// every time: at most once in 5 s.
bool templates_refresh_due() { return on_tick() && game::world_ready() && now_s() - g_templates_at > 5; }
void refresh_templates() {
    if (templates_refresh_due()) load_templates();
}

// ---- spawn core ----
struct Resolved {
    Guid guid;
    std::string name;
    uint32_t kind = 0;
};

// may_refresh false: the catalog only, never the engine's list (the Gate turn; review of G9)
KilnResult resolve_template(const KilnGuid* gp, KilnStr name, uint32_t flags, Resolved* out, bool may_refresh = true) {
    catalog::Entry e;
    if (gp) {
        std::memcpy(out->guid.b, gp->b, 16);
        if (catalog::get(out->guid, &e)) {
            out->name = e.name;
            out->kind = e.kind;
        }
        if (catalog::engine_loaded()) {
            // templates registered at run time (kiln.gamedata clones) reach the engine's map later: re-read it
            if (!catalog::engine_has(out->guid) && may_refresh) {
                refresh_templates();
                if (catalog::get(out->guid, &e)) {
                    out->name = e.name;
                    out->kind = e.kind;
                }
            }
            if (!catalog::engine_has(out->guid)) return KILN_ERR_NOT_FOUND;
        } else if (out->name.empty() && !(flags & KILN_SPAWN_ALLOW_UNKNOWN)) {
            return KILN_ERR_NOT_FOUND;
        }
        return KILN_OK;
    }
    if (!catalog::find(sv(name), &e)) {
        // Names the shipped catalog lacks may be loaded by the engine since the last read.
        if (!may_refresh) return KILN_ERR_NOT_FOUND;
        refresh_templates();
        if (!catalog::find(sv(name), &e)) return KILN_ERR_NOT_FOUND;
    }
    if (catalog::engine_loaded() && !catalog::engine_has(e.guid)) return KILN_ERR_NOT_FOUND;
    out->guid = e.guid;
    out->name = e.name;
    out->kind = e.kind;
    return KILN_OK;
}

// SpawnTime marker: ECS now (a multiple of the 16.67 ms tick period) plus 1..997 ns. Harmless to game logic and never
// produced by the game itself: within a session it proves an id still names the entity Kiln spawned. The save does
// not reliably keep SpawnTime (docs/re/spawn.md). Only eligible records can fall back to position.
// Only tracked spawns get this existing marker. NO_TRACK keeps its shipped ECS-now value: origin() requires a captured
// kiln.world generation for those spawns rather than changing timestamps used by game lifetime/decay logic.
int64_t spawn_marker(uint64_t serial) { return origin::marker(game::ecs_now(), serial); }

// ---- the loot node a spawn gets (loot_node.h; since 0.2.0-dev.33.17) ----
// The build's RandomLootContainer and SceneLootNodeId from kiln.types: resolved at ready (kiln.types loads after
// kiln.spawn) and, if it was not there yet, at the first spawn that needs it.
kspawn::loot::Layout g_loot;
std::atomic<int> g_loot_state{0};  // 0 not tried, 1 resolved, -1 this build has neither (said once)
kspawn::loot::Area g_loot_area;     // tick thread only (do_spawn's gate)
uint64_t g_loot_misses = 0;         // spawns of loot-rolling templates with no node near (logged at 1, 2, 4, ...)
void resolve_loot() {
    std::string why;
    if (kspawn::loot::resolve(types_api(), &g_loot, &why)) {
        g_loot_state.store(1, std::memory_order_release);
        logi("kiln.spawn: spawned creatures and chests get the loot node of the nearest loaded spawner or spawner-made "
             "creature, as the game's spawners give theirs (RandomLootContainer 0x%08x, %u bytes, parentNodeId +%lld; "
             "SceneLootNodeId 0x%08x)",
             g_loot.container_hash, g_loot.container_size, static_cast<long long>(g_loot.parent), g_loot.scene_hash);
    } else {
        const bool have_types = types_api() != nullptr;
        g_loot_state.store(have_types ? -1 : 0, std::memory_order_release);  // without kiln.types: try again later
        if (have_types) logw("kiln.spawn: spawned creatures get no loot node (their loot may be empty): %s", why.c_str());
    }
}

// The entities of the server world that carry component `hash` and lend a loot node (loot_node.h lent_node: a placed
// spawner's SceneLootNodeId, or the parentNodeId of what a spawner or creature made; never a chest's), with their
// position, into g_loot_area. false when kiln.world could not list them now (the area is then not kept).
bool loot_collect(const KilnWorldApi* w, uint32_t hash) {
    static std::vector<KilnEntity> ids(4096);
    uint32_t count = 0;
    KilnResult r = w->find(hash, ids.data(), static_cast<uint32_t>(ids.size()), &count);
    if (r == KILN_ERR_BUFFER_TOO_SMALL && count <= (1u << 22)) {
        ids.resize(count + 1024);
        r = w->find(hash, ids.data(), static_cast<uint32_t>(ids.size()), &count);
    }
    if (r == KILN_ERR_NOT_FOUND) return true;  // no such component type in this world: no nodes of that kind
    if (r != KILN_OK) return false;
    const bool scene_pass = hash == g_loot.scene_hash;
    for (uint32_t i = 0; i < count && i < ids.size(); ++i) {
        uint32_t ss = 0, cs = 0, sp = 0;
        const void* scene = w->component(ids[i], g_loot.scene_hash, &ss);
        if (!scene_pass && scene) continue;  // the SceneLootNodeId pass has it (lent only by a spawner)
        bool spawner = false;
        if (scene)
            for (uint32_t h : kspawn::loot::kSpawnerHashes) spawner = spawner || w->component(ids[i], h, &sp) != nullptr;
        const void* cont = scene ? nullptr : w->component(ids[i], g_loot.container_hash, &cs);
        const uint32_t node = kspawn::loot::lent_node(g_loot, scene, ss, cont, cs, spawner);
        KilnVec3 at{};
        if (!node || w->position(ids[i], &at) != KILN_OK) continue;
        g_loot_area.nodes.push_back({at.x, at.y, at.z, node});
    }
    return true;
}

// The loot node a natural spawn at `p` carries: that of the nearest loaded spawner or spawner-made creature
// (loot_node.h), 0 when none is within kRadius or kiln.world cannot list them. Tick thread, after do_spawn's gate.
uint32_t area_loot_node(const KilnVec3& p) {
    const KilnWorldApi* w = world_api();
    if (!w || !w->find || !w->component || !w->position) return 0;
    const uint32_t session = g_origin_session.load(std::memory_order_acquire);
    const double now = now_s();
    if (!g_loot_area.fresh(session, now)) {
        g_loot_area.begin(session, now);
        g_loot_area.valid = loot_collect(w, g_loot.scene_hash) && loot_collect(w, g_loot.container_hash);
    }
    return kspawn::loot::nearest(g_loot_area.nodes.data(), g_loot_area.nodes.size(), p.x, p.y, p.z, kspawn::loot::kRadius);
}

// A spawn of template `g` gets a loot node: its template rolls random loot, the build's layout is known, and the caller
// passed neither RandomLootContainer nor SceneLootNodeId (theirs wins).
bool wants_loot_node(const Guid& g, const KilnSpawnComponent* extra, uint32_t extra_count) {
    catalog::Entry e;
    if (!catalog::get(g, &e) || !e.random_loot) return false;
    if (g_loot_state.load(std::memory_order_acquire) == 0) resolve_loot();
    if (g_loot_state.load(std::memory_order_acquire) != 1) return false;
    return !kspawn::loot::caller_sets(g_loot, extra, extra_count);
}

// The record origin() checks (origin.h), made right after the create: defined below, next to the Gate's owner_info.
void remember(uint32_t id, int64_t spawn_time, bool own_marker, KilnOwner by, std::string_view mod, uint32_t flags,
              uint64_t serial);

// by: the owner the spawn is made for (spawn_by, the Gate's action); 0 when the call names none.
KilnResult do_spawn(const Resolved& t, const KilnVec3& p, float yaw_deg, int32_t level, uint32_t flags,
                    std::string_view tag, std::string_view origin, const SpawnComponent* pickup, KilnEntity* out,
                    const KilnSpawnComponent* extra = nullptr, uint32_t extra_count = 0, KilnOwner by = 0) {
    if (out) *out = 0;
    if (!g_ok) return KILN_ERR_UNAVAILABLE;
    if (const KilnResult gate = structural_call(pickup ? "spawn_item" : "spawn", pickup ? kKindSpawnItem : kKindSpawn); gate != KILN_OK) return gate;
    if (world_state() != KILN_SPAWN_WORLD_RUNNING) return KILN_ERR_UNAVAILABLE;
    if (!finite_pos(p) || !std::isfinite(yaw_deg) || level < 0 || level > 1000) return KILN_ERR_INVALID_ARGUMENT;
    if (extra_count > KILN_SPAWN_MAX_COMPONENTS || (extra_count && !extra)) return KILN_ERR_INVALID_ARGUMENT;
    for (uint32_t i = 0; i < extra_count; ++i) {
        if (!extra[i].hash || !extra[i].data || extra[i].size == 0 || extra[i].size > (1u << 20))
            return KILN_ERR_INVALID_ARGUMENT;
        if (extra[i].hash == kSpawnTime && !(flags & KILN_SPAWN_NO_TRACK)) return KILN_ERR_INVALID_ARGUMENT;
        for (uint32_t j = 0; j < i; ++j)
            if (extra[j].hash == extra[i].hash) return KILN_ERR_INVALID_ARGUMENT;  // one value per component
    }
    if (!ensure_tracker()) return KILN_ERR_UNAVAILABLE;

    WorldTransform xf{};
    xf.pos[0] = m_to_fixed(p.x);
    xf.pos[1] = m_to_fixed(p.y);
    xf.pos[2] = m_to_fixed(p.z);
    const double half = static_cast<double>(yaw_deg) * 3.14159265358979323846 / 360.0;
    xf.rot[0] = 0;
    xf.rot[1] = static_cast<float>(std::sin(half));
    xf.rot[2] = 0;
    xf.rot[3] = static_cast<float>(std::cos(half));
    xf.scale[0] = xf.scale[1] = xf.scale[2] = 1.0f;

    const bool track = !(flags & KILN_SPAWN_NO_TRACK);
    const uint64_t serial = track ? tracker::next_serial() : 0;
    int64_t spawn_time = track ? spawn_marker(serial) : game::ecs_now();
    uint32_t lvl = static_cast<uint32_t>(level);
    uint8_t dns = 0;

    // Kiln's own (at most 6: CurrentTransform, SpawnTime, OverrideLevel, DoNotSave, the pickup, the loot node), then the
    // caller's
    SpawnComponent comps[6 + KILN_SPAWN_MAX_COMPONENTS];
    size_t n = 0;
    comps[n++] = {kCurrentTransform, 0, &xf, sizeof xf};
    comps[n++] = {kSpawnTime, 0, &spawn_time, sizeof spawn_time};
    if (level > 0) comps[n++] = {kOverrideLevel, 0, &lvl, sizeof lvl};
    if (flags & KILN_SPAWN_TRANSIENT) comps[n++] = {kDoNotSave, 0, &dns, sizeof dns};
    if (pickup) comps[n++] = *pickup;  // the build's item pickup component (pickup.h)
    // A template that rolls random loot gets the loot node the game's spawners give theirs (loot_node.h): without one
    // its corpse or chest fills nothing (HadToRegister 12-18).
    uint8_t loot_buf[64];
    uint32_t loot_node = 0;
    if (!pickup && wants_loot_node(t.guid, extra, extra_count)) {
        loot_node = area_loot_node(p);
        if (loot_node) {
            kspawn::loot::fill(g_loot, loot_buf, loot_node);
            comps[n++] = {g_loot.container_hash, 0, loot_buf, g_loot.container_size};
        } else if (const uint64_t m = ++g_loot_misses; (m & (m - 1)) == 0) {
            if (g_loot_area.valid)
                logw("kiln.spawn: no loot node within %.0f m of (%.1f, %.1f, %.1f) for %s (no spawner or spawner-made "
                     "creature with one is loaded there): it spawns without one, as before 0.2.0-dev.33.17, and its loot "
                     "may be empty (%llu such spawns)",
                     kspawn::loot::kRadius, p.x, p.y, p.z, t.name.empty() ? t.guid.text().c_str() : t.name.c_str(),
                     static_cast<unsigned long long>(m));
            else  // kiln.world refused the read (e.g. a spawn inside a system-hook callback) or is not loaded
                logw("kiln.spawn: no loot node for %s at (%.1f, %.1f, %.1f): kiln.world could not list the loaded "
                     "spawners and creatures now (a spawn inside a system-hook callback?), so it spawns without one and its "
                     "loot may be empty (%llu such spawns)",
                     t.name.empty() ? t.guid.text().c_str() : t.name.c_str(), p.x, p.y, p.z,
                     static_cast<unsigned long long>(m));
        }
    }
    // Extra components (SpawnOptions.Components): one of Kiln's own hashes replaces Kiln's value, the rest append.
    for (uint32_t i = 0; i < extra_count; ++i) {
        SpawnComponent c{extra[i].hash, 0, extra[i].data, extra[i].size};
        size_t k = 0;
        while (k < n && comps[k].hash != c.hash) ++k;
        comps[k] = c;
        if (k == n) ++n;
    }

    // the SpawnTime the entity gets: Kiln's marker, or the caller's own (SpawnOptions.Components, NO_TRACK only)
    int64_t made_time = spawn_time;
    bool own_marker = track;
    for (size_t k = 0; k < n; ++k) {
        if (comps[k].hash != kSpawnTime || comps[k].data == &spawn_time) continue;
        own_marker = false;
        made_time = 0;
        if (comps[k].size == sizeof made_time) std::memcpy(&made_time, comps[k].data, sizeof made_time);
    }

    unsigned long fault = 0;
    const uint32_t id = game::create(t.guid, comps, n, &fault);
    if (fault) {
        logw("kiln.spawn: spawning %s faulted (0x%08lx); refused", t.name.c_str(), fault);
        return KILN_ERR_INTERNAL;
    }
    if (!id) {
        logw("kiln.spawn: the engine refused to spawn %s (%s); see the game's log line above", t.name.c_str(),
             t.guid.text().c_str());
        return KILN_ERR_INTERNAL;
    }
    remember(id, made_time, own_marker, by, origin, flags, track ? serial : 0);
    if (track) {
        tracker::Record r;
        r.serial = serial;
        r.entity = id;
        r.tmpl = t.guid;
        r.name = t.name;
        r.spawn_time = spawn_time;
        r.pos[0] = r.spawn_pos[0] = p.x;
        r.pos[1] = r.spawn_pos[1] = p.y;
        r.pos[2] = r.spawn_pos[2] = p.z;
        r.spawned_unix = static_cast<int64_t>(std::time(nullptr));
        r.flags = flags;
        r.tag = clip(tag, 63);
        r.origin = clip(origin, 63);
        r.live = true;
        tracker::add(std::move(r));
    }
    char loot_note[32] = "";
    if (loot_node) std::snprintf(loot_note, sizeof loot_note, " (loot node 0x%08x)", loot_node);
    logi("kiln.spawn: spawned %s as entity %u at (%.1f, %.1f, %.1f)%s%s%s%s", t.name.empty() ? t.guid.text().c_str() : t.name.c_str(),
         id, p.x, p.y, p.z, track ? "" : " (untracked)", (flags & KILN_SPAWN_TRANSIENT) ? " (transient)" : "",
         extra_count ? " (+components)" : "", loot_note);
    if (out) *out = id;
    return KILN_OK;
}

// ---- refresh: keep tracked records bound to live entities ----
double g_last_refresh = 0, g_last_full_scan = 0, g_last_pos_save = 0;
bool g_pos_dirty = false;

bool spawn_time_of(uint32_t id, int64_t* out) {
    void* data = nullptr;
    uint64_t size = 0;
    if (!game::component(id, kSpawnTime, &data, &size) || size != 8 || !data) return false;
    __try {
        *out = *static_cast<const int64_t*>(data);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Template flags from the catalog (KILN_TEMPLATE_FLAG_*), 0 if unknown.
uint32_t template_flags(const Guid& g) {
    catalog::Entry e;
    return catalog::get(g, &e) ? e.flags : 0;
}

// Rules (docs/kiln/services/spawn.md, "Tracking"):
//  - a live record whose entity disappears during the session is dropped: the game removed it (killed, collected,
//    despawned, culled) and the entity map is authoritative for the running world;
//  - after a restart records are re-found among entities of the same template that no other record holds: static
//    templates (props, pickups, other) at the exact saved position (0.3 m), villagers near the last known position
//    (8 m, nearest). A creature, including a placed pet or farm animal, requires its original marker;
//  - records that cannot come back (TRANSIENT, or a template carrying DoNotSave) are dropped once the world runs;
//  - other missing records are kept (cleanup drops them); a record missing for 3 whole sessions is dropped.
// A candidate carrying a SpawnTime that is not this record's marker is not ours (the game's own value, or another
// record's marker). A loaded entity can lack SpawnTime or receive the same new time as others in its batch.
bool foreign_marker(uint32_t id, const tracker::Record& r) {
    int64_t st = 0;
    return spawn_time_of(id, &st) && st != r.spawn_time;
}

// A placement helper looks static to kind_of, but a player's pet or farm animal can walk
// onto another's old position. Never use that position to authorize its removal by cleanup.
bool animal_name(std::string_view name) {
    constexpr std::string_view prefix = "placement_helper_";
    constexpr std::string_view alternate = "z_placement_helper_";
    const auto start = lower(name.substr(0, alternate.size()));
    return start.starts_with(prefix) || start == alternate || catalog::kind_of(name) == KILN_TEMPLATE_CREATURE;
}

// A sidecar can predate a template rename or come from a GUID-only spawn. Use the current
// family when known. Animal feeders and decorative enemy corpses have creature-like names.
bool needs_marker(const tracker::Record& r) {
    catalog::Entry current;
    if (catalog::get(r.tmpl, &current) && (current.flags & KILN_TEMPLATE_FLAG_FAMILY)) {
        const auto* types = kiln::game_enum::types(g_api);
        auto family = [&](const char* name) {
            return kiln::game_enum::value(types, "keen::ecs::TemplateFamily", name) == int64_t(current.family);
        };
        if (family("Animal")) return true;
        if (family("Container") || family("Prop")) return false;
    }
    return (r.name.empty() && current.name.empty()) || animal_name(r.name) || animal_name(current.name);
}

uint32_t refresh_impl(bool full_scan) {
    const auto session = g_origin_session.load();
    std::vector<tracker::Record> recs = tracker::snapshot();
    bool dirty = false;
    bool any_missing = false;
    std::set<uint32_t> held;
    std::vector<tracker::Record> kept;
    kept.reserve(recs.size());
    for (tracker::Record& r : recs) {
        if (!r.live) {
            any_missing = true;
            kept.push_back(std::move(r));
            continue;
        }
        // Existence through the engine's own lookup (GetEntityTransform); template and marker as identity checks.
        WorldTransform xf{};
        bool ok = game::transform(r.entity, &xf);
        if (ok && game::can_list_entities()) {
            Guid g;
            ok = game::entity_template(r.entity, &g) && g == r.tmpl;
        }
        int64_t st = 0;
        if (ok) {
            if (r.spawn_time && spawn_time_of(r.entity, &st)) ok = st == r.spawn_time;
            else if (needs_marker(r)) {
                // A read failure does not prove removal. Forget the id and require the original
                // marker on a later scan, just as for a record loaded from the sidecar.
                r.live = false;
                r.entity = 0;
                any_missing = true;
                kept.push_back(std::move(r));
                continue;
            }
        }
        if (!ok) {
            logi("kiln.spawn: tracked #%llu (%s, entity %u) is gone or no longer matches; record dropped",
                 static_cast<unsigned long long>(r.serial), r.name.c_str(), r.entity);
            dirty = true;
            continue;
        }
        double p[3];
        to_m(xf, p);
        if (dist2(p, r.pos) > 0.25) {
            std::memcpy(r.pos, p, sizeof p);
            g_pos_dirty = true;
        }
        held.insert(r.entity);
        kept.push_back(std::move(r));
    }
    recs = std::move(kept);
    const bool running = g_world_running.load() || world_state() == KILN_SPAWN_WORLD_RUNNING;
    if (any_missing && full_scan && running) {
        g_last_full_scan = now_s();
        std::vector<EntityRow> rows;
        if (game::entities(rows)) {
            std::map<Guid, std::vector<uint32_t>> by_tmpl;
            std::set<Guid> wanted;
            for (const tracker::Record& r : recs)
                if (!r.live) wanted.insert(r.tmpl);
            for (const EntityRow& e : rows)
                if (e.has_tmpl && wanted.count(e.tmpl) && !held.count(e.id) && e.id > 1023)
                    by_tmpl[e.tmpl].push_back(e.id);
            std::vector<tracker::Record> next;
            next.reserve(recs.size());
            for (tracker::Record& r : recs) {
                if (r.live) {
                    next.push_back(std::move(r));
                    continue;
                }
                uint32_t match = 0;
                const char* how = "";
                auto it = by_tmpl.find(r.tmpl);
                if (it != by_tmpl.end()) {
                    bool ambiguous = false;
                    for (uint32_t id : it->second) {
                        int64_t st = 0;
                        if (r.spawn_time && !held.count(id) && spawn_time_of(id, &st) && st == r.spawn_time) {
                            if (match && match != id) {
                                ambiguous = true;
                                match = 0;
                                break;
                            }
                            match = id;
                            how = "spawn-time marker";
                        }
                    }
                    if (!match && !ambiguous && !needs_marker(r)) {
                        const uint32_t kind = catalog::kind_of(r.name);
                        const bool moves = kind == KILN_TEMPLATE_NPC;
                        const double radius = moves ? 8.0 : 0.3;
                        double best = radius * radius;
                        for (uint32_t id : it->second) {
                            WorldTransform xf{};
                            if (held.count(id) || !game::transform(id, &xf) || foreign_marker(id, r)) continue;
                            double p[3];
                            to_m(xf, p);
                            const double d = dist2(p, r.pos);
                            if (d <= best) best = d, match = id, how = moves ? "template + nearest position" : "template + exact position";
                        }
                    }
                }
                if (match) {
                    r.entity = match;
                    r.live = true;
                    r.missed_sessions = 0;
                    held.insert(match);
                    WorldTransform xf{};
                    if (game::transform(match, &xf)) to_m(xf, r.pos);
                    dirty = true;
                    logi("kiln.spawn: re-found tracked #%llu (%s) as entity %u by %s",
                         static_cast<unsigned long long>(r.serial), r.name.c_str(), match, how);
                    next.push_back(std::move(r));
                    continue;
                }
                const uint32_t tf = template_flags(r.tmpl);
                if ((r.flags & KILN_SPAWN_TRANSIENT) || (tf & KILN_TEMPLATE_FLAG_DO_NOT_SAVE)) {
                    logi("kiln.spawn: tracked #%llu (%s) is not in the world: %s; record dropped",
                         static_cast<unsigned long long>(r.serial), r.name.c_str(),
                         (r.flags & KILN_SPAWN_TRANSIENT) ? "spawned transient (DoNotSave)" : "its template is never saved (DoNotSave)");
                    dirty = true;
                    continue;
                }
                if (!r.counted && now_s() - g_session_start > 600) {
                    r.counted = true;
                    ++r.missed_sessions;
                    dirty = true;
                    if (r.missed_sessions >= 3) {
                        logi("kiln.spawn: tracked #%llu (%s) was not found in 3 sessions; record dropped",
                             static_cast<unsigned long long>(r.serial), r.name.c_str());
                        continue;
                    }
                }
                next.push_back(std::move(r));
            }
            recs = std::move(next);
        }
    }
    uint32_t live = 0;
    for (const tracker::Record& r : recs) live += r.live ? 1 : 0;
    const bool pos_save = g_pos_dirty && now_s() - g_last_pos_save > 10;
    if (pos_save) {
        g_last_pos_save = now_s();
        g_pos_dirty = false;
    }
    if (!tracker_current(session)) return 0;
    tracker::replace(std::move(recs), dirty || pos_save);
    return live;
}

// ---- Pre maintenance ----

void KILN_CALL on_game_log(int32_t, KilnStr text, void*) {
    if (sv(text).find("Switching state from LoadEcsScene to Run") != std::string_view::npos) {
        g_world_running.store(true);
        g_run_pending.store(true);
    }
}

// ---- slow ticks (0.2.0-dev.29.17) ----
// tick-stats.jsonl names service:kiln-spawn.dll when its Pre holds the world up (2.3 s once, a player's world at its first
// save), not the part. pre_impl marks its parts; a Pre over 100 ms gives one line naming those over 1 ms, at most one
// line a minute (the ones in between are counted).
struct PrePart {
    const char* name;
    double ms;
};
PrePart g_parts[12];
int g_nparts = 0;
double g_part_at = 0, g_pre_at = 0, g_slow_told = -1e9;
uint64_t g_slow_skipped = 0;

void part(const char* name) {
    const double t = now_s();
    if (g_nparts < 12) g_parts[g_nparts++] = {name, (t - g_part_at) * 1000.0};
    g_part_at = t;
}

void report_slow_pre() {
    const double t = now_s();
    const double total = (t - g_pre_at) * 1000.0;
    if (total < 100.0) return;
    if (t - g_slow_told < 60) {
        ++g_slow_skipped;
        return;
    }
    g_slow_told = t;
    std::string list;
    double sum = 0;
    char b[96];
    for (int i = 0; i < g_nparts; ++i) {
        sum += g_parts[i].ms;
        if (g_parts[i].ms < 1.0) continue;
        std::snprintf(b, sizeof b, "%s%s %.0f ms", list.empty() ? "" : ", ", g_parts[i].name, g_parts[i].ms);
        list += b;
    }
    if (total - sum >= 1.0) {
        std::snprintf(b, sizeof b, "%sother %.0f ms", list.empty() ? "" : ", ", total - sum);
        list += b;
    }
    std::string more;
    if (g_slow_skipped) {
        std::snprintf(b, sizeof b, "; %llu more slow step(s) since the last line", static_cast<unsigned long long>(g_slow_skipped));
        more = b;
    }
    g_slow_skipped = 0;
    logw("slow tick: kiln.spawn's Pre took %.0f ms (%s)%s", total, list.empty() ? "no single part over 1 ms" : list.c_str(), more.c_str());
}

void on_slow_disk(const char* what, double ms) {
    static std::mutex mu;
    static double last = -1e9;
    {
        std::lock_guard lock(mu);
        const double t = now_s();
        if (t - last < 60) return;
        last = t;
    }
    logi("kiln.spawn: disk: %s took %.0f ms on the tracker's own thread (the disk is slow; the game did not wait)", what, ms);
}

uint64_t g_steps = 0;
double g_next_templates = 0;
int g_template_tries = 0;

void pre_impl() {
    ++g_steps;
    if (g_closed) return;
    ++g_world_steps;
    if (!game::world_ready()) return;
    const double t = now_s();
    if (!g_started) {
        if (!ensure_tracker()) return;
        part("opening the sidecar");
        std::vector<EntityRow> rows;
        const bool ent = game::entities(rows);
        size_t with_tmpl = 0;
        for (const EntityRow& e : rows) with_tmpl += e.has_tmpl ? 1 : 0;
        logi("kiln.spawn: entity map %s (%zu entities, %zu with a template; %s)", ent ? "readable" : "UNREADABLE",
             rows.size(), with_tmpl, game::entity_map_stats().c_str());
        part("the first entity scan");
    }
    if (g_steps == 250 || g_steps == 2500) {
        const double t0 = now_s();
        std::vector<EntityRow> rows;
        game::entities(rows);
        logi("kiln.spawn: entity map at step %llu: %s; full scan %.2f ms", static_cast<unsigned long long>(g_steps),
             game::entity_map_stats().c_str(), (now_s() - t0) * 1000.0);
        part("an entity scan");
    }
    if (g_template_tries < 30 && t >= g_next_templates && !catalog::engine_loaded()) {
        ++g_template_tries;
        g_next_templates = t + 2;
        const size_t n = load_templates();
        if (n) logi("kiln.spawn: %zu engine templates loaded; catalog %zu entries", n, catalog::count());
        else if (g_template_tries == 30) logw("kiln.spawn: the engine's template list stayed unreadable; names come from the shipped catalog only");
        part("the engine's templates");
    }
    if (g_run_pending.exchange(false)) {
        const uint32_t live = refresh_impl(true);
        logi("kiln.spawn: world is running (%s); %u of %zu tracked records live", game::entity_map_stats().c_str(), live,
             tracker::count());
        g_last_refresh = t;
        g_session_start = t;  // re-find early and often from here on
        part("re-finding tracked entities");
    }
    if (!g_world_running.load() && world_state() == KILN_SPAWN_WORLD_RUNNING) {
        g_world_running.store(true);
        g_run_pending.store(true);
        logw("kiln.spawn: no \"LoadEcsScene to Run\" line seen; assuming the world runs");
    }
    if (g_steps % 750 == 0 && tracker::world_key() == "unknown-world") {  // the world got its first save meanwhile?
        std::string key, save;
        if (world_identity(key, save)) {
            const std::filesystem::path file = u8p(path_of(KILN_PATH_DATA)) / "spawn" / (key + ".json");
            tracker::rekey(file, key, save);  // the file work is on the tracker's own thread (0.2.0-dev.29.17)
            logi("kiln.spawn: world saved for the first time: sidecar is now %s", u8s(file).c_str());
        }
        part("the world's first save (sidecar key)");
    }
    if (t - g_last_refresh >= 5) {
        g_last_refresh = t;
        const bool early = t - g_session_start < 600;
        const bool scan = early ? t - g_last_full_scan >= 10 : t - g_last_full_scan >= 120;
        refresh_impl(scan);
        part(scan ? "the tracked entities' refresh (full scan)" : "the tracked entities' refresh");
    }
}

void attach_world_state();  // the Gate's worldState hub (below the table)
void gate_spawn_pump();     // the Gate's spawns waiting for the engine's template list (below the table)
void gate_spawn_drop(const char* why);
void sweep_origins();       // origin records of entities gone (below the table)
void drain_spawn_owners();  // Pre event emission and tag verification for game-spawned entities

void KILN_CALL on_pre(const KilnTickInfo* tick, void*) {
    if (tick && (tick->step & 63) == 0) attach_world_state();
    g_pre_at = g_part_at = now_s();
    g_nparts = 0;
    guarded("tick", [] { return pre_impl(), KILN_OK; });
    guarded("spawn ownership", [] { return drain_spawn_owners(), KILN_OK; });
    guarded("the Gate's waiting spawns", [] { return gate_spawn_pump(), KILN_OK; });
    guarded("origin records", [] { return sweep_origins(), KILN_OK; });
    report_slow_pre();
}

// ---- world sessions ----
// A game client hosts one world after another. When the game closes the server world the tracker is saved; the next
// server world opens its own sidecar (by its world GUID) at its first step and re-finds its records from there.
void drop_world(const char* why) {
    g_started = false;
    g_world_steps = 0;
    if (tracker::opened()) tracker::save_now();
    g_world_running.store(false);
    g_run_pending.store(false);
    logi("kiln.spawn: server world closed (%s); sidecar %s saved", why, tracker::world_key().c_str());
}

// At the process's exit: the sidecar's last write (the world's close queued it) reaches the disk (on_unload's limit is 3 s).
void KILN_CALL on_unload(void*) { tracker::flush(2000); }

// Every service's kiln_plugin_main has run: kiln-time.dll (loaded after kiln-spawn.dll) publishes the Gate's worldState
// hub, so the spawn and destroy actions are served from the first step, not from the 64th (review of G9).
// The build's item pickup component (pickup.h: DynamicRuntimePickupItem since 27054986, PickupItem before), from
// kiln.types; resolved at ready (kiln.types loads after kiln.spawn) and, if it was not there yet, at the first item spawn.
kspawn::pickup::Layout g_pickup;
std::atomic<int> g_pickup_state{0};  // 0 not tried, 1 resolved, -1 this build has none (said once)
std::string g_pickup_why;
void resolve_pickup() {
    const KilnTypesApi* t = static_cast<const KilnTypesApi*>(
        g_api->service(KilnStr{KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1}, KILN_TYPES_VERSION));
    if (t && t->header.size < offsetof(KilnTypesApi, type_field) + sizeof(t->type_field)) t = nullptr;
    g_pickup_why.clear();
    if (kspawn::pickup::resolve(t, &g_pickup, &g_pickup_why)) {
        g_pickup_state.store(1, std::memory_order_release);
        logi("kiln.spawn: item pickups spawn with %s (%u bytes: itemId +%lld, pickupAmount +%lld, level %s)", g_pickup.name.c_str(),
             g_pickup.size, static_cast<long long>(g_pickup.item_id), static_cast<long long>(g_pickup.amount),
             g_pickup.level >= 0 ? (std::string("+") + std::to_string(g_pickup.level) + " (" + std::to_string(g_pickup.level_size) +
                                    " bytes)").c_str() : "none");
    } else {
        g_pickup_state.store(t ? -1 : 0, std::memory_order_release);  // without kiln.types: try again later
        if (t) logw("kiln.spawn: item pickups are unavailable: %s", g_pickup_why.c_str());
    }
}
void KILN_CALL on_ready(void*) {
    if (!kiln::gate::functions::bound()) kiln::gate::functions::bind_from(g_api);
    attach_world_state();
    resolve_pickup();
    resolve_loot();
}

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (ev->kind != KILN_WORLD_SERVER) return;
    if (ev->event == KILN_WORLD_STOPPING) g_closed = true;
    // origin records belong to one server world: ids start again in the next one (origin.h)
    if (ev->event == KILN_WORLD_STOPPING || ev->event == KILN_WORLD_STARTED) {
        const uint32_t sess = ev->event == KILN_WORLD_STARTED ? (ev->session ? ev->session : 1) : 0;
        g_origin_session.store(sess, std::memory_order_release);
        g_origins.clear();
        g_spawn_owners.reset(sess);
        g_last_owner_sweep = 0;
    }
    if (ev->event == KILN_WORLD_STOPPING) {
        gate_spawn_drop("the server world closed before the spawn ran");
        drop_world("the game is closing it");
    } else if (ev->event == KILN_WORLD_STARTED) {
        if (ev->session > 1 && !g_closed) {
            gate_spawn_drop("a new server world started before the spawn ran");
            drop_world("a new server world started");
        }
        g_closed = false;
    }
}

// ---- table ----
KilnResult i_spawn(const KilnSpawnRequest* req, KilnEntity* out, bool may_refresh = true, KilnOwner by = 0) {
    if (out) *out = 0;
    if (!req || req->size < KILN_SPAWN_REQUEST_V1_SIZE) return KILN_ERR_INVALID_ARGUMENT;
    const bool has_extra = req->size >= offsetof(KilnSpawnRequest, reserved) + sizeof(req->reserved);
    const KilnSpawnComponent* extra = has_extra ? req->components : nullptr;
    const uint32_t extra_count = has_extra ? req->component_count : 0;
    if (!g_ok) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    Guid g;
    std::memcpy(g.b, req->template_guid.b, 16);
    Resolved t;
    const KilnResult rc = resolve_template(g.zero() ? nullptr : &req->template_guid, req->template_name, req->flags, &t, may_refresh);
    if (rc != KILN_OK) {
        const std::string what = g.zero() ? std::string(sv(req->template_name)) : g.text();
        logw("kiln.spawn: unknown template '%s'", what.c_str());
        return rc;
    }
    return do_spawn(t, req->position, req->yaw_degrees, req->level, req->flags, sv(req->tag), sv(req->origin), nullptr,
                    out, extra, extra_count, by);
}

KilnResult i_spawn_item(uint32_t item_id, uint32_t amount, KilnVec3 position, int32_t level, uint32_t flags,
                                  KilnStr tag, KilnStr origin, KilnEntity* out, KilnOwner by = 0, int32_t rarity = -1) {
    if (out) *out = 0;
    if (!g_ok) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (item_id == 0 || amount == 0 || amount > 65535) return KILN_ERR_INVALID_ARGUMENT;
    Resolved t;
    catalog::Entry e;
    if (catalog::find(kPickupName, &e)) {
        t.guid = e.guid;
        t.name = e.name;
    } else {
        Guid::parse(kPickupGuid, &t.guid);
        t.name = kPickupName;
    }
    if (catalog::engine_loaded() && !catalog::engine_has(t.guid)) {
        logw("kiln.spawn: the generic pickup template is not loaded on this build");
        return KILN_ERR_UNAVAILABLE;
    }
    t.kind = KILN_TEMPLATE_PICKUP;
    if (g_pickup_state.load(std::memory_order_acquire) == 0) resolve_pickup();
    if (g_pickup_state.load(std::memory_order_acquire) != 1) return KILN_ERR_UNAVAILABLE;
    uint8_t data[64];
    if (rarity >= 0 && g_pickup.rarity < 0) {
        logw("kiln.spawn: spawn_item_ex unavailable: this build's reflected pickup has no rarity byte");
        return KILN_ERR_UNAVAILABLE;
    }
    kspawn::pickup::fill(g_pickup, data, item_id, amount, level);
    if (rarity >= 0) data[g_pickup.rarity] = static_cast<uint8_t>(rarity);
    const SpawnComponent pi{g_pickup.hash, 0, data, g_pickup.size};
    std::string tg(sv(tag));
    if (tg.empty()) tg = "item";
    return do_spawn(t, position, 0.0f, 0, flags, tg, sv(origin), &pi, out, nullptr, 0, by);
}

KilnResult i_destroy(KilnEntity entity) {
    if (!g_ok) return KILN_ERR_UNAVAILABLE;
    if (const KilnResult gate = structural_call("destroy", kKindDestroy); gate != KILN_OK) return gate;
    if (entity >= 1 && entity <= 1023) return KILN_ERR_INVALID_ARGUMENT;
    if (!game::can_destroy()) return KILN_ERR_UNAVAILABLE;
    unsigned long fault = 0;
    const bool ok = game::destroy(entity, &fault);
    if (fault) {
        logw("kiln.spawn: destroying entity %u faulted (0x%08lx)", entity, fault);
        return KILN_ERR_INTERNAL;
    }
    if (!ok) return KILN_ERR_NOT_FOUND;
    g_origins.drop(entity);
    const bool tracked = tracker::remove_entity(entity);
    logi("kiln.spawn: destroyed entity %u%s", entity, tracked ? " (tracked record dropped)" : "");
    return KILN_OK;
}

KilnResult i_entity_info(KilnEntity entity, KilnEntitySnapshot* out) {
    if (!out || out->size < sizeof(KilnEntitySnapshot)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_ok) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    WorldTransform xf{};
    Guid g;
    uint32_t parent = 0;
    const bool has_t = game::entity_template(entity, &g, &parent);
    out->parent = parent;
    const bool has_x = game::transform(entity, &xf);
    if (!has_t && !has_x) return KILN_ERR_NOT_FOUND;
    if (has_t) {
        out->has_template = 1;
        std::memcpy(out->template_guid.b, g.b, 16);
    }
    if (has_x) {
        out->position = {fixed_to_m(xf.pos[0]), fixed_to_m(xf.pos[1]), fixed_to_m(xf.pos[2])};
        std::memcpy(out->rotation, xf.rot, sizeof out->rotation);
        out->yaw_degrees = static_cast<float>(2.0 * std::atan2(xf.rot[1], xf.rot[3]) * 180.0 / 3.14159265358979323846);
    }
    tracker::Record r;
    if (tracker::find_live(entity, &r)) {
        out->tracked = 1;
        out->serial = r.serial;
    }
    int64_t st = 0;
    if (spawn_time_of(entity, &st)) {
        out->spawn_time = st;
        out->has_spawn_time = 1;
    }
    return KILN_OK;
}

KilnResult i_find(const KilnGuid* guid, KilnStr name_filter, KilnVec3 center, double radius, KilnEntity* out,
                            size_t capacity, size_t* count) {
    if (count) *count = 0;
    if (!g_ok) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!game::can_list_entities()) return KILN_ERR_UNAVAILABLE;
    if (radius > 0 && !finite_pos(center)) return KILN_ERR_INVALID_ARGUMENT;
    Guid want;
    const bool by_guid = guid && (std::memcpy(want.b, guid->b, 16), !want.zero());
    std::set<Guid> names;
    const std::string filter = lower(sv(name_filter));
    if (!by_guid && !filter.empty()) {
        if (!catalog::engine_loaded()) load_templates();
        for (const Guid& g : catalog::match_names(filter)) names.insert(g);
    }
    std::vector<std::pair<double, uint32_t>> hits;
    const double c[3] = {center.x, center.y, center.z};
    const auto add_hit = [&](uint32_t id) {
        double d = 0;
        if (radius > 0) {
            WorldTransform xf{};
            if (!game::transform(id, &xf)) return;
            double p[3];
            to_m(xf, p);
            d = dist2(p, c);
            if (d > radius * radius) return;
        }
        hits.emplace_back(d, id);
    };
    if (by_guid) {
        std::vector<uint32_t> ids;
        if (!game::entities_by_template(want, ids)) return KILN_ERR_UNAVAILABLE;
        for (uint32_t id : ids) add_hit(id);
    } else {
        std::vector<EntityRow> rows;
        if (!game::entities(rows)) return KILN_ERR_UNAVAILABLE;
        for (const EntityRow& e : rows) {
            if (!filter.empty() && !(e.has_tmpl && names.count(e.tmpl))) continue;
            add_hit(e.id);
        }
    }
    std::sort(hits.begin(), hits.end());
    if (count) *count = hits.size();
    for (size_t i = 0; i < hits.size() && i < capacity && out; ++i) out[i] = hits[i].second;
    return KILN_OK;
}

// A caller built before 0.2.0-dev.32.18 passes KILN_TEMPLATE_INFO_V1_SIZE: only those bytes are written, and
// KILN_TEMPLATE_FLAG_FAMILY is left out with the family it describes.
void fill_template(const catalog::Entry& e, KilnTemplateInfo* out) {
    const uint32_t size = out->size;
    const bool full = size >= sizeof(KilnTemplateInfo);
    std::memset(out, 0, full ? sizeof *out : KILN_TEMPLATE_INFO_V1_SIZE);
    out->size = size;
    out->kind = e.kind;
    std::memcpy(out->guid.b, e.guid.b, 16);
    copy_c(out->name, sizeof out->name, e.name);
    copy_c(out->display, sizeof out->display, e.display);
    out->source = e.source;
    out->flags = full ? e.flags : e.flags & ~static_cast<uint32_t>(KILN_TEMPLATE_FLAG_FAMILY);
    if (full) out->family = (e.flags & KILN_TEMPLATE_FLAG_FAMILY) ? e.family : 0;
}

KilnResult KILN_CALL t_template_find(KilnStr name, KilnTemplateInfo* out) {
    if (!out || out->size < KILN_TEMPLATE_INFO_V1_SIZE) return KILN_ERR_INVALID_ARGUMENT;
    catalog::Entry e;
    if (!catalog::find(sv(name), &e)) {
        refresh_templates();
        if (!catalog::find(sv(name), &e)) return KILN_ERR_NOT_FOUND;
    }
    fill_template(e, out);
    return KILN_OK;
}

KilnResult KILN_CALL t_template_get(const KilnGuid* guid, KilnTemplateInfo* out) {
    if (!guid || !out || out->size < KILN_TEMPLATE_INFO_V1_SIZE) return KILN_ERR_INVALID_ARGUMENT;
    Guid g;
    std::memcpy(g.b, guid->b, 16);
    catalog::Entry e;
    if (!catalog::get(g, &e)) {
        refresh_templates();
        if (!catalog::get(g, &e)) return KILN_ERR_NOT_FOUND;
    }
    fill_template(e, out);
    return KILN_OK;
}

size_t KILN_CALL t_template_count() { return catalog::count(); }

KilnResult KILN_CALL t_template_at(size_t index, KilnTemplateInfo* out) {
    if (!out || out->size < KILN_TEMPLATE_INFO_V1_SIZE) return KILN_ERR_INVALID_ARGUMENT;
    catalog::Entry e;
    if (!catalog::at(index, &e)) return KILN_ERR_NOT_FOUND;
    fill_template(e, out);
    return KILN_OK;
}

size_t KILN_CALL t_tracked_count() { return tracker::count(); }

KilnResult KILN_CALL t_tracked_at(size_t index, KilnTrackedEntity* out) {
    if (!out || out->size < sizeof(KilnTrackedEntity)) return KILN_ERR_INVALID_ARGUMENT;
    tracker::Record r;
    if (!tracker::at(index, &r)) return KILN_ERR_NOT_FOUND;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->entity = r.live ? r.entity : 0;
    out->serial = r.serial;
    std::memcpy(out->template_guid.b, r.tmpl.b, 16);
    out->position = {r.pos[0], r.pos[1], r.pos[2]};
    out->spawn_position = {r.spawn_pos[0], r.spawn_pos[1], r.spawn_pos[2]};
    out->spawned_unix = r.spawned_unix;
    out->state = r.live ? KILN_TRACKED_LIVE : KILN_TRACKED_MISSING;
    out->flags = r.flags;
    copy_c(out->tag, sizeof out->tag, r.tag);
    copy_c(out->origin, sizeof out->origin, r.origin);
    copy_c(out->name, sizeof out->name, r.name);
    return KILN_OK;
}

KilnResult i_cleanup(KilnStr tag, KilnStr origin, KilnSpawnCleanup* out) {
    if (out && out->size < sizeof(KilnSpawnCleanup)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_ok) return KILN_ERR_UNAVAILABLE;
    if (const KilnResult gate = structural_call("cleanup", kKindCleanup); gate != KILN_OK) return gate;
    // Between worlds the previous tracker can still be open and ids may already have been reused.
    const auto session = g_origin_session.load();
    if (!g_started || world_state() != KILN_SPAWN_WORLD_RUNNING || !tracker::opened()) return KILN_ERR_UNAVAILABLE;
    refresh_impl(true);
    if (!tracker_current(session)) return KILN_ERR_UNAVAILABLE;
    const std::string want_tag(sv(tag)), want_origin(sv(origin));
    std::vector<tracker::Record> recs = tracker::snapshot(), keep;
    uint32_t destroyed = 0, missing = 0, kept = 0;
    for (tracker::Record& r : recs) {
        const bool match = (want_tag.empty() || r.tag == want_tag) && (want_origin.empty() || r.origin == want_origin);
        if (!match) {
            ++kept;
            keep.push_back(std::move(r));
            continue;
        }
        if (!r.live) {
            ++missing;
            continue;
        }
        unsigned long fault = 0;
        if (!tracker_current(session)) return KILN_ERR_UNAVAILABLE;
        if (game::destroy(r.entity, &fault)) {
            g_origins.drop(r.entity);
            ++destroyed;
        } else if (fault) {
            logw("kiln.spawn: cleanup: destroying entity %u faulted (0x%08lx); record kept", r.entity, fault);
            ++kept;
            keep.push_back(std::move(r));
        } else {
            ++missing;
        }
    }
    if (!tracker_current(session)) return KILN_ERR_UNAVAILABLE;
    tracker::replace(std::move(keep), true);
    logi("kiln.spawn: cleanup (tag '%s', origin '%s'): %u destroyed, %u missing dropped, %u kept", want_tag.c_str(),
         want_origin.c_str(), destroyed, missing, kept);
    if (out) {
        out->destroyed = destroyed;
        out->missing = missing;
        out->kept = kept;
    }
    return KILN_OK;
}

KilnResult i_refresh(uint32_t* live) {
    if (live) *live = 0;
    if (!g_ok) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    const auto session = g_origin_session.load();
    if (!g_started || !game::world_ready() || !tracker::opened()) return KILN_ERR_UNAVAILABLE;
    const uint32_t n = refresh_impl(true);
    if (!tracker_current(session)) return KILN_ERR_UNAVAILABLE;
    if (live) *live = n;
    return KILN_OK;
}

KilnResult KILN_CALL t_world_key(char* buffer, size_t capacity, size_t* out_len) {
    const std::string k = tracker::world_key();
    if (out_len) *out_len = k.size();
    if (k.empty()) return KILN_ERR_UNAVAILABLE;
    if (!buffer || capacity < k.size() + 1) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buffer, k.data(), k.size());
    buffer[k.size()] = 0;
    return KILN_OK;
}

// ---- the Gate (lane G9, docs/kiln/services/worldstate.md): worldState's spawn and destroy actions ----
// kiln.spawn serves them as a part of the worldState kind (kiln-time.dll's hub, found lazily). Kiln.Gate's
// Gate.Act(WorldState.Spawn(...)) runs here at the Gate turn; the old members (spawn, spawn_item, destroy, cleanup and
// their *_by forms with the caller's owner) keep running at once and are noted: counted per (action, mod) in the Gate's
// records and Conflicts, never journaled or reverted (an action is one-time, DESIGN 1.4; lane G10's freeze rule).
std::atomic<const KilnWorldStateApi*> g_ws{nullptr};
std::atomic<uint32_t> g_ws_spawn{0}, g_ws_destroy{0};
const KilnGateInternalApi* g_gate = nullptr;  // kiln.internal.gate: owner_info names the asking mod (the record's origin)

std::string entity_key(KilnEntity e) { return "e:" + std::to_string(e); }

// ---- origin records (origin.h; kiln_spawn.h origin()) ----
void remember(uint32_t id, int64_t spawn_time, bool own_marker, KilnOwner by, std::string_view mod, uint32_t flags,
              uint64_t serial) {
    try {
        origin::Record r;
        r.entity = id;
        uint32_t session = g_origin_session.load(std::memory_order_acquire);
        if (!session) {  // no world event seen yet (an older core): this world is the first
            session = 1;
            g_origin_session.store(session, std::memory_order_release);
        }
        r.session = session;
        r.spawn_time = spawn_time;
        r.own_marker = own_marker;
        r.owner = by;
        r.flags = flags;
        r.stamp = kiln::entitystamp::spawn(true, spawn_time, serial);
        r.made_at = now_s();
        std::string m(mod);
        if (m.empty() && by) {  // a spawn_by / Gate call that named no mod: its owner's (the tick thread: a lookup is fine)
            const KilnGateInternalApi* gate = g_gate ? g_gate : static_cast<const KilnGateInternalApi*>(g_api->service(
                KilnStr{KILN_GATE_INTERNAL_SERVICE, sizeof(KILN_GATE_INTERNAL_SERVICE) - 1}, KILN_GATE_INTERNAL_VERSION));
            KilnGateOwnerInfo info{};
            info.size = sizeof info;
            if (gate && gate->owner_info && gate->owner_info(by, &info) == KILN_OK) m.assign(info.mod, strnlen(info.mod, sizeof info.mod));
        }
        origin::set_mod(&r, m.data(), m.size());
        const KilnWorldApi* w = world_reads();
        if (w) {  // the engine's generation of the id now, while it is surely this entity
            KilnObjectRef ref{};
            ref.size = sizeof ref;
            if (w->entity_open(g_owner, 0, KILN_WORLD_SERVER, 0, id, &ref) == KILN_OK) {
                r.has_ref = true;
                r.generation = ref.generation;
                r.world_session = ref.session;
            }
        }
        g_origins.add(r);
        if (!g_origin_told.exchange(true))
            logi("kiln.spawn: every entity it makes is recorded with its mod for origin() (Items received's source origin); "
                 "entity checks %s",
                 w ? "on (kiln.world's entity reads)" : "OFF: kiln.world's entity reads are off on this build, origin() answers unchecked");
    } catch (...) {
        // the spawn happened; only its record is missing (origin() answers none for it)
    }
}

// What kiln.world says about the record's entity now (any thread). Unreadable twice: unreadable.
origin::Now read_now(const origin::Record& r) {
    origin::Now n;
    const KilnWorldApi* w = world_reads(/*may_lookup=*/false);
    if (!w) return n;  // Unavailable
    for (int attempt = 0; attempt < 2; ++attempt) {
        KilnObjectRef ref{};
        ref.size = sizeof ref;
        KilnResult rc = w->entity_open(g_owner, 0, KILN_WORLD_SERVER, r.has_ref ? r.world_session : 0, r.entity, &ref);
        if (rc == KILN_ERR_NOT_FOUND) return n.status = origin::Now::Absent, n;
        if (rc == KILN_ECS_ERR_STALE) return n.status = origin::Now::Stale, n;
        if (rc == KILN_ERR_UNAVAILABLE) return n.status = origin::Now::Unavailable, n;
        if (rc != KILN_OK) {
            n.status = origin::Now::Unreadable;
            continue;
        }
        int64_t st = 0;
        uint32_t required = 0;
        rc = w->ecs_snapshot(g_owner, &ref, kSpawnTime, &st, sizeof st, &required);
        if (rc == KILN_OK && required == sizeof st) {
            n.status = origin::Now::Alive;
            n.generation = ref.generation;
            n.has_spawn_time = true;
            n.spawn_time = st;
            return n;
        }
        if (rc == KILN_ERR_NOT_FOUND) {  // no SpawnTime (a save-loaded entity), or the entity went: not the record's
            n.status = origin::Now::Alive;
            n.generation = ref.generation;
            return n;
        }
        if (rc == KILN_ECS_ERR_STALE) return n.status = origin::Now::Stale, n;
        if (rc == KILN_ERR_UNAVAILABLE) return n.status = origin::Now::Unavailable, n;
        n.status = origin::Now::Unreadable;
    }
    return n;
}

KilnResult i_origin(KilnEntity entity, KilnSpawnOrigin* out) {
    if (!out || out->size < sizeof(KilnSpawnOrigin)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->state = KILN_SPAWN_ORIGIN_NONE;
    origin::Record r;
    if (!g_origins.find(entity, g_origin_session.load(std::memory_order_acquire), &r)) return KILN_ERR_NOT_FOUND;
    switch (origin::check(r, read_now(r))) {
        case origin::Verdict::Spawned:
            // A reset, destroy, eviction or same-id spawn can invalidate the copied record while the reads run.
            // Never publish that old maker; in particular, do not drop a replacement record here.
            if (g_origin_session.load(std::memory_order_acquire) != r.session || !g_origins.current(r)) {
                out->state = KILN_SPAWN_ORIGIN_GONE;
                return KILN_ERR_NOT_FOUND;
            }
            out->state = KILN_SPAWN_ORIGIN_SPAWNED;
            out->owner = r.owner;
            out->stamp = r.stamp;
            out->flags = r.flags;
            std::memcpy(out->mod, r.mod, sizeof out->mod);
            out->mod[sizeof out->mod - 1] = 0;
            return KILN_OK;
        case origin::Verdict::Gone:
            g_origins.drop_if(entity, r.seq);  // a record made since it was copied out stays
            out->state = KILN_SPAWN_ORIGIN_GONE;
            return KILN_ERR_NOT_FOUND;
        case origin::Verdict::Unchecked:
            break;
    }
    out->state = KILN_SPAWN_ORIGIN_UNCHECKED;
    return KILN_ERR_UNAVAILABLE;
}

KilnResult KILN_CALL t_origin(KilnEntity entity, KilnSpawnOrigin* out) {
    return guarded("origin", [&] { return i_origin(entity, out); });
}

// kiln.spawn's Pre, every 5 s: examine at most 512 records, round robin; leave records younger than 10 s alone and drop
// those whose entity is gone. The separate hard cap may still evict a live record (the oldest). No sweep without reads.
void sweep_origins() {
    const double t = now_s();
    if (t - g_last_origin_sweep < 5 || g_origins.size() == 0) return;
    g_last_origin_sweep = t;
    const KilnWorldApi* w = world_reads();
    if (!w) return;
    for (const origin::Record& r : g_origins.next_for_sweep(512, t - 10)) {
        KilnObjectRef ref{};
        ref.size = sizeof ref;
        const KilnResult rc = w->entity_open(g_owner, 0, KILN_WORLD_SERVER, r.has_ref ? r.world_session : 0, r.entity, &ref);
        if (rc == KILN_ERR_NOT_FOUND || rc == KILN_ECS_ERR_STALE || (rc == KILN_OK && r.has_ref && ref.generation != r.generation))
            g_origins.drop_if(r.entity, r.seq);
    }
}

void drain_spawn_owners() {
    g_spawn_owners.set_step(g_steps);
    const uint32_t sess = g_origin_session.load(std::memory_order_acquire);
    if (!sess) return;
    const owner::EcsQueryFn* ecs = game::world_ready() ? &kOwnerEcs : nullptr;
    if (g_spawn_owners.fast_server_world_tag() == 0) {
        if (const uint64_t swt = game::server_world_tag()) {
            g_spawn_owners.set_server_world_tag(swt);
        } else if (ecs) {
            g_spawn_owners.verify_world_tag(sess, ecs);
        }
    }
    if (g_spawn_owners.has_listener()) {
        std::vector<KilnSpawnOwnerEvent> events;
        g_spawn_owners.drain_events(sess, ecs, &events);
        if (!events.empty()) {
            std::vector<OwnerListener> ls;
            {
                std::lock_guard lock(g_owner_listen_mu);
                ls = g_owner_listeners;
            }
            for (KilnSpawnOwnerEvent& ev : events) {
                resolve_owner_template_name(ev.tmpl, ev.template_name, sizeof ev.template_name);
                for (const OwnerListener& l : ls) {
                    if (l.fn && !kiln::retire::gone(l.owner)) l.fn(&ev, l.user);
                }
            }
        }
    }
    const double t = now_s();
    if (t - g_last_owner_sweep >= 5.0 && g_spawn_owners.size() > 0 && game::world_ready()) {
        g_last_owner_sweep = t;
        g_spawn_owners.sweep(sess, t - 15.0, &owner_still_live, nullptr);
    }
}

KilnResult i_owner_info_query(KilnEntity entity, KilnSpawnOwnerInfo* out) {
    if (!out || out->size < sizeof(KilnSpawnOwnerInfo)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t sz = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = sz;
    if (!entity) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t sess = g_origin_session.load(std::memory_order_acquire);
    const owner::EcsQueryFn* ecs =
        (on_tick() && !kspawn::world_mid_step(world_api()) && game::world_ready()) ? &kOwnerEcs : nullptr;
    if (!g_spawn_owners.find_info(entity, sess, ecs, out)) return KILN_ERR_NOT_FOUND;
    out->size = sz;
    resolve_owner_template_name(out->tmpl, out->template_name, sizeof out->template_name);
    return KILN_OK;
}

KilnResult KILN_CALL t_owner_player_of(KilnEntity entity, KilnEntity* out_player) {
    return guarded("owner_player_of", [&]() -> KilnResult {
        if (!out_player) return KILN_ERR_INVALID_ARGUMENT;
        *out_player = 0;
        if (!entity) return KILN_ERR_INVALID_ARGUMENT;
        if (owner::is_player(entity)) {
            *out_player = entity;
            return KILN_OK;
        }
        KilnSpawnOwnerInfo info{};
        info.size = sizeof info;
        const KilnResult rc = i_owner_info_query(entity, &info);
        if (rc != KILN_OK) return rc;
        if (!info.owner_player) return KILN_ERR_NOT_FOUND;
        *out_player = info.owner_player;
        return KILN_OK;
    });
}

KilnResult KILN_CALL t_spawner_of(KilnEntity entity, KilnEntity* out_spawner) {
    return guarded("spawner_of", [&]() -> KilnResult {
        if (!out_spawner) return KILN_ERR_INVALID_ARGUMENT;
        *out_spawner = 0;
        if (!entity) return KILN_ERR_INVALID_ARGUMENT;
        KilnSpawnOwnerInfo info{};
        info.size = sizeof info;
        const KilnResult rc = i_owner_info_query(entity, &info);
        if (rc != KILN_OK) return rc;
        if (!info.spawner) return KILN_ERR_NOT_FOUND;
        *out_spawner = info.spawner;
        return KILN_OK;
    });
}

KilnResult KILN_CALL t_owner_info(KilnEntity entity, KilnSpawnOwnerInfo* out) {
    return guarded("owner_info", [&]() -> KilnResult { return i_owner_info_query(entity, out); });
}

// since 0.2.0-dev.32.37: any thread (kiln.combat.damage's conclusion worker), the hook records only
KilnResult KILN_CALL t_owner_items(KilnEntity entity, uint32_t* used_item, uint32_t* ammo_item) {
    return guarded("owner_items", [&]() -> KilnResult {
        if (used_item) *used_item = 0;
        if (ammo_item) *ammo_item = 0;
        if (!entity) return KILN_ERR_INVALID_ARGUMENT;
        const uint32_t sess = g_origin_session.load(std::memory_order_acquire);
        return g_spawn_owners.find_items(entity, sess, used_item, ammo_item) ? KILN_OK : KILN_ERR_NOT_FOUND;
    });
}

KilnResult KILN_CALL t_set_owner_listener(KilnOwner owner, KilnSpawnOwnerListenerFn fn, void* user) {
    return guarded("set_owner_listener", [&]() -> KilnResult {
        if (!owner) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(g_owner_listen_mu);
        if (fn && kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
        for (auto it = g_owner_listeners.begin(); it != g_owner_listeners.end(); ++it) {
            if (it->owner == owner) {
                if (fn) {
                    it->fn = fn;
                    it->user = user;
                } else {
                    g_owner_listeners.erase(it);
                }
                g_spawn_owners.set_has_listener(!g_owner_listeners.empty());
                return KILN_OK;
            }
        }
        if (fn) {
            g_owner_listeners.push_back({owner, fn, user});
            g_spawn_owners.set_has_listener(true);
        }
        return KILN_OK;
    });
}

void noted(KilnOwner owner, const std::atomic<uint32_t>& field, const nlohmann::json& args, const nlohmann::json& receipt,
           const char* source) {
    const KilnWorldStateApi* ws = g_ws.load();
    if (!ws || !field.load()) return;
    const std::string a = args.dump(), r = receipt.dump();
    // a caller without an owner counts under kiln.spawn itself (kiln_spawn.h)
    ws->noted(owner ? owner : g_owner, field.load(), KilnStr{a.data(), a.size()}, KilnStr{r.data(), r.size()},
              KilnStr{source, std::strlen(source)});
}

std::string request_template(const KilnSpawnRequest* req) {
    Guid g;
    std::memcpy(g.b, req->template_guid.b, 16);
    return g.zero() ? std::string(sv(req->template_name)) : g.text();
}

KilnResult spawn_for(KilnOwner owner, const KilnSpawnRequest* req, KilnEntity* out, const char* source) {
    KilnEntity e = 0;
    const KilnResult rc = guarded("spawn", [&] { return i_spawn(req, &e, true, owner); });
    if (out) *out = e;
    if (rc == KILN_OK && req)
        noted(owner, g_ws_spawn,
              {{"template", request_template(req)}, {"position", {req->position.x, req->position.y, req->position.z}}},
              {{"entity", entity_key(e)}}, source);
    return rc;
}

KilnResult destroy_for(KilnOwner owner, KilnEntity entity, const char* source) {
    const KilnResult rc = guarded("destroy", [&] { return i_destroy(entity); });
    if (rc == KILN_OK) noted(owner, g_ws_destroy, {{"entity", entity_key(entity)}}, nlohmann::json::object(), source);
    return rc;
}

KilnResult KILN_CALL t_spawn(const KilnSpawnRequest* req, KilnEntity* out) {
    return spawn_for(0, req, out, "kiln.spawn spawn (a caller without an owner)");
}
KilnResult KILN_CALL t_spawn_by(KilnOwner owner, const KilnSpawnRequest* req, KilnEntity* out) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    return spawn_for(owner, req, out, "Spawn.Spawn");
}
KilnResult KILN_CALL t_spawn_item(uint32_t item_id, uint32_t amount, KilnVec3 position, int32_t level, uint32_t flags,
                                  KilnStr tag, KilnStr origin, KilnEntity* out) {
    KilnEntity e = 0;
    const KilnResult rc = guarded("spawn_item", [&] { return i_spawn_item(item_id, amount, position, level, flags, tag, origin, &e); });
    if (out) *out = e;
    if (rc == KILN_OK)
        noted(0, g_ws_spawn, {{"item", item_id}, {"amount", amount}, {"position", {position.x, position.y, position.z}},
                              {"origin", std::string(sv(origin))}},
              {{"entity", entity_key(e)}}, "kiln.spawn spawn_item");
    return rc;
}
KilnResult KILN_CALL t_spawn_item_ex(KilnOwner owner, uint32_t item_id, uint32_t amount, KilnVec3 position, int32_t level,
                                     uint32_t rarity, uint32_t flags, KilnStr tag, KilnStr origin, KilnEntity* out) {
    if (out) *out = 0;
    if (!owner || rarity > 255) return KILN_ERR_INVALID_ARGUMENT;
    KilnEntity e = 0;
    const KilnResult rc = guarded("spawn_item_ex", [&] {
        return i_spawn_item(item_id, amount, position, level, flags, tag, origin, &e, owner, static_cast<int32_t>(rarity));
    });
    if (out) *out = e;
    if (rc == KILN_OK)
        noted(owner, g_ws_spawn, {{"item", item_id}, {"amount", amount}, {"level", level}, {"rarity", rarity},
              {"position", {position.x, position.y, position.z}}, {"origin", std::string(sv(origin))}},
              {{"entity", entity_key(e)}}, "Spawn.SpawnItem");
    return rc;
}
KilnResult KILN_CALL t_destroy(KilnEntity entity) { return destroy_for(0, entity, "kiln.spawn destroy (a caller without an owner)"); }
KilnResult KILN_CALL t_destroy_by(KilnOwner owner, KilnEntity entity) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    return destroy_for(owner, entity, "Spawn.Destroy");
}
KilnResult KILN_CALL t_entity_info(KilnEntity entity, KilnEntitySnapshot* out) {
    return guarded("entity_info", [&] { return i_entity_info(entity, out); });
}
KilnResult KILN_CALL t_find(const KilnGuid* guid, KilnStr name_filter, KilnVec3 center, double radius, KilnEntity* out,
                            size_t capacity, size_t* count) {
    return guarded("find", [&] { return i_find(guid, name_filter, center, radius, out, capacity, count); });
}
// Since 1.0 (KilnSpawnApi.loot_node_at): the node kiln.spawn would give a creature spawned at `at`, for a caller that
// places a container itself (kiln.build's KILN_BUILD_LOOT_FRESH).
KilnResult KILN_CALL t_loot_node_at(const KilnVec3* at, uint32_t* node) {
    if (node) *node = 0;
    if (!at || !node || !finite_pos(*at)) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    return guarded("loot_node_at", [&] {
        if (g_loot_state.load(std::memory_order_acquire) == 0) resolve_loot();
        if (g_loot_state.load(std::memory_order_acquire) != 1) return KILN_ERR_UNAVAILABLE;
        *node = area_loot_node(*at);
        return KILN_OK;
    });
}

KilnResult KILN_CALL t_cleanup(KilnStr tag, KilnStr origin, KilnSpawnCleanup* out) {
    const KilnResult rc = guarded("cleanup", [&] { return i_cleanup(tag, origin, out); });
    if (rc == KILN_OK && out)
        noted(0, g_ws_destroy, {{"cleanup", {{"tag", std::string(sv(tag))}, {"origin", std::string(sv(origin))}}}},
              {{"destroyed", out->destroyed}}, "kiln.spawn cleanup");
    return rc;
}

// The Gate turn never reads the engine's template list (review of G9; lab: a spawn of an unknown template made one turn
// 145 ms): its template is looked up in kiln.spawn's catalog only. A name the catalog lacks may be a template the engine
// loaded since the catalog last read the list (a kiln.gamedata clone): when that read is due (5 s since the last) the spawn
// waits (PENDING) for kiln.spawn's own Pre, which reads the list once for every waiting spawn, outside the turn, and then
// spawns or refuses each (gate:no_key); within the 5 s it is refused at once.
struct GateWait {
    uint64_t ticket;
    KilnOwner owner;
    std::string arguments;
};
std::mutex g_gate_wait_mu;  // the Gate turn and kiln.spawn's Pre (the tick thread), a world's close; never held across a call
std::vector<GateWait> g_gate_wait;
constexpr size_t kGateWaitMax = 64;

void part_refuse(KilnGateResult* out, KilnResult rc, const char* what);

// One Gate spawn (worldState.spawn's arguments, checked). in_turn: a name the catalog lacks may wait for kiln.spawn's Pre.
void gate_spawn(const nlohmann::json& a, KilnOwner owner, uint64_t ticket, bool in_turn, char* receipt, size_t cap,
                KilnGateResult* out) {
    KilnGateOwnerInfo info{};
    info.size = sizeof info;
    if (g_gate && g_gate->owner_info) g_gate->owner_info(owner, &info);
    const std::string tmpl = a.value("template", std::string()), tag = a.value("tag", std::string()), origin(info.mod);
    if (tmpl.empty()) return part_refuse(out, KILN_ERR_NOT_FOUND, "no template named");
    if (in_turn && ticket) {
        Resolved probe;
        if (resolve_template(nullptr, KilnStr{tmpl.data(), tmpl.size()}, 0, &probe, false) == KILN_ERR_NOT_FOUND &&
            templates_refresh_due()) {
            std::lock_guard lock(g_gate_wait_mu);
            if (g_gate_wait.size() >= kGateWaitMax) {
                out->outcome = KILN_GATE_REFUSED;
                std::snprintf(out->reason, sizeof out->reason,
                              "gate:queue_full: %zu spawns already wait for the engine's template list", kGateWaitMax);
                return;
            }
            g_gate_wait.push_back({ticket, owner, a.dump()});
            out->outcome = KILN_GATE_PENDING;
            return;
        }
    }
    const auto& p = a["position"];
    KilnSpawnRequest req{};
    req.size = sizeof req;
    req.template_name = KilnStr{tmpl.data(), tmpl.size()};
    req.position = KilnVec3{p[0].get<double>(), p[1].get<double>(), p[2].get<double>()};
    req.yaw_degrees = static_cast<float>(a.value("yaw", 0.0));
    req.level = static_cast<int32_t>(a.value("level", 0));
    req.tag = KilnStr{tag.data(), tag.size()};
    req.origin = KilnStr{origin.data(), origin.size()};
    KilnEntity e = 0;
    const KilnResult rc = guarded("spawn", [&] { return i_spawn(&req, &e, /*may_refresh=*/false, owner); });
    if (rc != KILN_OK) return part_refuse(out, rc, rc == KILN_ERR_NOT_FOUND ? "no such template" : "the spawn failed");
    std::snprintf(receipt, cap, "{\"entity\":\"%s\"}", entity_key(e).c_str());
    out->outcome = KILN_GATE_APPLIED;
}

// kiln.spawn's Pre: the engine's list read once for the waiting spawns, then each spawned or refused (the Gate's answer).
void gate_spawn_pump() {
    std::vector<GateWait> waiting;
    {
        std::lock_guard lock(g_gate_wait_mu);
        if (g_gate_wait.empty()) return;
        waiting.swap(g_gate_wait);
    }
    refresh_templates();
    part("the engine's templates (the Gate's waiting spawns)");
    const KilnWorldStateApi* ws = g_ws.load();
    for (const GateWait& q : waiting) {
        KilnGateResult r{};
        r.size = sizeof r;
        r.outcome = KILN_GATE_REFUSED;
        std::snprintf(r.reason, sizeof r.reason, "gate:refused: the spawn failed (kiln.log says why)");
        char receipt[512] = "";
        const nlohmann::json a = nlohmann::json::parse(q.arguments, nullptr, false);
        if (a.is_object()) guarded("spawn", [&] { return gate_spawn(a, q.owner, q.ticket, false, receipt, sizeof receipt, &r), KILN_OK; });
        if (ws && g_ws_spawn.load())
            ws->action_done(q.ticket, g_ws_spawn.load(), q.owner, r.outcome,
                            KilnStr{receipt, r.outcome == KILN_GATE_APPLIED ? std::strlen(receipt) : 0},
                            KilnStr{r.reason, r.outcome == KILN_GATE_APPLIED ? 0 : std::strlen(r.reason)});
    }
    part("the Gate's waiting spawns");
}

// A world's close: the waiting spawns are dropped (the Gate may have dropped their tickets already).
void gate_spawn_drop(const char* why) {
    std::vector<GateWait> waiting;
    {
        std::lock_guard lock(g_gate_wait_mu);
        waiting.swap(g_gate_wait);
    }
    const KilnWorldStateApi* ws = g_ws.load();
    std::string reason = std::string("gate:stale_key: ") + why;
    for (const GateWait& q : waiting)
        if (ws && g_ws_spawn.load())
            ws->action_done(q.ticket, g_ws_spawn.load(), q.owner, KILN_GATE_DROPPED, KilnStr{nullptr, 0},
                            KilnStr{reason.data(), reason.size()});
}

// the Gate's actions: arguments checked against worldState.json already (lane G10's table)
KilnResult KILN_CALL part_bind(void*, KilnStr f, uint32_t* id) {
    const std::string_view n = sv(f);
    if (n == "spawn") *id = 1;
    else if (n == "destroy") *id = 2;
    else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}
KilnResult KILN_CALL part_read(void*, uint32_t, KilnContentValue*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL part_write(void*, uint32_t, const KilnGateBindWrite*, KilnGateResult* out) {
    out->outcome = KILN_GATE_REFUSED;
    std::snprintf(out->reason, sizeof out->reason, "gate:read_only: an action is asked with KILN_GATE_ACTION");
    return KILN_OK;
}
void part_refuse(KilnGateResult* out, KilnResult rc, const char* what) {
    out->outcome = KILN_GATE_REFUSED;
    const char* token = rc == KILN_ERR_NOT_FOUND ? "gate:no_key" : rc == KILN_ERR_INVALID_ARGUMENT ? "gate:range"
                      : rc == KILN_ERR_UNAVAILABLE ? "gate:unmapped" : rc == KILN_ERR_WRONG_THREAD ? "gate:wrong_thread"
                      : "gate:refused";
    std::snprintf(out->reason, sizeof out->reason, "%s: %s (kiln.spawn %d)", token, what, rc);
}
KilnResult KILN_CALL part_action(void*, uint32_t id, const KilnGateBindWrite* w, char* receipt, size_t cap, KilnGateResult* out) {
    const nlohmann::json a = nlohmann::json::parse(std::string_view(w->json.ptr ? w->json.ptr : "", w->json.len), nullptr, false);
    if (!a.is_object()) return part_refuse(out, KILN_ERR_INVALID_ARGUMENT, "the arguments are not an object"), KILN_OK;
    if (id == 1) return gate_spawn(a, w->owner, w->ticket, true, receipt, cap, out), KILN_OK;
    const std::string key = a.value("entity", std::string());
    unsigned long long ent = 0;
    if (std::sscanf(key.c_str(), "e:%llu", &ent) != 1 || ent == 0 || ent > 0xFFFFFFFFull)
        return part_refuse(out, KILN_ERR_INVALID_ARGUMENT, "entity is e:<id>"), KILN_OK;
    const KilnResult rc = guarded("destroy", [&] { return i_destroy(static_cast<KilnEntity>(ent)); });
    if (rc != KILN_OK)
        return part_refuse(out, rc, rc == KILN_ERR_NOT_FOUND ? "no such entity" : rc == KILN_ERR_INVALID_ARGUMENT ? "a player's entity" : "the destroy failed"), KILN_OK;
    out->outcome = KILN_GATE_APPLIED;
    return KILN_OK;
}

// kiln-time.dll's hub may load after kiln-spawn: tried at start and every 64th Pre until it is there.
void attach_world_state() {
    if (g_ws.load()) return;
    const auto* ws = static_cast<const KilnWorldStateApi*>(
        g_api->service(KilnStr{KILN_WORLDSTATE_INTERNAL_SERVICE, sizeof(KILN_WORLDSTATE_INTERNAL_SERVICE) - 1},
                       KILN_WORLDSTATE_INTERNAL_VERSION));
    if (!ws || ws->header.size < sizeof(KilnWorldStateApi) || ws->part_size != sizeof(KilnWorldStatePart)) return;
    g_gate = static_cast<const KilnGateInternalApi*>(
        g_api->service(KilnStr{KILN_GATE_INTERNAL_SERVICE, sizeof(KILN_GATE_INTERNAL_SERVICE) - 1}, KILN_GATE_INTERNAL_VERSION));
    static const KilnWorldStatePart parts[2] = {
        {sizeof(KilnWorldStatePart), 0, {"spawn", 5}, {"kiln.spawn", 10}, nullptr, &part_bind, &part_read, &part_write, &part_action},
        {sizeof(KilnWorldStatePart), 0, {"destroy", 7}, {"kiln.spawn", 10}, nullptr, &part_bind, &part_read, &part_write, &part_action}};
    KilnHandle h = 0;
    for (const KilnWorldStatePart& p : parts)
        if (ws->attach(g_owner, &p, &h) != KILN_OK) logw("kiln.spawn: the Gate's worldState hub did not take %.*s", static_cast<int>(p.prefix.len), p.prefix.ptr);
    g_ws_spawn.store(ws->field(KilnStr{"spawn", 5}));
    g_ws_destroy.store(ws->field(KilnStr{"destroy", 7}));
    g_ws.store(ws);
    logi("kiln.spawn: worldState's spawn and destroy actions are served here (the Gate)");
}
KilnResult KILN_CALL t_refresh(uint32_t* live) {
    return guarded("refresh", [&] { return i_refresh(live); });
}

uint32_t KILN_CALL t_world_state() { return world_state(); }
uint32_t KILN_CALL t_capabilities() {
    return static_cast<uint32_t>(KILN_SPAWN_CAP_COMPONENTS) | (world_reads() ? static_cast<uint32_t>(KILN_SPAWN_CAP_ORIGIN) : 0u) |
        (g_pickup_state.load(std::memory_order_acquire) == 1 && g_pickup.rarity >= 0 ? static_cast<uint32_t>(KILN_SPAWN_CAP_PICKUP_RARITY) : 0u) |
        (game::can_track_owner() ? static_cast<uint32_t>(KILN_SPAWN_CAP_OWNER) : 0u);
}

const KilnSpawnApi kTable = {
    {sizeof(KilnSpawnApi), KILN_SPAWN_VERSION},
    &t_spawn,
    &t_spawn_item,
    &t_destroy,
    &t_entity_info,
    &t_find,
    &t_template_find,
    &t_template_get,
    &t_template_count,
    &t_template_at,
    &t_tracked_count,
    &t_tracked_at,
    &t_cleanup,
    &t_refresh,
    &t_world_key,
    &t_world_state,
    &t_capabilities,
    &t_spawn_by,
    &t_destroy_by,
    &t_origin,  // since 0.2.0-dev.32.12
    &t_spawn_item_ex,
    &t_owner_player_of,
    &t_spawner_of,
    &t_owner_info,
    &t_set_owner_listener,
    &t_owner_items,  // since 0.2.0-dev.32.37
    &t_loot_node_at,  // since 1.0
};

}  // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    // Needs the table up to register_service; server_world (added later) is used when present.
    if (api->abi_version != KILN_ABI_VERSION || api->size < offsetof(KilnApi, register_service) + sizeof(void*))
        return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    kiln::retire::attach(api, owner, &owner_retiring);
    kiln::gate::functions::bind_from(api);
    info->id = KilnStr{KILN_SPAWN_SERVICE, sizeof(KILN_SPAWN_SERVICE) - 1};
    info->version = KilnStr{"1", 1};
    catalog::init();
    if (!api->feature(KilnStr{"spawn.create", 12})) {
        logw("kiln.spawn: unavailable on this build (sigdb feature spawn.create is off)");
        return KILN_ERR_UNAVAILABLE;
    }
    std::string why;
    try {
        if (!game::init(api, owner, why)) {
            logw("kiln.spawn: unavailable: %s", why.c_str());
            return KILN_ERR_UNAVAILABLE;
        }
        game::attach_owner_registry(&g_spawn_owners);
    } catch (...) {
        logw("kiln.spawn: unavailable: init threw");
        return KILN_ERR_UNAVAILABLE;
    }
    KilnHandle h = 0;
    const bool has_worlds = api->size >= offsetof(KilnApi, session) + sizeof(void*);
    g_client = has_worlds && api->side() == KILN_SIDE_CLIENT;
    if (has_worlds) api->subscribe_world(owner, &on_world, nullptr, &h);
    if (KilnResult rc = api->subscribe_tick(owner, KILN_TICK_PRE, &on_pre, nullptr, &h); rc != KILN_OK) return rc;
    if (api->subscribe_log(owner, &on_game_log, nullptr, &h) == KILN_OK) g_have_log.store(true);
    else
        logw("kiln.spawn: no game-log mirror; tracked records are re-found by the periodic scan only");
    tracker::on_slow_disk(&on_slow_disk);
    info->on_unload = &on_unload;
    info->on_ready = &on_ready;
    g_ok = true;
    attach_world_state();
    logi("kiln.spawn: ready (world from %s; destroy %s, engine templates %s, entity scan %s; %zu shipped catalog entries)",
         game::world_from_core() ? "the core" : "own SimStep hook", game::can_destroy() ? "on" : "off",
         game::can_list_templates() ? "on" : "off", game::can_list_entities() ? "on" : "off", catalog::count());
    return api->register_service(owner, KilnStr{KILN_SPAWN_SERVICE, sizeof(KILN_SPAWN_SERVICE) - 1}, &kTable);
}
