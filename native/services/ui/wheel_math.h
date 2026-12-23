// SPDX-License-Identifier: MIT
// kiln.ui's radial wheel without ImGui or Windows: pages, the ring's size, sectors and the hit test, label splitting and
// shortening, and the open / select / cancel rules (Model). Header only, so tests/wheel_math_test.cpp builds it on the
// host. wheel.cpp draws it and feeds it the pointer, the clicks and the hold key.
//
// The rules follow EMF's documented wheel (EmfWheel in native/plugins/emf/include/emf/emf_api.h, MIT): 8 entries per page
// and the mouse wheel turns the page; a left click on a highlighted entry picks; Esc or a right click cancel; with a hold
// key, releasing it picks the highlighted entry and cancels in the centre, except that a quick tap (released within
// 300 ms with nothing highlighted) leaves the wheel open for a click. The hold key counts when it is down as the wheel
// opens, or when its down reaches the wheel just after (HoldStart).
//
// Layout: the entries of the page share the ring equally, the first one centred at the top and the rest clockwise. The
// pointer's highlight is the sector it is in; nothing is highlighted inside the centre hole (the dead zone), however far
// out the pointer is otherwise.
#pragma once
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <string>
#include <string_view>
#include <vector>

namespace kwheel {

constexpr int kPageItems = 8;
constexpr uint64_t kTapMs = 300;  // a hold-key release this soon with nothing highlighted is a tap
constexpr float kPi = 3.14159265358979323846f;
constexpr size_t kMaxLabelBytes = 256;
constexpr size_t kMaxTitleBytes = 64;

// ---------------------------------------------------------------------------------------------- pages ------------
inline int page_count(int count) { return count <= 0 ? 0 : 1 + (count - 1) / kPageItems; }

// Entries on `page` (0 for a page that does not exist).
inline int page_size(int count, int page) {
    if (count <= 0 || page < 0 || page >= page_count(count)) return 0;
    const int left = count - page * kPageItems;
    return left < kPageItems ? left : kPageItems;
}

// Turns the page by `steps` (negative = back), wrapping round.
inline int turn_page(int page, int pages, int steps) {
    if (pages <= 1) return 0;
    int p = (page + steps) % pages;
    return p < 0 ? p + pages : p;
}

// ---------------------------------------------------------------------------------------------- geometry ---------
struct Rings {
    float inner, outer;  // pixels: the centre hole's radius (the dead zone) and the ring's outer edge
};

// The ring's size from the screen's: about 30% of its short side, at least 150 and at most 280 pixels at scale 1 (never
// more than 46% of the short side on a tiny window); the hole is 32% of the ring.
inline Rings rings(float screen_w, float screen_h, float scale) {
    const float s = scale > 0.25f && std::isfinite(scale) ? scale : 1.0f;
    float shortest = screen_w < screen_h ? screen_w : screen_h;
    if (!(shortest > 0) || !std::isfinite(shortest)) shortest = 720.0f;
    float outer = shortest * 0.30f;
    const float lo = 150.0f * s, hi = 280.0f * s;
    outer = outer < lo ? lo : outer > hi ? hi : outer;
    const float cap = shortest * 0.46f;
    if (outer > cap) outer = cap;
    return {outer * 0.32f, outer};
}

// Angle of (dx, dy) on a clock face: 0 = up, growing clockwise, in [0, 2pi). dy points down, as on the screen.
inline float clock_angle(float dx, float dy) {
    float a = std::atan2(dx, -dy);
    if (a < 0) a += 2.0f * kPi;
    return a;
}

inline float sector_span(int n) { return n > 0 ? 2.0f * kPi / static_cast<float>(n) : 2.0f * kPi; }

// The centre angle of sector `s` of `n` (clock angle).
inline float sector_center(int s, int n) { return sector_span(n) * static_cast<float>(s); }

// The sector (0..n-1) the offset (dx, dy) from the wheel's centre is in, or -1: in the centre hole (distance below
// `dead_radius`), no entries, or an offset that is not a number.
inline int hit_sector(float dx, float dy, float dead_radius, int n) {
    if (n <= 0 || !std::isfinite(dx) || !std::isfinite(dy)) return -1;
    if (std::sqrt(dx * dx + dy * dy) < dead_radius) return -1;
    const float span = sector_span(n);
    int s = static_cast<int>(std::floor((clock_angle(dx, dy) + span * 0.5f) / span));
    if (s >= n) s %= n;
    return s < 0 ? 0 : s;
}

// The offset from the centre of the point at clock angle `angle` and distance `radius`.
inline void polar(float angle, float radius, float* dx, float* dy) {
    *dx = std::sin(angle) * radius;
    *dy = -std::cos(angle) * radius;
}

// ---------------------------------------------------------------------------------------------- labels -----------
// "Name (details)" -> name and details: the final ')' must close a '(' that follows a space and a non-empty name.
// Anything else is all name. The views point into `label`.
inline void split_label(std::string_view label, std::string_view* name, std::string_view* details) {
    *name = label;
    *details = {};
    if (label.size() < 4 || label.back() != ')') return;
    int depth = 0;
    for (size_t i = label.size(); i-- > 0;) {
        const char c = label[i];
        if (c == ')') {
            ++depth;
        } else if (c == '(' && --depth == 0) {
            if (i < 2 || label[i - 1] != ' ') return;
            size_t end = i - 1;
            while (end > 0 && label[end - 1] == ' ') --end;
            if (end == 0) return;
            *name = label.substr(0, end);
            *details = label.substr(i + 1, label.size() - i - 2);
            return;
        }
    }
}

inline bool utf8_continuation(char c) { return (static_cast<unsigned char>(c) & 0xC0) == 0x80; }

// The text for storage: control characters (a newline would break the layout) become spaces, and it is cut to at most
// `max_bytes` without splitting a UTF-8 sequence.
inline std::string clean_text(std::string_view s, size_t max_bytes) {
    size_t n = s.size() < max_bytes ? s.size() : max_bytes;
    while (n > 0 && n < s.size() && utf8_continuation(s[n])) --n;
    std::string out(s.substr(0, n));
    for (char& c : out)
        if (static_cast<unsigned char>(c) < 0x20 || c == 0x7F) c = ' ';
    return out;
}

// `s` shortened with "..." until measure(text) <= max_px (measure: float(std::string_view)). Never splits a UTF-8
// sequence; the empty string when not even "..." fits.
template <class Measure>
std::string ellipsize(std::string_view s, float max_px, Measure measure) {
    if (measure(s) <= max_px) return std::string(s);
    size_t lo = 0, hi = s.size();  // the longest prefix that fits with "..." is in [lo, hi]
    while (lo < hi) {
        const size_t mid = (lo + hi + 1) / 2;
        size_t cut = mid;
        while (cut > 0 && cut < s.size() && utf8_continuation(s[cut])) --cut;
        const std::string t = std::string(s.substr(0, cut)) + "...";
        if (measure(t) <= max_px) lo = mid;
        else hi = mid - 1;
    }
    size_t cut = lo;
    while (cut > 0 && cut < s.size() && utf8_continuation(s[cut])) --cut;
    std::string t = std::string(s.substr(0, cut)) + "...";
    return measure(t) <= max_px ? t : std::string();
}

// ---------------------------------------------------------------------------------------------- rules ------------
// A hold key (EmfWheel.hold_key, KilnUiWheel.hold_key) is 0 or a keyboard key's generic virtual-key code: no mouse
// buttons (VK_LBUTTON..VK_XBUTTON2 = 1..6) and no VK_LSHIFT-style codes (0xA0..0xA5).
inline bool valid_hold_key(uint32_t vk) { return vk <= 0xFF && !(vk >= 0x01 && vk <= 0x06) && !(vk >= 0xA0 && vk <= 0xA5); }

struct Inputs {
    float dx = 0, dy = 0;       // the pointer's offset from the wheel's centre, pixels (y down)
    bool left_click = false;    // the left button went down since the last step
    bool right_click = false;
    bool escape = false;
    int turn = 0;               // +1 = next page, -1 = previous (the mouse wheel)
    bool hold_released = false; // the hold key was released since the last step
    uint64_t release_ms = 0;    // when, on the same clock as Model's `opened_ms`
    bool hold_pressed = false;  // the hold key went down since the last step (the first down, if there were several)
    bool hold_repeat = false;   // that down was a repeat: the key was down before it
    uint64_t press_ms = 0;      // when, on the same clock
};

// The hold key's downs after the wheel opened. A mod can open the wheel before the window thread has handled the down
// of the key that opened it (the mod polls the key, the wheel hears of it by message), so the wheel opens in click mode
// with the key held. Such a down turns hold mode on: a repeat always (the key was down before), a new press only
// within kTapMs of the opening (a wheel opened for clicking stays one when that key is pressed later). Once the key was
// up after the opening (a release, or a new press that came too late) nothing turns it on again.
struct HoldStart {
    bool over = false;  // the hold key was up after the wheel opened

