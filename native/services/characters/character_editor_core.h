// SPDX-License-Identifier: MIT
// Pure host-testable core of kiln.character_editor v2 (no Windows or game memory):
//  - Owner-scoped mod tab & row store with deterministic ordering and automatic overflow paging past 6 inline slots
//  - Safe TabBarList builder (never overflows the game's 10-slot stack array)
//  - Native row widget renderer over injectable UiOps (Label, Swatches, Tiles, Slider, Toggle, Button)
//  - Creator & Barber lifecycle state machine with frame-liveness close detection & auto preview clear
//  - The one waiting request to open the barber screen (v2)
//  - Layered 3D draft preview compositor (CharacterEditor.SetPreview over Visuals.SetLocalPreview)
//  - Pending draft edit queue and RGBA8 image store with epoch re-supply tracking
#pragma once

#include <array>
#include <atomic>
#include <chrono>
#include <cstddef>
#include <cstdint>
#include <deque>
#include <mutex>
#include <string>
#include <string_view>
#include <vector>

#include "preset_tiles.h"
#include "services/kiln_character_editor.h"

namespace kiln::chareditor {

inline constexpr uint32_t kVanillaTabCount = 10u;
inline constexpr uint32_t kMaxInlineTabs = 16u;
inline constexpr uint32_t kMaxDirectModTabs = KILN_CHAR_EDITOR_MAX_MOD_TABS;  // 6 (slots 10..15)
inline constexpr uint32_t kTabBarEntryStride = 0x30u;                         // 48 B: +0 u8 idx, +4 UiTexture(16), +0x18 GameText(24)
inline constexpr uint32_t kMaxTabBarEntries = 16u;                            // 10 vanilla + up to 6 mod slots
inline constexpr uint64_t kBarberGoneFrames = 3u;
inline constexpr uint64_t kCreatorGoneFrames = 60u;
inline constexpr size_t kMaxEvents = 256u;
inline constexpr size_t kMaxTextLen = 256u;
inline constexpr uint32_t kMaxImageDim = 1024u;
inline constexpr uint64_t kMaxImageBytesPerOwner = 16ull << 20;

// Game's keen::CharacterSetup byte offsets (44 bytes; validated by sigdb + reflection tests)
inline constexpr uint32_t kSetupGenderOff = 0x00u;
inline constexpr uint32_t kSetupVoiceOff = 0x04u;
inline constexpr uint32_t kSetupPresetOff = 0x08u;
inline constexpr uint32_t kSetupHairOff = 0x0cu;
inline constexpr uint32_t kSetupBeardOff = 0x10u;
inline constexpr uint32_t kSetupHairColorOff = 0x14u;
inline constexpr uint32_t kSetupBeardColorOff = 0x18u;
inline constexpr uint32_t kSetupSkinColorOff = 0x1cu;
inline constexpr uint32_t kSetupEyeBrowColorOff = 0x20u;
inline constexpr uint32_t kSetupEyeColorOff = 0x24u;
inline constexpr uint32_t kSetupNewProportionsOff = 0x28u;

inline constexpr uint32_t kVanillaTabBody = 0u;
inline constexpr uint32_t kVanillaTabSkin = 1u;
inline constexpr uint32_t kVanillaTabHair = 2u;
inline constexpr uint32_t kVanillaTabHairColor = 3u;
inline constexpr uint32_t kVanillaTabBeard = 4u;
inline constexpr uint32_t kVanillaTabBeardColor = 5u;
inline constexpr uint32_t kVanillaTabEye = 6u;
inline constexpr uint32_t kVanillaTabEyeBrow = 7u;
inline constexpr uint32_t kVanillaTabVoice = 8u;
inline constexpr uint32_t kVanillaTabName = 9u;

// Convert Kiln Color (0xRRGGBBAA) to game keen::Color (0xAABBGGRR).
constexpr uint32_t rgba_to_abgr(uint32_t rgba) noexcept {
    const uint32_t r = (rgba >> 24) & 0xffu;
    const uint32_t g = (rgba >> 16) & 0xffu;
    const uint32_t b = (rgba >> 8) & 0xffu;
    const uint32_t a = rgba & 0xffu;
    return (a << 24) | (b << 16) | (g << 8) | r;
}

// FNV-1a 64-bit hash matching the game's GameText string hash.
inline uint64_t fnv1a64(std::string_view s) noexcept {
    uint64_t h = 0xcbf29ce484222325ull;
    for (unsigned char c : s) {
        h ^= static_cast<uint64_t>(c);
        h *= 0x100000001b3ull;
    }
    return h;
}

struct GameTextView {
    const char* ptr = nullptr;
    uint64_t len = 0;
    uint64_t hash = 0;
};
static_assert(sizeof(GameTextView) == 24);  // kiln-game-value: kept: keen GameText {ptr, len, hash} is 24 bytes (kTabLabelOff's GameText, sigdb ui/BuildCustomizationTabs); 33.18 integration

struct TabBarEntryRaw {
    uint8_t tab_index = 0;
    uint8_t pad[3] = {};
    uint8_t icon[16] = {};
    GameTextView label{};
};
static_assert(sizeof(TabBarEntryRaw) == kTabBarEntryStride);

struct ItemDef {
    uint32_t color_rgba = 0;
    uint64_t image_key = 0;
    std::string label;
};

struct RowDef {
    uint32_t kind = 0;
    uint64_t row_id = 0;
    std::string label;
    uint32_t color_rgba = 0;
    uint32_t columns = 0;
    float tile_aspect = 1.0f;
    int32_t selected_index = -1;
    float min_value = 0.0f;
    float max_value = 1.0f;
    float step = 0.0f;
    float value = 0.0f;
    uint32_t checked = 0;
    uint32_t flags = 0;
    std::vector<ItemDef> items;
};

struct TabDef {
    KilnOwner owner = 0;
    uint64_t tab_id = 0;
    uint32_t modes = KILN_CHAR_EDITOR_SHOW_BOTH;
    int32_t order = 0;
    uint32_t icon = KILN_CHAR_EDITOR_ICON_BODY;
    uint32_t camera = KILN_CHAR_EDITOR_CAM_DEFAULT;
    uint64_t icon_image_key = 0;
    std::string title;
    std::vector<RowDef> rows;
};

struct SlotAssignment {
    bool is_overflow_pager = false;
    uint32_t slot_index = 0;  // 10..15
    uint32_t icon = 0;
    uint32_t camera = KILN_CHAR_EDITOR_CAM_DEFAULT;
    KilnOwner owner = 0;
    uint64_t tab_id = 0;
    uint64_t icon_image_key = 0;
    std::string title;
};

struct ImageAsset {
    KilnOwner owner = 0;
    uint64_t key = 0;
    uint64_t pool_key = 0;
    uint32_t width = 0;
    uint32_t height = 0;
    std::vector<uint8_t> rgba8;
    bool needs_supply = true;
};

// Pure rendering interface for custom tabs (production: game UI primitives; tests: recording fake).
struct UiOps {
    virtual ~UiOps() = default;
    // Every begin_* returns an opaque handle >= 1 on success (0 on failure), paired with end_frame(handle).
    virtual uintptr_t begin_vstack(float spacing) = 0;
    virtual uintptr_t begin_grid(uint32_t cols, float spacing_x, float spacing_y) = 0;
    virtual uintptr_t begin_child(uint64_t id, float fixed_height, float pad_l, float pad_t, float pad_r, float pad_b) = 0;
    virtual void end_frame(uintptr_t handle) = 0;
    virtual bool fill_rect(uintptr_t handle, uint32_t abgr, float intensity) = 0;
    virtual bool draw_image(uintptr_t handle, uint32_t ui_image_id, uint32_t abgr, float intensity) = 0;
    virtual bool draw_text(std::string_view text, uint32_t abgr, bool small_text, bool centered) = 0;
    virtual bool click_test(uintptr_t handle) = 0;
    // Resolves (owner, image_key) for the current frame widget; returns ui_image_id or 0 if pending/missing.
    virtual uint32_t resolve_image(KilnOwner owner, uint64_t image_key, uintptr_t handle) = 0;
};

// Preview layout constants (from sigdb visuals-preview-colors.json / character-body-render.json)
struct PreviewRecordLayout {
    uint32_t stride = 0x58u;
    uint32_t base = 0x50u;
    int32_t color0_disp = -8;
    int32_t color1_disp = -4;
    int32_t flag_disp = 4;
    int32_t guid_disp = -0x50;
    uint32_t slot_count = 24u;
    uint32_t body_last = 14u;
    uint32_t hair_slot = 1u;
    uint32_t beard_slot = 3u;
};

struct EffectivePreview {
    uint32_t flags = 0;
    std::array<uint8_t, KILN_CHAR_EDITOR_SETUP_BYTES> setup{};
    uint32_t skin_abgr = 0;
    uint32_t eyebrow_abgr = 0;
    uint32_t eye_abgr = 0;
    uint32_t hair_item = 0;
    uint32_t hair_color_id = 0;
    uint32_t beard_item = 0;
    uint32_t beard_color_id = 0;
};

// The tab the page moves to when its current tab is a Kiln tab that is gone (Name in the creator, Body in the barber).
constexpr uint32_t fallback_tab_index(uint32_t mode) noexcept {
    return mode == KILN_CHAR_EDITOR_MODE_CREATOR ? kVanillaTabName : kVanillaTabBody;
}

// True when the page's current tab names a Kiln tab at or past the tabs this frame has. The game indexes its tab list
// with the current tab without a bounds check, so such an index must be moved back before the page reads it. Never
// true for the game's own tabs (0..9).
constexpr bool tab_index_stale(uint64_t current_tab, uint64_t tab_count) noexcept {
    return current_tab >= kVanillaTabCount && current_tab >= tab_count;
}

// Slider math helper (exported for direct unit testing)
float snap_slider(float raw, float min_v, float max_v, float step) noexcept;
float step_slider(float cur, int delta, float min_v, float max_v, float step) noexcept;
std::string format_slider_value(float v, float step);

// What the game shows in the running UI frame, for a waiting open() request (HudScreenType values by name; -1: not known).
struct OpenView {
    bool readable = false;  // the current UiApp's screens and the names are known
    bool in_play = false;   // a world is played
    int64_t hud = 0;        // the HUD screen shown
    int64_t in_game = -1;   // InGame: the plain HUD
    int64_t no_ui = -1;     // NoUi: the player hid the HUD
};

// Core state machine (thread-safe via internal mutex).
class Core {
public:
    using Clock = std::chrono::steady_clock;
    using Now = Clock::time_point (*)();
    explicit Core(Now now = Clock::now);

