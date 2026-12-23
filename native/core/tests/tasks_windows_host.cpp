// SPDX-License-Identifier: MIT
// The kiln.tasks pool over the REAL Windows platform under headless Wine (test-tasks-wine.sh): bodies in
// a loaded DLL (tasks_test_module.dll) run on worker threads, the module stays referenced (FreeLibrary does not unmap
// it) while a task is in flight and is unloaded once done returned (the pool released every reference), a native fault in an exported body is contained by
// the SEH boundary and quarantines its owner, and a stack-overflow body is contained or its inability documented.
#include <windows.h>

#include <cstdint>
#include <cstdio>
#include <string>

#include "tasks.h"

using namespace kiln::tasks;

namespace {
int failures = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "ok  " : "FAIL", what);
    failures += !ok;
}
template <class F>
bool until(F pred, int ms = 5000) {
    // a deadline, not a count of Sleep(1): native Windows sleeps a whole timer tick (15.6 ms by default), Wine about 1 ms
    const ULONGLONG end = GetTickCount64() + static_cast<ULONGLONG>(ms);
    while (!pred() && GetTickCount64() < end) Sleep(1);
    return pred();
}
// mirrors tasks_test_module.cpp's Shared
struct Shared {
    volatile long body_runs = 0;
    volatile long done_calls = 0;
    volatile unsigned done_state = 0;
    volatile int* release_flag = nullptr;
    volatile long cancel_seen = 0;
};
SubmitArgs named(const char* n, bool long_running = false) {
    SubmitArgs a;
    a.name = n;
    a.long_running = long_running;
    return a;
}

// Issue #49: the CPU clock (GetThreadTimes) must advance for a body that actually burns CPU,
// on native Windows and under Wine alike (it advances in steps, ~15.6 ms on Windows and 10 ms
// under Wine, so the body spins well past one). The bodies are this exe's own: no module-lifetime
// point is made here.
volatile long g_cpu_done = 0;
// What the spin saw of the two candidate clocks: GetThreadTimes' smallest step (its granularity
// here) and whether QueryThreadCycleTime advanced at all. Printed, so a run shows which advances.
uint64_t g_times_step_100ns = 0, g_times_steps = 0, g_cycles = 0;
uint64_t thread_times_100ns() {
    FILETIME c, e, k, u;
    if (!GetThreadTimes(GetCurrentThread(), &c, &e, &k, &u)) return 0;
    return ((static_cast<uint64_t>(k.dwHighDateTime) << 32) | k.dwLowDateTime) +
           ((static_cast<uint64_t>(u.dwHighDateTime) << 32) | u.dwLowDateTime);
}
void KILN_CALL spin_body(const KilnTaskRun*, void*) {
    LARGE_INTEGER freq, start, now;
    QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&start);
    ULONG64 cycles0 = 0, cycles1 = 0;
    QueryThreadCycleTime(GetCurrentThread(), &cycles0);
    uint64_t last = thread_times_100ns();
    volatile double sink = 0;
    do {
        for (int i = 0; i < 10000; ++i) sink += i * 1.0000001;
        const uint64_t t = thread_times_100ns();
        if (t > last) {
            const uint64_t step = t - last;
            if (!g_times_step_100ns || step < g_times_step_100ns) g_times_step_100ns = step;
            ++g_times_steps;
            last = t;
        }
        QueryPerformanceCounter(&now);
    } while (now.QuadPart - start.QuadPart < freq.QuadPart / 5);  // ~200 ms of executing thread
    QueryThreadCycleTime(GetCurrentThread(), &cycles1);
    g_cycles = cycles1 - cycles0;
    (void)sink;
}
void KILN_CALL spin_done(KilnHandle, uint32_t, void*) { InterlockedIncrement(&g_cpu_done); }

// #83: menu hops through the managed host's lease table (kiln::tasks::Service) over the real Windows platform. The
// "host" here is this exe: its dispatcher arms the lease's first segment, counts the menu hops and finishes the lease.
class MenuEnv final : public ServiceEnv {
public:
    bool on_tick_or_world_thread() override { return false; }
    bool owner_alive(KilnOwner owner) override { return owner != 0; }
    std::string owner_name(KilnOwner owner) override { return "mod." + std::to_string(owner); }
};
Service* g_menu_service = nullptr;
volatile long g_menu_hops = 0, g_menu_cancelled = 0, g_menu_finish = 0;
volatile uint64_t g_menu_reg = 0;
volatile DWORD g_menu_thread = 0;
void KILN_CALL menu_dispatch(KilnLease lease, uint32_t what, uint32_t cancelled, void*) {
    if (what == KILN_LEASE_SEGMENT) {
        if (g_menu_finish) {
            g_menu_service->host_finish(lease, 0);
            return;
        }
        uint64_t r = 0;
        g_menu_service->host_arm(lease, &r);
        g_menu_reg = r;
        return;
    }
    if (what == KILN_LEASE_MENU_HOP) {
        g_menu_thread = GetCurrentThreadId();
        InterlockedIncrement(&g_menu_hops);
        if (cancelled) InterlockedIncrement(&g_menu_cancelled);
    }
}
}  // namespace