    // Takes this step's down and release; true when the down turns hold mode on. The down goes first: a release in the
    // same step then finds hold mode on.
    bool step(const Inputs& in, bool hold, uint64_t opened_ms) {
        bool on = false;
        if (in.hold_pressed && !hold && !over) {
            on = in.hold_repeat || in.press_ms < opened_ms + kTapMs;
            if (!on) over = true;
        }
        if (in.hold_released) over = true;
        return on;
    }
};

struct Step {
    enum Kind { None, Pick, Cancel };
    Kind kind = None;
    int choice = -1;     // Pick: the index into all the entries
    int highlight = -1;  // the highlighted entry (index into all the entries), or -1
    int page = 0;
};

class Model {
public:
    // hold_down: the hold key is held now (false for no key, or one that is not held as the wheel opens).
    Model(int count, bool hold_down, uint64_t opened_ms, float dead_radius)
        : count_(count), hold_(hold_down), opened_ms_(opened_ms), dead_(dead_radius) {}

    int count() const { return count_; }
    int page() const { return page_; }
    int pages() const { return page_count(count_); }
    int page_items() const { return page_size(count_, page_); }
    bool hold_mode() const { return hold_; }
    int highlight() const { return highlight_; }
    void set_dead_radius(float r) { dead_ = r; }
    void set_hold(bool down) { hold_ = down; }

