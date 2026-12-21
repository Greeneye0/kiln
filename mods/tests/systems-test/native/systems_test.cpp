// SPDX-License-Identifier: MIT
// systems-test (native part): the lab test of kiln.world's game-program surface (v4, chapter 06a) through its C table,
// as a native consumer sees it. A plugin for a lab server only: copy kiln-systems-test.dll to <lab>/kiln/plugins/ and
// create <lab>/kiln/control/systems.parallel (the lab parallel switch). Every line it writes starts with
// "systems-test:"; the last one is "systems-test: done, N PASS, M FAIL". No player is needed: the switch forces the
// server world's parallel path (players mask bit 15) for bounded windows.
//
// Schedule (steps from the first Pre, at world step 100 or later, where the world has its directory and has loaded
// at least 10 entities with Health):
//   10        find: the directory (817 game programs, 197 of them client programs with no update in the server world)
//   20-840    the switch: kiln.types system hooks count the threads of a few entity programs' slices; serial, then
//             the switch on for 300 steps (the parallel window), then serial again
//   0         an After wrap on the INIT program init_spawn_time, made at the world's first Pre with a directory (it runs
//             while the world creates its entities)
//   900-1260  wraps, serial: Before/After on fuel_network, Replace on fuel_setup (a kiln.types hook on its update counts
//             the game's runs), a stage that faults, a second Replace; then every wrap goes and the table holds the
//             game's own updates again
//   1300-3712 wraps with the switch on (2,600 steps): Before/After on 4 entity programs (threads, index, counters), then
//             the stress: 4 wraps on entity programs made and removed every 50 steps for 2,000 steps
//   3720-4030 kiln.types under wraps: the profiler still names a wrapped program (wrap_original), and a kiln.types
//             system hook on a wrapped program's update still runs once per slice
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

#include "kiln_api.h"
#include "services/kiln_spawn.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"

namespace {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnWorldApi* W = nullptr;
const KilnTypesApi* T = nullptr;
int g_pass = 0, g_fail = 0;
uint64_t g_start = 0;  // the step of the first Pre with a directory
bool g_done = false;
DWORD g_tick_tid = 0;

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

void say(const char* fmt, ...) {
    char b[1600];
    int n = std::snprintf(b, sizeof b, "systems-test: ");
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b + n, sizeof b - n, fmt, ap);
    va_end(ap);
    g_api->log(g_owner, KILN_LOG_INFO, KilnStr{b, std::strlen(b)});
}

void row(bool ok, const char* fmt, ...) {
    char b[1400];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    (ok ? g_pass : g_fail)++;
    say("%s %s", ok ? "PASS" : "FAIL", b);
}

KilnGameProgramsStatus status() {
    KilnGameProgramsStatus s{};
    s.size = sizeof s;
    W->game_programs_status(&s);
    return s;
}

// ---- threads seen by a slice callback (kiln.types system hooks; later the wraps' own stages) ----
struct Threads {
    std::atomic<uint32_t> tids[16]{};
    std::atomic<uint64_t> calls{0};
    void add(uint32_t tid) {
        calls.fetch_add(1, std::memory_order_relaxed);
        for (auto& t : tids) {
            uint32_t cur = t.load(std::memory_order_relaxed);
            if (cur == tid) return;
            if (cur == 0 && t.compare_exchange_strong(cur, tid)) return;
            if (cur == tid) return;
        }
    }
    int count() const {
        int n = 0;
        for (auto& t : tids) n += t.load() != 0;
        return n;
    }
    bool off(uint32_t tick) const {
        for (auto& t : tids)
            if (t.load() && t.load() != tick) return true;
        return false;
    }
    void reset() {
        for (auto& t : tids) t = 0;
        calls = 0;
    }
};

struct Hooked {
    const char* name;
    KilnHandle handle = 0;
    Threads threads;
};
Hooked g_hooked[] = {{"is_actor_in_shape"}, {"despawn_link"}, {"update_selected_targets_transforms"},
                     {"selected_target_flags"}, {"move_colliders"}, {"server_slot_attachment"},
                     {"environment_sensor"}, {"impact_prepare"}, {"network_level_attribute"},
                     {"base_comfort"}, {"fuel_setup"}, {"fuel_network"}};

void KILN_CALL hook_before(void*, void* user) { static_cast<Hooked*>(user)->threads.add(GetCurrentThreadId()); }

// One window's census over the hooked programs: how many ran, how many ran off the tick thread, distinct threads.
struct Census {
    int ran = 0, off = 0, threads = 0;
    uint64_t calls = 0;
};
Census census(bool reset) {
    Census c;
    std::vector<uint32_t> all;
    for (auto& h : g_hooked) {
        if (!h.handle || !h.threads.calls.load()) continue;
        ++c.ran;
        c.calls += h.threads.calls.load();
        if (h.threads.off(g_tick_tid)) ++c.off;
        for (auto& t : h.threads.tids)
            if (const uint32_t id = t.load(); id && std::find(all.begin(), all.end(), id) == all.end()) all.push_back(id);
        if (reset) h.threads.reset();
    }
    c.threads = static_cast<int>(all.size());
    return c;
}

// ---- S1: the directory ----
// The committed program catalog of this exe (sigdb/programs/server/<sha>.json; the lab's deploy copies it to
// kiln/data/systems-test-catalog.json): every program's live contract (game_program_contract, chapter 06a 9.7) must be
// the catalog's, which is what Kiln.Game's typed views carry. A missing file is a FAIL.
std::string data_file(const char* leaf) {
    char dir[1024];
    size_t len = 0;
    if (g_api->path(KILN_PATH_DATA, dir, sizeof dir - 1, &len) != KILN_OK) return {};
    return std::string(dir, len) + "\\" + leaf;
}
FILE* open_utf8(const std::string& path, const wchar_t* mode);
void catalog_row() {
    std::string text;
    if (FILE* f = open_utf8(data_file("systems-test-catalog.json"), L"rb")) {
        char buf[65536];
        for (size_t n; (n = std::fread(buf, 1, sizeof buf, f)) > 0;) text.append(buf, n);
        std::fclose(f);
    }
    if (W->header.size < offsetof(KilnWorldApi, game_program_contract) + sizeof(void*)) {
        row(false, "contract: kiln.world has no game_program_contract (table %u bytes)", W->header.size);
        return;
    }
    int programs = 0, found = 0, equal = 0;
    std::string first_bad;
    for (size_t at = text.find("\"name\": \""); at != std::string::npos; at = text.find("\"name\": \"", at + 1)) {
        const size_t from = at + 9, to = text.find('"', from);
        const size_t c = text.find("\"contract\": \"0x", to);
        if (to == std::string::npos || c == std::string::npos) break;
        const std::string name = text.substr(from, to - from);
        const uint32_t want = static_cast<uint32_t>(std::strtoul(text.substr(c + 15, 8).c_str(), nullptr, 16));
        ++programs;
        const int32_t i = W->game_program_find(KILN_WORLD_SERVER, KilnStr{name.data(), name.size()});
        if (i < 0) {
            if (first_bad.empty()) first_bad = name + " not found";
            continue;
        }
        ++found;
        uint32_t live = 0;
        if (W->game_program_contract(KILN_WORLD_SERVER, i, &live, nullptr, 0, nullptr) == KILN_OK && live == want) ++equal;
        else if (first_bad.empty()) {
            char b[160];
            std::snprintf(b, sizeof b, "%s: live 0x%08x, catalog 0x%08x", name.c_str(), live, want);
            first_bad = b;
        }
    }
    row(programs == 817 && found == programs && equal == programs,
        "contract: %d of %d programs of the committed catalog have its contract live (%d found; first difference: %s)", equal,
        programs, found, first_bad.empty() ? "none" : first_bad.c_str());
}

void find_rows() {
    const auto s = status();
    int round_trip = 0, bad = 0, game = 0, no_update = 0, rva_bad = 0;
    bool cet = false;
    for (int32_t i = 0; i < static_cast<int32_t>(s.programs[KILN_WORLD_SERVER]); ++i) {
        KilnGameProgramInfo info{};
        info.size = sizeof info;
        if (W->game_program_info(KILN_WORLD_SERVER, i, &info) != KILN_OK) {
            ++bad;
            continue;
        }
        if (W->game_program_find(KILN_WORLD_SERVER, info.name) == i) ++round_trip;
        if (info.flags & KILN_GAME_PROGRAM_GAME) {
            ++game;
            if (info.flags & KILN_GAME_PROGRAM_NO_UPDATE) ++no_update;
            else if (!info.update_rva) ++rva_bad;  // a game update lives in the game's image
        }
        if (std::string(info.name.ptr, info.name.len) == "client_event_tracking")
            cet = (info.flags & KILN_GAME_PROGRAM_NO_UPDATE) && (info.desc_flags & 1);
    }
    row(s.directory[KILN_WORLD_SERVER] && game == 817 && no_update == 197 && s.game_programs[0] == 817 &&
            s.no_update[0] == 197,
        "find: %d game programs, %d client-only (status %u/%u; %u programs in the table)", game, no_update,
        s.game_programs[0], s.no_update[0], s.programs[0]);
    row(round_trip == static_cast<int>(s.programs[0]) && bad == 0 && rva_bad == 0,
        "find: every name of the table finds its own index (%d of %u), every game update has an rva", round_trip,
        s.programs[0]);
    row(cet, "find: client_event_tracking (the tail-jump registration) is a client program with no update here");
    row(W->game_program_find(KILN_WORLD_SERVER, ks("no_such_program")) == -1 &&
            W->game_program_find(KILN_WORLD_PREDICTION, ks("fuel_setup")) == -1 &&
            W->game_program_find(KILN_WORLD_CLIENT, ks("fuel_setup")) == -1,
        "find: unknown names and the world kinds a dedicated server has no table for answer -1");
    catalog_row();
}

