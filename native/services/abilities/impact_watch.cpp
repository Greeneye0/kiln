// SPDX-License-Identifier: MIT
// gate: binder event (kiln.abilities: event:ImpactStarting through the Gate's event writer; the Impact VM's engine access is the binder's)
// kiln.abilities: the impact pool watch (since 0.2.0-dev.29.19; inbox 116). Read-only: it never writes game memory,
// hooks nothing of its own and calls no game function but the getters kiln.abilities already uses (GetComponent,
// getProgram). Pure parts and their reasons: impact_watch.h. Layout and evidence: docs/re/impact.md "The impact memory
// pool". What players and support read: docs/kiln/services/abilities.md "Impact memory watch".
// Since 0.2.0-dev.31.33 (kiln#116, Fuzen777): the server world's new instances are looked at in the next Pre (what made
// them: the hit entity's template, its hierarchy root and that one's template, its position, how long after the world's
// load and the last teleport), and each world counts its orphaned instances (the game never ends them: docs/re/impact.md
// "How an instance ends") once a minute and at each warning, by program and maker. With kiln.json "impacts":
// {"orphanCleanup": true} (off by default) the server world's count runs every 10 s and ends each instance whose impact
// entity has been gone for orphanCleanupAfter seconds through impact/ScheduleEnd, the call the game's own Impact destroy
// callback makes: the game ends it in its next impact_simulation (shutdown code, memory, slot). The only game function
// the watch calls; in the server world's Pre, when none of its jobs run.
//
// Since 0.2.0-dev.32.37 (kiln#116; the owner: let mods manage these objects themselves): the server world's instances
// for mods (kiln_abilities.h impact_*): read them, track a program or template (each new covered instance recorded in the
// next Pre, looked at every 250 ms, a pool walk every 10 s), note orphans, and end an orphan whose entity is gone through
// impact/ScheduleEnd with ImpactDestroyed's own check, in the server world's Pre (a mod's request, or its track's rule).
//
// Threads: on_created runs on the game's job threads inside createImpactInstance (kiln.abilities' hk_create): two
// relaxed loads, one GetTickCount64, one lock-free table write and (server world) one wait-free ring push; no lock, no
// allocation. Everything else runs in a
// world's Pre on that world's thread (the server world: the tick thread; a client's own world: its main thread), when
// none of that world's jobs run. Per-world state is touched only by its own world's thread.
#include "../owner_retire.h"
#include <windows.h>

#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <string>

#include "engine.h"
#include "game_functions/abilities.g.h"
#include "impact_settings.h"
#include "impact_watch.h"
#include "kiln_api.h"
#include "services/kiln_gameplay.h"
#include "services/kiln_spawn.h"
#include "services/kiln_world.h"

namespace kab::iw {
namespace {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
VanillaFn g_is_vanilla = nullptr;
const KilnSpawnApi* g_spawn = nullptr;
bool g_spawn_looked = false;
const KilnWorldApi* g_world_api = nullptr;  // since 0.2.0-dev.32.37: entity_open, the second word on whether an entity is gone
bool g_world_looked = false, g_disagree_logged = false;

// sigdb (sigdb/symbols/server.d/impact-pool.json, feature impact.pool)
int64_t c_used = -1, c_cap = -1, c_pool = -1, c_blocks = -1, c_block_count = -1, c_pool_blocks = -1, c_live = -1,
        c_peak = -1, c_block_slots = -1, c_block_cap = -1, c_block_live = -1, c_slot_program = -1;
int64_t c_world_storage = -1, c_storage_clock = -1, c_storage_period = -1;  // the ECS clock (LifeTime's end)
int64_t c_comp_instance = -1;  // impact/comp.instance (feature impact.end): Impact.impactId; -1: no orphan counts
constexpr uint64_t kBlockStride = 0x40, kSlotSize = 0x200;  // the reporter's shl 6 / shl 9 (in the patterns)
constexpr uint32_t kLifeTime = 0xf22c253cu;                  // keen::ecs::LifeTime {lifeTime, endOfLife, enforce, prevent, triggered}
constexpr uint64_t kMaxBlocks = 256, kMaxSlotsPerBlock = 1u << 16, kMaxVisits = 1u << 18;

std::atomic<bool> g_on{false};       // the hot path records creation times
std::atomic<bool> g_faulted{false};  // a read faulted: off for the process
std::atomic<bool> g_ctl_off{false};  // kiln/control/impacts says "off"
std::atomic<uintptr_t> g_sys[2] = {};  // the server world's and the client world's ImpactSystem (table index 1, 2)
std::atomic<uint32_t> g_dump_gen{0};
std::atomic<uint32_t> g_dump_logged{0};
std::mutex g_ctl_sync_mu;  // serializes rare control-file state transitions across server/client world threads
// Heap-allocated once so DLL_PROCESS_DETACH never joins a thread under the loader lock on abnormal exit;
// service on_unload calls iw::shutdown() to stop and join it cleanly.
std::atomic<ControlWatcher*> g_ctl_watcher{nullptr};

AgeTable<16384, 64> g_ages;  // 256 KiB, constant-initialised

// since 0.2.0-dev.31.33 (kiln#116): the server world's creations, looked at in its next Pre (sampled: kLookBudget a Pre)
constexpr size_t kMadeRing = 8192;
constexpr uint32_t kLookBudget = 32;           // creations looked at per Pre at most (kiln.spawn reads, 3 GetComponent)
constexpr uint32_t kScanChecks = 8192;         // instances an orphan count looks at (one GetComponent each) at most
constexpr uint32_t kScanEveryMs = 60 * 1000;   // the per-minute orphan count
constexpr uint32_t kEarlyMs = 60 * 1000;       // "within a minute of the world's load or a teleport"
MadeRing<kMadeRing> g_made;                    // 160 KiB; writers: job threads (on_created), reader: the server world
MadeReader<kMadeRing> g_made_rd;
MakerSet<256> g_makers;                        // the server world's thread
InfoTable<8192, 32> g_info;                    // 384 KiB, the server world's thread
AgainList<kLookBudget> g_again;                // the second look: last Pre's owned instances (the server world's thread)
std::atomic<uint32_t> g_teleport_ms{kNever};   // the last teleport kiln.gameplay reported (server world, Post)
bool g_gameplay_looked = false;
void subscribe_teleports();

// the orphan cleanup (slice 3): off unless kiln.json says "orphanCleanup": true, and only with feature impact.end
bool g_has_schedule_end = false;
ImpactSettings g_settings;
bool g_cleanup = false;                       // on for the server world
Suspects<8192, 32> g_suspects;                // 160 KiB, the server world's thread
constexpr uint32_t kCleanupEveryMs = 10 * 1000;  // the server world's count with the cleanup on
constexpr uint32_t kEndsPerCount = 256;          // instances one count ends at most

// since 0.2.0-dev.32.37 (kiln#116): mods' tracks, the instances they cover, the notes for them and the release requests
// (kiln_abilities.h impact_*). All on the tick thread, which is the server world's thread: the table's calls and the
// server world's Pre. Fixed tables: no allocation in a step.
InCallFn g_in_call = nullptr;
bool g_usable = false;                         // the watch's offsets resolved (init): the impact_* members can work
Tracks<64> g_tracks;
WatchTable<8192, 32> g_watch;                  // 512 KiB
NoteRing<1024> g_notes;                        // 136 KiB
ReleaseQueue<1024> g_asks;                     // impact_release's, made in the server world's next Pre
uint64_t g_step_now = 0;                       // the step of the server world's current Pre
bool g_sweep_now = false;                      // a track was added: walk the pool in the next Pre
SweepCursor g_sweep;                           // where the next walk goes on (kSweepLooks a walk)
uint32_t g_next_watch_ms = 0, g_next_sweep_ms = 0, g_watch_cursor = 0;
constexpr uint32_t kTrackLooks = 1024;         // new instances looked at for tracks per Pre at most
constexpr uint32_t kWatchEveryMs = 250;        // tracked instances looked at again
constexpr uint32_t kWatchChecks = 4096;        // per look at most (the rest in the next one)
constexpr uint32_t kSweepEveryMs = 10 * 1000;  // the pool walk that finds tracked instances Kiln did not see made
constexpr uint32_t kSweepLooks = 2048;         // instances it records per walk at most
// kiln.types (looked up once, at the first look): ImpactHierarchy's parent and root, TargetEntity's target; -1: not read
constexpr uint32_t kTargetEntity = fnv1a("keen::ecs::TargetEntity");
static_assert(kTargetEntity == 0x76ee19b9u, "keen::ecs::TargetEntity's component hash (sigdb/types)");
int64_t f_parent = -1, f_root = -1, f_target = -1;
bool f_looked = false;
struct TrackCounts {
    uint64_t looked_over = 0;                  // new instances a Pre had no budget left for (the next walk finds them)
    uint32_t seen = 0, by_rule = 0, by_call = 0, refused = 0;  // since the last line
};
TrackCounts g_tc;
// The fixed tables' overflow counters as the last minute's line saw them (a line says what was lost since)
struct LossSeen {
    uint64_t full = 0, lost = 0, over = 0, looked_over = 0;
};
LossSeen g_loss_seen;

// One orphan count of a world's pool (the counts by program and maker are World's).
struct Scan {
    uint32_t live = 0, checked = 0, owned = 0, ending = 0, replaced = 0, gone = 0, unchecked = 0, known = 0, early = 0;
    uint32_t ended = 0, refused = 0;  // the cleanup: put on the game's end list / the game did not take it
    bool ok = false;
};
struct World {
    uintptr_t world = 0, sys = 0;
    uint32_t session = 0;  // KilnWorldEvent.session of the world this state is for (0: no start seen)
    bool announced = false, layout_bad = false, oldest_done = false;
    Thresholds th;
    uint64_t next_ms = 0;
    uint32_t dump_seen = 0;
    // since 0.2.0-dev.31.33
    uint32_t start_ms = 0, next_scan_ms = 0, next_log_ms = 0;
    uint32_t last_orphans = 0, count_gen = 0;  // count_gen: the Suspects generation of the world's counts
    uint32_t ended = 0, refused = 0;           // the cleanup's ends since the last line
    PairCounts<256> ended_by;                  // and by (program, maker)
    bool counted = false;                      // an orphan count was logged this session
    uint64_t looked = 0, unsampled = 0, ended_unseen = 0;  // the server world's creations since the last count
    uint32_t first[4] = {};                    // their Fate at the first look, since the last count
    uint32_t unmarked = 0;                     // owned at the first look, but no ImpactInitialized on the entity yet
    uint32_t second[4] = {}, second_ended = 0, reinit_unmarked = 0;  // the second look, one step later
    PairCounts<256> reinit_by, vanished_by;    // replaced / gone at the second look, by (program, maker)
    PairCounts<1024> orphans, early;           // the last count's orphans by (program, maker); those made early
};
World g_world[KILN_WORLD_KINDS];
std::atomic<uint32_t> g_session[KILN_WORLD_KINDS] = {};  // each kind's last KilnWorldEvent.session at its start

ProgramCounts<2048> g_counts;  // tick-thread work areas (one dump at a time: see g_dump_busy)
OldestK<20> g_oldest;
std::atomic<bool> g_dump_busy{false};

void logv(int level, const char* fmt, va_list ap) {
    char buf[4096];  // an orphan count's line with five makers runs past 1,400 (review of kiln#116)
    const int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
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

const char* kind_name(uint32_t kind) { return kind == KILN_WORLD_SERVER ? "server" : kind == KILN_WORLD_CLIENT ? "client" : "prediction"; }
uint32_t index_of(uint32_t kind) { return kind == KILN_WORLD_SERVER ? 1 : 2; }
uint32_t now_ms() { return static_cast<uint32_t>(GetTickCount64()); }

void fault(const char* what) {
    if (g_faulted.exchange(true, std::memory_order_seq_cst)) return;
    g_on.store(false, std::memory_order_seq_cst);
    logw("kiln.abilities: impact pool watch: reading %s faulted; the watch is off until the game restarts (the game is "
         "not affected)", what);
}

template <class T>
bool rd(uintptr_t p, T* out) {
    return p && read_bytes(reinterpret_cast<const void*>(p), out, sizeof(T));
}

bool read_pool(uintptr_t sys, Reading* r) {
    uintptr_t alloc = 0;
    uint64_t up[2] = {};
    if (!rd(sys, &alloc) || !alloc || !read_bytes(reinterpret_cast<const void*>(alloc + c_used), up, sizeof up) ||
        !rd(alloc + c_cap, &r->capacity) || !rd(sys + c_pool + c_live, &r->live) || !rd(sys + c_pool + c_peak, &r->live_peak))
        return false;
    r->used = up[0];
    r->peak = up[1];  // 8 bytes after "used": the reporter's stats copy (16-byte moves) and its Peak
    return true;
}

// Calls fn(slot) for every live slot of the instance pool, as the game's own report walks it. False on a fault.
template <class Fn>
bool walk(uintptr_t sys, Fn&& fn, uint64_t* visited) {
    uintptr_t blocks = 0;
    uint64_t count = 0;
    *visited = 0;
    if (!rd(sys + c_blocks, &blocks) || !rd(sys + c_block_count, &count)) return false;
    if (!blocks) return true;
    count = std::min<uint64_t>(count, kMaxBlocks);
    for (uint64_t b = 0; b < count; ++b) {
        const uintptr_t block = blocks + b * kBlockStride;
        uint64_t live = 0, cap = 0;
        uintptr_t base = 0;
        if (!rd(block + c_block_live, &live) || !rd(block + c_block_cap, &cap) || !rd(block + c_block_slots, &base)) return false;
        if (!live || !base) continue;
        cap = std::min<uint64_t>(cap, kMaxSlotsPerBlock);
        for (uint64_t s = 0; s < cap; ++s) {
            const uintptr_t slot = base + s * kSlotSize;
            uint32_t hdr = 0;
            if (!rd(slot, &hdr)) return false;
            if (hdr >> 31) continue;  // free
            fn(slot);
            if (++*visited >= kMaxVisits) return true;
        }
    }
    return true;
}

std::string guid_of(uintptr_t sys, uint32_t program) {
    uintptr_t reg = 0;
    uint8_t b[16];
    const uint8_t* p = rd(sys + E.system_registry, &reg) ? get_program(reg, program) : nullptr;
    char s[48];
    if (!p || !read_bytes(p + 4, b, 16)) {
        std::snprintf(s, sizeof s, "program 0x%08x", program);
        return s;
    }
    std::snprintf(s, sizeof s, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", b[3], b[2], b[1],
                  b[0], b[5], b[4], b[7], b[6], b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]);
    return s;
}

std::string label_of(const std::string& guid, uint32_t program) {
    if (guid == "0c3a7176-9336-47a3-ae98-d9433ac5ffbb") return " (the game's generic melee hit: weapons, tools, most enemies)";
    bool known = false;
    const bool vanilla = g_is_vanilla && g_is_vanilla(program, &known);
    return known && !vanilla ? " (not in the game's list: a mod's program)" : "";
}

int64_t ecs_now(uintptr_t world) {
    if (!world || c_world_storage < 0 || c_storage_clock < 0 || c_storage_period < 0) return 0;
    const uintptr_t s = world + static_cast<uintptr_t>(c_world_storage);
    int64_t period = 0;
    uint32_t tick = 0;
    if (!rd(s + c_storage_period, &period) || !rd(s + c_storage_clock, &tick)) return 0;
    return period * static_cast<int64_t>(tick);
}

// <game>/kiln/kiln.json's text ("" when it cannot be read).
std::string read_kiln_json() {
    char b[1024];
    size_t n = 0;
    if (g_api->path(KILN_PATH_KILN, b, sizeof b, &n) != KILN_OK || !n || n >= sizeof b) return {};
    try {
        const HANDLE h = CreateFileW((std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(b), n)) / L"kiln.json").c_str(),
                                     GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                                     FILE_ATTRIBUTE_NORMAL, nullptr);
        if (h == INVALID_HANDLE_VALUE) return {};
        std::string text;
        char buf[4096];
        DWORD got = 0;
        while (ReadFile(h, buf, sizeof buf, &got, nullptr) && got && text.size() < (1u << 20)) text.append(buf, got);
        CloseHandle(h);
        return text;
    } catch (...) {
        return {};
    }
}

