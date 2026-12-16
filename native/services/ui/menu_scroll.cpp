// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json (outlines, the overlay, Kiln's
// menu lines; nothing of it reaches another player); DESIGN 8.1 G15)
// gate: raw-function resolves non-function global data pointer ui/UiApp via api->symbol; all UI functions and mid-hooks use kiln::gate::functions
// kiln.ui: the pause menu in the game's own scroll view, an experiment (menu_scroll.h has the rules and the reasons;
// docs/re/game-ui.md "Layout and scrolling" the evidence). Feature ui.menu_scroll (sigdb client.d/ui.json).
//
// Two mid-function hooks in the pause menu's builder, both on the UI thread inside one builder call:
//  - ui/SystemMenuColumnOpened: the column frame (a vertical stack, the builder's local at rbp+sysmenu.column) is set
//    up and has no child yet. When the menu runs off its space (menu_scroll::wants: by height since dev.29), Kiln
//    begins the game's scrolling layout there exactly as the credits do (parameters from ScrollParamsInit, a 4-byte
//    state block on the column's node, ScrollLayoutBegin(layout, 1, state, 0, params), the scroll speed) and opens a
//    vertical stack in it for the menu's own children (aligned and sized as the column's children are).
//  - ui/SystemMenuColumnClosing: right before the builder closes the column. Kiln closes its stack and ends the
//    scroll view begun in the same call, then reads the heights (the column's, the rows') and decides for the next
//    calls.
// There is no jump out of the builder between the two sites and none into the code between them (static analysis of
// 26430625), so every begin meets its end; menu_scroll::Pair enforces it besides.
// Between the two, game.cpp's entry-renderer hook calls scroll_entry_next before and scroll_entry_drawn after each
// entry: before the first entry and after the one that was the last in the previous builder call (Quit) Kiln opens and
// closes an empty stack of no size where the entries are (the height probes, menu_scroll.h "wrap by height").
#include <windows.h>

#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <utility>

#include "game_functions/ui.g.h"
#include "menu_scroll.h"
#include "services/kiln_caps.h"
#include "ui.h"

