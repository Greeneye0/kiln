// SPDX-License-Identifier: MIT
// Early plugins: Kiln plugins (<game>/kiln/plugins/kiln-*.dll) that also export `kiln_plugin_early` run right after the
// native mods of phase "early": before sigdb and game hooks, on starts where the build policy allows mods. For work that
// must finish before the game reads its data files and needs no hooks, such as EML's pre-game asset patching
// (gpl/kiln-eml, docs/kiln/eml.md). dev.21: kiln.hooks v2 answers api->service() for them already (verified build or
// policy any; hooks::serve_early in boot.cpp), for plugins that hook game code while they initialise (kiln-shroudforge).
//
// Which DLLs: kiln-*.dll whose PE export directory defines "kiln_plugin_early" (checked through a read-only mapping,
// so other plugins are not loaded early). Not with kiln.json "plugins": false or an invalid profile. Play-once no-mods
// loads only Kiln's two game-data writers, kiln-eml and kiln-shroudforge, which put the clean game data back there
// (restore-only, no mod runs: early_plugins.h own_plugin_loads).
// Order: every early DLL is loaded first (file-name order), then every kiln_plugin_early, then every on_ready, so one
// early plugin can find another's exports in its kiln_plugin_early (GetModuleHandle + GetProcAddress) whatever the
// names. The same DLL is loaded again later as a normal plugin (kiln_plugin_main at the plugin step, when hooks are on).
// A fault or a result other than KILN_OK revokes the plugin's owner; the game goes on. Signature: KilnPluginMainFn.
#include "early_plugins.h"

#include <algorithm>
#include <atomic>
#include <cstring>
#include <ctime>
#include <filesystem>
#include <string>
#include <vector>

#include "api.h"
#include "config.h"
#include "guard.h"
#include "image.h"
#include "log.h"
#include "profile.h"
#include "progress.h"
#include "progress_file.h"  // module_name
#include "progress_state.h"
#include "registry.h"
#include "../../plugins/shroudforge/src/prepass_guard.h"

