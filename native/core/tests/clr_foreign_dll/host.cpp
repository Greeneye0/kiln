// SPDX-License-Identifier: MIT
// Stands in for the game, for test-clr-foreign-dll-wine.sh: it imports MiniDumpWriteDump from dbghelp.dll by name, then makes
// clr.cpp's own calls up to the first loaded assembly.
//   clr-foreign-dll-host <assembly> [repair] [load:<dll>]...
// Exit 0: the assembly loaded; 3: it did not (the code is printed); 9x: the test itself is broken.
#include <windows.h>
#include <dbghelp.h>
#include <psapi.h>

#include <cstdio>
#include <cstring>
#include <filesystem>
#include <string>
#include <vector>

#include "clr_diag.h"

// Count only the production header's calls. Simulate another loader winning the race to one slot.
static unsigned scans, files, loads, lookups, writes, searches;
static HMODULE proxy;
static bool race, no_system, retry_restore, wrong_target;
static void** raced_slot;
static int marker;
static std::vector<std::pair<void*, DWORD>> pages;
static BOOL protect(void* p, SIZE_T n, DWORD rights, DWORD* old) {
    MEMORY_BASIC_INFORMATION info{};
    if (retry_restore && pages.empty()) {
        DWORD ignored;
        if (!VirtualProtect(p, n, PAGE_READONLY, &ignored)) return FALSE;
    }
    if (!VirtualQuery(p, &info, sizeof info)) return FALSE;
    if (retry_restore && !pages.empty() && pages.back().first == p) {
        retry_restore = false;
        return FALSE;
    }
    if (!VirtualProtect(p, n, rights, old)) return FALSE;
    if (pages.empty() || pages.back().first != p) {
        ++writes;
        pages.emplace_back(p, info.Protect);
        if (race && !raced_slot) {
            raced_slot = static_cast<void**>(p);
            InterlockedExchangePointer(raced_slot, &marker);
        }
    }
    return TRUE;
}
static FARPROC resolve(HMODULE m, const char* name) {
    if (m == proxy) ++lookups;
    // Model a system forwarder ending in a game-folder DLL. Never call that address.
    if (wrong_target && m == GetModuleHandleW(L"ntdll.dll") && !IS_INTRESOURCE(name) && !std::strcmp(name, "RtlImageNtHeader"))
        return GetProcAddress(proxy, "MiniDumpWriteDump");
    return GetProcAddress(m, name);
}
#define VirtualProtect protect
#define K32EnumProcessModules(...) (++scans, K32EnumProcessModules(__VA_ARGS__))
#define GetModuleHandleExW(flags, name, m) (searches += !((flags) & GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS), GetModuleHandleExW(flags, name, m))
#define GetFileAttributesW(...) (++files, GetFileAttributesW(__VA_ARGS__))
#define LoadLibraryExW(...) (++loads, LoadLibraryExW(__VA_ARGS__))
#define GetProcAddress resolve
#define GetSystemDirectoryW(...) (no_system ? 0u : GetSystemDirectoryW(__VA_ARGS__))
#include "clr_imports.h"
#undef GetSystemDirectoryW
#undef GetProcAddress
#undef LoadLibraryExW
#undef GetFileAttributesW
#undef K32EnumProcessModules
#undef GetModuleHandleExW
#undef VirtualProtect

extern "C" __declspec(dllexport) __declspec(noinline) int game_function() {
    volatile int a = 3, b = 4, c = 5;  // room for a 12-byte jump
    return a * b - c - 6;              // 1
}

