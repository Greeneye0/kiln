// SPDX-License-Identifier: MIT
#include "clr.h"

#include <fstream>

#include "api.h"
#include "clr_apc.h"
#include "clr_diag.h"
#include "clr_gc.h"
#include "profile.h"
#include "kiln_mod_files.hpp"
#include "log.h"
#include "tasks_host.h"

namespace kiln::clr {
namespace {

// hostfxr.h / coreclr_delegates.h, reduced to what we call.
struct hostfxr_initialize_parameters {
    size_t size;
    const wchar_t* host_path;
    const wchar_t* dotnet_root;
};
using hostfxr_initialize_for_runtime_config_fn = int(__cdecl*)(const wchar_t* runtime_config,
                                                               const hostfxr_initialize_parameters* params,
                                                               void** host_context);
using hostfxr_get_runtime_delegate_fn = int(__cdecl*)(void* host_context, int type, void** delegate);
using hostfxr_close_fn = int(__cdecl*)(void* host_context);
using hostfxr_set_error_writer_fn = void*(__cdecl*)(void(__cdecl*)(const wchar_t*));
// .NET 8+: load into the default AssemblyLoadContext, so Kiln.Host and Kiln.Api live there and every mod's
// collectible context can fall back to them by name.
using load_assembly_fn = int(__stdcall*)(const wchar_t* assembly_path, void* load_context, void* reserved);
using get_function_pointer_fn = int(__stdcall*)(const wchar_t* type_name, const wchar_t* method_name,
                                                const wchar_t* delegate_type_name, void* load_context, void* reserved,
                                                void** delegate);
using load_assembly_and_get_function_pointer_fn = int(__stdcall*)(const wchar_t* assembly_path,
                                                                  const wchar_t* type_name,
                                                                  const wchar_t* method_name,
                                                                  const wchar_t* delegate_type_name, void* reserved,
                                                                  void** delegate);
constexpr int kHdtLoadAssemblyAndGetFunctionPointer = 5;
constexpr int kHdtGetFunctionPointer = 6;
constexpr int kHdtLoadAssembly = 7;
const wchar_t* const kUnmanagedCallersOnly = reinterpret_cast<const wchar_t*>(-1);

using HostInitFn = int(__cdecl*)(const KilnApi* api);

bool g_running = false;
HostInitFn g_host_init = nullptr, g_prepare_files = nullptr, g_prepare_server_cook = nullptr;
double g_load_ms = 0;

void __cdecl error_writer(const wchar_t* message) {
    log::write(KILN_LOG_ERROR, "hostfxr", to_utf8(message ? message : L"(null)"));
}

std::filesystem::path find_hostfxr(const std::filesystem::path& root) {
    std::error_code ec;
    std::filesystem::path best;
    for (auto& entry : std::filesystem::directory_iterator(root / L"host" / L"fxr", ec)) {
        const auto candidate = entry.path() / L"hostfxr.dll";
        if (std::filesystem::exists(candidate, ec) && (best.empty() || entry.path().filename() > best.parent_path().filename()))
            best = candidate;
    }
    return best;
}

void log_optiscaler_dbghelp_hint(int32_t rc) {
    const HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    const bool under_wine = ntdll && GetProcAddress(ntdll, "wine_get_version") != nullptr;
    if (!under_wine) return;
    bool dbghelp_is_opti = false;
    bool checked_loaded = false;
    if (const HMODULE mod = GetModuleHandleW(L"dbghelp.dll")) {
        std::wstring path(32768, L'\0');
        const DWORD len = GetModuleFileNameW(mod, path.data(), static_cast<DWORD>(path.size()));
        if (len > 0 && len < path.size()) {
            path.resize(len);
            checked_loaded = true;
            const std::filesystem::path p(path);
            if (is_dbghelp_dll_name(to_utf8(p.filename().wstring())) && is_optiscaler_pe_file(p))
                dbghelp_is_opti = true;
        }
    }
    if (!dbghelp_is_opti && !checked_loaded) {
        const auto p = paths().game / L"dbghelp.dll";
        if (is_optiscaler_pe_file(p)) dbghelp_is_opti = true;
    }
    const std::string msg = clr_optiscaler_dbghelp_warning(true, dbghelp_is_opti, static_cast<uint32_t>(rc));
    if (!msg.empty()) KLOG_E("%s", msg.c_str());
}

}  // namespace

bool running() { return g_running; }

static bool load_host() {
    if (g_host_init) return true;
    const auto root = paths().kiln / L"dotnet";
    const auto host_dir = paths().kiln / L"host";
    const auto fxr = find_hostfxr(root);
    if (fxr.empty()) {
        KLOG_I("clr: no runtime under kiln/dotnet; managed mods are off");
        return false;
    }
    // Wine maps W^X double-mapped JIT pages poorly; the CLR runs fine without it.
    SetEnvironmentVariableW(L"DOTNET_EnableWriteXorExecute", L"0");
    SetEnvironmentVariableW(L"DOTNET_gcServer", L"0");
    const double t0 = now_ms();
    HMODULE h = LoadLibraryExW(fxr.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!h) {
        KLOG_E("clr: LoadLibrary(%s) failed: %lu", to_utf8(fxr.wstring()).c_str(), GetLastError());
        return false;
    }
    auto init = reinterpret_cast<hostfxr_initialize_for_runtime_config_fn>(
        GetProcAddress(h, "hostfxr_initialize_for_runtime_config"));
    auto get_delegate =
        reinterpret_cast<hostfxr_get_runtime_delegate_fn>(GetProcAddress(h, "hostfxr_get_runtime_delegate"));
    auto close = reinterpret_cast<hostfxr_close_fn>(GetProcAddress(h, "hostfxr_close"));
    auto set_writer = reinterpret_cast<hostfxr_set_error_writer_fn>(GetProcAddress(h, "hostfxr_set_error_writer"));
    if (!init || !get_delegate || !close) {
        KLOG_E("clr: hostfxr exports missing");
        return false;
    }
    if (set_writer) set_writer(&error_writer);
    if (const auto range = fit_gc_region_range())
        KLOG_W("clr: a virtual memory limit on this process (ulimit -v, LimitAS=) leaves too little address space for .NET's usual 16 GB beside the game; the mods' .NET heap can grow to %.1f GB", static_cast<double>(range) / (1ull << 30));
    const std::wstring exe = paths().exe.wstring();
    const std::wstring dotnet_root = root.wstring();
    hostfxr_initialize_parameters params{sizeof(params), exe.c_str(), dotnet_root.c_str()};
    void* ctx = nullptr;
    const auto runtime_config = host_dir / L"Kiln.Host.runtimeconfig.json";
    int rc = init(runtime_config.c_str(), &params, &ctx);
    if (rc < 0 || !ctx) {  // 1 and 2 are success codes (already initialised / different properties)
        KLOG_E("clr: hostfxr_initialize_for_runtime_config failed (0x%08x)", rc);
        log_optiscaler_dbghelp_hint(rc);
        return false;
    }
    // Preferred: Kiln.Api + Kiln.Host in the default load context. Fallback (seen under Wine: load_assembly returns
    // 0x8007007E): hostfxr's isolated component context; mods still share one Kiln.Api because each mod context
    // hands out the host's copy by name.
    load_assembly_fn load = nullptr;
    get_function_pointer_fn get_fn = nullptr;
    load_assembly_and_get_function_pointer_fn load_isolated = nullptr;
    {
        WineApcGuard guard;  // the first delegate loads and starts coreclr.dll
        rc = get_delegate(ctx, kHdtLoadAssembly, reinterpret_cast<void**>(&load));
        // with no delegate the runtime did not start: nothing about how Wine stops its threads is the reason
        if (!load)
            KLOG_E("clr: .NET did not start: hostfxr_get_runtime_delegate failed (0x%08x)", rc);
        else if (guard.wine() && !guard.uses_suspend())
            KLOG_W("clr: Wine: .NET did not start the way Kiln prepares it (it was in the process before, or it is another build); a mod's long loop without system calls can stop the game at a garbage collection");
        else if (guard.wine() && !can_interrupt())
            KLOG_W("clr: Wine: this Wine is too old to interrupt a computing thread for .NET; a mod's long loop without system calls stops the game at the next garbage collection (GE-Proton 11 can)");
        else if (guard.wine())
            KLOG_I("clr: Wine: garbage collections stop threads with SuspendThread, so a mod's long loop does not stop the game; .NET runs without AVX-512, which Wine does not save for a stopped thread");
    }
    get_delegate(ctx, kHdtGetFunctionPointer, reinterpret_cast<void**>(&get_fn));
    get_delegate(ctx, kHdtLoadAssemblyAndGetFunctionPointer, reinterpret_cast<void**>(&load_isolated));
    close(ctx);
    auto& host_init = g_host_init;
    const char* mode = "default context";
    if (load && get_fn) {
        for (const wchar_t* name : {L"Kiln.Api.dll", L"Kiln.Host.dll"}) {
            const auto assembly = host_dir / name;
            rc = load(assembly.c_str(), nullptr, nullptr);
            if (rc != 0) {
                KLOG_W("clr: load_assembly(%s) failed (0x%08x); trying the isolated loader",
                       to_utf8(assembly.filename().wstring()).c_str(), rc);
                break;
            }
        }
        if (rc == 0) {
            rc = get_fn(L"Kiln.Host.Entry, Kiln.Host", L"Init", kUnmanagedCallersOnly, nullptr, nullptr,
                        reinterpret_cast<void**>(&host_init));
            if (host_init) {
                get_fn(L"Kiln.Host.Entry, Kiln.Host", L"PrepareModFiles", kUnmanagedCallersOnly, nullptr, nullptr,
                       reinterpret_cast<void**>(&g_prepare_files));
                get_fn(L"Kiln.Host.Entry, Kiln.Host", L"PrepareServerCook", kUnmanagedCallersOnly, nullptr, nullptr,
                       reinterpret_cast<void**>(&g_prepare_server_cook));
            }
        }
    }
    if (!host_init && load_isolated) {
        mode = "isolated context";
        const auto assembly = host_dir / L"Kiln.Host.dll";
        rc = load_isolated(assembly.c_str(), L"Kiln.Host.Entry, Kiln.Host", L"Init", kUnmanagedCallersOnly, nullptr,
                           reinterpret_cast<void**>(&host_init));
        if (host_init) {
            load_isolated(assembly.c_str(), L"Kiln.Host.Entry, Kiln.Host", L"PrepareModFiles", kUnmanagedCallersOnly, nullptr,
                          reinterpret_cast<void**>(&g_prepare_files));
            load_isolated(assembly.c_str(), L"Kiln.Host.Entry, Kiln.Host", L"PrepareServerCook", kUnmanagedCallersOnly, nullptr,
                          reinterpret_cast<void**>(&g_prepare_server_cook));
        }
    }
    if (!host_init) {
        KLOG_E("clr: loading Kiln.Host.Entry.Init failed (0x%08x)", rc);
        log_optiscaler_dbghelp_hint(rc);
        return false;
    }
    KLOG_I("clr: Kiln.Host loaded (%s)", mode);
    g_load_ms = now_ms() - t0;
    return true;
}

bool packages_present() {
    const auto& state = profile::state();
    if (state.mode == KILN_PROFILE_NO_MODS || state.mode == KILN_PROFILE_INVALID) return false;
    std::vector<std::filesystem::path> sources;
    const bool dropins = profile::dropins(KILN_PROFILE_KIND_KILN);
    // Even a switched-off package can share its id with an independent, enabled drop-in folder.
    // Let the host publish the folder winner rather than letting native readers mask it by profile id.
    for (const auto& entry : state.mods[KILN_PROFILE_KIND_KILN]) if (entry.enabled || dropins) sources.emplace_back(to_wide(entry.path));
    return mod_files::has_packages(sources, paths().mods, dropins);
}

bool prepare_mod_files(const KilnApi* api) {
    if (!load_host() || !g_prepare_files) { KLOG_E("clr: package file preflight is unavailable; packages need a matching Kiln.Host"); return false; }
    const int rc = g_prepare_files(api);
    if (rc != 0) KLOG_E("clr: package file preflight returned %d", rc);
    return rc == 0;
}

static bool dir_may_need_server_cook(const std::filesystem::path& mod_dir) {
    namespace fs = std::filesystem;
    std::error_code ec;
    if (!fs::is_directory(mod_dir, ec)) return false;
    for (auto it = fs::directory_iterator(mod_dir, ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
        const auto name = it->path().filename().wstring();
        if (name.empty() || name[0] == L'.') continue;
        if (it->is_directory(ec) && fs::is_regular_file(it->path() / L"cook.json", ec)) return true;
    }
    const auto blocks = mod_dir / L"blocks";
    if (!fs::is_directory(blocks, ec)) return false;
    for (auto it = fs::directory_iterator(blocks, ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
        const auto p = it->path();
        const auto name = p.filename().wstring();
        if (name.empty() || name[0] == L'.' || !it->is_regular_file(ec)) continue;
        if (p.extension() != L".json" && p.extension() != L".JSON") continue;
        const auto sz = it->file_size(ec);
        if (ec || sz > 256u * 1024u) return true;
        std::ifstream in(p, std::ios::binary);
        if (!in) continue;
        std::string text(static_cast<size_t>(sz), '\0');
        if (!in.read(text.data(), static_cast<std::streamsize>(sz))) continue;
        if (text.find("\"animations\"") != std::string::npos || text.find("\"bodies\"") != std::string::npos ||
            text.find("\"sounds\"") != std::string::npos || text.find("\"creatures\"") != std::string::npos ||
            text.find("\"npcs\"") != std::string::npos)
            return true;
    }
    return false;
}

bool server_cook_candidates_present() {
    namespace fs = std::filesystem;
    const auto& state = profile::state();
    if (state.mode == KILN_PROFILE_NO_MODS || state.mode == KILN_PROFILE_INVALID) return false;
    std::vector<fs::path> dirs;
    if (mod_files::read(paths().state, dirs)) {
        for (const auto& dir : dirs)
            if (dir_may_need_server_cook(dir)) return true;
        return false;
    }
    for (const auto& entry : state.mods[KILN_PROFILE_KIND_KILN])
        if (entry.enabled) dirs.emplace_back(to_wide(entry.path));
    if (profile::dropins(KILN_PROFILE_KIND_KILN)) {
        std::error_code ec;
        for (auto it = fs::directory_iterator(paths().mods, ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
            if (it->is_directory(ec) && !fs::exists(it->path() / L".disabled", ec))
                dirs.push_back(it->path());
        }
    }
    for (const auto& dir : dirs)
        if (dir_may_need_server_cook(dir)) return true;
    return false;
}

bool prepare_server_cook(const KilnApi* api) {
    if (!load_host() || !g_prepare_server_cook) { KLOG_E("clr: server cook preflight is unavailable; need a matching Kiln.Host"); return false; }
    const int rc = g_prepare_server_cook(api);
    if (rc != 0) KLOG_E("clr: server cook preflight returned %d", rc);
    return rc == 0;
}

bool boot(const KilnApi* api) {
    if (!load_host()) return false;
    const double t1 = now_ms();
    // the managed host's KilnApi view: for the core's own public KilnApi (boot.cpp passes api()), the same table plus
    // the core's kiln.internal.tasks.host lease table; any other table is handed over as it is
    const int rc = g_host_init(api == kiln::api() ? api_for_managed_host() : api);
    if (rc != 0) {
        KLOG_E("clr: Kiln.Host.Init returned %d", rc);
        log_optiscaler_dbghelp_hint(rc);
        return false;
    }
    g_running = true;
    KLOG_I("clr: .NET up in %.0f ms, Kiln.Host initialised in %.0f ms", g_load_ms, now_ms() - t1);
    return true;
}

}  // namespace kiln::clr
