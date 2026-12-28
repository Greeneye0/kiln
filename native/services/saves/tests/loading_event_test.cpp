// SPDX-License-Identifier: MIT
// The LOADING event of saves.cpp (loading_event_test.sh extracts the hook's functions): raised once per load, at the first
// call whose header matches the world file; handled inside the hook on the tick thread, waited for at most 2 s from
// another; the original call is never cancelled and nothing thrown leaves the hook.
#include "../world_save_identity.h"
#include "../loading_window.h"
#include "../new_world.h"
#include "../save_budget.h"

#include "services/kiln_saves.h"
#include <atomic>
#include <cassert>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <deque>
#include <filesystem>
#include <fstream>
#include <functional>
#include <mutex>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

using Header = kiln::saves::WorldFileHeader;
namespace fs = std::filesystem;
using DWORD = unsigned long;
using Ms = std::chrono::milliseconds;

// ---- the game's memory: a server instance with its Save2System ----
struct Instance {
    uint16_t slot = 1;
    uint8_t slot_valid = 1;
} g_instance, g_instance2;
struct Save2 {
    uint8_t result = 0;
    uint8_t guid[16]{};
    uint32_t revision = 0;
    uint16_t slot = 1;
} g_memory;
struct {
    uintptr_t inst_slot_valid = offsetof(Instance, slot_valid);
    uintptr_t s2_result = offsetof(Save2, result);
} O;
uint8_t g_out = 1;  // the load step's result byte

namespace gf::saves::loadSavegameStep {
struct Event { void* out; void* instance; };
struct BeforeEvent {
    void* out;
    void* instance;
    bool cancelled = false;
    void cancel() { cancelled = true; }
};
}  // namespace gf::saves::loadSavegameStep

template <class T> bool rd(uintptr_t at, T* out) {
    std::memcpy(out, reinterpret_cast<const void*>(at), sizeof(T));
    return true;
}
uintptr_t save2_of(uintptr_t) { return reinterpret_cast<uintptr_t>(&g_memory); }
bool read_save2(uintptr_t, uint8_t* guid, uint32_t* revision, uint16_t* slot) {
    std::memcpy(guid, g_memory.guid, 16);
    *revision = g_memory.revision;
    *slot = g_memory.slot;
    return true;
}

// ---- kiln.saves' own state and its threads ----
std::mutex g_mu;
KilnSavesStatus g_st{};
std::vector<KilnSaveEvent> g_events;
bool g_push_throws = false;
uint64_t g_seq = 0;
uint64_t push_event(KilnSaveEvent e) {
    if (g_push_throws) throw std::runtime_error("out of memory");
    e.seq = ++g_seq;
    g_events.push_back(e);
    return e.seq;
}
thread_local DWORD tl_thread = 10;  // the tick thread is 10
DWORD GetCurrentThreadId() { return tl_thread; }
struct Api { bool (*on_tick_thread)(); } g_apiv{[] { return tl_thread == 10; }};
Api* g_api = &g_apiv;
void KILN_CALL pump(uint32_t, void*) {}
std::atomic<KilnSavesPumpFn> g_pump{&pump};
std::atomic<void*> g_pump_user{nullptr};
uint64_t g_pumped_seq = 0;
KilnSaveEvent g_stopped{};
namespace ksaves { void saving_stopped(uint32_t reason); }
struct SYSTEMTIME { unsigned wYear, wMonth, wDay, wHour, wMinute, wSecond; };
void GetSystemTime(SYSTEMTIME* t) { *t = {2026, 12, 27, 22, 15, 16}; }
int64_t unix_ms() { return 1798409716000; }
bool g_in_pump = false;
thread_local bool tl_in_pre = false;
std::function<void()> g_on_pump;  // the managed pump
int g_pumps = 0, g_waits = 0;
void call_pump(uint32_t kind) {
    assert(kind == KILN_SAVE_EVENT_LOADING);
    ++g_pumps;
    if (g_on_pump) g_on_pump();
}
void wait_world_jobs() { ++g_waits; }

