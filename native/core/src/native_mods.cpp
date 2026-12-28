// SPDX-License-Identifier: MIT
// Native mod loader (native_mods.h).
#include "native_mods.h"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <deque>
#include <functional>
#include <map>
#include <mutex>
#include <optional>
#include <regex>
#include <set>
#include <utility>

#include "../../proxy/image_match.h"
#include "api.h"
#include "chain_copy.h"
#include "chain_status.h"
#include "config.h"
#include "compat.h"
#include "core_version.h"
#include "../../plugins/compat/first_pass.h"
#include "../../plugins/shroudtopia/src/own_loader.h"
#include "crash.h"
#include "image.h"
#include "kiln_native.h"
#include "log.h"
#include "native_gate.h"
#include "native_hosts.h"
#include "native_mods_semver.h"
#include "native_reload.h"
#include "native_unsupported.h"
#include "nlohmann/json.hpp"
#include "profile.h"
#include "progress_state.h"
#include "registry.h"
#include "start_guard.h"
#include "state_report.h"
#include "services/game_functions_host.h"
#include "services/gate_host.h"
#include "services/hooks_internal.h"
#include "services/kiln_hooks.h"
#include "services/kiln_net.h"
#include "services/kiln_players.h"
#include "services/kiln_saves.h"
#include "services/kiln_ui_activity.h"
#include "tick.h"

#include <psapi.h>  // after windows.h (common.h)

