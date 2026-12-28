// SPDX-License-Identifier: MIT
// gate: binder hosted (kiln-set's plugin: binds the services, SET mods' sub-owners and their widened settings bounds)
// gate: raw-function SET contract byte-anchor lookups (set/CombatXp.{is_set,level,ret}, set/Hit.{health_read,event_post,health_copy}); functions resolved via kiln.gate.functions
// kiln-set.dll: runs Shrouded Engine Tweaks (SET 0.2.0, MIT) Lua mods unchanged on Kiln, on dedicated servers and in
// the game. Mods load from <game>/shrouded_engine_tweaks/mods/<name>/init.lua, as with SET. The Lua runtime and API
// are SET's (lua_api.cpp, adapted); the game side is Kiln's services (game.cpp, admin.inl, hooks.cpp, lua_imgui.cpp).
// Kiln drives it: the server world's Pre tick runs Tick callbacks, its Post runs Observe handlers, the UI tick runs the
// mods in the game's menu, and the overlay frame runs Draw callbacks.
// When SET's own powrprof.dll runs in the process, kiln-set steps aside: the mods are SET's to run.
// Console: each <game>/kiln/control/set/*.lua file's lines run as Lua at the next tick, then the file is deleted (the
// overlay console's job in SET; kiln/control/*.cmd belongs to Kiln.Host).
#include <windows.h>

#include <algorithm>
#include <chrono>
#include <atomic>
#include <condition_variable>
#include <vector>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <map>
#include <memory>
#include <mutex>
#include <sstream>
#include <string>
#include <thread>

#include "game.h"
#include "coexist.h"
#include "console_file.h"
#include "contracts.h"
#include "hooks.h"
#include "kiln_api.h"
#include "level.h"
#include "lua_api.h"
#include "overlay.h"
#include "services/kiln_profile.h"
#include "services/kiln_ui.h"
#include "../../compat/game_functions_compat.h"
#include "../../compat/start_guard.h"
#include "game_functions/combat.g.h"
#include "game_functions/set.g.h"

namespace kset {
void bindHooks(const KilnApi* api, KilnOwner owner);
void bindUi(const KilnUiApi* ui);
}