namespace kui {
namespace {

struct Fns {
    uintptr_t ui_app = 0;                           // the global UiApp pointer's address
    int64_t ui_config = 0;                          // UiApp + ui_config -> the UI config
    menu_scroll::ParamsLayout params;               // the parameter and scrollbar blocks' fields (captured)
    menu_scroll::FrameLayout frame;                 // a frame builder's node, the builder's and the layout's sizes
    void* state_nop = nullptr;                      // ui/UiStateNop callback address passed to UiFrameState
    int64_t column = 0, column_node = 0;            // the builder's column (rbp-relative) and its node pointer
} F;

// Kiln's own state-block key on the column's node (the credits use 0xeb56c10a5766ad62 on theirs): FNV-1a 64 of
// "kiln.ui.menu_scroll".
constexpr uint64_t kStateHash = 0x6a1f3c2be08d4e71ull;
constexpr uint16_t kColumnAlign = 0x0201;  // what the builder gives the column (the pattern holds these bytes)

// Storage the game's calls fill (UI thread only; one pause menu at a time), with room to spare: what the build's code
// writes (26430625 to 27093864: the layout up to +0x468, the parameters 0x104 bytes, the scrollbar 0xc0, a frame
// builder 0x23) is captured per build and checked to fit before any hook goes in (scroll_install; since
// 0.2.0-dev.32.16, sizes the game's code shows, not compiled in).
constexpr size_t kLayoutRoom = 0x800;   // kiln-game-value: sigdb ui/scroll.layout_tail (checked to fit at install)
constexpr size_t kParamsRoom = 0x200;   // kiln-game-value: sigdb ui/params.tail (checked to fit at install)
constexpr size_t kBarRoom = 0x100;      // kiln-game-value: sigdb ui/list.bar_copy_tail (checked to fit at install)
constexpr size_t kBuilderRoom = 0x80;   // kiln-game-value: sigdb ui/frame.tail (checked to fit at install)
alignas(16) uint8_t g_layout[kLayoutRoom];
alignas(16) uint8_t g_params[kParamsRoom];
alignas(16) uint8_t g_inner[kBuilderRoom];
alignas(16) uint8_t g_bar[kBarRoom];
alignas(16) uint8_t g_probe_top[kBuilderRoom];    // the height probes' frame builders: before the first entry,
alignas(16) uint8_t g_probe_first[kBuilderRoom];  // after the first (one row's height),
alignas(16) uint8_t g_probe_end[kBuilderRoom];    // after the last
void* g_state = nullptr;  // this call's 4-byte state block: the scroll offset (a float; ScrollLayoutEnd reads it)
float g_last_offset = 0.0f;
int g_offset_lines = 0;   // kiln.log lines about the offset moving (the first few only)

struct ScrollSubs {
    kiln::gate::functions::Subscription open;
    kiln::gate::functions::Subscription close;
};
ScrollSubs& scroll_subs() {
    static auto* s = new ScrollSubs;  // never destroyed: static dtors must not call into kiln-core at process exit
    return *s;
}
const KilnGateFunctionsApi* scroll_gf_api() noexcept {
    if (const auto* t = kiln::gate::functions::bound()) return t;
    if (g_api && g_api->size >= offsetof(KilnApi, service) + sizeof(g_api->service) && g_api->service) {
        return kiln::gate::functions::bind_from(g_api);
    }
    return nullptr;
}
std::atomic<bool> g_on{false};
std::atomic<uint32_t> g_status{KILN_UI_SCROLL_UNAVAILABLE};
menu_scroll::Pair g_pair;  // UI thread
bool g_broken = false;     // a step faulted: no more begins in this process
menu_scroll::Nest g_nest;  // what the current builder call's begin opened (UI thread)
// The crash guard (menu_scroll::Guard) and its marker file: the UI thread, a world's destroying thread and the exit
// call's thread (on_unload) use them, under g_guard_mu.
std::mutex g_guard_mu;
menu_scroll::Guard g_guard;
std::atomic<bool> g_guard_active{false};  // fast-bail for scroll_after_frame when the guard has no pending work
std::atomic<bool> g_clear_marker{false};  // deletion pending (also after a failed DeleteFileW); under g_guard_mu
uint32_t g_clear_retry = 0;              // UI frames until retrying a failed deletion; under g_guard_mu
uint32_t g_scrolled_frames = 0;
// the decision by height (UI thread)
menu_scroll::Decider g_decider;
bool g_in_call = false;           // between the column's open and close sites of this builder call, scrolling on
uint32_t g_entries_now = 0;       // the entry renderer's calls in this builder call so far
uint32_t g_entries_last = 0;      // in the last builder call (the end probe goes after the call with this number)
bool g_top_placed = false;        // the top probe went before this builder call's first entry
bool g_first_placed = false;      // the second probe went right after its first entry
uint32_t g_kiln_rows = 0;         // Kiln's own rows drawn in this builder call (inside the Settings entry's call)
uint32_t g_probe_after = 0;       // the end probe went after this call in this builder call (0: no end probe)
uint64_t g_frames_done = 0;       // UI frames finished (scroll_after_frame)
int g_fit_lines = 0;              // kiln.log lines about the decision (a few only)
uint32_t g_unreadable = 0;        // trusted readings that were not plausible, in a row
std::wstring g_trying, g_off;  // the marker files
std::wstring g_gave_up;       // why Kiln ended the game on purpose (give_up), for the next start and the player
std::string g_trying_u8, g_off_u8;

std::wstring widen(const std::string& s) {
    if (s.empty()) return {};
    const int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
    std::wstring w(static_cast<size_t>(n), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), w.data(), n);
    return w;
}

// Absent only when the file (or its folder) is not there; any other failure counts as there (menu_scroll::File).
menu_scroll::File read_file(const std::wstring& path, std::string& out) {
    out.clear();
    HANDLE h = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
    if (h == INVALID_HANDLE_VALUE) {
        const DWORD e = GetLastError();
        return e == ERROR_FILE_NOT_FOUND || e == ERROR_PATH_NOT_FOUND ? menu_scroll::File::absent : menu_scroll::File::unreadable;
    }
    char buf[512];
    DWORD n = 0;
    const bool ok = ReadFile(h, buf, sizeof buf, &n, nullptr);
    if (ok) out.assign(buf, n);
    CloseHandle(h);
    return ok ? menu_scroll::File::read : menu_scroll::File::unreadable;
}

// Written through to the disk before the call returns: the game may end right after it.
bool write_file(const std::wstring& path, const std::string& text) {
    HANDLE h = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_FLAG_WRITE_THROUGH, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    DWORD n = 0;
    const bool ok = WriteFile(h, text.data(), static_cast<DWORD>(text.size()), &n, nullptr) && n == text.size() &&
                    FlushFileBuffers(h);
    CloseHandle(h);
    return ok;
}

void report(uint32_t state, uint32_t reason, const char* text) {
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    if (!caps || !caps->report) return;
    static const char kRow[] = "ui.menu_scroll";
    caps->report(g_owner, KilnStr{kRow, sizeof(kRow) - 1}, state, reason, KilnStr{text, std::strlen(text)});
}

// Off for the rest of the process (the rule "Few" applies again). Said once.
void turn_off(uint32_t status, const char* why) {
    if (!g_on.exchange(false)) return;
    g_status = status;
    logf(KILN_LOG_WARN, "ui: the pause menu no longer scrolls in this game: %s; mods' entries follow the rule again "
                        "(at most 3 in the menu, every one on Kiln's Mods page)", why);
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}

// The layout node of a frame builder (Kiln's or the game's), at the captured offset (sigdb ui/frame.node).
void* node_of(const uint8_t* builder) { return *reinterpret_cast<void* const*>(builder + F.frame.node); }

uint64_t pack(float a, float b) {
    uint64_t v = 0;
    std::memcpy(&v, &a, 4);
    std::memcpy(reinterpret_cast<uint8_t*>(&v) + 4, &b, 4);
    return v;
}

void rect_of(void* node, float out[4]) {
    out[0] = out[1] = out[2] = out[3] = NAN;
    if (!node) return;
    const auto res = kiln::gate::functions::ui::nodeRect::call(scroll_gf_api(), g_owner, node);
    if (!res.ok() || !res.value) return;
    const auto* r = static_cast<const float*>(res.value);
    __try {
        for (int i = 0; i < 4; ++i) out[i] = r[i];
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
}

bool finite_rect(const float r[4]) {
    for (int i = 0; i < 4; ++i)
        if (!std::isfinite(r[i]) || std::fabs(r[i]) > 100000.0f) return false;
    return true;
}

// Nesting that cannot be restored: the game would fail on its column a moment later anyway (its layout errors are
// fatal and cannot be caught). End the process now, said in kiln.log; the crash guard's marker is on the disk, so the
// next start keeps scrolling off.
// Why, where the next start and the player find it: kiln/state/menu-scroll.gave-up, written through to the disk by this
// thread with no allocation (the path is made at install). kiln.log's writer is another thread that dies with the
// process, so the line given to it may never reach the file.
void say_on_disk(const char* what) noexcept {
    try {
        if (g_gave_up.empty()) return;
        HANDLE h = CreateFileW(g_gave_up.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_FLAG_WRITE_THROUGH, nullptr);
        if (h == INVALID_HANDLE_VALUE) return;
        static const char kHead[] = "Kiln ended the game on purpose: the scrolling pause menu ";
        static const char kTail[] = " and the game's menu could not be put back in order. Scrolling stays off from the next "
                                    "start (menu-scroll.off).\r\n";
        DWORD n = 0;
        WriteFile(h, kHead, sizeof kHead - 1, &n, nullptr);
        WriteFile(h, what, static_cast<DWORD>(std::strlen(what)), &n, nullptr);
        WriteFile(h, kTail, sizeof kTail - 1, &n, nullptr);
        FlushFileBuffers(h);
        CloseHandle(h);
    } catch (...) {  // /EHa: a fault here too. Nothing may keep the process from ending below
    }
}

// The same in kiln.log when its writer still works: the line is queued, and the writer gets a moment to put it out.
void say_in_log(const char* what) noexcept {
    try {
        logf(KILN_LOG_ERROR, "ui: the scrolling pause menu %s and the game's menu cannot be put back in order: the game "
                             "ends now; scrolling stays off on the next start (kiln/state/menu-scroll.off)", what);
        Sleep(250);
    } catch (...) {
    }
}

[[noreturn]] void give_up(const char* what) noexcept {
    say_on_disk(what);
    say_in_log(what);
    __fastfail(7);  // FAST_FAIL_FATAL_APP_EXIT: reached whatever the two calls above did
}

// One of the game's calls, under a guard: false when it faulted (an access violation; the game's own error handling
// ends the game and cannot be caught here).
template <typename Fn>
bool guarded(Fn&& f) {
    __try {
        f();
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Closes what this call's begin opened, innermost first (menu_scroll::unwind_order). False when a close faulted.
bool unwind() {
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = scroll_gf_api();
    menu_scroll::Close order[2];
    const int n = menu_scroll::unwind_order(g_nest, order);
    bool ok = true;
    for (int i = 0; i < n && ok; ++i)
        ok = order[i] == menu_scroll::Close::inner ? gf::ui::frameEnd::call(gf_api, g_owner, g_inner).ok()
                                                   : gf::ui::scrollLayoutEnd::call(gf_api, g_owner, g_layout).ok();
    g_nest = {};
    return ok;
}

// The game's calls that begin the scroll view. Before the game's begin a fault leaves nothing open (false: the
// builder goes on as without Kiln). From the begin on, a fault closes what was opened, in order; a begin or a stack that
// faulted half way, or a close that faults, cannot be put back in order: give_up.
bool begin_scroll(uint8_t* column) {
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = scroll_gf_api();
    void* node = nullptr;
    const uint8_t* cfg = nullptr;
    if (!guarded([&] {
            node = *reinterpret_cast<void**>(column + (F.column_node - F.column));
            if (!node) return;
            const uint8_t* app = *reinterpret_cast<uint8_t* const*>(F.ui_app);
            cfg = app ? *reinterpret_cast<uint8_t* const*>(app + F.ui_config) : nullptr;
        }) ||
        !node || !cfg)
        return false;
    std::memset(g_params, 0, sizeof g_params);
    if (!gf::ui::scrollParamsInit::call(gf_api, g_owner, g_params).ok()) return false;
    std::memset(g_bar, 0, sizeof g_bar);
    if (!gf::ui::scrollbarParamsInit::call(gf_api, g_owner, g_bar).ok()) return false;
    if (!guarded([&] { menu_scroll::style_params(g_params, g_bar, cfg, F.params); })) return false;
    const auto st_res = gf::ui::frameState::call(gf_api, g_owner, node, kStateHash, 4, F.state_nop, 1);
    if (!st_res.ok() || !st_res.value) return false;
    void* state = st_res.value;
    const auto new_res = gf::ui::stateIsNew::call(gf_api, g_owner, state);
    if (!new_res.ok()) return false;
    if (new_res.value && !guarded([&] { *static_cast<uint32_t*>(state) = 0; })) return false;

    g_state = state;
    g_nest = {};
    std::memset(g_layout, 0, sizeof g_layout);
    if (!gf::ui::scrollLayoutBegin::call(gf_api, g_owner, g_layout, 1, state, nullptr, g_params).ok())
        give_up("faulted inside the game's begin");
    g_nest.layout = true;
    // the view takes the column's height: the builder's own spacers are flexible children of the column too
    // (menu_scroll.h kViewWeight)
    const auto sp_res = gf::ui::scrollLayoutSpeed::call(gf_api, g_owner, g_layout);
    bool outer_ok = sp_res.ok() && gf::ui::scrollLayoutSetSpeed::call(gf_api, g_owner, g_layout, sp_res.value).ok();
    void* outer = nullptr;
    if (outer_ok) outer_ok = guarded([&] { outer = node_of(g_layout); });
    if (outer_ok && outer) outer_ok = gf::ui::nodeSize::call(gf_api, g_owner, outer, pack(1.0f, menu_scroll::kViewWeight)).ok();
    if (!outer_ok) {
        if (!unwind()) give_up("faulted, and so did closing its scroll view");
        return false;
    }
    std::memset(g_inner, 0, sizeof g_inner);
    if (!gf::ui::vstack::call(gf_api, g_owner, g_inner, 0.0f).ok()) give_up("faulted inside the game's stack");  // the column's own kind
    g_nest.inner = true;
    void* inner = nullptr;
    bool set = guarded([&] { inner = node_of(g_inner); });
    if (set && inner) {
        set = gf::ui::nodeAlign::call(gf_api, g_owner, inner, &kColumnAlign).ok() &&
              gf::ui::nodeSize::call(gf_api, g_owner, inner, pack(1.0f, 0.0f)).ok();  // full width, height from the entries
    }
    if (!set) {
        if (!unwind()) give_up("faulted, and so did closing what it opened");
        return false;
    }
    return true;
}

// The crash guard's marker, written and on the disk before Kiln's first call of a kind in this process
// (menu_scroll::Guard: the height probe, the scroll view).
bool write_marker() {
    KilnBuildInfo bi{};
    bi.size = sizeof bi;
    std::string kiln = "?", build = "?";
    if (g_api->build_info(&bi) == KILN_OK) {
        build = bi.exe_sha256;
        if (bi.kiln_version.ptr) kiln.assign(bi.kiln_version.ptr, bi.kiln_version.len);
    }
    return write_file(g_trying, menu_scroll::marker_text(kiln, build));
}

// Before Kiln's call of kind `k` in the menu: the marker on the disk when that kind has not passed its trial. False
// when it had to be written and could not (scrolling goes off).
bool arm(menu_scroll::Try k) {
    std::lock_guard lk(g_guard_mu);
    const bool need_write = menu_scroll::guard_begin(g_guard, k);
    if (g_guard.busy || g_guard.on_disk) g_guard_active.store(true, std::memory_order_release);
    if (!need_write) return true;
    // A new trial needs the marker again. A deletion queued by an earlier trial or idle frame must not remove it.
    g_clear_marker = false;
    g_clear_retry = 0;
    return write_marker();
}

// The marker goes where the guard says, off the UI thread too (a world's destroying thread, the exit call).
void clear_marker(const char* why) {
    const bool deleted = DeleteFileW(g_trying.c_str());
    const DWORD error = deleted ? 0 : GetLastError();
    const bool gone = deleted || error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND;
    g_clear_marker = !gone;
    g_clear_retry = gone ? 0 : menu_scroll::kIdleFrames;
    if (gone)
        logf(KILN_LOG_INFO, "ui: the pause menu's crash guard is cleared: %s", why);
}

void on_open_rbp(uintptr_t rbp) {
    g_in_call = false;
    g_entries_now = 0;
    g_top_placed = g_first_placed = false;
    g_kiln_rows = 0;
    g_probe_after = 0;
    if (!g_on.load(std::memory_order_relaxed) || g_broken) return;
    const bool want = menu_scroll::wants(g_decider.fit, game_menu_mode(), game_pause_mods_rows());
    switch (menu_scroll::at_open(g_pair, want)) {
    case menu_scroll::At::unbalanced:
        turn_off(KILN_UI_SCROLL_OFF_FAULTED, "the pause menu's column opened twice without closing in between (not as "
                                             "the static analysis says)");
        return;
    case menu_scroll::At::nothing:
        g_in_call = true;
        return;
    default:
        break;
    }
    if (!arm(menu_scroll::Try::wrap)) {
        g_pair.open = false;
        turn_off(KILN_UI_SCROLL_OFF_FAULTED, "its crash guard could not write kiln/state/menu-scroll.trying");
        return;
    }
    auto* column = reinterpret_cast<uint8_t*>(rbp + static_cast<intptr_t>(F.column));
    if (!begin_scroll(column)) {
        // nothing of it is open any more (begin_scroll closed what it had opened): the builder goes on as without Kiln
        g_broken = true;
        g_pair.open = false;
        turn_off(KILN_UI_SCROLL_OFF_FAULTED, "beginning the game's scroll view faulted (closed again in order)");
        return;
    }
    g_in_call = true;
}
void on_open(const kiln::gate::functions::ui::systemMenuColumn::tap_opened::Event& ev) {
    on_open_rbp(reinterpret_cast<uintptr_t>(ev.frameBase));
}

// A height probe: an empty stack with no width and no height, opened and closed where the entries are (the column, or
// Kiln's stack in the scroll view). The game lays it out as one more child: its top is where the next row would start
// (menu_scroll.h "wrap by height"). The same calls as Kiln's own stack in the scroll view. False when it was not placed
// (scrolling went off).
bool place_probe(uint8_t* b) {
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = scroll_gf_api();
    if (!arm(menu_scroll::Try::probe)) {
        turn_off(KILN_UI_SCROLL_OFF_FAULTED, "its crash guard could not write kiln/state/menu-scroll.trying");
        return false;
    }
    std::memset(b, 0, kBuilderRoom);
    if (!gf::ui::vstack::call(gf_api, g_owner, b, 0.0f).ok()) give_up("faulted inside the game's stack (its height probe)");
    void* node = nullptr;
    bool sized = guarded([&] { node = node_of(b); });
    if (sized && node) sized = gf::ui::nodeSize::call(gf_api, g_owner, node, pack(0.0f, 0.0f)).ok();
    if (!gf::ui::frameEnd::call(gf_api, g_owner, b).ok()) give_up("faulted while closing its height probe");
    if (!sized) {
        g_broken = true;
        turn_off(KILN_UI_SCROLL_OFF_FAULTED, "sizing its height probe faulted (closed again in order)");
        return false;
    }
    return true;
}

// The trusted readings of the heights: the decision for the next builder calls, said in kiln.log.
void decide(uint8_t* column, bool wrapped, bool probed, uint32_t entries) {
    float col[4], top[4] = {NAN, NAN, NAN, NAN}, first[4] = {NAN, NAN, NAN, NAN}, end[4] = {NAN, NAN, NAN, NAN};
    rect_of(*reinterpret_cast<void**>(column + (F.column_node - F.column)), col);
    if (probed) {
        rect_of(node_of(g_probe_top), top);
        rect_of(node_of(g_probe_first), first);
        rect_of(node_of(g_probe_end), end);
    }
    const menu_scroll::Measured m =
        menu_scroll::measure(g_decider, wrapped, probed, g_frames_done + 1, col, top, first, end, entries);
    if (!m.trusted) return;
    if (!m.h.ok) {
        if (++g_unreadable == 3)
            logf(KILN_LOG_WARN, "ui: the pause menu's height does not read on this game build (column y %.1f h %.1f, "
                                "rows from %.1f to %.1f): until it does, it scrolls once it has more than %u mods' entries",
                 col[1], col[3], top[1], end[1], menu_rows::kFew);
        return;
    }
    g_unreadable = 0;
    // the first reading, then each change; a dozen lines are enough to see what it does
    if ((m.change == menu_scroll::Change::none && g_fit_lines > 0) || g_fit_lines >= 12) return;
    ++g_fit_lines;
    const float rows = m.h.rows, space = m.h.space;
    logf(KILN_LOG_INFO, "ui: the pause menu's height: %u entries, a row %.0f, bottom probe %.0f (%s), column %.0f; "
                        "it scrolls past %.0f UI units", entries, m.h.pitch, m.h.measured,
         m.h.proven ? "after the last entry" : "not after the last entry: the entries' count decides, or the count rule",
         space, space - m.h.pitch);
    switch (m.change) {
    case menu_scroll::Change::wrap:
        logf(KILN_LOG_INFO, "ui: the pause menu's entries are taller than its space (%.0f of %.0f UI units): it scrolls",
             rows, space);
        break;
    case menu_scroll::Change::unwrap:
        logf(KILN_LOG_INFO, "ui: the pause menu's entries fit its space (%.0f of %.0f UI units): drawn as the game draws it",
             rows, space);
        break;
    case menu_scroll::Change::lock:
        logf(KILN_LOG_WARN, "ui: the pause menu's height readings disagree (%.0f of %.0f UI units, %s): it stays a scroll "
                            "view in this game", rows, space, wrapped ? "wrapped" : "not wrapped");
        break;
    case menu_scroll::Change::none:
        logf(KILN_LOG_INFO, "ui: the pause menu's entries: %.0f of %.0f UI units (%s)", rows, space,
             wrapped ? "it scrolls" : "drawn as the game draws it");
        break;
    }
}

// The scroll view's first frames: the offset and the plausibility of what the layout says (wrapped calls only).
void wrapped_frames(uint8_t* column) {
    // the offset (the state block the game's scroll view keeps): said the first few times it moves, so a try shows
    // whether the view follows the highlight (keys, pad) as well as the wheel
    if (g_offset_lines < 4 && g_state) {
        float off = 0.0f;
        if (guarded([&] { off = *static_cast<const float*>(g_state); }) && std::isfinite(off) &&
            std::fabs(off - g_last_offset) > 0.5f) {
            ++g_offset_lines;
            logf(KILN_LOG_INFO, "ui: the pause menu's scroll view moved: offset %.0f (was %.0f; the wheel, or the view "
                                "following the highlighted entry)", off, g_last_offset);
            g_last_offset = off;
        }
    }
    // the first frames: what the layout says (once the game laid the scroll view out at least once)
    if (++g_scrolled_frames > 8) return;
    float col[4], inner[4], outer[4];
    rect_of(*reinterpret_cast<void**>(column + (F.column_node - F.column)), col);
    rect_of(node_of(g_inner), inner);
    rect_of(node_of(g_layout), outer);
    if (g_scrolled_frames < 3) return;
    if (!finite_rect(col) || !finite_rect(inner) || !finite_rect(outer)) {
        char why[192];
        std::snprintf(why, sizeof why, "the scroll view's layout is not plausible (column h %.1f, view h %.1f, entries h %.1f)",
                      col[3], outer[3], inner[3]);
        turn_off(KILN_UI_SCROLL_OFF_FAULTED, why);
        return;
    }
    if (menu_scroll::view_too_short(col[3], outer[3], inner[3])) {
        char why[192];
        std::snprintf(why, sizeof why, "the scroll view is much shorter than its column while the entries do not fit "
                                       "(column h %.0f, view h %.0f, entries h %.0f)", col[3], outer[3], inner[3]);
        turn_off(KILN_UI_SCROLL_OFF_FAULTED, why);
        return;
    }
    if (g_scrolled_frames == 3)
        logf(KILN_LOG_INFO, "ui: the pause menu scrolls: %zu mods' entries; column %.0fx%.0f at (%.0f, %.0f), scroll view "
                            "%.0fx%.0f, entries %.0fx%.0f (UI units; entries taller than the view = it scrolls)",
             game_pause_mods_rows(), col[2], col[3], col[0], col[1], outer[2], outer[3], inner[2], inner[3]);
}

void on_close_rbp(uintptr_t rbp) {
    const bool wrapped = menu_scroll::at_close(g_pair) == menu_scroll::At::end;
    if (wrapped && !unwind()) give_up("faulted while closing its scroll view");
    const bool in_call = std::exchange(g_in_call, false);
    const uint32_t entries = std::exchange(g_entries_now, 0u);
    const bool top = std::exchange(g_top_placed, false);
    const bool first = std::exchange(g_first_placed, false);
    const uint32_t kiln_rows = std::exchange(g_kiln_rows, 0u);
    const uint32_t probe_after = std::exchange(g_probe_after, 0u);
    const bool probed = top && first && probe_after != 0 && probe_after == entries;  // the end probe after the last entry
    if (in_call) g_entries_last = entries;
    // the crash guard's trials: builder calls with Kiln's calls in them that ran to their close site
    {
        std::lock_guard lk(g_guard_mu);
        if (top && menu_scroll::guard_step(g_guard, menu_scroll::Try::probe)) g_clear_marker = true;
        if (wrapped && menu_scroll::guard_step(g_guard, menu_scroll::Try::wrap)) g_clear_marker = true;
        if (g_clear_marker.load(std::memory_order_relaxed) || g_guard.busy || g_guard.was_busy || g_guard.on_disk)
            g_guard_active.store(true, std::memory_order_release);
    }
    auto* column = reinterpret_cast<uint8_t*>(rbp + static_cast<intptr_t>(F.column));
    if (wrapped) wrapped_frames(column);
    if (in_call && g_on.load(std::memory_order_relaxed) && !g_broken) decide(column, wrapped, probed, entries + kiln_rows);
}
void on_close(const kiln::gate::functions::ui::systemMenuColumn::tap_closing::Event& ev) {
    on_close_rbp(reinterpret_cast<uintptr_t>(ev.frameBase));
}

bool sym(const char* n, uintptr_t* out) { return g_api->symbol(KilnStr{n, std::strlen(n)}, out) == KILN_OK && *out; }
bool cst(const char* n, int64_t* out) { return g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; }

std::string state_dir() {
    char b[1024];
    size_t n = 0;
    if (g_api->path(KILN_PATH_STATE, b, sizeof b, &n) != KILN_OK || n == 0 || n >= sizeof b) return {};
    return std::string(b, n);
}

// A world is being destroyed (Return to Main Menu, Quit to Desktop, a lost connection): the game ends its session in
// order, which a crash in Kiln's calls never reaches. Any thread (the destroying one).
void KILN_CALL on_world(const KilnWorldEvent* e, void*) {
    if (!e || e->size < offsetof(KilnWorldEvent, event) + sizeof(e->event) || e->event != KILN_WORLD_STOPPING) return;
    std::lock_guard lk(g_guard_mu);
    const bool clear = menu_scroll::guard_world_stops(g_guard);
    if (clear || (g_clear_marker && !g_guard.on_disk && !g_guard.busy))
        clear_marker("a world is being destroyed in order");
    if (g_guard.world_stopped || g_clear_marker.load(std::memory_order_relaxed))
        g_guard_active.store(true, std::memory_order_release);
}

}  // namespace

bool scroll_install(bool system_menu_hooked) {
    static const char kFeature[] = "ui.menu_scroll";
    if (!system_menu_hooked) {
        logf(KILN_LOG_INFO, "ui: the pause menu cannot scroll (Kiln's pause-menu entries are off on this build)");
        return false;
    }
    if (!g_api->feature(KilnStr{kFeature, sizeof(kFeature) - 1})) {
        logf(KILN_LOG_INFO, "ui: the pause menu cannot scroll on this game build (feature ui.menu_scroll is off: a "
                            "symbol did not resolve)");
        return false;
    }
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = scroll_gf_api();
    const uintptr_t state_nop_addr = gf::ui::stateNop::address(gf_api);
    F.state_nop = reinterpret_cast<void*>(state_nop_addr);
    const bool ok = gf::ui::systemMenuColumn::tap_opened::is_resolved(gf_api) &&
                    gf::ui::systemMenuColumn::tap_closing::is_resolved(gf_api) &&
                    gf::ui::scrollLayoutBegin::is_resolved(gf_api) && gf::ui::scrollLayoutEnd::is_resolved(gf_api) &&
                    gf::ui::scrollLayoutSpeed::is_resolved(gf_api) && gf::ui::scrollLayoutSetSpeed::is_resolved(gf_api) &&
                    gf::ui::scrollParamsInit::is_resolved(gf_api) && gf::ui::scrollbarParamsInit::is_resolved(gf_api) &&
                    sym("ui/UiApp", &F.ui_app) && cst("ui/ui.config", &F.ui_config) &&
                    gf::ui::frameState::is_resolved(gf_api) && state_nop_addr != 0 &&
                    gf::ui::stateIsNew::is_resolved(gf_api) && gf::ui::vstack::is_resolved(gf_api) &&
                    gf::ui::frameEnd::is_resolved(gf_api) && gf::ui::nodeAlign::is_resolved(gf_api) &&
                    gf::ui::nodeSize::is_resolved(gf_api) && gf::ui::nodeRect::is_resolved(gf_api) &&
                    cst("ui/sysmenu.column", &F.column) && cst("ui/sysmenu.column_node", &F.column_node);
    // the blocks the game's calls fill, read off the build (menu_scroll.h; since 0.2.0-dev.32.16): after the feature's
    // own check above, so a capture sigdb could not find keeps sigdb's reason; here only values that do not fit
    const bool laid = ok && menu_scroll::resolve_frame_layout(cst, kBuilderRoom, kLayoutRoom, &F.frame) &&
                      menu_scroll::resolve_params_layout(cst, kParamsRoom, kBarRoom, &F.params);
    // the constants are rbp-relative bytes of the game's code (int8): the column's builder and its node pointer
    if (ok) {
        F.column = static_cast<int8_t>(F.column & 0xff);
        F.column_node = static_cast<int8_t>(F.column_node & 0xff);
    }
    if (!ok || !laid || F.column_node - F.column != static_cast<int64_t>(F.frame.node)) {
        logf(KILN_LOG_WARN, "ui: the pause menu cannot scroll: a name of feature ui.menu_scroll did not resolve, or the "
                            "column's layout or the scroll view's blocks are not as analysed (or larger than Kiln's storage)");
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, "a symbol or constant did not resolve as analysed");
        return false;
    }
    // the crash guard: kiln/state/menu-scroll.trying (this start tries), menu-scroll.off (an earlier try ended the game)
    const std::string dir = state_dir();
    if (dir.empty()) {
        logf(KILN_LOG_WARN, "ui: the pause menu does not scroll: no kiln/state folder for its crash guard");
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "no kiln/state folder for the crash guard");
        return false;
    }
    g_trying_u8 = dir + "\\menu-scroll.trying";
    g_off_u8 = dir + "\\menu-scroll.off";
    g_trying = widen(g_trying_u8);
    g_off = widen(g_off_u8);
    g_gave_up = widen(dir + "\\menu-scroll.gave-up");
    {
        // an earlier start ended the game on purpose (give_up): say it once here, where kiln.log is whole
        std::string why;
        if (read_file(g_gave_up, why) == menu_scroll::File::read && !why.empty()) {
            while (!why.empty() && (why.back() == '\n' || why.back() == '\r')) why.pop_back();
            logf(KILN_LOG_WARN, "ui: at an earlier start: %s (kiln/state/menu-scroll.gave-up)", why.c_str());
        }
    }
    KilnBuildInfo bi{};
    bi.size = sizeof bi;
    std::string kiln = "?", build = "?";
    if (g_api->build_info(&bi) == KILN_OK) {
        build = bi.exe_sha256;
        if (bi.kiln_version.ptr) kiln.assign(bi.kiln_version.ptr, bi.kiln_version.len);
    }
    std::string trying_text, off_text;
    const menu_scroll::File trying = read_file(g_trying, trying_text);
    const menu_scroll::File off = read_file(g_off, off_text);
    switch (menu_scroll::decide(trying, off, off_text, kiln, build)) {
    case menu_scroll::Start::off_after_crash: {
        // the game ended while an earlier start tried it: its marker becomes the off record (its version and build);
        // the marker goes only once the record is on the disk, so the evidence is never lost
        const bool moved = MoveFileExW(g_trying.c_str(), g_off.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH);
        const bool written = !moved && trying == menu_scroll::File::read && write_file(g_off, trying_text);
        if (menu_scroll::may_delete_trying(moved, written)) DeleteFileW(g_trying.c_str());
        g_status = KILN_UI_SCROLL_OFF_CRASHED;
        logf(KILN_LOG_WARN, "ui: the pause menu does not scroll: the game ended while an earlier start tried it, so it "
                            "stays off with this Kiln version and game build (delete %s to try again%s)",
             moved || written ? g_off_u8.c_str() : g_trying_u8.c_str(),
             moved || written ? "" : "; the off record could not be written, the marker stays");
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "the game ended while an earlier start tried it (kiln/state/menu-scroll.off)");
        return false;
    }
    case menu_scroll::Start::off_recorded:
        g_status = KILN_UI_SCROLL_OFF_RECORDED;
        logf(KILN_LOG_INFO, "ui: the pause menu does not scroll: it ended the game before with this Kiln version and game "
                            "build (delete %s to try again)", g_off_u8.c_str());
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "it ended the game before with this Kiln version and game build (kiln/state/menu-scroll.off)");
        return false;
    case menu_scroll::Start::try_it:
        if (off != menu_scroll::File::absent) DeleteFileW(g_off.c_str());  // another Kiln version or game build: one more try
        break;
    }
    // Subscribe closing before opened so no in-flight column open can run without its matching close.
    auto close_sub = gf::ui::systemMenuColumn::tap_closing::observe(gf_api, g_owner, &on_close, 0, 0, "ui/SystemMenuColumnClosing");
    gf::Subscription open_sub;
    if (close_sub)
        open_sub = gf::ui::systemMenuColumn::tap_opened::observe(gf_api, g_owner, &on_open, 0, 0, "ui/SystemMenuColumnOpened");
    if (!close_sub || !open_sub) {
        open_sub.reset();
        close_sub.reset();
        logf(KILN_LOG_WARN, "ui: the pause menu cannot scroll: its hooks could not be installed");
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "its hooks could not be installed");
        return false;
    }
    auto& subs = scroll_subs();
    subs.close = std::move(close_sub);
    subs.open = std::move(open_sub);
    // the crash guard's orderly ends besides the frames: a world destroyed in order (feature world.lifecycle; without it
    // no event comes) and the exit with code 0 (scroll_exit, kiln.ui's on_unload)
    KilnHandle world_sub = 0;
    if (g_api->subscribe_world(g_owner, &on_world, nullptr, &world_sub) != KILN_OK)
        logf(KILN_LOG_INFO, "ui: the pause menu's crash guard gets no world events (it clears its marker as the frames go)");
    g_status = KILN_UI_SCROLL_ON;
    g_on = true;
    logf(KILN_LOG_INFO, "ui: the pause menu can scroll (experiment): it does when its entries are taller than its space "
                        "(measured in the menu; until measured, once it has more than %u mods' entries); crash guard %s",
         menu_rows::kFew, g_trying_u8.c_str());
    return true;
}