namespace kiln::native_mods {
namespace {

using nlohmann::json;
namespace fs = std::filesystem;

enum class St { Pending, Loaded, Failed, Disabled, Skipped, Policy, Unsupported };

const char* st_name(St s) {
    switch (s) {
        case St::Loaded: return "loaded";
        case St::Failed: return "failed";
        case St::Disabled: return "disabled";
        case St::Skipped: return "skipped";
        case St::Policy: return "policy";
        case St::Unsupported: return "unsupported";
        default: return "pending";
    }
}

const char* const kPhases[] = {"dllmain", "early", "boot", "world"};

struct Dll {
    std::string file;  // as in native.json (relative, '/')
    std::string status = "pending";
    int32_t error = 0;
    double ms = -1;
    HMODULE module = nullptr;
    std::wstring late_canon;  // phase dllmain, deferred to the late phase: the DLL's lower-case final path
};

struct Mod {
    std::string key;  // id, or folder:<name> when native.json is unusable
    std::string id, name, version, folder, folder_name, source;
    semver::Version parsed;
    uint32_t phase = KILN_NATIVE_PHASE_EARLY;
    std::string side = "client";
    std::string init;
    std::vector<std::string> after, before, needs;
    std::vector<std::pair<std::string, semver::Range>> incompatible;
    std::vector<std::string> hosts;           // native.json "hosts": engine names declared by this mod
    std::vector<std::string> hosted_engines;  // engines this mod was selected to host this start (subset of hosts)
    bool host_failure_told = false;           // its failure as a host is in the log and, where it applies, the state
    std::vector<Dll> dlls;
    int gate = -1;  // native.json "gate" (native_gate.h): -1 none (generation 0 as before), 0 or 1 as written
    bool reload = false;  // native.json "reload": opt-in hot reload (requires init; not dllmain)
    St state = St::Pending;
    std::optional<compat::Rule> wait_rule;
    bool phase_reached = false;
    bool loading = false;
    std::string reason;
    std::vector<std::string> notes;
    int load_index = -1;
    bool crash_skipped = false;  // the crash guard: its last start never returned (start_guard.h)
    // phase dllmain, chain.ini [profile]: the proxy loaded at least one of its DLLs before kiln-core started
    bool proxy_loaded = false;
    // phase dllmain with a DLL chain.ini [late] deferred: why that DLL must not be loaded (the mod was not loadable when
    // the proxy's results were matched), else empty
    std::string late_block;
    // off (disabled), but one of its DLLs also loads as a proxy (kiln/chain.ini [chain], dinput8-chain.ini): that path
    std::string chain_proxy;
    // init call
    bool init_called = false, init_faulted = false;
    int init_result = 0;
    unsigned long init_fault = 0;
    double init_ms = 0;
    // KilnNativeContext and its strings (stable: g_mods is a deque)
    KilnOwner owner = 0;
    std::string cfg_dir, data_dir;
    KilnNativeContext ctx{};
};

std::deque<Mod> g_mods;
std::vector<Mod*> g_order[4];  // per phase, load order
std::map<std::string, Mod*> g_engine_hosts;  // engine name -> winning qualifying Mod* (decided in discover())
std::recursive_mutex g_mutex;  // state writes (the world phase runs on a world thread)
bool g_verified = false;
bool g_hooks = false;
int g_next_index = 0;
const char* g_last_phase = nullptr;
std::atomic<bool> g_world_ran{false};
bool g_runtime_reports = false;  // under g_mutex, once a reload or world phase can write from a game thread
std::set<std::wstring> g_loaded_paths;  // canonical, lower-case: DLLs loaded by native mods

// chain.ini [late]: the proxy's KILN_CHAIN_LATE entries, in chain order (collected by discover()).
struct LateDll {
    LateRow row;
    std::wstring canon;  // lower-case final path (matches Dll::late_canon)
    HMODULE module = nullptr;
    const Mod* owner = nullptr;  // the dllmain native mod whose DLL this is (set by resolve()), else null
    bool crash_skipped = false;  // its mod's last start never returned (start_guard.h)
};
std::vector<LateDll> g_late;
bool g_late_collected = false;
bool g_late_ran = false;
void (*g_after_late)(void*) = nullptr;  // after_late()
void* g_after_late_user = nullptr;
first_pass::Channel g_first_pass;
bool g_defer_ready = false, g_defer_worker = false;

void fail(Mod& m, St st, std::string reason) {
    m.state = st;
    m.reason = std::move(reason);
}

std::string side_name() { return image().side == KILN_SIDE_CLIENT ? "client" : "server"; }

std::wstring lower(std::wstring s) {
    CharLowerBuffW(s.data(), static_cast<DWORD>(s.size()));
    return s;
}

// Final path of a file (symlinks, case, drive mappings resolved), lower-case; the input when it cannot be opened.
std::wstring final_path(const fs::path& p) {
    HANDLE h = CreateFileW(p.c_str(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                           FILE_FLAG_BACKUP_SEMANTICS, nullptr);
    if (h == INVALID_HANDLE_VALUE) return lower(p.wstring());
    std::wstring buf(4096, L'\0');
    const DWORD n = GetFinalPathNameByHandleW(h, buf.data(), static_cast<DWORD>(buf.size()),
                                              FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
    CloseHandle(h);
    if (n == 0 || n >= buf.size()) return lower(p.wstring());
    buf.resize(n);
    if (buf.rfind(L"\\\\?\\UNC\\", 0) == 0) buf = L"\\\\" + buf.substr(8);
    else if (buf.rfind(L"\\\\?\\", 0) == 0) buf = buf.substr(4);
    return lower(buf);
}

// chain.ini [late]: the proxy's check after its loads (proxy/image_match.h), with the proxy's wording. The warning when
// module `h` is not the file at `path` (Wine's builtin of the same name mapped in its place, which still reports the
// asked path), else empty: only a proven mismatch counts, a file or module header that cannot be read is none.
// `shown`: the path as the proxy listed it; `canon`: its final_path().
std::string swap_warning(const fs::path& path, const std::string& shown, const std::wstring& canon, HMODULE h) {
    namespace im = kiln::image_match;
    const im::Id loaded = im::module_headers(h);
    if (!loaded.ok) return {};
    HANDLE f = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                           FILE_ATTRIBUTE_NORMAL, nullptr);
    if (f == INVALID_HANDLE_VALUE) return {};
    unsigned char head[4096];
    DWORD got = 0;
    const BOOL ok = ReadFile(f, head, sizeof head, &got, nullptr);
    CloseHandle(f);
    if (!ok || !im::mismatch(loaded, im::read(head, got))) return {};
    std::wstring reported(4096, L'\0');
    const DWORD n = GetModuleFileNameW(h, reported.data(), static_cast<DWORD>(reported.size()));
    reported.resize(n < reported.size() ? n : 0);
    const bool another = !reported.empty() && final_path(fs::path(reported)) != canon;
    const std::string rep = to_utf8(reported);
    std::string out(2 * shown.size() + rep.size() + 256, '\0');
    if (!im::warning(out.data(), out.size(), "late: ", shown.c_str(), im::instead(another, loaded), rep.c_str())) return {};
    out.resize(std::char_traits<char>::length(out.c_str()));
    return out;
}

// ---- SEH guards: no objects with destructors in these frames ----

HMODULE guarded_load(const wchar_t* path, DWORD* error) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        HMODULE h = LoadLibraryExW(path, nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
        *error = h ? 0 : GetLastError();
        return h;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "native mod DLL load", nullptr);
        *error = code;
        return nullptr;
    }
}

bool guarded_init(KilnNativeInitFn fn, const KilnNativeContext* ctx, int* result, unsigned long* code) {
    crash::Capture cap{};
    __try {
        *result = fn(ctx);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, code)) {
        crash::report(cap, "native mod init", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool guarded_prepare(KilnNativePrepareFn fn, char* reason, size_t cap_bytes, int* result, unsigned long* code) {
    crash::Capture cap{};
    __try {
        *result = fn(reason, cap_bytes);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, code)) {
        crash::report(cap, "native mod prepare", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool guarded_ready(KilnNativeReadyFn fn, const KilnNativeContext* ctx, unsigned long* code) {
    crash::Capture cap{};
    __try {
        fn(ctx);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, code)) {
        crash::report(cap, "native mod ready", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool guarded_resume(KilnNativeResumeFn fn, const char* reason, unsigned long* code) {
    crash::Capture cap{};
    __try {
        fn(reason);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, code)) {
        crash::report(cap, "native mod resume", reinterpret_cast<const void*>(fn));
        return false;
    }
}

HMODULE guarded_load_flags(const wchar_t* path, DWORD flags, DWORD* error) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        HMODULE h = LoadLibraryExW(path, nullptr, flags);
        *error = h ? 0 : GetLastError();
        return h;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "native mod DLL load", nullptr);
        *error = code;
        return nullptr;
    }
}

// Loads a shadow-copied DLL while keeping the mod's original folder searchable for sibling dependency DLLs.
HMODULE guarded_load_with_dir(const wchar_t* path, const wchar_t* mod_dir, DWORD* error) {
    if (mod_dir && *mod_dir) {
        if (DLL_DIRECTORY_COOKIE cookie = AddDllDirectory(mod_dir)) {
            DWORD err1 = 0;
            HMODULE h = guarded_load_flags(
                path,
                LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_USER_DIRS | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS,
                &err1);
            RemoveDllDirectory(cookie);
            *error = err1;
            return h;  // DllMain may already have run. Never retry a fault or refusal.
        }
    }
    return guarded_load(path, error);
}

uint64_t module_image_bytes(HMODULE h) {
    if (!h) return 0;
    MODULEINFO mi{};
    return GetModuleInformation(GetCurrentProcess(), h, &mi, sizeof mi) ? static_cast<uint64_t>(mi.SizeOfImage) : 0;
}

// Copies `<folder>/<rel_file>` into `<folder>/.hot/<stem>.<pid>.<gen>.dll` without following reparse points.
bool shadow_copy_dll(const fs::path& folder, const std::string& rel_file, uint32_t gen_number, fs::path* out_path,
                     std::string* err) {
    std::string f = rel_file;
    std::replace(f.begin(), f.end(), '/', '\\');
    const fs::path src = folder / to_wide(f);
    std::error_code ec;
    if (!fs::is_regular_file(src, ec)) {
        if (err) *err = rel_file + " is missing";
        return false;
    }
    // Recheck each generation. Two different subfolders can contain a DLL of the same name.
    fs::path part = folder;
    for (const auto& element : fs::path(to_wide(f))) {
        part /= element;
        const DWORD flags = GetFileAttributesW(part.c_str());
        if (flags == INVALID_FILE_ATTRIBUTES || (flags & FILE_ATTRIBUTE_REPARSE_POINT)) {
            if (err) *err = "cannot copy a missing or linked DLL: " + rel_file;
            return false;
        }
    }
    const fs::path hot_dir = src.parent_path() / L".hot";
    CreateDirectoryW(hot_dir.c_str(), nullptr);
    const DWORD attrs = GetFileAttributesW(hot_dir.c_str());
    if (attrs == INVALID_FILE_ATTRIBUTES || !(attrs & FILE_ATTRIBUTE_DIRECTORY) ||
        (attrs & FILE_ATTRIBUTE_REPARSE_POINT)) {
        if (err) *err = "cannot prepare .hot shadow directory for " + rel_file;
        return false;
    }
    SetFileAttributesW(hot_dir.c_str(), FILE_ATTRIBUTE_HIDDEN);
    const std::wstring name = hot_core::shadow_copy_name(src.filename().wstring(), GetCurrentProcessId(), gen_number);
    const fs::path dst = hot_dir / name;
    const auto copy = [&] { return CopyFileW(src.c_str(), dst.c_str(), TRUE) != FALSE; };
    if (!copy() && !(GetLastError() == ERROR_FILE_EXISTS && DeleteFileW(dst.c_str()) && copy())) {
        if (err)
            *err = "could not copy " + rel_file + " to .hot (error " + std::to_string(GetLastError()) + ")";
        return false;
    }
    *out_path = dst;
    return true;
}

const char* reload_result_name(int32_t rc) {
    switch (rc) {
        case KILN_NATIVE_RELOAD_NONE: return "none";
        case KILN_NATIVE_RELOAD_OK: return "ok";
        case KILN_NATIVE_RELOAD_DECLINED: return "declined";
        case KILN_NATIVE_RELOAD_BUSY: return "busy";
        case KILN_NATIVE_RELOAD_WORLD_LOADING: return "world-loading";
        case KILN_NATIVE_RELOAD_PLAYER_JOINING: return "player-joining";
        case KILN_NATIVE_RELOAD_LOAD_FAILED: return "load-failed";
        case KILN_NATIVE_RELOAD_INIT_FAILED: return "init-failed";
        case KILN_NATIVE_RELOAD_NOT_RELOADABLE: return "not-reloadable";
        case KILN_NATIVE_RELOAD_NOT_FOUND: return "not-found";
        default: return "unknown";
    }
}

void write_state();  // forward decl for reload engine callbacks
Mod* any_by_id(const std::string& id);
void declare_gate(const Mod& m);

// ---- Deferred owner retirement (matches kiln-greeneye/src/bridge.h thread rules) ----
std::mutex g_retire_mu;
std::vector<KilnOwner> g_deferred_retires;

void revoke_one_owner_now(KilnOwner owner) {
    if (!owner) return;
    if (const KilnApi* a = api()) {
        a->owner_revoke(owner);  // close admission before the last hook sweep
        if (const auto* hk = static_cast<const KilnHooksApi*>(
                a->service(KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, 1));
            hk && hk->revoke_owner) {
            hk->revoke_owner(owner);
        }
    } else {
        reg::owner_revoke(owner);
    }
}

void KILN_CALL run_deferred_retire_task(void*) {
    std::vector<KilnOwner> due;
    {
        std::lock_guard lock(g_retire_mu);
        due.swap(g_deferred_retires);
    }
    for (KilnOwner o : due) revoke_one_owner_now(o);
}

void drain_deferred_retires_idle() {
    bool any = false;
    {
        std::lock_guard lock(g_retire_mu);
        any = !g_deferred_retires.empty();
    }
    if (!any) return;
    if (!tick::installed()) {
        run_deferred_retire_task(nullptr);
        return;
    }
    // Try idle safe point if no world runs; if a world is live, the posted Pre task will drain it.
    (void)tick::run_idle(0, &run_deferred_retire_task, nullptr);
}

void retire_owner_safe(KilnOwner owner) {
    if (!owner) return;
    // Includes partial starts. Their init may already have published handlers or queued work.
    reg::commit_suspended_owner(owner);
    tick::commit_suspended_owner(owner);
    if (!tick::installed() || tick::typed_install_pre()) {
        revoke_one_owner_now(owner);
        return;
    }
    KilnSessionInfo s{};
    s.size = sizeof s;
    const bool have_session = tick::session(&s) == KILN_OK;
    const bool server_live = have_session && s.worlds[KILN_WORLD_SERVER] != 0;
    const bool client_live = have_session && s.worlds[KILN_WORLD_CLIENT] != 0;
    if (tick::on_tick_thread() || (!server_live && (tick::on_world_thread(KILN_WORLD_CLIENT) || !client_live))) {
        revoke_one_owner_now(owner);
        return;
    }
    {
        std::lock_guard lock(g_retire_mu);
        g_deferred_retires.push_back(owner);
    }
    if (server_live) {
        (void)tick::post_world(0, KILN_WORLD_SERVER, &run_deferred_retire_task, nullptr);
    } else if (client_live) {
        (void)tick::post_world(0, KILN_WORLD_CLIENT, &run_deferred_retire_task, nullptr);
    } else {
        (void)tick::run_idle(0, &run_deferred_retire_task, nullptr);
    }
}

// ---- Runtime guards (queried only when a reload is actually requested; zero cost during normal play) ----
bool check_world_loading(void*, std::string* why) {
    const KilnApi* a = api();
    if (!a || !a->service) return false;
    if (const auto* saves = static_cast<const KilnSavesApi*>(
            a->service(KilnStr{KILN_SAVES_SERVICE, sizeof(KILN_SAVES_SERVICE) - 1}, 1));
        saves && saves->status) {
        KilnSavesStatus st{};
        st.size = sizeof st;
        if (saves->status(&st) == KILN_OK && st.state == KILN_SAVES_STATE_LOADING) {
            if (why) *why = "world save is loading (kiln.saves)";
            return true;
        }
    }
    if (image().side == KILN_SIDE_CLIENT) {
        if (const auto* act = static_cast<const KilnUiActivityApi*>(
                a->service(KilnStr{KILN_UI_ACTIVITY_SERVICE, sizeof(KILN_UI_ACTIVITY_SERVICE) - 1}, 1));
            act && act->read) {
            KilnUiActivity st{};
            st.size = sizeof st;
            if (act->read(&st) == KILN_OK &&
                (st.kind == KILN_UI_ACTIVITY_LOADING || st.area_loaded == KILN_UI_AREA_NOT_LOADED)) {
                if (why) *why = "client is loading or world area is not yet loaded (kiln.ui.activity)";
                return true;
            }
        }
    }
    return false;
}

bool check_player_joining(void*, std::string* why) {
    const KilnApi* a = api();
    if (!a || !a->service) return false;
    if (const auto* players = static_cast<const KilnPlayersApi*>(
            a->service(KilnStr{KILN_PLAYERS_SERVICE, sizeof(KILN_PLAYERS_SERVICE) - 1}, 1));
        players && players->list) {
        KilnPlayer buf[KILN_PLAYERS_MAX_SLOTS]{};
        uint32_t count = 0;
        const KilnResult rc = players->list(KILN_PLAYERS_LIST_ALL, buf, KILN_PLAYERS_MAX_SLOTS, &count);
        if (rc == KILN_OK || rc == KILN_ERR_BUFFER_TOO_SMALL) {
            const uint32_t n = std::min<uint32_t>(count, KILN_PLAYERS_MAX_SLOTS);
            for (uint32_t i = 0; i < n; ++i) {
                const KilnPlayer& p = buf[i];
                if (p.state == KILN_PLAYER_JOINING) {
                    if (why) *why = p.name_len ? ("player '" + std::string(p.name, p.name_len) + "' is joining")
                                               : std::string("a player is joining (kiln.players)");
                    return true;
                }
                if ((p.flags & KILN_PLAYER_HAS_GAMEPLAY) && !(p.flags & KILN_PLAYER_IN_GAMEPLAY)) {
                    if (why) *why = p.name_len
                                        ? ("player '" + std::string(p.name, p.name_len) + "' is still entering gameplay")
                                        : std::string("a player is still entering gameplay (kiln.players)");
                    return true;
                }
            }
        }
    }
    if (const auto* net = static_cast<const KilnNetApi*>(
            a->service(KilnStr{KILN_NET_SERVICE, sizeof(KILN_NET_SERVICE) - 1}, 1));
        net && net->peers) {
        KilnNetPeerInfo pbuf[64]{};
        uint32_t pcount = 0;
        const KilnResult rc = net->peers(pbuf, 64, &pcount);
        if (rc == KILN_OK || rc == KILN_ERR_BUFFER_TOO_SMALL) {
            const uint32_t n = std::min<uint32_t>(pcount, 64u);
            for (uint32_t i = 0; i < n; ++i) {
                const KilnNetPeerInfo& peer = pbuf[i];
                if ((peer.flags & KILN_NET_PEER_HELD) != 0 || peer.record_state == 1 || peer.record_state == 2) {
                    if (why) *why = "a peer is in login handshake (kiln.net)";
                    return true;
                }
            }
        }
    }
    return false;
}

native_reload::LoadResult env_load_generation(void*, std::string_view mod_id, uint32_t gen_number) {
    native_reload::LoadResult out;
    fs::path folder;
    std::vector<std::string> dll_files;
    std::string init_name;
    {
        std::lock_guard lock(g_mutex);
        Mod* m = any_by_id(std::string(mod_id));
        if (!m) {
            out.error = "native mod not found";
            return out;
        }
        folder = to_wide(m->folder);
        init_name = m->init;
        for (const Dll& d : m->dlls) dll_files.push_back(d.file);
    }
    if (dll_files.empty()) {
        out.error = "no DLLs listed in native.json";
        return out;
    }
    HMODULE main_mod = nullptr;
    for (size_t i = 0; i < dll_files.size(); ++i) {
        fs::path shadow_path;
        std::string copy_err;
        if (!shadow_copy_dll(folder, dll_files[i], gen_number, &shadow_path, &copy_err)) {
            out.error = copy_err;
            return out;
        }
        DWORD err = 0;
        HMODULE h = guarded_load_with_dir(shadow_path.c_str(), shadow_path.parent_path().parent_path().c_str(), &err);
        if (!h) {
            out.error = dll_files[i] + " failed to load (error " + std::to_string(err) +
                        (err == ERROR_DLL_INIT_FAILED ? ": its DllMain failed" : "") + ")";
            return out;
        }
        ++out.modules_loaded;
        out.image_bytes += module_image_bytes(h);
        if (i == 0) main_mod = h;
    }
    auto init_fn = reinterpret_cast<KilnNativeInitFn>(GetProcAddress(main_mod, init_name.c_str()));
    if (!init_fn) {
        out.error = dll_files[0] + " has no export " + init_name + " (native.json \"init\")";
        return out;
    }
    out.ok = true;
    out.module_handle = main_mod;
    out.init_fn = init_fn;
    out.prepare_fn = reinterpret_cast<KilnNativePrepareFn>(GetProcAddress(main_mod, KILN_MOD_PREPARE));
    out.ready_fn = reinterpret_cast<KilnNativeReadyFn>(GetProcAddress(main_mod, KILN_MOD_READY));
    out.resume_fn = reinterpret_cast<KilnNativeResumeFn>(GetProcAddress(main_mod, KILN_MOD_RESUME));
    return out;
}

KilnOwner env_create_owner(void*, std::string_view mod_id) {
    KilnOwner o = reg::owner_create("native:" + std::string(mod_id));
    int gate_gen = -1;
    {
        std::lock_guard lock(g_mutex);
        if (const Mod* m = any_by_id(std::string(mod_id))) gate_gen = m->gate;
    }
    if (gate_gen >= 0 && o) {
        if (const KilnGateApi* g = gate::table(); g && g->declare_generation)
            (void)g->declare_generation(o, static_cast<uint32_t>(gate_gen));
    }
    return o;
}

void env_fill_context(void*, std::string_view mod_id, const native_reload::Generation& gen, KilnNativeContext* out) {
    std::lock_guard lock(g_mutex);
    const Mod* m = any_by_id(std::string(mod_id));
    if (!m || !out) return;
    out->size = sizeof(KilnNativeContext);
    out->abi_version = KILN_NATIVE_ABI_VERSION;
    out->phase = m->phase;
    out->side = image().side;
    out->api = api();
    out->owner = gen.owner;
    out->module = gen.module_handle;
    out->id = kstr(m->id);
    out->version = kstr(m->version);
    out->directory = kstr(m->folder);
    out->config_dir = kstr(m->cfg_dir);
    out->data_dir = kstr(m->data_dir);
    out->hooks_enabled = hooks_enabled() ? 1u : 0u;
    out->play_once = boot_info().play_once;
}

native_reload::CallOutcome env_call_prepare(void*, KilnNativePrepareFn fn, char* reason, size_t cap) {
    native_reload::CallOutcome o;
    o.ok = guarded_prepare(fn, reason, cap, &o.rc, &o.fault);
    return o;
}

native_reload::CallOutcome env_call_init(void*, KilnNativeInitFn fn, const KilnNativeContext* mod_ctx) {
    native_reload::CallOutcome o;
    o.ok = guarded_init(fn, mod_ctx, &o.rc, &o.fault);
    return o;
}

bool env_call_ready(void*, KilnNativeReadyFn fn, const KilnNativeContext* mod_ctx, unsigned long* fault) {
    return guarded_ready(fn, mod_ctx, fault);
}

bool env_call_resume(void*, KilnNativeResumeFn fn, const char* reason, unsigned long* fault) {
    return guarded_resume(fn, reason, fault);
}

void env_suspend_owner(void*, KilnOwner owner) {
    hooks::suspend_owner(owner);
    reg::suspend_owner(owner);
    tick::suspend_owner(owner);
    gate::game_functions::suspend_owner(owner);
}

void env_resume_owner(void*, KilnOwner owner) {
    hooks::resume_owner(owner);
    reg::resume_owner(owner);
    tick::resume_owner(owner);
    gate::game_functions::resume_owner(owner);
}

void env_commit_suspended_owner(void*, KilnOwner owner) {
    hooks::commit_suspended_owner(owner);
}

void env_retire_owner(void*, KilnOwner owner) { retire_owner_safe(owner); }

uint32_t KILN_CALL nr_poll_triggers();
void env_drain_deferred_retires(void*) {
    drain_deferred_retires_idle();
    if (!tick::typed_install_pre()) return;
    // A mod can offer a safe point even without Kiln.Host. Only look when asked, at most once a second.
    static std::atomic<ULONGLONG> due{0};
    const auto now = GetTickCount64();
    auto next = due.load();
    if (now >= next && due.compare_exchange_strong(next, now + 1000)) nr_poll_triggers();
}

void env_log(void*, int level, std::string_view message) {
    ::kiln::log::write(level, "kiln", message);
}

double env_now_ms(void*) { return now_ms(); }

native_reload::Engine& reload_engine();

void env_on_state_changed(void*, std::string_view mod_id) {
    {
        std::lock_guard lock(g_mutex);
        g_runtime_reports = true;
    }
    native_reload::ModStatus st;
    if (reload_engine().find_status(mod_id, &st)) {
        std::lock_guard lock(g_mutex);
        if (Mod* m = any_by_id(std::string(mod_id)); m && st.active_owner) m->owner = st.active_owner;
    }
    write_state();
}

native_reload::Engine& reload_engine() {
    static native_reload::Engine& eng = []() -> native_reload::Engine& {
        native_reload::Env env{};
        env.services = &native_service_reload();
        env.is_world_loading = &check_world_loading;
        env.is_player_joining = &check_player_joining;
        env.load_generation = &env_load_generation;
        env.create_owner = &env_create_owner;
        env.allow_replacement = &hooks::allow_replacement;
        env.fill_context = &env_fill_context;
        env.call_prepare = &env_call_prepare;
        env.call_init = &env_call_init;
        env.call_ready = &env_call_ready;
        env.call_resume = &env_call_resume;
        env.suspend_owner = &env_suspend_owner;
        env.resume_owner = &env_resume_owner;
        env.commit_suspended_owner = &env_commit_suspended_owner;
        env.retire_owner = &env_retire_owner;
        env.drain_deferred_retires = &env_drain_deferred_retires;
        env.on_state_changed = &env_on_state_changed;
        env.log = &env_log;
        env.now_ms = &env_now_ms;
        return *new native_reload::Engine(env);  // process lifetime
    }();
    return eng;
}

// Helpers used by load_mod (kept tiny so test-native-defer-locks.py can stub them cleanly).
const KilnNativeContext* native_prepare_init_context(Mod& m, HMODULE h, uint32_t mods_loaded, uint64_t image_bytes,
                                                     void** out_gen) {
    *out_gen = nullptr;
    if (!m.reload) {
        native_reload::Engine::stamp_non_reloadable_tail(m.ctx);
        return &m.ctx;
    }
    auto init_fn = reinterpret_cast<KilnNativeInitFn>(GetProcAddress(h, m.init.c_str()));
    auto prepare_fn = reinterpret_cast<KilnNativePrepareFn>(GetProcAddress(h, KILN_MOD_PREPARE));
    auto ready_fn = reinterpret_cast<KilnNativeReadyFn>(GetProcAddress(h, KILN_MOD_READY));
    auto resume_fn = reinterpret_cast<KilnNativeResumeFn>(GetProcAddress(h, KILN_MOD_RESUME));
    native_reload::Generation* gen = reload_engine().begin_initial_generation(
        m.id, m.owner, h, mods_loaded, image_bytes, m.ctx, init_fn, prepare_fn, ready_fn, resume_fn);
    if (!gen) {
        native_reload::Engine::stamp_non_reloadable_tail(m.ctx);
        return &m.ctx;
    }
    m.ctx = gen->ctx;
    *out_gen = gen;
    return &gen->ctx;
}

void native_commit_initial_gen(void* gen_ptr) {
    if (gen_ptr) reload_engine().commit_initial_generation(static_cast<native_reload::Generation*>(gen_ptr));
}

void native_abort_initial_gen(void* gen_ptr) {
    if (gen_ptr) reload_engine().abort_initial_generation(static_cast<native_reload::Generation*>(gen_ptr));
}

void native_note_loaded(const Mod& m, uint32_t mods_loaded, uint64_t image_bytes) {
    if (m.reload) return;
    reload_engine().note_non_reloadable_loaded(m.id, m.owner, mods_loaded, image_bytes);
}

void native_note_retained(const Mod& m, uint32_t mods_loaded, uint64_t image_bytes) {
    if (m.reload) return;
    reload_engine().note_retained_modules(m.id, mods_loaded, image_bytes);
}

void native_note_extra_dll(const Mod& m, uint64_t image_bytes) {
    if (!m.reload) return;
    reload_engine().note_retained_modules(m.id, 1, image_bytes);
}

// ---- native.json ----

struct Bad {
    std::string what;
};

std::vector<std::string> id_list(const json& o, const char* key) {
    std::vector<std::string> out;
    if (!o.contains(key) || o[key].is_null()) return out;
    if (!o[key].is_array()) throw Bad{std::string("\"") + key + "\" must be a list of mod ids"};
    static const std::regex kModId("^[a-z0-9][a-z0-9._-]{0,63}$");
    for (const auto& v : o[key]) {
        if (!v.is_string() || !std::regex_match(v.get<std::string>(), kModId))
            throw Bad{std::string("\"") + key + "\" holds " + v.dump() + ", not a mod id"};
        out.push_back(v.get<std::string>());
    }
    return out;
}

// Reads <folder>/native.json into m (id, version, dlls, ...). Throws Bad.
void read_manifest(Mod& m, const fs::path& folder) {
    std::string text;
    if (!read_file(folder / L"native.json", &text)) throw Bad{"native.json cannot be read"};
    json doc;
    try {
        doc = json::parse(jsonc_to_json(text));
    } catch (const std::exception& e) {
        throw Bad{std::string("native.json is not valid JSON: ") + e.what()};
    }
    if (!doc.is_object()) throw Bad{"native.json must hold one { ... } object"};
    if (doc.contains("format") && !(doc["format"].is_number_integer() && doc["format"].get<int64_t>() == 1))
        throw Bad{"\"format\" must be 1"};
    static const std::regex kModId("^[a-z0-9][a-z0-9._-]{0,63}$");
    if (!doc.contains("id") || !doc["id"].is_string() || !std::regex_match(doc["id"].get<std::string>(), kModId))
        throw Bad{"\"id\" must be a mod id ([a-z0-9][a-z0-9._-]{0,63})"};
    m.id = doc["id"].get<std::string>();
    m.key = m.id;
    if (!doc.contains("version") || !doc["version"].is_string() || !semver::parse(doc["version"].get<std::string>(), &m.parsed))
        throw Bad{"\"version\" must be a semantic version"};
    m.version = doc["version"].get<std::string>();
    m.name = doc.contains("name") && doc["name"].is_string() ? doc["name"].get<std::string>() : m.id;
    if (doc.contains("side")) {
        const std::string s = doc["side"].is_string() ? doc["side"].get<std::string>() : "";
        if (s != "server" && s != "client" && s != "both") throw Bad{"\"side\" must be server, client or both"};
        m.side = s;
    }
    if (!doc.contains("dlls") || !doc["dlls"].is_array() || doc["dlls"].empty())
        throw Bad{"\"dlls\" must list at least one DLL"};
    std::set<std::string> seen;
    for (const auto& d : doc["dlls"]) {
        const std::string f = d.is_string() ? d.get<std::string>() : "";
        const bool rel = !f.empty() && f.find_first_of("\\:*?\"<>|") == std::string::npos && f[0] != '/';
        bool dotdot = false;
        for (size_t s = 0, e; s <= f.size(); s = e + 1) {
            e = f.find('/', s);
            if (e == std::string::npos) e = f.size();
            dotdot |= f.compare(s, e - s, "..") == 0;
        }
        std::string lf = f;
        for (char& c : lf) c = static_cast<char>(tolower(static_cast<unsigned char>(c)));
        if (!rel || dotdot || lf.size() < 5 || lf.compare(lf.size() - 4, 4, ".dll") != 0)
            throw Bad{"\"dlls\" entry " + d.dump() + " must be a relative path ('/' separators, no '..') to a .dll"};
        if (!seen.insert(lf).second) throw Bad{"\"dlls\" lists " + f + " twice"};
        m.dlls.push_back(Dll{f});
    }
    if (doc.contains("phase")) {
        const std::string p = doc["phase"].is_string() ? doc["phase"].get<std::string>() : "";
        uint32_t phase = 4;
        for (uint32_t i = 0; i < 4; ++i)
            if (p == kPhases[i]) phase = i;
        if (phase == 4) throw Bad{"\"phase\" must be early, boot, world or dllmain"};
        m.phase = phase;
    }
    if (doc.contains("init") && !doc["init"].is_null()) {
        static const std::regex kExport("^[A-Za-z_][A-Za-z0-9_@?$]*$");
        if (!doc["init"].is_string() || !std::regex_match(doc["init"].get<std::string>(), kExport))
            throw Bad{"\"init\" must be the name of an export"};
        m.init = doc["init"].get<std::string>();
        if (m.phase == KILN_NATIVE_PHASE_DLLMAIN) throw Bad{"\"init\" is not allowed with phase dllmain"};
    }
    if (doc.contains("reload")) {
        if (!doc["reload"].is_boolean()) throw Bad{"\"reload\" must be true or false"};
        m.reload = doc["reload"].get<bool>();
        if (m.reload && m.phase == KILN_NATIVE_PHASE_DLLMAIN)
            throw Bad{"\"reload\": true is not allowed with phase dllmain"};
        if (m.reload && m.init.empty())
            throw Bad{"\"reload\": true requires \"init\" in native.json"};
    }
    m.after = id_list(doc, "after");
    m.before = id_list(doc, "before");
    m.needs = id_list(doc, "requires");
    if (doc.contains("incompatible") && !doc["incompatible"].is_null()) {
        const json& x = doc["incompatible"];
        auto add = [&](const std::string& id, const std::string& range) {
            semver::Range r;
            std::string error;
            if (!semver::Range::parse(range, &r, &error)) throw Bad{"\"incompatible\" " + id + ": " + error};
            m.incompatible.emplace_back(id, std::move(r));
        };
        if (x.is_array()) {
            for (const auto& id : id_list(doc, "incompatible")) add(id, "*");
        } else if (x.is_object()) {
            for (const auto& [id, range] : x.items()) add(id, range.is_string() ? range.get<std::string>() : "*");
        } else {
            throw Bad{"\"incompatible\" must be a list of ids or an object of id: range"};
        }
    }
    if (doc.contains("kiln") && doc["kiln"].is_string()) {
        semver::Range r;
        std::string error;
        semver::Version kiln;
        semver::parse(std::string(kVersion), &kiln);
        if (!semver::Range::parse(doc["kiln"].get<std::string>(), &r, &error)) throw Bad{"\"kiln\": " + error};
        if (!r.satisfies(kiln) && !r.satisfies(kiln.release()))  // a dev build counts as its release
            fail(m, St::Failed, "needs Kiln " + r.text() + "; this is Kiln " + std::string(kVersion));
    }
    if (doc.contains("builds") && doc["builds"].is_array() && !doc["builds"].empty()) {
        bool listed = false;
        // case ignored: Enshrouded ModLoader 0.6.15's native.json gives the hash in upper case
        for (const auto& b : doc["builds"]) {
            if (!b.is_string()) continue;
            std::string s = b.get<std::string>();
            for (char& c : s)
                if (c >= 'A' && c <= 'F') c = static_cast<char>(c - 'A' + 'a');
            listed |= s == image().sha256;
        }
        if (!listed) m.notes.push_back("untested build (the exe's sha256 is not in \"builds\")");
    }
    {
        std::string host_err;
        if (!hosts::parse_hosts(doc, &m.hosts, &host_err)) throw Bad{host_err};
        for (const auto& eng : m.hosts) {
            if (!hosts::is_supported_engine(eng)) {
                const std::string note = hosts::unsupported_engine_note(eng);
                m.notes.push_back(note);
                KLOG_I("native mod %s: %s", m.id.c_str(), note.c_str());
            }
        }
    }
    if (doc.contains("enabled") && doc["enabled"].is_boolean() && !doc["enabled"].get<bool>()) m.notes.push_back("#off");
    {
        std::string why;
        m.gate = gate_generation(doc, &why);
        if (!why.empty()) KLOG_W("native mod %s: %s", m.id.c_str(), why.c_str());
    }
    static const std::set<std::string> kKnown = {"$schema", "format", "id", "name", "version", "description", "authors",
                                                 "license", "url", "side", "clients", "dlls", "phase", "init", "reload",
                                                 "after", "before", "requires", "incompatible", "enabled", "kiln",
                                                 "builds", "hosts", "gate"};
    for (const auto& [k, v] : doc.items())
        if (!kKnown.count(k)) KLOG_W("native mod %s: unknown key '%s' in native.json (kept, ignored)", m.id.c_str(), k.c_str());
}

// The mod's Gate generation for its owner (native.json "gate"; DESIGN 3.3 row 4). kiln.gate starts with the services, after
// the early phase: an early mod's is declared again at boot (run_boot); declaring twice is the same answer.
void declare_gate(const Mod& m) {
    if (m.gate < 0 || !m.owner) return;
    const KilnGateApi* g = gate::table();
    if (!g || !g->declare_generation) return;
    if (g->declare_generation(m.owner, static_cast<uint32_t>(m.gate)) != KILN_OK)
        KLOG_W("native mod %s: the Gate did not take its generation %d", m.id.c_str(), m.gate);
}

// <configDir>/native.json: {"format": 1, "mods": {"<id>": {"enabled": bool}}}
std::map<std::string, bool> read_user_state() {
    std::map<std::string, bool> out;
    const fs::path file = paths().config / L"native.json";
    std::string text;
    std::error_code ec;
    if (!fs::exists(file, ec)) return out;
    if (!read_file(file, &text)) {
        KLOG_W("native: %s cannot be read; native.json defaults apply", u8(file).c_str());
        return out;
    }
    try {
        const json doc = json::parse(jsonc_to_json(text));
        if (doc.contains("mods") && doc["mods"].is_object())
            for (const auto& [id, v] : doc["mods"].items())
                if (v.is_object() && v.contains("enabled") && v["enabled"].is_boolean()) out[id] = v["enabled"].get<bool>();
    } catch (const std::exception& e) {
        KLOG_W("native: %s is not valid JSON (%s); native.json defaults apply", u8(file).c_str(), e.what());
    }
    return out;
}

void add_candidate(const fs::path& folder, const std::string& source, const profile::Entry* entry,
                   const std::map<std::string, bool>& user) {
    Mod& m = g_mods.emplace_back();
    m.folder = u8(folder);
    m.source = source;
    m.folder_name = entry ? entry->id : u8(folder.filename());
    m.key = "folder:" + m.folder_name;
    try {
        read_manifest(m, folder);
    } catch (const Bad& b) {
        if (!m.id.empty()) m.key = m.id;
        fail(m, St::Failed, b.what);
        return;
    }
    const bool off_by_default = std::find(m.notes.begin(), m.notes.end(), "#off") != m.notes.end();
    m.notes.erase(std::remove(m.notes.begin(), m.notes.end(), "#off"), m.notes.end());
    if (m.state != St::Pending) return;
    if (entry && entry->id != m.id) {
        fail(m, St::Failed, "the profile lists it as '" + entry->id + "' but its native.json says id '" + m.id + "'");
        return;
    }
    std::error_code ec;
    const auto u = user.find(m.id);
    if (entry && !entry->enabled)
        fail(m, St::Disabled, entry->disabled_by.empty() ? "disabled in the profile" : entry->disabled_by);
    else if (u != user.end() && !u->second) fail(m, St::Disabled, "switched off in " + u8(paths().config / L"native.json"));
    else if (u == user.end() && off_by_default) fail(m, St::Disabled, "off by default (native.json \"enabled\": false)");
    else if (!entry && fs::exists(folder / L".disabled", ec)) fail(m, St::Disabled, "disabled by a .disabled file");
}

// ---- resolve: per-mod checks, requires/incompatible fixpoint, per-phase order (Kiln.Host Resolver.cs rules) ----

Mod* active_by_id(const std::string& id) {
    for (Mod& m : g_mods)
        if (m.id == id && m.state == St::Pending) return &m;
    return nullptr;
}

Mod* any_by_id(const std::string& id) {
    for (Mod& m : g_mods)
        if (m.id == id) return &m;
    return nullptr;
}

std::string check_deps(const Mod& m) {
    for (const auto& r : m.needs) {
        const Mod* p = active_by_id(r);
        if (!p) {
            if (const Mod* x = any_by_id(r); x && x->state != St::Pending && x->state != St::Loaded)
                return "required native mod " + r + " did not load (" + st_name(x->state) + ": " + x->reason + ")";
            if (const Mod* x = any_by_id(r); x && x->state == St::Loaded) continue;  // dllmain, already loaded
            return "missing required native mod " + r;
        }
        if (p->phase > m.phase)
            return "requires " + r + ", which loads in a later phase (" + kPhases[p->phase] + " after " + kPhases[m.phase] + ")";
        // A dllmain mod that is still pending here has a DLL kiln/chain.ini [late] defers: it loads after the early and
        // boot phases ran (run_late() is the last step of kiln_boot). Only a world-phase mod comes after it.
        if (p->phase == KILN_NATIVE_PHASE_DLLMAIN && (m.phase == KILN_NATIVE_PHASE_EARLY || m.phase == KILN_NATIVE_PHASE_BOOT))
            return "requires " + r + ", whose DLL kiln/chain.ini [late] loads after the plugins, later than this mod's " +
                   kPhases[m.phase] + " phase (take " + r + " out of [late], or make this mod phase world)";
    }
    for (const auto& [id, range] : m.incompatible) {
        const Mod* o = any_by_id(id);
        if (o && (o->state == St::Pending || o->state == St::Loaded) && range.satisfies(o->parsed))
            return "incompatible with " + o->id + " " + o->version + " (declared in its incompatible list)";
    }
    return {};
}

// Ties by id (contracts.md 5.4), then folder name (only duplicates share an id, and they never both load).
bool tie_less(const Mod* a, const Mod* b) {
    return a->id != b->id ? a->id < b->id : a->folder_name < b->folder_name;
}

// Kahn over one phase: before -> after edges from requires, after, before (same phase only). Returns leftovers.
std::vector<Mod*> order_phase(uint32_t phase, std::vector<Mod*>* out,
                              std::map<Mod*, std::set<Mod*>>* edges_out) {
    std::vector<Mod*> nodes;
    for (Mod& m : g_mods)
        if (m.state == St::Pending && m.phase == phase) nodes.push_back(&m);
    std::map<Mod*, std::set<Mod*>> edges;
    auto find = [&](const std::string& id) -> Mod* {
        for (Mod* n : nodes)
            if (n->id == id) return n;
        return nullptr;
    };
    for (Mod* n : nodes) edges[n];
    for (Mod* n : nodes) {
        for (const auto& r : n->needs)
            if (Mod* p = find(r)) edges[p].insert(n);
        for (const auto& a : n->after)
            if (Mod* p = find(a)) edges[p].insert(n);
        for (const auto& b : n->before)
            if (Mod* p = find(b)) edges[n].insert(p);
    }
    std::map<Mod*, int> indegree;
    for (Mod* n : nodes) indegree[n] = 0;
    for (auto& [from, to] : edges)
        for (Mod* t : to) ++indegree[t];
    std::vector<Mod*> ready;
    for (Mod* n : nodes)
        if (indegree[n] == 0) ready.push_back(n);
    out->clear();
    while (!ready.empty()) {
        auto it = std::min_element(ready.begin(), ready.end(), tie_less);
        Mod* next = *it;
        ready.erase(it);
        out->push_back(next);
        for (Mod* t : edges[next])
            if (--indegree[t] == 0) ready.push_back(t);
    }
    std::vector<Mod*> left;
    for (Mod* n : nodes)
        if (indegree[n] > 0) left.push_back(n);
    *edges_out = std::move(edges);
    return left;
}

// Cycles among the leftovers: strongly connected components with a cycle, each as a path in "must load after" order.
std::vector<std::vector<Mod*>> cycles(const std::vector<Mod*>& left, const std::map<Mod*, std::set<Mod*>>& edges) {
    std::set<Mod*> in(left.begin(), left.end());
    std::map<Mod*, std::vector<Mod*>> depends;  // depends[a] = mods that must load before a
    for (Mod* n : left) depends[n];
    for (const auto& [from, to] : edges)
        if (in.count(from))
            for (Mod* t : to)
                if (in.count(t)) depends[t].push_back(from);
    for (auto& [n, d] : depends) std::sort(d.begin(), d.end(), tie_less);
    // Tarjan
    std::map<Mod*, int> index, low;
    std::set<Mod*> on;
    std::vector<Mod*> stack;
    std::vector<std::vector<Mod*>> sccs;
    int counter = 0;
    std::function<void(Mod*)> visit = [&](Mod* v) {
        index[v] = low[v] = counter++;
        stack.push_back(v);
        on.insert(v);
        for (Mod* w : depends[v]) {
            if (!index.count(w)) {
                visit(w);
                low[v] = std::min(low[v], low[w]);
            } else if (on.count(w)) {
                low[v] = std::min(low[v], index[w]);
            }
        }
        if (low[v] != index[v]) return;
        std::vector<Mod*> scc;
        Mod* x;
        do {
            x = stack.back();
            stack.pop_back();
            on.erase(x);
            scc.push_back(x);
        } while (x != v);
        sccs.push_back(std::move(scc));
    };
    std::vector<Mod*> sorted = left;
    std::sort(sorted.begin(), sorted.end(), tie_less);
    for (Mod* v : sorted)
        if (!index.count(v)) visit(v);
    std::vector<std::vector<Mod*>> out;
    for (auto& scc : sccs) {
        std::sort(scc.begin(), scc.end(), tie_less);
        Mod* start = scc[0];
        const auto& d0 = depends[start];
        if (scc.size() == 1 && std::find(d0.begin(), d0.end(), start) == d0.end()) continue;
        // shortest cycle from start through the component (BFS)
        std::set<Mod*> within(scc.begin(), scc.end());
        std::map<Mod*, Mod*> parent;
        std::deque<Mod*> q;
        std::vector<Mod*> path;
        for (Mod* n : depends[start]) {
            if (!within.count(n)) continue;
            if (n == start) {
                path = {start};
                break;
            }
            if (parent.emplace(n, start).second) q.push_back(n);
        }
        while (path.empty() && !q.empty()) {
            Mod* cur = q.front();
            q.pop_front();
            for (Mod* n : depends[cur]) {
                if (!within.count(n)) continue;
                if (n == start) {
                    path.push_back(cur);
                    for (Mod* p = cur; parent[p] != start; p = parent[p]) path.push_back(parent[p]);
                    path.push_back(start);
                    std::reverse(path.begin(), path.end());
                    break;
                }
                if (parent.emplace(n, cur).second) q.push_back(n);
            }
        }
        out.push_back(path.empty() ? scc : path);
    }
    return out;
}

// Whether a mod picked to host would really start: its DLLs and those of every mod it requires are there. A missing
// file otherwise fails the mod only at its load, when kiln-greeneye has already stood aside for it.
bool can_start(const Mod& m, std::set<const Mod*>& seen) {
    if (!seen.insert(&m).second) return true;
    if (m.state == St::Pending) {
        std::error_code ec;
        const fs::path folder = to_wide(m.folder);
        for (const Dll& d : m.dlls) {
            std::string f = d.file;
            std::replace(f.begin(), f.end(), '/', '\\');
            if (!fs::is_regular_file(folder / to_wide(f), ec)) return false;
        }
    }
    for (const auto& r : m.needs) {
        const Mod* p = any_by_id(r);
        if (!p || !can_start(*p, seen)) return false;
    }
    return true;
}

void resolve() {
    // 1. duplicates: the first (profile before drop-ins) keeps the id
    for (size_t i = 0; i < g_mods.size(); ++i) {
        Mod& m = g_mods[i];
        if (m.id.empty()) continue;
        for (size_t j = 0; j < i; ++j)
            if (g_mods[j].id == m.id) {
                if (g_mods[j].source == "profile" && m.source == "dropin")
                    fail(m, St::Skipped, "the profile lists " + m.id + " too (the profile wins over the drop-in folder)");
                else
                    fail(m, St::Failed, "duplicate native mod id '" + m.id + "' (also in " + g_mods[j].folder + "); only the first loads");
                m.key = m.id + "@" + m.folder_name;
                break;
            }
    }
    // 2. Side and the effective native policy for this start.
    const std::string side = side_name();
    const char* policy_refusal = nullptr;
    if (config().native_policy == NativePolicy::Never) policy_refusal = "kiln.json native.policy is \"never\"";
    else if (config().native_policy == NativePolicy::VerifiedOnly && !g_verified)
        policy_refusal = "kiln.json native.policy is \"verified-only\" and this game build is not verified";
    for (Mod& m : g_mods) {
        if (m.state != St::Pending) continue;
        if (m.side != "both" && m.side != side) fail(m, St::Skipped, "side '" + m.side + "': not loaded on a " + side);
        else if (policy_refusal && m.phase != KILN_NATIVE_PHASE_DLLMAIN) fail(m, St::Policy, policy_refusal);
    }
    // 3. Match dllmain mods, including disabled mods, to what the proxy loaded or deferred.
    const KilnBootInfo& bi = boot_info();
    for (Mod& m : g_mods) {
        if (m.phase != KILN_NATIVE_PHASE_DLLMAIN) continue;
        const bool pending = m.state == St::Pending;
        int found = 0, loaded = 0, late = 0;
        std::string bad;
        for (Dll& d : m.dlls) {
            std::string f = d.file;
            std::replace(f.begin(), f.end(), '/', '\\');
            const std::wstring c = final_path(fs::path(to_wide(m.folder)) / to_wide(f));
            for (uint32_t i = 0; i < bi.chain_count; ++i) {
                const KilnChainEntry& e = bi.chain[i];
                if (e.source != KILN_CHAIN_SOURCE_PROFILE || lower(to_wide(sv(e.path))) != c) continue;
                if (e.status == KILN_CHAIN_LATE) {  // chain.ini [late]: run_late() loads it and finishes the mod
                    ++found;
                    ++late;
                    d.late_canon = c;
                    for (LateDll& l : g_late)
                        if (l.row.chain_index == i) l.owner = &m;
                    break;
                }
                d.status = chain_status_name(e.status);
                d.error = e.error;
                d.module = static_cast<HMODULE>(e.module);
                ++found;
                if (e.status == KILN_CHAIN_LOADED || e.status == KILN_CHAIN_DUPLICATE) ++loaded;
                else if (bad.empty()) bad = d.file + ": " + d.status + (e.error ? " (error " + std::to_string(e.error) + ")" : "");
                break;
            }
        }
        m.proxy_loaded = loaded > 0;
        if (!pending) {
            if (late > 0) m.late_block = "native mod " + m.key + " is " + st_name(m.state) + (m.reason.empty() ? "" : " (" + m.reason + ")");
            if (m.state == St::Disabled && m.proxy_loaded) {
                // chain.ini was written before the profile changed: the proxy started the DLL, so the mod runs
                m.state = St::Loaded;
                m.reason.clear();
                m.load_index = g_next_index++;
                m.notes.push_back("the profile says it is disabled, but the proxy loaded its DLL before kiln-core started; "
                                  "activate the profile again in the launcher to keep it out");
            }
            continue;
        }
        if (policy_refusal && loaded == 0) {
            fail(m, St::Policy, policy_refusal);
            if (late > 0) m.late_block = "native mod " + m.key + " is policy (" + m.reason + ")";
            continue;
        }
        if (policy_refusal && loaded > 0)
            m.notes.push_back(std::string("phase dllmain: loaded by an older proxy before applying ") + policy_refusal);
        if (found == 0)
            fail(m, St::Skipped, "phase dllmain: not in kiln/chain.ini [profile] (the launcher writes it when it activates the profile)");
        else if (!bad.empty()) fail(m, St::Failed, "the proxy did not load it: " + bad);
        else if (late > 0 && policy_refusal) {
            fail(m, St::Policy, policy_refusal);
            m.late_block = "native mod " + m.key + " is policy (" + m.reason + ")";
        } else if (late > 0 && loaded + late == static_cast<int>(m.dlls.size())) {
            m.reason = "loads late: chain.ini [late] puts its DLL after the plugins";  // stays Pending until run_late()
            m.notes.push_back("phase dllmain, deferred by chain.ini [late]");
        } else if (loaded < static_cast<int>(m.dlls.size())) fail(m, St::Failed, "the proxy loaded only some of its DLLs");
        else {
            m.state = St::Loaded;
            m.load_index = g_next_index++;
        }
    }
    // 3b. a mod that is off whose DLL the player also put in as a proxy (the installer moved his dinput8.dll to
    // kiln/chain/ and listed it in [chain], or dinput8-chain.ini lists it): the proxy loaded that copy before kiln-core
    // read the profile, so it runs whatever the profile says (0.2.0-dev.31.12, chain_copy.h). Say so, and how to take
    // it out; a phase dllmain mod is loaded then (its DllMain is the mod), any other stays disabled (no init call).
    std::vector<chain_copy::Row> proxies;
    for (uint32_t i = 0; i < bi.chain_count; ++i) {
        const KilnChainEntry& e = bi.chain[i];
        if (e.source == KILN_CHAIN_SOURCE_PROFILE) continue;
        const std::string path(sv(e.path));
        proxies.push_back({fs::path(to_wide(path)), path, e.source == KILN_CHAIN_SOURCE_EMF, chain_status_name(e.status)});
    }
    for (Mod& m : g_mods) {
        if (proxies.empty() || m.state != St::Disabled) continue;
        std::vector<chain_copy::ModDll> dlls;
        for (const Dll& d : m.dlls) {
            std::string f = d.file;
            std::replace(f.begin(), f.end(), '/', '\\');
            dlls.push_back({d.file, fs::path(to_wide(m.folder)) / to_wide(f)});
        }
        // loaded: a phase dllmain mod all of whose DLLs load as chain proxies (a part of a mod is not the mod)
        const auto hit = chain_copy::match(m.reason, dlls, proxies, m.phase == KILN_NATIVE_PHASE_DLLMAIN);
        if (hit.row < 0) continue;
        m.chain_proxy = proxies[static_cast<size_t>(hit.row)].path_text;
        m.reason = hit.reason;
        m.notes.push_back("loads as a chain proxy: " + m.chain_proxy);
        if (hit.loaded) {
            m.state = St::Loaded;
            m.load_index = g_next_index++;
        }
        KLOG_W("native mod %s %s: %s", m.key.c_str(), m.version.c_str(), m.reason.c_str());
    }
    // 4. requires / incompatible to a fixpoint, then order per phase; cycles fail together, then again
    for (;;) {
        for (bool changed = true; changed;) {
            changed = false;
            std::vector<Mod*> active;
            for (Mod& m : g_mods)
                if (m.state == St::Pending) active.push_back(&m);
            std::sort(active.begin(), active.end(), [](const Mod* a, const Mod* b) { return a->id < b->id; });
            for (Mod* m : active) {
                std::string why = check_deps(*m);
                if (why.empty()) continue;
                fail(*m, St::Failed, why);
                changed = true;
            }
        }
        bool any_left = false;
        for (uint32_t phase = KILN_NATIVE_PHASE_EARLY; phase <= KILN_NATIVE_PHASE_WORLD; ++phase) {
            std::map<Mod*, std::set<Mod*>> edges;
            const auto left = order_phase(phase, &g_order[phase], &edges);
            if (left.empty()) continue;
            any_left = true;
            auto found = cycles(left, edges);
            if (found.empty()) found = {left};
            for (const auto& c : found) {
                std::string text;
                for (const Mod* x : c) text += x->id + " -> ";
                text += c[0]->id;
                for (Mod* x : c)
                    if (x->state == St::Pending) fail(*x, St::Failed, "load-order cycle: " + text + " (each must load after the next)");
            }
        }
        if (!any_left) break;
    }
    // 5. Select engine hosts among qualifying mods in load order: dllmain (candidate order), then early, boot, world.
    g_engine_hosts.clear();
    std::vector<Mod*> load_order;
    for (Mod& m : g_mods) {
        m.hosted_engines.clear();
        if (m.phase == KILN_NATIVE_PHASE_DLLMAIN && (m.state == St::Loaded || m.state == St::Pending))
            load_order.push_back(&m);
    }
    for (uint32_t phase = KILN_NATIVE_PHASE_EARLY; phase <= KILN_NATIVE_PHASE_WORLD; ++phase)
        for (Mod* m : g_order[phase]) load_order.push_back(m);
    for (Mod* m : load_order) {
        std::set<const Mod*> seen;
        if (m->hosts.empty() || !can_start(*m, seen)) continue;
        for (const std::string& eng : m->hosts) {
            if (!hosts::is_supported_engine(eng)) continue;
            auto it = g_engine_hosts.find(eng);
            if (it == g_engine_hosts.end()) {
                g_engine_hosts.emplace(eng, m);
                m->hosted_engines.push_back(eng);
                KLOG_I("native: %s (%s) hosts %s mods this start (phase %s)", m->name.c_str(), m->id.c_str(),
                       eng.c_str(), kPhases[m->phase]);
            } else {
                const Mod* first = it->second;
                const std::string note = hosts::secondary_host_note(eng, first->id, first->name);
                m->notes.push_back(note);
                KLOG_I("native mod %s: %s", m->id.c_str(), note.c_str());
            }
        }
    }
}

// When this process began, in Unix ms (0: Windows did not say).
int64_t process_began_unix_ms() {
    FILETIME created{}, exited{}, kernel{}, user{};
    if (!GetProcessTimes(GetCurrentProcess(), &created, &exited, &kernel, &user)) return 0;
    const int64_t t = (static_cast<int64_t>(created.dwHighDateTime) << 32) | created.dwLowDateTime;
    return t / 10000 - 11644473600000;  // 100 ns steps since 1601
}

// A host that failed to start: say so once, and write it into kiln/state/greeneye.json when its Greeneye mods are
// really not running this start. Before every plugin's on_ready returned and with no stood-aside file yet,
// kiln-greeneye has not had its turn: engine_host then answers that there is no host, and it runs the mods itself.
void report_failed_hosts() {
    for (const auto& [engine, m] : g_engine_hosts) {
        if (engine != "greeneye" || m->host_failure_told || m->state == St::Pending || m->state == St::Loaded) continue;
        const std::string shown = m->name.empty() ? m->id : m->name;
        const std::string why = m->reason.empty() ? "failed to start" : m->reason;
        const std::string msg = hosts::failed_host_reason(shown, why);
        const fs::path file = paths().state / L"greeneye.json";
        std::string text;
        json existing;
        if (read_file(file, &text)) existing = json::parse(text, nullptr, false);
        const auto stands = hosts::standing(existing, m->id, GetCurrentProcessId(), process_began_unix_ms());
        if (stands == hosts::Standing::Handled) {
            KLOG_W("greeneye: %s; kiln-greeneye handles them in its place", msg.c_str());
            m->host_failure_told = true;
            continue;
        }
        if (stands != hosts::Standing::StoodAside && !g_defer_ready) continue;
        m->host_failure_told = true;
        KLOG_E("greeneye: %s", msg.c_str());
        m->notes.push_back("was to host Greeneye mods and failed");
        std::vector<std::pair<std::string, std::string>> profile_mods;
        const auto& prof = profile::state();
        for (uint32_t i = 0; i < profile::kEngineKindCount; ++i) {
            if (std::string_view(profile::kEngineKinds[i]) != "greeneye") continue;
            for (const auto& e : prof.engine_mods[i])
                if (e.enabled) profile_mods.emplace_back(e.id, e.path);
            break;
        }
        const int64_t now_unix_ms =
            std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::system_clock::now().time_since_epoch())
                .count();
        const json doc = hosts::build_failed_host_greeneye_json(
            stands == hosts::Standing::None ? nullptr : &existing, profile_mods, m->id, shown, side_name(),
            static_cast<uint64_t>(GetCurrentProcessId()), now_unix_ms, why);
        if (g_runtime_reports) queue_report(file, doc.dump(2) + "\n");
        else if (!write_file_atomic(file, doc.dump(2) + "\n")) KLOG_W("greeneye: cannot write %s", u8(file).c_str());
    }
}

// ---- state/native.json ----

void write_state() {
    std::lock_guard lock(g_mutex);
    if (g_world_ran) g_runtime_reports = true;
    report_failed_hosts();  // every phase and failure path ends here; before the rows, whose notes it adds to
    json mods = json::array();
    for (const Mod& m : g_mods) {
        json dlls = json::array();
        for (const Dll& d : m.dlls) {
            if (d.status == "pending") continue;  // not tried (yet)
            json o = {{"file", d.file}, {"status", d.status}, {"error", d.error}};
            if (d.ms >= 0) o["ms"] = d.ms;
            dlls.push_back(o);
        }
        json init = nullptr;
        if (!m.init.empty() && m.init_called) {
            init = {{"export", m.init}, {"result", m.init_faulted ? json(nullptr) : json(m.init_result)}, {"ms", m.init_ms}};
            char code[16];
            std::snprintf(code, sizeof code, "0x%08lx", m.init_fault);
            init["fault"] = m.init_faulted ? json(code) : json(nullptr);
        }
        json entry = {{"id", m.id.empty() ? m.key : m.id},
                      {"version", m.version.empty() ? json(nullptr) : json(m.version)},
                      {"name", m.name.empty() ? json(nullptr) : json(m.name)},
                      {"folder", m.folder},
                      {"source", m.source},
                      {"phase", kPhases[m.phase]},
                      {"state", st_name(m.state)},
                      {"reason", m.reason.empty() ? json(nullptr) : json(m.reason)},
                      {"notes", m.notes},
                      {"loadIndex", m.load_index >= 0 ? json(m.load_index) : json(nullptr)},
                      {"chainProxy", m.chain_proxy.empty() ? json(nullptr) : json(m.chain_proxy)},
                      {"dlls", dlls},
                      {"init", init}};
        if (!m.hosts.empty()) entry["hosts"] = m.hosts;
        if (!m.hosted_engines.empty()) entry["hosting"] = m.hosted_engines;
        if (m.crash_skipped) entry["crashSkipped"] = true;
        entry["reload"] = m.reload;
        native_reload::ModStatus rs;
        if (!m.id.empty() && reload_engine().find_status(m.id, &rs)) {
            entry["generation"] = rs.generation;
            entry["reloads"] = rs.reload_count;
            entry["attempts"] = rs.attempt_count;
            entry["retainedCopies"] = rs.retained_modules;
            entry["retainedImageBytes"] = rs.retained_image_bytes;
            if (rs.last_result != KILN_NATIVE_RELOAD_NONE) {
                entry["lastResult"] = reload_result_name(rs.last_result);
                entry["lastAnswer"] = rs.last_answer.empty() ? json(nullptr) : json(rs.last_answer);
            }
        }
        mods.push_back(std::move(entry));
    }
    json doc = {{"format", 1},
                {"pid", GetCurrentProcessId()},
                {"written", utc_now()},
                {"kiln", std::string(kVersion)},
                {"side", side_name()},
                {"policy", native_policy_name(config().native_policy)},
                {"hooks", g_hooks},
                {"mods", mods}};
    // every mod of any kind this side skips because its last start never returned (kiln.start_guard)
    json skipped = json::array();
    for (const auto& x : start_guard::skipped())
        skipped.push_back({{"kind", x.kind}, {"id", x.id}, {"name", x.name}, {"since", x.since},
                           {"why", x.why == start_guard::Why::Crashed ? "crashed" : "cut-off"}});
    if (!skipped.empty()) doc["startSkipped"] = std::move(skipped);
    if (g_last_phase) doc["phase"] = g_last_phase;
    if (!g_late.empty()) {  // chain.ini [late]: what the core did with the DLLs the proxy left to it
        json late = json::array();
        for (const LateDll& l : g_late) {
            json o = {{"path", l.row.path}, {"source", l.row.source}, {"status", l.row.status}, {"error", l.row.error},
                      {"order", l.row.order}};
            if (l.row.ms >= 0) o["ms"] = l.row.ms;
            if (!l.row.note.empty()) o["note"] = l.row.note;
            late.push_back(std::move(o));
        }
        doc["chain"] = {{"late", std::move(late)}};
    }
    const auto file = paths().state / L"native.json";
    auto text = doc.dump(2, ' ', false, json::error_handler_t::replace) + "\n";
    if (g_runtime_reports) queue_report(file, std::move(text));
    else if (!write_file_atomic(file, text)) KLOG_W("native: cannot write %s", u8(file).c_str());
}

// ---- loading ----

std::string unsupported_reason(std::string_view init_fn) {
    return format_native_unsupported_reason(init_fn, side_name(), image().sha256);
}

// What the crash guard writes down for a native mod's start: every DLL of its package, so a changed one lets it start
// again. A host (native.json "hosts") runs other mods' starts from inside its own. Under g_mutex.
start_guard::Subject start_subject(const Mod& m) {
    start_guard::Subject s;
    s.kind = "native";
    s.id = m.id.empty() ? m.key : m.id;
    s.name = m.name;
    for (const Dll& d : m.dlls) {
        std::string f = d.file;
        std::replace(f.begin(), f.end(), '/', '\\');
        s.files.push_back(fs::path(to_wide(m.folder)) / to_wide(f));
    }
    s.hosts = !m.hosts.empty();
    // the native mods that need it, and those that need them: none of them loads while it is skipped
    std::set<std::string> with{m.id};
    for (bool more = true; more;) {
        more = false;
        for (const Mod& x : g_mods) {
            if (x.id.empty() || with.count(x.id) || std::none_of(x.needs.begin(), x.needs.end(), [&](const std::string& n) { return with.count(n) != 0; }))
                continue;
            with.insert(x.id);
            s.needed_by.push_back(x.id);
            more = true;
        }
    }
    return s;
}

void load_mod(Mod& m, uint32_t phase) {
    std::unique_lock lock(g_mutex);
    if (m.state != St::Pending || m.loading) return;
    m.loading = true;
    struct Finish { Mod& m; ~Finish() { m.loading = false; } } finish{m};
    for (const auto& r : m.needs) {
        const Mod* p = any_by_id(r);
        if (!p || p->state != St::Loaded) {
            fail(m, St::Failed, "required native mod " + r + " failed to load" + (p && !p->reason.empty() ? " (" + p->reason + ")" : ""));
            KLOG_E("native mod %s %s not loaded: %s", m.id.c_str(), m.version.c_str(), m.reason.c_str());
            return;
        }
    }
    std::error_code ec;
    const fs::path folder = to_wide(m.folder);
    const fs::path cfg = paths().config / L"native" / to_wide(m.id);
    const fs::path data = fs::path(to_wide(profile::state().data_dir)) / to_wide(m.id);
    fs::create_directories(cfg, ec);
    fs::create_directories(data, ec);
    m.cfg_dir = u8(cfg);
    m.data_dir = u8(data);
    // The crash guard: this start (its DLLs and its init) is written down before any of the mod's code runs and cleared
    // when this function returns. A start that never returned last time: skipped.
    const start_guard::Subject subject = start_subject(m);
    lock.unlock();  // it reads the DLLs
    const start_guard::Start start(subject);
    lock.lock();
    if (start.skip()) {
        m.crash_skipped = true;
        fail(m, St::Skipped, start.reason());
        KLOG_W("native mod %s %s: %s", m.id.c_str(), m.version.c_str(), m.reason.c_str());
        return;
    }
    const double t_mod = now_ms();
    uint32_t loaded_modules = 0;
    uint64_t loaded_image_bytes = 0;
    void* initial_gen = nullptr;
    for (size_t i = 0; i < m.dlls.size(); ++i) {
        Dll& d = m.dlls[i];
        std::string f = d.file;
        std::replace(f.begin(), f.end(), '/', '\\');
        const fs::path path = folder / to_wide(f);
        if (!fs::is_regular_file(path, ec)) {
            d.status = "missing";
            fail(m, St::Failed, d.file + " is missing");
            break;
        }
        const std::wstring canon = final_path(path);
        const bool again = g_loaded_paths.count(canon) != 0;
        fs::path load_path = path;
        if (m.reload) {
            std::string copy_err;
            if (!shadow_copy_dll(folder, d.file, 1, &load_path, &copy_err)) {
                d.status = "failed";
                fail(m, St::Failed, copy_err);
                break;
            }
        }
        const double t0 = now_ms();
        DWORD error = 0;
        lock.unlock();  // Foreign code may need the game thread, which also reads native state.
        HMODULE h = m.reload ? guarded_load_with_dir(load_path.c_str(), path.parent_path().c_str(), &error)
                             : guarded_load(path.c_str(), &error);
        lock.lock();
        d.ms = now_ms() - t0;
        if (!h) {
            d.status = "failed";
            d.error = static_cast<int32_t>(error);
            fail(m, St::Failed, d.file + " failed to load (error " + std::to_string(error) +
                                    (error == ERROR_DLL_INIT_FAILED ? ": its DllMain failed" : "") + ")");
            break;
        }
        d.module = h;
        d.status = again ? "duplicate" : "loaded";
        g_loaded_paths.insert(canon);
        ++loaded_modules;
        const uint64_t dll_bytes = module_image_bytes(h);
        loaded_image_bytes += dll_bytes;
        if (i > 0) native_note_extra_dll(m, dll_bytes);
        if (i != 0 || m.init.empty()) continue;
        // init: right after dlls[0] loaded
        auto fn = reinterpret_cast<KilnNativeInitFn>(GetProcAddress(h, m.init.c_str()));
        if (!fn) {
            if (m.reload) native_note_extra_dll(m, dll_bytes);
            fail(m, St::Failed, d.file + " has no export " + m.init + " (native.json \"init\")");
            break;
        }
        m.owner = reg::owner_create("native:" + m.id);
        declare_gate(m);
        KilnNativeContext& c = m.ctx;
        c.size = sizeof(KilnNativeContext);
        c.abi_version = KILN_NATIVE_ABI_VERSION;
        c.phase = phase;
        c.side = image().side;
        c.api = api();
        c.owner = m.owner;
        c.module = h;
        c.id = kstr(m.id);
        c.version = kstr(m.version);
        c.directory = kstr(m.folder);
        c.config_dir = kstr(m.cfg_dir);
        c.data_dir = kstr(m.data_dir);
        c.hooks_enabled = hooks_enabled() ? 1u : 0u;
        c.play_once = boot_info().play_once;
        const KilnNativeContext* init_ctx =
            native_prepare_init_context(m, h, loaded_modules, loaded_image_bytes, &initial_gen);
        const double ti = now_ms();
        int result = 0;
        unsigned long fault = 0;
        lock.unlock();
        const bool ok = guarded_init(fn, init_ctx, &result, &fault);
        lock.lock();
        m.init_called = true;
        m.init_result = result;
        m.init_fault = fault;
        m.init_ms = now_ms() - ti;
        if (!ok) {
            m.init_faulted = true;
            if (!initial_gen) reg::owner_revoke(m.owner);
            char code[16];
            std::snprintf(code, sizeof code, "0x%08lx", m.init_fault);
            fail(m, St::Failed, m.init + " faulted (" + code + "); its registrations were revoked");
            break;
        }
        if (m.init_result == KILN_NATIVE_INIT_UNSUPPORTED) {
            if (!initial_gen) reg::owner_revoke(m.owner);
            fail(m, St::Unsupported, unsupported_reason(m.init));
            break;
        }
        if (m.init_result != KILN_NATIVE_INIT_OK) {
            if (!initial_gen) reg::owner_revoke(m.owner);
            fail(m, St::Failed, m.init + " returned " + std::to_string(m.init_result) + "; its registrations were revoked");
            break;
        }
    }
    if (initial_gen) {
        // A later DLL can still fail after the first one's init. Never publish a partial mod.
        const bool complete = m.state == St::Pending;
        lock.unlock();
        if (complete) native_commit_initial_gen(initial_gen);
        else {
            native_abort_initial_gen(initial_gen);
            retire_owner_safe(m.owner);
        }
        lock.lock();
    }
    if (m.state == St::Pending) {
        m.state = St::Loaded;
        m.load_index = g_next_index++;
        native_note_loaded(m, loaded_modules, loaded_image_bytes);
        KLOG_I("native mod %s %s loaded (%s, %zu DLL(s)%s, %.1f ms)%s", m.id.c_str(), m.version.c_str(), kPhases[phase],
               m.dlls.size(), m.init.empty() ? "" : (", " + m.init + " ok").c_str(), now_ms() - t_mod,
               m.notes.empty() ? "" : ("; " + m.notes[0]).c_str());
    } else if (m.state == St::Unsupported) {
        native_note_retained(m, loaded_modules, loaded_image_bytes);
        KLOG_W("native mod %s %s: %s", m.id.c_str(), m.version.c_str(), m.reason.c_str());
    } else {
        native_note_retained(m, loaded_modules, loaded_image_bytes);
        KLOG_E("native mod %s %s failed: %s", m.id.c_str(), m.version.c_str(), m.reason.c_str());
    }
}

void run_phase(uint32_t phase) {
    std::unique_lock lock(g_mutex);
    g_last_phase = kPhases[phase];
    int n = 0;
    for (Mod* m : g_order[phase]) {
        if (m->state != St::Pending || m->loading) continue;
        m->phase_reached = true;
        if (m->wait_rule) continue;
        lock.unlock();
        load_mod(*m, phase);
        lock.lock();
        ++n;
    }
    if (n) KLOG_I("native: phase %s: %d mod(s) handled", kPhases[phase], n);
    write_state();
    const bool ready = g_defer_ready;
    lock.unlock();
    if (ready) start_deferred();
}

const char* const kChainSources[] = {"chain", "profile", "emf"};

// The module of the DLL `canon` (lower-case final path) when it is in the process already: loaded by another loader
// (EMF's loader starts the DLLs of dinput8-chain.ini itself), or by anything else before the late phase.
HMODULE module_in_process(const fs::path& path, const std::wstring& canon) {
    if (HMODULE h = GetModuleHandleW(path.c_str())) return h;
    // The same file under another spelling (a link, 8.3 names, another drive mapping): modules of that file name only.
    const size_t cut = canon.find_last_of(L'\\');
    const std::wstring base = cut == std::wstring::npos ? canon : canon.substr(cut + 1);
    HMODULE mods[2048];
    DWORD needed = 0;
    if (!K32EnumProcessModules(GetCurrentProcess(), mods, sizeof mods, &needed)) return nullptr;
    const size_t n = std::min<size_t>(needed / sizeof(HMODULE), 2048);
    for (size_t i = 0; i < n; ++i) {
        wchar_t name[2048];
        const DWORD len = GetModuleFileNameW(mods[i], name, 2048);
        if (len == 0 || len >= 2048) continue;
        const std::wstring full(name, len);
        const size_t slash = full.find_last_of(L"\\/");
        if (lower(slash == std::wstring::npos ? full : full.substr(slash + 1)) != base) continue;
        if (final_path(fs::path(full)) == canon) return mods[i];
    }
    return nullptr;
}

// Why a late DLL of this native mod must not be loaded; empty when the mod is loadable.
std::string unloadable_why(const Mod& m) {
    if (!m.late_block.empty()) return m.late_block;
    if (m.state != St::Pending) return "native mod " + m.key + " is " + st_name(m.state) + (m.reason.empty() ? "" : " (" + m.reason + ")");
    return {};
}

// The proxy's KILN_CHAIN_LATE entries, in its list order.
void collect_late() {
    g_late_collected = true;
    g_late.clear();
    const KilnBootInfo& bi = boot_info();
    for (uint32_t i = 0; i < bi.chain_count; ++i) {
        const KilnChainEntry& e = bi.chain[i];
        if (e.status != KILN_CHAIN_LATE) continue;
        LateDll l;
        l.row.chain_index = i;
        l.row.path = std::string(sv(e.path));
        l.row.source = e.source < 3 ? kChainSources[e.source] : "chain";
        l.row.order = static_cast<int>(g_late.size()) + 1;
        l.canon = final_path(fs::path(to_wide(l.row.path)));
        g_late.push_back(std::move(l));
    }
}

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    const uint32_t kind = image().side == KILN_SIDE_CLIENT ? KILN_WORLD_CLIENT : KILN_WORLD_SERVER;
    if (ev->event != KILN_WORLD_STARTED || ev->kind != kind) return;
    if (g_world_ran.exchange(true)) return;
    run_phase(KILN_NATIVE_PHASE_WORLD);
}

}  // namespace