const KilnSpawnApi* spawn() {
    if (!g_spawn_looked) {
        g_spawn_looked = true;
        g_spawn = static_cast<const KilnSpawnApi*>(g_api->service(KilnStr{KILN_SPAWN_SERVICE, sizeof KILN_SPAWN_SERVICE - 1}, 1));
    }
    return g_spawn;
}

// "50123 (exists, Enemy_Vukah_Brawler)" on the server world; client world entities: the id.
std::string entity_text(uint32_t kind, uint32_t entity) {
    char b[200];
    if (!entity) return "none";
    const KilnSpawnApi* sp = kind == KILN_WORLD_SERVER ? spawn() : nullptr;
    if (!sp) {
        std::snprintf(b, sizeof b, "%u", entity);
        return b;
    }
    KilnEntitySnapshot snap{};
    snap.size = sizeof snap;
    if (sp->entity_info(entity, &snap) != KILN_OK) {
        std::snprintf(b, sizeof b, "%u (gone)", entity);
        return b;
    }
    KilnTemplateInfo t{};
    t.size = sizeof t;
    const bool named = snap.has_template && sp->template_get(&snap.template_guid, &t) == KILN_OK && t.name[0];
    std::snprintf(b, sizeof b, "%u (exists%s%s)", entity, named ? ", " : ", no template", named ? t.name : "");
    return b;
}