int main() {
    setvbuf(stdout, nullptr, _IONBF, 0);  // unbuffered: nothing is lost if a later stage hangs
    std::printf("tasks windows host: start\n");
    HMODULE module = LoadLibraryW(L"tasks_test_module.dll");
    check(module != nullptr, "the test module loads");
    if (!module) return 1;
    TaskBodyFn body = nullptr, fault_body = nullptr, stack_body = nullptr;
    TaskDoneFn done = nullptr;
    const auto resolve = [&] {
        body = reinterpret_cast<TaskBodyFn>(reinterpret_cast<void*>(GetProcAddress(module, "kiln_test_body")));
        done = reinterpret_cast<TaskDoneFn>(reinterpret_cast<void*>(GetProcAddress(module, "kiln_test_done")));
        fault_body = reinterpret_cast<TaskBodyFn>(reinterpret_cast<void*>(GetProcAddress(module, "kiln_test_fault_body")));
        stack_body = reinterpret_cast<TaskBodyFn>(reinterpret_cast<void*>(GetProcAddress(module, "kiln_test_stack_body")));
        return body && done && fault_body && stack_body;
    };
    check(resolve(), "exports found");
    if (!body) return 1;

    PoolConfig config;
    config.normal_workers = 2;
    config.long_running_workers = 2;
    config.limits.owner_capacity = 32;
    Pool pool(config);  // the real WindowsPlatform (default_platform)
    pool.open_owner(1, "mod.one");

    // a cooperative task: the body runs in the module and the module stays mapped until done returns
    int release = 0;
    Shared shared;
    shared.release_flag = &release;
    KilnHandle h = 0;
    Refusal why = Refusal::None;
    check(pool.submit(1, named("work"), body, done, &shared, &h, &why) == KILN_OK, "submit a module task");
    check(until([&] { return shared.body_runs == 1; }), "the body ran in the module");
    // FreeLibrary once: our acquire plus the pool's reference keep it mapped while the task is in flight
    FreeLibrary(module);
    HMODULE still = nullptr;  // a probe that takes no reference of its own
    check(GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                             reinterpret_cast<LPCWSTR>(body), &still) &&
              still,
          "the module stays mapped while the task is in flight (the pool holds a reference)");
    InterlockedExchange(reinterpret_cast<volatile LONG*>(&release), 1);
    check(until([&] { return shared.done_calls == 1; }), "done ran");
    check(shared.done_state == static_cast<unsigned>(State::Completed), "done saw Completed");
    uint32_t out = 1;
    pool.drain_owner(1, 0, &out);
    check(until([&] {
        uint32_t left = 1;
        pool.drain_owner(1, 0, &left);
        return left == 0;
    }), "the task reached quiescence");
    pool.release(1, h);
    // the pool dropped its references just after done returned: nothing else holds the module, so it is unloaded
    check(until([&] { return GetModuleHandleW(L"tasks_test_module.dll") == nullptr; }),
          "the module unloads after quiescence (every pool reference was released)");
    module = LoadLibraryW(L"tasks_test_module.dll");  // again, for the cases below
    check(module != nullptr && resolve(), "the test module loads again");
    if (!module || !body) return 1;

    // a native fault in an exported body is contained and quarantines the owner
    pool.open_owner(2, "mod.fault");
    Shared fshared;
    KilnHandle fh = 0;
    check(pool.submit(2, named("faulter"), fault_body, done, &fshared, &fh, &why) == KILN_OK, "submit a faulting task");
    check(until([&] {
        State s = State::None;
        pool.status(2, fh, &s);
        return s == State::Faulted;
    }), "the native fault was contained; the task is Faulted");
    KilnHandle after = 0;
    check(pool.submit(2, named("after"), body, done, &fshared, &after, &why) == KILN_ERR_UNAVAILABLE &&
              why == Refusal::OwnerQuarantined,
          "the faulting owner is quarantined");
    // a healthy owner still runs (the faulted worker was retired and replaced)
    pool.open_owner(3, "mod.healthy");
    int release3 = 1;
    Shared hs;
    hs.release_flag = &release3;
    KilnHandle hh = 0;
    check(pool.submit(3, named("healthy"), body, done, &hs, &hh, &why) == KILN_OK, "submit after the fault");
    check(until([&] {
        State s = State::None;
        pool.status(3, hh, &s);
        return s == State::Completed;
    }), "a healthy owner keeps running after the fault, on a replacement worker");

    // a stack-overflow body: contained (quarantines its owner) or, if the platform cannot, that is reported not hung
    pool.open_owner(4, "mod.stack");
    Shared ss;
    KilnHandle sh = 0;
    check(pool.submit(4, named("stack"), stack_body, done, &ss, &sh, &why) == KILN_OK, "submit a stack-overflow task");
    const bool contained = until(
        [&] {
            State s = State::None;
            pool.status(4, sh, &s);
            return s == State::Faulted;
        },
        8000);
    std::printf("stack overflow: %s\n", contained ? "contained (owner quarantined)" : "NOT contained on this platform");
    check(true, "the stack-overflow task did not hang the pool");  // the pool is still responsive below

    // the pool is still responsive: a fresh owner completes a task
    pool.open_owner(5, "mod.after");
    int release5 = 1;
    Shared as;
    as.release_flag = &release5;
    KilnHandle ah = 0;
    pool.submit(5, named("after-stack"), body, done, &as, &ah, &why);
    check(until(
              [&] {
                  State s = State::None;
                  pool.status(5, ah, &s);
                  return s == State::Completed;
              },
              8000),
          "the pool stays responsive after the stack-overflow task");

    // Issue #49: a spinning body's CPU time shows in its owner's diagnostics window (GetThreadTimes
    // advances, at the scheduler quantum, under Wine as on native Windows).
    pool.open_owner(6, "mod.cpu");
    KilnHandle ch = 0;
    check(pool.submit(6, named("spin"), &spin_body, &spin_done, nullptr, &ch, &why) == KILN_OK, "submit a spinning task");
    check(until([&] { return g_cpu_done == 1; }), "the spinning task finished");
    const ::kiln::tasks_stats::WindowSnapshot window = pool.collect_tasks_window(0);
    uint64_t cpu_ns = 0, wall_ns = 0;
    for (std::size_t i = 0; i < window.owner_count; ++i)
        if (window.owners[i].owner == 6) {
            cpu_ns = window.owners[i].cpu_ns;
            wall_ns = window.owners[i].wall_ns;
        }
    std::printf("cpu check: cpu %.3f ms, wall %.3f ms for a ~200 ms spin\n", static_cast<double>(cpu_ns) / 1e6,
                static_cast<double>(wall_ns) / 1e6);
    check(cpu_ns > 0 && wall_ns > 0, "the executing thread's CPU time advances (quantum-granular GetThreadTimes)");
    std::printf("cpu clocks: GetThreadTimes advanced %llu times, smallest step %.3f ms; QueryThreadCycleTime advanced %llu cycles\n",
                static_cast<unsigned long long>(g_times_steps), static_cast<double>(g_times_step_100ns) / 1e4,
                static_cast<unsigned long long>(g_cycles));

    // #83: the main menu's session line and its hops, on the real Windows platform
    {
        MenuEnv env;
        Service service(pool, env);
        g_menu_service = &service;
        check(service.host_bind(&menu_dispatch) == KILN_OK, "menu: the host's dispatcher binds");
        KilnTaskInfo info{};
        info.size = sizeof(KilnTaskInfo);
        info.name = {"menu", 4};
        KilnLease lease = 0;
        check(service.host_admit(7, &info, nullptr, &lease, nullptr) == KILN_OK, "menu: a lease is admitted");
        check(until([&] { return g_menu_reg != 0; }), "menu: its first segment armed (suspended)");
        check(service.host_tick_hop_in(lease, KILN_TASKS_WORLD_MENU, 1) == KILN_ERR_UNAVAILABLE,
              "menu: no menu session before a UI frame");
        check(service.menu_frame() == 0, "menu: the first UI frame opens menu session 1");
        check(service.host_tick_hop_in(lease, KILN_TASKS_WORLD_MENU, 1) == KILN_OK, "menu: a menu hop is queued");
        check(service.menu_frame() == 1 && g_menu_hops == 1 && g_menu_cancelled == 0 &&
                  g_menu_thread == GetCurrentThreadId(),
              "menu: the next UI frame ran it on the UI thread, not cancelled");
        check(service.host_tick_hop_in(lease, KILN_TASKS_WORLD_MENU, 1) == KILN_OK, "menu: another menu hop waits");
        service.session_started(KILN_WORLD_CLIENT, 1);
        check(g_menu_hops == 2 && g_menu_cancelled == 1, "menu: the client world's start dispatched it cancelled");
        check(service.menu_frame() == 0 && service.host_tick_hop_in(lease, KILN_TASKS_WORLD_MENU, 1) == KILN_ERR_UNAVAILABLE,
              "menu: no menu while a world runs");
        service.session_stopping(KILN_WORLD_CLIENT, 1);
        InterlockedExchange(&g_menu_finish, 1);
        check(service.host_resume(lease, g_menu_reg) == KILN_OK, "menu: the lease resumes to finish");
        check(until([&] {
            uint32_t left = 1;
            pool.drain_owner(7, 0, &left);
            return left == 0;
        }), "menu: the lease ended and is quiescent");
    }

    std::printf("tasks windows host: %d failure(s)\n", failures);
    return failures ? 1 : 0;
}