void discover(bool verified) {
    std::lock_guard lock(g_mutex);
    g_verified = verified;
    collect_late();
    const auto& prof = profile::state();
    const auto user = read_user_state();
    for (const auto& e : prof.mods[KILN_PROFILE_KIND_NATIVE]) add_candidate(to_wide(e.path), "profile", &e, user);
    if (profile::dropins(KILN_PROFILE_KIND_NATIVE)) {
        std::error_code ec;
        std::vector<fs::path> dirs;
        const fs::path root = paths().kiln / L"native";
        if (fs::is_directory(root, ec))
            for (auto& d : fs::directory_iterator(root, ec))
                if (d.is_directory(ec) && fs::exists(d.path() / L"native.json", ec)) dirs.push_back(d.path());
        std::sort(dirs.begin(), dirs.end());
        for (const auto& d : dirs) add_candidate(d, "dropin", nullptr, user);
    }
    resolve();
    int pending[4] = {};
    for (const Mod& m : g_mods) {
        if (!m.id.empty()) {
            reload_engine().register_mod(m.id, m.reload);
            if (m.state == St::Loaded) {
                uint32_t mods = 0;
                uint64_t bytes = 0;
                for (const Dll& d : m.dlls) {
                    if (d.module) {
                        ++mods;
                        bytes += module_image_bytes(d.module);
                    }
                }
                reload_engine().note_non_reloadable_loaded(m.id, m.owner, mods, bytes);
            }
        }
        if (m.state == St::Pending) ++pending[m.phase];
        else if (m.state == St::Failed) KLOG_E("native mod %s not loaded: %s", m.key.c_str(), m.reason.c_str());
        else if (m.state == St::Loaded) KLOG_I("native mod %s %s: loaded by the proxy (phase dllmain)", m.id.c_str(), m.version.c_str());
        else KLOG_I("native mod %s %s: %s", m.key.c_str(), st_name(m.state), m.reason.c_str());
    }
    if (!g_mods.empty())
        KLOG_I("native: %zu mod(s) found (policy %s): %d early, %d boot, %d world to load", g_mods.size(),
               native_policy_name(config().native_policy), pending[1], pending[2], pending[3]);
    g_last_phase = "dllmain";
    write_state();
}

