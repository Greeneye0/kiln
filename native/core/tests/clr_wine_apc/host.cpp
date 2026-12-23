// SPDX-License-Identifier: MIT
// Starts ClrWineApc.dll (next to this exe, self-contained) through hostfxr with clr_apc.h's guard in place while the
// runtime starts, as clr.cpp does. KILN_TEST_NO_APC_GUARD=1 leaves the guard out, KILN_TEST_KEEP_AVX512=1 only its
// AVX-512 part. test-clr-wine-apc.sh runs it.
#include <cstdio>
#include <filesystem>
#include <optional>
#include <vector>

#include "../../src/clr_apc.h"
#include "../../src/clr_gc.h"

void stress_report();  // stress.cpp

// --delegate <dotnet root> <runtimeconfig.json>: clr.cpp's own calls on a real Kiln runtime folder; did it work after
// the first delegate? By hand (it needs kiln/dotnet and kiln/host; paths with backslashes, coreclr refuses others).
int delegate_check(const std::filesystem::path& root, const wchar_t* config, const wchar_t* self) {
    std::filesystem::path fxr;
    for (auto& e : std::filesystem::directory_iterator(root / L"host" / L"fxr")) fxr = e.path() / L"hostfxr.dll";
    const HMODULE h = LoadLibraryExW(fxr.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!h) return 90;
    struct { size_t size; const wchar_t* host; const wchar_t* root; } params{sizeof params, self, root.c_str()};
    const auto init = reinterpret_cast<int(__cdecl*)(const wchar_t*, const void*, void**)>(GetProcAddress(h, "hostfxr_initialize_for_runtime_config"));
    const auto get = reinterpret_cast<int(__cdecl*)(void*, int, void**)>(GetProcAddress(h, "hostfxr_get_runtime_delegate"));
    void *ctx = nullptr, *load = nullptr;
    if (init(config, &params, &ctx) < 0 || !ctx) return 91;
    const bool before = GetModuleHandleW(L"coreclr.dll") != nullptr;
    wchar_t off[4]{};
    const bool with = !GetEnvironmentVariableW(L"KILN_TEST_NO_APC_GUARD", off, 4);
    std::optional<kiln::clr::WineApcGuard> held;
    if (with) held.emplace();
    const int rc = get(ctx, 7, &load);
    std::printf("delegate rc 0x%08x, coreclr loaded before %d after %d, wine %d, uses SuspendThread %d\n", rc, before,
                GetModuleHandleW(L"coreclr.dll") != nullptr, with && held->wine(), with && held->uses_suspend());
    return rc == 0 && load && !before && (!with || held->uses_suspend() == held->wine()) ? 0 : 92;
}

std::optional<kiln::clr::WineApcGuard> g_guard;

// Program.cs calls it first, with the runtime up: the guard goes, as in clr.cpp after the first delegate. Returns bits:
// 1 = kernel32 has QueueUserAPC2, 2 = the guard was there and did not work, 4 = this Wine cannot interrupt a computing thread.
extern "C" __declspec(dllexport) int runtime_is_up() {
    const bool bad = g_guard && g_guard->wine() != g_guard->uses_suspend();
    const bool stuck = g_guard && g_guard->wine() && !kiln::clr::can_interrupt();
    g_guard.reset();
    return (GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "QueueUserAPC2") ? 1 : 0) | (bad ? 2 : 0) | (stuck ? 4 : 0);
}

int wmain(int argc, wchar_t** argv) {
    static wchar_t self[32768];
    GetModuleFileNameW(nullptr, self, 32768);
    if (argc == 4 && !std::wcscmp(argv[1], L"--delegate")) return delegate_check(argv[2], argv[3], self);
    const auto dir = std::filesystem::path(self).parent_path();
    const auto app = dir / L"ClrWineApc.dll";
    using Main = int(__cdecl*)(int, const wchar_t**, const wchar_t*, const wchar_t*, const wchar_t*);
    const HMODULE fxr = LoadLibraryExW((dir / L"hostfxr.dll").c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    const auto run = fxr ? reinterpret_cast<Main>(GetProcAddress(fxr, "hostfxr_main_startupinfo")) : nullptr;
    if (!run) { std::printf("no hostfxr\n"); return 90; }
    std::vector<const wchar_t*> args{self};
    for (int i = 1; i < argc; ++i) args.push_back(argv[i]);
    wchar_t on[4]{};
    if (!GetEnvironmentVariableW(L"KILN_TEST_NO_APC_GUARD", on, 4)) g_guard.emplace();
    if (GetEnvironmentVariableW(L"KILN_TEST_KEEP_AVX512", on, 4)) SetEnvironmentVariableW(L"DOTNET_EnableAVX512", nullptr);
    if (const auto range = kiln::clr::fit_gc_region_range()) std::printf("GC region range %llu MB\n", range >> 20);
    const int rc = run(static_cast<int>(args.size()), args.data(), self, dir.c_str(), app.c_str());
    stress_report();
    return rc;
}