namespace kiln::early_plugins {
namespace {

constexpr char kExport[] = "kiln_plugin_early";

// Parse a bounded, read-only PE file view.
bool has_early_export(const std::filesystem::path& file) {
    HANDLE f = CreateFileW(file.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                           FILE_ATTRIBUTE_NORMAL, nullptr);
    if (f == INVALID_HANDLE_VALUE) return false;
    LARGE_INTEGER size{};
    bool found = false;
    if (GetFileSizeEx(f, &size) && size.QuadPart > 0 && size.QuadPart < (1ll << 31)) {
        if (HANDLE m = CreateFileMappingW(f, nullptr, PAGE_READONLY, 0, 0, nullptr)) {
            if (const auto* b = static_cast<const char*>(MapViewOfFile(m, FILE_MAP_READ, 0, 0, 0))) {
                found = exports_early(reinterpret_cast<const uint8_t*>(b), static_cast<size_t>(size.QuadPart));
                UnmapViewOfFile(b);
            }
            CloseHandle(m);
        }
    }
    CloseHandle(f);
    return found;
}

struct Early {
    std::string name;
    HMODULE module = nullptr;
    KilnPluginMainFn main = nullptr;
    KilnOwner owner = 0;
    KilnPluginInfo info{};
    bool ok = false;
    double ms = 0;  // kiln_plugin_early + on_ready (progress.json's parts)
};

void KILN_CALL run_ready(void* p) {
    auto* e = static_cast<Early*>(p);
    e->info.on_ready(e->info.user);
}

std::atomic<bool> g_prepass_settled{false};
HANDLE g_prepass_lock = INVALID_HANDLE_VALUE;

}  // namespace

bool prepass_settled() {
    return g_prepass_settled.load(std::memory_order_acquire);
}

// Settles any running or crashed background pre-start pass (kiln-prepass.exe) before any early plugin (including
// kiln-eml in kiln mode), safe-idle exit, plugins=false skip, or the game itself can open .kfc / .kfc_resources.
void settle_prepass() {
    static std::atomic<bool> once{false};
    if (once.exchange(true)) return;
    const auto game = paths().game;
    if (game.empty()) return;
    const bool server = image().side == KILN_SIDE_SERVER;
    const char* stem = server ? "enshrouded_server" : "enshrouded";
    const char* other_stem = server ? "enshrouded" : "enshrouded_server";

    std::error_code ec;
    const auto lock_path = game / ksf::prepass_guard::kLockRel;
    const auto state_path = game / ksf::prepass_guard::kStateRel;
    const bool lock_exists =
        std::filesystem::symlink_status(lock_path, ec).type() != std::filesystem::file_type::not_found;
    ec.clear();
    const bool state_exists =
        std::filesystem::symlink_status(state_path, ec).type() != std::filesystem::file_type::not_found;
    ec.clear();
    if (!lock_exists && !state_exists && !ksf::prepass_guard::has_unclean_artifacts(game, stem) &&
        !ksf::prepass_guard::has_unclean_artifacts(game, other_stem)) {
        g_prepass_settled.store(true, std::memory_order_release);
        return;
    }

    const auto canonical = std::filesystem::canonical(game, ec);
    const auto event_name =
        to_wide(ksf::prepass_guard::stop_event_name_utf8(to_utf8((ec ? game : canonical).wstring())));

    ksf::prepass_guard::Ops ops;
    ops.keep_lock = true;
    ops.try_acquire_lock_state = [&]() -> ksf::prepass_guard::LockState {
        if (g_prepass_lock != INVALID_HANDLE_VALUE) return ksf::prepass_guard::LockState::Acquired;
        const DWORD attrs = GetFileAttributesW(lock_path.c_str());
        if (attrs != INVALID_FILE_ATTRIBUTES && (attrs & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)))
            return ksf::prepass_guard::LockState::Unavailable;
        std::error_code dir_ec;
        std::filesystem::create_directories(lock_path.parent_path(), dir_ec);
        HANDLE h = CreateFileW(lock_path.c_str(), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                               nullptr, OPEN_ALWAYS, FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (h == INVALID_HANDLE_VALUE) {
            const DWORD err = GetLastError();
            return (err == ERROR_SHARING_VIOLATION || err == ERROR_LOCK_VIOLATION)
                       ? ksf::prepass_guard::LockState::Held
                       : ksf::prepass_guard::LockState::Unavailable;
        }
        BY_HANDLE_FILE_INFORMATION info{};
        OVERLAPPED ov{};
        if (!GetFileInformationByHandle(h, &info) ||
            (info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT))) {
            CloseHandle(h);
            return ksf::prepass_guard::LockState::Unavailable;
        }
        if (!LockFileEx(h, LOCKFILE_EXCLUSIVE_LOCK | LOCKFILE_FAIL_IMMEDIATELY, 0, MAXDWORD, MAXDWORD, &ov)) {
            const DWORD err = GetLastError();
            CloseHandle(h);
            return (err == ERROR_SHARING_VIOLATION || err == ERROR_LOCK_VIOLATION)
                       ? ksf::prepass_guard::LockState::Held
                       : ksf::prepass_guard::LockState::Unavailable;
        }
        g_prepass_lock = h;
        return ksf::prepass_guard::LockState::Acquired;
    };
    ops.release_lock = [&]() {
        if (g_prepass_lock != INVALID_HANDLE_VALUE) {
            OVERLAPPED ov{};
            UnlockFileEx(g_prepass_lock, 0, MAXDWORD, MAXDWORD, &ov);
            CloseHandle(g_prepass_lock);
            g_prepass_lock = INVALID_HANDLE_VALUE;
        }
    };
    ops.signal_stop = [&]() {
        if (HANDLE ev = OpenEventW(EVENT_MODIFY_STATE, FALSE, event_name.c_str())) {
            SetEvent(ev);
            CloseHandle(ev);
        }
    };
    ops.terminate_verified = [](uint32_t pid, uint64_t create_time) -> bool {
        if (pid == 0 || create_time == 0 || pid == GetCurrentProcessId()) return false;
        HANDLE proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_TERMINATE, FALSE, pid);
        if (!proc) return false;
        bool verified = true;
        FILETIME ct{}, et{}, kt{}, ut{};
        if (!GetProcessTimes(proc, &ct, &et, &kt, &ut)) {
            verified = false;
        } else {
            const uint64_t actual =
                (static_cast<uint64_t>(ct.dwHighDateTime) << 32) | static_cast<uint64_t>(ct.dwLowDateTime);
            if (actual != create_time) verified = false;
        }
        if (verified) {
            wchar_t img[32768]{};
            DWORD len = 32768;
            if (!QueryFullProcessImageNameW(proc, 0, img, &len)) {
                verified = false;
            } else {
                const auto file = std::filesystem::path(std::wstring(img, len)).filename().wstring();
                if (_wcsicmp(file.c_str(), L"kiln-prepass.exe") != 0) verified = false;
            }
        }
        const bool killed = verified && TerminateProcess(proc, 11) != 0;
        CloseHandle(proc);
        return killed;
    };
    ops.sleep_ms = [](uint32_t ms) { Sleep(ms); };
    ops.now_unix = []() -> int64_t { return static_cast<int64_t>(std::time(nullptr)); };
    ops.atomic_replace = [](const std::filesystem::path& src, const std::filesystem::path& dst) -> bool {
        return MoveFileExW(src.c_str(), dst.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) != 0;
    };

    const auto res = ksf::prepass_guard::settle(game, stem, ops);
    switch (res.kind) {
        case ksf::prepass_guard::SettleKind::Idle:
            break;
        case ksf::prepass_guard::SettleKind::FinishedBeforeStart:
            KLOG_I("ShroudForge pre-start pass: %s", res.detail.c_str());
            break;
        case ksf::prepass_guard::SettleKind::StoppedRunning:
        case ksf::prepass_guard::SettleKind::RepairedDead:
            KLOG_W("ShroudForge pre-start pass: %s%s", res.detail.c_str(),
                   res.repair.repaired ? " (repaired incomplete asset stage)" : "");
            break;
        case ksf::prepass_guard::SettleKind::TimedOut:
        case ksf::prepass_guard::SettleKind::Error:
            KLOG_E("ShroudForge pre-start pass could not be settled safely (%s): stopping this start so the game "
                   "does not open half-written files",
                   res.detail.c_str());
            ExitProcess(ERROR_SHARING_VIOLATION);
    }
    g_prepass_settled.store(true, std::memory_order_release);
}