// native-defer:begin
bool ordered_after(const Mod& m, const Mod& d) {
    if (d.phase > m.phase) return false;
    const auto has = [](const auto& ids, const auto& id) { return std::find(ids.begin(), ids.end(), id) != ids.end(); };
    return has(m.needs, d.id) || (d.phase == m.phase && (has(m.after, d.id) || has(d.before, m.id)));
}

// Exact package-relative companion paths only. Do not scan folders or follow a path outside this package.
bool package_module(const Mod& m, const compat::Matcher& subject) {
    if (subject.kind != compat::Matcher::Kind::Module || subject.value.find_first_of("*?\\:") != std::string::npos) return false;
    const fs::path relative = to_wide(subject.value);
    if (!relative.has_parent_path() || relative.has_root_path()) return false;
    for (const auto& part : relative) if (part == L"..") return false;
    std::error_code ec;
    const fs::path file = fs::path(to_wide(m.folder)) / relative;
    if (!fs::is_regular_file(file, ec)) return false;
    const auto within = fs::relative(file, fs::path(to_wide(m.folder)), ec);
    if (ec || within.empty() || within.has_root_path()) return false;
    for (const auto& part : within) if (part == L"..") return false;
    return true;
}

// The same load_mod path as each normal phase. Waiting and deferred loads run off the game thread.
DWORD WINAPI deferred_main(void*) {
    for (;;) {
        bool waiting = false, changed = false;
        {
            std::unique_lock lock(g_mutex);
            for (uint32_t phase = KILN_NATIVE_PHASE_EARLY; phase <= KILN_NATIVE_PHASE_WORLD; ++phase) {
                for (Mod* m : g_order[phase]) {
                    if (m->state != St::Pending || m->loading || !m->phase_reached || !m->wait_rule) continue;
                    const auto decision = g_first_pass.decision(m->wait_rule->max_wait_ms);
                    if (decision == first_pass::Decision::Wait || std::any_of(g_mods.begin(), g_mods.end(), [&](const Mod& d) {
                        return d.state == St::Pending && d.wait_rule && ordered_after(*m, d);
                    })) { waiting = true; continue; }
                    if (decision == first_pass::Decision::Cancel) {
                        fail(*m, St::Skipped, "Shroudtopia is stopping; native startup canceled");
                        changed = true;
                        continue;
                    }
                    const auto started = g_first_pass.started();
                    const auto elapsed = started ? GetTickCount64() - started : 0;
                    if (decision == first_pass::Decision::Timeout)
                        KLOG_W("native %s: Shroudtopia's first pass did not finish within %u ms; starting anyway", m->id.c_str(),
                               m->wait_rule->max_wait_ms);
                    lock.unlock();
                    load_mod(*m, phase);
                    lock.lock();
                    if (m->state == St::Loaded)
                        KLOG_I("native %s started %s, %llu ms", m->id.c_str(),
                               decision == first_pass::Decision::Complete ? "after Shroudtopia's first pass" :
                               decision == first_pass::Decision::Timeout ? "after the Shroudtopia wait timed out" :
                               "without a Shroudtopia host wait", static_cast<unsigned long long>(elapsed));
                    changed = true;
                }
            }
            if (changed) write_state();
            if (!waiting) { g_defer_worker = false; return 0; }
        }
        Sleep(25);  // no native loader lock while the host is running its pass
    }
}
// native-defer:end

