// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json (outlines, the overlay, Kiln's
// menu lines; nothing of it reaches another player); DESIGN 8.1 G15)
// gate: raw-function resolves non-function return-address and data anchors ui/MainMenuSettingsA, ui/MainMenuSettingsB, ui/SystemMenuSettings, ui/UiApp via api->symbol; all game function hooks and calls use kiln::gate::functions
// kiln.ui: the game's own UI (docs/re/game-ui.md, sigdb/symbols/client.d/ui.json).
//  - GameUiFrame: the game's UI update, once per UI frame on the UI thread (also in the main menu). After it Kiln reads
//    the UI state (keen::UiState, keen::HudScreenType, the interaction entity, the crafting menu's selection, the
//    text language), delivers menu-entry activations, screen changes and UI ticks.
//  - MainMenuEntry / SystemMenuEntry: the game's menu-entry renderers (immediate mode: the call draws the entry, takes
//    part in focus and gamepad/keyboard navigation and returns true on activation). Called from the menu builders'
//    Settings entry (identified by the call's return address), Kiln first draws its own entries through the same
//    renderer. Technique credit: ShroudForge 1.7.6 (MIT, modules/game-runtime/native/
//    main-menu/manage_native_main_menu.cpp), which put a "ShroudForge" entry before the main menu's Settings entry
//    the same way (there by patching the two call sites; here by one inline hook on the renderer).
//  - CraftingMenu: the crafting menu builder, every frame while a crafting menu is open: station entity and the
//    selected recipe.
#include <windows.h>
#include <intrin.h>

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <deque>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

#include "hud_screens.h"
#include "game_functions/ui.g.h"
#include "kiln_game_enum.hpp"
#include "menu_rows.h"
#include "menu_site.h"
#include "native_images.h"
#include "overlay_store.h"
#include "overlay_guard_runtime.h"
#include "seq_snap.h"
#include "ui.h"
#include "ui_text.h"
#include "theme.h"