namespace {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
std::filesystem::path g_game, g_control;
std::string g_aside;
std::atomic<bool> g_running{false};
bool g_initialized = false;
// Taken only when a re-check is due (a DLL has loaded), never on the steady-state frame/tick path.
std::mutex g_coexist_mx;
// A re-check is due (a DLL load, a list change, a failed look's retry) and no look has started for it yet. Set before
// the check lock is tried, so a caller that cannot take the lock (or finds a look running) loses no notification.
std::atomic<bool> g_look_wanted{false};
kset::LookWorker g_look;  // the re-checks run on its thread, never on the UI frame or the server step
kset::ModuleWatch g_modules;
kset::ConflictGate g_gate;  // a failed module inventory is retried; only a seen SET or 5 failures in a row step aside
// The console folder is checked at most every console_ms, by one thread at a time (the UI and the tick thread both
// drive it in a hosted game).
constexpr uint64_t console_ms = 500;
std::atomic<uint64_t> g_console_next{0};
std::atomic<bool> g_console_busy{false};

std::filesystem::path api_path(int32_t kind) {
    char buf[1024];
    size_t n = 0;
    if (g_api->path(kind, buf, sizeof buf, &n) != KILN_OK) return {};
    return std::filesystem::path(std::u8string(buf, buf + n));  // the core's paths are UTF-8
}

std::string u8(const std::filesystem::path& p) {
    const auto s = p.u8string();
    return std::string(s.begin(), s.end());
}

void log(int level, const std::string& s) { g_api->log(g_owner, level, KilnStr{s.data(), s.size()}); }

// ---- state/set.json (docs/kiln/launcher/contracts.md 5.9): what kiln-set did this start, as its sibling plugins write
// theirs. Written at on_ready and after every mod load (start, reload()), never per frame. ----
std::string json_str(const std::string& v) {
    std::string o = "\"";
    for (const unsigned char c : v) {
        switch (c) {
            case '"': o += "\\\""; break;
            case '\\': o += "\\\\"; break;
            case '\n': o += "\\n"; break;
            case '\r': o += "\\r"; break;
            case '\t': o += "\\t"; break;
            default:
                if (c < 0x20) {
                    char b[8];
                    std::snprintf(b, sizeof b, "\\u%04x", c);
                    o += b;
                } else {
                    o += static_cast<char>(c);
                }
        }
    }
    return o + "\"";
}

std::filesystem::path g_state;
std::string g_state_status = "idle", g_state_reason;
std::mutex g_state_mx;

// The folders with an init.lua, before the mods load (they show as pending until then).
std::vector<rt::ModReport> pending_mods(const std::filesystem::path& dir) {
    std::vector<rt::ModReport> out;
    std::error_code ec;
    if (!std::filesystem::is_directory(dir, ec)) return out;
    // increment(ec), as the runtime's modFolders: a range-for's ++ throws on a read error, out of on_ready
    for (std::filesystem::directory_iterator it(dir, ec), end; !ec && it != end; it.increment(ec)) {
        const auto& e = *it;
        const std::string name = u8(e.path().filename());
        std::error_code entry_ec;
        if (!e.is_directory(entry_ec) || name.empty() || name[0] == '.' || !std::filesystem::exists(e.path() / "init.lua", entry_ec)) continue;
        out.push_back({name, "pending", "", "", "", u8(e.path())});
        if (out.size() >= 1024) break;
    }
    std::sort(out.begin(), out.end(), [](const auto& a, const auto& b) { return a.name < b.name; });
    return out;
}

void write_state(const std::string& status, const std::string& reason, const std::vector<rt::ModReport>& mods) {
    std::lock_guard lock(g_state_mx);
    g_state_status = status;
    g_state_reason = reason;
    if (g_state.empty()) return;
    const auto unix_ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::system_clock::now().time_since_epoch()).count();
    std::string j = "{\n  \"format\": 1,\n  \"plugin\": \"kiln-set\",\n  \"version\": \"0.2.0\",\n";
    j += "  \"pid\": " + std::to_string(GetCurrentProcessId()) + ",\n";
    j += std::string("  \"side\": \"") + (g_api->side() == KILN_SIDE_SERVER ? "server" : "client") + "\",\n";
    j += "  \"status\": " + json_str(status) + ",\n";
    j += "  \"reason\": " + json_str(reason) + ",\n";
    j += std::string("  \"steppedAside\": ") + (status == "stepped-aside" ? "true" : "false") + ",\n";
    j += "  \"steppedAsideReason\": " + json_str(status == "stepped-aside" ? reason : std::string()) + ",\n";
    j += "  \"modsDir\": " + json_str(u8(g_game / "shrouded_engine_tweaks" / "mods")) + ",\n";
    j += "  \"updatedUnixMs\": " + std::to_string(unix_ms) + ",\n  \"mods\": [";
    for (size_t i = 0; i < mods.size(); ++i) {
        const auto& m = mods[i];
        j += i ? ",\n    {" : "\n    {";
        j += "\"id\": " + json_str(m.name) + ", \"name\": " + json_str(m.title.empty() ? m.name : m.title) +
             ", \"version\": " + json_str(m.version) + ", \"status\": " + json_str(m.status) + ", \"reason\": " + json_str(m.reason) +
             ", \"folder\": " + json_str(m.folder) + "}";
    }
    j += mods.empty() ? "]\n}\n" : "\n  ]\n}\n";
    std::error_code ec;
    std::filesystem::create_directories(g_state, ec);
    const auto file = g_state / "set.json";
    auto tmp = file;
    tmp += ".tmp";
    {
        std::ofstream f(tmp, std::ios::binary | std::ios::trunc);
        if (!f) return;
        f << j;
        if (!f) return;
    }
    std::filesystem::rename(tmp, file, ec);  // replaces the old file in one step
    if (ec) log(KILN_LOG_WARN, "kiln-set: cannot write " + u8(file) + ": " + ec.message());
}

// rt::setStartMark: Kiln's crash guard around one mod's init.lua.
std::shared_ptr<void> mark_start(const std::string& name, const std::filesystem::path& folder, std::string* skipped) {
    auto mark = std::make_shared<kcompat::StartGuard>(g_api, "set", name, name, kcompat::script_files(folder));
    *skipped = mark->reason();
    return mark;
}

