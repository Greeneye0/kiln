// SPDX-License-Identifier: MIT
// gate: binder localUi (creator and barber lifecycle, native mod tabs and 3D draft preview on this client; schema/registry/localUi.json; nothing of it reaches another player)
// gate: raw-function resolves non-function data and return-address anchors ui/UiApp, ui/BarberAppearancePrefixRet, ui/CharSelAppearancePrefixRet via api->symbol; all game function hooks and calls use kiln::gate::functions
// kiln.character_editor v2 (native/core/abi/services/kiln_character_editor.h, client only, 0.2.0-dev.33.18, KILNX037; v2,
// 1.0: open the barber screen with toggleHudScreen, the call the barber's own dialogue makes).
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <deque>
#include <initializer_list>
#include <mutex>
#include <new>
#include <string>
#include <string_view>
#include <vector>

#include "../owner_retire.h"
#include "character_editor.h"
#include "character_editor_core.h"
#include "tile_picture.h"
#include "game_functions/characters.g.h"
#include "game_functions/preview.g.h"
#include "game_functions/save.g.h"
#include "game_functions/ui.g.h"
#include "game_functions/visuals.g.h"
#include "kiln_game_enum.hpp"
#include "services/kiln_caps.h"
#include "services/kiln_native_image.h"
#include "services/kiln_ui.h"

namespace kiln::chareditor {
namespace {

namespace gf = kiln::gate::functions;

constexpr const char* kCapRoot = "ui.character_editor";
constexpr const char* kCapNative = "ui.character_editor.native";
constexpr const char* kCapPreview = "ui.character_editor.preview";
constexpr const char* kCapOpen = "ui.character_editor.open";
constexpr const char* kCapPresets = "ui.character_editor.presets";

constexpr uintptr_t kMinUserAddr = 0x10000;  // kiln-game-value: not a game value: Win64 null-guard page floor
constexpr size_t kFrameBufCap = 0x80;        // kiln-game-value: sigdb ui/frame.lastByte (checked at ready: the frame must fit)
constexpr size_t kTextBufCap = 0x180;        // kiln-game-value: sigdb ui/text.lastDword (checked at ready: the text object must fit)
constexpr size_t kSelectionRecordBytes = 0x30;  // kiln-game-value: sigdb preview/selection.stride (checked equal at ready)
constexpr size_t kMaxSelectionSlots = 24;    // kiln-game-value: sigdb preview/selection.count (checked at ready: at most this many)

// Layout offsets inside CustomizationPage's TabEntry (0xe50 B, docs/re/character-editor-creator.md §3, pinned by ui/BuildCustomizationTabs & @ui/CustomizationPage.tabs)
constexpr size_t kTabTypeOff = 0x00;         // kiln-game-value: sigdb ui/BuildCustomizationTabs & @ui/CustomizationPage.tabs
constexpr size_t kTabGroupOff = 0x01;        // kiln-game-value: sigdb ui/BuildCustomizationTabs (2 = skip commit/preset/reset)
constexpr size_t kTabSkipCommitOff = 0x02;   // kiln-game-value: sigdb ui/BuildCustomizationTabs
constexpr size_t kTabLabelOff = 0x08;        // kiln-game-value: sigdb ui/BuildCustomizationTabs (GameText, 24 B)
constexpr size_t kTabOptionsOff = 0x20;      // kiln-game-value: sigdb ui/BuildCustomizationTabs (SmallDynamicArray<Option, 64>)
constexpr size_t kTabOptionsInlineOff = 0x48;  // kiln-game-value: sigdb ui/BuildCustomizationTabs (inline storage +0x28 after array head)
constexpr size_t kTabOptionStride = 0x38;    // kiln-game-value: sigdb ui/BuildCustomizationTabs (Option: +0 label, +0x18 u32 id)
constexpr size_t kTabOptionIdOff = 0x18;     // kiln-game-value: sigdb ui/BuildCustomizationTabs (u32 option id)
constexpr size_t kTabColsOff = 0xe48;        // kiln-game-value: sigdb ui/BuildCustomizationTabs (u8 columns)
constexpr size_t kTabAspectOff = 0xe4c;      // kiln-game-value: sigdb ui/BuildCustomizationTabs (f32 tile aspect)
constexpr uint64_t kTabOptionsInlineCap = 64;  // kiln-game-value: sigdb ui/BuildCustomizationTabs (inline capacity)
static_assert(kTabOptionsInlineOff + kTabOptionsInlineCap * kTabOptionStride <= kTabColsOff, "inline options end before columns");

// Layout offsets inside CustomizationTabBar's stack frame at ui/CustomizationTabBarIconTap (pinned by pattern in character-editor-ui.json)
constexpr intptr_t kTabBarFrameFromRbp = -0x50;  // kiln-game-value: sigdb ui/CustomizationTabBarIconTap (lea rcx, [rbp-0x50])
constexpr intptr_t kTabBarIdxFromRsp = 0x60;     // kiln-game-value: sigdb ui/CustomizationTabBarIconTap (entry.tab_index at [rsp+0x60])
constexpr intptr_t kTileFrameFromRsp = 0x40;     // kiln-game-value: sigdb ui/CustomizationTilePictureTap (lea rcx, [rsp+0x40])

// Layout of SmallDynamicArray header (data +0, count +8, cap +0x10, grow +0x18, alloc +0x20)
struct SmallArrayHeader {
    void* data;
    uint64_t count;
    uint64_t cap;
    void* grow;
    void* alloc;
};

struct UiColorTint {
    uint32_t abgr;
    float intensity;
};

struct Layout {
    // Native UI & text
    uintptr_t ui_app = 0;
    int64_t ui_data = 0, state_ui = 0, state_play = 0, play_hud = 0;
    int64_t ui_config = 0;
    int32_t frame_bytes = 0;
    int32_t text_bytes = 0;
    int64_t desc_style = 0;
    int32_t desc_node = 0, desc_shown = 0, desc_align = 0, desc_wrap = 0;
    int32_t color_bits = 0, color_flags = 0, color_value = 0, color_flags2 = 0;
    bool has_fixed_height = false;
    bool has_text_recipe = false;

    // CustomizationPage / Barber
    int64_t page_draft = 0, page_modified = 0, page_current_tab = 0, tab_stride = 0;
    int64_t draft_shown = 0;
    int64_t camera_bundle = 0, cam_creation_head = 0, cam_barber_head = 0, cam_creation_eyes = 0, cam_barber_eyes = 0,
            cam_barber_body = 0;
    int64_t barber_draft = 0;
    PresetLayout presets{};

    // Save slots
    int64_t rec_name = 0, rec_guid = 0, rec_setup = 0;
    int64_t sys_fallback_flag = 0, sys_fallback_slot = 0;

    // Preview
    uintptr_t barber_ap_ret = 0;
    uintptr_t charsel_ap_ret = 0;
    int64_t sel_slot = 0, sel_records = 0;
    int64_t update_gradients = 0;
    PreviewRecordLayout preview{};
};

struct HookSubs {
    gf::Subscription game_ui_frame_after;
    gf::Subscription custom_page_before;
    gf::Subscription custom_page_after;
    gf::Subscription build_tabs_after;
    gf::Subscription tab_bar_override;
    gf::Subscription tab_bar_icon_tap;
    gf::Subscription option_grid_override;
    gf::Subscription barber_page_before;
    gf::Subscription barber_page_after;
    gf::Subscription push_update_before;
    gf::Subscription begin_char_after;
    gf::Subscription finish_char_before;
    gf::Subscription finish_char_after;
    gf::Subscription cancel_char_before;
    gf::Subscription cancel_char_after;
    gf::Subscription ap_before;
    gf::Subscription ap_after;
    gf::Subscription preview_gradient_tap;
    gf::Subscription open_insert_tap;  // taken at the first open()
    // Taken with the first tile a mod asks for, or the first draft with more than the game's fields.
    gf::Subscription tile_picture_tap, tile_end_tap, barber_changed_tap;
};

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnCapsApi* g_caps = nullptr;
Layout g_l;
Core& g_core = *new Core();
HookSubs& g_subs = *new HookSubs();

std::atomic<uint32_t> g_avail{0};
std::atomic<uint64_t> g_ui_frame{0};
std::atomic<bool> g_native_faulted{false};
std::atomic<bool> g_preview_faulted{false};
std::mutex g_reason_mu;
std::string g_reason = "not initialized";

std::atomic<bool> g_presets_ready{false};  // the three places above are taken

// Native image pool (lazily created on first image supply/resolve)
std::mutex g_img_mu;
const KilnNativeImageApi* g_nimg = nullptr;
KilnHandle g_img_pool = 0;
uint32_t g_img_epoch = 0;

// Thread-local UI-thread context while inside CustomizationPage / BarberPage / Finish / Cancel / AppearancePrefix
struct PageTls {
    bool active = false;
    uint32_t mode = KILN_CHAR_EDITOR_MODE_NONE;
    void* state = nullptr;
    void* view_out = nullptr;
    void* draft = nullptr;
    uint32_t prev_tab = 0;
    uint8_t reset = 0;
    uint64_t reset_pick = 0;  // the barber's Reset ran before this frame
    // This frame's tab list as BuildCustomizationTabs left it (after Kiln's append): the page indexes it with its
    // current tab without a bounds check, so a stale Kiln index is moved back before the page reads it.
    uintptr_t tabs_data = 0;
    uint64_t tab_count = kVanillaTabCount;
    bool in_barber = false;
    bool in_tab_bar = false;
    std::vector<TabBarEntryRaw> tab_bar_entries;
    std::vector<std::string> tab_bar_labels;
    // Text handed to the game's UI (tab labels, row text) by pointer: kept for this page frame and the next, so a
    // string stays valid however many a tab draws and until the frame that used it has been rendered.
    std::deque<std::string> text_cur;
    std::deque<std::string> text_prev;
};
thread_local PageTls t_page;

// Mods' presets in this frame's first tab. Only the game's UI thread comes here.
struct PresetFrame {
    PresetPage page;
    bool on = false;        // the tiles may stand in this frame's list
    bool in_grid = false;   // the game draws the preset tab's grid right now
    uint64_t pictured = 0;  // the option (+1) that just got its own picture
    bool picked = false;    // told when the page has the new draft
    uint64_t key = 0, pick = 0;
};
PresetFrame* g_tiles = nullptr;

struct SaveOpTls {
    bool valid = false;
    uint16_t slot = 0xffffu;
    bool has_guid = false;
    uint8_t guid[16]{};
    bool has_setup = false;
    uint8_t setup[KILN_CHAR_EDITOR_SETUP_BYTES]{};
    std::string name;
};
thread_local SaveOpTls t_finish;
thread_local SaveOpTls t_cancel;

struct ApTls {
    bool active = false;
    void* records_out = nullptr;
    alignas(16) uint8_t synth_setup[KILN_CHAR_EDITOR_SETUP_BYTES]{};
    alignas(16) uint8_t synth_selections[kMaxSelectionSlots * kSelectionRecordBytes]{};
};
thread_local ApTls t_ap;

KilnStr ks(const char* s) { return KilnStr{s, s ? std::strlen(s) : 0}; }

const KilnGateFunctionsApi* gf_api() noexcept {
    if (const auto* t = gf::bound()) return t;
    if (g_api && g_api->size >= offsetof(KilnApi, service) + sizeof(g_api->service) && g_api->service) {
        return gf::bind_from(g_api);
    }
    return nullptr;
}

void logf(int level, const char* fmt, ...) {
    if (!g_api || !g_api->log) return;
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    if (n > 0) g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(std::min<int>(n, static_cast<int>(sizeof(buf) - 1)))});
}

void report_cap(const char* name, uint32_t state, uint32_t reason, const char* text) {
    if (g_caps && g_caps->report) g_caps->report(g_owner, ks(name), state, reason, ks(text));
}