namespace kui {
namespace {
// The Mods entry's caption with the overlay drawing off ("Mods: <why>", in the language of Kiln's texts): interned, so the
// menu hooks on the UI thread read a stable string while set_texts swaps it
std::atomic<const std::string*> g_native_mods_status{nullptr};

// ---- layout (sigdb) ----
struct Layout {
    uintptr_t ui_app = 0;           // ui/UiApp: the UI frame context while a UI frame runs, else stale/null
    int64_t ui_data = 0;            // ctx + ui.data -> GameUiData*
    int64_t sys_data = 0;           // GameUiFrame's first argument + sys.data -> GameUiData*
    int64_t state_ui = 0;           // *(GameUiData) = state; + state.ui_state: u8 keen::UiState
    int64_t state_play = 0;         // state + state.play -> play data
    int64_t play_hud = 0;           // play + play.hud_screen: u8 keen::HudScreenType
    int64_t play_interaction = 0;   // play + play.interaction: u32 (the station's keen::WorkshopId at a crafting station [rt])
    int64_t play_target = 0;        // play + play.target: u32 entity the screen is about (0: the constant did not resolve)
    int64_t data_loca = 0;          // GameUiData + data.loca_pool -> LocaPool*
    int64_t loca_language = 0;      // LocaPool + content/loca.language: u32 keen::LanguageId
    int64_t craft_recipe = 0;       // GameUiData + data.craft_recipe: u32 (the player's own crafting menu)
    int64_t station_recipe = 0;     // GameUiData + data.station_recipe -> u32* (a station's)
    uintptr_t main_ret_a = 0, main_ret_b = 0, sys_ret = 0;
    uintptr_t image_lo = 0, image_hi = 0;  // the game's executable image (menu_site.h)
    bool screens = false, main_menu = false, system_menu = false, crafting = false, language = false;
} L;

// ---- the game's text and menu-entry arguments ----
struct GameText {  // the UI's string view: UTF-8, byte length, FNV-1a 64 of the bytes (sign-extended, like the game)
    const char* p;
    uint64_t n;
    uint64_t fnv;
};
static_assert(sizeof(GameText) == 24);
struct MainDesc {  // MainMenuEntry's descriptor: text + 8 option bytes (copied from the entry Kiln draws before)
    GameText text;
    uint8_t options[8];
};
static_assert(sizeof(MainDesc) == 32);

uint64_t fnv64(const char* p, size_t n) {
    uint64_t h = 0xcbf29ce484222325ull;
    for (size_t i = 0; i < n; ++i) {
        h ^= static_cast<uint64_t>(static_cast<int64_t>(static_cast<int8_t>(p[i])));
        h *= 0x100000001b3ull;
    }
    return h;
}

// Labels live for the process (the UI may keep a pointer to a drawn string until it renders): interned, never freed.
std::mutex g_text_mu;
std::deque<std::string> g_text_arena;
std::unordered_map<std::string, const std::string*> g_text_index;
const std::string* intern(KilnStr s) {
    std::string v(s.ptr ? s.ptr : "", s.ptr ? s.len : 0);
    std::lock_guard lk(g_text_mu);
    auto it = g_text_index.find(v);
    if (it != g_text_index.end()) return it->second;
    g_text_arena.push_back(v);
    const std::string* p = &g_text_arena.back();
    g_text_index.emplace(v, p);
    return p;
}

GameText status_text() {
    const std::string* s = g_native_mods_status.load(std::memory_order_acquire);
    static const std::string empty;
    if (!s) s = &empty;
    return GameText{s->c_str(), s->size(), fnv64(s->data(), s->size())};
}

struct Entry {
    KilnHandle handle;
    KilnOwner owner;
    uint32_t menu;
    int32_t order;
    uint64_t seq;
    KilnUiMenuFn fn;
    void* user;
    const std::string* text;  // interned
    uint64_t fnv;
    uint32_t flags;
};
// Vector guarded by g_mu with a lock-free monotonic generation + size hint so after_frame() reads its
// thread-local cached copy with zero mutex locks and zero heap allocations on steady frames. Keeps vector-like
// push_back / size / empty / initializer-list assignment for host tests that include game.cpp directly.
template <typename T>
struct TrackedVec {
    void push_back(const T& v) {
        data_.push_back(v);
        publish();
    }
    void push_back(T&& v) {
        data_.push_back(std::move(v));
        publish();
    }
    TrackedVec& operator=(std::initializer_list<T> il) {
        data_ = il;
        publish();
        return *this;
    }
    void swap_into(std::vector<T>& out) {
        out.swap(data_);
        publish();
    }
    template <typename Pred>
    size_t erase_if(Pred&& pred) {
        const size_t n = std::erase_if(data_, std::forward<Pred>(pred));
        if (n) publish();
        return n;
    }
    void clear() {
        if (data_.empty()) return;
        data_.clear();
        publish();
    }
    size_t size() const { return data_.size(); }
    bool empty() const { return data_.empty(); }
    auto begin() { return data_.begin(); }
    auto end() { return data_.end(); }
    auto begin() const { return data_.begin(); }
    auto end() const { return data_.end(); }
    const std::vector<T>& vec() const { return data_; }
    uint64_t gen() const noexcept { return gen_.load(std::memory_order_acquire); }
    size_t size_fast() const noexcept { return size_.load(std::memory_order_acquire); }

private:
    void publish() noexcept {
        gen_.fetch_add(1, std::memory_order_release);
        size_.store(data_.size(), std::memory_order_release);
    }
    std::vector<T> data_;
    std::atomic<uint64_t> gen_{0};
    std::atomic<size_t> size_{0};
};

std::mutex g_mu;  // entries, subscribers, pending
TrackedVec<Entry> g_entries;
uint64_t g_seq = 0;
std::atomic<uint64_t> g_entries_version{0};

struct ScreenSub {
    KilnHandle handle;
    KilnOwner owner;
    KilnUiScreenFn fn;
    void* user;
};
struct TickSub {
    KilnHandle handle;
    KilnOwner owner;
    KilnUiTickFn fn;
    void* user;
};
struct FrameTickSub {
    KilnHandle handle;
    KilnOwner owner;
    KilnUiFrameTickFn fn;
    void* user;
};
TrackedVec<ScreenSub> g_screen_subs;
TrackedVec<TickSub> g_tick_subs;
TrackedVec<FrameTickSub> g_ftick_subs;
TrackedVec<KilnHandle> g_pending;  // activated entries, delivered after the frame
std::atomic<uint64_t> g_draws{0}, g_clicks{0}, g_frames{0};

template <typename T>
bool handle_live(const TrackedVec<T>& list, KilnHandle h) {
    std::lock_guard lk(g_mu);
    for (const T& x : list.vec())
        if (x.handle == h) return true;
    return false;
}

template <typename T>
void sync_cached_subs(const TrackedVec<T>& master, std::vector<T>& cache, uint64_t& cache_gen) {
    const uint64_t cur = master.gen();
    if (cache_gen == cur) return;
    std::lock_guard lk(g_mu);
    cache = master.vec();
    cache_gen = master.gen();
}

// last frame's screen: lock-free single-writer seqlock (UI thread writes in after_frame; any thread reads)
SeqSnap<KilnUiScreen> g_screen_snap;
std::atomic<uint8_t> g_ui_state_now{0};
KilnUiScreen g_screen{};
KilnUiScreen g_prev{};
bool g_have_prev = false;

// crafting menu this frame (UI thread only)
struct Craft {
    uint64_t frame = 0;
    uint8_t kind = 0;
    uint32_t station = 0;
    uint32_t recipe = 0;
} g_craft;
std::atomic<uint32_t> g_workshop{0};
std::atomic<uint32_t> g_workshop_station{0xFFFFFFFFu};  // the station the workshop was seen with
thread_local bool t_in_builder = false;                 // inside the crafting menu builder (its list lookups)
thread_local uint32_t t_builder_station = 0;
uint64_t g_frame_no = 0;
DWORD g_ui_thread = 0;

struct GameFrameSubs {
    std::mutex mu;
    kiln::gate::functions::Subscription before;
    kiln::gate::functions::Subscription after;
    kiln::gate::functions::Subscription main_before;
    kiln::gate::functions::Subscription sys_before;
    kiln::gate::functions::Subscription sys_after;
    kiln::gate::functions::Subscription craft_before;
    kiln::gate::functions::Subscription craft_after;
};
GameFrameSubs& game_frame_subs() {
    static auto* s = new GameFrameSubs;  // never destroyed: static dtors must not call into kiln-core at process exit
    return *s;
}
const KilnGateFunctionsApi* game_gf_api() noexcept {
    if (const auto* t = kiln::gate::functions::bound()) return t;
    if (g_api && g_api->size >= offsetof(KilnApi, service) + sizeof(g_api->service) && g_api->service) {
        return kiln::gate::functions::bind_from(g_api);
    }
    return nullptr;
}
thread_local bool t_in_kiln_main_entry = false;
thread_local bool t_in_kiln_sys_entry = false;
struct ReentryGuard {
    bool& flag;
    bool prev;
    explicit ReentryGuard(bool& f) noexcept : flag(f), prev(f) { flag = true; }
    ~ReentryGuard() { flag = prev; }
    ReentryGuard(const ReentryGuard&) = delete;
    ReentryGuard& operator=(const ReentryGuard&) = delete;
};
KilnHandle g_builtin[2] = {0, 0};  // Kiln's own "Mods" entries (main menu, pause menu)

// ---- guarded reads (no C++ objects in these frames: __try) ----
template <typename T>
bool rd(uintptr_t a, T& out) {
    if (a < 0x10000) return false;
    __try {
        out = *reinterpret_cast<const T*>(a);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

struct Raw {
    uint8_t ui_state, hud;
    uint32_t interaction, language;
    uint32_t target;  // play.target, read only while a chest-style transfer screen shows (target_screen)
};

// keen::HudScreenType FactoryCrafting: a production station's screen (kiln, smelter, loom). The game draws it with its
// chest-style transfer screen (PlayStateUi -> 0xb9d0f0 mode 2 on 26430625), not with CraftingMenu (docs/re/game-ui.md
// section 5): no builder frame names it, so Kiln.Ui reports it from the HUD screen, play.interaction and play.target.
// The screens PlayStateUi's switch (0xc61135) sends to the chest-style transfer screen 0xb9d0f0, which finds the other
// inventory by play.target: StorageChest (mode 0), CommerceProductChest (mode 1), FactoryCrafting (mode 2). Since
// 0.2.0-dev.30 (kiln.ui.inventory's screen view: a chest's entity) for all three; before, the factory only. Since
// 0.2.0-dev.32.16 their numbers come from the build's reflection by name (hud_screens.h; game_ready), published once.
hud_screens::TargetScreens g_hud_targets;
std::atomic<bool> g_hud_targets_read{false};
bool target_screen(uint8_t hud) {
    return g_hud_targets_read.load(std::memory_order_acquire) && hud_screens::is_target(g_hud_targets, hud);
}
std::atomic<uint32_t> g_target{0};  // play.target of the last UI frame while a target_screen showed, else 0

bool read_state(uintptr_t sys10, Raw* r) {
    r->ui_state = r->hud = 0;
    r->interaction = r->language = r->target = 0;
    uintptr_t data = 0, state = 0, play = 0;
    if (!rd(sys10 + L.sys_data, data) || !data) return false;
    if (!rd(data, state) || !state) return true;  // no state yet
    rd(state + L.state_ui, r->ui_state);
    if (rd(state + L.state_play, play) && play && r->ui_state == KILN_UI_STATE_PLAY) {
        rd(play + L.play_hud, r->hud);
        rd(play + L.play_interaction, r->interaction);
        if (target_screen(r->hud) && L.play_target) rd(play + L.play_target, r->target);
    }
    if (L.language) {
        uintptr_t pool = 0;
        if (rd(data + L.data_loca, pool) && pool) rd(pool + L.loca_language, r->language);
    }
    return true;
}

// The crafting menu's selected recipe, right after its builder ran (the UI context is still current).
uint32_t read_craft_recipe(uint32_t station) {
    uintptr_t ctx = 0, data = 0;
    if (!rd(L.ui_app, ctx) || !ctx || !rd(ctx + L.ui_data, data) || !data) return 0;
    uint32_t id = 0;
    if (!station) {
        rd(data + L.craft_recipe, id);
    } else {
        uintptr_t slot = 0;
        if (rd(data + L.station_recipe, slot) && slot) rd(slot, id);
    }
    return id;
}

// ---- guarded subscriber calls ----
bool call_entry(KilnUiMenuFn fn, KilnHandle h, void* user) {
    __try {
        fn(h, user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool call_screen(KilnUiScreenFn fn, const KilnUiScreen* a, const KilnUiScreen* b, void* user) {
    __try {
        fn(a, b, user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool call_tick(KilnUiTickFn fn, const KilnUiScreen* a, void* user) {
    __try {
        fn(a, user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool call_ftick(KilnUiFrameTickFn fn, uint64_t frame, void* user) {
    __try {
        fn(frame, user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool same_screen(const KilnUiScreen& a, const KilnUiScreen& b) {
    return a.ui_state == b.ui_state && a.hud_screen == b.hud_screen && a.crafting == b.crafting &&
           a.interaction == b.interaction && a.station == b.station && a.workshop == b.workshop && a.recipe == b.recipe &&
           a.language == b.language;
}

const char* state_name(uint8_t s) {
    static const char* names[] = {"None", "Preload", "PreGame", "Load", "LoreIntro", "LoreOutro", "Credits", "Play"};
    return s < 8 ? names[s] : "?";
}

// Which mods' entries the menus draw (menu_rows.h; KILN_UI_MENU_SHOW_*, set by Kiln.Ui from Kiln's setting).
std::atomic<uint32_t> g_shown{menu_rows::kNativeDefault};  // ALWAYS until Kiln.Ui (which lists them) says otherwise

bool is_builtin(const Entry& e) { return e.handle && (e.handle == g_builtin[0] || e.handle == g_builtin[1]); }
bool visible(const Entry& e) { return !(e.flags & KILN_UI_ENTRY_HIDDEN) && e.text && !e.text->empty(); }
bool drawing_order(const Entry& a, const Entry& b) { return a.order != b.order ? a.order < b.order : a.seq < b.seq; }

// The visible entries of one menu, in order (snapshot under the lock).
std::vector<Entry> visible_of(uint32_t menu) {
    std::vector<Entry> out;
    std::lock_guard lk(g_mu);
    for (const Entry& e : g_entries)
        if (e.menu == menu && visible(e)) out.push_back(e);
    std::stable_sort(out.begin(), out.end(), drawing_order);
    return out;
}

// Can this menu scroll in this process (menu_rows.h's `scrolls`)? Only the pause menu, while menu_scroll.cpp is on.
// Since dev.29 the pause menu is wrapped by the rows' height (menu_scroll.h), so AUTO draws every mod's row whether
// this call is wrapped or not: the rows must not change with the wrap, or the height read in one state would not hold
// in the other (wrapped: every row, too tall; unwrapped: the rule few, fits; and back).
bool scrolls(uint32_t menu) { return menu == KILN_UI_MENU_PAUSE && scroll_on(); }

// The entries one menu draws in this builder call: Kiln's own Mods entry always, the mods' as the mode says
// (menu_rows.h).
std::vector<Entry> entries_of(uint32_t menu) {
    return menu_rows::pick(visible_of(menu), g_shown.load(std::memory_order_relaxed), is_builtin, scrolls(menu));
}

void activated(KilnHandle h) {
    g_clicks.fetch_add(1, std::memory_order_relaxed);
    std::lock_guard lk(g_mu);
    if (g_pending.size() < 64) g_pending.push_back(h);
}

// ---- hooks ----
// Is this renderer call the main menu's Settings entry (menu_site.h)? `r` is the renderer's return address and `frame`
// this detour's own return-address slot. Another module that patched the game's Settings calls (ShroudForge's native
// runtime) calls the renderer from its own code; the game's return address is then above that module's frame. The
// slot holding `r` is looked for first (kiln.hooks may run code of its own between the renderer and this detour).
menu_site::OncePerFrame g_wrapped_frame;  // UI thread
std::atomic<bool> g_wrapped_said{false};

void say_wrapped(uintptr_t r) {
    if (g_wrapped_said.exchange(true)) return;
    char where[96] = "code of no module";
    HMODULE mod = nullptr;
    wchar_t path[1024];
    if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                           reinterpret_cast<LPCWSTR>(r), &mod) && mod) {
        const DWORD n = GetModuleFileNameW(mod, path, 1024);
        const wchar_t* name = path;
        for (DWORD i = 0; i < n && i < 1024; ++i)
            if (path[i] == L'\\' || path[i] == L'/') name = path + i + 1;
        char narrow[64] = "";
        if (n && n < 1024) WideCharToMultiByte(CP_UTF8, 0, name, -1, narrow, sizeof narrow - 1, nullptr, nullptr);
        std::snprintf(where, sizeof where, "%s+0x%llx", narrow[0] ? narrow : "a module",
                      static_cast<unsigned long long>(r - reinterpret_cast<uintptr_t>(mod)));
    }
    logf(KILN_LOG_INFO, "ui: the main menu's Settings entry is drawn through %s (it patched the game's call): Kiln's menu "
                        "entries are drawn before it all the same", where);
}

bool settings_entry(uintptr_t r, const uintptr_t* frame) {
    menu_site::Where w;
    w.caller = r;
    w.site[0] = L.main_ret_a;
    w.site[1] = L.main_ret_b;
    w.image_lo = L.image_lo;
    w.image_hi = L.image_hi;
    if (frame && menu_site::needs_stack_scan(w)) {
        ULONG_PTR lo = 0, hi = 0;
        GetCurrentThreadStackLimits(&lo, &hi);
        const auto* top = reinterpret_cast<const uintptr_t*>(hi);
        if (reinterpret_cast<ULONG_PTR>(frame) >= lo && frame < top) {
            if (const uintptr_t* slot = menu_site::find_return_slot(r, frame, top)) {
                w.above = slot + 1;
                w.slots = static_cast<size_t>(top - w.above);
            }
        }
    }
    const menu_site::Call call = menu_site::classify(w);
    if (call == menu_site::Call::wrapped) say_wrapped(r);
    return menu_site::draws(call, g_wrapped_frame, g_frame_no);  // a second call in a frame (a wrapper's, a mod's detour's) draws no second set
}

void on_main_entry_before(kiln::gate::functions::ui::mainMenuEntry::BeforeEvent& ev) {
    if (t_in_kiln_main_entry) return;
    const auto* d = static_cast<const MainDesc*>(ev.desc);
    void* state = ev.state;
    const uintptr_t r = ev.caller();  // the renderer's return address, read before the original
    if (d && settings_entry(r, static_cast<const uintptr_t*>(_AddressOfReturnAddress()))) {
        start_drawn("the main menu");  // progress.json: once (an atomic test on later frames)
        page_main_menu_drawn(state);   // a menu-key request for the main-menu page is served here (menu_page.cpp)
        const KilnGateFunctionsApi* gf_api = game_gf_api();
        for (const Entry& e : entries_of(KILN_UI_MENU_MAIN)) {
            MainDesc c = *d;  // the Settings entry's option bytes: same style, same behaviour
            // Full page contents require ImGui. Keep the same native row/slot and
            // toggle its status caption, never an empty Credits page or extra row.
            // With the drawing on, the row's own text and its hash as they were made (nothing changes for a normal start).
            // After Kiln's menu fell back to the game's own rows (no frame of the overlay showed), as with the drawing off.
            if (!menu_in_overlay() && g_menu_open.load() && e.handle == g_builtin[0])
                c.text = status_text();
            else
                c.text = GameText{e.text->c_str(), e.text->size(), e.fnv};
            g_draws.fetch_add(1, std::memory_order_relaxed);
            bool clicked = false;
            {
                ReentryGuard guard(t_in_kiln_main_entry);
                const auto res = kiln::gate::functions::ui::mainMenuEntry::call(gf_api, g_owner, state, &c);
                clicked = res.ok() && res.value;
            }
            if (!clicked) continue;
            // Kiln's own MODS entry: the game's own page switch, here as the game does for its entries (menu_page.cpp). The
            // page is Kiln's menu in the overlay too: watched for a frame of it on the screen (overlay_menu_ask)
            if (e.handle == g_builtin[0] && overlay_menu_ask() && page_open_from_entry(state)) {
                g_clicks.fetch_add(1, std::memory_order_relaxed);
                continue;
            }
            activated(e.handle);
        }
    }
}

void on_sys_entry_before(kiln::gate::functions::ui::systemMenuEntry::BeforeEvent& ev) {
    if (t_in_kiln_sys_entry) return;
    const uintptr_t ret = ev.caller();  // the game's call site, read before the original
    if (ev.text && ret == L.sys_ret) {
        const KilnGateFunctionsApi* gf_api = game_gf_api();
        uint32_t rows = 0;
        for (const Entry& e : entries_of(KILN_UI_MENU_PAUSE)) {
            ++rows;
            const bool status_row = !menu_in_overlay() && g_menu_open.load() && e.handle == g_builtin[1];
            const GameText c = status_row
                ? status_text()
                : GameText{e.text->c_str(), e.text->size(), e.fnv};
            g_draws.fetch_add(1, std::memory_order_relaxed);
            bool clicked = false;
            {
                ReentryGuard guard(t_in_kiln_sys_entry);
                const auto res = kiln::gate::functions::ui::systemMenuEntry::call(
                    gf_api, g_owner, &c, ev.flags, static_cast<uint8_t>((e.flags & KILN_UI_ENTRY_ATTENTION) ? 1 : 0));
                clicked = res.ok() && res.value;
            }
            if (clicked) activated(e.handle);
        }
        scroll_rows_drawn(rows);  // Kiln's rows count among the pause menu's entries (menu_scroll.cpp)
    }
    // the scrolling pause menu's height probes: before the menu's first entry and after its last (menu_scroll.cpp)
    scroll_entry_next();
}

void on_sys_entry_after(const kiln::gate::functions::ui::systemMenuEntry::AfterEvent& ev) {
    if (t_in_kiln_sys_entry) return;
    scroll_entry_drawn(ev.result());
}

void on_craft_before(kiln::gate::functions::ui::craftingMenu::BeforeEvent& ev) {
    const uint32_t station = static_cast<uint32_t>(ev.packed >> 32);
    t_in_builder = true;
    t_builder_station = station;
}

void on_craft_after(const kiln::gate::functions::ui::craftingMenu::AfterEvent& ev) {
    t_in_builder = false;
    if (ev.cancelled()) return;
    const uint32_t station = static_cast<uint32_t>(ev.packed >> 32);
    g_craft.frame = g_frame_no + 1;  // the frame being built (g_frame_no counts finished frames)
    g_craft.kind = ((ev.packed >> 8) & 0xFF) == 1 ? KILN_UI_CRAFTING_JOURNAL : KILN_UI_CRAFTING_MENU;
    g_craft.station = station;
    g_craft.recipe = read_craft_recipe(station);
}

void after_frame(uintptr_t sys10) {
    t_in_builder = false;  // safety net: never leave CraftingMenu's TLS flag wedged across frames on an unwind
    // Issue #44: end of the game's UI frame decides whether chat really has edit focus.
    chat_input_frame_end(sys10);
    chat_click_after_frame(sys10);  // issue #44 phase 3: this frame's clickable lines, after the chat field's rectangle
    if (!overlay_drawing_on()) input_poll_window();
    own_world_poll();  // kiln.ui.input: a press owned in a world that ended is nobody's now (input_own.cpp)
    ++g_frame_no;
    g_frames.store(g_frame_no, std::memory_order_relaxed);
    page_after_frame(sys10, g_frame_no);
    popups_after_frame(sys10, g_frame_no);  // the game's popup panels this frame drew (popups.cpp)
    footer_after_frame(sys10);  // the canvas for the mark next to Kiln's line in the main menu's footer (menu_footer.cpp)
    scale_after_frame(sys10, g_frame_no);  // the game's canvas: kiln.ui.theme's one UI scale (ui_scale.cpp)
    scroll_after_frame(g_frame_no);  // the scrolling pause menu's crash guard (menu_scroll.cpp)
    backpack_scroll_after_frame();   // native backpack scrolling's crash guard (backpack_scroll.cpp)
    chat_rich_after_frame();  // rich chat lines: pins, their crash guard (chat_rich.cpp)
    g_ui_thread = GetCurrentThreadId();
    Raw raw{};
    const bool ok = read_state(sys10, &raw);
    KilnUiScreen s{};
    s.size = sizeof s;
    s.available = ok ? 1 : 0;
    s.ui_state = raw.ui_state;
    s.hud_screen = raw.ui_state == KILN_UI_STATE_PLAY ? raw.hud : 0;
    s.interaction = raw.interaction;
    s.language = raw.language;
    s.ui_thread = g_ui_thread;
    s.frame = g_frame_no;
    // a factory's station, a chest: the game may write play.target a frame after the screen opens; a change of it is a
    // change of the screen (subscribers read it again through screen_target)
    const uint32_t target = target_screen(s.hud_screen) ? raw.target : 0;
    const bool target_changed = g_target.exchange(target, std::memory_order_relaxed) != target;
    // the builder runs every frame while a crafting menu shows; a frame or two without it (a tab transition) is not a close
    if (g_craft.frame && g_craft.frame + 3 > g_frame_no) {
        s.crafting = g_craft.kind;
        s.station = g_craft.station;  // the builder's station argument is the station's workshop id [rt]
        s.recipe = g_craft.recipe;
        s.workshop = g_craft.station;
        if (g_workshop_station.load(std::memory_order_relaxed) == g_craft.station) s.workshop = g_workshop.load(std::memory_order_relaxed);
    }
    const KilnUiScreen before = g_screen;
    const bool changed = !g_have_prev || !same_screen(before, s) || target_changed;
    g_prev = before;
    g_screen = s;
    g_have_prev = true;
    g_screen_snap.write(s);
    g_ui_state_now.store(s.ui_state, std::memory_order_relaxed);
    input_set_ui_state(s.ui_state);
    // the game's UI runs: Kiln's XInput hook goes in if no swapchain said so first (xinput_order.h)
    if (changed) input_xinput_game_ready("its first UI screen");
    if (changed && s.ui_state == KILN_UI_STATE_PLAY) start_drawn("the first world frame");  // a start straight into a world
    if (changed) {
        logf(KILN_LOG_DEBUG, "ui: game screen %s hud %u interaction %u crafting %u station %u workshop %08x recipe %08x language %u (frame %llu, thread %lu)",
             state_name(s.ui_state), s.hud_screen, s.interaction, s.crafting, s.station, s.workshop, s.recipe, s.language,
             static_cast<unsigned long long>(s.frame), static_cast<unsigned long>(s.ui_thread));
        if (before.ui_state != s.ui_state || before.hud_screen != s.hud_screen)
            logf(KILN_LOG_INFO, "ui: game screen %s/%u -> %s/%u", state_name(before.ui_state), before.hud_screen, state_name(s.ui_state),
                 s.hud_screen);
    }
    // activations of Kiln's menu entries (drawn during this frame): fast-bail when empty (zero lock, zero alloc)
    if (g_pending.size_fast() != 0) {
        std::vector<KilnHandle> pending;
        std::vector<Entry> entries;
        {
            std::lock_guard lk(g_mu);
            g_pending.swap_into(pending);
            if (!pending.empty()) entries = g_entries.vec();
        }
        for (KilnHandle h : pending) {
            for (const Entry& e : entries) {
                if (e.handle != h || !e.fn || owner_gone(e.owner)) continue;  // a copied entry may have retired since the snapshot
                logf(KILN_LOG_INFO, "ui: menu entry '%s' activated", e.text ? e.text->c_str() : "");
                if (!call_entry(e.fn, h, e.user)) set_error("a menu entry callback faulted");
            }
        }
    }
    // Thread-local cached subscriber snapshots: steady frames take ZERO mutex locks and ZERO heap allocations.
    // A nested re-entrant after_frame() falls back to stack copies so outer iterators can never be invalidated.
    thread_local int t_dispatch_depth = 0;
    thread_local std::vector<ScreenSub> t_ssubs;
    thread_local uint64_t t_ssubs_gen = 0;
    thread_local std::vector<TickSub> t_tsubs;
    thread_local uint64_t t_tsubs_gen = 0;
    thread_local std::vector<FrameTickSub> t_fsubs;
    thread_local uint64_t t_fsubs_gen = 0;
    struct DispatchDepth {
        int& d;
        explicit DispatchDepth(int& x) noexcept : d(x) { ++d; }
        ~DispatchDepth() { --d; }
    } depth_guard(t_dispatch_depth);
    const bool nested = t_dispatch_depth > 1;

    if (changed && g_screen_subs.size_fast() != 0) {
        std::vector<ScreenSub> local_ssubs;
        uint64_t snap_gen = 0;
        const std::vector<ScreenSub>* list = nullptr;
        if (nested) {
            std::lock_guard lk(g_mu);
            local_ssubs = g_screen_subs.vec();
            snap_gen = g_screen_subs.gen();
            list = &local_ssubs;
        } else {
            sync_cached_subs(g_screen_subs, t_ssubs, t_ssubs_gen);
            snap_gen = t_ssubs_gen;
            list = &t_ssubs;
        }
        for (const ScreenSub& x : *list) {
            if (owner_gone(x.owner)) continue;
            if (g_screen_subs.gen() != snap_gen && !handle_live(g_screen_subs, x.handle)) continue;
            if (!call_screen(x.fn, &s, &before, x.user)) {
                set_error("a screen callback faulted; removed");
                std::lock_guard lk(g_mu);
                g_screen_subs.erase_if([&](const ScreenSub& y) { return y.handle == x.handle; });
            }
        }
    }
    if (g_tick_subs.size_fast() != 0) {
        std::vector<TickSub> local_tsubs;
        uint64_t snap_gen = 0;
        const std::vector<TickSub>* list = nullptr;
        if (nested) {
            std::lock_guard lk(g_mu);
            local_tsubs = g_tick_subs.vec();
            snap_gen = g_tick_subs.gen();
            list = &local_tsubs;
        } else {
            sync_cached_subs(g_tick_subs, t_tsubs, t_tsubs_gen);
            snap_gen = t_tsubs_gen;
            list = &t_tsubs;
        }
        for (const TickSub& x : *list) {
            if (owner_gone(x.owner)) continue;
            if (g_tick_subs.gen() != snap_gen && !handle_live(g_tick_subs, x.handle)) continue;
            if (!call_tick(x.fn, &s, x.user)) {
                set_error("a UI tick callback faulted; removed");
                std::lock_guard lk(g_mu);
                g_tick_subs.erase_if([&](const TickSub& y) { return y.handle == x.handle; });
            }
        }
    }
    if (g_ftick_subs.size_fast() != 0) {
        std::vector<FrameTickSub> local_fsubs;
        uint64_t snap_gen = 0;
        const std::vector<FrameTickSub>* list = nullptr;
        if (nested) {
            std::lock_guard lk(g_mu);
            local_fsubs = g_ftick_subs.vec();
            snap_gen = g_ftick_subs.gen();
            list = &local_fsubs;
        } else {
            sync_cached_subs(g_ftick_subs, t_fsubs, t_fsubs_gen);
            snap_gen = t_fsubs_gen;
            list = &t_fsubs;
        }
        for (const FrameTickSub& x : *list) {
            if (owner_gone(x.owner)) continue;
            if (g_ftick_subs.gen() != snap_gen && !handle_live(g_ftick_subs, x.handle)) continue;
            if (!call_ftick(x.fn, s.frame, x.user)) {
                set_error("a UI frame tick callback faulted; removed");
                std::lock_guard lk(g_mu);
                g_ftick_subs.erase_if([&](const FrameTickSub& y) { return y.handle == x.handle; });
            }
        }
    }
}

// ui.gameUiFrame runs via kiln.gate.functions (priority 0): before invokes popups_frame_begin(), after runs
// after_frame(ev.uiSystem) and native_images::ui_frame().

// ---- kiln.craftmenu: the workshop of the crafting menu being built ----
void KILN_CALL on_craftmenu(const KilnCraftMenuInfo* info, void*) {
    if (!info) return;
    if (!t_in_builder) return;  // another menu's lookup (the journal's recipe overview)
    g_workshop.store(info->workshop, std::memory_order_relaxed);
    g_workshop_station.store(t_builder_station, std::memory_order_relaxed);
}

// Kiln's own "Mods" entry in both menus: opens the Kiln menu (works without the managed host). In the main menu with
// feature ui.menu_page and a host, the entry hook opens the game page instead and this is not called. In the overlay the
// menu is watched for a frame of it on the screen (overlay_menu_ask). With the drawing off (a switch, the crash guard,
// Streamline, OptiScaler, or off since), or after Kiln's menu fell back because no frame of the overlay showed, the entry
// toggles its caption in the game's own menu instead: the game's own Mods rows, never a menu that cannot be seen.
void KILN_CALL on_builtin(KilnHandle, void*) {
    if (overlay_menu_ask()) g_menu_open = true;
    else g_menu_open = !g_menu_open.load();
    logf(KILN_LOG_DEBUG, "ui: Kiln menu opened from the game's menu");
}
KilnResult game_menu_add_impl(KilnOwner owner, uint32_t menu, int32_t order, KilnStr text, KilnUiMenuFn fn, void* user, KilnHandle* out);
void add_builtin_entries() {
    const std::string mods = text::get("native.menu.mods");  // English until Kiln.Ui hands the player's language over
    const KilnStr t{mods.data(), mods.size()};
    if (L.main_menu) game_menu_add_impl(g_owner, KILN_UI_MENU_MAIN, 1000, t, &on_builtin, nullptr, &g_builtin[0]);
    if (L.system_menu) game_menu_add_impl(g_owner, KILN_UI_MENU_PAUSE, 1000, t, &on_builtin, nullptr, &g_builtin[1]);
}

// The Mods entry's caption while Kiln's menu is not drawn by the overlay: its drawing off from the start
// (g_overlay_reason), turned off during this session (overlay_off_reason: ui.cpp overlay_turned_off), or the menu fell
// back because no frame of the overlay showed (overlay_menu_ask). Made with the drawing on too, so that the caption is
// there the moment the menu falls back (from a pool thread, while the menus draw).
void set_mods_status() {
    static const std::string not_shown = "Kiln's overlay did not appear";
    const std::string& reason = overlay_failed() ? overlay_off_reason() : overlay_drawing_on() ? not_shown : g_overlay_reason;
    const std::string s = text::fill(text::get("native.menu.mods_off"), {{"reason", reason}});
    g_native_mods_status.store(intern(KilnStr{s.data(), s.size()}), std::memory_order_release);
}

bool sym(const char* n, uintptr_t* out) {
    return g_api->symbol(KilnStr{n, std::strlen(n)}, out) == KILN_OK && *out;
}
bool cst(const char* n, int64_t* out) { return g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; }
bool feat(const char* n) { return g_api->feature(KilnStr{n, std::strlen(n)}); }

}  // namespace

bool game_install() {
    set_mods_status();
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = game_gf_api();
    L.screens = feat("ui.screens") && cst("ui/sys.data", &L.sys_data) &&
                cst("ui/state.ui_state", &L.state_ui) && cst("ui/state.play", &L.state_play) &&
                cst("ui/play.hud_screen", &L.play_hud) && cst("ui/play.interaction", &L.play_interaction);
    if (!L.screens) {
        logf(KILN_LOG_WARN, "ui: game screens unavailable on this build (feature ui.screens off): no menu entries, no screen events");
        return false;
    }
    // the entity of a factory screen (0.2.0-dev.29.15): optional; without it Kiln.Ui reports a factory screen with no station
    if (!cst("ui/play.target", &L.play_target) || L.play_target <= 0 || L.play_target > 0x100000) {
        L.play_target = 0;
        logf(KILN_LOG_INFO, "ui: a factory screen's station is not read on this build (constant ui/play.target did not resolve): "
                            "Kiln.Ui reports factory screens without their station");
    }
    L.language = feat("ui.language") && cst("ui/data.loca_pool", &L.data_loca) && cst("content/loca.language", &L.loca_language);
    L.main_menu = feat("ui.main_menu") && gf::ui::mainMenuEntry::is_resolved(gf_api) &&
                  sym("ui/MainMenuSettingsA", &L.main_ret_a) && sym("ui/MainMenuSettingsB", &L.main_ret_b);
    L.system_menu = feat("ui.system_menu") && gf::ui::systemMenuEntry::is_resolved(gf_api) &&
                    sym("ui/SystemMenuSettings", &L.sys_ret);
    // the game's image: a renderer call from outside it may be a wrapper of the Settings call (menu_site.h)
    if (const auto* base = reinterpret_cast<const uint8_t*>(GetModuleHandleW(nullptr))) {
        const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
        if (dos->e_magic == IMAGE_DOS_SIGNATURE && dos->e_lfanew > 0 && dos->e_lfanew < 4096) {
            const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
            if (nt->Signature == IMAGE_NT_SIGNATURE) {
                L.image_lo = reinterpret_cast<uintptr_t>(base);
                L.image_hi = L.image_lo + nt->OptionalHeader.SizeOfImage;
            }
        }
    }
    L.crafting = feat("ui.crafting") && gf::ui::craftingMenu::is_resolved(gf_api) && sym("ui/UiApp", &L.ui_app) &&
                 cst("ui/ui.data", &L.ui_data) && cst("ui/data.craft_recipe", &L.craft_recipe) &&
                 cst("ui/data.station_recipe", &L.station_recipe);
    // Subscribe after before before so an in-flight frame cannot see before without after; rollback resets before first.
    auto frame_after = gf::ui::gameUiFrame::after(
        gf_api, g_owner,
        [](const auto& ev) {
            after_frame(reinterpret_cast<uintptr_t>(ev.uiSystem));
            kui::native_images::ui_frame();  // the UI ids of Kiln's native images going back (nothing when it has none)
            kui::overlay_store::ui_frame();  // the character overlay's binds (nothing without one)
        },
        /*priority=*/0);
    gf::Subscription frame_before;
    if (frame_after) {
        frame_before = gf::ui::gameUiFrame::before(
            gf_api, g_owner, [](const auto&) { popups_frame_begin(); }, /*priority=*/0);
    }
    if (!frame_after || !frame_before) {
        const KilnResult err = !frame_after ? frame_after.status() : frame_before.status();
        frame_before.reset();
        frame_after.reset();
        logf(KILN_LOG_ERROR, "ui: hooking the game's UI frame failed (%d): no game-UI integration",
             static_cast<int>(err));
        L.screens = L.main_menu = L.system_menu = L.crafting = false;
        return false;
    }
    gf::Subscription main_before, sys_before, sys_after, craft_before, craft_after;
    if (L.main_menu) {
        main_before = gf::ui::mainMenuEntry::before<&on_main_entry_before>(gf_api, g_owner, 0, 0, "ui/MainMenuEntry");
        L.main_menu = static_cast<bool>(main_before);
    }
    if (L.system_menu) {
        sys_after = gf::ui::systemMenuEntry::after<&on_sys_entry_after>(gf_api, g_owner, 0, 0, "ui/SystemMenuEntry");
        if (sys_after)
            sys_before = gf::ui::systemMenuEntry::before<&on_sys_entry_before>(gf_api, g_owner, 0, 0, "ui/SystemMenuEntry");
        if (!sys_after || !sys_before) {
            sys_before.reset();
            sys_after.reset();
            L.system_menu = false;
        }
    }
    if (L.crafting) {
        craft_after = gf::ui::craftingMenu::after<&on_craft_after>(gf_api, g_owner, 0, 0, "ui/CraftingMenu");
        if (craft_after)
            craft_before = gf::ui::craftingMenu::before<&on_craft_before>(gf_api, g_owner, 0, 0, "ui/CraftingMenu");
        if (!craft_after || !craft_before) {
            craft_before.reset();
            craft_after.reset();
            L.crafting = false;
        }
    }
    gf::Subscription prev_before, prev_after, prev_main, prev_sys_b, prev_sys_a, prev_craft_b, prev_craft_a;
    {
        auto& subs = game_frame_subs();
        std::lock_guard lk(subs.mu);
        prev_before = std::move(subs.before);
        prev_after = std::move(subs.after);
        prev_main = std::move(subs.main_before);
        prev_sys_b = std::move(subs.sys_before);
        prev_sys_a = std::move(subs.sys_after);
        prev_craft_b = std::move(subs.craft_before);
        prev_craft_a = std::move(subs.craft_after);
        subs.after = std::move(frame_after);
        subs.before = std::move(frame_before);
        subs.main_before = std::move(main_before);
        subs.sys_after = std::move(sys_after);
        subs.sys_before = std::move(sys_before);
        subs.craft_after = std::move(craft_after);
        subs.craft_before = std::move(craft_before);
    }
    prev_before.reset();
    prev_after.reset();
    prev_main.reset();
    prev_sys_b.reset();
    prev_sys_a.reset();
    prev_craft_b.reset();
    prev_craft_a.reset();
    const bool page = page_install(L.main_menu);
    const bool popups = popups_install();  // the game's popup panels, for Ui.Inventory's marks (issue 117)
    if (L.system_menu) scroll_install(true);
    else scroll_install(false);
    const bool backpack = backpack_scroll_install();  // kiln#206: native Backpack scrolling & >128 slot growth
    add_builtin_entries();
    chat_input_probe_install();  // native chat edit focus, plus history and completion when enabled
    chat_offline_install();      // the game's own chat in an offline world (chat.ui.offline; on unless switched off)
    chat_rich_install();  // Kiln's rich lines in the game's chat (chat_rich.cpp): its own log line
    chat_log_install();    // the chat log's store, memory only (chat_log.cpp): its own log line
    chat_click_install();  // clickable Kiln lines and the chat log's names (chat_click.cpp): after the two above
    const bool footer = footer_install();  // Kiln's line in the main menu's footer (menu_footer.cpp): its own log line
    // the Gate (localRender's gameUi, gate_kind.cpp): Kiln's own lines in the game's menus, once each, under kiln.ui
    if (L.main_menu || L.system_menu || L.crafting) gate_game_ui("kiln.ui game menus (Kiln's entries in the main, pause and crafting menus)");
    if (page) gate_game_ui("kiln.ui main-menu page");
    if (popups) gate_game_ui("kiln.ui popup panels");
    if (footer) gate_game_ui("kiln.ui main-menu footer line");
    if (backpack) gate_game_ui("kiln.ui native backpack scrolling");
    logf(KILN_LOG_INFO, "ui: game UI hooked: screens on, main menu %s, pause menu %s, crafting %s, language %s, main-menu page %s, popups %s",
         L.main_menu ? "on" : "off", L.system_menu ? "on" : "off", L.crafting ? "on" : "off", L.language ? "on" : "off",
         page ? "on" : "off", popups ? "on" : "off");
    return true;
}

void game_unload() {
    kiln::gate::functions::Subscription before, after, main_before, sys_before, sys_after, craft_before, craft_after;
    {
        auto& subs = game_frame_subs();
        std::lock_guard lk(subs.mu);
        before = std::move(subs.before);
        after = std::move(subs.after);
        main_before = std::move(subs.main_before);
        sys_before = std::move(subs.sys_before);
        sys_after = std::move(subs.sys_after);
        craft_before = std::move(subs.craft_before);
        craft_after = std::move(subs.craft_after);
    }
    before.reset();
    after.reset();
    main_before.reset();
    sys_before.reset();
    sys_after.reset();
    craft_before.reset();
    craft_after.reset();
}

void game_ready() {
    // the chest-style transfer screens' keen::HudScreenType numbers, by name from kiln.types (it answers from on_ready on)
    const KilnTypesApi* types = kiln::game_enum::types(g_api);
    g_hud_targets = hud_screens::target_screens(
        [types](std::string_view type, std::string_view name) { return kiln::game_enum::value(types, type, name); });
    g_hud_targets_read.store(true, std::memory_order_release);
    backpack_scroll_ready();
    if (const int lost = hud_screens::missing(g_hud_targets))
        logf(KILN_LOG_WARN, "ui: %d chest-style HUD screen(s) not in this build's keen::HudScreenType (%s; kiln.types %s): Kiln.Ui "
                            "reports them without their target entity", lost, hud_screens::first_missing(g_hud_targets),
             types ? "loaded" : "unavailable");
    // kiln.craftmenu (kiln.content) tells which workshop the crafting menu builds
    if (const auto* cm = static_cast<const KilnCraftMenuApi*>(g_api->service(KilnStr{KILN_CRAFTMENU_SERVICE, sizeof(KILN_CRAFTMENU_SERVICE) - 1}, 1))) {
        KilnHandle h = 0;
        if (cm->subscribe(g_owner, &on_craftmenu, nullptr, &h) == KILN_OK) logf(KILN_LOG_INFO, "ui: crafting menu workshops from kiln.craftmenu");
    }
}

bool game_screens_on() { return L.screens; }
uint64_t game_frames() { return g_frames.load(std::memory_order_relaxed); }
bool game_menu_on(uint32_t menu) { return menu == KILN_UI_MENU_MAIN ? L.main_menu : menu == KILN_UI_MENU_PAUSE ? L.system_menu : false; }

bool game_in_menu() {
    if (!L.screens) return false;
    return g_api->world(KILN_WORLD_SERVER) == 0 && g_api->world(KILN_WORLD_CLIENT) == 0;
}

uint32_t game_screen_target() { return L.screens ? g_target.load(std::memory_order_relaxed) : 0; }

KilnResult game_screen(KilnUiScreen* out) {
    if (!out || out->size < sizeof(KilnUiScreen)) return KILN_ERR_INVALID_ARGUMENT;
    if (!L.screens) return KILN_ERR_UNAVAILABLE;
    *out = g_screen_snap.read();
    out->size = sizeof(KilnUiScreen);
    return KILN_OK;
}

KilnResult game_subscribe_screen(KilnOwner owner, KilnUiScreenFn fn, void* user, KilnHandle* out) {
    if (!fn) return KILN_ERR_INVALID_ARGUMENT;
    if (!L.screens) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lk(g_mu);
    if (owner_gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retire.cpp)
    const KilnHandle h = next_handle();
    g_screen_subs.push_back({h, owner, fn, user});
    if (out) *out = h;
    return KILN_OK;
}

KilnResult game_subscribe_tick(KilnOwner owner, KilnUiTickFn fn, void* user, KilnHandle* out) {
    if (!fn) return KILN_ERR_INVALID_ARGUMENT;
    if (!L.screens) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lk(g_mu);
    if (owner_gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retire.cpp)
    const KilnHandle h = next_handle();
    g_tick_subs.push_back({h, owner, fn, user});
    if (out) *out = h;
    return KILN_OK;
}

KilnResult game_subscribe_frame_tick(KilnOwner owner, KilnUiFrameTickFn fn, void* user, KilnHandle* out) {
    if (!fn) return KILN_ERR_INVALID_ARGUMENT;
    if (!L.screens) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lk(g_mu);
    if (owner_gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retire.cpp)
    const KilnHandle h = next_handle();
    g_ftick_subs.push_back({h, owner, fn, user});
    if (out) *out = h;
    return KILN_OK;
}

namespace {
KilnResult game_menu_add_impl(KilnOwner owner, uint32_t menu, int32_t order, KilnStr text, KilnUiMenuFn fn, void* user, KilnHandle* out) {
    if (menu != KILN_UI_MENU_MAIN && menu != KILN_UI_MENU_PAUSE) return KILN_ERR_INVALID_ARGUMENT;
    if (!game_menu_on(menu)) return KILN_ERR_UNAVAILABLE;
    const std::string* t = intern(text);
    std::lock_guard lk(g_mu);
    if (owner_gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retire.cpp)
    if (g_entries.size() >= 64) return KILN_ERR_UNAVAILABLE;
    const KilnHandle h = next_handle();
    g_entries.push_back(Entry{h, owner, menu, order, ++g_seq, fn, user, t, fnv64(t->data(), t->size()), 0});
    g_entries_version.fetch_add(1);
    if (out) *out = h;
    logf(KILN_LOG_INFO, "ui: %s menu entry '%s' added (order %d)", menu == KILN_UI_MENU_MAIN ? "main" : "pause", t->c_str(), order);
    return KILN_OK;
}
}  // namespace

KilnResult game_menu_add(KilnOwner owner, uint32_t menu, int32_t order, KilnStr text, KilnUiMenuFn fn, void* user, KilnHandle* out) {
    return game_menu_add_impl(owner, menu, order, text, fn, user, out);
}

KilnResult game_menu_set(KilnHandle entry, KilnStr text, uint32_t flags) {
    if (entry == 0) {  // Kiln's own "Mods" entries (both menus)
        KilnResult r = KILN_ERR_NOT_FOUND;
        for (KilnHandle b : g_builtin)
            if (b && game_menu_set(b, text, flags) == KILN_OK) r = KILN_OK;
        return r;
    }
    const std::string* t = text.ptr ? intern(text) : nullptr;
    std::lock_guard lk(g_mu);
    for (Entry& e : g_entries)
        if (e.handle == entry) {
            if (t) {
                e.text = t;
                e.fnv = fnv64(t->data(), t->size());
            }
            e.flags = flags & (KILN_UI_ENTRY_HIDDEN | KILN_UI_ENTRY_ATTENTION);
            g_entries_version.fetch_add(1);
            return KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}

void game_menu_shown(uint32_t mode) {
    const uint32_t m = mode <= menu_rows::show_auto ? mode : menu_rows::show_few;
    if (g_shown.exchange(m) != m)
        logf(KILN_LOG_INFO, "ui: mods' entries in the game's menus: %s (%u at most per menu in mode few)",
             m == menu_rows::show_always ? "always"
             : m == menu_rows::show_never ? "never, only on Kiln's Mods page"
             : m == menu_rows::show_auto  ? (scroll_on() ? "auto: every one in the pause menu, which scrolls; few in the main menu"
                                                         : "auto: few (the pause menu does not scroll here)")
                                          : "few",
             menu_rows::kFew);
}

uint32_t game_menu_entries(KilnUiMenuEntry* out, uint32_t capacity) {
    std::vector<Entry> mods;
    {
        std::lock_guard lk(g_mu);
        for (const Entry& e : g_entries)
            if (!is_builtin(e)) mods.push_back(e);
    }
    std::stable_sort(mods.begin(), mods.end(), [](const Entry& a, const Entry& b) {
        return a.menu != b.menu ? a.menu < b.menu : drawing_order(a, b);
    });
    if (!out || capacity == 0 || out[0].size != sizeof(KilnUiMenuEntry)) return static_cast<uint32_t>(mods.size());
    const uint32_t mode = g_shown.load(std::memory_order_relaxed);
    size_t shown[3] = {0, 0, 0};  // visible mods' entries per menu
    for (const Entry& e : mods)
        if (e.menu < 3 && visible(e)) ++shown[e.menu];
    for (uint32_t i = 0; i < capacity && i < mods.size(); ++i) {
        const Entry& e = mods[i];
        KilnUiMenuEntry& o = out[i];
        o = KilnUiMenuEntry{};
        o.size = sizeof(KilnUiMenuEntry);
        o.menu = e.menu;
        o.entry = e.handle;
        o.text = e.text ? e.text->data() : "";
        o.text_len = e.text ? static_cast<uint32_t>(e.text->size()) : 0;
        o.flags = e.flags;
        o.order = e.order;
        o.drawn = visible(e) && e.menu < 3 && menu_rows::draws_mods(mode, shown[e.menu], scrolls(e.menu)) ? 1u : 0u;
    }
    return static_cast<uint32_t>(mods.size());
}

KilnResult game_menu_activate(KilnHandle entry) {
    const uint8_t state = g_ui_state_now.load(std::memory_order_relaxed);
    {
        std::lock_guard lk(g_mu);
        const auto it = std::find_if(g_entries.begin(), g_entries.end(), [&](const Entry& e) { return e.handle == entry; });
        if (!entry || it == g_entries.end() || is_builtin(*it)) return KILN_ERR_NOT_FOUND;
        // only what a click could do now: an entry its mod shows, of the menu the player can open in this state
        if (!menu_rows::can_activate(it->menu, it->flags, state)) return KILN_ERR_UNAVAILABLE;
    }
    activated(entry);  // delivered after the next UI frame, as a click in the menu is
    return KILN_OK;
}

uint32_t game_menu_mode() { return g_shown.load(std::memory_order_relaxed); }

size_t game_pause_mods_rows() {
    size_t n = 0;
    std::lock_guard lk(g_mu);
    for (const Entry& e : g_entries)
        if (e.menu == KILN_UI_MENU_PAUSE && !is_builtin(e) && visible(e)) ++n;
    return n;
}

bool game_unsubscribe(KilnHandle h) {
    std::lock_guard lk(g_mu);
    const size_t removed = g_entries.erase_if([&](const Entry& e) { return e.handle == h; }) +
                           g_screen_subs.erase_if([&](const ScreenSub& e) { return e.handle == h; }) +
                           g_tick_subs.erase_if([&](const TickSub& e) { return e.handle == h; }) +
                           g_ftick_subs.erase_if([&](const FrameTickSub& e) { return e.handle == h; });
    return removed > 0;
}

void game_owner_retired(KilnOwner owner) {
    if (!owner) return;
    std::lock_guard lk(g_mu);
    const auto mine = [&](const auto& e) { return e.owner == owner; };
    if (g_entries.erase_if(mine)) g_entries_version.fetch_add(1);
    g_screen_subs.erase_if(mine);
    g_tick_subs.erase_if(mine);
    g_ftick_subs.erase_if(mine);
}

void game_texts_changed() {
    const std::string mods = text::get("native.menu.mods");
    const std::string* t = intern(KilnStr{mods.data(), mods.size()});
    {
        std::lock_guard lk(g_mu);
        for (Entry& e : g_entries)
            if (is_builtin(e) && e.text != t) {
                e.text = t;
                e.fnv = fnv64(t->data(), t->size());
                g_entries_version.fetch_add(1);
            }
    }
    set_mods_status();
}

void game_overlay_turned_off() { set_mods_status(); }

void game_menu_fell_back() {
    set_mods_status();
    // the main menu's page was the one asked for: back to the game's main menu, where the entry shows its caption
    if (page_active()) {
        page_leave();
        g_menu_open.store(true);
    }
}

void game_status_line(char* out, size_t cap) {
    char page[192];
    page_status_line(page, sizeof page);
    std::snprintf(out, cap, "screens %s, main menu %s, pause menu %s, crafting %s; frames %llu, entries drawn %llu, activated %llu; %s",
                  L.screens ? "on" : "off", L.main_menu ? "on" : "off", L.system_menu ? "on" : "off", L.crafting ? "on" : "off",
                  static_cast<unsigned long long>(g_frames.load()), static_cast<unsigned long long>(g_draws.load()),
                  static_cast<unsigned long long>(g_clicks.load()), page);
}

}  // namespace kui