    // ---- API methods (any thread) ----
    KilnResult set_tab(KilnOwner owner, const KilnCharEditorTab* tab);
    KilnResult remove_tab(KilnOwner owner, uint64_t tab_id);
    // Both drop the owner's images; their native image pool keys are appended to released_pool_keys (the bridge
    // releases them from the pool).
    KilnResult clear_owner(KilnOwner owner, std::vector<uint64_t>* released_pool_keys = nullptr);
    void mark_owner_revoked(KilnOwner owner, std::vector<uint64_t>* released_pool_keys = nullptr);

    KilnResult set_preview(KilnOwner owner, uint32_t layer, const KilnCharEditorPreview* preview);
    KilnResult set_draft(const uint8_t* setup44);
    // set_draft for one pick of a preset tile: KILN_ERR_NOT_FOUND once the player picked again.
    KilnResult draft_preset(const uint8_t* setup44, uint64_t pick);
    PresetTiles& presets() noexcept { return presets_; }

    // Re-supplying a key gives it a fresh pool key; the old one comes back in out_replaced_pool_key (0 if none).
    KilnResult supply_image(KilnOwner owner, uint64_t key, uint32_t width, uint32_t height, const uint8_t* rgba8,
                            uint32_t stride, uint64_t* out_pool_key = nullptr, uint64_t* out_replaced_pool_key = nullptr);
    KilnResult release_image(KilnOwner owner, uint64_t key, uint64_t* out_pool_key = nullptr);
    // True when take_pending_image_uploads(current_epoch) would return something (cheap per-frame check).
    bool has_pending_image_uploads(uint32_t current_epoch);
    std::vector<ImageAsset> take_pending_image_uploads(uint32_t current_epoch);
    uint64_t lookup_image_pool_key(KilnOwner owner, uint64_t key);
    void note_image_epoch_moved(uint32_t new_epoch);

