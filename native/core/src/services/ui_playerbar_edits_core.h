// SPDX-License-Identifier: MIT
// kiln.ui.playerbars' bar edits without the game (abi/services/kiln_ui_playerbars.h "Bar edits"; ui_native_playerbars.cpp gives
// them the game): the edit list and its validation, the immutable snapshot the detours read, the colour maths (the game's
// six-colour style block with the player's colours), the order stacking, the status list's upward offset, the translation
// pushed on the drawing layer around a bar's call, the tracker of the scopes that matter (vitalBars, the status list and the
// food column) and the panel tint's arm. Plain C++, no game memory but through the Mem it is given (the guarded copies in
// production, a fake in native/core/tests/ui_playerbar_edits_test.cpp), no clock of its own. Every layout number comes in from
// sigdb (the HUD parts' ui/scope.*, ui/node.*, ui/owner.*, ui/ctx.*, ui/xform.*, ui/dl.*: parts::Layout).
// The method is EMF's HUD editor (MIT, EMF contributors; src/core/hud_editor/bars.cpp, colours.cpp and
// docs/engine_parts/re_ui_scopes.md "The vitals' bars and the status list"): a translation pushed on the layer's transform
// stack around the bar's own call, the same offset added to the rectangle the call returns, a copy of the colour block for
// the game's bar function, one argument replaced at the panel's layer call. It shares the transform stack's types and rules
// with the HUD parts (ui_gamehud_parts_core.h) and nothing else: the two features install and fail separately.
#pragma once

#include <algorithm>
#include <array>
#include <atomic>
#include <bit>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <vector>

#include "ui_gamehud_parts_core.h"
#include "ui_playerbars_core.h"

