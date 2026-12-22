// SPDX-License-Identifier: MIT
// kiln.ui's hook on LoadLibraryExW. ui.cpp installs it when vulkan-1.dll is not loaded yet: the overlay's Vulkan hooks
// and the gamepad hook are made after the load that brings their library (the gamepad hook only once the game has
// started: xinput_order.h). The code is in a header so that
// tests/load_hook/harness.cpp runs the same lines in a Windows process (tests/test-load-hook-wine.sh).
//
// One hook is enough on Windows and on an ordinary Wine or Proton: kernelbase's LoadLibraryW and LoadLibraryA go on into
// the LoadLibraryExW that is exported, whose code the hook is in (Wine 9.0 to 11.23 and Proton 9 to 11: their source, and
// the machine code of six builds, GitHub PR 413). Under CrossOver on Apple Silicon they do not: a call from inside
// kernelbase passes the exported entry point by, the game loads vulkan-1.dll with LoadLibraryW, and the Vulkan hooks came
// seconds after its instance, device and swapchain. So under Wine install() makes one load through each of the two and
// hooks the one whose load the LoadLibraryExW hook did not see. Nothing of this runs on Windows, where every program in
// the process calls these short functions and other overlays and anti-virus programs patch them too.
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

// The thread whose load is Kiln's own question "does this reach a hook?" (reaches_hook), and its answer.
inline std::atomic<DWORD> g_asking{0};
inline std::atomic<bool> g_reached{false};

inline void after(HMODULE m) {
    if (!m) return;  // nothing after a load that failed: its caller reads the last error
    if (const DWORD asking = g_asking.load(std::memory_order_relaxed); asking && asking == GetCurrentThreadId()) {
        g_reached.store(true, std::memory_order_relaxed);
        return;
    }
    if (const Loaded loaded = g_loaded.load(std::memory_order_acquire)) loaded();
}

// The detours: nothing runs before the original.
inline HMODULE WINAPI detour(LPCWSTR name, HANDLE file, DWORD flags) {
    const Fn original = g_original.load(std::memory_order_acquire);
    // never null here (published before enable()); the locked call is what this detour did before
    const HMODULE m = original ? original(name, file, flags) : g_hook.call<HMODULE>(name, file, flags);
    after(m);
    return m;
}
inline HMODULE WINAPI detour_w(LPCWSTR name) {
    const FnW original = g_original_w.load(std::memory_order_acquire);
    const HMODULE m = original ? original(name) : g_hook_w.call<HMODULE>(name);
    after(m);
    return m;
}
inline HMODULE WINAPI detour_a(LPCSTR name) {
    const FnA original = g_original_a.load(std::memory_order_acquire);
    const HMODULE m = original ? original(name) : g_hook_a.call<HMODULE>(name);
    after(m);
    return m;
}

// kernelbase's function, else kernel32's.
template <typename T>
inline T entry(const char* name) {
    FARPROC p = GetProcAddress(GetModuleHandleW(L"kernelbase.dll"), name);
    if (!p) p = GetProcAddress(GetModuleHandleW(L"kernel32.dll"), name);
    return reinterpret_cast<T>(reinterpret_cast<void*>(p));
}

template <typename T>
inline bool hook_entry(SafetyHookInline& hook, std::atomic<T>& original, const char* name, T detour_fn) {
    void* target = reinterpret_cast<void*>(entry<T>(name));
    if (!target) return false;
    // Created disabled, the original published, then enabled: another engine's thread loads its plugins while this
    // runs, and a load that reached the detour before the original was known came back as failed.
    hook = safetyhook::create_inline(target, reinterpret_cast<void*>(detour_fn), SafetyHookInline::StartDisabled);
    if (!hook) return false;
    original.store(hook.template original<T>(), std::memory_order_release);
    return static_cast<bool>(hook.enable());
}
inline bool hook_w() { return hook_entry<FnW>(g_hook_w, g_original_w, "LoadLibraryW", &detour_w); }
inline bool hook_a() { return hook_entry<FnA>(g_hook_a, g_original_a, "LoadLibraryA", &detour_a); }

// Whether a load made by `load` on this thread comes through a hook here. It names a library every process has, so nothing
// is mapped and no DllMain runs. A load that gave nothing answers true: no reason to hook more.
template <typename Load>
inline bool reaches_hook(Load load) {
    g_reached.store(false, std::memory_order_relaxed);
    g_asking.store(GetCurrentThreadId(), std::memory_order_relaxed);
    const HMODULE m = load();
    g_asking.store(0, std::memory_order_relaxed);
    if (m) FreeLibrary(m);
    return !m || g_reached.load(std::memory_order_relaxed);
}
inline bool w_reaches_hook() {
    const FnW load = entry<FnW>("LoadLibraryW");
    return reaches_hook([&] { return load ? load(L"kernel32.dll") : nullptr; });
}
inline bool a_reaches_hook() {
    const FnA load = entry<FnA>("LoadLibraryA");
    return reaches_hook([&] { return load ? load("kernel32.dll") : nullptr; });
}

// How the loads through LoadLibraryW and LoadLibraryA are seen, for the log. Written by install(), once.
enum class Seen { through_ex_w, own_hook, not_seen };
inline Seen g_seen_w = Seen::through_ex_w, g_seen_a = Seen::through_ex_w;

// Hooks LoadLibraryExW, and under Wine what does not reach it (above). False: not hooked, loads go on as before.
inline bool install(Loaded loaded) {
    g_loaded.store(loaded, std::memory_order_release);
    if (!hook_entry<Fn>(g_hook, g_original, "LoadLibraryExW", &detour)) return false;
    if (!GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "wine_get_version")) return true;
    if (!w_reaches_hook()) g_seen_w = hook_w() ? Seen::own_hook : Seen::not_seen;
    if (!a_reaches_hook()) g_seen_a = hook_a() ? Seen::own_hook : Seen::not_seen;
    return true;
}

}  // namespace kui::load_hook
