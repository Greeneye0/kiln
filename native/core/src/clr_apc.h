// SPDX-License-Identifier: MIT
// gate: exempt process plumbing (import slot of coreclr.dll and a thread of its own, both through Win32 calls: no game memory or game function)
// Wine only: how the .NET runtime stops a mod's computing thread for a garbage collection.
//
// A collection first stops every managed thread. The runtime (seen in 10.0.12 and 10.0.14) interrupts a thread that is
// computing with QueueUserAPC2(QUEUE_USER_APC_FLAGS_SPECIAL_USER_APC) when its probe at startup finds that the call is
// accepted, and then has no second way. Wine 11 (seen in GE-Proton 11-16 and Wine 11.23) accepts it, but hands the APC over
// only when the thread enters the system the next time. A loop that never does is never stopped, and every managed thread
// waits for it: the server's step, the client's main thread, everything (very likely the owner's freeze of
// 2026-12-22: the same picture, but no managed stacks were taken there).
//
// Without QueueUserAPC2 the runtime takes its older way (SuspendThread, GetThreadContext, SetThreadContext), as on Windows
// before 11 and as in every Wine before 11, which lacks the function. The runtime has no setting for it, so while it starts,
// coreclr.dll's own import of GetProcAddress answers "no such function" for this one name. Afterwards the import is as it
// was. No file changes, and Windows is left alone.
//
// That older way needs two things of Wine:
//  - AVX-512 must be off in the runtime. The registers the runtime saves and later restores come from another thread's
//    GetThreadContext, and Wine's server carries only xmm0-15 and the upper halves of ymm0-15 (server_protocol.h, struct
//    context_data). The rest came back as zeros: loops, also .NET's own vector code, went on with wrong values. With
//    DOTNET_EnableAVX512=0 the runtime uses nothing beyond ymm0-15.
//  - The context must say whether the thread was in user code (CONTEXT_EXCEPTION_REPORTING); the runtime touches no thread
//    without it. Wine 9.0 does not say so: a long loop stops the game there, and this file cannot help. can_interrupt()
//    asks the running Wine, so the log line is about what it does, not about its version.
#pragma once

#include <windows.h>

#include <atomic>
#include <cstdint>
#include <cstring>
#include <cwchar>

namespace kiln::clr {

inline std::atomic<bool> g_apc2_refused{false};  // the runtime asked for QueueUserAPC2 and was told there is none

inline FARPROC WINAPI get_proc_without_apc2(HMODULE module, LPCSTR name) {
    if (reinterpret_cast<uintptr_t>(name) > 0xFFFF && std::strcmp(name, "QueueUserAPC2") == 0) {
        g_apc2_refused = true;
        SetLastError(ERROR_PROC_NOT_FOUND);
        return nullptr;
    }
    return GetProcAddress(module, name);
}

/// The address slot of `image`'s import of GetProcAddress; null when it has none.
inline void** get_proc_import(void* image) {
    auto* base = static_cast<uint8_t*>(image);
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (!base || dos->e_magic != IMAGE_DOS_SIGNATURE) return nullptr;
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) return nullptr;
    const auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (!dir.VirtualAddress || !dir.Size) return nullptr;
    for (auto* d = reinterpret_cast<const IMAGE_IMPORT_DESCRIPTOR*>(base + dir.VirtualAddress); d->Name; ++d) {
        if (!d->OriginalFirstThunk) continue;
        const auto* names = reinterpret_cast<const IMAGE_THUNK_DATA*>(base + d->OriginalFirstThunk);
        auto* slots = reinterpret_cast<IMAGE_THUNK_DATA*>(base + d->FirstThunk);
        for (; names->u1.AddressOfData; ++names, ++slots) {
            if (IMAGE_SNAP_BY_ORDINAL(names->u1.Ordinal)) continue;
            const auto* by_name = reinterpret_cast<const IMAGE_IMPORT_BY_NAME*>(base + names->u1.AddressOfData);
            if (std::strcmp(reinterpret_cast<const char*>(by_name->Name), "GetProcAddress") == 0) return reinterpret_cast<void**>(&slots->u1.Function);
        }
    }
    return nullptr;
}

inline bool set_import(void** slot, void* value) {
    DWORD old = 0;
    if (!VirtualProtect(slot, sizeof *slot, PAGE_READWRITE, &old)) return false;
    InterlockedExchangePointer(slot, value);
    VirtualProtect(slot, sizeof *slot, old, &old);
    return true;
}

