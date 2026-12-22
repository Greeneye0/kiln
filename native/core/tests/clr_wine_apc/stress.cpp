// SPDX-License-Identifier: MIT
// The native half of Stress.cs: a function that is patched and unpatched while others call it, with the thread stop of the
// real hook writer (hook_thread_stop.inc is that block of core/src/services/hooks_chain.cpp, cut out by CMakeLists.txt),
// and a watcher .NET does not know and so never stops.
#include <windows.h>
#include <tlhelp32.h>

#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <vector>

#include "services/hooks_patch_policy.h"

namespace {
using kiln::hooks::chain::checked_patch_allowed;
#include "hook_thread_stop.inc"

// mov rax, rcx; inc rax; ret - and what the hook writer makes of it: a jump to `hook`, the replaced bytes in `trampoline`
struct Code { uint8_t target[32], trampoline[32], hook[32]; };
Code* code() {
    static Code* const c = [] {
        auto* p = static_cast<Code*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE));
        const uint8_t body[] = {0x48, 0x89, 0xC8, 0x48, 0xFF, 0xC0, 0xC3}, hook[] = {0x48, 0x8D, 0x41, 0x01, 0xC3};
        std::memcpy(p->target, body, sizeof body);
        std::memcpy(p->hook, hook, sizeof hook);
        std::memcpy(p->trampoline, body, 6);
        p->trampoline[6] = 0xE9;
        const auto back = static_cast<int32_t>(p->target + 6 - (p->trampoline + 11));
        std::memcpy(p->trampoline + 7, &back, 4);
        DWORD old = 0;
        VirtualProtect(p, 4096, PAGE_EXECUTE_READ, &old);
        return p;
    }();
    return c;
}

std::mutex g_hook_mutex;
std::atomic<uint64_t> g_beats{0}, g_patches{0}, g_moved{0}, g_worst_us{0}, g_no_context{0};

DWORD WINAPI watcher(void*) {
    uint64_t seen = g_beats;
    for (int quiet = 0;; ++quiet) {
        Sleep(100);
        if (const uint64_t now = g_beats; now != seen) seen = now, quiet = 0;
        if (quiet == 100) {
            std::printf("FROZEN: no beat for 10 s (after %llu beats, %llu patches)\n", static_cast<unsigned long long>(seen), static_cast<unsigned long long>(g_patches.load()));
            std::fflush(stdout);
            TerminateProcess(GetCurrentProcess(), 95);
        }
    }
}
}  // namespace

extern "C" __declspec(dllexport) void stress_beat() {
    static const HANDLE thread = CreateThread(nullptr, 0, &watcher, nullptr, 0, nullptr);
    (void)thread;
    ++g_beats;
}

extern "C" __declspec(dllexport) int64_t stress_target(int64_t v) { return reinterpret_cast<int64_t (*)(int64_t)>(code()->target)(v); }

// 1: writes the jump, 0: writes the original bytes back; every other thread is stopped for it, as in enable_detour().
extern "C" __declspec(dllexport) int stress_hook(int on) {
    std::lock_guard lock(g_hook_mutex);
    Code* const c = code();
    PatchBytes pb;
    pb.len = 6;
    std::memcpy(pb.b, c->trampoline, 6);
    if (on) {
        const auto to = static_cast<int32_t>(c->hook - (c->target + 5));
        pb.b[0] = 0xE9, pb.b[5] = 0x90;
        std::memcpy(pb.b + 1, &to, 4);
    }
    const QueryThreadFn query = query_thread_fn();
    std::vector<Stopped> th;
    th.reserve(512);
    if (!open_threads_nt(th)) return 0;
    FreezeReport rep;
    write_with_threads_stopped(th, reinterpret_cast<uintptr_t>(c->target), pb, nullptr, reinterpret_cast<uintptr_t>(c->trampoline), rep, nullptr, query);
    for (const Stopped& s : th) CloseHandle(s.h);
    ++g_patches;
    g_moved += rep.moved;
    g_no_context += rep.no_context;
    if (const auto us = static_cast<uint64_t>(rep.stopped_ms * 1000); us > g_worst_us) g_worst_us = us;
    return rep.written;
}

// the same from a thread .NET has never seen, as a native mod or the core's boot does it
extern "C" __declspec(dllexport) void stress_native_hooks() {
    CloseHandle(CreateThread(nullptr, 0, [](void*) -> DWORD {
        for (int on = 1;; on ^= 1) { stress_hook(on); Sleep(5); }
    }, nullptr, 0, nullptr));
}

void stress_report() {
    if (g_patches) std::printf("  hook writer: %llu patches, %llu threads moved out of the bytes, %llu without a context, longest stop %.1f ms\n",
                               static_cast<unsigned long long>(g_patches.load()), static_cast<unsigned long long>(g_moved.load()),
                               static_cast<unsigned long long>(g_no_context.load()), static_cast<double>(g_worst_us.load()) / 1000);
    std::fflush(stdout);
}