// ---- since 0.2.0-dev.31.33 (kiln#116): makers and orphans ----
bool zero16(const uint8_t* g) {
    for (int i = 0; i < 16; ++i)
        if (g[i]) return false;
    return true;
}
// A template's name ("Enemy_Vukah_Brawler"), else its GUID; "none" for an all-zero GUID.
std::string template_name(const uint8_t g[16]) {
    if (zero16(g)) return "none";
    KilnTemplateInfo t{};
    t.size = sizeof t;
    KilnGuid kg{};
    std::memcpy(kg.b, g, 16);
    if (const KilnSpawnApi* sp = spawn(); sp && sp->template_get(&kg, &t) == KILN_OK && t.name[0]) return t.name;
    char s[48];
    std::snprintf(s, sizeof s, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g[3], g[2], g[1], g[0], g[5],
                  g[4], g[7], g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return s;
}
// "made by <hit template> (root <root template>)", or why no maker is known.
std::string maker_text(uint16_t maker) {
    if (!maker) return "maker not recorded";
    return "made by " + template_name(g_makers.hit(maker)) + " (root " + template_name(g_makers.root(maker)) + ")";
}

// The template of an entity of the server world into g (all zero: none, or gone); its position into pos.
bool entity_template(uint32_t entity, uint8_t g[16], float pos[3]) {
    std::memset(g, 0, 16);
    const KilnSpawnApi* sp = spawn();
    if (!entity || !sp) return false;
    KilnEntitySnapshot snap{};
    snap.size = sizeof snap;
    if (sp->entity_info(entity, &snap) != KILN_OK) return false;
    if (snap.has_template) std::memcpy(g, snap.template_guid.b, 16);
    if (pos) pos[0] = snap.position.x, pos[1] = snap.position.y, pos[2] = snap.position.z;
    return true;
}

// The Impact component of an entity: whether there is one and the instance it holds.
bool impact_of(uintptr_t world, uint32_t entity, uint32_t* impact_id) {
    uint64_t size = 0;
    const auto* c = static_cast<const uint8_t*>(component(world, kImpactComponent, entity, &size));
    *impact_id = 0;
    return c && size >= static_cast<uint64_t>(c_comp_instance) + 4 && read_bytes(c + c_comp_instance, impact_id, 4);
}

// An instance's fate now: its impact entity's Impact read first, then compared (one place, since 0.2.0-dev.32.37: the lab
// found `fate_of(flags, impact_of(w, e, &iid), iid, id)` comparing a stale iid, as clang-cl copies iid before the call).
Fate fate_at(uintptr_t world, uint32_t entity, uint8_t flags, uint32_t id) {
    uint32_t iid = 0;
    const bool have = impact_of(world, entity, &iid);
    return fate_of(flags, have, iid, id);
}

// ---- since 0.2.0-dev.32.37 (kiln#116): what Kiln knows of one instance, for mods ----
bool entity_exists(uint32_t entity);
bool schedule_end(uintptr_t system, uint32_t id, uint8_t* inst);

// What a live impact entity says: its template (kiln.spawn), its ImpactHierarchy parent and root, its TargetEntity.
struct Look {
    bool lives = false, has_template = false;
    uint8_t tmpl[16] = {};
    uint32_t root = 0, parent = 0, target = 0;
};
void look_fields() {
    if (f_looked) return;
    f_looked = true;
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    // Kiln reads each as an entity id (a u32): a field of another size on this build is left out
    auto entity_field = [t](const char* type, const char* name) {
        uint64_t off = 0;
        uint32_t size = 0;
        return kiln::game_enum::field(t, type, name, &off, &size) && size == sizeof(uint32_t) ? static_cast<int64_t>(off) : int64_t{-1};
    };
    f_parent = entity_field("keen::ecs::ImpactHierarchy", "parentImpactId");
    f_root = entity_field("keen::ecs::ImpactHierarchy", "rootImpactId");
    f_target = entity_field("keen::ecs::TargetEntity", "targetId");
    if (f_parent < 0 || f_root < 0 || f_target < 0)
        logi("kiln.abilities: impact instances: kiln.types does not name ImpactHierarchy.parentImpactId/rootImpactId or "
             "TargetEntity.targetId on this build; instances leave those out");
}
uint32_t field_u32(uintptr_t world, uint32_t component_hash, uint32_t entity, int64_t off) {
    uint64_t size = 0;
    uint32_t v = 0;
    if (off < 0) return 0;
    const auto* c = static_cast<const uint8_t*>(component(world, component_hash, entity, &size));
    return c && size >= static_cast<uint64_t>(off) + 4 && read_bytes(c + off, &v, 4) ? v : 0;
}
void look_entity(uintptr_t world, uint32_t entity, Look* l) {
    look_fields();
    *l = Look{};
    l->lives = entity_template(entity, l->tmpl, nullptr);
    if (!l->lives) return;
    l->has_template = !zero16(l->tmpl);
    l->parent = field_u32(world, kImpactHierarchy, entity, f_parent);
    l->root = field_u32(world, kImpactHierarchy, entity, f_root);
    l->target = field_u32(world, kTargetEntity, entity, f_target);
}

// Records a new instance for the tracks: by_program (its program is tracked), else when its entity's template is. The
// impact entity is the instance's own (+inst.entity, what the game's code and every impact_* member read); the creation
// ring's is createImpactInstance's argument, which the lab of 0.2.0-dev.32.37 found differs from it (logged once).
bool g_entity_arg_noted = false;
void watch_new(World& w, uint32_t id, uint32_t program, uint32_t entity_arg, bool by_program) {
    uint8_t* inst = instance(w.sys, id);
    uint32_t entity = 0;
    if (!inst || !rd(reinterpret_cast<uintptr_t>(inst) + E.inst_entity, &entity)) return;  // ended before Kiln looked
    if (entity != entity_arg && !g_entity_arg_noted) {
        g_entity_arg_noted = true;
        logi("kiln.abilities: impact tracks: createImpactInstance's entity argument (%u) is not the instance's own impact "
             "entity (%u, impact 0x%08x); Kiln uses the instance's", entity_arg, entity, id);
    }
    Look l;
    look_entity(w.world, entity, &l);
    if (!by_program && !(l.has_template && g_tracks.any_covers(program, l.tmpl))) return;
    bool fresh = false;
    Watched* r = g_watch.put(key_of(1, id), id, &fresh);
    if (!r) return;
    restart(r, program, entity);  // a new instance: an entry its id still has is an older one's (the id came round)
    if (!l.lives) return;
    if (l.has_template) std::memcpy(r->tmpl, l.tmpl, 16), r->has_template = 1;
    r->root = l.root, r->parent = l.parent, r->target = l.target;
}

// The view of a live instance (its slot's instance at `inst`): its fate and why it is orphaned, what its entity says
// while that entity is its own, what tracking recorded of it, its age and its program's GUID.
void view_of(const World& w, uint8_t* inst, InstanceView* v) {
    *v = InstanceView{};
    uint8_t flags = 0;
    if (!rd(reinterpret_cast<uintptr_t>(inst), &v->id) || !rd(reinterpret_cast<uintptr_t>(inst) + E.inst_program, &v->program) ||
        !rd(reinterpret_cast<uintptr_t>(inst) + E.inst_entity, &v->self) || !read_bytes(inst + E.inst_flags, &flags, 1))
        return;
    v->flags = flags;
    uint32_t iid = 0;
    const bool have = impact_of(w.world, v->self, &iid);
    const Fate f = fate_of(flags, have, iid, v->id);
    v->fate = abi_fate(f);
    if (orphaned(f)) v->reason = static_cast<uint32_t>(orphan_of(f, f == Fate::Gone && entity_exists(v->self)));
    // the entity is this instance's while its Impact names it, or names a later instance (replaced): look at it then
    if (have && (f == Fate::Owned || f == Fate::Replaced || f == Fate::Ending)) {
        Look l;
        look_entity(w.world, v->self, &l);
        if (l.has_template) std::memcpy(v->tmpl, l.tmpl, 16), v->has_template = 1;
        v->root = l.root, v->parent = l.parent, v->target = l.target;
    }
    const uint32_t now = now_ms();
    if (const Watched* r = g_watch.get(key_of(1, v->id), v->id)) {
        if (!v->has_template && r->has_template) std::memcpy(v->tmpl, r->tmpl, 16), v->has_template = 1;
        if (!v->root) v->root = r->root;
        if (!v->parent) v->parent = r->parent;
        if (!v->target) v->target = r->target;
        if (r->orphan_ms != kNever && orphaned(f)) v->orphaned_ms = now - r->orphan_ms;
    }
    v->tracked = g_tracks.any_covers(v->program, v->has_template ? v->tmpl : nullptr) ? 1 : 0;
    if (const auto* e = g_ages.find(key_of(1, v->id))) {
        const uint64_t s = e->stamp.load(std::memory_order_acquire);
        if (stamp_id(s) == v->id) v->age_ms = age_ms(stamp_ms(s), now);
    }
    uintptr_t reg = 0;
    const uint8_t* p = rd(w.sys + E.system_registry, &reg) ? get_program(reg, v->program) : nullptr;
    if (p && read_bytes(p + offsetof(ProgramHeader, guid), v->program_guid, 16)) v->has_program = 1;
}

void note(uint32_t kind, uint64_t track, uint64_t owner, const World& w, uint8_t* inst) {
    Note n;
    n.kind = kind, n.track = track, n.owner = owner, n.step = g_step_now;
    view_of(w, inst, &n.v);
    g_notes.push(n);
}

// The server world's Pre: the creations since the last one, kLookBudget of them looked at (an even sample beyond that).
void look_at_new(World& w) {
    // the second look: the instances the last Pre found owned by their entity, one step later
    uint32_t na = 0;
    const Again* again = g_again.swap(&na);
    for (uint32_t i = 0; i < na; ++i) {
        const Again& a = again[i];
        uint8_t* inst = instance(w.sys, a.id);
        uint8_t flags = 0;
        if (!inst || !read_bytes(inst + E.inst_flags, &flags, 1)) {
            ++w.second_ended;
            continue;
        }
        uint32_t iid = 0;
        const bool have = impact_of(w.world, a.entity, &iid);
        const Fate f = fate_of(flags, have, iid, a.id);
        ++w.second[static_cast<int>(f)];
        if (f == Fate::Replaced) {
            w.reinit_by.add(a.program, a.maker);
            w.reinit_unmarked += a.marked == 0;
        } else if (f == Fate::Gone) {
            w.vanished_by.add(a.program, a.maker);
        }
    }
    const uint64_t queued = g_made.head.load(std::memory_order_acquire) - g_made_rd.tail;
    const bool tracks = g_tracks.any(), by_template = tracks && g_tracks.by_template();
    uint32_t track_looks = 0;
    Made m{};
    for (uint64_t i = 0; i < kMadeRing && g_made_rd.pop(g_made, &m); ++i) {
        // since 0.2.0-dev.32.37: every new instance a track covers (not sampled; kTrackLooks a Pre, the walk finds the rest)
        if (tracks) {
            const bool by_program = g_tracks.program_tracked(m.program);
            if (by_program || by_template) {
                if (track_looks < kTrackLooks) ++track_looks, watch_new(w, m.id, m.program, m.entity, by_program);
                else ++g_tc.looked_over;
            }
        }
        if (!sample(i, queued, kLookBudget)) {
            ++w.unsampled;
            continue;
        }
        uint8_t* inst = instance(w.sys, m.id);
        uint8_t flags = 0;
        if (!inst || !read_bytes(inst + E.inst_flags, &flags, 1)) {
            ++w.ended_unseen;  // ended (and maybe its slot reused) before this Pre: nothing to record
            continue;
        }
        uint32_t iid = 0;
        const bool have = impact_of(w.world, m.entity, &iid);
        MadeInfo v;
        v.first = static_cast<uint8_t>(fate_of(flags, have, iid, m.id));
        uint8_t hit[16], root_t[16] = {};
        v.has_pos = entity_template(m.entity, hit, v.pos) ? 1 : 0;
        uint64_t size = 0;
        if (const auto* h = static_cast<const uint8_t*>(component(w.world, kImpactHierarchy, m.entity, &size)); h && size >= 8)
            read_bytes(h + 4, &v.root, 4);
        if (v.root && v.root != m.entity) entity_template(v.root, root_t, nullptr);
        v.maker = g_makers.intern(hit, root_t);
        v.after_load = since(m.ms, w.start_ms);
        v.after_teleport = since(m.ms, g_teleport_ms.load(std::memory_order_relaxed));
        g_info.put(key_of(1, m.id), m.id, v);
        ++w.looked;
        ++w.first[v.first & 3];
        if (static_cast<Fate>(v.first) == Fate::Owned) {
            const bool marked = component(w.world, kImpactInitialized, m.entity) != nullptr;
            w.unmarked += !marked;
            g_again.push(Again{m.id, m.entity, m.program, v.maker, static_cast<uint8_t>(marked)});
        }
    }
}

// impact/ScheduleEnd(system, id) via gameFunctions; true when the instance is then on the game's end list (its flag says so).
bool schedule_end(uintptr_t system, uint32_t id, uint8_t* inst) {
    if (!g_has_schedule_end) return false;
    if (!kiln::gate::functions::abilities::scheduleEnd::call(g_owner, reinterpret_cast<void*>(system), id).ok())
        return false;
    uint8_t flags = 0;
    return read_bytes(inst + E.inst_flags, &flags, 1) && (flags & kShutdownScheduled);
}
static_assert(kWorldOk == KILN_OK && kWorldStale == KILN_ECS_ERR_STALE && kWorldUnreadable == KILN_ECS_ERR_UNREADABLE &&
                  kWorldBusy == KILN_ECS_ERR_BUSY,
              "entity_open's answers (kiln_world.h)");
const KilnWorldApi* world_api() {
    if (!g_world_looked) {
        g_world_looked = true;
        const auto* w = static_cast<const KilnWorldApi*>(g_api->service(KilnStr{KILN_WORLD_SERVICE, sizeof KILN_WORLD_SERVICE - 1}, 4));
        if (w && w->header.size >= offsetof(KilnWorldApi, entity_open) + sizeof(void*) && w->entity_open) g_world_api = w;
    }
    return g_world_api;
}
// Whether an entity of this id exists in the server world: what decides that an orphan's entity is gone (the only orphans
// ever ended). Gone only when kiln.spawn's lookup misses it AND, since 0.2.0-dev.32.37, kiln.world's entity table (two
// probes that agree) has no such id: kiln.spawn's lookup alone misses an entity that has neither a template nor a
// transform (a save-loaded one without CurrentTransform). When kiln.world cannot read entities on this build, kiln.spawn's
// word stands; when it could not read this one (busy, unreadable), the entity counts as alive (end none).
bool entity_exists(uint32_t entity) {
    const KilnSpawnApi* sp = spawn();
    KilnEntitySnapshot snap{};
    snap.size = sizeof snap;
    if (!entity) return true;  // an instance with no impact entity was never an entity's: not an orphan Kiln may end
    if (!sp || sp->entity_info(entity, &snap) != KILN_ERR_NOT_FOUND) return true;  // without kiln.spawn: it exists (end none)
    const KilnWorldApi* wa = world_api();
    if (!wa) return false;
    KilnObjectRef ref{};
    ref.size = sizeof ref;
    const KilnResult r = wa->entity_open(g_owner, 0, KILN_WORLD_SERVER, 0, entity, &ref);
    if (r == KILN_ERR_NOT_FOUND) return false;
    const bool there = world_entity_says_alive(r);
    if (there && !g_disagree_logged) {
        g_disagree_logged = true;
        logi("kiln.abilities: impact instances: kiln.spawn does not find entity %u but kiln.world finds it or cannot tell "
             "(result %d); Kiln counts it alive and ends none of its instances (logged once)", entity, static_cast<int>(r));
    }
    return there;
}

// One orphan count of the world's pool into w.orphans / w.early and *out (every live instance, at most kScanChecks of
// them looked at). False on a fault (the watch is off then).
// With clean (the server world, kiln.json orphanCleanup), orphans whose impact entity has been gone for the configured
// time are put on the game's end list (at most kEndsPerCount a count).
bool count_orphans(uint32_t kind, World& w, Scan* out, bool clean = false) {
    static_assert(sizeof(World::count_gen) == 4, "the count's generation");
    *out = Scan{};
    w.orphans.clear();
    w.early.clear();
    if (c_comp_instance < 0) return false;
    uint64_t visited = 0;
    const bool server = kind == KILN_WORLD_SERVER;
    bool bad = false;
    const uint32_t now = now_ms(), gen = ++w.count_gen, after = g_settings.cleanup_after_s * 1000u;
    if (!walk(w.sys, [&](uintptr_t slot) {
            ++out->live;
            if (out->checked >= kScanChecks) return void(++out->unchecked);
            const uintptr_t inst = slot + static_cast<uintptr_t>(c_slot_program - E.inst_program);
            uint32_t id = 0, program = 0, entity = 0;
            uint8_t flags = 0;
            if (!rd(inst, &id) || !rd(inst + E.inst_program, &program) || !rd(inst + E.inst_entity, &entity) ||
                !rd(inst + E.inst_flags, &flags))
                return void(bad = true);
            ++out->checked;
            uint32_t iid = 0;
            const bool have = impact_of(w.world, entity, &iid);
            const Fate f = fate_of(flags, have, iid, id);
            if (f == Fate::Owned) return void(++out->owned);
            if (f == Fate::Ending) return void(++out->ending);
            ++(f == Fate::Gone ? out->gone : out->replaced);
            const MadeInfo* v = server ? g_info.get(key_of(1, id), id) : nullptr;
            const uint16_t maker = v ? v->maker : 0;
            if (clean && f == Fate::Gone) {
                const uint64_t key = key_of(1, id);
                const uint32_t for_ms = g_suspects.seen(key, id, now, gen);
                if (out->ended + out->refused < kEndsPerCount &&
                    cleanup_ends(f, flags, for_ms, after, [&] { return !entity_exists(entity); })) {
                    if (schedule_end(w.sys, id, reinterpret_cast<uint8_t*>(inst))) {
                        ++out->ended;
                        w.ended_by.add(program, maker);
                        g_suspects.forget(key);
                    } else {
                        ++out->refused;
                    }
                }
            }
            out->known += v != nullptr;
            w.orphans.add(program, maker);
            if (v && (v->after_load < kEarlyMs || v->after_teleport < kEarlyMs)) {
                w.early.add(program, maker);
                ++out->early;
            }
        }, &visited) || bad) {
        fault("the instance pool");
        return false;
    }
    if (clean) g_suspects.prune(gen);
    out->ok = true;
    return true;
}

// ---- since 0.2.0-dev.32.37 (kiln#116): tracks, in the server world's Pre ----
// Each track's kind from this world's ImpactRegistry: a program it holds, else a template (a mod's program registered
// later is found at a later walk: Template is looked at again each time).
void classify_tracks(const World& w) {
    uintptr_t reg = 0;
    if (!rd(w.sys + E.system_registry, &reg) || !reg) return;
    for (auto& k : g_tracks.t)
        if (k.handle && k.kind != TrackKind::Program) k.kind = get_program(reg, k.program) ? TrackKind::Program : TrackKind::Template;
}

// impact_release's requests of the last calls, made now (no world job runs in a Pre): the instance looked at again.
void do_asks(World& w) {
    for (uint32_t i = 0; i < g_asks.n; ++i) {
        const ReleaseAsk a = g_asks.v[i];
        if (kiln::retire::gone(a.owner)) continue;
        uint8_t* inst = instance(w.sys, a.id);
        uint32_t entity = 0, program = 0;
        uint8_t flags = 0;
        if (!inst || !rd(reinterpret_cast<uintptr_t>(inst) + E.inst_entity, &entity) ||
            !rd(reinterpret_cast<uintptr_t>(inst) + E.inst_program, &program) || !read_bytes(inst + E.inst_flags, &flags, 1) ||
            program != a.program || entity != a.entity)
            continue;  // it ended meanwhile (the id's generation has 128 values: the program and entity must match too)
        const Fate f = fate_at(w.world, entity, flags, a.id);
        if (release_verdict(f, flags, f == Fate::Gone && entity_exists(entity)) != Verdict::Release) continue;
        if (schedule_end(w.sys, a.id, inst)) {
            ++g_tc.by_call;
            if (Watched* r = g_watch.get(key_of(1, a.id), a.id)) r->released = 1;
            note(KILN_IMPACT_NOTE_RELEASED, 0, a.owner, w, inst);
        } else {
            ++g_tc.refused;
        }
    }
    g_asks.clear();
}

// The tracked instances looked at again (at most kWatchChecks, round robin): ended ones go, an orphan is noted the first
// time it is seen, and a track's release rule ends it once it has been orphaned long enough.
void watch_check(World& w, uint32_t now) {
    constexpr uint32_t N = static_cast<uint32_t>(sizeof g_watch.e / sizeof g_watch.e[0]);
    uint32_t checks = 0, k = 0;
    for (; k < N && checks < kWatchChecks && g_watch.used(); ++k) {
        Watched& r = g_watch.e[(g_watch_cursor + k) & (N - 1)];
        if (!r.key) continue;
        ++checks;
        uint8_t* inst = instance(w.sys, r.id);
        uint32_t program = 0, entity = 0;
        uint8_t flags = 0;
        if (!inst || !rd(reinterpret_cast<uintptr_t>(inst) + E.inst_program, &program) ||
            !rd(reinterpret_cast<uintptr_t>(inst) + E.inst_entity, &entity) || !read_bytes(inst + E.inst_flags, &flags, 1)) {
            g_watch.erase(&r);  // ended (the lookup checks the id's generation: a reused slot is another instance)
            continue;
        }
        // decided by what the slot holds now: its own impact entity, never the one recorded (impact_watch.h watch_look)
        const WatchLook l = watch_look(
            r, g_tracks, now, program, entity, flags, [&](uint32_t e) { return fate_at(w.world, e, flags, r.id); },
            [](uint32_t e) { return entity_exists(e); });
        if (l.erase) {
            g_watch.erase(&r);
            continue;
        }
        if (l.noted) ++g_tc.seen, note(KILN_IMPACT_NOTE_ORPHANED, 0, 0, w, inst);
        if (!l.release) continue;
        r.released = 1;  // asked once: one the game did not take is not asked again (counted, logged in the minute's line)
        if (schedule_end(w.sys, r.id, inst)) {
            ++g_tc.by_rule;
            note(KILN_IMPACT_NOTE_RELEASED, l.rule->handle, l.rule->owner, w, inst);
        } else {
            ++g_tc.refused;
        }
    }
    g_watch_cursor = (g_watch_cursor + k) & (N - 1);
}

// The pool walked for instances the tracks cover that Kiln did not see made (made before the track, or beyond a Pre's
// budget): recorded, with what their entity says when it still lives. False on a fault.
bool watch_sweep(World& w) {
    classify_tracks(w);
    if (!g_tracks.any()) return true;
    const bool by_template = g_tracks.by_template();
    uint32_t looks = 0;
    uint64_t visited = 0;
    bool bad = false;
    g_sweep.begin();
    if (!walk(w.sys, [&](uintptr_t slot) {
            if (!g_sweep.take()) return;
            const uintptr_t inst = slot + static_cast<uintptr_t>(c_slot_program - E.inst_program);
            uint32_t id = 0, program = 0, entity = 0;
            if (!rd(inst, &id) || !rd(inst + E.inst_program, &program) || !rd(inst + E.inst_entity, &entity)) return void(bad = true);
            const bool by_program = g_tracks.program_tracked(program);
            if ((!by_program && !by_template) || g_watch.get(key_of(1, id), id)) return;
            if (looks >= kSweepLooks) return g_sweep.stop();  // the next walk goes on from here
            ++looks;
            watch_new(w, id, program, entity, by_program);
        }, &visited) || bad) {
        fault("the instance pool");
        return false;
    }
    g_sweep.end();
    return true;
}

void to_abi(const InstanceView& v, KilnImpactInstance* o) {
    const uint32_t size = o->size;
    std::memset(o, 0, sizeof *o);
    o->size = size;
    o->impact_id = v.id, o->program_id = v.program, o->flags = v.flags;
    o->self = v.self, o->root = v.root, o->parent = v.parent, o->target = v.target;
    o->fate = v.fate, o->reason = v.reason, o->age_ms = v.age_ms, o->orphaned_ms = v.orphaned_ms;
    o->has_template = v.has_template, o->tracked = v.tracked, o->has_program = v.has_program;
    std::memcpy(o->program.b, v.program_guid, 16);
    std::memcpy(o->template_guid.b, v.tmpl, 16);
}

// "843 x 0c3a7176-... (the game's generic melee hit: ...) made by X (root Y), 612 within a minute of a load or teleport;
// ..." for the top 5 (program, maker) pairs of the last count.
std::string orphan_list(const World& w) {
    PairTop top[5], early[64];
    const size_t n = w.orphans.top(top, 5), ne = w.early.top(early, 64);
    std::string list;
    for (size_t i = 0; i < n; ++i) {
        const std::string g = guid_of(w.sys, top[i].program);
        uint32_t e = 0;
        for (size_t k = 0; k < ne; ++k)
            if (early[k].program == top[i].program && early[k].maker == top[i].maker) e = early[k].count;
        char b[96];
        std::snprintf(b, sizeof b, "%s%u x ", i ? "; " : "", top[i].count);
        list += b + g + label_of(g, top[i].program) + " " + maker_text(top[i].maker);
        if (e) {
            std::snprintf(b, sizeof b, ", %u of them made within a minute of the world's load or a teleport", e);
            list += b;
        }
    }
    return n ? list : "none";
}

// The orphan count's line: at a warning (why = "75% warning") or once a minute while there are orphans (why = nullptr).
void log_orphans(uint32_t kind, const World& w, const Scan& c, const char* why) {
    const uint32_t orphans = c.gone + c.replaced;
    char head[400];
    if (why)
        std::snprintf(head, sizeof head, "kiln.abilities: impact pool (%s world, %s): %u of %u live impact instances are orphaned", kind_name(kind),
                      why, orphans, c.live);
    else
        std::snprintf(head, sizeof head, "kiln.abilities: impact pool (%s world): %u of %u live impact instances are orphaned (%+lld in the last "
                      "minute)", kind_name(kind), orphans, c.live,
                      static_cast<long long>(orphans) - static_cast<long long>(w.last_orphans));
    char body[600];
    std::snprintf(body, sizeof body, ": the game never ends these (%u with their impact entity gone, %u whose impact entity runs another "
                  "instance; %u more are on the game's end list)%s", c.gone, c.replaced, c.ending,
                  c.unchecked ? " (the count looked at the first 8192 instances only)" : "");
    std::string line = std::string(head) + body;
    if (orphans) {
        char k[160];
        std::snprintf(k, sizeof k, "; by program and maker (the maker is known for %u of them, %u made within a minute of the world's load "
                      "or a teleport): ", c.known, c.early);
        line += (kind == KILN_WORLD_SERVER ? std::string(k) : std::string("; by program: ")) + orphan_list(w);
    }
    if (orphans) logw("%s", line.c_str());
    else logi("%s", line.c_str());
    if (!why && kind == KILN_WORLD_SERVER && (w.looked || w.unsampled)) {
        const uint32_t gone = w.first[static_cast<int>(Fate::Gone)], replaced = w.first[static_cast<int>(Fate::Replaced)];
        const uint32_t again = w.second[0] + w.second[1] + w.second[2] + w.second[3];
        const uint32_t reinit = w.second[static_cast<int>(Fate::Replaced)], vanished = w.second[static_cast<int>(Fate::Gone)];
        (gone || replaced || reinit || vanished ? logw : logi)(
            "kiln.abilities: impact pool (server world): new instances since the last line: %llu looked at in the step after their "
            "creation (%llu more not sampled, %llu ended before Kiln looked); at that first look %u had their impact entity gone, %u "
            "had an impact entity that already ran another instance, and %u of the rest had no ImpactInitialized yet. One step "
            "later %u were looked at again (%u had ended): %u had an impact entity running another instance (the impact entity is "
            "running another instance, so this instance is orphaned; %u of them had had no ImpactInitialized), %u had their impact "
            "entity gone without being ended", static_cast<unsigned long long>(w.looked), static_cast<unsigned long long>(w.unsampled),
            static_cast<unsigned long long>(w.ended_unseen), gone, replaced, w.unmarked, again + w.second_ended, w.second_ended, reinit,
            w.reinit_unmarked, vanished);
        for (const auto* pc : {&w.reinit_by, &w.vanished_by}) {
            PairTop top[3];
            const size_t n = pc->top(top, 3);
            if (!n) continue;
            std::string list;
            char e[64];
            for (size_t i = 0; i < n; ++i) {
                std::snprintf(e, sizeof e, "%s%u x ", i ? "; " : "", top[i].count);
                list += e + guid_of(w.sys, top[i].program) + label_of(guid_of(w.sys, top[i].program), top[i].program) + " " +
                        maker_text(top[i].maker);
            }
            logw("kiln.abilities: impact pool (server world): %s one step after their creation: %s",
                 pc == &w.reinit_by ? "instances whose impact entity ran another instance" : "instances whose impact entity was gone",
                 list.c_str());
        }
    }
    if (!why && (w.ended || w.refused)) {
        PairTop top[3];
        const size_t n = w.ended_by.top(top, 3);
        std::string list;
        char e[64];
        for (size_t i = 0; i < n; ++i) {
            std::snprintf(e, sizeof e, "%s%u x ", i ? "; " : "", top[i].count);
            list += e + guid_of(w.sys, top[i].program) + " " + maker_text(top[i].maker);
        }
        logi("kiln.abilities: impact orphan cleanup (%s world): %u orphaned instances put on the game's end list since the last line "
             "(%s)%s", kind_name(kind), w.ended, n ? list.c_str() : "", w.refused ? "; some could not be put there (see the next line)" : "");
        if (w.refused)
            logw("kiln.abilities: impact orphan cleanup (%s world): %u orphaned instances could not be put on the game's end list (it did "
                 "not take them); they stay", kind_name(kind), w.refused);
    }
}

void log_instance(uint32_t kind, uintptr_t world, size_t n, uintptr_t slot, int64_t t, uint32_t now) {
    const uintptr_t inst = slot + static_cast<uintptr_t>(c_slot_program - E.inst_program);
    uint32_t id = 0, entity = 0;
    uint8_t flags = 0;
    if (!rd(inst, &id) || !rd(inst + E.inst_entity, &entity) || !rd(inst + E.inst_flags, &flags)) return fault("an impact instance");
    // since 0.2.0-dev.31.33: what the game can still do with it, and what made it (looked at in the step after its creation)
    std::string made;
    if (c_comp_instance >= 0) {
        uint32_t iid = 0;
        const bool have = impact_of(world, entity, &iid);
        made = std::string("; ") + fate_text(fate_of(flags, have, iid, id));
    }
    if (const MadeInfo* v = kind == KILN_WORLD_SERVER ? g_info.get(key_of(1, id), id) : nullptr) {
        char b[240];
        int k = std::snprintf(b, sizeof b, "; %s", maker_text(v->maker).c_str());
        if (k > 0 && v->has_pos && k < static_cast<int>(sizeof b))
            k += std::snprintf(b + k, sizeof b - k, " at (%.1f, %.1f, %.1f)", v->pos[0], v->pos[1], v->pos[2]);
        if (k > 0 && v->after_load != kNever && k < static_cast<int>(sizeof b))
            k += std::snprintf(b + k, sizeof b - k, ", %.1f s after the world's load", v->after_load / 1000.0);
        if (k > 0 && v->after_teleport != kNever && k < static_cast<int>(sizeof b))
            k += std::snprintf(b + k, sizeof b - k, ", %.1f s after a teleport", v->after_teleport / 1000.0);
        if (k > 0 && k < static_cast<int>(sizeof b))
            std::snprintf(b + k, sizeof b - k, "; at the first look: %s", fate_text(static_cast<Fate>(v->first & 3)));
        made += b;
    }
    char age[48] = "age unknown";
    if (t != kUnknownAge) std::snprintf(age, sizeof age, "age %.1f s", static_cast<double>(-t) / 1000.0);
    // LifeTime of the hit entity (the countdown that should have ended it) and ImpactHierarchy's root (the attacker)
    char life[160] = "no LifeTime";
    uint64_t size = 0;
    if (const auto* lt = static_cast<const uint8_t*>(component(world, kLifeTime, entity, &size)); lt && size >= 19) {
        int64_t v[2] = {};
        uint8_t f[3] = {};
        if (read_bytes(lt, v, sizeof v) && read_bytes(lt + 16, f, 3)) {
            const int64_t now_t = ecs_now(world);
            if (now_t)
                std::snprintf(life, sizeof life, "LifeTime %.2f s, ends in %.2f s (enforce %u, prevent %u, triggered %u)",
                              static_cast<double>(v[0]) / 1e9, static_cast<double>(v[1] - now_t) / 1e9, f[0], f[1], f[2]);
            else
                std::snprintf(life, sizeof life, "LifeTime %.2f s (enforce %u, prevent %u, triggered %u)", static_cast<double>(v[0]) / 1e9,
                              f[0], f[1], f[2]);
        }
    }
    uint32_t root = 0;
    if (const auto* h = static_cast<const uint8_t*>(component(world, kImpactHierarchy, entity, &size)); h && size >= 8)
        read_bytes(h + 4, &root, 4);
    logi("kiln.abilities: impact pool (%s world): [%zu] impact 0x%08x, %s; hit entity %s, %s; attacker/owner %s%s", kind_name(kind),
         n, id, age, entity_text(kind, entity).c_str(), life, entity_text(kind, root).c_str(), made.c_str());
    (void)now;
}

// The top programs by live instances (and, with oldest, up to 20 of the top program's oldest instances).
bool dump(uint32_t kind, World& w, const Reading& r, const char* why, bool oldest) {
    if (g_dump_busy.exchange(true)) return false;  // the other world's thread is dumping: next reading
    struct Release {
        ~Release() { g_dump_busy.store(false); }
    } release;
    g_counts.clear();
    uint64_t visited = 0;
    if (!walk(w.sys, [&](uintptr_t slot) {
            uint32_t program = 0;
            if (rd(slot + c_slot_program, &program)) g_counts.add(program);
        }, &visited)) {
        fault("the instance pool");
        return true;
    }
    Top top[5];
    const size_t n = g_counts.top(top, 5);
    std::string list;
    for (size_t i = 0; i < n; ++i) {
        const std::string g = guid_of(w.sys, top[i].id);
        char b[64];
        std::snprintf(b, sizeof b, "%s%u x ", i ? "; " : "", top[i].count);
        list += b + g + label_of(g, top[i].id);
    }
    logi("kiln.abilities: impact pool (%s world, %s): %.1f%% of %.0f MiB used, %llu live instances; top programs by live "
         "instances: %s (walked %llu instances, %zu programs%s)", kind_name(kind), why, used_pct(r),
         static_cast<double>(r.capacity) / (1024.0 * 1024.0), static_cast<unsigned long long>(r.live),
         n ? list.c_str() : "none", static_cast<unsigned long long>(visited), g_counts.distinct(),
         g_counts.overflow() ? ", more than the list holds" : "");
    if (Scan c; count_orphans(kind, w, &c)) log_orphans(kind, w, c, why);
    if (!oldest || !n) return true;
    g_oldest.clear();
    const uint32_t now = now_ms(), want = top[0].id, idx = index_of(kind);
    if (!walk(w.sys, [&](uintptr_t slot) {
            uint32_t program = 0, id = 0;
            if (!rd(slot + c_slot_program, &program) || program != want) return;
            int64_t t = kUnknownAge;
            if (rd(slot + static_cast<uintptr_t>(c_slot_program - E.inst_program), &id))
                if (const auto* e = g_ages.find(key_of(idx, id))) {
                    const uint64_t s = e->stamp.load(std::memory_order_acquire);
                    if (stamp_id(s) == id) t = -static_cast<int64_t>(age_ms(stamp_ms(s), now));
                }
            g_oldest.offer(slot, t);
        }, &visited)) {
        fault("the instance pool");
        return true;
    }
    logi("kiln.abilities: impact pool (%s world): the %zu oldest live instances of %s (%u live; creation times tracked for "
         "%zu instances, %llu not tracked because the table was full):", kind_name(kind), g_oldest.size(),
         guid_of(w.sys, want).c_str(), top[0].count, g_ages.used(), static_cast<unsigned long long>(g_ages.full()));
    for (size_t i = 0; i < g_oldest.size(); ++i) log_instance(kind, w.world, i + 1, static_cast<uintptr_t>(g_oldest.at(i).key), g_oldest.at(i).t, now);
    return true;
}

void sync_control() {
    const ControlWatcher* w = g_ctl_watcher.load(std::memory_order_acquire);
    if (!w) return;
    // Lock-free fast path: zero contention on ordinary ticks.
    if (w->dump_gen() == g_dump_logged.load(std::memory_order_acquire) &&
        w->off() == g_ctl_off.load(std::memory_order_acquire))
        return;
    std::lock_guard lock(g_ctl_sync_mu);
    const uint32_t dgen = w->dump_gen();
    const uint32_t logged = g_dump_logged.load(std::memory_order_relaxed);
    if (static_cast<int32_t>(dgen - logged) > 0) {
        // Publish g_dump_gen before g_dump_logged so any thread taking the lock-free fast path sees the new generation.
        g_dump_gen.store(dgen, std::memory_order_release);
        g_dump_logged.store(dgen, std::memory_order_release);
        logi("kiln.abilities: impact pool watch: dump requested (kiln/control/impacts)");
    }
    const bool off = w->off();
    if (off != g_ctl_off.load(std::memory_order_relaxed)) {
        // Update g_on before publishing g_ctl_off so any thread taking the lock-free fast path sees consistent state.
        if (off || g_faulted.load(std::memory_order_seq_cst)) {
            g_on.store(false, std::memory_order_seq_cst);
        } else {
            g_on.store(true, std::memory_order_seq_cst);
            if (g_faulted.load(std::memory_order_seq_cst)) g_on.store(false, std::memory_order_seq_cst);
        }
        g_ctl_off.store(off, std::memory_order_release);
        logi(off ? "kiln.abilities: impact pool watch: off (kiln/control/impacts says off)"
                 : "kiln.abilities: impact pool watch: on again (kiln/control/impacts no longer says off)");
    }
}

void step(uint32_t kind) {
    if (g_faulted.load(std::memory_order_relaxed)) return;
    sync_control();
    if (g_ctl_off.load(std::memory_order_acquire)) return;
    World& w = g_world[kind];
    const uintptr_t world = g_api->world(kind);
    if (!world) return;
    // a new session of this world kind: by its session number, as a new world can sit at the old one's address (#108)
    const uint32_t session = g_session[kind].load(std::memory_order_relaxed);
    if (world != w.world || session != w.session) {
        const uint32_t idx = index_of(kind);
        g_sys[idx - 1].store(0);
        g_ages.clear_system(idx);
        w = World{};
        w.world = world;
        w.session = session;
        w.dump_seen = g_dump_gen.load(std::memory_order_acquire);
        w.start_ms = now_ms();
        w.next_log_ms = w.start_ms + kScanEveryMs;
        w.next_scan_ms = w.start_ms + (kind == KILN_WORLD_SERVER && g_cleanup ? kCleanupEveryMs : kScanEveryMs);
        if (kind == KILN_WORLD_SERVER) {  // nothing of the last world's makers: its creations are skipped, not looked at
            g_made_rd.tail = g_made.head.load(std::memory_order_acquire);
            g_info.clear();
            g_makers.clear();
            g_again.clear();
            g_suspects.clear();
            // since 0.2.0-dev.32.37: the last world's tracked instances, notes and requests go; the tracks stay (their
            // kinds are read again from this world's registry)
            g_watch.clear();
            g_notes.clear();
            g_asks.clear();
            for (auto& k : g_tracks.t) k.kind = TrackKind::Unknown;
            g_sweep_now = g_tracks.any();
            g_watch_cursor = 0;
            g_sweep = SweepCursor{};
            g_tc = TrackCounts{};
            g_loss_seen = LossSeen{g_watch.full, g_notes.lost, g_asks.over, 0};
        }
    }
    if (w.layout_bad) return;
    const uint32_t now = now_ms();
    if (kind == KILN_WORLD_SERVER && w.sys && w.announced && c_comp_instance >= 0) {
        if (!g_gameplay_looked) subscribe_teleports();
        do_asks(w);      // since 0.2.0-dev.32.37: impact_release's requests, before the game's next step
        look_at_new(w);  // every Pre: a melee hit's entity lives a few steps
        if (g_tracks.any() || g_watch.used()) {
            if (g_sweep_now || static_cast<int32_t>(now - g_next_sweep_ms) >= 0) {
                g_sweep_now = false;
                g_next_sweep_ms = now + kSweepEveryMs;
                if (!watch_sweep(w)) return;
            }
            if (static_cast<int32_t>(now - g_next_watch_ms) >= 0) {
                g_next_watch_ms = now + kWatchEveryMs;
                watch_check(w, now);
            }
        }
    }
    const bool dump_asked = w.dump_seen != g_dump_gen.load(std::memory_order_acquire);
    if (!dump_asked && static_cast<int32_t>(now - static_cast<uint32_t>(w.next_ms)) < 0) return;
    w.next_ms = now + 500;
    if (!w.sys) {
        const char* n = "impact::ImpactSystem";
        w.sys = g_api->singleton(world, KilnStr{n, std::strlen(n)});
        if (!w.sys) return;
    }
    Reading r{};
    if (!read_pool(w.sys, &r)) return fault("the impact pool's counters");
    if (!w.announced) {
        w.announced = true;
        const Layout l = check_layout(r);
        if (l != Layout::Ok) {
            w.layout_bad = true;
            logw("kiln.abilities: impact pool watch off for the %s world: the pool's layout check failed (%s: used %llu, peak "
                 "%llu, capacity %llu, live %llu, peak live %llu); this game build may differ", kind_name(kind), layout_text(l),
                 static_cast<unsigned long long>(r.used), static_cast<unsigned long long>(r.peak),
                 static_cast<unsigned long long>(r.capacity), static_cast<unsigned long long>(r.live),
                 static_cast<unsigned long long>(r.live_peak));
            return;
        }
        g_sys[index_of(kind) - 1].store(w.sys);
        logi("kiln.abilities: impact pool watch on for the %s world: %.0f MiB, %.1f%% used (peak %.1f%%), %llu live impact "
             "instances (peak %llu); kiln.log warns at 50/75/90%%", kind_name(kind), static_cast<double>(r.capacity) / (1024.0 * 1024.0),
             used_pct(r), peak_pct(r), static_cast<unsigned long long>(r.live), static_cast<unsigned long long>(r.live_peak));
    }
    const double pct = used_pct(r);
    const uint32_t ev = w.th.step(pct);
    if (ev & (kWarn50 | kWarn75 | kWarn90)) {
        logw("kiln.abilities: the %s world's impact memory is %d%% full (%.1f%%: %.1f of %.0f MiB, peak %.1f%%; %llu live impact "
             "instances, peak %llu). When it is full the game drops new hits and attacks (\"could not allocate impact\" in its "
             "log), the world slows down and the game can crash", kind_name(kind), highest(ev), pct,
             static_cast<double>(r.used) / (1024.0 * 1024.0), static_cast<double>(r.capacity) / (1024.0 * 1024.0), peak_pct(r),
             static_cast<unsigned long long>(r.live), static_cast<unsigned long long>(r.live_peak));
        const bool oldest = (ev & (kWarn75 | kWarn90)) && !w.oldest_done;
        char why[32];
        std::snprintf(why, sizeof why, "%d%% warning", highest(ev));
        if (dump(kind, w, r, why, oldest) && oldest) w.oldest_done = true;
    }
    if (ev & kRecovered)
        logi("kiln.abilities: the %s world's impact memory is back under 40%% (%.1f%%; %llu live impact instances)", kind_name(kind),
             pct, static_cast<unsigned long long>(r.live));
    if (dump_asked && !g_faulted.load()) {
        const uint32_t gen = g_dump_gen.load();
        if (dump(kind, w, r, "requested", true)) w.dump_seen = gen;
    }
    // since 0.2.0-dev.31.33: the orphan count, once a minute (every 10 s on the server world with the cleanup on); a line
    // once a minute while there are orphans (and one when they are gone), with what the cleanup ended
    if (c_comp_instance >= 0 && !g_faulted.load() && static_cast<int32_t>(now - w.next_scan_ms) >= 0) {
        const bool clean = kind == KILN_WORLD_SERVER && g_cleanup;
        w.next_scan_ms = now + (clean ? kCleanupEveryMs : kScanEveryMs);
        Scan c;
        if (count_orphans(kind, w, &c, clean)) {
            w.ended += c.ended;
            w.refused += c.refused;
            if (static_cast<int32_t>(now - w.next_log_ms) >= 0) {
                w.next_log_ms = now + kScanEveryMs;
                const uint32_t orphans = c.gone + c.replaced;
                if (orphans || w.ended || w.refused || (w.counted && w.last_orphans)) {
                    log_orphans(kind, w, c, nullptr);
                    w.counted = true;
                }
                w.last_orphans = orphans;
                w.looked = w.unsampled = w.ended_unseen = 0;
                w.ended = w.refused = 0;
                w.ended_by.clear();
                std::fill(std::begin(w.first), std::end(w.first), 0u);
                std::fill(std::begin(w.second), std::end(w.second), 0u);
                w.unmarked = w.second_ended = w.reinit_unmarked = 0;
                w.reinit_by.clear();
                w.vanished_by.clear();
                if (kind == KILN_WORLD_SERVER && (g_tc.seen || g_tc.by_rule || g_tc.by_call || g_tc.refused)) {
                    logi("kiln.abilities: impact tracks (server world): %u tracks cover %u live instances; since the last line %u "
                         "tracked instances were seen orphaned, %u ended by a track's release rule and %u by a mod's release call "
                         "(put on the game's end list)%s", g_tracks.n, g_watch.used(), g_tc.seen, g_tc.by_rule, g_tc.by_call,
                         g_tc.refused ? "; some the game did not take (they stay)" : "");
                    const uint64_t over = g_tc.looked_over;
                    g_tc = TrackCounts{};
                    g_tc.looked_over = over;
                }
                // what the fixed tables could not hold since the last line (a warning: a mod may miss notes or releases)
                if (kind == KILN_WORLD_SERVER) {
                    const LossSeen now_loss{g_watch.full, g_notes.lost, g_asks.over, g_tc.looked_over};
                    const LossSeen& was = g_loss_seen;
                    if (now_loss.full != was.full || now_loss.lost != was.lost || now_loss.over != was.over ||
                        now_loss.looked_over != was.looked_over)
                        logw("kiln.abilities: impact tracks (server world): since the last line %llu tracked instances found no room in "
                             "the 8,192-entry table (not looked at), %llu notes were dropped (1,024 waited undrained), %llu release "
                             "requests were refused (1,024 a step) and %llu new instances were left to the 10 s pool walk",
                             static_cast<unsigned long long>(now_loss.full - was.full),
                             static_cast<unsigned long long>(now_loss.lost - was.lost),
                             static_cast<unsigned long long>(now_loss.over - was.over),
                             static_cast<unsigned long long>(now_loss.looked_over - was.looked_over));
                    g_loss_seen = now_loss;
                }
            }
        }
    }
}

uint32_t KILN_CALL on_gameplay(KilnGameplayEvent* ev, void*) {
    if (ev && ev->kind == KILN_GAMEPLAY_TELEPORTED) g_teleport_ms.store(now_ms(), std::memory_order_relaxed);
    return KILN_GAMEPLAY_KEEP;
}
// Once, from the server world's first Pre with the watch on: "after a teleport" in the makers needs kiln.gameplay.
void subscribe_teleports() {
    g_gameplay_looked = true;
    const auto* gp = static_cast<const KilnGameplayApi*>(g_api->service(KilnStr{KILN_GAMEPLAY_SERVICE, sizeof KILN_GAMEPLAY_SERVICE - 1}, 1));
    KilnHandle h = 0;
    if (!gp || !gp->subscribe || gp->subscribe(g_owner, 1u << KILN_GAMEPLAY_TELEPORTED, &on_gameplay, nullptr, &h) != KILN_OK)
        logi("kiln.abilities: impact pool watch: kiln.gameplay is not there; the makers of new instances leave out the time since a teleport");
}

void KILN_CALL on_pre(const KilnTickInfo* tick, void*) {
    const uint32_t kind = tick && tick->size >= 8 ? tick->world_kind : KILN_WORLD_SERVER;
    if (kind == KILN_WORLD_SERVER && tick && tick->size >= 16) g_step_now = tick->step;
    step(kind);
}

int64_t cst(const char* name) {
    int64_t v = -1;
    return g_api->constant(KilnStr{name, std::strlen(name)}, &v) == KILN_OK ? v : -1;
}

// World starts (on that world's thread, before its first Pre): the session step() keys its per-world state by.
void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (ev && ev->event == KILN_WORLD_STARTED && ev->kind < KILN_WORLD_KINDS)
        g_session[ev->kind].store(ev->session, std::memory_order_relaxed);
}