void hook_programs() {
    int ok = 0;
    for (auto& h : g_hooked) {
        const int32_t i = T->system_find(ks(h.name));
        if (i < 0 || T->system_hook(g_owner, static_cast<uint32_t>(i), &hook_before, nullptr, &h, &h.handle) != KILN_OK) {
            say("note: no kiln.types hook on %s", h.name);
            h.handle = 0;
            continue;
        }
        ++ok;
    }
    say("kiln.types hooks on %d of %zu entity programs (they count the threads their slices ran on)", ok,
        sizeof g_hooked / sizeof g_hooked[0]);
}

// The parallel switch window (S1): serial, forced, serial.
struct {
    Census serial, forced, after;
    uint16_t mask_before = 0xFFFF, mask_forced = 0xFFFF, mask_after = 0xFFFF;
    bool forced_flag = false;
} g_switch;

// The managed part (and its peer) wait for this file before they use wraps: the native rows count every wrap there is.
FILE* open_utf8(const std::string& path, const wchar_t* mode);
uint32_t g_mark_entity();
void announce_done() {
    char dir[1024];
    size_t len = 0;
    if (g_api->path(KILN_PATH_CONTROL, dir, sizeof dir - 1, &len) != KILN_OK) return;
    // the managed part leaves the mark row's entity alone (its Fuel must reach the save as written)
    if (FILE* f = open_utf8(std::string(dir, len) + "\\systems-native.done", L"w")) {
        std::fprintf(f, "mark %u\n", g_mark_entity());
        std::fclose(f);
    }
}

// ---- S2: wraps ----
std::atomic<uint64_t> g_bad_before{0}, g_bad_after{0};

// What one wrap stage saw: slices, entities, threads, the world thread or not.
struct Seen {
    std::atomic<uint64_t> slices{0}, entities{0}, worker{0};
    Threads threads;
    KilnHandle handle = 0;
    void reset() {
        slices = 0, entities = 0, worker = 0;
        threads.reset();
    }
};
uint32_t ctx_index(const KilnGameSlice* s) { return reinterpret_cast<const uint32_t*>(s->program_ctx)[2]; }
void KILN_CALL st_before(KilnGameSlice* s, void* user) {
    auto* seen = static_cast<Seen*>(user);
    seen->slices.fetch_add(1, std::memory_order_relaxed);
    seen->entities.fetch_add(s->count, std::memory_order_relaxed);
    if (!s->thread_is_world) seen->worker.fetch_add(1, std::memory_order_relaxed);
    seen->threads.add(GetCurrentThreadId());
    if (ctx_index(s) != 0) g_bad_before.fetch_add(1);
}
void KILN_CALL st_after(KilnGameSlice* s, void* user) {
    auto* seen = static_cast<Seen*>(user);
    seen->slices.fetch_add(1, std::memory_order_relaxed);
    seen->entities.fetch_add(s->count, std::memory_order_relaxed);
    if (!s->thread_is_world) seen->worker.fetch_add(1, std::memory_order_relaxed);
    seen->threads.add(GetCurrentThreadId());
    const uint32_t i = ctx_index(s);
    if (i != 0 && i < s->count) g_bad_after.fetch_add(1);
}
void KILN_CALL st_replace(KilnGameSlice* s, void* user) {
    auto* seen = static_cast<Seen*>(user);
    seen->slices.fetch_add(1, std::memory_order_relaxed);
    seen->entities.fetch_add(s->count, std::memory_order_relaxed);
    // the slice is Kiln's: nothing runs, the index stays 0 (the runner accepts it)
}
void KILN_CALL st_fault(KilnGameSlice*, void* user) {
    static_cast<Seen*>(user)->slices.fetch_add(1);
    *reinterpret_cast<volatile int*>(static_cast<uintptr_t>(0x10)) = 1;  // a native fault, on purpose
}
std::atomic<uint64_t> g_hook_runs{0};
void KILN_CALL hook_count(void*, void*) { g_hook_runs.fetch_add(1, std::memory_order_relaxed); }

int32_t prog(const char* name) { return W->game_program_find(KILN_WORLD_SERVER, ks(name)); }
KilnHandle wrap(const char* program, int32_t stage, KilnWrapStageFn fn, void* user, KilnResult* rc = nullptr) {
    KilnHandle h = 0;
    const KilnResult r = W->game_program_wrap(g_owner, KILN_WORLD_SERVER, prog(program), stage, 0, fn, user, &h);
    if (rc) *rc = r;
    if (r != KILN_OK && !rc) say("note: wrap of %s refused (%d)", program, r);
    return h;
}
KilnGameWrapInfo winfo(KilnHandle h) {
    KilnGameWrapInfo i{};
    i.size = sizeof i;
    W->game_wrap_info(h, &i);
    return i;
}
KilnGameProgramInfo pinfo(const char* name) {
    KilnGameProgramInfo i{};
    i.size = sizeof i;
    W->game_program_info(KILN_WORLD_SERVER, prog(name), &i);
    return i;
}

// Every entry of the server world's table holds its descriptor's update (read from the table itself).
void restore_row(const char* when, int wrapped = 0) {
    int64_t table = -1, stride = -1, count_at = -1;
    g_api->constant(ks("world/programs.table"), &table);
    g_api->constant(ks("world/programs.stride"), &stride);
    g_api->constant(ks("world/programs.count"), &count_at);
    const uintptr_t world = g_api->world(KILN_WORLD_SERVER);
    if (table < 0 || stride <= 0 || count_at < 0 || !world) {
        row(false, "restore (%s): the table's constants are not here", when);
        return;
    }
    const uint16_t n = *reinterpret_cast<const uint16_t*>(world + count_at);
    int same = 0, differ = 0, ours = 0;
    for (uint16_t i = 0; i < n; ++i) {
        const uintptr_t e = world + table + i * stride;
        const auto* desc = *reinterpret_cast<const uint8_t* const*>(e);
        const uintptr_t update = *reinterpret_cast<const uintptr_t*>(e + 0x28);
        const uintptr_t own = desc ? *reinterpret_cast<const uintptr_t*>(desc + 0x10) : 0;
        (update == own ? same : differ)++;
        if (W->wrap_original(e)) ++ours;
    }
    row(differ == wrapped && ours == wrapped, "restore (%s): entry+0x28 equals the descriptor's update for %d of %u programs, "
        "%d differ, %d kiln.world trampolines (%d expected)", when, same, n, differ, ours, wrapped);
}

struct {
    Seen fn_before, fn_after, replace, init, fault, fault_after;
    KilnHandle hook = 0;
    uint64_t hook_during = 0, hook_after = 0;
    Seen forced[4][2];
    const char* forced_names[4] = {"is_actor_in_shape", "despawn_link", "impact_prepare", "move_colliders"};
    std::vector<KilnHandle> stress;
    Seen stress_seen[4][2];
    uint64_t stress_slices = 0, stress_cycles = 0, stress_refused = 0;
    uint64_t stress_faults = 0;
} g_w;

// ---- S4: per entity ----
// A Before on 5 programs iterates each slice: the entity ids must equal the job's list, and every read/write slot of
// the program must be the component the game's GetComponent returns for that entity (kiln.world's self-test rule).
struct GameSlice {
    const void* ptr;
    uint64_t size;
};
using GetComponentFn = void (*)(GameSlice* out, uintptr_t world, uint32_t hash, uint32_t entity);
GetComponentFn g_get_component = nullptr;
std::atomic<uintptr_t> g_server_world{0};