namespace kiln::ui::playerbars::edits {

namespace parts = kiln::uivalues::gamehud::parts;
using parts::Mem;

inline constexpr uint32_t kBars = KILN_UI_PLAYERBAR_EDIT_COUNT;  // health, mana, stamina
inline constexpr float kMoveMax = static_cast<float>(KILN_UI_PLAYERBAR_EDIT_MOVE_MAX);
inline constexpr float kHideShift = parts::kHideShift;  // a hidden bar is moved this far up and left
// kiln-game-value: kept: the gap the game leaves between two player bars (UI units; EMF's kBarGap, 6 on client 27234833)
inline constexpr float kBarGap = 6.0f;
// How far the bright end of the fill moves toward white from the fill when the fill is set and the end is not.
inline constexpr float kEndLighten = 0.40f;

// kiln-game-value: kept: the game's UI scope names (EMF re_ui_scopes.md "The vitals' bars and the status list"); the game
// passes their hash with every scope it opens
inline constexpr uint64_t kVitalBarsHash = parts::fnv1a64("vitalBars");
inline constexpr uint64_t kStatusListHash = parts::fnv1a64("buffDebuffParent");
inline constexpr uint64_t kFoodColumnHash = parts::fnv1a64("foodIconParent");

// ---- colours ----

// The game's keen::UiColor: the value is the bytes R, G, B, A (a little-endian u32 reads 0xAABBGGRR), the intensity a brightness
// factor (1.0 by default). The game's block for a bar is six of them, keen::FbUiAnimatedHealthBarColors.
struct UiColour {
    uint32_t abgr;
    float intensity;
};
// kiln-game-value: kept: keen::UiColor is a u32 and a float (the shields' ShieldColour has the same shape)
static_assert(sizeof(UiColour) == 8);
using StyleBlock = std::array<UiColour, 6>;
// kiln-game-value: kept: the size of keen::FbUiAnimatedHealthBarColors (six UiColor), the block the shields' private style copies
static_assert(sizeof(StyleBlock) == static_cast<size_t>(kHudStyleBytes));
enum StyleField : size_t { kFrame = 0, kRange = 1, kFill = 2, kFillEnd = 3, kDamage = 4, kHeal = 5 };

// The parts of a bar a colour can be set for (the order of the edit's fields).
enum class Part : uint32_t { Fill = 0, Empty, FillEnd, Damage, Heal };
inline constexpr size_t kPartCount = 5;
inline constexpr uint32_t kPartFlags[kPartCount] = {
    KILN_UI_PLAYERBAR_EDIT_FILL_SET, KILN_UI_PLAYERBAR_EDIT_EMPTY_SET, KILN_UI_PLAYERBAR_EDIT_FILL_END_SET,
    KILN_UI_PLAYERBAR_EDIT_DAMAGE_SET, KILN_UI_PLAYERBAR_EDIT_HEAL_SET};
inline constexpr size_t kPartField[kPartCount] = {kFill, kRange, kFillEnd, kDamage, kHeal};

inline uint32_t abgr_of_rgba(uint32_t rgba) { return playerbars::abgr_of_rgba(rgba); }

// The game's colour with a colour of the player's (0xRRGGBBAA): the player's red, green and blue, the player's alpha unless it
// is 0 (then the game's), and always the game's intensity.
inline UiColour with_colour(UiColour game, uint32_t rgba) {
    uint32_t a = rgba & 0xFFu;
    if (a == 0) a = game.abgr >> 24;
    return UiColour{abgr_of_rgba((rgba & 0xFFFFFF00u) | a), game.intensity};
}

// R, G and B each moved toward 255 by the fraction (0..1, rounded); alpha kept. 0xRRGGBBAA both ways.
inline uint32_t lighten(uint32_t rgba, float toward_white) {
    float f = toward_white;
    if (!(f > 0.0f)) return rgba;
    if (f > 1.0f) f = 1.0f;
    uint32_t out = rgba & 0xFFu;
    for (int shift : {24, 16, 8}) {
        const uint32_t c = rgba >> shift & 0xFFu;
        const uint32_t moved = c + static_cast<uint32_t>(std::lround(static_cast<float>(255u - c) * f));
        out |= (moved > 255u ? 255u : moved) << shift;
    }
    return out;
}

// What one bar's edit says about its colours.
struct BarColours {
    uint32_t flags = 0;  // KILN_UI_PLAYERBAR_EDIT_*_SET
    std::array<uint32_t, kPartCount> rgba{};
    bool any() const { return flags != 0; }
};

// A copy of the game's block with the player's colours: fill, empty (the game's range), end, damage and heal where set; the frame
// is never changed (the panel's tint is its own call). The end follows the fill (kEndLighten toward white, the game's alpha for the
// end) when the fill is set and the end is not.
inline StyleBlock recoloured(const StyleBlock& game, const BarColours& c) {
    StyleBlock out = game;
    for (size_t i = 0; i < kPartCount; ++i)
        if (c.flags & kPartFlags[i]) out[kPartField[i]] = with_colour(game[kPartField[i]], c.rgba[i]);
    if ((c.flags & KILN_UI_PLAYERBAR_EDIT_FILL_SET) && !(c.flags & KILN_UI_PLAYERBAR_EDIT_FILL_END_SET)) {
        // alpha 0 in the lightened colour: the game's alpha for the end
        out[kFillEnd] = with_colour(game[kFillEnd], lighten(c.rgba[static_cast<size_t>(Part::Fill)] & 0xFFFFFF00u, kEndLighten));
    }
    return out;
}

// ---- the edits ----

struct BarEdit {
    bool place_set = false;  // dx, dy and hidden are this set's word for the bar
    float dx = 0, dy = 0;    // UI units
    bool hidden = false;
    BarColours colours;
    bool set() const { return place_set || colours.any(); }
};

// What one owner said (a validated set_bar_edits call). Only what its flags set is in it.
struct OwnerSet {
    KilnOwner owner = 0;
    uint64_t seq = 0;  // the order the sets were made in: the most recent wins among mods
    std::array<BarEdit, kBars> bar{};
    bool order_set = false;
    std::array<uint8_t, kBars> order{0, 1, 2};
    bool panel_set = false;
    uint32_t panel = 0;  // 0xRRGGBBAA
    bool status_set = false, status_up = false;
    bool empty() const {
        return !order_set && !panel_set && !status_set && !bar[0].set() && !bar[1].set() && !bar[2].set();
    }
};

// What the detours read: the owners' sets merged per field (merge below).
struct Snapshot {
    bool active = false;  // false: the hooks change nothing
    std::array<BarEdit, kBars> bar{};
    std::array<uint8_t, kBars> order{0, 1, 2};
    bool reorder = false;     // the order is not 0, 1, 2
    bool any_hidden = false;  // a hidden bar leaves no hole: the others close up even with the game's order
    bool panel_set = false;
    uint32_t panel = 0;       // 0xRRGGBBAA
    bool status_up = false;
    uint64_t serial = 0;
    // The bars are stacked from last frame's rectangles (the order, or a hole a hidden bar leaves).
    bool stacks() const { return active && (reorder || any_hidden); }
};

inline bool valid_order(const std::array<uint8_t, kBars>& order) {
    bool seen[kBars] = {};
    for (uint8_t b : order) {
        if (b >= kBars || seen[b]) return false;
        seen[b] = true;
    }
    return true;
}

// One call as an owner's set, or why not: INVALID_ARGUMENT for a NULL list with a count, a count above 3, a bar that is not health,
// mana or stamina or is named twice, an unknown flag, a move or hide without PLACE_SET, a move that is not finite or is beyond +-
// KILN_UI_PLAYERBAR_EDIT_MOVE_MAX units, an unknown layout flag, an order that is not a permutation of 0, 1, 2 (with ORDER_SET) or
// is not 0, 0, 0 (without it), STATUS_UP without STATUS_SET. Nothing is kept on a refusal. A colour or the panel's colour whose
// flag is not set is not read. owner and seq are the caller's.
inline KilnResult validate(const KilnUiPlayerBarEdit* edits, uint32_t count, const KilnUiPlayerBarsLayout* layout, OwnerSet* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (count && !edits) return KILN_ERR_INVALID_ARGUMENT;
    if (count > kBars) return KILN_ERR_INVALID_ARGUMENT;
    OwnerSet s;
    bool named[kBars] = {};
    for (uint32_t i = 0; i < count; ++i) {
        const KilnUiPlayerBarEdit& e = edits[i];
        if (e.bar >= kBars || named[e.bar]) return KILN_ERR_INVALID_ARGUMENT;
        if (e.flags & ~KILN_UI_PLAYERBAR_EDIT_FLAGS_ALL) return KILN_ERR_INVALID_ARGUMENT;
        named[e.bar] = true;
        BarEdit& d = s.bar[e.bar];
        if (e.flags & KILN_UI_PLAYERBAR_EDIT_PLACE_SET) {
            if (!std::isfinite(e.dx) || !std::isfinite(e.dy) || std::fabs(e.dx) > kMoveMax || std::fabs(e.dy) > kMoveMax)
                return KILN_ERR_INVALID_ARGUMENT;
            d.place_set = true;
            d.dx = e.dx;
            d.dy = e.dy;
            d.hidden = (e.flags & KILN_UI_PLAYERBAR_EDIT_HIDDEN) != 0;
        } else if (e.dx != 0 || e.dy != 0 || (e.flags & KILN_UI_PLAYERBAR_EDIT_HIDDEN)) {  // NaN is not 0 either
            return KILN_ERR_INVALID_ARGUMENT;
        }
        const uint32_t given[kPartCount] = {e.fill, e.empty, e.fill_end, e.damage, e.heal};
        for (size_t p = 0; p < kPartCount; ++p) {
            if (!(e.flags & kPartFlags[p])) continue;
            d.colours.flags |= kPartFlags[p];
            d.colours.rgba[p] = given[p];
        }
    }
    if (layout) {
        if (layout->flags & ~KILN_UI_PLAYERBARS_LAYOUT_FLAGS_ALL) return KILN_ERR_INVALID_ARGUMENT;
        const std::array<uint8_t, kBars> order{layout->order[0], layout->order[1], layout->order[2]};
        if (layout->flags & KILN_UI_PLAYERBARS_LAYOUT_ORDER_SET) {
            if (!valid_order(order)) return KILN_ERR_INVALID_ARGUMENT;
            s.order_set = true;
            s.order = order;
        } else if (order != std::array<uint8_t, kBars>{0, 0, 0}) {
            return KILN_ERR_INVALID_ARGUMENT;
        }
        s.panel_set = (layout->flags & KILN_UI_PLAYERBARS_LAYOUT_PANEL_COLOR_SET) != 0;
        s.panel = s.panel_set ? layout->panel : 0;
        if ((layout->flags & KILN_UI_PLAYERBARS_LAYOUT_STATUS_UP) && !(layout->flags & KILN_UI_PLAYERBARS_LAYOUT_STATUS_SET))
            return KILN_ERR_INVALID_ARGUMENT;
        s.status_set = (layout->flags & KILN_UI_PLAYERBARS_LAYOUT_STATUS_SET) != 0;
        s.status_up = (layout->flags & KILN_UI_PLAYERBARS_LAYOUT_STATUS_UP) != 0;
    }
    *out = s;
    return KILN_OK;
}

// The merge, per field (each bar's placement, each bar's five colours, the order, the panel's colour, the status list's direction):
// owner 0 (Kiln itself: the player's saved layout, the HUD editor holding the arrangement lease) wins where it has the field set;
// else the most recently set mod owner that has it set; else the game's own (the field stays unset).
inline Snapshot merge(const std::vector<OwnerSet>& sets) {
    Snapshot out;
    auto pick = [&](auto has) -> const OwnerSet* {
        const OwnerSet* best = nullptr;
        for (const OwnerSet& c : sets) {
            if (!has(c)) continue;
            if (!best || (best->owner != 0 && (c.owner == 0 || c.seq > best->seq))) best = &c;
        }
        return best;
    };
    for (size_t b = 0; b < kBars; ++b) {
        if (const OwnerSet* w = pick([b](const OwnerSet& c) { return c.bar[b].place_set; })) {
            out.bar[b].place_set = true;
            out.bar[b].dx = w->bar[b].dx;
            out.bar[b].dy = w->bar[b].dy;
            out.bar[b].hidden = w->bar[b].hidden;
            out.any_hidden = out.any_hidden || w->bar[b].hidden;
        }
        for (size_t p = 0; p < kPartCount; ++p) {
            if (const OwnerSet* w = pick([b, p](const OwnerSet& c) { return (c.bar[b].colours.flags & kPartFlags[p]) != 0; })) {
                out.bar[b].colours.flags |= kPartFlags[p];
                out.bar[b].colours.rgba[p] = w->bar[b].colours.rgba[p];
            }
        }
    }
    if (const OwnerSet* w = pick([](const OwnerSet& c) { return c.order_set; })) {
        out.order = w->order;
        out.reorder = w->order != std::array<uint8_t, kBars>{0, 1, 2};
    }
    if (const OwnerSet* w = pick([](const OwnerSet& c) { return c.panel_set; })) {
        out.panel_set = true;
        out.panel = w->panel;
    }
    if (const OwnerSet* w = pick([](const OwnerSet& c) { return c.status_set; })) out.status_up = w->status_up;
    for (const OwnerSet& c : sets) out.active = out.active || !c.empty();
    return out;
}

// The owners' sets (the caller serialises). At most kMaxOwners owners have one; a call replaces its owner's set.
class OwnerSets {
public:
    static constexpr size_t kMaxOwners = 32;
    // An empty set (a clear, or nothing set in it) drops the owner's. REVOKED: the owner is not alive; BUFFER_TOO_SMALL: kMaxOwners
    // other owners have a set. Nothing changes on a refusal.
    KilnResult apply(KilnOwner owner, OwnerSet set, bool (*alive)(KilnOwner)) {
        if (alive && !alive(owner)) return KILN_ERR_REVOKED;
        auto it = find(owner);
        if (set.empty()) {
            if (it != sets_.end()) sets_.erase(it);
            return KILN_OK;
        }
        set.owner = owner;
        set.seq = ++seq_;
        if (it != sets_.end()) {
            *it = set;
        } else {
            if (owner != 0) {
                size_t mods = 0;
                for (const OwnerSet& c : sets_)
                    if (c.owner != 0) ++mods;
                if (mods >= kMaxOwners) return KILN_ERR_BUFFER_TOO_SMALL;
            }
            sets_.push_back(set);
        }
        return KILN_OK;
    }
    bool drop(KilnOwner owner) {
        auto it = find(owner);
        if (it == sets_.end()) return false;
        sets_.erase(it);
        return true;
    }
    void clear() { sets_.clear(); }
    size_t count() const { return sets_.size(); }
    const std::vector<OwnerSet>& sets() const { return sets_; }
    Snapshot merged() const { return merge(sets_); }

private:
    std::vector<OwnerSet>::iterator find(KilnOwner owner) {
        for (auto it = sets_.begin(); it != sets_.end(); ++it)
            if (it->owner == owner) return it;
        return sets_.end();
    }
    std::vector<OwnerSet> sets_;
    uint64_t seq_ = 0;
};

// ---- where the bars go ----

struct BarRect {
    float x = 0, y = 0, w = 0, h = 0;  // UI units, as the game laid the bar out (before Kiln's offsets)
    bool seen = false;
};

// The y offsets that stack the seen bars that are not hidden in `order`, from the top of the seen bars, each next one its height
// plus the gap below (the gap measured between the first two seen bars in the game's order, kBarGap with fewer); 0 for a bar
// not seen or hidden. A hidden or absent bar leaves no hole.
inline std::array<float, kBars> order_dy(const std::array<BarRect, kBars>& game, const std::array<uint8_t, kBars>& order,
                                         const std::array<bool, kBars>& hidden) {
    std::array<float, kBars> dy{};
    if (!valid_order(order)) return dy;
    int first = -1, second = -1;
    float top = 0;
    for (size_t b = 0; b < kBars; ++b) {
        if (!game[b].seen) continue;
        if (first < 0) {
            first = static_cast<int>(b);
            top = game[b].y;
        } else if (second < 0) {
            second = static_cast<int>(b);
        }
        top = (std::min)(top, game[b].y);
    }
    if (first < 0) return dy;
    float gap = kBarGap;
    if (second >= 0) {
        const BarRect &f = game[static_cast<size_t>(first)], &s = game[static_cast<size_t>(second)];
        const float g = s.y - (f.y + f.h);
        if (std::isfinite(g) && g >= 0) gap = g;
    }
    float y = top;
    for (uint8_t b : order) {
        if (!game[b].seen || hidden[b]) continue;
        dy[b] = y - game[b].y;
        y += game[b].h + gap;
    }
    for (float& v : dy)
        if (!std::isfinite(v)) v = 0;
    return dy;
}

// The y offset (layer units) for the status list at list_y with height list_h beside a food column column_h high: column_h -
// list_h (its bottom on the column's bottom), then at most what keeps its bottom on screen and at least what keeps its top on
// screen (the top wins); top is the transform stack's top (screen = scale * p + t), ui_h the screen's height in UI units. 0 when
// an input is not usable, and 0 when the list is not on the screen at all as the game has it (a hidden part, a list moved away):
// the clamp would bring it back.
inline float grow_up_dy(float list_y, float list_h, float column_h, const parts::Xform& top, float ui_h) {
    if (!(top.scale > 0) || !std::isfinite(top.scale) || !std::isfinite(top.ty) || !std::isfinite(list_y) || !(list_h >= 0) ||
        !std::isfinite(list_h) || !std::isfinite(column_h) || !(ui_h > 0) || !std::isfinite(ui_h))
        return 0;
    const float screen_top = top.scale * list_y + top.ty, screen_bottom = top.scale * (list_y + list_h) + top.ty;
    if (screen_bottom <= 0 || screen_top >= ui_h) return 0;
    const float desired = column_h - list_h;
    const float upper = (ui_h - top.ty) / top.scale - list_y - list_h;  // the bottom stays on screen
    const float lower = -top.ty / top.scale - list_y;                    // the top stays on screen
    const float dy = (std::max)((std::min)(desired, upper), lower);
    return std::isfinite(dy) ? dy : 0;
}

// ---- the tracker's kinds (parts::OpenScope::part) ----
inline constexpr int kVitals = -10, kStatus = -11;

// What the detours wrote down at a bar's draw: everything bar_after needs.
struct BarCall {
    int bar = -1;          // the bar this call draws (inside vitalBars only), -1: nothing was done
    bool recolour = false; // the game's function gets `style`, not its own block
    bool hidden = false;   // the bar was moved out of sight (only when its translation was pushed)
    float dx = 0, dy = 0;  // the offset applied (layer units): only when the translation was pushed
    parts::ScalePush push;
    alignas(16) StyleBlock style{};  // the game's bar function reads this by value through a pointer
    // a move, a hide or a colour edit was applied to this draw
    bool edited() const { return recolour || push.pushed; }
};

// ---- the engine ----

// The panel tint alone needs only the scope's node pointer inside the scope (the same bound fits_move uses).
inline bool fits_panel_layout(const parts::Layout& l) { return l.scope_node > 0 && l.scope_node + 8 <= 0x1000; }

class Engine {
public:
    using PushFn = bool (*)(uintptr_t layer, const float* xform);  // true: the game's push ran
    using PopFn = bool (*)(uintptr_t layer);                       // true: the game's pop ran