int wmain(int argc, wchar_t** argv) {
    setvbuf(stdout, nullptr, _IONBF, 0);
    const std::filesystem::path self = kiln::clr::module_path(nullptr), dir = self.parent_path(), root = dir / L"kiln" / L"dotnet";
    bool repair = false;
    for (int i = 2; i < argc; ++i) {
        const std::wstring a = argv[i];
        if (a == L"repair") repair = true;
        else if (a == L"race") race = true;
        else if (a == L"retry-restore") retry_restore = true;
        else if (a == L"wrong-target") wrong_target = true;
        else if (a == L"no-system") no_system = true;
        else if (a.starts_with(L"load:") && !LoadLibraryW(a.substr(5).c_str())) return std::printf("no %ls\n", a.c_str() + 5), 90;
    }
    std::filesystem::path fxr;
    for (auto& e : std::filesystem::directory_iterator(root / L"host" / L"fxr")) fxr = e.path() / L"hostfxr.dll";
    const HMODULE h = LoadLibraryExW(fxr.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!h) return std::printf("no hostfxr\n"), 91;
    struct { size_t size; const wchar_t* host; const wchar_t* root; } params{sizeof params, self.c_str(), root.c_str()};
    const auto init = reinterpret_cast<int(__cdecl*)(const wchar_t*, const void*, void**)>(GetProcAddress(h, "hostfxr_initialize_for_runtime_config"));
    const auto get = reinterpret_cast<int(__cdecl*)(void*, int, void**)>(GetProcAddress(h, "hostfxr_get_runtime_delegate"));
    void *ctx = nullptr, *load = nullptr;
    int rc = init((dir / L"test.runtimeconfig.json").c_str(), &params, &ctx);
    if (rc < 0 || !ctx) return std::printf("init 0x%08x\n", rc), 92;
    rc = get(ctx, 7, &load);
    if (!load) return std::printf("delegate 0x%08x\n", rc), 93;

    if (no_system && !SetCurrentDirectoryW(dir.c_str())) return 97;
    proxy = GetModuleHandleW(L"dbghelp.dll");
    const auto foreign = kiln::clr::foreign_system_dlls(dir.native());
    if (foreign.empty() && repair) {
        LARGE_INTEGER start{}, end{}, freq{};
        QueryPerformanceFrequency(&freq);
        QueryPerformanceCounter(&start);
        for (int i = 0; i < 1000; ++i) if (!kiln::clr::foreign_system_dlls(dir.native()).empty()) return 98;
        QueryPerformanceCounter(&end);
        std::printf("  no proxy: %.2f us per check (1000 runs)\n", 1000.0 * (end.QuadPart - start.QuadPart) / freq.QuadPart);
    }
    for (const auto& f : foreign) {
        std::string name(f.name.begin(), f.name.end());
        std::printf("  foreign: %s\n", kiln::clr::describe_dll(name, kiln::clr::version_resource(f.module.get())).c_str());
    }
    bool all_done = true, rejected = false;
    if (repair)
        for (const auto& r : kiln::clr::repair_system_imports(foreign, (dir / L"kiln").wstring())) {
            std::printf("  %ls: %s of %ls: %s\n", r.user.c_str(), r.function.c_str(), r.name.c_str(), r.done ? "repaired" : "NOT repaired");
            all_done &= r.done;
            if (!r.done && r.function == "ImageNtHeader") rejected = true;
        }

    std::printf("  scans=%u searches=%u files=%u loads=%u proxy-lookups=%u writes=%u\n", scans, searches, files, loads, lookups, writes);
    for (const auto& [slot, before] : pages) {
        MEMORY_BASIC_INFORMATION info{};
        if (!VirtualQuery(slot, &info, sizeof info) || info.Protect != before)
            return std::printf("rights changed from %lx to %lx\n", before, info.Protect), 95;
    }
    if (race) return raced_slot && *raced_slot == &marker ? 0 : 96;
    if (wrong_target) return rejected ? 0 : 99;
    if (retry_restore) return 100;
    const auto assembly = dir / argv[1];
    rc = reinterpret_cast<int(__stdcall*)(const wchar_t*, void*, void*)>(load)(assembly.c_str(), nullptr, nullptr);
    std::printf("  load_assembly 0x%08x\n", rc);
    if (const auto* calls = reinterpret_cast<const unsigned*>(GetProcAddress(proxy, "image_calls")))
        std::printf("  tool ImageNtHeader called: %s\n", *calls ? "yes" : "no");
    std::printf("  mscoree.dll: %s\n", GetModuleHandleW(L"mscoree.dll") ? "loaded" : "not loaded");

    // the other tool goes on working: its DLL is the game's dbghelp.dll, and its hook is in place
    SetLastError(0);
    MiniDumpWriteDump(nullptr, 0, nullptr, MiniDumpNormal, nullptr, nullptr, nullptr);
    std::printf("  the game's MiniDumpWriteDump: %s, game function: %s\n", GetLastError() == 0x4B494C4E ? "the tool's" : "the system's",
                game_function() == 2 ? "the tool's" : "the game's");
    return rc ? 3 : all_done ? 0 : 94;
}