struct EntityCheck {
    const char* name;
    KilnHandle handle = 0;
    std::vector<uint32_t> hashes[KILN_GAME_LISTS];  // the descriptor's component hashes (read/write lists)
    std::atomic<uint64_t> slices{0}, rows{0}, id_bad{0}, count_bad{0}, slot_ok{0}, slot_bad{0}, slot_null{0}, worker{0};
    Threads threads;
    void reset() {
        slices = rows = id_bad = count_bad = slot_ok = slot_bad = slot_null = worker = 0;
        threads.reset();
    }
};
EntityCheck g_ec[] = {{"fuel_setup"}, {"fuel_network"}, {"is_actor_in_shape"}, {"move_colliders"}, {"despawn_link"}};
constexpr int kSlotLists[] = {KILN_GAME_LIST_READ, KILN_GAME_LIST_READ_OPT, KILN_GAME_LIST_WRITE, KILN_GAME_LIST_WRITE_OPT};

struct RowCtx {
    KilnGameSlice* slice;
    EntityCheck* ec;
    uint32_t rows;
};
uint32_t KILN_CALL each_check(uint64_t* iter, uint32_t row, KilnEntity e, void* user) {
    auto* rc = static_cast<RowCtx*>(user);
    rc->rows++;
    if (row >= rc->slice->count || e != rc->slice->entity_ids[row * (rc->slice->entity_stride / 4)]) rc->ec->id_bad++;
    const uintptr_t world = g_server_world.load(std::memory_order_relaxed);
    if (!g_get_component || !world) return 0;
    for (int list : kSlotLists)
        for (int32_t i = 0; i < static_cast<int32_t>(rc->ec->hashes[list].size()); ++i) {
            uint32_t size = 0;
            uint8_t writable = 0;
            const void* slot = W->game_slice_slot(rc->slice, iter, list, i, &size, &writable);
            GameSlice got{};
            g_get_component(&got, world, rc->ec->hashes[list][i], e);
            const bool optional = list == KILN_GAME_LIST_READ_OPT || list == KILN_GAME_LIST_WRITE_OPT;
            if (!slot && !(optional && !got.ptr)) rc->ec->slot_null++;
            else if (slot == got.ptr && (!slot || size == got.size)) rc->ec->slot_ok++;
            else rc->ec->slot_bad++;
        }
    return 0;
}
void KILN_CALL st_entity_check(KilnGameSlice* s, void* user) {
    auto* ec = static_cast<EntityCheck*>(user);
    ec->slices++;
    if (!s->thread_is_world) ec->worker++;
    ec->threads.add(GetCurrentThreadId());
    RowCtx rc{s, ec, 0};
    if (W->game_slice_iterate(s, &each_check, &rc) != KILN_OK || rc.rows != s->count) ec->count_bad++;
    ec->rows += rc.rows;
    if (ctx_index(s) != 0) g_bad_before.fetch_add(1);
}

struct EntitySum {
    uint64_t slices = 0, rows = 0, id_bad = 0, count_bad = 0, slot_ok = 0, slot_bad = 0, slot_null = 0, worker = 0;
    int programs = 0, threads = 0;
};
EntitySum entity_sum() {
    EntitySum t;
    std::vector<uint32_t> all;
    for (auto& ec : g_ec) {
        if (!ec.handle) continue;
        t.slices += ec.slices, t.rows += ec.rows, t.id_bad += ec.id_bad, t.count_bad += ec.count_bad;
        t.slot_ok += ec.slot_ok, t.slot_bad += ec.slot_bad, t.slot_null += ec.slot_null, t.worker += ec.worker;
        t.programs += ec.slices > 0;
        for (auto& tid : ec.threads.tids)
            if (const uint32_t id = tid.load(); id && std::find(all.begin(), all.end(), id) == all.end()) all.push_back(id);
    }
    t.threads = static_cast<int>(all.size());
    return t;
}

// The mark: an After on fuel_setup writes one entity's Fuel (a quarter of its maximum away from the current value at
// least: three quarters of it, or one quarter) through its write slot, marked; the next boot finds the entity by
// position and reads it back from the save. The entity is one whose Fuel the game left alone for 24 steps, with a
// maximum of 10 charges or more, so what a well fills or a can drains until the save stays far below the gap.
std::string state_path() {
    char dir[1024];
    size_t len = 0;
    if (g_api->path(KILN_PATH_DATA, dir, sizeof dir - 1, &len) != KILN_OK) return {};
    return std::string(dir, len) + "\\systems-test-mark.txt";
}
FILE* open_utf8(const std::string& path, const wchar_t* mode) {
    wchar_t w[1100];
    if (MultiByteToWideChar(CP_UTF8, 0, path.c_str(), -1, w, 1100) <= 0) return nullptr;
    return _wfopen(w, mode);
}
struct {
    std::atomic<int> done{0};      // 1: written
    std::atomic<uint32_t> entity{0};
    std::atomic<int32_t> before{0}, value{0}, max{0};
    std::atomic<int> rc{-1};
    // dev.29: kiln.world validates an attribute before the game's formulas (game_slice_attr_validate): Fuel (write 0)
    // is one, DynamicFuelSetup (write 1, not an AttributeComponent) is refused by both calls
    std::atomic<int> val_fuel{-1}, val_dyn{-1}, chg_dyn{-1};
    KilnHandle handle = 0;
    std::mutex m;                                // the candidates: Fuel at first sight
    std::unordered_map<uint32_t, int32_t> seen;
    uint64_t first_step = 0;
} g_mark;
uint32_t g_mark_entity() { return g_mark.entity.load(); }
uint32_t KILN_CALL each_mark(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    auto* s = static_cast<KilnGameSlice*>(user);
    uint32_t size = 0;
    uint8_t writable = 0;
    auto* fuel = static_cast<uint8_t*>(W->game_slice_slot(s, iter, KILN_GAME_LIST_WRITE, 0, &size, &writable));  // Fuel
    if (!fuel || size < 16 || !writable) return 0;
    // a well with a transform (read_opt CurrentTransform): the next boot finds it by position
    if (!W->game_slice_slot(s, iter, KILN_GAME_LIST_READ_OPT, 0, nullptr, nullptr)) return 0;
    int32_t cur = 0, max = 0;
    std::memcpy(&cur, fuel + 8, 4);
    std::memcpy(&max, fuel + 12, 4);
    if (max < 640) return 0;
    const int32_t value = cur < max / 2 ? max / 4 * 3 : max / 4;
    {
        std::lock_guard<std::mutex> lock(g_mark.m);
        if (g_mark.first_step == 0) g_mark.first_step = s->step;
        if (s->step < g_mark.first_step + 24) {
            if (g_mark.seen.size() < 512) g_mark.seen.emplace(e, cur);
            return 0;
        }
        const auto it = g_mark.seen.find(e);
        if (it == g_mark.seen.end() || it->second != cur) return 0;  // new, or the game changed it meanwhile
    }
    int expected = 0;
    if (!g_mark.done.compare_exchange_strong(expected, 1)) return 1;
    if (W->header.size >= offsetof(KilnWorldApi, game_slice_attr_validate) + sizeof(void*)) {
        g_mark.val_fuel = W->game_slice_attr_validate(s, iter, KILN_GAME_LIST_WRITE, 0);
        g_mark.val_dyn = W->game_slice_attr_validate(s, iter, KILN_GAME_LIST_WRITE, 1);
        g_mark.chg_dyn = W->game_slice_attr_changed(s, iter, KILN_GAME_LIST_WRITE, 1);
    }
    g_mark.rc = W->game_slice_mark(s, iter, KILN_GAME_LIST_WRITE, 0);
    std::memcpy(fuel + 8, &value, 4);
    g_mark.entity = e, g_mark.before = cur, g_mark.value = value, g_mark.max = max;
    return 1;
}
void KILN_CALL st_mark(KilnGameSlice* s, void*) {
    if (g_mark.done.load()) return;
    W->game_slice_iterate(s, &each_mark, s);
}
struct {
    bool after_restart = false;
    double x = 0, y = 0, z = 0;
    int32_t written = 0, seen = 0, before = 0;
} g_restart;