    Engine() = default;
    Engine(const Engine&) = delete;
    Engine& operator=(const Engine&) = delete;

    // The layout (the HUD parts' scale layout), the game's memory and the game's transform functions. `bars`: the bars are
    // moved, ordered, hidden and recoloured and the status list grows upward (the layout must fit_scale, push and pop are set);
    // `panel`: the panel's tint may be swapped (needs only the scope's node: a build can have the panel and not the bars). False
    // (nothing on): neither is asked for, there is no memory, or the layout (or a missing push or pop) does not fit what is asked.
    bool configure(const parts::Layout& l, const Mem& mem, PushFn push, PopFn pop, bool bars, bool panel) {
        on_.store(false, std::memory_order_relaxed);
        if (!mem || (!bars && !panel)) return false;
        if (bars ? (!push || !pop || !parts::fits_scale(l)) : !fits_panel_layout(l)) return false;
        l_ = l;
        mem_ = mem;
        push_ = push;
        pop_ = pop;
        bars_ = bars;
        panel_ = panel;
        fault_.store(0, std::memory_order_relaxed);
        push_off_.store(false, std::memory_order_relaxed);
        notices_.store(0, std::memory_order_relaxed);
        noticed_.store(0, std::memory_order_relaxed);
        on_.store(true, std::memory_order_release);
        return true;
    }