/// True when Wine says of a stopped thread that it was in user code, which the runtime needs before it redirects one.
/// Starts a thread that only computes, stops it once and ends it. Not under the loader lock.
inline bool can_interrupt() {
    struct Spin { std::atomic<bool> runs{false}, end{false}; } spin;
    const HANDLE thread = CreateThread(nullptr, 0, [](void* p) -> DWORD {
        auto& s = *static_cast<Spin*>(p);
        s.runs = true;
        while (!s.end.load(std::memory_order_relaxed)) YieldProcessor();
        return 0;
    }, &spin, 0, nullptr);
    if (!thread) return false;
    while (!spin.runs) Sleep(0);
    alignas(16) CONTEXT context{};
    context.ContextFlags = CONTEXT_CONTROL | CONTEXT_EXCEPTION_REQUEST;
    const bool stopped = SuspendThread(thread) != static_cast<DWORD>(-1);
    const bool read = stopped && GetThreadContext(thread, &context);
    if (stopped) ResumeThread(thread);
    spin.end = true;
    WaitForSingleObject(thread, INFINITE);
    CloseHandle(thread);
    return read && (context.ContextFlags & CONTEXT_EXCEPTION_REPORTING) != 0;
}

/// Lives while the runtime starts: keeps it off AVX-512 and, where this Wine has QueueUserAPC2, off that function.
/// Does nothing on Windows.
class WineApcGuard {
public:
    WineApcGuard() {
        const HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
        // wine_get_version can be hidden from programs (wine-staging's HideWineExports); wine_server_call is not
        if (!ntdll || (!GetProcAddress(ntdll, "wine_get_version") && !GetProcAddress(ntdll, "wine_server_call"))) return;
        wine_ = true;
        SetEnvironmentVariableW(L"DOTNET_EnableAVX512", L"0");
        const HMODULE kernel32 = GetModuleHandleW(L"kernel32.dll");
        has_apc2_ = kernel32 && GetProcAddress(kernel32, "QueueUserAPC2");
        g_apc2_refused = false;
        const auto reg = reinterpret_cast<Register>(GetProcAddress(ntdll, "LdrRegisterDllNotification"));
        if (!reg || reg(0, &on_module, this, &cookie_) < 0) cookie_ = nullptr;
    }
    ~WineApcGuard() {
        if (cookie_) {
            const auto unreg = reinterpret_cast<Unregister>(GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "LdrUnregisterDllNotification"));
            if (unreg) unreg(cookie_);
        }
        // mods look functions up through the same import (DllImport, NativeLibrary): theirs must be the real answers
        if (slot_ && *slot_ == reinterpret_cast<void*>(&get_proc_without_apc2)) set_import(slot_, original_);
    }
    WineApcGuard(const WineApcGuard&) = delete;
    WineApcGuard& operator=(const WineApcGuard&) = delete;

    bool wine() const { return wine_; }
    /// The runtime started under this guard and stops threads with SuspendThread: this Wine has no QueueUserAPC2, or the
    /// runtime asked for it and got none. False when coreclr.dll was in the process before.
    bool uses_suspend() const { return started_ && (!has_apc2_ || g_apc2_refused); }

private:
    struct Name { USHORT bytes, capacity; const wchar_t* text; };  // UNICODE_STRING
    struct Notice { ULONG flags; const Name* full; const Name* base_name; void* base; ULONG size; };  // LDR_DLL_LOADED_NOTIFICATION_DATA
    using Callback = void(CALLBACK*)(ULONG, const void*, void*);
    using Register = LONG(NTAPI*)(ULONG, Callback, void*, void**);
    using Unregister = LONG(NTAPI*)(void*);

    // with the loader's lock held, the image's imports bound and its entry point not yet called
    static void CALLBACK on_module(ULONG reason, const void* data, void* self) {
        const auto* n = static_cast<const Notice*>(data);
        constexpr wchar_t kName[] = L"coreclr.dll";
        constexpr size_t kLength = sizeof kName / sizeof kName[0] - 1;
        if (reason != 1 || !n || !n->base_name || n->base_name->bytes != kLength * sizeof(wchar_t)) return;
        if (_wcsnicmp(n->base_name->text, kName, kLength) != 0) return;
        auto* const guard = static_cast<WineApcGuard*>(self);
        guard->started_ = true;
        void** const slot = guard->slot_ || !guard->has_apc2_ ? nullptr : get_proc_import(n->base);
        if (!slot) return;
        guard->original_ = *slot;
        if (set_import(slot, reinterpret_cast<void*>(&get_proc_without_apc2))) guard->slot_ = slot;
    }

    void* cookie_ = nullptr;
    void** slot_ = nullptr;
    void* original_ = nullptr;
    bool wine_ = false, has_apc2_ = false, started_ = false;
};

}  // namespace kiln::clr