    KilnResult poll_events(KilnCharEditorEvent* out, uint32_t cap, uint32_t* count);
    void fill_status(uint32_t avail_flags, std::string_view reason, KilnCharEditorStatus* out);
    void fill_state(uint32_t avail_flags, KilnCharEditorState* out);

    // ---- Opening the barber screen (one request at a time) ----
    KilnResult request_open(KilnOwner owner, uint64_t* out_id, uint32_t session);
    KilnResult cancel_open(KilnOwner owner, uint64_t id);
    // A request waits (one relaxed read: the only cost per frame when nobody asks).
    bool open_waiting() const noexcept { return open_waiting_.load(std::memory_order_relaxed); }
    // UI thread, after reading *UiApp. A nonzero id commits exactly one call before releasing the lock.
    uint64_t open_step(const OpenView& view, uint32_t session);
    void check_open_world(uint32_t session);
    void open_rejected(uint64_t id);  // the game's command list was full
    void disable_open();  // close admission even to requests racing a hook fault or shutdown

    // ---- Fast-path queries (UI / render threads) ----
    bool has_tabs_for_mode(uint32_t mode);
    uint32_t current_mode();
    uint16_t active_creator_slot();
    bool has_active_preview();
    EffectivePreview effective_preview();

    // ---- Lifecycle callbacks (game threads) ----
    void on_creator_begin(uint16_t slot, const uint8_t guid[16], const uint8_t setup[44], std::string_view name);
    void on_creator_finish(uint16_t slot, const uint8_t guid[16], bool has_guid, const uint8_t setup[44], bool has_setup,
                           std::string_view name);
    void on_creator_cancel(uint16_t slot, const uint8_t guid[16], bool has_guid);
    void on_barber_page(const uint8_t draft_b[44], uint64_t ui_frame);
    // The barber page ran without drawing its customization page: an open barber stays open (no-op otherwise).
    void keep_barber_alive(uint64_t ui_frame);
    void on_barber_apply(const uint8_t draft_b[44]);
    void on_customization_page(uint32_t mode, const uint8_t draft_b[44], std::string_view name, uint32_t current_tab,
                               uint64_t ui_frame);
    void on_ui_frame_tick(uint64_t ui_frame);