// since 0.2.0-dev.32.37: the server world's state when the impact_* members may read it (tick thread), else nullptr.
// fates: the caller reads instances' fates (impact.end's Impact offset); the pool's numbers need only impact.pool.
World* ready_world(bool fates = true) {
    if ((fates && !g_usable) || g_faulted.load() || g_ctl_off.load() || !g_on.load()) return nullptr;
    World& w = g_world[KILN_WORLD_SERVER];
    const uintptr_t world = g_api->world(KILN_WORLD_SERVER);
    if (!world || world != w.world || w.session != g_session[KILN_WORLD_SERVER].load(std::memory_order_relaxed) || !w.sys ||
        !w.announced || w.layout_bad)
        return nullptr;
    return &w;
}
bool tick_ok() { return g_api && g_api->on_tick_thread() && !(g_in_call && g_in_call()); }

}  // namespace

void init(const KilnApi* api, KilnOwner owner, VanillaFn is_vanilla, InCallFn in_call) {
    g_api = api;
    g_owner = owner;
    g_is_vanilla = is_vanilla;
    g_in_call = in_call;
    if (!api->feature(KilnStr{"impact.pool", 11}) || !E.has_get_component) {
        logi("kiln.abilities: impact pool watch unavailable on this build (sigdb feature impact.pool)");
        return;
    }
    c_used = cst("impact/alloc.used");
    c_cap = cst("impact/alloc.capacity");
    c_pool = cst("impact/sys.pool");
    c_blocks = cst("impact/sys.blocks");
    c_block_count = cst("impact/sys.block_count");
    c_pool_blocks = cst("impact/pool.blocks");
    c_live = cst("impact/pool.live");
    c_peak = cst("impact/pool.peak");
    c_block_slots = cst("impact/block.slots");
    c_block_cap = cst("impact/block.capacity");
    c_block_live = cst("impact/block.live");
    c_slot_program = cst("impact/slot.program");
    c_world_storage = cst("world.storage");
    c_storage_clock = cst("storage.clock");
    c_storage_period = cst("storage.clock_period");
    // since 0.2.0-dev.31.33 (kiln#116): the game's end path (feature impact.end): without it no makers and no orphan counts
    if (api->feature(KilnStr{"impact.end", 10})) c_comp_instance = cst("impact/comp.instance");
    if (c_comp_instance != 0x14 && c_comp_instance >= 0) c_comp_instance = -1;  // keen::ecs::Impact.impactId on every build seen
    g_settings = impact_settings(read_kiln_json());
    if (!g_settings.note.empty()) logw("kiln.abilities: kiln.json: %s", g_settings.note.c_str());
    // the game's end path: the opt-in cleanup's and, since 0.2.0-dev.32.37, mods' releases (impact_release, track rules)
    g_has_schedule_end = c_comp_instance >= 0 && kiln::gate::functions::abilities::scheduleEnd::is_resolved();
    if (g_settings.orphan_cleanup) {
        if (g_has_schedule_end) {
            g_cleanup = true;
            logi("kiln.abilities: impact orphan cleanup on (kiln.json impacts.orphanCleanup): on the server world, an impact instance "
                 "whose impact entity has been gone for %u s is put on the game's own end list (checked every 10 s)",
                 g_settings.cleanup_after_s);
        } else {
            logw("kiln.abilities: impact orphan cleanup: kiln.json switches it on, but this game build lacks the game's end path "
                 "(sigdb feature impact.end); it stays off");
        }
    }
    // the walk's two sources must agree: the report's blocks/count (ImpactSystem-relative) and PoolAlloc's (pool-relative)
    if (c_used < 0 || c_cap < 0 || c_pool <= 0 || c_live < 0 || c_peak < 0 || c_blocks != c_pool + c_pool_blocks ||
        c_block_count != c_blocks + 8 || c_block_slots < 0 || c_block_cap < 0 || c_block_live < 0 ||
        c_slot_program != E.inst_program + 8) {
        logw("kiln.abilities: impact pool watch off: its sigdb offsets disagree (pool 0x%llx, blocks 0x%llx/0x%llx, slot "
             "program 0x%llx)", static_cast<unsigned long long>(c_pool), static_cast<unsigned long long>(c_blocks),
             static_cast<unsigned long long>(c_pool_blocks), static_cast<unsigned long long>(c_slot_program));
        return;
    }
    char path[1024];
    size_t n = 0;
    if (api->path(KILN_PATH_CONTROL, path, sizeof path, &n) == KILN_OK && n > 0 && n <= sizeof path) {
        auto ctl = std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(path), n)) / L"impacts";
        ControlWatcher* watcher = g_ctl_watcher.load(std::memory_order_acquire);
        if (!watcher) {
            watcher = new ControlWatcher();
            g_ctl_watcher.store(watcher, std::memory_order_release);
        }
        watcher->start(std::move(ctl));
    }
    KilnHandle h = 0;
    api->subscribe_world(owner, &on_world, nullptr, &h);
    api->subscribe_tick(owner, KILN_TICK_PRE, &on_pre, nullptr, &h);
    if (api->size >= offsetof(KilnApi, subscribe_world_tick) + sizeof(void*) && api->subscribe_world_tick)
        api->subscribe_world_tick(owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_pre, nullptr, &h);
    g_on.store(true);
    g_usable = c_comp_instance >= 0;  // since 0.2.0-dev.32.37: the impact_* members (fates need impact.end's offset)
}