void run_early() {
    compat::Facts facts;
    const auto rules = compat::native_wait_rules(&facts);
    if (rules.empty()) { run_phase(KILN_NATIVE_PHASE_EARLY); return; }
    std::error_code ec;
    bool host = config().plugins && (g_verified || config().unverified_allowed) &&
                fs::is_regular_file(paths().plugins / L"kiln-shroudtopia.dll", ec);
    if (!host && config().plugins && (g_verified || config().unverified_allowed)) {
        for (const auto& e : profile::state().mods[KILN_PROFILE_KIND_PLUGIN])
            if (e.enabled && lower(to_wide(e.path)).ends_with(L"\\kiln-shroudtopia.dll")) host = true;
    }
    if (host && !kshroud::own_loader_in_process(paths().game, [](const std::string& s) { KLOG_W("native: %s", s.c_str()); }).empty())
        host = false;
    {
        std::lock_guard lock(g_mutex);
        bool channel = false;
        for (Mod& m : g_mods) {
            if (m.state != St::Pending || m.phase == KILN_NATIVE_PHASE_DLLMAIN) continue;
            compat::Facts own;
            own.mods.push_back("native:" + m.id);
            for (const auto& d : m.dlls) own.modules.push_back(u8(fs::path(to_wide(d.file)).filename()));
            for (const auto& rule : rules)
                if (package_module(m, rule.subject)) own.modules.push_back(rule.subject.value);
            const auto* rule = compat::native_defer_rule(rules, facts, own, host);
            if (!rule) continue;
            if (!channel && !(channel = g_first_pass.open(true))) {
                KLOG_W("native %s: cannot create the Shroudtopia first-pass wait; starting in its normal phase", m.id.c_str());
                continue;
            }
            m.wait_rule = *rule;
            m.notes.push_back("waits for Shroudtopia's first pass (" + rule->target.value.substr(12) + " is on)");
            KLOG_I("native %s %s", m.id.c_str(), m.notes.back().c_str());
        }
        // Keep declared load dependencies when their predecessor waits, including across later phases.
        bool changed;
        do {
            changed = false;
            for (Mod& m : g_mods) {
                if (m.state != St::Pending || m.wait_rule || m.phase == KILN_NATIVE_PHASE_DLLMAIN) continue;
                for (const Mod& d : g_mods) {
                    if (!d.wait_rule || !ordered_after(m, d)) continue;
                    m.wait_rule = d.wait_rule;
                    m.notes.push_back("waits for native " + d.id + " after Shroudtopia's first pass");
                    KLOG_I("native %s %s", m.id.c_str(), m.notes.back().c_str());
                    changed = true;
                    break;
                }
            }
        } while (changed);
        // The native ABI keeps init on its phase thread. A connected successor may have init too.
        if (std::any_of(g_mods.begin(), g_mods.end(), [](const Mod& m) { return m.wait_rule && !m.init.empty(); })) {
            KLOG_W("native: cannot wait for Shroudtopia without moving a native init off its phase thread; using normal phases");
            for (Mod& m : g_mods) {
                if (!m.wait_rule) continue;
                m.wait_rule.reset();
                m.notes.pop_back();
            }
        }
    }
    run_phase(KILN_NATIVE_PHASE_EARLY);
    start_deferred();  // watch the host as soon as it starts, even if another plugin callback blocks
}