void run() {
    const auto& prof = profile::state();
    if (!config().plugins || prof.mode == KILN_PROFILE_INVALID) return;
    std::error_code ec;
    if (!std::filesystem::is_directory(paths().plugins, ec)) return;
    std::vector<std::filesystem::path> files;
    for (auto it = std::filesystem::directory_iterator(paths().plugins, ec);
         !ec && it != std::filesystem::directory_iterator(); it.increment(ec)) {
        const auto& e = *it;
        if (!e.is_regular_file(ec)) continue;
        std::wstring n = e.path().filename().wstring();
        CharLowerBuffW(n.data(), static_cast<DWORD>(n.size()));
        if (n.size() < 10 || n.rfind(L"kiln-", 0) != 0 || n.compare(n.size() - 4, 4, L".dll") != 0) continue;
        if (!own_plugin_loads(config().plugins, prof.mode, to_utf8(e.path().filename().wstring()), true)) continue;
        if (has_early_export(e.path())) files.push_back(e.path());
    }
    if (prof.mode == KILN_PROFILE_NO_MODS)
        KLOG_I("early plugins: play-once no-mods: no mods; of Kiln's own plugins only its game-data writers load "
               "(kiln-eml.dll, kiln-shroudforge.dll: %zu here), to put the clean game data back", files.size());
    if (files.empty()) return;
    std::sort(files.begin(), files.end());
    static std::vector<Early> early;  // lives for the process (on_ready and the plugins keep pointers into it)
    if (!early.empty()) return; // one boot per process; do not invalidate callback storage
    early.reserve(files.size());
    for (const auto& file : files) {
        Early e;
        e.name = to_utf8(file.filename().wstring());
        e.module = LoadLibraryExW(file.c_str(), nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        if (!e.module) {
            KLOG_E("early plugin %s: LoadLibrary failed (%lu)", e.name.c_str(), GetLastError());
            continue;
        }
        e.main = reinterpret_cast<KilnPluginMainFn>(GetProcAddress(e.module, kExport));
        if (!e.main) {
            KLOG_W("early plugin %s: no %s export after all; skipped", e.name.c_str(), kExport);
            FreeLibrary(e.module);
            continue;
        }
        early.push_back(std::move(e));
    }
    // EML must bind its API/profile roots before peer collectors (kiln-emf sorts before kiln-eml).
    // All DLLs are already loaded, so peers can still find exports independently of this initialization order.
    std::stable_sort(early.begin(), early.end(), [](const Early& a, const Early& b) {
        return provider_before(a.name, b.name);
    });
    // progress.json: the step's detail is the plugin that runs now, the count is the early plugins (the progress window's
    // text, an EML preparation's, replaces the detail while it shows: services/progress.cpp)
    uint64_t done = 0;
    for (auto& e : early) {
        progress_state::step("early-plugins", {}, progress_file::module_name(e.name), done++, early.size());
        const double t0 = now_ms();
        struct Took {
            Early& e;
            double t0;
            ~Took() { e.ms += now_ms() - t0; }
        } took{e, t0};
        e.owner = reg::owner_create("early:" + e.name);
        e.info.size = sizeof e.info;
        KilnResult rc = KILN_ERR_INTERNAL;
        unsigned long code = 0;
        if (!guard::plugin_main(e.main, api(), e.owner, &e.info, &rc, &code)) {
            KLOG_E("early plugin %s: %s faulted (0x%08lx); revoked", e.name.c_str(), kExport, code);
            reg::owner_revoke(e.owner);
            continue;
        }
        if (rc != KILN_OK) {
            if (rc == KILN_ERR_UNAVAILABLE)
                // UNAVAILABLE: nothing to do before the game starts (kiln-shroudlink has no EML mods to hand over, for
                // example). Such a plugin often logs nothing here; its plugin step runs later as usual.
                KLOG_I("early plugin %s: no early work this start; its plugin step runs later as usual", e.name.c_str());
            else
                KLOG_W("early plugin %s: %s returned %d; revoked", e.name.c_str(), kExport, rc);
            reg::owner_revoke(e.owner);
            continue;
        }
        // Copy bounded identity strings under the fault guard before logging plugin-owned pointers.
        if (e.info.size < offsetof(KilnPluginInfo, on_unload) || e.info.size > sizeof e.info) {
            KLOG_E("early plugin %s: invalid info size; revoked", e.name.c_str());
            reg::owner_revoke(e.owner);
            continue;
        }
        // As load_plugins: a long id or version is shortened for the log, one that cannot be read is refused.
        std::string id, version;
        bool shortened = false;
        if (!plugin_identity(e.info, &id, &version, &shortened)) {
            KLOG_E("early plugin %s: invalid identity (id or version unreadable); revoked", e.name.c_str());
            reg::owner_revoke(e.owner);
            continue;
        }
        if (shortened) KLOG_W("early plugin %s: the id or version was shortened for the log", e.name.c_str());
        e.ok = true;
        KLOG_I("early plugin %s: %s %s", e.name.c_str(), id.c_str(), version.c_str());
    }
    for (auto& e : early) {
        if (!e.ok || e.info.size < offsetof(KilnPluginInfo, on_ready) + sizeof(void*) || !e.info.on_ready) continue;
        progress_state::step("early-plugins", {}, progress_file::module_name(e.name));
        const double t0 = now_ms();
        unsigned long code = 0;
        if (!guard::task(&run_ready, &e, &code)) {
            KLOG_E("early plugin %s: on_ready faulted (0x%08lx); revoked", e.name.c_str(), code);
            e.ok = false;
            reg::owner_revoke(e.owner);
        }
        e.ms += now_ms() - t0;
    }
    for (const auto& e : early) progress_state::part(progress_file::module_name(e.name), static_cast<uint64_t>(e.ms));
    progress_state::step("early-plugins", {}, {}, early.size(), early.size());
    // The progress window (kiln.progress) of a plugin that did not end its task, or faulted: the game's own window is next.
    progress::close_all();
}

}  // namespace kiln::early_plugins

extern "C" KILN_EXPORT bool KILN_CALL kiln_prepass_settled() {
    return kiln::early_plugins::prepass_settled();
}