    bool on() const { return on_.load(std::memory_order_acquire) && fault_.load(std::memory_order_relaxed) == 0; }
    // Nothing more is done (the taps were refused after the engine was configured, or the service is reset); a push already
    // made is still popped.
    void off() { on_.store(false, std::memory_order_release); }
    // The bars' edits are configured (moving, ordering, hiding, colours, the status list) and have not faulted.
    bool bars_on() const { return on() && bars_; }
    // Moving, hiding, ordering and the status list work: the translation's stack has not turned itself off.
    bool push_on() const { return bars_on() && !push_off_.load(std::memory_order_relaxed); }
    bool panel_on() const { return on() && panel_; }

    // One owner's edits (any thread, serialised here): the call replaces that owner's set (count 0 with no layout drops it); the
    // owners' sets are merged into the one snapshot the detours read. INVALID_ARGUMENT, REVOKED (a dead owner) and BUFFER_TOO_SMALL
    // (the owner cap) leave everything as it was.
    KilnResult set_edits(KilnOwner owner, const KilnUiPlayerBarEdit* edits, uint32_t count, const KilnUiPlayerBarsLayout* layout,
                         bool (*alive)(KilnOwner), uint64_t now_ms) {
        OwnerSet set;
        const KilnResult r = validate(edits, count, layout, &set);
        if (r != KILN_OK) return r;
        std::lock_guard lk(set_mu_);
        const KilnResult a = sets_.apply(owner, set, alive);
        if (a != KILN_OK) return a;
        publish_locked(now_ms);
        return KILN_OK;
    }
    // The owner went away (or the service is reset: owner_retired).
    void retire_owner(KilnOwner owner, uint64_t now_ms) {
        std::lock_guard lk(set_mu_);
        if (sets_.drop(owner)) publish_locked(now_ms);
    }
    void clear_all(uint64_t now_ms) {
        std::lock_guard lk(set_mu_);
        sets_.clear();
        publish_locked(now_ms);
    }
    // Owners that have a set now.
    uint32_t owner_sets() const { return owners_.load(std::memory_order_relaxed); }
    const Snapshot* snapshot() const { return box_.current(); }

