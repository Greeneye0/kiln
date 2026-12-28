// SPDX-License-Identifier: MIT
// kiln-emf: the parts of EmfApi v22-v26 (and the table sizes up to v48) that need no game and no Windows, so host tests (tests/run.sh) run them with
// fakes: the table layout per version, mod windows (v24/v26 definitions as EMF copies them), the component policy and
// the change queue (v23), E-prompt offers (v25) and picture paths (v26). The glue onto Kiln's services is in
// api_level.cpp, api_components.cpp and api_windows.cpp.
//
// Ported from EMF 0.5.1 (MIT, EMF contributors; licenses/EMF-LICENSE.txt): src/core/api_sizes.h,
// src/core/overlay/window_model.cpp, src/core/components_api.cpp, src/core/component_service.h and src/core/offers.cpp.
// The rules and the refusal texts follow EMF's, so a mod sees the same answers on Kiln.
#pragma once
#include <cstddef>
#include <cstdint>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <set>
#include <string>
#include <string_view>
#include <tuple>
#include <utility>
#include <vector>

#include "emf/emf_api.h"

namespace kemf::v26 {

// ---------------------------------------------------------------------------------------------- the table -------
template <size_t Offset, size_t Size>
constexpr uint32_t field_end() {
    return static_cast<uint32_t>(Offset + Size);
}
#define KEMF_FIELD_END(T, f) ::kemf::v26::field_end<offsetof(T, f), sizeof(((T*)nullptr)->f)>()

constexpr uint32_t kApiV21Size = KEMF_FIELD_END(EmfApi, world_setting_info);
constexpr uint32_t kApiV22Size = KEMF_FIELD_END(EmfApi, player_level_set);
constexpr uint32_t kApiV23Size = KEMF_FIELD_END(EmfApi, change_component);
constexpr uint32_t kApiV24Size = KEMF_FIELD_END(EmfApi, window_close);
constexpr uint32_t kApiV25Size = KEMF_FIELD_END(EmfApi, offer_remove);
constexpr uint32_t kApiV26Size = KEMF_FIELD_END(EmfApi, offer_active);
constexpr uint32_t kApiV27Size = KEMF_FIELD_END(EmfApi, net_peer);
// v28-v40 (EMF 0.6.3 to 0.6.8): the table only grew; the sizes are EMF's own (src/core/api_sizes.h at 0.6.8).
constexpr uint32_t kApiV28Size = KEMF_FIELD_END(EmfApi, on_player);
constexpr uint32_t kApiV29Size = KEMF_FIELD_END(EmfApi, game_language);
constexpr uint32_t kApiV30Size = KEMF_FIELD_END(EmfApi, chat_broadcast_ex);
constexpr uint32_t kApiV31Size = KEMF_FIELD_END(EmfApi, hit_rule_remove);
constexpr uint32_t kApiV32Size = KEMF_FIELD_END(EmfApi, on_buff);
constexpr uint32_t kApiV33Size = KEMF_FIELD_END(EmfApi, marker_unsend);
constexpr uint32_t kApiV34Size = KEMF_FIELD_END(EmfApi, ground_at);
constexpr uint32_t kApiV35Size = KEMF_FIELD_END(EmfApi, canvas_draw);
constexpr uint32_t kApiV36Size = KEMF_FIELD_END(EmfApi, remove_building);
constexpr uint32_t kApiV37Size = KEMF_FIELD_END(EmfApi, path_cancel);
constexpr uint32_t kApiV38Size = KEMF_FIELD_END(EmfApi, door_lock);
constexpr uint32_t kApiV39Size = KEMF_FIELD_END(EmfApi, enemy_target);
constexpr uint32_t kApiV40Size = KEMF_FIELD_END(EmfApi, enemy_moving);
// v41 (EMF 0.6.10) and v42 (0.6.11) are the version only: the table did not grow (EMF's api_sizes.h at 0.6.11).
// v41: EmfMoveOrder.stuck_seconds and EMF_MOVE_PEACEFUL_ALL; v42: EmfPathResult.doors.
constexpr uint32_t kApiV41Size = kApiV40Size;
constexpr uint32_t kApiV42Size = kApiV40Size;
// v43 (EMF 0.6.13) to v46 (0.6.14), EMF's api_sizes.h at 0.6.14: v43 player_permissions; v44 break_blocks, block_at,
// find_wall; v45 the version only (EmfBlockInfo.world, EMF_BREAK_WORLD); v46 villager_move, villager_move_cancel,
// villager_moving (and EmfMoveOrder.hold_seconds where pad2 was, EMF_MOVE_HOLD).
constexpr uint32_t kApiV43Size = KEMF_FIELD_END(EmfApi, player_permissions);
constexpr uint32_t kApiV44Size = KEMF_FIELD_END(EmfApi, find_wall);
constexpr uint32_t kApiV45Size = kApiV44Size;
constexpr uint32_t kApiV46Size = KEMF_FIELD_END(EmfApi, villager_moving);
// v47 (EMF 0.6.19): find_wall_ex and spawn_facing; marker bar reuses pad2, no struct grows.
constexpr uint32_t kApiV47Size = KEMF_FIELD_END(EmfApi, spawn_facing);
// v48 (EMF 0.6.20, its api_sizes.h): the version only; EmfPathQuery.as_entity and EmfPathResult's used values (moves,
// jump_up, jump_down, width, height) are appended to their structs.
constexpr uint32_t kApiV48Size = kApiV47Size;
// v49 (EMF 0.6.22): no slots; EmfPathQuery.as_state is appended and EMF_MOVE_CLEAR is a new flag.
constexpr uint32_t kApiV49Size = kApiV48Size;
// The smallest `size` each v36-v40 request struct may carry (the end of its last field in the version that added it).
constexpr uint32_t kRemoveBuildingV36Size = KEMF_FIELD_END(EmfRemoveBuilding, why);
constexpr uint32_t kPathQueryV37Size = KEMF_FIELD_END(EmfPathQuery, max_nodes);
constexpr uint32_t kEnemyOrderV39Size = KEMF_FIELD_END(EmfEnemyOrder, why);
constexpr uint32_t kMoveOrderV40Size = KEMF_FIELD_END(EmfMoveOrder, why);
constexpr uint32_t kPathResultV37Size = KEMF_FIELD_END(EmfPathResult, length);  // before v42's doors
constexpr uint32_t kPathResultV42Size = KEMF_FIELD_END(EmfPathResult, doors);   // before v48's used values
// v48's ends: a v47 mod's 52-byte query has no as_entity, its 32-byte result no used values (read only when `size`
// covers them: 44 bytes, the end of height; sizeof is 48 with the padding after it)
constexpr uint32_t kPathQueryV48Size = KEMF_FIELD_END(EmfPathQuery, as_entity);
constexpr uint32_t kPathQueryV49Size = KEMF_FIELD_END(EmfPathQuery, as_state);
constexpr uint32_t kPathResultV48Size = KEMF_FIELD_END(EmfPathResult, height);
// v44's structs: the request (refused untouched below this), its result, and a block's facts before v45's `world`
constexpr uint32_t kBreakBlocksV44Size = KEMF_FIELD_END(EmfBreakBlocks, why);
constexpr uint32_t kBreakResultV44Size = KEMF_FIELD_END(EmfBreakResult, dropped);
constexpr uint32_t kBlockInfoV44Size = KEMF_FIELD_END(EmfBlockInfo, z);
constexpr uint32_t kBlockInfoV45Size = KEMF_FIELD_END(EmfBlockInfo, world);
constexpr uint32_t kComponentChangeV23Size = KEMF_FIELD_END(EmfComponentChange, user);
constexpr uint32_t kWindowDefV24Size = KEMF_FIELD_END(EmfWindowDef, user);
constexpr uint32_t kUiWidgetV24Size = KEMF_FIELD_END(EmfUiWidget, pad);
constexpr uint32_t kOfferV25Size = KEMF_FIELD_END(EmfOffer, reserved);
constexpr uint32_t kWidgetMinSize = KEMF_FIELD_END(EmfUiWidget, rgba);  // the fields a v24 window draws
constexpr uint32_t kWheelV10Size = KEMF_FIELD_END(EmfWheel, user);

// The x64 layouts EMF mods are built with (EMF's own asserts): a field that moves would break every built mod.
static_assert(kApiV21Size == 592, "EmfApi v21 size");
static_assert(kApiV22Size == 616 && kApiV23Size == 624 && kApiV24Size == 648 && kApiV25Size == 672,
              "EmfApi v22-v25 sizes");
static_assert(kApiV26Size == 688 && offsetof(EmfApi, net_channel) == kApiV26Size, "EmfApi v26 prefix");
static_assert(kApiV27Size == 728 && offsetof(EmfApi, on_player) == kApiV27Size, "EmfApi v27 prefix");
static_assert(kApiV28Size == 736 && kApiV29Size == 752 && kApiV30Size == 776 && kApiV31Size == 808 && kApiV32Size == 864,
              "EmfApi v28-v32 sizes");
static_assert(kApiV33Size == 920 && kApiV34Size == 952 && kApiV35Size == 992 && kApiV36Size == 1000 && kApiV37Size == 1016,
              "EmfApi v33-v37 sizes");
static_assert(kApiV38Size == 1040 && kApiV39Size == 1064 && kApiV40Size == 1088, "EmfApi v38-v40 sizes");
static_assert(kApiV41Size == 1088 && kApiV42Size == 1088, "EmfApi v41-v42: the version only");
static_assert(offsetof(EmfApi, player_permissions) == kApiV42Size && kApiV43Size == 1096, "EmfApi v43 appends player_permissions");
static_assert(offsetof(EmfApi, break_blocks) == kApiV43Size && offsetof(EmfApi, block_at) == 1104 &&
                  offsetof(EmfApi, find_wall) == 1112 && kApiV44Size == 1120,
              "EmfApi v44 appends break_blocks, block_at, find_wall");
static_assert(kApiV45Size == 1120 && offsetof(EmfApi, villager_move) == kApiV45Size &&
                  offsetof(EmfApi, villager_move_cancel) == 1128 && offsetof(EmfApi, villager_moving) == 1136 &&
                  kApiV46Size == 1144,
              "EmfApi v45 (the version only) and v46 (villager_move, villager_move_cancel, villager_moving)");
static_assert(offsetof(EmfApi, find_wall_ex) == kApiV46Size && offsetof(EmfApi, spawn_facing) == 1152 &&
                  kApiV47Size == 1160,
              "EmfApi v47 appends find_wall_ex and spawn_facing");
static_assert(kApiV48Size == 1160 && kApiV49Size == kApiV48Size && sizeof(EmfApi) == kApiV49Size && EMF_API_VERSION == 49,
              "EmfApi v48-v49: no new slots (path query/result fields and move flags only)");
static_assert(offsetof(EmfApi, chat_tell_ex) == 760 && offsetof(EmfApi, hit_rule_add) == 792 &&
                  offsetof(EmfApi, buff_apply) == 840 && offsetof(EmfApi, world_to_screen) == 896,
              "EmfApi v30-v33 slots");
static_assert(sizeof(EmfPlayerEvent) == 96 && offsetof(EmfPlayerEvent, account) == 8 && offsetof(EmfPlayerEvent, player) == 16 &&
                  offsetof(EmfPlayerEvent, host) == 24 && offsetof(EmfPlayerEvent, name) == 32,
              "EmfPlayerEvent layout (v28)");
static_assert(sizeof(EmfBuffType) == 40 && sizeof(EmfBuff) == 40 && sizeof(EmfBuffEvent) == 48 &&
                  offsetof(EmfBuffEvent, why) == 40,
              "EmfBuffType / EmfBuff / EmfBuffEvent layouts (v32)");
static_assert(sizeof(EmfMarker) == 80 && offsetof(EmfMarker, text) == 40 && offsetof(EmfMarker, flags) == 64 &&
                  offsetof(EmfMarker, game_icon) == 72 && offsetof(EmfMarker, bar) == 76 && sizeof(EmfMapMarkerType) == 64,
              "EmfMarker / EmfMapMarkerType layouts (v33)");
static_assert(sizeof(EmfMapClick) == 32 && offsetof(EmfMapClick, x) == 16, "EmfMapClick layout (v34)");
static_assert(sizeof(EmfPlayerView) == 48 && offsetof(EmfPlayerView, heading_deg) == 32 && sizeof(EmfGameMarker) == 40 &&
                  sizeof(EmfCanvas) == 24 && sizeof(EmfCanvasCmd) == 64 && offsetof(EmfCanvasCmd, s) == 56,
              "EmfPlayerView / EmfGameMarker / EmfCanvas / EmfCanvasCmd layouts (v35)");
static_assert(kRemoveBuildingV36Size == 144 && sizeof(EmfRemoveBuilding) == 144 && offsetof(EmfRemoveBuilding, refunded) == 20 &&
                  offsetof(EmfRemoveBuilding, why) == 24,
              "EmfRemoveBuilding layout (v36)");
static_assert(kPathQueryV37Size == 52 && offsetof(EmfPathQuery, moves) == 32 && offsetof(EmfPathQuery, width) == 36 &&
                  offsetof(EmfPathQuery, max_nodes) == 48 && offsetof(EmfPathQuery, as_entity) == 52 &&
                  kPathQueryV48Size == 56 && offsetof(EmfPathQuery, as_state) == 56 &&
                  kPathQueryV49Size == 60 && sizeof(EmfPathQuery) == 60,
              "EmfPathQuery layout (v37; v48 as_entity; v49 as_state)");
static_assert(sizeof(EmfPathPoint) == 16 && kPathResultV37Size == 20 && offsetof(EmfPathResult, count) == 12 &&
                  offsetof(EmfPathResult, doors) == 24 && kPathResultV42Size == 32 && offsetof(EmfPathResult, moves) == 32 &&
                  offsetof(EmfPathResult, jump_up) == 34 && offsetof(EmfPathResult, jump_down) == 35 &&
                  offsetof(EmfPathResult, width) == 36 && offsetof(EmfPathResult, height) == 40 &&
                  kPathResultV48Size == 44 && sizeof(EmfPathResult) == 48,
              "EmfPathPoint / EmfPathResult layouts (v37; v42 doors; v48 the used values)");
static_assert(kEnemyOrderV39Size == 120 && sizeof(EmfEnemyOrder) == 120 && offsetof(EmfEnemyOrder, why) == 24,
              "EmfEnemyOrder layout (v39)");
static_assert(kMoveOrderV40Size == 128 && sizeof(EmfMoveOrder) == 136 && offsetof(EmfMoveOrder, stuck_seconds) == 128 &&
                  offsetof(EmfMoveOrder, hold_seconds) == 132 && offsetof(EmfMoveOrder, points) == 16 &&
                  offsetof(EmfMoveOrder, why) == 32,
              "EmfMoveOrder layout (v40; v41 stuck_seconds; v46 hold_seconds where pad2 was)");
static_assert(kBreakBlocksV44Size == 160 && sizeof(EmfBreakBlocks) == 160 && offsetof(EmfBreakBlocks, damage) == 28 &&
                  offsetof(EmfBreakBlocks, materials) == 56 && offsetof(EmfBreakBlocks, why) == 64,
              "EmfBreakBlocks layout (v44)");
static_assert(kBreakResultV44Size == 20 && sizeof(EmfBreakResult) == 20, "EmfBreakResult layout (v44)");
static_assert(kBlockInfoV44Size == 40 && offsetof(EmfBlockInfo, damage) == 24 && offsetof(EmfBlockInfo, x) == 28 &&
                  kBlockInfoV45Size == 44 && sizeof(EmfBlockInfo) == 44 && offsetof(EmfBlockInfo, world) == 40,
              "EmfBlockInfo layout (v44; v45 world)");
static_assert(kComponentChangeV23Size == 48 && sizeof(EmfComponentChange) == 48, "EmfComponentChange layout (v23)");
static_assert(kWindowDefV24Size == 72 && sizeof(EmfWindowDef) == 72 && offsetof(EmfWindowDef, cb) == 56,
              "EmfWindowDef layout (v24)");
static_assert(kUiWidgetV24Size == 56 && sizeof(EmfUiWidget) == 64 && offsetof(EmfUiWidget, fps) == 56,
              "EmfUiWidget layout (v24 + v26)");
static_assert(sizeof(EmfUiEvent) == 40 && sizeof(EmfOffer) == 24 && offsetof(EmfOffer, range_m) == 20,
              "EmfUiEvent / EmfOffer layout");
static_assert(kWheelV10Size == 56 && sizeof(EmfWheel) == 56 && offsetof(EmfWheel, hold_key) == 28 &&
                  offsetof(EmfWheel, world_kind) == 32 && offsetof(EmfWheel, cb) == 40,
              "EmfWheel layout (v10)");

// The table size a mod built against API `version` checks (api->size >= this); 0 for an unknown version.
uint32_t api_size_for(uint32_t version);

// An on-screen note as rows that fit `max_width` (measured by `width`), at most `max_rows`. Rows break at spaces; a
// line break or a tab in the text counts as a space. What does not fit the last row is cut at a word and the row ends
// with "..." (the dots alone when no word fits beside them). A word wider than a row stays whole on its own row: it
// is never split, so never inside a UTF-8 character.
std::vector<std::string> note_rows(std::string_view text, float max_width, size_t max_rows,
                                   const std::function<float(std::string_view)>& width);
// Saturate manifest requirements so a huge future version cannot wrap into a supported version.
uint32_t api_requirement(uint64_t version);

// ---------------------------------------------------------------------------------------------- v22 ------------
// What attribute_add may do with an id (EMF's attribute_write_rule): XP, its requirement and the level are kept
// consistent by the game (read-only); pending XP is only given (positive amounts).
enum class AttrWrite { Clamped, GiveOnly, ReadOnly };
AttrWrite attribute_write_rule(uint32_t id);
bool is_progression_attribute(uint32_t id);  // EMF_ATTR_XP_PENDING / _XP / _XP_REQUIRED / _LEVEL
// player_level_set's XP: cut to below the level's requirement (EMF: min(xp, need - 1)).
uint32_t level_set_xp(uint32_t xp, uint32_t need);
// Why player_level_set refuses `level` ("" when it does not), from the level cap (0 = unknown).
std::string level_set_refusal(uint32_t level, uint32_t cap, bool curve_known);

// ---------------------------------------------------------------------------------------------- v24 / v26 -------
struct WindowWidget {
    uint32_t type = EMF_UI_TEXT;
    uint32_t flags = 0;
    std::string key, text, tooltip;
    uint32_t count = 0;
    uint32_t value = 0;  // bar: 0..1000
    uint32_t rgba = 0;
    uint32_t icon = 0;  // v26: a picture handle from image_load
    uint32_t fps = 0;
    float height = 0;  // EMF_UI_IMAGE: text lines (0 = 6)
    // kiln.emf.window (copy_window_look): what the game look shows besides
    std::string subtitle, trailing, badge, hint;
    bool input = false;  // a text box (type EMF_UI_TEXT with a key)
    uint32_t max = 0;    // its longest text in characters
};

struct WindowRequest {
    std::string id, title, mod;
    std::vector<WindowWidget> widgets;
    uint16_t close_vk = 0;
    uint32_t place = EMF_UI_PLACE_CENTRE;
    float width = 0;  // text heights
    uint8_t world_kind = EMF_WORLD_SERVER;
    EmfUiCallback cb = nullptr;
    void* user = nullptr;
    // kiln.emf.window (copy_window_look)
    uint32_t look = 0;                 // 0 plain, 1 the game look
    std::string counter;
    std::vector<WindowWidget> detail;  // the right pane
    std::vector<WindowWidget> actions; // buttons pinned to its bottom
    void (*input_cb)(EmfWorld*, const char* window, const char* key, const char* text, void* user) = nullptr;
};

// What kiln.emf.window's definition adds to a window (window_service.h; the Lua host's window_api.h has the same
// layouts, checked in api_windows.cpp). Strings NULL = none.
struct WindowLookRowIn {
    const char* subtitle;
    const char* trailing;
    const char* badge;
    const char* hint;
    uint32_t input, max;
};
struct WindowLookIn {
    uint32_t size, look;
    const char* counter;
    const WindowLookRowIn* rows;
    const EmfUiWidget* detail;
    const WindowLookRowIn* detail_rows;
    uint32_t detail_count, actions_count;
    const EmfUiWidget* actions;
    void (*input)(EmfWorld*, const char*, const char*, const char*, void*);
};
constexpr size_t kMaxWidgetBadgeLen = 48;
constexpr size_t kMaxWidgetHintLen = 64;
constexpr size_t kMaxWindowCounterLen = 64;
constexpr uint32_t kDefaultInputChars = 64, kMaxInputChars = 256;
constexpr uint32_t kMaxWindowActions = 16;
// Adds `more` to `io`, which copy_window_def filled from the same call's definition (`count` = its widget count).
// False and *why when refused. for_update: the input callback is not taken.
bool copy_window_look(const WindowLookIn* more, uint32_t count, bool for_update, WindowRequest* io, std::string* why);
// The widget of `w` that an event from the drawn window names: the first with `key` in the rows, then the detail, that
// then the actions, that takes it (input: a text box; else a widget that takes clicks and is not disabled). NULL when
// none. The three lists' keys are one list: the event names a key, not a pane.
const WindowWidget* window_event_widget(const WindowRequest& w, std::string_view key, bool input);
// `text` cut to `max` characters (UTF-8 sequences kept whole) and without control characters.
std::string input_text(std::string_view text, uint32_t max);

constexpr size_t kMaxWindowWidgets = 256;
constexpr size_t kMaxWindowIdLen = 48;
constexpr size_t kMaxWindowTitleLen = 64;
constexpr size_t kMaxWidgetKeyLen = 48;
constexpr size_t kMaxWidgetTextLen = 256;
constexpr size_t kMaxWidgetTooltipLen = 512;
constexpr float kDefaultWindowWidth = 28.0f;

// Copies a mod's definition as EMF does (every string owned; widgets read through the mod's widget_size, fields
// past it as 0). False and *why (EMF's words) when refused. for_update: no callback needed, cb/user not taken.
bool copy_window_def(const EmfWindowDef* def, bool for_update, WindowRequest* out, std::string* why);
bool widget_takes_clicks(uint32_t type);
bool valid_window_id(std::string_view id);
std::vector<std::string> describe_window(const WindowRequest& w);

// kiln.log lines about mod windows, for support reports (api_windows.cpp logs the open, real changes and clicks).
constexpr size_t kLogClickables = 16;  // clickable widgets named in one line
constexpr size_t kLogTexts = 6;        // text widgets named in one line
constexpr size_t kLogTextLen = 64;     // bytes of one widget's text
constexpr size_t kLogLineLen = 1600;   // bytes of the whole summary
// `s` on one line (control characters as spaces, trimmed), cut to `max` bytes (never inside a UTF-8 sequence) + "...".
std::string log_text(std::string_view s, size_t max);
// One bounded line: the title, the widget count, the world, the clickable widgets (key "text" (off/selected)) and the
// other texts. Equal for equal content, so a caller can log real changes only.
std::string window_log_summary(const WindowRequest& w);

// ---------------------------------------------------------------------------------------------- v10 wheel ------
// The radial wheel (wheel_open). The drawing and the pick / cancel rules are kiln.ui's (native/services/ui/wheel_math.h);
// this is EMF's definition as kiln-emf copies and checks it.
constexpr size_t kMaxWheelItems = 64;
constexpr size_t kMaxWheelLabelLen = 256;  // longer labels are cut, not refused (EMF documents only the count)
constexpr size_t kMaxWheelTitleLen = 64;

struct WheelRequest {
    std::string title;
    std::vector<std::string> items;
    std::vector<int32_t> parents;  // empty: one ring; else per item its parent's index, -1 in the first ring (kiln#407)
    uint32_t hold_vk = 0;
    uint8_t world_kind = EMF_WORLD_SERVER;
    EmfWheelCallback cb = nullptr;
    void* user = nullptr;
};

// A hold key: 0, or a keyboard key's generic virtual-key code (VK_SHIFT, not VK_LSHIFT; no mouse buttons).
bool valid_hold_key(uint32_t vk);
// Copies a mod's EmfWheel as EMF does (every string owned). False and *why (EMF's words) when refused.
bool copy_wheel_def(const EmfWheel* def, WheelRequest* out, std::string* why);
// The same with sub-entries (the Lua host's private wheel table, lua_host/wheel_api.h): 1..kMaxWheelTreeItems entries,
// parents[i] -1 or the index of an earlier entry, at most kMaxWheelRings rings. EMF itself has no such wheel.
constexpr size_t kMaxWheelTreeItems = 256;
constexpr int kMaxWheelRings = 3;
bool copy_wheel_tree(const EmfWheel* def, const int32_t* parents, WheelRequest* out, std::string* why);

// image_load: a portrait-cache key (1-64 of A-Z a-z 0-9 _ . -, no "..", no device names).
bool portrait_key_ok(const std::string& key);
constexpr uint32_t kMaxImages = 128;
constexpr uint32_t kMaxImageSide = 512;
constexpr uint32_t kMaxImageFrames = 64;
constexpr uint64_t kMaxImageBytes = 64ull << 20;  // RGBA pixels of every picture together
// kiln#498: a picture that does not fit lets go of those used longest ago (images_to_release). One drawn less than
// kImageIdleMs ago, or less than kImageIdleFrames overlay frames ago while a window is open, is on the screen and stays
// (kiln.ui's own rule for its pictures, image_registry.h). One let go keeps its handle and loads again when drawn.
constexpr uint64_t kImageIdleMs = 2000;
constexpr uint64_t kImageIdleFrames = 30;
constexpr uint64_t kImageRetryMs = 100;    // kiln.ui had no room: tried again (the places of freed pictures come back a few frames later)
constexpr uint64_t kImageGiveUpMs = 3000;  // still no room after this long: said once, and no more tries
// The width and height in a PNG's IHDR (false when it is not a PNG).
bool png_size(const uint8_t* data, size_t n, uint32_t* w, uint32_t* h);

// Letting go of pictures (#498). A loaded picture holds RGBA bytes of the 64 MB and one overlay picture per frame (kiln.ui
// keeps 960 for all mods). When a new one does not fit, the pictures used longest ago are let go; their handles stay and load
// again when they are drawn next.
struct ImageUse {
    uint32_t handle = 0;
    uint64_t used = 0;        // when it was last drawn or loaded (a count that only grows)
    uint64_t bytes = 0;       // RGBA bytes it holds
    uint32_t frames = 0;      // overlay pictures it holds
    bool shown = false;       // drawn right now (an open window draws it every frame): kept, else it would flicker back
    bool lent = false;        // a map marker or canvas holds its first frame (image_native): never let go
    bool busy = false;        // being drawn by the portrait worker or loaded
    bool reloadable = true;   // its file or portrait key can be loaded again
};
// The handles to let go, used longest ago first (the same use: the lower handle first), so that at least `need_bytes` bytes
// and `need_frames` overlay pictures are freed. Empty when that is not needed, or when all that may go would not be enough.
std::vector<uint32_t> images_to_release(const std::vector<ImageUse>& images, uint64_t need_bytes, uint32_t need_frames);

// ---------------------------------------------------------------------------------------------- v23 ------------
// Component hashes (keen reflection qualified hashes: FNV-1a-32 of "keen::ecs::<Name>"; EMF's generated headers).
constexpr uint32_t kScaleComponent = 0x2A0C9602u;
constexpr uint32_t kInteractionPause = 0xA64742EDu;
constexpr uint32_t kIsTame = 0x1399E0BAu;
constexpr uint32_t kLifeTime = 0xF22C253Cu;
constexpr uint32_t kDoNotSave = 0x41E678EAu;
constexpr uint32_t kForceSave = 0x5AEC6CBFu;
constexpr uint32_t kConditionalDespawn = 0xF2433191u;
constexpr uint32_t kDespawnLink = 0x7A10128Fu;
constexpr uint32_t kInteractionOfferRuntime = 0x78EE0F23u;
constexpr uint32_t kClientInteractionOffer = 0x8598AD86u;
constexpr uint32_t kCheckPlayerInRange = 0x50311280u;
constexpr uint32_t kInteractionAcceptedEventSize = 24;  // guestEntityId +8, hostEntityId +12

struct ComponentRule {
    const char* name;
    uint32_t hash;
    uint16_t size;
    bool savable, add, remove, checked;
};
const ComponentRule* component_rule(uint32_t hash);
std::string component_name(uint32_t hash);  // the rule's name, else "0x%08x"
// EMF's policy: "" = allowed, else why not. added_by_this_mod: the mod added it in this session.
std::string check_change(bool add, uint32_t hash, uint32_t data_size, bool data_given, uint32_t flags,
                         bool added_by_this_mod);
std::string check_data(uint32_t hash, const void* data, uint32_t size);

constexpr size_t kMaxComponentChanges = 256;
constexpr int kComponentPushRetries = 120;
constexpr int kComponentVerifySteps = 3;

using ComponentDone = std::function<void(EmfWorld* world, uint32_t status, const std::string& why)>;
struct ComponentRequest {
    EmfWorld* world = nullptr;
    uint32_t session = 0;
    uint32_t entity = 0;
    uint32_t hash = 0;
    bool add = true;
    std::vector<uint8_t> data;  // add: the bytes (empty: zeros of the rule's size)
    uint32_t flags = 0;
    std::string owner;      // the mod (what it added in this session, it may remove)
    bool internal = false;  // kiln-emf's own (E prompts): no policy, an add brings its bytes
    ComponentDone done;
    std::function<bool()> still_owned; // internal removals: revalidate before pushing into the game
};

// What the queue needs to know about the server world (the glue reads kiln.world; tests pass fakes).
struct ComponentEnv {
    std::function<bool(uint32_t entity)> exists;
    std::function<bool(uint32_t entity, uint32_t hash)> has;
    std::function<bool(uint32_t entity)> is_player;
};
// Pushes a kind-3 (add) or kind-4 (remove) record inside the program; false = the command buffer is full.
using ComponentPush = std::function<bool(uint32_t entity, uint32_t hash, bool add, const std::vector<uint8_t>& data)>;

struct ComponentAnswer {
    ComponentDone done;
    EmfWorld* world;
    uint32_t status;
    std::string why;
};

// The v23 change queue: request (any thread) -> check after the next server step -> push inside the step after
// (the program) -> verify after it. Answers are returned, to be called outside the lock on the server world's thread.
class ComponentQueue {
public:
    bool request(ComponentRequest r, std::string* why);
    void after_step(EmfWorld* world, uint32_t session, const ComponentEnv& env, std::vector<ComponentAnswer>* out);
    void run(EmfWorld* world, uint32_t session, const ComponentEnv& env, const ComponentPush& push);
    void end_all(const std::string& why, std::vector<ComponentAnswer>* out);  // FAILED with a NULL world
    size_t pending() const;
    bool enabled = true;

private:
    struct Job {
        ComponentRequest req;
        int phase = 0;  // 0 check after the next step, 1 push in the program, 2 pushed (verify after the step)
        int tries = 0;
        int verify = 0;
        uint32_t status = EMF_COMPONENT_FAILED;
        std::string why;
    };
    mutable std::mutex mu_;
    std::vector<Job> jobs_;
    uint32_t ledger_session_ = 0;
    std::set<std::tuple<std::string, uint32_t, uint32_t>> added_;  // (owner, entity, hash) added this session
};

// ---------------------------------------------------------------------------------------------- v25 ------------
constexpr uint32_t kOfferDefaultSequence = EMF_SEQUENCE_TOUCH;
constexpr uint32_t kOfferDefaultVerb = EMF_VERB_USE;
constexpr uint8_t kOfferDefaultRange = 32;
// The game counts a player as near at 2 m less than CheckPlayerInRange says, measured between whole metres (up to 1.73 m
// too far): 4 m on top, and everybody within the range counts (docs/re/gameplay.md, "Who sets PlayerInRange").
constexpr int kOfferRangeMargin = 4;
constexpr int kOfferUpkeepSteps = 30;  // how often offers are checked for a gone entity

struct OfferSpec {
    uint32_t verb = 0;
    std::string text;
    uint32_t sequence = 0;
    uint8_t range_m = 0;
    uint8_t flags = 0;
};
// EMF's checks of an EmfOffer ("" = fine, else why) and its copy.
std::string offer_spec_from(const EmfOffer* o, OfferSpec* out);
uint32_t custom_verb_id(std::string_view text);  // FNV-1a-32 of "emf.verb:" + text
uint32_t offer_verb(const OfferSpec& s);
std::vector<uint8_t> offer_runtime_bytes(const OfferSpec& s);  // InteractionOfferRuntime, 56
std::vector<uint8_t> offer_client_bytes();                     // ClientInteractionOffer, 12 zeros
int offer_range(const OfferSpec& s);                           // the mod's range in metres; two specs are the same offer by this
std::vector<uint8_t> offer_range_bytes(const OfferSpec& s);    // CheckPlayerInRange, 1: the range and the margin, at most 255

using OfferCallback = std::function<void(EmfWorld* world, uint32_t player, uint32_t entity)>;

struct OfferDeps {
    std::function<bool(uint32_t entity, uint32_t hash)> has;
    // InteractionOfferRuntime's (defaultSequence, defaultVerbId) on the entity, or nothing.
    std::function<std::optional<std::pair<uint32_t, uint32_t>>(uint32_t entity)> read_offer;
    std::function<bool(ComponentRequest& r, std::string* why)> change;
    std::function<void(const std::string&)> log;
};

// The offers of the running server session (EMF's OfferService, single session, std::mutex).
class OfferService {
public:
    explicit OfferService(OfferDeps deps) : deps_(std::move(deps)) {}
    bool offer(EmfWorld* w, uint32_t session, uint32_t entity, const OfferSpec& spec, const std::string& owner,
               OfferCallback cb, std::string* why);
    bool remove(EmfWorld* w, uint32_t session, uint32_t entity, const std::string& owner, std::string* why);
    bool active(uint32_t session, uint32_t entity, const std::string& owner) const;
    void on_accept(EmfWorld* w, uint32_t session, const void* event, uint32_t size);
    void after_step(EmfWorld* w, uint32_t session);
    std::vector<std::string> list() const;  // "entity owner verb accepts"

private:
    struct Entry {
        std::string owner;
        OfferSpec spec;
        OfferCallback cb;
        uint32_t accepts = 0;
    };
    struct State {
        int pending = 0;
        OfferSpec spec;
        bool runtime_added = false, client_added = false, range_added = false;
        bool removing = false, removes_sent = false;
    };
    ComponentRequest change_of(EmfWorld* w, uint32_t session, uint32_t entity, uint32_t hash, bool add,
                               std::vector<uint8_t> bytes, bool first);
    std::vector<ComponentRequest> removes_for(EmfWorld* w, uint32_t session, uint32_t entity, const State& state);
    bool still_ours(uint32_t entity, const OfferSpec& spec) const;
    void submit(std::vector<ComponentRequest>& reqs);
    void new_session_locked(uint32_t session);

    OfferDeps deps_;
    mutable std::mutex mu_;
    uint32_t session_ = 0;
    int steps_ = 0;
    std::map<uint32_t, Entry> entries_;
    std::map<uint32_t, State> state_;
    struct Dropped { std::string owner; OfferSpec spec; State state; };
    std::map<uint32_t, Dropped> dropped_;
};

}  // namespace kemf::v26