    // The entry (index into all) of sector `s` of the current page.
    int entry_of(int s) const { return page_ * kPageItems + s; }

    Step step(const Inputs& in) {
        Step out;
        if (start_.step(in, hold_, opened_ms_)) hold_ = true;
        if (in.escape || in.right_click) {
            out.kind = Step::Cancel;
            out.page = page_;
            return out;
        }
        if (in.turn != 0) page_ = turn_page(page_, pages(), in.turn > 0 ? 1 : -1);
        const int s = hit_sector(in.dx, in.dy, dead_, page_items());
        highlight_ = s < 0 ? -1 : entry_of(s);
        out.highlight = highlight_;
        out.page = page_;
        if (hold_ && in.hold_released) {
            if (highlight_ >= 0) {
                out.kind = Step::Pick;
                out.choice = highlight_;
            } else if (in.release_ms >= opened_ms_ && in.release_ms - opened_ms_ < kTapMs) {
                hold_ = false;  // a tap: stays open for a click
            } else {
                out.kind = Step::Cancel;
            }
            return out;
        }
        if (in.left_click && highlight_ >= 0) {
            out.kind = Step::Pick;
            out.choice = highlight_;
        }
        return out;
    }

private:
    int count_;
    bool hold_;
    uint64_t opened_ms_;
    float dead_;
    HoldStart start_;
    int page_ = 0;
    int highlight_ = -1;
};

// ---------------------------------------------------------------------------------------------- sub-entries ------
// A wheel whose entries have entries of their own (wheel_open_tree, since 1.0). Pointing at an entry with sub-entries
// opens them as a band outside its ring, centred on it; an entry of that band may open a third ring. At most kMaxRings
// rings. A wheel without sub-entries is a tree of one ring, and TreeModel then answers exactly as Model does: wheel.cpp runs
// TreeModel for every wheel, and Model stays as what wheel_math_test compares it with.
//
// The rules on top of Model's:
//  - A ring stays open while the pointer is outside its parent ring. It changes only when the pointer is in the parent
//    ring again and points at another entry (one with sub-entries opens its own ring, one without closes the old one).
//  - Only an entry without sub-entries can be picked. Releasing the hold key on an entry with sub-entries leaves the
//    wheel open for a click, as a tap does; a click on one does nothing (its ring is open already).
//  - Esc or a right click steps back one ring, and cancels when only the first ring is open. What the pointer is over
//    then (the entry whose ring was closed, or a neighbour of it that the closed ring reached over) does not open its own
//    ring until the pointer points at something else, and a click or a release in the same step picks nothing.
//  - The mouse wheel turns the page of the ring the pointer is in (in the middle: of the outermost open ring), and closes
//    the rings outside it.
constexpr int kMaxRings = 3;

// The entries as one array: parent[i] is the index of entry i's parent, -1 for the first ring. Parents come before their
// children, so a list cannot contain itself.
struct Tree {
    std::vector<int32_t> parent;
    std::vector<std::vector<int32_t>> kids;  // per entry: its sub-entries, in order
    std::vector<int32_t> roots;              // the first ring, in order
    std::vector<uint8_t> level;              // per entry: 0 = the first ring
    int rings = 0;                           // the deepest level + 1