// The stop row (dev.29): a Before on fuel_network made when the rows are done stays applied until the world stops. At
// KILN_WORLD_STOPPING kiln.world closes admission, restores the entry and waits for the pool's calls in flight (up to
// 2 s); the wrap goes back to PENDING (for the next world). Checked when the process exits (on_unload): the wrap is
// PENDING with no call running, after slices ran in it, and its detail carries the drain's own numbers ("world stop: N in
// flight at the stop, M after the wait (T us)"): M must be 0. A "wrap drain timed out" line in kiln.log is the failure.
struct {
    KilnHandle handle = 0;
    Seen seen;
} g_stop;
void stop_wrap_make() {
    g_stop.handle = wrap("fuel_network", KILN_WRAP_BEFORE, &st_before, &g_stop.seen);
    say("stop row: a Before on fuel_network (wrap %llu) stays applied until the world stops",
        static_cast<unsigned long long>(g_stop.handle));
}
void KILN_CALL on_unload(void*) {
    if (!W || !g_stop.handle) return;
    const KilnGameWrapInfo i = winfo(g_stop.handle);
    const uint64_t slices = g_stop.seen.slices.load(), worker = g_stop.seen.worker.load();
    const int threads = g_stop.seen.threads.count();
    unsigned at_stop = 0, after = 1;
    long long us = -1;
    const bool numbers = std::sscanf(i.detail, "world stop: %u in flight at the stop, %u after the wait (%lld us)", &at_stop,
                                     &after, &us) == 3;
    row(i.state == KILN_WRAP_PENDING && i.running == 0 && !i.gone && slices > 0 && i.faults == 0 && numbers && after == 0,
        "stop: a wrap applied when the world stopped went back to PENDING with 0 calls running, every in-flight stage drained "
        "(state %u, running %u, %llu slices ran in it before the stop on %d thread(s), %llu off the tick thread; the drain: "
        "%u in flight at the stop, %u after the wait, %lld us; detail \"%s\")",
        i.state, i.running, static_cast<unsigned long long>(slices), threads, static_cast<unsigned long long>(worker), at_stop,
        after, us, i.detail);
    say("stop row done, %d PASS, %d FAIL in all", g_pass, g_fail);
}

void entity_phase(uint64_t n) {
    switch (n) {
        case 4040: {
            uintptr_t gc = 0;
            g_api->symbol(ks("GetComponent"), &gc);
            g_get_component = reinterpret_cast<GetComponentFn>(gc);
            g_server_world = g_api->world(KILN_WORLD_SERVER);
            g_bad_before = 0;
            for (auto& ec : g_ec) {
                const int32_t idx = prog(ec.name);
                for (int list : kSlotLists) {
                    KilnStr names[48];
                    const int32_t c = W->game_program_list(KILN_WORLD_SERVER, idx, list, names, 48);
                    for (int32_t i = 0; i < c && i < 48; ++i) ec.hashes[list].push_back(W->component_hash(names[i]));
                }
                ec.handle = wrap(ec.name, KILN_WRAP_BEFORE, &st_entity_check, &ec);
            }
            break;
        }
        case 4042:
            for (auto& ec : g_ec) ec.reset();
            break;
        case 4340: {
            const EntitySum t = entity_sum();
            row(t.programs == 5 && t.rows > 0 && t.id_bad == 0 && t.count_bad == 0,
                "iterate: per-entity ids equal J's id list for %d programs (%llu slices, %llu entities)", t.programs,
                static_cast<unsigned long long>(t.slices), static_cast<unsigned long long>(t.rows));
            row(t.slot_ok > 0 && t.slot_bad == 0 && t.slot_null == 0,
                "slots: %llu of %llu slots equal GetComponent (5 programs, read and write lists)",
                static_cast<unsigned long long>(t.slot_ok), static_cast<unsigned long long>(t.slot_ok + t.slot_bad + t.slot_null));
            row(W->lab_parallel(1, 400) == KILN_OK, "parallel switch on for 400 steps (per entity, forced)");
            break;
        }
        case 4342:
            for (auto& ec : g_ec) ec.reset();
            g_bad_before = 0;
            break;
        case 4740: {
            const EntitySum t = entity_sum();
            row(status().parallel_forced && t.programs == 5 && t.id_bad == 0 && t.count_bad == 0 && t.slot_bad == 0 &&
                    t.slot_null == 0 && t.slot_ok > 0 && t.worker > 0 && t.threads > 1 && g_bad_before == 0,
                "iterate and slots (forced): %llu entities on %d threads (%llu of %llu slices on workers), ids equal J's, "
                "%llu slots equal GetComponent, 0 bad index", static_cast<unsigned long long>(t.rows), t.threads,
                static_cast<unsigned long long>(t.worker), static_cast<unsigned long long>(t.slices),
                static_cast<unsigned long long>(t.slot_ok));
            for (auto& ec : g_ec) W->game_program_unwrap(ec.handle), ec.handle = 0;
            W->lab_parallel(0, 0);
            g_mark.handle = wrap("fuel_setup", KILN_WRAP_AFTER, &st_mark, nullptr);
            break;
        }
        case 4790: {
            W->game_program_unwrap(g_mark.handle);
            const uint32_t e = g_mark.entity.load();
            uint32_t size = 0;
            const auto* fuel = static_cast<const uint8_t*>(e ? W->component(e, W->component_hash(ks("Fuel")), &size) : nullptr);
            int32_t now = -1;
            if (fuel && size >= 16) std::memcpy(&now, fuel + 8, 4);
            KilnVec3 pos{};
            const bool where = e && W->position(e, &pos) == KILN_OK;
            const int32_t value = g_mark.value.load(), before = g_mark.before.load();
            const bool ok = g_mark.done && g_mark.rc == KILN_OK && where && std::abs(now - value) < 400 &&
                            std::abs(now - value) < std::abs(now - before);
            row(ok, "mark: an After on fuel_setup wrote entity %u's Fuel %d -> %d (max %d), marked (%d); now %d",
                e, g_mark.before.load(), g_mark.value.load(), g_mark.max.load(), g_mark.rc.load(), now);
            row(g_mark.val_fuel == KILN_OK && g_mark.val_dyn == KILN_ERR_INVALID_ARGUMENT &&
                    g_mark.chg_dyn == KILN_ERR_INVALID_ARGUMENT,
                "attribute validation: fuel_setup's Fuel is an attribute (validate %d); its DynamicFuelSetup write slot "
                "is refused before the game's formulas (validate %d, changed %d)", g_mark.val_fuel.load(),
                g_mark.val_dyn.load(), g_mark.chg_dyn.load());
            if (ok) {
                if (FILE* f = open_utf8(state_path(), L"w")) {
                    std::fprintf(f, "%.3f %.3f %.3f %d %d %d\n", pos.x, pos.y, pos.z, g_mark.value.load(), now,
                                 g_mark.before.load());
                    std::fclose(f);
                    say("READY restart: stop and start the lab; the next boot reads entity %u's Fuel back from the save", e);
                }
            }
            break;
        }
        case 4800:
            stop_wrap_make();
            g_done = true;
            say("done, %d PASS, %d FAIL", g_pass, g_fail);
            announce_done();
            break;
        default: break;
    }
}

