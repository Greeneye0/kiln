// SPDX-License-Identifier: MIT
// Starts ClrWineApc.dll (next to this exe, self-contained) through hostfxr, as clr.cpp starts Kiln.Host, with clr_apc.h's
// guard in place while the runtime loads. KILN_TEST_NO_APC_GUARD=1 leaves the guard out. test-clr-wine-apc.sh runs it.
#include <cstdio>
#include <filesystem>
#include <optional>
#include <vector>

#include "../../src/clr_apc.h"

// --delegate <dotnet root> <runtimeconfig.json>: clr.cpp's own calls on a real Kiln runtime folder; is the guard in after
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
    std::printf("delegate rc 0x%08x, coreclr loaded before %d after %d, wine %d, guard applied %d\n", rc, before,
                GetModuleHandleW(L"coreclr.dll") != nullptr, with && held->wine(), with && held->applied());
    return rc == 0 && load && !before && (!with || held->applied() == held->wine()) ? 0 : 92;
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
    wchar_t off[4]{};
    std::optional<kiln::clr::WineApcGuard> guard;
    if (!GetEnvironmentVariableW(L"KILN_TEST_NO_APC_GUARD", off, 4)) guard.emplace();
    const int rc = run(static_cast<int>(args.size()), args.data(), self, dir.c_str(), app.c_str());
    if (guard && guard->wine() && !guard->applied()) { std::printf("the guard did not reach coreclr.dll\n"); return 92; }
    if (guard && !guard->wine() && guard->applied()) { std::printf("the guard acted on Windows\n"); return 94; }
    // everyone else still finds the function (null only on a system that has none)
    const HMODULE k32 = GetModuleHandleW(L"kernel32.dll");
    if (GetProcAddress(k32, "QueueUserAPC") && guard && guard->wine() && !GetProcAddress(k32, "QueueUserAPC2")) { std::printf("QueueUserAPC2 is gone for others\n"); return 93; }
    return rc;
}
