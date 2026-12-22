// SPDX-License-Identifier: MIT
// kiln.ui's hook on the loader. ui.cpp installs it when vulkan-1.dll is not loaded yet: the overlay's Vulkan hooks
// and the gamepad hook are made after the load that brings their library (the gamepad hook only once the game has
// started: xinput_order.h). The code is in a header so that
// tests/load_hook/harness.cpp runs the same lines in a Windows process (tests/test-load-hook-wine.sh).
//
// LoadLibraryA and LoadLibraryW are hooked beside LoadLibraryExW. On Windows the narrow and wide entry points reach
// the exported LoadLibraryExW, so hooking that one saw every load; in Wine kernelbase calls its own LoadLibraryExW
// inside the module, which a detour on the export does not see. Enshrouded imports all three (LoadLibraryA,
// LoadLibraryW, LoadLibraryExW), so a load through either of the first two went unnoticed and the overlay's Vulkan
// hooks went in whenever some later load happened to come through LoadLibraryExW - seconds after the game had made
// its instance, device and swapchain, which no detour can then catch. Loaded is called after every load that gave a
// module and is built for exactly that (ui.cpp after_library_load), so the extra notice a double path can produce on
// Windows costs nothing.
//
// The original is called without the hook's mutex. SafetyHookInline::call() holds that mutex for the whole original
// call, so every load in the process waited for the one in progress. A load that waits for another thread (a graphics
// driver's DllMain does) while that thread loads a library never ended, and the game hung at its start in a stack
// with other engines (GitHub PR 27). The original is published before the hook is enabled, and the hook is never
// removed (kiln.ui is never unloaded), so the trampoline lives as long as the process.
#pragma once
#include <windows.h>

#include <atomic>

#include "safetyhook.hpp"

namespace kui::load_hook {

using Fn = HMODULE(WINAPI*)(LPCWSTR, HANDLE, DWORD);
using FnW = HMODULE(WINAPI*)(LPCWSTR);
using FnA = HMODULE(WINAPI*)(LPCSTR);
// Called after every load that gave a module, on the thread that loaded. That thread may hold the loader lock (a load
// made from a DllMain), and several threads can be in it at once: it must not wait for another thread.
using Loaded = void (*)();

inline SafetyHookInline g_hook, g_hook_w, g_hook_a;
inline std::atomic<Fn> g_original{nullptr};
inline std::atomic<FnW> g_original_w{nullptr};
inline std::atomic<FnA> g_original_a{nullptr};
inline std::atomic<Loaded> g_loaded{nullptr};

// Which entry point last brought a module in: the caller's log line names it, so a load this hook never saw is told
// apart from one it saw late. No logging in this header (tests/load_hook/harness.cpp builds it without Kiln's log).
inline std::atomic<int> g_which{0};
inline const char* which_name() {
    switch (g_which.load(std::memory_order_acquire)) {
        case 1: return "LoadLibraryExW";
        case 2: return "LoadLibraryW";
        case 3: return "LoadLibraryA";
        default: return "no loader hook of Kiln's";
    }
}

inline void notify(HMODULE m, int which) {
    // Nothing after a load that failed: its caller reads the last error.
    if (!m) return;
    g_which.store(which, std::memory_order_release);
    if (const Loaded loaded = g_loaded.load(std::memory_order_acquire)) loaded();
}

inline HMODULE WINAPI detour(LPCWSTR name, HANDLE file, DWORD flags) {
    // Nothing runs before the original.
    const Fn original = g_original.load(std::memory_order_acquire);
    // never null here (published before enable()); the locked call is what this detour did before
    const HMODULE m = original ? original(name, file, flags) : g_hook.call<HMODULE>(name, file, flags);
    notify(m, 1);
    return m;
}

inline HMODULE WINAPI detour_w(LPCWSTR name) {
    const FnW original = g_original_w.load(std::memory_order_acquire);
    const HMODULE m = original ? original(name) : g_hook_w.call<HMODULE>(name);
    notify(m, 2);
    return m;
}

inline HMODULE WINAPI detour_a(LPCSTR name) {
    const FnA original = g_original_a.load(std::memory_order_acquire);
    const HMODULE m = original ? original(name) : g_hook_a.call<HMODULE>(name);
    notify(m, 3);
    return m;
}

// Hooks one loader entry point by name (kernelbase's, else kernel32's), original published before enable().
template <class FnT>
inline bool install_one(SafetyHookInline& hook, std::atomic<FnT>& original, const char* name, void* detour_fn) {
    void* target = reinterpret_cast<void*>(GetProcAddress(GetModuleHandleW(L"kernelbase.dll"), name));
    if (!target) target = reinterpret_cast<void*>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), name));
    if (!target) return false;
    // Created disabled, the original published, then enabled: another engine's thread loads its plugins while this
    // runs, and a load that reached the detour before the original was known came back as failed.
    hook = safetyhook::create_inline(target, detour_fn, SafetyHookInline::StartDisabled);
    if (!hook) return false;
    original.store(hook.original<FnT>(), std::memory_order_release);
    return static_cast<bool>(hook.enable());
}

// Hooks LoadLibraryExW, and LoadLibraryW/LoadLibraryA beside it. False: LoadLibraryExW is not hooked, loads go on as
// before. The narrow and wide hooks are best effort: a failure there leaves the ExW hook in and is reported by
// installed_w()/installed_a() for the caller's log line.
inline bool install(Loaded loaded) {
    // Published before any hook is enabled: a load on another thread must never reach a detour with no callback.
    g_loaded.store(loaded, std::memory_order_release);
    if (!install_one(g_hook, g_original, "LoadLibraryExW", reinterpret_cast<void*>(&detour))) return false;
    install_one(g_hook_w, g_original_w, "LoadLibraryW", reinterpret_cast<void*>(&detour_w));
    install_one(g_hook_a, g_original_a, "LoadLibraryA", reinterpret_cast<void*>(&detour_a));
    return true;
}

inline bool installed_w() { return static_cast<bool>(g_hook_w); }
inline bool installed_a() { return static_cast<bool>(g_hook_a); }

}  // namespace kui::load_hook