// ---- archetype cost (dev.29, boot B, before the managed rows start): what WhenArchetype's slice-record link and one
// archetype-reading stage cost a step. A census wraps every game program with a counting Before for 60 steps and keeps
// the busiest; then five phases of kCostSteps steps each: P0 no wrap and no link (nothing asked for an archetype in this
// process yet), then twice in turn P1 a Before on the busiest program that reads its slice's archetype every slice (its
// first read puts kiln.world's scoped slice-record link on types/ProgramRunner in the next Pre) and P2 that wrap gone, the
// link still there (taking turns, so a drift of the world's own load over the run does not read as the link's cost). A
// step's time is this plugin's Pre to its Post (the game's step and the other subscribers between).
constexpr uint64_t kCostSteps = 1200;
struct CensusWrap {
    KilnHandle handle = 0;
    std::string name;
    Seen seen;
};
struct {
    std::deque<CensusWrap> census;
    std::string busy;
    uint64_t busy_slices = 0;
    KilnHandle wrap = 0;
    int phase = -1;  // the phase whose steps are timed now (0 P0, 1 P1a, 2 P2a, 3 P1b, 4 P2b), -1 none
    LARGE_INTEGER pre{};
    bool pre_set = false;
    std::vector<float> step_us[5];
    std::mutex mu;
    std::vector<float> call_ns;   // game_slice_archetype, P1
    uint64_t calls = 0, ok = 0, empty = 0, other = 0;  // empty: a slice with no entity (NOT_FOUND, not a failure)
    // P3, the same stage with the lab switch forcing the world's programs onto the workers
    bool forced = false;
    uint64_t f_calls = 0, f_ok = 0, f_off = 0, f_other = 0;
    std::vector<float> f_ns;
} g_cost;
double qpc_us(LARGE_INTEGER a, LARGE_INTEGER b) {
    static LARGE_INTEGER f{};
    if (!f.QuadPart) QueryPerformanceFrequency(&f);
    return static_cast<double>(b.QuadPart - a.QuadPart) * 1e6 / static_cast<double>(f.QuadPart);
}
float pct(std::vector<float> v, double q) {
    if (v.empty()) return -1;
    std::sort(v.begin(), v.end());
    return v[std::min(v.size() - 1, static_cast<size_t>(q * static_cast<double>(v.size())))];
}
void KILN_CALL st_count(KilnGameSlice*, void* user) { static_cast<Seen*>(user)->slices.fetch_add(1, std::memory_order_relaxed); }
void KILN_CALL st_archetype_cost(KilnGameSlice* s, void*) {
    LARGE_INTEGER a{}, b{};
    uintptr_t layout = 0;
    QueryPerformanceCounter(&a);
    const KilnResult rc = W->game_slice_archetype(s, &layout);
    QueryPerformanceCounter(&b);
    std::lock_guard lock(g_cost.mu);
    if (g_cost.forced) {
        ++g_cost.f_calls;
        if (rc == KILN_OK) ++g_cost.f_ok;
        else if (rc != KILN_ERR_NOT_FOUND) ++g_cost.f_other;
        if (!s->thread_is_world) ++g_cost.f_off;
        if (g_cost.f_ns.size() < 200000) g_cost.f_ns.push_back(static_cast<float>(qpc_us(a, b) * 1000.0));
        return;
    }
    ++g_cost.calls;
    if (rc == KILN_OK) ++g_cost.ok;
    else if (rc == KILN_ERR_NOT_FOUND) ++g_cost.empty;
    else ++g_cost.other;
    if (g_cost.call_ns.size() < 200000) g_cost.call_ns.push_back(static_cast<float>(qpc_us(a, b) * 1000.0));
}
void KILN_CALL on_post(const KilnTickInfo*, void*) {
    if (g_cost.phase < 0 || !g_cost.pre_set) return;
    LARGE_INTEGER now{};
    QueryPerformanceCounter(&now);
    g_cost.step_us[g_cost.phase].push_back(static_cast<float>(qpc_us(g_cost.pre, now)));
    g_cost.pre_set = false;
}
// n counts from the restart boot's start; the mark row ran at 10. True when the phase is over.
bool cost_phase(uint64_t n) {
    auto& c = g_cost;
    const uint64_t p0 = 150, p1 = p0 + kCostSteps + 20, p2 = p1 + kCostSteps + 20, p1b = p2 + kCostSteps + 20,
                   p2b = p1b + kCostSteps + 20, end = p2b + kCostSteps + 20;
    const uint64_t p3 = end + 20, p3_end = p3 + 300;  // the archetype stage again, the world's programs on the workers
    if (n == 70) {
        KilnGameProgramsStatus st{};
        st.size = sizeof st;
        W->game_programs_status(&st);
        for (uint32_t i = 0; i < st.programs[KILN_WORLD_SERVER]; ++i) {
            KilnGameProgramInfo pi{};
            pi.size = sizeof pi;
            if (W->game_program_info(KILN_WORLD_SERVER, static_cast<int32_t>(i), &pi) != KILN_OK) continue;
            if (!(pi.flags & KILN_GAME_PROGRAM_GAME) || (pi.flags & KILN_GAME_PROGRAM_NO_UPDATE)) continue;
            auto& w = c.census.emplace_back();
            w.name.assign(pi.name.ptr, pi.name.len);
            if (W->game_program_wrap(g_owner, KILN_WORLD_SERVER, static_cast<int32_t>(i), KILN_WRAP_BEFORE, 0, &st_count,
                                     &w.seen, &w.handle) != KILN_OK)
                w.handle = 0;
        }
        say("cost: a census of %zu game programs for 60 steps", c.census.size());
    } else if (n == 130) {
        for (auto& w : c.census) {
            if (w.seen.slices.load() > c.busy_slices) c.busy_slices = w.seen.slices.load(), c.busy = w.name;
            if (w.handle) W->game_program_unwrap(w.handle);
        }
        say("cost: the busiest program is %s (%llu slices in 60 steps)", c.busy.c_str(),
            static_cast<unsigned long long>(c.busy_slices));
    } else if (n == p0) {
        c.phase = 0;
    } else if (n == p1 - 20) {
        c.phase = -1;
        if (!c.busy.empty()) c.wrap = wrap(c.busy.c_str(), KILN_WRAP_BEFORE, &st_archetype_cost, nullptr);
    } else if (n == p1) {
        c.phase = 1;
    } else if (n == p2 - 20) {
        c.phase = -1;
        if (c.wrap) W->game_program_unwrap(c.wrap);
    } else if (n == p2) {
        c.phase = 2;
    } else if (n == p1b - 20) {
        c.phase = -1;
        if (!c.busy.empty()) c.wrap = wrap(c.busy.c_str(), KILN_WRAP_BEFORE, &st_archetype_cost, nullptr);
    } else if (n == p1b) {
        c.phase = 3;
    } else if (n == p2b - 20) {
        c.phase = -1;
        if (c.wrap) W->game_program_unwrap(c.wrap);
    } else if (n == p2b) {
        c.phase = 4;
    } else if (n == end + 5) {
        // P3: the parallel filter row. The lab switch forces the server world's entity programs onto the game's workers;
        // the scoped capture is per thread, so the stage's reads must come from the slice record there too.
        if (!c.busy.empty()) c.wrap = wrap(c.busy.c_str(), KILN_WRAP_BEFORE, &st_archetype_cost, nullptr);
        {
            std::lock_guard lock(c.mu);
            c.forced = true;
        }
        const KilnResult rc = W->lab_parallel(1, 310);
        if (rc != KILN_OK) say("cost: the lab switch said %d (kiln/control/systems.parallel?)", rc);
    } else if (n == p3_end) {
        if (c.wrap) W->game_program_unwrap(c.wrap);
        W->lab_parallel(0, 0);
        std::lock_guard lock(c.mu);
        row(c.f_calls > 0 && c.f_ok > 0 && c.f_off > 0 && c.f_other == 0,
            "archetype on the workers (forced parallel): %s's stage read %llu archetypes, %llu off the world thread, %llu OK, "
            "%llu other; ns p50/p99 %.0f/%.0f", c.busy.c_str(), static_cast<unsigned long long>(c.f_calls),
            static_cast<unsigned long long>(c.f_off), static_cast<unsigned long long>(c.f_ok),
            static_cast<unsigned long long>(c.f_other), pct(c.f_ns, 0.5), pct(c.f_ns, 0.99));
        return true;
    } else if (n == end) {
        c.phase = -1;
        std::vector<float> calls;
        {
            std::lock_guard lock(c.mu);
            calls = c.call_ns;
        }
        const size_t head = std::min<size_t>(calls.size(), static_cast<size_t>(c.busy_slices / 60 + 1));
        const std::vector<float> first(calls.begin(), calls.begin() + static_cast<ptrdiff_t>(head)),
            later(calls.begin() + static_cast<ptrdiff_t>(head), calls.end());
        auto both = [&](int a, int b) {
            std::vector<float> v = c.step_us[a];
            v.insert(v.end(), c.step_us[b].begin(), c.step_us[b].end());
            return v;
        };
        const std::vector<float> p1all = both(1, 3), p2all = both(2, 4);
        bool sized = true;
        for (const auto& v : c.step_us) sized = sized && v.size() >= kCostSteps / 2;
        row(c.busy_slices > 0 && c.ok > 0 && c.other == 0 && sized,
            "archetype cost: %s (%llu slices in 60 steps); step us p50/p99: P0 no link %.1f/%.1f (%zu steps); P1 link + one "
            "archetype stage %.1f/%.1f (%zu; %.1f then %.1f); P2 link only %.1f/%.1f (%zu; %.1f then %.1f); game_slice_archetype "
            "ns p50/p99: first step (the map) %.0f/%.0f (%zu calls), later (the slice record) %.0f/%.0f (%zu calls); %llu of %llu "
            "OK, %llu empty",
            c.busy.c_str(), static_cast<unsigned long long>(c.busy_slices), pct(c.step_us[0], 0.5), pct(c.step_us[0], 0.99),
            c.step_us[0].size(), pct(p1all, 0.5), pct(p1all, 0.99), p1all.size(), pct(c.step_us[1], 0.5),
            pct(c.step_us[3], 0.5), pct(p2all, 0.5), pct(p2all, 0.99), p2all.size(), pct(c.step_us[2], 0.5),
            pct(c.step_us[4], 0.5), pct(first, 0.5), pct(first, 0.99), first.size(), pct(later, 0.5), pct(later, 0.99),
            later.size(), static_cast<unsigned long long>(c.ok), static_cast<unsigned long long>(c.calls),
            static_cast<unsigned long long>(c.empty));
    }
    return false;
}

// ---- link-only boot (dev.29, round 7): kiln/control/systems-test-link-only and no kiln-types.dll. Nothing else runs: a
// Before on the busiest of a few programs reads its slice's archetype, so kiln.world puts its slice-record link on the
// runner with the checked install as the first detour there (kiln.world subscribes as "world/slice-record" to the runner's
// one hook; kiln.log: "hooks: typed link \"types.programRunner\" on rva ... (... 1 on target, new detour)"), and the reads
// must succeed.
bool g_link_only = false;
void link_only_phase(uint64_t n) {
    auto& c = g_cost;
    if (n == 10) {
        row(T == nullptr, "link-only boot: kiln.types is not loaded (its runner detour is not there)");
        c.busy = "is_actor_in_shape";
        c.wrap = wrap(c.busy.c_str(), KILN_WRAP_BEFORE, &st_archetype_cost, nullptr);
    } else if (n == 600) {
        if (c.wrap) W->game_program_unwrap(c.wrap);
        std::lock_guard lock(c.mu);
        row(c.calls > 0 && c.ok > 0 && c.other == 0,
            "link-only boot: the archetype reads succeed with the slice-record link as the runner's first detour (%llu reads, "
            "%llu OK, %llu empty, %llu other); kiln.log has the checked install's line", static_cast<unsigned long long>(c.calls),
            static_cast<unsigned long long>(c.ok), static_cast<unsigned long long>(c.empty), static_cast<unsigned long long>(c.other));
        g_done = true;
        say("done, %d PASS, %d FAIL", g_pass, g_fail);
        announce_done();
    }
}