void start_deferred() {
    std::unique_lock lock(g_mutex);
    if (g_defer_worker) return;
    bool any = false;
    for (const Mod& m : g_mods) any |= m.state == St::Pending && m.phase_reached && m.wait_rule.has_value();
    if (!any) return;
    g_defer_worker = true;
    HANDLE worker = CreateThread(nullptr, 0, &deferred_main, nullptr, 0, nullptr);
    if (worker) { CloseHandle(worker); return; }
    KLOG_W("native: cannot start the Shroudtopia wait worker; starting the waiting natives now");
    g_first_pass.bypass();
    lock.unlock();
    deferred_main(nullptr);
}

void plugins_ready() {
    {
        std::lock_guard lock(g_mutex);
        g_defer_ready = true;
        g_first_pass.absent();  // every on_ready returned; an absent/failed/idle host cannot start a pass
        report_failed_hosts();  // every plugin had its turn: a host that failed so far has no one to stand in
    }
    start_deferred();
}

void run_late() {
    std::unique_lock lock(g_mutex);
    if (g_late_ran) return;
    g_late_ran = true;
    if (!g_late_collected) collect_late();  // safe idle before discover() (the game image cannot be parsed)
    if (g_late.empty()) return;
    KLOG_I("native: loading %zu chain DLL(s) named in kiln/chain.ini [late], after the plugins", g_late.size());
    for (LateDll& l : g_late) {
        const fs::path path = to_wide(l.row.path);
        std::error_code ec;
        // Its native mod is disabled, on the wrong side, refused by the policy or failed a check: the DLL stays out.
        if (const std::string why = l.owner ? unloadable_why(*l.owner) : std::string(); !why.empty()) {
            l.row.status = "skipped";
            l.row.note = why + "; chain.ini [late] does not load its DLL";
            KLOG_W("late: %s is not loaded: %s", l.row.path.c_str(), l.row.note.c_str());
            continue;
        }
        if (!fs::is_regular_file(path, ec)) {
            l.row.status = "missing";
            KLOG_W("late: %s is gone since the proxy checked it; not loaded", l.row.path.c_str());
            continue;
        }
        if (g_loaded_paths.count(l.canon)) {
            l.row.status = "duplicate";
            KLOG_I("late: %s was loaded already (as a native mod DLL)", l.row.path.c_str());
            continue;
        }
        if (HMODULE have = module_in_process(path, l.canon)) {
            // dinput8-chain.ini: EMF's loader (when chained) starts those DLLs itself, before the gate. [late] moved nothing.
            l.module = have;
            l.row.status = kLateAlreadyLoaded;
            l.row.note = "another loader started it before the late phase; chain.ini [late] had no effect";
            KLOG_W("late: %s was already loaded when the late phase ran: %s", l.row.path.c_str(), l.row.note.c_str());
            continue;
        }
        // a dllmain native mod whose DLL is loaded here: the same start as load_mod's (the crash guard)
        std::optional<start_guard::Start> start;
        if (l.owner) start.emplace(start_subject(*l.owner));
        if (start && start->skip()) {
            l.crash_skipped = true;
            l.row.status = "skipped";
            l.row.note = start->reason();
            KLOG_W("late: %s is not loaded: %s", l.row.path.c_str(), l.row.note.c_str());
            continue;
        }
        // its name in kiln.log and progress.json first: a DLL that ends the game in its start leaves nothing else behind
        KLOG_I("late: loading %s (if the log ends here, the game ended while this DLL started)", l.row.path.c_str());
        progress_state::late_dll(u8(path.filename()));
        log::settle(1000);
        const double t0 = now_ms();
        DWORD error = 0;
        HMODULE h = guarded_load(path.c_str(), &error);
        l.row.ms = now_ms() - t0;
        progress_state::late_dll({});
        if (!h) {
            l.row.status = "failed";
            l.row.error = static_cast<int32_t>(error);
            KLOG_W("late: %s failed to load (error %lu%s)", l.row.path.c_str(), error,
                   error == ERROR_DLL_INIT_FAILED ? ": its DllMain failed" : "");
            continue;
        }
        l.module = h;
        l.row.status = "loaded";
        g_loaded_paths.insert(l.canon);
        if (const std::string swap = swap_warning(path, l.row.path, l.canon, h); !swap.empty())
            ::kiln::log::write(KILN_LOG_WARN, "kiln", swap);  // longer than writef's buffer can be
        else
            KLOG_I("late: %s loaded at %p (%.1f ms)", l.row.path.c_str(), static_cast<void*>(h), l.row.ms);
    }
    // A dllmain native mod whose DLL was late finishes here.
    for (Mod& m : g_mods) {
        if (m.state != St::Pending || m.phase != KILN_NATIVE_PHASE_DLLMAIN) continue;
        bool any = false;
        std::string skipped;  // the crash guard's words
        std::string bad;
        for (Dll& d : m.dlls) {
            if (d.late_canon.empty()) continue;
            any = true;
            const auto it = std::find_if(g_late.begin(), g_late.end(), [&](const LateDll& l) { return l.canon == d.late_canon; });
            if (it == g_late.end()) {
                d.status = "failed";
                if (bad.empty()) bad = d.file + ": not handed to the late phase";
                continue;
            }
            if (it->crash_skipped) skipped = it->row.note;
            const bool already = it->row.status == kLateAlreadyLoaded;
            d.status = already ? "duplicate" : it->row.status;
            d.error = it->row.error;
            d.ms = it->row.ms;
            d.module = it->module;
            if (already) m.notes.push_back("chain.ini [late] had no effect on " + d.file + ": another loader started its DLL first");
            if (it->row.status != "loaded" && it->row.status != "duplicate" && !already && bad.empty())
                bad = d.file + ": " + it->row.status + (it->row.error ? " (error " + std::to_string(it->row.error) + ")" : "");
        }
        if (!any) continue;
        m.reason.clear();
        if (!skipped.empty()) {
            m.crash_skipped = true;
            fail(m, St::Skipped, skipped);
        } else if (!bad.empty()) {
            fail(m, St::Failed, "the late phase did not load it: " + bad);
            KLOG_E("native mod %s %s failed: %s", m.id.c_str(), m.version.c_str(), m.reason.c_str());
        } else {
            m.state = St::Loaded;
            m.load_index = g_next_index++;
            uint32_t mods = 0;
            uint64_t bytes = 0;
            for (const Dll& d : m.dlls) {
                if (d.module) {
                    ++mods;
                    bytes += module_image_bytes(d.module);
                }
            }
            if (!m.id.empty()) reload_engine().note_non_reloadable_loaded(m.id, m.owner, mods, bytes);
            KLOG_I("native mod %s %s loaded (phase dllmain, deferred to the late phase by chain.ini [late])", m.id.c_str(),
                   m.version.c_str());
        }
    }
    write_state();
    const auto then = std::exchange(g_after_late, nullptr);
    void* const user = g_after_late_user;
    lock.unlock();
    if (then) then(user);
}

