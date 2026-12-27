// SPDX-License-Identifier: MIT
// kiln.types' program-runner callbacks on Windows or Wine: types.cpp itself, subscribed through a stand-in for
// kiln.gate.functions and called as the game's runner calls them, over 300 made-up programs whose records sit at the
// start of one large block of memory (the game's heap is such a block).
//   types-profiler-harness test                              the profiler's behaviour (test-types-win.sh, Wine)
//   types-profiler-harness bench [GB] [seconds]              cost per call (bench-types-profiler.sh, Windows)
// KILN_TYPES_BEFORE builds the bench over an older copy of types.cpp, for a before and after.
#include KILN_TYPES_SOURCE

#include <algorithm>
#include <cstdlib>
#include <thread>
#include <vector>

namespace {

constexpr int kPrograms = 300, kSlices = 2048;
struct HEntry { uint8_t pad0[0x28]; uint64_t fn; };                                 // a program-table entry
struct HSlice { uint8_t pad0[0x10]; const HEntry* entry; uint8_t pad1[0x20]; };     // the runner's second argument
struct HStorage { uint8_t pad0[8]; uint8_t kind; uint8_t pad1[0x17]; };             // its first
struct HWorld { HEntry entries[kPrograms]; HSlice slices[kSlices]; HStorage server, client; };

std::atomic<KilnGameFuncFn> h_before{nullptr}, h_after{nullptr};
std::atomic<void*> h_before_user{nullptr}, h_after_user{nullptr};
std::atomic<int> h_live{0};
std::vector<std::string> h_names;
std::vector<std::string> h_log_lines;
std::mutex h_log_mu;
int h_fail = 0;

#define H_CHECK(c, ...)                                 \
    do {                                                \
        if (!(c)) {                                     \
            ++h_fail;                                   \
            std::printf("FAIL %s: ", #c);               \
            std::printf(__VA_ARGS__);                   \
            std::printf("\n");                          \
        }                                               \
    } while (0)

KilnResult KILN_CALL h_subscribe(KilnOwner, const KilnGameFuncSubDesc* d, KilnGameFuncFn fn, void* user, KilnHandle* out) {
    const bool before = d->phase == KILN_GF_PHASE_BEFORE;
    (before ? h_before_user : h_after_user).store(user);
    (before ? h_before : h_after).store(fn);
    h_live.fetch_add(1);
    *out = before ? 1 : 2;
    return KILN_OK;
}
KilnResult KILN_CALL h_unsubscribe(KilnHandle h) {  // the callback's box is left: a call may still be in it
    (h == 1 ? h_before : h_after).store(nullptr);
    h_live.fetch_sub(1);
    return KILN_OK;
}
void KILN_CALL h_log(KilnOwner, int32_t, KilnStr text) {
    std::lock_guard lock(h_log_mu);
    h_log_lines.emplace_back(text.ptr, text.len);
}
KilnResult KILN_CALL h_post(KilnOwner, KilnTaskFn, void*) { return KILN_OK; }
bool KILN_CALL h_on_tick_thread() { return true; }

// One runner call, as the hooked runner makes it: the before callbacks, the program unless cancelled, the after ones.
bool h_call(const HSlice* slice, HStorage* storage, uint64_t index, uint64_t worker) {
    KilnCallFrame frame{};
    frame.gpr[0] = reinterpret_cast<uint64_t>(storage);
    frame.gpr[1] = reinterpret_cast<uint64_t>(slice);
    frame.gpr[2] = index;
    frame.gpr[3] = worker;
    KilnGameFuncCall call{};
    call.size = sizeof call;
    call.frame = &frame;
    call.caller = 0x1234;
    if (const auto fn = h_before.load(std::memory_order_acquire)) fn(&call, h_before_user.load(std::memory_order_relaxed));
    const bool ran = !(call.flags & KILN_GF_CALL_CANCELLED);
    if (const auto fn = h_after.load(std::memory_order_acquire)) fn(&call, h_after_user.load(std::memory_order_relaxed));
    return ran;
}

uint64_t h_fn_of(int program) { return 0x140000000ull + 0x100ull * uint64_t(program + 1); }

HWorld* h_world(size_t bytes) {
    auto* block = static_cast<uint8_t*>(VirtualAlloc(nullptr, bytes, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    if (!block) return nullptr;
    for (size_t at = 0; at < bytes; at += 4096) block[at] = 1;  // every page in the working set, as a used heap's are
    auto* w = reinterpret_cast<HWorld*>(block + 0x10000);
    for (int i = 0; i < kPrograms; ++i) w->entries[i].fn = h_fn_of(i);
    for (int i = 0; i < kSlices; ++i) w->slices[i].entry = &w->entries[i % kPrograms];
    w->server.kind = KILN_WORLD_SERVER;
    w->client.kind = KILN_WORLD_CLIENT;
    return w;
}

void h_setup() {
    static KilnGateFunctionsApi gate{};
    gate.header = {sizeof gate, KILN_GATE_FUNCTIONS_VERSION};
    gate.subscribe = &h_subscribe;
    gate.unsubscribe = &h_unsubscribe;
    gf::bind(&gate);
    static KilnApi api{};
    api.size = sizeof api;
    api.log = &h_log;
    api.post = &h_post;
    api.on_tick_thread = &h_on_tick_thread;
    g_api = &api;
    g_owner = 1;
    h_names.reserve(kPrograms);
    for (int i = 0; i < kPrograms; ++i) h_names.push_back(i == 0 ? "stamina_depletion_sprint" : "program_" + std::to_string(1000 + i));
    std::sort(h_names.begin(), h_names.end());
    for (int i = 0; i < kPrograms; ++i) g_sys.push_back(System{h_names[size_t(i)], h_fn_of(i)});
    g_off = std::make_unique<std::atomic<bool>[]>(kPrograms);
    g_calls = std::make_unique<std::atomic<uint64_t>[]>(kPrograms);
    g_ticks = std::make_unique<std::atomic<uint64_t>[]>(kPrograms);
    g_kinds = std::make_unique<std::atomic<uint8_t>[]>(kPrograms);
    for (int i = 0; i < kPrograms; ++i) g_sys_by_fn.emplace_back(h_fn_of(i), uint32_t(i));
    std::sort(g_sys_by_fn.begin(), g_sys_by_fn.end());
    g_systems_ok = true;
    LARGE_INTEGER f;
    QueryPerformanceFrequency(&f);
    g_qpf = f.QuadPart;
}

uint64_t h_counted() {
    uint64_t n = 0;
    for (int i = 0; i < kPrograms; ++i) n += g_calls[size_t(i)].load();
    return n;
}

// `threads` threads calling `work(thread, i)` for `seconds`; calls made and the wall time taken.
template<class Work> std::pair<uint64_t, double> h_run(int threads, double seconds, Work work) {
    std::atomic<bool> go{false}, stop{false};
    std::atomic<uint64_t> total{0};
    std::vector<std::thread> pool;
    for (int t = 0; t < threads; ++t)
        pool.emplace_back([&, t] {
            while (!go.load()) std::this_thread::yield();
            uint64_t n = 0;
            for (; !stop.load(std::memory_order_relaxed); ++n) work(t, n);
            total += n;
        });
    const auto from = std::chrono::steady_clock::now();
    go = true;
    std::this_thread::sleep_for(std::chrono::duration<double>(seconds));
    stop = true;
    for (auto& th : pool) th.join();
    return {total.load(), std::chrono::duration<double>(std::chrono::steady_clock::now() - from).count()};
}

void h_print(const char* what, int threads, std::pair<uint64_t, double> r) {
    const double per_second = double(r.first) / r.second;
    std::printf("%-44s %2d threads: %12.0f calls/s  %12.3f us/call\n", what, threads, per_second,
                r.first ? double(threads) * 1e6 / per_second : 0.0);
    std::fflush(stdout);
}

int h_bench(size_t gigabytes, double seconds) {
    HWorld* w = h_world(gigabytes << 30);
    if (!w) {
        std::printf("no %zu GB block\n", gigabytes);
        return 2;
    }
    SYSTEM_INFO si{};
    GetSystemInfo(&si);
    std::printf("block %zu GB, %lu processors, %d programs, %d slices\n", gigabytes, si.dwNumberOfProcessors, kPrograms, kSlices);
    for (const int threads : {1, 8, 16}) {
        h_print("VirtualQuery at the block's start", threads, h_run(threads, seconds, [&](int t, uint64_t n) {
            MEMORY_BASIC_INFORMATION mbi{};
            VirtualQuery(&w->slices[(n + uint64_t(t) * 97) % kSlices], &mbi, sizeof mbi);
        }));
        h_print("ReadProcessMemory, 8 bytes", threads, h_run(threads, seconds, [&](int t, uint64_t n) {
            uint64_t v = 0;
            SIZE_T got = 0;
            ReadProcessMemory(GetCurrentProcess(), &w->slices[(n + uint64_t(t) * 97) % kSlices].entry, &v, sizeof v, &got);
        }));
    }
    const auto runner = [&](int t, uint64_t n) {
        const size_t s = size_t(n + uint64_t(t) * 137) % kSlices;
        h_call(&w->slices[s], s & 1 ? &w->client : &w->server, s, uint64_t(t));
    };
    for (const int threads : {1, 8, 16}) {
        h_print("runner call, profiler off", threads, h_run(threads, seconds, runner));
        if (profile(true) != KILN_OK) {
            std::printf("the profiler did not start\n");
            return 2;
        }
        h_print("runner call, profiler on", threads, h_run(threads, seconds, runner));
        std::printf("%-44s %2d threads: %llu\n", "  calls the profiler counted", threads,
                    static_cast<unsigned long long>(h_counted()));
        profile(false);
    }
    return 0;
}

#ifndef KILN_TYPES_BEFORE
int h_test() {
    HWorld* w = h_world(64 << 20);
    H_CHECK(w, "no memory");
    if (!w) return 1;
    LARGE_INTEGER now{};
    H_CHECK(h_live == 0, "nothing subscribed while idle: %d", h_live.load());

    // 16 threads over 300 programs: every call is counted, on its own program
    H_CHECK(profile(true) == KILN_OK && h_live == 2, "profile on subscribes both: %d", h_live.load());
    constexpr int kThreads = 16, kEach = 20000;
    {
        std::vector<std::thread> pool;
        for (int t = 0; t < kThreads; ++t)
            pool.emplace_back([&, t] {
                for (int n = 0; n < kEach; ++n) {
                    const size_t s = size_t(n + t * 137) % kSlices;
                    h_call(&w->slices[s], s & 1 ? &w->client : &w->server, s, uint64_t(t));
                }
            });
        for (auto& th : pool) th.join();
    }
    H_CHECK(h_counted() == uint64_t(kThreads) * kEach, "%llu of %d calls counted", (unsigned long long)h_counted(), kThreads * kEach);
    bool each = true;
    uint8_t kinds = 0;
    for (int i = 0; i < kPrograms; ++i) each &= g_calls[size_t(i)].load() > 0, kinds |= g_kinds[size_t(i)].load();
    H_CHECK(each && kinds == ((1 << KILN_WORLD_SERVER) | (1 << KILN_WORLD_CLIENT)), "every program ran, in both kinds (%u)", kinds);

    // nested runner calls past the frame stack: counted up to the stack's depth, nothing lost after
    profile(true);
    {
        struct Nest {
            static void run(HWorld* w, int depth) {
                KilnCallFrame frame{};
                frame.gpr[0] = reinterpret_cast<uint64_t>(&w->server);
                frame.gpr[1] = reinterpret_cast<uint64_t>(&w->slices[depth]);
                KilnGameFuncCall call{};
                call.size = sizeof call;
                call.frame = &frame;
                h_before.load()(&call, h_before_user.load());
                if (depth < 40) run(w, depth + 1);
                h_after.load()(&call, h_after_user.load());
            }
        };
        Nest::run(w, 0);
        const uint64_t nested = h_counted();
        H_CHECK(nested == kRunnerStackCap, "%llu nested calls counted", (unsigned long long)nested);
        h_call(&w->slices[5], &w->server, 0, 0);
        H_CHECK(h_counted() == nested + 1, "a call after the nest is counted");
    }

    // wrong pointers end nothing and count nothing
    profile(true);
    {
        auto* dead = static_cast<uint8_t*>(VirtualAlloc(nullptr, 8192, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
        DWORD old = 0;
        VirtualProtect(dead, 4096, PAGE_NOACCESS, &old);
        HSlice lost{};
        lost.entry = reinterpret_cast<const HEntry*>(0xdeadbeef000ull);
        HSlice none{};
        h_call(nullptr, &w->server, 0, 0);
        h_call(reinterpret_cast<const HSlice*>(0x10), &w->server, 0, 0);
        h_call(reinterpret_cast<const HSlice*>(dead), &w->server, 0, 0);
        h_call(&lost, reinterpret_cast<HStorage*>(dead), 0, 0);
        h_call(&none, nullptr, 0, 0);
        H_CHECK(h_counted() == 0, "%llu wrong slices counted", (unsigned long long)h_counted());
        h_call(&w->slices[0], reinterpret_cast<HStorage*>(dead), 0, 0);
        H_CHECK(h_counted() == 1, "a good slice with an unreadable storage still counts");
    }

    // profile off while 16 threads call: once it returned, no counter changes
    profile(true);
    {
        std::atomic<bool> stop{false};
        std::vector<std::thread> pool;
        for (int t = 0; t < kThreads; ++t)
            pool.emplace_back([&, t] {
                for (uint64_t n = 0; !stop.load(); ++n) h_call(&w->slices[(n + uint64_t(t)) % kSlices], &w->server, n, uint64_t(t));
            });
        for (int round = 0; round < 200; ++round) {
            H_CHECK(profile(true) == KILN_OK, "start under load");
            std::this_thread::yield();
            H_CHECK(profile(false) == KILN_OK && h_live == 0, "stop under load: %d subscribed", h_live.load());
            const uint64_t at_stop = h_counted();
            for (int i = 0; i < 50; ++i) std::this_thread::yield();
            H_CHECK(h_counted() == at_stop, "a counter moved after the stop (round %d)", round);
            if (h_fail) break;
        }
        stop = true;
        for (auto& th : pool) th.join();
    }

    // a switched-off system is cancelled, with and without the profiler; the others run
    {
        H_CHECK(system_set_enabled(7, uint32_t(system_find(ks("stamina_depletion_sprint"))), false) == KILN_OK && h_live == 1,
                "switching subscribes the before callback alone: %d", h_live.load());
        const int off = system_find(ks("stamina_depletion_sprint"));
        const HSlice* of_off = &w->slices[off];  // slice i runs program i
        const HSlice* other = &w->slices[(off + 1) % kPrograms];
        H_CHECK(!h_call(of_off, &w->server, 0, 0), "the switched-off program is cancelled");
        H_CHECK(h_call(other, &w->server, 0, 0), "another program runs");
        profile(true);
        H_CHECK(!h_call(of_off, &w->server, 0, 0) && h_call(other, &w->server, 0, 0) && h_counted() == 1,
                "profiling counts only what ran: %llu", (unsigned long long)h_counted());
        profile(false);
        system_set_enabled(7, uint32_t(off), true);
        H_CHECK(h_live == 0, "released: %d subscribed", h_live.load());
    }

    // the guard: cheap calls leave the profiler on; dear ones switch it off, once, with a note
    {
        KilnTypesStatus s{};
        s.size = sizeof s;
        profile(true);
        QueryPerformanceCounter(&now);
        g_prof_cost.reset(now.QuadPart - 4 * g_qpf);
        for (int i = 0; i < 1000; ++i) g_prof_cost.sample(KILN_WORLD_SERVER, g_qpf / 5000000, ProfileCostGuard::kSampleEvery);  // 200 ns
        double ms = 0, seconds = 0;  // 89 steps inside the window, then the one that ends it
        for (int i = 0; i < 89; ++i) g_prof_cost.step(KILN_WORLD_SERVER, now.QuadPart - 4 * g_qpf + i, g_qpf, ms, seconds);
        guard_step(KILN_WORLD_SERVER);
        H_CHECK(status(&s) == KILN_OK && s.profiling, "cheap calls: still profiling");
        QueryPerformanceCounter(&now);
        g_prof_cost.reset(now.QuadPart - 4 * g_qpf);
        for (int i = 0; i < 64; ++i) g_prof_cost.sample(KILN_WORLD_SERVER, g_qpf / 30, ProfileCostGuard::kSampleEvery);  // 33 ms
        h_log_lines.clear();
        guard_step(KILN_WORLD_SERVER);
        H_CHECK(status(&s) == KILN_OK && !s.profiling && h_live == 0, "dear calls: switched off (%d subscribed)", h_live.load());
        const std::string note(s.detail.ptr, s.detail.len);
        H_CHECK(note.find("the profiler switched itself off: it cost about ") != std::string::npos, "status says why: %s", note.c_str());
        H_CHECK(h_log_lines.size() == 1 && h_log_lines[0].find("switched itself off") != std::string::npos,
                "one log line (%zu)", h_log_lines.size());
        if (h_log_lines.size() == 1) std::printf("log: %s\n", h_log_lines[0].c_str());
        guard_step(KILN_WORLD_SERVER);
        H_CHECK(h_log_lines.size() == 1, "said once");
        H_CHECK(profile(true) == KILN_OK && status(&s) == KILN_OK && s.profiling && !s.detail.len, "a new start clears the note");
        profile(false);
    }

    std::printf(h_fail ? "types profiler harness: %d FAILED\n" : "types profiler harness: PASS\n", h_fail);
    return h_fail != 0;
}
#endif

}  // namespace

int main(int argc, char** argv) {
    h_setup();
    const std::string mode = argc > 1 ? argv[1] : "test";
    if (mode == "bench")
        return h_bench(argc > 2 ? size_t(std::atoi(argv[2])) : 4, argc > 3 ? std::atof(argv[3]) : 3.0);
#ifndef KILN_TYPES_BEFORE
    return h_test();
#else
    std::printf("this build has the bench only\n");
    return 2;
#endif
}