bool sym(const char* name, uintptr_t* out) {
    return g_api && g_api->symbol && g_api->symbol(ks(name), out) == KILN_OK && *out != 0;
}

bool cst(const char* name, int64_t* out) { return g_api && g_api->constant && g_api->constant(ks(name), out) == KILN_OK; }

bool feat(const char* name) { return g_api && g_api->feature && g_api->feature(ks(name)); }

// ---- SEH-guarded memory helpers (no C++ destructors in __try frames) ----
bool seh_read(void* dst, uintptr_t src, size_t n) {
    if (src < kMinUserAddr) return false;
    __try {
        std::memcpy(dst, reinterpret_cast<const void*>(src), n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_write(uintptr_t dst, const void* src, size_t n) {
    if (dst < kMinUserAddr) return false;
    __try {
        std::memcpy(reinterpret_cast<void*>(dst), src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

template <typename T>
bool rd(uintptr_t addr, T& out) {
    return seh_read(&out, addr, sizeof(T));
}

template <typename T>
bool wr(uintptr_t addr, const T& val) {
    return seh_write(addr, &val, sizeof(T));
}

// Read a keen string span {const char* ptr, uint64_t len} (24-byte GameText or 16-byte span).
std::string read_name_span(const void* span) {
    if (!span) return {};
    const auto base = reinterpret_cast<uintptr_t>(span);
    uintptr_t ptr = 0;
    uint64_t len = 0;
    // kiln-game-value: kept: a keen string span is {ptr, len}, len the second 8-byte word (GameText adds a hash; kTabLabelOff's GameText, sigdb ui/BuildCustomizationTabs); 33.18 integration
    if (!rd(base, ptr) || !rd(base + 8, len) || !ptr || len == 0) return {};
    if (len > kMaxTextLen) len = kMaxTextLen;
    char buf[kMaxTextLen + 1]{};
    if (!seh_read(buf, ptr, static_cast<size_t>(len))) return {};
    return std::string(buf, static_cast<size_t>(len));
}

// Read CharacterRecord's inline name field (at record + rec_name: {ptr, len, ...} or inline C-string).
std::string read_record_name(uintptr_t rec) {
    if (rec < kMinUserAddr) return {};
    // CharacterRecord +0x10 is a SmallString / TextBuffer: try pointer+len first, fall back to short inline bytes.
    const uintptr_t field = rec + static_cast<uintptr_t>(g_l.rec_name);
    uintptr_t ptr = 0;
    uint64_t len = 0;
    // kiln-game-value: kept: the record's name is a keen string span {ptr, len}, len the second 8-byte word (as read_name_span); 33.18 integration
    if (rd(field, ptr) && rd(field + 8, len) && ptr >= kMinUserAddr && len > 0 && len <= kMaxTextLen) {
        char buf[kMaxTextLen + 1]{};
        if (seh_read(buf, ptr, static_cast<size_t>(len))) return std::string(buf, static_cast<size_t>(len));
    }
    return {};
}

// ---- Native image pool bridge ----
const KilnNativeImageApi* ensure_image_pool() {
    std::lock_guard lk(g_img_mu);
    if (!g_nimg && g_api && g_api->service) {
        g_nimg = static_cast<const KilnNativeImageApi*>(
            g_api->service(KilnStr{KILN_NATIVE_IMAGE_SERVICE, sizeof(KILN_NATIVE_IMAGE_SERVICE) - 1}, KILN_NATIVE_IMAGE_VERSION));
    }
    if (!g_nimg) return nullptr;
    if (!g_img_pool && g_nimg->pool_create) {
        KilnHandle h = 0;
        if (g_nimg->pool_create(g_owner, &h) == KILN_OK && h != 0) {
            g_img_pool = h;
            g_avail.fetch_or(KILN_CHAR_EDITOR_AVAIL_IMAGES, std::memory_order_relaxed);
        }
    }
    return g_img_pool ? g_nimg : nullptr;
}

// Releases pool keys the core dropped (re-supplied, cleared or retired images). No pool yet: nothing was uploaded.
void release_pool_keys(const uint64_t* keys, size_t n) {
    if (n == 0) return;
    const KilnNativeImageApi* nimg = nullptr;
    KilnHandle pool = 0;
    {
        std::lock_guard lk(g_img_mu);
        nimg = g_nimg;
        pool = g_img_pool;
    }
    if (!nimg || !nimg->release || !pool) return;
    for (size_t i = 0; i < n; ++i) {
        if (keys[i]) nimg->release(pool, keys[i]);
    }
}

void pump_image_uploads() {
    uint32_t cur_epoch = 0;
    {
        std::lock_guard lk(g_img_mu);
        cur_epoch = g_img_epoch;
    }
    if (!g_core.has_pending_image_uploads(cur_epoch)) return;  // every UI frame: no pool is made before an image is
    const KilnNativeImageApi* nimg = ensure_image_pool();
    if (!nimg || !nimg->supply) return;
    KilnHandle pool = 0;
    {
        std::lock_guard lk(g_img_mu);
        cur_epoch = g_img_epoch;
        pool = g_img_pool;
    }
    const auto pending = g_core.take_pending_image_uploads(cur_epoch);
    for (const auto& a : pending) {
        uint32_t status = 0, why = 0;
        nimg->supply(pool, a.pool_key, a.width, a.height, a.rgba8.data(), a.width * 4u, &status, &why);
    }
}

uint32_t resolve_native_image_for_widget(KilnOwner owner, uint64_t image_key, const void* widget) {
    if (!owner || image_key == 0 || !widget) return 0;
    const uint64_t pool_key = g_core.lookup_image_pool_key(owner, image_key);
    if (!pool_key) return 0;
    const KilnNativeImageApi* nimg = ensure_image_pool();
    if (!nimg || !nimg->resolve) return 0;
    KilnHandle pool = 0;
    {
        std::lock_guard lk(g_img_mu);
        pool = g_img_pool;
    }
    KilnNativeImageUse use{};
    use.size = sizeof(use);
    if (nimg->resolve(pool, pool_key, widget, &use) != KILN_OK) return 0;
    bool moved = false;
    {
        std::lock_guard lk(g_img_mu);
        if (use.epoch != g_img_epoch) {
            g_img_epoch = use.epoch;
            moved = true;
        }
    }
    if (moved) {
        g_core.note_image_epoch_moved(use.epoch);
        pump_image_uploads();
    }
    return use.state == KILN_NIMG_READY ? use.ui_id : 0u;
}

// ---- Fault handling ----
void disable_native_tabs(const char* why) {
    if (g_native_faulted.exchange(true)) return;
    g_avail.fetch_and(~KILN_CHAR_EDITOR_AVAIL_NATIVE_TABS, std::memory_order_relaxed);
    {
        std::lock_guard lk(g_reason_mu);
        g_reason = why;
    }
    logf(KILN_LOG_WARN, "character_editor: native tabs disabled for this session: %s", why);
    report_cap(kCapNative, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}

void disable_preview(const char* why) {
    if (g_preview_faulted.exchange(true)) return;
    g_avail.fetch_and(~KILN_CHAR_EDITOR_AVAIL_PREVIEW, std::memory_order_relaxed);
    logf(KILN_LOG_WARN, "character_editor: draft preview disabled for this session: %s", why);
    report_cap(kCapPreview, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}

void disable_presets(const char* why) {
    if (!(g_avail.fetch_and(~KILN_CHAR_EDITOR_AVAIL_PRESETS, std::memory_order_relaxed) & KILN_CHAR_EDITOR_AVAIL_PRESETS)) return;
    g_presets_ready.store(false, std::memory_order_relaxed);
    g_core.presets().clear();
    logf(KILN_LOG_WARN, "character_editor: mods' presets in the first tab are off for this session: %s", why);
    report_cap(kCapPresets, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}

// ---- Opening the barber screen (docs/re/character-editor-creator.md "Opening and closing the barber screen") ----
void disable_open(const char* why) {
    if (!(g_avail.fetch_and(~KILN_CHAR_EDITOR_AVAIL_OPEN, std::memory_order_relaxed) & KILN_CHAR_EDITOR_AVAIL_OPEN)) return;
    g_core.disable_open();
    logf(KILN_LOG_WARN, "character_editor: opening the barber screen is off for this session: %s", why);
    report_cap(kCapOpen, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}

// The screens by the running build's own names. kiln.types can load after this service: asked again until it knows them.
// UI thread only.
struct HudNames {
    int64_t in_game = -1, no_ui = -1, barber = -1;
};
const HudNames& hud_names() {
    static HudNames n;
    if (n.in_game < 0 || n.barber < 0) {
        constexpr const char* kEnum = "keen::HudScreenType";
        const KilnTypesApi* t = kiln::game_enum::types(g_api);
        n.in_game = kiln::game_enum::value(t, kEnum, "InGame");
        n.no_ui = kiln::game_enum::value(t, kEnum, "NoUi");
        n.barber = kiln::game_enum::value(t, kEnum, "CharacterCustomization");
    }
    return n;
}

uint32_t client_session() {
    KilnSessionInfo info{};
    info.size = sizeof(info);
    if (g_api->session(&info) != KILN_OK || !info.worlds[KILN_WORLD_CLIENT]) return 0;
    return info.sessions[KILN_WORLD_CLIENT];
}

// kiln.ui.screen is the previous completed frame. Use the same UiApp for the live HUD and for the command.
OpenView read_open_view(uintptr_t app, const HudNames& names) {
    OpenView v;
    uintptr_t data = 0, state = 0, play = 0;
    uint8_t page = 0, hud = 0;
    if (!app || !rd(app + g_l.ui_data, data) || !data || !rd(data, state)) return v;
    if (state && !rd(state + g_l.state_ui, page)) return v;
    if (page == KILN_UI_STATE_PLAY && !rd(state + g_l.state_play, play)) return v;
    if (play && !rd(play + g_l.play_hud, hud)) return v;
    v.readable = names.in_game >= 0 && names.barber > 0 && names.barber <= 0xff;
    v.in_play = play != 0;
    v.hud = hud;
    v.in_game = names.in_game;
    v.no_ui = names.no_ui;
    return v;
}

// Inside the game's UI frame, where *UiApp is set (the game clears it at the frame's end): the only place this may run.
void hk_open_insert(const gf::ui::gameUiFrame::tap_confirmInsert::Event&) {
    if (!g_core.open_waiting() || !(g_avail.load(std::memory_order_relaxed) & KILN_CHAR_EDITOR_AVAIL_OPEN)) return;
    const HudNames& names = hud_names();
    uintptr_t app = 0;
    if (!rd(g_l.ui_app, app)) app = 0;
    const auto view = read_open_view(app, names);
    const auto id = g_core.open_step(view, client_session());
    if (!id) return;
    const auto result = gf::ui::entityScreenToggle::call(gf_api(), g_owner, reinterpret_cast<void*>(app), static_cast<uint8_t>(names.barber));
    if (!result.ok()) disable_open("the game's toggleHudScreen faulted");
    else if (!static_cast<uint8_t>(result.value)) g_core.open_rejected(id);  // only AL holds the game's answer
}

// After a UI frame with a request waiting: takes the place inside the frame at the first one, never before.
void install_open() {
    if (!(g_avail.load(std::memory_order_relaxed) & KILN_CHAR_EDITOR_AVAIL_OPEN)) return;
    if (g_subs.open_insert_tap.ok()) return;
    g_subs.open_insert_tap =
        gf::ui::gameUiFrame::tap_confirmInsert::observe(gf_api(), g_owner, &hk_open_insert, 0, 0, "chareditor.open",
            [](KilnHandle) { disable_open("the barber screen's UI frame hook faulted"); });
    if (!g_subs.open_insert_tap.ok()) disable_open("kiln.gate.functions refused the place inside the UI frame");
}

// ---- Native UI widget implementation over kiln::gate::functions ----
uint64_t pack_f2(float a, float b) {
    uint64_t v = 0;
    std::memcpy(&v, &a, 4);
    std::memcpy(reinterpret_cast<uint8_t*>(&v) + 4, &b, 4);
    return v;
}

const char* keep_ui_text(std::string_view s, uint64_t* out_len, uint64_t* out_hash) {
    t_page.text_cur.emplace_back(s);  // deque: earlier elements never move
    const std::string& kept = t_page.text_cur.back();
    if (out_len) *out_len = kept.size();
    if (out_hash) *out_hash = fnv1a64(kept);
    return kept.c_str();
}

uintptr_t text_style_ptr() {
    uintptr_t app = 0, cfg = 0;
    if (!g_l.has_text_recipe || !rd(g_l.ui_app, app) || !app || !rd(app + static_cast<uintptr_t>(g_l.ui_config), cfg) || !cfg)
        return 0;
    return cfg + static_cast<uintptr_t>(g_l.desc_style);
}

class GameUiOps final : public UiOps {
public:
    explicit GameUiOps(const KilnGateFunctionsApi* api) : api_(api) {
        // Reserve stable frame pool on stack/member vector (fixed capacity, never reallocates while frames open)
        frames_.resize(kMaxOpenFrames);
    }

    bool faulted() const noexcept { return faulted_; }

    uintptr_t begin_vstack(float spacing) override {
        if (faulted_ || top_ >= kMaxOpenFrames) return 0;
        uint8_t* f = frames_[top_].bytes;
        std::memset(f, 0, sizeof(FrameSlot));
        if (!gf::ui::vstack::call(api_, g_owner, f, spacing).ok()) return mark_fault(), 0;
        void* node = read_node(f);
        if (node) gf::ui::nodeSize::call(api_, g_owner, node, pack_f2(1.0f, 0.0f));
        return ++top_;
    }

    uintptr_t begin_grid(uint32_t cols, float spacing_x, float spacing_y) override {
        if (faulted_ || top_ >= kMaxOpenFrames) return 0;
        uint8_t* f = frames_[top_].bytes;
        std::memset(f, 0, sizeof(FrameSlot));
        if (!gf::ui::gridLayout::call(api_, g_owner, f, cols, pack_f2(spacing_x, spacing_y)).ok()) return mark_fault(), 0;
        void* node = read_node(f);
        if (node) gf::ui::nodeSize::call(api_, g_owner, node, pack_f2(1.0f, 0.0f));
        return ++top_;
    }

    uintptr_t begin_child(uint64_t id, float fixed_height, float pad_l, float pad_t, float pad_r, float pad_b) override {
        if (faulted_ || top_ >= kMaxOpenFrames) return 0;
        uint8_t* f = frames_[top_].bytes;
        std::memset(f, 0, sizeof(FrameSlot));
        if (!gf::ui::childFrame::call(api_, g_owner, f, id).ok()) return mark_fault(), 0;
        void* node = read_node(f);
        if (node) {
            if (fixed_height > 0.0f && g_l.has_fixed_height) {
                gf::ui::nodeSize::call(api_, g_owner, node, pack_f2(1.0f, 0.0f));
                gf::ui::nodeFixedHeight::call(api_, g_owner, node, fixed_height);
            } else {
                gf::ui::nodeSize::call(api_, g_owner, node, pack_f2(1.0f, 1.0f));
            }
            if (pad_l != 0.0f || pad_t != 0.0f || pad_r != 0.0f || pad_b != 0.0f) {
                alignas(16) float margins[4] = {pad_l, pad_t, pad_r, pad_b};
                gf::ui::nodeMargins::call(api_, g_owner, node, margins);
            }
        }
        return ++top_;
    }

    void end_frame(uintptr_t handle) override {
        if (handle == 0 || handle > top_) return;
        uint8_t* f = frames_[handle - 1].bytes;
        if (!gf::ui::frameEnd::call(api_, g_owner, f).ok()) faulted_ = true;
        top_ = static_cast<size_t>(handle - 1);
    }

    bool fill_rect(uintptr_t handle, uint32_t abgr, float intensity) override {
        if (faulted_ || handle == 0 || handle > top_) return false;
        UiColorTint tint{abgr, intensity};
        if (!gf::ui::fillRect::call(api_, g_owner, frames_[handle - 1].bytes, &tint).ok()) return mark_fault(), false;
        return true;
    }

    bool draw_image(uintptr_t handle, uint32_t ui_image_id, uint32_t abgr, float intensity) override {
        if (faulted_ || handle == 0 || handle > top_ || ui_image_id == 0) return false;
        UiColorTint tint{abgr, intensity};
        if (!gf::ui::drawImage::call(api_, g_owner, frames_[handle - 1].bytes, &ui_image_id, &tint).ok()) return mark_fault(), false;
        return true;
    }

    bool draw_text(std::string_view text, uint32_t abgr, bool small_text, bool centered) override {
        return draw_text_at(text, abgr, small_text, centered ? 0x0202u : 0x0101u);
    }

    // align: across in the low byte, down in the high one; 1 start, 2 middle, 3 end.
    bool draw_text_at(std::string_view text, uint32_t abgr, bool small_text, uint16_t align) {
        if (faulted_ || text.empty()) return false;
        const uintptr_t style = text_style_ptr();
        if (!style) return false;
        alignas(16) uint8_t obj[kTextBufCap]{};
        GameTextView tv{};
        tv.ptr = keep_ui_text(text, &tv.len, &tv.hash);
        if (!gf::ui::nativeTextLine::call(api_, g_owner, obj, &tv, reinterpret_cast<const void*>(style), 1u).ok())
            return mark_fault(), false;
        void* node = nullptr;
        std::memcpy(&node, obj + g_l.desc_node, sizeof(node));
        obj[g_l.desc_shown] = 1;
        if (node) {
            gf::ui::nodeAlign::call(api_, g_owner, node, &align);
            std::memcpy(obj + g_l.desc_align, &align, 2);
            obj[g_l.desc_wrap] = 1;
            gf::ui::nodeSize::call(api_, g_owner, node, pack_f2(1.0f, 0.0f));
        }
        uint16_t flags = 0;
        std::memcpy(&flags, obj + g_l.color_flags, 2);
        if (abgr != 0) {
            obj[g_l.color_bits] |= 1;
            flags |= 0x40;
            UiColorTint tint{abgr, 1.0f};
            std::memcpy(obj + g_l.color_value, &tint, sizeof(tint));
            const uint16_t zero = 0;
            std::memcpy(obj + g_l.color_flags2, &zero, 2);
        }
        if (small_text) {
            flags |= 8;
        }
        std::memcpy(obj + g_l.color_flags, &flags, 2);
        if (!gf::ui::nativeTextDraw::call(api_, g_owner, obj).ok()) return mark_fault(), false;
        return true;
    }

    bool click_test(uintptr_t handle) override {
        if (faulted_ || handle == 0 || handle > top_) return false;
        uint32_t state = 0;
        if (!gf::ui::clickTest::call(api_, g_owner, frames_[handle - 1].bytes, &state, 1u, 1u).ok()) return mark_fault(), false;
        return (state & 0xffu) == 1u;
    }

    uint32_t resolve_image(KilnOwner owner, uint64_t image_key, uintptr_t handle) override {
        if (faulted_ || handle == 0 || handle > top_) return 0;
        return resolve_native_image_for_widget(owner, image_key, frames_[handle - 1].bytes);
    }

private:
    static constexpr size_t kMaxOpenFrames = 32;
    struct alignas(16) FrameSlot {
        uint8_t bytes[kFrameBufCap];
    };
    void* read_node(const uint8_t* f) const {
        void* n = nullptr;
        std::memcpy(&n, f + 8, sizeof(n));  // UiChildFrame / UiVStack / GridLayout node pointer is always +8 (sigdb ui/scope.node)
        return n;
    }
    void mark_fault() { faulted_ = true; }

    const KilnGateFunctionsApi* api_;
    std::vector<FrameSlot> frames_;
    size_t top_ = 0;
    bool faulted_ = false;
};

// ---- Helpers for game state manipulation inside CustomizationPage ----

// Sync vanilla tabs' selected indices (state->selected[0..8]) to match draft.B after a mod called SetDraft.
void sync_vanilla_selections_from_draft(void* state_ptr, const SmallArrayHeader* tabs_hdr, const uint8_t draft_b[44]) {
    if (!state_ptr || !tabs_hdr || !tabs_hdr->data) return;
    SmallArrayHeader sel_hdr{};
    if (!rd(reinterpret_cast<uintptr_t>(state_ptr), sel_hdr) || !sel_hdr.data || sel_hdr.count > sel_hdr.cap ||
        sel_hdr.count < kVanillaTabCount) return;

    const auto read_u32 = [](const uint8_t* p) {
        uint32_t v = 0;
        std::memcpy(&v, p, 4);
        return v;
    };
    const uint32_t want_by_tab[9] = {
        read_u32(draft_b + kSetupPresetOff),     // 0 BodyType
        read_u32(draft_b + kSetupSkinColorOff),  // 1 Skin
        read_u32(draft_b + kSetupHairOff),       // 2 Hair
        read_u32(draft_b + kSetupHairColorOff),  // 3 HairColor
        read_u32(draft_b + kSetupBeardOff),      // 4 Beard
        read_u32(draft_b + kSetupBeardColorOff), // 5 BeardColor
        read_u32(draft_b + kSetupEyeColorOff),   // 6 Eye
        read_u32(draft_b + kSetupEyeBrowColorOff), // 7 EyeBrow
        read_u32(draft_b + kSetupVoiceOff),      // 8 Voice
    };

    const auto tabs_base = reinterpret_cast<uintptr_t>(tabs_hdr->data);
    const auto sel_base = reinterpret_cast<uintptr_t>(sel_hdr.data);
    for (uint32_t ti = 0; ti < 9 && ti < tabs_hdr->count; ++ti) {
        const uintptr_t tab_addr = tabs_base + static_cast<uintptr_t>(ti) * static_cast<uintptr_t>(g_l.tab_stride);
        SmallArrayHeader opt_hdr{};
        if (!rd(tab_addr + kTabOptionsOff, opt_hdr) || !opt_hdr.data || opt_hdr.count > opt_hdr.cap) continue;
        const uint64_t opt_count = std::min<uint64_t>(opt_hdr.count, kTabOptionsInlineCap);
        const auto opts_base = reinterpret_cast<uintptr_t>(opt_hdr.data);
        for (uint64_t oi = 0; oi < opt_count; ++oi) {
            uint32_t id = 0;
            if (rd(opts_base + static_cast<uintptr_t>(oi) * kTabOptionStride + kTabOptionIdOff, id) && id == want_by_tab[ti]) {
                wr(sel_base + static_cast<uintptr_t>(ti) * sizeof(uint64_t), oi);
                break;
            }
        }
    }
}

void apply_camera_preset(void* view_out, uint32_t mode, uint32_t cam) {
    if (!view_out || cam == KILN_CHAR_EDITOR_CAM_DEFAULT) return;
    uintptr_t app = 0, cfg = 0;
    if (!rd(g_l.ui_app, app) || !app || !rd(app + static_cast<uintptr_t>(g_l.ui_config), cfg) || !cfg) return;
    const bool creation = (mode == KILN_CHAR_EDITOR_MODE_CREATOR);
    int64_t off = 0;
    switch (cam) {
        case KILN_CHAR_EDITOR_CAM_FULL_BODY:
            off = creation ? 0 : g_l.cam_barber_body;
            break;
        case KILN_CHAR_EDITOR_CAM_HEAD:
            off = creation ? g_l.cam_creation_head : g_l.cam_barber_head;
            break;
        case KILN_CHAR_EDITOR_CAM_EYES:
            off = creation ? g_l.cam_creation_eyes : g_l.cam_barber_eyes;
            break;
        default:
            return;
    }
    float src[7]{};
    const uintptr_t cam_addr = cfg + static_cast<uintptr_t>(g_l.camera_bundle) + static_cast<uintptr_t>(off);
    if (!seh_read(src, cam_addr, sizeof(src))) return;
    constexpr float kDegToRad = 0.017453292519943295f;
    float out[7] = {src[0], src[1], src[2], src[3], src[4] * kDegToRad, src[5] * kDegToRad, src[6] * kDegToRad};
    seh_write(reinterpret_cast<uintptr_t>(view_out), out, sizeof(out));
}

// ---- Mods' presets as tiles of the first tab (preset_tiles.h) ----
void hk_tile_picture(const gf::ui::customizationOptionGrid::tap_tilePicture::Event& ev) {
    if (!g_tiles->in_grid || ev.tabType != 0 || !ev.imageIdPtr || !ev.stack) return;
    const PresetTile* t = g_tiles->page.tile(ev.option);
    if (!t || !t->image_key) return;
    const void* widget = reinterpret_cast<const void*>(reinterpret_cast<uintptr_t>(ev.stack) + kTileFrameFromRsp);
    const uint32_t ui_id = resolve_native_image_for_widget(g_core.presets().owner(), t->image_key, widget);
    if (ui_id != 0 && wr(reinterpret_cast<uintptr_t>(ev.imageIdPtr), ui_id)) g_tiles->pictured = ev.option + 1;
}

// A tile without a picture of its own shows its base's: the name tells it apart.
void hk_tile_end(const gf::ui::customizationOptionGrid::tap_tileEnd::Event& ev) {
    if (!g_tiles->in_grid || ev.tabType != 0) return;
    const PresetTile* t = g_tiles->page.tile(ev.option);
    if (!t || t->name.empty() || g_tiles->pictured == ev.option + 1) return;
    GameUiOps ops(gf_api());
    ops.draw_text_at(t->name, 0xffffffffu, true, 0x0302u);
    if (ops.faulted()) disable_presets("a native UI call faulted while writing a tile's name");
}

void hk_barber_changed(gf::ui::barberPage::tap_changed::ModifyEvent& ev) {
    if (g_core.presets().has_more()) ev.changed = 1;
}

// UI thread, between two frames of the game's UI.
void install_presets() {
    if (g_presets_ready.load(std::memory_order_relaxed)) return;
    if (!(g_avail.load(std::memory_order_relaxed) & KILN_CHAR_EDITOR_AVAIL_PRESETS)) return;
    const auto* gf = gf_api();
    const auto off = [](KilnHandle) { disable_presets("a hook of the option tiles or the barber's Apply faulted"); };
    if (!g_tiles) g_tiles = new PresetFrame{PresetPage(Mem{&seh_read, &seh_write}, g_l.presets)};
    g_subs.tile_picture_tap =
        gf::ui::customizationOptionGrid::tap_tilePicture::observe(gf, g_owner, &hk_tile_picture, 0, 0, "chareditor.tile.picture", off);
    g_subs.tile_end_tap =
        gf::ui::customizationOptionGrid::tap_tileEnd::observe(gf, g_owner, &hk_tile_end, 0, 0, "chareditor.tile.end", off);
    g_subs.barber_changed_tap =
        gf::ui::barberPage::tap_changed::modify(gf, g_owner, &hk_barber_changed, 0, 0, "chareditor.barber.changed", off);
    if (g_subs.tile_picture_tap.ok() && g_subs.tile_end_tap.ok() && g_subs.barber_changed_tap.ok()) {
        g_presets_ready.store(true, std::memory_order_relaxed);
        return;
    }
    for (gf::Subscription* s : {&g_subs.tile_picture_tap, &g_subs.tile_end_tap, &g_subs.barber_changed_tap}) s->reset();
    disable_presets("kiln.gate.functions refused a place in the option tiles or the barber");
}

// ---- Hook callbacks ----

void hk_game_ui_frame_after(gf::ui::gameUiFrame::AfterEvent& ev) {
    if (ev.unwinding()) return;
    const uint64_t f = g_ui_frame.fetch_add(1, std::memory_order_relaxed) + 1;
    if (g_core.open_waiting()) {
        g_core.check_open_world(client_session());  // even on frames without a published UiApp
        if (g_core.open_waiting()) install_open();
    }
    if (g_core.presets().any() || g_core.presets().has_more()) install_presets();
    g_core.on_ui_frame_tick(f);
    pump_image_uploads();
}

void hk_barber_page_before(gf::ui::barberPage::BeforeEvent&) {
    t_page.in_barber = true;
    t_page.draft = nullptr;  // set again by the CustomizationPage this barber frame draws (never a stale creator draft)
}

void hk_barber_page_after(gf::ui::barberPage::AfterEvent& ev) {
    t_page.in_barber = false;
    if (ev.unwinding()) return;
    // The nested CustomizationPage(mode 0) already reported this frame's draft. When the barber drew no page this frame
    // (a prompt over it), keep an open barber alive without reading any draft.
    if (!t_page.draft) g_core.keep_barber_alive(g_ui_frame.load(std::memory_order_relaxed));
}

void hk_push_update_before(gf::ui::pushCustomizationUpdate::BeforeEvent& ev) {
    if (!t_page.in_barber || !ev.draft || !ev.hasSetup) return;
    uint8_t b[KILN_CHAR_EDITOR_SETUP_BYTES]{};
    if (seh_read(b, reinterpret_cast<uintptr_t>(ev.draft) + static_cast<uintptr_t>(g_l.draft_shown), sizeof(b))) {
        g_core.on_barber_apply(b);
    }
}

void hk_custom_page_before(gf::ui::customizationPage::BeforeEvent& ev) {
    t_page.active = true;
    t_page.mode = ev.mode ? KILN_CHAR_EDITOR_MODE_CREATOR : KILN_CHAR_EDITOR_MODE_BARBER;
    t_page.state = nullptr;
    t_page.view_out = ev.viewOut;
    t_page.draft = ev.draft;
    t_page.reset = ev.reset;
    t_page.tabs_data = 0;
    t_page.tab_count = kVanillaTabCount;
    t_page.text_prev.swap(t_page.text_cur);  // last frame's text stays alive one more frame
    t_page.text_cur.clear();

    // The barber's Reset: the draft is the setup it opened with again. The first frame of an opening asks for it too, and a
    // page just opened has no tiles yet: the character's own has to be known first.
    const bool open = g_core.current_mode() == t_page.mode;
    const bool was_reset = ev.reset && open && t_page.mode == KILN_CHAR_EDITOR_MODE_BARBER;
    t_page.reset_pick = was_reset ? g_core.begin_pick(0) : 0;
    if (g_tiles) {
        g_tiles->page.begin();
        g_tiles->on = open && g_presets_ready.load(std::memory_order_relaxed) && g_core.presets().any();
        g_tiles->in_grid = false;
        g_tiles->pictured = 0;
        g_tiles->picked = false;
    }

    // Apply any pending mod SetDraft right before the page draws so draft A & B are up to date for this frame!
    uint8_t new_setup[KILN_CHAR_EDITOR_SETUP_BYTES]{};
    if (ev.draft && g_core.consume_pending_draft(new_setup)) {
        const auto draft_addr = reinterpret_cast<uintptr_t>(ev.draft);
        uint32_t old_preset = 0, new_preset = 0;
        rd(draft_addr + kSetupPresetOff, old_preset);
        std::memcpy(&new_preset, new_setup + kSetupPresetOff, 4);
        if (new_preset != 0 && new_preset != old_preset) {
            wr(draft_addr + kSetupPresetOff, new_preset);
            wr(draft_addr + kSetupGenderOff, new_setup[kSetupGenderOff]);
        }
        seh_write(draft_addr + static_cast<uintptr_t>(g_l.draft_shown), new_setup, sizeof(new_setup));
        if (t_page.mode == KILN_CHAR_EDITOR_MODE_CREATOR) {
            uintptr_t ui_app = 0;
            if (rd(g_l.ui_app, ui_app) && ui_app) {
                gf::ui::pushCustomizationUpdate::call_unhooked(gf_api(), g_owner, reinterpret_cast<void*>(ui_app), ev.draft, 1u);
            }
        }
    }
}

void hk_custom_page_after(gf::ui::customizationPage::AfterEvent& ev) {
    const uint32_t mode = t_page.mode;
    void* state = t_page.state;
    void* view_out = t_page.view_out;
    const uint8_t reset = t_page.reset;
    t_page.active = false;
    if (ev.unwinding()) return;
    if (g_tiles) g_tiles->page.after_page(reinterpret_cast<uintptr_t>(ev.draft));

    uint64_t cur_tab = 0;
    if (state) {
        const auto st_addr = reinterpret_cast<uintptr_t>(state);
        if (rd(st_addr + static_cast<uintptr_t>(g_l.page_current_tab), cur_tab)) {
            const uint64_t clamped = g_core.clamp_tab_index(mode, cur_tab);
            if (clamped != cur_tab) {
                wr(st_addr + static_cast<uintptr_t>(g_l.page_current_tab), clamped);
                cur_tab = clamped;
            }
        }
        if (cur_tab >= kVanillaTabCount && (cur_tab != t_page.prev_tab || reset)) {
            const uint32_t cam = g_core.slot_camera(mode, static_cast<uint32_t>(cur_tab));
            if (cam != KILN_CHAR_EDITOR_CAM_DEFAULT) apply_camera_preset(view_out, mode, cam);
        }
        t_page.prev_tab = static_cast<uint32_t>(cur_tab);
    }

    uint8_t draft_b[KILN_CHAR_EDITOR_SETUP_BYTES]{};
    const bool have_b = ev.draft && seh_read(draft_b, reinterpret_cast<uintptr_t>(ev.draft) + static_cast<uintptr_t>(g_l.draft_shown), sizeof(draft_b));
    const std::string name = read_name_span(ev.nameSpan);
    const uint64_t frame = g_ui_frame.load(std::memory_order_relaxed);
    if (mode == KILN_CHAR_EDITOR_MODE_BARBER && g_core.open_waiting()) g_core.check_open_world(client_session());
    if (mode == KILN_CHAR_EDITOR_MODE_BARBER && have_b) g_core.on_barber_page(draft_b, frame);
    g_core.on_customization_page(mode, have_b ? draft_b : nullptr, name, static_cast<uint32_t>(cur_tab), frame);
    // Now that the page's draft is the one the pick or the Reset left.
    if (t_page.reset_pick) g_core.push_pick(KILN_CHAR_EDITOR_EV_RESET, 0, t_page.reset_pick);
    if (g_tiles && g_tiles->picked) g_core.push_pick(KILN_CHAR_EDITOR_EV_PRESET, g_tiles->key, g_tiles->pick);
}

void hk_build_tabs_after(gf::ui::buildCustomizationTabs::AfterEvent& ev) {
    if (ev.unwinding() || !t_page.active || !ev.tabs) return;
    const uint32_t mode = ev.mode ? KILN_CHAR_EDITOR_MODE_CREATOR : KILN_CHAR_EDITOR_MODE_BARBER;

    SmallArrayHeader hdr{};
    const auto tabs_addr = reinterpret_cast<uintptr_t>(ev.tabs);
    if (!rd(tabs_addr, hdr) || !hdr.data || hdr.count > hdr.cap || hdr.count > kMaxInlineTabs) return;
    // Recorded even when Kiln appends nothing (faulted, no mod tabs): the tab bar hook moves a stale Kiln index back.
    t_page.tabs_data = reinterpret_cast<uintptr_t>(hdr.data);
    t_page.tab_count = hdr.count;
    if (g_tiles && g_tiles->on) g_tiles->page.append(t_page.tabs_data, hdr.count, g_core.presets().list());
    if (g_native_faulted.load(std::memory_order_relaxed) || hdr.count < kVanillaTabCount || hdr.cap < kMaxInlineTabs ||
        hdr.count >= kMaxInlineTabs)
        return;

    const auto slots = g_core.compute_slots(mode);
    if (slots.empty()) return;

    const size_t max_add = static_cast<size_t>(kMaxInlineTabs - hdr.count);
    const size_t add_n = std::min(slots.size(), max_add);
    const auto base = reinterpret_cast<uintptr_t>(hdr.data);

    for (size_t i = 0; i < add_n; ++i) {
        const SlotAssignment& s = slots[i];
        const uintptr_t entry = base + static_cast<uintptr_t>(hdr.count + i) * static_cast<uintptr_t>(g_l.tab_stride);
        // Zero header portion and initialize safe inline SmallDynamicArray<Option, 64> with alloc=0 so TabEntryDtor never frees.
        uint8_t zero[kTabOptionsInlineOff]{};
        if (!seh_write(entry, zero, sizeof(zero))) {
            disable_native_tabs("faulted writing synthetic customization tab entry");
            return;
        }
        const uint8_t type_val = static_cast<uint8_t>(s.slot_index);
        const uint8_t group_val = 2u;       // group 2 = Name-like (CommitSelections, ApplyPresetSelect, ResetSelections skip it!)
        const uint8_t skip_commit = 1u;
        wr(entry + kTabTypeOff, type_val);
        wr(entry + kTabGroupOff, group_val);
        wr(entry + kTabSkipCommitOff, skip_commit);

        GameTextView lbl{};
        lbl.ptr = keep_ui_text(s.title, &lbl.len, &lbl.hash);
        wr(entry + kTabLabelOff, lbl);

        SmallArrayHeader opt{};
        opt.data = reinterpret_cast<void*>(entry + kTabOptionsInlineOff);
        opt.count = 0;
        opt.cap = kTabOptionsInlineCap;
        opt.grow = nullptr;
        opt.alloc = nullptr;
        wr(entry + kTabOptionsOff, opt);

        const uint8_t cols = 1u;
        const float aspect = 1.0f;
        wr(entry + kTabColsOff, cols);
        wr(entry + kTabAspectOff, aspect);
    }

    const uint64_t new_count = hdr.count + add_n;
    // kiln-game-value: sigdb @ui/CustomizationPage.tabs (a SmallDynamicArray: its count is the header's second word, SmallArrayHeader.count)
    if (wr(tabs_addr + 8, new_count)) t_page.tab_count = new_count;
}

// Moves the page's current tab back when it names a Kiln tab this frame does not have (a mod removed its tab or
// unloaded while it was selected, or native tabs faulted). CustomizationPage reads tabs[current] right after the tab
// bar returns, with no bounds check, so this runs before the bar reads it. The game's own tab indices are never touched.
void move_stale_tab_back(void* state) {
    if (!state) return;
    const uintptr_t at = reinterpret_cast<uintptr_t>(state) + static_cast<uintptr_t>(g_l.page_current_tab);
    uint64_t cur = 0;
    if (!rd(at, cur) || !tab_index_stale(cur, t_page.tab_count)) return;
    wr(at, static_cast<uint64_t>(fallback_tab_index(t_page.mode)));
}

// After a mod's SetDraft the game's tabs still mark the old choices, and the next pick would write them back into the draft.
// Here the page has its state and its list, and nothing has read an index yet.
void sync_page_to_draft(void* state) {
    if (!state || !t_page.draft || !t_page.tabs_data || !g_core.take_sync_vanilla_selections_flag()) return;
    const auto st = reinterpret_cast<uintptr_t>(state);
    uint8_t draft_b[KILN_CHAR_EDITOR_SETUP_BYTES]{};
    if (!seh_read(draft_b, reinterpret_cast<uintptr_t>(t_page.draft) + static_cast<uintptr_t>(g_l.draft_shown), sizeof(draft_b))) return;
    uint64_t cur = 0, before = 0, after = 0;
    SmallArrayHeader selected{};
    if (!rd(st, selected) || !selected.data || selected.count > selected.cap) return;
    const auto picks = reinterpret_cast<uintptr_t>(selected.data);
    const bool shown = rd(st + static_cast<uintptr_t>(g_l.page_current_tab), cur) && cur < kVanillaTabCount &&
                       cur < selected.count && cur < t_page.tab_count && rd(picks + cur * sizeof(uint64_t), before);
    SmallArrayHeader hdr{};
    hdr.data = reinterpret_cast<void*>(t_page.tabs_data);
    hdr.count = t_page.tab_count;
    sync_vanilla_selections_from_draft(state, &hdr, draft_b);
    // The grid on screen keeps its own last index and would put it back.
    if (shown && g_l.presets.page_resync && rd(picks + cur * sizeof(uint64_t), after) && after != before)
        wr(st + g_l.presets.page_resync, uint8_t{1});
}

void hk_tab_bar_override(gf::ui::customizationTabBar::OverrideEvent& ev) {
    if (t_page.active) {
        t_page.state = ev.state;
        move_stale_tab_back(ev.state);  // before the faulted / no-tabs checks: those are exactly when a Kiln index goes stale
        sync_page_to_draft(ev.state);
        if (g_tiles && g_tiles->on)
            g_tiles->page.before_grid(reinterpret_cast<uintptr_t>(ev.state), reinterpret_cast<uintptr_t>(t_page.draft),
                                      g_core.presets().marked());
    }
    if (!t_page.active || g_native_faulted.load(std::memory_order_relaxed) || !ev.entries || !g_core.has_tabs_for_mode(t_page.mode)) {
        ev.call_original();
        return;
    }

    struct TabBarListView {
        const TabBarEntryRaw* data;
        uint64_t count;
    };
    TabBarListView in_list{};
    if (!rd(reinterpret_cast<uintptr_t>(ev.entries), in_list) || !in_list.data || in_list.count == 0 || in_list.count > kVanillaTabCount) {
        ev.call_original();
        return;
    }

    TabBarEntryRaw vanilla[kVanillaTabCount]{};
    if (!seh_read(vanilla, reinterpret_cast<uintptr_t>(in_list.data), static_cast<size_t>(in_list.count) * sizeof(TabBarEntryRaw))) {
        ev.call_original();
        return;
    }

    if (!g_core.build_tab_bar(t_page.mode, vanilla, static_cast<size_t>(in_list.count), &t_page.tab_bar_entries,
                              &t_page.tab_bar_labels)) {
        ev.call_original();
        return;
    }
    // A button sets the current tab to its index: offer only tabs this frame's list has (a tab added after
    // BuildCustomizationTabs ran shows from the next frame).
    auto& bar = t_page.tab_bar_entries;
    bar.erase(std::remove_if(bar.begin(), bar.end(), [](const TabBarEntryRaw& e) { return e.tab_index >= t_page.tab_count; }),
              bar.end());

    TabBarListView kiln_list{t_page.tab_bar_entries.data(), t_page.tab_bar_entries.size()};
    t_page.in_tab_bar = true;
    ev.entries = &kiln_list;
    ev.call_original();
    t_page.in_tab_bar = false;
}

void hk_tab_bar_icon_tap(const gf::ui::customizationTabBar::tap_iconDraw::Event& ev) {
    if (!t_page.in_tab_bar || g_native_faulted.load(std::memory_order_relaxed) || !ev.imageIdPtr || !ev.frame || !ev.stack) return;
    uint8_t tab_index = 0;
    if (!rd(reinterpret_cast<uintptr_t>(ev.stack) + kTabBarIdxFromRsp, tab_index) || tab_index < kVanillaTabCount) return;

    KilnOwner owner = 0;
    uint64_t image_key = 0;
    if (!g_core.slot_icon_image(t_page.mode, tab_index, &owner, &image_key)) return;

    const void* widget = reinterpret_cast<const void*>(reinterpret_cast<uintptr_t>(ev.frame) + kTabBarFrameFromRbp);
    const uint32_t ui_id = resolve_native_image_for_widget(owner, image_key, widget);
    if (ui_id != 0) wr(reinterpret_cast<uintptr_t>(ev.imageIdPtr), ui_id);
}

void hk_option_grid_override(gf::ui::customizationOptionGrid::OverrideEvent& ev) {
    if (t_page.active) t_page.state = ev.state;
    if (!t_page.active || !ev.tab) {
        ev.call_original();
        return;
    }
    // Never let the game draw an entry past this frame's list (stale memory): the tab bar hook keeps the index in range,
    // this is the second line of defence.
    const auto tab_addr = reinterpret_cast<uintptr_t>(ev.tab);
    if (t_page.tabs_data && g_l.tab_stride > 0 && tab_addr >= t_page.tabs_data &&
        (tab_addr - t_page.tabs_data) / static_cast<uintptr_t>(g_l.tab_stride) >= t_page.tab_count) {
        ev.set_result(false);
        return;
    }
    uint8_t tab_type = 0;
    if (!rd(tab_addr + kTabTypeOff, tab_type)) {
        ev.set_result(false);
        return;
    }
    if (tab_type < kVanillaTabCount) {
        uint64_t before = 0;
        if (tab_type != 0 || !g_tiles || !g_tiles->on || !g_tiles->page.index(before)) {
            ev.call_original();
            return;
        }
        g_tiles->in_grid = true;
        ev.call_original();
        g_tiles->in_grid = false;
        const PresetPick pick = g_tiles->page.after_grid(reinterpret_cast<uintptr_t>(t_page.draft), before);
        if (pick.refused) ev.set_result(false);  // nothing to commit
        if (pick.any) {
            g_tiles->picked = true;
            g_tiles->key = pick.key;
            g_tiles->pick = g_core.begin_pick(pick.key);
        }
        return;
    }
    // A Kiln entry (type >= 10) never reaches the game's grid, even after a fault turned native tabs off.
    if (g_native_faulted.load(std::memory_order_relaxed)) {
        ev.set_result(false);
        return;
    }

    // Custom Kiln tab (type >= 10): draw rows with the game's own native UI primitives.
    GameUiOps ops(gf_api());
    g_core.render_slot(t_page.mode, tab_type, ops);
    if (ops.faulted()) disable_native_tabs("a native UI widget call faulted while rendering a custom tab");
    // Return false so CustomizationPage does not overwrite draft.B with vanilla tabs' CommitSelections.
    ev.set_result(false);
}

// ---- Save lifecycle hooks (Creator open / finish / cancel) ----

void* resolve_active_slot_record(void* save_sys, uint16_t explicit_slot, uint16_t* out_slot) {
    if (!save_sys) return nullptr;
    uint16_t slot = explicit_slot;
    if (slot == 0xffffu) {
        uint8_t flag = 0;
        if (!rd(reinterpret_cast<uintptr_t>(save_sys) + static_cast<uintptr_t>(g_l.sys_fallback_flag), flag) || !flag) return nullptr;
        if (!rd(reinterpret_cast<uintptr_t>(save_sys) + static_cast<uintptr_t>(g_l.sys_fallback_slot), slot)) return nullptr;
    }
    if (out_slot) *out_slot = slot;
    const auto r = gf::save::resolveCharacterSlot::call(gf_api(), g_owner, save_sys, slot);
    return r.ok() ? r.value : nullptr;
}

void hk_begin_char_after(gf::save::beginNewCharacter::AfterEvent& ev) {
    if (ev.unwinding() || !ev.resultOut || !ev.saveSystem) return;
    uint8_t status = 0xffu;
    uint16_t slot = 0xffffu;
    const auto res_addr = reinterpret_cast<uintptr_t>(ev.resultOut);
    if (!rd(res_addr, status) || status != 0) return;
    // kiln-game-value: kept: save/BeginNewCharacter's result is {status byte, .., slot at +8} (the Character Editor lanes' read of it); an unreadable slot falls back to the event's; 33.18 integration
    if (!rd(res_addr + 8, slot)) slot = ev.slot;

    void* rec = resolve_active_slot_record(ev.saveSystem, slot, &slot);
    uint8_t guid[16]{};
    uint8_t setup[KILN_CHAR_EDITOR_SETUP_BYTES]{};
    if (rec) {
        const auto rec_addr = reinterpret_cast<uintptr_t>(rec);
        seh_read(guid, rec_addr + static_cast<uintptr_t>(g_l.rec_guid), sizeof(guid));
        seh_read(setup, rec_addr + static_cast<uintptr_t>(g_l.rec_setup), sizeof(setup));
    }
    const std::string name = read_name_span(ev.nameSpan);
    g_core.on_creator_begin(slot, guid, setup, name);
}

void hk_finish_char_before(gf::save::finishNewCharacter::BeforeEvent& ev) {
    t_finish = SaveOpTls{};
    if (!ev.saveSystem) return;
    uint16_t slot = 0xffffu;
    void* rec = resolve_active_slot_record(ev.saveSystem, 0xffffu, &slot);
    if (!rec) return;
    uint8_t state = 0;
    const auto rec_addr = reinterpret_cast<uintptr_t>(rec);
    if (!rd(rec_addr, state) || state != 3u) return;  // only active creator slot (state 3)
    t_finish.valid = true;
    t_finish.slot = slot;
    t_finish.has_guid = seh_read(t_finish.guid, rec_addr + static_cast<uintptr_t>(g_l.rec_guid), sizeof(t_finish.guid));
    t_finish.has_setup = seh_read(t_finish.setup, rec_addr + static_cast<uintptr_t>(g_l.rec_setup), sizeof(t_finish.setup));
    t_finish.name = read_name_span(ev.nameSpan);
    if (t_finish.name.empty()) t_finish.name = read_record_name(rec_addr);
}

void hk_finish_char_after(gf::save::finishNewCharacter::AfterEvent& ev) {
    const SaveOpTls cap = t_finish;
    t_finish = SaveOpTls{};
    if (ev.unwinding() || !cap.valid) return;
    // FinishNewCharacter names a state-3 record and moves it to 4: a record still in state 3 was not finished, so no
    // FINISHED (and no look handoff) for it.
    if (void* rec = resolve_active_slot_record(ev.saveSystem, cap.slot, nullptr)) {
        uint8_t state = 0;
        if (rd(reinterpret_cast<uintptr_t>(rec), state) && state == 3u) return;
    }
    g_core.on_creator_finish(cap.slot, cap.guid, cap.has_guid, cap.setup, cap.has_setup, cap.name);
}

void hk_cancel_char_before(gf::save::cancelNewCharacter::BeforeEvent& ev) {
    t_cancel = SaveOpTls{};
    if (!ev.saveSystem) return;
    uint16_t slot = ev.slot;
    void* rec = resolve_active_slot_record(ev.saveSystem, slot, &slot);
    if (!rec) return;
    uint8_t state = 0;
    const auto rec_addr = reinterpret_cast<uintptr_t>(rec);
    if (!rd(rec_addr, state) || state != 3u) return;  // only cancel of an in-progress creation (state 3), never normal delete!
    t_cancel.valid = true;
    t_cancel.slot = slot;
    t_cancel.has_guid = seh_read(t_cancel.guid, rec_addr + static_cast<uintptr_t>(g_l.rec_guid), sizeof(t_cancel.guid));
}

void hk_cancel_char_after(gf::save::cancelNewCharacter::AfterEvent& ev) {
    const SaveOpTls cap = t_cancel;
    t_cancel = SaveOpTls{};
    if (ev.unwinding() || !cap.valid) return;
    g_core.on_creator_cancel(cap.slot, cap.guid, cap.has_guid);
}

// ---- 3D draft preview hooks (AppearancePrefix + PreviewUpdate hair/beard gradient) ----

bool is_editor_preview_caller(uintptr_t caller, void* out_records) {
    if (caller == g_l.barber_ap_ret) return g_core.current_mode() == KILN_CHAR_EDITOR_MODE_BARBER;
    if (caller == g_l.charsel_ap_ret) {
        const uint16_t creating_slot = g_core.active_creator_slot();
        if (creating_slot == 0xffffu || !out_records) return false;
        const uintptr_t entry = reinterpret_cast<uintptr_t>(out_records) - static_cast<uintptr_t>(g_l.sel_records);
        uint16_t entry_slot = 0xffffu;
        return rd(entry + static_cast<uintptr_t>(g_l.sel_slot), entry_slot) && entry_slot == creating_slot;
    }
    return false;
}

void hk_ap_before(gf::preview::appearancePrefix::BeforeEvent& ev) {
    t_ap.active = false;
    t_ap.records_out = nullptr;
    if (g_preview_faulted.load(std::memory_order_relaxed) || !g_core.has_active_preview()) return;
    if (!is_editor_preview_caller(ev.caller(), ev.out)) return;

    t_ap.active = true;
    t_ap.records_out = ev.out;

    if (!ev.characterSetup) return;
    uint8_t setup_in[KILN_CHAR_EDITOR_SETUP_BYTES]{};
    if (!seh_read(setup_in, reinterpret_cast<uintptr_t>(ev.characterSetup), sizeof(setup_in))) return;

    bool preset_changed = false;
    uint32_t new_preset_id = 0;
    bool hair_ov = false, hair_hide = false, beard_ov = false, beard_hide = false;
    uint32_t hair_item = 0, beard_item = 0;
    if (!g_core.compose_preview_before(setup_in, t_ap.synth_setup, &preset_changed, &new_preset_id, &hair_ov, &hair_item, &hair_hide,
                                       &beard_ov, &beard_item, &beard_hide)) {
        return;
    }
    ev.characterSetup = t_ap.synth_setup;

    // Refresh selections array if preset changed or hair/beard slot item/hide was overridden.
    if ((preset_changed || hair_ov || beard_ov) && ev.selections) {
        const size_t sel_bytes = static_cast<size_t>(g_l.preview.slot_count) * kSelectionRecordBytes;
        if (sel_bytes <= sizeof(t_ap.synth_selections) &&
            seh_read(t_ap.synth_selections, reinterpret_cast<uintptr_t>(ev.selections), sel_bytes)) {
            if (preset_changed && ev.presetRegistry && new_preset_id != 0) {
                gf::characters::presetVisuals::call(gf_api(), g_owner, t_ap.synth_selections, new_preset_id, ev.presetRegistry);
            }
            if (hair_ov && g_l.preview.hair_slot < g_l.preview.slot_count) {
                uint8_t* slot_rec = t_ap.synth_selections + static_cast<size_t>(g_l.preview.hair_slot) * kSelectionRecordBytes;
                const uint32_t item = hair_hide ? 0u : hair_item;
                std::memcpy(slot_rec, &item, sizeof(item));
            }
            if (beard_ov && g_l.preview.beard_slot < g_l.preview.slot_count) {
                uint8_t* slot_rec = t_ap.synth_selections + static_cast<size_t>(g_l.preview.beard_slot) * kSelectionRecordBytes;
                const uint32_t item = beard_hide ? 0u : beard_item;
                std::memcpy(slot_rec, &item, sizeof(item));
            }
            ev.selections = t_ap.synth_selections;
        }
    }
}

void hk_ap_after(gf::preview::appearancePrefix::AfterEvent& ev) {
    const bool active = t_ap.active;
    void* out = t_ap.records_out;
    t_ap.active = false;
    t_ap.records_out = nullptr;
    if (!active || ev.unwinding() || !out || g_preview_faulted.load(std::memory_order_relaxed)) return;

    __try {
        g_core.apply_preview_after(static_cast<uint8_t*>(out), g_l.preview);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        disable_preview("faulted applying body colour overrides to preview records");
    }
}

void hk_preview_gradient_tap(gf::preview::update::tap_hairGradient::ModifyEvent& ev) {
    if (g_preview_faulted.load(std::memory_order_relaxed) || !ev.context) return;
    if (g_core.current_mode() == KILN_CHAR_EDITOR_MODE_NONE || !g_core.has_active_preview()) return;

    const uint32_t color_id = g_core.resolve_preview_gradient_color(
        ev.slot, static_cast<uint8_t>(g_l.preview.hair_slot), static_cast<uint8_t>(g_l.preview.beard_slot));
    if (color_id == 0) return;

    uintptr_t reg = 0;
    if (!rd(reinterpret_cast<uintptr_t>(ev.context) + static_cast<uintptr_t>(g_l.update_gradients), reg) || !reg) return;
    const auto r = gf::visuals::gradientLookup::call(gf_api(), g_owner, reinterpret_cast<const void*>(reg), color_id);
    if (r.ok() && r.value != 0) ev.texture = r.value;
}

// ---- Owner retirement ----
void KILN_CALL on_owner_retiring(KilnOwner owner, void*) {
    kiln::retire::mark(owner);
    std::vector<uint64_t> released;
    g_core.mark_owner_revoked(owner, &released);
    release_pool_keys(released.data(), released.size());
}

// ---- Service C ABI table ----
KilnResult KILN_CALL api_status(KilnCharEditorStatus* out) {
    if (!out || out->size < sizeof(KilnCharEditorStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::string why;
    {
        std::lock_guard lk(g_reason_mu);
        why = g_reason;
    }
    g_core.fill_status(g_avail.load(std::memory_order_relaxed), why, out);
    return KILN_OK;
}

KilnResult KILN_CALL api_state(KilnCharEditorState* out) {
    if (!out || out->size < sizeof(KilnCharEditorState)) return KILN_ERR_INVALID_ARGUMENT;
    g_core.fill_state(g_avail.load(std::memory_order_relaxed), out);
    return KILN_OK;
}

KilnResult KILN_CALL api_set_tab(KilnOwner owner, const KilnCharEditorTab* tab) { return g_core.set_tab(owner, tab); }
KilnResult KILN_CALL api_remove_tab(KilnOwner owner, uint64_t tab_id) { return g_core.remove_tab(owner, tab_id); }
KilnResult KILN_CALL api_clear_owner(KilnOwner owner) {
    std::vector<uint64_t> released;
    const KilnResult rc = g_core.clear_owner(owner, &released);
    release_pool_keys(released.data(), released.size());
    return rc;
}
KilnResult KILN_CALL api_set_preview(KilnOwner owner, uint32_t layer, const KilnCharEditorPreview* preview) {
    return g_core.set_preview(owner, layer, preview);
}
KilnResult KILN_CALL api_set_draft(const uint8_t* setup44) { return g_core.set_draft(setup44); }

KilnResult KILN_CALL api_supply_image(KilnOwner owner, uint64_t key, uint32_t width, uint32_t height, const uint8_t* rgba8,
                                      uint32_t stride) {
    uint64_t pool_key = 0, replaced = 0;
    const KilnResult rc = g_core.supply_image(owner, key, width, height, rgba8, stride, &pool_key, &replaced);
    if (rc == KILN_OK) {
        release_pool_keys(&replaced, 1);
        pump_image_uploads();
    }
    return rc;
}

KilnResult KILN_CALL api_supply_png(KilnOwner owner, uint64_t key, const void* png, uint64_t len, uint32_t width, uint32_t height) {
    std::vector<uint8_t> pixels;
    try {
        if (!tile_picture(png, static_cast<size_t>(len), width, height, pixels)) return KILN_ERR_INVALID_ARGUMENT;
    } catch (const std::bad_alloc&) {
        return KILN_ERR_BUFFER_TOO_SMALL;
    }
    return api_supply_image(owner, key, width, height, pixels.data(), 0);
}

KilnResult KILN_CALL api_release_image(KilnOwner owner, uint64_t key) {
    uint64_t pool_key = 0;
    const KilnResult rc = g_core.release_image(owner, key, &pool_key);
    if (rc == KILN_OK) release_pool_keys(&pool_key, 1);
    return rc;
}

KilnResult KILN_CALL api_poll_events(KilnCharEditorEvent* out, uint32_t cap, uint32_t* count) {
    return g_core.poll_events(out, cap, count);
}

KilnResult KILN_CALL api_open(KilnOwner owner, uint64_t* out_id) {
    if (!(g_avail.load(std::memory_order_relaxed) & KILN_CHAR_EDITOR_AVAIL_OPEN)) return KILN_ERR_UNAVAILABLE;
    return g_core.request_open(owner, out_id, client_session());
}
KilnResult KILN_CALL api_cancel_open(KilnOwner owner, uint64_t id) { return g_core.cancel_open(owner, id); }

KilnResult KILN_CALL api_set_presets(KilnOwner owner, const KilnCharEditorPresetTile* tiles, uint32_t count) {
    if (!(g_avail.load(std::memory_order_relaxed) & KILN_CHAR_EDITOR_AVAIL_PRESETS)) return KILN_ERR_UNAVAILABLE;
    return g_core.presets().set(owner, tiles, count);
}
KilnResult KILN_CALL api_mark_preset(uint64_t key, uint64_t pick, uint32_t flags) {
    if (!(g_avail.load(std::memory_order_relaxed) & KILN_CHAR_EDITOR_AVAIL_PRESETS)) return KILN_ERR_UNAVAILABLE;
    return g_core.presets().mark(key, pick, flags);
}
KilnResult KILN_CALL api_draft_preset(const uint8_t* setup44, uint64_t pick) { return g_core.draft_preset(setup44, pick); }

const KilnCharacterEditorApi kTable = {
    {sizeof(KilnCharacterEditorApi), KILN_CHARACTER_EDITOR_VERSION},
    &api_status,
    &api_state,
    &api_set_tab,
    &api_remove_tab,
    &api_clear_owner,
    &api_set_preview,
    &api_set_draft,
    &api_supply_image,
    &api_release_image,
    &api_poll_events,
    &api_open,
    &api_cancel_open,
    &api_set_presets,
    &api_mark_preset,
    &api_draft_preset,
    &api_supply_png,
};

// ---- Sigdb resolution & hook installation ----
bool load_native_layout(std::string* why) {
    int64_t text_last = 0, frame_last = 0;
    int64_t desc_text = 0, desc_node = 0, desc_shown = 0, desc_align = 0, desc_wrap = 0;
    int64_t color_text = 0, color_bits = 0, color_flags = 0, color_val = 0, color_flags2 = 0;
    if (!sym("ui/UiApp", &g_l.ui_app) || !cst("ui/ui.config", &g_l.ui_config) ||
        !cst("ui/text.lastDword", &text_last) || !cst("ui/frame.lastByte", &frame_last) ||
        !cst("ui/customization_page.draft", &g_l.page_draft) || !cst("ui/customization_page.modified", &g_l.page_modified) ||
        !cst("ui/customization_page.current_tab", &g_l.page_current_tab) || !cst("ui/customization_page.tab_stride", &g_l.tab_stride) ||
        !cst("ui/customization_draft.shown", &g_l.draft_shown) || !cst("ui/customization_page.camera_bundle", &g_l.camera_bundle) ||
        !cst("ui/customization_page.cam_creation_head", &g_l.cam_creation_head) ||
        !cst("ui/customization_page.cam_barber_head", &g_l.cam_barber_head) ||
        !cst("ui/customization_page.cam_creation_eyes", &g_l.cam_creation_eyes) ||
        !cst("ui/customization_page.cam_barber_eyes", &g_l.cam_barber_eyes) ||
        !cst("ui/customization_page.cam_barber_body", &g_l.cam_barber_body) || !cst("ui/barber.draft", &g_l.barber_draft) ||
        !cst("save/char_record.name", &g_l.rec_name) || !cst("save/char_record.guid", &g_l.rec_guid) ||
        !cst("save/char_record.setup", &g_l.rec_setup) || !cst("save/system.fallback_flag", &g_l.sys_fallback_flag) ||
        !cst("save/system.fallback_slot", &g_l.sys_fallback_slot)) {
        *why = "required character-editor sigdb constants did not resolve on this client build";
        return false;
    }
    if (frame_last < 0 || static_cast<size_t>(frame_last + 1) > kFrameBufCap || text_last < 0 ||
        static_cast<size_t>(text_last + 4) > kTextBufCap) {
        *why = "game UI frame or text constructor extent exceeds Kiln's buffer";
        return false;
    }
    // The synthetic tab entries are written at fixed offsets inside one tab entry: refuse a build whose entry is smaller.
    if (g_l.tab_stride < static_cast<int64_t>(kTabAspectOff + sizeof(float)) || g_l.page_current_tab < 0) {
        *why = "game customization tab entry is smaller than Kiln's tab layout";
        return false;
    }
    g_l.frame_bytes = static_cast<int32_t>(frame_last + 1);
    g_l.text_bytes = static_cast<int32_t>(text_last + 4);

    if (cst("ui/tt.descStyle", &g_l.desc_style) && cst("ui/tt.descText", &desc_text) && cst("ui/tt.descNode", &desc_node) &&
        cst("ui/tt.descShown", &desc_shown) && cst("ui/tt.descAlign", &desc_align) && cst("ui/tt.descWrap", &desc_wrap) &&
        cst("ui/tt.colorText", &color_text) && cst("ui/tt.colorBits", &color_bits) && cst("ui/tt.colorFlags", &color_flags) &&
        cst("ui/tt.colorValue", &color_val) && cst("ui/tt.colorFlags2", &color_flags2)) {
        g_l.desc_node = static_cast<int32_t>(desc_node - desc_text);
        g_l.desc_shown = static_cast<int32_t>(desc_shown - desc_text);
        g_l.desc_align = static_cast<int32_t>(desc_align - desc_text);
        g_l.desc_wrap = static_cast<int32_t>(desc_wrap - desc_text);
        g_l.color_bits = static_cast<int32_t>(color_bits - color_text);
        g_l.color_flags = static_cast<int32_t>(color_flags - color_text);
        g_l.color_value = static_cast<int32_t>(color_val - color_text);
        g_l.color_flags2 = static_cast<int32_t>(color_flags2 - color_text);
        g_l.has_text_recipe = g_l.desc_node >= 0 && g_l.desc_node + 8 <= g_l.text_bytes && g_l.desc_shown >= 0 &&
                              g_l.desc_shown < g_l.text_bytes && g_l.desc_align >= 0 && g_l.desc_align + 2 <= g_l.text_bytes &&
                              g_l.desc_wrap >= 0 && g_l.desc_wrap < g_l.text_bytes && g_l.color_bits >= 0 &&
                              g_l.color_bits < g_l.text_bytes && g_l.color_flags >= 0 && g_l.color_flags + 2 <= g_l.text_bytes &&
                              g_l.color_value >= 0 && g_l.color_value + 8 <= g_l.text_bytes && g_l.color_flags2 >= 0 &&
                              g_l.color_flags2 + 2 <= g_l.text_bytes;
    }
    return true;
}

bool load_preview_layout(std::string* why) {
    int64_t stride = 0, base = 0, c0 = 0, c1 = 0, flag = 0, guid = 0, count = 0, sel_stride = 0;
    int64_t body_last = 0, hair = 0, beard = 0;
    if (!sym("ui/BarberAppearancePrefixRet", &g_l.barber_ap_ret) || !sym("ui/CharSelAppearancePrefixRet", &g_l.charsel_ap_ret) ||
        !cst("ui/selection_preview.slot", &g_l.sel_slot) || !cst("ui/selection_preview.records", &g_l.sel_records) ||
        !cst("preview/update.gradients", &g_l.update_gradients) || !cst("preview/prefix.stride", &stride) ||
        !cst("preview/prefix.base", &base) || !cst("preview/prefix.color0_disp", &c0) || !cst("preview/prefix.color1_disp", &c1) ||
        !cst("preview/prefix.flag_disp", &flag) || !cst("preview/prefix.guid_disp", &guid) ||
        !cst("preview/selection.count", &count) || !cst("preview/selection.stride", &sel_stride) ||
        !cst("body/slot.body_last", &body_last) || !cst("body/slot.hair", &hair) || !cst("body/slot.beard", &beard)) {
        *why = "required preview sigdb constants did not resolve on this client build";
        return false;
    }
    if (sel_stride != static_cast<int64_t>(kSelectionRecordBytes) || count <= 0 || count > static_cast<int64_t>(kMaxSelectionSlots)) {
        *why = "preview selection array geometry does not match Kiln's expected record size";
        return false;
    }
    g_l.preview.stride = static_cast<uint32_t>(stride);
    g_l.preview.base = static_cast<uint32_t>(base);
    g_l.preview.color0_disp = static_cast<int32_t>(static_cast<int8_t>(c0));
    g_l.preview.color1_disp = static_cast<int32_t>(static_cast<int8_t>(c1));
    g_l.preview.flag_disp = static_cast<int32_t>(static_cast<int8_t>(flag));
    g_l.preview.guid_disp = static_cast<int32_t>(static_cast<int8_t>(guid));
    g_l.preview.slot_count = static_cast<uint32_t>(count);
    g_l.preview.body_last = static_cast<uint32_t>(body_last);
    g_l.preview.hair_slot = static_cast<uint32_t>(hair);
    g_l.preview.beard_slot = static_cast<uint32_t>(beard);
    return true;
}

}  // namespace

void shutdown() {
    g_avail.fetch_and(~KILN_CHAR_EDITOR_AVAIL_OPEN, std::memory_order_relaxed);
    g_core.disable_open();
    g_avail.fetch_and(~KILN_CHAR_EDITOR_AVAIL_PRESETS, std::memory_order_relaxed);
    g_presets_ready.store(false, std::memory_order_relaxed);
    g_core.presets().clear();
}

void initialize(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    if (!api || !api->service) return;
    g_caps = static_cast<const KilnCapsApi*>(api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));

    // Client-only service: dedicated servers report unavailable and never install UI/preview hooks.
    const bool is_client =
        (api->size >= offsetof(KilnApi, side) + sizeof(api->side)) && api->side && api->side() == KILN_SIDE_CLIENT;
    if (!is_client) {
        {
            std::lock_guard lk(g_reason_mu);
            g_reason = "character editor hooks run on the game client only";
        }
        report_cap(kCapRoot, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client only");
        report_cap(kCapNative, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client only");
        report_cap(kCapPreview, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client only");
        report_cap(kCapOpen, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client only");
        report_cap(kCapPresets, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client only");
        return;
    }

    kiln::retire::attach(api, owner, &on_owner_retiring);
    api->register_service(owner, KilnStr{KILN_CHARACTER_EDITOR_SERVICE, sizeof(KILN_CHARACTER_EDITOR_SERVICE) - 1}, &kTable);

    const KilnGateFunctionsApi* gf = gf_api();
    if (!gf) {
        {
            std::lock_guard lk(g_reason_mu);
            g_reason = "kiln.gate.functions is unavailable";
        }
        report_cap(kCapRoot, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "kiln.gate.functions unavailable");
        report_cap(kCapNative, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "kiln.gate.functions unavailable");
        report_cap(kCapPreview, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "kiln.gate.functions unavailable");
        report_cap(kCapOpen, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "kiln.gate.functions unavailable");
        report_cap(kCapPresets, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "kiln.gate.functions unavailable");
        return;
    }

    // ---- 1. Install native editor lifecycle + custom tab hooks ----
    std::string native_why;
    const bool native_held = g_caps && (kiln_caps_held(g_caps, ks(kCapRoot)) || kiln_caps_held(g_caps, ks(kCapNative)));
    if (native_held) {
        native_why = "held by client policy";
    } else if (!feat(kCapNative)) {
        native_why = "sigdb feature ui.character_editor.native did not resolve on this client build";
    } else if (load_native_layout(&native_why)) {
        g_l.has_fixed_height = gf::ui::nodeFixedHeight::is_resolved(gf);
        g_subs.game_ui_frame_after = gf::ui::gameUiFrame::after(gf, owner, &hk_game_ui_frame_after, 0, 0, "chareditor.frame",
            [](KilnHandle) { disable_open("the game's UI frame observer faulted"); });
        g_subs.custom_page_before = gf::ui::customizationPage::before(gf, owner, &hk_custom_page_before, 0, 0, "chareditor.page.before");
        g_subs.custom_page_after = gf::ui::customizationPage::after(gf, owner, &hk_custom_page_after, 0, 0, "chareditor.page.after");
        g_subs.build_tabs_after = gf::ui::buildCustomizationTabs::after(gf, owner, &hk_build_tabs_after, 0, 0, "chareditor.tabs.after");
        g_subs.tab_bar_override = gf::ui::customizationTabBar::override_fn(gf, owner, &hk_tab_bar_override, 0, 0, "chareditor.tabbar");
        g_subs.tab_bar_icon_tap = gf::ui::customizationTabBar::tap_iconDraw::observe(gf, owner, &hk_tab_bar_icon_tap, 0, 0, "chareditor.tabbar.icon");
        g_subs.option_grid_override = gf::ui::customizationOptionGrid::override_fn(gf, owner, &hk_option_grid_override, 0, 0, "chareditor.grid");
        g_subs.barber_page_before = gf::ui::barberPage::before(gf, owner, &hk_barber_page_before, 0, 0, "chareditor.barber.before");
        g_subs.barber_page_after = gf::ui::barberPage::after(gf, owner, &hk_barber_page_after, 0, 0, "chareditor.barber.after");
        g_subs.push_update_before = gf::ui::pushCustomizationUpdate::before(gf, owner, &hk_push_update_before, 0, 0, "chareditor.push");
        g_subs.begin_char_after = gf::save::beginNewCharacter::after(gf, owner, &hk_begin_char_after, 0, 0, "chareditor.begin");
        g_subs.finish_char_before = gf::save::finishNewCharacter::before(gf, owner, &hk_finish_char_before, 0, 0, "chareditor.finish.before");
        g_subs.finish_char_after = gf::save::finishNewCharacter::after(gf, owner, &hk_finish_char_after, 0, 0, "chareditor.finish.after");
        g_subs.cancel_char_before = gf::save::cancelNewCharacter::before(gf, owner, &hk_cancel_char_before, 0, 0, "chareditor.cancel.before");
        g_subs.cancel_char_after = gf::save::cancelNewCharacter::after(gf, owner, &hk_cancel_char_after, 0, 0, "chareditor.cancel.after");

        const bool hooks_ok = g_subs.game_ui_frame_after.ok() && g_subs.custom_page_before.ok() && g_subs.custom_page_after.ok() &&
                              g_subs.barber_page_before.ok() && g_subs.barber_page_after.ok() && g_subs.push_update_before.ok() &&
                              g_subs.begin_char_after.ok() && g_subs.finish_char_before.ok() && g_subs.finish_char_after.ok() &&
                              g_subs.cancel_char_before.ok() && g_subs.cancel_char_after.ok();
        const bool tabs_ok = hooks_ok && g_subs.build_tabs_after.ok() && g_subs.tab_bar_override.ok() &&
                             g_subs.option_grid_override.ok() && gf::ui::vstack::is_resolved(gf) &&
                             gf::ui::gridLayout::is_resolved(gf) && gf::ui::childFrame::is_resolved(gf) &&
                             gf::ui::frameEnd::is_resolved(gf) && gf::ui::fillRect::is_resolved(gf) &&
                             gf::ui::drawImage::is_resolved(gf) && gf::ui::clickTest::is_resolved(gf);
        // Never leave part of a set installed: a half-installed set would run hooks whose partners are missing.
        if (!hooks_ok) {
            for (gf::Subscription* s :
                 {&g_subs.game_ui_frame_after, &g_subs.custom_page_before, &g_subs.custom_page_after, &g_subs.build_tabs_after,
                  &g_subs.tab_bar_override, &g_subs.tab_bar_icon_tap, &g_subs.option_grid_override, &g_subs.barber_page_before,
                  &g_subs.barber_page_after, &g_subs.push_update_before, &g_subs.begin_char_after, &g_subs.finish_char_before,
                  &g_subs.finish_char_after, &g_subs.cancel_char_before, &g_subs.cancel_char_after})
                s->reset();
        } else if (!tabs_ok) {
            for (gf::Subscription* s :
                 {&g_subs.build_tabs_after, &g_subs.tab_bar_override, &g_subs.tab_bar_icon_tap, &g_subs.option_grid_override})
                s->reset();
        }
        if (hooks_ok) {
            g_avail.fetch_or(KILN_CHAR_EDITOR_AVAIL_HOOKS, std::memory_order_relaxed);
            report_cap(kCapRoot, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
        } else {
            native_why = "kiln.gate.functions refused one or more character editor lifecycle hooks";
            report_cap(kCapRoot, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, native_why.c_str());
        }
        if (tabs_ok) {
            g_avail.fetch_or(KILN_CHAR_EDITOR_AVAIL_NATIVE_TABS, std::memory_order_relaxed);
            report_cap(kCapNative, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
            {
                std::lock_guard lk(g_reason_mu);
                g_reason.clear();
            }
            logf(KILN_LOG_INFO, "character_editor: creator/barber hooks and native custom tabs ready");
        } else if (native_why.empty()) {
            native_why = "native tab hooks or UI widget primitives did not resolve";
            report_cap(kCapNative, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, native_why.c_str());
        }
    }
    if (!(g_avail.load(std::memory_order_relaxed) & KILN_CHAR_EDITOR_AVAIL_NATIVE_TABS)) {
        {
            std::lock_guard lk(g_reason_mu);
            g_reason = native_why;
        }
        const uint32_t rcode = native_held ? KILN_CAP_REASON_POLICY : KILN_CAP_REASON_SYMBOL_MISSING;
        if (!(g_avail.load(std::memory_order_relaxed) & KILN_CHAR_EDITOR_AVAIL_HOOKS))
            report_cap(kCapRoot, KILN_CAP_UNAVAILABLE, rcode, native_why.c_str());
        report_cap(kCapNative, KILN_CAP_UNAVAILABLE, rcode, native_why.c_str());
        logf(KILN_LOG_INFO, "character_editor: native tabs unavailable (%s)", native_why.c_str());
    }

    // Opening the barber screen: needs the lifecycle hooks (they see it open and close). Nothing more is hooked here.
    {
        const char* open_why = nullptr;
        uint32_t open_code = KILN_CAP_REASON_SYMBOL_MISSING;
        if (g_caps && kiln_caps_held(g_caps, ks(kCapOpen))) {
            open_why = "held by client policy";
            open_code = KILN_CAP_REASON_POLICY;
        } else if (!(g_avail.load(std::memory_order_relaxed) & KILN_CHAR_EDITOR_AVAIL_HOOKS)) {
            open_why = "the hooks that see the barber screen open and close are off (ui.character_editor)";
        } else if (!feat(kCapOpen) || !api->session || !cst("ui/ui.data", &g_l.ui_data) ||
                   !cst("ui/state.ui_state", &g_l.state_ui) || !cst("ui/state.play", &g_l.state_play) ||
                   !cst("ui/play.hud_screen", &g_l.play_hud) || !gf::ui::entityScreenToggle::is_resolved(gf) ||
                   !gf::ui::gameUiFrame::tap_confirmInsert::is_resolved(gf)) {
            open_why = "sigdb feature ui.character_editor.open did not resolve on this client build";
        }
        if (open_why) {
            report_cap(kCapOpen, KILN_CAP_UNAVAILABLE, open_code, open_why);
            logf(KILN_LOG_INFO, "character_editor: opening the barber screen unavailable (%s)", open_why);
        } else {
            g_avail.fetch_or(KILN_CHAR_EDITOR_AVAIL_OPEN, std::memory_order_relaxed);
            report_cap(kCapOpen, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
        }
    }

    // Mods' presets in the first tab: every route of a pick has to be closed, or no tile is offered. Nothing is hooked here.
    {
        const char* why = nullptr;
        uint32_t code = KILN_CAP_REASON_SYMBOL_MISSING;
        int64_t resync = 0;
        if (g_caps && kiln_caps_held(g_caps, ks(kCapPresets))) {
            why = "held by client policy";
            code = KILN_CAP_REASON_POLICY;
        } else if (!g_subs.build_tabs_after.ok() || !g_subs.tab_bar_override.ok() || !g_subs.option_grid_override.ok()) {
            why = "the hooks of the page's tabs are off (ui.character_editor.native)";
        } else if (!feat(kCapPresets) || !cst("ui/customization_page.grid_resync", &resync) || resync <= 0 ||
                   !gf::ui::customizationOptionGrid::tap_tilePicture::is_resolved(gf) ||
                   !gf::ui::customizationOptionGrid::tap_tileEnd::is_resolved(gf) ||
                   !gf::ui::barberPage::tap_changed::is_resolved(gf)) {
            why = "sigdb feature ui.character_editor.presets did not resolve on this client build";
        }
        if (why) {
            report_cap(kCapPresets, KILN_CAP_UNAVAILABLE, code, why);
            logf(KILN_LOG_INFO, "character_editor: mods' presets in the first tab unavailable (%s)", why);
        } else {
            g_l.presets.tab_stride = static_cast<size_t>(g_l.tab_stride);
            g_l.presets.page_tab = static_cast<size_t>(g_l.page_current_tab);
            g_l.presets.page_resync = static_cast<size_t>(resync);
            g_avail.fetch_or(KILN_CHAR_EDITOR_AVAIL_PRESETS, std::memory_order_relaxed);
            report_cap(kCapPresets, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
        }
    }

    // ---- 2. Install 3D draft preview hooks ----
    std::string preview_why;
    const bool preview_held = g_caps && kiln_caps_held(g_caps, ks(kCapPreview));
    if (preview_held) {
        preview_why = "held by client policy";
    } else if (!feat(kCapPreview)) {
        preview_why = "sigdb feature ui.character_editor.preview did not resolve on this client build";
    } else if (load_preview_layout(&preview_why)) {
        g_subs.ap_before = gf::preview::appearancePrefix::before(gf, owner, &hk_ap_before, 50, 0, "chareditor.preview.before");
        g_subs.ap_after = gf::preview::appearancePrefix::after(gf, owner, &hk_ap_after, -50, 0, "chareditor.preview.after");
        g_subs.preview_gradient_tap =
            gf::preview::update::tap_hairGradient::modify(gf, owner, &hk_preview_gradient_tap, 0, 0, "chareditor.preview.grad");
        if (g_subs.ap_before.ok() && g_subs.ap_after.ok() && g_subs.preview_gradient_tap.ok()) {
            g_avail.fetch_or(KILN_CHAR_EDITOR_AVAIL_PREVIEW, std::memory_order_relaxed);
            report_cap(kCapPreview, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
            logf(KILN_LOG_INFO, "character_editor: creator/barber 3D draft preview ready");
        } else {
            g_subs.ap_before.reset();
            g_subs.ap_after.reset();
            g_subs.preview_gradient_tap.reset();
            preview_why = "kiln.gate.functions refused one or more preview hooks";
            report_cap(kCapPreview, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, preview_why.c_str());
        }
    }
    if (!(g_avail.load(std::memory_order_relaxed) & KILN_CHAR_EDITOR_AVAIL_PREVIEW) && !preview_why.empty()) {
        report_cap(kCapPreview, KILN_CAP_UNAVAILABLE,
                   preview_held ? KILN_CAP_REASON_POLICY : KILN_CAP_REASON_SYMBOL_MISSING, preview_why.c_str());
        logf(KILN_LOG_INFO, "character_editor: draft preview unavailable (%s)", preview_why.c_str());
    }
}

}  // namespace kiln::chareditor