// rt::onModsReported: after every mod load.
void on_mods_reported() {
    const auto mods = rt::modReports();
    // a mod folder with an init.lua, loaded or not ("skipped": none): "SET tools" in the game's menus (a mod added while the
    // game runs and loaded by reload() puts it there then; at start on_ready already did). A load that found none (every
    // SET mod removed while the game ran) takes it out again, as the next start would.
    if (std::any_of(mods.begin(), mods.end(), [](const auto& m) {
            return m.status == "loaded" || m.status == "failed" || kcompat::crash_skipped(m.reason);
        }))
        setui::modsInstalled();
    else
        setui::modsGone();
    const bool any_failed = std::any_of(mods.begin(), mods.end(), [](const auto& m) { return m.status == "failed"; });
    const size_t loaded = static_cast<size_t>(std::count_if(mods.begin(), mods.end(), [](const auto& m) { return m.status == "loaded"; }));
    write_state("running", any_failed ? std::to_string(loaded) + " of " + std::to_string(mods.size()) + " mods loaded; see the failed ones" : "", mods);
}

// SET's sink: an optional level marker byte, then the line. Kiln's log keeps the level.
// SET's debugLog diagnostics go to the file, not the private Lua console.
void ui_sink(const char* line) { log(KILN_LOG_INFO, std::string("[set] ") + line); }
void sink(const char* line) {
    const lv::Level l = lv::of(line);
    // LV_LOG lines (SET: set.log only) are plain lines in kiln.log.
    const char* text = l == lv::none && *line != LV_LOG[0] ? line : line + 1;
    if (*line != LV_LOG[0]) setui::line(text);
    log(l == lv::bad ? KILN_LOG_ERROR : l == lv::warn ? KILN_LOG_WARN : KILN_LOG_INFO, std::string("[set] ") + text);
}

// SET's own DLL in the process (the game imports POWRPROF.dll; SET ships as one in the game folder).
std::string set_in_process() { return kset::runtime_conflict(); }

// For the owner's report (kset::handle_read_probe): whether this process can be read through a handle to its own pid,
// as a Toolhelp snapshot needs. The SET check does not; logged at the first check and whenever it changes.
std::string g_probe;
bool g_probed = false;
void probe_handle_reads() {
    std::string now = kset::handle_read_probe();
    if (g_probed && now == g_probe) return;
    g_probed = true;
    g_probe = std::move(now);
    if (g_probe.empty())
        log(KILN_LOG_INFO, "kiln-set: diagnostic: this process can be read through a handle to its own pid (what a Toolhelp "
                           "module snapshot needs; the SET check reads the loader list instead)");
    else
        log(KILN_LOG_WARN, "kiln-set: diagnostic: this process cannot be read through a handle to its own pid: " + g_probe +
                               " (Toolhelp module snapshots and module scans through a process handle fail now; the SET check "
                               "reads the loader list and is not affected)");
}

// Runs on every server step and every client UI frame. The full module check (on_ready's) runs again only after a DLL
// load notification or a change of the loaded-module list (a 3 s PEB-list fingerprint, see kset::ModuleWatch): no
// steady-state lock or wineserver call, and no periodic full check. That check runs on g_look's thread: this path starts
// it and applies what it saw on a later frame or step (the mods run on in between, as they did while a DLL was loading).
bool may_run() {
    if (!g_running.load(std::memory_order_acquire)) return false;
    if (g_modules.due() || g_gate.retry_due()) g_look_wanted.store(true, std::memory_order_release);
    if (!g_look_wanted.load(std::memory_order_acquire) && !g_look.finished()) return true;
    // A reentrant call from a DLL initializer owns the loader lock that a look may be waiting for: never wait here.
    std::unique_lock lock(g_coexist_mx, std::try_to_lock);
    if (!lock.owns_lock()) return g_running.load(std::memory_order_acquire);  // the holder takes or starts the look
    if (!g_running.load()) return false;
    // A finished look first; a load since it started leaves g_look_wanted set, and the next look starts on a later call.
    std::optional<kset::Inspection> taken = g_look.take();
    if (!taken && g_look_wanted.load(std::memory_order_acquire) && !g_look.running()) {
        g_look_wanted.store(false, std::memory_order_release);
        if (g_look.start()) taken = g_look.take();  // at once only when looks run inline (host tests)
        else taken = kset::inspect_runtime();       // no thread for it: this look runs here, as before
    }
    if (!taken) return true;
    const kset::Inspection& seen = *taken;
    const int failed_before = g_gate.failures();
    g_aside = g_gate.judge(seen, GetTickCount64());
    probe_handle_reads();
    if (g_aside.empty() && g_gate.failures() == 1)
        log(KILN_LOG_WARN, "kiln-set: a check of the loaded modules failed once: " + seen.text + "; checking again (stepping aside only after " +
                               std::to_string(kset::ConflictGate::failures_to_step_aside) + " failed checks in a row)");
    if (seen.state == kset::Inventory::clean && failed_before)
        log(KILN_LOG_INFO, "kiln-set: the loaded modules were read again after " + std::to_string(failed_before) + " failed check(s): " +
                               std::to_string(seen.modules) + " modules, no SET runtime");
    if (g_aside.empty()) return true;
    g_running = false;
    setui::stop();
    log(KILN_LOG_WARN, "kiln-set steps aside: " + g_aside +
                           (g_gate.cannot_tell() ? "; it cannot tell whether SET's own runtime is loaded, so its SET mods stop until the game restarts" : ""));
    rt::gameClosing(true);  // the game runs on: what the mods changed in its resources goes back
    write_state("stepped-aside", g_aside, {});
    return false;
}