void shutdown() {
    if (ControlWatcher* w = g_ctl_watcher.load(std::memory_order_acquire)) w->stop();
}

void on_created(uintptr_t system, uint32_t id, uint32_t program, uint32_t entity) {
    if (!g_on.load(std::memory_order_relaxed)) return;
    const uint32_t idx = system == g_sys[0].load(std::memory_order_relaxed) ? 1 : system == g_sys[1].load(std::memory_order_relaxed) ? 2 : 0;
    if (!idx) return;
    const uint32_t ms = now_ms();
    g_ages.insert_id(key_of(idx, id), id, ms);
    if (idx == 1) g_made.push(id, program, entity, ms);  // the server world: who made it, looked at in its next Pre
}

// ---- since 0.2.0-dev.32.37 (kiln#116): the table's impact_* members (kiln_abilities.h) ----
KilnResult KILN_CALL t_impact_pool(KilnImpactPool* out) {
    if (!out || out->size < sizeof(KilnImpactPool)) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_ok()) return KILN_ERR_WRONG_THREAD;
    World* w = ready_world(false);
    Reading r{};
    if (!w) return KILN_ERR_UNAVAILABLE;
    if (!read_pool(w->sys, &r)) return fault("the impact pool's counters"), KILN_ERR_UNAVAILABLE;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->tracks = g_tracks.n;
    out->live = r.live, out->live_peak = r.live_peak;
    out->used_bytes = r.used, out->peak_bytes = r.peak, out->capacity_bytes = r.capacity;
    return KILN_OK;
}