bool after_late(void (*fn)(void*), void* user) {
    std::lock_guard lock(g_mutex);
    if (!fn || g_late_ran || g_late.empty()) return false;
    g_after_late = fn;
    g_after_late_user = user;
    return true;
}

bool loaded_by_proxy(const std::string& mod_id) {
    std::lock_guard lock(g_mutex);
    for (const Mod& m : g_mods)
        if (m.id == mod_id && m.proxy_loaded) return true;
    return false;
}

std::string dllmain_mod_of(size_t index) {
    std::lock_guard lock(g_mutex);
    const KilnBootInfo& bi = boot_info();
    if (index >= bi.chain_count || bi.chain[index].source != KILN_CHAIN_SOURCE_PROFILE) return {};
    const std::wstring path = lower(to_wide(sv(bi.chain[index].path)));
    for (const Mod& m : g_mods) {
        if (m.phase != KILN_NATIVE_PHASE_DLLMAIN || m.id.empty()) continue;
        for (const Dll& d : m.dlls) {
            std::string f = d.file;
            std::replace(f.begin(), f.end(), '/', '\\');
            if (final_path(fs::path(to_wide(m.folder)) / to_wide(f)) == path) return m.id;
        }
    }
    return {};
}

std::vector<LateRow> late_rows() {
    std::lock_guard lock(g_mutex);
    std::vector<LateRow> out;
    for (const LateDll& l : g_late) out.push_back(l.row);
    return out;
}