// ---- kiln.spawn inside the world's step (dev.29): a native stage asks kiln.spawn to create and to destroy. The empty lab
// server runs its slices inline on the world's own thread, which passes the tick-thread check; kiln.spawn must refuse
// both there (KILN_ERR_WRONG_THREAD: kiln.world's in_program answers 1) and create nothing. A kiln.types system-hook
// callback on the same program does the same and must go through as on dev.28 (one warning per call kind in kiln.log):
// the well it creates is destroyed again from Pre.
struct {
    KilnHandle handle = 0, hook = 0;
    std::atomic<int> calls{0}, on_world{0}, spawn_rc{-1}, destroy_rc{-1};
    std::atomic<uint32_t> spawned{0};
    std::atomic<int> hook_calls{0}, hook_on_world{0}, hook_spawn_rc{-1}, hook_destroy_rc{-1};
    std::atomic<uint32_t> hook_spawned{0};
    int cleanup_rc = -1;
    uint32_t before = 0;
} g_midstep;
const KilnSpawnApi* spawn_api() {
    return static_cast<const KilnSpawnApi*>(g_api->service(ks(KILN_SPAWN_SERVICE), KILN_SPAWN_VERSION));
}
void KILN_CALL st_spawn_midstep(KilnGameSlice* s, void*) {
    const KilnSpawnApi* sp = spawn_api();
    if (!sp || g_midstep.calls.fetch_add(1) != 0) return;  // once
    if (s->thread_is_world) g_midstep.on_world.fetch_add(1);
    KilnSpawnRequest r{};
    r.size = sizeof r;
    r.template_name = ks("Prop_NPC_Water_Well_a");
    r.tag = ks("systems-test-midstep");
    KilnEntity e = 0;
    g_midstep.spawn_rc = sp->spawn(&r, &e);
    g_midstep.spawned = e;
    g_midstep.destroy_rc = sp->destroy(5000);
}
void KILN_CALL hook_spawn_midstep(void*, void*) {
    const KilnSpawnApi* sp = spawn_api();
    if (!sp || g_midstep.hook_calls.fetch_add(1) != 0) return;  // once
    if (GetCurrentThreadId() == g_tick_tid) g_midstep.hook_on_world.fetch_add(1);
    KilnSpawnRequest r{};
    r.size = sizeof r;
    r.template_name = ks("Prop_NPC_Water_Well_a");
    r.tag = ks("systems-test-midstep-hook");
    KilnEntity e = 0;
    g_midstep.hook_spawn_rc = sp->spawn(&r, &e);
    g_midstep.hook_spawned = e;
    g_midstep.hook_destroy_rc = sp->destroy(5000);
}
void midstep_phase(uint64_t n) {
    if (n == 12) {
        const KilnSpawnApi* sp = spawn_api();
        g_midstep.before = sp ? static_cast<uint32_t>(sp->tracked_count()) : 0;
        g_midstep.handle = wrap("fuel_network", KILN_WRAP_BEFORE, &st_spawn_midstep, nullptr);
        const int32_t i = T ? T->system_find(ks("fuel_network")) : -1;
        if (i < 0 || T->system_hook(g_owner, static_cast<uint32_t>(i), &hook_spawn_midstep, nullptr, nullptr, &g_midstep.hook) != KILN_OK)
            g_midstep.hook = 0;
    } else if (n == 58) {
        if (g_midstep.hook) T->system_unhook(g_midstep.hook), g_midstep.hook = 0;
        const KilnSpawnApi* sp = spawn_api();
        if (sp && g_midstep.hook_spawned.load()) g_midstep.cleanup_rc = sp->destroy(g_midstep.hook_spawned.load());  // Pre
    } else if (n == 60) {
        if (g_midstep.handle) W->game_program_unwrap(g_midstep.handle);
        const KilnSpawnApi* sp = spawn_api();
        const uint32_t after = sp ? static_cast<uint32_t>(sp->tracked_count()) : 0;
        row(sp && g_midstep.hook_calls.load() >= 1 && g_midstep.hook_on_world.load() == 1 &&
                g_midstep.hook_spawn_rc.load() == KILN_OK && g_midstep.hook_spawned.load() != 0 &&
                g_midstep.hook_destroy_rc.load() == KILN_ERR_NOT_FOUND && g_midstep.cleanup_rc == KILN_OK,
            "spawn in a system hook: inside a kiln.types system-hook callback on the world's own thread kiln.spawn lets create "
            "(%d, entity %u) and destroy (%d: no such entity) through as on dev.28 (kiln.log warns once per kind); the well "
            "was destroyed again from Pre (%d)",
            g_midstep.hook_spawn_rc.load(), g_midstep.hook_spawned.load(), g_midstep.hook_destroy_rc.load(),
            g_midstep.cleanup_rc);
        row(sp && g_midstep.calls.load() >= 1 && g_midstep.on_world.load() == 1 &&
                g_midstep.spawn_rc.load() == KILN_ERR_WRONG_THREAD && g_midstep.destroy_rc.load() == KILN_ERR_WRONG_THREAD &&
                g_midstep.spawned.load() == 0 && after == g_midstep.before,
            "spawn mid-step: inside a wrap stage on the world's own thread kiln.spawn refuses create (%d) and destroy (%d) "
            "with WRONG_THREAD and creates nothing (stage ran %d time(s), %d on the world thread; tracked %u -> %u)",
            g_midstep.spawn_rc.load(), g_midstep.destroy_rc.load(), g_midstep.calls.load(), g_midstep.on_world.load(),
            g_midstep.before, after);
    }
}

// The boot after the restart: the written well, found by its position, holds the written value (plus what it filled).
void restart_phase(uint64_t n) {
    if (n > 10) {
        midstep_phase(n);
        if (cost_phase(n)) {
            g_done = true;
            say("done, %d PASS, %d FAIL", g_pass, g_fail);
            announce_done();
        }
        return;
    }
    if (n != 10) return;
    stop_wrap_make();
    const uint32_t hash = W->component_hash(ks("Fuel"));
    uint32_t count = 0;
    std::vector<KilnEntity> ents(8192);
    W->find(hash, ents.data(), static_cast<uint32_t>(ents.size()), &count);
    KilnEntity best = 0;
    double best_d = 1e9;
    for (uint32_t i = 0; i < count && i < ents.size(); ++i) {
        KilnVec3 p{};
        if (W->position(ents[i], &p) != KILN_OK) continue;
        const double d = std::abs(p.x - g_restart.x) + std::abs(p.y - g_restart.y) + std::abs(p.z - g_restart.z);
        if (d < best_d) best_d = d, best = ents[i];
    }
    uint32_t size = 0;
    const auto* fuel = static_cast<const uint8_t*>(best ? W->component(best, hash, &size) : nullptr);
    int32_t cur = -1;
    if (fuel && size >= 16) std::memcpy(&cur, fuel + 8, 4);
    const bool close = best_d < 0.5;
    const bool kept = cur >= 0 && std::abs(cur - g_restart.before) > std::abs(cur - g_restart.seen);
    row(close && kept, "mark: a marked Fuel write is in the save after restart: the well at %.1f/%.1f/%.1f (entity %u, "
        "%.2f m off) holds %d; written %d, %d at the last check before the stop, %d before the write", g_restart.x,
        g_restart.y, g_restart.z, best, best_d, cur, g_restart.written, g_restart.seen, g_restart.before);
    std::string p = state_path();
    wchar_t w[1100];
    if (MultiByteToWideChar(CP_UTF8, 0, p.c_str(), -1, w, 1100) > 0) DeleteFileW(w);
    say("restart row done; the archetype cost phases follow (about %llu steps)",
        static_cast<unsigned long long>(5 * kCostSteps + 450));
}