void poll_console() {
    std::error_code ec;
    const auto dir = g_control / "set";
    if (!std::filesystem::is_directory(dir, ec)) return;
    std::vector<std::filesystem::path> files;
    for (const auto& e : std::filesystem::directory_iterator(dir, ec))
        if (e.path().extension() == ".lua" && std::filesystem::is_regular_file(e.symlink_status(ec))) files.push_back(e.path());
    std::sort(files.begin(), files.end());
    for (const auto& cmd : files) {
        std::string text;
        if (!g_running || !kset::take_command(cmd, text, g_running)) break;  // do not overtake a file still being written
        std::istringstream ss(std::move(text));
        std::string line;
        while (g_running && std::getline(ss, line)) {
            while (!line.empty() && (line.back() == '\r' || line.back() == ' ')) line.pop_back();
            if (line.empty() || line.rfind("--", 0) == 0) continue;
            log(KILN_LOG_INFO, "[set] > " + line);
            rt::queue(line);
        }
    }
}

// The looks run on a thread of their own that stays for the next one: on a busy disk a look into a folder can take a
// second and more, and the server step or UI frame that asks for one would stand still for as long. What it finds runs
// at the next tick (rt::queue). Without a thread the caller looks, as before.
class ConsoleThread {
public:
    // At process exit the thread is gone: a DLL detach never waits for it (kset::LookWorker). on_unload calls stop().
    ~ConsoleThread() {
        if (thread_.joinable()) thread_.detach();
    }
    bool run_inline = false;  // host tests: each look on the caller's thread
    // A command can load the first mod even in a game that started without one. Until someone makes a folder
    // in kiln/control, no console worker or repeating directory scan is needed. Arm before testing for the folder.
    void watch_empty_start() {
        change_ = FindFirstChangeNotificationW(g_control.c_str(), FALSE, FILE_NOTIFY_CHANGE_DIR_NAME);
        if (change_ == INVALID_HANDLE_VALUE) return;  // no notifications here: use regular looks
        std::error_code ec;
        waiting_ = !std::filesystem::exists(g_control / "set", ec) && !ec;
    }
    void ask() {
        std::unique_lock lock(mu_);
        if (stop_ || !g_running) return;
        if (waiting_ && WaitForSingleObject(change_, 0) == WAIT_TIMEOUT) return;
        waiting_ = false;
        if (!run_inline) {
            asked_ = true;
            cv_.notify_all();
            if (thread_.joinable()) return;
            try {
                thread_ = std::thread([this] { run(); });
                return;
            } catch (...) {
                asked_ = false;
            }
        }
        lock.unlock();
        poll_console();
    }
    // Leave a stalled worker stopped as soon as it comes back. Kiln keeps the DLL mapped for the life of
    // the process. Its exit handler has three seconds for all work, including Lua shutdown.
    void stop() {
        std::unique_lock lock(mu_);
        if (change_ != INVALID_HANDLE_VALUE) {
            const HANDLE change = change_;
            change_ = INVALID_HANDLE_VALUE;
            waiting_ = false;
            lock.unlock();
            FindCloseChangeNotification(change);
            lock.lock();
        }
        if (!thread_.joinable()) return;
        stop_ = true;
        cv_.notify_all();
        if (!cv_.wait_for(lock, std::chrono::milliseconds(500), [this] { return done_; })) return;
        thread_.detach();  // run has released mu_ for the last time
        asked_ = stop_ = done_ = false;
    }

private:
    void run() {
        std::unique_lock lock(mu_);
        for (;;) {
            cv_.wait(lock, [this] { return asked_ || stop_; });
            if (stop_) {
                done_ = true;
                cv_.notify_all();
                return;
            }
            asked_ = false;
            lock.unlock();
            try {
                poll_console();
            } catch (...) {  // a folder that cannot be read now: the next look
            }
            lock.lock();
        }
    }
    std::mutex mu_;
    HANDLE change_ = INVALID_HANDLE_VALUE;
    bool waiting_ = false;
    std::condition_variable cv_;
    bool asked_ = false, stop_ = false, done_ = false;
    std::thread thread_;
};
ConsoleThread g_console;