KilnResult KILN_CALL t_impact_list(uint32_t program_id, KilnImpactInstance* out, uint32_t cap, uint32_t* count) {
    if (!count || (cap && !out)) return KILN_ERR_INVALID_ARGUMENT;
    for (uint32_t i = 0; i < cap; ++i)
        if (out[i].size < sizeof(KilnImpactInstance)) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    if (!tick_ok()) return KILN_ERR_WRONG_THREAD;
    World* w = ready_world();
    if (!w) return KILN_ERR_UNAVAILABLE;
    uint32_t n = 0;
    uint64_t visited = 0;
    bool bad = false;
    if (!walk(w->sys, [&](uintptr_t slot) {
            uint32_t program = 0;
            if (!rd(slot + c_slot_program, &program)) return void(bad = true);
            if (program_id && program != program_id) return;
            if (n < cap) {
                InstanceView v;
                view_of(*w, reinterpret_cast<uint8_t*>(slot + static_cast<uintptr_t>(c_slot_program - E.inst_program)), &v);
                to_abi(v, &out[n]);
            }
            ++n;
        }, &visited) || bad) {
        fault("the instance pool");
        return KILN_ERR_UNAVAILABLE;
    }
    *count = n;
    return KILN_OK;
}

KilnResult KILN_CALL t_impact_get(uint32_t impact_id, KilnImpactInstance* out) {
    if (!out || out->size < sizeof(KilnImpactInstance) || !impact_id) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_ok()) return KILN_ERR_WRONG_THREAD;
    World* w = ready_world();
    if (!w) return KILN_ERR_UNAVAILABLE;
    uint8_t* inst = instance(w->sys, impact_id);
    if (!inst) return KILN_ERR_NOT_FOUND;
    InstanceView v;
    view_of(*w, inst, &v);
    if (v.id != impact_id) return KILN_ERR_NOT_FOUND;
    to_abi(v, out);
    return KILN_OK;
}

