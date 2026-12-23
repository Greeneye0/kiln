// SPDX-License-Identifier: MIT
// Compile the real api.cpp unload block and boot.cpp exit trigger against deterministic host stubs.
#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cwchar>
#include <filesystem>
#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>
#include "kiln_api.h"
#define WINAPI
#define __try try
#define __except(x) catch (...)
using DWORD = unsigned long;
using LONG = long;
using LONGLONG = long long;
using HANDLE = void*;
constexpr bool TRUE = true, FALSE = false;
constexpr DWORD WAIT_OBJECT_0 = 0, WAIT_TIMEOUT = 258;
constexpr int GENERIC_READ = 1, FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, FILE_SHARE_DELETE = 4;
constexpr int OPEN_EXISTING = 1, FILE_ATTRIBUTE_NORMAL = 1, FILE_BEGIN = 0;
#define INVALID_HANDLE_VALUE reinterpret_cast<HANDLE>(-1)
struct LARGE_INTEGER { LONGLONG QuadPart = 0; };
struct RTL_CRITICAL_SECTION { void* OwningThread = nullptr; };
struct Event { bool set = false; };
Event events[32];
size_t next_event = 0;
double clock_now = 1000;
DWORD thread_id = 1;
std::vector<DWORD> secondary_waits;
HANDLE sequence_event = nullptr;
bool throw_log = false;
bool in_secondary = false;
int logs = 0, file_reads = 0, real_exits = 0, flushes = 0, clock_reads = 0, step_calls = 0;
std::vector<std::string> log_lines;
DWORD flush_wait = 0;
bool stall_flush = false;
enum class StallJob { None, BeforeEntry, InsideHandler };
StallJob stall_job = StallJob::None;
double create_takes_ms = 0, enter_takes_ms = 0;
const char*(KILN_CALL* test_step_fn)(void) = nullptr;
using FARPROC = void (*)(void);
FARPROC GetProcAddress(void* m, const char* name) {
    if (m && name && std::string_view(name) == "kiln_unload_step") return reinterpret_cast<FARPROC>(test_step_fn);
    return nullptr;
}
DWORD GetCurrentThreadId() { return thread_id; }
DWORD GetEnvironmentVariableW(const wchar_t*, wchar_t*, DWORD) { return 0; }
HANDLE CreateEventW(void*, bool, bool, void*) { return &events[next_event++]; }
bool SetEvent(HANDLE h) { if (h) static_cast<Event*>(h)->set = true; return true; }
LONG InterlockedCompareExchange(volatile LONG* p, LONG value, LONG expected) {
    LONG old = *p;
    if (old == expected) *p = value;
    return old;
}
LONG InterlockedExchange(volatile LONG* p, LONG value) { LONG old = *p; *p = value; return old; }
uintptr_t __readgsqword(int) { alignas(void*) static uint8_t peb[0x118]{}; return reinterpret_cast<uintptr_t>(peb); }
HANDLE CreateFileW(const std::filesystem::path::value_type*, int, int, void*, int, int, void*) {
    ++file_reads;
    return INVALID_HANDLE_VALUE;
}
bool GetFileSizeEx(HANDLE, LARGE_INTEGER*) { return true; }
bool SetFilePointerEx(HANDLE, LARGE_INTEGER, void*, int) { return true; }
bool ReadFile(HANDLE, void*, DWORD, DWORD*, void*) { return true; }
bool CloseHandle(HANDLE) { return true; }
bool GetExitCodeThread(HANDLE, DWORD* code) { *code = 0; return true; }
void Sleep(DWORD n) { clock_now += n; }
DWORD GetLastError() { return 0; }
// Threads execute inline for deterministic handler scheduling. A flush can instead remain unsignalled, modelling
// a stuck file write; the exit thread's wait must still end. Nothing copies the sequence's control flow in the test.
HANDLE CreateThread(void*, size_t, DWORD (*fn)(void*), void* arg, DWORD, void*) {
    if (stall_flush && arg == nullptr) return &events[31];
    if (arg != nullptr && stall_job == StallJob::BeforeEntry) {
        clock_now += create_takes_ms;
        return &events[29];
    }
    if (arg != nullptr && enter_takes_ms > 0) clock_now += enter_takes_ms;
    const auto old = thread_id;
    thread_id = 2;
    fn(arg);
    thread_id = old;
    return &events[30];
}
DWORD WaitForSingleObject(HANDLE h, DWORD ms) {
    if (in_secondary && h == sequence_event) {
        secondary_waits.push_back(ms);
        return WAIT_OBJECT_0;  // allow the outer test to continue and verify its remaining work
    }
    if (h == &events[31]) { flush_wait = ms; clock_now += ms; return WAIT_TIMEOUT; }
    if (h != sequence_event && stall_job != StallJob::None) { clock_now += ms; return WAIT_TIMEOUT; }
    return WAIT_OBJECT_0;
}
namespace kiln {
double now_ms() { ++clock_reads; return clock_now; }
struct Paths { std::filesystem::path logs; };
const Paths& paths() { static Paths p; return p; }
struct Config { int log_level = KILN_LOG_TRACE; };
const Config& config() { static Config c; return c; }
namespace crash {
struct Capture {};
void report(const Capture&, const char*, const void*) {}
}
namespace log {
void write(int, const char*, std::string_view text) {
    ++logs;
    log_lines.emplace_back(text);
    if (throw_log) throw std::runtime_error("log fault");
}
void writef(int level, const char* tag, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    write(level, tag, buf);
}
}
namespace caps {
bool flush() { ++flushes; return true; }
void exit_begins();  // below: it notes how far kiln.tasks' exit had got
}
// kiln.tasks (services/tasks.cpp): the exit closes task admission first, for a normal exit only
std::vector<std::string> order;  // what the sequence did, in order: handler names, "park"
namespace tasks_svc {
int exits = 0, refusals = 0, parks = 0;
DWORD park_wait = 0;
double park_takes_ms = 0;  // the park's wait (the fake clock moves)
void exiting() { ++exits; }
void exit_begins() { ++refusals; }
void park(uint32_t wait_ms) {
    ++parks;
    park_wait = wait_ms;
    clock_now += park_takes_ms;
    order.push_back("park");
}
}
namespace tick {
int shutdowns = 0;
void shutdown() { ++shutdowns; }
}
// kiln.caps (services/caps.cpp, since 0.2.0-dev.32.18): a normal exit keeps the rows capabilities.json shows, before
// anything is told to stop (kiln.tasks' cancel, the handlers' teardown)
namespace caps {
int kept = 0, exits_when_kept = -1;  // calls; tasks_svc::exits at the last one
void exit_begins() {
    ++kept;
    exits_when_kept = tasks_svc::exits;
}
// after Kiln's own steps, before the plugins' handlers: what a plugin reports in its on_unload reaches the file
int plugin_phase = 0;
size_t order_at_plugin_phase = 99;  // order.size() at the last call: Kiln's own steps done, no plugin handler yet
void exit_plugins_begin() {
    ++plugin_phase;
    order_at_plugin_phase = order.size();
}
}
#define KLOG_I(...) log::writef(KILN_LOG_INFO, "kiln", __VA_ARGS__)
#define KLOG_W(...) log::writef(KILN_LOG_WARN, "kiln", __VA_ARGS__)
#define KLOG_E(...) log::writef(KILN_LOG_ERROR, "kiln", __VA_ARGS__)
struct LoadedModule { std::string name; KilnPluginInfo info{}; bool own_service = false; void* module = nullptr; };
std::vector<LoadedModule> g_modules;
#include "unload_sequence.inc"
#include "unload_trigger.inc"
}
int failures = 0, checks = 0;
void check(bool ok, const char* name) { ++checks; std::printf("%s %s\n", ok ? "PASS" : "FAIL", name); if (!ok) ++failures; }
void fake_exit(uint32_t) { ++real_exits; }
void KILN_CALL reexit(void*) {
    clock_now += 250;
    in_secondary = true;
    kiln::unload_run(0, "test");
    in_secondary = false;
}
void prepare(void (KILN_CALL* handler)(void*)) {
    using namespace kiln;
    g_modules = {{"test-plugin", {}}};
    g_modules[0].info.size = sizeof(KilnPluginInfo);
    g_modules[0].info.on_unload = handler;
    g_unload_jobs = nullptr;
    g_unload_count = 0;
    g_unload_state = 0;
    g_unload_started_ms = -1;
    g_unload_over = nullptr;
    order.clear();
    tasks_svc::parks = 0;
    tasks_svc::park_wait = 0;
    tasks_svc::park_takes_ms = 0;
    tick::shutdowns = 0;
    next_event = 0;
    for (auto& e : events) e.set = false;
    clock_now = 1000;
    secondary_waits.clear();
    throw_log = false;
    logs = file_reads = real_exits = flushes = clock_reads = step_calls = 0;
    log_lines.clear();
    caps::kept = 0;
    caps::exits_when_kept = -1;
    caps::plugin_phase = 0;
    caps::order_at_plugin_phase = 99;
    stall_flush = false;
    flush_wait = 0;
    stall_job = StallJob::None;
    create_takes_ms = enter_takes_ms = 0;
    test_step_fn = nullptr;
    unload_prepare(true);
    sequence_event = g_unload_over;
    g_exit_next = reinterpret_cast<void*>(&fake_exit);
}
void cleanup() { delete[] kiln::g_unload_jobs; kiln::g_unload_jobs = nullptr; }
void KILN_CALL marker(void*) {}
int tasks_exits_at_handler = -1;
void KILN_CALL tasks_marker(void*) { tasks_exits_at_handler = kiln::tasks_svc::exits; }
int exits_at_service = -1, refusals_at_service = -1, kept_at_service = -1;
void KILN_CALL record_service(void*) {
    exits_at_service = kiln::tasks_svc::exits;
    refusals_at_service = kiln::tasks_svc::refusals;
    kept_at_service = kiln::caps::kept;
    kiln::order.push_back("service");
}
void KILN_CALL record_plugin(void*) { kiln::order.push_back("plugin"); }
double service_takes_ms = 0;
void KILN_CALL slow_service(void*) {
    clock_now += service_takes_ms;
    kiln::order.push_back("service");
}
// Kiln's own service (loaded first, as kiln/services DLLs are) and a plugin, each with an on_unload; then the policy's
// choice: the plugins' handlers called or not.
void prepare_two(bool plugins, void (KILN_CALL* service)(void*) = &record_service) {
    using namespace kiln;
    prepare(&marker);
    delete[] g_unload_jobs;
    g_unload_jobs = nullptr;
    g_unload_count = 0;
    g_unload_over = nullptr;
    g_modules = {{"kiln-engine.dll", {}, true}, {"a-plugin.dll", {}, false}};
    for (auto& m : g_modules) m.info.size = sizeof(KilnPluginInfo);
    g_modules[0].info.on_unload = service;
    g_modules[1].info.on_unload = &record_plugin;
    tasks_svc::exits = tasks_svc::refusals = 0;
    exits_at_service = refusals_at_service = kept_at_service = -1;
    unload_prepare(plugins);
    sequence_event = g_unload_over;
}
std::string joined() {
    std::string s;
    for (const auto& o : kiln::order) s += (s.empty() ? "" : " ") + o;
    return s;
}
int main() {
    // kiln.tasks: a normal exit seals task admission before any on_unload handler runs; also with no handler at all;
    // never on a non-zero exit (a crash must not touch the pool's locks)
    prepare(&tasks_marker);
    kiln::tasks_svc::exits = kiln::tasks_svc::refusals = 0;
    kiln::exit_call(0);
    check(kiln::tasks_svc::exits == 1 && kiln::tasks_svc::refusals == 1 && tasks_exits_at_handler == 1,
          "kiln.tasks: a normal exit closes task admission once, before the on_unload handlers");
    check(kiln::caps::kept == 1 && kiln::caps::exits_when_kept == 0,
          "kiln.caps: a normal exit keeps capabilities.json's rows once, before kiln.tasks cancels and before any handler");
    cleanup();
    prepare(&marker);
    kiln::g_unload_count = 0;  // nothing registered an on_unload
    kiln::tasks_svc::exits = 0;
    kiln::unload_run(0, "test");
    check(kiln::tasks_svc::exits == 1, "kiln.tasks: closed also when no on_unload handler exists");
    cleanup();
    prepare(&marker);
    kiln::tasks_svc::exits = kiln::tasks_svc::refusals = 0;
    kiln::exit_call(42);
    check(kiln::tasks_svc::exits == 0 && kiln::tasks_svc::refusals == 1,
          "kiln.tasks: a non-zero exit only closes admission (lock-free); it does not seal the pool");
    check(kiln::caps::kept == 0 && kiln::caps::plugin_phase == 0,
          "kiln.caps: a non-zero exit does not touch the registry (no lock, no allocation)");
    cleanup();
    prepare(&reexit);
    kiln::exit_call(0);
    check(secondary_waits.size() == 1 && secondary_waits[0] == 13750,
          "second exit waits remaining handler + 500 ms park + 2000 ms flush + 500 ms log + 1000 ms margin from sequence "
          "start");
    check(kiln::g_unload_state == 2 && static_cast<Event*>(sequence_event)->set && real_exits == 1 && flushes == 1,
          "reentrant exit leaves the whole sequence completed");
    cleanup();
    prepare(&marker);
    throw_log = true;
    kiln::exit_call(0);
    check(kiln::g_unload_state == 2 && static_cast<Event*>(sequence_event)->set && real_exits == 1,
          "fault in the sequence marks done and signals before continuing the real exit");
    throw_log = false;
    in_secondary = true;
    kiln::unload_run(0, "test");
    in_secondary = false;
    check(secondary_waits.empty(), "exit after a sequence fault does not wait for an abandoned sequence");
    cleanup();
    prepare(&marker);
    stall_flush = true;
    kiln::exit_call(0);
    check(flush_wait == 2000 && kiln::g_unload_state == 2 && real_exits == 1,
          "a stuck last file write is abandoned after 2000 ms so the second caller bound is real");
    cleanup();
    prepare(&marker);
    throw_log = true;  // a crash must not even try the logger, much less wait on its lock
    kiln::exit_call(42);
    check(logs == 0 && file_reads == 0 && flushes == 0 && clock_reads == 0 && secondary_waits.empty() &&
              kiln::g_unload_state == 2 && static_cast<Event*>(sequence_event)->set && real_exits == 1,
          "non-zero exit does no log, polling, clock or handler work and marks done");
    cleanup();
    prepare(&marker);
    kiln::g_unload_state = 1;  // another thread is already in the normal sequence when this thread crashes
    in_secondary = true;
    kiln::exit_call(23);
    in_secondary = false;
    check(secondary_waits.empty() && logs == 0 && clock_reads == 0 && kiln::g_unload_state == 2 &&
              static_cast<Event*>(sequence_event)->set && real_exits == 1,
          "non-zero exit never waits for an already running normal sequence");
    cleanup();

    // ---- Kiln's own exit steps first, then the plugins (every platform) ----
    prepare_two(true);
    kiln::exit_call(0);
    check(joined() == "service park plugin" && kiln::tasks_svc::park_wait == 500 && kiln::tick::shutdowns == 1 &&
              real_exits == 1,
          "Kiln's own steps first: its service's handler, then the task pool parks (500 ms) + tick::shutdown, then the plugin's handler");
    check(exits_at_service == 1 && refusals_at_service == 1 && kiln::tasks_svc::exits == 1,
          "task admission closed and every owner sealed once, before Kiln's service handler");
    check(kept_at_service == 1 && kiln::caps::kept == 1,
          "capabilities.json's rows kept before Kiln's service handler takes its hooks out (32.17: build.paid_terrain "
          "and tools.material_lookup read 'hooks stopped' in a server's last file)");
    check(kiln::caps::plugin_phase == 1 && kiln::caps::order_at_plugin_phase == 2,
          "after Kiln's service handler and the park, before the plugin's handler: what the plugin reports in its "
          "on_unload reaches capabilities.json (its own last word, not Kiln's teardown)");
    cleanup();
    prepare_two(false);
    kiln::exit_call(0);
    check(joined() == "service park" && kiln::g_unload_count == 1 && real_exits == 1,
          "plugin handlers off (native Windows by default): Kiln's service handler and the park only");
    cleanup();
    prepare_two(true);
    kiln::g_modules.clear();  // nothing with an on_unload: the steps of Kiln's own still run
    delete[] kiln::g_unload_jobs;
    kiln::g_unload_jobs = nullptr;
    kiln::g_unload_count = 0;
    kiln::g_unload_over = nullptr;
    kiln::unload_prepare(false);
    sequence_event = kiln::g_unload_over;
    kiln::exit_call(0);
    check(sequence_event && joined() == "park" && kiln::g_unload_state == 2 && real_exits == 1,
          "no handler at all: the pool still parks and the sequence completes");
    cleanup();
    prepare_two(true);
    kiln::tasks_svc::exits = kiln::tasks_svc::refusals = 0;
    kiln::exit_call(41);
    check(joined().empty() && kiln::tasks_svc::parks == 0 && kiln::tasks_svc::exits == 0 &&
              kiln::tasks_svc::refusals == 1 && kiln::tick::shutdowns == 0 && logs == 0 && real_exits == 1,
          "a non-zero exit with Kiln's steps first: admission only; no park, no tick::shutdown, no handler, no log");
    cleanup();
    prepare_two(true);
    {
        auto* peb = reinterpret_cast<uint8_t*>(::__readgsqword(0x60));
        static RTL_CRITICAL_SECTION loader_lock;
        loader_lock.OwningThread = reinterpret_cast<void*>(uintptr_t{thread_id});
        *reinterpret_cast<RTL_CRITICAL_SECTION**>(peb + 0x110) = &loader_lock;
        kiln::exit_call(0);
        *reinterpret_cast<RTL_CRITICAL_SECTION**>(peb + 0x110) = nullptr;
    }
    check(joined().empty() && kiln::tasks_svc::parks == 0 && kiln::tasks_svc::exits == 1 &&
              kiln::tick::shutdowns == 0 && real_exits == 1,
          "an exit from under the loader lock seals the pool but never waits: no park, no tick::shutdown, no handler");
    cleanup();
    prepare_two(true);
    kiln::g_modules[1].info.on_unload = &reexit;  // the plugin's handler calls the exit again during the sequence
    delete[] kiln::g_unload_jobs;
    kiln::g_unload_jobs = nullptr;
    kiln::g_unload_count = 0;
    kiln::g_unload_over = nullptr;
    kiln::unload_prepare(true);
    sequence_event = kiln::g_unload_over;
    kiln::exit_call(0);
    check(secondary_waits.size() == 1 && secondary_waits[0] == 13750,
          "a second exit during the sequence waits the handlers' 10000 ms + the park's 500 ms + flush, log and margin");
    cleanup();
    // the park's wait is not the handlers' time: a service handler that took 9600 ms and a 500 ms park leave the
    // plugin 400 ms of the 10000 ms, not "used up"
    service_takes_ms = 9600;
    prepare_two(true, &slow_service);
    kiln::tasks_svc::park_takes_ms = 500;
    kiln::exit_call(0);
    check(joined() == "service park plugin", "the park's time does not count against the plugins' handlers");
    service_takes_ms = 0;
    cleanup();

    // one plugin (prepare): it runs after the park, so a plugin's on_unload never sees a task body or done running
    prepare(&record_plugin);
    kiln::exit_call(0);
    check(joined() == "park plugin", "a plugin's handler runs after the pool parked");
    cleanup();

    // ---- timeout diagnostics (KR-XWP6): distinguish pre-entry stall from a specific own-service step ----
    auto has_log = [](std::string_view needle) {
        return std::any_of(log_lines.begin(), log_lines.end(),
                           [&](const std::string& line) { return line.find(needle) != std::string::npos; });
    };
    auto step_revoke = []() -> const char* { ++step_calls; return "presentation:owner_revoke"; };
    auto step_fault = []() -> const char* { ++step_calls; throw std::runtime_error("step fault"); };
    static int dummy_mod = 0;

    // 1) Handler thread never entered on_unload (e.g. CreateThread / LdrInitializeThunk stall)
    prepare(&marker);
    delete[] kiln::g_unload_jobs; kiln::g_unload_jobs = nullptr; kiln::g_unload_count = 0; kiln::g_unload_over = nullptr;
    kiln::g_modules = {{"kiln-tools.dll", {}, true, &dummy_mod}};
    kiln::g_modules[0].info.size = sizeof(KilnPluginInfo);
    kiln::g_modules[0].info.on_unload = &marker;
    test_step_fn = step_revoke;
    kiln::unload_prepare(false);
    sequence_event = kiln::g_unload_over;
    stall_job = StallJob::BeforeEntry;
    create_takes_ms = 1200;
    kiln::exit_call(0);
    check(has_log("unload: kiln-tools.dll: on_unload has not returned after 3000 ms (thread never entered on_unload; CreateThread 1200 ms);") &&
              step_calls == 0,
          "timeout before thread entry reports CreateThread time and does not query step");
    cleanup();

    // 2) Own service entered on_unload and stalled inside a named step
    prepare(&marker);
    delete[] kiln::g_unload_jobs; kiln::g_unload_jobs = nullptr; kiln::g_unload_count = 0; kiln::g_unload_over = nullptr;
    kiln::g_modules = {{"kiln-tools.dll", {}, true, &dummy_mod}};
    kiln::g_modules[0].info.size = sizeof(KilnPluginInfo);
    kiln::g_modules[0].info.on_unload = &marker;
    test_step_fn = step_revoke;
    kiln::unload_prepare(false);
    sequence_event = kiln::g_unload_over;
    stall_job = StallJob::InsideHandler;
    enter_takes_ms = 15;
    kiln::exit_call(0);
    check(has_log("unload: kiln-tools.dll: on_unload has not returned after 3000 ms (entered after 15 ms, last step: presentation:owner_revoke);") &&
              step_calls == 1,
          "timeout inside own service reports entry latency and last step");
    cleanup();

    // 3) Third-party plugin timeout: never resolves or calls kiln_unload_step
    prepare(&marker);
    delete[] kiln::g_unload_jobs; kiln::g_unload_jobs = nullptr; kiln::g_unload_count = 0; kiln::g_unload_over = nullptr;
    kiln::g_modules = {{"a-plugin.dll", {}, false, &dummy_mod}};
    kiln::g_modules[0].info.size = sizeof(KilnPluginInfo);
    kiln::g_modules[0].info.on_unload = &marker;
    test_step_fn = step_revoke;
    kiln::unload_prepare(true);
    sequence_event = kiln::g_unload_over;
    stall_job = StallJob::InsideHandler;
    enter_takes_ms = 2;
    kiln::exit_call(0);
    check(has_log("unload: a-plugin.dll: on_unload has not returned after 3000 ms (entered after 2 ms);") &&
              step_calls == 0,
          "timeout inside plugin reports entry latency without calling kiln_unload_step");
    cleanup();

    // 4) Guarded step callback fault does not break the exit sequence
    prepare(&marker);
    delete[] kiln::g_unload_jobs; kiln::g_unload_jobs = nullptr; kiln::g_unload_count = 0; kiln::g_unload_over = nullptr;
    kiln::g_modules = {{"kiln-tools.dll", {}, true, &dummy_mod}};
    kiln::g_modules[0].info.size = sizeof(KilnPluginInfo);
    kiln::g_modules[0].info.on_unload = &marker;
    test_step_fn = step_fault;
    kiln::unload_prepare(false);
    sequence_event = kiln::g_unload_over;
    stall_job = StallJob::InsideHandler;
    enter_takes_ms = 4;
    kiln::exit_call(0);
    check(has_log("unload: kiln-tools.dll: on_unload has not returned after 3000 ms (entered after 4 ms);") &&
              kiln::g_unload_state == 2 && real_exits == 1,
          "fault in kiln_unload_step is caught and the exit sequence still finishes");
    cleanup();

    std::printf("%d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