void maybe_poll_console() {
    const uint64_t now = GetTickCount64();
    uint64_t next = g_console_next.load(std::memory_order_relaxed);
    if (now < next) return;
    if (g_console_busy.exchange(true, std::memory_order_acquire)) return;
    struct Release { ~Release() { g_console_busy.store(false, std::memory_order_release); } } release;
    // Re-read under the busy guard: another caller may have completed a poll while we were acquiring it.
    if (now < g_console_next.load(std::memory_order_relaxed)) return;
    g_console_next.store(now + console_ms, std::memory_order_relaxed);
    g_console.ask();
}

void KILN_CALL on_pre(const KilnTickInfo*, void*) {
    rt::settleWrites();  // first, and also once kiln-set stepped aside on the UI thread
    if (!may_run()) return;
    maybe_poll_console();
    const uintptr_t w = g_api->server_world();
    if (w) rt::tick(w);
}

void KILN_CALL on_post(const KilnTickInfo*, void*) {
    if (!g_running.load()) return;
    const uintptr_t w = g_api->server_world();
    if (w) rt::afterTick(w);
}

void KILN_CALL on_world(const KilnWorldEvent* e, void*) {
    if (!g_running.load()) return;
    if (e && e->kind == KILN_WORLD_SERVER && e->event == KILN_WORLD_STOPPING) rt::worldLeft();
}

// Client only: the game's UI frame on the main thread (mods run here in the menu), and the overlay frame (Draw).
void KILN_CALL on_ui_tick(uint64_t, void*) {
    if (!may_run()) return;
    maybe_poll_console();
    rt::frame();
}

void KILN_CALL on_frame(const KilnUiFrame* f, void*) {
    if (!g_running.load()) return;
    setui::draw();
    rt::setOverlayOpen((f && f->menu_open) || setui::hasInput());  // the crash notice alone leaves mods their keys
    if (!rt::hasDraw()) return;
    if (rt::tryLockDraw()) rt::drawLocked();
}