    int count() const { return static_cast<int>(parent.size()); }
    bool has_kids(int node) const { return node >= 0 && node < count() && !kids[static_cast<size_t>(node)].empty(); }
    const std::vector<int32_t>& list(int parent_node) const { return parent_node < 0 ? roots : kids[static_cast<size_t>(parent_node)]; }
};

enum class TreeError { None, Empty, BadParent, TooDeep };

// Builds `out` from `count` parent indexes. BadParent: a parent that is not -1 and not an earlier entry (`*bad` = the
// entry). TooDeep: an entry in a fourth ring (`*bad` = the entry). Empty: no entries.
inline TreeError build_tree(const int32_t* parents, int count, Tree* out, int* bad = nullptr) {
    *out = Tree{};
    if (count <= 0 || !parents) return TreeError::Empty;
    out->parent.assign(parents, parents + count);
    out->kids.resize(static_cast<size_t>(count));
    out->level.resize(static_cast<size_t>(count));
    for (int i = 0; i < count; ++i) {
        const int32_t p = parents[i];
        if (p < -1 || p >= i) {
            if (bad) *bad = i;
            return TreeError::BadParent;
        }
        const int lv = p < 0 ? 0 : out->level[static_cast<size_t>(p)] + 1;
        if (lv >= kMaxRings) {
            if (bad) *bad = i;
            return TreeError::TooDeep;
        }
        out->level[static_cast<size_t>(i)] = static_cast<uint8_t>(lv);
        if (lv + 1 > out->rings) out->rings = lv + 1;
        (p < 0 ? out->roots : out->kids[static_cast<size_t>(p)]).push_back(i);
    }
    return TreeError::None;
}

// A flat wheel of `count` entries as a tree.
inline Tree flat_tree(int count) {
    Tree t;
    if (count <= 0) return t;
    std::vector<int32_t> parents(static_cast<size_t>(count), -1);
    build_tree(parents.data(), count, &t);
    return t;
}

// The entries without sub-entries in the order the rings show them: each first-ring entry, followed by what is under
// it. What a wheel with sub-entries shows as one ring where the player switched the outer rings off (kiln.json
// "ui": {"wheelRings": false}); `flat_group` is what stands before the text of each.
inline std::vector<int32_t> leaves_in_order(const Tree& t) {
    std::vector<int32_t> out;
    std::vector<int32_t> stack(t.roots.rbegin(), t.roots.rend());
    while (!stack.empty()) {
        const int32_t n = stack.back();
        stack.pop_back();
        const auto& kids = t.kids[static_cast<size_t>(n)];
        if (kids.empty()) out.push_back(n);
        else stack.insert(stack.end(), kids.rbegin(), kids.rend());
    }
    return out;
}

// "Wolf (out)" and "Dismiss" -> "Wolf (out): Dismiss"; a side without text adds nothing.
inline std::string with_group(std::string_view group, std::string_view name) {
    std::string out(group);
    if (!group.empty() && !name.empty()) out += ": ";
    return out += name;
}

// The labels of the entries `entry` is under: the nearest one, for its slice ("Wolf"), and all of them, for the text
// under the wheel ("Beasts: Wolf"). An entry above it that has no text adds nothing.
struct FlatGroup {
    std::string nearest, all;
};
inline FlatGroup flat_group(const Tree& t, const std::vector<std::string>& labels, int entry) {
    FlatGroup out;
    for (int n = t.parent[static_cast<size_t>(entry)]; n >= 0; n = t.parent[static_cast<size_t>(n)]) {
        const std::string& l = labels[static_cast<size_t>(n)];
        if (out.nearest.empty()) out.nearest = l;
        out.all = with_group(l, out.all);
    }
    return out;
}

// with_group in at most `max_px`: the group is shortened first and then left out, so that the entry's own name (what
// tells one group's slices apart) stays readable.
template <typename Measure>
std::string fit_with_group(std::string_view group, std::string_view name, float max_px, Measure measure) {
    const std::string whole = with_group(group, name);
    if (measure(whole) <= max_px) return whole;
    if (group.empty() || name.empty()) return ellipsize(whole, max_px, measure);
    const std::string g = ellipsize(group, max_px - measure(": " + std::string(name)), measure);
    return g.empty() || g == "..." ? ellipsize(name, max_px, measure) : with_group(g, name);
}

// The radii of `rings` rings (1..kMaxRings): r[0] is the centre hole's, r[k + 1] the outer edge of ring k.
struct RingSet {
    int count = 1;
    float r[kMaxRings + 1] = {0, 0, 0, 0};
};

// One ring is rings() as before. Each further ring is 55% as thick as the first ring's radius, and all of them together
// reach at most 42% of the screen's short side: the first ring shrinks to make room (a Steam Deck has 800 lines).
inline RingSet ring_set(float screen_w, float screen_h, float scale, int ring_count) {
    RingSet out;
    out.count = ring_count < 1 ? 1 : ring_count > kMaxRings ? kMaxRings : ring_count;
    const Rings one = rings(screen_w, screen_h, scale);
    float first = one.outer;
    if (out.count > 1) {
        float shortest = screen_w < screen_h ? screen_w : screen_h;
        if (!(shortest > 0) || !std::isfinite(shortest)) shortest = 720.0f;
        const float grow = 1.0f + 0.55f * static_cast<float>(out.count - 1);
        const float cap = shortest * 0.42f;
        if (first * grow > cap) first = cap / grow;
    }
    out.r[0] = first * 0.32f;
    out.r[1] = first;
    for (int k = 1; k < kMaxRings; ++k) out.r[k + 1] = k < out.count ? first * (1.0f + 0.55f * static_cast<float>(k)) : out.r[k];
    return out;
}

// How wide one entry of ring `level` is (radians) with `n` entries on its page. The first ring is shared equally; an
// outer ring's entries are at most a tenth (second ring) or a fourteenth (third ring) of the circle, so a short list is
// a short band next to its parent.
inline float ring_span(int level, int n) {
    if (n <= 0) return 2.0f * kPi;
    const float even = 2.0f * kPi / static_cast<float>(n);
    if (level <= 0) return even;
    const float most = 2.0f * kPi / (level == 1 ? 10.0f : 14.0f);
    return even < most ? even : most;
}

// The longest line of text that stays inside one entry of a wheel with sub-entries. The entry is about a box, as deep as its
// ring (r0..r1) and as wide as the chord at `mid_r`, turned by its clock angle: at the top the chord is the room, at the
// sides the ring's depth is. (A wheel without sub-entries keeps its own rule, wheel.cpp's label_width.)
inline float label_room(float angle, float span, float r0, float r1, float mid_r) {
    const float s = std::fabs(std::sin(angle)), c = std::fabs(std::cos(angle));
    const float deep = (r1 - r0) * 0.92f;
    const float wide = 2.0f * mid_r * std::sin((span < kPi ? span : kPi) * 0.5f) * 0.92f;
    // one of the two is at least 0.7, so one of the quotients always counts
    const float by_depth = s > 0.001f ? deep / s : wide / c;
    const float by_width = c > 0.001f ? wide / c : deep / s;
    return by_depth < by_width ? by_depth : by_width;
}

// `text` as lines at most `max_px` wide, broken after its sentences (". "); a sentence that is too wide by itself is
// shortened.
template <class Measure>
std::vector<std::string> sentence_lines(std::string_view text, float max_px, Measure measure) {
    std::vector<std::string> lines;
    std::string line;
    while (!text.empty()) {
        const size_t dot = text.find(". ");
        const std::string_view one = text.substr(0, dot == std::string_view::npos ? text.size() : dot);
        text = dot == std::string_view::npos ? std::string_view() : text.substr(dot + 2);
        const std::string longer = line.empty() ? std::string(one) : line + ". " + std::string(one);
        if (!line.empty() && measure(longer) > max_px) {
            lines.push_back(ellipsize(line, max_px, measure));
            line = std::string(one);
        } else {
            line = longer;
        }
    }
    if (!line.empty()) lines.push_back(ellipsize(line, max_px, measure));
    return lines;
}

class TreeModel {
public:
    TreeModel() = default;
    TreeModel(Tree tree, bool hold_down, uint64_t opened_ms, const RingSet& radii)
        : tree_(std::move(tree)), hold_(hold_down), opened_ms_(opened_ms), radii_(radii) {
        open_.reserve(kMaxRings);  // step() runs on the render thread: it allocates nothing
        page_.reserve(kMaxRings);
        centre_.reserve(kMaxRings);
        page_.push_back(0);
        centre_.push_back(0);
    }