// ---- S3: kiln.types under wraps ----
struct {
    Seen setup, net_before;
    KilnHandle hook = 0;
    uint64_t calls0 = 0;
} g_id;
uint64_t profiled_calls(const char* name) {
    const int32_t i = T ? T->system_find(ks(name)) : -1;
    KilnSystemInfo si{};
    si.size = sizeof si;
    return i >= 0 && T->system_info(static_cast<uint32_t>(i), &si) == KILN_OK ? si.calls : 0;
}
void identity_phase(uint64_t n) {
    auto& d = g_id;
    switch (n) {
        case 3720: {
            const bool types_ok = T && T->header.size >= offsetof(KilnTypesApi, external_runner) + sizeof(void*);
            row(types_ok && T->external_runner() == 0, "kiln.types: external_runner %u (no native SET here)",
                types_ok ? T->external_runner() : 99u);
            if (!T) break;
            T->profile(true);
            d.setup.handle = wrap("fuel_setup", KILN_WRAP_BEFORE, &st_before, &d.setup);
            d.net_before.handle = wrap("fuel_network", KILN_WRAP_BEFORE, &st_before, &d.net_before);
            const int32_t i = T->system_find(ks("fuel_network"));
            if (i < 0 || T->system_hook(g_owner, static_cast<uint32_t>(i), &hook_count, nullptr, nullptr, &d.hook) != KILN_OK)
                d.hook = 0;
            break;
        }
        case 3722:  // both wraps live since the last Pre: count from here
            d.setup.reset();
            d.net_before.reset();
            g_hook_runs = 0;
            d.calls0 = profiled_calls("fuel_setup");
            break;
        case 4020: {
            if (!T) break;
            const uint64_t calls = profiled_calls("fuel_setup") - d.calls0, slices = d.setup.slices.load();
            row(slices > 0 && calls == slices && winfo(d.setup.handle).state == KILN_WRAP_ACTIVE,
                "identity: kiln.types' profiler names the wrapped fuel_setup: %llu calls, %llu wrapped slices",
                static_cast<unsigned long long>(calls), static_cast<unsigned long long>(slices));
            const uint64_t hooked = g_hook_runs.load(), wrapped = d.net_before.slices.load();
            row(d.hook && wrapped > 0 && hooked == wrapped,
                "GameSystems.Hook callbacks still run under a wrap: fuel_network's kiln.types hook ran %llu times, its "
                "wrap's Before %llu", static_cast<unsigned long long>(hooked), static_cast<unsigned long long>(wrapped));
            W->game_program_unwrap(d.setup.handle);
            W->game_program_unwrap(d.net_before.handle);
            if (d.hook) T->system_unhook(d.hook), d.hook = 0;
            T->profile(false);
            break;
        }
        case 4022: restore_row("the end"); break;
        default:
            if (n >= 4040) entity_phase(n);
            break;
    }
}

void wraps_phase(uint64_t n) {
    auto& w = g_w;
    switch (n) {
        case 900: {
            const auto s0 = status();
            g_bad_before = g_bad_after = 0;
            w.fn_before.handle = wrap("fuel_network", KILN_WRAP_BEFORE, &st_before, &w.fn_before);
            w.fn_after.handle = wrap("fuel_network", KILN_WRAP_AFTER, &st_after, &w.fn_after);
            w.replace.handle = wrap("fuel_setup", KILN_WRAP_REPLACE, &st_replace, &w.replace);
            KilnResult rc = 0;
            KilnHandle second = 0;
            const KilnResult r2 = W->game_program_wrap(g_owner + 1000, KILN_WORLD_SERVER, prog("fuel_setup"),
                                                       KILN_WRAP_REPLACE, 0, &st_replace, nullptr, &second);
            const auto si = winfo(second);
            row(r2 == KILN_OK && second && si.state == KILN_WRAP_REFUSED && si.reason == KILN_WRAP_REPLACE_TAKEN,
                "a second Replace of fuel_setup is refused: state %u, reason %u, \"%s\"", si.state, si.reason, si.detail);
            (void)rc;
            w.fault.handle = wrap("move_colliders", KILN_WRAP_BEFORE, &st_fault, &w.fault);
            w.fault_after.handle = wrap("move_colliders", KILN_WRAP_AFTER, &st_after, &w.fault_after);
            if (T) {
                const int32_t i = T->system_find(ks("fuel_setup"));
                if (i < 0 || T->system_hook(g_owner, static_cast<uint32_t>(i), &hook_count, nullptr, nullptr, &w.hook) != KILN_OK)
                    w.hook = 0;
            }
            say("wraps made (pending %u, active %u before the Pre)", s0.wraps_pending, s0.wraps_active);
            break;
        }
        case 901: {
            const auto s = status();
            row(winfo(w.fn_before.handle).state == KILN_WRAP_ACTIVE && winfo(w.replace.handle).state == KILN_WRAP_ACTIVE &&
                    winfo(w.init.handle).state == KILN_WRAP_ACTIVE && s.wraps_active == 6 && s.wraps_pending == 0,
                "wraps active after one Pre: %u active, %u pending", s.wraps_active, s.wraps_pending);
            g_hook_runs = 0;
            break;
        }
        case 1200: {
            w.hook_during = g_hook_runs.load();
            const uint64_t b = w.fn_before.slices, a = w.fn_after.slices;
            row(b > 0 && a == b && g_bad_before == 0 && g_bad_after == 0 && pinfo("fuel_network").slices == b,
                "wrap before/after fuel_network: %llu slices (%llu entities), before == after == slices, 0 bad index",
                static_cast<unsigned long long>(b), static_cast<unsigned long long>(w.fn_before.entities.load()));
            row(w.hook && w.replace.slices > 0 && w.hook_during == 0 && pinfo("fuel_setup").slices == w.replace.slices,
                "replace fuel_setup: original ran %llu times in 300 steps (%llu slices replaced), server stepped on",
                static_cast<unsigned long long>(w.hook_during), static_cast<unsigned long long>(w.replace.slices.load()));
            const auto fi = winfo(w.fault.handle);
            row(fi.state == KILN_WRAP_ACTIVE && fi.disabled == KILN_WRAP_FAULT && fi.faults == 1 && w.fault.slices == 1 &&
                    fi.fault_code == 0xC0000005u && w.fault_after.slices > 1 && g_bad_after == 0,
                "a native fault in a stage disables only that stage: faults %llu (0x%08x), the After on the same program ran "
                "%llu slices since", static_cast<unsigned long long>(fi.faults), fi.fault_code,
                static_cast<unsigned long long>(w.fault_after.slices.load()));
            break;
        }
        case 1201:
            for (Seen* s : {&w.fn_before, &w.fn_after, &w.replace, &w.fault, &w.fault_after})
                W->game_program_unwrap(s->handle);
            break;
        case 1202: restore_row("fuel_setup, fuel_network and move_colliders unwrapped; the INIT wrap stays", 1); break;
        case 1250: {
            w.hook_after = g_hook_runs.load() - w.hook_during;
            const KilnGameProgramInfo ii = pinfo("init_spawn_time");
            row((ii.desc_flags & 8) && w.init.slices > 0, "INIT wrap: init_spawn_time (flags 0x%x) After ran %llu slices",
                ii.desc_flags, static_cast<unsigned long long>(w.init.slices.load()));
            row(w.hook_after > 0, "fuel_setup's own update runs again once its Replace is gone (%llu runs in 48 steps)",
                static_cast<unsigned long long>(w.hook_after));
            W->game_program_unwrap(w.init.handle);
            if (w.hook) T->system_unhook(w.hook), w.hook = 0;
            break;
        }
        case 1252: restore_row("every wrap gone"); break;
        case 1300:
            row(W->lab_parallel(1, 2600) == KILN_OK, "parallel switch on for 2,600 steps (threads and stress)");
            g_bad_before = g_bad_after = 0;
            for (int i = 0; i < 4; ++i) {
                w.forced[i][0].handle = wrap(w.forced_names[i], KILN_WRAP_BEFORE, &st_before, &w.forced[i][0]);
                w.forced[i][1].handle = wrap(w.forced_names[i], KILN_WRAP_AFTER, &st_after, &w.forced[i][1]);
            }
            break;
        case 1302:
            for (auto& p : w.forced) p[0].reset(), p[1].reset();
            break;
        case 1700: {
            int off = 0, threads = 0, consistent = 0;
            uint64_t slices = 0, workers = 0;
            std::vector<uint32_t> all;
            for (auto& p : w.forced) {
                slices += p[0].slices;
                workers += p[0].worker;
                if (p[0].threads.off(g_tick_tid)) ++off;
                if (p[0].slices == p[1].slices) ++consistent;
                for (auto& t : p[0].threads.tids)
                    if (const uint32_t id = t.load(); id && std::find(all.begin(), all.end(), id) == all.end()) all.push_back(id);
            }
            threads = static_cast<int>(all.size());
            row(status().parallel_forced && threads > 1 && off >= 1 && workers > 0 && consistent == 4 && g_bad_before == 0 &&
                    g_bad_after == 0,
                "threads (forced): wrapped slices ran on %d threads (%d of 4 programs off the tick thread, %llu of %llu "
                "slices on workers), 0 bad index, Before == After on %d of 4 programs", threads, off,
                static_cast<unsigned long long>(workers), static_cast<unsigned long long>(slices), consistent);
            for (auto& p : w.forced) W->game_program_unwrap(p[0].handle), W->game_program_unwrap(p[1].handle);
            g_bad_before = g_bad_after = 0;
            break;
        }
        default:
            if (n > 1700 && n <= 3700) {  // the stress: 4 wraps made and removed every 50 steps
                if ((n - 1701) % 50 == 0) {
                    if (w.stress.empty()) {
                        for (int i = 0; i < 4; ++i)
                            for (int k = 0; k < 2; ++k) {
                                KilnResult rc = 0;
                                const KilnHandle h = wrap(w.forced_names[i], k ? KILN_WRAP_AFTER : KILN_WRAP_BEFORE,
                                                          k ? &st_after : &st_before, &w.stress_seen[i][k], &rc);
                                if (rc == KILN_OK) w.stress.push_back(h);
                                else ++w.stress_refused;
                            }
                    } else {
                        for (KilnHandle h : w.stress) {
                            const auto i = winfo(h);
                            w.stress_faults += i.faults;
                            W->game_program_unwrap(h);
                        }
                        w.stress.clear();
                        ++w.stress_cycles;
                    }
                }
            } else if (n == 3710) {
                uint64_t b = 0, a = 0;
                bool equal = true;
                for (auto& p : w.stress_seen) {
                    b += p[0].slices, a += p[1].slices;
                    equal &= p[0].slices == p[1].slices;
                }
                const auto s = status();
                row(equal && b > 0 && w.stress_faults == 0 && w.stress_refused == 0 && g_bad_before == 0 && g_bad_after == 0 &&
                        s.wraps_active == 0 && s.wraps_pending == 0 && s.parallel_forced,
                    "stress (forced): 4 programs wrapped and unwrapped every 50 steps for 2,000 steps (%llu cycles): %llu "
                    "slices, Before == After on each, 0 faults, 0 bad index, 0 wraps left", static_cast<unsigned long long>(w.stress_cycles),
                    static_cast<unsigned long long>(b));
                W->lab_parallel(0, 0);
            } else if (n == 3712) {
                restore_row("after the stress");
            } else if (n >= 3720) {
                identity_phase(n);
            }
            break;
    }
}