    // The UI space's height (UI units): 1080 until the game's play-HUD scope was measured.
    float space_h() const {
        const uint64_t v = space_.load(std::memory_order_relaxed);
        return v ? unpack2(v)[1] : parts::kDefaultSpaceH;
    }

    // Why the engine said something, once each: 1 a read or write of the game's memory failed (everything is off), 2 a transform
    // the engine pushed could not be popped as pushed (moving, hiding, ordering and the status list are off, colours and the panel
    // go on), 3 the panel's call did not look as expected (the tint was left), 4 the first panel tint swapped, 5 the first bar
    // translated, 6 the first bar recoloured. 0: nothing new. For the service's cold paths to log (the detours never do).
    uint32_t take_notice() {
        const uint32_t now = notices_.load(std::memory_order_relaxed);
        for (uint32_t code = 1; code <= 6; ++code) {
            const uint32_t bit = 1u << code;
            if ((now & bit) && !(noticed_.fetch_or(bit, std::memory_order_relaxed) & bit)) return code;
        }
        return 0;
    }

    // ---- the scope taps (the UI thread) ----

    // After the game's open: the scope is filled in. name_info = the game's {utf8, len, fnv1a64}.
    void after_open(uintptr_t scope, uintptr_t name_info, const Snapshot* snap) {
        if (!on() || !scope || !name_info || !snap || !snap->active) return;
        uivalues::gamehud::TextView name{};
        if (!parts::rd(mem_, name_info, &name)) return fail();
        const uint64_t h = name.fnv;
        if (h != kVitalBarsHash && !(bars_ && (h == kStatusListHash || h == kFoodColumnHash || h == parts::kUiSpaceHash))) return;
        uintptr_t node = 0;
        if (!parts::rd(mem_, scope + static_cast<uintptr_t>(l_.scope_node), &node)) return fail();
        if (!node) return;
        if (h == parts::kUiSpaceHash) {
            float r[4];
            if (!read_rect(node, r)) return fail();
            if (std::isfinite(r[2]) && std::isfinite(r[3]) && r[2] > 0 && r[3] > 0) space_.store(pack2(r[2], r[3]), std::memory_order_relaxed);
        } else if (h == kFoodColumnHash) {
            float r[4];
            if (!read_rect(node, r)) return fail();
            if (std::isfinite(r[3]) && r[3] > 0) {
                food_h_.store(r[3], std::memory_order_relaxed);
                food_frame_.store(frames_.load(std::memory_order_relaxed), std::memory_order_relaxed);
            }
        } else if (h == kVitalBarsHash) {
            vitals_open(scope, node);
        } else {
            status_open(scope, node, snap);
        }
    }

    // Just before the game's close. The vitalBars close arms the panel's tint swap; the close of a scope the engine pushed for is
    // remembered for after_close. A scope that is not tracked (most closes) reads nothing of the game.
    void before_close(uintptr_t scope, const Snapshot* snap) {
        parts::ScopeTracker& tr = tracker();
        if (!mem_ || !scope || !tr.holds(scope)) return;
        uintptr_t node = 0;
        const bool node_read = parts::rd(mem_, scope + static_cast<uintptr_t>(l_.scope_node), &node);
        if (!node_read) fail();  // what was pushed for this scope is still popped (the scope alone tells it then)
        parts::ScopeTracker::Closed c = tr.closed(scope, node, node_read);
        for (int i = 0; i < c.dropped_count; ++i) {
            lost(c.dropped[i].push);
            if (c.dropped[i].part == kVitals) vitals_close(nullptr);
        }
        if (!c.found) return;
        if (c.scope.part == kVitals) {
            vitals_close(snap);
        } else if (c.scope.part == kStatus && c.scope.push.pushed) {
            PendingPops& pp = pending();
            if (pp.n < PendingPops::kMax) pp.at[pp.n++] = {scope, c.scope.push};
            else lost(c.scope.push);
        }
    }

    // Right after the game's close: pops what before_close found pushed. `unwinding`: the close did not return.
    void after_close(uintptr_t scope, bool unwinding) {
        PendingPops& pp = pending();
        for (int i = pp.n - 1; i >= 0; --i) {
            if (pp.at[i].scope != scope) continue;
            const parts::ScalePush p = pp.at[i].push;
            for (int j = i; j + 1 < pp.n; ++j) pp.at[j] = pp.at[j + 1];
            --pp.n;
            if (unwinding) lost(p);
            else close_push(p);
            return;
        }
    }

    // A game UI frame is over (the service calls it from the frame's end, on the UI thread). Every scope the game opened in the
    // frame has closed by then, so one still tracked was opened while its close went unseen (the taps came in between, or the
    // game ended the scope another way), and a bar's translation not popped is one whose AFTER never ran. They are dropped, and
    // moving turns off (the transform can no longer be popped as pushed): the stack is never left with Kiln's entries on it.
    void frame_end() {
        parts::ScopeTracker& tr = tracker();
        for (int i = 0; i < tr.depth(); ++i) lost(tr.at(i).push);
        tr.clear();
        PendingPops& pp = pending();
        for (int i = 0; i < pp.n; ++i) lost(pp.at[i].push);
        pp.n = 0;
        int& open = open_bar_pushes();
        if (open > 0) {
            push_off_.store(true, std::memory_order_relaxed);
            raise(2);
            mismatches_.fetch_add(1, std::memory_order_relaxed);
        }
        open = 0;
        Vitals& v = vitals();
        v.open = false;
        panel_disarm();
        frames_.fetch_add(1, std::memory_order_relaxed);
    }

