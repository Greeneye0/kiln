// SPDX-License-Identifier: MIT
// Tests the production on_io_create_override from hooks.cpp (io_create.inc, cut out by run.sh) over the real
// GameFunctionsCore: appending Kiln's container, restoring cfg->paths/cfg->count, I/O ring warning, and
// downstream fallback retry when the game's AsyncIoCreate refuses Kiln's container. 0.2.0-dev.33.13: Kiln's import hooks
// are checked (reassert_content_imports) once for the kfc queue, before the game makes it, and never for another queue;
// a queue whose container never joined the port is warned about truthfully: Kiln never saw its container opened (another
// DLL replaced Kiln's CreateFileW hook: no I/O ring advice), or it did (the I/O ring wording).
#include "../container_disk.h"
#include "../iat_reassert.h"
#include <atomic>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <iostream>
#include <mutex>
#include <latch>
#include <memory>
#include <thread>
#include <string>
#include <vector>

#include "game_functions/assets.g.h"
#include "services/game_functions_core.h"

using HANDLE = void*;

namespace {
std::vector<std::string> g_logs;
void log_line(char kind, const char* fmt, ...) {
    char b[1024];  // as kiln.assets' logf
    va_list a;
    va_start(a, fmt);
    std::vsnprintf(b, sizeof b, fmt, a);
    va_end(a);
    g_logs.push_back(std::string(1, kind) + " " + b);
}
}  // namespace

#define LOGI(...) log_line('I', __VA_ARGS__)
#define LOGW(...) log_line('W', __VA_ARGS__)
#define LOGE(...) log_line('E', __VA_ARGS__)

namespace ka {
namespace gf = kiln::gate::functions;
KilnOwner g_self = 1;
std::atomic<uint16_t> g_container_index{0xFFFF};
int queue_state = -1;
void disk_report_queue() { queue_state = disk::active().load()->queue() == disk::Queue::Live; }
std::atomic<HANDLE> g_port{nullptr};
bool g_hidden = true;  // the start's I/O ring decision (assets.cpp's ioring_hidden): hidden = Kiln serves files
int g_decisions = 0;
bool ioring_hidden() {
    ++g_decisions;
    return g_hidden;
}
// The disk container (assets.disk_container): the decision's path ("" when this start does not use it) and what
// hk_CreateFileW reads (defined beside it in hooks.cpp, outside io_create.inc).
std::string g_disk_test_path;
const std::string& ioring_disk_path() { return g_disk_test_path; }
std::wstring widen(const std::string& s) { return std::wstring(s.begin(), s.end()); }
std::atomic<bool> g_disk_on{false};
std::wstring g_disk_path;
std::atomic<HANDLE> g_disk_open{nullptr};
// hk_CreateFileW's count of the game's opens of Kiln's container (defined beside it in hooks.cpp, outside io_create.inc),
// and reassert_content_imports (after patch_iat): counted, with what the test says it found.
std::atomic<uint32_t> g_container_opens{0};
int g_reasserts = 0;
ImportCheck g_reassert_found;
ImportCheck reassert_content_imports() {
    ++g_reasserts;
    return g_reassert_found;
}
#include "io_create.inc"
}  // namespace ka

namespace {
int failures = 0;
void check(bool ok, const std::string& what) {
    std::cout << (ok ? "PASS " : "FAIL ") << what << "\n";
    if (!ok) ++failures;
}

bool log_has(char kind, const char* needle) {
    for (const auto& l : g_logs) {
        if (!l.empty() && l[0] == kind && l.find(needle) != std::string::npos) return true;
    }
    return false;
}
}  // namespace

