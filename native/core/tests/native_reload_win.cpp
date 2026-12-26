// SPDX-License-Identifier: MIT
// Real Windows/Wine hot-reload integration test: real kiln.hooks v2 chains (hooks.cpp, hooks_chain.cpp,
// hooks_chain_asm.cpp, hooks_seh.cpp), real shadow-copied DLLs via LoadLibraryExW, real SRWLOCK leases, real SEH
// fault containment, two mods sharing one function, forgotten hooks, rollback/resume, and multithreaded reloads.
// Run via native/core/tests/test-native-reload-wine.sh.
#include <windows.h>
#include <psapi.h>

#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <map>
#include <mutex>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "common.h"
#include "hot_reload_core.h"
#include "image.h"
#include "kiln_native.h"
#include "log.h"
#include "native_reload.h"
#include "registry.h"
#include "services/hooks_chain.h"
#include "services/hooks_code.h"
#include "services/hooks_internal.h"
#include "services/kiln_hooks.h"
#include "services/service.h"
#include "sigdb.h"
#include "tick.h"

namespace fs = std::filesystem;
namespace chain = kiln::hooks::chain;

// ---------------------------------------------------------------------------------------------------------------------
// Minimal kiln-core stubs (same pattern as hooks_v2_test.cpp)
namespace {

std::mutex g_stub_mu;
std::map<KilnOwner, std::string> g_owners = {{0, "kiln"}};
std::set<KilnOwner> g_retired;
KilnOwner g_next_owner = 1;
kiln::svc::Service* g_hooks_service = nullptr;
fs::path g_work_dir;

}  // namespace