ksaves::LoadingWindow g_loading;
struct LoadSeen {
    uintptr_t inst = 0;
    uint8_t guid[16]{};
    uint32_t revision = 0;
} g_load_seen;
std::atomic<uint32_t> g_pre_thread{0};
std::atomic<bool> g_threads_logged{false};
std::atomic<bool> g_loaded{false};
std::atomic<uintptr_t> g_inst{0}, g_save2{0};
std::atomic<uint32_t> g_pending_reason{0};
std::atomic<uint64_t> g_step{0};
std::string u8s(const fs::path& p) { return p.string(); }
std::string guid_text(const uint8_t (&g)[16]) { return std::to_string(g[0]); }
uint64_t g_current_save_seq = 0;
uint32_t g_current_reason = 0;
struct { void clear() {} } g_snapshot_stage;
// the world's size on disk (save_budget.h), which a loaded world sets and a closed one clears
bool g_can_buffer = true;
ksaves::WorldSize g_fit{};
int g_fill_said = 0;
uint64_t g_full_said_seq = UINT64_MAX;
uint32_t g_enlarged = 0, g_left_as_built = 0;
bool g_last_write_worked = false;
bool g_client = false;
fs::path g_world_file, g_save_dir = "saves", g_local_dir;
std::vector<fs::path> g_steam_dirs;
fs::path steam_dir_for(const std::wstring&, const uint8_t (&)[16], uint32_t, bool) { return {}; }

std::vector<std::string> g_log;
void logf(int level, const char* fmt, ...) {
    char b[512];
    va_list a;
    va_start(a, fmt);
    std::vsnprintf(b, sizeof b, fmt, a);
    va_end(a);
    g_log.push_back(std::to_string(level) + " " + b);
}
int warnings() {
    int n = 0;
    for (const auto& l : g_log) n += l.find("no stand-ins") != std::string::npos;
    return n;
}

#include "load.inc"

// ---- the world on disk ----
void put(uint8_t world, uint32_t revision, uint32_t unix_s) {
    fs::create_directories(g_save_dir);
    char bytes[0x24] = "SV2C";
    uint8_t guid[16]{world};
    std::memcpy(bytes + 0x0c, guid, 16);
    std::memcpy(bytes + 0x1c, &revision, 4);
    std::memcpy(bytes + 0x20, &unix_s, 4);
    assert(std::ofstream(g_save_dir / "world0.ksd", std::ios::binary).write(bytes, sizeof bytes));
}
void memory(uint8_t world, uint32_t revision, uint8_t result = 0) {
    g_memory = {};
    g_memory.result = result;
    g_memory.guid[0] = world;
    g_memory.revision = revision;
}
bool step(Instance& at = g_instance) {  // one call of the game's load step; true: the original call was left alone
    gf::saves::loadSavegameStep::BeforeEvent before{&g_out, &at};
    on_load_before(before);
    return !before.cancelled && before.out == &g_out && before.instance == &at;
}
void fresh() {
    drop_world("test");
    g_events.clear();
    g_log.clear();
    g_pumps = g_waits = 0;
    g_on_pump = nullptr;
    g_pump = &pump;
    g_out = 1;
}
// The managed handler: takes the latest event and says done.
void handle() {
    const uint64_t seq = g_events.back().seq;
    assert(g_loading.begin(seq));
    g_loading.done(seq);
}