void KILN_CALL on_pre(const KilnTickInfo* tick, void*) {
    if (g_cost.phase >= 0) {
        QueryPerformanceCounter(&g_cost.pre);
        g_cost.pre_set = true;
    }
    if (g_done || !W) return;
    g_tick_tid = GetCurrentThreadId();
    if (!g_restart.after_restart && !g_w.init.handle && status().directory[KILN_WORLD_SERVER]) {
        // INIT programs run for archetype groups that gain entities: wrap one while the world loads its entities
        g_w.init.handle = wrap("init_spawn_time", KILN_WRAP_AFTER, &st_after, &g_w.init);
        say("INIT wrap on init_spawn_time made at world step %llu", static_cast<unsigned long long>(tick->step));
    }
    if (!g_start) {
        // The world's entities load a while after its first step (no player); the managed part uses the switch at
        // world steps 60-64. Start after both.
        if (tick->step < 100 || tick->step % 25 != 0 || !status().directory[KILN_WORLD_SERVER]) return;
        uint32_t health = 0;
        W->find(W->component_hash(ks("Health")), nullptr, 0, &health);
        if (health < 10) return;
        g_start = tick->step;
        say("start at step %llu (%u entities with Health)", static_cast<unsigned long long>(g_start), health);
    }
    const uint64_t n = tick->step - g_start;
    if (g_link_only) {
        link_only_phase(n);
        return;
    }
    if (g_restart.after_restart) {
        restart_phase(n);
        return;
    }
    switch (n) {
        case 10: find_rows(); break;
        case 20:
            if (T) hook_programs();
            census(true);
            break;
        case 260:  // serial window: 240 steps
            g_switch.serial = census(true);
            g_switch.mask_before = status().players_mask;
            row(W->lab_parallel(1, 0) == KILN_ERR_INVALID_ARGUMENT && W->lab_parallel(1, 3001) == KILN_ERR_INVALID_ARGUMENT,
                "parallel switch refuses windows outside 1..3000 steps");
            row(W->lab_parallel(1, 300) == KILN_OK, "parallel switch: on for 300 steps");
            break;
        case 262: {
            const auto s = status();
            g_switch.mask_forced = s.players_mask;
            g_switch.forced_flag = s.parallel_forced;
            census(true);  // the step that read the mask before it was set
            break;
        }
        case 560: g_switch.forced = census(true); break;  // 298 steps with the bit set
        case 600: {
            const auto s = status();
            g_switch.mask_after = s.players_mask;
            census(true);
            row(!s.parallel_forced && s.players_mask == g_switch.mask_before,
                "parallel switch lets go by itself after its 300 steps: mask 0x%04x", s.players_mask);
            break;
        }
        case 840: {
            g_switch.after = census(true);
            const auto& w = g_switch;
            row(w.mask_before == 0 && w.mask_forced == 0x8000 && w.forced_flag && w.forced.off >= 1 && w.forced.threads > 1 &&
                    w.serial.off == 0 && w.after.off == 0 && w.serial.ran > 0,
                "parallel switch: mask 0x%04x -> 0x%04x, %d programs off the tick thread (%d of the %d hooked ran, on %d "
                "threads); serial before %d off of %d on %d thread(s), after %d off of %d",
                w.mask_before, w.mask_forced, w.forced.off, w.forced.ran, static_cast<int>(sizeof g_hooked / sizeof g_hooked[0]),
                w.forced.threads, w.serial.off, w.serial.ran, w.serial.threads, w.after.off, w.after.ran);
            for (auto& h : g_hooked)
                if (h.handle) T->system_unhook(h.handle), h.handle = 0;
            break;
        }
        default:
            if (n >= 850) wraps_phase(n);
            break;
    }
}

}  // namespace

extern "C" __declspec(dllexport) KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (!api || api->abi_version != KILN_ABI_VERSION) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    info->id = ks("systems-test");
    info->version = ks("0.1.0");
    if (info->size >= offsetof(KilnPluginInfo, on_unload) + sizeof(info->on_unload)) info->on_unload = &on_unload;
    if (info->size >= offsetof(KilnPluginInfo, on_ready) + sizeof(info->on_ready))
        info->on_ready = [](void*) {
            W = static_cast<const KilnWorldApi*>(g_api->service(ks(KILN_WORLD_SERVICE), 4));
            T = static_cast<const KilnTypesApi*>(g_api->service(ks(KILN_TYPES_SERVICE), 1));
            if (!W || W->header.size < offsetof(KilnWorldApi, game_archetype_has) + sizeof(void*)) {
                W = nullptr;
                say("FAIL kiln.world v4 is not here");
                say("done, 0 PASS, 1 FAIL");
                return;
            }
            if (!T || T->header.size < offsetof(KilnTypesApi, system_unhook) + sizeof(void*)) T = nullptr;
            say("kiln.world v4 found (table %u bytes); kiln.types %s", W->header.size, T ? "found" : "missing");
            {  // a done file of an earlier boot must not start the managed part early
                char dir[1024];
                size_t len = 0;
                wchar_t w[1100];
                if (g_api->path(KILN_PATH_CONTROL, dir, sizeof dir - 1, &len) == KILN_OK &&
                    MultiByteToWideChar(CP_UTF8, 0, (std::string(dir, len) + "\\systems-native.done").c_str(), -1, w, 1100) > 0)
                    DeleteFileW(w);
            }
            if (FILE* f = open_utf8(state_path(), L"r")) {
                g_restart.after_restart = std::fscanf(f, "%lf %lf %lf %d %d %d", &g_restart.x, &g_restart.y, &g_restart.z,
                                                      &g_restart.written, &g_restart.seen, &g_restart.before) == 6;
                std::fclose(f);
                if (g_restart.after_restart) say("the boot after the restart: only the mark row runs");
            }
            {  // the link-only boot (kiln/control/systems-test-link-only)
                char dir[1024];
                size_t len = 0;
                if (g_api->path(KILN_PATH_CONTROL, dir, sizeof dir - 1, &len) == KILN_OK)
                    if (FILE* f = open_utf8(std::string(dir, len) + "\\systems-test-link-only", L"r")) {
                        std::fclose(f);
                        g_link_only = true;
                        say("the link-only boot: only the slice-record link row runs");
                    }
            }
        };
    KilnHandle h = 0;
    api->subscribe_tick(owner, KILN_TICK_PRE, &on_pre, nullptr, &h);
    api->subscribe_tick(owner, KILN_TICK_POST, &on_post, nullptr, &h);
    return KILN_OK;
}