KilnResult KILN_CALL t_impact_release(KilnOwner owner, uint32_t impact_id, uint32_t* out_result) {
    if (!out_result || !impact_id) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_ok()) return KILN_ERR_WRONG_THREAD;
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    World* w = ready_world();
    if (!w || !g_has_schedule_end) return KILN_ERR_UNAVAILABLE;
    uint8_t* inst = instance(w->sys, impact_id);
    uint32_t entity = 0, program = 0;
    uint8_t flags = 0;
    if (!inst || !rd(reinterpret_cast<uintptr_t>(inst) + E.inst_entity, &entity) ||
        !rd(reinterpret_cast<uintptr_t>(inst) + E.inst_program, &program) || !read_bytes(inst + E.inst_flags, &flags, 1))
        return KILN_ERR_NOT_FOUND;
    const Fate f = fate_at(w->world, entity, flags, impact_id);
    const Verdict v = release_verdict(f, flags, f == Fate::Gone && entity_exists(entity));
    *out_result = static_cast<uint32_t>(v);
    if (v == Verdict::Release && !g_asks.push(impact_id, program, entity, owner)) return KILN_ERR_BUFFER_TOO_SMALL;
    return KILN_OK;
}

KilnResult KILN_CALL t_impact_track(KilnOwner owner, const KilnImpactTrack* track, KilnHandle* out) {
    if (!track || !out || track->size < sizeof(KilnImpactTrack) || zero16(track->guid.b) || (track->release & ~kReleasableBits) ||
        track->reserved)
        return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    if (!tick_ok()) return KILN_ERR_WRONG_THREAD;
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (!g_usable) return KILN_ERR_UNAVAILABLE;
    if (track->release && !g_has_schedule_end) return KILN_ERR_UNAVAILABLE;
    const uint64_t h = g_tracks.add(owner, track->guid.b, track->release, track->release_after_ms);
    if (!h) return KILN_ERR_BUFFER_TOO_SMALL;
    if (World* w = ready_world()) classify_tracks(*w);
    g_sweep_now = true;  // the instances already live: in the next Pre
    *out = h;
    char g[48];
    const uint8_t* b = track->guid.b;
    std::snprintf(g, sizeof g, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", b[3], b[2], b[1], b[0], b[5],
                  b[4], b[7], b[6], b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]);
    logi("kiln.abilities: impact track %llu for owner %llu: %s%s", static_cast<unsigned long long>(h), static_cast<unsigned long long>(owner),
         g, track->release ? " (Kiln ends its orphans by the track's rule)" : "");
    return KILN_OK;
}

