// SPDX-License-Identifier: MIT
// gate: binder saves (the world's save requests, save events and identity; the Gate's instance records ride its
// stagings, DESIGN 2.5, 8.1 G1b)
// gate: raw-function return-address anchors saves/RetAutosave, saves/RetShutdown, saves/RetPlayerLeave for caller classification
// kiln.saves: world save events, "save now" through the game's own request, and the world's identity.
// Engine evidence: docs/re/saves.md. Usage: docs/kiln/services/saves.md. Table: native/core/abi/services/kiln_saves.h.
//
// Three observe-only hooks (each calls the original first or last and never changes its arguments or result):
//  - requestServerSave(inst)        server thread: who asked (return address), whether the game accepted it
//  - save2WriteWorld(save2, user)   Save2Thread: the world file is complete (result byte, slot, GUID, revision); before
//                                   the original it waits (bounded) for Kiln.Saves' writer (stage_barrier.h)
//  - loadSavegameStep(out, inst)    server thread: the world finished loading (once, on the first result 0)
// The managed Kiln.Saves registers a pump; it is called synchronously for SAVING (inside the game's request, before
// the game snapshots the world in its next instance tick) and at the start of a step for everything else.
#include <windows.h>
#include "snapshot_stage.h"
#include "save_budget.h"
#include "terrain_note.h"
#include "stage_barrier.h"
#include "restore_transaction.h"
#include "kiln_boot_collector.hpp"
#include "new_world.h"
#include "io_stats.h"
#include "world_save_identity.h"
#include "loading_window.h"
#include "saves_loading_internal.h"
#include "furniture.h"
#include "../world/kiln_world_lifetime_internal.h"
#include <intrin.h>
#include <shlobj.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <deque>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <sstream>
#include <string>
#include <string_view>
#include <vector>

#include "kiln_api.h"
#include "nlohmann/json.hpp"
#include "game_functions/core.g.h"
#include "game_functions/saves.g.h"
#include "services/kiln_saves.h"
#include "services/kiln_log.h"
// the names of the core's two Kiln-internal Gate tables (only the names are used here)
#include "../../core/src/services/gate_net_abi.h"
#include "../../core/src/services/gate_save_abi.h"
#include "../../core/src/tickstats_internal.h"  // kiln.internal.tickstats (Kiln-internal, the core's own): the "saves" section

// The managed mirror (managed/services/Kiln.Saves/Native.cs) relies on these sizes.
static_assert(sizeof(KilnSaveEvent) == 88 && sizeof(KilnSavesStatus) == 128);
static_assert(sizeof(KilnSavesApi) == 72, "kiln.saves v1 with gate_table (0.2.0-dev.32): Native.cs TableV3");

namespace {

namespace gf = kiln::gate::functions;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
uintptr_t g_base = 0;

// ---- layout (sigdb saves.json) ----
struct Offsets {
    int64_t inst_save_block = 0, inst_save_sys = 0, inst_last_request = 0, inst_slot_valid = 0, inst_save2 = 0;
    int64_t ss_state = 0, ss_flags = 0;
    int64_t s2_result = 0, s2_guid = 0, s2_rev_rel = 0, s2_slot = 0;
    int64_t ss_retries = 0, ss_retry_limit = 0, container_buffer = 0;
} O;
bool g_can_retries = false, g_can_buffer = false;
bool g_can_request = false, g_can_write = false, g_can_load = false, g_can_reason = false, g_can_wait_jobs = false;
uintptr_t g_ret_autosave = 0, g_ret_shutdown = 0, g_ret_player_left = 0;
int64_t g_autosave_ns = 0;

struct SavesSubs {
    gf::Subscription request_before;
    gf::Subscription request_after;
    gf::Subscription write_before;
    gf::Subscription write_after;
    gf::Subscription load_observe;
    gf::Subscription load_before;
};
SavesSubs& subs() {
    static auto* s = new SavesSubs;
    return *s;
}

// ---- logging ----
void logv(int level, const char* fmt, va_list ap) {
    char buf[1024];
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    if (n < 0) return;
    g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(std::min(n, static_cast<int>(sizeof buf) - 1))});
}
void logf(int level, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    logv(level, fmt, ap);
    va_end(ap);
}

int64_t unix_ms() {
    using namespace std::chrono;
    return duration_cast<milliseconds>(system_clock::now().time_since_epoch()).count();
}
double mono_ms() {
    using namespace std::chrono;
    return duration<double, std::milli>(steady_clock::now().time_since_epoch()).count();
}

const char* reason_name(uint32_t r) {
    switch (r) {
        case KILN_SAVE_REASON_AUTOSAVE: return "autosave";
        case KILN_SAVE_REASON_SHUTDOWN: return "shutdown";
        case KILN_SAVE_REASON_PLAYER_LEFT: return "player left";
        case KILN_SAVE_REASON_REQUEST: return "request";
        case KILN_SAVE_REASON_BACKUP: return "backup";
        default: return "unknown";
    }
}