    const Tree& tree() const { return tree_; }
    bool hold_mode() const { return hold_; }
    void set_hold(bool down) { hold_ = down; }
    void set_radii(const RingSet& radii) { radii_ = radii; }
    const RingSet& radii() const { return radii_; }
    int highlight() const { return highlight_; }

    // Rings showing now: 1 + the entries whose sub-entries are open.
    int open_rings() const { return static_cast<int>(open_.size()) + 1; }
    // The entry of ring `level` whose sub-entries are open, or -1.
    int open_node(int level) const { return level >= 0 && level < static_cast<int>(open_.size()) ? open_[static_cast<size_t>(level)] : -1; }
    // The ring the pointer was in at the last step: -1 = the middle.
    int pointer_ring() const { return pointer_ring_; }

    const std::vector<int32_t>& list(int level) const { return tree_.list(level <= 0 ? -1 : open_[static_cast<size_t>(level - 1)]); }
    int page(int level) const { return page_[static_cast<size_t>(level)]; }
    int pages(int level) const { return page_count(static_cast<int>(list(level).size())); }
    int page_items(int level) const { return page_size(static_cast<int>(list(level).size()), page(level)); }
    // The entry (index into all) of sector `s` of ring `level`'s current page.
    int entry_of(int level, int s) const { return list(level)[static_cast<size_t>(page(level) * kPageItems + s)]; }
    float span(int level) const { return ring_span(level, page_items(level)); }
    // The centre angle of sector `s` of ring `level` (clock angle; an outer ring's may be outside [0, 2pi)).
    float sector_center(int level, int s) const {
        const int n = page_items(level);
        if (level <= 0) return kwheel::sector_center(s, n);
        return centre_[static_cast<size_t>(level)] + (static_cast<float>(s) - static_cast<float>(n - 1) * 0.5f) * span(level);
    }