KilnResult KILN_CALL t_impact_untrack(KilnHandle handle) {
    if (!tick_ok()) return KILN_ERR_WRONG_THREAD;
    return g_tracks.remove(handle) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL t_impact_notes(KilnImpactNote* out, uint32_t cap, uint32_t* count) {
    if (!count || (cap && !out)) return KILN_ERR_INVALID_ARGUMENT;
    for (uint32_t i = 0; i < cap; ++i)
        if (out[i].size < sizeof(KilnImpactNote)) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    if (!tick_ok()) return KILN_ERR_WRONG_THREAD;
    Note n;
    uint32_t got = 0;
    while (got < cap && g_notes.pop(&n)) {
        KilnImpactNote& o = out[got++];
        const uint32_t size = o.size;
        std::memset(&o, 0, sizeof o);
        o.size = size;
        o.kind = n.kind, o.track = n.track, o.owner = n.owner, o.step = n.step;
        o.instance.size = sizeof(KilnImpactInstance);
        to_abi(n.v, &o.instance);
    }
    *count = got;
    return KILN_OK;
}

void drop_owner(KilnOwner owner) {
    if (const uint32_t n = owner ? g_tracks.remove_owner(owner) : 0)
        logi("kiln.abilities: impact tracks: owner %llu's %u track(s) dropped", static_cast<unsigned long long>(owner), n);
}

}  // namespace kab::iw