std::string guid_text(const uint8_t g[16]) {
    char b[40];
    std::snprintf(b, sizeof b, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g[3], g[2], g[1],
                  g[0], g[5], g[4], g[7], g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return b;
}
bool zero16(const uint8_t g[16]) {
    for (int i = 0; i < 16; ++i)
        if (g[i]) return false;
    return true;
}

// ---- game memory (guarded reads) ----
bool read_mem(uintptr_t addr, void* out, size_t n) {
    if (addr < 0x10000) return false;
    __try {
        std::memcpy(out, reinterpret_cast<const void*>(addr), n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
template <class T>
bool rd(uintptr_t addr, T* out) {
    return read_mem(addr, out, sizeof(T));
}
bool write_mem(uintptr_t addr, const void* data, size_t n) {
    if (addr < 0x10000) return false;
    __try {
        std::memcpy(reinterpret_cast<void*>(addr), data, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// ---- paths ----
std::filesystem::path u8p(const std::string& s) {
    return std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(s.data()), s.size()));
}
std::string u8s(const std::filesystem::path& p) {
    const std::u8string s = p.u8string();
    return std::string(reinterpret_cast<const char*>(s.data()), s.size());
}
std::string core_path(int kind) {
    char buf[1024];
    size_t n = 0;
    if (g_api->path(kind, buf, sizeof buf, &n) != KILN_OK) return {};
    return std::string(buf, n);
}

std::filesystem::path g_game, g_save_dir, g_data_root, g_backups;

std::filesystem::path find_save_dir() {
    std::filesystem::path dir = g_game / "savegame";
    try {
        std::ifstream cf(g_game / "enshrouded_server.json", std::ios::binary);
        if (cf) {
            std::stringstream ss;
            ss << cf.rdbuf();
            const auto cfg = nlohmann::json::parse(ss.str(), nullptr, false);
            if (cfg.is_object() && cfg.contains("saveDirectory") && cfg["saveDirectory"].is_string()) {
                std::filesystem::path d = u8p(cfg["saveDirectory"].get<std::string>());
                dir = d.is_absolute() ? d : g_game / d;
            }
        }
    } catch (...) {
    }
    return dir.lexically_normal();
}

using Header = kiln::saves::WorldFileHeader;
// "SV2C" world file header: +0x0C GUID, +0x1C revision, +0x20 UTC seconds (docs/re/saves.md).
bool read_header(const std::filesystem::path& f, Header* h) {
    std::ifstream in(f, std::ios::binary);
    uint8_t b[0x24]{};
    if (!in || !in.read(reinterpret_cast<char*>(b), sizeof b) || std::memcmp(b, "SV2C", 4) != 0) return false;
    std::memcpy(h->guid, b + 0x0C, 16);
    std::memcpy(&h->revision, b + 0x1C, 4);
    std::memcpy(&h->unix_s, b + 0x20, 4);
    return true;
}

// ---- a game client's save folders (docs/re/client.md; EMF docs/engine_parts/re_saves.md) ----
// A client keeps worlds in two backends; a slot id is (storage << 8) | (index + 1), storage 0 Local, 1 Steam:
//   Steam: <Steam>\userdata\<account id>\1203620\remote\world<index>.ksd (ISteamRemoteStorage)
//   Local: <Saved Games>\keen games\Enshrouded\default\world<index>.ksd
// Kiln only reads these files. Under Proton the Steam folder is the Linux one (STEAM_COMPAT_CLIENT_INSTALL_PATH, seen
// through Wine's Z: drive); on Windows it is HKCU\Software\Valve\Steam\SteamPath.
bool g_client = false;
std::filesystem::path g_local_dir;              // Local backend folder
std::vector<std::filesystem::path> g_steam_dirs;  // <Steam>\userdata\*\1203620\remote that exist

std::filesystem::path local_save_dir() {
    PWSTR p = nullptr;
    std::filesystem::path dir;
    if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_SavedGames, 0, nullptr, &p)) && p)
        dir = std::filesystem::path(p) / L"keen games" / L"Enshrouded" / L"default";
    CoTaskMemFree(p);
    return dir;
}

// The Proton install path and the registry can name the same account through different
// mounts. Count it once even before a new slot has a header. On error keep both candidates.
void deduplicate_steam_dirs(std::vector<std::filesystem::path>& dirs) {
    std::sort(dirs.begin(), dirs.end());
    std::vector<std::filesystem::path> distinct;
    for (const auto& dir : dirs) {
        if (std::none_of(distinct.begin(), distinct.end(), [&](const auto& other) {
                std::error_code ec;
                return dir == other || (std::filesystem::equivalent(dir, other, ec) && !ec);
            }))
            distinct.push_back(dir);
    }
    dirs.swap(distinct);
}

std::vector<std::filesystem::path> steam_remote_dirs() {
    std::vector<std::filesystem::path> roots, out;
    wchar_t buf[2048];
    DWORD n = GetEnvironmentVariableW(L"STEAM_COMPAT_CLIENT_INSTALL_PATH", buf, 2048);
    if (n > 0 && n < 2048) {
        std::wstring linux_path(buf, n);
        if (!linux_path.empty() && linux_path[0] == L'/') {
            for (wchar_t& c : linux_path) c = c == L'/' ? L'\\' : c;
            roots.emplace_back(L"Z:" + linux_path);
        } else {
            roots.emplace_back(linux_path);
        }
    }
    DWORD size = sizeof buf;
    if (RegGetValueW(HKEY_CURRENT_USER, L"Software\\Valve\\Steam", L"SteamPath", RRF_RT_REG_SZ, nullptr, buf, &size) ==
        ERROR_SUCCESS)
        roots.emplace_back(std::wstring(buf));
    std::error_code ec;
    for (const auto& r : roots)
        for (auto& e : std::filesystem::directory_iterator(r / L"userdata", ec))
            if (std::filesystem::is_directory(e.path() / L"1203620" / L"remote", ec))
                out.push_back((e.path() / L"1203620" / L"remote").lexically_normal());
    deduplicate_steam_dirs(out);
    return out;
}

// A different account can have a newer file in the same slot. Only a unique matching header identifies the folder.
std::filesystem::path steam_dir_for(const std::wstring& name, const uint8_t (&guid)[16], uint32_t rev, bool have) {
    if (g_steam_dirs.size() == 1) return g_steam_dirs.front();
    if (!have || zero16(guid)) return {};
    std::filesystem::path match;
    for (const auto& d : g_steam_dirs) {
        Header h;
        if (!read_header(d / name, &h) || !kiln::saves::matches_world(h, guid, rev)) continue;
        if (!match.empty()) return {};
        match = d;
    }
    return match;
}

std::filesystem::path world_file_for(uint16_t slot, const uint8_t (&guid)[16], uint32_t rev, bool have) {
    const unsigned lo = slot & 0xFFu;
    if (lo < 1 || lo > 10) return {};
    const std::wstring name = L"world" + std::to_wstring(lo - 1) + L".ksd";
    if (!g_client) return g_save_dir / name;
    const unsigned storage = slot >> 8;
    const auto dir = storage == 1 ? steam_dir_for(name, guid, rev, have)
                                  : (storage == 0 ? g_local_dir : std::filesystem::path{});
    if (dir.empty()) return {};
    return dir / name;
}
// Newest world*.ksd in the save directory (before the game told us its slot).
std::filesystem::path newest_world_file() {
    std::error_code ec;
    std::filesystem::path best;
    std::filesystem::file_time_type best_t{};
    for (auto& e : std::filesystem::directory_iterator(g_save_dir, ec)) {
        const std::wstring n = e.path().filename().wstring();
        if (n.rfind(L"world", 0) != 0 || e.path().extension() != L".ksd") continue;
        const auto t = e.last_write_time(ec);
        if (best.empty() || t > best_t) best = e.path(), best_t = t;
    }
    return best;
}

// ---- shared state ----
std::mutex g_mu;  // guards everything below that is not atomic
std::deque<KilnSaveEvent> g_events;
KilnSaveEvent g_stopped{};  // first permanent stop, kept outside the bounded queue without allocating on a failing writer
uint64_t g_seq = 0;
KilnSavesStatus g_st{};
std::filesystem::path g_world_file;
uint64_t g_current_save_seq = 0;  // SAVING seq of the save in progress
double g_accepted_mono = 0;
uint32_t g_current_reason = 0;
uint64_t g_autosaves_logged = 0;
ksaves::SnapshotStage g_snapshot_stage;
// The game's save buffer and retry count (save_budget.h). g_fit: the last world file known to hold this world.
bool g_last_write_worked = false;
ksaves::WorldSize g_fit{};
int g_fill_said = 0;
uint64_t g_full_said_seq = UINT64_MAX;  // the save whose failure was said
uint32_t g_enlarged = 0, g_left_as_built = 0;  // kiln.build's note for the save being written; 0: none
std::atomic<bool> g_can_snapshot_stage{false};
// Kiln.Saves' writer and the game's world write (stage_barrier.h, kiln_saves.h stage_progress): the Save2Thread waits at
// most kWorldWriteWait (6 s) for the pending manifest before it writes a world file, because the game's shutdown gives its
// last save 10 s in all (docs/re/saves.md, serverShutdown) and none of the shutdown's signals reaches this DLL in time on
// every build (review 3); once the shutdown is seen, every wait (also one already running) ends kShutdownWait after the
// shutdown began at the latest. It is seen three ways, so no single optional signature decides it (review 1): the game's
// own log line, a save request classified as the shutdown's (saves.reasons), the world's stop.
ksaves::StageBarrier g_stage;
// What kiln.log says about world writes that go ahead of a slow writer (stage_barrier.h WaitNotes, since 0.2.0-dev.31.5): a
// delay, not an error; the first of a world session in full, later ones summed up at most every 5 minutes.
ksaves::WaitNotes g_notes;
// The "saves" section of tick-stats.jsonl (io_stats.h, saves-io): the writer's jobs (kiln.internal.saves.io), the world
// writes' waits and the pump's time on the tick thread, per minute.
ksaves::IoStats g_io;
using ksaves::kShutdownWait;
using ksaves::kWorldWriteWait;
constexpr std::string_view kShutdownLine = "Trigger gameflow shutdown";  // the game, ~100 ms before its shutdown save
const KilnLogApi* g_log_time = nullptr;  // kiln.log (in the core): when a delivered game line was logged
// The shutdown's signals and the server world's start (lines logged before it are an earlier world's), against g_stage.
ksaves::ShutdownCap g_shutdown{g_stage};

using SteadyClock = ksaves::StageBarrier::clock;

// `at`: when the shutdown began (for the log line, `logged`: when the game logged it, which can be well before its
// delivery). The deadline counts from then; one already past applies at once.
void shutdown_begins(const char* why, SteadyClock::time_point at = SteadyClock::now(), bool logged = false) {
    if (g_shutdown.begins(at, logged) != ksaves::ShutdownCap::Seen::First) return;
    const auto late = std::chrono::duration_cast<std::chrono::milliseconds>(SteadyClock::now() - at).count();
    logf(KILN_LOG_INFO, "saves: shutdown begins (%s, %lld ms ago): a world write waits for Kiln.Saves' writer until %lld ms "
         "after that at the latest", why, static_cast<long long>(late), static_cast<long long>(kShutdownWait.count()));
}

void KILN_CALL on_game_log(int32_t, KilnStr text, void*) {  // Kiln's log thread: delivered in batches, possibly late
    if (std::string_view(text.ptr, text.len).find(kShutdownLine) == std::string_view::npos) return;
    const int64_t logged = g_log_time ? g_log_time->line_time() : 0;  // review 2: when the game said it, not when it arrived
    if (!logged) return shutdown_begins("the game's shutdown line");  // no capture time: from its delivery
    shutdown_begins("the game's shutdown line",
                    SteadyClock::time_point(std::chrono::duration_cast<SteadyClock::duration>(std::chrono::nanoseconds(logged))), true);
}

// Kiln.Saves' writer is slow, not failing: what WaitNotes counted since its last line, when one is due (`force`: the
// world stops). Any thread.
constexpr const char* kSlowWriterLater =
    "; a slow writer is a delay, not an error (a staging that cannot be written is logged as an error), and kiln.log says "
    "when it catches up and sums up further delays at most every 5 minutes";

void log_wait_summary(SteadyClock::time_point now, bool force = false) {
    const auto s = g_notes.summary(now, force);
    if (!s) return;
    char ahead[256] = "";
    if (s->waited + s->unwaited)
        std::snprintf(ahead, sizeof ahead, "%u more world write(s) went ahead of Kiln.Saves' writer (%u after waiting, at most %.0f ms; "
                      "%u without waiting while it was still behind)", s->waited + s->unwaited, s->waited, s->longest_wait_ms, s->unwaited);
    char caught[160] = "";
    if (s->caught)
        std::snprintf(caught, sizeof caught, "%sthe writer caught up %u more time(s), at worst %.1f s after a world write went ahead",
                      ahead[0] ? "; " : "", s->caught, s->slowest_catch_up_ms / 1000);
    logf(KILN_LOG_WARN, "saves: Kiln.Saves' writer is still slow: in the last %.0f min %s%s%s; a crash in such a window loads an older "
         "generation of mod data (a delay, not an error; summed up at most every 5 minutes)", std::max(1.0, s->minutes), ahead, caught,
         g_stage.behind() ? "; it is behind now" : "");
}

std::atomic<uintptr_t> g_inst{0};
std::atomic<uintptr_t> g_save2{0};
std::atomic<uint64_t> g_step{0};
std::atomic<uint32_t> g_pending_reason{0};
std::atomic<int64_t> g_pending_since_ms{0};
std::atomic<bool> g_loaded{false};
// The window of the load being read (KILN_SAVE_EVENT_LOADING, loading_window.h) and what was last seen of it, so one load
// raises the event once. g_load_seen: g_mu.
ksaves::LoadingWindow g_loading;
struct LoadSeen {
    uintptr_t inst = 0;
    uint8_t guid[16]{};
    uint32_t revision = 0;
};
LoadSeen g_load_seen;
std::atomic<uint32_t> g_pre_thread{0};     // the thread Kiln's Pre runs on in this world (0: no step yet)
std::atomic<bool> g_threads_logged{false};  // which thread the load step runs on, said once

std::atomic<KilnSavesPumpFn> g_pump{nullptr};
std::atomic<uint32_t> g_pump_every{0};
std::atomic<void*> g_pump_user{nullptr};
uint64_t g_pumped_seq = 0;  // tick thread
bool g_in_pump = false;     // tick thread
thread_local uint32_t tl_own_reason = 0;
thread_local bool tl_in_pre = false;

template <class T>
struct ScopedValue {
    T& ref;
    T prev;
    ScopedValue(T& target, T value) noexcept : ref(target), prev(target) { ref = value; }
    ~ScopedValue() noexcept { ref = prev; }
    ScopedValue(const ScopedValue&) = delete;
    ScopedValue& operator=(const ScopedValue&) = delete;
};

uint64_t push_event(KilnSaveEvent ev) {  // g_mu held
    ev.size = sizeof ev;
    ev.seq = ++g_seq;
    ev.step = g_step.load();
    ev.unix_ms = unix_ms();
    g_events.push_back(ev);
    while (g_events.size() > 256) g_events.pop_front();
    g_st.last_seq = ev.seq;
    return ev.seq;
}

// Reads GUID / revision / slot from the game's Save2System (any thread; plain loads of game memory).
bool read_save2(uintptr_t save2, uint8_t guid[16], uint32_t* rev, uint16_t* slot) {
    if (!save2 || !g_can_write) return false;
    bool ok = read_mem(save2 + static_cast<uintptr_t>(O.s2_guid), guid, 16) &&
              rd(save2 + static_cast<uintptr_t>(O.s2_guid + O.s2_rev_rel), rev);
    if (slot) ok = ok && rd(save2 + static_cast<uintptr_t>(O.s2_slot), slot);
    return ok;
}

uintptr_t save2_of(uintptr_t inst) {
    uintptr_t s2 = 0;
    if (inst && g_can_load && rd(inst + static_cast<uintptr_t>(O.inst_save2), &s2)) return s2;
    return g_save2.load();
}

// ---- pump ----
// SEH wrappers: no C++ objects in these frames.
bool invoke_pump(KilnSavesPumpFn fn, uint32_t kind, void* user, DWORD* code) {
    __try {
        fn(kind, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void call_pump(uint32_t kind) {  // tick thread
    KilnSavesPumpFn fn = g_pump.load();
    if (!fn || g_in_pump) return;
    {
        std::lock_guard lk(g_mu);
        g_pumped_seq = g_seq;
    }
    DWORD code = 0;
    bool ok = false;
    {
        ScopedValue<bool> pump_guard(g_in_pump, true);
        const double t0 = mono_ms();
        ok = invoke_pump(fn, kind, g_pump_user.load(), &code);
        g_io.pump(mono_ms() - t0);
    }
    if (!ok) {
        g_pump.store(nullptr);
        logf(KILN_LOG_ERROR, "saves: the pump faulted (0x%08lx) and was removed; save events stop reaching managed code",
             code);
    }
}

void wait_world_jobs() {
    const uintptr_t world = g_api->server_world ? g_api->server_world() : 0;
    if (world && g_can_wait_jobs) (void)gf::core::waitWorldJobs::call(g_owner, reinterpret_cast<void*>(world));
}

// ---- hooks ----
uint32_t classify(uintptr_t r) {
    if (tl_own_reason) return tl_own_reason;
    if (g_can_reason) {
        if (r == g_ret_autosave) return KILN_SAVE_REASON_AUTOSAVE;
        if (r == g_ret_shutdown) return KILN_SAVE_REASON_SHUTDOWN;
        if (r == g_ret_player_left) return KILN_SAVE_REASON_PLAYER_LEFT;
    }
    return KILN_SAVE_REASON_UNKNOWN;
}

struct RequestCtx {
    uintptr_t ss = 0;
    uint8_t before = 0xFF;
    bool have_ss = false;
};
struct RequestFrame {
    void* instance = nullptr;
    RequestCtx ctx{};
};
struct RequestStack {
    static constexpr size_t kMax = 8;
    RequestFrame frames[kMax]{};
    size_t depth = 0;
};
struct WriteFrame {
    void* save2 = nullptr;
    ksaves::StageBarrier::Wait staged{};
};
struct WriteStack {
    static constexpr size_t kMax = 8;
    WriteFrame frames[kMax]{};
    size_t depth = 0;
};
thread_local RequestStack tl_req{};
thread_local WriteStack tl_write_staged{};

// The server thread, no save running: the game never sets its count of failed writes back (save_budget.h).
void give_retries(uintptr_t ss) {
    uint8_t flags = 0;
    uint64_t counted = 0;
    if (!rd(ss + static_cast<uintptr_t>(O.ss_flags), &flags) || !rd(ss + static_cast<uintptr_t>(O.ss_retries), &counted) || !counted)
        return;
    const auto limit = static_cast<uint64_t>(O.ss_retry_limit);
    {
        std::lock_guard lk(g_mu);
        if (!ksaves::give_retries_back(0, flags, counted, limit, g_last_write_worked)) return;
    }
    const uint64_t none = 0;
    if (write_mem(ss + static_cast<uintptr_t>(O.ss_retries), &none, sizeof none))
        logf(KILN_LOG_INFO, "saves: the game counted %llu failed world write(s) and never sets the count back by itself; a "
             "world save has worked since, so it has all %llu retries again", static_cast<unsigned long long>(counted),
             static_cast<unsigned long long>(limit));
}

void on_request_before(gf::saves::requestServerSave::BeforeEvent& ev) {
    const auto inst = reinterpret_cast<uintptr_t>(ev.instance);
    if (inst) g_inst.store(inst);
    RequestCtx ctx{};
    ctx.have_ss = inst && rd(inst + static_cast<uintptr_t>(O.inst_save_sys), &ctx.ss) && ctx.ss &&
                  rd(ctx.ss + static_cast<uintptr_t>(O.ss_state), &ctx.before);
    if (g_can_retries && ctx.have_ss && ctx.before == 0 && g_api->on_tick_thread()) give_retries(ctx.ss);
    if (tl_req.depth < RequestStack::kMax) {
        tl_req.frames[tl_req.depth++] = RequestFrame{ev.instance, ctx};
    }
}

void on_request_after(gf::saves::requestServerSave::AfterEvent& ev) {
    RequestCtx ctx{};
    bool matched = false;
    if (tl_req.depth > 0 && tl_req.frames[tl_req.depth - 1].instance == ev.instance) {
        ctx = tl_req.frames[--tl_req.depth].ctx;
        matched = true;
    }
    if (ev.cancelled() || !matched) return;
    const auto inst = reinterpret_cast<uintptr_t>(ev.instance);
    uint8_t after = 0xFF;
    if (ctx.have_ss) rd(ctx.ss + static_cast<uintptr_t>(O.ss_state), &after);
    const uint32_t reason = classify(ev.caller());
    if (reason == KILN_SAVE_REASON_SHUTDOWN) shutdown_begins("the shutdown's save request");
    const bool accepted = ctx.have_ss && ctx.before == 0 && after == 1;
    if (!accepted) {
        std::lock_guard lk(g_mu);
        ++g_st.refused;
        return;
    }
    const bool tick = g_api->on_tick_thread();
    const bool sync = tick && g_pump.load() && !g_in_pump;
    uint8_t guid[16]{};
    uint32_t rev = 0;
    uint16_t slot = 0;
    const bool have = read_save2(save2_of(inst), guid, &rev, &slot);
    uint64_t seq;
    uint64_t n_auto;
    {
        std::lock_guard lk(g_mu);
        KilnSaveEvent ev{};
        ev.kind = KILN_SAVE_EVENT_SAVING;
        ev.reason = reason;
        ev.flags = (sync ? KILN_SAVE_EVENT_SYNC : 0u) | (have && !zero16(guid) ? KILN_SAVE_EVENT_HAS_GUID : 0u);
        ev.revision = have ? rev + 1 : (g_st.revision ? g_st.revision + 1 : 0);
        ev.slot = have ? slot : g_st.slot;
        if (have) std::memcpy(ev.world_guid, guid, 16);
        seq = push_event(ev);
        ev.seq = seq;
        g_snapshot_stage.accept(ev);
        g_current_save_seq = seq;
        g_current_reason = reason;
        g_enlarged = g_left_as_built = 0;
        g_accepted_mono = mono_ms();
        g_st.state = KILN_SAVES_STATE_SAVING;
        g_st.last_reason = reason;
        g_st.last_accepted_unix_ms = unix_ms();
        ++g_st.accepted;
        if (have && !zero16(guid)) {
            std::memcpy(g_st.world_guid, guid, 16);
            g_st.has_guid = 1;
            g_st.slot = slot;
        }
        n_auto = reason == KILN_SAVE_REASON_AUTOSAVE ? ++g_autosaves_logged : 0;
    }
    if (reason != KILN_SAVE_REASON_AUTOSAVE || n_auto <= 5 || n_auto % 20 == 0)
        logf(KILN_LOG_INFO, "saves: save #%llu accepted (%s, revision %u next, step %llu, %s)",
             static_cast<unsigned long long>(seq), reason_name(reason), have ? rev + 1 : 0u,
             static_cast<unsigned long long>(g_step.load()),
             sync ? "handlers run now, before the game's snapshot" : (tick ? "no pump" : "off the tick thread: queued"));
    if (sync) {
        if (!tl_in_pre) wait_world_jobs();  // the game calls this after its sim step; mods may read game state
        call_pump(KILN_SAVE_EVENT_SAVING);
    }
}

double mib(uint64_t bytes) { return static_cast<double>(bytes) / (1024.0 * 1024.0); }

// What a player can do about a world that is too full, in both lines below.
constexpr char kWhatHelps[] = "Back the world up, and add or enlarge no more Flame Altars in it. Don't take altars away or make "
                              "their areas smaller to save room: the game no longer saves blocks outside the areas that are left, so they are lost";

// A world save above 70 % of the buffer, once per step of ten percent.
void say_world_size(const ksaves::WorldSize& w, uint64_t buffer, uint32_t enlarged, uint32_t left) {
    char built[128] = "";
    if (enlarged)
        std::snprintf(built, sizeof built, "; Kiln saved %u of the %u enlarged altar area(s) at full size", left, enlarged);
    logf(ksaves::fill_step(w.bytes, buffer) >= 9 ? KILN_LOG_WARN : KILN_LOG_INFO,
         "saves: this world save takes %.1f of the %.0f MiB the game has for a save (%llu %%); the records (terrain and "
         "water) of %u base(s) take %.1f MiB of it%s. A world that no longer fits can't be saved. %s",
         mib(w.bytes), mib(buffer), static_cast<unsigned long long>(w.bytes * 100 / buffer), w.records, mib(w.record_bytes),
         built, kWhatHelps);
}

// The one line for a save that did not fit (the game's own log only says "eof reached").
void say_world_too_big(const ksaves::WorldSize& fit, uint64_t buffer, uint32_t enlarged, uint32_t left, bool given_back,
                       uint64_t limit) {
    char last[192] = "", built[128] = "", then[160] = "The game retries";
    if (fit.bytes)
        std::snprintf(last, sizeof last, " The last save that fit took %.1f MiB, %.1f MiB of it the records of %u base(s).",
                      mib(fit.bytes), mib(fit.record_bytes), fit.records);
    if (enlarged)
        std::snprintf(built, sizeof built, " This one had %u of its %u enlarged altar area(s) at full size.", left, enlarged);
    if (limit)
        std::snprintf(then, sizeof then, "The game retries %llu times %s, then ends the session without saving",
                      static_cast<unsigned long long>(limit), given_back ? "with no save that works in between" : "in one session");
    logf(KILN_LOG_WARN, "saves: this world does not fit the %.0f MiB the game has for a save, so the save failed and the "
         "world file still holds the save before it.%s%s %s. %s", mib(buffer), last, built, then, kWhatHelps);
}

void on_write_before(gf::saves::save2WriteWorld::BeforeEvent& ev) {
    // The world file must not reach the disk before Kiln.Saves' writer has this save's pending manifest there: the tick
    // thread no longer writes it itself (stage_barrier.h). This thread is the game's Save2Thread; the world steps on.
    const ksaves::StageBarrier::Wait staged = g_stage.wait(kWorldWriteWait);  // shortened once the shutdown begins
    if (tl_write_staged.depth < WriteStack::kMax) {
        tl_write_staged.frames[tl_write_staged.depth++] = WriteFrame{ev.save2, staged};
    }
}

void on_write_after(gf::saves::save2WriteWorld::AfterEvent& ev) {
    ksaves::StageBarrier::Wait staged{};
    if (tl_write_staged.depth > 0 && tl_write_staged.frames[tl_write_staged.depth - 1].save2 == ev.save2) {
        staged = tl_write_staged.frames[--tl_write_staged.depth].staged;
    }
    if (ev.cancelled()) return;
    const auto save2 = reinterpret_cast<uintptr_t>(ev.save2);
    g_save2.store(save2);
    uint8_t result = 0xFF;
    rd(save2 + static_cast<uintptr_t>(O.s2_result), &result);
    uint8_t guid[16]{};
    uint32_t rev = 0;
    uint16_t slot = 0;
    const bool have = read_save2(save2, guid, &rev, &slot);
    std::filesystem::path file = world_file_for(slot, guid, rev, have);
    Header h;
    const bool hdr = !file.empty() && read_header(file, &h);
    ksaves::WorldSize size{};
    const bool sized = g_can_buffer && result == 0 && hdr && ksaves::read_world_size(file, &size) &&
                       size.bytes <= static_cast<uint64_t>(O.container_buffer);
    bool say_size = false, say_full = false;
    ksaves::WorldSize fit{};
    uint32_t enlarged = 0, left = 0;
    double dur;
    uint64_t seq, save_seq;
    uint32_t reason;
    uint64_t n_auto;
    {
        std::lock_guard lk(g_mu);
        // A failed save can leave the preceding revision on disk. Keep the already identified slot in that case.
        if (!file.empty() || (g_client && result == 0)) {
            g_world_file = file;
            if (g_client) g_save_dir = file.parent_path();
        }
        KilnSaveEvent ev{};
        ev.kind = result == 0 ? KILN_SAVE_EVENT_WRITTEN : KILN_SAVE_EVENT_FAILED;
        ev.reason = reason = g_current_reason;
        ev.result = result;
        ev.revision = have ? rev : 0;
        ev.slot = slot;
        ev.world_unix = hdr && have && !zero16(guid) ? kiln::saves::exact_world_time(h, guid, rev) : 0;
        if (have && !zero16(guid)) {
            ev.flags |= KILN_SAVE_EVENT_HAS_GUID;
            std::memcpy(ev.world_guid, guid, 16);
        }
        dur = g_accepted_mono > 0 ? mono_ms() - g_accepted_mono : 0;
        ev.duration_ms = dur;
        ev.save_seq = save_seq = g_current_save_seq;
        seq = push_event(ev);
        g_last_write_worked = result == 0;
        enlarged = g_enlarged;
        left = g_left_as_built;
        g_enlarged = g_left_as_built = 0;
        if (sized) {
            g_fit = size;
            say_size = ksaves::say_fill(g_fill_said, size.bytes, static_cast<uint64_t>(O.container_buffer));
        } else if (g_can_buffer && result == ksaves::kResultBufferFull && save_seq != g_full_said_seq) {
            g_full_said_seq = save_seq;  // once a save: its retries fail the same way
            say_full = true;
        }
        fit = g_fit;
        if (result == 0) {
            ++g_st.written;
            g_st.revision = rev;
            g_st.world_unix = ev.world_unix;
            g_st.last_written_unix_ms = unix_ms();
            g_st.last_duration_ms = dur;
            if (have && !zero16(guid)) {
                std::memcpy(g_st.world_guid, guid, 16);
                g_st.has_guid = 1;
                g_st.slot = slot;
            }
            g_st.state = KILN_SAVES_STATE_RUNNING;
        } else {
            ++g_st.failed;
            g_snapshot_stage.retry(save_seq);  // the retry's snapshot is staged again (snapshot_stage.h)
        }
        n_auto = reason == KILN_SAVE_REASON_AUTOSAVE ? g_autosaves_logged : 0;
    }
    const auto now = SteadyClock::now();
    g_io.world_write(staged.needed && !staged.off, staged.ms, staged.needed && (staged.off || !staged.caught));
    if (staged.needed) {
        const auto t = static_cast<unsigned long long>(staged.target), r = static_cast<unsigned long long>(staged.reached);
        // A world write ahead of the writer: the first of a world session in full, later ones counted (WaitNotes); one cut
        // short by the shutdown is said every time.
        if (staged.off) {
            if (g_notes.went_ahead(staged, now) == ksaves::WaitNotes::Say::Full)
                logf(KILN_LOG_WARN, "saves: the world write of revision %u did not wait for Kiln.Saves' writer, which is still "
                     "behind since an earlier wait ran out (staging %llu of %llu on disk); a crash before it catches up loads "
                     "an older generation of mod data%s", rev, r, t, kSlowWriterLater);
        } else if (!staged.caught && staged.capped) {
            logf(KILN_LOG_WARN, "saves: the world write of revision %u waited %.0f ms for Kiln.Saves' writer and went ahead for "
                 "the shutdown (staging %llu of %llu on disk); a crash before the writer finishes loads an older generation of "
                 "mod data", rev, staged.ms, r, t);
        } else if (!staged.caught) {
            if (g_notes.went_ahead(staged, now) == ksaves::WaitNotes::Say::Full)
                logf(KILN_LOG_WARN, "saves: the world write of revision %u waited %.0f ms for Kiln.Saves' writer and went ahead "
                     "(staging %llu of %llu on disk); a crash before the writer finishes loads an older generation of mod data%s",
                     rev, staged.ms, r, t, kSlowWriterLater);
        } else
            logf(staged.ms > 250 ? KILN_LOG_INFO : KILN_LOG_DEBUG, "saves: the world write of revision %u waited %.1f ms "
                 "for Kiln.Saves' writer to put staging %llu on disk (on the Save2Thread; the server's steps went on)",
                 rev, staged.ms, t);
    }
    log_wait_summary(now);
    const auto buffer = static_cast<uint64_t>(O.container_buffer);
    if (say_size) say_world_size(size, buffer, enlarged, left);
    if (say_full)
        say_world_too_big(fit, buffer, enlarged, left, g_can_retries, static_cast<uint64_t>(O.ss_retry_limit));
    if (result != 0)
        logf(KILN_LOG_WARN, "saves: world write #%llu FAILED (result %u, %s save #%llu); the game retries",
             static_cast<unsigned long long>(seq), result, reason_name(reason), static_cast<unsigned long long>(save_seq));
    else if (reason != KILN_SAVE_REASON_AUTOSAVE || n_auto <= 5 || n_auto % 20 == 0)
        logf(KILN_LOG_INFO, "saves: world written: revision %u, %s, header %s (rev %u, %u), %.1f ms after the request "
             "(%s save #%llu, Save2Thread %lu)",
             rev, u8s(file.filename()).c_str(), hdr ? "ok" : "unreadable", h.revision, h.unix_s, dur,
             reason_name(reason), static_cast<unsigned long long>(save_seq), GetCurrentThreadId());
}

void on_load_observe(const gf::saves::loadSavegameStep::Event& ev) {
    const auto out = reinterpret_cast<uintptr_t>(ev.out);
    const auto inst = reinterpret_cast<uintptr_t>(ev.instance);
    uint8_t code = 0xFF;
    if (!rd(out, &code)) return;
    if (code > 1) {  // 1: still loading, 0: done, else the load failed: a retry announces its load again
        std::lock_guard lk(g_mu);
        g_load_seen = {};
        return;
    }
    if (code != 0 || g_loaded.exchange(true)) return;
    g_inst.store(inst);
    uint8_t valid = 0;
    uint16_t slot = 0;
    if (rd(inst + static_cast<uintptr_t>(O.inst_slot_valid), &valid) && valid)
        rd(inst + static_cast<uintptr_t>(O.inst_slot_valid - 2), &slot);
    const uintptr_t save2 = save2_of(inst);
    if (save2) g_save2.store(save2);
    uint8_t guid[16]{};
    uint32_t rev = 0;
    uint16_t s2slot = 0;
    const bool have = read_save2(save2, guid, &rev, &s2slot);
    if (!slot) slot = s2slot;
    std::filesystem::path file = world_file_for(slot, guid, rev, have);
    Header h;
    const bool hdr = !file.empty() && read_header(file, &h);
    ksaves::WorldSize size{};
    const bool sized = g_can_buffer && hdr && ksaves::read_world_size(file, &size);
    {
        std::lock_guard lk(g_mu);
        if (sized) g_fit = size;
        if (g_client || !file.empty()) g_world_file = file;
        if (g_client) g_save_dir = file.parent_path();  // unknown if several accounts could own this slot
        KilnSaveEvent ev{};
        ev.kind = KILN_SAVE_EVENT_LOADED;
        ev.slot = slot;
        ev.revision = have ? rev : (hdr ? h.revision : 0);
        // Do not pair the in-memory identity with a different world's generation or a stale revision.
        const bool compatible = hdr && (!have || (zero16(guid) ? h.revision == rev : kiln::saves::matches_world(h, guid, rev)));
        ev.world_unix = compatible ? h.unix_s : 0;
        if (kiln::saves::new_world_file(file, hdr, have, rev, !zero16(guid))) ev.flags |= KILN_SAVE_EVENT_NEW_WORLD;
        if (have && !zero16(guid)) {
            ev.flags |= KILN_SAVE_EVENT_HAS_GUID;
            std::memcpy(ev.world_guid, guid, 16);
        } else if (compatible && !zero16(h.guid)) {
            ev.flags |= KILN_SAVE_EVENT_HAS_GUID;
            std::memcpy(ev.world_guid, h.guid, 16);
        }
        push_event(ev);
        if (ev.flags & KILN_SAVE_EVENT_HAS_GUID) {
            std::memcpy(g_st.world_guid, ev.world_guid, 16);
            g_st.has_guid = 1;
        }
        g_st.slot = slot;
        g_st.revision = ev.revision;
        g_st.world_unix = ev.world_unix;
        g_st.state = KILN_SAVES_STATE_RUNNING;
    }
    logf(KILN_LOG_INFO, "saves: world loaded: slot 0x%04x (%s), %s, revision %u (memory %s, header %s rev %u), "
         "step %llu, server thread %lu%s",
         slot, file.empty() ? "?" : u8s(file.filename()).c_str(), have ? guid_text(guid).c_str() : "guid ?", rev,
         have ? "ok" : "unreadable", hdr ? "ok" : "missing", h.revision, static_cast<unsigned long long>(g_step.load()),
         GetCurrentThreadId(), g_api->on_tick_thread() ? " (tick thread)" : " (NOT the tick thread)");
}

// ---- what a load needs before the game reads it (KILN_SAVE_EVENT_LOADING; docs/re/saves.md) ----
struct LoadHeader {
    uint8_t guid[16]{};
    uint32_t revision = 0, unix_s = 0;
    uint16_t slot = 0;
};

// True once per load, at the first call of the load step that knows which save it reads: the Save2System's result byte
// says ok and the world file on disk carries the same GUID and revision. A new world has no file, and memory not yet read
// holds zeros or an earlier world's identity, which the slot's file does not match.
bool new_load_header(uintptr_t inst, LoadHeader* out) {
    const uintptr_t save2 = save2_of(inst);
    uint8_t result = 0xFF;
    uint16_t s2slot = 0;
    if (!save2 || !rd(save2 + static_cast<uintptr_t>(O.s2_result), &result) || result != 0 ||
        !read_save2(save2, out->guid, &out->revision, &s2slot) || zero16(out->guid))
        return false;
    {
        std::lock_guard lk(g_mu);
        if (g_load_seen.inst == inst && g_load_seen.revision == out->revision && !std::memcmp(g_load_seen.guid, out->guid, 16))
            return false;
        g_load_seen.inst = inst;
        g_load_seen.revision = out->revision;
        std::memcpy(g_load_seen.guid, out->guid, 16);
    }
    uint8_t valid = 0;
    if (!rd(inst + static_cast<uintptr_t>(O.inst_slot_valid), &valid) || !valid ||
        !rd(inst + static_cast<uintptr_t>(O.inst_slot_valid - 2), &out->slot) || !out->slot)
        out->slot = s2slot;
    const std::filesystem::path file = world_file_for(out->slot, out->guid, out->revision, true);
    Header h;
    if (file.empty() || !read_header(file, &h) || !kiln::saves::matches_world(h, out->guid, out->revision)) return false;
    out->unix_s = h.unix_s;
    return true;
}

// Queues LOADING and holds the load step while its handler runs: here when this is the tick thread, else at most
// kLoadingWait for the tick thread's Pre. It never waits for its own thread. After this returns the window is closed.
void announce_load(uintptr_t inst) {
    LoadHeader h;
    if (!new_load_header(inst, &h)) return;
    uint64_t seq;
    {
        std::lock_guard lk(g_mu);
        KilnSaveEvent ev{};
        ev.kind = KILN_SAVE_EVENT_LOADING;
        ev.flags = KILN_SAVE_EVENT_HAS_GUID;
        std::memcpy(ev.world_guid, h.guid, 16);
        ev.revision = h.revision;
        ev.world_unix = h.unix_s;
        ev.slot = h.slot;
        seq = push_event(ev);
        g_loading.open(seq);  // before anyone can read the event
    }
    const bool tick = g_api->on_tick_thread();
    const uint32_t self = GetCurrentThreadId(), pre = g_pre_thread.load();
    if (!g_threads_logged.exchange(true))
        logf(KILN_LOG_INFO, "saves: the load step knows its save (revision %u) on thread %lu; Kiln's Pre runs on thread %lu%s",
             h.revision, static_cast<unsigned long>(self), static_cast<unsigned long>(pre),
             tick ? " (the same: handled before the game reads on)"
                  : (pre && pre != self ? " (another thread: the load step waits for it, at most 2 s)" : " (not known yet)"));
    const bool pumped = g_pump.load() != nullptr;
    std::chrono::milliseconds wait{0};
    if (pumped && tick) {
        if (!g_in_pump) {
            if (!tl_in_pre) wait_world_jobs();  // as for SAVING: the handler may change the world's definitions
            call_pump(KILN_SAVE_EVENT_LOADING);
        }
    } else if (pumped && pre && pre != self) {
        wait = ksaves::kLoadingWait;
    }
    const auto end = g_loading.close(wait);
    if (pumped && end != ksaves::LoadingWindow::End::Done)
        logf(KILN_LOG_WARN, "saves: no stand-ins for this load (revision %u): %s; placed things of a missing mod are handled as "
             "without them: the world is copied first, and the log names them", h.revision,
             end == ksaves::LoadingWindow::End::Unfinished ? "Kiln.Saves did not finish in time"
                                                          : "Kiln.Saves did not take it before the game read on");
}

// Before the original load call, which runs once with its own arguments whatever happens here: nothing thrown leaves.
void on_load_before(gf::saves::loadSavegameStep::BeforeEvent& ev) {
    try {
        announce_load(reinterpret_cast<uintptr_t>(ev.instance));
    } catch (...) {
        logf(KILN_LOG_ERROR, "saves: announcing the load failed; no stand-ins for this load");
    }
}

// ---- staged restore (Saves.RestoreOnNextStart -> kiln/backups/restore.json) ----
// Runs in kiln_plugin_main, before the game opens its save.
std::string stamp_now() {
    SYSTEMTIME t;
    GetSystemTime(&t);
    char b[32];
    std::snprintf(b, sizeof b, "%04u%02u%02u-%02u%02u%02u", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond);
    return b;
}

// An interrupted transaction must be undone before the server can open either side.
// Merely refusing the plugin would still let the game write to a mixed generation.
[[noreturn]] void restore_blocked(const std::string& error) {
    const auto reason = "Kiln.Saves: cannot recover the interrupted restore. Keep the safety copy and "
                        "restore.active.json, correct the disk or folder error and restart: " + error;
    logf(KILN_LOG_ERROR, "%s", reason.c_str());
    kiln::boot::stop_start(g_api, g_owner, "", reason, KILN_BOOT_EXIT_CODE);
    // Older cores have no stop_start. Called only on the boot thread, before game entry.
    ExitProcess(KILN_BOOT_EXIT_CODE);
}

void apply_staged_restore() {
    namespace restore = ksaves::restore;
    const auto req = g_backups / "restore.json";
    const auto refused = g_backups / ("restore.refused-" + stamp_now() + ".json");
    std::error_code ec;
    if (g_client) {
        if (!std::filesystem::exists(req, ec)) return;
        std::filesystem::rename(req, refused, ec);
        logf(KILN_LOG_WARN, "saves: refused dedicated restore on client (%s)", ec ? "request retained" : "request archived");
        return;
    }
    const restore::Transaction transaction{g_backups, g_save_dir, g_data_root, [](const auto& path) {
        Header h;
        if (!read_header(path, &h) || zero16(h.guid)) return restore::Identity{};
        return restore::Identity{guid_text(h.guid), h.revision, h.unix_s};
    }};
    const auto recover = [&]() {
        try {
            if (!restore::present(transaction.marker())) return false;
            transaction.recover();
            return true;
        } catch (const std::exception& e) {
            restore_blocked(e.what());
        }
    };
    nlohmann::json result = {{"requested", "restore.json"}, {"ok", false}, {"files", nlohmann::json::array()}};
    if (recover()) {
        result["error"] = "interrupted restore rolled back before startup";
        logf(KILN_LOG_WARN, "saves: interrupted restore rolled back before startup");
    } else {
        if (!std::filesystem::exists(req, ec)) return;
        const auto kiln_parent = g_backups.parent_path();
        const auto server_marker = (kiln_parent.filename() == "kiln" ? kiln_parent.parent_path() : kiln_parent) / ".kiln-restore.json";
        if (std::filesystem::exists(server_marker, ec)) {
            std::filesystem::rename(req, refused, ec);  // kept as a request, it would replace days of play at a later start
            result["error"] = "nothing was restored: a restore by the launcher or kilnctl was cut short (" + u8s(server_marker) + "). Start the server once with the launcher or kilnctl, which puts that right, then ask for this restore again";
            logf(KILN_LOG_ERROR, "saves: %s", result["error"].get<std::string>().c_str());
        } else {
            try {
                transaction.apply(result, stamp_now());
                result["ok"] = true;
                result["error"] = "";
                result["worldFilesOmitted"] = true;
                logf(KILN_LOG_INFO, "saves: restore applied before startup: %s", result["backup"].get<std::string>().c_str());
                logf(KILN_LOG_INFO,
                     "saves: this backup did not include temporary blocks or spawned-entity lists, so the current ones were left as they are");
            } catch (const std::exception& e) {
                const bool rolledBack = recover();
                if (!rolledBack) std::filesystem::remove(req, ec);
                result["error"] = e.what();
                logf(KILN_LOG_ERROR, "saves: restore %s: %s", rolledBack ? "rolled back" : "refused", e.what());
            }
        }
    }
    result["finished"] = stamp_now();
    const auto out = g_backups / ("restore.result-" + stamp_now() + ".json");
    std::ofstream report(out, std::ios::binary);
    report << result.dump(2, ' ', false, nlohmann::json::error_handler_t::replace);
    report.close();
    if (!report) logf(KILN_LOG_WARN, "saves: cannot write restore result");
}

// ---- tick ----
void issue_pending() {  // tick thread, Pre
    const uint32_t reason = g_pending_reason.load();
    if (!reason) return;
    const uintptr_t inst = g_inst.load();
    const int64_t since = g_pending_since_ms.load();
    if (unix_ms() - since > 60000) {
        g_pending_reason.store(0);
        std::lock_guard lk(g_mu);
        KilnSaveEvent ev{};
        ev.kind = KILN_SAVE_EVENT_FAILED;
        ev.reason = reason;
        ev.flags = KILN_SAVE_EVENT_TIMEOUT;
        ev.result = 0xFF;
        push_event(ev);
        ++g_st.failed;
        g_st.pending_request = 0;
        logf(KILN_LOG_WARN, "saves: %s request not accepted by the game within 60 s; dropped", reason_name(reason));
        return;
    }
    if (!inst) return;
    uintptr_t ss = 0;
    uint8_t state = 0xFF, flags = 0;
    if (!rd(inst + static_cast<uintptr_t>(O.inst_save_sys), &ss) || !ss ||
        !rd(ss + static_cast<uintptr_t>(O.ss_state), &state) || !rd(ss + static_cast<uintptr_t>(O.ss_flags), &flags))
        return;
    if (state != 0 || !(flags & 4) || (flags & 1)) return;  // a save is running / pending, or the world is not running
    const uint64_t accepted_before = [] {
        std::lock_guard lk(g_mu);
        return g_st.accepted;
    }();
    {
        ScopedValue<uint32_t> reason_guard(tl_own_reason, reason);
        ScopedValue<bool> pre_guard(tl_in_pre, true);
        (void)gf::saves::requestServerSave::call(g_owner, reinterpret_cast<void*>(inst));  // through the hook: it records the save and runs the pump
    }
    std::lock_guard lk(g_mu);
    if (g_st.accepted > accepted_before) {
        g_pending_reason.store(0);
        g_st.pending_request = 0;
    }
}

void KILN_CALL on_pre(const KilnTickInfo* t, void*) {
    g_step.store(t->step);
    g_pre_thread.store(GetCurrentThreadId(), std::memory_order_relaxed);
    {
        std::lock_guard lk(g_mu);
        g_st.step = t->step;
        if (g_st.state == KILN_SAVES_STATE_NONE) g_st.state = KILN_SAVES_STATE_LOADING;
    }
    if (g_can_request) issue_pending();
    uint32_t kind = 0;
    {
        std::lock_guard lk(g_mu);
        if (g_seq > g_pumped_seq) {
            if (g_stopped.seq > g_pumped_seq) kind = g_stopped.kind;
            else if (!g_events.empty()) kind = g_events.back().kind;
        }
    }
    const uint32_t every = g_pump_every.load();
    if (kind) call_pump(kind);
    else if (every && t->step % every == 0) call_pump(0);
}

// Core server_step waits for simulation jobs before Post (tick.cpp:257-265); the caller then runs serverSaveTick
// and takes its pending snapshot (docs/re/saves.md:27-35). A request after Post N needs this stage after sim N+1;
// a request in Pre N needs it after sim N. Default-loot inventory writes run in that simulation, never in Post.
void KILN_CALL on_post(const KilnTickInfo*, void*) {
    if (!g_can_snapshot_stage.load()) return;
    const uintptr_t inst = g_inst.load();
    uintptr_t ss = 0;
    uint8_t state = 0xFF;
    if (!inst) return;
    if (!rd(inst + static_cast<uintptr_t>(O.inst_save_sys), &ss) || !ss || !rd(ss + static_cast<uintptr_t>(O.ss_state), &state)) {
        g_can_snapshot_stage.store(false);
        logf(KILN_LOG_ERROR, "saves: the pending snapshot state is unreadable; final Post staging is disabled on this build");
        return;
    }
    KilnSaveEvent ev{};
    {
        std::lock_guard lk(g_mu);
        if (!g_snapshot_stage.take(g_current_save_seq, state == 1 && g_st.state == KILN_SAVES_STATE_SAVING, &ev)) return;
        ev.flags |= KILN_SAVE_EVENT_SYNC;
        push_event(ev);
    }
    logf(KILN_LOG_DEBUG, "saves: final Post journal stage for request #%llu, target revision %u, after sim step %llu",
         static_cast<unsigned long long>(ev.save_seq), ev.revision, static_cast<unsigned long long>(g_step.load()));
    call_pump(KILN_SAVE_EVENT_SNAPSHOT);
}

// ---- world sessions ----
// A game client hosts one world after another (back to the main menu, host again; another world or the same one).
// When the game closes the server world (after its shutdown save) the world's identity and instance go; the next
// world's load reports LOADED again. A dedicated server has one world for its run: nothing here runs there.
void drop_world(const char* why) {
    const uint32_t pending = g_pending_reason.exchange(0);
    {
        std::lock_guard lk(g_mu);
        if (pending) {
            KilnSaveEvent ev{};
            ev.kind = KILN_SAVE_EVENT_FAILED;
            ev.reason = pending;
            ev.result = 0xFF;
            push_event(ev);
            ++g_st.failed;
        }
        g_st.state = KILN_SAVES_STATE_NONE;
        g_st.has_guid = 0;
        std::memset(g_st.world_guid, 0, sizeof g_st.world_guid);
        g_st.slot = 0;
        g_st.revision = 0;
        g_st.world_unix = 0;
        g_st.pending_request = 0;
        g_world_file.clear();
        if (g_client) g_save_dir = !g_steam_dirs.empty() ? g_steam_dirs.front() : g_local_dir;
        g_current_save_seq = 0;
        g_current_reason = 0;
        g_snapshot_stage.clear();
        g_load_seen = {};
        g_last_write_worked = false;  // a new hosting session starts its own count of failed writes
        g_fit = {};
        g_fill_said = 0;
        g_full_said_seq = UINT64_MAX;
        g_enlarged = g_left_as_built = 0;
    }
    g_pre_thread.store(0);
    g_loaded.store(false);
    g_inst.store(0);
    g_save2.store(0);
    logf(KILN_LOG_INFO, "saves: server world closed (%s)%s; the next world's load is reported again", why,
         pending ? "; a pending save request was dropped" : "");
}

bool g_closed = false;  // tick thread

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (ev->kind != KILN_WORLD_SERVER) return;
    if (ev->event == KILN_WORLD_STOPPING) {
        log_wait_summary(SteadyClock::now(), true);  // what was counted of this world's delays, before it goes
        shutdown_begins("the world stops");
        drop_world("the game is closing it");
        g_closed = true;
    } else if (ev->event == KILN_WORLD_STARTED) {
        if (ev->session > 1) {
            ksaves::furniture::new_world();
            std::lock_guard lk(g_mu);
            g_stopped = {};
        }
        if (ev->session > 1 && !g_closed) drop_world("a new server world started");
        g_closed = false;
        g_shutdown.world_started(SteadyClock::now());  // a game client hosts the next world: its saves wait with their own limit again
        g_notes.world_started();                       // ... and its first delay is said in full again
    }
}

// ---- table ----
KilnResult KILN_CALL t_status(KilnSavesStatus* out) {
    if (!out || out->size < sizeof(KilnSavesStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_mu);
    *out = g_st;
    out->size = sizeof(KilnSavesStatus);
    out->features = (g_can_snapshot_stage.load() ? KILN_SAVES_CAN_SNAPSHOT_STAGE : 0u) | (g_can_request ? KILN_SAVES_CAN_REQUEST : 0u) | (g_can_write ? KILN_SAVES_CAN_WRITE : 0u) |
                    (g_can_load ? KILN_SAVES_CAN_LOAD : 0u) | (g_can_reason ? KILN_SAVES_CAN_REASON : 0u) |
                    (g_client ? KILN_SAVES_CLIENT_HOSTED : 0u) |
                    (g_can_write ? KILN_SAVES_CAN_STAGE_BARRIER : 0u);  // the barrier runs in the world write's hook
    out->autosave_interval_ns = g_autosave_ns;
    out->pending_request = g_pending_reason.load() ? 1 : 0;
    return KILN_OK;
}

KilnResult KILN_CALL t_request(uint32_t reason) {
    if (reason != KILN_SAVE_REASON_REQUEST && reason != KILN_SAVE_REASON_BACKUP) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_can_request) return KILN_ERR_UNAVAILABLE;  // before the world loaded the request waits (60 s at most)
    uint32_t expected = 0;
    if (g_pending_reason.compare_exchange_strong(expected, reason)) g_pending_since_ms.store(unix_ms());
    std::lock_guard lk(g_mu);
    g_st.pending_request = 1;
    return KILN_OK;
}

KilnResult KILN_CALL t_next_event(uint64_t after, KilnSaveEvent* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_mu);
    for (const auto& e : g_events)
        if (e.seq > after) {
            *out = g_stopped.seq > after && g_stopped.seq < e.seq ? g_stopped : e;
            return KILN_OK;
        }
    if (g_stopped.seq > after) return *out = g_stopped, KILN_OK;
    return KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL t_set_pump(KilnOwner, KilnSavesPumpFn fn, void* user, uint64_t* last_seq) {
    g_pump_user.store(user);
    g_pump.store(fn);
    std::lock_guard lk(g_mu);
    // A late pump still hears the stop. Do not replay other saves it missed.
    g_pumped_seq = g_seq;
    if (fn && g_stopped.seq) g_st.last_seq = g_stopped.seq = ++g_seq;
    if (last_seq) *last_seq = g_pumped_seq;
    return KILN_OK;
}

KilnResult KILN_CALL t_path(int32_t kind, char* buf, size_t cap, size_t* out_len) {
    std::string s;
    switch (kind) {
        case KILN_SAVES_PATH_SAVE_DIR: {
            std::lock_guard lk(g_mu);
            if (g_save_dir.empty()) return KILN_ERR_NOT_FOUND;
            s = u8s(g_save_dir);
            break;
        }
        case KILN_SAVES_PATH_WORLD_FILE: {
            std::lock_guard lk(g_mu);
            if (g_world_file.empty()) return KILN_ERR_NOT_FOUND;
            s = u8s(g_world_file);
            break;
        }
        case KILN_SAVES_PATH_DATA: s = u8s(g_data_root); break;
        case KILN_SAVES_PATH_BACKUPS: s = u8s(g_backups); break;
        default: return KILN_ERR_INVALID_ARGUMENT;
    }
    if (out_len) *out_len = s.size();
    if (!buf || cap < s.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, s.data(), s.size());
    return KILN_OK;
}

KilnResult KILN_CALL t_set_pump_interval(uint32_t steps) {
    g_pump_every.store(steps);
    return KILN_OK;
}

KilnResult KILN_CALL t_stage_progress(uint64_t issued, uint64_t done) {  // the pump (issued), the writer's thread (done)
    if (issued) g_stage.issued(issued);
    if (done) {
        const auto c = g_stage.done(done);
        if (c.caught_up) {  // after a world write went ahead without its staging: the first of a world session said, later ones counted
            const auto now = SteadyClock::now();
            const double ms = std::chrono::duration<double, std::milli>(now - c.went_ahead).count();
            if (g_notes.caught_up(ms, now) == ksaves::WaitNotes::Say::Full)
                logf(KILN_LOG_INFO, "saves: Kiln.Saves' writer caught up: staging %llu is on disk, %.1f s after the world write "
                     "that waited for it went ahead; the next world writes wait for the writer again",
                     static_cast<unsigned long long>(c.target), ms / 1000);
            log_wait_summary(now);
        }
    }
    return KILN_OK;
}

// kiln.internal.saves.io (saves_io_internal.h): Kiln.Saves' writer reports each job for the "saves" section.
KilnResult KILN_CALL t_io_report(const KilnSavesIoSample* sample) {
    return sample && g_io.job(*sample) ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
}
const KilnSavesIoInternalApi kIoTable = {{sizeof(KilnSavesIoInternalApi), KILN_SAVES_IO_INTERNAL_VERSION},
                                         sizeof(KilnSavesIoInternalApi), 0, &t_io_report};

size_t KILN_CALL saves_tick_section(char* out, size_t cap, void*) {  // once a minute, on the server world's thread
    try {
        const std::string s = g_io.section();
        if (s.empty() || s.size() > cap) return 0;
        std::memcpy(out, s.data(), s.size());
        return s.size();
    } catch (...) {
        return 0;
    }
}

// kiln.internal.saves.loading (saves_loading_internal.h): Kiln.Saves takes the load's event and says when it is done.
int32_t KILN_CALL t_loading_begin(uint64_t seq) { return g_loading.begin(seq) ? 1 : 0; }
void KILN_CALL t_loading_done(uint64_t seq) { g_loading.done(seq); }
const KilnSavesLoadingInternalApi kLoadingTable = {{sizeof(KilnSavesLoadingInternalApi), KILN_SAVES_LOADING_INTERNAL_VERSION},
                                                   sizeof(KilnSavesLoadingInternalApi), 0, &t_loading_begin, &t_loading_done};

// kiln.internal.saves.furniture (saves_furniture_internal.h): furniture the game has that holds items; null until the start has looked at the build.
const KilnSavesFurnitureInternalApi* g_furniture = nullptr;

// Kiln-internal tables for Kiln's managed services, handed over by name (Kiln's own services may resolve kiln.internal.*
// names; the managed host may not): the Gate's two (0.2.0-dev.32), resolved through this service's KilnApi; this
// service's own kiln.internal.saves.io (saves-io), .loading and .furniture, for Kiln.Saves; and kiln.world's
// kiln.internal.world.lifetime, whose retired() tells Kiln.Saves why a world object left. No other name.
const void* KILN_CALL t_gate_table(KilnStr name, uint32_t min_version) {
    static std::atomic<const void*> records{nullptr}, net{nullptr};
    const std::string_view n = name.ptr ? std::string_view(name.ptr, name.len) : std::string_view();
    if (n == KILN_SAVES_IO_INTERNAL_SERVICE) return min_version <= KILN_SAVES_IO_INTERNAL_VERSION ? &kIoTable : nullptr;
    if (n == KILN_SAVES_LOADING_INTERNAL_SERVICE)
        return min_version <= KILN_SAVES_LOADING_INTERNAL_VERSION ? &kLoadingTable : nullptr;
    if (n == KILN_SAVES_FURNITURE_INTERNAL_SERVICE)
        return min_version <= KILN_SAVES_FURNITURE_INTERNAL_VERSION ? g_furniture : nullptr;
    if (n == KILN_WORLD_LIFETIME_INTERNAL_SERVICE) {  // asked for each time: kiln.world publishes it, when it runs
        const void* t = g_api ? g_api->service(KilnStr{n.data(), n.size()}, KILN_WORLD_LIFETIME_INTERNAL_VERSION) : nullptr;
        return t && static_cast<const KilnServiceHeader*>(t)->version >= min_version ? t : nullptr;
    }
    std::atomic<const void*>* slot = n == KILN_GATE_RECORDS_SERVICE ? &records : n == KILN_GATE_NET_SERVICE ? &net : nullptr;
    if (!slot) return nullptr;
    const void* t = slot->load(std::memory_order_acquire);
    if (!t && g_api) {
        t = g_api->service(KilnStr{n.data(), n.size()}, 1);
        if (t) slot->store(t, std::memory_order_release);
    }
    if (!t || static_cast<const KilnServiceHeader*>(t)->version < min_version) return nullptr;
    return t;
}

void KILN_CALL t_terrain_note(uint32_t enlarged, uint32_t left_as_built) {
    std::lock_guard lk(g_mu);
    g_enlarged = enlarged;
    g_left_as_built = left_as_built;
}
const KilnSavesTerrainApi kTerrainTable = {{sizeof(KilnSavesTerrainApi), KILN_SAVES_TERRAIN_VERSION}, &t_terrain_note};

const KilnSavesApi kTable = {{sizeof(KilnSavesApi), KILN_SAVES_VERSION}, &t_status, &t_request, &t_next_event,
                             &t_set_pump, &t_path, &t_set_pump_interval, &t_stage_progress, &t_gate_table};

bool sym(const char* name, uintptr_t* out) { return g_api->symbol(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }
bool cst(const char* name, int64_t* out) { return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }
bool feat(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }

}  // namespace

// May run on a worker while the game owns the snapshot. Only the normal tick pump may call mods and chat.
void ksaves::saving_stopped(uint32_t reason) {
    SYSTEMTIME utc{};
    {
        std::lock_guard lk(g_mu);
        if (g_stopped.seq) return;
        GetSystemTime(&utc);
        g_stopped.size = sizeof g_stopped;
        g_stopped.kind = KILN_SAVE_EVENT_STOPPED;
        g_stopped.result = reason;
        g_stopped.unix_ms = unix_ms();
        g_stopped.step = g_step.load();
        g_st.last_seq = g_stopped.seq = ++g_seq;
    }
    logf(KILN_LOG_ERROR, "saves: world saving stopped at %04u-%02u-%02u %02u:%02u:%02u UTC (%s). Changes will be lost. "
         "Please restart the server from the last successful save.", utc.wYear, utc.wMonth, utc.wDay, utc.wHour, utc.wMinute, utc.wSecond,
         reason == KILN_SAVE_STOP_HOOK ? "a required save hook failed" : "a placed inventory could not be saved safely");
}

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    gf::bind_from(api);
    g_base = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    info->id = KilnStr{KILN_SAVES_SERVICE, sizeof(KILN_SAVES_SERVICE) - 1};
    info->version = KilnStr{"1", 1};
    g_st.size = sizeof g_st;

    g_game = u8p(core_path(KILN_PATH_GAME));
    g_client = api->side() == KILN_SIDE_CLIENT;
    if (g_client) {
        g_local_dir = local_save_dir();
        g_steam_dirs = steam_remote_dirs();
        g_save_dir = !g_steam_dirs.empty() ? g_steam_dirs.front() : g_local_dir;
    } else {
        g_save_dir = find_save_dir();
    }
    g_data_root = (u8p(core_path(KILN_PATH_DATA)) / "worlds").lexically_normal();
    g_backups = (u8p(core_path(KILN_PATH_KILN)) / "backups").lexically_normal();
    apply_staged_restore();
    // Identity before the game says anything: the newest world file's header (the dedicated server has one world; a
    // client has many and says which one it hosts when it loads it).
    if (auto f = g_client ? std::filesystem::path{} : newest_world_file(); !f.empty()) {
        Header h;
        if (read_header(f, &h) && !zero16(h.guid)) {
            g_world_file = f;
            std::memcpy(g_st.world_guid, h.guid, 16);
            g_st.has_guid = 1;
            g_st.revision = h.revision;
            g_st.world_unix = h.unix_s;
        }
    }

    g_can_write = feat("saves.write") && gf::saves::save2WriteWorld::is_resolved() && cst("saves/s2.result", &O.s2_result) &&
                  cst("saves/s2.guid", &O.s2_guid) && cst("saves/s2.rev_rel", &O.s2_rev_rel) &&
                  cst("saves/s2.slot", &O.s2_slot);
    g_can_load = feat("saves.load") && gf::saves::loadSavegameStep::is_resolved() &&
                 cst("saves/inst.slot_valid", &O.inst_slot_valid) && cst("saves/inst.save2", &O.inst_save2);
    g_can_request = feat("saves.request") && gf::saves::requestServerSave::is_resolved() &&
                    cst("saves/inst.save_block", &O.inst_save_block) && cst("saves/inst.save_sys", &O.inst_save_sys) &&
                    cst("saves/ss.state", &O.ss_state) && cst("saves/ss.flags", &O.ss_flags) &&
                    cst("saves/inst.last_request", &O.inst_last_request);
    int64_t lo = 0, hi = 0;
    g_can_reason = g_can_request && feat("saves.reasons") && sym("saves/RetAutosave", &g_ret_autosave) &&
                   sym("saves/RetShutdown", &g_ret_shutdown) && sym("saves/RetPlayerLeave", &g_ret_player_left) &&
                   cst("saves/autosave.lo", &lo) && cst("saves/autosave.hi", &hi);
    if (g_can_reason) g_autosave_ns = (hi << 32) | (lo & 0xFFFFFFFFll);
    g_can_wait_jobs = feat("tick.wait_jobs") && gf::core::waitWorldJobs::is_resolved();

    if (!g_can_request && !g_can_write) {
        logf(KILN_LOG_WARN, "saves: features saves.request and saves.write are unavailable on this build; kiln.saves is off");
        return KILN_ERR_UNAVAILABLE;
    }
    const uintptr_t req = gf::saves::requestServerSave::address();
    const uintptr_t write = gf::saves::save2WriteWorld::address();
    const uintptr_t load = gf::saves::loadSavegameStep::address();
    auto& s = subs();
    if (g_can_write) {
        s.write_after = gf::saves::save2WriteWorld::after(owner, &on_write_after, 0, 0, "saves/Save2WriteWorld.after");
        s.write_before = s.write_after.ok()
                             ? gf::saves::save2WriteWorld::before(owner, &on_write_before, 0, 0, "saves/Save2WriteWorld.before")
                             : gf::Subscription{};
        if (!s.write_before || !s.write_after) {
            s.write_before.reset();
            s.write_after.reset();
            logf(KILN_LOG_ERROR, "saves: hooking save2WriteWorld at rva 0x%llx failed",
                 static_cast<unsigned long long>(write ? write - g_base : 0));
            g_can_write = false;
        }
    }
    if (g_can_load) {
        s.load_observe = gf::saves::loadSavegameStep::observe(owner, &on_load_observe, 0, 0, "saves/LoadSavegameStep");
        if (!s.load_observe) {
            logf(KILN_LOG_ERROR, "saves: hooking loadSavegameStep at rva 0x%llx failed",
                 static_cast<unsigned long long>(load ? load - g_base : 0));
            g_can_load = false;
        }
    }
    if (g_can_load && g_can_write) {  // the save's identity is read through the world write's offsets
        s.load_before = gf::saves::loadSavegameStep::before(owner, &on_load_before, 0, 0, "saves/LoadSavegameStep.before");
        if (!s.load_before)
            logf(KILN_LOG_WARN, "saves: the load step's Pre hook failed: no stand-ins for placed things on this build");
    }
    if (g_can_request) {
        s.request_after = gf::saves::requestServerSave::after(owner, &on_request_after, 0, 0, "saves/RequestServerSave.after");
        s.request_before = s.request_after.ok()
                               ? gf::saves::requestServerSave::before(owner, &on_request_before, 0, 0, "saves/RequestServerSave.before")
                               : gf::Subscription{};
        if (!s.request_before || !s.request_after) {
            s.request_before.reset();
            s.request_after.reset();
            logf(KILN_LOG_ERROR, "saves: hooking requestServerSave at rva 0x%llx failed",
                 static_cast<unsigned long long>(req ? req - g_base : 0));
            g_can_request = g_can_reason = false;
        }
    }
    g_can_buffer = g_can_write && feat("saves.buffer") && cst("saves/container.buffer", &O.container_buffer) &&
                   O.container_buffer > 0;
    g_can_retries = g_can_write && g_can_request && feat("saves.retries") && cst("saves/ss.retries", &O.ss_retries) &&
                    cst("saves/ss.retry_limit", &O.ss_retry_limit) && O.ss_retries > 0 && O.ss_retry_limit > 0;
    if (g_can_buffer &&
        api->register_service(owner, KilnStr{KILN_SAVES_TERRAIN_SERVICE, sizeof(KILN_SAVES_TERRAIN_SERVICE) - 1},
                              &kTerrainTable) != KILN_OK)
        logf(KILN_LOG_WARN, "saves: kiln.build can't report its terrain pass; the save-size line comes without it");
    g_furniture = ksaves::furniture::start(api, owner);
    KilnHandle h = 0;
    api->subscribe_world(owner, &on_world, nullptr, &h);
    g_log_time = static_cast<const KilnLogApi*>(api->service(KilnStr{KILN_LOG_SERVICE, sizeof(KILN_LOG_SERVICE) - 1}, 1));
    if (g_log_time && g_log_time->header.size < sizeof(KilnLogApi)) g_log_time = nullptr;
    if (api->subscribe_log(owner, &on_game_log, nullptr, &h) != KILN_OK)
        logf(KILN_LOG_WARN, "saves: the game's log is not readable: the shutdown is seen only by its save request's reason and the world's stop");
    api->subscribe_tick(owner, KILN_TICK_PRE, &on_pre, nullptr, &h);
    // The "saves" section of the server world's tick-stats.jsonl (saves-io), as kiln.net's "net" one: off without the
    // core's kiln.internal.tickstats (an older core), which changes nothing else.
    bool section = false;
    const auto* ts = static_cast<const KilnTickStatsInternalApi*>(api->service(
        KilnStr{KILN_TICKSTATS_INTERNAL_SERVICE, sizeof(KILN_TICKSTATS_INTERNAL_SERVICE) - 1}, KILN_TICKSTATS_INTERNAL_VERSION));
    if (ts && ts->header.version == KILN_TICKSTATS_INTERNAL_VERSION &&
        ts->header.size >= offsetof(KilnTickStatsInternalApi, add_section) + sizeof ts->add_section && ts->add_section) {
        KilnHandle sh = 0;
        section = ts->add_section(owner, "saves", &saves_tick_section, nullptr, &sh) == KILN_OK;
    }
    g_can_snapshot_stage.store(g_can_request && g_can_write && g_can_wait_jobs &&
        api->subscribe_tick(owner, KILN_TICK_POST, &on_post, nullptr, &h) == KILN_OK);
    if (g_client) {
        std::string dirs;
        for (const auto& d : g_steam_dirs) dirs += (dirs.empty() ? "" : ", ") + u8s(d);
        logf(KILN_LOG_INFO, "saves: game client: world files in the Steam cloud folder(s) %s and the local folder %s "
             "(read only; staged restores are refused)", dirs.empty() ? "(none found)" : dirs.c_str(),
             g_local_dir.empty() ? "(unknown)" : u8s(g_local_dir).c_str());
    }
    logf(KILN_LOG_INFO,
         "saves: hooks request %s (rva 0x%llx), write %s (rva 0x%llx), load %s (rva 0x%llx), reasons %s, autosave every "
         "%.1f s; save dir %s; world %s rev %u (from %s); tick-stats \"saves\" section %s",
         g_can_request ? "on" : "off", static_cast<unsigned long long>(req ? req - g_base : 0),
         g_can_write ? "on" : "off", static_cast<unsigned long long>(write ? write - g_base : 0),
         g_can_load ? "on" : "off", static_cast<unsigned long long>(load ? load - g_base : 0),
         g_can_reason ? "on" : "off", static_cast<double>(g_autosave_ns) / 1e9, u8s(g_save_dir).c_str(),
         g_st.has_guid ? guid_text(g_st.world_guid).c_str() : "(no world file yet)", g_st.revision,
         g_world_file.empty() ? "-" : u8s(g_world_file.filename()).c_str(), section ? "on" : "off (no kiln.internal.tickstats)");
    return api->register_service(owner, KilnStr{KILN_SAVES_SERVICE, sizeof(KILN_SAVES_SERVICE) - 1}, &kTable);
}