uint32_t scroll_status() { return g_status.load(); }
bool scroll_on() { return g_on.load(std::memory_order_relaxed); }

void scroll_entry_next() {
    // not the pause menu's column (or scrolling is off), not its first entry, or no last entry known yet
    if (!g_in_call || g_entries_now != 0 || g_entries_last == 0 || g_top_placed) return;
    if (g_broken || !g_on.load(std::memory_order_relaxed)) return;
    g_top_placed = place_probe(g_probe_top);
}

void scroll_entry_drawn(bool chosen) {
    if (!g_in_call) return;
    const uint32_t n = ++g_entries_now;
    if (chosen && n == g_entries_last) {  // the menu's last entry, Quit to Desktop: the game is about to end in order
        std::lock_guard lk(g_guard_mu);
        menu_scroll::guard_leaving(g_guard);
        g_guard_active.store(true, std::memory_order_release);
    }
    if (!g_top_placed || g_broken || !g_on.load(std::memory_order_relaxed)) return;
    if (n == 1 && !g_first_placed) g_first_placed = place_probe(g_probe_first);  // one row below the top probe
    if (n != g_entries_last || g_probe_after || g_broken || !g_on.load(std::memory_order_relaxed)) return;
    if (place_probe(g_probe_end)) g_probe_after = n;
}