    // ---- Draft editing (UI thread inside CustomizationPage) ----
    bool consume_pending_draft(uint8_t out_setup44[44]);
    bool take_sync_vanilla_selections_flag();
    // The player picked a preset tile (0: one of the game's), or the barber's Reset ran: a draft still waiting is for
    // what was there before. The event follows from push_pick when the page has the new draft.
    uint64_t begin_pick(uint64_t key);
    void push_pick(uint32_t kind, uint64_t key, uint64_t pick);

    // ---- Native UI tab & rendering helpers (UI thread) ----
    // Computes active mod tab slots for `mode` (0..6 slots -> indices 10..15).
    std::vector<SlotAssignment> compute_slots(uint32_t mode);
    // Builds combined TabBarEntryRaw vector (vanilla + mod tabs); returns false if no mod tabs apply.
    bool build_tab_bar(uint32_t mode, const TabBarEntryRaw* vanilla, size_t vanilla_count,
                       std::vector<TabBarEntryRaw>* out_entries, std::vector<std::string>* out_label_storage);
    // Looks up custom RGBA icon key for a tab_index (10..15); returns true if the slot has a custom image icon.
    bool slot_icon_image(uint32_t mode, uint32_t tab_index, KilnOwner* out_owner, uint64_t* out_image_key);
    // Returns requested camera view for tab_index (10..15), or CAM_DEFAULT.
    uint32_t slot_camera(uint32_t mode, uint32_t tab_index);
    // Renders custom tab `tab_index` (10..15) using `ops`. Returns true if handled (false if tab_index < 10 or empty).
    bool render_slot(uint32_t mode, uint32_t tab_index, UiOps& ops);
    // Clamps/wraps next-tab advance cleanly past the last active mod tab.
    uint64_t clamp_tab_index(uint32_t mode, uint64_t current_tab);