void run_boot() {
    {
        std::lock_guard lock(g_mutex);
        g_hooks = hooks_enabled();
        for (const Mod& m : g_mods) declare_gate(m);  // the early phase's mods: kiln.gate runs by now
    }
    run_phase(KILN_NATIVE_PHASE_BOOT);
}

void arm_world(bool hooks) {
    std::lock_guard lock(g_mutex);
    g_hooks = hooks;
    bool any = false;
    for (Mod* m : g_order[KILN_NATIVE_PHASE_WORLD]) any |= m->state == St::Pending;
    if (!any) return;
    if (!hooks) {
        for (Mod* m : g_order[KILN_NATIVE_PHASE_WORLD])
            if (m->state == St::Pending) fail(*m, St::Skipped, "phase world needs hooks (this start is in safe idle)");
        write_state();
        return;
    }
    KilnHandle h = 0;
    const KilnOwner owner = reg::owner_create("native-loader");
    if (tick::subscribe_world(owner, &on_world, nullptr, &h) != KILN_OK) {
        for (Mod* m : g_order[KILN_NATIVE_PHASE_WORLD])
            if (m->state == St::Pending) fail(*m, St::Skipped, "no world events on this build (phase world)");
        write_state();
        return;
    }
    KLOG_I("native: phase world armed (first %s world start)", image().side == KILN_SIDE_CLIENT ? "client" : "server");
}

Summary summary() {
    std::lock_guard lock(g_mutex);
    Summary s;
    for (const Mod& m : g_mods) {
        if (m.state == St::Loaded) ++s.loaded;
        else if (m.state == St::Failed) ++s.failed;
        else if (m.state == St::Pending) ++s.pending;
    }
    return s;
}

KilnResult engine_host(std::string_view engine, KilnEngineHostInfo* out) {
    if (out && out->size < sizeof(KilnEngineHostInfo)) return KILN_ERR_INVALID_ARGUMENT;
    if (engine.empty()) return KILN_ERR_NOT_FOUND;
    std::lock_guard lock(g_mutex);
    const auto it = g_engine_hosts.find(std::string(engine));
    if (it == g_engine_hosts.end()) return KILN_ERR_NOT_FOUND;
    const Mod* m = it->second;
    if (m->state != St::Pending && m->state != St::Loaded) return KILN_ERR_NOT_FOUND;  // it failed to start
    if (out) {
        out->phase = m->phase;
        out->id = kstr(m->id);
        out->name = kstr(m->name.empty() ? m->id : m->name);
    }
    return KILN_OK;
}

namespace {

KilnResult KILN_CALL nr_count(uint32_t* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    try {
        *out = reload_engine().mod_count();
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL nr_get(uint32_t index, KilnNativeReloadInfo* out) {
    if (!out || out->size < sizeof(KilnNativeReloadInfo)) return KILN_ERR_INVALID_ARGUMENT;
    try {
        native_reload::ModStatus st;
        if (!reload_engine().get_status(index, &st)) return KILN_ERR_NOT_FOUND;
        return reload_engine().fill_info(st, out) ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL nr_find(KilnStr id, KilnNativeReloadInfo* out) {
    if (!id.ptr || id.len == 0 || !out || out->size < sizeof(KilnNativeReloadInfo)) return KILN_ERR_INVALID_ARGUMENT;
    try {
        native_reload::ModStatus st;
        if (!reload_engine().find_status(sv(id), &st)) return KILN_ERR_NOT_FOUND;
        return reload_engine().fill_info(st, out) ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL nr_reload(KilnStr id, int32_t* out_result, char* answer, size_t answer_cap, size_t* out_len) {
    if (!id.ptr || id.len == 0) return KILN_ERR_INVALID_ARGUMENT;
    try {
        std::string msg;
        int32_t rc = KILN_NATIVE_RELOAD_BUSY;
        if (tick::typed_install_pre()) rc = reload_engine().reload(sv(id), &msg);
        else msg = "reload busy: request it at server Pre or joined client Pre";
        if (out_result) *out_result = rc;
        if (out_len) *out_len = msg.size();
        if (answer && answer_cap > 0) {
            const size_t n = std::min(answer_cap - 1, msg.size());
            if (n) std::memcpy(answer, msg.data(), n);
            answer[n] = '\0';
        }
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

void write_hotload_status(const fs::path& folder, int32_t rc, const std::string& answer) {
    std::string line;
    if (rc == KILN_NATIVE_RELOAD_OK) line = "ok: " + answer + "\n";
    else line = std::string("refused (") + reload_result_name(rc) + "): " + answer + "\n";
    queue_report(folder / L"hotload.status", std::move(line));
}

uint32_t KILN_CALL nr_poll_triggers(void) {
    try {
        if (!tick::typed_install_pre() || !reload_engine().has_reloadable_mods()) return 0;
        std::vector<std::pair<std::string, fs::path>> targets;
        {
            std::lock_guard lock(g_mutex);
            for (const Mod& m : g_mods)
                if (m.reload && m.state == St::Loaded && !m.id.empty() && !m.folder.empty())
                    targets.emplace_back(m.id, fs::path(to_wide(m.folder)));
        }
        uint32_t processed = 0;
        for (const auto& [id, folder] : targets) {
            const fs::path trigger = folder / L"reload";
            const DWORD attrs = GetFileAttributesW(trigger.c_str());
            if (attrs == INVALID_FILE_ATTRIBUTES || (attrs & FILE_ATTRIBUTE_DIRECTORY)) continue;
            if (!DeleteFileW(trigger.c_str())) continue;  // only the poller that claimed it can reload
            std::string answer;
            const int32_t rc = reload_engine().reload(id, &answer);
            write_hotload_status(folder, rc, answer);
            ++processed;
        }
        return processed;
    } catch (...) {
        return 0;
    }
}

KilnResult KILN_CALL nr_trigger_folder(uint32_t index, KilnStr* folder) {
    if (!folder) return KILN_ERR_INVALID_ARGUMENT;
    *folder = {};
    try {
        native_reload::ModStatus st;
        if (!reload_engine().get_status(index, &st) || !st.reload_enabled) return KILN_ERR_NOT_FOUND;
        std::lock_guard lock(g_mutex);
        const Mod* m = any_by_id(st.id);
        if (!m || !m->reload || m->folder.empty() || (m->state != St::Pending && m->state != St::Loaded))
            return KILN_ERR_NOT_FOUND;
        *folder = kstr(m->folder);
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

const KilnNativeReloadApi kReloadTable = {
    {sizeof(KilnNativeReloadApi), KILN_NATIVE_RELOAD_VERSION},
    &nr_count,
    &nr_get,
    &nr_find,
    &nr_reload,
    &nr_poll_triggers,
    &nr_trigger_folder,
};

}  // namespace

const KilnNativeReloadApi* reload_table() { return &kReloadTable; }

}  // namespace kiln::native_mods