int main() {
    // A permanent stop is delivered between the two surrounding events even if the game
    // ignores the piece's result. It outlives the last stop request and queue eviction.
    KilnSaveEvent ev{};
    assert(t_next_event(0, &ev) == KILN_ERR_NOT_FOUND);
    ev.kind = KILN_SAVE_EVENT_SAVING;
    auto first = push_event(ev);
    ksaves::saving_stopped(KILN_SAVE_STOP_INCOMPLETE);
    ksaves::saving_stopped(KILN_SAVE_STOP_HOOK);
    ev.kind = KILN_SAVE_EVENT_FAILED;
    auto last = push_event(ev);
    assert(t_next_event(0, &ev) == KILN_OK && ev.seq == first);
    assert(t_next_event(first, &ev) == KILN_OK && ev.kind == KILN_SAVE_EVENT_STOPPED && ev.result == KILN_SAVE_STOP_INCOMPLETE &&
           ev.unix_ms == unix_ms() && g_log.size() == 1 && g_log.front().find("22:15:16 UTC") != std::string::npos);
    assert(t_next_event(ev.seq, &ev) == KILN_OK && ev.seq == last);
    assert(t_next_event(last, &ev) == KILN_ERR_NOT_FOUND);
    drop_world("close");
    g_events.clear();
    assert(t_next_event(first, &ev) == KILN_OK && ev.kind == KILN_SAVE_EVENT_STOPPED);
    uint64_t bound = 0;
    assert(t_set_pump(0, &pump, nullptr, &bound) == KILN_OK && bound == last);
    assert(t_next_event(bound, &ev) == KILN_OK && ev.kind == KILN_SAVE_EVENT_STOPPED && ev.unix_ms == unix_ms());
    g_stopped = {};
    assert(t_next_event(bound, &ev) == KILN_ERR_NOT_FOUND);

    put(1, 42, 900);

    // Nothing is known yet: still writing, no identity, another world's identity, an older revision.
    fresh();
    memory(1, 42, 3);
    assert(step() && g_events.empty());
    memory(0, 0);
    assert(step() && g_events.empty());
    memory(2, 42);
    assert(step() && g_events.empty());
    memory(1, 41);
    assert(step() && g_events.empty());

    // The header is known on the tick thread: the handler runs inside the hook, before the original, without waiting.
    memory(1, 42);
    g_pre_thread = 10;
    bool handled = false;
    g_on_pump = [&] { handle(); handled = true; };
    auto t0 = std::chrono::steady_clock::now();
    assert(step() && handled && g_pumps == 1 && g_waits == 1);
    assert(std::chrono::steady_clock::now() - t0 < Ms(500));
    assert(g_events.size() == 1 && g_events[0].kind == KILN_SAVE_EVENT_LOADING && g_events[0].world_guid[0] == 1 &&
           g_events[0].revision == 42 && g_events[0].world_unix == 900 && (g_events[0].flags & KILN_SAVE_EVENT_HAS_GUID));
    assert(warnings() == 0);
    // ... once for this load, however many calls follow.
    for (int i = 0; i < 20; ++i) assert(step());
    assert(g_events.size() == 1 && g_pumps == 1);
    // The window is gone once the call went on.
    assert(!g_loading.begin(g_events[0].seq));

    // The handler defers (another world's data still open): the hook does not wait on the tick thread, and says so.
    fresh();
    t0 = std::chrono::steady_clock::now();
    assert(step() && g_pumps == 1 && warnings() == 1);
    assert(std::chrono::steady_clock::now() - t0 < Ms(500));

    // Off the tick thread: the tick thread's Pre handles it while the load step waits.
    fresh();
    std::atomic<bool> off_done{false};
    std::thread tick([&] {
        for (;;) {
            std::this_thread::sleep_for(Ms(20));
            std::lock_guard lk(g_mu);
            if (!g_events.empty()) break;
        }
        std::this_thread::sleep_for(Ms(100));
        handle();
        off_done = true;
    });
    g_pre_thread = 10;
    tl_thread = 11;
    assert(step() && g_pumps == 0);
    assert(off_done && warnings() == 0);
    tick.join();

    // Off the tick thread and nobody answers: 2 s at most, then the original, and no stand-ins for this load.
    fresh();
    g_pre_thread = 10;
    t0 = std::chrono::steady_clock::now();
    assert(step() && g_pumps == 0 && warnings() == 1);
    const auto waited = std::chrono::steady_clock::now() - t0;
    assert(waited >= Ms(1900) && waited < Ms(3500));
    assert(!g_loading.begin(g_events.back().seq));

    // It never waits for itself: the tick thread unknown, or this thread the one Pre ran on.
    fresh();
    t0 = std::chrono::steady_clock::now();
    assert(step() && warnings() == 1);
    fresh();
    g_pre_thread = 11;
    assert(step() && warnings() == 1);
    assert(std::chrono::steady_clock::now() - t0 < Ms(500));
    tl_thread = 10;

    // No managed pump: nobody to wait for, nothing said.
    fresh();
    g_pump = nullptr;
    g_pre_thread = 10;
    assert(step() && g_pumps == 0 && warnings() == 0 && g_events.size() == 1);

    // A failed load announces its load again when the game retries it; a load that still steps does not.
    fresh();
    g_on_pump = [&] { handle(); };
    assert(step() && g_events.size() == 1);
    g_out = 1;
    on_load_observe({&g_out, &g_instance});
    assert(step() && g_events.size() == 1);
    g_out = 7;
    on_load_observe({&g_out, &g_instance});
    assert(step() && g_events.size() == 2);

    // A load cancelled by the world's stop, then the same world hosted again: announced again.
    fresh();
    g_on_pump = [&] { handle(); };
    assert(step() && g_events.size() == 1);
    drop_world("the game is closing it");
    assert(g_pre_thread == 0);
    assert(step(g_instance2) && g_events.size() == 2);

    // A second world in the same process.
    fresh();
    g_on_pump = [&] { handle(); };
    assert(step() && g_events.size() == 1);
    put(3, 7, 1000);
    memory(3, 7);
    assert(step(g_instance2) && g_events.size() == 2 && g_events[1].world_guid[0] == 3 && g_events[1].revision == 7);

    // A brand-new world has no file: no event.
    fresh();
    fs::remove(g_save_dir / "world0.ksd");
    memory(4, 0);
    assert(step() && g_events.empty() && g_pumps == 0);

    // Nothing thrown leaves the hook, and the original call is left alone.
    put(1, 42, 900);
    fresh();
    memory(1, 42);
    g_push_throws = true;
    assert(step() && g_events.empty());
    g_push_throws = false;
}