int main() {
    namespace gf = kiln::gate::functions;

    constexpr uintptr_t kEntryAddr = 0x4000;
    constexpr uintptr_t kContAddr = 0x4001;

    struct FakeGame {
        kiln::gate::GameFunctionsCore* core = nullptr;
        uint32_t func_idx = 0;
        int orig_calls = 0;
        int cont_calls = 0;
        int reentries = 0;
        bool fail_with_kiln_container = false;
        bool fail_all = false;
        bool open_disk = false;
        // the game opens Kiln's legacy container through its CreateFileW import, and Kiln's hook sees it (false: the
        // import went past Kiln's hook, as with another DLL's function in the slot)
        bool kiln_sees_open = false;
        std::latch *entered = nullptr, *resume = nullptr;
        bool fault_initial_with_stale_rax = false;
        void* ok_queue = reinterpret_cast<void*>(0x123400);
        void* fallback_queue = reinterpret_cast<void*>(0x567800);
        std::vector<std::vector<std::string>> seen_paths;
        std::vector<int> reasserts_seen;  // reassert_content_imports' calls so far, at each call of the game's function

        void* run(void*, ka::IoCfg* cfg) {
            ++orig_calls;
            reasserts_seen.push_back(ka::g_reasserts);
            std::vector<std::string> snap;
            if (cfg && cfg->paths) {
                for (uint64_t i = 0; i < cfg->count; ++i)
                    snap.emplace_back(cfg->paths[i].ptr, cfg->paths[i].len);
            }
            if (kiln_sees_open && !snap.empty() && snap.back() == ka::g_container_utf8) ka::g_container_opens.fetch_add(2);
            seen_paths.push_back(snap);
            if (cfg && cfg->count == 3 && !ka::g_disk_test_path.empty() && ka::g_container_index != 0xFFFF)
                log_line('E', "published before open");
            if (open_disk && cfg && cfg->count > 1 && snap.back() == ka::g_disk_test_path) ka::g_disk_open.store(reinterpret_cast<HANDLE>(0x99));
            if (entered) {
                auto* e = entered;
                entered = nullptr;
                e->count_down();
                resume->wait();
            }
            if (fail_all) return nullptr;
            if (fail_with_kiln_container && cfg && cfg->count > 1) return nullptr;
            return (fail_with_kiln_container && cfg && cfg->count == 1) ? fallback_queue : ok_queue;
        }
    } game;

    kiln::gate::GameFunctionsEnv env{};
    env.side = KILN_SIDE_CLIENT;
    env.ctx = &game;
    env.resolve_symbol = [](void*, std::string_view name, uintptr_t* out) -> bool {
        if (name == "assets/AsyncIoCreate") {
            *out = kEntryAddr;
            return true;
        }
        return false;
    };
    env.feature_on = [](void*, std::string_view) -> bool { return true; };
    env.owner_alive = [](void*, KilnOwner) -> bool { return true; };
    env.owner_name = [](void*, KilnOwner) -> std::string { return "kiln.assets"; };
    env.install_entry_hook = [](void* c, uint32_t func_idx, uintptr_t, uint32_t, uint32_t, bool, KilnTypedFn, void*,
                                KilnHandle* out) -> KilnResult {
        static_cast<FakeGame*>(c)->func_idx = func_idx;
        *out = 77;
        return KILN_OK;
    };
    env.entry_continuation = [](void*, KilnHandle h) -> uintptr_t { return h == 77 ? kContAddr : 0; };
    env.call_original_frame = [](void* c, KilnCallFrame* f) -> KilnResult {
        auto* g = static_cast<FakeGame*>(c);
        if (g->fault_initial_with_stale_rax) {
            ++g->orig_calls;
            f->rax = 0xDEADBEEFull;
            return KILN_GF_ERR_FAULTED;
        }
        void* r = g->run(reinterpret_cast<void*>(f->gpr[0]), reinterpret_cast<ka::IoCfg*>(f->gpr[1]));
        f->rax = reinterpret_cast<uintptr_t>(r);
        return KILN_OK;
    };
    env.call_with_frame = [](void* c, uintptr_t target, KilnCallFrame* f, uint32_t) -> bool {
        auto* g = static_cast<FakeGame*>(c);
        if (target == kEntryAddr) {
            ++g->reentries;
            return g->core->dispatch_entry(g->func_idx, f, 0) == KILN_OK;
        }
        if (target == kContAddr) {
            ++g->cont_calls;
            void* r = g->run(reinterpret_cast<void*>(f->gpr[0]), reinterpret_cast<ka::IoCfg*>(f->gpr[1]));
            f->rax = reinterpret_cast<uintptr_t>(r);
            return true;
        }
        return false;
    };

    kiln::gate::GameFunctionsCore core(env);
    game.core = &core;
    gf::bind(core.table());

    auto sub = gf::assets::asyncIoCreate::override_fn(ka::g_self, &ka::on_io_create_override, 0, 0,
                                                      "assets/AsyncIoCreate");
    check(static_cast<bool>(sub), "io_create.subscribe: override_fn installed");

    auto invoke_live = [&](void* platform, ka::IoCfg* cfg) -> void* {
        KilnCallFrame f{};
        f.gpr[0] = reinterpret_cast<uintptr_t>(platform);
        f.gpr[1] = reinterpret_cast<uintptr_t>(cfg);
        const KilnResult rc = core.dispatch_entry(game.func_idx, &f, 0);
        return rc == KILN_OK ? reinterpret_cast<void*>(f.rax) : nullptr;
    };

    ka::g_container_utf8 = "C:\\kiln\\data\\assets\\kiln-content.dat";

    // 1. Non-KFC config passes through unchanged, and Kiln's import slots are not checked for it.
    {
        g_logs.clear();
        game.orig_calls = game.cont_calls = game.reentries = 0;
        game.seen_paths.clear();
        game.reasserts_seen.clear();
        ka::g_reasserts = 0;
        ka::g_container_index = 0xFFFF;
        ka::IoPath p[1] = {{"audio_bank.dat", 14}};
        ka::IoCfg cfg{p, 1};
        void* q = invoke_live(reinterpret_cast<void*>(1), &cfg);
        check(q == game.ok_queue && game.orig_calls == 1 && cfg.paths == p && cfg.count == 1 &&
                  ka::g_container_index == 0xFFFF && game.seen_paths[0].size() == 1,
              "io_create.non_kfc: passes through unchanged");
        check(ka::g_reasserts == 0 && game.reasserts_seen == std::vector<int>{0},
              "io_create.reassert: another queue never checks Kiln's import slots");
    }

    // 2. KFC config happy path with IOCP joined: appends Kiln's container, restores cfg, no ring warning. Kiln's import
    //    slots are checked once, before the game's function runs.
    {
        g_logs.clear();
        game.orig_calls = game.cont_calls = game.reentries = 0;
        game.seen_paths.clear();
        game.reasserts_seen.clear();
        ka::g_reasserts = 0;
        ka::g_container_index = 0xFFFF;
        ka::g_port.store(reinterpret_cast<HANDLE>(0x999));
        ka::IoPath p[1] = {{"enshrouded_000.dat", 18}};
        ka::IoCfg cfg{p, 1};
        void* q = invoke_live(reinterpret_cast<void*>(1), &cfg);
        check(q == game.ok_queue && game.orig_calls == 1 && game.cont_calls == 0 && cfg.paths == p && cfg.count == 1 &&
                  ka::g_container_index == 1 && game.seen_paths[0].size() == 2 &&
                  game.seen_paths[0][1] == ka::g_container_utf8 && !log_has('W', "I/O ring"),
              "io_create.kfc_ok: appends container, restores cfg, sets container index 1");
        check(ka::g_reasserts == 1 && game.reasserts_seen == std::vector<int>{1},
              "io_create.reassert: the kfc queue checks Kiln's import slots once, before the game's function runs");
        check(!log_has('W', "never saw"), "io_create.kfc_ok: a joined container gets no warning");
    }

    // 3. KFC config happy path without IOCP port. The warning says what Kiln knows: (a) the game opened Kiln's container
    //    through Kiln's hook and it did not join: the I/O ring wording; (b) the same, and Kiln had found GetProcAddress put
    //    back (the ring lookup's import): said too; (c) Kiln never saw the open: another DLL replaced Kiln's CreateFileW
    //    hook (Ultimate ASI Loader), no I/O ring advice.
    {
        g_logs.clear();
        ka::g_port.store(nullptr);
        ka::g_reasserts = 0;
        game.reasserts_seen.clear();
        game.kiln_sees_open = true;
        ka::IoPath p[1] = {{"enshrouded_000.dat", 18}};
        ka::IoCfg cfg{p, 1};
        void* q = invoke_live(reinterpret_cast<void*>(1), &cfg);
        check(q == game.ok_queue && log_has('W', "--disable-ioring") && log_has('W', "did not join") && !log_has('W', "never saw") &&
                  !log_has('W', "GetProcAddress"),
              "io_create.kfc_no_port.opened: the I/O ring warning when the opened container did not join IOCP");
        check(ka::g_reasserts == 1 && game.reasserts_seen == std::vector<int>{1}, "io_create.kfc_no_port: checked once, first");

        g_logs.clear();
        ka::g_reassert_found = ka::ImportCheck{};
        ka::g_reassert_found.put_back = 1;
        ka::g_reassert_found.get_proc_address_put_back = true;
        (void)invoke_live(reinterpret_cast<void*>(1), &cfg);
        check(log_has('W', "--disable-ioring") &&
                  log_has('W', "GetProcAddress put back over its hook in the game's imports (likely Ultimate ASI Loader)") &&
                  log_has('W', "Load after Kiln and ShroudForge"),
              "io_create.kfc_no_port.opened: GetProcAddress found put back is said too");
        ka::g_reassert_found = ka::ImportCheck{};

        g_logs.clear();
        game.kiln_sees_open = false;
        ka::g_reassert_found.foreign = 1;  // another DLL's function in the CreateFileW slot, left alone
        (void)invoke_live(reinterpret_cast<void*>(1), &cfg);
        check(log_has('W', "Kiln never saw the game open its container (C:\\kiln\\data\\assets\\kiln-content.dat)") &&
                  log_has('W', "another DLL (such as Ultimate ASI Loader) replaced Kiln's CreateFileW hook") &&
                  log_has('W', "Turn on \"Load after Kiln and ShroudForge\" for that DLL") && log_has('W', "mods' models stay invisible"),
              "io_create.kfc_no_port.never_opened: Kiln never saw the open: names the CreateFileW hook and the switch");
        check(!log_has('W', "--disable-ioring") && !log_has('W', "I/O ring") && !log_has('W', "did not join"),
              "io_create.kfc_no_port.never_opened: no I/O ring blame, no --disable-ioring advice");
        // an open seen by an earlier queue does not count for this one
        g_logs.clear();
        ka::g_container_opens.store(5);
        (void)invoke_live(reinterpret_cast<void*>(1), &cfg);
        check(log_has('W', "Kiln never saw the game open its container") && !log_has('W', "--disable-ioring"),
              "io_create.kfc_no_port.never_opened: only this queue's opens count");
        ka::g_reassert_found = ka::ImportCheck{};
    }

    // 4. Fallback retry when AsyncIoCreate refuses Kiln's container: restores cfg, resets index, retries downstream of
    // Kiln's override (call_downstream below 0, as the old hook's continuation): a subscriber below Kiln's sees the retry,
    // one above it does not.
    {
        g_logs.clear();
        game.orig_calls = game.cont_calls = game.reentries = 0;
        game.seen_paths.clear();
        game.reasserts_seen.clear();
        ka::g_reasserts = 0;
        game.fail_with_kiln_container = true;
        ka::g_container_index = 0xFFFF;
        ka::IoPath p[1] = {{"enshrouded_000.dat", 18}};
        ka::IoCfg cfg{p, 1};
        int above = 0, below = 0;
        auto hi = gf::assets::asyncIoCreate::before(KilnOwner{2}, [&](gf::assets::asyncIoCreate::BeforeEvent&) { ++above; }, 10);
        auto lo = gf::assets::asyncIoCreate::before(KilnOwner{2}, [&](gf::assets::asyncIoCreate::BeforeEvent&) { ++below; }, -10);
        check(hi && lo, "io_create.fallback_retry: two other subscribers installed");
        void* q = invoke_live(reinterpret_cast<void*>(1), &cfg);
        check(above == 1 && below == 2,
              "io_create.fallback_retry: the retry runs downstream of Kiln's override (below: 2 calls, above: 1)");
        hi.reset();
        lo.reset();
        check(q == game.fallback_queue && game.orig_calls == 2 && game.cont_calls == 1 && game.reentries == 0 &&
                  cfg.paths == p && cfg.count == 1 && ka::g_container_index == 0xFFFF &&
                  game.seen_paths.size() == 2 && game.seen_paths[0].size() == 2 && game.seen_paths[1].size() == 1 &&
                  log_has('E', "refused Kiln's container"),
              "io_create.fallback_retry: restores cfg, resets index, retries downstream without re-entry, returns queue");
        check(ka::g_reasserts == 1 && game.reasserts_seen == std::vector<int>{1, 1},
              "io_create.reassert: checked once before the first call; the downstream retry does not check again");
        game.fail_with_kiln_container = false;
    }

    // 5. Double failure (both initial and retry return nullptr): returns nullptr cleanly with cfg restored.
    {
        g_logs.clear();
        game.orig_calls = game.cont_calls = game.reentries = 0;
        game.seen_paths.clear();
        game.fail_all = true;
        ka::IoPath p[1] = {{"enshrouded_000.dat", 18}};
        ka::IoCfg cfg{p, 1};
        void* q = invoke_live(reinterpret_cast<void*>(1), &cfg);
        check(q == nullptr && game.orig_calls == 2 && game.cont_calls == 1 && game.reentries == 0 &&
                  cfg.paths == p && cfg.count == 1 && ka::g_container_index == 0xFFFF,
              "io_create.double_fail: returns nullptr cleanly with cfg restored");
        game.fail_all = false;
    }

    // 6. Non-OK status from call_original with stale non-null rax: ignores stale rax, restores cfg, resets index,
    //    retries downstream, and sets frame->rax cleanly (matching live entry_trampoline which returns frame->rax).
    {
        g_logs.clear();
        game.orig_calls = game.cont_calls = game.reentries = 0;
        game.seen_paths.clear();
        game.fault_initial_with_stale_rax = true;
        game.fail_with_kiln_container = true;
        ka::g_container_index = 0xFFFF;
        ka::IoPath p[1] = {{"enshrouded_000.dat", 18}};
        ka::IoCfg cfg{p, 1};
        KilnCallFrame f{};
        f.gpr[0] = 1;
        f.gpr[1] = reinterpret_cast<uintptr_t>(&cfg);
        (void)core.dispatch_entry(game.func_idx, &f, 0);
        void* q = reinterpret_cast<void*>(f.rax);
        game.fault_initial_with_stale_rax = false;
        game.fail_with_kiln_container = false;
        check(q == game.fallback_queue && game.orig_calls == 2 && game.cont_calls == 1 && game.reentries == 0 &&
                  cfg.paths == p && cfg.count == 1 && ka::g_container_index == 0xFFFF &&
                  game.seen_paths.size() == 1 && game.seen_paths[0].size() == 1,
              "io_create.orig_fault_retry: ignores stale rax, restores cfg, retries downstream, returns fallback queue");
    }

    // 7. Malformed null path entry passes through safely without UB.
    {
        g_logs.clear();
        game.orig_calls = game.cont_calls = game.reentries = 0;
        game.seen_paths.clear();
        ka::g_container_index = 0xFFFF;
        ka::IoPath p[1] = {{nullptr, 0}};
        ka::IoCfg cfg{p, 1};
        void* q = invoke_live(reinterpret_cast<void*>(1), &cfg);
        check(q == game.ok_queue && game.orig_calls == 1 && cfg.paths == p && cfg.count == 1 &&
                  ka::g_container_index == 0xFFFF,
              "io_create.null_path_ptr: passes through safely without UB");
    }

    // 8. mel-1211b: nothing for Kiln to serve this start: the game's queue as the game makes it (its own containers only,
    //    on the I/O ring where it has one), Kiln's container left out, and no ring warning.
    {
        g_logs.clear();
        game.orig_calls = game.cont_calls = game.reentries = 0;
        game.seen_paths.clear();
        game.fail_with_kiln_container = false;
        game.fail_all = false;
        game.fault_initial_with_stale_rax = false;
        ka::g_container_index = 0xFFFF;
        ka::g_port.store(nullptr);
        ka::g_hidden = false;
        ka::g_decisions = 0;
        ka::g_reasserts = 0;
        game.reasserts_seen.clear();
        ka::IoPath p[2] = {{"enshrouded_000.dat", 18}, {"enshrouded_001.dat", 18}};
        ka::IoCfg cfg{p, 2};
        void* q = invoke_live(reinterpret_cast<void*>(1), &cfg);
        check(q == game.ok_queue && game.orig_calls == 1 && game.cont_calls == 0 && cfg.paths == p && cfg.count == 2 &&
                  ka::g_container_index == 0xFFFF && game.seen_paths.size() == 1 && game.seen_paths[0].size() == 2 &&
                  game.seen_paths[0][1] == "enshrouded_001.dat" && ka::g_decisions == 1 && !log_has('W', "I/O ring") &&
                  log_has('I', "Kiln's left out") && ka::g_game_containers.size() == 2 && !log_has('W', "never saw"),
              "io_create.nothing_to_serve: the game's own queue, Kiln's container left out, no ring warning");
        check(game.reasserts_seen == std::vector<int>{1},
              "io_create.reassert: the game's own kfc queue gets Kiln's hooks back first too (they pass its files through)");
        // a queue of another kind (not the kfc containers) never asks for the decision
        ka::g_decisions = 0;
        ka::IoPath o[1] = {{"audio_bank.dat", 14}};
        ka::IoCfg ocfg{o, 1};
        (void)invoke_live(reinterpret_cast<void*>(1), &ocfg);
        check(ka::g_decisions == 0, "io_create.nothing_to_serve: another queue does not decide");
        check(ka::g_reasserts == 1, "io_create.reassert: another queue does not check the import slots");
        ka::g_hidden = true;
    }

    // 9. dev.33 assets.disk_container ("ioRing": "disk"): the ring stays (not hidden) and the queue gets Kiln's own file in
    //    place of the empty legacy container; hk_CreateFileW is armed for that path (the game's open shares writing).
    {
        g_logs.clear();
        game.orig_calls = game.cont_calls = game.reentries = 0;
        game.seen_paths.clear();
        ka::g_container_index = 0xFFFF;
        ka::g_port.store(nullptr);
        ka::g_hidden = false;
        ka::g_disk_on.store(false);
        ka::g_disk_open.store(nullptr);
        ka::g_disk_test_path = "C:\\kiln\\data\\assets\\kiln-content-4242-1f.dat";
        ka::IoPath p[2] = {{"enshrouded_000.dat", 18}, {"enshrouded_001.dat", 18}};
        ka::IoCfg cfg{p, 2};
        // Independent starts for each lifecycle. A production generation is never reset.
        ka::disk::Container first_run(nullptr, "a"), missing(nullptr, "b"), failed(nullptr, "c"), overlap(nullptr, "d");
        ka::disk::active().store(&first_run);
        game.open_disk = true;
        ka::g_reasserts = 0;
        game.reasserts_seen.clear();
        void* q = invoke_live(reinterpret_cast<void*>(1), &cfg);
        check(game.reasserts_seen == std::vector<int>{1},
              "io_create.reassert: the disk queue gets Kiln's hooks back first (hk_CreateFileW shares the disk file)");
        check(q == game.ok_queue && game.seen_paths.size() == 1 && game.seen_paths[0].size() == 3 &&
                  game.seen_paths[0][2] == ka::g_disk_test_path && ka::g_container_index == 2 && cfg.paths == p && cfg.count == 2,
              "io_create.disk: the queue gets Kiln's disk file as #2, cfg restored");
        check(ka::queue_state == 1 && !log_has('E', "published before open"), "io_create.disk: admission follows the open");
        check(ka::g_disk_on.load() && ka::g_disk_path == ka::widen(ka::g_disk_test_path),
              "io_create.disk: hk_CreateFileW is armed for the disk file's path");
        check(!log_has('W', "I/O ring") && !log_has('W', "did not join") && !log_has('W', "never saw") && log_has('I', "on disk"),
              "io_create.disk: no completion-port warning (the ring reads the file itself)");
        // An earlier successful queue can still read the global map. A second KFC queue
        // cannot use a different index, even when it successfully opens a new handle.
        ka::IoCfg replacement{p, 1};
        check(invoke_live(reinterpret_cast<void*>(1), &replacement) == game.ok_queue &&
                  game.seen_paths.back().size() == 1 && ka::g_container_index == 0xFFFF &&
                  !ka::g_disk_open.load() && ka::queue_state == 0,
              "io_create.disk: a second live queue withdraws the map and receives only its own archives");
        // the game did not open it: said, so a missing open is never a silent success
        g_logs.clear();
        game.seen_paths.clear();
        ka::disk::active().store(&missing);
        game.open_disk = false;
        (void)invoke_live(reinterpret_cast<void*>(1), &cfg);
        check(log_has('W', "no unbuffered overlapped read handle"), "io_create.disk: a queue that never opened the file is warned");
        check(ka::queue_state == 0 && ka::g_container_index == 0xFFFF, "io_create.disk: no map entries without a game read handle");
        game.fail_with_kiln_container = true;
        ka::disk::active().store(&failed);
        ka::queue_state = -1;
        game.open_disk = true;  // the game can open the file and still fail to make the queue
        ka::IoCfg one{p, 1};
        check(invoke_live(reinterpret_cast<void*>(1), &one) == game.fallback_queue &&
                  ka::queue_state == 0 && ka::g_container_index == 0xFFFF, "io_create.disk: fallback refuses disk admission");
        check(!ka::g_disk_open.load(), "io_create.disk: a failed queue cannot keep its candidate open in status");
        game.open_disk = false;
        game.fail_with_kiln_container = false;
        ka::disk::active().store(&overlap);
        // The old queue returns last. No reader can disambiguate the two queues.
        std::latch entered(1), resume(1);
        game.entered = &entered;
        game.resume = &resume;
        std::thread first([&] { invoke_live(reinterpret_cast<void*>(1), &one); });
        entered.wait();
        game.open_disk = true;
        (void)invoke_live(reinterpret_cast<void*>(1), &cfg);
        resume.count_down();
        first.join();
        check(ka::queue_state == 0 && ka::g_container_index == 0xFFFF && !ka::g_disk_open.load(),
              "io_create.disk: overlapping queues cannot share a global index even when the older call finishes last");
        game.open_disk = false;
        // a hidden ring without the disk keeps the legacy container (the existing path, unchanged)
        g_logs.clear();
        game.seen_paths.clear();
        ka::g_container_index = 0xFFFF;
        ka::disk::active().store(nullptr);
        ka::g_disk_test_path.clear();
        ka::g_disk_on.store(false);
        ka::g_hidden = true;
        (void)invoke_live(reinterpret_cast<void*>(1), &cfg);
        check(game.seen_paths.size() == 1 && game.seen_paths[0].size() == 3 && game.seen_paths[0][2] == ka::g_container_utf8 &&
                  !ka::g_disk_on.load(),
              "io_create.disk: without the disk the hidden ring keeps the legacy container");
    }

    sub.reset();
    return failures ? 1 : 0;
}
