// SPDX-License-Identifier: MIT
// Wine only: keeps the .NET runtime off "special user APCs", so a mod's long computation cannot stop the whole game.
//
// A garbage collection first stops every managed thread. The runtime (seen in 10.0.12 and 10.0.14) interrupts a thread that
// is computing with QueueUserAPC2(QUEUE_USER_APC_FLAGS_SPECIAL_USER_APC) when its probe at startup finds that the call is
// accepted, and then has no second way. Wine (seen in Proton GE 11-16 and Wine 11.23) accepts it, but hands the APC over
// only when the thread enters the system the next time. A loop that never does is never stopped, and every managed thread
// waits for it: the server's step, the client's main thread, everything (the owner's freeze of 2026-12-22).
//
// Without QueueUserAPC2 the runtime takes its older way (SuspendThread and a changed context), as on Windows 10, which
// works in Wine. The runtime has no setting for it, so coreclr.dll's own import of GetProcAddress answers "no such
// function" for this one name. Nobody else's calls change, no file changes, and Windows is left alone.
#pragma once

#include <windows.h>

#include <cstdint>
#include <cstring>
#include <cwchar>

namespace kiln::clr {

inline FARPROC WINAPI get_proc_without_apc2(HMODULE module, LPCSTR name) {
    if (reinterpret_cast<uintptr_t>(name) > 0xFFFF && std::strcmp(name, "QueueUserAPC2") == 0) {
        SetLastError(ERROR_PROC_NOT_FOUND);
        return nullptr;
    }
    return GetProcAddress(module, name);
}

/// Points `image`'s import of GetProcAddress at get_proc_without_apc2. False when it has none (or it cannot be written).
inline bool hide_apc2_from(void* image) {
    auto* base = static_cast<uint8_t*>(image);
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (!base || dos->e_magic != IMAGE_DOS_SIGNATURE) return false;
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) return false;
    const auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (!dir.VirtualAddress || !dir.Size) return false;
    for (auto* d = reinterpret_cast<const IMAGE_IMPORT_DESCRIPTOR*>(base + dir.VirtualAddress); d->Name; ++d) {
        if (!d->OriginalFirstThunk) continue;
        const auto* names = reinterpret_cast<const IMAGE_THUNK_DATA*>(base + d->OriginalFirstThunk);
        auto* slots = reinterpret_cast<IMAGE_THUNK_DATA*>(base + d->FirstThunk);
        for (; names->u1.AddressOfData; ++names, ++slots) {
            if (IMAGE_SNAP_BY_ORDINAL(names->u1.Ordinal)) continue;
            const auto* by_name = reinterpret_cast<const IMAGE_IMPORT_BY_NAME*>(base + names->u1.AddressOfData);
            if (std::strcmp(reinterpret_cast<const char*>(by_name->Name), "GetProcAddress") != 0) continue;
            DWORD old = 0;
            if (!VirtualProtect(&slots->u1.Function, sizeof slots->u1.Function, PAGE_READWRITE, &old)) return false;
            slots->u1.Function = reinterpret_cast<ULONGLONG>(&get_proc_without_apc2);
            VirtualProtect(&slots->u1.Function, sizeof slots->u1.Function, old, &old);
            return true;
        }
    }
    return false;
}

/// While it lives, a coreclr.dll that loads gets hide_apc2_from before any of its code runs. Does nothing on Windows.
class WineApcGuard {
public:
    WineApcGuard() {
        const HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
        if (!ntdll || !GetProcAddress(ntdll, "wine_get_version")) return;
        wine_ = true;
        const auto reg = reinterpret_cast<Register>(GetProcAddress(ntdll, "LdrRegisterDllNotification"));
        if (!reg || reg(0, &on_module, this, &cookie_) < 0) cookie_ = nullptr;
    }
    ~WineApcGuard() {
        if (!cookie_) return;
        const auto unreg = reinterpret_cast<Unregister>(GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "LdrUnregisterDllNotification"));
        if (unreg) unreg(cookie_);
    }
    WineApcGuard(const WineApcGuard&) = delete;
    WineApcGuard& operator=(const WineApcGuard&) = delete;

    bool wine() const { return wine_; }
    bool applied() const { return applied_; }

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
        if (_wcsnicmp(n->base_name->text, kName, kLength) == 0 && hide_apc2_from(n->base)) static_cast<WineApcGuard*>(self)->applied_ = true;
    }

    void* cookie_ = nullptr;
    bool wine_ = false, applied_ = false;
};

}  // namespace kiln::clr