    // ---- the bar calls (the UI thread) ----

    // Before the game's resource bar widget draws a bar (bar: 0..3 as bar_of_style answers, anything else is left alone;
    // `style`: the game's block). Inside vitalBars only. The game's block is read when the bar has colours (a copy goes in c.style)
    // or when it is health's and the panel is tinted (its frame colour is what the panel's call will pass). The translation (the
    // layout's, the order's, and the hide shift) is pushed last, after everything that can fail has been read.
    BarCall bar_before(int bar, uintptr_t style, const Snapshot* snap) {
        BarCall c;
        if (!on() || bar < 0 || bar >= static_cast<int>(kBars) || !snap || !snap->active) return c;
        Vitals& v = vitals();
        if (!v.open) return c;
        const BarEdit& e = snap->bar[static_cast<size_t>(bar)];
        c.bar = bar;
        const bool want_frame = bar == static_cast<int>(KILN_UI_PLAYERBAR_HEALTH) && panel_ && snap->panel_set;
        const bool want_colours = bars_ && e.colours.any();
        if (want_colours || want_frame) {
            StyleBlock game;
            if (!mem_.read(&game, style, sizeof game)) return fail(), BarCall{};
            if (want_frame) {
                v.health_frame = game[kFrame];
                v.health_seen = true;
            }
            if (want_colours) {
                c.style = recoloured(game, e.colours);
                c.recolour = true;
                recoloured_.fetch_add(1, std::memory_order_relaxed);
                raise(6);
            }
        }
        if (!push_on()) return c;
        float dx = e.dx, dy = e.dy;
        if (snap->stacks()) {
            std::array<bool, kBars> hidden{};
            for (size_t b = 0; b < kBars; ++b) hidden[b] = snap->bar[b].hidden;
            dy += order_dy(v.last, snap->order, hidden)[static_cast<size_t>(bar)];
        }
        if (e.hidden) {
            dx -= kHideShift;
            dy -= kHideShift;
        }
        if (dx == 0 && dy == 0) return c;
        parts::ScalePush p;
        if (shift(v, dx, dy, &p)) {
            c.push = p;
            c.dx = dx;
            c.dy = dy;
            c.hidden = e.hidden;
            raise(5);
        }
        return c;
    }

    // After the game's widget (also when it did not return: unwinding). Pops the translation first, whatever else happens. Reads
    // the rectangle the widget returned through `out` (the game's own, for the next frame's order), adds the offset to it (the
    // HUD's panel is laid out from the returned rectangle: the panel's piece follows the bar) and gives the moved rectangle back
    // in `rect`. False: nothing to report (unwinding, no rectangle, a failed read or write: everything is off then).
    bool bar_after(const BarCall& c, uintptr_t out, float rect[4], bool unwinding) {
        if (c.push.pushed) close_push(c.push, true);
        if (c.bar < 0 || unwinding || !out || !mem_) return false;
        if (!mem_.read(rect, out, 4 * sizeof(float))) return fail(), false;
        if (!parts::all_finite(rect, 4)) return false;
        Vitals& v = vitals();
        if (v.open) {
            v.cur[static_cast<size_t>(c.bar)] = BarRect{rect[0], rect[1], rect[2], rect[3], true};
            v.cur_frame = frames_.load(std::memory_order_relaxed);
            v.cur_valid = true;
        }
        if (c.push.pushed && (c.dx != 0 || c.dy != 0)) {
            rect[0] += c.dx;
            rect[1] += c.dy;
            if (!mem_.write(out, rect, 4 * sizeof(float))) return fail(), false;
        }
        return true;
    }

    // ---- the panel's tint ----

    // At the panel's layer call (the call site's tap): the 8-byte tint argument (r9), the unused argument (r8), the enable byte
    // ([rsp+0x20]) and the rectangle pointer ([rsp+0x30]). Disarms first; then replaces *tint with the player's colour when armed
    // and the call is the panel's (the tint is exactly health's frame colour of this frame, unused 0, no rectangle, enable 1).
    // True when replaced. Anything else counts a miss and leaves the call as it is.
    bool panel_tint(uint64_t* tint, uint64_t unused, uint64_t enable, uint64_t rect) {
        PanelArm& a = arm();
        if (!a.armed) return false;
        const PanelArm now = a;
        a.armed = false;  // first: only the first call after the close can be the panel's
        if (!panel_on()) return false;
        if (*tint != now.game || unused != 0 || rect != 0 || (enable & 0xff) != 1) {
            misses_.fetch_add(1, std::memory_order_relaxed);
            raise(3);
            return false;
        }
        *tint = now.emf;
        swaps_.fetch_add(1, std::memory_order_relaxed);
        raise(4);
        return true;
    }
    static void panel_disarm() { arm().armed = false; }
    // The swap is armed (this thread: the vitalBars scope closed and the panel's call is next).
    static bool panel_armed() { return arm().armed; }

    uint64_t pushes() const { return pushes_.load(std::memory_order_relaxed); }
    uint64_t pops() const { return pops_.load(std::memory_order_relaxed); }
    uint64_t mismatches() const { return mismatches_.load(std::memory_order_relaxed); }
    uint64_t recoloured_bars() const { return recoloured_.load(std::memory_order_relaxed); }
    uint64_t panel_swaps() const { return swaps_.load(std::memory_order_relaxed); }
    uint64_t panel_misses() const { return misses_.load(std::memory_order_relaxed); }
    uint64_t frames() const { return frames_.load(std::memory_order_relaxed); }
    uint32_t fault_code() const { return fault_.load(std::memory_order_relaxed); }

    // This thread's tracker (public for the tests).
    static parts::ScopeTracker& tracker() {
        static thread_local parts::ScopeTracker t;
        return t;
    }