    // ---- 3D preview helpers (AppearancePrefix / PreviewUpdate) ----
    // Composes setup before AppearancePrefix. Returns true if setup_out was modified; sets preset_changed if presetId differs.
    bool compose_preview_before(const uint8_t* setup_in, uint8_t setup_out[44], bool* preset_changed,
                                uint32_t* out_preset_id, bool* out_hair_override, uint32_t* out_hair_item,
                                bool* out_hair_hide, bool* out_beard_override, uint32_t* out_beard_item,
                                bool* out_beard_hide);
    // Applies body colour overrides to AppearancePrefix's 24 appearance records after the original call.
    void apply_preview_after(uint8_t* records_base, const PreviewRecordLayout& layout);
    // Returns ColorPresetId override for hair/beard gradient in preview/Update (0 = keep original).
    uint32_t resolve_preview_gradient_color(uint8_t slot, uint8_t hair_slot, uint8_t beard_slot);

private:
    struct PreviewEntry {
        KilnOwner owner = 0;
        uint32_t layer = 0;
        uint64_t seq = 0;
        KilnCharEditorPreview data{};
    };

    void push_event_locked(const KilnCharEditorEvent& ev);
    KilnResult set_draft_locked(const uint8_t* setup44);
    void end_open_locked(uint32_t why);
    void push_barber_opened_locked();  // OPENED, with who asked for it, and that request's result
    struct OpenRequest {
        uint64_t id = 0;  // 0 = none
        KilnOwner owner = 0;
        uint32_t session = 0;
        bool asked = false;
        Clock::time_point started{};
        uint32_t frames = 0;  // UI frames since it was made, then since the game was asked
        uint32_t obstacle = KILN_CHAR_EDITOR_OPEN_NOT_IN_WORLD;  // what it waits for: its refusal when the wait ends
    };
    void clear_editor_previews_locked(bool also_creator_visuals);
    // Pointers into tabs_: valid only while mu_ is held (per-frame callers copy what they keep, never every tab).
    std::vector<const TabDef*> sorted_tabs_for_mode_locked(uint32_t mode) const;
    std::vector<SlotAssignment> compute_slots_locked(uint32_t mode) const;
    void render_tab_body(const TabDef& tab, uint32_t mode, UiOps& ops, std::vector<KilnCharEditorEvent>& out_events);

    void erase_owner_locked(KilnOwner owner, std::vector<uint64_t>* released_pool_keys);

    std::mutex mu_;
    std::vector<KilnOwner> revoked_;
    std::vector<TabDef> tabs_;
    std::vector<PreviewEntry> previews_;
    std::vector<ImageAsset> images_;
    uint64_t next_preview_seq_ = 1;
    uint64_t next_pool_key_ = 1;
    uint32_t image_epoch_ = 0;

    // Overflow pager selection (index into overflow slice visible[5..])
    uint32_t overflow_selected_ = 0;

    // Lifecycle state
    uint32_t mode_ = KILN_CHAR_EDITOR_MODE_NONE;
    uint16_t slot_ = 0xffffu;
    bool has_guid_ = false;
    std::array<uint8_t, 16> guid_{};
    std::array<uint8_t, KILN_CHAR_EDITOR_SETUP_BYTES> draft_{};
    std::string name_;
    uint32_t active_tab_ = 0;
    uint64_t active_mod_tab_id_ = 0;
    KilnOwner active_mod_tab_owner_ = 0;
    uint64_t frames_ = 0;
    uint64_t last_frame_seen_ = 0;
    bool barber_applied_ = false;

    const Now now_;
    OpenRequest open_{};
    bool open_disabled_ = false;
    std::atomic<bool> open_waiting_{false};
    uint64_t next_open_id_ = 1;
    KilnOwner opener_ = 0;  // who opened the barber screen that shows (0: the game's own way)
    uint64_t opener_id_ = 0;

    // Pending draft edit
    PresetTiles presets_;  // its own lock, taken inside mu_
    bool has_pending_draft_ = false;
    std::array<uint8_t, KILN_CHAR_EDITOR_SETUP_BYTES> pending_draft_{};
    bool need_sync_vanilla_selections_ = false;

    std::deque<KilnCharEditorEvent> events_;
};

}  // namespace kiln::chareditor