void KILN_CALL on_ready(void*) {
    g_game = api_path(KILN_PATH_GAME);
    g_control = api_path(KILN_PATH_CONTROL);
    g_state = api_path(KILN_PATH_STATE);
    // A look of an earlier start (a plugin started again) says nothing about this one.
    g_look.wait();
    (void)g_look.take();
    g_look_wanted.store(false, std::memory_order_release);
    // Armed before the startup check, so a DLL loading in between is still re-checked.
    const bool notified = g_modules.arm();
    g_gate.reset();
    g_aside = g_gate.startup();
    probe_handle_reads();
    // A client start that runs no SET says so in the session marker, so a crash in it is not blamed on SET next time.
    const auto no_set = [] { if (g_api->side() == KILN_SIDE_CLIENT) setui::sessionOff(g_control); };
    if (!g_aside.empty()) {
        g_modules.disarm();
        no_set();
        log(KILN_LOG_WARN, "kiln-set steps aside: " + g_aside +
                               (g_gate.cannot_tell() ? "; it cannot tell whether SET's own runtime is loaded, so it runs no SET mods this start"
                                                     : "; its Lua mods are SET's to run"));
        write_state("stepped-aside", g_aside, {});
        return;
    }
    // play-once without mods and an invalid profile load no mod of any engine (the launcher places a profile's SET
    // mods in shrouded_engine_tweaks/mods, so an active profile needs nothing else here)
    if (const auto* prof = static_cast<const KilnProfileApi*>(
            g_api->service(KilnStr{KILN_PROFILE_SERVICE, sizeof(KILN_PROFILE_SERVICE) - 1}, 1))) {
        const uint32_t mode = prof->mode();
        if (mode == KILN_PROFILE_NO_MODS || mode == KILN_PROFILE_INVALID) {
            g_modules.disarm();
            no_set();
            const std::string why = mode == KILN_PROFILE_NO_MODS ? "play-once without mods" : "the profile is invalid";
            log(KILN_LOG_INFO, "kiln-set: no SET mods this start (" + why + ")");
            write_state("off", "no SET mods this start: " + why, {});
            return;
        }
    }
    const std::string missing = kset::bind(g_api);
    if (!missing.empty()) log(KILN_LOG_WARN, "kiln-set: unavailable here: " + missing + " (the matching Lua functions raise an error)");
    kset::bindHooks(g_api, g_owner);
    rt::setSystemsAvailable(kset::systemsReady());
    rt::bindKiln(g_api, g_owner);
    hk::setLog(&sink);
    const auto mods = g_game / "shrouded_engine_tweaks" / "mods";
    rt::configure(u8(mods), &sink);
    // SET-NOLIMITS: the SET mods' widened settings bounds, as their layers, before the registry's stage
    rt::keepSettingsBounds(g_api, u8(g_state / "settings-bounds.json"));
    rt::onModsReported(&on_mods_reported);
    rt::setStartMark(&mark_start);
    g_initialized = true;
    // what this game build's record qualifies (KilnApi.feature "qualified/<name>"; docs/kiln/set.md "Game builds")
    auto qualified = [](const char* q) { return g_api->feature && g_api->feature(KilnStr{q, std::strlen(q)}); };
    {  // GetGameBuild(): the exe's link time stamp, as SET reports it; tested: the record qualifies set.game_build
        const auto base = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
        IMAGE_DOS_HEADER dos{};
        IMAGE_NT_HEADERS64 nt{};
        SIZE_T copied = 0;
        if (ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<const void*>(base), &dos, sizeof dos, &copied) &&
            copied == sizeof dos && dos.e_magic == IMAGE_DOS_SIGNATURE && dos.e_lfanew >= sizeof dos &&
            dos.e_lfanew <= 0x100000 && base <= UINTPTR_MAX - static_cast<uintptr_t>(dos.e_lfanew) &&
            ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<const void*>(base + dos.e_lfanew), &nt, sizeof nt, &copied) &&
            copied == sizeof nt && nt.Signature == IMAGE_NT_SIGNATURE)
            rt::setGameBuild(nt.FileHeader.TimeDateStamp, qualified(kTestedBuildQualified));
    }
    {  // SET's rule catalog against this exe: an entry that fails is off (Features() says why), the rest keeps working.
       // Its functions and anchors are sigdb names (sigdb/symbols/server.d/set.json), resolved by the core for this build;
       // each anchor's live code must still be the file's (kiln.hooks code_state), as SET compared memory with its bytes.
        const KilnGateFunctionsApi* gf = kcompat::gf::bind(g_api);
        const contracts::Resolve resolve = [gf](const char* name) -> uintptr_t {
            if (!name) return 0;
            if (std::strcmp(name, "set/CombatXp") == 0) {
                if (const uintptr_t a = kiln::gate::functions::set::combatXp::address(gf)) return a;
            } else if (std::strcmp(name, "set/Hit") == 0) {
                if (const uintptr_t a = kiln::gate::functions::combat::applyHit::address(gf)) return a;
            } else if (const uintptr_t a = kcompat::gf::address_by_symbol(gf, name)) {
                return a;
            }
            uintptr_t a = 0;
            return g_api->symbol && g_api->symbol(KilnStr{name, std::strlen(name)}, &a) == KILN_OK ? a : 0;
        };
        const contracts::Live live = [](uintptr_t at, size_t size, std::string& err) { return hk::liveIsFile(at, size, err); };
        auto all = contracts::check(resolve, live, qualified, contracts::catalog());
        size_t ok = 0;
        for (const auto& c : all) {
            ok += c.fn != 0;
            if (c.fn) log(KILN_LOG_INFO, "[set] Catalog: " + c.name + " checked out");
            else log(KILN_LOG_INFO, "[set] Catalog: " + c.name + " off (" + c.why + ")");
        }
        log(KILN_LOG_INFO, "[set] Catalog: " + std::to_string(ok) + " of " + std::to_string(all.size()) + " targets checked out");
        contracts::setChecked(std::move(all));
    }
    KilnHandle h = 0;
    const KilnResult a = g_api->subscribe_tick(g_owner, KILN_TICK_PRE, &on_pre, nullptr, &h);
    const KilnResult b = g_api->subscribe_tick(g_owner, KILN_TICK_POST, &on_post, nullptr, &h);
    g_api->subscribe_world(g_owner, &on_world, nullptr, &h);
    const bool client = g_api->side() == KILN_SIDE_CLIENT;
    bool ui = false;
    // b-332: a SET mod is installed when a folder of the mods folder has an init.lua (what loadMods loads). Without one,
    // "SET tools" stays out of the game's menus and the session is no SET session (no SET crash notice next time).
    const bool installed = !pending_mods(mods).empty();
    if (client) {
        const auto* U = static_cast<const KilnUiApi*>(g_api->service(KilnStr{KILN_UI_SERVICE, sizeof(KILN_UI_SERVICE) - 1}, 1));
        const auto* UT = static_cast<const KilnUiTickApi*>(g_api->service(KilnStr{KILN_UI_TICK_SERVICE, sizeof(KILN_UI_TICK_SERVICE) - 1}, 1));
        if (U) {
            kset::bindUi(U);
            ui = U->subscribe_frame(g_owner, &on_frame, nullptr, &h) == KILN_OK;
            if (ui) {
                setui::configure(api_path(KILN_PATH_LOGS), g_control, &ui_sink);
                if (!installed) setui::sessionOff(g_control);
                setui::bind(U, g_owner);
                if (installed) setui::modsInstalled();
            }
        }
        if (UT) UT->subscribe(g_owner, &on_ui_tick, nullptr, &h);
    }
    rt::setFeature("overlay", ui, !client ? "Dedicated server: No overlay" : "kiln.ui is not running");
    std::error_code ec;
    const bool has_dir = std::filesystem::is_directory(mods, ec);
    if (!installed && a == KILN_OK && b == KILN_OK) g_console.watch_empty_start();
    g_running = a == KILN_OK && b == KILN_OK;
    if (!g_running) write_state("failed", "kiln-set could not subscribe to the game's ticks", {});
    else if (!has_dir) write_state("idle", "no shrouded_engine_tweaks/mods folder: no SET mods", {});
    else write_state("waiting", "", pending_mods(mods));
    log(g_running ? KILN_LOG_INFO : KILN_LOG_WARN,
        std::string("kiln-set 0.2.0 (SET Lua API) on the ") + (client ? "client" : "server") + ": mods in " + u8(mods) +
            (has_dir ? "" : " (folder missing: no SET mods)") + ", ticks " + (g_running ? "on" : "off") + ", overlay " +
            (ui ? "on" : "off") +
            (ui ? installed ? ", SET tools in the game's menus" : ", no SET mod installed: SET tools stay out of the game's menus until one loads" : "") +
            ", console " + u8(g_control / "set" / "*.lua") +
            (g_modules.fingerprinting()
                 ? (notified ? ", SET re-check on DLL load or module-list change" : ", SET re-check on module-list change (3 s)")
                 : (notified ? ", SET re-check on DLL load and every 3 s" : ", SET re-check every 3 s (no DLL-load notification)")) +
            "; " + std::to_string(g_gate.modules()) + " loaded modules read from the loader list, no SET runtime");
}

void KILN_CALL on_unload(void*) {
    g_running = false;
    g_modules.disarm();
    g_look.wait();  // no look may run in this plugin's code once it is unloaded
    g_console.stop();
    setui::stop();
    if (g_initialized) rt::gameClosing();
}
}  // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (!api || !info || api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    info->id = KilnStr{"kiln-set", 8};
    info->version = KilnStr{"0.2.0", 5};
    info->on_ready = &on_ready;
    info->on_unload = &on_unload;
    if (api->register_service) api->register_service(owner, KilnStr{"kiln.set.ui", 11}, setui::service());
    return KILN_OK;
}