    // The state this thread keeps between a vitalBars open and the frame's end.
    struct Vitals {
        bool open = false;
        uintptr_t scope = 0, node = 0, layer = 0;
        bool layer_tried = false;
        std::array<BarRect, kBars> cur{}, last{};  // the game's rectangles: this frame's, and the frame before's
        bool cur_valid = false;
        uint64_t cur_frame = 0;
        bool health_seen = false;
        UiColour health_frame{};
    };
    static Vitals& vitals() {
        static thread_local Vitals v;
        return v;
    }

    // The counters, this thread's state and the fault (the edits stay).
    void reset_for_tests() {
        tracker().clear();
        pending().n = 0;
        open_bar_pushes() = 0;
        vitals() = Vitals{};
        arm() = PanelArm{};
        fault_ = 0;
        push_off_ = false;
        notices_ = 0;
        noticed_ = 0;
        pushes_ = pops_ = mismatches_ = recoloured_ = swaps_ = misses_ = 0;
        frames_ = 0;
        food_h_ = 0;
        food_frame_ = 0;
        space_ = 0;
    }

private:
    struct PanelArm {
        bool armed = false;
        uint64_t game = 0, emf = 0;  // the 8 bytes the call carries: health's frame colour, and the colour to pass instead
    };
    static PanelArm& arm() {
        static thread_local PanelArm a;
        return a;
    }
    struct PendingPop {
        uintptr_t scope;
        parts::ScalePush push;
    };
    struct PendingPops {
        static constexpr int kMax = parts::ScopeTracker::kDepth;
        PendingPop at[kMax];
        int n = 0;
    };
    static PendingPops& pending() {
        static thread_local PendingPops p;
        return p;
    }
    // Translations pushed for bars and not popped yet (this thread): a bar whose AFTER never ran leaves one behind.
    static int& open_bar_pushes() {
        static thread_local int n = 0;
        return n;
    }

    static uint64_t pack2(float a, float b) { return std::bit_cast<uint64_t>(std::array<float, 2>{a, b}); }
    static std::array<float, 2> unpack2(uint64_t v) { return std::bit_cast<std::array<float, 2>>(v); }
    static uint64_t pack_colour(UiColour c) {
        uint64_t v = 0;
        std::memcpy(&v, &c, sizeof v);
        return v;
    }

    void raise(uint32_t code) { notices_.fetch_or(1u << code, std::memory_order_relaxed); }
    void fail() {
        fault_.store(1, std::memory_order_relaxed);
        raise(1);
    }
    bool read_rect(uintptr_t node, float out[4]) { return mem_.read(out, node + static_cast<uintptr_t>(l_.node_rect), 4 * sizeof(float)); }

    void vitals_open(uintptr_t scope, uintptr_t node) {
        parts::ScopeTracker& tr = tracker();
        if (!tr.has_room()) return;
        panel_disarm();  // the panel's call was not seen last frame
        parts::OpenScope os;
        os.scope = scope;
        os.node = node;
        os.part = kVitals;
        tr.opened(os);
        Vitals& v = vitals();
        v.open = true;
        v.scope = scope;
        v.node = node;
        v.layer = 0;
        v.layer_tried = false;
        const uint64_t now = frames_.load(std::memory_order_relaxed);
        v.last = (v.cur_valid && now >= v.cur_frame && now - v.cur_frame <= 1) ? v.cur : std::array<BarRect, kBars>{};
        v.cur = {};
        v.cur_valid = false;
        v.cur_frame = now;
        v.health_seen = false;
    }

    // The vitalBars close (snap null: the scope was dropped): the bars stop being acted on, and the panel's swap is armed when the
    // snapshot has a panel colour and health's bar ran this frame.
    void vitals_close(const Snapshot* snap) {
        Vitals& v = vitals();
        v.open = false;
        PanelArm& a = arm();
        a = PanelArm{};
        if (!snap || !snap->active || !snap->panel_set || !v.health_seen || !panel_on()) return;
        a = PanelArm{true, pack_colour(v.health_frame), pack_colour(with_colour(v.health_frame, snap->panel))};
    }

    // buffDebuffParent opened: the list moves up by the food column's height less its own, from last frame's rectangles, so that
    // its bottom stands on the column's bottom (EMF). Popped after its close. The food column must have been seen this frame or
    // the one before.
    void status_open(uintptr_t scope, uintptr_t node, const Snapshot* snap) {
        if (!snap->status_up || !push_on()) return;
        const uint64_t now = frames_.load(std::memory_order_relaxed), seen = food_frame_.load(std::memory_order_relaxed);
        const float food = food_h_.load(std::memory_order_relaxed);
        if (!(food > 0) || seen > now || now - seen > 1) return;
        parts::ScopeTracker& tr = tracker();
        if (!tr.has_room()) return;
        float r[4];
        if (!read_rect(node, r)) return fail();  // last frame's layout
        const uintptr_t layer = layer_of(node);
        parts::Xform top;
        uint64_t depth = 0;
        if (!layer || !read_top(layer, &top, &depth)) return;
        const float dy = grow_up_dy(r[1], r[3], food, top, space_h());
        if (dy == 0) return;
        parts::ScalePush p;
        if (!push_shift(layer, top, depth, 0, dy, &p)) return;
        parts::OpenScope os;
        os.scope = scope;
        os.node = node;
        os.part = kStatus;
        os.push = p;
        tr.opened(os);
    }

    // The drawing context of a node, 0 when it has none: [[node + node_owner] + owner_ctx], of the drawing kind and with a draw
    // list. (The HUD parts' rule, ui_gamehud_parts_core.h Engine::layer_of, over this engine's own memory and fault.)
    uintptr_t layer_of(uintptr_t node) {
        if (!node) return 0;
        uintptr_t owner = 0, layer = 0, dl = 0;
        int32_t kind = 0;
        if (!parts::rd(mem_, node + static_cast<uintptr_t>(l_.node_owner), &owner)) return fail(), 0;
        if (!owner) return 0;
        if (!parts::rd(mem_, owner + static_cast<uintptr_t>(l_.owner_ctx), &layer)) return fail(), 0;
        if (!layer) return 0;
        if (!parts::rd(mem_, layer + static_cast<uintptr_t>(l_.ctx_kind), &kind)) return fail(), 0;
        if (kind != static_cast<int32_t>(l_.ctx_kind_draw)) return 0;
        if (!parts::rd(mem_, layer + static_cast<uintptr_t>(l_.ctx_draw_list), &dl)) return fail(), 0;
        return dl ? layer : 0;
    }