    Step step(const Inputs& in) {
        Step out;
        if (start_.step(in, hold_, opened_ms_)) hold_ = true;
        const bool back = in.escape || in.right_click;
        if (back) {
            if (open_.empty()) {
                out.kind = Step::Cancel;
                out.page = page_[0];
                return out;
            }
            close_from(static_cast<int>(open_.size()) - 1);
        }
        const int outermost = static_cast<int>(open_.size());
        int ring = -1;  // the ring the pointer is in: -1 = the middle or no pointer
        const bool pointer = std::isfinite(in.dx) && std::isfinite(in.dy);
        if (pointer) {
            const float dist = std::sqrt(in.dx * in.dx + in.dy * in.dy);
            if (dist >= radii_.r[0]) {
                ring = outermost;  // beyond the last ring counts as in it
                for (int k = 0; k < outermost; ++k)
                    if (dist < radii_.r[k + 1]) {
                        ring = k;
                        break;
                    }
            }
        }
        pointer_ring_ = ring;
        if (in.turn != 0) {
            const int level = ring < 0 ? static_cast<int>(open_.size()) : ring;
            const int before = page_[static_cast<size_t>(level)];
            const int after = turn_page(before, pages(level), in.turn > 0 ? 1 : -1);
            if (after != before) {
                close_from(level);
                page_[static_cast<size_t>(level)] = after;
                blocked_ = -1;
            }
        }
        highlight_ = -1;
        if (ring >= 0) {
            const int s = hit(ring, in.dx, in.dy);
            if (s >= 0) {
                const int node = entry_of(ring, s);
                highlight_ = node;
                if (back) {
                    blocked_ = node;
                } else if (node != blocked_) {
                    blocked_ = -1;
                    if (open_node(ring) != node) {
                        close_from(ring);
                        if (tree_.has_kids(node)) {
                            const float c = sector_center(ring, s);
                            open_.push_back(node);
                            page_.push_back(0);
                            centre_.push_back(c);
                        }
                    }
                }
            } else {
                blocked_ = -1;
            }
        } else {
            blocked_ = -1;
        }
        out.highlight = highlight_;
        out.page = page_[0];
        if (back) {
            if (in.hold_released) hold_ = false;  // stays open for a click
            return out;
        }
        const bool leaf = highlight_ >= 0 && !tree_.has_kids(highlight_);
        if (hold_ && in.hold_released) {
            if (leaf) {
                out.kind = Step::Pick;
                out.choice = highlight_;
            } else if (highlight_ >= 0 || (in.release_ms >= opened_ms_ && in.release_ms - opened_ms_ < kTapMs)) {
                hold_ = false;  // on an entry with sub-entries, or a tap: stays open for a click
            } else {
                out.kind = Step::Cancel;
            }
            return out;
        }
        if (in.left_click && leaf) {
            out.kind = Step::Pick;
            out.choice = highlight_;
        }
        return out;
    }

private:
    // Closes ring `level`'s open entry and everything outside it.
    void close_from(int level) {
        if (level < 0 || level >= static_cast<int>(open_.size())) return;
        open_.resize(static_cast<size_t>(level));
        page_.resize(static_cast<size_t>(level) + 1);
        centre_.resize(static_cast<size_t>(level) + 1);
    }

