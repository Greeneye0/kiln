// SPDX-License-Identifier: MIT
// Exercise the production detours; only core services and the original game calls are substituted.
#include "../../core/src/tick.cpp"

namespace {
unsigned originals, posts, disabled_logs;
uintptr_t worlds[KILN_WORLD_KINDS]{};
bool want_post;
__declspec(noinline) uintptr_t original(uintptr_t, uintptr_t, uintptr_t, uintptr_t) {
    ++originals;
    return 123;
}
__declspec(noinline) void original_destroy(uintptr_t) { ++originals; GetTickCount64(); }
void KILN_CALL post(const KilnTickInfo*, void*) { ++posts; }
void __cdecl bad_wait(uintptr_t) { RaiseException(EXCEPTION_ACCESS_VIOLATION, 0, 0, nullptr); }
}

namespace kiln {
double now_ms() { return static_cast<double>(GetTickCount64()); }
const ImageInfo& image() { static ImageInfo i; return i; }
const Paths& paths() { static Paths p; return p; }
KilnOwner world_service_owner() { return 0; }  // no kiln.world service here: a world destroyed before its first step retires nothing
namespace progress_state {
void mark(uint32_t) {}  // progress.json's writer is not part of this probe
}  // namespace progress_state
namespace tasks_svc {
// kiln.tasks (services/tasks.cpp) is not part of this probe: no sessions, edges or tick hops to deliver
void session_started(uint32_t, uint32_t) {}
void post_edge(uint32_t, uint32_t, uint64_t) {}
void session_stopping(uint32_t, uint32_t) {}
void tick_hops(uint32_t) {}
bool tasks_window(uint32_t, bool, kiln::tasks_stats::WindowSnapshot*) { return false; }  // no pool: lines keep their older shape
}  // namespace tasks_svc
// The prediction probe has no local player or game functions in this test host.
namespace svc {
const void* find(std::string_view, uint32_t) { return nullptr; }
}  // namespace svc
namespace gate {
namespace game_functions {
const KilnGateFunctionsApi* table() { return nullptr; }
}  // namespace game_functions
// kiln.gate (services/gate_service.cpp, gate_core.cpp) is not part of this probe: no mod's writes or holds are queued, so a
// world's Gate turn (tick.cpp gate_turn, after its last Pre subscriber) has nothing to apply. The probe checks the tick's own
// fault recovery; a fault inside the Gate's turn is the Gate's (gate_turn catches it, the step goes on).
void turn(uint32_t, uint64_t) {}
}  // namespace gate
namespace hooks::chain {
// kiln.hooks' chains (services/hooks_chain.cpp, which brings the whole hook registry, Zydis and the real log) are not part
// of this probe: no handlers run, so a step has no hook times and no slow hook to name in tick-stats.
void timing_snapshot(timing::Snapshot& out) { out.clear(); }
std::vector<timing::SlowHook> slow_handlers(const timing::Snapshot&, float) { return {}; }
timing::WindowHooks window_handlers(timing::Snapshot&) { return {}; }  // the per-minute hook totals (174a73f4)
}  // namespace hooks::chain
namespace window_clock {
// kiln.window_clock (package 07) is not part of this probe: no window service, so nothing to begin or end
void world_started() {}
void pre(uint64_t) {}
void begin() {}
bool wants_end() { return false; }
void end() {}
void stopping() {}
void stopped() {}
}  // namespace window_clock
namespace log {
void writef(int, const char*, const char* fmt, ...) {
    if (strstr(fmt, "disabled")) ++disabled_logs;
}
}
namespace sigdb {
bool feature(std::string_view) { return false; }
bool symbol(std::string_view, uintptr_t*) { return false; }
bool constant(std::string_view, int64_t*) { return false; }
}
namespace worldinfo {
uintptr_t world(uint32_t k) { return k < KILN_WORLD_KINDS ? worlds[k] : 0; }
void set_world(uint32_t k, uintptr_t w) { worlds[k] = w; }
uintptr_t singleton(uintptr_t, std::string_view) { return 0; }  // tick-stats' client-world lines: no singletons here
}
namespace reg {
uint64_t version() { return 1; }
std::string owner_name(KilnOwner) { return "test"; }
bool owner_alive(KilnOwner) { return true; }
size_t drain_posts() { return 0; }
KilnResult remove(KilnHandle) { return KILN_OK; }
KilnResult add_tick(KilnOwner, int, KilnTickFn, void*, KilnHandle*) { return KILN_OK; }
KilnResult post(KilnOwner, KilnTaskFn, void*) { return KILN_OK; }
std::vector<std::shared_ptr<TickSub>> tick_subs(int phase, KilnHandle* out_next_handle) {
    if (out_next_handle) *out_next_handle = 1;  // no handle was given out
    if (!want_post || phase != KILN_TICK_POST) return {};
    auto s = std::make_shared<TickSub>();
    s->fn = &::post;
    return {s};
}
bool has_tick_sub(KilnHandle, int) { return false; }  // no Post wish is set here, so nothing asks for one
}
namespace guard {
bool task(KilnTaskFn f, void* u, unsigned long*) { f(u); return true; }
bool tick(KilnTickFn f, const KilnTickInfo* i, void* u, unsigned long*) { f(i, u); return true; }
bool copy(void* d, uintptr_t s, size_t n) { memcpy(d, reinterpret_cast<void*>(s), n); return true; }
}
}

int tick_fault_case(unsigned kind, bool post_fault) {
    using namespace kiln::tick;
    auto* mem = static_cast<unsigned char*>(VirtualAlloc(nullptr, 8192, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    if (!mem) return 0;
    DWORD old;
    if (!VirtualProtect(mem + 4096, 4096, PAGE_NOACCESS, &old)) return 0;
    mem[0] = static_cast<unsigned char>(kind);
    g_installed = true;
    g_off_kind = 0;
    g_off_clock = post_fault ? 4 : 4096;
    want_post = true;
    g_wait_jobs = post_fault ? &bad_wait : [](uintptr_t) {};
    if (kind != KILN_WORLD_SERVER) {
        auto s = std::make_shared<Sub>();
        s->kind = kind;
        s->phase = KILN_TICK_POST;
        s->tick = post_fault ? [](const KilnTickInfo*, void*) { bad_wait(0); } : &::post;
        g_subs.push_back(s);
    }
    // the handler is called directly: the link only supplies its continuation (the fake original)
    g_hook.original = reinterpret_cast<void*>(&original);
    g_hook.handle = 1;
    const uintptr_t storage = reinterpret_cast<uintptr_t>(mem);
    const bool first = hk_sim_step(storage, 1, 0, 0) == 123;
    const bool second = hk_sim_step(storage, 1, 0, 0) == 123;
    const bool ok = first && second && originals == 2 && posts == 0 && disabled_logs == 1 && !installed() &&
                    worlds[kind] == 0;
    g_hook = {};
    VirtualFree(mem, 0, MEM_RELEASE);
    return ok;
}

int tick_destroy_fault_case() {
    using namespace kiln::tick;
    unsigned char kind = 0;
    const uintptr_t world = reinterpret_cast<uintptr_t>(&kind);
    worlds[0] = world;
    g_installed = true;
    g_wait_jobs = &bad_wait;
    g_destroy_hook.original = reinterpret_cast<void*>(&original_destroy);
    g_destroy_hook.handle = 1;
    hk_world_destroy(world);
    hk_world_destroy(world);
    const bool ok = originals == 2 && disabled_logs == 1 && worlds[0] == 0 && !installed();
    g_destroy_hook = {};
    return ok;
}