    // The stack's top (identity when empty) and its depth; false when it cannot be read or the top is not usable.
    bool read_top(uintptr_t layer, parts::Xform* top, uint64_t* depth) {
        uint64_t count = 0;
        if (!parts::rd(mem_, layer + static_cast<uintptr_t>(l_.ctx_xform_count), &count)) return fail(), false;
        *depth = count;
        *top = parts::Xform{};
        if (count == 0) return true;
        if (count > 0xFFFF) return false;  // the index stack holds u16 entries
        uintptr_t index = 0, entries = 0;
        if (!parts::rd(mem_, layer + static_cast<uintptr_t>(l_.ctx_xform_index), &index) ||
            !parts::rd(mem_, layer + static_cast<uintptr_t>(l_.ctx_xforms), &entries))
            return fail(), false;
        if (!index || !entries) return false;
        uint16_t idx = 0;
        if (!parts::rd(mem_, index + (count - 1) * sizeof(uint16_t), &idx)) return fail(), false;
        float e[3];
        if (!mem_.read(e, entries + static_cast<uintptr_t>(idx) * static_cast<uintptr_t>(l_.xform_entry), sizeof e)) return fail(), false;
        const parts::Xform t{e[0], e[1], e[2]};
        if (!parts::usable_top(t)) return false;
        *top = t;
        return true;
    }

    // After a pop that emptied the stack: the draw list's transform index and flag back to 0.
    void clear_emptied_index(uintptr_t layer) {
        uintptr_t dl = 0;
        if (!parts::rd(mem_, layer + static_cast<uintptr_t>(l_.ctx_draw_list), &dl) || !dl) return fail();
        if (!parts::wr(mem_, dl + static_cast<uintptr_t>(l_.dl_xform_index), uint16_t{0}) ||
            !parts::wr(mem_, dl + static_cast<uintptr_t>(l_.dl_xform_flag), uint8_t{0}))
            fail();
    }

    // Pushes {S, tx + S*dx, ty + S*dy} on the layer for the top {S, tx, ty} (a translation by dx, dy layer units).
    bool push_shift(uintptr_t layer, const parts::Xform& top, uint64_t depth, float dx, float dy, parts::ScalePush* out) {
        if (!std::isfinite(dx) || !std::isfinite(dy)) return false;
        const float xf[3] = {top.scale, top.tx + top.scale * dx, top.ty + top.scale * dy};
        if (!parts::all_finite(xf, 3)) return false;
        if (!push_(layer, xf)) return fail(), false;
        pushes_.fetch_add(1, std::memory_order_relaxed);
        *out = parts::ScalePush{layer, depth, true};
        return true;
    }

    // A translation for a bar of vitalBars: on the layer of the scope's node (found once per frame).
    bool shift(Vitals& v, float dx, float dy, parts::ScalePush* out) {
        if (!v.layer_tried) {
            v.layer = layer_of(v.node);
            v.layer_tried = true;
        }
        if (!v.layer) return false;
        parts::Xform top;
        uint64_t depth = 0;
        if (!read_top(v.layer, &top, &depth)) return false;
        if (!push_shift(v.layer, top, depth, dx, dy, out)) return false;
        ++open_bar_pushes();
        return true;
    }

    // Pops what a push made, only when the stack stands exactly one above where it was; else moving turns off for the session.
    // Pops while the engine is off, too.
    void close_push(const parts::ScalePush& p, bool bar = false) {
        if (bar && open_bar_pushes() > 0) --open_bar_pushes();
        if (!p.pushed || !p.layer) return;
        uint64_t count = 0;
        if (!pop_ || !parts::rd(mem_, p.layer + static_cast<uintptr_t>(l_.ctx_xform_count), &count) ||
            parts::check_pop(count, p.depth) == parts::PopCheck::Mismatch) {
            push_off_.store(true, std::memory_order_relaxed);
            raise(2);
            mismatches_.fetch_add(1, std::memory_order_relaxed);
            return;
        }
        if (!pop_(p.layer)) return fail();
        pops_.fetch_add(1, std::memory_order_relaxed);
        if (p.depth == 0) clear_emptied_index(p.layer);
    }

    // A push that can no longer be popped as pushed (its scope was dropped): moving turns off.
    void lost(const parts::ScalePush& p) {
        if (!p.pushed) return;
        push_off_.store(true, std::memory_order_relaxed);
        raise(2);
        mismatches_.fetch_add(1, std::memory_order_relaxed);
    }

    parts::Layout l_{};
    Mem mem_{};
    PushFn push_ = nullptr;
    PopFn pop_ = nullptr;
    bool bars_ = false, panel_ = false;
    std::atomic<bool> on_{false}, push_off_{false};
    std::atomic<uint32_t> fault_{0};
    std::atomic<uint32_t> notices_{0};
    std::atomic<uint32_t> noticed_{0};  // the notices take_notice gave out
    std::atomic<uint64_t> pushes_{0}, pops_{0}, mismatches_{0}, recoloured_{0}, swaps_{0}, misses_{0};
    std::atomic<uint64_t> frames_{0};
    std::atomic<float> food_h_{0};
    std::atomic<uint64_t> food_frame_{0};
    std::atomic<uint64_t> space_{0};  // w, h as a float pair; 0 = not measured
    std::mutex set_mu_;
    uint64_t serial_ = 0;
    void publish_locked(uint64_t now_ms) {
        Snapshot snap = sets_.merged();
        snap.serial = ++serial_;
        owners_.store(static_cast<uint32_t>(sets_.count()), std::memory_order_relaxed);
        box_.publish(snap, now_ms);
    }
    OwnerSets sets_;  // set_mu_
    std::atomic<uint32_t> owners_{0};
    parts::SnapshotBox<Snapshot> box_;
};

}  // namespace kiln::ui::playerbars::edits
