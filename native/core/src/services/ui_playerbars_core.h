// SPDX-License-Identifier: MIT
// Pure logic of kiln.ui.playerbars v1 (host-testable, no Windows or game headers): which bar a style is, tick spacing
// overrides per mod owner, tick fraction math, the per-frame staging and the committed snapshots, and the HUD cue queue.
// No allocation on the frame path: the staging and the snapshots are fixed arrays; overrides allocate only when a mod
// sets one (a few entries per bar).
#pragma once
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <utility>
#include <vector>

#include "../../abi/services/kiln_ui_playerbars.h"

namespace kiln::ui::playerbars {

constexpr uint32_t kBars = KILN_UI_PLAYERBAR_COUNT;
constexpr float kMaxSpacing = 1.0e9f;

// Everything from sigdb (ui-player-bars.json); -1 = not resolved.
struct Layout {
    int64_t bundle = -1;  // UiApp's +bundle: the UI bundle the bar styles live in
    int64_t style[kBars] = {-1, -1, -1, -1};  // health, mana, stamina, focus: style offset in the bundle
    int64_t bar_tick = -1;    // the bar's tick fraction (float)
    int64_t bar_values = -1;  // the bar's current/max pair (u32, u32)
    int64_t sys_frame_arg = -1;
    int64_t sys_viewport = -1;
    int64_t sys_ppu = -1;
};

inline bool layout_fits(const Layout& l) {
    auto in = [](int64_t v, int64_t lo, int64_t hi) { return v >= lo && v <= hi; };
    if (!in(l.bundle, 0, 0x1000) || !in(l.bar_tick, 0, 0x400) || !in(l.bar_values, 0, 0x400)) return false;
    if (l.bar_tick >= l.bar_values && l.bar_tick < l.bar_values + 8) return false;  // they must not overlap
    if (!in(l.sys_frame_arg, 1, 4096) || !in(l.sys_viewport, 0, 4096) || !in(l.sys_ppu, 0, 4096)) return false;
    for (uint32_t i = 0; i < kBars; ++i) {
        if (!in(l.style[i], 1, 0x1000000)) return false;
        for (uint32_t j = 0; j < i; ++j)
            if (l.style[i] == l.style[j]) return false;  // four distinct styles, or the bars cannot be told apart
    }
    return true;
}

// The bar a style pointer is (style - bundle), or -1 for any other resource bar the game draws with the same widget.
inline int bar_of_style(const Layout& l, uintptr_t bundle, uintptr_t style) {
    if (!bundle || style < bundle) return -1;
    const uint64_t off = style - bundle;
    for (uint32_t i = 0; i < kBars; ++i)
        if (l.style[i] >= 0 && off == static_cast<uint64_t>(l.style[i])) return static_cast<int>(i);
    return -1;
}

inline bool valid_spacing(float s) { return std::isfinite(s) && s >= 0.0f && s <= kMaxSpacing; }

// The smallest fraction a mod's spacing is drawn with: at most KILN_UI_PLAYERBARS_MAX_TICKS ticks per bar. The widget
// walks the bar in float steps of (width x fraction) until it passes the end (docs/re/game-ui.md, "Ticks"); a step
// below the float spacing of x never advances, so a tiny fraction would loop forever on the UI thread.
constexpr float kMinFraction = 1.0f / static_cast<float>(KILN_UI_PLAYERBARS_MAX_TICKS);

// The widget's tick fraction for `spacing` value units on a bar whose width spans `max` (0 = no ticks, also when the
// spacing is so fine that the bar would get more than KILN_UI_PLAYERBARS_MAX_TICKS ticks).
inline float fraction_for(float spacing, int32_t max) {
    if (!(spacing > 0.0f) || max <= 0 || !std::isfinite(spacing)) return 0.0f;
    const float f = spacing / static_cast<float>(max);
    return std::isfinite(f) && f >= kMinFraction ? f : 0.0f;
}

// The spacing in value units a game fraction draws (0 = no ticks; a garbage fraction reads as none).
inline float spacing_for(float fraction, int32_t max) {
    if (!std::isfinite(fraction) || fraction <= 0.0f || max <= 0) return 0.0f;
    const float s = fraction * static_cast<float>(max);
    return std::isfinite(s) ? s : 0.0f;
}

struct FrameMetrics {
    bool valid = false;
    float vx = 0.0f, vy = 0.0f, ppu = 0.0f;
};
constexpr float kMinPpu = 0.05f;
constexpr float kMaxPpu = 50.0f;

inline bool metrics_ok(float vx, float vy, float vw, float vh, float ppu) {
    return std::isfinite(vx) && std::isfinite(vy) && std::isfinite(vw) && std::isfinite(vh) && vw >= 1.0f &&
           vh >= 1.0f && std::isfinite(ppu) && ppu >= kMinPpu && ppu <= kMaxPpu;
}

// Fills screen_* from canvas_* (and the SCREEN flag) when the frame's metrics are valid; else zeroes them.
inline void to_screen(const FrameMetrics& m, KilnUiPlayerBarSnapshot* s) {
    s->flags &= ~KILN_UI_PLAYERBAR_SNAP_SCREEN;
    s->screen_x = s->screen_y = s->screen_w = s->screen_h = 0.0f;
    if (!m.valid) return;
    s->screen_x = m.vx + s->canvas_x * m.ppu;
    s->screen_y = m.vy + s->canvas_y * m.ppu;
    s->screen_w = s->canvas_w * m.ppu;
    s->screen_h = s->canvas_h * m.ppu;
    s->flags |= KILN_UI_PLAYERBAR_SNAP_SCREEN;
}

inline bool rect_ok(const float r[4]) {
    return std::isfinite(r[0]) && std::isfinite(r[1]) && std::isfinite(r[2]) && std::isfinite(r[3]) && r[2] >= 0.0f &&
           r[3] >= 0.0f;
}

// Tick spacing per bar, per owner; the most recent owner's applies.
class TickOverrides {
public:
    bool set(KilnOwner owner, uint32_t bar, float spacing, bool (*alive)(KilnOwner) = nullptr) {
        if (bar >= kBars || !valid_spacing(spacing)) return false;
        std::lock_guard lk(mu_);
        if (alive && !alive(owner)) return false;  // retirement and publication use this same lock
        auto& v = bars_[bar];
        v.erase(std::remove_if(v.begin(), v.end(), [&](const Entry& e) { return e.owner == owner; }), v.end());
        v.push_back({owner, spacing});
        publish_locked(bar);
        return true;
    }
    bool clear(KilnOwner owner, uint32_t bar) {
        if (bar >= kBars) return false;
        std::lock_guard lk(mu_);
        auto& v = bars_[bar];
        v.erase(std::remove_if(v.begin(), v.end(), [&](const Entry& e) { return e.owner == owner; }), v.end());
        publish_locked(bar);
        return true;
    }
    void retire_owner(KilnOwner owner) {
        std::lock_guard lk(mu_);
        for (uint32_t b = 0; b < kBars; ++b) {
            auto& v = bars_[b];
            v.erase(std::remove_if(v.begin(), v.end(), [&](const Entry& e) { return e.owner == owner; }), v.end());
            publish_locked(b);
        }
    }
    // Lock-free read for the frame path: true and *spacing when a mod's spacing applies.
    bool get(uint32_t bar, float* spacing) const {
        if (bar >= kBars) return false;
        const uint64_t packed = active_[bar].load(std::memory_order_acquire);
        if ((packed >> 32) == 0) return false;
        const uint32_t bits = static_cast<uint32_t>(packed);
        float f = 0.0f;
        std::memcpy(&f, &bits, sizeof f);
        if (spacing) *spacing = f;
        return true;
    }
    uint32_t count() const {
        uint32_t n = 0;
        for (uint32_t b = 0; b < kBars; ++b) n += get(b, nullptr) ? 1u : 0u;
        return n;
    }
    void reset() {
        std::lock_guard lk(mu_);
        for (uint32_t b = 0; b < kBars; ++b) {
            bars_[b].clear();
            active_[b].store(0, std::memory_order_release);
        }
    }

private:
    struct Entry {
        KilnOwner owner;
        float spacing;
    };
    void publish_locked(uint32_t bar) {
        const auto& v = bars_[bar];
        if (v.empty()) {
            active_[bar].store(0, std::memory_order_release);
            return;
        }
        uint32_t bits = 0;
        std::memcpy(&bits, &v.back().spacing, sizeof bits);
        active_[bar].store((uint64_t{1} << 32) | bits, std::memory_order_release);
    }
    mutable std::mutex mu_;
    std::array<std::vector<Entry>, kBars> bars_{};
    std::array<std::atomic<uint64_t>, kBars> active_{};
};

// One UI frame's rows (UI thread only) and the committed snapshots (any thread).
struct Staged {
    std::array<KilnUiPlayerBarSnapshot, kBars> rows{};
    uint32_t drawn = 0;  // bit per bar
    uint64_t world = 0;
    float health_width = 0.0f;  // previous HUD layout, in canvas units
    void clear() {
        drawn = 0;
        health_width = 0.0f;
    }
    void put(const KilnUiPlayerBarSnapshot& row) {
        if (row.bar >= kBars) return;
        rows[row.bar] = row;  // the last draw of the frame wins (the HUD draws each bar once)
        drawn |= 1u << row.bar;
    }
};

class Live {
public:
    Live() { reset(); }
    // The widget returns its rectangle after the draw. Use the last known width for tiny shields.
    void begin(Staged& st) const {
        std::lock_guard lk(mu_);
        st.clear();
        st.world = world_;
        st.health_width = rows_[KILN_UI_PLAYERBAR_HEALTH].canvas_w;
    }
    // Ends a UI frame: drawn bars take the staged row; the others keep their last rectangle and lose VISIBLE.
    void commit(const Staged& st) {
        std::lock_guard lk(mu_);
        if (st.world != world_) return;  // a late draw cannot revive the previous world's bars
        ++frame_;
        for (uint32_t b = 0; b < kBars; ++b) {
            if (st.drawn & (1u << b)) {
                rows_[b] = st.rows[b];
                rows_[b].size = sizeof(KilnUiPlayerBarSnapshot);
                rows_[b].bar = b;
                rows_[b].frame = frame_;
                rows_[b].flags |= KILN_UI_PLAYERBAR_SNAP_VISIBLE | KILN_UI_PLAYERBAR_SNAP_SEEN;
            } else {
                rows_[b].flags &= ~KILN_UI_PLAYERBAR_SNAP_VISIBLE;
            }
        }
    }
    void copy(KilnUiPlayerBarSnapshot* out, uint32_t capacity, uint32_t* out_count, uint64_t* out_frame) const {
        std::lock_guard lk(mu_);
        const uint32_t n = (std::min)(capacity, kBars);
        for (uint32_t i = 0; i < n; ++i) out[i] = rows_[i];
        if (out_count) *out_count = n;
        if (out_frame) *out_frame = frame_;
    }
    uint64_t frame() const {
        std::lock_guard lk(mu_);
        return frame_;
    }
    // A client world started or stopped: the bars are another world's (SEEN goes; the frame count stays).
    void clear_world() {
        std::lock_guard lk(mu_);
        ++world_;
        for (uint32_t b = 0; b < kBars; ++b) blank(b);
    }
    void reset() {
        std::lock_guard lk(mu_);
        frame_ = world_ = 0;
        for (uint32_t b = 0; b < kBars; ++b) blank(b);
    }

private:
    void blank(uint32_t b) {
        rows_[b] = KilnUiPlayerBarSnapshot{};
        rows_[b].size = sizeof(KilnUiPlayerBarSnapshot);
        rows_[b].bar = b;
    }
    mutable std::mutex mu_;
    uint64_t frame_ = 0;
    uint64_t world_ = 0;
    std::array<KilnUiPlayerBarSnapshot, kBars> rows_{};
};

// The HUD focus-full cue: queued from any thread, posted once on the UI thread while the HUD draws, dropped after
// KILN_UI_PLAYERBARS_CUE_FRAMES frames without a HUD draw.
class CueQueue {
public:
    void request() { frames_left_.store(KILN_UI_PLAYERBARS_CUE_FRAMES, std::memory_order_release); }
    // While the HUD draws a bar: true once per request (the caller posts the cue).
    bool take() { return frames_left_.exchange(0, std::memory_order_acq_rel) != 0; }
    // Each completed UI frame: count the request down (dropped at 0).
    void frame_end() {
        uint32_t v = frames_left_.load(std::memory_order_acquire);
        while (v != 0 && !frames_left_.compare_exchange_weak(v, v - 1, std::memory_order_acq_rel)) {
        }
    }
    bool pending() const { return frames_left_.load(std::memory_order_acquire) != 0; }
    void reset() { frames_left_.store(0, std::memory_order_release); }

private:
    std::atomic<uint32_t> frames_left_{0};
};

// ---- Shields (absorbs) on health bars ----

// ResourceBar consumes six colour pairs from its style. The rising colour is the last pair.
struct ShieldColour {
    uint32_t abgr;
    float strength;
};
// kiln-game-value: sigdb ui/pb.style_rising and ui/ohb.trail_colour both match qword loads of the ABGR/strength pair.
static_assert(sizeof(ShieldColour) == 8);
constexpr int64_t kHudStyleBytes = 6 * sizeof(ShieldColour);

// Everything from sigdb ui-shield-bars.json (-1 = not resolved). Own: the resource bar's fields the widget's rising segment
// is drawn from. Over-head: the cached health widget's entity and max, and the trail colour's slot in the colour block the
// over-head fill helper takes.
struct ShieldLayout {
    int64_t bar_scale = -1;    // float: the bar's full width in fill units (max / range)
    int64_t bar_fill = -1;     // float: the drawn (animated) fill, fill units
    int64_t bar_trail = -1;    // float: the trail's end, fill units
    int64_t bar_falling = -1;  // u8: the trail is a falling one (drawn before the fill, the style's falling colour)
    int64_t bar_rising = -1;   // u8: the bar draws a rising segment (after the fill, the style's rising colour)
    int64_t style_rising = -1; // {ABGR u32, strength f32}: the style's rising segment colour
};

inline bool shield_layout_fits(const ShieldLayout& l) {
    auto in = [](int64_t v, int64_t lo, int64_t hi) { return v >= lo && v <= hi; };
    if (!in(l.bar_scale, 0, 0x400) || !in(l.bar_fill, 0, 0x400) || !in(l.bar_trail, 0, 0x400) ||
        !in(l.bar_falling, 0, 0x400) || !in(l.bar_rising, 0, 0x400) ||
        l.style_rising != kHudStyleBytes - static_cast<int64_t>(sizeof(ShieldColour))) {
        return false;
    }
    // Five distinct fields of the bar. Neither flag may overlap any float.
    const int64_t f[3] = {l.bar_scale, l.bar_fill, l.bar_trail};
    for (int i = 0; i < 3; ++i) {
        if (in(l.bar_falling, f[i], f[i] + 3) || in(l.bar_rising, f[i], f[i] + 3)) return false;
        for (int j = 0; j < i; ++j)
            if (f[i] < f[j] + 4 && f[j] < f[i] + 4) return false;
    }
    return l.bar_falling != l.bar_rising;
}

struct OverheadLayout {
    int64_t w_entity = -1;      // u32: the widget's entity id
    int64_t w_max_health = -1;  // u32: the widget's max health
    int64_t trail_colour = -1;  // the trail colour's slot in the fill helper's colour block
};
constexpr int64_t kOverheadStyleBytes = 6 * sizeof(ShieldColour);  // three groups of two colours

inline bool overhead_layout_fits(const OverheadLayout& l) {
    return l.w_entity >= 0 && l.w_entity <= 0x400 && l.w_max_health >= 0 && l.w_max_health <= 0x400 &&
           l.trail_colour == 4 * static_cast<int64_t>(sizeof(ShieldColour));
}

// Kiln's 0xRRGGBBAA as the game's packed ABGR (keen::UiColor).
inline uint32_t abgr_of_rgba(uint32_t rgba) {
    return (rgba >> 24) | ((rgba >> 8) & 0xff00u) | ((rgba << 8) & 0xff0000u) | (rgba << 24);
}

// Where a shield sits on a bar, as fractions of the bar's full width: the fill drawn and the segment [fill, end].
// It follows the health; a shield that does not fit before the bar's end sits at the end and covers the last of the
// health (fill shown shorter by the overflow). A positive pool gets a visible sliver, at most the whole bar.
struct Segment {
    bool ok = false;
    float fill = 0.0f;
    float end = 0.0f;
};

inline Segment shield_segment(float fill, int32_t shield, int32_t max, float width_px) {
    Segment s{};
    if (shield <= 0 || max <= 0 || !std::isfinite(fill)) return s;
    const float f = (std::min)((std::max)(fill, 0.0f), 1.0f);
    // Reserve two pixels for the last points. Before the first measured layout use 1% of the bar.
    const float minimum = std::isfinite(width_px) && width_px > 0.0f ? 2.0f / width_px : 0.01f;
    const float len = (std::min)((std::max)(static_cast<float>(shield) / static_cast<float>(max), minimum), 1.0f);
    s.ok = true;
    if (f + len <= 1.0f) {
        s.fill = f;
        s.end = f + len;
    } else {
        s.fill = 1.0f - len;
        s.end = 1.0f;
    }
    return s;
}

// The entities with a shield (over-head bars) and the local player's own (its HUD health bar). Set from any thread
// (managed, on its tick); read on the UI thread per bar drawn: a short lock, a linear walk of a fixed array.
class ShieldTable {
public:
    struct Entry {
        uint32_t entity;
        int32_t amount;
        uint32_t rgba;
    };
    // amount <= 0 removes. False when full (a new entity and KILN_UI_PLAYERBARS_MAX_SHIELDS others have one).
    bool set(uint32_t entity, int32_t amount, uint32_t rgba) {
        std::lock_guard lk(mu_);
        for (uint32_t i = 0; i < n_; ++i) {
            if (rows_[i].entity != entity) continue;
            if (amount <= 0) {
                rows_[i] = rows_[--n_];
            } else {
                rows_[i].amount = amount;
                rows_[i].rgba = rgba;
            }
            count_.store(n_, std::memory_order_release);
            return true;
        }
        if (amount <= 0) return true;
        if (n_ >= rows_.size()) return false;
        rows_[n_++] = Entry{entity, amount, rgba};
        count_.store(n_, std::memory_order_release);
        return true;
    }
    bool get(uint32_t entity, Entry* out) const {
        if (count_.load(std::memory_order_acquire) == 0) return false;  // the common case: no lock at all
        std::lock_guard lk(mu_);
        for (uint32_t i = 0; i < n_; ++i) {
            if (rows_[i].entity != entity) continue;
            if (out) *out = rows_[i];
            return true;
        }
        return false;
    }
    void set_own(int32_t amount, uint32_t rgba) {
        own_.store(amount > 0 ? (uint64_t{rgba} << 32) | static_cast<uint32_t>(amount) : 0, std::memory_order_release);
    }
    bool own(int32_t* amount, uint32_t* rgba) const {
        const uint64_t v = own_.load(std::memory_order_acquire);
        const auto a = static_cast<int32_t>(static_cast<uint32_t>(v));
        if (a <= 0) return false;
        if (amount) *amount = a;
        if (rgba) *rgba = static_cast<uint32_t>(v >> 32);
        return true;
    }
    uint32_t count() const { return count_.load(std::memory_order_acquire); }
    void clear() {
        std::lock_guard lk(mu_);
        n_ = 0;
        count_.store(0, std::memory_order_release);
        own_.store(0, std::memory_order_release);
    }

private:
    mutable std::mutex mu_;
    std::array<Entry, KILN_UI_PLAYERBARS_MAX_SHIELDS> rows_{};
    uint32_t n_ = 0;
    std::atomic<uint32_t> count_{0};
    std::atomic<uint64_t> own_{0};
};

}  // namespace kiln::ui::playerbars
