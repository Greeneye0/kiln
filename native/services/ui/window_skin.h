// SPDX-License-Identifier: MIT
// kiln.ui.chrome's pure rules (kiln_ui_chrome.h; window_skin.cpp draws with them, tests/window_skin_test.cpp checks them):
// the window frame's geometry, the scale switch, the notices' places, timing, stagger, stacking and word wrap, and the
// HUD lines' anchors. No ImGui, no game. Sizes are UI units (pixels at 1920x1080 and scale 1); the design's values come
// from the approved mock's style.css (kiln-ui-mock, the pixel reference), the tokens from theme_tokens.h.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <string_view>
#include <vector>

#include "services/kiln_ui_chrome.h"
#include "services/kiln_ui_theme.h"
#include "theme_tokens.h"

namespace kui::skin {

// ---- the design's sizes the tokens do not name (UI units; style.css) ----
namespace units {
inline constexpr float kWinPadX = 40, kWinPadTop = 19, kWinPadBottom = 24;  // .window { padding: 19px 40px 24px }
inline constexpr float kHead = 34;              // the title row: as tall as its close button (.close 34 x 34)
inline constexpr float kMark = 26, kMarkGap = 11;  // .winhead .mark, .winhead > span { gap }
inline constexpr float kHeadGap = 15;           // .wintitle { margin: 15px 0 }: the contents start this far under the row
inline constexpr float kRowGap = 20;            // .winhead { gap }: between the caption and the close button
inline constexpr float kCaption = 14;           // .winhead .cap
inline constexpr float kCloseArm = 6;           // the close button's x: half its width (26px Georgia's x)
inline constexpr float kFrameOut = 4;           // .framed:after { inset: -4px }: the frame overhangs the surface
inline constexpr float kShadowY = 8, kShadowBlur = 25;  // .panel { box-shadow: 0 8px 25px }
inline constexpr float kPlainPadX = 24;         // a window without a title row (a panel the player only looks at)
// notices (.toaststack, .toast, .servernotice, .hudline)
inline constexpr float kToastWidth = 470, kToastGap = 11;
inline constexpr float kToastPadT = 15, kToastPadR = 24, kToastPadB = 15, kToastPadL = 17, kToastEdge = 3;
inline constexpr float kToastIcon = 27, kToastIconGap = 14, kToastIconTop = 2;
inline constexpr float kToastCaption = 13, kToastTitle = 24, kToastBody = 18, kToastTitleGap = 3;
inline constexpr float kToastBodyLines = 4;     // a longer body ends in an ellipsis
inline constexpr float kSpark = 4, kSparkRight = 12, kSparkTop = 13;  // .sparkmark: Kiln's ember diamond
inline constexpr float kToastShadowY = 5, kToastShadowBlur = 15;
inline constexpr float kNoticePadX = 28, kNoticePadY = 16, kNoticeGap = 18, kNoticeMark = 26;
inline constexpr float kNoticeCaption = 14, kNoticeTitle = 23, kNoticeMaxWidth = 900;
inline constexpr float kHudPadX = 16, kHudPadY = 9, kHudText = 21, kHudLineGap = 2;
inline constexpr float kHudIcon = 23, kHudGap = 10, kHudDotMargin = 5;  // .hudline { gap: 10px }, .icon 23x23; its i elements
                                                                        // (the icon and the dot) { margin-inline: 5px }
inline constexpr float kLine = 1.26f;           // body { font: 24px/1.26 }: every line box is 1.26 of its size
inline constexpr float kStrut = 24;             // ... and a block's inline captions sit in the body's 24-unit strut
// where the places and anchors sit on the 1920 x 1080 canvas: clear of the game's status bars (top left), compass
// (top centre), quest and minimap (top right) and hotbar (bottom centre); the left and right inset is the tokens'
inline constexpr float kTopLeftY = 234, kTopCenterY = 73, kTopRightY = 400, kBottomY = 108, kBottomCenterY = 200;
inline constexpr float kStackLimitY = 300;      // the stack grows up to here (under a top-left HUD box)
}  // namespace units

// The game's own icons of the four notice tones (FbUiBundle.icons.genericIcons: white masks the tone's colour tints),
// KILN_UI_CHROME_TONE_* order; Kiln draws its own glyph where one is not there.
// Error is the game's cross ("missing"), the pair of Success's check mark (its "unfulfilled" is the empty box of an unmet
// requirement, not an error).
inline constexpr const char* kToneArt[4] = {"icons.genericIcons.infoCircle", "icons.genericIcons.checkmark",
                                            "icons.genericIcons.warningTriangle", "icons.genericIcons.missing"};

struct Box {
    float x0 = 0, y0 = 0, x1 = 0, y1 = 0;
    float w() const { return x1 - x0; }
    float h() const { return y1 - y0; }
};

// Original skin geometry and the display are in pixels. Offset units keep the original scale, even after fitting.
// This is the active-look counterpart of HudLayout.Plan in Kiln.Ui.
inline bool arrange(KilnUiChromeHudLayout& l, Box original, float scale, float width, float height) {
    l.original = l.rect = {original.x0, original.y0, original.w(), original.h()};
    l.base_scale = l.applied_scale = scale;
    if (!(l.flags & KILN_UI_HUD_PLACED) || l.anchor >= KILN_UI_ANCHOR_COUNT || !(l.scale > 0 && std::isfinite(l.scale)) ||
        !std::isfinite(l.offset_x) || !std::isfinite(l.offset_y) || !(width > 0 && height > 0 && original.w() > 0 && original.h() > 0))
        return false;
    const float ratio = std::min({std::clamp(l.scale, 0.5f, 2.0f), width / original.w(), height / original.h()});
    l.applied_scale = scale * ratio;
    l.rect.width = std::min(width, original.w() * ratio);
    l.rect.height = std::min(height, original.h() * ratio);
    auto axis = [scale](float room, float pivot, float offset) {
        return static_cast<float>(std::clamp(room * pivot + static_cast<double>(scale) * offset, 0.0, static_cast<double>(room)));
    };
    l.rect.x = axis(width - l.rect.width, (l.anchor % 3) * 0.5f, l.offset_x);
    l.rect.y = axis(height - l.rect.height, (l.anchor / 3) * 0.5f, l.offset_y);
    return true;
}

// A notice in overlay pixels, including its animated displacement. Stay in its own stack where possible. A panel
// spanning that column can push it sideways. If the whole view is occupied keep the original reachable position.
inline Box avoid_panels(Box notice, const std::vector<Box>& boxes, Box view, float gap, bool up) {
    if (boxes.empty()) return notice;
    // A large HUD box at the original anchor can already have pushed the stack outside the canvas.
    // Bring the notice back first so a lateral move, or the last-resort position, remains reachable.
    auto fit = [](float& lo, float& hi, float start, float end) {
        if (lo >= start && hi <= end) return;
        const float size = hi - lo;
        lo = std::clamp(lo, start, std::max(start, end - size));
        hi = lo + size;
    };
    fit(notice.x0, notice.x1, view.x0, view.x1);
    fit(notice.y0, notice.y1, view.y0, view.y1);
    auto find = [&](bool vertical, bool positive) {
        float at = vertical ? notice.y0 : notice.x0;
        const float start = vertical ? view.y0 : view.x0;
        const float end = vertical ? view.y1 - notice.h() : view.x1 - notice.w();
        // Moving one way clears at least one obstacle per pass, including in reverse input order.
        for (size_t pass = 0; pass <= boxes.size() && at >= start && at <= end; ++pass) {
            float next = at;
            const float left = vertical ? notice.x0 : at, top = vertical ? at : notice.y0;
            for (const auto& b : boxes) {
                if (!(b.w() > 0 && b.h() > 0 && std::isfinite(b.w()) && std::isfinite(b.h())) ||
                    b.x1 <= left || b.x0 >= left + notice.w() || b.y1 <= top || b.y0 >= top + notice.h()) continue;
                next = positive ? std::max(next, (vertical ? b.y1 : b.x1) + gap)
                                : std::min(next, (vertical ? b.y0 - notice.h() : b.x0 - notice.w()) - gap);
            }
            if (next == at) return at;
            at = next;
        }
        return NAN;
    };
    const float y = find(true, !up);
    if (std::isfinite(y)) return {notice.x0, y, notice.x1, y + notice.h()};
    float x = find(false, true);
    const float left = find(false, false);
    if (std::isfinite(left) && (!std::isfinite(x) || notice.x0 - left < x - notice.x0)) x = left;
    return std::isfinite(x) ? Box{x, notice.y0, x + notice.w(), notice.y1} : notice;
}

// ---- the scale switch ----

// The scale the game look is built at: the game's UI scale (kiln.ui.theme's, the player's Kiln size included) when the
// player matches it (the default), else the display's DPI rule (KilnUiFrame.dpi_scale, the same size included).
inline float look_scale(bool match_game, float dpi_scale, float unit_scale) {
    if (match_game && std::isfinite(unit_scale) && unit_scale > 0) return unit_scale;
    return std::isfinite(dpi_scale) && dpi_scale > 0 ? dpi_scale : 1.0f;
}

// Pixels per UI unit of what Kiln draws inside a game-look window (kiln.ui.chrome's) whose look is at `window` pixels per
// unit (0: not in one), where kiln.ui.theme's scale is `unit` (since 0.2.0-dev.32.17). The window's own scale, which Ui.Scale
// (scale_here) answers in it and a page lays out with: the widgets, Kiln's type styles and the sizes a page passes in UI
// units (a panel it sized from a rectangle it laid out: width / Ui.Scale) are then at the window's one scale. It differs
// from `unit` only where the window does not follow the game's UI scale ("Match the game's UI scale" off: the display's
// DPI rule), where a panel came out (game scale / DPI scale) times the page's rectangle. Elsewhere, and where the two are
// within a thousandth of each other (the default), exactly `unit`, as before.
inline float unit_in_window(float unit, float window) {
    if (!(std::isfinite(window) && window > 0) || !(std::isfinite(unit) && unit > 0)) return unit;
    return std::fabs(window - unit) <= unit * 1e-3f ? unit : window;
}

// ---- the window frame ----

// A framed window's layout, units, relative to the window's top left. ImGui's title bar carries the title row, so
// contents that scroll pass under it, never over it; WindowPadding is one value for the top and the bottom, so the design's
// larger bottom padding is added under the contents (bottom_extra).
struct Chrome {
    float title_bar = 0;     // ImGui's title bar height (0: no title bar)
    float pad_x = 0, pad_y = 0;
    float bottom_extra = 0;  // added under the contents
    Box mark;                // the title row's mark
    float caption_x = 0;     // where the caption starts
    float row_y = 0;         // the title row's vertical centre
    Box close;               // the close button (empty without one)
    float min_width = 0;     // the title row fits: the window is at least this wide
};

// Dynamic captions fit the existing window. The suffix is part of the same string so an older frame
// still draws it. Ignore a split outside the caption or within a UTF-8 character.
struct CaptionRuns {
    std::string_view title, note;
    bool clip;
};

inline CaptionRuns caption_runs(const KilnUiChromeWindow& w, std::string_view caption) {
    const bool clip = (w.flags & KILN_UI_CHROME_CLIP_CAPTION) != 0;
    const size_t n = clip ? w.reserved[0] : 0;
    if (!n || n > caption.size() || (caption[caption.size() - n] & 0xc0) == 0x80) return {caption, {}, clip};
    return {caption.substr(0, caption.size() - n), caption.substr(caption.size() - n), clip};
}

inline float caption_room(float width, float start, bool close) {
    return std::max(0.0f, width - start - units::kWinPadX - (close ? units::kHead + units::kRowGap : 0.0f));
}

inline Chrome chrome(float window_w, float caption_w, bool title_row, bool close) {
    using namespace units;
    Chrome c;
    if (!title_row) {
        c.pad_x = kPlainPadX;
        c.pad_y = kWinPadBottom;
        return c;
    }
    c.pad_x = kWinPadX;
    c.pad_y = kHeadGap;
    c.title_bar = kWinPadTop + kHead + kHeadGap - c.pad_y;
    c.bottom_extra = kWinPadBottom - c.pad_y;
    c.row_y = kWinPadTop + kHead * 0.5f;
    c.mark = {kWinPadX, c.row_y - kMark * 0.5f, kWinPadX + kMark, c.row_y + kMark * 0.5f};
    c.caption_x = c.mark.x1 + kMarkGap;
    if (close) c.close = {window_w - kWinPadX - kHead, kWinPadTop, window_w - kWinPadX, kWinPadTop + kHead};
    c.min_width = c.caption_x + std::max(0.0f, caption_w) + (close ? kRowGap + kHead : 0.0f) + kWinPadX;
    return c;
}

// The window's fade as it appears: the shell's open motion (OPEN_MS on the standard curve; 0 with reduced motion).
inline float appear_alpha(const KilnUiTokens& t, float since_ms) {
    return theme::progress(t, KILN_UI_EASE_STANDARD, since_ms, t.motion[KILN_UI_MOTION_OPEN_MS]);
}

// ---- notices: timing ----

struct Phase {
    uint32_t state = KILN_UI_TOAST_WAITING;
    float alpha = 0;   // 0..1
    float shift = 0;   // units drawn lower than its place (entering rises from below; leaving drifts up: negative)
};

// A notice `since_ms` after it started entering, staying `hold_ms` from that start (the caller's duration), then leaving.
inline Phase phase(const KilnUiTokens& t, float since_ms, float hold_ms) {
    Phase p;
    if (!std::isfinite(since_ms) || since_ms < 0) return p;
    const float in = std::max(0.0f, t.motion[KILN_UI_MOTION_NOTICE_IN_MS]), out = std::max(0.0f, t.motion[KILN_UI_MOTION_NOTICE_OUT_MS]);
    const float hold = std::max(in, std::isfinite(hold_ms) ? hold_ms : 0.0f);
    if (since_ms < in) {
        const float k = theme::progress(t, KILN_UI_EASE_STANDARD, since_ms, in);
        return {KILN_UI_TOAST_ENTERING, k, t.motion[KILN_UI_MOTION_OPEN_TRAVEL] * (1 - k)};
    }
    if (since_ms < hold) return {KILN_UI_TOAST_SHOWN, 1, 0};
    if (since_ms < hold + out) {
        const float k = theme::progress(t, KILN_UI_EASE_CLOSE, since_ms - hold, out);
        return {KILN_UI_TOAST_LEAVING, 1 - k, -t.motion[KILN_UI_MOTION_NOTICE_TRAVEL] * k};
    }
    return {KILN_UI_TOAST_DONE, 0, 0};
}

// Notices arriving together enter in turn, each `stagger_ms` after the one before it at the same place (the entrance
// motion's length: one sound and one rise at a time). A notice's delay is set once, the first frame it is seen (delay < 0),
// and kept: a notice leaving never moves the next one's start. `list` oldest first.
inline void stagger(KilnUiChromeToast* list, size_t n, float stagger_ms) {
    if (!(stagger_ms > 0)) stagger_ms = 0;
    for (size_t i = 0; i < n; ++i) {
        KilnUiChromeToast& e = list[i];
        if (e.delay_ms >= 0 && std::isfinite(e.delay_ms)) continue;
        // the latest start before it at its place, as "milliseconds ago"
        float last = INFINITY;
        for (size_t j = 0; j < i; ++j)
            if (list[j].place == e.place && list[j].delay_ms >= 0) last = std::min(last, list[j].age_ms - list[j].delay_ms);
        const float age = std::isfinite(e.age_ms) ? std::max(0.0f, e.age_ms) : 0.0f;
        e.delay_ms = std::isfinite(last) ? std::max(0.0f, age - last + stagger_ms) : 0.0f;
    }
}

// ---- notices: the ones the player clicks away (KILN_UI_TOAST_DISMISS, 0.2.0-dev.32.11) ----

// Its close mark: a small cross where the ember diamond is (the top right corner), in the toast's canvas box `b` at scale
// `s`; its arms reach kCloseMark / 2 from the centre.
inline constexpr float kCloseMark = 10;
inline Box close_mark(const Box& b, float s) {
    const float cx = b.x1 - (units::kSparkRight + units::kSpark * 0.5f) * s, cy = b.y0 + (units::kSparkTop + units::kSpark * 0.5f) * s;
    const float h = kCloseMark * 0.5f * s;
    return {cx - h, cy - h, cx + h, cy + h};
}

// A left click (`pressed`: Dear ImGui's this frame, also while Kiln does not have the input) at (`x`, `y`) on a toast the
// player clicks away, drawn in box `b`, and still on screen (`state` entering or shown): its KILN_UI_TOAST_CLICKED. The
// click is only seen, never taken (it reaches the game).
inline bool toast_clicked(uint32_t flags, uint32_t state, const Box& b, bool pressed, float x, float y) {
    if (!(flags & KILN_UI_TOAST_DISMISS) || !pressed || !std::isfinite(x) || !std::isfinite(y)) return false;
    if (state != KILN_UI_TOAST_ENTERING && state != KILN_UI_TOAST_SHOWN) return false;
    return x >= b.x0 && x < b.x1 && y >= b.y0 && y < b.y1;
}

// ---- notices: places ----

inline uint32_t place_of_anchor(uint32_t hud_anchor) {
    switch (hud_anchor) {
        case KILN_UI_ANCHOR_TOP_CENTER: return KILN_UI_PLACE_TOP_CENTER;
        case KILN_UI_ANCHOR_TOP_LEFT: return KILN_UI_PLACE_TOP_LEFT;
        case KILN_UI_ANCHOR_TOP_RIGHT: return KILN_UI_PLACE_TOP_RIGHT;
        default: return KILN_UI_PLACE_STACK;  // the corners at the bottom: the design's stack at the left
    }
}

// A place: its edge (x, y) on the canvas, the boxes' horizontal anchor (0 left, 0.5 centre, 1 right), the direction it
// grows and how far (limit: the farthest y a notice may reach).
struct Place {
    float x = 0, y = 0, ax = 0;
    bool up = false;
    float limit = 0;
};

inline Place place(uint32_t p, float cw, float ch, float inset) {
    using namespace units;
    switch (p) {
        case KILN_UI_PLACE_TOP_CENTER: return {cw * 0.5f, kTopCenterY, 0.5f, false, ch * 0.5f};
        case KILN_UI_PLACE_TOP_LEFT: return {inset, kTopLeftY, 0, false, ch - kBottomCenterY};
        case KILN_UI_PLACE_TOP_RIGHT: return {cw - inset, kTopRightY, 1, false, ch - kBottomCenterY};
        default: return {inset, ch - kBottomY, 0, true, std::min(kStackLimitY, ch * 0.5f)};
    }
}

// A HUD box at the place's own anchor comes first: the place's notices start past it (`hud` its box, empty: none).
inline void clear_of(Place& p, const Box& hud, float gap) {
    if (hud.h() <= 0) return;
    if (p.up) p.y = std::min(p.y, hud.y0 - gap);
    else p.y = std::max(p.y, hud.y1 + gap);
}

// Any other HUD box in the place's column (x0..x1, where its notices are drawn) that the stack would grow into: the stack
// ends before it (a stack growing up stops under a box above its edge, one growing down over a box below it), so notices
// never cover a HUD line (a MiddleLeft line beside the left stack, a TopLeft box of several lines). The newest notice
// still shows (stack).
inline void stop_at(Place& p, float x0, float x1, const Box& hud, float gap) {
    if (hud.h() <= 0 || hud.x1 <= x0 || hud.x0 >= x1) return;
    if (p.up) {
        if (hud.y1 <= p.y) p.limit = std::max(p.limit, hud.y1 + gap);
    } else if (hud.y0 >= p.y) {
        p.limit = std::min(p.limit, hud.y0 - gap);
    }
}

// The tops of a place's notices (`h` their heights, oldest first), newest nearest the edge. The newest always shows;
// an older one that would cross the limit waits out of sight with every one older (shown false). Returns how many show.
inline size_t stack(const float* h, size_t n, const Place& p, float gap, float* top, bool* shown) {
    float at = p.y;
    size_t count = 0;
    bool full = false;
    for (size_t k = n; k-- > 0;) {
        const float hh = std::max(0.0f, h[k]);
        const float t = p.up ? at - hh : at;
        const bool fits = p.up ? t >= p.limit : t + hh <= p.limit;
        if (full || (count > 0 && !fits)) {
            full = true;
            shown[k] = false;
            top[k] = t;
            continue;
        }
        shown[k] = true;
        top[k] = t;
        ++count;
        at = p.up ? t - gap : t + hh + gap;
    }
    return count;
}

// A HUD anchor's box placement: (x, y) on the canvas and the box's point (ax, ay) that sits there.
struct Anchor {
    float x = 0, y = 0, ax = 0, ay = 0;
};

inline Anchor anchor(uint32_t a, float cw, float ch, float inset) {
    using namespace units;
    switch (a) {
        case KILN_UI_ANCHOR_TOP_CENTER: return {cw * 0.5f, kTopCenterY, 0.5f, 0};
        case KILN_UI_ANCHOR_TOP_RIGHT: return {cw - inset, kTopRightY, 1, 0};
        case KILN_UI_ANCHOR_MIDDLE_LEFT: return {inset, ch * 0.5f, 0, 0.5f};
        case KILN_UI_ANCHOR_CENTER: return {cw * 0.5f, ch * 0.5f, 0.5f, 0.5f};
        case KILN_UI_ANCHOR_MIDDLE_RIGHT: return {cw - inset, ch * 0.5f, 1, 0.5f};
        case KILN_UI_ANCHOR_BOTTOM_LEFT: return {inset, ch - kBottomY, 0, 1};
        case KILN_UI_ANCHOR_BOTTOM_CENTER: return {cw * 0.5f, ch - kBottomCenterY, 0.5f, 1};
        case KILN_UI_ANCHOR_BOTTOM_RIGHT: return {cw - inset, ch - kBottomY, 1, 1};
        default: return {inset, kTopLeftY, 0, 0};  // TOP_LEFT and unknown values
    }
}

// The HUD anchor whose box a place's notices keep clear of (KILN_UI_ANCHOR_COUNT: none).
inline uint32_t anchor_of_place(uint32_t p) {
    switch (p) {
        case KILN_UI_PLACE_TOP_CENTER: return KILN_UI_ANCHOR_TOP_CENTER;
        case KILN_UI_PLACE_TOP_LEFT: return KILN_UI_ANCHOR_TOP_LEFT;
        case KILN_UI_PLACE_TOP_RIGHT: return KILN_UI_ANCHOR_TOP_RIGHT;
        case KILN_UI_PLACE_STACK: return KILN_UI_ANCHOR_BOTTOM_LEFT;
        default: return KILN_UI_ANCHOR_COUNT;
    }
}

// ---- notices: sizes ----

// A toast's height for `title_lines` and `body_lines` lines of text at the player's text scale `ts`: the borders, the
// paddings, the caption's line, the title between its margins, the body.
inline float toast_height(size_t title_lines, size_t body_lines, float ts) {
    using namespace units;
    if (!(ts > 0)) ts = 1;
    return 2 + kToastPadT + kToastCaption * kLine * ts + kToastTitleGap + std::max<size_t>(1, title_lines) * kToastTitle * kLine * ts +
           kToastTitleGap + body_lines * kToastBody * kLine * ts + kToastPadB;
}

// The text column of a toast: its left from the toast's left, and its width.
inline float toast_text_x() { return units::kToastEdge + units::kToastPadL + units::kToastIcon + units::kToastIconGap; }
inline float toast_text_w() { return units::kToastWidth - toast_text_x() - units::kToastPadR - 1; }

// The server notice: its text column's left, and its height for `title_lines` lines (the caption sits in the body strut).
inline float notice_text_x() { return 1 + units::kNoticePadX + units::kNoticeMark + units::kNoticeGap; }
inline float notice_height(size_t title_lines, float ts) {
    using namespace units;
    if (!(ts > 0)) ts = 1;
    const float text = std::max(kNoticeCaption, kStrut) * kLine * ts + std::max<size_t>(1, title_lines) * kNoticeTitle * kLine * ts;
    return 2 + 2 * kNoticePadY + std::max(kNoticeMark, text);
}

// One HUD line's parts left to right, units from its start (.hudline: icon, text, a dot, the bold value; flex gap 10, the
// icon's and the dot's margins 5): what is not there takes no room, and the dot only stands between a text and a value.
struct HudParts {
    float icon_x = 0, text_x = 0, dot_x = 0, value_x = 0, width = 0;
    bool dot = false;
};
inline HudParts hud_parts(bool icon, float text_w, float dot_w, float value_w) {
    using namespace units;
    HudParts p;
    float x = 0;
    auto next = [&](float w) {
        const float at = x > 0 ? x + kHudGap : 0;
        x = at + w;
        return at;
    };
    if (icon) p.icon_x = next(kHudDotMargin + kHudIcon + kHudDotMargin) + kHudDotMargin;
    const bool text = text_w > 0, value = value_w > 0;
    if (text) p.text_x = next(text_w);
    if (text && value) {
        p.dot = true;
        p.dot_x = next(kHudDotMargin + dot_w + kHudDotMargin) + kHudDotMargin;
    }
    if (value) p.value_x = next(value_w);
    p.width = x;
    return p;
}

inline float hud_height(size_t lines, float ts) {
    using namespace units;
    if (!(ts > 0)) ts = 1;
    const size_t n = std::max<size_t>(1, lines);
    return 2 + 2 * kHudPadY + n * kHudText * kLine * ts + (n - 1) * kHudLineGap;
}

// ---- word wrap ----

struct Span {
    size_t at = 0, len = 0;
    bool ellipsis = false;  // cut: draw an ellipsis after it
};

inline bool utf8_cont(unsigned char c) { return (c & 0xC0) == 0x80; }

// `s` in lines no wider than `max_w` (`width(std::string_view)` measures), at spaces; a word wider than a line breaks
// between characters; '\n' ends a line. More than `max_lines` lines (0: no limit): the last one shown is cut to fit an
// ellipsis (`ellipsis_w` wide) and marked. A line has at least one character. With a limit, wrapping stops one line past
// it and no run longer than kWrapRunBytes is measured whole, so a mod's huge text costs no more than the lines shown.
inline constexpr size_t kWrapRunBytes = 2048;
template <class Width>
std::vector<Span> wrap(std::string_view s, float max_w, Width&& width, size_t max_lines = 0, float ellipsis_w = 0) {
    std::vector<Span> out;
    if (!(max_w > 0)) max_w = 1;
    auto measure = [&](size_t a, size_t b) { return static_cast<float>(width(s.substr(a, b - a))); };
    auto next_char = [&](size_t i) {
        ++i;
        while (i < s.size() && utf8_cont(static_cast<unsigned char>(s[i]))) ++i;
        return i;
    };
    auto enough = [&] { return max_lines > 0 && out.size() > max_lines; };
    size_t i = 0;
    while (i <= s.size() && !enough()) {
        size_t end = s.find('\n', i);
        if (end == std::string_view::npos) end = s.size();
        size_t eol = end;
        while (eol > i && (s[eol - 1] == ' ' || s[eol - 1] == '\r')) --eol;
        if (eol <= i) out.push_back({i, 0});  // an empty line
        size_t a = i;
        while (a < eol && !enough()) {
            while (a < eol && s[a] == ' ') ++a;  // a line starts at a word
            if (a >= eol) break;
            // the longest run of whole words that fits
            size_t fit = a, b = a;
            while (b < eol) {
                size_t w = b;
                while (w < eol && s[w] == ' ') ++w;
                size_t e = w;
                while (e < eol && s[e] != ' ') ++e;
                if (e - a <= kWrapRunBytes && measure(a, e) <= max_w) {
                    fit = e;
                    b = e;
                } else {
                    break;
                }
            }
            if (fit == a) {  // one word wider than the line: as many characters as fit, at least one
                size_t c = next_char(a);
                while (c < eol && s[c] != ' ') {
                    const size_t d = next_char(c);
                    if (measure(a, d) > max_w) break;
                    c = d;
                }
                fit = std::min(c, eol);
            }
            out.push_back({a, fit - a});
            a = fit;
        }
        if (end >= s.size()) break;
        i = end + 1;
    }
    if (max_lines > 0 && out.size() > max_lines) {
        out.resize(max_lines);
        Span& last = out.back();
        last.ellipsis = true;
        // shorten the last line until it and the ellipsis fit (to a word when one fits, else characters)
        size_t b = last.at + last.len;
        while (b > last.at && measure(last.at, b) + ellipsis_w > max_w) {
            size_t c = b - 1;
            while (c > last.at && utf8_cont(static_cast<unsigned char>(s[c]))) --c;
            b = c;
        }
        while (b > last.at && s[b - 1] == ' ') --b;
        last.len = b - last.at;
    }
    return out;
}

// A toast's lines: its title (`tw` measures the bold title) in at most `title_max` lines, its body (`bw`) in at most
// `body_max`, each cut with an ellipsis (`tell`, `bell` wide) when longer. A toast without a body whose title needs more
// lines (Hud.Toast's one-line text: every older mod's toast is a sentence of its own) goes on in the body's lines, in the
// body's style: body_in_title, and the body's spans are into the title's text. Nothing is cut that the body has room for.
struct ToastLines {
    std::vector<Span> title, body;
    bool body_in_title = false;
};
template <class TW, class BW>
ToastLines toast_lines(std::string_view title, std::string_view body, float room, TW&& tw, BW&& bw, size_t title_max, size_t body_max,
                       float tell, float bell) {
    ToastLines l;
    l.title = wrap(title, room, tw, title_max, tell);
    if (!body.empty()) {
        l.body = wrap(body, room, bw, body_max, bell);
        return l;
    }
    if (l.title.empty() || !l.title.back().ellipsis) return l;
    // where the title's next line would start: the rest is the body
    const std::vector<Span> more = wrap(title, room, tw, title_max + 1, 0);
    if (more.size() <= title_max) return l;
    l.title.assign(more.begin(), more.begin() + static_cast<std::ptrdiff_t>(title_max));
    const size_t at = more[title_max].at;
    l.body = wrap(title.substr(at), room, bw, body_max, bell);
    for (Span& sp : l.body) sp.at += at;
    l.body_in_title = true;
    return l;
}

}  // namespace kui::skin

// ---- window_skin.cpp's entry points (kiln.ui) ----
struct ImGuiStyle;
namespace kui {
const KilnUiChromeApi* chrome_table();  // ui.cpp registers it
// style.cpp: the player's GAME look (g_game) is kiln.ui.theme's token look at the look's scale (the game's UI scale, or
// `dpi_scale` when the player keeps the DPI rule).
void skin_game_look(ImGuiStyle& st, float dpi_scale);
// style.cpp, each frame before the looks are built: the game look must be built again (its scale or the tokens changed).
bool skin_look_stale(float dpi_scale);
// The look scale of the kiln.ui.chrome window (a game-look Ui.Window or Ui.Screen) the drawing is in now: its contents,
// their child windows, pop-ups and tooltips (the window is in ImGui's window stack); 0 outside one. Render thread, inside a
// frame. theme.cpp's theme_unit_pixels draws in it at that scale (unit_in_window).
float chrome_window_scale();
// style.cpp: pushes the classic game look (KILN_UI_STYLE_GAME) or the player's look with it (PLAYER); KILN builds as usual.
void style_push_classic(uint32_t style);
}  // namespace kui