void scroll_rows_drawn(uint32_t n) {
    if (g_in_call) g_kiln_rows += n;
}

void scroll_after_frame(uint64_t frame) {
    g_frames_done = frame;
    if (g_trying.empty() || !g_guard_active.load(std::memory_order_acquire)) return;  // not installed or guard idle
    std::lock_guard lk(g_guard_mu);
    if (menu_scroll::guard_frame(g_guard))
        clear_marker("the pause menu closed, Quit was chosen, or an orderly world stop finished its UI frame; the trial "
                     "goes on at the next opening");
    else if (g_clear_marker && (g_clear_retry == 0 || --g_clear_retry == 0))
        clear_marker("the completed trial or orderly menu frame no longer needs its marker");
    if (!g_guard.busy && !g_guard.was_busy && !g_guard.on_disk && !g_guard.leaving && !g_guard.world_stopped &&
        !g_clear_marker.load(std::memory_order_relaxed))
        g_guard_active.store(false, std::memory_order_release);
}

void scroll_exit() {
    if (g_trying.empty()) return;
    std::lock_guard lk(g_guard_mu);
    const bool clear = menu_scroll::guard_exit(g_guard);
    if (clear || g_clear_marker) clear_marker("the game exits normally");
    if (!g_clear_marker.load(std::memory_order_relaxed)) g_guard_active.store(false, std::memory_order_release);
}

}  // namespace kui