    // The sector of ring `level` at the offset (dx, dy), or -1: beside an outer ring's band.
    int hit(int level, float dx, float dy) const {
        const int n = page_items(level);
        if (level <= 0) return hit_sector(dx, dy, radii_.r[0], n);
        if (n <= 0) return -1;
        const float sp = span(level);
        float rel = clock_angle(dx, dy) - (centre_[static_cast<size_t>(level)] - static_cast<float>(n) * sp * 0.5f);
        rel = std::fmod(rel, 2.0f * kPi);
        if (rel < 0) rel += 2.0f * kPi;
        const int s = static_cast<int>(std::floor(rel / sp));
        return s >= 0 && s < n ? s : -1;
    }

    Tree tree_;
    bool hold_ = false;
    HoldStart start_;
    uint64_t opened_ms_ = 0;
    RingSet radii_;
    std::vector<int32_t> open_;   // per ring but the last: the entry whose sub-entries the next ring shows
    std::vector<int> page_;       // per open ring
    std::vector<float> centre_;   // per open ring: the clock angle its band is centred on (ring 0: unused)
    int blocked_ = -1;            // the entry under the pointer at a step back: it opens nothing while the pointer rests on it
    int highlight_ = -1;
    int pointer_ring_ = -1;
};

}  // namespace kwheel