namespace kiln {
ImageInfo g_image;
const ImageInfo& image() { return g_image; }
const Paths& paths() {
    static Paths p;
    p.state = g_work_dir / L"state";
    if (p.game.empty()) p.game = g_work_dir;
    return p;
}
std::string to_utf8(std::wstring_view w) {
    if (w.empty()) return {};
    std::string s(static_cast<size_t>(WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0,
                                                          nullptr, nullptr)),
                  0);
    WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), s.data(), static_cast<int>(s.size()), nullptr,
                        nullptr);
    return s;
}
std::wstring to_wide(std::string_view s) {
    if (s.empty()) return {};
    std::wstring w(static_cast<size_t>(MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0)),
                   0);
    MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), w.data(), static_cast<int>(w.size()));
    return w;
}
double now_ms() {
    LARGE_INTEGER f{}, c{};
    QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&c);
    return 1000.0 * static_cast<double>(c.QuadPart) / static_cast<double>(f.QuadPart);
}
std::string utc_now() { return "2026-01-01T00:00:00Z"; }
bool write_file_atomic(const fs::path& file, std::string_view text) {
    std::error_code ec;
    fs::create_directories(file.parent_path(), ec);
    std::ofstream out(file, std::ios::binary | std::ios::trunc);
    out << text;
    return static_cast<bool>(out);
}
namespace log {
void writef(int, const char*, const char*, ...) {}
}  // namespace log
namespace reg {
KilnOwner owner_create(std::string_view id) {
    std::lock_guard lock(g_stub_mu);
    const KilnOwner o = g_next_owner++;
    g_owners[o] = std::string(id);
    return o;
}
std::string owner_name(KilnOwner o) {
    std::lock_guard lock(g_stub_mu);
    auto it = g_owners.find(o);
    return it == g_owners.end() ? "(revoked)" : it->second;
}
bool owner_alive(KilnOwner o) {
    if (o == 0) return true;
    std::lock_guard lock(g_stub_mu);
    return !g_retired.count(o);
}
void owner_revoke(KilnOwner o) {
    std::lock_guard lock(g_stub_mu);
    g_retired.insert(o);
}
KilnResult add_owner_retiring(KilnOwner, OwnerRetiringFn, void*, KilnHandle*) { return KILN_OK; }
KilnResult remove_owner_retiring(KilnHandle) { return KILN_ERR_NOT_FOUND; }
}  // namespace reg
namespace tick {
bool typed_install_pre() { return false; }
KilnResult session(KilnSessionInfo* out) {
    *out = {};
    out->size = sizeof *out;
    return KILN_OK;
}
KilnResult subscribe_world(KilnOwner, KilnWorldEventFn, void*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace tick
namespace caps {
void fragment_rows(std::string_view) {}
void fragment_gone(std::string_view) {}
}  // namespace caps
namespace sigdb {
bool any_symbol(std::string_view, uintptr_t*) { return false; }
bool any_constant(std::string_view, int64_t*) { return false; }
std::vector<uintptr_t> scan_code(const Pattern&, size_t) { return {}; }
bool hole_value_at(const Pattern&, uintptr_t, std::string_view, int64_t*) { return false; }
bool load_fragment(std::string_view, const fs::path&, const fs::path&, FragmentSummary*, std::string*, KilnOwner) {
    return false;
}
bool unload_fragment(std::string_view) { return false; }
bool file_bytes(uintptr_t a, uint8_t* out, size_t n) {
    std::memcpy(out, reinterpret_cast<const void*>(a), n);
    return true;
}
std::string code_difference_note(uintptr_t, const uint8_t*, const uint8_t*, size_t, size_t) { return {}; }
std::string symbol_name_at(uintptr_t) { return {}; }
std::vector<LiveDiff> live_differs() { return {}; }
uint64_t sig_revision() { return 1; }
bool sig(std::string_view, SigInfo*) { return false; }
bool sig_status(std::string_view, uintptr_t*, SigStatus*, std::string*) { return false; }
bool sig_at(uintptr_t, SigInfo*) { return false; }
bool fingerprint(uintptr_t, hooks::fp::Fingerprint*) { return false; }
}  // namespace sigdb
namespace svc {
Registrar::Registrar(Service* s) { g_hooks_service = s; }
}  // namespace svc
}  // namespace kiln

// ---------------------------------------------------------------------------------------------------------------------
// Target "game" functions inside our own image (large enough for safetyhook 5-byte/14-byte detours).
#pragma code_seg(".game")
extern "C" __declspec(noinline) int __fastcall game_target_1(int x) {
    volatile int a = x + 1;
    volatile int b = a - 1;
    volatile int c = b * 2;
    return c / 2;
}
extern "C" __declspec(noinline) int __fastcall game_target_2(int x) {
    volatile int a = x + 3;
    volatile int b = a - 3;
    volatile int c = b * 2;
    return c / 2;
}
#pragma code_seg()

namespace {

int g_checks = 0;
int g_failures = 0;
void check(bool cond, const char* what) {
    ++g_checks;
    if (!cond) {
        ++g_failures;
        std::fprintf(stderr, "FAIL: %s\n", what);
    }
}

struct SharedCtrl {
    uintptr_t target_fn1 = 0;
    uintptr_t target_fn2 = 0;
    int32_t decline_prepare = 0;
    int32_t fail_init_rc = 0;
    int32_t fault_init_seh = 0;
    int32_t install_fn2 = 0;
    int32_t register_before_fail = 0;
    int32_t keep_mismatch_ok = 0;
    std::atomic<uint64_t> fn1_calls{0};
    std::atomic<uint64_t> fn2_calls{0};
    std::atomic<uint32_t> ready_count{0};
    std::atomic<uint32_t> resume_count{0};
    std::atomic<uint32_t> prepare_count{0};
    char decline_msg[128];
    char last_resume_reason[256];
};

// Companion Mod B hooked on the SAME game_target_1 (never reloads)
using TargetFn = int(__fastcall*)(int);
void* g_mod_b_orig = nullptr;
std::atomic<uint64_t> g_mod_b_calls{0};

int __fastcall mod_b_hk(int x) {
    g_mod_b_calls.fetch_add(1, std::memory_order_relaxed);
    return reinterpret_cast<TargetFn>(g_mod_b_orig)(x) + 10000;
}

// SEH wrappers (no objects with destructors in __try frames)
bool seh_prepare(KilnNativePrepareFn fn, char* reason, size_t cap, int* out, unsigned long* code) {
    __try {
        *out = fn(reason, cap);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *code = GetExceptionCode();
        return false;
    }
}

bool seh_init(KilnNativeInitFn fn, const KilnNativeContext* ctx, int* out, unsigned long* code) {
    __try {
        *out = fn(ctx);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *code = GetExceptionCode();
        return false;
    }
}

bool seh_ready(KilnNativeReadyFn fn, const KilnNativeContext* ctx, unsigned long* code) {
    __try {
        fn(ctx);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *code = GetExceptionCode();
        return false;
    }
}

bool seh_resume(KilnNativeResumeFn fn, const char* reason, unsigned long* code) {
    __try {
        fn(reason);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *code = GetExceptionCode();
        return false;
    }
}

KilnApi g_api{};
const KilnHooksApi* g_hooks_tbl = nullptr;
fs::path g_mod_dir;
std::string g_mod_dir_utf8;
std::vector<HMODULE> g_loaded_hmods;

const void* KILN_CALL api_service(KilnStr name, uint32_t) {
    if (std::string_view(name.ptr, name.len) == KILN_HOOKS_SERVICE) return g_hooks_tbl;
    return nullptr;
}

uint64_t module_size(HMODULE h) {
    MODULEINFO mi{};
    return (h && GetModuleInformation(GetCurrentProcess(), h, &mi, sizeof mi)) ? mi.SizeOfImage : 0;
}

kiln::native_reload::LoadResult win_load_gen(void*, std::string_view, uint32_t gen) {
    kiln::native_reload::LoadResult r;
    const fs::path src = g_mod_dir / L"mod-a.dll";
    std::error_code ec;
    if (!fs::is_regular_file(src, ec)) {
        r.error = "mod-a.dll is missing";
        return r;
    }
    const fs::path hot = g_mod_dir / L".hot";
    CreateDirectoryW(hot.c_str(), nullptr);
    SetFileAttributesW(hot.c_str(), FILE_ATTRIBUTE_HIDDEN);
    const fs::path dst = hot / kiln::hot_core::shadow_copy_name(L"mod-a.dll", GetCurrentProcessId(), gen);
    const auto copy = [&] { return CopyFileW(src.c_str(), dst.c_str(), TRUE) != FALSE; };
    if (!copy() && !(GetLastError() == ERROR_FILE_EXISTS && DeleteFileW(dst.c_str()) && copy())) {
        r.error = "CopyFileW failed";
        return r;
    }
    HMODULE h = LoadLibraryExW(dst.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!h) {
        r.error = "LoadLibraryExW failed (" + std::to_string(GetLastError()) + ")";
        return r;
    }
    g_loaded_hmods.push_back(h);
    r.modules_loaded = 1;
    r.image_bytes = module_size(h);
    auto init_fn = reinterpret_cast<KilnNativeInitFn>(GetProcAddress(h, "kiln_native_init"));
    if (!init_fn) {
        r.error = "missing kiln_native_init export";
        return r;
    }
    r.ok = true;
    r.module_handle = h;
    r.init_fn = init_fn;
    r.prepare_fn = reinterpret_cast<KilnNativePrepareFn>(GetProcAddress(h, KILN_MOD_PREPARE));
    r.ready_fn = reinterpret_cast<KilnNativeReadyFn>(GetProcAddress(h, KILN_MOD_READY));
    r.resume_fn = reinterpret_cast<KilnNativeResumeFn>(GetProcAddress(h, KILN_MOD_RESUME));
    return r;
}

}  // namespace

int main(int argc, char** argv) {
    if (argc < 3) {
        std::fprintf(stderr, "usage: native-reload-win.exe <work_dir> <mod_dll_path>\n");
        return 2;
    }
    g_work_dir = kiln::to_wide(argv[1]);
    const fs::path src_dll = kiln::to_wide(argv[2]);
    g_mod_dir = g_work_dir / L"mod-a";
    g_mod_dir_utf8 = kiln::to_utf8(g_mod_dir.wstring());
    std::error_code ec;
    fs::create_directories(g_mod_dir, ec);
    const fs::path installed_dll = g_mod_dir / L"mod-a.dll";
    if (!CopyFileW(src_dll.c_str(), installed_dll.c_str(), FALSE)) {
        std::fprintf(stderr, "FAIL: copy test DLL failed (%lu)\n", GetLastError());
        return 1;
    }

    // Initialize kiln::g_image covering our own exe image so hooks::ensure_ready accepts .game targets.
    HMODULE self = GetModuleHandleW(nullptr);
    MODULEINFO mi{};
    GetModuleInformation(GetCurrentProcess(), self, &mi, sizeof mi);
    kiln::g_image.base = reinterpret_cast<uintptr_t>(mi.lpBaseOfDll);
    kiln::g_image.size = mi.SizeOfImage;
    kiln::g_image.text = reinterpret_cast<const uint8_t*>(kiln::g_image.base);
    kiln::g_image.text_size = kiln::g_image.size;
    kiln::g_image.side = KILN_SIDE_SERVER;

    check(kiln::hooks::ensure_ready(), "kiln.hooks v2 registry initialized");
    check(g_hooks_service != nullptr, "kiln.hooks service registered");
    g_hooks_tbl = static_cast<const KilnHooksApi*>(g_hooks_service->table);
    check(g_hooks_tbl != nullptr, "kiln.hooks table available");

    g_api.size = sizeof(KilnApi);
    g_api.abi_version = KILN_ABI_VERSION;
    g_api.service = &api_service;

    // Install companion Mod B on game_target_1 BEFORE Mod A loads.
    const KilnOwner mod_b_owner = kiln::reg::owner_create("native:mod-b");
    KilnHookOrder ord_b{};
    ord_b.size = sizeof ord_b;
    ord_b.priority = 5;
    ord_b.label = KilnStr{"mod-b/fn1", 9};
    KilnHandle h_b = 0;
    check(g_hooks_tbl->raw_detour(mod_b_owner, reinterpret_cast<uintptr_t>(&game_target_1), &ord_b,
                                  reinterpret_cast<void*>(&mod_b_hk), &g_mod_b_orig, &h_b) == KILN_OK,
          "Mod B raw detour installed on game_target_1");
    check(game_target_1(5) == 10005, "Mod B detour alone returns 10005");

    // Set up native_reload::Engine wired to real kiln::hooks and real LoadLibraryExW.
    kiln::native_reload::Env env{};
    env.load_generation = &win_load_gen;
    env.allow_replacement = &kiln::hooks::allow_replacement;
    env.create_owner = [](void*, std::string_view id) -> KilnOwner {
        return kiln::reg::owner_create("native:" + std::string(id));
    };
    env.fill_context = [](void*, std::string_view, const kiln::native_reload::Generation& g, KilnNativeContext* out) {
        out->size = sizeof(KilnNativeContext);
        out->abi_version = KILN_NATIVE_ABI_VERSION;
        out->phase = KILN_NATIVE_PHASE_BOOT;
        out->side = KILN_SIDE_SERVER;
        out->api = &g_api;
        out->owner = g.owner;
        out->module = g.module_handle;
        out->hooks_enabled = 1;
        out->id = KilnStr{"mod-a", 5};
        out->version = KilnStr{"1.0.0", 5};
        out->directory = KilnStr{g_mod_dir_utf8.data(), g_mod_dir_utf8.size()};
    };
    env.call_prepare = [](void*, KilnNativePrepareFn fn, char* reason, size_t cap) -> kiln::native_reload::CallOutcome {
        kiln::native_reload::CallOutcome o;
        o.ok = seh_prepare(fn, reason, cap, &o.rc, &o.fault);
        return o;
    };
    env.call_init = [](void*, KilnNativeInitFn fn, const KilnNativeContext* ctx) -> kiln::native_reload::CallOutcome {
        kiln::native_reload::CallOutcome o;
        o.ok = seh_init(fn, ctx, &o.rc, &o.fault);
        return o;
    };
    env.call_ready = [](void*, KilnNativeReadyFn fn, const KilnNativeContext* ctx, unsigned long* fault) -> bool {
        return seh_ready(fn, ctx, fault);
    };
    env.call_resume = [](void*, KilnNativeResumeFn fn, const char* reason, unsigned long* fault) -> bool {
        return seh_resume(fn, reason, fault);
    };
    env.suspend_owner = [](void*, KilnOwner o) { kiln::hooks::suspend_owner(o); };
    env.resume_owner = [](void*, KilnOwner o) { kiln::hooks::resume_owner(o); };
    env.commit_suspended_owner = [](void*, KilnOwner o) { kiln::hooks::commit_suspended_owner(o); };
    env.retire_owner = [](void*, KilnOwner o) {
        kiln::reg::owner_revoke(o);
        g_hooks_tbl->revoke_owner(o);
    };
    env.now_ms = [](void*) { return kiln::now_ms(); };

    kiln::native_reload::Engine eng(env);

    // Allocate shared control block via keep() (real VirtualAlloc!) before gen 1 starts.
    void* cp = nullptr;
    size_t csz = 0;
    check(kiln::native_reload::Engine::c_keep("wine.reload.ctrl", sizeof(SharedCtrl), &cp, &csz) == KILN_OK && cp,
          "keep() allocated SharedCtrl via VirtualAlloc");
    auto* ctrl = static_cast<SharedCtrl*>(cp);
    ctrl->target_fn1 = reinterpret_cast<uintptr_t>(&game_target_1);
    ctrl->target_fn2 = reinterpret_cast<uintptr_t>(&game_target_2);
    ctrl->install_fn2 = 1;  // gen 1 installs forgotten hook on game_target_2

    // Load generation 1 from shadow copy .hot/mod-a.<pid>.1.dll
    const auto lr1 = win_load_gen(nullptr, "mod-a", 1);
    check(lr1.ok && lr1.module_handle && lr1.image_bytes > 0, "gen 1 shadow DLL loaded with non-zero SizeOfImage");
    const KilnOwner o1 = kiln::reg::owner_create("native:mod-a");
    KilnNativeContext base{};
    base.size = sizeof(base);
    base.abi_version = KILN_NATIVE_ABI_VERSION;
    base.phase = KILN_NATIVE_PHASE_BOOT;
    base.side = KILN_SIDE_SERVER;
    base.api = &g_api;
    base.owner = o1;
    base.module = lr1.module_handle;
    base.hooks_enabled = 1;
    auto* g1 = eng.begin_initial_generation("mod-a", o1, lr1.module_handle, lr1.modules_loaded, lr1.image_bytes, base,
                                            lr1.init_fn, lr1.prepare_fn, lr1.ready_fn, lr1.resume_fn);
    int rc1 = -1;
    unsigned long f1 = 0;
    check(seh_init(lr1.init_fn, &g1->ctx, &rc1, &f1) && rc1 == KILN_NATIVE_INIT_OK, "gen 1 kiln_native_init ok");
    eng.commit_initial_generation(g1);

    check(ctrl->keep_mismatch_ok == 1, "DLL observed KILN_NATIVE_ERR_SIZE_MISMATCH + winning size");
    check(ctrl->ready_count.load() == 1, "gen 1 kiln_mod_ready called");
    check(game_target_1(5) == 10006, "gen 1 + Mod B both active on game_target_1 (5 + 10000 + 1)");
    check(game_target_2(5) == 505, "gen 1 hook active on game_target_2 (5 + 500)");

    // 1. Missing DLL on reload -> refused before prepare, gen 1 stays active
    const fs::path backup_dll = g_mod_dir / L"mod-a.dll.bak";
    check(MoveFileW(installed_dll.c_str(), backup_dll.c_str()) != FALSE, "temporarily moved mod-a.dll away");
    std::string ans;
    check(eng.reload("mod-a", &ans) == KILN_NATIVE_RELOAD_LOAD_FAILED, "missing DLL refused with LOAD_FAILED");
    check(ctrl->prepare_count.load() == 0, "prepare not called when DLL missing");
    check(game_target_1(5) == 10006, "gen 1 still active after missing DLL");
    check(MoveFileW(backup_dll.c_str(), installed_dll.c_str()) != FALSE, "restored mod-a.dll");

    // 2. kiln_mod_prepare decline -> gen 1 untouched
    ctrl->decline_prepare = 1;
    std::snprintf(ctrl->decline_msg, sizeof(ctrl->decline_msg), "wine-test: holding world lock");
    check(eng.reload("mod-a", &ans) == KILN_NATIVE_RELOAD_DECLINED && ans.find("holding world lock") != std::string::npos,
          "prepare decline returns DECLINED with custom reason");
    check(ctrl->resume_count.load() == 0, "resume not called on decline");
    check(game_target_1(5) == 10006, "gen 1 still active after decline");
    ctrl->decline_prepare = 0;

    // 3. New generation init returns FAILED after installing a partial hook -> rollback + resume (NO deadlock!)
    ctrl->fail_init_rc = KILN_NATIVE_INIT_FAILED;
    ctrl->register_before_fail = 1;
    check(eng.reload("mod-a", &ans) == KILN_NATIVE_RELOAD_INIT_FAILED, "failed init returns INIT_FAILED");
    check(ctrl->resume_count.load() == 1 && std::strstr(ctrl->last_resume_reason, "returned 1") != nullptr,
          "gen 1 kiln_mod_resume called after init return 1");
    check(game_target_1(5) == 10006 && game_target_2(5) == 505, "gen 1 hooks on fn1 and fn2 restored after init failure");
    ctrl->fail_init_rc = 0;

    // 4. New generation init faults with real Windows SEH access violation -> rollback + resume!
    ctrl->fault_init_seh = 1;
    check(eng.reload("mod-a", &ans) == KILN_NATIVE_RELOAD_INIT_FAILED, "SEH-faulting init returns INIT_FAILED");
    check(ctrl->resume_count.load() == 2 && std::strstr(ctrl->last_resume_reason, "0xc0000005") != nullptr,
          "gen 1 kiln_mod_resume called with 0xc0000005 after SEH fault");
    check(game_target_1(5) == 10006 && game_target_2(5) == 505, "gen 1 hooks restored after SEH fault");
    ctrl->fault_init_seh = 0;
    ctrl->register_before_fail = 0;

    // 5. Clean reload WITHOUT fn2 hook -> gen 1's forgotten hook on game_target_2 is completely gone!
    ctrl->install_fn2 = 0;
    check(eng.reload("mod-a", &ans) == KILN_NATIVE_RELOAD_OK, "clean Wine shadow-DLL reload succeeds");
    kiln::native_reload::ModStatus st;
    check(eng.find_status("mod-a", &st) && st.generation > 1 && st.reload_count == 1, "active generation advanced");
    check(game_target_1(5) == 10005 + static_cast<int>(st.generation), "new generation detour active on game_target_1");
    check(game_target_2(5) == 5, "forgotten hook on game_target_2 is completely gone after reload");

    // 6. Multithreaded stress under Wine: 3 threads hammering game_target_1 while Mod A reloads 100 times beside Mod B!
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> total_calls{0};
    std::atomic<uint64_t> mod_b_misses{0};
    std::vector<std::thread> workers;
    for (int i = 0; i < 3; ++i) {
        workers.emplace_back([&] {
            while (!stop.load(std::memory_order_acquire)) {
                const int r = game_target_1(0);
                if (r < 10000) mod_b_misses.fetch_add(1, std::memory_order_relaxed);
                total_calls.fetch_add(1, std::memory_order_relaxed);
            }
        });
    }

    int ok_count = 0;
    for (int i = 0; i < 100; ++i) {
        if (eng.reload("mod-a", &ans) == KILN_NATIVE_RELOAD_OK) ++ok_count;
        else std::fprintf(stderr, "FAIL: swap %d under load: %s\n", i + 1, ans.c_str());
    }

    stop.store(true, std::memory_order_release);
    for (auto& th : workers) th.join();

    check(ok_count == 100, "100 real shadow-DLL reloads under multithreaded load succeeded under Wine");
    check(mod_b_misses.load() == 0, "Mod B ran on every single call during Mod A's 100 real DLL reloads");
    check(total_calls.load() > 100, "worker threads executed calls through live safetyhook detours");

    // Verify old DLL copies are STILL mapped in process address space (FreeLibrary was NEVER called!)
    bool all_still_mapped = !g_loaded_hmods.empty();
    for (HMODULE h : g_loaded_hmods) {
        HMODULE probe = nullptr;
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                reinterpret_cast<LPCWSTR>(h), &probe) ||
            probe != h) {
            all_still_mapped = false;
        }
    }
    check(all_still_mapped, "every old generation shadow DLL stays mapped (FreeLibrary never called)");
    check(eng.find_status("mod-a", &st) && st.retained_modules == g_loaded_hmods.size() &&
              st.retained_image_bytes >= uint64_t{st.retained_modules} * 4096,
          "retained_modules and retained_image_bytes match loaded shadow DLLs");

    std::printf("native_reload_win: %d/%d checks passed (%zu retained DLLs, %llu retained image bytes, %llu worker calls)\n",
                g_checks - g_failures, g_checks, g_loaded_hmods.size(),
                static_cast<unsigned long long>(st.retained_image_bytes),
                static_cast<unsigned long long>(total_calls.load()));
    return g_failures ? 1 : 0;
}
